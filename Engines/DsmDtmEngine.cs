using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    /// <summary>Semantic class of an elevation observation. Unknown is never assumed to be ground.</summary>
    public enum SurfacePointClass { Unknown = 0, Ground = 1, AboveGround = 2 }

    public sealed record SurfaceObservation(double X, double Y, double Z,
        SurfacePointClass Class = SurfacePointClass.Unknown, string Source = "");

    public sealed record SurfaceGridOptions(double CellSize = 1.0, double SearchRadius = 3.0,
        double SpikeRadius = 2.0, double SpikeThreshold = 3.0, int MinimumNeighbours = 3);

    public sealed class SurfaceRaster
    {
        public int Columns { get; }
        public int Rows { get; }
        public double XllCorner { get; }
        public double YllCorner { get; }
        public double CellSize { get; }
        public double NoDataValue { get; }
        public double[,] Values { get; }

        public SurfaceRaster(int columns, int rows, double xllCorner, double yllCorner,
            double cellSize, double noDataValue = -9999)
        {
            if (columns < 1 || rows < 1 || !double.IsFinite(cellSize) || cellSize <= 0)
                throw new ArgumentOutOfRangeException(nameof(cellSize), "Размеры растра и ячейки должны быть положительными.");
            if ((long)columns * rows > 25_000_000)
                throw new InvalidDataException("Растр превышает ограничение 25 млн ячеек.");
            Columns = columns; Rows = rows; XllCorner = xllCorner; YllCorner = yllCorner;
            CellSize = cellSize; NoDataValue = noDataValue;
            Values = new double[rows, columns];
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < columns; c++) Values[r, c] = noDataValue;
        }

        public bool TrySample(double x, double y, out double z)
        {
            double cf = (x - XllCorner) / CellSize - 0.5;
            double rf = (YllCorner + Rows * CellSize - y) / CellSize - 0.5;
            int c0 = (int)Math.Floor(cf), r0 = (int)Math.Floor(rf);
            double tx = cf - c0, ty = rf - r0, sum = 0, weights = 0;
            for (int dr = 0; dr <= 1; dr++)
            for (int dc = 0; dc <= 1; dc++)
            {
                int rr = r0 + dr, cc = c0 + dc;
                if (rr < 0 || rr >= Rows || cc < 0 || cc >= Columns) continue;
                double v = Values[rr, cc];
                if (!double.IsFinite(v) || v == NoDataValue) continue;
                double w = (dc == 0 ? 1 - tx : tx) * (dr == 0 ? 1 - ty : ty);
                if (w <= 0) continue;
                sum += v * w; weights += w;
            }
            z = weights > 0 ? sum / weights : double.NaN;
            return weights > 0;
        }

        public static SurfaceRaster ReadEsriAscii(string path)
        {
            using var reader = new StreamReader(path);
            var h = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < 6; i++)
            {
                string? line = reader.ReadLine();
                if (line == null) throw new InvalidDataException("Заголовок ESRI ASCII Grid оборван.");
                var p = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length < 2 || !double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                    throw new InvalidDataException("Некорректная строка заголовка: " + line);
                h[p[0]] = v;
            }
            int cols = checked((int)h["ncols"]), rows = checked((int)h["nrows"]);
            double cell = h["cellsize"], nodata = h.GetValueOrDefault("NODATA_value", -9999);
            double xll = h.TryGetValue("xllcorner", out var x) ? x : h["xllcenter"] - cell / 2;
            double yll = h.TryGetValue("yllcorner", out var y) ? y : h["yllcenter"] - cell / 2;
            var grid = new SurfaceRaster(cols, rows, xll, yll, cell, nodata);
            for (int row = 0; row < rows; row++)
            {
                string? line = reader.ReadLine();
                if (line == null) throw new InvalidDataException("В файле отсутствуют строки значений высот.");
                var values = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (values.Length != cols) throw new InvalidDataException($"В строке {row + 1} ожидалось {cols} значений.");
                for (int col = 0; col < cols; col++)
                {
                    if (!double.TryParse(values[col], NumberStyles.Float, CultureInfo.InvariantCulture, out var z))
                        throw new InvalidDataException($"Некорректная высота: строка {row + 1}, столбец {col + 1}.");
                    grid.Values[row, col] = z;
                }
            }
            return grid;
        }

        public void WriteEsriAscii(string path)
        {
            using var w = new StreamWriter(path, false);
            w.WriteLine($"ncols {Columns}");
            w.WriteLine($"nrows {Rows}");
            w.WriteLine($"xllcorner {XllCorner.ToString("R", CultureInfo.InvariantCulture)}");
            w.WriteLine($"yllcorner {YllCorner.ToString("R", CultureInfo.InvariantCulture)}");
            w.WriteLine($"cellsize {CellSize.ToString("R", CultureInfo.InvariantCulture)}");
            w.WriteLine($"NODATA_value {NoDataValue.ToString("R", CultureInfo.InvariantCulture)}");
            // Stream values directly: avoid allocating a second string array for every raster row.
            for (int r = 0; r < Rows; r++)
            {
                for (int c = 0; c < Columns; c++)
                {
                    if (c > 0) w.Write(' ');
                    w.Write(Values[r, c].ToString("R", CultureInfo.InvariantCulture));
                }
                w.WriteLine();
            }
        }
    }

    public sealed class DsmDtmBuildResult
    {
        public IReadOnlyList<SurfaceObservation> Original { get; init; } = Array.Empty<SurfaceObservation>();
        public IReadOnlyList<SurfaceObservation> SuspectedOutliers { get; init; } = Array.Empty<SurfaceObservation>();
        public SurfaceRaster? Dsm { get; init; }
        public SurfaceRaster? Dtm { get; init; }
        /// <summary>Триангулированная верхняя поверхность по всем принятым классам.</summary>
        public TerrainSurface? DsmTin { get; init; }
        public int DsmTinTriangleCount => DsmTin?.TriangleCount ?? 0;
        /// <summary>Точная триангулированная модель грунта; растр DTM остаётся экспортным представлением.</summary>
        public TerrainSurface? DtmTin { get; init; }
        public int GroundTinTriangleCount => DtmTin?.TriangleCount ?? 0;
        public int GroundPointCount { get; init; }
        /// <summary>Area of the accepted Ground convex hull represented by the DTM TIN, square metres when XY is metric.</summary>
        public double GroundTinAreaM2 { get; init; }
        /// <summary>Axis-aligned bounding rectangle area of accepted Ground observations.</summary>
        public double GroundBoundsAreaM2 { get; init; }
        /// <summary>Accepted Ground observations per hectare of the TIN footprint; meaningful only for metric XY.</summary>
        public double GroundPointsPerHectare { get; init; }
        /// <summary>DTM convex-hull area divided by its axis-aligned bounds area (0..1).</summary>
        public double GroundHullFillRatio { get; init; }
        /// <summary>XY locations with conflicting Ground elevations; excluded from DTM/TIN rather than averaged.</summary>
        public int GroundTinConflictingLocations { get; init; }
        public int AboveGroundPointCount { get; init; }
        public int UnclassifiedPointCount { get; init; }
        public string CoordinateWarning { get; init; } = "Перед построением проверьте единую проекцию XY и высотную систему Z.";
    }

    /// <summary>
    /// Session-level unified surface model shared by the map renderer and engineering tools.
    /// Source observations remain authoritative; DSM/DTM are derived, independently sampled surfaces.
    /// </summary>
    public sealed class ProjectSurfaceModel
    {
        public SurfaceRaster? DsmRaster { get; private set; }
        public SurfaceRaster? DtmRaster { get; private set; }
        public TerrainSurface? DsmTin { get; private set; }
        public TerrainSurface? DtmTin { get; private set; }
        public IReadOnlyList<SurfaceObservation> SourceObservations { get; private set; } = Array.Empty<SurfaceObservation>();

        public void Clear()
        {
            DsmRaster = null;
            DtmRaster = null;
            DsmTin = null;
            DtmTin = null;
            SourceObservations = Array.Empty<SurfaceObservation>();
        }

        public void Apply(DsmDtmBuildResult result)
        {
            if (result.Dsm != null) DsmRaster = result.Dsm;
            if (result.DsmTin != null) DsmTin = result.DsmTin;
            if (result.Dtm != null)
            {
                DtmRaster = result.Dtm;
                DtmTin = result.DtmTin;
            }
            SourceObservations = result.Original;
        }

        public bool TrySampleGroundZ(double x, double y, out double z)
        {
            if (DtmTin != null && DtmTin.TrySampleZ(x, y, out z)) return true;
            if (DtmRaster != null && DtmRaster.TrySample(x, y, out z)) return true;
            z = double.NaN;
            return false;
        }

        public bool TrySampleDsmZ(double x, double y, out double z)
        {
            if (DsmTin != null && DsmTin.TrySampleZ(x, y, out z)) return true;
            if (DsmRaster != null && DsmRaster.TrySample(x, y, out z)) return true;
            z = double.NaN;
            return false;
        }

        public bool TrySampleDisplayZ(bool useDsm, double x, double y, out double z) =>
            useDsm ? TrySampleDsmZ(x, y, out z) : TrySampleGroundZ(x, y, out z);

        public bool TryGetBounds(bool useDsm, out double minX, out double minY, out double maxX, out double maxY)
        {
            TerrainSurface? tin = useDsm ? DsmTin : DtmTin;
            SurfaceRaster? raster = useDsm ? DsmRaster : DtmRaster;
            if (tin != null)
            {
                minX = tin.MinX; minY = tin.MinY; maxX = tin.MaxX; maxY = tin.MaxY;
                return maxX > minX && maxY > minY;
            }
            if (raster != null)
            {
                minX = raster.XllCorner; minY = raster.YllCorner;
                maxX = raster.XllCorner + raster.Columns * raster.CellSize;
                maxY = raster.YllCorner + raster.Rows * raster.CellSize;
                return maxX > minX && maxY > minY;
            }
            minX = minY = maxX = maxY = 0;
            return false;
        }
    }

    /// <summary>
    /// First-stage DSM/DTM builder. DSM uses all accepted observations; DTM only explicitly
    /// classified ground observations. Unknown observations are not silently treated as ground.
    /// </summary>
    public static class DsmDtmEngine
    {
        /// <summary>
        /// Conservative layer-name suggestion. Ambiguous curb, retaining-wall, utility and
        /// generic survey layers deliberately remain Unknown for operator review.
        /// </summary>
        public static SurfacePointClass SuggestClassFromSource(string? source)
        {
            string s = (source ?? string.Empty).ToLowerInvariant();
            // Common object layers that represent an above-ground structure or object.
            // Keep retaining walls, curbs, drainage, manholes and stairs Unknown: their
            // surveyed Z may refer to a top, bottom or structural edge, not terrain.
            string[] above =
            {
                "здан", "строен", "кровл", "крыша", "дерев", "кустар", "раститель",
                "крон", "автомоб", "машин", "огражден", "roof", "building", "tree",
                "vegetation", "fence", "vehicle", "гараж", "мет.павил", "опора",
                "мет.конт", "павильон", "контейнер", "отбойн", "ворот", "шлагб", "дор.зн"
            };
            if (above.Any(s.Contains)) return SurfacePointClass.AboveGround;

            // Survey abbreviations confirmed in the 1,212-point field DXF:
            // spot elevations, asphalt, soil road, slope top/toe, concrete, rubble.
            // These are terrain observations; breakline geometry is still a separate
            // constraint and is not implied by this classification.
            string[] ground =
            {
                "отметк", "высот", "рельеф", "земля", "грунт", "асфальт", "дорог",
                "проезд", "плитк", "тротуар", "бетон", "покрыт", "мощен",
                "elevation", "terrain", "ground", "asphalt", "road", "paving", "concrete",
                "отм", "асф", "дор.грун", "подошва", "откос", "бет.площ",
                "бет.плит", "щебен", "вал.асф"
            };
            if (ground.Any(s.Contains)) return SurfacePointClass.Ground;

            // Бордюры и подпорные стенки являются важными геометрическими ограничениями
            // (breaklines), но их Z может быть верхом/низом конструкции. Не выдаём их
            // автоматически за обычный грунт: оставляем для отдельной проверки.
            return SurfacePointClass.Unknown;
        }

        public static IReadOnlyList<SurfaceObservation> ReadXyzCsv(string path)
        {
            var points = new List<SurfaceObservation>();
            foreach (string raw in File.ReadLines(path))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                char sep = line.Contains(';') ? ';' : line.Contains(',') ? ',' : ' ';
                var p = line.Split(sep, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (p.Length < 3 || !Num(p[0], out double x) || !Num(p[1], out double y) || !Num(p[2], out double z))
                    continue; // header rows are allowed
                SurfacePointClass cls = p.Length > 3 ? ParseClass(p[3]) : SurfacePointClass.Unknown;
                if (double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z))
                    points.Add(new SurfaceObservation(x, y, z, cls, Path.GetFileName(path)));
            }
            if (points.Count == 0) throw new InvalidDataException("Не найдены корректные строки XYZ (X,Y,Z).");
            return points;
        }

        public static DsmDtmBuildResult Build(IEnumerable<SurfaceObservation> source,
            SurfaceGridOptions? options = null, IProgress<string>? progress = null)
        {
            options ??= new SurfaceGridOptions();
            Validate(options);
            var original = source.Where(p => double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z)).ToList();
            if (original.Count < 3) throw new InvalidOperationException("Для построения поверхности требуется минимум три высотные точки.");
            progress?.Report("Проверка локальных выбросов; исходные точки сохраняются...");
            var suspects = FindSuspectedOutliers(original, options);
            var suspectSet = new HashSet<SurfaceObservation>(suspects);
            var accepted = original.Where(p => !suspectSet.Contains(p)).ToList();
            if (accepted.Count < 3)
                throw new InvalidOperationException("После исключения подозрительных выбросов осталось меньше трёх точек. Проверьте классификацию и ослабьте параметры фильтра.");
            progress?.Report("Подготовка DSM: для совпадающих XY выбирается верхняя измеренная отметка...");
            // DSM is the upper envelope of accepted observations. A single XY cannot
            // contribute two elevations to a TIN; use the highest observation there.
            // Ground classification is still retained in Original and is not modified.
            var dsmSurfacePoints = accepted
                .GroupBy(p => ((long)Math.Round(p.X * 1000.0), (long)Math.Round(p.Y * 1000.0)))
                .Select(g => g.OrderByDescending(p => p.Z).First())
                .ToList();
            SurfaceRaster? dsm = dsmSurfacePoints.Count > 0 ? BuildGrid(dsmSurfacePoints, options, progress, "DSM") : null;
            TerrainSurface? dsmTin = null;
            if (dsmSurfacePoints.Count >= 3)
            {
                var dsmTinPoints = dsmSurfacePoints
                    .Select(p => new TerrainPoint(p.X, p.Y, p.Z, p.Class.ToString(), p.Source))
                    .ToList();
                var dsmTriangles = Delaunay.Build(dsmTinPoints);
                if (dsmTriangles.Count > 0)
                    dsmTin = new TerrainSurface(dsmTinPoints, dsmTriangles);
            }
            var ground = accepted.Where(p => p.Class == SurfacePointClass.Ground).ToList();
            SurfaceRaster? dtm = null;
            TerrainSurface? dtmTin = null;
            int conflictingGroundLocations = 0;
            var surfaceGround = new List<SurfaceObservation>();
            if (ground.Count >= 3)
            {
                // A TIN cannot represent two different elevations at the same XY. Do not
                // hide a curb/wall/top-bottom ambiguity by taking its median: exclude that
                // XY location from both DTM representations and report it for review.
                var groupedGround = ground.GroupBy(p =>
                    ((long)Math.Round(p.X * 1000.0), (long)Math.Round(p.Y * 1000.0))).ToList();
                const double coincidentElevationToleranceM = 0.05;
                surfaceGround = new List<SurfaceObservation>(groupedGround.Count);
                foreach (var group in groupedGround)
                {
                    double minZ = group.Min(p => p.Z);
                    double maxZ = group.Max(p => p.Z);
                    if (maxZ - minZ > coincidentElevationToleranceM)
                    {
                        conflictingGroundLocations++;
                        continue;
                    }

                    var orderedZ = group.Select(p => p.Z).OrderBy(z => z).ToArray();
                    double z = orderedZ[orderedZ.Length / 2];
                    var first = group.First();
                    surfaceGround.Add(new SurfaceObservation(first.X, first.Y, z,
                        SurfacePointClass.Ground, first.Source));
                }

                if (conflictingGroundLocations > 0)
                    progress?.Report($"Исключено конфликтных XY в Ground: {conflictingGroundLocations:N0} (разброс Z более {coincidentElevationToleranceM:F2} м). Требуется проверка.");

                if (surfaceGround.Count >= 3)
                {
                    progress?.Report("Построение DTM: растр обмена и TIN точной геометрии...");
                    dtm = BuildGrid(surfaceGround, options, progress, "DTM");
                    var tinPoints = surfaceGround
                        .Select(p => new TerrainPoint(p.X, p.Y, p.Z, "Ground", p.Source))
                        .ToList();

                    progress?.Report($"Триангуляция грунтовых точек Делоне: {tinPoints.Count:N0}...");
                    var triangles = Delaunay.Build(tinPoints);
                    if (triangles.Count > 0)
                    {
                        // DTM уже имеет отдельный SurfaceRaster (dtm). Не строим вторую
                        // регулярную DEM-сетку внутри TIN: для 3D отрисовываются исходные
                        // треугольники, а повторная сетка дублировала бы память до 4 млн ячеек.
                        dtmTin = new TerrainSurface(tinPoints, triangles);
                    }
                }
                else progress?.Report("После проверки совпадающих XY осталось меньше трёх опорных точек Ground.");
            }
            else progress?.Report("Недостаточно классифицированных грунтовых точек: DTM пока не строится.");
            double groundBoundsArea = surfaceGround.Count >= 3
                ? (surfaceGround.Max(p => p.X) - surfaceGround.Min(p => p.X)) *
                  (surfaceGround.Max(p => p.Y) - surfaceGround.Min(p => p.Y))
                : 0;
            double groundTinArea = dtmTin?.AreaM2 ?? 0;
            double groundHullFillRatio = groundBoundsArea > 0
                ? Math.Clamp(groundTinArea / groundBoundsArea, 0, 1)
                : 0;
            double groundPointsPerHectare = groundTinArea > 0
                ? surfaceGround.Count / (groundTinArea / 10_000.0)
                : 0;

            return new DsmDtmBuildResult
            {
                Original = original, SuspectedOutliers = suspects, Dsm = dsm, Dtm = dtm,
                DsmTin = dsmTin, DtmTin = dtmTin,
                GroundPointCount = ground.Count,
                GroundTinAreaM2 = groundTinArea,
                GroundBoundsAreaM2 = groundBoundsArea,
                GroundPointsPerHectare = groundPointsPerHectare,
                GroundHullFillRatio = groundHullFillRatio,
                GroundTinConflictingLocations = conflictingGroundLocations,
                AboveGroundPointCount = accepted.Count(p => p.Class == SurfacePointClass.AboveGround),
                UnclassifiedPointCount = accepted.Count(p => p.Class == SurfacePointClass.Unknown)
            };
        }

        private static SurfaceRaster BuildGrid(IReadOnlyList<SurfaceObservation> points,
            SurfaceGridOptions o, IProgress<string>? progress, string surfaceName)
        {
            double minX = points.Min(p => p.X), maxX = points.Max(p => p.X);
            double minY = points.Min(p => p.Y), maxY = points.Max(p => p.Y);
            double cellSize = o.CellSize;
            // Обменный растр DSM/DTM ограничен 2 млн ячеек на поверхность,
            // Два массива double[,] при максимальном размере занимают около 32 МБ суммарно.
            // Исходные XYZ и точные TIN остаются без прореживания.
            const long MaxRasterCells = 2_000_000;
            double x0, y0, colsValue, rowsValue;
            while (true)
            {
                x0 = Math.Floor(minX / cellSize) * cellSize;
                y0 = Math.Floor(minY / cellSize) * cellSize;
                colsValue = Math.Max(1.0, Math.Ceiling((maxX - x0) / cellSize));
                rowsValue = Math.Max(1.0, Math.Ceiling((maxY - y0) / cellSize));
                if (!double.IsFinite(colsValue) || !double.IsFinite(rowsValue) ||
                    colsValue > int.MaxValue || rowsValue > int.MaxValue)
                    throw new InvalidDataException($"{surfaceName}: габариты растра выходят за допустимый диапазон координат.");
                double cellCount = colsValue * rowsValue;
                if (cellCount <= MaxRasterCells) break;

                // Разрешение обменного растра адаптируется к площади проекта.
                // Исходные XYZ и точный TIN не прореживаются и не изменяются.
                double nextCellSize = cellSize * Math.Sqrt(cellCount / MaxRasterCells) * 1.01;
                if (!double.IsFinite(nextCellSize) || nextCellSize <= cellSize)
                    throw new InvalidDataException($"{surfaceName}: невозможно безопасно подобрать размер растра.");
                cellSize = nextCellSize;
            }

            int cols = (int)colsValue, rows = (int)rowsValue;
            if (cellSize > o.CellSize * 1.001)
                progress?.Report($"{surfaceName}: площадь проекта требует более компактного обменного растра; шаг увеличен с {o.CellSize:G} до {cellSize:G} м. Точность TIN по исходным точкам не уменьшается.");

            var grid = new SurfaceRaster(cols, rows, x0, y0, cellSize);
            double searchRadius = Math.Max(o.SearchRadius, cellSize * 1.5);
            double radius2 = searchRadius * searchRadius;
            // Spatial buckets avoid scanning the complete point cloud for every raster cell.
            var buckets = points.GroupBy(p => ((long)Math.Floor(p.X / searchRadius), (long)Math.Floor(p.Y / searchRadius)))
                .ToDictionary(g => g.Key, g => g.ToArray());
            for (int r = 0; r < rows; r++)
            {
                double y = y0 + (rows - r - 0.5) * cellSize;
                for (int c = 0; c < cols; c++)
                {
                    double x = x0 + (c + 0.5) * cellSize;
                    long bx = (long)Math.Floor(x / searchRadius), by = (long)Math.Floor(y / searchRadius);
                    double sum = 0, weights = 0;
                    for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                    {
                        if (!buckets.TryGetValue((bx + dx, by + dy), out var candidates)) continue;
                        foreach (var p in candidates)
                        {
                            double ex = p.X - x, ny = p.Y - y, d2 = ex * ex + ny * ny;
                            if (d2 > radius2) continue;
                            double w = 1.0 / Math.Max(d2, 0.0001);
                            sum += p.Z * w; weights += w;
                        }
                    }
                    if (weights > 0) grid.Values[r, c] = sum / weights;
                }
            }
            return grid;
        }

        private static List<SurfaceObservation> FindSuspectedOutliers(List<SurfaceObservation> points, SurfaceGridOptions o)
        {
            var suspects = new List<SurfaceObservation>();
            if (o.SpikeRadius <= 0 || o.SpikeThreshold <= 0 || points.Count < 7) return suspects;
            double r2 = o.SpikeRadius * o.SpikeRadius;
            // Index observations by spatial bucket so local-neighbour review scales with
            // nearby points instead of comparing every point with the complete cloud.
            var buckets = points
                .Select((point, index) => (point, index,
                    bx: (int)Math.Floor(point.X / o.SpikeRadius),
                    by: (int)Math.Floor(point.Y / o.SpikeRadius)))
                .GroupBy(item => (item.bx, item.by))
                .ToDictionary(group => group.Key, group => group.ToArray());

            for (int i = 0; i < points.Count; i++)
            {
                var p = points[i];
                int bx = (int)Math.Floor(p.X / o.SpikeRadius);
                int by = (int)Math.Floor(p.Y / o.SpikeRadius);
                var neighbourHeights = new List<double>();

                // Compare only within the same semantic class; don't reject roofs against ground.
                for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (!buckets.TryGetValue((bx + dx, by + dy), out var candidates)) continue;
                    foreach (var candidate in candidates)
                    {
                        if (candidate.index == i || candidate.point.Class != p.Class) continue;
                        double ex = candidate.point.X - p.X;
                        double ny = candidate.point.Y - p.Y;
                        if (ex * ex + ny * ny <= r2)
                            neighbourHeights.Add(candidate.point.Z);
                    }
                }

                if (neighbourHeights.Count < Math.Max(3, o.MinimumNeighbours)) continue;
                neighbourHeights.Sort();
                double median = neighbourHeights[neighbourHeights.Count / 2];
                if (Math.Abs(p.Z - median) > o.SpikeThreshold) suspects.Add(p);
            }
            return suspects;
        }

        private static SurfacePointClass ParseClass(string value) => value.Trim().ToUpperInvariant() switch
        {
            "GROUND" or "DTM" or "1" or "ГРУНТ" or "ЗЕМЛЯ" => SurfacePointClass.Ground,
            "ABOVE" or "DSM" or "2" or "BUILDING" or "VEGETATION" or "НАДЗЕМНЫЙ" => SurfacePointClass.AboveGround,
            _ => SurfacePointClass.Unknown
        };

        private static bool Num(string value, out double number) =>
            double.TryParse(value.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out number);

        private static void Validate(SurfaceGridOptions o)
        {
            if (!double.IsFinite(o.CellSize) || o.CellSize <= 0 ||
                !double.IsFinite(o.SearchRadius) || o.SearchRadius <= 0 ||
                !double.IsFinite(o.SpikeRadius) || o.SpikeRadius < 0 ||
                !double.IsFinite(o.SpikeThreshold) || o.SpikeThreshold < 0 || o.MinimumNeighbours < 1)
                throw new ArgumentException("Проверьте размер ячейки, радиус поиска и параметры фильтра выбросов.");
        }
    }
}
