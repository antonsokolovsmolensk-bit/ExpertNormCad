using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;
using System.Windows.Media;

namespace ExpertNormCAD.Core;

/// <summary>
/// Read-only inventory of Media photographs. It never promotes an image into a
/// reconstruction task: spatial verification is a separate, explicit stage.
/// </summary>
public static class Hce600MediaAudit
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".tif", ".tiff", ".bmp" };

    public sealed record Item(string RelativePath, long SizeBytes, string Sha256,
        int? Width, int? Height, string CameraMake, string CameraModel,
        string DateTimeOriginal, string OffsetTimeOriginal, string DateTimeDigitized,
        string GpsLatitude, string GpsLatitudeRef, string GpsLongitude, string GpsLongitudeRef,
        string GpsAltitude, string GpsImageDirection,
        string XmpCreateDate, string XmpGpsLatitude, string XmpGpsLongitude,
        string IptcDateCreated, string IptcTimeCreated,
        string MaskRelativePath, int RedOverlayCandidatePixels, bool RedOverlayDetected,
        string Status, string Note);

    public sealed record Result(int FileCount, int AuditPending, int MetadataOnly,
        int SpatiallyVerified, int RejectedOrAmbiguous, string CsvPath, string JsonPath,
        IReadOnlyList<Item> Items);

    public static Result Run(string mediaRoot, string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        var items = new List<Item>();
        if (Directory.Exists(mediaRoot))
        {
            var pending = new Stack<string>();
            pending.Push(Path.GetFullPath(mediaRoot));
            while (pending.Count > 0)
            {
                string directory = pending.Pop();
                string[] files;
                string[] directories;
                try
                {
                    files = Directory.GetFiles(directory);
                    directories = Directory.GetDirectories(directory);
                }
                catch { continue; }

                foreach (string child in directories)
                {
                    try
                    {
                        if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                            pending.Push(child);
                    }
                    catch { }
                }

                foreach (string file in files.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    if (!Extensions.Contains(Path.GetExtension(file))) continue;
                    try
                    {
                        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                        items.Add(Inspect(mediaRoot, file, outputDirectory));
                    }
                    catch (Exception ex)
                    {
                        string relative = Path.GetRelativePath(mediaRoot, file);
                        items.Add(new Item(relative, SafeLength(file), SafeHash(file), null, null,
                            "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", "", 0, false, "REJECTED/AMBIGUOUS",
                            "Не удалось безопасно прочитать файл: " + ex.GetType().Name + ": " + ex.Message));
                    }
                }
            }
        }

        string csvPath = Path.Combine(outputDirectory, "HCE600_MEDIA_AUDIT.csv");
        string jsonPath = Path.Combine(outputDirectory, "HCE600_MEDIA_AUDIT.json");
        var csv = new StringBuilder();
        csv.AppendLine("RelativePath,SizeBytes,SHA256,Width,Height,CameraMake,CameraModel,DateTimeOriginal,OffsetTimeOriginal,DateTimeDigitized,GpsLatitude,GpsLatitudeRef,GpsLongitude,GpsLongitudeRef,GpsAltitude,GpsImageDirection,XmpCreateDate,XmpGpsLatitude,XmpGpsLongitude,IptcDateCreated,IptcTimeCreated,MaskRelativePath,RedOverlayCandidatePixels,RedOverlayDetected,Status,Note");
        foreach (var item in items.OrderBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase))
            csv.AppendLine(string.Join(",", new[] { item.RelativePath, item.SizeBytes.ToString(CultureInfo.InvariantCulture),
                item.Sha256, S(item.Width), S(item.Height), item.CameraMake, item.CameraModel,
                item.DateTimeOriginal, item.OffsetTimeOriginal, item.DateTimeDigitized,
                item.GpsLatitude, item.GpsLatitudeRef, item.GpsLongitude, item.GpsLongitudeRef,
                item.GpsAltitude, item.GpsImageDirection, item.XmpCreateDate,
                item.XmpGpsLatitude, item.XmpGpsLongitude, item.IptcDateCreated, item.IptcTimeCreated,
                item.MaskRelativePath,
                item.RedOverlayCandidatePixels.ToString(CultureInfo.InvariantCulture),
                item.RedOverlayDetected ? "1" : "0", item.Status, item.Note }.Select(Q)));
        File.WriteAllText(csvPath, csv.ToString(), new UTF8Encoding(true));
        var result = new Result(items.Count, items.Count(x => x.Status == "AUDIT_PENDING"),
            items.Count(x => x.Status == "METADATA_ONLY"), 0,
            items.Count(x => x.Status == "REJECTED/AMBIGUOUS"), csvPath, jsonPath, items);
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(new
        {
            schema = "HCE600_MEDIA_AUDIT_V1",
            generatedUtc = DateTime.UtcNow,
            sourceRoot = Path.GetFullPath(mediaRoot),
            sourceFilesAreReadOnly = true,
            spatialVerificationImplemented = false,
            ocrOverlayReviewImplemented = false,
            redOverlayMaskGenerationImplemented = true,
            redOverlayMaskAlgorithm = "red-dominance-pixel-candidate-with-3px-dilation-v1",
            colmapMaskConvention = "white=eligible-for-features; black=excluded-overlay-region",
            masksAreHeuristicAndRequireVisualValidation = true,
            onlySpatiallyVerifiedMayEnterScene = true,
            summary = new { result.FileCount, result.AuditPending, result.MetadataOnly,
                result.SpatiallyVerified, result.RejectedOrAmbiguous },
            items = result.Items
        }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        return result;
    }

    private static Item Inspect(string root, string path, string outputDirectory)
    {
        var info = new FileInfo(path);
        string hash;
        using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            hash = Convert.ToHexString(SHA256.HashData(input));

        int? width = null, height = null;
        string make = "", model = "", date = "", offsetTime = "", digitized = "";
        string lat = "", latRef = "", lon = "", lonRef = "", altitude = "", direction = "";
        string xmpDate = "", xmpLat = "", xmpLon = "", iptcDate = "", iptcTime = "";
        string maskRelative = "";
        int redPixels = 0;
        bool redDetected = false;
        string note = "Оригинал не изменялся. OCR и пространственная проверка ещё не выполнены.";
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if (decoder.Frames.Count > 0)
            {
                var frame = decoder.Frames[0];
                width = frame.PixelWidth;
                height = frame.PixelHeight;
                var bgra = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                int stride = checked(bgra.PixelWidth * 4);
                byte[] pixels = new byte[checked(stride * bgra.PixelHeight)];
                bgra.CopyPixels(pixels, stride, 0);
                byte[] allowedMask = BuildRedOverlayMask(pixels, bgra.PixelWidth, bgra.PixelHeight, stride, out redPixels);
                redDetected = redPixels > 0;
                string maskRoot = Path.Combine(outputDirectory, "MASKS");
                string relativeImagePath = Path.GetRelativePath(root, path);
// COLMAP requires the original filename plus ".png" (e.g. frame.jpg.png).
// Keep the full relative path to avoid collisions between same-stem formats.
string maskPath = Path.Combine(maskRoot, relativeImagePath + ".png");
                Directory.CreateDirectory(Path.GetDirectoryName(maskPath)!);
                SaveMask(allowedMask, bgra.PixelWidth, bgra.PixelHeight, maskPath);
                maskRelative = Path.GetRelativePath(outputDirectory, maskPath);
                if (redDetected)
                    note += $" Обнаружено {redPixels} красных пикселей-кандидатов; область исключена из маски с защитным расширением 3 px. Это эвристика, требует визуальной проверки; OCR не выполнен.";
                if (frame.Metadata is BitmapMetadata metadata)
                {
                    make = Read(metadata, "/app1/ifd/{ushort=271}");
                    model = Read(metadata, "/app1/ifd/{ushort=272}");
                    date = First(Read(metadata, "/app1/ifd/exif/{ushort=36867}"),
                        Read(metadata, "/app1/ifd/{ushort=306}"));
                    offsetTime = Read(metadata, "/app1/ifd/exif/{ushort=36881}");
                    digitized = Read(metadata, "/app1/ifd/exif/{ushort=36868}");
                    lat = Read(metadata, "/app1/ifd/gps/{ushort=2}");
                    latRef = Read(metadata, "/app1/ifd/gps/{ushort=1}");
                    lon = Read(metadata, "/app1/ifd/gps/{ushort=4}");
                    lonRef = Read(metadata, "/app1/ifd/gps/{ushort=3}");
                    altitude = Read(metadata, "/app1/ifd/gps/{ushort=6}");
                    direction = Read(metadata, "/app1/ifd/gps/{ushort=17}");
                    xmpDate = First(Read(metadata, "/xmp/{wstr=xmp:CreateDate}"),
                        Read(metadata, "/xmp/{wstr=photoshop:DateCreated}"));
                    xmpLat = Read(metadata, "/xmp/{wstr=exif:GPSLatitude}");
                    xmpLon = Read(metadata, "/xmp/{wstr=exif:GPSLongitude}");
                    iptcDate = Read(metadata, "/app13/irb/8bimiptc/iptc/DateCreated");
                    iptcTime = Read(metadata, "/app13/irb/8bimiptc/iptc/TimeCreated");
                }
            }
        }
        catch (Exception ex) { note += " Метаданные изображения: " + ex.GetType().Name + ": " + ex.Message; }

        bool hasMetadata = !string.IsNullOrWhiteSpace(make) || !string.IsNullOrWhiteSpace(model) ||
            !string.IsNullOrWhiteSpace(date) || !string.IsNullOrWhiteSpace(digitized) ||
            !string.IsNullOrWhiteSpace(lat) || !string.IsNullOrWhiteSpace(lon) ||
            !string.IsNullOrWhiteSpace(xmpDate) || !string.IsNullOrWhiteSpace(iptcDate);
        string status = hasMetadata ? "METADATA_ONLY" : "AUDIT_PENDING";
        if (!string.IsNullOrWhiteSpace(lat) ^ !string.IsNullOrWhiteSpace(lon))
            note += " GPS неполон; координаты не считаются подтверждённой привязкой.";
        return new Item(Path.GetRelativePath(root, path), info.Length, hash, width, height,
            make, model, date, offsetTime, digitized, lat, latRef, lon, lonRef, altitude, direction,
            xmpDate, xmpLat, xmpLon, iptcDate, iptcTime,
            maskRelative, redPixels, redDetected, status, note);
    }

    // COLMAP ImageReader masks use non-zero pixels as eligible; zero pixels are excluded.
    // The mask is a derived artifact. The source photograph is never modified.
    private static byte[] BuildRedOverlayMask(byte[] bgra, int width, int height, int stride, out int redCandidatePixels)
    {
        var excluded = new bool[checked(width * height)];
        redCandidatePixels = 0;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int p = y * stride + x * 4;
            int b = bgra[p], g = bgra[p + 1], r = bgra[p + 2], a = bgra[p + 3];
            if (a < 32 || r < 105 || r < g * 1.35 + 18 || r < b * 1.25 + 14) continue;
            excluded[y * width + x] = true;
            redCandidatePixels++;
        }
        var mask = new byte[checked(width * height)];
        Array.Fill(mask, (byte)255);
        if (redCandidatePixels == 0) return mask;
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            if (!excluded[y * width + x]) continue;
            int y0 = Math.Max(0, y - 3), y1 = Math.Min(height - 1, y + 3);
            int x0 = Math.Max(0, x - 3), x1 = Math.Min(width - 1, x + 3);
            for (int yy = y0; yy <= y1; yy++)
            for (int xx = x0; xx <= x1; xx++) mask[yy * width + xx] = 0;
        }
        return mask;
    }

    private static void SaveMask(byte[] mask, int width, int height, string path)
    {
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Gray8, null, mask, width);
        bitmap.Freeze();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        encoder.Save(output);
    }

    private static string Read(BitmapMetadata metadata, string query)
    {
        try { return FormatMetadataValue(metadata.GetQuery(query)); }
        catch { return ""; }
    }
    private static string FormatMetadataValue(object? value)
    {
        if (value == null) return "";
        if (value is Array array)
        {
            var parts = new List<string>();
            foreach (object? item in array) parts.Add(Convert.ToString(item, CultureInfo.InvariantCulture) ?? "");
            return string.Join("/", parts);
        }
        return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
    }
    private static string First(params string[] values) => values.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? "";
    private static string S(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "";
    private static string Q(string value) => "\"" + (value ?? "").Replace("\"", "\"\"") + "\"";
    private static long SafeLength(string path) { try { return new FileInfo(path).Length; } catch { return 0; } }
    private static string SafeHash(string path)
    {
        try { using var stream = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(stream)); }
        catch { return ""; }
    }
}
