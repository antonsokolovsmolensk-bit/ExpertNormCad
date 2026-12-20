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
        return new BuildResult(true,
            $"DSM готов: {columns}×{rows}, шаг {cell:G4} м, заполнено ячеек {occupied:N0}/{(long)columns * rows:N0}. DTM не подменяется DSM.",
            fullOutput, metadataPath, count, occupied, columns, rows, cell, raster.NoDataValue, minZ, maxZ);
    }

    /// <summary>Mosaics only DSM rasters already expressed in the same local E/N/H frame.</summary>
    public static BuildResult MergeDsmRasters(
        IReadOnlyList<string> rasterPaths, string outputPath, Action<string>? progress = null)
    {
        if (rasterPaths == null || rasterPaths.Count == 0)
            throw new ArgumentException("Нет DSM-растра для объединения.", nameof(rasterPaths));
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
            progress?.Invoke($"DSM: объединение блока {index + 1}/{rasterPaths.Count}...");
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
                else if (z > current) merged.Values[targetR, targetC] = z;
            }
        }
        string fullOutput = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);
        merged.WriteEsriAscii(fullOutput);
        string metadataPath = fullOutput + ".json";
        File.WriteAllText(metadataPath, JsonSerializer.Serialize(new
        {
            algorithm = AlgorithmVersion + "+mosaic",
            product = "DSM",
            sourceRasters = rasterPaths.Select(Path.GetFullPath).ToArray(),
            columns, rows, cellSizeMetres = cell, xllCorner = x0, yllCorner = y0,
            occupiedCells = occupied,
            mergeRule = "maximum observed Z per target cell",
            classification = "DSM only; no ground classification or DTM inferred."
        }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        return new BuildResult(true, $"Общий DSM собран из {rasterPaths.Count} блоков; заполнено ячеек {occupied:N0}.",
            fullOutput, metadataPath, 0, occupied, columns, rows, cell, merged.NoDataValue, double.NaN, double.NaN);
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
