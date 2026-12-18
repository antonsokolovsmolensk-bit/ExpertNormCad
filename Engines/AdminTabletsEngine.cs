using ACadSharp;
using ACadSharp.Entities;
using ACadSharp.IO;
using ExpertNormCAD.Core;
using ExpertNormCAD.Parsers;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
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

        // Исходная рамка DXF — неизменяемые координаты источника.
        public double RawMinX { get; set; }
        public double RawMinY { get; set; }
        public double RawMaxX { get; set; }
        public double RawMaxY { get; set; }

        // Рассчитанная при индексации рамка отображения/поиска в МСК-25.
        public double MinX_Msk25 { get; set; }
        public double MinY_Msk25 { get; set; }
        public double MaxX_Msk25 { get; set; }
        public double MaxY_Msk25 { get; set; }

        public bool IsMskVladivostok { get; set; }
        // Совместимость с проверками каталога: false означает, что Min/Max_Msk25 уже рассчитаны.
        public bool BoundsAreRawCoordinates { get; set; }
        public bool UseMskVladivostokTransform { get; set; }
        public string CrsDecision { get; set; } = string.Empty;
    }

    public sealed class TabletsCatalog
    {
        // Increment when the tablet source CRS or coordinate-transition contract changes.
        // Old catalogs are rejected so the next index operation rebuilds raw source bounds.
        public int CoordinateTransformVersion { get; set; } = 3;
        public string SourceCoordinateSystem { get; set; } = "МСК Владивосток";
        public string TargetCoordinateSystem { get; set; } = "МСК-25, первая зона";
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

        /// <summary>
        /// Возвращает экранную позицию административного планшета в МСК-25.
        /// Входные CAD-координаты/вершины не изменяются.
        /// </summary>
        public static (double X, double Y) TransformTabletCoordinatesForDisplay(double sourceX, double sourceY)
        {
            var p = GeoAndRasterEngine.MskVladivostokToMsk25ForGeodesy(sourceX, sourceY);
            return (p.CadX, p.CadY);
        }

        public static TabletsCatalog? LoadCatalog()
        {
            try
            {
                if (File.Exists(CatalogPath))
                {
                    var catalog = JsonSerializer.Deserialize<TabletsCatalog>(File.ReadAllText(CatalogPath, Encoding.UTF8));
                    if (catalog == null ||
                        catalog.CoordinateTransformVersion != 3 ||
                        !string.Equals(catalog.SourceCoordinateSystem, "МСК Владивосток", StringComparison.Ordinal) ||
                        !string.Equals(catalog.TargetCoordinateSystem, "МСК-25, первая зона", StringComparison.Ordinal))
                        return null;
                    return catalog;
                }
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
        /// <summary>
        /// Индексирует исходные рамки DXF и сразу рассчитывает отдельные рамки МСК-25.
        /// Геометрия исходного файла при этом не переписывается.
        /// </summary>
        public static TabletsCatalog BuildCatalogFromFiles(IReadOnlyList<string> files, IProgress<(int Done, int Total, string FileName)>? progress = null)
        {
            var bag = new ConcurrentBag<TabletIndexEntry>();
            var errors = new ConcurrentBag<string>();
            int processed = 0;
            int invalidBounds = 0;

            Parallel.ForEach(files, new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Min(2, Math.Max(1, Environment.ProcessorCount - 1))
            }, (file, state) =>
            {
                if (FieldMediaEngine.CancelScanRequested)
                {
                    state.Stop();
                    return;
                }

                try
                {
                    var rawBounds = ExtractQuickBoundingBox(file);
                    if (rawBounds.HasValue)
                        bag.Add(CreateIndexEntry(file, rawBounds.Value));
                    else
                        Interlocked.Increment(ref invalidBounds);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref invalidBounds);
                    if (errors.Count < 20)
                        errors.Add(Path.GetFileName(file) + ": " + ex.GetType().Name + ": " + ex.Message);
                }

                int cur = Interlocked.Increment(ref processed);
                if (cur % 10 == 0 || cur == files.Count)
                    progress?.Report((cur, files.Count, Path.GetFileName(file)));
            });

            // При «Остановить и сохранить» не заменяем рабочий каталог неполным набором.
            if (FieldMediaEngine.CancelScanRequested)
            {
                try { SessionBlackBoxLogger.Log("Планшеты",
                    $"Индексация планшетов остановлена: обработано {processed} из {files.Count}; прежний каталог сохранён."); } catch { }
                return CurrentCatalog ?? new TabletsCatalog();
            }

            var catalog = new TabletsCatalog
            {
                CoordinateTransformVersion = 3,
                SourceCoordinateSystem = "МСК Владивосток",
                TargetCoordinateSystem = "МСК-25, первая зона",
                RootFolder = files.Count > 0 ? (Path.GetDirectoryName(files[0]) ?? string.Empty) : string.Empty,
                IndexedAtUtc = DateTime.UtcNow,
                Entries = bag.OrderBy(e => e.FileName).ToList()
            };
            SaveCatalog(catalog);

            LastLoadDiagnostics =
                $"Индекс планшетов v3: файлов {files.Count}; зарегистрировано рамок {catalog.Entries.Count}; " +
                $"непрочитанных/без координат {invalidBounds}; CRS источника МСК Владивосток; " +
                $"целевая CRS МСК-25, первая зона; координаты рамок рассчитаны и сохранены при индексации." +
                (errors.Count > 0 ? " Ошибки: " + string.Join(" | ", errors.Take(5)) : string.Empty);
            try { SessionBlackBoxLogger.Log("Планшеты", LastLoadDiagnostics); } catch { }
            return catalog;
        }

        private static TabletIndexEntry CreateIndexEntry(
            string file,
            (double MinX, double MinY, double MaxX, double MaxY) rawBounds)
        {
            var targetBounds = TransformBoundsToMsk25(rawBounds);
            return new TabletIndexEntry
            {
                FilePath = file,
                FileName = Path.GetFileName(file),
                RawMinX = rawBounds.MinX,
                RawMinY = rawBounds.MinY,
                RawMaxX = rawBounds.MaxX,
                RawMaxY = rawBounds.MaxY,
                MinX_Msk25 = targetBounds.MinX,
                MinY_Msk25 = targetBounds.MinY,
                MaxX_Msk25 = targetBounds.MaxX,
                MaxY_Msk25 = targetBounds.MaxY,
                IsMskVladivostok = true,
                BoundsAreRawCoordinates = false,
                UseMskVladivostokTransform = true,
                CrsDecision = "Индекс v3: исходная рамка сохранена отдельно; рамка МСК-25 рассчитана при индексации."
            };
        }

        private static (double MinX, double MinY, double MaxX, double MaxY) TransformBoundsToMsk25(
            (double MinX, double MinY, double MaxX, double MaxY) rawBounds)
        {
            // 5×5 сетка по рамке сохраняет корректность даже при последующем
            // расширении модели перехода за пределы простой линейной аффинной формы.
            var samples = new List<(double E, double N)>(25);
            for (int row = 0; row <= 4; row++)
            {
                double sourceY = rawBounds.MinY + (rawBounds.MaxY - rawBounds.MinY) * row / 4.0;
                for (int column = 0; column <= 4; column++)
                {
                    double sourceX = rawBounds.MinX + (rawBounds.MaxX - rawBounds.MinX) * column / 4.0;
                    var p = GeoAndRasterEngine.MskVladivostokToMsk25ForGeodesy(sourceX, sourceY);
                    samples.Add((p.CadX, p.CadY));
                }
            }

            return (
                samples.Min(p => p.E),
                samples.Min(p => p.N),
                samples.Max(p => p.E),
                samples.Max(p => p.N));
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

        private static (double MinX, double MinY, double MaxX, double MaxY)? TryExtractDxfBoundsTolerant(string file)
        {
            try
            {
                var lines = File.ReadAllLines(file);
                double minX = double.MaxValue, minY = double.MaxValue;
                double maxX = double.MinValue, maxY = double.MinValue;
                int count = 0;
                bool inEntities = false;
                var pendingX = new Dictionary<int, double>();

                void Add(double x, double y)
                {
                    if (!double.IsFinite(x) || !double.IsFinite(y) ||
                        (Math.Abs(x) < 10 && Math.Abs(y) < 10)) return;
                    minX = Math.Min(minX, x);
                    minY = Math.Min(minY, y);
                    maxX = Math.Max(maxX, x);
                    maxY = Math.Max(maxY, y);
                    count++;
                }

                for (int i = 0; i + 1 < lines.Length;)
                {
                    if (!int.TryParse(lines[i].Trim(), NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out int code))
                    {
                        // Resynchronise one line at a time; malformed code lines must not
                        // cause the following valid entity marker/value pair to be lost.
                        i++;
                        continue;
                    }

                    string value = lines[i + 1].Trim();
                    i += 2;
                    if (code == 0 && value.Equals("SECTION", StringComparison.OrdinalIgnoreCase))
                    {
                        if (i + 1 < lines.Length &&
                            int.TryParse(lines[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int sectionCode) &&
                            sectionCode == 2)
                        {
                            inEntities = lines[i + 1].Trim().Equals("ENTITIES", StringComparison.OrdinalIgnoreCase);
                            i += 2;
                        }
                        continue;
                    }
                    if (code == 0 && value.Equals("ENDSEC", StringComparison.OrdinalIgnoreCase))
                    {
                        inEntities = false;
                        pendingX.Clear();
                        continue;
                    }
                    if (!inEntities) continue;

                    if (code is >= 10 and <= 13 &&
                        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedX))
                    {
                        pendingX[code] = parsedX;
                    }
                    else if (code is >= 20 and <= 23 &&
                        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double y))
                    {
                        int xCode = code - 10;
                        if (pendingX.TryGetValue(xCode, out double matchedX))
                        {
                            Add(matchedX, y);
                            pendingX.Remove(xCode);
                        }
                    }
                }

                return count >= 2 ? (minX, minY, maxX, maxY) : null;
            }
            catch { return null; }
        }

        public static (double MinX, double MinY, double MaxX, double MaxY)? ExtractQuickBoundingBox(string file)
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
                CadDocument doc;
                if (ext == ".dwg")
                {
                    doc = DwgReader.Read(file, new DwgReaderConfiguration { Failsafe = true });
                }
                else
                {
                    try
                    {
                        doc = DxfReader.Read(file, new DxfReaderConfiguration { Failsafe = true });
                    }
                    catch when (TryExtractDxfBoundsTolerant(file) is { } fallbackBounds)
                    {
                        // Some legacy survey DXFs contain malformed group-code lines.
                        // A tolerant ENTITIES-only pass still recovers their coordinate frame.
                        return fallbackBounds;
                    }
                }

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

            var entry = CreateIndexEntry(filePath, bounds.Value);
            var previousCatalog = CurrentCatalog;
            CurrentCatalog = new TabletsCatalog
            {
                CoordinateTransformVersion = 3,
                SourceCoordinateSystem = "МСК Владивосток",
                TargetCoordinateSystem = "МСК-25, первая зона",
                RootFolder = Path.GetDirectoryName(filePath) ?? string.Empty,
                IndexedAtUtc = DateTime.UtcNow,
                Entries = new List<TabletIndexEntry> { entry }
            };
            try
            {
                var existingSource = project.SourceFiles.FirstOrDefault(source =>
                    string.Equals(source.FilePath, filePath, StringComparison.OrdinalIgnoreCase));
                if (existingSource != null)
                    existingSource.IsIncluded = true;

                return LoadMatchingTabletsForProject(project, bufferMeters, progress);
            }
            finally
            {
                CurrentCatalog = previousCatalog;
            }
        }

        private static string GetTabletSheetIdentity(string fileName)
        {
            string identity = Path.GetFileNameWithoutExtension(fileName).Trim();
            // Сети и основа планшета — два самостоятельных исходных DWG одного листа.
            // Суффикс может быть записан как "_СЕТИ" или " СЕТИ".
            if (identity.EndsWith("сети", StringComparison.OrdinalIgnoreCase))
                identity = identity.Substring(0, identity.Length - 4).TrimEnd(' ', '_', '-');
            return identity;
        }

        public static (int MatchedTablets, int AddedEntities) LoadMatchingTabletsForProject(
            UnifiedProjectModel project,
            double bufferMeters = 250.0,
            IProgress<(int Done, int Total, string FileName)>? progress = null)
        {
            if (FieldMediaEngine.CancelScanRequested)
                return (0, 0);

            if (CurrentCatalog == null || CurrentCatalog.Entries.Count == 0)
            {
                LastLoadDiagnostics = "Каталог планшетов v3 пуст: сначала выполните индексацию исходных DXF.";
                return (0, 0);
            }

            var projectEntities = project.CadEntities
                .Where(e => e.IsVisible &&
                            !e.LayerName.StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase) &&
                            !e.LayerName.Contains("ЕГРН", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var projPts = new List<(double X, double Y)>();
            bool hasExplicitBoundary = project.ProjectBoundaryPolygon.Count >= 3;
            if (hasExplicitBoundary)
            {
                projPts.AddRange(project.ProjectBoundaryPolygon.Where(p =>
                    double.IsFinite(p.X) && double.IsFinite(p.Y) &&
                    Math.Abs(p.X) > 100 && Math.Abs(p.Y) > 100 &&
                    Math.Abs(p.X) <= 20_000_000 && Math.Abs(p.Y) <= 20_000_000));
            }
            else
            {
                int totalProjectPoints = projectEntities.Sum(e => e.Points.Count);
                int pointStride = Math.Max(1, totalProjectPoints / 50000);
                int pointIndex = 0;
                foreach (var entity in projectEntities)
                {
                    foreach (var point in entity.Points)
                    {
                        if (pointIndex++ % pointStride != 0) continue;
                        if (!double.IsFinite(point.X) || !double.IsFinite(point.Y)) continue;
                        if (Math.Abs(point.X) <= 100 || Math.Abs(point.Y) <= 100 ||
                            Math.Abs(point.X) > 20_000_000 || Math.Abs(point.Y) > 20_000_000)
                            continue;
                        projPts.Add(point);
                    }
                }
            }

            if (projPts.Count < 2)
            {
                LastLoadDiagnostics = "Поиск планшетов остановлен: нет надёжной видимой геометрии объекта или явной границы.";
                try { SessionBlackBoxLogger.Log("Планшеты", LastLoadDiagnostics); } catch { }
                return (0, 0);
            }

            var xs = projPts.Select(p => p.X).OrderBy(x => x).ToList();
            var ys = projPts.Select(p => p.Y).OrderBy(y => y).ToList();
            double pMinX, pMaxX, pMinY, pMaxY;
            if (hasExplicitBoundary)
            {
                // Храним геометрическую рамку без буфера; буфер применяется один раз
                // при сравнении с рамкой планшета ниже.
                pMinX = xs.Min();
                pMaxX = xs.Max();
                pMinY = ys.Min();
                pMaxY = ys.Max();
            }
            else
            {
                // На проектах без явной границы используем устойчивый диапазон видимых
                // точек и предельный радиус 1500 м, чтобы единичные выбросы не втягивали
                // удалённые листы из других районов. Буфер применяется ниже ровно один раз.
                int iLow = Math.Max(0, (int)(xs.Count * 0.05));
                int iHigh = Math.Min(xs.Count - 1, (int)(xs.Count * 0.95));
                double cx = (xs[iLow] + xs[iHigh]) * 0.5;
                double cy = (ys[iLow] + ys[iHigh]) * 0.5;
                pMinX = Math.Max(xs[iLow], cx - 1500.0);
                pMaxX = Math.Min(xs[iHigh], cx + 1500.0);
                pMinY = Math.Max(ys[iLow], cy - 1500.0);
                pMaxY = Math.Min(ys[iHigh], cy + 1500.0);
            }

            var projectBounds = (MinX: pMinX, MinY: pMinY, MaxX: pMaxX, MaxY: pMaxY);
            var matched = new List<TabletIndexEntry>();
            var noMatchDiagnostics = new List<string>();

            foreach (var tab in CurrentCatalog.Entries)
            {
                if (FieldMediaEngine.CancelScanRequested) break;
                if (!tab.IsMskVladivostok ||
                    !double.IsFinite(tab.MinX_Msk25) || !double.IsFinite(tab.MinY_Msk25) ||
                    !double.IsFinite(tab.MaxX_Msk25) || !double.IsFinite(tab.MaxY_Msk25) ||
                    tab.MinX_Msk25 > tab.MaxX_Msk25 || tab.MinY_Msk25 > tab.MaxY_Msk25)
                {
                    noMatchDiagnostics.Add(tab.FileName + ": в каталоге отсутствует корректная целевая рамка МСК-25.");
                    continue;
                }

                var targetBounds = (
                    MinX: tab.MinX_Msk25,
                    MinY: tab.MinY_Msk25,
                    MaxX: tab.MaxX_Msk25,
                    MaxY: tab.MaxY_Msk25);

                tab.UseMskVladivostokTransform = true;
                tab.CrsDecision =
                    $"Источник МСК Владивосток; исходная рамка E/N=[{tab.RawMinX:F3}..{tab.RawMaxX:F3}]×[{tab.RawMinY:F3}..{tab.RawMaxY:F3}]; " +
                    $"сохранённая рамка отображения МСК-25 E/N=[{targetBounds.MinX:F3}..{targetBounds.MaxX:F3}]×[{targetBounds.MinY:F3}..{targetBounds.MaxY:F3}].";

                // Сопоставляем прямоугольную рамку листа с устойчивой рамкой проекта.
                // Проверка только центра листа против редких вершин объекта ошибочно
                // отбрасывает планшеты, чья рамка подходит к объекту/перекрывает его,
                // но центр листа дальше буфера.
                double dxToProject = Math.Max(0.0, Math.Max(pMinX - targetBounds.MaxX, targetBounds.MinX - pMaxX));
                double dyToProject = Math.Max(0.0, Math.Max(pMinY - targetBounds.MaxY, targetBounds.MinY - pMaxY));
                double distanceToProjectEnvelope = Math.Sqrt(dxToProject * dxToProject + dyToProject * dyToProject);

                if (FieldMediaEngine.CancelScanRequested) break;
                if (distanceToProjectEnvelope <= bufferMeters)
                    matched.Add(tab);
                else
                {
                    double tabletCenterX = (targetBounds.MinX + targetBounds.MaxX) * 0.5;
                    double tabletCenterY = (targetBounds.MinY + targetBounds.MaxY) * 0.5;
                    noMatchDiagnostics.Add(tab.FileName +
                        $": рамка планшета МСК-25 не пересекает окно объекта с буфером {bufferMeters:F0} м; " +
                        $"расстояние от рамки до окна {distanceToProjectEnvelope:F1} м, " +
                        $"центр=({tabletCenterX:F3}; {tabletCenterY:F3}). " + tab.CrsDecision);
                }
            }

            // Если одна версия планшета (например, *_СЕТИ.dwg) пространственно
            // совпала с объектом, подключаем и парную версию без суффикса СЕТИ.
            // Это разные исходные документы, а не дубликаты: обе версии должны
            // оставаться отдельными источниками и отдельными наборами CAD-объектов.
            if (matched.Count > 0)
            {
                var matchedDirectories = matched
                    .Select(entry => Path.GetDirectoryName(entry.FilePath) ?? string.Empty)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var matchedIdentities = new HashSet<string>(
                    matched.Select(entry => GetTabletSheetIdentity(entry.FileName)),
                    StringComparer.OrdinalIgnoreCase);
                var matchedPaths = new HashSet<string>(
                    matched.Select(entry => Path.GetFullPath(entry.FilePath)),
                    StringComparer.OrdinalIgnoreCase);

                foreach (var companion in CurrentCatalog.Entries)
                {
                    if (FieldMediaEngine.CancelScanRequested) break;
                    if (!matchedIdentities.Contains(GetTabletSheetIdentity(companion.FileName)))
                        continue;
                    string companionDirectory = Path.GetDirectoryName(companion.FilePath) ?? string.Empty;
                    if (!matchedDirectories.Contains(companionDirectory, StringComparer.OrdinalIgnoreCase))
                        continue;
                    string fullPath;
                    try { fullPath = Path.GetFullPath(companion.FilePath); }
                    catch { continue; }
                    if (matchedPaths.Add(fullPath))
                        matched.Add(companion);
                }
            }

            if (FieldMediaEngine.CancelScanRequested)
                return (matched.Count, 0);

            if (matched.Count == 0)
            {
                LastLoadDiagnostics =
                    $"Совпадающих планшетов нет. Окно объекта МСК-25: E=[{pMinX:F3}..{pMaxX:F3}], N=[{pMinY:F3}..{pMaxY:F3}], " +
                    $"буфер {bufferMeters:F0} м; каталог v3 содержит {CurrentCatalog.Entries.Count} листов. " +
                    string.Join(" | ", noMatchDiagnostics.Take(5));
                try { SessionBlackBoxLogger.Log("Планшеты", LastLoadDiagnostics); } catch { }
                return (0, 0);
            }

            int totalAdded = 0, totalLabelsAdded = 0, reusedEntities = 0;
            int missingPaths = 0, importErrors = 0, emptyImports = 0;
            var errorSamples = new List<string>();
            // Legacy marker: the previous implementation automatically enabled every discovered tablet.
            const string legacyAutoEnableMarker = "TabletDisplayTransform=MSK-Vladivostok-to-MSK25-v1";
            for (int idx = 0; idx < matched.Count; idx++)
            {
                if (FieldMediaEngine.CancelScanRequested) break;
                var tab = matched[idx];
                progress?.Report((idx + 1, matched.Count, tab.FileName));
                string? actualPath = ResolveActualTabletPath(tab.FilePath);
                if (string.IsNullOrEmpty(actualPath))
                {
                    missingPaths++;
                    continue;
                }

                try
                {
                    var tabletSource = project.SourceFiles.FirstOrDefault(source =>
                        string.Equals(source.FileName, tab.FileName, StringComparison.OrdinalIgnoreCase));

                    int existingEntities = project.CadEntities.Count(e =>
                        string.Equals(Path.GetFileName(e.SourceFileName), tab.FileName, StringComparison.OrdinalIgnoreCase) &&
                        e.LayerName.StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase));
                    int existingLabels = project.TextLabels.Count(label =>
                        string.Equals(Path.GetFileName(label.SourceFile), tab.FileName, StringComparison.OrdinalIgnoreCase) &&
                        label.LayerName.StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase));

                    if (tabletSource != null &&
                        string.Equals(tabletSource.DetectedDiscipline, "Планшет", StringComparison.OrdinalIgnoreCase) &&
                        existingEntities + existingLabels > 0)
                    {
                        // Старые проекты могли сохранить IsIncluded=true из-за прежнего автоподключения всех листов.
                        // Однократно снимаем это автоматическое включение по legacy-маркеру; после этого
                        // краткое Summary сохраняется и последующие открытия уважают выбор пользователя.
                        if (tabletSource.Summary.Contains(legacyAutoEnableMarker, StringComparison.Ordinal))
                            tabletSource.IsIncluded = false;
                        tabletSource.Summary = $"Планшет {Path.GetExtension(actualPath).TrimStart('.').ToUpperInvariant()}.";
                        // IsIncluded означает участие источника в рабочей модели, а не право
                        // пользователя просматривать его содержимое. Геометрия планшета доступна
                        // для просмотра; общий переключатель «Планшеты» управляет её отображением.
                        foreach (var ent in project.CadEntities.Where(e =>
                            string.Equals(Path.GetFileName(e.SourceFileName), tab.FileName, StringComparison.OrdinalIgnoreCase) &&
                            e.LayerName.StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase)))
                            ent.IsVisible = true;
                        foreach (var label in project.TextLabels.Where(label =>
                            string.Equals(Path.GetFileName(label.SourceFile), tab.FileName, StringComparison.OrdinalIgnoreCase) &&
                            label.LayerName.StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase)))
                            label.IsVisible = true;

                        reusedEntities += existingEntities + existingLabels;
                        continue;
                    }

                    // Удаляем только ранее подключённую копию планшета. Не трогаем
                    // обычный проектный DXF с совпадающим именем файла.
                    bool sourceWasTablet = tabletSource != null &&
                        (string.Equals(tabletSource.DetectedDiscipline, "Планшет", StringComparison.OrdinalIgnoreCase) ||
                         tabletSource.Summary.Contains("планшет", StringComparison.OrdinalIgnoreCase));
                    project.CadEntities.RemoveAll(e =>
                        string.Equals(Path.GetFileName(e.SourceFileName), tab.FileName, StringComparison.OrdinalIgnoreCase) &&
                        (e.LayerName.StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase) || sourceWasTablet));
                    project.TextLabels.RemoveAll(label =>
                        string.Equals(Path.GetFileName(label.SourceFile), tab.FileName, StringComparison.OrdinalIgnoreCase) &&
                        (label.LayerName.StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase) || sourceWasTablet));

                    var tempModel = new UnifiedProjectModel();
                    UniversalFileImporter.ImportFiles(new[] { actualPath }, tempModel);
                    if (tempModel.CadEntities.Count == 0 && tempModel.TextLabels.Count == 0)
                    {
                        emptyImports++;
                        continue;
                    }

                    if (tabletSource == null)
                    {
                        var fi = new FileInfo(actualPath);
                        tabletSource = new LoadedSourceFile
                        {
                            FilePath = actualPath,
                            FileName = Path.GetFileName(actualPath),
                            FormatType = Path.GetExtension(actualPath).TrimStart('.').ToUpperInvariant(),
                            DetectedDiscipline = "Планшет",
                            LoadedAt = DateTime.Now,
                            IsIncluded = false,
                            FileSizeBytes = fi.Exists ? fi.Length : 0,
                            LastWriteTimeUtc = fi.Exists ? fi.LastWriteTimeUtc : DateTime.MinValue
                        };
                        project.SourceFiles.Add(tabletSource);
                    }
                    else
                    {
                        tabletSource.FilePath = actualPath;
                        // Сохраняем IsIncluded: выбор пользователя не сбрасывается автопоиском.
                        tabletSource.DetectedDiscipline = "Планшет";
                    }

                    // Короткое описание для списка источников; CRS и transform остаются в диагностике.
                    tabletSource.Summary = $"Планшет {Path.GetExtension(actualPath).TrimStart('.').ToUpperInvariant()}.";

                    foreach (var ent in tempModel.CadEntities)
                    {
                        if (ent.Points.Count == 0) continue;
                        ent.LayerName = $"[Планшет_Адм] {ent.LayerName}";
                        ent.SourceFileName = tabletSource.FileName;
                        // Не прячем данные планшета из инспекции из-за IsIncluded=false.
                        // Рабочее включение источника и доступность просмотра — разные состояния.
                        ent.IsVisible = true;
                        project.CadEntities.Add(ent);
                        totalAdded++;
                    }

                    foreach (var label in tempModel.TextLabels)
                    {
                        label.LayerName = $"[Планшет_Адм] {label.LayerName}";
                        label.SourceFile = tabletSource.FileName;
                        label.IsVisible = true;
                        project.TextLabels.Add(label);
                        totalLabelsAdded++;
                    }
                }
                catch (Exception ex)
                {
                    importErrors++;
                    if (errorSamples.Count < 5)
                        errorSamples.Add($"{tab.FileName}: {ex.GetType().Name}: {ex.Message}");
                }
            }

            if (totalAdded > 0 || totalLabelsAdded > 0 || reusedEntities > 0)
            {
                project.RebuildLayerStatesFromEntities();
                foreach (var layer in project.LayerStates.Where(layer =>
                    layer.LayerName.StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase)))
                    layer.IsVisible = true;
            }

            LastLoadDiagnostics =
                $"Планшеты: совпало листов {matched.Count}; новых сущностей {totalAdded}; новых подписей {totalLabelsAdded}; " +
                $"повторно использовано без переимпорта {reusedEntities}; доступно для отображения {totalAdded + totalLabelsAdded + reusedEntities}; " +
                $"источник МСК Владивосток → рамки МСК-25 зарегистрированы при индексации; геометрия DXF не изменялась; " +
                $"недоступных путей {missingPaths}; пустых импортов {emptyImports}; ошибок импорта {importErrors}; " +
                $"не прошло пространственный фильтр до добавления парных версий {noMatchDiagnostics.Count}. " +
                (noMatchDiagnostics.Count > 0 ? "Ближайшие неподходящие листы: " + string.Join(" | ", noMatchDiagnostics.Take(10)) + ". " : string.Empty) +
                string.Join(" | ", matched.Select(tab => tab.FileName + ": " + tab.CrsDecision)) +
                (errorSamples.Count > 0 ? " Примеры: " + string.Join(" | ", errorSamples) : string.Empty);
            try { SessionBlackBoxLogger.Log("Планшеты", LastLoadDiagnostics); } catch { }

            return (matched.Count, totalAdded + totalLabelsAdded + reusedEntities);
        }
    }
}
