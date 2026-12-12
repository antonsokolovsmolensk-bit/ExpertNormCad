using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    public sealed class ProjectRevisionEntry
    {
        public int RevisionNumber { get; set; }
        public DateTime Timestamp { get; set; } = DateTime.Now;
        public string SectionOrNode { get; set; } = string.Empty;
        public string BeforeValue { get; set; } = string.Empty;
        public string AfterValue { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public string Status { get; set; } = "🟢 Устранено";
    }

    public static class ProjectRevisionLogEngine
    {
        public static string ExportRevisionSheetDocx(
            string filePath,
            string projectName,
            IReadOnlyList<ProjectRevisionEntry> entries)
        {
            using var doc = WordprocessingDocument.Create(filePath, WordprocessingDocumentType.Document);
            var mainPart = doc.AddMainDocumentPart();
            mainPart.Document = new Document();
            var body = mainPart.Document.AppendChild(new Body());

            void AddTitle(string text, bool bold = true, int halfPt = 24)
            {
                var p = body.AppendChild(new Paragraph());
                var r = p.AppendChild(new Run());
                var rp = new RunProperties(new FontSize { Val = halfPt.ToString() });
                if (bold) rp.Append(new Bold());
                r.RunProperties = rp;
                r.AppendChild(new Text(text) { Space = SpaceProcessingModeValues.Preserve });
            }

            AddTitle("ВЕДОМОСТЬ ВНЕСЁННЫХ ИЗМЕНЕНИЙ И ЖУРНАЛ ПРАВОК ПРОЕКТА (ГОСТ Р 21.101)", true, 26);
            AddTitle($"Объект: {projectName} | Дата выгрузки: {DateTime.Now:dd.MM.yyyy HH:mm} | Записей: {entries.Count}", false, 20);

            var table = new Table();
            table.AppendChild(new TableProperties(
                new TableBorders(
                    new TopBorder { Val = BorderValues.Single, Size = 6, Color = "334155" },
                    new BottomBorder { Val = BorderValues.Single, Size = 6, Color = "334155" },
                    new LeftBorder { Val = BorderValues.Single, Size = 6, Color = "334155" },
                    new RightBorder { Val = BorderValues.Single, Size = 6, Color = "334155" },
                    new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4, Color = "64748B" },
                    new InsideVerticalBorder { Val = BorderValues.Single, Size = 4, Color = "64748B" }),
                new TableWidth { Width = "5000", Type = TableWidthUnitValues.Pct }));

            TableCell Cell(string txt, bool bold = false, string? fill = null)
            {
                var tc = new TableCell();
                if (!string.IsNullOrEmpty(fill))
                    tc.AppendChild(new TableCellProperties(new Shading { Val = ShadingPatternValues.Clear, Fill = fill }));
                foreach (var line in (txt ?? string.Empty).Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
                {
                    var p = tc.AppendChild(new Paragraph());
                    var r = p.AppendChild(new Run());
                    var rp = new RunProperties(new FontSize { Val = "19" });
                    if (bold) rp.Append(new Bold());
                    r.RunProperties = rp;
                    r.AppendChild(new Text(line) { Space = SpaceProcessingModeValues.Preserve });
                }
                return tc;
            }

            var hdr = new TableRow();
            hdr.Append(
                Cell("Изм.", true, "E2E8F0"),
                Cell("Дата", true, "E2E8F0"),
                Cell("Том / Узел", true, "E2E8F0"),
                Cell("Было (исходное)", true, "E2E8F0"),
                Cell("Стало (исправлено)", true, "E2E8F0"),
                Cell("Основание правки", true, "E2E8F0"),
                Cell("Статус", true, "E2E8F0"));
            table.AppendChild(hdr);

            foreach (var e in entries.OrderBy(x => x.RevisionNumber))
            {
                var tr = new TableRow();
                tr.Append(
                    Cell(e.RevisionNumber.ToString(), true),
                    Cell(e.Timestamp.ToString("dd.MM.yyyy")),
                    Cell(e.SectionOrNode),
                    Cell(e.BeforeValue),
                    Cell(e.AfterValue),
                    Cell(e.Reason),
                    Cell(e.Status, true));
                table.AppendChild(tr);
            }

            body.AppendChild(table);
            mainPart.Document.Save();
            return filePath;
        }
    }
}
