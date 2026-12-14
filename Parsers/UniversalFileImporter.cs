using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.IO;
using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;
using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;

namespace ExpertNormCAD.Parsers
{
    public static class UniversalFileImporter
    {
        /// <summary>
        /// 2D-преобразование вложенного блока: масштаб, поворот и точка вставки.
        /// Нужно, чтобы геометрия из INSERT попала в модель в мировых координатах.
        /// </summary>
        private sealed class BlockXf
        {
            public double A = 1, B = 0, C = 0, D = 1;   // матрица поворота и масштаба 2x2
            public double Tx = 0, Ty = 0, Tz = 0;      // перенос
            public double Sz = 1;                      // масштаб по высоте

            public (double X, double Y, double Z) Apply(double x, double y, double z)
                => (A * x + B * y + Tx, C * x + D * y + Ty, z * Sz + Tz);

            public BlockXf Compose(double sx, double sy, double rot, double ix, double iy, double iz)
            {
                double cos = Math.Cos(rot), sin = Math.Sin(rot);
                double ia = sx * cos, ib = -sy * sin, ic = sx * sin, id = sy * cos;

                double nA = A * ia + B * ic;
                double nB = A * ib + B * id;
                double nC = C * ia + D * ic;
                double nD = C * ib + D * id;
                double nTx = A * ix + B * iy + Tx;
                double nTy = C * ix + D * iy + Ty;

                return new BlockXf
                {
                    A = nA,
                    B = nB,
                    C = nC,
                    D = nD,
                    Tx = nTx,
                    Ty = nTy,
                    Tz = Tz + iz,
                    Sz = Sz * (Math.Abs(sx) + Math.Abs(sy)) * 0.5
                };
            }
        }

        public static void ImportFiles(
            IEnumerable<string> filePaths,
            UnifiedProjectModel project,
            IProgress<(int Current, int Total, string FileName)>? progress = null,
            bool isBulkFolderImport = false)
        {
            var list = filePaths.Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p)).ToList();

            var expanded = new List<string>();
            foreach (var file in list)
            {
                string archExt = Path.GetExtension(file).ToLowerInvariant();
                if (IsLikelyRealArchive(file) && archExt is not (".docx" or ".xlsx" or ".xlsm") &&
                    ExpertNormCAD.Engines.ArchiveEngine.IsArchive(file))
                {
                    var res = ExpertNormCAD.Engines.ArchiveEngine.ExtractToTemp(file);
                    if (res.Ok)
                    {
                        var extracted = Directory.EnumerateFiles(res.Folder, "*.*", SearchOption.AllDirectories)
                            .Where(f => !IsJunkOrBackupPath(f, isExtractedTemp: true));
                        expanded.AddRange(extracted);
                        progress?.Report((1, 1, $"Архив распакован: {Path.GetFileName(file)} — {res.Message}"));
                        continue;
                    }
                }
                expanded.Add(file);
            }

