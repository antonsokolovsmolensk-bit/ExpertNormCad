using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace ExpertNormCAD.Engines
{
    public sealed class OtkFilterRule
    {
        public string RuleName { get; set; } = "Проверка ОТК";
        public string FirstCodeFilter { get; set; } = "";
        public string SecondCodeFilter { get; set; } = "";
        public string Relation { get; set; } = "None";
        public bool CheckPoints { get; set; } = true;
        public bool CheckLines { get; set; } = true;
        public bool CheckPolygons { get; set; } = true;
        public double MinEdgeMeters { get; set; } = 0.0;
        public double SharpAngleDeg { get; set; } = 0.0;
        public double ToleranceMeters { get; set; } = 0.5;
        public string SemanticKey { get; set; } = "";
        public string SemanticMode { get; set; } = "Any";
        public string SemanticValue { get; set; } = "";
    }

    public sealed class OtkAuditHit
    {
        public string RuleName { get; set; } = "";
        public string ObjectCode { get; set; } = "";
        public string LayerName { get; set; } = "";
        public string Description { get; set; } = "";
        public Point Location { get; set; }
        public int EntityIndex { get; set; }
    }

    public static class CameralTopologyEngineV2
    {
        public static double Distance(Point a, Point b) => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));

        public static Point MidPoint(Point a, Point b) => new((a.X + b.X) * 0.5, (a.Y + b.Y) * 0.5);

        public static Point ProjectPointOnSegment(Point p, Point a, Point b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double len2 = dx * dx + dy * dy;
            if (len2 < 1e-12) return a;
            double t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2, 0.0, 1.0);
            return new Point(a.X + t * dx, a.Y + t * dy);
        }

        public static bool TryFindSnapTarget(
            Point cursor,
            IEnumerable<IList<Point>> allPolylines,
            double radiusMeters,
            bool priorityVertex,
            string mode,
            out Point snapped,
            out string snapHint)
        {
            snapped = cursor;
            snapHint = "";
            double bestVertexDist = radiusMeters;
            Point? bestVertex = null;
            double bestEdgeDist = radiusMeters;
            Point? bestEdge = null;

            foreach (var pts in allPolylines)
            {
                if (pts == null || pts.Count == 0) continue;
                for (int i = 0; i < pts.Count; i++)
                {
                    double dv = Distance(cursor, pts[i]);
                    if (dv <= bestVertexDist)
                    {
                        bestVertexDist = dv;
                        bestVertex = pts[i];
                    }
                    if (i + 1 < pts.Count)
                    {
                        Point cand = mode == "Mid"
                            ? MidPoint(pts[i], pts[i + 1])
                            : ProjectPointOnSegment(cursor, pts[i], pts[i + 1]);
                        double de = Distance(cursor, cand);
                        if (de <= bestEdgeDist)
                        {
                            bestEdgeDist = de;
                            bestEdge = cand;
                        }
                    }
                }
            }

            if (mode == "Vertex" && bestVertex.HasValue)
            {
                snapped = bestVertex.Value;
                snapHint = "Узел (K)";
                return true;
            }
            if ((mode == "EdgeProj" || mode == "Mid" || mode == "Perp") && bestEdge.HasValue)
            {
                snapped = bestEdge.Value;
                snapHint = mode == "Mid" ? "Середина ребра (M)" : "Проекция на ребро (P)";
                return true;
            }
            if (priorityVertex && bestVertex.HasValue)
            {
                snapped = bestVertex.Value;
                snapHint = "Общая точка";
                return true;
            }
            if (bestEdge.HasValue)
            {
                snapped = bestEdge.Value;
                snapHint = "Примыкание к ребру";
                return true;
            }
            return false;
        }

        public static List<Point> CollectVerticesInCircle(Point center, double radiusMeters, IEnumerable<IList<Point>> allPolylines)
        {
            var hits = new List<Point>();
            foreach (var pts in allPolylines)
            {
                if (pts == null) continue;
                foreach (var p in pts)
                {
                    if (Distance(center, p) <= radiusMeters)
                        hits.Add(p);
                }
            }
            return hits;
        }

        public static int MergeVerticesInCircle(Point center, double radiusMeters, IEnumerable<IList<Point>> allPolylines)
        {
            var hits = CollectVerticesInCircle(center, radiusMeters, allPolylines);
            if (hits.Count < 2) return 0;
            Point target = new(hits.Average(p => p.X), hits.Average(p => p.Y));
            int count = 0;
            foreach (var pts in allPolylines)
            {
                if (pts == null) continue;
                for (int i = 0; i < pts.Count; i++)
                {
                    if (Distance(center, pts[i]) <= radiusMeters)
                    {
                        pts[i] = target;
                        count++;
                    }
                }
            }
            return count;
        }

        public static List<Point> RedrawSegmentBetween(IList<Point> source, Point startPt, Point endPt, IList<Point> newSegment, bool isClosed)
        {
            if (source.Count < 2 || newSegment.Count < 2) return source.ToList();
            int i1 = FindNearestSegmentIndex(source, startPt, isClosed, out Point p1);
            int i2 = FindNearestSegmentIndex(source, endPt, isClosed, out Point p2);
            if (i1 < 0 || i2 < 0) return source.ToList();

            var cleanNew = new List<Point> { p1 };
            for (int k = 1; k < newSegment.Count - 1; k++) cleanNew.Add(newSegment[k]);
            cleanNew.Add(p2);

            if (!isClosed)
            {
                if (i1 > i2 || (i1 == i2 && Distance(source[i1], p1) > Distance(source[i1], p2)))
                {
                    (i1, i2) = (i2, i1);
                    cleanNew.Reverse();
                }
                var res = new List<Point>();
                for (int i = 0; i <= i1; i++) res.Add(source[i]);
                res.AddRange(cleanNew);
                for (int i = i2 + 1; i < source.Count; i++) res.Add(source[i]);
                return res;
            }
            else
            {
                var forward = new List<Point>();
                int cur = (i1 + 1) % source.Count;
                while (cur != (i2 + 1) % source.Count)
                {
                    forward.Add(source[cur]);
                    cur = (cur + 1) % source.Count;
                }
                var result = new List<Point>(cleanNew);
                int after = (i2 + 1) % source.Count;
                while (after != (i1 + 1) % source.Count)
                {
                    result.Add(source[after]);
                    after = (after + 1) % source.Count;
                }
                if (result.Count > 2 && Distance(result[0], result[^1]) > 1e-4)
                    result.Add(result[0]);
                return result;
            }
        }

        public static (List<Point> Part1, List<Point> Part2) SplitOrCutByScissors(IList<Point> source, Point cut1, Point? cut2 = null)
        {
            if (source.Count < 2) return (source.ToList(), new List<Point>());
            int i1 = FindNearestSegmentIndex(source, cut1, false, out Point p1);
            if (!cut2.HasValue)
            {
                var a = source.Take(i1 + 1).Append(p1).ToList();
                var b = new List<Point> { p1 };
                b.AddRange(source.Skip(i1 + 1));
                return (a, b);
            }
            int i2 = FindNearestSegmentIndex(source, cut2.Value, false, out Point p2);
            if (i1 > i2 || (i1 == i2 && Distance(source[i1], p1) > Distance(source[i1], p2)))
            {
                (i1, i2) = (i2, i1);
                (p1, p2) = (p2, p1);
            }
            var left = source.Take(i1 + 1).Append(p1).ToList();
            var right = new List<Point> { p2 };
            right.AddRange(source.Skip(i2 + 1));
            return (left, right);
        }

        public static List<Point> JoinTwoLines(IList<Point> lineA, IList<Point> lineB)
        {
            if (lineA.Count == 0) return lineB.ToList();
            if (lineB.Count == 0) return lineA.ToList();
            var a = lineA.ToList();
            var b = lineB.ToList();
            double dEE = Distance(a[^1], b[0]);
            double dES = Distance(a[^1], b[^1]);
            double dSE = Distance(a[0], b[0]);
            double dSS = Distance(a[0], b[^1]);
            double min = Math.Min(Math.Min(dEE, dES), Math.Min(dSE, dSS));
            if (min == dES) b.Reverse();
            else if (min == dSE) a.Reverse();
            else if (min == dSS) { a.Reverse(); b.Reverse(); }
            if (Distance(a[^1], b[0]) < 1e-4) b.RemoveAt(0);
            a.AddRange(b);
            return a;
        }

        public static List<Point> BuildCenterLine(IList<Point> line1, IList<Point> line2, int samples = 32)
        {
            if (line1.Count < 2 || line2.Count < 2) return new List<Point>();
            var l2 = line2.ToList();
            if (Distance(line1[0], l2[0]) + Distance(line1[^1], l2[^1]) >
                Distance(line1[0], l2[^1]) + Distance(line1[^1], l2[0]))
                l2.Reverse();

            var res = new List<Point>(samples + 1);
            for (int i = 0; i <= samples; i++)
            {
                double t = (double)i / samples;
                Point pA = SamplePolylineAt(line1, t);
                Point pB = SamplePolylineAt(l2, t);
                res.Add(MidPoint(pA, pB));
            }
            return res;
        }

        public static List<Point> OrthogonalizeRect90(IList<Point> poly)
        {
            var pts = poly.ToList();
            if (pts.Count > 2 && Distance(pts[0], pts[^1]) < 1e-4) pts.RemoveAt(pts.Count - 1);
            if (pts.Count < 3) return poly.ToList();

            double dx = pts[1].X - pts[0].X, dy = pts[1].Y - pts[0].Y;
            double ang = Math.Atan2(dy, dx);
            double cos = Math.Cos(-ang), sin = Math.Sin(-ang);
            double cx = pts.Average(p => p.X), cy = pts.Average(p => p.Y);

            var rot = pts.Select(p =>
            {
                double rx = p.X - cx, ry = p.Y - cy;
                return new Point(rx * cos - ry * sin, rx * sin + ry * cos);
            }).ToList();

            double minX = rot.Min(p => p.X), maxX = rot.Max(p => p.X);
            double minY = rot.Min(p => p.Y), maxY = rot.Max(p => p.Y);
            var box = new[] { new Point(minX, minY), new Point(maxX, minY), new Point(maxX, maxY), new Point(minX, maxY), new Point(minX, minY) };

            double cosB = Math.Cos(ang), sinB = Math.Sin(ang);
            return box.Select(p => new Point(cx + p.X * cosB - p.Y * sinB, cy + p.X * sinB + p.Y * cosB)).ToList();
        }

        public static List<Point> FilterDouglasPeucker(IList<Point> pts, double toleranceMeters)
        {
            if (pts.Count <= 2) return pts.ToList();
            double maxDist = 0;
            int idx = 0;
            for (int i = 1; i < pts.Count - 1; i++)
            {
                double d = Distance(pts[i], ProjectPointOnSegment(pts[i], pts[0], pts[^1]));
                if (d > maxDist) { maxDist = d; idx = i; }
            }
            if (maxDist > toleranceMeters)
            {
                var left = FilterDouglasPeucker(pts.Take(idx + 1).ToList(), toleranceMeters);
                var right = FilterDouglasPeucker(pts.Skip(idx).ToList(), toleranceMeters);
                left.RemoveAt(left.Count - 1);
                left.AddRange(right);
                return left;
            }
            return new List<Point> { pts[0], pts[^1] };
        }

        public static List<Point> SmoothChaikin(IList<Point> pts, bool closed, int iterations = 2)
        {
            if (pts.Count < 3) return pts.ToList();
            var cur = pts.ToList();
            for (int it = 0; it < iterations; it++)
            {
                var next = new List<Point>();
                int count = closed ? cur.Count : cur.Count - 1;
                if (!closed) next.Add(cur[0]);
                for (int i = 0; i < count; i++)
                {
                    Point p0 = cur[i];
                    Point p1 = cur[(i + 1) % cur.Count];
                    next.Add(new Point(0.75 * p0.X + 0.25 * p1.X, 0.75 * p0.Y + 0.25 * p1.Y));
                    next.Add(new Point(0.25 * p0.X + 0.75 * p1.X, 0.25 * p0.Y + 0.75 * p1.Y));
                }
                if (!closed) next.Add(cur[^1]);
                cur = next;
            }
            return cur;
        }

        public static List<Point> RotatePoints(IList<Point> pts, Point center, double angleDeg)
        {
            double rad = angleDeg * Math.PI / 180.0;
            double cos = Math.Cos(rad), sin = Math.Sin(rad);
            return pts.Select(p =>
            {
                double dx = p.X - center.X, dy = p.Y - center.Y;
                return new Point(center.X + dx * cos - dy * sin, center.Y + dx * sin + dy * cos);
            }).ToList();
        }

        public static List<Point> MirrorPoints(IList<Point> pts, Point axisA, Point axisB)
        {
            double dx = axisB.X - axisA.X, dy = axisB.Y - axisA.Y;
            double len2 = dx * dx + dy * dy;
            if (len2 < 1e-12) return pts.ToList();
            return pts.Select(p =>
            {
                double t = ((p.X - axisA.X) * dx + (p.Y - axisA.Y) * dy) / len2;
                double px = axisA.X + t * dx, py = axisA.Y + t * dy;
                return new Point(2 * px - p.X, 2 * py - p.Y);
            }).ToList();
        }

        public static (double LengthMeters, double AreaSqMeters) CalcMetrics(IList<Point> pts, bool closed)
        {
            if (pts.Count < 2) return (0, 0);
            double len = 0;
            for (int i = 0; i + 1 < pts.Count; i++) len += Distance(pts[i], pts[i + 1]);
            if (closed && Distance(pts[0], pts[^1]) > 1e-4) len += Distance(pts[^1], pts[0]);

            double area2 = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                Point p1 = pts[i], p2 = pts[(i + 1) % pts.Count];
                area2 += (p1.X * p2.Y - p2.X * p1.Y);
            }
            return (len, closed ? Math.Abs(area2) * 0.5 : 0.0);
        }

        public static void ExportOtkToDbf(string filePath, IReadOnlyList<OtkAuditHit> hits)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var enc = Encoding.GetEncoding(866);
            using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write);
            using var bw = new BinaryWriter(fs);

            int recCount = hits.Count;
            short headerLen = (short)(32 + 5 * 32 + 1);
            short recLen = 1 + 40 + 16 + 32 + 16 + 16;

            bw.Write((byte)0x03);
            bw.Write((byte)(DateTime.Now.Year - 1900));
            bw.Write((byte)DateTime.Now.Month);
            bw.Write((byte)DateTime.Now.Day);
            bw.Write(recCount);
            bw.Write(headerLen);
            bw.Write(recLen);
            bw.Write(new byte[20]);

            void WriteField(string name, char type, byte len, byte dec)
            {
                var nb = new byte[11];
                var raw = Encoding.ASCII.GetBytes(name);
                Array.Copy(raw, nb, Math.Min(raw.Length, 10));
                bw.Write(nb);
                bw.Write((byte)type);
                bw.Write(0);
                bw.Write(len);
                bw.Write(dec);
                bw.Write(new byte[14]);
            }

            WriteField("RULE", 'C', 40, 0);
            WriteField("OBJ_CODE", 'C', 16, 0);
            WriteField("LAYER", 'C', 32, 0);
            WriteField("X_MSK", 'N', 16, 3);
            WriteField("Y_MSK", 'N', 16, 3);
            bw.Write((byte)0x0D);

            void WriteStr(string s, int len)
            {
                var buf = Enumerable.Repeat((byte)0x20, len).ToArray();
                var raw = enc.GetBytes(s ?? "");
                Array.Copy(raw, buf, Math.Min(raw.Length, len));
                bw.Write(buf);
            }

            foreach (var h in hits)
            {
                bw.Write((byte)0x20);
                WriteStr(h.RuleName, 40);
                WriteStr(h.ObjectCode, 16);
                WriteStr(h.LayerName, 32);
                WriteStr(h.Location.X.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture), 16);
                WriteStr(h.Location.Y.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture), 16);
            }
            bw.Write((byte)0x1A);
        }

        private static int FindNearestSegmentIndex(IList<Point> pts, Point target, bool closed, out Point proj)
        {
            proj = target;
            double best = double.MaxValue;
            int bestIdx = -1;
            int segCount = closed ? pts.Count : pts.Count - 1;
            for (int i = 0; i < segCount; i++)
            {
                Point a = pts[i], b = pts[(i + 1) % pts.Count];
                Point p = ProjectPointOnSegment(target, a, b);
                double d = Distance(target, p);
                if (d < best) { best = d; bestIdx = i; proj = p; }
            }
            return bestIdx;
        }

        private static Point SamplePolylineAt(IList<Point> pts, double t)
        {
            double total = 0;
            for (int i = 0; i + 1 < pts.Count; i++) total += Distance(pts[i], pts[i + 1]);
            if (total < 1e-9) return pts[0];
            double target = Math.Clamp(t, 0, 1) * total, acc = 0;
            for (int i = 0; i + 1 < pts.Count; i++)
            {
                double seg = Distance(pts[i], pts[i + 1]);
                if (acc + seg >= target && seg > 1e-9)
                {
                    double f = (target - acc) / seg;
                    return new Point(pts[i].X + f * (pts[i + 1].X - pts[i].X), pts[i].Y + f * (pts[i + 1].Y - pts[i].Y));
                }
                acc += seg;
            }
            return pts[^1];
        }
    }
}
