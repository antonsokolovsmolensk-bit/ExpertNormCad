using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Core;

/// <summary>
/// Loss-preserving reader for Carlson SurvCE RW5 raw survey records.
/// Coordinates and observations remain in their source representation; no CRS or
/// datum transformation is inferred from the file extension or numeric ranges.
/// </summary>
public static class FieldRw5RawParser
{
    private static readonly HashSet<string> KnownRecordTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "JB", "MO", "LS", "SP", "OC", "BK", "TR", "SS", "BD", "BR", "FD", "FR",
        "OF", "BP", "GPS", "G0", "G1", "G2", "G3", "G4"
    };

    private static readonly string[] KnownFieldCodes =
    {
        "NM", "DT", "TM", "AD", "UN", "SF", "EC", "EO", "AU", "HI", "HR",
        "PN", "OP", "BP", "BS", "BC", "FP", "AZ", "BR", "AR", "AL", "DR",
        "DL", "ZE", "VA", "CE", "SD", "HD", "FE", "LA", "LN", "EL", "AG",
        "PA", "AT", "SR", "DX", "DY", "DZ", "VX", "VY", "VZ", "XY", "XZ",
        "YZ", "BV", "RV", "N", "E"
    };

    private static readonly HashSet<string> KnownFieldCodeSet =
        new(KnownFieldCodes, StringComparer.OrdinalIgnoreCase);

    public static FieldRw5ParseResult Parse(string? text)
    {
        var result = new FieldRw5ParseResult();
        if (string.IsNullOrWhiteSpace(text))
        {
            result.Errors.Add("RW5-файл пуст.");
            return result;
        }

        string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            string rawLine = lines[lineIndex].TrimStart('\uFEFF').Trim();
            if (string.IsNullOrWhiteSpace(rawLine))
                continue;

            var tokens = SplitCsvLine(rawLine);
            if (tokens.Count == 0)
                continue;

            string recordType = tokens[0].Trim().TrimStart('\uFEFF').ToUpperInvariant();
            if (recordType.Length == 0)
            {
                result.Warnings.Add($"Строка {lineIndex + 1}: отсутствует тип записи.");
                continue;
            }

            var record = new FieldRw5Record
            {
                SourceLineNumber = lineIndex + 1,
                RecordType = recordType,
                RawLine = rawLine,
                IsKnownRecordType = KnownRecordTypes.Contains(recordType)
            };

            if (recordType == "--")
            {
                record.RecordType = "COMMENT";
                record.IsKnownRecordType = true;
                record.Notes = string.Join(",", tokens.Skip(1)).Trim();
            }
            else
            {
                for (int tokenIndex = 1; tokenIndex < tokens.Count; tokenIndex++)
                {
                    string token = tokens[tokenIndex].Trim();
                    if (token.Length == 0)
                        continue;

                    if (token.StartsWith("--", StringComparison.Ordinal))
                    {
                        string note = token.Length > 2 ? token.Substring(2).Trim() : string.Empty;
                        string trailing = string.Join(",", tokens.Skip(tokenIndex + 1)).Trim();
                        record.Notes = string.Join(",", new[] { note, trailing }.Where(x => !string.IsNullOrWhiteSpace(x)));
                        break;
                    }

                    if (TryParseFieldToken(token, out string fieldCode, out string fieldValue))
                    {
                        if (record.Fields.ContainsKey(fieldCode))
                            record.DuplicateFieldCodes.Add(fieldCode);
                        record.Fields[fieldCode] = fieldValue;
                        result.FieldCodes.Add(fieldCode);
                    }
                    else
                    {
                        record.UnknownTokens.Add(token);
                    }
                }
            }

            PopulateTypedValues(record);
            result.Records.Add(record);

            result.RecordTypeCounts.TryGetValue(record.RecordType, out int count);
            result.RecordTypeCounts[record.RecordType] = count + 1;

            if (!record.IsKnownRecordType && record.RecordType != "COMMENT")
                result.UnknownRecordTypes.Add(record.RecordType);

            if (record.RecordType == "JB")
            {
                result.JobName ??= GetField(record, "NM");
                result.JobDate ??= GetField(record, "DT");
                result.JobTime ??= GetField(record, "TM");
            }
            else if (record.RecordType == "MO")
            {
                if (TryGetInt(record, "UN", out int unitCode))
                    result.DistanceUnitCode = unitCode;
                if (TryGetDouble(record, "SF", out double scaleFactor))
                    result.ScaleFactor = scaleFactor;
                if (TryGetInt(record, "AD", out int azimuthDirection))
                    result.AzimuthDirectionCode = azimuthDirection;
            }
        }

        var uniqueFieldCodes = result.FieldCodes.Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
        result.FieldCodes.Clear();
        result.FieldCodes.AddRange(uniqueFieldCodes);
        foreach (string unknownType in result.UnknownRecordTypes.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            result.Warnings.Add($"Неизвестный тип RW5-записи '{unknownType}' сохранён без интерпретации.");

        if (result.Records.Count == 0)
            result.Warnings.Add("В RW5-файле не обнаружено записей.");

        return result;
    }

    private static void PopulateTypedValues(FieldRw5Record record)
    {
        record.OccupyPointName = GetField(record, "OP");
        record.ForesightPointName = GetField(record, "FP");
        record.PointName = record.RecordType is "SS" or "TR" or "BD" or "BR" or "FD" or "FR"
            ? record.ForesightPointName ?? GetField(record, "PN") ?? record.OccupyPointName
            : GetField(record, "PN") ?? record.OccupyPointName ?? record.ForesightPointName;
        record.Northing = GetNumber(record, "N");
        record.Easting = GetNumber(record, "E");
        record.Elevation = GetNumber(record, "EL");
        record.Latitude = GetNumber(record, "LA");
        record.Longitude = GetNumber(record, "LN");
        record.InstrumentHeight = GetNumber(record, "HI");
        record.RodHeight = GetNumber(record, "HR");
        record.Azimuth = GetNumber(record, "AZ");
        record.Bearing = GetField(record, "BR");
        record.AngleRight = GetNumber(record, "AR");
        record.AngleLeft = GetNumber(record, "AL");
        record.DeflectionRight = GetNumber(record, "DR");
        record.DeflectionLeft = GetNumber(record, "DL");
        record.ZenithAngle = GetNumber(record, "ZE");
        record.VerticalAngle = GetNumber(record, "VA");
        record.ChangeElevation = GetNumber(record, "CE");
        record.SlopeDistance = GetNumber(record, "SD");
        record.HorizontalDistance = GetNumber(record, "HD");
        record.DeltaX = GetNumber(record, "DX");
        record.DeltaY = GetNumber(record, "DY");
        record.DeltaZ = GetNumber(record, "DZ");
        record.VarianceX = GetNumber(record, "VX");
        record.VarianceY = GetNumber(record, "VY");
        record.VarianceZ = GetNumber(record, "VZ");
        record.CovarianceXY = GetNumber(record, "XY");
        record.CovarianceXZ = GetNumber(record, "XZ");
        record.CovarianceYZ = GetNumber(record, "YZ");

        if (record.RecordType is "GPS" or "BP")
            record.CoordinateKind = "WGS84 latitude/longitude + ellipsoid height";
        else if (record.Northing.HasValue || record.Easting.HasValue || record.Elevation.HasValue)
            record.CoordinateKind = "Grid N/E/EL; unit depends on MO/UN";
        else if (record.DeltaX.HasValue || record.DeltaY.HasValue || record.DeltaZ.HasValue)
            record.CoordinateKind = "Geocentric GNSS vector";
        else if (record.RecordType is "SS" or "TR" or "BD" or "BR" or "FD" or "FR")
            record.CoordinateKind = "Raw total-station observation; not reduced to coordinates";
        else
            record.CoordinateKind = "Metadata or raw observation";
    }

    private static bool TryParseFieldToken(string token, out string code, out string value)
    {
        foreach (string candidate in KnownFieldCodes)
        {
            if (!token.StartsWith(candidate, StringComparison.OrdinalIgnoreCase))
                continue;

            string remainder = token.Substring(candidate.Length);
            if (candidate.Length == 1 && remainder.Length > 0 &&
                !char.IsWhiteSpace(token[candidate.Length]) &&
                !char.IsDigit(token[candidate.Length]) &&
                token[candidate.Length] is not '+' and not '-' and not '.')
                continue;

            code = candidate.ToUpperInvariant();
            value = remainder.Trim();
            return true;
        }

        code = string.Empty;
        value = string.Empty;
        return false;
    }

    private static List<string> SplitCsvLine(string line)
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
                else
                {
                    quoted = !quoted;
                }
            }
            else if (ch == ',' && !quoted)
            {
                values.Add(current.ToString().Trim());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }
        }
        values.Add(current.ToString().Trim());
        return values;
    }

    private static string? GetField(FieldRw5Record record, string code)
    {
        return record.Fields.TryGetValue(code, out string? value) && !string.IsNullOrWhiteSpace(value)
            ? value.Trim()
            : null;
    }

    private static double? GetNumber(FieldRw5Record record, string code)
    {
        return TryGetDouble(record, code, out double value) ? value : null;
    }

    private static bool TryGetDouble(FieldRw5Record record, string code, out double value)
    {
        value = 0;
        string? raw = GetField(record, code);
        if (raw == null)
            return false;
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ||
               double.TryParse(raw, NumberStyles.Float, CultureInfo.GetCultureInfo("ru-RU"), out value);
    }

    private static bool TryGetInt(FieldRw5Record record, string code, out int value)
    {
        value = 0;
        string? raw = GetField(record, code);
        return raw != null && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }
}

