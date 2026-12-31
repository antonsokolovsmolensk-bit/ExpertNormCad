using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using ClosedXML.Excel;

namespace ExpertNormCAD.Engines
{
    /// <summary>Параметры проектирования сети.</summary>
    public sealed class NetworkDesignParams
    {
        public string NetworkKind { get; set; } = "Канализация";
        public double DiameterMm { get; set; } = 200;
        public double MinDepthM { get; set; } = 1.2;
        public double WellSpacingM { get; set; } = 50;
        public double CorridorHalfWidthM { get; set; } = 40;

        // Нормативы уклонов
        public double MinSlope { get; set; } = 0.008;      // самотечная канализация
        public double MaxSlope { get; set; } = 0.15;

        // Расценки (условные, правятся в одном месте)
        public double PipeRatePerM { get; set; } = 1800;
        public double EarthRatePerM3 { get; set; } = 750;
        public double WellRateEach { get; set; } = 180000;
        public double CrossingRelocationRate { get; set; } = 450000;

        public double TrenchWidthM => 0.6 + 0.4 * DiameterMm / 1000.0;

        /// <summary>Расчётный расход, л/с. Если не задан — оценивается по нормативу водоотведения.</summary>
        public double FlowLps { get; set; }

        /// <summary>Предельная глубина самотечной сети, после которой нужна КНС.</summary>
        public double MaxGravityDepthM { get; set; } = 6.0;

        public double KnsRateEach { get; set; } = 8500000;
        public double KnsEnergyRatePerKwh { get; set; } = 5.5;

        // Камеры, компенсаторы, футляры — зависят от типа сети
        public string Material { get; set; } = "Пластик";
        public bool HasChambers { get; set; }
        public double ChamberIntervalM { get; set; } = 150;
        public double ChamberRateEach { get; set; } = 950000;
        public bool HasCompensators { get; set; }
        public double CompensatorIntervalM { get; set; } = 100;
        public double CompensatorRateEach { get; set; } = 320000;
        public bool NeedsCasingAtCrossings { get; set; }
        public double CasingRateEach { get; set; } = 260000;
        public string WellName { get; set; } = "колодец";
    }

    /// <summary>Вариант трассы сети.</summary>
    public sealed class NetworkVariant
    {
        public int Index { get; set; }
        public double OffsetM { get; set; }
        public bool OutsideCorridor { get; set; }
        public string Title => $"Вариант {Index}: смещение {OffsetM:+0;-0;0} м{(OutsideCorridor ? " (вне коридора)" : string.Empty)}";
        public List<(double E, double N, double Z)> Points { get; } = new();

        public double LengthM { get; set; }
        public double AvgDepthM { get; set; }
        public double EarthM3 { get; set; }
        public int Crossings { get; set; }
        public int PerpendicularCrossings { get; set; }
        public double MinSlopeActual { get; set; }
        public double MaxSlopeActual { get; set; }
        public bool SlopesOk { get; set; }
        public bool DepthOk { get; set; }

        public double PipeCost { get; set; }
        public double EarthCost { get; set; }
        public double WellsCost { get; set; }
        public double RelocationCost { get; set; }
        public double KnsCost { get; set; }
        public double EnergyCost { get; set; }
        public double ChambersCost { get; set; }
        public double CompensatorsCost { get; set; }
        public double CasingCost { get; set; }
        public int Chambers { get; set; }
        public int Compensators { get; set; }
        public int Casings { get; set; }
        public string Material { get; set; } = string.Empty;
        public bool NeedsKns { get; set; }
        public List<(double Station, double E, double N, string Kind)> Wells { get; } = new();
        public HydraulicResult? Hydraulics { get; set; }
        public double TotalCost => PipeCost + EarthCost + WellsCost + RelocationCost + KnsCost + EnergyCost
                                    + ChambersCost + CompensatorsCost + CasingCost;
        public bool PassesNorms => SlopesOk && DepthOk && (Hydraulics?.PassesNorms ?? true);
    }

    /// <summary>Результат гидравлического расчёта самотечного участка.</summary>
    public sealed class HydraulicResult
    {
        public double FlowLps { get; set; }
        public double DiameterMm { get; set; }
        public double Slope { get; set; }
        public double VelocityMs { get; set; }
        public double FillRatio { get; set; }
        public double MinSlopeRequired { get; set; }
        public bool VelocityOk { get; set; }
        public bool FillOk { get; set; }
        public bool PassesNorms => VelocityOk && FillOk;
        public string Report { get; set; } = string.Empty;
    }

