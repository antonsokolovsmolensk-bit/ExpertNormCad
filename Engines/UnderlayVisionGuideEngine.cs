using ExpertNormCAD.Core;
using OpenCvSharp;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ExpertNormCAD.Engines
{
    public static class UnderlayVisionGuideEngine
    {
        public const string GuideLayerName = "VISION_UNDERLAY_GUIDE";
        public const string GuideBlockTag = "VISION_GUIDE_TEMP";

        public enum VectorizationStage
        {
            Vegetation = 1,
            ResidualColors = 2
        }

        private static readonly string VectorizationCacheFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ExpertNormCAD", "VectorizationCache");

        public sealed record UnderlayAnalysisResult(
            int ContoursDetected,
            int MatchedToSurveyPoints,
            int ReviewMarkersCount,
            int UsedZoom,
            string Summary);

        /// <summary>
        /// Совместимый вход для анализа текущего открытого снимка. Стадия определяет,
        /// какие пиксели обрабатываются: растительность либо остаточные цвета.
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
            VectorizationStage stage = VectorizationStage.Vegetation)
        {
            // Совместимость со старыми вызовами: используем только текущий растр,
            // никаких самостоятельных запросов к сторонним картографическим серверам.
            if (fallbackCleanCanvasBitmap == null)
                return new UnderlayAnalysisResult(0, 0, 0, 0,
                    "Для векторизации передайте изображение текущей открытой подложки.");

            using var raster = fallbackCleanCanvasBitmap.Copy();
            return ExtractRoofsInsideMskBox(
                raster, minE, minN, maxE, maxN, project, surveyPoints, int.MaxValue, stage);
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
            qEnt.PointZ.Add(0.0);
            project.CadEntities.Add(qEnt);
        }

        private static List<(double X, double Y)> FitContourToSurveyPoints(
            List<(double X, double Y)> contour,
            List<FieldSurveyPoint> surveyPts,
            bool isClosedBuilding,
            double maxSnapDist)
        {
            var res = contour.ToList();
            if (surveyPts.Count == 0 || res.Count < 2) return res;

            var anchors = new List<(int VertexIdx, Point2D Src, Point2D Dst)>();
            var usedPts = new HashSet<FieldSurveyPoint>();

            for (int i = 0; i < res.Count; i++)
            {
                var v = new Point2D(res[i].X, res[i].Y);
                var best = surveyPts
                    .Where(p => !usedPts.Contains(p))
                    .Select(p => (Pt: p, Dist: SmartGeometryEngine.Distance(v, new Point2D(p.X, p.Y))))
                    .Where(x => x.Dist <= maxSnapDist)
                    .OrderBy(x => x.Dist)
                    .FirstOrDefault();

                if (best.Pt != null)
                {
                    usedPts.Add(best.Pt);
                    anchors.Add((i, v, new Point2D(best.Pt.X, best.Pt.Y)));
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

            return res;
        }

        /// <summary>
        /// Этап привязки: переносит принятые спутниковые контуры на геометрию полевых точек.
        /// Классификаторы намеренно не читаются и не назначаются на этом этапе.
        /// Исходные принятые контуры сохраняются как отдельный слой-источник.
        /// </summary>
        public static int ApplyRasterContoursToSurveyPoints(
            UnifiedProjectModel project,
            IReadOnlyList<FieldSurveyPoint> surveyPoints,
            double corridorM = 2.5,
            double snapRadiusM = 2.0)
        {
            var contours = project.CadEntities
                .Where(e => string.Equals(e.Material, "RASTER_RAW_CONTOUR", StringComparison.Ordinal) &&
                            string.Equals(e.BlockName, "RASTER_ACCEPTED", StringComparison.Ordinal) &&
                            e.Points.Count >= 4)
                .ToList();

            int made = 0;
            foreach (var contour in contours)
            {
                var poly2D = contour.Points.Select(p => new Point2D(p.X, p.Y)).ToList();
                var nearPickets = surveyPoints
                    .Where(sp => SmartGeometryEngine.DistanceToPolyline(new Point2D(sp.X, sp.Y), poly2D) <= corridorM)
                    .ToList();

                // Геометрия использует координаты точек как опорные измерения,
                // но не читает их коды и не выбирает тип объекта.
                List<Point2D> result = SmartGeometryEngine.EnsureClosed(poly2D).ToList();
                if (nearPickets.Count > 0 && result.Count >= 4)
                {
                    var openRing = result.Take(result.Count - 1).ToList();
                    var (snapped, _, snappedCount) = SmartGeometryEngine.SnapRasterContourToBuildingPickets(
                        openRing,
                        nearPickets.Select(p => new Point2D(p.X, p.Y)).ToList(),
                        corridorM,
                        snapRadiusM);
                    if (snapped.Count >= 4 && snappedCount > 0)
                        result = snapped;
                }

                try
                {
                    result = SmartGeometryEngine.UntangleSimplePolygon(result).ToList();
                }
                catch
                {
                    // При неудачной коррекции сохраняем исходный спутниковый контур.
                    result = SmartGeometryEngine.EnsureClosed(poly2D).ToList();
                }
                if (result.Count < 4)
                    result = SmartGeometryEngine.EnsureClosed(poly2D).ToList();

                var entity = new CadPolylineEntity
                {
                    LayerName = "РАСТР_ГЕОМЕТРИЯ_БЕЗ_КЛАССА",
                    NetworkType = "Геометрия со спутника — ожидает классификации",
                    Material = "RASTER_GEOMETRY",
                    BlockName = "RASTER_GEOMETRY_PENDING_CLASSIFICATION",
                    FieldSemantics = $"GEOMETRY|OPEN_RASTER->OTXF|PTS={nearPickets.Count}|SOURCE_LAYER={contour.LayerName}",
                    WorkStatus = EngineeringWorkStatus.Existing,
                    IsVisible = true
                };

                foreach (var point in result)
                {
                    var nearest = nearPickets
                        .Select(sp => (Point: sp, Distance: SmartGeometryEngine.Distance(
                            new Point2D(sp.X, sp.Y), point)))
                        .OrderBy(x => x.Distance)
                        .FirstOrDefault();

                    double z = nearest.Point != null && nearest.Distance <= snapRadiusM
                        ? nearest.Point.Z
                        : 0.0;
                    entity.Points.Add((point.X, point.Y));
                    entity.PointZ.Add(z);
                }

                project.CadEntities.Add(entity);
                // Помечаем источник как обработанный, но не удаляем его геометрию.
                contour.BlockName = "RASTER_ACCEPTED_GEOMETRY_SNAPPED";
                made++;
            }

            if (made > 0)
            {
                project.RebuildLayerStatesFromEntities();
                SessionBlackBoxLogger.Log("Машинное зрение",
                    $"Привязка геометрии: создано {made} независимых полигонов без классификации; исходные спутниковые контуры сохранены.");
            }
            return made;
        }

        /// <summary>
        /// Отдельный этап классификации: передаёт полигону код по расположенным рядом
        /// съёмочным точкам. Не меняет координаты и не сливает геометрию.
        /// </summary>
        public static int ClassifyRasterGeometryFromSurveyPoints(
            UnifiedProjectModel project,
            IReadOnlyList<FieldSurveyPoint> surveyPoints,
            double corridorM = 2.5,
            double minimumDominantShare = 0.60)
        {
            var pending = project.CadEntities
                .Where(e => string.Equals(e.Material, "RASTER_GEOMETRY", StringComparison.Ordinal) &&
                            string.Equals(e.BlockName, "RASTER_GEOMETRY_PENDING_CLASSIFICATION", StringComparison.Ordinal) &&
                            e.Points.Count >= 4)
                .ToList();

            int classified = 0;
            foreach (var polygon in pending)
            {
                var ring = polygon.Points.Select(p => new Point2D(p.X, p.Y)).ToList();
                var nearby = surveyPoints
                    .Where(sp => SmartGeometryEngine.DistanceToPolyline(new Point2D(sp.X, sp.Y), ring) <= corridorM)
                    .Select(sp => (Point: sp, Info: FieldCodeDictionaryEngine.ClassifyCode(sp.RawCode)))
                    .Where(x => !string.IsNullOrWhiteSpace(x.Info.NormalizedCode))
                    .ToList();

                if (nearby.Count == 0) continue;

                var groups = nearby
                    .GroupBy(x => x.Info.NormalizedCode, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new { Code = g.Key, Count = g.Count(), Info = g.First().Info })
                    .OrderByDescending(g => g.Count)
                    .ToList();

                double share = groups[0].Count / (double)nearby.Count;
                // При равных/конфликтующих кодах не угадываем тип: полигон остаётся ожидающим.
                if (share < minimumDominantShare) continue;

                polygon.LayerName = groups[0].Info.LayerName;
                polygon.NetworkType = groups[0].Info.NetworkType;
                polygon.Material = groups[0].Info.NormalizedCode;
                polygon.BlockName = "USER_STITCHED";
                polygon.FieldSemantics = (polygon.FieldSemantics ?? string.Empty) +
                    $"|CLASSIFIED_FROM_SURVEY|CODE={groups[0].Info.NormalizedCode}|PTS={nearby.Count}|SHARE={share:F2}";
                classified++;
            }

            if (classified > 0)
            {
                project.RebuildLayerStatesFromEntities();
                SessionBlackBoxLogger.Log("Машинное зрение",
                    $"Классификация по съёмочным точкам: присвоено классификаторов {classified}; геометрия полигонов не изменялась.");
            }
            return classified;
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
        /// Совместимый вход для кнопки камеральной векторизации: обрабатывает текущий открытый растр.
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
            VectorizationStage stage = VectorizationStage.Vegetation)
        {
            // Векторизуем только тот растр, который уже открыт и показан в камеральном окне.
            // Никаких скрытых запросов к Google/ESRI/Yandex и смешивания тайлов.
            if (fallbackCleanCanvasBitmap == null)
                return new UnderlayAnalysisResult(0, 0, 0, 0,
                    "Не удалось получить изображение текущей открытой подложки в выделенной рамке.");

            using var raster = fallbackCleanCanvasBitmap.Copy();
            var res = ExtractRoofsInsideMskBox(
                raster, minE, minN, maxE, maxN, project, surveyPoints, int.MaxValue, stage);

            const string src = "текущая открытая подложка";
            string summary = $"{res.Summary} ({src}).";
            SessionBlackBoxLogger.Log("Машинное зрение", summary);
            return res with { UsedZoom = 0, Summary = summary };
        }

        /// <summary>
        /// Первичная векторизация текущего открытого растра в рамке.
        /// Возвращает временные контуры для проверки; классификация и посадка на OTXF выполняются отдельно.
        /// </summary>
        public static UnderlayAnalysisResult ExtractRoofsInsideMskBox(
            SKBitmap rasterBox,
            double minE,
            double minN,
            double maxE,
            double maxN,
            UnifiedProjectModel project,
            IReadOnlyList<FieldSurveyPoint> surveyPoints,
            int maxRoofs = int.MaxValue,
            VectorizationStage stage = VectorizationStage.Vegetation)
        {
            // Каждый проход владеет собственным слоем. Повторный запуск второго этапа
            // не удаляет первый; повтор первого инвалидирует производный второй этап.
            ClearStageGuides(project, stage);
            if (stage == VectorizationStage.Vegetation)
                ClearStageGuides(project, VectorizationStage.ResidualColors);

            if (rasterBox == null || rasterBox.Width < 24 || rasterBox.Height < 24)
                return new UnderlayAnalysisResult(0, 0, 0, 0, "Рамка слишком мала для оцифровки.");

            _ = maxRoofs; // Сохранён для совместимости со старыми вызовами; лимита объектов больше нет.

            double spanE = Math.Max(0.001, maxE - minE);
            double spanN = Math.Max(0.001, maxN - minN);
            int imgW = rasterBox.Width;
            int imgH = rasterBox.Height;

            // Пиксельные координаты относятся к центрам пикселей, а не к их внешним границам.
            (double WX, double WY) PixelToMsk(double px, double py) =>
                (minE + ((px + 0.5) / imgW) * spanE,
                 maxN - ((py + 0.5) / imgH) * spanN);

            using var matBgr = ConvertSkBitmapToMat(rasterBox);
            if (matBgr.Empty())
                return new UnderlayAnalysisResult(0, 0, 0, 0, "Не удалось декодировать фрагмент открытой подложки.");

            // Цветовая сегментация Lab + K-means. Обучаем центры на уменьшенной копии,
            // затем масштабируем карту меток обратно без сглаживания границ.
            using var matLab = new Mat();
            Cv2.CvtColor(matBgr, matLab, ColorConversionCodes.BGR2Lab);

            int sampleMaxSide = 768;
            double scale = Math.Min(1.0, sampleMaxSide / (double)Math.Max(imgW, imgH));
            int sampleW = Math.Max(1, (int)Math.Round(imgW * scale));
            int sampleH = Math.Max(1, (int)Math.Round(imgH * scale));

            using var labSmall8 = new Mat();
            Cv2.Resize(matLab, labSmall8, new OpenCvSharp.Size(sampleW, sampleH),
                interpolation: InterpolationFlags.Area);

            using var labSmall32 = new Mat();
            labSmall8.ConvertTo(labSmall32, MatType.CV_32FC3);

            using var sampleRows = labSmall32.Reshape(1, sampleW * sampleH);
            using var labels = new Mat();
            using var centers = new Mat();

            const int clusterCount = 6;
            Cv2.Kmeans(
                sampleRows,
                clusterCount,
                labels,
                TermCriteria.Both(40, 0.25),
                attempts: 3,
                flags: KMeansFlags.PpCenters,
                centers: centers);

            using var labelsSmallInt = labels.Reshape(1, sampleH);
            using var labelsSmall = new Mat();
            // OpenCV Resize не поддерживает CV_32S; номера кластеров 0..5 безопасно помещаются в byte.
            labelsSmallInt.ConvertTo(labelsSmall, MatType.CV_8UC1);
            using var labelsFull = new Mat();
            Cv2.Resize(labelsSmall, labelsFull, new OpenCvSharp.Size(imgW, imgH),
                interpolation: InterpolationFlags.Nearest);

            using var kernel = Cv2.GetStructuringElement(
                MorphShapes.Rect, new OpenCvSharp.Size(3, 3));

            // Маска первого этапа строится по цветовым признакам растительности и сохраняется
            // в локальном кэше по хэшу точного фрагмента растра и его координатной рамки.
            // Второй этап получает инверсию этой маски: зелёные пиксели не участвуют повторно.
            using var vegetationMask = LoadOrBuildVegetationMask(
                matBgr, rasterBox, minE, minN, maxE, maxN);
            using var stageMask = new Mat();
            if (stage == VectorizationStage.Vegetation)
                vegetationMask.CopyTo(stageMask);
            else
                Cv2.BitwiseNot(vegetationMask, stageMask);

            long stageMaskPixels = Cv2.CountNonZero(stageMask);
            double stageMaskPercent = 100.0 * stageMaskPixels / Math.Max(1L, (long)imgW * imgH);
            int added = 0;
            int contoursSeen = 0;
            int lineCandidates = 0;

            var topologyEngine = new NetTopologySatelliteEngine();
            bool neuralEdgesUsed = false;

            // Межкластерная геометрия: ищем границы по исходной яркости снимка,
            // а не отдельно внутри каждого K-means цвета. Поэтому линия крыши может
            // проходить через коричневые, зелёные и серые фрагменты без разрыва
            // на границах цветовых кластеров. Линии сохраняются отдельными кандидатами.
            using (var grayForEdges = new Mat())
            using (var blurredForEdges = new Mat())
            using (var cannyEdges = new Mat())
            using (var stageEdges = new Mat())
            {
                Cv2.CvtColor(matBgr, grayForEdges, ColorConversionCodes.BGR2GRAY);
                Cv2.GaussianBlur(grayForEdges, blurredForEdges, new OpenCvSharp.Size(3, 3), 0);
                Cv2.Canny(blurredForEdges, cannyEdges, 45, 135);
                Cv2.BitwiseAnd(cannyEdges, stageMask, stageEdges);

                // DexiNed — дополнительный источник границ, а не классификатор объектов.
                // Его карта объединяется с классическими границами только после ограничения
                // маской текущего этапа; классический Canny-результат не заменяется.
                var neuralModel = OnnxDexiNedBoundaryEngine.DefaultInstance;
                if (neuralModel != null)
                {
                    try
                    {
                        using var neuralMap = neuralModel.DetectEdges(matBgr);
                        using var neuralThreshold = new Mat();
                        using var neuralStageEdges = new Mat();
                        Cv2.Threshold(neuralMap, neuralThreshold, 170, 255, ThresholdTypes.Binary);
                        Cv2.BitwiseAnd(neuralThreshold, stageMask, neuralStageEdges);
                        Cv2.BitwiseOr(stageEdges, neuralStageEdges, stageEdges);
                        neuralEdgesUsed = Cv2.CountNonZero(neuralStageEdges) > 0;
                    }
                    catch (Exception ex)
                    {
                        SessionBlackBoxLogger.Log("Машинное зрение",
                            $"DexiNed не применён; продолжена классическая обработка границ: {ex.Message}");
                    }
                }

                var detectedLines = Cv2.HoughLinesP(
                    stageEdges, 1, Math.PI / 180.0, 12, 5, 3);
                var rawSegments = detectedLines
                    .Select(line => new
                    {
                        Line = line,
                        Length = Math.Sqrt(
                            Math.Pow(line.P2.X - line.P1.X, 2) +
                            Math.Pow(line.P2.Y - line.P1.Y, 2))
                    })
                    .Where(x => x.Length >= 5.0)
                    .OrderByDescending(x => x.Length)
                    .Take(2500)
                    .ToList();

                var mergeInput = new List<(double X1, double Y1, double X2, double Y2)>();
                foreach (var segment in rawSegments)
                {
                    var a = PixelToMsk(segment.Line.P1.X, segment.Line.P1.Y);
                    var b = PixelToMsk(segment.Line.P2.X, segment.Line.P2.Y);
                    var lineEntity = new CadPolylineEntity
                    {
                        LayerName = $"{GuideLayerName}_STAGE_{(int)stage}_LINES",
                        NetworkType = "Исходный кандидат линии по границе растра — проверить",
                        Material = "RASTER_RAW_LINE",
                        BlockName = $"{GuideBlockTag}_STAGE_{(int)stage}_LINES",
                        FieldSemantics = $"RASTER|CANNY_HOUGH|STAGE={(int)stage}|LENGTH_PX={segment.Length:F1}|CROSS_COLOR=1|SOURCE=RAW",
                        WorkStatus = EngineeringWorkStatus.Existing,
                        IsVisible = true
                    };
                    lineEntity.Points.Add((a.WX, a.WY));
                    lineEntity.PointZ.Add(0.0);
                    lineEntity.Points.Add((b.WX, b.WY));
                    lineEntity.PointZ.Add(0.0);
                    project.CadEntities.Add(lineEntity);
                    lineCandidates++;
                    added++;
                    mergeInput.Add((segment.Line.P1.X, segment.Line.P1.Y,
                                    segment.Line.P2.X, segment.Line.P2.Y));
                }

                // Сохраняем исходные отрезки и отдельно собираем устойчивые цепочки.
                // Слияние выполняется только при малом зазоре, близком направлении
                // и малом поперечном смещении; пересекающиеся и соседние параллельные
                // границы не склеиваются автоматически.
                var chains = MergeRasterLineSegments(mergeInput, 4.5, 10.0, 3.5);
                foreach (var chain in chains.Where(x => x.SourceCount >= 2))
                {
                    var a = PixelToMsk(chain.X1, chain.Y1);
                    var b = PixelToMsk(chain.X2, chain.Y2);
                    var chainEntity = new CadPolylineEntity
                    {
                        LayerName = $"{GuideLayerName}_STAGE_{(int)stage}_LINE_CHAINS",
                        NetworkType = "Собранная цепочка граничных линий — проверить",
                        Material = "RASTER_LINE_CHAIN_CANDIDATE",
                        BlockName = $"{GuideBlockTag}_STAGE_{(int)stage}_LINE_CHAINS",
                        FieldSemantics = $"RASTER|LINE_CHAIN|CANNY_HOUGH|STAGE={(int)stage}|SOURCE_SEGMENTS={chain.SourceCount}|CROSS_COLOR=1|REVIEW_REQUIRED=1",
                        WorkStatus = EngineeringWorkStatus.Existing,
                        IsVisible = true
                    };
                    chainEntity.Points.Add((a.WX, a.WY));
                    chainEntity.PointZ.Add(0.0);
                    chainEntity.Points.Add((b.WX, b.WY));
                    chainEntity.PointZ.Add(0.0);
                    project.CadEntities.Add(chainEntity);
                    lineCandidates++;
                    added++;
                }

                // Второй независимый результат: замыкаем короткие разрывы Canny-границ
                // и извлекаем контуры сразу по общей маске этапа, а не по одному цвету.
                using var closedEdges = stageEdges.Clone();
                Cv2.MorphologyEx(closedEdges, closedEdges, MorphTypes.Close, kernel, iterations: 2);
                Cv2.FindContours(closedEdges, out OpenCvSharp.Point[][] crossColorContours, out _,
                    RetrievalModes.External, ContourApproximationModes.ApproxSimple);

                int crossColorAdded = 0;
                foreach (var contour in crossColorContours
                    .Where(points => points.Length >= 4)
                    .Select(points => new { Points = points, Area = Math.Abs(Cv2.ContourArea(points)) })
                    .Where(x => x.Area >= 9.0)
                    .OrderByDescending(x => x.Area)
                    .Take(1200))
                {
                    var approx = Cv2.ApproxPolyDP(contour.Points, 1.0, true);
                    if (approx.Length < 4) continue;

                    var worldRing = approx.Select(p => PixelToMsk(p.X, p.Y))
                        .Select(p => new Point2D(p.WX, p.WY)).ToList();
                    if (worldRing.Count < 3) continue;

                    worldRing = SmartGeometryEngine.EnsureClosed(worldRing).ToList();
                    if (worldRing.Count < 4) continue;
                    var topology = new NetTopologySatelliteEngine()
                        .ValidateRing(worldRing.Select(p => (p.X, p.Y)));
                    if (!topology.IsValid || topology.Area <= 0) continue;

                    var candidate = new CadPolylineEntity
                    {
                        LayerName = $"{GuideLayerName}_STAGE_{(int)stage}_CROSS_COLOR_CONTOURS",
                        NetworkType = "Межцветовой контур по границам изображения — проверить",
                        Material = "RASTER_CROSS_COLOR_CONTOUR_CANDIDATE",
                        BlockName = $"{GuideBlockTag}_STAGE_{(int)stage}_CROSS_COLOR_CONTOURS",
                        FieldSemantics = $"RASTER|CANNY_CLOSED_EDGE|STAGE={(int)stage}|AREA_PX={contour.Area:F1}|CROSS_COLOR=1|NTS_VALID=1|REVIEW_REQUIRED=1",
                        WorkStatus = EngineeringWorkStatus.Existing,
                        IsVisible = true
                    };
                    foreach (var p in worldRing)
                    {
                        candidate.Points.Add((p.X, p.Y));
                        candidate.PointZ.Add(0.0);
                    }
                    project.CadEntities.Add(candidate);
                    crossColorAdded++;
                    added++;
                }
                contoursSeen += crossColorAdded;
            }

            // Автоматический приоритет геометрии: сначала просматриваем все цветовые
            // кластеры и отмечаем области с сильными признаками прямоугольной формы.
            // Эти пиксели сохраняются в собственном кластере и вычитаются из конкурирующих
            // кластеров, чтобы цветовая «каша» не перекрывала более чистую геометрию.
            using var globalGeometryPriority = new Mat(imgH, imgW, MatType.CV_8UC1, Scalar.Black);
            var geometryPriorityByCluster = new List<Mat>(clusterCount);
            for (int clusterId = 0; clusterId < clusterCount; clusterId++)
            {
                var ownPriority = new Mat(imgH, imgW, MatType.CV_8UC1, Scalar.Black);
                using var preClusterMask = new Mat();
                Cv2.InRange(labelsFull, new Scalar(clusterId), new Scalar(clusterId), preClusterMask);
                using var preMask = new Mat();
                Cv2.BitwiseAnd(preClusterMask, stageMask, preMask);
                Cv2.MorphologyEx(preMask, preMask, MorphTypes.Close, kernel);
                Cv2.FindContours(preMask, out OpenCvSharp.Point[][] preContours, out _,
                    RetrievalModes.External, ContourApproximationModes.ApproxSimple);

                foreach (var candidate in preContours)
                {
                    if (candidate.Length < 4) continue;
                    var rect = Cv2.MinAreaRect(candidate.Select(p => new Point2f(p.X, p.Y)).ToArray());
                    double rectArea = Math.Max(1.0, rect.Size.Width * rect.Size.Height);
                    double rectangularity = Math.Abs(Cv2.ContourArea(candidate)) / rectArea;
                    double shortSide = Math.Min(rect.Size.Width, rect.Size.Height);
                    double longSide = Math.Max(rect.Size.Width, rect.Size.Height);
                    double aspect = longSide / Math.Max(1.0, shortSide);
                    if (rectangularity >= 0.84 && aspect <= 15.0 &&
                        rect.Size.Width >= 5 && rect.Size.Height >= 5)
                    {
                        Cv2.FillPoly(ownPriority, new[] { candidate }, Scalar.White);
                        Cv2.FillPoly(globalGeometryPriority, new[] { candidate }, Scalar.White);
                    }
                }
                geometryPriorityByCluster.Add(ownPriority);
            }

            // Небольшой ореол вокруг сильной геометрии убирает цветовую бахрому
            // на границах соседних кластеров. Размер ореола ограничен одним пикселем,
            // чтобы не съедать самостоятельные близко расположенные объекты.
            using var expandedGeometryPriority = new Mat();
            Cv2.Dilate(globalGeometryPriority, expandedGeometryPriority, kernel);

            for (int clusterId = 0; clusterId < clusterCount; clusterId++)
            {
                using var clusterMask = new Mat();
                Cv2.InRange(labelsFull, new Scalar(clusterId), new Scalar(clusterId), clusterMask);
                using var mask = new Mat();
                Cv2.BitwiseAnd(clusterMask, stageMask, mask);

                // Приоритетные пиксели своего кластера остаются; области сильной геометрии
                // из других кластеров вырезаются из текущей «каши».
                using var ownPriorityInverse = new Mat();
                Cv2.BitwiseNot(geometryPriorityByCluster[clusterId], ownPriorityInverse);
                using var competingPriority = new Mat();
                Cv2.BitwiseAnd(expandedGeometryPriority, ownPriorityInverse, competingPriority);
                using var competingInverse = new Mat();
                Cv2.BitwiseNot(competingPriority, competingInverse);
                Cv2.BitwiseAnd(mask, competingInverse, mask);
                Cv2.BitwiseOr(mask, geometryPriorityByCluster[clusterId], mask);

                // Закрываем только однопиксельные разрывы; OPEN и пороги площади намеренно отсутствуют,
                // чтобы не уничтожать навесы, гаражи и другие малые объекты.
                Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);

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

                    // Небольшое упрощение в пикселях. Нет минимальной площади в м²,
                    // ограничения количества объектов или обязательной привязки к пикетам.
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

                    // Все результаты остаются временными кандидатами для визуальной проверки.
                    // Коды и высоты появятся только на отдельном этапе посадки на OTXF.
                    var topologyReport = topologyEngine.ValidateRing(poly.Select(p => (p.X, p.Y)));
                    var ent = new CadPolylineEntity
                    {
                        LayerName = $"{GuideLayerName}_STAGE_{(int)stage}_COLOR_{clusterId + 1}",
                        NetworkType = stage == VectorizationStage.Vegetation
                            ? $"Этап 1 — растительность / цвет {clusterId + 1}"
                            : $"Этап 2 — остаточные цвета / группа {clusterId + 1}",
                        Material = "RASTER_RAW_CONTOUR",
                        BlockName = $"{GuideBlockTag}_STAGE_{(int)stage}_COLOR_{clusterId + 1}",
                        FieldSemantics = $"RASTER|KMEANS_LAB|STAGE={(int)stage}|COLOR_GROUP={clusterId + 1}|CLUSTER={clusterId}|NTS_VALID={topologyReport.IsValid}|NTS_AREA={topologyReport.Area:F3}|NTS_MESSAGE={topologyReport.Message}",
                        WorkStatus = EngineeringWorkStatus.Existing,
                        IsVisible = true
                    };

                    foreach (var point in poly)
                    {
                        ent.Points.Add((point.X, point.Y));
                        ent.PointZ.Add(0.0);
                    }

                    project.CadEntities.Add(ent);
                    added++;

                    // NTS может предложить альтернативу только при невалидной топологии.
                    // Кандидат хранится отдельно и не заменяет исходный контур автоматически.
                    if (!topologyReport.IsValid)
                    {
                        var repair = topologyEngine.TryCreateRepairCandidate(poly.Select(p => (p.X, p.Y)));
                        if (repair.Success && repair.Coordinates.Count >= 4)
                        {
                            var repairEntity = new CadPolylineEntity
                            {
                                LayerName = $"{GuideLayerName}_STAGE_{(int)stage}_TOPOLOGY_REPAIR",
                                NetworkType = "Кандидат исправления топологии — проверить",
                                Material = "RASTER_TOPOLOGY_REPAIR_CANDIDATE",
                                BlockName = $"{GuideBlockTag}_STAGE_{(int)stage}_TOPOLOGY_REPAIR",
                                FieldSemantics = $"RASTER|NTS_BUFFER0_REPAIR|SOURCE_CLUSTER={clusterId}|SOURCE=RAW_CONTOUR|REVIEW_REQUIRED=1",
                                WorkStatus = EngineeringWorkStatus.Existing,
                                IsVisible = true
                            };
                            foreach (var point in repair.Coordinates)
                            {
                                repairEntity.Points.Add((point.X, point.Y));
                                repairEntity.PointZ.Add(0.0);
                            }
                            project.CadEntities.Add(repairEntity);
                            added++;
                        }
                    }

                    // Геометрическая гипотеза: если контур близок к прямоугольнику,
                    // сохраняем отдельный альтернативный кандидат для визуальной проверки.
                    // Исходный контур остаётся нетронутым; тип объекта не назначается.
                    if (contour.Length >= 4)
                    {
                        var rotated = Cv2.MinAreaRect(contour.Select(p => new Point2f(p.X, p.Y)).ToArray());
                        double rectArea = Math.Max(1.0, rotated.Size.Width * rotated.Size.Height);
                        double rectangularity = Math.Abs(Cv2.ContourArea(contour)) / rectArea;
                        double aspect = Math.Max(rotated.Size.Width, rotated.Size.Height) /
                                        Math.Max(1.0, Math.Min(rotated.Size.Width, rotated.Size.Height));

                        if (rectangularity >= 0.88 && aspect <= 12.0 &&
                            rotated.Size.Width >= 4 && rotated.Size.Height >= 4)
                        {
                            var shape = new CadPolylineEntity
                            {
                                LayerName = $"{GuideLayerName}_STAGE_{(int)stage}_SHAPES",
                                NetworkType = "Кандидат геометрической фигуры — прямоугольник (проверить)",
                                Material = "RASTER_SHAPE_CANDIDATE",
                                BlockName = $"{GuideBlockTag}_STAGE_{(int)stage}_SHAPE_RECT",
                                FieldSemantics = $"RASTER|SHAPE_CANDIDATE|RECT|RECTANGULARITY={rectangularity:F3}|SOURCE_CLUSTER={clusterId}",
                                WorkStatus = EngineeringWorkStatus.Existing,
                                IsVisible = true
                            };
                            foreach (var corner in rotated.Points())
                            {
                                var world = PixelToMsk(corner.X, corner.Y);
                                shape.Points.Add((world.WX, world.WY));
                                shape.PointZ.Add(0.0);
                            }
                            if (shape.Points.Count >= 4)
                            {
                                shape.Points.Add(shape.Points[0]);
                                shape.PointZ.Add(0.0);
                                project.CadEntities.Add(shape);
                                added++;
                            }
                        }
                    }
                }
            }

            foreach (var priorityMask in geometryPriorityByCluster) priorityMask.Dispose();
            if (added > 0) project.RebuildLayerStatesFromEntities();

            string summary =
                $"Векторизация открытого растра {imgW}×{imgH} px; рамка МСК-25 E={minE:F2}…{maxE:F2}, N={minN:F2}…{maxN:F2}; " +
                $"этап {(int)stage} ({(stage == VectorizationStage.Vegetation ? "растительность" : "остаточные цвета")}); " +
                $"маска этапа {stageMaskPixels} px ({stageMaskPercent:F1}%); " +
                $"кандидатов {added} (линий и цепочек межкластерной границы {lineCandidates}); " +
                $"DexiNed: {(neuralEdgesUsed ? "применён" : "не дал дополнительных пикселей/модель отсутствует")}; " +
                $"кластеров Lab/K-means {clusterCount}; контуров просмотрено {contoursSeen}.";
            SessionBlackBoxLogger.Log("Машинное зрение", summary);
            return new UnderlayAnalysisResult(added, 0, 0, 0, summary);
        }

        

                        public static int AcceptAllGuides(UnifiedProjectModel project, IReadOnlyList<FieldSurveyPoint> surveyPoints)
        {
            // «Принять» фиксирует просмотренную геометрию, но не переносит её в рабочие CAD-слои.
            // Посадка на полевые точки выполняется только отдельной командой «Плей».
            var guides = project.CadEntities
                .Where(e => (string.Equals(e.BlockName, GuideBlockTag, StringComparison.Ordinal) ||
                             (e.BlockName.StartsWith(GuideBlockTag + "_STAGE_", StringComparison.Ordinal) &&
                              !e.BlockName.Contains("_SHAPE_", StringComparison.Ordinal))) &&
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

        private sealed record RasterLineChain(double X1, double Y1, double X2, double Y2, int SourceCount);

        private static List<RasterLineChain> MergeRasterLineSegments(
            IReadOnlyList<(double X1, double Y1, double X2, double Y2)> source,
            double maxGapPx,
            double maxAngleDegrees,
            double maxOffsetPx)
        {
            var chains = source.Select(s => new RasterLineChain(s.X1, s.Y1, s.X2, s.Y2, 1))
                .OrderByDescending(s => Math.Sqrt(Math.Pow(s.X2 - s.X1, 2) + Math.Pow(s.Y2 - s.Y1, 2)))
                .ToList();
            double maxAngle = maxAngleDegrees * Math.PI / 180.0;

            static double Length(RasterLineChain s) =>
                Math.Sqrt(Math.Pow(s.X2 - s.X1, 2) + Math.Pow(s.Y2 - s.Y1, 2));
            static double Distance(double ax, double ay, double bx, double by) =>
                Math.Sqrt(Math.Pow(ax - bx, 2) + Math.Pow(ay - by, 2));
            static double Direction(RasterLineChain s) => Math.Atan2(s.Y2 - s.Y1, s.X2 - s.X1);
            static double UndirectedAngle(double a, double b)
            {
                double d = Math.Abs(a - b) % Math.PI;
                return Math.Min(d, Math.PI - d);
            }

            // Ограничиваем число итераций: длинные цепочки растут постепенно,
            // а исходные сегменты в любом случае остаются сохранёнными отдельно.
            for (int pass = 0; pass < 6; pass++)
            {
                bool merged = false;
                for (int i = 0; i < chains.Count && !merged; i++)
                {
                    var a = chains[i];
                    if (Length(a) < 1.0) continue;
                    for (int j = i + 1; j < chains.Count; j++)
                    {
                        var b = chains[j];
                        if (UndirectedAngle(Direction(a), Direction(b)) > maxAngle) continue;

                        var ends = new[]
                        {
                            (AX:a.X1, AY:a.Y1, BX:b.X1, BY:b.Y1, AStart:true, BStart:true),
                            (AX:a.X1, AY:a.Y1, BX:b.X2, BY:b.Y2, AStart:true, BStart:false),
                            (AX:a.X2, AY:a.Y2, BX:b.X1, BY:b.Y1, AStart:false, BStart:true),
                            (AX:a.X2, AY:a.Y2, BX:b.X2, BY:b.Y2, AStart:false, BStart:false)
                        };
                        var join = ends.Select(e => new { E = e, Gap = Distance(e.AX, e.AY, e.BX, e.BY) })
                            .OrderBy(x => x.Gap).First();
                        if (join.Gap > maxGapPx) continue;

                        // Стыковать можно только продолжения: от общей ближайшей
                        // точки свободные концы сегментов должны смотреть навстречу
                        // друг другу. Иначе два параллельных отрезка, начинающихся
                        // рядом и идущих в одну сторону, ошибочно схлопнутся в один.
                        double aFarX = join.E.AStart ? a.X2 : a.X1;
                        double aFarY = join.E.AStart ? a.Y2 : a.Y1;
                        double bFarX = join.E.BStart ? b.X2 : b.X1;
                        double bFarY = join.E.BStart ? b.Y2 : b.Y1;
                        double aJoinLen = Math.Max(1.0, Distance(join.E.AX, join.E.AY, aFarX, aFarY));
                        double bJoinLen = Math.Max(1.0, Distance(join.E.BX, join.E.BY, bFarX, bFarY));
                        double continuationDot =
                            ((aFarX - join.E.AX) * (bFarX - join.E.BX) +
                             (aFarY - join.E.AY) * (bFarY - join.E.BY)) /
                            (aJoinLen * bJoinLen);
                        if (continuationDot > -Math.Cos(maxAngle)) continue;

                        double ux = a.X2 - a.X1, uy = a.Y2 - a.Y1;
                        double len = Math.Max(1.0, Length(a));
                        double offsetB1 = Math.Abs(ux * (b.Y1 - a.Y1) - uy * (b.X1 - a.X1)) / len;
                        double offsetB2 = Math.Abs(ux * (b.Y2 - a.Y1) - uy * (b.X2 - a.X1)) / len;
                        if (Math.Max(offsetB1, offsetB2) > maxOffsetPx) continue;

                        double startX = join.E.AStart ? a.X2 : a.X1;
                        double startY = join.E.AStart ? a.Y2 : a.Y1;
                        double endX = join.E.BStart ? b.X2 : b.X1;
                        double endY = join.E.BStart ? b.Y2 : b.Y1;
                        if (join.E.AStart)
                        {
                            startX = a.X2; startY = a.Y2;
                        }
                        else
                        {
                            startX = a.X1; startY = a.Y1;
                        }
                        if (join.E.BStart)
                        {
                            endX = b.X2; endY = b.Y2;
                        }
                        else
                        {
                            endX = b.X1; endY = b.Y1;
                        }

                        var combined = new RasterLineChain(startX, startY, endX, endY,
                            a.SourceCount + b.SourceCount);
                        if (Length(combined) < Math.Max(Length(a), Length(b))) continue;
                        chains[i] = combined;
                        chains.RemoveAt(j);
                        merged = true;
                        break;
                    }
                }
                if (!merged) break;
            }
            return chains;
        }

        private static int ClearStageGuides(UnifiedProjectModel project, VectorizationStage stage)
        {
            string suffix = $"_STAGE_{(int)stage}";
            int removed = project.CadEntities.RemoveAll(e =>
                e.BlockName.StartsWith(GuideBlockTag + suffix, StringComparison.Ordinal) ||
                e.LayerName.StartsWith(GuideLayerName + suffix, StringComparison.OrdinalIgnoreCase));
            if (removed > 0) project.RebuildLayerStatesFromEntities();
            return removed;
        }

        public static int ClearGuides(UnifiedProjectModel project)
        {
            int removed = project.CadEntities.RemoveAll(e =>
                string.Equals(e.BlockName, GuideBlockTag, StringComparison.Ordinal) ||
                e.BlockName.StartsWith(GuideBlockTag + "_STAGE_", StringComparison.Ordinal) ||
                string.Equals(e.LayerName, GuideLayerName, StringComparison.OrdinalIgnoreCase) ||
                e.LayerName.StartsWith(GuideLayerName + "_STAGE_", StringComparison.OrdinalIgnoreCase));

            if (removed > 0) project.RebuildLayerStatesFromEntities();
            return removed;
        }

        private static Mat LoadOrBuildVegetationMask(
            Mat matBgr, SKBitmap rasterBox,
            double minE, double minN, double maxE, double maxN)
        {
            Directory.CreateDirectory(VectorizationCacheFolder);
            using var image = SKImage.FromBitmap(rasterBox);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            string identity = FormattableString.Invariant(
                $"{minE:R}|{minN:R}|{maxE:R}|{maxN:R}|{rasterBox.Width}|{rasterBox.Height}|");
            byte[] identityBytes = Encoding.UTF8.GetBytes(identity);
            byte[] imageBytes = encoded.ToArray();
            byte[] keyBytes = new byte[identityBytes.Length + imageBytes.Length];
            Buffer.BlockCopy(identityBytes, 0, keyBytes, 0, identityBytes.Length);
            Buffer.BlockCopy(imageBytes, 0, keyBytes, identityBytes.Length, imageBytes.Length);
            string key;
            using (var sha = SHA256.Create())
                key = Convert.ToHexString(sha.ComputeHash(keyBytes));
            string maskPath = Path.Combine(VectorizationCacheFolder, key + "_vegetation.png");

            if (File.Exists(maskPath))
            {
                var cached = Cv2.ImRead(maskPath, ImreadModes.Grayscale);
                if (!cached.Empty() && cached.Width == matBgr.Width && cached.Height == matBgr.Height)
                    return cached;
                cached.Dispose();
            }

            using var hsv = new Mat();
            Cv2.CvtColor(matBgr, hsv, ColorConversionCodes.BGR2HSV);
            var mask = new Mat();
            // Диапазон зелёной растительности в HSV. Снимок не перекрашивается:
            // маска исключает только пиксели, реально отнесённые к первому проходу.
            Cv2.InRange(hsv, new Scalar(25, 35, 25), new Scalar(100, 255, 255), mask);
            using var closeKernel = Cv2.GetStructuringElement(
                MorphShapes.Rect, new OpenCvSharp.Size(3, 3));
            Cv2.MorphologyEx(mask, mask, MorphTypes.Close, closeKernel);
            Cv2.ImWrite(maskPath, mask);
            return mask;
        }

        private static List<FieldSurveyPoint> FindNearbySurveyPoints(List<(double X, double Y)> poly, IReadOnlyList<FieldSurveyPoint> pts, double maxDist)
        {
            var res = new List<FieldSurveyPoint>();
            var poly2D = poly.Select(p => new Point2D(p.X, p.Y)).ToList();

            foreach (var sp in pts)
                if (SmartGeometryEngine.DistanceToPolyline(new Point2D(sp.X, sp.Y), poly2D) <= maxDist) res.Add(sp);

            return res;
        }

        private static Mat ConvertSkBitmapToMat(SKBitmap bmp)
        {
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 95);
            return Cv2.ImDecode(data.ToArray(), ImreadModes.Color);
        }
    }
}
