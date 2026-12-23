using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Core;

/// <summary>
/// Read-only reader for HCE600 survey points in ASCII DXF ENTITIES.
/// POINT, CIRCLE centers, short LINE crosshair midpoints and INSERT markers are
/// interpreted as world X=E, Y=N, Z=H. INSERT attributes supply identifiers;
/// nearby TEXT/MTEXT can supply a missing PointId.
/// </summary>
public static class Hce600DxfGroundPointReader
{
    public sealed record DxfPoint(string Id, double Easting, double Northing, double Height,
        string Layer, bool IsCheckPoint, double? HrmsMeters, double? VrmsMeters, int EntityIndex);

    public sealed record ReadResult(IReadOnlyList<DxfPoint> Points, IReadOnlyList<string> Warnings,
        string EncodingName, int PointEntities, int InsertEntities, int ExcludedLayerEntities);

    private sealed record Pair(int Code, string Value);
    private sealed record Entity(string Type, List<Pair> Data, int Index);
    private sealed record Label(double X, double Y, string Text, string Layer, int Index);
    private sealed record BlockDefinition(double BaseX, double BaseY, double BaseZ,
        IReadOnlyList<Entity> Entities);

    private static readonly string[] IdTags = { "POINTID", "POINT_ID", "ID", "NAME", "NUMBER", "NUM", "POINT", "CODE" };
    private static readonly string[] ExcludedLayerTokens =
        { "CONTOUR", "DIM", "ANNOTATION", "TEXT", "GRID", "FRAME", "BORDER", "SERVICE", "СЛУЖ", "ГОРИЗОНТ" };

    public static ReadResult Read(string path, IReadOnlyCollection<string>? includedLayers = null,
        IReadOnlyCollection<string>? excludedLayers = null, double nearbyTextRadius = 0.25)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new FileNotFoundException("DXF-файл пикетов не найден.", path);
        if (!double.IsFinite(nearbyTextRadius) || nearbyTextRadius < 0)
            throw new ArgumentOutOfRangeException(nameof(nearbyTextRadius));

        string encodingName;
        string text = Decode(File.ReadAllBytes(path), out encodingName);
        var pairs = ParsePairs(text);
        var entities = ReadEntities(pairs, "ENTITIES");
        var blocks = ReadBlockDefinitions(pairs);
        var labels = entities.Where(e => e.Type is "TEXT" or "MTEXT")
            .Select(e => TryLabel(e, out var label) ? label : null)
            .Where(x => x != null).Cast<Label>()
            .Where(x => LayerAllowed(x.Layer, includedLayers, excludedLayers)).ToArray();
        var output = new List<DxfPoint>();
        var warnings = new List<string>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int pointCount = 0, insertCount = 0, excludedCount = 0;

