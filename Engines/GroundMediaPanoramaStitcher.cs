using ExpertNormCAD.Core;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Engines
{
    public static partial class GroundMediaEngine
    {
        /// <summary>
        /// Автономная сшивка серии панорам 360° (GoPro MAX / Insta360) за один день/выезд
        /// в единое сплошное изображение объекта. Надирный конвейер БПЛА не затрагивается.
        /// </summary>
        public static (bool Ok, string OutputPath, string Message) StitchSingleDayPanoramasToObject(
            string sessionFolderOrAnyFile,
            UnifiedProjectModel project,
            ProgressCallback? onProgress = null)
        {
            string folder = File.Exists(sessionFolderOrAnyFile)
                ? (Path.GetDirectoryName(sessionFolderOrAnyFile) ?? string.Empty)
                : sessionFolderOrAnyFile;

            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                return (false, string.Empty, "Папка выезда GoPro / Insta360 не найдена.");

            int gpsTracksLoaded = LoadExternalGpsTracksFromFolder(folder);
            onProgress?.Invoke($"Поиск панорам 360° (GPX/CSV загружено: {gpsTracksLoaded}) и фильтрация по одному дню...");

            var sourcePaths = Directory.EnumerateFiles(folder, "*.*", SearchOption.TopDirectoryOnly)
                .Where(f =>
                {
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    if (ext is not (".jpg" or ".jpeg" or ".insp")) return false;
                    string low = Path.GetFileName(f).ToLowerInvariant();
                    if (low.Contains("dji") || low.Contains("полет") || low.Contains("полёт") ||
                        low.Contains("ortho_") || low.StartsWith("objectpanorama_"))
                        return false;
                    try { return new FileInfo(f).Length > 250_000; } catch { return false; }
                })
                .ToList();

            var candidates = new List<GroundPanoramaFrame>();
            foreach (string sourcePath in sourcePaths)
            {
                string imagePath = sourcePath;
                if (Path.GetExtension(sourcePath).Equals(".insp", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        string cacheDir = Path.Combine(FieldMediaEngine.GetUnifiedDatabaseRoot(), "ConvertedInsta360", Path.GetFileName(folder));
                        imagePath = Insta360ToGoProPanoConverter.ConvertInspToGoProJpg(sourcePath, cacheDir, true);
                    }
                    catch (Exception ex)
                    {
                        SessionBlackBoxLogger.Log("GoPro", $"Не удалось преобразовать Insta360 .insp {Path.GetFileName(sourcePath)}: {ex.Message}");
                        continue;
                    }
                }

                var meta = ReadPanoramaOrPhotoMetadata(imagePath, Tracks) ?? new GroundPanoramaFrame
                {
                    FilePath = imagePath,
                    FileName = Path.GetFileName(imagePath),
                    CapturedAtUtc = PhotogrammetryEngine.ReadExifCaptureTime(imagePath).ToUniversalTime()
                };
                if (meta.IsEquirectangular360 ||
                    meta.FileName.Contains("360", StringComparison.OrdinalIgnoreCase) ||
                    meta.FileName.StartsWith("GS", StringComparison.OrdinalIgnoreCase) ||
                    meta.FileName.StartsWith("IMG_", StringComparison.OrdinalIgnoreCase))
                    candidates.Add(meta);
            }

            if (candidates.Count < 2)
                return (false, string.Empty, "В выбранном выезде найдено меньше 2 панорам GoPro / Insta360.");

            var singleDayGroup = candidates
                .GroupBy(c => c.CapturedAtUtc.ToLocalTime().Date)
                .OrderByDescending(g => g.Count())
                .ThenByDescending(g => g.Key)
                .First();

            DateTime targetDay = singleDayGroup.Key;
            var dayFrames = singleDayGroup
                .OrderBy(f => f.CapturedAtUtc)
                .ThenBy(f => f.FileName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var filteredFrames = new List<GroundPanoramaFrame>();
            foreach (var fr in dayFrames)
            {
                if (filteredFrames.Count == 0)
                {
                    filteredFrames.Add(fr);
                    continue;
                }

                var prev = filteredFrames[^1];
                double dist = (Math.Abs(fr.MskE) > 100 && Math.Abs(prev.MskE) > 100)
                    ? Hypot(fr.MskE - prev.MskE, fr.MskN - prev.MskN)
                    : 5.0;
                if (dist >= 1.5) filteredFrames.Add(fr);
            }

            if (filteredFrames.Count < 2)
                filteredFrames = dayFrames.Take(Math.Min(40, dayFrames.Count)).ToList();

            if (filteredFrames.Count > 45)
            {
                int step = (int)Math.Ceiling(filteredFrames.Count / 45.0);
                filteredFrames = filteredFrames.Where((_, idx) => idx % step == 0).ToList();
            }

            onProgress?.Invoke($"Подготовка {filteredFrames.Count} панорам за {targetDay:dd.MM.yyyy} (выравнивание курса, обрезка зенита/надира)...");

            var preparedMats = new List<Mat>();
            try
            {
                double baseYaw = filteredFrames[0].PoseHeadingDeg;
                foreach (var frame in filteredFrames)
                {
                    using var raw = Cv2.ImRead(frame.FilePath, ImreadModes.Color);
                    if (raw.Empty()) continue;

                    int targetW = Math.Min(2400, raw.Width);
                    int targetH = Math.Max(400, (int)Math.Round(raw.Height * ((double)targetW / raw.Width)));
                    using var resized = new Mat();
                    Cv2.Resize(raw, resized, new OpenCvSharp.Size(targetW, targetH), 0, 0, InterpolationFlags.Area);

                    double deltaYaw = ((frame.PoseHeadingDeg - baseYaw) % 360.0 + 360.0) % 360.0;
                    int shiftPx = (int)Math.Round((deltaYaw / 360.0) * resized.Width);
                    using var aligned = ShiftHorizontalCircular(resized, shiftPx);

                    int cropTop = (int)(aligned.Height * 0.15);
                    int cropH = Math.Max(100, aligned.Height - cropTop * 2);
                    var roi = new OpenCvSharp.Rect(0, cropTop, aligned.Width, cropH);
                    preparedMats.Add(new Mat(aligned, roi).Clone());
                }

                if (preparedMats.Count < 2)
                    return (false, string.Empty, "Не удалось декодировать панорамы для склейки.");

                onProgress?.Invoke($"Сшивка {preparedMats.Count} панорам в единое изображение объекта...");
                using var stitched = StitchPreparedStrips(preparedMats);
                if (stitched == null || stitched.Empty())
                    return (false, string.Empty, "Не удалось выполнить сшивку панорам.");

                string outDir = Path.Combine(FieldMediaEngine.GetUnifiedDatabaseRoot(), "StitchedObjects_360");
                Directory.CreateDirectory(outDir);
                string outPath = Path.Combine(outDir, $"ObjectPanorama_{targetDay:yyyyMMdd}_{DateTime.Now:HHmmss}.jpg");

                Cv2.ImWrite(outPath, stitched, new ImageEncodingParam(ImwriteFlags.JpegQuality, 93));

                // Полоса маршрута (шире 2.4:1) — это не сфера: XMP equirect не пишем,
                // иначе просмотрщик попытается завернуть её в 360°.
                bool isStrip = (double)stitched.Width / Math.Max(1, stitched.Height) > 2.4;
                if (!isStrip)
                    InjectEquirectangularXmp(outPath, stitched.Width, stitched.Height);

                var anchor = filteredFrames[filteredFrames.Count / 2];
                AddOrReplacePanorama(new GroundPanoramaFrame
                {
                    FilePath = outPath,
                    FileName = $"[Сшитый объект {targetDay:dd.MM.yyyy}] {Path.GetFileName(outPath)}",
                    CameraModel = $"GoPro/Insta360 Сшивка ({preparedMats.Count} панорам)",
                    IsEquirectangular360 = !isStrip,
                    IsLinearStripPanorama = isStrip,
                    CapturedAtUtc = anchor.CapturedAtUtc,
                    Lat = anchor.Lat,
                    Lon = anchor.Lon,
                    AltitudeM = anchor.AltitudeM,
                    MskE = anchor.MskE,
                    MskN = anchor.MskN,
                    PoseHeadingDeg = isStrip ? 0.0 : baseYaw
                });

                RefreshMsk25AndStationing(project);

                return (true, outPath,
                    $"Сшито одно изображение объекта за {targetDay:dd.MM.yyyy} из {preparedMats.Count} панорам ({stitched.Width}×{stitched.Height} px).");
            }
            catch (Exception ex)
            {
                return (false, string.Empty, "Ошибка сшивки панорам: " + ex.Message);
            }
            finally
            {
                foreach (var m in preparedMats) m.Dispose();
            }
        }


        /// <summary>
        /// Вписывает XMP-блок GPano (equirectangular) в JPEG без перекодирования,
        /// чтобы панораму можно было открыть как сферическую 360°.
        /// </summary>
        private static void InjectEquirectangularXmp(string jpegPath, int width, int height)
        {
            try
            {
                byte[] jpeg = File.ReadAllBytes(jpegPath);
                if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8) return;

                string xmp =
                    "<?xpacket begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>" +
                    "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\">" +
                    "<rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
                    "<rdf:Description xmlns:GPano=\"http://ns.google.com/photos/1.0/panorama/\" " +
                    "GPano:ProjectionType=\"equirectangular\" " +
                    $"GPano:FullPanoWidthPixels=\"{width}\" GPano:FullPanoHeightPixels=\"{height}\" " +
                    $"GPano:CroppedAreaImageWidthPixels=\"{width}\" GPano:CroppedAreaImageHeightPixels=\"{height}\" " +
                    "GPano:CroppedAreaLeftPixels=\"0\" GPano:CroppedAreaTopPixels=\"0\"/>" +
                    "</rdf:RDF></x:xmpmeta>" +
                    "<?xpacket end=\"w\"?>";

                byte[] ns = Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0");
                byte[] payload = Encoding.UTF8.GetBytes(xmp);
                int segLen = payload.Length + ns.Length + 2;
                if (segLen > 65530) return;

                using var ms = new MemoryStream(jpeg.Length + segLen + 4);
                ms.Write(jpeg, 0, 2);                 // SOI
                ms.WriteByte(0xFF);                   // APP1
                ms.WriteByte(0xE1);
                ms.WriteByte((byte)(segLen >> 8));
                ms.WriteByte((byte)(segLen & 0xFF));
                ms.Write(ns, 0, ns.Length);
                ms.Write(payload, 0, payload.Length);
                ms.Write(jpeg, 2, jpeg.Length - 2);
                File.WriteAllBytes(jpegPath, ms.ToArray());
            }
            catch { }
        }

        private static Mat ShiftHorizontalCircular(Mat src, int shiftX)
        {
            int w = src.Width;
            shiftX = ((shiftX % w) + w) % w;
            if (shiftX == 0) return src.Clone();

            var dst = new Mat(src.Size(), src.Type());
            int rightPart = w - shiftX;

            using (var srcLeft = new Mat(src, new OpenCvSharp.Rect(0, 0, rightPart, src.Height)))
            using (var dstRight = new Mat(dst, new OpenCvSharp.Rect(shiftX, 0, rightPart, src.Height)))
                srcLeft.CopyTo(dstRight);

            using (var srcRight = new Mat(src, new OpenCvSharp.Rect(rightPart, 0, shiftX, src.Height)))
            using (var dstLeft = new Mat(dst, new OpenCvSharp.Rect(0, 0, shiftX, src.Height)))
                srcRight.CopyTo(dstLeft);

            return dst;
        }

        private static Mat? StitchPreparedStrips(List<Mat> strips)
        {
            // Режим 1: линейная сшивка вдоль проезда/прохода
            try
            {
                using var stitcherScans = Stitcher.Create(Stitcher.Mode.Scans);
                stitcherScans.PanoConfidenceThresh = 0.65;
                var pano = new Mat();
                if (stitcherScans.Stitch(strips, pano) == Stitcher.Status.OK && !pano.Empty())
                    return CropBlackBorders(pano);
                pano.Dispose();
            }
            catch { }

            // Режим 2: сферическая сшивка вокруг сооружения/узла
            try
            {
                using var stitcherPano = Stitcher.Create(Stitcher.Mode.Panorama);
                stitcherPano.PanoConfidenceThresh = 0.65;
                var pano = new Mat();
                if (stitcherPano.Stitch(strips, pano) == Stitcher.Status.OK && !pano.Empty())
                    return CropBlackBorders(pano);
                pano.Dispose();
            }
            catch { }

            // Режим 3: гарантированная линейная склейка с альфа-смешиванием швов
            return StitchLinearWithFeatherBlend(strips);
        }

        private static Mat StitchLinearWithFeatherBlend(List<Mat> strips)
        {
            int h = strips[0].Height;
            int w = strips[0].Width;
            int overlap = Math.Max(40, (int)(w * 0.18));
            int stepX = w - overlap;
            int totalW = w + stepX * (strips.Count - 1);
            var canvas = new Mat(h, totalW, MatType.CV_8UC3, Scalar.All(0));

            using (var firstRoi = new Mat(canvas, new OpenCvSharp.Rect(0, 0, w, h)))
                strips[0].CopyTo(firstRoi);

            for (int i = 1; i < strips.Count; i++)
            {
                int xStart = i * stepX;
                var cur = strips[i];

                for (int col = 0; col < overlap; col++)
                {
                    double alpha = (double)col / overlap;
                    double beta = 1.0 - alpha;
                    using var dstCol = canvas.Col(xStart + col);
                    using var srcCol = cur.Col(col);
                    Cv2.AddWeighted(dstCol, beta, srcCol, alpha, 0.0, dstCol);
                }

                int remW = w - overlap;
                using var srcRem = new Mat(cur, new OpenCvSharp.Rect(overlap, 0, remW, h));
                using var dstRem = new Mat(canvas, new OpenCvSharp.Rect(xStart + overlap, 0, remW, h));
                srcRem.CopyTo(dstRem);
            }

            return canvas;
        }

        private static Mat CropBlackBorders(Mat src)
        {
            using var gray = new Mat();
            Cv2.CvtColor(src, gray, ColorConversionCodes.BGR2GRAY);
            using var mask = new Mat();
            Cv2.Threshold(gray, mask, 2, 255, ThresholdTypes.Binary);
            var rect = Cv2.BoundingRect(mask);
            if (rect.Width < 100 || rect.Height < 100) return src;

            var cropped = new Mat(src, rect).Clone();
            src.Dispose();
            return cropped;
        }
    }
}
