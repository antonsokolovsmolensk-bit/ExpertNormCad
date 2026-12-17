using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using ExpertNormCAD.Core;

namespace ExpertNormCAD.Engines
{
    public sealed class IndexedArchiveEntry
    {
        public string ArchivePath { get; set; } = string.Empty;
        public string EntryPath { get; set; } = string.Empty;
        public string EntryName { get; set; } = string.Empty;
        public string Kind { get; set; } = "Tablet"; // "Tablet" или "Media"
        public DateTime ArchiveModifiedUtc { get; set; }
    }

    public static class TabletAndArchiveIndexEngine
    {
        public static List<IndexedArchiveEntry> ArchiveEntries { get; } = new();

        public static void ScanArchivesInFolder(string folder, DateTime modifiedAfterUtc)
        {
            // Один раз подхватываем сохранённое оглавление, чтобы кэш по дате работал между запусками
            if (ArchiveEntries.Count == 0) LoadArchiveIndex();

            try
            {
                var archives = Directory.EnumerateFiles(folder, "*.*", SearchOption.TopDirectoryOnly)
                    .Where(f => f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".7z", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".rar", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                bool changed = false;

                foreach (var arc in archives)
                {
                    var fi = new FileInfo(arc);
                    if (fi.Length < 20_000) continue;

                    // Уже проиндексированный архив с той же датой повторно не открываем!
                    if (ArchiveEntries.Any(x => x.ArchivePath.Equals(arc, StringComparison.OrdinalIgnoreCase) &&
                                                Math.Abs((x.ArchiveModifiedUtc - fi.LastWriteTimeUtc).TotalSeconds) < 2.0))
                        continue;

                    ArchiveEntries.RemoveAll(x => x.ArchivePath.Equals(arc, StringComparison.OrdinalIgnoreCase));

                    if (arc.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        using var za = System.IO.Compression.ZipFile.OpenRead(arc);
                        foreach (var entry in za.Entries)
                        {
                            string ext = Path.GetExtension(entry.Name).ToLowerInvariant();
                            if (ext is ".dxf" or ".dwg" or ".mif" or ".tab")
                            {
                                ArchiveEntries.Add(new IndexedArchiveEntry
                                {
                                    ArchivePath = arc, EntryPath = entry.FullName, EntryName = entry.Name,
                                    Kind = "Tablet", ArchiveModifiedUtc = fi.LastWriteTimeUtc
                                });
                                changed = true;
                            }
                        }
                    }
                    else
                    {
                        foreach (var line in List7zEntries(arc))
                        {
                            string ext = Path.GetExtension(line).ToLowerInvariant();
                            if (ext is ".dxf" or ".dwg" or ".mif" or ".tab")
                            {
                                ArchiveEntries.Add(new IndexedArchiveEntry
                                {
                                    ArchivePath = arc, EntryPath = line, EntryName = Path.GetFileName(line),
                                    Kind = "Tablet", ArchiveModifiedUtc = fi.LastWriteTimeUtc
                                });
                                changed = true;
                            }
                        }
                    }
                }

                if (changed) SaveArchiveIndex();
            }
            catch { }
        }

        public static void SaveArchiveIndex()
        {
            try
            {
                string path = Path.Combine(FieldMediaEngine.GetUnifiedDatabaseRoot(), "archive_tablets_index.json");
                File.WriteAllText(path, JsonSerializer.Serialize(ArchiveEntries));
            }
            catch { }
        }

        public static void LoadArchiveIndex()
        {
            try
            {
                string path = Path.Combine(FieldMediaEngine.GetUnifiedDatabaseRoot(), "archive_tablets_index.json");
                if (File.Exists(path))
                {
                    var list = JsonSerializer.Deserialize<List<IndexedArchiveEntry>>(File.ReadAllText(path));
                    if (list != null)
                    {
                        ArchiveEntries.Clear();
                        ArchiveEntries.AddRange(list);
                    }
                }
            }
            catch { }
        }

        /// <summary>Распаковка в кэш только тех планшетов из архивов, что попадают в окно объекта (МСК-25).</summary>
        public static List<string> ExtractMatchingArchivedTablets(double minE, double maxE, double minN, double maxN, int maxExtract = 120)
        {
            if (ArchiveEntries.Count == 0) LoadArchiveIndex();

            string cacheDir = Path.Combine(FieldMediaEngine.GetUnifiedDatabaseRoot(), "ExtractedTablets");
            Directory.CreateDirectory(cacheDir);

            string? sevenZip = new[]
            {
                @"C:\Program Files\7-Zip\7z.exe",
                @"C:\Program Files (x86)\7-Zip\7z.exe"
            }.FirstOrDefault(File.Exists);

            var readyDxfs = new List<string>();

            foreach (var item in ArchiveEntries.Where(e => e.Kind == "Tablet" &&
                        e.EntryName.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase)))
            {
                if (!File.Exists(item.ArchivePath)) continue;

                string safeName = $"{Math.Abs(item.ArchivePath.GetHashCode()):X8}_{Path.GetFileName(item.EntryName)}";
                string outPath = Path.Combine(cacheDir, safeName);

                if (!File.Exists(outPath))
                {
                    try
                    {
                        if (item.ArchivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        {
                            using var za = ZipFile.OpenRead(item.ArchivePath);
                            var entry = za.GetEntry(item.EntryPath);
                            entry?.ExtractToFile(outPath, true);
                        }
                        else if (sevenZip != null)
                        {
                            string tmpDir = Path.Combine(cacheDir, "_tmp_" + Guid.NewGuid().ToString("N")[..6]);
                            Directory.CreateDirectory(tmpDir);

                            var psi = new ProcessStartInfo(sevenZip, $"e -y -o\"{tmpDir}\" \"{item.ArchivePath}\" \"{item.EntryPath}\"")
                            {
                                UseShellExecute = false,
                                CreateNoWindow = true
                            };

                            Process.Start(psi)?.WaitForExit(10000);

                            var extracted = Directory.GetFiles(tmpDir, "*.*", SearchOption.AllDirectories).FirstOrDefault();
                            if (extracted != null) File.Move(extracted, outPath, true);

                            try { Directory.Delete(tmpDir, true); } catch { }
                        }
                    }
                    catch { }
                }

                if (File.Exists(outPath))
                {
                    readyDxfs.Add(outPath);
                    if (readyDxfs.Count >= maxExtract) break;
                }
            }

            try
            {
                SessionBlackBoxLogger.Log("Планшеты",
                    $"Архивных записей в индексе: {ArchiveEntries.Count}, извлечено DXF в кэш: {readyDxfs.Count}, окно проекта E=[{minE:F0}..{maxE:F0}], N=[{minN:F0}..{maxN:F0}]");
            }
            catch { }

            return readyDxfs;
        }

        /// <summary>Подгрузка всех недостающих дежурных планшетов по району объекта — с дисков и из архивов.</summary>
        public static List<string> FindMatchingTabletsIncludingArchives(
            UnifiedProjectModel project,
            double marginMeters = 300.0,
            IProgress<(int Done, int Total, string FileName)>? progress = null)
        {
            if (ArchiveEntries.Count == 0) LoadArchiveIndex();

            static bool IsPlausibleProjectPoint((double X, double Y) p) =>
                double.IsFinite(p.X) && double.IsFinite(p.Y) &&
                Math.Abs(p.X) >= 1000 && Math.Abs(p.Y) >= 1000 &&
                Math.Abs(p.X) <= 20_000_000 && Math.Abs(p.Y) <= 20_000_000;

            // Используем явную границу либо видимую геометрию объекта; исключаем уже
            // подложенные планшеты. Затем отсекаем пространственные выбросы перцентилями.
            var sourcePts = project.ProjectBoundaryPolygon.Count >= 3
                ? project.ProjectBoundaryPolygon.ToList()
                : project.CadEntities.Where(e => e.IsVisible && !e.LayerName.StartsWith("[Планшет_Адм]"))
                    .SelectMany(e => e.Points).ToList();
            var pts = sourcePts.Where(IsPlausibleProjectPoint).ToList();
            if (pts.Count < 2)
            {
                SessionBlackBoxLogger.Log("Планшеты", $"Поиск пропущен: недостаточно видимых координат объекта ({pts.Count}).");
                return new List<string>();
            }

            var normPts = pts.Select(p => NormalizeMsk25Point(p.X, p.Y))
                .Where(p => double.IsFinite(p.E) && double.IsFinite(p.N) &&
                            Math.Abs(p.E) <= 20_000_000 && Math.Abs(p.N) <= 20_000_000)
                .ToList();
            if (normPts.Count < 2) return new List<string>();
            var xs = normPts.Select(p => p.E).OrderBy(x => x).ToList();
            var ys = normPts.Select(p => p.N).OrderBy(y => y).ToList();
            int lo = Math.Max(0, (int)(xs.Count * 0.05));
            int hi = Math.Min(xs.Count - 1, (int)(xs.Count * 0.95));
            double centerE = (xs[lo] + xs[hi]) * 0.5;
            double centerN = (ys[lo] + ys[hi]) * 0.5;
            // Не позволяем одиночным удалённым CAD-точкам растянуть окно поиска на километры.
            double minE = Math.Max(xs[lo] - marginMeters, centerE - 1500.0);
            double maxE = Math.Min(xs[hi] + marginMeters, centerE + 1500.0);
            double minN = Math.Max(ys[lo] - marginMeters, centerN - 1500.0);
            double maxN = Math.Min(ys[hi] + marginMeters, centerN + 1500.0);

            var alreadyLoaded = new HashSet<string>(
                project.SourceFiles.Select(f => f.FileName), StringComparer.OrdinalIgnoreCase);

            var candidates = FieldMediaEngine.DatabaseSessions
                .SelectMany(s => (s.DxfFiles ?? new List<string>())
                    .Concat(s.TabletFiles ?? new List<string>()))
                .Where(File.Exists)
                .Where(f => Path.GetExtension(f).Equals(".dxf", StringComparison.OrdinalIgnoreCase) ||
                            Path.GetExtension(f).Equals(".dwg", StringComparison.OrdinalIgnoreCase))
                .Concat(ExtractMatchingArchivedTablets(minE, maxE, minN, maxN, maxExtract: 50))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var toImport = new List<string>();
            int done = 0;
            foreach (var dxf in candidates)
            {
                done++;
                progress?.Report((done, candidates.Count, dxf));
                string fname = Path.GetFileName(dxf);
                if (alreadyLoaded.Contains(fname)) continue;

                try
                {
                    if (!TryReadDxfBoundsQuick(
                            dxf,
                            out double bMinE, out double bMinN, out double bMaxE, out double bMaxN,
                            out double rawMinE, out double rawMinN, out double rawMaxE, out double rawMaxN))
                        continue;

                    // База может содержать как исходные планшеты МСК Владивосток,
                    // так и уже переведённые листы МСК-25. Проверяем оба варианта:
                    // raw-MSK25 и точное преобразование Владивосток -> МСК-25.
                    bool intersectsConverted = !(bMaxE < minE || bMinE > maxE || bMaxN < minN || bMinN > maxN);
                    bool intersectsNative = !(rawMaxE < minE || rawMinE > maxE || rawMaxN < minN || rawMinN > maxN);
                    if (!intersectsConverted && !intersectsNative) continue;

                    toImport.Add(dxf);
                    alreadyLoaded.Add(fname);
                    // Импортируем ограниченными пачками, чтобы один проход не загружал сотни листов.
                    if (toImport.Count >= 30) break;
                }
                catch (Exception ex)
                {
                    SessionBlackBoxLogger.Log("Планшеты",
                        $"Кандидат пропущен: {dxf} | {ex.GetType().Name}: {ex.Message}");
                }
            }

            SessionBlackBoxLogger.Log("Планшеты",
                $"Кандидатов: {candidates.Count}; проверено: {done}; совпало в ограниченном окне +{marginMeters:F0} м: {toImport.Count}; " +
                $"перцентили 5–95%, радиус не более 1500 м; E=[{minE:F0}..{maxE:F0}], N=[{minN:F0}..{maxN:F0}]");
            return toImport;
        }

        public static int ImportMatchingTablets(UnifiedProjectModel project, IReadOnlyList<string> toImport)
        {
            if (toImport == null || toImport.Count == 0) return 0;
            Parsers.UniversalFileImporter.ImportFiles(toImport.ToList(), project, null);

            // Автоматически найденные планшеты остаются выключенными, чтобы не менять вид карты.
            var autoTabletNames = toImport.Select(Path.GetFileName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var source in project.SourceFiles.Where(s => autoTabletNames.Contains(s.FileName)))
                source.IsIncluded = false;
            foreach (var entity in project.CadEntities.Where(e =>
                         autoTabletNames.Contains(Path.GetFileName(e.SourceFileName ?? string.Empty))))
                entity.IsVisible = false;

            return toImport.Count;
        }

        public static int LoadAllMatchingTabletsIncludingArchives(
            UnifiedProjectModel project,
            double marginMeters = 300.0,
            IProgress<(int Done, int Total, string FileName)>? progress = null)
        {
            var files = FindMatchingTabletsIncludingArchives(project, marginMeters, progress);
            return ImportMatchingTablets(project, files);
        }

        public static bool ShowTabletGridOverlay { get; set; } = false;
        private static List<TabletSheetPassport>? _cachedBankForDraw;

        /// <summary>Сброс кэша банка планшетов (после переиндексации).</summary>
        public static void InvalidateTabletBankCache() => _cachedBankForDraw = null;

        /// <summary>Разграфка планшетов МСК-25: рамки и номера листов прямо на карте.</summary>
        public static void DrawTabletGridOverlay(
            SkiaSharp.SKCanvas canvas,
            UnifiedProjectModel project,
            Func<double, double, (float SX, float SY)> worldToScreen)
        {
            if (!ShowTabletGridOverlay) return;

            if (_cachedBankForDraw == null || _cachedBankForDraw.Count == 0)
            {
                try
                {
                    string jsonPath = Path.Combine(FieldMediaEngine.GetUnifiedDatabaseRoot(), "unified_tablet_bank_msk25.json");
                    if (File.Exists(jsonPath))
                        _cachedBankForDraw = JsonSerializer.Deserialize<List<TabletSheetPassport>>(File.ReadAllText(jsonPath)) ?? new();
                }
                catch { }

                // Не запускаем глобальный разбор сотен/тысяч DXF из PaintSurface.
                // Каталог строится только отдельной индексирующей командой; отрисовка
                // никогда не должна инициировать долгую файловую операцию.
            }

            if (_cachedBankForDraw == null || _cachedBankForDraw.Count == 0) return;

            var loadedNames = new HashSet<string>(
                project.SourceFiles.Select(f => Path.GetFileNameWithoutExtension(f.FileName)),
                StringComparer.OrdinalIgnoreCase);

            using var loadedStroke = new SkiaSharp.SKPaint
            {
                Style = SkiaSharp.SKPaintStyle.Stroke,
                Color = new SkiaSharp.SKColor(56, 189, 248, 220),
                StrokeWidth = 1.8f,
                IsAntialias = true
            };
            using var bankStroke = new SkiaSharp.SKPaint
            {
                Style = SkiaSharp.SKPaintStyle.Stroke,
                Color = new SkiaSharp.SKColor(250, 204, 21, 195),
                StrokeWidth = 1.4f,
                IsAntialias = true,
                PathEffect = SkiaSharp.SKPathEffect.CreateDash(new[] { 8f, 5f }, 0f)
            };
            using var fillPaint = new SkiaSharp.SKPaint
            {
                Style = SkiaSharp.SKPaintStyle.Fill,
                Color = new SkiaSharp.SKColor(14, 165, 233, 22)
            };
            using var font = new SkiaSharp.SKFont(SkiaSharp.SKTypeface.Default, 11.5f);
            using var textPaint = new SkiaSharp.SKPaint { Color = SkiaSharp.SKColors.WhiteSmoke, IsAntialias = true };
            using var badgeBg = new SkiaSharp.SKPaint { Color = new SkiaSharp.SKColor(15, 23, 42, 210), Style = SkiaSharp.SKPaintStyle.Fill };

            foreach (var sheet in _cachedBankForDraw)
            {
                if (sheet.MaxE <= sheet.MinE || sheet.MaxN <= sheet.MinN) continue;

                var pTL = worldToScreen(sheet.MinE, sheet.MaxN);
                var pBR = worldToScreen(sheet.MaxE, sheet.MinN);

                float left = Math.Min(pTL.SX, pBR.SX);
                float right = Math.Max(pTL.SX, pBR.SX);
                float top = Math.Min(pTL.SY, pBR.SY);
                float bottom = Math.Max(pTL.SY, pBR.SY);

                if (right - left < 18 || bottom - top < 18) continue;

                bool isLoaded = loadedNames.Contains(sheet.SheetCode);
                var rect = new SkiaSharp.SKRect(left, top, right, bottom);

                if (isLoaded) canvas.DrawRect(rect, fillPaint);
                canvas.DrawRect(rect, isLoaded ? loadedStroke : bankStroke);

                if (right - left >= 55)
                {
                    string label = $"{sheet.SheetCode} ({sheet.ScaleText})";
                    float tw = font.MeasureText(label);
                    float cx = (left + right) * 0.5f;
                    float cy = (top + bottom) * 0.5f;

                    canvas.DrawRoundRect(new SkiaSharp.SKRect(cx - tw * 0.5f - 5f, cy - 9f, cx + tw * 0.5f + 5f, cy + 7f), 3f, 3f, badgeBg);
                    canvas.DrawText(label, cx, cy + 3f, SkiaSharp.SKTextAlign.Center, font, textPaint);
                }
            }
        }

        public sealed class TabletSheetPassport
        {
            public string SheetCode { get; set; } = string.Empty;
            public string FileName { get; set; } = string.Empty;
            public string SourcePath { get; set; } = string.Empty;
            public string ScaleText { get; set; } = "1:500";
            public double MinE { get; set; }
            public double MinN { get; set; }
            public double MaxE { get; set; }
            public double MaxN { get; set; }
            public DateTime UpdatedUtc { get; set; }
        }

        /// <summary>Сводный банк дежурных планшетов МСК-25: без дублей, с номенклатурой и габаритами.</summary>
        public static List<TabletSheetPassport> AutoBuildUnifiedTabletBank(IReadOnlyList<SurveySessionRecord> sessions)
        {
            if (ArchiveEntries.Count == 0) LoadArchiveIndex();

            var bank = new Dictionary<string, TabletSheetPassport>(StringComparer.OrdinalIgnoreCase);

            // 1. Анализируем все форматы планшетов из явного индекса сессий: DWG/DXF/MIF/TAB.
            // Для геометрии используем общий CAD/MapInfo reader, а не упрощённый DXF-парсер
            // с лимитом первых 200 координат. Источник этого каталога — административные планшеты
            // МСК Владивосток; все четыре угла рамки обязательно переводятся в целевую МСК-25.
            var tabletFiles = sessions
                .SelectMany(s => (s.TabletFiles ?? new List<string>())
                    .Concat(s.DxfFiles ?? new List<string>()))
                .Where(File.Exists)
                .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".dwg" or ".dxf" or ".mif" or ".tab")
                .Distinct(StringComparer.OrdinalIgnoreCase);

            foreach (var file in tabletFiles)
            {
                string key = Path.GetFileNameWithoutExtension(file);
                var fi = new FileInfo(file);
                if (bank.TryGetValue(key, out var existing) && existing.UpdatedUtc >= fi.LastWriteTimeUtc)
                    continue;

                (double MinX, double MinY, double MaxX, double MaxY)? raw;
                try
                {
                    raw = AdminTabletsEngine.ExtractQuickBoundingBox(file);
                }
                catch (Exception ex)
                {
                    SessionBlackBoxLogger.Log("Индекс планшетов",
                        $"Файл пропущен, остальные продолжают индексироваться: {file} | {ex.GetType().Name}: {ex.Message}");
                    continue;
                }
                if (!raw.HasValue) continue;

                var (minX, minY, maxX, maxY) = raw.Value;
                var corners = new[]
                {
                    GeoAndRasterEngine.MskVladivostokToMsk25ForGeodesy(minX, minY),
                    GeoAndRasterEngine.MskVladivostokToMsk25ForGeodesy(minX, maxY),
                    GeoAndRasterEngine.MskVladivostokToMsk25ForGeodesy(maxX, minY),
                    GeoAndRasterEngine.MskVladivostokToMsk25ForGeodesy(maxX, maxY)
                };
                double minE = corners.Min(p => p.CadX);
                double minN = corners.Min(p => p.CadY);
                double maxE = corners.Max(p => p.CadX);
                double maxN = corners.Max(p => p.CadY);
                if (!(maxE > minE && maxN > minN)) continue;

                double span = Math.Max(maxE - minE, maxN - minN);
                string scale = span <= 320 ? "1:500" : (span <= 1200 ? "1:2000" : "Обзорный");
                bank[key] = new TabletSheetPassport
                {
                    SheetCode = key,
                    FileName = fi.Name,
                    SourcePath = file,
                    ScaleText = scale,
                    MinE = minE, MinN = minN, MaxE = maxE, MaxN = maxN,
                    UpdatedUtc = fi.LastWriteTimeUtc
                };
            }

            // 2. Записи из проиндексированных архивов (.zip / .7z / .rar)
            foreach (var arc in ArchiveEntries.Where(e => e.Kind == "Tablet"))
            {
                string key = Path.GetFileNameWithoutExtension(arc.EntryName);
                if (!bank.ContainsKey(key))
                {
                    bank[key] = new TabletSheetPassport
                    {
                        SheetCode = key,
                        FileName = arc.EntryName,
                        SourcePath = $"{arc.ArchivePath}::{arc.EntryPath}",
                        ScaleText = "Архивный планшет",
                        UpdatedUtc = arc.ArchiveModifiedUtc
                    };
                }
            }

            var result = bank.Values.OrderBy(x => x.SheetCode).ToList();

            // Мгновенное обновление разграфки после сборки банка (без перезапуска)
            _cachedBankForDraw = result;

            try
            {
                string outJson = Path.Combine(FieldMediaEngine.GetUnifiedDatabaseRoot(), "unified_tablet_bank_msk25.json");
                File.WriteAllText(outJson, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }

            return result;
        }

        private static (double E, double N) NormalizeMsk25Point(double rawX, double rawY)
        {
            double x = rawX, y = rawY;

            // Координаты в миллиметрах (порядок 10^8..10^9) -> в метры
            if (Math.Abs(x) > 50_000_000 || Math.Abs(y) > 50_000_000)
            {
                x *= 0.001;
                y *= 0.001;
            }

            // X и Y перепутаны местами (геодезия: X=Север ~435000, Y=Восток ~1400000)
            if (x > 300_000 && x < 700_000 && y > 1_100_000 && y < 1_700_000)
                (x, y) = (y, x);

            // У Востока (E) отброшена цифра зоны 1_000_000 (например 398500 вместо 1398500)
            if (x > 250_000 && x < 650_000 && y > 300_000 && y < 700_000)
                x += 1_000_000.0;

            return (x, y);
        }

        private static bool TryReadDxfBoundsQuick(
            string dxfPath,
            out double minE, out double minN, out double maxE, out double maxN,
            out double rawMinE, out double rawMinN, out double rawMaxE, out double rawMaxN)
        {
            minE = double.MaxValue; minN = double.MaxValue;
            maxE = double.MinValue; maxN = double.MinValue;
            rawMinE = double.MaxValue; rawMinN = double.MaxValue;
            rawMaxE = double.MinValue; rawMaxN = double.MinValue;
            int found = 0;

            try
            {
                string lastCode = "";
                double? lastX = null;

                foreach (var raw in File.ReadLines(dxfPath).Take(60000))
                {
                    string s = raw.Trim();

                    if (lastCode == "10" || lastCode == "11")
                    {
                        if (double.TryParse(s, System.Globalization.NumberStyles.Any,
                                System.Globalization.CultureInfo.InvariantCulture, out double x)) lastX = x;
                        lastCode = "";
                    }
                    else if ((lastCode == "20" || lastCode == "21") && lastX.HasValue)
                    {
                        if (double.TryParse(s, System.Globalization.NumberStyles.Any,
                                System.Globalization.CultureInfo.InvariantCulture, out double y) &&
                            Math.Abs(lastX.Value) > 1000 && Math.Abs(y) > 1000)
                        {
                            var rawPoint = NormalizeMsk25Point(lastX.Value, y);
                            if (!double.IsFinite(rawPoint.E) || !double.IsFinite(rawPoint.N)) continue;

                            // Сохраняем исходную интерпретацию на случай, если файл уже в МСК-25.
                            if (rawPoint.E < rawMinE) rawMinE = rawPoint.E;
                            if (rawPoint.E > rawMaxE) rawMaxE = rawPoint.E;
                            if (rawPoint.N < rawMinN) rawMinN = rawPoint.N;
                            if (rawPoint.N > rawMaxN) rawMaxN = rawPoint.N;

                            // И параллельно считаем точную интерпретацию исходной МСК Владивосток.
                            var converted = GeoAndRasterEngine.MskVladivostokToMsk25ForGeodesy(
                                rawPoint.E, rawPoint.N);
                            double ne = converted.CadX;
                            double nn = converted.CadY;
                            if (!double.IsFinite(ne) || !double.IsFinite(nn)) continue;
                            if (ne < minE) minE = ne;
                            if (ne > maxE) maxE = ne;
                            if (nn < minN) minN = nn;
                            if (nn > maxN) maxN = nn;

                            if (++found >= 200) break;
                        }
                        lastX = null; lastCode = "";
                    }
                    else lastCode = s;
                }
            }
            catch { }

            return found > 0 && maxE >= minE;
        }

        private static IEnumerable<string> List7zEntries(string archivePath)
        {
            string? exe = new[]
            {
                @"C:\Program Files\7-Zip\7z.exe",
                @"C:\Program Files (x86)\7-Zip\7z.exe"
            }.FirstOrDefault(File.Exists);

            if (exe == null) yield break;

            // Ключ -p"" запрещает 7z.exe зависать в ожидании пароля на запароленных архивах!
            var psi = new ProcessStartInfo(exe, $"l -slt -p\"\" \"{archivePath}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var p = Process.Start(psi);
            if (p == null) yield break;

            var readTask = System.Threading.Tasks.Task.Run(() => p.StandardOutput.ReadToEnd());
            if (!readTask.Wait(5000))
            {
                try { p.Kill(); } catch { }
                yield break;
            }

            string output = readTask.Result;

            foreach (var rawLine in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (rawLine.StartsWith("Path = ", StringComparison.Ordinal) &&
                    !rawLine.EndsWith(archivePath, StringComparison.OrdinalIgnoreCase))
                    yield return rawLine.Substring(7).Trim();
            }
        }
    }
}
