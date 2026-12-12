using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using UglyToad.PdfPig;

namespace ExpertNormCAD.Engines
{
    /// <summary>Разобранные из технического задания параметры объекта.</summary>
    public sealed class ObjectSpec
    {
        public string ObjectKind { get; set; } = "не определён";
        public string ObjectName { get; set; } = string.Empty;
        public double LengthMeters { get; set; }
        public string RoadCategory { get; set; } = string.Empty;
        public string District { get; set; } = string.Empty;
        public string SourceFile { get; set; } = string.Empty;
        public List<string> Notes { get; } = new List<string>();

        public bool HasLength => LengthMeters > 1.0;
    }

    /// <summary>Смета ПИР: разбивка по видам работ, всё в рублях.</summary>
    public sealed class PitEstimate
    {
        public double LengthMeters { get; set; }
        public double RightOfWayMeters { get; set; } = 25.0;
        public double SurveyAreaHa { get; set; }

        public int Boreholes { get; set; }
        public double BoreholeDepthM { get; set; } = 12.0;

        public double GeodesyCost { get; set; }
        public double DrillingCost { get; set; }
        public double LabCost { get; set; }
        public double ApprovalsCost { get; set; }
        public double DesignCost { get; set; }

        public double Total => GeodesyCost + DrillingCost + LabCost + ApprovalsCost + DesignCost;
        public double TotalThousand => Total / 1000.0;
    }

    /// <summary>Строка сметы ПИР: наименование, единица, количество и ставка. Количество и ставку можно менять.</summary>
    public sealed class PitLineItem
    {
        public bool Enabled { get; set; } = true;
        public string Group { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Unit { get; set; } = string.Empty;
        public double Quantity { get; set; }
        public double Rate { get; set; }
        public double Amount => Enabled ? Math.Round(Quantity * Rate, 0) : 0.0;
    }

    /// <summary>Строка матрицы задач: направление, кто отвечает и от какой организации.</summary>
    public sealed class TzTaskRow
    {
        public string Direction { get; set; } = string.Empty;
        public string Task { get; set; } = string.Empty;
        public string OrgType { get; set; } = "Наши";       // Наши / Субподряд / Согласующая
        public string Organization { get; set; } = string.Empty;
        public string Responsible { get; set; } = string.Empty;
        public string Contact { get; set; } = string.Empty;
        public int DueDays { get; set; } = 10;
        public string Status { get; set; } = "Не начато";
    }

    /// <summary>
    /// Мастер объекта по ТЗ: читает техническое задание (.docx / .pdf), вытаскивает вид объекта,
    /// протяжённость, категорию дороги и район, затем считает предварительную смету строго на ПИР.
    /// </summary>
    public static class ObjectWizardEngine
    {
        public static string LastRawText { get; private set; } = string.Empty;
        public static ObjectSpec LastSpec { get; private set; } = new ObjectSpec();

        /// <summary>Читает текст ТЗ из .docx или .pdf.</summary>
        public static string ReadSpecText(string filePath)
        {
            string ext = Path.GetExtension(filePath ?? string.Empty).ToLowerInvariant();
            try
            {
                if (ext == ".docx" || ext == ".docm")
                {
                    using var doc = WordprocessingDocument.Open(filePath, false);
                    var body = doc.MainDocumentPart?.Document?.Body;
                    if (body == null) return string.Empty;
                    var sb = new StringBuilder();
                    foreach (var p in body.Descendants<DocumentFormat.OpenXml.Wordprocessing.Paragraph>())
                        sb.AppendLine(p.InnerText);
                    return sb.ToString();
                }

                if (ext == ".pdf")
                {
                    using var pdf = PdfDocument.Open(filePath);
                    var sb = new StringBuilder();
                    foreach (var page in pdf.GetPages())
                        sb.AppendLine(page.Text);
                    return sb.ToString();
                }

                if (ext == ".txt" || ext == ".xml")
                    return File.ReadAllText(filePath);

                // Старый .doc (Word 97-2003) — бинарный формат. Читаем текст эвристически:
                // в документе он лежит цепочками UTF-16, этого достаточно для разбора ТЗ.
                if (ext == ".doc")
                    return ReadLegacyDoc(filePath);
            }
            catch
            {
                // битый или защищённый файл — вернём пусто, выше это обработают
            }
            return string.Empty;
        }

