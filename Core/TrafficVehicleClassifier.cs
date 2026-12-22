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
    Other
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
        if (refinedClassId is >= 0 and <= 6) return (TrafficVehicleCategory)refinedClassId.Value;
        return detectorLabel?.Trim().ToLowerInvariant() switch
        {
            "car" or "passenger_car" => TrafficVehicleCategory.PassengerCar,
            "bus" => TrafficVehicleCategory.Bus,
            "truck" or "lorry" => TrafficVehicleCategory.Other,
            "motorcycle" or "motorbike" => TrafficVehicleCategory.Other,
            "van" or "minibus" or "light_truck" => TrafficVehicleCategory.LightTruckOrMinibus,
            _ => TrafficVehicleCategory.Other
        };
    }

    public static TrafficVehicleClassification Classify(
        TrafficVehicleCategory category, double categoryConfidence, TrafficAxleEvidence axle,
        double minimumCategoryConfidence = 0.60, double minimumAxleConfidence = 0.75)
    {
        if (!double.IsFinite(categoryConfidence) || !double.IsFinite(axle.Confidence) ||
            minimumCategoryConfidence < 0 || minimumCategoryConfidence > 1 ||
            minimumAxleConfidence < 0 || minimumAxleConfidence > 1)
            throw new ArgumentOutOfRangeException(nameof(categoryConfidence));

        bool review = axle.WheelsOccluded || !axle.VehicleFullyVisible ||
            axle.Confidence < minimumAxleConfidence || categoryConfidence < minimumCategoryConfidence ||
            axle.EstimatedAxleCount < 2 || axle.EstimatedAxleCount > 12;
        string reason = axle.WheelsOccluded ? "WHEELS_OCCLUDED" :
            !axle.VehicleFullyVisible ? "VEHICLE_PARTIALLY_VISIBLE" :
            axle.Confidence < minimumAxleConfidence ? "LOW_AXLE_CONFIDENCE" :
            categoryConfidence < minimumCategoryConfidence ? "LOW_CATEGORY_CONFIDENCE" :
            axle.EstimatedAxleCount < 2 || axle.EstimatedAxleCount > 12 ? "AXLE_COUNT_OUT_OF_RANGE" : string.Empty;
        int? axleCount = review ? null : axle.EstimatedAxleCount;
        return new TrafficVehicleClassification(category, axleCount,
            review ? TrafficAxleReviewStatus.NeedsReview : TrafficAxleReviewStatus.Confirmed,
            categoryConfidence, axle.Confidence, reason);
    }
}
