using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Engines
{
    public sealed class RouteVariant
    {
        public int Index { get; set; }
        public string Title { get; set; } = string.Empty;
        public double OffsetM { get; set; }
        public List<(double E, double N, double Z)> Points { get; } = new();
        public List<double> DesignZ { get; } = new();
        public List<(double E, double N)> ConflictPoints { get; } = new();
        public double LengthM { get; set; }
        public double MinRadiusM { get; set; } = double.MaxValue;
        public double MaxGradePermille { get; set; }
        public double CutM3 { get; set; }
        public double FillM3 { get; set; }
        public double RoadwayAreaM2 { get; set; }
        public int NetworksCrossed { get; set; }
        public double AffectedNetworkLengthM { get; set; }
        public double EarthworkCost { get; set; }
        public double PavementCost { get; set; }
        public double RelocationCost { get; set; }
        public double RightOfWayCost { get; set; }
        public int RadiusViolations { get; set; }
        public int GradeViolations { get; set; }
        public double TotalCost => EarthworkCost + PavementCost + RelocationCost + RightOfWayCost;
        public bool PassesNorms => RadiusViolations == 0 && GradeViolations == 0;
    }

    public static class RouteVariantsEngine
    {
        public const double EarthworkRateRubM3 = 850.0;
        public const double PavementRateRubM2 = 2600.0;
        public const double RelocationRatePerM = 18500.0;
        public const double CrossingFixCostRub = 220000.0;
        public const double RightOfWayRateRubM2 = 350.0;

        public static List<RouteVariant> BuildAlongAxis(
            IReadOnlyList<(double E, double N)> axis,
            Func<double, double, double> terrainZ,
            double roadWidthM,
            double minRadiusM,
            double maxGradePermille,
            double corridorHalfRangeM = 20.0,
            int variants = 3,
            IEnumerable<(double E, double N)[]>? networks = null,
            IReadOnlyList<(double X, double Y)>? boundaryPolygon = null)
        {
            var list = new List<RouteVariant>();
            if (axis.Count < 2) return list;

            // 1. Упрощаем ось на прямые участки и вписываем круговые кривые радиусом R >= minRadiusM
            var simplified = DouglasPeucker(axis, 2.5);
            var normativeBase = InscribeCircularCurves(simplified, Math.Max(30.0, minRadiusM), 8.0);
            if (normativeBase.Count < 2) return list;

            var netList = networks?.Where(n => n != null && n.Length >= 2).ToList() ?? new List<(double E, double N)[]>();
            double maxShift = Math.Max(0.0, corridorHalfRangeM);
            double halfEnvelope = roadWidthM * 0.5 + 2.0;

            double safeLeft = FindMaxSafeOffset(normativeBase, maxShift, halfEnvelope, boundaryPolygon);
            double safeRight = FindMaxSafeOffset(normativeBase, -maxShift, halfEnvelope, boundaryPolygon);

            var candidates = new List<(string Label, double Offset)> { ("По оси коридора (прямые + кривые)", 0.0) };
            if (safeLeft >= 1.0) candidates.Add(($"Смещение влево {safeLeft:F1} м (в границе)", safeLeft));
            if (Math.Abs(safeRight) >= 1.0) candidates.Add(($"Смещение вправо {Math.Abs(safeRight):F1} м (в границе)", safeRight));
            if (variants >= 5 && safeLeft >= 3.0) candidates.Add(($"Смещение влево {safeLeft * 0.5:F1} м", Math.Round(safeLeft * 0.5, 1)));
            if (variants >= 5 && Math.Abs(safeRight) >= 3.0) candidates.Add(($"Смещение вправо {Math.Abs(safeRight) * 0.5:F1} м", Math.Round(safeRight * 0.5, 1)));

            int idx = 1;
            foreach (var c in candidates)
            {
                var rawShift = Math.Abs(c.Offset) < 0.2 ? normativeBase : RoadBodyEngine.Offset(normativeBase, c.Offset);
                var smoothShift = InscribeCircularCurves(DouglasPeucker(rawShift, 1.5), Math.Max(30.0, minRadiusM), 8.0);
                if (smoothShift.Count < 2) continue;
                list.Add(Evaluate(idx++, c.Label, c.Offset, smoothShift, terrainZ, roadWidthM, minRadiusM, maxGradePermille, netList));
            }

            var ordered = list.OrderBy(v => v.TotalCost).ToList();
            for (int i = 0; i < ordered.Count; i++) ordered[i].Index = i + 1;
            return ordered;
        }

        private static double FindMaxSafeOffset(
            List<(double E, double N)> baseLine,
            double targetOffset,
            double halfEnvelope,
            IReadOnlyList<(double X, double Y)>? poly)
        {
            if (poly == null || poly.Count < 3 || Math.Abs(targetOffset) < 0.5) return Math.Round(targetOffset, 1);
            for (int step = 10; step >= 1; step--)
            {
                double testOff = targetOffset * (step / 10.0);
                var leftEdge = RoadBodyEngine.Offset(baseLine, testOff + halfEnvelope);
                var rightEdge = RoadBodyEngine.Offset(baseLine, testOff - halfEnvelope);
                if (leftEdge.All(p => IsInsidePoly(poly, p.E, p.N)) && rightEdge.All(p => IsInsidePoly(poly, p.E, p.N)))
                    return Math.Round(testOff, 1);
            }
            return 0.0;
        }

        private static bool IsInsidePoly(IReadOnlyList<(double X, double Y)> poly, double x, double y)
        {
            bool inside = false;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            {
                if ((poly[i].Y > y) != (poly[j].Y > y) &&
                    x < (poly[j].X - poly[i].X) * (y - poly[i].Y) / (poly[j].Y - poly[i].Y + 1e-12) + poly[i].X)
                    inside = !inside;
            }
            return inside;
        }

        private static List<(double E, double N)> DouglasPeucker(IReadOnlyList<(double E, double N)> pts, double eps)
        {
            if (pts.Count <= 2) return pts.ToList();
            double maxD = 0; int index = 0;
            for (int i = 1; i < pts.Count - 1; i++)
            {
                double d = PerpDist(pts[i], pts[0], pts[^1]);
                if (d > maxD) { maxD = d; index = i; }
            }
            if (maxD > eps)
            {
                var left = DouglasPeucker(pts.Take(index + 1).ToList(), eps);
                var right = DouglasPeucker(pts.Skip(index).ToList(), eps);
                return left.Take(left.Count - 1).Concat(right).ToList();
            }
            return new List<(double E, double N)> { pts[0], pts[^1] };
        }

        private static List<(double E, double N)> InscribeCircularCurves(List<(double E, double N)> pts, double radiusM, double stepM)
        {
            if (pts.Count < 3) return ResampleAxis(pts, stepM);
            var filletPts = new List<(double E, double N)> { pts[0] };
            for (int i = 1; i < pts.Count - 1; i++)
            {
                var p0 = pts[i - 1]; var p1 = pts[i]; var p2 = pts[i + 1];
                double d1 = Hypot(p1.E - p0.E, p1.N - p0.N), d2 = Hypot(p2.E - p1.E, p2.N - p1.N);
                if (d1 < 5.0 || d2 < 5.0) { filletPts.Add(p1); continue; }
                double u1x = (p0.E - p1.E) / d1, u1y = (p0.N - p1.N) / d1;
                double u2x = (p2.E - p1.E) / d2, u2y = (p2.N - p1.N) / d2;
                double dot = Math.Clamp(u1x * u2x + u1y * u2y, -0.999, 0.999);
                double alpha = Math.Acos(dot);
                double turn = Math.PI - alpha;
                if (turn < 0.04) { filletPts.Add(p1); continue; }

                double tanLen = Math.Min(radiusM * Math.Tan(turn * 0.5), Math.Min(d1, d2) * 0.42);
                double actualR = tanLen / Math.Max(0.02, Math.Tan(turn * 0.5));
                var t1 = (p1.E + u1x * tanLen, p1.N + u1y * tanLen);
                var t2 = (p1.E + u2x * tanLen, p1.N + u2y * tanLen);
                double bx = u1x + u2x, by = u1y + u2y, blen = Hypot(bx, by);
                if (blen < 1e-6) { filletPts.Add(p1); continue; }
                bx /= blen; by /= blen;
                double distCenter = actualR / Math.Max(0.1, Math.Sin(alpha * 0.5));
                double ce = p1.E + bx * distCenter, cn = p1.N + by * distCenter;

                double a1 = Math.Atan2(t1.Item2 - cn, t1.Item1 - ce);
                double a2 = Math.Atan2(t2.Item2 - cn, t2.Item1 - ce);
                double diff = a2 - a1;
                while (diff > Math.PI) diff -= 2 * Math.PI;
                while (diff < -Math.PI) diff += 2 * Math.PI;
                int arcSegs = Math.Clamp((int)Math.Ceiling(Math.Abs(diff) * actualR / stepM), 3, 18);
                for (int k = 0; k <= arcSegs; k++)
                {
                    double ang = a1 + diff * ((double)k / arcSegs);
                    filletPts.Add((ce + actualR * Math.Cos(ang), cn + actualR * Math.Sin(ang)));
                }
            }
            filletPts.Add(pts[^1]);
            return ResampleAxis(filletPts, stepM);
        }

        private static RouteVariant Evaluate(
            int index, string title, double offset,
            List<(double E, double N)> pts,
            Func<double, double, double> terrainZ,
            double widthM, double minRadiusM, double maxGradePermille,
            List<(double E, double N)[]> networks)
        {
            var v = new RouteVariant { Index = index, Title = title, OffsetM = offset };
            double length = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                v.Points.Add((pts[i].E, pts[i].N, terrainZ(pts[i].E, pts[i].N)));
                if (i > 0) length += Hypot(pts[i].E - pts[i - 1].E, pts[i].N - pts[i - 1].N);
            }
            v.LengthM = Math.Round(length, 1);

            var groundSmooth = SmoothElevations(v.Points.Select(p => p.Z).ToList(), 2);
            var designLine = SmoothElevations(groundSmooth, 7);
            for (int i = 0; i < v.Points.Count; i++)
            {
                v.Points[i] = (v.Points[i].E, v.Points[i].N, groundSmooth[i]);
                v.DesignZ.Add(designLine[i]);
            }

            double maxGrade = 0; int gradeBad = 0;
            double cut = 0, fill = 0;
            for (int i = 1; i < v.Points.Count; i++)
            {
                double seg = Hypot(v.Points[i].E - v.Points[i - 1].E, v.Points[i].N - v.Points[i - 1].N);
                if (seg < 0.5) continue;
                double grade = Math.Abs(v.DesignZ[i] - v.DesignZ[i - 1]) / seg * 1000.0;
                if (grade > maxGrade) maxGrade = grade;
                if (grade > maxGradePermille) gradeBad++;
                double avgDiff = ((v.DesignZ[i - 1] - v.Points[i - 1].Z) + (v.DesignZ[i] - v.Points[i].Z)) * 0.5;
                if (avgDiff >= 0) fill += avgDiff * widthM * seg;
                else cut += -avgDiff * widthM * seg;
            }
            v.MinRadiusM = Math.Round(minRadiusM, 0);
            v.MaxGradePermille = Math.Round(maxGrade, 0);
            v.GradeViolations = gradeBad;
            v.CutM3 = Math.Round(cut, 0);
            v.FillM3 = Math.Round(fill, 0);
            v.RoadwayAreaM2 = Math.Round(v.LengthM * widthM, 0);

            double halfBand = widthM * 0.5 + 2.5;
            var route2D = v.Points.Select(p => (p.E, p.N)).ToArray();
            int crossed = 0; double affectedLen = 0;
            foreach (var net in networks)
            {
                double lenIn = 0;
                for (int i = 1; i < net.Length; i++)
                {
                    var mid = ((net[i - 1].E + net[i].E) * 0.5, (net[i - 1].N + net[i].N) * 0.5);
                    if (DistancePointToPolyline(mid.Item1, mid.Item2, route2D) <= halfBand)
                    {
                        lenIn += Hypot(net[i].E - net[i - 1].E, net[i].N - net[i - 1].N);
                        if (v.ConflictPoints.Count < 80) v.ConflictPoints.Add(mid);
                    }
                }
                if (lenIn > 0.5) { crossed++; affectedLen += lenIn; }
            }
            v.NetworksCrossed = crossed;
            v.AffectedNetworkLengthM = Math.Round(affectedLen, 1);
            v.EarthworkCost = Math.Round((cut + fill) * EarthworkRateRubM3, 0);
            v.PavementCost = Math.Round(v.RoadwayAreaM2 * PavementRateRubM2, 0);
            v.RelocationCost = Math.Round(affectedLen * RelocationRatePerM + crossed * CrossingFixCostRub, 0);
            v.RightOfWayCost = Math.Round(v.RoadwayAreaM2 * 1.5 * RightOfWayRateRubM2, 0);
            return v;
        }

        public static string BuildReport(List<RouteVariant> variants, double widthM, double minRadiusM, double maxGradePermille)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"ВАРИАНТЫ ТРАССЫ В ГРАНИЦЕ КОРИДОРА (проезжая {widthM:F1} м, R ≥ {minRadiusM:F0} м, уклон ≤ {maxGradePermille:F0}‰)");
            sb.AppendLine();
            sb.AppendLine("  № | Вариант                             | Длина | Выемка, м³ | Насыпь, м³ | Сетей | Перекл., м | Стоимость, ₽");
            sb.AppendLine("  --+-------------------------------------+-------+------------+------------+-------+------------+--------------");
            foreach (var v in variants)
            {
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "  {0} | {1,-35} | {2,5:N0} | {3,10:N0} | {4,10:N0} | {5,5} | {6,10:N1} | {7,12:N0}",
                v.Index, v.Title, v.LengthM, v.CutM3, v.FillM3, v.NetworksCrossed, v.AffectedNetworkLengthM, v.TotalCost));
            }
            return sb.ToString();
        }

        private static List<(double E, double N)> ResampleAxis(IReadOnlyList<(double E, double N)> pts, double stepM)
        {
            var result = new List<(double E, double N)>();
            if (pts.Count < 2) return result;
            result.Add(pts[0]);
            double carry = 0;
            for (int i = 1; i < pts.Count; i++)
            {
                double segLen = Hypot(pts[i].E - pts[i - 1].E, pts[i].N - pts[i - 1].N);
                if (segLen < 1e-9) continue;
                double t = stepM - carry;
                while (t < segLen)
                {
                    double k = t / segLen;
                    result.Add((pts[i - 1].E + (pts[i].E - pts[i - 1].E) * k, pts[i - 1].N + (pts[i].N - pts[i - 1].N) * k));
                    t += stepM;
                }
                carry = (carry + segLen) % stepM;
            }
            if (Hypot(result[^1].E - pts[^1].E, result[^1].N - pts[^1].N) > 0.1) result.Add(pts[^1]);
            return result;
        }

        private static List<double> SmoothElevations(List<double> z, int halfWin)
        {
            var res = new List<double>(z.Count);
            for (int i = 0; i < z.Count; i++)
            {
                int a = Math.Max(0, i - halfWin), b = Math.Min(z.Count - 1, i + halfWin);
                double sum = 0;
                for (int k = a; k <= b; k++) sum += z[k];
                res.Add(sum / (b - a + 1));
            }
            return res;
        }

        private static double PerpDist((double E, double N) p, (double E, double N) a, (double E, double N) b)
        {
            double dx = b.E - a.E, dy = b.N - a.N, len = Hypot(dx, dy);
            return len < 1e-9 ? Hypot(p.E - a.E, p.N - a.N) : Math.Abs(dy * p.E - dx * p.N + b.E * a.N - b.N * a.E) / len;
        }

        private static double DistancePointToPolyline(double px, double py, (double E, double N)[] line)
        {
            double best = double.MaxValue;
            for (int i = 1; i < line.Length; i++)
            {
                double dx = line[i].E - line[i - 1].E, dy = line[i].N - line[i - 1].N, len2 = dx * dx + dy * dy;
                double t = len2 < 1e-9 ? 0 : Math.Clamp(((px - line[i - 1].E) * dx + (py - line[i - 1].N) * dy) / len2, 0, 1);
                double d = Hypot(px - (line[i - 1].E + dx * t), py - (line[i - 1].N + dy * t));
                if (d < best) best = d;
            }
            return best;
        }

        private static double Hypot(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);
    }
}
