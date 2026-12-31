using System.IO;
using System.Globalization;
using System.Text;

namespace ExpertNormCAD.Core;

/// <summary>
/// Read-only PLY point-cloud loader. It never writes to the source file.
/// The renderer receives a deterministic display sample while bounds are
/// calculated from every vertex in the source.
/// </summary>
public static class PlyPointCloudReader
{
    public const int DefaultMaximumDisplayPoints = 2_000_000;

    public readonly record struct Vertex(double X, double Y, double Z, byte R, byte G, byte B, bool HasColor);

    public sealed class PointCloud
    {
        public string FilePath { get; init; } = string.Empty;
        public long VertexCount { get; init; }
        public IReadOnlyList<Vertex> DisplayVertices { get; init; } = Array.Empty<Vertex>();
        public double MinX { get; init; }
        public double MinY { get; init; }
        public double MinZ { get; init; }
        public double MaxX { get; init; }
        public double MaxY { get; init; }
        public double MaxZ { get; init; }
        public bool HasColor { get; init; }
        public string Format { get; init; } = string.Empty;
        public long DisplayStride { get; init; }
    }

    private sealed record Property(string Name, string Type, bool IsList = false, string CountType = "", string ItemType = "");
    private sealed record Header(string Format, long VertexCount, IReadOnlyList<Property> Properties);

