using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using ExpertNormCAD.Engines;

namespace ExpertNormCAD.Core;

/// <summary>
/// Builds a task-scoped, loss-preserving HCE600 camera-pose index from posFile.txt.
/// Preserves source WGS84 values and adds horizontal MSK-25 zone 1 PRIN-VLVS coordinates.
/// Vertical datum conversion and COLMAP camera-pose adjustment are not performed here.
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

        var rows = new List<(string Image, FieldPosFileRecord Pose, string Status, double? Easting, double? Northing)>();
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
            double? msk25Easting = null;
            double? msk25Northing = null;
            if (validLatLon)
            {
                try
                {
                    // Use the project geodesy transform, not the map-display transform:
                    // manual satellite display shifts must never move survey coordinates.
                    var projected = GeoAndRasterEngine.Wgs84ToMsk25ForGeodesy(
                        pose.Latitude!.Value, pose.Longitude!.Value);
                    if (double.IsFinite(projected.CadX) && double.IsFinite(projected.CadY))
                    {
                        msk25Easting = projected.CadX;
                        msk25Northing = projected.CadY;
                        result.ProjectedMsk25Positions++;
                    }
                    else
                    {
                        result.Errors.Add($"Некорректный результат WGS84 → МСК-25 для {Path.GetFileName(matches[0])}.");
                    }
                }
                catch (Exception ex)
                {
                    result.Errors.Add($"Ошибка преобразования WGS84 → МСК-25 для {Path.GetFileName(matches[0])}: {ex.Message}");
                }
            }

            rows.Add((matches[0], pose, status, msk25Easting, msk25Northing));
            result.ImagesMatched++;
            if (validLatLon) result.ValidWgs84Positions++;
            if (validLatLon && validAlt) result.ValidWgs84Positions3D++;
            if (!validLatLon) result.ImagesWithoutValidWgs84++;
        }

        result.ImagesWithoutPose = Math.Max(0, images.Values.Sum(x => x.Count) - result.ImagesMatched - result.ImagesAmbiguous);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputCsvPath))!);
        var csv = new StringBuilder();
        csv.AppendLine("ImagePath,ImageName,Latitude_deg_WGS84,Longitude_deg_WGS84,Altitude_raw,Easting_m_MSK25_Zone1,Northing_m_MSK25_Zone1,HorizontalTransformStatus,VerticalTransformStatus,Roll_raw,Pitch_raw,Yaw_raw,GPSWeek,ImgGPSTime,IMUGPSTime,Accuracy_raw,LatStd_raw,LonStd_raw,AltStd_raw,RotationMatrix_raw,CoordinateStatus,SourceLine");
        foreach (var item in rows.OrderBy(x => x.Image, StringComparer.OrdinalIgnoreCase))
        {
            var p = item.Pose;
            csv.AppendLine(string.Join(",", new[]
            {
                Q(item.Image), Q(Path.GetFileName(item.Image)), N(p.Latitude), N(p.Longitude), N(p.Altitude),
                N(item.Easting), N(item.Northing), Q(item.Easting.HasValue && item.Northing.HasValue ? "MSK25_ZONE1_2D" : "NOT_PROJECTED"),
                Q("NOT_TRANSFORMED"), N(p.Roll), N(p.Pitch), N(p.Yaw), N(p.GPSWeek), Q(p.ImgGPSTime), Q(p.IMUGPSTime),
                N(p.Accuracy), N(p.LatStd), N(p.LonStd), N(p.AltStd), Q(p.RotationMatrix),
                Q(item.Status), p.SourceLineNumber.ToString(CultureInfo.InvariantCulture)
            }));
        }
        File.WriteAllText(outputCsvPath, csv.ToString(), new UTF8Encoding(true));
        result.OutputPath = outputCsvPath;
        if (result.ImagesAmbiguous > 0)
            result.Warnings.Add($"Неоднозначные пары фото/строка posFile пропущены: {result.ImagesAmbiguous}.");
        result.Warnings.Add("WGS84 Lat/Lon преобразованы в плановые Easting/Northing МСК-25 зона 1 профиля PRIN-VLVS через Wgs84ToMsk25ForGeodesy; исходные значения сохранены. Геодезические display-shifts подложки не применяются.");
        result.Warnings.Add("Высота Altitude сохранена как исходная; вертикальный датум/geoid и вертикальное преобразование пока не установлены и не применены. Выходные координаты МСК-25 на этом этапе являются только плановыми 2D.");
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
    public int ProjectedMsk25Positions { get; set; }
    public int ImagesWithoutValidWgs84 { get; set; }
    public string OutputPath { get; set; } = string.Empty;
    public List<string> Warnings { get; } = new();
    public List<string> Errors { get; } = new();
}
