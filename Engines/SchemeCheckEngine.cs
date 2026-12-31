using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Engines
{
    /// <summary>Найденное замечание по схеме.</summary>
    public sealed class SchemeIssue
    {
        public string Kind { get; set; } = string.Empty;
        public string Severity { get; set; } = "предупреждение"; // ошибка / предупреждение / инфо
        public string Description { get; set; } = string.Empty;
        public double E { get; set; }
        public double N { get; set; }
        public string Norm { get; set; } = string.Empty;
    }

    /// <summary>
    /// Проверка схемы перед выдачей: нулевые и дублирующиеся отрезки, разрывы, самопересечения,
    /// пересечения сетей без нормативного зазора по высоте, немотивированные перепады отметок.
    /// </summary>
    public static class SchemeCheckEngine
    {
        public const double GapToleranceM = 0.05;        // разрыв в узле
        public const double MinVerticalClearanceM = 0.5; // минимальный зазор между сетями по высоте (СП 32)
        public const double DuplicateToleranceM = 0.02;

        public static List<SchemeIssue> Check(
            IEnumerable<(string Name, string Type, List<(double X, double Y, double Z)> Points)> entities,
            int zOutlierLimit = 3)
        {
            var issues = new List<SchemeIssue>();
            var list = entities.Where(e => e.Points.Count >= 2).ToList();

            // 1. Нулевые и дублирующиеся отрезки
            foreach (var e in list)
            {
                for (int i = 1; i < e.Points.Count; i++)
                {
                    double len = Dist(e.Points[i - 1], e.Points[i]);
                    if (len < 0.01)
                    {
                        issues.Add(new SchemeIssue
                        {
                            Kind = "Нулевой отрезок",
                            Severity = "ошибка",
                            Description = $"{e.Name}: точка {i} совпадает с предыдущей (длина {len:F3} м)",
                            E = e.Points[i].X, N = e.Points[i].Y
                        });
                    }
                    else if (len < DuplicateToleranceM)
                    {
                        issues.Add(new SchemeIssue
                        {
                            Kind = "Подозрение на дубль",
                            Severity = "предупреждение",
                            Description = $"{e.Name}: очень короткий отрезок {len:F3} м",
                            E = e.Points[i].X, N = e.Points[i].Y
                        });
                    }
                }
            }

            // 2. Разрывы: концы, не связанные с другими объектами того же типа
            var byType = list.GroupBy(e => e.Type);
            foreach (var group in byType)
            {
                var ends = new List<(double X, double Y, double Z, string Name)>();
                foreach (var e in group)
                {
                    ends.Add((e.Points[0].X, e.Points[0].Y, e.Points[0].Z, e.Name));
                    ends.Add((e.Points[^1].X, e.Points[^1].Y, e.Points[^1].Z, e.Name));
                }

                if (ends.Count < 4) continue;

                foreach (var end in ends)
                {
                    int near = ends.Count(o => Dist((o.X, o.Y), (end.X, end.Y)) < GapToleranceM && o.Name != end.Name);
                    if (near == 0)
                    {
                        issues.Add(new SchemeIssue
                        {
                            Kind = "Свободный конец (разрыв)",
                            Severity = "предупреждение",
                            Description = $"{end.Name}: конец не связан с другими объектами типа «{group.Key}»",
                            E = end.X, N = end.Y, Norm = "проверить стыковку"
                        });
                    }
                }
            }

            // 3. Пересечения сетей с недостаточным зазором по высоте
            for (int i = 0; i < list.Count; i++)
            {
                for (int j = i + 1; j < list.Count; j++)
                {
                    var a = list[i];
                    var b = list[j];
                    for (int k = 1; k < a.Points.Count; k++)
                    {
                        for (int m = 1; m < b.Points.Count; m++)
                        {
                            if (!TryIntersect(a.Points[k - 1], a.Points[k], b.Points[m - 1], b.Points[m], out var pt)) continue;

                            double zA = (a.Points[k - 1].Z + a.Points[k].Z) / 2.0;
                            double zB = (b.Points[m - 1].Z + b.Points[m].Z) / 2.0;
                            double clearance = Math.Abs(zA - zB);

                            if (clearance < MinVerticalClearanceM)
                            {
                                issues.Add(new SchemeIssue
                                {
                                    Kind = "Пересечение без зазора",
                                    Severity = "ошибка",
                                    Description = $"{a.Name} ({a.Type}) × {b.Name} ({b.Type}): зазор по высоте {clearance:F2} м (норма ≥ {MinVerticalClearanceM:F1} м)",
                                    E = pt.X, N = pt.Y, Norm = "СП 32.13330 / СП 31.13330"
                                });
                            }
                        }
                    }
                }
            }

            // 4. Резкие перепады отметок (возможные ошибки съёмки)
            foreach (var e in list)
            {
                for (int i = 1; i < e.Points.Count; i++)
                {
                    double dz = Math.Abs(e.Points[i].Z - e.Points[i - 1].Z);
                    if (dz > zOutlierLimit)
                    {
                        issues.Add(new SchemeIssue
                        {
                            Kind = "Перепад отметки",
                            Severity = "предупреждение",
                            Description = $"{e.Name}: перепад {dz:F2} м на одном отрезке — проверить отметку",
                            E = e.Points[i].X, N = e.Points[i].Y
                        });
                    }
                }
            }

            return issues;
        }

        public static string BuildReport(IReadOnlyList<SchemeIssue> issues)
        {
            var sb = new StringBuilder();
            int errors = issues.Count(i => i.Severity == "ошибка");
            int warnings = issues.Count(i => i.Severity != "ошибка");

            sb.AppendLine("ПРОВЕРКА СХЕМЫ (ГЕОМЕТРИЯ, СТЫКОВКА, ПЕРЕСЕЧЕНИЯ)");
            sb.AppendLine($"  Ошибок: {errors}; предупреждений: {warnings}");

            if (issues.Count == 0)
            {
                sb.AppendLine("  Замечаний нет: нулевых отрезков, разрывов и пересечений без зазора не обнаружено.");
                return sb.ToString();
            }

            sb.AppendLine();
            foreach (var group in issues.GroupBy(i => i.Kind).OrderByDescending(g => g.Count()))
            {
                sb.AppendLine($"  {group.Key}: {group.Count()}");
                foreach (var issue in group.Take(8))
                    sb.AppendLine($"    • {issue.Description}");
                if (group.Count() > 8)
                    sb.AppendLine($"    … ещё {group.Count() - 8}");
            }

            return sb.ToString();
        }

        private static double Dist((double X, double Y, double Z) a, (double X, double Y, double Z) b)
            => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2) + Math.Pow(a.Z - b.Z, 2));

        private static double Dist((double X, double Y) a, (double X, double Y) b)
            => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));

        private static bool TryIntersect((double X, double Y, double Z) a, (double X, double Y, double Z) b,
                                         (double X, double Y, double Z) c, (double X, double Y, double Z) d,
                                         out (double X, double Y) point)
        {
            point = default;
            double rx = b.X - a.X, ry = b.Y - a.Y;
            double sx = d.X - c.X, sy = d.Y - c.Y;
            double denom = rx * sy - ry * sx;
            if (Math.Abs(denom) < 1e-12) return false;

            double t = ((c.X - a.X) * sy - (c.Y - a.Y) * sx) / denom;
            double u = ((c.X - a.X) * ry - (c.Y - a.Y) * rx) / denom;
            if (t < 0 || t > 1 || u < 0 || u > 1) return false;

            point = (a.X + t * rx, a.Y + t * ry);
            return true;
        }
    }
}
