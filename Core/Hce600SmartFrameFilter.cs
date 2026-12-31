using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using OpenCvSharp;

namespace ExpertNormCAD.Core;

/// <summary>
/// Conservative four-stage HCE600 pooled intake filter. Source images and posFile_NE.txt
/// are read-only; rejected images are omitted only from the current pooled calculation.
/// Coordinates remain local E/N/H and are never transformed.
/// </summary>
public static class Hce600SmartFrameFilter
{
    public const string AlgorithmVersion = "hce600-smart-prefilter-v1";
    public sealed record Options(
        bool Enabled = false,
        double DuplicateStepMeters = 0.45,
        double DuplicateYawDegrees = 10.0,
        double MaxPoleTiltDegrees = 25.0,
        double MinLaplacianVariance = 18.0,
        double MinMeanLuminance = 7.0,
        double MaxMeanLuminance = 248.0,
        double MaxClippedPixelFraction = 0.90,
        double GnssPlanSpikeMeters = 1.5,
        double GnssNeighborBridgeMeters = 1.5)
    {
        public void Validate()
        {
            if (DuplicateStepMeters <= 0 || DuplicateStepMeters > 5 ||
                DuplicateYawDegrees <= 0 || DuplicateYawDegrees > 90 ||
                MaxPoleTiltDegrees <= 0 || MaxPoleTiltDegrees > 60 ||
                MinLaplacianVariance < 0 || MinMeanLuminance < 0 ||
                MaxMeanLuminance > 255 || MinMeanLuminance >= MaxMeanLuminance ||
                MaxClippedPixelFraction <= 0 || MaxClippedPixelFraction > 1 ||
                GnssPlanSpikeMeters <= 0 || GnssNeighborBridgeMeters <= 0)
                throw new ArgumentOutOfRangeException(nameof(Options), "Недопустимые пороги предварительной фильтрации HCE600.");
        }
    }

    public sealed record Exclusion(string ImagePath, string Reason, string Details);
    private sealed record ImageQuality(double LaplacianVariance, double MeanLuminance, double ClippedFraction);

