using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using ExpertNormCAD.Core;

namespace ExpertNormCAD.Engines
{
    /// <summary>Один факт, извлечённый из тома: роль, значение, где найдено и качество текста.</summary>
    public sealed record FactRecord(
        string Role,
        string Value,
        string File,
        int Page,
        double Quality,
        bool Reliable,
        string Quote);

    /// <summary>
    /// Этап 1 «Таблица фактов»: собирает даты, топонимы и реквизиты по всем томам комплекта
    /// и выгружает диагностический CSV. Замечаний не создаёт — только факты для проверки чистоты.
    /// </summary>
    public static class FactGraphEngine
    {
        private static readonly HashSet<string> StopNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "рогаль", "железняков", "селезнева", "пылаева", "мосина", "головина", "лайкова",
            "период", "принадлежность", "выдача", "разница", "берега", "береаа", "атмосферные",
            "интернет-ресурс", "травянистый", "приморского", "объяснения", "леса", "наличие",
            "описание", "характеристика", "исследование", "территория", "поверхность",
            "листов", "разработал", "доложите", "расчет", "расчёт", "майора", "автостоянка",
            "смольянинова", "русскаяв", "бородин"
        };

        private static readonly string[] StopSuffixes = { "ость", "ение", "ание", "ения", "ями", "ами" };

