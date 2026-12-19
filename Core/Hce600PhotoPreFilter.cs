using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using OpenCvSharp;

namespace ExpertNormCAD.Core;

/// <summary>
/// Conservative, read-only pre-filter. It removes a frame only when its camera centre
/// is within one metre of the last retained frame AND a tiny perceptual hash is almost
/// identical. Missing/ambiguous poses and unreadable images are always retained.
/// </summary>
public static class Hce600PhotoPreFilter
{
    public const string AlgorithmVersion = "pose-1-en-unit-ahash8x8-hamming2-v1";
    private const double MaxCameraDistanceCoordinateUnits = 1.0;
    private const int MaxHashDistance = 2;

    public static Hce600PhotoPreFilterResult Filter(
        string taskDirectory,
        IReadOnlyList<string> imagePaths,
        string reportCsvPath,
        CancellationToken cancellationToken = default,
        Action<string>? progress = null)
    {
        if (imagePaths is null) throw new ArgumentNullException(nameof(imagePaths));
        var result = new Hce600PhotoPreFilterResult { InputCount = imagePaths.Count };
        result.SelectedImages.AddRange(imagePaths);

        string posePath = Path.Combine(taskDirectory, "posFile_NE.txt");
        if (!File.Exists(posePath))
        {
            result.Notes.Add("posFile_NE.txt отсутствует: фильтрация по положению не выполнялась; все кадры сохранены.");
            WriteReport(reportCsvPath, imagePaths, null, null);
            result.ReportPath = reportCsvPath;
            return result;
        }

        FieldPosNeFileParseResult parsed;
        try { parsed = FieldPosNeFileParser.Parse(File.ReadAllText(posePath)); }
        catch (Exception ex)
        {
            result.Notes.Add("Не удалось прочитать posFile_NE.txt: " + ex.Message + "; все кадры сохранены.");
            WriteReport(reportCsvPath, imagePaths, null, null);
            result.ReportPath = reportCsvPath;
            return result;
        }

        var poseGroups = parsed.Records
            .Where(p => !string.IsNullOrWhiteSpace(p.ImageName))
            .GroupBy(p => Path.GetFileName(p.ImageName!.Trim()), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count() == 1 ? g.Single() : null, StringComparer.OrdinalIgnoreCase);
        var sourceNameCounts = imagePaths.GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var selected = new List<string>(imagePaths.Count);
        var decisions = new Dictionary<string, (string Status, string Reason, double? Distance, string? ComparedTo)>(StringComparer.OrdinalIgnoreCase);
        string? lastKeptPath = null;
        FieldPosNeFileRecord? lastKeptPose = null;
        ulong? lastKeptHash = null;
        int examinedCandidates = 0;
        int processedImages = 0;

        foreach (string imagePath in imagePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            processedImages++;
            if (processedImages % 250 == 0)
                progress?.Invoke($"просмотрено {processedImages}/{imagePaths.Count}; исключено {result.ExcludedImages.Count}");
            string fileName = Path.GetFileName(imagePath);
            poseGroups.TryGetValue(fileName, out var pose);
            if (!sourceNameCounts.TryGetValue(fileName, out int sourceNameCount) || sourceNameCount != 1 ||
                pose is null || !pose.Easting.HasValue || !pose.Northing.HasValue)
            {
                selected.Add(imagePath);
                decisions[imagePath] = ("KEEP", "Нет однозначной пары фото/E/N; безопасный пропуск фильтра", null, null);
                lastKeptPath = imagePath;
                lastKeptPose = pose;
                lastKeptHash = null;
                continue;
            }

            double? distance = lastKeptPose is not null && lastKeptPose.Easting.HasValue && lastKeptPose.Northing.HasValue
                ? Math.Sqrt(Math.Pow(pose.Easting.Value - lastKeptPose.Easting!.Value, 2) +
                            Math.Pow(pose.Northing.Value - lastKeptPose.Northing!.Value, 2))
                : null;

            if (lastKeptPath is not null && distance.HasValue && distance.Value <= MaxCameraDistanceCoordinateUnits)
            {
                examinedCandidates++;
                ulong? currentHash = TryComputeAverageHash(imagePath);
                if (currentHash.HasValue)
                {
                    lastKeptHash ??= TryComputeAverageHash(lastKeptPath);
                    if (lastKeptHash.HasValue)
                    {
                        int hashDistance = BitOperations.PopCount(currentHash.Value ^ lastKeptHash.Value);
                        if (hashDistance <= MaxHashDistance)
                        {
                            result.ExcludedImages.Add(imagePath);
                            decisions[imagePath] = ("EXCLUDE",
                                $"Камера смещена на {distance.Value:F3} ед. E/N; perceptual hash отличается на {hashDistance}/64 бит",
                                distance, lastKeptPath);
                            continue;
                        }
                    }
                }
                // Failed/ambiguous image comparison is not grounds for exclusion.
                selected.Add(imagePath);
                decisions[imagePath] = ("KEEP", "Пара близка по координатам, но визуальное дублирование не доказано", distance, lastKeptPath);
                lastKeptPath = imagePath;
                lastKeptPose = pose;
                lastKeptHash = null;
                continue;
            }

            selected.Add(imagePath);
            decisions[imagePath] = ("KEEP", distance.HasValue
                ? $"Смещение камеры {distance.Value:F3} ед. E/N превышает порог либо нет кандидата"
                : "Нет предыдущей достоверной позиции камеры", distance, lastKeptPath);
            lastKeptPath = imagePath;
            lastKeptPose = pose;
            lastKeptHash = null;
        }

        result.SelectedImages.Clear();
        result.SelectedImages.AddRange(selected);
        result.InputCount = imagePaths.Count;
        result.ExcludedCount = result.ExcludedImages.Count;
        result.CandidatePairsCompared = examinedCandidates;
        result.Notes.Add($"Фильтр {AlgorithmVersion}: исключено {result.ExcludedCount} из {result.InputCount}; проверено близких пар {examinedCandidates}.");
        result.Notes.Add("Направление взгляда не вычисляется из Roll/Pitch/Yaw: их единицы и конвенция для этого набора не подтверждены. Почти одинаковое направление проверяется косвенно по визуальному hash; при сомнении кадр сохраняется.");

        WriteReport(reportCsvPath, imagePaths, decisions, poseGroups);
        result.ReportPath = reportCsvPath;
        progress?.Invoke(result.Notes[0]);
        return result;
    }

