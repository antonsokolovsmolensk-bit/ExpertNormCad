using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Core;

/// <summary>
/// Reads LandStar posFile_NE.txt as the already-established local working coordinates.
/// Easting/Northing are copied verbatim as numeric values: no CRS conversion, axis swap,
/// translation, scale, rotation, or WGS84-derived replacement is applied.
/// </summary>
public static class Hce600LocalNeIndex
{
    public static Hce600LocalNeIndexResult Build(string taskDirectory, IEnumerable<string> imagePaths, string outputCsvPath)
    {
        if (string.IsNullOrWhiteSpace(taskDirectory)) throw new ArgumentException("Task directory is required.", nameof(taskDirectory));
        if (imagePaths is null) throw new ArgumentNullException(nameof(imagePaths));
        if (string.IsNullOrWhiteSpace(outputCsvPath)) throw new ArgumentException("Output path is required.", nameof(outputCsvPath));

        var result = new Hce600LocalNeIndexResult();
        string sourcePath = Path.Combine(taskDirectory, "posFile_NE.txt");
        if (!File.Exists(sourcePath))
        {
            result.Warnings.Add("posFile_NE.txt отсутствует; готовая локальная привязка для этой задачи не найдена.");
            return result;
        }

        FieldPosNeFileParseResult parsed;
        try { parsed = FieldPosNeFileParser.Parse(File.ReadAllText(sourcePath)); }
        catch (Exception ex)
        {
            result.Errors.Add("Не удалось прочитать posFile_NE.txt: " + ex.Message);
            return result;
        }
        result.Warnings.AddRange(parsed.Warnings);
        result.Errors.AddRange(parsed.Errors);
        result.SourceRows = parsed.Records.Count;

        var images = imagePaths.Where(File.Exists)
            .GroupBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var poseGroups = parsed.Records
            .Where(r => !string.IsNullOrWhiteSpace(r.ImageName))
            .GroupBy(r => Path.GetFileName(r.ImageName!.Trim()), StringComparer.OrdinalIgnoreCase);

        var rows = new List<(string ImagePath, FieldPosNeFileRecord Pose, bool PrefixOk)>();
        foreach (var group in poseGroups)
        {
            if (!images.TryGetValue(group.Key, out var matches))
            {
                result.ImagesMissing++;
                continue;
            }
            if (matches.Count != 1 || group.Count() != 1)
            {
                result.ImagesAmbiguous++;
                continue;
            }

            var pose = group.Single();
            bool hasCoordinates = pose.Easting.HasValue && pose.Northing.HasValue;
            bool prefixOk = hasCoordinates &&
                HasPrefix(pose.Easting!.Value, "14") &&
                HasPrefix(pose.Northing!.Value, "35");
            if (prefixOk) result.ExpectedPrefixRows++;
            else if (hasCoordinates) result.PrefixMismatchRows++;

            rows.Add((matches[0], pose, prefixOk));
            result.ImagesMatched++;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputCsvPath))!);
        var csv = new StringBuilder();
        csv.AppendLine("ImagePath,ImageName,Easting_local_source,Northing_local_source,Elevation_local_source,Roll_raw,Pitch_raw,Yaw_raw,CoordinatePrefixCheck,SourceLine");
        foreach (var item in rows.OrderBy(x => x.ImagePath, StringComparer.OrdinalIgnoreCase))
        {
            var p = item.Pose;
            csv.AppendLine(string.Join(",", new[]
            {
                Q(item.ImagePath), Q(Path.GetFileName(item.ImagePath)),
                N(p.Easting), N(p.Northing), N(p.Elevation), N(p.Roll), N(p.Pitch), N(p.Yaw),
                Q(p.Easting.HasValue && p.Northing.HasValue
                    ? (item.PrefixOk ? "E_14_N_35_MATCH" : "PREFIX_MISMATCH")
                    : "MISSING_E_OR_N"),
                p.SourceLineNumber.ToString(CultureInfo.InvariantCulture)
            }));
        }
        File.WriteAllText(outputCsvPath, csv.ToString(), new UTF8Encoding(true));
        result.OutputPath = outputCsvPath;

        if (result.ImagesAmbiguous > 0)
            result.Warnings.Add($"Неоднозначные пары фото/строка posFile_NE пропущены: {result.ImagesAmbiguous}.");
        if (result.PrefixMismatchRows > 0)
            result.Warnings.Add($"Координаты E/N прочитаны без изменений, но не соответствуют контрольным началам E=14, N=35: {result.PrefixMismatchRows} строк.");
        result.Warnings.Add("Easting/Northing в CSV являются прямыми значениями posFile_NE.txt. Проверка начал E=14 и N=35 диагностическая и не изменяет координаты.");
        return result;
    }

    private static bool HasPrefix(double value, string prefix)
    {
        if (!double.IsFinite(value) || value < 0) return false;
        string integer = Math.Truncate(value).ToString("0", CultureInfo.InvariantCulture);
        return integer.StartsWith(prefix, StringComparison.Ordinal);
    }

    private static string N(double? value) => value.HasValue
        ? value.Value.ToString("R", CultureInfo.InvariantCulture) : string.Empty;

    private static string Q(string? value) => "\"" + (value ?? string.Empty).Replace("\"", "\"\"") + "\"";
}

public sealed class Hce600LocalNeIndexResult
{
    public int SourceRows { get; set; }
    public int ImagesMatched { get; set; }
    public int ImagesMissing { get; set; }
    public int ImagesAmbiguous { get; set; }
    public int ExpectedPrefixRows { get; set; }
    public int PrefixMismatchRows { get; set; }
    public string OutputPath { get; set; } = string.Empty;
    public List<string> Warnings { get; } = new();
    public List<string> Errors { get; } = new();
}