        private static readonly Regex RxDate = new(@"(?<!\d)(\d{2})\.(\d{2})\.(20\d{2})(?!\d)", RegexOptions.Compiled);
        private static readonly Regex RxGluedDate = new(@"(?<=\d)(\d{2})\.(\d{2})\.(20\d{2})(?!\d)", RegexOptions.Compiled);
        private static readonly Regex RxRiver = new(@"(?:р\.|рек[аиуей]|рекой)\s*([А-ЯЁ][а-яё\-]{2,}(?:\s+[А-ЯЁ][а-яё\-]{2,})?)", RegexOptions.Compiled);
        private static readonly Regex RxStreet = new(@"\bул\.\s*([А-ЯЁ][а-яё\-]{4,})", RegexOptions.Compiled);
        private static readonly Regex RxReq = new(@"(?<![А-Яа-яЁёA-Za-z])(ТУ|ТЗ|договор|контракт|СРО|заключени[ея]|выписк[аи]|свидетельств[оа])\s*[№N]?\s*([0-9][0-9A-Za-zА-Яа-яЁё./\-]{6,40})",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex RxPageMarker = new(@"---\s*Страница\s+(\d+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static List<FactRecord> Extract(DossierHarvestResult harvest)
        {
            var facts = new List<FactRecord>();
            var fileCounts = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (var vol in harvest.ActiveVolumes)
            {
                // Свои отчёты и выгрузки — не источник фактов, даже если попали в проект из старой сессии
                if (IsOwnOutputFile(vol.FileName)) continue;

                string text = vol.FullText ?? string.Empty;
                if (text.Length == 0) continue;

                var pageIndex = BuildPageIndex(text);

                void Add(string role, string value, int index, bool reliableIfSingle)
                {
                    string quote = Window(text, index, 60, 120);
                    double q = Quality(quote);
                    bool reliable = reliableIfSingle || CountFiles(fileCounts, role, value, vol.FileName) >= 2;
                    facts.Add(new FactRecord(role, value, vol.FileName, PageAt(pageIndex, index), q, reliable, quote));
                }

                foreach (Match m in RxDate.Matches(text))
                {
                    int d = int.Parse(m.Groups[1].Value), mo = int.Parse(m.Groups[2].Value);
                    bool invalid = d < 1 || d > 31 || mo < 1 || mo > 12;
                    Add(invalid ? "Дата (невалидная)" : "Дата", m.Value, m.Index, invalid);
                }

                foreach (Match m in RxGluedDate.Matches(text))
                {
                    int d = int.Parse(m.Groups[1].Value), mo = int.Parse(m.Groups[2].Value);
                    bool invalid = d < 1 || d > 31 || mo < 1 || mo > 12;
                    Add(invalid ? "Дата (невалидная)" : "Дата", m.Value, m.Index, invalid);
                }

                foreach (Match m in RxRiver.Matches(text))
                {
                    string name = Regex.Replace(m.Groups[1].Value.Trim(), @"\s+", " ");
                    if (!NameOk(name)) continue;
                    Add("Топоним (река)", name, m.Index, false);
                }

                foreach (Match m in RxStreet.Matches(text))
                {
                    string name = m.Groups[1].Value.Trim();
                    if (!NameOk(name)) continue;
                    Add("Топоним (улица)", name, m.Index, false);
                }

                foreach (Match m in RxReq.Matches(text))
                {
                    string val = CleanRequisite(m.Groups[2].Value);
                    if (val.Length < 6 || !val.Any(char.IsDigit)) continue;
                    if (Regex.IsMatch(val, @"^\d{2}\.\d{3}-\d{2}")) continue;   // «24.087-05-ИЭИ» — это шифр, не реквизит
                    Add($"Реквизит ({m.Groups[1].Value.ToLowerInvariant()})", val, m.Index, true);
                }
            }

            return facts;
        }

        /// <summary>Выгружает CSV и возвращает путь; при ошибке — пустую строку.</summary>
        public static string ExportDiagnostics(DossierHarvestResult harvest, string? folder = null)
        {
            try
            {
                var facts = Extract(harvest);
                if (facts.Count == 0)
                {
                    try { SessionBlackBoxLogger.Log("Таблица фактов", "Факты не извлечены (0) — проверьте, что тома загружены с текстом."); } catch { }
                    return string.Empty;
                }

                string dir = !string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder)
                    ? folder
                    : (Directory.Exists(harvest.RootFolder) ? harvest.RootFolder : AppDomain.CurrentDomain.BaseDirectory);

                string path = Path.Combine(dir, $"Факты_{DateTime.Now:yyyyMMdd_HHmm}.csv");

                var sb = new StringBuilder();
                sb.AppendLine("sep=;");   // Excel открывает такой CSV по столбцам без мастера импорта
                sb.AppendLine("Роль;Значение;Том;Страница;Качество;Надёжность;Повторов;Цитата");

                // Одинаковые факты (роль+значение+том+страница) сворачиваем, считая повторы
                var groups = facts
                    .GroupBy(f => (f.Role, f.Value, f.File, f.Page))
                    .Select(g => new
                    {
                        g.Key.Role,
                        g.Key.Value,
                        g.Key.File,
                        g.Key.Page,
                        Quality = g.Max(x => x.Quality),
                        Reliable = g.Any(x => x.Reliable),
                        Count = g.Count(),
                        Quote = g.OrderByDescending(x => x.Quality).First().Quote
                    })
                    .OrderBy(x => x.Role)
                    .ThenByDescending(x => x.Reliable)
                    .ThenBy(x => x.Value)
                    .ToList();

                foreach (var x in groups)
                {
                    sb.AppendLine(string.Join(";",
                        Csv(x.Role), Csv(x.Value), Csv(x.File),
                        x.Page > 0 ? x.Page.ToString() : "",
                        x.Quality.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
                        x.Reliable ? "высокая" : "низкая",
                        x.Count.ToString(),
                        Csv(x.Quote)));
                }

                File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));

                int reliable = facts.Count(f => f.Reliable);
                SessionBlackBoxLogger.Log("Таблица фактов",
                    $"Фактов: {facts.Count} (надёжных {reliable}), уникальных значений: {facts.Select(f => (f.Role, f.Value)).Distinct().Count()} → {Path.GetFileName(path)}");

                return path;
            }
            catch (Exception ex)
            {
                try
                {
                    SessionBlackBoxLogger.Log("Таблица фактов", "ОШИБКА выгрузки: " + ex.Message);
                }
                catch { }
                return string.Empty;
            }
        }

        /// <summary>
        /// Этап 2: сравнение фактов внутри ролей. Выдаёт только расхождения,
        /// подтверждённые с двух сторон (две цитаты из разных томов).
        /// </summary>
        public static List<RemediationItem> BuildFindings(DossierHarvestResult harvest)
        {
            var result = new List<RemediationItem>();
            var facts = Extract(harvest);
            if (facts.Count == 0) return result;

            // 1. Невалидные даты — один пункт со списком томов и страниц
            var badDates = facts.Where(f => f.Role == "Дата (невалидная)").ToList();
            if (badDates.Count > 0)
            {
                var seen = badDates.GroupBy(f => f.Value).ToList();
                string list = string.Join("; ", seen.Take(6).Select(g =>
                {
                    var first = g.OrderByDescending(x => x.Quality).First();
                    return $"{first.File} (стр. {first.Page}): «{first.Value}»";
                }));

                result.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.EditorialAndSync,
                    Category = "Невозможные даты в документах",
                    Location = string.Join(", ", badDates.Select(f => f.File).Distinct().Take(5)),
                    FoundIssue = $"В комплекте найдены даты с невозможным днём/месяцем: {list}.",
                    HowItShouldBe = "Дата указывается в формате ДД.ММ.ГГГГ с реальным днём и месяцем.",
                    ActionToFix = "Исправить даты в штампах и текстах томов, перевыпустить листы."
                });
            }

            // 2. Реквизиты: один и тот же документ с разными номерами
            // СРАВНИВАЕМ ТОЛЬКО КОНТРАКТ: СРО, выписки и ТУ у разных организаций законно разные.
            foreach (var roleGroup in facts
                .Where(f => f.Role.StartsWith("Реквизит", StringComparison.OrdinalIgnoreCase) && f.Reliable &&
                            (f.Role.Contains("контракт", StringComparison.OrdinalIgnoreCase) ||
                             f.Role.Contains("договор", StringComparison.OrdinalIgnoreCase)))
                .GroupBy(f => f.Role))
            {
                var byValue = roleGroup
                    .GroupBy(f => f.Value)
                    .Select(g => (Value: g.Key, Files: g.Select(x => x.File).Distinct().ToList(), Fact: g.OrderByDescending(x => x.Quality).First()))
                    .OrderByDescending(x => x.Files.Count)
                    .ToList();

                if (byValue.Count < 2) continue;

                var main = byValue[0];
                var other = byValue.Skip(1).FirstOrDefault(x =>
                    !x.Value.StartsWith(main.Value, StringComparison.OrdinalIgnoreCase) &&
                    !main.Value.StartsWith(x.Value, StringComparison.OrdinalIgnoreCase) &&
                    x.Value.Length >= 8 && main.Value.Length >= 8);
                if (other.Value == null) continue;

                result.Add(new RemediationItem
                {
                    Risk = ExpertiseRiskLevel.BorderlineMargin,
                    Category = $"Расхождение реквизитов — {roleGroup.Key}",
                    Location = $"{main.Fact.File} (стр. {main.Fact.Page}) / {other.Fact.File} (стр. {other.Fact.Page})",
                    FoundIssue = $"В томах указаны разные номера ({roleGroup.Key.Replace("Реквизит ", "")}): " +
                                 $"«{main.Value}» — {main.Files.Count} томов, «{other.Value}» — {other.Files.Count} томов.",
                    HowItShouldBe = "Номер договора/ТУ/СРО/заключения должен совпадать во всех томах комплекта.",
                    ActionToFix = "Сверить номера по оригиналу документа и привести к единому значению во всех томах."
                });
            }

            // 3. Топонимы: разные названия одного объекта
            foreach (var role in new[] { "Топоним (река)" })
            {
                var groups = facts
                    .Where(f => f.Role == role && f.Reliable && f.Quality >= 0.8)
                    .GroupBy(f => CanonicalToponym(f.Value))
                    .Select(g => (Name: g.Key, Files: g.Select(x => x.File).Distinct().ToList(), Fact: g.OrderByDescending(x => x.Quality).First()))
                    .Where(g => g.Files.Count >= 2)
                    .OrderByDescending(g => g.Files.Count)
                    .ToList();

                if (groups.Count < 2) continue;

                // Сравниваем только ПОХОЖИЕ названия: «Вторая Речка» и «Первая Речка» — разные реки,
                // а «Вторая Речка» / «Вторая Ренка» — искажение одного названия.
                (string Name, List<string> Files, FactRecord Fact)? firstSimilar = null;
                (string Name, List<string> Files, FactRecord Fact)? secondSimilar = null;

                for (int i = 0; i < groups.Count && firstSimilar == null; i++)
                {
                    for (int j = i + 1; j < groups.Count; j++)
                    {
                        if (!NamesLookSame(groups[i].Name, groups[j].Name)) continue;
                        firstSimilar = groups[i];
                        secondSimilar = groups[j];
                        break;
                    }
                }

                if (firstSimilar == null || secondSimilar == null) continue;

                var first = firstSimilar.Value;
                var second = secondSimilar.Value;
                if (first.Name.Length < 5 || second.Name.Length < 5) continue;

                result.Add(new RemediationItem
                {
                    Risk = role.Contains("река") ? ExpertiseRiskLevel.BorderlineMargin : ExpertiseRiskLevel.EditorialAndSync,
                    Category = role.Contains("река") ? "Разные названия водного объекта между томами" : "Разные названия улицы между томами",
                    Location = $"{first.Fact.File} (стр. {first.Fact.Page}) / {second.Fact.File} (стр. {second.Fact.Page})",
                    FoundIssue = $"В комплекте встречаются разные названия: «{first.Name}» — {first.Files.Count} томов, «{second.Name}» — {second.Files.Count} томов.",
                    HowItShouldBe = "Наименование объекта (реки, улицы) должно совпадать в ТЗ, ПЗ, изысканиях, ООС и ПОС.",
                    ActionToFix = "Сверить название по заданию/реестру и привести к единому виду во всех томах."
                });
            }

            try
            {
                SessionBlackBoxLogger.Log("Этап 2",
                    $"Находок: {result.Count} (даты: {result.Count(x => x.Category.Contains("даты"))}, " +
                    $"реквизиты: {result.Count(x => x.Category.Contains("реквизит"))}, " +
                    $"топонимы: {result.Count(x => x.Category.Contains("названия"))}), фактов: {facts.Count}");
            }
            catch { }

            return result;
        }

        /// <summary>Похожи ли названия на варианты одного объекта (общий корень или расстояние ≤ 3).</summary>
        private static bool NamesLookSame(string a, string b)
        {
            string x = Regex.Replace(a.ToLowerInvariant(), @"\s+", " ");
            string y = Regex.Replace(b.ToLowerInvariant(), @"\s+", " ");

            if (x == y) return true;

            // общий первый токен («вторая речка» / «вторая ренка»)
            string xFirst = x.Split(' ')[0];
            string yFirst = y.Split(' ')[0];
            if (xFirst.Length >= 5 && yFirst.Length >= 5 && (xFirst.StartsWith(yFirst) || yFirst.StartsWith(xFirst)))
                return true;

            int dist = Levenshtein(x, y);
            if (Math.Abs(x.Length - y.Length) > 3) return false;
            return dist <= 2;
        }

        private static int Levenshtein(string a, string b)
        {
            if (string.IsNullOrEmpty(a)) return b?.Length ?? 0;
            if (string.IsNullOrEmpty(b)) return a.Length;

            var prev = new int[b.Length + 1];
            var cur = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++) prev[j] = j;

            for (int i = 1; i <= a.Length; i++)
            {
                cur[0] = i;
                for (int j = 1; j <= b.Length; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
                }
                (prev, cur) = (cur, prev);
            }
            return prev[b.Length];
        }

        /// <summary>Приводит топоним к канонической форме: падежи, OCR-варианты, склейка «Вторая» + «Вторая Речка».</summary>
        private static string CanonicalToponym(string name)
        {
            string n = name.Trim();
            n = Regex.Replace(n, @"\s+", " ");

            if (n.Equals("Вторая", StringComparison.OrdinalIgnoreCase) || n.StartsWith("Вторая Р", StringComparison.OrdinalIgnoreCase))
                n = "Вторая Речка";
            if (n.StartsWith("Первая", StringComparison.OrdinalIgnoreCase)) n = "Первая Речка";
            if (n.EndsWith("ской", StringComparison.OrdinalIgnoreCase) || n.EndsWith("ская", StringComparison.OrdinalIgnoreCase))
                n = n[..^2] + "ая";

            return n;
        }

        /// <summary>Файлы, которые создаёт сама программа (отчёты, ведомости, пакеты, таблицы фактов).</summary>
        private static bool IsOwnOutputFile(string fileName)
        {
            string n = (fileName ?? string.Empty).ToLowerInvariant();
            return n.StartsWith("сводный_отчет") ||
                   n.StartsWith("ведомость_исправлений") ||
                   n.StartsWith("пакет_пд_для_ии") ||
                   n.StartsWith("факты_");
        }

        private static int CountFiles(Dictionary<string, HashSet<string>> map, string role, string value, string file)
        {
            string key = role + "|" + value;
            if (!map.TryGetValue(key, out var set))
            {
                set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                map[key] = set;
            }
            set.Add(file);
            return set.Count;
        }

        private static bool NameOk(string name)
        {
            string low = name.ToLowerInvariant();
            if (name.Length < 5) return false;
            if (StopNames.Contains(low)) return false;
            if (name.Any(char.IsDigit)) return false;
            string last = low.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? low;
            if (StopSuffixes.Any(s => last.EndsWith(s, StringComparison.OrdinalIgnoreCase))) return false;
            return true;
        }

        private static string CleanRequisite(string raw)
        {
            string v = raw.Trim(' ', '.', ',', ';', ':');
            int cut = v.IndexOf("24.087", StringComparison.OrdinalIgnoreCase);
            if (cut > 0) v = v[..cut];
            cut = v.IndexOf("25.115", StringComparison.OrdinalIgnoreCase);
            if (cut > 0) v = v[..cut];
            v = Regex.Replace(v, @"(?<=[0-9])(?:м|кг|шт|т|п\.м|мм)\d.*$", "", RegexOptions.IgnoreCase);
            v = Regex.Replace(v, @"(?<=[0-9])(?:ООО|ГОСТ|Клапан|Маты|Кольцо).*$", "", RegexOptions.IgnoreCase);
            return v.Trim(' ', '.', ',', ';', ':', '-');
        }

        private static string Window(string text, int index, int before, int after)
        {
            int from = Math.Max(0, index - before);
            int len = Math.Min(text.Length - from, before + after);
            string raw = text.Substring(from, len);
            raw = Regex.Replace(raw, @"---\s*Страница\s+\d+\s*(?:\([^)]*\))?\s*---", " ");
            return Regex.Replace(raw, @"\s+", " ").Trim();
        }

        private static double Quality(string text)
        {
            var tokens = Regex.Split(text, @"[\s\u00A0]+")
                .Select(t => t.Trim(' ', '.', ',', ':', ';', '(', ')', '«', '»', '"', '-', '/', '№', '%', '°', '+'))
                .Where(t => t.Length >= 2)
                .ToList();

            if (tokens.Count == 0) return 0;

            int bad = tokens.Count(t => !IsCleanToken(t));
            return Math.Round(1.0 - (double)bad / tokens.Count, 2);
        }

        private static bool IsCleanToken(string t)
        {
            if (string.IsNullOrEmpty(t)) return true;
            if (Regex.IsMatch(t, @"^[\d.,/+\-]+$")) return true;
            if (Regex.IsMatch(t, @"^[а-яё]{2,}$", RegexOptions.IgnoreCase))
                return t.Any(ch => "аеёиоуыэюя".IndexOf(char.ToLowerInvariant(ch)) >= 0);
            if (Regex.IsMatch(t, @"^[a-zA-Z]{1,4}$")) return true;
            if (Regex.IsMatch(t, @"^[а-яё]{1,6}\d+$", RegexOptions.IgnoreCase)) return true;
            if (Regex.IsMatch(t, @"^\d+[.,]?\d*[а-яё]{1,4}$", RegexOptions.IgnoreCase)) return true;
            return false;
        }

        private static List<(int Index, int Page)> BuildPageIndex(string text)
        {
            var list = new List<(int, int)>();
            foreach (Match m in RxPageMarker.Matches(text))
            {
                if (int.TryParse(m.Groups[1].Value, out int page))
                    list.Add((m.Index, page));
            }
            return list;
        }

        private static int PageAt(List<(int Index, int Page)> index, int position)
        {
            int page = 0;
            foreach (var (idx, p) in index)
            {
                if (idx > position) break;
                page = p;
            }
            return page;
        }

        private static string Csv(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            string v = s.Replace('\r', ' ').Replace('\n', ' ').Replace('"', '\'');
            if (v.Contains(';')) v = "\"" + v + "\"";
            return v;
        }
    }
}
