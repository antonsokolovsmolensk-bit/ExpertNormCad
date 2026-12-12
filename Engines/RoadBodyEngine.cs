using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Дорожное полотно по оси: кромки проезжей части, обочины, бровки, полоса отвода.
    /// Все элементы строятся смещением оси (offset) на заданные расстояния.
    /// </summary>
    public static class RoadBodyEngine
    {
        /// <summary>Элемент полотна: имя слоя и геометрия.</summary>
        public sealed class BodyElement
        {
            public string Name { get; set; } = string.Empty;
            public string Layer { get; set; } = string.Empty;
            public bool Closed { get; set; }
            public List<(double E, double N)> Points { get; } = new();
        }

        /// <summary>
        /// Построить полотно: ось, кромки, обочины, бровки, полосы отвода.
        /// Ширины берутся из норматива по категории, обочина и полоса отвода — по СП 34.13330.
        /// </summary>
        public static List<BodyElement> Build(
            IReadOnlyList<(double E, double N)> axis,
            double roadwayWidthM,
            double shoulderWidthM = 2.0,
            double rightOfWayExtraM = 3.0)
        {
            var result = new List<BodyElement>();
            if (axis.Count < 2) return result;

            double halfRoad = roadwayWidthM / 2.0;
            double halfShoulder = halfRoad + shoulderWidthM;
            double halfRow = halfShoulder + rightOfWayExtraM;

            void Add(string name, string layer, double offset, bool closed = false)
            {
                var pts = Offset(axis, offset);
                if (pts.Count < 2) return;
                var el = new BodyElement { Name = name, Layer = layer, Closed = closed };
                el.Points.AddRange(pts);
                result.Add(el);
            }

            // Ось трассы
            var center = new BodyElement { Name = "Ось трассы", Layer = "ПР_Ось" };
            center.Points.AddRange(axis);
            result.Add(center);

            // Проезжая часть
            Add("Кромка левая", "ПР_Кромка", halfRoad);
            Add("Кромка правая", "ПР_Кромка", -halfRoad);

            // Обочины
            Add("Бровка левая", "ПР_Обочина", halfShoulder);
            Add("Бровка правая", "ПР_Обочина", -halfShoulder);

            // Границы полосы отвода
            Add("Полоса отвода левая", "ПР_ПолосаОтвода", halfRow);
            Add("Полоса отвода правая", "ПР_ПолосаОтвода", -halfRow);

            // Замкнутая полоса отвода (полигон)
            var rowLeft = Offset(axis, halfRow);
            var rowRight = Offset(axis, -halfRow);
            if (rowLeft.Count > 1 && rowRight.Count > 1)
            {
                var poly = new BodyElement { Name = "Полоса отвода (граница)", Layer = "ПР_ПолосаОтвода", Closed = true };
                poly.Points.AddRange(rowLeft);
                poly.Points.AddRange(Enumerable.Reverse(rowRight));
                result.Add(poly);
            }

            return result;
        }

        /// <summary>
        /// Смещение полилинии по нормали: положительное — влево, отрицательное — вправо.
        /// На поворотах — биссектриса с коэффициентом 1/cos(α/2) и miter-limit,
        /// иначе при разной длине сегментов кромка уходит внутрь/наружу коридора.
        /// </summary>
        public static List<(double E, double N)> Offset(IReadOnlyList<(double E, double N)> line, double distance)
        {
            var result = new List<(double E, double N)>();
            if (line.Count < 2) return result;
            if (Math.Abs(distance) < 1e-9)
            {
                result.AddRange(line);
                return result;
            }

            var segN = new (double X, double Y)[line.Count - 1];
            for (int i = 0; i < line.Count - 1; i++)
            {
                double dx = line[i + 1].E - line[i].E;
                double dy = line[i + 1].N - line[i].N;
                double len = Math.Sqrt(dx * dx + dy * dy);
                segN[i] = len < 1e-9 ? (0, 0) : (-dy / len, dx / len);
            }

            for (int i = 0; i < line.Count; i++)
            {
                var n1 = i > 0 ? segN[i - 1] : (0.0, 0.0);
                var n2 = i < line.Count - 1 ? segN[i] : (0.0, 0.0);

                double nx, ny, scale = 1.0;
                if (i == 0) { nx = n2.Item1; ny = n2.Item2; }
                else if (i == line.Count - 1) { nx = n1.Item1; ny = n1.Item2; }
                else
                {
                    double sx = n1.Item1 + n2.Item1;
                    double sy = n1.Item2 + n2.Item2;
                    double slen = Math.Sqrt(sx * sx + sy * sy);
                    double dot = n1.Item1 * n2.Item1 + n1.Item2 * n2.Item2;

                    if (slen < 1e-6 || dot < -0.7)
                    {
                        nx = n1.Item1; ny = n1.Item2;
                    }
                    else
                    {
                        nx = sx / slen; ny = sy / slen;
                        double cosHalf = nx * n1.Item1 + ny * n1.Item2;
                        scale = Math.Min(2.5, 1.0 / Math.Max(0.4, cosHalf));
                    }
                }

                if (Math.Abs(nx) < 1e-12 && Math.Abs(ny) < 1e-12)
                {
                    result.Add(line[i]);
                    continue;
                }
                result.Add((line[i].E + nx * distance * scale,
                            line[i].N + ny * distance * scale));
            }

            return result;
        }

        /// <summary>Мостовое полотно: прямоугольник по створу с габаритом проезжей части.</summary>
        public static BodyElement BuildBridgeDeck(
            (double E, double N) start, (double E, double N) finish, double deckWidthM)
        {
            var deck = new BodyElement { Name = "Мостовое полотно", Layer = "ПР_Мост", Closed = true };

            double dx = finish.E - start.E, dy = finish.N - start.N;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-6) return deck;

            double nx = -dy / len, ny = dx / len, half = deckWidthM / 2.0;

            deck.Points.Add((start.E + nx * half, start.N + ny * half));
            deck.Points.Add((finish.E + nx * half, finish.N + ny * half));
            deck.Points.Add((finish.E - nx * half, finish.N - ny * half));
            deck.Points.Add((start.E - nx * half, start.N - ny * half));

            return deck;
        }

        /// <summary>Опоры как прямоугольники в плане (по створу и поперёк).</summary>
        public static List<BodyElement> BuildPierFootprints(
            IReadOnlyList<BridgePier> piers, double pierWidthM = 3.0, double pierLengthM = 8.0)
        {
            var list = new List<BodyElement>();
            foreach (var p in piers)
            {
                var el = new BodyElement
                {
                    Name = $"Опора {p.Index}",
                    Layer = "ПР_Опоры_моста",
                    Closed = true
                };
                el.Points.Add((p.E - pierWidthM / 2, p.N - pierLengthM / 2));
                el.Points.Add((p.E + pierWidthM / 2, p.N - pierLengthM / 2));
                el.Points.Add((p.E + pierWidthM / 2, p.N + pierLengthM / 2));
                el.Points.Add((p.E - pierWidthM / 2, p.N + pierLengthM / 2));
                list.Add(el);
            }
            return list;
        }

        /// <summary>Суммарные площади и объёмы по полотну — для ведомости.</summary>
        public static string BuildReport(IReadOnlyList<BodyElement> body, double roadwayWidthM,
            double shoulderWidthM, double lengthM, double thicknessM = 0.6)
        {
            double roadArea = lengthM * roadwayWidthM;
            double shoulderArea = lengthM * shoulderWidthM * 2;
            double rowArea = lengthM * (roadwayWidthM + shoulderWidthM * 2 + 6.0);

            return
                $"ДОРОЖНОЕ ПОЛОТНО\n" +
                $"  Длина трассы: {lengthM:N0} м\n" +
                $"  Проезжая часть: {roadwayWidthM:F1} м → {roadArea:N0} м²\n" +
                $"  Обочины: {shoulderWidthM:F1} м × 2 → {shoulderArea:N0} м²\n" +
                $"  Полоса отвода: {rowArea:N0} м² ({rowArea / 10000.0:F2} га)\n" +
                $"  Объём дорожной одежды: {roadArea * thicknessM:N0} м³\n" +
                $"  Элементов геометрии построено: {body.Count}";
        }
    }
}
