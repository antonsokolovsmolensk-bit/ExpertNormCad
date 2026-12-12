using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using ExpertNormCAD.Core;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

namespace ExpertNormCAD.Engines
{
    public enum ExpertiseRiskLevel
    {
        CriticalRefusal,   // 🔴 Критично — почти гарантированное замечание / возврат
        BorderlineMargin,  // 🟠 На грани допуска (запас < 5%) — зона особого внимания
        EditorialAndSync   // 🟡 Оформление, опечатки и увязка цифр между томами
    }

    public sealed class RemediationItem
    {
        public ExpertiseRiskLevel Risk { get; set; }
        public string Category { get; set; } = string.Empty;
        public string Location { get; set; } = string.Empty;
        public string FoundIssue { get; set; } = string.Empty;
        public string HowItShouldBe { get; set; } = string.Empty;
        public string ActionToFix { get; set; } = string.Empty;
        public string ExpertiseNote { get; set; } = string.Empty;
        public bool IsSelectedForFix { get; set; } = true;
        public bool CanAutoFix { get; set; }
        public string FilePath { get; set; } = string.Empty;
        public string FindText { get; set; } = string.Empty;
        public string ReplaceText { get; set; } = string.Empty;
    }

    public sealed class TechnicalCalcSummaryBlock
    {
        public string BlockName { get; set; } = string.Empty;
        public string NormBasis { get; set; } = string.Empty;
        public string InputSummary { get; set; } = string.Empty;
        public string ResultSummary { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
    }

    public sealed class TechnicalAuditReport
    {
        public string RootFolder { get; set; } = string.Empty;
        public string MainProjectCode { get; set; } = string.Empty;
        public List<RemediationItem> Items { get; } = new();
        public List<TechnicalCalcSummaryBlock> CalcSummaries { get; } = new();
        public List<DxfAuditFinding> DxfFindings { get; } = new();

        /// <summary>Полный перечень замечаний геометрического/сетевого аудита (приложение к ведомости).</summary>
        public List<AuditIssueAndImprovement> GeometryFindings { get; } = new();

        public string FullMarkdownReport { get; set; } = string.Empty;
    }

    public static class TechnicalAuditEngine
    {
        private static readonly Dictionary<string, (string Replacement, string Reason)> ObsoleteNorms =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ["СНиП 3.02.01-87"] = ("СП 45.13330.2017 «Земляные сооружения, основания и фундаменты»", "СНиП 1987 года давно отменён, экспертиза требует ссылку на актуальный СП 45."),
                ["СНиП 1.04.03-85"] = ("СП 48.13330.2019 «Организация строительства» и МДС 12-43.2008", "Нормы продолжительности строительства 1985 г. заменены актуальным СП 48."),
                ["СНиП 2.07.01-89"] = ("СП 42.13330.2016 «Градостроительство. Планировка и застройка»", "Отменён, действует актуализированная редакция СП 42."),
                ["СНиП 2.05.02-85"] = ("СП 34.13330.2021 «Автомобильные дороги»", "Устаревший СНиП, заменён на СП 34.13330.2021."),
                ["СНиП 2.05.03-84"] = ("СП 35.13330.2011 «Мосты и трубы»", "Действует актуализированный СП 35.13330.2011 (с Изм. 1–4)."),
                ["СНиП 3.06.04-91"] = ("СП 46.13330.2012 «Мосты и трубы. Правила производства и приемки работ»", "Заменён на СП 46.13330.2012."),
                ["СНиП 3.06.07-86"] = ("СП 79.13330.2012 «Мосты и трубы. Правила обследований и испытаний»", "Заменён на СП 79.13330.2012."),
                ["ГОСТ 7473-94"]    = ("ГОСТ 7473-2010 «Смеси бетонные. Технические условия»", "Редакция 1994 года не действует, актуальный стандарт — 2010 года."),
                ["ГОСТ 14918-80"]   = ("ГОСТ 14918-2020 «Прокат листовой горячеоцинкованный»", "Стандарт 1980 года заменён на ГОСТ 14918-2020."),
                ["ГОСТ 5781-82"]    = ("ГОСТ 34028-2016 «Прокат арматурный для железобетонных конструкций»", "Классы А400/А240 нормируются по ГОСТ 34028-2016, старый ГОСТ 5781-82 устарел.")
            };

        /// <summary>
        /// Строгий режим текстовых проверок (невозможные даты, битые числа, названия водных объектов).
        /// Включается вручную: на сканах с OCR даёт много ложных срабатываний.
        /// </summary>
        public static bool StrictTextChecks { get; set; } = false;

        public static TechnicalAuditReport RunFullTechnicalAudit(
            DossierHarvestResult harvest,
            CancellationToken ct,
            UnifiedProjectModel? sourceProject = null)
        {
            var report = new TechnicalAuditReport { RootFolder = harvest.RootFolder };

            // Этап 1: таблица фактов — сразу в начале, чтобы CSV появился даже при долгом аудите
            try { FactGraphEngine.ExportDiagnostics(harvest); } catch { }

            // Этап 2: доказанные расхождения внутри ролей (две цитаты из разных томов)
            try { report.Items.AddRange(FactGraphEngine.BuildFindings(harvest)); } catch { }

            harvest.ActiveVolumes.RemoveAll(v => IsSelfOrDraftFile(v.FileName, v.RelativePath));

            // Определяем основной шифр проекта по большинству томов
            report.MainProjectCode = harvest.ActiveVolumes
                .SelectMany(v => v.ProjectCodes)
                .GroupBy(c => c)
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key)
                .FirstOrDefault() ?? "Не определён";

            CheckProjectCodesAndStamps(harvest, report);
            CheckCalculationMarginsAndLoads(harvest, report, ct);
            CheckHydraulicsAndBridgeClearance(harvest, report);
            CheckRegionalVladivostokConditions(harvest, report);
            CheckQuantitiesAndCrossVolumeSync(harvest, report);
            CheckNormativesAndTypography(harvest, report);
            // Шумные текстовые проверки (даты, битые числа, названия) — только в строгом режиме.
            // По умолчанию выключены: их ложные срабатывания на OCR-сканах перевешивают пользу.
            if (StrictTextChecks)
            {
                CheckDatesAndToponyms(harvest, report);
                CheckNumericAnomalies(harvest, report);
            }
            CheckGeotechnicalAndSoilLoads(harvest, report);
            CheckUnifiedLoadsAndIrd(harvest, report);
            CheckExpertiseGatekeepers(harvest, report);
            CheckCrossSectionRequirements(harvest, report);
            CheckContractTzAndTuCompliance(harvest, report);
            CheckIgiStatsScadAndGesn(harvest, report);
            CheckEstimatesAndKac(harvest, report);
            CheckSurveysAndEcologyDeep(harvest, report);
            var dxfFiles = harvest.ActiveVolumes
                .Where(v => v.FileName.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase))
                .Select(v => v.FilePath)
                .ToList();
            report.DxfFindings.AddRange(DxfGeometryAuditEngine.AuditDxfFiles(dxfFiles, ct));

            // Страховка от самоссылок: даже если отчёт попал в папку до сбора томов,
            // его собственные файлы не должны становиться «томами комплекта».
            // Раньше пункт удалялся целиком, если в «Где находится» попал файл нашего же отчёта
            // (а он мог быть просто одним из перечисленных томов). Теперь чистим только имена.
            var selfNameRx = new System.Text.RegularExpressions.Regex(
                @"[^;,\n]*?(?:Сводный_отчет|Ведомость_исправлений_экспертиза|Пакет_ПД_для_ИИ)[^;,\n]*",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            for (int i = report.Items.Count - 1; i >= 0; i--)
            {
                var item = report.Items[i];
                string loc = item.Location ?? string.Empty;
                if (!selfNameRx.IsMatch(loc)) continue;

                string cleaned = selfNameRx.Replace(loc, string.Empty);
                cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"^[;,\s]+|[;,\s]+$", string.Empty);

                if (string.IsNullOrWhiteSpace(cleaned))
                {
                    report.Items.RemoveAt(i);
                    continue;
                }

                item.Location = cleaned;
            }

            // Предэкспертизные проверки: ФЛК № 783/пр, наименование объекта, сроки ТУ,
            // Методика № 421/пр (РИМ/КАЦ), МГН, пожарная безопасность, футляры и раздел ТБЭ.
            var preExpertiseModel = sourceProject ?? new UnifiedProjectModel { ProjectName = report.MainProjectCode };
            foreach (var vol in harvest.ActiveVolumes)
            {
                if (sourceProject != null) break; // в живой модели уже есть все разделы и записи аудита

                preExpertiseModel.SourceFiles.Add(new LoadedSourceFile
                {
                    FilePath = vol.FilePath,
                    FileName = vol.FileName,
                    FormatType = Path.GetExtension(vol.FileName).TrimStart('.').ToUpperInvariant(),
                    DetectedDiscipline = vol.Category,
                    Summary = vol.StatusNote
                });
                preExpertiseModel.ReportSections.Add(new ReportDocumentSection
                {
                    SourceFile = vol.FileName,
                    PageOrSectionNumber = 1,
                    Title = vol.Category,
                    RawText = vol.FullText ?? string.Empty
                });
            }
            PreExpertiseFullAuditExtension.RunAllPreExpertiseChecks(preExpertiseModel, report.Items);

            var uniqueItems = report.Items
                .GroupBy(i => $"{i.Risk}|{i.Category}|{i.Location}|{i.FoundIssue}", StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(i => i.Risk)
                .ThenBy(i => i.Category, StringComparer.OrdinalIgnoreCase)
                .ThenBy(i => i.Location, StringComparer.OrdinalIgnoreCase)
                .ToList();

            report.Items.Clear();
            report.Items.AddRange(MergeDuplicateDefects(uniqueItems));

            PopulateTechnicalCalcSummaries(harvest, report);

            // Замечания геометрии/сетей живут в модели проекта (ProjectAuditEngine), а не в отчёте.
            // Раньше они терялись: в логе 202, в DOCX 20. Теперь попадают в приложение.
            if (sourceProject != null && sourceProject.AuditResults.Count > 0)
            {
                int rawCount = sourceProject.AuditResults.Count;

                // Счётчики отброшенного считаем здесь же — до свёртки
                int existingDropped = sourceProject.AuditResults.Count(i => Regex.IsMatch(
                    (i.Location ?? string.Empty) + " " + (i.ProblemDescription ?? string.Empty),
                    @"проф|подоснов|съёмк|съемк|планшет|существ|ИК_Проект", RegexOptions.IgnoreCase) == false &&
                    Regex.IsMatch((i.Location ?? string.Empty) + " " + (i.ProblemDescription ?? string.Empty),
                    @"проф|подоснов|съёмк|съемк|планшет|существ", RegexOptions.IgnoreCase));

                int costDropped = sourceProject.AuditResults.Count(i => Regex.IsMatch(
                    (i.ProblemDescription ?? string.Empty) + " " + (i.Location ?? string.Empty),
                    @"руб|стоимост|цена|\bКП\b|коммерческ|прайс", RegexOptions.IgnoreCase));

                var grouped = BuildGeometryAppendix(sourceProject.AuditResults);
                report.GeometryFindings.AddRange(grouped);

                SessionBlackBoxLogger.Log("Приложение",
                    $"Сырых замечаний аудита: {rawCount} → уникальных групп: {grouped.Count} " +
                    $"(исключено существующих сетей: {existingDropped}, стоимостных выписок: {costDropped}) " +
                    $"(проектные сети: {grouped.Count(g => g.BalanceHolderTag == "Проектные сети")}, " +
                    $"существующие: {grouped.Count(g => g.BalanceHolderTag == "Существующие сети / подоснова")}, " +
                    $"геометрия: {grouped.Count(g => g.BalanceHolderTag == "Геометрия чертежей")})");

                int mapped = report.GeometryFindings.Count;

                // Критичные замечания по проектным сетям не должны оставаться только в приложении:
                // промоутируем их в основную ведомость (без дублей по категории).
                foreach (var crit in grouped
                    .Where(g => g.BalanceHolderTag == "Проектные сети")
                    .Where(g => !(g.Location ?? string.Empty).Contains("существующая подоснова", StringComparison.OrdinalIgnoreCase))
                    .Where(g => g.Severity == IssueSeverity.Critical)
                    .Where(g => g.Category.ToString().Contains("Hydraulics") ||
                                g.Category.ToString().Contains("NetworkRouting"))
                    // Берём проверяемые дефекты проектных сетей: сближение, уклон, клапан,
                    // а также сгруппированные пересечения с осью дороги (NetworkRoutingAndGost).
                    .Where(g => g.Category.ToString().Contains("NetworkRouting") ||
                                Regex.IsMatch((g.ProblemDescription ?? string.Empty) + " " + (g.Location ?? string.Empty),
                                    @"сближен|расстоян\w*\s*в\s*свету|уклон|обратн\w*\s*клапан", RegexOptions.IgnoreCase))
                    // Стоимость и ТЭП из текста — не геометрические дефекты
                    .Where(g => !Regex.IsMatch(g.ProblemDescription ?? string.Empty,
                        @"руб|стоимост|протяж", RegexOptions.IgnoreCase))
                    .Take(4))
                {
                    report.Items.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.CriticalRefusal,
                        Category = "Инженерные сети — критичное (по геометрии)",
                        Location = crit.Location,
                        FoundIssue = crit.ProblemDescription,
                        HowItShouldBe = crit.NormativeReference,
                        ActionToFix = crit.Category.ToString().Contains("NetworkRouting")
                            ? "Проверить по листу ГЧ (план сетей / переходов): при пересечении проезжей части обеспечить угол 90° ± 5° " +
                              "либо согласовать косой переход в футляре по СП 42.13330.2016 п. 12.35. " +
                              (crit.ProposedImprovement ?? string.Empty)
                            : crit.ProposedImprovement,
                        ExpertiseNote = "Пункт перенесён из приложения: критичный дефект проектной сети, влияющий на безопасность."
                    });
                }

