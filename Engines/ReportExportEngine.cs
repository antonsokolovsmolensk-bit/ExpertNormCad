using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using ExpertNormCAD.Core;
using System;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    public static class ReportExportEngine
    {
        public static void ExportUnifiedAuditReportToDocx(string outputPath, UnifiedProjectModel project)
        {
            using var wordDoc = WordprocessingDocument.Create(outputPath, WordprocessingDocumentType.Document);
            var mainPart = wordDoc.AddMainDocumentPart();
            mainPart.Document = new Document();
            var body = mainPart.Document.AppendChild(new Body());

            if (!LicenseManager.IsActivated)
            {
                AddParagraph(body, "ДЕМО-ВЕРСИЯ EXPERTNORMCAD — ОЗНАКОМИТЕЛЬНЫЙ ОТЧЁТ (ДЛЯ СНЯТИЯ ОТМЕТКИ АКТИВИРУЙТЕ ЛИЦЕНЗИЮ)", true, "D32F2F", "20");
            }

            AddParagraph(body, $"СВОДНЫЙ ПРОТОКОЛ ИНЖЕНЕРНОГО АУДИТА И ОПТИМИЗАЦИИ: {project.ProjectName.ToUpperInvariant()}", true, "1E3A8A", "28");
            AddParagraph(body, $"Регион проектирования: {project.Region} | Расчётная глубина промерзания: {project.FrostDepthMeters:F2} м | Интенсивность дождя q20: {project.RainIntensityQ20:F1} л/(с·га)", false, "374151", "20");
            AddParagraph(body, $"Дата формирования: {DateTime.Now:dd.MM.yyyy HH:mm}", false, "6B7280", "18");

            AddParagraph(body, "1. Сводка загруженных исходных данных (Единый знаменатель)", true, "111827", "24");
            if (project.SourceFiles.Count == 0)
            {
                AddParagraph(body, "Исходные файлы не загружены.", false, "4B5563", "20");
            }
            else
            {
                foreach (var src in project.SourceFiles)
                {
                    AddParagraph(body, $"• [{src.FormatType}] {src.FileName} — {src.DetectedDiscipline} ({src.Summary})", false, "1F2937", "20");
                }
            }

            AddParagraph(body, "2. Единая сводка геологии (ИГЭ) и расчётных нагрузок", true, "111827", "24");
            AddParagraph(body, $"Загружено слоёв ИГЭ: {project.SoilLayers.Count} | Расчётных нагрузок (ЛИРА/SCAD/Дороги): {project.StructuralLoads.Count} | Позиций смет: {project.EstimateItems.Count}", false, "1F2937", "20");

            AddParagraph(body, "3. Выявленные несоответствия и рекомендуемые улучшения (Было -> Стало)", true, "111827", "24");

            var table = new Table();
            var tblProps = new TableProperties(
                new TableBorders(
                    new TopBorder { Val = new EnumValue<BorderValues>(BorderValues.Single), Size = 6, Color = "9CA3AF" },
                    new BottomBorder { Val = new EnumValue<BorderValues>(BorderValues.Single), Size = 6, Color = "9CA3AF" },
                    new LeftBorder { Val = new EnumValue<BorderValues>(BorderValues.Single), Size = 6, Color = "9CA3AF" },
                    new RightBorder { Val = new EnumValue<BorderValues>(BorderValues.Single), Size = 6, Color = "9CA3AF" },
                    new InsideHorizontalBorder { Val = new EnumValue<BorderValues>(BorderValues.Single), Size = 4, Color = "D1D5DB" },
                    new InsideVerticalBorder { Val = new EnumValue<BorderValues>(BorderValues.Single), Size = 4, Color = "D1D5DB" }
                )
            );
            table.AppendChild(tblProps);

            var headerRow = new TableRow();
            headerRow.Append(
                CreateCell("№", true),
                CreateCell("Участок / Документ", true),
                CreateCell("Норматив (СП / ГОСТ)", true),
                CreateCell("Выявленная проблема (Было)", true),
                CreateCell("Рекомендуемое улучшение (Стало)", true)
            );
            table.Append(headerRow);

            var itemsToExport = LicenseManager.IsActivated
                ? project.AuditResults
                : project.AuditResults.Take(5).ToList();

            int idx = 1;
            foreach (var issue in itemsToExport)
            {
                var row = new TableRow();
                row.Append(
                    CreateCell(idx.ToString(), false),
                    CreateCell(issue.Location, false),
                    CreateCell(issue.NormativeReference, false),
                    CreateCell($"{issue.ProblemDescription} [{issue.WasValue}]", false),
                    CreateCell(issue.ProposedImprovement, false)
                );
                table.Append(row);
                idx++;
            }

            body.Append(table);

            if (!LicenseManager.IsActivated && project.AuditResults.Count > 5)
            {
                AddParagraph(body, $"... В демо-режиме выведены первые 5 из {project.AuditResults.Count} рекомендаций. Для полной выгрузки введите лицензионный ключ.", true, "B91C1C", "20");
            }

            mainPart.Document.Save();
        }

        private static void AddParagraph(Body body, string text, bool bold, string hexColor, string fontSizeHalfPts)
        {
            var p = body.AppendChild(new Paragraph());
            var r = p.AppendChild(new Run());
            var rp = r.AppendChild(new RunProperties());
            if (bold) rp.AppendChild(new Bold());
            rp.AppendChild(new Color { Val = hexColor });
            rp.AppendChild(new FontSize { Val = fontSizeHalfPts });
            r.AppendChild(new Text(text) { Space = SpaceProcessingModeValues.Preserve });
        }

        private static TableCell CreateCell(string text, bool isHeader)
        {
            var tc = new TableCell();
            var p = new Paragraph();
            var r = new Run();
            var rp = new RunProperties();
            if (isHeader) rp.AppendChild(new Bold());
            rp.AppendChild(new FontSize { Val = "18" });
            r.AppendChild(rp);
            r.AppendChild(new Text(text) { Space = SpaceProcessingModeValues.Preserve });
            p.AppendChild(r);
            tc.AppendChild(p);
            return tc;
        }
    }
}
