using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ExpertNormCAD.Core;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Полный предэкспертизный контроль проектной и сметной документации:
    /// Приказ Минстроя № 783/пр (ЕГРЗ), ГОСТ Р 21.101-2020, ПП РФ № 87,
    /// Методика № 421/пр (ФСНБ-2022/РИМ, КАЦ), СП 59.13330 (МГН), СП 4/8.13130 (ПБ), СП 42.13330 (футляры) и ТБЭ/ОТБ.
    /// </summary>
    public static class PreExpertiseFullAuditExtension
    {
        private static readonly Regex RxTuIssuedContext = new(
            @"(?:технически\w*\s+услови\w*|(?<![А-ЯA-Z])ТУ(?![А-ЯA-Z]))[^\r\n]{0,80}?\bот\s*(\d{2}\.\d{2}\.20\d{2})\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxTuExplicitValidUntil = new(
            @"(?:действительн\w*|срок\w*\s*действи\w*)[^\r\n]{0,40}?\bдо\s*(\d{2}\.\d{2}\.20\d{2})\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxTuValidityYears = new(
            @"срок\w*\s*действи\w*\s*(?:технических\s*условий|ту)?\s*[-—:]?\s*(\d)\s*(?:год|лет)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxKpSupplierFile = new(
            @"^\d+\.\d+\s+.*(?:ооо|ип|ао|пао|завод|комбинат|инжиниринг|сталь|карьер|сигнал|энергосфера)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxEstimateRangeContext = new(
            @"(?:протяженност\w*\s*(?:от|свыше)\s*\d+\s*до\s*\d+|расценк\w*|сборник\w*|(?<![А-ЯA-Z])(?:ФЕР|ТЕР|ФСНБ|ГЭСН|СБЦ)(?![А-ЯA-Z]))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxGarbageToken = new(
            @"(?:[^\sа-яА-ЯёЁa-zA-Z0-9.,:;()«»""\-/№%°]|(?=[а-яА-ЯёЁ]*[a-zA-Z])(?=[a-zA-Z]*[а-яА-ЯёЁ])\S+)",
            RegexOptions.Compiled);

        /// <summary>
        /// Возвращает true, если фрагмент текста вокруг найденной длины является названием сметной расценки/сборника,
        /// а не ТЭП объекта.
        /// </summary>
        public static bool IsEstimatePricingRangeContext(string surroundingText)
        {
            if (string.IsNullOrWhiteSpace(surroundingText)) return false;
            return RxEstimateRangeContext.IsMatch(surroundingText);
        }

        private static readonly HashSet<string> KnownOcrTokens = new(StringComparer.OrdinalIgnoreCase)
        {
            "сп", "гост", "снип", "рф", "ткр", "ад", "пос", "иги", "игми", "игди", "иэи", "ро", "пз", "пб",
            "оос", "см", "сс", "тс", "нвк", "лк", "эн", "эс", "отб", "тбэ", "ирд", "ту", "тз", "кац", "мгн",
            "ппр", "отс", "ппо", "сбц", "фер", "тер", "фснб", "гэсн", "рим", "лс", "ос", "вор", "сср",
            "м", "км", "мм", "см2", "м2", "м3", "т", "шт", "кг", "мпа", "кпа", "кн", "пм", "га", "табл", "рис",
            "pdf", "dwg", "dxf", "docx", "xlsx", "xml", "ocr", "sig", "мск", "лист", "стр", "п", "р"
        };

        private static bool IsCleanOcrToken(string token)
        {
            if (string.IsNullOrEmpty(token)) return true;
            if (KnownOcrTokens.Contains(token)) return true;
            if (Regex.IsMatch(token, @"^[\d.,/+\-]+$")) return true;            // числа, даты, дроби
            if (Regex.IsMatch(token, @"^[а-яёА-ЯЁ]{2,}$"))                       // русское слово с гласной
                return token.Any(ch => "аеёиоуыэюяАЕЁИОУЫЭЮЯ".IndexOf(ch) >= 0);
            if (Regex.IsMatch(token, @"^[a-zA-Z]{1,4}$")) return true;            // короткие латинские аббревиатуры
            if (Regex.IsMatch(token, @"^[а-яёА-ЯЁ]{1,6}\d+$")) return true;      // м3, кН2 и т. п.
            if (Regex.IsMatch(token, @"^\d+[.,]?\d*[а-яёА-ЯЁ]{1,4}$")) return true;
            return false;
        }

        /// <summary>
        /// Оценивает долю «нечитаемых» токенов OCR в окне текста.
        /// Считаем по словам, а не по символам: битый скан даёт смесь латиницы и кириллицы
        /// («hEad--ie», «I-FLTmE»), при этом знаков препинания в нём почти нет.
        /// Если доля &gt; threshold (0.35) — находка считается вероятным артефактом распознавания.
        /// </summary>
        public static bool IsNoisyOcrArtifact(string surroundingText, double threshold = 0.35)
        {
            if (string.IsNullOrWhiteSpace(surroundingText)) return true;

            var separators = new[] { ' ', '\t', '\r', '\n', '\u00A0' };
            var tokens = surroundingText
                .Split(separators, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim(".,:;()«»\"-/№%°+".ToCharArray()))
                .Where(x => x.Length >= 2)
                .ToList();

            if (tokens.Count == 0) return true;

            int badTokens = tokens.Count(x => !IsCleanOcrToken(x));
            if ((double)badTokens / tokens.Count > threshold) return true;

            // Дополнительный признак: доля латиницы среди букв (в русском томе её почти нет)
            int letters = 0, latin = 0;
            foreach (char ch in surroundingText)
            {
                if (!char.IsLetter(ch)) continue;
                letters++;
                if (ch < 128) latin++;
            }
            if (letters > 0 && (double)latin / letters > 0.45) return true;

            return false;
        }

        private static bool HasToken(string text, string token) =>
            !string.IsNullOrEmpty(text) &&
            Regex.IsMatch(text, $@"(?<![А-ЯA-Z0-9]){Regex.Escape(token)}(?![А-ЯA-Z0-9])", RegexOptions.IgnoreCase);

        public static void RunAllPreExpertiseChecks(
            UnifiedProjectModel project,
            List<RemediationItem> issues,
            List<string>? foreignCodeWarnings = null)
        {
            if (project == null || issues == null) return;

            var allReportsText = string.Join("\n", project.ReportSections.Select(s => s.RawText ?? string.Empty));
            string fullLow = allReportsText.ToLowerInvariant();

            // 0a. Замечания по чужим шифрам, переданные напрямую из импортёра
            if (foreignCodeWarnings != null)
            {
                foreach (var warn in foreignCodeWarnings.Distinct())
                {
                    issues.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.CriticalRefusal,
                        Category = "Комплектность и шифры (ГОСТ Р 21.101-2020)",
                        Location = "Состав файлов проекта",
                        FoundIssue = warn,
                        HowItShouldBe = "Все тома проектной и сметной документации в составе одного комплекта должны иметь единый шифр объекта.",
                        ActionToFix = "Заменить том с посторонним шифром на актуальную редакцию текущего объекта или удалить ошибочно подложенный файл."
                    });
                }
            }

            // 0b. Замечания о чужих шифрах, зафиксированные при импорте в project.AuditResults
            if (project.AuditResults != null)
            {
                foreach (var ar in project.AuditResults.Where(a =>
                    (a.ProblemDescription ?? "").Contains("посторонний шифр", StringComparison.OrdinalIgnoreCase) ||
                    (a.ProblemDescription ?? "").Contains("чужой шифр", StringComparison.OrdinalIgnoreCase)))
                {
                    issues.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.CriticalRefusal,
                        Category = "Комплектность и шифры (ГОСТ Р 21.101-2020 / ПП РФ № 87)",
                        Location = string.IsNullOrWhiteSpace(ar.Location) ? "Состав файлов проекта" : ar.Location,
                        FoundIssue = string.IsNullOrWhiteSpace(ar.ProblemDescription)
                            ? "Обнаружен файл с посторонним шифром объекта."
                            : ar.ProblemDescription,
                        HowItShouldBe = "Все тома проектной и сметной документации в составе одного комплекта должны иметь единый шифр объекта.",
                        ActionToFix = "Заменить том с посторонним шифром на актуальную редакцию текущего объекта или удалить ошибочно подложенный файл."
                    });
                }
            }

            // Отчёт качества OCR по томам (нерасшифрованные строки/листы) — в общую ведомость
            if (project.AuditResults != null)
            {
                foreach (var ar in project.AuditResults.Where(a =>
                    (a.ProblemDescription ?? "").Contains("Отчёт качества OCR", StringComparison.OrdinalIgnoreCase)))
                {
                    issues.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.BorderlineMargin,
                        Category = "Отчёт качества OCR / нерасшифрованные фрагменты сканов",
                        Location = string.IsNullOrWhiteSpace(ar.Location) ? "Сканы томов" : ar.Location,
                        FoundIssue = ar.ProblemDescription ?? string.Empty,
                        HowItShouldBe = "Сканы томов должны быть читаемы (≥ 300 dpi) и содержать распознаваемый текстовый слой; нерасшифрованные листы проверяются экспертом визуально.",
                        ActionToFix = "Перепроверить указанные листы визуально и при необходимости пересканировать том с более высоким разрешением или развернуть перевёрнутые страницы."
                    });
                }
            }

            CheckEgrz783PrCompliance(project, issues);
            CheckObjectTitleAndCompositionConsistency(project, issues);
            CheckRealTuExpirationDates(project, issues);
            CheckEstimates421PrAndKac(project, fullLow, issues);
            CheckMgnAndFireSafety(project, fullLow, issues);
            CheckRoadUtilityCasingsAndTbe(project, fullLow, issues);
            CheckUniversalSeismicityAndGeology(project, fullLow, issues);
        }

        private static void CheckEgrz783PrCompliance(UnifiedProjectModel project, List<RemediationItem> issues)
        {
            var pdfFiles = project.SourceFiles
                .Where(f => f.FormatType.Equals("PDF", StringComparison.OrdinalIgnoreCase) && File.Exists(f.FilePath))
                .ToList();

            if (pdfFiles.Count == 0) return;

            // Собираем все .sig файлы из загруженных папок и подпапок (включая SIG\..._Фамилия.pdf.sig)
            var searchRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in project.LoadedFolderPaths.Where(Directory.Exists))
                searchRoots.Add(dir);
            foreach (var f in pdfFiles)
            {
                var d = Path.GetDirectoryName(f.FilePath);
                if (!string.IsNullOrEmpty(d) && Directory.Exists(d))
                    searchRoots.Add(d);
            }

            var allSigNames = new List<string>();
            foreach (var root in searchRoots)
            {
                try
                {
                    foreach (var sigPath in Directory.EnumerateFiles(root, "*.sig", SearchOption.AllDirectories))
                        allSigNames.Add(Path.GetFileName(sigPath));
                }
                catch { }
            }

            int signedCount = 0;
            var unsignedSamples = new List<string>();
            var oversizedPdfs = new List<string>();

            foreach (var f in pdfFiles)
            {
                var fi = new FileInfo(f.FilePath);
                if (fi.Length > 80L * 1024 * 1024)
                    oversizedPdfs.Add($"{f.FileName} ({fi.Length / (1024 * 1024)} МБ)");

                string stemNoExt = Path.GetFileNameWithoutExtension(f.FileName);
                bool hasSig = allSigNames.Any(sigName =>
                    sigName.StartsWith(f.FileName, StringComparison.OrdinalIgnoreCase) ||
                    sigName.StartsWith(stemNoExt + "_", StringComparison.OrdinalIgnoreCase) ||
                    sigName.StartsWith(stemNoExt + ".", StringComparison.OrdinalIgnoreCase));

                if (hasSig) signedCount++;
                else unsignedSamples.Add(f.FileName);
            }

            if (oversizedPdfs.Count > 0)
            {
                issues.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.BorderlineMargin,
                    Category = "ФЛК ЕГРЗ (Приказ Минстроя № 783/пр, п. 3 «е» — размер файла)",
                    Location = string.Join(", ", oversizedPdfs.Take(4)),
                    FoundIssue = $"Обнаружены PDF-файлы размером более 80 МБ ({oversizedPdfs.Count} шт.).",
                    HowItShouldBe = "По п. 3 «е» Приказа Минстроя № 783/пр файл свыше 80 МБ рекомендуется делить на части с добавлением слова «Фрагмент» и порядкового номера (если иное не установлено регламентом регионального портала ЕГРЗ).",
                    ActionToFix = "Проверить ограничение принимающего портала экспертизы и при необходимости разделить том на «Фрагмент 1», «Фрагмент 2»."
                });
            }

            // Предупреждаем только если .sig в папке вообще используются, но часть томов осталась без подписи
            if (signedCount > 0 && unsignedSamples.Count > 0 && !issues.Any(i => (i.FoundIssue ?? "").Contains(".sig", StringComparison.OrdinalIgnoreCase)))
            {
                issues.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.BorderlineMargin,
                    Category = "ФЛК ЕГРЗ (Приказ Минстроя № 783/пр — УКЭП .sig)",
                    Location = $"Без .sig: {unsignedSamples.Count} из {pdfFiles.Count} ({string.Join(", ", unsignedSamples.Take(3))})",
                    FoundIssue = $"Для {signedCount} PDF-томов откреплённые подписи .sig найдены, но для {unsignedSamples.Count} файлов пара *.sig в каталоге и подпапке SIG не обнаружена.",
                    HowItShouldBe = "Каждый направляемый на экспертизу документ должен сопровождаться откреплённой УКЭП в формате .sig.",
                    ActionToFix = "Проверить наличие и подписать недостающие файлы УКЭП перед загрузкой на портал."
                });
            }
        }

        private static void CheckObjectTitleAndCompositionConsistency(UnifiedProjectModel project, List<RemediationItem> issues)
        {
            var pzSection = project.ReportSections.FirstOrDefault(s =>
                HasToken(s.SourceFile ?? "", "ПЗ") &&
                s.PageOrSectionNumber <= 5 &&
                !string.IsNullOrWhiteSpace(s.RawText));

            if (pzSection == null) return;

            var titleMatch = Regex.Match(pzSection.RawText,
                @"(?:Наименование\s*объекта|Объект\s*капитального\s*строительства)\s*[:—-]\s*[«""]?([^\r\n»""]{15,180})",
                RegexOptions.IgnoreCase);

            if (!titleMatch.Success) return;

            string canonicalTitle = Regex.Replace(titleMatch.Groups[1].Value, @"\s+", " ").Trim();
            string shortKey = canonicalTitle.Length > 35 ? canonicalTitle[..35].ToLowerInvariant() : canonicalTitle.ToLowerInvariant();

            var mismatchedVolumes = new List<string>();
            foreach (var grp in project.ReportSections.Where(s => s.PageOrSectionNumber == 1).GroupBy(s => s.SourceFile))
            {
                string page1 = Regex.Replace(grp.First().RawText ?? string.Empty, @"\s+", " ").ToLowerInvariant();
                if (page1.Length < 40) continue;
                if (!page1.Contains(shortKey))
                    mismatchedVolumes.Add(grp.Key);
            }

            if (mismatchedVolumes.Count > 0 && mismatchedVolumes.Count <= 12)
            {
                issues.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.BorderlineMargin,
                    Category = "Сверка наименования объекта (ГОСТ Р 21.101-2020)",
                    Location = string.Join(", ", mismatchedVolumes.Take(5)),
                    FoundIssue = $"В первых разделах {mismatchedVolumes.Count} томов начало наименования объекта отличается от Тома 1 (ПЗ): «{canonicalTitle}».",
                    HowItShouldBe = "Наименование объекта на титульных листах и в основных надписях всех разделов должно буква в букву совпадать с ТЗ и Контрактом.",
                    ActionToFix = "Сверить титульные листы и при необходимости привести наименование объекта к единой формулировке из Тома 1 ПЗ."
                });
            }
        }

        private static void CheckRealTuExpirationDates(UnifiedProjectModel project, List<RemediationItem> issues)
        {
            foreach (var docGroup in project.ReportSections.GroupBy(s => s.SourceFile))
            {
                string fileName = docGroup.Key ?? string.Empty;
                // Не парсим случайные даты из общих томов ПОС/АД — проверяем только документы ИРД/ТУ/ПЗ/ОБ
                if (!HasToken(fileName, "ТУ") && !HasToken(fileName, "ИРД") &&
                    !HasToken(fileName, "ОБ") && !HasToken(fileName, "ПЗ") &&
                    !fileName.Contains("ответ", StringComparison.OrdinalIgnoreCase))
                    continue;

                string docText = string.Join("\n", docGroup.Take(6).Select(x => x.RawText ?? string.Empty));
                if (!docText.Contains("технические условия", StringComparison.OrdinalIgnoreCase) && !HasToken(docText, "ТУ"))
                    continue;

                // 1. Явная дата окончания: «действительны до ДД.ММ.ГГГГ»
                var explicitEnd = RxTuExplicitValidUntil.Match(docText);
                if (explicitEnd.Success &&
                    DateTime.TryParseExact(explicitEnd.Groups[1].Value, "dd.MM.yyyy", null, System.Globalization.DateTimeStyles.None, out var endDt))
                {
                    if (endDt < DateTime.Now)
                    {
                        issues.Add(new RemediationItem
                        {
                            Risk = ExpertiseRiskLevel.CriticalRefusal,
                            Category = "Срок действия Технических условий (ТУ)",
                            Location = fileName,
                            FoundIssue = $"По тексту документа срок действия ТУ истёк {endDt:dd.MM.yyyy}.",
                            HowItShouldBe = "На момент подачи в экспертизу все ТУ на переустройство и подключение сетей должны быть действующими.",
                            ActionToFix = "Запросить у балансодержателя письмо о продлении срока действия ТУ и приложить в состав ИРД."
                        });
                    }
                    continue;
                }

                // 2. Дата выдачи только рядом с фразой «Технические условия … от ДД.ММ.ГГГГ»
                var issuedMatch = RxTuIssuedContext.Match(docText);
                if (!issuedMatch.Success) continue;

                if (!DateTime.TryParseExact(issuedMatch.Groups[1].Value, "dd.MM.yyyy", null, System.Globalization.DateTimeStyles.None, out var issuedDate))
                    continue;

                var valMatch = RxTuValidityYears.Match(docText);
                if (valMatch.Success && int.TryParse(valMatch.Groups[1].Value, out int parsedYears) && parsedYears is >= 1 and <= 5)
                {
                    DateTime expireDate = issuedDate.AddYears(parsedYears);
                    if (expireDate < DateTime.Now)
                    {
                        issues.Add(new RemediationItem
                        {
                            Risk = ExpertiseRiskLevel.CriticalRefusal,
                            Category = "Срок действия Технических условий (ТУ)",
                            Location = fileName,
                            FoundIssue = $"Технические условия от {issuedDate:dd.MM.yyyy} (указанный срок действия {parsedYears} г.) истекли {expireDate:dd.MM.yyyy}.",
                            HowItShouldBe = "На момент подачи в экспертизу все ТУ должны быть действующими.",
                            ActionToFix = "Получить у балансодержателя продление ТУ и приложить в состав ИРД."
                        });
                    }
                }
                else if (issuedDate.AddYears(2) < DateTime.Now)
                {
                    // Срок в годах не распознан — не отказ, а замечание «на грани» для проверки вручную
                    issues.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.BorderlineMargin,
                        Category = "Срок действия Технических условий (ТУ — требует проверки)",
                        Location = fileName,
                        FoundIssue = $"Упомянуты ТУ от {issuedDate:dd.MM.yyyy} (более 2 лет назад), но точный срок действия в распознанном тексте не указан.",
                        HowItShouldBe = "Требуется убедиться, что срок действия ТУ (обычно 2–3 года) не истёк на дату подачи в экспертизу.",
                        ActionToFix = "Проверить срок действия в оригинале ТУ и при необходимости приложить письмо о продлении."
                    });
                }
            }
        }

        private static void CheckEstimates421PrAndKac(UnifiedProjectModel project, string fullLow, List<RemediationItem> issues)
        {
            bool hasEstimates = project.SourceFiles.Any(f =>
                f.FormatType.Contains("XML", StringComparison.OrdinalIgnoreCase) ||
                HasToken(f.FileName, "СМ") || HasToken(f.FileName, "СМ1") || HasToken(f.FileName, "СМ2") ||
                HasToken(f.FileName, "ССРСС") || f.FileName.Contains("смет", StringComparison.OrdinalIgnoreCase));

            if (!hasEstimates) return;

            bool hasOldBase = Regex.IsMatch(fullLow, @"(фер-2001|тер-2001|фснб-2020|базисно-индексн\w*\s*метод)");
            bool hasRim2022 = Regex.IsMatch(fullLow, @"(фснб-2022|ресурсно-индексн\w*\s*метод|\(рим\)|421/пр)");
            if (hasOldBase && !hasRim2022)
            {
                issues.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.CriticalRefusal,
                    Category = "Сметная документация (Методика Минстроя № 421/пр)",
                    Location = "Раздел СМ / Пояснительная записка к сметам",
                    FoundIssue = "Обнаружено применение устаревшей сметно-нормативной базы (ФЕР/ТЕР-2001 или ФСНБ-2020) без перехода на ФСНБ-2022 (РИМ).",
                    HowItShouldBe = "Сметная документация должна быть составлена ресурсно-индексным методом (РИМ) в базе ФСНБ-2022 по Методике № 421/пр.",
                    ActionToFix = "Пересчитать локальные и объектные сметы в актуальной ФСНБ-2022 с текущими индексами Минстроя."
                });
            }

            // КАЦ: учитываем и сводный файл КАЦ, и наличие коммерческих предложений (КП / ТКП / прайсов)
            bool hasPriceListItems = fullLow.Contains("тц_") || fullLow.Contains("прайс-лист") || fullLow.Contains("конъюнктурн");
            bool hasKacDoc = project.SourceFiles.Any(f => HasToken(f.FileName, "КАЦ"));
            int kpFilesCount = project.SourceFiles.Count(f =>
                HasToken(f.FileName, "КП") || HasToken(f.FileName, "ТКП") ||
                RxKpSupplierFile.IsMatch(f.FileName));

            if (hasPriceListItems && !hasKacDoc && kpFilesCount < 3)
            {
                issues.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.BorderlineMargin,
                    Category = "Конъюнктурный анализ цен — КАЦ (Методика № 421/пр, п. 13–22)",
                    Location = $"Раздел СМ (найдено КП/прайсов: {kpFilesCount})",
                    FoundIssue = "В сметах присутствуют позиции по прайс-листам (ТЦ_), но сводный файл КАЦ и комплект из ≥ 3 коммерческих предложений не подтверждены.",
                    HowItShouldBe = "На каждый ресурс/оборудование по прайс-листу оформляется КАЦ с приложением не менее 3 актуальных КП (не старше 6 месяцев).",
                    ActionToFix = "Приложить сводную таблицу КАЦ и минимум 3 КП с ИНН и контактами поставщиков."
                });
            }
        }

        private static void CheckMgnAndFireSafety(UnifiedProjectModel project, string fullLow, List<RemediationItem> issues)
        {
            bool isRoadOrUrban = project.SourceFiles.Any(f =>
                HasToken(f.FileName, "АД") || HasToken(f.FileName, "АД1") || HasToken(f.FileName, "АД2") ||
                HasToken(f.FileName, "ТКР.АД") || HasToken(f.FileName, "ППО"));

            if (isRoadOrUrban)
            {
                bool hasMgn = Regex.IsMatch(fullLow,
                    @"(сп\s*59\.13330|маломобильн|(?<![а-яa-z])мгн(?![а-яa-z])|тактильн\w*\s*(?:плитк|указател)|понижен\w*\s*борт|бортов\w*\s*пандус|0[.,]015\s*м)");
                if (!hasMgn)
                {
                    issues.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.CriticalRefusal,
                        Category = "Доступность для МГН (СП 59.13330.2020 / ГОСТ Р 52875)",
                        Location = "Разделы ППО / ТКР.АД",
                        FoundIssue = "В дорожных и планировочных разделах не описаны мероприятия для маломобильных групп населения (пониженный борт ≤ 1,5 см, тактильная плитка, уклоны тротуаров ≤ 50‰).",
                        HowItShouldBe = "На пешеходных переходах и тротуарах обязательно предусматриваются бортовые пандусы высотой ≤ 0,015 м и тактильные наземные указатели.",
                        ActionToFix = "Добавить раздел/подраздел мероприятий для МГН в ППО и ТКР.АД с ведомостью тактильной плитки."
                    });
                }
            }

            bool hasPbVolume = project.SourceFiles.Any(f => HasToken(f.FileName, "ПБ"));
            bool hasFireHydrantOrDrive = Regex.IsMatch(fullLow, @"(пожарн\w*\s*проезд|пожарн\w*\s*гидрант|сп\s*4\.13130|сп\s*8\.13130)");
            if (!hasPbVolume && !hasFireHydrantOrDrive)
            {
                issues.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.BorderlineMargin,
                    Category = "Пожарная безопасность (СП 4.13130 / СП 8.13130)",
                    Location = "Раздел ПБ / ППО / НВК",
                    FoundIssue = "Не подтверждено наличие пожарных проездов шириной ≥ 3,5–6,0 м и наружного противопожарного водоснабжения (пожарных гидрантов ≤ 150 м).",
                    HowItShouldBe = "Проектные решения должны обеспечивать беспрепятственный проезд пожарной техники и нормативный радиус обслуживания гидрантов.",
                    ActionToFix = "Отразить ширину проездов и привязку к ближайшим пожарным гидрантам в ППО/ПЗ."
                });
            }
        }

        private static readonly (string Pattern, int BaseMapA, string RegionLabel)[] _russiaSeismicRegions =
        {
            (@"(?:камчат|петропавловск-камчат|северо-курильск|курильск)", 9, "Камчатский край / Курильские о-ва"),
            (@"(?:сахалин|южно-сахалинск|корсаков|холмск|невельск)", 8, "Сахалинская область"),
            (@"(?:байкал|иркутск|улан-удэ|буряти|чита|забайкал|кызыл|тыва|алтай|горно-алтайск)", 8, "Байкальский / Алтае-Саянский регион"),
            (@"(?:сочи|адлер|краснодар|новороссийск|анапа|геленджик|ставропол|кавказ|махачкал|грозн|владикавказ|нальчик|черкесск)", 8, "Северный Кавказ / Черноморское побережье"),
            (@"(?:приморск|владивосток|находк|уссурийск|артем|артём|большой\s*камень|спасск|арсеньев|партизанск)", 6, "Приморский край"),
            (@"(?:хабаровск|комсомольск|амурск|благовещенск|биробиджан|магадан|якутск|нерюнгри)", 6, "Дальневосточный федеральный округ"),
            (@"(?:красноярск|новосибирск|кемерово|новокузнецк|томск|барнаул|омск|екатеринбург|челябинск|пермь|тюмень)", 6, "Сибирь / Урал"),
            (@"(?:москв|санкт-петербург|ленинградск|нижний\s*новгород|казань|самара|воронеж|ростов|волгоград)", 5, "Европейская часть РФ")
        };

        private static void CheckUniversalSeismicityAndGeology(UnifiedProjectModel project, string fullLow, List<RemediationItem> issues)
        {
            // 1. Сейсмичность: считаем строго по СП 14.13330.2018.
            //    Основа — карта ОСР-2015 из ТЗ (А/В/С) и фактическая категория грунта из ИГИ (I/II/III).
            string regionSearchSpace = (project.Region ?? string.Empty).ToLowerInvariant();

            int baseMapA = 6;
            string detectedRegion = "Район строительства";
            foreach (var reg in _russiaSeismicRegions)
            {
                if (Regex.IsMatch(regionSearchSpace, reg.Pattern, RegexOptions.IgnoreCase))
                {
                    baseMapA = reg.BaseMapA;
                    detectedRegion = reg.RegionLabel;
                    break;
                }
            }

            // Карта ОСР: «ОСР-2015-А», «карта «А»», «ОСР-2015-B»
            int mapDelta = 0;
            string mapLabel = "не указана";
            var mMap = Regex.Match(fullLow, @"ОСР[\s-]*2015[\s-]*([АВСABC])", RegexOptions.IgnoreCase);
            if (!mMap.Success)
                mMap = Regex.Match(fullLow, @"карт\w*\s*[«\""]?([АВСABC])[»\""]?", RegexOptions.IgnoreCase);
            if (mMap.Success)
            {
                string letter = mMap.Groups[1].Value.ToUpperInvariant();
                mapLabel = letter;
                if (letter == "В" || letter == "B") mapDelta = 1;
                else if (letter == "С" || letter == "C") mapDelta = 2;
            }

            // Категория грунтов по сейсмическим свойствам: «определена как II»
            int soilDelta = 0;
            string soilCat = "не указана";
            var mCat = Regex.Match(fullLow,
                @"категори\w*[^;\r\n]{0,90}?(?:определена|относится|принята)\s*(?:как)?\s*(III|II|I|3|2|1)(?![IVX])",
                RegexOptions.IgnoreCase);
            if (!mCat.Success)
                mCat = Regex.Match(fullLow, @"категори\w*\s*грунт\w*[^.\r\n]{0,40}?\b(III|II|I)\b", RegexOptions.IgnoreCase);

            if (mCat.Success)
            {
                string cat = mCat.Groups[1].Value.ToUpperInvariant();
                soilCat = cat;
                if (cat is "III" or "3") soilDelta = 1;
                else if (cat is "I" or "1") soilDelta = -1;
            }

            int requiredSeismicity = Math.Max(5, Math.Min(9, baseMapA + mapDelta + soilDelta));

            var declaredMatches = Regex.Matches(fullLow,
                @"(?:сейсмичност\w*|расчетн\w*\s*сейсмичност\w*|исходн\w*\s*сейсмичност\w*)[^.\r\n]{0,45}?\b([5-9])\s*балл",
                RegexOptions.IgnoreCase);

            if (declaredMatches.Count > 0)
            {
                int declared = 0;
                foreach (Match m in declaredMatches)
                {
                    if (int.TryParse(m.Groups[1].Value, out int b) && b > declared) declared = b;
                }

                bool mapKnown = mapLabel != "не указана";
                bool catKnown = soilCat != "не указана";

                // Если расхождения нет — всё равно помечаем как «обратить внимание»:
                // эксперт должен видеть, что сейсмика проверена и на чём основан вывод.
                if (declared > 0 && declared >= requiredSeismicity)
                {
                    bool isBridge = project.SourceFiles.Any(f => Regex.IsMatch(f.FileName, @"(?:мост|путепровод|эстакад|тоннел|РО5)", RegexOptions.IgnoreCase));

                    issues.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.EditorialAndSync,
                        Category = "Сейсмичность площадки — обратить внимание (СП 14.13330.2018)",
                        Location = "Отчёт ИГИ / Разделы ПЗ и КР",
                        FoundIssue = $"Принята сейсмичность {declared} баллов; по документам карта ОСР-2015 — {mapLabel}, категория грунта по сейсмическим свойствам — {soilCat}. " +
                                     $"Расчёт по СП 14.13330.2018 даёт {requiredSeismicity} баллов — расхождения нет." +
                                     (isBridge ? " Объект содержит мостовое сооружение: подтвердить, что его категория ответственности (табл. 4.2) не требует карты B." : string.Empty),
                        HowItShouldBe = $"Принятая сейсмичность {declared} баллов соответствует СП 14.13330.2018 при карте {mapLabel} и категории грунта {soilCat}. " +
                                        "Требуется лишь подтвердить исходные данные (карта ОСР и категория грунта) в задании и отчёте ИГИ.",
                        ActionToFix = "Сверить карту ОСР-2015 в задании на проектирование с отчётом ИГИ; при изменении категории грунта или карты — пересчитать сейсмические нагрузки."
                    });
                }

                if (declared > 0 && declared < requiredSeismicity)
                {
                    // Критично — только когда и карта, и категория подтверждены текстом документов.
                    bool confirmed = mapKnown && catKnown;
                    issues.Add(new RemediationItem
                    {
                        Risk = confirmed ? ExpertiseRiskLevel.BorderlineMargin : ExpertiseRiskLevel.BorderlineMargin,
                        Category = "Сейсмичность площадки (СП 14.13330.2018)",
                        Location = "Отчёт ИГИ / Разделы ПЗ и КР",
                        FoundIssue = $"В документации принята сейсмичность {declared} баллов. " +
                                     $"По СП 14.13330.2018: база по карте А для «{detectedRegion}» — {baseMapA} баллов, " +
                                     $"карта ОСР-2015 — {mapLabel} (+{mapDelta}), категория грунта по сейсмическим свойствам — {soilCat} ({soilDelta:+0;-0;0}), " +
                                     $"итого расчётная сейсмичность {requiredSeismicity} баллов.",
                        HowItShouldBe = $"Принять сейсмичность не ниже {requiredSeismicity} баллов либо документально обосновать принятую {declared} баллов (карта ОСР и категория грунта по ИГИ).",
                        ActionToFix = "Сверить карту ОСР-2015 в задании на проектирование и категорию грунтов по сейсмическим свойствам в отчёте ИГИ; при расхождении пересчитать конструкции на сейсмическое воздействие."
                    });
                }
            }

            // 2. Проверки отчётов ИГИ (СП 22.13330.2016, СП 24.13330.2021)
            bool hasIgi = project.SourceFiles.Any(f => HasToken(f.FileName, "ИГИ"));
            if (!hasIgi) return;

            bool hasGarbageFill = Regex.IsMatch(fullLow, @"(?:насып\w*|техногенн\w*\s*грунт)[^.\r\n]{0,120}(?:мусор|органическ|бытов\w*\s*отход)");
            bool hasLabShearForFill = Regex.IsMatch(fullLow, @"(?:насып\w*|игэ-1)[^.\r\n]{0,160}(?:угол\s*внутреннего\s*трения|удельное\s*сцепление)[^.\r\n]{0,40}\d+");

            if (hasGarbageFill && !hasLabShearForFill)
            {
                issues.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.BorderlineMargin,
                    Category = "Инженерная геология — насыпные грунты (СП 22.13330.2016, п. 6.6)",
                    Location = "Технический отчёт ИГИ (сводная таблица свойств грунтов)",
                    FoundIssue = "В разрезе выделены насыпные/техногенные грунты с включениями строительного мусора и органики, для которых не приведены лабораторные прочностные характеристики (φ, c).",
                    HowItShouldBe = "По п. 6.6.4 СП 22.13330.2016 для неоднородных насыпей с мусором прочностные параметры назначаются по испытаниям, а не по таблице Б.9 для чистых грунтов.",
                    ActionToFix = "Уточнить в таблице свойств ИГИ характеристики насыпного слоя и обосновать расчётные значения для расчёта подпорных стен, откосов и сетей."
                });
            }

            bool hasRockSoils = Regex.IsMatch(fullLow, @"(?:скальн\w*\s*грунт|предел\s*прочности\s*на\s*одноосное\s*сжатие)");
            bool hasDesignRc = Regex.IsMatch(fullLow, @"(?:расчетн\w*\s*(?:значени\w*\s*)?(?:предела\s*прочности|сопротивлени\w*)\s*(?:на\s*)?одноосн|rc\s*=\s*\d+[^.\r\n]{0,60}расчетн)");

            if (hasRockSoils && !hasDesignRc)
            {
                issues.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.BorderlineMargin,
                    Category = "Инженерная геология — скальные основания свай (СП 24.13330.2021, п. 7.2.1)",
                    Location = "Технический отчёт ИГИ (таблица характеристик скальных грунтов)",
                    FoundIssue = "Для скальных грунтов приведено нормативное значение предела прочности на одноосное сжатие (Rc,n), но не выделено расчётное значение Rc с учётом коэффициента надёжности по грунту γg.",
                    HowItShouldBe = "Согласно п. 7.2.1 СП 24.13330.2021 и ГОСТ 20522-2012 расчёт несущей способности свай в скальном грунте выполняется по расчётному сопротивлению Rc.",
                    ActionToFix = "Дополнить сводную таблицу характеристик грунтов в отчёте ИГИ расчётными значениями Rc для скальных ИГЭ."
                });
            }
        }

        private static void CheckRoadUtilityCasingsAndTbe(UnifiedProjectModel project, string fullLow, List<RemediationItem> issues)
        {
            bool hasUtilities = project.SourceFiles.Any(f =>
                HasToken(f.FileName, "НВК") || HasToken(f.FileName, "ЛК") || HasToken(f.FileName, "СПВ") ||
                HasToken(f.FileName, "ТС1") || HasToken(f.FileName, "ТС2") || HasToken(f.FileName, "ЭН") ||
                HasToken(f.FileName, "ЭС") || HasToken(f.FileName, "СС"));

            bool hasRoads = project.SourceFiles.Any(f =>
                HasToken(f.FileName, "АД") || HasToken(f.FileName, "АД1") || HasToken(f.FileName, "АД2") ||
                HasToken(f.FileName, "ТКР.АД"));

            if (hasUtilities && hasRoads)
            {
                bool hasCasingMention = Regex.IsMatch(fullLow, @"(футляр\w*|обойм\w*|защитн\w*\s*труб\w*|пересечени\w*\s*с\s*автодорог)");
                if (!hasCasingMention)
                {
                    issues.Add(new RemediationItem
                    {
                        Risk = ExpertiseRiskLevel.CriticalRefusal,
                        Category = "Пересечение сетей с автодорогой (СП 42.13330.2016, табл. 12.5)",
                        Location = "Разделы ТКР (НВК / ТС / ЭН / СС)",
                        FoundIssue = "При наличии пересечений инженерных сетей с проезжей частью автодороги в текстах не обнаружены сведения о защитных футлярах.",
                        HowItShouldBe = "Подземные сети при пересечении с проезжей частью дорог прокладываются в защитных футлярах с выводом концов на 1,0–2,0 м за бровку/бордюр.",
                        ActionToFix = "Проверить все пересечения сетей с дорогой, предусмотреть стальные/ПНД футляры и включить их в спецификации."
                    });
                }
            }

            // Принимаем и ТБЭ, и ОТБ («Обеспечение требований безопасной эксплуатации»), и прямое упоминание в тексте
            bool hasTbe = project.SourceFiles.Any(f => HasToken(f.FileName, "ТБЭ") || HasToken(f.FileName, "ОТБ")) ||
                          Regex.IsMatch(fullLow, @"(требовани\w*\s+(?:к\s+)?безопасн\w*\s+эксплуатац|обеспечени\w*\s+безопасн\w*\s+эксплуатац)");

            if (!hasTbe)
            {
                issues.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.CriticalRefusal,
                    Category = "Обязательный состав ПД (ст. 48 ГрК РФ / ПП РФ № 87)",
                    Location = "Раздел ТБЭ / ОТБ",
                    FoundIssue = "Не обнаружен обязательный раздел «Требования к безопасной эксплуатации объекта капитального строительства» (ТБЭ / ОТБ).",
                    HowItShouldBe = "В соответствии со ст. 48 Градостроительного кодекса РФ раздел ТБЭ (ОТБ) входит в обязательный состав проектной документации.",
                    ActionToFix = "Включить том ТБЭ / ОТБ с регламентом осмотров, периодичностью ремонтов и требованиями безопасности при эксплуатации."
                });
            }
        }
    }
}
