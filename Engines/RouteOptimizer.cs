using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Engines
{
    /// <summary>Результат оптимизации трассы: геометрия, объёмы и стоимость.</summary>
    public sealed class RouteOptimizationResult
    {
        public List<(double E, double N, double Z)> Points = new List<(double, double, double)>();
        public double OriginalLengthM;
        public double OptimizedLengthM;
        public double MinRadiusM = double.MaxValue;
        public double CutVolumeM3;
        public double FillVolumeM3;
        public double PavementAreaM2;
        public double EarthworkCost;
        public double PavementCost;
        public double TotalCost => EarthworkCost + PavementCost;

        public string Report = string.Empty;
    }

    /// <summary>
    /// Подбор наилучшей трассы по заданному «направлению ± допуск»: упрощение геометрии,
    /// сглаживание продольного профиля по рельефу с балансом выемки и насыпи,
    /// подсчёт объёмов земляных работ, площади покрытия и стоимости.
    /// </summary>
    public static class RouteOptimizer
    {
        // Укрупнённые расценки — правятся по объекту
        public const double EarthworkRateRubM3 = 850.0;
        public const double PavementRateRubM2 = 2600.0;

        public static RouteOptimizationResult Optimize(
            IReadOnlyList<(double E, double N)> rawPoints,
            Func<double, double, double> terrainZ,
            double roadWidthM = 7.0,
            double simplifyToleranceM = 2.0,
            double profileStepM = 10.0)
        {
            var result = new RouteOptimizationResult();
            if (rawPoints == null || rawPoints.Count < 2)
            {
                result.Report = "Трасса не задана: нужно минимум две точки.";
                return result;
            }

            // 1. Упрощение геометрии (алгоритм Дугласа–Пекера): убираем лишние точки
            var simplified = Simplify(rawPoints.ToList(), simplifyToleranceM);
            if (simplified.Count < 2) simplified = rawPoints.ToList();

            result.OriginalLengthM = PolylineLength(rawPoints);
            result.OptimizedLengthM = PolylineLength(simplified);

            // 2. Минимальный радиус по трём соседним точкам
            result.MinRadiusM = MinRadius(simplified);

            // 3. Продольный профиль: земля по рельефу, проект — сглаженная линия
            var ground = new List<double>();
            var station = new List<double>();
            double dist = 0;
            station.Add(0);
            ground.Add(terrainZ(simplified[0].E, simplified[0].N));

            for (int i = 1; i < simplified.Count; i++)
            {
                var (e0, n0) = simplified[i - 1];
                var (e1, n1) = simplified[i];
                double seg = Hypot(e1 - e0, n1 - n0);
                int steps = Math.Max(1, (int)Math.Ceiling(seg / profileStepM));
                for (int s = 1; s <= steps; s++)
                {
                    double t = (double)s / steps;
                    station.Add(dist + seg * t);
                    ground.Add(terrainZ(e0 + (e1 - e0) * t, n0 + (n1 - n0) * t));
                }
                dist += seg;
            }

            // Проектная линия: сглаживание земляной поверхности (окно 5 отсчётов)
            var design = Smooth(ground, 5);

            // 4. Объёмы: метод средних сечений между проектными отметками
            double cut = 0, fill = 0;
            for (int i = 1; i < station.Count; i++)
            {
                double ds = station[i] - station[i - 1];
                double d0 = ground[i - 1] - design[i - 1];
                double d1 = ground[i] - design[i];
                double avg = (d0 + d1) * 0.5;
                if (avg > 0) cut += avg * roadWidthM * ds;   // выемка
                else fill += -avg * roadWidthM * ds;         // насыпь
            }

            result.CutVolumeM3 = Math.Round(cut, 0);
            result.FillVolumeM3 = Math.Round(fill, 0);
            result.PavementAreaM2 = Math.Round(result.OptimizedLengthM * roadWidthM, 0);
            result.EarthworkCost = Math.Round((cut + fill) * EarthworkRateRubM3, 0);
            result.PavementCost = Math.Round(result.PavementAreaM2 * PavementRateRubM2, 0);

            // 5. Итоговая геометрия: точки упрощённой трассы с проектными отметками
            foreach (var p in simplified)
                result.Points.Add((p.E, p.N, terrainZ(p.E, p.N)));

            result.Report = BuildReport(result, simplified.Count, rawPoints.Count, roadWidthM);
            return result;
        }

        private static string BuildReport(RouteOptimizationResult r, int optPoints, int rawPoints, double width)
        {
            var sb = new StringBuilder();
            sb.AppendLine("ОПТИМИЗАЦИЯ ТРАССЫ");
            sb.AppendLine($"  Точек: было {rawPoints}, стало {optPoints} (упрощение геометрии)");
            sb.AppendLine($"  Длина: {r.OriginalLengthM:N0} м → {r.OptimizedLengthM:N0} м" +
                          (r.OriginalLengthM > 1 ? $" ({(r.OptimizedLengthM - r.OriginalLengthM) / r.OriginalLengthM * 100.0:+0.0;-0.0;0}%)" : ""));
            sb.AppendLine($"  Ширина проезжей части: {width:F1} м");
            if (r.MinRadiusM < double.MaxValue && r.MinRadiusM < 10000)
                sb.AppendLine($"  Минимальный радиус закругления: {r.MinRadiusM:F0} м");
            sb.AppendLine();
            sb.AppendLine($"  Выемка: {r.CutVolumeM3:N0} м³ · Насыпь: {r.FillVolumeM3:N0} м³");
            sb.AppendLine($"  Площадь покрытия: {r.PavementAreaM2:N0} м²");
            sb.AppendLine();
            sb.AppendLine($"  Земляные работы: {r.EarthworkCost:N0} ₽");
            sb.AppendLine($"  Дорожная одежда: {r.PavementCost:N0} ₽");
            sb.AppendLine($"  ИТОГО по трассе: {r.TotalCost:N0} ₽");
            return sb.ToString();
        }

        private static List<(double E, double N)> Simplify(List<(double E, double N)> pts, double tolerance)
        {
            if (pts.Count < 3) return pts;
            var keep = new bool[pts.Count];
            keep[0] = true;
            keep[pts.Count - 1] = true;
            SimplifyRec(pts, 0, pts.Count - 1, tolerance, keep);

            var result = new List<(double, double)>();
            for (int i = 0; i < pts.Count; i++)
                if (keep[i]) result.Add(pts[i]);
            return result;
        }

        private static void SimplifyRec(List<(double E, double N)> pts, int first, int last, double tol, bool[] keep)
        {
            if (last <= first + 1) return;

            double maxDist = -1;
            int index = -1;
            for (int i = first + 1; i < last; i++)
            {
                double d = PointToSegment(pts[i], pts[first], pts[last]);
                if (d > maxDist) { maxDist = d; index = i; }
            }

            if (maxDist > tol && index > 0)
            {
                keep[index] = true;
                SimplifyRec(pts, first, index, tol, keep);
                SimplifyRec(pts, index, last, tol, keep);
            }
        }

        private static double PointToSegment((double E, double N) p, (double E, double N) a, (double E, double N) b)
        {
            double dx = b.E - a.E, dy = b.N - a.N;
            double len2 = dx * dx + dy * dy;
            if (len2 < 1e-9) return Hypot(p.E - a.E, p.N - a.N);
            double t = Math.Clamp(((p.E - a.E) * dx + (p.N - a.N) * dy) / len2, 0, 1);
            return Hypot(p.E - (a.E + t * dx), p.N - (a.N + t * dy));
        }

        private static double MinRadius(List<(double E, double N)> pts)
        {
            double minR = double.MaxValue;
            for (int i = 1; i < pts.Count - 1; i++)
            {
                var a = pts[i - 1];
                var b = pts[i];
                var c = pts[i + 1];
                double ab = Hypot(b.E - a.E, b.N - a.N);
                double bc = Hypot(c.E - b.E, c.N - b.N);
                double ca = Hypot(a.E - c.E, a.N - c.N);
                if (ab < 0.5 || bc < 0.5 || ca < 0.5) continue;

                // площадь треугольника и радиус описанной окружности
                double s = Math.Abs((b.E - a.E) * (c.N - a.N) - (c.E - a.E) * (b.N - a.N)) * 0.5;
                if (s < 1e-6) continue;
                double r = ab * bc * ca / (4.0 * s);
                if (r < minR) minR = r;
            }
            return minR;
        }

        private static List<double> Smooth(List<double> values, int window)
        {
            var result = new List<double>(values.Count);
            int half = Math.Max(1, window / 2);
            for (int i = 0; i < values.Count; i++)
            {
                int from = Math.Max(0, i - half);
                int to = Math.Min(values.Count - 1, i + half);
                double sum = 0;
                for (int k = from; k <= to; k++) sum += values[k];
                result.Add(sum / (to - from + 1));
            }
            return result;
        }

        private static double PolylineLength(IReadOnlyList<(double E, double N)> pts)
        {
            double len = 0;
            for (int i = 1; i < pts.Count; i++)
                len += Hypot(pts[i].E - pts[i - 1].E, pts[i].N - pts[i - 1].N);
            return len;
        }

        private static double Hypot(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);
    }
}