        /// <summary>
        /// Извлечение текста из старого .doc: в файле строки хранятся в UTF-16,
        /// вытаскиваем осмысленные цепочки символов. Форматирование теряется, содержание — нет.
        /// </summary>
        public static string ReadLegacyDoc(string filePath)
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(filePath);
                string unicode = Encoding.Unicode.GetString(bytes);
                var matches = Regex.Matches(unicode, @"[\u0400-\u04FFA-Za-z0-9 \.,;:\-\(\)/«»№%""']{20,}");
                var sb = new StringBuilder();
                foreach (Match m in matches) sb.AppendLine(m.Value.Trim());
                return sb.ToString();
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>Разбирает текст ТЗ и заполняет параметры объекта.</summary>
        public static ObjectSpec ParseSpec(string filePath)
        {
            string text = ReadSpecText(filePath);
            LastRawText = text;

            var spec = new ObjectSpec { SourceFile = Path.GetFileName(filePath ?? string.Empty) };
            if (string.IsNullOrWhiteSpace(text))
            {
                spec.Notes.Add("Текст ТЗ прочитать не удалось (пустой, защищённый или неизвестный формат).");
                LastSpec = spec;
                return spec;
            }

            string lower = text.ToLowerInvariant();

            // Название объекта — строка про реконструкцию/строительство
            foreach (var line in text.Split('\n'))
            {
                string t = line.Trim();
                if (t.Length < 15 || t.Length > 220) continue;
                if (Regex.IsMatch(t, @"(?i)(реконструкц|строительств|капитальн\w*\s+ремонт)"))
                {
                    spec.ObjectName = t;
                    break;
                }
            }

            // Вид объекта: считаем упоминания, а не берём первое совпадение —
            // иначе «путепровод» в перечне обследований превращает дорогу в мост.
            int roadHits = Regex.Matches(lower, @"дорог|улиц|проезд|тротуар|реконструкц\w*\s+ул").Count;
            int bridgeHits = Regex.Matches(lower, @"мост|путепровод|эстакад").Count;
            int netHits = Regex.Matches(lower, @"канализац|водопровод|ливнев|теплотрас|коммуникац|сетей|сети\b").Count;

            // Название объекта решает больше, чем частота слов: в ТЗ на реконструкцию улицы
            // слово «путепровод» встречается десятки раз в требованиях к обследованию,
            // и по частоте объект ошибочно становится мостом.
            bool nameSaysRoad = spec.ObjectName.Length > 0 &&
                Regex.IsMatch(spec.ObjectName, @"(?i)дорог|улиц|проезд|шоссе|реконструкц\w*\s+ул");
            bool nameSaysBridge = spec.ObjectName.Length > 0 &&
                Regex.IsMatch(spec.ObjectName, @"(?i)мост|путепровод|эстакад");

            if (nameSaysBridge && !nameSaysRoad) spec.ObjectKind = "мост / путепровод";
            else if (nameSaysRoad) spec.ObjectKind = "автомобильная дорога";
            else if (netHits > roadHits && netHits > bridgeHits) spec.ObjectKind = "инженерные сети";
            else if (bridgeHits > roadHits) spec.ObjectKind = "мост / путепровод";
            else if (roadHits > 0) spec.ObjectKind = "автомобильная дорога";
            else if (Regex.IsMatch(lower, @"площадк|благоустройств|территор")) spec.ObjectKind = "площадка / благоустройство";
            else spec.Notes.Add("Вид объекта в ТЗ не распознан — принят по умолчанию.");

            // Протяжённость
            var len = Regex.Match(lower, @"(?:протяж[^0-9]{0,60}|длин[^0-9]{0,60})(\d{1,3}(?:[.,]\d{1,3})?)\s*(км|м)\b");
            if (len.Success)
            {
                double val = double.Parse(len.Groups[1].Value.Replace(',', '.'), CultureInfo.InvariantCulture);
                spec.LengthMeters = len.Groups[2].Value == "км" ? val * 1000.0 : val;
            }
            else
            {
                var lenAny = Regex.Match(lower, @"(\d{1,3}(?:[.,]\d{1,3})?)\s*(км|м)\b");
                if (lenAny.Success)
                {
                    double val = double.Parse(lenAny.Groups[1].Value.Replace(',', '.'), CultureInfo.InvariantCulture);
                    double m = lenAny.Groups[2].Value == "км" ? val * 1000.0 : val;
                    if (m >= 30.0 && m <= 30000.0) spec.LengthMeters = m;
                }
            }
            if (!spec.HasLength) spec.Notes.Add("Протяжённость в ТЗ не найдена — задайте вручную.");

            // Категория дороги (не путать с категорией пожарной опасности)
            var cat = Regex.Match(lower, @"категори\w*[^0-9ivх]{0,30}([ivх]{1,4}|\d)");
            if (cat.Success && !cat.Value.Contains("пожарн"))
                spec.RoadCategory = cat.Groups[1].Value.ToUpperInvariant();

            // Район
            foreach (var place in new[] { "владивосток", "приморский край", "артём", "артем", "находка", "усcурийск", "уссурийск", "смоленск" })
            {
                if (lower.Contains(place))
                {
                    spec.District = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(place);
                    break;
                }
            }

            LastSpec = spec;
            return spec;
        }