    public static Hce600SmartFrameFilterResult Filter(
        string taskDirectory,
        IReadOnlyList<string> imagePaths,
        string reportCsvPath,
        Options? options = null,
        CancellationToken cancellationToken = default,
        Action<string>? progress = null,
        int minimumAcceptedCount = 0)
    {
        ArgumentNullException.ThrowIfNull(imagePaths);
        var settings = options ?? new Options();
        settings.Validate();
        var timer = Stopwatch.StartNew();
        var result = new Hce600SmartFrameFilterResult { InputCount = imagePaths.Count, AlgorithmVersion = AlgorithmVersion };
        string sidecar = Path.Combine(taskDirectory, "posFile_NE.txt");
        FieldPosNeFileParseResult? parsed = null;
        if (File.Exists(sidecar))
        {
            try { parsed = FieldPosNeFileParser.Parse(File.ReadAllText(sidecar)); }
            catch (Exception ex) { result.Notes.Add("Не удалось прочитать posFile_NE.txt: " + ex.Message); }
        }
        else result.Notes.Add("posFile_NE.txt отсутствует; позиционные проверки пропущены, кадры без позы сохраняются.");

        var poseGroups = (parsed?.Records ?? new List<FieldPosNeFileRecord>())
            .Where(p => !string.IsNullOrWhiteSpace(p.ImageName))
            .GroupBy(p => Path.GetFileName(p.ImageName!.Trim()), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count() == 1 ? g.Single() : null, StringComparer.OrdinalIgnoreCase);
        var nameCounts = imagePaths.GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var poses = new FieldPosNeFileRecord?[imagePaths.Count];
        for (int i = 0; i < imagePaths.Count; i++)
        {
            string name = Path.GetFileName(imagePaths[i]);
            if (nameCounts[name] == 1 && poseGroups.TryGetValue(name, out var pose))
                poses[i] = pose;
        }

        FieldPosNeFileRecord? lastAcceptedPose = null;
        string? lastAcceptedPath = null;
        int processed = 0;
        for (int i = 0; i < imagePaths.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = imagePaths[i];
            string? reason = null;
            string details = string.Empty;
            ImageQuality? quality = null;
            FieldPosNeFileRecord? pose = poses[i];

            if (!settings.Enabled)
            {
                if (!File.Exists(path) || !IsReadableImage(path))
                {
                    reason = "invalid_jpg";
                    details = "Файл отсутствует или не декодируется как изображение.";
                }
                else if (pose is null || !pose.Easting.HasValue || !pose.Northing.HasValue ||
                         !pose.Elevation.HasValue || !double.IsFinite(pose.Easting.Value) ||
                         !double.IsFinite(pose.Northing.Value) || !double.IsFinite(pose.Elevation.Value) ||
                         (pose.Easting.Value == 0 && pose.Northing.Value == 0 && pose.Elevation.Value == 0))
                {
                    reason = "invalid_coordinates";
                    details = "Нет конечных ненулевых E/N/H для кадра.";
                }
            }

            if (settings.Enabled && pose is not null)
            {
                if (!string.IsNullOrWhiteSpace(pose.SolutionStatus) && IsExplicitlyNonFixed(pose.SolutionStatus))
                {
                    reason = "gnss_non_fixed";
                    details = "GNSS status=" + pose.SolutionStatus + "; для точного WORKING допускается только Fixed.";
                }
                else if (IsIsolatedGnssSpike(i, poses, settings, out string spikeDetails))
                {
                    reason = "gnss_spike";
                    details = spikeDetails;
                }
                else if ((pose.Roll.HasValue && Math.Abs(pose.Roll.Value) > settings.MaxPoleTiltDegrees) ||
                         (pose.Pitch.HasValue && Math.Abs(pose.Pitch.Value) > settings.MaxPoleTiltDegrees))
                {
                    reason = "pole_tilt";
                    details = $"Roll={Fmt(pose.Roll)}°; Pitch={Fmt(pose.Pitch)}°; предел={settings.MaxPoleTiltDegrees:F1}°.";
                }
                else if (lastAcceptedPose is not null && pose.Easting.HasValue && pose.Northing.HasValue &&
                         lastAcceptedPose.Easting.HasValue && lastAcceptedPose.Northing.HasValue &&
                         pose.Yaw.HasValue && lastAcceptedPose.Yaw.HasValue)
                {
                    double distance = DistanceEn(pose, lastAcceptedPose);
                    double yaw = YawDelta(pose.Yaw.Value, lastAcceptedPose.Yaw.Value);
                    if (distance < settings.DuplicateStepMeters && yaw < settings.DuplicateYawDegrees)
                    {
                        reason = "duplicate_stationary";
                        details = $"ΔEN={distance:F3} м < {settings.DuplicateStepMeters:F2} м; ΔYaw={yaw:F2}° < {settings.DuplicateYawDegrees:F1}°; предыдущий принятый кадр={Path.GetFileName(lastAcceptedPath)}.";
                    }
                }
            }

            if (settings.Enabled && reason is null)
            {
                quality = TryMeasureQuality(path);
                if (quality is not null)
                {
                    if (quality.MeanLuminance < settings.MinMeanLuminance ||
                        quality.MeanLuminance > settings.MaxMeanLuminance ||
                        quality.ClippedFraction > settings.MaxClippedPixelFraction)
                    {
                        reason = "exposure";
                        details = $"Средняя яркость={quality.MeanLuminance:F1}/255; клиппинг={quality.ClippedFraction:P1}.";
                    }
                    else if (quality.LaplacianVariance < settings.MinLaplacianVariance)
                    {
                        reason = "blur";
                        details = $"Дисперсия Лапласиана={quality.LaplacianVariance:F2} < {settings.MinLaplacianVariance:F2}.";
                    }
                }
                else result.UnreadableImageCount++;
            }

            if (reason is not null)
            {
                result.ExcludedImages.Add(path);
                result.Exclusions.Add(new Exclusion(path, reason, details));
                IncrementReason(result, reason);
            }
            else
            {
                result.SelectedImages.Add(path);
                // Only a frame that survives every stage becomes the reference for the next
                // stationary-duplicate comparison. Missing poses break the comparison chain.
                lastAcceptedPose = pose;
                lastAcceptedPath = path;
            }

            processed++;
            if (processed % 250 == 0)
                progress?.Invoke($"HCE600 prefilter: {processed}/{imagePaths.Count}; принято {result.SelectedImages.Count}; исключено {result.ExcludedImages.Count}.");
        }

        if (!settings.Enabled)
            result.Notes.Add("Строгая фильтрация отключена; сохранены все декодируемые кадры с конечными ненулевыми E/N/H.");
        if (settings.Enabled && minimumAcceptedCount > 0 &&
            imagePaths.Count >= minimumAcceptedCount &&
            result.SelectedImages.Count < minimumAcceptedCount)
        {
            // Retry once with softer thresholds before restoring exclusions to preserve the minimum tie graph.
            string temporaryCsv = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(reportCsvPath))!,
                Path.GetFileNameWithoutExtension(reportCsvPath) + ".relaxed.tmp.csv");
            var relaxed = settings with
            {
                DuplicateStepMeters = Math.Max(0.05, settings.DuplicateStepMeters * 0.5),
                DuplicateYawDegrees = Math.Max(1.0, settings.DuplicateYawDegrees * 0.8),
                MaxPoleTiltDegrees = Math.Min(60.0, settings.MaxPoleTiltDegrees + 10.0),
                MinLaplacianVariance = settings.MinLaplacianVariance * 0.5,
                MinMeanLuminance = Math.Max(0.0, settings.MinMeanLuminance - 2.0),
                MaxMeanLuminance = Math.Min(255.0, settings.MaxMeanLuminance + 2.0),
                MaxClippedPixelFraction = Math.Min(1.0, settings.MaxClippedPixelFraction + 0.05)
            };
            var retry = Filter(taskDirectory, imagePaths, temporaryCsv, relaxed,
                cancellationToken, progress, minimumAcceptedCount: 0);
            try
            {
                if (retry.SelectedImages.Count > result.SelectedImages.Count)
                {
                    result.SelectedImages.Clear();
                    result.SelectedImages.AddRange(retry.SelectedImages);
                    result.ExcludedImages.Clear();
                    result.ExcludedImages.AddRange(retry.ExcludedImages);
                    result.Exclusions.Clear();
                    result.Exclusions.AddRange(retry.Exclusions);
                    result.ExcludedByReason.Clear();
                    foreach (var reason in retry.ExcludedByReason)
                        result.ExcludedByReason[reason.Key] = reason.Value;
                    result.UnreadableImageCount = retry.UnreadableImageCount;
                    result.Notes.Add($"Для сохранения связности блока применён ослабленный повторный проход: ΔEN={relaxed.DuplicateStepMeters:F2} м; ΔYaw={relaxed.DuplicateYawDegrees:F1}°; наклон={relaxed.MaxPoleTiltDegrees:F1}°; blur threshold={relaxed.MinLaplacianVariance:F1}.");
                }
            }
            finally
            {
                foreach (string temp in new[] { temporaryCsv, Path.ChangeExtension(temporaryCsv, ".json"), Path.ChangeExtension(temporaryCsv, ".txt") })
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            }

