using System;
using System.Collections.Generic;
using System.Linq;
using ClosedXML.Excel;

namespace ExpertNormCAD.Engines
{
    /// <summary>Позиция сметы строительно-монтажных работ.</summary>
    public sealed class SmrItem
    {
        public string Group { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Unit { get; set; } = string.Empty;
        public double Quantity { get; set; }
        public double Rate { get; set; }
        public double Amount => Math.Round(Quantity * Rate, 0);
        public string Norm { get; set; } = string.Empty;
        public string Note { get; set; } = string.Empty;
    }

    /// <summary>
    /// Смета СМР по объекту «мост с подходами»: подготовка, земляное полотно, дорожная одежда,
    /// водоотвод, мостовое сооружение, перекладка сетей, временные сооружения и рекультивация.
    /// Расценки — укрупнённые, для предварительной оценки стоимости строительства.
    /// </summary>
    public static class ConstructionEstimateEngine
    {
        public static List<SmrItem> Build(
            double roadLengthM, double roadWidthM, double shoulderWidthM,
            double cutM3, double fillM3,
            bool hasBridge, double bridgeLengthM, double deckWidthM, int piers, double pileLengthTotalM,
            double relocationCost)
        {
            var items = new List<SmrItem>();

            double rowArea = roadLengthM * (roadWidthM + shoulderWidthM * 2 + 6.0);

            items.Add(new SmrItem { Group = "Подготовка", Name = "Расчистка полосы отвода и снятие растительного слоя", Unit = "м²", Quantity = rowArea, Rate = 180, Norm = "ГЭСН 01-01", Note = "толщина снятия 0,3 м" });
            items.Add(new SmrItem { Group = "Подготовка", Name = "Восстановление геодезической разбивочной основы", Unit = "км", Quantity = roadLengthM / 1000.0, Rate = 165000, Norm = "ГЭСН 01-02" });

            items.Add(new SmrItem { Group = "Земляное полотно", Name = "Разработка выемки с перемещением грунта", Unit = "м³", Quantity = cutM3, Rate = 320, Norm = "ГЭСН 01-01", Note = "с учётом уплотнения" });
            items.Add(new SmrItem { Group = "Земляное полотно", Name = "Отсыпка насыпи из привозного грунта", Unit = "м³", Quantity = fillM3, Rate = 780, Norm = "ГЭСН 01-02" });

            double pavementArea = roadLengthM * roadWidthM;
            items.Add(new SmrItem { Group = "Дорожная одежда", Name = "Основание из щебня (0,25 м)", Unit = "м²", Quantity = pavementArea, Rate = 950, Norm = "ГЭСН 27-04" });
            items.Add(new SmrItem { Group = "Дорожная одежда", Name = "Нижний слой асфальтобетона (0,08 м)", Unit = "м²", Quantity = pavementArea, Rate = 1150, Norm = "ГЭСН 27-06" });
            items.Add(new SmrItem { Group = "Дорожная одежда", Name = "Верхний слой асфальтобетона (0,06 м)", Unit = "м²", Quantity = pavementArea, Rate = 980, Norm = "ГЭСН 27-06" });
            items.Add(new SmrItem { Group = "Дорожная одежда", Name = "Обочины и укрепление кромки", Unit = "м²", Quantity = roadLengthM * shoulderWidthM * 2, Rate = 420, Norm = "ГЭСН 27-08" });

            items.Add(new SmrItem { Group = "Водоотвод", Name = "Водоотводные лотки и быстротоки", Unit = "м", Quantity = roadLengthM * 0.35, Rate = 3400, Norm = "ГЭСН 30-01" });

            if (hasBridge)
            {
                items.Add(new SmrItem { Group = "Мост", Name = "Пролётное строение (сборное/монолитное)", Unit = "м²", Quantity = bridgeLengthM * deckWidthM, Rate = 85000, Norm = "ГЭСН 30-05" });
                items.Add(new SmrItem { Group = "Мост", Name = "Опоры моста (стойки, ригели)", Unit = "шт", Quantity = piers, Rate = 1200000, Norm = "ГЭСН 30-04", Note = "без свай" });
                items.Add(new SmrItem { Group = "Мост", Name = "Свайные фундаменты опор", Unit = "м", Quantity = pileLengthTotalM, Rate = 12500, Norm = "ГЭСН 05-01" });
                items.Add(new SmrItem { Group = "Мост", Name = "Сопряжение моста с насыпью (лежни, переходные плиты)", Unit = "шт", Quantity = 2, Rate = 1850000, Norm = "ГЭСН 30-07" });
                items.Add(new SmrItem { Group = "Мост", Name = "Деформационные швы и опорные части", Unit = "м", Quantity = deckWidthM * Math.Max(2, piers - 1), Rate = 46000, Norm = "ГЭСН 30-06" });
                items.Add(new SmrItem { Group = "Мост", Name = "Гидроизоляция и водоотвод с проезжей части", Unit = "м²", Quantity = bridgeLengthM * deckWidthM, Rate = 2100, Norm = "ГЭСН 30-08" });
                items.Add(new SmrItem { Group = "Мост", Name = "Ограждения, барьеры, перила", Unit = "м", Quantity = bridgeLengthM * 2, Rate = 9500, Norm = "ГЭСН 30-09" });
            }

            if (relocationCost > 0)
                items.Add(new SmrItem { Group = "Сети", Name = "Вынос (перекладка) существующих коммуникаций", Unit = "₽", Quantity = 1, Rate = relocationCost, Norm = "по проекту", Note = "оценка по типам сетей" });

            items.Add(new SmrItem { Group = "Прочие", Name = "Временные здания и сооружения", Unit = "%", Quantity = 1, Rate = 0, Norm = "ГСН 81-05-01", Note = "1,8 % от СМР" });
            items.Add(new SmrItem { Group = "Прочие", Name = "Рекультивация и благоустройство", Unit = "м²", Quantity = rowArea * 0.25, Rate = 260, Norm = "ГЭСН 47-01" });

            // Временные сооружения — 1,8% от суммы прочих
            double baseSum = items.Where(i => i.Group != "Прочие").Sum(i => i.Amount);
            var temp = items.First(i => i.Name.StartsWith("Временные"));
            temp.Rate = Math.Round(baseSum * 0.018, 0);

            return items;
        }

