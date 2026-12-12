using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using UglyToad.PdfPig;

namespace ExpertNormCAD.Engines
{
    /// <summary>ИГЭ, разобранный из отчёта ИГИ: код, физические и прочностные характеристики.</summary>
    public sealed class ParsedIge
    {
        public string Code { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public double DensityGCm3 { get; set; }        // ρ
        public double ParticleDensityGCm3 { get; set; } // ρs
        public double DryDensityGCm3 { get; set; }     // ρd
        public double WaterContentPct { get; set; }     // W
        public double LiquidityIndex { get; set; }      // IL
        public double VoidRatio { get; set; }           // e
        public double FrictionAngleDeg { get; set; }    // φ (расчётное при 0,85)
        public double CohesionKpa { get; set; }         // c (расчётное при 0,85)
        public double DeformationModulusMpa { get; set; } // E

        public override string ToString() =>
            $"{Code}: ρ={DensityGCm3:F2}, e={VoidRatio:F2}, φ={FrictionAngleDeg:F0}°, c={CohesionKpa:F0} кПа, E={DeformationModulusMpa:F0} МПа";
    }

    /// <summary>
    /// Разбор отчёта ИГИ (.pdf): находит таблицу нормативных и расчётных характеристик грунтов
    /// и вытаскивает по каждому ИГЭ плотность, коэффициент пористости, φ, c и модуль деформации.
    /// </summary>
    public static class GeologyEngine
    {
        public static List<ParsedIge> LastParsed { get; } = new List<ParsedIge>();
        public static string LastLog { get; private set; } = string.Empty;

        /// <summary>Разобрать отчёт и вернуть список ИГЭ.</summary>
        public static List<ParsedIge> ParseReport(string pdfPath)
        {
            LastParsed.Clear();
            var log = new StringBuilder();

            try
            {
                using var pdf = PdfDocument.Open(pdfPath);
                log.AppendLine($"Страниц в отчёте: {pdf.NumberOfPages}");

                // Ищем страницы с таблицей характеристик
                var rows = new List<(double Y, List<string> Tokens)>();

                for (int p = 1; p <= pdf.NumberOfPages; p++)
                {
                    var page = pdf.GetPage(p);
                    var words = page.GetWords().ToList();
                    if (words.Count == 0) continue;

                    string pageText = string.Join(" ", words.Select(w => w.Text));
                    bool isCharacteristicsTable =
                        pageText.Contains("Норм.", StringComparison.OrdinalIgnoreCase) &&
                        (pageText.Contains("Модуль", StringComparison.OrdinalIgnoreCase) ||
                         pageText.Contains("сцеплен", StringComparison.OrdinalIgnoreCase));
                    if (!isCharacteristicsTable) continue;

                    log.AppendLine($"Таблица характеристик: страница {p}");

                    var grouped = words
                        .GroupBy(w => Math.Round(w.BoundingBox.Bottom / 4.0))
                        .OrderByDescending(g => g.Key);

                    foreach (var g in grouped)
                    {
                        var tokens = g.OrderBy(w => w.BoundingBox.Left).Select(w => w.Text.Trim()).ToList();
                        rows.Add((g.Key * 4.0, tokens));
                    }
                }

                if (rows.Count == 0)
                {
                    LastLog = log.AppendLine("Таблица характеристик не найдена.").ToString();
                    return LastParsed;
                }

                // Склеиваем строки: продолжение строки без полного набора чисел приклеиваем к предыдущей
                var merged = new List<(string Code, List<string> Numbers)>();
                foreach (var (_, tokens) in rows)
                {
                    string code = tokens.Count > 0 ? tokens[0].Trim().TrimEnd('.') : string.Empty;
                    var nums = tokens.Skip(1).Where(t => IsNumber(t)).ToList();

                    // Кодом считаем только то, после чего идёт полный набор чисел (15 колонок),
                    // иначе это продолжение предыдущей строки или номер страницы.
                    bool isCode = Regex.IsMatch(code, @"^([1-9]|1\d|2\d?)[абв]?$") && nums.Count >= 8;

                    if (isCode)
                    {
                        merged.Add((code, nums));
                    }
                    else
                    {
                        var allNums = tokens.Where(t => IsNumber(t)).ToList();
                        if (merged.Count > 0 && allNums.Count >= 3)
                            merged[merged.Count - 1].Numbers.AddRange(allNums);
                    }
                }

                foreach (var (code, numbers) in merged)
                {
                    // Полная строка таблицы 7.2 содержит 15 числовых колонок.
                    // Скальные грунты оформлены иначе — их пропускаем и сообщаем об этом.
                    if (numbers.Count < 12)
                    {
                        log.AppendLine($"  ИГЭ {code}: неполная строка ({numbers.Count} значений) — пропущен.");
                        continue;
                    }

                    var ige = new ParsedIge
                    {
                        Code = code,
                        DensityGCm3 = Num(numbers, 0),
                        ParticleDensityGCm3 = Num(numbers, 3),
                        DryDensityGCm3 = Num(numbers, 4),
                        WaterContentPct = Num(numbers, 5),
                        LiquidityIndex = numbers.Count > 6 ? Num(numbers, 6) : 0,
                        VoidRatio = numbers.Count > 7 ? Num(numbers, 7) : 0,
                        FrictionAngleDeg = numbers.Count > 9 ? Num(numbers, 9) : 0,
                        CohesionKpa = numbers.Count > 12 ? Num(numbers, 12) : 0,
                        DeformationModulusMpa = numbers.Count > 14 ? Num(numbers, 14) : 0
                    };

                    if (ige.DensityGCm3 <= 0) continue;
                    LastParsed.Add(ige);
                    log.AppendLine("  " + ige);
                }
            }
            catch (Exception ex)
            {
                log.AppendLine("Ошибка разбора: " + ex.Message);
            }

            LastLog = log.ToString();
            return LastParsed;
        }

        /// <summary>Перевод разобранных ИГЭ в слои для расчёта основания.</summary>
        public static List<SoilLayer> ToSoilLayers(IEnumerable<ParsedIge> parsed, double defaultThickness = 3.0)
        {
            var layers = new List<SoilLayer>();
            foreach (var ige in parsed)
            {
                layers.Add(new SoilLayer
                {
                    Name = $"ИГЭ-{ige.Code}",
                    ThicknessM = defaultThickness,
                    UnitWeightKnM3 = Math.Round(ige.DensityGCm3 * 10.0, 1),   // γ ≈ ρ·g, кН/м³
                    DeformationModulusMpa = ige.DeformationModulusMpa > 0 ? ige.DeformationModulusMpa : 15.0,
                    FrictionAngleDeg = ige.FrictionAngleDeg > 0 ? ige.FrictionAngleDeg : 20.0,
                    CohesionKpa = ige.CohesionKpa > 0 ? ige.CohesionKpa : 10.0
                });
            }
            return layers;
        }

        private static string NormalizeCode(string raw)
        {
            string t = (raw ?? string.Empty).Trim().TrimEnd('.');
            return t.Length <= 3 ? t.ToLowerInvariant().Replace('а', 'а') : t;
        }

        private static bool IsNumber(string token) =>
            Regex.IsMatch(token, @"^-?\d{1,4}([.,]\d{1,3})?$");

        private static double Num(List<string> list, int index)
        {
            if (index >= list.Count) return 0;
            return double.TryParse(list[index].Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double v)
                ? v : 0;
        }
    }
}
