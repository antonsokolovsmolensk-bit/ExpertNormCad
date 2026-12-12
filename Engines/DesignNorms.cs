using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    /// <summary>Откуда взято значение параметра.</summary>
    public enum ParamSource
    {
        FromTz,      // из технического задания
        FromNorm,    // по нормативу (СП)
        Manual,      // задано инженером
        Missing      // не определено
    }

    /// <summary>Один параметр проектирования с источником и признаком конфликта.</summary>
    public sealed class DesignParameter
    {
        public string Name { get; set; } = string.Empty;
        public string Unit { get; set; } = string.Empty;
        public double Value { get; set; }
        public double NormValue { get; set; }
        public double TzValue { get; set; }
        public bool HasTzValue { get; set; }
        public ParamSource Source { get; set; } = ParamSource.Missing;
        public bool Conflict { get; set; }
        public string Note { get; set; } = string.Empty;
        public string NormReference { get; set; } = string.Empty;

        public string SourceText => Source switch
        {
            ParamSource.FromTz => "из ТЗ",
            ParamSource.FromNorm => "по нормативу",
            ParamSource.Manual => "задано вручную",
            _ => "не определено"
        };

        public string ConflictText => Conflict ? "! расходится с нормативом" : string.Empty;
    }

    /// <summary>
    /// Нормативные параметры проектирования автомобильных дорог по СП 34.13330 и расчётным
    /// скоростям. Значения — базовые ориентиры; при выпуске документации сверять с таблицами СП.
    /// </summary>
    public static class DesignNorms
    {
        /// <summary>Категория дороги и соответствующие нормативные параметры.</summary>
        public sealed class CategoryNorm
        {
            public string Category = "III";
            public double DesignSpeedKmh = 100;
            public double MinRadiusM = 600;
            public double MaxGradePermille = 50;
            public double LaneWidthM = 3.5;
            public int Lanes = 2;
            public double ShoulderWidthM = 2.0;
            public string Reference => "СП 34.13330, табл. 5.1–5.4";
        }

        private static readonly Dictionary<string, CategoryNorm> Norms = new(StringComparer.OrdinalIgnoreCase)
        {
            ["I"] = new() { Category = "I", DesignSpeedKmh = 150, MinRadiusM = 1200, MaxGradePermille = 30, LaneWidthM = 3.75, Lanes = 4, ShoulderWidthM = 3.75 },
            ["IХ"] = new() { Category = "IХ", DesignSpeedKmh = 150, MinRadiusM = 1200, MaxGradePermille = 30, LaneWidthM = 3.75, Lanes = 2, ShoulderWidthM = 2.5 },
            ["II"] = new() { Category = "II", DesignSpeedKmh = 120, MinRadiusM = 800, MaxGradePermille = 40, LaneWidthM = 3.75, Lanes = 2, ShoulderWidthM = 2.5 },
            ["III"] = new() { Category = "III", DesignSpeedKmh = 100, MinRadiusM = 600, MaxGradePermille = 50, LaneWidthM = 3.5, Lanes = 2, ShoulderWidthM = 2.0 },
            ["IV"] = new() { Category = "IV", DesignSpeedKmh = 80, MinRadiusM = 300, MaxGradePermille = 60, LaneWidthM = 3.0, Lanes = 2, ShoulderWidthM = 1.5 },
            ["V"] = new() { Category = "V", DesignSpeedKmh = 60, MinRadiusM = 150, MaxGradePermille = 70, LaneWidthM = 3.0, Lanes = 1, ShoulderWidthM = 1.0 },
        };

        public static CategoryNorm ForCategory(string? category)
        {
            string key = (category ?? string.Empty).Trim().ToUpperInvariant();
            if (Norms.TryGetValue(key, out var norm)) return norm;
            return Norms["III"];
        }

        public static IReadOnlyCollection<string> Categories => Norms.Keys;

        /// <summary>Полный набор параметров: сначала подставляем ТЗ, недостающее — из нормативов.</summary>
        public static List<DesignParameter> Resolve(ObjectSpec spec, string rawText)
        {
            string text = (rawText ?? string.Empty).ToLowerInvariant();
            var norm = ForCategory(spec.RoadCategory);

            var list = new List<DesignParameter>();

            // Категория дороги
            var cat = new DesignParameter
            {
                Name = "Категория дороги",
                Unit = "",
                NormValue = double.NaN,
                Source = spec.RoadCategory.Length > 0 ? ParamSource.FromTz : ParamSource.Missing,
                NormReference = norm.Reference,
                Note = spec.RoadCategory.Length > 0 ? $"ТЗ: {spec.RoadCategory}" : "в ТЗ не указана"
            };
            if (spec.RoadCategory.Length == 0)
            {
                cat.Source = ParamSource.FromNorm;
                cat.Note = $"принята по умолчанию: {norm.Category}";
            }
            list.Add(cat);

            // Расчётная скорость
            var speed = new DesignParameter
            {
                Name = "Расчётная скорость",
                Unit = "км/ч",
                Value = norm.DesignSpeedKmh,
                NormValue = norm.DesignSpeedKmh,
                Source = ParamSource.FromNorm,
                NormReference = norm.Reference,
                Note = "принята по категории"
            };
            double tzSpeed = ExtractSpeed(text);
            if (tzSpeed > 0)
            {
                speed.TzValue = tzSpeed;
                speed.HasTzValue = true;
                speed.Value = tzSpeed;
                speed.Source = ParamSource.FromTz;
                speed.Note = $"ТЗ: {tzSpeed:F0} км/ч";
                // Превышение нормативной скорости для категории — это уже не мелочь
                if (tzSpeed > norm.DesignSpeedKmh + 0.1)
                {
                    speed.Conflict = true;
                    speed.Note += $"; для категории {norm.Category} норматив {norm.DesignSpeedKmh:F0} км/ч";
                }
            }
            list.Add(speed);

            // Минимальный радиус
            var radius = new DesignParameter
            {
                Name = "Минимальный радиус в плане",
                Unit = "м",
                Value = norm.MinRadiusM,
                NormValue = norm.MinRadiusM,
                Source = ParamSource.FromNorm,
                NormReference = norm.Reference,
                Note = $"для скорости {norm.DesignSpeedKmh:F0} км/ч"
            };
            double tzRadius = ExtractValue(text, @"радиус[^0-9]{0,30}(\d{2,5})\s*м");
            if (tzRadius > 0)
            {
                radius.TzValue = tzRadius;
                radius.HasTzValue = true;
                radius.Value = tzRadius;
                radius.Source = ParamSource.FromTz;
                radius.Note = $"ТЗ: {tzRadius:F0} м";
                if (tzRadius < norm.MinRadiusM)
                {
                    radius.Conflict = true;
                    radius.Note += $"; норматив требует не менее {norm.MinRadiusM:F0} м";
                }
            }
            list.Add(radius);

            // Продольный уклон
            var grade = new DesignParameter
            {
                Name = "Предельный продольный уклон",
                Unit = "‰",
                Value = norm.MaxGradePermille,
                NormValue = norm.MaxGradePermille,
                Source = ParamSource.FromNorm,
                NormReference = norm.Reference,
                Note = "по категории"
            };
            double tzGrade = ExtractValue(text, @"уклон[^0-9]{0,30}(\d{1,3})\s*(?:‰|промилле|%)");
            if (tzGrade > 0)
            {
                grade.TzValue = tzGrade;
                grade.HasTzValue = true;
                grade.Value = tzGrade;
                grade.Source = ParamSource.FromTz;
                grade.Note = $"ТЗ: {tzGrade:F0}‰";
                if (tzGrade > norm.MaxGradePermille)
                {
                    grade.Conflict = true;
                    grade.Note += $"; норматив не более {norm.MaxGradePermille:F0}‰";
                }
            }
            list.Add(grade);

            // Ширина проезжей части
            var width = new DesignParameter
            {
                Name = "Ширина проезжей части",
                Unit = "м",
                Value = Math.Round(norm.LaneWidthM * norm.Lanes, 1),
                NormValue = Math.Round(norm.LaneWidthM * norm.Lanes, 1),
                Source = ParamSource.FromNorm,
                NormReference = norm.Reference,
                Note = $"{norm.Lanes} полос(ы) × {norm.LaneWidthM:F2} м"
            };
            double tzWidth = ExtractValue(text, @"ширин[^0-9]{0,40}(\d{1,2}(?:[.,]\d{1,2})?)\s*м");
            if (tzWidth > 0 && tzWidth < 40)
            {
                width.TzValue = tzWidth;
                width.HasTzValue = true;
                width.Value = tzWidth;
                width.Source = ParamSource.FromTz;
                width.Note = $"ТЗ: {tzWidth:F1} м";
                if (tzWidth < norm.LaneWidthM * norm.Lanes - 0.01)
                {
                    width.Conflict = true;
                    width.Note += $"; норматив для категории {norm.Category}: {norm.LaneWidthM * norm.Lanes:F1} м";
                }
            }
            list.Add(width);

            // Ширина коридора перебора (не норматив, проектный параметр)
            list.Add(new DesignParameter
            {
                Name = "Коридор перебора вариантов (в обе стороны)",
                Unit = "м",
                Value = 30,
                NormValue = 30,
                Source = ParamSource.Manual,
                Note = "проектное решение, не норматив"
            });

            return list;
        }

        /// <summary>Есть ли параметры, которые надо уточнить у инженера.</summary>
        public static bool NeedClarification(List<DesignParameter> parameters) =>
            parameters.Any(p => p.Conflict || p.Source == ParamSource.Missing);

        public static string BuildWarnings(List<DesignParameter> parameters)
        {
            var bad = parameters.Where(p => p.Conflict).ToList();
            if (bad.Count == 0) return string.Empty;

            return "ВНИМАНИЕ: ТЗ расходится с нормативами\n" +
                   string.Join("\n", bad.Select(p => $"  • {p.Name}: {p.Note}"));
        }

        private static double ExtractValue(string text, string pattern)
        {
            var m = System.Text.RegularExpressions.Regex.Match(text, pattern);
            if (!m.Success) return 0;
            return double.TryParse(m.Groups[1].Value.Replace(',', '.'),
                System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out double v) ? v : 0;
        }

        private static double ExtractSpeed(string text)
        {
            var m = System.Text.RegularExpressions.Regex.Match(text,
                @"расч[её]тн\w*\s+скор\w*[^0-9]{0,20}(\d{2,3})");
            if (m.Success && double.TryParse(m.Groups[1].Value, out double v)) return v;

            m = System.Text.RegularExpressions.Regex.Match(text, @"скорост\w*[^0-9]{0,20}(\d{2,3})\s*км");
            if (m.Success && double.TryParse(m.Groups[1].Value, out double v2)) return v2;

            return 0;
        }
    }
}
