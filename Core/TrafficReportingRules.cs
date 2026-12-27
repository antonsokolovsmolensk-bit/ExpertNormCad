using System;

namespace ExpertNormCAD.Core;

public static class TrafficReportingRules
{
    public const double DefaultPeakHourShare = 0.09;
    public const double DefaultNormativeAxleLoadKn = 115.0;

    public static double GetEquivalentFactor(TrafficVehicleCategory category) => category switch
    {
        TrafficVehicleCategory.PassengerCar => 1.0,
        TrafficVehicleCategory.LightTruckOrMinibus => 1.5,
        TrafficVehicleCategory.TwoAxleHeavyTruck => 2.0,
        TrafficVehicleCategory.ThreeOrFourAxleTruck => 2.5,
        TrafficVehicleCategory.FivePlusAxleRoadTrain => 3.5,
        TrafficVehicleCategory.Bus => 2.5,
        TrafficVehicleCategory.Motorcycle => 0.5,
        _ => 1.0
    };

    public static string GetCategoryDisplayName(TrafficVehicleCategory category) => category switch
    {
        TrafficVehicleCategory.PassengerCar or TrafficVehicleCategory.LightTruckOrMinibus => "Легковой",
        TrafficVehicleCategory.Bus => "Автобус",
        TrafficVehicleCategory.TwoAxleHeavyTruck or TrafficVehicleCategory.ThreeOrFourAxleTruck or
            TrafficVehicleCategory.FivePlusAxleRoadTrain => "Грузовой",
        TrafficVehicleCategory.Motorcycle => "Мотоцикл",
        _ => "Прочие"
    };

    public static string GetDirectionDisplayName(string direction) => direction switch
    {
        "FORWARD" => "Прямое",
        "REVERSE" => "Обратное",
        "BOTH" => "Оба направления",
        _ => direction
    };

    public static string GetReviewDisplayName(string status) => status switch
    {
        "NEEDS_REVIEW" => "Требует проверки",
        "CONFIRMED" => "Подтверждено",
        _ => status
    };

    public static string GetAxleDisplayName(int? axleCount) => axleCount is null
        ? "Не определено" : axleCount.Value >= 5 ? "5+" : axleCount.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static double ToAverageDailyTraffic(double hourlyIntensity, double peakHourShare)
    {
        if (!double.IsFinite(hourlyIntensity) || hourlyIntensity < 0)
            throw new ArgumentOutOfRangeException(nameof(hourlyIntensity));
        if (!double.IsFinite(peakHourShare) || peakHourShare <= 0 || peakHourShare > 1)
            throw new ArgumentOutOfRangeException(nameof(peakHourShare));
        return hourlyIntensity / peakHourShare;
    }

    public static double ValidateNormativeAxleLoad(double value)
    {
        if (!double.IsFinite(value) || value <= 0 || value > 200)
            throw new ArgumentOutOfRangeException(nameof(value), "Нормативная нагрузка на ось должна быть в диапазоне 0–200 кН.");
        return value;
    }
}
