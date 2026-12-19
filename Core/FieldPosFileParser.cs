using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ExpertNormCAD.Core;

/// <summary>
/// Conservative, header-driven reader for CHCNAV/LandStar posFile.txt exports.
/// It preserves every source column and does not infer coordinate systems, units or vertical datum.
/// </summary>
public static class FieldPosFileParser
{
    private static readonly string[] KnownColumns =
    {
        "ImgName", "Latitude", "Longitude", "Altitude", "Roll", "Pitch", "Yaw"
    };

    public static FieldPosFileParseResult Parse(string? text)
    {
        var result = new FieldPosFileParseResult();
        if (string.IsNullOrWhiteSpace(text))
        {
            result.Errors.Add("Файл пуст.");
            return result;
        }

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n')
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0)
        {
            result.Errors.Add("Не найдена строка заголовка.");
            return result;
        }

        char delimiter = DetectDelimiter(lines[0]);
        var headers = ParseCsvLine(lines[0], delimiter);
        if (headers.Count == 0)
        {
            result.Errors.Add("Не удалось прочитать заголовок.");
            return result;
        }

        headers[0] = headers[0].TrimStart('\uFEFF').Trim();
        var normalizedHeaders = headers.Select(NormalizeHeader).ToArray();
        if (normalizedHeaders.All(string.IsNullOrEmpty))
        {
            result.Errors.Add("Заголовок не содержит имён столбцов.");
            return result;
        }

        result.Delimiter = delimiter;
        result.SourceColumns.AddRange(headers);
        var index = BuildColumnMap(normalizedHeaders);

