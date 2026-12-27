using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ExpertNormCAD.Core;

/// <summary>
/// Physically preserves uncertain pooled dense clouds in a separate non-engineering layer.
/// DTM inclusion is controlled by a stricter QA gate, never by viewer visibility.
/// </summary>
public static class Hce600PooledOverviewLayer
{
    public const string LayerName = "OVERVIEW_ONLY";
    public const string DisplayLabel = "Только для обзорности";
    public const double EngineeringHorizontalRmsToleranceMeters = 0.10;
    public const double EngineeringVerticalRmsToleranceMeters = 0.10;

    public static bool IsEngineeringEligible(int inlierControls, double horizontalRms, double verticalRms) =>
        inlierControls >= 6 &&
        double.IsFinite(horizontalRms) && horizontalRms >= 0 && horizontalRms <= EngineeringHorizontalRmsToleranceMeters &&
        double.IsFinite(verticalRms) && verticalRms >= 0 &&
        verticalRms <= EngineeringVerticalRmsToleranceMeters;

    public static string Save(string pooledResultsRoot, string sourcePly, int blockNumber,
        string blockKey, string reason, string coordinateStatus, int inlierControls,
        double horizontalRms, double verticalRms)
    {
        if (string.IsNullOrWhiteSpace(pooledResultsRoot)) throw new ArgumentException("Pooled results root is required.", nameof(pooledResultsRoot));
        if (!File.Exists(sourcePly)) throw new FileNotFoundException("Overview source PLY is missing.", sourcePly);
        string directory = Path.Combine(Path.GetFullPath(pooledResultsRoot), "OVERVIEW");
        Directory.CreateDirectory(directory);
        string target = Path.Combine(directory, $"block_{blockNumber:D4}_OVERVIEW_ONLY_ТОЛЬКО_ДЛЯ_ОБЗОРНОСТИ.ply");
        string temporary = target + ".tmp";
        File.Copy(sourcePly, temporary, overwrite: true);
        File.Move(temporary, target, overwrite: true);
        var metadata = new
        {
            schemaVersion = 1,
            layerName = LayerName,
            displayLabel = DisplayLabel,
            blockKey,
            pointCloudPath = target,
            sourcePlyPath = Path.GetFullPath(sourcePly),
            sha256 = Hash(target),
            coordinateStatus,
            reason,
            inlierCameraControls = inlierControls,
            horizontalRmsMeters = double.IsFinite(horizontalRms) ? horizontalRms : (double?)null,
            verticalRmsMeters = double.IsFinite(verticalRms) ? verticalRms : (double?)null,
            engineeringDtmEligible = false,
            createdUtc = DateTime.UtcNow
        };
        File.WriteAllText(Path.ChangeExtension(target, ".json"),
            JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
        RebuildCombinedBackground(directory);
        return target;
    }

    /// <summary>
    /// Rebuilds the combined overview only when every retained block declares the same
    /// project-coordinate status. Unregistered COLMAP-local clouds are never merged.
    /// </summary>
    public static string? RebuildCombinedBackground(string overviewDirectory)
    {
        if (string.IsNullOrWhiteSpace(overviewDirectory) || !Directory.Exists(overviewDirectory))
            return null;

        string combined = Path.Combine(overviewDirectory, "HCE600_OVERVIEW_BACKGROUND.ply");
        string metadataPath = Path.ChangeExtension(combined, ".json");
        var entries = Directory.GetFiles(overviewDirectory, "block_*_OVERVIEW_ONLY_ТОЛЬКО_ДЛЯ_ОБЗОРНОСТИ.json")
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .Select(path =>
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                var root = document.RootElement;
                string status = root.TryGetProperty("coordinateStatus", out var value) ? value.GetString() ?? "" : "";
                string ply = root.TryGetProperty("pointCloudPath", out var pointPath) ? pointPath.GetString() ?? "" : "";
                return (Status: status, Ply: ply);
            })
            .Where(x => !string.IsNullOrWhiteSpace(x.Ply) && File.Exists(x.Ply))
            .ToArray();

        bool compatible = entries.Length > 0 &&
            entries.All(x => !string.Equals(x.Status, "COLMAP_LOCAL_UNREGISTERED", StringComparison.OrdinalIgnoreCase)) &&
            entries.Select(x => x.Status).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1;
        if (!compatible)
        {
            if (File.Exists(combined)) File.Delete(combined);
            if (File.Exists(metadataPath)) File.Delete(metadataPath);
            return null;
        }

        long total = 0;
        foreach (var entry in entries)
        {
            long finite = 0;
            PlyPointCloudReader.ReadVertices(entry.Ply, vertex =>
            {
                if (double.IsFinite(vertex.X) && double.IsFinite(vertex.Y) && double.IsFinite(vertex.Z))
                    finite++;
            });
            total = checked(total + finite);
        }

        string temporary = combined + ".tmp";
        try
        {
            using (var writer = new StreamWriter(temporary, false, new UTF8Encoding(false)))
            {
                writer.WriteLine("ply");
                writer.WriteLine("format ascii 1.0");
                writer.WriteLine("comment Только для обзорности; excluded from engineering geodesy and DTM");
                writer.WriteLine("element vertex " + total.ToString(CultureInfo.InvariantCulture));
                writer.WriteLine("property double x");
                writer.WriteLine("property double y");
                writer.WriteLine("property double z");
                writer.WriteLine("end_header");
                foreach (var entry in entries)
                    PlyPointCloudReader.ReadVertices(entry.Ply, vertex =>
                    {
                        if (double.IsFinite(vertex.X) && double.IsFinite(vertex.Y) && double.IsFinite(vertex.Z))
                            writer.WriteLine(vertex.X.ToString("R", CultureInfo.InvariantCulture) + " " +
                                vertex.Y.ToString("R", CultureInfo.InvariantCulture) + " " +
                                vertex.Z.ToString("R", CultureInfo.InvariantCulture));
                    });
            }
            File.Move(temporary, combined, overwrite: true);
            var metadata = new
            {
                schemaVersion = 1,
                layerName = LayerName,
                displayLabel = DisplayLabel,
                coordinateStatus = entries[0].Status,
                pointCount = total,
                sourcePlyFiles = entries.Select(x => Path.GetFullPath(x.Ply)).ToArray(),
                engineeringDtmEligible = false,
                note = "Только для обзорности. Never use as engineering geodesy or DTM input.",
                createdUtc = DateTime.UtcNow
            };
            File.WriteAllText(metadataPath, JsonSerializer.Serialize(metadata,
                new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            return combined;
        }
        catch
        {
            if (File.Exists(temporary)) File.Delete(temporary);
            throw;
        }
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream));
    }
}
