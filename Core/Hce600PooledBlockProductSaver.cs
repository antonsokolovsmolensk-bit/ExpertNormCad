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

        string workingDirectory = Path.Combine(resultsRoot, "WORKING", $"block_{number:D4}");
        Directory.CreateDirectory(workingDirectory);
        string workingPly = Path.Combine(workingDirectory, "scene_dense_georef.ply");
        string overviewPly = Path.Combine(resultsRoot, "OVERVIEW", $"block_{number:D4}_OVERVIEW.ply");
        var split = Hce600PooledZoneSplitter.Split(georeferencedPly, workingPly, overviewPly,
            zoningCameras, token, cameraAccuracyOptions.GuardRadiusMeters,
            globalPrimaryOwners, blockKey, cameraAccuracyOptions.GroundCorridorRadiusMeters);
        if (split.WorkingPoints > 0 && contributesSurface)
            addBlockSurfaceProducts(split.WorkingPath, number);
        string? overviewProductPath = null;
        if (split.OverviewPoints > 0)
            overviewProductPath = Hce600PooledOverviewLayer.Save(resultsRoot, split.OverviewPath, number, blockKey,
                "Точки отнесены к зонам камер, не прошедших индивидуальные допуски 1:500.",
                "LOCAL_ENH_CAMERA_ZONED_OVERVIEW", georeference.InlierCameraControls,
                georeference.RmsResidual, georeference.RmsHeightResidual);
        string catalogRoot = Hce600ReadyPlyCatalog.ResolveObjectResultsRoot(outputRoot);
        Hce600ReadyPlyCatalog.PublishBlockProducts(catalogRoot, number,
            split.WorkingPoints > 0 ? split.WorkingPath : null, null, overviewProductPath);
        File.WriteAllText(Path.ChangeExtension(workingPly, ".json"),
            System.Text.Json.JsonSerializer.Serialize(new
            {
                blockKey,
                layerName = "WORKING",
                displayLabel = "В геодезических допусках МСК-25",
                pointCount = split.WorkingPoints,
                engineeringDtmEligible = contributesSurface && split.WorkingPoints > 0,
                planPassToleranceMeters = georeference.PlanToleranceMeters,
                heightPassToleranceMeters = georeference.HeightToleranceMeters,
                planRejectAboveMeters = georeference.PlanRejectToleranceMeters,
                heightRejectAboveMeters = georeference.HeightRejectToleranceMeters,
                passCameraCount = primaryAccuracy.Count(camera => camera.WithinEngineeringTolerance && !camera.Borderline),
                warningCameraCount = primaryAccuracy.Count(camera => camera.Borderline),
                rejectCameraCount = rejectedPrimaryAccuracy.Length,
                rejectedCameraGuardRadiusMeters = cameraAccuracyOptions.GuardRadiusMeters,
                groundCorridorRadiusMeters = cameraAccuracyOptions.GroundCorridorRadiusMeters,
                warningPolicy = "WARN cameras remain in WORKING and must be reviewed in rtk_camera_residuals.csv/.json",
                cameraAssignment = "nearest registered camera centre in project E/N; OpenMVS does not expose per-point source-camera provenance",
                createdUtc = DateTime.UtcNow
            }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
        addReport($"  Зональное разделение: WORKING={split.WorkingPoints:N0}; OVERVIEW_ONLY={split.OverviewPoints:N0}; PASS={primaryAccuracy.Count(camera => camera.WithinEngineeringTolerance && !camera.Borderline)}; WARN kept in WORKING={primaryAccuracy.Count(camera => camera.Borderline)}; REJECT cameras guarded={rejectedPrimaryAccuracy.Length}; PASS thresholds ΔEN≤{georeference.PlanToleranceMeters:F3} м, |ΔH|≤{georeference.HeightToleranceMeters:F3} м; reject above ΔEN>{georeference.PlanRejectToleranceMeters:F3} м or |ΔH|>{georeference.HeightRejectToleranceMeters:F3} м.");
        return split;
    }
}