public sealed class FieldRw5ParseResult
{
    public List<FieldRw5Record> Records { get; } = new();
    public List<string> Warnings { get; } = new();
    public List<string> Errors { get; } = new();
    public Dictionary<string, int> RecordTypeCounts { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> FieldCodes { get; } = new();
    public HashSet<string> UnknownRecordTypes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? JobName { get; set; }
    public string? JobDate { get; set; }
    public string? JobTime { get; set; }
    public int? DistanceUnitCode { get; set; }
    public string DistanceUnitName => DistanceUnitCode switch
    {
        0 => "Feet",
        1 => "Metres",
        2 => "US survey feet",
        _ => "Unknown (MO/UN not supplied)"
    };
    public double? ScaleFactor { get; set; }
    public int? AzimuthDirectionCode { get; set; }
}

public sealed class FieldRw5Record
{
    public int SourceLineNumber { get; set; }
    public string RecordType { get; set; } = string.Empty;
    public string RawLine { get; set; } = string.Empty;
    public bool IsKnownRecordType { get; set; }
    public Dictionary<string, string> Fields { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> UnknownTokens { get; } = new();
    public List<string> DuplicateFieldCodes { get; } = new();
    public string Notes { get; set; } = string.Empty;
    public string CoordinateKind { get; set; } = string.Empty;
    public string? PointName { get; set; }
    public string? OccupyPointName { get; set; }
    public string? ForesightPointName { get; set; }
    public double? Northing { get; set; }
    public double? Easting { get; set; }
    public double? Elevation { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public double? InstrumentHeight { get; set; }
    public double? RodHeight { get; set; }
    public double? Azimuth { get; set; }
    public string? Bearing { get; set; }
    public double? AngleRight { get; set; }
    public double? AngleLeft { get; set; }
    public double? DeflectionRight { get; set; }
    public double? DeflectionLeft { get; set; }
    public double? ZenithAngle { get; set; }
    public double? VerticalAngle { get; set; }
    public double? ChangeElevation { get; set; }
    public double? SlopeDistance { get; set; }
    public double? HorizontalDistance { get; set; }
    public double? DeltaX { get; set; }
    public double? DeltaY { get; set; }
    public double? DeltaZ { get; set; }
    public double? VarianceX { get; set; }
    public double? VarianceY { get; set; }
    public double? VarianceZ { get; set; }
    public double? CovarianceXY { get; set; }
    public double? CovarianceXZ { get; set; }
    public double? CovarianceYZ { get; set; }
}
