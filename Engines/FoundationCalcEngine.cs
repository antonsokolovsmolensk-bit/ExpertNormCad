using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Engines
{
    /// <summary>Инженерно-геологический элемент (ИГЭ) — слой грунта с характеристиками.</summary>
    public sealed class SoilLayer
    {
        public string Name { get; set; } = "ИГЭ";
        public double ThicknessM { get; set; } = 2.0;
        public double UnitWeightKnM3 { get; set; } = 18.0;   // удельный вес γ
        public double DeformationModulusMpa { get; set; } = 20.0; // модуль деформации E
        public double FrictionAngleDeg { get; set; } = 24.0; // угол внутреннего трения φ
        public double CohesionKpa { get; set; } = 15.0;      // удельное сцепление c
    }

    /// <summary>Результат расчёта основания и сваи.</summary>
    public sealed class FoundationResult
    {
        public double DesignResistanceKpa;      // R
        public double PressureKpa;              // σ = N/A
        public bool BearingOk;                  // σ ≤ R
        public double SettlementCm;             // осадка
        public double SettlementLimitCm = 15.0; // предельная осадка (СП 22, прил. Д)
        public bool SettlementOk;

        public double PileCapacityKn;          // Fd
        public bool PileOk;

        public string Report = string.Empty;
    }

    /// <summary>
    /// Расчёты основания и сваи по СП 22.13330.2016 и СП 24.13330.2021:
    /// расчётное сопротивление грунта, давление под подошвой, осадка методом послойного
    /// суммирования и несущая способность сваи. Все формулы выводятся в отчёт.
    /// </summary>
    public static class FoundationCalcEngine
    {
        /// <summary>Предельная осадка для фундамента (СП 22.13330.2016, прил. Д) — правится вручную.</summary>
        public const double DefaultSettlementLimitCm = 15.0;

        /// <summary>Коэффициенты несущей способности по φ (Дарси–Прандтля, используются в формуле 5.7 СП 22).</summary>
        public static (double Nq, double Nc, double Ng) BearingFactors(double phiDeg)
        {
            double phi = phiDeg * Math.PI / 180.0;
            double nq = Math.Exp(Math.PI * Math.Tan(phi)) * Math.Pow(Math.Tan(Math.PI / 4.0 + phi / 2.0), 2);
            double nc = (nq - 1.0) / Math.Max(1e-6, Math.Tan(phi));
            double ng = (nq - 1.0) * Math.Tan(1.4 * phi);
            return (nq, nc, ng);
        }

        /// <summary>Расчётное сопротивление грунта основания R по СП 22.13330.2016, формула (5.7).</summary>
        public static double DesignResistanceKpa(IReadOnlyList<SoilLayer> layers, double widthM, double depthM)
        {
            if (layers.Count == 0) return 0;
            var baseLayer = LayerAtDepth(layers, depthM);
            var (nq, nc, ng) = BearingFactors(baseLayer.FrictionAngleDeg);

            double gammaAbove = layers.Take(Math.Max(1, layers.Count)).Average(l => l.UnitWeightKnM3);
            double c = baseLayer.CohesionKpa;
            double gamma = baseLayer.UnitWeightKnM3;

            // Упрощённая форма (5.7): R = (γc1·γc2/k)·(Nγ·γ·b·0.5 + Nq·γ'·d + Nc·c)
            const double gammaC1 = 1.2;   // зависит от вида грунта и сооружения
            const double gammaC2 = 1.1;   // зависит от соотношения L/H
            const double k = 1.1;         // k = 1 при определении c и φ испытаниями

            return (gammaC1 * gammaC2 / k) *
                   (ng * gamma * widthM * 0.5 + nq * gammaAbove * depthM + nc * c);
        }

        /// <summary>
        /// Осадка фундамента методом послойного суммирования (СП 22.13330.2016, п. 5.6.31):
        /// s = β·Σ(σzp,i·h_i/E_i), сжатая толща до глубины, где σzp &lt; 0.2·σzg.
        /// </summary>
        public static double SettlementCm(IReadOnlyList<SoilLayer> layers, double pressureKpa,
                                          double widthM, double lengthM, double depthM,
                                          double stepM = 0.5, double beta = 0.8)
        {
            if (layers.Count == 0) return 0;

            double area = Math.Max(0.1, widthM * lengthM);
            double sigmaZg0 = layers.First().UnitWeightKnM3 * depthM;  // бытовое давление на подошве
            double totalSettlementM = 0;

            double z = 0;
            int layerIndex = 0;
            double layerTop = 0;

            while (z < 40)
            {
                // Сжимающее напряжение по глубине (приближение линейного затухания, СП 22 прил. Г)
                double sigmaZp = pressureKpa * Math.Max(0, 1.0 - z / Math.Max(1.0, widthM * 2.0));
                double sigmaZg = sigmaZg0 + SumWeight(layers, depthM + z);

                if (sigmaZp < 0.2 * sigmaZg) break;

                var layer = LayerAtDepth(layers, depthM + z);
                double eMpa = Math.Max(1.0, layer.DeformationModulusMpa);
                totalSettlementM += beta * (sigmaZp / (eMpa * 1000.0)) * stepM;   // σ кПа / E кПа

                z += stepM;
                layerIndex++;
                layerTop += stepM;
                if (layerIndex > 400) break;
            }

            return Math.Round(totalSettlementM * 100.0, 2);
        }

        /// <summary>Несущая способность сваи по грунту (СП 24.13330.2021, формула 7.8) — упрощённо.</summary>
        public static double PileCapacityKn(IReadOnlyList<SoilLayer> layers, double diameterM, double lengthM)
        {
            if (layers.Count == 0) return 0;

            double area = Math.PI * diameterM * diameterM / 4.0;
            double perimeter = Math.PI * diameterM;

            // Сопротивление под нижним концом: R ≈ 10·E для глинистых и песчаных (оценка, уточнять по табл. 7.2)
            var tip = LayerAtDepth(layers, lengthM);
            double rKpa = Math.Max(500.0, tip.DeformationModulusMpa * 1000.0 * 0.05);

            // Боковое трение по слоям: f ≈ 0.4·σzg·tanφ (оценка, уточнять по табл. 7.3)
            double sideSum = 0;
            double z = 0;
            foreach (var l in layers)
            {
                double phi = l.FrictionAngleDeg * Math.PI / 180.0;
                double sigmaZg = l.UnitWeightKnM3 * (z + l.ThicknessM * 0.5);
                double f = Math.Max(5.0, 0.4 * sigmaZg * Math.Tan(phi));
                sideSum += f * l.ThicknessM;
                z += l.ThicknessM;
            }

            const double gammaC = 1.0, gammaCR = 1.0, gammaCf = 1.0;
            return gammaC * (gammaCR * rKpa * area + perimeter * gammaCf * sideSum);
        }

        /// <summary>Полный расчёт с отчётом для записки.</summary>
        public static FoundationResult Calculate(IReadOnlyList<SoilLayer> layers,
            double loadKn, double widthM, double lengthM, double depthM,
            double pileDiameterM, double pileLengthM, double settlementLimitCm = DefaultSettlementLimitCm)
        {
            var result = new FoundationResult { SettlementLimitCm = settlementLimitCm };
            if (layers.Count == 0)
            {
                result.Report = "Не заданы слои ИГЭ — расчёт невозможен.";
                return result;
            }

            double area = Math.Max(0.1, widthM * lengthM);
            result.PressureKpa = Math.Round(loadKn / area, 1);
            result.DesignResistanceKpa = Math.Round(DesignResistanceKpa(layers, widthM, depthM), 1);
            result.BearingOk = result.PressureKpa <= result.DesignResistanceKpa;

            result.SettlementCm = SettlementCm(layers, result.PressureKpa, widthM, lengthM, depthM);
            result.SettlementOk = result.SettlementCm <= result.SettlementLimitCm;

            result.PileCapacityKn = Math.Round(PileCapacityKn(layers, pileDiameterM, pileLengthM), 1);
            result.PileOk = result.PileCapacityKn >= loadKn;

            var sb = new StringBuilder();
            sb.AppendLine("РАСЧЁТ ОСНОВАНИЯ И СВАИ");
            sb.AppendLine("СП 22.13330.2016 «Основания зданий и сооружений», СП 24.13330.2021 «Свайные фундаменты»");
            sb.AppendLine();
            sb.AppendLine($"Нагрузка N = {loadKn:N0} кН; подошва {widthM:F2} × {lengthM:F2} м; глубина заложения d = {depthM:F2} м");
            sb.AppendLine($"Площадь подошвы A = {area:F2} м²; давление σ = N/A = {result.PressureKpa:N1} кПа");
            sb.AppendLine();
            sb.AppendLine("1. Расчётное сопротивление грунта (формула 5.7 СП 22.13330.2016):");
            var baseLayer = LayerAtDepth(layers, depthM);
            var (nq, nc, ng) = BearingFactors(baseLayer.FrictionAngleDeg);
            sb.AppendLine($"   грунт под подошвой: {baseLayer.Name}, φ = {baseLayer.FrictionAngleDeg:F1}°, c = {baseLayer.CohesionKpa:F1} кПа");
            sb.AppendLine($"   коэффициенты: Nγ = {ng:F2}; Nq = {nq:F2}; Nc = {nc:F2}");
            sb.AppendLine($"   R = {result.DesignResistanceKpa:N1} кПа");
            sb.AppendLine($"   Проверка: σ = {result.PressureKpa:N1} кПа {(result.BearingOk ? "≤" : ">")} R = {result.DesignResistanceKpa:N1} кПа " +
                          (result.BearingOk ? "— выполнено" : "— НЕ ВЫПОЛНЕНО"));
            sb.AppendLine();
            sb.AppendLine("2. Осадка методом послойного суммирования (п. 5.6.31 СП 22.13330.2016):");
            sb.AppendLine($"   s = {result.SettlementCm:N2} см; предельная s_u = {result.SettlementLimitCm:N1} см " +
                          (result.SettlementOk ? "— выполнено" : "— НЕ ВЫПОЛНЕНО"));
            sb.AppendLine();
            sb.AppendLine("3. Несущая способность сваи (формула 7.8 СП 24.13330.2021):");
            sb.AppendLine($"   свая Ø {pileDiameterM:F2} м, длина {pileLengthM:F1} м");
            sb.AppendLine($"   Fd = {result.PileCapacityKn:N0} кН против нагрузки {loadKn:N0} кН " +
                          (result.PileOk ? "— достаточно" : "— НЕДОСТАТОЧНО, увеличить длину или количество свай"));
            sb.AppendLine();
            sb.AppendLine("ВНИМАНИЕ: коэффициенты γc1, γc2, R и f приняты по упрощённым зависимостям.");
            sb.AppendLine("Перед выпуском документации значения сверить с таблицами 5.2–5.5 и 7.2–7.3 СП.");

            result.Report = sb.ToString();
            return result;
        }

        private static SoilLayer LayerAtDepth(IReadOnlyList<SoilLayer> layers, double depthM)
        {
            double z = 0;
            foreach (var l in layers)
            {
                z += Math.Max(0.1, l.ThicknessM);
                if (depthM <= z) return l;
            }
            return layers[layers.Count - 1];
        }

        private static double SumWeight(IReadOnlyList<SoilLayer> layers, double depthM)
        {
            double z = 0, sum = 0;
            foreach (var l in layers)
            {
                double h = Math.Max(0.1, l.ThicknessM);
                if (z >= depthM) break;
                double take = Math.Min(h, depthM - z);
                sum += l.UnitWeightKnM3 * take;
                z += take;
            }
            return sum;
        }
    }
}
