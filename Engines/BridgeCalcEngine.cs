using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Engines
{
    /// <summary>Проверка пролётного строения (упрощённая балка).</summary>
    public sealed class BridgeSpanResult
    {
        public double SpanM { get; set; }
        public int Lanes { get; set; } = 2;
        public double DeadLoadKnM { get; set; }
        public double LiveLoadKnM { get; set; }
        public double MaxMomentKnM { get; set; }
        public double MaxShearKn { get; set; }
        public double RequiredW { get; set; }
        public double ProvidedW { get; set; }
        public double StressMpa { get; set; }
        public double AllowStressMpa { get; set; } = 17.0;
        public double DeflectionMm { get; set; }
        public double AllowDeflectionMm { get; set; }
        public bool StrengthOk { get; set; }
        public bool DeflectionOk { get; set; }
        public bool PassesNorms => StrengthOk && DeflectionOk;
        public string Report { get; set; } = string.Empty;
    }

    /// <summary>Проверка опоры.</summary>
    public sealed class BridgePierResult
    {
        public double VerticalKn { get; set; }
        public double SeismicKn { get; set; }
        public double MomentKnM { get; set; }
        public double PierHeightM { get; set; }
        public double BaseWidthM { get; set; }
        public double OverturningSafetyFactor { get; set; }
        public double SlidingSafetyFactor { get; set; }
        public bool StabilityOk { get; set; }
        public string Report { get; set; } = string.Empty;
    }

    /// <summary>Гидрология и размыв.</summary>
    /// <summary>Расширенный результат гидрологии, размыва и нагрузок на русловую опору.</summary>
    public sealed class HydrologyResult
    {
        public double DesignWaterLevelM { get; set; }
        public double ChannelBottomZ_M { get; set; }
        public double FlowM3s { get; set; }
        public double ChannelWidthM { get; set; }
        public double Slope { get; set; }
        public double WaterDepthM { get; set; }
        public double VelocityMs { get; set; }
        public double GeneralScourM { get; set; }
        public double LocalScourM { get; set; }
        public double TotalScourM => Math.Round(GeneralScourM + LocalScourM, 2);
        public double ScourDepthM { get => TotalScourM; set => LocalScourM = value; }
        public double WaterDragForceKn { get; set; }
        public double WaterDragMomentKnM { get; set; }
        public double IceForceKn { get; set; }
        public double IceMomentKnM { get; set; }
        public double DeckBottomM { get; set; }
        public double ClearanceM { get; set; }
        public double RequiredClearanceM { get; set; } = 1.0;
        public bool ClearanceOk { get; set; }
        public bool Checked { get; set; } = true;
        public string Report { get; set; } = string.Empty;
    }

    /// <summary>Результат расчёта круглой водопропускной трубы.</summary>
    public sealed class CircularCulvertResult
    {
        public double DiameterM { get; set; }
        public double FlowM3s { get; set; }
        public double Slope { get; set; }
        public double FillDepthM { get; set; }
        public double FillRatio => DiameterM > 1e-4 ? Math.Round(FillDepthM / DiameterM, 3) : 0.0;
        public double VelocityMs { get; set; }
        public double Froude { get; set; }
        public double HeadwaterDepthM { get; set; }
        public double MaxCapacityM3s { get; set; }
        public string Regime { get; set; } = string.Empty;
        public bool IsPassed => FillRatio <= 0.85 && FlowM3s <= MaxCapacityM3s;
        public string Report { get; set; } = string.Empty;
    }

    public static class BridgeCalcEngine
    {
        // Нормативные нагрузки
        public const double AkUniformKnM = 11.0;     // АК-11, кН/м на полосу
        public const double AkTrolleyKn = 110.0;     // тележка АК
        public const double ConcreteUnitWeight = 25.0; // кН/м³

        public static BridgeSpanResult CheckSpan(double spanM, double deckWidthM, double girderDepthM,
            int lanes = 2, int girders = 6, double providedW = 0, double concreteGrade = 30)
        {
            var r = new BridgeSpanResult { SpanM = spanM, Lanes = lanes };

            // Постоянная нагрузка: плита + балки + одежда
            double slabThickness = 0.2;
            double deadArea = deckWidthM * slabThickness + girders * girderDepthM * 0.25;
            r.DeadLoadKnM = Math.Round(deadArea * ConcreteUnitWeight + deckWidthM * 2.5, 1);

            // Временная нагрузка АК
            r.LiveLoadKnM = Math.Round(AkUniformKnM * lanes, 1);
            double totalQ = r.DeadLoadKnM + r.LiveLoadKnM;

            // Усилия: равномерная + тележка в середине пролёта
            r.MaxMomentKnM = Math.Round(totalQ * spanM * spanM / 8.0 + AkTrolleyKn * spanM / 4.0, 1);
            r.MaxShearKn = Math.Round(totalQ * spanM / 2.0 + AkTrolleyKn / 2.0, 1);

            // Бетон: Rb по классу (B30 ≈ 17 МПа)
            double rb = concreteGrade >= 40 ? 22.0 : concreteGrade >= 35 ? 19.5 : concreteGrade >= 30 ? 17.0 : 14.5;
            r.AllowStressMpa = rb;
            r.RequiredW = Math.Round(r.MaxMomentKnM / (rb * 1000.0), 3);

            // Приведённый момент сопротивления: оценка по габариту, если не задан
            r.ProvidedW = providedW > 0
                ? providedW
                : Math.Round(girders * 0.25 * girderDepthM * girderDepthM / 6.0 * 0.35, 3);

            r.StressMpa = r.ProvidedW > 0 ? Math.Round(r.MaxMomentKnM / (r.ProvidedW * 1000.0), 2) : 0;
            r.StrengthOk = r.StressMpa > 0 && r.StressMpa <= rb;

            // Прогиб: 5qL^4/(384EI), E=34500 МПа, I ≈ W·h/2
            double i = r.ProvidedW * girderDepthM / 2.0;
            r.DeflectionMm = Math.Round(5.0 * totalQ * Math.Pow(spanM, 4) / (384.0 * 34500e3 * Math.Max(1e-6, i)) * 1000.0, 1);
            r.AllowDeflectionMm = Math.Round(spanM * 1000.0 / 400.0, 0);
            r.DeflectionOk = r.DeflectionMm <= r.AllowDeflectionMm;

            var sb = new StringBuilder();
            sb.AppendLine($"ПРОЛЁТНОЕ СТРОЕНИЕ: пролёт {spanM:F0} м, габарит {deckWidthM:F1} м, полос {lanes}");
            sb.AppendLine($"  Постоянная нагрузка: {r.DeadLoadKnM:F1} кН/м; временная АК: {r.LiveLoadKnM:F1} кН/м");
            sb.AppendLine($"  M_max = {r.MaxMomentKnM:N0} кН·м; Q_max = {r.MaxShearKn:N0} кН");
            sb.AppendLine($"  Требуемый W = {r.RequiredW:F3} м³; принят W = {r.ProvidedW:F3} м³");
            sb.AppendLine($"  Напряжение σ = {r.StressMpa:F2} МПа при Rb = {rb:F1} МПа — {(r.StrengthOk ? "проходит" : "НЕ ПРОХОДИТ")}");
            sb.AppendLine($"  Прогиб f = {r.DeflectionMm:F1} мм при норме {r.AllowDeflectionMm:F0} мм — {(r.DeflectionOk ? "проходит" : "НЕ ПРОХОДИТ")}");
            r.Report = sb.ToString();

            return r;
        }

        public static BridgePierResult CheckPier(double verticalKn, double pierHeightM, double baseWidthM,
            int seismicPoints = 7, double frictionCoefficient = 0.4)
        {
            var r = new BridgePierResult
            {
                VerticalKn = Math.Round(verticalKn, 0),
                PierHeightM = pierHeightM,
                BaseWidthM = baseWidthM
            };

            // Сейсмика: коэффициент по СП 14.13330 (7 баллов ≈ 0,1)
            double kSeismic = seismicPoints >= 9 ? 0.25 : seismicPoints == 8 ? 0.15 : 0.10;
            r.SeismicKn = Math.Round(verticalKn * kSeismic, 0);
            r.MomentKnM = Math.Round(r.SeismicKn * pierHeightM, 0);

            double resistingMoment = verticalKn * baseWidthM / 2.0;
            r.OverturningSafetyFactor = r.MomentKnM > 0 ? Math.Round(resistingMoment / r.MomentKnM, 2) : 99;
            r.SlidingSafetyFactor = r.SeismicKn > 0 ? Math.Round(frictionCoefficient * verticalKn / r.SeismicKn, 2) : 99;
            r.StabilityOk = r.OverturningSafetyFactor >= 1.5 && r.SlidingSafetyFactor >= 1.3;

            var sb = new StringBuilder();
            sb.AppendLine($"ОПОРА: высота {pierHeightM:F1} м, размер подошвы {baseWidthM:F1} м");
            sb.AppendLine($"  Вертикальная нагрузка N = {r.VerticalKn:N0} кН");
            sb.AppendLine($"  Сейсмика {seismicPoints} б.: F = {r.SeismicKn:N0} кН, момент M = {r.MomentKnM:N0} кН·м");
            sb.AppendLine($"  Коэффициент на опрокидывание: {r.OverturningSafetyFactor:F2} (норма ≥ 1,5)");
            sb.AppendLine($"  Коэффициент на сдвиг: {r.SlidingSafetyFactor:F2} (норма ≥ 1,3)");
            sb.AppendLine($"  ИТОГ: {(r.StabilityOk ? "устойчива" : "НЕ ОБЕСПЕЧЕНА УСТОЙЧИВОСТЬ")}");
            r.Report = sb.ToString();

            return r;
        }

        /// <summary>
        /// Гидрология: глубина и скорость по формуле Маннинга в прямоугольном русле,
        /// предварительная оценка местного размыва и проверка подмостового габарита.
        /// </summary>
        public static HydrologyResult CheckHydrology(double designWaterLevelM, double flowM3s,
            double channelWidthM, double slope, double deckBottomM, double roughness = 0.03)
        {
            var r = new HydrologyResult
            {
                DesignWaterLevelM = designWaterLevelM,
                FlowM3s = flowM3s,
                ChannelWidthM = channelWidthM,
                Slope = slope,
                DeckBottomM = deckBottomM
            };

            // Подбор глубины h из Q = (1/n)·A·R^(2/3)·√i
            double h = 0.5;
            for (int iter = 0; iter < 200; iter++)
            {
                double a = channelWidthM * h;
                double p = channelWidthM + 2 * h;
                double rr = a / Math.Max(1e-6, p);
                double q = (1.0 / roughness) * a * Math.Pow(rr, 2.0 / 3.0) * Math.Sqrt(Math.Max(1e-6, slope));
                if (q >= flowM3s) break;
                h += 0.05;
                if (h > 30) break;
            }

            r.WaterDepthM = Math.Round(h, 2);
            r.VelocityMs = Math.Round(flowM3s / Math.Max(0.1, channelWidthM * h), 2);

            // Местный размыв — предварительная оценка (не заменяет расчёт по СП 35)
            double vRef = 1.5;
            r.ScourDepthM = Math.Round(Math.Min(3.0 * h, 1.2 * h * Math.Pow(Math.Max(0.1, r.VelocityMs / vRef), 1.5)), 2);

            r.ClearanceM = Math.Round(deckBottomM - (designWaterLevelM + h), 2);
            r.ClearanceOk = r.ClearanceM >= r.RequiredClearanceM;

            var sb = new StringBuilder();
            sb.AppendLine($"ГИДРОЛОГИЯ И РАЗМЫВ");
            sb.AppendLine($"  РУВВ = {designWaterLevelM:F2} м; расход Q = {flowM3s:F1} м³/с; ширина русла {channelWidthM:F0} м; уклон {slope:F4}");
            sb.AppendLine($"  Глубина воды h = {r.WaterDepthM:F2} м; скорость v = {r.VelocityMs:F2} м/с");
            sb.AppendLine($"  Местный размыв (предварительно) ≈ {r.ScourDepthM:F2} м — заложение фундамента опор принять ниже этой отметки");
            sb.AppendLine($"  Низ пролётного строения {deckBottomM:F2} м; подмостовой габарит {r.ClearanceM:F2} м при норме {r.RequiredClearanceM:F1} м — {(r.ClearanceOk ? "проходит" : "НЕ ПРОХОДИТ")}");
            sb.AppendLine("  ПРИМЕЧАНИЕ: расчёт предварительный; для экспертизы требуется отчёт ИГМИ и расчёт по СП 35.13330.");
            r.Report = sb.ToString();

            return r;
        }

        /// <summary>
        /// Полный расчёт гидрологии, общего и местного размыва, гидродинамического давления
        /// потока и ледовой нагрузки на русловую опору.
        /// </summary>
        public static HydrologyResult CheckHydrologyAndPierLoads(
            double ruvvLevelM,
            double channelBottomZ_M,
            double flowM3s,
            double channelWidthM,
            double slope,
            double deckBottomM,
            double pierWidthM = 1.2,
            double iceThicknessM = 0.65,
            double iceStrengthMpa = 0.45,
            double soilParticleMm = 15.0,
            double roughness = 0.03,
            bool isChannelReinforcedWithRiprap = false,
            double riprapStoneDiamM = 0.45,
            double riprapThickM = 1.20)
        {
            double h = Math.Max(0.2, ruvvLevelM - channelBottomZ_M);
            if (ruvvLevelM <= channelBottomZ_M + 0.05)
            {
                h = 0.3;
                for (int iter = 0; iter < 300; iter++)
                {
                    double a = channelWidthM * h;
                    double p = channelWidthM + 2.0 * h;
                    double rr = a / Math.Max(1e-6, p);
                    double q = (1.0 / roughness) * a * Math.Pow(rr, 2.0 / 3.0) * Math.Sqrt(Math.Max(1e-6, slope));
                    if (q >= flowM3s) break;
                    h += 0.05;
                    if (h > 25.0) break;
                }
                ruvvLevelM = channelBottomZ_M + h;
            }

            double area = Math.Max(0.1, channelWidthM * h);
            double vMs = flowM3s / area;
            double froude = vMs / Math.Sqrt(9.81 * h);

            double dM = isChannelReinforcedWithRiprap
                ? Math.Max(0.1, riprapStoneDiamM)
                : Math.Max(0.001, soilParticleMm / 1000.0);

            double vNonScour = isChannelReinforcedWithRiprap
                ? Math.Round(4.6 * Math.Sqrt(9.81 * dM) * Math.Pow(h / dM, 0.16), 2)
                : Math.Max(0.6, 3.6 * Math.Pow(dM, 0.25) * Math.Pow(h, 0.2));

            double hGeneral = 0.0;
            double hLocal = 0.0;
            if (!isChannelReinforcedWithRiprap || vMs > vNonScour)
            {
                double pGeneral = 1.10;
                hGeneral = vMs > vNonScour ? h * (pGeneral * (vMs / vNonScour) - 1.0) * 0.45 : 0.0;
                double kShape = 1.0;
                hLocal = vMs > 0.5 * vNonScour
                    ? 1.4 * kShape * Math.Pow(pierWidthM, 0.6) * Math.Pow(h, 0.4) * Math.Min(1.5, vMs / vNonScour)
                    : 0.0;
            }

            double totalScour = Math.Round(hGeneral + hLocal, 2);
            double submergedHeight = h + totalScour;
            // F [кН] = 0,5 · kDrag · ρ[кг/м³] · v² · A / 1000
            const double rhoWaterKgM3 = 1000.0;
            const double kDrag = 0.8;
            double fWaterKn = 0.5 * kDrag * rhoWaterKgM3 * vMs * vMs * (pierWidthM * submergedHeight) / 1000.0;
            double mWaterKnM = fWaterKn * (0.6 * submergedHeight);

            double fIceKn = 0.75 * (iceStrengthMpa * 1000.0) * pierWidthM * iceThicknessM;
            double iceArmM = Math.Max(0.5, h * 0.75 + totalScour);
            double mIceKnM = fIceKn * iceArmM;

            double clearance = Math.Round(deckBottomM - ruvvLevelM, 2);
            const double reqClearance = 1.0;

            var res = new HydrologyResult
            {
                DesignWaterLevelM = Math.Round(ruvvLevelM, 2),
                ChannelBottomZ_M = Math.Round(channelBottomZ_M, 2),
                FlowM3s = Math.Round(flowM3s, 2),
                ChannelWidthM = Math.Round(channelWidthM, 1),
                Slope = slope,
                WaterDepthM = Math.Round(h, 2),
                VelocityMs = Math.Round(vMs, 2),
                GeneralScourM = Math.Round(hGeneral, 2),
                LocalScourM = Math.Round(hLocal, 2),
                WaterDragForceKn = Math.Round(fWaterKn, 1),
                WaterDragMomentKnM = Math.Round(mWaterKnM, 1),
                IceForceKn = Math.Round(fIceKn, 1),
                IceMomentKnM = Math.Round(mIceKnM, 1),
                DeckBottomM = Math.Round(deckBottomM, 2),
                ClearanceM = clearance,
                RequiredClearanceM = reqClearance,
                ClearanceOk = clearance >= reqClearance
            };

            var sb = new StringBuilder();
            sb.AppendLine("ГИДРОЛОГИЯ И РАЗМЫВ (СП 35.13330 / ОДМ 218.2.082-2017)");
            sb.AppendLine($"  РУВВ = {res.DesignWaterLevelM:F2} м (дно {res.ChannelBottomZ_M:F2} м) | Глубина h = {res.WaterDepthM:F2} м | Расход Q = {res.FlowM3s:F1} м³/с");
            sb.AppendLine($"  Скорость v = {res.VelocityMs:F2} м/с (неразмыв. {vNonScour:F2} м/с) | Число Фруда Fr = {froude:F2} ({(froude < 1.0 ? "поток спокойный" : "бурный поток")})");
            if (isChannelReinforcedWithRiprap)
            {
                bool thickOk = riprapThickM >= 2.5 * riprapStoneDiamM - 1e-4;
                sb.AppendLine($"  Укрепление русла: каменная наброска d={riprapStoneDiamM:F2} м, t={riprapThickM:F2} м (t ≥ 2.5d: {(thickOk ? "выполнено" : "НЕДОСТАТОЧНО")}) → Размыв = {res.TotalScourM:F2} м");
            }
            else
            {
                sb.AppendLine($"  Размыв неукреплённого русла: общий {res.GeneralScourM:F2} м + местный {res.LocalScourM:F2} м = {res.TotalScourM:F2} м");
            }
            sb.AppendLine($"  Давление потока воды на опору: F_пот = {res.WaterDragForceKn:F1} кН, M_пот = {res.WaterDragMomentKnM:F1} кН·м");
            sb.AppendLine($"  Ледовая нагрузка (h_л={iceThicknessM:F2} м): F_лёд = {res.IceForceKn:F1} кН, M_лёд = {res.IceMomentKnM:F1} кН·м");
            sb.AppendLine($"  Подмостовой габарит: {res.ClearanceM:F2} м при норме ≥ {res.RequiredClearanceM:F1} м — {(res.ClearanceOk ? "ОБЕСПЕЧЕН" : "НЕДОСТАТОЧЕН")}");
            res.Report = sb.ToString();
            return res;
        }

        /// <summary>
        /// Сверка официального РУВВ по ИГМИ и уровней воды, полученных в РО2.
        /// </summary>
        public static string CompareIgmiAndHydrologyLevels(
            double igmiRuvv1PercentM,
            double ro2InletInvertZ,
            double ro2BackwaterH,
            double ro2OutletInvertZ,
            double ro2TailwaterH)
        {
            double ro2HeadLevel = Math.Round(ro2InletInvertZ + ro2BackwaterH, 2);
            double ro2TailLevel = Math.Round(ro2OutletInvertZ + ro2TailwaterH, 2);
            double diffHead = Math.Round(ro2HeadLevel - igmiRuvv1PercentM, 2);
            double diffTail = Math.Round(ro2TailLevel - igmiRuvv1PercentM, 2);

            var sb = new StringBuilder();
            sb.AppendLine("СВЕРКА УРОВНЕЙ ВЫСОКИХ ВОД: ИГМИ vs РО2 (СП 35.13330.2011)");
            sb.AppendLine($"  • Официальный РУВВ 1% по ИГМИ (ось моста): {igmiRuvv1PercentM:F2} м БС 77");
            sb.AppendLine($"  • Уровень перед сооружением по РО2 (z_вх + H): {ro2InletInvertZ:F2} + {ro2BackwaterH:F2} = {ro2HeadLevel:F2} м (расхождение {diffHead:+0.00;-0.00;0.00} м)");
            sb.AppendLine($"  • Уровень на выходе по РО2 (z_вых + h_нб): {ro2OutletInvertZ:F2} + {ro2TailwaterH:F2} = {ro2TailLevel:F2} м (расхождение {diffTail:+0.00;-0.00;0.00} м)");

            if (Math.Abs(diffHead) > 0.15 || Math.Abs(diffTail) > 0.15)
                sb.AppendLine("  🔴 КРИТИЧНО ДЛЯ ЭКСПЕРТИЗЫ: расхождение отметок > 0,15 м. Проверьте перевод БС 77 ↔ местная система высот и согласуйте профиль русла с ИГМИ.");
            if (ro2TailLevel > ro2HeadLevel)
                sb.AppendLine("  🟠 ВНИМАНИЕ: уровень нижнего бьефа в РО2 выше верхнего — проверьте расчёт подпора и режим работы отверстия.");

            return sb.ToString();
        }

        /// <summary>
        /// Гидравлический расчёт круглой водопропускной трубы (неполное/полное заполнение).
        /// </summary>
        public static CircularCulvertResult CheckCircularCulvert(
            double diameterM,
            double flowM3s,
            double slope,
            double roughness = 0.022,
            double entranceLossKe = 0.5)
        {
            if (diameterM <= 0.1 || flowM3s <= 0 || slope <= 0)
                throw new InvalidOperationException("Для расчёта трубы задайте диаметр D > 0, расход Q > 0 и уклон i > 0.");

            double r = diameterM * 0.5;
            (double Q, double Area, double H, double Vel) CalcAtTheta(double theta)
            {
                double area = 0.5 * r * r * (theta - Math.Sin(theta));
                double perim = r * theta;
                double rHydr = area / Math.Max(1e-6, perim);
                double vel = (1.0 / roughness) * Math.Pow(rHydr, 2.0 / 3.0) * Math.Sqrt(slope);
                double q = area * vel;
                double h = r * (1.0 - Math.Cos(theta * 0.5));
                return (q, area, h, vel);
            }

            double theta85 = 2.0 * Math.Acos(1.0 - 2.0 * 0.85);
            var cap85 = CalcAtTheta(theta85);
            var capMaxFull = CalcAtTheta(5.278);

            if (flowM3s > capMaxFull.Q)
            {
                var overRes = new CircularCulvertResult
                {
                    DiameterM = Math.Round(diameterM, 2),
                    FlowM3s = Math.Round(flowM3s, 2),
                    Slope = slope,
                    FillDepthM = Math.Round(diameterM, 2),
                    VelocityMs = Math.Round(flowM3s / (Math.PI * r * r), 2),
                    Froude = 0.0,
                    HeadwaterDepthM = 0.0,
                    MaxCapacityM3s = Math.Round(cap85.Q, 2),
                    Regime = "🔴 ПЕРЕПОЛНЕНИЕ СЕЧЕНИЯ (Q > Qmax)"
                };
                overRes.Report =
                    $"ГИДРАВЛИЧЕСКИЙ РАСЧЁТ КРУГЛОЙ ТРУБЫ D = {overRes.DiameterM:F2} м (СП 35.13330 / ОДМ 218.2.082)\n" +
                    $"  Q = {overRes.FlowM3s:F2} м³/с | i = {overRes.Slope:F4} | n = {roughness:F3}\n" +
                    $"  Пропускная способность при 0.85D: {cap85.Q:F2} м³/с (абс. максимум при 0.94D: {capMaxFull.Q:F2} м³/с)\n" +
                    $"  🔴 ИТОГ: расход превышает максимальную пропускную способность сечения — требуется увеличение D или вторая нитка.";
                return overRes;
            }

            double lo = 0.05, hi = 2.0 * Math.PI - 0.02;
            for (int iter = 0; iter < 60; iter++)
            {
                double mid = 0.5 * (lo + hi);
                if (CalcAtTheta(mid).Q < flowM3s) lo = mid;
                else hi = mid;
            }

            double thetaFact = 0.5 * (lo + hi);
            var fact = CalcAtTheta(thetaFact);
            double topWidth = Math.Max(0.05, diameterM * Math.Sin(thetaFact * 0.5));
            double hydrDepth = fact.Area / topWidth;
            double froude = fact.Vel / Math.Sqrt(9.81 * hydrDepth);
            double headwaterH = fact.H + (1.0 + entranceLossKe) * (fact.Vel * fact.Vel) / (2.0 * 9.81);
            string regime = headwaterH > 1.2 * diameterM
                ? "Напорный / полунапорный режим (H > 1.2D)"
                : "Безнапорный режим (H ≤ 1.2D)";

            var res = new CircularCulvertResult
            {
                DiameterM = Math.Round(diameterM, 2),
                FlowM3s = Math.Round(flowM3s, 2),
                Slope = slope,
                FillDepthM = Math.Round(fact.H, 2),
                VelocityMs = Math.Round(fact.Vel, 2),
                Froude = Math.Round(froude, 2),
                HeadwaterDepthM = Math.Round(headwaterH, 2),
                MaxCapacityM3s = Math.Round(cap85.Q, 2),
                Regime = regime
            };

            var sb = new StringBuilder();
            sb.AppendLine($"ГИДРАВЛИЧЕСКИЙ РАСЧЁТ КРУГЛОЙ ТРУБЫ D = {res.DiameterM:F2} м");
            sb.AppendLine($"  Q = {res.FlowM3s:F2} м³/с | i = {res.Slope:F4} | n = {roughness:F3}");
            sb.AppendLine($"  h = {res.FillDepthM:F2} м (h/D = {res.FillRatio:F2} при норме ≤ 0.85)");
            sb.AppendLine($"  v = {res.VelocityMs:F2} м/с | Fr = {res.Froude:F2}");
            sb.AppendLine($"  Подпор H = {res.HeadwaterDepthM:F2} м ({res.Regime})");
            sb.AppendLine($"  Пропускная способность при 0.85D: {res.MaxCapacityM3s:F2} м³/с — {(res.IsPassed ? "ПРОХОДИТ" : "НЕДОСТАТОЧНО")}");
            res.Report = sb.ToString();
            return res;
        }

        public static void ApplyHydrologyToPierElement(UnifiedStructureElement pierElement, HydrologyResult hydro)
        {
            // Срезка грунта размывом: меняется только глубина поверхности грунта,
            // отметка пяты (LengthM) остаётся прежней.
            pierElement.BaseDepthM = Math.Round(pierElement.BaseDepthM + hydro.TotalScourM, 2);
            double addHorizTon = Math.Max(hydro.WaterDragForceKn, hydro.IceForceKn) / 9.81;
            double addMomentTonM = Math.Max(hydro.WaterDragMomentKnM, hydro.IceMomentKnM) / 9.81;
            pierElement.HorizontalLoad_Ton = Math.Round(pierElement.HorizontalLoad_Ton + addHorizTon, 2);
            pierElement.Moment_TonM = Math.Round(pierElement.Moment_TonM + addMomentTonM, 2);
        }


    }
}
