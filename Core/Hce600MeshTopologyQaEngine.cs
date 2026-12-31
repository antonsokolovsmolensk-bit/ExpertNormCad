using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace ExpertNormCAD.Core;

/// <summary>
/// Read-only topology audit for actual polygonal PLY meshes.
/// Dense point clouds without face elements return NOT_AVAILABLE.
/// </summary>
public static class Hce600MeshTopologyQaEngine
{
    public const string AlgorithmVersion = "hce600-mesh-topology-qa-v1";
    private const int MaximumVertices = 5_000_000;
    private const int MaximumFaces = 3_000_000;

    private sealed record Property(string Name, string Type, bool IsList, string CountType, string ItemType);
    private sealed record Element(string Name, int Count, List<Property> Properties);
    private readonly record struct Point(double X, double Y, double Z);

    public sealed record Result(string Status, string SourcePath, string ReportPath, string Format,
        long VertexCount, long FaceCount, long TriangulatedFaceCount, long InvalidIndexFaces,
        long NonFiniteVertices, long DegenerateTriangles, long UniqueEdges, long BoundaryEdges,
        long NonManifoldEdges, int ConnectedComponents, long FacesWithUv, long FacesWithoutUv,
        int TextureFilesDeclared, int TextureFilesFound, double? MinX, double? MinY, double? MinZ,
        double? MaxX, double? MaxY, double? MaxZ, string[] Warnings);

