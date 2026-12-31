using System;

namespace ExpertNormCAD.Core;

public enum TrafficVehicleCategory
{
    PassengerCar,
    LightTruckOrMinibus,
    Bus,
    TwoAxleHeavyTruck,
    ThreeOrFourAxleTruck,
    FivePlusAxleRoadTrain,
    Other,
    Motorcycle
}

public enum TrafficAxleReviewStatus { Confirmed, NeedsReview }

public sealed record TrafficVehicleClassification(
    TrafficVehicleCategory Category,
    int? AxleCount,
    TrafficAxleReviewStatus AxleStatus,
    double CategoryConfidence,
    double AxleConfidence,
    string ReviewReason);

public sealed record TrafficAxleEvidence(
    int EstimatedAxleCount,
    double Confidence,
    bool WheelsOccluded,
    bool VehicleFullyVisible);

/// <summary>Conservative mapping layer. Uncertain axle evidence is never converted into a guessed count.</summary>
public static class TrafficVehicleClassifier
{
    public static TrafficVehicleCategory MapCategory(string detectorLabel, int? refinedClassId = null)
    {
        if (refinedClassId is >= 0 and <= 7) return (TrafficVehicleCategory)refinedClassId.Value;
        return detectorLabel?.Trim().ToLowerInvariant() switch
        {
            "car" or "passenger_car" => TrafficVehicleCategory.PassengerCar,
            "bus" => TrafficVehicleCategory.Bus,
            "truck" or "lorry" => TrafficVehicleCategory.TwoAxleHeavyTruck,
            "motorcycle" or "motorbike" => TrafficVehicleCategory.Motorcycle,
            "van" or "minivan" or "minibus" or "light_truck" => TrafficVehicleCategory.PassengerCar,
            _ => TrafficVehicleCategory.Other
        };
    }

    /// <summary>Demotes only low-confidence compact truck detections to passenger cars.</summary>
    public static TrafficVehicleCategory RefineDetectorCategory(
        string detectorLabel, double confidence, TrafficBoundingBox box, int frameWidth, int frameHeight)
    {
        if (!string.Equals(detectorLabel, "truck", StringComparison.OrdinalIgnoreCase) ||
            !double.IsFinite(confidence) || confidence >= 0.70 || !box.IsValid ||
            frameWidth <= 0 || frameHeight <= 0)
            return MapCategory(detectorLabel);

        double aspect = box.Width / Math.Max(1.0, box.Height);
        double relativeWidth = box.Width / frameWidth;
        double relativeHeight = box.Height / frameHeight;
        bool compactPassengerProfile = aspect <= 2.35 && relativeWidth <= 0.32 && relativeHeight <= 0.24;
        return compactPassengerProfile
            ? TrafficVehicleCategory.PassengerCar
            : TrafficVehicleCategory.TwoAxleHeavyTruck;
    }

    public static TrafficVehicleCategory MapTruckCategory(int? axleCount) => axleCount switch
    {
        >= 5 => TrafficVehicleCategory.FivePlusAxleRoadTrain,
        >= 3 => TrafficVehicleCategory.ThreeOrFourAxleTruck,
        _ => TrafficVehicleCategory.TwoAxleHeavyTruck
    };

    public static TrafficVehicleClassification Classify(
        TrafficVehicleCategory category, double categoryConfidence, TrafficAxleEvidence axle,
        double minimumCategoryConfidence = 0.60, double minimumAxleConfidence = 0.75)
    {
        if (!double.IsFinite(categoryConfidence) || !double.IsFinite(axle.Confidence) ||
            minimumCategoryConfidence < 0 || minimumCategoryConfidence > 1 ||
            minimumAxleConfidence < 0 || minimumAxleConfidence > 1)
            throw new ArgumentOutOfRangeException(nameof(categoryConfidence));

        bool defaultTwoAxles = category is TrafficVehicleCategory.PassengerCar or TrafficVehicleCategory.Motorcycle;
        bool axleReviewApplies = category is TrafficVehicleCategory.LightTruckOrMinibus or
            TrafficVehicleCategory.Bus or TrafficVehicleCategory.TwoAxleHeavyTruck or
            TrafficVehicleCategory.ThreeOrFourAxleTruck or TrafficVehicleCategory.FivePlusAxleRoadTrain;
        bool lowCategoryConfidence = categoryConfidence < minimumCategoryConfidence;
        // Wheel-arch Hough candidates are only a rough visual hint, not a dependable axle count.
        // Trucks, road trains, minibuses and buses therefore always require human confirmation.
        bool review = axleReviewApplies;
        bool axleCountOutOfRange = !defaultTwoAxles && (axle.EstimatedAxleCount is < 2 or > 6);
        string reason = !review ? (axleCountOutOfRange ? "AXLE_COUNT_OUT_OF_RANGE" : string.Empty) :
            lowCategoryConfidence ? "LOW_CATEGORY_CONFIDENCE" :
            axle.WheelsOccluded ? "WHEELS_OCCLUDED" :
            !axle.VehicleFullyVisible ? "VEHICLE_PARTIALLY_VISIBLE" :
            axle.Confidence < minimumAxleConfidence ? "LOW_AXLE_CONFIDENCE" :
            axleCountOutOfRange ? "AXLE_COUNT_OUT_OF_RANGE" :
            "MANUAL_AXLE_CONFIRMATION_REQUIRED";
        int? axleCount = defaultTwoAxles ? 2 : review || axleCountOutOfRange
            ? null : Math.Clamp(axle.EstimatedAxleCount, 2, 6);
        return new TrafficVehicleClassification(category, axleCount,
            review ? TrafficAxleReviewStatus.NeedsReview : TrafficAxleReviewStatus.Confirmed,
            categoryConfidence, axle.Confidence, reason);
    }
}
