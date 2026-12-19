using ClosedXML.Excel;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using ExpertNormCAD.Core;
using Microsoft.Win32;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using SkiaSharp.Views.WPF;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Xml.Linq;

namespace ExpertNormCAD.Engines
{
    public sealed class GpsTrackSample
    {
        public DateTime TimestampUtc { get; set; }
        public double VideoOffsetSec { get; set; }
        public double Lat { get; set; }
        public double Lon { get; set; }
        public double AltitudeM { get; set; }
        public double SpeedMps { get; set; }
        public double HeadingDeg { get; set; }
        public int FixQuality { get; set; } = 3; // 0=нет, 2=2D, 3=3D
        public double Dop { get; set; } = 1.5;
        public double MskE { get; set; }
        public double MskN { get; set; }
        public double CumulativeDistM { get; set; }
        public string StationText { get; set; } = string.Empty;
    }

    public sealed class GroundTrackRecord
    {
        public string TrackId { get; set; } = Guid.NewGuid().ToString("N")[..8];
        public string SourceFilePath { get; set; } = string.Empty;
        public string SourceFileName { get; set; } = string.Empty;
        public string DeviceKind { get; set; } = "GoPro GPMF"; // "GoPro GPMF", "Insta360", "GPX/CSV"
        public double TotalLengthM { get; set; }
        public double DurationSec { get; set; }
        public bool IsVisible { get; set; } = true;
        public List<GpsTrackSample> Samples { get; set; } = new();
    }

    public sealed class GroundPanoramaFrame
    {
        public string FrameId { get; set; } = Guid.NewGuid().ToString("N")[..8];
        public string FilePath { get; set; } = string.Empty;
        public string FileName { get; set; } = string.Empty;
        public string CameraModel { get; set; } = "Insta360 / 360°";
        public bool IsEquirectangular360 { get; set; }
        public bool HasCoordinates { get; set; } = true;

        /// <summary>Сверхширокая полоса маршрута (не сфера): прокрутка слева направо, без зацикливания.</summary>
        public bool IsLinearStripPanorama { get; set; }
        public DateTime CapturedAtUtc { get; set; }
        public double Lat { get; set; }
        public double Lon { get; set; }
        public double AltitudeM { get; set; }
        public double MskE { get; set; }
        public double MskN { get; set; }
        public double PoseHeadingDeg { get; set; }
        public double PosePitchDeg { get; set; }
        public double PoseRollDeg { get; set; }
        public string StationText { get; set; } = "ПК не привязан";
        public double AxisChainageM { get; set; }
        public double AxisOffsetM { get; set; }
        public string LinkedVideoPath { get; set; } = string.Empty;
        public double LinkedVideoSec { get; set; }
    }

    public sealed class FieldDefectRecord
    {
        public int Number { get; set; }
        public string DefectId { get; set; } = Guid.NewGuid().ToString("N")[..8];
        public DateTime RecordedAt { get; set; } = DateTime.Now;
        public string Category { get; set; } = "Дефект дорожного покрытия";
        public string Severity { get; set; } = "Критичный (требует устранения)";
        public string Description { get; set; } = string.Empty;
        public string NormativeRef { get; set; } = "ГОСТ Р 50597-2017 / СП 34.13330";
        public string StationText { get; set; } = string.Empty;
        public double MskE { get; set; }
        public double MskN { get; set; }
        public double AltitudeM { get; set; }
        public double ViewYawDeg { get; set; }
        public double ViewPitchDeg { get; set; }
        public string SourcePanoramaPath { get; set; } = string.Empty;
        public string SnapshotImagePath { get; set; } = string.Empty;
    }

    public sealed class GroundMediaImportSummary
    {
        public int TracksAdded { get; set; }
        public int TrackPointsTotal { get; set; }
        public int PanoramasAdded { get; set; }
        public int RegularPhotosAdded { get; set; }
        public int ExternalTracksParsed { get; set; }
        public List<string> Notes { get; } = new();
    }

    /// <summary>
    /// Модуль наземной фото/видеофиксации:
    /// 1) Бинарный парсер телеметрии GoPro GPMF из MP4/.360 (GPS5/GPS9 + таймкоды);
    /// 2) Парсер панорам 360° Insta360/GoPro (EXIF/XMP GPano) + синхронизация с GPX/CSV треками;
    /// 3) Пересчёт в МСК-25, привязка к пикетажу трассы и отображение на плане/3D;
    /// 4) Интерактивный сферический просмотрщик 360° с фиксацией дефектов в ведомость.
    /// </summary>
    public static partial class GroundMediaEngine
    {
        public static List<GroundTrackRecord> Tracks { get; } = new();

        /// <summary>Показывать GPS-треки видео на плане.</summary>
        public static bool ShowVideoGpsTracks { get; set; } = true;

        /// <summary>
        /// Убирает «клубки» дрожания GPS на стоянках (шаг < 1.2 м) и выбросы > 60 м,
        /// а также удаляет вырожденные треки короче 5 метров.
        /// </summary>
        public static void CleanJitterFromTracks()
        {
            for (int t = Tracks.Count - 1; t >= 0; t--)
            {
                var tr = Tracks[t];
                if (tr.Samples == null || tr.Samples.Count < 2)
                {
                    Tracks.RemoveAt(t);
                    continue;
                }

                var filtered = new List<GpsTrackSample> { tr.Samples[0] };
                double totalLen = 0.0;

                for (int i = 1; i < tr.Samples.Count; i++)
                {
                    var prev = filtered[^1];
                    var cur = tr.Samples[i];
                    double dist = Math.Sqrt(Math.Pow(cur.MskE - prev.MskE, 2) + Math.Pow(cur.MskN - prev.MskN, 2));

                    if (dist < 1.2 || dist > 60.0) continue;

                    totalLen += dist;
                    filtered.Add(cur);
                }

                if (filtered.Count < 2 || totalLen < 5.0)
                    Tracks.RemoveAt(t);
                else
                    tr.Samples = filtered;
            }
        }
        public static List<GroundPanoramaFrame> Panoramas { get; } = new();
        public static List<FieldDefectRecord> Defects { get; } = new();

        private static double Hypot(double a, double b) => Math.Sqrt(a * a + b * b);

        public static void ClearAll()
        {
            Tracks.Clear();
            Panoramas.Clear();
            Defects.Clear();
        }

        /// <summary>
        /// Импортирует папку или набор файлов наземной съёмки: GoPro MP4/JPG, Insta360 JPG/INSP/MP4, GPX, CSV.
        /// </summary>
        public static GroundMediaImportSummary ImportFilesAndFolders(
            IEnumerable<string> paths,
            UnifiedProjectModel project,
            IProgress<(int Done, int Total, string Current)>? progress = null,
            bool respectCancellation = false,
            bool onlyIndexedGpsVideos = false)
        {
            var summary = new GroundMediaImportSummary();
            var allFiles = new List<string>();

            foreach (var p in paths)
            {
                if (respectCancellation && FieldMediaEngine.CancelScanRequested) break;
                if (File.Exists(p))
                {
                    allFiles.Add(p);
                }
                else if (Directory.Exists(p))
                {
                    try
                    {
                        foreach (var file in Directory.EnumerateFiles(p, "*.*", SearchOption.AllDirectories))
                        {
                            if (respectCancellation && FieldMediaEngine.CancelScanRequested) break;
                            if (IsSupportedGroundFile(file)) allFiles.Add(file);
                        }
                    }
                    catch { }
                }
            }

            allFiles = allFiles.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (allFiles.Count == 0) return summary;

            // Автоподхват уже располагает результатами GPS-индекса. Повторно разбирать
            // десятки видео без подтверждённой GPMF-телеметрии не нужно: это занимало
            // минуты и резко раздувало память. Ручной импорт папки по-прежнему проверяет все видео.
            if (onlyIndexedGpsVideos)
            {
                // Для автоматического подхвата разрешены только конкретные файлы,
                // чьи GPS-координаты уже прошли пространственный фильтр объекта (100 м).
                // Нельзя импортировать все фотографии из папки лишь потому, что один
                // ролик/кадр этой папки оказался рядом: в одной папке могут быть разные выезды.
                var indexedGpsMedia = FieldMediaEngine.LoadedMedia
                    .Where(item => item.HasCoordinates && double.IsFinite(item.MskX) && double.IsFinite(item.MskY))
                    .Select(item => item.FilePath)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                int skippedUnmatchedMedia = allFiles.Count(file =>
                {
                    string ext = Path.GetExtension(file).ToLowerInvariant();
                    return ext is ".mp4" or ".360" or ".insv" or ".jpg" or ".jpeg" or ".insp"
                        ? !indexedGpsMedia.Contains(file)
                        : false;
                });
                allFiles = allFiles.Where(file =>
                {
                    string ext = Path.GetExtension(file).ToLowerInvariant();
                    // GPX/CSV оставляем как вспомогательные треки только в уже выбранных папках.
                    return ext is ".gpx" or ".csv" ||
                           (ext is ".mp4" or ".360" or ".insv" or ".jpg" or ".jpeg" or ".insp") &&
                           indexedGpsMedia.Contains(file);
                }).ToList();
                if (skippedUnmatchedMedia > 0)
                    SessionBlackBoxLogger.Log("GoPro",
                        $"Автоподхват: отсечено файлов вне пространственного списка GPS-материалов объекта (100 м): {skippedUnmatchedMedia}; оставлено подтверждённых файлов: {indexedGpsMedia.Count}.");
            }
            if (allFiles.Count == 0) return summary;

            // 1. Сначала разбираем внешние GPX/CSV треки — они нужны для геопривязки панорам без встроенного GPS
            var externalTracks = new List<GroundTrackRecord>();
            var gpxCsvFiles = allFiles.Where(f =>
                f.EndsWith(".gpx", StringComparison.OrdinalIgnoreCase) ||
                f.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)).ToList();

            foreach (var tf in gpxCsvFiles)
            {
                if (respectCancellation && FieldMediaEngine.CancelScanRequested) break;
                var trk = tf.EndsWith(".gpx", StringComparison.OrdinalIgnoreCase)
                    ? ParseGpxTrack(tf)
                    : ParseCsvTrack(tf);
                if (trk != null && trk.Samples.Count >= 2)
                {
                    externalTracks.Add(trk);
                    AddOrReplaceTrack(trk);
                    summary.TracksAdded++;
                    summary.ExternalTracksParsed++;
                    summary.TrackPointsTotal += trk.Samples.Count;
                }
            }

            // 2. Сначала разбираем все видео текущего импорта. Их GPMF-треки нужны
            // для интерполяции координат обычных фото, у которых нет собственного GPS EXIF.
            var mediaFiles = allFiles.Except(gpxCsvFiles, StringComparer.OrdinalIgnoreCase).ToList();
            var sessionTracks = new List<GroundTrackRecord>(externalTracks);
            var videoFiles = mediaFiles.Where(file =>
            {
                string ext = Path.GetExtension(file).ToLowerInvariant();
                return ext is ".mp4" or ".360" or ".insv";
            }).ToList();
            var photoFiles = mediaFiles.Where(file =>
            {
                string ext = Path.GetExtension(file).ToLowerInvariant();
                return ext is ".jpg" or ".jpeg" or ".insp";
            }).ToList();

            int done = 0;
            foreach (var file in videoFiles)
            {
                if (respectCancellation && FieldMediaEngine.CancelScanRequested) break;
                done++;
                if (done % 5 == 0 || done == videoFiles.Count)
                    progress?.Report((done, videoFiles.Count + photoFiles.Count, Path.GetFileName(file)));

                var track = ExtractGpmfTrackFromMp4(file);
                if (track == null || track.Samples.Count < 2)
                {
                    SessionBlackBoxLogger.Log("GoPro", $"GPS-трек не извлечён из {Path.GetFileName(file)}. Для Insta360 INSv при отсутствии встроенной совместимой телеметрии загрузите парный GPX/CSV.");
                    continue;
                }

                AddOrReplaceTrack(track);
                sessionTracks.Add(track);
                summary.TracksAdded++;
                summary.TrackPointsTotal += track.Samples.Count;

                // Создаём опорные точки обзора вдоль видео каждые ~25 м для быстрого перехода по маршруту
                double nextKeyDist = 0;
                foreach (var sample in track.Samples)
                {
                    if (respectCancellation && FieldMediaEngine.CancelScanRequested) break;
                    // Автоматически используем только участок GPS-трека в пределах 100 м от объекта.
                    // Иначе один близкий кадр/ролик мог импортировать весь маршрут длиной в километры.
                    if (onlyIndexedGpsVideos &&
                        !FieldMediaEngine.IsCoordinateInsideProjectWindow(sample.MskE, sample.MskN, project, 100.0))
                        continue;
                    if (sample.CumulativeDistM < nextKeyDist) continue;
                    nextKeyDist += 25.0;
                    AddOrReplacePanorama(new GroundPanoramaFrame
                    {
                        FilePath = file,
                        FileName = $"{Path.GetFileName(file)} @ {TimeSpan.FromSeconds(sample.VideoOffsetSec):mm\\:ss}",
                        CameraModel = Path.GetExtension(file).Equals(".360", StringComparison.OrdinalIgnoreCase)
                            ? "GoPro MAX / 360° Видео" : "GoPro Hero (GPMF Видео)",
                        IsEquirectangular360 = false,
                        CapturedAtUtc = sample.TimestampUtc,
                        Lat = sample.Lat,
                        Lon = sample.Lon,
                        AltitudeM = sample.AltitudeM,
                        MskE = sample.MskE,
                        MskN = sample.MskN,
                        PoseHeadingDeg = sample.HeadingDeg,
                        LinkedVideoPath = file,
                        LinkedVideoSec = sample.VideoOffsetSec
                    });
                }
            }

            foreach (var file in photoFiles)
            {
                if (respectCancellation && FieldMediaEngine.CancelScanRequested) break;
                done++;
                if (done % 5 == 0 || done == videoFiles.Count + photoFiles.Count)
                    progress?.Report((done, videoFiles.Count + photoFiles.Count, Path.GetFileName(file)));

                var frame = ReadPanoramaOrPhotoMetadata(file, sessionTracks);
                if (frame == null) continue;
                AddOrReplacePanorama(frame);
                if (frame.IsEquirectangular360) summary.PanoramasAdded++;
                else summary.RegularPhotosAdded++;
            }

            // 3. Пересчёт координат МСК-25 с учётом системного сдвига GPS и привязка к пикетажу трассы
            RefreshMsk25AndStationing(project);

            // 4. Синхронизируем с FieldMediaEngine.LoadedMedia, чтобы существующие 2D/3D-инструменты тоже видели кадры
            foreach (var p in Panoramas)
            {
                if (respectCancellation && FieldMediaEngine.CancelScanRequested) break;
                if (!string.IsNullOrEmpty(p.LinkedVideoPath)) continue;

                var item = new FieldMediaItem
                {
                    FilePath = p.FilePath,
                    FileName = p.FileName,
                    MediaType = p.IsEquirectangular360 ? "Insta360" : "GoPro",
                    SurveyTitle = Path.GetFileName(Path.GetDirectoryName(p.FilePath) ?? string.Empty),
                    Lat = p.Lat,
                    Lon = p.Lon,
                    HasCoordinates = p.HasCoordinates,
                    MskX = p.MskE,
                    MskY = p.MskN,
                    AltitudeM = p.AltitudeM,
                    HeadingDeg = p.PoseHeadingDeg,
                    CapturedAt = p.CapturedAtUtc.ToLocalTime()
                };

                var located = FieldMediaEngine.LoadedMedia.FirstOrDefault(m =>
                    m.FilePath.Equals(p.FilePath, StringComparison.OrdinalIgnoreCase));
                if (p.HasCoordinates)
                {
                    if (located != null) continue;
                    // Если GPS появился после сопоставления с GPX/видеотреком,
                    // переносим кадр из списка no-GPS в геопривязанный список.
                    FieldMediaEngine.LoadedUnlocatedMedia.RemoveAll(m =>
                        m.FilePath.Equals(p.FilePath, StringComparison.OrdinalIgnoreCase));
                    FieldMediaEngine.LoadedMedia.Add(item);
                }
                else
                {
                    if (located != null) continue;
                    if (!FieldMediaEngine.LoadedUnlocatedMedia.Any(m =>
                        m.FilePath.Equals(p.FilePath, StringComparison.OrdinalIgnoreCase)))
                        FieldMediaEngine.LoadedUnlocatedMedia.Add(item);
                }
            }

            CleanJitterFromTracks();

            // Persist provenance for media already imported by this explicit/import-reuse path.
            // This consumes in-memory indexes only: no new disk scan, device access or file copy.
            SpatialSceneSyncEngine.SyncLoadedMedia(project, FieldMediaEngine.AllLoadedMedia, Panoramas, Tracks);

            return summary;
}

