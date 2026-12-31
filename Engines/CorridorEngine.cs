using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    /// <summary>Ось, полученная из контура коридора.</summary>
    public sealed class CorridorFit
    {
        public List<(double X, double Y)> Axis { get; } = new();
        public double WidthM { get; set; }
        public double LengthM { get; set; }
        public double WidthVariation { get; set; }
        public string Method { get; set; } = string.Empty;
        public int BoundaryVertices { get; set; }

        public string Report()
        {
            if (Axis.Count < 2) return "Коридор: ось не построена.";
            return
                $"КОРИДОР ПО ГРАНИЦЕ\n" +
                $"  способ: {Method}\n" +
                $"  вершин контура: {BoundaryVertices}\n" +
                $"  длина оси: {LengthM:N1} м\n" +
                $"  ширина: {WidthM:F2} м (разброс {WidthVariation * 100:F0} %)\n" +
                $"  точек оси: {Axis.Count}\n" +
                $"  ось: X {Axis.Min(p => p.X):F1}…{Axis.Max(p => p.X):F1}, Y {Axis.Min(p => p.Y):F1}…{Axis.Max(p => p.Y):F1}";
        }
    }

    /// <summary>
    /// Работа с коридором как исходными данными: пользователь может не рисовать ось,
    /// а обвести границу коридора (или выбрать существующую). Движок строит осевую линию
    /// и оценивает ширину, которую дальше используют мастера трассы/моста.
    /// </summary>
    public static class CorridorEngine
    {
        /// <summary>Похоже ли на замкнутый контур коридора (а не на ось из 2–3 точек).</summary>
        public static bool LooksLikeBoundary(IReadOnlyList<(double X, double Y)> points, out double areaM2)
        {
            areaM2 = 0;
            if (points.Count < 4) return false;

            var pts = StripClosingPoint(points);
            if (pts.Count < 4) return false;

            areaM2 = Math.Abs(Shoelace(pts));
            if (areaM2 < 1.0) return false;

            double minX = pts.Min(p => p.X), maxX = pts.Max(p => p.X);
            double minY = pts.Min(p => p.Y), maxY = pts.Max(p => p.Y);
            double bboxArea = Math.Max(1e-6, (maxX - minX) * (maxY - minY));
            double diag = Math.Sqrt((maxX - minX) * (maxX - minX) + (maxY - minY) * (maxY - minY));
            if (diag < 5.0) return false;

            // Замкнутый контур: даже длинный и узкий коридор имеет малую площадь
            // относительно габарита, поэтому закрытость важнее доли площади.
            double gap = Dist(points[0], points[^1]);
            if (gap < Math.Max(2.0, diag * 0.05)) return true;

            // Незамкнутый — принимаем только компактные контуры (не изогнутую ось)
            return areaM2 > bboxArea * 0.25;
        }

        public static bool LooksLikeBoundary(CadPolylineEntity entity, out double areaM2)
            => LooksLikeBoundary(entity.Points, out areaM2);

        /// <summary>Построить ось по контуру: сначала «две стороны», затем главная ось (PCA).</summary>
        public static bool TryBuildAxis(IReadOnlyList<(double X, double Y)> boundary,
            out CorridorFit fit, out string error)
        {
            fit = new CorridorFit();
            error = string.Empty;

            var pts = StripClosingPoint(boundary);
            if (pts.Count < 4)
            {
                error = "Нужен замкнутый контур минимум из 4 точек.";
                return false;
            }
            if (!LooksLikeBoundary(pts, out double area))
            {
                error = "Выбранная линия не похожа на контур коридора: обведите границу замкнутой полилинией.";
                return false;
            }

            fit.BoundaryVertices = boundary.Count;

            if (TryTwoChains(pts, fit, out string chainError))
            {
                fit.Method = "две стороны контура";
            }
            else if (TryPairedSides(pts, fit, out string pairedError))
            {
                fit.Method = "две стороны контура (симметричная разбивка)";
            }
            else if (TryPrincipalAxis(pts, fit, out string pcaError))
            {
                fit.Method = "главная ось габарита (PCA)";
            }
            else
            {
                error = $"Не удалось построить ось. Цепочки: {chainError} Парные стороны: {pairedError} PCA: {pcaError}";
                return false;
            }

            fit.LengthM = PolylineLength(fit.Axis);
            if (fit.LengthM < 5.0 || fit.Axis.Count < 2)
            {
                error = "Ось получилась короче 5 м — проверьте контур.";
                return false;
            }
            if (fit.WidthM < 1.0)
            {
                error = $"Ширина коридора {fit.WidthM:F2} м — слишком мала.";
                return false;
            }
            return true;
        }

        /// <summary>
        /// Надёжный способ для произвольного замкнутого коридора: находим две самые удалённые
        /// вершины (торцы), делим контур на две цепочки-стороны, пересэмплируем их с равным шагом
        /// и берём середины пар. Работает и для криволинейного коридора с разным числом вершин.
        /// </summary>
        private static bool TryTwoChains(List<(double X, double Y)> pts, CorridorFit fit, out string error)
        {
            error = string.Empty;
            int n = pts.Count;
            if (n < 6)
            {
                error = "мало вершин; ";
                return false;
            }

            int endA = 0, endB = 0;
            double best = -1;
            for (int i = 0; i < n; i++)
                for (int j = i + 1; j < n; j++)
                {
                    double d = Dist(pts[i], pts[j]);
                    if (d > best) { best = d; endA = i; endB = j; }
                }
            if (best < 5.0)
            {
                error = "торцы слишком близко; ";
                return false;
            }

            var chainA = new List<(double X, double Y)>();
            for (int k = endA; ; k = (k + 1) % n)
            {
                chainA.Add(pts[k]);
                if (k == endB) break;
            }
            var chainB = new List<(double X, double Y)>();
            for (int k = endB; ; k = (k + 1) % n)
            {
                chainB.Add(pts[k]);
                if (k == endA) break;
            }
            chainB.Reverse(); // обе цепочки идут от торца A к торцу B

            if (chainA.Count < 2 || chainB.Count < 2)
            {
                error = "стороны не разделились; ";
                return false;
            }

            const int samples = 64;
            var left = Resample(chainA, samples);
            var right = Resample(chainB, samples);

            // Торцы смещают цепочки друг относительно друга на ширину коридора.
            // Ищем сдвиг, при котором пары «сторона–сторона» дают минимальную ширину.
            int bestShift = 0;
            double bestScore = double.MaxValue;
            for (int shift = -12; shift <= 12; shift++)
            {
                var w = new List<double>();
                for (int i = 0; i < samples; i++)
                {
                    int j = i + shift;
                    if (j < 0 || j >= samples) continue;
                    w.Add(Dist(left[i], right[j]));
                }
                if (w.Count < samples / 2) continue;
                double med = Median(w);
                double cvTry = StdDev(w) / Math.Max(1e-6, w.Average());
                double score = med * (1.0 + cvTry);
                if (score < bestScore) { bestScore = score; bestShift = shift; }
            }

            var mids = new List<(double X, double Y)>();
            var widths = new List<double>();
            for (int i = 0; i < samples; i++)
            {
                int j = i + bestShift;
                if (j < 0 || j >= samples) continue;
                double w = Dist(left[i], right[j]);
                widths.Add(w);
                mids.Add(((left[i].X + right[j].X) / 2, (left[i].Y + right[j].Y) / 2));
            }

            double medianWidth = Median(widths);
            if (medianWidth < 1.0)
            {
                error = "ширина близка к нулю; ";
                return false;
            }

            var axis = new List<(double X, double Y)>();
            for (int i = 0; i < widths.Count; i++)
                if (widths[i] >= medianWidth * 0.55 && widths[i] <= medianWidth * 1.6)
                    axis.Add(mids[i]);

            if (axis.Count < 3)
            {
                error = "торцы съедают ось; ";
                return false;
            }

            double length = PolylineLength(axis);
            double cv = StdDev(widths) / Math.Max(1e-6, widths.Average());
            if (length < Math.Max(10.0, medianWidth * 2.0) || cv > 0.6)
            {
                error = $"контур не вытянут или стороны непарные (разброс {cv * 100:F0} %); ";
                return false;
            }

            fit.Axis.AddRange(axis);
            fit.WidthM = medianWidth;
            fit.WidthVariation = cv;
            return true;
        }

        /// <summary>Пересэмплировать ломаную в n точек с равным шагом по длине.</summary>
        private static List<(double X, double Y)> Resample(List<(double X, double Y)> chain, int n)
        {
            double total = PolylineLength(chain);
            var result = new List<(double X, double Y)>(n);
            if (chain.Count == 0 || total < 1e-9)
            {
                for (int i = 0; i < n; i++) result.Add(chain[0]);
                return result;
            }

            double step = total / Math.Max(1, n - 1);
            result.Add(chain[0]);
            int seg = 1;
            double segStartLen = 0;
            double segLen = Dist(chain[0], chain[1]);

            for (int k = 1; k < n - 1; k++)
            {
                double target = k * step;
                while (seg < chain.Count - 1 && segStartLen + segLen < target)
                {
                    segStartLen += segLen;
                    seg++;
                    segLen = Dist(chain[seg - 1], chain[seg]);
                }
                double t = segLen > 1e-9 ? (target - segStartLen) / segLen : 0;
                t = Math.Clamp(t, 0, 1);
                result.Add((chain[seg - 1].X + (chain[seg].X - chain[seg - 1].X) * t,
                            chain[seg - 1].Y + (chain[seg].Y - chain[seg - 1].Y) * t));
            }
            result.Add(chain[^1]);
            return result;
        }

        /// <summary>
        /// Контур обведён «туда-обратно»: первая половина вершин — левая сторона,
        /// вторая (в обратном порядке) — правая. Середины пар дают ось, расстояния — ширину.
        /// </summary>
        private static bool TryPairedSides(List<(double X, double Y)> pts, CorridorFit fit, out string error)
        {
            error = string.Empty;
            int n = pts.Count;
            if (n < 6 || n % 2 != 0)
            {
                error = "число вершин не позволяет разбить контур на две стороны; ";
                return false;
            }

            int half = n / 2;
            var mids = new List<(double X, double Y)>();
            var widths = new List<double>();

            for (int i = 0; i < half; i++)
            {
                var a = pts[i];
                var b = pts[n - 1 - i];
                double w = Dist(a, b);
                if (w < 1.0) continue;
                widths.Add(w);
                mids.Add(((a.X + b.X) / 2, (a.Y + b.Y) / 2));
            }

            if (mids.Count < 3 || widths.Count < 3)
            {
                error = "мало корректных пар сторон; ";
                return false;
            }

            double medianWidth = Median(widths);
            double cv = StdDev(widths) / Math.Max(1e-6, widths.Average());

            // отсекаем пары на торцах, где стороны сходятся
            var axis = new List<(double X, double Y)>();
            for (int i = 0; i < mids.Count; i++)
                if (widths[i] >= medianWidth * 0.35)
                    axis.Add(mids[i]);

            if (axis.Count < 3)
            {
                error = "торцы съедают ось; ";
                return false;
            }

            double length = PolylineLength(axis);
            if (cv > 0.45 || length < Math.Max(10.0, medianWidth * 2.0))
            {
                error = $"контур несимметричен (разброс ширины {cv * 100:F0} %); ";
                return false;
            }

            fit.Axis.AddRange(axis);
            fit.WidthM = medianWidth;
            fit.WidthVariation = cv;
            return true;
        }

        /// <summary>Прямоугольный/прямолинейный коридор: ось по главной компоненте габарита.</summary>
        private static bool TryPrincipalAxis(List<(double X, double Y)> pts, CorridorFit fit, out string error)
        {
            error = string.Empty;

            // Прямоугольник может быть задан четырьмя вершинами: сгущаем стороны,
            // иначе полосы вдоль оси окажутся пустыми.
            pts = Densify(pts);

            double cx = pts.Average(p => p.X), cy = pts.Average(p => p.Y);
            double sxx = 0, syy = 0, sxy = 0;
            foreach (var p in pts)
            {
                double dx = p.X - cx, dy = p.Y - cy;
                sxx += dx * dx; syy += dy * dy; sxy += dx * dy;
            }
            double angle = 0.5 * Math.Atan2(2 * sxy, sxx - syy);
            double vx = Math.Cos(angle), vy = Math.Sin(angle);

            // проекции на ось и нормаль
            var proj = pts.Select(p => (T: (p.X - cx) * vx + (p.Y - cy) * vy,
                                        S: -(p.X - cx) * vy + (p.Y - cy) * vx)).ToList();
            double tMin = proj.Min(p => p.T), tMax = proj.Max(p => p.T);
            double sMin = proj.Min(p => p.S), sMax = proj.Max(p => p.S);

            if (tMax - tMin < (sMax - sMin) * 1.8 || tMax - tMin < 5.0)
            {
                error = "контур не вытянут; ";
                return false;
            }

            int bins = Math.Clamp((int)((tMax - tMin) / 2.0), 6, 40);
            var starts = new double[bins];
            var ends = new double[bins];
            for (int i = 0; i < bins; i++) { starts[i] = double.MaxValue; ends[i] = double.MinValue; }

            foreach (var p in proj)
            {
                int bin = Math.Clamp((int)((p.T - tMin) / Math.Max(1e-6, tMax - tMin) * bins), 0, bins - 1);
                starts[bin] = Math.Min(starts[bin], p.S);
                ends[bin] = Math.Max(ends[bin], p.S);
            }

            var axis = new List<(double X, double Y)>();
            var widths = new List<double>();
            for (int i = 0; i < bins; i++)
            {
                if (ends[i] < starts[i]) continue;
                double t = tMin + (i + 0.5) * (tMax - tMin) / bins;
                double s = (starts[i] + ends[i]) / 2;
                axis.Add((cx + t * vx - s * vy, cy + t * vy + s * vx));
                widths.Add(ends[i] - starts[i]);
            }

            if (axis.Count < 3)
            {
                error = "нет полос вдоль оси; ";
                return false;
            }

            double medianWidth = Median(widths);
            if (medianWidth < 1.0)
            {
                error = "ширина близка к нулю; ";
                return false;
            }

            fit.Axis.AddRange(axis);
            fit.WidthM = medianWidth;
            fit.WidthVariation = StdDev(widths) / Math.Max(1e-6, widths.Average());
            return true;
        }

        /// <summary>Сгустить вершины контура с шагом ~1–3 м (для анализа полос вдоль оси).</summary>
        private static List<(double X, double Y)> Densify(List<(double X, double Y)> pts)
        {
            double perimeter = 0;
            for (int i = 0; i < pts.Count; i++)
                perimeter += Dist(pts[i], pts[(i + 1) % pts.Count]);

            // не более ~2000 точек на контур
            double step = Math.Clamp(perimeter / 2000.0, 0.75, 5.0);
            var result = new List<(double X, double Y)>();
            for (int i = 0; i < pts.Count; i++)
            {
                var a = pts[i];
                var b = pts[(i + 1) % pts.Count];
                double len = Dist(a, b);
                int n = Math.Max(1, (int)Math.Ceiling(len / step));
                for (int k = 0; k < n; k++)
                {
                    double t = (double)k / n;
                    result.Add((a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t));
                }
            }
            return result;
        }

        private static List<(double X, double Y)> StripClosingPoint(IReadOnlyList<(double X, double Y)> points)
        {
            var list = points.ToList();
            if (list.Count > 3 && Dist(list[0], list[^1]) < 0.5)
                list.RemoveAt(list.Count - 1);
            return list;
        }

        private static double Shoelace(IReadOnlyList<(double X, double Y)> p)
        {
            double sum = 0;
            for (int i = 0; i < p.Count; i++)
            {
                var a = p[i];
                var b = p[(i + 1) % p.Count];
                sum += a.X * b.Y - b.X * a.Y;
            }
            return sum * 0.5;
        }

        private static double PolylineLength(IReadOnlyList<(double X, double Y)> p)
        {
            double len = 0;
            for (int i = 1; i < p.Count; i++) len += Dist(p[i - 1], p[i]);
            return len;
        }

        private static double Dist((double X, double Y) a, (double X, double Y) b)
            => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

        private static double Median(List<double> values)
        {
            var a = values.OrderBy(v => v).ToArray();
            return a.Length == 0 ? 0 : a[a.Length / 2];
        }

        private static double StdDev(List<double> values)
        {
            if (values.Count < 2) return 0;
            double mean = values.Average();
            return Math.Sqrt(values.Sum(v => (v - mean) * (v - mean)) / (values.Count - 1));
        }
    }
}
