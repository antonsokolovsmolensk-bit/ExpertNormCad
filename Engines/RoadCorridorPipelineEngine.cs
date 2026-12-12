using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Engines
{
    /// <summary>Параметры комплексного проектирования дороги.</summary>
    public sealed class PipelineSettings
    {
        public double Q20 { get; set; } = 115.0;          // л/с·га (Владивосток)
        public double RunoffCoeff { get; set; } = 0.95;   // асфальт
        public double InletSpacingM { get; set; } = 40.0;
        public double PoleSpacingM { get; set; } = 32.0;
        public double LampFluxLm { get; set; } = 15000.0;
        public double Utilization { get; set; } = 0.35;
        public double Maintenance { get; set; } = 0.8;
        public double NormLux { get; set; } = 15.0;       // Б1/Б2, местная дорога
        public double WallMinHeightM { get; set; } = 1.5;
    }

    /// <summary>Элемент комплексного проекта: слой, геометрия, объём, стоимость.</summary>
    public sealed class PipelineElement
    {
        public string Layer { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public bool Closed { get; set; }
        public List<(double E, double N)> Points { get; } = new();
        public double Quantity { get; set; }
        public string Unit { get; set; } = string.Empty;
        public double CostRub { get; set; }
    }

    public sealed class PipelineResult
    {
        public List<PipelineElement> Elements { get; } = new();
        public string Report { get; set; } = string.Empty;
        public double TotalCostRub { get; set; }
        public double SmrCostRub { get; set; }
        public double PirCostRub { get; set; }
        public double SurveyCostRub { get; set; }
        public double DesignCostRub { get; set; }
        public double StormLengthM { get; set; }
        public double StormSlope { get; set; }
        public int StormSlopeBreaks { get; set; }
        public int Inlets { get; set; }
        public int Poles { get; set; }
        public double WallLengthM { get; set; }
        public double WallVolumeM3 { get; set; }
        public double IlluminanceLux { get; set; }
    }

    /// <summary>
    /// Сквозной комплекс по оси дороги: ливнёвка (лотки, дождеприёмники, трубы),
    /// подпорные стены на участках перепада, наружное освещение и сводная смета.
    /// Расчёты — по СП 32.13330 (расход), СП 52.13330 (освещённость), СП 34.13330.
    /// </summary>
    public static class RoadCorridorPipelineEngine
    {
        public const double PipeCostPerM = 5200.0;
        public const double InletCostRub = 38000.0;
        public const double PoleCostRub = 42000.0;
        public const double CableCostPerM = 450.0;
        public const double WallCostPerM3 = 14000.0;

        public static PipelineResult Design(
            IReadOnlyList<(double E, double N)> axis,
            double roadwayWidthM,
            double shoulderWidthM,
            Func<double, double, double> terrainZ,
            PipelineSettings? settings = null)
        {
            var s = settings ?? new PipelineSettings();
            var result = new PipelineResult();
            var axisPts = Resample(axis, 10.0);
            if (axisPts.Count < 2) { result.Report = "Ось короче 10 м — комплекс не рассчитан."; return result; }

            double length = PolylineLength(axisPts);
            double halfRoad = roadwayWidthM / 2.0;

            // ---------- 1. ЛИВНЁВКА ----------
            double areaHa = length * (roadwayWidthM + 2 * shoulderWidthM) / 10000.0;
            double qTotal = s.Q20 * areaHa * s.RunoffCoeff; // л/с
            double qSide = qTotal / 2.0;

            var leftEdge = RoadBodyEngine.Offset(axisPts, halfRoad);
            var rightEdge = RoadBodyEngine.Offset(axisPts, -halfRoad);
            AddLine(result, "ПР_Лоток", "Лоток левый", leftEdge, length, "м", 0);
            AddLine(result, "ПР_Лоток", "Лоток правый", rightEdge, length, "м", 0);

            // Продольный уклон по фактическим отметкам ЦММ вдоль правой кромки
            double sumDrop = 0, sumLen = 0;
            int slopeBreaks = 0;
            for (int i = 1; i < rightEdge.Count; i++)
            {
                double segLen = Math.Sqrt(Math.Pow(rightEdge[i].E - rightEdge[i - 1].E, 2) +
                                          Math.Pow(rightEdge[i].N - rightEdge[i - 1].N, 2));
                if (segLen < 1e-6) continue;
                double dz = terrainZ(rightEdge[i].E, rightEdge[i].N) - terrainZ(rightEdge[i - 1].E, rightEdge[i - 1].N);
                double segSlope = -dz / segLen; // положительный — вниз по ходу
                sumDrop += dz;
                sumLen += segLen;
                if (segSlope < 0.005) slopeBreaks++;
            }
            double terrainSlope = sumLen > 0 ? -sumDrop / sumLen : 0;
            double pipeSlope = Math.Clamp(terrainSlope, 0.005, 0.08);
            double diameter = ChooseDiameter(qSide / 1000.0, pipeSlope, out double velocity);

            // Дождеприёмники по шагу + в точках контруклона/плоского профиля
            var inletPositions = new List<(double E, double N)>();
            int inletsPerSide = Math.Max(2, (int)Math.Ceiling(length / s.InletSpacingM));
            for (int k = 0; k <= inletsPerSide; k++)
                inletPositions.Add(PointAtFraction(rightEdge, (double)k / inletsPerSide));
            for (int i = 1; i < rightEdge.Count; i++)
            {
                double segLen = Math.Sqrt(Math.Pow(rightEdge[i].E - rightEdge[i - 1].E, 2) +
                                          Math.Pow(rightEdge[i].N - rightEdge[i - 1].N, 2));
                if (segLen < 1e-6) continue;
                double dz = terrainZ(rightEdge[i].E, rightEdge[i].N) - terrainZ(rightEdge[i - 1].E, rightEdge[i - 1].N);
                if (-dz / segLen < 0.005)
                {
                    var p = rightEdge[i];
                    if (!inletPositions.Any(q => Math.Sqrt(Math.Pow(q.E - p.E, 2) + Math.Pow(q.N - p.N, 2)) < s.InletSpacingM * 0.5))
                        inletPositions.Add(p);
                }
            }
            foreach (var p in inletPositions)
            {
                AddSquare(result, "ПР_Дождеприемник", "Дождеприёмник", p, 1.0);
                result.Inlets++;
            }

            // Вторая сторона — по шагу (сток с левой половины)
            for (int k = 0; k <= inletsPerSide; k++)
            {
                var p = PointAtFraction(leftEdge, (double)k / inletsPerSide);
                AddSquare(result, "ПР_Дождеприемник", "Дождеприёмник", p, 1.0);
                result.Inlets++;
            }
            result.StormSlopeBreaks = slopeBreaks;
            result.StormSlope = pipeSlope;

            // труба вдоль оси на глубине (в плане — по кромке), сброс в низкую точку
            AddLine(result, "ПР_Ливневка", $"Труба Ø{Dia(diameter)} мм", rightEdge, length, "м", PipeCostPerM * length);
            result.StormLengthM = length;

            var low = rightEdge.OrderBy(p => terrainZ(p.E, p.N)).First();
            var outlet = (low.E + 8, low.N);
            AddLine(result, "ПР_Выпуск", "Выпуск ливнёвки", new List<(double E, double N)> { low, outlet }, 8, "м", 25000);

            // ---------- 2. ПОДПОРНЫЕ СТЕНЫ ----------
            double wallLen = 0, wallVol = 0;
            double lateralOffset = halfRoad + shoulderWidthM + 4.0;
            double minWallH = Math.Max(s.WallMinHeightM, 4.0 / 1.5); // откос 1:1,5 на вылете 4 м

            for (int side = -1; side <= 1; side += 2)
            {
                var edge = side > 0 ? leftEdge : rightEdge;
                var outer = RoadBodyEngine.Offset(axisPts, side * lateralOffset);
                int startIdx = -1;
                bool inWall = false;
                double segLen = 0, segMaxH = 0, maxUp = 0, maxDown = 0;

                void CloseWall(int lastIndex)
                {
                    if (!inWall) return;
                    int s = Math.Max(0, startIdx);
                    int e = Math.Max(s, Math.Min(lastIndex, edge.Count - 1));
                    if (segLen >= 5 && e > s)
                    {
                        // Для выемки стена идёт по кромке, для насыпи — по подошве откоса
                        var line = maxUp >= maxDown ? edge : outer;
                        var wall = new PipelineElement
                        {
                            Layer = "ПР_Подпорная_стена",
                            Name = $"Подпорная стена H≈{segMaxH:F1} м ({(maxUp >= maxDown ? "выемка" : "насыпь")})",
                            Unit = "м³"
                        };
                        for (int k = s; k <= e && k < line.Count; k++) wall.Points.Add(line[k]);
                        wall.Quantity = Math.Round(segLen * 0.5 * segMaxH * segMaxH, 1);
                        wall.CostRub = wall.Quantity * WallCostPerM3;
                        result.Elements.Add(wall);
                        wallLen += segLen;
                        wallVol += wall.Quantity;
                    }
                    inWall = false;
                }

                for (int i = 0; i < axisPts.Count; i++)
                {
                    int idx = Math.Min(i, Math.Min(edge.Count, outer.Count) - 1);
                    double zEdge = terrainZ(edge[idx].E, edge[idx].N);
                    double zOut = terrainZ(outer[idx].E, outer[idx].N);
                    double hUp = zOut - zEdge;     // склон выше дороги — выемка
                    double hDown = zEdge - zOut;   // дорога выше склона — насыпь
                    double h = Math.Max(hUp, hDown);

                    if (h >= minWallH)
                    {
                        if (!inWall)
                        {
                            inWall = true;
                            startIdx = idx;
                            segLen = 0;
                            segMaxH = h;
                            maxUp = hUp;
                            maxDown = hDown;
                        }
                        else
                        {
                            segLen += Math.Sqrt(Math.Pow(axisPts[i].E - axisPts[i - 1].E, 2) +
                                                Math.Pow(axisPts[i].N - axisPts[i - 1].N, 2));
                            segMaxH = Math.Max(segMaxH, h);
                            maxUp = Math.Max(maxUp, hUp);
                            maxDown = Math.Max(maxDown, hDown);
                        }
                    }
                    else if (inWall)
                    {
                        CloseWall(i - 1);
                    }
                }
                CloseWall(axisPts.Count - 1);
            }
            result.WallLengthM = wallLen;
            result.WallVolumeM3 = wallVol;

            // ---------- 3. ОСВЕЩЕНИЕ ----------
            int poles = Math.Max(2, (int)Math.Ceiling(length / s.PoleSpacingM) + 1);
            var poleEdge = RoadBodyEngine.Offset(axisPts, -(halfRoad + shoulderWidthM + 1.0));
            for (int k = 0; k < poles; k++)
            {
                var p = PointAtFraction(poleEdge, (double)k / (poles - 1));
                AddSquare(result, "ПР_Освещение", "Опора освещения", p, 0.6);
            }
            double eLux = s.LampFluxLm * poles * s.Utilization * s.Maintenance /
                          Math.Max(1.0, roadwayWidthM * length);
            result.IlluminanceLux = eLux;
            result.Poles = poles;

            double cable = length * 1.1;
            AddLine(result, "ПР_Кабель", "Кабель освещения", poleEdge, cable, "м", cable * CableCostPerM);

            // ---------- 4. СМЕТА ----------
            double roadAreaM2 = length * roadwayWidthM;
            double roadCost = roadAreaM2 * 2600.0;
            double stormCost = length * PipeCostPerM + result.Inlets * InletCostRub;
            double lightCost = poles * PoleCostRub + cable * CableCostPerM;
            double wallsCost = wallVol * WallCostPerM3;
            double smr = roadCost + stormCost + lightCost + wallsCost;

            // Изыскания и ПИР — отдельным блоком, чтобы можно было править объёмы
            double surveyCost = areaHa * 35000.0;          // геодезия, ₽/га
            double designCost = smr * 0.12;                // проектные работы, 12 % от СМР
            double pir = surveyCost + designCost;

            result.SmrCostRub = smr;
            result.SurveyCostRub = surveyCost;
            result.DesignCostRub = designCost;
            result.PirCostRub = pir;
            result.TotalCostRub = smr + pir;

            var sb = new StringBuilder();
            sb.AppendLine("КОМПЛЕКС ПО КОРИДОРУ (СП 32.13330 / СП 52.13330 / СП 34.13330)");
            sb.AppendLine(new string('=', 58));
            sb.AppendLine($"Длина оси: {length:N0} м; проезжая часть {roadwayWidthM:F1} м; обочины {shoulderWidthM:F1} м");
            sb.AppendLine();
            sb.AppendLine("ЛИВНЁВКА");
            sb.AppendLine($"  площадь стока: {areaHa:F3} га; q20={s.Q20:F0} л/с·га; φ={s.RunoffCoeff:F2}");
            sb.AppendLine($"  расход общий: {qTotal:F1} л/с; на сторону: {qSide:F1} л/с");
            sb.AppendLine($"  труба Ø{Dia(diameter)} мм, уклон {pipeSlope * 1000:F0}‰, скорость {velocity:F2} м/с " +
                          $"({(velocity >= 0.7 && velocity <= 8 ? "в норме 0,7–8" : "ПРОВЕРИТЬ скорость")})");
            sb.AppendLine($"  участков с уклоном <5‰: {slopeBreaks} (поставлены дополнительные дождеприёмники)");
            sb.AppendLine($"  дождеприёмников: {result.Inlets}; длина сети: {result.StormLengthM:N0} м");
            sb.AppendLine();
            sb.AppendLine("ПОДПОРНЫЕ СТЕНЫ");
            sb.AppendLine($"  порог по поперечному уклону: перепад ≥{minWallH:F1} м на вылете 4 м (откос 1:1,5)");
            sb.AppendLine($"  участков: {result.Elements.Count(e => e.Layer == "ПР_Подпорная_стена")}; " +
                          $"длина {wallLen:N0} м; объём {wallVol:N1} м³");
            sb.AppendLine();
            sb.AppendLine("ОСВЕЩЕНИЕ");
            sb.AppendLine($"  опор: {poles} с шагом {s.PoleSpacingM:F0} м; светильник {s.LampFluxLm:N0} лм");
            sb.AppendLine($"  средняя освещённость: {eLux:F1} лк при норме {s.NormLux:F1} лк " +
                          $"({(eLux >= s.NormLux ? "норма выполнена" : "НЕ ВЫПОЛНЕНА — уменьшить шаг/увеличить поток")})");
            sb.AppendLine($"  кабель: {cable:N0} м; потеря напряжения проверяется по ПУЭ при пуске");
            sb.AppendLine();
            sb.AppendLine("СМЕТА (укрупнённо)");
            sb.AppendLine("  СМР:");
            sb.AppendLine($"    дорожная одежда: {roadAreaM2:N0} м² × 2 600 ₽ = {roadCost:N0} ₽");
            sb.AppendLine($"    ливнёвка: {stormCost:N0} ₽");
            sb.AppendLine($"    стены: {wallsCost:N0} ₽");
            sb.AppendLine($"    освещение: {lightCost:N0} ₽");
            sb.AppendLine($"    итого СМР: {smr:N0} ₽");
            sb.AppendLine("  ИЗЫСКАНИЯ И ПИР:");
            sb.AppendLine($"    геодезия: {areaHa:F3} га × 35 000 ₽ = {surveyCost:N0} ₽");
            sb.AppendLine($"    проектирование (12 % от СМР): {designCost:N0} ₽");
            sb.AppendLine($"    итого ПИР: {pir:N0} ₽");
            sb.AppendLine($"  ВСЕГО с изысканиями: {result.TotalCostRub:N0} ₽");
            result.Report = sb.ToString();
            return result;
        }

        // ---------- вспомогательные ----------

        private static string Dia(double d) => d.ToString("F0");

        private static double ChooseDiameter(double qM3s, double slope, out double velocity)
        {
            double[] dims = { 0.3, 0.4, 0.5, 0.6, 0.8, 1.0 };
            foreach (double d in dims)
            {
                double area = Math.PI * d * d / 4.0;
                double r = d / 4.0;
                double cap = (1.0 / 0.013) * area * Math.Pow(r, 2.0 / 3.0) * Math.Sqrt(slope);
                if (cap >= qM3s)
                {
                    velocity = qM3s / area;
                    return d * 1000.0;
                }
            }
            velocity = qM3s / (Math.PI * 1.0 * 1.0 / 4.0);
            return 1000.0;
        }

        private static void AddLine(PipelineResult r, string layer, string name,
            IReadOnlyList<(double E, double N)> pts, double qty, string unit, double cost)
        {
            if (pts.Count < 2) return;
            var e = new PipelineElement { Layer = layer, Name = name, Quantity = Math.Round(qty, 1), Unit = unit, CostRub = cost };
            e.Points.AddRange(pts);
            r.Elements.Add(e);
        }

        private static void AddSquare(PipelineResult r, string layer, string name, (double E, double N) p, double size)
        {
            var e = new PipelineElement { Layer = layer, Name = name, Closed = true, Quantity = 1, Unit = "шт." };
            e.Points.Add((p.E - size / 2, p.N - size / 2));
            e.Points.Add((p.E + size / 2, p.N - size / 2));
            e.Points.Add((p.E + size / 2, p.N + size / 2));
            e.Points.Add((p.E - size / 2, p.N + size / 2));
            r.Elements.Add(e);
        }

        private static (double E, double N) PointAtFraction(IReadOnlyList<(double E, double N)> pts, double t)
        {
            double total = PolylineLength(pts);
            double target = Math.Clamp(t, 0, 1) * total;
            double acc = 0;
            for (int i = 1; i < pts.Count; i++)
            {
                double seg = Math.Sqrt(Math.Pow(pts[i].E - pts[i - 1].E, 2) + Math.Pow(pts[i].N - pts[i - 1].N, 2));
                if (acc + seg >= target)
                {
                    double k = seg < 1e-9 ? 0 : (target - acc) / seg;
                    return (pts[i - 1].E + (pts[i].E - pts[i - 1].E) * k,
                            pts[i - 1].N + (pts[i].N - pts[i - 1].N) * k);
                }
                acc += seg;
            }
            return pts[^1];
        }

        private static List<(double E, double N)> Resample(IReadOnlyList<(double E, double N)> pts, double step)
        {
            var res = new List<(double E, double N)>();
            if (pts.Count < 2) return res;
            res.Add(pts[0]);
            double carry = 0;
            for (int i = 1; i < pts.Count; i++)
            {
                double seg = Math.Sqrt(Math.Pow(pts[i].E - pts[i - 1].E, 2) + Math.Pow(pts[i].N - pts[i - 1].N, 2));
                if (seg < 1e-9) continue;
                double t = step - carry;
                while (t < seg)
                {
                    double k = t / seg;
                    res.Add((pts[i - 1].E + (pts[i].E - pts[i - 1].E) * k, pts[i - 1].N + (pts[i].N - pts[i - 1].N) * k));
                    t += step;
                }
                carry = (carry + seg) % step;
            }
            if (res.Count > 0 && Math.Sqrt(Math.Pow(res[^1].E - pts[^1].E, 2) + Math.Pow(res[^1].N - pts[^1].N, 2)) > 0.05)
                res.Add(pts[^1]);
            return res;
        }

        private static double PolylineLength(IReadOnlyList<(double E, double N)> pts)
        {
            double len = 0;
            for (int i = 1; i < pts.Count; i++)
                len += Math.Sqrt(Math.Pow(pts[i].E - pts[i - 1].E, 2) + Math.Pow(pts[i].N - pts[i - 1].N, 2));
            return len;
        }
    }
}