    /// <summary>
    /// Мастер трассы инженерной сети: варианты в заданном коридоре и за его пределами,
    /// с учётом рельефа, пересечений с существующими сетями и стоимости перекладки.
    /// </summary>
    public static class NetworkRouteEngine
    {
        public static List<NetworkVariant> Build(
            (double E, double N) start,
            (double E, double N) finish,
            Func<double, double, double> terrainZ,
            NetworkDesignParams p,
            IEnumerable<(string Name, List<(double E, double N)> Points)> existing,
            int insideCount = 5,
            int outsideCount = 4)
        {
            var variants = new List<NetworkVariant>();
            double length = Hypot(finish.E - start.E, finish.N - start.N);
            if (length < 20) return variants;

            double dx = finish.E - start.E, dy = finish.N - start.N;
            double ux = dx / length, uy = dy / length;
            double nx = -uy, ny = ux;

            var offsets = new List<(double Offset, bool Outside)>();
            double c = Math.Max(10, p.CorridorHalfWidthM);

            // Внутри коридора — равномерно
            for (int i = 0; i < insideCount; i++)
            {
                double t = insideCount == 1 ? 0 : (double)i / (insideCount - 1);
                offsets.Add((-c + 2 * c * t, false));
            }

            // За пределами — крупный шаг, чтобы не гонять сотни запросов
            for (int i = 0; i < outsideCount; i++)
            {
                double sign = i % 2 == 0 ? 1 : -1;
                double mult = i < 2 ? 1.6 : 2.2;
                offsets.Add((sign * c * mult, true));
            }

            int idx = 1;
            foreach (var (offset, outside) in offsets)
            {
                var pts = new List<(double E, double N)>();
                const int samples = 32;
                for (int i = 0; i <= samples; i++)
                {
                    double t = (double)i / samples;
                    double bend = Math.Sin(Math.PI * t) * offset;
                    pts.Add((start.E + dx * t + nx * bend, start.N + dy * t + ny * bend));
                }

                variants.Add(Evaluate(idx++, offset, outside, pts, terrainZ, p, existing));
            }

            return variants.OrderBy(v => v.PassesNorms ? 0 : 1).ThenBy(v => v.TotalCost).ToList();
        }

        private static NetworkVariant Evaluate(
            int index, double offset, bool outside,
            List<(double E, double N)> pts,
            Func<double, double, double> terrainZ,
            NetworkDesignParams p,
            IEnumerable<(string Name, List<(double E, double N)> Points)> existing)
        {
            var v = new NetworkVariant { Index = index, OffsetM = Math.Round(offset, 0), OutsideCorridor = outside };

            double length = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                double z = terrainZ(pts[i].E, pts[i].N);
                v.Points.Add((pts[i].E, pts[i].N, z));
                if (i > 0) length += Hypot(pts[i].E - pts[i - 1].E, pts[i].N - pts[i - 1].N);
            }
            v.LengthM = Math.Round(length, 1);

            // Глубина: минимальное заглубление по нормативу, ниже — по рельефу
            double minDepth = p.MinDepthM;
            double maxDepth = 0, sumDepth = 0;
            for (int i = 0; i < v.Points.Count; i++)
            {
                double depth = minDepth;
                if (i > 0)
                {
                    double drop = v.Points[i - 1].Z - v.Points[i].Z;
                    if (drop > 0) depth = Math.Max(minDepth, minDepth + drop * 0.6);
                }
                maxDepth = Math.Max(maxDepth, depth);
                sumDepth += depth;
            }
            v.AvgDepthM = Math.Round(sumDepth / Math.Max(1, v.Points.Count), 2);
            v.DepthOk = v.AvgDepthM >= p.MinDepthM - 0.01;

            // Уклоны
            double minSlope = double.MaxValue, maxSlope = 0;
            for (int i = 1; i < v.Points.Count; i++)
            {
                double d = Hypot(v.Points[i].E - v.Points[i - 1].E, v.Points[i].N - v.Points[i - 1].N);
                if (d < 0.5) continue;
                double slope = (v.Points[i - 1].Z - v.Points[i].Z) / d;
                minSlope = Math.Min(minSlope, slope);
                maxSlope = Math.Max(maxSlope, slope);
            }
            v.MinSlopeActual = Math.Round(minSlope == double.MaxValue ? 0 : minSlope, 4);
            v.MaxSlopeActual = Math.Round(maxSlope, 4);
            v.SlopesOk = v.MinSlopeActual >= p.MinSlope - 1e-6 && v.MaxSlopeActual <= p.MaxSlope + 1e-6;