    public static Result Audit(string meshPlyPath, string reportPath)
    {
        if (string.IsNullOrWhiteSpace(meshPlyPath)) throw new ArgumentException("Mesh PLY path is required.", nameof(meshPlyPath));
        if (string.IsNullOrWhiteSpace(reportPath)) throw new ArgumentException("Mesh QA report path is required.", nameof(reportPath));
        string source = Path.GetFullPath(meshPlyPath), report = Path.GetFullPath(reportPath);
        if (!File.Exists(source)) throw new FileNotFoundException("Mesh PLY not found.", source);
        if (string.Equals(source, report, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Mesh QA report must not overwrite source PLY.");

        using var stream = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        string format;
        var textures = new List<string>();
        var elements = new List<Element>();
        if (ReadAsciiLine(stream)?.Trim() != "ply") throw new InvalidDataException("Invalid PLY magic.");
        format = "";
        Element? current = null;
        bool ended = false;
        string? line;
        while ((line = ReadAsciiLine(stream)) != null)
        {
            string[] p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 0) continue;
            if (p[0] == "format" && p.Length >= 2) format = p[1];
            else if (p[0] == "comment" && p.Length >= 3 && p[1] == "TextureFile")
                textures.Add(string.Join(" ", p.Skip(2)));
            else if (p[0] == "element" && p.Length >= 3)
            {
                if (!int.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int count) || count < 0)
                    throw new InvalidDataException("Invalid PLY element count.");
                current = new Element(p[1], count, new List<Property>());
                elements.Add(current);
            }
            else if (p[0] == "property" && current != null)
            {
                if (p.Length >= 5 && p[1] == "list")
                    current.Properties.Add(new Property(p[4], p[3], true, p[2], p[3]));
                else if (p.Length >= 3)
                    current.Properties.Add(new Property(p[2], p[1], false, "", ""));
            }
            else if (p[0] == "end_header") { ended = true; break; }
        }
        if (!ended) throw new InvalidDataException("PLY end_header is missing.");

        if (format is not ("ascii" or "binary_little_endian"))
            throw new InvalidDataException("Mesh QA supports ASCII and binary_little_endian PLY only.");
        Element? vertexElement = elements.FirstOrDefault(e => e.Name == "vertex");
        Element? faceElement = elements.FirstOrDefault(e => e.Name == "face");
        if (faceElement == null || faceElement.Count == 0)
            return WriteResult("NOT_AVAILABLE", source, report, format, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                0, 0, textures.Count, CountTextures(source, textures), double.NaN, double.NaN, double.NaN,
                double.NaN, double.NaN, double.NaN, new[] { "PLY не содержит face element: это облако точек, а не 3D mesh." });
        if (vertexElement == null) throw new InvalidDataException("Face element exists without vertex element.");
        if (vertexElement.Count > MaximumVertices || faceElement.Count > MaximumFaces)
            throw new InvalidDataException($"Mesh exceeds safe QA limits ({MaximumVertices:N0} vertices / {MaximumFaces:N0} faces).");

        var points = new List<Point>(vertexElement.Count);
        var faces = new List<int[]>(faceElement.Count);
        long facesWithUv = 0, facesWithoutUv = 0;
        var ascii = format == "ascii" ? new AsciiTokens(stream) : null;
        using var binary = format == "binary_little_endian" ? new BinaryReader(stream, Encoding.ASCII, leaveOpen: true) : null;

        foreach (var element in elements)
        {
            for (int row = 0; row < element.Count; row++)
            {
                double vx = double.NaN, vy = double.NaN, vz = double.NaN;
                int[]? faceIndices = null;
                bool uvPresent = false;
                foreach (var prop in element.Properties)
                {
                    if (prop.IsList)
                    {
                        int n = checked((int)ReadScalar(prop.CountType, ascii, binary));
                        if (n < 0 || n > 1_000_000) throw new InvalidDataException("Invalid PLY list length.");
                        var values = new double[n];
                        for (int i = 0; i < n; i++) values[i] = ReadScalar(prop.ItemType, ascii, binary);
                        if (element.Name == "face" && (prop.Name == "vertex_indices" || prop.Name == "vertex_index"))
                            faceIndices = values.Select(v => checked((int)v)).ToArray();
                        if (element.Name == "face" && (prop.Name == "texcoord" || prop.Name == "texcoords"))
                            uvPresent = n >= 6;
                    }
                    else
                    {
                        double value = ReadScalar(prop.Type, ascii, binary);
                        if (element.Name == "vertex")
                        {
                            if (prop.Name == "x") vx = value;
                            else if (prop.Name == "y") vy = value;
                            else if (prop.Name == "z") vz = value;
                        }
                    }
                }
                if (element.Name == "vertex") points.Add(new Point(vx, vy, vz));
                else if (element.Name == "face")
                {
                    if (faceIndices == null) faceIndices = Array.Empty<int>();
                    faces.Add(faceIndices);
                    if (uvPresent) facesWithUv++; else facesWithoutUv++;
                }
            }
        }

        long nonFinite = 0, invalidFaces = 0, degenerate = 0, triangulated = 0;
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
        foreach (var p in points)
        {
            if (!double.IsFinite(p.X) || !double.IsFinite(p.Y) || !double.IsFinite(p.Z)) { nonFinite++; continue; }
            minX = Math.Min(minX, p.X); minY = Math.Min(minY, p.Y); minZ = Math.Min(minZ, p.Z);
            maxX = Math.Max(maxX, p.X); maxY = Math.Max(maxY, p.Y); maxZ = Math.Max(maxZ, p.Z);
        }

        var edgeUses = new Dictionary<ulong, int>();
        var parent = Enumerable.Range(0, points.Count).ToArray();
        int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
        void Union(int a, int b) { int ra = Find(a), rb = Find(b); if (ra != rb) parent[rb] = ra; }
        foreach (var face in faces)
        {
            if (face.Length < 3 || face.Any(i => i < 0 || i >= points.Count)) { invalidFaces++; continue; }
            for (int i = 0; i < face.Length; i++)
            {
                int a = face[i], b = face[(i + 1) % face.Length];
                if (a == b) { degenerate++; continue; }
                Union(a, b);
                int lo = Math.Min(a, b), hi = Math.Max(a, b);
                ulong key = ((ulong)(uint)lo << 32) | (uint)hi;
                edgeUses[key] = edgeUses.TryGetValue(key, out int uses) ? uses + 1 : 1;
            }
            for (int i = 1; i < face.Length - 1; i++)
            {
                triangulated++;
                if (IsDegenerate(points[face[0]], points[face[i]], points[face[i + 1]])) degenerate++;
            }
        }

        long boundary = edgeUses.Values.LongCount(v => v == 1);
        long nonManifold = edgeUses.Values.LongCount(v => v > 2);
        int components = points.Count == 0 ? 0 : Enumerable.Range(0, points.Count)
            .Where(i => double.IsFinite(points[i].X) &&
                        double.IsFinite(points[i].Y) && double.IsFinite(points[i].Z))
            .Select(Find).Distinct().Count();
        int textureFound = CountTextures(source, textures);
        var warnings = new List<string>();
        if (invalidFaces > 0) warnings.Add("Есть грани с отсутствующими/недопустимыми индексами вершин.");
        if (nonFinite > 0) warnings.Add("Есть вершины с NaN/Infinity координатами.");
        if (degenerate > 0) warnings.Add("Есть вырожденные треугольники или рёбра нулевой длины.");
        if (boundary > 0) warnings.Add("Есть граничные рёбра; открытые границы не обязательно являются дефектом, но требуют интерпретации.");
        if (nonManifold > 0) warnings.Add("Есть non-manifold рёбра, используемые более чем двумя гранями.");
        if (components > 1) warnings.Add("Mesh содержит несколько связных компонент.");
        if (facesWithoutUv > 0) warnings.Add("У части граней отсутствуют UV-координаты.");
        if (textures.Count > textureFound) warnings.Add("Не все объявленные текстуры найдены рядом с PLY.");
        string status = invalidFaces > 0 || nonFinite > 0 || nonManifold > 0 || degenerate > 0 ? "FAIL" :
            boundary > 0 || components > 1 || facesWithoutUv > 0 || textures.Count > textureFound ? "WARN" : "PASS";
        return WriteResult(status, source, report, format, points.Count, faces.Count, triangulated,
            invalidFaces, nonFinite, degenerate, edgeUses.Count, boundary, nonManifold, components,
            facesWithUv, facesWithoutUv, textures.Count, textureFound,
            double.IsFinite(minX) ? minX : double.NaN, double.IsFinite(minY) ? minY : double.NaN,
            double.IsFinite(minZ) ? minZ : double.NaN, double.IsFinite(maxX) ? maxX : double.NaN,
            double.IsFinite(maxY) ? maxY : double.NaN, double.IsFinite(maxZ) ? maxZ : double.NaN, warnings.ToArray());
    }

