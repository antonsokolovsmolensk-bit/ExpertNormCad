using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ExpertNormCAD.Core;

/// <summary>
/// Validates completed HCE600 block georeferencing products. A dense PLY alone is
/// never considered a completed georeferenced block.
/// </summary>
public static class Hce600GeoreferencedBlockCatalog
{
    public sealed record Inspection(
        bool IsReady,
        string Reason,
        string PointCloudPath,
        string ManifestPath,
        long VertexCount,
        string Sha256,
        int InlierCameraControls,
        double HorizontalRms,
        double VerticalRms);

    public static string GetPointCloudPath(string blockWorkspace) =>
        Path.Combine(Path.GetFullPath(blockWorkspace), "openmvs", "scene_dense_georef.ply");

    public static string GetManifestPath(string blockWorkspace) =>
        Path.Combine(Path.GetFullPath(blockWorkspace), "HCE600_GEOREFERENCED_BLOCK_QA.json");

    public static string WriteManifest(
        string blockWorkspace,
        string blockKey,
        int sourceImageCount,
        Hce600GeoreferenceResult georeference,
        IReadOnlyList<string>? sourceImages = null)
    {
        if (georeference == null) throw new ArgumentNullException(nameof(georeference));
        if (sourceImages == null || sourceImages.Count != sourceImageCount || sourceImages.Count < 3 ||
            sourceImages.Any(x => string.IsNullOrWhiteSpace(x)) ||
            sourceImages.Select(x => Path.GetFullPath(x)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != sourceImages.Count)
            throw new InvalidDataException("Georeferenced-block manifest requires a unique, ordered source image list matching sourceImageCount.");
        if (!georeference.Success || !georeference.HeightApplied || !georeference.VerticalSignKnown)
            throw new InvalidDataException("Georeferencing cannot be marked ready: successful E/N/H fit and known vertical sign are required.");

        string plyPath = Path.GetFullPath(georeference.GeoreferencedPlyPath);
        string expectedPly = GetPointCloudPath(blockWorkspace);
        if (!plyPath.Equals(expectedPly, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Georeferenced PLY is not at the canonical scene_dense_georef.ply path.");

        var cloud = PlyPointCloudReader.Load(plyPath, maximumDisplayPoints: 1);
        EnsureFiniteBounds(cloud);
        if (cloud.VertexCount <= 0) throw new InvalidDataException("Georeferenced PLY contains no vertices.");

        string manifestPath = GetManifestPath(blockWorkspace);
        if (File.Exists(manifestPath))
            throw new IOException("An existing georeferenced-block QA manifest will not be overwritten; manual review is required.");
        var manifest = new
        {
            schemaVersion = 1,
            blockKey,
            pointCloudPath = plyPath,
            sha256 = ComputeSha256(plyPath),
            vertexCount = cloud.VertexCount,
            sourceImageCount,
            sourceImageFingerprint = sourceImages == null ? string.Empty : ComputeSourceFingerprint(sourceImages),
            inlierCameraControls = georeference.InlierCameraControls,
            matchedCameraControls = georeference.MatchedCameraControls,
            horizontalRmsResidual = georeference.RmsResidual,
            horizontalMedianResidual = georeference.MedianResidual,
            verticalRmsResidual = georeference.RmsHeightResidual,
            verticalMedianResidual = georeference.MedianHeightResidual,
            heightApplied = georeference.HeightApplied,
            verticalSignKnown = georeference.VerticalSignKnown,
            georeferenceAlgorithm = Hce600ColmapGeoreference.AlgorithmVersion,
            coordinateFrame = "HCE600 local E/N/H from posFile_NE.txt",
            linearUnit = "unspecified",
            verticalDatum = "unspecified",
            independentCheckVrms = (double?)null,
            absoluteAccuracyValidated = false,
            createdUtc = DateTime.UtcNow
        };
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest,
            new JsonSerializerOptions { WriteIndented = true }));
        return manifestPath;
    }

    public static Inspection Inspect(string blockWorkspace, string expectedBlockKey, IReadOnlyList<string>? expectedImages = null)
    {
        string root = Path.GetFullPath(blockWorkspace);
        string plyPath = GetPointCloudPath(root);
        string manifestPath = GetManifestPath(root);
        try
        {
            if (!File.Exists(plyPath))
                return NotReady("Canonical scene_dense_georef.ply is missing.", plyPath, manifestPath);
            if (!File.Exists(manifestPath))
                return NotReady("Georeferenced PLY has no QA manifest; manual review is required.", plyPath, manifestPath);

            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            JsonElement json = document.RootElement;
            int schema = RequiredInt(json, "schemaVersion");
            string blockKey = RequiredString(json, "blockKey");
            string recordedPath = Path.GetFullPath(RequiredString(json, "pointCloudPath"));
            string recordedHash = RequiredString(json, "sha256");
            long recordedVertices = RequiredLong(json, "vertexCount");
            int sourceImageCount = RequiredInt(json, "sourceImageCount");
            string sourceImageFingerprint = RequiredString(json, "sourceImageFingerprint");
            int inliers = RequiredInt(json, "inlierCameraControls");
            double horizontalRms = RequiredDouble(json, "horizontalRmsResidual");
            double verticalRms = RequiredDouble(json, "verticalRmsResidual");
            bool heightApplied = RequiredBool(json, "heightApplied");
            bool verticalSignKnown = RequiredBool(json, "verticalSignKnown");
            string coordinateFrame = RequiredString(json, "coordinateFrame");
            string algorithm = RequiredString(json, "georeferenceAlgorithm");

            if (schema != 1) return NotReady("Unsupported georeferenced-block QA schema.", plyPath, manifestPath);
            if (!string.Equals(blockKey, expectedBlockKey, StringComparison.Ordinal))
                return NotReady("QA manifest belongs to a different block.", plyPath, manifestPath);
            if (expectedImages != null &&
                (sourceImageCount != expectedImages.Count ||
                 !string.Equals(sourceImageFingerprint, ComputeSourceFingerprint(expectedImages), StringComparison.Ordinal)))
                return NotReady("QA manifest source-image fingerprint does not match the recovered block definition.", plyPath, manifestPath);
            if (!recordedPath.Equals(plyPath, StringComparison.OrdinalIgnoreCase))
                return NotReady("QA manifest points to a different PLY path.", plyPath, manifestPath);
            if (!string.Equals(coordinateFrame, "HCE600 local E/N/H from posFile_NE.txt", StringComparison.Ordinal))
                return NotReady("Coordinate frame is missing or not recognized.", plyPath, manifestPath);
            if (!string.Equals(algorithm, Hce600ColmapGeoreference.AlgorithmVersion, StringComparison.Ordinal))
                return NotReady("Georeference algorithm version does not match the manifest.", plyPath, manifestPath);
            if (inliers < 3 || !heightApplied || !verticalSignKnown ||
                !double.IsFinite(horizontalRms) || !double.IsFinite(verticalRms))
                return NotReady("E/N/H georeference QA is incomplete or contains invalid residuals.", plyPath, manifestPath);

            var cloud = PlyPointCloudReader.Load(plyPath, maximumDisplayPoints: 1);
            EnsureFiniteBounds(cloud);
            if (cloud.VertexCount <= 0 || cloud.VertexCount != recordedVertices)
                return NotReady("PLY vertex count does not match its QA manifest.", plyPath, manifestPath);
            string actualHash = ComputeSha256(plyPath);
            if (!string.Equals(actualHash, recordedHash, StringComparison.OrdinalIgnoreCase))
                return NotReady("PLY SHA-256 differs from the accepted QA manifest.", plyPath, manifestPath);

            return new Inspection(true, "Georeferenced PLY and QA manifest verified.", plyPath,
                manifestPath, cloud.VertexCount, actualHash, inliers, horizontalRms, verticalRms);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                                   ex is InvalidDataException || ex is JsonException ||
                                   ex is FormatException || ex is OverflowException ||
                                   ex is ArgumentException || ex is NotSupportedException)
        {
            return NotReady("Georeferenced-block QA failed: " + ex.Message, plyPath, manifestPath);
        }
    }

    private static Inspection NotReady(string reason, string ply, string manifest) =>
        new(false, reason, ply, manifest, 0, string.Empty, 0, double.NaN, double.NaN);

    private static string ComputeSourceFingerprint(IReadOnlyList<string> sourceImages)
    {
        if (sourceImages == null || sourceImages.Count == 0)
            throw new InvalidDataException("A georeferenced block must record its source image list.");
        string canonical = string.Join("\n", sourceImages.Select(path =>
            Path.GetFullPath(path).Trim().ToUpperInvariant()));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void EnsureFiniteBounds(PlyPointCloudReader.PointCloud cloud)
    {
        if (!double.IsFinite(cloud.MinX) || !double.IsFinite(cloud.MinY) ||
            !double.IsFinite(cloud.MinZ) || !double.IsFinite(cloud.MaxX) ||
            !double.IsFinite(cloud.MaxY) || !double.IsFinite(cloud.MaxZ))
            throw new InvalidDataException("PLY contains non-finite coordinate bounds.");
    }

    private static string RequiredString(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!
            : throw new InvalidDataException("QA field is missing: " + name);

    private static int RequiredInt(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.TryGetInt32(out int result)
            ? result : throw new InvalidDataException("QA integer field is missing: " + name);

    private static long RequiredLong(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.TryGetInt64(out long result)
            ? result : throw new InvalidDataException("QA integer field is missing: " + name);

    private static double RequiredDouble(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.TryGetDouble(out double result) && double.IsFinite(result)
            ? result : throw new InvalidDataException("QA numeric field is missing or invalid: " + name);

    private static bool RequiredBool(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) &&
        (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False)
            ? value.GetBoolean() : throw new InvalidDataException("QA boolean field is missing: " + name);
}