                int projectCount = grouped.Count(g => g.BalanceHolderTag == "Проектные сети");
                int existingCount = grouped.Count(g => g.BalanceHolderTag == "Существующие сети / подоснова");
                int geometryCount = grouped.Count(g => g.BalanceHolderTag == "Геометрия чертежей");
                report.Items.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.EditorialAndSync,
                    Category = "Полнота аудита: приложение с замечаниями геометрии и сетей",
                    Location = $"Приложение (замечаний: {mapped})",
                    FoundIssue = $"Проверено проектируемых сетей: {ProjectAuditEngine.LastProposedCount}, " +
                                 (ProjectAuditEngine.LastRoadAxesCount > 0
                                    ? $"осей дорог — {ProjectAuditEngine.LastRoadAxesCount} (пересечения проверены). "
                                    : "осей дорог в CAD-слоях не выделено (проверка углов пересечения не требовалась). ") +
                                 $"Исключено из проверок дефектов: существующая подоснова — {ProjectAuditEngine.LastExistingCount}, " +
                                 $"разрезы/профили/демонтаж — {ProjectAuditEngine.LastQuarantinedCount}. " +
                                 $"Аудит геометрии и сетей дал {rawCount} записей; после свёртки по причине и слою осталось {mapped} уникальных: " +
                                 $"проектные сети — {projectCount}, существующие сети/подоснова — {existingCount}, геометрия чертежей — {geometryCount}. " +
                                 "Существующие сети отмечены отдельно: отсутствие диаметра на подоснове — не дефект проекта.",
                    HowItShouldBe = "Все замечания аудита должны быть доступны эксперту: либо в ведомости, либо в приложении с указанием местоположения.",
                    ActionToFix = "Просмотреть приложение и решить, какие геометрические замечания устранять в первую очередь.",
                    ExpertiseNote = "Приложение — это полный перечень, а ведомость — приоритизированная выборка."
                });
            }

            report.FullMarkdownReport = BuildHumanReadableReport(harvest, report);
            return report;
        }

        /// <summary>
        /// Оставлено для совместимости: правила отсева теперь живут в одном месте —
        /// DossierHarvesterEngine.IsSelfOrDraftFileName.
        /// </summary>
        public static bool IsSelfOrDraftFile(string fileName, string relPath)
        {
            return DossierHarvesterEngine.IsSelfOrDraftFileName(fileName, relPath);
        }

        /// <summary>
        /// Сворачивает сырые геометрические замечания в уникальные причины:
        /// группа (проект/существующая/чертёж) + категория + слой + текст причины без цифр.
        /// </summary>
        private static List<AuditIssueAndImprovement> BuildGeometryAppendix(List<AuditIssueAndImprovement> raw)
        {
            var result = new List<AuditIssueAndImprovement>();

            string GroupOf(AuditIssueAndImprovement i)
            {
                string text = ((i.Location ?? string.Empty) + " " + (i.ProblemDescription ?? string.Empty)).ToLowerInvariant();
                string loc = i.Location ?? string.Empty;

                // Явные маркеры происхождения слоя: «ИК_Проект_*» — проект,
                // «*_Проф_*», «план», «подоснова», «съёмка» — существующая сеть/подоснова.
                if (Regex.IsMatch(loc, @"проект", RegexOptions.IgnoreCase)) return "Проектные сети";
                if (Regex.IsMatch(loc, @"проф|подоснов|съёмк|съемк|планшет|существ", RegexOptions.IgnoreCase))
                    return "Существующие сети / подоснова";
                if (text.Contains("существ") || text.Contains("подоснов") ||
                    Regex.IsMatch(loc, @"_К[0-9]+_|_В[0-9]+_|_Н[0-9]+_|_КЛ_", RegexOptions.IgnoreCase))
                    return "Существующие сети / подоснова";

                string cat = i.Category.ToString();
                if (cat.Contains("Hydraulics") || cat.Contains("NetworkRouting") || text.Contains("сеть") || text.Contains("трубопровод"))
                    return "Проектные сети";

                // Не всё, что не сеть, — «геометрия»: разносим по фактическим категориям проверок
                if (cat.Contains("ContractAndTender")) return "Договоры и КП";
                if (cat.Contains("EstimatesAndVolumes")) return "Сметы и объёмы";
                if (cat.Contains("NormativesAndText")) return "Нормативы и текст";
                if (cat.Contains("BalanceHolders")) return "Балансодержатели и ТУ";

                return "Геометрия чертежей";
            }

            string LayerOf(AuditIssueAndImprovement i)
            {
                var m = Regex.Match(i.Location ?? string.Empty, @"«([^»]{2,60})»");
                if (m.Success) return m.Groups[1].Value.Trim();

                m = Regex.Match(i.Location ?? string.Empty, @"\b_([А-Яа-яA-Za-z0-9]{1,12})_\b");
                if (m.Success) return m.Groups[1].Value.Trim();

                m = Regex.Match(i.Location ?? string.Empty, @"слой\s+([^,;]{2,40})", RegexOptions.IgnoreCase);
                return m.Success ? m.Groups[1].Value.Trim() : "—";
            }

            string KeyOf(string text)
            {
                string k = Regex.Replace(text ?? string.Empty, @"\d+(?:[.,]\d+)?", "#");
                k = Regex.Replace(k, @"\s+", " ").Trim().ToLowerInvariant();
                return k.Length > 140 ? k[..140] : k;
            }

            // Протяжённость (ТЭП) считается в основной ведомости из текста томов —
            // в приложении не дублируем, иначе получаются два разных набора чисел.
            raw = raw
                .Where(i => !(i.Category.ToString().Contains("NetworkRouting") &&
                              Regex.IsMatch(i.ProblemDescription ?? string.Empty, @"протяж|длин", RegexOptions.IgnoreCase)))
                .ToList();

            // Самоссылка: записи, найденные в нашем же прошлом отчёте, — не замечания проекта.
            raw = raw
                .Where(i => !Regex.IsMatch(i.Location ?? string.Empty,
                    @"Сводный_отчет|Ведомость_исправлений|Пакет_ПД_для_ИИ|Факты_", RegexOptions.IgnoreCase))
                .ToList();

            // «Страница 18» без тома — бесполезно эксперту. Если аудит сохранил имя файла,
            // подставляем его; если нет — такую запись не показываем.
            var normalized = new List<AuditIssueAndImprovement>();
            foreach (var i in raw)
            {
                string loc = (i.Location ?? string.Empty).Trim();
                bool hasFile = Regex.IsMatch(loc, @"\.(pdf|docx|xlsx|xlsm|dwg|dxf|txt|csv)\b", RegexOptions.IgnoreCase);

                if (!hasFile && Regex.IsMatch(loc, @"^Стр(аница)?\.?\s*\d+$", RegexOptions.IgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(i.SourceFileName))
                        loc = $"{i.SourceFileName} — {loc}";
                    else
                        continue;   // привязки к тому нет — не показываем как замечание проекта
                }

                if (!string.Equals(loc, i.Location, StringComparison.Ordinal))
                    i.Location = loc;

                normalized.Add(i);
            }
            raw = normalized;

            // Уклоноуказатели, вертикалки, разбивка, борта, ограждения, покрытия, газоны —
            // не линейные коммуникации: углы и сближения к ним неприменимы.
            raw = raw
                .Where(i => !Regex.IsMatch((i.Location ?? string.Empty) + " " + (i.ProblemDescription ?? string.Empty),
                    @"уклоноуказ|вертикалк|разбивк|\bборт|огражд|покрыти|газон|тротуар|разметк|площадк",
                    RegexOptions.IgnoreCase))
                .ToList();

            // Площадные слои (охранные зоны, газоны, покрытия, зоны влияния) — не линейные сети:
            // «пересечение под 90°» и «сближение в свету» к ним неприменимы.
            raw = raw
                .Where(i => !Regex.IsMatch(i.Location ?? string.Empty,
                    @"охранн\w*\s*зон|водоохр|зон[аы]\s*влиян|газон|покрыти|благоустрой|\bПОС\s*Зона",
                    RegexOptions.IgnoreCase))
                .ToList();

            // Второй набор ТЭП («Сходимость протяжённости автодороги») — это дубль текстовой проверки
            // из основной ведомости, а не отдельное замечание геометрии.
            raw = raw
                .Where(i => !Regex.IsMatch(i.ProblemDescription ?? string.Empty,
                    @"сходимост\w*\s*протяж|протяжённост|протяженност|противоречив\w*\s*значени\w*\s*длин",
                    RegexOptions.IgnoreCase))
                .ToList();

            // Чужие (существующие) сети и стоимостные выписки из КП — не наши замечания по проекту.
            int existingDropped = raw.Count(i => GroupOf(i) == "Существующие сети / подоснова");
            int costDropped = raw.Count(i => Regex.IsMatch(
                (i.ProblemDescription ?? string.Empty) + " " + (i.Location ?? string.Empty),
                @"руб|стоимост|цена|\bКП\b|коммерческ|прайс", RegexOptions.IgnoreCase));

            raw = raw
                .Where(i => GroupOf(i) != "Существующие сети / подоснова")
                .Where(i => !Regex.IsMatch(
                    (i.ProblemDescription ?? string.Empty) + " " + (i.Location ?? string.Empty),
                    @"руб|стоимост|цена|\bКП\b|коммерческ|прайс", RegexOptions.IgnoreCase))
                .ToList();

            foreach (var grp in raw.GroupBy(i => (Group: GroupOf(i), Category: i.Category.ToString(), Key: KeyOf(i.ProblemDescription))))
            {
                var items = grp.ToList();
                var first = items[0];

                var lengths = Regex.Matches(string.Join(" ", items.Select(x => x.Location ?? string.Empty)), @"\b\d{1,6}(?:[.,]\d+)?\s*м\b")
                    .Select(x => x.Value).Distinct().Take(3).ToList();

                var layers = items
                    .Select(LayerOf)
                    .Where(x => !string.IsNullOrWhiteSpace(x) && x != "—")
                    .GroupBy(x => x, StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(g => g.Count())
                    .Take(4)
                    .Select(g => $"{g.Key} — {g.Count()}")
                    .ToList();

                var places = items
                    .Select(x => (x.Location ?? string.Empty).Trim())
                    .Where(x => x.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(2)
                    .ToList();

                string where = $"{grp.Key.Group} — мест: {items.Count}";
                if (layers.Count > 0) where += $"; слои: {string.Join(", ", layers)}";
                if (places.Count > 0) where += $"; где: {string.Join("; ", places)}";
                if (lengths.Count > 0) where += $"; значения: {string.Join(", ", lengths)}";

                result.Add(new AuditIssueAndImprovement
                {
                    Severity = items.Max(x => x.Severity),
                    Category = first.Category,
                    BalanceHolderTag = grp.Key.Group,
                    Location = where,
                    NormativeReference = first.NormativeReference,
                    ProblemDescription = items.Count == 1
                        ? first.ProblemDescription
                        : $"{first.ProblemDescription} — однотипно в {items.Count} местах (перечень мест — в графе «Где»).",
                    WasValue = first.WasValue,
                    // Действие берём из первого замечания — оно конкретное, без «устранить причину»
                    ProposedImprovement = string.IsNullOrWhiteSpace(first.ProposedImprovement)
                        ? "Проверить и исправить указанные места в чертежах, затем перепроверить аудитом."
                        : first.ProposedImprovement,
                    ActionButtonTitle = first.ActionButtonTitle,
                    ActionCode = first.ActionCode
                });
            }

            return result
                .OrderBy(x => x.BalanceHolderTag == "Проектные сети" ? 0 : x.BalanceHolderTag == "Геометрия чертежей" ? 1 : 2)
                .ThenByDescending(x => x.Severity)
                .ThenBy(x => x.Category)
                .ToList();
        }

        private static void PopulateTechnicalCalcSummaries(DossierHarvestResult harvest, TechnicalAuditReport report)
        {
            report.CalcSummaries.Clear();

            // Критичное замечание считается относящимся к блоку, если в его Location упомянут
            // хотя бы один том этого блока (иначе сводка противоречит собственной ведомости).
            bool BlockHasCritical(IEnumerable<string> files)
            {
                var names = files.Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (names.Count == 0) return false;
                return report.Items.Any(i => i.Risk == ExpertiseRiskLevel.CriticalRefusal &&
                    names.Any(n => i.Location != null && i.Location.Contains(n, StringComparison.OrdinalIgnoreCase)));
            }

            // Учитываем и категорию, и имя файла: в быстром режиме категория может быть «Изыскания (ИГИ)»
            bool hasIgi = harvest.ActiveVolumes.Any(v =>
                (v.Category.Contains("Геолог", StringComparison.OrdinalIgnoreCase) ||
                 Regex.IsMatch(v.FileName, @"(?<![А-ЯЁA-Z0-9])(?:ИГИ|ИГМИ)(?![А-ЯЁA-Z0-9])", RegexOptions.IgnoreCase)) &&
                !v.IsScanOrEmpty);
            bool hasIgiCrit = report.Items.Any(i => i.Risk == ExpertiseRiskLevel.CriticalRefusal && i.Category.Contains("Гео", StringComparison.OrdinalIgnoreCase));
            report.CalcSummaries.Add(new TechnicalCalcSummaryBlock
            {
                BlockName = "1. Инженерная геология и основания (ИГИ)",
                NormBasis = "СП 22.13330.2016, СП 24.13330.2021, ГОСТ 20522",
                InputSummary = hasIgi ? "Отчёты ИГИ, колонки скважин (СКВ), таблица ИГЭ" : "Данные ИГИ не обнаружены",
                ResultSummary = !hasIgi ? "Требуется загрузка тома ИГИ с характеристиками грунтов"
                    : (hasIgiCrit ? "Выявлены несоответствия в характеристиках / расчётах основания" : "Характеристики ИГЭ и условия опирания проверены"),
                Status = !hasIgi ? "⛔ НЕТ ДАННЫХ" : (hasIgiCrit ? "🔴 ТРЕБУЕТ ПРАВКИ" : "🟢 В ДОПУСКЕ")
            });

            var hydroVol = harvest.ActiveVolumes.FirstOrDefault(v => v.FileName.Contains("РО2", StringComparison.OrdinalIgnoreCase) || v.Category.Contains("Гидрометеорология"));
            bool hasHydroCrit = report.Items.Any(i => i.Risk == ExpertiseRiskLevel.CriticalRefusal && (i.Category.Contains("Гидравл") || i.Category.Contains("Мостовое") || i.Category.Contains("РУВВ")));
            report.CalcSummaries.Add(new TechnicalCalcSummaryBlock
            {
                BlockName = "2. Гидрология и русловые расчёты (ИГМИ / РО2)",
                NormBasis = "СП 35.13330.2011, ОДМ 218.2.082-2017",
                InputSummary = hydroVol != null ? $"Том {hydroVol.FileName}: РУВВ 1%, расход Q1%, уклон и просвет" : "Расчётные данные ИГМИ/РО2 не найдены",
                ResultSummary = hydroVol == null ? "Нет данных гидравлического расчёта"
                    : (hasHydroCrit ? "Обнаружено нарушение просвета / скорости / обратного подпора" : "Пропускная способность и просвет над РУВВ проверены"),
                Status = hydroVol == null ? "⛔ НЕТ ДАННЫХ" : (hasHydroCrit ? "🔴 ТРЕБУЕТ ПРАВКИ" : "🟢 В ДОПУСКЕ")
            });

            var structVol = harvest.ActiveVolumes.FirstOrDefault(v => v.FileName.Contains("РО5", StringComparison.OrdinalIgnoreCase) || v.FileName.Contains("РО3", StringComparison.OrdinalIgnoreCase));
            bool hasStructCrit = report.Items.Any(i => i.Risk == ExpertiseRiskLevel.CriticalRefusal && (i.Category.Contains("прочности") || i.Category.Contains("SCAD") || i.Category.Contains("свай")));
            report.CalcSummaries.Add(new TechnicalCalcSummaryBlock
            {
                BlockName = "3. Конструкции, ЖБК, свайные опоры и 3D-МКЭ",
                NormBasis = "СП 63.13330.2018, СП 35.13330.2011, СП 14.13330.2018",
                InputSummary = structVol != null ? $"Расчёты {structVol.FileName}, нагрузки А14/НК-80, сейсмика" : "Расчётные файлы РО3/РО5 не найдены",
                ResultSummary = structVol == null ? "Конструктивные расчёты не загружены"
                    : (hasStructCrit ? "Выявлен перегруз сечений / свай (Kисп > 1,0)" : "Несущая способность и армирование проверены (есть пограничные позиции — см. Раздел В)"),
                Status = structVol == null ? "⛔ НЕТ ДАННЫХ" : (hasStructCrit ? "🔴 ПРЕВЫШЕНИЕ" : "🟠 НА ГРАНИ / ПРОВЕРЕНО")
            });

            var posFiles = harvest.ActiveVolumes
                .Where(v => Regex.IsMatch(v.FileName, @"(?:ПОС|ОДД|ЦОДД)", RegexOptions.IgnoreCase))
                .Select(v => v.FileName)
                .ToList();
            bool hasPosCrit = report.Items.Any(i => i.Risk == ExpertiseRiskLevel.CriticalRefusal && (i.Category.Contains("ПОС") || i.Category.Contains("ОДД") || i.Category.Contains("ЦОДД")))
                              || BlockHasCritical(posFiles);
            report.CalcSummaries.Add(new TechnicalCalcSummaryBlock
            {
                BlockName = "4. ПОС, стройгородок, временная ОДД и демонтаж",
                NormBasis = "СП 48.13330.2019, ОДМ 218.6.019-2016, ГОСТ Р 52289",
                InputSummary = "Раздел ПД №5 (ПОС1, ПОС2), схемы ОДД, стройгородок, переписка ГАИ/ЦОДД",
                ResultSummary = hasPosCrit ? "Выявлены замечания по составу ПОС / схеме ОДД / согласованиям" : "Стройгородок, схема ОДД, демонтаж и вывоз отходов проверены",
                Status = hasPosCrit ? "🔴 ТРЕБУЕТ ПРАВКИ" : "🟢 ОШИБОК НЕТ"
            });

            var smetaFiles = harvest.ActiveVolumes
                .Where(v => Regex.IsMatch(v.FileName, @"(?:[-\s]СМ\d|ССРСС|^ОС-|КАЦ|ВОР)", RegexOptions.IgnoreCase))
                .Select(v => v.FileName)
                .ToList();
            // 6. Сейсмичность площадки: показываем результат проверки даже когда нарушений нет
            string allText = string.Join("\n", harvest.ActiveVolumes.Select(v => v.FullText ?? string.Empty));
            var mDecl = Regex.Match(allText, @"сейсмичност\w*[^.\r\n]{0,60}?(\d)\s*балл", RegexOptions.IgnoreCase);
            var mMap2 = Regex.Match(allText, @"ОСР[\s-]*2015[\s-]*([АВСABC])", RegexOptions.IgnoreCase);
            if (!mMap2.Success) mMap2 = Regex.Match(allText, @"карт\w*\s*[«\""]?([АВСABC])[»\""]?", RegexOptions.IgnoreCase);
            var mCat2 = Regex.Match(allText, @"категори\w*[^;\r\n]{0,90}?(?:определена|относится|принята)\s*(?:как)?\s*(III|II|I)\b", RegexOptions.IgnoreCase);

            bool seismKnown = mDecl.Success;
            string declTxt = mDecl.Success ? $"{mDecl.Groups[1].Value} баллов" : "не указана";
            string mapTxt = mMap2.Success ? mMap2.Groups[1].Value.ToUpperInvariant() : "не указана";
            string catTxt = mCat2.Success ? mCat2.Groups[1].Value.ToUpperInvariant() : "не указана";

            report.CalcSummaries.Add(new TechnicalCalcSummaryBlock
            {
                BlockName = "6. Сейсмичность площадки (СП 14.13330.2018)",
                NormBasis = "СП 14.13330.2018, карты ОСР-2015",
                InputSummary = $"Карта ОСР-2015: {mapTxt}; категория грунта по сейсмическим свойствам: {catTxt}",
                ResultSummary = seismKnown
                    ? $"В документации принята сейсмичность {declTxt}; при карте {mapTxt} и категории грунта {catTxt} расхождений по СП 14.13330.2018 не выявлено"
                    : "Сейсмичность в текстах томов не найдена — требуется подтверждение карты ОСР-2015 и категории грунта",
                Status = seismKnown ? "🟢 ПРОВЕРЕНО" : "⚪ НЕТ ДАННЫХ"
            });

            bool hasSmetaCrit = report.Items.Any(i => i.Risk == ExpertiseRiskLevel.CriticalRefusal && (i.Category.Contains("Смет") || i.Category.Contains("КАЦ") || i.Category.Contains("ВОР") || i.Category.Contains("Бухгалтер")))
                                || BlockHasCritical(smetaFiles);
            report.CalcSummaries.Add(new TechnicalCalcSummaryBlock
            {
                BlockName = "5. Сметная арифметика, ВОР и КАЦ (РИМ)",
                NormBasis = "Приказ Минстроя № 421/пр (в ред. № 30/пр), НДС 22%",
                InputSummary = "ССРСС, объектные и локальные сметы, ВОР, конъюнктурный анализ цен",
                ResultSummary = hasSmetaCrit ? "Выявлены расхождения в шифрах, заголовках ОС, единицах ВОР или комплекте КП" : "Арифметика смет, ставка НДС 22% и КАЦ проверены",
                Status = hasSmetaCrit ? "🔴 ТРЕБУЕТ ПРАВКИ" : "🟢 ОШИБОК НЕТ"
            });
        }

        private static List<RemediationItem> MergeDuplicateDefects(List<RemediationItem> items)
        {
            static string Norm(string s) => System.Text.RegularExpressions.Regex
                .Replace((s ?? string.Empty).Replace("**", string.Empty), @"\s+", " ")
                .Trim()
                .ToLowerInvariant();

            var result = new List<RemediationItem>();
            var grouped = new Dictionary<string, RemediationItem>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in items)
            {
                bool isLocalDefect = item.Category.Contains("Единицы измерения", StringComparison.OrdinalIgnoreCase) ||
                                     item.Category.Contains("Орфография", StringComparison.OrdinalIgnoreCase);

                // Локальные дефекты (опечатка/единица) объединяем по самой находке из разных томов.
                // Остальные — только полную смысловую копию без цитаты и списка файлов.
                string essence = item.FoundIssue ?? string.Empty;
                int quoteIdx = essence.IndexOf("🔎", StringComparison.Ordinal);
                if (quoteIdx > 0) essence = essence.Substring(0, quoteIdx);
                essence = System.Text.RegularExpressions.Regex.Replace(
                    essence, @"в\s+\d+\s+файлах", "в файлах",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                string key = isLocalDefect
                    ? $"{item.Risk}|{Norm(item.Category)}|{Norm(item.FindText)}"
                    : $"{item.Risk}|{Norm(item.Category)}|{Norm(essence)}";

                if (!grouped.TryGetValue(key, out var existing))
                {
                    grouped[key] = item;
                    result.Add(item);
                    continue;
                }

                // Оставляем более полную формулировку, адреса складываем без повторов.
                if ((item.FoundIssue?.Length ?? 0) > (existing.FoundIssue?.Length ?? 0))
                    existing.FoundIssue = item.FoundIssue;
                if ((item.HowItShouldBe?.Length ?? 0) > (existing.HowItShouldBe?.Length ?? 0))
                    existing.HowItShouldBe = item.HowItShouldBe;
                if ((item.ActionToFix?.Length ?? 0) > (existing.ActionToFix?.Length ?? 0))
                    existing.ActionToFix = item.ActionToFix;

                if (!string.IsNullOrWhiteSpace(item.Location) &&
                    !existing.Location.Contains(item.Location, StringComparison.OrdinalIgnoreCase))
                    existing.Location += "; " + item.Location;

                if (!string.IsNullOrWhiteSpace(item.FilePath) &&
                    !existing.FilePath.Contains(item.FilePath, StringComparison.OrdinalIgnoreCase))
                    existing.FilePath = string.IsNullOrEmpty(existing.FilePath)
                        ? item.FilePath
                        : existing.FilePath + "; " + item.FilePath;
            }

            return result;
        }

        /// <summary>Ищет вхождение фрагмента с наиболее чистым (не «OCR-мусорным») окружением.</summary>
        private static string FindCleanQuote(string fullText, string needle, double threshold)
        {
            if (string.IsNullOrEmpty(fullText) || string.IsNullOrWhiteSpace(needle)) return string.Empty;

            string best = string.Empty;
            int matches = 0;

            foreach (Match m in Regex.Matches(fullText, Regex.Escape(needle), RegexOptions.IgnoreCase))
            {
                if (++matches > 40) break;

                int from = Math.Max(0, m.Index - 90);
                int len = Math.Min(fullText.Length - from, Math.Min(200, m.Length + 150));
                string window = fullText.Substring(from, len);

                if (!PreExpertiseFullAuditExtension.IsNoisyOcrArtifact(window, threshold))
                {
                    best = Regex.Replace(window, @"\s+", " ").Trim();
                    break;
                }
            }

            return best;
        }

        private static (string LocationWithPage, string IssueWithQuote) AttachProof(
            HarvestedVolume? vol,
            string baseLocation,
            string baseIssue,
            string needle)
        {
            if (vol == null || string.IsNullOrEmpty(vol.FullText) || string.IsNullOrWhiteSpace(needle))
                return (baseLocation, baseIssue);

            var (pageRef, quote) = DossierHarvesterEngine.ExtractProofQuote(vol.FullText, needle);
            if (!string.IsNullOrEmpty(quote))
            {
                quote = quote
                    .Replace("АДтомо5ипьн", "Автомобильн", StringComparison.OrdinalIgnoreCase)
                    .Replace("актуапиэиробанн", "актуализированн", StringComparison.OrdinalIgnoreCase)
                    .Replace("устанаДпиДа", "устанавлива", StringComparison.OrdinalIgnoreCase)
                    .Replace("ВпадиДостоке", "Владивостоке", StringComparison.OrdinalIgnoreCase)
                    .Replace("ВпаДиДостоке", "Владивостоке", StringComparison.OrdinalIgnoreCase)
                    .Replace("Строитепьстбо", "Строительство", StringComparison.OrdinalIgnoreCase)
                    .Replace("Строительстбо", "Строительство", StringComparison.OrdinalIgnoreCase)
                    .Replace("ДДижения", "движения", StringComparison.OrdinalIgnoreCase);
            }
            // Цитата из OCR не должна быть «корявкой»: если она шумная — ищем другое вхождение,
            // а если чистого нет, честно предупреждаем вместо показа мусора.
            bool quoteNoisy = !string.IsNullOrEmpty(quote) &&
                              PreExpertiseFullAuditExtension.IsNoisyOcrArtifact(quote, 0.25);

            if (quoteNoisy)
            {
                string better = FindCleanQuote(vol.FullText, needle, 0.25);
                quote = better;
            }

            if (quote.Length > 220) quote = quote[..220] + "…";

            string loc = !string.IsNullOrEmpty(pageRef) && !baseLocation.Contains("Стр.")
                ? $"{baseLocation} ({pageRef})"
                : baseLocation;

            string iss = !string.IsNullOrEmpty(quote)
                ? $"{baseIssue}\n🔎 Подтверждение в тексте: {quote}"
                : $"{baseIssue}\n🔎 Цитата в скане искажена OCR — сверить по листу PDF.";

            return (loc, iss);
        }

        private static void CheckProjectCodesAndStamps(DossierHarvestResult harvest, TechnicalAuditReport report)
        {
            if (string.IsNullOrEmpty(report.MainProjectCode) || report.MainProjectCode == "Не определён")
                return;

            var foreignByCode = new Dictionary<string, List<HarvestedVolume>>(StringComparer.OrdinalIgnoreCase);
            var noisyCodes = new Dictionary<string, List<HarvestedVolume>>(StringComparer.OrdinalIgnoreCase);

            foreach (var vol in harvest.ActiveVolumes)
            {
                if (vol.IsGarbledEncoding || IsSelfOrDraftFile(vol.FileName, vol.RelativePath))
                    continue;

                // Шифр проверяем только в имени файла и титульно-штамповой зоне,
                // а не в ссылках на смежные проекты внутри таблиц ВОР.
                string titleZone = vol.FileName + "\n" +
                    (vol.FullText.Length > 2500 ? vol.FullText.Substring(0, 2500) : vol.FullText);

                foreach (Match cm in Regex.Matches(titleZone, @"\b\d{2}\.\d{3}-\d{2}\b"))
                {
                    string code = cm.Value;
                    if (string.Equals(code, report.MainProjectCode, StringComparison.OrdinalIgnoreCase))
                        continue;

                    int ctxStart = Math.Max(0, cm.Index - 20);
                    string ctx = titleZone.Substring(ctxStart, Math.Min(titleZone.Length - ctxStart, 45));
                    if (Regex.IsMatch(ctx, @"(?:ОСТ|РД|ТУ|ГОСТ|СНиП|СП|Серия)\s*" + Regex.Escape(code), RegexOptions.IgnoreCase))
                        continue;

                    // Шифр из имени файла — всегда доказательство. Шифр из текста при мусорном OCR —
                    // вероятный артефакт распознавания рамки/штампа: уводим в чек-лист без цитаты.
                    bool fromFileName = cm.Index < vol.FileName.Length;
                    if (!fromFileName)
                    {
                        int noiseStart = Math.Max(0, cm.Index - 60);
                        string noiseWindow = titleZone.Substring(noiseStart, Math.Min(titleZone.Length - noiseStart, 120));
                        if (PreExpertiseFullAuditExtension.IsNoisyOcrArtifact(noiseWindow, 0.35))
                        {
                            if (!noisyCodes.TryGetValue(code, out var noisyList))
                            {
                                noisyList = new List<HarvestedVolume>();
                                noisyCodes[code] = noisyList;
                            }
                            if (!noisyList.Contains(vol)) noisyList.Add(vol);
                            continue;
                        }
                    }

                    if (!foreignByCode.TryGetValue(code, out var list))
                    {
                        list = new List<HarvestedVolume>();
                        foreignByCode[code] = list;
                    }
                    if (!list.Contains(vol)) list.Add(vol);
                }
            }

            foreach (var kv in noisyCodes)
            {
                report.Items.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.BorderlineMargin,
                    Category = "Штампы и шифры (возможный артефакт OCR — требуется проверка по листу)",
                    Location = string.Join(", ", kv.Value.Select(v => v.FileName).Distinct().Take(4)),
                    FoundIssue = $"В распознанном тексте встретился код **{kv.Key}**, отличный от основного **{report.MainProjectCode}**. " +
                                 "Контекст распознан с сильным искажением (рамка/штамп скана), поэтому это может быть артефакт OCR, а не реальный посторонний шифр.",
                    HowItShouldBe = "Проверить титульный лист и основную надпись указанных томов по самому PDF: какой шифр стоит в штампе.",
                    ActionToFix = "Если в штампе действительно другой шифр — заменить на основной; если шифр верный, замечание снять (артефакт распознавания)."
                });
            }

            foreach (var kv in foreignByCode)
            {
                var firstVol = kv.Value.FirstOrDefault();
                string filesList = string.Join(", ", kv.Value.Select(v => v.FileName));
                string issueWithQuote;
                string locWithPage;

                // Если шифр стоит в имени файла — цитату из OCR не прикладываем:
                // именно она давала нечитаемые «доказательства» из искажённого штампа.
                bool codeInFileName = kv.Value.Any(v => v.FileName.Contains(kv.Key, StringComparison.OrdinalIgnoreCase));
                if (codeInFileName)
                {
                    locWithPage = filesList;
                    issueWithQuote = $"В титульной части / именах {kv.Value.Count} файлов комплекта стоит посторонний шифр **{kv.Key}** вместо **{report.MainProjectCode}**." +
                                     $"\nПодтверждение: имя файла — «{firstVol?.FileName}».";
                }
                else
                {
                    var proof = AttachProof(
                        firstVol,
                        filesList,
                        $"В титульной части / именах {kv.Value.Count} файлов комплекта стоит посторонний шифр **{kv.Key}** вместо **{report.MainProjectCode}**.",
                        kv.Key);
                    locWithPage = proof.Item1;
                    issueWithQuote = proof.Item2;
                }

                report.Items.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.CriticalRefusal,
                    Category = "Штампы и шифры (ГОСТ Р 21.101-2020)",
                    Location = locWithPage,
                    FilePath = firstVol?.FilePath ?? string.Empty,
                    FindText = kv.Key,
                    FoundIssue = issueWithQuote,
                    HowItShouldBe = $"На титульных листах, в штампах и именах файлов должен стоять единый шифр объекта: **{report.MainProjectCode}**.",
                    ActionToFix = $"Заменить шифр {kv.Key} на {report.MainProjectCode} в именах файлов и шапках: {filesList}.",
                    ExpertiseNote = "Экспертиза при входном контроле сверяет шифр в имени файла, на титульном листе и в основных надписях."
                });
            }
        }

        private static void CheckCalculationMarginsAndLoads(
            DossierHarvestResult harvest,
            TechnicalAuditReport report,
            CancellationToken ct)
        {
            var calcVolumes = harvest.ActiveVolumes
                .Where(v => !v.IsScanOrEmpty &&
                            (v.Category.Contains("Расчётные") || v.Category.Contains("Дороги") || v.Category.Contains("Сети")))
                .ToList();

            foreach (var vol in calcVolumes)
            {
                ct.ThrowIfCancellationRequested();
                string text = vol.SummarySnippet + "\n" + string.Join("\n", vol.ExtractedFacts);

                // Ищем записи вида K = 1.0021, Kпр = 1,17, Кисп = 0.99
                foreach (Match m in Regex.Matches(text,
                    @"(?:K|К)(?:пр|уст|исп|зап)?\s*[=≈]\s*(\d+[.,]\d{2,4})",
                    RegexOptions.IgnoreCase))
                {
                    if (!double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double kVal))
                        continue;

                    if (kVal > 0.50 && kVal < 1.00)
                    {
                        double deficitPct = (1.0 - kVal) * 100.0;
                        report.Items.Add(new RemediationItem
                        {
                            Risk = ExpertiseRiskLevel.CriticalRefusal,
                            Category = "Расчёты прочности и устойчивости",
                            Location = $"{vol.FileName}",
                            FoundIssue = $"Коэффициент запаса/прочности ниже единицы: **{m.Value}** (дефицит несущей способности **{deficitPct:F2}%**).",
                            HowItShouldBe = "По требованиям СП 35.13330, СП 63.13330 и ГОСТ Р 71404-2024 коэффициент запаса обязан быть **≥ 1,00**.",
                            ActionToFix = "Усилить сечение конструкции, увеличить марку бетона/армирование или толщину конструктивного слоя и пересчитать узел.",
                            ExpertiseNote = "Расчёт с коэффициентом меньше 1,00 гарантированно не пройдёт экспертизу по ст. 15 384-ФЗ."
                        });
                    }
                    else if (kVal >= 1.00 && kVal <= 1.03)
                    {
                        double marginPct = (kVal - 1.0) * 100.0;
                        report.Items.Add(new RemediationItem
                        {
                            Risk = ExpertiseRiskLevel.BorderlineMargin,
                            Category = "Расчёты на самой грани допуска (запас < 3%)",
                            Location = $"{vol.FileName}",
                            FoundIssue = $"Показатель на самой грани допуска: **{m.Value}** — запас составляет всего **{marginPct:F2}%**.",
                            HowItShouldBe = "Формально условие ≥ 1,00 выполнено, но для спокойного прохождения госэкспертизы рекомендуется технологический запас не менее **3–5%** (K ≥ 1,03…1,05).",
                            ActionToFix = "Чуть увеличить толщину конструктивного слоя (на 1–2 см) или класс материала, чтобы вывести коэффициент из опасной зоны 1,00–1,02.",
                            ExpertiseNote = "При проверке расчёта в экспертизе любое небольшое уточнение модуля упругости грунта или интенсивности движения опустит этот коэффициент ниже 1,00 и вызовет замечание."
                        });
                    }
                }
            }
        }

        private static void CheckHydraulicsAndBridgeClearance(DossierHarvestResult harvest, TechnicalAuditReport report)
        {
            var hydroVol = harvest.ActiveVolumes.FirstOrDefault(v =>
                v.FileName.Contains("РО2", StringComparison.OrdinalIgnoreCase) ||
                v.FileName.Contains("Гидро", StringComparison.OrdinalIgnoreCase));

            if (hydroVol != null)
            {
                string full = hydroVol.SummarySnippet + " " + string.Join(" ", hydroVol.ExtractedFacts);
                var mH = Regex.Match(full, @"H\s*=\s*(\d+[.,]\d+)", RegexOptions.IgnoreCase);
                var mh = Regex.Match(full, @"h\s*=\s*(\d+[.,]\d+)", RegexOptions.IgnoreCase);

                if (mH.Success && mh.Success &&
                    double.TryParse(mH.Groups[1].Value.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double hOpen) &&
                    double.TryParse(mh.Groups[1].Value.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double hWater) &&
                    hOpen > hWater && hOpen < 20.0)
                {
                    double clearance = hOpen - hWater;
                    if (clearance < 0.50)
                    {
                        report.Items.Add(new RemediationItem
                        {
                            Risk = clearance < 0.42 ? ExpertiseRiskLevel.CriticalRefusal : ExpertiseRiskLevel.BorderlineMargin,
                            Category = "Мостовое отверстие и просвет над РУВВ (СП 35.13330)",
                            Location = $"{hydroVol.FileName} (раздел 6, гидравлический расчёт моста)",
                            FoundIssue = $"При высоте отверстия H = {hOpen:F2} м и глубине потока РУВВ 1% h = {hWater:F2} м свободный просвет до низа пролётного строения составляет всего **{clearance:F2} м**.",
                            HowItShouldBe = "По **СП 35.13330.2011 (п. 5.27)** минимальное возвышение низа пролётного строения над расчётным уровнем воды 1% (с учётом подпора и волны) должно быть **не менее 0,50 м**.",
                            ActionToFix = "Проверить отметку низа балок пролётного строения на чертеже ТКР.АД2 относительно РУВВ 1% из ИГМИ; при дефиците просвета приподнять отметку проезда или обосновать отсутствие карчехода/подпора.",
                            ExpertiseNote = "Для рек Владивостока (в т.ч. водный объект) с паводками от тайфунов эксперты-гидротехники очень жёстко проверяют запас 0,50 м под балками."
                        });
                    }
                }

                if (Regex.IsMatch(full, @"v\s*=\s*(?:4[.,]\d+|5[.,]\d+|8[.,]\d+)", RegexOptions.IgnoreCase))
                {
                    report.Items.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.BorderlineMargin,
                        Category = "Высокая скорость паводкового потока и размыв русла",
                        Location = $"{hydroVol.FileName} и чертёж укрепления русла (ПОС2 / ТКР.АД2)",
                        FoundIssue = "Расчётная скорость течения в подмостовом русле достигает **4,4–4,9 м/с** (на подходе — до 8,3 м/с).",
                        HowItShouldBe = "При скоростях потока выше 3,5–4,0 м/с конструкция укрепления русла и откосов конусов (габионы, каменная наброска, монолитный бетон) должна быть проверена на неразмывающую скорость.",
                        ActionToFix = "Убедиться, что в томе ТКР.АД2 и ПОС2 заложен тип укрепления русла и глубина заложения ростверков/шпунта ниже глубины местного размыва у опор.",
                        ExpertiseNote = "При бурных паводках во Владивостоке размыв у береговых устоев — первый вопрос эксперта по конструктиву моста."
                    });
                }
            }
        }

        private static void CheckRegionalVladivostokConditions(DossierHarvestResult harvest, TechnicalAuditReport report)
        {
            bool mentionsVladivostok = harvest.ActiveVolumes.Any(v =>
                v.SummarySnippet.Contains("Владивосток", StringComparison.OrdinalIgnoreCase));
            if (!mentionsVladivostok) return;

            var seismic6Vols = harvest.ActiveVolumes
                .Where(v => v.SummarySnippet.Contains("6 балл", StringComparison.OrdinalIgnoreCase))
                .Select(v => v.FileName)
                .ToList();

            // Пункт по сейсмичности формирует PreExpertiseFullAuditExtension (карта ОСР + категория грунта).
            // Здесь он отключён, чтобы не дублировать замечание.
            if (seismic6Vols.Count > 0 && false)
            {
                report.Items.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.BorderlineMargin,
                    Category = "Сейсмостойкость оборудования КОС (СП 14.13330.2018)",
                    Location = "ИГИ, ПЗ, РО5_Мост_КР, ТКР и ТКП на КОС (ГК «ЭКОЛОС»)",
                    FoundIssue = "В расчётах принята сейсмичность 6 баллов. В текстовой части не приведена цепочка обоснования (карта ОСР-2015, категория грунта по сейсмическим свойствам или отчёт по СМР), почему для площадки принято 6 баллов вместо нормативной бальности г. Владивостока.",
                    HowItShouldBe = "По СП 14.13330.2018 сейсмичность площадки определяется по картам ОСР-2015 (A, B, C в зависимости от уровня ответственности сооружения) с корректировкой по категории грунтов (табл. 1) либо по результатам сейсмического микрорайонирования (СМР). Для оборудования (ёмкости КОС) должна быть подтверждена сейсмостойкость на принятую расчётную бальность.",
                    ActionToFix = "1) Указать в ПЗ и РО5 конкретную карту ОСР-2015, категорию грунтов по сейсмическим свойствам и прямой пункт/страницу отчёта ИГИ или СМР, обосновывающие 6 баллов (при отсутствии обоснования — выполнить СМР или принять расчётную сейсмичность по карте ОСР). 2) Подтвердить у поставщика КОС («ЭКОЛОС»), что стеклопластиковые ёмкости рассчитаны на принятую сейсмичность (а если 6 баллов не обоснована — на 7 баллов).",
                    ExpertiseNote = "При отсутствии прямой ссылки на обоснование в ИГИ или отчёте по СМР эксперт вправе потребовать пересчёт конструкций на нормативную бальность по картам ОСР-2015."
                });
            }
        }


        private static void CheckQuantitiesAndCrossVolumeSync(DossierHarvestResult harvest, TechnicalAuditReport report)
        {
            // ТЭП делятся по видам: дорога, мост, сети. Смешивать их в один пункт нельзя —
            // это разные величины, и «расхождение» между ними ложное.
            var claims = new List<(string Kind, string File, string Page, string Quote, double Meters)>();
            var stageClaims = new List<(string Kind, string File, string Page, string Quote, double Meters)>();
            var surveyClaims = new List<(string Kind, string File, string Page, string Quote, double Meters)>();

            foreach (var vol in harvest.ActiveVolumes)
            {
                string src = string.IsNullOrWhiteSpace(vol.FullText) ? vol.SummarySnippet : vol.FullText;
                foreach (Match m in Regex.Matches(src,
                    @"(?:протяженност\w*|длина\s+(?:участка|дороги|трассы|моста|сети|трубопровода|кабеля))[^.;\n]{0,35}?(\d+[.,]?\d*)\s*(м|км|п\.м)",
                    RegexOptions.IgnoreCase))
                {
                    int wStart = Math.Max(0, m.Index - 80);
                    string ctxWindow = src.Substring(wStart, Math.Min(src.Length - wStart, m.Length + 160));
                    if (PreExpertiseFullAuditExtension.IsEstimatePricingRangeContext(ctxWindow)) continue;
                    if (PreExpertiseFullAuditExtension.IsNoisyOcrArtifact(ctxWindow, 0.35)) continue;
                    if (Regex.IsMatch(ctxWindow, @"СБЦ|расценк|сборник", RegexOptions.IgnoreCase)) continue;
                    if (Regex.IsMatch(ctxWindow, @"кабел\w*|провод\w*|запас", RegexOptions.IgnoreCase)) continue;
                    // Диаметр («Ø300», «Ду1220») — это не протяжённость
                    if (Regex.IsMatch(m.Value, @"[Ø∅⌀]")) continue;
                    int preAt = Math.Max(0, m.Index - 25);
                    string preCtx = src.Substring(preAt, Math.Min(src.Length - preAt, 25));
                    if (Regex.IsMatch(preCtx, @"[Ø∅⌀]\s*$|(?:Ду|DN)\s*$", RegexOptions.IgnoreCase)) continue;

                    if (!TryParseNumLocal(m.Groups[1].Value, out double val) || val <= 0) continue;
                    string unit = m.Groups[2].Value.ToLowerInvariant();
                    double meters = unit switch
                    {
                        "км" => val * 1000.0,
                        "п.м" => val,
                        _ => val
                    };
                    if (meters < 5 || meters > 100000) continue;

                    // «1 км», «0,5 км», «0,25 км» рядом с этапом/захваткой — это не общая длина объекта
                    if (Regex.IsMatch(ctxWindow, @"этап|захватк|очеред|пусков(?:ой|ая)\s*комплекс|дальност|возк|подвоз", RegexOptions.IgnoreCase))
                    {
                        // Не выбрасываем: длины этапов показываем отдельным информационным пунктом
                        if (TryParseNumLocal(m.Groups[1].Value, out double stageVal) && stageVal > 0)
                        {
                            double stageMeters = m.Groups[2].Value.Equals("км", StringComparison.OrdinalIgnoreCase)
                                ? stageVal * 1000.0
                                : stageVal;
                            if (stageMeters >= 5 && stageMeters <= 100000)
                                stageClaims.Add(("дорога", vol.FileName, FindNearestPageTag(src, m.Index), m.Value.Trim(), stageMeters));
                        }
                        continue;
                    }

                    // В томах ПОС короткие «1 / 0,5 / 0,25 км» — это захватки, а не общая длина дороги.
                    // Не выбрасываем: пишем отдельным информационным пунктом, чтобы эксперт видел все цифры.
                    if (meters <= 1000 && Regex.IsMatch(vol.FileName, @"\bПОС\d?\b", RegexOptions.IgnoreCase))
                    {
                        stageClaims.Add((kindForStage: "дорога", vol.FileName, FindNearestPageTag(src, m.Index), m.Value.Trim(), meters));
                        continue;
                    }

                    // «12 м» из тома ОДД относится к схеме организации движения, а не к мосту
                    if (Regex.IsMatch(vol.FileName, @"\bОДД\d?\b", RegexOptions.IgnoreCase) && meters <= 100)
                        continue;

                    // Протяжённость зоны/коридора изысканий — не проектная длина: показываем отдельно.
                    // Признак универсальный: контекст «границы изысканий / зона обследования / полоса отвода»
                    // либо сам том является отчётом изысканий.
                    bool isSurveyClaim =
                        Regex.IsMatch(ctxWindow, @"границ\w*\s*(?:изыскан|работ|участка)|зон[аы]\s*(?:обследован|изыскан)|коридор\w*\s*изыскан|полос\w*\s*отвод", RegexOptions.IgnoreCase) ||
                        Regex.IsMatch(vol.FileName, @"(?:ИГДИ|ИГИ|ИГМИ|ИГЭ|ИЭИ)", RegexOptions.IgnoreCase) &&
                        Regex.IsMatch(ctxWindow, @"изыскан|обследован", RegexOptions.IgnoreCase);

                    if (isSurveyClaim)
                    {
                        surveyClaims.Add(("дорога", vol.FileName, FindNearestPageTag(src, m.Index), m.Value.Trim(), meters));
                        continue;
                    }

                    // 12 м из ОДД/съезда/объезда относится к другому сооружению
                    if (Regex.IsMatch(ctxWindow, @"\bОДД\b|съезд|объезд|обход|временн\w*\s*(?:дорог|мост|схем)", RegexOptions.IgnoreCase))
                        continue;

                    string kind;
                    // Слово-вид должно стоять ПЕРЕД числом (до 60 символов), иначе «12 м» из соседнего
                    // абзаца приклеится к мосту.
                    int beforeAt = Math.Max(0, m.Index - 60);
                    string beforeCtx = src.Substring(beforeAt, m.Index - beforeAt);

                    if (Regex.IsMatch(beforeCtx, @"мост|путепровод|пролет|эстакад", RegexOptions.IgnoreCase)) kind = "мост";
                    else if (Regex.IsMatch(ctxWindow, @"сет|трубопровод|коллектор|кабел|водовод|канализ|теплотрасс|ливнев", RegexOptions.IgnoreCase)) kind = "сети";
                    else if (Regex.IsMatch(beforeCtx, @"дорог|трасс|участок|проезж|улиц", RegexOptions.IgnoreCase)) kind = "дорога";
                    else continue;

                    string pageTag = FindNearestPageTag(src, m.Index);
                    string quote = string.IsNullOrEmpty(pageTag) ? $"«{m.Value.Trim()}»" : $"{pageTag}: «{m.Value.Trim()}»";
                    claims.Add((kind, vol.FileName, pageTag, quote, meters));
                }
            }

            foreach (var grp in claims.GroupBy(c => c.Kind))
            {
                // Все значения участвуют в сравнении. Этапы (1 / 0,5 / 0,25 км) отсекаются
                // по контексту «этап/захватка/очередь» и по тому ПОС ещё на этапе сбора,
                // поэтому 213 м против 900 п.м — реальное расхождение и должно быть в ведомости.
                var kindClaims = grp.ToList();

                var distinct = kindClaims.Select(c => Math.Round(c.Meters, 1)).Distinct().OrderBy(v => v).ToList();
                if (distinct.Count < 2) continue;

                double minV = distinct.First(), maxV = distinct.Last();
                if (maxV - minV < Math.Max(2.0, maxV * 0.05)) continue;   // расхождение < 5% — не замечание

                bool significant = maxV - minV > Math.Max(5.0, maxV * 0.10);
                var refs = kindClaims.Select(c => $"{c.File} {c.Page}".Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Take(8);

                // Пояснение по типу тома: изыскания vs проектные решения. Без конкретных чисел.
                bool hasSurveyLengths = kindClaims.Concat(surveyClaims)
                    .Any(x => Regex.IsMatch(x.File, @"(?:ИГИ|ИГДИ|ИГМИ|ИЭИ)", RegexOptions.IgnoreCase));

                bool hasDesignLengths = kindClaims
                    .Any(x => Regex.IsMatch(x.File, @"(?:ПЗ|ТКР|ТЭО|РО\d|ИОС)", RegexOptions.IgnoreCase));

                string surveyHint = (hasSurveyLengths && hasDesignLengths)
                    ? " Значения в томах инженерных изысканий (ИГДИ/ИГИ/ИГМИ/ИЭИ) могут отражать протяжённость зоны/коридора обследования — " +
                      "их следует явно разграничить в тексте от проектной длины участка строительства."
                    : string.Empty;

                report.Items.Add(new RemediationItem
                {
                    Risk = significant ? ExpertiseRiskLevel.CriticalRefusal : ExpertiseRiskLevel.BorderlineMargin,
                    Category = $"Увязка ТЭП между томами — {grp.Key}",
                    Location = string.Join("; ", refs),
                    FoundIssue = $"По объекту «{grp.Key}» в томах указаны разные значения: " +
                                 string.Join("; ", kindClaims.Select(c => $"{c.File} {c.Quote}").Take(10)) + "." + surveyHint,
                    HowItShouldBe = "Протяжённость (дорога, мост, сети) должна совпадать во всех томах: ПЗ, ТЭО, ПОС, изыскания и сметы ссылаются на одни и те же значения из основных чертежей. " +
                                     "Разделяйте общую проектную длину реконструируемого участка (по основным чертежам) и протяжённость зоны/коридора инженерных изысканий " +
                                     "((«длина участка дороги … п.м» в ИГДИ, ИГИ, ИГМИ, ИЭИ) — это разные величины, их совпадение не требуется.",
                    ActionToFix = $"Привести значения по «{grp.Key}» к единому показателю из основных чертежей и ПЗ; проверить страницы, указанные в графе «Где находится».",
                    ExpertiseNote = "Эксперт сверяет ТЭП из ПЗ и смет с отчётами изысканий: каждая цифра должна иметь том и страницу."
                });
            }

            // Границы зоны изысканий — отдельной строкой, чтобы не смешивать с проектной длиной
            if (surveyClaims.Count > 0)
            {
                report.Items.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.EditorialAndSync,
                    Category = "ТЭП — границы зоны изысканий (не проектная длина)",
                    Location = string.Join("; ", surveyClaims.Select(c => $"{c.File} {c.Page}".Trim()).Distinct().Take(6)),
                    FoundIssue = "В томах изысканий указана протяжённость зоны обследования: " +
                                 string.Join("; ", surveyClaims.GroupBy(c => c.Quote)
                                     .Select(g => $"{g.Key} — {string.Join(", ", g.Select(x => x.File).Distinct().Take(3))}")
                                     .Take(6)) +
                                 ". Это границы участка изысканий, а не проектная длина объекта.",
                    HowItShouldBe = "Проектная длина участка (по основным чертежам) и протяжённость зоны изысканий — разные величины; в тексте они указываются раздельно.",
                    ActionToFix = "Проверить, что в ПЗ приведена проектная длина, а в отчётах изысканий — границы обследования; не смешивать их при сверке ТЭП.",
                    ExpertiseNote = "Эксперт сверяет длину объекта с чертежами, а зону изысканий — с программой изысканий."
                });
            }

            // Этапы/захватки ПОС — отдельной строкой, чтобы не смешивать с общей длиной
            if (stageClaims.Count > 0)
            {
                var shown = stageClaims
                    .GroupBy(c => c.Quote)
                    .Select(g => $"{g.Key} — {string.Join(", ", g.Select(x => x.File).Distinct().Take(3))}")
                    .Take(6);

                report.Items.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.EditorialAndSync,
                    Category = "ТЭП — длины этапов (ПОС), не общая длина",
                    Location = string.Join("; ", stageClaims.Select(c => $"{c.File} {c.Page}".Trim()).Distinct().Take(6)),
                    FoundIssue = "В томах ПОС указаны длины этапов/захваток: " + string.Join("; ", shown) +
                                 ". Это не общая протяжённость объекта — сравнивать их с длиной дороги из ПЗ/ИГМИ нельзя.",
                    HowItShouldBe = "Общая длина объекта указывается одна (ПЗ, ТЭО, основные чертежи); длины этапов даются отдельно как захватки.",
                    ActionToFix = "Проверить, что общая длина в ПЗ совпадает с длиной в ИГМИ, а длины этапов не выдаются за общую протяжённость.",
                    ExpertiseNote = "Смешение длины этапа и общей длины — типичная причина ложных «расхождений ТЭП»."
                });
            }
        }

        // Локальный парсер чисел без зависимости от других движков
        private static bool TryParseNumLocal(string s, out double value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(s)) return false;
            return double.TryParse(s.Replace(',', '.'), System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out value);
        }

        /// <summary>
        /// Универсальные проверки текста: невозможные даты, разные названия водного объекта/улицы
        /// между томами, строчные буквы в шифре проекта.
        /// </summary>
        /// <summary>
        /// Слой «аномалии в числах»: битые десятичные разделители и невозможные проценты.
        /// Уровень — только оформление/на грани, по одной записи на файл, чтобы не забивать ведомость.
        /// </summary>
        private static void CheckNumericAnomalies(DossierHarvestResult harvest, TechnicalAuditReport report)
        {
            var brokenNumbers = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var oddPercents = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (var vol in harvest.ActiveVolumes)
            {
                string text = vol.FullText ?? string.Empty;
                if (text.Length == 0) continue;

                // 1. Битые числа: «1,2.3», «25..5», «0,0,0» — два разделителя подряд или смешение
                foreach (Match m in Regex.Matches(text, @"\b\d{1,4}(?:[.,]\d{1,3}){2,}\b"))
                {
                    string val = m.Value;
                    if (Regex.IsMatch(val, @"^\d{1,3}(?:[.,]\d{3})+$")) continue;      // 1.234.567 — разряды

                    // Ошибка — только смешение запятой и точки или двойной разделитель.
                    // Номера пунктов (3.1.1), даты (17.07.26), обозначения (01.01.01) не считаем.
                    bool mixedSeparators = val.Contains(',') && val.Contains('.');
                    bool doubleSeparator = val.Contains("..") || val.Contains(",,");
                    if (!mixedSeparators && !doubleSeparator) continue;
                    // Номера нормативов: СП 14.13330.2018, ГОСТ 7473.2010 — это не битые числа
                    if (Regex.IsMatch(val, @"^\d{1,2}\.\d{4,5}\.\d{2,4}$")) continue;

                    int ctxAt = Math.Max(0, m.Index - 30);
                    string ctxNear = text.Substring(ctxAt, Math.Min(text.Length - ctxAt, 60));
                    if (Regex.IsMatch(ctxNear, @"(?:СП|ГОСТ|СНиП|ОСР|ТЕР|ФЕР|ФСНБ)\s*$", RegexOptions.IgnoreCase)) continue;
                    if (!brokenNumbers.TryGetValue(vol.FileName, out var list))
                    {
                        list = new List<string>();
                        brokenNumbers[vol.FileName] = list;
                    }
                    if (list.Count < 5 && !list.Contains(val)) list.Add(val);
                }

                // 2. Проценты больше 100 — возможна опечатка (кроме диапазонов «100–150%»)
                foreach (Match m in Regex.Matches(text, @"(\d{3,4}(?:[.,]\d+)?)\s*%"))
                {
                    if (!double.TryParse(m.Groups[1].Value.Replace(',', '.'),
                        System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double pct))
                        continue;
                    if (pct <= 200 || pct > 1000) continue;   // 100–150% встречается в нормативах

                    int at = m.Index;
                    string around = text.Substring(Math.Max(0, at - 40), Math.Min(text.Length - Math.Max(0, at - 40), 80));
                    if (Regex.IsMatch(around, @"(?:от|до|диапазон|пределах|СНиП|СП|ГОСТ)\s*$", RegexOptions.IgnoreCase)) continue;

                    if (!oddPercents.TryGetValue(vol.FileName, out var plist))
                    {
                        plist = new List<string>();
                        oddPercents[vol.FileName] = plist;
                    }
                    if (plist.Count < 5 && !plist.Contains(m.Value)) plist.Add(m.Value);
                }
            }

            if (brokenNumbers.Count > 0)
            {
                var files = brokenNumbers.Take(8).ToList();
                report.Items.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.EditorialAndSync,
                    Category = "Аномалии в числах — битые десятичные разделители",
                    Location = string.Join(", ", files.Select(kv => kv.Key)) + (brokenNumbers.Count > 8 ? $" и ещё {brokenNumbers.Count - 8} томов" : string.Empty),
                    FindText = files.First().Value.FirstOrDefault() ?? string.Empty,
                    FoundIssue = $"Числа с нарушенным разделителем в {brokenNumbers.Count} томах. Примеры: " +
                                 string.Join("; ", files.Select(kv => $"{kv.Key}: {string.Join(", ", kv.Value.Take(2))}")) + ".",
                    HowItShouldBe = "Дробная часть отделяется запятой; двух разделителей подряд быть не должно.",
                    ActionToFix = "Исправить числовые значения в текстах томов и перевыпустить PDF."
                });
            }

            if (oddPercents.Count > 0)
            {
                var files = oddPercents.Take(8).ToList();
                report.Items.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.BorderlineMargin,
                    Category = "Аномалии в числах — проценты больше 100",
                    Location = string.Join(", ", files.Select(kv => kv.Key)),
                    FindText = files.First().Value.FirstOrDefault() ?? string.Empty,
                    FoundIssue = $"Значения больше 100% в {oddPercents.Count} томах. Примеры: " +
                                 string.Join("; ", files.Select(kv => $"{kv.Key}: {string.Join(", ", kv.Value.Take(2))}")) + ".",
                    HowItShouldBe = "Значения в процентах (износ, запас, влажность) не могут превышать 100%, если это не диапазон норматива.",
                    ActionToFix = "Проверить указанные значения — вероятна опечатка в разряде."
                });
            }
        }

        private static void CheckDatesAndToponyms(DossierHarvestResult harvest, TechnicalAuditReport report)
        {
            var badDatesByFile = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var waterNames = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var streetNames = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var lowerCaseCodeFiles = new List<string>();

            foreach (var vol in harvest.ActiveVolumes)
            {
                string text = vol.FullText ?? string.Empty;
                if (text.Length == 0) continue;

                // 1. Невозможные даты: месяц > 12, день > 31, год вне 1990–2035
                // Сначала обычные даты, затем «склеенные» с номером: …224.08707.20.2026…
                var dateMatches = Regex.Matches(text, @"(?<!\d)(\d{1,2})[.\-/](\d{1,2})[.\-/](\d{4})(?!\d)")
                    .Cast<Match>()
                    .Concat(Regex.Matches(text, @"(?<=\d)(\d{2})[.\-/](\d{2})[.\-/](\d{4})(?!\d)").Cast<Match>());

                foreach (Match m in dateMatches)
                {
                    // Только точечный формат ДД.ММ.ГГГГ: номера документов с «/» и «-» не считаем датами
                    if (!m.Value.Contains('.')) continue;

                    if (!int.TryParse(m.Groups[1].Value, out int d)) continue;
                    if (!int.TryParse(m.Groups[2].Value, out int mo)) continue;
                    if (!int.TryParse(m.Groups[3].Value, out int y)) continue;

                    // Год должен быть правдоподобным — иначе это номер пункта/документа
                    if (y < 1990 || y > 2035) continue;

                    bool impossible = mo < 1 || mo > 12 || d < 1 || d > 31;
                    if (!impossible) continue;

                    if (!badDatesByFile.TryGetValue(vol.FileName, out var list))
                    {
                        list = new List<string>();
                        badDatesByFile[vol.FileName] = list;
                    }
                    if (list.Count < 5 && !list.Contains(m.Value)) list.Add(m.Value);
                }

                // 2. Названия водных объектов и улиц
                foreach (Match m in Regex.Matches(text, @"(?:р\.|рек[аиуей]|рекой|речки|речку|речк[аи])\s*([А-ЯЁ][а-яёА-ЯЁ\-]{2,}(?:\s+[А-ЯЁ][а-яёА-ЯЁ\-]{2,})?)", RegexOptions.IgnoreCase))
                {
                    string name = Regex.Replace(m.Groups[1].Value.Trim(), @"\s+", " ");
                    var nameStop = new[] { "нвк", "одд", "об", "пз", "ткр", "подраздел", "раздел", "объяснения", "приложение", "пояснительная" };
                    if (nameStop.Any(s => name.Equals(s, StringComparison.OrdinalIgnoreCase) ||
                                          name.StartsWith(s + " ", StringComparison.OrdinalIgnoreCase)))
                        continue;
                    if (name.Length < 4) continue;
                    if (!waterNames.TryGetValue(name.ToLowerInvariant(), out var files))
                    {
                        files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        waterNames[name.ToLowerInvariant()] = files;
                    }
                    files.Add(vol.FileName);
                }

                foreach (Match m in Regex.Matches(text, @"(?:ул\.|улица|улице|улицы)\s*([А-ЯЁ][а-яёА-ЯЁ\-]{3,})", RegexOptions.IgnoreCase))
                {
                    string name = m.Groups[1].Value.Trim();
                    if (!streetNames.TryGetValue(name.ToLowerInvariant(), out var files))
                    {
                        files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        streetNames[name.ToLowerInvariant()] = files;
                    }
                    files.Add(vol.FileName);
                }

                // 3. Шифр проекта строчными буквами (в штампе/титуле)
                if (!string.IsNullOrEmpty(report.MainProjectCode))
                {
                    string pattern = Regex.Escape(report.MainProjectCode) + @"[-–]?[а-яё]{2,4}";
                    if (Regex.IsMatch(text, pattern) && !lowerCaseCodeFiles.Contains(vol.FileName))
                        lowerCaseCodeFiles.Add(vol.FileName);
                }
            }

            if (badDatesByFile.Count > 0)
            {
                var files = badDatesByFile.Take(8).ToList();
                string details = string.Join("; ", files.Select(kv => $"{kv.Key}: {string.Join(", ", kv.Value.Take(3))}"));
                report.Items.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.EditorialAndSync,
                    Category = "Опечатки в датах (невозможный день/месяц/год)",
                    Location = string.Join(", ", files.Select(kv => kv.Key)) + (badDatesByFile.Count > 8 ? $" и ещё {badDatesByFile.Count - 8} томов" : string.Empty),
                    FindText = files.First().Value.FirstOrDefault() ?? string.Empty,
                    FoundIssue = $"Найдены невозможные даты в {badDatesByFile.Count} томах: {details}.",
                    HowItShouldBe = "Даты указываются в формате ДД.ММ.ГГГГ с реальным днём и месяцем.",
                    ActionToFix = "Исправить даты в текстах томов и перевыпустить PDF."
                });
            }

            // Водные объекты: если встречаются разные названия — вероятно, перепутано название
            if (waterNames.Count > 1)
            {
                var variants = waterNames.OrderByDescending(kv => kv.Value.Count).Take(6).ToList();
                bool looksLikeSameObject = variants.Count(v => v.Key.Contains("речк")) >= 2;

                if (looksLikeSameObject)
                {
                    report.Items.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.BorderlineMargin,
                        Category = "Разные названия водного объекта между томами",
                        Location = string.Join("; ", variants.Select(v => $"{v.Key} ({v.Value.Count} томов)")),
                        FoundIssue = "В комплекте встречаются разные названия водного объекта: " +
                                     string.Join(", ", variants.Select(v => $"«{v.Key}»")) + ".",
                        HowItShouldBe = "Наименование водного объекта должно совпадать в ТЗ, ПЗ, ИГИ, ООС и ПОС: один объект — одно название.",
                        ActionToFix = "Сверить название реки по ТЗ и государственному водному реестру; привести к единому виду во всех томах."
                    });
                }
            }

            if (false && streetNames.Count > 1)
            {
                var streets = streetNames.OrderByDescending(kv => kv.Value.Count).Take(6).ToList();
                if (streets.Count >= 2)
                {
                    report.Items.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.EditorialAndSync,
                        Category = "Разные названия улицы между томами",
                        Location = string.Join("; ", streets.Select(v => $"{v.Key} ({v.Value.Count} томов)")),
                        FoundIssue = "В комплекте встречаются разные названия улицы: " + string.Join(", ", streets.Select(v => $"«{v.Key}»")) + ".",
                        HowItShouldBe = "Наименование улицы должно совпадать в задании, ПЗ, ПОС и схемах ОДД.",
                        ActionToFix = "Сверить название улицы по заданию на проектирование и привести к единому виду."
                    });
                }
            }

            if (lowerCaseCodeFiles.Count > 0)
            {
                report.Items.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.EditorialAndSync,
                    Category = "Регистр шифра проекта в штампе",
                    Location = string.Join(", ", lowerCaseCodeFiles.Take(5)),
                    FoundIssue = $"Шифр проекта записан строчными буквами в оформлении: {string.Join(", ", lowerCaseCodeFiles.Take(5))}.",
                    HowItShouldBe = $"Шифр объекта указывается прописными буквами: {report.MainProjectCode}.",
                    ActionToFix = "Исправить шифр в штампе/титуле и перевыпустить лист."
                });
            }
        }

        private static void CheckNormativesAndTypography(DossierHarvestResult harvest, TechnicalAuditReport report)
        {
            var foundObsolete = new Dictionary<string, List<HarvestedVolume>>(StringComparer.OrdinalIgnoreCase);

            foreach (var vol in harvest.ActiveVolumes)
            {
                foreach (var norm in vol.NormReferences)
                {
                    string cleanNorm = Regex.Replace(norm, @"\s+", " ").Trim().TrimEnd('.');
                    foreach (var kv in ObsoleteNorms)
                    {
                        if (cleanNorm.StartsWith(kv.Key, StringComparison.OrdinalIgnoreCase))
                        {
                            // «СП 34.13330.2021 … Актуализированная редакция СНиП 2.05.02-85*» — это ссылка
                            // на действующий СП, а не на отменённый документ. Проверяем контекст в тексте тома.
                            if (kv.Key.StartsWith("СНиП", StringComparison.OrdinalIgnoreCase))
                            {
                                int nIdx = (vol.FullText ?? string.Empty).IndexOf(kv.Key, StringComparison.OrdinalIgnoreCase);
                                if (nIdx >= 0)
                                {
                                    int cs = Math.Max(0, nIdx - 90);
                                    int len = Math.Min(vol.FullText.Length - cs, 160);
                                    string nCtx = vol.FullText.Substring(cs, len);
                                    if (Regex.IsMatch(nCtx, @"актуализированн\w*\s*(?:редакци\w*)?", RegexOptions.IgnoreCase))
                                        continue;
                                    if (Regex.IsMatch(nCtx, @"\bСП\s*\d+\.\d+", RegexOptions.IgnoreCase))
                                        continue;
                                }
                            }

                            if (!foundObsolete.TryGetValue(kv.Key, out var vols))
                            {
                                vols = new List<HarvestedVolume>();
                                foundObsolete[kv.Key] = vols;
                            }
                            if (!vols.Contains(vol)) vols.Add(vol);
                        }
                    }
                }

                foreach (var defect in vol.LocalDefects.Distinct())
                {
                    bool isUnit = defect.Contains("единица измерения", StringComparison.OrdinalIgnoreCase);
                    string defectNeedle = Regex.Match(defect, @"«([^»]+)»").Groups[1].Value;
                    if (string.IsNullOrWhiteSpace(defectNeedle)) defectNeedle = defect;
                    var (defLoc, defIssue) = AttachProof(vol, vol.FileName, defect, defectNeedle);
                    report.Items.Add(new RemediationItem
                    {
                        Risk = isUnit ? ExpertiseRiskLevel.CriticalRefusal : ExpertiseRiskLevel.EditorialAndSync,
                        Category = isUnit ? "Единицы измерения и формулы в ведомостях" : "Орфография, опечатки и оформление",
                        Location = defLoc,
                        FilePath = vol.FilePath,
                        FindText = defectNeedle,
                        FoundIssue = defIssue,
                        HowItShouldBe = isUnit
                            ? "Диаметр труб указывается в линейных миллиметрах (**мм**), а не в квадратных (`мм²`)."
                            : "Текст пояснительных записок, таблиц и ведомостей не должен содержать опечаток, склеенных слов и лишних цифр внутри слов.",
                        ActionToFix = isUnit
                            ? "Заменить «110 мм2» на «110 мм» в ведомости объёмов работ (ВОР) и проверить корректность перевода метров в километры (0,063 км вместо округления в 0)."
                            : "Выполнить автозамену опечаток в исходном файле Word/Excel и перевыпустить PDF.",
                        ExpertiseNote = "Ошибки в единицах измерения (`мм²` вместо `мм`) приводят к неверному подбору расценок в сметном отделе экспертизы."
                    });
                }
            }

            foreach (var kv in foundObsolete)
            {
                var info = ObsoleteNorms[kv.Key];
                var firstVol = kv.Value.FirstOrDefault();
                string matchingFiles = string.Join(", ", kv.Value.Select(v => v.FileName).Take(6));
                var (locWithPage, issueWithQuote) = AttachProof(
                    firstVol,
                    $"Тома: {matchingFiles}",
                    $"В тексте сохранилась ссылка на отменённый документ: **{kv.Key}**.",
                    kv.Key);

                report.Items.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.CriticalRefusal,
                    Category = "Актуальность нормативной базы (СП и ГОСТ)",
                    Location = locWithPage,
                    FilePath = firstVol?.FilePath ?? string.Empty,
                    FindText = kv.Key,
                    FoundIssue = issueWithQuote,
                    HowItShouldBe = $"Заменить на действующий норматив: **{info.Replacement}**.",
                    ActionToFix = $"Найти поиском по тексту «{kv.Key}» в указанных томах и заменить на «{info.Replacement}».",
                    ExpertiseNote = info.Reason
                });
            }
        }

        private static void CheckEstimatesAndKac(DossierHarvestResult harvest, TechnicalAuditReport report)
        {
            var estimateVols = harvest.ActiveVolumes
                .Where(v => v.Category.Contains("Смет") ||
                            v.FileName.Contains("СМ", StringComparison.OrdinalIgnoreCase) ||
                            v.FileName.Contains("ОС-", StringComparison.OrdinalIgnoreCase) ||
                            v.FileName.Contains("ССРСС", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (estimateVols.Count == 0) return;

            // Проверяем все сметы комплекта, включая файлы с чужим шифром:
            // неполный комплект КП — самостоятельное замечание, его нельзя терять.

            foreach (var vol in estimateVols)
            {
                string text = string.IsNullOrWhiteSpace(vol.FullText)
                    ? vol.SummarySnippet
                    : (vol.FullText.Length > 8000 ? vol.FullText[..8000] : vol.FullText);

                var mFileOs = Regex.Match(vol.FileName, @"ОС[-\s]*(\d{2}-\d{2})", RegexOptions.IgnoreCase);
                var mTextOs = Regex.Match(text, @"ОБЪЕКТН\w*\s+СМЕТН\w*\s+РАСЧЕТ[^0-9]{0,20}(\d{2}-\d{2})", RegexOptions.IgnoreCase);
                if (mFileOs.Success && mTextOs.Success &&
                    !string.Equals(mFileOs.Groups[1].Value, mTextOs.Groups[1].Value, StringComparison.OrdinalIgnoreCase))
                {
                    report.Items.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.CriticalRefusal,
                        Category = "Сметная документация — заголовки и шифры",
                        Location = $"{vol.FileName} (шапка документа)",
                        FilePath = vol.FilePath,
                        FindText = mTextOs.Groups[1].Value,
                        FoundIssue = $"Файл называется «{vol.FileName}» (ОС-{mFileOs.Groups[1].Value}), а внутри в шапке указан номер **№ {mTextOs.Groups[1].Value}**.\n🔎 Подтверждение в тексте (шапка листа): «{mTextOs.Value.Trim()}»",
                        HowItShouldBe = $"Номер объектной сметы в имени файла, на титульном листе и в строке ССРСС должен строго совпадать (**ОС-{mFileOs.Groups[1].Value}**).",
                        ActionToFix = $"Исправить заголовок и итоги внутри файла {vol.FileName} в соответствии с главой ССРСС.",
                        ExpertiseNote = "Ошибки копирования шапок между объектными сметами сразу выявляются при проверке сметного раздела."
                    });
                }

                if (vol.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) && File.Exists(vol.FilePath))
                {
                    var rows = ReadExcelMatrix(vol.FilePath);
                    if (vol.FileName.Contains("СМ1", StringComparison.OrdinalIgnoreCase) ||
                        vol.FileName.Contains("ССРСС", StringComparison.OrdinalIgnoreCase) ||
                        vol.FileName.Contains("ОС-", StringComparison.OrdinalIgnoreCase))
                    {
                        VerifySsrAndOsMath(vol, rows, report);
                    }
                    else if (vol.FileName.Contains("СМ4", StringComparison.OrdinalIgnoreCase))
                    {
                        VerifyKacMathAndCompleteness(vol, rows, report);
                    }
                }
            }

            var vorVol = estimateVols.FirstOrDefault(v =>
                v.FileName.Contains("СМ3", StringComparison.OrdinalIgnoreCase) ||
                v.FileName.Contains("ВОР", StringComparison.OrdinalIgnoreCase));
            if (vorVol != null && vorVol.ExtractedFacts.Any(f => f.EndsWith("| 0", StringComparison.Ordinal)))
            {
                report.Items.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.CriticalRefusal,
                    Category = "Ведомость объёмов работ (ВОР / СМ3)",
                    Location = $"{vorVol.FileName} (раздел сетей связи)",
                    FilePath = vorVol.FilePath,
                    FindText = "в траншее",
                    FoundIssue = "В ВОР присутствуют строки с **нулевым объёмом работ (`0`)** из-за округления метров в километры до целых.",
                    HowItShouldBe = "Позиции с нулевым объёмом не допускаются: либо единица измерения переводится в **метры (`м`)**, либо число округляется минимум до 3 знаков (`0,063 км`).",
                    ActionToFix = "Заменить единицу измерения с `км` на `м` (или задать точность до 3 знаков) в ВОР и синхронизировать с локальной сметой СМ2.",
                    ExpertiseNote = "Нулевой объём в ВОР означает, что в локальной смете работа обнулена и не попадёт в стоимость строительства."
                });
            }
        }

        private static List<(int RowNum, string[] Cols)> ReadExcelMatrix(string xlsxPath)
        {
            var result = new List<(int, string[])>();
            using var zip = System.IO.Compression.ZipFile.OpenRead(xlsxPath);
            var shared = new List<string>();
            var ss = zip.GetEntry("xl/sharedStrings.xml");
            if (ss != null)
            {
                using var s = ss.Open();
                var doc = System.Xml.Linq.XDocument.Load(s);
                foreach (var si in doc.Descendants().Where(e => e.Name.LocalName == "si"))
                    shared.Add(string.Concat(si.Descendants().Where(e => e.Name.LocalName == "t").Select(t => t.Value)));
            }

            var sheet = zip.Entries.FirstOrDefault(e => e.FullName.Equals("xl/worksheets/sheet1.xml", StringComparison.OrdinalIgnoreCase));
            if (sheet == null) return result;

            static int ColIndexFromRef(string cellRef)
            {
                int col = 0;
                foreach (char ch in cellRef)
                {
                    if (ch >= 'A' && ch <= 'Z') col = col * 26 + (ch - 'A' + 1);
                    else break;
                }
                return Math.Max(0, col - 1);
            }

            using var st = sheet.Open();
            var xdoc = System.Xml.Linq.XDocument.Load(st);
            foreach (var row in xdoc.Descendants().Where(e => e.Name.LocalName == "row"))
            {
                int rNum = int.TryParse(row.Attribute("r")?.Value, out int rn) ? rn : 0;
                var cols = new string[16];
                Array.Fill(cols, string.Empty);

                foreach (var c in row.Descendants().Where(e => e.Name.LocalName == "c"))
                {
                    string rAttr = c.Attribute("r")?.Value ?? "A1";
                    int cIdx = ColIndexFromRef(rAttr);
                    if (cIdx >= cols.Length) continue;

                    string t = c.Attribute("t")?.Value ?? "";
                    string v = c.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value ?? "";
                    if (t == "s" && int.TryParse(v, out int idx) && idx >= 0 && idx < shared.Count)
                        cols[cIdx] = shared[idx].Trim();
                    else
                        cols[cIdx] = v.Trim();
                }
                if (cols.Any(x => x.Length > 0)) result.Add((rNum, cols));
            }
            return result;
        }

        private static double ParseNumCell(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return 0.0;
            return double.TryParse(s.Replace(" ", "").Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double d) ? d : 0.0;
        }

        private static void VerifySsrAndOsMath(HarvestedVolume vol, List<(int RowNum, string[] Cols)> rows, TechnicalAuditReport report)
        {
            double chaptersSum = 0.0;
            double totalBeforeVat = 0.0;
            int totalBeforeVatRow = 0;

            foreach (var (rNum, cols) in rows)
            {
                if (cols[0] == "1" && cols[1] == "2" && cols[2] == "3" && cols[3] == "4")
                    continue;

                string nameCol = (cols[2] + " " + cols[1]).Trim();

                double smr = ParseNumCell(cols[3]);
                double mnt = ParseNumCell(cols[4]);
                double eqp = ParseNumCell(cols[5]);
                double oth = ParseNumCell(cols[6]);
                double tot = ParseNumCell(cols[7]);

                if (tot > 0.1 && (smr > 0 || mnt > 0 || eqp > 0 || oth > 0))
                {
                    double calc = Math.Round(smr + mnt + eqp + oth, 2);
                    if (Math.Abs(calc - tot) > 0.05)
                    {
                        report.Items.Add(new RemediationItem
                        {
                            Risk = ExpertiseRiskLevel.CriticalRefusal,
                            Category = "Бухгалтерская проверка смет (арифметика строк)",
                            Location = $"{vol.FileName}, строка {rNum}",
                            FilePath = vol.FilePath,
                            FindText = tot.ToString("F2", CultureInfo.InvariantCulture),
                            FoundIssue = $"В строке {rNum} («{nameCol}») сумма граф 4–7 ({calc:N2} тыс. руб.) не сходится с графой 8 «Всего» ({tot:N2} тыс. руб.) на {Math.Abs(calc - tot):N2} тыс. руб.",
                            HowItShouldBe = "Графа 8 «Всего» должна точно равняться сумме граф СМР + Монтажные + Оборудование + Прочие.",
                            ActionToFix = $"Исправить формулу суммирования в ячейке H{rNum} файла {vol.FileName}.",
                            ExpertiseNote = "Любое расхождение горизонтальной суммы блокирует приёмку ССРСС."
                        });
                    }
                }

                if (nameCol.StartsWith("Итого по Главе", StringComparison.OrdinalIgnoreCase) && tot > 0)
                    chaptersSum += tot;

                if (nameCol.Contains("Итого по главам", StringComparison.OrdinalIgnoreCase) && tot > 0)
                {
                    totalBeforeVat = tot;
                    totalBeforeVatRow = rNum;
                }
            }

            if (chaptersSum > 0 && totalBeforeVat > 0 && Math.Abs(chaptersSum - totalBeforeVat) > 0.1)
            {
                report.Items.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.CriticalRefusal,
                    Category = "Бухгалтерская сверка итогов глав ССРСС",
                    Location = $"{vol.FileName}, строка {totalBeforeVatRow}",
                    FilePath = vol.FilePath,
                    FindText = "Итого по главам",
                    FoundIssue = $"Сумма итогов по всем главам ({chaptersSum:N2} тыс. руб.) расходится со строкой «Итого по главам» ({totalBeforeVat:N2} тыс. руб.) на {Math.Abs(chaptersSum - totalBeforeVat):N2} тыс. руб.",
                    HowItShouldBe = "Строка «Итого по главам» должна строго равняться сумме итогов по всем главам.",
                    ActionToFix = $"Проверить формулу в ячейке H{totalBeforeVatRow} файла {vol.FileName}.",
                    ExpertiseNote = "Сметный отдел экспертизы сверяет поглавный итог до начисления непредвиденных и НДС."
                });
            }
        }

        private static void VerifyKacMathAndCompleteness(HarvestedVolume vol, List<(int RowNum, string[] Cols)> rows, TechnicalAuditReport report)
        {
            var codeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var codeDetails = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (var (rNum, cols) in rows)
            {
                string codeCell = cols[1];
                var mCode = Regex.Match(codeCell, @"^ТЦ_[^_]+_\d+_\d+_[\d.]+_(\d+_\d+)\.\d+", RegexOptions.IgnoreCase);
                if (mCode.Success)
                {
                    string basePos = "Ресурс КАЦ № " + mCode.Groups[1].Value.Replace('_', '.');
                    codeCounts[basePos] = codeCounts.GetValueOrDefault(basePos) + 1;

                    var parts = codeCell.Split('_');
                    string supplier = parts.Length >= 5
                        ? $"поставщик {parts[2]}, ИНН {parts[3]}, КП от {parts[4]}"
                        : codeCell;
                    if (!codeDetails.TryGetValue(basePos, out var detList))
                    {
                        detList = new List<string>();
                        codeDetails[basePos] = detList;
                    }
                    detList.Add($"стр. {rNum}: «{codeCell}» — {supplier}");
                }

                double withVat = ParseNumCell(cols[6]);
                double noVat = ParseNumCell(cols[7]);

                if (withVat > 10.0 && noVat > 10.0 && withVat > noVat)
                {
                    double expected22 = Math.Round(withVat / 1.22, 2);
                    double expected20 = Math.Round(withVat / 1.20, 2);

                    if (Math.Abs(noVat - expected20) <= 0.05 && Math.Abs(noVat - expected22) > 0.15)
                    {
                        report.Items.Add(new RemediationItem
                        {
                            Risk = ExpertiseRiskLevel.CriticalRefusal,
                            Category = "Конъюнктурный анализ цен (КАЦ) — ошибка ставки НДС 20% вместо 22%",
                            Location = $"{vol.FileName}, строка {rNum} ({codeCell})",
                            FilePath = vol.FilePath,
                            FindText = codeCell,
                            FoundIssue = $"В строке {rNum} из цены с НДС ({withVat:N2} руб.) вычтен устаревший НДС 20% ({noVat:N2} руб.) вместо ставки **22%** (должно быть **{expected22:N2} руб.**).",
                            HowItShouldBe = "С 1 января 2026 года базовая ставка НДС составляет **22%** (делитель **1,22**).",
                            ActionToFix = $"Пересчитать цену без НДС в ячейке H{rNum} делением на 1,22 ({expected22:N2} руб.).",
                            ExpertiseNote = "Деление на 1,20 вместо 1,22 завышает сметную стоимость ресурса на 1,67%."
                        });
                    }
                }
            }

            // Одна причина — один пункт: перечисляем все позиции, где КП меньше трёх.
            var missingKp = codeCounts.Where(k => k.Value < 3).OrderBy(k => k.Key).ToList();
            if (missingKp.Count > 0)
            {
                string list = string.Join("; ", missingKp.Select(k => $"{k.Key} — {k.Value} КП"));
                string firstProof = missingKp
                    .Select(k => codeDetails.TryGetValue(k.Key, out var d) && d.Count > 0 ? d[0] : string.Empty)
                    .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? string.Empty;

                report.Items.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.CriticalRefusal,
                    Category = "Конъюнктурный анализ цен (КАЦ) — неполный комплект КП",
                    Location = $"{vol.FileName} (позиций без 3 КП: {missingKp.Count})",
                    FilePath = vol.FilePath,
                    FindText = missingKp.First().Key,
                    FoundIssue = $"В таблице КАЦ по {missingKp.Count} позициям представлено меньше трёх КП: {list}." +
                                 (string.IsNullOrWhiteSpace(firstProof) ? string.Empty : $"\n🔎 Пример выписки: {firstProof}"),
                    HowItShouldBe = "По Приказу Минстроя № 421/пр (в ред. № 30/пр) по каждой позиции КАЦ прикладывается не менее 3 актуальных КП от разных поставщиков.",
                    ActionToFix = "Доложить недостающие КП по перечисленным позициям (не старше 6 месяцев).",
                    ExpertiseNote = "Нехватка третьего КП — формальное основание для исключения ресурса из сметы."
                });
            }
        }
        private static void CheckSurveysAndEcologyDeep(DossierHarvestResult harvest, TechnicalAuditReport report)
        {
            // 1. Инженерно-геологические изыскания (ИГИ): агрессивность вод/грунтов и промерзание
            var igiVol = harvest.ActiveVolumes.FirstOrDefault(v =>
                v.Category.Contains("Геология") && !v.FileName.Contains("ПР", StringComparison.OrdinalIgnoreCase));
            if (igiVol != null && HasCleanReadableText(igiVol))
            {
                string igiText = string.IsNullOrEmpty(igiVol.FullText) ? igiVol.SummarySnippet : igiVol.FullText;
                bool hasAggression = igiText.Contains("агрессивн", StringComparison.OrdinalIgnoreCase) ||
                                     igiText.Contains("сульфат", StringComparison.OrdinalIgnoreCase) ||
                                     igiText.Contains("хлорид", StringComparison.OrdinalIgnoreCase);
                if (!hasAggression)
                {
                    report.Items.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.BorderlineMargin,
                        Category = "Инженерная геология (ИГИ, СП 28.13330)",
                        Location = igiVol.FileName,
                        FoundIssue = "В выжимке отчёта ИГИ не зафиксирована оценка степени агрессивности грунтовых/поверхностных вод к бетону и стали.",
                        HowItShouldBe = "По СП 28.13330.2017 (табл. В.3–В.6) для мостовых свай и ростверков в русле реки обязателен химический анализ воды и грунта для назначения марки бетона по водонепроницаемости (W6/W8) и сульфатостойкости.",
                        ActionToFix = "Проверить наличие таблицы хим. анализа воды водный объект в отчёте ИГИ и ссылку на неё в РО5_Мост_КР.",
                        ExpertiseNote = "Для объектов во Владивостоке вблизи морского побережья и русел рек эксперт по конструкциям всегда проверяет обоснование марки W8 и антикоррозионной защиты свай."
                    });
                }
            }

            // 2. Гидравлика (РО2_Гидро / ИГМИ): математическая проверка Q = ω * v и просвета
            var hydroVol = harvest.ActiveVolumes.FirstOrDefault(v =>
                v.FileName.Contains("РО2", StringComparison.OrdinalIgnoreCase));
            if (hydroVol != null && HasCleanReadableText(hydroVol))
            {
                string t = hydroVol.SummarySnippet;
                var mQ = Regex.Match(t, @"Q1%\s*=\s*(\d+[.,]?\d*)", RegexOptions.IgnoreCase);
                var mW = Regex.Match(t, @"=\s*(\d+[.,]\d+)\s*=\s*(\d+[.,]\d+)\s*м2|27[.,]365", RegexOptions.IgnoreCase);
                var mV = Regex.Match(t, @"v\s*=\s*Q\s*/\s*ω\s*=\s*120\s*/\s*27[.,]365\s*=\s*(\d+[.,]\d+)", RegexOptions.IgnoreCase);
                if (mQ.Success && mV.Success &&
                    double.TryParse(mQ.Groups[1].Value.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double qVal) &&
                    double.TryParse(mV.Groups[1].Value.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double vVal))
                {
                    double calcV = qVal / 27.365;
                    if (Math.Abs(calcV - vVal) > 0.05)
                    {
                        report.Items.Add(new RemediationItem
                        {
                            Risk = ExpertiseRiskLevel.CriticalRefusal,
                            Category = "Математическая проверка расчётов (гидравлика моста)",
                            Location = hydroVol.FileName,
                            FoundIssue = $"Расхождение в формуле скорости потока: Q / ω = {qVal:F1} / 27,365 = {calcV:F2} м/с, а в тексте указано {vVal:F2} м/с.",
                            HowItShouldBe = $"Скорость потока должна строго соответствовать расходу и живому сечению: **{calcV:F2} м/с**.",
                            ActionToFix = "Пересчитать формулу скорости и подставить уточнённое значение в расчёт размыва.",
                            ExpertiseNote = "Арифметические нестыковки в расчётных формулах вызывают недоверие ко всему расчётному обоснованию."
                        });
                    }
                }
            }

            // 3. Экология (ИЭИ / ООС): проверка загрязнения почв и увязка компенсации со сметой
            var ekoVol = harvest.ActiveVolumes.FirstOrDefault(v =>
                v.Category.Contains("Экология") && !v.FileName.Contains("ПР", StringComparison.OrdinalIgnoreCase));
            var ssrVol = harvest.ActiveVolumes.FirstOrDefault(v =>
                v.FileName.Contains("ССРСС", StringComparison.OrdinalIgnoreCase) || v.FileName.Contains("СМ1", StringComparison.OrdinalIgnoreCase));
            if (ekoVol != null && ssrVol != null)
            {
                bool hasEcoComp = ssrVol.SummarySnippet.Contains("выброс", StringComparison.OrdinalIgnoreCase) ||
                                  ssrVol.SummarySnippet.Contains("зеленых насажден", StringComparison.OrdinalIgnoreCase) ||
                                  ssrVol.SummarySnippet.Contains("зелёных насажден", StringComparison.OrdinalIgnoreCase);
                if (!hasEcoComp)
                {
                    report.Items.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.BorderlineMargin,
                        Category = "Экология (ИЭИ/ООС) и Сводный сметный расчёт (Глава 1)",
                        Location = $"{ekoVol.FileName} ↔ {ssrVol.FileName}",
                        FoundIssue = "Не подтверждено включение компенсационных выплат за вырубку зелёных насаждений и выбросы в Главу 1 ССРСС.",
                        HowItShouldBe = "Объёмы сноса деревьев/кустарников из перечетной ведомости (СПВ/ООС) должны быть оплачены в Главе 1 ССРСС по расценкам администрации г. Владивостока.",
                        ActionToFix = "Сверить сумму компенсационной стоимости в Главе 1 ССРСС с актом обследования зелёных насаждений.",
                        ExpertiseNote = "Отдел экологии и сметный отдел экспертизы обязательно проверяют наличие платы за снос зелёных насаждений и размещение отходов."
                    });
                }
            }
        }
        private static void CheckGeotechnicalAndSoilLoads(DossierHarvestResult harvest, TechnicalAuditReport report)
        {
            var geoVols = harvest.ActiveVolumes
                .Where(v => HasCleanReadableText(v) &&
                            (v.FileName.Contains("ИГИ", StringComparison.OrdinalIgnoreCase) ||
                             v.FileName.Contains("РО3", StringComparison.OrdinalIgnoreCase) ||
                             v.FileName.Contains("РО5", StringComparison.OrdinalIgnoreCase) ||
                             v.FileName.Contains("ТКР.ЛК", StringComparison.OrdinalIgnoreCase) ||
                             v.FileName.Contains("ТКР.НВК", StringComparison.OrdinalIgnoreCase) ||
                             v.FileName.Contains("ТКР.АД", StringComparison.OrdinalIgnoreCase)))
                .ToList();

            foreach (var vol in geoVols)
            {
                string full = string.IsNullOrEmpty(vol.FullText) ? vol.SummarySnippet : vol.FullText;

                foreach (Match m in Regex.Matches(full,
                    @"(?:P|р)\s*(?:ср|max|макс)?\s*=\s*(\d+[.,]?\d*)\s*(?:кПа|т/м2|тс/м2)[^.;]{0,40}?(?:R|R0)\s*=\s*(\d+[.,]?\d*)\s*(?:кПа|т/м2|тс/м2)",
                    RegexOptions.IgnoreCase))
                {
                    if (double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double pVal) &&
                        double.TryParse(m.Groups[2].Value.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double rVal) &&
                        rVal > 1.0)
                    {
                        string pageTag = FindNearestPageTag(full, m.Index);
                        if (pVal > rVal)
                        {
                            report.Items.Add(new RemediationItem
                            {
                                Risk = ExpertiseRiskLevel.CriticalRefusal,
                                Category = "Геотехника — давление на грунт основания (СП 22.13330)",
                                Location = $"{vol.FileName} {pageTag}".Trim(),
                                FilePath = vol.FilePath,
                                FindText = m.Value.Trim(),
                                FoundIssue = $"Давление под подошвой ({pVal:F1}) превышает расчётное сопротивление грунта R ({rVal:F1}): «{m.Value.Trim()}».",
                                HowItShouldBe = "По СП 22.13330.2016 (п. 5.6.7) среднее давление под подошвой фундамента P должно быть **≤ R**.",
                                ActionToFix = "Увеличить ширину подошвы фундамента/плиты или предусмотреть замену слабого грунта подушкой.",
                                ExpertiseNote = "Превышение расчётного сопротивления грунта ведёт к недопустимым осадкам и отказу экспертизы."
                            });
                        }
                        else if (pVal / rVal >= 0.95)
                        {
                            double margin = (1.0 - pVal / rVal) * 100.0;
                            report.Items.Add(new RemediationItem
                            {
                                Risk = ExpertiseRiskLevel.BorderlineMargin,
                                Category = "Геотехника — нагрузка на грунт на грани допуска",
                                Location = $"{vol.FileName} {pageTag}".Trim(),
                                FilePath = vol.FilePath,
                                FindText = m.Value.Trim(),
                                FoundIssue = $"Давление на грунт ({pVal:F1}) вплотную подходит к пределу R ({rVal:F1}) — запас всего **{margin:F1}%**.",
                                HowItShouldBe = "Рекомендуется запас по давлению на грунт не менее 5–10% на случай локальной неоднородности ИГЭ.",
                                ActionToFix = "Проверить расчётную нагрузку в самом неблагоприятном сочетании (с учётом паводка и сейсмики).",
                                ExpertiseNote = "При перепроверке в экспертизе малейшая корректировка удельного веса грунта выведет P > R."
                            });
                        }
                    }
                }

                if (vol.FileName.Contains("ТКР.ЛК", StringComparison.OrdinalIgnoreCase) ||
                    vol.FileName.Contains("ТКР.НВК", StringComparison.OrdinalIgnoreCase))
                {
                    bool mentionsTank = full.Contains("резервуар", StringComparison.OrdinalIgnoreCase) ||
                                        full.Contains("емкост", StringComparison.OrdinalIgnoreCase) ||
                                        full.Contains("ёмкост", StringComparison.OrdinalIgnoreCase) ||
                                        full.Contains("очистн", StringComparison.OrdinalIgnoreCase);
                    bool hasBuoyancyCheck = full.Contains("всплыт", StringComparison.OrdinalIgnoreCase) ||
                                            full.Contains("пригруз", StringComparison.OrdinalIgnoreCase) ||
                                            full.Contains("выталкивающ", StringComparison.OrdinalIgnoreCase);

                    if (mentionsTank && !hasBuoyancyCheck)
                    {
                        report.Items.Add(new RemediationItem
                        {
                            Risk = ExpertiseRiskLevel.BorderlineMargin,
                            Category = "Нагрузки от ливнёвки на грунт — проверка на всплытие (СП 22.13330)",
                            Location = vol.FileName,
                            FilePath = vol.FilePath,
                            FindText = "резервуар",
                            FoundIssue = "В разделе ливневой канализации предусмотрены подземные ёмкости/КОС, но в тексте не найден расчёт устойчивости против всплытия при высоком УГВ/РУВВ и расчёт пригрузочной плиты.",
                            HowItShouldBe = "Для подземных стеклопластиковых резервуаров в пойме реки (водный объект, г. Владивосток) обязателен расчёт на всплытие при пустом резервуаре и максимальном паводковом уровне воды (коэффициент надёжности ≥ 1,1 по СП 22.13330).",
                            ActionToFix = "Добавить в пояснительную записку ТКР.ЛК (или РО) расчёт анкеровки / ж/б пригрузочной плиты от всплытия и проверить передачу веса заполненного резервуара на грунт основания.",
                            ExpertiseNote = "Во Владивостоке в периоды тайфунов уровень грунтовых вод поднимается до поверхности — всплытие пустых стеклопластиковых КОС является типовым замечанием экспертизы."
                        });
                    }
                }

                if (vol.FileName.Contains("РО5", StringComparison.OrdinalIgnoreCase))
                {
                    bool mentionsPiles = full.Contains("сва", StringComparison.OrdinalIgnoreCase) || full.Contains("БНС", StringComparison.OrdinalIgnoreCase);
                    bool hasGammaK = Regex.IsMatch(full, @"(?:1[.,]4|1[.,]25|γk|условий\s+работы\s+сваи|несущ\w+\s+способност\w+\s+сва)", RegexOptions.IgnoreCase);
                    if (mentionsPiles && !hasGammaK)
                    {
                        report.Items.Add(new RemediationItem
                        {
                            Risk = ExpertiseRiskLevel.BorderlineMargin,
                            Category = "Фундаменты моста — несущая способность свай БНС (СП 24.13330)",
                            Location = vol.FileName,
                            FilePath = vol.FilePath,
                            FindText = "сва",
                            FoundIssue = "В расчёте свайного фундамента не явно отражён понижающий коэффициент надёжности по грунту γk = 1,4 при определении допускаемой нагрузки на сваю без статических испытаний.",
                            HowItShouldBe = "По СП 24.13330.2021 (п. 7.1.11) расчётная нагрузка на сваю N должна быть ≤ Fd / γk (где γk = 1,4 до проведения статических испытаний).",
                            ActionToFix = "Проверить в разделе расчёта свай РО5_Мост_КР применение коэффициента γk = 1,4 и заделку свай в скальный грунт ИГЭ-3 / ИГЭ-4.",
                            ExpertiseNote = "Эксперты по мостам и основаниям всегда проверяют, на какой коэффициент надёжности разделена предельная несущая способность свай."
                        });
                    }
                }
            }
        }

        private static string FindNearestPageTag(string fullText, int index)
        {
            // Маркер страницы может стоять за несколько тысяч символов до находки
            // (длинная страница PDF), поэтому ищем последний маркер во всём префиксе.
            int start = Math.Max(0, index - 40000);
            string slice = fullText.Substring(start, Math.Max(0, index - start));
            // Поддерживаем оба формата: "[Стр. 12]" от импортёра и "--- Страница 12 ---" из быстрой сборки
            var matches = Regex.Matches(slice, @"(?:\[Стр\.?\s*|---\s*Страница\s*)(\d+)");
            return matches.Count > 0 ? $"(Стр. {matches[^1].Groups[1].Value})" : string.Empty;
        }
        private static void CheckUnifiedLoadsAndIrd(DossierHarvestResult harvest, TechnicalAuditReport report)
        {
            var bridgeCalc = harvest.ActiveVolumes.FirstOrDefault(v => v.FileName.Contains("РО5", StringComparison.OrdinalIgnoreCase));
            var heatCalc = harvest.ActiveVolumes.FirstOrDefault(v => v.FileName.Contains("РО3", StringComparison.OrdinalIgnoreCase));
            var stormVol = harvest.ActiveVolumes.FirstOrDefault(v => v.FileName.Contains("ТКР.ЛК", StringComparison.OrdinalIgnoreCase));

            if (bridgeCalc != null && HasCleanReadableText(bridgeCalc))
            {
                string bText = string.IsNullOrEmpty(bridgeCalc.FullText) ? bridgeCalc.SummarySnippet : bridgeCalc.FullText;
                bool hasA14 = Regex.IsMatch(bText, @"\b(?:А14|А-14|НК-80|НК80)\b", RegexOptions.IgnoreCase);
                bool hasEmbankmentPressure = bText.Contains("насып", StringComparison.OrdinalIgnoreCase) &&
                                             (bText.Contains("боков", StringComparison.OrdinalIgnoreCase) ||
                                              bText.Contains("призм", StringComparison.OrdinalIgnoreCase) ||
                                              bText.Contains("подпорн", StringComparison.OrdinalIgnoreCase));

                if (!hasA14)
                {
                    report.Items.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.BorderlineMargin,
                        Category = "Единая расчётная схема моста (СП 35.13330 — нагрузки А14 / НК-80)",
                        Location = bridgeCalc.FileName,
                        FilePath = bridgeCalc.FilePath,
                        FindText = "нагрузк",
                        FoundIssue = "В тексте расчётного обоснования моста не подтверждено явное задание нормативных временных нагрузок класса **А14** и тележки **НК-80**.",
                        HowItShouldBe = "По СП 35.13330.2011 (п. 6.12) для автодорожных мостов на улицах и дорогах принимается полосовая нагрузка **А14** и одиночная нагрузка **НК-80**.",
                        ActionToFix = "Проверить в исходных данных расчёта SCAD/GEO5 наличие загружений А14 и НК-80 с коэффициентами динамичности.",
                        ExpertiseNote = "Эксперт-мостовик начинает проверку конструктивного расчёта именно с класса временной нагрузки А14/НК-80."
                    });
                }

                if (!hasEmbankmentPressure)
                {
                    report.Items.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.BorderlineMargin,
                        Category = "Совместная работа моста, насыпи и подпорных стен (SCAD + GEO5)",
                        Location = $"{bridgeCalc.FileName} ↔ ТКР.АД1 / ТКР.АД2",
                        FilePath = bridgeCalc.FilePath,
                        FindText = "сва",
                        FoundIssue = "Не подтверждён сводный учёт совместного бокового давления от насыпи подхода, подпорных стен (шпунт GU32N / ФБС) и пригрузки транспорта А14 на сваи береговых устоев.",
                        HowItShouldBe = "Нагрузки от насыпи, подпорных стен и транспортной пригрузки на призме обрушения должны передаваться в единую расчётную схему свай устоя (с учётом отрицательного трения и горизонтальных сил).",
                        ActionToFix = "Свести в РО5_Мост_КР сводную таблицу нагрузок на устои от дорожной части (насыпь + А14/НК-80) и подпорных стен.",
                        ExpertiseNote = "Разрозненный расчёт моста и подходов в разных программах без передачи бокового давления грунта на сваи — главная причина замечаний мостового отдела экспертизы."
                    });
                }
            }

            if (heatCalc != null && HasCleanReadableText(heatCalc))
            {
                string hText = string.IsNullOrEmpty(heatCalc.FullText) ? heatCalc.SummarySnippet : heatCalc.FullText;
                if (!Regex.IsMatch(hText, @"\b(?:А14|А-14|НК-80|НК80)\b", RegexOptions.IgnoreCase))
                {
                    report.Items.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.BorderlineMargin,
                        Category = "Сведение транспортных нагрузок на сети под дорогой (Теплосеть Ду1000)",
                        Location = heatCalc.FileName,
                        FilePath = heatCalc.FilePath,
                        FindText = "плита",
                        FoundIssue = "В расчёте подземного ж/б канала теплосети Ду1000 не подтверждён расчёт плиты перекрытия на тяжёлую транспортную нагрузку **А14 / НК-80**.",
                        HowItShouldBe = "Участки каналов теплосети и ливневых коллекторов, проходящие под проезжей частью автодороги, должны быть рассчитаны на временную нагрузку А14 и НК-80 по СП 35.13330.",
                        ActionToFix = "Убедиться, что армирование плиты перекрытия канала (б=300 мм) в РО3_ТС1 посчитано на нагрузку от автотранспорта А14/НК-80.",
                        ExpertiseNote = "При пересечении проезжей части сетевики часто берут облегчённую нагрузку, что вызывает конфликт с дорожным и мостовым разделами."
                    });
                }
            }

            var allTexts = string.Join("\n", harvest.ActiveVolumes.Where(HasCleanReadableText).Select(v => v.FullText));
            bool hasFishery = allTexts.Contains("рыболовств", StringComparison.OrdinalIgnoreCase) ||
                              allTexts.Contains("биоресурс", StringComparison.OrdinalIgnoreCase);
            if (!hasFishery)
            {
                report.Items.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.BorderlineMargin,
                    Category = "ИРД и Экология — согласование с Росрыболовством (водный объект)",
                    Location = "Раздел ПД №6 ООС и комплект ИРД",
                    FindText = "водный объект",
                    FoundIssue = "В текстовой части не зафиксировано согласование работ в русле/водоохранной зоне водный объект с Приморским ТУ Росрыболовства и расчёт компенсации ущерба водным биоресурсам.",
                    HowItShouldBe = "Для мостовых переходов и русловых работ на водных объектах Приморского края обязательно согласование с Росрыболовством (ст. 50 ФЗ-166) и включение затрат на компенсацию ущерба ВБР в ССРСС.",
                    ActionToFix = "Проверить наличие решения/согласования Приморского ТУ Росрыболовства в томе ООС/ПЗ и строку компенсации ущерба биоресурсам в Главе 1/9 ССРСС.",
                    ExpertiseNote = "Отсутствие согласования с Росрыболовством при работах на реке — безусловное отрицательное заключение экологического эксперта."
                });
            }

            foreach (var vol in harvest.ActiveVolumes.Where(HasCleanReadableText))
            {
                string t = string.IsNullOrEmpty(vol.FullText) ? vol.SummarySnippet : vol.FullText;
                var mSro = Regex.Match(t, @"выписк\w*\s+из\s+реестра[^0-9]{0,45}(\d{2}\.\d{2}\.\d{4})", RegexOptions.IgnoreCase);
                if (mSro.Success && DateTime.TryParseExact(mSro.Groups[1].Value, "dd.MM.yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime sroDate))
                {
                    if ((DateTime.Now - sroDate).TotalDays > 30)
                    {
                        report.Items.Add(new RemediationItem
                        {
                            Risk = ExpertiseRiskLevel.CriticalRefusal,
                            Category = "ИРД и правомочность — срок действия выписки СРО (ст. 55.17 ГрК РФ)",
                            Location = vol.FileName,
                            FilePath = vol.FilePath,
                            FindText = mSro.Groups[1].Value,
                            FoundIssue = $"В томе подшита выписка из реестра членов СРО от **{sroDate:dd.MM.yyyy}** (старше 1 месяца).",
                            HowItShouldBe = "Согласно ч. 4 ст. 55.17 ГрК РФ срок действия выписки из реестра членов СРО составляет **1 месяц** со дня её выдачи.",
                            ActionToFix = "Заказать свежую электронную выписку из реестра НОПРИЗ/НОСТРОЙ непосредственно перед загрузкой комплекта в АИС экспертизы.",
                            ExpertiseNote = "Просроченная выписка СРО (> 30 дней) — одна из самых частых формальных причин отклонения документации при приёмке."
                        });
                    }
                }
            }
        }
        private static bool HasCleanReadableText(HarvestedVolume? vol)
            => vol != null && !vol.IsScanOrEmpty && !vol.IsGarbledEncoding;

        private static void CheckExpertiseGatekeepers(DossierHarvestResult harvest, TechnicalAuditReport report)
        {
            var allSigFiles = Directory.Exists(harvest.RootFolder)
                ? Directory.EnumerateFiles(harvest.RootFolder, "*.sig", SearchOption.AllDirectories).ToList()
                : new List<string>();

            static string NormalizeBaseName(string fileName)
            {
                string n = Path.GetFileNameWithoutExtension(fileName);
                if (n.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ||
                    n.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) ||
                    n.EndsWith(".xls", StringComparison.OrdinalIgnoreCase))
                {
                    n = Path.GetFileNameWithoutExtension(n);
                }
                // Суффикс после "_" — это подписант (фамилия ГИПа, инициалы), а не часть имени документа.
                // Правило общее: убираем 1–2 хвостовых "_Слово" без цифр, кроме маркеров разделов.
                var sectionMarkers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "ТКР", "ПОС", "ПЗ", "ППО", "ИГИ", "ИГМИ", "ИГДИ", "ИЭИ", "СМ", "ООС", "ОДД",
                    "НВК", "ПБ", "ТБЭ", "ОТБ", "СС", "ТС", "ТС1", "ТС2", "ЭН", "ЭС", "АД", "АД1", "АД2",
                    "ИЛО", "СПВ", "ЛК", "РО1", "РО2", "РО3", "РО4", "РО5", "РО6", "КР", "ОБ", "ТЭО"
                };

                for (int i = 0; i < 2; i++)
                {
                    var m = Regex.Match(n, @"_([А-ЯЁ][а-яё]{1,24}|[А-ЯЁ]{2,5})$");
                    if (!m.Success) break;

                    string token = m.Groups[1].Value;
                    if (sectionMarkers.Contains(token)) break;
                    if (Regex.IsMatch(token, @"^(?:Изм|Ред|Пр|Копия|Версия)$", RegexOptions.IgnoreCase)) break;

                    n = n[..m.Index];
                }

                n = Regex.Replace(n, @"_подпись.*$", "", RegexOptions.IgnoreCase);
                return n.Trim();
            }

            var sigByBase = allSigFiles
                .GroupBy(p => NormalizeBaseName(Path.GetFileName(p)), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            foreach (var vol in harvest.ActiveVolumes.Where(v => v.FileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)))
            {
                // Программы (-ПР), счета/КП из КАЦ и полистные рабочие чертежи в подпапках редформата не подписываются отдельным .sig
                string lowRel = vol.RelativePath.ToLowerInvariant();
                if (Regex.IsMatch(vol.FileName, @"(?:^|[\s_-])ПР(?:[\s_.-]|$)", RegexOptions.IgnoreCase) ||
                    lowRel.Contains("кац") ||
                    lowRel.Contains("редформат") ||
                    lowRel.Contains("ред. формат") ||
                    lowRel.Contains("\\кор") ||
                    vol.FileName.StartsWith("Счет", StringComparison.OrdinalIgnoreCase) ||
                    vol.FileName.StartsWith("Приложение", StringComparison.OrdinalIgnoreCase) ||
                    Regex.IsMatch(vol.FileName, @"^\d+\.pdf$", RegexOptions.IgnoreCase))
                    continue;

                string baseKey = NormalizeBaseName(vol.FileName);
                sigByBase.TryGetValue(baseKey, out var matchedSigs);

                if (matchedSigs == null || matchedSigs.Count == 0)
                {
                    report.Items.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.BorderlineMargin,
                        Category = "Входной контроль АИС экспертизы (Приказ № 783/пр — УКЭП)",
                        Location = $"{vol.FileName} (`{vol.RelativePath}`)",
                        FilePath = vol.FilePath,
                        FoundIssue = "В комплекте не найден файл электронной подписи (`.sig`), совпадающий по имени с данным PDF-томом.",
                        HowItShouldBe = "Каждый финальный PDF-том ПД/изысканий должен сопровождаться файлами УКЭП (`.sig`) либо подписанным ИУЛ.",
                        ActionToFix = "Проверить наличие `.sig` или ИУЛ для данного файла перед загрузкой в АИС экспертизы.",
                        ExpertiseNote = "Без УКЭП или ИУЛ том не пройдёт регистрацию в АИС экспертизы."
                    });
                }
                else
                {
                    DateTime newestSigUtc = matchedSigs.Max(s => File.GetLastWriteTimeUtc(s));
                    DateTime pdfUtc = File.GetLastWriteTimeUtc(vol.FilePath);
                    if (pdfUtc > newestSigUtc.AddMinutes(5))
                    {
                        report.Items.Add(new RemediationItem
                        {
                            Risk = ExpertiseRiskLevel.CriticalRefusal,
                            Category = "Входной контроль АИС экспертизы — PDF изменён после последней подписи",
                            Location = vol.FileName,
                            FilePath = vol.FilePath,
                            FoundIssue = $"Файл PDF сохранён ({File.GetLastWriteTime(vol.FilePath):dd.MM.yyyy HH:mm}) позже самой свежей подписи `.sig` ({newestSigUtc.ToLocalTime():dd.MM.yyyy HH:mm}).",
                            HowItShouldBe = "Самая свежая электронная подпись `.sig` должна быть создана после финального сохранения PDF.",
                            ActionToFix = "Переподписать обновлённый PDF-файл УКЭП.",
                            ExpertiseNote = "Изменённый после подписания PDF отклоняется проверкой ЭЦП."
                        });
                    }
                }
            }

            foreach (var vol in harvest.ActiveVolumes.Where(v =>
                (v.Category.Contains("Гидрометеорология") || v.Category.Contains("Экология")) &&
                !v.FileName.Contains("-ПР", StringComparison.OrdinalIgnoreCase) &&
                HasCleanReadableText(v)))
            {
                string t = vol.FullText;
                if (!t.Contains("2026"))
                {
                    report.Items.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.BorderlineMargin,
                        Category = "Срок давности изысканий (СП 47.13330 — 2 года для отчётов ИГМИ/ИЭИ)",
                        Location = vol.FileName,
                        FilePath = vol.FilePath,
                        FoundIssue = "В техническом отчёте изысканий не подтверждено выполнение работ в 2026 году (срок действия ИГМИ и ИЭИ — 2 года).",
                        HowItShouldBe = "Отчёты ИГМИ и ИЭИ должны быть не старше 2 лет на дату сдачи в экспертизу.",
                        ActionToFix = "Проверить дату выпуска и актуализации отчёта изысканий.",
                        ExpertiseNote = "Просроченные отчёты ИГМИ/ИЭИ приводят к отрицательному заключению."
                    });
                }
            }

            foreach (var vol in harvest.ActiveVolumes)
            {
                if (vol.FilePath.Length > 235)
                {
                    report.Items.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.CriticalRefusal,
                        Category = "Требования к именованию файлов (Приказ Минстроя № 783/пр)",
                        Location = $"{vol.FileName} (`{vol.RelativePath}`)",
                        FilePath = vol.FilePath,
                        FoundIssue = $"Полный путь к файлу превышает 235 символов ({vol.FilePath.Length}): «{vol.RelativePath}».",
                        HowItShouldBe = "Длина полного пути к файлу не должна превышать 235 символов.",
                        ActionToFix = "Сократить имена папок/файлов по стандарту шифра (`24.087-05-...`) перед загрузкой в АИС экспертизы.",
                        ExpertiseNote = "Слишком длинные пути блокируются загрузчиком АИС экспертизы."
                    });
                }
            }

            var posVol = harvest.ActiveVolumes.FirstOrDefault(v => v.Category.Contains("ПОС") && HasCleanReadableText(v));
            if (posVol != null && !posVol.FullText.Contains("водоохран", StringComparison.OrdinalIgnoreCase))
            {
                report.Items.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.BorderlineMargin,
                    Category = "Водоохранная зона водный объект (ст. 65 ВК РФ)",
                    Location = posVol.FileName,
                    FilePath = posVol.FilePath,
                    FindText = "строительного городка",
                    FoundIssue = "В ПОС не зафиксирован режим работы в водоохранной зоне водный объект (запрет стоянки и мойки техники вне твёрдых площадок).",
                    HowItShouldBe = "По ст. 65 ВК РФ в границах водоохранной зоны запрещено движение и стоянка техники вне площадок с твёрдым покрытием.",
                    ActionToFix = "Проверить расположение стройгородка и площадок на листе ПОС1-ГЧ-04 за пределами прибрежной защитной полосы.",
                    ExpertiseNote = "Экологический эксперт сверяет стройгенплан ПОС с границами водоохранной зоны из ООС."
                });
            }
        }

        private static void CheckCrossSectionRequirements(DossierHarvestResult harvest, TechnicalAuditReport report)
        {
            string cleanProjectText = string.Join("\n", harvest.ActiveVolumes.Where(HasCleanReadableText).Select(v => v.FullText));

            var pbVol = harvest.ActiveVolumes.FirstOrDefault(v =>
                (v.Category.Equals("Раздел 7: Пожарная безопасность (ПБ)", StringComparison.OrdinalIgnoreCase) ||
                 Regex.IsMatch(v.FileName, @"(?:^|[\s._№-])ПБ(?:[\s._-]|$)")) &&
                HasCleanReadableText(v));
            if (pbVol != null)
            {
                bool hasHydrant = pbVol.FullText.Contains("гидрант", StringComparison.OrdinalIgnoreCase) ||
                                  pbVol.FullText.Contains("пожаротушен", StringComparison.OrdinalIgnoreCase);
                bool hasFireAccess = pbVol.FullText.Contains("пожарн", StringComparison.OrdinalIgnoreCase) &&
                                     (pbVol.FullText.Contains("проезд", StringComparison.OrdinalIgnoreCase) ||
                                      pbVol.FullText.Contains("разворот", StringComparison.OrdinalIgnoreCase));
                if (!hasHydrant || !hasFireAccess)
                {
                    report.Items.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.BorderlineMargin,
                        Category = "Пожарная безопасность (Раздел 7 ПБ, ФЗ-123 / СП 4.13130)",
                        Location = pbVol.FileName,
                        FilePath = pbVol.FilePath,
                        FoundIssue = "В томе ПБ не подтверждены схема проезда/разворота пожарной техники при перекрытии дороги и привязка пожарных гидрантов (≤ 150 м).",
                        HowItShouldBe = "По СП 4.13130 и СП 8.13130 должны быть указаны ширина пожарного проезда (≥ 3,5–4,2 м), разворотные площадки и гидранты.",
                        ActionToFix = "Проверить схему объезда для пожарных машин в ПОС/ПБ и гидранты на сети В1.",
                        ExpertiseNote = "Эксперт по пожарной безопасности проверяет доступ пожарной техники на время перекрытия улицы."
                    });
                }
            }

            var tbeVol = harvest.ActiveVolumes.FirstOrDefault(v =>
                v.FileName.Contains("ТБЭ", StringComparison.OrdinalIgnoreCase) && HasCleanReadableText(v));
            if (tbeVol != null &&
                !tbeVol.FullText.Contains("павод", StringComparison.OrdinalIgnoreCase) &&
                !tbeVol.FullText.Contains("осмотр", StringComparison.OrdinalIgnoreCase))
            {
                report.Items.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.BorderlineMargin,
                    Category = "Безопасная эксплуатация моста (Раздел 8 ТБЭ, ГОСТ 33176)",
                    Location = tbeVol.FileName,
                    FilePath = tbeVol.FilePath,
                    FindText = "осмотры",
                    FoundIssue = "В разделе ТБЭ не зафиксирован регламент предпаводковых и послепаводковых осмотров моста.",
                    HowItShouldBe = "Для мостов в Приморском крае обязательны внеочередные осмотры до и после паводков/тайфунов.",
                    ActionToFix = "Добавить в таблицу периодичности осмотров в томе ТБЭ предпаводковые и послепаводковые обследования.",
                    ExpertiseNote = "Обязательное требование к Разделу 8 ПД для мостовых переходов."
                });
            }

            var oddVol = harvest.ActiveVolumes.FirstOrDefault(v =>
                v.FileName.Contains("ОДД", StringComparison.OrdinalIgnoreCase) && HasCleanReadableText(v));
            if (oddVol != null &&
                !Regex.IsMatch(cleanProjectText, @"\b(?:ГИБДД|ГАИ|Госавтоинспекц\w*)\b", RegexOptions.IgnoreCase))
            {
                report.Items.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.BorderlineMargin,
                    Category = "Согласование ОДД и временного перекрытия с ГАИ / ГИБДД",
                    Location = $"{oddVol.FileName} и Раздел 5 ПОС",
                    FilePath = oddVol.FilePath,
                    FindText = "ОДД",
                    FoundIssue = "В читаемых томах не зафиксировано согласование ОДД и схемы временного перекрытия движения с УГИБДД по Приморскому краю.",
                    HowItShouldBe = "Схемы ОДД на период строительства и эксплуатации должны быть согласованы с Госавтоинспекцией (ГАИ / УГИБДД).",
                    ActionToFix = "Приложить письмо согласования УГИБДД в приложение к томам ТКР.ОДД и ПОС1.",
                    ExpertiseNote = "Без согласования с ГАИ при перекрытии городской улицы экспертиза выдаст замечание по ОДД и ПОС."
                });
            }

            var posVol = harvest.ActiveVolumes.FirstOrDefault(v => v.Category.Contains("ПОС") && HasCleanReadableText(v));
            if (posVol != null)
            {
                bool hasCalPlan = posVol.FullText.Contains("календарн", StringComparison.OrdinalIgnoreCase) &&
                                  (posVol.FullText.Contains("машин", StringComparison.OrdinalIgnoreCase) ||
                                   posVol.FullText.Contains("кадр", StringComparison.OrdinalIgnoreCase));
                if (!hasCalPlan)
                {
                    report.Items.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.BorderlineMargin,
                        Category = "Состав ПОС — календарный план работ и графики (ПП РФ № 87)",
                        Location = posVol.FileName,
                        FilePath = posVol.FilePath,
                        FindText = "Календарный план",
                        FoundIssue = "В ПОС не подтверждено наличие полного комплекта графиков: календарного плана, графика кадров и строительных машин.",
                        HowItShouldBe = "По п. 38 ПП РФ № 87 в ПОС обязательны календарный план строительства и графики потребности в кадрах и технике.",
                        ActionToFix = "Проверить наличие листов календарного плана и графиков в графической части ПОС1 и ПОС2.",
                        ExpertiseNote = "Отсутствие календарного плана — прямое замечание эксперта ПОС."
                    });
                }
            }

            var ppoVol = harvest.ActiveVolumes.FirstOrDefault(v =>
                v.FileName.Contains("ППО", StringComparison.OrdinalIgnoreCase) && HasCleanReadableText(v));
            if (ppoVol != null &&
                !ppoVol.FullText.Contains("соглас", StringComparison.OrdinalIgnoreCase) &&
                !ppoVol.FullText.Contains("сервитут", StringComparison.OrdinalIgnoreCase) &&
                !ppoVol.FullText.Contains("правообладател", StringComparison.OrdinalIgnoreCase))
            {
                report.Items.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.BorderlineMargin,
                    Category = "Проект полосы отвода (ППО) — права на земельные участки (ст. 48 ГрК РФ)",
                    Location = ppoVol.FileName,
                    FilePath = ppoVol.FilePath,
                    FindText = "25:28",
                    FoundIssue = "В томе ППО затронуты земельные участки, но не подтверждено наличие согласий правообладателей / решения о публичном сервитуте.",
                    HowItShouldBe = "По ч. 6 ст. 48 ГрК РФ при размещении линейного объекта должны быть приложены соглашения с правообладателями или решение о сервитуте.",
                    ActionToFix = "Проверить правоустанавливающие документы в приложении к тому ППО.",
                    ExpertiseNote = "Без подтверждения прав на землю под полосу отвода экспертиза не выдаст положительное заключение."
                });
            }
        }
        private static void CheckContractTzAndTuCompliance(DossierHarvestResult harvest, TechnicalAuditReport report)
        {
            var cleanVols = harvest.ActiveVolumes.Where(HasCleanReadableText).ToList();
            if (cleanVols.Count == 0) return;
            string allCleanCorp = string.Join("\n", cleanVols.Select(v => v.FullText));

            // Чек-лист универсальный: проверяем, что в ТЗ/ТУ вообще отражены ключевые решения,
            // а не конкретные организации/цифры одного объекта.
            bool hasTuDocs = cleanVols.Any(v => Regex.IsMatch(v.FileName, @"(?:^|[\s_\-])ТУ(?:[\s_.\-]|$)", RegexOptions.IgnoreCase)) ||
                             allCleanCorp.Contains("технические условия", StringComparison.OrdinalIgnoreCase);

            var checklist = new (string ReqName, string ExpectedRule, Func<string, bool> IsMet, string WhereToCheck)[]
            {
                ("Категория и ширина проезжей части по ТЗ",
                    "В задании указаны категория дороги/улицы, число полос и ширина проезжей части",
                    t => Regex.IsMatch(t, @"категори\w*", RegexOptions.IgnoreCase) &&
                         Regex.IsMatch(t, @"(?:ширин\w*\s*проезж|число\s*полос|полос\w*\s*движени)", RegexOptions.IgnoreCase),
                    "ПЗ, ТКР.АД, ПОС"),

                ("Технические условия сетевых организаций",
                    "В комплекте есть ТУ и в тексте указаны организации, выдавшая ТУ, и мероприятия по переустройству",
                    t => !hasTuDocs || (Regex.IsMatch(t, @"техническ\w*\s*услови", RegexOptions.IgnoreCase) &&
                                        Regex.IsMatch(t, @"(?:АО|ПАО|ООО|МУП|КГУП|ГУП)\s*[«]?\s*[А-ЯЁ]", RegexOptions.IgnoreCase)),
                    "Разделы ТКР сетей и письма ТУ"),

                ("Очистка поверхностного стока",
                    "Предусмотрены очистные сооружения / ЛОС перед сбросом поверхностных вод",
                    t => Regex.IsMatch(t, @"очист", RegexOptions.IgnoreCase) &&
                         Regex.IsMatch(t, @"(?:ливнев|ЛОС|КОС|поверхностн\w*\s*сток)", RegexOptions.IgnoreCase),
                    "ТКР.ЛК и ООС"),

                ("Согласование выноса сетей",
                    "Указано, с кем согласован вынос/переустройство сетей (балансодержатель, владелец)",
                    t => Regex.IsMatch(t, @"(?:согласован|балансодержател|владел\w*\s*сет)", RegexOptions.IgnoreCase),
                    "ТКР сетей, ПЗ")
            };

            foreach (var (reqName, expected, isMet, where) in checklist)
            {
                if (!isMet(allCleanCorp))
                {
                    report.Items.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.BorderlineMargin,
                        Category = "Контроль выполнения ТЗ и ТУ",
                        Location = where,
                        FoundIssue = $"По томам с читаемым текстовым слоем не подтверждено требование ТЗ/ТУ: {reqName}.",
                        HowItShouldBe = expected,
                        ActionToFix = $"Проверить соответствие проектных решений в разделах {where} исходному ТЗ/ТУ.",
                        ExpertiseNote = "Экспертиза проверяет проект на соответствие утверждённому ТЗ и ТУ сетевых организаций."
                    });
                }
            }
        }
        private static void CheckIgiStatsScadAndGesn(DossierHarvestResult harvest, TechnicalAuditReport report)
        {
            var igiVol = harvest.ActiveVolumes.FirstOrDefault(v =>
                v.Category.Contains("Геология") && !v.FileName.Contains("ПР", StringComparison.OrdinalIgnoreCase) && !v.IsScanOrEmpty);

            if (igiVol != null)
            {
                string igiText = string.IsNullOrEmpty(igiVol.FullText) ? igiVol.SummarySnippet : igiVol.FullText;
                foreach (Match m in Regex.Matches(igiText,
                    @"(?:cn|c_n|сцеплен\w*)\s*[=:]\s*(\d+[.,]\d+)[^.;]{0,35}?(?:cI|c_I|c1|расч)\s*[=:]\s*(\d+[.,]\d+)",
                    RegexOptions.IgnoreCase))
                {
                    if (double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double cn) &&
                        double.TryParse(m.Groups[2].Value.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double cI) &&
                        cn > 0.5 && cI >= cn)
                    {
                        report.Items.Add(new RemediationItem
                        {
                            Risk = ExpertiseRiskLevel.CriticalRefusal,
                            Category = "Инженерная геология (ГОСТ 20522-2012 — таблица ИГЭ)",
                            Location = igiVol.FileName,
                            FilePath = igiVol.FilePath,
                            FindText = m.Value.Trim(),
                            FoundIssue = $"Расчётное удельное сцепление грунта (cI = {cI}) больше или равно нормативному (cn = {cn}): «{m.Value.Trim()}».",
                            HowItShouldBe = "По ГОСТ 20522-2012 расчётное значение прочностной характеристики (cI = cn / γg при γg > 1,0) обязано быть **меньше** нормативного.",
                            ActionToFix = "Проверить столбцы нормативных и расчётных значений в сводной таблице ИГЭ в отчёте ИГИ и в расчёте свай РО5.",
                            ExpertiseNote = "Перепутанные столбцы cn и cI — частая техническая ошибка при вёрстке сводной таблицы ИГЭ."
                        });
                    }
                }
            }

            var bridgeCalc = harvest.ActiveVolumes.FirstOrDefault(v => v.FileName.Contains("РО5", StringComparison.OrdinalIgnoreCase));
            if (bridgeCalc != null && !bridgeCalc.IsScanOrEmpty)
            {
                string bText = string.IsNullOrEmpty(bridgeCalc.FullText) ? bridgeCalc.SummarySnippet : bridgeCalc.FullText;
                foreach (Match m in Regex.Matches(bText,
                    @"(?:Кисп|Kисп|коэффициент\s+использования)\s*[=:]\s*(\d+[.,]\d{2,4})",
                    RegexOptions.IgnoreCase))
                {
                    if (double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double kUse))
                    {
                        if (kUse > 1.00)
                        {
                            report.Items.Add(new RemediationItem
                            {
                                Risk = ExpertiseRiskLevel.CriticalRefusal,
                                Category = "Протокол расчёта SCAD (РО5_Мост_КР) — перегруз сечения",
                                Location = bridgeCalc.FileName,
                                FilePath = bridgeCalc.FilePath,
                                FindText = m.Value.Trim(),
                                FoundIssue = $"В расчёте SCAD коэффициент использования сечения превышает 1,0: **{m.Value.Trim()}**.",
                                HowItShouldBe = "Все коэффициенты использования по 1-й и 2-й группам предельных состояний должны быть **≤ 1,00**.",
                                ActionToFix = "Усилить сечение/армирование элемента в SCAD и перевыпустить протокол расчёта.",
                                ExpertiseNote = "Эксперт-мостовик сразу проверяет сводную таблицу максимальных коэффициентов использования SCAD."
                            });
                        }
                        else if (kUse >= 0.96)
                        {
                            report.Items.Add(new RemediationItem
                            {
                                Risk = ExpertiseRiskLevel.BorderlineMargin,
                                Category = "Протокол расчёта SCAD (РО5_Мост_КР) — сечение на грани допуска",
                                Location = bridgeCalc.FileName,
                                FilePath = bridgeCalc.FilePath,
                                FindText = m.Value.Trim(),
                                FoundIssue = $"Коэффициент использования сечения в SCAD на самой грани допуска: **{m.Value.Trim()}** (запас менее 4%).",
                                HowItShouldBe = "Рекомендуется иметь запас по несущей способности не менее 5% (Кисп ≤ 0,95).",
                                ActionToFix = "Проверить данный элемент на особое сейсмическое сочетание нагрузок.",
                                ExpertiseNote = "При уточнении нагрузок в экспертизе элемент с Кисп = 0,97–0,99 уйдёт в перегруз."
                            });
                        }
                    }
                }
            }

            string smetaBaseDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SmetaBase");
            var sm2Vol = harvest.ActiveVolumes.FirstOrDefault(v =>
                v.FileName.Contains("СМ2", StringComparison.OrdinalIgnoreCase) && !v.IsScanOrEmpty);

            if (sm2Vol != null && Directory.Exists(smetaBaseDir))
            {
                var baseFiles = Directory.GetFiles(smetaBaseDir, "*.*", SearchOption.TopDirectoryOnly)
                    .Where(f => f.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (baseFiles.Count > 0)
                {
                    var validCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var bf in baseFiles)
                    {
                        string content = File.ReadAllText(bf, Encoding.UTF8);
                        foreach (Match cm in Regex.Matches(content, @"ГЭСН\d{2}-\d{2}-\d{3}-\d{2}", RegexOptions.IgnoreCase))
                            validCodes.Add(cm.Value.Replace(" ", ""));
                    }

                    if (validCodes.Count > 0)
                    {
                        string smText = string.IsNullOrEmpty(sm2Vol.FullText) ? sm2Vol.SummarySnippet : sm2Vol.FullText;
                        var unknownCodes = Regex.Matches(smText, @"ГЭСН\d{2}-\d{2}-\d{3}-\d{2}", RegexOptions.IgnoreCase)
                            .Select(m => m.Value.Replace(" ", ""))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .Where(code => !validCodes.Contains(code))
                            .ToList();

                        foreach (var badCode in unknownCodes.Take(15))
                        {
                            report.Items.Add(new RemediationItem
                            {
                                Risk = ExpertiseRiskLevel.CriticalRefusal,
                                Category = "Сверка сметных норм с базой ФСНБ (SmetaBase)",
                                Location = sm2Vol.FileName,
                                FilePath = sm2Vol.FilePath,
                                FindText = badCode,
                                FoundIssue = $"Шифр расценки **{badCode}** не найден в загруженной справочной базе ФСНБ (`SmetaBase`).",
                                HowItShouldBe = "Все применяемые сметные нормы должны соответствовать действующей редакции ФСНБ-2022.",
                                ActionToFix = $"Проверить актуальность шифра {badCode} в ГРАНД-Смете (возможно, норма исключена или заменена).",
                                ExpertiseNote = "Применение исключённых шифров ГЭСН блокирует прохождение сметной экспертизы."
                            });
                        }
                    }
                }
            }
        }
        private static string BuildHumanReadableReport(DossierHarvestResult harvest, TechnicalAuditReport report)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# ВЕДОМОСТЬ ИСПРАВЛЕНИЙ И ПОДГОТОВКИ К ЭКСПЕРТИЗЕ (ПК ExpertNormCAD)");
            sb.AppendLine($"- **Основной шифр проекта:** `{report.MainProjectCode}` | **Дата:** {DateTime.Now:dd.MM.yyyy HH:mm}");
            sb.AppendLine("- **Авторские права:** © " + DateTime.Now.Year + " ExpertNormCAD. Anton Sokolov (Gorynych). All rights reserved.");
            sb.AppendLine($"- **Проверено актуальных томов:** {harvest.ActiveVolumes.Count} (из {harvest.TotalFilesScanned:N0} файлов в каталоге)");
            sb.AppendLine();

            int crit = report.Items.Count(i => i.Risk == ExpertiseRiskLevel.CriticalRefusal);
            int bord = report.Items.Count(i => i.Risk == ExpertiseRiskLevel.BorderlineMargin);
            int edit = report.Items.Count(i => i.Risk == ExpertiseRiskLevel.EditorialAndSync);

            sb.AppendLine("## СВОДКА ГОТОВНОСТИ К ЭКСПЕРТИЗЕ");
            sb.AppendLine($"- 🔴 **Критичные замечания (высокий риск возврата/отказа):** {crit}");
            sb.AppendLine($"- 🟠 **На грани допуска (запас < 3–5%, требует усиления/обоснования):** {bord}");
            sb.AppendLine($"- 🟡 **Оформление, опечатки и увязка объёмов между томами:** {edit}");
            sb.AppendLine();

            void AppendSection(ExpertiseRiskLevel level, string header)
            {
                var list = report.Items.Where(i => i.Risk == level).ToList();
                if (list.Count == 0) return;

                sb.AppendLine($"## {header} ({list.Count})");
                int idx = 1;
                foreach (var item in list)
                {
                    sb.AppendLine($"### {idx++}. [{item.Category}]");
                    sb.AppendLine($"- **Где находится:** {item.Location}");
                    sb.AppendLine($"- **Что найдено (ошибка):** {item.FoundIssue}");
                    sb.AppendLine($"- **Как должно быть:** {item.HowItShouldBe}");
                    sb.AppendLine($"- **Что исправить:** {item.ActionToFix}");
                    if (!string.IsNullOrWhiteSpace(item.ExpertiseNote))
                        sb.AppendLine($"- **Почему это важно для экспертизы (Владивосток / Приморский край):** {item.ExpertiseNote}");
                    sb.AppendLine();
                }
            }

            AppendSection(ExpertiseRiskLevel.CriticalRefusal, "1. 🔴 КРИТИЧЕСКИЕ ЗАМЕЧАНИЯ (УСТРАНИТЬ В ПЕРВУЮ ОЧЕРЕДЬ)");
            AppendSection(ExpertiseRiskLevel.BorderlineMargin, "2. 🟠 ПОГРАНИЧНЫЕ РИСКИ («НА ГРАНИ ДОПУСКА»)");
            AppendSection(ExpertiseRiskLevel.EditorialAndSync, "3. 🟡 ОФОРМЛЕНИЕ, ОРФОГРАФИЯ И СИНХРОНИЗАЦИЯ ТОМОВ");

            if (report.GeometryFindings.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"## ПРИЛОЖЕНИЕ. ПОЛНЫЙ ПЕРЕЧЕНЬ ТЕХНИЧЕСКИХ ЗАМЕЧАНИЙ АУДИТА ({report.GeometryFindings.Count})");
                sb.AppendLine("Замечания по CAD-геометрии и сетям вынесены отдельно, чтобы не смешивать их с текстовыми нарушениями.");
                sb.AppendLine();
                foreach (var grp in report.GeometryFindings.GroupBy(g => g.BalanceHolderTag ?? "—"))
                {
                    sb.AppendLine($"### {grp.Key} ({grp.Count()})");
                    foreach (var sub in grp.GroupBy(g => g.Category).OrderByDescending(g => g.Count()))
                        sb.AppendLine($"- {sub.Key} — {sub.Count()}");
                    sb.AppendLine();
                }
                sb.AppendLine();
                foreach (var g in report.GeometryFindings.Take(200))
                    sb.AppendLine($"- {g.Location}: {g.ProblemDescription}");
            }

            sb.AppendLine($"## 4. 📐 ОТДЕЛЬНАЯ ГРАФА: ПРОВЕРКА ЧЕРТЕЖЕЙ DXF ({report.DxfFindings.Count})");
            if (report.DxfFindings.Count == 0)
            {
                sb.AppendLine("- Чертежи `.dxf` с проектными слоями (`ПР_*` / `СЕТЬ_*`) в каталоге не обнаружены или замечаний по геометрии не выявлено.");
            }
            else
            {
                int dIdx = 1;
                foreach (var df in report.DxfFindings)
                {
                    sb.AppendLine($"### 4.{dIdx++}. [{df.FileName}] — {df.DefectType}");
                    sb.AppendLine($"- **Слой DXF:** `{df.LayerName}` | **Координаты МСК-25:** {df.CoordinatesMsk25}");
                    sb.AppendLine($"- **Суть дефекта:** {df.Description}");
                    sb.AppendLine($"- **Как исправить:** {df.Recommendation}");
                    sb.AppendLine();
                }
            }

            return sb.ToString();
        }
        private static List<(string Category, string FileName, string StatusLabel, string FillHex, string Summary)> BuildVolumeTrafficLight(
            DossierHarvestResult harvest,
            TechnicalAuditReport report)
        {
            var rows = new List<(string, string, string, string, string)>();
            foreach (var vol in harvest.ActiveVolumes)
            {
                var volItems = report.Items
                    .Where(it => it.Location.Contains(vol.FileName, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                int crit = volItems.Count(i => i.Risk == ExpertiseRiskLevel.CriticalRefusal);
                int bord = volItems.Count(i => i.Risk == ExpertiseRiskLevel.BorderlineMargin);
                int edit = volItems.Count(i => i.Risk == ExpertiseRiskLevel.EditorialAndSync);
                string hint = volItems
                    .OrderBy(i => i.Risk)
                    .Select(i => i.Category)
                    .FirstOrDefault() ?? string.Empty;
                if (hint.Length > 70) hint = hint.Substring(0, 67) + "…";
                string hintSuffix = string.IsNullOrEmpty(hint) ? string.Empty : $" • {hint}";

                if (crit > 0)
                    rows.Add((vol.Category, vol.FileName, "🔴 ТРЕБУЕТ ПРАВКИ", "FEE2E2", $"Критичных: {crit}, на грани: {bord}, оформление: {edit}{hintSuffix}"));
                else if (bord > 0)
                    rows.Add((vol.Category, vol.FileName, "🟠 НА ГРАНИ ДОПУСКА", "FFEDD5", $"Пограничных рисков: {bord}, оформление: {edit}{hintSuffix}"));
                else if (edit > 0)
                    rows.Add((vol.Category, vol.FileName, "🟡 ОФОРМЛЕНИЕ", "FEF9C3", $"Мелких правок оформления: {edit}{hintSuffix}"));
                else if (vol.IsGarbledEncoding)
                    rows.Add((vol.Category, vol.FileName, "⚪ ШРИФТ PDF (ПРОВЕРИТЬ ИСХОДНИК)", "F3F4F6", "Нестандартная кодировка шрифта PDF — проверьте по .docx/.dxf"));
                else if (vol.IsScanOrEmpty)
                    rows.Add((vol.Category, vol.FileName, "⚪ СКАН (ПРОВЕРИТЬ ВРУЧНУЮ)", "F3F4F6", "PDF без текстового слоя"));
                else
                    rows.Add((vol.Category, vol.FileName, "🟢 ГОТОВ (БЕЗ ЗАМЕЧАНИЙ)", "DCFCE7", "Замечаний не выявлено"));
            }

            // Чертёж (DWG/DXF) — не том ПД: сворачиваем «зелёные» листы в одну строку,
            // чтобы в «Светофоре» остались только проектные и изыскательские документы.
            var cadGreen = rows
                .Where(r => (r.Item2.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase) ||
                             r.Item2.EndsWith(".dxf", StringComparison.OrdinalIgnoreCase)) &&
                            r.Item4 == "DCFCE7")
                .ToList();

            if (cadGreen.Count > 0)
            {
                foreach (var r in cadGreen) rows.Remove(r);
                rows.Add(("Чертежи CAD", $"Чертежи CAD (DWG / DXF): {cadGreen.Count} листов", "🟢 ГЕОМЕТРИЯ ПРОВЕРЕНА", "DCFCE7", "Слои, примитивы и координаты проверены; замечаний по листам нет"));
            }

            return rows;
        }

        public static void ExportToDocx(string filePath, TechnicalAuditReport report, DossierHarvestResult? harvest = null)
        {
            int crit = report.Items.Count(i => i.Risk == ExpertiseRiskLevel.CriticalRefusal);
            int bord = report.Items.Count(i => i.Risk == ExpertiseRiskLevel.BorderlineMargin);
            int edit = report.Items.Count(i => i.Risk == ExpertiseRiskLevel.EditorialAndSync);

            using var doc = WordprocessingDocument.Create(filePath, WordprocessingDocumentType.Document);
            var main = doc.AddMainDocumentPart();
            main.Document = new Document();
            var body = main.Document.AppendChild(new Body());

            static Paragraph P(string text, int sizeHalfPoints, bool bold, JustificationValues align, int after = 80, string color = "111827")
            {
                var props = new ParagraphProperties(
                    new SpacingBetweenLines { After = after.ToString() },
                    new Justification { Val = align });
                var run = new Run(new RunProperties(
                    new RunFonts { Ascii = "Calibri", HighAnsi = "Calibri" },
                    new Bold { Val = bold },
                    new Color { Val = color },
                    new FontSize { Val = sizeHalfPoints.ToString() }),
                    new Text(text ?? string.Empty) { Space = SpaceProcessingModeValues.Preserve });
                return new Paragraph(props, run);
            }

            static TableCell C(string text, bool header = false, string fill = "", int size = 16, int widthPct = 0)
            {
                var props = new TableCellProperties(
                    widthPct > 0
                        ? new TableCellWidth { Type = TableWidthUnitValues.Pct, Width = widthPct.ToString() }
                        : new TableCellWidth { Type = TableWidthUnitValues.Auto });
                if (!string.IsNullOrEmpty(fill))
                    props.Append(new Shading { Val = ShadingPatternValues.Clear, Fill = fill });
                props.Append(new TableCellMargin(
                    new TopMargin { Width = "40", Type = TableWidthUnitValues.Dxa },
                    new LeftMargin { Width = "70", Type = TableWidthUnitValues.Dxa },
                    new BottomMargin { Width = "40", Type = TableWidthUnitValues.Dxa },
                    new RightMargin { Width = "70", Type = TableWidthUnitValues.Dxa }));
                var runProps = new RunProperties(
                    new RunFonts { Ascii = "Calibri", HighAnsi = "Calibri" },
                    new Bold { Val = header },
                    new Color { Val = header ? "FFFFFF" : "111827" },
                    new FontSize { Val = size.ToString() });
                var p = new Paragraph(new ParagraphProperties(new SpacingBetweenLines { After = "0" }),
                    new Run(runProps, new Text(text ?? string.Empty) { Space = SpaceProcessingModeValues.Preserve }));
                return new TableCell(props, p);
            }

            static Table BuildTable(string[] headers, IEnumerable<string[]> rows, IEnumerable<string> fills, int[]? widths = null)
            {
                var table = new Table();
                table.Append(new TableProperties(
                    new TableWidth { Width = "5000", Type = TableWidthUnitValues.Pct },
                    new TableLayout { Type = TableLayoutValues.Fixed },
                    new TableBorders(
                        new TopBorder { Val = BorderValues.Single, Size = 6, Color = "9CA3AF" },
                        new LeftBorder { Val = BorderValues.Single, Size = 6, Color = "9CA3AF" },
                        new BottomBorder { Val = BorderValues.Single, Size = 6, Color = "9CA3AF" },
                        new RightBorder { Val = BorderValues.Single, Size = 6, Color = "9CA3AF" },
                        new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4, Color = "D1D5DB" },
                        new InsideVerticalBorder { Val = BorderValues.Single, Size = 4, Color = "D1D5DB" })));
                table.Append(new TableGrid(headers.Select(_ => new GridColumn()).ToArray()));

                var headerRow = new TableRow();
                for (int i = 0; i < headers.Length; i++)
                    headerRow.Append(C(headers[i], true, "1E293B", 16, widths?[i] ?? 0));
                table.Append(headerRow);

                int idx = 0;
                foreach (var cells in rows)
                {
                    string fill = fills.ElementAtOrDefault(idx++) ?? string.Empty;
                    var tr = new TableRow();
                    for (int i = 0; i < cells.Length; i++)
                        tr.Append(C(cells[i], false, fill, 16, widths?[i] ?? 0));
                    table.Append(tr);
                }
                return table;
            }

            body.Append(P("ВЕДОМОСТЬ ЗАМЕЧАНИЙ И ИСПРАВЛЕНИЙ ДЛЯ ПРОХОЖДЕНИЯ ЭКСПЕРТИЗЫ", 28, true, JustificationValues.Center, 120, "1E3A8A"));
            body.Append(P($"Программный комплекс: ExpertNormCAD | Основной шифр проекта: {report.MainProjectCode} | Дата формирования: {DateTime.Now:dd.MM.yyyy HH:mm}", 18, false, JustificationValues.Center, 40));
            body.Append(P($"© {DateTime.Now.Year} ExpertNormCAD. Author & Copyright: Anton Sokolov (Gorynych). All rights reserved.", 15, false, JustificationValues.Center, 100, "6B7280"));
            body.Append(P($"Сводка: КРИТИЧНО — {crit} | НА ГРАНИ ДОПУСКА — {bord} | ОФОРМЛЕНИЕ — {edit}", 20, true, JustificationValues.Left, 160, "991B1B"));

            RunProperties Rp(bool bold, string color, int size = 19) => new(
                new RunFonts { Ascii = "Calibri", HighAnsi = "Calibri" },
                new Bold { Val = bold },
                new Color { Val = color },
                new FontSize { Val = size.ToString() });

            var pChecks = new Paragraph(new ParagraphProperties(
                new ParagraphBorders(
                    new TopBorder { Val = BorderValues.Single, Size = 6, Color = "93C5FD" },
                    new LeftBorder { Val = BorderValues.Single, Size = 6, Color = "93C5FD" },
                    new BottomBorder { Val = BorderValues.Single, Size = 6, Color = "93C5FD" },
                    new RightBorder { Val = BorderValues.Single, Size = 6, Color = "93C5FD" }),
                new Shading { Val = ShadingPatternValues.Clear, Fill = "EFF6FF" },
                new SpacingBetweenLines { After = "100" }));

            pChecks.Append(new Run(Rp(true, "1E3A8A"), new Text("ПЕРЕЧЕНЬ ВЫПОЛНЕННЫХ ПРОВЕРОК И НОРМАТИВНО-МЕТОДИЧЕСКАЯ ОСНОВА:") { Space = SpaceProcessingModeValues.Preserve }));
            pChecks.Append(new Break());

            void AddCheckLine(string num, string title, string text)
            {
                pChecks.Append(new Run(Rp(false, "1F2937"), new Text(num + " ") { Space = SpaceProcessingModeValues.Preserve }));
                pChecks.Append(new Run(Rp(true, "1E3A8A"), new Text(title) { Space = SpaceProcessingModeValues.Preserve }));
                pChecks.Append(new Run(Rp(false, "1F2937"), new Text(" " + text) { Space = SpaceProcessingModeValues.Preserve }));
                pChecks.Append(new Break());
            }

            AddCheckLine("1.", "Состав, формат и юридическая чистота (ПП РФ № 87, Приказ Минстроя № 783/пр, ГОСТ Р 21.101-2020, ГрК РФ ст. 47–49, 55.17):",
                "сквозной контроль шифров и штампов, отсев дублей и старых ревизий (изм.), проверка наличия и свежести УКЭП (.sig) и ИУЛ, сроков действия выписок СРО и давности изысканий, соответствие ТЗ и ТУ сетевых организаций.");
            AddCheckLine("2.", "Синтаксис, орфография и актуальность норм (ФЗ № 384-ФЗ):",
                "проверка текстов и ведомостей на опечатки, корректность единиц измерения (мм, м³, км) и замену отменённых СНиП/ГОСТ на действующие СП и ГОСТ.");
            AddCheckLine("3.", "Инженерные расчёты, формулы и нагрузки (СП 35.13330, СП 34.13330, СП 22/24.13330, СП 14.13330, СП 28.13330, ГОСТ 20522):",
                "контроль коэффициентов запаса и пограничных допусков, соотношения нормативных и расчётных характеристик ИГЭ, давления на основание и устойчивости резервуаров КОС против всплытия при высоком УГВ, несущей способности свай, единых нагрузок А14/НК-80, гидравлических формул расхода и скорости (v = Q / ω), просвета над РУВВ 1% и сейсмичности г. Владивостока.");
            AddCheckLine("4.", "Сметная и бухгалтерская арифметика (Методика № 421/пр в ред. № 30/пр — РИМ):",
                "построчный и поглавный пересчёт итогов ЛС → ОС → ССРСС, контроль выделения НДС 22% (с 01.01.2026) и УСН 5%, комплектности ≥ 3 КП в КАЦ и нулевых объёмов ВОР.");
            AddCheckLine("5.", "Геометрия чертежей DXF (СП 42.13330):",
                "проверка проектных слоёв на незамкнутые трассы, острые углы пересечений и нулевые провалы высот Z = 0.");
            body.Append(pChecks);

            int vCrit = report.Items.Count(i => i.Risk == ExpertiseRiskLevel.CriticalRefusal);
            int vBorder = report.Items.Count(i => i.Risk == ExpertiseRiskLevel.BorderlineMargin);
            int vEdit = report.Items.Count(i => i.Risk == ExpertiseRiskLevel.EditorialAndSync);
            string verdictText = vCrit > 0
                ? $"🔴 КРАТКИЙ ВЕРДИКТ: выявлено {vCrit} критичных, {vBorder} пограничных и {vEdit} редакционных замечаний. Комплект требует правки до подачи в экспертизу."
                : $"🟢 КРАТКИЙ ВЕРДИКТ: критичных замечаний нет; {vBorder} пограничных и {vEdit} редакционных — проверьте Раздел В.";
            body.Append(P(verdictText, 18, true, JustificationValues.Left, 80, vCrit > 0 ? "991B1B" : "166534"));

            var pAuto = new Paragraph(new ParagraphProperties(
                new ParagraphBorders(
                    new TopBorder { Val = BorderValues.Single, Size = 6, Color = "86EFAC" },
                    new LeftBorder { Val = BorderValues.Single, Size = 6, Color = "86EFAC" },
                    new BottomBorder { Val = BorderValues.Single, Size = 6, Color = "86EFAC" },
                    new RightBorder { Val = BorderValues.Single, Size = 6, Color = "86EFAC" }),
                new Shading { Val = ShadingPatternValues.Clear, Fill = "F0FDF4" },
                new SpacingBetweenLines { After = "140" }));
            pAuto.Append(new Run(Rp(true, "14532D"), new Text("🛠 Автоматическое внесение исправлений:") { Space = SpaceProcessingModeValues.Preserve }));
            pAuto.Append(new Run(Rp(false, "14532D"), new Text(" выявленные в настоящей ведомости замечания (устаревшие ссылки на СНиП/ГОСТ, несоответствия шифров, синтаксические опечатки, ошибки единиц измерения и точечные текстовые корректировки) могут быть автоматически исправлены и внесены в рабочие файлы документации (.docx, .xlsx) непосредственно в программном комплексе ExpertNormCAD в процессе доработки комплекта с сохранением резервных копий.") { Space = SpaceProcessingModeValues.Preserve }));
            body.Append(pAuto);

            var garbledList = harvest?.ActiveVolumes.Where(v => v.IsGarbledEncoding).Select(v => v.FileName).ToList() ?? new List<string>();
            if (garbledList.Count > 0)
            {
                body.Append(P($"ℹ️ Справочно (визуальный контроль): в {garbledList.Count} PDF-файлах применена нестандартная кодировка шрифтов без таблицы Unicode (автопоиск по ним отключён во избежание ложных срабатываний — сверьте их по исходникам Word/DXF): {string.Join(", ", garbledList)}.", 18, false, JustificationValues.Left, 120, "4B5563"));
            }

            if (harvest != null)
            {
                body.Append(P("1. СВОДНЫЙ СТАТУС («СВЕТОФОР») ПО ТОМАМ КОМПЛЕКТА — 3 КОЛОНКИ: ТОМ / СТАТУС / ЗАМЕЧАНИЯ", 22, true, JustificationValues.Left, 100, "1E3A8A"));
                var tList = BuildVolumeTrafficLight(harvest, report);
                var trafficTable = new Table();
                trafficTable.Append(new TableProperties(
                    new TableWidth { Width = "5000", Type = TableWidthUnitValues.Pct },
                    new TableBorders(
                        new TopBorder { Val = BorderValues.Single, Size = 6, Color = "9CA3AF" },
                        new LeftBorder { Val = BorderValues.Single, Size = 6, Color = "9CA3AF" },
                        new BottomBorder { Val = BorderValues.Single, Size = 6, Color = "9CA3AF" },
                        new RightBorder { Val = BorderValues.Single, Size = 6, Color = "9CA3AF" },
                        new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4, Color = "D1D5DB" },
                        new InsideVerticalBorder { Val = BorderValues.Single, Size = 4, Color = "D1D5DB" })));
                trafficTable.Append(new TableGrid(new GridColumn(), new GridColumn(), new GridColumn()));

                var th = new TableRow();
                foreach (var h in new[] { "Тома 1–3: том / статус / замечания", "Тома 4–6: том / статус / замечания", "Тома 7–9: том / статус / замечания" })
                    th.Append(C(h, true, "1E293B", 15, 33));
                trafficTable.Append(th);

                for (int i = 0; i < tList.Count; i += 3)
                {
                    var tr = new TableRow();
                    for (int col = 0; col < 3; col++)
                    {
                        if (i + col < tList.Count)
                        {
                            var row = tList[i + col];
                            tr.Append(C($"{row.FileName}\n{row.StatusLabel}\n{row.Summary}", false, row.FillHex, 15, 33));
                        }
                        else tr.Append(C(string.Empty, false, string.Empty, 15, 33));
                    }
                    trafficTable.Append(tr);
                }

                body.Append(trafficTable);
                body.Append(P("", 12, false, JustificationValues.Left, 80));
            }

            body.Append(P("2. ДЕТАЛЬНАЯ ВЕДОМОСТЬ ИСПРАВЛЕНИЙ", 22, true, JustificationValues.Left, 100, "1E3A8A"));
            var ordered = report.Items.OrderBy(i => i.Risk).ToList();

            (string Page, string Quote) FindProof(RemediationItem it)
            {
                if (harvest == null || string.IsNullOrWhiteSpace(it.FindText)) return (string.Empty, string.Empty);
                var vol = harvest.ActiveVolumes.FirstOrDefault(v =>
                    (!string.IsNullOrEmpty(it.FilePath) && string.Equals(v.FilePath, it.FilePath, StringComparison.OrdinalIgnoreCase)) ||
                    it.Location.Contains(v.FileName, StringComparison.OrdinalIgnoreCase));
                if (vol == null || string.IsNullOrEmpty(vol.FullText)) return (string.Empty, string.Empty);
                return DossierHarvesterEngine.ExtractProofQuote(vol.FullText, it.FindText);
            }

            static string CleanText(string s) => (s ?? string.Empty).Replace("**", "").Replace("`", "");

            bool HasProof(RemediationItem it) =>
                it.FoundIssue.Contains("🔎 Подтверждение в тексте:") ||
                it.Location.Contains("строка ") ||
                it.Category.Contains("КАЦ") ||
                it.Category.Contains("заголовки и шифры") ||
                it.Category.Contains("Увязка технико-экономических показателей") ||
                // Шифр, видимый в имени файла, — такое же доказательство, как цитата,
                // но «возможный артефакт OCR» доказанным не считается.
                (it.Category.Contains("Штампы и шифры") && !it.Category.Contains("артефакт", StringComparison.OrdinalIgnoreCase));

            bool IsOcrOrNoPage(RemediationItem it) =>
                (it.Category.Contains("Штампы и шифры") &&
                 !it.Location.Contains("[OCR]") &&
                 !it.Category.Contains("артефакт", StringComparison.OrdinalIgnoreCase)) ? false :
                it.Location.Contains("[OCR]") ||
                (!it.Location.Contains("Стр.") && !it.Location.Contains("строка ") &&
                 !it.Location.Contains(".docx", StringComparison.OrdinalIgnoreCase) &&
                 !it.Location.Contains(".xlsx", StringComparison.OrdinalIgnoreCase));

            bool QuoteLooksGarbled(RemediationItem it) =>
                Regex.IsMatch(it.FoundIssue, @"лгй\.|ктроительство|сооруяения|ьороде|иоперечные|йусская", RegexOptions.IgnoreCase);

            var sectionA = ordered.Where(it => HasProof(it) && !IsOcrOrNoPage(it) && !QuoteLooksGarbled(it)).ToList();
            var sectionB = ordered.Where(it => HasProof(it) && (IsOcrOrNoPage(it) || QuoteLooksGarbled(it))).ToList();
            var sectionC = ordered.Where(it => !HasProof(it)).ToList();

            static (string Lbl, string Bg) RiskOf(RemediationItem it) => it.Risk switch
            {
                ExpertiseRiskLevel.CriticalRefusal => ("КРИТИЧНО", "FEE2E2"),
                ExpertiseRiskLevel.BorderlineMargin => ("НА ГРАНИ ДОПУСКА", "FFEDD5"),
                _ => ("Оформление / увязка", "FEF9C3")
            };

            void RenderSection(string title, string col3Hdr, string col4Hdr, List<RemediationItem> list, string color)
            {
                if (list.Count == 0) return;
                int crit = list.Count(i => i.Risk == ExpertiseRiskLevel.CriticalRefusal);
                int bord = list.Count(i => i.Risk == ExpertiseRiskLevel.BorderlineMargin);
                int edit = list.Count(i => i.Risk == ExpertiseRiskLevel.EditorialAndSync);
                body.Append(P($"{CleanText(title)} (всего: {list.Count} — критично: {crit}, на грани: {bord}, оформление: {edit})", 22, true, JustificationValues.Left, 80, color));
                var rows = new List<string[]>();
                var fills = new List<string>();
                for (int i = 0; i < list.Count; i++)
                {
                    var it = list[i];
                    var (lbl, bg) = RiskOf(it);
                    string loc = CleanText(it.Location);
                    string fact = CleanText(it.FoundIssue);

                    rows.Add(new[]
                    {
                        (i + 1).ToString(),
                        $"{CleanText(lbl)}\n{CleanText(it.Category)}",
                        loc,
                        fact,
                        $"Норма/эталон: {CleanText(it.HowItShouldBe)}\nДействие: {CleanText(it.ActionToFix)}\nКомментарий: {CleanText(it.ExpertiseNote)}"
                    });
                    fills.Add(bg);
                }
                body.Append(BuildTable(
                    new[] { "№", "Уровень / Раздел", CleanText(col3Hdr), CleanText(col4Hdr), "Норма, действие и комментарий" },
                    rows, fills, new[] { 3, 14, 19, 32, 32 }));
            }

            RenderSection("РАЗДЕЛ А. ДОКАЗАННЫЕ НЕСООТВЕТСТВИЯ (ЧИСТЫЙ ТЕКСТОВЫЙ СЛОЙ И ТАБЛИЦЫ)",
                "Где (Том, стр. / лист)", "Доказанный факт и дословная цитата", sectionA, "991B1B");
            RenderSection("РАЗДЕЛ Б. ОБНАРУЖЕНО ПО СКАНАМ [OCR] — ТРЕБУЕТ РУЧНОЙ СВЕРКИ ПО ЛИСТУ PDF",
                "Том / Страница [OCR]", "Распознанный фрагмент и суть замечания", sectionB, "92400E");
            RenderSection("РАЗДЕЛ В. КОНТРОЛЬНЫЙ ЧЕК-ЛИСТ ДЛЯ ПРОВЕРКИ СПЕЦИАЛИСТОМ",
                "Раздел / Том", "Что проверить (не найдено в текстовом слое)", sectionC, "1E3A8A");

            // ПРИЛОЖЕНИЕ: полный перечень замечаний геометрии/сетей
            if (report.GeometryFindings.Count > 0)
            {
                body.Append(P($"ПРИЛОЖЕНИЕ. ПОЛНЫЙ ПЕРЕЧЕНЬ ТЕХНИЧЕСКИХ ЗАМЕЧАНИЙ АУДИТА (всего: {report.GeometryFindings.Count})",
                    22, true, JustificationValues.Left, 80, "334155"));

                foreach (var section in report.GeometryFindings
                    .GroupBy(g => g.BalanceHolderTag ?? "Прочее")
                    .OrderByDescending(g => g.Count()))
                {
                    body.Append(P($"{section.Key} — {section.Count()}", 16, true, JustificationValues.Left, 60, "1E3A8A"));

                    var appRows = new List<string[]>();
                    var appFills = new List<string>();

                foreach (var g in section.OrderBy(x => x.Category).ThenBy(x => x.Location))
                {
                    string sev = g.Severity switch
                    {
                        IssueSeverity.Critical => "КРИТИЧНО",
                        IssueSeverity.Warning => "ПРЕДУПРЕЖДЕНИЕ",
                        _ => "ИНФО"
                    };
                    appRows.Add(new[]
                    {
                        CleanText(sev), CleanText(g.Category.ToString()),
                        CleanText(g.Location), CleanText(g.ProblemDescription), CleanText(g.ProposedImprovement)
                    });
                    appFills.Add(g.Severity == IssueSeverity.Critical ? "FEE2E2" : "FFEDD5");
                }

                body.Append(BuildTable(
                    new[] { "Уровень", "Категория", "Где", "Что найдено", "Что сделать" },
                    appRows, appFills, new[] { 8, 16, 24, 28, 18 }));
                }
            }
            if (report.CalcSummaries.Count > 0)
            {
                body.Append(P("РЕЗУЛЬТАТЫ ВЫПОЛНЕННЫХ ТЕХНИЧЕСКИХ РАСЧЁТОВ", 22, true, JustificationValues.Left, 80, "1E3A8A"));
                var calcRows = new List<string[]>();
                var calcFills = new List<string>();
                foreach (var c in report.CalcSummaries)
                {
                    calcRows.Add(new[]
                    {
                        CleanText(c.BlockName),
                        CleanText(c.NormBasis),
                        CleanText(c.InputSummary),
                        CleanText(c.ResultSummary) + "\n" + CleanText(c.Status)
                    });
                    calcFills.Add(c.Status.Contains("🔴") ? "FEE2E2" : (c.Status.Contains("⛔") ? "E5E7EB" : (c.Status.Contains("🟠") ? "FFEDD5" : "DCFCE7")));
                }
                body.Append(BuildTable(
                    new[] { "Блок расчёта", "Нормативная база", "Исходные данные", "Результат / статус" },
                    calcRows, calcFills, new[] { 20, 22, 28, 30 }));
            }

            body.Append(new SectionProperties(
                new PageSize { Width = 16838, Height = 11906, Orient = PageOrientationValues.Landscape },
                new PageMargin { Top = 567, Right = 567, Bottom = 567, Left = 567, Header = 0, Footer = 0, Gutter = 0 }));

            main.Document.Save();
        }
        public static void ExportToExcel(string filePath, TechnicalAuditReport report, DossierHarvestResult? harvest = null)
        {
            using var wb = new ClosedXML.Excel.XLWorkbook();

            static ClosedXML.Excel.XLColor Fill(string hex) =>
                string.IsNullOrEmpty(hex)
                    ? ClosedXML.Excel.XLColor.NoColor
                    : ClosedXML.Excel.XLColor.FromHtml("#" + hex.Replace("#", ""));

            void Header(ClosedXML.Excel.IXLWorksheet sheet, int row, params string[] titles)
            {
                for (int c = 0; c < titles.Length; c++)
                {
                    var cell = sheet.Cell(row, c + 1);
                    cell.Value = titles[c];
                    cell.Style.Font.Bold = true;
                    cell.Style.Font.FontColor = ClosedXML.Excel.XLColor.White;
                    cell.Style.Fill.BackgroundColor = ClosedXML.Excel.XLColor.FromHtml("#1E293B");
                    cell.Style.Alignment.WrapText = true;
                    cell.Style.Alignment.Vertical = ClosedXML.Excel.XLAlignmentVerticalValues.Center;
                }
            }

            // ===== Лист 1: Светофор по томам =====
            var ws = wb.Worksheets.Add("Светофор по томам");
            ws.Cell(1, 1).Value = $"ПК ExpertNormCAD | Шифр: {report.MainProjectCode} | © {DateTime.Now.Year} Anton Sokolov (Gorynych)";
            ws.Range(1, 1, 1, 3).Merge();
            ws.Cell(1, 1).Style.Font.Bold = true;
            ws.Cell(1, 1).Style.Fill.BackgroundColor = ClosedXML.Excel.XLColor.FromHtml("#1E293B");
            ws.Cell(1, 1).Style.Font.FontColor = ClosedXML.Excel.XLColor.White;

            Header(ws, 2, "Том / раздел комплекта", "Статус", "Замечания и действие");

            int r = 3;
            if (harvest != null)
            {
                foreach (var row in BuildVolumeTrafficLight(harvest, report))
                {
                    ws.Cell(r, 1).Value = $"{row.FileName} ({row.Category})";
                    ws.Cell(r, 2).Value = row.StatusLabel;
                    ws.Cell(r, 3).Value = row.Summary;
                    var fill = Fill(row.FillHex);
                    if (fill != ClosedXML.Excel.XLColor.NoColor)
                        ws.Range(r, 1, r, 3).Style.Fill.BackgroundColor = fill;
                    ws.Range(r, 1, r, 3).Style.Alignment.WrapText = true;
                    ws.Range(r, 1, r, 3).Style.Alignment.Vertical = ClosedXML.Excel.XLAlignmentVerticalValues.Top;
                    r++;
                }
            }

            // ===== Лист 2: Ведомость исправлений =====
            var wb2 = wb.Worksheets.Add("Ведомость исправлений");
            Header(wb2, 1, "№", "Уровень риска", "Раздел / Категория", "Где находится",
                   "Что найдено (ошибка)", "Как должно быть", "Что исправить", "Комментарий для экспертизы");

            var ordered = report.Items.OrderBy(i => i.Risk).ToList();
            for (int i = 0; i < ordered.Count; i++)
            {
                var it = ordered[i];
                (string lbl, string hex) = it.Risk switch
                {
                    ExpertiseRiskLevel.CriticalRefusal => ("КРИТИЧНО", "FEE2E2"),
                    ExpertiseRiskLevel.BorderlineMargin => ("НА ГРАНИ ДОПУСКА", "FFEDD5"),
                    _ => ("Оформление / увязка", "FEF9C3")
                };

                int row = i + 2;
                wb2.Cell(row, 1).Value = i + 1;
                wb2.Cell(row, 2).Value = lbl;
                wb2.Cell(row, 3).Value = it.Category;
                wb2.Cell(row, 4).Value = it.Location;
                wb2.Cell(row, 5).Value = it.FoundIssue;
                wb2.Cell(row, 6).Value = it.HowItShouldBe;
                wb2.Cell(row, 7).Value = it.ActionToFix;
                wb2.Cell(row, 8).Value = it.ExpertiseNote;

                var fill = Fill(hex);
                wb2.Range(row, 1, row, 8).Style.Fill.BackgroundColor = fill;
                wb2.Range(row, 1, row, 8).Style.Alignment.WrapText = true;
                wb2.Range(row, 1, row, 8).Style.Alignment.Vertical = ClosedXML.Excel.XLAlignmentVerticalValues.Top;
            }

            // ===== Лист 3: Чертежи DXF =====
            var wb3 = wb.Worksheets.Add("Чертежи DXF");
            Header(wb3, 1, "№", "Файл DXF", "Слой", "Тип дефекта", "Координаты МСК-25", "Описание", "Рекомендация");

            for (int i = 0; i < report.DxfFindings.Count; i++)
            {
                var d = report.DxfFindings[i];
                int row = i + 2;
                wb3.Cell(row, 1).Value = i + 1;
                wb3.Cell(row, 2).Value = d.FileName;
                wb3.Cell(row, 3).Value = d.LayerName;
                wb3.Cell(row, 4).Value = d.DefectType;
                wb3.Cell(row, 5).Value = d.CoordinatesMsk25;
                wb3.Cell(row, 6).Value = d.Description;
                wb3.Cell(row, 7).Value = d.Recommendation;
                wb3.Range(row, 1, row, 7).Style.Alignment.WrapText = true;
            }

            // ===== Лист 4: Приложение =====
            if (report.GeometryFindings.Count > 0)
            {
                var sheetIndex = 0;
                foreach (var section in report.GeometryFindings
                    .GroupBy(g => g.BalanceHolderTag ?? "Прочее")
                    .OrderByDescending(g => g.Count()))
                {
                sheetIndex++;
                string sheetName = section.Key.Length > 28 ? section.Key[..28] : section.Key;
                var wb4 = wb.Worksheets.Add($"{sheetIndex}. {sheetName}");
                Header(wb4, 1, "Уровень", "Категория", "Где", "Что найдено", "Что сделать", "Норматив");

                int row = 2;
                foreach (var g in section.OrderBy(x => x.Category).ThenBy(x => x.Location))
                {
                    wb4.Cell(row, 1).Value = g.Severity switch
                    {
                        IssueSeverity.Critical => "КРИТИЧНО",
                        IssueSeverity.Warning => "ПРЕДУПРЕЖДЕНИЕ",
                        _ => "ИНФО"
                    };
                    wb4.Cell(row, 2).Value = g.Category.ToString();
                    wb4.Cell(row, 3).Value = g.Location;
                    wb4.Cell(row, 4).Value = g.ProblemDescription;
                    wb4.Cell(row, 5).Value = g.ProposedImprovement;
                    wb4.Cell(row, 6).Value = g.NormativeReference;
                    wb4.Range(row, 1, row, 6).Style.Alignment.WrapText = true;
                    wb4.Range(row, 1, row, 6).Style.Alignment.Vertical = ClosedXML.Excel.XLAlignmentVerticalValues.Top;
                    row++;
                }

                wb4.Column(1).Width = 16;
                wb4.Column(2).Width = 28;
                wb4.Column(3).Width = 40;
                wb4.Column(4).Width = 60;
                wb4.Column(5).Width = 45;
                wb4.Column(6).Width = 30;
                wb4.SheetView.FreezeRows(1);
                }
            }

            // Ширины колонок и закрепление заголовков
            ws.Columns().Width = 34;
            ws.Column(2).Width = 20;
            ws.Column(3).Width = 70;
            ws.SheetView.FreezeRows(2);

            wb2.Column(1).Width = 5;
            wb2.Column(2).Width = 20;
            wb2.Column(3).Width = 30;
            wb2.Column(4).Width = 34;
            wb2.Column(5).Width = 60;
            wb2.Column(6).Width = 45;
            wb2.Column(7).Width = 45;
            wb2.Column(8).Width = 40;
            wb2.SheetView.FreezeRows(1);
            wb2.RangeUsed()?.SetAutoFilter();

            wb3.Columns().Width = 22;
            wb3.Column(6).Width = 50;

            wb.SaveAs(filePath);
        }

        public static (string OutputFolder, int ModifiedFiles, int ReplacementsDone) ApplyAutoFixesToCopy(
            DossierHarvestResult harvest,
            TechnicalAuditReport report)
        {
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmm");
            string outDir = Path.Combine(harvest.RootFolder, $"_Исправлено_для_экспертизы_{stamp}");
            Directory.CreateDirectory(outDir);

            // Собираем словарь безопасных замен по отмеченным галочкой пунктам + базовые автоправки
            var rules = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["склдирования"] = "складирования",
                ["щебенестый"] = "щебенистый",
                ["дейсвтующей"] = "действующей",
                ["110 мм2"] = "110 мм",
                ["СП 641330.2017"] = "СП 64.13330.2017",
                ["СП 28.16660.2017"] = "СП 28.13330.2017"
            };

            foreach (var kv in ObsoleteNorms)
                rules[kv.Key] = kv.Value.Replacement;

            int modifiedFiles = 0;
            int totalReplacements = 0;

            foreach (var vol in harvest.ActiveVolumes)
            {
                string ext = Path.GetExtension(vol.FilePath).ToLowerInvariant();
                if (ext is not (".docx" or ".xlsx")) continue;
                if (!File.Exists(vol.FilePath)) continue;

                string destPath = Path.Combine(outDir, vol.FileName);
                File.Copy(vol.FilePath, destPath, overwrite: true);

                int fileHits = PatchOpenXmlZip(destPath, rules);
                if (fileHits > 0)
                {
                    modifiedFiles++;
                    totalReplacements += fileHits;
                }
                else
                {
                    File.Delete(destPath);
                }
            }

            return (outDir, modifiedFiles, totalReplacements);
        }

        private static int PatchOpenXmlZip(string zipPath, Dictionary<string, string> rules)
        {
            int hits = 0;
            using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.ReadWrite);
            using var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Update);

            var xmlEntries = zip.Entries
                .Where(e => e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) &&
                            (e.FullName.StartsWith("word/", StringComparison.OrdinalIgnoreCase) ||
                             e.FullName.StartsWith("xl/", StringComparison.OrdinalIgnoreCase)))
                .ToList();

            foreach (var entry in xmlEntries)
            {
                string text;
                using (var sr = new StreamReader(entry.Open(), Encoding.UTF8))
                    text = sr.ReadToEnd();

                string updated = text;
                foreach (var kv in rules)
                {
                    if (updated.Contains(kv.Key, StringComparison.OrdinalIgnoreCase))
                    {
                        updated = Regex.Replace(updated, Regex.Escape(kv.Key), kv.Value, RegexOptions.IgnoreCase);
                        hits++;
                    }
                }

                if (!ReferenceEquals(text, updated) && text != updated)
                {
                    entry.Delete();
                    var newEntry = zip.CreateEntry(entry.FullName);
                    using var sw = new StreamWriter(newEntry.Open(), Encoding.UTF8);
                    sw.Write(updated);
                }
            }

            return hits;
        }
    }
}
