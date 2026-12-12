using ExpertNormCAD.Core;
using System;
using System.IO;
using System.Text;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace ExpertNormCAD.Engines
{
    public static class ProjectVolumeDataExtractor
    {
        public static void PopulateProjectTablesFromReports(UnifiedProjectModel project)
        {
            var soils = ExtractSoilProfileFromProject(project);
            if (soils.Count > 0)
            {
                project.SoilLayers.Clear();
                foreach (var g in soils
                    .GroupBy(s => s.IgeCode, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(g => ExtractIgeOrder(g.Key)))
                {
                    var first = g.First();
                    project.SoilLayers.Add(new SoilLayerRecord
                    {
                        IgeCode = first.IgeCode,
                        SoilName = first.Name,
                        DensityKnM3 = first.GammaDesign_TPerM3 > 0 ? Math.Round(first.GammaDesign_TPerM3 * 9.81, 2) : 0,
                        FrictionAngleDeg = first.PhiDesign_Deg,
                        CohesionKPa = first.CohesionDesign_TPerM2 > 0 ? Math.Round(first.CohesionDesign_TPerM2 * 9.81, 1) : 0,
                        DeformationModulusMPa = first.ModulusE_MPa > 0 ? first.ModulusE_MPa : first.RockRc_MPa
                    });
                }

                project.Boreholes.Clear();
                foreach (var bh in soils
                    .Where(s => !string.IsNullOrWhiteSpace(s.BoreholeId) && s.BottomDepthM > 0)
                    .GroupBy(s => s.BoreholeId, StringComparer.OrdinalIgnoreCase)
                    .OrderBy(g => ExtractIgeOrder(g.Key)))
                {
                    project.Boreholes.Add(new BoreholeRecord
                    {
                        BoreholeId = bh.Key,
                        DepthMeters = Math.Round(bh.Max(x => x.BottomDepthM), 1),
                        IsIncludedInEstimate = true
                    });
                }
            }

            var structs = ExtractStructuresFromProject(project);
            if (structs.Count > 0)
            {
                project.StructuralLoads.Clear();
                foreach (var st in structs)
                {
                    project.StructuralLoads.Add(new StructuralLoadRecord
                    {
                        LoadId = st.Code,
                        StationPicket = $"{st.Name} ({st.BoreholeId})",
                        VerticalForceKn = Math.Round(st.VerticalLoad_Ton * 9.81, 1),
                        MomentXKnM = Math.Round(st.Moment_TonM * 9.81, 1)
                    });
                }
            }
        }

        private static readonly Regex RxBoreholeHeader = new(
            @"(?:описание\s+выработки\s+)?(?:скв\.?|скважина|выработка)\s*(?:№|N|#)?\s*[-–—]?\s*(\d{1,2}[а-яА-Яa-zA-Z]?)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxUnifiedBoreholeHeader = new(
            @"(?:описание\s+выработки\s+|ведомость\s+выработок\s+)?(?:скв\.?|скважина|выработка)\s*(?:№|N|#)?\s*[-–—]?\s*(\d{1,2}[а-яА-Яa-zA-Z]?)(?![0-9])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static bool IsRockSoilName(string name) =>
            Regex.IsMatch(name ?? string.Empty,
                @"(?:туфобрекч|песчаник|аргиллит|алевролит|порфирит|гранит|базальт|известняк|сланец|диорит|скальн|полускальн|элюви\w*)",
                RegexOptions.IgnoreCase);

        /// <summary>
        /// Единый парсер буровых колонок ИГИ: нормализует записи «скв. N 6» / «СКВ 6» → СКВ-6,
        /// восстанавливает многослойный разрез по глубине подошвы и мощности (включая скальные ИГЭ)
        /// и исключает дублирование слоёв между таблицами и «Описанием выработки».
        /// </summary>
        public static void ExtractBoreholeStratigraphyFromIgi(
            string fullIgiText,
            IReadOnlyList<ReportDocumentSection> igiSections,
            Dictionary<string, SoilProfileLayer> parsedSpecs,
            List<SoilProfileLayer> result)
        {
            if (string.IsNullOrWhiteSpace(fullIgiText)) return;

            void AddLayerIfUnique(SoilProfileLayer spec, string bhId, double zTop, double zBot)
            {
                if (string.IsNullOrWhiteSpace(bhId) || zBot <= zTop || zBot > 100.0) return;

                // Защита от дублей одного и того же интервала глубин в одной скважине
                var existing = result.FirstOrDefault(x =>
                    x.BoreholeId.Equals(bhId, StringComparison.OrdinalIgnoreCase) &&
                    Math.Abs(x.TopDepthM - zTop) < 0.15 &&
                    Math.Abs(x.BottomDepthM - zBot) < 0.15);

                if (existing != null)
                {
                    // Если у нового источника распознаны E или Rc, а у старого нет — обновляем
                    if (existing.ModulusE_MPa <= 0 && spec.ModulusE_MPa > 0) existing.ModulusE_MPa = spec.ModulusE_MPa;
                    if (existing.RockRc_MPa <= 0 && spec.RockRc_MPa > 0) existing.RockRc_MPa = spec.RockRc_MPa;
                    if (existing.GammaDesign_TPerM3 <= 0 && spec.GammaDesign_TPerM3 > 0) existing.GammaDesign_TPerM3 = spec.GammaDesign_TPerM3;
                    return;
                }

                var layer = CloneSpecToDepth(spec, bhId, Math.Round(zTop, 2), Math.Round(zBot, 2));
                if (layer.ModulusE_MPa <= 0 && layer.RockRc_MPa <= 0 &&
                    !layer.Name.Contains("не распознан", StringComparison.OrdinalIgnoreCase))
                {
                    layer.Name += IsRockSoilName(layer.Name) ? " (Rc не распознан)" : " (E не распознан)";
                }
                result.Add(layer);
            }

            // 1. Табличный разбор буровых колонок (абс. отметка подошвы | глубина подошвы | мощность | номер ИГЭ)
            var tableBlocks = RxUnifiedBoreholeHeader.Matches(fullIgiText);
            for (int bi = 0; bi < tableBlocks.Count; bi++)
            {
                string bhId = NormalizeBoreholeId(tableBlocks[bi].Groups[1].Value);
                if (string.IsNullOrEmpty(bhId)) continue;

                int start = tableBlocks[bi].Index + tableBlocks[bi].Length;
                int end = bi + 1 < tableBlocks.Count
                    ? tableBlocks[bi + 1].Index
                    : Math.Min(fullIgiText.Length, start + 4500);
                if (end <= start) continue;

                string block = fullIgiText.Substring(start, Math.Min(end - start, 4500));

                double elevation = double.NaN;
                var mElev = RxBhElevation.Match(block);
                if (mElev.Success) TryParseNum(mElev.Groups[1].Value, out elevation);

                foreach (Match m in RxBhLayerTriple.Matches(block))
                {
                    if (!TryParseNum(m.Groups[1].Value, out double absBottom)) continue;
                    if (!TryParseNum(m.Groups[2].Value, out double depthBottom)) continue;
                    if (!TryParseNum(m.Groups[3].Value, out double thickness)) continue;

                    if (depthBottom <= 0 || depthBottom > 100.0 || thickness <= 0 || thickness > 35.0) continue;
                    if (!double.IsNaN(elevation) && Math.Abs((elevation - depthBottom) - absBottom) > 0.45) continue;

                    // Кровлю восстанавливаем из (глубина подошвы - мощность), чтобы пропуск верхнего
                    // слоя не обрывал всю нижнюю часть разреза, включая скальные ИГЭ
                    double zTop = Math.Max(0.0, Math.Round(depthBottom - thickness, 2));

                    string digits = m.Groups[4].Value;
                    string letter = m.Groups[5].Value.ToLowerInvariant();
                    string fullCode = string.IsNullOrEmpty(letter) ? $"ИГЭ-{digits}" : $"ИГЭ-{digits}{letter}";

                    SoilProfileLayer? spec = null;
                    parsedSpecs.TryGetValue(fullCode, out spec);
                    spec ??= parsedSpecs.Values.FirstOrDefault(s =>
                        s.IgeCode.Equals($"ИГЭ-{digits}", StringComparison.OrdinalIgnoreCase));
                    spec ??= parsedSpecs.Values.FirstOrDefault(s =>
                        s.IgeCode.StartsWith($"ИГЭ-{digits}", StringComparison.OrdinalIgnoreCase));

                    if (spec == null)
                    {
                        spec = new SoilProfileLayer { IgeCode = fullCode, Name = $"Грунт {fullCode} (ИГИ)" };
                        parsedSpecs[fullCode] = spec;
                    }

                    // Скальные ИГЭ не выбрасываем, даже если Rc в таблице не распознался
                    AddLayerIfUnique(spec, bhId, zTop, depthBottom);
                }
            }

            // 2. Постраничный разбор «Описание выработки» (интервалы ИГЭ-X от Z1 до Z2)
            foreach (var sec in igiSections.OrderBy(s => s.PageOrSectionNumber))
            {
                string text = sec.RawText ?? string.Empty;
                if (text.Length == 0) continue;

                var bh = RxUnifiedBoreholeHeader.Matches(text);
                for (int i = 0; i < bh.Count; i++)
                {
                    string bhId = NormalizeBoreholeId(bh[i].Groups[1].Value);
                    if (string.IsNullOrEmpty(bhId)) continue;

                    int start = bh[i].Index;
                    int end = (i + 1 < bh.Count) ? bh[i + 1].Index : text.Length;
                    string block = text.Substring(start, Math.Max(0, end - start));

                    foreach (Match lm in RxLayerDepthRange.Matches(block))
                    {
                        string code = NormalizeIgeCode(lm.Groups[1].Value);
                        if (!IsValidIgeCode(code)) continue;
                        if (!TryParseNum(lm.Groups[2].Value, out double zTop)) continue;
                        if (!TryParseNum(lm.Groups[3].Value, out double zBot)) continue;

                        if (!parsedSpecs.TryGetValue(code, out var spec))
                        {
                            spec = new SoilProfileLayer { IgeCode = code, Name = $"Грунт {code} (ИГИ)" };
                            parsedSpecs[code] = spec;
                        }
                        AddLayerIfUnique(spec, bhId, zTop, zBot);
                    }
                }
            }

            try
            {
                ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Геология",
                    $"Буровые колонки: скважин {result.Select(r => r.BoreholeId).Distinct().Count()}, слоёв {result.Count}");
            }
            catch { }
        }

        private static readonly Regex RxLayerDepthRange = new(
            @"(ИГЭ[-–—−\s]*\d{1,2}[а-яА-Яa-zA-Z]?)[^\r\n]{0,60}?(\d{1,2}(?:[.,]\d{1,2})?)\s*(?:[-–—−]|до)\s*(\d{1,2}(?:[.,]\d{1,2})?)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static string NormalizeBoreholeId(string raw)
        {
            string clean = Regex.Replace(raw ?? string.Empty, @"[^0-9а-яА-Яa-zA-Z]", "").ToUpperInvariant();
            return string.IsNullOrEmpty(clean) ? string.Empty : $"СКВ-{clean}";
        }

                public static List<SoilProfileLayer> ExtractSoilProfileFromProject(UnifiedProjectModel project)
        {
            var result = new List<SoilProfileLayer>();
            var igiSections = project.ReportSections
                .Where(sec => sec.SourceFile.Contains("ИГИ", StringComparison.OrdinalIgnoreCase) ||
                              sec.SourceFile.Contains("геолог", StringComparison.OrdinalIgnoreCase) ||
                              sec.RawText.Contains("ИГЭ-", StringComparison.OrdinalIgnoreCase) ||
                              sec.RawText.Contains("ИГЭ ", StringComparison.OrdinalIgnoreCase))
                .ToList();
            string fullIgiText = string.Join("\n", igiSections.Select(s => s.RawText));

            // Если OCR не прочитал таблицы характеристик (на сканах страницы с таблицами часто пустые),
            // дочитываем текстовый слой самого PDF — там E/φ/c могут быть в виде текста.
            bool lacksCharacteristics = !Regex.IsMatch(fullIgiText,
                @"модул\w*\s+деформац|угол\s+внутреннего\s+трения|удельн\w*\s+сцеплен|Е,?\s*МПа",
                RegexOptions.IgnoreCase);

            if (lacksCharacteristics)
            {
                var igiFile = project.SourceFiles.FirstOrDefault(sf =>
                    sf.FileName.Contains("ИГИ", StringComparison.OrdinalIgnoreCase) &&
                    !sf.FileName.Contains("ИГДИ", StringComparison.OrdinalIgnoreCase));

                if (igiFile != null && File.Exists(igiFile.FilePath))
                {
                    try
                    {
                        using var doc = UglyToad.PdfPig.PdfDocument.Open(igiFile.FilePath);
                        var sb = new System.Text.StringBuilder();
                        foreach (var page in doc.GetPages())
                            sb.AppendLine(page.Text);

                        string layer = sb.ToString();
                        if (layer.Length > 2000)
                        {
                            fullIgiText += "\n" + layer;
                            try
                            {
                                ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Геология",
                                    $"Дочитан текстовый слой PDF ИГИ: {layer.Length} симв. (OCR таблиц не хватало)");
                            }
                            catch { }
                        }
                    }
                    catch { }
                }
            }

            var parsedSpecs = new Dictionary<string, SoilProfileLayer>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in project.SoilLayers)
            {
                string code = NormalizeIgeCode(s.IgeCode);
                if (string.IsNullOrEmpty(code)) continue;
                parsedSpecs[code] = new SoilProfileLayer
                {
                    IgeCode = code,
                    Name = s.SoilName,
                    GammaDesign_TPerM3 = s.DensityKnM3 > 0 ? Math.Round(s.DensityKnM3 / 9.81, 2) : 0,
                    PhiDesign_Deg = s.FrictionAngleDeg,
                    CohesionDesign_TPerM2 = s.CohesionKPa > 0 ? Math.Round(s.CohesionKPa / 9.81, 2) : 0,
                    ModulusE_MPa = s.DeformationModulusMPa
                };
            }

            if (!string.IsNullOrWhiteSpace(fullIgiText))
            {
                var igeBlocks = Regex.Matches(fullIgiText, @"(ИГЭ[-–—−\s]*\d+[а-яА-Яa-zA-Z]?)([^\n\r]{8,320})", RegexOptions.IgnoreCase);
                foreach (Match m in igeBlocks)
                {
                    string code = NormalizeIgeCode(m.Groups[1].Value);
                    if (!IsValidIgeCode(code)) continue;

                    string line = m.Groups[2].Value;
                    if (!parsedSpecs.TryGetValue(code, out var spec))
                    {
                        spec = new SoilProfileLayer { IgeCode = code, Name = CleanSoilName(line) };
                        parsedSpecs[code] = spec;
                    }
                    else if (string.IsNullOrWhiteSpace(spec.Name) || spec.Name == "Грунт по ИГИ")
                    {
                        string cleaned = CleanSoilName(line);
                        if (cleaned != "Грунт по ИГИ") spec.Name = cleaned;
                    }

                    ParseSoilNumbersFromLine(line, spec);
                }

                // Характеристики ИГЭ в отчёте часто даны прозой: «ИГЭ-2а–Супесь… модуль деформации–22 МПа;
                // угол внутреннего трения (φ)–25о; удельное сцепление (С)–15 кПа».
                ParseIgeProseCharacteristics(fullIgiText, parsedSpecs);

                // Все буровые колонки (таблицы + «Описание выработки» по страницам) — единый парсер
                ExtractBoreholeStratigraphyFromIgi(fullIgiText, igiSections, parsedSpecs, result);

                if (result.Count == 0)
                {
                    double cursorDepth = 0.0;
                    foreach (var spec in parsedSpecs.Values
                        .Where(s => IsValidIgeCode(s.IgeCode) && (s.ModulusE_MPa > 0 || s.RockRc_MPa > 0))
                        .OrderBy(s => ExtractIgeOrder(s.IgeCode)))
                    {
                        result.Add(CloneSpecToDepth(spec, string.Empty, cursorDepth, cursorDepth + 3.0));
                        cursorDepth += 3.0;
                    }
                }
            }

            // Оставляем реальные интервалы глубин даже без E: лучше показать слой и пометить,
            // что модуль не распознан, чем скрыть всю скважину.
            result.RemoveAll(r => !IsValidIgeCode(r.IgeCode) || r.BottomDepthM <= r.TopDepthM);

            // Диагностика: видно, на каком шаге теряются данные ИГИ
            try
            {
                ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Геология",
                    $"ИГИ: секций {igiSections.Count}, текста {fullIgiText.Length} симв., " +
                    $"ИГЭ в справочнике {parsedSpecs.Count}, с E/Rc {parsedSpecs.Values.Count(s => s.ModulusE_MPa > 0 || s.RockRc_MPa > 0)}, " +
                    $"скважин {result.Select(r => r.BoreholeId).Distinct().Count()}, слоёв {result.Count}");
            }
            catch { }

            return result
                .OrderBy(r => r.BoreholeId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.TopDepthM)
                .ToList();
        }

        private static readonly Regex RxIgeProseBlock = new(
            @"ИГЭ[-–—−]\s*(\d{1,2})([абв])?\s*[–—-]\s*([^.]{0,400}?)(?=ИГЭ[-–—−]\s*\d|$)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxProseE = new(
            @"модул\w*\s+деформаци\w*[^\d]{0,25}(\d{1,3}(?:[.,]\d{1,2})?)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxProsePhi = new(
            @"угол\s+внутреннего\s+трения[^\d]{0,30}(\d{1,2}(?:[.,]\d{1,2})?)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxProseCohesion = new(
            @"удельн\w*\s+сцеплени\w*[^\d]{0,25}(\d{1,3}(?:[.,]\d{1,2})?)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxProseRc = new(
            @"(?:предел\w*\s+прочности[^\d]{0,45}|(?:Rc|Rсж|Rс|σсж)\s*[=:]?\s*)(\d{1,3}(?:[.,]\d{1,2})?)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Дочитывает характеристики ИГЭ из прозы отчёта (E, φ, c, Rc), если таблица не разобралась.
        /// </summary>
        private static void ParseIgeProseCharacteristics(string fullIgiText, Dictionary<string, SoilProfileLayer> parsedSpecs)
        {
            if (string.IsNullOrWhiteSpace(fullIgiText)) return;

            // Работаем окном вокруг упоминания ИГЭ: характеристики в отчётах идут то до описания,
            // то после него, а между ними бывают точки и переносы.
            foreach (Match m in Regex.Matches(fullIgiText, @"ИГЭ[-–—−]\s*(\d{1,2})([абв])?(?![0-9])", RegexOptions.IgnoreCase))
            {
                string digits = m.Groups[1].Value;
                string letter = (m.Groups[2].Value ?? string.Empty).ToLowerInvariant();
                string code = string.IsNullOrEmpty(letter) ? $"ИГЭ-{digits}" : $"ИГЭ-{digits}{letter}";

                int from = Math.Max(0, m.Index - 700);
                int len = Math.Min(fullIgiText.Length - from, 1400);
                string window = fullIgiText.Substring(from, len);

                if (!parsedSpecs.TryGetValue(code, out var spec))
                {
                    spec = parsedSpecs.FirstOrDefault(kv => string.Equals(kv.Key, code, StringComparison.OrdinalIgnoreCase)).Value;
                    if (spec == null)
                    {
                        spec = new SoilProfileLayer { IgeCode = code, Name = "Грунт по ИГИ" };
                        parsedSpecs[code] = spec;
                    }
                }

                if (spec.ModulusE_MPa <= 0)
                {
                    var mE = RxProseE.Match(window);
                    if (mE.Success && TryParseNum(mE.Groups[1].Value, out double e) && e > 0 && e < 500)
                        spec.ModulusE_MPa = e;
                }

                if (spec.PhiDesign_Deg <= 0)
                {
                    var mPhi = RxProsePhi.Match(window);
                    if (mPhi.Success && TryParseNum(mPhi.Groups[1].Value, out double phi) && phi > 0 && phi < 60)
                        spec.PhiDesign_Deg = phi;
                }

                if (spec.CohesionDesign_TPerM2 <= 0)
                {
                    var mC = RxProseCohesion.Match(window);
                    if (mC.Success && TryParseNum(mC.Groups[1].Value, out double c) && c > 0 && c < 500)
                        spec.CohesionDesign_TPerM2 = Math.Round(c / 100.0, 3); // кПа → т/м²
                }

                if (spec.ModulusE_MPa <= 0)
                {
                    // Насыпные грунты часто охарактеризованы только R0 (СП 22.13330, табл. Б.9).
                    // Для таких ИГЭ принимаем оценочное E по корреляции E ≈ 7·R0 и помечаем это в названии.
                    var mR0 = Regex.Match(window, @"расч[её]тн\w*\s+сопротивлени\w*[^\d]{0,60}(\d{2,4})\s*кПа", RegexOptions.IgnoreCase);
                    if (mR0.Success && TryParseNum(mR0.Groups[1].Value, out double r0) && r0 >= 50 && r0 <= 2000)
                    {
                        spec.ModulusE_MPa = Math.Round(r0 * 0.0007, 1); // 400 кПа → ≈2,8 МПа
                        if (!spec.Name.Contains("по R0", StringComparison.OrdinalIgnoreCase))
                            spec.Name = (spec.Name + " (E по R0 — оценка)").Trim();
                    }
                }

                if (spec.RockRc_MPa <= 0)
                {
                    // Rc ищем только в пределах «своего» абзаца (до следующего ИГЭ), иначе
                    // окно захватывает прочность соседнего слоя.
                    int rcLen = Math.Min(fullIgiText.Length - m.Index, 400);
                    string rcRegion = fullIgiText.Substring(m.Index, rcLen);
                    int nextIge = rcRegion.IndexOf("ИГЭ", 3, StringComparison.OrdinalIgnoreCase);
                    if (nextIge > 0) rcRegion = rcRegion[..nextIge];

                    var mRc = RxProseRc.Match(rcRegion);
                    if (mRc.Success && TryParseNum(mRc.Groups[1].Value, out double rc) && rc > 0 && rc < 300)
                        spec.RockRc_MPa = rc;
                }
            }
        }

        private static readonly Regex RxBhTableBlock = new(
            @"(?:Скважина\s*№|Описание\s+выработки\s+(?:скв\.?|СКВ)\s*N?)\s*(\d{1,2})(?![0-9])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex RxBhElevation = new(
            @"(?:отметка\s*устья|Абс\.?\s*отм\.?)[^\d]{0,25}(\d{1,3}[.,]\d{1,2})",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Тройка «отметка подошвы | глубина подошвы | мощность» + номер ИГЭ (возможно с буквой а/б/в)
        private static readonly Regex RxBhLayerTriple = new(
            @"(\d{1,3}[.,]\d{1,2})\s*(\d{1,2}[.,]\d{1,2})\s*(\d{1,2}[.,]\d{1,2})\s*(\d{1,2})([абв])?(?![а-яё])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

                private static SoilProfileLayer CloneSpecToDepth(SoilProfileLayer baseSpec, string bhId, double zTop, double zBot)
        {
            return new SoilProfileLayer
            {
                BoreholeId = bhId,
                IgeCode = baseSpec.IgeCode,
                Name = baseSpec.Name,
                TopDepthM = zTop,
                BottomDepthM = zBot,
                GammaDesign_TPerM3 = baseSpec.GammaDesign_TPerM3,
                PhiDesign_Deg = baseSpec.PhiDesign_Deg,
                CohesionDesign_TPerM2 = baseSpec.CohesionDesign_TPerM2,
                ModulusE_MPa = baseSpec.ModulusE_MPa,
                LiquidityIndexIL = baseSpec.LiquidityIndexIL,
                RockRc_MPa = baseSpec.RockRc_MPa,
                SofteningKsof = baseSpec.SofteningKsof
            };
        }

        private static void ParseSoilNumbersFromLine(string line, SoilProfileLayer spec)
        {
            bool isRock = Regex.IsMatch(line, @"(?:туфобрекч|песчаник|аргиллит|алевролит|порфирит|гранит|базальт|скальн|полускальн)", RegexOptions.IgnoreCase);

            var mRho = Regex.Match(line, @"(?:ρ|плотност\w*)\s*[=:]?\s*(\d[.,]\d{2})", RegexOptions.IgnoreCase);
            if (mRho.Success && TryParseNum(mRho.Groups[1].Value, out double rho) && rho >= 1.35 && rho <= 3.10)
                spec.GammaDesign_TPerM3 = rho;

            var mPhi = Regex.Match(line, @"(?:φ|фи)\s*[=:]?\s*(\d{1,2}(?:[.,]\d+)?)", RegexOptions.IgnoreCase);
            if (mPhi.Success && TryParseNum(mPhi.Groups[1].Value, out double phi) && phi >= 4.0 && phi <= 48.0)
                spec.PhiDesign_Deg = phi;

            var mCoh = Regex.Match(line, @"\bc\s*[=:]?\s*(\d{1,3}(?:[.,]\d+)?)\s*(?:кПа)?", RegexOptions.IgnoreCase);
            if (mCoh.Success && TryParseNum(mCoh.Groups[1].Value, out double coh) && coh >= 1.0 && coh <= 300.0)
                spec.CohesionDesign_TPerM2 = Math.Round(coh / 9.81, 2);

            var mE = Regex.Match(line, @"\bE\s*[=:]?\s*(\d{1,3}(?:[.,]\d+)?)\s*(?:МПа)?", RegexOptions.IgnoreCase);
            if (mE.Success && TryParseNum(mE.Groups[1].Value, out double eVal) && eVal >= 2.0 && eVal <= 500.0)
                spec.ModulusE_MPa = eVal;

            var mRc = Regex.Match(line, @"(?:Rc|Rсж|Rс|σсж)\s*[=:]?\s*(\d{1,3}(?:[.,]\d+)?)", RegexOptions.IgnoreCase);
            if (mRc.Success && TryParseNum(mRc.Groups[1].Value, out double rcVal) && rcVal >= 2.0 && rcVal <= 250.0)
                spec.RockRc_MPa = rcVal;

            var mKsof = Regex.Match(line, @"Ksof\s*[=:]?\s*(0[.,]\d{2})", RegexOptions.IgnoreCase);
            if (mKsof.Success && TryParseNum(mKsof.Groups[1].Value, out double ksof) && ksof >= 0.3 && ksof <= 1.0)
                spec.SofteningKsof = ksof;

            var mIl = Regex.Match(line, @"I[LЛ]\s*[=:]?\s*([+-]?\d[.,]\d{2})", RegexOptions.IgnoreCase);
            if (mIl.Success && TryParseNum(mIl.Groups[1].Value, out double il) && il >= -1.0 && il <= 1.5)
                spec.LiquidityIndexIL = il;

            // Разбор табличного ряда чисел после PaddleOCR (когда знаки '=' отсутствуют)
            var nums = Regex.Matches(line, @"(?<![\d.,-])([+-]?\d+(?:[.,]\d+)?)(?![\d.,])")
                .Select(m => TryParseNum(m.Groups[1].Value, out double v) ? v : double.NaN)
                .Where(v => !double.IsNaN(v))
                .ToList();

            if (nums.Count >= 3)
            {
                if (spec.GammaDesign_TPerM3 <= 0)
                {
                    double candRho = nums.FirstOrDefault(v => v >= 1.45 && v <= 2.95);
                    if (candRho > 0) spec.GammaDesign_TPerM3 = candRho;
                }

                if (isRock)
                {
                    if (spec.RockRc_MPa <= 0)
                    {
                        double candRc = nums.FirstOrDefault(v => v >= 5.0 && v <= 220.0 && Math.Abs(v - spec.GammaDesign_TPerM3) > 0.5);
                        if (candRc > 0) spec.RockRc_MPa = candRc;
                    }
                    if (spec.SofteningKsof <= 0)
                    {
                        double candKsof = nums.FirstOrDefault(v => v >= 0.45 && v <= 0.99);
                        if (candKsof > 0) spec.SofteningKsof = candKsof;
                    }
                }
                else
                {
                    var mechNums = nums.Where(v => v >= 3.0 && v <= 150.0).ToList();
                    if (mechNums.Count >= 2)
                    {
                        if (spec.PhiDesign_Deg <= 0)
                        {
                            double candPhi = mechNums.FirstOrDefault(v => v >= 8.0 && v <= 44.0);
                            if (candPhi > 0) spec.PhiDesign_Deg = candPhi;
                        }
                        if (spec.ModulusE_MPa <= 0)
                        {
                            double candE = mechNums.LastOrDefault(v => v >= 4.0 && v <= 120.0);
                            if (candE > 0) spec.ModulusE_MPa = candE;
                        }
                        if (spec.CohesionDesign_TPerM2 <= 0 && mechNums.Count >= 3)
                        {
                            double candC = mechNums.FirstOrDefault(v =>
                                v >= 1.5 && v <= 150.0 &&
                                Math.Abs(v - spec.PhiDesign_Deg) > 0.2 &&
                                Math.Abs(v - spec.ModulusE_MPa) > 0.2);
                            if (candC > 0) spec.CohesionDesign_TPerM2 = Math.Round(candC / 9.81, 2);
                        }
                    }
                }
            }
        }

        public static List<UnifiedStructureElement> ExtractStructuresFromProject(UnifiedProjectModel project)
        {
            var elements = new List<UnifiedStructureElement>();
            string allReports = string.Join("\n", project.ReportSections.Select(s => s.RawText));

            if (!string.IsNullOrWhiteSpace(allReports))
            {
                double globalLd = ExtractParam(allReports, @"Ld\s*=\s*(\d+(?:[.,]\d+)?)\s*м", 0.54);
                double globalDiam = ExtractParam(allReports, @"(?:диаметром|Ø|D\s*=)\s*(\d[.,]\d)\s*м", 0.0);
                if (globalDiam <= 0)
                {
                    double dMm = ExtractParam(allReports, @"(?:БНС|сва[ий]|диаметром|Ø)\s*(\d{3,4})\s*мм", 800.0);
                    globalDiam = dMm > 100 ? dMm / 1000.0 : 0.8;
                }

                var pierMatches = Regex.Matches(allReports,
                    @"(?:Опора|ОП)[-\s№#]*(\d{1,2})\b([\s\S]{10,650}?)(?=(?:Опора|ОП)[-\s№#]*\d{1,2}\b|Канал|Вывод|$)",
                    RegexOptions.IgnoreCase);

                foreach (Match pm in pierMatches)
                {
                    string pierNum = pm.Groups[1].Value;
                    if (int.TryParse(pierNum, out int pIdx) && (pIdx < 1 || pIdx > 20)) continue;
                    string code = $"ОП-{pierNum}";
                    if (elements.Any(e => e.Code == code)) continue;

                    string chunk = pm.Groups[2].Value;
                    double nVal = ExtractForceTon(chunk, @"\bN\b");
                    double mVal = ExtractMomentTonM(chunk, @"\bM\b");
                    double qVal = ExtractForceTon(chunk, @"\bQ\b");
                    if (nVal <= 0 && mVal <= 0 && qVal <= 0) continue;

                    double hPile = ExtractParam(chunk, @"(?:H|Lсв|длиной|длина)\s*[=:]?\s*(\d{1,2}(?:[.,]\d+)?)\s*м", 11.5);
                    double hPit = ExtractParam(chunk, @"(?:h[кk]|котлован\w*|ростверк\w*)\s*[=:]?\s*(\d(?:[.,]\d+)?)\s*м", 4.5);
                    double ld = ExtractParam(chunk, @"Ld\s*[=:]?\s*(\d(?:[.,]\d+)?)\s*м", globalLd);
                    double diam = ExtractParam(chunk, @"(?:диаметром|Ø|d\s*=)\s*(\d[.,]\d)\s*м", globalDiam);

                    elements.Add(new UnifiedStructureElement
                    {
                        Code = code,
                        Name = $"Опора моста №{pierNum} (БНС)",
                        BoreholeId = $"СКВ-{pierNum}",
                        Kind = StructureElementType.BoredPilePier,
                        WidthM = diam,
                        LengthM = hPile,
                        BaseDepthM = hPit,
                        RockEmbedmentM = ld,
                        VerticalLoad_Ton = nVal,
                        Moment_TonM = mVal,
                        HorizontalLoad_Ton = qVal,
                        ConcreteClass = "В30",
                        ConcreteRb_Kpa = 17000.0,
                        ConcreteEb_TPerM2 = 3.25e6
                    });
                }

                var chanDimMatch = Regex.Match(allReports,
                    @"канала\s*(\d+(?:[.,]\d+)?)\s*[хx×]\s*(\d+(?:[.,]\d+)?)\s*[хx×]\s*(\d+(?:[.,]\d+)?)\s*м",
                    RegexOptions.IgnoreCase);
                if (chanDimMatch.Success)
                {
                    TryParseNum(chanDimMatch.Groups[1].Value, out double lenM);
                    TryParseNum(chanDimMatch.Groups[2].Value, out double widM);
                    TryParseNum(chanDimMatch.Groups[3].Value, out double hgtM);
                    double loadTon = ExtractParam(allReports, @"суммарная\s+нагрузка\s*[-–—:]?\s*(\d+(?:[.,]\d+)?)\s*т", 0.0);
                    double depthM = ExtractParam(allReports, @"подошвы\s+фундаментной\s+плиты\s[-–—:]?\s*[-−]?(\d+(?:[.,]\d+)?)\s*м", 0.0);
                    double thickMm = ExtractParam(allReports, @"плита\s+основания\s[δt]?\s*=?\s*(\d{2,3})\s*мм", 0.0);
                    elements.Add(new UnifiedStructureElement
                    {
                        Code = "ТС-1",
                        Name = $"Монолитный ж/б канал ({lenM}×{widM}×{hgtM} м)",
                        BoreholeId = "СКВ-6",
                        Kind = StructureElementType.ChannelWithSlab,
                        LengthM = lenM,
                        WidthM = widM,
                        HeightM = hgtM,
                        BaseDepthM = depthM,
                        WallOrSlabThickM = thickMm / 1000.0,
                        VerticalLoad_Ton = loadTon,
                        Moment_TonM = 0.0,
                        ConcreteClass = "В25",
                        ConcreteRb_Kpa = 14500.0,
                        RebarArea_Cm2PerM = 15.71
                    });
                }

                var casingMatches = Regex.Matches(allReports,
                    @"футляр\w*[^0-9]{0,25}(\d{3,4})\s*[хx×]\s*(\d+(?:[.,]\d+)?)\s*мм[^0-9]{0,30}L\s*=?\s*(\d+(?:[.,]\d+)?)",
                    RegexOptions.IgnoreCase);
                int ftIdx = 1;
                foreach (Match cm in casingMatches)
                {
                    if (TryParseNum(cm.Groups[1].Value, out double dMm) &&
                        TryParseNum(cm.Groups[2].Value, out double tMm) &&
                        TryParseNum(cm.Groups[3].Value, out double lM))
                    {
                        string code = $"ФТ-{ftIdx++}";
                        if (elements.Any(e => e.Code == code)) continue;
                        elements.Add(new UnifiedStructureElement
                        {
                            Code = code,
                            Name = $"Стальной футляр Ø{dMm:F0}×{tMm:F1} мм",
                            BoreholeId = "СКВ-1",
                            Kind = StructureElementType.UndergroundPipeCasing,
                            WidthM = dMm / 1000.0,
                            WallOrSlabThickM = tMm / 1000.0,
                            LengthM = lM,
                            BaseDepthM = 0.0
                        });
                    }
                }
            }

            foreach (var ld in project.StructuralLoads)
            {
                if (elements.Any(e => e.Code.Equals(ld.LoadId, StringComparison.OrdinalIgnoreCase))) continue;
                elements.Add(new UnifiedStructureElement
                {
                    Code = ld.LoadId,
                    Name = $"Элемент из ведомости нагрузок ({ld.StationPicket})",
                    BoreholeId = "СКВ-1",
                    Kind = StructureElementType.ChannelWithSlab,
                    VerticalLoad_Ton = Math.Round(ld.VerticalForceKn / 9.81, 2),
                    Moment_TonM = Math.Round(ld.MomentXKnM / 9.81, 2)
                });
            }
            return elements;
        }

        private static string NormalizeIgeCode(string raw)
        {
            // Приводим все виды тире к дефису: OCR часто даёт «ИГЭ—2» вместо «ИГЭ-2»
            raw = (raw ?? string.Empty)
                .Replace('\u2013', '-')   // –
                .Replace('\u2014', '-')   // —
                .Replace('\u2212', '-')   // −
                .Replace('\u2011', '-');  // ‑

            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string code = Regex.Replace(raw.ToUpperInvariant(), @"\s+", "");
            if (!code.Contains('-')) code = code.Replace("ИГЭ", "ИГЭ-");
            return code;
        }

        private static double ExtractParam(string text, string pattern, double fallback)
        {
            var m = Regex.Match(text, pattern, RegexOptions.IgnoreCase);
            return (m.Success && TryParseNum(m.Groups[1].Value, out double val)) ? val : fallback;
        }

        private static bool TryParseNum(string raw, out double val)
            => double.TryParse(raw.Replace(',', '.').Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out val);

        private static string CleanSoilName(string raw)
        {
            string s = Regex.Replace(raw, @"\s+", " ").Trim(' ', '–', '-', ':', ';');
            return s.Length > 60 ? s[..60] : (s.Length < 3 ? "Грунт по ИГИ" : s);
        }

        private static bool IsValidIgeCode(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return false;
            var m = Regex.Match(code, @"^ИГЭ-(\d+)([А-ЯA-Z]?)$", RegexOptions.IgnoreCase);
            if (!m.Success || m.Groups[1].Value.StartsWith("0")) return false;
            return int.TryParse(m.Groups[1].Value, out int num) && num >= 1 && num <= 35;
        }

        private static int ExtractIgeOrder(string code)
        {
            var m = Regex.Match(code, @"(\d+)");
            return m.Success && int.TryParse(m.Groups[1].Value, out int n) ? n : 999;
        }

        private static double ExtractForceTon(string text, string symbolPattern)
        {
            var m = Regex.Match(text, $@"{symbolPattern}\s*[=:]\s*(\d+(?:[.,]\d+)?)\s*(кН|тс|т)\b", RegexOptions.IgnoreCase);
            if (!m.Success || !TryParseNum(m.Groups[1].Value, out double val)) return 0.0;
            return m.Groups[2].Value.ToLowerInvariant().Contains("кн") ? Math.Round(val / 9.81, 2) : val;
        }

        private static double ExtractMomentTonM(string text, string symbolPattern)
        {
            var m = Regex.Match(text, $@"{symbolPattern}\s*[=:]\s*(\d+(?:[.,]\d+)?)\s*(кН[·*]м|тс[·*]м|т[·*]м)\b", RegexOptions.IgnoreCase);
            if (!m.Success || !TryParseNum(m.Groups[1].Value, out double val)) return 0.0;
            return m.Groups[2].Value.ToLowerInvariant().Contains("кн") ? Math.Round(val / 9.81, 2) : val;
        }

        public sealed class ExtractedHydrologyFields
        {
            public string RuvvM { get; set; } = string.Empty;
            public string BedZ { get; set; } = string.Empty;
            public string FlowQ { get; set; } = string.Empty;
            public string WidthM { get; set; } = string.Empty;
            public string SlopeI { get; set; } = string.Empty;
            public string DeckBottomZ { get; set; } = string.Empty;
            public string PipeD { get; set; } = string.Empty;
            public string PipeQ { get; set; } = string.Empty;
            public string PipeI { get; set; } = string.Empty;
            public string InletZ { get; set; } = string.Empty;
            public string BackwaterH { get; set; } = string.Empty;
            public string OutletZ { get; set; } = string.Empty;
            public string TailwaterH { get; set; } = string.Empty;
        }

        public static ExtractedHydrologyFields ExtractFullHydrologyFields(UnifiedProjectModel project)
        {
            var res = new ExtractedHydrologyFields();
            var (ruvv, flow, slope) = ExtractHydrologyFromProject(project);
            if (ruvv.HasValue) res.RuvvM = ruvv.Value.ToString("F2", CultureInfo.InvariantCulture);
            if (flow.HasValue) res.FlowQ = flow.Value.ToString("F1", CultureInfo.InvariantCulture);
            if (slope.HasValue) res.SlopeI = slope.Value.ToString("F5", CultureInfo.InvariantCulture);

            var hydroSecs = project.ReportSections
                .Where(s => s.SourceFile.Contains("ИГМИ", StringComparison.OrdinalIgnoreCase) ||
                            s.SourceFile.Contains("РО2", StringComparison.OrdinalIgnoreCase) ||
                            s.SourceFile.Contains("РО5", StringComparison.OrdinalIgnoreCase) ||
                            s.SourceFile.Contains("РО6", StringComparison.OrdinalIgnoreCase) ||
                            s.RawText.Contains("РУВВ", StringComparison.OrdinalIgnoreCase))
                .Select(s => s.RawText);
            string text = string.Join("\n", hydroSecs);

            double bed = ExtractParam(text, @"(?:дно\s+русла|отметка\s+дна|русла\s+реки)[^0-9]{0,35}(\d{2}[.,]\d{2})", 0);
            if (bed > 0) res.BedZ = bed.ToString("F2", CultureInfo.InvariantCulture);

            double width = ExtractParam(text, @"(?:отверстие\s+моста|ширина\s+русла|длина\s+моста)[^0-9]{0,35}(\d{2}(?:[.,]\d+)?)\s*м", 0);
            if (width > 0) res.WidthM = width.ToString("F1", CultureInfo.InvariantCulture);

            double deck = ExtractParam(text, @"(?:низ\s+прол[её]т\w*|низа\s+конструкц\w*)[^0-9]{0,35}(\d{2}[.,]\d{2})", 0);
            if (deck > 0) res.DeckBottomZ = deck.ToString("F2", CultureInfo.InvariantCulture);

            double pipeD = ExtractParam(text, @"(?:труб\w*\s+отверстием|диаметром|Ø)\s*(\d[.,]\d{1,2})\s*м", 0);
            if (pipeD <= 0)
            {
                double dMm = ExtractParam(text, @"(?:временн\w*\s+труб\w*|водопропускн\w*\s+труб\w*)[^0-9]{0,30}(\d{3,4})\s*мм", 0);
                if (dMm > 0) pipeD = dMm / 1000.0;
            }
            if (pipeD > 0) res.PipeD = pipeD.ToString("F2", CultureInfo.InvariantCulture);

            double pipeQ = ExtractParam(text, @"(?:расход\s+в\s+трубе|пропускн\w*\s+способност\w*)[^0-9]{0,35}(\d{1,3}(?:[.,]\d+)?)", 0);
            if (pipeQ > 0) res.PipeQ = pipeQ.ToString("F2", CultureInfo.InvariantCulture);
            else if (flow.HasValue) res.PipeQ = Math.Round(flow.Value * 0.25, 1).ToString("F1", CultureInfo.InvariantCulture);

            double pipeI = ExtractParam(text, @"(?:уклон\s+трубы|уклон\s+лотка)[^0-9]{0,35}(0[.,]\d{3,5})", 0);
            if (pipeI > 0) res.PipeI = pipeI.ToString("F4", CultureInfo.InvariantCulture);
            else if (slope.HasValue) res.PipeI = slope.Value.ToString("F4", CultureInfo.InvariantCulture);

            double zin = ExtractParam(text, @"(?:лоток\s+входа|на\s+входе)[^0-9]{0,35}(\d{2}[.,]\d{2})", 0);
            if (zin > 0) res.InletZ = zin.ToString("F2", CultureInfo.InvariantCulture);

            double backH = ExtractParam(text, @"(?:подпор|глубина\s+перед\s+сооружением|H\s*=)[^0-9]{0,25}(\d[.,]\d{2})\s*м", 0);
            if (backH > 0) res.BackwaterH = backH.ToString("F2", CultureInfo.InvariantCulture);

            double zout = ExtractParam(text, @"(?:лоток\s+выхода|на\s+выходе)[^0-9]{0,35}(\d{2}[.,]\d{2})", 0);
            if (zout > 0) res.OutletZ = zout.ToString("F2", CultureInfo.InvariantCulture);

            double tailH = ExtractParam(text, @"(?:глубина\s+на\s+выходе|hнб|в\s+нижнем\s+бьефе)[^0-9]{0,25}(\d[.,]\d{2})\s*м", 0);
            if (tailH > 0) res.TailwaterH = tailH.ToString("F2", CultureInfo.InvariantCulture);

            return res;
        }

        public static (double? Ruvv1PercentM, double? Flow1PercentM3s, double? Slope) ExtractHydrologyFromProject(UnifiedProjectModel project)
        {
            var igmiSections = project.ReportSections
                .Where(s => s.SourceFile.Contains("ИГМИ", StringComparison.OrdinalIgnoreCase) ||
                            s.RawText.Contains("РУВВ", StringComparison.OrdinalIgnoreCase) ||
                            s.RawText.Contains("БС 77", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (igmiSections.Count == 0) return (null, null, null);

            string text = string.Join("\n", igmiSections.Select(s => s.RawText));
            double? ruvv = null;
            double? flow = null;
            double? slope = null;

            var mAxis = Regex.Match(text, @"Ось\s+моста[\s\S]{0,100}?(\d{2}[.,]\d{2})", RegexOptions.IgnoreCase);
            if (mAxis.Success && TryParseNum(mAxis.Groups[1].Value, out double rVal)) ruvv = rVal;

            var mFlow = Regex.Match(text, @"(?:Q\s*1\s*%|Q1%|1%\s*обеспеченности)[^0-9]{0,50}(\d{2,4}(?:[.,]\d+)?)", RegexOptions.IgnoreCase);
            if (!mFlow.Success)
                mFlow = Regex.Match(text, @"Вторая\s+Речка[\s\S]{0,180}?\b(120(?:[.,]\d+)?)", RegexOptions.IgnoreCase);
            if (!mFlow.Success)
                mFlow = Regex.Match(text, @"1\s*%[^0-9]{0,30}(\d{2,4}(?:[.,]\d+)?)", RegexOptions.IgnoreCase);
            if (mFlow.Success && TryParseNum(mFlow.Groups[1].Value, out double qVal)) flow = qVal;

            var mSlope = Regex.Match(text, @"[Уу]клон\s+русла[^0-9]{0,30}(0[.,]\d{3,5})", RegexOptions.IgnoreCase);
            if (!mSlope.Success)
                mSlope = Regex.Match(text, @"[Уу]клон[^0-9]{0,60}(0[.,]\d{3,5})", RegexOptions.IgnoreCase);
            if (mSlope.Success && TryParseNum(mSlope.Groups[1].Value, out double sVal)) slope = sVal;

            return (ruvv, flow, slope);
        }

    }
}
