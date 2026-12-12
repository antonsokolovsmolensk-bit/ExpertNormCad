using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ClosedXML.Excel;

namespace ExpertNormCAD.Engines
{
    /// <summary>Точка продольного профиля.</summary>
    public sealed class ProfilePoint
    {
        public double StationM { get; set; }
        public double GroundZ { get; set; }
        public double DesignZ { get; set; }
        public double GradePermille { get; set; }
    }

    /// <summary>Ведомость перекладки сети: что и на сколько удлиняется.</summary>
    public sealed class RelocationItem
    {
        public string Network { get; set; } = string.Empty;
        public double LengthBeforeM { get; set; }
        public double LengthAfterM { get; set; }
        public List<(double E, double N)> Bypass { get; } = new();
    }

    /// <summary>
    /// Проектные документы: продольный профиль, схема моста, перекладка сетей,
    /// схема движения с расчётом фаз светофора и план работ. Чертежи — DXF, ведомости — Excel.
    /// </summary>
    public static class DesignDocsEngine
    {
        // ================= ПРОДОЛЬНЫЙ ПРОФИЛЬ =================

        public static List<ProfilePoint> BuildProfile(IReadOnlyList<(double E, double N, double Z)> route, double stepM = 10)
        {
            var result = new List<ProfilePoint>();
            if (route.Count < 2) return result;

            var stations = new List<double> { 0 };
            var grounds = new List<double> { route[0].Z };

            double dist = 0;
            for (int i = 1; i < route.Count; i++)
            {
                double seg = Hypot(route[i].E - route[i - 1].E, route[i].N - route[i - 1].N);
                int steps = Math.Max(1, (int)Math.Ceiling(seg / stepM));
                for (int k = 1; k <= steps; k++)
                {
                    double t = (double)k / steps;
                    stations.Add(dist + seg * t);
                    grounds.Add(route[i - 1].Z + (route[i].Z - route[i - 1].Z) * t);
                }
                dist += seg;
            }

            // Красная линия — сглаженный рельеф (баланс выемки/насыпи)
            var design = new List<double>();
            for (int i = 0; i < grounds.Count; i++)
            {
                int from = Math.Max(0, i - 4), to = Math.Min(grounds.Count - 1, i + 4);
                double sum = 0;
                for (int k = from; k <= to; k++) sum += grounds[k];
                design.Add(sum / (to - from + 1));
            }

            for (int i = 0; i < stations.Count; i++)
            {
                double grade = 0;
                if (i > 0)
                {
                    double ds = stations[i] - stations[i - 1];
                    if (ds > 0.1) grade = (design[i] - design[i - 1]) / ds * 1000.0;
                }
                result.Add(new ProfilePoint
                {
                    StationM = Math.Round(stations[i], 1),
                    GroundZ = Math.Round(grounds[i], 2),
                    DesignZ = Math.Round(design[i], 2),
                    GradePermille = Math.Round(grade, 1)
                });
            }
            return result;
        }

