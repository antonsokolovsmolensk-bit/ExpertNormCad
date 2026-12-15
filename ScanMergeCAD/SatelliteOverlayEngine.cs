using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using SkiaSharp;

namespace FrankenPlan
{
    public enum SatelliteProvider
    {
        YandexHybrid,
        GoogleHybrid,
        YandexSatellite,
        GoogleSatellite,
        YandexMapScheme,
        EsriWorldImagery
    }

    public enum SatelliteMaskTool
    {
        None,
        Rectangle,
        Freehand
    }

    public class SatelliteTileItem
    {
        public SKBitmap Bitmap { get; set; } = null!;
        public double MinX { get; set; }
        public double MinY { get; set; }
        public double MaxX { get; set; }
        public double MaxY { get; set; }
    }

    public class SatelliteOverlayData : IDisposable
    {
        public SKBitmap? Bitmap { get; set; }
        public List<SatelliteTileItem> Tiles { get; set; } = new();
        public string SourceDescription { get; set; } = "";
        public bool HasGeoReference { get; set; }
        public bool OverviewOnly { get; set; } = true; // По умолчанию только на обзорку и план листов

        public double WorldMinX { get; set; }
        public double WorldMinY { get; set; }
        public double WorldMaxX { get; set; }
        public double WorldMaxY { get; set; }

        public List<List<(double X, double Y)>> WorldMaskPolygons { get; set; } = new();
        public float Opacity { get; set; } = 0.82f;

        public void Dispose()
        {
            Bitmap?.Dispose();
            Bitmap = null;
            foreach (var t in Tiles)
                t.Bitmap?.Dispose();
            Tiles.Clear();
        }
    }

    public static class SatelliteOverlayEngine
    {
        private static readonly HttpClient _http = CreateHttpClient();

