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

namespace ExpertNormCAD.Engines
{
    public sealed record SatelliteRegionTileState(int X, int Y, bool Available);
    public sealed record SatelliteRegionDownloadProgress(int Zoom, int CompletedTiles, int TotalTiles, int AvailableTiles, int FailedTiles);
    public sealed record SatelliteRegionDownloadResult(SatelliteProvider Provider, int Zoom, int TotalTiles, int AvailableTiles, int FailedTiles, string CacheDirectory, string ManifestPath);
    public sealed record CachedSatelliteRasterResult(SKBitmap? Bitmap, int UsedZoom, int TotalTiles, int AvailableTiles, int MissingTiles, string Summary);
    public sealed record SatelliteZoomTransitionResult(int ParentZoom, int ChildZoom, int Samples, int ValidSamples,
        double MeanAbsoluteDifference, double MedianSharpnessGainPercent, string TileSizes, string Verdict, string Explanation);
    public sealed record SatelliteZoomProbeResult(SatelliteProvider Provider, int RequestedSamples,
        IReadOnlyList<SatelliteZoomTransitionResult> Transitions, string Summary);

    public enum SatelliteProvider
    {
        GoogleSatellite,
        GoogleHybrid,
        YandexSatellite,
        YandexHybrid,
        ArcGisSatellite,
        BingSatellite,
        OpenStreetMap,
        MapTilerSatellite,
        PlanetaryComputer,
        CustomXYZ
    }

    public sealed class Msk25VladivostokPrinVlvsParams
    {
        // Параметры 7-параметрического перехода СК-42 (Красовский 1940) -> WGS-84 (ГОСТ 32453-2017)
        public double Dx { get; set; } = 23.57;
        public double Dy { get; set; } = -140.95;
        public double Dz { get; set; } = -79.80;
        public double RxSec { get; set; } = 0.0;
        public double RySec { get; set; } = 0.35;
        public double RzSec { get; set; } = 0.79;
        public double Ppm { get; set; } = 0.22;

        // Проекция Гаусса-Крюгера МСК-25 (1 зона, осевой меридиан 130°43')
        public double CentralMeridianDeg { get; set; } = 130.0 + 43.0 / 60.0;
        public double FalseNorthing { get; set; } = -4416586.44;
        public double FalseEasting { get; set; } = 1300000.0;
        public double ScaleFactor { get; set; } = 1.0;

        // 2D-калибровка плана PRIN-VLVS с геодезического контроллера
        public double OriginN { get; set; } = 367554.5361990324;
        public double OriginE { get; set; } = 1404793.978545456;
        public double DeltaN { get; set; } = 3.023600967659149;
        public double DeltaE { get; set; } = -0.040385456057265;
        public double RotationSec { get; set; } = -1.0359970063;
        public double PlanScale { get; set; } = 0.999999211401631;

        // Ручная подгонка конкретного спутникового тайла (только если пользователь сам подвинул подложку)
        public double UserShiftE { get; set; } = 0.0;
        public double UserShiftN { get; set; } = 0.0;
        public double FieldMediaShiftE { get; set; } = 0.0;
        public double FieldMediaShiftN { get; set; } = 0.0;
        public Dictionary<string, double[]> ProviderShifts { get; set; } = new();
    }

    public sealed class MskVladivostokParams
    {
        public string ProfileName { get; set; } = "МСК Владивосток (2D Хельмерт)";
        public double SemiMajorAxisA { get; set; } = 6378245.0;
        public double InvFlattening { get; set; } = 298.3;
        public double CentralMeridianDeg { get; set; } = 130.0 + 43.0 / 60.0;
        public double ScaleFactor { get; set; } = 1.0;
        public double FalseEasting { get; set; } = 1300000.0;
        public double FalseNorthing { get; set; } = -4416586.44;
        public double DxNorth { get; set; } = -295819.208562371;
        public double DyEast { get; set; } = -1373948.08218182;
        public double RotationSec { get; set; } = 52.0 * 60.0 + 38.38231;
        public double PlanScaleK { get; set; } = 0.999869774474568;
        public double HeightConstA { get; set; } = 26.8007689519596;
    }

    public static class GeoAndRasterEngine
    {
        private static readonly ConcurrentDictionary<string, SKBitmap?> BitmapCache = new();
        private static readonly ConcurrentDictionary<string, double> RasterScaleCache = new();
        private static readonly ConcurrentDictionary<string, bool> PendingTiles = new();
        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(12) };

        private static readonly string AppDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ExpertNormCAD");
        private static readonly string TileCacheFolder = Path.Combine(AppDataFolder, "SatelliteCache");
        private static readonly string MskConfigPath = Path.Combine(AppDataFolder, "prin_vlvs_msk25.json");
        private static readonly string MskVladikConfigPath = Path.Combine(AppDataFolder, "msk_vladivostok.json");

        public static SatelliteProvider CurrentProvider { get; set; } = SatelliteProvider.BingSatellite;

        /// <summary>Единый флаг видимости спутниковой подложки: главное окно и камеральная обработка.</summary>
        public static bool IsSatelliteEnabled { get; set; } = true;
        public static Msk25VladivostokPrinVlvsParams MskParams { get; set; } = LoadOrCreateMskParams();
        public static MskVladivostokParams MskVladik { get; set; } = LoadOrCreateMskVladikParams();
        public static string LastSatelliteStatus { get; private set; } = "Ожидание...";
        public sealed record SatelliteCacheClearResult(int FilesDeleted, long BytesFreed, bool Success, string Message);

        /// <summary>
        /// Clears on-disk satellite tiles/manifests and in-memory decoded tile bitmaps.
        /// The provider/zoom directory hierarchy is recreated on next use.
        /// </summary>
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


        static GeoAndRasterEngine()
        {
            Http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/124.0 Safari/537.36");
            Directory.CreateDirectory(TileCacheFolder);
        }

        // Эллипсоиды: Красовский 1940 (СК-42) и WGS-84
        private const double KrasovskyA = 6378245.0;
        private const double KrasovskyF = 1.0 / 298.3;
        private const double Wgs84A = 6378137.0;
        private const double Wgs84F = 1.0 / 298.257223563;

        /// <summary>Геодезические координаты (град.) → прямоугольные XYZ (м).</summary>
        private static (double X, double Y, double Z) GeodeticToCartesian(
            double latDeg, double lonDeg, double h, double a, double f)
        {
            double lat = latDeg * Math.PI / 180.0;
            double lon = lonDeg * Math.PI / 180.0;
            double e2 = 2.0 * f - f * f;
            double sinLat = Math.Sin(lat);
            double n = a / Math.Sqrt(1.0 - e2 * sinLat * sinLat);

            double x = (n + h) * Math.Cos(lat) * Math.Cos(lon);
            double y = (n + h) * Math.Cos(lat) * Math.Sin(lon);
            double z = (n * (1.0 - e2) + h) * sinLat;
            return (x, y, z);
        }

        /// <summary>Прямоугольные XYZ (м) → геодезические координаты (град.).</summary>
        private static (double LatDeg, double LonDeg, double H) CartesianToGeodetic(
            double x, double y, double z, double a, double f)
        {
            double e2 = 2.0 * f - f * f;
            double lon = Math.Atan2(y, x);
            double p = Math.Sqrt(x * x + y * y);
            double lat = Math.Atan2(z, p * (1.0 - e2));

            for (int i = 0; i < 8; i++)
            {
                double sinLat = Math.Sin(lat);
                double n = a / Math.Sqrt(1.0 - e2 * sinLat * sinLat);
                double h = p / Math.Cos(lat) - n;
                lat = Math.Atan2(z, p * (1.0 - e2 * n / (n + h)));
            }

            double sinFinal = Math.Sin(lat);
            double nFinal = a / Math.Sqrt(1.0 - e2 * sinFinal * sinFinal);
            double hFinal = p / Math.Cos(lat) - nFinal;

            return (lat * 180.0 / Math.PI, lon * 180.0 / Math.PI, hFinal);
        }

        /// <summary>Прямая проекция Гаусса-Крюгера: (широта, долгота) → (X север, Y восток).</summary>
        private static (double X, double Y) ForwardGaussKruger(
            double latDeg, double lonDeg, double a, double f, double centralMeridianDeg, double scaleFactor)
        {
            double lat = latDeg * Math.PI / 180.0;
            double dLon = (lonDeg - centralMeridianDeg) * Math.PI / 180.0;

            double e2 = 2.0 * f - f * f;
            double ep2 = e2 / (1.0 - e2);
            double sinLat = Math.Sin(lat), cosLat = Math.Cos(lat), tanLat = Math.Tan(lat);

            double n = a / Math.Sqrt(1.0 - e2 * sinLat * sinLat);
            double t = tanLat * tanLat;
            double c = ep2 * cosLat * cosLat;
            double bigA = dLon * cosLat;

            double m = a * (
                (1.0 - e2 / 4.0 - 3.0 * e2 * e2 / 64.0 - 5.0 * Math.Pow(e2, 3) / 256.0) * lat
                - (3.0 * e2 / 8.0 + 3.0 * e2 * e2 / 32.0 + 45.0 * Math.Pow(e2, 3) / 1024.0) * Math.Sin(2.0 * lat)
                + (15.0 * e2 * e2 / 256.0 + 45.0 * Math.Pow(e2, 3) / 1024.0) * Math.Sin(4.0 * lat)
                - (35.0 * Math.Pow(e2, 3) / 3072.0) * Math.Sin(6.0 * lat));

            double x = scaleFactor * (m + n * tanLat * (
                bigA * bigA / 2.0
                + (5.0 - t + 9.0 * c + 4.0 * c * c) * Math.Pow(bigA, 4) / 24.0
                + (61.0 - 58.0 * t + t * t + 600.0 * c - 330.0 * ep2) * Math.Pow(bigA, 6) / 720.0));

            double y = scaleFactor * n * (
                bigA
                + (1.0 - t + c) * Math.Pow(bigA, 3) / 6.0
                + (5.0 - 18.0 * t + t * t + 72.0 * c - 58.0 * ep2) * Math.Pow(bigA, 5) / 120.0);

            return (x, y);
        }

