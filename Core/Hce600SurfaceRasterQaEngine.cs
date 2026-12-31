using ExpertNormCAD.Engines;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace ExpertNormCAD.Core;

/// <summary>
/// Read-only structural QA for ESRI ASCII DSM/DTM rasters.
/// It deliberately does not certify vertical accuracy or infer a vertical datum.
/// </summary>
public static class Hce600SurfaceRasterQaEngine
{
    public const string AlgorithmVersion = "hce600-surface-raster-qa-v1";

    public sealed record RasterQaResult(
        string Product,
        string Status,
        string StructuralStatus,
        string VerticalValidationStatus,
        string SourcePath,
        string ReportPath,
        int Columns,
        int Rows,
        double CellSize,
        double XMin,
        double YMin,
        double XMax,
        double YMax,
        long TotalCells,
        long ValidCells,
        long NoDataCells,
        long NonFiniteCells,
        double ValidPercent,
        double NoDataPercent,
        double? MinZ,
        double? P05Z,
        double? MedianZ,
        double? MeanZ,
        double? P95Z,
        double? MaxZ,
        int ValidComponents8,
        int LargestValidComponentCells,
        int NoDataComponents8,
        int LargestNoDataComponentCells,
        string[] Warnings);

    public static RasterQaResult Audit(string rasterPath, string product, string? reportPath = null)
    {
        if (string.IsNullOrWhiteSpace(rasterPath)) throw new ArgumentException("Raster path is required.", nameof(rasterPath));
        if (string.IsNullOrWhiteSpace(product)) throw new ArgumentException("Product name is required.", nameof(product));

        string source = Path.GetFullPath(rasterPath);
        if (!File.Exists(source)) throw new FileNotFoundException("Surface raster not found.", source);
        string report = Path.GetFullPath(reportPath ?? source + ".qa.json");
        if (string.Equals(source, report, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("QA report must never overwrite its source raster.");

        SurfaceRaster raster = SurfaceRaster.ReadEsriAscii(source);
        ValidateNoTrailingRows(source, raster.Rows);

        int rows = raster.Rows, columns = raster.Columns;
        int length = checked(rows * columns);
        var validMask = new bool[length];
        var noDataMask = new bool[length];
        var heights = new List<double>(Math.Min(length, 2_000_000));
        long valid = 0, noData = 0, nonFinite = 0;
        double min = double.PositiveInfinity, max = double.NegativeInfinity, sum = 0;

        for (int r = 0; r < rows; r++)
        for (int c = 0; c < columns; c++)
        {
            double z = raster.Values[r, c];
            int i = r * columns + c;
            if (!double.IsFinite(z))
            {
                noData++;
                nonFinite++;
                noDataMask[i] = true;
                continue;
            }
            if (z == raster.NoDataValue)
            {
                noData++;
                noDataMask[i] = true;
                continue;
            }

            valid++;
            validMask[i] = true;
            heights.Add(z);
            sum += z;
            if (z < min) min = z;
            if (z > max) max = z;
        }

        long total = length;
        double validPercent = total > 0 ? valid * 100.0 / total : 0;
        double noDataPercent = total > 0 ? noData * 100.0 / total : 100;
        int validComponents = CountComponents(validMask, columns, rows, out int largestValid);
        int noDataComponents = CountComponents(noDataMask, columns, rows, out int largestNoData);

        double p05 = double.NaN, median = double.NaN, p95 = double.NaN, mean = double.NaN;
        if (heights.Count > 0)
        {
            heights.Sort();
            p05 = PercentileSorted(heights, 0.05);
            median = PercentileSorted(heights, 0.50);
            p95 = PercentileSorted(heights, 0.95);
            mean = sum / heights.Count;
        }

        var warnings = new List<string>();
        string structural;
        if (valid == 0)
        {
            structural = "FAIL";
            warnings.Add("Растр не содержит ни одной конечной ячейки высоты.");
        }
        else
        {
            structural = "PASS";
            if (noData > 0)
            {
                structural = "WARN";
                warnings.Add("Есть NoData/нечисловые ячейки; распределение пустот приведено в метриках.");
            }
            if (validComponents > 1)
            {
                structural = "WARN";
                warnings.Add("Заполненная поверхность состоит из нескольких 8-связных компонентов.");
            }
            if (nonFinite > 0)
                warnings.Add("Встречены NaN/Infinity; они учтены как NoData, отдельно посчитаны.");
        }

        warnings.Add("Вертикальная точность не подтверждена независимыми контрольными точками.");
        warnings.Add("Система координат и вертикальный датум не выводятся из ASC-заголовка; шаг указан в единицах исходных координат.");
        if (product.Contains("DTM", StringComparison.OrdinalIgnoreCase))
            warnings.Add("DTM candidate/estimate остаётся предварительным продуктом и не сертифицируется этим структурным QA.");

        string overall = structural == "FAIL" ? "FAIL" : "WARN";
        string[] warningArray = warnings.ToArray();
        var result = new RasterQaResult(
            product, overall, structural, "NOT_INDEPENDENTLY_VALIDATED",
            source, report, columns, rows, raster.CellSize,
            raster.XllCorner, raster.YllCorner,
            raster.XllCorner + columns * raster.CellSize,
            raster.YllCorner + rows * raster.CellSize,
            total, valid, noData, nonFinite, validPercent, noDataPercent,
            valid > 0 ? min : null, valid > 0 ? p05 : null,
            valid > 0 ? median : null, valid > 0 ? mean : null,
            valid > 0 ? p95 : null, valid > 0 ? max : null,
            validComponents, largestValid, noDataComponents, largestNoData,
            warningArray);

        Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        File.WriteAllText(report, JsonSerializer.Serialize(new
        {
            algorithm = AlgorithmVersion,
            result,
            interpretation = new
            {
                verticalAccuracy = "NOT_INDEPENDENTLY_VALIDATED",
                slopeAndRoughness = "NOT_COMPUTED: coordinate units and vertical reference are not established by this raster alone.",
                sourceMutation = false
            }
        }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

        return result;
    }

    private static void ValidateNoTrailingRows(string path, int rows)
    {
        using var reader = new StreamReader(path);
        for (int i = 0; i < 6 + rows; i++)
            if (reader.ReadLine() == null)
                throw new InvalidDataException("ESRI ASCII raster is truncated.");
        while (reader.ReadLine() is { } line)
            if (!string.IsNullOrWhiteSpace(line))
                throw new InvalidDataException("ESRI ASCII raster contains unexpected trailing rows/data.");
    }

    private static int CountComponents(bool[] mask, int columns, int rows, out int largest)
    {
        int length = mask.Length;
        var visited = new bool[length];
        var queue = new int[length];
        int components = 0;
        largest = 0;

        for (int start = 0; start < length; start++)
        {
            if (!mask[start] || visited[start]) continue;
            components++;
            int head = 0, tail = 0;
            queue[tail++] = start;
            visited[start] = true;

            while (head < tail)
            {
                int current = queue[head++];
                int r = current / columns, c = current % columns;
                for (int dr = -1; dr <= 1; dr++)
                for (int dc = -1; dc <= 1; dc++)
                {
                    if (dr == 0 && dc == 0) continue;
                    int rr = r + dr, cc = c + dc;
                    if (rr < 0 || rr >= rows || cc < 0 || cc >= columns) continue;
                    int next = rr * columns + cc;
                    if (!mask[next] || visited[next]) continue;
                    visited[next] = true;
                    queue[tail++] = next;
                }
            }
            if (tail > largest) largest = tail;
        }
        return components;
    }

    private static double PercentileSorted(IReadOnlyList<double> sorted, double percentile)
    {
        if (sorted.Count == 0) return double.NaN;
        double index = (sorted.Count - 1) * percentile;
        int lower = (int)Math.Floor(index);
        int upper = (int)Math.Ceiling(index);
        if (lower == upper) return sorted[lower];
        double fraction = index - lower;
        return sorted[lower] * (1 - fraction) + sorted[upper] * fraction;
    }
}