        for (int lineNumber = 1; lineNumber < lines.Length; lineNumber++)
        {
            var values = ParseCsvLine(lines[lineNumber], delimiter);
            if (values.All(string.IsNullOrWhiteSpace))
                continue;

            var row = new FieldPosFileRecord { SourceLineNumber = lineNumber + 1 };
            for (int i = 0; i < headers.Count; i++)
            {
                string key = headers[i];
                row.RawValues[key] = i < values.Count ? values[i] : string.Empty;
            }

            row.ImageName = GetValue(values, index, "imgname");
            row.Latitude = GetNumber(values, index, "latitude", row, result);
            row.Longitude = GetNumber(values, index, "longitude", row, result);
            row.Altitude = GetNumber(values, index, "altitude", row, result);
            row.Roll = GetNumber(values, index, "roll", row, result);
            row.Pitch = GetNumber(values, index, "pitch", row, result);
            row.Yaw = GetNumber(values, index, "yaw", row, result);

            // Extended LandStar/PrinCe columns documented for ImageTask.
            // Preserve source text and avoid assigning undocumented units or conventions.
            row.FS = GetValue(values, index, "fs");
            row.GPSWeek = GetNumber(values, index, "gpsweek", row, result);
            row.ImgGPSTime = GetValue(values, index, "imggpstime");
            row.IMUGPSTime = GetValue(values, index, "imugpstime");
            row.RotationMatrix = GetValue(values, index, "rcn");
            row.SolutionStatus = GetValue(values, index, "solutionstatus");
            row.Accuracy = GetNumber(values, index, "accuracy", row, result);
            row.LatStd = GetNumber(values, index, "latstd", row, result);
            row.LonStd = GetNumber(values, index, "lonstd", row, result);
            row.AltStd = GetNumber(values, index, "altstd", row, result);
            row.PitchStd = GetNumber(values, index, "pitchstd", row, result)
                ?? GetNumber(values, index, "pithstd", row, result);
            row.RollStd = GetNumber(values, index, "rollstd", row, result);
            row.YawStd = GetNumber(values, index, "yawstd", row, result);

            bool mappedCompactHce600Tail = false;
            if (values.Count > headers.Count)
            {
                row.ExtraValues.AddRange(values.Skip(headers.Count));
                for (int extraIndex = 0; extraIndex < row.ExtraValues.Count; extraIndex++)
                    row.RawValues["Extra[" + extraIndex.ToString(CultureInfo.InvariantCulture) + "]"] = row.ExtraValues[extraIndex];

                // Real HCE600 ModelCapture exports may retain the seven-column legacy header
                // while appending the documented GNSS/IMU pose tail to each data row.
                // Map it only for the exact observed 29-field layout; otherwise keep it opaque.
                if (headers.Count == 7 && values.Count == 29 &&
                    index.ContainsKey("imgname") && index.ContainsKey("latitude") &&
                    index.ContainsKey("longitude") && index.ContainsKey("altitude") &&
                    index.ContainsKey("roll") && index.ContainsKey("pitch") &&
                    index.ContainsKey("yaw"))
                {
                    row.FS = values[7];
                    row.GPSWeek = ParseTrailingNumber(values[8], "GPSWeek", row, result);
                    row.ImgGPSTime = values[9];
                    row.IMUGPSTime = values[10];
                    row.RotationMatrix = string.Join(",", values.Skip(11).Take(9));
                    row.SolutionStatus = values[20];
                    row.Accuracy = ParseTrailingNumber(values[21], "Accuracy", row, result);
                    row.LatStd = ParseTrailingNumber(values[22], "LatStd", row, result);
                    row.LonStd = ParseTrailingNumber(values[23], "LonStd", row, result);
                    row.AltStd = ParseTrailingNumber(values[24], "AltStd", row, result);
                    row.PitchStd = ParseTrailingNumber(values[25], "PitchStd", row, result);
                    row.RollStd = ParseTrailingNumber(values[26], "RollStd", row, result);
                    row.YawStd = ParseTrailingNumber(values[27], "YawStd", row, result);
                    row.CaptureTimestampRaw = values[28];

                    string[] tailNames = { "FS", "GPSWeek", "ImgGPSTime", "IMUGPSTime",
                        "R_c^n[0]", "R_c^n[1]", "R_c^n[2]", "R_c^n[3]", "R_c^n[4]",
                        "R_c^n[5]", "R_c^n[6]", "R_c^n[7]", "R_c^n[8]",
                        "SolutionStatus", "Accuracy", "LatStd", "LonStd", "AltStd",
                        "PitchStd", "RollStd", "YawStd", "CaptureTimestamp" };
                    for (int i = 0; i < tailNames.Length; i++)
                        row.RawValues[tailNames[i]] = values[i + 7];
                    mappedCompactHce600Tail = true;
                }
                else
                {
                    result.Warnings.Add($"Строка {row.SourceLineNumber}: {row.ExtraValues.Count} дополнительных полей сохранены без интерпретации; схема хвоста не совпала с подтверждённым HCE600 layout.");
                }
            }
            if (string.IsNullOrWhiteSpace(row.ImageName) &&
                row.Latitude is null && row.Longitude is null && row.Altitude is null &&
                row.Roll is null && row.Pitch is null && row.Yaw is null &&
                row.FS is null && row.GPSWeek is null && row.ImgGPSTime is null &&
                row.IMUGPSTime is null && row.RotationMatrix is null &&
                row.SolutionStatus is null && row.Accuracy is null &&
                row.LatStd is null && row.LonStd is null && row.AltStd is null &&
                row.PitchStd is null && row.RollStd is null && row.YawStd is null)
            {
                result.Warnings.Add($"Строка {row.SourceLineNumber}: нет распознанных значений; строка сохранена как исходные данные.");
            }
            result.Records.Add(row);
        }

        foreach (var name in KnownColumns)
            if (!index.ContainsKey(NormalizeHeader(name)))
                result.Warnings.Add($"В заголовке отсутствует столбец {name}; соответствующее поле останется пустым.");

