using System;

namespace ExpertNormCAD.Core
{
    public enum PointAccuracyBand
    {
        Unknown = 0,
        Green = 1,
        Yellow = 2,
        Red = 3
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
            PointAccuracyBand.Green => "Зелёная",
            PointAccuracyBand.Yellow => "Жёлтая",
            PointAccuracyBand.Red => "Красная",
            _ => "Точность неизвестна"
        };
    }

    /// <summary>
    /// Evaluates controller-reported point uncertainty without inventing missing values.
    /// Input accuracy values are metres; configurable thresholds are centimetres.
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
            var plan = Classify(planAccuracyM, settings.PlanGreenMaxCm, settings.PlanYellowMaxCm);
            var height = Classify(heightAccuracyM, settings.HeightGreenMaxCm, settings.HeightYellowMaxCm);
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

        public static PointAccuracyBand Classify(
            double? accuracyM, double greenMaxCm, double yellowMaxCm)
        {
            if (!accuracyM.HasValue || !double.IsFinite(accuracyM.Value) || accuracyM.Value < 0 ||
                !double.IsFinite(greenMaxCm) || !double.IsFinite(yellowMaxCm) ||
                greenMaxCm < 0 || yellowMaxCm < greenMaxCm)
                return PointAccuracyBand.Unknown;

            double cm = accuracyM.Value * 100.0;
            if (cm <= greenMaxCm) return PointAccuracyBand.Green;
            if (cm <= yellowMaxCm) return PointAccuracyBand.Yellow;
            return PointAccuracyBand.Red;
        }

        private static void ValidateThresholds(SpatialPointQualitySettings settings)
        {
            if (!double.IsFinite(settings.PlanGreenMaxCm) || !double.IsFinite(settings.PlanYellowMaxCm) ||
                !double.IsFinite(settings.HeightGreenMaxCm) || !double.IsFinite(settings.HeightYellowMaxCm) ||
                settings.PlanGreenMaxCm < 0 || settings.PlanYellowMaxCm < settings.PlanGreenMaxCm ||
                settings.HeightGreenMaxCm < 0 || settings.HeightYellowMaxCm < settings.HeightGreenMaxCm)
                throw new ArgumentOutOfRangeException(nameof(settings), "Точностные пороги должны быть конечными, неотрицательными, а жёлтый порог не меньше зелёного.");
        }
    }
}
