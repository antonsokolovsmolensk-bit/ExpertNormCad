using System;

namespace ExpertNormCAD.Core
{
    public enum PointAccuracyBand
    {
        Unknown = 0,
        Green = 1,
        Yellow = 2,
        Blue = 3,
        Red = 4
    }

    public sealed class SpatialPointAccuracyAssessment
    {
        public PointAccuracyBand PlanBand { get; init; }
        public PointAccuracyBand HeightBand { get; init; }
        public PointAccuracyBand OverallBand { get; init; }
        public string PlanLabel => Label(PlanBand);
        public string HeightLabel => Label(HeightBand);
        public string OverallLabel => Label(OverallBand);

        private static string Label(PointAccuracyBand band) => band switch
        {
            PointAccuracyBand.Green => "Норма",
            PointAccuracyBand.Yellow => "Жёлтая зона",
            PointAccuracyBand.Blue => "Синяя зона",
            PointAccuracyBand.Red => "Красная зона",
            _ => "Нет данных"
        };
    }

    /// <summary>
    /// Classifies controller-reported uncertainty. Inputs are metres; profile thresholds are centimetres.
    /// Missing or invalid values stay Unknown and are never treated as normal.
    /// </summary>
    public static class SpatialPointAccuracyEngine
    {
        public static SpatialPointAccuracyAssessment Assess(
            double? planAccuracyM,
            double? heightAccuracyM,
            SpatialPointQualitySettings? settings = null)
        {
            settings ??= new SpatialPointQualitySettings();
            ValidateThresholds(settings);
            var plan = ClassifyPlanAccuracy(planAccuracyM, settings);
            var height = ClassifyHeightAccuracy(heightAccuracyM, settings);
            var overall = plan == PointAccuracyBand.Red || height == PointAccuracyBand.Red
                ? PointAccuracyBand.Red
                : plan == PointAccuracyBand.Unknown || height == PointAccuracyBand.Unknown
                    ? PointAccuracyBand.Unknown
                    : (PointAccuracyBand)Math.Max((int)plan, (int)height);
            return new SpatialPointAccuracyAssessment
            {
                PlanBand = plan,
                HeightBand = height,
                OverallBand = overall
            };
        }

        // HRMS: [0,4) normal; [4,6) yellow; [6,8] blue; >8 red.
        public static PointAccuracyBand ClassifyPlanAccuracy(double? accuracyM, SpatialPointQualitySettings? settings = null)
        {
            settings ??= new SpatialPointQualitySettings();
            ValidateThresholds(settings);
            return ClassifyCore(accuracyM, settings.PlanGreenMaxCm, settings.PlanYellowMaxCm,
                settings.PlanBlueMaxCm, redAtBlueThreshold: false);
        }

        // VRMS: [0,4) normal; [4,6) yellow; [6,10) blue; >=10 red.
        public static PointAccuracyBand ClassifyHeightAccuracy(double? accuracyM, SpatialPointQualitySettings? settings = null)
        {
            settings ??= new SpatialPointQualitySettings();
            ValidateThresholds(settings);
            return ClassifyCore(accuracyM, settings.HeightGreenMaxCm, settings.HeightYellowMaxCm,
                settings.HeightBlueMaxCm, redAtBlueThreshold: true);
        }

        private static PointAccuracyBand ClassifyCore(
            double? accuracyM, double greenBoundaryCm, double yellowBoundaryCm,
            double blueBoundaryCm, bool redAtBlueThreshold)
        {
            if (!accuracyM.HasValue || !double.IsFinite(accuracyM.Value) || accuracyM.Value < 0)
                return PointAccuracyBand.Unknown;

            double cm = accuracyM.Value * 100.0;
            if (!double.IsFinite(cm)) return PointAccuracyBand.Unknown;
            if (cm < greenBoundaryCm) return PointAccuracyBand.Green;
            if (cm < yellowBoundaryCm) return PointAccuracyBand.Yellow;
            if (redAtBlueThreshold ? cm < blueBoundaryCm : cm <= blueBoundaryCm)
                return PointAccuracyBand.Blue;
            return PointAccuracyBand.Red;
        }

        // Legacy generic classifier retains inclusive upper bounds for existing callers.
        public static PointAccuracyBand Classify(
            double? accuracyM, double greenMaxCm, double yellowMaxCm, double blueMaxCm)
        {
            if (!ValidThresholds(greenMaxCm, yellowMaxCm, blueMaxCm))
                return PointAccuracyBand.Unknown;
            if (!accuracyM.HasValue || !double.IsFinite(accuracyM.Value) || accuracyM.Value < 0)
                return PointAccuracyBand.Unknown;
            double cm = accuracyM.Value * 100.0;
            if (!double.IsFinite(cm)) return PointAccuracyBand.Unknown;
            if (cm <= greenMaxCm) return PointAccuracyBand.Green;
            if (cm <= yellowMaxCm) return PointAccuracyBand.Yellow;
            if (cm <= blueMaxCm) return PointAccuracyBand.Blue;
            return PointAccuracyBand.Red;
        }

        public static PointAccuracyBand Classify(double? accuracyM, double greenMaxCm, double yellowMaxCm) =>
            Classify(accuracyM, greenMaxCm, yellowMaxCm, yellowMaxCm);

        private static bool ValidThresholds(double green, double yellow, double blue) =>
            double.IsFinite(green) && double.IsFinite(yellow) && double.IsFinite(blue) &&
            green >= 0 && yellow >= green && blue >= yellow;

        private static void ValidateThresholds(SpatialPointQualitySettings settings)
        {
            if (!ValidThresholds(settings.PlanGreenMaxCm, settings.PlanYellowMaxCm, settings.PlanBlueMaxCm) ||
                !ValidThresholds(settings.HeightGreenMaxCm, settings.HeightYellowMaxCm, settings.HeightBlueMaxCm))
                throw new ArgumentOutOfRangeException(nameof(settings),
                    "Точностные пороги должны быть конечными, неотрицательными и неубывающими.");
        }
    }
}
