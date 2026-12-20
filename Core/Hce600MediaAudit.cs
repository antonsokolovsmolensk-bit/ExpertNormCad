using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;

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
        string DateTimeOriginal, string GpsLatitude, string GpsLongitude,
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
                        items.Add(Inspect(mediaRoot, file));
                    }
                    catch (Exception ex)
                    {
                        string relative = Path.GetRelativePath(mediaRoot, file);
                        items.Add(new Item(relative, SafeLength(file), SafeHash(file), null, null,
                            "", "", "", "", "", "REJECTED/AMBIGUOUS",
                            "Не удалось безопасно прочитать файл: " + ex.GetType().Name + ": " + ex.Message));
                    }
                }
            }
        }

        string csvPath = Path.Combine(outputDirectory, "HCE600_MEDIA_AUDIT.csv");
        string jsonPath = Path.Combine(outputDirectory, "HCE600_MEDIA_AUDIT.json");
        var csv = new StringBuilder();
        csv.AppendLine("RelativePath,SizeBytes,SHA256,Width,Height,CameraMake,CameraModel,DateTimeOriginal,GpsLatitude,GpsLongitude,Status,Note");
        foreach (var item in items.OrderBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase))
            csv.AppendLine(string.Join(",", new[] { item.RelativePath, item.SizeBytes.ToString(CultureInfo.InvariantCulture),
                item.Sha256, S(item.Width), S(item.Height), item.CameraMake, item.CameraModel,
                item.DateTimeOriginal, item.GpsLatitude, item.GpsLongitude, item.Status, item.Note }.Select(Q)));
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
            onlySpatiallyVerifiedMayEnterScene = true,
            summary = new { result.FileCount, result.AuditPending, result.MetadataOnly,
                result.SpatiallyVerified, result.RejectedOrAmbiguous },
            items = result.Items
        }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        return result;
    }

    private static Item Inspect(string root, string path)
    {
        var info = new FileInfo(path);
        string hash;
        using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            hash = Convert.ToHexString(SHA256.HashData(input));

        int? width = null, height = null;
        string make = "", model = "", date = "", lat = "", lon = "";
        string note = "Оригинал не изменялся. OCR красных оверлеев и пространственная проверка ещё не выполнены.";
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            if (decoder.Frames.Count > 0)
            {
                var frame = decoder.Frames[0];
                width = frame.PixelWidth;
                height = frame.PixelHeight;
                if (frame.Metadata is BitmapMetadata metadata)
                {
                    make = Read(metadata, "/app1/ifd/{ushort=271}");
                    model = Read(metadata, "/app1/ifd/{ushort=272}");
                    date = First(Read(metadata, "/app1/ifd/exif/{ushort=36867}"),
                        Read(metadata, "/app1/ifd/{ushort=306}"));
                    lat = Read(metadata, "/app1/ifd/gps/{ushort=2}");
                    lon = Read(metadata, "/app1/ifd/gps/{ushort=4}");
                }
            }
        }
        catch (Exception ex) { note += " Метаданные изображения: " + ex.GetType().Name + ": " + ex.Message; }

        bool hasMetadata = !string.IsNullOrWhiteSpace(make) || !string.IsNullOrWhiteSpace(model) ||
            !string.IsNullOrWhiteSpace(date) || !string.IsNullOrWhiteSpace(lat) ||
            !string.IsNullOrWhiteSpace(lon);
        string status = hasMetadata ? "METADATA_ONLY" : "AUDIT_PENDING";
        if (!string.IsNullOrWhiteSpace(lat) ^ !string.IsNullOrWhiteSpace(lon))
            note += " GPS неполон; координаты не считаются подтверждённой привязкой.";
        return new Item(Path.GetRelativePath(root, path), info.Length, hash, width, height,
            make, model, date, lat, lon, status, note);
    }

    private static string Read(BitmapMetadata metadata, string query)
    {
        try { return Convert.ToString(metadata.GetQuery(query), CultureInfo.InvariantCulture) ?? ""; }
        catch { return ""; }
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
