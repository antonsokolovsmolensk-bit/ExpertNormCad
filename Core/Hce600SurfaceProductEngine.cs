using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using ExpertNormCAD.Engines;

namespace ExpertNormCAD.Core;

/// <summary>
/// Creates an immediately usable first surface from an OpenMVS dense PLY.
/// DSM is the observed upper envelope. No point is silently labelled as ground,
/// so this stage never fabricates a DTM beneath buildings or vegetation.
/// </summary>
public static class Hce600SurfaceProductEngine
{
    public const string AlgorithmVersion = "hce600-dsm-streaming-ply-v1";
    private const long MaximumCells = 2_000_000;

    public sealed record BuildResult(
        bool Success, string Message, string RasterPath, string MetadataPath,
        long InputVertices, int OccupiedCells, int Columns, int Rows,
        double CellSize, double NoDataValue, double MinZ, double MaxZ);

    public static BuildResult BuildDsmFromPly(
        string plyPath, string outputPath, double requestedCellSize = 0.5,
        Action<string>? progress = null)
    {
        if (!File.Exists(plyPath)) throw new FileNotFoundException("Dense PLY не найден.", plyPath);
        if (!double.IsFinite(requestedCellSize) || requestedCellSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(requestedCellSize));

        progress?.Invoke("DSM: чтение заголовка и диапазона плотного облака...");
        long count = 0;
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        double minZ = double.PositiveInfinity, maxZ = double.NegativeInfinity;
        VisitVertices(plyPath, (x, y, z) =>
        {
            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z)) return;
            count++;
            minX = Math.Min(minX, x); minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y);
            minZ = Math.Min(minZ, z); maxZ = Math.Max(maxZ, z);
        });
        if (count < 3 || !(maxX > minX) || !(maxY > minY))
            throw new InvalidDataException("Dense PLY не содержит достаточного числа конечных XYZ-точек для поверхности.");

        double cell = requestedCellSize;
        double x0, y0, colValue, rowValue;
        while (true)
        {
            x0 = Math.Floor(minX / cell) * cell;
            y0 = Math.Floor(minY / cell) * cell;
            // Include points that fall exactly on the upper grid boundary.
            colValue = Math.Max(1, Math.Floor((maxX - x0) / cell) + 1);
            rowValue = Math.Max(1, Math.Floor((maxY - y0) / cell) + 1);
            double cells = colValue * rowValue;
            if (double.IsFinite(cells) && cells <= MaximumCells) break;
            double next = cell * Math.Sqrt(cells / MaximumCells) * 1.01;
            if (!double.IsFinite(next) || next <= cell)
                throw new InvalidDataException("Не удалось подобрать безопасный размер ячейки DSM.");
            cell = next;
        }

        int columns = checked((int)colValue), rows = checked((int)rowValue);
        var raster = new SurfaceRaster(columns, rows, x0, y0, cell);
        int occupied = 0, visited = 0;
        progress?.Invoke($"DSM: построение верхней поверхности, шаг {cell:G4} ед. координат, сетка {columns}×{rows}...");
        VisitVertices(plyPath, (x, y, z) =>
        {
            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z)) return;
            int c = (int)Math.Floor((x - x0) / cell);
            int fromBottom = (int)Math.Floor((y - y0) / cell);
            int r = rows - 1 - fromBottom;
            if (c < 0 || c >= columns || r < 0 || r >= rows) return;
            double current = raster.Values[r, c];
            if (current == raster.NoDataValue) { raster.Values[r, c] = z; occupied++; }
            else if (z > current) raster.Values[r, c] = z;
            visited++;
        });

        string fullOutput = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);
        raster.WriteEsriAscii(fullOutput);
        string metadataPath = fullOutput + ".json";
        var metadata = new
        {
            rasterQaReport = fullOutput + ".qa.json",
            algorithm = AlgorithmVersion,
            product = "DSM",
            source = Path.GetFullPath(plyPath),
            sourceVertices = count,
            visitedVertices = visited,
            occupiedCells = occupied,
            columns, rows, cellSizeCoordinateUnits = cell,
            xllCorner = x0, yllCorner = y0,
            minZ, maxZ,
            noDataValue = raster.NoDataValue,
            horizontalReference = "E/N values copied from posFile_NE.txt only when source PLY passed HCE600 local georeference QA; CRS identifier is not asserted here.",
            verticalReference = "Local H from posFile_NE.txt when georeferenced; vertical datum is not asserted.",
            classification = "DSM upper envelope. Points are not classified as Ground/AboveGround/Unknown in this stage.",
            dtmStatus = "NOT_CREATED: ground classification is required; unknown points are never assumed to be ground."
        };
        File.WriteAllText(metadataPath, JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        Hce600SurfaceRasterQaEngine.RasterQaResult rasterQa = Hce600SurfaceRasterQaEngine.Audit(fullOutput, "DSM");
        return new BuildResult(true,
            $"DSM готов: {columns}×{rows}, шаг {cell:G4} ед. координат, заполнено ячеек {occupied:N0}/{(long)columns * rows:N0}. Структурный QA: {rasterQa.StructuralStatus}; вертикальная точность не подтверждена.",
            fullOutput, metadataPath, count, occupied, columns, rows, cell, raster.NoDataValue, minZ, maxZ);
    }

    /// <summary>
    /// Builds a conservative progressive-morphological ground candidate raster.
    /// This is provisional DTM input, never a certified bare-earth surface.
    /// </summary>
    public static BuildResult BuildDtmGroundCandidateFromPly(
        string plyPath, string outputPath, double requestedCellSize = 0.5,
        Action<string>? progress = null)
    {
        if (!File.Exists(plyPath)) throw new FileNotFoundException("Dense PLY не найден.", plyPath);
        if (!double.IsFinite(requestedCellSize) || requestedCellSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(requestedCellSize));

        long count = 0;
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        VisitVertices(plyPath, (x, y, z) =>
        {
            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z)) return;
            count++;
            minX = Math.Min(minX, x); minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y);
        });
        if (count < 3 || !(maxX > minX) || !(maxY > minY))
            throw new InvalidDataException("Dense PLY не содержит двумерного набора конечных XYZ-точек для DTM candidate.");

        double cell = requestedCellSize;
        double x0, y0, colValue, rowValue;
        while (true)
        {
            x0 = Math.Floor(minX / cell) * cell;
            y0 = Math.Floor(minY / cell) * cell;
            colValue = Math.Max(1, Math.Floor((maxX - x0) / cell) + 1);
            rowValue = Math.Max(1, Math.Floor((maxY - y0) / cell) + 1);
            double cells = colValue * rowValue;
            if (double.IsFinite(cells) && cells <= MaximumCells) break;
            cell *= Math.Sqrt(cells / MaximumCells) * 1.01;
        }

        int columns = checked((int)colValue), rows = checked((int)rowValue);
        int length = checked(columns * rows);
        var minimumZ = new double[length];
        Array.Fill(minimumZ, double.NaN);
        progress?.Invoke($"DTM candidate: подготовка наземных кандидатов, сетка {columns}×{rows}...");
        VisitVertices(plyPath, (x, y, z) =>
        {
            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z)) return;
            int c = (int)Math.Floor((x - x0) / cell);
            int fromBottom = (int)Math.Floor((y - y0) / cell);
            int r = rows - 1 - fromBottom;
            if (c < 0 || c >= columns || r < 0 || r >= rows) return;
            int index = r * columns + c;
            if (!double.IsFinite(minimumZ[index]) || z < minimumZ[index]) minimumZ[index] = z;
        });

        bool[] groundCandidate = new bool[length];
        for (int i = 0; i < length; i++) groundCandidate[i] = double.IsFinite(minimumZ[i]);
        int[] radii = { 1, 3, 7, 15, 31 };
        double slope = Math.Tan(12.0 * Math.PI / 180.0);
        double[] finalOpened = Array.Empty<double>();
        foreach (int radius in radii)
        {
            progress?.Invoke($"DTM candidate: progressive morphological filter, окно {radius * 2 + 1} ячеек...");
            double[] opened = MorphologicalOpening(minimumZ, columns, rows, radius);
            finalOpened = opened;
            double threshold = 0.15 + slope * radius * cell;
            for (int i = 0; i < length; i++)
            {
                if (!groundCandidate[i]) continue;
                if (!double.IsFinite(opened[i]) || minimumZ[i] - opened[i] > threshold)
                    groundCandidate[i] = false;
            }
        }

        var raster = new SurfaceRaster(columns, rows, x0, y0, cell);
        int occupied = 0;
        double minGround = double.PositiveInfinity, maxGround = double.NegativeInfinity;
        for (int i = 0; i < length; i++)
        {
            if (!groundCandidate[i]) continue;
            int row = i / columns, column = i % columns;
            double z = minimumZ[i];
            raster.Values[row, column] = z;
            occupied++;
            minGround = Math.Min(minGround, z);
            maxGround = Math.Max(maxGround, z);
        }
        if (occupied == 0)
            throw new InvalidDataException("PMF не выделил наземных кандидатов; DTM candidate не создан.");

        string fullOutput = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);
        raster.WriteEsriAscii(fullOutput);

        // A distance-limited PMF opening gives a continuous provisional ground baseline near observed ground cells.
        // Cells farther than the largest filter radius remain NoData instead of inventing terrain under large occlusions.
        double[] groundDistance = ComputeGroundCandidateDistance(groundCandidate, columns, rows);
        var estimateRaster = new SurfaceRaster(columns, rows, x0, y0, cell);
        int estimatedCells = 0;
        int maximumFillDistance = radii[^1];
        for (int i = 0; i < length; i++)
        {
            if (!double.IsFinite(finalOpened[i]) || groundDistance[i] > maximumFillDistance + 0.5) continue;
            int row = i / columns, column = i % columns;
            estimateRaster.Values[row, column] = groundCandidate[i] ? minimumZ[i] : finalOpened[i];
            estimatedCells++;
        }

        string candidateFileName = Path.GetFileName(fullOutput);
        string estimateFileName = candidateFileName.Contains("DTM_GROUND_CANDIDATE", StringComparison.OrdinalIgnoreCase)
            ? candidateFileName.Replace("DTM_GROUND_CANDIDATE", "DTM_GROUND_SURFACE_ESTIMATE", StringComparison.OrdinalIgnoreCase)
            : Path.GetFileNameWithoutExtension(fullOutput) + "_SURFACE_ESTIMATE" + Path.GetExtension(fullOutput);
        string estimateOutput = Path.Combine(Path.GetDirectoryName(fullOutput)!, estimateFileName);
        estimateRaster.WriteEsriAscii(estimateOutput);
        string estimateMetadataPath = estimateOutput + ".json";
        Hce600SurfaceRasterQaEngine.RasterQaResult estimateQa = Hce600SurfaceRasterQaEngine.Audit(estimateOutput, "DTM_GROUND_SURFACE_ESTIMATE");
        File.WriteAllText(estimateMetadataPath, JsonSerializer.Serialize(new
        {
            rasterQaReport = estimateQa.ReportPath,
            algorithm = "hce600-pmf-opening-distance-limited-surface-estimate-v1",
            product = "DTM_GROUND_SURFACE_ESTIMATE",
            source = Path.GetFullPath(plyPath),
            groundCandidateSource = fullOutput,
            columns, rows, cellSizeCoordinateUnits = cell,
            xllCorner = x0, yllCorner = y0,
            estimatedCells,
            maximumFillDistanceCells = maximumFillDistance,
            classification = "Provisional PMF opening surface; uses observed ground candidates and fills only within the configured distance.",
            qaWarning = "Not a certified bare-earth DTM. Large roofs/vegetation may affect the opening surface; cells beyond the ground-candidate distance remain NoData; hidden terrain is not measured."
        }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

        string metadataPath = fullOutput + ".json";
        Hce600SurfaceRasterQaEngine.RasterQaResult candidateQa = Hce600SurfaceRasterQaEngine.Audit(fullOutput, "DTM_GROUND_CANDIDATE");
        File.WriteAllText(metadataPath, JsonSerializer.Serialize(new
        {
            rasterQaReport = candidateQa.ReportPath,
            algorithm = "hce600-progressive-morphological-ground-candidate-v2",
            product = "DTM_GROUND_CANDIDATE",
            source = Path.GetFullPath(plyPath),
            sourceVertices = count,
            occupiedGroundCandidateCells = occupied,
            columns, rows, cellSizeCoordinateUnits = cell,
            xllCorner = x0, yllCorner = y0,
            minCandidateZ = minGround, maxCandidateZ = maxGround,
            windowRadiiCells = radii,
            estimatedSurfacePath = estimateOutput,
            estimatedSurfaceCells = estimatedCells,
            maximumFillDistanceCells = maximumFillDistance,
            slopeThresholdDegrees = 12.0,
            baseHeightThresholdCoordinateUnits = 0.15,
            classification = "GroundCandidate only; rejected and occluded cells remain NoData.",
            qaWarning = "Provisional PMF candidate, not a certified bare-earth DTM. Large flat roofs may be misclassified; ground hidden by buildings/vegetation cannot be recovered from absent observations."
        }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        return new BuildResult(true,
            $"DTM ground candidate готов: ячеек {occupied:N0}; поверхность-оценка: {estimatedCells:N0} ячеек; оба продукта предварительные, требуется QA.",
            fullOutput, metadataPath, count, occupied, columns, rows, cell, raster.NoDataValue, minGround, maxGround);
    }

    public static BuildResult MergeDsmRasters(
        IReadOnlyList<string> rasterPaths, string outputPath, Action<string>? progress = null) =>
        MergeSurfaceRasters(rasterPaths, outputPath, useMaximum: true, "DSM", progress);

    public static BuildResult MergeDtmCandidateRasters(
        IReadOnlyList<string> rasterPaths, string outputPath, Action<string>? progress = null) =>
        MergeSurfaceRasters(rasterPaths, outputPath, useMaximum: false, "DTM_GROUND_CANDIDATE", progress);

    public static BuildResult MergeDtmEstimateRasters(
        IReadOnlyList<string> rasterPaths, string outputPath, Action<string>? progress = null) =>
        MergeSurfaceRasters(rasterPaths, outputPath, useMaximum: false, "DTM_GROUND_SURFACE_ESTIMATE", progress);

    private static BuildResult MergeSurfaceRasters(
        IReadOnlyList<string> rasterPaths, string outputPath, bool useMaximum, string product,
        Action<string>? progress)
    {
        if (rasterPaths == null || rasterPaths.Count == 0)
            throw new ArgumentException("Нет растров для объединения.", nameof(rasterPaths));
        var headers = rasterPaths.Select(ReadAsciiHeader).ToArray();
        double cell = headers.Max(h => h.CellSize);
        double minX = headers.Min(h => h.Xll), minY = headers.Min(h => h.Yll);
        double maxX = headers.Max(h => h.Xll + h.Columns * h.CellSize);
        double maxY = headers.Max(h => h.Yll + h.Rows * h.CellSize);
        double x0, y0, colValue, rowValue;
        while (true)
        {
            x0 = Math.Floor(minX / cell) * cell; y0 = Math.Floor(minY / cell) * cell;
            colValue = Math.Ceiling((maxX - x0) / cell); rowValue = Math.Ceiling((maxY - y0) / cell);
            double cells = colValue * rowValue;
            if (double.IsFinite(cells) && cells <= MaximumCells) break;
            cell *= Math.Sqrt(cells / MaximumCells) * 1.01;
        }
        int columns = checked((int)colValue), rows = checked((int)rowValue);
        var merged = new SurfaceRaster(columns, rows, x0, y0, cell);
        int occupied = 0;
        for (int index = 0; index < rasterPaths.Count; index++)
        {
            progress?.Invoke($"{product}: объединение растра {index + 1}/{rasterPaths.Count}...");
            SurfaceRaster source = SurfaceRaster.ReadEsriAscii(rasterPaths[index]);
            for (int r = 0; r < source.Rows; r++)
            for (int c = 0; c < source.Columns; c++)
            {
                double z = source.Values[r, c];
                if (!double.IsFinite(z) || z == source.NoDataValue) continue;
                double x = source.XllCorner + (c + 0.5) * source.CellSize;
                double y = source.YllCorner + (source.Rows - r - 0.5) * source.CellSize;
                int targetC = (int)Math.Floor((x - x0) / cell);
                int targetR = rows - 1 - (int)Math.Floor((y - y0) / cell);
                if (targetC < 0 || targetC >= columns || targetR < 0 || targetR >= rows) continue;
                double current = merged.Values[targetR, targetC];
                if (current == merged.NoDataValue) { merged.Values[targetR, targetC] = z; occupied++; }
                else if (useMaximum ? z > current : z < current) merged.Values[targetR, targetC] = z;
            }
        }
        string fullOutput = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);
        merged.WriteEsriAscii(fullOutput);
        string metadataPath = fullOutput + ".json";
        Hce600SurfaceRasterQaEngine.RasterQaResult mosaicQa = Hce600SurfaceRasterQaEngine.Audit(fullOutput, product);
        File.WriteAllText(metadataPath, JsonSerializer.Serialize(new
        {
            rasterQaReport = mosaicQa.ReportPath,
            algorithm = AlgorithmVersion + "+mosaic",
            product,
            sourceRasters = rasterPaths.Select(Path.GetFullPath).ToArray(),
            columns, rows, cellSizeCoordinateUnits = cell, xllCorner = x0, yllCorner = y0,
            occupiedCells = occupied,
            mergeRule = useMaximum ? "maximum observed Z per target cell" :
                product.Contains("ESTIMATE", StringComparison.OrdinalIgnoreCase)
                    ? "minimum distance-limited ground surface estimate per target cell"
                    : "minimum classified GroundCandidate Z per target cell",
            classification = useMaximum ? "DSM upper observed surface" : "provisional PMF GroundCandidate; not certified bare-earth DTM"
        }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        return new BuildResult(true, $"Общий {product} собран из {rasterPaths.Count} блоков; заполнено ячеек {occupied:N0}.",
            fullOutput, metadataPath, 0, occupied, columns, rows, cell, merged.NoDataValue, double.NaN, double.NaN);
    }

    private static double[] ComputeGroundCandidateDistance(bool[] groundCandidate, int columns, int rows)
    {
        int length = checked(columns * rows);
        var distance = new double[length];
        Array.Fill(distance, double.PositiveInfinity);
        for (int i = 0; i < length; i++) if (groundCandidate[i]) distance[i] = 0;
        double diagonal = Math.Sqrt(2.0);

        for (int row = 0; row < rows; row++)
        for (int column = 0; column < columns; column++)
        {
            int i = row * columns + column;
            double d = distance[i];
            if (column > 0) d = Math.Min(d, distance[i - 1] + 1);
            if (row > 0) d = Math.Min(d, distance[i - columns] + 1);
            if (row > 0 && column > 0) d = Math.Min(d, distance[i - columns - 1] + diagonal);
            if (row > 0 && column + 1 < columns) d = Math.Min(d, distance[i - columns + 1] + diagonal);
            distance[i] = d;
        }

        for (int row = rows - 1; row >= 0; row--)
        for (int column = columns - 1; column >= 0; column--)
        {
            int i = row * columns + column;
            double d = distance[i];
            if (column + 1 < columns) d = Math.Min(d, distance[i + 1] + 1);
            if (row + 1 < rows) d = Math.Min(d, distance[i + columns] + 1);
            if (row + 1 < rows && column + 1 < columns) d = Math.Min(d, distance[i + columns + 1] + diagonal);
            if (row + 1 < rows && column > 0) d = Math.Min(d, distance[i + columns - 1] + diagonal);
            distance[i] = d;
        }
        return distance;
    }

    private static double[] MorphologicalOpening(double[] input, int columns, int rows, int radius)
    {
        int length = input.Length;
        var erodedHorizontal = new double[length];
        var eroded = new double[length];
        var dilatedHorizontal = new double[length];
        var opened = new double[length];
        for (int row = 0; row < rows; row++)
            SlidingExtremum(input, row * columns, 1, columns, radius,
                erodedHorizontal, row * columns, 1, minimum: true);
        for (int column = 0; column < columns; column++)
            SlidingExtremum(erodedHorizontal, column, columns, rows, radius,
                eroded, column, columns, minimum: true);
        for (int row = 0; row < rows; row++)
            SlidingExtremum(eroded, row * columns, 1, columns, radius,
                dilatedHorizontal, row * columns, 1, minimum: false);
        for (int column = 0; column < columns; column++)
            SlidingExtremum(dilatedHorizontal, column, columns, rows, radius,
                opened, column, columns, minimum: false);
        return opened;
    }

    private static void SlidingExtremum(double[] input, int inputStart, int inputStride,
        int length, int radius, double[] output, int outputStart, int outputStride, bool minimum)
    {
        int[] deque = new int[length];
        int head = 0, tail = 0, next = 0;
        for (int center = 0; center < length; center++)
        {
            int right = Math.Min(length - 1, center + radius);
            while (next <= right)
            {
                double value = input[inputStart + next * inputStride];
                if (double.IsFinite(value))
                {
                    while (tail > head)
                    {
                        double last = input[inputStart + deque[tail - 1] * inputStride];
                        if (minimum ? last >= value : last <= value) tail--;
                        else break;
                    }
                    deque[tail++] = next;
                }
                next++;
            }
            int left = Math.Max(0, center - radius);
            while (tail > head && deque[head] < left) head++;
            output[outputStart + center * outputStride] = tail > head
                ? input[inputStart + deque[head] * inputStride] : double.NaN;
        }
    }

    private sealed record PlyHeader(string Format, int VertexCount, int RecordSize,
        int XOffset, string XType, int YOffset, string YType, int ZOffset, string ZType,
        int XIndex, int YIndex, int ZIndex);

    private static void VisitVertices(string path, Action<double, double, double> visitor)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.SequentialScan);
        PlyHeader header = ReadHeader(stream);
        if (header.Format == "ascii")
        {
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024 * 1024, true);
            for (int i = 0; i < header.VertexCount; i++)
            {
                string? line = reader.ReadLine();
                if (line == null) throw new InvalidDataException("PLY ASCII vertex section is truncated.");
                string[] p = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (p.Length <= Math.Max(header.XIndex, Math.Max(header.YIndex, header.ZIndex)))
                    throw new InvalidDataException("PLY ASCII vertex row has too few properties.");
                visitor(Parse(p[header.XIndex]), Parse(p[header.YIndex]), Parse(p[header.ZIndex]));
            }
            return;
        }

        byte[] record = new byte[header.RecordSize];
        for (int i = 0; i < header.VertexCount; i++)
        {
            ReadExactly(stream, record);
            visitor(ReadFloat(record, header.XOffset, header.XType),
                ReadFloat(record, header.YOffset, header.YType),
                ReadFloat(record, header.ZOffset, header.ZType));
        }
    }

    private static PlyHeader ReadHeader(Stream stream)
    {
        using var buffer = new MemoryStream();
        while (true)
        {
            int b = stream.ReadByte();
            if (b < 0) throw new InvalidDataException("PLY header is truncated.");
            buffer.WriteByte((byte)b);
            if (buffer.Length > 1024 * 1024) throw new InvalidDataException("PLY header exceeds 1 MiB.");
            if (b == 10)
            {
                string all = Encoding.ASCII.GetString(buffer.ToArray());
                string last = all.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
                if (last.TrimEnd('\r') == "end_header") break;
            }
        }
        string header = Encoding.ASCII.GetString(buffer.ToArray());
        string format = "";
        int vertexCount = -1, propertyIndex = 0, x = -1, y = -1, z = -1, recordSize = 0;
        int xIndex = -1, yIndex = -1, zIndex = -1;
        string xt = "", yt = "", zt = "";
        bool inVertex = false, vertexSeen = false;
        foreach (string raw in header.Split('\n'))
        {
            string[] p = raw.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 0) continue;
            if (p[0] == "format" && p.Length >= 2) format = p[1];
            else if (p[0] == "element" && p.Length >= 3)
            {
                if (!vertexSeen && p[1] != "vertex" && int.TryParse(p[2], out int priorCount) && priorCount > 0)
                    throw new InvalidDataException("PLY содержит элемент данных перед vertex; этот вариант не поддержан.");
                inVertex = p[1] == "vertex";
                if (inVertex)
                {
                    vertexSeen = true;
                    if (!int.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out vertexCount))
                        throw new InvalidDataException("Invalid PLY vertex count.");
                }
            }
            else if (inVertex && p[0] == "property")
            {
                if (p.Length != 3 || p[1] == "list")
                    throw new InvalidDataException("List properties in PLY vertex records are unsupported.");
                int size = TypeSize(p[1]);
                if (p[2] == "x") { x = recordSize; xIndex = propertyIndex; xt = p[1]; }
                if (p[2] == "y") { y = recordSize; yIndex = propertyIndex; yt = p[1]; }
                if (p[2] == "z") { z = recordSize; zIndex = propertyIndex; zt = p[1]; }
                recordSize += size;
                propertyIndex++;
            }
        }
        if (vertexCount < 1 || x < 0 || y < 0 || z < 0)
            throw new InvalidDataException("PLY vertex x/y/z properties are missing.");
        if (format is not ("ascii" or "binary_little_endian"))
            throw new InvalidDataException("Supported PLY formats: ascii and binary_little_endian.");
        if (!IsFloat(xt) || !IsFloat(yt) || !IsFloat(zt))
            throw new InvalidDataException("PLY x/y/z properties must be float or double.");
        return new PlyHeader(format, vertexCount, recordSize, x, xt, y, yt, z, zt, xIndex, yIndex, zIndex);
    }

    private static AsciiHeader ReadAsciiHeader(string path)
    {
        using var reader = new StreamReader(path, Encoding.ASCII);
        var values = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 6; i++)
        {
            string? line = reader.ReadLine();
            if (line == null) throw new InvalidDataException("DSM ASCII header is truncated.");
            string[] p = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length < 2 || !double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                throw new InvalidDataException("Invalid DSM ASCII header.");
            values[p[0]] = v;
        }
        int columns = checked((int)values["ncols"]), rows = checked((int)values["nrows"]);
        double cell = values["cellsize"];
        double x = values.TryGetValue("xllcorner", out double xx) ? xx : values["xllcenter"] - cell / 2;
        double y = values.TryGetValue("yllcorner", out double yy) ? yy : values["yllcenter"] - cell / 2;
        return new AsciiHeader(columns, rows, x, y, cell);
    }

    private sealed record AsciiHeader(int Columns, int Rows, double Xll, double Yll, double CellSize);

    private static int TypeSize(string t) => t switch
    {
        "char" or "int8" or "uchar" or "uint8" => 1,
        "short" or "int16" or "ushort" or "uint16" => 2,
        "int" or "int32" or "uint" or "uint32" or "float" or "float32" => 4,
        "long" or "int64" or "ulong" or "uint64" or "double" or "float64" => 8,
        _ => throw new InvalidDataException("Unsupported PLY property type: " + t)
    };
    private static bool IsFloat(string t) => t is "float" or "float32" or "double" or "float64";
    private static double ReadFloat(byte[] b, int o, string t) => t is "float" or "float32"
        ? BinaryPrimitives.ReadSingleLittleEndian(b.AsSpan(o, 4))
        : BinaryPrimitives.ReadDoubleLittleEndian(b.AsSpan(o, 8));
    private static double Parse(string value) => double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
    private static void ReadExactly(Stream stream, byte[] buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = stream.Read(buffer, offset, buffer.Length - offset);
            if (read == 0) throw new EndOfStreamException("PLY vertex data is truncated.");
            offset += read;
        }
    }
}
