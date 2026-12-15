using ExpertNormCAD.Shared;
using System;
using System.IO;
using System.Linq;
using SkiaSharp;

namespace FrankenPlan
{
    public enum SatelliteMaskTool
    {
        None,
        Rectangle,
        Freehand
    }

    public sealed class SatelliteTileItem
    {
        public SKBitmap Bitmap { get; set; } = null!;
        public double MinX { get; set; }
        public double MinY { get; set; }
        public double MaxX { get; set; }
        public double MaxY { get; set; }
    }

    public sealed class SatelliteOverlayData : IDisposable
    {
        public SKBitmap? Bitmap { get; set; }
        public System.Collections.Generic.List<SatelliteTileItem> Tiles { get; set; } = new();
        public string SourceDescription { get; set; } = "";
        public bool HasGeoReference { get; set; }
        public bool OverviewOnly { get; set; } = true;
        public double WorldMinX { get; set; }
        public double WorldMinY { get; set; }
        public double WorldMaxX { get; set; }
        public double WorldMaxY { get; set; }
        public System.Collections.Generic.List<System.Collections.Generic.List<(double X, double Y)>> WorldMaskPolygons { get; set; } = new();
        public float Opacity { get; set; } = 0.82f;

        public void Dispose()
        {
            Bitmap?.Dispose();
            Bitmap = null;
            foreach (var tile in Tiles) tile.Bitmap?.Dispose();
            Tiles.Clear();
        }
    }

    /// <summary>
    /// Только приём и отображение геопривязанной подложки, уже загруженной основным приложением.
    /// Собственного выбора провайдера и сетевой загрузки спутника в ScanMergeCAD больше нет.
    /// </summary>
    public static class SatelliteOverlayEngine
    {
        public static SatelliteOverlayData LoadFromPackage(ScanMergeSatellitePackage package, string jobDirectory)
        {
            if (package == null || package.Tiles == null || package.Tiles.Count == 0)
                throw new InvalidDataException("В пакете ExpertNormCAD нет готовых спутниковых тайлов.");

            string root = Path.GetFullPath(jobDirectory) + Path.DirectorySeparatorChar;
            var overlay = new SatelliteOverlayData
            {
                HasGeoReference = true,
                OverviewOnly = true,
                SourceDescription = string.IsNullOrWhiteSpace(package.SourceDescription)
                    ? $"Подложка из ExpertNormCAD ({package.Provider}, z={package.Zoom})"
                    : package.SourceDescription
            };

            try
            {
                foreach (var item in package.Tiles)
                {
                    string relative = (item.RelativePath ?? string.Empty)
                        .Replace('/', Path.DirectorySeparatorChar);
                    string fullPath = Path.GetFullPath(Path.Combine(jobDirectory, relative));
                    if (!fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Путь к тайлу выходит за пределы пакета ScanMergeCAD.");

                    if (!File.Exists(fullPath))
                        continue;

                    var bitmap = SKBitmap.Decode(fullPath);
                    if (bitmap == null)
                        continue;

                    overlay.Tiles.Add(new SatelliteTileItem
                    {
                        Bitmap = bitmap,
                        MinX = item.MinX,
                        MinY = item.MinY,
                        MaxX = item.MaxX,
                        MaxY = item.MaxY
                    });
                }

                if (overlay.Tiles.Count == 0)
                    throw new InvalidDataException("Не удалось прочитать спутниковые изображения из пакета.");

                overlay.WorldMinX = overlay.Tiles.Min(t => t.MinX);
                overlay.WorldMinY = overlay.Tiles.Min(t => t.MinY);
                overlay.WorldMaxX = overlay.Tiles.Max(t => t.MaxX);
                overlay.WorldMaxY = overlay.Tiles.Max(t => t.MaxY);
                return overlay;
            }
            catch
            {
                overlay.Dispose();
                throw;
            }
        }

        public static void DrawSatelliteUnderlay(
            SKCanvas canvas,
            SatelliteOverlayData? satellite,
            Func<double, float> toX,
            Func<double, float> toY)
        {
            if (satellite == null || (satellite.Bitmap == null && satellite.Tiles.Count == 0)) return;
            canvas.Save();
            if (satellite.WorldMaskPolygons.Count > 0)
            {
                using var clipPath = new SKPath { FillType = SKPathFillType.Winding };
                foreach (var polygon in satellite.WorldMaskPolygons)
                {
                    if (polygon.Count < 3) continue;
                    var first = polygon.First();
                    clipPath.MoveTo(toX(first.X), toY(first.Y));
                    foreach (var point in polygon.Skip(1))
                        clipPath.LineTo(toX(point.X), toY(point.Y));
                    clipPath.Close();
                }
                canvas.ClipPath(clipPath, SKClipOperation.Intersect, true);
            }

            using var paint = new SKPaint
            {
                Color = new SKColor(255, 255, 255, (byte)Math.Clamp(satellite.Opacity * 255, 20, 255)),
                IsAntialias = true
            };

            if (satellite.Tiles.Count > 0)
            {
                var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
                foreach (var tile in satellite.Tiles)
                {
                    if (tile.Bitmap == null) continue;
                    float left = toX(tile.MinX) - 0.8f;
                    float top = toY(tile.MaxY) - 0.8f;
                    float right = toX(tile.MaxX) + 0.8f;
                    float bottom = toY(tile.MinY) + 0.8f;
                    if (right <= left || bottom <= top) continue;
                    using var image = SKImage.FromBitmap(tile.Bitmap);
                    canvas.DrawImage(image, new SKRect(left, top, right, bottom), sampling, paint);
                }
            }
            else if (satellite.Bitmap != null)
            {
                float left = toX(satellite.WorldMinX);
                float top = toY(satellite.WorldMaxY);
                float right = toX(satellite.WorldMaxX);
                float bottom = toY(satellite.WorldMinY);
                canvas.DrawBitmap(satellite.Bitmap, new SKRect(left, top, right, bottom), paint);
            }
            canvas.Restore();
        }
    }
}
