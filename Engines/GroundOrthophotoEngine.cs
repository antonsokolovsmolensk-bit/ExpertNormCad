using ExpertNormCAD.Core;
using OpenCvSharp;
using Microsoft.Data.Sqlite;
using SkiaSharp;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Автономный движок ортофотопланов наземной съёмки GoPro / Insta360:
    /// 1) фильтр строго одного дня выезда;
    /// 2) нарезка сферических панорам 360° на четыре перспективных сенсора одной COLMAP camera rig;
    /// 3) rig-aware sequential matching, GNSS priors и ортопроекция в МСК-25.
    /// Надирный конвейер БПЛА (PhotogrammetryEngine) не затрагивается.
    /// </summary>
    public static partial class GroundOrthophotoEngine
    {
        public enum GoProReconstructionMode
        {
            PerspectiveRig,
            SphericalNative,
            CompareSequential
        }

        public static List<OrthophotoLayer> BakedGoProOrthophotos { get; } = new();
        public static List<(double E, double N)> LastSphericalSparseMapPoints { get; } = new();
        public static List<(double E, double N, double Z, uint ColorBgra)> LastDense3DPoints { get; } = new();
        private static volatile bool _cancelRequested;
        private static Process? _activeProcess;
        // OpenMVS runs outside the COLMAP process; cancellation must reach its process tree too.
        private static CancellationTokenSource _denseCancellation = new();

        private sealed class GroundCamMeta
        {
            public string FileName = string.Empty;
            public double MskE;
            public double MskN;
            public double Alt;
            public double YawDeg;
            public bool IsPanoSlice;
        }

        private sealed class GroundColmapCam
        {
            public string FileName = string.Empty;
            public double R00, R01, R02, Tx;
            public double R10, R11, R12, Ty;
            public double R20, R21, R22, Tz;
            public double Cx, Cy, Cz;
            public double MskE, MskN, Alt;
            public double CenterE, CenterN, Pad;
        }

        public static void StopForApplicationExit()
        {
            _cancelRequested = true;
            try { _denseCancellation.Cancel(); } catch { }
            GroundColmapProcessSupervisor.StopAll(rejectFutureProcesses: true);
        }

        public static void CancelReconstruction()
        {
            _cancelRequested = true;
            try { _denseCancellation.Cancel(); } catch { }
            try
            {
                if (_activeProcess != null && !_activeProcess.HasExited)
                    _activeProcess.Kill(entireProcessTree: true);
            }
            catch { }
            GroundColmapProcessSupervisor.StopAll();
        }

        public static (bool Success, OrthophotoLayer? Ortho, string Message) BuildGoProOrthoFromSession(
            string sessionFolder,
            UnifiedProjectModel project,
            ProgressCallback? onProgress = null,
            IReadOnlyList<string>? additionalSourceFolders = null,
            IReadOnlyList<(double E, double N)>? selectionPolygon = null,
            bool explicitFolderSelection = false,
            GoProReconstructionMode reconstructionMode = GoProReconstructionMode.PerspectiveRig)
        {
            using var operationLease = GroundColmapProcessSupervisor.BeginOperation();
            LastSphericalSparseMapPoints.Clear();
            try { _denseCancellation.Cancel(); _denseCancellation.Dispose(); } catch { }
            _denseCancellation = new CancellationTokenSource();
            _cancelRequested = false;
            var sourceRoots = new[] { sessionFolder }
                .Concat(additionalSourceFolders ?? Array.Empty<string>())
                .Where(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p))
                .Select(p => Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (sourceRoots.Length == 0)
                return (false, null, "Не найдены папки исходной съёмки GoPro / Insta360.");

            using var performanceMonitor = ComputerPerformanceMonitor.Start("COLMAP / GoPro / Insta360");
            SessionBlackBoxLogger.Log("GoPro",
                selectionPolygon != null && selectionPolygon.Count >= 3
                    ? "Режим источника: активные папки + географическое лассо."
                    : explicitFolderSelection ? "Режим источника: явно выбранная папка."
                    : "Режим источника: активные папки проекта.",
                new Dictionary<string, string>
                {
                    ["Папок_источников"] = sourceRoots.Length.ToString(CultureInfo.InvariantCulture),
                    ["Вершин_лассо"] = (selectionPolygon?.Count ?? 0).ToString(CultureInfo.InvariantCulture),
                    ["Папки"] = string.Join("; ", sourceRoots.Select(Path.GetFileName))
                });

            int gpsTracksLoaded = sourceRoots.Sum(folder => GroundMediaEngine.LoadExternalGpsTracksFromFolder(folder));
            onProgress?.Invoke($"Сбор панорам 360° из {sourceRoots.Length} папок (GPX/CSV загружено: {gpsTracksLoaded}; учёт координат)...");

            var (shiftE, shiftN) = FieldMediaEngine.GpsOffsetMsk25;

            var loadedLookup = FieldMediaEngine.LoadedMedia
                .Where(m => !string.IsNullOrWhiteSpace(m.FilePath))
                .GroupBy(m => m.FilePath, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var panoLookup = GroundMediaEngine.Panoramas
                .Where(p => !string.IsNullOrWhiteSpace(p.FilePath))
                .GroupBy(p => p.FilePath, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            var candidatePaths = sourceRoots
                .SelectMany(folder => Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(f =>
                {
                    // В режиме явно выбранной папки пользователь сам разрешил именно это дерево.
                    // В режиме лассо остаются только папки, включённые в первом окне.
                    if (!explicitFolderSelection && !FieldMediaEngine.IsMediaFolderEnabled(f)) return false;
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    if (ext is not (".jpg" or ".jpeg" or ".insp")) return false;
                    string low = Path.GetFileName(f).ToLowerInvariant();
                    if (low.Contains("dji") || low.Contains("ortho_") || low.StartsWith("objectpanorama_") || low.StartsWith("gopro_"))
                        return false;
                    try { return new FileInfo(f).Length > 200_000; } catch { return false; }
                })
                .ToList();

            // .insp — это исходник Insta360 (dual-fisheye), а не готовая equirectangular-сфера.
            // Конвертируем в отдельный кэш, исходные файлы не трогаем.
            var preparedPaths = new List<string>();
            foreach (var sourcePath in candidatePaths)
            {
                if (Path.GetExtension(sourcePath).Equals(".insp", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        string cacheDir = Path.Combine(FieldMediaEngine.GetUnifiedDatabaseRoot(), "ConvertedInsta360", Path.GetFileName(Path.GetDirectoryName(sourcePath) ?? sessionFolder));
                        string converted = Insta360ToGoProPanoConverter.ConvertInspToGoProJpg(sourcePath, cacheDir, true);
                        preparedPaths.Add(converted);
                        SessionBlackBoxLogger.Log("GoPro", $"Insta360 .insp преобразован в equirectangular JPG: {Path.GetFileName(converted)}");
                    }
                    catch (Exception ex)
                    {
                        SessionBlackBoxLogger.Log("GoPro", $"Ошибка преобразования Insta360 {Path.GetFileName(sourcePath)}: {ex.Message}");
                    }
                }
                else
                {
                    preparedPaths.Add(sourcePath);
                }
            }
            candidatePaths = preparedPaths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            var allFiles = new List<GroundPanoramaFrame>();
            foreach (var f in candidatePaths)
            {
                if (panoLookup.TryGetValue(f, out var existingPano) &&
                    existingPano.IsEquirectangular360 &&
                    Math.Abs(existingPano.MskE) > 1000 && Math.Abs(existingPano.MskN) > 1000)
                {
                    allFiles.Add(new GroundPanoramaFrame
                    {
                        FilePath = f,
                        FileName = Path.GetFileName(f),
                        CapturedAtUtc = existingPano.CapturedAtUtc,
                        AltitudeM = existingPano.AltitudeM,
                        MskE = existingPano.MskE - shiftE,
                        MskN = existingPano.MskN - shiftN,
                        PoseHeadingDeg = existingPano.PoseHeadingDeg,
                        IsEquirectangular360 = true
                    });
                    continue;
                }

                if (loadedLookup.TryGetValue(f, out var loadedItem) &&
                    GroundMediaEngine.IsPanoramaFile(loadedItem) &&
                    Math.Abs(loadedItem.MskX + shiftE) > 1000 && Math.Abs(loadedItem.MskY + shiftN) > 1000)
                {
                    allFiles.Add(new GroundPanoramaFrame
                    {
                        FilePath = f,
                        FileName = Path.GetFileName(f),
                        CapturedAtUtc = loadedItem.CapturedAt,
                        AltitudeM = GroundMediaEngine.ReadPanoramaOrPhotoMetadata(f, GroundMediaEngine.Tracks)?.AltitudeM ?? 0.0,
                        MskE = loadedItem.MskX,
                        MskN = loadedItem.MskY,
                        PoseHeadingDeg = loadedItem.HeadingDeg,
                        IsEquirectangular360 = true
                    });
                    continue;
                }

                var meta = GroundMediaEngine.ReadPanoramaOrPhotoMetadata(f, GroundMediaEngine.Tracks);
                if (meta != null && meta.IsEquirectangular360 && Math.Abs(meta.MskE) > 1000 && Math.Abs(meta.MskN) > 1000)
                    allFiles.Add(meta);
            }

            var recognizedFrames = allFiles.ToList();
            int beforePolygonCount = allFiles.Count;
            if (selectionPolygon != null && selectionPolygon.Count >= 3)
            {
                allFiles = allFiles.Where(frame =>
                    IsInsideGroundSelectionPolygon(frame.MskE + shiftE, frame.MskN + shiftN, selectionPolygon)).ToList();
                SessionBlackBoxLogger.Log("GoPro",
                    $"Географическое лассо: до отбора {beforePolygonCount}, внутри области {allFiles.Count}, исключено {beforePolygonCount - allFiles.Count}.");
            }

            var insideLassoFrames = allFiles.ToList();
            SessionBlackBoxLogger.Log("GoPro",
                $"Отбор кадров: файлов-кандидатов {candidatePaths.Count}, панорам с координатами МСК-25 {allFiles.Count}, " +
                $"GPX/CSV-треков загружено {gpsTracksLoaded}; папок-источников {sourceRoots.Length}.");
            if (allFiles.Count < 2)
                return (false, null,
                    $"Для геопривязанного орто-плана найдено только {allFiles.Count} панорам с координатами из {candidatePaths.Count} файлов-кандидатов. Загружено GPS-треков GPX/CSV: {gpsTracksLoaded}. Проверьте совпадение времени кадров и трека; если координат нет, сначала добавьте GPX/CSV или используйте режим плоской сшивки панорам без геопривязки.");

            var dayGroup = allFiles
                .GroupBy(f => f.CapturedAtUtc > DateTime.MinValue ? f.CapturedAtUtc.ToLocalTime().Date : DateTime.Today)
                .OrderByDescending(g => g.Count())
                .First();

            DateTime targetDay = dayGroup.Key;
            var dayOrdered = dayGroup
                .OrderBy(f => f.CapturedAtUtc)
                .ThenBy(f => f.FileName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Оптимальный шаг 2.2 м для плотного перекрытия и плавного смешивания швов
            var route = new List<GroundPanoramaFrame>();
            foreach (var f in dayOrdered)
            {
                double stepDx = f.MskE - (route.Count > 0 ? route[^1].MskE : f.MskE);
                double stepDy = f.MskN - (route.Count > 0 ? route[^1].MskN : f.MskN);
                if (route.Count == 0 || Math.Sqrt(stepDx * stepDx + stepDy * stepDy) >= 2.2)
                    route.Add(f);
            }
            if (route.Count < 2)
                return (false, null, "После выбора области/папки осталось меньше двух разнесённых по координатам панорам.");

            // Probe GoPro MAX's own JPEG APP6 GPMF block before creating virtual views.
            // We report raw orientation/calibration availability first; quaternion conventions
            // are not applied to camera poses until validated against actual device samples.
            var gpmfJpegSummaries = route
                .Select(frame => (Frame: frame, Summary: GoProJpegGpmfParser.Read(frame.FilePath)))
                .ToList();
            int app6Photos = gpmfJpegSummaries.Count(x => x.Summary.HasApp6);
            int orientationFlagPhotos = gpmfJpegSummaries.Count(x => x.Summary.OrientationDataPresent);
            int coriRecords = gpmfJpegSummaries.Sum(x => x.Summary.CameraOrientationRecords);
            int ioriRecords = gpmfJpegSummaries.Sum(x => x.Summary.ImageOrientationRecords);
            int gravRecords = gpmfJpegSummaries.Sum(x => x.Summary.GravityRecords);
            int gyroRecords = gpmfJpegSummaries.Sum(x => x.Summary.GyroRecords);
            int accelRecords = gpmfJpegSummaries.Sum(x => x.Summary.AccelerometerRecords);
            int calibratedPhotos = gpmfJpegSummaries.Count(x => x.Summary.HasMaxCalibration);
            string gpmfTags = string.Join(", ",
                gpmfJpegSummaries.SelectMany(x => x.Summary.Tags)
                    .GroupBy(t => t, StringComparer.Ordinal)
                    .OrderByDescending(g => g.Count())
                    .Take(32)
                    .Select(g => $"{g.Key}:{g.Count()}"));
            SessionBlackBoxLogger.Log("GoPro",
                $"GoPro MAX JPEG APP6 GPMF: APP6={app6Photos}/{route.Count}; ORDP={orientationFlagPhotos}; " +
                $"CORI={coriRecords}; IORI={ioriRecords}; GRAV={gravRecords}; GYRO={gyroRecords}; ACCL={accelRecords}; " +
                $"MAX calibration tags={calibratedPhotos}; tags={gpmfTags}.");
            var gpmfPreview = gpmfJpegSummaries.FirstOrDefault(x =>
                !string.IsNullOrWhiteSpace(x.Summary.OrientationPreview));
            if (gpmfPreview.Frame != null)
                SessionBlackBoxLogger.Log("GoPro",
                    $"Пример встроенной телеметрии {gpmfPreview.Frame.FileName}: {gpmfPreview.Summary.OrientationPreview}");

            SessionBlackBoxLogger.Log("GoPro",
                $"Финальный набор COLMAP: {route.Count} исходных панорам; виртуальных секторов будет до {route.Count * 4}.",
                new Dictionary<string, string>
                {
                    ["Папки_источников"] = string.Join("; ", sourceRoots.Select(Path.GetFileName)),
                    ["Исходных_панорам"] = route.Count.ToString(CultureInfo.InvariantCulture),
                    ["Секторов_COLMAP_план"] = (route.Count * 4).ToString(CultureInfo.InvariantCulture),
                    ["Режим_отбора"] = selectionPolygon != null && selectionPolygon.Count >= 3 ? "LASSo" : explicitFolderSelection ? "FOLDER" : "ACTIVE_FOLDERS"
                });
            foreach (var frame in route)
                SessionBlackBoxLogger.Log("GoPro",
                    "Входная панорама COLMAP: " + frame.FileName,
                    new Dictionary<string, string>
                    {
                        ["Папка"] = Path.GetFileName(Path.GetDirectoryName(frame.FilePath) ?? string.Empty),
                        ["Время_съёмки"] = frame.CapturedAtUtc.ToString("O", CultureInfo.InvariantCulture)
                    });

            // Сглаженный азимут движения по вектору трека
            var headings = new double[route.Count];
            for (int i = 0; i < route.Count; i++)
            {
                int prev = Math.Max(0, i - 2);
                int next = Math.Min(route.Count - 1, i + 2);
                double dE = route[next].MskE - route[prev].MskE;
                double dN = route[next].MskN - route[prev].MskN;
                headings[i] = (Math.Sqrt(dE * dE + dN * dN) > 0.4)
                    ? (Math.Atan2(dE, dN) * 180.0 / Math.PI + 360.0) % 360.0
                    : route[i].PoseHeadingDeg;
            }

            // Сохраняем состояние всех backend до старта COLMAP: даже если sparse-этап упадёт,
            // диагностика покажет, был ли вообще доступен OpenMVS CPU runtime.
            string colmapExe = ResolveColmapRuntimePath(AppSettingsManager.Current.PhotogrammetryExePath);
            var denseBackendPreflight = GroundDenseBackendDiscovery.Detect();
            SessionBlackBoxLogger.Log("GoPro",
                $"Предпроверка backend: COLMAP={(File.Exists(colmapExe) ? "найден" : "не найден")}; " +
                $"путь COLMAP={colmapExe}; CUDA={(denseBackendPreflight.NvidiaCudaDeviceDetected ? denseBackendPreflight.NvidiaDeviceName : "не обнаружена")}; " +
                $"OpenMVS={(string.IsNullOrWhiteSpace(denseBackendPreflight.OpenMvsBinDirectory) ? "не найден" : denseBackendPreflight.OpenMvsBinDirectory)}; " +
                denseBackendPreflight.Diagnostic);

            // Основной путь: отдельная наземная фотограмметрия COLMAP.
            // Четыре перспективных сектора каждой 360° панорамы дают перекрывающиеся pinhole-кадры.
            if (!string.IsNullOrWhiteSpace(colmapExe) && File.Exists(colmapExe))
            {
                string colmapRoot = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "ExpertNormCAD_GoPro_COLMAP",
                    $"session_{targetDay:yyyyMMdd}_{DateTime.Now:HHmmss}");
                Directory.CreateDirectory(colmapRoot);

                // The native spherical experiment gets its own database, images and sparse model.
                // It runs first in comparison mode, then the existing perspective-rig workflow runs
                // unchanged. The two reconstructions are never merged or allowed to overwrite each other.
                string sphericalComparisonStatus = string.Empty;
                if (reconstructionMode is GoProReconstructionMode.SphericalNative or GoProReconstructionMode.CompareSequential)
                {
                    onProgress?.Invoke("COLMAP 4.1.1: подготовка отдельной нативной сферической реконструкции 360°...");
                    var sphericalResult = RunGroundColmapSphericalNative(
                        colmapExe, colmapRoot, route, shiftE, shiftN, targetDay, onProgress);
                    sphericalComparisonStatus = sphericalResult.Message;
                    if (sphericalResult.Success)
                        SessionBlackBoxLogger.Log("GoPro", "Нативная сферическая реконструкция завершена: " + sphericalResult.Message);
                    else
                        SessionBlackBoxLogger.LogWarning("GoPro", "Нативная сферическая реконструкция не завершена: " + sphericalResult.Message);

                    if (reconstructionMode == GoProReconstructionMode.SphericalNative)
                        return (sphericalResult.Success, null,
                            sphericalResult.Message +
                            "\\n\\nЭто экспериментальный отдельный результат: сферическая sparse-модель сохранена отдельно. " +
                            "Текущий 2D-рендер и OpenMVS dense пока не подключены к сферической проекции.");
                }

                string colmapImages = Path.Combine(colmapRoot, "images");
                string colmapSparse = Path.Combine(colmapRoot, "sparse");
                string colmapTxt = Path.Combine(colmapRoot, "sparse_txt");
                string colmapDb = Path.Combine(colmapRoot, "database.db");
                Directory.CreateDirectory(colmapImages);
                Directory.CreateDirectory(colmapSparse);
                Directory.CreateDirectory(colmapTxt);
                WritePhotoSelectionManifest(colmapRoot, sourceRoots, candidatePaths, recognizedFrames,
                    insideLassoFrames, dayOrdered, route, targetDay, gpsTracksLoaded,
                    selectionPolygon, shiftE, shiftN);
    
                var colmapCameraPriors = new Hashtable();
                int colmapImageIndex = 0;
                string colmapPreparationFailure = string.Empty;
                const int sectorWidth = 1280;
                const int sectorHeight = 960;
                const double sectorHorizontalFovDeg = 100.0;
                const double sectorPitchDeg = -15.0;
                const double assumedCameraHeightM = 2.15;

                for (int i = 0; i < route.Count; i++)
                {
                    if (_cancelRequested) return (false, null, "Реконструкция GoPro отменена.");
                    var frame = route[i];
                    onProgress?.Invoke($"Подготовка COLMAP-кадров {i + 1}/{route.Count}: {frame.FileName}");
                    using var panorama = Cv2.ImRead(frame.FilePath, ImreadModes.Color);
                    if (panorama.Empty())
                    {
                        colmapPreparationFailure = $"Не удалось декодировать исходную панораму: {frame.FileName}";
                        break;
                    }

                    // Four perspective views are stored in separate sensor folders.
                    // COLMAP rig_configurator groups identical frame filenames across these folders.
                    for (int cameraIndex = 0; cameraIndex < 4; cameraIndex++)
                    {
                        double sectorOffset = -90.0 * cameraIndex;
                        string cameraFolder = cameraIndex.ToString(CultureInfo.InvariantCulture);
                        string relativeImageName = $"{cameraFolder}/p_{i + 1:D4}.jpg";
                        string cameraDirectory = Path.Combine(colmapImages, cameraFolder);
                        Directory.CreateDirectory(cameraDirectory);

                        using var view = SliceEquirectToPinhole(
                            panorama, headings[i], sectorPitchDeg, sectorOffset,
                            sectorHorizontalFovDeg, sectorWidth, sectorHeight);
                        string imagePath = Path.Combine(cameraDirectory, $"p_{i + 1:D4}.jpg");
                        if (!Cv2.ImWrite(imagePath, view))
                        {
                            colmapPreparationFailure = $"Не удалось сохранить подготовленный кадр COLMAP: {relativeImageName}";
                            break;
                        }

                        double cameraYaw = ((headings[i] + sectorOffset) % 360.0 + 360.0) % 360.0;
                        colmapCameraPriors[relativeImageName] = new GroundCamMeta
                        {
                            FileName = relativeImageName,
                            MskE = frame.MskE + shiftE,
                            MskN = frame.MskN + shiftN,
                            Alt = assumedCameraHeightM,
                            YawDeg = cameraYaw,
                            IsPanoSlice = true
                        };
                        colmapImageIndex++;
                    }

                    if (!string.IsNullOrEmpty(colmapPreparationFailure))
                        break;
                }

                if (colmapImageIndex < 8 && string.IsNullOrEmpty(colmapPreparationFailure))
                    colmapPreparationFailure = $"Для COLMAP подготовлено слишком мало перспективных кадров: {colmapImageIndex}.";

                if (!string.IsNullOrEmpty(colmapPreparationFailure))
                {
                    SessionBlackBoxLogger.Log("GoPro", "Подготовка кадров COLMAP не завершена; включён резервный маршрутный фотоплан. Причина: " + colmapPreparationFailure);
                    onProgress?.Invoke("Подготовка COLMAP не завершена. Восстанавливается резервный маршрутный фотоплан по GPS...");
                }
                else
                {
                    var colmapResult = RunGroundColmapAndBakeOrtho(
                        colmapExe, colmapRoot, colmapImages, colmapSparse, colmapTxt,
                        colmapDb, colmapCameraPriors, targetDay, route.Count, project, onProgress);
                    if (!colmapResult.Success)
                    {
                        SessionBlackBoxLogger.Log("GoPro", "COLMAP не построил модель; включён резервный маршрутный фотоплан. Причина: " + colmapResult.Message);
                        onProgress?.Invoke("COLMAP не завершил реконструкцию. Восстанавливается резервный маршрутный фотоплан по GPS и визуальной коррекции...");
                    }
                    else
                    {
                        SessionBlackBoxLogger.Log("GoPro", "COLMAP завершил 2D-этап; полнота 3D оценивается отдельно: " + colmapResult.Message);
                        string comparisonSuffix = reconstructionMode == GoProReconstructionMode.CompareSequential
                            ? "\\n\\nВторой независимый прогон (нативная сфера): " + sphericalComparisonStatus
                            : string.Empty;
                        return (true, colmapResult.Ortho,
                            colmapResult.Message + comparisonSuffix + "\\n\\nПлотное облако: " + LastDenseCloudPath);
                    }
                }
            }
            else
            {
                string reason = "COLMAP.bat не настроен или файл недоступен; будет построен резервный маршрутный фотоплан без 3D-реконструкции.";
                SessionBlackBoxLogger.Log("GoPro", reason);
                onProgress?.Invoke(reason);
            }

            // Резервный маршрутный фотоплан: сохраняет прежний результат по GPS/визуальной коррекции,
            // если COLMAP недоступен или не смог собрать связную модель. Это 2D-предпросмотр, не dense 3D.
            const double cameraMountOffsetRad = 0.0;
            const double halfAcrossM = 9.5;  // ширина полосы 19 м (дорога + тротуары + колодцы)
            const double halfAlongM = 5.5;   // продольный захват 11 м для плотного перекрытия
            const double camHeightM = 2.15;
            double targetPxM = 0.05;   // целевые 5 см/пиксель, автоматически грубее при длинном маршруте

            double minE = route.Min(r => r.MskE + shiftE) - halfAcrossM - 2.0;
            double maxE = route.Max(r => r.MskE + shiftE) + halfAcrossM + 2.0;
            double minN = route.Min(r => r.MskN + shiftN) - halfAcrossM - 2.0;
            double maxN = route.Max(r => r.MskN + shiftN) + halfAcrossM + 2.0;

            const long maxAccumPixels = 16_000_000; // 4 float-буфера: ограничиваем расход RAM примерно 256 МБ
            double rasterArea = Math.Max(1.0, (maxE - minE) * (maxN - minN));
            double requestedPixels = rasterArea / (targetPxM * targetPxM);
            if (requestedPixels > maxAccumPixels)
                targetPxM = Math.Sqrt(rasterArea / maxAccumPixels);

            int outW = Math.Clamp((int)Math.Ceiling((maxE - minE) / targetPxM), 512, 12288);
            int outH = Math.Clamp((int)Math.Ceiling((maxN - minN) / targetPxM), 512, 12288);
            double pxSize = Math.Max((maxE - minE) / outW, (maxN - minN) / outH);

            // Буферы взвешенного накопления (Feathering) для бесшовной склейки
            int totalPx = outW * outH;
            var accR = new float[totalPx];
            var accG = new float[totalPx];
            var accB = new float[totalPx];
            var accW = new float[totalPx];

            unsafe
            {
                double visualCorrE = 0.0, visualCorrN = 0.0;
                Mat? prevPatchGray = null;
                double prevCx = 0, prevCy = 0;

                for (int i = 0; i < route.Count; i++)
                {
                    if (_cancelRequested) break;
                    var frame = route[i];
                    onProgress?.Invoke($"Сшивка единого фотоплана ({i + 1}/{route.Count}): {frame.FileName}...");

                    using var src = Cv2.ImRead(frame.FilePath, ImreadModes.Color);
                    if (src.Empty()) continue;

                    int sw = src.Width, sh = src.Height, sStep = (int)src.Step();
                    byte* sPtr = (byte*)src.Data.ToPointer();

                    double cx = frame.MskE + shiftE + visualCorrE;
                    double cy = frame.MskN + shiftN + visualCorrN;
                    double yawRad = headings[i] * Math.PI / 180.0;
                    double cosY = Math.Cos(yawRad), sinY = Math.Sin(yawRad);

                    const int pSize = 320;
                    const double pRes = 0.05;
                    using var curPatch = new Mat(pSize, pSize, MatType.CV_8UC3, Scalar.All(0));
                    byte* cpPtr = (byte*)curPatch.Data.ToPointer();
                    int cpStep = (int)curPatch.Step();

                    for (int py = 0; py < pSize; py++)
                    {
                        double locN = (pSize * 0.5 - py) * pRes;
                        for (int px = 0; px < pSize; px++)
                        {
                            double locE = (px - pSize * 0.5) * pRes;
                            double along = locE * sinY + locN * cosY;
                            double across = locE * cosY - locN * sinY;
                            double dist = Math.Sqrt(across * across + along * along);
                            if (dist < 1.0 || dist > 8.0) continue;

                            double theta = Math.Atan2(across, along) + cameraMountOffsetRad;
                            while (theta > Math.PI) theta -= 2.0 * Math.PI;
                            while (theta < -Math.PI) theta += 2.0 * Math.PI;
                            double phi = -Math.Atan2(camHeightM, dist);

                            int sx = Math.Clamp((int)(((theta + Math.PI) / (2.0 * Math.PI)) * sw), 0, sw - 1);
                            int sy = Math.Clamp((int)(((0.5 * Math.PI - phi) / Math.PI) * sh), 0, sh - 1);
                            byte* sp = sPtr + sy * sStep + sx * 3;
                            byte* dp = cpPtr + py * cpStep + px * 3;
                            dp[0] = sp[0]; dp[1] = sp[1]; dp[2] = sp[2];
                        }
                    }

                    using var curGray = new Mat();
                    Cv2.CvtColor(curPatch, curGray, ColorConversionCodes.BGR2GRAY);

                    if (prevPatchGray != null)
                    {
                        double gpsShiftPxX = (cx - prevCx) / pRes;
                        double gpsShiftPxY = -(cy - prevCy) / pRes;

                        if (Math.Abs(gpsShiftPxX) < pSize * 0.65 && Math.Abs(gpsShiftPxY) < pSize * 0.65)
                        {
                            using var orb = ORB.Create(600);
                            using var d1 = new Mat();
                            using var d2 = new Mat();
                            orb.DetectAndCompute(prevPatchGray, null, out var kp1, d1);
                            orb.DetectAndCompute(curGray, null, out var kp2, d2);

                            if (kp1.Length >= 12 && kp2.Length >= 12 && !d1.Empty() && !d2.Empty())
                            {
                                using var bf = new BFMatcher(NormTypes.Hamming, crossCheck: true);
                                var matches = bf.Match(d1, d2).OrderBy(m => m.Distance).Take(50).ToArray();
                                if (matches.Length >= 8)
                                {
                                    var ptsPrev = matches.Select(m => kp1[m.QueryIdx].Pt).ToArray();
                                    var ptsCur = matches.Select(m => kp2[m.TrainIdx].Pt).ToArray();

                                    using var mCur = Mat.FromPixelData(ptsCur.Length, 1, MatType.CV_32FC2, ptsCur);
                                    using var mPrev = Mat.FromPixelData(ptsPrev.Length, 1, MatType.CV_32FC2, ptsPrev);
                                    using var inliers = new Mat();
                                    using var aff = Cv2.EstimateAffinePartial2D(mCur, mPrev, inliers,
                                        RobustEstimationAlgorithms.RANSAC, 2.8);

                                    if (aff != null && !aff.Empty())
                                    {
                                        double measDxPx = aff.At<double>(0, 2);
                                        double measDyPx = aff.At<double>(1, 2);
                                        double errE = (measDxPx - gpsShiftPxX) * pRes;
                                        double errN = -(measDyPx - gpsShiftPxY) * pRes;

                                        if (Math.Abs(errE) < 2.0 && Math.Abs(errN) < 2.0)
                                        {
                                            // Плавное затухание накопленной коррекции к опорному треку МСК-25
                                            visualCorrE = visualCorrE * 0.85 + errE * 0.6;
                                            visualCorrN = visualCorrN * 0.85 + errN * 0.6;
                                            cx = frame.MskE + shiftE + visualCorrE;
                                            cy = frame.MskN + shiftN + visualCorrN;
                                        }
                                    }
                                }
                            }
                        }
                    }

                    prevPatchGray?.Dispose();
                    prevPatchGray = curGray.Clone();
                    prevCx = cx;
                    prevCy = cy;

                    // Плавное взвешенное наложение на общий растр МСК-25 (без жёстких швов)
                    double boxR = Math.Sqrt(halfAcrossM * halfAcrossM + halfAlongM * halfAlongM);
                    int x0 = Math.Max(0, (int)Math.Floor((cx - boxR - minE) / pxSize));
                    int x1 = Math.Min(outW - 1, (int)Math.Ceiling((cx + boxR - minE) / pxSize));
                    int y0 = Math.Max(0, (int)Math.Floor((maxN - (cy + boxR)) / pxSize));
                    int y1 = Math.Min(outH - 1, (int)Math.Ceiling((maxN - (cy - boxR)) / pxSize));

                    for (int py = y0; py <= y1; py++)
                    {
                        double worldN = maxN - py * pxSize;
                        double dN = worldN - cy;
                        int rowOff = py * outW;

                        for (int px = x0; px <= x1; px++)
                        {
                            double worldE = minE + px * pxSize;
                            double dE = worldE - cx;
                            double along = dE * sinY + dN * cosY;
                            double across = dE * cosY - dN * sinY;
                            if (Math.Abs(across) > halfAcrossM || Math.Abs(along) > halfAlongM) continue;

                            double dist = Math.Sqrt(across * across + along * along);
                            if (dist < 0.85) continue;

                            double edgeAcross = 1.0 - Math.Pow(Math.Abs(across) / halfAcrossM, 2);
                            double edgeAlong = 1.0 - Math.Pow(Math.Abs(along) / halfAlongM, 2);
                            float w = (float)(Math.Max(0.01, edgeAcross * edgeAlong) / (dist * dist + 0.35));

                            double theta = Math.Atan2(across, along) + cameraMountOffsetRad;
                            while (theta > Math.PI) theta -= 2.0 * Math.PI;
                            while (theta < -Math.PI) theta += 2.0 * Math.PI;
                            double phi = -Math.Atan2(camHeightM, dist);

                            int sx = Math.Clamp((int)(((theta + Math.PI) / (2.0 * Math.PI)) * sw), 0, sw - 1);
                            int sy = Math.Clamp((int)(((0.5 * Math.PI - phi) / Math.PI) * sh), 0, sh - 1);
                            byte* p = sPtr + sy * sStep + sx * 3;
                            int idx = rowOff + px;
                            accB[idx] += p[0] * w;
                            accG[idx] += p[1] * w;
                            accR[idx] += p[2] * w;
                            accW[idx] += w;
                        }
                    }
                }

                prevPatchGray?.Dispose();
            }

            if (_cancelRequested)
                return (false, null, "Построение резервного фотоплана отменено; частичный результат не опубликован.");

            int coveredPixels = accW.Count(w => w > 1e-6f);
            if (coveredPixels < 1000)
            {
                SessionBlackBoxLogger.Log("GoPro", $"Резервный фотоплан пуст: покрытых пикселей {coveredPixels}, кадров маршрута {route.Count}.");
                return (false, null, $"Резервный фотоплан не сформирован: покрыто только {coveredPixels} пикселей. Проверьте GPS/привязку и исходные панорамы.");
            }

            var orthoBmp = new SKBitmap(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul);
            orthoBmp.Erase(SKColors.Transparent);

            unsafe
            {
                uint* dstPtr = (uint*)orthoBmp.GetPixels().ToPointer();
                System.Threading.Tasks.Parallel.For(0, totalPx, idx =>
                {
                    float w = accW[idx];
                    if (w > 1e-6f)
                    {
                        uint r = (uint)Math.Clamp(accR[idx] / w, 0f, 255f);
                        uint g = (uint)Math.Clamp(accG[idx] / w, 0f, 255f);
                        uint b = (uint)Math.Clamp(accB[idx] / w, 0f, 255f);
                        dstPtr[idx] = 0xFF000000u | (r << 16) | (g << 8) | b;
                    }
                });
            }

            string permDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "ExpertNormCAD_ГотовыеОртофото_GoPro");
            Directory.CreateDirectory(permDir);

            string baseName = $"gopro_ground_strip_{targetDay:yyyyMMdd}_{DateTime.Now:HHmmss}";
            string pngPath = Path.Combine(permDir, $"{baseName}.png");

            using (var stampCanvas = new SKCanvas(orthoBmp))
            {
                string stampText = $"Дата съёмки GoPro: {targetDay:dd.MM.yyyy} г. | МСК-25";
                float fontSize = Math.Clamp(outW * 0.014f, 16f, 38f);
                using var font = new SKFont(SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold), fontSize);
                float textW = font.MeasureText(stampText);
                float pad = fontSize * 0.55f;
                float boxW = textW + pad * 2f;
                float boxH = fontSize + pad * 1.4f;
                float bx = Math.Max(8f, outW - boxW - 18f);
                float by = Math.Max(8f, outH - boxH - 18f);

                using var bgPaint = new SKPaint { Color = new SKColor(15, 23, 42, 205), Style = SKPaintStyle.Fill };
                using var borderPaint = new SKPaint { Color = new SKColor(245, 158, 11, 230), StrokeWidth = 2f, Style = SKPaintStyle.Stroke };
                using var txtPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };

                var stampRect = new SKRect(bx, by, bx + boxW, by + boxH);
                stampCanvas.DrawRoundRect(stampRect, 6f, 6f, bgPaint);
                stampCanvas.DrawRoundRect(stampRect, 6f, 6f, borderPaint);
                stampCanvas.DrawText(stampText, bx + pad, by + boxH - pad * 0.65f, SKTextAlign.Left, font, txtPaint);
            }

            using (var img = SKImage.FromBitmap(orthoBmp))
            using (var data = img.Encode(SKEncodedImageFormat.Png, 95))
            using (var fs = File.OpenWrite(pngPath))
                data.SaveTo(fs);

            File.WriteAllLines(Path.ChangeExtension(pngPath, ".pgw"), new[]
            {
                pxSize.ToString(CultureInfo.InvariantCulture), "0.0", "0.0",
                (-pxSize).ToString(CultureInfo.InvariantCulture),
                minE.ToString(CultureInfo.InvariantCulture),
                maxN.ToString(CultureInfo.InvariantCulture)
            });

            orthoBmp.Dispose();

            double totalRouteLenM = 0.0;
            for (int i = 1; i < route.Count; i++)
            {
                double rdx = route[i].MskE - route[i - 1].MskE, rdy = route[i].MskN - route[i - 1].MskN;
                totalRouteLenM += Math.Sqrt(rdx * rdx + rdy * rdy);
            }

            double corridorWidthM = halfAcrossM * 2.0;
            double areaM2 = totalRouteLenM * corridorWidthM;
            double cmPerPx = pxSize * 100.0;

            var layer = GeoAndRasterEngine.LoadOrthophotoWithWorldFile(pngPath);
            if (layer != null)
            {
                layer.Name = $"[GoPro-ПРЕДВАРИТЕЛЬНЫЙ GPS {targetDay:dd.MM.yyyy}]";
                BakedGoProOrthophotos.Add(layer);
                project.Orthophotos.RemoveAll(o => o.Name.StartsWith("[GoPro-", StringComparison.Ordinal));
                project.Orthophotos.Add(layer);
            }

            string summary =
                $"⚠️ ПРЕДВАРИТЕЛЬНЫЙ GPS-ФОТОПЛАН GoPro создан, но COLMAP не завершил фотограмметрию.\n\n" +
                $"Это резервная 2D-сборка по координатам кадров, НЕ полноценная фотограмметрическая ортофотосъёмка и НЕ плотная 3D-модель. " +
                $"Возможны дубли движущихся машин, оператора и геометрические смещения. Не использовать как итоговую измерительную подложку.\n\n" +
                $"• Дата выезда: {targetDay:dd.MM.yyyy} (использовано {route.Count} из {dayOrdered.Count} панорам с шагом ≥ 2,2 м)\n" +
                $"• Протяжённость маршрута: {totalRouteLenM:F1} м | Ширина полосы: {corridorWidthM:F1} м\n" +
                $"• Площадь покрытия: {areaM2:F0} м² | Расчётный размер пикселя: {cmPerPx:F1} см ({outW}×{outH} px)\n" +
                $"• Файл: {Path.GetFileName(pngPath)} + .pgw\n" +
                $"• Папка: {permDir}";

            return (layer != null, layer, summary);
        }

        /// <summary>
        /// Проецирует сектор сферической панорамы 2:1 в плоский перспективный кадр (PINHOLE)
        /// с заданным азимутом, наклоном вниз к дороге и углом обзора.
        /// </summary>
        private static unsafe Mat SliceEquirectToPinhole(
            Mat equirectBgr, double yawDeg, double pitchDeg, double rigYawOffsetDeg,
            double fovDeg, int outW, int outH)
        {
            var dst = new Mat(outH, outW, MatType.CV_8UC3, Scalar.All(0));
            int srcW = equirectBgr.Width;
            int srcH = equirectBgr.Height;
            int srcStep = (int)equirectBgr.Step();
            int dstStep = (int)dst.Step();

            byte* sPtr = (byte*)equirectBgr.Data.ToPointer();
            byte* dPtr = (byte*)dst.Data.ToPointer();

            double yaw = yawDeg * Math.PI / 180.0;
            double pitch = pitchDeg * Math.PI / 180.0;
            double rigYaw = rigYawOffsetDeg * Math.PI / 180.0;
            // Sector yaw is applied in the virtual sensor frame before the common pitch.
            // This makes each sector's relative rotation a pure rig yaw, matching COLMAP's
            // documented GoPro cubemap rig configuration.
            double tanHalfHorizontalFov = Math.Tan(fovDeg * 0.5 * Math.PI / 180.0);
            double tanHalfVerticalFov = tanHalfHorizontalFov * outH / outW;

            double cosYaw = Math.Cos(yaw), sinYaw = Math.Sin(yaw);
            double cosPitch = Math.Cos(pitch), sinPitch = Math.Sin(pitch);
            double cosRigYaw = Math.Cos(rigYaw), sinRigYaw = Math.Sin(rigYaw);
            const double invTwoPi = 1.0 / (2.0 * Math.PI);
            const double invPi = 1.0 / Math.PI;

            System.Threading.Tasks.Parallel.For(0, outH, y =>
            {
                double ny = (1.0 - 2.0 * (y + 0.5) / outH) * tanHalfVerticalFov;
                byte* dRow = dPtr + y * dstStep;

                for (int x = 0; x < outW; x++)
                {
                    double nx = (2.0 * (x + 0.5) / outW - 1.0) * tanHalfHorizontalFov;

                    // Local sensor yaw (R_y), then common pitch (R_x), then route heading (R_y).
                    double localX = nx * cosRigYaw + sinRigYaw;
                    double localZ = -nx * sinRigYaw + cosRigYaw;
                    double vx = localX;
                    double vy = ny * cosPitch + localZ * sinPitch;
                    double vz = -ny * sinPitch + localZ * cosPitch;

                    double wx = vx * cosYaw + vz * sinYaw;
                    double wy = vy;
                    double wz = -vx * sinYaw + vz * cosYaw;

                    double len = Math.Sqrt(wx * wx + wy * wy + wz * wz);
                    double theta = Math.Atan2(wx, wz);
                    double phi = Math.Asin(Math.Clamp(wy / len, -1.0, 1.0));

                    int sx = Math.Clamp((int)(((theta + Math.PI) * invTwoPi) * srcW), 0, srcW - 1);
                    int sy = Math.Clamp((int)(((0.5 * Math.PI - phi) * invPi) * srcH), 0, srcH - 1);

                    byte* sPx = sPtr + sy * srcStep + sx * 3;
                    byte* dPx = dRow + x * 3;
                    dPx[0] = sPx[0];
                    dPx[1] = sPx[1];
                    dPx[2] = sPx[2];
                }
            });

            return dst;
        }

        private static void WritePhotoSelectionManifest(
            string sessionPath,
            string[] sourceRoots,
            List<string> candidatePaths,
            List<GroundPanoramaFrame> recognizedFrames,
            List<GroundPanoramaFrame> insideLassoFrames,
            List<GroundPanoramaFrame> dayOrdered,
            List<GroundPanoramaFrame> route,
            DateTime targetDay,
            int gpsTracksLoaded,
            IReadOnlyList<(double E, double N)>? selectionPolygon,
            double shiftE,
            double shiftN)
        {
            try
            {
                Directory.CreateDirectory(sessionPath);

                var recognized = new HashSet<string>(recognizedFrames.Select(f => f.FilePath),
                    StringComparer.OrdinalIgnoreCase);
                var inside = new HashSet<string>(insideLassoFrames.Select(f => f.FilePath),
                    StringComparer.OrdinalIgnoreCase);
                var inDay = new HashSet<string>(dayOrdered.Select(f => f.FilePath),
                    StringComparer.OrdinalIgnoreCase);
                var inRoute = new HashSet<string>(route.Select(f => f.FilePath),
                    StringComparer.OrdinalIgnoreCase);

                var candidates = candidatePaths.Select(path =>
                {
                    string status = !recognized.Contains(path) ? "not_recognized_as_georeferenced_360_panorama"
                        : !inside.Contains(path) ? "outside_selection_polygon"
                        : !inDay.Contains(path) ? "different_capture_day"
                        : !inRoute.Contains(path) ? "decimated_by_2_2m_spacing"
                        : "selected_for_colmap";
                    long size = 0;
                    try { size = new FileInfo(path).Length; } catch { }
                    var frame = recognizedFrames.FirstOrDefault(f =>
                        string.Equals(f.FilePath, path, StringComparison.OrdinalIgnoreCase));
                    return new
                    {
                        file_name = Path.GetFileName(path),
                        folder = Path.GetFileName(Path.GetDirectoryName(path) ?? string.Empty),
                        extension = Path.GetExtension(path),
                        size_bytes = size,
                        status,
                        capture_time_utc = frame?.CapturedAtUtc.ToString("O", CultureInfo.InvariantCulture),
                        msk25_e = frame == null ? (double?)null : frame.MskE + shiftE,
                        msk25_n = frame == null ? (double?)null : frame.MskN + shiftN
                    };
                }).ToArray();

                var manifest = new
                {
                    created_utc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    source_folders = sourceRoots.Select(Path.GetFileName).ToArray(),
                    capture_day_local = targetDay.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    gps_tracks_loaded = gpsTracksLoaded,
                    selection_mode = selectionPolygon != null && selectionPolygon.Count >= 3 ? "geographic_lasso" : "folder_or_active_sources",
                    selection_polygon_vertex_count = selectionPolygon?.Count ?? 0,
                    candidate_count = candidatePaths.Count,
                    georeferenced_panorama_count = recognizedFrames.Count,
                    inside_lasso_count = insideLassoFrames.Count,
                    day_group_count = dayOrdered.Count,
                    selected_route_count = route.Count,
                    planned_colmap_sector_count = route.Count * 4,
                    candidates
                };
                File.WriteAllText(Path.Combine(sessionPath, "photo-selection-manifest.json"),
                    JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }),
                    new UTF8Encoding(false));
                SessionBlackBoxLogger.Log("GoPro",
                    $"Сохранён полный состав отбора кадров: {Path.Combine(sessionPath, "photo-selection-manifest.json")}; кандидатов={candidatePaths.Count}; в COLMAP={route.Count}.");
            }
            catch (Exception ex)
            {
                SessionBlackBoxLogger.LogWarning("GoPro",
                    "Не удалось сохранить манифест отбора фотографий: " + ex.Message);
            }
        }

        private static bool IsInsideGroundSelectionPolygon(
            double x, double y, IReadOnlyList<(double E, double N)> polygon)
        {
            bool inside = false;
            for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
            {
                var a = polygon[i];
                var b = polygon[j];
                if (((a.N > y) != (b.N > y)) &&
                    (x < (b.E - a.E) * (y - a.N) / ((b.N - a.N) == 0 ? 1e-20 : (b.N - a.N)) + a.E))
                    inside = !inside;
            }
            return inside;
        }

        private static int sectorWidthForCalibration() => 1280;

        /// <summary>
        /// Experimental native equirectangular SfM path introduced in COLMAP 4.1.
        /// Keeps the original 2:1 panoramas intact and creates an isolated database/model.
        /// The current orthophoto renderer and OpenMVS path are pinhole-specific, so this
        /// stage deliberately stops after a validated, optionally GNSS-aligned sparse model.
        /// </summary>
        private static (bool Success, string Message) RunGroundColmapSphericalNative(
            string exePath, string parentWorkDir, IReadOnlyList<GroundPanoramaFrame> route,
            double shiftE, double shiftN, DateTime targetDay, ProgressCallback? onProgress)
        {
            try
            {
                if (route == null || route.Count < 3)
                    return (false, "Для сферической реконструкции требуется не менее трёх панорам.");

                string workDir = Path.Combine(parentWorkDir, "spherical_native");
                string imageDir = Path.Combine(workDir, "images");
                string sparseDir = Path.Combine(workDir, "sparse");
                string txtDir = Path.Combine(workDir, "sparse_txt");
                string dbPath = Path.Combine(workDir, "database.db");
                Directory.CreateDirectory(imageDir);
                Directory.CreateDirectory(sparseDir);
                Directory.CreateDirectory(txtDir);

                var priors = new Hashtable();
                var copiedNames = new List<string>();
                for (int i = 0; i < route.Count; i++)
                {
                    if (_cancelRequested) return (false, "Нативная сферическая реконструкция отменена при подготовке кадров.");
                    var frame = route[i];
                    if (!File.Exists(frame.FilePath)) continue;
                    string extension = Path.GetExtension(frame.FilePath);
                    if (string.IsNullOrWhiteSpace(extension)) extension = ".jpg";
                    string imageName = $"pano_{i + 1:D5}{extension.ToLowerInvariant()}";
                    string destination = Path.Combine(imageDir, imageName);
                    File.Copy(frame.FilePath, destination, overwrite: false);
                    copiedNames.Add(imageName);
                    priors[imageName] = new GroundCamMeta
                    {
                        FileName = imageName,
                        MskE = frame.MskE + shiftE,
                        MskN = frame.MskN + shiftN,
                        // Use the source image/track altitude. A fixed camera-height constant is not a geodetic camera position.
                        Alt = frame.AltitudeM,
                        YawDeg = frame.PoseHeadingDeg,
                        IsPanoSlice = false
                    };
                }

                if (copiedNames.Count < 3)
                    return (false, $"В сферический набор скопировано только {copiedNames.Count} исходных панорам.");

                File.WriteAllLines(Path.Combine(workDir, "spherical_manifest.txt"), copiedNames, Encoding.UTF8);
                SessionBlackBoxLogger.Log("GoPro",
                    $"COLMAP native EQUIRECTANGULAR: исходных панорам {copiedNames.Count}; файлы не нарезались и не перекодировались.");

                int threads = Math.Max(1, Math.Min(2, Environment.ProcessorCount / 4));
                onProgress?.Invoke($"Сферическая COLMAP 4.1: извлечение признаков из {copiedNames.Count} исходных панорам (CPU, {threads} потока)...");
                var feature = RunColmapWithCompatibleCpuFlag(
                    exePath, "feature_extractor",
                    $"--database_path \"{dbPath}\" --image_path \"{imageDir}\" " +
                    "--ImageReader.camera_model EQUIRECTANGULAR --ImageReader.single_camera 1",
                    "--FeatureExtraction.use_gpu", "--SiftExtraction.use_gpu", threads);
                if (!feature.Ok)
                    return (false, "COLMAP не принял/не выполнил EQUIRECTANGULAR feature_extractor. " + feature.Log);

                int priorCount = WriteGroundPriorsToColmapDb(dbPath, priors);
                bool usePriors = priorCount >= 3;
                onProgress?.Invoke("Сферическая COLMAP: последовательное сопоставление соседних панорам...");
                var sequential = RunColmapWithCompatibleCpuFlag(
                    exePath, "sequential_matcher",
                    $"--database_path \"{dbPath}\" --SequentialMatching.overlap 8 --SequentialMatching.quadratic_overlap 1",
                    "--FeatureMatching.use_gpu", "--SiftMatching.use_gpu", threads);
                if (!sequential.Ok)
                    return (false, "Ошибка spherical sequential_matcher: " + sequential.Log);

                if (usePriors && !_cancelRequested)
                {
                    onProgress?.Invoke("Сферическая COLMAP: добавление соседних и повторных проходов по GNSS...");
                    var spatial = RunColmapWithCompatibleCpuFlag(
                        exePath, "spatial_matcher",
                        $"--database_path \"{dbPath}\" --SpatialMatching.max_distance 35 --SpatialMatching.max_num_neighbors 80",
                        "--FeatureMatching.use_gpu", "--SiftMatching.use_gpu", threads);
                    if (!spatial.Ok)
                        SessionBlackBoxLogger.LogWarning("GoPro", "Spherical spatial_matcher не завершился; остаются последовательные пары. " + spatial.Log);
                }

                if (_cancelRequested) return (false, "Нативная сферическая реконструкция отменена перед mapper.");
                onProgress?.Invoke("Сферическая COLMAP: построение разреженной 3D-модели...");
                var mapper = RunProcessSync(exePath,
                    $"mapper --database_path \"{dbPath}\" --image_path \"{imageDir}\" --output_path \"{sparseDir}\" " +
                    (usePriors ? "--Mapper.use_prior_position 1 " : string.Empty) +
                    "--Mapper.init_min_num_inliers 20 --Mapper.abs_pose_min_num_inliers 10");
                if (!mapper.Ok)
                    return (false, "Ошибка spherical mapper: " + mapper.Log);

                var modelDir = Directory.GetDirectories(sparseDir)
                    .OrderByDescending(d => File.Exists(Path.Combine(d, "images.bin"))
                        ? new FileInfo(Path.Combine(d, "images.bin")).Length : 0)
                    .FirstOrDefault();
                if (modelDir == null || !File.Exists(Path.Combine(modelDir, "images.bin")))
                    return (false, "COLMAP не создал сферическую sparse-модель.");

                string refPath = Path.Combine(workDir, "ref_msk25.txt");
                var refLines = new List<string>();
                foreach (DictionaryEntry entry in priors)
                {
                    if (entry.Value is GroundCamMeta meta && double.IsFinite(meta.Alt) && meta.Alt > 0.1 && meta.Alt < 10000.0)
                        refLines.Add($"{meta.FileName} {meta.MskE.ToString(CultureInfo.InvariantCulture)} {meta.MskN.ToString(CultureInfo.InvariantCulture)} {meta.Alt.ToString(CultureInfo.InvariantCulture)}");
                }
                File.WriteAllLines(refPath, refLines, Encoding.ASCII);

                string alignedDir = Path.Combine(workDir, "sparse_aligned");
                Directory.CreateDirectory(alignedDir);
                bool aligned = false;
                string alignmentLog = "Недостаточно достоверных высотных координат: для 3D-посадки нужно не менее трёх кадров с GPS altitude.";
                if (refLines.Count >= 3)
                {
                    var align = RunProcessSync(exePath,
                        $"model_aligner --input_path \"{modelDir}\" --output_path \"{alignedDir}\" " +
                        $"--ref_images_path \"{refPath}\" --ref_is_gps 0 --alignment_type custom --alignment_max_error 4.0");
                    aligned = align.Ok && File.Exists(Path.Combine(alignedDir, "images.bin"));
                    alignmentLog = align.Log;
                }
                if (!aligned)
                    SessionBlackBoxLogger.LogWarning("GoPro", "Spherical model_aligner: геопривязка не подтверждена. " + alignmentLog);
                string finalModel = aligned ? alignedDir : modelDir;

                string exportDir = Path.Combine(workDir, "sparse_txt");
                var convert = RunProcessSync(exePath,
                    $"model_converter --input_path \"{finalModel}\" --output_path \"{exportDir}\" --output_type TXT");
                if (!convert.Ok || !File.Exists(Path.Combine(exportDir, "images.txt")) ||
                    !File.Exists(Path.Combine(exportDir, "points3D.txt")))
                    return (false, "Сферическая модель создана, но экспорт TXT не прошёл: " + convert.Log);

                int registeredImages = 0;
                foreach (string line in File.ReadLines(Path.Combine(exportDir, "images.txt")))
                {
                    string value = line.Trim();
                    if (value.Length == 0 || value.StartsWith("#", StringComparison.Ordinal)) continue;
                    string[] parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 10 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                        registeredImages++;
                }
                int sparsePoints = File.ReadLines(Path.Combine(exportDir, "points3D.txt"))
                    .Count(line => !string.IsNullOrWhiteSpace(line) && !line.TrimStart().StartsWith("#", StringComparison.Ordinal));
                int mapPointsLoaded = 0;
                if (aligned)
                {
                    foreach (string pointLine in File.ReadLines(Path.Combine(exportDir, "points3D.txt")))
                    {
                        string value = pointLine.Trim();
                        if (value.Length == 0 || value.StartsWith("#", StringComparison.Ordinal)) continue;
                        string[] fields = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (fields.Length < 7 ||
                            !double.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double east) ||
                            !double.TryParse(fields[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double north) ||
                            !double.TryParse(fields[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double height) ||
                            !double.IsFinite(east) || !double.IsFinite(north) || !double.IsFinite(height)) continue;
                        LastSphericalSparseMapPoints.Add((east, north));
                    }
                    mapPointsLoaded = LastSphericalSparseMapPoints.Count;
                    if (mapPointsLoaded == 0)
                        SessionBlackBoxLogger.LogWarning("GoPro", "Геопривязанная sparse-модель создана, но точки не удалось прочитать для 2D-слоя.");
                }
                string summary = $"COLMAP 4.1.1 EQUIRECTANGULAR: зарегистрировано {registeredImages}/{copiedNames.Count} панорам; sparse-точек {sparsePoints:N0}; " +
                    $"GNSS priors {priorCount}/{copiedNames.Count}; геопривязка {(aligned ? "подтверждена model_aligner" : "не подтверждена")}; точек карты {mapPointsLoaded:N0}. " +
                    $"Модель: {finalModel}";
                SessionBlackBoxLogger.Log("GoPro", summary,
                    new Dictionary<string, string>
                    {
                        ["Режим"] = "EQUIRECTANGULAR_NATIVE",
                        ["Исходных_панорам"] = copiedNames.Count.ToString(CultureInfo.InvariantCulture),
                        ["Зарегистрировано"] = registeredImages.ToString(CultureInfo.InvariantCulture),
                        ["Sparse_точек"] = sparsePoints.ToString(CultureInfo.InvariantCulture),
                        ["GNSS_priors"] = priorCount.ToString(CultureInfo.InvariantCulture),
                        ["Геопривязка"] = aligned.ToString()
                    });

                bool qualityOk = registeredImages >= Math.Max(3, (int)Math.Ceiling(copiedNames.Count * 0.25)) && sparsePoints >= 50;
                if (!qualityOk)
                    return (false, summary + " Качество ниже минимального порога эксперимента (не менее 25% панорам и 50 3D-точек).");

                return (true, summary + (aligned && mapPointsLoaded > 0
                    ? ". Разреженные точки выведены в отдельный переключаемый 2D-слой карты. Это не плотная поверхность и не ортофотоплан."
                    : ". Локальная sparse-модель сохранена, но в карту не выведена, потому что геопривязка не подтверждена. Плотная MVS и ортофотоплан для сферической проекции пока не реализованы."));
            }
            catch (Exception ex)
            {
                return (false, "Ошибка нативной сферической реконструкции: " + ex.Message);
            }
        }

        private static (bool Success, OrthophotoLayer? Ortho, string Message) RunGroundColmapAndBakeOrtho(
            string exePath, string workDir, string imgDir, string sparseDir, string txtDir, string dbPath,
            Hashtable mskCameras, DateTime targetDay, int panoCount,
            UnifiedProjectModel project, ProgressCallback? onProgress)
        {
            try
            {
                int workerThreads = Math.Max(1, Math.Min(2, Environment.ProcessorCount / 4));
                SessionBlackBoxLogger.Log("GoPro",
                    $"Ограничение параллелизма COLMAP: {workerThreads} поток(а/ов) из {Environment.ProcessorCount} логических процессоров.");
                onProgress?.Invoke($"GoPro COLMAP [1/4]: поиск общих точек на {mskCameras.Count} секторах (потоков ЦП: {workerThreads})...");
                // Интринсики соответствуют горизонтальному FOV нарезанных кадров.
                double focalPx = sectorWidthForCalibration() / (2.0 * Math.Tan(100.0 * Math.PI / 360.0));
                var versionResult = RunProcessSync(exePath, "version");
                if (versionResult.Ok)
                    SessionBlackBoxLogger.Log("GoPro", "Версия COLMAP: " + versionResult.Log.Trim());
                else
                    SessionBlackBoxLogger.LogWarning("GoPro", "COLMAP не сообщил версию через команду version; проверка rig_configurator определит доступность rig-поддержки.");

                var featureArgs = $"--database_path \"{dbPath}\" --image_path \"{imgDir}\" " +
                    $"--ImageReader.camera_model SIMPLE_PINHOLE --ImageReader.single_camera_per_folder 1 " +
                    $"--ImageReader.camera_params {focalPx.ToString(CultureInfo.InvariantCulture)},640,480";
                var r1 = RunColmapWithCompatibleCpuFlag(exePath, "feature_extractor", featureArgs,
                    "--FeatureExtraction.use_gpu", "--SiftExtraction.use_gpu", workerThreads);
                bool perFolderCameras = r1.Ok;
                if (!r1.Ok && IsColmapUnknownOption(r1.Log, "--ImageReader.single_camera_per_folder"))
                {
                    // Older COLMAP builds do not know per-folder camera IDs. Recreate the fresh DB
                    // with one shared camera and continue through the legacy non-rig route.
                    foreach (string suffix in new[] { "", "-wal", "-shm" })
                    {
                        string staleDb = dbPath + suffix;
                        if (File.Exists(staleDb)) File.Delete(staleDb);
                    }
                    var legacyArgs = $"--database_path \"{dbPath}\" --image_path \"{imgDir}\" " +
                        $"--ImageReader.camera_model SIMPLE_PINHOLE --ImageReader.single_camera 1 " +
                        $"--ImageReader.camera_params {focalPx.ToString(CultureInfo.InvariantCulture)},640,480";
                    r1 = RunColmapWithCompatibleCpuFlag(exePath, "feature_extractor", legacyArgs,
                        "--FeatureExtraction.use_gpu", "--SiftExtraction.use_gpu", workerThreads);
                    perFolderCameras = false;
                }
                if (!r1.Ok) return (false, null, $"Ошибка COLMAP feature_extractor:\n{r1.Log}");

                bool rigConfigured = false;
                if (perFolderCameras)
                {
                    string rigConfigPath = Path.Combine(workDir, "gopro_rig_config.json");
                    var rigConfig = new[]
                    {
                        new
                        {
                            cameras = new object[]
                            {
                                new { image_prefix = "0/", ref_sensor = true },
                                new { image_prefix = "1/", cam_from_rig_rotation = new[] { 0.7071067811865475, 0.0, 0.7071067811865476, 0.0 }, cam_from_rig_translation = new[] { 0.0, 0.0, 0.0 } },
                                new { image_prefix = "2/", cam_from_rig_rotation = new[] { 0.0, 0.0, 1.0, 0.0 }, cam_from_rig_translation = new[] { 0.0, 0.0, 0.0 } },
                                new { image_prefix = "3/", cam_from_rig_rotation = new[] { -0.7071067811865475, 0.0, 0.7071067811865476, 0.0 }, cam_from_rig_translation = new[] { 0.0, 0.0, 0.0 } }
                            }
                        }
                    };
                    File.WriteAllText(rigConfigPath,
                        JsonSerializer.Serialize(rigConfig, new JsonSerializerOptions { WriteIndented = true }),
                        new UTF8Encoding(false));
                    var rRig = RunProcessSync(exePath,
                        $"rig_configurator --database_path \"{dbPath}\" --rig_config_path \"{rigConfigPath}\"");
                    rigConfigured = rRig.Ok;
                    if (rigConfigured)
                        SessionBlackBoxLogger.Log("GoPro", "COLMAP: четыре виртуальных ракурса объединены в одну жёсткую camera rig; относительные повороты зафиксированы.");
                    else
                        SessionBlackBoxLogger.LogWarning("GoPro",
                            "COLMAP rig_configurator не сработал; продолжение без rig-ограничений. " + rRig.Log);
                }

                int priorRowsWritten = WriteGroundPriorsToColmapDb(dbPath, mskCameras);
                bool usePositionPriors = priorRowsWritten >= 3;

                if (_cancelRequested) return (false, null, "Остановлено.");
                onProgress?.Invoke("GoPro COLMAP [2/4]: сопоставление последовательностей одинаковых ракурсов вдоль маршрута...");
                // The four views are configured as one rigid camera rig. Sequential matching
                // follows the timestamped frames; spatial matching is only added after rig setup
                // and explicitly skips pairs from the same frame.
                var rSeq = RunColmapWithCompatibleCpuFlag(exePath, "sequential_matcher",
                    $"--database_path \"{dbPath}\" --SequentialMatching.overlap 8 --SequentialMatching.quadratic_overlap 1",
                    "--FeatureMatching.use_gpu", "--SiftMatching.use_gpu", workerThreads);
                if (!rSeq.Ok) return (false, null, $"Ошибка COLMAP sequential_matcher:\n{rSeq.Log}");

                // With a calibrated rig, spatial matching is safe only when COLMAP excludes
                // same-frame sensor pairs: those images have one optical centre and no baseline.
                // This adds GPS-neighbour/return-pass loop matches without reintroducing degenerate pairs.
                if (rigConfigured && usePositionPriors)
                {
                    var rSpatial = RunColmapWithCompatibleCpuFlag(exePath, "spatial_matcher",
                        $"--database_path \"{dbPath}\" --SpatialMatching.max_distance 35 --SpatialMatching.max_num_neighbors 120 --FeatureMatching.skip_image_pairs_in_same_frame 1",
                        "--FeatureMatching.use_gpu", "--SiftMatching.use_gpu", workerThreads);
                    if (rSpatial.Ok)
                        SessionBlackBoxLogger.Log("GoPro", "COLMAP spatial matcher: добавлены соседние по GNSS кадры и повторные проходы; пары внутри одной camera rig frame пропущены.");
                    else
                        SessionBlackBoxLogger.LogWarning("GoPro",
                            "COLMAP spatial matcher недоступен/не завершился; остаются результаты sequential matcher. " + rSpatial.Log);
                }

                if (_cancelRequested) return (false, null, "Остановлено.");
                onProgress?.Invoke("GoPro COLMAP [3/4]: построение 3D-модели и посадка на трассу МСК-25...");
                var rMapper = RunProcessSync(exePath,
                    $"mapper --database_path \"{dbPath}\" --image_path \"{imgDir}\" --output_path \"{sparseDir}\" " +
                    (usePositionPriors ? "--Mapper.use_prior_position 1 " : string.Empty) +
                    (rigConfigured ? "--Mapper.ba_refine_sensor_from_rig 0 " : string.Empty) +
                    "--Mapper.init_min_num_inliers 30 --Mapper.abs_pose_min_num_inliers 15 --Mapper.ba_refine_focal_length 0");
                if (!rMapper.Ok) return (false, null, $"Ошибка COLMAP mapper:\n{rMapper.Log}");

                var modelSubDir = Directory.GetDirectories(sparseDir)
                    .OrderByDescending(d => File.Exists(Path.Combine(d, "images.bin")) ? new FileInfo(Path.Combine(d, "images.bin")).Length : 0)
                    .FirstOrDefault();
                if (modelSubDir == null)
                    return (false, null, "COLMAP не смог собрать 3D-модель из кадров GoPro.");

                // Жёсткая посадка всей 3D-модели по координатам МСК-25
                string refFile = Path.Combine(workDir, "ref_msk25.txt");
                var refLines = new List<string>();
                foreach (DictionaryEntry de in mskCameras)
                {
                    string imageName = Convert.ToString(de.Key, CultureInfo.InvariantCulture) ?? string.Empty;
                    // Every sensor in one frame shares the same GNSS centre. Use only
                    // the reference sensor once per station for similarity alignment.
                    if (!imageName.StartsWith("0/", StringComparison.Ordinal)) continue;
                    if (de.Value is GroundCamMeta m)
                        refLines.Add($"{imageName} {m.MskE.ToString(CultureInfo.InvariantCulture)} {m.MskN.ToString(CultureInfo.InvariantCulture)} {m.Alt.ToString(CultureInfo.InvariantCulture)}");
                }
                File.WriteAllLines(refFile, refLines, Encoding.ASCII);

                string alignedDir = Path.Combine(workDir, "sparse_aligned");
                Directory.CreateDirectory(alignedDir);
                var rAlign = RunProcessSync(exePath,
                    $"model_aligner --input_path \"{modelSubDir}\" --output_path \"{alignedDir}\" " +
                    $"--ref_images_path \"{refFile}\" --ref_is_gps 0 --alignment_type custom --robust_alignment_max_error 4.0");
                bool alignmentTrusted = rAlign.Ok && File.Exists(Path.Combine(alignedDir, "images.bin"));
                string finalSparse = alignmentTrusted ? alignedDir : modelSubDir;

                RunProcessSync(exePath, $"model_converter --input_path \"{finalSparse}\" --output_path \"{txtDir}\" --output_type TXT");

                // Слой 1: чистый 2D-ортоплан земли
                onProgress?.Invoke("Слой 1/2: построение 2D-ортоплана земли (МСК-25)...");
                var ortho = RenderGroundOrthoInMsk25(imgDir, txtDir, mskCameras, targetDay, project);

                // Слой 2: плотная MVS-реконструкция. Не выдаём локальную модель за МСК-25,
                // если COLMAP model_aligner не подтвердил привязку к координатам камер.
                string denseStatus;
                bool denseSucceeded = false;
                if (!_cancelRequested)
                {
                    onProgress?.Invoke("Слой 2/2: плотная 3D-реконструкция фасадов и высотных объектов...");
                    string denseDir = Path.Combine(workDir, "dense");
                    var denseResult = BuildDenseCloud(exePath, imgDir, finalSparse, denseDir,
                        alignmentTrusted, message => onProgress?.Invoke(message));
                    denseSucceeded = denseResult.Ok;
                    denseStatus = denseResult.Message;
                    if (!denseResult.Ok)
                        denseStatus = "Плотное облако не прошло проверку: " + denseResult.Message;
                }
                else
                {
                    denseStatus = "Плотная реконструкция отменена.";
                }

                if (ortho == null)
                    return (false, null, "Не удалось сформировать 2D-ортоплан земли GoPro.");

                string completionStatus = denseSucceeded
                    ? "2D-слой сформирован; плотная реконструкция завершена."
                    : "СФОРМИРОВАН ТОЛЬКО 2D-СЛОЙ. Плотная 3D-реконструкция НЕ завершена; полный фотограмметрический результат НЕ получен.";
                SessionBlackBoxLogger.Log("GoPro",
                    $"Итог COLMAP: denseSuccess={denseSucceeded}; denseVertices={LastDenseVertexCount}; " +
                    $"displayPoints={LastDense3DPoints.Count}; alignmentTrusted={alignmentTrusted}; " +
                    $"orthoLayerCreated={ortho != null}.");

                return (true, ortho,
                    $"{completionStatus}\n" +
                    $"Слой 1 (2D-земля): слой сформирован, геометрическая полнота требует проверки качества.\n" +
                    $"Слой 2 (плотное облако): {denseStatus}\n" +
                    $"Точек в оперативном 3D-представлении: {LastDense3DPoints.Count:N0}.");
            }
            catch (Exception ex)
            {
                return (false, null, $"Ошибка сшивки GoPro: {ex.Message}");
            }
        }

        private static int WriteGroundPriorsToColmapDb(string dbPath, Hashtable mskCameras)
        {
            int expected = mskCameras.Values.Cast<object>().Count(v => v is GroundCamMeta);
            try
            {
                if (!File.Exists(dbPath))
                    throw new FileNotFoundException("COLMAP database not found.", dbPath);

                // Update COLMAP's SQLite database in-process. No external Python runtime,
                // launcher, PATH lookup, or generated script is required.
                var connectionString = new SqliteConnectionStringBuilder
                {
                    DataSource = dbPath,
                    Mode = SqliteOpenMode.ReadWrite,
                    Pooling = false
                }.ToString();

                using var connection = new SqliteConnection(connectionString);
                connection.Open();

                var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var columnsCommand = connection.CreateCommand())
                {
                    columnsCommand.CommandText = "PRAGMA table_info(images);";
                    using var reader = columnsCommand.ExecuteReader();
                    while (reader.Read())
                        columns.Add(reader.GetString(1));
                }

                if (!columns.Contains("prior_tx") || !columns.Contains("prior_ty") || !columns.Contains("prior_tz"))
                {
                    SessionBlackBoxLogger.LogWarning("GoPro",
                        "В схеме COLMAP отсутствуют поля prior_tx/prior_ty/prior_tz; GPS priors не записаны.");
                    return 0;
                }

                using var transaction = connection.BeginTransaction();
                using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = "UPDATE images SET prior_tx=$x, prior_ty=$y, prior_tz=$z WHERE name=$name;";
                update.Parameters.Add("$x", SqliteType.Real);
                update.Parameters.Add("$y", SqliteType.Real);
                update.Parameters.Add("$z", SqliteType.Real);
                update.Parameters.Add("$name", SqliteType.Text);

                int updated = 0;
                foreach (DictionaryEntry entry in mskCameras)
                {
                    if (entry.Value is not GroundCamMeta meta) continue;
                    update.Parameters["$x"].Value = meta.MskE;
                    update.Parameters["$y"].Value = meta.MskN;
                    update.Parameters["$z"].Value = meta.Alt;
                    update.Parameters["$name"].Value = Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty;
                    updated += Math.Max(0, update.ExecuteNonQuery());
                }

                transaction.Commit();

                if (updated < expected)
                    SessionBlackBoxLogger.LogWarning("GoPro",
                        $"GNSS priors записаны для {updated} из {expected} кадров COLMAP; часть имён не совпала с таблицей images.");

                if (updated < 3)
                {
                    SessionBlackBoxLogger.LogWarning("GoPro",
                        $"Недостаточно GNSS priors для привязки COLMAP: записано {updated}, требуется не менее 3. Mapper будет запущен без priors.");
                    return updated;
                }

                SessionBlackBoxLogger.Log("GoPro",
                    $"GNSS priors записаны непосредственно в SQLite COLMAP: {updated}/{expected} изображений (МСК-25).");
                return updated;
            }
            catch (Exception ex)
            {
                SessionBlackBoxLogger.LogWarning("GoPro",
                    "Не удалось записать GNSS priors непосредственно в SQLite COLMAP; Mapper продолжит без priors: " + ex.Message);
                return 0;
            }
        }

        /// <summary>
        /// COLMAP 4.x renamed the CPU/GPU option groups from SiftExtraction/SiftMatching
        /// to FeatureExtraction/FeatureMatching. Try the current names first and retry
        /// legacy names only when the executable explicitly rejects the option.
        /// </summary>
        private static (bool Ok, string Log) RunColmapWithCompatibleCpuFlag(
            string exePath, string command, string commonArgs, string currentFlag, string legacyFlag,
            int threadLimit)
        {
            string currentThreads = command == "feature_extractor"
                ? "--FeatureExtraction.num_threads" : "--FeatureMatching.num_threads";
            string legacyThreads = command == "feature_extractor"
                ? "--SiftExtraction.num_threads" : "--SiftMatching.num_threads";

            // COLMAP 4.x and 3.x use different option-group names. Retry only when
            // the CLI explicitly reports an unknown option; never hide real failures.
            foreach (string threadFlag in new[] { currentThreads, legacyThreads })
            {
                foreach (string gpuFlag in new[] { currentFlag, legacyFlag })
                {
                    var attempt = RunProcessSync(exePath,
                        $"{command} {commonArgs} {threadFlag} {threadLimit} {gpuFlag} 0");
                    if (attempt.Ok) return attempt;

                    bool unknownThread = IsColmapUnknownOption(attempt.Log, threadFlag);
                    bool unknownGpu = IsColmapUnknownOption(attempt.Log, gpuFlag);
                    if (unknownThread) break;
                    if (unknownGpu) continue;
                    return attempt;
                }
            }

            // Final compatibility fallback for wrappers/builds that expose neither
            // thread option group: retain the CPU-only switch and log the limitation.
            SessionBlackBoxLogger.LogWarning("GoPro",
                $"COLMAP не принял известные параметры ограничения потоков для команды {command}; запускается CPU-only совместимый режим без явного лимита потоков.");
            var fallback = RunProcessSync(exePath, $"{command} {commonArgs} {currentFlag} 0");
            if (fallback.Ok || !IsColmapUnknownOption(fallback.Log, currentFlag))
                return fallback;
            return RunProcessSync(exePath, $"{command} {commonArgs} {legacyFlag} 0");
        }

        private static bool IsColmapUnknownOption(string log, string option)
        {
            if (string.IsNullOrWhiteSpace(log)) return false;
            bool unknown = log.Contains("unrecognised option", StringComparison.OrdinalIgnoreCase) ||
                           log.Contains("unrecognized option", StringComparison.OrdinalIgnoreCase) ||
                           log.Contains("unknown option", StringComparison.OrdinalIgnoreCase);
            return unknown && log.Contains(option, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// If the saved setting points to a COLMAP batch wrapper, prefer the real CLI
        /// beside it. Some wrappers append obsolete SiftExtraction.use_gpu flags that
        /// cannot be overridden by arguments supplied by ExpertNormCAD.
        /// </summary>
        /// <summary>
        /// Prefer an explicitly configured COLMAP path, then discover the bundled
        /// Windows runtime shipped beside ExpertNormCAD. The release archive layout
        /// may contain a top-level directory, so search only inside the dedicated
        /// application COLMAP folder rather than scanning the whole computer.
        /// </summary>
        private static string ResolveColmapRuntimePath(string configuredPath)
        {
            if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
                return configuredPath;

            string appDirectory = AppDomain.CurrentDomain.BaseDirectory;
            string[] roots =
            {
                Path.Combine(appDirectory, "COLMAP"),
                Path.Combine(appDirectory, "Tools", "COLMAP")
            };

            foreach (string root in roots)
            {
                if (!Directory.Exists(root)) continue;

                string? wrapper = Directory.EnumerateFiles(root, "COLMAP.bat", SearchOption.AllDirectories)
                    .OrderBy(path => path.Length)
                    .FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(wrapper))
                    return wrapper;

                string? executable = Directory.EnumerateFiles(root, "colmap.exe", SearchOption.AllDirectories)
                    .Concat(Directory.EnumerateFiles(root, "COLMAP.exe", SearchOption.AllDirectories))
                    .OrderBy(path => path.Length)
                    .FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(executable))
                    return executable;
            }

            return configuredPath ?? string.Empty;
        }

        private static string ResolveColmapExecutable(string configuredPath)
        {
            string ext = Path.GetExtension(configuredPath);
            if (!ext.Equals(".bat", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase))
                return configuredPath;

            string dir = Path.GetDirectoryName(configuredPath) ?? Environment.CurrentDirectory;
            string parent = Directory.GetParent(dir)?.FullName ?? dir;
            string[] candidates =
            {
                Path.Combine(dir, "colmap.exe"),
                Path.Combine(dir, "COLMAP.exe"),
                Path.Combine(dir, "bin", "colmap.exe"),
                Path.Combine(dir, "bin", "COLMAP.exe"),
                Path.Combine(parent, "colmap.exe"),
                Path.Combine(parent, "bin", "colmap.exe")
            };

            return candidates.FirstOrDefault(File.Exists) ?? configuredPath;
        }

        private static (bool Ok, string Log) RunProcessSync(string exePath, string args)
        {
            if (_cancelRequested) return (false, "Остановлено.");

            string actualExePath = ResolveColmapExecutable(exePath);
            bool isBatch = Path.GetExtension(actualExePath).Equals(".bat", StringComparison.OrdinalIgnoreCase) ||
                           Path.GetExtension(actualExePath).Equals(".cmd", StringComparison.OrdinalIgnoreCase);
            var psi = isBatch
                ? new ProcessStartInfo
                {
                    FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                    Arguments = $"/d /s /c \"\"{actualExePath}\" {args}\"",
                    WorkingDirectory = Path.GetDirectoryName(actualExePath) ?? Environment.CurrentDirectory,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
                : new ProcessStartInfo(actualExePath, args)
                {
                    WorkingDirectory = Path.GetDirectoryName(actualExePath) ?? Environment.CurrentDirectory,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

            if (!isBatch)
            {
                string configuredDir = Path.GetDirectoryName(exePath) ?? string.Empty;
                string executableDir = Path.GetDirectoryName(actualExePath) ?? string.Empty;
                string existingPath = psi.Environment["PATH"] ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                var prepend = new[] { executableDir, configuredDir }
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Distinct(StringComparer.OrdinalIgnoreCase);
                psi.Environment["PATH"] = string.Join(Path.PathSeparator.ToString(), prepend) +
                    (string.IsNullOrWhiteSpace(existingPath) ? string.Empty : Path.PathSeparator + existingPath);
            }

            using var proc = Process.Start(psi);
            if (proc == null) return (false, "Не удалось запустить процесс COLMAP.");
            _activeProcess = proc;
            GroundColmapProcessSupervisor.Register(proc);
            ComputerPerformanceMonitor.RegisterHeavyChild(proc);
            var stopwatch = Stopwatch.StartNew();
            string operation = args.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "unknown";
            SessionBlackBoxLogger.Log("GoPro",
                $"COLMAP процесс запущен: {Path.GetFileName(actualExePath)}; PID={proc.Id}; " +
                $"операция={operation}; аргументы={args}; рабочая папка={psi.WorkingDirectory}.");
            try
            {
                var logLines = new ArrayList();
                proc.OutputDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data))
                        lock (logLines) { logLines.Add(e.Data); if (logLines.Count > 25) logLines.RemoveAt(0); }
                };
                proc.ErrorDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrEmpty(e.Data))
                        lock (logLines) { logLines.Add(e.Data); if (logLines.Count > 25) logLines.RemoveAt(0); }
                };

                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                proc.WaitForExit();

                stopwatch.Stop();
                string tail = string.Join("\n", (string[])logLines.ToArray(typeof(string)));
                if (tail.Length > 450) tail = tail.Substring(tail.Length - 450);
                SessionBlackBoxLogger.Log("GoPro",
                    $"COLMAP процесс завершён: {Path.GetFileName(actualExePath)}; PID={proc.Id}; " +
                    $"ExitCode={proc.ExitCode}; время={stopwatch.Elapsed}; операция={operation}; " +
                    $"аргументы={args}; вывод={(string.IsNullOrWhiteSpace(tail) ? "<stdout/stderr пусты>" : tail)}.");
                return (proc.ExitCode == 0, tail);
            }
            finally
            {
                ComputerPerformanceMonitor.UnregisterHeavyChild(proc);
                GroundColmapProcessSupervisor.Unregister(proc);
                if (ReferenceEquals(_activeProcess, proc)) _activeProcess = null;
            }
        }




        /// <summary>Читает fused.ply (или points3D.txt) в МСК-25 для отрисовки 3D-слоя.</summary>
        private static void LoadDensePlyToMsk25(string plyPath, string txtDir, Hashtable mskCameras)
        {
            LastDense3DPoints.Clear();

            string fallbackPts = Path.Combine(txtDir, "points3D.txt");
            string sourceFile = File.Exists(plyPath) ? plyPath : fallbackPts;
            if (!File.Exists(sourceFile)) return;

            bool isPly = sourceFile.EndsWith(".ply", StringComparison.OrdinalIgnoreCase);
            bool headerEnded = !isPly;

            foreach (var line in File.ReadLines(sourceFile))
            {
                if (string.IsNullOrWhiteSpace(line) || line.StartsWith("#")) continue;
                if (isPly && !headerEnded)
                {
                    if (line.Trim() == "end_header") headerEnded = true;
                    continue;
                }

                var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);

                if (isPly && p.Length >= 9 &&
                    double.TryParse(p[0], NumberStyles.Any, CultureInfo.InvariantCulture, out double x) &&
                    double.TryParse(p[1], NumberStyles.Any, CultureInfo.InvariantCulture, out double y) &&
                    double.TryParse(p[2], NumberStyles.Any, CultureInfo.InvariantCulture, out double z) &&
                    byte.TryParse(p[6], out byte r) &&
                    byte.TryParse(p[7], out byte g) &&
                    byte.TryParse(p[8], out byte b))
                {
                    if (Math.Abs(x) > 1000 && Math.Abs(y) > 1000 && z > -20 && z < 250)
                        LastDense3DPoints.Add((x, y, z, 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b));
                }
                else if (!isPly && p.Length >= 7 &&
                    double.TryParse(p[1], NumberStyles.Any, CultureInfo.InvariantCulture, out double px) &&
                    double.TryParse(p[2], NumberStyles.Any, CultureInfo.InvariantCulture, out double py) &&
                    double.TryParse(p[3], NumberStyles.Any, CultureInfo.InvariantCulture, out double pz) &&
                    byte.TryParse(p[4], out byte pr) &&
                    byte.TryParse(p[5], out byte pg) &&
                    byte.TryParse(p[6], out byte pb))
                {
                    if (Math.Abs(px) > 1000 && Math.Abs(py) > 1000)
                        LastDense3DPoints.Add((px, py, pz, 0xFF000000u | ((uint)pr << 16) | ((uint)pg << 8) | pb));
                }
            }
        }

        /// <summary>
        /// Ортопроекция нарезанных камер GoPro в МСК-25 по траектории движения.
        /// Вертикальная ось определяется по плоскости траектории центров камер, рабочий радиус
        /// каждого сектора ограничен 9 м по дорожному полотну (без далёкого горизонта).
        /// </summary>
        private static unsafe OrthophotoLayer? RenderGroundOrthoInMsk25(
            string imgDir, string txtDir, Hashtable mskCameras, DateTime targetDay, UnifiedProjectModel project)
        {
            string imgsFile = Path.Combine(txtDir, "images.txt");
            string camsFile = Path.Combine(txtDir, "cameras.txt");
            if (!File.Exists(imgsFile) || !File.Exists(camsFile)) return null;

            double focalPx = 640.0, cx0 = 640.0, cy0 = 480.0;
            foreach (var line in File.ReadLines(camsFile))
            {
                if (string.IsNullOrWhiteSpace(line) || line.StartsWith("#")) continue;
                var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (p.Length >= 5 &&
                    double.TryParse(p[2], NumberStyles.Any, CultureInfo.InvariantCulture, out double w) &&
                    double.TryParse(p[3], NumberStyles.Any, CultureInfo.InvariantCulture, out double h) &&
                    double.TryParse(p[4], NumberStyles.Any, CultureInfo.InvariantCulture, out double f))
                {
                    focalPx = f;
                    cx0 = p.Length >= 6 && double.TryParse(p[5], NumberStyles.Any, CultureInfo.InvariantCulture, out double px) ? px : w * 0.5;
                    cy0 = p.Length >= 7 && double.TryParse(p[6], NumberStyles.Any, CultureInfo.InvariantCulture, out double py) ? py : h * 0.5;
                    break;
                }
            }

            var camList = new List<GroundColmapCam>();
            // Preserve blank POINTS2D lines: images.txt is a strict two-line record format.
            // Filtering blank lines shifts records and can silently drop every second camera.
            var imgLines = File.ReadAllLines(imgsFile);
            for (int i = 0; i < imgLines.Length;)
            {
                string header = imgLines[i++].Trim();
                if (header.Length == 0 || header.StartsWith("#", StringComparison.Ordinal)) continue;
                if (i < imgLines.Length) i++; // skip the POINTS2D line, even when it is empty

                var p = header.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (p.Length < 10 ||
                    !double.TryParse(p[1], NumberStyles.Any, CultureInfo.InvariantCulture, out double qw) ||
                    !double.TryParse(p[2], NumberStyles.Any, CultureInfo.InvariantCulture, out double qx) ||
                    !double.TryParse(p[3], NumberStyles.Any, CultureInfo.InvariantCulture, out double qy) ||
                    !double.TryParse(p[4], NumberStyles.Any, CultureInfo.InvariantCulture, out double qz) ||
                    !double.TryParse(p[5], NumberStyles.Any, CultureInfo.InvariantCulture, out double tx) ||
                    !double.TryParse(p[6], NumberStyles.Any, CultureInfo.InvariantCulture, out double ty) ||
                    !double.TryParse(p[7], NumberStyles.Any, CultureInfo.InvariantCulture, out double tz))
                    continue;

                // COLMAP now stores the camera-folder prefix in NAME (e.g. 0/p_0001.jpg).
                // Keep it: it is part of the key in mskCameras and the relative image path.
                string name = p[9].Replace('\\', '/');
                GroundCamMeta? msk = mskCameras[name] as GroundCamMeta;
                if (msk == null)
                {
                    // Compatibility with old flat-sector sessions.
                    string basename = Path.GetFileName(name);
                    msk = mskCameras[basename] as GroundCamMeta;
                    if (msk == null) continue;
                    name = basename;
                }

                double r00 = 1 - 2 * (qy * qy + qz * qz), r01 = 2 * (qx * qy - qw * qz), r02 = 2 * (qx * qz + qw * qy);
                double r10 = 2 * (qx * qy + qw * qz), r11 = 1 - 2 * (qx * qx + qz * qz), r12 = 2 * (qy * qz - qw * qx);
                double r20 = 2 * (qx * qz - qw * qy), r21 = 2 * (qy * qz + qw * qx), r22 = 1 - 2 * (qx * qx + qy * qy);

                camList.Add(new GroundColmapCam
                {
                    FileName = name,
                    R00 = r00, R01 = r01, R02 = r02, Tx = tx,
                    R10 = r10, R11 = r11, R12 = r12, Ty = ty,
                    R20 = r20, R21 = r21, R22 = r22, Tz = tz,
                    Cx = -(r00 * tx + r10 * ty + r20 * tz),
                    Cy = -(r01 * tx + r11 * ty + r21 * tz),
                    Cz = -(r02 * tx + r12 * ty + r22 * tz),
                    MskE = msk.MskE,
                    MskN = msk.MskN,
                    Alt = msk.Alt
                });
            }

            var cams = camList.ToArray();
            if (cams.Length < 3)
            {
                SessionBlackBoxLogger.LogWarning("GoPro",
                    $"COLMAP images.txt: удалось связать только {cams.Length} камер с GNSS-метаданными из {mskCameras.Count}; проверьте имена изображений/rig folders.");
                return null;
            }
            SessionBlackBoxLogger.Log("GoPro",
                $"COLMAP model: найдено камер для ортопроекции {cams.Length}/{mskCameras.Count}; camera rig folder paths сохранены.");

            // Вертикальная ось — по минимальному разбросу координат центров камер (плоскость траектории)
            double varX = cams.Max(c => c.Cx) - cams.Min(c => c.Cx);
            double varY = cams.Max(c => c.Cy) - cams.Min(c => c.Cy);
            double varZ = cams.Max(c => c.Cz) - cams.Min(c => c.Cz);
            int upAxis = (varY <= varX && varY <= varZ) ? 1 : (varZ <= varX ? 2 : 0);

            double bestMag = -1.0;
            double scale = 1.0, cosA = 1.0, sinA = 0.0;
            double cMean1 = 0, cMean2 = 0, mMeanE = 0, mMeanN = 0;
            int bestSign2 = 1;

            foreach (int sign2 in new[] { 1, -1 })
            {
                double H1(GroundColmapCam c) => upAxis == 0 ? c.Cy : c.Cx;
                double H2(GroundColmapCam c) => sign2 * (upAxis == 1 ? c.Cz : (upAxis == 2 ? c.Cy : c.Cz));

                double cm1 = cams.Average(H1), cm2 = cams.Average(H2);
                double me = cams.Average(c => c.MskE), mn = cams.Average(c => c.MskN);
                double nc = 0, ns = 0, dnSum = 0;

                foreach (var c in cams)
                {
                    double ux = H1(c) - cm1, uy = H2(c) - cm2;
                    double de = c.MskE - me, dn = c.MskN - mn;
                    nc += ux * de + uy * dn;
                    ns += ux * dn - uy * de;
                    dnSum += ux * ux + uy * uy;
                }

                double m = Math.Sqrt(nc * nc + ns * ns);
                if (m > bestMag && dnSum > 1e-6)
                {
                    bestMag = m;
                    bestSign2 = sign2;
                    cMean1 = cm1; cMean2 = cm2; mMeanE = me; mMeanN = mn;
                    scale = Math.Clamp(m / dnSum, 0.05, 500.0);
                    cosA = nc / m;
                    sinA = ns / m;
                }
            }

            double GetUp(GroundColmapCam c) => upAxis == 1 ? c.Cy : (upAxis == 2 ? c.Cz : c.Cx);

            (double E, double N) ColmapToMsk(double wx, double wy, double wz)
            {
                double h1 = upAxis == 0 ? wy : wx;
                double h2 = bestSign2 * (upAxis == 1 ? wz : (upAxis == 2 ? wy : wz));
                double ux = h1 - cMean1, uy = h2 - cMean2;
                return (mMeanE + scale * (ux * cosA - uy * sinA),
                        mMeanN + scale * (ux * sinA + uy * cosA));
            }

            (double Wx, double Wy, double Wz) MskAndUpToColmap(double e, double n, double upCoord)
            {
                double de = (e - mMeanE) / scale, dn = (n - mMeanN) / scale;
                double h1 = cMean1 + (de * cosA + dn * sinA);
                double h2 = bestSign2 * (cMean2 + (-de * sinA + dn * cosA));
                if (upAxis == 1) return (h1, upCoord, h2);
                if (upAxis == 2) return (h1, h2, upCoord);
                return (upCoord, h1, h2);
            }

            // Уровень дорожного полотна — на высоту камеры ниже центров камер в масштабе COLMAP
            double optSignSum = cams.Sum(c => upAxis == 1 ? c.R21 : (upAxis == 2 ? c.R22 : c.R20));
            double downDir = optSignSum >= 0 ? 1.0 : -1.0;
            double roadUpCoord = cams.Average(c => GetUp(c) + downDir * (c.Alt / scale));

            double minE = double.MaxValue, maxE = double.MinValue, minN = double.MaxValue, maxN = double.MinValue;
            const double groundPatchRadiusM = 6.5;

            foreach (var c in cams)
            {
                var (ce, cn) = ColmapToMsk(c.Cx, c.Cy, c.Cz);
                c.CenterE = ce;
                c.CenterN = cn;
                c.Pad = groundPatchRadiusM;

                minE = Math.Min(minE, ce - groundPatchRadiusM);
                maxE = Math.Max(maxE, ce + groundPatchRadiusM);
                minN = Math.Min(minN, cn - groundPatchRadiusM);
                maxN = Math.Max(maxN, cn + groundPatchRadiusM);
            }

            if (maxE <= minE || maxN <= minN) return null;

            int outW = Math.Clamp((int)Math.Ceiling((maxE - minE) / 0.05), 512, 6000);
            int outH = Math.Clamp((int)Math.Round(outW * ((maxN - minN) / (maxE - minE))), 512, 6000);
            double pxSize = (maxE - minE) / outW;

            var bitmaps = new SKBitmap?[cams.Length];
            var camPtrs = new uint*[cams.Length];
            var camWidths = new int[cams.Length];
            var camHeights = new int[cams.Length];

            var orthoBmp = new SKBitmap(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul);
            orthoBmp.Erase(SKColors.Transparent);

            try
            {
                for (int i = 0; i < cams.Length; i++)
                {
                    string fullPath = Path.Combine(imgDir, cams[i].FileName);
                    if (!File.Exists(fullPath)) continue;

                    var bmp = SKBitmap.Decode(fullPath);
                    if (bmp != null)
                    {
                        bitmaps[i] = bmp;
                        camPtrs[i] = (uint*)bmp.GetPixels().ToPointer();
                        camWidths[i] = bmp.Width;
                        camHeights[i] = bmp.Height;
                    }
                }

                uint* dstBasePtr = (uint*)orthoBmp.GetPixels().ToPointer();

                System.Threading.Tasks.Parallel.For(0, outH, py =>
                {
                    double n = maxN - py * pxSize;
                    uint* dstRow = dstBasePtr + py * outW;

                    for (int px = 0; px < outW; px++)
                    {
                        double e = minE + px * pxSize;
                        var (wx, wy, wz) = MskAndUpToColmap(e, n, roadUpCoord);

                        double sumR = 0, sumG = 0, sumB = 0, sumWeight = 0;

                        for (int idxC = 0; idxC < cams.Length; idxC++)
                        {
                            uint* srcPtr = camPtrs[idxC];
                            if (srcPtr == null) continue;

                            var cam = cams[idxC];
                            double de = e - cam.CenterE, dn = n - cam.CenterN;
                            double dCenter = Math.Sqrt(de * de + dn * dn);
                            if (dCenter > cam.Pad) continue;

                            double xc = cam.R00 * wx + cam.R01 * wy + cam.R02 * wz + cam.Tx;
                            double yc = cam.R10 * wx + cam.R11 * wy + cam.R12 * wz + cam.Ty;
                            double zc = cam.R20 * wx + cam.R21 * wy + cam.R22 * wz + cam.Tz;
                            if (zc <= 0.2) continue;

                            double u = focalPx * (xc / zc) + cx0;
                            double v = focalPx * (yc / zc) + cy0;

                            int cw = camWidths[idxC], ch = camHeights[idxC];
                            if (u >= 4 && u < cw - 5 && v >= cy0 * 1.05 && v < ch - 5)
                            {
                                double nx = Math.Abs(u - cx0) / (cw * 0.5);
                                double ny = Math.Abs(v - cy0) / (ch * 0.5);
                                double distFade = Math.Clamp((cam.Pad - dCenter) / 2.5, 0.05, 1.0);
                                double edgeFactor = Math.Max(0.02, (1.0 - nx * nx) * (1.0 - ny * ny)) * distFade;
                                double weight = edgeFactor * edgeFactor;

                                int u0 = (int)u, v0 = (int)v;
                                double du = u - u0, dv = v - v0;
                                double idu = 1.0 - du, idv = 1.0 - dv;

                                uint p00 = srcPtr[v0 * cw + u0];
                                uint p10 = srcPtr[v0 * cw + u0 + 1];
                                uint p01 = srcPtr[(v0 + 1) * cw + u0];
                                uint p11 = srcPtr[(v0 + 1) * cw + u0 + 1];

                                double w00 = idu * idv, w10 = du * idv, w01 = idu * dv, w11 = du * dv;

                                sumR += (((p00 >> 16) & 0xFF) * w00 + ((p10 >> 16) & 0xFF) * w10 + ((p01 >> 16) & 0xFF) * w01 + ((p11 >> 16) & 0xFF) * w11) * weight;
                                sumG += (((p00 >> 8) & 0xFF) * w00 + ((p10 >> 8) & 0xFF) * w10 + ((p01 >> 8) & 0xFF) * w01 + ((p11 >> 8) & 0xFF) * w11) * weight;
                                sumB += ((p00 & 0xFF) * w00 + (p10 & 0xFF) * w10 + (p01 & 0xFF) * w01 + (p11 & 0xFF) * w11) * weight;
                                sumWeight += weight;
                            }
                        }

                        if (sumWeight > 0)
                        {
                            uint rr = (uint)Math.Clamp(sumR / sumWeight, 0, 255);
                            uint gg = (uint)Math.Clamp(sumG / sumWeight, 0, 255);
                            uint bb = (uint)Math.Clamp(sumB / sumWeight, 0, 255);
                            dstRow[px] = 0xFF000000u | (rr << 16) | (gg << 8) | bb;
                        }
                    }
                });
            }
            finally
            {
                for (int i = 0; i < bitmaps.Length; i++) bitmaps[i]?.Dispose();
            }

            string permDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "ExpertNormCAD_ГотовыеОртофото_GoPro");
            Directory.CreateDirectory(permDir);

            string baseName = $"gopro_ortho_msk25_{targetDay:yyyyMMdd}_{DateTime.Now:HHmmss}";
            string pngPath = Path.Combine(permDir, $"{baseName}.png");

            using (var img = SKImage.FromBitmap(orthoBmp))
            using (var data = img.Encode(SKEncodedImageFormat.Png, 95))
            using (var fs = File.OpenWrite(pngPath))
                data.SaveTo(fs);

            File.WriteAllLines(Path.ChangeExtension(pngPath, ".pgw"), new[]
            {
                pxSize.ToString(CultureInfo.InvariantCulture), "0.0", "0.0",
                (-pxSize).ToString(CultureInfo.InvariantCulture),
                minE.ToString(CultureInfo.InvariantCulture),
                maxN.ToString(CultureInfo.InvariantCulture)
            });

            orthoBmp.Dispose();

            var layer = GeoAndRasterEngine.LoadOrthophotoWithWorldFile(pngPath);
            if (layer != null)
            {
                layer.Name = $"[GoPro-Орто {targetDay:dd.MM.yyyy}]";
                BakedGoProOrthophotos.Add(layer);
                project.Orthophotos.RemoveAll(o => o.Name.StartsWith("[GoPro-Орто", StringComparison.Ordinal));
                project.Orthophotos.Add(layer);
            }

            return layer;
        }

    }
}
