using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Engines
{
    public enum StructureElementType
    {
        BoredPilePier,
        ChannelWithSlab,
        RetainingWall,
        UndergroundPipeCasing
    }

    public sealed class SoilProfileLayer
    {
        public string BoreholeId { get; set; } = "СКВ-1";
        public string IgeCode { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public double TopDepthM { get; set; }
        public double BottomDepthM { get; set; }
        public double GammaDesign_TPerM3 { get; set; }
        public double PhiDesign_Deg { get; set; }
        public double CohesionDesign_TPerM2 { get; set; }
        public double ModulusE_MPa { get; set; }
        public double LiquidityIndexIL { get; set; }
        public double RockRc_MPa { get; set; }
        public double SofteningKsof { get; set; } = 1.0;
    }

    public sealed class UnifiedStructureElement
    {
        public bool IsIncluded { get; set; } = true;
        public string Code { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string BoreholeId { get; set; } = "СКВ-1";
        public StructureElementType Kind { get; set; }
        public double WidthM { get; set; }
        public double LengthM { get; set; }
        public double HeightM { get; set; }
        public double BaseDepthM { get; set; }
        public double WallOrSlabThickM { get; set; }
        public double RockEmbedmentM { get; set; }
        public bool IsFixedHead { get; set; } = false;
        public double VerticalLoad_Ton { get; set; }
        public double Moment_TonM { get; set; }
        public double HorizontalLoad_Ton { get; set; }
        public double SurfaceLiveLoad_TPerM2 { get; set; } = 3.5;
        public string ConcreteClass { get; set; } = "В25";
        public double ConcreteRb_Kpa { get; set; } = 14500.0;
        public double ConcreteEb_TPerM2 { get; set; } = 3.06e6;
        public double RebarRs_Kpa { get; set; } = 435000.0;
        public double TotalRebarArea_Cm2 { get; set; } = 60.8;
        public double RebarArea_Cm2PerM { get; set; } = 15.71;
    }

    public sealed class PileFemProfilePoint
    {
        public double DepthFromGroundM { get; set; }
        public double DepthBelowPitM { get; set; }
        public double DisplacementM { get; set; }
        public double RotationDeg { get; set; }
        public double Moment_TonM { get; set; }
        public double Shear_Ton { get; set; }
        public double SoilPressure_TPerM2 { get; set; }
        public double SoilLimit_TPerM2 { get; set; }
    }

    public sealed class PileFemResult
    {
        public double HeadDisplacementM { get; set; }
        public double HeadRotationDeg { get; set; }
        public double MaxMoment_TonM { get; set; }
        public double DepthOfMaxMomentBelowPitM { get; set; }
        public double MaxSoilPressureRatio { get; set; }
        public double CriticalSoilDepthBelowPitM { get; set; }
        public double ActingSoilPressure_TPerM2 { get; set; }
        public double LimitSoilPressure_TPerM2 { get; set; }
        public List<PileFemProfilePoint> Curve { get; } = new();
    }

    public sealed class UnifiedInteractionResult
    {
        public string BoreholeId { get; set; } = string.Empty;
        public string ElementCode { get; set; } = string.Empty;
        public string ElementName { get; set; } = string.Empty;
        public string Direction { get; set; } = string.Empty;
        public string CheckTitle { get; set; } = string.Empty;
        public string NormativeRef { get; set; } = string.Empty;
        public string FormulaDetails { get; set; } = string.Empty;
        public double ActingValue { get; set; }
        public double LimitValue { get; set; }
        public string Unit { get; set; } = string.Empty;
        public double UtilizationK => LimitValue > 1e-6 ? Math.Round(ActingValue / LimitValue, 3) : 0.0;

        /// <summary>Для элемента не нашлось слоёв ИГЭ по его скважине — расчёт не выполнялся.</summary>
        public bool HasMissingGeology { get; set; }

        public string Status =>
            HasMissingGeology ? "⛔ НЕТ ДАННЫХ ИГИ" :
            (LimitValue <= 1e-6 || ActingValue <= 1e-6) ? "⚠ НЕТ НАГРУЗКИ" :
            UtilizationK > 1.0 ? "🔴 ПРЕВЫШЕНИЕ" :
            UtilizationK >= 0.85 ? "🟠 НА ГРАНИ" :
            "🟢 В ДОПУСКЕ";
    }

    public sealed class UnifiedCalculationSummary
    {
        public List<UnifiedInteractionResult> Rows { get; } = new();
        public Dictionary<string, PileFemResult> PileFemDetails { get; } = new();
        public double AvgSubgradeC1_KnM3 { get; set; }
        public double AvgSubgradeC2_KnM { get; set; }
        public int CriticalCount => Rows.Count(r => r.UtilizationK > 1.0);
        public int BorderlineCount => Rows.Count(r => r.UtilizationK >= 0.85 && r.UtilizationK <= 1.0);

        /// <summary>Причины, по которым часть элементов не рассчитана (нет слоёв ИГЭ, нет интервалов и т. п.).</summary>
        public List<string> Warnings { get; } = new();
    }

    public static class UnifiedSoilStructureEngine
    {
        public static UnifiedCalculationSummary CalculateAll(
            IReadOnlyList<SoilProfileLayer> allSoils,
            IReadOnlyList<UnifiedStructureElement> elements)
        {
            var summary = new UnifiedCalculationSummary();
            if (allSoils == null || allSoils.Count == 0 ||
                allSoils.All(s => s.ModulusE_MPa <= 0 && s.RockRc_MPa <= 0))
            {
                summary.Warnings.Add("⛔ РАСЧЁТ ЗАБЛОКИРОВАН: в проекте отсутствуют достоверные слои ИГЭ с интервалами глубин и модулем деформации E. Заполните таблицу ИГЭ или загрузите том ИГИ с таблицей характеристик.");
                return summary;
            }

            double sumC1 = 0, sumC2 = 0;
            int c1Count = 0;

            foreach (var el in elements.Where(e => e.IsIncluded))
            {
                // Берём весь разрез: верхние слои насыпи нужны для веса вышележащего грунта,
                // а наличие E/Rc проверяем по скважине целиком
                var bhSoils = allSoils
                    .Where(s => s.BoreholeId.Equals(el.BoreholeId, StringComparison.OrdinalIgnoreCase) &&
                                s.BottomDepthM > s.TopDepthM)
                    .OrderBy(s => s.TopDepthM)
                    .ToList();

                if (bhSoils.Count == 0 || !bhSoils.Any(s => s.ModulusE_MPa > 0 || s.RockRc_MPa > 0))
                {
                    // Подменять скважину нельзя: элемент относится к своей выработке.
                    // Показываем честный статус «нет данных ИГИ», а не зелёный результат по чужому разрезу.
                    summary.Warnings.Add($"⛔ НЕТ ДАННЫХ ИГИ: для элемента «{el.Code} {el.Name}» нет слоёв по скважине «{el.BoreholeId}».");
                    summary.Rows.Add(new UnifiedInteractionResult
                    {
                        BoreholeId = el.BoreholeId,
                        ElementCode = el.Code,
                        ElementName = el.Name,
                        Direction = "Конструкция → Грунт",
                        CheckTitle = "Расчёт не выполнен: нет данных ИГИ по скважине",
                        NormativeRef = "СП 22.13330.2016, СП 24.13330.2021",
                        HasMissingGeology = true
                    });
                    continue;
                }

                if (!bhSoils.Any(s => s.BottomDepthM > s.TopDepthM + 0.01))
                {
                    summary.Warnings.Add($"По скважине «{el.BoreholeId}» загружены характеристики ИГЭ, но не заданы интервалы глубин (Z_верх и Z_низ).");
                    continue;
                }

                try
                {
                    switch (el.Kind)
                    {
                        case StructureElementType.BoredPilePier:
                            EvaluateBoredPileFem(el, bhSoils, summary);
                            break;
                        case StructureElementType.ChannelWithSlab:
                            var (c1, c2) = EvaluateChannel(el, bhSoils, summary);
                            if (c1 > 0) { sumC1 += c1; sumC2 += c2; c1Count++; }
                            break;
                        case StructureElementType.RetainingWall:
                            EvaluateRetainingWall(el, bhSoils, summary);
                            break;
                        case StructureElementType.UndergroundPipeCasing:
                            EvaluatePipeCasing(el, bhSoils, summary);
                            break;
                    }
                }
                catch (Exception ex)
                {
                    summary.Warnings.Add($"⚠ {el.Code} {el.Name}: {ex.Message}");
                }
            }

            if (c1Count > 0)
            {
                summary.AvgSubgradeC1_KnM3 = Math.Round(sumC1 / c1Count, 1);
                summary.AvgSubgradeC2_KnM = Math.Round(sumC2 / c1Count, 1);
            }
            return summary;
        }

        private static SoilProfileLayer GetLayerAtDepth(IReadOnlyList<SoilProfileLayer> soils, double depthM)
        {
            var layer = soils.FirstOrDefault(s => depthM >= s.TopDepthM - 1e-4 && depthM <= s.BottomDepthM + 1e-4);
            if (layer == null)
            {
                double maxZ = soils.Max(s => s.BottomDepthM);
                throw new InvalidOperationException(
                    $"Глубина {depthM:F2} м выходит за пределы изученного разреза скважины «{soils[0].BoreholeId}» (макс. глубина {maxZ:F2} м). Уточните глубину слоя ИГЭ.");
            }
            return layer;
        }

        private static double GetWeightedGammaAbove(IReadOnlyList<SoilProfileLayer> soils, double depthM)
        {
            if (depthM <= 0.05) return soils[0].GammaDesign_TPerM3;
            double z = 0, weighted = 0, total = 0;
            foreach (var s in soils)
            {
                if (z >= depthM) break;
                double top = Math.Max(z, s.TopDepthM);
                double bot = Math.Min(depthM, s.BottomDepthM);
                double h = bot - top;
                if (h <= 0) continue;
                double gamma = s.GammaDesign_TPerM3 > 0 ? s.GammaDesign_TPerM3 : 1.85;
                weighted += gamma * h;
                total += h;
                z = bot;
            }
            return total > 0 ? weighted / total : soils[0].GammaDesign_TPerM3;
        }

        private static double GetLateralProportionalityK(SoilProfileLayer layer)
        {
            string n = layer.Name.ToLowerInvariant();
            if (layer.RockRc_MPa > 5.0 || n.Contains("туфобрекч") || n.Contains("песчаник") || n.Contains("скальн"))
                return 8000.0;
            if (layer.LiquidityIndexIL <= 0.0)
                return n.Contains("супес") ? 1800.0 : 1400.0;
            if (layer.LiquidityIndexIL <= 0.25) return 1000.0;
            if (layer.LiquidityIndexIL <= 0.50) return 650.0;
            return 350.0;
        }

        public static PileFemResult SolvePileLateralFem(UnifiedStructureElement el, IReadOnlyList<SoilProfileLayer> bhSoils)
        {
            const int numElem = 50;
            int numNodes = numElem + 1;
            int dof = numNodes * 2;

            double d = Math.Max(0.2, el.WidthM);
            double totalPileLen = Math.Max(2.0, el.LengthM);
            double pitDepth = Math.Clamp(el.BaseDepthM, 0.0, totalPileLen - 0.5);
            double embeddedLen = totalPileLen - pitDepth;
            double dz = embeddedLen / numElem;
            double bp = 0.9 * (1.5 * d + 0.5);
            double ib = Math.PI * Math.Pow(d, 4) / 64.0;
            double ei = el.ConcreteEb_TPerM2 * ib;

            var kGlobal = new double[dof, dof];
            var fGlobal = new double[dof];
            fGlobal[0] = el.HorizontalLoad_Ton;
            fGlobal[1] = el.Moment_TonM;

            double c1 = 12.0 * ei / (dz * dz * dz);
            double c2 = 6.0 * ei / (dz * dz);
            double c3 = 4.0 * ei / dz;
            double c4 = 2.0 * ei / dz;
            for (int e = 0; e < numElem; e++)
            {
                int i = e * 2;
                double[,] ke =
                {
                    {  c1,  c2, -c1,  c2 },
                    {  c2,  c3, -c2,  c4 },
                    { -c1, -c2,  c1, -c2 },
                    {  c2,  c4, -c2,  c3 }
                };
                for (int r = 0; r < 4; r++)
                    for (int c = 0; c < 4; c++)
                        kGlobal[i + r, i + c] += ke[r, c];
            }

            for (int n = 0; n < numNodes; n++)
            {
                double zBelowPit = n * dz;
                double zFromGround = pitDepth + zBelowPit;
                var layer = GetLayerAtDepth(bhSoils, zFromGround);
                double kProp = GetLateralProportionalityK(layer);
                double weight = (n == 0 || n == numNodes - 1) ? 0.5 : 1.0;
                double springK = kProp * zBelowPit * bp * dz * weight;
                kGlobal[n * 2, n * 2] += springK;
            }

            if (el.RockEmbedmentM >= 0.5)
                kGlobal[(numNodes - 1) * 2, (numNodes - 1) * 2] += 1e8;
            if (el.IsFixedHead)
                kGlobal[1, 1] += 1e10;

            double[] u = SolveLinearSystemGauss(kGlobal, fGlobal);
            var res = new PileFemResult
            {
                HeadDisplacementM = Math.Round(Math.Abs(u[0]), 4),
                HeadRotationDeg = Math.Round(Math.Abs(u[1]) * 180.0 / Math.PI, 3)
            };

            double maxM = 0, zOfMaxM = 0, maxPressureRatio = 0, critDepth = 0, critActP = 0, critLimP = 1.0;
            for (int n = 0; n < numNodes; n++)
            {
                double zBelowPit = n * dz;
                double zFromGround = pitDepth + zBelowPit;
                var layer = GetLayerAtDepth(bhSoils, zFromGround);
                double kProp = GetLateralProportionalityK(layer);
                double disp = u[n * 2];
                double rotRad = u[n * 2 + 1];

                double moment = 0, shear = 0;
                if (n < numElem)
                {
                    double u1 = u[n * 2], t1 = u[n * 2 + 1];
                    double u2 = u[(n + 1) * 2], t2 = u[(n + 1) * 2 + 1];
                    moment = Math.Abs(ei * (-6.0 * u1 / (dz * dz) - 4.0 * t1 / dz + 6.0 * u2 / (dz * dz) - 2.0 * t2 / dz));
                    shear = Math.Abs(ei * (12.0 * u1 / (dz * dz * dz) + 6.0 * t1 / (dz * dz) - 12.0 * u2 / (dz * dz * dz) + 6.0 * t2 / (dz * dz)));
                }
                else if (res.Curve.Count > 0)
                {
                    moment = res.Curve[^1].Moment_TonM * 0.1;
                }

                if (moment > maxM)
                {
                    maxM = moment;
                    zOfMaxM = zBelowPit;
                }

                double sigmaAct = Math.Abs(kProp * zBelowPit * disp);
                double phiRad = layer.PhiDesign_Deg * Math.PI / 180.0;
                double sigmaLim = layer.RockRc_MPa > 1.0
                    ? layer.RockRc_MPa * 101.97 * layer.SofteningKsof * 0.25
                    : Math.Max(2.0, (4.0 / Math.Cos(phiRad)) * (layer.GammaDesign_TPerM3 * zFromGround * Math.Tan(phiRad) + layer.CohesionDesign_TPerM2));

                if (zBelowPit >= 0.5 && sigmaLim > 0.1)
                {
                    double ratio = sigmaAct / sigmaLim;
                    if (ratio > maxPressureRatio)
                    {
                        maxPressureRatio = ratio;
                        critDepth = zBelowPit;
                        critActP = sigmaAct;
                        critLimP = sigmaLim;
                    }
                }

                res.Curve.Add(new PileFemProfilePoint
                {
                    DepthFromGroundM = Math.Round(zFromGround, 2),
                    DepthBelowPitM = Math.Round(zBelowPit, 2),
                    DisplacementM = Math.Round(disp, 5),
                    RotationDeg = Math.Round(rotRad * 180.0 / Math.PI, 3),
                    Moment_TonM = Math.Round(moment, 3),
                    Shear_Ton = Math.Round(shear, 2),
                    SoilPressure_TPerM2 = Math.Round(sigmaAct, 2),
                    SoilLimit_TPerM2 = Math.Round(sigmaLim, 2)
                });
            }

            res.MaxMoment_TonM = Math.Round(maxM, 3);
            res.DepthOfMaxMomentBelowPitM = Math.Round(zOfMaxM, 2);
            res.MaxSoilPressureRatio = Math.Round(maxPressureRatio, 3);
            res.CriticalSoilDepthBelowPitM = Math.Round(critDepth, 2);
            res.ActingSoilPressure_TPerM2 = Math.Round(critActP, 2);
            res.LimitSoilPressure_TPerM2 = Math.Round(critLimP, 2);
            return res;
        }

        private static double[] SolveLinearSystemGauss(double[,] a, double[] b)
        {
            int n = b.Length;
            var aug = new double[n, n + 1];
            for (int i = 0; i < n; i++)
            {
                for (int j = 0; j < n; j++) aug[i, j] = a[i, j];
                aug[i, n] = b[i];
            }

            for (int col = 0; col < n; col++)
            {
                int pivot = col;
                double maxVal = Math.Abs(aug[col, col]);
                for (int row = col + 1; row < n; row++)
                {
                    if (Math.Abs(aug[row, col]) > maxVal)
                    {
                        maxVal = Math.Abs(aug[row, col]);
                        pivot = row;
                    }
                }
                if (pivot != col)
                {
                    for (int k = col; k <= n; k++)
                        (aug[col, k], aug[pivot, k]) = (aug[pivot, k], aug[col, k]);
                }
                double diag = aug[col, col];
                if (Math.Abs(diag) < 1e-14) continue;
                for (int row = col + 1; row < n; row++)
                {
                    double factor = aug[row, col] / diag;
                    for (int k = col; k <= n; k++)
                        aug[row, k] -= factor * aug[col, k];
                }
            }

            var x = new double[n];
            for (int i = n - 1; i >= 0; i--)
            {
                double sum = aug[i, n];
                for (int j = i + 1; j < n; j++)
                    sum -= aug[i, j] * x[j];
                x[i] = Math.Abs(aug[i, i]) > 1e-14 ? sum / aug[i, i] : 0.0;
            }
            return x;
        }

        private static void EvaluateBoredPileFem(
            UnifiedStructureElement el,
            IReadOnlyList<SoilProfileLayer> bhSoils,
            UnifiedCalculationSummary summary)
        {
            double d = Math.Max(0.2, el.WidthM);
            double l = Math.Max(1.0, el.LengthM);
            double areaTip = Math.PI * d * d * 0.25;
            double perim = Math.PI * d;

            var tipCandidates = bhSoils.Where(s => l >= s.TopDepthM && l <= s.BottomDepthM).ToList();
            var tipLayer = tipCandidates.FirstOrDefault(s => s.RockRc_MPa > 1.0) ?? tipCandidates.FirstOrDefault() ?? bhSoils.Last();
            double fdTon;
            string fdNote;
            if (tipLayer.RockRc_MPa > 1.0)
            {
                double rcTPerM2 = tipLayer.RockRc_MPa * 101.97 * tipLayer.SofteningKsof;
                double kFrac = tipLayer.Name.Contains("сильнотрещ", StringComparison.OrdinalIgnoreCase) ? 0.35 : 0.65;
                fdTon = rcTPerM2 * kFrac * (areaTip + 0.15 * perim * el.RockEmbedmentM);
                fdNote = $"{tipLayer.IgeCode} ({el.BoreholeId}), Rc={tipLayer.RockRc_MPa} МПа, заделка {el.RockEmbedmentM} м";
            }
            else
            {
                double rTipTPerM2 = Math.Max(120.0, tipLayer.ModulusE_MPa * 14.0);
                double sideSum = 0;
                double zCur = el.BaseDepthM;
                while (zCur < l)
                {
                    double dz = Math.Min(2.0, l - zCur);
                    var sl = GetLayerAtDepth(bhSoils, zCur + dz * 0.5);
                    double fi = Math.Clamp(sl.CohesionDesign_TPerM2 * 0.8 + (zCur + dz * 0.5) * sl.GammaDesign_TPerM3 * Math.Tan(sl.PhiDesign_Deg * Math.PI / 180.0) * 0.45, 1.5, 9.5);
                    sideSum += fi * dz;
                    zCur += dz;
                }
                fdTon = 0.8 * rTipTPerM2 * areaTip + 0.7 * perim * sideSum;
                fdNote = $"Дисперсный разрез ({el.BoreholeId}, подошва {tipLayer.IgeCode})";
            }

            summary.Rows.Add(new UnifiedInteractionResult
            {
                BoreholeId = el.BoreholeId,
                ElementCode = el.Code,
                ElementName = el.Name,
                Direction = "Конструкция → Грунт",
                CheckTitle = "Несущая способность БНС по грунту (Fd / γg)",
                NormativeRef = "СП 24.13330.2021 п. 7.2",
                FormulaDetails = $"Fd = {fdTon:F2} т, γg = 1.4 ({fdNote})",
                ActingValue = Math.Round(el.VerticalLoad_Ton, 2),
                LimitValue = Math.Round(fdTon / 1.4, 2),
                Unit = "т"
            });

            var fem = SolvePileLateralFem(el, bhSoils);
            summary.PileFemDetails[el.Code] = fem;
            summary.Rows.Add(new UnifiedInteractionResult
            {
                BoreholeId = el.BoreholeId,
                ElementCode = el.Code,
                ElementName = el.Name,
                Direction = "Конструкция → Грунт",
                CheckTitle = $"Устойчивость грунта вокруг БНС (МКЭ, z={fem.CriticalSoilDepthBelowPitM:F2} м)",
                NormativeRef = "СП 24.13330.2021 Приложение В, ф. (В.7)",
                FormulaDetails = $"u0={fem.HeadDisplacementM * 1000:F1} мм, ψ0={fem.HeadRotationDeg:F3}°, σ={fem.ActingSoilPressure_TPerM2:F2}/{fem.LimitSoilPressure_TPerM2:F2} т/м²",
                ActingValue = fem.ActingSoilPressure_TPerM2,
                LimitValue = fem.LimitSoilPressure_TPerM2,
                Unit = "т/м²"
            });

            double rbTonM2 = el.ConcreteRb_Kpa / 9.81;
            double rsTonM2 = el.RebarRs_Kpa / 9.81;
            double asM2 = el.TotalRebarArea_Cm2 * 1e-4;
            double rSec = d * 0.5;
            double rS = rSec - 0.05;
            double xi = Math.Clamp((el.VerticalLoad_Ton + rsTonM2 * asM2) / (rbTonM2 * areaTip + 2.55 * rsTonM2 * asM2), 0.15, 0.75);
            double sinPiXi = Math.Sin(Math.PI * xi);
            double mUltTonM = (2.0 / 3.0) * rbTonM2 * areaTip * rSec * Math.Pow(sinPiXi, 3) / Math.PI
                              + rsTonM2 * asM2 * rS * (sinPiXi / Math.PI + 0.25);
            summary.Rows.Add(new UnifiedInteractionResult
            {
                BoreholeId = el.BoreholeId,
                ElementCode = el.Code,
                ElementName = el.Name,
                Direction = "Грунт → Конструкция",
                CheckTitle = $"Прочность ж/б сечения БНС (Mz,max на z={fem.DepthOfMaxMomentBelowPitM:F2} м)",
                NormativeRef = "СП 63.13330.2018 п. 8.1.14 / Пособие к СП 52-101",
                FormulaDetails = $"Mz,max={fem.MaxMoment_TonM:F3} т·м, N={el.VerticalLoad_Ton} т, As={el.TotalRebarArea_Cm2:F1} см²",
                ActingValue = fem.MaxMoment_TonM,
                LimitValue = Math.Round(mUltTonM, 3),
                Unit = "т·м"
            });
        }

        private static (double C1, double C2) EvaluateChannel(
            UnifiedStructureElement el,
            IReadOnlyList<SoilProfileLayer> bhSoils,
            UnifiedCalculationSummary summary)
        {
            double b = Math.Max(0.5, el.WidthM);
            double l = Math.Max(1.0, el.LengthM);
            double d = Math.Max(0.5, el.BaseDepthM);
            var baseLayer = GetLayerAtDepth(bhSoils, d);
            double gammaAbove = GetWeightedGammaAbove(bhSoils, d);

            // Скальное основание под подошвой канала: Rc по паспорту прочности с учётом Ksof
            double rKpa = baseLayer.RockRc_MPa > 1.0
                ? Math.Round(baseLayer.RockRc_MPa * 1000.0 * Math.Clamp(baseLayer.SofteningKsof, 0.4, 1.0) * 0.25, 1)
                : LiraAndReverseCheckEngine.CalculateSoilDesignResistanceR_Kpa(baseLayer, b, d, gammaAbove);
            double area = b * l;
            double w = l * b * b / 6.0;
            double pAvgKpa = (el.VerticalLoad_Ton / area) * 9.81;
            double pMaxKpa = pAvgKpa + (Math.Abs(el.Moment_TonM) / w) * 9.81;
            double pLimKpa = Math.Abs(el.Moment_TonM) > 1e-3 ? rKpa * 1.2 : rKpa;

            summary.Rows.Add(new UnifiedInteractionResult
            {
                BoreholeId = el.BoreholeId,
                ElementCode = el.Code,
                ElementName = el.Name,
                Direction = "Конструкция → Грунт",
                CheckTitle = $"Давление под подошвой ({baseLayer.IgeCode}, {el.BoreholeId})",
                NormativeRef = "СП 22.13330.2016 п. 5.6.7 (ф. 5.7)",
                FormulaDetails = $"R={rKpa:F0} кПа (φ={baseLayer.PhiDesign_Deg}°, c={baseLayer.CohesionDesign_TPerM2} т/м²), p_ср={pAvgKpa:F1} кПа",
                ActingValue = Math.Round(pMaxKpa, 1),
                LimitValue = Math.Round(pLimKpa, 1),
                Unit = "кПа"
            });

            double c1 = 0, c2 = 0, hc = 0;
            try
            {
                (c1, c2, hc, _) = LiraAndReverseCheckEngine.CalculateSubgradeCoefficients(bhSoils, b, d);
                double pNetKpa = Math.Max(5.0, pAvgKpa - gammaAbove * d * 9.81);
                double settlementCm = (0.8 * pNetKpa / Math.Max(1000.0, c1)) * 100.0;
                summary.Rows.Add(new UnifiedInteractionResult
                {
                    BoreholeId = el.BoreholeId,
                    ElementCode = el.Code,
                    ElementName = el.Name,
                    Direction = "Конструкция → Грунт",
                    CheckTitle = $"Осадка основания и постель C1/C2 ({el.BoreholeId})",
                    NormativeRef = "СП 22.13330.2016 п. 5.6.31 / Прил. Г",
                    FormulaDetails = $"C1={c1:N0} кН/м³, C2={c2:N0} кН/м, Hc={hc:F2} м",
                    ActingValue = Math.Round(settlementCm, 2),
                    LimitValue = 8.0,
                    Unit = "см"
                });
            }
            catch { }

            double tSlab = Math.Max(0.15, el.WallOrSlabThickM);
            int cells = b > 4.5 ? 2 : 1;
            double clearSpan = (b - (cells + 1) * tSlab) / cells;
            double qReactionKpa = Math.Max(0.0, pMaxKpa - tSlab * 25.0);
            double mActBase = qReactionKpa * clearSpan * clearSpan / 12.0;
            double h0 = tSlab - 0.04;
            double asM2 = el.RebarArea_Cm2PerM * 1e-4;
            double x = (el.RebarRs_Kpa * asM2) / el.ConcreteRb_Kpa;
            double mUlt = el.RebarRs_Kpa * asM2 * (h0 - 0.5 * x);

            summary.Rows.Add(new UnifiedInteractionResult
            {
                BoreholeId = el.BoreholeId,
                ElementCode = el.Code,
                ElementName = el.Name,
                Direction = "Грунт → Конструкция",
                CheckTitle = $"Изгиб плиты основания от отпора грунта (l0={clearSpan:F2} м)",
                NormativeRef = "СП 63.13330.2018 п. 8.1.8",
                FormulaDetails = $"q_отп={qReactionKpa:F1} кПа, δ={tSlab * 1000:F0} мм, As={el.RebarArea_Cm2PerM:F2} см²/м",
                ActingValue = Math.Round(mActBase, 2),
                LimitValue = Math.Round(mUlt, 2),
                Unit = "кН·м/м"
            });
            return (c1, c2);
        }

        private static void EvaluateRetainingWall(
            UnifiedStructureElement el,
            IReadOnlyList<SoilProfileLayer> bhSoils,
            UnifiedCalculationSummary summary)
        {
            double h = Math.Max(1.0, el.HeightM);
            double b = Math.Max(0.8, el.WidthM);
            var layer = GetLayerAtDepth(bhSoils, el.BaseDepthM);
            double phiRad = layer.PhiDesign_Deg * Math.PI / 180.0;
            double ka = Math.Pow(Math.Tan(Math.PI / 4.0 - phiRad * 0.5), 2);
            double gammaKpa = layer.GammaDesign_TPerM3 * 9.81;
            double qSurfKpa = el.SurfaceLiveLoad_TPerM2 * 9.81;
            double eActiveKnPerM = 0.5 * gammaKpa * h * h * ka + qSurfKpa * h * ka;
            double mOverturn = (0.5 * gammaKpa * h * h * ka) * (h / 3.0) + (qSurfKpa * h * ka) * (h * 0.5);
            double fFriction = Math.Tan(phiRad * 0.85);
            double rSlideKnPerM = (el.VerticalLoad_Ton * 9.81 / Math.Max(1.0, el.LengthM)) * fFriction + layer.CohesionDesign_TPerM2 * 9.81 * b * 0.5;

            summary.Rows.Add(new UnifiedInteractionResult
            {
                BoreholeId = el.BoreholeId,
                ElementCode = el.Code,
                ElementName = el.Name,
                Direction = "Грунт → Конструкция",
                CheckTitle = $"Устойчивость подпорной стены на сдвиг ({el.BoreholeId})",
                NormativeRef = "СП 22.13330.2016 п. 9.18 / СП 381.1325800.2018",
                FormulaDetails = $"Ea={eActiveKnPerM:F1} кН/м (Ka={ka:F3}), R_сдв={rSlideKnPerM:F1} кН/м",
                ActingValue = Math.Round(eActiveKnPerM * 1.1, 1),
                LimitValue = Math.Round(rSlideKnPerM, 1),
                Unit = "кН/м"
            });

            double h0 = Math.Max(0.15, el.WallOrSlabThickM - 0.04);
            double asM2 = el.RebarArea_Cm2PerM * 1e-4;
            double x = (el.RebarRs_Kpa * asM2) / el.ConcreteRb_Kpa;
            double mUlt = el.RebarRs_Kpa * asM2 * (h0 - 0.5 * x);
            summary.Rows.Add(new UnifiedInteractionResult
            {
                BoreholeId = el.BoreholeId,
                ElementCode = el.Code,
                ElementName = el.Name,
                Direction = "Грунт → Конструкция",
                CheckTitle = "Прочность тела подпорной стены на изгиб",
                NormativeRef = "СП 63.13330.2018 п. 8.1.8",
                FormulaDetails = $"M_изг={mOverturn:F1} кН·м/м, δ={el.WallOrSlabThickM * 1000:F0} мм",
                ActingValue = Math.Round(mOverturn, 1),
                LimitValue = Math.Round(mUlt, 1),
                Unit = "кН·м/м"
            });
        }

        private static void EvaluatePipeCasing(
            UnifiedStructureElement el,
            IReadOnlyList<SoilProfileLayer> bhSoils,
            UnifiedCalculationSummary summary)
        {
            double d = Math.Max(0.2, el.WidthM);
            double t = Math.Max(0.004, el.WallOrSlabThickM);
            double hCover = Math.Max(0.7, el.BaseDepthM - d);
            var layer = GetLayerAtDepth(bhSoils, el.BaseDepthM);
            double gammaAbove = GetWeightedGammaAbove(bhSoils, hCover);
            double qSoilKpa = gammaAbove * hCover * 9.81 * 1.15;
            double qLiveKpa = (el.SurfaceLiveLoad_TPerM2 * 9.81 * 1.2) / (1.0 + 0.58 * hCover);
            double qTotalKpa = qSoilKpa + qLiveKpa;
            double sigmaRingMpa = (qTotalKpa * d) / (2.0 * t * 1000.0);
            const double rySteelMpa = 240.0;

            summary.Rows.Add(new UnifiedInteractionResult
            {
                BoreholeId = el.BoreholeId,
                ElementCode = el.Code,
                ElementName = el.Name,
                Direction = "Грунт → Конструкция",
                CheckTitle = $"Кольцевая прочность футляра Ø{d * 1000:F0}×{t * 1000:F1} мм ({el.BoreholeId})",
                NormativeRef = "СП 35.13330.2011 / СП 42.13330.2016",
                FormulaDetails = $"q_верт={qTotalKpa:F1} кПа (засыпка {hCover:F1} м + НК-100), E_гр={layer.ModulusE_MPa} МПа",
                ActingValue = Math.Round(sigmaRingMpa, 1),
                LimitValue = rySteelMpa,
                Unit = "МПа"
            });
        }

        public static string ExportCalculationNoteToDocx(
            string filePath,
            UnifiedProjectModel project,
            IReadOnlyList<SoilProfileLayer> soils,
            UnifiedCalculationSummary summary)
        {
            using var doc = WordprocessingDocument.Create(filePath, WordprocessingDocumentType.Document);
            var mainPart = doc.AddMainDocumentPart();
            mainPart.Document = new Document();
            var body = mainPart.Document.AppendChild(new Body());

            void AddHeading(string text, int halfPt = 28)
            {
                var p = body.AppendChild(new Paragraph());
                var r = p.AppendChild(new Run());
                r.RunProperties = new RunProperties(new Bold(), new FontSize { Val = halfPt.ToString() });
                r.AppendChild(new Text(text));
            }

            void AddText(string text, bool bold = false, string? hexColor = null)
            {
                var p = body.AppendChild(new Paragraph());
                var r = p.AppendChild(new Run());
                var rp = new RunProperties(new FontSize { Val = "22" });
                if (bold) rp.Append(new Bold());
                if (!string.IsNullOrEmpty(hexColor)) rp.Append(new Color { Val = hexColor });
                r.RunProperties = rp;
                r.AppendChild(new Text(text) { Space = SpaceProcessingModeValues.Preserve });
            }

            AddHeading("РАСЧЁТНОЕ ОБОСНОВАНИЕ ВЗАИМОДЕЙСТВИЯ КОНСТРУКЦИЙ И ГРУНТА", 28);
            AddText($"Объект: {project.ProjectName}", bold: true);
            AddText($"Регион: {project.Region} | Сейсмичность: {project.SeismicIntensityPoints} б. | Нормативное промерзание: {project.FrostDepthMeters:F2} м");
            AddText($"Дата формирования: {DateTime.Now:dd.MM.yyyy HH:mm} | Сводные коэффициенты постели: C1 = {summary.AvgSubgradeC1_KnM3:N0} кН/м³, C2 = {summary.AvgSubgradeC2_KnM:N0} кН/м");

            if (summary.CriticalCount > 0 || summary.BorderlineCount > 0)
            {
                AddHeading("1. ВНИМАНИЕ ДЛЯ ГОСЭКСПЕРТИЗЫ: ЭЛЕМЕНТЫ С ВЫСОКИМ РИСКОМ (K_исп ≥ 0,85)", 24);
                foreach (var risk in summary.Rows.Where(r => r.UtilizationK >= 0.85))
                {
                    string color = risk.UtilizationK > 1.0 ? "B91C1C" : "C2410C";
                    AddText($"• [{risk.Status}] {risk.ElementName} ({risk.BoreholeId}) — {risk.CheckTitle}: " +
                            $"K_исп = {risk.UtilizationK:F3} ({risk.ActingValue} / {risk.LimitValue} {risk.Unit}). Норматив: {risk.NormativeRef}.",
                        bold: true, hexColor: color);
                }
            }

            AddHeading("2. СВОДНАЯ ВЕДОМОСТЬ ПРОВЕРОК «КОНСТРУКЦИИ ↔ ГРУНТ»", 24);
            foreach (var r in summary.Rows)
            {
                AddText($"[{r.ElementCode} | {r.BoreholeId}] {r.ElementName} — {r.Direction}");
                AddText($"   Проверка: {r.CheckTitle} ({r.NormativeRef})");
                AddText($"   Расчёт: {r.FormulaDetails} → Факт: {r.ActingValue} {r.Unit}, Предел: {r.LimitValue} {r.Unit}, K_исп = {r.UtilizationK:F3} ({r.Status})", bold: true);
            }

            if (summary.PileFemDetails.Count > 0)
            {
                AddHeading("3. ЧИСЛЕННЫЙ РАСЧЁТ СВАЙ БНС ПО ПРИЛОЖЕНИЮ В СП 24.13330.2021 (1D-МКЭ)", 24);
                foreach (var kv in summary.PileFemDetails)
                {
                    var fem = kv.Value;
                    AddText($"Опора {kv.Key}: перемещение головы u0 = {fem.HeadDisplacementM * 1000:F2} мм, угол поворота ψ0 = {fem.HeadRotationDeg:F3}°, " +
                            $"Mz,max = {fem.MaxMoment_TonM:F3} т·м (на глубине {fem.DepthOfMaxMomentBelowPitM:F2} м от подошвы ростверка), " +
                            $"макс. давление на грунт σ = {fem.ActingSoilPressure_TPerM2:F2} т/м² при пределе {fem.LimitSoilPressure_TPerM2:F2} т/м² (K = {fem.MaxSoilPressureRatio:F3}).", bold: true);
                    int step = Math.Max(1, fem.Curve.Count / 10);
                    for (int i = 0; i < fem.Curve.Count; i += step)
                    {
                        var pt = fem.Curve[i];
                        AddText($"   z_котл = {pt.DepthBelowPitM:F2} м (от пов. {pt.DepthFromGroundM:F2} м): u = {pt.DisplacementM * 1000:F2} мм | Mz = {pt.Moment_TonM:F2} т·м | Q = {pt.Shear_Ton:F2} т | σ_гр = {pt.SoilPressure_TPerM2:F2} / {pt.SoilLimit_TPerM2:F2} т/м²");
                    }
                }
            }

            mainPart.Document.Save();
            return filePath;
        }

        public static string ExportUnifiedLiraTxt(
            string filePath,
            string projectName,
            IReadOnlyList<SoilProfileLayer> soils,
            IReadOnlyList<UnifiedStructureElement> elements,
            UnifiedCalculationSummary summary)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"(0/ {projectName} - Единая схема Конструкции-Грунт; 5/)");

            var doc1 = new StringBuilder("(1/\r\n");
            var doc4 = new StringBuilder("(4/\r\n");
            var doc3 = new StringBuilder("(3/\r\n");
            var doc6 = new StringBuilder("(6/\r\n");
            var doc7 = new StringBuilder("(7/\r\n");

            int stiffId = 1;
            int nodeId = 1;
            int elemId = 1;
            double xOffset = 0.0;

            foreach (var el in elements.Where(e => e.IsIncluded))
            {
                var bhSoils = soils.Where(s => s.BoreholeId.Equals(el.BoreholeId, StringComparison.OrdinalIgnoreCase) && s.BottomDepthM > s.TopDepthM)
                                   .OrderBy(s => s.TopDepthM).ToList();

                if (el.Kind == StructureElementType.ChannelWithSlab && el.LengthM > 0 && el.WidthM > 0)
                {
                    if (bhSoils.Count == 0 || el.BaseDepthM <= 0)
                        throw new InvalidOperationException($"Для плиты «{el.Code}» не заданы глубина заложения или слои ИГЭ по скважине «{el.BoreholeId}» — невозможно вычислить C1/C2 для ЛИРА-САПР.");

                    var (c1Kpa, c2Kpa, _, _) = LiraAndReverseCheckEngine.CalculateSubgradeCoefficients(bhSoils, el.WidthM, el.BaseDepthM);

                    double c1Ton = c1Kpa / 9.81;
                    double c2Ton = c2Kpa / 9.81;
                    double thick = el.WallOrSlabThickM > 0 ? el.WallOrSlabThickM : 0.25;

                    int curStiff = stiffId++;
                    doc1.AppendLine($"{curStiff} 44 3.06e6 0.2 {thick.ToString("F3", CultureInfo.InvariantCulture)} " +
                                    $"C1={c1Ton.ToString("F1", CultureInfo.InvariantCulture)} C2={c2Ton.ToString("F1", CultureInfo.InvariantCulture)}/");

                    int nx = Math.Clamp((int)Math.Round(el.LengthM / 1.0), 4, 60);
                    int ny = Math.Clamp((int)Math.Round(el.WidthM / 1.0), 4, 20);
                    double dx = el.LengthM / nx;
                    double dy = el.WidthM / ny;
                    int baseNode = nodeId;

                    for (int iy = 0; iy <= ny; iy++)
                    {
                        for (int ix = 0; ix <= nx; ix++)
                        {
                            doc4.AppendLine($"{(xOffset + ix * dx).ToString("F3", CultureInfo.InvariantCulture)} " +
                                            $"{(iy * dy).ToString("F3", CultureInfo.InvariantCulture)} 0.000/");
                            nodeId++;
                        }
                    }

                    int stride = nx + 1;
                    int firstElem = elemId;
                    for (int iy = 0; iy < ny; iy++)
                    {
                        for (int ix = 0; ix < nx; ix++)
                        {
                            int n1 = baseNode + iy * stride + ix;
                            int n2 = n1 + 1;
                            int n3 = n2 + stride;
                            int n4 = n1 + stride;
                            doc3.AppendLine($"{elemId++} 44 {curStiff} {n1} {n2} {n3} {n4}/");
                        }
                    }

                    doc6.AppendLine($"{baseNode} 1 2 6/");
                    doc6.AppendLine($"{baseNode + nx} 1 2 6/");
                    doc6.AppendLine($"{baseNode + ny * stride} 1 2 6/");
                    doc6.AppendLine($"{baseNode + ny * stride + nx} 1 2 6/");

                    double qTonM2 = el.VerticalLoad_Ton / (el.LengthM * el.WidthM);
                    for (int e = firstElem; e < elemId; e++)
                        doc7.AppendLine($"{e} 44 1 3 {(-qTonM2).ToString("F4", CultureInfo.InvariantCulture)}/");

                    xOffset += el.LengthM + 10.0;
                }
                else if (el.Kind == StructureElementType.BoredPilePier && el.LengthM > 0 && el.WidthM > 0)
                {
                    double d = el.WidthM;
                    double bp = 0.9 * (1.5 * d + 0.5);
                    double area = Math.PI * d * d * 0.25;
                    double iner = Math.PI * Math.Pow(d, 4) / 64.0;
                    int pileStiff = stiffId++;
                    doc1.AppendLine($"{pileStiff} 10 3.25e6 {area.ToString("F4", CultureInfo.InvariantCulture)} " +
                                    $"{iner.ToString("F5", CultureInfo.InvariantCulture)} {iner.ToString("F5", CultureInfo.InvariantCulture)}/");

                    const int segs = 12;
                    double dz = el.LengthM / segs;
                    double pitDepth = Math.Clamp(el.BaseDepthM, 0.0, el.LengthM - 0.5);
                    int headNode = nodeId;

                    for (int k = 0; k <= segs; k++)
                    {
                        double zFromGround = k * dz;
                        doc4.AppendLine($"{xOffset.ToString("F3", CultureInfo.InvariantCulture)} 0.000 " +
                                        $"{(-zFromGround).ToString("F3", CultureInfo.InvariantCulture)}/");

                        int curNode = nodeId;
                        if (k > 0)
                            doc3.AppendLine($"{elemId++} 10 {pileStiff} {curNode - 1} {curNode}/");

                        double zBelowPit = zFromGround - pitDepth;
                        if (zBelowPit > 0.01 && bhSoils.Count > 0)
                        {
                            var layer = GetLayerAtDepth(bhSoils, zFromGround);
                            double kProp = GetLateralProportionalityK(layer);
                            double weight = (k == segs) ? 0.5 : 1.0;
                            double rxSpringTonPerM = kProp * zBelowPit * bp * dz * weight;

                            int springStiff = stiffId++;
                            doc1.AppendLine($"{springStiff} 51 {rxSpringTonPerM.ToString("F1", CultureInfo.InvariantCulture)} " +
                                            $"{rxSpringTonPerM.ToString("F1", CultureInfo.InvariantCulture)} 0 0 0 0/");
                            doc3.AppendLine($"{elemId++} 51 {springStiff} {curNode}/");
                        }

                        nodeId++;
                    }

                    doc6.AppendLine(el.RockEmbedmentM >= 0.5
                        ? $"{nodeId - 1} 1 2 3 4 5 6/"
                        : $"{nodeId - 1} 3 6/");

                    if (Math.Abs(el.HorizontalLoad_Ton) > 1e-4)
                        doc7.AppendLine($"{headNode} 1 1 {el.HorizontalLoad_Ton.ToString("F3", CultureInfo.InvariantCulture)}/");
                    if (Math.Abs(el.VerticalLoad_Ton) > 1e-4)
                        doc7.AppendLine($"{headNode} 1 3 {(-el.VerticalLoad_Ton).ToString("F3", CultureInfo.InvariantCulture)}/");
                    if (Math.Abs(el.Moment_TonM) > 1e-4)
                        doc7.AppendLine($"{headNode} 1 5 {el.Moment_TonM.ToString("F3", CultureInfo.InvariantCulture)}/");

                    xOffset += 10.0;
                }
            }

            doc1.AppendLine(")");
            doc4.AppendLine(")");
            doc3.AppendLine(")");
            doc6.AppendLine(")");
            doc7.AppendLine(")");

            sb.Append(doc1).Append(doc4).Append(doc3).Append(doc6).Append(doc7);
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            File.WriteAllText(filePath, sb.ToString(), Encoding.GetEncoding(1251));
            return filePath;
        }
    }
}