        /// <summary>
        /// Предварительная смета ПИР. Ставки берутся из настроек, но остаются редактируемыми:
        /// изыскания (геодезия + геология + лаборатория + согласования) и проектные работы.
        /// </summary>
        public static PitEstimate BuildEstimate(ObjectSpec spec, int? boreholesOverride = null, double? depthOverride = null)
        {
            var cfg = Core.AppSettingsManager.Current;
            double length = spec.LengthMeters > 1.0 ? spec.LengthMeters : 1000.0;

            var est = new PitEstimate { LengthMeters = length };

            // Полоса обследования по категории дороги
            est.RightOfWayMeters = spec.RoadCategory switch
            {
                "I" or "IХ" => 40.0,
                "II" => 30.0,
                "III" => 25.0,
                "IV" => 20.0,
                _ => spec.ObjectKind.Contains("мост", StringComparison.OrdinalIgnoreCase) ? 35.0 : 25.0
            };

            // Площадь съёмки: полоса + запас 30% и 0.5 га на узел
            est.SurveyAreaHa = Math.Round(length * est.RightOfWayMeters / 10000.0 * 1.3 + 0.5, 2);

            // Скважины: шаг 100 м по трассе, 50 м по мосту; глубина 12 м / 25 м
            double step = spec.ObjectKind.Contains("мост", StringComparison.OrdinalIgnoreCase) ? 50.0 : 100.0;
            est.Boreholes = boreholesOverride ?? Math.Max(2, (int)Math.Ceiling(length / step) + 1);
            est.BoreholeDepthM = depthOverride ?? (spec.ObjectKind.Contains("мост", StringComparison.OrdinalIgnoreCase) ? 25.0 : 12.0);

            double geodesyRate = cfg.RateGeodesyPerHaRub > 0 ? cfg.RateGeodesyPerHaRub : 35000.0;
            double drillRate = cfg.RateDrillingPerMeterRub > 0 ? cfg.RateDrillingPerMeterRub : 4800.0;
            double approvalRate = cfg.RateApprovalPerOrgRub > 0 ? cfg.RateApprovalPerOrgRub : 15000.0;

            est.GeodesyCost = Math.Round(est.SurveyAreaHa * geodesyRate, 0);
            est.DrillingCost = Math.Round(est.Boreholes * est.BoreholeDepthM * drillRate, 0);
            est.LabCost = Math.Round(est.DrillingCost * 0.18, 0);

            int holders = spec.ObjectKind.Contains("сети", StringComparison.OrdinalIgnoreCase) ? 8 : 5;
            est.ApprovalsCost = Math.Round(holders * approvalRate, 0);

            // Проектные работы (ПИР): 60% от суммы изысканий
            est.DesignCost = Math.Round((est.GeodesyCost + est.DrillingCost + est.LabCost) * 0.60, 0);

            return est;
        }

