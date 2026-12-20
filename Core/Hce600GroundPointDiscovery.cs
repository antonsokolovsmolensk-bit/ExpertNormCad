using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Core;

/// <summary>
/// Read-only discovery of survey point sidecars that may support a local landing/ground surface.
/// Discovery is deliberately conservative: image-pose files are excluded, coordinate columns
/// must be explicit, and no CRS or ground classification is inferred from numeric values alone.
/// </summary>
public static class Hce600GroundPointDiscovery
{
    private static readonly HashSet<string> CandidateExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".csv", ".txt", ".tsv" };

    public static DiscoveryResult Scan(string sourceRoot)
    {
        if (string.IsNullOrWhiteSpace(sourceRoot) || !Directory.Exists(sourceRoot))
            throw new DirectoryNotFoundException("Каталог исходной задачи не найден.");

        var result = new DiscoveryResult { SourceRoot = Path.GetFullPath(sourceRoot) };
        foreach (string path in Directory.EnumerateFiles(sourceRoot, "*", SearchOption.AllDirectories))
        {
            if (!CandidateExtensions.Contains(Path.GetExtension(path))) continue;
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
                var headers = Split(lines[0], delimiter).Select(Normalize).ToArray();
                int e = Find(headers, "easting", "east", "e", "x", "locale", "localx");
                int n = Find(headers, "northing", "north", "n", "y", "localn", "localy");
                int h = Find(headers, "elevation", "height", "altitude", "h", "z", "localh", "localz");
                int id = Find(headers, "pointid", "pointname", "name", "id", "number", "номер", "имя", "код");
                int code = Find(headers, "code", "class", "classification", "featurecode", "description", "тип", "класс");
                if (e < 0 || n < 0 || h < 0 || id < 0) continue;

                int parsed = 0, valid = 0, ground = 0, check = 0, unknown = 0;
                foreach (string line in lines.Skip(1))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    parsed++;
                    var values = Split(line, delimiter);
                    if (e >= values.Count || n >= values.Count || h >= values.Count) continue;
                    if (!TryNumber(values[e], out _) || !TryNumber(values[n], out _) || !TryNumber(values[h], out _)) continue;
                    valid++;
                    string label = code >= 0 && code < values.Count ? values[code] : string.Empty;
                    string normalizedLabel = Normalize(label);
                    if (ContainsAny(normalizedLabel, "ground", "terrain", "earth", "грунт", "земля", "поверхность", "отметказемли"))
                        ground++;
                    else if (ContainsAny(normalizedLabel, "check", " контроль", "контроль", "ровер", "checkpoint", "контр"))
                        check++;
                    else unknown++;
                }
                if (!suggestiveName && valid == 0) continue;
                result.Files.Add(new DiscoveredPointFile
                {
                    Path = Path.GetFullPath(path),
                    PointCount = valid,
                    ParsedRows = parsed,
                    GroundLabelCount = ground,
                    CheckPointLabelCount = check,
                    UnknownLabelCount = unknown,
                    EastingColumn = headers[e],
                    NorthingColumn = headers[n],
                    HeightColumn = headers[h],
                    IdColumn = headers[id],
                    ClassificationColumn = code >= 0 ? headers[code] : null,
                    HasExplicitGroundLabels = ground > 0,
                    Status = "DISCOVERED_NOT_YET_USABLE",
                    Note = "Требуется подтвердить локальную CRS/единицы/вертикальный датум и назначение точек. Файл не изменён; точки не подмешаны в поверхность."
                });
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is DecoderFallbackException)
            {
                result.Warnings.Add(Path.GetFileName(path) + ": " + ex.Message);
            }
        }
        return result;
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
        char[] candidates = { '\\t', ';', ',', '|' };
        return candidates.Select(c => (c, Count: header.Count(x => x == c)))
            .OrderByDescending(x => x.Count).First().Count > 0
            ? candidates.Select(c => (c, Count: header.Count(x => x == c))).OrderByDescending(x => x.Count).First().c
            : ',';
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

public sealed class DiscoveryResult
{
    public string SourceRoot { get; set; } = string.Empty;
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
    public string EastingColumn { get; set; } = string.Empty;
    public string NorthingColumn { get; set; } = string.Empty;
    public string HeightColumn { get; set; } = string.Empty;
    public string IdColumn { get; set; } = string.Empty;
    public string? ClassificationColumn { get; set; }
    public bool HasExplicitGroundLabels { get; set; }
    public string Status { get; set; } = string.Empty;
    public string Note { get; set; } = string.Empty;
}
