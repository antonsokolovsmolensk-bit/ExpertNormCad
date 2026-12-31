using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace ExpertNormCAD.Core;

/// <summary>
/// Read-only structural inspection of delimited LandStar/field exports.
/// It preserves headers and sample cells but does not guess the meaning of coordinates or accuracy fields.
/// </summary>
public static class FieldTabularExportInspector
{
    private static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    { ".csv", ".tsv", ".dat", ".txt", ".asc", ".rw5" };
    private const long MaximumTextFileBytes = 32L * 1024 * 1024;
    private const int SampleRowLimit = 5;

    public static FieldTabularExportInspectionResult InspectFolder(string root, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            throw new DirectoryNotFoundException("Не найдена папка полевой выгрузки.");

        string fullRoot = Path.GetFullPath(root);
        var result = new FieldTabularExportInspectionResult { RootDirectory = fullRoot, StartedUtc = DateTime.UtcNow };
        var pending = new Stack<string>();
        pending.Push(fullRoot);

        while (pending.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            string directory = pending.Pop();
            string[] directories;
            string[] files;
            try { directories = Directory.GetDirectories(directory); }
            catch (Exception ex)
            {
                result.Warnings.Add(Path.GetRelativePath(fullRoot, directory) + " — " + ex.GetType().Name + ": " + ex.Message);
                directories = Array.Empty<string>();
            }
            try { files = Directory.GetFiles(directory); }
            catch (Exception ex)
            {
                result.Warnings.Add(Path.GetRelativePath(fullRoot, directory) + " — " + ex.GetType().Name + ": " + ex.Message);
                files = Array.Empty<string>();
            }

            foreach (string child in directories)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                        pending.Push(child);
                }
                catch (Exception ex) { result.Warnings.Add(Path.GetRelativePath(fullRoot, child) + " — " + ex.Message); }
            }

            foreach (string file in files)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0 ||
                        !SupportedExtensions.Contains(Path.GetExtension(file)))
                        continue;
                    string name = Path.GetFileName(file);
                    if (name.Equals("posFile.txt", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("posFile_NE.txt", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var item = new FieldTabularExportFile { RelativePath = Path.GetRelativePath(fullRoot, file) };
                    try
                    {
                        var info = new FileInfo(file);
                        item.FileSizeBytes = info.Length;
                        if (info.Length > MaximumTextFileBytes)
                        {
                            item.Errors.Add($"Файл больше защитного предела {MaximumTextFileBytes:N0} байт; чтение пропущено.");
                        }
                        else
                        {
                            string sourceText = File.ReadAllText(file);
                            if (Path.GetExtension(file).Equals(".rw5", StringComparison.OrdinalIgnoreCase))
                            {
                                var parsed = FieldRw5RawParser.Parse(sourceText);
                                item.FormatKind = "Carlson RW5 raw survey";
                                item.RowCount = parsed.Records.Count;
                                item.RecognizedRecordCount = parsed.Records.Count(r => r.IsKnownRecordType);
                                item.UnknownRecordCount = parsed.Records.Count(r => !r.IsKnownRecordType);
                                item.Columns.AddRange(parsed.FieldCodes);
                                item.RecordTypes.AddRange(parsed.RecordTypeCounts
                                    .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                                    .Select(x => x.Key + "=" + x.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                                item.Warnings.AddRange(parsed.Warnings);
                                item.Errors.AddRange(parsed.Errors);
                                item.Note = "Сырые наблюдения сохранены по типам записей. Единицы N/E/EL берутся только из MO/UN; GPS/BP EL — эллипсоидальная высота в метрах. CRS и преобразования не назначаются.";
                                foreach (var record in parsed.Records.Take(SampleRowLimit))
                                    item.SampleRows.Add(new FieldTabularExportSampleRow
                                    {
                                        SourceLineNumber = record.SourceLineNumber,
                                        Values = new List<string> { record.RecordType, record.PointName ?? string.Empty, record.CoordinateKind, record.RawLine }
                                    });
                            }
                            else
                            {
                                var parsed = FieldDelimitedTableParser.Parse(sourceText);
                                item.FormatKind = "Delimited field table";
                                item.Delimiter = parsed.Delimiter;
                                item.Columns.AddRange(parsed.Columns);
                                item.RowCount = parsed.Rows.Count;
                                item.Warnings.AddRange(parsed.Warnings);
                                item.Errors.AddRange(parsed.Errors);
                                foreach (var row in parsed.Rows.Take(SampleRowLimit))
                                    item.SampleRows.Add(new FieldTabularExportSampleRow
                                    {
                                        SourceLineNumber = row.SourceLineNumber,
                                        Values = row.Values.ToList()
                                    });
                                item.ShortRows = parsed.Rows.Count(r => r.MissingValueCount > 0);
                                item.ExtraCellRows = parsed.Rows.Count(r => r.ExtraValues.Count > 0);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        item.Errors.Add(ex.GetType().Name + ": " + ex.Message);
                    }
                    result.Files.Add(item);
                }
                catch (Exception ex)
                {
                    result.Warnings.Add(Path.GetRelativePath(fullRoot, file) + " — " + ex.GetType().Name + ": " + ex.Message);
                }
            }
        }

        result.CompletedUtc = DateTime.UtcNow;
        return result;
    }
}

public sealed class FieldTabularExportInspectionResult
{
    public string RootDirectory { get; set; } = string.Empty;
    public DateTime StartedUtc { get; set; }
    public DateTime? CompletedUtc { get; set; }
    public List<FieldTabularExportFile> Files { get; } = new();
    public List<string> Warnings { get; } = new();
}

public sealed class FieldTabularExportFile
{
    public string RelativePath { get; set; } = string.Empty;
    public string FormatKind { get; set; } = "Delimited field table";
    public long FileSizeBytes { get; set; }
    public char Delimiter { get; set; } = ',';
    public int RowCount { get; set; }
    public int ShortRows { get; set; }
    public int ExtraCellRows { get; set; }
    public int RecognizedRecordCount { get; set; }
    public int UnknownRecordCount { get; set; }
    public string Note { get; set; } = string.Empty;
    public List<string> RecordTypes { get; } = new();
    public List<string> Columns { get; } = new();
    public List<FieldTabularExportSampleRow> SampleRows { get; } = new();
    public List<string> Warnings { get; } = new();
    public List<string> Errors { get; } = new();
}

public sealed class FieldTabularExportSampleRow
{
    public int SourceLineNumber { get; set; }
    public List<string> Values { get; set; } = new();
}