            list = expanded.Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p)).ToList();
            foreach (var dir in list.Select(Path.GetDirectoryName).Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.OrdinalIgnoreCase))
                if (!project.LoadedFolderPaths.Contains(dir!, StringComparer.OrdinalIgnoreCase))
                    project.LoadedFolderPaths.Add(dir!);

            var toProcess = new List<(string Path, FileInfo Info, string Ext)>();
            foreach (var path in list)
            {
                var fi = new FileInfo(path);
                var existingSrc = project.SourceFiles.FirstOrDefault(s => s.FilePath.Equals(path, StringComparison.OrdinalIgnoreCase));
                if (existingSrc != null && existingSrc.FileSizeBytes == fi.Length && existingSrc.LastWriteTimeUtc == fi.LastWriteTimeUtc)
                    continue;

                if (existingSrc != null)
                {
                    project.RemoveSourceFileCompletely(existingSrc.FileName);
                    project.RevisionLog.Add(new Engines.ProjectRevisionEntry
                    {
                        RevisionNumber = project.RevisionLog.Count + 1,
                        Timestamp = DateTime.Now,
                        SectionOrNode = Path.GetFileName(path),
                        BeforeValue = $"Редакция от {existingSrc.LastWriteTimeUtc.ToLocalTime():dd.MM.yyyy HH:mm}",
                        AfterValue = $"Обновлён файл от {fi.LastWriteTime:dd.MM.yyyy HH:mm}",
                        Reason = "Автофиксация обновления тома при перепроверке папки",
                        Status = "🟢 Обновлено"
                    });
                }

                toProcess.Add((path, fi, Path.GetExtension(path).ToLowerInvariant()));
            }

            int total = toProcess.Count;
            if (total == 0) return;

            int processedCount = 0;
            int cadFromCache = 0;
            object mergeLock = new();

            var cadBatch = toProcess.Where(x => x.Ext is ".dwg" or ".dxf").ToList();
            var lightPdfBatch = toProcess.Where(x => x.Ext == ".pdf" && x.Info.Length <= 25 * 1024 * 1024).ToList();
            var heavyPdfBatch = toProcess.Where(x => x.Ext == ".pdf" && x.Info.Length > 25 * 1024 * 1024).ToList();
            var otherBatch = toProcess.Where(x => x.Ext is not (".dwg" or ".dxf" or ".pdf")).ToList();

            // 1. Параллельный разбор DWG/DXF (до 4 потоков через изолированные контейнеры + GZip-кэш)
            System.Threading.Tasks.Parallel.ForEach(
                cadBatch,
                new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 4 },
                item =>
                {
                    int cur = Interlocked.Increment(ref processedCount);
                    progress?.Report((cur, total, $"CAD: {item.Info.Name}"));

                    var localBucket = new UnifiedProjectModel();
                    try
                    {
                        if (TryLoadCadFromDiskCache(item.Path, item.Info, isBulkFolderImport, localBucket))
                        {
                            Interlocked.Increment(ref cadFromCache);
                        }
                        else
                        {
                            ImportCadFile(item.Path, localBucket, isBulkFolderImport);
                            SaveCadToDiskCache(item.Path, item.Info, isBulkFolderImport, localBucket);
                        }
                    }
                    catch (Exception ex)
                    {
                        localBucket.SourceFiles.Add(new LoadedSourceFile
                        {
                            FilePath = item.Path,
                            FileName = item.Info.Name,
                            FormatType = item.Ext.TrimStart('.').ToUpperInvariant(),
                            DetectedDiscipline = "Пропущено при чтении",
                            Summary = $"Файл повреждён или защищён: {ex.Message}"
                        });
                    }

                    StampFileMeta(localBucket, item.Path, item.Info);
                    lock (mergeLock) MergeProjectBucket(project, localBucket);
                });

            if (cadBatch.Count > 0)
            {
                progress?.Report((Math.Min(processedCount, total), total, $"CAD из кэша: {cadFromCache} из {cadBatch.Count}"));
                ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Импорт CAD", $"Из кэша разбора: {cadFromCache} из {cadBatch.Count} файлов");
            }

            // 2. Параллельный разбор лёгких PDF (2 потока: 2 × 4 потока MKLDNN на 12 ядрах,
            //    пик ОЗУ ~2,5–3 ГБ вместо 3,5 ГБ при трёх предикторах)
            System.Threading.Tasks.Parallel.ForEach(
                lightPdfBatch,
                new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = 2 },
                item =>
                {
                    int cur = Interlocked.Increment(ref processedCount);
                    progress?.Report((cur, total, $"PDF: {item.Info.Name}"));

                    var localBucket = new UnifiedProjectModel();
                    try
                    {
                        ImportPdfFile(item.Path, localBucket, isBulkFolderImport);
                    }
                    catch (Exception ex)
                    {
                        localBucket.SourceFiles.Add(new LoadedSourceFile
                        {
                            FilePath = item.Path,
                            FileName = item.Info.Name,
                            FormatType = "PDF",
                            DetectedDiscipline = "Пропущено при чтении",
                            Summary = $"Ошибка чтения PDF: {ex.Message}"
                        });
                    }

                    StampFileMeta(localBucket, item.Path, item.Info);
                    lock (mergeLock) MergeProjectBucket(project, localBucket);
                });

            // 3. Крупные PDF (> 25 МБ, например 72 МБ ИЭИ) — по одному с очисткой памяти
            foreach (var item in heavyPdfBatch)
            {
                int cur = Interlocked.Increment(ref processedCount);
                progress?.Report((cur, total, $"Крупный том PDF: {item.Info.Name}"));
                try
                {
                    ImportPdfFile(item.Path, project, isBulkFolderImport);
                }
                catch (Exception ex)
                {
                    project.SourceFiles.Add(new LoadedSourceFile
                    {
                        FilePath = item.Path,
                        FileName = item.Info.Name,
                        FormatType = "PDF",
                        DetectedDiscipline = "Пропущено при чтении",
                        Summary = $"Ошибка чтения PDF: {ex.Message}"
                    });
                }
                StampSingleSourceMeta(project, item.Path, item.Info);
                GC.Collect(2, GCCollectionMode.Optimized, false);
            }

            // 4. Остальные форматы (XLSX, DOCX, MIF/TAB, XML, CSV)
            foreach (var item in otherBatch)
            {
                // Свои отчёты и таблица фактов — не данные проекта.
                // Иначе CSV фактов читается как «ведомость нагрузок» и в расчёт идут строки «Роль/Дата».
                if (IsOwnGeneratedReport(item.Path)) continue;

                int cur = Interlocked.Increment(ref processedCount);
                progress?.Report((cur, total, item.Info.Name));
                try
                {
                    switch (item.Ext)
                    {
                        case ".mif": ImportMapInfoMifFile(item.Path, project); break;
                        case ".tab": ImportMapInfoTabFile(item.Path, project); break;
                        case ".xlsx":
                        case ".xlsm": ImportExcelFile(item.Path, project); break;
                        case ".csv":
                        case ".txt": ImportTextTableFile(item.Path, project); break;
                        case ".docx": ImportDocxFile(item.Path, project); break;
                        case ".xml": ImportXmlFile(item.Path, project); break;
                    }
                }
                catch (Exception ex)
                {
                    project.SourceFiles.Add(new LoadedSourceFile
                    {
                        FilePath = item.Path,
                        FileName = item.Info.Name,
                        FormatType = item.Ext.TrimStart('.').ToUpperInvariant(),
                        DetectedDiscipline = "Пропущено при чтении",
                        Summary = $"Файл повреждён или защищён: {ex.Message}"
                    });
                }
                StampSingleSourceMeta(project, item.Path, item.Info);
            }

            if (project.CadEntities.Count > 0)
            {
                // Сшивка сетей и осей вынесена в аудит (StitchCadSegments в BtnRunAudit_Click),
                // чтобы схема открывалась сразу после импорта, без паузы в конце.
                RebuildLayerStates(project);
            }
        }

        private static void StampFileMeta(UnifiedProjectModel bucket, string path, FileInfo fi)
        {
            foreach (var src in bucket.SourceFiles)
            {
                if (src.FilePath.Equals(path, StringComparison.OrdinalIgnoreCase))
                {
                    src.FileSizeBytes = fi.Length;
                    src.LastWriteTimeUtc = fi.LastWriteTimeUtc;
                }
            }
        }

        private static void StampSingleSourceMeta(UnifiedProjectModel project, string path, FileInfo fi)
        {
            var addedSource = project.SourceFiles.FirstOrDefault(s => s.FilePath.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (addedSource != null)
            {
                addedSource.FileSizeBytes = fi.Length;
                addedSource.LastWriteTimeUtc = fi.LastWriteTimeUtc;
            }
        }

        private static void MergeProjectBucket(UnifiedProjectModel target, UnifiedProjectModel bucket)
        {
            if (bucket.SourceFiles.Count > 0) target.SourceFiles.AddRange(bucket.SourceFiles);
            if (bucket.CadEntities.Count > 0) target.CadEntities.AddRange(bucket.CadEntities);
            if (bucket.TextLabels.Count > 0) target.TextLabels.AddRange(bucket.TextLabels);
            if (bucket.ReportSections.Count > 0) target.ReportSections.AddRange(bucket.ReportSections);
            if (bucket.BalanceHolders.Count > 0) target.BalanceHolders.AddRange(bucket.BalanceHolders);
            if (bucket.ContractRisks.Count > 0) target.ContractRisks.AddRange(bucket.ContractRisks);

            foreach (var sl in bucket.SoilLayers)
            {
                if (!target.SoilLayers.Any(x => x.IgeCode == sl.IgeCode && x.SourceFile == sl.SourceFile))
                    target.SoilLayers.Add(sl);
            }

            if (!target.SenderHeader.IsExtractedFromDocs && bucket.SenderHeader.IsExtractedFromDocs)
            {
                target.SenderHeader.CompanyName = bucket.SenderHeader.CompanyName;
                target.SenderHeader.RequisitesLine = bucket.SenderHeader.RequisitesLine;
                target.SenderHeader.IsExtractedFromDocs = true;
            }
        }

        private sealed class CadCachePayload
        {
            public CadCachePayload() { }

            public bool WasFilteredOut { get; set; }
            public List<CadPolylineEntity> Entities { get; set; } = new();
            public List<CadTextLabel> Labels { get; set; } = new();
            public LoadedSourceFile? Source { get; set; }
        }


        private static readonly JsonSerializerOptions CadCacheJsonOptions = new()
        {
            IncludeFields = true,
            PreferredObjectCreationHandling = System.Text.Json.Serialization.JsonObjectCreationHandling.Populate
        };

        // Версии политики кэширования: при изменении правил (страницы OCR, белый список, фильтры)
        // достаточно поменять тег — старые записи перестанут находиться и перезапишутся.
        private const string CachePolicyTag = "cad-v4-explicit-point-entity";
        private const string PdfCachePolicyTag = "pdf-v6-full";

        private static bool _cacheCleanupDone;

        /// <summary>Удаляет записи кэшей старше 30 дней (вызывается один раз за сеанс).</summary>
        private static void CleanupExpiredCaches()
        {
            if (_cacheCleanupDone) return;
            _cacheCleanupDone = true;

            var cutoff = DateTime.UtcNow.AddDays(-30);
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            foreach (var sub in new[] { "CadParseCache_v1", "PdfTextCache_v1" })
            {
                try
                {
                    string dir = Path.Combine(localApp, "ExpertNormCAD", sub);
                    if (!Directory.Exists(dir)) continue;
                    foreach (var file in Directory.EnumerateFiles(dir))
                    {
                        try
                        {
                            if (File.GetLastWriteTimeUtc(file) < cutoff)
                                File.Delete(file);
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }

        private static string GetCadCacheFilePath(string sourcePath, FileInfo fi, bool isBulk)
        {
            string cacheDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ExpertNormCAD",
                "CadParseCache_v1");
            Directory.CreateDirectory(cacheDir);

            string rawKey = $"{sourcePath.ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{(isBulk ? 1 : 0)}|{CachePolicyTag}";
            byte[] hashBytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(rawKey));
            string hex = Convert.ToHexString(hashBytes)[..24];
            return Path.Combine(cacheDir, $"{hex}.json.gz");
        }

        private static bool TryLoadCadFromDiskCache(string sourcePath, FileInfo fi, bool isBulk, UnifiedProjectModel bucket)
        {
            try
            {
                string cacheFile = GetCadCacheFilePath(sourcePath, fi, isBulk);
                if (!File.Exists(cacheFile)) return false;

                using var fs = File.OpenRead(cacheFile);
                using var gz = new GZipStream(fs, CompressionMode.Decompress);
                var payload = JsonSerializer.Deserialize<CadCachePayload>(gz, CadCacheJsonOptions);
                if (payload == null) return false;

                if (payload.WasFilteredOut) return true;
                if (payload.Entities.Count > 0) bucket.CadEntities.AddRange(payload.Entities);
                if (payload.Labels.Count > 0) bucket.TextLabels.AddRange(payload.Labels);
                if (payload.Source != null) bucket.SourceFiles.Add(payload.Source);
                return true;
            }
            catch { return false; }
        }


        private static void SaveCadToDiskCache(string sourcePath, FileInfo fi, bool isBulk, UnifiedProjectModel bucket)
        {
            try
            {
                string cacheFile = GetCadCacheFilePath(sourcePath, fi, isBulk);
                bool filteredOut = bucket.CadEntities.Count == 0 && bucket.SourceFiles.Count == 0;
                var payload = new CadCachePayload
                {
                    WasFilteredOut = filteredOut,
                    Entities = bucket.CadEntities,
                    Labels = bucket.TextLabels,
                    Source = bucket.SourceFiles.FirstOrDefault()
                };

                using var fs = File.Create(cacheFile);
                using var gz = new GZipStream(fs, CompressionLevel.Fastest);
                JsonSerializer.Serialize(gz, payload, CadCacheJsonOptions);
            }
            catch { }
        }



        private static void EnrichNetworkSpecsFromText(CadPolylineEntity poly, string rawText)
        {
            if (string.IsNullOrWhiteSpace(rawText)) return;
            string s = rawText.ToLowerInvariant();

            var dMatch = RxDiameterSpec.Match(s);
            if (dMatch.Success && int.TryParse(dMatch.Groups.Cast<Group>().ElementAt(1).Value, out int diam) && diam >= 20 && diam <= 3500)
                poly.DiameterMm = diam;

            if (s.Contains("жб") || s.Contains("ж/б") || s.Contains("бетон")) poly.Material = "Ж/Б";
            else if (s.Contains("ст") || s.Contains("метал") || s.Contains("сталь")) poly.Material = "Металл (сталь)";
            else if (s.Contains("пнд") || s.Contains("пэ") || s.Contains("пласт") || s.Contains("пвх")) poly.Material = "ПНД / Полиэтилен";
            else if (s.Contains("чуг")) poly.Material = "Чугун";
            else if (s.Contains("асб") || s.Contains("а/ц")) poly.Material = "Асбестоцемент";
            else if (s.Contains("каб") || s.Contains("кл") || s.Contains("опт") || s.Contains("сип")) poly.Material = "Кабель";
        }

        

        public static void ImportFolder(
            string folderPath,
            UnifiedProjectModel project,
            IProgress<(int Current, int Total, string FileName)>? progress = null)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;

            CleanupExpiredCaches();

            var supportedExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ".dwg", ".dxf", ".mif", ".tab", ".pdf", ".xlsx", ".xlsm", ".csv", ".txt", ".docx", ".xml"
            };

            var rawFiles = Directory.EnumerateFiles(folderPath, "*.*", SearchOption.AllDirectories)
                .Where(f => supportedExts.Contains(Path.GetExtension(f)))
                .Where(f => !IsJunkOrBackupPath(f))
                .Where(f => !IsOwnGeneratedReport(f))
                .ToList();

            var allFiles = DeduplicateProjectFiles(rawFiles, out var foreignCodeWarnings);
            foreach (var warning in foreignCodeWarnings)
            {
                project.AuditResults.Add(new AuditIssueAndImprovement
                {
                    Severity = IssueSeverity.Critical,
                    Category = IssueCategory.NormativesAndText,
                    Location = "Имена файлов комплекта / титулы",
                    NormativeReference = "ГОСТ Р 21.101-2020, ПП РФ № 87",
                    ProblemDescription = warning,
                    WasValue = "Посторонний шифр в имени файла",
                    ProposedImprovement = "Привести шифр в имени файла и на титуле к основному шифру комплекта.",
                    SourceFileName = Path.GetFileName(warning),
                    ActionButtonTitle = "Проверить шифр",
                    ActionCode = "CHECK_PROJECT_CODE"
                });
            }

            project.ProjectName = Path.GetFileName(folderPath);
            ImportFiles(allFiles, project, progress, isBulkFolderImport: true);
        }

        /// <summary>Отчёты и выгрузки самой программы не являются томами комплекта.</summary>
        private static bool IsOwnGeneratedReport(string path)
        {
            string name = Path.GetFileName(path).ToLowerInvariant();
            return name.StartsWith("сводный_отчет") ||
                   name.StartsWith("ведомость_исправлений") ||
                   name.StartsWith("пакет_пд_для_ии") ||
                   name.StartsWith("факты_");
        }

        private static readonly HashSet<string> _realArchiveExts = new(StringComparer.OrdinalIgnoreCase)
        {
            ".zip", ".rar", ".7z", ".tar", ".gz", ".bz2", ".xz"
        };

        private static bool IsLikelyRealArchive(string path)
            => _realArchiveExts.Contains(Path.GetExtension(path));

        private static readonly HashSet<string> _openXmlJunkNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "[content_types].xml", "core.xml", "app.xml", "custom.xml",
            "sharedstrings.xml", "styles.xml", "workbook.xml", "calcchain.xml",
            "document.xml", "settings.xml", "fonttable.xml", "websettings.xml",
            "numbering.xml", "footnotes.xml", "endnotes.xml", "theme1.xml",
            "header1.xml", "header2.xml", "header3.xml", "header4.xml", "header5.xml",
            "footer1.xml", "footer2.xml", "footer3.xml"
        };

        private static readonly Regex RxOpenXmlPartName = new(
            @"^(?:sheet\d+|item\d+|itemprops\d+|externallink\d+)\.xml$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxTempPageSlice = new(
            @"^страницы\s*_",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static bool IsJunkOrBackupPath(string filePath, bool isExtractedTemp = false)
        {
            string low = filePath.ToLowerInvariant();
            string name = Path.GetFileName(filePath).ToLowerInvariant();

            if (name.StartsWith("~$") || name.StartsWith(".~") || name.EndsWith(".bak") || name.EndsWith(".tmp"))
                return true;

            // Внутренности OpenXML отсекаем ТОЛЬКО внутри папок временной распаковки архивов
            if (isExtractedTemp)
            {
                if (_openXmlJunkNames.Contains(name) || RxOpenXmlPartName.IsMatch(name))
                    return true;
                if (low.Contains(@"\docprops\") || low.Contains(@"\customxml\") || low.Contains(@"\worksheets\") ||
                    low.Contains(@"\externallinks\") || low.Contains(@"\xl\") || low.Contains(@"\word\") || low.Contains(@"\theme\"))
                    return true;
            }

            if (name.Contains("_recover") || name.Contains("без нуме") || name.Contains("без_нуме") || RxTempPageSlice.IsMatch(name))
                return true;

            if (low.Contains(@"\архив\") || low.Contains(@"\старые\") || low.Contains(@"\old\") ||
                low.Contains(@"\backup\") || low.Contains(@"\корзина\") || low.Contains(@"\исходники\"))
                return true;

            return false;
        }





        private static readonly Regex RxCleanFileStem = new(
            @"(?:\s*\(\d+\)|\s*-\s*копия|\s*копия|\s*_copy|\s*изм\.?\s*\d+|\s*rev\.?\s*\d+)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxMultiSpace = new(@"\s+", RegexOptions.Compiled);
        private static readonly Regex RxDiameterSpec = new(@"(?:d=|dn|ø|ф|д=|жб|ст|пнд)\s*(\d{2,4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RxFullBookVolumes = new(
            @"(?<![А-ЯЁA-Z0-9])(?:ИГИ|ИГМИ|ИГДИ|ИЭИ|РО\d|ПЗ|ПБ|ТКР|ПОС|ОДД|ТБЭ|ОТБ|ТУ|КАЦ|ТЗ|Заключен\w*|Решени\w*)(?![А-ЯЁA-Z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxSurveyPdfVolume = new(
            @"(?<![А-ЯЁA-Z0-9])(?:ИГИ|ИГМИ|ИГДИ|ИЭИ)(?![А-ЯЁA-Z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxCorePdfVolume = new(
            @"(?<![А-ЯЁA-Z0-9])(?:ИГИ|ИГМИ|ИГДИ|ИЭИ|РО\d|ПЗ|ПБ|ТКР|ООС|ПОС|ОДД|ТБЭ|КАЦ|ТУ|ТЗ|Заключен\w*|Решени\w*)(?![А-ЯЁA-Z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RxCompanyHeader = new(@"(ООО|АО|ПАО|ИП)\s*[«""][^»""\r\n]{2,60}[»""]", RegexOptions.Compiled);
        private static readonly Regex RxInnHeader = new(@"ИНН\s*[:№]?\s*\d{10,12}", RegexOptions.Compiled);
        private static readonly Regex RxIncomingRef = new(@"(?:исх.?|на\s*№|№)\s*([0-9А-Яа-яA-Za-z-/.]+)\sот\s(\d{2}.\d{2}.\d{4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RxIgeCode = new(@"ИГЭ[-\s]*(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RxNonNumeric = new(@"[^\d.-]", RegexOptions.Compiled);

        private static List<string> DeduplicateProjectFiles(List<string> files, out List<string> foreignCodeWarnings)
        {
            foreignCodeWarnings = new List<string>();
            var preFiltered = ExpertNormCAD.Engines.DossierHarvesterEngine.DeduplicateByNormalizedRussianTitle(files);
            var seenKey = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenSizeAndCore = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var codeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in preFiltered)
            {
                var m = Regex.Match(Path.GetFileName(p), @"\b(\d{2}\.\d{3}-\d{2})\b");
                if (m.Success)
                {
                    codeCounts.TryGetValue(m.Groups[1].Value, out int c);
                    codeCounts[m.Groups[1].Value] = c + 1;
                }
            }
            string? dominantCode = codeCounts.OrderByDescending(kv => kv.Value).FirstOrDefault().Key;
            int dominantCount = dominantCode != null ? codeCounts[dominantCode] : 0;

            var fileInfos = new List<FileInfo>(preFiltered.Count);
            foreach (var p in preFiltered)
            {
                if (IsJunkOrBackupPath(p, isExtractedTemp: false)) continue;
                var fi = new FileInfo(p);
                if (!fi.Exists || fi.Length == 0) continue;

                // Не выбрасываем файл с чужим шифром, а фиксируем его для отчёта аудита
                if (dominantCount >= 5 && dominantCode != null)
                {
                    var m = Regex.Match(fi.Name, @"\b(\d{2}\.\d{3}-\d{2})\b");
                    if (m.Success && !m.Groups[1].Value.Equals(dominantCode, StringComparison.OrdinalIgnoreCase))
                    {
                        foreignCodeWarnings.Add($"Файл «{fi.Name}» имеет посторонний шифр {m.Groups[1].Value} (основной шифр комплекта: {dominantCode})");
                    }
                }

                fileInfos.Add(fi);
            }

            fileInfos.Sort((a, b) =>
            {
                int pa = a.FullName.Contains("!На подпись", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
                int pb = b.FullName.Contains("!На подпись", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
                if (pa != pb) return pa.CompareTo(pb);
                return b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc);
            });

            var result = new List<string>(fileInfos.Count);
            foreach (var fi in fileInfos)
            {
                string ext = fi.Extension.ToLowerInvariant();
                string stem = Path.GetFileNameWithoutExtension(fi.Name);

                string cleanStem = Regex.Replace(stem, @"^Раздел\s*ПД\s*№\s*[\d.]+\s*", "", RegexOptions.IgnoreCase);
                cleanStem = Regex.Replace(cleanStem, @"(?:[\s._-]*изм\.?\s*\d+|[\s._-]*пр|\s*\(\d+\)|\s*-\s*копия|\s*копия|\s*_copy|\s*_recover|\s*_без\s*нуме\w*)+$", "", RegexOptions.IgnoreCase).Trim();
                cleanStem = RxMultiSpace.Replace(cleanStem, " ");

                if (!seenSizeAndCore.Add($"{cleanStem}|{ext}|{fi.Length}"))
                    continue;

                if (!seenKey.Add($"{cleanStem}|{ext}"))
                    continue;

                result.Add(fi.FullName);
            }
            return result;
        }









        private static readonly string[] _cadDetailFileMarkers =
        {
            "узел", "узлы", "детал", "разрез", "сечен", "поперечн",
            "профиль", "продольн", "специф", "ведомост", "таблиц",
            "титул", "облож", "схема_знак", "знаки_одд", "армир", "опалуб", "штамп", "рамк"
        };

        /// <summary>
        /// Проверяет по имени файла, является ли DWG/DXF листом деталей, узлов, разрезов или ведомостей,
        /// который не нужно грузить на сводный 3D-план при массовом импорте папки.
        /// </summary>
        public static bool IsCadDetailSheetByFileName(string filePath)
        {
            string name = Path.GetFileNameWithoutExtension(filePath).ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(name)) return true;

            foreach (var marker in _cadDetailFileMarkers)
            {
                if (name.Contains(marker, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Фильтрует распарсенные сущности DWG/DXF при импорте папки:
        /// оставляет только сущности в геодезических координатах МСК (|X| >= 50 000, |Y| >= 50 000).
        /// Если весь чертёж выполнен в локальных координатах листа (0..5000), возвращает false (чертёж пропускается).
        /// </summary>
        public static bool TryFilterMskPlanEntities(
            List<CadPolylineEntity> parsedEntities,
            int textCharsInFile,
            bool isBulkFolderImport,
            out List<CadPolylineEntity> filteredEntities)
        {
            filteredEntities = parsedEntities;
            if (!isBulkFolderImport || parsedEntities.Count == 0)
                return parsedEntities.Count > 0;

            var mskEntities = new List<CadPolylineEntity>(parsedEntities.Count);
            int totalVertices = 0;
            double minX = double.MaxValue, maxX = double.MinValue;
            double minY = double.MaxValue, maxY = double.MinValue;

            foreach (var en in parsedEntities)
            {
                bool hasMskPoint = false;
                var pts = en.Points;
                for (int i = 0; i < pts.Count; i++)
                {
                    double x = pts[i].X;
                    double y = pts[i].Y;
                    if (double.IsNaN(x) || double.IsNaN(y)) continue;

                    double ax = Math.Abs(x), ay = Math.Abs(y);
                    if (ax >= 50_000.0 && ay >= 50_000.0 && ax < 10_000_000.0 && ay < 10_000_000.0)
                    {
                        hasMskPoint = true;
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                    }
                }

                if (hasMskPoint)
                {
                    mskEntities.Add(en);
                    totalVertices += pts.Count;
                }
            }

            int loadScore = mskEntities.Count + (totalVertices / 3) + (textCharsInFile / 10);

            if (mskEntities.Count < 15 || loadScore < 200 || (maxX - minX) < 12.0 && (maxY - minY) < 12.0)
            {
                filteredEntities = new List<CadPolylineEntity>();
                return false;
            }

            filteredEntities = mskEntities;
            return true;
        }





        private static void ImportCadFile(string path, UnifiedProjectModel project, bool isBulkFolderImport = false)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            string fileName = Path.GetFileName(path);
            long fileSizeMb = new FileInfo(path).Length / (1024 * 1024);
            int addedEntities = 0;

            if (isBulkFolderImport && (ext == ".dwg" || ext == ".dxf") && IsCadDetailSheetByFileName(path))
            {
                ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Импорт CAD", $"Автофильтр папки: пропущен лист деталей/разреза {fileName}");
                return;
            }

            int addedStart = project.CadEntities.Count;
            int labelsStart = project.TextLabels.Count;

            if (ext == ".dxf" && fileSizeMb > 25 && !ExpertNormCAD.Engines.FastDxfReader.IsBinaryDxf(path))
            {
                addedEntities = StreamReadAsciiDxf(path, project);
            }
            else
            {
                try
                {
                    CadDocument doc = ext == ".dwg"
                        ? DwgReader.Read(path, new DwgReaderConfiguration { Failsafe = true })
                        : DxfReader.Read(path, new DxfReaderConfiguration { Failsafe = true });

                    void AddEntity(Entity ent, BlockXf xf, string? inheritedLayer, int depth)
                    {
                        string layer = string.IsNullOrWhiteSpace(ent.Layer?.Name) || ent.Layer.Name == "0"
                            ? (inheritedLayer ?? "0")
                            : ent.Layer.Name;

                        if (ent is Insert ins && ins.Block != null && depth < 4)
                        {
                            double sx = Math.Abs(ins.XScale) < 1e-9 ? 1.0 : ins.XScale;
                            double sy = Math.Abs(ins.YScale) < 1e-9 ? 1.0 : ins.YScale;
                            var child = xf.Compose(sx, sy, ins.Rotation,
                                ins.InsertPoint.X, ins.InsertPoint.Y, ins.InsertPoint.Z);
                            foreach (var sub in ins.Block.Entities)
                                AddEntity(sub, child, layer, depth + 1);
                            return;
                        }

                        var (netType, isEng) = ClassifyLayer(layer);

                        if (ent is TextEntity textEnt)
                        {
                            var tp = xf.Apply(textEnt.InsertPoint.X, textEnt.InsertPoint.Y, textEnt.InsertPoint.Z);
                            if (!string.IsNullOrWhiteSpace(textEnt.Value))
                                project.TextLabels.Add(new CadTextLabel
                                {
                                    Text = textEnt.Value.Trim(),
                                    X = tp.X, Y = tp.Y, Z = tp.Z,
                                    Height = textEnt.Height,
                                    RotationDeg = textEnt.Rotation * 180.0 / Math.PI,
                                    LayerName = layer,
                                    SourceFile = fileName
                                });
                            return;
                        }
                        if (ent is MText mtext)
                        {
                            var tp = xf.Apply(mtext.InsertPoint.X, mtext.InsertPoint.Y, mtext.InsertPoint.Z);
                            string value = string.IsNullOrWhiteSpace(mtext.PlainText) ? mtext.Value : mtext.PlainText;
                            if (!string.IsNullOrWhiteSpace(value))
                                project.TextLabels.Add(new CadTextLabel
                                {
                                    Text = value.Trim(),
                                    X = tp.X, Y = tp.Y, Z = tp.Z,
                                    Height = mtext.Height,
                                    RotationDeg = mtext.Rotation * 180.0 / Math.PI,
                                    LayerName = layer,
                                    SourceFile = fileName
                                });
                            return;
                        }

                        if (ent is Hatch hatch && hatch.Paths.Count <= 50)
                        {
                            foreach (var path in hatch.Paths)
                            {
                                var hp = new List<(double X, double Y, double Z)>();
                                if (path.IsPolyline)
                                {
                                    foreach (var edge in path.Edges)
                                        if (edge is Hatch.BoundaryPath.Polyline pl)
                                            foreach (var v in pl.Vertices)
                                                hp.Add(xf.Apply(v.X, v.Y, v.Z));
                                }
                                else
                                {
                                    foreach (var edge in path.Edges)
                                        if (edge is Hatch.BoundaryPath.Line ln)
                                        {
                                            var a = xf.Apply(ln.Start.X, ln.Start.Y, 0);
                                            var b = xf.Apply(ln.End.X, ln.End.Y, 0);
                                            if (hp.Count == 0) hp.Add(a);
                                            hp.Add(b);
                                        }
                                }
                                if (hp.Count < 3) continue;
                                var hatchPoly = new CadPolylineEntity
                                {
                                    HandleId = ent.Handle.ToString("X"),
                                    LayerName = layer,
                                    SourceFileName = fileName,
                                    NetworkType = netType,
                                    WorkStatus = CadLayerState.DetectStatusFromLayerName(layer),
                                    IsEngineeringNetwork = isEng,
                                    BalanceHolder = DetectHolderByNetwork(netType)
                                };
                                foreach (var p in hp) { hatchPoly.Points.Add((p.X, p.Y)); hatchPoly.PointZ.Add(p.Z); }
                                if (Math.Abs(hatchPoly.Points[0].X - hatchPoly.Points[^1].X) > 1e-6 ||
                                    Math.Abs(hatchPoly.Points[0].Y - hatchPoly.Points[^1].Y) > 1e-6)
                                {
                                    hatchPoly.Points.Add(hatchPoly.Points[0]);
                                    hatchPoly.PointZ.Add(hatchPoly.PointZ[0]);
                                }
                                project.CadEntities.Add(hatchPoly);
                                addedEntities++;
                            }
                            return;
                        }

                        var poly = new CadPolylineEntity
                        {
                            HandleId = ent.Handle.ToString("X"),
                            LayerName = layer,
                            SourceFileName = fileName,
                            NetworkType = netType,
                            WorkStatus = CadLayerState.DetectStatusFromLayerName(layer),
                            IsEngineeringNetwork = isEng,
                            BalanceHolder = DetectHolderByNetwork(netType)
                        };
                        EnrichNetworkSpecsFromText(poly, layer);

                        if (ent is LwPolyline lw)
                        {
                            foreach (var v in lw.Vertices)
                            {
                                var p = xf.Apply(v.Location.X, v.Location.Y, lw.Elevation);
                                poly.Points.Add((p.X, p.Y));
                                poly.PointZ.Add(p.Z);
                            }
                        }
                        else if (ent is Polyline2D p2d)
                        {
                            foreach (var v in p2d.Vertices)
                            {
                                var p = xf.Apply(v.Location.X, v.Location.Y, v.Location.Z);
                                poly.Points.Add((p.X, p.Y));
                                poly.PointZ.Add(p.Z);
                            }
                        }
                        else if (ent is Line line)
                        {
                            var p1 = xf.Apply(line.StartPoint.X, line.StartPoint.Y, line.StartPoint.Z);
                            var p2 = xf.Apply(line.EndPoint.X, line.EndPoint.Y, line.EndPoint.Z);
                            poly.Points.Add((p1.X, p1.Y));
                            poly.Points.Add((p2.X, p2.Y));
                            poly.PointZ.Add(p1.Z);
                            poly.PointZ.Add(p2.Z);
                        }
                        else if (ent is ACadSharp.Entities.Point pt)
                        {
                            poly.IsSurveyPoint = true;
                            var p = xf.Apply(pt.Location.X, pt.Location.Y, pt.Location.Z);
                            poly.Points.Add((p.X, p.Y));
                            poly.PointZ.Add(p.Z);
                            // ACadSharp normalizes a missing DXF group 30 to zero; only non-zero Z is unambiguous here.
                            poly.PointZIsExplicit.Add(Math.Abs(p.Z) > 1e-6);
                        }
                        else return;

                        if (poly.Points.Count >= 2 || (poly.Points.Count == 1 && ent is ACadSharp.Entities.Point))
                        {
                            project.CadEntities.Add(poly);
                            addedEntities++;
                        }
                    }

                    var rootTransform = new BlockXf();
                    foreach (var ent in doc.Entities)
                        AddEntity(ent, rootTransform, null, 0);
                }
                catch
                {
                    if (ext == ".dxf")
                        addedEntities = StreamReadAsciiDxf(path, project);
                }
            }

            if (ext == ".dxf") ApplyExpertNormDxfMetadata(path, project, addedStart);

            int textChars = 0;
            for (int i = labelsStart; i < project.TextLabels.Count; i++)
                textChars += project.TextLabels[i].Text?.Length ?? 0;

            if (isBulkFolderImport && (ext == ".dwg" || ext == ".dxf") && project.CadEntities.Count > addedStart)
            {
                var fileEntities = project.CadEntities.GetRange(addedStart, project.CadEntities.Count - addedStart);

                // Survey POINT entities are source measurements, not drawing-sheet clutter.
                // Keep them even when a folder import's plan-sheet heuristic rejects the
                // surrounding CAD geometry (or the file contains fewer than 15 entities).
                // This is intentionally lossless: CRS/domain validation happens downstream.
                var surveyPointEntities = fileEntities
                    .Where(entity => entity.IsSurveyPoint &&
                                     entity.Points.Count == 1 &&
                                     entity.PointZ.Count == 1)
                    .ToList();
                var planEntities = fileEntities
                    .Where(entity => !entity.IsSurveyPoint)
                    .ToList();

                var validPlanEntities = new List<CadPolylineEntity>();
                if (planEntities.Count > 0)
                    TryFilterMskPlanEntities(planEntities, textChars, true, out validPlanEntities);

                var retainedEntities = new List<CadPolylineEntity>(validPlanEntities.Count + surveyPointEntities.Count);
                retainedEntities.AddRange(validPlanEntities);
                retainedEntities.AddRange(surveyPointEntities);

                if (retainedEntities.Count == 0)
                {
                    project.CadEntities.RemoveRange(addedStart, project.CadEntities.Count - addedStart);
                    if (project.TextLabels.Count > labelsStart)
                        project.TextLabels.RemoveRange(labelsStart, project.TextLabels.Count - labelsStart);
                    addedEntities = 0;
                    ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Импорт CAD", $"Отсеян мелкий/пустой лист (<200 ед. нагрузки): {fileName}");
                    return;
                }

                if (retainedEntities.Count != fileEntities.Count)
                {
                    project.CadEntities.RemoveRange(addedStart, project.CadEntities.Count - addedStart);
                    project.CadEntities.AddRange(retainedEntities);
                    addedEntities = retainedEntities.Count;
                }
            }

            project.SourceFiles.Add(new LoadedSourceFile
            {
                FilePath = path,
                FileName = fileName,
                FormatType = ext.TrimStart('.').ToUpperInvariant(),
                DetectedDiscipline = $"Чертежи ({fileSizeMb} МБ)",
                Summary = $"Загружено линейных объектов: {addedEntities}"
            });
        }


        /// <summary>
        /// Потоковое чтение больших ASCII DXF (сотни МБ). В отличие от старой версии:
        /// сохраняет отметку Z (коды 30/31 и elevation 38 у LWPOLYLINE), читает POINT и
        /// старые POLYLINE/VERTEX, не превращает точки вставки TEXT/MTEXT/INSERT в геометрию.
        /// </summary>
        private static int StreamReadAsciiDxf(string path, UnifiedProjectModel project)
        {
            return ExpertNormCAD.Engines.FastDxfReader.Read(path, project, ClassifyLayer, DetectHolderByNetwork, EnrichNetworkSpecsFromText);
        }

        private static void ApplyExpertNormDxfMetadata(string path, UnifiedProjectModel project, int startIndex)
        {
            try
            {
                if (ExpertNormCAD.Engines.FastDxfReader.IsBinaryDxf(path)) return;
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                var byHandle = project.CadEntities.Skip(startIndex)
                    .Where(e => !string.IsNullOrWhiteSpace(e.HandleId))
                    .GroupBy(e => e.HandleId, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                if (byHandle.Count == 0) return;
                using var reader = new StreamReader(path, Encoding.GetEncoding(1251), true);
                string handle = string.Empty;
                bool inApp = false;
                var data = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                void Apply()
                {
                    if (inApp && byHandle.TryGetValue(handle, out var entity))
                    {
                        if (data.TryGetValue("EN_CODE", out var v)) entity.Material = v;
                        if (data.TryGetValue("EN_ID", out v)) entity.HandleId = v;
                        if (data.TryGetValue("EN_LAYER", out v)) entity.LayerName = v;
                        if (data.TryGetValue("EN_BLOCK", out v)) entity.BlockName = v;
                        if (data.TryGetValue("EN_FIELD", out v)) entity.FieldSemantics = v;
                        if (data.TryGetValue("EN_STATUS", out v) && Enum.TryParse(v, true, out EngineeringWorkStatus status)) entity.WorkStatus = status;
                        if (data.TryGetValue("EN_HOLDER", out v)) entity.BalanceHolder = v;
                        if (data.TryGetValue("EN_EXT_CODE", out v)) entity.ExternalCode = v;
                        if (data.TryGetValue("EN_CODE_SYS", out v)) entity.ExternalCodeSystem = v;
                        if (data.TryGetValue("EN_NORM", out v)) entity.NormativeSymbolNumber = v;
                        if (data.TryGetValue("EN_NORM_SRC", out v)) entity.NormativeSource = v;
                        if (data.TryGetValue("EN_Z_MASK", out v))
                        {
                            entity.PointZIsExplicit.Clear();
                            foreach (char c in v) entity.PointZIsExplicit.Add(c == '1');
                        }
                    }
                    handle = string.Empty; inApp = false; data.Clear();
                }
                string? codeLine;
                while ((codeLine = reader.ReadLine()) != null)
                {
                    string? valueLine = reader.ReadLine();
                    if (valueLine == null) break;
                    if (!int.TryParse(codeLine.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int code)) continue;
                    string value = valueLine.Trim();
                    if (code == 0) { Apply(); }
                    else if (code == 5) handle = value;
                    else if (code == 1001) inApp = value.Equals("EXPERTNORMCAD", StringComparison.OrdinalIgnoreCase);
                    else if (inApp && code == 1000)
                    {
                        int split = value.IndexOf('=');
                        if (split > 0) data[value.Substring(0, split)] = value.Substring(split + 1);
                    }
                }
                Apply();
            }
            catch (Exception ex)
            {
                ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("DXF XDATA", "Не удалось восстановить семантику ExpertNormCAD: " + ex.Message);
            }
        }
        private static void ImportMapInfoTabFile(string path, UnifiedProjectModel project)
        {
            string mifPath = Path.ChangeExtension(path, ".mif");
            if (File.Exists(mifPath))
            {
                ImportMapInfoMifFile(mifPath, project);
                var importedSource = project.SourceFiles.LastOrDefault(sf => string.Equals(sf.FilePath, mifPath, StringComparison.OrdinalIgnoreCase));
                if (importedSource != null)
                {
                    importedSource.FilePath = path;
                    importedSource.FileName = Path.GetFileName(path);
                    importedSource.FormatType = "MapInfo TAB + MIF/MID";
                    importedSource.Summary += " Геометрия прочитана из парного MIF/MID.";
                }
                return;
            }

            project.SourceFiles.Add(new LoadedSourceFile
            {
                FilePath = path,
                FileName = Path.GetFileName(path),
                FormatType = "MapInfo TAB",
                DetectedDiscipline = "ГИС-слой MapInfo",
                Summary = "Для чтения геометрии TAB сохраните слой в MapInfo как .MIF/.MID рядом с файлом."
            });
        }

        private static void ImportMapInfoMifFile(string path, UnifiedProjectModel project)
        {
            Engines.DigitalMapInterchangeEngine.ImportMapInfo(path, project);
        }

        private sealed class PdfCachePayload
        {
            public PdfCachePayload() { }

            public string Discipline { get; set; } = string.Empty;
            public string Summary { get; set; } = string.Empty;
            public List<ReportDocumentSection> Sections { get; set; } = new();
        }

        private static string GetPdfCacheFilePath(string sourcePath, FileInfo fi, bool isBulk)
        {
            string cacheDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "ExpertNormCAD",
                "PdfTextCache_v1");
            Directory.CreateDirectory(cacheDir);

            string rawKey = $"{sourcePath.ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{(isBulk ? 1 : 0)}|{PdfCachePolicyTag}";
            byte[] hashBytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(rawKey));
            return Path.Combine(cacheDir, $"{Convert.ToHexString(hashBytes)[..24]}.json.gz");
        }

        private static void ImportPdfFile(string path, UnifiedProjectModel project, bool isBulkFolderImport = false)
        {
            string fileName = Path.GetFileName(path);
            var fi = new FileInfo(path);
            string cacheFile = GetPdfCacheFilePath(path, fi, isBulkFolderImport);

            // 1. Быстрая загрузка из дискового кэша (включая ранее выполненный OCR)
            if (File.Exists(cacheFile))
            {
                try
                {
                    using var fs = File.OpenRead(cacheFile);
                    using var gz = new GZipStream(fs, CompressionMode.Decompress);
                    var cached = JsonSerializer.Deserialize<PdfCachePayload>(gz);
                    if (cached != null && cached.Sections.Count > 0)
                    {
                        var sbCached = new StringBuilder();
                        foreach (var sec in cached.Sections)
                        {
                            project.ReportSections.Add(sec);
                            if (!string.IsNullOrEmpty(sec.RawText))
                            {
                                sbCached.AppendLine(sec.RawText);
                                ExtractNumericalDataFromText(sec.RawText, fileName, project);
                            }
                        }
                        string fullCached = sbCached.ToString();
                        ExtractSenderHeaderFromDocument(fullCached, project);
                        ExtractCorrespondenceAndContracts(fullCached, fileName, project);
                        project.SourceFiles.Add(new LoadedSourceFile
                        {
                            FilePath = path,
                            FileName = fileName,
                            FormatType = "PDF",
                            DetectedDiscipline = cached.Discipline,
                            Summary = cached.Summary + " [из кэша]"
                        });
                        ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Импорт PDF", $"Из кэша: {fileName}");
                        return;
                    }
                }
                catch { /* при сбое кэша читаем заново */ }
            }

            // 2. Полное чтение PDF (до 250 стр. текстового слоя) + машинное зрение для ключевых томов и ТУ
            using var pdf = PdfDocument.Open(path);
            int pageCount = pdf.NumberOfPages;
            int pagesToRead = pageCount;
            var fullText = new StringBuilder();
            var localSections = new List<ReportDocumentSection>(pagesToRead);
            bool garbledPdf = false;

            for (int i = 1; i <= pagesToRead; i++)
            {
                var page = pdf.GetPage(i);
                string text = page.Text ?? string.Empty;
                if (IsGarbledPdfText(text)) garbledPdf = true;
                fullText.AppendLine(text);

                var sec = new ReportDocumentSection
                {
                    SourceFile = fileName,
                    PageOrSectionNumber = i,
                    Title = $"Страница {i}",
                    RawText = text
                };
                localSections.Add(sec);
                project.ReportSections.Add(sec);
                ExtractNumericalDataFromText(text, fileName, project);
            }

            string combined = fullText.ToString();
            bool usedOcr = false;
            bool ocrSkippedForOfficeTwin = false;
            bool ocrSkippedNonCoreBulk = false;
            int ocrPageLimitUsed = 0;

            if (combined.Trim().Length < 200 || garbledPdf)
            {
                if (HasOfficeTwinForPdf(path, project))
                {
                    ocrSkippedForOfficeTwin = true;
                }
                else
                {
                    bool isCoreVolume = RxCorePdfVolume.IsMatch(fileName);
                    if (isBulkFolderImport && !isCoreVolume)
                    {
                        ocrSkippedNonCoreBulk = true;
                    }
                    else
                    {
                        // Без потолка: читаем ВЕСЬ том целиком.
                        int ocrPageLimit = pageCount;
                        ocrPageLimitUsed = ocrPageLimit;
                        var ocrStats = ExpertNormCAD.Engines.NeuralVisionOcrEngine.BeginFileOcrStats();
                        string ocrText;
                        try
                        {
                            ocrText = ExpertNormCAD.Engines.NeuralVisionOcrEngine.ExtractTextWithVision(
                                path, ocrPageLimit, System.Threading.CancellationToken.None);
                        }
                        finally
                        {
                            ExpertNormCAD.Engines.NeuralVisionOcrEngine.EndFileOcrStats();
                        }

                        if (ocrStats != null && (ocrStats.LowReadabilityPages.Count > 0 || ocrStats.UnreadableLinesDroppedCount >= 5))
                        {
                            string pagesNote = ocrStats.LowReadabilityPages.Count > 0
                                ? $"Слабочитаемые листы: {string.Join(", ", ocrStats.LowReadabilityPages.Take(6))}. "
                                : string.Empty;

                            lock (project.AuditResults)
                            {
                                project.AuditResults.Add(new AuditIssueAndImprovement
                                {
                                    Severity = IssueSeverity.Warning,
                                    Category = IssueCategory.NormativesAndText,
                                    Location = fileName,
                                    ProblemDescription = $"Отчёт качества OCR: дешифровано токенов: {ocrStats.DecryptedTokensCount}, " +
                                                         $"прочитано боковых штампов: {ocrStats.StampStripsReadCount}, " +
                                                         $"восстановлено поворотом 90°/270°: {ocrStats.RotatedPagesRecoveredCount}. " +
                                                         $"{pagesNote}Не удалось расшифровать строк штампов/рамок (отброшено как графический шум): {ocrStats.UnreadableLinesDroppedCount}.",
                                    NormativeReference = "Приказ Минстроя № 783/пр (читаемость сканов ≥ 300 dpi)"
                                });
                            }
                        }
                        if (!string.IsNullOrWhiteSpace(ocrText))
                        {
                            fullText.AppendLine(ocrText);
                            combined = fullText.ToString();
                            var ocrSec = new ReportDocumentSection
                            {
                                SourceFile = fileName,
                                PageOrSectionNumber = 1,
                                Title = $"OCR машинного зрения (до {ocrPageLimit} стр.)",
                                RawText = ocrText
                            };
                            localSections.Add(ocrSec);
                            project.ReportSections.Add(ocrSec);
                            ExtractNumericalDataFromText(ocrText, fileName, project);
                            usedOcr = true;
                        }
                    }
                }
            }

            ExtractSenderHeaderFromDocument(combined, project);
            ExtractCorrespondenceAndContracts(combined, fileName, project);

            string discipline = DetectDisciplineByFileNameAndText(fileName, combined);
            string summary = $"Прочитано страниц: {pagesToRead} из {pageCount}"
                + (usedOcr ? (ocrPageLimitUsed > 0 ? $" + OCR ({ocrPageLimitUsed} стр.)" : " + OCR") : (ocrSkippedForOfficeTwin ? " (OCR пропущен: есть Word/Excel)" : (ocrSkippedNonCoreBulk ? " (OCR пропущен: второстепенный файл)" : "")));

            project.SourceFiles.Add(new LoadedSourceFile
            {
                FilePath = path,
                FileName = fileName,
                FormatType = "PDF",
                DetectedDiscipline = discipline,
                Summary = summary
            });

            // 3. Сохраняем результат (включая OCR) в GZip-кэш
            try
            {
                using var fs = File.Create(cacheFile);
                using var gz = new GZipStream(fs, CompressionLevel.Fastest);
                JsonSerializer.Serialize(gz, new PdfCachePayload
                {
                    Discipline = discipline,
                    Summary = summary,
                    Sections = localSections
                });
            }
            catch { }
        }


        /// <summary>
        /// Проверяет, есть ли для этого PDF Word/Excel-двойник: рядом в папке
        /// или среди уже загруженных в проект файлов.
        /// </summary>
        private static bool HasOfficeTwinForPdf(string pdfPath, UnifiedProjectModel project)
        {
            var file = new FileInfo(pdfPath);
            if (ExpertNormCAD.Engines.DossierHarvesterEngine.HasOfficeTwinWithSameKey(file)) return true;

            string stem = Path.GetFileNameWithoutExtension(pdfPath);
            foreach (var src in project.SourceFiles)
            {
                string ext = Path.GetExtension(src.FileName).ToLowerInvariant();
                if (ext != ".docx" && ext != ".xlsx" && ext != ".xlsm") continue;
                if (string.Equals(Path.GetFileNameWithoutExtension(src.FileName), stem, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private static bool IsGarbledPdfText(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length < 40) return true;
            int validLetters = 0;
            int weirdChars = 0;
            foreach (char ch in text)
            {
                if ((ch >= 'А' && ch <= 'я') || ch == 'Ё' || ch == 'ё' || char.IsLetterOrDigit(ch))
                    validLetters++;
                else if (ch == '\uFFFD' || (ch < 32 && ch != '\r' && ch != '\n' && ch != '\t') || (ch >= 0x0080 && ch <= 0x024F))
                    weirdChars++;
            }
            double validRatio = (double)validLetters / text.Length;
            double weirdRatio = (double)weirdChars / text.Length;
            return validRatio < 0.35 || weirdRatio > 0.08;
        }

        private static void ImportExcelFile(string path, UnifiedProjectModel project)
        {
            using var wb = new XLWorkbook(path);
            int rowsParsed = 0;
            foreach (var ws in wb.Worksheets)
            {
                var used = ws.RangeUsed();
                if (used == null) continue;
                string headerSample = string.Join(" ", used.Rows().Take(5)
                .SelectMany(r => r.Cells().Select(c => c.GetString()))).ToLowerInvariant();
                if (headerSample.Contains("игэ") || headerSample.Contains("модуль деформации") || headerSample.Contains("сцепление"))
                {
                    foreach (var row in used.Rows().Skip(1))
                    {
                        string col1 = row.Cell(1).GetString().Trim();
                        if (string.IsNullOrWhiteSpace(col1)) continue;
                        project.SoilLayers.Add(new SoilLayerRecord
                        {
                            IgeCode = col1,
                            SoilName = row.Cell(2).GetString().Trim(),
                            DeformationModulusMPa = ParseDoubleSafe(row.Cell(3).GetString()),
                            DensityKnM3 = ParseDoubleSafe(row.Cell(4).GetString()),
                            CohesionKPa = ParseDoubleSafe(row.Cell(5).GetString()),
                            FrictionAngleDeg = ParseDoubleSafe(row.Cell(6).GetString()),
                            SourceFile = Path.GetFileName(path)
                        });
                        rowsParsed++;
                    }
                }
                else if (headerSample.Contains("нагруз") || headerSample.Contains("рсу") || headerSample.Contains("усил") || headerSample.Contains("нк-"))
                {
                    foreach (var row in used.Rows().Skip(1))
                    {
                        string id = row.Cell(1).GetString().Trim();
                        if (string.IsNullOrWhiteSpace(id)) continue;
                        project.StructuralLoads.Add(new StructuralLoadRecord
                        {
                            LoadId = id,
                            StationPicket = row.Cell(2).GetString().Trim(),
                            VerticalForceKn = ParseDoubleSafe(row.Cell(3).GetString()),
                            PressureOnSoilKPa = ParseDoubleSafe(row.Cell(4).GetString()),
                            SourceSoftware = "ЛИРА / SCAD / Excel",
                            SourceFile = Path.GetFileName(path)
                        });
                        rowsParsed++;
                    }
                }
                else
                {
                    foreach (var row in used.Rows().Skip(1))
                    {
                        string name = row.Cell(2).GetString().Trim();
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        project.EstimateItems.Add(new EstimatePositionRecord
                        {
                            Code = row.Cell(1).GetString().Trim(),
                            Name = name,
                            Unit = row.Cell(3).GetString().Trim(),
                            Quantity = ParseDoubleSafe(row.Cell(4).GetString()),
                            UnitPrice = ParseDoubleSafe(row.Cell(5).GetString()),
                            TotalCost = ParseDoubleSafe(row.Cell(6).GetString()),
                            SourceFile = Path.GetFileName(path)
                        });
                        rowsParsed++;
                    }
                }
            }
            project.SourceFiles.Add(new LoadedSourceFile
            {
                FilePath = path,
                FileName = Path.GetFileName(path),
                FormatType = "XLSX",
                DetectedDiscipline = "Таблицы ИГИ / Нагрузки / Смета",
                Summary = $"Обработано строк данных: {rowsParsed}"
            });
        }
        private static void ImportTextTableFile(string path, UnifiedProjectModel project)
        {
            string[] lines = File.ReadAllLines(path, Encoding.UTF8);
            int count = 0;
            foreach (var line in lines.Skip(1))
            {
                var parts = line.Split(new[] { ';', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3)
                {
                    project.StructuralLoads.Add(new StructuralLoadRecord
                    {
                        LoadId = parts.ElementAt(0).Trim(),
                        StationPicket = parts.ElementAt(1).Trim(),
                        VerticalForceKn = ParseDoubleSafe(parts.ElementAt(2)),
                        PressureOnSoilKPa = parts.Length > 3 ? ParseDoubleSafe(parts.ElementAt(3)) : 0,
                        SourceSoftware = "Экспорт РСУ/РСН (TXT/CSV)",
                        SourceFile = Path.GetFileName(path)
                    });
                    count++;
                }
            }
            project.SourceFiles.Add(new LoadedSourceFile
            {
                FilePath = path,
                FileName = Path.GetFileName(path),
                FormatType = "TXT/CSV",
                DetectedDiscipline = "Расчётные таблицы нагрузок",
                Summary = $"Загружено записей нагрузок: {count}"
            });
        }
        private static void ImportDocxFile(string path, UnifiedProjectModel project)
        {
            using var wordDoc = WordprocessingDocument.Open(path, false);
            var body = wordDoc.MainDocumentPart?.Document?.Body;
            string text = body?.InnerText ?? string.Empty;
            project.ReportSections.Add(new ReportDocumentSection
            {
                SourceFile = Path.GetFileName(path),
                PageOrSectionNumber = 1,
                Title = Path.GetFileNameWithoutExtension(path),
                RawText = text
            });
            ExtractSenderHeaderFromDocument(text, project);
            ExtractNumericalDataFromText(text, Path.GetFileName(path), project);
            ExtractCorrespondenceAndContracts(text, Path.GetFileName(path), project);
            project.SourceFiles.Add(new LoadedSourceFile
            {
                FilePath = path,
                FileName = Path.GetFileName(path),
                FormatType = "DOCX",
                DetectedDiscipline = DetectDisciplineFromText(text),
                Summary = $"Загружен документ ({text.Length} симв.)"
            });
        }
        private static int ImportMinstroyEstimateXml(string path, UnifiedProjectModel project)
        {
            string fileName = Path.GetFileName(path);
            var doc = System.Xml.Linq.XDocument.Load(path);
            int added = 0;

            foreach (var item in doc.Descendants().Where(e =>
                e.Name.LocalName is "Item" or "Position" or "Work" or "Resource" or "Row"))
            {
                string code = item.Element("Code")?.Value ?? item.Element("Num")?.Value ?? item.Attribute("Code")?.Value ?? string.Empty;
                string name = item.Element("Name")?.Value ?? item.Element("Title")?.Value ?? item.Attribute("Name")?.Value ?? string.Empty;
                if (string.IsNullOrWhiteSpace(name) || name.Length < 4) continue;

                string unit = item.Element("Unit")?.Value ?? item.Element("Measure")?.Value ?? string.Empty;
                double qty = ParseDoubleSafe(item.Element("Quantity")?.Value ?? item.Element("Volume")?.Value ?? "0");
                double total = ParseDoubleSafe(item.Element("Total")?.Value ?? item.Element("Cost")?.Value ?? item.Element("PriceTotal")?.Value ?? "0");

                if (qty <= 0 && total <= 0) continue;

                project.EstimateItems.Add(new EstimatePositionRecord
                {
                    Code = string.IsNullOrWhiteSpace(code) ? Path.GetFileNameWithoutExtension(fileName) : code.Trim(),
                    Name = name.Trim(),
                    Unit = unit.Trim(),
                    Quantity = qty,
                    TotalCost = total,
                    SourceFile = fileName
                });
                added++;
            }

            if (added == 0) return 0;

            project.SourceFiles.Add(new LoadedSourceFile
            {
                FilePath = path,
                FileName = fileName,
                FormatType = "XML (Минстрой)",
                DetectedDiscipline = "Сметная документация / ВОР / КАЦ",
                Summary = $"Загружено сметных позиций: {added}"
            });
            return added;
        }

        private static void ImportXmlFile(string path, UnifiedProjectModel project)
        {
            string locName = Path.GetFileName(path).ToUpperInvariant();
            if (locName.Contains("ЛС-") || locName.Contains("ЛСР") || locName.Contains("ВОР") || locName.Contains("ОС-") ||
                locName.Contains("ССР") || locName.Contains("КАЦ") || locName.Contains("ПЗ К СМ") || locName.Contains("ПОЯСНИТЕЛЬНАЯ"))
            {
                try
                {
                    // Уходим в сметный разбор только если схема действительно распознана,
                    // иначе обрабатываем XML как обычный документ (без потери тома)
                    if (ImportMinstroyEstimateXml(path, project) > 0) return;
                }
                catch { }
            }

            string xmlText = File.ReadAllText(path, Encoding.UTF8);
            string plainText = Regex.Replace(xmlText, "<[^>]+>", " ");
            plainText = Regex.Replace(plainText, @"\s+", " ").Trim();
            project.ReportSections.Add(new ReportDocumentSection
            {
                SourceFile = Path.GetFileName(path),
                PageOrSectionNumber = 1,
                Title = "XML-схема / данные",
                RawText = plainText
            });
            project.SourceFiles.Add(new LoadedSourceFile
            {
                FilePath = path,
                FileName = Path.GetFileName(path),
                FormatType = "XML",
                DetectedDiscipline = "XML-схема для экспертизы / LandXML",
                Summary = $"Загружено из подпапки: {Path.GetFileName(Path.GetDirectoryName(path))}"
            });
        }
        private static void ExtractSenderHeaderFromDocument(string text, UnifiedProjectModel project)
        {
            if (project.SenderHeader.IsExtractedFromDocs || string.IsNullOrWhiteSpace(text)) return;
            string headBlock = text.Length > 2000 ? text[..2000] : text;

            var companyMatch = RxCompanyHeader.Match(headBlock);
            var innMatch = RxInnHeader.Match(headBlock);
            if (!companyMatch.Success && !innMatch.Success) return;

            if (companyMatch.Success)
                project.SenderHeader.CompanyName = companyMatch.Value.Trim();

            if (innMatch.Success)
            {
                int start = Math.Max(0, innMatch.Index - 20);
                int len = Math.Min(headBlock.Length - start, 160);
                project.SenderHeader.RequisitesLine = RxMultiSpace.Replace(headBlock.Substring(start, len), " ").Trim();
            }

            project.SenderHeader.IsExtractedFromDocs =
                !string.IsNullOrWhiteSpace(project.SenderHeader.CompanyName) ||
                !string.IsNullOrWhiteSpace(project.SenderHeader.RequisitesLine);
        }
        /// <summary>Собственные выгрузки программы не являются исходными данными проекта.</summary>
        private static bool IsOwnOutputFile(string path)
        {
            string n = Path.GetFileName(path).ToLowerInvariant();
            return n.StartsWith("факты_") || n.StartsWith("сводный_отчет_") ||
                   n.StartsWith("пакет_пд_") || n.StartsWith("ведомость_исправлений_");
        }

        private static void ExtractCorrespondenceAndContracts(string text, string fileName, UnifiedProjectModel project)
        {
            string lower = text.ToLowerInvariant();
            string fnLower = fileName.ToLowerInvariant();
            if (lower.Contains("технические условия") || lower.Contains("балансодержател") ||
            fnLower.Contains("ту") || fnLower.Contains("письм") || fnLower.Contains("ответ"))
            {
                // Организацию берём из текста письма/ТУ, а не из списка конкретных предприятий
                string org = "Балансодержатель сетей";
                var orgMatch = System.Text.RegularExpressions.Regex.Match(text,
                    @"(?:АО|ПАО|ООО|МУП|КГУП|ГУП|ФГУП)\s*«([^»]{3,60})»");
                if (orgMatch.Success)
                {
                    string prefix = System.Text.RegularExpressions.Regex.Match(text, @"(АО|ПАО|ООО|МУП|КГУП|ГУП|ФГУП)").Groups[1].Value;
                    org = string.IsNullOrEmpty(prefix) ? $"«{orgMatch.Groups[1].Value}»" : $"{prefix} «{orgMatch.Groups[1].Value}»";
                }
                else
                {
                    // без кавычек: «ТУ ООО Водоканал» / «выданы АО Теплосеть»
                    var plain = System.Text.RegularExpressions.Regex.Match(text,
                        @"(АО|ПАО|ООО|МУП|КГУП|ГУП|ФГУП)\s+([А-ЯЁ][А-Яа-яЁё\-]{2,30})");
                    if (plain.Success) org = $"{plain.Groups[1].Value} «{plain.Groups[2].Value}»";
                }
                var refMatch = RxIncomingRef.Match(text);
                string incomingRef = refMatch.Success
     ? $"На № {refMatch.Groups.Cast<Group>().ElementAt(1).Value} от {refMatch.Groups.Cast<Group>().ElementAt(2).Value} г."
     : "На № ______ от __.__.202_ г.";

                string method = lower.Contains("воздух") || lower.Contains("опор")
                ? "Воздушная линия по опорам"
                : "Кабельная канализация / Грунт";
                string facility = lower.Contains("кнс") ? "Объект КНС и подводящие сети" : "Участок переустройства сетей";
                project.BalanceHolders.Add(new BalanceHolderRequirement
                {
                    OrganizationName = org,
                    FacilityName = facility,
                    DocumentNumberAndDate = $"Документ: {fileName}",
                    IncomingRefNumberAndDate = incomingRef,
                    ValidUntil = DateTime.Now.AddYears(2).ToString("dd.MM.yyyy"),
                    RequestedMethod = method,
                    RequirementSummary = $"Требования из файла {fileName} ({method})",
                    EstimatedLengthM = 120.0,
                    SourceFile = fileName
                });
            }
            if (lower.Contains("муниципальный контракт") || lower.Contains("государственный контракт") ||
            lower.Contains("техническое задание") || fnLower.Contains("контракт") || fnLower.Contains("тз"))
            {
                project.ContractRisks.Add(new ContractRiskItem
                {
                    ClauseTitle = $"Условия контракта / ТЗ ({fileName})",
                    RiskDescription = "Необходимо сверить объём переустройства сетей по ТУ балансодержателей с твёрдой ценой контракта и сроками этапов.",
                    ProposedAction = "Сформировать сводный расчёт перекладки сетей и сопоставить со сметой контракта.",
                    SourceFile = fileName
                });
            }
        }
        private static void ExtractNumericalDataFromText(string text, string fileName, UnifiedProjectModel project)
        {
            foreach (Match m in RxIgeCode.Matches(text))
            {
                if (!int.TryParse(m.Groups[1].Value, out int num) || num < 1 || num > 35) continue;
                string code = "ИГЭ-" + num;

                if (!project.SoilLayers.Any(s => s.IgeCode == code && s.SourceFile == fileName))
                {
                    project.SoilLayers.Add(new SoilLayerRecord
                    {
                        IgeCode = code,
                        SoilName = "Извлечено из текста отчёта",
                        SourceFile = fileName
                    });
                }
            }

            ApplyDiameterHintsFromText(text, project);
        }

        /// <summary>
        /// Универсальный разбор диаметров из текста («труба Ø400», «ПНД 160», «Ду100», «d=315»):
        /// найденный диаметр проставляется инженерным сетям соответствующего типа, у которых он ещё не задан.
        /// </summary>
        private static void ApplyDiameterHintsFromText(string text, UnifiedProjectModel project)
        {
            if (string.IsNullOrWhiteSpace(text) || project.CadEntities.Count == 0) return;

            // Справочник «тип сети → сущности без диаметра» строится один раз на вызов,
            // чтобы не перебирать все CadEntities на каждой строке с диаметром.
            Dictionary<string, List<CadPolylineEntity>>? pendingByType = null;

            foreach (var rawLine in text.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.Length < 6 || line.Length > 400) continue;

                var dm = RxDiameterSpec.Match(line);
                if (!dm.Success) continue;
                if (!int.TryParse(dm.Groups[1].Value, out int diam) || diam < 20 || diam > 3500) continue;

                string low = line.ToLowerInvariant();
                string? netType = null;
                if (low.Contains("ливн") || low.Contains("к2") || low.Contains("дождепри")) netType = "Ливневая канализация (К2)";
                else if (low.Contains("канализ") || low.Contains("к1") || low.Contains("фекал")) netType = "Канализация (К1)";
                else if (low.Contains("водопров") || low.Contains("в1") || low.Contains("питьев")) netType = "Водопровод (В1)";
                else if (low.Contains("тепл") || low.Contains("гвс") || low.Contains("тс")) netType = "Тепловые сети (ТС)";
                else if (low.Contains("кабел") || low.Contains("электр") || low.Contains("эс")) netType = "Электросети / Кабель (ЭС)";
                else if (low.Contains("связ") || low.Contains("ростелеком") || low.Contains("сс")) netType = "Сети связи (СС)";
                else if (low.Contains("газ")) netType = "Газопровод (ГС)";

                if (netType == null) continue;

                pendingByType ??= project.CadEntities
                    .Where(e => e.IsEngineeringNetwork && e.DiameterMm <= 0)
                    .GroupBy(e => e.NetworkType, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

                if (pendingByType.TryGetValue(netType, out var pending) && pending.Count > 0)
                {
                    foreach (var en in pending)
                        en.DiameterMm = diam;
                }
            }
        }
        private static (string NetworkType, bool IsEngineering) ClassifyLayer(string layerName)
        {
            string l = layerName.ToLowerInvariant();

            if (l.Contains("тепло")) return ("Тепловые сети (ТС)", true);
            if (l.Contains("здан") || l.Contains("паркинг") || l.Contains("строен") || l.Contains("дом")) return ("Здания и сооружения", false);
            // 1. Служебные слои, рельеф, горизонтали и зоны (не являются трубами/кабелями!)
            if (l.Contains("зоуит") || l.Contains("охран") || l.Contains("сзз") || l.Contains("отступ") ||
            l.Contains("красн") || l.Contains("границ") || l.Contains("рельеф") || l.Contains("горизонт") ||
            l.Contains("откос") || l.Contains("плит") || l.Contains("подпис") || l.Contains("текст") ||
            l.Contains("рамк") || l.Contains("штамп") || l.Contains("оси"))
            {
                return ("Рельеф / Границы / ЗОУИТ", false);
            }
            // 2. Автомобильные дороги и проезды
            if (l.Contains("дор") || l.Contains("проез") || l.Contains("улиц") || l.Contains("магистр") ||
            l.Contains("полос") || l.Contains("борд") || l.Contains("тротуар") || l.Contains("road") || l.Contains("авт"))
            {
                return ("Автомобильная дорога", false);
            }
            // 3. Действующие инженерные сети
            if (l.Contains("ливн") || l.Contains("к2") || l.Contains("дрен") || l.Contains("storm") || l.Contains("водоотвод"))
                return ("Ливневая канализация (К2)", true);
            if (l.Contains("канал") || l.Contains("к1") || l.Contains("кнс") || l.Contains("sew") || l.Contains("фекал"))
                return ("Канализация (К1)", true);
            if (l.Contains("вод") || l.Contains("в1") || l.Contains("в2") || l.Contains("water"))
                return ("Водопровод (В1)", true);
            if (l.Contains("кл") || l.Contains("вл") || l.Contains("каб") || l.Contains("эс") || l.Contains("эл") ||
            l.Contains("освещ") || l.Contains("владсвет") || l.Contains("лэп") || l.Contains("0.4") || l.Contains("6кв") || l.Contains("10кв"))
                return ("Электросети / Кабель (ЭС)", true);
            if (l.Contains("тс") || l.Contains("тепл") || l.Contains("гвс") || l.Contains("теплотрас"))
                return ("Тепловые сети (ТС)", true);
            if (l.Contains("газ") || l.Contains("гс") || l.Contains("грп"))
                return ("Газопровод (ГС)", true);
            if (l.Contains("связ") || l.Contains("сс") || l.Contains("ростелеком") || l.Contains("опт") || l.Contains("телеф"))
                return ("Сети связи (СС)", true);
            return ("Рельеф / Границы / Контуры", false);
        }
        private static string DetectHolderByNetwork(string networkType)
        {
            if (networkType.Contains("Водопровод") || networkType.Contains("Канализация"))
                return "Водоканал / КНС";
            if (networkType.Contains("Электросети") || networkType.Contains("Тепловые"))
                return "ВПЭС (ЭС / ТС / Свет)";
            if (networkType.Contains("связи"))
                return "Ростелеком";
            return "Общие";
        }
        private static bool IsRoadAxisOrEngineeringLayer(CadPolylineEntity en)
        {
            if (en.IsEngineeringNetwork) return true;
            string l = (en.LayerName ?? string.Empty).ToLowerInvariant();
            return l.Contains("ось") || l.Contains("axis") || l.Contains("трасс") ||
                   l.Contains("проезж") || l.Contains("кромк") || l.Contains("бровк") ||
                   l.Contains("ливнев") || l.Contains("канализ") || l.Contains("водопр") ||
                   l.Contains("тепло") || l.Contains("кабел") || l.Contains("связ");
        }

        public static void StitchCadSegments(UnifiedProjectModel project)
        {
            if (project.CadEntities.Count < 2) return;

            // Сшиваем ТОЛЬКО инженерные сети и оси дорог; рельеф, штриховки и контуры оставляем как в DWG
            var untouched = new List<CadPolylineEntity>(project.CadEntities.Count);
            var candidates = new List<CadPolylineEntity>();

            foreach (var en in project.CadEntities)
            {
                if (en.Points.Count >= 2 && IsRoadAxisOrEngineeringLayer(en))
                    candidates.Add(en);
                else
                    untouched.Add(en);
            }

            if (candidates.Count < 2) return;

            const double tol = 0.03; // строгий допуск 3 см
            const double tolSq = tol * tol;
            var stitchedResult = new List<CadPolylineEntity>(candidates.Count);

            // Группируем строго по (Слой + Статус работ + Тип сети), чтобы не склеить существующую сеть с проектируемой
            var groups = candidates.GroupBy(e => $"{e.LayerName}|{e.WorkStatus}|{e.NetworkType}");

            foreach (var grp in groups)
            {
                var pool = grp.ToList();
                var used = new bool[pool.Count];

                for (int i = 0; i < pool.Count; i++)
                {
                    if (used[i]) continue;
                    used[i] = true;

                    var chain = pool[i];
                    var pts = new List<(double X, double Y)>(chain.Points);
                    var zs = new List<double>(chain.PointZ);

                    bool extended;
                    do
                    {
                        extended = false;
                        var head = pts[0];
                        var tail = pts[^1];

                        for (int j = 0; j < pool.Count; j++)
                        {
                            if (used[j]) continue;
                            var cand = pool[j];
                            var cHead = cand.Points[0];
                            var cTail = cand.Points[^1];

                            double dTailHead = (tail.X - cHead.X) * (tail.X - cHead.X) + (tail.Y - cHead.Y) * (tail.Y - cHead.Y);
                            if (dTailHead <= tolSq)
                            {
                                for (int k = 1; k < cand.Points.Count; k++)
                                {
                                    pts.Add(cand.Points[k]);
                                    if (k < cand.PointZ.Count) zs.Add(cand.PointZ[k]);
                                }
                                used[j] = true;
                                extended = true;
                                break;
                            }

                            double dTailTail = (tail.X - cTail.X) * (tail.X - cTail.X) + (tail.Y - cTail.Y) * (tail.Y - cTail.Y);
                            if (dTailTail <= tolSq)
                            {
                                for (int k = cand.Points.Count - 2; k >= 0; k--)
                                {
                                    pts.Add(cand.Points[k]);
                                    if (k < cand.PointZ.Count) zs.Add(cand.PointZ[k]);
                                }
                                used[j] = true;
                                extended = true;
                                break;
                            }

                            double dHeadTail = (head.X - cTail.X) * (head.X - cTail.X) + (head.Y - cTail.Y) * (head.Y - cTail.Y);
                            if (dHeadTail <= tolSq)
                            {
                                for (int k = cand.Points.Count - 2; k >= 0; k--)
                                {
                                    pts.Insert(0, cand.Points[k]);
                                    if (k < cand.PointZ.Count) zs.Insert(0, cand.PointZ[k]);
                                }
                                used[j] = true;
                                extended = true;
                                break;
                            }
                        }
                    } while (extended && pts.Count < 2000);

                    chain.Points.Clear();
                    chain.Points.AddRange(pts);
                    chain.PointZ.Clear();
                    chain.PointZ.AddRange(zs);
                    stitchedResult.Add(chain);
                }
            }

            project.CadEntities.Clear();
            project.CadEntities.AddRange(untouched);
            project.CadEntities.AddRange(stitchedResult);
        }

        private static bool IsSameNode3D((double X, double Y, double Z) p1, (double X, double Y, double Z) p2, double xyTol, double zTol)
        {
            if (Dist((p1.X, p1.Y), (p2.X, p2.Y)) > xyTol) return false;
            if (p1.Z > 0.5 && p2.Z > 0.5 && Math.Abs(p1.Z - p2.Z) > zTol) return false;
            return true;
        }

        private static double PolyLength3D(List<(double X, double Y, double Z)> pts)
        {
            double len = 0;
            for (int i = 0; i < pts.Count - 1; i++)
                len += Dist((pts[i].X, pts[i].Y), (pts[i + 1].X, pts[i + 1].Y));
            return len;
        }

        private static void RebuildLayerStates(UnifiedProjectModel project)
        {
            lock (project.LayerStates)
            {
                var existingVisibility = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                foreach (var layer in project.LayerStates)
                {
                    if (!string.IsNullOrEmpty(layer.LayerName))
                        existingVisibility[layer.LayerName] = layer.IsVisible;
                }

                project.LayerStates.Clear();
                foreach (var grp in project.CadEntities
                    .Where(e => !string.IsNullOrEmpty(e.LayerName))
                    .GroupBy(e => e.LayerName, StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(g => g.First().IsEngineeringNetwork)
                    .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
                {
                    project.LayerStates.Add(new CadLayerState
                    {
                        LayerName = grp.Key,
                        NetworkType = grp.First().NetworkType,
                        WorkStatus = CadLayerState.DetectStatusFromLayerName(grp.Key),
                        EntityCount = grp.Count(),
                        IsVisible = existingVisibility.TryGetValue(grp.Key, out bool vis)
                            ? vis
                            : !UnifiedProjectModel.IsAuxiliaryLayerName(grp.Key)
                    });
                }
            }
        }

      
        private static double Dist((double X, double Y) p1, (double X, double Y) p2)
        {
            double dx = p2.X - p1.X;
            double dy = p2.Y - p1.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }
        private static bool HasCodeToken(string upperFileName, string token) =>
            Regex.IsMatch(upperFileName, $@"(?<![А-ЯA-Z0-9]){Regex.Escape(token)}(?![А-ЯA-Z0-9])");

        private static string DetectDisciplineByFileNameAndText(string fileName, string text)
        {
            string f = fileName.ToUpperInvariant();
            if (HasCodeToken(f, "ИГИ")) return "Инженерно-геологические изыскания (ИГИ)";
            if (HasCodeToken(f, "ИГДИ")) return "Инженерно-геодезические изыскания (ИГДИ)";
            if (HasCodeToken(f, "ИГМИ")) return "Инженерно-гидрометеорологические изыскания (ИГМИ)";
            if (HasCodeToken(f, "ИЭИ")) return "Инженерно-экологические изыскания (ИЭИ)";
            if (HasCodeToken(f, "ПОС") || HasCodeToken(f, "ПОС1") || HasCodeToken(f, "ПОС2")) return "Раздел 6: Проект организации строительства (ПОС)";
            if (HasCodeToken(f, "ОДД")) return "Организация дорожного движения (ОДД)";
            if (HasCodeToken(f, "ТКР.АД") || HasCodeToken(f, "АД1") || HasCodeToken(f, "АД2") || HasCodeToken(f, "АД")) return "Раздел 3: Автомобильные дороги (ТКР.АД)";
            if (HasCodeToken(f, "МОСТ") || HasCodeToken(f, "РО5") || HasCodeToken(f, "КР")) return "Искусственные сооружения / Мост (КР)";
            if (HasCodeToken(f, "ГИДРО") || HasCodeToken(f, "РО2")) return "Гидрологические расчёты";
            if (HasCodeToken(f, "НВК") || HasCodeToken(f, "ЛК") || HasCodeToken(f, "СПВ") || HasCodeToken(f, "ИЛО")) return "Наружные сети ВиК и ливневая канализация";
            if (HasCodeToken(f, "ТС1") || HasCodeToken(f, "ТС2") || HasCodeToken(f, "РО3") || HasCodeToken(f, "ТС")) return "Тепловые сети (ТС)";
            if (HasCodeToken(f, "ЭН") || HasCodeToken(f, "ЭС")) return "Электроснабжение (ЭН)";
            if (HasCodeToken(f, "СС")) return "Сети связи (СС)";
            if (HasCodeToken(f, "ООС")) return "Раздел 8: Охрана окружающей среды (ООС)";
            if (HasCodeToken(f, "ПБ")) return "Раздел 9: Пожарная безопасность (ПБ)";
            if (HasCodeToken(f, "ТБЭ")) return "Раздел: Безопасная эксплуатация (ТБЭ)";
            if (HasCodeToken(f, "СМ") || HasCodeToken(f, "СМ1") || HasCodeToken(f, "СМ2") || HasCodeToken(f, "СМ3") || HasCodeToken(f, "СМ4") || HasCodeToken(f, "ССРСС") || HasCodeToken(f, "КАЦ") || f.Contains("СМЕТ")) return "Сметная документация (Раздел 9/11)";
            if (HasCodeToken(f, "ППО")) return "Раздел 2: Проект полосы отвода (ППО)";
            if (HasCodeToken(f, "ПЗ")) return "Раздел 1: Пояснительная записка (ПЗ)";
            return DetectDisciplineFromText(text);
        }



        private static string DetectDisciplineFromText(string text)
        {
            string t = text.ToLowerInvariant();
            if (t.Contains("технические условия") || t.Contains("ростелеком") || t.Contains("впэс"))
                return "ТУ / Переписка с балансодержателями";
            if (t.Contains("контракт") || t.Contains("техническое задание"))
                return "Контрактная документация / ТЗ";
            if (t.Contains("инженерно-геологическ") || t.Contains("скважин"))
                return "Инженерная геология (ИГИ)";
            if (t.Contains("лира") || t.Contains("scad") || t.Contains("расчет на прочность"))
                return "Конструктивные расчёты и нагрузки";
            if (t.Contains("ливнев") || t.Contains("водоотвод"))
                return "Ливневая канализация и водоотвод";
            if (t.Contains("локальный сметный") || t.Contains("ведомость объемов"))
                return "Сметная документация";
            return "Проектный отчёт / Пояснительная записка";
        }
        private static double ParseDoubleSafe(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return 0;
            string cleaned = RxNonNumeric.Replace(raw.Replace(',', '.'), "");
            return double.TryParse(cleaned, NumberStyles.Any, CultureInfo.InvariantCulture, out double val) ? val : 0;
        }

        /// <summary>
        /// Полностью очищает дисковый кэш разбора DWG/DXF и PDF, чтобы программа
        /// перечитала файлы с диска заново без старых координат и ошибок парсинга.
        /// </summary>
        public static (int DeletedFiles, double FreedMb) ClearAllParseCaches()
        {
            int deleted = 0;
            long freedBytes = 0;
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

            foreach (var sub in new[] { "CadParseCache_v1", "PdfTextCache_v1" })
            {
                try
                {
                    string dir = Path.Combine(localApp, "ExpertNormCAD", sub);
                    if (!Directory.Exists(dir)) continue;

                    foreach (var file in Directory.EnumerateFiles(dir))
                    {
                        try
                        {
                            long len = new FileInfo(file).Length;
                            File.Delete(file);
                            deleted++;
                            freedBytes += len;
                        }
                        catch { }
                    }
                }
                catch { }
            }

            return (deleted, Math.Round(freedBytes / (1024.0 * 1024.0), 1));
        }

    }
}