        /// <summary>
        /// Полный перечень затрат ПИР: изыскания, полевое обеспечение, работы отделов,
        /// согласования и госэкспертиза. Всё можно править — количество и ставку.
        /// </summary>
        public static List<PitLineItem> BuildLineItems(ObjectSpec spec)
        {
            var cfg = Core.AppSettingsManager.Current;
            double length = spec.LengthMeters > 1.0 ? spec.LengthMeters : 1000.0;
            bool isBridge = spec.ObjectKind.Contains("мост", StringComparison.OrdinalIgnoreCase);
            bool isNets = spec.ObjectKind.Contains("сети", StringComparison.OrdinalIgnoreCase);

            double row = spec.RoadCategory switch
            {
                "I" or "IХ" => 40.0,
                "II" => 30.0,
                "III" => 25.0,
                "IV" => 20.0,
                _ => isBridge ? 35.0 : 25.0
            };

            double areaHa = Math.Round(length * row / 10000.0 * 1.3 + 0.5, 2);
            double step = isBridge ? 50.0 : 100.0;
            int boreholes = Math.Max(2, (int)Math.Ceiling(length / step) + 1);
            double depth = isBridge ? 25.0 : 12.0;
            double drillMeters = boreholes * depth;

            double geoRate = cfg.RateGeodesyPerHaRub > 0 ? cfg.RateGeodesyPerHaRub : 35000.0;
            double drillRate = cfg.RateDrillingPerMeterRub > 0 ? cfg.RateDrillingPerMeterRub : 4800.0;
            double apprRate = cfg.RateApprovalPerOrgRub > 0 ? cfg.RateApprovalPerOrgRub : 15000.0;

            int fieldDays = Math.Max(2, (int)Math.Ceiling(length / 1500.0) * 2 + (isBridge ? 3 : 0));
            int people = isBridge ? 5 : 4;

            var items = new List<PitLineItem>
            {
                // --- Изыскания ---
                new() { Group = "Изыскания", Name = "ИГДИ: топосъёмка и привязка", Unit = "га", Quantity = areaHa, Rate = geoRate },
                new() { Group = "Изыскания", Name = "ИГИ: бурение скважин", Unit = "п.м", Quantity = drillMeters, Rate = drillRate },
                new() { Group = "Изыскания", Name = "Лаборатория ИГИ (пробы, испытания)", Unit = "компл.", Quantity = boreholes, Rate = 9000 },
                new() { Group = "Изыскания", Name = "Гидрометеорология", Unit = "компл.", Quantity = isBridge ? 1 : 0, Rate = 120000 },
                new() { Group = "Изыскания", Name = "Экология и санитарно-защитные зоны", Unit = "компл.", Quantity = 1, Rate = 60000 },
                new() { Group = "Изыскания", Name = "Подеревка и таксация зелёных насаждений", Unit = "га", Quantity = Math.Round(areaHa * 0.6, 2), Rate = 8000 },

                // --- Полевое обеспечение ---
                new() { Group = "Полевое обеспечение", Name = "Командировочные расходы бригады", Unit = "чел-дн.", Quantity = fieldDays * people, Rate = 3500 },
                new() { Group = "Полевое обеспечение", Name = "Транспорт (аренда автомобиля)", Unit = "дн.", Quantity = fieldDays, Rate = 6000 },
                new() { Group = "Полевое обеспечение", Name = "Проживание бригады", Unit = "чел-ноч.", Quantity = fieldDays * people, Rate = 2800 },
                new() { Group = "Полевое обеспечение", Name = "Связь и передача данных", Unit = "мес.", Quantity = Math.Max(1, fieldDays / 20), Rate = 2000 },
                new() { Group = "Полевое обеспечение", Name = "Инструмент и расходные материалы", Unit = "компл.", Quantity = 1, Rate = 25000 },

                // --- Работы отделов ---
                new() { Group = "Работы отделов", Name = "Геодезический отдел (камералка)", Unit = "чел-дн.", Quantity = fieldDays * 2, Rate = 9000 },
                new() { Group = "Работы отделов", Name = "Геологический отдел (обработка ИГИ)", Unit = "чел-дн.", Quantity = Math.Max(2, boreholes), Rate = 11000 },
                new() { Group = "Работы отделов", Name = "Проектирование разделов (ПП РФ № 87)", Unit = "компл.", Quantity = 1, Rate = Math.Round((areaHa * geoRate + drillMeters * drillRate) * 0.60, 0) },
                new() { Group = "Работы отделов", Name = "Сметчики и выпуск документации", Unit = "чел-дн.", Quantity = 4, Rate = 8000 },
                new() { Group = "Работы отделов", Name = "Переустройство сетей (проект и смета)", Unit = "компл.", Quantity = isNets ? 1 : 0, Rate = 150000 },
                new() { Group = "Работы отделов", Name = "Устройство работ: ПОС и календарный график", Unit = "компл.", Quantity = 1, Rate = 90000 },

                // --- Согласования и экспертиза ---
                new() { Group = "Согласования", Name = "Согласования с балансодержателями сетей", Unit = "орг.", Quantity = isNets ? 8 : 5, Rate = apprRate },
                new() { Group = "Согласования", Name = "Запрос планшетов М 1:500 в Администрации", Unit = "компл.", Quantity = 1, Rate = 12000 },
                new() { Group = "Экспертиза", Name = "Госэкспертиза проектной документации", Unit = "%", Quantity = 0, Rate = 0, Enabled = false }
            };

            return items;
        }

