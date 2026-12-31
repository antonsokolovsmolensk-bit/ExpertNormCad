using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ExpertNormCAD.Core;

public sealed record Hce600RtkCameraResidualRow(
    string ImageName,
    string FrameKey,
    double? Easting,
    double? Northing,
    double? Elevation,
    double? ResidualMeters,
    string Status,
    bool ExcludeCandidate,
    double? PlanResidualMeters = null,
    double? HeightResidualMeters = null,
    double? CameraX = null,
    double? CameraY = null,
    double? CameraZ = null);

public sealed record Hce600RtkCameraResidualReport(
    int RegisteredCameras,
    int WithRtk,
    int Accepted,
    int WarningKept,
    int ExclusionCandidates,
    int WithoutRtk,
    IReadOnlyList<Hce600RtkCameraResidualRow> Rows);

public sealed record Hce600SparseModelIntegrity(
    bool IsValid,
    int FullCameraCount,
    int FilteredCameraCount,
    int MinimumCameraCount,
    int ValidPointCount,
    long TrackObservations,
    int LargestComponentCameras,
    double LargestComponentShare,
    int IsolatedCameras,
    double CoverageRatio,
    IReadOnlyList<string> Failures,
    double RmsPlanMeters = double.NaN,
    double RmsHeightMeters = double.NaN,
    int RmsCameraCount = 0,
    bool CentimetreConnectedAcceptance = false);

/// <summary>
/// RTK residual classification and integrity checks for the immutable aligned model
/// and its disposable OpenMVS derivative.
/// </summary>
public static class Hce600PooledSparseModelQa
{
    public const double PlanPassThresholdMeters = 0.05;
    public const double HeightPassThresholdMeters = 0.08;
    public const double PlanRejectThresholdMeters = 0.10;
    public const double HeightRejectThresholdMeters = 0.10;
    public const double MinimumLargestComponentShare = 0.90;
    public const double MinimumCoverageRatio = 0.70;

    public static string ClassifyResidual(double planResidualMeters, double heightResidualMeters)
    {
        if (!double.IsFinite(planResidualMeters) || planResidualMeters < 0 ||
            !double.IsFinite(heightResidualMeters) || heightResidualMeters < 0)
            throw new ArgumentOutOfRangeException(nameof(planResidualMeters));
        if (planResidualMeters <= PlanPassThresholdMeters &&
            heightResidualMeters <= HeightPassThresholdMeters) return "PASS";
        if (planResidualMeters <= PlanRejectThresholdMeters &&
            heightResidualMeters <= HeightRejectThresholdMeters) return "WARN_KEEP";
        return "REJECT";
    }

    // Compatibility overload: a scalar residual is interpreted as planimetric error.
    public static string ClassifyResidual(double residualMeters) =>
        ClassifyResidual(residualMeters, 0);

    public static Hce600RtkCameraResidualReport BuildResidualReport(
        IReadOnlyList<Hce600ColmapCameraCenter> cameras,
        Hce600PooledFrameNamespace frameNamespace,
        IReadOnlyDictionary<string, Hce600PooledFrameNamespace.LocalControl> controls)
    {
        ArgumentNullException.ThrowIfNull(cameras);
        ArgumentNullException.ThrowIfNull(frameNamespace);
        ArgumentNullException.ThrowIfNull(controls);
        var rows = new List<Hce600RtkCameraResidualRow>(cameras.Count);
        foreach (var camera in cameras)
        {
            if (!frameNamespace.TryResolveColmapName(camera.ImageName, out var binding) ||
                !controls.TryGetValue(binding.FrameKey, out var control) ||
                control.Easting is not double east || control.Northing is not double north ||
                control.Elevation is not double height ||
                !double.IsFinite(east) || !double.IsFinite(north) || !double.IsFinite(height))
            {
                rows.Add(new Hce600RtkCameraResidualRow(camera.ImageName,
                    frameNamespace.TryResolveColmapName(camera.ImageName, out var unresolvedBinding)
                        ? unresolvedBinding.FrameKey : string.Empty,
                    null, null, null, null, "NO_RTK_KEEP", false,
                    null, null, camera.X, camera.Y, camera.Z));
                continue;
            }

            double dx = camera.X - east;
            double dy = camera.Y - north;
            double dz = camera.Z - height;
            double planResidual = Math.Sqrt(dx * dx + dy * dy);
            double heightResidual = Math.Abs(dz);
            double residual = Math.Sqrt(planResidual * planResidual + heightResidual * heightResidual);
            string status = ClassifyResidual(planResidual, heightResidual);
            rows.Add(new Hce600RtkCameraResidualRow(camera.ImageName, binding.FrameKey,
                east, north, height, residual, status, status == "REJECT",
                planResidual, heightResidual, camera.X, camera.Y, camera.Z));
        }

        return new Hce600RtkCameraResidualReport(
            cameras.Count,
            rows.Count(x => x.ResidualMeters.HasValue),
            rows.Count(x => x.Status == "PASS"),
            rows.Count(x => x.Status == "WARN_KEEP"),
            rows.Count(x => x.ExcludeCandidate),
            rows.Count(x => x.Status == "NO_RTK_KEEP"),
            rows);
    }