    private static string? ReadAsciiLine(Stream stream)
    {
        var bytes = new List<byte>(96);
        int value;
        while ((value = stream.ReadByte()) >= 0)
        {
            if (value == 10) break;
            if (value != 13) bytes.Add((byte)value);
        }
        if (value < 0 && bytes.Count == 0) return null;
        return Encoding.ASCII.GetString(bytes.ToArray());
    }

    private static bool IsDegenerate(Point a, Point b, Point c)
    {
        double ux=b.X-a.X, uy=b.Y-a.Y, uz=b.Z-a.Z, vx=c.X-a.X, vy=c.Y-a.Y, vz=c.Z-a.Z;
        double cx=uy*vz-uz*vy, cy=uz*vx-ux*vz, cz=ux*vy-uy*vx;
        return !double.IsFinite(cx) || !double.IsFinite(cy) || !double.IsFinite(cz) || cx*cx+cy*cy+cz*cz <= 1e-24;
    }

    private static int CountTextures(string source, IReadOnlyList<string> textures)
    {
        string dir = Path.GetDirectoryName(source)!;
        return textures.Count(t => File.Exists(Path.Combine(dir, t)));
    }

    private static Result WriteResult(string status, string source, string report, string format,
        long vertices, long faces, long triangles, long invalid, long nonFinite, long degenerate,
        long edges, long boundary, long nonManifold, int components, long withUv, long withoutUv,
        int declaredTextures, int foundTextures, double minX, double minY, double minZ,
        double maxX, double maxY, double maxZ, string[] warnings)
    {
        var result = new Result(status, source, report, format, vertices, faces, triangles, invalid,
            nonFinite, degenerate, edges, boundary, nonManifold, components, withUv, withoutUv,
            declaredTextures, foundTextures, FiniteOrNull(minX), FiniteOrNull(minY), FiniteOrNull(minZ),
            FiniteOrNull(maxX), FiniteOrNull(maxY), FiniteOrNull(maxZ), warnings);
        Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        File.WriteAllText(report, JsonSerializer.Serialize(new
        {
            algorithm = AlgorithmVersion, result,
            interpretation = new { sourceMutation = false, boundaryEdges = "Reported, not automatically treated as failure.", coordinateUnits = "Inherited from PLY; not inferred or transformed." }
        }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        return result;
    }

    private static double? FiniteOrNull(double value) => double.IsFinite(value) ? value : null;

    private static double ReadScalar(string type, AsciiTokens? ascii, BinaryReader? binary)
    {
        if (ascii != null)
        {
            string token = ascii.Next();
            return double.Parse(token, NumberStyles.Float, CultureInfo.InvariantCulture);
        }
        if (binary == null) throw new InvalidOperationException("PLY data reader is unavailable.");
        return type switch
        {
            "char" or "int8" => binary.ReadSByte(),
            "uchar" or "uint8" => binary.ReadByte(),
            "short" or "int16" => binary.ReadInt16(),
            "ushort" or "uint16" => binary.ReadUInt16(),
            "int" or "int32" => binary.ReadInt32(),
            "uint" or "uint32" => binary.ReadUInt32(),
            "float" or "float32" => binary.ReadSingle(),
            "double" or "float64" => binary.ReadDouble(),
            _ => throw new InvalidDataException("Unsupported PLY scalar type: " + type)
        };
    }

    private sealed class AsciiTokens
    {
        private readonly Stream _stream;
        public AsciiTokens(Stream stream) => _stream = stream;
        public string Next()
        {
            var bytes = new List<byte>(24);
            int b;
            do { b = _stream.ReadByte(); if (b < 0) throw new EndOfStreamException("Truncated ASCII PLY payload."); }
            while (b <= 32);
            do { bytes.Add((byte)b); b = _stream.ReadByte(); } while (b > 32);
            return Encoding.ASCII.GetString(bytes.ToArray());
        }
    }
}