        public static double Total(IReadOnlyList<SmrItem> items) => items.Sum(i => i.Amount);

        public static string BuildReport(IReadOnlyList<SmrItem> items, string objectName)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"СМЕТА СМР (УКРУПНЁННАЯ): {objectName}");
            sb.AppendLine("  Группа           | Работа                                        | Ед.  | Кол-во     | Стоимость, ₽");
            sb.AppendLine("  -----------------+-----------------------------------------------+------+------------+-------------");

            foreach (var i in items)
            {
                sb.AppendLine($"  {Trim(i.Group, 16),-16} | {Trim(i.Name, 45),-45} | {i.Unit,-4} | {i.Quantity,10:N1} | {i.Amount,12:N0}");
            }

            double total = Total(items);
            sb.AppendLine();
            sb.AppendLine($"  ИТОГО СМР: {total:N0} ₽");
            sb.AppendLine($"  В том числе НДС 20%: {total * 0.2:N0} ₽; с НДС: {total * 1.2:N0} ₽");
            sb.AppendLine("  ПРИМЕЧАНИЕ: расценки укрупнённые; для экспертизы требуется смета по ФЕР/ТЕР с ведомостями объёмов.");
            return sb.ToString();
        }

        public static void ExportExcel(string path, IReadOnlyList<SmrItem> items, string objectName)
        {
            using var wb = new XLWorkbook();
            var ws = wb.AddWorksheet("Смета СМР");

            ws.Cell(1, 1).Value = "Смета строительно-монтажных работ (укрупнённая)";
            ws.Cell(1, 1).Style.Font.Bold = true;
            ws.Cell(2, 1).Value = objectName;

            string[] headers = { "№", "Группа", "Наименование работ", "Ед.", "Кол-во", "Расценка, ₽", "Стоимость, ₽", "Обоснование", "Примечание" };
            for (int i = 0; i < headers.Length; i++)
            {
                ws.Cell(4, i + 1).Value = headers[i];
                ws.Cell(4, i + 1).Style.Font.Bold = true;
                ws.Cell(4, i + 1).Style.Fill.BackgroundColor = XLColor.FromHtml("#DDE7F5");
            }

            int row = 4, n = 1;
            foreach (var i in items)
            {
                row++;
                ws.Cell(row, 1).Value = n++;
                ws.Cell(row, 2).Value = i.Group;
                ws.Cell(row, 3).Value = i.Name;
                ws.Cell(row, 4).Value = i.Unit;
                ws.Cell(row, 5).Value = i.Quantity;
                ws.Cell(row, 6).Value = i.Rate;
                ws.Cell(row, 7).Value = i.Amount;
                ws.Cell(row, 8).Value = i.Norm;
                ws.Cell(row, 9).Value = i.Note;
            }

            row += 2;
            double total = Total(items);
            ws.Cell(row, 6).Value = "ИТОГО:";
            ws.Cell(row, 6).Style.Font.Bold = true;
            ws.Cell(row, 7).Value = total;
            ws.Cell(row + 1, 6).Value = "НДС 20%:";
            ws.Cell(row + 1, 7).Value = Math.Round(total * 0.2, 0);
            ws.Cell(row + 2, 6).Value = "Всего с НДС:";
            ws.Cell(row + 2, 7).Value = Math.Round(total * 1.2, 0);

            ws.Columns().AdjustToContents();
            wb.SaveAs(path);
        }

        private static string Trim(string s, int len)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.Length <= len ? s : s.Substring(0, Math.Max(0, len - 1)) + "…";
        }
    }
}
