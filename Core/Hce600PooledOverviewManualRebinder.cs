using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace ExpertNormCAD.Core;

/// <summary>
/// Explicit manual recovery of an OVERVIEW block from user-approved image-to-GCP correspondences.
/// The original overview PLY is never overwritten and the result is never auto-enrolled into engineering DTM.
/// </summary>
public static class Hce600PooledOverviewManualRebinder
{
    public sealed record Result(bool Success, string Message, string? WorkingPlyPath,
        int MatchedControls, int InlierControls, double HorizontalRms, double VerticalRms);

    public static string CreateMappingTemplate(string colmapImagesTxt, string gcpDxf, string targetCsv)
    {
        var images = Hce600ColmapGeoreference.ReadRegisteredImageNames(colmapImagesTxt);
        var points = Hce600DxfGroundPointReader.Read(gcpDxf).Points.Where(p => !p.IsCheckPoint).ToArray();
        var ids = points.Where(p => !string.IsNullOrWhiteSpace(p.Id))
            .GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1).Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(targetCsv))!);
        using var writer = new StreamWriter(targetCsv, false, new UTF8Encoding(true));
        writer.WriteLine("ImageName,PointId");
        foreach (string image in images.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string stem = Path.GetFileNameWithoutExtension(image);
            writer.WriteLine(Quote(image) + "," + (ids.Contains(stem) ? Quote(stem) : ""));
        }
        return targetCsv;
    }

    public static Result Rebind(string overviewPly, string colmapImagesTxt, string sourceImageRoot,
        string gcpDxf, string mappingCsv, string outputRoot, string blockKey)
    {
        if (!File.Exists(overviewPly)) throw new FileNotFoundException("Overview PLY is missing.", overviewPly);
        if (!File.Exists(colmapImagesTxt)) throw new FileNotFoundException("COLMAP images.txt is missing.", colmapImagesTxt);
        if (!Directory.Exists(sourceImageRoot)) throw new DirectoryNotFoundException("Source image root is missing.");
        if (!File.Exists(gcpDxf)) throw new FileNotFoundException("GCP DXF is missing.", gcpDxf);
        if (!File.Exists(mappingCsv)) throw new FileNotFoundException("Image-to-GCP mapping CSV is missing.", mappingCsv);
        if (string.IsNullOrWhiteSpace(blockKey)) throw new ArgumentException("Block key is required.", nameof(blockKey));

        var points = Hce600DxfGroundPointReader.Read(gcpDxf).Points
            .Where(p => !p.IsCheckPoint && !string.IsNullOrWhiteSpace(p.Id) && double.IsFinite(p.Easting) &&
                        double.IsFinite(p.Northing) && double.IsFinite(p.Height))
            .GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single(), StringComparer.OrdinalIgnoreCase);
        var mappings = ReadMapping(mappingCsv);
        if (mappings.Count < 6)
            return new Result(false, "Для ручной привязки требуется не менее 6 пар ImageName → PointId.", null, mappings.Count, 0, double.NaN, double.NaN);

        string root = Path.GetFullPath(sourceImageRoot);
        var sourceImages = new List<string>();
        var sidecarRows = new List<(string Image, Hce600DxfGroundPointReader.DxfPoint Point)>();
        var usedImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedPoints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mapping in mappings)
        {
            string imagePath = Path.GetFullPath(Path.Combine(root, mapping.ImageName.Replace('/', Path.DirectorySeparatorChar)));
            if (!imagePath.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase) || !File.Exists(imagePath))
            {
                string requestedBasename = Path.GetFileName(mapping.ImageName);
                var matches = Directory.GetFiles(root, requestedBasename, SearchOption.AllDirectories);
                if (matches.Length != 1)
                    return new Result(false, $"Кадр '{mapping.ImageName}' не найден однозначно в выбранной папке.", null, mappings.Count, 0, double.NaN, double.NaN);
                imagePath = matches[0];
            }
            if (!points.TryGetValue(mapping.PointId, out var point))
                return new Result(false, $"Пикет '{mapping.PointId}' отсутствует или имеет неоднозначный ID в DXF.", null, mappings.Count, 0, double.NaN, double.NaN);
            string resolvedBasename = Path.GetFileName(imagePath);
            if (!usedImages.Add(resolvedBasename) || !usedPoints.Add(point.Id))
                return new Result(false, "В таблице соответствий повторяется кадр или опорный пикет.", null, mappings.Count, 0, double.NaN, double.NaN);
            sourceImages.Add(imagePath);
            sidecarRows.Add((resolvedBasename, point));
        }

        string tempRoot = Path.Combine(Path.GetTempPath(), "Hce600ManualOverviewRebind_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var sidecar = new StringBuilder("ImgName,Northing,Easting,Elevation\n");
            foreach (var row in sidecarRows)
                sidecar.Append(Quote(row.Image)).Append(',')
                    .Append(row.Point.Northing.ToString("R", CultureInfo.InvariantCulture)).Append(',')
                    .Append(row.Point.Easting.ToString("R", CultureInfo.InvariantCulture)).Append(',')
                    .Append(row.Point.Height.ToString("R", CultureInfo.InvariantCulture)).Append('\n');
            File.WriteAllText(Path.Combine(tempRoot, "posFile_NE.txt"), sidecar.ToString(), new UTF8Encoding(false));

            string targetDir = Path.Combine(Path.GetFullPath(outputRoot), "POOLED", "WORKING_MANUAL");
            Directory.CreateDirectory(targetDir);
            string safeKey = new string(blockKey.Select(ch => char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' ? ch : '_').ToArray());
            string targetPly = Path.Combine(targetDir, safeKey + "_WORKING_MANUAL.ply");
            if (File.Exists(targetPly))
                return new Result(false, "Результат уже существует; автоматическая перезапись запрещена.", null, mappings.Count, 0, double.NaN, double.NaN);

            string report = Path.Combine(targetDir, safeKey + "_manual_rebind_report.txt");
            var fit = Hce600ColmapGeoreference.TryGeoreferenceBlock(colmapImagesTxt, sourceImages,
                tempRoot, overviewPly, targetPly, report);
            if (!fit.Success)
                return new Result(false, fit.Message, null, fit.MatchedCameraControls, fit.InlierCameraControls,
                    fit.RmsResidual, fit.RmsHeightResidual);
            if (fit.InlierCameraControls < 6 || !double.IsFinite(fit.RmsHeightResidual) ||
                fit.RmsHeightResidual > Hce600PooledOverviewLayer.EngineeringVerticalRmsToleranceMeters ||
                !double.IsFinite(fit.RmsResidual) || fit.RmsResidual > 1.0)
            {
                File.Delete(targetPly);
                return new Result(false, "Привязка рассчитана, но не прошла WORKING gate (≥6 опор, RMS H ≤ 0,10 м). Исходный OVERVIEW сохранён.", null,
                    fit.MatchedCameraControls, fit.InlierCameraControls, fit.RmsResidual, fit.RmsHeightResidual);
            }

            var metadata = new
            {
                schemaVersion = 1,
                layerName = "WORKING",
                blockKey,
                manualRebind = true,
                sourceOverviewPly = Path.GetFullPath(overviewPly),
                controlSourceDxf = Path.GetFullPath(gcpDxf),
                imageToPointMappingCsv = Path.GetFullPath(mappingCsv),
                coordinateFrame = "User-confirmed local E/N/H from GCP DXF; CRS/vertical datum remain user-declared",
                inlierCameraControls = fit.InlierCameraControls,
                matchedCameraControls = fit.MatchedCameraControls,
                horizontalRmsMeters = fit.RmsResidual,
                verticalRmsMeters = fit.RmsHeightResidual,
                engineeringDtmEligible = false,
                requiresManualDtmApproval = true,
                note = "Manual WORKING display layer only. Deliberately not registered in engineering DTM inputs; user must separately approve/add to a future DTM run.",
                createdUtc = DateTime.UtcNow
            };
            File.WriteAllText(Path.ChangeExtension(targetPly, ".json"),
                JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            return new Result(true, "Блок допривязан и сохранён в WORKING_MANUAL. Инженерный DTM автоматически не изменён.", targetPly,
                fit.MatchedCameraControls, fit.InlierCameraControls, fit.RmsResidual, fit.RmsHeightResidual);
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }
    }

    private sealed record Mapping(string ImageName, string PointId);

    private static List<Mapping> ReadMapping(string path)
    {
        var lines = File.ReadAllLines(path);
        if (lines.Length < 2) return new List<Mapping>();
        var header = lines[0].Split(',').Select(x => x.Trim().Trim('"')).ToArray();
        int imageIndex = Array.FindIndex(header, x => x.Equals("ImageName", StringComparison.OrdinalIgnoreCase));
        int pointIndex = Array.FindIndex(header, x => x.Equals("PointId", StringComparison.OrdinalIgnoreCase));
        if (imageIndex < 0 || pointIndex < 0) throw new InvalidDataException("Mapping CSV must contain ImageName,PointId columns.");
        var result = new List<Mapping>();
        foreach (string line in lines.Skip(1))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            string[] values = line.Split(',');
            if (imageIndex >= values.Length || pointIndex >= values.Length) continue;
            string image = values[imageIndex].Trim().Trim('"');
            string point = values[pointIndex].Trim().Trim('"');
            if (image.Length > 0 && point.Length > 0) result.Add(new Mapping(image, point));
        }
        return result;
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
}
