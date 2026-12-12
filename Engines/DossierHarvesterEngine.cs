using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml.Linq;

namespace ExpertNormCAD.Engines
{
    public sealed class HarvestedVolume
    {
        public string VolumeCode { get; set; } = string.Empty;
        public string Category { get; set; } = string.Empty;
        public int Revision { get; set; }
        public string FilePath { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
        public bool IsScanOrEmpty { get; set; }
        public bool IsGarbledEncoding { get; set; }
        public string StatusNote { get; set; } = string.Empty;
        public List<string> ProjectCodes { get; } = new();
        public List<string> NormReferences { get; } = new();
        public List<string> ExtractedFacts { get; } = new();
        public List<string> LocalDefects { get; } = new();
        public string SummarySnippet { get; set; } = string.Empty;
        public string FullText { get; set; } = string.Empty;
    }

    public sealed class DossierHarvestResult
    {
        public string RootFolder { get; set; } = string.Empty;
        public int TotalFilesScanned { get; set; }
        public int IgnoredJunkFiles { get; set; }
        public int SupersededRevisionsCount { get; set; }
        public List<string> SupersededList { get; } = new();
        public List<HarvestedVolume> ActiveVolumes { get; } = new();
        public List<string> CrossVolumeAlerts { get; } = new();
        public string MarkdownReport { get; set; } = string.Empty;
        public TimeSpan Elapsed { get; set; }
    }

    public static class DossierHarvesterEngine
    {
        private static readonly Encoding Win1251;

        static DossierHarvesterEngine()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            Win1251 = Encoding.GetEncoding(1251);
        }

        private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".pdf", ".docx", ".xlsx", ".xlsm", ".dxf", ".txt", ".csv"
        };

        private static readonly string[] IgnoredFolderTokens =
        {
            "[сиг]", "[на подпись]", "[подпись", "documents-export", "__macosx", ".git", ".vs"
        };

        private static readonly string[] IgnoredFileTokens =
        {
            "_sig.pdf", ".sig.", "подпись", "протокол проверки", "реестр отправки",
            "пакет_пд_для_ии", "ведомость_исправлений_экспертиза",
            "сводный_отчет_светофор", "факты_"
        };

