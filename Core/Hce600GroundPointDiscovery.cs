using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Core;

/// <summary>
/// Read-only discovery and quality-gated extraction of explicit HCE600 ground control points.
/// Coordinates and elevations are preserved exactly as supplied: no CRS conversion, datum shift,
/// axis swap, or pole-height correction is performed.
/// </summary>
public static class Hce600GroundPointDiscovery
{
    private static readonly HashSet<string> CandidateExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".csv", ".txt", ".tsv" };

    public static DiscoveryResult Scan(string sourceRoot, GroundPointDiscoverySettings? settings = null)
    {
        if (string.IsNullOrWhiteSpace(sourceRoot) || !Directory.Exists(sourceRoot))
            throw new DirectoryNotFoundException("Каталог исходной задачи не найден.");
        return ScanPaths(Path.GetFullPath(sourceRoot),
            Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories), settings);
    }

    public static DiscoveryResult ScanFile(string filePath, GroundPointDiscoverySettings? settings = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            throw new FileNotFoundException("Файл пикетов не найден.", filePath);
        string fullPath = Path.GetFullPath(filePath);
        return ScanPaths(Path.GetDirectoryName(fullPath)!, new[] { fullPath }, settings);
    }

    private static DiscoveryResult ScanPaths(string sourceRoot, IEnumerable<string> candidatePaths,
        GroundPointDiscoverySettings? settings)
    {
        settings ??= new GroundPointDiscoverySettings();
        settings.Validate();

        var result = new DiscoveryResult { SourceRoot = Path.GetFullPath(sourceRoot) };
        foreach (string path in candidatePaths)
        {
            string extension = Path.GetExtension(path);
            if (extension.Equals(".dxf", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var dxf = Hce600DxfGroundPointReader.Read(path,
                        includedLayers: settings.DxfIncludedLayers,
                        excludedLayers: settings.DxfExcludedLayers,
                        nearbyTextRadius: settings.DxfNearbyTextRadius);
                    int acceptedGround = 0, acceptedCheck = 0;
                    foreach (var item in dxf.Points)
                    {
                        var point = new Hce600GroundControlPoint
                        {
                            Id = item.Id,
                            Easting = item.Easting,
                            Northing = item.Northing,
                            GroundElevation = item.Height,
                            HrmsMeters = item.HrmsMeters ?? 0,
                            VrmsMeters = item.VrmsMeters ?? 0,
                            QualityMetricsAvailable = item.HrmsMeters.HasValue && item.VrmsMeters.HasValue,
                            Classification = item.Layer + (item.IsCheckPoint ? "|CHECK" : "|GROUND"),
                            SourceFilePath = Path.GetFullPath(path),
                            SourceRowNumber = item.EntityIndex,
                            HeightIsGroundElevation = true,
                            PoleHeightCorrectionApplied = false,
                            CoordinateReferenceStatus = "UNVERIFIED"
                        };
                        if (item.IsCheckPoint) { result.CheckPoints.Add(point); acceptedCheck++; }
                        else { result.GroundPoints.Add(point); acceptedGround++; }
                    }
                    result.Warnings.AddRange(dxf.Warnings.Select(w => Path.GetFileName(path) + ": " + w));
                    if (dxf.Points.Count > 0)
                    {
                        result.Files.Add(new DiscoveredPointFile
                        {
                            Path = Path.GetFullPath(path),
                            PointCount = dxf.Points.Count,
                            ParsedRows = dxf.PointEntities + dxf.InsertEntities,
                            AcceptedGroundPointCount = acceptedGround,
                            AcceptedCheckPointCount = acceptedCheck,
                            IdColumn = "ATTRIB/TEXT/MTEXT",
                            EastingColumn = "DXF X",
                            NorthingColumn = "DXF Y",
                            HeightColumn = "DXF Z",
                            ClassificationColumn = "DXF layer / attributes",
                            HasExplicitGroundLabels = acceptedGround > 0,
                            Status = "READY_DXF_POINTS",
                            Note = $"DXF {dxf.EncodingName}; POINT={dxf.PointEntities}; INSERT={dxf.InsertEntities}; excluded layers={dxf.ExcludedLayerEntities}. X=E, Y=N, Z=H; no pole-height correction. Quality metrics are used only when explicitly present in block attributes."
                        });
                    }
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                                           ex is DecoderFallbackException || ex is InvalidDataException)
                {
                    result.Warnings.Add(Path.GetFileName(path) + ": DXF: " + ex.Message);
                }
                continue;
            }
            if (!CandidateExtensions.Contains(extension)) continue;
            string fileName = Path.GetFileName(path);
            if (fileName.Equals("posFile_NE.txt", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("posFile.txt", StringComparison.OrdinalIgnoreCase) ||
                fileName.Equals("camera.txt", StringComparison.OrdinalIgnoreCase)) continue;

            string stem = Path.GetFileNameWithoutExtension(path);
            bool suggestiveName = new[] { "point", "control", "ground", "survey", "topo", "stake", "разбив", "точ", "съем", "съём" }
                .Any(token => stem.Contains(token, StringComparison.OrdinalIgnoreCase));
            try
            {
                var lines = File.ReadLines(path).Take(5001).ToArray();
                if (lines.Length < 2 || lines.Length > 5000) continue;
                char delimiter = DetectDelimiter(lines[0]);
                var rawHeaders = Split(lines[0], delimiter);
                var headers = rawHeaders.Select(Normalize).ToArray();
                int e = Find(headers, "easting", "east", "e", "x", "locale", "localx");
                int n = Find(headers, "northing", "north", "n", "y", "localn", "localy");
                int h = Find(headers, "elevation", "height", "altitude", "h", "z", "localh", "localz");
                int id = Find(headers, "pointid", "pointname", "name", "id", "number", "номер", "имя", "код");
                int code = Find(headers, "code", "class", "classification", "featurecode", "description", "тип", "класс");
                if (e < 0 || n < 0 || h < 0 || id < 0) continue;

                int hrms = FindMetricColumn(headers, "hrms", "horizontalrms", "horizontalaccuracy", "planaccuracy");
                int vrms = FindMetricColumn(headers, "vrms", "verticalrms", "verticalaccuracy", "heightaccuracy");
                MetricUnit hrmsUnit = hrms >= 0 ? ReadMetricUnit(rawHeaders[hrms]) : MetricUnit.Unknown;
                MetricUnit vrmsUnit = vrms >= 0 ? ReadMetricUnit(rawHeaders[vrms]) : MetricUnit.Unknown;

                int parsed = 0, valid = 0, ground = 0, check = 0, unknown = 0, accepted = 0, acceptedChecks = 0;
                foreach (string line in lines.Skip(1))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    parsed++;
                    var values = Split(line, delimiter);
                    if (e >= values.Count || n >= values.Count || h >= values.Count || id >= values.Count) continue;
                    if (!TryNumber(values[e], out double east) ||
                        !TryNumber(values[n], out double north) ||
                        !TryNumber(values[h], out double elevation)) continue;
                    valid++;

                    string label = code >= 0 && code < values.Count ? values[code] : string.Empty;
                    string normalizedLabel = Normalize(label);
                    bool isGround = ContainsAny(normalizedLabel, "ground", "terrain", "earth", "грунт", "земля", "поверхность", "отметказемли");
                    if (isGround) ground++;
                    else if (ContainsAny(normalizedLabel, "check", "контроль", "ровер", "checkpoint", "контр")) check++;
                    else unknown++;

                    bool isCheck = ContainsAny(normalizedLabel, "check", "контроль", "ровер", "checkpoint", "контр");
                    if ((!isGround && !isCheck) || hrms < 0 || vrms < 0 ||
                        hrmsUnit == MetricUnit.Unknown || vrmsUnit == MetricUnit.Unknown ||
                        hrms >= values.Count || vrms >= values.Count ||
                        !TryNumber(values[hrms], out double rawHrms) ||
                        !TryNumber(values[vrms], out double rawVrms))
                        continue;

                    double hrmsM = ToMeters(rawHrms, hrmsUnit);
                    double vrmsM = ToMeters(rawVrms, vrmsUnit);
                    if (!double.IsFinite(hrmsM) || !double.IsFinite(vrmsM) || hrmsM < 0 || vrmsM < 0)
                        continue;
                    // Ground anchors are quality-gated. Independent check points are retained
                    // regardless of their reported accuracy so validation is not selection-biased.
                    if (isGround && (!(hrmsM < settings.MaximumHrmsMeters) ||
                        !(vrmsM < settings.MaximumVrmsMetersExclusive))) continue;

                    string pointId = values[id].Trim();
                    if (pointId.Length == 0) continue;
                    var point = new Hce600GroundControlPoint
                    {
                        Id = pointId,
                        Easting = east,
                        Northing = north,
                        GroundElevation = elevation,
                        HrmsMeters = hrmsM,
                        VrmsMeters = vrmsM,
                        QualityMetricsAvailable = true,
                        Classification = label.Trim(),
                        SourceFilePath = Path.GetFullPath(path),
                        SourceRowNumber = parsed + 1,
                        HeightIsGroundElevation = true,
                        PoleHeightCorrectionApplied = false,
                        CoordinateReferenceStatus = "UNVERIFIED"
                    };
                    if (isGround) { result.GroundPoints.Add(point); accepted++; }
                    else { result.CheckPoints.Add(point); acceptedChecks++; }
                }

                if (!suggestiveName && valid == 0) continue;
                string status = hrms < 0 || vrms < 0 ? "MISSING_HRMS_VRMS_COLUMNS" :
                    hrmsUnit == MetricUnit.Unknown || vrmsUnit == MetricUnit.Unknown ? "UNKNOWN_ACCURACY_UNITS" :
                    accepted > 0 ? "READY_STRUCTURED_POINTS" : "NO_POINTS_PASSED_QUALITY_FILTER";
                result.Files.Add(new DiscoveredPointFile
                {
                    Path = Path.GetFullPath(path),
                    PointCount = valid,
                    ParsedRows = parsed,
                    GroundLabelCount = ground,
                    CheckPointLabelCount = check,
                    UnknownLabelCount = unknown,
                    AcceptedGroundPointCount = accepted,
                    AcceptedCheckPointCount = acceptedChecks,
                    EastingColumn = rawHeaders[e],
                    NorthingColumn = rawHeaders[n],
                    HeightColumn = rawHeaders[h],
                    IdColumn = rawHeaders[id],
                    ClassificationColumn = code >= 0 ? rawHeaders[code] : null,
                    HrmsColumn = hrms >= 0 ? rawHeaders[hrms] : null,
                    VrmsColumn = vrms >= 0 ? rawHeaders[vrms] : null,
                    HasExplicitGroundLabels = ground > 0,
                    Status = status,
                    Note = "Координаты и H сохранены без преобразований. Высота трактуется как отметка грунта; высота вехи повторно не вычитается. CRS/единицы координат/вертикальный датум остаются непроверенными."
                });
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is DecoderFallbackException)
            {
                result.Warnings.Add(Path.GetFileName(path) + ": " + ex.Message);
            }
        }

        result.Status = result.GroundPoints.Count > 0 ? "READY_STRUCTURED_POINTS" : "NO_GROUND_POINTS_OPTIONAL";
        result.CanContinueWithoutGroundPoints = result.GroundPoints.Count == 0;
        result.QualityProfile = new GroundPointQualityProfile
        {
            MaximumHrmsMetersExclusive = settings.MaximumHrmsMeters,
            MaximumVrmsMetersExclusive = settings.MaximumVrmsMetersExclusive
        };
        return result;
    }

    private enum MetricUnit { Unknown, Meters, Centimeters, Millimeters }

    private static double ToMeters(double value, MetricUnit unit) => unit switch
    {
        MetricUnit.Meters => value,
        MetricUnit.Centimeters => value / 100.0,
        MetricUnit.Millimeters => value / 1000.0,
        _ => double.NaN
    };

    private static MetricUnit ReadMetricUnit(string header)
    {
        string normalized = Normalize(header);
        if (normalized.EndsWith("mm", StringComparison.Ordinal)) return MetricUnit.Millimeters;
        if (normalized.EndsWith("cm", StringComparison.Ordinal)) return MetricUnit.Centimeters;
        if (normalized.EndsWith("m", StringComparison.Ordinal)) return MetricUnit.Meters;
        return MetricUnit.Unknown;
    }

    private static int FindMetricColumn(IReadOnlyList<string> headers, params string[] aliases)
    {
        for (int i = 0; i < headers.Count; i++)
            if (aliases.Any(a => headers[i] == Normalize(a) ||
                headers[i].StartsWith(Normalize(a), StringComparison.Ordinal) &&
                headers[i].Length > Normalize(a).Length))
                return i;
        return -1;
    }

    private static bool ContainsAny(string value, params string[] tokens) =>
        tokens.Any(t => value.Contains(Normalize(t), StringComparison.OrdinalIgnoreCase));

    private static int Find(IReadOnlyList<string> headers, params string[] names)
    {
        for (int i = 0; i < headers.Count; i++)
            if (names.Any(n => headers[i] == Normalize(n))) return i;
        return -1;
    }

    private static string Normalize(string value) =>
        new string((value ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static bool TryNumber(string raw, out double value) =>
        double.TryParse((raw ?? string.Empty).Trim(), NumberStyles.Float | NumberStyles.AllowThousands,
            CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

    private static char DetectDelimiter(string header)
    {
        char[] candidates = { '\t', ';', ',', '|' };
        var best = candidates.Select(c => (Delimiter: c, Count: header.Count(x => x == c)))
            .OrderByDescending(x => x.Count).First();
        return best.Count > 0 ? best.Delimiter : ',';
    }

    private static List<string> Split(string line, char delimiter)
    {
        var values = new List<string>();
        var current = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (ch == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"') { current.Append('"'); i++; }
                else quoted = !quoted;
            }
            else if (ch == delimiter && !quoted) { values.Add(current.ToString().Trim()); current.Clear(); }
            else current.Append(ch);
        }
        values.Add(current.ToString().Trim());
        return values;
    }
}

public sealed class GroundPointDiscoverySettings
{
    /// <summary>Maximum HRMS in metres; accepted points must be strictly below this value.</summary>
    public double MaximumHrmsMeters { get; set; } = 0.08;
    /// <summary>VRMS limit in metres; accepted points must be strictly below 0.10 m.</summary>
    public double MaximumVrmsMetersExclusive { get; set; } = 0.10;
    public double DxfNearbyTextRadius { get; set; } = 0.25;
    public HashSet<string> DxfExcludedLayers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Optional DXF allow-list selected by the user; null/empty keeps all non-service layers.</summary>
    public HashSet<string>? DxfIncludedLayers { get; set; }

    public void Validate()
    {
        if (!double.IsFinite(MaximumHrmsMeters) || MaximumHrmsMeters <= 0 ||
            !double.IsFinite(MaximumVrmsMetersExclusive) ||
            Math.Abs(MaximumVrmsMetersExclusive - 0.10) > 1e-12 ||
            !double.IsFinite(DxfNearbyTextRadius) || DxfNearbyTextRadius < 0 ||
            DxfExcludedLayers == null)
            throw new ArgumentOutOfRangeException(nameof(MaximumHrmsMeters),
                "HRMS должен быть положительным конечным порогом; VRMS для HCE600 фиксирован на строгом пределе 0,10 м.");
    }
}

public sealed class GroundPointQualityProfile
{
    public double MaximumHrmsMetersExclusive { get; init; }
    public double MaximumVrmsMetersExclusive { get; init; }
}

public sealed class Hce600GroundControlPoint
{
    public string Id { get; init; } = string.Empty;
    public double Easting { get; init; }
    public double Northing { get; init; }
    public double GroundElevation { get; init; }
    public double HrmsMeters { get; init; }
    public double VrmsMeters { get; init; }
    public bool QualityMetricsAvailable { get; init; } = true;
    public string Classification { get; init; } = string.Empty;
    public string SourceFilePath { get; init; } = string.Empty;
    public int SourceRowNumber { get; init; }
    public bool HeightIsGroundElevation { get; init; }
    public bool PoleHeightCorrectionApplied { get; init; }
    public string CoordinateReferenceStatus { get; init; } = "UNVERIFIED";
}

public sealed class DiscoveryResult
{
    public string SourceRoot { get; set; } = string.Empty;
    public string Status { get; set; } = "NO_GROUND_POINTS_OPTIONAL";
    public bool CanContinueWithoutGroundPoints { get; set; } = true;
    public GroundPointQualityProfile QualityProfile { get; set; } = new();
    public List<Hce600GroundControlPoint> GroundPoints { get; } = new();
    public List<Hce600GroundControlPoint> CheckPoints { get; } = new();
    public List<DiscoveredPointFile> Files { get; } = new();
    public List<string> Warnings { get; } = new();
}

public sealed class DiscoveredPointFile
{
    public string Path { get; set; } = string.Empty;
    public int PointCount { get; set; }
    public int ParsedRows { get; set; }
    public int GroundLabelCount { get; set; }
    public int CheckPointLabelCount { get; set; }
    public int UnknownLabelCount { get; set; }
    public int AcceptedGroundPointCount { get; set; }
    public int AcceptedCheckPointCount { get; set; }
    public string EastingColumn { get; set; } = string.Empty;
    public string NorthingColumn { get; set; } = string.Empty;
    public string HeightColumn { get; set; } = string.Empty;
    public string IdColumn { get; set; } = string.Empty;
    public string? ClassificationColumn { get; set; }
    public string? HrmsColumn { get; set; }
    public string? VrmsColumn { get; set; }
    public bool HasExplicitGroundLabels { get; set; }
    public string Status { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;
}