    private static ulong? TryComputeAverageHash(string path)
    {
        try
        {
            using var gray = Cv2.ImRead(path, ImreadModes.ReducedGrayscale8);
            if (gray.Empty()) return null;
            using var tiny = new Mat();
            Cv2.Resize(gray, tiny, new Size(8, 8), 0, 0, InterpolationFlags.Area);
            int sum = 0;
            var values = new byte[64];
            for (int y = 0; y < 8; y++)
                for (int x = 0; x < 8; x++)
                {
                    byte value = tiny.At<byte>(y, x);
                    values[y * 8 + x] = value;
                    sum += value;
                }
            int average = sum / 64;
            ulong hash = 0;
            for (int i = 0; i < values.Length; i++)
                if (values[i] >= average) hash |= 1UL << i;
            return hash;
        }
        catch { return null; }
    }

    private static void WriteReport(
        string path,
        IReadOnlyList<string> images,
        IReadOnlyDictionary<string, (string Status, string Reason, double? Distance, string? ComparedTo)>? decisions,
        IReadOnlyDictionary<string, FieldPosNeFileRecord?>? poses)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var csv = new StringBuilder();
        csv.AppendLine("ImagePath,Decision,Reason,DistanceToComparedCamera_EN_units,ComparedTo");
        foreach (string image in images)
        {
            var decision = decisions is not null && decisions.TryGetValue(image, out var d)
                ? d : ("KEEP", "Фильтрация не применялась", (double?)null, (string?)null);
            csv.AppendLine(string.Join(",", new[]
            {
                Q(image), Q(decision.Item1), Q(decision.Item2),
                decision.Item3?.ToString("R", System.Globalization.CultureInfo.InvariantCulture) ?? "",
                Q(decision.Item4)
            }));
        }
        File.WriteAllText(path, csv.ToString(), new UTF8Encoding(true));
    }

    private static string Q(string? value) => "\"" + (value ?? string.Empty).Replace("\"", "\"\"") + "\"";
}

public sealed class Hce600PhotoPreFilterResult
{
    public List<string> SelectedImages { get; } = new();
    public List<string> ExcludedImages { get; } = new();
    public List<string> Notes { get; } = new();
    public int InputCount { get; set; }
    public int ExcludedCount { get; set; }
    public int CandidatePairsCompared { get; set; }
    public string ReportPath { get; set; } = string.Empty;
}
