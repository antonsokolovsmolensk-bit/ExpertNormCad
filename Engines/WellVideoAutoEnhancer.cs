using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    public sealed class ExtractedWellFrame
    {
        public double TimeSec { get; set; }
        public double SharpnessScore { get; set; }
        public double Brightness { get; set; }
        public string ImagePath { get; set; } = string.Empty;
        public string Caption { get; set; } = string.Empty;
    }

    /// <summary>
    /// Автоматическая обработка видео ревизии колодцев:
    /// 1) выравнивание освещения в тёмной шахте без засвета от фонаря (CLAHE в LAB);
    /// 2) повышение контурной резкости (Unsharp Mask);
    /// 3) автоотбор самых чётких кадров без смаза и темноты по дисперсии Лапласа.
    /// </summary>
    public static class WellVideoAutoEnhancer
    {
        public static Mat EnhanceDarkShaftFrame(Mat srcBgr)
        {
            if (srcBgr.Empty()) return srcBgr.Clone();

            // 1. CLAHE только по каналу яркости L — цвета труб и кабелей не искажаются
            using var lab = new Mat();
            Cv2.CvtColor(srcBgr, lab, ColorConversionCodes.BGR2Lab);

            var channels = Cv2.Split(lab);
            try
            {
                using var clahe = Cv2.CreateCLAHE(clipLimit: 2.8, tileGridSize: new Size(8, 8));
                clahe.Apply(channels[0], channels[0]);

                using var mergedLab = new Mat();
                Cv2.Merge(channels, mergedLab);

                using var litBgr = new Mat();
                Cv2.CvtColor(mergedLab, litBgr, ColorConversionCodes.Lab2BGR);

                // 2. Мягкий Unsharp Mask для читаемости стыков, скоб и маркировки труб
                using var blurred = new Mat();
                Cv2.GaussianBlur(litBgr, blurred, new Size(0, 0), 1.6);

                var sharpened = new Mat();
                Cv2.AddWeighted(litBgr, 1.38, blurred, -0.38, 0.0, sharpened);
                return sharpened;
            }
            finally
            {
                foreach (var ch in channels) ch.Dispose();
            }
        }

        public static List<ExtractedWellFrame> ExtractBestFrames(
            string videoPath,
            string outputFolder,
            int maxFrames = 6,
            bool applyEnhancement = true)
        {
            var results = new List<ExtractedWellFrame>();
            if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
                return results;

            Directory.CreateDirectory(outputFolder);

            using var capture = new VideoCapture(videoPath);
            if (!capture.IsOpened()) return results;

            double fps = capture.Fps > 1 ? capture.Fps : 25.0;
            int totalFrames = (int)capture.FrameCount;
            if (totalFrames <= 0) return results;

            // Шаг сканирования ~0.45 сек
            int stepFrames = Math.Max(1, (int)Math.Round(fps * 0.45));
            var candidates = new List<(int FrameIdx, double TimeSec, double Sharpness, double Brightness)>();

            using var frame = new Mat();
            using var gray = new Mat();
            using var lap = new Mat();

            for (int idx = 0; idx < totalFrames; idx += stepFrames)
            {
                capture.Set(VideoCaptureProperties.PosFrames, idx);
                if (!capture.Read(frame) || frame.Empty()) continue;

                Cv2.CvtColor(frame, gray, ColorConversionCodes.BGR2GRAY);
                Scalar meanScalar = Cv2.Mean(gray);
                double brightness = meanScalar.Val0;

                // Отсекаем закрытый люк (чернота) и слепящий выход на солнце
                if (brightness < 18.0 || brightness > 242.0) continue;

                Cv2.Laplacian(gray, lap, MatType.CV_64F);
                Cv2.MeanStdDev(lap, out _, out Scalar stdDev);
                double sharpness = stdDev.Val0 * stdDev.Val0;

                candidates.Add((idx, idx / fps, sharpness, brightness));
            }

            if (candidates.Count == 0) return results;

            // Зоны ролика: горловина, шахта/врезки, лоток — берём самый резкий кадр из каждой
            double duration = totalFrames / fps;
            double bucketSpan = Math.Max(1.0, duration / Math.Max(1, maxFrames));
            var picked = new List<(int FrameIdx, double TimeSec, double Sharpness, double Brightness)>();

            for (int b = 0; b < maxFrames; b++)
            {
                double t0 = b * bucketSpan;
                double t1 = (b + 1) * bucketSpan;

                var bestInBucket = candidates
                    .Where(c => c.TimeSec >= t0 && c.TimeSec < t1)
                    .OrderByDescending(c => c.Sharpness)
                    .FirstOrDefault();

                if (bestInBucket.Sharpness > 0)
                    picked.Add(bestInBucket);
            }

            if (picked.Count == 0)
                picked = candidates.OrderByDescending(c => c.Sharpness).Take(maxFrames).OrderBy(c => c.TimeSec).ToList();

            string[] defaultZones =
            {
                "Горловина и люк", "Стенки шахты / скобы", "Врезки труб / кабелей",
                "Лоток и дно колодца", "Узел сопряжения", "Общий вид"
            };

            for (int i = 0; i < picked.Count; i++)
            {
                var item = picked[i];
                capture.Set(VideoCaptureProperties.PosFrames, item.FrameIdx);
                if (!capture.Read(frame) || frame.Empty()) continue;

                using var processed = applyEnhancement ? EnhanceDarkShaftFrame(frame) : frame.Clone();
                string fileName = $"WellFrame_{i + 1:D2}_{item.TimeSec:F1}s.jpg";
                string savePath = Path.Combine(outputFolder, fileName);
                Cv2.ImWrite(savePath, processed, new ImageEncodingParam(ImwriteFlags.JpegQuality, 92));

                results.Add(new ExtractedWellFrame
                {
                    TimeSec = item.TimeSec,
                    SharpnessScore = item.Sharpness,
                    Brightness = item.Brightness,
                    ImagePath = savePath,
                    Caption = $"{defaultZones[i % defaultZones.Length]} ({TimeSpan.FromSeconds(item.TimeSec):mm\\:ss})"
                });
            }

            return results;
        }
    }
}
