using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Downloads a fixed maximum-zoom tile mosaic for a selected CAD rectangle.
    /// The result is independent of the current canvas zoom and never uses a screen capture.
    /// </summary>
    public static class SatellitePixelEvidenceEngine
    {
        public sealed record MosaicResult(
            SKBitmap Bitmap, double MinE, double MinN, double MaxE, double MaxN,
            int RequestedZoom, int LowestUsedZoom, int LoadedTiles, int MissingTiles);

        public sealed record ColorGroup(SKColor Color, int Pixels, double Percent);

        public sealed record PixelMapResult(SKBitmap Bitmap, IReadOnlyList<ColorGroup> Groups);

        public static async Task<MosaicResult?> DownloadMaximumResolutionMosaicAsync(
            double minE, double minN, double maxE, double maxN, int requestedZoom = 23)
        {
            if (maxE <= minE || maxN <= minN) return null;
            var provider = GeoAndRasterEngine.CurrentProvider;
            var corners = new[]
            {
                GeoAndRasterEngine.Msk25ToWgs84(minE, minN),
                GeoAndRasterEngine.Msk25ToWgs84(minE, maxN),
                GeoAndRasterEngine.Msk25ToWgs84(maxE, minN),
                GeoAndRasterEngine.Msk25ToWgs84(maxE, maxN)
            };
            if (corners.Any(p => double.IsNaN(p.Lat) || double.IsNaN(p.Lon) || Math.Abs(p.Lat) > 85))
                return null;

            var tileCorners = corners.Select(p => GeoAndRasterEngine.LatLonToTile(p.Lat, p.Lon, requestedZoom)).ToList();
            int x0 = Math.Max(0, (int)Math.Floor(tileCorners.Min(p => p.TileX)));
            int x1 = Math.Min((1 << requestedZoom) - 1, (int)Math.Floor(tileCorners.Max(p => p.TileX)));
            int y0 = Math.Max(0, (int)Math.Floor(tileCorners.Min(p => p.TileY)));
            int y1 = Math.Min((1 << requestedZoom) - 1, (int)Math.Floor(tileCorners.Max(p => p.TileY)));
            int columns = x1 - x0 + 1;
            int rows = y1 - y0 + 1;
            if (columns <= 0 || rows <= 0 || (long)columns * rows > 64)
                throw new InvalidOperationException($"Рамка требует {Math.Max(0, columns) * Math.Max(0, rows)} тайлов Z{requestedZoom}. Уменьшите рамку до 64 тайлов или меньше.");

            var children = new Dictionary<(int X, int Y), SKBitmap>();
            var unresolved = new HashSet<(int X, int Y)>();
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                    unresolved.Add((x, y));

            int lowestUsedZoom = requestedZoom;
            for (int z = requestedZoom; z >= 10 && unresolved.Count > 0; z--)
            {
                if (GeoAndRasterEngine.CurrentProvider != provider)
                    throw new InvalidOperationException("Источник спутника изменился во время скачивания. Повторите операцию.");
                int delta = requestedZoom - z;
                int divisor = 1 << delta;
                var parentKeys = unresolved
                    .Select(p => (X: p.X / divisor, Y: p.Y / divisor))
                    .Distinct().ToList();
                var loadedParents = new Dictionary<(int X, int Y), SKBitmap>();
                foreach (var key in parentKeys)
                {
                    var bmp = GeoAndRasterEngine.GetSatelliteTile(z, key.X, key.Y, () => { });
                    if (bmp == null) continue;
                    loadedParents[key] = bmp;
                }

                // GetSatelliteTile schedules downloads asynchronously. Poll only the
                // requested cache entries; no display zoom or canvas bitmap is involved.
                for (int attempt = 0; attempt < 48 && loadedParents.Count < parentKeys.Count; attempt++)
                {
                    await Task.Delay(250);
                    foreach (var key in parentKeys)
                    {
                        if (loadedParents.ContainsKey(key)) continue;
                        var bmp = GeoAndRasterEngine.GetSatelliteTile(z, key.X, key.Y, () => { });
                        if (bmp != null) loadedParents[key] = bmp;
                    }
                }

                foreach (var child in unresolved.ToList())
                {
                    var parentKey = (X: child.X / divisor, Y: child.Y / divisor);
                    if (!loadedParents.TryGetValue(parentKey, out var parent)) continue;
                    var childTile = new SKBitmap(256, 256);
                    using (var canvas = new SKCanvas(childTile))
                    {
                        if (delta == 0)
                            canvas.DrawBitmap(parent, new SKRect(0, 0, 256, 256));
                        else
                        {
                            int cropW = Math.Max(1, parent.Width / divisor);
                            int cropH = Math.Max(1, parent.Height / divisor);
                            int sx = (child.X % divisor) * cropW;
                            int sy = (child.Y % divisor) * cropH;
                            var src = new SKRect(
                                Math.Clamp(sx, 0, parent.Width - 1),
                                Math.Clamp(sy, 0, parent.Height - 1),
                                Math.Clamp(sx + cropW, 1, parent.Width),
                                Math.Clamp(sy + cropH, 1, parent.Height));
                            if (src.Width <= 0 || src.Height <= 0) { childTile.Dispose(); continue; }
                            canvas.DrawBitmap(parent, src, new SKRect(0, 0, 256, 256));
                        }
                    }
                    children[child] = childTile;
                    unresolved.Remove(child);
                    lowestUsedZoom = Math.Min(lowestUsedZoom, z);
                }
            }

            var mosaic = new SKBitmap(columns * 256, rows * 256);
            using (var canvas = new SKCanvas(mosaic))
            {
                canvas.Clear(new SKColor(20, 20, 20));
                foreach (var pair in children)
                {
                    int px = (pair.Key.X - x0) * 256;
                    int py = (pair.Key.Y - y0) * 256;
                    canvas.DrawBitmap(pair.Value, px, py);
                    pair.Value.Dispose();
                }
            }

            // Georeference the full tile rectangle, not the viewport screenshot.
            var nw = GeoAndRasterEngine.TileToLatLon(x0, y0, requestedZoom);
            var se = GeoAndRasterEngine.TileToLatLon(x1 + 1, y1 + 1, requestedZoom);
            var sw = GeoAndRasterEngine.TileToLatLon(x0, y1 + 1, requestedZoom);
            var ne = GeoAndRasterEngine.TileToLatLon(x1 + 1, y0, requestedZoom);
            var (shiftE, shiftN) = GeoAndRasterEngine.GetCurrentProviderShift();
            var world = new[]
            {
                GeoAndRasterEngine.Wgs84ToMsk25(nw.Lat, nw.Lon),
                GeoAndRasterEngine.Wgs84ToMsk25(se.Lat, se.Lon),
                GeoAndRasterEngine.Wgs84ToMsk25(sw.Lat, sw.Lon),
                GeoAndRasterEngine.Wgs84ToMsk25(ne.Lat, ne.Lon)
            };
            return new MosaicResult(
                mosaic,
                world.Min(p => p.CadX + shiftE), world.Min(p => p.CadY + shiftN),
                world.Max(p => p.CadX + shiftE), world.Max(p => p.CadY + shiftN),
                requestedZoom, lowestUsedZoom, children.Count, unresolved.Count);
        }

        /// <summary>
        /// Every source pixel remains one spatial sample. Colors are reduced to a small
        /// dominant palette; no contours, polygons, or CAD entities are generated here.
        /// </summary>
        public static PixelMapResult BuildDominantColorPointMap(SKBitmap source, int paletteSize = 8, double contrast = 1.12, double saturation = 0.88)
        {
            if (source == null || source.Width == 0 || source.Height == 0)
                throw new ArgumentException("Пустой растр.", nameof(source));

            paletteSize = Math.Clamp(paletteSize, 4, 24);
            contrast = Math.Clamp(contrast, 0.65, 1.8);
            saturation = Math.Clamp(saturation, 0.0, 1.5);

            // Тональная коррекция применяется только к аналитической копии.
            // Исходная мозаика и её пиксели никогда не изменяются.
            SKColor Adjust(SKColor c)
            {
                double gray = 0.299 * c.Red + 0.587 * c.Green + 0.114 * c.Blue;
                double r = gray + (c.Red - gray) * saturation;
                double g = gray + (c.Green - gray) * saturation;
                double b = gray + (c.Blue - gray) * saturation;
                r = (r - 127.5) * contrast + 127.5;
                g = (g - 127.5) * contrast + 127.5;
                b = (b - 127.5) * contrast + 127.5;
                return new SKColor(
                    (byte)Math.Clamp((int)Math.Round(r), 0, 255),
                    (byte)Math.Clamp((int)Math.Round(g), 0, 255),
                    (byte)Math.Clamp((int)Math.Round(b), 0, 255));
            }

            var histogram = new Dictionary<int, int>();
            for (int y = 0; y < source.Height; y++)
                for (int x = 0; x < source.Width; x++)
                {
                    var c = Adjust(source.GetPixel(x, y));
                    int key = ((c.Red >> 3) << 10) | ((c.Green >> 3) << 5) | (c.Blue >> 3);
                    histogram[key] = histogram.TryGetValue(key, out int n) ? n + 1 : 1;
                }

            var palette = histogram.OrderByDescending(p => p.Value).Take(paletteSize)
                .Select(p => new
                {
                    Color = new SKColor((byte)(((p.Key >> 10) & 31) * 255 / 31),
                                        (byte)(((p.Key >> 5) & 31) * 255 / 31),
                                        (byte)((p.Key & 31) * 255 / 31)),
                    Count = p.Value
                }).ToList();
            var result = new SKBitmap(source.Width, source.Height);
            var counts = new int[palette.Count];
            for (int y = 0; y < source.Height; y++)
                for (int x = 0; x < source.Width; x++)
                {
                    var c = Adjust(source.GetPixel(x, y));
                    int best = 0;
                    double bestDistance = double.MaxValue;
                    for (int i = 0; i < palette.Count; i++)
                    {
                        var p = palette[i].Color;
                        // Весовая дистанция подчёркивает яркостные различия,
                        // но сохраняет небольшую роль цветового тона.
                        double dr = c.Red - p.Red, dg = c.Green - p.Green, db = c.Blue - p.Blue;
                        double distance = 0.30 * dr * dr + 0.59 * dg * dg + 0.11 * db * db;
                        if (distance < bestDistance) { bestDistance = distance; best = i; }
                    }
                    result.SetPixel(x, y, palette[best].Color);
                    counts[best]++;
                }

            int total = source.Width * source.Height;
            var groups = palette.Select((p, i) => new ColorGroup(
                p.Color, counts[i], total == 0 ? 0 : counts[i] * 100.0 / total))
                .Where(g => g.Pixels > 0).OrderByDescending(g => g.Pixels).ToList();
            return new PixelMapResult(result, groups);
        }
    }

    /// <summary>Side-by-side visual inspection of the original mosaic and its pixel palette.</summary>
    public sealed class SatellitePixelMapWindow : Window
    {
        public SatellitePixelMapWindow(SKBitmap original, SKBitmap grouped, string summary, IReadOnlyList<SatellitePixelEvidenceEngine.ColorGroup> groups)
        {
            Title = "Спутник — пиксельная структура";
            Width = 1180;
            Height = 820;
            MinWidth = 760;
            MinHeight = 560;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new SolidColorBrush(Color.FromRgb(28, 31, 38));

            var root = new DockPanel { Margin = new Thickness(12) };
            var header = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 0, 0, 10) };
            header.Children.Add(new TextBlock
            {
                Text = summary,
                Foreground = Brushes.White,
                FontSize = 14,
                TextWrapping = TextWrapping.Wrap
            });
            header.Children.Add(new TextBlock
            {
                Text = "Каждый пиксель остаётся отдельной пространственной пробой. Цвета сведены к доминирующей палитре; контуры и CAD-объекты не создаются.",
                Foreground = Brushes.LightGray,
                FontSize = 12,
                Margin = new Thickness(0, 5, 0, 0),
                TextWrapping = TextWrapping.Wrap
            });
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);

            var columns = new Grid();
            columns.ColumnDefinitions.Add(new ColumnDefinition());
            columns.ColumnDefinitions.Add(new ColumnDefinition());
            var left = BuildImagePanel("Исходная мозаика", ToBitmapSource(original));
            var right = BuildImagePanel("Пиксельные цветовые группы", ToBitmapSource(grouped));
            Grid.SetColumn(left, 0);
            Grid.SetColumn(right, 1);
            columns.Children.Add(left);
            columns.Children.Add(right);
            DockPanel.SetDock(columns, Dock.Top);
            root.Children.Add(columns);

            var legend = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            foreach (var g in groups)
            {
                var item = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 12, 2) };
                item.Children.Add(new System.Windows.Shapes.Rectangle
                {
                    Width = 14, Height = 14, Fill = new SolidColorBrush(Color.FromRgb(g.Color.Red, g.Color.Green, g.Color.Blue)),
                    Margin = new Thickness(0, 0, 5, 0)
                });
                item.Children.Add(new TextBlock
                {
                    Text = $"{g.Percent:F1}% ({g.Pixels:N0} пикс.)",
                    Foreground = Brushes.White,
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center
                });
                legend.Children.Add(item);
            }
            DockPanel.SetDock(legend, Dock.Bottom);
            root.Children.Add(legend);
            Content = root;
        }

        private static Border BuildImagePanel(string title, BitmapSource source)
        {
            var stack = new StackPanel();
            stack.Children.Add(new TextBlock { Text = title, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
            var image = new Image { Source = source, Stretch = Stretch.Uniform, SnapsToDevicePixels = true };
            var scroll = new ScrollViewer { Content = image, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var panel = new DockPanel();
            DockPanel.SetDock(stack, Dock.Top);
            panel.Children.Add(stack);
            panel.Children.Add(scroll);
            return new Border
            {
                BorderBrush = new SolidColorBrush(Color.FromRgb(70, 75, 85)),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(3),
                Padding = new Thickness(6),
                Child = panel
            };
        }

        private static BitmapSource ToBitmapSource(SKBitmap bitmap)
        {
            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            using var stream = new System.IO.MemoryStream(data.ToArray());
            var result = new BitmapImage();
            result.BeginInit();
            result.CacheOption = BitmapCacheOption.OnLoad;
            result.StreamSource = stream;
            result.EndInit();
            result.Freeze();
            return result;
        }
    }
}