            // Земляные работы
            v.EarthM3 = Math.Round(v.LengthM * p.TrenchWidthM * v.AvgDepthM, 0);

            // Колодцы по нормативу (шаг по диаметру, поворотные, концевые)
            PlaceWells(v, p);

            // Гидравлика по среднему уклону трассы
            double avgSlope = v.LengthM > 0 ? (v.Points[0].Z - v.Points[^1].Z) / v.LengthM : 0;
            double flow = p.FlowLps > 0 ? p.FlowLps : 1.0;
            v.Hydraulics = CalcHydraulics(flow, p.DiameterMm, avgSlope, p.NetworkKind);

            // КНС: если требуемая глубина больше предельной для самотечной сети
            v.NeedsKns = maxDepth > p.MaxGravityDepthM;
            if (v.NeedsKns)
            {
                v.KnsCost = Math.Round(p.KnsRateEach, 0);
                double headM = maxDepth - p.MaxGravityDepthM + 6.0;
                double powerKw = 9.81 * (flow / 1000.0) * headM / 0.65;
                v.EnergyCost = Math.Round(powerKw * 24 * 365 * p.KnsEnergyRatePerKwh * 0.25, 0);
            }

            // Пересечения с существующими сетями
            int crossings = 0, perpendicular = 0;
            foreach (var net in existing)
            {
                if (net.Points == null || net.Points.Count < 2) continue;
                foreach (var (angleDeg, _) in FindCrossings(net.Points, pts))
                {
                    crossings++;
                    if (angleDeg > 70) perpendicular++;
                }
            }
            v.Crossings = crossings;
            v.PerpendicularCrossings = perpendicular;

            // Стоимость
            v.PipeCost = Math.Round(v.LengthM * p.PipeRatePerM, 0);
            v.EarthCost = Math.Round(v.EarthM3 * p.EarthRatePerM3, 0);
            v.WellsCost = Math.Round(v.Wells.Count * p.WellRateEach, 0);

            // Перекладка: перпендикулярные пересечения дешевле (короче вскрытие)
            double relocation = perpendicular * p.CrossingRelocationRate * 0.8 +
                                (crossings - perpendicular) * p.CrossingRelocationRate * 1.25;
            v.RelocationCost = Math.Round(relocation, 0);

            // Камеры, компенсаторы, футляры — зависят от типа сети
            v.Material = p.Material;
            if (p.HasChambers && p.ChamberIntervalM > 0)
            {
                v.Chambers = (int)Math.Ceiling(v.LengthM / p.ChamberIntervalM) + 1;
                v.ChambersCost = Math.Round(v.Chambers * p.ChamberRateEach, 0);
            }
            if (p.HasCompensators && p.CompensatorIntervalM > 0)
            {
                v.Compensators = (int)Math.Floor(v.LengthM / p.CompensatorIntervalM);
                v.CompensatorsCost = Math.Round(v.Compensators * p.CompensatorRateEach, 0);
            }
            if (p.NeedsCasingAtCrossings && v.Crossings > 0)
            {
                v.Casings = v.Crossings;
                v.CasingCost = Math.Round(v.Casings * p.CasingRateEach, 0);
            }

            return v;
        }

        /// <summary>Найти пересечения сети с трассой: угол и точки.</summary>
        private static List<(double AngleDeg, (double E, double N) Point)> FindCrossings(
            List<(double E, double N)> net, List<(double E, double N)> route)
        {
            var list = new List<(double, (double, double))>();

            for (int i = 1; i < net.Count; i++)
            {
                for (int k = 1; k < route.Count; k++)
                {
                    if (!TryIntersect(net[i - 1], net[i], route[k - 1], route[k], out var pt)) continue;

                    double a1 = Math.Atan2(net[i].N - net[i - 1].N, net[i].E - net[i - 1].E);
                    double a2 = Math.Atan2(route[k].N - route[k - 1].N, route[k].E - route[k - 1].E);
                    double diff = Math.Abs(a1 - a2) * 180.0 / Math.PI;
                    if (diff > 90) diff = 180 - diff;
                    list.Add((diff, pt));
                }
            }
            return list;
        }