        for (int i = 0; i < entities.Count; i++)
        {
            Entity entity = entities[i];
            if (entity.Type is not ("POINT" or "CIRCLE" or "LINE" or "INSERT")) continue;
            if (entity.Type == "POINT") pointCount++; else if (entity.Type == "INSERT") insertCount++;
            string layer = GetString(entity.Data, 8) ?? "0";
            if (!LayerAllowed(layer, includedLayers, excludedLayers))
            {
                excludedCount++;
                continue;
            }
            if (!TryMarkerCenter(entity, out double easting, out double northing, out double height))
            {
                warnings.Add($"DXF entity #{entity.Index} ({entity.Type}) пропущена: отсутствует конечная координата или геометрия не является точечным маркером.");
                continue;
            }

            // An INSERT may reference a block whose POINT geometry is offset from
            // the block base point. Apply insertion scale, Z rotation and translation.
            if (entity.Type == "INSERT" &&
                blocks.TryGetValue(GetString(entity.Data, 2) ?? string.Empty, out var block))
            {
                var blockPoint = block.Entities.FirstOrDefault(x => TryMarkerCenter(x, out _, out _, out _));
                if (blockPoint != null)
                {
                    if (!TryMarkerCenter(blockPoint, out double localX, out double localY, out double localZ))
                    {
                        warnings.Add($"DXF INSERT entity #{entity.Index}: маркер внутри блока не содержит конечных координат.");
                        continue;
                    }
                    double sx = OptionalNumber(entity.Data, 41, 1);
                    double sy = OptionalNumber(entity.Data, 42, 1);
                    double sz = OptionalNumber(entity.Data, 43, 1);
                    double angle = OptionalNumber(entity.Data, 50, 0) * Math.PI / 180.0;
                    double dx = (localX - block.BaseX) * sx;
                    double dy = (localY - block.BaseY) * sy;
                    double dz = (localZ - block.BaseZ) * sz;
                    easting += dx * Math.Cos(angle) - dy * Math.Sin(angle);
                    northing += dx * Math.Sin(angle) + dy * Math.Cos(angle);
                    height += dz;
                }
            }

            var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (entity.Type == "INSERT")
            {
                for (int j = i + 1; j < entities.Count && entities[j].Type is "ATTRIB" or "SEQEND"; j++)
                {
                    if (entities[j].Type == "SEQEND") break;
                    string? tag = GetString(entities[j].Data, 2);
                    string? value = GetString(entities[j].Data, 1);
                    if (!string.IsNullOrWhiteSpace(tag) && value != null)
                        attributes[tag.Trim()] = value.Trim();
                }
            }

            string? id = attributes.FirstOrDefault(kv => IdTags.Contains(kv.Key, StringComparer.OrdinalIgnoreCase)).Value;
            if (string.IsNullOrWhiteSpace(id))
            {
                var nearby = labels.Select(label => new
                    {
                        Label = label,
                        Distance = Math.Sqrt(Math.Pow(label.X - easting, 2) + Math.Pow(label.Y - northing, 2))
                    })
                    .Where(x => x.Distance <= nearbyTextRadius)
                    .OrderBy(x => x.Distance).ThenBy(x => x.Label.Index).ToArray();
                if (nearby.Length > 0 &&
                    (nearby.Length == 1 || nearby[1].Distance - nearby[0].Distance > 1e-9))
                    id = nearby[0].Label.Text.Trim();
                else if (nearby.Length > 1 && Math.Abs(nearby[1].Distance - nearby[0].Distance) <= 1e-9)
                    warnings.Add($"DXF entity #{entity.Index}: неоднозначная ближайшая подпись TEXT/MTEXT; PointId не назначен.");
            }
            if (string.IsNullOrWhiteSpace(id))
            {
                warnings.Add($"DXF entity #{entity.Index}: нет PointId в ATTRIB или однозначной подписи TEXT/MTEXT; точка пропущена.");
                continue;
            }
            id = id.Trim();
            if (!seenIds.Add(id))
            {
                warnings.Add($"DXF: повторяющийся PointId «{id}»; повторная точка пропущена.");
                continue;
            }

            string classification = attributes.FirstOrDefault(kv =>
                kv.Key.Equals("CLASS", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.Equals("TYPE", StringComparison.OrdinalIgnoreCase) ||
                kv.Key.Equals("STATUS", StringComparison.OrdinalIgnoreCase)).Value ?? layer;
            bool isCheck = Contains(classification, "CHECK", "CONTROL", "КОНТР", "РОВЕР");
            double? hrms = TryAttributeNumber(attributes, "HRMS", "HRMS_M", "HORIZONTAL_RMS");
            double? vrms = TryAttributeNumber(attributes, "VRMS", "VRMS_M", "VERTICAL_RMS");
            output.Add(new DxfPoint(id, easting, northing, height, layer, isCheck, hrms, vrms, entity.Index));
        }

        return new ReadResult(output, warnings, encodingName, pointCount, insertCount, excludedCount);
    }

    private static bool TryMarkerCenter(Entity entity, out double x, out double y, out double z)
    {
        x = y = z = 0;
        if (entity.Type is "POINT" or "CIRCLE" or "INSERT")
        {
            if (!TryCoordinate(entity.Data, 10, out x) || !TryCoordinate(entity.Data, 20, out y))
                return false;
            z = OptionalNumber(entity.Data, 30, 0);
            return entity.Type == "CIRCLE" || TryCoordinate(entity.Data, 30, out z);
        }
        if (entity.Type == "LINE")
        {
            if (!TryCoordinate(entity.Data, 10, out double x1) ||
                !TryCoordinate(entity.Data, 20, out double y1) ||
                !TryCoordinate(entity.Data, 11, out double x2) ||
                !TryCoordinate(entity.Data, 21, out double y2))
                return false;
            double z1 = OptionalNumber(entity.Data, 30, 0);
            double z2 = OptionalNumber(entity.Data, 31, z1);
            double length = Math.Sqrt(Math.Pow(x2 - x1, 2) + Math.Pow(y2 - y1, 2));
            if (!double.IsFinite(length) || length <= 1e-6 || length > 2.0) return false;
            x = (x1 + x2) * 0.5;
            y = (y1 + y2) * 0.5;
            z = (z1 + z2) * 0.5;
            return double.IsFinite(z);
        }
        return false;
    }

