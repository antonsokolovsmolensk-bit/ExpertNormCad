using System;
using System.IO;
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
    public const string LayerName = "ОБЗОРНЫЙ_ФОН_НЕ_ДЛЯ_РАСЧЁТА";
    public const double EngineeringVerticalRmsToleranceMeters = 0.10;

    public static bool IsEngineeringEligible(int inlierControls, double horizontalRms, double verticalRms) =>
        inlierControls >= 6 &&
        double.IsFinite(horizontalRms) && horizontalRms >= 0 && horizontalRms <= 1.0 &&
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
        string target = Path.Combine(directory, $"block_{blockNumber:D4}_OVERVIEW.ply");
        string temporary = target + ".tmp";
        File.Copy(sourcePly, temporary, overwrite: true);
        File.Move(temporary, target, overwrite: true);
        var metadata = new
        {
            schemaVersion = 1,
            layerName = LayerName,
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
        return target;
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream));
    }
}
