using OpenCvSharp;
using OpenCvSharp.Features2D;
using System;
using System.Collections.Generic;
using System.Linq;


namespace FrankenPlan
{
    public class StitchEngine
    {
        public List<SchemaFragment> LoadFragmentsFromFiles(IEnumerable<string> paths, int dpi = 200)
        {
            var list = DocumentLoader.LoadAll(paths, dpi);
            foreach (var frag in list)
            {
                if (frag.Image.Width > 100 && frag.Image.Height > 100)
                {
                    int margin = 12;
                    var roi = new Rect(margin, margin, frag.Image.Width - margin * 2, frag.Image.Height - margin * 2);
                    Mat cropped = new Mat(frag.Image, roi).Clone();
                    frag.Image.Dispose();
                    frag.Image = cropped;
                }
            }
            return list;
        }

        public Mat RotateImage90(Mat source, int angle)
        {
            Mat dst = new Mat();
            if (angle == 90) Cv2.Rotate(source, dst, RotateFlags.Rotate90Clockwise);
            else if (angle == 180) Cv2.Rotate(source, dst, RotateFlags.Rotate180);
            else if (angle == 270) Cv2.Rotate(source, dst, RotateFlags.Rotate90Counterclockwise);
            else dst = source.Clone();
            return dst;
        }

        // РАЗБИЕНИЕ БОЛЬШОГО ПЛАНА / PDF НА ОТДЕЛЬНЫЕ ЛИСТЫ ПО СЕТКЕ С УЧЁТОМ НАХЛЁСТА (0-100%)
        public List<SchemaFragment> SplitLargeImageIntoSheets(
            Mat bigPlan, string baseName, SheetFormatInfo? format, int dpi, double overlapPercent)
        {
            var sheets = new List<SchemaFragment>();
            if (bigPlan == null || bigPlan.Empty()) return sheets;

            var targetFmt = (format != null && format.WidthMm > 0)
                ? format
                : SheetFormatInfo.GetStandardFormats().First(f => f.Name.StartsWith("А3"));

            bool isLand = bigPlan.Width >= bigPlan.Height;
            var (tileW, tileH) = targetFmt.GetPixelSize(dpi, isLand);
            tileW = Math.Clamp(tileW, 400, bigPlan.Width);
            tileH = Math.Clamp(tileH, 400, bigPlan.Height);

            double overlapRatio = Math.Clamp(overlapPercent, 0.0, 90.0) / 100.0;
            int stepX = Math.Max(100, (int)Math.Round(tileW * (1.0 - overlapRatio)));
            int stepY = Math.Max(100, (int)Math.Round(tileH * (1.0 - overlapRatio)));

            int page = 1;
            for (int y = 0; y < bigPlan.Height; y += stepY)
            {
                int h = Math.Min(tileH, bigPlan.Height - y);
                if (h < tileH * 0.15 && page > 1) break;

                for (int x = 0; x < bigPlan.Width; x += stepX)
                {
                    int w = Math.Min(tileW, bigPlan.Width - x);
                    if (w < tileW * 0.15 && page > 1) break;

                    var roi = new Rect(x, y, w, h);
                    using var crop = new Mat(bigPlan, roi);

                    // Вырезаем на белый лист точного формата ГОСТ
                    Mat pageMat = new Mat(tileH, tileW, bigPlan.Type(), Scalar.All(255));
                    crop.CopyTo(new Mat(pageMat, new Rect(0, 0, w, h)));

                    sheets.Add(new SchemaFragment
                    {
                        SourceName = $"{baseName}_Лист_{page}",
                        Image = pageMat
                    });
                    page++;

                    if (x + tileW >= bigPlan.Width) break;
                }
                if (y + tileH >= bigPlan.Height) break;
            }

            return sheets;
        }

