using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Каркас тома проектной документации по ПП РФ № 87: титул, содержание и разделы
    /// с пояснениями, что именно требуется заполнить. Готовит структуру под экспертизу.
    /// </summary>
    public static class ProjectDossierEngine
    {
        private sealed class Section
        {
            public string Number = string.Empty;
            public string Title = string.Empty;
            public string Norm = string.Empty;
            public string[] Contents = Array.Empty<string>();
        }

        private static readonly Section[] Sections =
        {
            new() { Number = "Раздел 1", Title = "Пояснительная записка", Norm = "ПП РФ № 87, п.10",
                Contents = new[] { "Основание для проектирования (ТЗ, распоряжение)", "Исходные данные и условия",
                    "Сведения о функциональном назначении объекта", "Технико-экономические показатели" } },
            new() { Number = "Раздел 2", Title = "Схема планировочной организации земельного участка", Norm = "ПП РФ № 87, п.11",
                Contents = new[] { "Границы полосы отвода", "Планировочные отметки", "Ведомость объёмов земляных работ" } },
            new() { Number = "Раздел 3", Title = "Архитектурные решения", Norm = "ПП РФ № 87, п.12",
                Contents = new[] { "Архитектурные решения сооружений", "Ведомость отделки" } },
            new() { Number = "Раздел 4", Title = "Конструктивные и объёмно-планировочные решения", Norm = "ПП РФ № 87, п.13",
                Contents = new[] { "Пролётные строения: схема, материалы, расчёт", "Опоры и фундаменты: расчёт",
                    "Деформационные швы, опорные части", "Гидроизоляция и водоотвод", "Армирование, узлы" } },
            new() { Number = "Раздел 5", Title = "Сведения об инженерном оборудовании и сетях", Norm = "ПП РФ № 87, п.14",
                Contents = new[] { "Переустройство (вынос) существующих сетей", "Водоотвод, ливневая канализация",
                    "Наружное освещение, связь" } },
            new() { Number = "Раздел 6", Title = "Проект организации строительства (ПОС)", Norm = "ПП РФ № 87, п.15",
                Contents = new[] { "Календарный план строительства", "Строительный генеральный план",
                    "Потребность в машинах, материалах, рабочих", "Мероприятия по охране труда" } },
            new() { Number = "Раздел 7", Title = "Проект организации работ по сносу или демонтажу", Norm = "ПП РФ № 87, п.16",
                Contents = new[] { "Перечень сносимых объектов", "Мероприятия по демонтажу" } },
            new() { Number = "Раздел 8", Title = "Мероприятия по охране окружающей среды", Norm = "ПП РФ № 87, п.17",
                Contents = new[] { "Охрана водных объектов", "Охрана атмосферного воздуха", "Охрана почв и растительности",
                    "Обращение с отходами" } },
            new() { Number = "Раздел 9", Title = "Мероприятия по обеспечению пожарной безопасности", Norm = "ПП РФ № 87, п.18",
                Contents = new[] { "Проезды и подъезды", "Наружное противопожарное водоснабжение" } },
            new() { Number = "Раздел 10", Title = "Мероприятия по обеспечению доступа инвалидов", Norm = "ПП РФ № 87, п.19",
                Contents = new[] { "Требования доступности" } },
            new() { Number = "Раздел 11", Title = "Смета на строительство", Norm = "ПП РФ № 87, п.21",
                Contents = new[] { "Сводный сметный расчёт стоимости", "Объектные и локальные сметы", "Ведомость объёмов работ" } },
            new() { Number = "Раздел 12", Title = "Мероприятия ГО и предупреждение ЧС", Norm = "ПП РФ № 87, п.22",
                Contents = new[] { "Мероприятия по гражданской обороне", "Предупреждение чрезвычайных ситуаций" } }
        };

        public static (bool Ok, string Message, int Sections) Build(string path, string objectName, string customer,
            string designer, string reportData)
        {
            try
            {
                using var doc = WordprocessingDocument.Create(path, WordprocessingDocumentType.Document);
                var main = doc.AddMainDocumentPart();
                main.Document = new Document();
                var body = main.Document.AppendChild(new Body());

                // Титульный лист
                body.AppendChild(Paragraph("ПРОЕКТНАЯ ДОКУМЕНТАЦИЯ", 32, true, JustificationValues.Center, 240));
                body.AppendChild(Paragraph(objectName, 22, true, JustificationValues.Center, 240));
                body.AppendChild(Paragraph("", 12, false, JustificationValues.Center, 240));
                body.AppendChild(Paragraph($"Заказчик: {customer}", 12, false, JustificationValues.Center, 120));
                body.AppendChild(Paragraph($"Проектировщик: {designer}", 12, false, JustificationValues.Center, 120));
                body.AppendChild(Paragraph($"Дата: {DateTime.Now:dd.MM.yyyy}", 12, false, JustificationValues.Center, 480));
                body.AppendChild(Paragraph("Составлен по ПП РФ № 87 «О составе разделов проектной документации»",
                    10, false, JustificationValues.Center, 120));
                body.AppendChild(PageBreak());

                // Содержание
                body.AppendChild(Paragraph("СОДЕРЖАНИЕ", 18, true, JustificationValues.Left, 240));
                foreach (var s in Sections)
                    body.AppendChild(Paragraph($"{s.Number}. {s.Title} ................................ {s.Norm}",
                        11, false, JustificationValues.Left, 60));
                body.AppendChild(PageBreak());

                // Разделы
                foreach (var s in Sections)
                {
                    body.AppendChild(Paragraph($"{s.Number}. {s.Title}", 16, true, JustificationValues.Left, 200));
                    body.AppendChild(Paragraph($"Требование: {s.Norm}", 10, false, JustificationValues.Left, 120));
                    foreach (var c in s.Contents)
                        body.AppendChild(Paragraph("• " + c, 11, false, JustificationValues.Left, 60));
                    body.AppendChild(Paragraph("", 10, false, JustificationValues.Left, 60));
                    body.AppendChild(Paragraph("[ТРЕБУЕТСЯ ЗАПОЛНЕНИЕ: текстовые и графические материалы раздела]",
                        11, true, JustificationValues.Left, 200));
                    body.AppendChild(PageBreak());
                }

                // Приложение с расчётными данными программы
                body.AppendChild(Paragraph("ПРИЛОЖЕНИЕ А. Расчётные материалы программы", 16, true, JustificationValues.Left, 200));
                foreach (var line in (reportData ?? string.Empty).Split('\n').Take(200))
                    body.AppendChild(Paragraph(line.TrimEnd(), 9, false, JustificationValues.Left, 20));

                main.Document.Save();
                return (true, $"Каркас тома ПД сохранён: {path}", Sections.Length);
            }
            catch (Exception ex)
            {
                return (false, "Ошибка формирования тома ПД: " + ex.Message, 0);
            }
        }

        private static Paragraph Paragraph(string text, int sizeHalfPoints, bool bold, JustificationValues align, int spacingAfter)
        {
            var props = new ParagraphProperties(
                new Justification { Val = align },
                new SpacingBetweenLines { After = spacingAfter.ToString() });

            var run = new Run(new RunProperties(
                new Bold { Val = bold },
                new FontSize { Val = sizeHalfPoints.ToString() },
                new RunFonts { Ascii = "Times New Roman", HighAnsi = "Times New Roman" }),
                new Text(text ?? string.Empty) { Space = SpaceProcessingModeValues.Preserve });

            return new Paragraph(props, run);
        }

        private static Paragraph PageBreak()
        {
            return new Paragraph(new Run(new Break { Type = BreakValues.Page }));
        }
    }
}
