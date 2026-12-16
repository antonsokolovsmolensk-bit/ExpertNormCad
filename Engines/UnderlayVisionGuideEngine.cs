using ExpertNormCAD.Core;
using OpenCvSharp;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Engines
{
    public static partial class UnderlayVisionGuideEngine
    {
        public const string GuideLayerName = "VISION_UNDERLAY_GUIDE";
        public const string GuideBlockTag = "VISION_GUIDE_TEMP";
        public const string VegetationLayerName = "Векторизация_Растительность";
        public const string NonGreenLayerName = "Векторизация_Контуры";
        // Initial higher-resolution palette: preserve more satellite shade groups than the former fixed six.
        public const int SatelliteLabClusterCount = 8;

        public sealed record UnderlayAnalysisResult(
            int ContoursDetected,
            int MatchedToSurveyPoints,
            int ReviewMarkersCount,
            int UsedZoom,
            string Summary);

        // Пространственный индекс полевых пикетов: сопоставление каждой вершины
        // ищет соседей только в 3×3 ячейках вместо полного перебора всего каталога.
        private sealed class SurveyPointSpatialIndex
        {
            private readonly double _cellSize;
            private readonly Dictionary<(long X, long Y), List<FieldSurveyPoint>> _buckets = new();

            public SurveyPointSpatialIndex(IEnumerable<FieldSurveyPoint> points, double radius)
            {
                _cellSize = Math.Max(0.1, radius);
                foreach (var point in points)
                {
                    if (point == null || point.IsOutlier ||
                        !double.IsFinite(point.X) || !double.IsFinite(point.Y)) continue;
                    var key = ((long)Math.Floor(point.X / _cellSize),
                               (long)Math.Floor(point.Y / _cellSize));
                    if (!_buckets.TryGetValue(key, out var bucket))
                        _buckets[key] = bucket = new List<FieldSurveyPoint>();
                    bucket.Add(point);
                }
            }

            public bool TryFindNearest(double x, double y, double radius,
                HashSet<FieldSurveyPoint> used, out FieldSurveyPoint? nearest)
            {
                nearest = null;
                double bestDistance2 = radius * radius;
                long bx = (long)Math.Floor(x / _cellSize);
                long by = (long)Math.Floor(y / _cellSize);
                for (long dy = -1; dy <= 1; dy++)
                for (long dx = -1; dx <= 1; dx++)
                {
                    if (!_buckets.TryGetValue((bx + dx, by + dy), out var bucket)) continue;
                    foreach (var point in bucket)
                    {
                        if (used.Contains(point)) continue;
                        double ex = point.X - x, ny = point.Y - y;
                        double distance2 = ex * ex + ny * ny;
                        if (distance2 <= bestDistance2)
                        {
                            bestDistance2 = distance2;
                            nearest = point;
                        }
                    }
                }
                return nearest != null;
            }
        }

        /// <summary>
        /// Загружает чистые тайлы космоса (зум 21 с автооткатом на 20/19/18 при отсутствии 21-го)
        /// по координатам МСК-25, выделяет контуры в цвете без зелени и подтягивает их к пикетам.
        /// Под кронами деревьев линия останавливается и ставится маркер '?'.
        /// </summary>
                public static UnderlayAnalysisResult ExtractGuidesFromSatelliteZoom(
            double minE,
            double minN,
            double maxE,
            double maxN,
            UnifiedProjectModel project,
            IReadOnlyList<FieldSurveyPoint> surveyPoints,
            Func<double, double, (double Lat, double Lon)> mskToWgs84,
            SKBitmap? fallbackCleanCanvasBitmap = null,
            double snapToSurveyRadiusM = 4.0,
            RasterVectorizationPass pass = RasterVectorizationPass.GreenAreas)
        {
            // Источник — только постоянный кэш выбранного провайдера.
            // Открытый экранный bitmap намеренно не используется, сетевых запросов нет.
            var cached = GeoAndRasterEngine.BuildCachedSatelliteRasterForMskBox(
                minE, minN, maxE, maxN, mskToWgs84, maxZoom: 23, minZoom: 14);
            if (cached.Bitmap == null)
                return new UnderlayAnalysisResult(0, 0, 0, 0, cached.Summary);

            using var raster = cached.Bitmap;
            var result = ExtractRoofsInsideMskBox(
                raster, minE, minN, maxE, maxN, project, surveyPoints, int.MaxValue, snapToSurveyRadiusM, pass);
            string summary = $"{result.Summary} Источник: {cached.Summary}";
            SessionBlackBoxLogger.Log("Машинное зрение", summary);
            return result with { UsedZoom = cached.UsedZoom, Summary = summary };
        }

        public static void AddReviewQuestionMarker(UnifiedProjectModel project, double x, double y, string reason)
        {
            var qEnt = new CadPolylineEntity
            {
                LayerName = GuideLayerName,
                NetworkType = "Требует проверки (?)",
                Material = "NEEDS_REVIEW_Q",
                BlockName = GuideBlockTag,
                FieldSemantics = $"? {reason}",
                WorkStatus = EngineeringWorkStatus.Existing,
                IsVisible = true
            };

            qEnt.Points.Add((x, y));
            project.CadEntities.Add(qEnt);
        }

        private static List<(double X, double Y)> FitContourToSurveyPoints(
            List<(double X, double Y)> contour,
            SurveyPointSpatialIndex surveyIndex,
            bool isClosedBuilding,
            double maxSnapDist,
            out int matchedAnchors)
        {
            var res = contour.ToList();
            matchedAnchors = 0;
            if (res.Count < 2 || !double.IsFinite(maxSnapDist) || maxSnapDist <= 0) return res;

            if (surveyIndex == null) return res;
            bool isClosed = res.Count > 2 &&
                Math.Abs(res[0].X - res[^1].X) <= 1e-6 &&
                Math.Abs(res[0].Y - res[^1].Y) <= 1e-6;
            int vertexCount = isClosed ? res.Count - 1 : res.Count;

            var anchors = new List<(int VertexIdx, Point2D Src, Point2D Dst)>();
            var usedPts = new HashSet<FieldSurveyPoint>();

            for (int i = 0; i < vertexCount; i++)
            {
                var v = new Point2D(res[i].X, res[i].Y);
                if (surveyIndex.TryFindNearest(v.X, v.Y, maxSnapDist, usedPts, out var best) && best != null)
                {
                    usedPts.Add(best);
                    anchors.Add((i, v, new Point2D(best.X, best.Y)));
                }
            }

            if (isClosedBuilding && anchors.Count >= 2)
            {
                var a0 = anchors[0];
                var a1 = anchors.OrderByDescending(a => SmartGeometryEngine.Distance(a0.Dst, a.Dst)).First();
                var srcVec = a1.Src - a0.Src;
                var dstVec = a1.Dst - a0.Dst;

                if (srcVec.Length > 1.0 && dstVec.Length > 1.0)
                {
                    double scale = Math.Clamp(dstVec.Length / srcVec.Length, 0.75, 1.30);
                    double dAng = Math.Atan2(dstVec.Y, dstVec.X) - Math.Atan2(srcVec.Y, srcVec.X);
                    double cosA = Math.Cos(dAng), sinA = Math.Sin(dAng);

                    for (int i = 0; i < res.Count; i++)
                    {
                        var rel = new Point2D(res[i].X, res[i].Y) - a0.Src;
                        res[i] = (a0.Dst.X + (rel.X * cosA - rel.Y * sinA) * scale,
                                  a0.Dst.Y + (rel.X * sinA + rel.Y * cosA) * scale);
                    }
                }
            }

            foreach (var anc in anchors)
                res[anc.VertexIdx] = (anc.Dst.X, anc.Dst.Y);
            matchedAnchors = anchors.Count;
            if (isClosed && res.Count > 1) res[^1] = res[0];

            return res;
        }

        /// <summary>
        /// «▶ Плей»: берёт оцифрованные контуры космоса (RASTER_RAW_CONTOUR) и расставляет их по вашим полевым
        /// пикетам: здания — последовательным обходом с посадкой вершин на пикеты, покрытия — замкнутым контуром
        /// с дугами и запретом всплесков. Служебные контуры после этого удаляются.
        /// </summary>
        public static int ApplyRasterContoursToSurveyPoints(
            UnifiedProjectModel project,
            IReadOnlyList<FieldSurveyPoint> surveyPoints,
            double corridorM = 2.5,
            double snapRadiusM = 2.0)
        {
            // В работу идут только контуры, которые пользователь явно принял.
            // Без однозначной привязки к полевым кодам контур остаётся кандидатом на проверку.
            var contours = project.CadEntities
                .Where(e => string.Equals(e.Material, "RASTER_RAW_CONTOUR", StringComparison.Ordinal) &&
                            string.Equals(e.BlockName, "RASTER_ACCEPTED", StringComparison.Ordinal) &&
                            string.Equals(e.LayerName, NonGreenLayerName, StringComparison.Ordinal) &&
                            e.Points.Count >= 3)
                .ToList();

            int made = 0;
            foreach (var contour in contours)
            {
                var rasterRing = contour.Points
                    .Select(p => new Point2D(p.X, p.Y))
                    .ToList();

                if (!FieldPointContourBindingEngine.TryBind(
                        rasterRing, surveyPoints, project, out var binding,
                        corridorMeters: corridorM, snapRadiusMeters: snapRadiusM))
                    continue;

                var entity = new CadPolylineEntity
                {
                    LayerName = binding.Type.LayerName,
                    NetworkType = binding.Type.NetworkType,
                    Material = binding.Type.NormalizedCode,
                    BlockName = "USER_STITCHED",
                    FieldSemantics = $"PLAY|RASTER->FIELD_POINTS|CODE={binding.Type.NormalizedCode}|FIELD={binding.Type.ExtractedSemantics}|PTS={binding.NearbyPointCount}|SNAPPED={binding.SnappedVertices}",
                    WorkStatus = EngineeringWorkStatus.Existing,
                    IsEngineeringNetwork = binding.Type.IsEngineeringNetwork,
                    IsUserEdited = true
                };

                for (int i = 0; i < binding.Coordinates.Count; i++)
                {
                    var point = binding.Coordinates[i];
                    entity.Points.Add((point.X, point.Y));
                    entity.PointZ.Add(i < binding.ElevationsZ.Count ? binding.ElevationsZ[i] : 0.0);
                }

                project.CadEntities.Add(entity);
                project.CadEntities.Remove(contour);
                made++;
            }

            if (made > 0)
            {
                project.RebuildLayerStatesFromEntities();
                SessionBlackBoxLogger.Log("Машинное зрение",
                    $"«Плей»: создано {made} площадных объектов по кодам привязанных полевых точек; " +
                    $"неоднозначных/непривязанных контуров оставлено для проверки: {contours.Count - made}.");
            }

            return made;
        }

                private static double ContourDistanceM((double WX, double WY) a, (double WX, double WY) b) =>
            Math.Sqrt((a.WX - b.WX) * (a.WX - b.WX) + (a.WY - b.WY) * (a.WY - b.WY));

        private static double ContourPerimeterM(List<(double WX, double WY)> pts)
        {
            double sum = 0.0;
            for (int i = 0; i < pts.Count - 1; i++) sum += ContourDistanceM(pts[i], pts[i + 1]);
            if (pts.Count >= 3) sum += ContourDistanceM(pts[^1], pts[0]);
            return sum;
        }

        private static double ContourAreaM2(List<(double WX, double WY)> pts)
        {
            if (pts.Count < 3) return 0.0;
            double s = 0.0;
            for (int i = 0; i < pts.Count; i++)
            {
                var a = pts[i];
                var b = pts[(i + 1) % pts.Count];
                s += a.WX * b.WY - b.WX * a.WY;
            }
            return s * 0.5;
        }

        private static bool ContourIsStraightWithinM(List<(double WX, double WY)> pts, double toleranceM)
        {
            if (pts.Count < 3) return true;
            var a = pts[0];
            var b = pts[^1];
            double dx = b.WX - a.WX, dy = b.WY - a.WY;
            double len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-6) return false;

            foreach (var p in pts)
            {
                double cross = Math.Abs(dx * (p.WY - a.WY) - dy * (p.WX - a.WX)) / len;
                if (cross > toleranceM) return false;
            }
            return true;
        }

        private static bool ContourHasSelfIntersection(List<(double WX, double WY)> pts)
        {
            int n = pts.Count;
            if (n < 4) return false;

            for (int i = 0; i < n - 1; i++)
            {
                for (int j = i + 2; j < n - 1; j++)
                {
                    if (i == 0 && j == n - 2) continue;
                    if (SegmentsCrossM(pts[i], pts[i + 1], pts[j], pts[j + 1])) return true;
                }
            }
            return false;
        }

        private static bool SegmentsCrossM((double WX, double WY) a, (double WX, double WY) b,
                                           (double WX, double WY) c, (double WX, double WY) d)
        {
            static double Cross((double WX, double WY) p, (double WX, double WY) q, (double WX, double WY) r) =>
                (q.WX - p.WX) * (r.WY - p.WY) - (q.WY - p.WY) * (r.WX - p.WX);

            double c1 = Cross(a, b, c), c2 = Cross(a, b, d);
            double c3 = Cross(c, d, a), c4 = Cross(c, d, b);
            return c1 * c2 < -1e-7 && c3 * c4 < -1e-7;
        }


        /// <summary>
        /// Совместимый вход для спутниковой векторизации: использует максимальный полный уровень локального кэша.
        /// Источник и геометрия изображения задаются вызывающим окном, а не движком распознавания.
        /// </summary>
        public static UnderlayAnalysisResult ExtractRoofsFromSatelliteZoom(
            double minE,
            double minN,
            double maxE,
            double maxN,
            UnifiedProjectModel project,
            IReadOnlyList<FieldSurveyPoint> surveyPoints,
            Func<double, double, (double Lat, double Lon)> mskToWgs84,
            SKBitmap? fallbackCleanCanvasBitmap = null,
            int maxRoofs = int.MaxValue,
            RasterVectorizationPass pass = RasterVectorizationPass.GreenAreas)
        {
            // Старый публичный вход перенаправлен на тот же строгий путь из локального кэша.
            return ExtractGuidesFromSatelliteZoom(
                minE, minN, maxE, maxN, project, surveyPoints, mskToWgs84,
                fallbackCleanCanvasBitmap, snapToSurveyRadiusM: 4.0, pass: pass);
        }

        // OpenCV держит несколько полноразмерных Mat и масок одновременно.
        // Не запускаем тяжёлый проход, если прогнозируемый пик памяти превышает
        // доступный бюджет CLR: лучше попросить уменьшить рамку, чем уронить CAD.
        private static bool TryEnsureVisionMemoryBudget(int width, int height, out string warning)
        {
            long pixels = checked((long)width * height);
            long estimatedBytes = checked(pixels * 24L + 256L * 1024 * 1024);
            long availableBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            long managedBytes = GC.GetTotalMemory(false);
            if (availableBytes > 0 && availableBytes - managedBytes < estimatedBytes)
            {
                double requiredGb = estimatedBytes / 1024d / 1024d / 1024d;
                double availableGb = Math.Max(0, availableBytes - managedBytes) / 1024d / 1024d / 1024d;
                warning = $"Анализ растра безопасно остановлен до выделения больших буферов: для участка {width:N0}×{height:N0} ориентировочно требуется до {requiredGb:F1} ГБ, доступный бюджет CLR сейчас около {availableGb:F1} ГБ. Уменьшите рамку или освободите память и повторите. Исходные тайлы, точки и геометрия не изменены.";
                return false;
            }
            warning = string.Empty;
            return true;
        }

        /// <summary>
        /// Первичная векторизация собранного геопривязанного спутникового растра в рамке.
        /// Возвращает временные контуры для проверки; классификация и посадка на OTXF выполняются отдельно.
        /// </summary>
        /// <summary>
        /// Выполняет оба цветовых прохода по одной и той же полной мозаике локального кэша.
        /// Первый проход выделяет зелень, второй — все остальные классы и семантические гипотезы.
        /// </summary>
        public static UnderlayAnalysisResult ExtractBothPassesFromSatelliteZoom(
            double minE,
            double minN,
            double maxE,
            double maxN,
            UnifiedProjectModel project,
            IReadOnlyList<FieldSurveyPoint> surveyPoints,
            Func<double, double, (double Lat, double Lon)> mskToWgs84,
            double snapToSurveyRadiusM = 4.0)
        {
            var cached = GeoAndRasterEngine.BuildCachedSatelliteRasterForMskBox(
                minE, minN, maxE, maxN, mskToWgs84, maxZoom: 23, minZoom: 14);
            if (cached.Bitmap == null)
                return new UnderlayAnalysisResult(0, 0, 0, 0, cached.Summary);

            using var raster = cached.Bitmap;
            var green = ExtractRoofsInsideMskBox(
                raster, minE, minN, maxE, maxN, project, surveyPoints,
                int.MaxValue, snapToSurveyRadiusM, RasterVectorizationPass.GreenAreas);
            var nonGreen = ExtractRoofsInsideMskBox(
                raster, minE, minN, maxE, maxN, project, surveyPoints,
                int.MaxValue, snapToSurveyRadiusM, RasterVectorizationPass.NonGreenContours);

            string summary =
                $"Векторизация открытого растра: два прохода по одной мозаике Z{cached.UsedZoom}. " +
                $"Зелёные кандидаты: {green.ContoursDetected}; незелёные контуры: {nonGreen.ContoursDetected}; " +
                $"привязано к полевым точкам: {green.MatchedToSurveyPoints + nonGreen.MatchedToSurveyPoints}; " +
                $"маркеров проверки: {green.ReviewMarkersCount + nonGreen.ReviewMarkersCount}. " +
                $"Источник: {cached.Summary} Дополнительно: {nonGreen.Summary}";
            return new UnderlayAnalysisResult(
                green.ContoursDetected + nonGreen.ContoursDetected,
                green.MatchedToSurveyPoints + nonGreen.MatchedToSurveyPoints,
                green.ReviewMarkersCount + nonGreen.ReviewMarkersCount,
                cached.UsedZoom,
                summary);
        }

        public static UnderlayAnalysisResult ExtractRoofsInsideMskBox(
            SKBitmap rasterBox,
            double minE,
            double minN,
            double maxE,
            double maxN,
            UnifiedProjectModel project,
            IReadOnlyList<FieldSurveyPoint> surveyPoints,
            int maxRoofs = int.MaxValue,
            double snapToSurveyRadiusM = 4.0,
            RasterVectorizationPass pass = RasterVectorizationPass.GreenAreas)
        {
            ClearVectorizationPass(project, pass);
            int removedTemporary = project.CadEntities.RemoveAll(e =>
                string.Equals(e.BlockName, GuideBlockTag, StringComparison.Ordinal) &&
                string.Equals(e.LayerName, GuideLayerName, StringComparison.OrdinalIgnoreCase));
            if (removedTemporary > 0) project.RebuildLayerStatesFromEntities();

            if (rasterBox == null || rasterBox.Width < 24 || rasterBox.Height < 24)
                return new UnderlayAnalysisResult(0, 0, 0, 0, "Рамка слишком мала для оцифровки.");

            _ = maxRoofs; // Сохранён для совместимости со старыми вызовами; лимита объектов больше нет.

            double spanE = Math.Max(0.001, maxE - minE);
            double spanN = Math.Max(0.001, maxN - minN);
            int imgW = rasterBox.Width;
            int imgH = rasterBox.Height;
            string rasterFingerprint = ComputeRasterFingerprint(rasterBox);
            if (!TryEnsureVisionMemoryBudget(imgW, imgH, out string memoryWarning))
                return new UnderlayAnalysisResult(0, 0, 0, 0, memoryWarning);

            // Пиксельные координаты относятся к центрам пикселей, а не к их внешним границам.
            (double WX, double WY) PixelToMsk(double px, double py) =>
                (minE + ((px + 0.5) / imgW) * spanE,
                 maxN - ((py + 0.5) / imgH) * spanN);

            using var matBgr = ConvertSkBitmapToMat(rasterBox);
            if (matBgr.Empty())
                return new UnderlayAnalysisResult(0, 0, 0, 0, "Не удалось декодировать фрагмент открытой подложки.");

            using var validMask = BuildOpaquePixelMask(rasterBox);
            int transparentPixels = imgW * imgH - Cv2.CountNonZero(validMask);
            using var invalidMask = new Mat();
            Cv2.BitwiseNot(validMask, invalidMask);

            using var matLab = new Mat();
            Cv2.CvtColor(matBgr, matLab, ColorConversionCodes.BGR2Lab);

            // Центры кластеров обучаются на уменьшенной копии, но затем каждый пиксель
            // исходного растра классифицируется отдельно. Границы больше не растягиваются
            // из грубой карты 768 px на всю мозаику.
            int sampleMaxSide = 768;
            double scale = Math.Min(1.0, sampleMaxSide / (double)Math.Max(imgW, imgH));
            int sampleW = Math.Max(1, (int)Math.Round(imgW * scale));
            int sampleH = Math.Max(1, (int)Math.Round(imgH * scale));

            using var labSmall8 = new Mat();
            Cv2.Resize(matLab, labSmall8, new OpenCvSharp.Size(sampleW, sampleH),
                interpolation: InterpolationFlags.Area);
            using var validSmall = new Mat();
            Cv2.Resize(validMask, validSmall, new OpenCvSharp.Size(sampleW, sampleH),
                interpolation: InterpolationFlags.Nearest);
            using var labSmall32 = new Mat();
            labSmall8.ConvertTo(labSmall32, MatType.CV_32FC3);

            var trainingValues = new List<float>(sampleW * sampleH * 3);
            for (int y = 0; y < sampleH; y++)
            {
                for (int x = 0; x < sampleW; x++)
                {
                    if (validSmall.At<byte>(y, x) == 0) continue;
                    Vec3f pixel = labSmall32.At<Vec3f>(y, x);
                    trainingValues.Add(pixel.Item0);
                    trainingValues.Add(pixel.Item1);
                    trainingValues.Add(pixel.Item2);
                }
            }

            const int clusterCount = SatelliteLabClusterCount;
            int trainingCount = trainingValues.Count / 3;
            if (trainingCount < clusterCount)
                return new UnderlayAnalysisResult(0, 0, 0, 0,
                    "Первый проход отменён: в собранном растре недостаточно непрозрачных пикселей для сегментации.");

            using var sampleRows = new Mat(trainingCount, 3, MatType.CV_32FC1);
            System.Runtime.InteropServices.Marshal.Copy(trainingValues.ToArray(), 0,
                sampleRows.Data, trainingValues.Count);
            using var labels = new Mat();
            using var centers = new Mat();
            Cv2.Kmeans(sampleRows, clusterCount, labels,
                TermCriteria.Both(40, 0.25), attempts: 3,
                flags: KMeansFlags.PpCenters, centers: centers);

            var fullLabels = new byte[imgW * imgH];
            for (int y = 0; y < imgH; y++)
            {
                for (int x = 0; x < imgW; x++)
                {
                    int index = y * imgW + x;
                    if (validMask.At<byte>(y, x) == 0)
                    {
                        fullLabels[index] = byte.MaxValue;
                        continue;
                    }

                    Vec3b pixel = matLab.At<Vec3b>(y, x);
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
                    fullLabels[index] = (byte)bestCluster;
                }
            }

            using var labelsFull = new Mat(imgH, imgW, MatType.CV_8UC1);
            System.Runtime.InteropServices.Marshal.Copy(fullLabels, 0,
                labelsFull.Data, fullLabels.Length);

            // HSV-маска используется только для разделения двух независимых проходов.
            // Цвет не назначает тип объекта: окончательный код определяется полевыми точками.
            using var hsv = new Mat();
            Cv2.CvtColor(matBgr, hsv, ColorConversionCodes.BGR2HSV);
            using var greenPixels = new Mat();
            // Расширенная маска оттенков: не отсекаем светлую, тусклую и желтовато-зелёную
            // растительность только потому, что насыщенность/яркость ниже прежнего порога.
            Cv2.InRange(hsv, new Scalar(20, 20, 25), new Scalar(105, 255, 255), greenPixels);

            using var kernel = Cv2.GetStructuringElement(
                MorphShapes.Rect, new OpenCvSharp.Size(3, 3));

            var surveyIndex = new SurveyPointSpatialIndex(surveyPoints, snapToSurveyRadiusM);
            int added = 0;
            int archived = 0;
            int matchedSurveyPoints = 0;
            var nonGreenClusterIds = new HashSet<int>();
            int contoursSeen = 0;
            int smallContoursFiltered = 0;
            var clusterDiagnostics = new List<string>(clusterCount);
            double pixelAreaM2 = spanE * spanN / (imgW * (double)imgH);

            for (int clusterId = 0; clusterId < clusterCount; clusterId++)
            {
                // Lab-кластер получает только предварительную спектральную подсказку.
                // Она помогает оператору найти зелень/тени, но не является финальной классификацией.
                double clusterL = centers.At<float>(clusterId, 0);
                double clusterA = centers.At<float>(clusterId, 1) - 128.0;
                string clusterHint =
                    clusterA < -7.0 ? "GREEN_LIKE" :
                    clusterL < 72.0 ? "SHADOW_LIKE" : "OTHER";
                string clusterLabel =
                    clusterHint == "GREEN_LIKE" ? "Кандидат растительности" :
                    clusterHint == "SHADOW_LIKE" ? "Кандидат тени/помехи" :
                    "Кандидат поверхности";

                using var mask = new Mat();
                Cv2.InRange(labelsFull, new Scalar(clusterId), new Scalar(clusterId), mask);

                int clusterPixels = Cv2.CountNonZero(mask);
                if (clusterPixels == 0) continue;
                using var greenInCluster = new Mat();
                Cv2.BitwiseAnd(mask, greenPixels, greenInCluster);
                double greenRatio = Cv2.CountNonZero(greenInCluster) / (double)clusterPixels;
                // Не требуем прежние 35% узкой HSV-маски: светлые и приглушённые
                // оттенки могут иметь меньшую долю пикселей в ней. Кластер считается
                // зелёным кандидатом по расширенной HSV-доле ИЛИ по Lab-компоненте a*.
                // Это расширяет обнаружение; окончательный тип остаётся кандидатом для проверки.
                bool isGreenCluster = greenRatio >= 0.20 || clusterA <= -5.0;
                bool belongsToSelectedPass = pass == RasterVectorizationPass.GreenAreas
                    ? isGreenCluster
                    : !isGreenCluster;
                clusterDiagnostics.Add(
                    $"C{clusterId}: L={clusterL:F1}, a={clusterA:F1}, b={centers.At<float>(clusterId, 2) - 128.0:F1}, " +
                    $"HSVgreen={greenRatio:P1}, hint={clusterHint}, selected={(belongsToSelectedPass ? 1 : 0)}, px={clusterPixels}");
                if (!isGreenCluster) nonGreenClusterIds.Add(clusterId);

                // Прозрачные швы мозаики исключаем до и после морфологии:
                // закрытие не должно превращать пустой участок между тайлами в чёрный объект.
                mask.SetTo(Scalar.Black, invalidMask);
                Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);
                mask.SetTo(Scalar.Black, invalidMask);

                Cv2.FindContours(
                    mask,
                    out OpenCvSharp.Point[][] contours,
                    out _,
                    RetrievalModes.External,
                    ContourApproximationModes.ApproxSimple);

                foreach (var contour in contours)
                {
                    contoursSeen++;
                    if (contour.Length < 3) continue;
                    double contourAreaM2 = Math.Abs(Cv2.ContourArea(contour)) * pixelAreaM2;
                    if (contourAreaM2 < 0.25)
                    {
                        // Микрофрагменты остаются в исходном растре, но не материализуются
                        // в сотни тысяч тяжёлых CAD-полилиний. Полевые точки и растр не меняются.
                        smallContoursFiltered++;
                        continue;
                    }

                    var approx = Cv2.ApproxPolyDP(contour, 0.8, true);
                    if (approx.Length < 3) approx = contour;

                    var poly = new List<Point2D>(approx.Length + 1);
                    foreach (var pixel in approx)
                    {
                        var world = PixelToMsk(pixel.X, pixel.Y);
                        var point = new Point2D(world.WX, world.WY);
                        if (poly.Count == 0 ||
                            Math.Sqrt(Math.Pow(point.X - poly[^1].X, 2) + Math.Pow(point.Y - poly[^1].Y, 2)) > 0.001)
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

                    // Сохраняем неизменяемую геометрию исходного растра один раз.
                    // Архив не участвует в Play и не удаляется очисткой рабочих проходов.
                    string sourceKey = $"RASTER_SOURCE|{rasterFingerprint}|{imgW}x{imgH}|{minE:F3}|{minN:F3}|{maxE:F3}|{maxN:F3}|CL={clusterId}|IDX={contoursSeen}";
                    bool sourceAlreadyStored = project.CadEntities.Any(e =>
                        string.Equals(e.BlockName, "RASTER_SOURCE_ARCHIVE", StringComparison.Ordinal) &&
                        (e.FieldSemantics ?? string.Empty).StartsWith(sourceKey + "|", StringComparison.Ordinal));
                    if (!sourceAlreadyStored)
                    {
                        var sourceEntity = new CadPolylineEntity
                        {
                            LayerName = "Векторизация_ИсходныеКонтуры",
                            NetworkType = isGreenCluster ? "Исходный контур — зелёный кластер" : "Исходный контур — прочий кластер",
                            Material = "RASTER_RAW_CONTOUR",
                            BlockName = "RASTER_SOURCE_ARCHIVE",
                            FieldSemantics = sourceKey + $"|GREEN_RATIO={greenRatio:F3}|LAB={clusterL:F1},{clusterA:F1},{centers.At<float>(clusterId, 2) - 128.0:F1}|HINT={clusterHint}",
                            WorkStatus = EngineeringWorkStatus.Existing,
                            IsVisible = false
                        };
                        foreach (var point in poly)
                        {
                            sourceEntity.Points.Add((point.X, point.Y));
                        }
                        project.CadEntities.Add(sourceEntity);
                        archived++;
                    }

                    if (!belongsToSelectedPass) continue;

                    // Pixel-derived contour vertices are anchored to nearby non-outlier
                    // field survey points. The measured coordinates remain authoritative;
                    // only contour vertices within the configured snap radius are adjusted.
                    var fitted = FitContourToSurveyPoints(
                        poly.Select(p => (p.X, p.Y)).ToList(),
                        surveyIndex, false, snapToSurveyRadiusM,
                        out int matchedOnContour);
                    matchedSurveyPoints += matchedOnContour;
                    poly = fitted.Select(p => new Point2D(p.X, p.Y)).ToList();

                    // Рабочая копия относится только к выбранному проходу; архив остаётся неизменным.
                    var ent = new CadPolylineEntity
                    {
                        LayerName = pass == RasterVectorizationPass.GreenAreas ? VegetationLayerName : NonGreenLayerName,
                        NetworkType = pass == RasterVectorizationPass.GreenAreas
                            ? "Зелёные участки — кандидаты"
                            : "Незелёные контуры — кандидаты",
                        Material = "RASTER_RAW_CONTOUR",
                        BlockName = pass == RasterVectorizationPass.GreenAreas ? "RASTER_GREEN_PASS" : "RASTER_NON_GREEN_PASS",
                        FieldSemantics = $"RASTER|KMEANS_LAB|PASS={pass}|CLUSTER={clusterId}|GREEN_RATIO={greenRatio:F3}|LAB={clusterL:F1},{clusterA:F1},{centers.At<float>(clusterId, 2) - 128.0:F1}|HINT={clusterHint}",
                        WorkStatus = EngineeringWorkStatus.Existing,
                        IsVisible = true
                    };

                    foreach (var point in poly)
                    {
                        ent.Points.Add((point.X, point.Y));
                    }

                    project.CadEntities.Add(ent);
                    added++;

                }
            }

            RasterSemanticCandidateEngine.Result semantic = pass == RasterVectorizationPass.NonGreenContours
                ? RasterSemanticCandidateEngine.AddCandidates(
                    labelsFull, clusterCount, PixelToMsk, project, stageId: 1, allowedClusterIds: nonGreenClusterIds)
                : new RasterSemanticCandidateEngine.Result(0, 0, 0, 0);
            int semanticAdded = semantic.Roads + semantic.Roofs + semantic.LargeAreas;
            added += semanticAdded;

            if (added > 0 || archived > 0) project.RebuildLayerStatesFromEntities();

            string passTitle = pass == RasterVectorizationPass.GreenAreas
                ? "зелёные участки"
                : "контуры без зелёных участков";
            string summary =
                $"Проход «{passTitle}»: растр {imgW}×{imgH} px; рамка МСК-25 E={minE:F2}…{maxE:F2}, N={minN:F2}…{maxN:F2}; " +
                $"кандидатов выбранного прохода {added}; новых исходных контуров в архиве {archived}; " +
                $"семантических гипотез: дороги {semantic.Roads}, крыши {semantic.Roofs}, крупные площади {semantic.LargeAreas}; " +
                $"привязано вершин к полевым точкам {matchedSurveyPoints}; " +
                $"кластеров Lab/K-means {clusterCount}; контуры по кластерам: {string.Join("; ", clusterDiagnostics)}; контуров просмотрено {contoursSeen}; " +
                $"микрофрагментов менее 0,25 м² пропущено {smallContoursFiltered}; прозрачных пикселей мозаики исключено {transparentPixels}.";
            SessionBlackBoxLogger.Log("Машинное зрение", summary);
            return new UnderlayAnalysisResult(added, matchedSurveyPoints, 0, 0, summary);
        }

        

                
        /// <summary>
        /// Второй проход по УЖЕ подготовленному растру, из которого предыдущим этапом исключена
        /// растительность. Этот метод не выполняет повторную классификацию/удаление зелени и не
        /// обращается к сетевому источнику или кэшу: вызывающий код передаёт готовый bitmap.
        /// Результаты второго прохода хранятся отдельно от первого прохода и не очищают его сущности.
        /// </summary>
        /// <summary>
        /// Помечает подтверждённые оператором контуры первого прохода как обратимые
        /// исключения для второго прохода. Сами исходные контуры не удаляются.
        /// </summary>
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
                     string.Equals(contour.BlockName, "RASTER_ACCEPTED", StringComparison.Ordinal) ||
                     string.Equals(contour.BlockName, "RASTER_GREEN_PASS", StringComparison.Ordinal) ||
                     string.Equals(contour.BlockName, "RASTER_NON_GREEN_PASS", StringComparison.Ordinal)) &&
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

        /// <summary>
        /// Отменяет пометку шумового исключения, не удаляя и не перестраивая исходный контур первого прохода.
        /// </summary>
        public static int RestoreFirstPassNoiseExclusions(UnifiedProjectModel project)
        {
            if (project == null) return 0;
            int restored = 0;
            foreach (var contour in project.CadEntities.Where(e =>
                string.Equals(e.Material, "RASTER_FIRST_PASS_EXCLUSION", StringComparison.Ordinal) &&
                (string.Equals(e.BlockName, GuideBlockTag, StringComparison.Ordinal) ||
                 string.Equals(e.BlockName, "RASTER_ACCEPTED", StringComparison.Ordinal) ||
                 string.Equals(e.BlockName, "RASTER_GREEN_PASS", StringComparison.Ordinal) ||
                 string.Equals(e.BlockName, "RASTER_NON_GREEN_PASS", StringComparison.Ordinal))))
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

            // Обратимо восстанавливаем кандидаты второго прохода, помеченные шумом.
            foreach (var guide in project.CadEntities.Where(e =>
                string.Equals(e.Material, "RASTER_STAGE2_NOISE_EXCLUSION", StringComparison.Ordinal) &&
                (string.Equals(e.BlockName, "VISION_GUIDE_STAGE2_TEMP", StringComparison.Ordinal) ||
                 string.Equals(e.BlockName, "RASTER_STAGE2_ACCEPTED", StringComparison.Ordinal))))
            {
                string semantics = guide.FieldSemantics ?? string.Empty;
                bool wasUserEdited = semantics.Contains("|PREV_USER_EDITED=1", StringComparison.Ordinal);
                bool wasVisible = !semantics.Contains("|PREV_VISIBLE=0", StringComparison.Ordinal);
                guide.Material = "RASTER_STAGE2_RAW_CONTOUR";
                guide.FieldSemantics = semantics
                    .Replace("|PREV_USER_EDITED=1", string.Empty, StringComparison.Ordinal)
                    .Replace("|PREV_USER_EDITED=0", string.Empty, StringComparison.Ordinal)
                    .Replace("|PREV_VISIBLE=1", string.Empty, StringComparison.Ordinal)
                    .Replace("|PREV_VISIBLE=0", string.Empty, StringComparison.Ordinal)
                    .Replace("|STAGE2_NOISE_EXCLUSION|REVERSIBLE", string.Empty, StringComparison.Ordinal);
                guide.IsUserEdited = wasUserEdited;
                guide.IsVisible = wasVisible;
                restored++;
            }

            if (restored > 0) project.RebuildLayerStatesFromEntities();
            return restored;
        }

        public static int RegisterSecondPassNoiseExclusions(
            UnifiedProjectModel project,
            IEnumerable<CadPolylineEntity> confirmedNoiseContours)
        {
            if (project == null || confirmedNoiseContours == null) return 0;
            int changed = 0;
            foreach (var guide in confirmedNoiseContours.Distinct())
            {
                bool isStage2 =
                    string.Equals(guide.Material, "RASTER_STAGE2_RAW_CONTOUR", StringComparison.Ordinal) &&
                    (string.Equals(guide.BlockName, "VISION_GUIDE_STAGE2_TEMP", StringComparison.Ordinal) ||
                     string.Equals(guide.BlockName, "RASTER_STAGE2_ACCEPTED", StringComparison.Ordinal));
                if (!project.CadEntities.Contains(guide) || !isStage2 || guide.Points.Count < 3)
                    continue;

                bool wasUserEdited = guide.IsUserEdited;
                bool wasVisible = guide.IsVisible;
                guide.Material = "RASTER_STAGE2_NOISE_EXCLUSION";
                guide.FieldSemantics = (guide.FieldSemantics ?? string.Empty) +
                    $"|PREV_USER_EDITED={(wasUserEdited ? 1 : 0)}|PREV_VISIBLE={(wasVisible ? 1 : 0)}|STAGE2_NOISE_EXCLUSION|REVERSIBLE";
                guide.IsUserEdited = true;
                guide.IsVisible = false;
                changed++;
            }
            if (changed > 0) project.RebuildLayerStatesFromEntities();
            return changed;
        }

        /// <summary>
        /// Второй проход из локального спутникового кэша. Собирается только исходная мозаика;
        /// первый проход и его векторизация повторно не запускаются, сетевых запросов нет.
        /// </summary>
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

        /// <summary>
        /// Второй проход по исходному растру с исключением подтверждённых шумовых контуров
        /// первого прохода. Исключения восстанавливаются из сохранённой геометрии проекта,
        /// растеризуются в маску и вырезаются из каждой маски кластеров до поиска контуров.
        /// Исходный растр и контуры первого прохода не изменяются.
        /// </summary>
        private static bool IsFirstPassGreenCandidate(CadPolylineEntity entity)
        {
            if (entity == null) return false;
            string semantics = entity.FieldSemantics ?? string.Empty;
            // Match the first-pass selection rule exactly. HINT is only a Lab-centre
            // description; it is not the selected-pass criterion.
            foreach (string part in semantics.Split('|'))
            {
                if (!part.StartsWith("GREEN_RATIO=", StringComparison.OrdinalIgnoreCase))
                    continue;
                string raw = part.Substring("GREEN_RATIO=".Length);
                // FieldSemantics is serialized with the user's current culture. Existing
                // projects can therefore contain 0,507 while this process parses invariant
                // decimals. Normalize the decimal separator before parsing so the second pass
                // does not silently lose every first-pass green exclusion.
                string normalized = raw.Trim().Replace(',', '.');
                bool parsed = double.TryParse(normalized,
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out double ratio);
                return parsed && ratio >= 0.35;
            }

            // Compatibility with older saved projects that predate GREEN_RATIO metadata.
            return semantics.Contains("|HINT=GREEN_LIKE", StringComparison.Ordinal);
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

            var manualExclusions = project.CadEntities
                .Where(e => string.Equals(e.Material, "RASTER_FIRST_PASS_EXCLUSION", StringComparison.Ordinal) &&
                            (string.Equals(e.BlockName, GuideBlockTag, StringComparison.Ordinal) ||
                             string.Equals(e.BlockName, "RASTER_ACCEPTED", StringComparison.Ordinal) ||
                             string.Equals(e.BlockName, "RASTER_GREEN_PASS", StringComparison.Ordinal) ||
                             string.Equals(e.BlockName, "RASTER_NON_GREEN_PASS", StringComparison.Ordinal)) &&
                            e.Points.Count >= 3)
                .ToList();

            // Первый проход уже пометил спектрально вероятную зелень. Она автоматически
            // исключается из второго прохода по покрытиям/контурам, но исходные контуры
            // остаются в проекте и доступны для отдельного этапа 4 (растительность).
            var autoGreenExclusions = project.CadEntities
                .Where(e => string.Equals(e.Material, "RASTER_RAW_CONTOUR", StringComparison.Ordinal) &&
                            (string.Equals(e.BlockName, GuideBlockTag, StringComparison.Ordinal) ||
                             string.Equals(e.BlockName, "RASTER_ACCEPTED", StringComparison.Ordinal) ||
                             string.Equals(e.BlockName, "RASTER_GREEN_PASS", StringComparison.Ordinal) ||
                             string.Equals(e.BlockName, "RASTER_NON_GREEN_PASS", StringComparison.Ordinal)) &&
                            e.Points.Count >= 3 &&
                            IsFirstPassGreenCandidate(e))
                .ToList();
            var exclusions = manualExclusions.Concat(autoGreenExclusions).Distinct().ToList();
            double spanE = maxE - minE;
            double spanN = maxN - minN;
            if (!double.IsFinite(spanE) || !double.IsFinite(spanN) || spanE <= 0 || spanN <= 0)
                return new UnderlayAnalysisResult(0, 0, 0, 0, "Второй проход отменён: неверная геопривязка растра.");

            int imgW = sourceRaster.Width;
            int imgH = sourceRaster.Height;
            if (!TryEnsureVisionMemoryBudget(imgW, imgH, out string memoryWarning))
                return new UnderlayAnalysisResult(0, 0, 0, 0, memoryWarning);
            (double WX, double WY) PixelToMsk(double px, double py) =>
                (minE + ((px + 0.5) / imgW) * spanE,
                 maxN - ((py + 0.5) / imgH) * spanN);

            using var matBgr = ConvertSkBitmapToMat(sourceRaster);
            if (matBgr.Empty())
                return new UnderlayAnalysisResult(0, 0, 0, 0, "Второй проход: не удалось декодировать исходный растр.");

            // Маска исключений строится из сохранённых в проекте подтверждённых контуров.
            // Поэтому после закрытия/повторного открытия проекта не требуется угадывать шум заново.
            using var exclusionMask = new Mat(imgH, imgW, MatType.CV_8UC1, Scalar.Black);
            using var validMask = BuildOpaquePixelMask(sourceRaster);
            using var invalidMask = new Mat();
            Cv2.BitwiseNot(validMask, invalidMask);
            int transparentPixels = imgW * imgH - Cv2.CountNonZero(validMask);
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
            int manualExcludedPixels = Cv2.CountNonZero(exclusionMask);
            if (exclusions.Count > 0 && manualExcludedPixels == 0)
                return new UnderlayAnalysisResult(0, 0, 0, 0,
                    "Второй проход отменён: контуры исключений первого уровня находятся вне выбранной рамки растра.");

            // Прозрачные швы/пустоты мозаики не должны превращаться в чёрные объекты.
            exclusionMask.SetTo(Scalar.White, invalidMask);
            int excludedPixels = Cv2.CountNonZero(exclusionMask);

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
            using var validMaskSmall = new Mat();
            Cv2.Resize(validMask, validMaskSmall,
                new OpenCvSharp.Size(sampleW, sampleH),
                interpolation: InterpolationFlags.Nearest);
            // K-means обучается только на реальных пикселях вне помеченного шума
            // и вне прозрачных/пустых областей мозаики.
            var trainingValues = new List<float>(sampleW * sampleH * 3);
            for (int y = 0; y < sampleH; y++)
            {
                for (int x = 0; x < sampleW; x++)
                {
                    if (exclusionMaskSmall.At<byte>(y, x) != 0 ||
                        validMaskSmall.At<byte>(y, x) == 0)
                        continue;

                    Vec3f pixel = labSmall32.At<Vec3f>(y, x);
                    trainingValues.Add(pixel.Item0);
                    trainingValues.Add(pixel.Item1);
                    trainingValues.Add(pixel.Item2);
                }
            }

            const int clusterCount = SatelliteLabClusterCount;
            int trainingCount = trainingValues.Count / 3;
            if (trainingCount < clusterCount)
                return new UnderlayAnalysisResult(0, 0, 0, 0,
                    "Второй проход отменён: после исключения помех осталось слишком мало реальных пикселей для сегментации.");

            using var sampleRows = new Mat(trainingCount, 3, MatType.CV_32FC1);
            System.Runtime.InteropServices.Marshal.Copy(trainingValues.ToArray(), 0,
                sampleRows.Data, trainingValues.Count);
            using var labels = new Mat();
            using var centers = new Mat();
            Cv2.Kmeans(sampleRows, clusterCount, labels,
                TermCriteria.Both(40, 0.25), attempts: 3,
                flags: KMeansFlags.PpCenters, centers: centers);

            // Не растягиваем грубую карту 768 px на всю мозаику.
            // Каждый исходный пиксель получает ближайший цветовой кластер отдельно.
            var fullLabels = new byte[checked(imgW * imgH)];
            for (int y = 0; y < imgH; y++)
            {
                for (int x = 0; x < imgW; x++)
                {
                    int index = y * imgW + x;
                    if (validMask.At<byte>(y, x) == 0 ||
                        exclusionMask.At<byte>(y, x) != 0)
                    {
                        fullLabels[index] = byte.MaxValue;
                        continue;
                    }

                    Vec3b pixel = matLab.At<Vec3b>(y, x);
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
                    fullLabels[index] = (byte)bestCluster;
                }
            }

            using var labelsFull = new Mat(imgH, imgW, MatType.CV_8UC1);
            System.Runtime.InteropServices.Marshal.Copy(fullLabels, 0,
                labelsFull.Data, fullLabels.Length);

            // Только после успешного построения масок и карты кластеров заменяем
            // прежние временные кандидаты. При ошибке старый результат остаётся в проекте.
            project.CadEntities.RemoveAll(e =>
                string.Equals(e.BlockName, stage2Block, StringComparison.Ordinal));
            project.RebuildLayerStatesFromEntities();
            using var kernel = Cv2.GetStructuringElement(
                MorphShapes.Rect, new OpenCvSharp.Size(3, 3));

            int added = 0;
            int contoursSeen = 0;
            int smallContoursFiltered = 0;
            double pixelAreaM2 = spanE * spanN / (imgW * (double)imgH);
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
                    double contourAreaM2 = Math.Abs(Cv2.ContourArea(contour)) * pixelAreaM2;
                    if (contourAreaM2 < 0.25)
                    {
                        // Микрофрагменты не создают очередь из сотен тысяч ручных задач;
                        // первый проход и исходный растр остаются неизменными.
                        smallContoursFiltered++;
                        continue;
                    }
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
                    }
                    project.CadEntities.Add(entity);
                    added++;
                }
            }

            // После вычитания зелени и подтверждённых исключений запускаем
            // семантический отбор крупных дорожных/кровельных областей прямо по карте пикселей.
            // Это не создаёт CAD-объект на каждый цветовой фрагмент.
            var semantic = RasterSemanticCandidateEngine.AddCandidates(
                labelsFull, clusterCount, PixelToMsk, project, stageId: 2, excludedMask: exclusionMask);
            int semanticCount = semantic.Roads + semantic.Roofs + semantic.LargeAreas;

            if (added > 0 || semanticCount > 0) project.RebuildLayerStatesFromEntities();
            string summary =
                $"Второй проход: {added} диагностических цветовых фрагментов; " +
                $"семантические объекты: дороги {semantic.Roads}, здания/крыши {semantic.Roofs}, крупные площадки {semantic.LargeAreas}; " +
                $"проверено связных компонент {semantic.Components}; " +
                $"исключено оператором: {manualExclusions.Count}; автоматически исключено вероятной зелени: {autoGreenExclusions.Count} " +
                $"(всего масок первого уровня {exclusions.Count}, {manualExcludedPixels:N0} пикселей); " +
                $"прозрачных пикселей мозаики пропущено: {transparentPixels:N0}; " +
                $"микрофрагментов менее 0,25 м² пропущено: {smallContoursFiltered:N0}; " +
                $"общая маска исключений {excludedPixels:N0} пикселей; исходный растр сохранён; " +
                $"просмотрено контуров {contoursSeen}. Классификация выполнена по каждому исходному пикселю; уменьшенная выборка используется только для обучения цветовых центров. Это связные цветовые фрагменты, а не число готовых объектов.";
            SessionBlackBoxLogger.Log("Машинное зрение", summary);
            return new UnderlayAnalysisResult(semanticCount, 0, 0, 0, summary);
        }

        /// <summary>
        /// Этап 4: повторно анализирует исходные контуры первого прохода на исходном максимальном
        /// доступном спутниковом уровне. Подтверждённая геометрия этапов 2/3 вычитается из анализа.
        /// Оставшиеся пиксели проверяются на спектральные признаки зелёной растительности.
        /// Результат — отдельные кандидаты, а не автоматическое принятие зелёных зон.
        /// </summary>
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

            // Контуры, которые оператор явно пометил как шум первого прохода,
            // не должны повторно попадать в поиск растительности.
            var firstPass = project.CadEntities.Where(e =>
                string.Equals(e.Material, "RASTER_RAW_CONTOUR", StringComparison.Ordinal))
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
                 string.Equals(e.Material, "RASTER_STAGE2_NOISE_EXCLUSION", StringComparison.Ordinal) ||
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
                if (residualPixels == 0) { skippedByOverlay++; continue; }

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
                if (greenPixels == 0 || greenRatio < 0.22) continue;

                using var kernel = Cv2.GetStructuringElement(
                    MorphShapes.Rect, new OpenCvSharp.Size(3, 3));
                Cv2.MorphologyEx(greenMask, greenMask, MorphTypes.Close, kernel);
                Cv2.BitwiseAnd(greenMask, residualMask, greenMask);
                Cv2.FindContours(greenMask, out OpenCvSharp.Point[][] greenContours, out _,
                    RetrievalModes.External, ContourApproximationModes.ApproxSimple);

                foreach (var contour in greenContours)
                {
                    if (contour.Length < 3) continue;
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

        /// <summary>Удаляет только временные кандидаты второго прохода.</summary>
        public static int ClearSecondPassGuides(UnifiedProjectModel project)
        {
            int removed = project.CadEntities.RemoveAll(e =>
                string.Equals(e.BlockName, "VISION_GUIDE_STAGE2_TEMP", StringComparison.Ordinal));
            if (removed > 0) project.RebuildLayerStatesFromEntities();
            return removed;
        }

        /// <summary>
        /// Помечает выбранные кандидаты второго прохода для ручной проверки на третьем этапе 2D.
        /// Геометрия не меняется и не удаляется; статус сохраняется в проекте.
        /// </summary>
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

        /// <summary>Подтверждает выбранные после ручной проверки 2D-контуры второго прохода.</summary>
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

        public static UnderlayAnalysisResult ExtractNonGreenContoursInsideMskBox(
            SKBitmap rasterBox, double minE, double minN, double maxE, double maxN,
            UnifiedProjectModel project, IReadOnlyList<FieldSurveyPoint> surveyPoints,
            int maxContours = int.MaxValue)
            => ExtractRoofsInsideMskBox(rasterBox, minE, minN, maxE, maxN,
                project, surveyPoints, maxContours, pass: RasterVectorizationPass.NonGreenContours);

        public static UnderlayAnalysisResult ExtractGreenAreasInsideMskBox(
            SKBitmap rasterBox, double minE, double minN, double maxE, double maxN,
            UnifiedProjectModel project, IReadOnlyList<FieldSurveyPoint> surveyPoints,
            int maxContours = int.MaxValue)
            => ExtractRoofsInsideMskBox(rasterBox, minE, minN, maxE, maxN,
                project, surveyPoints, maxContours, pass: RasterVectorizationPass.GreenAreas);

        public static int ClearVectorizationPass(UnifiedProjectModel project, RasterVectorizationPass pass)
        {
            string blockTag = pass == RasterVectorizationPass.GreenAreas
                ? "RASTER_GREEN_PASS"
                : "RASTER_NON_GREEN_PASS";
            int removed = project.CadEntities.RemoveAll(e =>
                string.Equals(e.BlockName, blockTag, StringComparison.Ordinal));
            if (removed > 0) project.RebuildLayerStatesFromEntities();
            return removed;
        }

        public static int AcceptAllGuides(UnifiedProjectModel project, IReadOnlyList<FieldSurveyPoint> surveyPoints)
        {
            // «Принять» фиксирует просмотренную геометрию, но не переносит её в рабочие CAD-слои.
            // Посадка на полевые точки выполняется только отдельной командой «Плей».
            var guides = project.CadEntities
                .Where(e => (string.Equals(e.BlockName, GuideBlockTag, StringComparison.Ordinal) ||
                             string.Equals(e.BlockName, "RASTER_GREEN_PASS", StringComparison.Ordinal) ||
                             string.Equals(e.BlockName, "RASTER_NON_GREEN_PASS", StringComparison.Ordinal)) &&
                            string.Equals(e.Material, "RASTER_RAW_CONTOUR", StringComparison.Ordinal))
                .ToList();

            foreach (var guide in guides)
            {
                guide.BlockName = "RASTER_ACCEPTED";
                guide.IsUserEdited = true;
                guide.FieldSemantics = (guide.FieldSemantics ?? string.Empty) + "|ACCEPTED_FOR_OTXF";
            }

            if (guides.Count > 0) project.RebuildLayerStatesFromEntities();
            return guides.Count;
        }

        public static int ClearGuides(UnifiedProjectModel project)
        {
            // Удаляем только временные кандидаты/маркеры. Принятые пользователем
            // RASTER_ACCEPTED и уже перенесённые USER_STITCHED объекты сохраняются.
            int removed = project.CadEntities.RemoveAll(e =>
                (string.Equals(e.BlockName, GuideBlockTag, StringComparison.Ordinal) &&
                 string.Equals(e.LayerName, GuideLayerName, StringComparison.OrdinalIgnoreCase)) ||
                (string.Equals(e.BlockName, "RASTER_GREEN_PASS", StringComparison.Ordinal) &&
                 string.Equals(e.LayerName, VegetationLayerName, StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(e.Material, "RASTER_RAW_CONTOUR", StringComparison.Ordinal)) ||
                (string.Equals(e.BlockName, "RASTER_NON_GREEN_PASS", StringComparison.Ordinal) &&
                 string.Equals(e.LayerName, NonGreenLayerName, StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(e.Material, "RASTER_RAW_CONTOUR", StringComparison.Ordinal)));

            if (removed > 0) project.RebuildLayerStatesFromEntities();
            return removed;
        }

        private static List<FieldSurveyPoint> FindNearbySurveyPoints(List<(double X, double Y)> poly, IReadOnlyList<FieldSurveyPoint> pts, double maxDist)
        {
            var res = new List<FieldSurveyPoint>();
            var poly2D = poly.Select(p => new Point2D(p.X, p.Y)).ToList();

            foreach (var sp in pts)
                if (SmartGeometryEngine.DistanceToPolyline(new Point2D(sp.X, sp.Y), poly2D) <= maxDist) res.Add(sp);

            return res;
        }

        private static string ComputeRasterFingerprint(SKBitmap bitmap)
        {
            if (bitmap == null || bitmap.Width < 1 || bitmap.Height < 1) return "EMPTY";
            var sample = new StringBuilder(32 * 32 * 8);
            const int grid = 32;
            for (int gy = 0; gy < grid; gy++)
            {
                int y = Math.Clamp((int)Math.Floor((gy + 0.5) * bitmap.Height / grid), 0, bitmap.Height - 1);
                for (int gx = 0; gx < grid; gx++)
                {
                    int x = Math.Clamp((int)Math.Floor((gx + 0.5) * bitmap.Width / grid), 0, bitmap.Width - 1);
                    SKColor color = bitmap.GetPixel(x, y);
                    sample.Append(color.Red.ToString("X2"))
                        .Append(color.Green.ToString("X2"))
                        .Append(color.Blue.ToString("X2"))
                        .Append(color.Alpha.ToString("X2"));
                }
            }
            byte[] digest = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sample.ToString()));
            return Convert.ToHexString(digest)[..16];
        }

        private static Mat BuildOpaquePixelMask(SKBitmap bitmap)
        {
            var mask = new Mat(bitmap.Height, bitmap.Width, MatType.CV_8UC1, Scalar.White);
            if (bitmap.AlphaType == SKAlphaType.Opaque)
                return mask;

            IntPtr pixels = bitmap.GetPixels();
            if (pixels == IntPtr.Zero || bitmap.ColorType is not (SKColorType.Bgra8888 or SKColorType.Rgba8888))
                return mask;

            int width = bitmap.Width;
            int height = bitmap.Height;
            int rowBytes = bitmap.RowBytes;
            var row = new byte[rowBytes];
            var valid = new byte[checked(width * height)];
            Array.Fill(valid, (byte)255);

            for (int y = 0; y < height; y++)
            {
                System.Runtime.InteropServices.Marshal.Copy(
                    IntPtr.Add(pixels, y * rowBytes), row, 0, rowBytes);
                int offset = y * width;
                for (int x = 0; x < width; x++)
                {
                    if (row[x * 4 + 3] < 250)
                        valid[offset + x] = 0;
                }
            }

            System.Runtime.InteropServices.Marshal.Copy(valid, 0, mask.Data, valid.Length);
            return mask;
        }

        private static Mat ConvertSkBitmapToMat(SKBitmap bmp)
        {
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 95);
            return Cv2.ImDecode(data.ToArray(), ImreadModes.Color);
        }
    }
}
