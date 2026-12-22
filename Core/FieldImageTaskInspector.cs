using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace ExpertNormCAD.Core;

/// <summary>
/// Read-only inspection of CHCNAV ImageTask position sidecars.
/// It parses known posFile columns and preserves unknown posFile_NE columns without
/// assigning a coordinate system, units, camera model or vertical datum.
/// </summary>
public static class FieldImageTaskInspector
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".jpg", ".jpeg", ".png", ".tif", ".tiff", ".bmp" };
    private const long MaximumMetadataFileBytes = 64L * 1024 * 1024;

    public static FieldImageTaskInspectionResult InspectFolder(string root, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            throw new DirectoryNotFoundException("Не найдена папка полевой выгрузки.");

        string fullRoot = Path.GetFullPath(root);
        var result = new FieldImageTaskInspectionResult { RootDirectory = fullRoot, StartedUtc = DateTime.UtcNow };
        var metadataFiles = new List<string>();
        var pending = new Stack<string>();
        pending.Push(fullRoot);

        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            string directory = pending.Pop();
            string[] subdirectories;
            string[] files;
            try { subdirectories = Directory.GetDirectories(directory); }
            catch (Exception ex)
            {
                result.Warnings.Add(Path.GetRelativePath(fullRoot, directory) + " — " + ex.GetType().Name + ": " + ex.Message);
                subdirectories = Array.Empty<string>();
            }
            try { files = Directory.GetFiles(directory); }
            catch (Exception ex)
            {
                result.Warnings.Add(Path.GetRelativePath(fullRoot, directory) + " — " + ex.GetType().Name + ": " + ex.Message);
                files = Array.Empty<string>();
            }

            foreach (string subdirectory in subdirectories)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if ((File.GetAttributes(subdirectory) & FileAttributes.ReparsePoint) == 0)
                        pending.Push(subdirectory);
                }
                catch (Exception ex)
                {
                    result.Warnings.Add(Path.GetRelativePath(fullRoot, subdirectory) + " — " + ex.Message);
                }
            }

            foreach (string file in files)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                        continue;
                    string name = Path.GetFileName(file);
                    if (name.Equals("posFile.txt", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("posFile_NE.txt", StringComparison.OrdinalIgnoreCase))
                        metadataFiles.Add(file);
                }
                catch (Exception ex)
                {
                    result.Warnings.Add(Path.GetRelativePath(fullRoot, file) + " — " + ex.Message);
                }
            }
        }

        foreach (string file in metadataFiles.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var item = new FieldImageTaskMetadataFile
            {
                RelativePath = Path.GetRelativePath(fullRoot, file),
                IsLocalCoordinateSidecar = Path.GetFileName(file).Equals("posFile_NE.txt", StringComparison.OrdinalIgnoreCase)
            };
            try
            {
                var info = new FileInfo(file);
                item.FileSizeBytes = info.Length;
                if (info.Length > MaximumMetadataFileBytes)
                {
                    item.Errors.Add($"Файл превышает защитный предел {MaximumMetadataFileBytes:N0} байт; чтение пропущено.");
                    result.Files.Add(item);
                    continue;
                }

                string text = File.ReadAllText(file);
                if (item.IsLocalCoordinateSidecar)
                {
                    var parsed = FieldPosNeFileParser.Parse(text);
                    item.Delimiter = parsed.Delimiter;
                    item.SourceColumns.AddRange(parsed.SourceColumns);
                    item.RecordCount = parsed.Records.Count;
                    item.Warnings.AddRange(parsed.Warnings);
                    item.Errors.AddRange(parsed.Errors);
                    item.ImageReferences = parsed.Records.Count(r => !string.IsNullOrWhiteSpace(r.ImageName));
                    item.RowsWithNorthingEasting = parsed.Records.Count(r => r.Northing.HasValue && r.Easting.HasValue);
                    item.RowsWithAltitude = parsed.Records.Count(r => r.Elevation.HasValue);
                    item.RowsWithOrientation = parsed.Records.Count(r => r.Roll.HasValue || r.Pitch.HasValue || r.Yaw.HasValue);
                    MatchImages(Path.GetDirectoryName(file)!, parsed.Records, item, token);
                    item.Note = "Northing/Easting/Elevation и ориентация прочитаны как отдельные локальные поля. Их CRS, единицы, порядок осей и вертикальный датум не назначаются автоматически.";
                }
                else
                {
                    var parsed = FieldPosFileParser.Parse(text);
                    item.Delimiter = parsed.Delimiter;
                    item.SourceColumns.AddRange(parsed.SourceColumns);
                    item.RecordCount = parsed.Records.Count;
                    item.Warnings.AddRange(parsed.Warnings);
                    item.Errors.AddRange(parsed.Errors);
                    item.ImageReferences = parsed.Records.Count(r => !string.IsNullOrWhiteSpace(r.ImageName));
                    item.RowsWithLatitudeLongitude = parsed.Records.Count(r => r.Latitude.HasValue && r.Longitude.HasValue);
                    item.RowsWithAltitude = parsed.Records.Count(r => r.Altitude.HasValue);
                    item.RowsWithOrientation = parsed.Records.Count(r => r.Roll.HasValue || r.Pitch.HasValue || r.Yaw.HasValue);
                    MatchImages(Path.GetDirectoryName(file)!, parsed.Records, item, token);
                    foreach (var record in parsed.Records.Take(10))
                    {
                        item.TimeReferenceSamples.Add(new FieldPosFileTimingSample
                        {
                            SourceLineNumber = record.SourceLineNumber,
                            ImageName = record.ImageName,
                            GpsWeek = FindRaw(record, "gpsweek"),
                            ImageGpsTime = FindRaw(record, "imggpstime"),
                            ImuGpsTime = FindRaw(record, "imugpstime"),
                            SolutionStatus = FindRaw(record, "solutionstatus"),
                            Accuracy = FindRaw(record, "accuracy"),
                            LatitudeStd = FindRaw(record, "latstd"),
                            LongitudeStd = FindRaw(record, "lonstd"),
                            AltitudeStd = FindRaw(record, "altstd")
                        });
                    }
                    item.Note = "Широта/долгота/высота/ориентация и GPS/IMU-времена сохранены как исходные поля posFile; CRS, точность и вертикальный датум не подтверждаются этим отчётом.";
                }
            }
            catch (Exception ex)
            {
                item.Errors.Add(ex.GetType().Name + ": " + ex.Message);
            }
            result.Files.Add(item);
        }

        if (metadataFiles.Count == 0)
            result.Warnings.Add("Файлы posFile.txt и posFile_NE.txt не найдены в выбранной выгрузке.");

        result.CompletedUtc = DateTime.UtcNow;
        return result;
    }

    private static string? FindRaw(FieldPosFileRecord record, string normalizedName)
    {
        foreach (var pair in record.RawValues)
        {
            string key = new string(pair.Key.Where(char.IsLetterOrDigit)
                .Select(char.ToLowerInvariant).ToArray());
            if (key == normalizedName)
                return string.IsNullOrWhiteSpace(pair.Value) ? null : pair.Value;
        }
        return null;
    }

    private static void MatchImages(string baseDirectory, IReadOnlyList<FieldPosNeFileRecord> records,
        FieldImageTaskMetadataFile item, CancellationToken token)
    {
        var imagePaths = new List<string>();
        var pending = new Stack<string>();
        pending.Push(baseDirectory);
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            string directory = pending.Pop();
            try
            {
                foreach (string child in Directory.EnumerateDirectories(directory))
                {
                    try { if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0) pending.Push(child); }
                    catch (Exception ex) { item.Warnings.Add(child + " — " + ex.Message); }
                }
                foreach (string file in Directory.EnumerateFiles(directory))
                {
                    try
                    {
                        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0 &&
                            ImageExtensions.Contains(Path.GetExtension(file))) imagePaths.Add(file);
                    }
                    catch (Exception ex) { item.Warnings.Add(file + " — " + ex.Message); }
                }
            }
            catch (Exception ex) { item.Warnings.Add(directory + " — " + ex.Message); }
        }

        var byName = imagePaths.GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        foreach (var record in records)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(record.ImageName)) continue;
            string imageName = record.ImageName.Trim();
            string candidate = Path.GetFullPath(Path.Combine(baseDirectory,
                imageName.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar)));
            string fullBase = Path.GetFullPath(baseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            if (candidate.StartsWith(fullBase, StringComparison.OrdinalIgnoreCase) && File.Exists(candidate))
            {
                item.MatchedImageNames.Add(record.ImageName);
                continue;
            }
            string basename = Path.GetFileName(imageName);
            if (byName.TryGetValue(basename, out var matches))
            {
                if (matches.Count == 1) item.MatchedImageNames.Add(record.ImageName);
                else
                {
                    item.AmbiguousImageNames.Add(record.ImageName);
                    item.Warnings.Add($"Строка {record.SourceLineNumber}: найдено несколько файлов с именем {basename}; автоматическая привязка неоднозначна.");
                }
            }
            else item.MissingImageNames.Add(record.ImageName);
        }
    }

    private static void MatchImages(string baseDirectory, IReadOnlyList<FieldPosFileRecord> records,
        FieldImageTaskMetadataFile item, CancellationToken token)
    {
        var imagePaths = new List<string>();
        var pending = new Stack<string>();
        pending.Push(baseDirectory);
        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            string directory = pending.Pop();
            try
            {
                foreach (string child in Directory.EnumerateDirectories(directory))
                {
                    try
                    {
                        if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                            pending.Push(child);
                    }
                    catch (Exception ex) { item.Warnings.Add(child + " — " + ex.Message); }
                }
                foreach (string file in Directory.EnumerateFiles(directory))
                {
                    try
                    {
                        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0 &&
                            ImageExtensions.Contains(Path.GetExtension(file)))
                            imagePaths.Add(file);
                    }
                    catch (Exception ex) { item.Warnings.Add(file + " — " + ex.Message); }
                }
            }
            catch (Exception ex)
            {
                item.Warnings.Add(directory + " — " + ex.Message);
            }
        }

        var byName = imagePaths.GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        foreach (var record in records)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(record.ImageName))
                continue;

            string imageName = record.ImageName.Trim();
            string candidate = Path.GetFullPath(Path.Combine(baseDirectory,
                imageName.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar)));
            string fullBase = Path.GetFullPath(baseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            if (candidate.StartsWith(fullBase, StringComparison.OrdinalIgnoreCase) && File.Exists(candidate))
            {
                item.MatchedImageNames.Add(record.ImageName);
                continue;
            }

            string basename = Path.GetFileName(imageName);
            if (byName.TryGetValue(basename, out var matches))
            {
                if (matches.Count == 1)
                    item.MatchedImageNames.Add(record.ImageName);
                else
                {
                    item.AmbiguousImageNames.Add(record.ImageName);
                    item.Warnings.Add($"Строка {record.SourceLineNumber}: найдено несколько файлов с именем {basename}; автоматическая привязка неоднозначна.");
                }
            }
            else
            {
                item.MissingImageNames.Add(record.ImageName);
            }
        }
    }
}