        return result;
    }

    private static Dictionary<string, int> BuildColumnMap(IReadOnlyList<string> headers)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < headers.Count; i++)
            if (!string.IsNullOrEmpty(headers[i]) && !map.ContainsKey(headers[i]))
                map.Add(headers[i], i);
        return map;
    }

    private static string NormalizeHeader(string value)
    {
        string normalized = new string((value ?? string.Empty).Where(char.IsLetterOrDigit)
            .Select(char.ToLowerInvariant).ToArray());
        return normalized switch
        {
            "lat" => "latitude",
            "lon" => "longitude",
            "alt" => "altitude",
            _ => normalized
        };
    }

    private static double? ParseTrailingNumber(string raw, string fieldName,
        FieldPosFileRecord row, FieldPosFileParseResult result)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (double.TryParse(raw, NumberStyles.Float | NumberStyles.AllowThousands,
                CultureInfo.InvariantCulture, out double value) && double.IsFinite(value))
            return value;
        result.Warnings.Add($"Строка {row.SourceLineNumber}: дополнительное поле {fieldName} не распознано как конечное число; исходное значение сохранено.");
        return null;
    }

    private static string? GetValue(IReadOnlyList<string> values, IReadOnlyDictionary<string, int> map, string key)
    {
        if (!map.TryGetValue(key, out int i) || i < 0 || i >= values.Count)
            return null;
        return string.IsNullOrWhiteSpace(values[i]) ? null : values[i].Trim();
    }

    private static double? GetNumber(IReadOnlyList<string> values, IReadOnlyDictionary<string, int> map,
        string key, FieldPosFileRecord row, FieldPosFileParseResult result)
    {
        string? raw = GetValue(values, map, key);
        if (raw is null) return null;
        if (double.TryParse(raw, NumberStyles.Float | NumberStyles.AllowThousands,
                CultureInfo.InvariantCulture, out double value) && double.IsFinite(value))
            return value;
        result.Warnings.Add($"Строка {row.SourceLineNumber}: поле {key} не распознано как конечное число; исходное значение сохранено.");
        return null;
    }

    private static char DetectDelimiter(string header)
    {
        char[] candidates = { '\t', ',', ';', '|' };
        return candidates.Select(c => (Delimiter: c, Count: CountOutsideQuotes(header, c)))
            .OrderByDescending(x => x.Count).First().Count > 0
            ? candidates.Select(c => (Delimiter: c, Count: CountOutsideQuotes(header, c)))
                .OrderByDescending(x => x.Count).First().Delimiter
            : ',';
    }

    private static int CountOutsideQuotes(string line, char delimiter)
    {
        bool quoted = false;
        int count = 0;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"') { i++; continue; }
                quoted = !quoted;
            }
            else if (!quoted && line[i] == delimiter) count++;
        }
        return count;
    }

    private static List<string> ParseCsvLine(string line, char delimiter)
    {
        var values = new List<string>();
        var current = new System.Text.StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (ch == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else quoted = !quoted;
            }
            else if (ch == delimiter && !quoted)
            {
                values.Add(current.ToString().Trim());
                current.Clear();
            }
            else current.Append(ch);
        }
        values.Add(current.ToString().Trim());
        return values;
    }
}

public sealed class FieldPosFileParseResult
{
    public char Delimiter { get; set; } = ',';
    public List<string> SourceColumns { get; } = new();
    public List<FieldPosFileRecord> Records { get; } = new();
    public List<string> Warnings { get; } = new();
    public List<string> Errors { get; } = new();
}

public sealed class FieldPosFileRecord
{
    public int SourceLineNumber { get; set; }
    public string? ImageName { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public double? Altitude { get; set; }
    public double? Roll { get; set; }
    public double? Pitch { get; set; }
    public double? Yaw { get; set; }
    public string? FS { get; set; }
    public double? GPSWeek { get; set; }
    public string? ImgGPSTime { get; set; }
    public string? IMUGPSTime { get; set; }
    public string? RotationMatrix { get; set; }
    public string? SolutionStatus { get; set; }
    public double? Accuracy { get; set; }
    public double? LatStd { get; set; }
    public double? LonStd { get; set; }
    public double? AltStd { get; set; }
    public double? PitchStd { get; set; }
    public double? RollStd { get; set; }
    public double? YawStd { get; set; }
    public string? CaptureTimestampRaw { get; set; }
    public Dictionary<string, string> RawValues { get; } = new(StringComparer.Ordinal);
    public List<string> ExtraValues { get; } = new();
}