        /// <summary>Чертёж продольного профиля в DXF: сетка, чёрная и красная линии, подписи пикетов.</summary>
        public static void ExportProfileDxf(string path, IReadOnlyList<ProfilePoint> profile, double verticalScale = 10.0)
        {
            if (profile.Count < 2) return;

            using var dxf = new SimpleDxfWriter("ПРОФИЛЬ");
            double minZ = profile.Min(p => Math.Min(p.GroundZ, p.DesignZ));
            double maxZ = profile.Max(p => Math.Max(p.GroundZ, p.DesignZ));
            double zPad = Math.Max(1.0, (maxZ - minZ) * 0.15);

            double Y(double z) => (z - minZ + zPad) * verticalScale;

            // Сетка: горизонтали через 1 м, вертикали через 100 м
            for (double z = Math.Floor(minZ); z <= maxZ + zPad; z += 1.0)
                dxf.Line(0, Y(z), profile[^1].StationM, Y(z), "СЕТКА");

            for (double s = 0; s <= profile[^1].StationM; s += 100)
            {
                dxf.Line(s, Y(minZ - zPad), s, Y(maxZ + zPad), "СЕТКА");
                dxf.Text(s + 2, Y(minZ - zPad) + 4, 4, $"{s / 100:F0}", "ПИКЕТЫ");
            }

            var groundPts = profile.Select(p => (p.StationM, Y(p.GroundZ))).ToList();
            var designPts = profile.Select(p => (p.StationM, Y(p.DesignZ))).ToList();

            dxf.Polyline(groundPts, false, "ЗЕМЛЯ");
            dxf.Polyline(designPts, false, "ПРОЕКТ");

            // Подписи отметок каждые 200 м
            foreach (var p in profile.Where((_, i) => i % 20 == 0))
            {
                dxf.Text(p.StationM + 2, Y(p.GroundZ) + 5, 3, p.GroundZ.ToString("F2", CultureInfo.InvariantCulture), "ОТМЕТКИ");
                dxf.Text(p.StationM + 2, Y(p.DesignZ) - 9, 3, p.DesignZ.ToString("F2", CultureInfo.InvariantCulture), "ОТМЕТКИ");
            }

            dxf.Save(path);
        }

        public static void ExportProfileExcel(string path, IReadOnlyList<ProfilePoint> profile, string objectName)
        {
            using var wb = new XLWorkbook();
            var ws = wb.AddWorksheet("Профиль");
            ws.Cell(1, 1).Value = "Продольный профиль";
            ws.Cell(1, 1).Style.Font.Bold = true;
            ws.Cell(2, 1).Value = objectName;

            string[] headers = { "ПК, м", "Отметка земли, м", "Проектная отметка, м", "Уклон, ‰", "Выемка/насыпь, м" };
            for (int i = 0; i < headers.Length; i++)
            {
                ws.Cell(4, i + 1).Value = headers[i];
                ws.Cell(4, i + 1).Style.Font.Bold = true;
            }

            int row = 4;
            foreach (var p in profile)
            {
                row++;
                ws.Cell(row, 1).Value = p.StationM;
                ws.Cell(row, 2).Value = p.GroundZ;
                ws.Cell(row, 3).Value = p.DesignZ;
                ws.Cell(row, 4).Value = p.GradePermille;
                ws.Cell(row, 5).Value = Math.Round(p.GroundZ - p.DesignZ, 2);
            }
            ws.Columns().AdjustToContents();
            wb.SaveAs(path);
        }

        // ================= СХЕМА МОСТА =================

        public static void ExportBridgeDxf(string path, BridgeScheme scheme, double deckWidthM)
        {
            if (scheme.Piers.Count == 0) return;

            using var dxf = new SimpleDxfWriter("МОСТ");
            double deckZ = scheme.Piers.Max(p => p.GroundZ) + 8.0;

            // Линия пролётного строения
            double x0 = scheme.Piers.First().StationM - 5;
            double x1 = scheme.Piers.Last().StationM + 5;
            dxf.Line(x0, deckZ, x1, deckZ, "ПРОЛЕТНОЕ");
            dxf.Line(x0, deckZ - 1.5, x1, deckZ - 1.5, "ПРОЛЕТНОЕ");

            foreach (var pier in scheme.Piers)
            {
                double half = Math.Max(0.8, deckWidthM * 0.08);
                // Опора: прямоугольник от земли до низа пролётного строения
                dxf.Polyline(new List<(double, double)>
                {
                    (pier.StationM - half, pier.GroundZ),
                    (pier.StationM + half, pier.GroundZ),
                    (pier.StationM + half, deckZ - 1.5),
                    (pier.StationM - half, deckZ - 1.5)
                }, true, "ОПОРЫ");

                dxf.Text(pier.StationM - half, pier.GroundZ - 3, 2.5,
                    $"ОП-{pier.Index} {pier.GroundZ:F1}", "ПОДПИСИ");
            }

            // Подписи пролётов
            for (int i = 1; i < scheme.Piers.Count; i++)
            {
                double mid = (scheme.Piers[i - 1].StationM + scheme.Piers[i].StationM) / 2;
                double span = scheme.Piers[i].StationM - scheme.Piers[i - 1].StationM;
                dxf.Text(mid - 2, deckZ + 1.5, 2.5, $"{span:F0}", "ПРОЛЕТЫ");
            }

            dxf.Text(x0, deckZ + 5, 3, $"Схема моста: {scheme.Title}", "ЗАГОЛОВОК");
            dxf.Save(path);
        }

