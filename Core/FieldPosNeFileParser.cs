using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Core;

/// <summary>
/// Typed, loss-preserving reader for LandStar posFile_NE local-coordinate sidecars.
/// Northing/Easting/Elevation are deliberately kept separate from WGS84 Lat/Lon/Alt.
/// No CRS, axis swap, unit, or vertical datum is inferred.
/// </summary>
public static class FieldPosNeFileParser
{
    public static FieldPosNeFileParseResult Parse(string? text)
    {
        var result = new FieldPosNeFileParseResult();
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
        var normalized = headers.Select(NormalizeHeader).ToArray();
        result.Delimiter = delimiter;
        result.SourceColumns.AddRange(headers);
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < normalized.Length; i++)
            if (!string.IsNullOrEmpty(normalized[i]) && !map.ContainsKey(normalized[i]))
                map.Add(normalized[i], i);

        for (int line = 1; line < lines.Length; line++)
        {
            var values = ParseCsvLine(lines[line], delimiter);
            if (values.All(string.IsNullOrWhiteSpace)) continue;
            var row = new FieldPosNeFileRecord { SourceLineNumber = line + 1 };
            for (int i = 0; i < headers.Count; i++)
                row.RawValues[headers[i]] = i < values.Count ? values[i] : string.Empty;

            row.ImageName = GetValue(values, map, "imgname");
            row.Northing = GetNumber(values, map, "northing", row, result);
            row.Easting = GetNumber(values, map, "easting", row, result);
            row.Elevation = GetNumber(values, map, "elevation", row, result);
            row.Roll = GetNumber(values, map, "roll", row, result);
            row.Pitch = GetNumber(values, map, "pitch", row, result);
            row.Yaw = GetNumber(values, map, "yaw", row, result);
            row.SolutionStatus = GetValue(values, map, "solutionstatus");

            if (values.Count > headers.Count)
            {
                row.ExtraValues.AddRange(values.Skip(headers.Count));
                // Confirmed 29-field HCE600 ModelCapture tail (same layout as posFile.txt):
                // the GNSS solution status is field 21 (zero-based index 20).
                if (headers.Count == 7 && values.Count == 29 &&
                    map.ContainsKey("imgname") && map.ContainsKey("northing") &&
                    map.ContainsKey("easting") && map.ContainsKey("elevation"))
                    row.SolutionStatus = values[20];
                for (int i = 0; i < row.ExtraValues.Count; i++)
                    row.RawValues["Extra[" + i.ToString(CultureInfo.InvariantCulture) + "]"] = row.ExtraValues[i];
            }

            if (string.IsNullOrWhiteSpace(row.ImageName) &&
                !row.Northing.HasValue && !row.Easting.HasValue && !row.Elevation.HasValue &&
                !row.Roll.HasValue && !row.Pitch.HasValue && !row.Yaw.HasValue)
                result.Warnings.Add($"Строка {row.SourceLineNumber}: распознанных значений нет; исходные поля сохранены.");

            result.Records.Add(row);
        }

        foreach (string required in new[] { "ImgName", "Northing", "Easting", "Elevation" })
            if (!map.ContainsKey(NormalizeHeader(required)))
                result.Warnings.Add($"В заголовке отсутствует столбец {required}; соответствующее поле останется пустым.");

        return result;
    }

    private static string NormalizeHeader(string value)
    {
        string normalized = new string((value ?? string.Empty).Where(char.IsLetterOrDigit)
            .Select(char.ToLowerInvariant).ToArray());
        return normalized switch
        {
            "n" or "localn" or "northinglocal" => "northing",
            "e" or "locale" or "eastinglocal" => "easting",
            "el" or "z" or "h" or "height" or "localh" or "localz" or "localel" or "localheight" => "elevation",
            "status" or "fixstatus" or "rtkstatus" or "gnssstatus" or "positionstatus" or "rtkfix" or "solution" => "solutionstatus",
            _ => normalized
        };
    }

    private static string? GetValue(IReadOnlyList<string> values, IReadOnlyDictionary<string, int> map, string key)
    {
        if (!map.TryGetValue(key, out int index) || index < 0 || index >= values.Count)
            return null;
        return string.IsNullOrWhiteSpace(values[index]) ? null : values[index].Trim();
    }

    private static double? GetNumber(IReadOnlyList<string> values, IReadOnlyDictionary<string, int> map,
        string key, FieldPosNeFileRecord row, FieldPosNeFileParseResult result)
    {
        string? raw = GetValue(values, map, key);
        if (raw is null) return null;
        if (double.TryParse(raw, NumberStyles.Float | NumberStyles.AllowThousands,
                CultureInfo.InvariantCulture, out double value) && double.IsFinite(value))
            return value;
        result.Warnings.Add($"Строка {row.SourceLineNumber}: поле {key} не является конечным числом; исходное значение сохранено.");
        return null;
    }

    private static char DetectDelimiter(string header)
    {
        char[] candidates = { '\t', ',', ';', '|' };
        return candidates.Select(x => (Delimiter: x, Count: CountOutsideQuotes(header, x)))
            .OrderByDescending(x => x.Count).First().Count > 0
            ? candidates.Select(x => (Delimiter: x, Count: CountOutsideQuotes(header, x)))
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
        var current = new StringBuilder();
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

public sealed class FieldPosNeFileParseResult
{
    public char Delimiter { get; set; } = ',';
    public List<string> SourceColumns { get; } = new();
    public List<FieldPosNeFileRecord> Records { get; } = new();
    public List<string> Warnings { get; } = new();
    public List<string> Errors { get; } = new();
}

public sealed class FieldPosNeFileRecord
{
    public int SourceLineNumber { get; set; }
    public string? ImageName { get; set; }
    public double? Northing { get; set; }
    public double? Easting { get; set; }
    public double? Elevation { get; set; }
    public double? Roll { get; set; }
    public double? Pitch { get; set; }
    public double? Yaw { get; set; }
    public string? SolutionStatus { get; set; }
    public Dictionary<string, string> RawValues { get; } = new(StringComparer.Ordinal);
    public List<string> ExtraValues { get; } = new();
}
