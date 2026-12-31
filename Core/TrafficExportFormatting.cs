using System;
using System.Globalization;
using ClosedXML.Excel;

namespace ExpertNormCAD.Core;

/// <summary>Locale-safe CSV formatting and explicit numeric XLSX cell writing for traffic reports.</summary>
public static class TrafficExportFormatting
{
    private static readonly CultureInfo RussianCulture = CultureInfo.GetCultureInfo("ru-RU");

    public static string FormatCsvNumber(double value)
    {
        if (!double.IsFinite(value))
            throw new ArgumentOutOfRangeException(nameof(value), "CSV numeric values must be finite.");
        return value.ToString("0.###", RussianCulture);
    }

    public static void SetXlsxNumber(IXLCell cell, double value)
    {
        ArgumentNullException.ThrowIfNull(cell);
        if (!double.IsFinite(value))
            throw new ArgumentOutOfRangeException(nameof(value), "XLSX numeric values must be finite.");

        cell.Value = value;
        cell.Style.NumberFormat.Format = "0.###";
    }

    public static void SetXlsxValue(IXLCell cell, object? value)
    {
        ArgumentNullException.ThrowIfNull(cell);
        switch (value)
        {
            case double number:
                SetXlsxNumber(cell, number);
                break;
            case float number:
                SetXlsxNumber(cell, number);
                break;
            case decimal number:
                SetXlsxNumber(cell, (double)number);
                break;
            case int number:
                cell.Value = number;
                cell.Style.NumberFormat.Format = "0";
                break;
            case long number:
                cell.Value = number;
                cell.Style.NumberFormat.Format = "0";
                break;
            default:
                cell.Value = XLCellValue.FromObject(value);
                break;
        }
    }
}