    public static void WriteResidualReports(
        Hce600RtkCameraResidualReport report,
        string csvPath,
        string jsonPath,
        string imageNamesToRemovePath)
    {
        ArgumentNullException.ThrowIfNull(report);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(csvPath))!);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(jsonPath))!);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(imageNamesToRemovePath))!);
        var csv = new StringBuilder("ImageName,FrameKey,Easting,Northing,Elevation,CameraX,CameraY,CameraZ,Residual_3D_m,Residual_Plan_m,Residual_Height_m,Status,ExcludeCandidate\r\n");
        foreach (var row in report.Rows)
        {
            csv.Append(Csv(row.ImageName)).Append(',')
                .Append(Csv(row.FrameKey)).Append(',')
                .Append(Number(row.Easting)).Append(',')
                .Append(Number(row.Northing)).Append(',')
                .Append(Number(row.Elevation)).Append(',')
                .Append(Number(row.CameraX)).Append(',')
                .Append(Number(row.CameraY)).Append(',')
                .Append(Number(row.CameraZ)).Append(',')
                .Append(Number(row.ResidualMeters)).Append(',')
                .Append(Number(row.PlanResidualMeters)).Append(',')
                .Append(Number(row.HeightResidualMeters)).Append(',')
                .Append(row.Status).Append(',')
                .Append(row.ExcludeCandidate ? "1" : "0").Append("\r\n");
        }
        File.WriteAllText(csvPath, csv.ToString(), new UTF8Encoding(true));
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(new
        {
            schema = "HCE600_POOLED_RTK_CAMERA_RESIDUALS_V2",
            generatedUtc = DateTime.UtcNow,
            thresholdsMeters = new
            {
                planPassAtOrBelow = PlanPassThresholdMeters,
                heightPassAtOrBelow = HeightPassThresholdMeters,
                planWarnAtOrBelow = PlanRejectThresholdMeters,
                heightWarnAtOrBelow = HeightRejectThresholdMeters,
                rejectAboveEitherAxisLimit = true
            },
            policy = "PASS: plan <= 0.05 m and height <= 0.08 m. WARN_KEEP: plan <= 0.10 m and height <= 0.10 m when PASS is not met; retain in WORKING with an explicit warning. REJECT: plan > 0.10 m or height > 0.10 m; remove only from the derivative OpenMVS model through the C# binary sparse-model filter. Missing RTK is not an outlier and remains available for anchor review.",
            summary = new { report.RegisteredCameras, report.WithRtk, report.Accepted, report.WarningKept, report.ExclusionCandidates, report.WithoutRtk },
            cameras = report.Rows
        }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        File.WriteAllLines(imageNamesToRemovePath,
            report.Rows.Where(x => x.ExcludeCandidate).Select(x => x.ImageName),
            new UTF8Encoding(false));
    }

    public const double DenseRebuildCoreRejectRatio = 0.10;
    public const int DenseRebuildMinimumCoreRejects = 2;

    public static int CountRejectedCoreCameras(Hce600RtkCameraResidualReport report,
        IReadOnlyCollection<string> primaryFrameKeys)
    {
        var core = new HashSet<string>(primaryFrameKeys, StringComparer.OrdinalIgnoreCase);
        return report.Rows.Count(row => row.ExcludeCandidate && core.Contains(row.FrameKey));
    }

    public static bool ShouldRebuildDenseForRejectedCoreCameras(
        Hce600RtkCameraResidualReport report, IReadOnlyCollection<string> primaryFrameKeys)
    {
        var core = new HashSet<string>(primaryFrameKeys, StringComparer.OrdinalIgnoreCase);
        int registeredCore = report.Rows.Count(row => core.Contains(row.FrameKey) &&
            (row.Status == "PASS" || row.Status == "WARN_KEEP" || row.Status == "REJECT"));
        int rejectedCore = CountRejectedCoreCameras(report, primaryFrameKeys);
        int threshold = Math.Max(DenseRebuildMinimumCoreRejects,
            (int)Math.Ceiling(registeredCore * DenseRebuildCoreRejectRatio));
        return rejectedCore >= threshold;
    }

    public static Hce600SparseModelIntegrity EvaluateFilteredModel(
        string fullImagesTxt,
        string fullPoints3DTxt,
        string filteredImagesTxt,
        string filteredPoints3DTxt,
        Hce600RtkCameraResidualReport? residualReport = null)
    {
        var full = ReadModel(fullImagesTxt, fullPoints3DTxt);
        var filtered = ReadModel(filteredImagesTxt, filteredPoints3DTxt);
        int minimumCameras = Math.Max(6, (int)Math.Ceiling(full.Images.Count * 0.50));
        int largest = filtered.Components.Count == 0 ? 0 : filtered.Components.Max(x => x);
        double largestShare = filtered.Images.Count == 0 ? 0 : largest / (double)filtered.Images.Count;
        double fullCoverage = Coverage(full.Images.Values);
        double filteredCoverage = Coverage(filtered.Images.Values);
        double coverageRatio = fullCoverage > 1e-6 ? filteredCoverage / fullCoverage : 0;
        var rtkRows = residualReport?.Rows.Where(row =>
            (row.Status == "PASS" || row.Status == "WARN_KEEP") &&
            row.PlanResidualMeters is double plan && double.IsFinite(plan) && plan >= 0 &&
            row.HeightResidualMeters is double height && double.IsFinite(height) && height >= 0).ToArray()
            ?? Array.Empty<Hce600RtkCameraResidualRow>();
        double rmsPlan = rtkRows.Length == 0 ? double.NaN : Math.Sqrt(rtkRows.Average(row => row.PlanResidualMeters!.Value * row.PlanResidualMeters!.Value));
        double rmsHeight = rtkRows.Length == 0 ? double.NaN : Math.Sqrt(rtkRows.Average(row => row.HeightResidualMeters!.Value * row.HeightResidualMeters!.Value));
        bool trackIntegrity = filtered.ValidPointCount > 0 && filtered.TrackObservations >= filtered.Images.Count * 2L;
        bool centimetreConnectedAcceptance = filtered.Images.Count >= 50 && largest >= 50 && largest == filtered.Images.Count &&
            filtered.IsolatedCameras == 0 && trackIntegrity && rtkRows.Length >= 50 &&
            double.IsFinite(rmsPlan) && rmsPlan <= PlanRejectThresholdMeters &&
            double.IsFinite(rmsHeight) && rmsHeight <= HeightRejectThresholdMeters;
        var failures = new List<string>();
        if (filtered.Images.Count < minimumCameras && !centimetreConnectedAcceptance)
            failures.Add($"registered cameras {filtered.Images.Count} < minimum {minimumCameras}; centimetre-connected acceptance={centimetreConnectedAcceptance}");
        if (filtered.ValidPointCount == 0)
            failures.Add("filtered model contains no 3D points with at least two observations");
        if (filtered.TrackObservations < filtered.Images.Count * 2L)
            failures.Add($"track observations {filtered.TrackObservations} < {filtered.Images.Count * 2L}");
        if (largestShare < MinimumLargestComponentShare || filtered.IsolatedCameras > 0)
            failures.Add($"connectivity failed: largest component {largest}/{filtered.Images.Count} ({largestShare:P1}), isolated cameras={filtered.IsolatedCameras}");
        if (coverageRatio < MinimumCoverageRatio && !centimetreConnectedAcceptance)
            failures.Add($"spatial coverage ratio {coverageRatio:P1} < {MinimumCoverageRatio:P0}");
        return new Hce600SparseModelIntegrity(failures.Count == 0,
            full.Images.Count, filtered.Images.Count, minimumCameras,
            filtered.ValidPointCount, filtered.TrackObservations,
            largest, largestShare, filtered.IsolatedCameras, coverageRatio, failures,
            rmsPlan, rmsHeight, rtkRows.Length, centimetreConnectedAcceptance);
    }

    public static string ComputeAlignmentInputSignature(string sourceModelDirectory, string referencesPath)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string name in new[] { "cameras.bin", "images.bin", "points3D.bin" })
        {
            string path = Path.Combine(sourceModelDirectory, name);
            if (!File.Exists(path)) throw new FileNotFoundException("Sparse source model is incomplete.", path);
            AppendFile(hash, path);
        }
        AppendFile(hash, referencesPath);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private sealed record ParsedModel(Dictionary<int, (double X, double Y, double Z)> Images,
        int ValidPointCount, long TrackObservations, List<int> Components, int IsolatedCameras);

    private static ParsedModel ReadModel(string imagesPath, string pointsPath)
    {
        var images = new Dictionary<int, (double X, double Y, double Z)>();
        string[] imageLines = File.ReadAllLines(imagesPath);
        for (int lineIndex = 0; lineIndex < imageLines.Length; lineIndex++)
        {
            string line = imageLines[lineIndex].Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
            string[] p = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length < 10 || !int.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int id) ||
                !TryDouble(p[1], out double qw) || !TryDouble(p[2], out double qx) ||
                !TryDouble(p[3], out double qy) || !TryDouble(p[4], out double qz) ||
                !TryDouble(p[5], out double tx) || !TryDouble(p[6], out double ty) || !TryDouble(p[7], out double tz))
                continue;
            double[,] r =
            {
                { 1 - 2*qy*qy - 2*qz*qz, 2*qx*qy - 2*qz*qw, 2*qx*qz + 2*qy*qw },
                { 2*qx*qy + 2*qz*qw, 1 - 2*qx*qx - 2*qz*qz, 2*qy*qz - 2*qx*qw },
                { 2*qx*qz - 2*qy*qw, 2*qy*qz + 2*qx*qw, 1 - 2*qx*qx - 2*qy*qy }
            };
            var center = (X: -(r[0,0] * tx + r[1,0] * ty + r[2,0] * tz),
                Y: -(r[0,1] * tx + r[1,1] * ty + r[2,1] * tz),
                Z: -(r[0,2] * tx + r[1,2] * ty + r[2,2] * tz));
            images[id] = center;
            if (lineIndex + 1 < imageLines.Length) lineIndex++; // skip the 2D observations line
        }

        var parent = images.Keys.ToDictionary(id => id, id => id);
        var degree = images.Keys.ToDictionary(id => id, _ => 0);
        int validPoints = 0;
        long observations = 0;
        foreach (string raw in File.ReadLines(pointsPath))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
            string[] p = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length < 10 || (p.Length - 8) % 2 != 0) continue;
            var track = new List<int>();
            for (int i = 8; i + 1 < p.Length; i += 2)
                if (int.TryParse(p[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int imageId) &&
                    parent.ContainsKey(imageId)) track.Add(imageId);
            if (track.Count < 2) continue;
            validPoints++;
            observations += track.Count;
            int first = track[0];
            foreach (int imageId in track.Skip(1))
            {
                Union(parent, first, imageId);
                degree[first]++;
                degree[imageId]++;
            }
        }
        var components = images.Keys.GroupBy(id => Find(parent, id)).Select(g => g.Count()).ToList();
        int isolated = degree.Values.Count(value => value == 0);
        return new ParsedModel(images, validPoints, observations, components, isolated);
    }

    private static double Coverage(IEnumerable<(double X, double Y, double Z)> points)
    {
        var values = points.ToArray();
        if (values.Length < 2) return 0;
        double dx = values.Max(x => x.X) - values.Min(x => x.X);
        double dy = values.Max(x => x.Y) - values.Min(x => x.Y);
        double dz = values.Max(x => x.Z) - values.Min(x => x.Z);
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    private static int Find(Dictionary<int, int> parent, int value)
    {
        int p = parent[value];
        if (p != value) parent[value] = Find(parent, p);
        return parent[value];
    }

    private static void Union(Dictionary<int, int> parent, int a, int b)
    {
        int ra = Find(parent, a), rb = Find(parent, b);
        if (ra != rb) parent[rb] = ra;
    }

    private static void AppendFile(IncrementalHash hash, string path)
    {
        using var stream = File.OpenRead(path);
        byte[] buffer = new byte[1024 * 1024];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            hash.AppendData(buffer, 0, read);
    }

    private static bool TryDouble(string value, out double result) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result) && double.IsFinite(result);

    private static string Number(double? value) =>
        value?.ToString("R", CultureInfo.InvariantCulture) ?? string.Empty;

    private static string Csv(string value) => "\"" + (value ?? string.Empty).Replace("\"", "\"\"") + "\"";
}
