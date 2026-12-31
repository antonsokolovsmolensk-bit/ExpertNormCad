using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ExpertNormCAD.Engines
{
    public static class PosOddDwgDeepAuditExtension
    {
        private static bool IsPosOrOddName(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            string low = text.ToLowerInvariant();
            return Regex.IsMatch(low, @"(?<![а-яa-z])(?:пос\d*|одд\d*)(?![а-яa-z])") ||
                   low.Contains("городок") || low.Contains("демонт") || low.Contains("снос") ||
                   low.Contains("защит") || low.Contains("отвод") || low.Contains("цодд") ||
                   low.Contains("гибдд") || Regex.IsMatch(low, @"(?<![а-яa-z])гаи(?![а-яa-z])") ||
                   low.Contains("продолжительн") || low.Contains("отход") || low.Contains("древесин");
        }

        public static void RunDeepPosOddAudit(UnifiedProjectModel project)
        {
            var posFiles = project.SourceFiles
                .Where(f =>
                {
                    string parentFolder = Path.GetFileName(Path.GetDirectoryName(f.FilePath) ?? string.Empty);
                    return IsPosOrOddName(f.FileName + " " + f.DetectedDiscipline + " " + parentFolder);
                })
                .ToList();

            var posFileSet = new HashSet<string>(posFiles.Select(f => f.FileName), StringComparer.OrdinalIgnoreCase);

            var posDwgTexts = project.TextLabels
                .Where(t => posFileSet.Contains(t.SourceFile ?? string.Empty) || IsPosOrOddName(t.LayerName ?? string.Empty))
                .Select(t => t.Text)
                .ToList();

            var sb = new StringBuilder();
            foreach (var f in posFiles) sb.AppendLine(f.FileName);
            foreach (var sec in project.ReportSections.Where(s => posFileSet.Contains(s.SourceFile)))
                sb.AppendLine(sec.RawText);
            foreach (var txt in posDwgTexts) sb.AppendLine(txt);

            string corpus = sb.ToString().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(corpus)) return;

            void AddCheck(bool ok, string sev, string category, string norm, string desc, string fix, string fileRef = "Раздел ПОС / ОДД (DWG + ПД)")
            {
                if (ok) return;
                if (project.AuditResults.Any(a => a.ProblemDescription.Equals(desc, StringComparison.OrdinalIgnoreCase))) return;
                var severity = sev.StartsWith("🔴") ? IssueSeverity.Critical
                             : sev.StartsWith("🟠") ? IssueSeverity.Warning
                             : IssueSeverity.Info;
                var cat = category.Contains("ОДД") || category.Contains("ГАИ")
                    ? IssueCategory.NetworkRoutingAndGost
                    : IssueCategory.NormativesAndText;
                project.AuditResults.Add(new AuditIssueAndImprovement
                {
                    Severity = severity,
                    Category = cat,
                    NormativeReference = norm,
                    ProblemDescription = desc,
                    ProposedImprovement = fix,
                    Location = fileRef,
                    BalanceHolderTag = "Нормативы",
                    ActionButtonTitle = "Внести в журнал правок",
                    ActionCode = "ACCEPT_TEXT"
                });
            }

            bool hasCampPlan = posFiles.Any(f => f.FileName.Contains("городок", StringComparison.OrdinalIgnoreCase)) || corpus.Contains("строительного городка");
            AddCheck(hasCampPlan, "🔴 Критично", "ПОС / Стройгородок", "СП 48.13330.2019 п. 6.2",
                "В комплекте ПОС не выявлен чертёж/схема организации строительного городка.",
                "Приложить схему стройгородка с экспликацией временных зданий, ограждением, въездами и инженерным обеспечением.");

            bool hasWheelWash = corpus.Contains("мойк") && (corpus.Contains("колес") || corpus.Contains("колёс") || corpus.Contains("автотранспорт"));
            AddCheck(hasWheelWash, "🔴 Критично", "ПОС / Стройгородок", "СП 48.13330.2019 п. 6.2.8",
                "На схеме стройгородка и в ПЗ ПОС не подтверждено наличие пункта мойки колёс автотранспорта на выезде со стройплощадки.",
                "Предусмотреть на выезде со стройплощадки пункт мойки колёс с оборотным водоснабжением и отразить его в экспликации стройгородка.");

            bool hasFireSafety = corpus.Contains("пожарн") && (corpus.Contains("щит") || corpus.Contains("гидрант") || corpus.Contains("резервуар") || corpus.Contains("разрыв"));
            AddCheck(hasFireSafety, "🟠 На грани", "ПОС / Пожарная безопасность", "СП 48.13330.2019, ППР РФ №1479",
                "В материалах стройгородка (DWG/ПЗ) не найдены отметки о пожарных щитах, первичных средствах пожаротушения и противопожарных разрывах.",
                "Добавить на чертёж стройгородка условные обозначения пожарных щитов, ящиков с песком и указать противопожарные разрывы между бытовками.");

            bool hasSanitary = corpus.Contains("биотуалет") || corpus.Contains("санузел") || corpus.Contains("уборн") || corpus.Contains("бытов");
            AddCheck(hasSanitary, "🟡 Оформление", "ПОС / Бытовые условия", "СП 48.13330.2019 п. 6.2",
                "В экспликации стройгородка не детализированы санитарно-бытовые помещения (бытовки, биотуалеты, места сбора ТКО).",
                "Указать в экспликации стройгородка бытовые вагончики, биотуалеты и площадку контейнеров ТКО.");

            bool hasOddPlan = posFiles.Any(f => Regex.IsMatch(f.FileName, @"(?<![а-яa-zA-Z])одд(?![а-яa-zA-Z])", RegexOptions.IgnoreCase)) ||
                              corpus.Contains("организации дорожного движения");
            AddCheck(hasOddPlan, "🔴 Критично", "ПОС / Временная ОДД", "ОДМ 218.6.019-2016, ГОСТ Р 52289",
                "Отсутствует временная схема организации дорожного движения (ОДД) на период производства строительно-монтажных работ.",
                "Разработать схему ОДД на период строительства с расстановкой временных дорожных знаков и ограждающих блоков.");

            bool hasTempSigns = corpus.Contains("1.25") || corpus.Contains("дорожные работы") ||
                                (corpus.Contains("временн") && corpus.Contains("знак")) ||
                                corpus.Contains("водоналивн") || corpus.Contains("ограждающ");
            AddCheck(hasTempSigns, "🟠 На грани", "ПОС / Временная ОДД", "ГОСТ Р 52289-2019, ОДМ 218.6.019-2016",
                "На чертеже временной ОДД (DWG) не обнаружены спецификация временных знаков (1.25 «Дорожные работы», ограничение скорости) и тип ограждающих блоков.",
                "Добавить в схему ОДД ведомость временных дорожных знаков по ГОСТ Р 52289 и схему ограждения зоны работ.");

            bool hasGaiOrCodd = Regex.IsMatch(corpus, @"(?<![а-яa-z])(?:гаи|гибдд|угибдд|цодд)(?![а-яa-z])");
            AddCheck(hasGaiOrCodd, "🔴 Критично", "ПОС / Согласование ГАИ и ЦОДД", "ФЗ №196-ФЗ, ОДМ 218.6.019-2016",
                "В составе документации не найдено согласование (или переписка по согласованию) временной схемы ОДД с органами ГАИ (ГИБДД) и МКУ «ЦОДД».",
                "Приложить согласование временной схемы ОДД с УГИБДД и МКУ «ЦОДД» администрации города.");

            foreach (var sec in project.ReportSections)
            {
                foreach (Match mOrg in Regex.Matches(sec.RawText, @"(?<![а-яa-z])(?:цодд|гибдд|угибдд|гаи)(?![а-яa-z])", RegexOptions.IgnoreCase))
                {
                    int start = Math.Max(0, mOrg.Index - 120);
                    int len = Math.Min(sec.RawText.Length - start, 380);
                    string window = sec.RawText.Substring(start, len).ToLowerInvariant();
                    if (Regex.IsMatch(window, @"(?:отказ\w*\s+в\s+согласовании|не\s+согласован\w*|отклонен\w*)"))
                    {
                        AddCheck(false, "🔴 Критично", "ПОС / Согласование ГАИ и ЦОДД", "ОДМ 218.6.019-2016",
                            $"В документе «{sec.SourceFile}» (стр. {sec.PageOrSectionNumber}) зафиксирован отказ в согласовании со стороны МКУ «ЦОДД» / ГИБДД.",
                            "Отработать замечания МКУ «ЦОДД» / ГИБДД, скорректировать схему ОДД и приложить повторное согласование.",
                            sec.SourceFile);
                        break;
                    }
                }
            }

            bool hasDemoPlan = posFiles.Any(f => f.FileName.Contains("демонт", StringComparison.OrdinalIgnoreCase)) || corpus.Contains("план демонтажа");
            AddCheck(hasDemoPlan, "🔴 Критично", "ПОС / Демонтаж", "СП 48.13330.2019 п. 6.1",
                "Не найден план демонтажа и технологические схемы разборки существующих конструкций.",
                "Включить в состав ПОС план демонтажа и типовые схемы безопасной разборки конструкций.");

            bool hasWasteDisposal = corpus.Contains("полигон") || corpus.Contains("утилизац") ||
                                    (corpus.Contains("мест") && corpus.Contains("отход")) || corpus.Contains("свалк");
            AddCheck(hasWasteDisposal, "🟠 На грани", "ПОС / Вывоз отходов и грунта", "ФЗ №89-ФЗ, СП 48.13330.2019",
                "В документах ПОС/демонтажа не указано согласованное место размещения (полигон) строительных отходов, грунта и порубочных остатков.",
                "Указать в ПЗ ПОС наименование полигона, расстояние возки и приложить справку/согласование места размещения отходов.");

            bool hasNetProtection = posFiles.Any(f => f.FileName.Contains("защит", StringComparison.OrdinalIgnoreCase)) || corpus.Contains("защиты инженерных сетей");
            AddCheck(hasNetProtection, "🟠 На грани", "ПОС / Защита сетей", "СП 48.13330.2019 п. 6.2.4",
                "Не выявлены схемы защиты действующих подземных и надземных инженерных сетей в зоне производства работ.",
                "Приложить схемы защиты инженерных коммуникаций (короба, футляры, шурфование) и условия производства работ в охранных зонах.");

            bool hasDurationCalc = posFiles.Any(f => f.FileName.Contains("продолжительн", StringComparison.OrdinalIgnoreCase) ||
                                                     f.FileName.Contains("график", StringComparison.OrdinalIgnoreCase)) ||
                                   corpus.Contains("продолжительности строительства");
            AddCheck(hasDurationCalc, "🟡 Оформление", "ПОС / Календарный график", "МДС 12-43.2008, СП 48.13330.2019",
                "Не найден расчёт продолжительности строительства и календарный график производства работ.",
                "Приложить расчёт нормативной продолжительности строительства и календарный план в составе ПОС.");
        }
    }
}
