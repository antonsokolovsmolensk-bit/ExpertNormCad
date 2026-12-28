using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace ExpertNormCAD.Core;

/// <summary>
/// Streaming concatenation of dense PLY vertex records from already georeferenced
/// HCE600 tasks. The caller must enforce a shared local coordinate context.
/// Overlap points are retained (not spatially deduplicated) and this is explicit in metadata.
/// </summary>
public static class Hce600DenseCloudMergeEngine
{
    public const string AlgorithmVersion = "hce600-georeferenced-ply-concat-v1";
    public sealed record MergeResult(bool Success, string Message, string OutputPath,
        string MetadataPath, long TotalVertices, int InputFiles, string Format);

    private sealed record PlyHeader(string Format, int VertexCount, int RecordSize,
        string[] VertexProperties, string[] Comments);

    public static MergeResult Merge(IReadOnlyList<string> inputPaths, string outputPath,
        Action<string>? progress = null)
    {
        if (inputPaths == null || inputPaths.Count < 2)
            throw new ArgumentException("Для объединения требуется не менее двух PLY.", nameof(inputPaths));
        var headers = inputPaths.Select(ReadHeaderFromFile).ToArray();
        PlyHeader first = headers[0];
        if (headers.Any(h => h.Format != first.Format || h.RecordSize != first.RecordSize ||
            !h.VertexProperties.SequenceEqual(first.VertexProperties, StringComparer.Ordinal)))
            throw new InvalidDataException("PLY блоков имеют разные форматы или схемы vertex properties; объединение без потери данных отменено.");
        long totalVertices = headers.Sum(h => (long)h.VertexCount);
        if (totalVertices <= 0 || totalVertices > int.MaxValue)
            throw new InvalidDataException("Количество вершин превышает допустимый счётчик PLY.");

        string fullOutput = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);
        string temporary = fullOutput + ".tmp";
        try
        {
            string headerText = BuildHeader(first, (int)totalVertices);
            using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None,
                1024 * 1024, FileOptions.SequentialScan))
            {
                byte[] headerBytes = Encoding.ASCII.GetBytes(headerText);
                output.Write(headerBytes);
                for (int i = 0; i < inputPaths.Count; i++)
                {
                    progress?.Invoke($"Объединение dense PLY {i + 1}/{inputPaths.Count}: {Path.GetFileName(inputPaths[i])}...");
                    CopyVertexData(inputPaths[i], headers[i], output);
                }
                output.Flush(true);
            }
            File.Move(temporary, fullOutput, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            throw;
        }

        string metadataPath = fullOutput + ".json";
        File.WriteAllText(metadataPath, JsonSerializer.Serialize(new
        {
            algorithm = AlgorithmVersion,
            product = "Georeferenced dense point cloud",
            inputs = inputPaths.Select(Path.GetFullPath).ToArray(),
            totalVertices,
            inputFiles = inputPaths.Count,
            format = first.Format,
            vertexProperties = first.VertexProperties,
            overlapHandling = "Not spatially deduplicated: concatenation only. Overlapping block/task points are retained and may be duplicated; no voxel deduplication is claimed.",
            coordinateFrame = "Caller must only supply PLYs independently QA-georeferenced into the same BaseId/CorsShiftId local E/N/H context."
        }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

        string? objectResultsRoot = Hce600ReadyPlyCatalog.TryFindObjectResultsRoot(fullOutput);
        if (objectResultsRoot != null)
            Hce600ReadyPlyCatalog.PublishMergedCloud(objectResultsRoot, fullOutput);

        return new MergeResult(true,
            $"Объединено {inputPaths.Count} геопривязанных PLY, вершин {totalVertices:N0}. Перекрытия пока не дедуплицированы.",
            fullOutput, metadataPath, totalVertices, inputPaths.Count, first.Format);
    }

    private static PlyHeader ReadHeaderFromFile(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("PLY для объединения не найден.", path);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.SequentialScan);
        return ReadHeader(stream);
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

        string[] lines = Encoding.ASCII.GetString(buffer.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => x.TrimEnd('\r')).ToArray();
        string format = "";
        int vertexCount = -1, recordSize = 0;
        bool vertexSeen = false, inVertex = false;
        var properties = new List<string>();
        var comments = new List<string>();
        foreach (string line in lines)
        {
            string[] p = line.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 0) continue;
            if (p[0] == "format" && p.Length >= 2) format = p[1];
            else if (p[0] == "comment" || p[0] == "obj_info") comments.Add(line);
            else if (p[0] == "element" && p.Length >= 3)
            {
                if (!vertexSeen && p[1] != "vertex" && int.TryParse(p[2], out int priorCount) && priorCount > 0)
                    throw new InvalidDataException("PLY contains data before vertex; unsupported merge order.");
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
                recordSize += TypeSize(p[1]);
                properties.Add(line);
            }
        }

        if (!vertexSeen || vertexCount < 1 || properties.Count == 0)
            throw new InvalidDataException("PLY vertex element/properties are missing.");
        if (format is not ("ascii" or "binary_little_endian"))
            throw new InvalidDataException("Only ASCII and binary_little_endian PLY are supported.");
        if (!properties.Any(x => x.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() == "x") ||
            !properties.Any(x => x.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() == "y") ||
            !properties.Any(x => x.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() == "z"))
            throw new InvalidDataException("PLY XYZ properties are required.");
        return new PlyHeader(format, vertexCount, recordSize, properties.ToArray(), comments.ToArray());
    }

    private static string BuildHeader(PlyHeader header, int vertexCount)
    {
        var lines = new List<string> { "ply", "format " + header.Format + " 1.0" };
        lines.AddRange(header.Comments);
        lines.Add("element vertex " + vertexCount.ToString(CultureInfo.InvariantCulture));
        lines.AddRange(header.VertexProperties);
        lines.Add("end_header");
        return string.Join("\n", lines) + "\n";
    }

    private static void CopyVertexData(string path, PlyHeader header, Stream output)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.SequentialScan);
        _ = ReadHeader(input);
        if (header.Format == "binary_little_endian")
        {
            long remaining = checked((long)header.RecordSize * header.VertexCount);
            byte[] buffer = new byte[1024 * 1024];
            while (remaining > 0)
            {
                int wanted = (int)Math.Min(buffer.Length, remaining);
                int read = input.Read(buffer, 0, wanted);
                if (read == 0) throw new EndOfStreamException("Binary PLY vertex data is truncated.");
                output.Write(buffer, 0, read);
                remaining -= read;
            }
        }
        else
        {
            using var reader = new StreamReader(input, Encoding.ASCII, false, 1024 * 1024, true);
            using var writer = new StreamWriter(output, Encoding.ASCII, 1024 * 1024, true);
            for (int i = 0; i < header.VertexCount; i++)
            {
                string? line = reader.ReadLine();
                if (line == null) throw new EndOfStreamException("ASCII PLY vertex data is truncated.");
                writer.WriteLine(line);
            }
            writer.Flush();
        }
    }

    /// <summary>
    /// Writes a separate PLY with exact-XYZ duplicates removed. No proximity tolerance is
    /// assumed: near points are retained until a coordinate-unit-specific tolerance is approved.
    /// Vertex records are copied unchanged, preserving normals, colors and other scalar attributes.
    /// </summary>
    public sealed record DeduplicateResult(bool Success, string Message, string OutputPath,
        string MetadataPath, long InputVertices, long OutputVertices, long RemovedExactDuplicates,
        int InputFiles, string Format);

    public static DeduplicateResult DeduplicateExactXyz(
        IReadOnlyList<string> inputPaths, string outputPath, Action<string>? progress = null)
    {
        if (inputPaths == null || inputPaths.Count == 0)
            throw new ArgumentException("Для дедупликации требуется не менее одного PLY.", nameof(inputPaths));
        var headers = inputPaths.Select(ReadHeaderFromFile).ToArray();
        PlyHeader first = headers[0];
        if (headers.Any(h => h.Format != first.Format || h.RecordSize != first.RecordSize ||
            !h.VertexProperties.SequenceEqual(first.VertexProperties, StringComparer.Ordinal)))
            throw new InvalidDataException("PLY имеют разные форматы или схемы vertex properties; дедупликация без потери данных отменена.");

        var descriptors = BuildCoordinateDescriptors(first.VertexProperties);
        string fullOutput = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);
        string spool = fullOutput + ".vertices.tmp";
        string temporary = fullOutput + ".tmp";
        var seen = new HashSet<(long X, long Y, long Z)>();
        long inputCount = 0, outputCount = 0, invalidCoordinates = 0;
        try
        {
            using (var spoolStream = new FileStream(spool, FileMode.Create, FileAccess.Write, FileShare.None,
                1024 * 1024, FileOptions.SequentialScan))
            {
                for (int fileIndex = 0; fileIndex < inputPaths.Count; fileIndex++)
                {
                    progress?.Invoke($"Точная XYZ-дедупликация PLY {fileIndex + 1}/{inputPaths.Count}: {Path.GetFileName(inputPaths[fileIndex])}...");
                    using var input = new FileStream(inputPaths[fileIndex], FileMode.Open, FileAccess.Read, FileShare.Read,
                        1024 * 1024, FileOptions.SequentialScan);
                    _ = ReadHeader(input);
                    if (first.Format == "binary_little_endian")
                    {
                        byte[] record = new byte[first.RecordSize];
                        for (int i = 0; i < headers[fileIndex].VertexCount; i++)
                        {
                            ReadExactly(input, record);
                            inputCount++;
                            if (!TryReadBinaryXyz(record, descriptors, out double x, out double y, out double z))
                            {
                                invalidCoordinates++;
                                spoolStream.Write(record);
                                outputCount++;
                                continue;
                            }
                            var key = (CanonicalBits(x), CanonicalBits(y), CanonicalBits(z));
                            if (!seen.Add(key)) continue;
                            spoolStream.Write(record);
                            outputCount++;
                            if (seen.Count > 3_000_000)
                                throw new InvalidDataException("Точная дедупликация превысила безопасный лимит 3 млн уникальных XYZ; исходные PLY сохранены, результат не опубликован.");
                        }
                    }
                    else
                    {
                        using var reader = new StreamReader(input, Encoding.ASCII, false, 1024 * 1024, true);
                        using var writer = new StreamWriter(spoolStream, Encoding.ASCII, 1024 * 1024, true);
                        for (int i = 0; i < headers[fileIndex].VertexCount; i++)
                        {
                            string? line = reader.ReadLine();
                            if (line == null) throw new EndOfStreamException("ASCII PLY vertex data is truncated.");
                            inputCount++;
                            string[] values = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                            if (!TryReadAsciiXyz(values, descriptors, out double x, out double y, out double z))
                            {
                                invalidCoordinates++;
                                writer.WriteLine(line);
                                outputCount++;
                                continue;
                            }
                            var key = (CanonicalBits(x), CanonicalBits(y), CanonicalBits(z));
                            if (!seen.Add(key)) continue;
                            writer.WriteLine(line);
                            outputCount++;
                            if (seen.Count > 3_000_000)
                                throw new InvalidDataException("Точная дедупликация превысила безопасный лимит 3 млн уникальных XYZ; исходные PLY сохранены, результат не опубликован.");
                        }
                        writer.Flush();
                    }
                }
                spoolStream.Flush(true);
            }

            using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None,
                1024 * 1024, FileOptions.SequentialScan))
            using (var input = new FileStream(spool, FileMode.Open, FileAccess.Read, FileShare.Read,
                1024 * 1024, FileOptions.SequentialScan))
            {
                byte[] headerBytes = Encoding.ASCII.GetBytes(BuildHeader(first, checked((int)outputCount)));
                output.Write(headerBytes);
                input.CopyTo(output);
                output.Flush(true);
            }
            File.Move(temporary, fullOutput, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(spool)) File.Delete(spool); } catch { }
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            throw;
        }
        finally
        {
            try { if (File.Exists(spool)) File.Delete(spool); } catch { }
        }

        string metadataPath = fullOutput + ".json";
        long removed = inputCount - outputCount;
        File.WriteAllText(metadataPath, JsonSerializer.Serialize(new
        {
            algorithm = "hce600-ply-exact-xyz-dedup-v1",
            product = "Separate exact-XYZ deduplicated dense point cloud",
            inputs = inputPaths.Select(Path.GetFullPath).ToArray(),
            inputVertices = inputCount,
            outputVertices = outputCount,
            removedExactDuplicates = removed,
            invalidCoordinateRecordsRetained = invalidCoordinates,
            inputFiles = inputPaths.Count,
            format = first.Format,
            vertexProperties = first.VertexProperties,
            duplicateRule = "Exact numeric XYZ equality only; signed zero is normalized. No proximity/voxel tolerance is applied; near points are retained.",
            attributePolicy = "The first record at each exact XYZ is retained byte-for-byte for binary PLY and as the original vertex line for ASCII PLY. All vertex scalar properties are preserved.",
            coordinateFrame = "Caller must only combine inputs already QA-confirmed in the same local E/N/H coordinate context. No CRS transform or coordinate modification is performed.",
            sourcePolicy = "Inputs are opened read-only and never overwritten."
        }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

        return new DeduplicateResult(true,
            $"Создан отдельный PLY: {outputCount:N0} вершин; удалено точных XYZ-дубликатов {removed:N0}. Близкие, но не идентичные точки сохранены.",
            fullOutput, metadataPath, inputCount, outputCount, removed, inputPaths.Count, first.Format);
    }

    private sealed record CoordinateDescriptor(int Index, int Offset, string Type);
    private static CoordinateDescriptor[] BuildCoordinateDescriptors(string[] properties)
    {
        int offset = 0;
        var found = new Dictionary<string, CoordinateDescriptor>(StringComparer.Ordinal);
        for (int i = 0; i < properties.Length; i++)
        {
            string[] p = properties[i].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length != 3 || p[0] != "property" || p[1] == "list")
                throw new InvalidDataException("Unsupported vertex property in PLY.");
            if (p[2] is "x" or "y" or "z") found[p[2]] = new CoordinateDescriptor(i, offset, p[1]);
            offset += TypeSize(p[1]);
        }
        if (!found.TryGetValue("x", out var x) || !found.TryGetValue("y", out var y) || !found.TryGetValue("z", out var z))
            throw new InvalidDataException("PLY XYZ properties are required.");
        return new[] { x, y, z };
    }

    private static long CanonicalBits(double value) =>
        BitConverter.DoubleToInt64Bits(value == 0 ? 0 : value);

    private static bool TryReadAsciiXyz(string[] values, CoordinateDescriptor[] d,
        out double x, out double y, out double z)
    {
        x = y = z = 0;
        if (d.Any(v => v.Index >= values.Length)) return false;
        return double.TryParse(values[d[0].Index], NumberStyles.Float, CultureInfo.InvariantCulture, out x) &&
               double.TryParse(values[d[1].Index], NumberStyles.Float, CultureInfo.InvariantCulture, out y) &&
               double.TryParse(values[d[2].Index], NumberStyles.Float, CultureInfo.InvariantCulture, out z) &&
               double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z);
    }

    private static bool TryReadBinaryXyz(byte[] record, CoordinateDescriptor[] d,
        out double x, out double y, out double z)
    {
        x = y = z = 0;
        try
        {
            x = ReadBinaryScalar(record, d[0]);
            y = ReadBinaryScalar(record, d[1]);
            z = ReadBinaryScalar(record, d[2]);
            return double.IsFinite(x) && double.IsFinite(y) && double.IsFinite(z);
        }
        catch { return false; }
    }

    private static double ReadBinaryScalar(byte[] b, CoordinateDescriptor d)
    {
        int o = d.Offset;
        return d.Type switch
        {
            "char" or "int8" => unchecked((sbyte)b[o]),
            "uchar" or "uint8" => b[o],
            "short" or "int16" => BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(o, 2)),
            "ushort" or "uint16" => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o, 2)),
            "int" or "int32" => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(o, 4)),
            "uint" or "uint32" => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o, 4)),
            "float" or "float32" => BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(o, 4))),
            "long" or "int64" => BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(o, 8)),
            "ulong" or "uint64" => BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(o, 8)),
            "double" or "float64" => BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(o, 8))),
            _ => throw new InvalidDataException("Unsupported PLY coordinate type: " + d.Type)
        };
    }

    private static void ReadExactly(Stream stream, byte[] buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = stream.Read(buffer, offset, buffer.Length - offset);
            if (read == 0) throw new EndOfStreamException("Binary PLY vertex data is truncated.");
            offset += read;
        }
    }

    private static int TypeSize(string type) => type switch
    {
        "char" or "int8" or "uchar" or "uint8" => 1,
        "short" or "int16" or "ushort" or "uint16" => 2,
        "int" or "int32" or "uint" or "uint32" or "float" or "float32" => 4,
        "long" or "int64" or "ulong" or "uint64" or "double" or "float64" => 8,
        _ => throw new InvalidDataException("Unsupported PLY property type: " + type)
    };
}