            if (result.SelectedImages.Count < minimumAcceptedCount)
            {
                string[] restoreOrder = { "duplicate_stationary", "blur", "exposure", "pole_tilt", "gnss_spike", "gnss_non_fixed" };
                foreach (string reason in restoreOrder)
                {
                    foreach (var exclusion in result.Exclusions.Where(x => x.Reason == reason).ToArray())
                    {
                        if (result.SelectedImages.Count >= minimumAcceptedCount) break;
                        result.Exclusions.Remove(exclusion);
                        result.ExcludedImages.Remove(exclusion.ImagePath);
                        result.SelectedImages.Add(exclusion.ImagePath);
                        if (result.ExcludedByReason.TryGetValue(reason, out int count))
                        {
                            if (count <= 1) result.ExcludedByReason.Remove(reason);
                            else result.ExcludedByReason[reason] = count - 1;
                        }
                        result.Notes.Add($"Минимальный порог связности {minimumAcceptedCount} кадров: кадр возвращён в расчёт как исключение низшего приоритета ({reason}): {exclusion.ImagePath}");
                    }
                    if (result.SelectedImages.Count >= minimumAcceptedCount) break;
                }
                var selectedSet = new HashSet<string>(result.SelectedImages, StringComparer.OrdinalIgnoreCase);
                result.SelectedImages.Clear();
                result.SelectedImages.AddRange(imagePaths.Where(selectedSet.Contains));
                result.Notes.Add($"Применён защитный минимум кадров: {result.SelectedImages.Count}/{minimumAcceptedCount}. Исходные фото не удалялись.");
            }
        }

        result.ExcludedCount = result.ExcludedImages.Count;
        result.ElapsedMilliseconds = timer.ElapsedMilliseconds;
        result.Notes.Add($"Фильтр {AlgorithmVersion}: вход={result.InputCount}; принято={result.SelectedImages.Count}; исключено={result.ExcludedCount}; время={result.ElapsedMilliseconds} мс.");
        result.Notes.Add("ΔYaw вычисляется по кратчайшей дуге в градусах; поворот на месте ≥ заданного порога сохраняется. Roll/Pitch читаются только из явно именованных столбцов.");
        result.Notes.Add("Явные FLOAT/DGPS/SINGLE/INVALID GNSS статусы исключаются; неизвестные коды статуса не интерпретируются и сохраняются.");
        result.Notes.Add("GNSS-плановый выброс определяется только как изолированный скачок: соседние позиции близки, а текущая точка заметно отклоняется от их середины. При недостатке данных кадр сохраняется.");

        WriteReports(reportCsvPath, imagePaths, poses, result, settings);
        result.ReportCsvPath = reportCsvPath;
        result.ReportJsonPath = Path.ChangeExtension(reportCsvPath, ".json");
        result.ReportTextPath = Path.ChangeExtension(reportCsvPath, ".txt");
        progress?.Invoke(result.Notes[0]);
        return result;
    }

    private static void IncrementReason(Hce600SmartFrameFilterResult result, string reason)
    {
        result.ExcludedByReason.TryGetValue(reason, out int count);
        result.ExcludedByReason[reason] = count + 1;
    }

    private static bool IsExplicitlyNonFixed(string status)
    {
        string normalized = new string(status.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        return normalized.Contains("FLOAT") || normalized.Contains("DGPS") ||
            normalized.Contains("SINGLE") || normalized.Contains("INVALID") ||
            normalized.Contains("UNFIX") || normalized.Contains("NOFIX") ||
            normalized.Contains("AUTONOMOUS") || normalized.Contains("STANDALONE");
    }

    private static bool IsIsolatedGnssSpike(int index, IReadOnlyList<FieldPosNeFileRecord?> poses,
        Options options, out string details)
    {
        details = string.Empty;
        if (index <= 0 || index >= poses.Count - 1) return false;
        var current = poses[index];
        var before = poses[index - 1];
        var after = poses[index + 1];
        if (!HasEn(before) || !HasEn(current) || !HasEn(after) ||
            !before!.Elevation.HasValue || !current!.Elevation.HasValue || !after!.Elevation.HasValue)
            return false;
        double bridge = DistanceEn(before, after);
        if (bridge > options.GnssNeighborBridgeMeters) return false;
        double midpointE = (before.Easting!.Value + after.Easting!.Value) * 0.5;
        double midpointN = (before.Northing!.Value + after.Northing!.Value) * 0.5;
        double planDeviation = Math.Sqrt(Math.Pow(current.Easting!.Value - midpointE, 2) +
                                         Math.Pow(current.Northing!.Value - midpointN, 2));
        double heightDeviation = Math.Abs(current.Elevation.Value -
            (before.Elevation.Value + after.Elevation.Value) * 0.5);
        if (heightDeviation <= 0.30 && planDeviation <= options.GnssPlanSpikeMeters) return false;
        details = $"Изолированный GNSS-скачок: отклонение от середины соседей ΔEN={planDeviation:F3} м; ΔH={heightDeviation:F3} м; расстояние соседей={bridge:F3} м.";
        return true;
    }

    private static bool HasEn(FieldPosNeFileRecord? p) =>
        p is not null && p.Easting.HasValue && p.Northing.HasValue &&
        double.IsFinite(p.Easting.Value) && double.IsFinite(p.Northing.Value);

    private static double DistanceEn(FieldPosNeFileRecord a, FieldPosNeFileRecord b) =>
        Math.Sqrt(Math.Pow(a.Easting!.Value - b.Easting!.Value, 2) +
                  Math.Pow(a.Northing!.Value - b.Northing!.Value, 2));

    private static double YawDelta(double a, double b)
    {
        double delta = Math.Abs(a - b) % 360.0;
        return Math.Min(delta, 360.0 - delta);
    }

    private static bool IsReadableImage(string path)
    {
        try
        {
            using var image = Cv2.ImRead(path, ImreadModes.ReducedGrayscale8);
            return !image.Empty();
        }
        catch { return false; }
    }

    private static ImageQuality? TryMeasureQuality(string path)
    {
        try
        {
            using var gray = Cv2.ImRead(path, ImreadModes.ReducedGrayscale8);
            if (gray.Empty()) return null;
            using var small = new Mat();
            Cv2.Resize(gray, small, new Size(320, 240), 0, 0, InterpolationFlags.Area);
            using var laplacian = new Mat();
            Cv2.Laplacian(small, laplacian, MatType.CV_64F);
            Cv2.MeanStdDev(laplacian, out _, out var deviation);
            double variance = deviation.Val0 * deviation.Val0;
            Cv2.MeanStdDev(small, out var mean, out _);
            double meanLuminance = mean.Val0;
            using var darkMask = new Mat();
            using var brightMask = new Mat();
            Cv2.InRange(small, new Scalar(0), new Scalar(4), darkMask);
            Cv2.InRange(small, new Scalar(251), new Scalar(255), brightMask);
            double clipped = (Cv2.CountNonZero(darkMask) + Cv2.CountNonZero(brightMask)) /
                (double)(small.Rows * small.Cols);
            if (!double.IsFinite(variance) || !double.IsFinite(meanLuminance) || !double.IsFinite(clipped))
                return null;
            return new ImageQuality(variance, meanLuminance, clipped);
        }
        catch { return null; }
    }

    private static void WriteReports(string csvPath, IReadOnlyList<string> images,
        IReadOnlyList<FieldPosNeFileRecord?> poses, Hce600SmartFrameFilterResult result, Options options)
    {
        string full = Path.GetFullPath(csvPath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var byPath = result.Exclusions.ToDictionary(x => x.ImagePath, StringComparer.OrdinalIgnoreCase);
        var csv = new StringBuilder();
        csv.AppendLine("ImagePath,Decision,Reason,Details,Northing,Easting,Elevation,Roll,Pitch,Yaw,SolutionStatus");
        for (int imageIndex = 0; imageIndex < images.Count; imageIndex++)
        {
            string image = images[imageIndex];
            byPath.TryGetValue(image, out var exclusion);
            var pose = poses[imageIndex];
            csv.AppendLine(string.Join(",", new[]
            {
                Q(image), Q(exclusion is null ? "KEEP" : "EXCLUDE"), Q(exclusion?.Reason), Q(exclusion?.Details),
                N(pose?.Northing), N(pose?.Easting), N(pose?.Elevation), N(pose?.Roll), N(pose?.Pitch), N(pose?.Yaw), Q(pose?.SolutionStatus)
            }));
        }
        File.WriteAllText(csvPath, csv.ToString(), new UTF8Encoding(true));
        var payload = new
        {
            algorithmVersion = result.AlgorithmVersion,
            options,
            inputCount = result.InputCount,
            acceptedCount = result.SelectedImages.Count,
            excludedCount = result.ExcludedCount,
            excludedByReason = result.ExcludedByReason,
            unreadableImageCount = result.UnreadableImageCount,
            elapsedMilliseconds = result.ElapsedMilliseconds,
            excludedFiles = result.Exclusions,
            minimumAcceptedFloorApplied = result.Notes.Any(n => n.Contains("защитный минимум кадров", StringComparison.OrdinalIgnoreCase)),
            notes = result.Notes
        };
        File.WriteAllText(Path.ChangeExtension(csvPath, ".json"),
            JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        var text = new StringBuilder();
        text.AppendLine("HCE600 SMART FRAME PREFILTER");
        text.AppendLine($"Input: {result.InputCount}; accepted: {result.SelectedImages.Count}; excluded: {result.ExcludedCount}; elapsed: {result.ElapsedMilliseconds} ms.");
        foreach (string note in result.Notes.Where(n => n.Contains("ослабленный повторный проход", StringComparison.OrdinalIgnoreCase) || n.Contains("защитный минимум кадров", StringComparison.OrdinalIgnoreCase)))
            text.AppendLine("MINIMUM-FRAME POLICY: " + note);
        foreach (var item in result.ExcludedByReason.OrderBy(x => x.Key, StringComparer.Ordinal))
            text.AppendLine($"{ReasonLabel(item.Key)}: {item.Value}");
        text.AppendLine($"Unreadable images (retained): {result.UnreadableImageCount}");
        foreach (var exclusion in result.Exclusions)
            text.AppendLine($"EXCLUDE [{exclusion.Reason}] {exclusion.ImagePath} — {exclusion.Details}");
        foreach (string note in result.Notes) text.AppendLine("NOTE " + note);
        File.WriteAllText(Path.ChangeExtension(csvPath, ".txt"), text.ToString(), new UTF8Encoding(false));
    }

    private static string ReasonLabel(string reason) => reason switch
    {
        "duplicate_stationary" => "Дубли на стоянке",
        "pole_tilt" => "Критический наклон вешки",
        "gnss_non_fixed" => "GNSS-решение не Fixed",
        "gnss_spike" => "Изолированный скачок GNSS",
        "blur" => "Смазанные кадры",
        "exposure" => "Недодержка/пересвет",
        _ => reason
    };

    private static string N(double? value) => value?.ToString("R", CultureInfo.InvariantCulture) ?? string.Empty;
    private static string Fmt(double? value) => value?.ToString("F2", CultureInfo.InvariantCulture) ?? "n/a";
    private static string Q(string? value) => "\"" + (value ?? string.Empty).Replace("\"", "\"\"") + "\"";
}

public sealed class Hce600SmartFrameFilterResult
{
    public string AlgorithmVersion { get; set; } = string.Empty;
    public List<string> SelectedImages { get; } = new();
    public List<string> ExcludedImages { get; } = new();
    public List<Hce600SmartFrameFilter.Exclusion> Exclusions { get; } = new();
    public Dictionary<string, int> ExcludedByReason { get; } = new(StringComparer.Ordinal);
    public List<string> Notes { get; } = new();
    public int InputCount { get; set; }
    public int ExcludedCount { get; set; }
    public int UnreadableImageCount { get; set; }
    public long ElapsedMilliseconds { get; set; }
    public string ReportCsvPath { get; set; } = string.Empty;
    public string ReportJsonPath { get; set; } = string.Empty;
    public string ReportTextPath { get; set; } = string.Empty;
}
