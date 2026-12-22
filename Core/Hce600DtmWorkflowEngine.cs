using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using ExpertNormCAD.Engines;

namespace ExpertNormCAD.Core;

/// <summary>
/// Conservative HCE600 bare-earth DTM workflow. SOR is applied to voxel representatives,
/// PMF classifies ground candidates, explicit polygons are masked, and independent Check
/// points are used only for validation. Source PLY and survey files are never modified.
/// </summary>
public static class Hce600DtmWorkflowEngine
{
    public sealed record Options(
        double CellSize = 0.25,
        double SorVoxelSize = 0.20,
        int SorNeighbors = 8,
        double SorStandardDeviationMultiplier = 1.0,
        int MinimumIndependentCheckPoints = 5,
        double MaximumVrmsMetersExclusive = 0.10);

    public readonly record struct PolygonVertex(double Easting, double Northing);
    public sealed record ExclusionPolygon(string Name, IReadOnlyList<PolygonVertex> Vertices);
    public sealed record DtmBuildResult(
        bool Success, string Message, string DtmPath, string MetadataPath,
        long InputVertices, int SorVoxels, int SorRetainedVoxels, int GroundAnchors,
        int ExcludedCells, int CheckPointsUsed, int CheckPointsOutsideCoverage,
        double CheckVrmsMeters, double CheckBiasMeters, string AccuracyStatus);

    private readonly record struct VoxelKey(long X, long Y, long Z);
    private sealed class VoxelAccumulator
    {
        public double X, Y, Z;
        public int Count;
        public void Add(double x, double y, double z) { X += x; Y += y; Z += z; Count++; }
        public Point Mean => new(X / Count, Y / Count, Z / Count);
    }
    private readonly record struct Point(double X, double Y, double Z);
    private sealed record VoxelPoint(VoxelKey Key, Point Point);
    private sealed record Raster(int Columns, int Rows, double Xll, double Yll, double Cell,
        double NoData, double[] Values);

    public static DtmBuildResult Build(
        string georeferencedPlyPath,
        string outputDtmPath,
        IReadOnlyList<Hce600GroundControlPoint> groundPoints,
        IReadOnlyList<Hce600GroundControlPoint> independentCheckPoints,
        IReadOnlyList<ExclusionPolygon> exclusionPolygons,
        bool coordinateSystemsConfirmed,
        Options? options = null,
        Action<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new Options();
        if (!coordinateSystemsConfirmed)
            throw new InvalidOperationException("Сначала подтвердите совпадение CRS, единиц E/N и вертикального датума пикетов и PLY.");
        if (!File.Exists(georeferencedPlyPath))
            throw new FileNotFoundException("Геопривязанное плотное облако PLY не найдено.", georeferencedPlyPath);
        if (!double.IsFinite(options.CellSize) || options.CellSize <= 0 ||
            !double.IsFinite(options.SorVoxelSize) || options.SorVoxelSize <= 0 ||
            options.SorNeighbors < 3 || options.MinimumIndependentCheckPoints < 3 ||
            !double.IsFinite(options.MaximumVrmsMetersExclusive) || options.MaximumVrmsMetersExclusive <= 0 ||
            !double.IsFinite(options.SorStandardDeviationMultiplier) || options.SorStandardDeviationMultiplier < 0)
            throw new ArgumentOutOfRangeException(nameof(options), "Параметры SOR/DTM должны быть положительными и конечными.");
        if (groundPoints == null || groundPoints.Count < 3)
            throw new InvalidDataException("Для построения DTM нужны минимум три проверенных Ground-пикета.");
        ValidateControlPoints(groundPoints, requireGround: true);
        independentCheckPoints ??= Array.Empty<Hce600GroundControlPoint>();
        exclusionPolygons ??= Array.Empty<ExclusionPolygon>();
        ValidateControlPoints(independentCheckPoints, requireGround: false);
        var pointIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var point in groundPoints.Concat(independentCheckPoints))
            if (!pointIds.Add(point.Id.Trim()))
                throw new InvalidDataException($"PointID «{point.Id}» встречается более одного раза или назначен одновременно Ground и Check.");
        ValidatePolygons(exclusionPolygons);

