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

            Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount - 1) }, file =>
            {
                try
                {
                    var bbox = ExtractQuickBoundingBox(file);
                    if (bbox.HasValue)
                    {
                        var (minX, minY, maxX, maxY) = bbox.Value;
                        // Если координаты в диапазоне МСК Владивосток (< 500 000), переводим рамку в МСК-25
                        bool isMskVladik = Math.Max(Math.Abs(minX), Math.Abs(maxX)) < 500000.0;
                        if (isMskVladik)
                        {
                            var c1 = GeoAndRasterEngine.MskVladivostokToMsk25(minX, minY);
                            var c2 = GeoAndRasterEngine.MskVladivostokToMsk25(maxX, maxY);
                            minX = Math.Min(c1.CadX, c2.CadX);
                            maxX = Math.Max(c1.CadX, c2.CadX);
                            minY = Math.Min(c1.CadY, c2.CadY);
                            maxY = Math.Max(c1.CadY, c2.CadY);
                        }

                        bag.Add(new TabletIndexEntry
                        {
                            FilePath = file,
                            FileName = Path.GetFileName(file),
                            MinX_Msk25 = minX,
                            MinY_Msk25 = minY,
                            MaxX_Msk25 = maxX,
                            MaxY_Msk25 = maxY,
                            IsMskVladivostok = isMskVladik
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
                    if (count > 400) break; // Для определения рамки планшета достаточно первых 400 вершин
                }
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
                    .SelectMany(s => s.DxfFiles ?? new List<string>())
                    .FirstOrDefault(f => Path.GetFileName(f).Equals(fileName, StringComparison.OrdinalIgnoreCase) && File.Exists(f));
            }
            catch { return null; }
        }

        public static (int MatchedTablets, int AddedEntities) LoadMatchingTabletsForProject(
    UnifiedProjectModel project,
    double bufferMeters = 250.0,
    IProgress<(int Done, int Total, string FileName)>? progress = null)
        {
            if (CurrentCatalog == null || CurrentCatalog.Entries.Count == 0)
            {
                try { SessionBlackBoxLogger.Log("Планшеты", "Подбор пропущен: каталог планшетов пуст или не создан."); } catch { }
                return (0, 0);
            }

            var projPts = project.CadEntities
                .Where(e => !e.LayerName.StartsWith("[Планшет_Адм]") && !e.LayerName.Contains("ЕГРН", StringComparison.OrdinalIgnoreCase))
                .SelectMany(e => e.Points)
                .Where(p => Math.Abs(p.X) > 100 || Math.Abs(p.Y) > 100)
                .ToList();

            if (projPts.Count < 2)
            {
                try { SessionBlackBoxLogger.Log("Планшеты", $"Подбор пропущен: недостаточно координат проекта ({projPts.Count} точек)."); } catch { }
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

            var matched = CurrentCatalog.Entries
                .Where(t => !(t.MaxX_Msk25 < pMinX || t.MinX_Msk25 > pMaxX || t.MaxY_Msk25 < pMinY || t.MinY_Msk25 > pMaxY))
                .Take(25) // Жёсткий предохранитель: не более 25 листов за один проход
                .ToList();

            try
            {
                SessionBlackBoxLogger.Log("Планшеты",
                    $"Каталог={CurrentCatalog.Entries.Count}; точек проекта={projPts.Count}; окно МСК-25 E=[{pMinX:F0}..{pMaxX:F0}], N=[{pMinY:F0}..{pMaxY:F0}]; совпало листов={matched.Count}.");
            }
            catch { }

            if (matched.Count == 0) return (0, 0);

            project.CadEntities.RemoveAll(e => e.LayerName.StartsWith("[Планшет_Адм]"));
            project.TextLabels.RemoveAll(t => t.LayerName.StartsWith("[Планшет_Адм]"));
            int totalAdded = 0;

            for (int idx = 0; idx < matched.Count; idx++)
            {
                var tab = matched[idx];
                progress?.Report((idx + 1, matched.Count, tab.FileName));
                // Диск мог сменить букву (F:\ → D:\ / E:\) — ищем актуальный путь
                string? actualPath = ResolveActualTabletPath(tab.FilePath);
                if (string.IsNullOrEmpty(actualPath)) continue;

                try
                {
                    var tempModel = new UnifiedProjectModel();
                    UniversalFileImporter.ImportFiles(new[] { actualPath }, tempModel);

                    // Совпадение рамки листа уже проверено выше. Не обрезаем каждую сущность
                    // по рамке исходного объекта: это удаляло длинные линии и подписи планшета.
                    foreach (var ent in tempModel.CadEntities)
                    {
                        if (tab.IsMskVladivostok)
                        {
                            for (int i = 0; i < ent.Points.Count; i++)
                            {
                                var converted = GeoAndRasterEngine.MskVladivostokToMsk25(
                                    ent.Points[i].X, ent.Points[i].Y);
                                ent.Points[i] = (converted.CadX, converted.CadY);
                            }
                        }

                        ent.LayerName = $"[Планшет_Адм] {ent.LayerName}";
                        project.CadEntities.Add(ent);
                        totalAdded++;
                    }

                    foreach (var label in tempModel.TextLabels)
                    {
                        if (tab.IsMskVladivostok)
                        {
                            var converted = GeoAndRasterEngine.MskVladivostokToMsk25(label.X, label.Y);
                            label.X = converted.CadX;
                            label.Y = converted.CadY;
                        }

                        label.LayerName = $"[Планшет_Адм] {label.LayerName}";
                        project.TextLabels.Add(label);
                    }
                }
                catch { }
            }

            try
            {
                SessionBlackBoxLogger.Log("Планшеты",
                    $"Загрузка завершена: выбрано листов={matched.Count}, добавлено CAD-объектов={totalAdded}, подписей={project.TextLabels.Count(t => t.LayerName.StartsWith("[Планшет_Адм]"))}.");
            }
            catch { }

            return (matched.Count, totalAdded);
        }
    }
}
