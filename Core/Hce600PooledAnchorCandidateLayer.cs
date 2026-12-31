using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ExpertNormCAD.Core;

/// <summary>
/// Preserves internally coherent local-coordinate dense blocks that need external
/// survey anchors/benchmarks before they can be placed into the MSK-25 frame.
/// These files are never engineering DTM inputs.
/// </summary>
public static class Hce600PooledAnchorCandidateLayer
{
    public const string LayerName = "ANCHOR_CANDIDATE";
    public const string DisplayLabel = "Требует посадки на опорные точки / реперы";

    public static string Save(string pooledResultsRoot, string sourcePly, int blockNumber,
        string blockKey, int registeredCameras, int availableRtkControls,
        double meanReprojectionErrorPixels, string reason)
    {
        if (string.IsNullOrWhiteSpace(pooledResultsRoot))
            throw new ArgumentException("Pooled results root is required.", nameof(pooledResultsRoot));
        if (!File.Exists(sourcePly))
            throw new FileNotFoundException("Anchor-candidate source PLY is missing.", sourcePly);
        if (!double.IsFinite(meanReprojectionErrorPixels) || meanReprojectionErrorPixels >= 1.0)
            throw new ArgumentOutOfRangeException(nameof(meanReprojectionErrorPixels),
                "Anchor candidates require mean reprojection error below 1 pixel.");

        string directory = Path.Combine(Path.GetFullPath(pooledResultsRoot), LayerName);
        Directory.CreateDirectory(directory);
        string target = Path.Combine(directory, $"block_{blockNumber:D4}_{LayerName}.ply");
        string temporary = target + ".tmp";
        File.Copy(sourcePly, temporary, overwrite: true);
        File.Move(temporary, target, overwrite: true);
        using var stream = File.OpenRead(target);
        using var sha = SHA256.Create();
        var metadata = new
        {
            schemaVersion = 1,
            layerName = LayerName,
            displayLabel = DisplayLabel,
            blockKey,
            pointCloudPath = target,
            sourcePlyPath = Path.GetFullPath(sourcePly),
            sha256 = Convert.ToHexString(sha.ComputeHash(stream)),
            coordinateStatus = "COLMAP_LOCAL_UNREGISTERED",
            registeredCameras,
            availableRtkControls,
            meanReprojectionErrorPixels,
            reason,
            engineeringDtmEligible = false,
            requiresSurveyAnchors = true,
            note = "Требует посадки на опорные точки / реперы. Не использовать в рабочей геодезии до независимой привязки и QA.",
            createdUtc = DateTime.UtcNow
        };
        File.WriteAllText(Path.ChangeExtension(target, ".json"),
            JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
        return target;
    }
}