    public static PointCloud Load(string filePath, int maximumDisplayPoints = DefaultMaximumDisplayPoints,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath)) throw new ArgumentException("PLY path is required.", nameof(filePath));
        if (maximumDisplayPoints < 1) throw new ArgumentOutOfRangeException(nameof(maximumDisplayPoints));
        string fullPath = Path.GetFullPath(filePath);
        var info = new FileInfo(fullPath);
        if (!info.Exists) throw new FileNotFoundException("PLY file was not found.", fullPath);
        if (info.Length < 16) throw new InvalidDataException("PLY file is empty or too short.");

        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.SequentialScan);
        using var reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);
        Header header = ReadHeader(reader);
        if (header.VertexCount <= 0) throw new InvalidDataException("PLY contains no vertices.");
        if (header.VertexCount > int.MaxValue * 16L)
            throw new InvalidDataException("PLY vertex count is outside the supported range.");

        int xIndex = FindProperty(header.Properties, "x");
        int yIndex = FindProperty(header.Properties, "y");
        int zIndex = FindProperty(header.Properties, "z");
        if (xIndex < 0 || yIndex < 0 || zIndex < 0)
            throw new InvalidDataException("PLY vertex element must contain scalar x, y and z properties.");
        int rIndex = FindProperty(header.Properties, "red", "r");
        int gIndex = FindProperty(header.Properties, "green", "g");
        int bIndex = FindProperty(header.Properties, "blue", "b");
        bool hasColor = rIndex >= 0 && gIndex >= 0 && bIndex >= 0;

        long stride = Math.Max(1L, (long)Math.Ceiling(header.VertexCount / (double)maximumDisplayPoints));
        var vertices = new List<Vertex>((int)Math.Min(maximumDisplayPoints, header.VertexCount));
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;

        if (header.Format == "ascii")
            ReadAscii(reader, header, stride, vertices, xIndex, yIndex, zIndex, rIndex, gIndex, bIndex,
                hasColor, ref minX, ref minY, ref minZ, ref maxX, ref maxY, ref maxZ, cancellationToken);
        else if (header.Format == "binary_little_endian")
            ReadBinaryLittleEndian(reader, header, stride, vertices, xIndex, yIndex, zIndex, rIndex, gIndex, bIndex,
                hasColor, ref minX, ref minY, ref minZ, ref maxX, ref maxY, ref maxZ, cancellationToken);
        else
            throw new NotSupportedException("Supported PLY formats: ASCII and binary little-endian. Found: " + header.Format);

        if (vertices.Count == 0 || !double.IsFinite(minX) || !double.IsFinite(minY) || !double.IsFinite(minZ))
            throw new InvalidDataException("PLY contains no finite XYZ vertices.");

        return new PointCloud
        {
            FilePath = fullPath, VertexCount = header.VertexCount, DisplayVertices = vertices,
            MinX = minX, MinY = minY, MinZ = minZ, MaxX = maxX, MaxY = maxY, MaxZ = maxZ,
            HasColor = hasColor, Format = header.Format, DisplayStride = stride
        };
    }


    /// <summary>
    /// Streams every vertex without retaining the point cloud in memory. List properties
    /// are parsed and skipped; XYZ/RGB scalar fields are returned in declaration order.
    /// </summary>
    public static long ReadVertices(string filePath, Action<Vertex> onVertex,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath)) throw new ArgumentException("PLY path is required.", nameof(filePath));
        ArgumentNullException.ThrowIfNull(onVertex);
        string fullPath = Path.GetFullPath(filePath);
        var info = new FileInfo(fullPath);
        if (!info.Exists) throw new FileNotFoundException("PLY file was not found.", fullPath);
        if (info.Length < 16) throw new InvalidDataException("PLY file is empty or too short.");

        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.SequentialScan);
        using var reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);
        Header header = ReadHeader(reader);
        if (header.VertexCount <= 0) throw new InvalidDataException("PLY contains no vertices.");

        int xi = FindProperty(header.Properties, "x");
        int yi = FindProperty(header.Properties, "y");
        int zi = FindProperty(header.Properties, "z");
        int ri = FindProperty(header.Properties, "red", "r");
        int gi = FindProperty(header.Properties, "green", "g");
        int bi = FindProperty(header.Properties, "blue", "b");
        if (xi < 0 || yi < 0 || zi < 0)
            throw new InvalidDataException("PLY vertex element must contain scalar x, y and z properties.");
        bool hasColor = ri >= 0 && gi >= 0 && bi >= 0;

        if (header.Format == "ascii")
        {
            using var text = new StreamReader(stream, Encoding.ASCII, false, 1024 * 1024, leaveOpen: true);
            for (long index = 0; index < header.VertexCount; index++)
            {
                if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                string? line = text.ReadLine();
                if (line == null) throw new InvalidDataException($"PLY ended at vertex {index} of {header.VertexCount}.");
                string[] values = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                int cursor = 0;
                double x = 0, y = 0, z = 0, red = 190, green = 205, blue = 220;
                for (int p = 0; p < header.Properties.Count; p++)
                {
                    Property property = header.Properties[p];
                    if (property.IsList)
                    {
                        long count = ParseListCount(values, ref cursor, index);
                        if (count > 10_000_000 || count > values.Length - cursor)
                            throw new InvalidDataException($"PLY vertex {index} list is invalid or truncated.");
                        cursor += (int)count;
                        continue;
                    }
                    if (cursor >= values.Length)
                        throw new InvalidDataException($"PLY vertex {index} has fewer values than declared properties.");
                    double value = ParseDouble(values[cursor++]);
                    if (p == xi) x = value; else if (p == yi) y = value; else if (p == zi) z = value;
                    else if (p == ri) red = value; else if (p == gi) green = value; else if (p == bi) blue = value;
                }
                if (cursor != values.Length) throw new InvalidDataException($"PLY vertex {index} has unexpected trailing values.");
                if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
                    throw new InvalidDataException($"PLY vertex {index} has non-finite XYZ coordinates.");
                onVertex(new Vertex(x, y, z,
                    hasColor ? ToByte(red, header.Properties[ri].Type) : (byte)190,
                    hasColor ? ToByte(green, header.Properties[gi].Type) : (byte)205,
                    hasColor ? ToByte(blue, header.Properties[bi].Type) : (byte)220, hasColor));
            }
        }
        else if (header.Format == "binary_little_endian")
        {
            for (long index = 0; index < header.VertexCount; index++)
            {
                if ((index & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                double x = 0, y = 0, z = 0, red = 190, green = 205, blue = 220;
                for (int p = 0; p < header.Properties.Count; p++)
                {
                    Property property = header.Properties[p];
                    if (property.IsList)
                    {
                        long count = ValidateListCount(ReadScalar(reader, property.CountType), index);
                        if (count > 10_000_000)
                            throw new InvalidDataException($"PLY vertex {index} list is unreasonably large.");
                        for (long item = 0; item < count; item++) _ = ReadScalar(reader, property.ItemType);
                        continue;
                    }
                    double value = ReadScalar(reader, property.Type);
                    if (p == xi) x = value; else if (p == yi) y = value; else if (p == zi) z = value;
                    else if (p == ri) red = value; else if (p == gi) green = value; else if (p == bi) blue = value;
                }
                if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
                    throw new InvalidDataException($"PLY vertex {index} has non-finite XYZ coordinates.");
                onVertex(new Vertex(x, y, z,
                    hasColor ? ToByte(red, header.Properties[ri].Type) : (byte)190,
                    hasColor ? ToByte(green, header.Properties[gi].Type) : (byte)205,
                    hasColor ? ToByte(blue, header.Properties[bi].Type) : (byte)220, hasColor));
            }
        }
        else
            throw new NotSupportedException("Supported PLY formats: ASCII and binary little-endian. Found: " + header.Format);

        return header.VertexCount;
    }

    private static Header ReadHeader(BinaryReader reader)
    {
        string? first = ReadAsciiLine(reader);
        if (!string.Equals(first?.Trim(), "ply", StringComparison.Ordinal))
            throw new InvalidDataException("File does not start with the PLY signature.");

        string format = string.Empty;
        long vertexCount = -1;
        var properties = new List<Property>();
        bool inVertex = false;
        bool vertexSeen = false;
        int lineCount = 1;
        while (true)
        {
            if (++lineCount > 100_000) throw new InvalidDataException("PLY header is unreasonably large.");
            string? line = ReadAsciiLine(reader);
            if (line == null) throw new InvalidDataException("PLY header ended before end_header.");
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("comment ", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("obj_info ", StringComparison.OrdinalIgnoreCase)) continue;
            string[] parts = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            if (parts[0] == "format" && parts.Length >= 2) format = parts[1];
            else if (parts[0] == "element" && parts.Length >= 3)
            {
                inVertex = string.Equals(parts[1], "vertex", StringComparison.OrdinalIgnoreCase);
                if (!inVertex && !vertexSeen)
                    throw new NotSupportedException("PLY vertex element must be the first data element.");
                if (inVertex)
                {
                    if (vertexSeen) throw new InvalidDataException("PLY contains multiple vertex elements.");
                    if (!long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out vertexCount) || vertexCount < 0)
                        throw new InvalidDataException("PLY vertex count is invalid.");
                    vertexSeen = true;
                }
            }
            else if (parts[0] == "property" && inVertex)
            {
                if (parts.Length == 3 && parts[1] != "list")
                    properties.Add(new Property(parts[2].ToLowerInvariant(), NormalizeType(parts[1])));
                else if (parts.Length == 5 && parts[1] == "list")
                {
                    string countType = NormalizeType(parts[2]);
                    string itemType = NormalizeType(parts[3]);
                    if (!IsIntegerType(countType)) throw new InvalidDataException("PLY list count type must be an integer.");
                    properties.Add(new Property(parts[4].ToLowerInvariant(), itemType, true, countType, itemType));
                }
                else throw new InvalidDataException("Malformed PLY vertex property declaration.");
            }
            else if (parts[0] == "end_header")
                break;
        }
        if (format is not ("ascii" or "binary_little_endian"))
            throw new NotSupportedException("Supported PLY formats: ASCII and binary little-endian.");
        if (!vertexSeen) throw new InvalidDataException("PLY header has no vertex element.");
        if (properties.Count == 0) throw new InvalidDataException("PLY vertex properties are missing.");
        foreach (var p in properties) { _ = ScalarSize(p.IsList ? p.CountType : p.Type); _ = ScalarSize(p.Type); }
        return new Header(format, vertexCount, properties);
    }

    private static string? ReadAsciiLine(BinaryReader reader)
    {
        var bytes = new List<byte>();
        while (reader.BaseStream.Position < reader.BaseStream.Length)
        {
            byte value = reader.ReadByte();
            if (value == 10) break;
            if (value != 13) bytes.Add(value);
            if (bytes.Count > 1_000_000) throw new InvalidDataException("PLY header line is too long.");
        }
        if (bytes.Count == 0 && reader.BaseStream.Position >= reader.BaseStream.Length) return null;
        return Encoding.ASCII.GetString(bytes.ToArray());
    }

    private static void ReadAscii(BinaryReader reader, Header header, long stride, List<Vertex> output,
        int xi, int yi, int zi, int ri, int gi, int bi, bool hasColor,
        ref double minX, ref double minY, ref double minZ, ref double maxX, ref double maxY, ref double maxZ,
        CancellationToken token)
    {
        using var text = new StreamReader(reader.BaseStream, Encoding.ASCII, false, 1024 * 1024, leaveOpen: true);
        for (long index = 0; index < header.VertexCount; index++)
        {
            if ((index & 4095) == 0) token.ThrowIfCancellationRequested();
            string? line = text.ReadLine();
            if (line == null) throw new InvalidDataException($"PLY ended at vertex {index} of {header.VertexCount}.");
            string[] values = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            int cursor = 0;
            double x = 0, y = 0, z = 0, r = 190, g = 205, b = 220;
            for (int p = 0; p < header.Properties.Count; p++)
            {
                Property property = header.Properties[p];
                if (property.IsList)
                {
                    long count = ParseListCount(values, ref cursor, index);
                    if (count > 10_000_000 || count > values.Length - cursor)
                        throw new InvalidDataException($"PLY vertex {index} list is invalid or truncated.");
                    cursor += (int)count;
                    continue;
                }
                if (cursor >= values.Length) throw new InvalidDataException($"PLY vertex {index} has fewer values than declared properties.");
                double value = ParseDouble(values[cursor++]);
                if (p == xi) x = value; else if (p == yi) y = value; else if (p == zi) z = value;
                else if (p == ri) r = value; else if (p == gi) g = value; else if (p == bi) b = value;
            }
            if (cursor != values.Length) throw new InvalidDataException($"PLY vertex {index} has unexpected trailing values.");
            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
                throw new InvalidDataException($"PLY vertex {index} has non-finite XYZ coordinates.");
            UpdateBounds(x, y, z, ref minX, ref minY, ref minZ, ref maxX, ref maxY, ref maxZ);
            if (index % stride == 0)
                output.Add(new Vertex(x, y, z, hasColor ? ToByte(r, header.Properties[ri].Type) : (byte)190,
                    hasColor ? ToByte(g, header.Properties[gi].Type) : (byte)205,
                    hasColor ? ToByte(b, header.Properties[bi].Type) : (byte)220, hasColor));
        }
    }

    private static void ReadBinaryLittleEndian(BinaryReader reader, Header header, long stride, List<Vertex> output,
        int xi, int yi, int zi, int ri, int gi, int bi, bool hasColor,
        ref double minX, ref double minY, ref double minZ, ref double maxX, ref double maxY, ref double maxZ,
        CancellationToken token)
    {
        for (long index = 0; index < header.VertexCount; index++)
        {
            if ((index & 4095) == 0) token.ThrowIfCancellationRequested();
            double x = 0, y = 0, z = 0, r = 190, g = 205, b = 220;
            for (int p = 0; p < header.Properties.Count; p++)
            {
                Property property = header.Properties[p];
                if (property.IsList)
                {
                    long count = ValidateListCount(ReadScalar(reader, property.CountType), index);
                    if (count > 10_000_000) throw new InvalidDataException($"PLY vertex {index} list is unreasonably large.");
                    for (long item = 0; item < count; item++) _ = ReadScalar(reader, property.ItemType);
                    continue;
                }
                double value = ReadScalar(reader, property.Type);
                if (p == xi) x = value; else if (p == yi) y = value; else if (p == zi) z = value;
                else if (p == ri) r = value; else if (p == gi) g = value; else if (p == bi) b = value;
            }
            if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z))
                throw new InvalidDataException($"PLY vertex {index} has non-finite XYZ coordinates.");
            UpdateBounds(x, y, z, ref minX, ref minY, ref minZ, ref maxX, ref maxY, ref maxZ);
            if (index % stride == 0)
                output.Add(new Vertex(x, y, z, hasColor ? ToByte(r, header.Properties[ri].Type) : (byte)190,
                    hasColor ? ToByte(g, header.Properties[gi].Type) : (byte)205,
                    hasColor ? ToByte(b, header.Properties[bi].Type) : (byte)220, hasColor));
        }
    }

    private static int FindProperty(IReadOnlyList<Property> properties, params string[] names)
    {
        for (int i = 0; i < properties.Count; i++)
            if (!properties[i].IsList && names.Contains(properties[i].Name, StringComparer.OrdinalIgnoreCase)) return i;
        return -1;
    }

    private static string NormalizeType(string type) => type.ToLowerInvariant() switch
    {
        "char" or "int8" => "int8", "uchar" or "uint8" => "uint8",
        "short" or "int16" => "int16", "ushort" or "uint16" => "uint16",
        "int" or "int32" => "int32", "uint" or "uint32" => "uint32",
        "long" or "int64" => "int64", "ulong" or "uint64" => "uint64",
        "float" or "float32" => "float32", "double" or "float64" => "float64",
        _ => throw new NotSupportedException("Unsupported PLY scalar type: " + type)
    };

    private static bool IsIntegerType(string type) => type is "int8" or "uint8" or "int16" or "uint16" or "int32" or "uint32" or "int64" or "uint64";
    private static long ValidateListCount(double value, long index)
    {
        if (!double.IsFinite(value) || value < 0 || value > long.MaxValue || value != Math.Truncate(value))
            throw new InvalidDataException($"PLY vertex {index} has an invalid list count.");
        return (long)value;
    }
    private static long ParseListCount(string[] values, ref int cursor, long index)
    {
        if (cursor >= values.Length) throw new InvalidDataException($"PLY vertex {index} list count is missing.");
        return ValidateListCount(ParseDouble(values[cursor++]), index);
    }
    private static int ScalarSize(string type) => type switch
    {
        "int8" or "uint8" => 1, "int16" or "uint16" => 2, "int32" or "uint32" or "float32" => 4,
        "int64" or "uint64" or "float64" => 8, _ => throw new NotSupportedException("Unsupported PLY scalar type: " + type)
    };

    private static double ReadScalar(BinaryReader r, string type) => type switch
    {
        "int8" => r.ReadSByte(), "uint8" => r.ReadByte(), "int16" => r.ReadInt16(), "uint16" => r.ReadUInt16(),
        "int32" => r.ReadInt32(), "uint32" => r.ReadUInt32(), "int64" => r.ReadInt64(), "uint64" => r.ReadUInt64(),
        "float32" => r.ReadSingle(), "float64" => r.ReadDouble(),
        _ => throw new NotSupportedException("Unsupported PLY scalar type: " + type)
    };

    private static double ParseDouble(string value) =>
        double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);

    private static byte ToByte(double value, string type)
    {
        if ((type is "float32" or "float64") && value >= 0 && value <= 1) value *= 255;
        return (byte)Math.Clamp(Math.Round(value), 0, 255);
    }

    private static void UpdateBounds(double x, double y, double z,
        ref double minX, ref double minY, ref double minZ, ref double maxX, ref double maxY, ref double maxZ)
    {
        minX = Math.Min(minX, x); minY = Math.Min(minY, y); minZ = Math.Min(minZ, z);
        maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y); maxZ = Math.Max(maxZ, z);
    }
}