        // ИЗВЛЕЧЕНИЕ ОСОБЫХ ТОЧЕК С УЧЁТОМ ЦВЕТА ЛИНИЙ И ПОЛОСЫ НАХЛЁСТА (0-100%)
        private static void DetectColorLineFeatures(
            Mat bgrImage, SIFT detector, double overlapPercent,
            out KeyPoint[] keypoints, out Mat descriptors)
        {
            Mat[] channels = Cv2.Split(bgrImage);
            var allKp = new List<KeyPoint>();
            var descList = new List<Mat>();

            // Если задан процент наложения < 100%, ищем точки только в краевой полосе нахлёста
            double borderRatio = Math.Clamp(overlapPercent, 5.0, 100.0) / 100.0;
            int marginX = (int)(bgrImage.Width * borderRatio);
            int marginY = (int)(bgrImage.Height * borderRatio);

            for (int c = 0; c < 3; c++)
            {
                using var inv = new Mat();
                Cv2.BitwiseNot(channels[c], inv);

                var d = new Mat();
                detector.DetectAndCompute(inv, null, out KeyPoint[] kp, d);
                if (kp.Length > 0 && !d.Empty())
                {
                    if (borderRatio < 0.99)
                    {
                        var validIndices = new List<int>();
                        for (int i = 0; i < kp.Length; i++)
                        {
                            float x = kp[i].Pt.X;
                            float y = kp[i].Pt.Y;
                            bool inOverlapZone = x <= marginX || x >= (bgrImage.Width - marginX) ||
                                                 y <= marginY || y >= (bgrImage.Height - marginY);
                            if (inOverlapZone)
                                validIndices.Add(i);
                        }

                        if (validIndices.Count > 0)
                        {
                            var filteredDesc = new Mat(validIndices.Count, d.Cols, d.Type());
                            for (int row = 0; row < validIndices.Count; row++)
                            {
                                allKp.Add(kp[validIndices[row]]);
                                d.Row(validIndices[row]).CopyTo(filteredDesc.Row(row));
                            }
                            descList.Add(filteredDesc);
                        }
                        d.Dispose();
                    }
                    else
                    {
                        allKp.AddRange(kp);
                        descList.Add(d);
                    }
                }
                else
                {
                    d.Dispose();
                }
                channels[c].Dispose();
            }

            keypoints = allKp.ToArray();
            descriptors = new Mat();
            if (descList.Count > 0)
            {
                Cv2.VConcat(descList.ToArray(), descriptors);
                foreach (var d in descList) d.Dispose();
            }
        }
        public StitchResult AutoStitchGroup(
            List<SchemaFragment> fragments, SheetFormatInfo? targetFormat = null,
            int targetDpi = 200, double overlapPercent = 35.0)
        {
            if (fragments == null || fragments.Count == 0)
                return new StitchResult { Success = false, Message = "Нет фрагментов для сшивки." };

            int n = fragments.Count;
            var res = new StitchResult { Success = true };

            if (n == 1)
            {
                res.StitchedImage = ApplyTargetFormat(fragments.First().Image.Clone(), targetFormat, targetDpi);
                res.LayerOffsetsX.Add(0);
                res.LayerOffsetsY.Add(0);
                res.LayerAnglesDeg.Add(0);
                res.Message = "Обработан 1 лист.";
                return res;
            }

            // При 0% наложения укладываем листы в ряд стык в стык без перекрытия
            if (overlapPercent <= 0.5)
            {
                double curX = 0;
                for (int i = 0; i < n; i++)
                {
                    res.LayerOffsetsX.Add(curX);
                    res.LayerOffsetsY.Add(0);
                    res.LayerAnglesDeg.Add(0);
                    curX += fragments[i].Image.Width;
                }
                res.Message = "Листы уложены стык в стык (нахлёст 0%).";
                return res;
            }

            using var detector = SIFT.Create(nFeatures: 2400, contrastThreshold: 0.015);
            var keypointsList = new KeyPoint[n][];
            var descriptorsList = new Mat[n];

            for (int i = 0; i < n; i++)
            {
                int maxSide = Math.Max(fragments[i].Image.Width, fragments[i].Image.Height);
                double scale = maxSide > 1600 ? 1600.0 / maxSide : 1.0;

                using var workImg = new Mat();
                if (scale < 1.0)
                    Cv2.Resize(fragments[i].Image, workImg, new Size(), scale, scale, InterpolationFlags.Area);
                else
                    fragments[i].Image.CopyTo(workImg);

                DetectColorLineFeatures(workImg, detector, overlapPercent, out keypointsList[i], out descriptorsList[i]);

                if (scale < 1.0)
                {
                    float inv = (float)(1.0 / scale);
                    for (int k = 0; k < keypointsList[i].Length; k++)
                    {
                        var kp = keypointsList[i][k];
                        kp.Pt = new Point2f(kp.Pt.X * inv, kp.Pt.Y * inv);
                        keypointsList[i][k] = kp;
                    }
                }
            }

            var globalTransforms = new Mat?[n];
            globalTransforms.SetValue(Mat.Eye(3, 3, MatType.CV_64F), 0);


            var attached = new HashSet<int> { 0 };
            bool progressMade = true;

            while (progressMade && attached.Count < n)
            {
                progressMade = false;
                int bestCand = -1, bestAnchor = -1, maxInliers = 0;
                Mat? bestAffine = null;

                for (int cand = 0; cand < n; cand++)
                {
                    if (attached.Contains(cand)) continue;
                    foreach (int anchor in attached)
                    {
                        var (inliers, affine) = FindRigidTransformSift(
                            keypointsList[cand], descriptorsList[cand],
                            keypointsList[anchor], descriptorsList[anchor]);

                        if (inliers >= 6 && inliers > maxInliers && affine != null)
                        {
                            maxInliers = inliers;
                            bestCand = cand;
                            bestAnchor = anchor;
                            bestAffine?.Dispose();
                            bestAffine = affine;
                        }
                        else affine?.Dispose();
                    }
                }

                if (bestCand != -1 && bestAffine != null)
                {
                    using var local3x3 = To3x3(bestAffine);
                    globalTransforms[bestCand] = globalTransforms[bestAnchor]! * local3x3;
                    attached.Add(bestCand);
                    progressMade = true;
                    bestAffine.Dispose();
                }
            }

            // Заполняем итоговые координаты и углы каждого слоя для MainWindow
            for (int i = 0; i < n; i++)
            {
                if (!attached.Contains(i) || globalTransforms[i] == null)
                {
                    res.FailedFragmentIndices.Add(fragments[i].Index);
                    res.LayerOffsetsX.Add(0);
                    res.LayerOffsetsY.Add(0);
                    res.LayerAnglesDeg.Add(0);
                }
                else
                {
                    double m00 = globalTransforms[i]!.At<double>(0, 0);
                    double m10 = globalTransforms[i]!.At<double>(1, 0);
                    double tx = globalTransforms[i]!.At<double>(0, 2);
                    double ty = globalTransforms[i]!.At<double>(1, 2);
                    double angleDeg = Math.Atan2(m10, m00) * 180.0 / Math.PI;

                    res.LayerOffsetsX.Add(tx);
                    res.LayerOffsetsY.Add(ty);
                    res.LayerAnglesDeg.Add(angleDeg);
                }
            }

            Mat rawCanvas = RenderCanvas(fragments, globalTransforms);
            res.StitchedImage = ApplyTargetFormat(rawCanvas, targetFormat, targetDpi);
            if (res.StitchedImage != rawCanvas) rawCanvas.Dispose();

            for (int i = 0; i < n; i++)
            {
                descriptorsList[i]?.Dispose();
                globalTransforms[i]?.Dispose();
            }

            res.Message = $"Привязано листов: {attached.Count} из {n}.";
            return res;
        }