        string output = Path.GetFullPath(outputDtmPath);
        if (File.Exists(output) || File.Exists(output + ".json") ||
            File.Exists(output + ".qa.json") || File.Exists(output + ".raster-structural.qa.json"))
            throw new IOException("Целевой DTM или его отчёт уже существует; перезапись запрещена.");
        string directory = Path.GetDirectoryName(output)!;
        Directory.CreateDirectory(directory);
        string stem = Path.GetFileNameWithoutExtension(output);
        string candidatePath = Path.Combine(directory, stem + "_GROUND_CANDIDATE.asc");
        string candidateFileName = Path.GetFileName(candidatePath);
        string estimateName = candidateFileName.Contains("DTM_GROUND_CANDIDATE", StringComparison.OrdinalIgnoreCase)
            ? candidateFileName.Replace("DTM_GROUND_CANDIDATE", "DTM_GROUND_SURFACE_ESTIMATE", StringComparison.OrdinalIgnoreCase)
            : Path.GetFileNameWithoutExtension(candidatePath) + "_SURFACE_ESTIMATE" + Path.GetExtension(candidatePath);
        string estimatePath = Path.Combine(directory, estimateName);
        if (File.Exists(candidatePath) || File.Exists(estimatePath) ||
            File.Exists(candidatePath + ".json") || File.Exists(estimatePath + ".json") ||
            File.Exists(output + ".qa.json"))
            throw new IOException("Промежуточные продукты DTM уже существуют; перезапись запрещена.");