        // ================= ПЕРЕКЛАДКА СЕТЕЙ =================

        /// <summary>
        /// Обход сети вокруг коридора трассы: точки внутри коридора выносятся в сторону на margin.
        /// Упрощённая схема «выноса»: не трассировка по нормам, а показ объёма работ.
        /// </summary>
        public static List<RelocationItem> BuildRelocations(
            IReadOnlyList<(double E, double N)> corridorCenter,
            double corridorHalfWidthM,
            IEnumerable<(string Name, List<(double E, double N)> Points)> networks)
        {
            var items = new List<RelocationItem>();

            foreach (var net in networks)
            {
                if (net.Points.Count < 2) continue;

                bool hit = net.Points.Any(p => DistanceToPolyline(p, corridorCenter) < corridorHalfWidthM);
                if (!hit) continue;

                var item = new RelocationItem { Network = net.Name };
                double before = 0;
                for (int i = 1; i < net.Points.Count; i++)
                    before += Hypot(net.Points[i].E - net.Points[i - 1].E, net.Points[i].N - net.Points[i - 1].N);
                item.LengthBeforeM = Math.Round(before, 1);

                // Вынос: точки внутри коридора сдвигаем по нормали к оси трассы
                double after = 0;
                (double E, double N)? prev = null;
                foreach (var p in net.Points)
                {
                    var q = p;
                    if (DistanceToPolyline(p, corridorCenter) < corridorHalfWidthM)
                    {
                        var (nx, ny) = NormalAt(p, corridorCenter);
                        double shift = corridorHalfWidthM + 5.0;
                        q = (p.E + nx * shift, p.N + ny * shift);
                    }

                    item.Bypass.Add(q);
                    if (prev != null) after += Hypot(q.E - prev.Value.E, q.N - prev.Value.N);
                    prev = q;
                }
                item.LengthAfterM = Math.Round(after, 1);
                items.Add(item);
            }

            return items;
        }

        public static void ExportRelocationsDxf(string path, IReadOnlyList<(string Name, List<(double E, double N)> Points)> networks,
            IReadOnlyList<RelocationItem> relocations)
        {
            using var dxf = new SimpleDxfWriter("ПЕРЕКЛАДКА");

            foreach (var net in networks)
                if (net.Points.Count >= 2) dxf.Polyline(net.Points, false, "СУЩЕСТВ");

            foreach (var r in relocations)
            {
                if (r.Bypass.Count >= 2) dxf.Polyline(r.Bypass, false, "ПРОЕКТ");
                if (r.Bypass.Count > 0)
                    dxf.Text(r.Bypass[0].E, r.Bypass[0].N + 3, 2.5, $"{r.Network} +{r.LengthAfterM - r.LengthBeforeM:F0} м", "ПОДПИСИ");
            }

            dxf.Save(path);
        }