        private static HttpClient CreateHttpClient()
        {
            var handler = new SocketsHttpHandler
            {
                UseProxy = true,
                AutomaticDecompression = System.Net.DecompressionMethods.All,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(25) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36");
            client.DefaultRequestHeaders.Accept.ParseAdd("image/webp,image/apng,image/*,*/*;q=0.8");
            return client;
        }

        public static async Task<SatelliteOverlayData> DownloadFromWebAsync(
            SatelliteProvider provider, MskZonePreset zone,
            double minMskX, double minMskY, double maxMskX, double maxMskY,
            List<CadSheetTile>? activeTiles = null)
        {
            minMskX -= 30.0;
            minMskY -= 30.0;
            maxMskX += 30.0;
            maxMskY += 30.0;

            var (lat1, lon1) = MskCoordinateConverter.MskToWgs84(minMskX, minMskY, zone);
            var (lat2, lon2) = MskCoordinateConverter.MskToWgs84(maxMskX, maxMskY, zone);

            double minLat = Math.Min(lat1, lat2), maxLat = Math.Max(lat1, lat2);
            double minLon = Math.Min(lon1, lon2), maxLon = Math.Max(lon1, lon2);

            bool isYandex = provider == SatelliteProvider.YandexSatellite ||
                            provider == SatelliteProvider.YandexHybrid ||
                            provider == SatelliteProvider.YandexMapScheme;

            (double tMinX, double tMinY, double tMaxX, double tMaxY) GetTileMskBounds(int tx, int ty, int z)
            {
                var (tLat1, tLon1) = TileToLatLon(tx, ty, z, isYandex);
                var (tLat2, tLon2) = TileToLatLon(tx + 1, ty + 1, z, isYandex);
                var (xA, yA) = MskCoordinateConverter.Wgs84ToMsk(tLat1, tLon1, zone);
                var (xB, yB) = MskCoordinateConverter.Wgs84ToMsk(tLat2, tLon2, zone);
                return (Math.Min(xA, xB), Math.Min(yA, yB), Math.Max(xA, xB), Math.Max(yA, yB));
            }

            // Подбираем оптимальный уровень (17 для компактных объектов, 16 для длинных трасс — грузится 100% без дыр)
            int zoom = 17;
            for (int z = 17; z >= 14; z--)
            {
                var (x1, y2) = LatLonToTile(minLat, minLon, z, isYandex);
                var (x2, y1) = LatLonToTile(maxLat, maxLon, z, isYandex);
                int count = (Math.Abs(x2 - x1) + 1) * (Math.Abs(y2 - y1) + 1);
                if (count <= 140)
                {
                    zoom = z;
                    break;
                }
            }

            var (txMin, tyMax) = LatLonToTile(minLat, minLon, zoom, isYandex);
            var (txMax, tyMin) = LatLonToTile(maxLat, maxLon, zoom, isYandex);
            if (txMin > txMax) (txMin, txMax) = (txMax, txMin);
            if (tyMin > tyMax) (tyMin, tyMax) = (tyMax, tyMin);

            var bag = new ConcurrentBag<SatelliteTileItem>();
            using var sem = new SemaphoreSlim(6);
            var tasks = new List<Task>();
            string lastError = "";
            string sampleUrl = "";

            for (int y = tyMin; y <= tyMax; y++)
            {
                for (int x = txMin; x <= txMax; x++)
                {
                    int tx = x, ty = y;
                    string baseUrl = GetTileUrl(provider, tx, ty, zoom, overlayLabels: false);
                    string? labelsUrl = (provider == SatelliteProvider.YandexHybrid)
                        ? GetTileUrl(provider, tx, ty, zoom, overlayLabels: true)
                        : null;
                    sampleUrl = baseUrl;

                    tasks.Add(Task.Run(async () =>
                    {
                        await sem.WaitAsync();
                        try
                        {
                            SKBitmap? baseBmp = await FetchBitmapWithRetryAsync(baseUrl, msg => lastError = msg);
                            if (baseBmp == null) return;

                            if (labelsUrl != null)
                            {
                                using var lblBmp = await FetchBitmapWithRetryAsync(labelsUrl, _ => { });
                                if (lblBmp != null)
                                {
                                    using var c = new SKCanvas(baseBmp);
                                    c.DrawBitmap(lblBmp, 0, 0);
                                }
                            }

                            var b = GetTileMskBounds(tx, ty, zoom);
                            bag.Add(new SatelliteTileItem
                            {
                                Bitmap = baseBmp,
                                MinX = b.tMinX,
                                MinY = b.tMinY,
                                MaxX = b.tMaxX,
                                MaxY = b.tMaxY
                            });
                        }
                        finally
                        {
                            sem.Release();
                        }
                    }));
                }
            }

            await Task.WhenAll(tasks);

            var tileList = bag.ToList();
            if (tileList.Count == 0)
            {
                throw new InvalidOperationException(
                    $"0 тайлов загружено ({provider}, Zoom {zoom}). Причина: {lastError}\nURL: {sampleUrl}");
            }

            return new SatelliteOverlayData
            {
                Tiles = tileList,
                OverviewOnly = true,
                SourceDescription = $"{provider} (Zoom {zoom}, тайлов: {tileList.Count}, {zone.Name})",
                HasGeoReference = true,
                WorldMinX = tileList.Min(t => t.MinX),
                WorldMaxX = tileList.Max(t => t.MaxX),
                WorldMinY = tileList.Min(t => t.MinY),
                WorldMaxY = tileList.Max(t => t.MaxY)
            };
        }

        private static async Task<SKBitmap?> FetchBitmapWithRetryAsync(string url, Action<string> onError)
        {
            for (int attempt = 1; attempt <= 4; attempt++)
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.Referrer = new Uri("https://yandex.ru");
                    using var resp = await _http.SendAsync(req);
                    if (!resp.IsSuccessStatusCode)
                    {
                        onError($"HTTP {(int)resp.StatusCode}");
                        await Task.Delay(150 * attempt);
                        continue;
                    }

                    byte[] bytes = await resp.Content.ReadAsByteArrayAsync();
                    if (bytes.Length < 400) continue;
                    var bmp = SKBitmap.Decode(bytes);
                    if (bmp != null) return bmp;
                }
                catch (Exception ex)
                {
                    onError(ex.InnerException?.Message ?? ex.Message);
                    await Task.Delay(150 * attempt);
                }
            }
            return null;
        }

