using ExpertNormCAD.Core;
using OpenCvSharp;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    public static class UnderlayVisionGuideEngine
    {
        public const string GuideLayerName = "VISION_UNDERLAY_GUIDE";
        public const string GuideBlockTag = "VISION_GUIDE_TEMP";

        public sealed record UnderlayAnalysisResult(
            int ContoursDetected,
            int MatchedToSurveyPoints,
            int ReviewMarkersCount,
            int UsedZoom,
            string Summary);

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
            double snapToSurveyRadiusM = 4.0)
        {
            // Источник — только постоянный кэш выбранного провайдера.
            // Открытый экранный bitmap намеренно не используется, сетевых запросов нет.
            var cached = GeoAndRasterEngine.BuildCachedSatelliteRasterForMskBox(
                minE, minN, maxE, maxN, mskToWgs84, maxZoom: 21, minZoom: 14);
            if (cached.Bitmap == null)
                return new UnderlayAnalysisResult(0, 0, 0, 0, cached.Summary);

            using var raster = cached.Bitmap;
            var result = ExtractRoofsInsideMskBox(
                raster, minE, minN, maxE, maxN, project, surveyPoints, int.MaxValue);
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
            // В работу идут только те контуры, которые пользователь явно принял.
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

                string code = "СИТУАЦИЯ";
                string layer = "Ситуация_Прочее";
                string networkType = "Ситуация";
                List<FieldSurveyPoint> matchingPickets = new();

                if (nearPickets.Count > 0)
                {
                    var dominant = nearPickets
                        .Select(p => FieldCodeDictionaryEngine.ClassifyCode(p.RawCode))
                        .GroupBy(info => info.NormalizedCode)
                        .OrderByDescending(group => group.Count())
                        .First().First();

                    code = dominant.NormalizedCode;
                    layer = dominant.LayerName;
                    networkType = dominant.NetworkType;
                    matchingPickets = nearPickets
                        .Where(p => FieldCodeDictionaryEngine.ClassifyCode(p.RawCode).NormalizedCode == code)
                        .ToList();
                }

                // Геометрия не отбрасывается без пикетов. Если подходящие OTXF-точки есть,
                // пытаемся посадить на них вершины для любого типа контура, не только здания.
                List<Point2D> result = SmartGeometryEngine.EnsureClosed(poly2D).ToList();
                if (matchingPickets.Count > 0 && result.Count >= 4)
                {
                    // Передаём открытый список вершин без повторной последней точки.
                    var openRing = result.Take(result.Count - 1).ToList();
                    var (snapped, _, snappedCount) = SmartGeometryEngine.SnapRasterContourToBuildingPickets(
                        openRing,
                        matchingPickets.Select(p => new Point2D(p.X, p.Y)).ToList(),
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
                    // Не теряем исходный принятый контур из-за неудачной попытки исправления топологии.
                    result = SmartGeometryEngine.EnsureClosed(poly2D).ToList();
                }

                if (result.Count < 4)
                    result = SmartGeometryEngine.EnsureClosed(poly2D).ToList();

                var entity = new CadPolylineEntity
                {
                    LayerName = layer,
                    NetworkType = networkType,
                    Material = code,
                    BlockName = "USER_STITCHED",
                    FieldSemantics = $"PLAY|OPEN_RASTER->OTXF|PTS={nearPickets.Count}",
                    WorkStatus = EngineeringWorkStatus.Existing,
                    IsUserEdited = true
                };

                foreach (var point in result)
                {
                    var nearest = nearPickets
                        .OrderBy(sp => (sp.X - point.X) * (sp.X - point.X) + (sp.Y - point.Y) * (sp.Y - point.Y))
                        .FirstOrDefault();

                    double z = 0.0;
                    if (nearest != null)
                    {
                        double distance = Math.Sqrt(
                            (nearest.X - point.X) * (nearest.X - point.X) +
                            (nearest.Y - point.Y) * (nearest.Y - point.Y));
                        if (distance <= snapRadiusM) z = nearest.Z;
                    }

                    entity.Points.Add((point.X, point.Y));
                    entity.PointZ.Add(z);
                }

                project.CadEntities.Add(entity);
                project.CadEntities.Remove(contour);
                made++;
            }

            if (made > 0)
            {
                project.RebuildLayerStatesFromEntities();
                SessionBlackBoxLogger.Log("Машинное зрение",
                    $"«Плей»: перенесено в рабочие слои {made} принятых контуров; без подходящих пикетов сохранено {contours.Count(c => !surveyPoints.Any(sp => SmartGeometryEngine.DistanceToPolyline(new Point2D(sp.X, sp.Y), c.Points.Select(p => new Point2D(p.X, p.Y)).ToList()) <= corridorM))}.");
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
            int maxRoofs = int.MaxValue)
        {
            // Старый публичный вход перенаправлен на тот же строгий путь из локального кэша.
            return ExtractGuidesFromSatelliteZoom(
                minE, minN, maxE, maxN, project, surveyPoints, mskToWgs84,
                fallbackCleanCanvasBitmap, snapToSurveyRadiusM: 4.0);
        }

        /// <summary>
        /// Первичная векторизация собранного геопривязанного спутникового растра в рамке.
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
            int maxRoofs = int.MaxValue)
        {
            ClearGuides(project);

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

            int added = 0;
            int contoursSeen = 0;

            for (int clusterId = 0; clusterId < clusterCount; clusterId++)
            {
                using var mask = new Mat();
                Cv2.InRange(labelsFull, new Scalar(clusterId), new Scalar(clusterId), mask);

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
                    var ent = new CadPolylineEntity
                    {
                        LayerName = GuideLayerName,
                        NetworkType = "Кандидаты с растра",
                        Material = "RASTER_RAW_CONTOUR",
                        BlockName = GuideBlockTag,
                        FieldSemantics = $"RASTER|KMEANS_LAB|CLUSTER={clusterId}",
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
                }
            }

            if (added > 0) project.RebuildLayerStatesFromEntities();

            string summary =
                $"Векторизация открытого растра {imgW}×{imgH} px; рамка МСК-25 E={minE:F2}…{maxE:F2}, N={minN:F2}…{maxN:F2}; " +
                $"кандидатов {added}; кластеров Lab/K-means {clusterCount}; контуров просмотрено {contoursSeen}.";
            SessionBlackBoxLogger.Log("Машинное зрение", summary);
            return new UnderlayAnalysisResult(added, 0, 0, 0, summary);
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
                     string.Equals(contour.BlockName, "RASTER_ACCEPTED", StringComparison.Ordinal)) &&
                    string.Equals(contour.Material, "RASTER_RAW_CONTOUR", StringComparison.Ordinal);
                if (!project.CadEntities.Contains(contour) || !isFirstPassGuide || contour.Points.Count < 3)
                    continue;

                // Сохраняем BlockName первого прохода (временный/принятый статус)
                // и меняем только признак материала, чтобы исключение можно было отменить.
                contour.Material = "RASTER_FIRST_PASS_EXCLUSION";
                contour.FieldSemantics = (contour.FieldSemantics ?? string.Empty) +
                    "|FIRST_PASS_NOISE_EXCLUSION|REVERSIBLE";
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
                 string.Equals(e.BlockName, "RASTER_ACCEPTED", StringComparison.Ordinal))))
            {
                contour.Material = "RASTER_RAW_CONTOUR";
                contour.FieldSemantics = (contour.FieldSemantics ?? string.Empty)
                    .Replace("|FIRST_PASS_NOISE_EXCLUSION|REVERSIBLE", string.Empty, StringComparison.Ordinal);
                contour.IsUserEdited = false;
                restored++;
            }
            if (restored > 0) project.RebuildLayerStatesFromEntities();
            return restored;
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
            if (exclusions.Count == 0)
                return new UnderlayAnalysisResult(0, 0, 0, 0,
                    "Второй проход не запущен: нет подтверждённых исключений первого уровня. " +
                    "Сначала отметьте всплески первого прохода как исключения; автоматического повторного первого прохода не будет.");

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
            if (exclusionPolygons.Count == 0)
                return new UnderlayAnalysisResult(0, 0, 0, 0,
                    "Второй проход отменён: геометрия исключений первого уровня не покрывает этот растр.");
            Cv2.FillPoly(exclusionMask, exclusionPolygons, Scalar.White);
            int excludedPixels = Cv2.CountNonZero(exclusionMask);
            if (excludedPixels == 0)
                return new UnderlayAnalysisResult(0, 0, 0, 0,
                    "Второй проход отменён: контуры исключений первого уровня находятся вне выбранной рамки растра.");

            // Перезапускаем только временные кандидаты второго прохода.
            // Принятые результаты второго прохода и любые данные первого прохода сохраняются.
            project.CadEntities.RemoveAll(e =>
                string.Equals(e.BlockName, stage2Block, StringComparison.Ordinal));
            project.RebuildLayerStatesFromEntities();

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
            using var sampleRows = labSmall32.Reshape(1, sampleW * sampleH);
            using var labels = new Mat();
            using var centers = new Mat();
            const int clusterCount = 6;
            Cv2.Kmeans(sampleRows, clusterCount, labels,
                TermCriteria.Both(40, 0.25), attempts: 3,
                flags: KMeansFlags.PpCenters, centers: centers);
            using var labelsSmallInt = labels.Reshape(1, sampleH);
            using var labelsSmall = new Mat();
            labelsSmallInt.ConvertTo(labelsSmall, MatType.CV_8UC1);
            using var labelsFull = new Mat();
            Cv2.Resize(labelsSmall, labelsFull, new OpenCvSharp.Size(imgW, imgH),
                interpolation: InterpolationFlags.Nearest);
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
                        NetworkType = "Кандидаты второго прохода",
                        Material = stage2Material,
                        BlockName = stage2Block,
                        FieldSemantics = $"RASTER|STAGE=2|FIRST_PASS_EXCLUSIONS={exclusions.Count}|CLUSTER={clusterId}",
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
                $"Второй проход: {added} кандидатов; исключено областей первого уровня: {exclusions.Count} " +
                $"({excludedPixels:N0} пикселей маски); маска применена до поиска контуров; исходный растр сохранён; " +
                $"просмотрено контуров {contoursSeen}.";
            SessionBlackBoxLogger.Log("Машинное зрение", summary);
            return new UnderlayAnalysisResult(added, 0, 0, 0, summary);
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

        public static int AcceptAllGuides(UnifiedProjectModel project, IReadOnlyList<FieldSurveyPoint> surveyPoints)
        {
            // «Принять» фиксирует просмотренную геометрию, но не переносит её в рабочие CAD-слои.
            // Посадка на полевые точки выполняется только отдельной командой «Плей».
            var guides = project.CadEntities
                .Where(e => string.Equals(e.BlockName, GuideBlockTag, StringComparison.Ordinal) &&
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
                string.Equals(e.BlockName, GuideBlockTag, StringComparison.Ordinal) &&
                string.Equals(e.Material, "RASTER_RAW_CONTOUR", StringComparison.Ordinal));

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

        private static Mat ConvertSkBitmapToMat(SKBitmap bmp)
        {
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 95);
            return Cv2.ImDecode(data.ToArray(), ImreadModes.Color);
        }
    }
}