        public (bool Attached, int Matches) TryAttachNewFragmentToCanvas(
            Mat currentCanvas, PlacedLayer newLayer, double overlapPercent = 35.0)
        {
            using var detector = SIFT.Create(nFeatures: 2400, contrastThreshold: 0.015);
            DetectColorLineFeatures(currentCanvas, detector, 100.0, out var kpBase, out var descBase);
            DetectColorLineFeatures(newLayer.Fragment.Image, detector, overlapPercent, out var kpNew, out var descNew);

            var (inliers, affine) = FindRigidTransformSift(kpNew, descNew, kpBase, descBase);
            descBase.Dispose();
            descNew.Dispose();

            if (inliers >= 6 && affine != null)
            {
                double a = affine.At<double>(0, 0);
                double b = affine.At<double>(1, 0);
                newLayer.AngleDeg = Math.Atan2(b, a) * 180.0 / Math.PI;
                newLayer.OffsetX = affine.At<double>(0, 2);
                newLayer.OffsetY = affine.At<double>(1, 2);
                newLayer.IsPlaced = true;
                affine.Dispose();
                return (true, inliers);
            }

            affine?.Dispose();
            return (false, inliers);
        }

        public void AlignLayerByPoints(PlacedLayer layer, Point2f[] ptsCanvas, Point2f[] ptsFragment)
        {
            using var inliers = new Mat();
            using Mat affine = Cv2.EstimateAffinePartial2D(
                InputArray.Create(ptsFragment),
                InputArray.Create(ptsCanvas),
                inliers,
                RobustEstimationAlgorithms.LMEDS);

            if (affine.Empty())
                throw new InvalidOperationException("Не удалось рассчитать привязку по указанным точкам.");

            double a = affine.At<double>(0, 0);
            double b = affine.At<double>(1, 0);
            layer.AngleDeg = Math.Atan2(b, a) * 180.0 / Math.PI;
            layer.OffsetX = affine.At<double>(0, 2);
            layer.OffsetY = affine.At<double>(1, 2);
            layer.IsPlaced = true;
        }