        private static bool TryIntersect((double E, double N) a, (double E, double N) b,
                                         (double E, double N) c, (double E, double N) d,
                                         out (double E, double N) point)
        {
            point = default;
            double r_x = b.E - a.E, r_y = b.N - a.N;
            double s_x = d.E - c.E, s_y = d.N - c.N;
            double denom = r_x * s_y - r_y * s_x;
            if (Math.Abs(denom) < 1e-12) return false;

            double t = ((c.E - a.E) * s_y - (c.N - a.N) * s_x) / denom;
            double u = ((c.E - a.E) * r_y - (c.N - a.N) * r_x) / denom;
            if (t < 0 || t > 1 || u < 0 || u > 1) return false;

            point = (a.E + t * r_x, a.N + t * r_y);
            return true;
        }

        /// <summary>
        /// Гидравлический расчёт самотечного участка: скорость и наполнение по формуле Шези—Маннинга
        /// (n = 0,014), проверка минимальной скорости и наполнения по СП 32.13330.
        /// </summary>
        public static HydraulicResult CalcHydraulics(double flowLps, double diameterMm, double slope, string kind)
        {
            double d = diameterMm / 1000.0;
            double q = Math.Max(1e-6, flowLps / 1000.0);
            const double n = 0.014;

            var res = new HydraulicResult { FlowLps = flowLps, DiameterMm = diameterMm, Slope = Math.Round(slope, 4) };

            // Минимальные уклоны по СП 32.13330 (для самотечных сетей)
            double minSlope = diameterMm <= 150 ? 0.008 : diameterMm <= 200 ? 0.007
                            : diameterMm <= 300 ? 0.005 : diameterMm <= 400 ? 0.004 : 0.003;
            res.MinSlopeRequired = minSlope;

            double useSlope = Math.Max(Math.Abs(slope), 0.0005);

            double bestHd = 1.0, bestV = 0;
            for (int i = 10; i <= 100; i++)
            {
                double hd = i / 100.0;
                double theta = 2.0 * Math.Acos(1.0 - 2.0 * hd);
                double area = (d * d / 8.0) * (theta - Math.Sin(theta));
                double wetted = (d / 2.0) * theta;
                if (area <= 1e-9 || wetted <= 1e-9) continue;

                double R = area / wetted;
                double v = (1.0 / n) * Math.Pow(R, 2.0 / 3.0) * Math.Sqrt(useSlope);
                double capacity = area * v;

                bestHd = hd;
                bestV = v;
                if (capacity >= q) break;
            }

            res.FillRatio = Math.Round(bestHd, 2);
            res.VelocityMs = Math.Round(bestV, 2);

            double vMin = kind == "Канализация" ? 0.7 : 0.5;
            res.VelocityOk = res.VelocityMs >= vMin && res.VelocityMs <= 8.0;
            res.FillOk = res.FillRatio <= 0.8 && Math.Abs(slope) >= minSlope * 0.9;

            var sb = new StringBuilder();
            sb.AppendLine($"  Гидравлика: Q = {flowLps:N1} л/с, Ø{diameterMm:F0} мм, уклон {slope:F4}");
            sb.AppendLine($"    Скорость v = {res.VelocityMs:F2} м/с (норма ≥ {vMin:F2}, ≤ 8,0) — {(res.VelocityOk ? "ок" : "не проходит")}");
            sb.AppendLine($"    Наполнение h/d = {res.FillRatio:F2} (норма ≤ 0,80) — {(res.FillOk ? "ок" : "не проходит")}");
            sb.AppendLine($"    Минимальный уклон по СП 32.13330: {minSlope:F4}");
            res.Report = sb.ToString();

            return res;
        }

