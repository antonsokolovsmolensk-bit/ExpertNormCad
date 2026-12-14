using ExpertNormCAD.Core;
using SkiaSharp;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
                using var fs = new FileStream(tiffPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var br = new BinaryReader(fs);
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var ms = new MemoryStream();
                                using (var canvas = new SKCanvas(merged))
                            using (var img = SKImage.FromBitmap(bmp))
                            using (var data = img.Encode(SKEncodedImageFormat.Png, 92))
            using var gate = new SemaphoreSlim(4, 4);
                                using var existing = SKBitmap.Decode(path);
                                using var bmp = bytes != null ? SKBitmap.Decode(bytes) : null;
                                            using var labels = labelsBytes != null ? SKBitmap.Decode(labelsBytes) : null;
                                                using var canvas = new SKCanvas(merged);
                                        using var image = SKImage.FromBitmap(output);
                                        using var data = image.Encode(SKEncodedImageFormat.Png, 92);
                        using var decoded = SKBitmap.Decode(path);
                    using var canvas = new SKCanvas(output);
                            using var tile = SKBitmap.Decode(path);
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    using var resp = await Http.SendAsync(req);
                            using var decoded = SKBitmap.Decode(bytes);

namespace ExpertNormCAD.Engines
{
    public sealed record SatelliteRegionTileState(int X, int Y, bool Available);
    public sealed record SatelliteRegionDownloadProgress(int Zoom, int CompletedTiles, int TotalTiles, int AvailableTiles, int FailedTiles);
    public sealed record SatelliteRegionDownloadResult(SatelliteProvider Provider, int Zoom, int TotalTiles, int AvailableTiles, int FailedTiles, string CacheDirectory, string ManifestPath);
    public sealed record CachedSatelliteRasterResult(SKBitmap? Bitmap, int UsedZoom, int TotalTiles, int AvailableTiles, int MissingTiles, string Summary);

    public static partial class GeoAndRasterEngine
    {
        public sealed record SatelliteCacheClearResult(int FilesDeleted, long BytesFreed, bool Success, string Message);

        public static SatelliteCacheClearResult ClearSatelliteCache()
        {
            long bytes = 0;
            int files = 0;
            try
            {
                var disposed = new HashSet<SKBitmap>();
                // Satellite entries use provider|zoom|x|y keys. Keep unrelated
                // raster/document bitmaps and their scale metadata intact.
                foreach (var pair in BitmapCache.ToArray())
                {
                    if (!pair.Key.Contains("|", StringComparison.Ordinal)) continue;
                    if (pair.Value != null && disposed.Add(pair.Value))
                    {
                        try { pair.Value.Dispose(); } catch { }
                    }
                    BitmapCache.TryRemove(pair.Key, out _);
                }

                if (Directory.Exists(TileCacheFolder))
                {
                    foreach (string file in Directory.EnumerateFiles(TileCacheFolder, "*", SearchOption.AllDirectories))
                    {
                        try
                        {
                            var info = new FileInfo(file);
                            bytes += info.Length;
                            info.Delete();
                            files++;
                        }
                        catch { }
                    }
                    foreach (string dir in Directory.EnumerateDirectories(TileCacheFolder, "*", SearchOption.AllDirectories)
                                 .OrderByDescending(p => p.Length))
                    {
                        try { if (Directory.Exists(dir)) Directory.Delete(dir, false); } catch { }
                    }
                }
                Directory.CreateDirectory(TileCacheFolder);
                LastSatelliteStatus = "Кэш спутниковых тайлов очищен";
                return new SatelliteCacheClearResult(files, bytes, true, "Спутниковый кэш очищен.");
            }
            catch (Exception ex)
            {
                LastSatelliteStatus = "Ошибка очистки кэша: " + ex.Message;
                return new SatelliteCacheClearResult(files, bytes, false, ex.Message);
            }
        }

        public static async Task<SatelliteRegionDownloadResult> DownloadSatelliteRegionAsync(
            double minLat, double minLon, double maxLat, double maxLon, int zoom,
            IProgress<SatelliteRegionDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (zoom < 0 || zoom > 21) throw new ArgumentOutOfRangeException(nameof(zoom), "Допустимый уровень: 0–21.");
            if (!double.IsFinite(minLat) || !double.IsFinite(maxLat) ||
                !double.IsFinite(minLon) || !double.IsFinite(maxLon) ||
                minLat > maxLat || minLon > maxLon ||
                minLat < -85.05112878 || maxLat > 85.05112878 ||
                minLon < -180 || maxLon > 180)
                throw new ArgumentException("Некорректные географические границы области.");

            var provider = CurrentProvider;
            var baseProvider = BaseProvider(provider);
            var a = LatLonToTile(minLat, minLon, zoom, provider);
            var b = LatLonToTile(maxLat, maxLon, zoom, provider);
            int maxTile = (1 << zoom) - 1;
            int x0 = Math.Clamp((int)Math.Floor(Math.Min(a.TileX, b.TileX)), 0, maxTile);
            int x1 = Math.Clamp((int)Math.Floor(Math.Max(a.TileX, b.TileX)), 0, maxTile);
            int y0 = Math.Clamp((int)Math.Floor(Math.Min(a.TileY, b.TileY)), 0, maxTile);
            int y1 = Math.Clamp((int)Math.Floor(Math.Max(a.TileY, b.TileY)), 0, maxTile);
            int total = checked((x1 - x0 + 1) * (y1 - y0 + 1));

            var tileStore = new SatelliteTileStore(TileCacheFolder);
            string providerFolder = tileStore.GetZoomDirectory(provider, zoom);
            Directory.CreateDirectory(providerFolder);
            string manifestPath = tileStore.GetRegionManifestPath(provider, zoom, x0, y0, x1, y1);
            Directory.CreateDirectory(Path.GetDirectoryName(manifestPath)!);

            int completed = 0, available = 0, failed = 0;
            var tileStates = new System.Collections.Concurrent.ConcurrentBag<SatelliteRegionTileState>();
            using var gate = new SemaphoreSlim(4, 4);

            var tasks = new List<Task>(128);
            for (int x = x0; x <= x1; x++)
            {
                for (int y = y0; y <= y1; y++)
                {
                    int tx = x, ty = y;
                    tasks.Add(Task.Run(async () =>
                    {
                        await gate.WaitAsync(cancellationToken);
                        try
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            string path = tileStore.GetTilePath(provider, zoom, tx, ty);
                            bool ok = false;

                            if (File.Exists(path))
                            {
                                using var existing = SKBitmap.Decode(path);
                                ok = existing != null && existing.Width > 0 && existing.Height > 0;
                            }

                            if (!ok)
                            {
                                byte[]? bytes = await FetchTileBytesAsync(BuildTileUrl(provider, zoom, tx, ty), baseProvider);
                                using var bmp = bytes != null ? SKBitmap.Decode(bytes) : null;

                                if (bmp != null)
                                {
                                    SKBitmap? merged = null;
                                    try
                                    {
                                        SKBitmap output = bmp;
                                        if (IsHybridProvider(provider))
                                        {
                                            byte[]? labelsBytes = await FetchTileBytesAsync(BuildTileUrl(provider, zoom, tx, ty, true), baseProvider);
                                            using var labels = labelsBytes != null ? SKBitmap.Decode(labelsBytes) : null;
                                            if (labels != null)
                                            {
                                                merged = new SKBitmap(bmp.Width, bmp.Height);
                                                using var canvas = new SKCanvas(merged);
                                                canvas.DrawBitmap(bmp, 0, 0);
                                                canvas.DrawBitmap(labels, new SKRect(0, 0, bmp.Width, bmp.Height));
                                                output = merged;
                                            }
                                        }

                                        using var image = SKImage.FromBitmap(output);
                                        using var data = image.Encode(SKEncodedImageFormat.Png, 92);
                                        await tileStore.SaveTileAsync(provider, zoom, tx, ty, data.ToArray(), cancellationToken);
                                        ok = true;
                                    }
                                    finally { merged?.Dispose(); }
                                }
                            }

                            if (ok) Interlocked.Increment(ref available);
                            else Interlocked.Increment(ref failed);
                            tileStates.Add(new SatelliteRegionTileState(tx, ty, ok));
                        }
                        finally
                        {
                            gate.Release();
                            int done = Interlocked.Increment(ref completed);
                            progress?.Report(new SatelliteRegionDownloadProgress(zoom, done, total,
                                Volatile.Read(ref available), Volatile.Read(ref failed)));
                        }
                    }, cancellationToken));
                    if (tasks.Count >= 128)
                    {
                        await Task.WhenAll(tasks);
                        tasks.Clear();
                    }
                }
            }

            if (tasks.Count > 0) await Task.WhenAll(tasks);
            cancellationToken.ThrowIfCancellationRequested();

            var manifest = new
            {
                provider = provider.ToString(),
                zoom,
                tileRange = new { xMin = x0, yMin = y0, xMax = x1, yMax = y1 },
                totalTiles = total,
                availableTiles = available,
                failedTiles = failed,
                createdUtc = DateTime.UtcNow,
                tiles = tileStates.OrderBy(t => t.X).ThenBy(t => t.Y).ToArray()
            };
            await File.WriteAllTextAsync(manifestPath,
                JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }),
                cancellationToken);

            LastSatelliteStatus = $"Область z={zoom}: {available}/{total} тайлов";
            return new SatelliteRegionDownloadResult(provider, zoom, total, available, failed, providerFolder, manifestPath);
        }

        public static CachedSatelliteRasterResult BuildCachedSatelliteRasterForMskBox(
            double minE, double minN, double maxE, double maxN,
            Func<double, double, (double Lat, double Lon)> mskToWgs84,
            int maxZoom = 21, int minZoom = 14)
        {
            if (mskToWgs84 == null) throw new ArgumentNullException(nameof(mskToWgs84));
            if (!double.IsFinite(minE) || !double.IsFinite(minN) ||
                !double.IsFinite(maxE) || !double.IsFinite(maxN) ||
                maxE <= minE || maxN <= minN)
                return new CachedSatelliteRasterResult(null, 0, 0, 0, 0, "Некорректная область для спутниковой векторизации.");

            var provider = CurrentProvider;
            var store = new SatelliteTileStore(TileCacheFolder);
            var boundarySamples = new List<(double E, double N)>();
            const int edgeSamples = 8;
            for (int i = 0; i <= edgeSamples; i++)
            {
                double t = i / (double)edgeSamples;
                double e = minE + (maxE - minE) * t;
                double n = minN + (maxN - minN) * t;
                boundarySamples.Add((e, minN));
                boundarySamples.Add((e, maxN));
                boundarySamples.Add((minE, n));
                boundarySamples.Add((maxE, n));
            }

            var geographicSamples = boundarySamples
                .Select(p => mskToWgs84(p.E, p.N))
                .Where(p => double.IsFinite(p.Lat) && double.IsFinite(p.Lon) &&
                            p.Lat >= -85.05112878 && p.Lat <= 85.05112878 &&
                            p.Lon >= -180 && p.Lon <= 180)
                .ToList();
            if (geographicSamples.Count < 4)
                return new CachedSatelliteRasterResult(null, 0, 0, 0, 0,
                    "Не удалось преобразовать границы области в WGS-84.");

            int highestMissing = 0;
            int highestTotal = 0;
            bool highestLevelRecorded = false;
            int firstZoom = Math.Clamp(maxZoom, 0, 21);
            int lastZoom = Math.Clamp(minZoom, 0, firstZoom);

            for (int zoom = firstZoom; zoom >= lastZoom; zoom--)
            {
                var tileSamples = geographicSamples
                    .Select(p => LatLonToTile(p.Lat, p.Lon, zoom, provider))
                    .ToList();
                int matrixMax = (1 << zoom) - 1;
                int x0 = Math.Clamp((int)Math.Floor(tileSamples.Min(p => p.TileX)), 0, matrixMax);
                int x1 = Math.Clamp((int)Math.Floor(tileSamples.Max(p => p.TileX)), 0, matrixMax);
                int y0 = Math.Clamp((int)Math.Floor(tileSamples.Min(p => p.TileY)), 0, matrixMax);
                int y1 = Math.Clamp((int)Math.Floor(tileSamples.Max(p => p.TileY)), 0, matrixMax);
                int total = checked((x1 - x0 + 1) * (y1 - y0 + 1));
                // Сохраняем диагностику именно для максимального запрошенного уровня,
                // а не затираем её результатами последующих fallback-уровней.
                if (!highestLevelRecorded)
                {
                    highestTotal = total;
                    highestLevelRecorded = true;
                }

                // Защита от случайного выделения области размером в сотни тысяч тайлов.
                if (total <= 0 || total > 4096)
                {
                    if (zoom == firstZoom) highestMissing = total;
                    continue;
                }

                int missing = 0;
                for (int x = x0; x <= x1; x++)
                {
                    for (int y = y0; y <= y1; y++)
                    {
                        string path = store.GetTilePath(provider, zoom, x, y);
                        if (!store.IsValidTile(provider, zoom, x, y))
                        {
                            missing++;
                            continue;
                        }

                        using var decoded = SKBitmap.Decode(path);
                        if (decoded == null || decoded.Width <= 0 || decoded.Height <= 0)
                            missing++;
                    }
                }

                if (zoom == firstZoom) highestMissing = missing;
                if (missing > 0) continue;

                var center = mskToWgs84((minE + maxE) * 0.5, (minN + maxN) * 0.5);
                double metersPerPixel = 156543.03392 * Math.Max(0.01, Math.Cos(center.Lat * Math.PI / 180.0)) / Math.Pow(2.0, zoom);
                int width = Math.Max(64, (int)Math.Ceiling((maxE - minE) / metersPerPixel));
                int height = Math.Max(64, (int)Math.Ceiling((maxN - minN) / metersPerPixel));

                // Ограничиваем расход памяти, сохраняя исходный выбранный Z и явно
                // сообщая о ресэмплинге только для очень больших областей.
                double scale = Math.Min(1.0, Math.Min(8192.0 / width,
                    Math.Min(8192.0 / height, Math.Sqrt(16000000.0 / ((double)width * height)))));
                bool downsampled = scale < 0.999999;
                if (downsampled)
                {
                    width = Math.Max(64, (int)Math.Round(width * scale));
                    height = Math.Max(64, (int)Math.Round(height * scale));
                }

                var output = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
                try
                {
                    using var canvas = new SKCanvas(output);
                    canvas.Clear(SKColors.Transparent);
                    canvas.Save();
                    canvas.ClipRect(new SKRect(0, 0, width, height));

                    var providerShift = GetCurrentProviderShift();
                    for (int x = x0; x <= x1; x++)
                    {
                        for (int y = y0; y <= y1; y++)
                        {
                            string path = store.GetTilePath(provider, zoom, x, y);
                            using var tile = SKBitmap.Decode(path);
                            if (tile == null) throw new InvalidDataException($"Тайл Z{zoom}/{x}/{y} повреждён во время сборки.");

                            var nw = TileToLatLon(x, y, zoom);
                            var se = TileToLatLon(x + 1, y + 1, zoom);
                            var cadNw = Wgs84ToMsk25(nw.Lat, nw.Lon);
                            var cadSe = Wgs84ToMsk25(se.Lat, se.Lon);

                            float left = (float)((cadNw.CadX + providerShift.ShiftE - minE) / (maxE - minE) * width);
                            float right = (float)((cadSe.CadX + providerShift.ShiftE - minE) / (maxE - minE) * width);
                            float top = (float)((maxN - (cadNw.CadY + providerShift.ShiftN)) / (maxN - minN) * height);
                            float bottom = (float)((maxN - (cadSe.CadY + providerShift.ShiftN)) / (maxN - minN) * height);
                            var destination = new SKRect(
                                Math.Min(left, right) - 0.75f,
                                Math.Min(top, bottom) - 0.75f,
                                Math.Max(left, right) + 0.75f,
                                Math.Max(top, bottom) + 0.75f);
                            if (destination.Width > 0 && destination.Height > 0)
                                canvas.DrawBitmap(tile, destination);
                        }
                    }

                    canvas.Restore();
                    canvas.Flush();
                    string note = downsampled ? " Растр уменьшен до безопасного размера без смены уровня тайлов." : string.Empty;
                    return new CachedSatelliteRasterResult(output, zoom, total, total, 0,
                        $"Собран локальный растр {provider}, Z{zoom}: {total} тайлов.{note}");
                }
                catch
                {
                    output.Dispose();
                    throw;
                }
            }

            return new CachedSatelliteRasterResult(null, 0, highestTotal, highestTotal - highestMissing,
                highestMissing, $"Нет полного покрытия кэшем для {provider} на уровнях Z{firstZoom}–Z{lastZoom}. " +
                $"На уровне Z{firstZoom} отсутствует/повреждено либо превышает лимит тайлов: {highestMissing} из {highestTotal}. " +
                "Сначала полностью загрузите выбранную область; повторная загрузка из этого действия не запускается.");
        }
    }
}