        private static bool IsSupportedGroundFile(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is ".gpx" or ".csv") return true;
            if (ext is ".mp4" or ".360" or ".insv")
            {
                try { return new FileInfo(path).Length > 2_000_000; } catch { return false; }
            }
            if (ext is ".jpg" or ".jpeg" or ".insp")
            {
                try { return new FileInfo(path).Length > 150_000; } catch { return false; }
            }
            return false;
        }

        private static void AddOrReplaceTrack(GroundTrackRecord trk)
        {
            Tracks.RemoveAll(t => t.SourceFilePath.Equals(trk.SourceFilePath, StringComparison.OrdinalIgnoreCase));
            Tracks.Add(trk);
        }

        private static void AddOrReplacePanorama(GroundPanoramaFrame frame)
        {
            if (frame == null) return;

            lock (Panoramas)
            {
                Panoramas.RemoveAll(p =>
                    p == null ||
                    string.Equals(p.FilePath, frame.FilePath, StringComparison.OrdinalIgnoreCase) &&
                    Math.Abs(p.LinkedVideoSec - frame.LinkedVideoSec) < 0.5);
                Panoramas.Add(frame);
            }
        }

        /// <summary>
        /// Пересчитывает WGS-84 → МСК-25 для всех треков и панорам и привязывает их к ближайшей оси дороги (пикетаж ПК+).
        /// </summary>
        public static void RefreshMsk25AndStationing(UnifiedProjectModel project)
        {
            var axisPts = ExtractMainRoadAxis(project);
            var cumulativeAxis = new List<double>(axisPts.Count);
            double accAxis = 0;
            for (int i = 0; i < axisPts.Count; i++)
            {
                if (i > 0)
                    accAxis += Hypot(axisPts[i].X - axisPts[i - 1].X, axisPts[i].Y - axisPts[i - 1].Y);
                cumulativeAxis.Add(accAxis);
            }

            foreach (var trk in Tracks)
            {
                double dist = 0;
                for (int i = 0; i < trk.Samples.Count; i++)
                {
                    var s = trk.Samples[i];
                    if (Math.Abs(s.Lat) > 0.1 && Math.Abs(s.Lon) > 0.1)
                    {
                        var (cadX, cadY) = GeoAndRasterEngine.Wgs84ToMsk25(s.Lat, s.Lon);
                        s.MskE = cadX;
                        s.MskN = cadY;
                    }

                    double effE = s.MskE + FieldMediaEngine.GpsOffsetMsk25.ShiftE;
                    double effN = s.MskN + FieldMediaEngine.GpsOffsetMsk25.ShiftN;

                    if (i > 0)
                    {
                        var prev = trk.Samples[i - 1];
                        double prevE = prev.MskE + FieldMediaEngine.GpsOffsetMsk25.ShiftE;
                        double prevN = prev.MskN + FieldMediaEngine.GpsOffsetMsk25.ShiftN;
                        double seg = Hypot(effE - prevE, effN - prevN);
                        if (seg < 250.0) dist += seg;
                        if (seg > 0.25)
                        {
                            double az = Math.Atan2(effE - prevE, effN - prevN) * 180.0 / Math.PI;
                            if (az < 0) az += 360.0;
                            s.HeadingDeg = az;
                        }
                    }

                    s.CumulativeDistM = dist;

                    if (axisPts.Count >= 2 && TryProjectOnAxis(effE, effN, axisPts, cumulativeAxis, out double chainage, out _))
                        s.StationText = FormatStation(chainage);
                    else
                        s.StationText = FormatStation(dist);
                }
                trk.TotalLengthM = dist;
            }

            foreach (var p in Panoramas)
            {
                if (!p.HasCoordinates)
                {
                    p.MskE = 0;
                    p.MskN = 0;
                    p.StationText = "Нет GPS/трека; требуется ручная привязка";
                    continue;
                }

                if (Math.Abs(p.Lat) > 0.1 && Math.Abs(p.Lon) > 0.1)
                {
                    var (cadX, cadY) = GeoAndRasterEngine.Wgs84ToMsk25(p.Lat, p.Lon);
                    p.MskE = cadX;
                    p.MskN = cadY;
                }

                double effE = p.MskE + FieldMediaEngine.GpsOffsetMsk25.ShiftE;
                double effN = p.MskN + FieldMediaEngine.GpsOffsetMsk25.ShiftN;

                if (axisPts.Count >= 2 && TryProjectOnAxis(effE, effN, axisPts, cumulativeAxis, out double chainage, out double signedOffset))
                {
                    p.AxisChainageM = chainage;
                    p.AxisOffsetM = signedOffset;
                    string side = Math.Abs(signedOffset) < 0.3 ? "по оси" : (signedOffset > 0 ? $"справа {signedOffset:F1} м" : $"слева {Math.Abs(signedOffset):F1} м");
                    p.StationText = $"{FormatStation(chainage)} ({side})";
                }
                else
                {
                    p.StationText = $"E={effE:F1}; N={effN:F1}";
                }
            }
                    CleanJitterFromTracks();

}

        public static string FormatStation(double meters)
        {
            if (meters < 0) meters = 0;
            int pk = (int)Math.Floor(meters / 100.0);
            double rem = meters - pk * 100.0;
            return $"ПК{pk}+{rem:00.0}";
        }

        private static List<(double X, double Y)> ExtractMainRoadAxis(UnifiedProjectModel project)
        {
            var preferred = project.CadEntities.FirstOrDefault(e =>
                e.Points.Count >= 2 &&
                (e.LayerName.Equals("ПР_Трасса_оптимум", StringComparison.OrdinalIgnoreCase) ||
                 e.LayerName.Equals("ПР_Ось_Коридор", StringComparison.OrdinalIgnoreCase)));
            if (preferred != null) return preferred.Points.ToList();

            var road = project.CadEntities
                .Where(e => e.Points.Count >= 2 &&
                            (e.NetworkType == "Автомобильная дорога" ||
                             e.LayerName.Contains("ось", StringComparison.OrdinalIgnoreCase) ||
                             e.LayerName.Contains("дорог", StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(e => e.Points.Count)
                .FirstOrDefault();
            return road?.Points.ToList() ?? new List<(double X, double Y)>();
        }

        private static bool TryProjectOnAxis(
            double x, double y,
            IReadOnlyList<(double X, double Y)> axis,
            IReadOnlyList<double> cumDist,
            out double chainageM,
            out double signedOffsetM)
        {
            chainageM = 0;
            signedOffsetM = 0;
            if (axis.Count < 2) return false;

            double bestDistSq = double.MaxValue;
            for (int i = 1; i < axis.Count; i++)
            {
                double ax = axis[i - 1].X, ay = axis[i - 1].Y;
                double bx = axis[i].X, by = axis[i].Y;
                double dx = bx - ax, dy = by - ay;
                double lenSq = dx * dx + dy * dy;
                if (lenSq < 1e-8) continue;

                double t = Math.Clamp(((x - ax) * dx + (y - ay) * dy) / lenSq, 0.0, 1.0);
                double px = ax + dx * t;
                double py = ay + dy * t;
                double dSq = (x - px) * (x - px) + (y - py) * (y - py);

                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    double segLen = Math.Sqrt(lenSq);
                    chainageM = cumDist[i - 1] + segLen * t;
                    // Векторное произведение: знак определяет слева (-) или справа (+) по ходу пикетажа
                    double cross = dx * (y - ay) - dy * (x - ax);
                    double dist = Math.Sqrt(dSq);
                    signedOffsetM = cross < 0 ? dist : -dist;
                }
            }
            return bestDistSq <= 250.0 * 250.0;
        }

        // =========================================================================
        // 1. БИНАРНЫЙ ПАРСЕР GOPRO GPMF ИЗ MP4 / .360 (ISO BMFF -> gpmd -> GPS5/GPS9)
        // =========================================================================

        public static GroundTrackRecord? ExtractGpmfTrackFromMp4(string mp4Path)
        {
            try
            {
                using var fs = new FileStream(mp4Path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (fs.Length < 1024) return null;
                var samples = new List<GpsTrackSample>();

                var moovBox = FindTopLevelBox(fs, 0, fs.Length, "moov");
                if (moovBox.HasValue)
                {
                    long pos = moovBox.Value.DataOffset;
                    long end = moovBox.Value.EndOffset;
                    while (pos + 8 <= end)
                    {
                        if (!TryReadBoxHeader(fs, pos, end, out string type, out long dataOffset, out long boxEnd))
                            break;
                        if (type == "trak")
                        {
                            var trackSamples = TryParseGpmdTrack(fs, dataOffset, boxEnd);
                            if (trackSamples.Count > 0)
                            {
                                samples.AddRange(trackSamples);
                                break;
                            }
                        }
                        pos = boxEnd;
                    }
                }

                // Резервный поиск одиночной точки в атоме ©xyz (если видео снято смартфоном/Insta360 без gpmd)
                if (samples.Count == 0)
                {
                    long[] offsets = { 0, Math.Max(0, fs.Length - 2_000_000) };
                    byte[] buf = new byte[(int)Math.Min(2_000_000, fs.Length)];
                    foreach (long off in offsets)
                    {
                        fs.Seek(off, SeekOrigin.Begin);
                        int read = fs.Read(buf, 0, buf.Length);
                        string ascii = Encoding.Latin1.GetString(buf, 0, read);
                        var m = Regex.Match(ascii, @"([+-]\d{2}\.\d{4,})([+-]\d{3}\.\d{4,})");
                        if (m.Success &&
                            double.TryParse(m.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double lat) &&
                            double.TryParse(m.Groups[2].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double lon) &&
                            Math.Abs(lat) > 1.0 && Math.Abs(lon) > 1.0)
                        {
                            samples.Add(new GpsTrackSample
                            {
                                TimestampUtc = File.GetLastWriteTimeUtc(mp4Path),
                                Lat = lat,
                                Lon = lon,
                                FixQuality = 2
                            });
                            break;
                        }
                    }
                }

                if (samples.Count == 0) return null;

                double durationSec = samples.Count > 1
                    ? Math.Max(samples[^1].VideoOffsetSec, (samples[^1].TimestampUtc - samples[0].TimestampUtc).TotalSeconds)
                    : 0;

                return new GroundTrackRecord
                {
                    SourceFilePath = mp4Path,
                    SourceFileName = Path.GetFileName(mp4Path),
                    DeviceKind = mp4Path.EndsWith(".insv", StringComparison.OrdinalIgnoreCase)
                        ? "Insta360 INSv (GPS telemetry)"
                        : mp4Path.EndsWith(".360", StringComparison.OrdinalIgnoreCase) ? "GoPro MAX (GPMF)" : "GoPro GPMF",
                    DurationSec = durationSec,
                    Samples = samples
                };
            }
            catch
            {
                return null;
            }
        }

        private static List<GpsTrackSample> TryParseGpmdTrack(FileStream fs, long trakStart, long trakEnd)
        {
            var result = new List<GpsTrackSample>();
            var mdia = FindChildBox(fs, trakStart, trakEnd, "mdia");
            if (!mdia.HasValue) return result;

            var hdlr = FindChildBox(fs, mdia.Value.DataOffset, mdia.Value.EndOffset, "hdlr");
            if (!hdlr.HasValue) return result;

            // Проверяем handler_type == "meta" (или наличие gpmd в stsd)
            fs.Seek(hdlr.Value.DataOffset + 8, SeekOrigin.Begin);
            byte[] hType = new byte[4];
            if (fs.Read(hType, 0, 4) != 4) return result;
            string handler = Encoding.ASCII.GetString(hType);

            var minf = FindChildBox(fs, mdia.Value.DataOffset, mdia.Value.EndOffset, "minf");
            if (!minf.HasValue) return result;
            var stbl = FindChildBox(fs, minf.Value.DataOffset, minf.Value.EndOffset, "stbl");
            if (!stbl.HasValue) return result;
            var stsd = FindChildBox(fs, stbl.Value.DataOffset, stbl.Value.EndOffset, "stsd");

            bool isGpmd = handler == "meta";
            if (!isGpmd && stsd.HasValue)
            {
                int len = (int)Math.Min(128, stsd.Value.EndOffset - stsd.Value.DataOffset);
                byte[] b = new byte[len];
                fs.Seek(stsd.Value.DataOffset, SeekOrigin.Begin);
                int r = fs.Read(b, 0, len);
                isGpmd = Encoding.ASCII.GetString(b, 0, r).Contains("gpmd", StringComparison.Ordinal);
            }
            if (!isGpmd) return result;

            // Читаем размеры сэмплов (stsz) и смещения чанков (stco / co64) + карту сэмпл->чанк (stsc)
            var sampleSizes = ReadStsz(fs, stbl.Value.DataOffset, stbl.Value.EndOffset);
            var chunkOffsets = ReadChunkOffsets(fs, stbl.Value.DataOffset, stbl.Value.EndOffset);
            var stscEntries = ReadStsc(fs, stbl.Value.DataOffset, stbl.Value.EndOffset);
            double timescale = ReadMdhdTimescale(fs, mdia.Value.DataOffset, mdia.Value.EndOffset);
            var sttsEntries = ReadStts(fs, stbl.Value.DataOffset, stbl.Value.EndOffset);

            if (sampleSizes.Count == 0 || chunkOffsets.Count == 0) return result;

            var sampleOffsets = BuildSampleOffsets(sampleSizes, chunkOffsets, stscEntries);
            DateTime fallbackStartUtc = File.GetLastWriteTimeUtc(fs.Name);
            double currentSec = 0;
            int sttsIdx = 0;
            int sttsRem = sttsEntries.Count > 0 ? sttsEntries[0].Count : 0;

            for (int i = 0; i < sampleOffsets.Count && i < sampleSizes.Count; i++)
            {
                int sz = sampleSizes[i];
                double sampleDurSec = 1.0;
                if (sttsEntries.Count > 0 && sttsIdx < sttsEntries.Count)
                {
                    sampleDurSec = sttsEntries[sttsIdx].Delta / Math.Max(1.0, timescale);
                    sttsRem--;
                    if (sttsRem <= 0)
                    {
                        sttsIdx++;
                        if (sttsIdx < sttsEntries.Count) sttsRem = sttsEntries[sttsIdx].Count;
                    }
                }

                if (sz > 16 && sz <= 512 * 1024)
                {
                    byte[] payload = new byte[sz];
                    fs.Seek(sampleOffsets[i], SeekOrigin.Begin);
                    if (fs.Read(payload, 0, sz) == sz)
                    {
                        ParseGpmfPayload(payload, currentSec, sampleDurSec, fallbackStartUtc, result);
                    }
                }
                currentSec += sampleDurSec;
            }

            return result;
        }

        private static void ParseGpmfPayload(
            byte[] buf,
            double packetStartSec,
            double packetDurSec,
            DateTime fallbackStartUtc,
            List<GpsTrackSample> outSamples)
        {
            int pos = 0;
            int[] scales = { 10_000_000, 10_000_000, 1000, 1000, 100 };
            int fixQuality = 3;
            double dop = 1.5;

            DateTime packetUtc = fallbackStartUtc.AddSeconds(packetStartSec);

            while (pos + 8 <= buf.Length)
            {
                string fourCc = Encoding.ASCII.GetString(buf, pos, 4);
                byte typeChar = buf[pos + 4];
                int structSize = buf[pos + 5];
                int repeat = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(pos + 6, 2));
                int dataBytes = structSize * repeat;
                int paddedBytes = (dataBytes + 3) & ~3;
                int dataStart = pos + 8;
                if (dataStart + dataBytes > buf.Length) break;

                // Контейнерные теги (type == 0): DEVC, STRM — спускаемся внутрь
                if (typeChar == 0)
                {
                    pos = dataStart;
                    continue;
                }

                switch (fourCc)
                {
                    case "GPSF":
                        if (typeChar == 'L' && dataBytes >= 4)
                            fixQuality = (int)BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(dataStart, 4));
                        break;
                    case "GPSP":
                        if (typeChar == 'S' && dataBytes >= 2)
                            dop = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(dataStart, 2)) / 100.0;
                        break;
                    case "GPSU":
                        if (typeChar == 'U' && dataBytes >= 16)
                        {
                            string utcStr = Encoding.ASCII.GetString(buf, dataStart, Math.Min(16, dataBytes));
                            if (DateTime.TryParseExact(utcStr, "yyMMddHHmmss.fff", CultureInfo.InvariantCulture,
                                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedUtc))
                            {
                                packetUtc = parsedUtc;
                            }
                        }
                        break;
                    case "SCAL":
                        if (typeChar == 'l' && repeat >= 1 && structSize == 4)
                        {
                            var sc = new int[repeat];
                            for (int k = 0; k < repeat; k++)
                            {
                                int v = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(dataStart + k * 4, 4));
                                sc[k] = v == 0 ? 1 : v;
                            }
                            scales = sc;
                        }
                        else if (typeChar == 's' && repeat >= 1 && structSize == 2)
                        {
                            var sc = new int[repeat];
                            for (int k = 0; k < repeat; k++)
                            {
                                short v = BinaryPrimitives.ReadInt16BigEndian(buf.AsSpan(dataStart + k * 2, 2));
                                sc[k] = v == 0 ? 1 : v;
                            }
                            scales = sc;
                        }
                        break;
                    case "GPS5":
                        // Структура GPS5: 5 x int32 (Lat, Lon, Alt, Speed2D, Speed3D)
                        if (typeChar == 'l' && structSize >= 20 && fixQuality >= 2 && dop <= 12.0)
                        {
                            double sLat = scales.Length > 0 ? scales[0] : 10_000_000.0;
                            double sLon = scales.Length > 1 ? scales[1] : 10_000_000.0;
                            double sAlt = scales.Length > 2 ? scales[2] : 1000.0;
                            double sSpd = scales.Length > 3 ? scales[3] : 1000.0;

                            // Берём до ~5 точек в секунду (прореживаем 10/18 Гц, чтобы трек не раздувался)
                            int step = Math.Max(1, repeat / 5);
                            for (int r = 0; r < repeat; r += step)
                            {
                                int off = dataStart + r * structSize;
                                double lat = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(off, 4)) / sLat;
                                double lon = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(off + 4, 4)) / sLon;
                                double alt = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(off + 8, 4)) / sAlt;
                                double spd = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(off + 12, 4)) / sSpd;

                                if (lat is < -85 or > 85 || lon is < -180 or > 180 || (Math.Abs(lat) < 0.1 && Math.Abs(lon) < 0.1))
                                    continue;

                                double frac = repeat > 1 ? (double)r / repeat : 0.0;
                                outSamples.Add(new GpsTrackSample
                                {
                                    TimestampUtc = packetUtc.AddSeconds(frac * packetDurSec),
                                    VideoOffsetSec = packetStartSec + frac * packetDurSec,
                                    Lat = lat,
                                    Lon = lon,
                                    AltitudeM = alt,
                                    SpeedMps = Math.Max(0, spd),
                                    FixQuality = fixQuality,
                                    Dop = dop
                                });
                            }
                        }
                        break;
                    case "GPS9":
                        // GoPro Hero 11/12/13: 9 x int32 (Lat, Lon, Alt, Speed2D, Speed3D, DaysSince2000, SecsSinceMidnight, DOP, Fix)
                        if (typeChar == '?' && structSize >= 32)
                        {
                            double sLat = scales.Length > 0 ? scales[0] : 10_000_000.0;
                            double sLon = scales.Length > 1 ? scales[1] : 10_000_000.0;
                            double sAlt = scales.Length > 2 ? scales[2] : 1000.0;
                            double sSpd = scales.Length > 3 ? scales[3] : 1000.0;
                            double sSec = scales.Length > 6 ? scales[6] : 1000.0;
                            double sDop = scales.Length > 7 ? scales[7] : 100.0;

                            int step = Math.Max(1, repeat / 5);
                            for (int r = 0; r < repeat; r += step)
                            {
                                int off = dataStart + r * structSize;
                                double lat = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(off, 4)) / sLat;
                                double lon = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(off + 4, 4)) / sLon;
                                double alt = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(off + 8, 4)) / sAlt;
                                double spd = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(off + 12, 4)) / sSpd;
                                int days2000 = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(off + 20, 4));
                                double secDay = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(off + 24, 4)) / sSec;
                                double recDop = structSize >= 32 ? BinaryPrimitives.ReadInt16BigEndian(buf.AsSpan(off + 28, 2)) / sDop : 1.5;
                                int recFix = structSize >= 32 ? BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(off + 30, 2)) : 3;

                                if (recFix < 2 || recDop > 12.0) continue;
                                if (lat is < -85 or > 85 || lon is < -180 or > 180 || (Math.Abs(lat) < 0.1 && Math.Abs(lon) < 0.1))
                                    continue;

                                DateTime ts = new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                                    .AddDays(days2000)
                                    .AddSeconds(secDay);

                                double frac = repeat > 1 ? (double)r / repeat : 0.0;
                                outSamples.Add(new GpsTrackSample
                                {
                                    TimestampUtc = ts,
                                    VideoOffsetSec = packetStartSec + frac * packetDurSec,
                                    Lat = lat,
                                    Lon = lon,
                                    AltitudeM = alt,
                                    SpeedMps = Math.Max(0, spd),
                                    FixQuality = recFix,
                                    Dop = recDop
                                });
                            }
                        }
                        break;
                }

                pos = dataStart + paddedBytes;
            }
        }

        private static (long DataOffset, long EndOffset)? FindTopLevelBox(FileStream fs, long start, long end, string targetType)
            => FindChildBox(fs, start, end, targetType);

        private static (long DataOffset, long EndOffset)? FindChildBox(FileStream fs, long start, long end, string targetType)
        {
            long pos = start;
            while (pos + 8 <= end)
            {
                if (!TryReadBoxHeader(fs, pos, end, out string type, out long dataOffset, out long boxEnd))
                    return null;
                if (type == targetType)
                    return (dataOffset, boxEnd);
                pos = boxEnd;
            }
            return null;
        }

        private static bool TryReadBoxHeader(FileStream fs, long pos, long limit, out string type, out long dataOffset, out long boxEnd)
        {
            type = string.Empty;
            dataOffset = 0;
            boxEnd = 0;
            if (pos + 8 > limit) return false;

            fs.Seek(pos, SeekOrigin.Begin);
            byte[] hdr = new byte[8];
            if (fs.Read(hdr, 0, 8) != 8) return false;

            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(0, 4));
            type = Encoding.ASCII.GetString(hdr, 4, 4);
            long size = size32;
            int headerLen = 8;

            if (size32 == 1)
            {
                if (pos + 16 > limit) return false;
                byte[] ext = new byte[8];
                if (fs.Read(ext, 0, 8) != 8) return false;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(ext);
                headerLen = 16;
            }
            else if (size32 == 0)
            {
                size = limit - pos;
            }

            if (size < headerLen || pos + size > limit) return false;

            dataOffset = pos + headerLen;
            boxEnd = pos + size;
            return true;
        }

        private static List<int> ReadStsz(FileStream fs, long stblStart, long stblEnd)
        {
            var res = new List<int>();
            var box = FindChildBox(fs, stblStart, stblEnd, "stsz");
            if (!box.HasValue || box.Value.EndOffset - box.Value.DataOffset < 12) return res;

            fs.Seek(box.Value.DataOffset + 4, SeekOrigin.Begin);
            byte[] hdr = new byte[8];
            if (fs.Read(hdr, 0, 8) != 8) return res;
            uint sampleSize = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(0, 4));
            uint count = BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(4, 4));
            if (count == 0 || count > 500_000) return res;

            if (sampleSize > 0)
            {
                for (int i = 0; i < count; i++) res.Add((int)sampleSize);
                return res;
            }

            int bytes = (int)Math.Min(count * 4, box.Value.EndOffset - box.Value.DataOffset - 12);
            byte[] raw = new byte[bytes];
            if (fs.Read(raw, 0, bytes) != bytes) return res;
            for (int i = 0; i + 4 <= bytes; i += 4)
                res.Add((int)BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(i, 4)));
            return res;
        }

        private static List<long> ReadChunkOffsets(FileStream fs, long stblStart, long stblEnd)
        {
            var res = new List<long>();
            var stco = FindChildBox(fs, stblStart, stblEnd, "stco");
            if (stco.HasValue && stco.Value.EndOffset - stco.Value.DataOffset >= 8)
            {
                fs.Seek(stco.Value.DataOffset + 4, SeekOrigin.Begin);
                byte[] hdr = new byte[4];
                if (fs.Read(hdr, 0, 4) != 4) return res;
                uint count = BinaryPrimitives.ReadUInt32BigEndian(hdr);
                int bytes = (int)Math.Min(count * 4, stco.Value.EndOffset - stco.Value.DataOffset - 8);
                byte[] raw = new byte[bytes];
                if (fs.Read(raw, 0, bytes) != bytes) return res;
                for (int i = 0; i + 4 <= bytes; i += 4)
                    res.Add(BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(i, 4)));
                return res;
            }

            var co64 = FindChildBox(fs, stblStart, stblEnd, "co64");
            if (co64.HasValue && co64.Value.EndOffset - co64.Value.DataOffset >= 8)
            {
                fs.Seek(co64.Value.DataOffset + 4, SeekOrigin.Begin);
                byte[] hdr = new byte[4];
                if (fs.Read(hdr, 0, 4) != 4) return res;
                uint count = BinaryPrimitives.ReadUInt32BigEndian(hdr);
                int bytes = (int)Math.Min(count * 8, co64.Value.EndOffset - co64.Value.DataOffset - 8);
                byte[] raw = new byte[bytes];
                if (fs.Read(raw, 0, bytes) != bytes) return res;
                for (int i = 0; i + 8 <= bytes; i += 8)
                    res.Add((long)BinaryPrimitives.ReadUInt64BigEndian(raw.AsSpan(i, 8)));
            }
            return res;
        }

        private static List<(int FirstChunk, int SamplesPerChunk)> ReadStsc(FileStream fs, long stblStart, long stblEnd)
        {
            var res = new List<(int, int)>();
            var box = FindChildBox(fs, stblStart, stblEnd, "stsc");
            if (!box.HasValue || box.Value.EndOffset - box.Value.DataOffset < 8) return res;

            fs.Seek(box.Value.DataOffset + 4, SeekOrigin.Begin);
            byte[] hdr = new byte[4];
            if (fs.Read(hdr, 0, 4) != 4) return res;
            uint count = BinaryPrimitives.ReadUInt32BigEndian(hdr);
            int bytes = (int)Math.Min(count * 12, box.Value.EndOffset - box.Value.DataOffset - 8);
            byte[] raw = new byte[bytes];
            if (fs.Read(raw, 0, bytes) != bytes) return res;
            for (int i = 0; i + 12 <= bytes; i += 12)
            {
                int fc = (int)BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(i, 4));
                int spc = (int)BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(i + 4, 4));
                res.Add((fc, spc));
            }
            return res;
        }

        private static double ReadMdhdTimescale(FileStream fs, long mdiaStart, long mdiaEnd)
        {
            var box = FindChildBox(fs, mdiaStart, mdiaEnd, "mdhd");
            if (!box.HasValue || box.Value.EndOffset - box.Value.DataOffset < 20) return 1000.0;

            fs.Seek(box.Value.DataOffset, SeekOrigin.Begin);
            byte[] raw = new byte[24];
            if (fs.Read(raw, 0, 24) < 20) return 1000.0;
            byte version = raw[0];
            uint ts = version == 1
                ? BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(20, 4))
                : BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(12, 4));
            return ts > 0 ? ts : 1000.0;
        }

        private static List<(int Count, int Delta)> ReadStts(FileStream fs, long stblStart, long stblEnd)
        {
            var res = new List<(int, int)>();
            var box = FindChildBox(fs, stblStart, stblEnd, "stts");
            if (!box.HasValue || box.Value.EndOffset - box.Value.DataOffset < 8) return res;

            fs.Seek(box.Value.DataOffset + 4, SeekOrigin.Begin);
            byte[] hdr = new byte[4];
            if (fs.Read(hdr, 0, 4) != 4) return res;
            uint count = BinaryPrimitives.ReadUInt32BigEndian(hdr);
            int bytes = (int)Math.Min(count * 8, box.Value.EndOffset - box.Value.DataOffset - 8);
            byte[] raw = new byte[bytes];
            if (fs.Read(raw, 0, bytes) != bytes) return res;
            for (int i = 0; i + 8 <= bytes; i += 8)
            {
                int c = (int)BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(i, 4));
                int d = (int)BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(i + 4, 4));
                res.Add((c, d));
            }
            return res;
        }

        private static List<long> BuildSampleOffsets(
            List<int> sampleSizes,
            List<long> chunkOffsets,
            List<(int FirstChunk, int SamplesPerChunk)> stsc)
        {
            var offsets = new List<long>(sampleSizes.Count);
            int sampleIdx = 0;

            for (int chunkIdx = 0; chunkIdx < chunkOffsets.Count && sampleIdx < sampleSizes.Count; chunkIdx++)
            {
                int chunkNum1Based = chunkIdx + 1;
                int samplesInChunk = 1;
                for (int e = 0; e < stsc.Count; e++)
                {
                    if (stsc[e].FirstChunk <= chunkNum1Based)
                        samplesInChunk = Math.Max(1, stsc[e].SamplesPerChunk);
                    else
                        break;
                }

                long curOffset = chunkOffsets[chunkIdx];
                for (int s = 0; s < samplesInChunk && sampleIdx < sampleSizes.Count; s++)
                {
                    offsets.Add(curOffset);
                    curOffset += sampleSizes[sampleIdx];
                    sampleIdx++;
                }
            }
            return offsets;
        }

        // =========================================================================
        // 2. ПАРСЕР ПАНОРАМ 360° (INSTA360 / EXIF / XMP GPano) + GPX / CSV ТРЕКИ
        // =========================================================================

        public static GroundPanoramaFrame? ReadPanoramaOrPhotoMetadata(string imagePath, IReadOnlyList<GroundTrackRecord> externalTracks)
        {
            try
            {
                using var fs = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                byte[] head = new byte[Math.Min(524288, fs.Length)];
                int read = fs.Read(head, 0, head.Length);
                if (read < 64) return null;

                string headLatin = Encoding.Latin1.GetString(head, 0, read);
                double lat = 0, lon = 0, alt = 0, heading = 0, pitch = 0, roll = 0;
                string cameraModel = string.Empty;
                DateTime capturedUtc = File.GetLastWriteTimeUtc(imagePath);

                // EXIF APP1
                for (int i = 0; i < read - 12; i++)
                {
                    if (head[i] == 0xFF && head[i + 1] == 0xE1 &&
                        head[i + 4] == 'E' && head[i + 5] == 'x' && head[i + 6] == 'i' && head[i + 7] == 'f')
                    {
                        int tiffStart = i + 10;
                        bool le = head[tiffStart] == 'I' && head[tiffStart + 1] == 'I';
                        ParseExifFull(head, read, tiffStart, le, out lat, out lon, out alt, out heading, out cameraModel, out var exifDt);
                        if (exifDt.HasValue) capturedUtc = exifDt.Value;
                        break;
                    }
                }

                // XMP (GPano / Insta360 / DJI)
                string fName = Path.GetFileName(imagePath);
                // Только явный GPano/XMP подтверждает сферическую проекцию.
                // .insp — исходная dual-fisheye-развёртка, а имя "360" само по себе не подтверждает сферу.
                bool isInspSource = imagePath.EndsWith(".insp", StringComparison.OrdinalIgnoreCase);
                bool isEquirect = headLatin.Contains("equirectangular", StringComparison.OrdinalIgnoreCase);

                var mHead = Regex.Match(headLatin, @"GPano:PoseHeadingDegrees\s*[=>""]+\s*([+-]?\d+(?:\.\d+)?)", RegexOptions.IgnoreCase);
                if (mHead.Success && double.TryParse(mHead.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double xHead))
                    heading = xHead;

                var mPitch = Regex.Match(headLatin, @"GPano:PosePitchDegrees\s*[=>""]+\s*([+-]?\d+(?:\.\d+)?)", RegexOptions.IgnoreCase);
                if (mPitch.Success && double.TryParse(mPitch.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double xPitch))
                    pitch = xPitch;

                var mRoll = Regex.Match(headLatin, @"GPano:PoseRollDegrees\s*[=>""]+\s*([+-]?\d+(?:\.\d+)?)", RegexOptions.IgnoreCase);
                if (mRoll.Success && double.TryParse(mRoll.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double xRoll))
                    roll = xRoll;

                if (string.IsNullOrWhiteSpace(cameraModel) && headLatin.Contains("Insta360", StringComparison.OrdinalIgnoreCase))
                    cameraModel = "Insta360";

                // Если в EXIF нет GPS — пробуем извлечь время из имени файла Insta360 (IMG_YYYYMMDD_HHMMSS_...) и интерполировать по GPX/CSV
                if (Math.Abs(lat) < 0.1 || Math.Abs(lon) < 0.1)
                {
                    var mNameDt = Regex.Match(Path.GetFileNameWithoutExtension(imagePath), @"(20\d{2})(\d{2})(\d{2})_(\d{2})(\d{2})(\d{2})");
                    if (mNameDt.Success &&
                        int.TryParse(mNameDt.Groups[1].Value, out int y) &&
                        int.TryParse(mNameDt.Groups[2].Value, out int mo) &&
                        int.TryParse(mNameDt.Groups[3].Value, out int d) &&
                        int.TryParse(mNameDt.Groups[4].Value, out int hh) &&
                        int.TryParse(mNameDt.Groups[5].Value, out int mm) &&
                        int.TryParse(mNameDt.Groups[6].Value, out int ss))
                    {
                        // Локальное время съёмки Владивостока UTC+10. Не используем часовой пояс ПК:
                        // portable-сборка может запускаться на компьютере в другом регионе.
                        var localDt = new DateTime(y, mo, d, hh, mm, ss, DateTimeKind.Unspecified);
                        capturedUtc = DateTime.SpecifyKind(localDt.AddHours(-10), DateTimeKind.Utc);
                    }

                    if (TryInterpolatePositionFromTracks(capturedUtc, externalTracks, out var interp))
                    {
                        lat = interp.Lat;
                        lon = interp.Lon;
                        alt = interp.Alt;
                        if (heading == 0) heading = interp.Heading;
                    }
                }

                // Проверка пропорций 2:1 по заголовку JPEG/CODEC, если XMP обрезан
                if (!isEquirect && !isInspSource)
                {
                    fs.Seek(0, SeekOrigin.Begin);
                    using var codec = SKCodec.Create(fs);
                    if (codec != null && codec.Info.Width >= 2000 && codec.Info.Height >= 1000)
                    {
                        double ratio = (double)codec.Info.Width / codec.Info.Height;
                        if (ratio >= 1.96 && ratio <= 2.04) isEquirect = true;
                    }
                }

                bool hasCoordinates = Math.Abs(lat) >= 0.1 && Math.Abs(lon) >= 0.1;
                var msk = hasCoordinates ? GeoAndRasterEngine.Wgs84ToMsk25(lat, lon) : (CadX: 0.0, CadY: 0.0);
                return new GroundPanoramaFrame
                {
                    FilePath = imagePath,
                    FileName = Path.GetFileName(imagePath),
                    CameraModel = string.IsNullOrWhiteSpace(cameraModel) ? (isEquirect ? "Панорама 360°" : "GoPro / Наземное фото") : cameraModel,
                    IsEquirectangular360 = isEquirect,
                    HasCoordinates = hasCoordinates,
                    CapturedAtUtc = capturedUtc,
                    Lat = lat,
                    Lon = lon,
                    AltitudeM = alt,
                    MskE = msk.CadX,
                    MskN = msk.CadY,
                    StationText = hasCoordinates ? "ПК не привязан" : "Нет GPS/трека; требуется ручная привязка",
                    PoseHeadingDeg = heading,
                    PosePitchDeg = pitch,
                    PoseRollDeg = roll
                };
            }
            catch
            {
                return null;
            }
        }

        private static bool TryInterpolatePositionFromTracks(
            DateTime targetUtc,
            IReadOnlyList<GroundTrackRecord> tracks,
            out (double Lat, double Lon, double Alt, double Heading) result)
        {
            result = (0, 0, 0, 0);

            // Never interpolate between different files/sessions: their time ranges can overlap
            // while their routes are geographically unrelated.
            const double maxBracketSeconds = 30.0;
            const double maxNearestSeconds = 5.0;
            double bestTimeDistance = double.MaxValue;
            (double Lat, double Lon, double Alt, double Heading) best = default;
            bool found = false;

            foreach (var track in tracks)
            {
                if (track?.Samples == null || track.Samples.Count == 0) continue;
                GpsTrackSample? before = null;
                GpsTrackSample? after = null;

                foreach (var sample in track.Samples)
                {
                    if (sample == null ||
                        !double.IsFinite(sample.Lat) || !double.IsFinite(sample.Lon) ||
                        Math.Abs(sample.Lat) < 0.1 || Math.Abs(sample.Lon) < 0.1)
                        continue;

                    if (sample.TimestampUtc <= targetUtc)
                    {
                        if (before == null || sample.TimestampUtc > before.TimestampUtc)
                            before = sample;
                    }
                    else if (after == null || sample.TimestampUtc < after.TimestampUtc)
                    {
                        after = sample;
                    }
                }

                if (before != null && after != null)
                {
                    double span = (after.TimestampUtc - before.TimestampUtc).TotalSeconds;
                    if (span > 0 && span <= maxBracketSeconds)
                    {
                        double t = Math.Clamp((targetUtc - before.TimestampUtc).TotalSeconds / span, 0.0, 1.0);
                        double distance = Math.Min(
                            Math.Abs((targetUtc - before.TimestampUtc).TotalSeconds),
                            Math.Abs((after.TimestampUtc - targetUtc).TotalSeconds));
                        if (distance < bestTimeDistance)
                        {
                            bestTimeDistance = distance;
                            best = (
                                before.Lat + (after.Lat - before.Lat) * t,
                                before.Lon + (after.Lon - before.Lon) * t,
                                before.AltitudeM + (after.AltitudeM - before.AltitudeM) * t,
                                before.HeadingDeg
                            );
                            found = true;
                        }
                        continue;
                    }
                }

                // If a track does not bracket the frame closely enough, allow only a very
                // nearby sample from that same track; do not carry a stale GPS position forward.
                var nearest = before == null ? after : after == null ? before :
                    Math.Abs((before.TimestampUtc - targetUtc).TotalSeconds) <=
                    Math.Abs((after.TimestampUtc - targetUtc).TotalSeconds) ? before : after;
                if (nearest == null) continue;
                double nearestDistance = Math.Abs((nearest.TimestampUtc - targetUtc).TotalSeconds);
                if (nearestDistance <= maxNearestSeconds && nearestDistance < bestTimeDistance)
                {
                    bestTimeDistance = nearestDistance;
                    best = (nearest.Lat, nearest.Lon, nearest.AltitudeM, nearest.HeadingDeg);
                    found = true;
                }
            }

            if (!found) return false;
            result = best;
            return true;
        }

        public static GroundTrackRecord? ParseGpxTrack(string gpxPath)
        {
            try
            {
                var doc = XDocument.Load(gpxPath);
                var samples = new List<GpsTrackSample>();
                foreach (var pt in doc.Descendants().Where(e => e.Name.LocalName is "trkpt" or "rtept" or "wpt"))
                {
                    var latAttr = pt.Attribute("lat")?.Value;
                    var lonAttr = pt.Attribute("lon")?.Value;
                    if (!double.TryParse(latAttr, NumberStyles.Any, CultureInfo.InvariantCulture, out double lat) ||
                        !double.TryParse(lonAttr, NumberStyles.Any, CultureInfo.InvariantCulture, out double lon))
                        continue;

                    double alt = 0;
                    var eleEl = pt.Elements().FirstOrDefault(e => e.Name.LocalName == "ele");
                    if (eleEl != null)
                        double.TryParse(eleEl.Value, NumberStyles.Any, CultureInfo.InvariantCulture, out alt);

                    DateTime ts = File.GetLastWriteTimeUtc(gpxPath);
                    var timeEl = pt.Elements().FirstOrDefault(e => e.Name.LocalName == "time");
                    if (timeEl != null && DateTime.TryParse(timeEl.Value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var parsedTs))
                        ts = parsedTs;

                    samples.Add(new GpsTrackSample
                    {
                        TimestampUtc = ts,
                        Lat = lat,
                        Lon = lon,
                        AltitudeM = alt,
                        FixQuality = 3
                    });
                }

                if (samples.Count < 2) return null;
                return new GroundTrackRecord
                {
                    SourceFilePath = gpxPath,
                    SourceFileName = Path.GetFileName(gpxPath),
                    DeviceKind = "GPX Трек (Insta360 / GPS)",
                    DurationSec = Math.Max(0, (samples[^1].TimestampUtc - samples[0].TimestampUtc).TotalSeconds),
                    Samples = samples
                };
            }
            catch
            {
                return null;
            }
        }

        public static GroundTrackRecord? ParseCsvTrack(string csvPath)
        {
            try
            {
                var lines = File.ReadAllLines(csvPath, Encoding.UTF8);
                if (lines.Length < 2) return null;

                char sep = lines[0].Contains(';') ? ';' : ',';
                var headers = lines[0].Split(sep).Select(h => h.Trim().Trim('"').ToLowerInvariant()).ToArray();
                int latIdx = Array.FindIndex(headers, h => h.Contains("lat"));
                int lonIdx = Array.FindIndex(headers, h => h.Contains("lon") || h.Contains("lng"));
                int altIdx = Array.FindIndex(headers, h => h.Contains("alt") || h.Contains("ele") || h.Contains("height"));
                int timeIdx = Array.FindIndex(headers, h => h.Contains("time") || h.Contains("date") || h.Contains("utc"));
                if (latIdx < 0 || lonIdx < 0) return null;

                var samples = new List<GpsTrackSample>();
                DateTime baseTs = File.GetLastWriteTimeUtc(csvPath);

                for (int i = 1; i < lines.Length; i++)
                {
                    if (string.IsNullOrWhiteSpace(lines[i])) continue;
                    var cols = lines[i].Split(sep).Select(c => c.Trim().Trim('"')).ToArray();
                    if (cols.Length <= Math.Max(latIdx, lonIdx)) continue;
                    if (!double.TryParse(cols[latIdx].Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double lat) ||
                        !double.TryParse(cols[lonIdx].Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double lon))
                        continue;

                    double alt = 0;
                    if (altIdx >= 0 && altIdx < cols.Length)
                        double.TryParse(cols[altIdx].Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out alt);

                    DateTime ts = baseTs.AddSeconds(i);
                    if (timeIdx >= 0 && timeIdx < cols.Length &&
                        DateTime.TryParse(cols[timeIdx], CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var parsedTs))
                        ts = parsedTs;

                    samples.Add(new GpsTrackSample
                    {
                        TimestampUtc = ts,
                        Lat = lat,
                        Lon = lon,
                        AltitudeM = alt,
                        FixQuality = 3
                    });
                }

                if (samples.Count < 2) return null;
                return new GroundTrackRecord
                {
                    SourceFilePath = csvPath,
                    SourceFileName = Path.GetFileName(csvPath),
                    DeviceKind = "CSV Телеметрия",
                    DurationSec = Math.Max(0, (samples[^1].TimestampUtc - samples[0].TimestampUtc).TotalSeconds),
                    Samples = samples
                };
            }
            catch
            {
                return null;
            }
        }

        private static void ParseExifFull(
            byte[] buf, int len, int tiffStart, bool le,
            out double lat, out double lon, out double alt, out double heading,
            out string cameraModel, out DateTime? capturedUtc)
        {
            lat = 0; lon = 0; alt = 0; heading = 0;
            cameraModel = string.Empty;
            capturedUtc = null;

            ushort ReadU16(int off) => (off + 2 > len) ? (ushort)0 : (le ? (ushort)(buf[off] | (buf[off + 1] << 8)) : (ushort)((buf[off] << 8) | buf[off + 1]));
            uint ReadU32(int off) => (off + 4 > len) ? 0u : (le ? (uint)(buf[off] | (buf[off + 1] << 8) | (buf[off + 2] << 16) | (buf[off + 3] << 24)) : (uint)((buf[off] << 24) | (buf[off + 1] << 16) | (buf[off + 2] << 8) | buf[off + 3]));
            double ReadRat(int off) { uint n = ReadU32(off), d = ReadU32(off + 4); return d == 0 ? 0 : (double)n / d; }

            int ifd0 = tiffStart + (int)ReadU32(tiffStart + 4);
            int gpsIfd = 0;
            int exifIfd = 0;

            int count0 = ReadU16(ifd0);
            for (int i = 0; i < count0; i++)
            {
                int entry = ifd0 + 2 + i * 12;
                if (entry + 12 > len) break;
                ushort tag = ReadU16(entry);
                if (tag == 0x8825) gpsIfd = tiffStart + (int)ReadU32(entry + 8);
                else if (tag == 0x8769) exifIfd = tiffStart + (int)ReadU32(entry + 8);
                else if (tag == 0x0110) // Model
                {
                    int strOff = tiffStart + (int)ReadU32(entry + 8);
                    int strLen = Math.Min(48, (int)ReadU32(entry + 4));
                    if (strOff > 0 && strOff + strLen <= len)
                        cameraModel = Encoding.ASCII.GetString(buf, strOff, strLen).Trim('\0', ' ');
                }
            }

            if (exifIfd > tiffStart && exifIfd + 2 <= len)
            {
                int eCount = ReadU16(exifIfd);
                for (int i = 0; i < eCount; i++)
                {
                    int entry = exifIfd + 2 + i * 12;
                    if (entry + 12 > len) break;
                    ushort tag = ReadU16(entry);
                    if (tag == 0x9003) // DateTimeOriginal
                    {
                        int strOff = tiffStart + (int)ReadU32(entry + 8);
                        if (strOff > 0 && strOff + 19 <= len)
                        {
                            string dtStr = Encoding.ASCII.GetString(buf, strOff, 19);
                            if (DateTime.TryParseExact(dtStr, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var localDt))
                                capturedUtc = TimeZoneInfo.ConvertTimeToUtc(localDt, TimeZoneInfo.Local);
                        }
                    }
                }
            }

            if (gpsIfd <= tiffStart || gpsIfd + 2 > len) return;

            char latRef = 'N', lonRef = 'E';
            int gCount = ReadU16(gpsIfd);
            for (int i = 0; i < gCount; i++)
            {
                int entry = gpsIfd + 2 + i * 12;
                if (entry + 12 > len) break;
                ushort tag = ReadU16(entry);
                int valOff = tiffStart + (int)ReadU32(entry + 8);
                if (tag == 1) latRef = (char)buf[entry + 8];
                else if (tag == 2 && valOff + 24 <= len) lat = ReadRat(valOff) + ReadRat(valOff + 8) / 60.0 + ReadRat(valOff + 16) / 3600.0;
                else if (tag == 3) lonRef = (char)buf[entry + 8];
                else if (tag == 4 && valOff + 24 <= len) lon = ReadRat(valOff) + ReadRat(valOff + 8) / 60.0 + ReadRat(valOff + 16) / 3600.0;
                else if (tag == 6 && valOff + 8 <= len) alt = ReadRat(valOff);
                else if (tag == 17 && valOff + 8 <= len) heading = ReadRat(valOff);
            }
            if (latRef == 'S') lat = -lat;
            if (lonRef == 'W') lon = -lon;
        }

        // =========================================================================
        // 3. ОТРИСОВКА ТРЕКОВ, КОНУСОВ ОБЗОРА 360° И ДЕФЕКТОВ НА ПЛАНЕ / В 3D
        // =========================================================================

        public static void DrawGroundMediaOverlay(
            SKCanvas canvas,
            bool is3D,
            Func<double, double, double> sampleGroundZ,
            double baseElevationZ,
            Func<double, double, double, (float SX, float SY)> worldToScreen)
        {
            if (Tracks.Count == 0 && Panoramas.Count == 0 && Defects.Count == 0) return;

            var (shiftE, shiftN) = FieldMediaEngine.GpsOffsetMsk25;

            // 1. Треки GoPro / GPX
            using var trackPaint = new SKPaint
            {
                Color = new SKColor(249, 115, 22, 225),
                StrokeWidth = 3.0f,
                Style = SKPaintStyle.Stroke,
                IsAntialias = true
            };
            using var trackGlow = new SKPaint
            {
                Color = new SKColor(249, 115, 22, 65),
                StrokeWidth = 7.5f,
                Style = SKPaintStyle.Stroke,
                IsAntialias = true
            };
            foreach (var trk in Tracks.Where(t => ShowVideoGpsTracks && t.IsVisible && t.Samples.Count >= 2))
            {
                if (!FieldMediaEngine.IsMediaFolderEnabled(trk.SourceFilePath)) continue;
                using var path = new SKPath();
                int step = trk.Samples.Count > 1500 ? trk.Samples.Count / 1500 : 1;
                for (int i = 0; i < trk.Samples.Count; i += step)
                {
                    var s = trk.Samples[i];
                    double wx = s.MskE + shiftE;
                    double wy = s.MskN + shiftN;
                    double wz = is3D ? (sampleGroundZ(wx, wy) - baseElevationZ + 1.4) : 0.0;
                    var sp = worldToScreen(wx, wy, wz);
                    if (i == 0) path.MoveTo(sp.SX, sp.SY);
                    else path.LineTo(sp.SX, sp.SY);
                }
                canvas.DrawPath(path, trackGlow);
                canvas.DrawPath(path, trackPaint);
            }

            // 2. Панорамы 360° (изумрудные кольца с направлением взгляда)
            using var panoFill = new SKPaint { Color = new SKColor(16, 185, 129, 235), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var panoRing = new SKPaint { Color = SKColors.White, StrokeWidth = 1.6f, Style = SKPaintStyle.Stroke, IsAntialias = true };
            using var dirPaint = new SKPaint { Color = new SKColor(110, 231, 183, 220), StrokeWidth = 2.0f, Style = SKPaintStyle.Stroke, IsAntialias = true };
            int panoStep = Panoramas.Count > 500 ? Panoramas.Count / 500 : 1;
            for (int i = 0; i < Panoramas.Count; i += panoStep)
            {
                var p = Panoramas[i];
                if (!FieldMediaEngine.IsMediaFolderEnabled(p.FilePath)) continue;
                double wx = p.MskE + shiftE;
                double wy = p.MskN + shiftN;
                double wz = is3D ? (sampleGroundZ(wx, wy) - baseElevationZ + 1.8) : 0.0;
                var sp = worldToScreen(wx, wy, wz);
                if (p.IsEquirectangular360)
                {
                    canvas.DrawCircle(sp.SX, sp.SY, 6.2f, panoFill);
                    canvas.DrawCircle(sp.SX, sp.SY, 6.2f, panoRing);
                    double rad = p.PoseHeadingDeg * Math.PI / 180.0;
                    float dx = (float)(Math.Sin(rad) * 14.0);
                    float dy = (float)(-Math.Cos(rad) * 14.0);
                    canvas.DrawLine(sp.SX, sp.SY, sp.SX + dx, sp.SY + dy, dirPaint);
                }
            }

            // 3. Зафиксированные дефекты обследования
            using var defFill = new SKPaint { Color = new SKColor(239, 68, 68, 245), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var defRing = new SKPaint { Color = new SKColor(254, 240, 138), StrokeWidth = 1.8f, Style = SKPaintStyle.Stroke, IsAntialias = true };
            foreach (var d in Defects.Where(d => string.IsNullOrWhiteSpace(d.SourcePanoramaPath) ||
                                                       FieldMediaEngine.IsMediaFolderEnabled(d.SourcePanoramaPath)))
            {
                double wz = is3D ? (sampleGroundZ(d.MskE, d.MskN) - baseElevationZ + 1.2) : 0.0;
                var sp = worldToScreen(d.MskE, d.MskN, wz);
                canvas.DrawCircle(sp.SX, sp.SY, 7.0f, defFill);
                canvas.DrawCircle(sp.SX, sp.SY, 7.0f, defRing);
            }
        }

        public static GroundPanoramaFrame? HitTestPanoramaAtScreen(
            float sx, float sy,
            bool is3D,
            Func<double, double, double> sampleGroundZ,
            double baseElevationZ,
            Func<double, double, double, (float SX, float SY)> worldToScreen,
            double maxRadiusPx = 11.0)
        {
            var (shiftE, shiftN) = FieldMediaEngine.GpsOffsetMsk25;
            GroundPanoramaFrame? best = null;
            double bestDist = maxRadiusPx;

            // The background indexer may append panorama frames while the UI performs hit-testing.
            // Iterate a snapshot so a concurrent List<T> update cannot throw Collection was modified.
            var panoramaSnapshot = Panoramas.ToArray();
            foreach (var p in panoramaSnapshot)
            {
                if (!p.HasCoordinates || !FieldMediaEngine.IsMediaFolderEnabled(p.FilePath)) continue;
                double wx = p.MskE + shiftE;
                double wy = p.MskN + shiftN;
                double wz = is3D ? (sampleGroundZ(wx, wy) - baseElevationZ + 1.8) : 0.0;
                var sp = worldToScreen(wx, wy, wz);
                double d = Hypot(sx - sp.SX, sy - sp.SY);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = p;
                }
            }
            return best;
        }

        // =========================================================================
        // 4. ЭКСПОРТ ВЕДОМОСТИ ДЕФЕКТОВ ОБСЛЕДОВАНИЯ (EXCEL + WORD + СЛОЙ ЧЕРТЕЖА)
        // =========================================================================

        public static void SyncDefectsToProjectEntities(UnifiedProjectModel project)
        {
            project.CadEntities.RemoveAll(e => e.LayerName.Equals("ОБСЛ_Дефекты_360", StringComparison.OrdinalIgnoreCase));

            foreach (var d in Defects)
            {
                var ent = new CadPolylineEntity
                {
                    LayerName = "ОБСЛ_Дефекты_360",
                    NetworkType = $"Дефект №{d.Number}: {d.Category} ({d.StationText})",
                    WorkStatus = EngineeringWorkStatus.Existing,
                    IsUserEdited = true
                };
                ent.Points.Add((d.MskE, d.MskN));
                ent.PointZ.Add(d.AltitudeM);
                project.CadEntities.Add(ent);
            }
            project.RebuildLayerStatesFromEntities();
        }

        public static void ExportDefectsToExcel(string xlsxPath, string projectName)
        {
            using var wb = new XLWorkbook();
            var ws = wb.Worksheets.Add("Ведомость дефектов 360");

            ws.Cell(1, 1).Value = $"ВЕДОМОСТЬ ДЕФЕКТОВ НАЗЕМНОГО ОБСЛЕДОВАНИЯ (GoPro / Insta360) — {projectName}";
            ws.Cell(1, 1).Style.Font.Bold = true;
            ws.Cell(1, 1).Style.Font.FontSize = 13;

            string[] headers =
            {
                "№", "Пикетаж / Привязка", "Коорд. E (МСК-25)", "Коорд. N (МСК-25)",
                "Категория дефекта", "Критичность", "Описание дефекта",
                "Норматив (СП / ГОСТ)", "Азимут взгляда, °", "Панорама / Скриншот"
            };
            for (int c = 0; c < headers.Length; c++)
            {
                var cell = ws.Cell(3, c + 1);
                cell.Value = headers[c];
                cell.Style.Font.Bold = true;
                cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#1E293B");
                cell.Style.Font.FontColor = XLColor.White;
            }

            int row = 4;
            foreach (var d in Defects)
            {
                ws.Cell(row, 1).Value = d.Number;
                ws.Cell(row, 2).Value = d.StationText;
                ws.Cell(row, 3).Value = Math.Round(d.MskE, 2);
                ws.Cell(row, 4).Value = Math.Round(d.MskN, 2);
                ws.Cell(row, 5).Value = d.Category;
                ws.Cell(row, 6).Value = d.Severity;
                ws.Cell(row, 7).Value = d.Description;
                ws.Cell(row, 8).Value = d.NormativeRef;
                ws.Cell(row, 9).Value = Math.Round(d.ViewYawDeg, 1);
                ws.Cell(row, 10).Value = string.IsNullOrEmpty(d.SnapshotImagePath)
                    ? Path.GetFileName(d.SourcePanoramaPath)
                    : Path.GetFileName(d.SnapshotImagePath);
                row++;
            }

            ws.Columns().AdjustToContents();
            wb.SaveAs(xlsxPath);
        }

        public static void ExportDefectsToDocx(string docxPath, string projectName)
        {
            using var doc = WordprocessingDocument.Create(docxPath, WordprocessingDocumentType.Document);
            var mainPart = doc.AddMainDocumentPart();
            mainPart.Document = new Document(new Body());
            var body = mainPart.Document.Body!;

            void AddPara(string text, bool bold = false, string sizeHalfPt = "22")
            {
                var p = new Paragraph();
                var r = new Run(new Text(text) { Space = SpaceProcessingModeValues.Preserve });
                var rp = new RunProperties(new FontSize { Val = sizeHalfPt });
                if (bold) rp.Append(new Bold());
                r.PrependChild(rp);
                p.Append(r);
                body.Append(p);
            }

            AddPara("ВЕДОМОСТЬ ДЕФЕКТОВ НАЗЕМНОГО ОБСЛЕДОВАНИЯ (GoPro / Insta360 360°)", true, "28");
            AddPara($"Объект: {projectName} | Дата формирования: {DateTime.Now:dd.MM.yyyy HH:mm} | Зафиксировано дефектов: {Defects.Count}", false, "20");
            AddPara(string.Empty);

            var table = new Table(
                new TableProperties(
                    new TableBorders(
                        new TopBorder { Val = BorderValues.Single, Size = 6 },
                        new BottomBorder { Val = BorderValues.Single, Size = 6 },
                        new LeftBorder { Val = BorderValues.Single, Size = 6 },
                        new RightBorder { Val = BorderValues.Single, Size = 6 },
                        new InsideHorizontalBorder { Val = BorderValues.Single, Size = 4 },
                        new InsideVerticalBorder { Val = BorderValues.Single, Size = 4 }
                    )));

            TableRow MakeRow(string[] cells, bool isHeader = false)
            {
                var tr = new TableRow();
                foreach (var val in cells)
                {
                    var tc = new TableCell(new Paragraph(new Run(
                        new RunProperties(new FontSize { Val = "18" }, isHeader ? new Bold() : new RunProperties()),
                        new Text(val ?? string.Empty) { Space = SpaceProcessingModeValues.Preserve })));
                    tr.Append(tc);
                }
                return tr;
            }

            table.Append(MakeRow(new[] { "№", "Пикет и координаты МСК-25", "Категория и критичность", "Описание дефекта и норматив", "Источник / Снимок" }, true));

            foreach (var d in Defects)
            {
                table.Append(MakeRow(new[]
                {
                    d.Number.ToString(),
                    $"{d.StationText}\nE={d.MskE:F2}; N={d.MskN:F2}",
                    $"{d.Category}\n[{d.Severity}]",
                    $"{d.Description}\nОснование: {d.NormativeRef}",
                    Path.GetFileName(string.IsNullOrEmpty(d.SnapshotImagePath) ? d.SourcePanoramaPath : d.SnapshotImagePath)
                }));
            }

            body.Append(table);
            mainPart.Document.Save();
        }

        // =========================================================================
        // 5. ИНТЕРАКТИВНЫЙ СФЕРИЧЕСКИЙ ПРОСМОТРЩИК 360° + ФИКСАЦИЯ ДЕФЕКТОВ
        // =========================================================================

        /// <summary>Просмотрщик для произвольного набора кадров (полевая фотофиксация, БПЛА).</summary>
        public static void OpenViewerWindow(Window owner, UnifiedProjectModel project, IReadOnlyList<GroundPanoramaFrame> frames,
            GroundPanoramaFrame? initialFrame, Action? onDataChanged = null)
        {
            if (frames == null || frames.Count == 0) return;

            var win = new Panorama360ViewerWindow(project, initialFrame ?? frames[0], onDataChanged, frames) { Owner = owner };
            win.Show();
        }

        public static void OpenViewerWindow(Window owner, UnifiedProjectModel project, GroundPanoramaFrame? initialFrame = null, Action? onDataChanged = null)
        {
            if (Panoramas.Count == 0 && Tracks.Count == 0)
            {
                MessageBox.Show(
                    "Сначала загрузите файлы наземной съёмки (GoPro MP4/JPG, Insta360 360°, GPX/CSV).",
                    "Наземная съёмка и панорамы 360°");
                return;
            }

            var win = new Panorama360ViewerWindow(project, initialFrame, onDataChanged) { Owner = owner };
            win.Show();
        }
    }

    /// <summary>
    /// Окно сферического просмотрщика 360° (эквиректангулярная развёртка) с управлением мышью,
    /// навигацией по пикетам маршрута и фиксацией дефектов в ведомость обследования.
    /// </summary>
    internal sealed class Panorama360ViewerWindow : Window
    {
        private readonly UnifiedProjectModel _project;
        private readonly Action? _onDataChanged;
        private readonly SKElement _panoCanvas;
        private readonly ListBox _lstFrames;
        private readonly DataGrid _gridDefects;
        private readonly TextBlock _txtHud;
        private readonly TextBlock _txtCornerDateStamp;
        private readonly ComboBox _cmbCategory;
        private readonly ComboBox _cmbSeverity;
        private readonly TextBox _txtDescription;
        private readonly TextBox _txtNorm;
        private GroundPanoramaFrame? _currentFrame;
        private SKBitmap? _equirectBmp;
        private string _loadedBmpPath = string.Empty;
        private double _yawDeg;
        private double _pitchDeg;
        private double _fovDeg = 78.0;
        private bool _isDragging;
        private Point _lastPos;

        // ---- Встроенный видеоплеер (mp4/mov/avi/mkv/webm/360/lrv) ----
        private static readonly string[] SupportedVideoExts =
            { ".mp4", ".mov", ".avi", ".mkv", ".webm", ".360", ".lrv", ".mts", ".m2ts" };

        private readonly MediaElement _videoPlayer;
        private readonly Grid _videoContainer;
        private readonly Slider _videoTimeline;
        private readonly TextBlock _txtVideoTime;
        private readonly System.Windows.Threading.DispatcherTimer _videoTimer;
        private readonly System.Windows.Controls.Image _imgView;
        private double _flatZoom = 1.0;
        private double _flatPanX;
        private double _flatPanY;
        private System.Windows.Point _flatDragStart;
        private bool _isFlatPanning;
        private bool _isVideoScrubbing;
        private bool _isVideoPlaying;

        private static bool IsVideoFrame(GroundPanoramaFrame frame)
        {
            string target = !string.IsNullOrEmpty(frame.LinkedVideoPath) ? frame.LinkedVideoPath : frame.FilePath;
            string ext = Path.GetExtension(target ?? string.Empty).ToLowerInvariant();
            return SupportedVideoExts.Contains(ext);
        }

        public Panorama360ViewerWindow(UnifiedProjectModel project, GroundPanoramaFrame? initialFrame, Action? onDataChanged, IReadOnlyList<GroundPanoramaFrame>? framesOverride = null)
        {
            _project = project;
            _onDataChanged = onDataChanged;

            Title = "🌐 Наземная съёмка 360° (GoPro / Insta360) — привязка к МСК-25 и ведомость дефектов";
            Width = 1240;
            Height = 780;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(18, 22, 29));
            Foreground = Brushes.White;

            var root = new Grid { Margin = new Thickness(10) };
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(360) });

            // ЛЕВАЯ ПАНЕЛЬ: список кадров маршрута по пикетам
            var leftDock = new DockPanel { Margin = new Thickness(0, 0, 8, 0) };
            var lblFrames = new TextBlock
            {
                Text = $"Кадры маршрута ({GroundMediaEngine.Panoramas.Count})",
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.LightSkyBlue,
                Margin = new Thickness(0, 0, 0, 6)
            };
            DockPanel.SetDock(lblFrames, Dock.Top);
            leftDock.Children.Add(lblFrames);

            var navRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
            var btnPrev = new Button { Content = "◀ Пред.", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 6, 0) };
            var btnNext = new Button { Content = "След. ▶", Padding = new Thickness(10, 4, 10, 4) };
            navRow.Children.Add(btnPrev);
            navRow.Children.Add(btnNext);
            DockPanel.SetDock(navRow, Dock.Bottom);
            leftDock.Children.Add(navRow);

            _lstFrames = new ListBox
            {
                Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(26, 32, 44)),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(51, 65, 85))
            };
            // Снимок коллекции: во время заполнения списка фоновое сканирование может добавить/убрать кадры
            var framesList = (framesOverride ?? (IReadOnlyList<GroundPanoramaFrame>)GroundMediaEngine.Panoramas).ToList();
            foreach (var f in framesList)
            {
                string tag = f.IsEquirectangular360 ? "[360°]" : (!string.IsNullOrEmpty(f.LinkedVideoPath) ? "[MP4]" : "[JPG]");
                _lstFrames.Items.Add(new ListBoxItem { Content = $"{tag} {f.StationText}\n   {f.FileName}", Tag = f });
            }
            leftDock.Children.Add(_lstFrames);

            Grid.SetColumn(leftDock, 0);
            root.Children.Add(leftDock);

            // ЦЕНТРАЛЬНАЯ ПАНЕЛЬ: сферический рендер 360°
            var centerGrid = new Grid();
            centerGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            centerGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            _panoCanvas = new SKElement();
            _panoCanvas.PaintSurface += PanoCanvas_PaintSurface;
            _panoCanvas.MouseDown += PanoCanvas_MouseDown;
            _panoCanvas.MouseMove += PanoCanvas_MouseMove;
            _panoCanvas.MouseUp += PanoCanvas_MouseUp;
            _panoCanvas.MouseWheel += PanoCanvas_MouseWheel;
            Grid.SetRow(_panoCanvas, 0);
            centerGrid.Children.Add(_panoCanvas);

            // Плоские снимки (БПЛА/фотофиксация) — растровый просмотр с зумом и перетаскиванием
            _imgView = new System.Windows.Controls.Image
            {
                Stretch = Stretch.Uniform,
                Visibility = Visibility.Collapsed,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch
            };
            _imgView.MouseWheel += (_, we) =>
            {
                if (_currentFrame == null || _currentFrame.IsEquirectangular360) return;

                _flatZoom = Math.Clamp(_flatZoom * (we.Delta > 0 ? 1.25 : 0.8), 1.0, 12.0);
                if (_flatZoom <= 1.01) { _flatPanX = 0; _flatPanY = 0; }
                ApplyFlatImageTransform();
                we.Handled = true;
            };
            _imgView.MouseLeftButtonDown += (_, me) =>
            {
                if (_flatZoom <= 1.01) return;
                _isFlatPanning = true;
                _flatDragStart = me.GetPosition(_imgView);
                _imgView.CaptureMouse();
            };
            _imgView.MouseMove += (_, me) =>
            {
                if (!_isFlatPanning) return;

                var cur = me.GetPosition(_imgView);
                _flatPanX += cur.X - _flatDragStart.X;
                _flatPanY += cur.Y - _flatDragStart.Y;
                _flatDragStart = cur;
                ApplyFlatImageTransform();
            };
            _imgView.MouseLeftButtonUp += (_, _) =>
            {
                _isFlatPanning = false;
                _imgView.ReleaseMouseCapture();
            };
            Grid.SetRow(_imgView, 0);
            centerGrid.Children.Add(_imgView);

            var dateBadgeBorder = new System.Windows.Controls.Border
            {
                Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(205, 15, 23, 42)),
                BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(245, 158, 11)),
                BorderThickness = new Thickness(1.2),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 14, 14),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                IsHitTestVisible = false
            };

            _txtCornerDateStamp = new TextBlock
            {
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold,
                FontSize = 13,
                Text = "📅 Дата съёмки: —"
            };

            dateBadgeBorder.Child = _txtCornerDateStamp;
            Grid.SetRow(dateBadgeBorder, 0);
            centerGrid.Children.Add(dateBadgeBorder);

            var btnOpenExternal = new Button
            {
                Content = "↗ Внешний просмотр",
                Padding = new Thickness(9, 4, 9, 4),
                Margin = new Thickness(6, 0, 0, 0),
                Background = Brushes.SlateBlue,
                Foreground = Brushes.White,
                FontWeight = FontWeights.SemiBold,
                ToolTip = "Открыть исходный файл в стандартном просмотрщике Windows или VLC"
            };
            btnOpenExternal.Click += (_, _) =>
            {
                string? path = _currentFrame?.FilePath;
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    MessageBox.Show($"Файл не найден по пути:\n{path ?? "(пусто)"}", "Внешний просмотр");
                    return;
                }

                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Не удалось запустить внешнюю программу: {ex.Message}");
                }
            };
            // ---- Кнопки обработки видео колодца ----
            centerGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var wellTools = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };

            var btnExtractWellFrames = new Button
            {
                Content = "🎞 Кадры колодца",
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 6, 0),
                Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(146, 64, 14)),
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold,
                ToolTip = "Автоотбор 6 самых чётких кадров с улучшением света (CLAHE)"
            };
            btnExtractWellFrames.Click += async (_, _) => await ExtractWellFramesFromActiveVideoAsync();
            wellTools.Children.Add(btnExtractWellFrames);

            var btnOpenWellPassport = new Button
            {
                Content = "🕳 Паспорт колодца",
                Padding = new Thickness(10, 4, 10, 4),
                Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(180, 83, 9)),
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold,
                ToolTip = "Круговая схема шахты, неучтённые трубы и печать паспорта"
            };
            btnOpenWellPassport.Click += (_, _) => OpenWellPassportForCurrentFrame();
            wellTools.Children.Add(btnOpenWellPassport);

            wellTools.Children.Add(btnOpenExternal);

            Grid.SetRow(wellTools, centerGrid.RowDefinitions.Count - 1);
            centerGrid.Children.Add(wellTools);

            _txtHud = new TextBlock
            {
                Text = "ЛКМ — вращение панорамы 360° | Колесо — зум (FOV) | Стрелки ←/→ — шаг по пикетам",
                Foreground = Brushes.LightCyan,
                FontSize = 11.5,
                Margin = new Thickness(0, 6, 0, 0),
                TextWrapping = TextWrapping.Wrap
            };
            Grid.SetRow(_txtHud, 1);
            centerGrid.Children.Add(_txtHud);

            // ---- Видеоплеер поверх панорамы (та же ячейка, что и SKElement) ----
            _videoContainer = new Grid { Visibility = Visibility.Collapsed, Background = Brushes.Black };
            _videoContainer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            _videoContainer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            _videoPlayer = new MediaElement
            {
                LoadedBehavior = MediaState.Manual,
                UnloadedBehavior = MediaState.Stop,
                Stretch = Stretch.Uniform
            };
            _videoPlayer.MediaOpened += (_, _) =>
            {
                if (_videoPlayer.NaturalDuration.HasTimeSpan)
                {
                    _videoTimeline.Maximum = Math.Max(1.0, _videoPlayer.NaturalDuration.TimeSpan.TotalSeconds);

                    double offset = _currentFrame?.LinkedVideoSec ?? 0.0;
                    if (offset > 0 && offset < _videoTimeline.Maximum)
                        _videoPlayer.Position = TimeSpan.FromSeconds(offset);
                }

                _videoPlayer.Play();
                _isVideoPlaying = true;
                _videoTimer.Start();
            };
            _videoPlayer.MediaFailed += (_, args) =>
            {
                // Системный кодек не поддержал контейнер — открываем внешним плеером
                string path = !string.IsNullOrEmpty(_currentFrame?.LinkedVideoPath)
                    ? _currentFrame!.LinkedVideoPath
                    : (_currentFrame?.FilePath ?? string.Empty);

                _txtHud.Text = $"Открываю во внешнем плеере Windows: {Path.GetFileName(path)}";
                try
                {
                    if (File.Exists(path))
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
                }
                catch { }
            };
            Grid.SetRow(_videoPlayer, 0);
            _videoContainer.Children.Add(_videoPlayer);

            var controls = new DockPanel { Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 27, 36)), Margin = new Thickness(0, 4, 0, 0) };

            var btnPlayPause = new Button { Content = "⏯ Пуск / Пауза", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(4) };
            btnPlayPause.Click += (_, _) =>
            {
                try
                {
                    if (_isVideoPlaying) { _videoPlayer.Pause(); _isVideoPlaying = false; }
                    else { _videoPlayer.Play(); _isVideoPlaying = true; }
                }
                catch { }
            };

            var btnBack5 = new Button
            {
                Content = "⏪ -5с",
                Padding = new Thickness(7, 4, 7, 4),
                Margin = new Thickness(6, 0, 2, 0),
                Background = Brushes.DimGray,
                Foreground = Brushes.White
            };
            btnBack5.Click += (_, _) =>
            {
                try { _videoPlayer.Position = TimeSpan.FromSeconds(Math.Max(0, _videoPlayer.Position.TotalSeconds - 5.0)); } catch { }
            };

            var btnFwd5 = new Button
            {
                Content = "+5с ⏩",
                Padding = new Thickness(7, 4, 7, 4),
                Margin = new Thickness(2, 0, 2, 0),
                Background = Brushes.DimGray,
                Foreground = Brushes.White
            };
            btnFwd5.Click += (_, _) =>
            {
                try
                {
                    if (_videoPlayer.NaturalDuration.HasTimeSpan)
                        _videoPlayer.Position = TimeSpan.FromSeconds(Math.Min(
                            _videoPlayer.NaturalDuration.TimeSpan.TotalSeconds,
                            _videoPlayer.Position.TotalSeconds + 5.0));
                }
                catch { }
            };

            var btnExportVideoDocx = new Button
            {
                Content = $"📄 Ведомость ({VideoReportExporter.SessionNotes.Count})",
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(6, 0, 0, 0),
                Background = Brushes.MediumPurple,
                Foreground = Brushes.White,
                FontWeight = FontWeights.SemiBold,
                ToolTip = "Выгрузить кадры и заметки с мини-картами МСК-25 в Word (.docx)"
            };

            var btnAddVideoNote = new Button
            {
                Content = "📌 Заметка в отчёт",
                Padding = new Thickness(8, 4, 8, 4),
                Margin = new Thickness(6, 0, 0, 0),
                Background = Brushes.DarkOrange,
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold,
                ToolTip = "Зафиксировать текущий кадр, координаты МСК-25 и заметку для отчёта Word"
            };

            btnAddVideoNote.Click += (_, _) =>
            {
                if (_videoPlayer == null || _currentFrame == null) return;

                if (_isVideoPlaying)
                {
                    try { _videoPlayer.Pause(); } catch { }
                    _isVideoPlaying = false;
                }

                var dlg = new Window
                {
                    Title = $"Фиксация кадра ({_videoPlayer.Position:hh\\:mm\\:ss})",
                    Width = 440,
                    Height = 200,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Owner = this,
                    ResizeMode = ResizeMode.NoResize,
                    Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 41, 59))
                };

                var sp = new StackPanel { Margin = new Thickness(14) };
                sp.Children.Add(new TextBlock
                {
                    Text = "Введите заметку / описание дефекта или элемента на кадре:",
                    Foreground = Brushes.White,
                    Margin = new Thickness(0, 0, 0, 8)
                });

                var tb = new TextBox
                {
                    Text = "Осмотр участка / фиксация состояния",
                    Padding = new Thickness(6, 4, 6, 4),
                    FontSize = 13
                };
                tb.SelectAll();
                sp.Children.Add(tb);

                var btnOkNote = new Button
                {
                    Content = "✅ Сохранить кадр и заметку",
                    Margin = new Thickness(0, 12, 0, 0),
                    Padding = new Thickness(12, 6, 12, 6),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Background = Brushes.SeaGreen,
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.Bold,
                    IsDefault = true
                };

                bool confirmed = false;
                btnOkNote.Click += (_, _) => { confirmed = true; dlg.Close(); };
                sp.Children.Add(btnOkNote);
                dlg.Content = sp;
                tb.Focus();
                dlg.ShowDialog();

                if (confirmed)
                {
                    DateTime baseLocal = _currentFrame.CapturedAtUtc > DateTime.MinValue
                        ? _currentFrame.CapturedAtUtc.ToLocalTime()
                        : DateTime.Now;

                    var entry = VideoReportExporter.CaptureNoteFromVideo(
                        _currentFrame.FilePath,
                        _videoPlayer.Position,
                        baseLocal,
                        _currentFrame.MskE,
                        _currentFrame.MskN,
                        _currentFrame.PoseHeadingDeg,
                        tb.Text,
                        _project);

                    if (entry != null)
                    {
                        btnExportVideoDocx.Content = $"📄 Ведомость ({VideoReportExporter.SessionNotes.Count})";
                        _onDataChanged?.Invoke();
                    }
                }
            };

            btnExportVideoDocx.Click += (_, _) =>
            {
                if (VideoReportExporter.SessionNotes.Count == 0)
                {
                    MessageBox.Show("Сначала добавьте хотя бы один кадр кнопкой «📌 Заметка в отчёт» во время просмотра видео.", "Ведомость видеофиксации");
                    return;
                }

                string? path = VideoReportExporter.ExportNotesToWordDocx(_project?.ProjectName ?? "Объект обследования");
                if (!string.IsNullOrEmpty(path))
                    MessageBox.Show($"Ведомость видеофиксации сформирована:\n{path}", "Готово", MessageBoxButton.OK, MessageBoxImage.Information);
            };

            var btnSnapVideo = new Button
            {
                Content = "📸 Стоп-кадр в дефект",
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(4),
                Background = Brushes.Crimson,
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold
            };
            btnSnapVideo.Click += (_, _) => RecordCurrentDefect();

            _txtVideoTime = new TextBlock
            {
                Text = "00:00 / 00:00",
                Foreground = Brushes.LightCyan,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 8, 0)
            };

            _videoTimeline = new Slider
            {
                Minimum = 0,
                Maximum = 100,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 6, 0),
                IsMoveToPointEnabled = true
            };

            // Клик в любую точку шкалы — мгновенный переход
            _videoTimeline.PreviewMouseLeftButtonDown += (_, ev) =>
            {
                if (_videoPlayer == null || !_videoPlayer.NaturalDuration.HasTimeSpan) return;

                double ratio = Math.Clamp(ev.GetPosition(_videoTimeline).X /
                                          Math.Max(1.0, _videoTimeline.ActualWidth), 0.0, 1.0);
                double targetSec = ratio * _videoPlayer.NaturalDuration.TimeSpan.TotalSeconds;

                _videoTimeline.Value = targetSec;
                try { _videoPlayer.Position = TimeSpan.FromSeconds(targetSec); } catch { }
            };

            _videoTimeline.PreviewMouseLeftButtonUp += (_, _) =>
            {
                _isVideoScrubbing = false;
                try { _videoPlayer.Position = TimeSpan.FromSeconds(_videoTimeline.Value); } catch { }
            };

            // Кнопки выбора скорости воспроизведения
            var speedPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };

            double[] speeds = { 0.5, 1.0, 1.5, 2.0, 4.0 };
            var speedBtns = new List<Button>();

            foreach (double sp in speeds)
            {
                double localSp = sp;
                var btnSp = new Button
                {
                    Content = $"{localSp:0.##}×",
                    Padding = new Thickness(6, 2, 6, 2),
                    Margin = new Thickness(2, 0, 2, 0),
                    FontSize = 11,
                    Background = Math.Abs(localSp - 1.0) < 0.01 ? Brushes.RoyalBlue : Brushes.DimGray,
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.SemiBold
                };

                btnSp.Click += (_, _) =>
                {
                    if (_videoPlayer != null)
                    {
                        try { _videoPlayer.SpeedRatio = localSp; } catch { }
                    }

                    foreach (var b in speedBtns)
                        b.Background = Brushes.DimGray;
                    btnSp.Background = Brushes.RoyalBlue;
                };

                speedBtns.Add(btnSp);
                speedPanel.Children.Add(btnSp);
            }

            DockPanel.SetDock(btnPlayPause, Dock.Left);
            DockPanel.SetDock(speedPanel, Dock.Left);
            DockPanel.SetDock(btnSnapVideo, Dock.Right);
            DockPanel.SetDock(_txtVideoTime, Dock.Right);

            controls.Children.Add(btnPlayPause);
            controls.Children.Add(btnBack5);
            controls.Children.Add(btnFwd5);
            controls.Children.Add(speedPanel);
            DockPanel.SetDock(btnAddVideoNote, Dock.Right);
            DockPanel.SetDock(btnExportVideoDocx, Dock.Right);
            controls.Children.Add(btnAddVideoNote);
            controls.Children.Add(btnExportVideoDocx);
            controls.Children.Add(btnSnapVideo);
            controls.Children.Add(_txtVideoTime);
            controls.Children.Add(_videoTimeline);

            Grid.SetRow(controls, 1);
            _videoContainer.Children.Add(controls);

            Grid.SetRow(_videoContainer, 0);
            centerGrid.Children.Add(_videoContainer);

            _videoTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _videoTimer.Tick += (_, _) =>
            {
                try
                {
                    if (_isVideoScrubbing || !_videoPlayer.NaturalDuration.HasTimeSpan) return;

                    var pos = _videoPlayer.Position;
                    var dur = _videoPlayer.NaturalDuration.TimeSpan;
                    _videoTimeline.Value = Math.Clamp(pos.TotalSeconds, 0, Math.Max(1.0, dur.TotalSeconds));
                    _txtVideoTime.Text = $"{pos:mm\\:ss} / {dur:mm\\:ss}";
                }
                catch { }
            };

            Grid.SetColumn(centerGrid, 1);
            root.Children.Add(centerGrid);

            // ПРАВАЯ ПАНЕЛЬ: фиксация дефекта на пикете и ведомость
            var rightDock = new DockPanel { Margin = new Thickness(8, 0, 0, 0) };
            var form = new StackPanel();
            form.Children.Add(new TextBlock
            {
                Text = "📌 Фиксация дефекта по текущему направлению взгляда",
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.Gold,
                Margin = new Thickness(0, 0, 0, 6)
            });

            _cmbCategory = new ComboBox { Margin = new Thickness(0, 0, 0, 6) };
            foreach (var c in new[]
            {
                "Дефект дорожного покрытия (трещины, выбоины, колейность)",
                "Разрушение откоса земляного полотна / размыв",
                "Неисправность водоотвода / заиление лотка или трубы",
                "Ненормативный габарит / пересечение инженерных сетей",
                "Отсутствие или повреждение знаков ОДД / ограждений",
                "Дефект мостового полотна / деформационного шва / опоры"
            }) _cmbCategory.Items.Add(c);
            _cmbCategory.SelectedIndex = 0;
            form.Children.Add(_cmbCategory);

            _cmbSeverity = new ComboBox { Margin = new Thickness(0, 0, 0, 6) };
            _cmbSeverity.Items.Add("Критичный (требует немедленного устранения)");
            _cmbSeverity.Items.Add("Значительный (включить в ведомость ПД/капремонта)");
            _cmbSeverity.Items.Add("Наблюдение / уточнение при изысканиях");
            _cmbSeverity.SelectedIndex = 0;
            form.Children.Add(_cmbSeverity);

            _txtNorm = new TextBox
            {
                Text = "ГОСТ Р 50597-2017 / СП 34.13330",
                Margin = new Thickness(0, 0, 0, 6),
                Padding = new Thickness(5, 3, 5, 3)
            };
            form.Children.Add(_txtNorm);

            _txtDescription = new TextBox
            {
                Text = "Просадка и сетка трещин на участке проезжей части",
                Height = 54,
                TextWrapping = TextWrapping.Wrap,
                AcceptsReturn = true,
                Margin = new Thickness(0, 0, 0, 6),
                Padding = new Thickness(5, 3, 5, 3)
            };
            form.Children.Add(_txtDescription);

            var btnAddDefect = new Button
            {
                Content = "➕ Зафиксировать дефект + снимок кадра",
                Padding = new Thickness(10, 6, 10, 6),
                Background = Brushes.Crimson,
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 8)
            };
            form.Children.Add(btnAddDefect);

            DockPanel.SetDock(form, Dock.Top);
            rightDock.Children.Add(form);

            var exportRow = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            var btnExportXlsx = new Button { Content = "📊 Excel", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 0), Background = Brushes.SeaGreen, Foreground = Brushes.White, FontWeight = FontWeights.Bold };
            var btnExportDocx = new Button { Content = "📄 Word", Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 6, 0), Background = Brushes.RoyalBlue, Foreground = Brushes.White, FontWeight = FontWeights.Bold };
            var btnToPlan = new Button { Content = "🗺 На чертёж", Padding = new Thickness(10, 5, 10, 5), Background = Brushes.DarkGoldenrod, Foreground = Brushes.White, FontWeight = FontWeights.Bold };
            exportRow.Children.Add(btnExportXlsx);
            exportRow.Children.Add(btnExportDocx);
            exportRow.Children.Add(btnToPlan);
            DockPanel.SetDock(exportRow, Dock.Bottom);
            rightDock.Children.Add(exportRow);

            _gridDefects = new DataGrid
            {
                ItemsSource = GroundMediaEngine.Defects,
                AutoGenerateColumns = false,
                CanUserAddRows = false,
                Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(26, 32, 44)),
                Foreground = Brushes.White,
                RowBackground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(26, 32, 44)),
                AlternatingRowBackground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(34, 41, 56)),
                GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                HeadersVisibility = DataGridHeadersVisibility.Column
            };
            _gridDefects.Columns.Add(new DataGridTextColumn { Header = "№", Binding = new Binding("Number"), Width = 34 });
            _gridDefects.Columns.Add(new DataGridTextColumn { Header = "Пикет", Binding = new Binding("StationText"), Width = 110 });
            _gridDefects.Columns.Add(new DataGridTextColumn { Header = "Дефект", Binding = new Binding("Description"), Width = 190 });
            rightDock.Children.Add(_gridDefects);

            Grid.SetColumn(rightDock, 2);
            root.Children.Add(rightDock);

            Content = root;

            // События навигации и фиксации
            _lstFrames.SelectionChanged += (_, _) =>
            {
                if (_lstFrames.SelectedItem is ListBoxItem li && li.Tag is GroundPanoramaFrame f)
                    LoadFrame(f);
            };
            btnPrev.Click += (_, _) => StepFrame(-1);
            btnNext.Click += (_, _) => StepFrame(1);
            PreviewKeyDown += (_, ke) =>
            {
                if (Keyboard.FocusedElement is TextBox) return;
                if (ke.Key == Key.Left) { StepFrame(-1); ke.Handled = true; }
                else if (ke.Key == Key.Right) { StepFrame(1); ke.Handled = true; }
            };
            btnAddDefect.Click += (_, _) => RecordCurrentDefect();
            btnExportXlsx.Click += (_, _) => ExportReport(isWord: false);
            btnExportDocx.Click += (_, _) => ExportReport(isWord: true);
            btnToPlan.Click += (_, _) =>
            {
                GroundMediaEngine.SyncDefectsToProjectEntities(_project);
                _onDataChanged?.Invoke();
                MessageBox.Show($"На чертёж перенесено дефектов: {GroundMediaEngine.Defects.Count} (слой ОБСЛ_Дефекты_360).", "Привязка дефектов");
            };
            Closed += (_, _) => _equirectBmp?.Dispose();

            // Ищем стартовый кадр именно в том списке, который показан (для БПЛА/фото это свой набор)
            int startIdx = 0;
            if (initialFrame != null)
            {
                for (int i = 0; i < _lstFrames.Items.Count; i++)
                {
                    if (_lstFrames.Items[i] is ListBoxItem li && li.Tag is GroundPanoramaFrame f &&
                        string.Equals(f.FilePath, initialFrame.FilePath, StringComparison.OrdinalIgnoreCase))
                    {
                        startIdx = i;
                        break;
                    }
                }
            }

            if (_lstFrames.Items.Count > 0)
            {
                _lstFrames.SelectedIndex = startIdx;

                // Гарантируем показ кадра, даже если SelectedIndex не изменился
                if (_lstFrames.Items[startIdx] is ListBoxItem selItem && selItem.Tag is GroundPanoramaFrame selFrame)
                    LoadFrame(selFrame);
            }
        }

        private void StepFrame(int delta)
        {
            if (_lstFrames.Items.Count == 0) return;
            int next = Math.Clamp(_lstFrames.SelectedIndex + delta, 0, _lstFrames.Items.Count - 1);
            _lstFrames.SelectedIndex = next;
            _lstFrames.ScrollIntoView(_lstFrames.SelectedItem);
        }

        /// <summary>Масштаб/сдвиг плоского снимка.</summary>
        private void ApplyFlatImageTransform()
        {
            if (_currentFrame != null && _currentFrame.IsEquirectangular360)
            {
                _imgView.RenderTransform = Transform.Identity;
                return;
            }

            var tg = new TransformGroup();
            tg.Children.Add(new ScaleTransform(_flatZoom, _flatZoom));
            tg.Children.Add(new TranslateTransform(_flatPanX, _flatPanY));
            _imgView.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
            _imgView.RenderTransform = tg;
        }

        private void StopEmbeddedVideoIfAny()
        {
            _videoTimer.Stop();
            try { _videoPlayer.Stop(); } catch { }
            _isVideoPlaying = false;
            _videoContainer.Visibility = Visibility.Collapsed;
        }

        /// <summary>Режим встроенного видеоплеера для выбранного кадра.</summary>
        private void ShowEmbeddedVideoMode(GroundPanoramaFrame frame)
        {
            _imgView.Visibility = Visibility.Collapsed;
            _panoCanvas.Visibility = Visibility.Collapsed;
            _videoContainer.Visibility = Visibility.Visible;

            string videoPath = !string.IsNullOrEmpty(frame.LinkedVideoPath) ? frame.LinkedVideoPath : frame.FilePath;
            if (File.Exists(videoPath))
            {
                try
                {
                    _videoPlayer.Stop();
                    _videoPlayer.Source = new Uri(videoPath, UriKind.Absolute);
                    _videoPlayer.Play();
                    _isVideoPlaying = true;
                }
                catch { }
            }

            UpdateHudText();
        }

        private void LoadFrame(GroundPanoramaFrame frame)
        {
            _currentFrame = frame;
            _yawDeg = frame.PoseHeadingDeg;
            _pitchDeg = frame.PosePitchDeg;

            string dateStr = frame.CapturedAtUtc > DateTime.MinValue
                ? frame.CapturedAtUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm")
                : "дата не указана";
            _txtCornerDateStamp.Text = $"📅 Дата съёмки: {dateStr} | {frame.CameraModel}";

            FieldMediaEngine.SetActiveMediaSelection(frame.FilePath, frame.CapturedAtUtc);
            _onDataChanged?.Invoke();

            string ext = Path.GetExtension(frame.FilePath).ToLowerInvariant();
            bool isVideo = ext is ".mp4" or ".mov" or ".avi" or ".360" or ".insv" or ".mkv" or ".webm";

            if (isVideo || !string.IsNullOrEmpty(frame.LinkedVideoPath))
            {
                _flatZoom = 1.0;
                _flatPanX = 0.0;
                _flatPanY = 0.0;
                ApplyFlatImageTransform();
                ShowEmbeddedVideoMode(frame);
                return;
            }

            StopEmbeddedVideoIfAny();

            // Декодируем через SkiaSharp (читает и обычные JPG/PNG, и встроенный JPEG-поток внутри .insp)
            if (!string.Equals(_loadedBmpPath, frame.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                _equirectBmp?.Dispose();
                _equirectBmp = null;
                _loadedBmpPath = frame.FilePath;

                if (File.Exists(frame.FilePath))
                {
                    try
                    {
                        using var fs = new FileStream(frame.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        using var codec = SKCodec.Create(fs);
                        if (codec != null)
                        {
                            var info = codec.Info;
                            double ratio = (double)info.Width / Math.Max(1, info.Height);

                            // Если в метаданных не стоял флаг 360°, но пропорции 2:1 — включаем сферу
                            if (!frame.IsEquirectangular360 && info.Width >= 2000 && Math.Abs(ratio - 2.0) < 0.08)
                                frame.IsEquirectangular360 = true;

                            if (ratio > 2.4)
                            {
                                frame.IsLinearStripPanorama = true;
                                frame.IsEquirectangular360 = false;
                            }

                            int maxW = ratio > 2.4 ? 16384 : 4096;
                            if (info.Width > maxW)
                            {
                                var scaled = codec.GetScaledDimensions((float)maxW / info.Width);
                                info = new SKImageInfo(scaled.Width, scaled.Height);
                            }

                            var bmp = new SKBitmap(info);
                            if (codec.GetPixels(bmp.Info, bmp.GetPixels()) == SKCodecResult.Success)
                                _equirectBmp = bmp;
                            else
                                bmp.Dispose();
                        }
                    }
                    catch { }
                }
            }

            // Плоский снимок (БПЛА / обычное фото): обычный зум-просмотр
            if (!frame.IsEquirectangular360 && !frame.IsLinearStripPanorama)
            {
                _flatZoom = 1.0;
                _flatPanX = 0.0;
                _flatPanY = 0.0;
                ApplyFlatImageTransform();

                _panoCanvas.Visibility = Visibility.Collapsed;
                _imgView.Visibility = Visibility.Visible;

                if (File.Exists(frame.FilePath))
                {
                    try
                    {
                        var bi = new System.Windows.Media.Imaging.BitmapImage();
                        bi.BeginInit();
                        bi.UriSource = new Uri(frame.FilePath, UriKind.Absolute);
                        bi.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                        bi.EndInit();
                        _imgView.Source = bi;
                    }
                    catch
                    {
                        // Контейнер не открылся (например .insp) — рисуем через SKElement
                        _imgView.Visibility = Visibility.Collapsed;
                        _panoCanvas.Visibility = Visibility.Visible;
                    }
                }

                UpdateHudText();
                _panoCanvas.InvalidateVisual();
                return;
            }

            // Сферическая панорама 360° или линейная полоса — рендер в SKElement
            _imgView.Visibility = Visibility.Collapsed;
            _panoCanvas.Visibility = Visibility.Visible;
            UpdateHudText();
            _panoCanvas.InvalidateVisual();
        }

        /// <summary>Автоотбор 6 лучших кадров из активного видео ревизии колодца.</summary>
        private async System.Threading.Tasks.Task ExtractWellFramesFromActiveVideoAsync()
        {
            if (_currentFrame == null) return;

            string videoPath = !string.IsNullOrEmpty(_currentFrame.LinkedVideoPath)
                ? _currentFrame.LinkedVideoPath
                : _currentFrame.FilePath;

            if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath) || !IsVideoFrame(_currentFrame))
            {
                MessageBox.Show("Сначала выберите видеофайл ревизии колодца (.mp4 / .mov / .360) в списке слева.", "Кадры колодца");
                return;
            }

            string videoName = Path.GetFileNameWithoutExtension(videoPath);
            string outFolder = Path.Combine(FieldMediaEngine.GetUnifiedDatabaseRoot(), "WellFrames", videoName);
            _txtHud.Text = $"⏳ Автоотбор и улучшение света (CLAHE) по видео «{Path.GetFileName(videoPath)}»...";

            var extracted = await System.Threading.Tasks.Task.Run(() =>
                WellVideoAutoEnhancer.ExtractBestFrames(videoPath, outFolder, maxFrames: 6, applyEnhancement: true));

            if (extracted.Count == 0)
            {
                _txtHud.Text = "Не удалось извлечь резкие кадры из выбранного видео.";
                MessageBox.Show("В ролике не найдено читаемых кадров (файл повреждён или люк закрыт весь ролик).", "Кадры колодца");
                return;
            }

            int insertIndex = Math.Max(0, _lstFrames.SelectedIndex + 1);
            GroundPanoramaFrame? firstNew = null;

            foreach (var ef in extracted)
            {
                var snapFrame = new GroundPanoramaFrame
                {
                    FilePath = ef.ImagePath,
                    FileName = $"[Колодец] {ef.Caption}",
                    CameraModel = "Ревизия колодца (CLAHE + резкость)",
                    IsEquirectangular360 = false,
                    IsLinearStripPanorama = false,
                    CapturedAtUtc = _currentFrame.CapturedAtUtc.AddSeconds(ef.TimeSec),
                    Lat = _currentFrame.Lat,
                    Lon = _currentFrame.Lon,
                    AltitudeM = _currentFrame.AltitudeM,
                    MskE = _currentFrame.MskE,
                    MskN = _currentFrame.MskN,
                    StationText = _currentFrame.StationText,
                    LinkedVideoSec = ef.TimeSec
                };

                firstNew ??= snapFrame;

                GroundMediaEngine.Panoramas.Insert(
                    Math.Min(insertIndex, GroundMediaEngine.Panoramas.Count), snapFrame);

                _lstFrames.Items.Insert(Math.Min(insertIndex, _lstFrames.Items.Count), new ListBoxItem
                {
                    Content = $"[КАДР] {snapFrame.StationText}\n   {snapFrame.FileName}",
                    Tag = snapFrame
                });
                insertIndex++;
            }

            _txtHud.Text = $"✅ Извлечено {extracted.Count} лучших кадров колодца в {outFolder}";

            if (firstNew != null)
            {
                for (int i = 0; i < _lstFrames.Items.Count; i++)
                {
                    if (_lstFrames.Items[i] is ListBoxItem li && ReferenceEquals(li.Tag, firstNew))
                    {
                        _lstFrames.SelectedIndex = i;
                        _lstFrames.ScrollIntoView(li);
                        break;
                    }
                }
            }
        }

        /// <summary>Открыть паспорт ревизии колодца для текущего видео.</summary>
        private void OpenWellPassportForCurrentFrame()
        {
            if (_currentFrame == null) return;

            string videoPath = !string.IsNullOrEmpty(_currentFrame.LinkedVideoPath)
                ? _currentFrame.LinkedVideoPath
                : _currentFrame.FilePath;

            var wellItem = new FieldMediaItem
            {
                FilePath = videoPath,
                FileName = Path.GetFileName(videoPath),
                MediaType = "Колодец",
                MskX = _currentFrame.MskE,
                MskY = _currentFrame.MskN,
                AltitudeM = _currentFrame.AltitudeM
            };

            var inspector = new WellRevisionInspectorWindow(_project, wellItem, _currentFrame.AltitudeM, () =>
            {
                _onDataChanged?.Invoke();
            })
            { Owner = this };

            inspector.Show();
        }

        private void UpdateHudText()
        {
            if (_currentFrame == null) return;
            var (se, sn) = FieldMediaEngine.GpsOffsetMsk25;
            double effE = _currentFrame.MskE + se;
            double effN = _currentFrame.MskN + sn;
            _txtHud.Text =
                $"📍 {_currentFrame.StationText} | МСК-25: E={effE:F2}; N={effN:F2}; H={_currentFrame.AltitudeM:F1} м | " +
                $"Камера: {_currentFrame.CameraModel} | Направление: {_yawDeg:F1}° | Угол обзора (FOV): {_fovDeg:F0}°";
        }

        private void PanoCanvas_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                _isDragging = true;
                _lastPos = e.GetPosition(_panoCanvas);
                _panoCanvas.CaptureMouse();
            }
        }

        private void PanoCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_isDragging) return;
            var pos = e.GetPosition(_panoCanvas);
            double dx = pos.X - _lastPos.X;
            double dy = pos.Y - _lastPos.Y;
            _lastPos = pos;

            double sens = _fovDeg / 520.0;
            _yawDeg = _currentFrame?.IsLinearStripPanorama == true
                ? Math.Clamp(_yawDeg - dx * sens * 0.65, 0.0, 360.0)
                : (_yawDeg - dx * sens + 360.0) % 360.0;
            _pitchDeg = Math.Clamp(_pitchDeg + dy * sens, -85.0, 85.0);
            UpdateHudText();
            _panoCanvas.InvalidateVisual();
        }

        private void PanoCanvas_MouseUp(object sender, MouseButtonEventArgs e)
        {
            _isDragging = false;
            _panoCanvas.ReleaseMouseCapture();
        }

        private void PanoCanvas_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            _fovDeg = Math.Clamp(_fovDeg + (e.Delta > 0 ? -6.0 : 6.0), 32.0, 112.0);
            UpdateHudText();
            _panoCanvas.InvalidateVisual();
        }

        private void PanoCanvas_PaintSurface(object? sender, SKPaintSurfaceEventArgs e)
        {
            var canvas = e.Surface.Canvas;
            int w = e.Info.Width;
            int h = e.Info.Height;
            canvas.Clear(new SKColor(12, 16, 24));

            if (_currentFrame == null) return;

            if (!string.IsNullOrEmpty(_currentFrame.LinkedVideoPath))
            {
                using var titleFont = new SKFont(SKTypeface.Default, 16f);
                using var subFont = new SKFont(SKTypeface.Default, 12.5f);
                using var pWhite = new SKPaint { Color = SKColors.White, IsAntialias = true };
                using var pCyan = new SKPaint { Color = SKColors.LightSkyBlue, IsAntialias = true };
                canvas.DrawText($"Видеофайл GoPro GPMF: {_currentFrame.FileName}", 28, h * 0.42f, SKTextAlign.Left, titleFont, pWhite);
                canvas.DrawText($"Привязка маршрута: {_currentFrame.StationText} | Таймкод: {TimeSpan.FromSeconds(_currentFrame.LinkedVideoSec):hh\\:mm\\:ss}", 28, h * 0.42f + 28, SKTextAlign.Left, subFont, pCyan);
                canvas.DrawText("Для панорамного обзора 360° выберите кадр [360°] в списке слева или кликните зелёный маркер на плане.", 28, h * 0.42f + 54, SKTextAlign.Left, subFont, pCyan);
                return;
            }

            if (_equirectBmp == null)
            {
                using var font = new SKFont(SKTypeface.Default, 14f);
                using var paint = new SKPaint { Color = SKColors.LightGray, IsAntialias = true };
                canvas.DrawText($"Не удалось декодировать изображение: {_currentFrame.FileName}", 24, 40, SKTextAlign.Left, font, paint);
                return;
            }

            if (_currentFrame.IsLinearStripPanorama)
            {
                // Полоса объекта: высота вписывается в окно, прокрутка вдоль длины без растяжения
                float zoomFactor = (float)(78.0 / Math.Clamp(_fovDeg, 25.0, 112.0));
                float dh = h * zoomFactor;
                float dw = _equirectBmp.Width * (dh / _equirectBmp.Height);
                float maxScrollX = Math.Max(0f, dw - w);
                float normPos = (float)(Math.Clamp(_yawDeg, 0.0, 360.0) / 360.0);
                float left = -maxScrollX * normPos;
                float top = (h - dh) * 0.5f;
                canvas.DrawBitmap(_equirectBmp, new SKRect(left, top, left + dw, top + dh));
            }
            else if (!_currentFrame.IsEquirectangular360)
            {
                // Обычный кадр GoPro (не 360°): вписываем с сохранением пропорций
                float scale = Math.Min((float)w / _equirectBmp.Width, (float)h / _equirectBmp.Height);
                float dw = _equirectBmp.Width * scale;
                float dh = _equirectBmp.Height * scale;
                canvas.DrawBitmap(_equirectBmp, new SKRect((w - dw) * 0.5f, (h - dh) * 0.5f, (w + dw) * 0.5f, (h + dh) * 0.5f));
            }
            else
            {
                // Сферическая проекция 360° (rectilinear gnomonic projection из equirectangular 2:1)
                RenderEquirectangularViewport(canvas, _equirectBmp, w, h, _yawDeg, _pitchDeg, _fovDeg);
            }

            // Прицел центра взгляда и компас азимута
            using var crossPaint = new SKPaint { Color = new SKColor(250, 204, 21, 210), StrokeWidth = 1.6f, Style = SKPaintStyle.Stroke, IsAntialias = true };
            float cx = w * 0.5f, cy = h * 0.5f;
            canvas.DrawCircle(cx, cy, 14f, crossPaint);
            canvas.DrawLine(cx - 22f, cy, cx - 8f, cy, crossPaint);
            canvas.DrawLine(cx + 8f, cy, cx + 22f, cy, crossPaint);
            canvas.DrawLine(cx, cy - 22f, cx, cy - 8f, crossPaint);
            canvas.DrawLine(cx, cy + 8f, cx, cy + 22f, crossPaint);

            using var badgeBg = new SKPaint { Color = new SKColor(15, 23, 42, 205), Style = SKPaintStyle.Fill };
            using var badgeFont = new SKFont(SKTypeface.Default, 11.5f);
            using var badgeTxt = new SKPaint { Color = SKColors.White, IsAntialias = true };
            canvas.DrawRoundRect(new SKRect(12, 12, 340, 40), 6, 6, badgeBg);
            canvas.DrawText($"{_currentFrame.StationText}  |  Азимут {_yawDeg:F0}°  |  FOV {_fovDeg:F0}°", 22, 30, SKTextAlign.Left, badgeFont, badgeTxt);
        }

        private static unsafe void RenderEquirectangularViewport(
            SKCanvas canvas, SKBitmap srcBmp, int dstW, int dstH,
            double yawDeg, double pitchDeg, double fovDeg)
        {
            if (dstW <= 4 || dstH <= 4) return;

            // Рендерим в буфер оптимального разрешения (до 1280 px по ширине) для плавных 60 FPS
            int rw = Math.Min(dstW, 1280);
            int rh = Math.Max(4, (int)Math.Round(rw * ((double)dstH / dstW)));
            using var outBmp = new SKBitmap(rw, rh, SKColorType.Bgra8888, SKAlphaType.Premul);

            IntPtr srcPtr = srcBmp.GetPixels();
            IntPtr dstPtr = outBmp.GetPixels();
            if (srcPtr == IntPtr.Zero || dstPtr == IntPtr.Zero) return;

            int srcW = srcBmp.Width;
            int srcH = srcBmp.Height;
            int srcStride = srcBmp.RowBytes / 4;
            int dstStride = outBmp.RowBytes / 4;

            uint* sPixels = (uint*)srcPtr.ToPointer();
            uint* dPixels = (uint*)dstPtr.ToPointer();

            double yaw = yawDeg * Math.PI / 180.0;
            double pitch = pitchDeg * Math.PI / 180.0;
            double tanHalfFov = Math.Tan(fovDeg * 0.5 * Math.PI / 180.0);
            double aspect = (double)rw / rh;

            double cosYaw = Math.Cos(yaw), sinYaw = Math.Sin(yaw);
            double cosPitch = Math.Cos(pitch), sinPitch = Math.Sin(pitch);

            const double twoPi = 2.0 * Math.PI;
            const double invTwoPi = 1.0 / twoPi;
            const double invPi = 1.0 / Math.PI;

            System.Threading.Tasks.Parallel.For(0, rh, y =>
            {
                double ny = (1.0 - 2.0 * (y + 0.5) / rh) * tanHalfFov;
                uint* row = dPixels + y * dstStride;
                for (int x = 0; x < rw; x++)
                {
                    double nx = (2.0 * (x + 0.5) / rw - 1.0) * tanHalfFov * aspect;

                    // Локальный луч камеры (Z вперёд, X вправо, Y вверх)
                    double vx = nx;
                    double vy = ny * cosPitch + sinPitch;
                    double vz = -ny * sinPitch + cosPitch;

                    // Поворот по азимуту (Yaw)
                    double wx = vx * cosYaw + vz * sinYaw;
                    double wy = vy;
                    double wz = -vx * sinYaw + vz * cosYaw;

                    double len = Math.Sqrt(wx * wx + wy * wy + wz * wz);
                    double theta = Math.Atan2(wx, wz);                          // [-pi, pi]
                    double phi = Math.Asin(Math.Clamp(wy / len, -1.0, 1.0));    // [-pi/2, pi/2]

                    double u = (theta + Math.PI) * invTwoPi;
                    double v = (0.5 * Math.PI - phi) * invPi;

                    int sx = (int)(u * srcW);
                    if (sx < 0) sx = 0; else if (sx >= srcW) sx = srcW - 1;
                    int sy = (int)(v * srcH);
                    if (sy < 0) sy = 0; else if (sy >= srcH) sy = srcH - 1;

                    row[x] = sPixels[sy * srcStride + sx];
                }
            });

            canvas.DrawBitmap(outBmp, new SKRect(0, 0, dstW, dstH));
        }

        private void RecordCurrentDefect()
        {
            if (_currentFrame == null) return;

            var (se, sn) = FieldMediaEngine.GpsOffsetMsk25;
            double effE = _currentFrame.MskE + se;
            double effN = _currentFrame.MskN + sn;
            int num = GroundMediaEngine.Defects.Count + 1;

            string snapDir = Path.Combine(FieldMediaEngine.GetUnifiedDatabaseRoot(), "DefectsSnapshots");
            Directory.CreateDirectory(snapDir);
            string snapPath = Path.Combine(snapDir, $"Defect_{num:D3}_{DateTime.Now:yyyyMMdd_HHmmss}.png");

            try
            {
                if (_equirectBmp != null)
                {
                    using var snapBmp = new SKBitmap(960, 540);
                    using (var c = new SKCanvas(snapBmp))
                    {
                        if (_currentFrame.IsEquirectangular360)
                            RenderEquirectangularViewport(c, _equirectBmp, 960, 540, _yawDeg, _pitchDeg, _fovDeg);
                        else
                            c.DrawBitmap(_equirectBmp, new SKRect(0, 0, 960, 540));

                        using var font = new SKFont(SKTypeface.Default, 15f);
                        using var bg = new SKPaint { Color = new SKColor(0, 0, 0, 180) };
                        using var txt = new SKPaint { Color = SKColors.Yellow, IsAntialias = true };
                        c.DrawRect(0, 508, 960, 32, bg);
                        c.DrawText($"Дефект №{num} | {_currentFrame.StationText} | E={effE:F2}; N={effN:F2} | Азимут {_yawDeg:F0}°", 12, 529, SKTextAlign.Left, font, txt);
                    }
                    using var img = SKImage.FromBitmap(snapBmp);
                    using var data = img.Encode(SKEncodedImageFormat.Png, 92);
                    using var fs = File.Create(snapPath);
                    data.SaveTo(fs);
                }
                else
                {
                    snapPath = string.Empty;
                }
            }
            catch
            {
                snapPath = string.Empty;
            }

            GroundMediaEngine.Defects.Add(new FieldDefectRecord
            {
                Number = num,
                Category = _cmbCategory.SelectedItem?.ToString() ?? "Дефект",
                Severity = _cmbSeverity.SelectedItem?.ToString() ?? "Критичный",
                Description = _txtDescription.Text.Trim(),
                NormativeRef = _txtNorm.Text.Trim(),
                StationText = _currentFrame.StationText,
                MskE = effE,
                MskN = effN,
                AltitudeM = _currentFrame.AltitudeM,
                ViewYawDeg = _yawDeg,
                ViewPitchDeg = _pitchDeg,
                SourcePanoramaPath = _currentFrame.FilePath,
                SnapshotImagePath = snapPath
            });

            _gridDefects.ItemsSource = null;
            _gridDefects.ItemsSource = GroundMediaEngine.Defects;
            GroundMediaEngine.SyncDefectsToProjectEntities(_project);
            _onDataChanged?.Invoke();
        }

        private void ExportReport(bool isWord)
        {
            if (GroundMediaEngine.Defects.Count == 0)
            {
                MessageBox.Show("Сначала зафиксируйте хотя бы один дефект в ведомость.", "Экспорт ведомости");
                return;
            }

            string projName = string.IsNullOrWhiteSpace(_project.ProjectName) ? "Объект" : _project.ProjectName;
            var dlg = new SaveFileDialog
            {
                Title = isWord ? "Сохранить ведомость дефектов (.docx)" : "Сохранить ведомость дефектов (.xlsx)",
                Filter = isWord ? "Документ Word (.docx)|*.docx" : "Таблица Excel (.xlsx)|*.xlsx",
                FileName = isWord
                    ? $"Ведомость_дефектов_360_{DateTime.Now:yyyyMMdd}.docx"
                    : $"Ведомость_дефектов_360_{DateTime.Now:yyyyMMdd}.xlsx"
            };
            if (dlg.ShowDialog() != true) return;

            if (isWord) GroundMediaEngine.ExportDefectsToDocx(dlg.FileName, projName);
            else GroundMediaEngine.ExportDefectsToExcel(dlg.FileName, projName);

            MessageBox.Show($"Ведомость сохранена:\n{dlg.FileName}", "Ведомость дефектов обследования");
        }
    }

    /// <summary>
    /// Пакетный конвертер Insta360 (.insp) -> сферическая панорама формата GoPro (.jpg 2:1 с XMP GPano и GPS).
    /// После конвертации файл открывается как штатная панорама в ExpertNormCAD и любых 360°-плеерах.
    /// </summary>
    public static class Insta360ToGoProPanoConverter
    {
        public static string ConvertInspToGoProJpg(
            string sourcePath,
            string outputFolder,
            bool embedGoProGpanoXmp = true,
            int maxWidth = 4096,
            int jpegQuality = 84)
        {
            Directory.CreateDirectory(outputFolder);
            string baseName = Path.GetFileNameWithoutExtension(sourcePath);
            string outName = baseName.StartsWith("GS__", StringComparison.OrdinalIgnoreCase)
                ? $"{baseName}.jpg"
                : $"GS__{baseName}_360.jpg";
            string outPath = Path.Combine(outputFolder, outName);

            byte[] raw = File.ReadAllBytes(sourcePath);
            int jpegEnd = FindLastJpegEoi(raw);
            if (jpegEnd <= 1024)
                throw new InvalidDataException($"Файл {Path.GetFileName(sourcePath)} не содержит корректного JPEG-потока.");

            double lat = 0, lon = 0, alt = 0;
            try
            {
                var meta = GroundMediaEngine.ReadPanoramaOrPhotoMetadata(sourcePath, GroundMediaEngine.Tracks);
                if (meta != null) { lat = meta.Lat; lon = meta.Lon; alt = meta.AltitudeM; }
            }
            catch { }

            using var ms = new MemoryStream(raw, 0, jpegEnd, writable: false);
            using var srcBmp = SKBitmap.Decode(ms);
            if (srcBmp == null || srcBmp.Width < 100 || srcBmp.Height < 100)
                throw new InvalidDataException($"Не удалось декодировать изображение из {Path.GetFileName(sourcePath)}.");

            double ratio = (double)srcBmp.Width / Math.Max(1, srcBmp.Height);
            bool alreadyEquirect = !sourcePath.EndsWith(".insp", StringComparison.OrdinalIgnoreCase) && Math.Abs(ratio - 2.0) < 0.08;

            SKBitmap workBmp;
            if (alreadyEquirect)
            {
                // Уже готовый 2:1 снимок: при необходимости уменьшаем ширину до maxWidth для снижения веса
                if (maxWidth > 0 && srcBmp.Width > maxWidth)
                {
                    int targetW = maxWidth % 2 == 0 ? maxWidth : maxWidth + 1;
                    int targetH = targetW / 2;
                    workBmp = srcBmp.Resize(new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Premul), SKSamplingOptions.Default)
                              ?? srcBmp.Copy();
                }
                else
                {
                    workBmp = srcBmp.Copy();
                }
            }
            else
            {
                // Сырой .insp (две полусферы) -> разворачиваем в ровную сферу 2:1
                int targetW = maxWidth > 0 ? Math.Clamp(srcBmp.Width, 2048, maxWidth) : srcBmp.Width;
                if (targetW % 2 != 0) targetW++;
                int targetH = targetW / 2;
                workBmp = ConvertDualFisheyeToEquirectangular(srcBmp, targetW, targetH);
            }

            int finalW = workBmp.Width;
            int finalH = workBmp.Height;
            byte[] jpegBytes;
            using (workBmp)
            using (var img = SKImage.FromBitmap(workBmp))
            using (var encoded = img.Encode(SKEncodedImageFormat.Jpeg, Math.Clamp(jpegQuality, 60, 96)))
            {
                jpegBytes = encoded.ToArray();
            }

            if (embedGoProGpanoXmp)
                jpegBytes = InjectGoProGpanoXmpAndGps(jpegBytes, finalW, finalH, lat, lon, alt);

            jpegBytes = InjectStandardExifGps(jpegBytes, lat, lon, alt);

            File.WriteAllBytes(outPath, jpegBytes);
            try { File.SetLastWriteTimeUtc(outPath, File.GetLastWriteTimeUtc(sourcePath)); } catch { }
            return outPath;
        }

        /// <summary>
        /// Встраивает APP1 XMP (GPano:ProjectionType=equirectangular) и GPS, чтобы файл
        /// распознавался как панорама GoPro MAX.
        /// </summary>
        private static byte[] InjectGoProGpanoXmpAndGps(byte[] jpeg, int width, int height, double lat, double lon, double alt)
        {
            if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
                return jpeg;

            string gpsXml = (Math.Abs(lat) > 0.1 && Math.Abs(lon) > 0.1)
                ? $" exif:GPSLatitude=\"{lat.ToString("F7", CultureInfo.InvariantCulture)}\"" +
                  $" exif:GPSLongitude=\"{lon.ToString("F7", CultureInfo.InvariantCulture)}\"" +
                  $" exif:GPSAltitude=\"{alt.ToString("F1", CultureInfo.InvariantCulture)}\""
                : string.Empty;

            string xmpBody =
                "<?xpacket begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>" +
                "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">" +
                "<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
                "<rdf:Description rdf:about=\"\"" +
                " xmlns:GPano=\"http://ns.google.com/photos/1.0/panorama/\"" +
                " xmlns:tiff=\"http://ns.adobe.com/tiff/1.0/\"" +
                " xmlns:exif=\"http://ns.adobe.com/exif/1.0/\"" +
                " tiff:Make=\"GoPro\" tiff:Model=\"GoPro MAX 360 (Converted)\"" +
                " GPano:UsePanoramaViewer=\"True\"" +
                " GPano:ProjectionType=\"equirectangular\"" +
                $" GPano:FullPanoWidthPixels=\"{width}\"" +
                $" GPano:FullPanoHeightPixels=\"{height}\"" +
                $" GPano:CroppedAreaImageWidthPixels=\"{width}\"" +
                $" GPano:CroppedAreaImageHeightPixels=\"{height}\"" +
                " GPano:CroppedAreaLeftPixels=\"0\"" +
                " GPano:CroppedAreaTopPixels=\"0\"" +
                " GPano:PoseHeadingDegrees=\"0.0\"" +
                " GPano:PosePitchDegrees=\"0.0\"" +
                " GPano:PoseRollDegrees=\"0.0\"" +
                $"{gpsXml}/>" +
                "</rdf:RDF></x:xmpmeta><?xpacket end=\"w\"?>";

            byte[] headerId = Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/");
            byte[] xmpUtf8 = Encoding.UTF8.GetBytes(xmpBody);
            int segmentPayloadLen = 2 + headerId.Length + xmpUtf8.Length;
            if (segmentPayloadLen > 65530) return jpeg;

            using var outMs = new MemoryStream(jpeg.Length + segmentPayloadLen + 4);
            outMs.Write(jpeg, 0, 2);
            outMs.WriteByte(0xFF);
            outMs.WriteByte(0xE1);
            outMs.WriteByte((byte)((segmentPayloadLen >> 8) & 0xFF));
            outMs.WriteByte((byte)(segmentPayloadLen & 0xFF));
            outMs.Write(headerId, 0, headerId.Length);
            outMs.Write(xmpUtf8, 0, xmpUtf8.Length);
            outMs.Write(jpeg, 2, jpeg.Length - 2);
            return outMs.ToArray();
        }

        /// <summary>Публичная обёртка: вшить стандартный EXIF APP1 с GPS в JPEG.</summary>
        public static byte[] WriteExifGpsPublic(byte[] jpeg, double lat, double lon, double alt)
            => InjectStandardExifGps(jpeg, lat, lon, alt);

        /// <summary>
        /// Формирует и вставляет сегмент EXIF APP1 с GPS-координатами (IFD0 → GPS IFD).
        /// </summary>
        private static byte[] InjectStandardExifGps(byte[] jpeg, double lat, double lon, double alt)
        {
            try
            {
                if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8) return jpeg;

                const int tiffLen = 160;
                var tiff = new byte[tiffLen];

                // TIFF header (little-endian)
                tiff[0] = (byte)'I'; tiff[1] = (byte)'I';
                tiff[2] = 0x2A; tiff[3] = 0x00;
                WriteU32(tiff, 4, 8);          // смещение IFD0

                int ifd0 = 8;
                WriteU16(tiff, ifd0, 1);       // 1 запись
                WriteU16(tiff, ifd0 + 2, 0x8825);         // GPSInfoIFDPointer
                WriteU16(tiff, ifd0 + 4, 4);              // тип LONG
                WriteU32(tiff, ifd0 + 6, 1);              // count
                WriteU32(tiff, ifd0 + 10, 26);            // смещение GPS IFD
                WriteU32(tiff, ifd0 + 14, 0);             // следующий IFD отсутствует

                int gps = 26;
                WriteU16(tiff, gps, 6);        // 6 записей
                int entry = gps + 2;
                int data = 104;                // область данных рационалов

                // 1. GPSLatitudeRef = "N"/"S"
                WriteU16(tiff, entry, 0x0001); WriteU16(tiff, entry + 2, 2);
                WriteU32(tiff, entry + 4, 2);
                tiff[entry + 8] = (byte)(lat >= 0 ? 'N' : 'S');
                entry += 12;

                // 2. GPSLatitude (deg/1, min/1, sec/10000)
                WriteU16(tiff, entry, 0x0002); WriteU16(tiff, entry + 2, 5);
                WriteU32(tiff, entry + 4, 3); WriteU32(tiff, entry + 8, (uint)data);
                WriteDmsRationals(tiff, data, Math.Abs(lat));
                data += 24; entry += 12;

                // 3. GPSLongitudeRef
                WriteU16(tiff, entry, 0x0003); WriteU16(tiff, entry + 2, 2);
                WriteU32(tiff, entry + 4, 2);
                tiff[entry + 8] = (byte)(lon >= 0 ? 'E' : 'W');
                entry += 12;

                // 4. GPSLongitude
                WriteU16(tiff, entry, 0x0004); WriteU16(tiff, entry + 2, 5);
                WriteU32(tiff, entry + 4, 3); WriteU32(tiff, entry + 8, (uint)data);
                WriteDmsRationals(tiff, data, Math.Abs(lon));
                data += 24; entry += 12;

                // 5. GPSAltitudeRef (0 — выше уровня моря)
                WriteU16(tiff, entry, 0x0005); WriteU16(tiff, entry + 2, 1);
                WriteU32(tiff, entry + 4, 1);
                tiff[entry + 8] = (byte)(alt >= 0 ? 0 : 1);
                entry += 12;

                // 6. GPSAltitude
                WriteU16(tiff, entry, 0x0006); WriteU16(tiff, entry + 2, 5);
                WriteU32(tiff, entry + 4, 1); WriteU32(tiff, entry + 8, (uint)data);
                WriteU32(tiff, data, (uint)Math.Round(Math.Abs(alt) * 100));
                WriteU32(tiff, data + 4, 100);

                byte[] header = Encoding.ASCII.GetBytes("Exif\0\0");
                int segLen = 2 + header.Length + tiffLen;
                if (segLen > 65530) return jpeg;

                using var outMs = new MemoryStream(jpeg.Length + segLen + 2);
                outMs.Write(jpeg, 0, 2);
                outMs.WriteByte(0xFF);
                outMs.WriteByte(0xE1);
                outMs.WriteByte((byte)((segLen >> 8) & 0xFF));
                outMs.WriteByte((byte)(segLen & 0xFF));
                outMs.Write(header, 0, header.Length);
                outMs.Write(tiff, 0, tiffLen);
                outMs.Write(jpeg, 2, jpeg.Length - 2);
                return outMs.ToArray();
            }
            catch
            {
                return jpeg;
            }
        }

        private static void WriteU16(byte[] b, int off, int value)
        {
            b[off] = (byte)(value & 0xFF);
            b[off + 1] = (byte)((value >> 8) & 0xFF);
        }

        private static void WriteU32(byte[] b, int off, uint value)
        {
            b[off] = (byte)(value & 0xFF);
            b[off + 1] = (byte)((value >> 8) & 0xFF);
            b[off + 2] = (byte)((value >> 16) & 0xFF);
            b[off + 3] = (byte)((value >> 24) & 0xFF);
        }

        private static void WriteDmsRationals(byte[] b, int off, double deg)
        {
            int d = (int)Math.Floor(deg);
            double rem = (deg - d) * 60.0;
            int m = (int)Math.Floor(rem);
            double sec = (rem - m) * 60.0;

            WriteU32(b, off, (uint)d); WriteU32(b, off + 4, 1);
            WriteU32(b, off + 8, (uint)m); WriteU32(b, off + 12, 1);
            WriteU32(b, off + 16, (uint)Math.Round(sec * 10000)); WriteU32(b, off + 20, 10000);
        }

        private static int FindLastJpegEoi(byte[] data)
        {
            int searchLimit = data.Length - 2;
            for (int i = searchLimit; i >= 2; i--)
            {
                if (data[i] == 0xFF && data[i + 1] == 0xD9)
                    return i + 2;
            }
            return data.Length;
        }

        /// <summary>
        /// Выравнивает линию горизонта сферической панорамы 2:1 по углам тангажа (pitchDeg) и крена (rollDeg).
        /// Если оба угла близки к 0, возвращает копию исходного изображения без потери качества.
        /// </summary>
        public static unsafe SKBitmap LevelHorizonEquirectangular(SKBitmap src, double pitchDeg, double rollDeg)
        {
            if (Math.Abs(pitchDeg) < 0.25 && Math.Abs(rollDeg) < 0.25)
                return src.Copy();

            int w = src.Width;
            int h = src.Height;
            var dst = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);

            IntPtr sPtr = src.GetPixels();
            IntPtr dPtr = dst.GetPixels();
            if (sPtr == IntPtr.Zero || dPtr == IntPtr.Zero) return dst;

            int sStride = src.RowBytes / 4;
            int dStride = dst.RowBytes / 4;
            uint* sPix = (uint*)sPtr.ToPointer();
            uint* dPix = (uint*)dPtr.ToPointer();

            // Обратные углы для компенсации наклона камеры
            double pitch = -pitchDeg * Math.PI / 180.0;
            double roll = -rollDeg * Math.PI / 180.0;

            double cosP = Math.Cos(pitch), sinP = Math.Sin(pitch);
            double cosR = Math.Cos(roll), sinR = Math.Sin(roll);

            const double invTwoPi = 1.0 / (2.0 * Math.PI);
            const double invPi = 1.0 / Math.PI;

            System.Threading.Tasks.Parallel.For(0, h, y =>
            {
                double phiOut = (0.5 - (double)y / h) * Math.PI;
                double cosPhi = Math.Cos(phiOut);
                double sinPhi = Math.Sin(phiOut);
                uint* row = dPix + y * dStride;

                for (int x = 0; x < w; x++)
                {
                    double thetaOut = ((double)x / w - 0.5) * 2.0 * Math.PI;

                    // Луч в выровненной системе координат (Z — вперёд, X — вправо, Y — вверх)
                    double vx = cosPhi * Math.Sin(thetaOut);
                    double vy = sinPhi;
                    double vz = cosPhi * Math.Cos(thetaOut);

                    // 1. Компенсация крена (Roll вокруг оси Z)
                    double x1 = vx * cosR - vy * sinR;
                    double y1 = vx * sinR + vy * cosR;
                    double z1 = vz;

                    // 2. Компенсация тангажа (Pitch вокруг оси X)
                    double x2 = x1;
                    double y2 = y1 * cosP - z1 * sinP;
                    double z2 = y1 * sinP + z1 * cosP;

                    double len = Math.Sqrt(x2 * x2 + y2 * y2 + z2 * z2);
                    double thetaIn = Math.Atan2(x2, z2);
                    double phiIn = Math.Asin(Math.Clamp(y2 / len, -1.0, 1.0));

                    double u = (thetaIn + Math.PI) * invTwoPi;
                    double v = (0.5 * Math.PI - phiIn) * invPi;

                    int ix = Math.Clamp((int)(u * w), 0, w - 1);
                    int iy = Math.Clamp((int)(v * h), 0, h - 1);
                    row[x] = sPix[iy * sStride + ix];
                }
            });

            return dst;
        }

        private static unsafe SKBitmap ConvertDualFisheyeToEquirectangular(SKBitmap src, int dstW, int dstH)
        {
            var dst = new SKBitmap(dstW, dstH, SKColorType.Bgra8888, SKAlphaType.Premul);
            IntPtr sPtr = src.GetPixels();
            IntPtr dPtr = dst.GetPixels();
            if (sPtr == IntPtr.Zero || dPtr == IntPtr.Zero) return dst;

            int sW = src.Width, sH = src.Height;
            int sStride = src.RowBytes / 4, dStride = dst.RowBytes / 4;
            uint* sPix = (uint*)sPtr.ToPointer();
            uint* dPix = (uint*)dPtr.ToPointer();

            double halfW = sW * 0.5;
            double rLens = Math.Min(halfW, sH) * 0.485;
            double cy = sH * 0.5;
            double cxFront = halfW * 0.5;
            double cxBack = halfW * 1.5;
            const double halfPi = Math.PI * 0.5;

            System.Threading.Tasks.Parallel.For(0, dstH, y =>
            {
                double phi = (0.5 - (double)y / dstH) * Math.PI;
                double cosPhi = Math.Cos(phi);
                double sinPhi = Math.Sin(phi);
                uint* row = dPix + y * dStride;

                for (int x = 0; x < dstW; x++)
                {
                    double theta = ((double)x / dstW - 0.5) * 2.0 * Math.PI;
                    double vx = cosPhi * Math.Sin(theta);
                    double vy = sinPhi;
                    double vz = cosPhi * Math.Cos(theta);

                    bool isFront = vz >= 0.0;
                    double lx = isFront ? vx : -vx;
                    double ly = vy;
                    double lz = Math.Abs(vz);

                    double r3d = Math.Sqrt(lx * lx + ly * ly);
                    double alpha = Math.Atan2(r3d, lz);
                    double rNorm = (alpha / halfPi) * rLens;

                    double invR = r3d > 1e-8 ? (rNorm / r3d) : 0.0;
                    int ix = Math.Clamp((int)((isFront ? cxFront : cxBack) + lx * invR), 0, sW - 1);
                    int iy = Math.Clamp((int)(cy - ly * invR), 0, sH - 1);
                    row[x] = sPix[iy * sStride + ix];
                }
            });

            return dst;
        }
    }
}