        public static double TotalOf(IEnumerable<PitLineItem> items) => Math.Round(items.Sum(i => i.Amount), 0);

        /// <summary>
        /// Глубокий разбор ТЗ на направления работ: каждое получает ответственного,
        /// организацию (наша, субподряд или согласующая) и ориентировочный срок.
        /// Список направлений и организаций вытаскивается из текста задания.
        /// </summary>
        public static List<TzTaskRow> BuildTaskMatrix(ObjectSpec spec, string rawText)
        {
            string text = (rawText ?? string.Empty).ToLowerInvariant();
            bool Has(params string[] keys) => keys.Any(k => text.Contains(k));

            bool isBridge = spec.ObjectKind.Contains("мост", StringComparison.OrdinalIgnoreCase);
            bool isNets = spec.ObjectKind.Contains("сети", StringComparison.OrdinalIgnoreCase);
            bool hasWater = Has("река", "водоток", "русло", "паводок", "гидролог");
            bool hasEco = Has("экологи", "сзз", "санитарно-защит", "охрана окружающей");
            bool hasTrees = Has("зелён", "зелен", "дерев", "подерев", "насажден", "таксац");
            bool hasExpertise = Has("госэкспертиз", "экспертиз", "главгосэксперт");
            bool hasApprovals = Has("согласован", "ту ", "технические условия", "балансодерж", "вынос", "переустройств");

            var rows = new List<TzTaskRow>
            {
                new() { Direction = "Геодезия (ИГДИ)", Task = "Топосъёмка, привязка к МСК-25, съёмка подземных сетей", OrgType = "Наши", Organization = "ООО «Интеркарто»", Responsible = "Геодезический отдел", DueDays = 15 },
                new() { Direction = "Геология (ИГИ)", Task = "Бурение скважин и лаборатория", OrgType = "Субподряд", Organization = "Геологический субподрядчик", Responsible = "Геологический отдел", DueDays = 20 },

                // --- Проектирование раскрыто по видам работ ---
                new() { Direction = "Проектирование", Task = "Дороги: план, продольный профиль, поперечники, дорожная одежда", OrgType = "Наши", Organization = "ООО «Интеркарто»", Responsible = "Дорожный отдел", DueDays = 35 },
                new() { Direction = "Проектирование", Task = "Мосты и трубы: опоры в русле, габариты, гидравлика", OrgType = "Наши", Organization = "ООО «Интеркарто»", Responsible = "Мостовой отдел", DueDays = 40 },
                new() { Direction = "Проектирование", Task = "Переустройство сетей: вынос и перекладка, ведомости и смета", OrgType = "Наши", Organization = "ООО «Интеркарто»", Responsible = "Отдел сетей", DueDays = 30 },
                new() { Direction = "Проектирование", Task = "3D-модель: автопредложение, ручное передвижение объектов с пересчётом", OrgType = "Наши", Organization = "ООО «Интеркарто»", Responsible = "ГИП", DueDays = 25 },
                new() { Direction = "Проектирование", Task = "Устройство работ: ПОС, технология и календарный график", OrgType = "Наши", Organization = "ООО «Интеркарто»", Responsible = "Отдел ПОС", DueDays = 30 },
                new() { Direction = "Проектирование", Task = "Сметная документация по разделам и переустройству сетей", OrgType = "Наши", Organization = "ООО «Интеркарто»", Responsible = "Сметный отдел", DueDays = 25 },

                // --- Разбор ТУ от коммунальных служб ---
                new() { Direction = "ТУ коммунальщиков", Task = "Разбор технических условий: требования, сроки, условия подключения и переустройства", OrgType = "Согласующая", Organization = "ВПЭС, Владсвет, Примводоканал, Ростелеком", Responsible = "Отдел согласований", DueDays = 15 },
                new() { Direction = "ТУ коммунальщиков", Task = "Письма с предложениями на согласование переустройства сетей", OrgType = "Наши", Organization = "ООО «Интеркарто»", Responsible = "Отдел согласований", DueDays = 20 },

                new() { Direction = "Смета", Task = "Сводная смета ПИР и ведомости объёмов", OrgType = "Наши", Organization = "ООО «Интеркарто»", Responsible = "Сметный отдел", DueDays = 25 },
                new() { Direction = "Исходные данные", Task = "Запрос дежурных планшетов М 1:500 в Администрации", OrgType = "Согласующая", Organization = "Администрация города", Responsible = "ГИП", DueDays = 10 }
            };

            if (hasWater || isBridge)
            {
                rows.Add(new() { Direction = "Гидрометеорология (ИГМ)", Task = "Ряды наблюдений, РУВВ, размыв, ледовые нагрузки", OrgType = "Субподряд", Organization = "ИГМИ / гидропост", Responsible = "Гидролог", DueDays = 30 });
                rows.Add(new() { Direction = "Мосты и трубы", Task = "Гидравлика русла, подмостовой габарит, опоры", OrgType = "Наши", Organization = "ООО «Интеркарто»", Responsible = "Мостовой отдел", DueDays = 35 });
            }

            if (hasEco)
                rows.Add(new() { Direction = "Экология (ИЭИ)", Task = "Исследования по ИЭИ, СЗЗ, отходы", OrgType = "Субподряд", Organization = "Экологический субподрядчик", Responsible = "Эколог", DueDays = 25 });

            if (hasTrees)
                rows.Add(new() { Direction = "Таксация и подеревка", Task = "Перечётная ведомость зелёных насаждений", OrgType = "Субподряд", Organization = "Таксация / дендролог", Responsible = "Дендролог", DueDays = 15 });

            if (isNets || hasApprovals)
            {
                rows.Add(new() { Direction = "Сети и согласования", Task = "Запрос ТУ и согласование переустройства сетей", OrgType = "Согласующая", Organization = "ВПЭС, Владсвет, Примводоканал, Ростелеком", Responsible = "Отдел согласований", DueDays = 30 });
                rows.Add(new() { Direction = "Сети и согласования", Task = "Вынос/перекладка сетей из пятна застройки", OrgType = "Наши", Organization = "ООО «Интеркарто»", Responsible = "Отдел сетей", DueDays = 20 });
            }

            if (hasExpertise)
                rows.Add(new() { Direction = "Госэкспертиза", Task = "Подача и сопровождение в Госэкспертизе", OrgType = "Согласующая", Organization = "Госэкспертиза", Responsible = "ГИП", DueDays = 60 });

            return rows;
        }