        public static void ExportRelocationsExcel(string path, IReadOnlyList<RelocationItem> relocations)
        {
            using var wb = new XLWorkbook();
            var ws = wb.AddWorksheet("Перекладка сетей");
            ws.Cell(1, 1).Value = "Ведомость перекладки коммуникаций";
            ws.Cell(1, 1).Style.Font.Bold = true;

            string[] headers = { "Сеть", "Длина до, м", "Длина после, м", "Прирост, м" };
            for (int i = 0; i < headers.Length; i++) { ws.Cell(3, i + 1).Value = headers[i]; ws.Cell(3, i + 1).Style.Font.Bold = true; }

            int row = 3;
            foreach (var r in relocations)
            {
                row++;
                ws.Cell(row, 1).Value = r.Network;
                ws.Cell(row, 2).Value = r.LengthBeforeM;
                ws.Cell(row, 3).Value = r.LengthAfterM;
                ws.Cell(row, 4).Value = Math.Round(r.LengthAfterM - r.LengthBeforeM, 1);
            }
            ws.Columns().AdjustToContents();
            wb.SaveAs(path);
        }

        // ================= СХЕМА ДВИЖЕНИЯ И ФАЗЫ СВЕТОФОРА =================

        /// <summary>Расчёт цикла светофора по методике Вебстера для двух фаз.</summary>
        public sealed class TrafficPhaseResult
        {
            public double CycleSec { get; set; }
            public double LostTimeSec { get; set; }
            public List<(string Phase, double FlowVeh, double GreenSec, double YellowSec)> Phases { get; } = new();
            public string Report { get; set; } = string.Empty;
        }

        public static TrafficPhaseResult CalcTrafficPhases(
            double flowPhase1Veh, double flowPhase2Veh,
            int lanesPhase1 = 2, int lanesPhase2 = 2,
            double saturationPerLane = 1900, double lostPerPhase = 4, double yellowSec = 3)
        {
            var res = new TrafficPhaseResult();
            double y1 = Math.Min(0.95, flowPhase1Veh / Math.Max(1, lanesPhase1 * saturationPerLane));
            double y2 = Math.Min(0.95, flowPhase2Veh / Math.Max(1, lanesPhase2 * saturationPerLane));
            double Y = y1 + y2;
            double L = lostPerPhase * 2;

            double cycle = Y >= 0.95 ? 120 : (1.5 * L + 5) / Math.Max(0.05, 1.0 - Y);
            cycle = Math.Clamp(cycle, 40, 120);
            res.CycleSec = Math.Round(cycle, 0);
            res.LostTimeSec = L;

            double greenTotal = cycle - L - yellowSec * 2;
            double g1 = greenTotal * (y1 / Math.Max(0.01, Y));
            double g2 = greenTotal - g1;

            res.Phases.Add(("Фаза 1 (основное направление)", flowPhase1Veh, Math.Round(g1, 0), yellowSec));
            res.Phases.Add(("Фаза 2 (пересекающее)", flowPhase2Veh, Math.Round(g2, 0), yellowSec));

            res.Report =
                $"РАСЧЁТ РЕЖИМА СВЕТОФОРА (метод Вебстера)\n" +
                $"  Интенсивность: фаза 1 — {flowPhase1Veh:N0} авт/ч ({lanesPhase1} пол.), фаза 2 — {flowPhase2Veh:N0} авт/ч ({lanesPhase2} пол.)\n" +
                $"  Фазовые коэффициенты: y1 = {y1:F2}, y2 = {y2:F2}, сумма Y = {Y:F2}\n" +
                $"  Потери в цикле L = {L:F0} с; цикл C = {res.CycleSec:F0} с\n" +
                $"  Фаза 1: зелёный {res.Phases[0].GreenSec:F0} с, жёлтый {yellowSec:F0} с\n" +
                $"  Фаза 2: зелёный {res.Phases[1].GreenSec:F0} с, жёлтый {yellowSec:F0} с";

            return res;
        }

