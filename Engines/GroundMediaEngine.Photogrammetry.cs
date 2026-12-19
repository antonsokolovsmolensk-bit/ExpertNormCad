using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ExpertNormCAD.Core;
using SkiaSharp;

namespace ExpertNormCAD.Engines
{
    /// <summary>Один полевой выезд наземной съёмки: папка, день, набор кадров.</summary>
    public sealed class GroundSession
    {
        public string Folder { get; set; } = string.Empty;

        /// <summary>Короткое имя папки выезда (для списков).</summary>
        public string Title => System.IO.Path.GetFileName(Folder.TrimEnd('\\', '/'));

        public DateTime Day { get; set; }
        public DateTime FirstShot { get; set; }
        public DateTime LastShot { get; set; }
        public List<FieldMediaItem> Frames { get; set; } = new List<FieldMediaItem>();
        public int PanoramaCount { get; set; }
        public int WideCount { get; set; }
        public int VideoCount { get; set; }
        public string SourceKind { get; set; } = "GoPro";

        public int Count => Frames.Count;
        public double DurationMinutes => Math.Max(0, (LastShot - FirstShot).TotalMinutes);

        public string Summary =>
            $"{Day:dd.MM.yyyy} · {Folder} · кадров {Count} " +
            $"(широкий угол {WideCount}, панорам {PanoramaCount}, видео {VideoCount}) · " +
            $"{FirstShot:HH:mm}–{LastShot:HH:mm} ({DurationMinutes:F0} мин)";
    }

    /// <summary>
    /// Наземная съёмка GoPro / Insta360. Полностью отдельный модуль: не использует и не меняет
    /// надирный конвейер БПЛА, поэтому ортофотопланы остаются нетронутыми.
    /// Задача этого слоя — собрать состав выездов и разложить кадры на «широкий угол» и «панорамы 360°».
    /// </summary>
    public static partial class GroundMediaEngine
    {
        private static readonly string[] VideoExtensions = { ".mp4", ".360", ".lrv" };
        private static readonly string[] PhotoExtensions = { ".jpg", ".jpeg", ".insp", ".png", ".webp" };

        public static List<GroundSession> Sessions { get; } = new List<GroundSession>();

