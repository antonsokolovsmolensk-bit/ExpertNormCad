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

        // Архивный импорт планшетов через этот индекс удалён: он не имел надёжного
        // единого CRS-aware контракта и конкурировал с AdminTabletsEngine.
        // Подключение административных планшетов выполняется только через каталог v3.

        public static bool ShowTabletGridOverlay { get; set; } = false;
        private static List<TabletSheetPassport>? _cachedBankForDraw;

        /// <summary>Сброс кэша банка планшетов (после переиндексации).</summary>
        public static void InvalidateTabletBankCache() => _cachedBankForDraw = null;

        /// <summary>
        /// Обновляет карту наличия планшетов из основного CRS-aware каталога v3.
        /// Вызывается после индексации/обновления каталога, не из PaintSurface.
        /// Геометрия планшетов остаётся только в overlay-банке и не импортируется в проект.
        /// </summary>
        public static void RefreshUnifiedTabletBankFromAdminCatalog()
        {
            var catalog = AdminTabletsEngine.CurrentCatalog;
            if (catalog == null) return;

            var bank = catalog.Entries
                .Where(e => e.IsMskVladivostok &&
                            !string.IsNullOrWhiteSpace(e.FilePath) &&
                            double.IsFinite(e.MinX_Msk25) && double.IsFinite(e.MinY_Msk25) &&
                            double.IsFinite(e.MaxX_Msk25) && double.IsFinite(e.MaxY_Msk25) &&
                            e.MaxX_Msk25 > e.MinX_Msk25 && e.MaxY_Msk25 > e.MinY_Msk25)
                .Select(e =>
                {
                    string fileName = string.IsNullOrWhiteSpace(e.FileName)
                        ? Path.GetFileName(e.FilePath)
                        : e.FileName;
                    string code = Path.GetFileNameWithoutExtension(fileName);
                    double span = Math.Max(e.MaxX_Msk25 - e.MinX_Msk25, e.MaxY_Msk25 - e.MinY_Msk25);
                    string scale = span <= 320.0 ? "1:500" : (span <= 1200.0 ? "1:2000" : "Обзорный");
                    DateTime updated = File.Exists(e.FilePath)
                        ? File.GetLastWriteTimeUtc(e.FilePath)
                        : catalog.IndexedAtUtc;
                    return new TabletSheetPassport
                    {
                        SheetCode = code,
                        FileName = fileName,
                        SourcePath = e.FilePath,
                        ScaleText = scale,
                        MinE = e.MinX_Msk25,
                        MinN = e.MinY_Msk25,
                        MaxE = e.MaxX_Msk25,
                        MaxN = e.MaxY_Msk25,
                        UpdatedUtc = updated
                    };
                })
                .Where(s => !string.IsNullOrWhiteSpace(s.SheetCode))
                .GroupBy(s => s.SheetCode, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(s => s.UpdatedUtc).First())
                .OrderBy(s => s.SheetCode, StringComparer.OrdinalIgnoreCase)
                .ToList();

            _cachedBankForDraw = bank;
            try
            {
                string outJson = Path.Combine(FieldMediaEngine.GetUnifiedDatabaseRoot(), "unified_tablet_bank_msk25.json");
                File.WriteAllText(outJson, JsonSerializer.Serialize(bank, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex)
            {
                try { SessionBlackBoxLogger.Log("Сетка планшетов", "Не удалось сохранить банк разграфки: " + ex.Message); } catch { }
            }

            try
            {
                SessionBlackBoxLogger.Log("Сетка планшетов",
                    $"Банк разграфки обновлён из каталога планшетов v{catalog.CoordinateTransformVersion}: листов {bank.Count}.");
            }
            catch { }
        }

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

            var viewport = canvas.LocalClipBounds;
            foreach (var sheet in _cachedBankForDraw)
            {
                if (sheet.MaxE <= sheet.MinE || sheet.MaxN <= sheet.MinN) continue;

                var pTL = worldToScreen(sheet.MinE, sheet.MaxN);
                var pBR = worldToScreen(sheet.MaxE, sheet.MinN);

                float left = Math.Min(pTL.SX, pBR.SX);
                float right = Math.Max(pTL.SX, pBR.SX);
                float top = Math.Min(pTL.SY, pBR.SY);
                float bottom = Math.Max(pTL.SY, pBR.SY);

                // Рисуем только листы, чьи рамки пересекают видимую область карты.
                if (right < viewport.Left || left > viewport.Right ||
                    bottom < viewport.Top || top > viewport.Bottom) continue;

                bool isLoaded = loadedNames.Contains(sheet.SheetCode);
                var rect = new SkiaSharp.SKRect(left, top, right, bottom);

                // Рамка может стать меньше 18 px при обзорном масштабе — это не повод
                // скрывать сам лист и его номенклатуру.
                if (right - left >= 1.5f && bottom - top >= 1.5f)
                {
                    if (isLoaded) canvas.DrawRect(rect, fillPaint);
                    canvas.DrawRect(rect, isLoaded ? loadedStroke : bankStroke);
                }

                // Подпись выводится независимо от экранного размера рамки. Если центр
                // ячейки за пределами экрана, якорь сдвигается к ближайшему видимому краю.
                string label = right - left >= 55f
                    ? $"{sheet.SheetCode} ({sheet.ScaleText})"
                    : sheet.SheetCode;
                float tw = font.MeasureText(label);
                float cx = Math.Clamp((left + right) * 0.5f, viewport.Left + tw * 0.5f + 3f, viewport.Right - tw * 0.5f - 3f);
                float cy = Math.Clamp((top + bottom) * 0.5f, viewport.Top + 10f, viewport.Bottom - 3f);

                canvas.DrawRoundRect(new SkiaSharp.SKRect(cx - tw * 0.5f - 4f, cy - 9f, cx + tw * 0.5f + 4f, cy + 5f), 3f, 3f, badgeBg);
                canvas.DrawText(label, cx, cy + 2f, SkiaSharp.SKTextAlign.Center, font, textPaint);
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
