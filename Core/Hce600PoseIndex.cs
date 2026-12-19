using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Core;

/// <summary>
/// Builds a task-scoped, loss-preserving diagnostic index from posFile.txt.
/// WGS84 values are retained as source diagnostics only. They are never projected
/// or substituted for the already-established local coordinates in posFile_NE.txt.
/// </summary>
public static class Hce600PoseIndex
{
    public static Hce600PoseIndexResult Build(string taskDirectory, IEnumerable<string> imagePaths, string outputCsvPath)
    {
        if (string.IsNullOrWhiteSpace(taskDirectory)) throw new ArgumentException("Task directory is required.", nameof(taskDirectory));
        if (imagePaths is null) throw new ArgumentNullException(nameof(imagePaths));
        if (string.IsNullOrWhiteSpace(outputCsvPath)) throw new ArgumentException("Output path is required.", nameof(outputCsvPath));

        var result = new Hce600PoseIndexResult();
        string posePath = Path.Combine(taskDirectory, "posFile.txt");
        if (!File.Exists(posePath))
        {
            result.Warnings.Add("posFile.txt отсутствует; GNSS/IMU camera-pose index не создан.");
            return result;
        }

        FieldPosFileParseResult parsed;
        try { parsed = FieldPosFileParser.Parse(File.ReadAllText(posePath)); }
        catch (Exception ex)
        {
            result.Errors.Add("Не удалось прочитать posFile.txt: " + ex.Message);
            return result;
        }
        result.Warnings.AddRange(parsed.Warnings);
        result.Errors.AddRange(parsed.Errors);
        result.SourceRows = parsed.Records.Count;

        var images = imagePaths.Where(File.Exists)
            .GroupBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var rowsByName = parsed.Records
            .Where(r => !string.IsNullOrWhiteSpace(r.ImageName))
            .GroupBy(r => Path.GetFileName(r.ImageName!.Trim()), StringComparer.OrdinalIgnoreCase);

        var rows = new List<(string Image, FieldPosFileRecord Pose, string Status)>();
        foreach (var group in rowsByName)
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
            bool validLatLon = pose.Latitude is >= -90 and <= 90 &&
                               pose.Longitude is >= -180 and <= 180;
            bool validAlt = pose.Altitude.HasValue && double.IsFinite(pose.Altitude.Value);
            string status = validLatLon ? (validAlt ? "WGS84_3D_CANDIDATE" : "WGS84_2D_ONLY") : "NO_VALID_WGS84";


            rows.Add((matches[0], pose, status));
            result.ImagesMatched++;
            if (validLatLon) result.ValidWgs84Positions++;
            if (validLatLon && validAlt) result.ValidWgs84Positions3D++;
            if (!validLatLon) result.ImagesWithoutValidWgs84++;
        }

        result.ImagesWithoutPose = Math.Max(0, images.Values.Sum(x => x.Count) - result.ImagesMatched - result.ImagesAmbiguous);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputCsvPath))!);
        var csv = new StringBuilder();
        csv.AppendLine("ImagePath,ImageName,Latitude_deg_WGS84,Longitude_deg_WGS84,Altitude_raw,Roll_raw,Pitch_raw,Yaw_raw,GPSWeek,ImgGPSTime,IMUGPSTime,Accuracy_raw,LatStd_raw,LonStd_raw,AltStd_raw,RotationMatrix_raw,CoordinateStatus,SourceLine");
        foreach (var item in rows.OrderBy(x => x.Image, StringComparer.OrdinalIgnoreCase))
        {
            var p = item.Pose;
            csv.AppendLine(string.Join(",", new[]
            {
                Q(item.Image), Q(Path.GetFileName(item.Image)), N(p.Latitude), N(p.Longitude), N(p.Altitude),
                N(p.Roll), N(p.Pitch), N(p.Yaw), N(p.GPSWeek), Q(p.ImgGPSTime), Q(p.IMUGPSTime),
                N(p.Accuracy), N(p.LatStd), N(p.LonStd), N(p.AltStd), Q(p.RotationMatrix),
                Q(item.Status), p.SourceLineNumber.ToString(CultureInfo.InvariantCulture)
            }));
        }
        File.WriteAllText(outputCsvPath, csv.ToString(), new UTF8Encoding(true));
        result.OutputPath = outputCsvPath;
        if (result.ImagesAmbiguous > 0)
            result.Warnings.Add($"Неоднозначные пары фото/строка posFile пропущены: {result.ImagesAmbiguous}.");
        result.Warnings.Add("WGS84 Lat/Lon/Altitude сохранены только как исходные GNSS/IMU диагностические значения; преобразования в проектную или локальную систему не выполняются.");
        result.Warnings.Add("Рабочие плановые координаты берутся только из posFile_NE.txt. Высота из posFile.txt не используется как целевая высота.");
        result.Warnings.Add("Плановые координаты ещё не переданы в COLMAP pose priors и не зарегистрировали локальные dense clouds; CSV не означает завершённую 3D-геопривязку.");
        return result;
    }

    private static string N(double? value) => value.HasValue
        ? value.Value.ToString("R", CultureInfo.InvariantCulture) : string.Empty;

    private static string Q(string? value) => "\"" + (value ?? string.Empty).Replace("\"", "\"\"") + "\"";
}

public sealed class Hce600PoseIndexResult
{
    public int SourceRows { get; set; }
    public int ImagesMatched { get; set; }
    public int ImagesMissing { get; set; }
    public int ImagesAmbiguous { get; set; }
    public int ImagesWithoutPose { get; set; }
    public int ValidWgs84Positions { get; set; }
    public int ValidWgs84Positions3D { get; set; }
    public int ImagesWithoutValidWgs84 { get; set; }
    public string OutputPath { get; set; } = string.Empty;
    public List<string> Warnings { get; } = new();
    public List<string> Errors { get; } = new();
}