        /// <summary>Признаки наземной съёмки в пути: GoPro, Insta360, панорамы, обходы.</summary>
        public static bool LooksLikeGroundMedia(FieldMediaItem item)
        {
            if (string.Equals(item.MediaType, "БПЛА", StringComparison.OrdinalIgnoreCase))
                return false;

            if (string.Equals(item.MediaType, "Insta360", StringComparison.OrdinalIgnoreCase))
                return true;

            string low = (item.FilePath ?? string.Empty).ToLowerInvariant();
            string fileName = Path.GetFileName(low);
            if (low.Contains("gopro") || low.Contains("insta") || low.Contains("360") ||
                low.Contains("gsbu") || low.Contains("hero") || low.Contains("обход") ||
                low.Contains("колод") || low.Contains("колоде") ||
                low.EndsWith(".insp", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("gopr", StringComparison.OrdinalIgnoreCase) ||
                fileName.StartsWith("gp01", StringComparison.OrdinalIgnoreCase))
                return true;

            string ext = Path.GetExtension(low);
            return VideoExtensions.Contains(ext) || low.Contains("100gopro") || low.Contains("gopro_2026");
        }

        /// <summary>Собрать выезды из уже проиндексированной базы полевых материалов.</summary>
        public static int BuildSessions()
        {
            Sessions.Clear();

            // COLMAP должен получать только папки, оставленные пользователем включёнными
            // в фильтре «Фото и GoPro» текущего проекта. Глобальный DatabaseSessions —
            // это каталог всех известных выездов, а не список выбранных исходников.
            var frames = FieldMediaEngine.AllLoadedMedia
                .Where(m => !string.IsNullOrWhiteSpace(m.FilePath))
                .Where(m => File.Exists(m.FilePath))
                .Where(m => FieldMediaEngine.IsMediaFolderEnabled(m.FilePath))
                .Where(LooksLikeGroundMedia)
                .ToList();

            foreach (var group in frames.GroupBy(
                m => (Path.GetDirectoryName(m.FilePath) ?? string.Empty).TrimEnd('\\', '/'),
                StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(group.Key)) continue;
                var ordered = group.OrderBy(GetShotTime).ToList();
                if (ordered.Count == 0) continue;

                var session = new GroundSession
                {
                    Folder = group.Key,
                    Frames = ordered,
                    Day = GetShotTime(ordered[0]).Date,
                    FirstShot = GetShotTime(ordered.First()),
                    LastShot = GetShotTime(ordered.Last())
                };

                foreach (var m in ordered)
                {
                    string ext = Path.GetExtension(m.FilePath).ToLowerInvariant();
                    if (VideoExtensions.Contains(ext)) { session.VideoCount++; continue; }
                    if (IsPanoramaFile(m)) session.PanoramaCount++;
                    else session.WideCount++;
                }

                Sessions.Add(session);
            }

            Sessions.Sort((a, b) => b.Day.CompareTo(a.Day));

            try
            {
                SessionBlackBoxLogger.Log("GoPro",
                    $"Выезды для COLMAP: {Sessions.Count}; только активные папки текущего проекта; " +
                    $"кадров в выбранных папках: {Sessions.Sum(s => s.Count)}; " +
                    $"глобальные записи базы не добавлялись.");
            }
            catch { }

            return Sessions.Count;
        }

        /// <summary>
        /// Подхватывает GPX/CSV из папки выбранного наземного выезда до чтения координат кадров.
        /// Треки заменяются по SourceFilePath, исходные файлы не изменяются.
        /// </summary>
        public static int LoadExternalGpsTracksFromFolder(string folder, bool recursive = true)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                return 0;

            int loaded = 0;
            try
            {
                var files = Directory.EnumerateFiles(folder, "*.*",
                    recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
                    .Where(f => f.EndsWith(".gpx", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                    .ToList();

                foreach (string path in files)
                {
                    try
                    {
                        var track = path.EndsWith(".gpx", StringComparison.OrdinalIgnoreCase)
                            ? ParseGpxTrack(path)
                            : ParseCsvTrack(path);
                        if (track == null || track.Samples.Count < 2)
                        {
                            SessionBlackBoxLogger.Log("GoPro", $"GPS-трек {Path.GetFileName(path)} не прочитан или содержит меньше двух точек.");
                            continue;
                        }

                        Tracks.RemoveAll(t => string.Equals(t.SourceFilePath, track.SourceFilePath, StringComparison.OrdinalIgnoreCase));
                        Tracks.Add(track);
                        loaded++;
                    }
                    catch (Exception ex)
                    {
                        SessionBlackBoxLogger.Log("GoPro", $"Ошибка чтения GPS-трека {Path.GetFileName(path)}: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                SessionBlackBoxLogger.Log("GoPro", $"Не удалось просканировать GPS-треки в {folder}: {ex.Message}");
            }

            if (loaded > 0)
                SessionBlackBoxLogger.Log("GoPro", $"Из папки выезда загружено GPS-треков GPX/CSV: {loaded}.");
            return loaded;
        }

        /// <summary>Панорама — по расширению или по соотношению сторон 2:1 (equirect).</summary>
        public static bool IsPanoramaFile(FieldMediaItem item)
        {
            string low = (item.FilePath ?? string.Empty).ToLowerInvariant();
            if (low.EndsWith(".360") || low.EndsWith(".insp")) return true;

            string ext = Path.GetExtension(low);
            if (!PhotoExtensions.Contains(ext)) return false;

            try
            {
                using var codec = SKCodec.Create(item.FilePath);
                if (codec == null) return false;
                int w = codec.Info.Width, h = codec.Info.Height;
                double ratio = h > 0 ? (double)w / h : 0.0;
                // 16:9 широкоугольное фото (1.78) не должно автоматически становиться сферой.
                // Для JPEG используем узкий допуск 2:1; .insp/.360 распознаются по расширению выше.
                return ratio >= 1.95 && ratio <= 2.05;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Краткая сводка по всем выездам для окна камералки.</summary>
        public static string BuildReport()
        {
            if (Sessions.Count == 0)
                return "Наземных выездов GoPro / Insta360 не найдено.\n\n" +
                       "Проверьте, что папка с кадрами проиндексирована через «+ GoPro/БПЛА», " +
                       "и что в пути есть признак gopro / insta / 360.";

            int totalFrames = Sessions.Sum(s => s.Count);
            int totalPanoramas = Sessions.Sum(s => s.PanoramaCount);
            int totalVideos = Sessions.Sum(s => s.VideoCount);

            var lines = new List<string>
            {
                $"Выездов: {Sessions.Count}, кадров всего: {totalFrames}, " +
                $"из них панорам 360°: {totalPanoramas}, видео: {totalVideos}",
                string.Empty
            };

            foreach (var s in Sessions.Take(25))
                lines.Add("  • " + s.Summary);

            if (Sessions.Count > 25)
                lines.Add($"  … и ещё {Sessions.Count - 25} выездов");

            lines.Add(string.Empty);
            lines.Add(totalPanoramas > 0
                ? "Панорамы 360° требуют нарезки на плоские ракурсы — следующий шаг движка."
                : "Панорам 360° нет: все кадры широкоугольные (OPENCV_FISHEYE).");

            return string.Join("\n", lines);
        }

        private static DateTime GetShotTime(FieldMediaItem item)
        {
            try
            {
                var t = PhotogrammetryEngine.ReadExifCaptureTime(item.FilePath);
                return t == default ? File.GetLastWriteTime(item.FilePath) : t;
            }
            catch
            {
                try { return File.GetLastWriteTime(item.FilePath); }
                catch { return DateTime.MinValue; }
            }
        }

        // ================= ОТДЕЛЬНЫЙ ПРОГОН COLMAP ДЛЯ НАЗЕМКИ =================
        // Всё ниже работает только с кадрами GoPro. Надирный конвейер БПЛА не вызывается,
        // поэтому ортофотопланы этими методами не затрагиваются.

        public static string LastOutputFolder { get; private set; } = string.Empty;
        public static string LastTieReport { get; private set; } = string.Empty;
        public static int LastRegisteredImages { get; private set; }
        public static int LastSparsePoints { get; private set; }

        /// <summary>
        /// Реконструкция наземного выезда: свои папки, модель OPENCV_FISHEYE, sequential_matcher.
        /// Панорамы 360° пока не участвуют — их нужно предварительно нарезать на плоские ракурсы.
        /// </summary>
        public static (bool Ok, string Message) RunReconstruction(GroundSession session, int maxFrames = 150, Action<string>? onProgress = null)
        {
            string configuredPath = AppSettingsManager.Current.PhotogrammetryExePath;
            string exePath = ResolveGroundColmapExecutable(configuredPath);
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                return (false, "Не найден COLMAP. Укажите путь к установленному COLMAP.bat или colmap.exe в Настройках.");

            // Keep the legacy sparse-only GoPro action serialized with the full GoPro and UAV pipelines.
            using var operationLease = GroundColmapProcessSupervisor.BeginOperation();

            var wide = session.Frames
                .Where(m => PhotoExtensions.Contains(Path.GetExtension(m.FilePath).ToLowerInvariant()))
                .Where(m => !IsPanoramaFile(m))
                .Take(Math.Max(3, maxFrames))
                .ToList();

            if (wide.Count < 3)
                return (false, "В выезде меньше 3 пригодных кадров (панорамы пока не используются).");

            string workDir = Path.Combine(Path.GetTempPath(), "ExpertNormCAD_GroundPanorama",
                $"{Sanitize(session.Folder)}_{DateTime.Now:HHmmss}");
            string imgDir = Path.Combine(workDir, "images");
            string dbPath = Path.Combine(workDir, "database.db");
            string sparseDir = Path.Combine(workDir, "sparse");
            string txtDir = Path.Combine(workDir, "sparse_txt");

            try
            {
                Directory.CreateDirectory(imgDir);
                Directory.CreateDirectory(sparseDir);
                Directory.CreateDirectory(txtDir);

                onProgress?.Invoke($"Подготовка {wide.Count} кадров наземной съёмки...");
                // COLMAP получает новые последовательные имена g_0001.jpg и т.п.
                // Номер такого файла не связан с номером исходного GOPR/GP/IMG-файла.
                // Сохраняем точное соответствие, чтобы геопривязка не подбирала чужой кадр по цифрам имени.
                var imageToSource = new Dictionary<string, FieldMediaItem>(StringComparer.OrdinalIgnoreCase);
                int idx = 1;
                foreach (var item in wide)
                {
                    using var src = SKBitmap.Decode(item.FilePath);
                    if (src == null) continue;
                    int targetW = Math.Min(2400, src.Width);
                    int targetH = (int)Math.Round(src.Height * ((double)targetW / src.Width));
                    using var resized = src.Resize(new SKImageInfo(targetW, targetH), SKSamplingOptions.Default);
                    if (resized == null) continue;

                    using var img = SKImage.FromBitmap(resized);
                    using var data = img.Encode(SKEncodedImageFormat.Jpeg, 92);
                    string outputName = $"g_{idx:D4}.jpg";
                    using (var fs = File.Create(Path.Combine(imgDir, outputName)))
                        data.SaveTo(fs);
                    imageToSource[outputName] = item;
                    idx++;
                }

                if (imageToSource.Count < 3)
                    return (false, $"После декодирования пригодно только {imageToSource.Count} кадров; для фотограмметрии нужно минимум 3.");

                onProgress?.Invoke("COLMAP [1/3]: поиск признаков (рыбий глаз OPENCV_FISHEYE)...");
                var r1 = RunColmap(exePath, $"feature_extractor --database_path \"{dbPath}\" --image_path \"{imgDir}\"" +
                                             " --ImageReader.camera_model OPENCV_FISHEYE --ImageReader.single_camera 1" +
                                             " --SiftExtraction.max_num_features 12000");
                if (!r1.Ok) return (false, $"Ошибка feature_extractor:\n{r1.Log}");

                onProgress?.Invoke("COLMAP [2/3]: связка последовательных кадров...");
                var r2 = RunColmap(exePath, $"sequential_matcher --database_path \"{dbPath}\" --SequentialMatching.overlap 20");
                if (!r2.Ok) return (false, $"Ошибка sequential_matcher:\n{r2.Log}");

                onProgress?.Invoke("COLMAP [3/3]: уравнивание и построение модели...");
                var r3 = RunColmap(exePath, $"mapper --database_path \"{dbPath}\" --image_path \"{imgDir}\" --output_path \"{sparseDir}\"");
                if (!r3.Ok) return (false, $"Ошибка mapper:\n{r3.Log}");

                var modelDir = Directory.GetDirectories(sparseDir)
                    .OrderByDescending(d => File.Exists(Path.Combine(d, "images.bin"))
                        ? new FileInfo(Path.Combine(d, "images.bin")).Length : 0)
                    .FirstOrDefault();
                if (modelDir == null) return (false, "Модель не построена: COLMAP не связал кадры.");

                RunColmap(exePath, $"model_converter --input_path \"{modelDir}\" --output_path \"{txtDir}\" --output_type TXT");

                LastOutputFolder = workDir;
                var (tieOk, tieMsg, registered, points) = TieSessionToDrawing(session, txtDir, imageToSource);
                LastRegisteredImages = registered;
                LastSparsePoints = points;
                LastTieReport = tieMsg;

                string tail = tieOk ? "" : "\n\n" + tieMsg;
                return (true, $"Наземная модель построена. Камер в модели: {registered}, точек: {points:N0}.\nПапка: {workDir}{tail}");
            }
            catch (Exception ex)
            {
                return (false, $"Ошибка наземной реконструкции: {ex.Message}");
            }
        }

        /// <summary>
        /// Привязка наземной модели к чертежу: сначала по GPS камер (если он есть у кадров),
        /// затем уточнение по опорным точкам съёмки (люки, углы, бордюры) медианой остатков.
        /// </summary>
        private static (bool Ok, string Message, int Registered, int Points) TieSessionToDrawing(
            GroundSession session, string txtDir, IReadOnlyDictionary<string, FieldMediaItem> imageToSource)
        {
            string imgsFile = Path.Combine(txtDir, "images.txt");
            string ptsFile = Path.Combine(txtDir, "points3D.txt");
            if (!File.Exists(imgsFile)) return (false, "Нет images.txt — модель не сохранена.", 0, 0);

            var cams = ReadCameraCenters(imgsFile);
            int points = File.Exists(ptsFile)
                ? File.ReadLines(ptsFile).Count(l => !l.StartsWith("#") && l.Trim().Length > 0)
                : 0;

            // GPS кадров: имя файла -> координаты МСК-25
            var gps = new Dictionary<string, (double E, double N)>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, cx, cy, cz) in cams)
            {
                string imageName = Path.GetFileName(name);
                if (!imageToSource.TryGetValue(imageName, out var item)) continue;
                if (Math.Abs(item.MskX) > 1000 && Math.Abs(item.MskY) > 1000)
                    gps[name] = (item.MskX, item.MskY);
            }

            if (gps.Count < 3)
                return (false,
                    $"Камер в модели: {cams.Count}, но у кадров нет GPS ({gps.Count} шт.) — по точкам съёмки " +
                    "посадить нечего. Нужна ручная привязка двумя-тремя точками чертежа.", cams.Count, points);

            // Подбор пары осей модели, дающей лучшую сходимость с GPS
            double bestRms = double.MaxValue;
            Func<double, double, double, double, (double E, double N)>? bestMap = null;
            int[][] axisPairs = { new[] { 0, 1 }, new[] { 0, 2 }, new[] { 1, 2 } };

            foreach (var pair in axisPairs)
            {
                var map = FitSimilarity(cams, gps, pair[0], pair[1], out double rms);
                if (map != null && rms < bestRms) { bestRms = rms; bestMap = map; }
            }

            if (bestMap == null || bestRms > 200.0)
                return (false, $"Не удалось совместить модель с GPS (СКО {bestRms:F0} м) — нужна ручная привязка.", cams.Count, points);

            // Уточнение по опорным точкам чертежа
            var cps = PhotogrammetryEngine.DxfControlPoints;
            var resE = new List<double>();
            var resN = new List<double>();
            double dx = 0, dy = 0;

            if (cps.Count > 0 && points > 0 && File.Exists(ptsFile))
            {
                var cloud = new List<(double E, double N)>();
                foreach (var line in File.ReadLines(ptsFile))
                {
                    if (line.StartsWith("#")) continue;
                    var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (p.Length < 4) continue;
                    if (!double.TryParse(p[1], NumberStyles.Any, CultureInfo.InvariantCulture, out double x)) continue;
                    if (!double.TryParse(p[2], NumberStyles.Any, CultureInfo.InvariantCulture, out double y)) continue;
                    var (me, mn) = bestMap(x, y, 0, 0);
                    cloud.Add((me, mn));
                }

                foreach (var cp in cps)
                {
                    if (cp.Z < -100 || cp.Z > 2000) continue;
                    double best = 400.0, be = 0, bn = 0; bool found = false;
                    foreach (var pt in cloud)
                    {
                        double d2 = (pt.E - cp.E) * (pt.E - cp.E) + (pt.N - cp.N) * (pt.N - cp.N);
                        if (d2 < best) { best = d2; be = pt.E; bn = pt.N; found = true; }
                    }
                    if (!found) continue;
                    resE.Add(be - cp.E);
                    resN.Add(bn - cp.N);
                }

                if (resE.Count >= 3)
                {
                    resE.Sort(); resN.Sort();
                    dx = -resE[resE.Count / 2];
                    dy = -resN[resN.Count / 2];
                }
            }

            string gcpNote = resE.Count >= 3
                ? $"Опорные точки съёмки: {resE.Count} из {cps.Count}, поправка ΔE={dx:F2} м, ΔN={dy:F2} м."
                : $"Опорные точки не пригодились (совпало {resE.Count} из {cps.Count}) — посадка только по GPS.";

            return (true, $"Модель совмещена с чертежом по GPS камер (СКО {bestRms:F1} м). {gcpNote}", cams.Count, points);
        }

        private static List<(string Name, double X, double Y, double Z)> ReadCameraCenters(string imagesTxt)
        {
            var result = new List<(string, double, double, double)>();
            var lines = File.ReadLines(imagesTxt)
                .Where(l => !l.StartsWith("#") && l.Trim().Length > 0)
                .ToArray();

            for (int i = 0; i + 1 < lines.Length; i += 2)
            {
                var p = lines[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (p.Length < 10) continue;
                if (!double.TryParse(p[1], NumberStyles.Any, CultureInfo.InvariantCulture, out double qw)) continue;
                if (!double.TryParse(p[2], NumberStyles.Any, CultureInfo.InvariantCulture, out double qx)) continue;
                if (!double.TryParse(p[3], NumberStyles.Any, CultureInfo.InvariantCulture, out double qy)) continue;
                if (!double.TryParse(p[4], NumberStyles.Any, CultureInfo.InvariantCulture, out double qz)) continue;
                if (!double.TryParse(p[5], NumberStyles.Any, CultureInfo.InvariantCulture, out double tx)) continue;
                if (!double.TryParse(p[6], NumberStyles.Any, CultureInfo.InvariantCulture, out double ty)) continue;
                if (!double.TryParse(p[7], NumberStyles.Any, CultureInfo.InvariantCulture, out double tz)) continue;

                double r00 = 1 - 2 * (qy * qy + qz * qz), r01 = 2 * (qx * qy - qw * qz), r02 = 2 * (qx * qz + qw * qy);
                double r10 = 2 * (qx * qy + qw * qz), r11 = 1 - 2 * (qx * qx + qz * qz), r12 = 2 * (qy * qz - qw * qx);
                double r20 = 2 * (qx * qz - qw * qy), r21 = 2 * (qy * qz + qw * qx), r22 = 1 - 2 * (qx * qx + qy * qy);

                double cx = -(r00 * tx + r10 * ty + r20 * tz);
                double cy = -(r01 * tx + r11 * ty + r21 * tz);
                double cz = -(r02 * tx + r12 * ty + r22 * tz);
                result.Add((Path.GetFileName(p[9]), cx, cy, cz));
            }

            return result;
        }

        /// <summary>Подобие в плоскости выбранных осей модели против GPS-координат камер.</summary>
        private static Func<double, double, double, double, (double E, double N)>? FitSimilarity(
            List<(string Name, double X, double Y, double Z)> cams,
            Dictionary<string, (double E, double N)> gps,
            int ax1, int ax2, out double rms)
        {
            rms = double.MaxValue;
            var pairs = new List<(double a, double b, double E, double N)>();
            foreach (var c in cams)
            {
                if (!gps.TryGetValue(c.Name, out var g)) continue;
                double a = ax1 == 0 ? c.X : (ax1 == 1 ? c.Y : c.Z);
                double b = ax2 == 0 ? c.X : (ax2 == 1 ? c.Y : c.Z);
                pairs.Add((a, b, g.E, g.N));
            }
            if (pairs.Count < 3) return null;

            double mA = pairs.Average(p => p.a), mB = pairs.Average(p => p.b);
            double mE = pairs.Average(p => p.E), mN = pairs.Average(p => p.N);

            double sumAA = 0, sumAE = 0, sumAN = 0;
            foreach (var p in pairs)
            {
                double da = p.a - mA, db = p.b - mB, de = p.E - mE, dn = p.N - mN;
                sumAA += da * da + db * db;
                sumAE += da * de + db * dn;
                sumAN += da * dn - db * de;
            }
            if (sumAA < 1e-9) return null;

            double sa = sumAE / sumAA, sb = sumAN / sumAA;
            double errSum = 0;
            foreach (var p in pairs)
            {
                double da = p.a - mA, db = p.b - mB;
                double pe = mE + sa * da - sb * db;
                double pn = mN + sb * da + sa * db;
                errSum += (pe - p.E) * (pe - p.E) + (pn - p.N) * (pn - p.N);
            }
            rms = Math.Sqrt(errSum / pairs.Count);

            return (x, y, _, __) =>
            {
                double a = ax1 == 0 ? x : (ax1 == 1 ? y : 0);
                double b = ax2 == 0 ? x : (ax2 == 1 ? y : 0);
                double da = a - mA, db = b - mB;
                return (mE + sa * da - sb * db, mN + sb * da + sa * db);
            };
        }

        private static int ParseFrameNumber(string fileName)
        {
            var m = System.Text.RegularExpressions.Regex.Match(fileName, "(\\d+)(?=\\D*$)");
            if (m.Success && int.TryParse(m.Groups[1].Value, out int n)) return n;
            return -1;
        }

        private static string Sanitize(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return string.IsNullOrWhiteSpace(name) ? "ground" : name;
        }

        private static string ResolveGroundColmapExecutable(string? configuredPath)
        {
            if (string.IsNullOrWhiteSpace(configuredPath))
                return string.Empty;

            string fullPath;
            try { fullPath = Path.GetFullPath(configuredPath.Trim().Trim('"')); }
            catch { return string.Empty; }
            if (!File.Exists(fullPath))
                return string.Empty;

            string extension = Path.GetExtension(fullPath);
            if (extension.Equals(".bat", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase))
            {
                string directory = Path.GetDirectoryName(fullPath) ?? string.Empty;
                string? nativeCli = new[]
                {
                    Path.Combine(directory, "bin", "colmap.exe"),
                    Path.Combine(directory, "colmap.exe")
                }.FirstOrDefault(File.Exists);
                return nativeCli ?? fullPath;
            }

            return fullPath;
        }

        private static (bool Ok, string Log) RunColmap(string exePath, string args)
        {
            try
            {
                bool isCommandScript =
                    Path.GetExtension(exePath).Equals(".bat", StringComparison.OrdinalIgnoreCase) ||
                    Path.GetExtension(exePath).Equals(".cmd", StringComparison.OrdinalIgnoreCase);
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = isCommandScript
                        ? (Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe")
                        : exePath,
                    WorkingDirectory = Path.GetDirectoryName(exePath) ?? Environment.CurrentDirectory,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                if (isCommandScript)
                {
                    psi.ArgumentList.Add("/d");
                    psi.ArgumentList.Add("/s");
                    psi.ArgumentList.Add("/c");
                    psi.ArgumentList.Add($"\\"{exePath}\\" {args}");
                }
                else
                {
                    psi.Arguments = args;
                }

                using var proc = System.Diagnostics.Process.Start(psi);
                if (proc == null) return (false, "Не удалось запустить COLMAP.");
                GroundColmapProcessSupervisor.Register(proc);
                ComputerPerformanceMonitor.RegisterHeavyChild(proc);
                try
                {
                    var log = new System.Text.StringBuilder();
                    proc.OutputDataReceived += (_, e) => { if (e.Data != null) log.AppendLine(e.Data); };
                    proc.ErrorDataReceived += (_, e) => { if (e.Data != null) log.AppendLine(e.Data); };
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();
                    proc.WaitForExit();

                    string tail = log.ToString();
                    if (tail.Length > 500) tail = tail.Substring(tail.Length - 500);
                    return (proc.ExitCode == 0, tail);
                }
                finally
                {
                    ComputerPerformanceMonitor.UnregisterHeavyChild(proc);
                    GroundColmapProcessSupervisor.Unregister(proc);
                }
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }
    }
}