        /// <summary>Обратная проекция Гаусса-Крюгера: (X север, Y восток) → (широта, долгота).</summary>
        private static (double LatDeg, double LonDeg) InverseGaussKruger(
            double x, double y, double a, double f, double centralMeridianDeg, double scaleFactor)
        {
            double e2 = 2.0 * f - f * f;
            double ep2 = e2 / (1.0 - e2);
            double xScaled = x / scaleFactor;

            double m = xScaled / (a * (1.0 - e2 / 4.0 - 3.0 * e2 * e2 / 64.0 - 5.0 * Math.Pow(e2, 3) / 256.0));
            double e1 = (1.0 - Math.Sqrt(1.0 - e2)) / (1.0 + Math.Sqrt(1.0 - e2));

            double phi1 = m
                + (3.0 * e1 / 2.0 - 27.0 * Math.Pow(e1, 3) / 32.0) * Math.Sin(2.0 * m)
                + (21.0 * e1 * e1 / 16.0 - 55.0 * Math.Pow(e1, 4) / 32.0) * Math.Sin(4.0 * m)
                + (151.0 * Math.Pow(e1, 3) / 96.0) * Math.Sin(6.0 * m)
                + (1097.0 * Math.Pow(e1, 4) / 512.0) * Math.Sin(8.0 * m);

            double sinPhi1 = Math.Sin(phi1), cosPhi1 = Math.Cos(phi1), tanPhi1 = Math.Tan(phi1);
            double c1 = ep2 * cosPhi1 * cosPhi1;
            double t1 = tanPhi1 * tanPhi1;
            double n1 = a / Math.Sqrt(1.0 - e2 * sinPhi1 * sinPhi1);
            double r1 = a * (1.0 - e2) / Math.Pow(1.0 - e2 * sinPhi1 * sinPhi1, 1.5);
            double d = y / (n1 * scaleFactor);

            double lat = phi1 - (n1 * tanPhi1 / r1) * (
                d * d / 2.0
                - (5.0 + 3.0 * t1 + 10.0 * c1 - 4.0 * c1 * c1 - 9.0 * ep2) * Math.Pow(d, 4) / 24.0
                + (61.0 + 90.0 * t1 + 298.0 * c1 + 45.0 * t1 * t1 - 252.0 * ep2 - 3.0 * c1 * c1) * Math.Pow(d, 6) / 720.0);

            double lon = (d
                - (1.0 + 2.0 * t1 + c1) * Math.Pow(d, 3) / 6.0
                + (5.0 - 2.0 * c1 + 28.0 * t1 - 3.0 * c1 * c1 + 8.0 * ep2 + 24.0 * t1 * t1) * Math.Pow(d, 5) / 120.0) / cosPhi1;

            return (lat * 180.0 / Math.PI, centralMeridianDeg + lon * 180.0 / Math.PI);
        }

        private static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

        private static bool IsValidMsk25Profile(Msk25VladivostokPrinVlvsParams? cfg) =>
            cfg != null &&
            new[] { cfg.Dx, cfg.Dy, cfg.Dz, cfg.RxSec, cfg.RySec, cfg.RzSec, cfg.Ppm,
                cfg.CentralMeridianDeg, cfg.FalseNorthing, cfg.FalseEasting, cfg.ScaleFactor,
                cfg.OriginN, cfg.OriginE, cfg.DeltaN, cfg.DeltaE, cfg.RotationSec, cfg.PlanScale,
                cfg.UserShiftE, cfg.UserShiftN, cfg.FieldMediaShiftE, cfg.FieldMediaShiftN }
                .All(IsFinite) &&
            cfg.CentralMeridianDeg >= -180 && cfg.CentralMeridianDeg <= 180 &&
            cfg.ScaleFactor > 0 && cfg.PlanScale > 0;

        private static bool IsValidMskVladikProfile(MskVladivostokParams? cfg) =>
            cfg != null &&
            IsFinite(cfg.SemiMajorAxisA) && cfg.SemiMajorAxisA > 6_000_000 && cfg.SemiMajorAxisA < 7_000_000 &&
            IsFinite(cfg.InvFlattening) && cfg.InvFlattening > 250 && cfg.InvFlattening < 350 &&
            IsFinite(cfg.CentralMeridianDeg) && cfg.CentralMeridianDeg >= -180 && cfg.CentralMeridianDeg <= 180 &&
            IsFinite(cfg.ScaleFactor) && cfg.ScaleFactor > 0 &&
            new[] { cfg.FalseEasting, cfg.FalseNorthing, cfg.DxNorth, cfg.DyEast,
                cfg.RotationSec, cfg.PlanScaleK, cfg.HeightConstA }.All(IsFinite) &&
            cfg.PlanScaleK > 0;

        // Migration is deliberately limited to the exact previous built-in defaults.
        // Any user-edited profile is preserved untouched.
        private static bool IsLegacyDefaultMskVladikProfile(MskVladivostokParams cfg) =>
            Math.Abs(cfg.SemiMajorAxisA - 6378245.0) < 1e-9 &&
            Math.Abs(cfg.InvFlattening - 298.3) < 1e-9 &&
            Math.Abs(cfg.CentralMeridianDeg - (130.0 + 43.0 / 60.0)) < 1e-12 &&
            Math.Abs(cfg.ScaleFactor - 1.0) < 1e-12 &&
            Math.Abs(cfg.FalseEasting - 1300000.0) < 1e-9 &&
            Math.Abs(cfg.FalseNorthing - (-4416586.44)) < 1e-9 &&
            Math.Abs(cfg.DxNorth - (-295814.380077543)) < 1e-9 &&
            Math.Abs(cfg.DyEast - (-1373942.92135787)) < 1e-9 &&
            Math.Abs(cfg.RotationSec - (52.0 * 60.0 + 38.87812)) < 1e-9 &&
            Math.Abs(cfg.PlanScaleK - 0.999865498611512) < 1e-12 &&
            Math.Abs(cfg.HeightConstA - 26.8036678800253) < 1e-9;

        private static void ApplyVerifiedMskVladikControllerParameters(MskVladivostokParams cfg)
        {
            cfg.ProfileName = "МСК ВладивостокТочно";
            cfg.SemiMajorAxisA = 6378245.0;
            cfg.InvFlattening = 298.3;
            cfg.CentralMeridianDeg = 130.0 + 43.0 / 60.0;
            cfg.ScaleFactor = 1.0;
            cfg.FalseEasting = 1300000.0;
            cfg.FalseNorthing = -4416586.44;
            cfg.DxNorth = -295819.208562371;
            cfg.DyEast = -1373948.08218182;
            cfg.RotationSec = 52.0 * 60.0 + 38.38231;
            cfg.PlanScaleK = 0.999869774474568;
            cfg.HeightConstA = 26.8007689519596;
        }

