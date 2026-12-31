using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Engines
{
    /// <summary>Сеть, попадающая в зону работ.</summary>
    public sealed class RelocationCandidate
    {
        public string Name { get; set; } = string.Empty;
        public string Type { get; set; } = "Канализация";
        public int Crossings { get; set; }
        public int PerpendicularCrossings { get; set; }
        public double LengthInZoneM { get; set; }
        public double Cost { get; set; }
        public List<(double E, double N)> Affected { get; } = new();
    }

    /// <summary>План выноса сетей по объекту.</summary>
    public sealed class RelocationPlan
    {
        public List<RelocationCandidate> Items { get; } = new();
        public double TotalCost => Items.Sum(i => i.Cost);
        public int TotalCrossings => Items.Sum(i => i.Crossings);
        public bool HasWork => Items.Count > 0;

        public string BuildReport(string objectName)
        {
            if (!HasWork)
                return $"ВЫНОС СЕТЕЙ ({objectName}): пересечений и попаданий в зону работ не обнаружено.";

            var sb = new StringBuilder();
            sb.AppendLine($"ВЫНОС СЕТЕЙ ({objectName})");
            sb.AppendLine("  Сеть                          | Тип            | Пересеч. | Длина в зоне, м | Стоимость, ₽");
            sb.AppendLine("  ------------------------------+----------------+----------+-----------------+-------------");

            foreach (var i in Items)
            {
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "  {0,-29} | {1,-14} | {2,8} | {3,15:N0} | {4,12:N0}",
                    Trim(i.Name, 29), Trim(i.Type, 14), i.Crossings, i.LengthInZoneM, i.Cost));
            }

            sb.AppendLine($"  ИТОГО: {Items.Count} сетей, {TotalCrossings} пересечений, {TotalCost:N0} ₽");
            return sb.ToString();
        }

        private static string Trim(string s, int len)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.Length <= len ? s : s.Substring(0, len - 1) + "…";
        }
    }

    /// <summary>
    /// Учёт выноса существующих сетей для любого объекта: коридора дороги, пятна моста,
    /// площадки. Стоимость зависит от типа сети (колодцы, камеры, компенсаторы, футляры).
    /// </summary>
    public static class NetworkRelocationEngine
    {
        public static RelocationPlan Analyze(
            IReadOnlyList<(double E, double N)> zoneCenterLine,
            double zoneHalfWidthM,
            IEnumerable<(string Name, string Type, List<(double E, double N)> Points)> networks)
        {
            var plan = new RelocationPlan();

            foreach (var net in networks)
            {
                if (net.Points == null || net.Points.Count < 2) continue;

                double minDist = double.MaxValue;
                int inZonePoints = 0;
                foreach (var p in net.Points)
                {
                    double d = DistanceToPolyline(p, zoneCenterLine);
                    minDist = Math.Min(minDist, d);
                    if (d < zoneHalfWidthM) inZonePoints++;
                }

                if (minDist > zoneHalfWidthM) continue;

                var profile = NetworkTypeProfiles.Get(net.Type);
                int crossings = CountCrossings(net.Points, zoneCenterLine, out int perpendicular);

                // Длина участка в зоне: примерно по числу точек внутри + буфер
                double lengthInZone = Math.Max(zoneHalfWidthM * 2, inZonePoints * (zoneHalfWidthM * 2.0 / Math.Max(1, net.Points.Count)));

                // Стоимость: участок перекладки + пересечения (с элементами сети по типу)
                double ratePerM = profile.PipeRate(profile.DefaultMaterial, profile.DefaultDiameterMm);
                double cost = lengthInZone * ratePerM * 1.2      // труба + изоляция
                            + crossings * (profile.WellRateEach + 250000)
                            + (profile.HasChambers ? Math.Max(1, crossings) * profile.ChamberRateEach * 0.3 : 0)
                            + (profile.HasCompensators ? Math.Max(1, crossings) * profile.CompensatorRateEach * 0.3 : 0)
                            + (profile.NeedsCasingAtCrossings ? crossings * profile.CasingRateEach : 0);

                var item = new RelocationCandidate
                {
                    Name = net.Name,
                    Type = net.Type,
                    Crossings = crossings,
                    PerpendicularCrossings = perpendicular,
                    LengthInZoneM = Math.Round(lengthInZone, 0),
                    Cost = Math.Round(cost, 0)
                };
                item.Affected.AddRange(net.Points.Where(p => DistanceToPolyline(p, zoneCenterLine) < zoneHalfWidthM));
                plan.Items.Add(item);
            }

            return plan;
        }

        private static int CountCrossings(List<(double E, double N)> net, IReadOnlyList<(double E, double N)> zone, out int perpendicular)
        {
            perpendicular = 0;
            int count = 0;

            for (int i = 1; i < net.Count; i++)
            {
                for (int k = 1; k < zone.Count; k++)
                {
                    if (!TryIntersect(net[i - 1], net[i], zone[k - 1], zone[k], out _)) continue;
                    count++;

                    double a1 = Math.Atan2(net[i].N - net[i - 1].N, net[i].E - net[i - 1].E);
                    double a2 = Math.Atan2(zone[k].N - zone[k - 1].N, zone[k].E - zone[k - 1].E);
                    double diff = Math.Abs(a1 - a2) * 180.0 / Math.PI;
                    if (diff > 90) diff = 180 - diff;
                    if (diff > 70) perpendicular++;
                }
            }

            return count;
        }

        private static bool TryIntersect((double E, double N) a, (double E, double N) b,
                                         (double E, double N) c, (double E, double N) d,
                                         out (double E, double N) point)
        {
            point = default;
            double rx = b.E - a.E, ry = b.N - a.N;
            double sx = d.E - c.E, sy = d.N - c.N;
            double denom = rx * sy - ry * sx;
            if (Math.Abs(denom) < 1e-12) return false;

            double t = ((c.E - a.E) * sy - (c.N - a.N) * sx) / denom;
            double u = ((c.E - a.E) * ry - (c.N - a.N) * rx) / denom;
            if (t < 0 || t > 1 || u < 0 || u > 1) return false;

            point = (a.E + t * rx, a.N + t * ry);
            return true;
        }

        public static double DistanceToPolyline((double E, double N) p, IReadOnlyList<(double E, double N)> line)
        {
            double best = double.MaxValue;
            for (int i = 1; i < line.Count; i++)
            {
                double dx = line[i].E - line[i - 1].E, dy = line[i].N - line[i - 1].N;
                double len2 = dx * dx + dy * dy;
                if (len2 < 1e-9) continue;

                double t = Math.Clamp(((p.E - line[i - 1].E) * dx + (p.N - line[i - 1].N) * dy) / len2, 0, 1);
                double ex = p.E - (line[i - 1].E + t * dx), ey = p.N - (line[i - 1].N + t * dy);
                best = Math.Min(best, Math.Sqrt(ex * ex + ey * ey));
            }
            return best;
        }
    }
}
