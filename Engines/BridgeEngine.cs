using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Engines
{
    /// <summary>Опора моста: пикетаж вдоль створа, отметка земли, высота опоры.</summary>
    public sealed class BridgePier
    {
        public int Index { get; set; }
        public double StationM { get; set; }
        public double E { get; set; }
        public double N { get; set; }
        public double GroundZ { get; set; }
        public double HeightM { get; set; }
        public bool InWater { get; set; }
    }

    /// <summary>Схема моста: створ, пролёты, опоры, стоимость.</summary>
    public sealed class BridgeScheme
    {
        public int Index { get; set; }
        public double SpanLengthM { get; set; }
        public double TotalLengthM { get; set; }
        public int PiersCount { get; set; }
        public double MaxPierHeightM { get; set; }
        public double EstimatedCost { get; set; }
        public List<BridgePier> Piers { get; } = new();
        public List<double> Spans { get; } = new();
        public string Title => $"{Index}. Пролёт {SpanLengthM:F0} м × {Spans.Count}, опор {PiersCount}";
    }

    /// <summary>
    /// Мастер моста по створу: по двум точкам определяет русло (тальвег) по рельефу,
    /// раскладывает опоры типовыми пролётами, считает высоты и стоимость схемы.
    /// </summary>
    public static class BridgeEngine
    {
        public static readonly double[] TypicalSpans = { 12, 15, 18, 21, 24, 33, 42 };

        public const double SuperstructureRatePerM2 = 85000.0;   // руб./м² пролётного строения
        public const double PierRateEach = 1200000.0;            // руб. за опору
        public const double PierHeightRate = 90000.0;            // руб. за метр высоты опоры

        /// <summary>
        /// Построить варианты схем моста по створу. Створ задаётся двумя точками;
        /// глубина русла определяется по рельефу (минимум отметки на створе).
        /// </summary>
        public static (List<BridgeScheme> Schemes, double ValleyWidthM, double LowPointStationM, double LowZ) Design(
            (double E, double N) start,
            (double E, double N) finish,
            Func<double, double, double> terrainZ,
            double deckWidthM = 12.0,
            double stepM = 5.0)
        {
            var schemes = new List<BridgeScheme>();
            double length = Hypot(finish.E - start.E, finish.N - start.N);
            if (length < 10) return (schemes, 0, 0, 0);

            double ux = (finish.E - start.E) / length, uy = (finish.N - start.N) / length;

            // Профиль по створу
            var stations = new List<double>();
            var zs = new List<double>();
            int count = Math.Max(2, (int)Math.Ceiling(length / stepM));
            for (int i = 0; i <= count; i++)
            {
                double s = length * i / count;
                double e = start.E + ux * s, n = start.N + uy * s;
                stations.Add(s);
                zs.Add(terrainZ(e, n));
            }

            // Русло: минимум рельефа и границы по подъёму на 2 м
            int lowIdx = 0;
            for (int i = 1; i < zs.Count; i++) if (zs[i] < zs[lowIdx]) lowIdx = i;
            double lowZ = zs[lowIdx];
            double lowStation = stations[lowIdx];

            double waterRise = 2.0;
            int left = lowIdx, right = lowIdx;
            while (left > 0 && zs[left] < lowZ + waterRise) left--;
            while (right < zs.Count - 1 && zs[right] < lowZ + waterRise) right++;

            double valleyWidth = stations[right] - stations[left];

            // Варианты схем: каждый типовой пролёт, покрывающий ширину русла с запасом
            foreach (double span in TypicalSpans)
            {
                int piersNeeded = Math.Max(1, (int)Math.Ceiling(valleyWidth / span));
                var scheme = new BridgeScheme
                {
                    Index = schemes.Count + 1,
                    SpanLengthM = span,
                    TotalLengthM = Math.Round(valleyWidth + span, 0),
                    PiersCount = piersNeeded + 1
                };

                double step = valleyWidth / piersNeeded;
                for (int i = 0; i <= piersNeeded; i++)
                {
                    double s = stations[left] + step * i;
                    double e = start.E + ux * s, n = start.N + uy * s;
                    double gz = terrainZ(e, n);
                    scheme.Piers.Add(new BridgePier
                    {
                        Index = i + 1,
                        StationM = Math.Round(s, 1),
                        E = e,
                        N = n,
                        GroundZ = Math.Round(gz, 2),
                        HeightM = Math.Round(Math.Max(0, lowZ + waterRise - gz) + 6.0, 1),
                        InWater = gz < lowZ + 0.5
                    });
                    if (i > 0) scheme.Spans.Add(Math.Round(step, 0));
                }

                scheme.MaxPierHeightM = scheme.Piers.Max(p => p.HeightM);

                double deckArea = scheme.TotalLengthM * deckWidthM;
                scheme.EstimatedCost = Math.Round(
                    deckArea * SuperstructureRatePerM2 +
                    scheme.PiersCount * PierRateEach +
                    scheme.Piers.Sum(p => p.HeightM) * PierHeightRate, 0);

                schemes.Add(scheme);
            }

            return (schemes.OrderBy(s => s.EstimatedCost).ToList(), Math.Round(valleyWidth, 1), Math.Round(lowStation, 1), Math.Round(lowZ, 2));
        }

        public static string BuildReport(List<BridgeScheme> schemes, double valleyWidth, double lowStation, double lowZ, double deckWidthM)
        {
            var sb = new StringBuilder();
            sb.AppendLine("МАСТЕР МОСТА ПО СТВОРУ");
            sb.AppendLine($"  Ширина русла по створу: {valleyWidth:F0} м (по подъёму 2 м от тальвега)");
            sb.AppendLine($"  Тальвег: ПК {lowStation:F0} м, отметка {lowZ:F2} м; габарит проезжей части {deckWidthM:F1} м");
            sb.AppendLine();
            sb.AppendLine("  Схема | Пролёт | Опор | Наиб. высота | Стоимость, ₽");
            sb.AppendLine("  ------+--------+------+--------------+-------------");

            foreach (var s in schemes)
            {
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "   {0,4} | {1,5:N0} м | {2,4} | {3,10:N1} м | {4,13:N0}",
                    s.Index, s.SpanLengthM, s.PiersCount, s.MaxPierHeightM, s.EstimatedCost));
            }

            if (schemes.Count > 0)
            {
                var best = schemes[0];
                sb.AppendLine();
                sb.AppendLine($"РЕКОМЕНДАЦИЯ: {best.Title} — {best.EstimatedCost:N0} ₽");
                sb.AppendLine("Опоры:");
                foreach (var p in best.Piers)
                    sb.AppendLine($"   • ПК {p.StationM,6:F0} · отметка земли {p.GroundZ,7:F2} · высота {p.HeightM,5:F1} м{(p.InWater ? " · в русле" : string.Empty)}");
            }

            sb.AppendLine();
            sb.AppendLine("Проверки габаритов и размыва выполняются после загрузки гидрологии (ИГМИ).");
            return sb.ToString();
        }

        private static double Hypot(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);
    }
}
