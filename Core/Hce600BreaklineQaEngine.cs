using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace ExpertNormCAD.Core;

/// <summary>
/// QA for explicitly confirmed DXF breakline layers only.
/// Generic polylines are never auto-promoted to breaklines.
/// </summary>
public static class Hce600BreaklineQaEngine
{
    public const string AlgorithmVersion = "hce600-confirmed-breakline-qa-v2";

    public sealed record Feature(string Layer, string EntityType, bool IsClosed,
        IReadOnlyList<(double X, double Y, double Z)> Vertices);

    public sealed record LayerMetrics(string Layer, int FeatureCount, int VertexCount,
        int SegmentCount, int ZeroLengthSegments, int DuplicateConsecutiveVertices,
        int NonFiniteVertices, int ClosedFeatures, double TotalLength,
        double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ);

    public sealed record Result(string Status, string SourcePath, string ReportPath,
        string[] ConfirmedLayers, int FeatureCount, int UnsupportedEntityCount,
        LayerMetrics[] Layers, string[] Warnings);

    public static Result AuditDxf(string dxfPath, IReadOnlyCollection<string> confirmedLayerNames,
        string reportPath)
    {
        if (string.IsNullOrWhiteSpace(dxfPath)) throw new ArgumentException("DXF path is required.", nameof(dxfPath));
        if (string.IsNullOrWhiteSpace(reportPath)) throw new ArgumentException("Report path is required.", nameof(reportPath));
        string source = Path.GetFullPath(dxfPath);
        string report = Path.GetFullPath(reportPath);
        if (!File.Exists(source)) throw new FileNotFoundException("Breakline DXF not found.", source);
        if (string.Equals(source, report, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Breakline QA report must not overwrite DXF source.");

        var layers = new HashSet<string>((confirmedLayerNames ?? Array.Empty<string>())
            .Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()), StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        if (layers.Count == 0)
        {
            warnings.Add("Нет явно подтверждённых слоёв breaklines; общие DXF LINE/POLYLINE не классифицируются автоматически.");
            return WriteResult("NOT_AVAILABLE", source, report, Array.Empty<string>(), 0, 0,
                Array.Empty<LayerMetrics>(), warnings);
        }

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var features = new List<Feature>();
        int unsupported = 0;
        using var reader = new StreamReader(source, Encoding.GetEncoding(1251), true, 1 << 16);
        string? codeLine;
        string? entity = null;
        string layer = "0";
        bool closed = false, hasElevation = false;
        double elevation = 0;
        var vertices = new List<(double X, double Y, double Z)>();
        var legacyVertices = new List<(double X, double Y, double Z)>();
        bool legacyPolylineActive = false, legacyPolylineClosed = false;
        string legacyPolylineLayer = string.Empty;
        double x = 0, y = 0, z = 0, x2 = 0, y2 = 0, z2 = 0;
        bool hasX = false, hasY = false, hasZ = false, hasX2 = false, hasY2 = false, hasZ2 = false;

        void Flush()
        {
            if (entity == "LWPOLYLINE" && layers.Contains(layer))
            {
                if (hasX && hasY) vertices.Add((x, y, hasZ ? z : hasElevation ? elevation : double.NaN));
                if (vertices.Count >= 2)
                    features.Add(new Feature(layer, entity, closed, vertices.ToArray()));
            }
            else if (entity == "LINE" && layers.Contains(layer))
            {
                if (hasX && hasY && hasX2 && hasY2)
                    features.Add(new Feature(layer, entity, false, new[]
                    {
                        (x, y, hasZ ? z : double.NaN), (x2, y2, hasZ2 ? z2 : double.NaN)
                    }));
                else unsupported++;
            }
            else if (entity == "POLYLINE" && layers.Contains(layer))
            {
                if (legacyPolylineActive) unsupported++;
                legacyVertices.Clear();
                legacyPolylineActive = true;
                legacyPolylineLayer = layer;
                legacyPolylineClosed = closed;
            }
            else if (entity == "VERTEX")
            {
                if (legacyPolylineActive && hasX && hasY)
                    legacyVertices.Add((x, y, hasZ ? z : double.NaN));
                else if (legacyPolylineActive)
                    unsupported++;
            }
            else if (entity == "SEQEND" && legacyPolylineActive)
            {
                if (legacyVertices.Count >= 2)
                    features.Add(new Feature(legacyPolylineLayer, "POLYLINE", legacyPolylineClosed,
                        legacyVertices.ToArray()));
                else
                    unsupported++;
                legacyVertices.Clear();
                legacyPolylineActive = false;
                legacyPolylineClosed = false;
                legacyPolylineLayer = string.Empty;
            }
            else if ((entity is "SPLINE" or "3DFACE") && layers.Contains(layer))
                unsupported++;
            vertices.Clear();
            hasX = hasY = hasZ = hasX2 = hasY2 = hasZ2 = false;
            x = y = z = x2 = y2 = z2 = 0;
            closed = false;
            elevation = 0;
            hasElevation = false;
        }

        while ((codeLine = reader.ReadLine()) != null)
        {
            string? valueLine = reader.ReadLine();
            if (valueLine == null) break;
            string code = codeLine.Trim(), value = valueLine.Trim();
            if (code == "0")
            {
                Flush();
                entity = value.ToUpperInvariant();
                layer = "0";
                continue;
            }
            if (entity == null) continue;
            if (code == "8") { layer = value; continue; }
            if (entity == "POLYLINE")
            {
                if (code == "70" && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int legacyFlags))
                    closed = (legacyFlags & 1) != 0;
            }
            else if (entity == "VERTEX")
            {
                if (code == "10" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double vx)) { x = vx; hasX = true; }
                else if (code == "20" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double vy)) { y = vy; hasY = true; }
                else if (code == "30" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double vz)) { z = vz; hasZ = true; }
            }
            else if (entity == "LWPOLYLINE")
            {
                if (code == "70" && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int flags))
                    closed = (flags & 1) != 0;
                else if (code == "38" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double elev))
                { elevation = elev; hasElevation = true; }
                else if (code == "10" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double px))
                {
                    if (hasX && hasY) vertices.Add((x, y, hasZ ? z : elevation));
                    x = px; hasX = true; hasY = false; hasZ = false; z = 0;
                }
                else if (code == "20" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double py))
                { y = py; hasY = true; }
                else if (code == "30" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double pz))
                { z = pz; hasZ = true; }
            }
            else if (entity == "LINE")
            {
                if (code == "10" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double a)) { x = a; hasX = true; }
                else if (code == "20" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double b)) { y = b; hasY = true; }
                else if (code == "30" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double c)) { z = c; hasZ = true; }
                else if (code == "11" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) { x2 = d; hasX2 = true; }
                else if (code == "21" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double e)) { y2 = e; hasY2 = true; }
                else if (code == "31" && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double f)) { z2 = f; hasZ2 = true; }
            }
        }
        Flush();
        if (legacyPolylineActive)
        {
            // Missing SEQEND is malformed/truncated input: never silently certify it.
            unsupported++;
            legacyPolylineActive = false;
        }

        var metrics = new List<LayerMetrics>();
        foreach (var group in features.GroupBy(f => f.Layer, StringComparer.OrdinalIgnoreCase))
        {
            int vertexCount = 0, segments = 0, zero = 0, duplicate = 0, nonFinite = 0, closedCount = 0;
            double totalLength = 0;
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
            foreach (var feature in group)
            {
                if (feature.IsClosed) closedCount++;
                var pts = feature.Vertices;
                vertexCount += pts.Count;
                foreach (var p in pts)
                {
                    if (!double.IsFinite(p.X) || !double.IsFinite(p.Y)) { nonFinite++; continue; }
                    minX = Math.Min(minX, p.X); minY = Math.Min(minY, p.Y);
                    maxX = Math.Max(maxX, p.X); maxY = Math.Max(maxY, p.Y);
                    if (double.IsFinite(p.Z)) { minZ = Math.Min(minZ, p.Z); maxZ = Math.Max(maxZ, p.Z); }
                    else nonFinite++;
                }
                bool repeatsFirst = pts.Count > 2 && Math.Abs(pts[0].X - pts[^1].X) <= 1e-9 && Math.Abs(pts[0].Y - pts[^1].Y) <= 1e-9;
                int count = pts.Count - 1 + (feature.IsClosed && pts.Count > 2 && !repeatsFirst ? 1 : 0);
                for (int i = 0; i < count; i++)
                {
                    var a = pts[i % pts.Count]; var b = pts[(i + 1) % pts.Count];
                    segments++;
                    if (!double.IsFinite(a.X) || !double.IsFinite(a.Y) || !double.IsFinite(b.X) || !double.IsFinite(b.Y))
                    { nonFinite++; continue; }
                    double length = Math.Sqrt((b.X-a.X)*(b.X-a.X) + (b.Y-a.Y)*(b.Y-a.Y));
                    if (length <= 1e-9) { zero++; duplicate++; }
                    else totalLength += length;
                }
            }
            if (!double.IsFinite(minX)) minX = minY = maxX = maxY = double.NaN;
            if (!double.IsFinite(minZ)) minZ = maxZ = double.NaN;
            metrics.Add(new LayerMetrics(group.Key, group.Count(), vertexCount, segments, zero, duplicate,
                nonFinite, closedCount, totalLength, minX, minY, minZ, maxX, maxY, maxZ));
        }

        if (features.Count == 0)
            warnings.Add("На подтверждённых слоях не найдены поддерживаемые LINE/LWPOLYLINE/POLYLINE; неподдерживаемые типы не проверены.");
        if (unsupported > 0)
            warnings.Add($"Пропущено неподдерживаемых DXF сущностей на подтверждённых слоях: {unsupported}.");
        if (metrics.Any(m => m.ZeroLengthSegments > 0 || m.NonFiniteVertices > 0))
            warnings.Add("Есть нулевые/нечисловые сегменты; требуется исправление исходной breakline-геометрии.");
        if (metrics.Count > 0 && metrics.Any(m => m.TotalLength <= 0))
            warnings.Add("Есть подтверждённые слои без положительной суммарной длины.");
        string status = features.Count == 0 ? "NOT_AVAILABLE" :
            metrics.Any(m => m.NonFiniteVertices > 0 || m.ZeroLengthSegments > 0 || m.TotalLength <= 0) ? "WARN" :
            unsupported > 0 ? "WARN" : "PASS";
        return WriteResult(status, source, report, layers.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray(),
            features.Count, unsupported, metrics.ToArray(), warnings);
    }

    private static Result WriteResult(string status, string source, string report, string[] confirmed,
        int featureCount, int unsupported, LayerMetrics[] metrics, List<string> warnings)
    {
        var result = new Result(status, source, report, confirmed, featureCount, unsupported, metrics, warnings.ToArray());
        Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        File.WriteAllText(report, JsonSerializer.Serialize(new
        {
            algorithm = AlgorithmVersion, result,
            interpretation = new { classification = "Only caller-confirmed DXF layers are audited; no generic geometry is auto-labelled as breakline.", sourceMutation = false }
        }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        return result;
    }
}