        public Mat RenderLayersCanvas(List<PlacedLayer> layers, SheetFormatInfo? targetFormat, int dpi)
        {
            var placed = layers.Where(l => l.IsPlaced).ToList();
            if (placed.Count == 0) return new Mat();

            var frags = placed.Select(p => p.Fragment).ToList();
            var transforms = new Mat?[placed.Count];

            for (int i = 0; i < placed.Count; i++)
            {
                double rad = placed[i].AngleDeg * Math.PI / 180.0;
                double cos = Math.Cos(rad);
                double sin = Math.Sin(rad);
                Mat m = Mat.Eye(3, 3, MatType.CV_64F).ToMat();

                m.Set(0, 0, cos);
                m.Set(0, 1, -sin);
                m.Set(0, 2, placed[i].OffsetX);
                m.Set(1, 0, sin);
                m.Set(1, 1, cos);
                m.Set(1, 2, placed[i].OffsetY);
                transforms[i] = m;
            }

            Mat canvas = RenderCanvas(frags, transforms);
            for (int i = 0; i < transforms.Length; i++) transforms[i]?.Dispose();

            Mat finalImg = ApplyTargetFormat(canvas, targetFormat, dpi);
            if (finalImg != canvas) canvas.Dispose();
            return finalImg;
        }

        private static (int Inliers, Mat? Affine) FindRigidTransformSift(
            KeyPoint[] kpSrc, Mat descSrc, KeyPoint[] kpDst, Mat descDst)
        {
            if (descSrc.Empty() || descDst.Empty() || kpSrc.Length < 6 || kpDst.Length < 6)
                return (0, null);

            using var matcher = new BFMatcher(NormTypes.L2);
            DMatch[][] knn = matcher.KnnMatch(descSrc, descDst, k: 2);

            var goodSrc = new List<Point2f>();
            var goodDst = new List<Point2f>();

            foreach (var pair in knn)
            {
                if (pair.Length == 2 && pair.First().Distance < 0.78f * pair.Last().Distance)
                {
                    goodSrc.Add(kpSrc[pair.First().QueryIdx].Pt);
                    goodDst.Add(kpDst[pair.First().TrainIdx].Pt);
                }
            }
            if (goodSrc.Count < 6) return (goodSrc.Count, null);
            using var inlierMask = new Mat();
            Mat affine = Cv2.EstimateAffinePartial2D(
            InputArray.Create(goodSrc),
            InputArray.Create(goodDst),
            inlierMask,
            RobustEstimationAlgorithms.RANSAC,
            ransacReprojThreshold: 5.0);
            if (affine.Empty())
            {
                affine.Dispose();
                return (0, null);
            }
            double a = affine.At<double>(0, 0);
            double b = affine.At<double>(0, 1);

            double scale = Math.Sqrt(a * a + b * b);
            if (scale < 0.85 || scale > 1.15)
            {
                affine.Dispose();
                return (0, null);
            }
            // Нормализуем масштаб до 1.0, чтобы чертёж не сжимался и не растягивался
            affine.Set(0, 0, a / scale);
            affine.Set(1, 0, affine.At<double>(1, 0) / scale);
            affine.Set(1, 1, affine.At<double>(1, 1) / scale);
            int inliers = Cv2.CountNonZero(inlierMask);
            return (inliers, affine);
        }
        private static Mat To3x3(Mat affine2x3)
        {
            Mat m = Mat.Eye(3, 3, MatType.CV_64F).ToMat();

            for (int r = 0; r < 2; r++)
                for (int c = 0; c < 3; c++)
                    m.Set(r, c, affine2x3.At<double>(r, c));
            return m;
        }
        private static Mat RenderCanvas(System.Collections.Generic.List<SchemaFragment> fragments, Mat?[] transforms)


