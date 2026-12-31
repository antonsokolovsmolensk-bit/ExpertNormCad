using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace ExpertNormCAD.Core;

/// <summary>Null-safe camera-zoned product save stage shared by pooled runs and regression tests.</summary>
public static class Hce600PooledBlockProductSaver
{
    public static Hce600PooledZoneSplitter.Result SaveCameraZonedProducts(
        string? georeferencedPly,
        int number,
        string? blockKey,
        Hce600GeoreferenceResult? georeference,
        bool contributesSurface,
        IReadOnlyCollection<string>? primaryColmapNames,
        IReadOnlyList<Hce600RtkCameraResidualRow>? rejectedResidualRows,
        string resultsRoot,
        string outputRoot,
        IReadOnlyList<Hce600PooledZoneSplitter.PrimaryOwnerCamera>? globalPrimaryOwners,
        CancellationToken token,
        Hce600CameraAccuracyOptions cameraAccuracyOptions,
        Action<string, int> addBlockSurfaceProducts,
        Action<string> addReport)
    {
        if (georeference is null)
            throw new InvalidDataException("C# Sim3 georeference result is null; camera-zoned products cannot be saved.");
        if (string.IsNullOrWhiteSpace(georeferencedPly) || !File.Exists(georeferencedPly))
            throw new FileNotFoundException("Геопривязанное плотное облако для зонального сохранения не найдено.", georeferencedPly);
        if (string.IsNullOrWhiteSpace(blockKey))
            throw new InvalidDataException("Block key is required for camera-zoned product save.");
        if (string.IsNullOrWhiteSpace(resultsRoot) || string.IsNullOrWhiteSpace(outputRoot))
            throw new InvalidDataException("Object results roots are required for camera-zoned product save.");
        if (cameraAccuracyOptions is null)
            throw new InvalidDataException("Camera accuracy options are required for camera-zoned product save.");
        if (addBlockSurfaceProducts is null || addReport is null)
            throw new InvalidDataException("Camera-zoned product callbacks are required.");

        static string NormalizeColmapName(string value) =>
            (value ?? string.Empty).Replace('\\', '/').TrimStart('/');

        var safePrimaryColmapNames = primaryColmapNames ?? Array.Empty<string>();
        var primaryNameSet = safePrimaryColmapNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(NormalizeColmapName)
            .SelectMany(x => new[] { x, Path.GetFileName(x) })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var zoningResidualRows = rejectedResidualRows ?? Array.Empty<Hce600RtkCameraResidualRow>();
        var primaryAccuracy = (georeference.CameraAccuracy ?? Array.Empty<Hce600CameraAccuracy>())
            .Where(camera => camera is not null &&
                (primaryNameSet.Count == 0 ||
                 primaryNameSet.Contains(NormalizeColmapName(camera.ImagePath)) ||
                 primaryNameSet.Contains(Path.GetFileName(NormalizeColmapName(camera.ImagePath)))))
            .ToArray();

        // The direct C# Sim3 result can carry its per-camera residual report separately
        // while CameraAccuracy is absent. Rehydrate PASS/WARN camera centres from that report.
        if (primaryAccuracy.Length == 0 && zoningResidualRows.Count > 0)
        {
            primaryAccuracy = zoningResidualRows
                .Where(row => row is not null &&
                    (row.Status == "PASS" || row.Status == "WARN") &&
                    row.CameraX.HasValue && row.CameraY.HasValue && row.CameraZ.HasValue &&
                    (primaryNameSet.Count == 0 ||
                     primaryNameSet.Contains(NormalizeColmapName(row.ImageName)) ||
                     primaryNameSet.Contains(Path.GetFileName(NormalizeColmapName(row.ImageName)))))
                .Select(row => new Hce600CameraAccuracy(row.ImageName,
                    row.CameraX!.Value, row.CameraY!.Value, row.CameraZ!.Value,
                    row.PlanResidualMeters ?? double.MaxValue,
                    row.HeightResidualMeters ?? double.MaxValue,
                    true, true, row.Status == "WARN"))
                .ToArray();
        }

        var rejectedPrimaryAccuracy = zoningResidualRows
            .Where(row => row is not null && row.Status == "REJECT" && row.CameraX.HasValue && row.CameraY.HasValue &&
                row.CameraZ.HasValue &&
                (primaryNameSet.Count == 0 ||
                 primaryNameSet.Contains(NormalizeColmapName(row.ImageName)) ||
                 primaryNameSet.Contains(Path.GetFileName(NormalizeColmapName(row.ImageName)))))
            .Select(row => new Hce600CameraAccuracy(row.ImageName,
                row.CameraX!.Value, row.CameraY!.Value, row.CameraZ!.Value,
                row.PlanResidualMeters ?? double.MaxValue,
                row.HeightResidualMeters ?? double.MaxValue,
                false, false, false))
            .ToArray();
        var zoningCameras = primaryAccuracy.Concat(rejectedPrimaryAccuracy).ToArray();
        if (zoningCameras.Length == 0)
            throw new InvalidDataException("No registered Primary or rejected RTK camera centres are available for surface ownership in block " + blockKey + ".");

        // RTK is a rigid block-registration control, not a point-ownership mask.
        // Preserve the complete stitched dense cloud; individual REJECT cameras must
        // never carve the road surface out of an otherwise accepted block.
        string workingDirectory = Path.Combine(resultsRoot, "WORKING", $"block_{number:D4}");
        Directory.CreateDirectory(workingDirectory);
        string workingPly = Path.Combine(workingDirectory, "scene_dense_georef.ply");
        File.Copy(georeferencedPly, workingPly, overwrite: true);
        long pointCount = PlyPointCloudReader.Load(workingPly, maximumDisplayPoints: 1).VertexCount;
        string overviewPly = Path.Combine(resultsRoot, "OVERVIEW", $"block_{number:D4}_OVERVIEW.ply");
        var split = new Hce600PooledZoneSplitter.Result(workingPly, overviewPly, pointCount, 0);
        if (pointCount > 0 && contributesSurface)
            addBlockSurfaceProducts(workingPly, number);
        string catalogRoot = Hce600ReadyPlyCatalog.ResolveObjectResultsRoot(outputRoot);
        Hce600ReadyPlyCatalog.PublishBlockProducts(catalogRoot, number, pointCount > 0 ? workingPly : null, null, null);
        File.WriteAllText(Path.ChangeExtension(workingPly, ".json"),
            System.Text.Json.JsonSerializer.Serialize(new
            {
                blockKey,
                layerName = "WORKING",
                displayLabel = "Цельный сшитый блок, единая Sim3-посадка МСК-25",
                pointCount,
                engineeringDtmEligible = contributesSurface && pointCount > 0,
                planPassToleranceMeters = georeference.PlanToleranceMeters,
                heightPassToleranceMeters = georeference.HeightToleranceMeters,
                planRejectAboveMeters = georeference.PlanRejectToleranceMeters,
                heightRejectAboveMeters = georeference.HeightRejectToleranceMeters,
                passCameraCount = primaryAccuracy.Count(camera => camera.WithinEngineeringTolerance && !camera.Borderline),
                warningCameraCount = primaryAccuracy.Count(camera => camera.Borderline),
                rejectCameraCount = rejectedPrimaryAccuracy.Length,
                rejectedCameraPolicy = "REJECT affects RTK QA only; no dense points or road surface are removed",
                geometryPolicy = "whole stitched block transformed once by one rigid Sim3",
                createdUtc = DateTime.UtcNow
            }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
        addReport($"  Цельный блок сохранён без RTK-зонирования: WORKING={pointCount:N0}; PASS={primaryAccuracy.Count(camera => camera.WithinEngineeringTolerance && !camera.Borderline)}; WARN={primaryAccuracy.Count(camera => camera.Borderline)}; REJECT={rejectedPrimaryAccuracy.Length}. RTK REJECT не вырезает точки облака.");
        return split;
    }
}
