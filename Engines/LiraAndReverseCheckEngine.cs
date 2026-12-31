using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Engines
{
    public sealed class ReverseCheckItem
    {
        public string ElementName { get; set; } = string.Empty;
        public string NormativeDoc { get; set; } = string.Empty;
        public string InputSummary { get; set; } = string.Empty;
        public double ActingValue { get; set; }
        public double LimitValue { get; set; }
        public string Unit { get; set; } = string.Empty;
        public bool IsMissingData { get; set; }
        public double UtilizationK => (!IsMissingData && LimitValue > 1e-6) ? Math.Round(ActingValue / LimitValue, 3) : 0.0;
        public string Status => IsMissingData
            ? "⚠️ НЕТ ДАННЫХ ИГЭ / РСУ"
            : (UtilizationK > 1.0
                ? "🔴 НЕ ПРОХОДИТ (K > 1.0)"
                : (UtilizationK >= 0.85 ? "🟠 НА ГРАНИ ДОПУСКА (K ≥ 0.85)" : "🟢 В ДОПУСКЕ"));
    }

    public sealed class BoreholePileInput
    {
        public string PierName { get; set; } = "Опора 1";
        public double DiameterM { get; set; } = 0.80;
        public double PileLengthM { get; set; } = 11.5;
        public double PitDepthM { get; set; } = 4.5;
        public double RockEmbedmentM { get; set; } = 0.54;
        public double GammaG { get; set; } = 1.4;
        public double GammaC { get; set; } = 1.0;
        public string LoadCombinationName { get; set; } = "Основное сочетание (РО5)";
        public double N_Ton { get; set; } = 157.0;
        public double M_TonM { get; set; } = 33.2;
        public double Q_Ton { get; set; } = 4.88;
        public double HorizontalDispM { get; set; } = 0.006;
        public double ConcreteRb_TPerM2 { get; set; } = 1730.0;
        public double ConcreteEb_TPerM2 { get; set; } = 3.25e6;
        public double RebarRs_TPerM2 { get; set; } = 44350.0;
        public int RebarCount { get; set; } = 16;
        public double RebarDiamMm { get; set; } = 22.0;
        public double CoverM { get; set; } = 0.05;
    }

    public sealed class ChannelStructureInput
    {
        public string StructureName { get; set; } = "Монолитный ж/б канал теплосети 2Ду1000";
        public double LengthM { get; set; } = 43.5;
        public double TotalWidthM { get; set; } = 7.7;
        public double TotalHeightM { get; set; } = 2.0;
        public int CellsCount { get; set; } = 2;
        public double WallThicknessM { get; set; } = 0.25;
        public double BaseSlabThicknessM { get; set; } = 0.25;
        public double CoverSlabThicknessM { get; set; } = 0.30;
        public double BaseDepthM { get; set; } = 4.0;
        public double TotalVerticalLoadTon { get; set; } = 1661.57;
        public double MomentX_TonM { get; set; } = 0.0;
        public double LiveLoadSurface_TPerM2 { get; set; } = 3.5;
        public double BaseRebarDiamMm { get; set; } = 20.0;
        public double BaseRebarStepMm { get; set; } = 200.0;
        public double CoverRebarDiamMm { get; set; } = 20.0;
        public double CoverRebarStepMm { get; set; } = 200.0;
        public double ConcreteRb_Kpa { get; set; } = 14500.0;
        public double RebarRs_Kpa { get; set; } = 435000.0;
    }

    public static class LiraAndReverseCheckEngine
    {
        private static (double MGamma, double MQ, double MC) GetSp22BearingFactors(double phiDeg)
        {
            (double Phi, double Mg, double Mq, double Mc)[] table =
            {
                (0, 0.00, 1.00, 3.14),
                (5, 0.12, 1.30, 3.55),
                (10, 0.25, 1.66, 4.17),
                (15, 0.43, 2.21, 4.93),
                (20, 0.51, 3.06, 5.66),
                (22, 0.61, 3.44, 6.04),
                (24, 0.72, 3.87, 6.45),
                (26, 0.84, 4.37, 6.90),
                (28, 0.98, 4.93, 7.40),
                (30, 1.15, 5.59, 7.95),
                (35, 1.68, 7.71, 9.58),
                (40, 2.46, 10.84, 11.73),
                (45, 3.66, 15.64, 14.64)
            };

            double p = Math.Clamp(phiDeg, 0.0, 45.0);
            for (int i = 0; i < table.Length - 1; i++)
            {
                if (p >= table[i].Phi && p <= table[i + 1].Phi)
                {
                    double t = (p - table[i].Phi) / (table[i + 1].Phi - table[i].Phi);
                    return (
                        table[i].Mg + t * (table[i + 1].Mg - table[i].Mg),
                        table[i].Mq + t * (table[i + 1].Mq - table[i].Mq),
                        table[i].Mc + t * (table[i + 1].Mc - table[i].Mc));
                }
            }
            return (table[^1].Mg, table[^1].Mq, table[^1].Mc);
        }

        public static double CalculateSoilDesignResistanceR_Kpa(
            SoilProfileLayer baseLayer,
            double bWidthM,
            double dDepthM,
            double gammaAbove_TPerM3)
        {
            var (mGamma, mQ, mC) = GetSp22BearingFactors(baseLayer.PhiDesign_Deg);
            double gammaC1 = baseLayer.LiquidityIndexIL <= 0.25 ? 1.25 : 1.10;
            double gammaC2 = (bWidthM > 5.0 && baseLayer.LiquidityIndexIL <= 0.25) ? 1.15 : 1.05;
            const double kz = 1.0;

            double gammaII_Kpa = baseLayer.GammaDesign_TPerM3 * 9.81;
            double gammaPrimeII_Kpa = gammaAbove_TPerM3 * 9.81;
            double cII_Kpa = baseLayer.CohesionDesign_TPerM2 * 9.81;

            double rKpa = (gammaC1 * gammaC2) * (mGamma * kz * bWidthM * gammaII_Kpa + mQ * dDepthM * gammaPrimeII_Kpa + mC * cII_Kpa);
            return Math.Round(rKpa, 1);
        }

        private static double GetPileLateralK_TPerM4(SoilProfileLayer layer)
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

        public static (double C1_KnM3, double C2_KnM, double HcM, string Details) CalculateSubgradeCoefficients(
            IReadOnlyList<SoilProfileLayer> profile,
            double foundationWidthM,
            double foundationBaseDepthM)
        {
            var layersBelow = profile
                .Where(l => l.BottomDepthM > l.TopDepthM && l.BottomDepthM > foundationBaseDepthM && l.ModulusE_MPa > 0.5)
                .OrderBy(l => l.TopDepthM)
                .ToList();

            if (layersBelow.Count == 0)
                throw new InvalidOperationException($"Ниже отметки подошвы {foundationBaseDepthM:F2} м нет слоёв ИГЭ с заданным модулем деформации E.");

            double hc = Math.Max(2.5, Math.Min(15.0, foundationWidthM * 2.0));
            double zCur = foundationBaseDepthM;
            double zEnd = foundationBaseDepthM + hc;
            double sumHOverE = 0.0;
            double weightedE_Kpa = 0.0;
            double totalThick = 0.0;
            const double nu = 0.30;

            foreach (var layer in layersBelow)
            {
                if (zCur >= zEnd) break;
                double top = Math.Max(zCur, layer.TopDepthM);
                double bot = Math.Min(zEnd, layer.BottomDepthM);
                double thick = bot - top;
                if (thick <= 0.01) continue;

                double eKpa = layer.ModulusE_MPa * 1000.0;
                sumHOverE += thick / eKpa;
                weightedE_Kpa += eKpa * thick;
                totalThick += thick;
                zCur = bot;
            }

            if (totalThick < 0.1)
                throw new InvalidOperationException("Недостаточная мощность слоёв ИГЭ с модулем E в пределах сжимаемой толщи.");

            double eAvgKpa = weightedE_Kpa / totalThick;
            double c1 = (1.0 / sumHOverE) / (1.0 - nu * nu);
            double c2 = (eAvgKpa * totalThick) / (6.0 * (1.0 + nu));
            string details = $"Hc = {totalThick:F2} м | E_ср = {eAvgKpa / 1000.0:F1} МПа | C1 = {c1:N0} кН/м³ | C2 = {c2:N0} кН/м";
            return (Math.Round(c1, 1), Math.Round(c2, 1), Math.Round(totalThick, 2), details);
        }

        public static List<ReverseCheckItem> RunReverseVerification(
            IReadOnlyList<SoilProfileLayer> profile,
            BoreholePileInput pile,
            ChannelStructureInput channel)
        {
            var results = new List<ReverseCheckItem>();
            if (profile == null || profile.Count == 0)
            {
                results.Add(new ReverseCheckItem
                {
                    ElementName = "Геологический разрез ИГЭ",
                    NormativeDoc = "СП 47.13330.2016 / Таблица 7.1 ИГИ",
                    InputSummary = "Таблица слоёв ИГЭ пуста",
                    IsMissingData = true
                });
                return results;
            }

            var tipCandidates = profile
                .Where(l => pile.PileLengthM >= l.TopDepthM && pile.PileLengthM <= l.BottomDepthM)
                .ToList();
            var tipLayer = tipCandidates.FirstOrDefault(l => l.RockRc_MPa > 0.1)
                           ?? tipCandidates.FirstOrDefault()
                           ?? profile.OrderByDescending(l => l.BottomDepthM).First();
            if (tipLayer.RockRc_MPa <= 0.1)
            {
                results.Add(new ReverseCheckItem
                {
                    ElementName = $"{pile.PierName}: несущая способность БНС Ø{pile.DiameterM * 1000:F0} по грунту",
                    NormativeDoc = "СП 24.13330.2021 п. 7.2.7",
                    InputSummary = $"В слое «{tipLayer.IgeCode} {tipLayer.Name}» не задана прочность Rc (МПа)",
                    IsMissingData = true
                });
            }
            else
            {
                double areaTip = Math.PI * pile.DiameterM * pile.DiameterM * 0.25;
                double perimeter = Math.PI * pile.DiameterM;
                double rcDesign_TPerM2 = tipLayer.RockRc_MPa * 101.97 * tipLayer.SofteningKsof;
                double kFracture = tipLayer.Name.Contains("сильнотрещ", StringComparison.OrdinalIgnoreCase) ? 0.35 : 0.65;
                double fdRockTon = pile.GammaC * rcDesign_TPerM2 * kFracture * (areaTip + 0.15 * perimeter * pile.RockEmbedmentM);
                double nLimitSoilTon = fdRockTon / pile.GammaG;
                results.Add(new ReverseCheckItem
                {
                    ElementName = $"{pile.PierName}: несущая способность БНС Ø{pile.DiameterM * 1000:F0} ({tipLayer.IgeCode})",
                    NormativeDoc = "СП 24.13330.2021 п. 7.2.7 (заделка в скальный грунт)",
                    InputSummary = $"Rc={tipLayer.RockRc_MPa} МПа, Ksof={tipLayer.SofteningKsof}, ld={pile.RockEmbedmentM} м, Fd={fdRockTon:F1} т, γg={pile.GammaG}",
                    ActingValue = Math.Round(pile.N_Ton, 2),
                    LimitValue = Math.Round(nLimitSoilTon, 2),
                    Unit = "т"
                });
            }

            var lateralLayer = profile.FirstOrDefault(l => (pile.PitDepthM + 1.5) >= l.TopDepthM && (pile.PitDepthM + 1.5) <= l.BottomDepthM)
                               ?? profile.First();
            double kSoil = GetPileLateralK_TPerM4(lateralLayer);
            double bp = 0.9 * (1.5 * pile.DiameterM + 0.5);
            double ib = Math.PI * Math.Pow(pile.DiameterM, 4) / 64.0;
            double alphaDef = Math.Pow((kSoil * bp) / (pile.ConcreteEb_TPerM2 * ib), 0.2);
            double z1 = 1.0 / alphaDef;
            double zMaxMoment = Math.Min(pile.PileLengthM - pile.PitDepthM, 0.85 * z1);
            double mMaxSection = pile.M_TonM + pile.Q_Ton * zMaxMoment
                                 - 0.5 * kSoil * bp * pile.HorizontalDispM * Math.Pow(zMaxMoment, 3) / 3.0;
            double phiRad = lateralLayer.PhiDesign_Deg * Math.PI / 180.0;
            double sigmaLimit = (4.0 / Math.Cos(phiRad)) *
                                (lateralLayer.GammaDesign_TPerM3 * (pile.PitDepthM + z1) * Math.Tan(phiRad) + lateralLayer.CohesionDesign_TPerM2);
            double sigmaActing = (pile.Q_Ton * alphaDef * alphaDef * 2.44 + pile.M_TonM * Math.Pow(alphaDef, 3) * 1.62) / bp;
            results.Add(new ReverseCheckItem
            {
                ElementName = $"{pile.PierName}: устойчивость грунта вокруг БНС ({lateralLayer.IgeCode}, K={kSoil:F0} т/м⁴)",
                NormativeDoc = "СП 24.13330.2021 Приложение В, ф. (В.7)",
                InputSummary = $"φ={lateralLayer.PhiDesign_Deg}°, c={lateralLayer.CohesionDesign_TPerM2} т/м², γ={lateralLayer.GammaDesign_TPerM3} т/м³, Mz={mMaxSection:F2} т·м",
                ActingValue = Math.Round(sigmaActing, 2),
                LimitValue = Math.Round(sigmaLimit, 2),
                Unit = "т/м²"
            });

            double areaTipSec = Math.PI * pile.DiameterM * pile.DiameterM * 0.25;
            double rSec = pile.DiameterM * 0.5;
            double rS = rSec - pile.CoverM;
            double asTotal = pile.RebarCount * (Math.PI * Math.Pow(pile.RebarDiamMm / 1000.0, 2) * 0.25);
            double xiCirc = Math.Clamp(
                (pile.N_Ton + pile.RebarRs_TPerM2 * asTotal) / (pile.ConcreteRb_TPerM2 * areaTipSec + 2.55 * pile.RebarRs_TPerM2 * asTotal),
                0.15, 0.75);
            double sinPiXi = Math.Sin(Math.PI * xiCirc);
            double mUltPile = (2.0 / 3.0) * pile.ConcreteRb_TPerM2 * areaTipSec * rSec * Math.Pow(sinPiXi, 3) / Math.PI
                              + pile.RebarRs_TPerM2 * asTotal * rS * (sinPiXi / Math.PI + 0.25);
            results.Add(new ReverseCheckItem
            {
                ElementName = $"{pile.PierName}: прочность сечения БНС Ø{pile.DiameterM * 1000:F0} ({pile.RebarCount}Ø{pile.RebarDiamMm} А500)",
                NormativeDoc = "СП 63.13330.2018 п. 8.1.14 / Пособие к СП 52-101",
                InputSummary = $"Mz={mMaxSection:F2} т·м, N={pile.N_Ton} т, Rb={pile.ConcreteRb_TPerM2} т/м², As={asTotal * 1e4:F1} см²",
                ActingValue = Math.Round(mMaxSection, 2),
                LimitValue = Math.Round(mUltPile, 2),
                Unit = "т·м"
            });

            var channelBaseLayer = profile.FirstOrDefault(l => channel.BaseDepthM >= l.TopDepthM && channel.BaseDepthM <= l.BottomDepthM)
                                   ?? profile.FirstOrDefault(l => l.PhiDesign_Deg > 0)
                                   ?? profile.First();
            double gammaAbove = profile.Where(l => l.BottomDepthM <= channel.BaseDepthM)
                .Select(l => l.GammaDesign_TPerM3)
                .DefaultIfEmpty(channelBaseLayer.GammaDesign_TPerM3)
                .Average();
            double rSoilKpa = CalculateSoilDesignResistanceR_Kpa(channelBaseLayer, channel.TotalWidthM, channel.BaseDepthM, gammaAbove);
            double rSoilMpa = rSoilKpa / 1000.0;
            double areaChannel = channel.LengthM * channel.TotalWidthM;
            double wChannel = channel.LengthM * channel.TotalWidthM * channel.TotalWidthM / 6.0;
            double pAvgMpa = (channel.TotalVerticalLoadTon / areaChannel) * 0.00981;
            double pMaxMpa = pAvgMpa + (Math.Abs(channel.MomentX_TonM) / wChannel) * 0.00981;
            double pLimitMpa = Math.Abs(channel.MomentX_TonM) > 1e-3 ? rSoilMpa * 1.2 : rSoilMpa;
            results.Add(new ReverseCheckItem
            {
                ElementName = $"{channel.StructureName}: основание плиты {channel.LengthM}×{channel.TotalWidthM} м ({channelBaseLayer.IgeCode})",
                NormativeDoc = "СП 22.13330.2016 п. 5.6.7 (ф. 5.7 — расчёт R из ИГЭ)",
                InputSummary = $"R={rSoilMpa:F3} МПа (φ={channelBaseLayer.PhiDesign_Deg}°, c={channelBaseLayer.CohesionDesign_TPerM2} т/м²), p_ср={pAvgMpa:F3} МПа",
                ActingValue = Math.Round(pMaxMpa, 3),
                LimitValue = Math.Round(pLimitMpa, 3),
                Unit = "МПа"
            });

            int wallsCount = channel.CellsCount + 1;
            double clearSpanM = (channel.TotalWidthM - wallsCount * channel.WallThicknessM) / Math.Max(1, channel.CellsCount);
            double h0Base = channel.BaseSlabThicknessM - 0.04;
            double asBase = (1000.0 / channel.BaseRebarStepMm) * (Math.PI * Math.Pow(channel.BaseRebarDiamMm / 1000.0, 2) * 0.25);
            double xBase = (channel.RebarRs_Kpa * asBase) / (channel.ConcreteRb_Kpa * 1.0);
            double mUltBase = channel.RebarRs_Kpa * asBase * (h0Base - 0.5 * xBase);
            double selfWeightBaseKpa = channel.BaseSlabThicknessM * 25.0;
            double netSoilReactionKpa = Math.Max(0.0, pMaxMpa * 1000.0 - selfWeightBaseKpa);
            double mActBase = netSoilReactionKpa * clearSpanM * clearSpanM / 12.0;
            results.Add(new ReverseCheckItem
            {
                ElementName = $"{channel.StructureName}: плита основания δ={channel.BaseSlabThicknessM * 1000:F0} мм (пролёт l0={clearSpanM:F2} м)",
                NormativeDoc = "СП 63.13330.2018 п. 8.1.8 (отпор грунта под подошвой)",
                InputSummary = $"q_отп={netSoilReactionKpa:F1} кПа, l0={clearSpanM:F2} м ({channel.CellsCount} секц.), As={asBase * 1e4:F2} см²/м",
                ActingValue = Math.Round(mActBase, 2),
                LimitValue = Math.Round(mUltBase, 2),
                Unit = "кН·м/м"
            });

            double backfillDepthM = Math.Max(0.0, channel.BaseDepthM - channel.TotalHeightM);
            double qBackfillKpa = backfillDepthM * gammaAbove * 9.81 * 1.15;
            double qCoverSelfKpa = channel.CoverSlabThicknessM * 25.0 * 1.1;
            double spreadFactor = 1.0 / (1.0 + 0.58 * backfillDepthM);
            double qLiveCoverKpa = channel.LiveLoadSurface_TPerM2 * 9.81 * 1.2 * spreadFactor;
            double qTotalCoverKpa = qBackfillKpa + qCoverSelfKpa + qLiveCoverKpa;
            double mActCover = qTotalCoverKpa * clearSpanM * clearSpanM / 8.0;
            double h0Cover = channel.CoverSlabThicknessM - 0.04;
            double asCover = (1000.0 / channel.CoverRebarStepMm) * (Math.PI * Math.Pow(channel.CoverRebarDiamMm / 1000.0, 2) * 0.25);
            double xCover = (channel.RebarRs_Kpa * asCover) / (channel.ConcreteRb_Kpa * 1.0);
            double mUltCover = channel.RebarRs_Kpa * asCover * (h0Cover - 0.5 * xCover);
            results.Add(new ReverseCheckItem
            {
                ElementName = $"{channel.StructureName}: плита перекрытия δ={channel.CoverSlabThicknessM * 1000:F0} мм (засыпка {backfillDepthM:F1} м + транспорт)",
                NormativeDoc = "СП 63.13330.2018 п. 8.1.8 / СП 35.13330.2011",
                InputSummary = $"q_зас={qBackfillKpa:F1} кПа, q_трансп={qLiveCoverKpa:F1} кПа, l0={clearSpanM:F2} м",
                ActingValue = Math.Round(mActCover, 2),
                LimitValue = Math.Round(mUltCover, 2),
                Unit = "кН·м/м"
            });

            return results;
        }

        public static string ExportToLiraSaprTxt(
            string filePath,
            string projectName,
            IReadOnlyList<SoilProfileLayer> profile,
            ChannelStructureInput channel)
        {
            var (c1Kpa, c2Kpa, _, _) = CalculateSubgradeCoefficients(profile, channel.TotalWidthM, channel.BaseDepthM);
            double c1TonM3 = c1Kpa / 9.81;
            double c2TonM = c2Kpa / 9.81;

            int nx = Math.Max(4, (int)Math.Round(channel.LengthM / 1.0));
            int ny = Math.Max(4, (int)Math.Round(channel.TotalWidthM / 1.0));
            double dx = channel.LengthM / nx;
            double dy = channel.TotalWidthM / ny;

            var sb = new StringBuilder();
            sb.AppendLine($"(0/ {projectName} - Плита канала; 5/)");
            sb.AppendLine("(1/");
            sb.AppendLine($"1 44 3.06e6 0.2 {channel.BaseSlabThicknessM.ToString("F3", CultureInfo.InvariantCulture)} " +
                          $"C1={c1TonM3.ToString("F1", CultureInfo.InvariantCulture)} C2={c2TonM.ToString("F1", CultureInfo.InvariantCulture)}/");
            sb.AppendLine(")");
            sb.AppendLine("(4/");
            for (int iy = 0; iy <= ny; iy++)
                for (int ix = 0; ix <= nx; ix++)
                    sb.AppendLine($"{(ix * dx).ToString("F3", CultureInfo.InvariantCulture)} {(iy * dy).ToString("F3", CultureInfo.InvariantCulture)} 0.000/");
            sb.AppendLine(")");
            sb.AppendLine("(3/");
            int elemNum = 1;
            int rowStride = nx + 1;
            for (int iy = 0; iy < ny; iy++)
                for (int ix = 0; ix < nx; ix++)
                {
                    int n1 = iy * rowStride + ix + 1;
                    int n2 = n1 + 1;
                    int n3 = n2 + rowStride;
                    int n4 = n1 + rowStride;
                    sb.AppendLine($"{elemNum++} 44 1 {n1} {n2} {n3} {n4}/");
                }
            sb.AppendLine(")");
            int corner1 = 1;
            int corner2 = nx + 1;
            int corner3 = (ny + 1) * (nx + 1);
            int corner4 = ny * (nx + 1) + 1;
            sb.AppendLine("(6/");
            sb.AppendLine($"{corner1} 1 2 6/");
            sb.AppendLine($"{corner2} 1 2 6/");
            sb.AppendLine($"{corner3} 1 2 6/");
            sb.AppendLine($"{corner4} 1 2 6/");
            sb.AppendLine(")");
            double qTonM2 = channel.TotalVerticalLoadTon / (channel.LengthM * channel.TotalWidthM);
            sb.AppendLine("(7/");
            for (int e = 1; e < elemNum; e++)
                sb.AppendLine($"{e} 44 1 3 {(-qTonM2).ToString("F4", CultureInfo.InvariantCulture)}/");
            sb.AppendLine(")");

            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            File.WriteAllText(filePath, sb.ToString(), Encoding.GetEncoding(1251));
            return filePath;
        }
    }
}
