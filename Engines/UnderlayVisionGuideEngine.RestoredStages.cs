using ExpertNormCAD.Core;
using OpenCvSharp;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Linq;
            using var raster = cached.Bitmap;
            using var matBgr = ConvertSkBitmapToMat(rasterBox);
            using var matLab = new Mat();
            using var labSmall8 = new Mat();
            using var labSmall32 = new Mat();
            using var sampleRows = labSmall32.Reshape(1, sampleW * sampleH);
            using var labels = new Mat();
            using var centers = new Mat();
            using var labelsSmallInt = labels.Reshape(1, sampleH);
            using var labelsSmall = new Mat();
            using var labelsFull = new Mat();
            using var kernel = Cv2.GetStructuringElement(
                using var mask = new Mat();
            using var raster = cached.Bitmap;
            using var matBgr = ConvertSkBitmapToMat(sourceRaster);
            using var exclusionMask = new Mat(imgH, imgW, MatType.CV_8UC1, Scalar.Black);
            using var matLab = new Mat();
            using var labSmall8 = new Mat();
            using var labSmall32 = new Mat();
            using var exclusionMaskSmall = new Mat();
            using var sampleRows = new Mat(trainingCount, 3, MatType.CV_32FC1);
            using var labels = new Mat();
            using var centers = new Mat();
            using var labelsSmall = new Mat(sampleH, sampleW, MatType.CV_8UC1);
            using var labelsFull = new Mat();
            using var kernel = Cv2.GetStructuringElement(
                using var mask = new Mat();
            using var raster = cached.Bitmap;
            using var bgr = ConvertSkBitmapToMat(sourceRaster);
            using var acceptedGeometryMask = new Mat(imgH, imgW, MatType.CV_8UC1, Scalar.Black);
                using var candidateMask = new Mat(bounds.Height, bounds.Width, MatType.CV_8UC1, Scalar.Black);
                using var overlayRoi = new Mat(acceptedGeometryMask, bounds);
                using var residualMask = new Mat();
                using var rasterRoi = new Mat(bgr, bounds);
                using var greenMask = new Mat(bounds.Height, bounds.Width, MatType.CV_8UC1, Scalar.Black);
                using var kernel = Cv2.GetStructuringElement(
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 95);

namespace ExpertNormCAD.Engines
{
    public enum RasterVectorizationPass
    {
        GreenAreas,
        NonGreenContours
    }

    public static partial class UnderlayVisionGuideEngine
    {
        public static int RegisterFirstPassNoiseExclusions(
            UnifiedProjectModel project,
            IEnumerable<CadPolylineEntity> confirmedNoiseContours)
        {
            if (project == null || confirmedNoiseContours == null) return 0;
            int changed = 0;
            foreach (var contour in confirmedNoiseContours.Distinct())
            {
                bool isFirstPassGuide =
                    (string.Equals(contour.BlockName, GuideBlockTag, StringComparison.Ordinal) ||
                     string.Equals(contour.BlockName, "RASTER_ACCEPTED", StringComparison.Ordinal)) &&
                    string.Equals(contour.Material, "RASTER_RAW_CONTOUR", StringComparison.Ordinal);
                if (!project.CadEntities.Contains(contour) || !isFirstPassGuide || contour.Points.Count < 3)
                    continue;

                // Сохраняем BlockName первого прохода (временный/принятый статус)
                // и меняем только признак материала, чтобы исключение можно было отменить.
                bool wasUserEdited = contour.IsUserEdited;
                contour.Material = "RASTER_FIRST_PASS_EXCLUSION";
                contour.FieldSemantics = (contour.FieldSemantics ?? string.Empty) +
                    $"|PREV_USER_EDITED={(wasUserEdited ? 1 : 0)}|FIRST_PASS_NOISE_EXCLUSION|REVERSIBLE";
                contour.IsUserEdited = true;
                changed++;
            }
            if (changed > 0) project.RebuildLayerStatesFromEntities();
            return changed;
        }

        public static int RestoreFirstPassNoiseExclusions(UnifiedProjectModel project)
        {
            if (project == null) return 0;
            int restored = 0;
            foreach (var contour in project.CadEntities.Where(e =>
                string.Equals(e.Material, "RASTER_FIRST_PASS_EXCLUSION", StringComparison.Ordinal) &&
                (string.Equals(e.BlockName, GuideBlockTag, StringComparison.Ordinal) ||
                 string.Equals(e.BlockName, "RASTER_ACCEPTED", StringComparison.Ordinal))))
            {
                string semantics = contour.FieldSemantics ?? string.Empty;
                bool hasPreviousEditState =
                    semantics.Contains("|PREV_USER_EDITED=1", StringComparison.Ordinal) ||
                    semantics.Contains("|PREV_USER_EDITED=0", StringComparison.Ordinal);
                bool wasUserEdited = semantics.Contains("|PREV_USER_EDITED=1", StringComparison.Ordinal) ||
                    (!hasPreviousEditState && contour.IsUserEdited);
                contour.Material = "RASTER_RAW_CONTOUR";
                contour.FieldSemantics = semantics
                    .Replace("|PREV_USER_EDITED=1", string.Empty, StringComparison.Ordinal)
                    .Replace("|PREV_USER_EDITED=0", string.Empty, StringComparison.Ordinal)
                    .Replace("|FIRST_PASS_NOISE_EXCLUSION|REVERSIBLE", string.Empty, StringComparison.Ordinal);
                contour.IsUserEdited = wasUserEdited;
                restored++;
            }
            if (restored > 0) project.RebuildLayerStatesFromEntities();
            return restored;
        }

        public static UnderlayAnalysisResult ExtractSecondPassFromSatelliteCache(
            double minE, double minN, double maxE, double maxN,
            UnifiedProjectModel project,
            Func<double, double, (double Lat, double Lon)> mskToWgs84)
        {
            var cached = GeoAndRasterEngine.BuildCachedSatelliteRasterForMskBox(
                minE, minN, maxE, maxN, mskToWgs84, maxZoom: 21, minZoom: 14);
            if (cached.Bitmap == null)
                return new UnderlayAnalysisResult(0, 0, 0, 0, cached.Summary);

            using var raster = cached.Bitmap;
            var result = ExtractSecondPassFromPreparedRaster(
                raster, minE, minN, maxE, maxN, project);
            string summary = $"{result.Summary} Источник: {cached.Summary}";
            SessionBlackBoxLogger.Log("Машинное зрение", summary);
            return result with { UsedZoom = cached.UsedZoom, Summary = summary };
        }

        public static UnderlayAnalysisResult ExtractSecondPassFromPreparedRaster(
            SKBitmap sourceRaster,
            double minE,
            double minN,
            double maxE,
            double maxN,
            UnifiedProjectModel project)
        {
            const string stage2Layer = "VISION_UNDERLAY_GUIDE_STAGE2";
            const string stage2Block = "VISION_GUIDE_STAGE2_TEMP";
            const string stage2Material = "RASTER_STAGE2_RAW_CONTOUR";

            if (project == null)
                return new UnderlayAnalysisResult(0, 0, 0, 0, "Второй проход отменён: проект не задан.");
            if (sourceRaster == null || sourceRaster.Width < 24 || sourceRaster.Height < 24)
                return new UnderlayAnalysisResult(0, 0, 0, 0,
                    "Второй проход отменён: исходный растр отсутствует или слишком мал.");

            var exclusions = project.CadEntities
                .Where(e => string.Equals(e.Material, "RASTER_FIRST_PASS_EXCLUSION", StringComparison.Ordinal) &&
                            (string.Equals(e.BlockName, GuideBlockTag, StringComparison.Ordinal) ||
                             string.Equals(e.BlockName, "RASTER_ACCEPTED", StringComparison.Ordinal)) &&
                            e.Points.Count >= 3)
                .ToList();
            double spanE = maxE - minE;
            double spanN = maxN - minN;
            if (!double.IsFinite(spanE) || !double.IsFinite(spanN) || spanE <= 0 || spanN <= 0)
                return new UnderlayAnalysisResult(0, 0, 0, 0, "Второй проход отменён: неверная геопривязка растра.");

            int imgW = sourceRaster.Width;
            int imgH = sourceRaster.Height;
            (double WX, double WY) PixelToMsk(double px, double py) =>
                (minE + ((px + 0.5) / imgW) * spanE,
                 maxN - ((py + 0.5) / imgH) * spanN);

            using var matBgr = ConvertSkBitmapToMat(sourceRaster);
            if (matBgr.Empty())
                return new UnderlayAnalysisResult(0, 0, 0, 0, "Второй проход: не удалось декодировать исходный растр.");

            // Маска исключений строится из сохранённых в проекте подтверждённых контуров.
            // Поэтому после закрытия/повторного открытия проекта не требуется угадывать шум заново.
            using var exclusionMask = new Mat(imgH, imgW, MatType.CV_8UC1, Scalar.Black);
            var exclusionPolygons = new List<OpenCvSharp.Point[]>();
            foreach (var exclusion in exclusions)
            {
                var polygon = exclusion.Points.Select(p =>
                {
                    int x = (int)Math.Round(((p.X - minE) / spanE) * imgW - 0.5);
                    int y = (int)Math.Round(((maxN - p.Y) / spanN) * imgH - 0.5);
                    return new OpenCvSharp.Point(x, y);
                }).ToArray();
                if (polygon.Length >= 3) exclusionPolygons.Add(polygon);
            }
            if (exclusions.Count > 0 && exclusionPolygons.Count == 0)
                return new UnderlayAnalysisResult(0, 0, 0, 0,
                    "Второй проход отменён: геометрия исключений первого уровня не покрывает этот растр.");
            if (exclusionPolygons.Count > 0)
                Cv2.FillPoly(exclusionMask, exclusionPolygons, Scalar.White);
            int excludedPixels = Cv2.CountNonZero(exclusionMask);
            if (exclusions.Count > 0 && excludedPixels == 0)
                return new UnderlayAnalysisResult(0, 0, 0, 0,
                    "Второй проход отменён: контуры исключений первого уровня находятся вне выбранной рамки растра.");

            using var matLab = new Mat();
            Cv2.CvtColor(matBgr, matLab, ColorConversionCodes.BGR2Lab);
            const int sampleMaxSide = 768;
            double scale = Math.Min(1.0, sampleMaxSide / (double)Math.Max(imgW, imgH));
            int sampleW = Math.Max(1, (int)Math.Round(imgW * scale));
            int sampleH = Math.Max(1, (int)Math.Round(imgH * scale));
            using var labSmall8 = new Mat();
            Cv2.Resize(matLab, labSmall8, new OpenCvSharp.Size(sampleW, sampleH),
                interpolation: InterpolationFlags.Area);
            using var labSmall32 = new Mat();
            labSmall8.ConvertTo(labSmall32, MatType.CV_32FC3);

            // Центры K-means обучаются только на пикселях вне маски первого прохода.
            // После обучения все пиксели классифицируются по ближайшему центру,
            // а исключённые области повторно вырезаются перед поиском контуров.
            using var exclusionMaskSmall = new Mat();
            Cv2.Resize(exclusionMask, exclusionMaskSmall,
                new OpenCvSharp.Size(sampleW, sampleH),
                interpolation: InterpolationFlags.Nearest);
            var trainingValues = new List<float>(sampleW * sampleH * 3);
            for (int y = 0; y < sampleH; y++)
            {
                for (int x = 0; x < sampleW; x++)
                {
                    if (exclusionMaskSmall.At<byte>(y, x) != 0) continue;
                    Vec3f pixel = labSmall32.At<Vec3f>(y, x);
                    trainingValues.Add(pixel.Item0);
                    trainingValues.Add(pixel.Item1);
                    trainingValues.Add(pixel.Item2);
                }
            }

            const int clusterCount = 6;
            int trainingCount = trainingValues.Count / 3;
            if (trainingCount < clusterCount)
                return new UnderlayAnalysisResult(0, 0, 0, 0,
                    "Второй проход отменён: после исключения шумовых областей осталось слишком мало пикселей для сегментации.");

            using var sampleRows = new Mat(trainingCount, 3, MatType.CV_32FC1);
            System.Runtime.InteropServices.Marshal.Copy(trainingValues.ToArray(), 0,
                sampleRows.Data, trainingValues.Count);
            using var labels = new Mat();
            using var centers = new Mat();
            Cv2.Kmeans(sampleRows, clusterCount, labels,
                TermCriteria.Both(40, 0.25), attempts: 3,
                flags: KMeansFlags.PpCenters, centers: centers);

            var labelBytes = new byte[sampleW * sampleH];
            for (int y = 0; y < sampleH; y++)
            {
                for (int x = 0; x < sampleW; x++)
                {
                    Vec3f pixel = labSmall32.At<Vec3f>(y, x);
                    int bestCluster = 0;
                    double bestDistance = double.MaxValue;
                    for (int cluster = 0; cluster < clusterCount; cluster++)
                    {
                        double d0 = pixel.Item0 - centers.At<float>(cluster, 0);
                        double d1 = pixel.Item1 - centers.At<float>(cluster, 1);
                        double d2 = pixel.Item2 - centers.At<float>(cluster, 2);
                        double distance = d0 * d0 + d1 * d1 + d2 * d2;
                        if (distance < bestDistance)
                        {
                            bestDistance = distance;
                            bestCluster = cluster;
                        }
                    }
                    labelBytes[y * sampleW + x] = (byte)bestCluster;
                }
            }

            using var labelsSmall = new Mat(sampleH, sampleW, MatType.CV_8UC1);
            System.Runtime.InteropServices.Marshal.Copy(labelBytes, 0,
                labelsSmall.Data, labelBytes.Length);
            using var labelsFull = new Mat();
            Cv2.Resize(labelsSmall, labelsFull, new OpenCvSharp.Size(imgW, imgH),
                interpolation: InterpolationFlags.Nearest);

            // Только после успешного построения масок и карты кластеров заменяем
            // прежние временные кандидаты. При ошибке старый результат остаётся в проекте.
            project.CadEntities.RemoveAll(e =>
                string.Equals(e.BlockName, stage2Block, StringComparison.Ordinal));
            project.RebuildLayerStatesFromEntities();
            using var kernel = Cv2.GetStructuringElement(
                MorphShapes.Rect, new OpenCvSharp.Size(3, 3));

            int added = 0;
            int contoursSeen = 0;
            for (int clusterId = 0; clusterId < clusterCount; clusterId++)
            {
                using var mask = new Mat();
                Cv2.InRange(labelsFull, new Scalar(clusterId), new Scalar(clusterId), mask);
                // ВАЖНО: маска первого уровня применяется до FindContours.
                // Ни один пиксель внутри подтверждённого всплеска не попадёт во второй уровень.
                mask.SetTo(Scalar.Black, exclusionMask);
                Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);
                // Повторно вырезаем маску после морфологии, чтобы закрытие не заполнило исключённые области.
                mask.SetTo(Scalar.Black, exclusionMask);
                Cv2.FindContours(mask, out OpenCvSharp.Point[][] contours, out _,
                    RetrievalModes.External, ContourApproximationModes.ApproxSimple);

                foreach (var contour in contours)
                {
                    contoursSeen++;
                    if (contour.Length < 3) continue;
                    var approx = Cv2.ApproxPolyDP(contour, 0.8, true);
                    if (approx.Length < 3) approx = contour;
                    var poly = new List<Point2D>(approx.Length + 1);
                    foreach (var pixel in approx)
                    {
                        var world = PixelToMsk(pixel.X, pixel.Y);
                        var point = new Point2D(world.WX, world.WY);
                        if (poly.Count == 0 ||
                            Math.Sqrt(Math.Pow(point.X - poly[^1].X, 2) +
                                      Math.Pow(point.Y - poly[^1].Y, 2)) > 0.001)
                            poly.Add(point);
                    }
                    if (poly.Count < 3) continue;
                    try
                    {
                        poly = SmartGeometryEngine.UntangleSimplePolygon(
                            SmartGeometryEngine.EnsureClosed(poly)).ToList();
                    }
                    catch
                    {
                        poly = SmartGeometryEngine.EnsureClosed(poly).ToList();
                    }
                    if (poly.Count < 4) continue;

                    var entity = new CadPolylineEntity
                    {
                        LayerName = stage2Layer,
                        NetworkType = "Кандидат 2D — требует проверки",
                        Material = stage2Material,
                        BlockName = stage2Block,
                        FieldSemantics = $"RASTER|STAGE=2|FIRST_PASS_EXCLUSIONS={exclusions.Count}|CLUSTER={clusterId}|STAGE3=REVIEW_REQUIRED",
                        WorkStatus = EngineeringWorkStatus.Existing,
                        IsVisible = true
                    };
                    foreach (var point in poly)
                    {
                        entity.Points.Add((point.X, point.Y));
                        entity.PointZ.Add(0.0);
                    }
                    project.CadEntities.Add(entity);
                    added++;
                }
            }

            if (added > 0) project.RebuildLayerStatesFromEntities();
            string summary =
                $"Второй проход: {added} кандидатов 2D; ожидают ручной проверки: {added}; " +
                $"исключено областей первого уровня: {exclusions.Count} ({excludedPixels:N0} пикселей маски); " +
                $"маска исключений применена к обучению кластеров и перед поиском контуров; " +
                $"исходный растр сохранён; просмотрено контуров {contoursSeen}.";
            SessionBlackBoxLogger.Log("Машинное зрение", summary);
            return new UnderlayAnalysisResult(added, 0, 0, 0, summary);
        }

        public static UnderlayAnalysisResult ExtractVegetationCandidatesFromFirstPassCache(
            double minE,
            double minN,
            double maxE,
            double maxN,
            UnifiedProjectModel project,
            Func<double, double, (double Lat, double Lon)> mskToWgs84)
        {
            if (project == null)
                return new UnderlayAnalysisResult(0, 0, 0, 0, "Этап 4 отменён: проект не задан.");

            var cached = GeoAndRasterEngine.BuildCachedSatelliteRasterForMskBox(
                minE, minN, maxE, maxN, mskToWgs84, maxZoom: 21, minZoom: 14);
            if (cached.Bitmap == null)
                return new UnderlayAnalysisResult(0, 0, 0, 0, cached.Summary);

            using var raster = cached.Bitmap;
            var result = ClassifyFirstPassVegetationCandidates(
                raster, minE, minN, maxE, maxN, project);
            string summary = result.Summary + " Источник: " + cached.Summary;
            SessionBlackBoxLogger.Log("Машинное зрение", summary);
            return result with { UsedZoom = cached.UsedZoom, Summary = summary };
        }


        public static UnderlayAnalysisResult ClassifyFirstPassVegetationCandidates(
            SKBitmap sourceRaster,
            double minE,
            double minN,
            double maxE,
            double maxN,
            UnifiedProjectModel project)
        {
            const string vegetationLayer = "VISION_UNDERLAY_GUIDE_STAGE4";
            const string vegetationTempBlock = "VISION_GUIDE_STAGE4_VEGETATION_TEMP";
            const string vegetationMaterial = "RASTER_STAGE4_VEGETATION_CANDIDATE";

            if (project == null || sourceRaster == null ||
                sourceRaster.Width < 24 || sourceRaster.Height < 24)
                return new UnderlayAnalysisResult(0, 0, 0, 0,
                    "Этап 4 отменён: проект или исходный спутниковый растр отсутствует.");
            double spanE = maxE - minE;
            double spanN = maxN - minN;
            if (!double.IsFinite(spanE) || !double.IsFinite(spanN) || spanE <= 0 || spanN <= 0)
                return new UnderlayAnalysisResult(0, 0, 0, 0, "Этап 4 отменён: неверная геопривязка растра.");

            var firstPass = project.CadEntities.Where(e =>
                string.Equals(e.Material, "RASTER_RAW_CONTOUR", StringComparison.Ordinal) ||
                string.Equals(e.Material, "RASTER_FIRST_PASS_EXCLUSION", StringComparison.Ordinal))
                .Where(e =>
                    (string.Equals(e.BlockName, GuideBlockTag, StringComparison.Ordinal) ||
                     string.Equals(e.BlockName, "RASTER_ACCEPTED", StringComparison.Ordinal)) &&
                    e.Points.Count >= 3)
                .ToList();
            if (firstPass.Count == 0)
                return new UnderlayAnalysisResult(0, 0, 0, 0,
                    "Этап 4 не запущен: в проекте нет исходных контуров первого прохода.");

            int imgW = sourceRaster.Width;
            int imgH = sourceRaster.Height;
            (double WX, double WY) PixelToMsk(double px, double py) =>
                (minE + ((px + 0.5) / imgW) * spanE,
                 maxN - ((py + 0.5) / imgH) * spanN);
            OpenCvSharp.Point[] ToPixels(CadPolylineEntity entity)
            {
                return entity.Points.Select(p => new OpenCvSharp.Point(
                    Math.Clamp((int)Math.Round(((p.X - minE) / spanE) * imgW - 0.5), 0, imgW - 1),
                    Math.Clamp((int)Math.Round(((maxN - p.Y) / spanN) * imgH - 0.5), 0, imgH - 1)))
                    .ToArray();
            }

            using var bgr = ConvertSkBitmapToMat(sourceRaster);
            if (bgr.Empty())
                return new UnderlayAnalysisResult(0, 0, 0, 0, "Этап 4: не удалось декодировать исходный растр.");

            // На маске учитываем только геометрию, подтверждённую на этапах 2 и 3.
            // Она закрывает соответствующие пиксели от повторной классификации как зелени.
            using var acceptedGeometryMask = new Mat(imgH, imgW, MatType.CV_8UC1, Scalar.Black);
            var acceptedGeometry = project.CadEntities.Where(e =>
                e.Points.Count >= 2 &&
                ((string.Equals(e.Material, "RASTER_STAGE2_RAW_CONTOUR", StringComparison.Ordinal) &&
                  string.Equals(e.BlockName, "RASTER_STAGE2_ACCEPTED", StringComparison.Ordinal)) ||
                 (string.Equals(e.Material, "RASTER_STAGE3_MANUAL_CONTOUR", StringComparison.Ordinal) &&
                  string.Equals(e.BlockName, "RASTER_STAGE3_MANUAL_ACCEPTED", StringComparison.Ordinal)) ||
                 (string.Equals(e.Material, vegetationMaterial, StringComparison.Ordinal) &&
                  string.Equals(e.BlockName, "RASTER_STAGE4_VEGETATION_ACCEPTED", StringComparison.Ordinal))))
                .ToList();
            double pixelSizeM = Math.Max(spanE / imgW, spanN / imgH);
            foreach (var entity in acceptedGeometry)
            {
                var geometryPixels = ToPixels(entity);
                if (geometryPixels.Length < 2) continue;

                bool isClosedPolygon = geometryPixels.Length >= 3 &&
                    Math.Abs(entity.Points[0].X - entity.Points[^1].X) <= Math.Max(0.02, pixelSizeM) &&
                    Math.Abs(entity.Points[0].Y - entity.Points[^1].Y) <= Math.Max(0.02, pixelSizeM);
                if (isClosedPolygon)
                {
                    Cv2.FillPoly(acceptedGeometryMask, new[] { geometryPixels }, Scalar.White);
                }
                else
                {
                    // Линейные объекты тоже защищают свою полосу от повторной классификации как зелени.
                    double widthM = entity.CorridorWidthM > 0 ? entity.CorridorWidthM : 1.0;
                    int thicknessPx = Math.Clamp((int)Math.Round(widthM / Math.Max(0.05, pixelSizeM)), 1, 128);
                    Cv2.Polylines(acceptedGeometryMask, new[] { geometryPixels }, false,
                        Scalar.White, thicknessPx);
                }
            }

            // Новые кандидаты сначала строятся отдельно. Старый временный результат
            // заменяется только после успешного завершения анализа (без частичной потери данных).
            var newCandidates = new List<CadPolylineEntity>();
            int added = 0;
            int evaluated = 0;
            int skippedByOverlay = 0;
            foreach (var sourceContour in firstPass)
            {
                var polygon = ToPixels(sourceContour);
                if (polygon.Length < 3) continue;

                var bounds = Cv2.BoundingRect(polygon);
                if (bounds.Width < 1 || bounds.Height < 1) continue;
                var localPolygon = polygon.Select(p =>
                    new OpenCvSharp.Point(p.X - bounds.X, p.Y - bounds.Y)).ToArray();

                // Работаем только внутри рамки текущего контура: первый проход может
                // содержать тысячи фрагментов, поэтому сканировать весь растр на каждый из них нельзя.
                using var candidateMask = new Mat(bounds.Height, bounds.Width, MatType.CV_8UC1, Scalar.Black);
                Cv2.FillPoly(candidateMask, new[] { localPolygon }, Scalar.White);
                using var overlayRoi = new Mat(acceptedGeometryMask, bounds);
                using var residualMask = new Mat();
                Cv2.Subtract(candidateMask, overlayRoi, residualMask);

                int residualPixels = Cv2.CountNonZero(residualMask);
                if (residualPixels < 12) { skippedByOverlay++; continue; }

                // Простая объяснимая цветовая эвристика BGR: зелёный канал заметно выше
                // красного и синего. Это индикатор-кандидат, а не обученный классификатор.
                using var rasterRoi = new Mat(bgr, bounds);
                using var greenMask = new Mat(bounds.Height, bounds.Width, MatType.CV_8UC1, Scalar.Black);
                int greenPixels = 0;
                for (int y = 0; y < bounds.Height; y++)
                {
                    for (int x = 0; x < bounds.Width; x++)
                    {
                        if (residualMask.At<byte>(y, x) == 0) continue;
                        Vec3b pixel = rasterRoi.At<Vec3b>(y, x);
                        int blue = pixel.Item0;
                        int green = pixel.Item1;
                        int red = pixel.Item2;
                        if (green >= 45 && green > red * 1.08 && green > blue * 1.03)
                        {
                            greenMask.Set(y, x, (byte)255);
                            greenPixels++;
                        }
                    }
                }

                evaluated++;
                double greenRatio = greenPixels / (double)residualPixels;
                // Порог намеренно консервативный: сомнительные места остаются на ручную проверку.
                if (greenPixels < 12 || greenRatio < 0.22) continue;

                using var kernel = Cv2.GetStructuringElement(
                    MorphShapes.Rect, new OpenCvSharp.Size(3, 3));
                Cv2.MorphologyEx(greenMask, greenMask, MorphTypes.Close, kernel);
                Cv2.BitwiseAnd(greenMask, residualMask, greenMask);
                Cv2.FindContours(greenMask, out OpenCvSharp.Point[][] greenContours, out _,
                    RetrievalModes.External, ContourApproximationModes.ApproxSimple);

                foreach (var contour in greenContours)
                {
                    if (contour.Length < 3 || Math.Abs(Cv2.ContourArea(contour)) < 8) continue;
                    var approx = Cv2.ApproxPolyDP(contour, 1.0, true);
                    if (approx.Length < 3) continue;

                    var worldPoints = new List<Point2D>(approx.Length + 1);
                    foreach (var pixel in approx)
                    {
                        var world = PixelToMsk(pixel.X + bounds.X, pixel.Y + bounds.Y);
                        worldPoints.Add(new Point2D(world.WX, world.WY));
                    }
                    if (worldPoints.Count < 3) continue;

                    List<Point2D> clean;
                    try
                    {
                        clean = SmartGeometryEngine.UntangleSimplePolygon(
                            SmartGeometryEngine.EnsureClosed(worldPoints)).ToList();
                    }
                    catch
                    {
                        clean = SmartGeometryEngine.EnsureClosed(worldPoints).ToList();
                    }
                    if (clean.Count < 4) continue;

                    var candidate = new CadPolylineEntity
                    {
                        LayerName = vegetationLayer,
                        NetworkType = "Вероятная растительность — проверить",
                        Material = vegetationMaterial,
                        BlockName = vegetationTempBlock,
                        FieldSemantics =
                            $"RASTER|STAGE=4|SOURCE=FIRST_PASS|GREEN_RATIO={greenRatio:F3}|GREEN_PIXELS={greenPixels}|RESIDUAL_PIXELS={residualPixels}|OVERLAY=STAGE2_STAGE3",
                        WorkStatus = EngineeringWorkStatus.Existing,
                        IsEngineeringNetwork = false,
                        IsUserEdited = false,
                        IsVisible = true
                    };
                    foreach (var point in clean)
                    {
                        candidate.Points.Add((point.X, point.Y));
                        candidate.PointZ.Add(0.0);
                    }
                    newCandidates.Add(candidate);
                    added++;
                }
            }

            // Commit результатов этапа 4 атомарно относительно списка CAD-сущностей.
            int removedTemporary = project.CadEntities.RemoveAll(e =>
                string.Equals(e.BlockName, vegetationTempBlock, StringComparison.Ordinal));
            project.CadEntities.AddRange(newCandidates);
            if (added > 0 || removedTemporary > 0)
                project.RebuildLayerStatesFromEntities();

            string summary =
                $"Этап 4: создано кандидатов вероятной растительности {added}; " +
                $"контуров первого прохода проверено {firstPass.Count}; " +
                $"областей без достаточной остаточной площади после наложения этапов 2/3: {skippedByOverlay}; " +
                $"пиксельных областей оценено {evaluated}. " +
                "Классификация основана на цветовой эвристике зелёного канала и требует проверки оператором; " +
                "исходные контуры и принятая геометрия сохранены.";
            SessionBlackBoxLogger.Log("Машинное зрение", summary);
            return new UnderlayAnalysisResult(added, 0, evaluated, 0, summary);
        }


        public static int ConfirmStage4VegetationCandidates(
            UnifiedProjectModel project,
            IEnumerable<CadPolylineEntity> selectedCandidates)
        {
            if (project == null || selectedCandidates == null) return 0;
            int confirmed = 0;
            foreach (var candidate in selectedCandidates.Distinct())
            {
                if (!project.CadEntities.Contains(candidate) ||
                    !string.Equals(candidate.Material, "RASTER_STAGE4_VEGETATION_CANDIDATE", StringComparison.Ordinal) ||
                    !string.Equals(candidate.BlockName, "VISION_GUIDE_STAGE4_VEGETATION_TEMP", StringComparison.Ordinal) ||
                    candidate.Points.Count < 3)
                    continue;

                candidate.BlockName = "RASTER_STAGE4_VEGETATION_ACCEPTED";
                candidate.NetworkType = "Подтверждённая зелёная зона 2D";
                candidate.FieldSemantics = (candidate.FieldSemantics ?? string.Empty) + "|STAGE4=CONFIRMED";
                candidate.IsUserEdited = true;
                confirmed++;
            }
            if (confirmed > 0) project.RebuildLayerStatesFromEntities();
            return confirmed;
        }


        public static int AcceptAllSecondPassGuides(UnifiedProjectModel project)
        {
            var guides = project.CadEntities
                .Where(e => string.Equals(e.BlockName, "VISION_GUIDE_STAGE2_TEMP", StringComparison.Ordinal) &&
                            string.Equals(e.Material, "RASTER_STAGE2_RAW_CONTOUR", StringComparison.Ordinal))
                .ToList();

            foreach (var guide in guides)
            {
                guide.BlockName = "RASTER_STAGE2_ACCEPTED";
                guide.IsUserEdited = true;
                guide.FieldSemantics = (guide.FieldSemantics ?? string.Empty) + "|STAGE2_ACCEPTED";
            }

            if (guides.Count > 0) project.RebuildLayerStatesFromEntities();
            return guides.Count;
        }

        public static int ClearSecondPassGuides(UnifiedProjectModel project)
        {
            int removed = project.CadEntities.RemoveAll(e =>
                string.Equals(e.BlockName, "VISION_GUIDE_STAGE2_TEMP", StringComparison.Ordinal));
            if (removed > 0) project.RebuildLayerStatesFromEntities();
            return removed;
        }

        public static int MarkSecondPassGuidesForReview(
            UnifiedProjectModel project,
            IEnumerable<CadPolylineEntity> selectedGuides)
        {
            if (project == null || selectedGuides == null) return 0;
            int marked = 0;
            foreach (var guide in selectedGuides.Distinct())
            {
                bool isStage2 =
                    string.Equals(guide.Material, "RASTER_STAGE2_RAW_CONTOUR", StringComparison.Ordinal) &&
                    (string.Equals(guide.BlockName, "VISION_GUIDE_STAGE2_TEMP", StringComparison.Ordinal) ||
                     string.Equals(guide.BlockName, "RASTER_STAGE2_ACCEPTED", StringComparison.Ordinal));
                if (!project.CadEntities.Contains(guide) || !isStage2 || guide.Points.Count < 2)
                    continue;

                string semantics = guide.FieldSemantics ?? string.Empty;
                if (!semantics.Contains("|STAGE3=MANUAL_REVIEW", StringComparison.Ordinal))
                    guide.FieldSemantics = semantics
                        .Replace("|STAGE3=REVIEW_REQUIRED", string.Empty, StringComparison.Ordinal) +
                        "|STAGE3=MANUAL_REVIEW";
                guide.NetworkType = "Кандидат 2D — ручная доводка";
                guide.IsUserEdited = true;
                marked++;
            }
            if (marked > 0) project.RebuildLayerStatesFromEntities();
            return marked;
        }

        public static int ConfirmSecondPassGuides(
            UnifiedProjectModel project,
            IEnumerable<CadPolylineEntity> selectedGuides)
        {
            if (project == null || selectedGuides == null) return 0;
            int confirmed = 0;
            foreach (var guide in selectedGuides.Distinct())
            {
                bool isStage2 =
                    string.Equals(guide.Material, "RASTER_STAGE2_RAW_CONTOUR", StringComparison.Ordinal) &&
                    (string.Equals(guide.BlockName, "VISION_GUIDE_STAGE2_TEMP", StringComparison.Ordinal) ||
                     string.Equals(guide.BlockName, "RASTER_STAGE2_ACCEPTED", StringComparison.Ordinal));
                bool isManualStage3 =
                    string.Equals(guide.Material, "RASTER_STAGE3_MANUAL_CONTOUR", StringComparison.Ordinal) &&
                    string.Equals(guide.BlockName, "VISION_GUIDE_STAGE3_MANUAL_TEMP", StringComparison.Ordinal);
                if (!project.CadEntities.Contains(guide) || (!isStage2 && !isManualStage3) || guide.Points.Count < 2)
                    continue;

                guide.BlockName = isManualStage3
                    ? "RASTER_STAGE3_MANUAL_ACCEPTED"
                    : "RASTER_STAGE2_ACCEPTED";
                guide.NetworkType = isManualStage3
                    ? "Подтверждённый ручной 2D-контур"
                    : "Подтверждённый 2D-контур";
                guide.FieldSemantics = (guide.FieldSemantics ?? string.Empty)
                    .Replace("|STAGE3=REVIEW_REQUIRED", string.Empty, StringComparison.Ordinal)
                    .Replace("|STAGE3=MANUAL_REVIEW", string.Empty, StringComparison.Ordinal)
                    .Replace("|STAGE3=MANUAL_DRAW", string.Empty, StringComparison.Ordinal) +
                    "|STAGE3=CONFIRMED";
                guide.IsUserEdited = true;
                confirmed++;
            }
            if (confirmed > 0) project.RebuildLayerStatesFromEntities();
            return confirmed;
        }
    }
}