        /// <summary>Нормативная расстановка колодцев: через интервал по диаметру, плюс поворотные и концевые.</summary>
        public static void PlaceWells(NetworkVariant v, NetworkDesignParams p)
        {
            v.Wells.Clear();
            if (v.Points.Count < 2) return;

            // Интервал между колодцами по диаметру (СП 32.13330)
            double spacing = p.DiameterMm <= 150 ? 35 : p.DiameterMm <= 200 ? 50
                           : p.DiameterMm <= 300 ? 75 : p.DiameterMm <= 400 ? 100 : 150;

            double station = 0;
            v.Wells.Add((0, v.Points[0].E, v.Points[0].N, "начальный"));

            for (int i = 1; i < v.Points.Count; i++)
            {
                double seg = Hypot(v.Points[i].E - v.Points[i - 1].E, v.Points[i].N - v.Points[i - 1].N);
                station += seg;

                // Поворотный колодец
                if (i < v.Points.Count - 1)
                {
                    double a1 = Math.Atan2(v.Points[i].N - v.Points[i - 1].N, v.Points[i].E - v.Points[i - 1].E);
                    double a2 = Math.Atan2(v.Points[i + 1].N - v.Points[i].N, v.Points[i + 1].E - v.Points[i].E);
                    double turn = Math.Abs(a1 - a2) * 180.0 / Math.PI;
                    if (turn > 30)
                        v.Wells.Add((Math.Round(station, 1), v.Points[i].E, v.Points[i].N, "поворотный"));
                }

                // Линейные колодцы
                double lastStation = v.Wells.Count > 0 ? v.Wells[^1].Station : 0;
                if (station - lastStation >= spacing)
                {
                    v.Wells.Add((Math.Round(station, 1), v.Points[i].E, v.Points[i].N, "линейный"));
                }
            }

            var last = v.Points[^1];
            double totalStation = v.Wells.Count > 0 ? v.Wells[^1].Station : 0;
            if (Math.Abs(totalStation - v.LengthM) > 1.0)
                v.Wells.Add((Math.Round(v.LengthM, 1), last.E, last.N, "концевой"));
        }

