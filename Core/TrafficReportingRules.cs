using System;
using System.Globalization;
using ClosedXML.Excel;

namespace ExpertNormCAD.Core;

public static class TrafficReportingRules
{
    public const double DefaultPeakHourShare = 0.09;
    public const double DefaultNormativeAxleLoadKn = 115.0;

    /// <summary>Formats decimal values for semicolon-delimited CSV consumed by ru-RU Excel/WPS.</summary>
    public static string FormatCsvNumber(double value)
    {
        if (!double.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value));
        return value.ToString("0.###", CultureInfo.GetCultureInfo("ru-RU"));
    }

    /// <summary>Writes a real numeric XLSX cell and applies a locale-aware decimal display format.</summary>
    public static void SetXlsxNumber(IXLCell cell, double value)
    {
        ArgumentNullException.ThrowIfNull(cell);
        if (!double.IsFinite(value)) throw new ArgumentOutOfRangeException(nameof(value));
        cell.Value = value;
        cell.Style.NumberFormat.Format = "0.###";
    }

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
        TrafficVehicleCategory.PassengerCar => "Легковой автомобиль",
        TrafficVehicleCategory.LightTruckOrMinibus => "Лёгкий грузовой автомобиль до 3,5 т / микроавтобус",
        TrafficVehicleCategory.Bus => "Автобус",
        TrafficVehicleCategory.TwoAxleHeavyTruck => "Средний грузовой автомобиль, 2 оси",
        TrafficVehicleCategory.ThreeOrFourAxleTruck => "Тяжёлый грузовой автомобиль, 3–4 оси",
        TrafficVehicleCategory.FivePlusAxleRoadTrain => "Автопоезд / тягач, 5+ осей",
        TrafficVehicleCategory.Motorcycle => "Мотоцикл",
        _ => "Прочие ТС"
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