public sealed class FieldImageTaskInspectionResult
{
    public string RootDirectory { get; set; } = string.Empty;
    public DateTime StartedUtc { get; set; }
    public DateTime? CompletedUtc { get; set; }
    public List<FieldImageTaskMetadataFile> Files { get; } = new();
    public List<string> Warnings { get; } = new();
}

public sealed class FieldImageTaskMetadataFile
{
    public string RelativePath { get; set; } = string.Empty;
    public bool IsLocalCoordinateSidecar { get; set; }
    public long FileSizeBytes { get; set; }
    public char Delimiter { get; set; } = ',';
    public int RecordCount { get; set; }
    public int ImageReferences { get; set; }
    public int RowsWithLatitudeLongitude { get; set; }
    public int RowsWithNorthingEasting { get; set; }
    public int RowsWithAltitude { get; set; }
    public int RowsWithOrientation { get; set; }
    public List<string> SourceColumns { get; } = new();
    public List<FieldPosFileTimingSample> TimeReferenceSamples { get; } = new();
    public List<string> MatchedImageNames { get; } = new();
    public List<string> MissingImageNames { get; } = new();
    public List<string> AmbiguousImageNames { get; } = new();
    public List<string> Warnings { get; } = new();
    public List<string> Errors { get; } = new();
    public string Note { get; set; } = string.Empty;
}


public sealed class FieldPosFileTimingSample
{
    public int SourceLineNumber { get; set; }
    public string? ImageName { get; set; }
    public string? GpsWeek { get; set; }
    public string? ImageGpsTime { get; set; }
    public string? ImuGpsTime { get; set; }
    public string? SolutionStatus { get; set; }
    public string? Accuracy { get; set; }
    public string? LatitudeStd { get; set; }
    public string? LongitudeStd { get; set; }
    public string? AltitudeStd { get; set; }
}