        /// <summary>Группированный отчёт по направлениям и ответственным — для печати и писем.</summary>
        public static string BuildTaskReport(List<TzTaskRow> rows)
        {
            if (rows.Count == 0) return "Направления не определены.";

            var lines = new List<string>();
            foreach (var group in rows.GroupBy(r => r.Direction))
            {
                lines.Add($"{group.Key}:");
                foreach (var r in group)
                    lines.Add($"    • {r.Task} — {r.Organization} ({r.OrgType}), ответственный: {r.Responsible}, срок {r.DueDays} дн.");
                lines.Add(string.Empty);
            }
            return string.Join("\n", lines).TrimEnd();
        }


        /// <summary>Текстовая смета для показа в окне и вставки в записку.</summary>
        public static string BuildReport(ObjectSpec spec, PitEstimate est)
        {
            string kind = spec.ObjectKind;
            var lines = new List<string>
            {
                $"Объект: {kind}",
                $"Протяжённость: {(spec.HasLength ? $"{spec.LengthMeters:N0} м" : "не найдена в ТЗ (принято 1000 м)")}",
                spec.RoadCategory.Length > 0 ? $"Категория: {spec.RoadCategory}" : "Категория: не указана",
                spec.District.Length > 0 ? $"Район: {spec.District}" : "Район: не указан",
                string.Empty,
                $"Полоса обследования: {est.RightOfWayMeters:F0} м, площадь съёмки: {est.SurveyAreaHa:F2} га",
                $"Скважины ИГИ: {est.Boreholes} шт. × {est.BoreholeDepthM:F0} м = {est.Boreholes * est.BoreholeDepthM:N0} п.м",
                string.Empty,
                $"Изыскания:",
                $"  • ИГДИ (геодезия): {est.GeodesyCost:N0} ₽",
                $"  • ИГИ (бурение): {est.DrillingCost:N0} ₽",
                $"  • Лаборатория: {est.LabCost:N0} ₽",
                $"  • Согласования с балансодержателями: {est.ApprovalsCost:N0} ₽",
                $"  • Проектные работы (ПИР): {est.DesignCost:N0} ₽",
                string.Empty,
                $"ИТОГО по ПИР: {est.Total:N0} ₽ ({est.TotalThousand:N1} тыс. ₽)"
            };

            if (spec.Notes.Count > 0)
            {
                lines.Add(string.Empty);
                lines.Add("Примечания:");
                foreach (var n in spec.Notes) lines.Add("  • " + n);
            }

            return string.Join("\n", lines);
        }
    }
}