        {

            double minX = double.MaxValue, minY = double.MaxValue;
            double maxX = double.MinValue, maxY = double.MinValue;
            for (int i = 0; i < fragments.Count; i++)
            {
                if (transforms[i] == null) continue;
                int w = fragments[i].Image.Width;
                int h = fragments[i].Image.Height;
                var corners = new[]
                {
new Point2d(0, 0), new Point2d(w, 0),
new Point2d(w, h), new Point2d(0, h)
};
                foreach (var pt in corners)
                {
                    double x = transforms[i]!.At<double>(0, 0) * pt.X + transforms[i]!.At<double>(0, 1) * pt.Y + transforms[i]!.At<double>(0, 2);
                    double y = transforms[i]!.At<double>(1, 0) * pt.X + transforms[i]!.At<double>(1, 1) * pt.Y + transforms[i]!.At<double>(1, 2);
                    if (x < minX) minX = x;
                    if (y < minY) minY = y;
                    if (x > maxX) maxX = x;
                    if (y > maxY) maxY = y;
                }
            }
            if (minX >= maxX || minY >= maxY) return new Mat();
            int canvasW = Math.Clamp((int)Math.Ceiling(maxX - minX), 10, 16000);
            int canvasH = Math.Clamp((int)Math.Ceiling(maxY - minY), 10, 16000);
            Mat canvas = new Mat(canvasH, canvasW, MatType.CV_8UC3, Scalar.All(255));
            for (int i = 0; i < fragments.Count; i++)
            {
                if (transforms[i] == null) continue;
                using var m2x3 = new Mat(2, 3, MatType.CV_64F);
                m2x3.Set(0, 0, transforms[i]!.At<double>(0, 0));
                m2x3.Set(0, 1, transforms[i]!.At<double>(0, 1));
                m2x3.Set(0, 2, transforms[i]!.At<double>(0, 2) - minX);
                m2x3.Set(1, 0, transforms[i]!.At<double>(1, 0));
                m2x3.Set(1, 1, transforms[i]!.At<double>(1, 1));
                m2x3.Set(1, 2, transforms[i]!.At<double>(1, 2) - minY);
                using var warped = new Mat();
                using var mask = new Mat();
                using var whiteSrc = new Mat(fragments[i].Image.Size(), MatType.CV_8UC1, Scalar.All(255));
                Cv2.WarpAffine(fragments[i].Image, warped, m2x3, new Size(canvasW, canvasH),
                InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(255));
                Cv2.WarpAffine(whiteSrc, mask, m2x3, new Size(canvasW, canvasH),
                InterpolationFlags.Nearest, BorderTypes.Constant, Scalar.All(0));
                // Накладываем только не-белые пиксели (линии и текст), чтобы белые поля не затирали соседний лист!
                using var gray = new Mat();
                using var inkMask = new Mat();
                using var finalMask = new Mat();
                Cv2.CvtColor(warped, gray, ColorConversionCodes.BGR2GRAY);
                Cv2.Threshold(gray, inkMask, 242, 255, ThresholdTypes.BinaryInv);
                Cv2.BitwiseAnd(mask, inkMask, finalMask);
                warped.CopyTo(canvas, finalMask);
            }
            return canvas;
        }
        private static Mat ApplyTargetFormat(Mat source, SheetFormatInfo? format, int dpi)
        {
            if (format == null || format.WidthMm <= 0 || format.HeightMm <= 0 || source.Empty())
                return source;
            bool isLand = source.Width >= source.Height;
            var (targetW, targetH) = format.GetPixelSize(dpi, isLand);
            if (targetW <= 0 || targetH <= 0) return source;
            double scale = Math.Min((double)targetW / source.Width, (double)targetH / source.Height);
            int newW = Math.Max(1, (int)Math.Round(source.Width * scale));
            int newH = Math.Max(1, (int)Math.Round(source.Height * scale));
            using var resized = new Mat();
            Cv2.Resize(source, resized, new Size(newW, newH), 0, 0, InterpolationFlags.Area);
            Mat page = new Mat(targetH, targetW, source.Type(), Scalar.All(255));
            int offsetX = (targetW - newW) / 2;
            int offsetY = (targetH - newH) / 2;
            resized.CopyTo(new Mat(page, new Rect(offsetX, offsetY, newW, newH)));
            return page;
        }
    }
}