        string tempPly = Path.Combine(Path.GetTempPath(), "HCE600_DTM_SOR_" + Guid.NewGuid().ToString("N") + ".ply");
        long inputVertices = 0;
        int voxelCount = 0, retainedCount = 0, excludedCells = 0;
        double sorMean = double.NaN, sorStdDev = double.NaN, sorThreshold = double.NaN;
        try
        {
            progress?.Invoke("SOR: потоковое чтение PLY и построение voxel-представителей...");
            var voxels = new Dictionary<VoxelKey, VoxelAccumulator>();
            PlyPointCloudReader.ReadVertices(georeferencedPlyPath, vertex =>
            {
                if (!double.IsFinite(vertex.X) || !double.IsFinite(vertex.Y) || !double.IsFinite(vertex.Z)) return;
                inputVertices++;
                var key = new VoxelKey(
                    checked((long)Math.Floor(vertex.X / options.SorVoxelSize)),
                    checked((long)Math.Floor(vertex.Y / options.SorVoxelSize)),
                    checked((long)Math.Floor(vertex.Z / options.SorVoxelSize)));
                if (!voxels.TryGetValue(key, out var accumulator))
                    voxels[key] = accumulator = new VoxelAccumulator();
                accumulator.Add(vertex.X, vertex.Y, vertex.Z);
                if (voxels.Count > 2_000_000)
                    throw new InvalidDataException("SOR превысил безопасный предел 2 млн voxel-ячеек; увеличьте размер SOR voxel.");
            }, cancellationToken);
            voxelCount = voxels.Count;
            if (inputVertices < 100 || voxelCount < options.SorNeighbors + 1)
                throw new InvalidDataException("Недостаточно точек для устойчивого SOR/PMF.");

            progress?.Invoke($"SOR: статистическая фильтрация {voxelCount:N0} voxel-представителей...");
            var representatives = voxels.Select(kv => new VoxelPoint(kv.Key, kv.Value.Mean)).ToArray();
            var meanDistances = new double[representatives.Length];
            var neighborBuffer = new List<double>(options.SorNeighbors * 3);
            for (int i = 0; i < representatives.Length; i++)
            {
                if ((i & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                var current = representatives[i];
                neighborBuffer.Clear();
                for (long dx = -1; dx <= 1; dx++)
                for (long dy = -1; dy <= 1; dy++)
                for (long dz = -1; dz <= 1; dz++)
                {
                    if (dx == 0 && dy == 0 && dz == 0) continue;
                    var key = new VoxelKey(current.Key.X + dx, current.Key.Y + dy, current.Key.Z + dz);
                    if (!voxels.TryGetValue(key, out var neighbor)) continue;
                    Point p = neighbor.Mean;
                    double x = current.Point.X - p.X, y = current.Point.Y - p.Y, z = current.Point.Z - p.Z;
                    neighborBuffer.Add(Math.Sqrt(x * x + y * y + z * z));
                }
                if (neighborBuffer.Count < 3)
                {
                    meanDistances[i] = double.PositiveInfinity;
                    continue;
                }
                neighborBuffer.Sort();
                int take = Math.Min(options.SorNeighbors, neighborBuffer.Count);
                double sum = 0;
                for (int n = 0; n < take; n++) sum += neighborBuffer[n];
                meanDistances[i] = sum / take;
            }
            double[] finiteDistances = meanDistances.Where(double.IsFinite).ToArray();
            if (finiteDistances.Length < Math.Max(10, representatives.Length / 10))
                throw new InvalidDataException("SOR: слишком мало voxel-представителей имеют достаточное число соседей; облако может быть разреженным или некорректным.");
            sorMean = finiteDistances.Average();
            double variance = finiteDistances.Average(v => (v - sorMean) * (v - sorMean));
            sorStdDev = Math.Sqrt(variance);
            sorThreshold = sorMean + options.SorStandardDeviationMultiplier * sorStdDev;
            var retained = new List<Point>(finiteDistances.Length);
            for (int i = 0; i < representatives.Length; i++)
                if (double.IsFinite(meanDistances[i]) && meanDistances[i] <= sorThreshold)
                    retained.Add(representatives[i].Point);
            retainedCount = retained.Count;
            if (retainedCount < 100)
                throw new InvalidDataException("SOR удалил почти все точки; DTM не создан.");

            progress?.Invoke($"SOR: сохранено {retainedCount:N0}/{voxelCount:N0} voxel-ячеек. Добавление {groundPoints.Count} Ground-якорей; Check-пикеты в построение не включаются...");
            WriteTemporaryPly(tempPly, retained, groundPoints);
            cancellationToken.ThrowIfCancellationRequested();

            progress?.Invoke("PMF: классификация наземных кандидатов и формирование предварительной поверхности...");
            var pmf = Hce600SurfaceProductEngine.BuildDtmGroundCandidateFromPly(
                tempPly, candidatePath, options.CellSize, progress);
            if (!pmf.Success || !File.Exists(estimatePath))
                throw new InvalidDataException("PMF не сформировал ожидаемую поверхность-оценку.");

            Raster raster = ReadAsciiRaster(estimatePath);
            progress?.Invoke("DTM: применение ручных полигонов исключения...");
            foreach (var polygon in exclusionPolygons)
            {
                for (int row = 0; row < raster.Rows; row++)
                for (int column = 0; column < raster.Columns; column++)
                {
                    double e = raster.Xll + (column + 0.5) * raster.Cell;
                    double n = raster.Yll + (raster.Rows - row - 0.5) * raster.Cell;
                    if (!InsidePolygon(e, n, polygon.Vertices)) continue;
                    int index = row * raster.Columns + column;
                    if (raster.Values[index] != raster.NoData) { raster.Values[index] = raster.NoData; excludedCells++; }
                }
            }
            WriteAsciiRaster(output, raster);
            cancellationToken.ThrowIfCancellationRequested();

            progress?.Invoke("DTM: независимая проверка по Check-пикетам (без подмешивания в модель)...");
            var residuals = new List<double>();
            var checkDetails = new List<object>();
            int outside = 0;
            foreach (var check in independentCheckPoints)
            {
                if (exclusionPolygons.Any(poly => InsidePolygon(check.Easting, check.Northing, poly.Vertices)))
                {
                    outside++;
                    checkDetails.Add(new { pointId = check.Id, status = "EXCLUDED_BY_POLYGON" });
                    continue;
                }
                if (!TrySampleBilinear(raster, check.Easting, check.Northing, out double dtmH))
                {
                    outside++;
                    checkDetails.Add(new { pointId = check.Id, status = "NO_DTM_COVERAGE" });
                    continue;
                }
                double residual = dtmH - check.GroundElevation;
                residuals.Add(residual);
                checkDetails.Add(new { pointId = check.Id, easting = check.Easting, northing = check.Northing,
                    measuredH = check.GroundElevation, dtmH, verticalResidualMeters = residual,
                    reportedHrmsMeters = check.QualityMetricsAvailable ? check.HrmsMeters : (double?)null,
                    reportedVrmsMeters = check.QualityMetricsAvailable ? check.VrmsMeters : (double?)null,
                    reportedQualityMetricsAvailable = check.QualityMetricsAvailable,
                    status = "USED_FOR_INDEPENDENT_VALIDATION" });
            }
            double bias = residuals.Count > 0 ? residuals.Average() : double.NaN;
            double vrms = residuals.Count > 0 ? Math.Sqrt(residuals.Average(v => v * v)) : double.NaN;
            string accuracyStatus = residuals.Count < options.MinimumIndependentCheckPoints
                ? "NOT_ENOUGH_INDEPENDENT_CHECK_POINTS"
                : vrms < options.MaximumVrmsMetersExclusive ? "PASS_VRMS_LT_THRESHOLD" : "FAIL_VRMS_GE_THRESHOLD";

            var qa = Hce600SurfaceRasterQaEngine.Audit(output, "DTM", output + ".raster-structural.qa.json");
            string metadataPath = output + ".json";
            var report = new
            {
                algorithm = "hce600-sor-voxel-pmf-polygon-dtm-v1",
                product = "DTM",
                sourcePly = Path.GetFullPath(georeferencedPlyPath),
                sourcePlySha256 = Sha256(georeferencedPlyPath),
                sourcePlyWasReadOnly = true,
                sourceGroundPointFiles = groundPoints.Select(p => p.SourceFilePath).Distinct().ToArray(),
                sourceGroundPoints = groundPoints.Count,
                sourceIndependentCheckPoints = independentCheckPoints.Count,
                checkPointsUsed = residuals.Count,
                checkPointsOutsideCoverageOrExcluded = outside,
                checkPointResiduals = checkDetails,
                checkPointVerticalResidualDefinition = "DTM interpolated H minus independent measured H; VRMS = sqrt(mean(residual^2)); signed bias is reported separately.",
                independentCheckVrmsMeters = vrms,
                independentCheckBiasMeters = bias,
                requiredVrmsMetersExclusive = options.MaximumVrmsMetersExclusive,
                minimumIndependentCheckPoints = options.MinimumIndependentCheckPoints,
                accuracyStatus,
                sor = new { voxelSize = options.SorVoxelSize, neighbors = options.SorNeighbors,
                    standardDeviationMultiplier = options.SorStandardDeviationMultiplier,
                    inputVertices, voxelCount, retainedVoxels = retainedCount,
                    meanNeighborDistance = sorMean, standardDeviation = sorStdDev, threshold = sorThreshold,
                    method = "Statistical outlier removal on voxel centroids; this is a documented voxelized SOR approximation, not point-level KNN." },
                pmf = new { algorithm = "Progressive morphological opening", groundCandidateRaster = candidatePath,
                    estimatedRaster = estimatePath, slopeDegrees = 12.0, radiiCells = new[] { 1, 3, 7, 15, 31 } },
                polygons = exclusionPolygons.Select(p => new { p.Name, vertices = p.Vertices }).ToArray(),
                excludedCells,
                groundAnchorPolicy = "Only explicit quality-gated Ground points are included as anchors. Independent Check points are never used in SOR, PMF, interpolation or raster fitting.",
                heightPolicy = "Source E/N/H copied unchanged; no second pole-height correction.",
                coordinateReferenceStatus = "OPERATOR_CONFIRMED_FOR_THIS_RUN; no CRS or vertical datum conversion was performed.",
                rasterQaReport = qa.ReportPath,
                limitations = new[] {
                    "VRMS acceptance is meaningful only with independent points surveyed independently and compatible CRS/vertical datum.",
                    "PMF and voxelized SOR are algorithmic candidates; roofs/vegetation may remain and hidden ground is not measured.",
                    "A PASS status does not replace professional review of classification, polygon zones and spatial coverage."
                }
            };
            File.WriteAllText(metadataPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.WriteAllText(output + ".qa.json", JsonSerializer.Serialize(new
            {
                accuracyStatus, independentCheckVrmsMeters = vrms, independentCheckBiasMeters = bias,
                checkPointsUsed = residuals.Count, checkPointsOutsideCoverageOrExcluded = outside,
                requiredVrmsMetersExclusive = options.MaximumVrmsMetersExclusive,
                minimumIndependentCheckPoints = options.MinimumIndependentCheckPoints,
                sorVoxelCount = voxelCount, sorRetainedVoxels = retainedCount, excludedCells,
                structuralRasterStatus = qa.StructuralStatus, structuralRasterWarnings = qa.Warnings
            }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

            return new DtmBuildResult(true,
                $"DTM создан: {raster.Columns}×{raster.Rows}; SOR оставил {retainedCount:N0}/{voxelCount:N0} voxel; исключено ячеек {excludedCells:N0}; независимый VRMS: {(double.IsFinite(vrms) ? (vrms * 100).ToString("0.0", CultureInfo.InvariantCulture) + " см" : "не рассчитан")} ({accuracyStatus}).",
                output, metadataPath, inputVertices, voxelCount, retainedCount, groundPoints.Count,
                excludedCells, residuals.Count, outside, vrms, bias, accuracyStatus);
        }
        catch
        {
            // Do not leave a partially written final DTM that could be mistaken for a valid product.
            TryDelete(output);
            TryDelete(output + ".json");
            TryDelete(output + ".qa.json");
            TryDelete(output + ".raster-structural.qa.json");
            throw;
        }
        finally
        {
            try { if (File.Exists(tempPly)) File.Delete(tempPly); } catch { }
        }
    }

    private static void ValidateControlPoints(IReadOnlyList<Hce600GroundControlPoint> points, bool requireGround)
    {
        foreach (var p in points)
        {
            if (string.IsNullOrWhiteSpace(p.Id) || !double.IsFinite(p.Easting) ||
                !double.IsFinite(p.Northing) || !double.IsFinite(p.GroundElevation) ||
                (p.QualityMetricsAvailable && (!double.IsFinite(p.HrmsMeters) || !double.IsFinite(p.VrmsMeters) ||
                    p.HrmsMeters < 0 || p.VrmsMeters < 0)) || p.PoleHeightCorrectionApplied ||
                !p.HeightIsGroundElevation)
                throw new InvalidDataException($"Пикет {p.Id}: некорректные E/N/H/точность или обнаружена повторная поправка на высоту вехи.");
            if (requireGround && p.QualityMetricsAvailable &&
                (!(p.HrmsMeters < 0.08) || !(p.VrmsMeters < 0.10)))
                throw new InvalidDataException($"Ground-пикет {p.Id} не проходит строгие HRMS < 8 см и VRMS < 10 см.");
        }
    }

    private static void ValidatePolygons(IReadOnlyList<ExclusionPolygon> polygons)
    {
        foreach (var polygon in polygons)
        {
            if (polygon.Vertices == null || polygon.Vertices.Count < 3 ||
                polygon.Vertices.Any(v => !double.IsFinite(v.Easting) || !double.IsFinite(v.Northing)))
                throw new InvalidDataException($"Полигон исключения «{polygon.Name}» должен содержать минимум три конечные пары E,N.");
            double area = 0;
            for (int i = 0; i < polygon.Vertices.Count; i++)
            {
                var a = polygon.Vertices[i]; var b = polygon.Vertices[(i + 1) % polygon.Vertices.Count];
                area += a.Easting * b.Northing - b.Easting * a.Northing;
            }
            if (Math.Abs(area) < 1e-8) throw new InvalidDataException($"Полигон «{polygon.Name}» имеет нулевую площадь.");
        }
    }

    private static bool InsidePolygon(double x, double y, IReadOnlyList<PolygonVertex> vertices)
    {
        bool inside = false;
        for (int i = 0, j = vertices.Count - 1; i < vertices.Count; j = i++)
        {
            var a = vertices[i]; var b = vertices[j];
            bool intersects = ((a.Northing > y) != (b.Northing > y)) &&
                (x < (b.Easting - a.Easting) * (y - a.Northing) /
                 (b.Northing - a.Northing) + a.Easting);
            if (intersects) inside = !inside;
        }
        return inside;
    }

    private static bool TrySampleBilinear(Raster raster, double e, double n, out double value)
    {
        value = double.NaN;
        double columnPosition = (e - raster.Xll) / raster.Cell - 0.5;
        double rowPosition = raster.Rows - 0.5 - (n - raster.Yll) / raster.Cell;
        int c0 = (int)Math.Floor(columnPosition), r0 = (int)Math.Floor(rowPosition);
        double tx = columnPosition - c0, ty = rowPosition - r0;
        double sum = 0, weightSum = 0;
        for (int dr = 0; dr <= 1; dr++)
        for (int dc = 0; dc <= 1; dc++)
        {
            double weight = (dc == 0 ? 1 - tx : tx) * (dr == 0 ? 1 - ty : ty);
            if (weight <= 1e-12) continue;
            int row = r0 + dr, column = c0 + dc;
            if (row < 0 || row >= raster.Rows || column < 0 || column >= raster.Columns) return false;
            double z = raster.Values[row * raster.Columns + column];
            if (!double.IsFinite(z) || z == raster.NoData) return false;
            sum += z * weight; weightSum += weight;
        }
        if (weightSum < 0.999999) return false;
        value = sum / weightSum;
        return double.IsFinite(value);
    }

    private static Raster ReadAsciiRaster(string path)
    {
        using var reader = new StreamReader(path, Encoding.ASCII);
        var header = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 6; i++)
        {
            string? line = reader.ReadLine();
            if (line == null) throw new InvalidDataException("ASCII raster header truncated.");
            string[] p = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length < 2 || !double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                throw new InvalidDataException("Invalid ASCII raster header.");
            header[p[0]] = v;
        }
        int columns = checked((int)header["ncols"]), rows = checked((int)header["nrows"]);
        double cell = header["cellsize"], noData = header["NODATA_value"];
        double x = header.TryGetValue("xllcorner", out double xx) ? xx : header["xllcenter"] - cell / 2;
        double y = header.TryGetValue("yllcorner", out double yy) ? yy : header["yllcenter"] - cell / 2;
        var values = new double[checked(columns * rows)];
        int index = 0;
        while (index < values.Length)
        {
            string? line = reader.ReadLine();
            if (line == null) throw new InvalidDataException("ASCII raster cell data truncated.");
            foreach (string token in line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                if (index >= values.Length || !double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out values[index]))
                    throw new InvalidDataException("Invalid ASCII raster cell value.");
                index++;
            }
        }
        return new Raster(columns, rows, x, y, cell, noData, values);
    }

    private static void WriteAsciiRaster(string path, Raster raster)
    {
        using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
        writer.WriteLine($"ncols {raster.Columns}");
        writer.WriteLine($"nrows {raster.Rows}");
        writer.WriteLine($"xllcorner {raster.Xll.ToString("R", CultureInfo.InvariantCulture)}");
        writer.WriteLine($"yllcorner {raster.Yll.ToString("R", CultureInfo.InvariantCulture)}");
        writer.WriteLine($"cellsize {raster.Cell.ToString("R", CultureInfo.InvariantCulture)}");
        writer.WriteLine($"NODATA_value {raster.NoData.ToString("R", CultureInfo.InvariantCulture)}");
        for (int row = 0; row < raster.Rows; row++)
        {
            for (int column = 0; column < raster.Columns; column++)
            {
                if (column > 0) writer.Write(' ');
                double v = raster.Values[row * raster.Columns + column];
                writer.Write((v == raster.NoData ? raster.NoData : v).ToString("R", CultureInfo.InvariantCulture));
            }
            writer.WriteLine();
        }
    }

    private static void WriteTemporaryPly(string path, IReadOnlyList<Point> points,
        IReadOnlyList<Hce600GroundControlPoint> groundPoints)
    {
        using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
        writer.WriteLine("ply");
        writer.WriteLine("format ascii 1.0");
        writer.WriteLine($"element vertex {points.Count + groundPoints.Count}");
        writer.WriteLine("property double x");
        writer.WriteLine("property double y");
        writer.WriteLine("property double z");
        writer.WriteLine("end_header");
        foreach (var p in points)
            writer.WriteLine($"{p.X.ToString("R", CultureInfo.InvariantCulture)} {p.Y.ToString("R", CultureInfo.InvariantCulture)} {p.Z.ToString("R", CultureInfo.InvariantCulture)}");
        foreach (var p in groundPoints)
            writer.WriteLine($"{p.Easting.ToString("R", CultureInfo.InvariantCulture)} {p.Northing.ToString("R", CultureInfo.InvariantCulture)} {p.GroundElevation.ToString("R", CultureInfo.InvariantCulture)}");
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static string Sha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant();
    }
}