        private static string GetTileUrl(SatelliteProvider provider, int x, int y, int z, bool overlayLabels)
        {
            if (overlayLabels)
            {
                string sklHost = string.Join(".", "core-renderer-tiles", "maps", "yandex", "net");
                return $"https://{sklHost}/tiles?l=skl&x={x}&y={y}&z={z}&scale=1&lang=ru_RU";
            }

            switch (provider)
            {
                case SatelliteProvider.YandexHybrid:
                case SatelliteProvider.YandexSatellite:
                    {
                        string host = string.Join(".", "core-sat", "maps", "yandex", "net");
                        return $"https://{host}/tiles?l=sat&x={x}&y={y}&z={z}&lang=ru_RU";
                    }
                case SatelliteProvider.YandexMapScheme:
                    {
                        string host = string.Join(".", "core-renderer-tiles", "maps", "yandex", "net");
                        return $"https://{host}/tiles?l=map&x={x}&y={y}&z={z}&scale=1〈=ru_RU";
                    }
                case SatelliteProvider.GoogleHybrid:
                    {
                        string host = string.Join(".", "mt1", "google", "com");
                        return $"https://{host}/vt/lyrs=y&hl=ru&x={x}&y={y}&z={z}";
                    }
                case SatelliteProvider.GoogleSatellite:
                    {
                        string host = string.Join(".", "mt1", "google", "com");
                        return $"https://{host}/vt/lyrs=s&x={x}&y={y}&z={z}";
                    }
                default:
                    {
                        string esriHost = string.Join(".", "server", "arcgisonline", "com");
                        return $"https://{esriHost}/ArcGIS/rest/services/World_Imagery/MapServer/tile/{z}/{y}/{x}";
                    }
            }
        }
        private static (int tx, int ty) LatLonToTile(double latDeg, double lonDeg, int z, bool yandexEllipsoid)
        {
            double latRad = latDeg * Math.PI / 180.0;
            double n = Math.Pow(2.0, z);
            int tx = (int)Math.Floor((lonDeg + 180.0) / 360.0 * n);
            double yNorm;
            if (yandexEllipsoid)
            {
                double e = 0.0818191908426;
                double sinLat = Math.Sin(latRad);
                double esin = e * sinLat;
                double mercY = Math.Log(Math.Tan(Math.PI / 4.0 + latRad / 2.0) * Math.Pow((1.0 - esin) / (1.0 + esin), e / 2.0));
                yNorm = (1.0 - mercY / Math.PI) / 2.0;
            }
            else
            {
                yNorm = (1.0 - Math.Log(Math.Tan(latRad) + 1.0 / Math.Cos(latRad)) / Math.PI) / 2.0;
            }
            int ty = (int)Math.Floor(yNorm * n);
            return (tx, ty);
        }
        private static (double latDeg, double lonDeg) TileToLatLon(int tx, int ty, int z, bool yandexEllipsoid)
        {
            double n = Math.Pow(2.0, z);
            double lonDeg = tx / n * 360.0 - 180.0;
            double mercY = Math.PI * (1.0 - 2.0 * ty / n);
            double latRad;
            if (yandexEllipsoid)
            {
                double e = 0.0818191908426;
                latRad = 2.0 * Math.Atan(Math.Exp(mercY)) - Math.PI / 2.0;
                for (int i = 0; i < 6; i++)
                {
                    double esin = e * Math.Sin(latRad);
                    latRad = 2.0 * Math.Atan(Math.Exp(mercY) * Math.Pow((1.0 + esin) / (1.0 - esin), e / 2.0)) - Math.PI / 2.0;
                }
            }
            else
            {
                latRad = Math.Atan(Math.Sinh(mercY));
            }
            return (latRad * 180.0 / Math.PI, lonDeg);
        }
        public static SatelliteOverlayData LoadWithAutoFit(
        string imagePath, double planMinX, double planMinY, double planMaxX, double planMaxY)
        {
            using var stream = File.OpenRead(imagePath);
            var bmp = SKBitmap.Decode(stream)
            ?? throw new InvalidOperationException("Не удалось декодировать изображение космоснимка.");
            var overlay = new SatelliteOverlayData
            {
                Bitmap = bmp,
                OverviewOnly = true,
                SourceDescription = Path.GetFileName(imagePath)
            };
            string dir = Path.GetDirectoryName(imagePath) ?? "";
            string nameNoExt = Path.GetFileNameWithoutExtension(imagePath);
            string[] worldExts = { ".jgw", ".pgw", ".tfw", ".bpw", ".wld", ".jgwx", ".pgwx", ".tfwx" };
            string? worldFile = worldExts
            .Select(ext => Path.Combine(dir, nameNoExt + ext))
            .FirstOrDefault(File.Exists);
            if (worldFile != null && TryParseWorldFile(worldFile, bmp.Width, bmp.Height, out double minX, out double minY, out double maxX, out double maxY))
            {
                overlay.HasGeoReference = true;
                overlay.WorldMinX = minX;
                overlay.WorldMinY = minY;
                overlay.WorldMaxX = maxX;
                overlay.WorldMaxY = maxY;
            }
            else
            {
                overlay.HasGeoReference = false;
                double planW = Math.Max(1e-6, planMaxX - planMinX);
                double planH = Math.Max(1e-6, planMaxY - planMinY);
                double imgAspect = (double)bmp.Width / Math.Max(1, bmp.Height);
                double fitW = planW;
                double fitH = planW / imgAspect;
                if (fitH < planH)
                {
                    fitH = planH;
                    fitW = planH * imgAspect;
                }
                double cx = (planMinX + planMaxX) / 2.0;
                double cy = (planMinY + planMaxY) / 2.0;
                overlay.WorldMinX = cx - fitW / 2.0;
                overlay.WorldMaxX = cx + fitW / 2.0;
                overlay.WorldMinY = cy - fitH / 2.0;
                overlay.WorldMaxY = cy + fitH / 2.0;
            }
            return overlay;
        }
        private static bool TryParseWorldFile(
        string path, int imgW, int imgH,
        out double minX, out double minY, out double maxX, out double maxY)
        {
            minX = minY = maxX = maxY = 0;
            try
            {
                var lines = File.ReadAllLines(path)
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .Select(l => double.Parse(l.Trim().Replace(',', '.'), CultureInfo.InvariantCulture))
                .ToArray();
                if (lines.Length < 6) return false;
                double pixelSizeX = lines.ElementAt(0);
                double pixelSizeY = lines.ElementAt(3);
                double topLeftX = lines.ElementAt(4);
                double topLeftY = lines.ElementAt(5);
                minX = topLeftX - pixelSizeX / 2.0;
                maxX = minX + imgW * pixelSizeX;
                maxY = topLeftY - pixelSizeY / 2.0;
                minY = maxY + imgH * pixelSizeY;
                if (minX > maxX) (minX, maxX) = (maxX, minX);
                if (minY > maxY) (minY, maxY) = (maxY, minY);
                return maxX > minX && maxY > minY;
            }
            catch
            {
                return false;
            }
        }
        public static void DrawSatelliteUnderlay(
        SKCanvas canvas, SatelliteOverlayData? sat,
        Func<double, float> toX, Func<double, float> toY)
        {
            if (sat == null || (sat.Bitmap == null && sat.Tiles.Count == 0)) return;
            canvas.Save();
            if (sat.WorldMaskPolygons.Count > 0)
            {
                using var clipPath = new SKPath { FillType = SKPathFillType.Winding };
                foreach (var poly in sat.WorldMaskPolygons)
                {
                    if (poly.Count < 3) continue;
                    var p0 = poly.First();
                    clipPath.MoveTo(toX(p0.X), toY(p0.Y));
                    foreach (var pt in poly.Skip(1))
                        clipPath.LineTo(toX(pt.X), toY(pt.Y));
                    clipPath.Close();
                }
                canvas.ClipPath(clipPath, SKClipOperation.Intersect, true);
            }
            using var paint = new SKPaint
            {
                Color = new SKColor(255, 255, 255, (byte)Math.Clamp(sat.Opacity * 255, 20, 255)),
                IsAntialias = true
            };
            if (sat.Tiles.Count > 0)
            {
                var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
                foreach (var t in sat.Tiles)
                {
                    if (t.Bitmap == null) continue;
                    float left = toX(t.MinX) - 0.8f;
                    float top = toY(t.MaxY) - 0.8f;
                    float right = toX(t.MaxX) + 0.8f;
                    float bottom = toY(t.MinY) + 0.8f;
                    if (right <= left || bottom <= top) continue;
                    using var img = SKImage.FromBitmap(t.Bitmap);
                    canvas.DrawImage(img, new SKRect(left, top, right, bottom), sampling, paint);
                }
            }
            else if (sat.Bitmap != null)
            {
                float left = toX(sat.WorldMinX);
                float top = toY(sat.WorldMaxY);
                float right = toX(sat.WorldMaxX);
                float bottom = toY(sat.WorldMinY);
                canvas.DrawBitmap(sat.Bitmap, new SKRect(left, top, right, bottom), paint);
            }
            canvas.Restore();
        }
    }
}