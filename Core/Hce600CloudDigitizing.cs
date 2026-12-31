using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Core;

/// <summary>Project-coordinate 3D measurement and DXF serialization primitives.</summary>
public static class Hce600CloudDigitizing
{
    public readonly record struct Point3(double E, double N, double H);
    public sealed record RulerResult(double Distance3D, double HorizontalDistance, double DeltaH,
        double? SlopePerMille);

    public static RulerResult Measure(Point3 first, Point3 second)
    {
        Validate(first);
        Validate(second);
        double de = second.E - first.E;
        double dn = second.N - first.N;
        double dh = second.H - first.H;
        double ds = Math.Sqrt(de * de + dn * dn);
        double d3 = Math.Sqrt(ds * ds + dh * dh);
        return new RulerResult(d3, ds, dh, ds <= 1e-12 ? null : dh / ds * 1000.0);
    }

    public static Point3 SnapNearest(Point3 target, IEnumerable<Point3> candidates, double tolerance)
    {
        Validate(target);
        if (!double.IsFinite(tolerance) || tolerance < 0)
            throw new ArgumentOutOfRangeException(nameof(tolerance));
        Point3? best = null;
        double bestSquared = tolerance * tolerance;
        foreach (Point3 candidate in candidates ?? throw new ArgumentNullException(nameof(candidates)))
        {
            Validate(candidate);
            double de = candidate.E - target.E, dn = candidate.N - target.N, dh = candidate.H - target.H;
            double squared = de * de + dn * dn + dh * dh;
            if (squared <= bestSquared)
            {
                bestSquared = squared;
                best = candidate;
            }
        }
        return best ?? throw new InvalidOperationException("No cloud vertex is inside the snapping tolerance.");
    }

    public static void ExportDxf(string path, IReadOnlyList<Point3> polyline,
        IReadOnlyList<Point3>? pickets = null, string polylineLayer = "HCE600_3D_POLYLINE",
        string picketLayer = "HCE600_3D_PICKETS")
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("DXF path is required.", nameof(path));
        if (polyline == null) throw new ArgumentNullException(nameof(polyline));
        if (polyline.Count == 1 || (polyline.Count < 2 && (pickets == null || pickets.Count == 0)))
            throw new ArgumentException("Provide at least two polyline vertices or one standalone 3D picket.", nameof(polyline));
        ValidateLayer(polylineLayer);
        ValidateLayer(picketLayer);
        foreach (Point3 p in polyline) Validate(p);
        foreach (Point3 p in pickets ?? Array.Empty<Point3>()) Validate(p);

        var sb = new StringBuilder();
        void Pair(int code, string value) => sb.Append(code.ToString(CultureInfo.InvariantCulture))
            .Append('\n').Append(value).Append('\n');
        string F(double value) => value.ToString("R", CultureInfo.InvariantCulture);
        Pair(0,"SECTION"); Pair(2,"HEADER"); Pair(9,"$ACADVER"); Pair(1,"AC1015");
        Pair(0,"ENDSEC"); Pair(0,"SECTION"); Pair(2,"ENTITIES");
        if (polyline.Count >= 2)
        {
            Pair(0,"POLYLINE"); Pair(8,polylineLayer); Pair(66,"1"); Pair(70,"8");
            foreach (Point3 p in polyline)
            {
                Pair(0,"VERTEX"); Pair(8,polylineLayer); Pair(70,"32");
                Pair(10,F(p.E)); Pair(20,F(p.N)); Pair(30,F(p.H));
            }
            Pair(0,"SEQEND"); Pair(8,polylineLayer);
        }
        foreach (Point3 p in pickets ?? Array.Empty<Point3>())
        {
            Pair(0,"POINT"); Pair(8,picketLayer);
            Pair(10,F(p.E)); Pair(20,F(p.N)); Pair(30,F(p.H));
        }
        Pair(0,"ENDSEC"); Pair(0,"EOF");
        File.WriteAllText(Path.GetFullPath(path), sb.ToString(), new UTF8Encoding(false));
    }

    private static void Validate(Point3 p)
    {
        if (!double.IsFinite(p.E) || !double.IsFinite(p.N) || !double.IsFinite(p.H))
            throw new ArgumentOutOfRangeException(nameof(p), "E/N/H must be finite project coordinates.");
    }

    private static void ValidateLayer(string layer)
    {
        if (string.IsNullOrWhiteSpace(layer) || layer.Any(c => c is '\r' or '\n' or '\0'))
            throw new ArgumentException("DXF layer name is invalid.", nameof(layer));
    }
}