        private static void PreserveInvalidProfile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    string backup = path + ".invalid-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
                    File.Copy(path, backup, overwrite: false);
                }
            }
            catch { }
        }

        public static Msk25VladivostokPrinVlvsParams LoadOrCreateMskParams()
        {
            try
            {
                if (File.Exists(MskConfigPath))
                {
                    var existing = JsonSerializer.Deserialize<Msk25VladivostokPrinVlvsParams>(
                        File.ReadAllText(MskConfigPath, Encoding.UTF8));
                    if (IsValidMsk25Profile(existing))
                        return existing!;
                    PreserveInvalidProfile(MskConfigPath);
                }
            }
            catch { PreserveInvalidProfile(MskConfigPath); }

            // Дефолты записываются только при отсутствии пригодного профиля.
            var defaults = new Msk25VladivostokPrinVlvsParams();
            SaveMskParams(defaults);
            return defaults;
        }

        public static MskVladivostokParams LoadOrCreateMskVladikParams()
        {
            try
            {
                if (File.Exists(MskVladikConfigPath))
                {
                    var existing = JsonSerializer.Deserialize<MskVladivostokParams>(
                        File.ReadAllText(MskVladikConfigPath, Encoding.UTF8));
                    if (IsValidMskVladikProfile(existing))
                    {
                        if (IsLegacyDefaultMskVladikProfile(existing!))
                        {
                            ApplyVerifiedMskVladikControllerParameters(existing!);
                            SaveMskVladikParams(existing!);
                        }
                        return existing!;
                    }
                    PreserveInvalidProfile(MskVladikConfigPath);
                }
            }
            catch { PreserveInvalidProfile(MskVladikConfigPath); }

            var defaults = new MskVladivostokParams();
            SaveMskVladikParams(defaults);
            return defaults;
        }

        public static void SaveMskParams(Msk25VladivostokPrinVlvsParams cfg)
        {
            if (!IsValidMsk25Profile(cfg)) throw new ArgumentException("Параметры МСК-25 содержат недопустимые значения.", nameof(cfg));
            Directory.CreateDirectory(AppDataFolder);
            File.WriteAllText(MskConfigPath, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
        }

        public static void SaveMskVladikParams(MskVladivostokParams cfg)
        {
            if (!IsValidMskVladikProfile(cfg)) throw new ArgumentException("Параметры МСК Владивосток содержат недопустимые значения.", nameof(cfg));
            Directory.CreateDirectory(AppDataFolder);
            File.WriteAllText(MskVladikConfigPath, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
        }

        public static (double ShiftE, double ShiftN) GetCurrentProviderShift()
        {
            string key = BaseProvider(CurrentProvider).ToString();
            if (MskParams.ProviderShifts != null && MskParams.ProviderShifts.TryGetValue(key, out var arr) && arr.Length >= 2)
                return (arr.ElementAt(0), arr.ElementAt(1));
            return (0.0, 0.0);
        }

        public static void AddCurrentProviderShift(double deltaE, double deltaN, bool persistToProfile = false)
        {
            string key = BaseProvider(CurrentProvider).ToString();
            MskParams.ProviderShifts ??= new();
            var cur = GetCurrentProviderShift();
            MskParams.ProviderShifts[key] = new[] { cur.ShiftE + deltaE, cur.ShiftN + deltaN };

            // В файл пишем ТОЛЬКО по явному запросу пользователя
            if (persistToProfile)
                SaveMskParams(MskParams);
        }

        /// <summary>Обнуляет все ручные сдвиги (профиль, съёмка, провайдеры).</summary>
        public static void ResetAllManualShifts(bool persistToProfile = true)
        {
            MskParams.UserShiftE = 0.0;
            MskParams.UserShiftN = 0.0;
            MskParams.FieldMediaShiftE = 0.0;
            MskParams.FieldMediaShiftN = 0.0;

            if (MskParams.ProviderShifts != null)
            {
                foreach (var k in MskParams.ProviderShifts.Keys.ToList())
                    MskParams.ProviderShifts[k] = new[] { 0.0, 0.0 };
            }

            if (persistToProfile)
                SaveMskParams(MskParams);
        }

        public static void ResetCurrentProviderShift()
        {
            string key = BaseProvider(CurrentProvider).ToString();
            MskParams.ProviderShifts ??= new();
            MskParams.ProviderShifts[key] = new[] { 0.0, 0.0 };
            SaveMskParams(MskParams);
        }

        public static OrthophotoLayer? LoadOrthophotoWithWorldFile(string imagePath)
        {
            if (!File.Exists(imagePath)) return null;

            string dir = Path.GetDirectoryName(imagePath) ?? string.Empty;
            string baseName = Path.GetFileNameWithoutExtension(imagePath).Trim();
            string ext = Path.GetExtension(imagePath).ToLowerInvariant();

            string[] candidateWorldExts = ext switch
            {
                ".tif" or ".tiff" => new[] { ".tfw", ".tifw", ".wld" },
                ".jpg" or ".jpeg" => new[] { ".jgw", ".jpgw", ".wld" },
                ".png" => new[] { ".pgw", ".pngw", ".wld" },
                _ => new[] { ".wld" }
            };

            string? worldFile = candidateWorldExts
                .SelectMany(w => new[] { Path.Combine(dir, baseName + w), Path.Combine(dir, Path.GetFileNameWithoutExtension(imagePath) + w) })
                .FirstOrDefault(File.Exists);

            var layer = new OrthophotoLayer
            {
                FilePath = imagePath,
                Name = Path.GetFileName(imagePath),
                PixelSizeX = 0.1,
                PixelSizeY = -0.1,
                TopLeftX = 0,
                TopLeftY = 0
            };

            bool hasGeo = false;

            if (!string.IsNullOrEmpty(worldFile))
            {
                var lines = File.ReadAllLines(worldFile)
                    .Where(l => !string.IsNullOrWhiteSpace(l))
                    .Select(l => double.TryParse(l.Trim().Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double v) ? v : 0)
                    .ToList();

                if (lines.Count >= 6)
                {
                    layer.PixelSizeX = lines.ElementAt(0);
                    layer.PixelSizeY = lines.ElementAt(3);
                    layer.TopLeftX = lines.ElementAt(4);
                    layer.TopLeftY = lines.ElementAt(5);
                    hasGeo = true;
                }
            }

            if (!hasGeo && (ext == ".tif" || ext == ".tiff"))
            {
                TryReadGeoTiffTags(imagePath, layer);
            }

            GetOrDecodeBitmap(imagePath, out double scaleFactor);
            if (scaleFactor > 1.0)
            {
                layer.PixelSizeX *= scaleFactor;
                layer.PixelSizeY *= scaleFactor;
            }

            return layer;
        }

        private static void TryReadGeoTiffTags(string tiffPath, OrthophotoLayer layer)
        {
            try
            {
                using var fs = new FileStream(tiffPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var br = new BinaryReader(fs);
                byte b0 = br.ReadByte();
                byte b1 = br.ReadByte();
                bool littleEndian = b0 == 'I' && b1 == 'I';
                if (!littleEndian && !(b0 == 'M' && b1 == 'M')) return;

                ushort magic = ReadUInt16(br, littleEndian);
                if (magic != 42) return;

                uint ifdOffset = ReadUInt32(br, littleEndian);
                fs.Seek(ifdOffset, SeekOrigin.Begin);
                ushort entryCount = ReadUInt16(br, littleEndian);

                double[]? pixelScale = null;
                double[]? tiePoints = null;

                for (int i = 0; i < entryCount; i++)
                {
                    ushort tag = ReadUInt16(br, littleEndian);
                    ushort type = ReadUInt16(br, littleEndian);
                    uint count = ReadUInt32(br, littleEndian);
                    uint valueOrOffset = ReadUInt32(br, littleEndian);
                    if ((tag == 33550 || tag == 33922) && type == 12 && count >= 3)
                    {
                        long saved = fs.Position;
                        fs.Seek(valueOrOffset, SeekOrigin.Begin);
                        var vals = new double[count];
                        for (int k = 0; k < count; k++) vals[k] = ReadDouble(br, littleEndian);
                        if (tag == 33550) pixelScale = vals;
                        else tiePoints = vals;
                        fs.Seek(saved, SeekOrigin.Begin);
                    }
                }
                if (pixelScale != null && pixelScale.Length >= 2 && pixelScale.ElementAt(0) > 0)
                {
                    layer.PixelSizeX = pixelScale.ElementAt(0);
                    layer.PixelSizeY = -Math.Abs(pixelScale.ElementAt(1));
                }
                if (tiePoints != null && tiePoints.Length >= 5)
                {
                    layer.TopLeftX = tiePoints.ElementAt(3) - tiePoints.ElementAt(0) * layer.PixelSizeX;
                    layer.TopLeftY = tiePoints.ElementAt(4) - tiePoints.ElementAt(1) * layer.PixelSizeY;
                }
            }
            catch { }
        }
        private static ushort ReadUInt16(BinaryReader br, bool le)
        {
            var b = br.ReadBytes(2);
            if (!le) Array.Reverse(b);
            return BitConverter.ToUInt16(b, 0);
        }
        private static uint ReadUInt32(BinaryReader br, bool le)
        {
            var b = br.ReadBytes(4);
            if (!le) Array.Reverse(b);
            return BitConverter.ToUInt32(b, 0);
        }
        private static double ReadDouble(BinaryReader br, bool le)
        {
            var b = br.ReadBytes(8);
            if (!le) Array.Reverse(b);
            return BitConverter.ToDouble(b, 0);
        }
        public static SKBitmap? GetOrDecodeBitmap(string path, out double downscaleRatio)
        {
            downscaleRatio = RasterScaleCache.TryGetValue(path, out double r) ? r : 1.0;
            if (BitmapCache.TryGetValue(path, out var existing)) return existing;
            try
            {
                SKBitmap? bmp;
                string ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext == ".tif" || ext == ".tiff")
                {
                    using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                    var frame = decoder.Frames.First();
                    int origW = frame.PixelWidth;
                    int origH = frame.PixelHeight;
                    const int maxPreviewSide = 3500;
                    double ratio = 1.0;
                    if (origW > maxPreviewSide || origH > maxPreviewSide)
                        ratio = Math.Max((double)origW / maxPreviewSide, (double)origH / maxPreviewSide);
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.UriSource = new Uri(path);
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    if (ratio > 1.0)
                        bi.DecodePixelWidth = (int)Math.Round(origW / ratio);
                    bi.EndInit();
                    bi.Freeze();
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bi));
                    using var ms = new MemoryStream();
                    encoder.Save(ms);
                    ms.Position = 0;
                    bmp = SKBitmap.Decode(ms);
                    downscaleRatio = ratio;
                }
                else
                {
                    bmp = SKBitmap.Decode(path);
                }
                RasterScaleCache[path] = downscaleRatio;
                BitmapCache[path] = bmp;
                return bmp;
            }
            catch
            {
                return null;
            }
        }
        public static SKBitmap? GetSatelliteTile(int z, int x, int y, Action onTileLoaded)
        {
            // Фиксируем источник на весь цикл загрузки. Если пользователь переключит слой,
            // уже начатый запрос не должен положить тайл другого провайдера в текущий кэш.
            var provider = CurrentProvider;
            var baseProvider = BaseProvider(provider);
            var tileStore = new SatelliteTileStore(TileCacheFolder);
            string? cacheVariant = GetProviderCacheVariant(provider);
            string providerFolder = tileStore.GetProviderDirectory(provider, cacheVariant);
            Directory.CreateDirectory(providerFolder);
            // Разделители обязательны: склеенные z/x/y давали коллизии между уровнями
            // (например, z=2,x=11 и z=21,x=1). Старые имена читаем только как fallback.
            string key = $"{provider}|{cacheVariant}|{z}|{x}|{y}";
            if (BitmapCache.TryGetValue(key, out var cached) && cached != null) return cached;

            string localPath = tileStore.GetTilePath(provider, z, x, y, cacheVariant);
            string legacyPngPath = Path.Combine(providerFolder, $"{z}{x}{y}.png");
            string legacyJpgPath = Path.Combine(providerFolder, $"{z}{x}{y}.jpg");
            // Старый формат имени неоднозначен на z>=10; не читаем его там,
            // иначе старый тайл другого уровня может ошибочно подменить нужный.
            string cachedPath = File.Exists(localPath) ? localPath :
                (z < 10 && File.Exists(legacyPngPath) ? legacyPngPath :
                (z < 10 ? legacyJpgPath : string.Empty));
            if (File.Exists(cachedPath))
            {
                var bmp = SKBitmap.Decode(cachedPath);
                if (bmp != null)
                {
                    BitmapCache[key] = bmp;
                    LastSatelliteStatus = "Из кэша";
                    return bmp;
                }
            }
            if (PendingTiles.TryAdd(key, true))
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        byte[]? bytes = await FetchTileBytesAsync(BuildTileUrl(provider, z, x, y), baseProvider);
                        var bmp = bytes != null ? SKBitmap.Decode(bytes) : null;

                        if (bmp != null && IsHybridProvider(provider))
                        {
                            // Гибрид: спутник + подписи поверх одним тайлом
                            var labelBytes = await FetchTileBytesAsync(BuildTileUrl(provider, z, x, y, true), baseProvider);
                            var labels = labelBytes != null ? SKBitmap.Decode(labelBytes) : null;
                            if (labels != null)
                            {
                                var merged = new SKBitmap(bmp.Width, bmp.Height);
                                using (var canvas = new SKCanvas(merged))
                                {
                                    canvas.DrawBitmap(bmp, 0, 0);
                                    canvas.DrawBitmap(labels, new SKRect(0, 0, bmp.Width, bmp.Height));
                                }
                                bmp.Dispose();
                                labels.Dispose();
                                bmp = merged;
                            }
                        }

                        if (bmp != null)
                        {
                            using (var img = SKImage.FromBitmap(bmp))
                            using (var data = img.Encode(SKEncodedImageFormat.Png, 92))
                                await tileStore.SaveTileAsync(provider, z, x, y, data.ToArray(), cacheVariant: cacheVariant);

                            BitmapCache[key] = bmp;
                            LastSatelliteStatus = $"ОК (z={z})";
                            onTileLoaded();
                        }
                        else
                        {
                            LastSatelliteStatus = $"нет тайла (z={z})";
                        }
                    }
                    catch (Exception ex)
                    {
                        LastSatelliteStatus = ex.Message;
                    }
                    finally
                    {
                        PendingTiles.TryRemove(key, out _);
                    }
                });
            }
            return null;
        }
        /// <summary>
        /// Пакетно загружает все тайлы заданного уровня внутри географического прямоугольника.
        /// В отличие от GetSatelliteTile, метод не зависит от текущей области просмотра окна.
        /// Результат и манифест сохраняются отдельно для выбранного провайдера и уровня.
        /// </summary>
        /// <summary>
        /// Асинхронно получает один тайл для передачи в соседний модуль.
        /// Возвращает отдельную копию bitmap: вызывающий код может безопасно Dispose().
        /// </summary>
        public static async Task<SKBitmap?> GetSatelliteTileAsync(int z, int x, int y)
        {
            var provider = CurrentProvider;
            var baseProvider = BaseProvider(provider);
            var tileStore = new SatelliteTileStore(TileCacheFolder);
            string? cacheVariant = GetProviderCacheVariant(provider);
            string key = $"{provider}|{cacheVariant}|{z}|{x}|{y}";
            string localPath = tileStore.GetTilePath(provider, z, x, y, cacheVariant);

            if (BitmapCache.TryGetValue(key, out var cached) && cached != null)
                return cached.Copy();

            if (!PendingTiles.TryAdd(key, true))
            {
                for (int attempt = 0; attempt < 120; attempt++)
                {
                    await Task.Delay(100);
                    if (BitmapCache.TryGetValue(key, out cached) && cached != null)
                        return cached.Copy();
                    if (!PendingTiles.ContainsKey(key)) break;
                }

                if (File.Exists(localPath))
                {
                    var fromDisk = SKBitmap.Decode(localPath);
                    if (fromDisk != null)
                    {
                        BitmapCache[key] = fromDisk;
                        return fromDisk.Copy();
                    }
                }
                return null;
            }

            try
            {
                if (File.Exists(localPath))
                {
                    var fromDisk = SKBitmap.Decode(localPath);
                    if (fromDisk != null)
                    {
                        BitmapCache[key] = fromDisk;
                        return fromDisk.Copy();
                    }
                }

                byte[]? bytes = await FetchTileBytesAsync(BuildTileUrl(provider, z, x, y), baseProvider);
                var bitmap = bytes != null ? SKBitmap.Decode(bytes) : null;
                if (bitmap == null) return null;

                if (IsHybridProvider(provider))
                {
                    byte[]? labelBytes = await FetchTileBytesAsync(BuildTileUrl(provider, z, x, y, true), baseProvider);
                    using var labels = labelBytes != null ? SKBitmap.Decode(labelBytes) : null;
                    if (labels != null)
                    {
                        var merged = new SKBitmap(bitmap.Width, bitmap.Height);
                        using (var canvas = new SKCanvas(merged))
                        {
                            canvas.DrawBitmap(bitmap, 0, 0);
                            canvas.DrawBitmap(labels, new SKRect(0, 0, bitmap.Width, bitmap.Height));
                        }
                        bitmap.Dispose();
                        bitmap = merged;
                    }
                }

                using (var image = SKImage.FromBitmap(bitmap))
                using (var encoded = image.Encode(SKEncodedImageFormat.Png, 92))
                    await tileStore.SaveTileAsync(provider, z, x, y, encoded.ToArray(), cacheVariant: cacheVariant);

                BitmapCache[key] = bitmap;
                LastSatelliteStatus = $"ОК (z={z})";
                return bitmap.Copy();
            }
            catch (Exception ex)
            {
                LastSatelliteStatus = ex.Message;
                return null;
            }
            finally
            {
                PendingTiles.TryRemove(key, out _);
            }
        }

        public static async Task<SatelliteRegionDownloadResult> DownloadSatelliteRegionAsync(
            double minLat, double minLon, double maxLat, double maxLon, int zoom,
            IProgress<SatelliteRegionDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (zoom < 0 || zoom > 23) throw new ArgumentOutOfRangeException(nameof(zoom), "Допустимый уровень: 0–23.");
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
            long totalLong = (long)(x1 - x0 + 1) * (y1 - y0 + 1);
            const long maxRegionTiles = 30000;
            if (totalLong > maxRegionTiles)
                throw new InvalidOperationException($"Область на Z{zoom} содержит {totalLong:N0} тайлов. Для защиты от случайной многогигабайтной загрузки разделите её на участки (лимит одного задания — {maxRegionTiles:N0} тайлов).");
            int total = checked((int)totalLong);

            var tileStore = new SatelliteTileStore(TileCacheFolder);
            string? cacheVariant = GetProviderCacheVariant(provider);
            string providerFolder = tileStore.GetZoomDirectory(provider, zoom, cacheVariant);
            Directory.CreateDirectory(providerFolder);
            string manifestPath = tileStore.GetRegionManifestPath(provider, zoom, x0, y0, x1, y1, cacheVariant);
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
                            string path = tileStore.GetTilePath(provider, zoom, tx, ty, cacheVariant);
                            bool ok = false;

                            if (File.Exists(path))
                            {
                                ok = IsUsableSatelliteTile(path, out _);
                            }

                            if (!ok)
                            {
                                byte[]? bytes = await FetchTileBytesAsync(BuildTileUrl(provider, zoom, tx, ty), baseProvider);
                                using var bmp = bytes != null ? SKBitmap.Decode(bytes) : null;

                                if (IsUsableSatelliteTile(bmp, out _))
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
                                        await tileStore.SaveTileAsync(provider, zoom, tx, ty, data.ToArray(), cancellationToken, cacheVariant);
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



        /// <summary>
        /// Read-only probe of native source detail. Compares each child tile with the
        /// matching parent quadrant enlarged to the child's dimensions. Does not write cache
        /// tiles or modify the project.
        /// </summary>
        public static async Task<SatelliteZoomProbeResult> ProbeSatelliteZoomLevelsAsync(
            IReadOnlyList<(double Lat, double Lon)> sampleLocations,
            CancellationToken cancellationToken = default)
        {
            if (sampleLocations == null || sampleLocations.Count == 0)
                throw new ArgumentException("Для проверки нужны координаты внутри области проекта.", nameof(sampleLocations));

            var provider = CurrentProvider;
            var baseProvider = BaseProvider(provider);
            var locations = sampleLocations
                .Where(p => double.IsFinite(p.Lat) && double.IsFinite(p.Lon) &&
                            p.Lat >= -85.05112878 && p.Lat <= 85.05112878 &&
                            p.Lon >= -180 && p.Lon <= 180)
                .Distinct().Take(9).ToList();
            if (locations.Count == 0)
                throw new ArgumentException("Нет допустимых координат WGS-84 для проверки.", nameof(sampleLocations));

            var bitmaps = new Dictionary<string, SKBitmap>(StringComparer.Ordinal);
            var tileStore = new SatelliteTileStore(TileCacheFolder);
            string? cacheVariant = GetProviderCacheVariant(provider);
            int cachedTilesUsed = 0, liveTilesUsed = 0, cachedTilesRejected = 0;
            async Task<SKBitmap?> GetProbeTileAsync(int zoom, int x, int y)
            {
                string key = $"{provider}|{cacheVariant}|{zoom}|{x}|{y}";
                if (bitmaps.TryGetValue(key, out var cached)) return cached;
                cancellationToken.ThrowIfCancellationRequested();

                // Для Z20–Z23 используем скачанные пользователем тайлы, если они есть.
                // Это проверяет реальный локальный кэш, а не только свежий ответ сервера.
                if (zoom <= 23)
                {
                    string cachedPath = tileStore.GetTilePath(provider, zoom, x, y, cacheVariant);
                    if (File.Exists(cachedPath))
                    {
                        var cachedBitmap = SKBitmap.Decode(cachedPath);
                        if (IsUsableSatelliteTile(cachedBitmap, out _))
                        {
                            bitmaps[key] = cachedBitmap!;
                            cachedTilesUsed++;
                            return cachedBitmap;
                        }
                        cachedBitmap?.Dispose();
                        cachedTilesRejected++;
                        return null;
                    }
                }

                liveTilesUsed++;
                byte[]? bytes = await FetchTileBytesAsync(BuildTileUrl(provider, zoom, x, y), baseProvider);
                var bitmap = bytes == null ? null : SKBitmap.Decode(bytes);
                if (!IsUsableSatelliteTile(bitmap, out _))
                {
                    bitmap?.Dispose();
                    return null;
                }
                bitmaps[key] = bitmap!;
                return bitmap;
            }

            static double Gray(SKColor c) => 0.299 * c.Red + 0.587 * c.Green + 0.114 * c.Blue;
            static double Bilinear(double[] values, int width, int height, double x, double y)
            {
                x = Math.Clamp(x, 0, width - 1); y = Math.Clamp(y, 0, height - 1);
                int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
                int x1 = Math.Min(width - 1, x0 + 1), y1 = Math.Min(height - 1, y0 + 1);
                double tx = x - x0, ty = y - y0;
                double a = values[y0 * width + x0] * (1 - tx) + values[y0 * width + x1] * tx;
                double b = values[y1 * width + x0] * (1 - tx) + values[y1 * width + x1] * tx;
                return a * (1 - ty) + b * ty;
            }
            static double LaplacianEnergy(double[] gray, int width, int height)
            {
                if (width < 3 || height < 3) return 0;
                double sum = 0; long count = 0;
                for (int y = 1; y < height - 1; y++)
                    for (int x = 1; x < width - 1; x++)
                    {
                        int i = y * width + x;
                        double lap = 4 * gray[i] - gray[i - 1] - gray[i + 1] - gray[i - width] - gray[i + width];
                        sum += lap * lap; count++;
                    }
                return count == 0 ? 0 : sum / count;
            }
            static (double Mae, double Gain) Compare(SKBitmap parent, SKBitmap child, int qx, int qy)
            {
                int w = child.Width, h = child.Height;
                var parentGray = new double[parent.Width * parent.Height];
                var childGray = new double[w * h];
                for (int y = 0; y < parent.Height; y++)
                    for (int x = 0; x < parent.Width; x++)
                        parentGray[y * parent.Width + x] = Gray(parent.GetPixel(x, y));
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                        childGray[y * w + x] = Gray(child.GetPixel(x, y));

                double x0 = qx * parent.Width / 2.0, y0 = qy * parent.Height / 2.0;
                double sourceW = parent.Width / 2.0, sourceH = parent.Height / 2.0;
                double error = 0;
                var enlarged = new double[w * h];
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        double sx = x0 + (x + 0.5) * sourceW / w - 0.5;
                        double sy = y0 + (y + 0.5) * sourceH / h - 0.5;
                        double value = Bilinear(parentGray, parent.Width, parent.Height, sx, sy);
                        int i = y * w + x;
                        enlarged[i] = value;
                        error += Math.Abs(childGray[i] - value);
                    }
                double baseEnergy = LaplacianEnergy(enlarged, w, h);
                double childEnergy = LaplacianEnergy(childGray, w, h);
                return (error / Math.Max(1, w * h),
                    (childEnergy - baseEnergy) / Math.Max(1.0, baseEnergy) * 100.0);
            }
            static double Median(IEnumerable<double> values)
            {
                var a = values.OrderBy(x => x).ToArray();
                if (a.Length == 0) return 0;
                int m = a.Length / 2;
                return a.Length % 2 == 0 ? (a[m - 1] + a[m]) / 2.0 : a[m];
            }

            try
            {
                var transitions = new List<SatelliteZoomTransitionResult>();
                for (int parentZoom = 20; parentZoom <= 22; parentZoom++)
                {
                    var metrics = new List<(double Mae, double Gain)>();
                    var tileSizes = new List<(int ParentW, int ParentH, int ChildW, int ChildH)>();
                    var seen = new HashSet<(int X, int Y)>();
                    foreach (var location in locations)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var a = LatLonToTile(location.Lat, location.Lon, parentZoom, provider);
                        var b = LatLonToTile(location.Lat, location.Lon, parentZoom + 1, provider);
                        int pMax = (1 << parentZoom) - 1, cMax = (1 << (parentZoom + 1)) - 1;
                        int px = Math.Clamp((int)Math.Floor(a.TileX), 0, pMax);
                        int py = Math.Clamp((int)Math.Floor(a.TileY), 0, pMax);
                        int cx = Math.Clamp((int)Math.Floor(b.TileX), 0, cMax);
                        int cy = Math.Clamp((int)Math.Floor(b.TileY), 0, cMax);
                        if (!seen.Add((px, py))) continue;
                        int qx = cx - px * 2, qy = cy - py * 2;
                        if (qx < 0 || qx > 1 || qy < 0 || qy > 1) continue;
                        var parent = await GetProbeTileAsync(parentZoom, px, py);
                        var child = await GetProbeTileAsync(parentZoom + 1, cx, cy);
                        if (parent == null || child == null) continue;
                        metrics.Add(Compare(parent, child, qx, qy));
                        tileSizes.Add((parent.Width, parent.Height, child.Width, child.Height));
                    }

                    int attempted = seen.Count;
                    int valid = metrics.Count;
                    int detail = metrics.Count(m => m.Mae >= 8.0 && m.Gain >= 20.0);
                    int upscaled = metrics.Count(m => m.Mae <= 4.0 && m.Gain <= 12.0);
                    string verdict, explanation;
                    if (valid == 0)
                    {
                        verdict = "Нет данных";
                        explanation = "Провайдер не отдал пригодные тайлы для сравнения.";
                    }
                    else if (detail >= Math.Max(1, (int)Math.Ceiling(valid * 0.6)))
                    {
                        verdict = "Есть прирост детализации";
                        explanation = "В большинстве проверенных участков дочерние тайлы содержат больше высокочастотных деталей.";
                    }
                    else if (upscaled >= Math.Max(1, (int)Math.Ceiling(valid * 0.6)))
                    {
                        verdict = "Похоже на увеличение";
                        explanation = "Дочерние тайлы в основном повторяют увеличенный фрагмент родительского.";
                    }
                    else
                    {
                        verdict = "Неоднозначно";
                        explanation = "Различия не позволяют уверенно подтвердить прирост исходной детализации.";
                    }

                    string sizeText = tileSizes.Count == 0 ? "размер неизвестен" :
                        $"{tileSizes[0].ParentW}×{tileSizes[0].ParentH} → {tileSizes[0].ChildW}×{tileSizes[0].ChildH} px";
                    transitions.Add(new SatelliteZoomTransitionResult(
                        parentZoom, parentZoom + 1, attempted, valid,
                        valid == 0 ? 0 : metrics.Average(m => m.Mae),
                        valid == 0 ? 0 : Median(metrics.Select(m => m.Gain)),
                        sizeText, verdict, explanation));
                }

                string summary = $"Проверка источника {provider}: {locations.Count} точек области. " +
                    string.Join(" ", transitions.Select(t =>
                        $"Z{t.ParentZoom}→Z{t.ChildZoom}: {t.Verdict} ({t.ValidSamples}/{t.Samples} тайлов; {t.TileSizes}; " +
                        $"MAE={t.MeanAbsoluteDifference:F1}; прирост резкости={t.MedianSharpnessGainPercent:+0.0;-0.0;0.0}%). {t.Explanation}"));
                summary += $" Источники тайлов: из локального кэша {cachedTilesUsed}, напрямую от провайдера {liveTilesUsed}, непригодных кэшированных {cachedTilesRejected}.";
                summary += " Проверка выборочная: весь участок не скачивается, проект и постоянный кэш не меняются.";
                return new SatelliteZoomProbeResult(provider, locations.Count, transitions, summary);
            }
            finally
            {
                foreach (var bitmap in bitmaps.Values) bitmap.Dispose();
            }
        }

        /// <summary>
        /// Собирает геопривязанный растр только из постоянного локального кэша.
        /// Проверяет полное покрытие прямоугольника на каждом уровне и выбирает
        /// самый детальный целиком доступный уровень. Сетевые запросы не выполняются.
        /// </summary>
        public static CachedSatelliteRasterResult BuildCachedSatelliteRasterForMskBox(
            double minE, double minN, double maxE, double maxN,
            Func<double, double, (double Lat, double Lon)> mskToWgs84,
            int maxZoom = 23, int minZoom = 14)
        {
            if (mskToWgs84 == null) throw new ArgumentNullException(nameof(mskToWgs84));
            if (!double.IsFinite(minE) || !double.IsFinite(minN) ||
                !double.IsFinite(maxE) || !double.IsFinite(maxN) ||
                maxE <= minE || maxN <= minN)
                return new CachedSatelliteRasterResult(null, 0, 0, 0, 0, "Некорректная область для спутниковой векторизации.");

            var provider = CurrentProvider;
            string? cacheVariant = GetProviderCacheVariant(provider);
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
            int firstZoom = Math.Clamp(maxZoom, 0, 23);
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
                long totalLong = (long)(x1 - x0 + 1) * (y1 - y0 + 1);
                int total = totalLong > int.MaxValue ? int.MaxValue : (int)totalLong;
                // Сохраняем диагностику именно для максимального запрошенного уровня,
                // а не затираем её результатами последующих fallback-уровней.
                if (!highestLevelRecorded)
                {
                    highestTotal = total;
                    highestLevelRecorded = true;
                }

                // Защита от случайного выделения области размером в сотни тысяч тайлов.
                if (total <= 0 || total > 30000)
                {
                    if (zoom == firstZoom) highestMissing = total;
                    continue;
                }

                int missing = 0;
                for (int x = x0; x <= x1; x++)
                {
                    for (int y = y0; y <= y1; y++)
                    {
                        string path = store.GetTilePath(provider, zoom, x, y, cacheVariant);
                        if (!store.IsValidTile(provider, zoom, x, y, cacheVariant) ||
                            !IsUsableSatelliteTile(path, out _))
                        {
                            missing++;
                            continue;
                        }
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
                double scale = Math.Min(1.0, Math.Min(16384.0 / width,
                    Math.Min(16384.0 / height, Math.Sqrt(64000000.0 / ((double)width * height)))));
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
                            string path = store.GetTilePath(provider, zoom, x, y, cacheVariant);
                            using var tile = SKBitmap.Decode(path);
                            if (tile == null) throw new InvalidDataException($"Тайл Z{zoom}/{x}/{y} повреждён во время сборки.");

                            var nw = TileToLatLon(x, y, zoom);
                            var ne = TileToLatLon(x + 1, y, zoom);
                            var sw = TileToLatLon(x, y + 1, zoom);
                            var se = TileToLatLon(x + 1, y + 1, zoom);
                            var corners = new[]
                            {
                                Wgs84ToMsk25(nw.Lat, nw.Lon),
                                Wgs84ToMsk25(ne.Lat, ne.Lon),
                                Wgs84ToMsk25(sw.Lat, sw.Lon),
                                Wgs84ToMsk25(se.Lat, se.Lon)
                            };

                            // В МСК-25 границы тайла могут быть слегка повёрнуты относительно осей растра.
                            // Ограничивающий прямоугольник считаем по всем четырём углам, а не по диагонали NW–SE:
                            // это не оставляет прозрачных клиньев между соседними тайлами.
                            float left = (float)((corners.Min(p => p.CadX) + providerShift.ShiftE - minE) / (maxE - minE) * width);
                            float right = (float)((corners.Max(p => p.CadX) + providerShift.ShiftE - minE) / (maxE - minE) * width);
                            float top = (float)((maxN - (corners.Max(p => p.CadY) + providerShift.ShiftN)) / (maxN - minN) * height);
                            float bottom = (float)((maxN - (corners.Min(p => p.CadY) + providerShift.ShiftN)) / (maxN - minN) * height);
                            var destination = new SKRect(
                                left - 1.5f,
                                top - 1.5f,
                                right + 1.5f,
                                bottom + 1.5f);
                            if (destination.Width > 0 && destination.Height > 0)
                                canvas.DrawBitmap(tile, destination);
                        }
                    }

                    canvas.Restore();
                    canvas.Flush();
                    string note = downsampled
                        ? $" ВНИМАНИЕ: мозаика уменьшена до {width}×{height} px (лимит 64 млн пикселей/16384 px); исходные тайлы Z{zoom} имеют более высокую детализацию. Для полной детализации требуется блочная обработка."
                        : string.Empty;
                    string fallbackNote = zoom < firstZoom
                        ? $" Запрошенный Z{firstZoom} не прошёл проверку полноты/качества ({highestMissing} тайлов отсутствуют, повреждены или имеют чёрную полосу по краю); использован ближайший полный уровень Z{zoom}."
                        : string.Empty;
                    double actualMppE = (maxE - minE) / width;
                    double actualMppN = (maxN - minN) / height;
                    return new CachedSatelliteRasterResult(output, zoom, total, total, 0,
                        $"Собран локальный растр {provider}, Z{zoom}: {total} тайлов, {width}×{height} px, шаг пикселя по МСК-25 ≈ {actualMppE:F3}×{actualMppN:F3} м/px.{fallbackNote}{note}");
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

        /// <summary>Гибридные режимы: подложка + слой подписей сверху.</summary>
        private static bool IsHybridProvider(SatelliteProvider p) =>
            p == SatelliteProvider.YandexHybrid || p == SatelliteProvider.GoogleHybrid;

        private static string? GetProviderCacheVariant(SatelliteProvider provider)
        {
            if (provider != SatelliteProvider.PlanetaryComputer) return null;
            string template = AppSettingsManager.Current.PlanetaryComputerTileUrlTemplate ?? string.Empty;
            if (string.IsNullOrWhiteSpace(template)) return null;
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(template)))[..12];
        }

        private static SatelliteProvider BaseProvider(SatelliteProvider p) => p switch
        {
            SatelliteProvider.YandexHybrid => SatelliteProvider.YandexSatellite,
            SatelliteProvider.GoogleHybrid => SatelliteProvider.GoogleSatellite,
            _ => p
        };

        private static string BuildTileUrl(SatelliteProvider provider, int z, int x, int y, bool labelsLayer = false)
        {
            int serverIdx = Math.Abs(x + y) % 4;
            provider = BaseProvider(provider);

            var adaptedUrl = SatelliteProviderAdapters.TryBuildTileUrl(
                provider, z, x, y,
                AppSettingsManager.Current.CustomSatelliteUrlTemplate,
                AppSettingsManager.Current.SatelliteApiKey,
                AppSettingsManager.Current.PlanetaryComputerTileUrlTemplate);
            if (!string.IsNullOrWhiteSpace(adaptedUrl)) return adaptedUrl;

            return provider switch
            {
                SatelliteProvider.MapTilerSatellite => adaptedUrl ?? string.Empty,
                SatelliteProvider.PlanetaryComputer => adaptedUrl ?? string.Empty,
                SatelliteProvider.CustomXYZ => adaptedUrl ?? string.Empty,

                // У Яндекса публичный слой подписей недоступен: запрос l=skl возвращает ту же
                // картинку, что и спутник. Поэтому подписи для гибрида берём со слоя ArcGIS.
                SatelliteProvider.YandexSatellite => labelsLayer
                    ? $"https://server.arcgisonline.com/ArcGIS/rest/services/Reference/World_Boundaries_and_Places/MapServer/tile/{z}/{y}/{x}"
                    : $"https://core-sat.maps.yandex.net/tiles?l=sat&v=3.1024&x={x}&y={y}&z={z}&scale=1&lang=ru_RU",

                SatelliteProvider.GoogleSatellite => labelsLayer
                    ? $"https://server.arcgisonline.com/ArcGIS/rest/services/Reference/World_Boundaries_and_Places/MapServer/tile/{z}/{y}/{x}"
                    : $"https://mt{serverIdx}.google.com/vt/lyrs=s&x={x}&y={y}&z={z}",

                SatelliteProvider.BingSatellite =>
                    $"https://ecn.t{serverIdx}.tiles.virtualearth.net/tiles/a{TileXYToQuadKey(x, y, z)}.jpeg?g=1",

                SatelliteProvider.OpenStreetMap =>
                    $"https://tile.openstreetmap.org/{z}/{x}/{y}.png",

                _ =>
                    $"https://server.arcgisonline.com/ArcGIS/rest/services/World_Imagery/MapServer/tile/{z}/{y}/{x}"
            };
        }

        /// <summary>
        /// Rejects empty/error tiles and obvious black edge strips before they enter the persistent cache.
        /// This is deliberately conservative: dark asphalt/roofs inside a tile are retained.
        /// </summary>
        private static bool IsUsableSatelliteTile(string path, out string reason)
        {
            reason = string.Empty;
            if (!File.Exists(path))
            {
                reason = "файл тайла отсутствует";
                return false;
            }
            using var bitmap = SKBitmap.Decode(path);
            return IsUsableSatelliteTile(bitmap, out reason);
        }

        private static bool IsUsableSatelliteTile(SKBitmap? bitmap, out string reason)
        {
            reason = string.Empty;
            if (bitmap == null || bitmap.Width < 128 || bitmap.Height < 128)
            {
                reason = "тайл не декодируется или имеет неожиданно малый размер";
                return false;
            }

            // Проверяем узкую полосу вдоль каждого края. Полностью/почти полностью чёрная
            // кромка характерна для пустого ответа/ошибочного тайла и не должна становиться
            // частью мозаики. Тёмные участки внутри снимка этим тестом не затрагиваются.
            const int edgeWidth = 4;
            const int darkThreshold = 10;
            var leftDark = new int[edgeWidth];
            var rightDark = new int[edgeWidth];
            var topDark = new int[edgeWidth];
            var bottomDark = new int[edgeWidth];
            for (int y = 0; y < bitmap.Height; y++)
            {
                for (int k = 0; k < edgeWidth; k++)
                {
                    var left = bitmap.GetPixel(k, y);
                    var right = bitmap.GetPixel(bitmap.Width - 1 - k, y);
                    if (left.Red <= darkThreshold && left.Green <= darkThreshold && left.Blue <= darkThreshold) leftDark[k]++;
                    if (right.Red <= darkThreshold && right.Green <= darkThreshold && right.Blue <= darkThreshold) rightDark[k]++;
                }
            }
            for (int x = 0; x < bitmap.Width; x++)
            {
                for (int k = 0; k < edgeWidth; k++)
                {
                    var top = bitmap.GetPixel(x, k);
                    var bottom = bitmap.GetPixel(x, bitmap.Height - 1 - k);
                    if (top.Red <= darkThreshold && top.Green <= darkThreshold && top.Blue <= darkThreshold) topDark[k]++;
                    if (bottom.Red <= darkThreshold && bottom.Green <= darkThreshold && bottom.Blue <= darkThreshold) bottomDark[k]++;
                }
            }

            // Проверяем каждую линию края отдельно: даже однопиксельная чёрная полоса
            // не должна растворяться в среднем значении четырёх сторон.
            if (leftDark.Any(v => v / (double)bitmap.Height >= 0.90) ||
                rightDark.Any(v => v / (double)bitmap.Height >= 0.90) ||
                topDark.Any(v => v / (double)bitmap.Width >= 0.90) ||
                bottomDark.Any(v => v / (double)bitmap.Width >= 0.90))
            {
                reason = "одна из линий края тайла почти полностью чёрная";
                return false;
            }

            // Дополнительная проверка сплошного чёрного/пустого ответа по равномерной выборке.
            int dark = 0, samples = 0;
            for (int y = 4; y < bitmap.Height; y += 12)
            {
                for (int x = 4; x < bitmap.Width; x += 12)
                {
                    var pixel = bitmap.GetPixel(x, y);
                    if (pixel.Red <= darkThreshold && pixel.Green <= darkThreshold && pixel.Blue <= darkThreshold)
                        dark++;
                    samples++;
                }
            }
            if (samples > 0 && dark / (double)samples >= 0.90)
            {
                reason = "тайл почти полностью чёрный";
                return false;
            }
            return true;
        }

        /// <summary>Скачивание тайла без разбора — нужно и для подложки, и для слоя подписей.</summary>
        private static async Task<byte[]?> FetchTileBytesAsync(string url, SatelliteProvider provider)
        {
            // Сетевые сбои отдельных тайлов не должны превращаться в постоянные пустые
            // квадраты мозаики. Повторяем временные ошибки до трёх раз.
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/apng,image/*;q=0.8");
                    req.Headers.TryAddWithoutValidation("Accept-Language", "ru-RU,ru;q=0.9,en;q=0.8");
                    req.Headers.TryAddWithoutValidation("Referer", provider == SatelliteProvider.YandexSatellite
                        ? "https://yandex.ru/maps/"
                        : (provider == SatelliteProvider.GoogleSatellite ? "https://www.google.com/maps/" : "https://www.bing.com/maps/"));
                    req.Headers.TryAddWithoutValidation("User-Agent",
                        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/120.0 Safari/537.36");

                    using var resp = await Http.SendAsync(req);
                    if (resp.IsSuccessStatusCode)
                    {
                        var bytes = await resp.Content.ReadAsByteArrayAsync();
                        if (bytes.Length > 250)
                        {
                            using var decoded = SKBitmap.Decode(bytes);
                            if (decoded != null && decoded.Width > 0 && decoded.Height > 0)
                                return bytes;
                        }
                    }
                    else if ((int)resp.StatusCode < 500 &&
                             resp.StatusCode != System.Net.HttpStatusCode.RequestTimeout &&
                             resp.StatusCode != System.Net.HttpStatusCode.TooManyRequests)
                    {
                        // 4xx (кроме 408/429) обычно означает отсутствие такого тайла/доступа.
                        return null;
                    }
                }
                catch
                {
                    // Повторяем временные сетевые ошибки и ошибки неполного ответа.
                }

                if (attempt < 2)
                    await Task.Delay(attempt == 0 ? 250 : 700);
            }

            return null;
        }

        private static string TileXYToQuadKey(int tileX, int tileY, int levelOfDetail)
        {
            var quadKey = new StringBuilder();
            for (int i = levelOfDetail; i > 0; i--)
            {
                char digit = '0';
                int mask = 1 << (i - 1);
                if ((tileX & mask) != 0) digit++;
                if ((tileY & mask) != 0) digit += (char)2;
                quadKey.Append(digit);
            }
            return quadKey.ToString();
        }
        /// <summary>
        /// Controller axis order is explicit: X is Northing and Y is Easting.
        /// Never infer axis order from coordinate magnitudes.
        /// </summary>
        public static (double Lat, double Lon) MskVladivostokToWgs84(double xNorth, double yEast)
        {
            var p = MskVladik;
            double locN = xNorth;
            double locE = yEast;
            double rotRad = -(p.RotationSec / 206264.806247);
            double dN = (locN - p.DxNorth) / p.PlanScaleK;
            double dE = (locE - p.DyEast) / p.PlanScaleK;
            double projN = dN * Math.Cos(rotRad) - dE * Math.Sin(rotRad);
            double projE = dN * Math.Sin(rotRad) + dE * Math.Cos(rotRad);
            double easting = (projE - p.FalseEasting) / p.ScaleFactor;
            double northing = (projN - p.FalseNorthing) / p.ScaleFactor;
            double a = p.SemiMajorAxisA;
            double f = 1.0 / p.InvFlattening;
            double e2 = 2 * f - f * f;
            double ePrime2 = e2 / (1.0 - e2);
            double mu = northing / (a * (1.0 - e2 / 4.0 - 3.0 * e2 * e2 / 64.0 - 5.0 * e2 * e2 * e2 / 256.0));
            double e1 = (1.0 - Math.Sqrt(1.0 - e2)) / (1.0 + Math.Sqrt(1.0 - e2));
            double phi1 = mu
            + (3.0 * e1 / 2.0 - 27.0 * Math.Pow(e1, 3) / 32.0) * Math.Sin(2.0 * mu)
            + (21.0 * e1 * e1 / 16.0 - 55.0 * Math.Pow(e1, 4) / 32.0) * Math.Sin(4.0 * mu)
            + (151.0 * Math.Pow(e1, 3) / 96.0) * Math.Sin(6.0 * mu);
            double sinPhi1 = Math.Sin(phi1);
            double cosPhi1 = Math.Cos(phi1);
            double tanPhi1 = Math.Tan(phi1);
            double n1 = a / Math.Sqrt(1.0 - e2 * sinPhi1 * sinPhi1);
            double t1 = tanPhi1 * tanPhi1;
            double c1 = ePrime2 * cosPhi1 * cosPhi1;
            double r1 = a * (1.0 - e2) / Math.Pow(1.0 - e2 * sinPhi1 * sinPhi1, 1.5);
            double d = easting / n1;
            double latRad = phi1 - (n1 * tanPhi1 / r1) * (
            d * d / 2.0
            - (5.0 + 3.0 * t1 + 10.0 * c1 - 4.0 * c1 * c1 - 9.0 * ePrime2) * Math.Pow(d, 4) / 24.0
            + (61.0 + 90.0 * t1 + 298.0 * c1 + 45.0 * t1 * t1 - 252.0 * ePrime2 - 3.0 * c1 * c1) * Math.Pow(d, 6) / 720.0);
            double lonRad = (p.CentralMeridianDeg * Math.PI / 180.0) + (
            d
            - (1.0 + 2.0 * t1 + c1) * Math.Pow(d, 3) / 6.0
            + (5.0 - 2.0 * c1 + 28.0 * t1 - 3.0 * c1 * c1 + 8.0 * ePrime2 + 24.0 * t1 * t1) * Math.Pow(d, 5) / 120.0) / cosPhi1;
            return (latRad * 180.0 / Math.PI, lonRad * 180.0 / Math.PI);
        }
        public static (double CadX, double CadY) MskVladivostokToMsk25(double xNorth, double yEast)
        {
            var (lat, lon) = MskVladivostokToWgs84(xNorth, yEast);
            return Wgs84ToMsk25(lat, lon);
        }

        /// <summary>
        /// Geodetic tablet transformation. Deliberately excludes display-only satellite shifts:
        /// tablet/survey coordinates must not inherit manual raster alignment offsets.
        /// </summary>
        /// <summary>
        /// Empirical local transformation fitted from 1,212 corresponding point entities
        /// and 3,635 matching text insertions in the Borisенко 48 DXF pair.
        /// Input/output axes are DXF X=Easting, Y=Northing; units are metres.
        /// This is the dedicated tablet transition МСК Владивосток -> МСК-25 (zone 1).
        /// Do not route tablet coordinates through the generic geodetic controller profile.
        /// </summary>
        public static (double CadX, double CadY) MskVladivostokToMsk25ForGeodesy(double xOrE, double yOrN)
        {
            const double a11 = 1.000007118957445;
            const double a12 = -0.01530449104495801;
            const double a21 = 0.01530446745877805;
            const double a22 = 1.000006649913921;
            const double tx = 1369348.770478532;
            const double ty = 316915.6743814672;
            double east25 = a11 * xOrE + a12 * yOrN + tx;
            double north25 = a21 * xOrE + a22 * yOrN + ty;
            return (east25, north25);
        }
        public static (double Lat, double Lon) Msk25ToWgs84(double eastCad, double northCad) =>
            Msk25ToWgs84Core(eastCad, northCad, applyDisplayShifts: true);

        /// <summary>Geodetic inverse for external elevation sources; never applies satellite-tile display shifts.</summary>
        public static (double Lat, double Lon) Msk25ToWgs84ForGeodesy(double eastCad, double northCad) =>
            Msk25ToWgs84Core(eastCad, northCad, applyDisplayShifts: false);

        private static (double Lat, double Lon) Msk25ToWgs84Core(
            double eastCad, double northCad, bool applyDisplayShifts)
        {
            var p = MskParams;
            if (applyDisplayShifts)
            {
                var tileShift = GetCurrentProviderShift();
                eastCad -= (p.UserShiftE + tileShift.ShiftE);
                northCad -= (p.UserShiftN + tileShift.ShiftN);
            }

            // 1. Обратная 2D-калибровка плана PRIN-VLVS -> плоские координаты Гаусса-Крюгера (СК-42)
            double dE = (eastCad - p.OriginE - p.DeltaE) / p.PlanScale;
            double dN = (northCad - p.OriginN - p.DeltaN) / p.PlanScale;
            double rotRad = -(p.RotationSec / 206264.806247);
            double projE = p.OriginE + dE * Math.Cos(rotRad) - dN * Math.Sin(rotRad);
            double projN = p.OriginN + dE * Math.Sin(rotRad) + dN * Math.Cos(rotRad);

            // 2. Обратная проекция Гаусса-Крюгера на эллипсоиде Красовского 1940
            double xGk = projN - p.FalseNorthing;
            double yGk = projE - p.FalseEasting;
            var (bKras, lKras) = InverseGaussKruger(xGk, yGk, KrasovskyA, KrasovskyF, p.CentralMeridianDeg, p.ScaleFactor);

            // 3. Переход СК-42 (Красовский 1940) -> WGS-84 по ГОСТ 32453-2017
            var (xK, yK, zK) = GeodeticToCartesian(bKras, lKras, 0.0, KrasovskyA, KrasovskyF);
            double rx = p.RxSec / 206264.806247;
            double ry = p.RySec / 206264.806247;
            double rz = p.RzSec / 206264.806247;
            double m = 1.0 + p.Ppm * 1e-6;

            double xW = p.Dx + m * (xK + rz * yK - ry * zK);
            double yW = p.Dy + m * (-rz * xK + yK + rx * zK);
            double zW = p.Dz + m * (ry * xK - rx * yK + zK);

            var (bWgs, lWgs, _) = CartesianToGeodetic(xW, yW, zW, Wgs84A, Wgs84F);
            return (bWgs, lWgs);
        }

        public static (double CadX, double CadY) Wgs84ToMsk25(double latDeg, double lonDeg) =>
            Wgs84ToMsk25Core(latDeg, lonDeg, applyDisplayShift: true);

        /// <summary>Geodetic forward transform for external DEMs; excludes display-only satellite offsets.</summary>
        public static (double CadX, double CadY) Wgs84ToMsk25ForGeodesy(double latDeg, double lonDeg) =>
            Wgs84ToMsk25Core(latDeg, lonDeg, applyDisplayShift: false);

        private static (double CadX, double CadY) Wgs84ToMsk25Core(
            double latDeg, double lonDeg, bool applyDisplayShift)
        {
            var p = MskParams;

            // 1. Обратный переход WGS-84 -> СК-42 (Красовский 1940) по ГОСТ 32453-2017
            var (xW, yW, zW) = GeodeticToCartesian(latDeg, lonDeg, 0.0, Wgs84A, Wgs84F);
            double rx = p.RxSec / 206264.806247;
            double ry = p.RySec / 206264.806247;
            double rz = p.RzSec / 206264.806247;
            double invM = 1.0 / (1.0 + p.Ppm * 1e-6);

            double dx = (xW - p.Dx) * invM;
            double dy = (yW - p.Dy) * invM;
            double dz = (zW - p.Dz) * invM;

            double xK = dx - rz * dy + ry * dz;
            double yK = rz * dx + dy - rx * dz;
            double zK = -ry * dx + rx * dy + dz;

            var (bKras, lKras, _) = CartesianToGeodetic(xK, yK, zK, KrasovskyA, KrasovskyF);

            // 2. Прямая проекция Гаусса-Крюгера на эллипсоиде Красовского 1940
            var (xGk, yGk) = ForwardGaussKruger(bKras, lKras, KrasovskyA, KrasovskyF, p.CentralMeridianDeg, p.ScaleFactor);
            double projN = xGk + p.FalseNorthing;
            double projE = yGk + p.FalseEasting;

            // 3. Прямая 2D-калибровка плана PRIN-VLVS -> МСК-25 (1 зона)
            double dE = projE - p.OriginE;
            double dN = projN - p.OriginN;
            double rotRad = p.RotationSec / 206264.806247;
            double eastCad = p.OriginE + p.PlanScale * (dE * Math.Cos(rotRad) - dN * Math.Sin(rotRad)) + p.DeltaE;
            double northCad = p.OriginN + p.PlanScale * (dE * Math.Sin(rotRad) + dN * Math.Cos(rotRad)) + p.DeltaN;

            return applyDisplayShift
                ? (eastCad + p.UserShiftE, northCad + p.UserShiftN)
                : (eastCad, northCad);
        }

        public static (double TileX, double TileY) LatLonToTile(double lat, double lon, int zoom) =>
            LatLonToTile(lat, lon, zoom, CurrentProvider);

        private static (double TileX, double TileY) LatLonToTile(double lat, double lon, int zoom, SatelliteProvider provider)
        {
            double n = Math.Pow(2.0, zoom);
            double x = (lon + 180.0) / 360.0 * n;
            if (BaseProvider(provider) == SatelliteProvider.YandexSatellite)
            {
                const double e = 0.0818191908426;
                double latRad = lat * Math.PI / 180.0;
                double esin = e * Math.Sin(latRad);
                double mercY = Math.Log(Math.Tan(Math.PI / 4.0 + latRad / 2.0) * Math.Pow((1.0 - esin) / (1.0 + esin), e / 2.0));
                double yYandex = (1.0 - mercY / Math.PI) / 2.0 * n;
                return (x, yYandex);
            }
            double latR = lat * Math.PI / 180.0;
            double y = (1.0 - Math.Log(Math.Tan(latR) + 1.0 / Math.Cos(latR)) / Math.PI) / 2.0 * n;
            return (x, y);
        }
        public static (double Lat, double Lon) TileToLatLon(double tileX, double tileY, int zoom)
        {
            double n = Math.Pow(2.0, zoom);
            double lon = tileX / n * 360.0 - 180.0;
            if (BaseProvider(CurrentProvider) == SatelliteProvider.YandexSatellite)
            {
                const double e = 0.0818191908426;
                double mercY = Math.PI * (1.0 - 2.0 * tileY / n);
                double phi = Math.PI / 2.0 - 2.0 * Math.Atan(Math.Exp(-mercY));
                for (int i = 0; i < 6; i++)
                {
                    double esin = e * Math.Sin(phi);
                    phi = Math.PI / 2.0 - 2.0 * Math.Atan(Math.Exp(-mercY) * Math.Pow((1.0 - esin) / (1.0 + esin), e / 2.0));
                }
                return (phi * 180.0 / Math.PI, lon);
            }
            double latRad = Math.Atan(Math.Sinh(Math.PI * (1.0 - 2.0 * tileY / n)));
            return (latRad * 180.0 / Math.PI, lon);
        }
        public static (double ProjX, double ProjY) ProjectPoint3D(
        double x, double y, double zMeters,
        double centerX, double centerY,
        double yawDeg, double pitchDeg, double zScale)
        {
            double dx = x - centerX;
            double dy = y - centerY;
            double dz = zMeters * zScale;
            double yaw = yawDeg * Math.PI / 180.0;
            double pitch = pitchDeg * Math.PI / 180.0;
            double rx = dx * Math.Cos(yaw) - dy * Math.Sin(yaw);
            double ry = dx * Math.Sin(yaw) + dy * Math.Cos(yaw);
            double screenX = centerX + rx;
            double screenY = centerY + ry * Math.Cos(pitch) + dz * Math.Sin(pitch);
            return (screenX, screenY);
        }
    
public static SKColor? SampleTerrainColorAtMsk25(double cadX, double cadY, IEnumerable<OrthophotoLayer>? orthophotos)
        {
            // 1. Сначала проверяем загруженные ортофотопланы
            if (orthophotos != null)
            {
                foreach (var ortho in orthophotos)
                {
                    if (!ortho.IsVisible || ortho.PixelSizeX == 0 || ortho.PixelSizeY == 0) continue;
                    var bmp = GetOrDecodeBitmap(ortho.FilePath, out _);
                    if (bmp == null) continue;

                    int px = (int)((cadX - ortho.TopLeftX) / ortho.PixelSizeX);
                    int py = (int)((cadY - ortho.TopLeftY) / ortho.PixelSizeY);
                    if (px >= 0 && px < bmp.Width && py >= 0 && py < bmp.Height)
                        return bmp.GetPixel(px, py);
                }
            }

            // 2. Если ортофото нет — берём пиксель из спутниковых тайлов.
            // Msk25ToWgs84 сам применяет пользовательский и провайдерский сдвиги.
            // Повторное вычитание сдвига здесь смещало выборку спутникового пикселя дважды.
            var (lat, lon) = Msk25ToWgs84(cadX, cadY);
            if (double.IsNaN(lat) || lat < -85 || lat > 85) return null;

            var tileStore = new SatelliteTileStore(TileCacheFolder);
            string? cacheVariant = GetProviderCacheVariant(CurrentProvider);
            string providerFolder = tileStore.GetProviderDirectory(CurrentProvider, cacheVariant);
            if (!Directory.Exists(providerFolder)) return null;

            // Ищем наиболее детальный доступный тайл в памяти или на диске (от z=21 до z=14)
            for (int z = 21; z >= 14; z--)
            {
                var (txF, tyF) = LatLonToTile(lat, lon, z);
                int tx = (int)Math.Floor(txF);
                int ty = (int)Math.Floor(tyF);

                string key = $"{CurrentProvider}|{cacheVariant}|{z}|{tx}|{ty}";
                SKBitmap? tileBmp = null;

                if (BitmapCache.TryGetValue(key, out var cached) && cached != null)
                {
                    tileBmp = cached;
                }
                else
                {
                    string localPath = tileStore.GetTilePath(CurrentProvider, z, tx, ty, cacheVariant);
                    string legacyPngPath = Path.Combine(providerFolder, $"{z}{tx}{ty}.png");
                    string legacyJpgPath = Path.Combine(providerFolder, $"{z}{tx}{ty}.jpg");
                    string cachedPath = File.Exists(localPath) ? localPath :
                        (z < 10 && File.Exists(legacyPngPath) ? legacyPngPath :
                        (z < 10 ? legacyJpgPath : string.Empty));
                    if (!string.IsNullOrEmpty(cachedPath) && File.Exists(cachedPath))
                    {
                        tileBmp = SKBitmap.Decode(cachedPath);
                        if (tileBmp != null) BitmapCache[key] = tileBmp;
                    }
                }

                if (tileBmp != null)
                {
                    int px = Math.Clamp((int)((txF - tx) * tileBmp.Width), 0, tileBmp.Width - 1);
                    int py = Math.Clamp((int)((tyF - ty) * tileBmp.Height), 0, tileBmp.Height - 1);
                    return tileBmp.GetPixel(px, py);
                }
            }

            return null;
        }

    }
}