        public static void ExportTrafficExcel(string path, TrafficPhaseResult result, string objectName)
        {
            using var wb = new XLWorkbook();
            var ws = wb.AddWorksheet("Светофор");
            ws.Cell(1, 1).Value = "Схема организации движения: режим светофора";
            ws.Cell(1, 1).Style.Font.Bold = true;
            ws.Cell(2, 1).Value = objectName;
            ws.Cell(4, 1).Value = "Цикл, с";
            ws.Cell(4, 2).Value = result.CycleSec;
            ws.Cell(5, 1).Value = "Потери, с";
            ws.Cell(5, 2).Value = result.LostTimeSec;

            string[] headers = { "Фаза", "Интенсивность, авт/ч", "Зелёный, с", "Жёлтый, с" };
            for (int i = 0; i < headers.Length; i++) { ws.Cell(7, i + 1).Value = headers[i]; ws.Cell(7, i + 1).Style.Font.Bold = true; }

            int row = 7;
            foreach (var ph in result.Phases)
            {
                row++;
                ws.Cell(row, 1).Value = ph.Phase;
                ws.Cell(row, 2).Value = ph.FlowVeh;
                ws.Cell(row, 3).Value = ph.GreenSec;
                ws.Cell(row, 4).Value = ph.YellowSec;
            }
            ws.Columns().AdjustToContents();
            wb.SaveAs(path);
        }

        // ================= ПЛАН РАБОТ =================

        public static void ExportWorkPlanExcel(string path, IReadOnlyList<TzTaskRow> tasks, DateTime start)
        {
            using var wb = new XLWorkbook();
            var ws = wb.AddWorksheet("План работ");
            ws.Cell(1, 1).Value = "План-график работ по объекту";
            ws.Cell(1, 1).Style.Font.Bold = true;
            ws.Cell(2, 1).Value = $"Начало: {start:dd.MM.yyyy}";

            string[] headers = { "№", "Направление", "Задача", "Организация", "Ответственный", "Дней", "Начало", "Окончание", "Статус" };
            for (int i = 0; i < headers.Length; i++) { ws.Cell(4, i + 1).Value = headers[i]; ws.Cell(4, i + 1).Style.Font.Bold = true; }

            var byDirection = tasks.GroupBy(t => t.Direction).ToList();
            int row = 4, num = 1;

            foreach (var group in byDirection)
            {
                DateTime dirStart = start;
                foreach (var t in group)
                {
                    row++;
                    var end = dirStart.AddDays(Math.Max(1, t.DueDays));
                    ws.Cell(row, 1).Value = num++;
                    ws.Cell(row, 2).Value = t.Direction;
                    ws.Cell(row, 3).Value = t.Task;
                    ws.Cell(row, 4).Value = t.Organization;
                    ws.Cell(row, 5).Value = t.Responsible;
                    ws.Cell(row, 6).Value = t.DueDays;
                    ws.Cell(row, 7).Value = dirStart.ToString("dd.MM.yyyy");
                    ws.Cell(row, 8).Value = end.ToString("dd.MM.yyyy");
                    ws.Cell(row, 9).Value = t.Status;
                    dirStart = end;
                }
                start = dirStart;
            }

            ws.Columns().AdjustToContents();
            wb.SaveAs(path);
        }

        // ================= ГЕОМЕТРИЯ =================

        private static double DistanceToPolyline((double E, double N) p, IReadOnlyList<(double E, double N)> line)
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

        private static (double X, double Y) NormalAt((double E, double N) p, IReadOnlyList<(double E, double N)> line)
        {
            double bestD = double.MaxValue;
            int bestI = 1;
            for (int i = 1; i < line.Count; i++)
            {
                double d = Hypot(line[i].E - p.E, line[i].N - p.N);
                if (d < bestD) { bestD = d; bestI = i; }
            }
            double dx = line[bestI].E - line[bestI - 1].E, dy = line[bestI].N - line[bestI - 1].N;
            double len = Math.Max(1e-6, Math.Sqrt(dx * dx + dy * dy));
            return (-dy / len, dx / len);
        }

        private static double Hypot(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);
    }
}