        public static DossierHarvestResult HarvestFolder(
            string rootFolder,
            IProgress<(int Done, int Total, string Current)>? progress,
            CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            var result = new DossierHarvestResult { RootFolder = rootFolder };

            if (!Directory.Exists(rootFolder))
                return result;

            var allFiles = Directory.EnumerateFiles(rootFolder, "*.*", SearchOption.AllDirectories).ToList();
            result.TotalFilesScanned = allFiles.Count;

            var candidatePaths = new List<string>();
            foreach (var path in allFiles)
            {
                ct.ThrowIfCancellationRequested();
                if (IsJunkPath(path, rootFolder))
                {
                    result.IgnoredJunkFiles++;
                    continue;
                }
                candidatePaths.Add(path);
            }

            // Дубли по нормализованному русскому названию: '!Раздел 5/ПОС1.pdf' и 'Раздел 5/ПОС1_без нуме.pdf'
            var uniquePaths = DeduplicateByNormalizedRussianTitle(candidatePaths);
            if (uniquePaths.Count < candidatePaths.Count)
            {
                var kept = new HashSet<string>(uniquePaths, StringComparer.OrdinalIgnoreCase);
                foreach (var dropped in candidatePaths.Where(p => !kept.Contains(p)))
                {
                    result.SupersededRevisionsCount++;
                    result.SupersededList.Add($"`{Path.GetRelativePath(rootFolder, dropped)}` (дубль по названию → отброшен)");
                }
            }

            var candidates = uniquePaths.Select(p => new FileInfo(p)).ToList();

            var grouped = candidates
                .GroupBy(f => NormalizeVolumeKey(f.Name), StringComparer.OrdinalIgnoreCase)
                .ToList();

            var latestFiles = new List<(FileInfo File, string Key, int Rev)>();
            foreach (var grp in grouped)
            {
                var ordered = grp
                    .Select(f => (File: f, Rev: ExtractRevisionNumber(f.Name)))
                    .OrderByDescending(x => x.Rev)
                    .ThenByDescending(x => x.File.LastWriteTimeUtc)
                    .ThenByDescending(x => x.File.Length)
                    .ToList();

                var winner = ordered[0];
                latestFiles.Add((winner.File, grp.Key, winner.Rev));
                string winnerRel = Path.GetRelativePath(rootFolder, winner.File.FullName);

                for (int i = 1; i < ordered.Count; i++)
                {
                    result.SupersededRevisionsCount++;
                    string oldRel = Path.GetRelativePath(rootFolder, ordered[i].File.FullName);
                    string reason = ordered[i].Rev < winner.Rev ? "устаревшая ревизия" : "дубль файла";
                    result.SupersededList.Add($"`{oldRel}` ({reason} → оставлен `{winnerRel}`)");
                }
            }

            latestFiles = latestFiles
                .OrderBy(x => ClassifyCategory(x.File.Name))
                .ThenBy(x => x.File.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            for (int i = 0; i < latestFiles.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = latestFiles[i];
                progress?.Report((i + 1, latestFiles.Count, item.File.Name));

                var vol = ProcessSingleFile(item.File, rootFolder, item.Key, item.Rev, ct);
                result.ActiveVolumes.Add(vol);
            }

            RunCrossVolumeChecks(result);
            sw.Stop();
            result.Elapsed = sw.Elapsed;
            result.MarkdownReport = BuildMarkdownReport(result);
            return result;
        }

        /// <summary>
        /// Единые правила отсева: собственные файлы программы, черновики, резервные копии.
        /// Используются и сканером папки (IsJunkPath), и техническим аудитом (TechnicalAuditEngine).
        /// </summary>
        public static bool IsSelfOrDraftFileName(string fileName, string relPath)
        {
            string fn = Path.GetFileName(fileName ?? string.Empty);
            string rp = relPath ?? string.Empty;
            if (string.IsNullOrEmpty(fn)) return false;

            if (fn.StartsWith("~$", StringComparison.Ordinal) ||
                fn.StartsWith("Сводный_отчет", StringComparison.OrdinalIgnoreCase) ||
                fn.StartsWith("Пакет_ПД", StringComparison.OrdinalIgnoreCase) ||
                fn.StartsWith("Ведомость_исправлений_экспертиза_", StringComparison.OrdinalIgnoreCase) ||
                fn.StartsWith("DiagLog_", StringComparison.OrdinalIgnoreCase) ||
                fn.StartsWith("blackbox_", StringComparison.OrdinalIgnoreCase) ||
                fn.StartsWith("ВОР!!!", StringComparison.OrdinalIgnoreCase) ||
                fn.StartsWith("1,2,3_", StringComparison.OrdinalIgnoreCase) ||
                fn.Equals("audit_cli_result.txt", StringComparison.OrdinalIgnoreCase) ||
                fn.Contains(".bak", StringComparison.OrdinalIgnoreCase) ||
                Regex.IsMatch(fn, @"^СП\s*\d{2}\.\d{3}-\d{2}\.docx$", RegexOptions.IgnoreCase))
                return true;

            return rp.Contains("_Исправлено_для_экспертизы_", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsJunkPath(string fullPath, string rootFolder)
        {
            string ext = Path.GetExtension(fullPath);
            if (!AllowedExtensions.Contains(ext)) return true;

            string fileName = Path.GetFileName(fullPath);
            string relPath = Path.GetRelativePath(rootFolder, fullPath);
            if (IsSelfOrDraftFileName(fileName, relPath)) return true;

            string lowName = fileName.ToLowerInvariant();
            foreach (var tok in IgnoredFileTokens)
                if (lowName.Contains(tok)) return true;

            string relDir = Path.GetDirectoryName(relPath) ?? string.Empty;
            string lowDir = relDir.ToLowerInvariant();
            foreach (var dirTok in IgnoredFolderTokens)
                if (lowDir.Contains(dirTok)) return true;

            return false;
        }

        private static int ExtractRevisionNumber(string fileName)
        {
            var m = Regex.Match(fileName, @"(?:изм|izm)[\s._-]*(\d+)", RegexOptions.IgnoreCase);
            return m.Success && int.TryParse(m.Groups[1].Value, out int rev) ? rev : 0;
        }

        private static string NormalizeVolumeKey(string fileName)
        {
            string name = Path.GetFileNameWithoutExtension(fileName);
            string ext = Path.GetExtension(fileName).ToLowerInvariant();
            name = Regex.Replace(name, @"[\s._-]*(?:изм|izm)[\s._-]*\d+", "", RegexOptions.IgnoreCase);
            name = Regex.Replace(name, @"\(\d+\)$", "");
            name = Regex.Replace(name, @"[\s_-]+", " ").Trim();
            return $"{name}|{ext}";
        }

        public static bool HasOfficeTwinWithSameKey(FileInfo file)
        {
            try
            {
                string? dir = file.DirectoryName;
                if (string.IsNullOrEmpty(dir)) return false;
                string nameKey = NormalizeVolumeKey(file.Name).Split('|')[0];
                foreach (string candidate in Directory.EnumerateFiles(dir))
                {
                    string ext = Path.GetExtension(candidate).ToLowerInvariant();
                    if (ext != ".docx" && ext != ".xlsx" && ext != ".xlsm") continue;
                    string twinKey = NormalizeVolumeKey(Path.GetFileName(candidate)).Split('|')[0];
                    if (string.Equals(twinKey, nameKey, StringComparison.OrdinalIgnoreCase)) return true;
                }
                return false;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Нормализует русское название папки или файла для отсева дублей:
        /// убирает '!', ведущую нумерацию ('1.', '02_'), суффиксы ('_без нуме', '_копия', '(1)') и знаки препинания.
        /// </summary>
        public static string NormalizeRussianTitleKey(string nameOrFileName)
        {
            if (string.IsNullOrWhiteSpace(nameOrFileName)) return string.Empty;
            string s = Path.GetFileNameWithoutExtension(nameOrFileName).ToLowerInvariant();

            // Убираем восклицательные знаки и служебные символы в начале ('!Раздел...', '!!01_ПОС...')
            s = System.Text.RegularExpressions.Regex.Replace(s, @"^[!#№\s_.-]+", "");
            // Убираем ведущую нумерацию вида '1.', '01 ', '3.1 ' только если после неё идёт слово
            s = System.Text.RegularExpressions.Regex.Replace(s, @"^\d+(?:\.\d+)*[\s._)-]+(?=[а-яёa-z])", "");

            // Убираем типичные хвосты дубликатов ('_без нуме...', '_копия', ' - копия', '(1)')
            s = System.Text.RegularExpressions.Regex.Replace(s, @"(?:[_\s-]+(?:без\s*нум\w*|копия|copy|дубль|new|нов\w*|финал\w*|final)|\s*\(\d+\))+$", "");

            // Приводим обозначение ревизии ('изм. 2', 'изм_2', 'Изм.2') к единому виду 'изм2',
            // чтобы одинаковые ревизии склеивались, а разные ('изм2' и 'изм5') различались
            s = System.Text.RegularExpressions.Regex.Replace(s, @"изм[\s._-]*(\d+)", "изм$1");

            // Оставляем только русские/латинские буквы и цифры
            s = System.Text.RegularExpressions.Regex.Replace(s, @"[^а-яёa-z0-9]+", "");
            return s;
        }


        /// <summary>
        /// Отбирает уникальные файлы по нормализованному русскому названию (с учётом приоритета '!' и свежести).
        /// </summary>
        public static List<string> DeduplicateByNormalizedRussianTitle(IEnumerable<string> filePaths)
        {
            var result = new List<string>();
            var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Сортируем так, чтобы файлы с '!' в имени/папке и более свежие шли первыми и побеждали дубли
            var ordered = filePaths
                .OrderByDescending(p => Path.GetFileName(p).StartsWith("!") || (Path.GetDirectoryName(p)?.Contains("!") ?? false))
                .ThenByDescending(p => { try { return File.GetLastWriteTimeUtc(p); } catch { return DateTime.MinValue; } })
                .ThenByDescending(p => { try { return new FileInfo(p).Length; } catch { return 0L; } })
                .ToList();

            foreach (var path in ordered)
            {
                string ext = Path.GetExtension(path).ToLowerInvariant();
                string baseKey = NormalizeRussianTitleKey(path);
                if (string.IsNullOrEmpty(baseKey))
                {
                    result.Add(path);
                    continue;
                }

                // Ключ уникальности: нормализованное русское название + тип документа (pdf / dwg+dxf / xlsx)
                string groupExt = (ext == ".dwg" || ext == ".dxf") ? ".cad" : ext;
                string fullKey = $"{baseKey}|{groupExt}";

                if (seenKeys.Add(fullKey))
                    result.Add(path);
            }

            return result;
        }

        /// <summary>
        /// Отсеивает дублирующиеся подпапки с одинаковым русским названием (например, '!Раздел 5' и 'Раздел 5').
        /// </summary>
        public static List<string> DeduplicateSubfoldersByRussianTitle(IEnumerable<string> folderPaths)
        {
            var result = new List<string>();
            var seenFolderKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var ordered = folderPaths
                .OrderByDescending(d => Path.GetFileName(d).StartsWith("!"))
                .ThenByDescending(d => { try { return Directory.GetLastWriteTimeUtc(d); } catch { return DateTime.MinValue; } })
                .ToList();

            foreach (var dir in ordered)
            {
                string key = NormalizeRussianTitleKey(Path.GetFileName(dir));
                if (string.IsNullOrEmpty(key) || seenFolderKeys.Add(key))
                    result.Add(dir);
            }
            return result;
        }

        private static string ClassifyCategory(string fileName)
        {
            string low = fileName.ToLowerInvariant();
            if (low.Contains("иги")) return "01. Изыскания: Геология (ИГИ)";
            if (low.Contains("игми")) return "02. Изыскания: Гидрометеорология (ИГМИ)";
            if (low.Contains("игди")) return "03. Изыскания: Геодезия (ИГДИ)";
            if (low.Contains("иэи")) return "04. Изыскания: Экология (ИЭИ)";
            if (low.Contains("ро1") || low.Contains("ро2") || low.Contains("ро3") || low.Contains("ро4") || low.Contains("ро5") || low.Contains("ро6") || low.Contains("тэо") || low.Contains("кдо") || low.Contains("гидро"))
                return "05. Расчётные обоснования (РО / ТЭО)";
            if (low.Contains("пз") && !low.Contains("пос") && !low.Contains("см")) return "06. Раздел 1: Пояснительная записка (ПЗ)";
            if (low.Contains("раздел пд №1") || low.Contains("раздел 1")) return "06. Раздел 1: Пояснительная записка (ПЗ)";
            if (low.Contains("ппо") || low.Contains("раздел пд №2") || low.Contains("раздел 2"))
                return "07. Раздел 2: Проект полосы отвода (ППО)";
            if (low.Contains("ад1") || low.Contains("ад2") || low.Contains("3.1") || low.Contains("одд") || low.Contains("3.7"))
                return "08. Раздел 3: Дороги, мост и ОДД (ТКР.АД / ОДД)";
            if (low.Contains("ткр.эн") || low.Contains("3.2") || low.Contains("ткр.лк") || low.Contains("3.3") ||
                low.Contains("нвк") || low.Contains("3.4") || low.Contains("ткр.тс") || low.Contains("3.5") ||
                low.Contains("ткр.сс") || low.Contains("3.6"))
                return "09. Раздел 3: Инженерные сети (ЭН, ЛК, НВК, ТС, СС)";
            if (low.Contains("пос") || low.Contains("раздел пд №5"))
                return "10. Раздел 5: Проект организации строительства (ПОС)";
            if (low.Contains("оос") || low.Contains("раздел пд №6") || low.Contains("пб") || low.Contains("тбэ") || low.Contains("ило"))
                return "11. Разделы 4, 6–8: ИЛО, ООС, ПБ, ТБЭ";
            if (low.Contains("см1") || low.Contains("см2") || low.Contains("см3") || low.Contains("см4") || low.Contains("смет") || low.Contains("ссрсс") || low.Contains("раздел пд №9"))
                return "12. Раздел 9: Сметная документация (СМ)";
            if (low.Contains("спв") || low.Contains("раздел пд №10"))
                return "13. Раздел 10: Спецификации и ведомости (СПВ)";
            return "14. Прочие документы комплекта";
        }

        private static HarvestedVolume ProcessSingleFile(FileInfo file, string rootFolder, string key, int rev, CancellationToken ct)
        {
            var vol = new HarvestedVolume
            {
                VolumeCode = key.Split('|')[0],
                Category = ClassifyCategory(file.Name),
                Revision = rev,
                FilePath = file.FullName,
                RelativePath = Path.GetRelativePath(rootFolder, file.FullName),
                FileName = file.Name,
                SizeBytes = file.Length
            };

            try
            {
                string ext = file.Extension.ToLowerInvariant();
                string rawText = ext switch
                {
                    ".docx" => ReadDocxText(file.FullName),
                    ".xlsx" or ".xlsm" => ReadXlsxText(file.FullName),
                    ".dxf" => ReadDxfSummary(file.FullName, ct),
                    ".txt" or ".csv" => ReadPlainTextLimited(file.FullName, 250_000),
                    ".pdf" => ReadPdfTextWithCyrillic(file.FullName, ct),
                    _ => string.Empty
                };

                rawText = PdfDecoderDictionary.ApplyLearnedFixes(rawText, out bool hadCustomGarbled);
                bool usedOcr = false;
                bool skippedOcrForOfficeTwin = false;
                if (ext == ".pdf" && (string.IsNullOrWhiteSpace(rawText) || rawText.Length < 100 || hadCustomGarbled || IsGarbledText(rawText)))
                {
                    bool isCoreCalcOrSurvey = Regex.IsMatch(file.Name, @"(?:ИГИ|ИГМИ|ИГДИ|ИЭИ|РО\d|ПЗ|ПБ|ТКР|ООС|ПОС)", RegexOptions.IgnoreCase);
                    int pageLimit = isCoreCalcOrSurvey ? 35 : 12;
                    if (HasOfficeTwinWithSameKey(file))
                    {
                        // Текст этого тома уже прочитан из Word/Excel-двойника — OCR не запускаем.
                        skippedOcrForOfficeTwin = true;
                    }
                    else if (file.Length < 75_000_000)
                    {
                        string ocrText = NeuralVisionOcrEngine.ExtractTextWithVision(file.FullName, pageLimit, ct);
                        if (!string.IsNullOrWhiteSpace(ocrText) && ocrText.Length > 80)
                        {
                            ocrText = Regex.Replace(ocrText, @"24[.,]087[-–][љъь]", "24.087-05", RegexOptions.IgnoreCase);
                            ocrText = Regex.Replace(ocrText, @"ткр\.пк", "ткр.лк", RegexOptions.IgnoreCase);
                            rawText = ocrText;
                            usedOcr = true;
                        }
                    }
                }

                if (string.IsNullOrWhiteSpace(rawText) || rawText.Length < 100)
                {
                    vol.IsScanOrEmpty = true;
                    vol.StatusNote = skippedOcrForOfficeTwin
                        ? "Скан PDF: текст уже прочитан из Word/Excel-двойника, OCR пропущен"
                        : (ext == ".pdf"
                            ? "Скан PDF без текстового слоя (или защищённый поток) — нужна проверка OCR/вручную"
                            : "Мало текстовых данных");
                    return vol;
                }

                vol.StatusNote = usedOcr
                    ? $"Распознано машинным зрением ({rawText.Length:N0} симв.)"
                    : $"Текст извлечён ({rawText.Length:N0} симв.)";
                AnalyzeVolumeContent(rawText, vol);
                if (usedOcr) vol.IsGarbledEncoding = false;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                vol.IsScanOrEmpty = true;
                vol.StatusNote = $"Ошибка чтения: {ex.Message}";
            }

            return vol;
        }

        private static string ReadPdfTextWithCyrillic(string path, CancellationToken ct)
        {
            var timer = Stopwatch.StartNew();
            byte[] raw = File.ReadAllBytes(path);
            string latin = Encoding.Latin1.GetString(raw);
            var streams = new List<string>();

            int pos = 0;
            while (pos < latin.Length)
            {
                ct.ThrowIfCancellationRequested();
                if (timer.ElapsedMilliseconds > 1500) break;

                int sIdx = latin.IndexOf("stream", pos, StringComparison.Ordinal);
                if (sIdx < 0) break;
                int eIdx = latin.IndexOf("endstream", sIdx + 6, StringComparison.Ordinal);
                if (eIdx < 0) break;

                int dataStart = sIdx + 6;
                if (dataStart < raw.Length && raw[dataStart] == '\r') dataStart++;
                if (dataStart < raw.Length && raw[dataStart] == '\n') dataStart++;
                int dataLen = Math.Max(0, eIdx - dataStart);

                if (dataLen > 12 && dataLen < 600_000)
                {
                    int hdrStart = Math.Max(0, sIdx - 260);
                    string hdr = latin.Substring(hdrStart, sIdx - hdrStart);

                    bool isImageOrBinary =
                        hdr.Contains("/Image", StringComparison.Ordinal) ||
                        hdr.Contains("/DCTDecode", StringComparison.Ordinal) ||
                        hdr.Contains("/JPXDecode", StringComparison.Ordinal) ||
                        hdr.Contains("/CCITTFaxDecode", StringComparison.Ordinal) ||
                        hdr.Contains("/JBIG2Decode", StringComparison.Ordinal);

                    if (!isImageOrBinary && hdr.Contains("FlateDecode", StringComparison.Ordinal))
                    {
                        try
                        {
                            using var ms = new MemoryStream(raw, dataStart, dataLen);
                            using var zs = new ZLibStream(ms, CompressionMode.Decompress);
                            using var outMs = new MemoryStream();
                            byte[] buf = new byte[16384];
                            int read, total = 0;
                            while ((read = zs.Read(buf, 0, buf.Length)) > 0)
                            {
                                outMs.Write(buf, 0, read);
                                total += read;
                                if (total > 350_000 || timer.ElapsedMilliseconds > 1500) break;
                            }
                            streams.Add(Encoding.Latin1.GetString(outMs.ToArray()));
                        }
                        catch { }
                    }
                }
                pos = eIdx + 9;
            }

            var cmap = new Dictionary<ushort, string>();
            foreach (var txt in streams)
            {
                if (timer.ElapsedMilliseconds > 1500) break;
                if (txt.Contains("beginbfchar", StringComparison.Ordinal) || txt.Contains("beginbfrange", StringComparison.Ordinal))
                    ParseToUnicodeCMapLinear(txt, cmap, timer);
            }

            var sb = new StringBuilder();
            int pageNum = 0;
            foreach (var txt in streams)
            {
                ct.ThrowIfCancellationRequested();
                if (timer.ElapsedMilliseconds > 1800 || sb.Length > 200_000) break;
                if (!txt.Contains("Tj", StringComparison.Ordinal) && !txt.Contains("TJ", StringComparison.Ordinal))
                    continue;

                pageNum++;
                sb.AppendLine($" [Стр.{pageNum}] ");
                ExtractPdfPageTextLinear(txt, cmap, sb, timer);
            }

            return sb.ToString();
        }

        private static bool IsPureHex(string s)
        {
            if (s.Length == 0) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok) return false;
            }
            return true;
        }

        private static void ParseToUnicodeCMapLinear(string txt, Dictionary<ushort, string> cmap, Stopwatch timer)
        {
            int pos = 0;
            while (pos < txt.Length && timer.ElapsedMilliseconds <= 1500)
            {
                int bStart = txt.IndexOf("beginbfchar", pos, StringComparison.Ordinal);
                if (bStart < 0) break;
                int bEnd = txt.IndexOf("endbfchar", bStart + 11, StringComparison.Ordinal);
                if (bEnd < 0) break;

                int cur = bStart + 11;
                while (cur < bEnd)
                {
                    string h1 = ReadNextHexAngle(txt, bEnd, ref cur);
                    string h2 = ReadNextHexAngle(txt, bEnd, ref cur);
                    if (h1.Length == 0 || h2.Length == 0) break;
                    if (IsPureHex(h1) && IsPureHex(h2) &&
                        ushort.TryParse(h1, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort src))
                    {
                        cmap[src] = HexToUnicodeString(h2);
                    }
                }
                pos = bEnd + 9;
            }

            pos = 0;
            while (pos < txt.Length && timer.ElapsedMilliseconds <= 1500)
            {
                int rStart = txt.IndexOf("beginbfrange", pos, StringComparison.Ordinal);
                if (rStart < 0) break;
                int rEnd = txt.IndexOf("endbfrange", rStart + 12, StringComparison.Ordinal);
                if (rEnd < 0) break;

                int cur = rStart + 12;
                while (cur < rEnd)
                {
                    string h1 = ReadNextHexAngle(txt, rEnd, ref cur);
                    string h2 = ReadNextHexAngle(txt, rEnd, ref cur);
                    string h3 = ReadNextHexAngle(txt, rEnd, ref cur);
                    if (h1.Length == 0 || h2.Length == 0 || h3.Length == 0) break;

                    if (IsPureHex(h1) && IsPureHex(h2) && IsPureHex(h3) &&
                        ushort.TryParse(h1, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort s) &&
                        ushort.TryParse(h2, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort e) &&
                        int.TryParse(h3, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int dstStart))
                    {
                        for (int code = s; code <= e && (code - s) < 256; code++)
                        {
                            int u = dstStart + (code - s);
                            if (u >= 0x20 && u <= 0xFFFF && (u < 0xD800 || u > 0xDFFF))
                                cmap[(ushort)code] = ((char)u).ToString();
                        }
                    }
                }
                pos = rEnd + 10;
            }
        }

        private static string ReadNextHexAngle(string txt, int limit, ref int cur)
        {
            int open = txt.IndexOf('<', cur);
            if (open < 0 || open >= limit) { cur = limit; return string.Empty; }
            int close = txt.IndexOf('>', open + 1);
            if (close < 0 || close > limit) { cur = limit; return string.Empty; }
            cur = close + 1;
            return txt.Substring(open + 1, close - open - 1).Replace(" ", "").Replace("\r", "").Replace("\n", "");
        }

        private static string HexToUnicodeString(string hex)
        {
            if (!IsPureHex(hex)) return string.Empty;
            if (hex.Length % 2 != 0) hex = "0" + hex;
            byte[] bytes = new byte[hex.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                if (!byte.TryParse(hex.AsSpan(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out bytes[i]))
                    return string.Empty;
            }
            return bytes.Length >= 2 ? Encoding.BigEndianUnicode.GetString(bytes) : Win1251.GetString(bytes);
        }

        private static string DecodePdfHexToken(string hex, Dictionary<ushort, string> cmap)
        {
            hex = hex.Replace(" ", "").Replace("\r", "").Replace("\n", "");
            if (hex.Length < 2 || !IsPureHex(hex)) return string.Empty;

            if (hex.StartsWith("FEFF", StringComparison.OrdinalIgnoreCase) && hex.Length >= 4)
                return HexToUnicodeString(hex[4..]);

            if (cmap.Count > 0 && hex.Length % 4 == 0)
            {
                var sb = new StringBuilder(hex.Length / 4);
                int hits = 0;
                for (int i = 0; i < hex.Length; i += 4)
                {
                    if (!ushort.TryParse(hex.AsSpan(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ushort cid))
                        continue;
                    if (cmap.TryGetValue(cid, out string? mapped)) { sb.Append(mapped); hits++; }
                    else if ((cid >= 0x0400 && cid <= 0x04FF) || (cid >= 0x0020 && cid <= 0x007E))
                        sb.Append((char)cid);
                }
                if (hits > 0 || sb.Length > 0) return sb.ToString();
            }

            if (hex.Length % 4 == 0)
            {
                string u16 = HexToUnicodeString(hex);
                if (u16.Any(c => (c >= 'А' && c <= 'я') || c == 'Ё' || c == 'ё' || char.IsLetterOrDigit(c)))
                    return u16;
            }

            return HexToUnicodeString(hex);
        }
        private static string DecodePdfLiteralToken(string rawLiteral)
        {
            byte[] bytes = Encoding.Latin1.GetBytes(rawLiteral);
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
            return Win1251.GetString(bytes);
        }

        private static void ExtractPdfPageTextLinear(string content, Dictionary<ushort, string> cmap, StringBuilder sb, Stopwatch timer)
        {
            int i = 0, len = content.Length;
            while (i < len)
            {
                if ((i & 0x3FF) == 0 && timer.ElapsedMilliseconds > 1800)
                    break;

                char c = content[i];
                if (c == '(')
                {
                    int start = i + 1;
                    int depth = 1;
                    i++;
                    while (i < len && depth > 0)
                    {
                        if (content[i] == '\\' && i + 1 < len) { i += 2; continue; }
                        if (content[i] == '(') depth++;
                        else if (content[i] == ')') depth--;
                        i++;
                    }
                    int end = depth == 0 ? i - 1 : i;
                    if (end > start && end - start < 400)
                    {
                        string piece = DecodePdfLiteralToken(content.Substring(start, end - start));
                        if (piece.Any(char.IsLetterOrDigit))
                            sb.Append(piece);
                    }
                }
                else if (c == '<' && i + 1 < len && content[i + 1] == '<')
                {
                    int dictEnd = content.IndexOf(">>", i + 2, StringComparison.Ordinal);
                    i = dictEnd > i ? dictEnd + 2 : i + 2;
                }
                else if (c == '<')
                {
                    int close = content.IndexOf('>', i + 1);
                    if (close > i + 1 && close - i < 600)
                    {
                        string hex = content.Substring(i + 1, close - i - 1);
                        string piece = DecodePdfHexToken(hex, cmap);
                        if (piece.Any(char.IsLetterOrDigit))
                            sb.Append(piece);
                        i = close + 1;
                    }
                    else
                    {
                        i++;
                    }
                }
                else if (c == 'T' && i + 1 < len && (content[i + 1] == 'J' || content[i + 1] == 'j'))
                {
                    if (sb.Length > 0 && sb[^1] != ' ' && sb[^1] != '\n')
                        sb.Append(' ');
                    i += 2;
                }
                else
                {
                    i++;
                }
            }
            if (sb.Length > 0 && sb[^1] != '\n')
                sb.AppendLine();
        }
        private static string ReadPlainTextLimited(string path, int maxChars)
        {
            using var sr = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            char[] buf = new char[maxChars];
            return new string(buf, 0, sr.Read(buf, 0, maxChars));
        }

        private static string ReadDocxText(string path)
        {
            var sb = new StringBuilder();
            using var zip = ZipFile.OpenRead(path);
            var entry = zip.GetEntry("word/document.xml");
            if (entry == null) return string.Empty;
            using var stream = entry.Open();
            var doc = XDocument.Load(stream);
            foreach (var p in doc.Descendants().Where(e => e.Name.LocalName == "p"))
            {
                string line = string.Concat(p.Descendants().Where(e => e.Name.LocalName == "t").Select(t => t.Value)).Trim();
                if (line.Length > 0) sb.AppendLine(line);
                if (sb.Length > 300_000) break;
            }
            return sb.ToString();
        }

        private static string ReadXlsxText(string path)
        {
            var sb = new StringBuilder();
            using var zip = ZipFile.OpenRead(path);
            var sharedStrings = new List<string>();
            var ssEntry = zip.GetEntry("xl/sharedStrings.xml");
            if (ssEntry != null)
            {
                using var s = ssEntry.Open();
                var doc = XDocument.Load(s);
                foreach (var si in doc.Descendants().Where(e => e.Name.LocalName == "si"))
                    sharedStrings.Add(string.Concat(si.Descendants().Where(e => e.Name.LocalName == "t").Select(t => t.Value)));
            }

            foreach (var sheet in zip.Entries.Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase)).Take(8))
            {
                sb.AppendLine($"--- Лист: {sheet.Name} ---");
                using var s = sheet.Open();
                var doc = XDocument.Load(s);
                foreach (var row in doc.Descendants().Where(e => e.Name.LocalName == "row").Take(250))
                {
                    var cells = new List<string>();
                    foreach (var c in row.Descendants().Where(e => e.Name.LocalName == "c"))
                    {
                        string t = c.Attribute("t")?.Value ?? "";
                        string v = c.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value ?? "";
                        if (t == "s" && int.TryParse(v, out int idx) && idx >= 0 && idx < sharedStrings.Count)
                            cells.Add(sharedStrings[idx]);
                        else if (!string.IsNullOrWhiteSpace(v))
                            cells.Add(v);
                    }
                    if (cells.Count > 0) sb.AppendLine(string.Join(" | ", cells));
                    if (sb.Length > 300_000) return sb.ToString();
                }
            }
            return sb.ToString();
        }

        private static string ReadDxfSummary(string path, CancellationToken ct)
        {
            var layers = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            using var sr = new StreamReader(path, Win1251, detectEncodingFromByteOrderMarks: true);
            string? code;
            while ((code = sr.ReadLine()) != null)
            {
                ct.ThrowIfCancellationRequested();
                string? val = sr.ReadLine();
                if (val == null) break;
                if (code.Trim() == "8") layers[val.Trim()] = layers.GetValueOrDefault(val.Trim()) + 1;
            }
            var sb = new StringBuilder();
            sb.AppendLine($"DXF слоёв: {layers.Count}, примитивов: {layers.Values.Sum():N0}");
            foreach (var kv in layers.OrderByDescending(x => x.Value).Take(20))
                sb.AppendLine($"  Слой «{kv.Key}»: {kv.Value} объектов");
            return sb.ToString();
        }

        public static bool IsGarbledText(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length < 60) return false;

            if (Regex.IsMatch(text, @"(?:Заиаехж|Пмвнжп|Тгулжхг|Скмйглпи|УРЕНВУРД|Твйжзн|Огбжпроа|Цутурминск|ДОКСМГНТА|Днвжкдру|СГ\s*Фро|ФГЭ\s*Фро|Пмойянск|лгй\.|ктроительство|сооруяения|ьороде|иоперечные|йусская)", RegexOptions.IgnoreCase))
                return true;

            string sample = text.Length > 6000 ? text[..6000] : text;
            int weirdChars = 0;
            int letters = 0;
            foreach (char c in sample)
            {
                if (char.IsLetter(c)) letters++;
                if ((c >= '\u0100' && c <= '\u03FF') || (c >= '\u0460' && c <= '\u052F') ||
                    (c >= '\u2000' && c <= '\u2BFF') || c == '\uFFFD' || (c < 0x20 && c != '\r' && c != '\n' && c != '\t'))
                {
                    weirdChars++;
                }
            }
            return weirdChars > 18 || (letters > 50 && (double)weirdChars / letters > 0.04);
        }

        public static (string PageRef, string Quote) ExtractProofQuote(string fullText, string needle)
        {
            if (string.IsNullOrWhiteSpace(fullText) || string.IsNullOrWhiteSpace(needle))
                return (string.Empty, string.Empty);

            int idx = fullText.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return (string.Empty, string.Empty);

            int searchBack = Math.Max(0, idx - 2500);
            string leftSlice = fullText.Substring(searchBack, idx - searchBack);
            var pageMatches = Regex.Matches(leftSlice, @"\[Стр\.?\s*(\d+)(\s*OCR)?\]");
            string pageRef = string.Empty;
            if (pageMatches.Count > 0)
            {
                var lastM = pageMatches[^1];
                bool isOcr = lastM.Groups[2].Success;
                pageRef = isOcr ? $"Стр. {lastM.Groups[1].Value} [OCR]" : $"Стр. {lastM.Groups[1].Value}";
            }

            int qStart = Math.Max(0, idx - 75);
            int qEnd = Math.Min(fullText.Length, idx + needle.Length + 95);
            string rawQuote = fullText.Substring(qStart, qEnd - qStart);
            rawQuote = Regex.Replace(rawQuote, @"\[Стр\.?\s*\d+(?:\s*OCR)?\]", " ").Trim();
            rawQuote = Regex.Replace(rawQuote, @"\s+", " ");

            string prefix = qStart > 0 ? "«…" : "«";
            string suffix = qEnd < fullText.Length ? "…»" : "»";
            return (pageRef, $"{prefix}{rawQuote}{suffix}");
        }

        private static void AnalyzeVolumeContent(string text, HarvestedVolume vol)
        {
            string clean = Regex.Replace(text, @"\s+", " ").Trim();
            string ext = Path.GetExtension(vol.FileName).ToLowerInvariant();
            vol.FullText = clean;
            vol.IsGarbledEncoding = (ext == ".pdf") && IsGarbledText(clean);

            // Шифры из текста берём ТОЛЬКО если кодировка чистая (иначе только из имени файла)
            string codeSource = vol.IsGarbledEncoding ? vol.FileName : (clean + " " + vol.FileName);
            foreach (Match m in Regex.Matches(codeSource, @"\b\d{2}\.\d{3}-\d{2}\b"))
            {
                if (!vol.ProjectCodes.Contains(m.Value)) vol.ProjectCodes.Add(m.Value);
            }

            vol.SummarySnippet = clean.Length > 1500 ? clean[..1500] + "…" : clean;
            bool isOfficeDoc = ext is ".docx" or ".xlsx" or ".xlsm";

            // Только реальные стандарты с номером и дефисом/точкой (исключаем мусорные склейки из PDF)
            foreach (Match m in Regex.Matches(clean, @"\b(?:СП|ГОСТ|СНиП|ВСН|ОДМ)\s*\d{1,3}(?:[.-]\d+){1,3}\b", RegexOptions.IgnoreCase))
            {
                string norm = Regex.Replace(m.Value.Trim(), @"\s+", " ");
                if (vol.NormReferences.Count < 25 && !vol.NormReferences.Contains(norm, StringComparer.OrdinalIgnoreCase))
                    vol.NormReferences.Add(norm);
            }

            if (vol.FileName.Contains("!!!") || Regex.IsMatch(vol.FileName, @"^\d+,\d+"))
                vol.LocalDefects.Add($"Черновое/неформатное имя файла для экспертизы: «{vol.FileName}»");

            // Поиск опечаток и неверных единиц измерения выполняем только на чистых текстах Word и Excel
            if (isOfficeDoc)
            {
                foreach (Match typo in Regex.Matches(clean, @"\b(?:склдирован\w*|щебенест\w*|дейсвтующ\w*|благодарност\w*7\w*)\b", RegexOptions.IgnoreCase))
                    vol.LocalDefects.Add($"Опечатка в тексте: «{typo.Value}»");

                foreach (Match unitErr in Regex.Matches(clean, @"диаметр\w*\s*\d+[.,]?\d*\s*мм2\b", RegexOptions.IgnoreCase))
                    vol.LocalDefects.Add($"Неверная единица измерения диаметра (указана площадь мм²): «{unitErr.Value}»");

                foreach (Match spErr in Regex.Matches(clean, @"\bСП\s*\d{5,}\.\d{4}\b", RegexOptions.IgnoreCase))
                    vol.LocalDefects.Add($"Опечатка в номере СП (пропущена точка): «{spErr.Value}»");
            }

            var patterns = new (string Label, string Pattern)[]
            {
                ("Протяжённость / длина", @"(?:протяженност\w*|длина\s+(?:трассы|моста|участка|сети))[^.;]{0,45}?\d+[.,]?\d*\s*(?:м|км|п\.м)"),
                ("Категория / скорость", @"(?:категори\w*\s+(?:дороги|улицы)|расчетн\w*\s+скорост\w*)[^.;]{0,45}"),
                ("Габарит / ширина", @"(?:габарит\s+моста|ширина\s+проезжей\s+части|полоса\s+отвода)[^.;]{0,50}"),
                ("Геология / ИГЭ / грунт", @"(?:ИГЭ[-\s]*\d+|глубина\s+промерзания|сейсмичност\w*|УГВ)[^.;]{0,55}"),
                ("Гидрология / РУВВ / расход", @"(?:РУВВ|расчетн\w*\s+уров\w*\s+воды|расход\s+воды)[^.;]{0,55}"),
                ("Сети / диаметр / перекладка", @"(?:диаметр\w*|Ø|DN|переустройств\w*|перекладк\w*)[^.;]{0,55}"),
                ("Стоимость / смета / сроки", @"(?:сметн\w*\s+стоимост\w*|итого\s+по\s+сводному|продолжительност\w*\s+строительства)[^.;]{0,60}")
            };

            foreach (var (label, pat) in patterns)
            {
                foreach (Match m in Regex.Matches(clean, pat, RegexOptions.IgnoreCase).Take(4))
                {
                    string fact = $"{label}: {m.Value.Trim()}";
                    if (vol.ExtractedFacts.Count < 20 && !vol.ExtractedFacts.Contains(fact))
                        vol.ExtractedFacts.Add(fact);
                }
            }
        }
        private static void RunCrossVolumeChecks(DossierHarvestResult res)
        {
            var allCodes = res.ActiveVolumes
                .Where(v => !v.IsGarbledEncoding)
                .SelectMany(v => v.ProjectCodes)
                .Distinct()
                .ToList();
            if (allCodes.Count > 1)
                res.CrossVolumeAlerts.Add($"Обнаружено расхождение шифров объекта внутри комплекта: {string.Join(", ", allCodes)} — проверьте единый шифр во всех томах и сметах.");

            if (res.SupersededRevisionsCount > 0)
                res.CrossVolumeAlerts.Add($"В папке обнаружено {res.SupersededRevisionsCount} устаревших версий или копий томов в подпапках.");

            int scanCount = res.ActiveVolumes.Count(v => v.IsScanOrEmpty);
            if (scanCount > 0)
                res.CrossVolumeAlerts.Add($"Томов без текстового слоя (сканы PDF): {scanCount} из {res.ActiveVolumes.Count}.");

            foreach (var n in res.ActiveVolumes.SelectMany(v => v.NormReferences).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (n.StartsWith("СНиП", StringComparison.OrdinalIgnoreCase))
                    res.CrossVolumeAlerts.Add($"Ссылка на отменённый документ: «{n}» — замените на актуальный СП.");
            }
        }

        private static string BuildMarkdownReport(DossierHarvestResult res)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# ПАКЕТ ПРОВЕРКИ ПРОЕКТНОЙ ДОКУМЕНТАЦИИ (ExpertNormCAD v2 — с декодером кириллицы PDF)");
            sb.AppendLine($"- Папка объекта: {res.RootFolder}");
            sb.AppendLine($"- Всего файлов: {res.TotalFilesScanned:N0} (отсеяно подписей/архивов: {res.IgnoredJunkFiles:N0}, устаревших изм./дублей: {res.SupersededRevisionsCount})");
            sb.AppendLine($"- Актуальных томов отобрано: {res.ActiveVolumes.Count} | Время: {res.Elapsed.TotalSeconds:F1} сек.");
            sb.AppendLine();

            if (res.CrossVolumeAlerts.Count > 0)
            {
                sb.AppendLine("## 1. СВОДНЫЕ ЗАМЕЧАНИЯ ПО КОМПЛЕКТУ");
                foreach (var a in res.CrossVolumeAlerts) sb.AppendLine($"- ⚠️ {a}");
                sb.AppendLine();
            }

            if (res.SupersededList.Count > 0)
            {
                sb.AppendLine("## 2. ОТСЕЯННЫЕ УСТАРЕВШИЕ РЕВИЗИИ И ДУБЛИ");
                foreach (var s in res.SupersededList.Take(40)) sb.AppendLine($"- {s}");
                sb.AppendLine();
            }

            sb.AppendLine("## 3. РЕЕСТР, ВЫЖИМКА И ЗАМЕЧАНИЯ ПО АКТУАЛЬНЫМ ТОМАМ");
            foreach (var grp in res.ActiveVolumes.GroupBy(v => v.Category))
            {
                sb.AppendLine($"### {grp.Key}");
                foreach (var v in grp)
                {
                    double mb = v.SizeBytes / (1024.0 * 1024.0);
                    string revTag = v.Revision > 0 ? $" [изм.{v.Revision}]" : "";
                    sb.AppendLine($"- {v.FileName}{revTag} ({v.RelativePath}, {mb:F2} МБ) — {v.StatusNote}");
                    if (v.ProjectCodes.Count > 0)
                        sb.AppendLine($"  - Шифры: {string.Join(", ", v.ProjectCodes)}");
                    if (v.NormReferences.Count > 0)
                        sb.AppendLine($"  - Нормативы: {string.Join(", ", v.NormReferences)}");
                    foreach (var d in v.LocalDefects.Distinct().Take(10))
                        sb.AppendLine($"  - 🔴 {d}");
                    foreach (var f in v.ExtractedFacts)
                        sb.AppendLine($"  - {f}");
                    if (!v.IsScanOrEmpty && !string.IsNullOrWhiteSpace(v.SummarySnippet))
                        sb.AppendLine($"  - Фрагмент текста: {v.SummarySnippet}");
                }
                sb.AppendLine();
            }

            return sb.ToString();
        }
    }
}

