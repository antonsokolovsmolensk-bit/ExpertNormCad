using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Engines
{
    public enum RcCalcType
    {
        PrestressedCurvature = 1,
        EccentricTension = 2,
        EccentricCompressionRing = 3,
        EccentricCompressionCircle = 4,
        EccentricCompressionRect = 5,
        BendingRect = 6,
        BendingTee = 7,
        FatiguePrestressed = 8,
        FatigueNonPrestressed = 9,
        LocalBearingPlain = 10,
        LocalBearingReinforced = 11,
        InclinedShearNoStirrups = 12,
        InclinedMomentWithStirrups = 13,
        InclinedShearAndMoment = 14,
        InclinedShearWithStirrups = 15,
        CrackWidthInclined = 16,
        CrackWidthNormalCircle = 17,
        CrackWidthNormalRect = 18,
        AxialTension = 19
    }

    public sealed class RcCalcDescriptor
    {
        public RcCalcType Type { get; set; }
        public int Number => (int)Type;
        public string Title { get; set; } = string.Empty;
        public string NormRef { get; set; } = string.Empty;
        public string DisplayTitle => $"{Number:D2}. {Title}";
    }

    public sealed class RcCalcInput
    {
        public RcCalcType CalcType { get; set; } = RcCalcType.BendingRect;
        public string ElementMark { get; set; } = "БМ-1 / Свая БНС";
        public string ConcreteClass { get; set; } = "В25";
        public double GammaBi { get; set; } = 0.90;
        public string RebarClass { get; set; } = "А500";
        public string StirrupClass { get; set; } = "А240";
        public double WidthB_Mm { get; set; } = 300.0;
        public double HeightH_Mm { get; set; } = 600.0;
        public double FlangeWidthBf_Mm { get; set; } = 800.0;
        public double FlangeThickHf_Mm { get; set; } = 120.0;
        public double CoverA_Mm { get; set; } = 40.0;
        public double CoverAPrime_Mm { get; set; } = 40.0;
        public double CalcLengthL0_Mm { get; set; } = 4500.0;
        public double As_Cm2 { get; set; } = 12.56;
        public double AsPrime_Cm2 { get; set; } = 4.02;
        public double RebarDiam_Mm { get; set; } = 20.0;
        public double StirrupDiam_Mm { get; set; } = 8.0;
        public int StirrupLegs { get; set; } = 2;
        public double StirrupStep_Mm { get; set; } = 150.0;
        public double PrestressSigmaSp_MPa { get; set; } = 650.0;
        public double BearingAreaAb_Cm2 { get; set; } = 400.0;
        public double BearingMaxAreaAbMax_Cm2 { get; set; } = 1600.0;
        public double IndirectMeshRatio { get; set; } = 0.015;
        public double LimitCrackWidth_Mm { get; set; } = 0.30;
        public double MomentM_KnM { get; set; } = 185.0;
        public double AxialForceN_Kn { get; set; } = 450.0;
        public double ShearForceQ_Kn { get; set; } = 140.0;
        public double FatigueRho { get; set; } = 0.45;
    }

    public sealed class RcCalcResult
    {
        public RcCalcType CalcType { get; set; }
        public string Title { get; set; } = string.Empty;
        public string NormativeRef { get; set; } = string.Empty;
        public double ActingValue { get; set; }
        public double LimitValue { get; set; }
        public string Unit { get; set; } = string.Empty;
        public double UtilizationK => LimitValue > 1e-6 ? Math.Round(ActingValue / LimitValue, 3) : 0.0;
        public bool IsPassed => UtilizationK <= 1.0 && Warnings.Count == 0;
        public string Status => UtilizationK <= 0.0001
            ? "⚠ НЕТ НАГРУЗКИ (K_исп = 0,000)"
            : (UtilizationK > 1.0
                ? $"🔴 НЕ ПРОХОДИТ (K_исп = {UtilizationK:F3} > 1.0)"
                : (UtilizationK >= 0.85
                    ? $"🟠 НА ГРАНИ ДОПУСКА (K_исп = {UtilizationK:F3})"
                    : $"🟢 ОБЕСПЕЧЕНО (K_исп = {UtilizationK:F3})"));

        public List<string> FormulaSteps { get; } = new();
        public List<string> Warnings { get; } = new();
    }

    public static class ReinforcedConcreteCalcEngine
    {
        public static IReadOnlyList<RcCalcDescriptor> AllDescriptors { get; } = new List<RcCalcDescriptor>
        {
            new() { Type = RcCalcType.PrestressedCurvature,       Title = "Определение кривизны предварительно-напряжённых элементов", NormRef = "СП 63.13330.2018 п. 8.2.24" },
            new() { Type = RcCalcType.EccentricTension,           Title = "Расчёт внецентренно-растянутых элементов", NormRef = "СП 63.13330.2018 п. 8.1.17" },
            new() { Type = RcCalcType.EccentricCompressionRing,   Title = "Расчёт внецентренно-сжатых элементов кольцевого сечения", NormRef = "СП 63.13330.2018 п. 8.1.15" },
            new() { Type = RcCalcType.EccentricCompressionCircle, Title = "Расчёт внецентренно-сжатых элементов круглого сечения", NormRef = "Пособие к СП 52-101 п. 3.57" },
            new() { Type = RcCalcType.EccentricCompressionRect,   Title = "Расчёт внецентренно-сжатых элементов прямоугольного сечения", NormRef = "СП 63.13330.2018 п. 8.1.14" },
            new() { Type = RcCalcType.BendingRect,                Title = "Расчёт изгибаемых элементов прямоугольного сечения", NormRef = "СП 63.13330.2018 п. 8.1.8" },
            new() { Type = RcCalcType.BendingTee,                 Title = "Расчёт изгибаемых элементов таврового сечения", NormRef = "СП 63.13330.2018 п. 8.1.10" },
            new() { Type = RcCalcType.FatiguePrestressed,         Title = "Расчёт на выносливость элементов с напрягаемой арматурой", NormRef = "СП 63.13330.2018 разд. 9" },
            new() { Type = RcCalcType.FatigueNonPrestressed,      Title = "Расчёт на выносливость элементов с ненапрягаемой арматурой", NormRef = "СП 63.13330.2018 разд. 9" },
            new() { Type = RcCalcType.LocalBearingPlain,          Title = "Расчёт на смятие без косвенного армирования", NormRef = "СП 63.13330.2018 п. 8.1.43" },
            new() { Type = RcCalcType.LocalBearingReinforced,     Title = "Расчёт на смятие с косвенным армированием", NormRef = "СП 63.13330.2018 п. 8.1.44" },
            new() { Type = RcCalcType.InclinedShearNoStirrups,    Title = "Расчёт наклонных сечений без поперечной арматуры на Q", NormRef = "СП 63.13330.2018 п. 8.1.33" },
            new() { Type = RcCalcType.InclinedMomentWithStirrups, Title = "Расчёт наклонных сечений с поперечной арматурой на M", NormRef = "СП 63.13330.2018 п. 8.1.35" },
            new() { Type = RcCalcType.InclinedShearAndMoment,     Title = "Расчёт наклонных сечений с поперечной арматурой на Q и M", NormRef = "СП 63.13330.2018 п. 8.1.32–8.1.35" },
            new() { Type = RcCalcType.InclinedShearWithStirrups,  Title = "Расчёт наклонных сечений с поперечной арматурой на Q", NormRef = "СП 63.13330.2018 п. 8.1.32" },
            new() { Type = RcCalcType.CrackWidthInclined,         Title = "Расчёт по трещиностойкости наклонных трещин", NormRef = "СП 63.13330.2018 п. 8.2.18" },
            new() { Type = RcCalcType.CrackWidthNormalCircle,     Title = "Расчёт по трещиностойкости нормальных трещин круглого сечения", NormRef = "Пособие к СП 52-101 п. 4.19" },
            new() { Type = RcCalcType.CrackWidthNormalRect,       Title = "Расчёт по трещиностойкости нормальных трещин", NormRef = "СП 63.13330.2018 п. 8.2.15" },
            new() { Type = RcCalcType.AxialTension,               Title = "Расчёт центрально-растянутых элементов", NormRef = "СП 63.13330.2018 п. 8.1.17" }
        };

        public static (double Rb, double Rbt, double RbSer, double RbtSer, double Eb) GetConcreteProps(string concreteClass)
        {
            string c = (concreteClass ?? "В25").Trim().ToUpperInvariant().Replace('B', 'В');
            return c switch
            {
                "В15" => (8.5, 0.75, 11.0, 1.10, 24000.0),
                "В20" => (11.5, 0.90, 15.0, 1.35, 27500.0),
                "В25" => (14.5, 1.05, 18.5, 1.55, 30000.0),
                "В30" => (17.0, 1.15, 22.0, 1.75, 32500.0),
                "В35" => (19.5, 1.30, 25.5, 1.95, 34500.0),
                "В40" => (22.0, 1.40, 29.0, 2.10, 36000.0),
                "В45" => (25.0, 1.50, 32.0, 2.25, 37500.0),
                "В50" => (27.5, 1.60, 36.0, 2.45, 39000.0),
                "В60" => (33.0, 1.80, 43.0, 2.75, 40500.0),
                _ => (14.5, 1.05, 18.5, 1.55, 30000.0)
            };
        }

        public static (double Rs, double Rsc, double Rsw, double RsSer, double Es) GetRebarProps(string rebarClass)
        {
            string r = (rebarClass ?? "А500").Trim().ToUpperInvariant().Replace('A', 'А').Replace('B', 'В').Replace('K', 'К');
            return r switch
            {
                "А240" => (210.0, 210.0, 170.0, 240.0, 200000.0),
                "А400" => (350.0, 350.0, 280.0, 400.0, 200000.0),
                "А500" => (435.0, 400.0, 300.0, 500.0, 200000.0),
                "В500" => (415.0, 360.0, 300.0, 500.0, 200000.0),
                "А600" => (520.0, 400.0, 300.0, 600.0, 200000.0),
                "А800" => (695.0, 400.0, 300.0, 800.0, 200000.0),
                "А1000" => (870.0, 400.0, 300.0, 1000.0, 200000.0),
                "К1400" => (1215.0, 400.0, 300.0, 1400.0, 195000.0),
                "К1500" => (1300.0, 400.0, 300.0, 1500.0, 195000.0),
                _ => (435.0, 400.0, 300.0, 500.0, 200000.0)
            };
        }

        public static RcCalcResult Calculate(RcCalcInput inp)
        {
            var desc = AllDescriptors.First(d => d.Type == inp.CalcType);
            var res = new RcCalcResult
            {
                CalcType = inp.CalcType,
                Title = desc.Title,
                NormativeRef = desc.NormRef
            };

            var (rbBase, rbtBase, rbSer, rbtSer, eb) = GetConcreteProps(inp.ConcreteClass);
            double rb = rbBase * inp.GammaBi;
            double rbt = rbtBase * inp.GammaBi;
            var (rs, rsc, _, rsSer, es) = GetRebarProps(inp.RebarClass);
            var (_, _, rsw, _, _) = GetRebarProps(inp.StirrupClass);

            double b = inp.WidthB_Mm / 1000.0;
            double h = inp.HeightH_Mm / 1000.0;
            double a = inp.CoverA_Mm / 1000.0;
            double aPrime = inp.CoverAPrime_Mm / 1000.0;
            double h0 = Math.Max(0.05, h - a);
            double As = inp.As_Cm2 * 1e-4;
            double AsPrime = inp.AsPrime_Cm2 * 1e-4;
            double l0 = inp.CalcLengthL0_Mm / 1000.0;

            double epsS_el = rs / es;
            const double epsB2 = 0.0035;
            double xiR = 0.8 / (1.0 + epsS_el / epsB2);
            res.FormulaSteps.Add($"1. Исходные материалы: бетон {inp.ConcreteClass} (Rb = {rbBase:F2} × {inp.GammaBi:F2} = {rb:F2} МПа, Rbt = {rbt:F2} МПа, Eb = {eb:F0} МПа); арматура {inp.RebarClass} (Rs = {rs:F0} МПа, Rsc = {rsc:F0} МПа, Es = {es:F0} МПа).");
            res.FormulaSteps.Add($"2. Граничная высота сжатой зоны: ξ_R = 0.8 / (1 + ε_s,el / ε_b2) = 0.8 / (1 + {epsS_el:F5} / 0.0035) = {xiR:F3}.");

            switch (inp.CalcType)
            {
                case RcCalcType.BendingRect:
                {
                    double x = (rs * As - rsc * AsPrime) / (rb * b);
                    double xi = x / h0;
                    res.FormulaSteps.Add($"3. Рабочая высота h0 = h - a = {h * 1000:F0} - {a * 1000:F0} = {h0 * 1000:F0} мм.");
                    res.FormulaSteps.Add($"4. Высота сжатой зоны x = (Rs·As - Rsc·A's) / (Rb·b) = ({rs}·{As * 1e4:F2} - {rsc}·{AsPrime * 1e4:F2})·10⁻⁴ / ({rb:F2}·{b:F3}) = {x * 1000:F1} мм (ξ = x/h0 = {xi:F3}).");
                    double mUltKnM;
                    if (xi <= xiR)
                    {
                        if (x >= 2.0 * aPrime)
                        {
                            mUltKnM = (rb * b * x * (h0 - 0.5 * x) + rsc * AsPrime * (h0 - aPrime)) * 1000.0;
                            res.FormulaSteps.Add($"5. Условие ξ = {xi:F3} ≤ ξ_R = {xiR:F3} и x ≥ 2a' выполнено. Mult = Rb·b·x·(h0 - 0.5x) + Rsc·A's·(h0 - a') = {mUltKnM:F2} кН·м.");
                        }
                        else
                        {
                            mUltKnM = rs * As * (h0 - aPrime) * 1000.0;
                            res.FormulaSteps.Add($"5. Случай x < 2a': сжатая арматура недогружена, Mult = Rs·As·(h0 - a') = {mUltKnM:F2} кН·м.");
                        }
                    }
                    else
                    {
                        double xR = xiR * h0;
                        mUltKnM = (rb * b * xR * (h0 - 0.5 * xR) + rsc * AsPrime * (h0 - aPrime)) * 1000.0;
                        res.Warnings.Add($"Переармирование: ξ = {xi:F3} > ξ_R = {xiR:F3}. Предельный момент ограничен значением при ξ = ξ_R.");
                        res.FormulaSteps.Add($"5. Так как ξ > ξ_R, принимаем x = ξ_R·h0 = {xR * 1000:F1} мм: Mult = {mUltKnM:F2} кН·м.");
                    }
                    double mu = As / (b * h0);
                    if (mu < 0.001) res.Warnings.Add($"Процент армирования μ = {mu * 100:F3}% < μ_min = 0.10% (п. 10.3.6 СП 63.13330).");
                    res.ActingValue = Math.Round(inp.MomentM_KnM, 2);
                    res.LimitValue = Math.Round(mUltKnM, 2);
                    res.Unit = "кН·м";
                    break;
                }

                case RcCalcType.BendingTee:
                {
                    double bf = inp.FlangeWidthBf_Mm / 1000.0;
                    double hf = inp.FlangeThickHf_Mm / 1000.0;
                    double forceFlange = rb * bf * hf * 1000.0;
                    double forceRebar = (rs * As - rsc * AsPrime) * 1000.0;
                    double mUltKnM;
                    if (forceRebar <= forceFlange)
                    {
                        double x = forceRebar / (rb * bf * 1000.0);
                        mUltKnM = (rb * bf * x * (h0 - 0.5 * x) + rsc * AsPrime * (h0 - aPrime)) * 1000.0;
                        res.FormulaSteps.Add($"3. Проверка границы полки: Rs·As ({forceRebar:F1} кН) ≤ Rb·b'f·h'f ({forceFlange:F1} кН) → нейтральная ось в полке.");
                        res.FormulaSteps.Add($"4. x = {x * 1000:F1} мм, Mult = Rb·b'f·x·(h0 - 0.5x) + Rsc·A's·(h0 - a') = {mUltKnM:F2} кН·м.");
                    }
                    else
                    {
                        double x = (rs * As - rsc * AsPrime - rb * (bf - b) * hf) / (rb * b);
                        double xi = Math.Min(x / h0, xiR);
                        x = xi * h0;
                        mUltKnM = (rb * b * x * (h0 - 0.5 * x) + rb * (bf - b) * hf * (h0 - 0.5 * hf) + rsc * AsPrime * (h0 - aPrime)) * 1000.0;
                        res.FormulaSteps.Add($"3. Нейтральная ось проходит в ребре: x = {x * 1000:F1} мм (ξ = {xi:F3}).");
                        res.FormulaSteps.Add($"4. Mult = Rb·b·x·(h0 - 0.5x) + Rb·(b'f - b)·h'f·(h0 - 0.5h'f) + Rsc·A's·(h0 - a') = {mUltKnM:F2} кН·м.");
                    }
                    res.ActingValue = Math.Round(inp.MomentM_KnM, 2);
                    res.LimitValue = Math.Round(mUltKnM, 2);
                    res.Unit = "кН·м";
                    break;
                }

                case RcCalcType.EccentricCompressionRect:
                {
                    double N_MN = inp.AxialForceN_Kn / 1000.0;
                    double M_MNm = inp.MomentM_KnM / 1000.0;
                    double e0 = N_MN > 1e-6 ? M_MNm / N_MN : 0.0;
                    double ea = Math.Max(l0 / 600.0, Math.Max(h / 30.0, 0.01));
                    double e0Full = Math.Max(e0, ea);
                    double iRad = h / Math.Sqrt(12.0);
                    double lambda = l0 / iRad;
                    double eta = 1.0;
                    if (lambda > 14.0)
                    {
                        double deltaE = Math.Clamp(e0Full / h, 0.15, 1.5);
                        double kb = 0.15 / (0.3 + deltaE);
                        double dRigid = kb * eb * (b * Math.Pow(h, 3) / 12.0) + 0.7 * es * (As + AsPrime) * Math.Pow(0.5 * h - a, 2);
                        double nCr = (Math.PI * Math.PI * dRigid) / (l0 * l0);
                        eta = nCr > N_MN ? 1.0 / (1.0 - N_MN / nCr) : 2.5;
                    }
                    double e = e0Full * eta + 0.5 * h - a;
                    double x = (N_MN + rs * As - rsc * AsPrime) / (rb * b);
                    double xi = Math.Clamp(x / h0, 0.05, xiR);
                    x = xi * h0;
                    double mUltPanel_MNm = rb * b * x * (h0 - 0.5 * x) + rsc * AsPrime * (h0 - aPrime);
                    double mActPanel_MNm = N_MN * e;
                    res.FormulaSteps.Add($"3. Эксцентриситет e0 = M/N = {e0 * 1000:F1} мм, случайный ea = {ea * 1000:F1} мм, гибкость λ = {lambda:F1}, η = {eta:F3}.");
                    res.FormulaSteps.Add($"4. Расчётный эксцентриситет e = e0·η + 0.5h - a = {e * 1000:F1} мм, высота сжатой зоны x = {x * 1000:F1} мм.");
                    res.FormulaSteps.Add($"5. N·e = {mActPanel_MNm * 1000:F2} кН·м ≤ Rb·b·x·(h0 - 0.5x) + Rsc·A's·(h0 - a') = {mUltPanel_MNm * 1000:F2} кН·м.");
                    res.ActingValue = Math.Round(mActPanel_MNm * 1000.0, 2);
                    res.LimitValue = Math.Round(mUltPanel_MNm * 1000.0, 2);
                    res.Unit = "кН·м";
                    break;
                }

                case RcCalcType.EccentricCompressionCircle:
                {
                    double dCirc = b;
                    double r = dCirc * 0.5;
                    double rsRad = r - a;
                    double areaCirc = Math.PI * r * r;
                    double N_MN = inp.AxialForceN_Kn / 1000.0;
                    double xiCirc = Math.Clamp((N_MN + rs * As) / (rb * areaCirc + 2.55 * rs * As), 0.15, 0.78);
                    double sinPiXi = Math.Sin(Math.PI * xiCirc);
                    double mUlt_MNm = (2.0 / 3.0) * rb * areaCirc * r * Math.Pow(sinPiXi, 3) / Math.PI +
                                      rs * As * rsRad * (sinPiXi / Math.PI + 0.25);
                    res.FormulaSteps.Add($"3. Круглое сечение D = {dCirc * 1000:F0} мм (A = {areaCirc * 1e4:F1} см²), радиус армирования rs = {rsRad * 1000:F0} мм.");
                    res.FormulaSteps.Add($"4. Относительная площадь сжатой зоны ξ_cir = (N + Rs·As) / (Rb·A + 2.55·Rs·As) = {xiCirc:F3}.");
                    res.FormulaSteps.Add($"5. Предельный момент Mult = (2/3)·Rb·A·r·sin³(π·ξ_cir)/π + Rs·As·rs·(sin(π·ξ_cir)/π + 0.25) = {mUlt_MNm * 1000:F2} кН·м.");
                    res.ActingValue = Math.Round(inp.MomentM_KnM, 2);
                    res.LimitValue = Math.Round(mUlt_MNm * 1000.0, 2);
                    res.Unit = "кН·м";
                    break;
                }

                case RcCalcType.EccentricCompressionRing:
                {
                    double rOut = b * 0.5;
                    double rIn = Math.Min(rOut - 0.04, h * 0.5);
                    double rMean = 0.5 * (rOut + rIn);
                    double areaRing = Math.PI * (rOut * rOut - rIn * rIn);
                    double N_MN = inp.AxialForceN_Kn / 1000.0;
                    double xiRing = Math.Clamp((N_MN + rs * As) / (rb * areaRing + 2.5 * rs * As), 0.15, 0.75);
                    double mUlt_MNm = rb * areaRing * rMean * Math.Sin(Math.PI * xiRing) / Math.PI +
                                      rs * As * rMean * (Math.Sin(Math.PI * xiRing) / Math.PI + 0.25);
                    res.FormulaSteps.Add($"3. Кольцевое сечение: r_нар = {rOut * 1000:F0} мм, r_вн = {rIn * 1000:F0} мм, A_кольц = {areaRing * 1e4:F1} см².");
                    res.FormulaSteps.Add($"4. Относительная сжатая зона ξ_ring = {xiRing:F3}, предельный момент Mult = {mUlt_MNm * 1000:F2} кН·м.");
                    res.ActingValue = Math.Round(inp.MomentM_KnM, 2);
                    res.LimitValue = Math.Round(mUlt_MNm * 1000.0, 2);
                    res.Unit = "кН·м";
                    break;
                }

                case RcCalcType.EccentricTension:
                {
                    double N_MN = Math.Abs(inp.AxialForceN_Kn) / 1000.0;
                    double M_MNm = inp.MomentM_KnM / 1000.0;
                    double e0 = N_MN > 1e-6 ? M_MNm / N_MN : 0.0;
                    double zArm = h0 - aPrime;
                    if (e0 <= 0.5 * h - a)
                    {
                        double ePrime = 0.5 * h - aPrime + e0;
                        double nUlt_MN = rs * As * zArm / Math.Max(0.01, ePrime);
                        res.FormulaSteps.Add($"3. Малый эксцентриситет e0 = {e0 * 1000:F1} мм ≤ (0.5h - a) = {(0.5 * h - a) * 1000:F1} мм.");
                        res.FormulaSteps.Add($"4. Nult = Rs·As·(h0 - a') / e' = {nUlt_MN * 1000:F1} кН.");
                        res.ActingValue = Math.Round(N_MN * 1000.0, 1);
                        res.LimitValue = Math.Round(nUlt_MN * 1000.0, 1);
                        res.Unit = "кН";
                    }
                    else
                    {
                        double e = e0 - 0.5 * h + a;
                        double x = Math.Clamp((rs * As - rsc * AsPrime - N_MN) / (rb * b), 0.0, xiR * h0);
                        double mUltPanel = (rb * b * x * (h0 - 0.5 * x) + rsc * AsPrime * zArm) * 1000.0;
                        res.FormulaSteps.Add($"3. Большой эксцентриситет e0 = {e0 * 1000:F1} мм > (0.5h - a), высота сжатой зоны x = {x * 1000:F1} мм.");
                        res.FormulaSteps.Add($"4. N·e = {N_MN * e * 1000:F2} кН·м ≤ Mult = {mUltPanel:F2} кН·м.");
                        res.ActingValue = Math.Round(N_MN * e * 1000.0, 2);
                        res.LimitValue = Math.Round(mUltPanel, 2);
                        res.Unit = "кН·м";
                    }
                    break;
                }

                case RcCalcType.AxialTension:
                {
                    double nUltKn = rs * As * 1000.0;
                    res.FormulaSteps.Add($"3. Центральное растяжение (п. 8.1.17 СП 63.13330): Nult = Rs·As = {rs} · {As * 1e4:F2}·10⁻⁴ · 1000 = {nUltKn:F2} кН.");
                    res.ActingValue = Math.Round(Math.Abs(inp.AxialForceN_Kn), 2);
                    res.LimitValue = Math.Round(nUltKn, 2);
                    res.Unit = "кН";
                    break;
                }

                case RcCalcType.LocalBearingPlain:
                case RcCalcType.LocalBearingReinforced:
                {
                    double ab = inp.BearingAreaAb_Cm2 * 1e-4;
                    double abMax = Math.Max(ab, inp.BearingMaxAreaAbMax_Cm2 * 1e-4);
                    double phiB = Math.Min(2.5, Math.Sqrt(abMax / ab));
                    double rbLoc = phiB * rb;
                    if (inp.CalcType == RcCalcType.LocalBearingReinforced)
                    {
                        double rxy = rs;
                        double phiS = Math.Min(3.5, 1.0 + (2.0 * inp.IndirectMeshRatio * rxy) / rb);
                        rbLoc = Math.Max(rbLoc, rb * phiS);
                        res.FormulaSteps.Add($"3. Косвенное армирование μ_xy = {inp.IndirectMeshRatio:F4}: коэффициент повышения φ_s = {phiS:F2}, Rb,loc = {rbLoc:F2} МПа.");
                    }
                    else
                    {
                        res.FormulaSteps.Add($"3. Коэффициент распределения нагрузки φ_b = √(Ab,max / Ab) = √({abMax * 1e4:F0} / {ab * 1e4:F0}) = {phiB:F2} ≤ 2.5.");
                    }
                    double nUltKn = rbLoc * ab * 1000.0;
                    res.FormulaSteps.Add($"4. Предельная сила смятия Nult = Rb,loc · Ab = {rbLoc:F2} · {ab * 1e4:F0}·10⁻⁴ · 1000 = {nUltKn:F2} кН.");
                    res.ActingValue = Math.Round(inp.AxialForceN_Kn, 2);
                    res.LimitValue = Math.Round(nUltKn, 2);
                    res.Unit = "кН";
                    break;
                }

                case RcCalcType.InclinedShearNoStirrups:
                {
                    double cProj = Math.Clamp(2.0 * h0, h0, 3.0 * h0);
                    double qbMin = 0.5 * rbt * b * h0 * 1000.0;
                    double qbMax = 2.5 * rbt * b * h0 * 1000.0;
                    double qb = Math.Clamp((1.5 * rbt * b * h0 * h0 / cProj) * 1000.0, qbMin, qbMax);
                    res.FormulaSteps.Add($"3. Опасная проекция наклонного сечения c = {cProj * 1000:F0} мм.");
                    res.FormulaSteps.Add($"4. Поперечная сила, воспринимаемая бетоном: Qb = 1.5·Rbt·b·h0² / c = {qb:F2} кН (границы {qbMin:F1}..{qbMax:F1} кН).");
                    res.ActingValue = Math.Round(inp.ShearForceQ_Kn, 2);
                    res.LimitValue = Math.Round(qb, 2);
                    res.Unit = "кН";
                    break;
                }

                case RcCalcType.InclinedShearWithStirrups:
                case RcCalcType.InclinedShearAndMoment:
                case RcCalcType.InclinedMomentWithStirrups:
                {
                    double sw = Math.Max(0.05, inp.StirrupStep_Mm / 1000.0);
                    double asw = inp.StirrupLegs * (Math.PI * Math.Pow(inp.StirrupDiam_Mm / 1000.0, 2) * 0.25);
                    double qsw = (rsw * asw) / sw;
                    double qStripMax = 0.3 * rb * b * h0 * 1000.0;
                    double cOpt = Math.Clamp(Math.Sqrt((1.5 * rbt * b * h0 * h0) / Math.Max(1e-5, 0.75 * qsw)), h0, 2.0 * h0);
                    double qb = Math.Clamp((1.5 * rbt * b * h0 * h0 / cOpt) * 1000.0, 0.5 * rbt * b * h0 * 1000.0, 2.5 * rbt * b * h0 * 1000.0);
                    double qswForce = 0.75 * qsw * cOpt * 1000.0;
                    double qUltKn = Math.Min(qStripMax, qb + qswForce);
                    res.FormulaSteps.Add($"3. Погонное усилие хомутов q_sw = Rsw·Asw / sw = {rsw} · {asw * 1e4:F2}·10⁻⁴ / {sw:F3} = {qsw * 1000:F2} кН/м.");
                    res.FormulaSteps.Add($"4. Несущая способность по полосе между трещинами: 0.3·Rb·b·h0 = {qStripMax:F1} кН.");
                    res.FormulaSteps.Add($"5. При проекции c = {cOpt * 1000:F0} мм: Qb = {qb:F1} кН, Qsw = {qswForce:F1} кН → Qult = {qUltKn:F2} кН.");
                    if (inp.CalcType == RcCalcType.InclinedMomentWithStirrups)
                    {
                        double mS = rs * As * (h0 - 0.5 * 0.2 * h0) * 1000.0;
                        double mSw = 0.5 * qsw * cOpt * cOpt * 1000.0;
                        double mInclinedUlt = mS + mSw;
                        res.FormulaSteps.Add($"6. Момент по наклонному сечению: Ms + Msw = {mS:F1} + {mSw:F1} = {mInclinedUlt:F2} кН·м.");
                        res.ActingValue = Math.Round(inp.MomentM_KnM, 2);
                        res.LimitValue = Math.Round(mInclinedUlt, 2);
                        res.Unit = "кН·м";
                    }
                    else
                    {
                        res.ActingValue = Math.Round(inp.ShearForceQ_Kn, 2);
                        res.LimitValue = Math.Round(qUltKn, 2);
                        res.Unit = "кН";
                    }
                    break;
                }

                case RcCalcType.CrackWidthNormalRect:
                case RcCalcType.CrackWidthNormalCircle:
                {
                    double M_MNm = inp.MomentM_KnM / 1000.0;
                    double zArm = 0.87 * h0;
                    double sigmaS = M_MNm / (As * zArm);
                    double ls = Math.Clamp(0.5 * (b * h / As) * (inp.RebarDiam_Mm / 1000.0), 0.10, 0.40);
                    const double phi1 = 1.4;
                    const double phi2 = 0.5;
                    const double phi3 = 1.0;
                    const double psiS = 0.85;
                    double acrcMm = phi1 * phi2 * phi3 * psiS * (sigmaS / es) * ls * 1000.0;
                    res.FormulaSteps.Add($"3. Напряжения в растянутой арматуре σ_s = M / (As·z) = {sigmaS:F1} МПа.");
                    res.FormulaSteps.Add($"4. Базовое расстояние между трещинами ls = {ls * 1000:F0} мм.");
                    res.FormulaSteps.Add($"5. Ширина раскрытия трещин a_crc = φ1·φ2·φ3·ψs·(σ_s/Es)·ls = {acrcMm:F3} мм ≤ {inp.LimitCrackWidth_Mm:F2} мм.");
                    res.ActingValue = Math.Round(acrcMm, 3);
                    res.LimitValue = inp.LimitCrackWidth_Mm;
                    res.Unit = "мм";
                    break;
                }

                case RcCalcType.CrackWidthInclined:
                {
                    double sw = Math.Max(0.05, inp.StirrupStep_Mm / 1000.0);
                    double asw = inp.StirrupLegs * (Math.PI * Math.Pow(inp.StirrupDiam_Mm / 1000.0, 2) * 0.25);
                    double qSw = (inp.ShearForceQ_Kn / 1000.0) / Math.Max(0.2, h0);
                    double sigmaSw = (qSw * sw) / Math.Max(1e-6, asw);
                    double acrcInclMm = 1.4 * 0.5 * 0.85 * (sigmaSw / es) * (sw * 1.5) * 1000.0;
                    res.FormulaSteps.Add($"3. Напряжения в поперечной арматуре σ_sw = {sigmaSw:F1} МПа.");
                    res.FormulaSteps.Add($"4. Ширина раскрытия наклонных трещин a_crc = {acrcInclMm:F3} мм ≤ {inp.LimitCrackWidth_Mm:F2} мм.");
                    res.ActingValue = Math.Round(acrcInclMm, 3);
                    res.LimitValue = inp.LimitCrackWidth_Mm;
                    res.Unit = "мм";
                    break;
                }

                case RcCalcType.PrestressedCurvature:
                {
                    double M_MNm = inp.MomentM_KnM / 1000.0;
                    double pPrestress = inp.PrestressSigmaSp_MPa * As;
                    double mNet = Math.Max(0.001, M_MNm - pPrestress * (0.5 * h - a));
                    double ebRed = rbSer / 0.0015;
                    double dRigid = 0.85 * ebRed * (b * Math.Pow(h, 3) / 12.0);
                    double curvature = mNet / dRigid;
                    double limitCurv = 1.0 / (200.0 * Math.Max(0.2, l0 / 20.0));
                    res.FormulaSteps.Add($"3. Усилие обжатия P = σ_sp · As = {pPrestress * 1000:F1} кН, изгибающий момент за вычетом обжатия M_net = {mNet * 1000:F2} кН·м.");
                    res.FormulaSteps.Add($"4. Приведённая жёсткость сечения D = {dRigid:F2} МН·м², кривизна 1/r = {curvature:F5} 1/м.");
                    res.ActingValue = Math.Round(curvature, 5);
                    res.LimitValue = Math.Round(limitCurv, 5);
                    res.Unit = "1/м";
                    break;
                }

                case RcCalcType.FatiguePrestressed:
                case RcCalcType.FatigueNonPrestressed:
                {
                    double gammaB1 = 0.75 + 0.25 * inp.FatigueRho;
                    double gammaS3 = inp.CalcType == RcCalcType.FatiguePrestressed ? 0.65 : 0.75;
                    double rbFat = rb * gammaB1;
                    double rsFat = rs * gammaS3;
                    double x = Math.Clamp((rsFat * As) / (rbFat * b), 0.05 * h0, xiR * h0);
                    double mUltFat = rbFat * b * x * (h0 - 0.5 * x) * 1000.0;
                    res.FormulaSteps.Add($"3. Коэффициент асимметрии цикла ρ = {inp.FatigueRho:F2} → γ_b1 = {gammaB1:F2} (Rb,fat = {rbFat:F2} МПа), γ_s3 = {gammaS3:F2} (Rs,fat = {rsFat:F0} МПа).");
                    res.FormulaSteps.Add($"4. Предельный момент по выносливости Mult,fat = {mUltFat:F2} кН·м.");
                    res.ActingValue = Math.Round(inp.MomentM_KnM, 2);
                    res.LimitValue = Math.Round(mUltFat, 2);
                    res.Unit = "кН·м";
                    break;
                }
            }
            return res;
        }

        public static string ExportToWordDocx(string filePath, string projectName, RcCalcInput inp, RcCalcResult res)
        {
            using var doc = WordprocessingDocument.Create(filePath, WordprocessingDocumentType.Document);
            var mainPart = doc.AddMainDocumentPart();
            mainPart.Document = new Document();
            var body = mainPart.Document.AppendChild(new Body());

            void AddPara(string text, bool bold = false, int halfPt = 22, string? colorHex = null)
            {
                var p = body.AppendChild(new Paragraph());
                var r = p.AppendChild(new Run());
                var rp = new RunProperties(new FontSize { Val = halfPt.ToString() });
                if (bold) rp.Append(new Bold());
                if (!string.IsNullOrEmpty(colorHex)) rp.Append(new Color { Val = colorHex });
                r.RunProperties = rp;
                r.AppendChild(new Text(text) { Space = SpaceProcessingModeValues.Preserve });
            }

            AddPara("РАСЧЁТ ЖЕЛЕЗОБЕТОННОГО ЭЛЕМЕНТА ПО СП 63.13330.2018", bold: true, halfPt: 28);
            AddPara($"Объект: {projectName}", bold: true);
            AddPara($"Марка элемента: {inp.ElementMark} | Вид расчёта: {res.Title} ({res.NormativeRef})");
            AddPara($"Геометрия: b(D) = {inp.WidthB_Mm:F0} мм, h(d_вн) = {inp.HeightH_Mm:F0} мм, a = {inp.CoverA_Mm:F0} мм, As = {inp.As_Cm2:F2} см², A's = {inp.AsPrime_Cm2:F2} см²");
            AddPara($"Усилия: M = {inp.MomentM_KnM:F2} кН·м, N = {inp.AxialForceN_Kn:F2} кН, Q = {inp.ShearForceQ_Kn:F2} кН");
            AddPara("");
            AddPara("ПОШАГОВЫЙ ВЫВОД ФОРМУЛ:", bold: true, halfPt: 24);
            foreach (var step in res.FormulaSteps) AddPara(step);

            if (res.Warnings.Count > 0)
            {
                AddPara("");
                AddPara("ПРИМЕЧАНИЯ И КОНСТРУКТИВНЫЕ ОГРАНИЧЕНИЯ:", bold: true, colorHex: "C2410C");
                foreach (var w in res.Warnings) AddPara("• " + w, colorHex: "C2410C");
            }

            AddPara("");
            string statusColor = res.UtilizationK > 1.0 ? "B91C1C" : (res.UtilizationK >= 0.85 ? "C2410C" : "15803D");
            AddPara($"ИТОГ ПРОВЕРКИ: {res.Status} — Действующее: {res.ActingValue} {res.Unit}, Предельное: {res.LimitValue} {res.Unit}.", bold: true, halfPt: 24, colorHex: statusColor);
            mainPart.Document.Save();
            return filePath;
        }
    }
}
