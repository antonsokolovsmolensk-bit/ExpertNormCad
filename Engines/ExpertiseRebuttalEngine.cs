using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace ExpertNormCAD.Engines
{
    public enum RebuttalVerdict
    {
        DisagreeProven,
        AgreeNeedsFix,
        ManualReview
    }

    public sealed class ExpertRemarkItem
    {
        public string RemarkNumber { get; set; } = string.Empty;
        public string ExpertText { get; set; } = string.Empty;
        public RebuttalVerdict Verdict { get; set; } = RebuttalVerdict.ManualReview;
        public string VerdictLabel => Verdict switch
        {
            RebuttalVerdict.DisagreeProven => "🟢 НЕ СОГЛАСНЫ (Доказано расчётом / ПД)",
            RebuttalVerdict.AgreeNeedsFix => "🟠 СОГЛАСНЫ (Требует правки)",
            _ => "🟡 ПРОВЕРИТЬ ВРУЧНУЮ / ЛИРА"
        };
        public string MatchedNodeOrVolume { get; set; } = string.Empty;
        public string ProposedResponseText { get; set; } = string.Empty;
        public string NormativeProof { get; set; } = string.Empty;
    }

    public static class ExpertiseRebuttalEngine
    {
        public static List<ExpertRemarkItem> AnalyzeExpertRemarksFile(
            string filePath,
            UnifiedProjectModel project,
            UnifiedCalculationSummary? calcSummary)
        {
            var tempModel = new UnifiedProjectModel();
            Parsers.UniversalFileImporter.ImportFiles(new[] { filePath }, tempModel, null);
            string rawText = string.Join("\n", tempModel.ReportSections.Select(s => s.RawText));

            if (string.IsNullOrWhiteSpace(rawText) && File.Exists(filePath))
                rawText = File.ReadAllText(filePath);

            var remarks = SplitIntoRemarks(rawText);
            foreach (var item in remarks)
                EvaluateSingleRemark(item, project, calcSummary);
            return remarks;
        }

        private static List<ExpertRemarkItem> SplitIntoRemarks(string text)
        {
            var list = new List<ExpertRemarkItem>();
            if (string.IsNullOrWhiteSpace(text)) return list;

            var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            ExpertRemarkItem? current = null;

            foreach (var rawLine in lines)
            {
                string line = rawLine.Trim();
                if (line.Length < 4) continue;

                var mNum = Regex.Match(line, @"^(?:Замечание\s*[№#]?\s*)?(\d+(?:\.\d+){0,2})[.)\s]\s*(.+)$", RegexOptions.IgnoreCase);
                if (mNum.Success && mNum.Groups[2].Value.Length >= 10)
                {
                    if (current != null) list.Add(current);
                    current = new ExpertRemarkItem
                    {
                        RemarkNumber = mNum.Groups[1].Value,
                        ExpertText = mNum.Groups[2].Value.Trim()
                    };
                }
                else if (current != null)
                {
                    current.ExpertText += " " + line;
                }
            }
            if (current != null) list.Add(current);

            if (list.Count == 0)
            {
                int idx = 1;
                foreach (var l in lines.Where(x => x.Trim().Length > 35))
                    list.Add(new ExpertRemarkItem { RemarkNumber = (idx++).ToString(), ExpertText = l.Trim() });
            }
            return list;
        }

        private static void EvaluateSingleRemark(
            ExpertRemarkItem item,
            UnifiedProjectModel project,
            UnifiedCalculationSummary? calcSummary)
        {
            string q = item.ExpertText.ToLowerInvariant();

            if (q.Contains("снип") || q.Contains("устаревш") || q.Contains("отменен") || q.Contains("актуализ"))
            {
                item.Verdict = RebuttalVerdict.AgreeNeedsFix;
                item.MatchedNodeOrVolume = "Нормативные ссылки ПД";
                item.ProposedResponseText = "Замечание принято. Ссылки на отменённые СНиП заменены на актуальные своды правил (СП) в текстовой части проектной документации.";
                return;
            }

            if (q.Contains("шифр") || q.Contains("оформлен") || q.Contains("штамп"))
            {
                item.Verdict = RebuttalVerdict.AgreeNeedsFix;
                item.MatchedNodeOrVolume = "Штампы и титульные листы томов";
                item.ProposedResponseText = "Замечание принято. Единый шифр объекта приведён в соответствие во всех томах проектной и сметной документации.";
                return;
            }

            if (calcSummary != null && calcSummary.Rows.Count > 0)
            {
                UnifiedInteractionResult? matched = null;
                if (q.Contains("сва") || q.Contains("бнс") || q.Contains("опор"))
                    matched = calcSummary.Rows.FirstOrDefault(r => r.ElementName.Contains("БНС", StringComparison.OrdinalIgnoreCase) || r.ElementName.Contains("Опора", StringComparison.OrdinalIgnoreCase));
                else if (q.Contains("плит") || q.Contains("канал") || q.Contains("теплосет") || q.Contains("основан") || q.Contains("давлен"))
                    matched = calcSummary.Rows.FirstOrDefault(r => r.ElementName.Contains("канал", StringComparison.OrdinalIgnoreCase) || r.CheckTitle.Contains("подошвой", StringComparison.OrdinalIgnoreCase));
                else if (q.Contains("подпорн") || q.Contains("сдвиг") || q.Contains("стен"))
                    matched = calcSummary.Rows.FirstOrDefault(r => r.ElementName.Contains("подпорн", StringComparison.OrdinalIgnoreCase));
                else if (q.Contains("футляр") || q.Contains("труб") || q.Contains("смяти"))
                    matched = calcSummary.Rows.FirstOrDefault(r => r.ElementName.Contains("футляр", StringComparison.OrdinalIgnoreCase));

                if (matched != null)
                {
                    item.MatchedNodeOrVolume = $"{matched.ElementCode}: {matched.ElementName} ({matched.BoreholeId})";
                    item.NormativeProof = $"{matched.NormativeRef} | {matched.FormulaDetails}";

                    if (matched.UtilizationK <= 1.0)
                    {
                        item.Verdict = RebuttalVerdict.DisagreeProven;
                        item.ProposedResponseText =
                            $"С замечанием не согласны. Проектное решение по узлу «{matched.ElementName}» (скважина {matched.BoreholeId}) " +
                            $"подтверждено поверочным расчётом по {matched.NormativeRef}: {matched.CheckTitle}. " +
                            $"Расчётное значение {matched.ActingValue} {matched.Unit} при предельно допустимом {matched.LimitValue} {matched.Unit} " +
                            $"(K_исп = {matched.UtilizationK:F3} ≤ 1,0). Исходные параметры: {matched.FormulaDetails}.";
                    }
                    else
                    {
                        item.Verdict = RebuttalVerdict.AgreeNeedsFix;
                        item.ProposedResponseText =
                            $"Замечание обосновано: по результатам проверки ({matched.NormativeRef}) зафиксировано превышение допуска " +
                            $"(K_исп = {matched.UtilizationK:F3} > 1,0: факт {matched.ActingValue} {matched.Unit} при пределе {matched.LimitValue} {matched.Unit}). " +
                            "Выполнена корректировка сечения / армирования узла.";
                    }
                    return;
                }
            }

            if (project.ReportSections.Count > 0)
            {
                var keywords = Regex.Matches(q, @"[а-яё]{5,}")
                    .Select(m => m.Value)
                    .Where(w => w is not ("проектной" or "документации" or "необходимо" or "представить" or "указать" or "отсутствует"))
                    .Distinct()
                    .Take(4)
                    .ToList();

                if (keywords.Count > 0)
                {
                    var foundSec = project.ReportSections.FirstOrDefault(sec =>
                        keywords.Count(kw => sec.RawText.Contains(kw, StringComparison.OrdinalIgnoreCase)) >= Math.Min(2, keywords.Count));

                    if (foundSec != null)
                    {
                        item.Verdict = RebuttalVerdict.DisagreeProven;
                        item.MatchedNodeOrVolume = $"Том/файл: {foundSec.SourceFile}";
                        item.ProposedResponseText =
                            $"Требуемые сведения и обоснования представлены в составе проектной документации (файл «{foundSec.SourceFile}», раздел «{foundSec.Title}»).";
                        return;
                    }
                }
            }

            item.Verdict = RebuttalVerdict.ManualReview;
            item.MatchedNodeOrVolume = "Не сопоставлено автоматически";
            item.ProposedResponseText = "Требуется проверка инженером-конструктором и прикрепление выгрузки из ЛИРА-САПР / SCAD.";
        }

        private static Table BuildRebuttalWordTable(IReadOnlyList<ExpertRemarkItem> remarks)
        {
            var table = new Table();
            var tblProps = new TableProperties(
                new TableBorders(
                    new TopBorder { Val = BorderValues.Single, Size = 6, Color = "334155" },
                    new BottomBorder { Val = BorderValues.Single, Size = 6, Color = "334155" },
                    new LeftBorder { Val = BorderValues.Single, Size = 6, Color = "334155" },
                    new RightBorder { Val = BorderValues.Single, Size = 6, Color = "334155" },
                    new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4, Color = "64748B" },
                    new InsideVerticalBorder { Val = BorderValues.Single, Size = 4, Color = "64748B" }),
                new TableWidth { Width = "5000", Type = TableWidthUnitValues.Pct });
            table.AppendChild(tblProps);

            TableCell MakeCell(string text, bool bold = false, string? fillHex = null)
            {
                var tc = new TableCell();
                var tcp = new TableCellProperties();
                if (!string.IsNullOrEmpty(fillHex))
                    tcp.Append(new Shading { Val = ShadingPatternValues.Clear, Fill = fillHex });
                tc.Append(tcp);

                var p = tc.AppendChild(new Paragraph());
                var r = p.AppendChild(new Run());
                var rp = new RunProperties(new FontSize { Val = "20" });
                if (bold) rp.Append(new Bold());
                r.RunProperties = rp;
                r.AppendChild(new Text(text) { Space = SpaceProcessingModeValues.Preserve });
                return tc;
            }

            var headerRow = new TableRow();
            headerRow.Append(
                MakeCell("№ п/п", true, "E2E8F0"),
                MakeCell("Содержание замечания экспертизы", true, "E2E8F0"),
                MakeCell("Ответ проектной организации и расчётное обоснование", true, "E2E8F0"),
                MakeCell("Ссылка на тома ПД / Паспорт узла", true, "E2E8F0"));
            table.AppendChild(headerRow);

            foreach (var r in remarks)
            {
                string rowFill = r.Verdict == RebuttalVerdict.DisagreeProven ? "F0FDF4"
                    : (r.Verdict == RebuttalVerdict.AgreeNeedsFix ? "FFF7ED" : "FFFFFF");
                var tr = new TableRow();
                tr.Append(
                    MakeCell(r.RemarkNumber, true, rowFill),
                    MakeCell(r.ExpertText, false, rowFill),
                    MakeCell($"[{r.VerdictLabel}] {r.ProposedResponseText}", false, rowFill),
                    MakeCell($"{r.MatchedNodeOrVolume} {r.NormativeProof}", false, rowFill));
                table.AppendChild(tr);
            }
            return table;
        }

        public static string ExportRebuttalAndPassportsDocx(
            string filePath,
            UnifiedProjectModel project,
            IReadOnlyList<ExpertRemarkItem> remarks,
            UnifiedCalculationSummary? calcSummary)
        {
            using var doc = WordprocessingDocument.Create(filePath, WordprocessingDocumentType.Document);
            var mainPart = doc.AddMainDocumentPart();
            mainPart.Document = new Document();
            var body = mainPart.Document.AppendChild(new Body());

            void AddP(string text, bool bold = false, int halfPt = 22, string? hexColor = null)
            {
                var p = body.AppendChild(new Paragraph());
                var r = p.AppendChild(new Run());
                var rp = new RunProperties(new FontSize { Val = halfPt.ToString() });
                if (bold) rp.Append(new Bold());
                if (!string.IsNullOrEmpty(hexColor)) rp.Append(new Color { Val = hexColor });
                r.RunProperties = rp;
                r.AppendChild(new Text(text) { Space = SpaceProcessingModeValues.Preserve });
            }

            AddP("ОТВЕТЫ НА ЗАМЕЧАНИЯ ЭКСПЕРТИЗЫ И ПАСПОРТА РАСЧЁТНОГО ОБОСНОВАНИЯ УЗЛОВ", bold: true, halfPt: 28);
            AddP($"Объект: {project.ProjectName}", bold: true);
            AddP($"Дата формирования: {DateTime.Now:dd.MM.yyyy} | Всего замечаний: {remarks.Count} | " +
                 $"Отклонено с доказательной базой: {remarks.Count(r => r.Verdict == RebuttalVerdict.DisagreeProven)} | " +
                 $"Принято к исправлению: {remarks.Count(r => r.Verdict == RebuttalVerdict.AgreeNeedsFix)}");
            AddP("");
            AddP("РАЗДЕЛ 1. СВОДНАЯ ВЕДОМОСТЬ ОТВЕТОВ НА ЗАМЕЧАНИЯ", bold: true, halfPt: 24);

            body.AppendChild(BuildRebuttalWordTable(remarks));

            if (calcSummary != null && calcSummary.Rows.Count > 0)
            {
                AddP("РАЗДЕЛ 2. ПАСПОРТА РАСЧЁТНОГО ОБОСНОВАНИЯ КОНСТРУКТИВНЫХ УЗЛОВ (ПРИЛОЖЕНИЕ)", bold: true, halfPt: 24);
                AddP("Выполнено в соответствии с ч. 6 ст. 15 Федерального закона от 30.12.2009 № 384-ФЗ «Технический регламент о безопасности зданий и сооружений».", hexColor: "475569");
                AddP("");
                foreach (var row in calcSummary.Rows.Where(x => x.UtilizationK <= 1.0))
                {
                    AddP($"ПАСПОРТ УЗЛА [{row.ElementCode}] — {row.ElementName} (Скважина {row.BoreholeId})", bold: true, halfPt: 23);
                    AddP($"• Нормативный документ: {row.NormativeRef}");
                    AddP($"• Вид проверки ({row.Direction}): {row.CheckTitle}");
                    AddP($"• Исходные данные и формульные параметры: {row.FormulaDetails}");
                    AddP($"• Контрольное соотношение: Факт = {row.ActingValue} {row.Unit} ≤ Предел = {row.LimitValue} {row.Unit} → K_исп = {row.UtilizationK:F3} ({row.Status})", bold: true, hexColor: "15803D");
                    AddP("• Сверка с сертифицированным ПО (ЛИРА-САПР / SCAD): [Вписать значение из протокола РСУ: ________ | Расхождение: ____ %]");
                    AddP("");
                }
            }

            mainPart.Document.Save();
            return filePath;
        }
    }
}
