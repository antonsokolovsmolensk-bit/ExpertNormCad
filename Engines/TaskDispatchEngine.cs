using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using ExpertNormCAD.Core;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;

namespace ExpertNormCAD.Engines
{
    public static class TaskDispatchEngine
    {
        public static string BuildTaskMessage(UnifiedProjectModel project, ProjectTaskAssignment task)
        {
            string projName = string.IsNullOrWhiteSpace(project.ProjectName) ? "Объект ПИР" : project.ProjectName;
            string missing = string.IsNullOrWhiteSpace(task.MissingDataNote) ? "см. исходные данные в папке проекта" : task.MissingDataNote;

            return $"Добрый день, {task.AssigneeName}!\n" +
                   $"Объект: {projName} ({project.Region})\n" +
                   $"Раздел / направление: {task.SectionCode}\n" +
                   $"Задача: {task.TaskTitle}\n" +
                   $"Статус: {task.Status}\n" +
                   $"Исходные данные / примечание: {missing}\n" +
                   $"—\n" +
                   $"{project.SenderHeader.CompanyName} ({project.SenderHeader.SignerPosition} {project.SenderHeader.SignerFullName})";
        }

        public static void SendViaMax(UnifiedProjectModel project, ProjectTaskAssignment task)
        {
            string msg = BuildTaskMessage(project, task);
            try { Clipboard.SetText(msg); } catch { }
            OpenUrl("https://max.ru");
        }

        public static void SendViaWhatsApp(UnifiedProjectModel project, ProjectTaskAssignment task)
        {
            string msg = BuildTaskMessage(project, task);
            try { Clipboard.SetText(msg); } catch { }

            string digits = Regex.Replace(task.AssigneeEmail ?? string.Empty, @"\D", "");
            if (digits.Length == 11 && digits.StartsWith("8"))
                digits = "7" + digits[1..];
            else if (digits.Length == 10)
                digits = "7" + digits;

            string encoded = Uri.EscapeDataString(msg);
            string url = digits.Length >= 11
                ? $"https://wa.me/{digits}?text={encoded}"
                : $"https://wa.me/?text={encoded}";

            OpenUrl(url);
        }

        public static void SendViaEmail(UnifiedProjectModel project, ProjectTaskAssignment task)
        {
            string msg = BuildTaskMessage(project, task);
            try { Clipboard.SetText(msg); } catch { }

            string email = (task.AssigneeEmail ?? string.Empty).Contains('@') ? task.AssigneeEmail!.Trim() : string.Empty;
            string subject = Uri.EscapeDataString($"[{project.ProjectName}] Задача: {task.SectionCode} — {task.TaskTitle}");
            string body = Uri.EscapeDataString(msg);
            OpenUrl($"mailto:{email}?subject={subject}&body={body}");
        }

        public static string GenerateOfficialTaskDocx(string filePath, UnifiedProjectModel project, ProjectTaskAssignment task)
        {
            using var doc = WordprocessingDocument.Create(filePath, WordprocessingDocumentType.Document);
            var mainPart = doc.AddMainDocumentPart();
            mainPart.Document = new Document();
            var body = mainPart.Document.AppendChild(new Body());

            void AddPara(string text, bool bold = false, JustificationValues? align = null, int fontSizeHalfPt = 24)
            {
                var p = body.AppendChild(new Paragraph());
                if (align.HasValue)
                    p.ParagraphProperties = new ParagraphProperties(new Justification { Val = align.Value });
                var r = p.AppendChild(new Run());
                var rp = new RunProperties(new FontSize { Val = fontSizeHalfPt.ToString() });
                if (bold) rp.Append(new Bold());
                r.RunProperties = rp;
                r.AppendChild(new Text(text) { Space = SpaceProcessingModeValues.Preserve });
            }

            AddPara(project.SenderHeader.CompanyName.ToUpperInvariant(), bold: true, align: JustificationValues.Center, fontSizeHalfPt: 26);
            AddPara(project.SenderHeader.RequisitesLine, align: JustificationValues.Center, fontSizeHalfPt: 18);
            AddPara($"Исх. № _____ от «{DateTime.Now:dd}» {DateTime.Now:MM.yyyy} г.", fontSizeHalfPt: 22);
            AddPara($"Кому: {task.AssigneeName} ({task.AssigneeEmail})", bold: true, align: JustificationValues.Right, fontSizeHalfPt: 22);
            AddPara("ЗАДАНИЕ НА ВЫПОЛНЕНИЕ РАБОТ / ПЕРЕДАЧА ИСХОДНЫХ ДАННЫХ", bold: true, align: JustificationValues.Center, fontSizeHalfPt: 26);

            AddPara($"Объект: {project.ProjectName}");
            AddPara($"Район выполнения работ: {project.Region}");
            AddPara($"Раздел / направление: {task.SectionCode}", bold: true);
            AddPara($"Содержание задачи: {task.TaskTitle}");
            AddPara($"Исходные данные и требования: {(string.IsNullOrWhiteSpace(task.MissingDataNote) ? "В соответствии с ТЗ и приложенными материалами." : task.MissingDataNote)}");
            AddPara($"Текущий статус: {task.Status}");
            AddPara("");
            AddPara($"{project.SenderHeader.SignerPosition} ____________________ / {project.SenderHeader.SignerFullName} /", bold: true);

            mainPart.Document.Save();
            return filePath;
        }

        private static void OpenUrl(string url)
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch { }
        }
    }
}
