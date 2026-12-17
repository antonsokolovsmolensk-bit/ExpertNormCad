using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.IO;
using ExpertNormCAD.Core;
using ExpertNormCAD.Parsers;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ExpertNormCAD.Engines
{
    public sealed class TabletIndexEntry
    {
        public string FilePath { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public double MinX_Msk25 { get; set; }
        public double MinY_Msk25 { get; set; }
        public double MaxX_Msk25 { get; set; }
        public double MaxY_Msk25 { get; set; }
        public bool IsMskVladivostok { get; set; }
        // New catalogs store source coordinates; CRS is selected against the active project bbox.
        public bool BoundsAreRawCoordinates { get; set; }
        // Set per load after comparing native and transformed bbox overlap with the project.
        public bool UseMskVladivostokTransform { get; set; }
        public string CrsDecision { get; set; } = string.Empty;
    }

    public sealed class TabletsCatalog
    {
        public string RootFolder { get; set; } = string.Empty;
        public DateTime IndexedAtUtc { get; set; } = DateTime.UtcNow;
        public List<TabletIndexEntry> Entries { get; set; } = new();
    }

    public static class AdminTabletsEngine
    {
        private static readonly string CatalogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ExpertNormCAD",
            "admin_tablets_catalog.json");

        public static TabletsCatalog? CurrentCatalog { get; private set; } = LoadCatalog();
        public static string LastLoadDiagnostics { get; private set; } = "Планшеты ещё не загружались.";

        public static TabletsCatalog? LoadCatalog()
        {
            try
            {
                if (File.Exists(CatalogPath))
                    return JsonSerializer.Deserialize<TabletsCatalog>(File.ReadAllText(CatalogPath, Encoding.UTF8));
            }
            catch { }
            return null;
        }

        public static void SaveCatalog(TabletsCatalog catalog)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(CatalogPath)!);
                File.WriteAllText(CatalogPath, JsonSerializer.Serialize(catalog, new JsonSerializerOptions { WriteIndented = false }), Encoding.UTF8);
                CurrentCatalog = catalog;
            }
            catch { }
        }

        public static TabletsCatalog BuildCatalogFromFolder(string folderPath, IProgress<(int Done, int Total, string FileName)>? progress = null)
        {
            var exts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".dwg", ".dxf", ".mif", ".tab" };
            var files = Directory.EnumerateFiles(folderPath, "*.*", SearchOption.AllDirectories)
                .Where(f => exts.Contains(Path.GetExtension(f)) && !Path.GetFileName(f).StartsWith("~$"))
                .ToList();

            return BuildCatalogFromFiles(files, progress);
        }

        /// <summary>Индексация планшетов по готовому списку файлов (например, из единого индекса съёмок).</summary>
        public static TabletsCatalog BuildCatalogFromFiles(IReadOnlyList<string> files, IProgress<(int Done, int Total, string FileName)>? progress = null)
        {

            var bag = new ConcurrentBag<TabletIndexEntry>();
            int processed = 0;

            Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(2, Math.Max(1, Environment.ProcessorCount - 1)) }, file =>
            {
                try
                {
                    var bbox = ExtractQuickBoundingBox(file);
                    if (bbox.HasValue)
                    {
                        var (minX, minY, maxX, maxY) = bbox.Value;
                        // Small coordinates are only a CRS candidate, not proof.
                        // Keep the source bbox untouched; choose native vs transformed later
                        // by comparing actual overlap with the current project's bbox.
                        bool isMskVladikCandidate =
                            Math.Max(Math.Abs(minX), Math.Abs(maxX)) < 500000.0 ||
                            Math.Max(Math.Abs(minY), Math.Abs(maxY)) < 500000.0;

                        bag.Add(new TabletIndexEntry
                        {
                            FilePath = file,
                            FileName = Path.GetFileName(file),
                            MinX_Msk25 = minX,
                            MinY_Msk25 = minY,
                            MaxX_Msk25 = maxX,
                            MaxY_Msk25 = maxY,
                            IsMskVladivostok = isMskVladikCandidate,
                            BoundsAreRawCoordinates = true
                        });
                    }
                }
                catch { }

                int cur = Interlocked.Increment(ref processed);
                if (cur % 10 == 0 || cur == files.Count)
                    progress?.Report((cur, files.Count, Path.GetFileName(file)));
            });

            var catalog = new TabletsCatalog
            {
                RootFolder = files.Count > 0 ? (Path.GetDirectoryName(files[0]) ?? string.Empty) : string.Empty,
                IndexedAtUtc = DateTime.UtcNow,
                Entries = bag.OrderBy(e => e.FileName).ToList()
            };
            SaveCatalog(catalog);
            return catalog;
        }

        private static bool BboxIntersects(
            (double MinX, double MinY, double MaxX, double MaxY) a,
            (double MinX, double MinY, double MaxX, double MaxY) b) =>
            a.MaxX >= b.MinX && a.MinX <= b.MaxX &&
            a.MaxY >= b.MinY && a.MinY <= b.MaxY;

        private static double BboxIntersectionArea(
            (double MinX, double MinY, double MaxX, double MaxY) a,
            (double MinX, double MinY, double MaxX, double MaxY) b)
        {
            double width = Math.Max(0.0, Math.Min(a.MaxX, b.MaxX) - Math.Max(a.MinX, b.MinX));
            double height = Math.Max(0.0, Math.Min(a.MaxY, b.MaxY) - Math.Max(a.MinY, b.MinY));
            return width * height;
        }

        private static (double MinX, double MinY, double MaxX, double MaxY)? ExtractQuickBoundingBox(string file)
        {
            string ext = Path.GetExtension(file).ToLowerInvariant();
            double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
            int count = 0;

            void AddPt(double x, double y)
            {
                if (Math.Abs(x) < 10 && Math.Abs(y) < 10) return;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
                count++;
            }

            if (ext == ".dwg" || ext == ".dxf")
            {
                CadDocument doc = ext == ".dwg"
                    ? DwgReader.Read(file, new DwgReaderConfiguration { Failsafe = true })
                    : DxfReader.Read(file, new DxfReaderConfiguration { Failsafe = true });

                // Проверяем всю геометрию: первые 400 вершин не гарантируют,
                // что рамка листа охватывает весь планшет.
                foreach (var ent in doc.Entities)
                {
                    if (ent is LwPolyline lw)
                        foreach (var v in lw.Vertices) AddPt(v.Location.X, v.Location.Y);
                    else if (ent is Polyline2D p2d)
                        foreach (var v in p2d.Vertices) AddPt(v.Location.X, v.Location.Y);
                    else if (ent is Line ln)
                    {
                        AddPt(ln.StartPoint.X, ln.StartPoint.Y);
                        AddPt(ln.EndPoint.X, ln.EndPoint.Y);
                    }
                }
            }
            else if (ext is ".mif" or ".tab")
            {
                // MapInfo TAB без парного MIF/MID не содержит доступной здесь геометрии.
                // Для пары используем тот же проверенный импортёр, что и при обычной загрузке.
                var tempProject = new UnifiedProjectModel();
                UniversalFileImporter.ImportFiles(new[] { file }, tempProject, null);
                foreach (var ent in tempProject.CadEntities)
                    foreach (var point in ent.Points)
                        AddPt(point.X, point.Y);
                foreach (var label in tempProject.TextLabels)
                    AddPt(label.X, label.Y);
            }

            return count >= 2 ? (minX, minY, maxX, maxY) : null;
        }

        /// <summary>
        /// Актуальный путь к планшету: файл мог переехать на другой диск (был F:\, стал D:\ или E:\).
        /// Сначала ищем тот же относительный путь на подключённых дисках, затем по имени в едином индексе.
        /// </summary>
        public static string? ResolveActualTabletPath(string indexedPath)
        {
            if (string.IsNullOrWhiteSpace(indexedPath)) return null;
            if (File.Exists(indexedPath)) return indexedPath;

            if (indexedPath.Length >= 3 && indexedPath[1] == ':' && (indexedPath[2] == '\\' || indexedPath[2] == '/'))
            {
                string tail = indexedPath.Substring(3);
                foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady))
                {
                    try
                    {
                        string candidate = Path.Combine(drive.RootDirectory.FullName, tail);
                        if (File.Exists(candidate)) return candidate;
                    }
                    catch { }
                }
            }

            string fileName = Path.GetFileName(indexedPath);
            try
            {
                return FieldMediaEngine.DatabaseSessions
                    .SelectMany(s => (s.TabletFiles ?? new List<string>())
                        .Concat(s.DxfFiles ?? new List<string>()))
                    .FirstOrDefault(f => Path.GetFileName(f).Equals(fileName, StringComparison.OrdinalIgnoreCase) && File.Exists(f));
            }
            catch { return null; }
        }

        /// <summary>
        /// Загружает один явно выбранный планшет, сравнивая исходную и преобразованную рамки
        /// с активным проектом. Не меняет каталог планшетов и не перезаписывает исходный файл.
        /// </summary>
        public static (int MatchedTablets, int AddedEntities) LoadSingleTabletForProject(
            string filePath,
            UnifiedProjectModel project,
            double bufferMeters = 250.0,
            IProgress<(int Done, int Total, string FileName)>? progress = null)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                LastLoadDiagnostics = "Выбранный файл планшета не найден.";
                return (0, 0);
            }

            var bounds = ExtractQuickBoundingBox(filePath);
            if (!bounds.HasValue)
            {
                LastLoadDiagnostics = "Не удалось прочитать координатную рамку выбранного планшета.";
                return (0, 0);
            }

            var (minX, minY, maxX, maxY) = bounds.Value;
            var entry = new TabletIndexEntry
            {
                FilePath = filePath,
                FileName = Path.GetFileName(filePath),
                MinX_Msk25 = minX,
                MinY_Msk25 = minY,
                MaxX_Msk25 = maxX,
                MaxY_Msk25 = maxY,
                IsMskVladivostok =
                    Math.Max(Math.Abs(minX), Math.Abs(maxX)) < 500000.0 ||
                    Math.Max(Math.Abs(minY), Math.Abs(maxY)) < 500000.0,
                BoundsAreRawCoordinates = true
            };

            var previousCatalog = CurrentCatalog;
            CurrentCatalog = new TabletsCatalog
            {
                RootFolder = Path.GetDirectoryName(filePath) ?? string.Empty,
                IndexedAtUtc = DateTime.UtcNow,
                Entries = new List<TabletIndexEntry> { entry }
            };
            try
            {
                return LoadMatchingTabletsForProject(project, bufferMeters, progress);
            }
            finally
            {
                CurrentCatalog = previousCatalog;
            }
        }

        public static (int MatchedTablets, int AddedEntities) LoadMatchingTabletsForProject(
    UnifiedProjectModel project,
    double bufferMeters = 250.0,
    IProgress<(int Done, int Total, string FileName)>? progress = null)
        {
            if (CurrentCatalog == null || CurrentCatalog.Entries.Count == 0)
                return (0, 0);

            var projectEntities = project.CadEntities
                .Where(e => !e.LayerName.StartsWith("[Планшет_Адм]") &&
                            !e.LayerName.Contains("ЕГРН", StringComparison.OrdinalIgnoreCase))
                .ToList();
            int totalProjectPoints = projectEntities.Sum(e => e.Points.Count);
            int pointStride = Math.Max(1, totalProjectPoints / 50000);
            var projPts = new List<(double X, double Y)>(Math.Min(totalProjectPoints, 50000));
            int pointIndex = 0;
            foreach (var entity in projectEntities)
            {
                foreach (var point in entity.Points)
                {
                    if (pointIndex++ % pointStride != 0) continue;
                    if (Math.Abs(point.X) > 100 || Math.Abs(point.Y) > 100)
                        projPts.Add(point);
                }
            }

            if (projPts.Count < 2)
            {
                LastLoadDiagnostics = "В активном проекте недостаточно координат для определения области планшета (нужно не менее двух точек с XY).";
                return (0, 0);
            }

            // Берём 5% и 95% перцентили, чтобы случайные точки-выбросы не раздували зону поиска на весь край
            var xs = projPts.Select(p => p.X).OrderBy(x => x).ToList();
            var ys = projPts.Select(p => p.Y).OrderBy(y => y).ToList();
            int iLow = Math.Max(0, (int)(xs.Count * 0.05));
            int iHigh = Math.Min(xs.Count - 1, (int)(xs.Count * 0.95));

            double cx = (xs[iLow] + xs[iHigh]) * 0.5;
            double cy = (ys[iLow] + ys[iHigh]) * 0.5;

            // Ограничиваем максимальный радиус поиска 1500 м от центра объекта
            double pMinX = Math.Max(xs[iLow] - bufferMeters, cx - 1500.0);
            double pMaxX = Math.Min(xs[iHigh] + bufferMeters, cx + 1500.0);
            double pMinY = Math.Max(ys[iLow] - bufferMeters, cy - 1500.0);
            double pMaxY = Math.Min(ys[iHigh] + bufferMeters, cy + 1500.0);

            var matched = new List<TabletIndexEntry>();
            var noMatchDiagnostics = new List<string>();
            foreach (var tab in CurrentCatalog.Entries)
            {
                double rawMinX = tab.MinX_Msk25, rawMinY = tab.MinY_Msk25;
                double rawMaxX = tab.MaxX_Msk25, rawMaxY = tab.MaxY_Msk25;

                // Старые каталоги сохраняли уже преобразованный bbox. Перечитываем
                // исходную рамку файла, чтобы сравнить обе CRS в одной системе.
                if (!tab.BoundsAreRawCoordinates)
                {
                    string? sourcePath = ResolveActualTabletPath(tab.FilePath);
                    if (string.IsNullOrEmpty(sourcePath)) continue;
                    var rawBounds = ExtractQuickBoundingBox(sourcePath);
                    if (!rawBounds.HasValue) continue;
                    (rawMinX, rawMinY, rawMaxX, rawMaxY) = rawBounds.Value;
                }

                bool useTransform = false;
                var nativeBounds = (MinX: rawMinX, MinY: rawMinY, MaxX: rawMaxX, MaxY: rawMaxY);
                var chosenBounds = nativeBounds;

                tab.CrsDecision = $"Исходная рамка X=[{rawMinX:F3}..{rawMaxX:F3}], Y=[{rawMinY:F3}..{rawMaxY:F3}].";
                if (tab.IsMskVladivostok ||
                    Math.Max(Math.Abs(rawMinX), Math.Abs(rawMaxX)) < 500000.0 ||
                    Math.Max(Math.Abs(rawMinY), Math.Abs(rawMaxY)) < 500000.0)
                {
                    var corners = new[]
                    {
                        GeoAndRasterEngine.MskVladivostokToMsk25ForGeodesy(rawMinX, rawMinY),
                        GeoAndRasterEngine.MskVladivostokToMsk25ForGeodesy(rawMinX, rawMaxY),
                        GeoAndRasterEngine.MskVladivostokToMsk25ForGeodesy(rawMaxX, rawMinY),
                        GeoAndRasterEngine.MskVladivostokToMsk25ForGeodesy(rawMaxX, rawMaxY)
                    };
                    var transformedBounds = (
                        MinX: corners.Min(p => p.CadX), MinY: corners.Min(p => p.CadY),
                        MaxX: corners.Max(p => p.CadX), MaxY: corners.Max(p => p.CadY));

                    var projectBounds = (pMinX, pMinY, pMaxX, pMaxY);
                    bool nativeIntersects = BboxIntersects(nativeBounds, projectBounds);
                    bool transformedIntersects = BboxIntersects(transformedBounds, projectBounds);
                    double nativeOverlap = BboxIntersectionArea(nativeBounds, projectBounds);
                    double transformedOverlap = BboxIntersectionArea(transformedBounds, projectBounds);
                    if (transformedIntersects && !nativeIntersects)
                    {
                        chosenBounds = transformedBounds;
                        useTransform = true;
                        tab.CrsDecision += $" Преобразованная рамка E=[{transformedBounds.MinX:F3}..{transformedBounds.MaxX:F3}], N=[{transformedBounds.MinY:F3}..{transformedBounds.MaxY:F3}] пересекает проект; исходная не пересекает. Выбрано преобразование МСК Владивосток→МСК-25.";
                    }
                    else if (nativeIntersects && transformedIntersects)
                    {
                        tab.CrsDecision += $" Обе CRS пересекают проект (native overlap={nativeOverlap:F1}, transformed overlap={transformedOverlap:F1}); автоматическое преобразование неоднозначно, оставлены исходные координаты.";
                    }
                    else if (nativeIntersects)
                    {
                        tab.CrsDecision += " Исходная рамка пересекает проект; оставлены исходные координаты МСК-25.";
                    }
                    else
                    {
                        tab.CrsDecision += $" Ни исходная рамка, ни преобразованная не пересекают проект. transformed E=[{transformedBounds.MinX:F3}..{transformedBounds.MaxX:F3}], N=[{transformedBounds.MinY:F3}..{transformedBounds.MaxY:F3}].";
                    }
                }

                if (!BboxIntersects(chosenBounds, (pMinX, pMinY, pMaxX, pMaxY)))
                {
                    noMatchDiagnostics.Add(tab.FileName + ": " + tab.CrsDecision);
                    continue;
                }

                tab.UseMskVladivostokTransform = useTransform;
                matched.Add(tab);
            }

            // Не обрезаем найденный комплект произвольным лимитом: загружаются все листы,
            // чьи исходная или преобразованная рамки действительно пересекают активный объект.
            if (matched.Count == 0)
            {
                LastLoadDiagnostics = "Совпадающих планшетов нет: ни исходная, ни альтернативная CRS-рамка не пересеклась с рамкой проекта. " +
                    string.Join(" | ", noMatchDiagnostics.Take(5));
                return (0, 0);
            }

            int totalAdded = 0, missingPaths = 0, importErrors = 0, emptyImports = 0;
            int transformedSheets = matched.Count(t => t.UseMskVladivostokTransform);
            var errorSamples = new List<string>();

            for (int idx = 0; idx < matched.Count; idx++)
            {
                var tab = matched[idx];
                progress?.Report((idx + 1, matched.Count, tab.FileName));
                // Диск мог сменить букву (F:\ → D:\ / E:\) — ищем актуальный путь
                string? actualPath = ResolveActualTabletPath(tab.FilePath);
                if (string.IsNullOrEmpty(actualPath)) { missingPaths++; continue; }

                try
                {
                    project.CadEntities.RemoveAll(e =>
                        e.LayerName.StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(Path.GetFileName(e.SourceFileName), tab.FileName, StringComparison.OrdinalIgnoreCase));
                    var tempModel = new UnifiedProjectModel();
                    UniversalFileImporter.ImportFiles(new[] { actualPath }, tempModel);
                    if (tempModel.CadEntities.Count == 0) emptyImports++;

                    // Каждый планшет регистрируется отдельным источником проекта.
                    // Это даёт штатный переключатель включения/выключения именно этого файла в LstSources.
                    string tabletFileName = Path.GetFileName(actualPath);
                    var tabletSource = project.SourceFiles.FirstOrDefault(s =>
                        string.Equals(s.FileName, tabletFileName, StringComparison.OrdinalIgnoreCase));
                    if (tabletSource == null)
                    {
                        var fi = new FileInfo(actualPath);
                        tabletSource = new LoadedSourceFile
                        {
                            FilePath = actualPath,
                            FileName = tabletFileName,
                            FormatType = Path.GetExtension(actualPath).TrimStart('.').ToUpperInvariant(),
                            DetectedDiscipline = "Планшет",
                            LoadedAt = DateTime.Now,
                            Summary = "Планшет административной топоосновы. " + tab.CrsDecision,
                            IsIncluded = true,
                            FileSizeBytes = fi.Exists ? fi.Length : 0,
                            LastWriteTimeUtc = fi.Exists ? fi.LastWriteTimeUtc : DateTime.MinValue
                        };
                        project.SourceFiles.Add(tabletSource);
                    }
                    else
                    {
                        tabletSource.FilePath = actualPath;
                        if (string.IsNullOrWhiteSpace(tabletSource.DetectedDiscipline))
                            tabletSource.DetectedDiscipline = "Планшет";
                        if (string.IsNullOrWhiteSpace(tabletSource.Summary))
                            tabletSource.Summary = "Планшет административной топоосновы. " + tab.CrsDecision;
                    }

                    foreach (var ent in tempModel.CadEntities)
                    {
                        var clippedPts = new List<(double X, double Y)>();
                        var clippedZ = new List<double>();
                        for (int i = 0; i < ent.Points.Count; i++)
                        {
                            double px = ent.Points[i].X;
                            double py = ent.Points[i].Y;
                            if (tab.UseMskVladivostokTransform)
                                (px, py) = GeoAndRasterEngine.MskVladivostokToMsk25ForGeodesy(px, py);

                            clippedPts.Add((px, py));
                            clippedZ.Add(i < ent.PointZ.Count ? ent.PointZ[i] : 0.0);
                        }

                        if (clippedPts.Count >= 2)
                        {
                            double eMinX = clippedPts.Min(p => p.X), eMaxX = clippedPts.Max(p => p.X);
                            double eMinY = clippedPts.Min(p => p.Y), eMaxY = clippedPts.Max(p => p.Y);
                            if (!BboxIntersects((eMinX, eMinY, eMaxX, eMaxY), (pMinX, pMinY, pMaxX, pMaxY)))
                                continue;

                            // Не обрезаем вершины по рамке проекта: иначе длинная полилиния
                            // теряет внешние вершины и ломается. Импортируем сущность целиком.
                            ent.Points.Clear();
                            ent.Points.AddRange(clippedPts);
                            ent.PointZ.Clear();
                            ent.PointZ.AddRange(clippedZ);
                            ent.LayerName = $"[Планшет_Адм] {ent.LayerName}";
                            ent.SourceFileName = tabletSource.FileName;
                            ent.IsVisible = tabletSource.IsIncluded;
                            project.CadEntities.Add(ent);
                            totalAdded++;
                        }
                    }
                }
                catch (Exception ex)
                {
                    importErrors++;
                    if (errorSamples.Count < 5)
                        errorSamples.Add($"{tab.FileName}: {ex.GetType().Name}: {ex.Message}");
                }
            }

            LastLoadDiagnostics =
                $"Планшеты: совпало листов {matched.Count}; добавлено сущностей {totalAdded}; " +
                $"выбрано с преобразованием МСК Владивосток→МСК-25 {transformedSheets}; " +
                $"недоступных путей {missingPaths}; пустых импортов {emptyImports}; ошибок импорта {importErrors}. " +
                string.Join(" | ", matched.Select(t => t.FileName + ": " + t.CrsDecision)) +
                (errorSamples.Count > 0 ? " Примеры: " + string.Join(" | ", errorSamples) : string.Empty);

            return (matched.Count, totalAdded);
        }
    }
}
