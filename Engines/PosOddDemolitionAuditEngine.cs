using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ExpertNormCAD.Engines
{
    public static class PosOddDemolitionAuditEngine
    {
        public static List<NetworkAuditCheckRow> RunAudit(UnifiedProjectModel project)
        {
            var results = new List<NetworkAuditCheckRow>();
            if (project.ReportSections.Count == 0) return results;

            string fullText = string.Join("\n", project.ReportSections.Select(s => s.RawText));

            bool hasPos = project.ReportSections.Any(s =>
                s.SourceFile.Contains("ПОС", StringComparison.OrdinalIgnoreCase) ||
                fullText.Contains("строительный городок", StringComparison.OrdinalIgnoreCase) ||
                fullText.Contains("стройгенплан", StringComparison.OrdinalIgnoreCase));

            if (hasPos)
            {
                bool hasWheelWash = Regex.IsMatch(fullText, @"мойк[аиу]\s+кол[её]с|пункт\s+очистки\s+кол[её]с", RegexOptions.IgnoreCase);
                bool hasFence = Regex.IsMatch(fullText, @"ограждени[ея]\s+(?:строительной\s+)?площадки|временн[оа]е\s+ограждени", RegexOptions.IgnoreCase);
                bool hasCampCalc = Regex.IsMatch(fullText, @"бытов[ых]+\s+помещени|численност[ьи]\s+работающих|гардеробн", RegexOptions.IgnoreCase);

                var missingPos = new List<string>();
                if (!hasCampCalc) missingPos.Add("расчёт бытовых помещений стройгородка");
                if (!hasFence) missingPos.Add("ограждение стройплощадки (≥ 2,0 м в городской черте)");
                if (!hasWheelWash) missingPos.Add("пункт мойки колёс на выезде");

                results.Add(new NetworkAuditCheckRow
                {
                    SectionCode = "ПОС",
                    CheckTitle = "Обустройство стройплощадки и стройгородка",
                    NormativeRef = "СП 48.13330.2019 п. 6.2 / Приказ Минтруда № 883н",
                    Details = missingPos.Count == 0
                        ? "В разделе ПОС подтверждены бытовой городок, ограждение стройплощадки и пункт мойки колёс."
                        : $"В тексте ПОС не найдено упоминание: {string.Join("; ", missingPos)}.",
                    Status = missingPos.Count == 0 ? "🟢 СООТВЕТСТВУЕТ" : "🟠 ДОПОЛНИТЬ ПОС"
                });
            }

            bool hasOdd = project.ReportSections.Any(s =>
                s.SourceFile.Contains("ОДД", StringComparison.OrdinalIgnoreCase) ||
                fullText.Contains("организация дорожного движения", StringComparison.OrdinalIgnoreCase));

            if (hasOdd)
            {
                bool hasStages = Regex.IsMatch(fullText, @"этап[аы]?\s+(?:производства|строительства|перекрытия)|очередност[ьи]\s+движения", RegexOptions.IgnoreCase);
                bool hasTempSigns = Regex.IsMatch(fullText, @"временн[ых]+\s+дорожн[ых]+\s+знак|1\.25|3\.24|водоналивн", RegexOptions.IgnoreCase);
                bool hasPedestrian = Regex.IsMatch(fullText, @"пешеходн[ых]+\s+(?:проход|переход|настил|галере)", RegexOptions.IgnoreCase);

                var missingOdd = new List<string>();
                if (!hasStages) missingOdd.Add("поэтапная схема движения/перекрытия");
                if (!hasTempSigns) missingOdd.Add("временные знаки и ограждающие блоки");
                if (!hasPedestrian) missingOdd.Add("безопасные пешеходные проходы");

                results.Add(new NetworkAuditCheckRow
                {
                    SectionCode = "ТКР.ОДД / ПОС",
                    CheckTitle = "Схема организации движения на период строительства",
                    NormativeRef = "ОДМ 218.6.019-2016 / ГОСТ Р 52289-2019",
                    Details = missingOdd.Count == 0
                        ? "Предусмотрены этапы движения, временные знаки, ограждения и пешеходные проходы."
                        : $"Проверить наличие в ОДД: {string.Join("; ", missingOdd)}.",
                    Status = missingOdd.Count == 0 ? "🟢 СООТВЕТСТВУЕТ" : "🟠 ПРОВЕРИТЬ СХЕМУ ОДД"
                });
            }

            bool hasDemo = Regex.IsMatch(fullText, @"демонтаж|разборк[аиу]\s+(?:покрыт|асфальт|труб|бортов|опор)", RegexOptions.IgnoreCase);
            if (hasDemo)
            {
                bool hasDisconnectionAct = Regex.IsMatch(fullText, @"отключени[еяю]\s+(?:действующих\s+)?сетей|вывод\s+из\s+эксплуатации|акт\s+отключения", RegexOptions.IgnoreCase);
                bool hasEstimateDemo = project.EstimateItems.Any(e =>
                    e.Name.Contains("разборк", StringComparison.OrdinalIgnoreCase) ||
                    e.Name.Contains("демонтаж", StringComparison.OrdinalIgnoreCase));
                bool hasWasteDisposal = project.EstimateItems.Any(e =>
                    e.Name.Contains("мусор", StringComparison.OrdinalIgnoreCase) ||
                    e.Name.Contains("полигон", StringComparison.OrdinalIgnoreCase) ||
                    e.Name.Contains("утилизац", StringComparison.OrdinalIgnoreCase));

                var demoNotes = new List<string>();
                if (!hasDisconnectionAct) demoNotes.Add("не найдено требование об отключении действующих сетей до начала демонтажа");
                if (project.EstimateItems.Count > 0 && !hasEstimateDemo) demoNotes.Add("в загруженных сметах не найдены позиции разборки/демонтажа");
                if (project.EstimateItems.Count > 0 && !hasWasteDisposal) demoNotes.Add("в сметах не найдены затраты на вывоз и утилизацию строительного мусора");

                results.Add(new NetworkAuditCheckRow
                {
                    SectionCode = "ПОД / СМ",
                    CheckTitle = "Демонтажные работы, отключение сетей и утилизация отходов",
                    NormativeRef = "Постановление РФ № 87 п. 23(1) / СП 325.1325800.2017",
                    Details = demoNotes.Count == 0
                        ? "Демонтажные работы увязаны с отключением сетей, позициями разборки в сметах и вывозом мусора."
                        : string.Join("; ", demoNotes) + ".",
                    Status = demoNotes.Count == 0 ? "🟢 СООТВЕТСТВУЕТ" : "🟠 ЗАМЕЧАНИЕ ПО ДЕМОНТАЖУ"
                });
            }

            // 7. Производство дорожных работ: этапность, технология, нормативы (СП 78.13330, СП 48, ОДМ 218.6.019)
            string estimateText = string.Join("\n", project.EstimateItems.Select(e => e.Name))
                + "\n" + string.Join("\n", project.ReportSections
                    .Where(s => s.SourceFile.Contains("СМ", StringComparison.OrdinalIgnoreCase) ||
                                s.SourceFile.Contains("ВОР", StringComparison.OrdinalIgnoreCase) ||
                                s.SourceFile.Contains("смет", StringComparison.OrdinalIgnoreCase))
                    .Select(s => s.RawText));

            var roadProductionIssues = new List<RemediationItem>();
            RunRoadConstructionProductionChecks(fullText, estimateText, roadProductionIssues);

            foreach (var issue in roadProductionIssues)
            {
                results.Add(new NetworkAuditCheckRow
                {
                    SectionCode = "ПОС / ОДД / ТКР.АД",
                    CheckTitle = issue.Category,
                    NormativeRef = issue.HowItShouldBe.Length > 180 ? issue.HowItShouldBe[..180] : issue.HowItShouldBe,
                    Details = $"{issue.Location}: {issue.FoundIssue}",
                    Status = issue.Risk switch
                    {
                        ExpertiseRiskLevel.CriticalRefusal => "🔴 КРИТИЧНО",
                        ExpertiseRiskLevel.BorderlineMargin => "🟠 НА ГРАНИ",
                        _ => "🟡 ОФОРМЛЕНИЕ"
                    }
                });
            }

            return results;
        }

        public static void RunRoadConstructionProductionChecks(
            string combinedPosOddText,
            string combinedEstimateAndVorText,
            List<RemediationItem> targetIssues)
        {
            string posLow = (combinedPosOddText ?? string.Empty).ToLowerInvariant();
            string estLow = (combinedEstimateAndVorText ?? string.Empty).ToLowerInvariant();

            if (string.IsNullOrWhiteSpace(posLow))
            {
                targetIssues.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.CriticalRefusal,
                    Category = "Раздел 6 (ПОС) — Производство дорожных работ",
                    Location = "Том ПОС / ОДД",
                    FoundIssue = "В комплекте отсутствует текстовая часть раздела ПОС (организация дорожных работ).",
                    HowItShouldBe = "Раздел 6 «Проект организации строительства» должен содержать технологию и последовательность дорожных работ по ПП РФ № 87 и СП 48.13330.2019.",
                    ActionToFix = "Включить том ПОС с описанием захваток, схемой ОДД и ведомостью объёмов работ."
                });
                return;
            }

            // 1. Ширина полос и захватки при работах без закрытия движения (ОДМ 218.6.019-2016)
            bool hasStage = Regex.IsMatch(posLow, @"(захватк|этап\s*\d|очередност|по\s*полос|без\s*закрыт|реверсивн)");
            bool hasLaneWidth = Regex.IsMatch(posLow, @"(ширин\w*\s*(?:полос|проезд|проезжей)\w*\s*(?:не\s*менее\s*)?[3-6][.,]\d|3[.,]0\s*м|3[.,]5\s*м)");
            if (!hasStage || !hasLaneWidth)
            {
                targetIssues.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.CriticalRefusal,
                    Category = "ПОС / ОДД — Стеснённые условия (ОДМ 218.6.019-2016)",
                    Location = "Раздел ПОС / Схема ОДД",
                    FoundIssue = "Не обоснована этапность (захватки) производства дорожных работ и минимальная ширина полосы пропуска транспорта (не менее 3,0–3,5 м при однополосном реверсивном движении).",
                    HowItShouldBe = "Согласно ОДМ 218.6.019-2016 и СП 78.13330.2012 указываются длина захватки, ширина полосы движения (≥ 3,5 м) и схема реверсивного регулирования.",
                    ActionToFix = "Добавить в ПОС и на схему ОДД размеры полосы проезда, длину захватки и расстановку знаков по ГОСТ Р 52289-2019."
                });
            }

            // 2. Последовательность: переустройство сетей и уплотнение траншей до дорожной одежды (СП 78.13330.2012)
            bool hasUtilityFirst = Regex.IsMatch(posLow, @"(до\s*устройства\s*дорожн|переустройств\w*\s*сетей\s*выполн|уплотнен\w*\s*транше|коэффициент\w*\s*уплотнен\w*\s*0[.,]9[89]|1[.,]0)");
            if (!hasUtilityFirst)
            {
                targetIssues.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.BorderlineMargin,
                    Category = "Технология дорожных работ (СП 78.13330.2012, п. 5–7)",
                    Location = "Том ПОС — Технологическая последовательность",
                    FoundIssue = "Не зафиксировано требование о завершении переустройства подземных сетей и послойном уплотнении траншей (K_упл ≥ 0,98) до начала устройства слоёв дорожной одежды.",
                    HowItShouldBe = "Устройство земляного полотна и дорожной одежды выполняется строго после выноса коммуникаций, устройства футляров и контроля уплотнения грунта засыпки.",
                    ActionToFix = "Внести в календарный план и описание работ ПОС приоритет перекладки сетей и послойный контроль уплотнения траншей."
                });
            }

            // 3. Временный водоотвод и температурный режим асфальтобетона (СП 78.13330.2012, п. 7.3, 12.16)
            bool hasTempDrain = Regex.IsMatch(posLow, @"(временн\w*\s*водоотвод|водоотводн\w*\s*канав|температур\w*\s*воздух\w*\s*(?:не\s*ниже\s*)?\+?(?:5|10)|сух\w*\s*погод)");
            if (!hasTempDrain)
            {
                targetIssues.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.BorderlineMargin,
                    Category = "Дорожная одежда и земполотно (СП 78.13330.2012)",
                    Location = "Том ПОС — Условия производства работ",
                    FoundIssue = "Отсутствуют указания по устройству временного водоотвода корыта на период строительства и температурным ограничениям укладки горячего асфальтобетона (+5 °C весной / +10 °C осенью).",
                    HowItShouldBe = "До начала земляных работ обеспечивается отвод поверхностных вод; укладка горячих смесей выполняется при температуре воздуха не ниже +5 °C (весна/лето) и +10 °C (осень).",
                    ActionToFix = "Дополнить ПОС мероприятиями по водоотводу на период СМР и температурному контролю по СП 78.13330.2012."
                });
            }

            // 4. Пункт мойки колёс и вывоз грунта/мусора на полигон (СП 48.13330.2019)
            bool hasWheelWash = posLow.Contains("мойк") && (posLow.Contains("колес") || posLow.Contains("колёс"));
            bool hasDumpDist = Regex.IsMatch(posLow, @"(полигон|отвал|свалк|дальност\w*\s*возк|вывоз\w*\s*(?:грунт|мусор|асфальт)\w*\s*на\s*\d+)");
            if (!hasWheelWash || !hasDumpDist)
            {
                targetIssues.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.CriticalRefusal,
                    Category = "Обустройство стройплощадки (СП 48.13330.2019 / ПП РФ № 87)",
                    Location = "Том ПОС — Стройгенплан и вывоз отходов",
                    FoundIssue = (!hasWheelWash ? "Не предусмотрен пункт мойки колёс автотранспорта с оборотным водоснабжением на выезде со стройплощадки. " : "") +
                                 (!hasDumpDist ? "Не указаны полигон размещения и дальность возки лишнего грунта и строительного мусора." : ""),
                    HowItShouldBe = "На стройгенплане ПОС размещается пост мойки колёс; дальность возки грунта и лома асфальтобетона подтверждается расчётом и увязывается со сметой.",
                    ActionToFix = "Добавить пост мойки колёс на стройгенплан ПОС и указать расстояние возки отходов на лицензированный полигон."
                });
            }

            // 5. Сверка объёмов демонтажа дорожной одежды со сметами / ВОР
            bool posHasDemo = Regex.IsMatch(posLow, @"(разборк\w*\s*(?:асфальт|покрыт|бортов|бордюр)|демонтаж\w*\s*(?:покрыт|дорож))");
            bool estHasDemo = Regex.IsMatch(estLow, @"(разборк\w*\s*(?:асфальт|покрыт|бортов|бордюр)|демонтаж\w*\s*(?:покрыт|дорож))");
            if (posHasDemo && !string.IsNullOrWhiteSpace(estLow) && !estHasDemo)
            {
                targetIssues.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.CriticalRefusal,
                    Category = "Увязка ПОС и Сметы (ПП РФ № 87)",
                    Location = "Том ПОС ↔ Сметная документация / ВОР",
                    FoundIssue = "В ПОС предусмотрена разборка существующего асфальтобетонного покрытия / бортового камня, но в сметах и ВОР позиции демонтажа не обнаружены.",
                    HowItShouldBe = "Объёмы демонтажа покрытий, бордюров и вывоза строительного мусора в ПОС, ВОР и локальных сметах должны полностью совпадать.",
                    ActionToFix = "Включить расценки на разборку дорожной одежды, бортового камня и перевозку мусора в ВОР и локальные сметы."
                });
            }

            // 6. Устаревшие нормативы по дорожным работам и ОДД
            var obsoleteRules = new (string Pattern, string OldName, string NewName)[]
            {
                (@"снип\s*3\.06\.03-85", "СНиП 3.06.03-85", "СП 78.13330.2012 «Автомобильные дороги»"),
                (@"снип\s*12-01-2004", "СНиП 12-01-2004", "СП 48.13330.2019 «Организация строительства»"),
                (@"гост\s*р\s*52289-2004", "ГОСТ Р 52289-2004", "ГОСТ Р 52289-2019"),
                (@"всн\s*37-84", "ВСН 37-84", "ОДМ 218.6.019-2016")
            };

            foreach (var rule in obsoleteRules)
            {
                if (Regex.IsMatch(posLow, rule.Pattern))
                {
                    targetIssues.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.CriticalRefusal,
                        Category = "Актуальность нормативов (ПОС / ОДД / ТКР.АД)",
                        Location = "Текстовая часть ПОС / ОДД",
                        FoundIssue = $"Обнаружена ссылка на отменённый нормативный документ: {rule.OldName}.",
                        HowItShouldBe = $"Следует применять действующий документ: {rule.NewName}.",
                        ActionToFix = $"Заменить ссылку «{rule.OldName}» на «{rule.NewName}» по всему тексту тома.",
                        FindText = rule.OldName
                    });
                }
            }
        }

    }
}
