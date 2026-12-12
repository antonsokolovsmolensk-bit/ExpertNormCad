using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Engines
{
    /// <summary>Статус проверки при аудите готовности к экспертизе.</summary>
    public enum AuditStatus { Missing, Partial, Ready }

    /// <summary>Одна проверка/раздел в чеклисте экспертизы.</summary>
    public sealed class ExpertiseCheck
    {
        public string Section { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Norm { get; set; } = string.Empty;
        public AuditStatus Status { get; set; }
        public string Note { get; set; } = string.Empty;
        public int Weight { get; set; } = 1;

        public string StatusText => Status switch
        {
            AuditStatus.Ready => "готово",
            AuditStatus.Partial => "частично",
            _ => "НЕТ"
        };

        public string Mark => Status switch
        {
            AuditStatus.Ready => "✔",
            AuditStatus.Partial => "~",
            _ => "✖"
        };
    }

    /// <summary>
    /// Аудит готовности комплекта к государственной экспертизе по объекту
    /// «мостовое сооружение с подходами (дорога)». Проверяет разделы ПП РФ № 87
    /// и обязательные расчёты, показывает процент готовности и перечень пробелов.
    /// </summary>
    public static class ExpertiseAuditEngine
    {
        public static List<ExpertiseCheck> BuildChecklist(bool hasGeology, bool hasHydrology, bool hasRouteGeometry, bool hasBridgeScheme)
        {
            return new List<ExpertiseCheck>
            {
                // Разделы ПП 87
                new() { Section = "Раздел 1", Name = "Пояснительная записка", Norm = "ПП РФ № 87, п.10", Status = AuditStatus.Missing, Weight = 3,
                        Note = "формируется вручную или из отчётов программы" },
                new() { Section = "Раздел 2", Name = "Схема планировочной организации (СПОЗУ)", Norm = "ПП РФ № 87, п.11", Status = hasRouteGeometry ? AuditStatus.Partial : AuditStatus.Missing, Weight = 3,
                        Note = "ось и полотно есть, оформления листа нет" },
                new() { Section = "Раздел 3", Name = "Архитектурные решения", Norm = "ПП РФ № 87, п.12", Status = AuditStatus.Missing, Weight = 1 },
                new() { Section = "Раздел 4", Name = "Конструктивные решения (КР)", Norm = "ПП РФ № 87, п.13", Status = hasBridgeScheme ? AuditStatus.Partial : AuditStatus.Missing, Weight = 4,
                        Note = "схема моста есть, армирования и узлов нет" },
                new() { Section = "Раздел 5", Name = "Инженерное оборудование и сети", Norm = "ПП РФ № 87, п.14", Status = AuditStatus.Missing, Weight = 2,
                        Note = "вынос сетей оценён по стоимости, проектных решений нет" },
                new() { Section = "Раздел 6", Name = "Проект организации строительства (ПОС)", Norm = "ПП РФ № 87, п.15", Status = AuditStatus.Missing, Weight = 3 },
                new() { Section = "Раздел 7", Name = "Охрана окружающей среды (ООС)", Norm = "ПП РФ № 87, п.16", Status = AuditStatus.Missing, Weight = 2 },
                new() { Section = "Раздел 8", Name = "Пожарная безопасность", Norm = "ПП РФ № 87, п.17", Status = AuditStatus.Missing, Weight = 2 },
                new() { Section = "Раздел 9", Name = "Смета (СМР)", Norm = "ПП РФ № 87, п.18", Status = AuditStatus.Missing, Weight = 4,
                        Note = "в программе есть только смета ПИР" },
                new() { Section = "Раздел 10", Name = "Обследование (ОДИ) — при реконструкции", Norm = "ПП РФ № 87, п.19", Status = AuditStatus.Missing, Weight = 2 },
                new() { Section = "Раздел 11", Name = "Мероприятия ГО и ЧС", Norm = "ПП РФ № 87, п.20", Status = AuditStatus.Missing, Weight = 1 },
                new() { Section = "Раздел 12", Name = "Требования к безопасной эксплуатации", Norm = "ПП РФ № 87, п.21", Status = AuditStatus.Missing, Weight = 1 },

                // Расчёты и проверки
                new() { Section = "Расчёты", Name = "Пролётное строение: прочность, трещиностойкость, прогиб", Norm = "СП 35.13330", Status = AuditStatus.Missing, Weight = 5,
                        Note = "требуется расчёт по СП 35 (ЛИРА/SCAD или ручной)" },
                new() { Section = "Расчёты", Name = "Опоры: нагрузки, устойчивость, сейсмика", Norm = "СП 35.13330", Status = AuditStatus.Missing, Weight = 5 },
                new() { Section = "Расчёты", Name = "Фундаменты и сваи", Norm = "СП 22.13330, СП 24.13330", Status = hasGeology ? AuditStatus.Partial : AuditStatus.Missing, Weight = 4,
                        Note = "есть упрощённый расчёт одной сваи" },
                new() { Section = "Расчёты", Name = "Гидрология: РУВВ, расход, подпор", Norm = "СП 35.13330, СП 33.13330", Status = hasHydrology ? AuditStatus.Partial : AuditStatus.Missing, Weight = 4,
                        Note = "нужен отчёт ИГМИ" },
                new() { Section = "Расчёты", Name = "Размыв русла у опор", Norm = "СП 35.13330", Status = AuditStatus.Missing, Weight = 4 },
                new() { Section = "Расчёты", Name = "Подмостовой габарит", Norm = "СП 35.13330", Status = hasHydrology ? AuditStatus.Partial : AuditStatus.Missing, Weight = 3 },
                new() { Section = "Расчёты", Name = "Дорожная одежда (СП 34, ОДН)", Norm = "СП 34.13330", Status = AuditStatus.Missing, Weight = 3 },
                new() { Section = "Расчёты", Name = "Земляное полотно и устойчивость откосов", Norm = "СП 34.13330", Status = hasRouteGeometry ? AuditStatus.Partial : AuditStatus.Missing, Weight = 3 },
                new() { Section = "Расчёты", Name = "Сейсмостойкость (7 баллов)", Norm = "СП 14.13330", Status = AuditStatus.Missing, Weight = 3 },
                new() { Section = "Расчёты", Name = "Температурные и усадочные воздействия", Norm = "СП 35.13330", Status = AuditStatus.Missing, Weight = 2 },

                // Изыскания и согласования
                new() { Section = "Изыскания", Name = "Инженерно-геодезические изыскания", Norm = "СП 47.13330", Status = hasRouteGeometry ? AuditStatus.Partial : AuditStatus.Missing, Weight = 3 },
                new() { Section = "Изыскания", Name = "Инженерно-геологические изыскания", Norm = "СП 47.13330", Status = hasGeology ? AuditStatus.Partial : AuditStatus.Missing, Weight = 3 },
                new() { Section = "Изыскания", Name = "Инженерно-гидрометеорологические", Norm = "СП 47.13330", Status = hasHydrology ? AuditStatus.Ready : AuditStatus.Missing, Weight = 3 },
                new() { Section = "Изыскания", Name = "Экологические изыскания", Norm = "СП 47.13330", Status = AuditStatus.Missing, Weight = 2 },
                new() { Section = "Согласования", Name = "ТУ и согласования балансодержателей сетей", Norm = "—", Status = AuditStatus.Missing, Weight = 2 },
                new() { Section = "Согласования", Name = "Согласование с ГИБДД / владельцем дороги", Norm = "—", Status = AuditStatus.Missing, Weight = 2 },
                new() { Section = "Согласования", Name = "Водные объекты (Росводресурсы, Росрыболовство)", Norm = "ВК РФ", Status = AuditStatus.Missing, Weight = 2 },

                // Оформление
                new() { Section = "Оформление", Name = "Рамки, штампы, титулы по ГОСТ Р 21.101", Norm = "ГОСТ Р 21.101-2020", Status = AuditStatus.Missing, Weight = 2 },
                new() { Section = "Оформление", Name = "Ведомости и спецификации по формам ГОСТ", Norm = "ГОСТ Р 21.101-2020", Status = AuditStatus.Partial, Weight = 2 },
                new() { Section = "Оформление", Name = "Сертифицированное ПО расчётов (ЛИРА/SCAD/MIDAS)", Norm = "—", Status = AuditStatus.Missing, Weight = 3 }
            };
        }

        public static double ReadinessPercent(IReadOnlyList<ExpertiseCheck> checks)
        {
            int total = checks.Sum(c => c.Weight);
            if (total == 0) return 0;

            double score = checks.Sum(c => c.Weight * (c.Status == AuditStatus.Ready ? 1.0 : c.Status == AuditStatus.Partial ? 0.5 : 0.0));
            return Math.Round(score / total * 100.0, 1);
        }

        public static string BuildReport(IReadOnlyList<ExpertiseCheck> checks, string objectName)
        {
            var sb = new StringBuilder();
            double percent = ReadinessPercent(checks);
            int ready = checks.Count(c => c.Status == AuditStatus.Ready);
            int partial = checks.Count(c => c.Status == AuditStatus.Partial);
            int missing = checks.Count(c => c.Status == AuditStatus.Missing);

            sb.AppendLine($"АУДИТ ГОТОВНОСТИ К ГОСЭКСПЕРТИЗЕ: {objectName}");
            sb.AppendLine($"  Готовность комплекта: {percent:F1}%   (готово {ready}, частично {partial}, нет {missing})");
            sb.AppendLine();
            sb.AppendLine("  Ст. | Раздел        | Проверка                                          | Норма                  | Итог");
            sb.AppendLine("  ----+---------------+---------------------------------------------------+------------------------+-------");

            foreach (var c in checks.OrderBy(c => c.Section).ThenBy(c => c.Name))
            {
                sb.AppendLine($"  {c.Mark,-3} | {Trim(c.Section, 13),-13} | {Trim(c.Name, 49),-49} | {Trim(c.Norm, 22),-22} | {c.StatusText}");
            }

            var gaps = checks.Where(c => c.Status == AuditStatus.Missing).OrderByDescending(c => c.Weight).Take(10).ToList();
            if (gaps.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("ПЕРВООЧЕРЕДНЫЕ ПРОБЕЛЫ (по весу):");
                foreach (var g in gaps)
                    sb.AppendLine($"  • [{g.Section}] {g.Name} — {g.Norm}");
            }

            sb.AppendLine();
            sb.AppendLine(percent >= 90
                ? "ВЫВОД: комплект близок к подаче, требуется финальная проверка."
                : percent >= 60
                    ? "ВЫВОД: основа есть, но для подачи в экспертизу не хватает существенных разделов и расчётов."
                    : "ВЫВОД: к подаче в госэкспертизу комплект не готов.");

            return sb.ToString();
        }

        private static string Trim(string s, int len)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.Length <= len ? s : s.Substring(0, Math.Max(0, len - 1)) + "…";
        }
    }
}