        public static string BuildReport(IReadOnlyList<NetworkVariant> variants, NetworkDesignParams p)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"МАСТЕР СЕТИ: {p.NetworkKind}, Ø{p.DiameterMm:F0} мм");
            sb.AppendLine($"  Коридор: ±{p.CorridorHalfWidthM:F0} м (плюс проверка 1,6× и 2,2× за границей)");
            sb.AppendLine($"  Нормативы: уклон {p.MinSlope:F3}…{p.MaxSlope:F2}, заглубление не менее {p.MinDepthM:F2} м");
            sb.AppendLine();
            sb.AppendLine("  Вар. | Смещ., м | Длина, м | Глуб. | Сетей | Из них ⟂ | Земля, м³ | Колодцев | Стоимость, ₽ | Нормы");
            sb.AppendLine("  -----+----------+----------+-------+-------+----------+-----------+----------+--------------+-------");

            foreach (var v in variants)
            {
                sb.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "  {0,4} | {1,8} | {2,8:N0} | {3,5:F1} | {4,5} | {5,8} | {6,9:N0} | {7,8} | {8,12:N0} | {9}",
                    v.Index, v.OffsetM, v.LengthM, v.AvgDepthM, v.Crossings, v.PerpendicularCrossings,
                    v.EarthM3, v.Wells.Count, v.TotalCost, v.PassesNorms ? "проходит" : "отклонения"));
            }

            var best = variants.FirstOrDefault();
            if (best != null)
            {
                sb.AppendLine();
                sb.AppendLine($"РЕКОМЕНДАЦИЯ: {best.Title} — {best.TotalCost:N0} ₽, длина {best.LengthM:N0} м");
                if (best.Crossings > 0)
                    sb.AppendLine($"  Пересечений с сетями: {best.Crossings} (перпендикулярных {best.PerpendicularCrossings}) — перекладка учтена в стоимости.");
                if (best.OutsideCorridor)
                    sb.AppendLine("  ВНИМАНИЕ: лучший вариант выходит за заданный коридор — требуется согласование выхода.");
                if (!best.PassesNorms)
                    sb.AppendLine("  ВНИМАНИЕ: есть отклонения по уклону или заглублению — нужно обоснование или корректировка.");

                int turnWells = best.Wells.Count(w => w.Kind == "поворотный");
                sb.AppendLine($"  {p.WellName}: {best.Wells.Count} (поворотных {turnWells}, шаг по Ø{p.DiameterMm:F0} мм)");
                if (best.Chambers > 0)
                    sb.AppendLine($"  Камер: {best.Chambers} — {best.ChambersCost:N0} ₽");
                if (best.Compensators > 0)
                    sb.AppendLine($"  Компенсаторов: {best.Compensators} (через {p.CompensatorIntervalM:F0} м) — {best.CompensatorsCost:N0} ₽");
                if (best.Casings > 0)
                    sb.AppendLine($"  Футляров на пересечениях: {best.Casings} — {best.CasingCost:N0} ₽");
                sb.AppendLine($"  Материал: {best.Material}; труба {p.PipeRatePerM:N0} ₽/м");
                if (best.NeedsKns)
                    sb.AppendLine($"  ТРЕБУЕТСЯ КНС: глубина превышает {p.MaxGravityDepthM:F1} м — в стоимости учтена станция {best.KnsCost:N0} ₽ и энергия {best.EnergyCost:N0} ₽/год.");
                if (best.Hydraulics != null)
                {
                    sb.AppendLine();
                    sb.AppendLine(best.Hydraulics.Report);
                }
            }

            return sb.ToString();
        }

        public static void ExportDxf(string path, IReadOnlyList<NetworkVariant> variants, int bestIndex)
        {
            using var dxf = new SimpleDxfWriter("СЕТЬ");
            foreach (var v in variants)
            {
                string layer = v.Index == bestIndex ? "СЕТЬ_ЛУЧШИЙ" : $"СЕТЬ_ВАРИАНТ_{v.Index}";
                dxf.Polyline(v.Points.Select(p => (p.E, p.N)).ToList(), false, layer);

                var first = v.Points.FirstOrDefault();
                dxf.Text(first.E, first.N + 4 * v.Index, 3,
                    $"В{v.Index}: {v.LengthM:N0} м, {v.TotalCost / 1_000_000.0:F1} млн", "СЕТЬ_ПОДПИСИ");
            }
            dxf.Save(path);
        }

        public static void ExportExcel(string path, IReadOnlyList<NetworkVariant> variants, NetworkDesignParams p)
        {
            using var wb = new XLWorkbook();
            var ws = wb.AddWorksheet("Варианты сети");

            ws.Cell(1, 1).Value = $"Варианты трассы сети: {p.NetworkKind}, Ø{p.DiameterMm:F0} мм";
            ws.Cell(1, 1).Style.Font.Bold = true;
            ws.Cell(2, 1).Value = $"Коридор ±{p.CorridorHalfWidthM:F0} м · уклон {p.MinSlope:F3}…{p.MaxSlope:F2} · заглубление ≥ {p.MinDepthM:F2} м";

            string[] headers = { "Вариант", "Смещение, м", "Вне коридора", "Длина, м", "Ср. глубина, м",
                                 "Пересечений", "Перпендикулярных", "Земляные, м³", "Колодцев",
                                 "Труба, ₽", "Земля, ₽", "Колодцы, ₽", "Перекладка, ₽", "КНС, ₽", "Энергия, ₽/год",
                                 "Скорость, м/с", "Наполнение", "Камеры", "Компенсаторы", "Футляры", "Материал",
                                 "Итого, ₽", "Нормы" };

            for (int i = 0; i < headers.Length; i++)
            {
                ws.Cell(4, i + 1).Value = headers[i];
                ws.Cell(4, i + 1).Style.Font.Bold = true;
                ws.Cell(4, i + 1).Style.Fill.BackgroundColor = XLColor.FromHtml("#DDE7F5");
            }

            int row = 4;
            foreach (var v in variants)
            {
                row++;
                ws.Cell(row, 1).Value = v.Index;
                ws.Cell(row, 2).Value = v.OffsetM;
                ws.Cell(row, 3).Value = v.OutsideCorridor ? "да" : "нет";
                ws.Cell(row, 4).Value = v.LengthM;
                ws.Cell(row, 5).Value = v.AvgDepthM;
                ws.Cell(row, 6).Value = v.Crossings;
                ws.Cell(row, 7).Value = v.PerpendicularCrossings;
                ws.Cell(row, 8).Value = v.EarthM3;
                ws.Cell(row, 9).Value = v.Wells.Count;
                ws.Cell(row, 10).Value = v.PipeCost;
                ws.Cell(row, 11).Value = v.EarthCost;
                ws.Cell(row, 12).Value = v.WellsCost;
                ws.Cell(row, 13).Value = v.RelocationCost;
                ws.Cell(row, 14).Value = v.KnsCost;
                ws.Cell(row, 15).Value = v.EnergyCost;
                ws.Cell(row, 16).Value = v.Hydraulics?.VelocityMs ?? 0;
                ws.Cell(row, 17).Value = v.Hydraulics?.FillRatio ?? 0;
                ws.Cell(row, 18).Value = v.Chambers;
                ws.Cell(row, 19).Value = v.Compensators;
                ws.Cell(row, 20).Value = v.Casings;
                ws.Cell(row, 21).Value = v.Material;
                ws.Cell(row, 22).Value = v.TotalCost;
                ws.Cell(row, 23).Value = v.PassesNorms ? "проходит" : "отклонения";
                if (!v.PassesNorms) ws.Cell(row, 23).Style.Font.FontColor = XLColor.Red;
            }

            ws.Columns().AdjustToContents();
            wb.SaveAs(path);
        }

        private static double Hypot(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);
    }
}