    private static string Decode(byte[] bytes, out string encodingName)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try
        {
            string utf8 = new UTF8Encoding(false, true).GetString(bytes);
            if (utf8.IndexOf('\uFFFD') < 0) { encodingName = "UTF-8"; return utf8; }
        }
        catch (DecoderFallbackException) { }
        encodingName = "Windows-1251";
        return Encoding.GetEncoding(1251, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetString(bytes);
    }

    private static List<Pair> ParsePairs(string text)
    {
        string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var result = new List<Pair>();
        for (int i = 0; i + 1 < lines.Length; i += 2)
        {
            if (!int.TryParse(lines[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int code))
                continue;
            result.Add(new Pair(code, lines[i + 1].TrimEnd()));
        }
        return result;
    }

    private static List<Entity> ReadEntities(IReadOnlyList<Pair> pairs, string sectionName)
    {
        var result = new List<Entity>();
        bool inEntities = false;
        for (int i = 0; i < pairs.Count;)
        {
            if (pairs[i].Code == 0 && pairs[i].Value.Equals("SECTION", StringComparison.OrdinalIgnoreCase))
            {
                inEntities = i + 1 < pairs.Count && pairs.Skip(i + 1).Take(2)
                    .Any(p => p.Code == 2 && p.Value.Equals(sectionName, StringComparison.OrdinalIgnoreCase));
                i++;
                continue;
            }
            if (pairs[i].Code == 0 && pairs[i].Value.Equals("ENDSEC", StringComparison.OrdinalIgnoreCase))
            {
                inEntities = false;
                i++;
                continue;
            }
            if (!inEntities || pairs[i].Code != 0) { i++; continue; }
            string type = pairs[i].Value.Trim().ToUpperInvariant();
            int start = i++;
            var data = new List<Pair>();
            while (i < pairs.Count && pairs[i].Code != 0) data.Add(pairs[i++]);
            result.Add(new Entity(type, data, result.Count + 1));
        }
        return result;
    }

    private static Dictionary<string, BlockDefinition> ReadBlockDefinitions(IReadOnlyList<Pair> pairs)
    {
        var section = ReadEntities(pairs, "BLOCKS");
        var blocks = new Dictionary<string, BlockDefinition>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < section.Count; i++)
        {
            if (section[i].Type != "BLOCK") continue;
            Entity header = section[i];
            string? name = GetString(header.Data, 2);
            if (string.IsNullOrWhiteSpace(name)) continue;
            double bx = OptionalNumber(header.Data, 10, 0);
            double by = OptionalNumber(header.Data, 20, 0);
            double bz = OptionalNumber(header.Data, 30, 0);
            var contents = new List<Entity>();
            for (int j = i + 1; j < section.Count && section[j].Type != "ENDBLK"; j++)
                contents.Add(section[j]);
            blocks[name] = new BlockDefinition(bx, by, bz, contents);
        }
        return blocks;
    }

    private static double OptionalNumber(IReadOnlyList<Pair> data, int code, double fallback)
    {
        string? raw = GetString(data, code);
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) &&
            double.IsFinite(value) ? value : fallback;
    }

    private static bool TryLabel(Entity entity, out Label label)
    {
        label = null!;
        if (!TryCoordinate(entity.Data, 10, out double x) ||
            !TryCoordinate(entity.Data, 20, out double y)) return false;
        string value = string.Concat(entity.Data.Where(p => p.Code is 1 or 3).Select(p => p.Value)).Trim();
        if (value.Length == 0) return false;
        label = new Label(x, y, value, GetString(entity.Data, 8) ?? "0", entity.Index);
        return true;
    }

    private static bool LayerAllowed(string layer, IReadOnlyCollection<string>? included,
        IReadOnlyCollection<string>? excluded)
    {
        if (included is { Count: > 0 } && !included.Contains(layer, StringComparer.OrdinalIgnoreCase))
            return false;
        if (excluded?.Contains(layer, StringComparer.OrdinalIgnoreCase) == true) return false;
        return !ExcludedLayerTokens.Any(token => layer.Contains(token, StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryCoordinate(IReadOnlyList<Pair> data, int code, out double value)
    {
        string? raw = GetString(data, code);
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
            double.IsFinite(value);
    }

    private static string? GetString(IReadOnlyList<Pair> data, int code) =>
        data.FirstOrDefault(p => p.Code == code)?.Value;

    private static double? TryAttributeNumber(IReadOnlyDictionary<string, string> attributes, params string[] names)
    {
        foreach (string name in names)
            if (attributes.TryGetValue(name, out string? raw) &&
                double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) &&
                double.IsFinite(value) && value >= 0) return value;
        return null;
    }

    private static bool Contains(string value, params string[] tokens) =>
        tokens.Any(t => value.Contains(t, StringComparison.OrdinalIgnoreCase));
}
