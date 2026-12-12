using ExpertNormCAD.Core;
using OpenCvSharp;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;

namespace ExpertNormCAD.Engines
{
    public static class UnderlayVisionGuideEngine
    {
        public const string GuideLayerName = "VISION_UNDERLAY_GUIDE";
        public const string GuideBlockTag = "VISION_GUIDE_TEMP";

        private static readonly HttpClient TileHttp = CreateTileHttp();

        private static HttpClient CreateTileHttp()
        {
            var c = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) ExpertNormCAD/1.0");
            c.DefaultRequestHeaders.Referrer = new Uri("https://maps.google.com/");
            return c;
        }

        /// <summary>Источники тайлов: пробуем по порядку, пишем в чёрный ящик, что сработало.</summary>
        private static string WorkingTileSource = string.Empty;
        private static string LastTileError = string.Empty;

        private static readonly (string Name, Func<int, int, int, string> Url)[] TileSources =
        {
            ("Google-Sat", (x, y, z) => $"https://mt{(Math.Abs(x + y) % 4)}.google.com/vt/lyrs=s&hl=ru&x={x}&y={y}&z={z}"),
            ("Google-Sat-Hybrid", (x, y, z) => $"https://mt{(Math.Abs(x + y) % 4)}.google.com/vt/lyrs=y&hl=ru&x={x}&y={y}&z={z}"),
            ("ESRI-World-Imagery", (x, y, z) => $"https://services.arcgisonline.com/ArcGIS/rest/services/World_Imagery/MapServer/tile/{z}/{y}/{x}"),
            ("Yandex-Sat", (x, y, z) => $"https://core-renderer-tiles.maps.yandex.net/tiles?l=sat&x={x}&y={y}&z={z}&scale=1")
        };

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
            ClearGuides(project);

            var sw = mskToWgs84(minE, minN);
            var ne = mskToWgs84(maxE, maxN);

            int usedZoom = 21;
            SKBitmap? cleanRaster = DownloadBestSatelliteCrop(sw.Lat, sw.Lon, ne.Lat, ne.Lon, out usedZoom);

            if (cleanRaster == null && fallbackCleanCanvasBitmap != null)
            {
                cleanRaster = fallbackCleanCanvasBitmap.Copy();
                usedZoom = 0;
            }

            if (cleanRaster == null || cleanRaster.Width < 24 || cleanRaster.Height < 24)
                return new UnderlayAnalysisResult(0, 0, 0, 0, "Не удалось получить чистый снимок космоса для этой рамки.");

            using (cleanRaster)
            {
                double spanE = Math.Max(0.1, maxE - minE);
                double spanN = Math.Max(0.1, maxN - minN);
                int imgW = cleanRaster.Width;
                int imgH = cleanRaster.Height;

                (double WX, double WY) PixelToMsk(double px, double py) =>
                    (minE + (px / imgW) * spanE, maxN - (py / imgH) * spanN);

                using var matBgr = ConvertSkBitmapToMat(cleanRaster);
                using var matHsv = new Mat();
                Cv2.CvtColor(matBgr, matHsv, ColorConversionCodes.BGR2HSV);

                // Маска зелени (деревья, кусты, трава) — зоны, где космос не видит бордюры и углы
                using var treeMask = new Mat();
                Cv2.InRange(matHsv, new Scalar(32, 35, 25), new Scalar(88, 255, 240), treeMask);
                using var kTree = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(7, 7));
                Cv2.Dilate(treeMask, treeMask, kTree);

                // Сегментация в цвете (Lab + HSV без перевода в серое!) с подавлением зелени
                using var matLab = new Mat();
                Cv2.CvtColor(matBgr, matLab, ColorConversionCodes.BGR2Lab);
                Cv2.GaussianBlur(matLab, matLab, new OpenCvSharp.Size(5, 5), 1.0);

                using var edges = new Mat();
                Cv2.Canny(matLab, edges, 35, 110);

                // Стираем границы внутри крон деревьев — под деревьями программа НЕ рисует наугад!
                using var notTreeMask = new Mat();
                Cv2.BitwiseNot(treeMask, notTreeMask);
                Cv2.BitwiseAnd(edges, notTreeMask, edges);

                using var kClose = Cv2.GetStructuringElement(MorphShapes.Rect, new OpenCvSharp.Size(3, 3));
                Cv2.MorphologyEx(edges, edges, MorphTypes.Close, kClose);

                var boxSurveyPts = surveyPoints
                    .Where(p => p.X >= minE - 3.0 && p.X <= maxE + 3.0 && p.Y >= minN - 3.0 && p.Y <= maxN + 3.0)
                    .ToList();

                Cv2.FindContours(edges, out OpenCvSharp.Point[][] rawContours, out _, RetrievalModes.List, ContourApproximationModes.ApproxSimple);

                int addedGuides = 0;
                int matchedCount = 0;
                int reviewMarkers = 0;
                int rejected = 0;
                double metresPerPx = spanE / Math.Max(1, imgW);
                const int maxGuidesPerRun = 40;

                foreach (var cnt in rawContours)
                {
                    if (addedGuides >= maxGuidesPerRun) break;
                    if (cnt.Length < 4) { rejected++; continue; }

                    var bbox = Cv2.BoundingRect(cnt);
                    if (bbox.Width >= imgW - 4 && bbox.Height >= imgH - 4) { rejected++; continue; }
                    if (bbox.Width < 16 && bbox.Height < 16) { rejected++; continue; }

                    double bboxWm = bbox.Width * metresPerPx;
                    double bboxHm = bbox.Height * metresPerPx;
                    if (bboxWm < 3.0 || bboxHm < 3.0) { rejected++; continue; }

                    double eps = Math.Max(2.0, Cv2.ArcLength(cnt, false) * 0.014);
                    var approx = Cv2.ApproxPolyDP(cnt, eps, false);
                    if (approx.Length < 2 || approx.Length > 45) continue;

                    var worldPts = approx.Select(px => PixelToMsk(px.X, px.Y)).ToList();

                    // Правила М 1:500: площадь, заполнение габарита, прямая для линий, запрет самопересечений
                    double perimeterM = ContourPerimeterM(worldPts);
                    bool closedShape = worldPts.Count >= 3 &&
                                       ContourDistanceM(worldPts[0], worldPts[^1]) <= Math.Max(1.0, perimeterM * 0.03);
                    double areaM2 = Math.Abs(ContourAreaM2(worldPts));

                    if (closedShape)
                    {
                        if (areaM2 < 12.0) { rejected++; continue; }
                        if (areaM2 / Math.Max(0.1, bboxWm * bboxHm) < 0.55) { rejected++; continue; }
                    }
                    else
                    {
                        if (perimeterM < 5.0) { rejected++; continue; }
                        if (!ContourIsStraightWithinM(worldPts, 0.45)) { rejected++; continue; }
                    }

                    if (ContourHasSelfIntersection(worldPts)) { rejected++; continue; }

                    // Сырой контур с растра (реальная форма, БЕЗ посадки) — для этапа «Домики»
                    if (worldPts.Count >= 3)
                    {
                        var rawEnt = new CadPolylineEntity
                        {
                            LayerName = GuideLayerName,
                            NetworkType = "Сырой контур растра",
                            Material = "RASTER_RAW_CONTOUR",
                            BlockName = GuideBlockTag,
                            FieldSemantics = $"RASTER_RAW|Z{usedZoom}|PTS={worldPts.Count}",
                            WorkStatus = EngineeringWorkStatus.Existing,
                            IsVisible = false
                        };
                        foreach (var wp in worldPts)
                        {
                            rawEnt.Points.Add((wp.WX, wp.WY));
                            rawEnt.PointZ.Add(0.0);
                        }
                        project.CadEntities.Add(rawEnt);
                    }
                    var nearSurvey = FindNearbySurveyPoints(worldPts, boxSurveyPts, snapToSurveyRadiusM);
                    if (nearSurvey.Count == 0 && boxSurveyPts.Count > 0) continue;

                    string guessedCode = "СИТУАЦИЯ";
                    string guessedNet = "Подсказка космоса";
                    bool isClosedBuilding = false;

                    if (nearSurvey.Count > 0)
                    {
                        matchedCount++;

                        var dom = nearSurvey
                            .Select(p => FieldCodeDictionaryEngine.ClassifyCode(p.RawCode))
                            .GroupBy(c => c.NormalizedCode)
                            .OrderByDescending(g => g.Count())
                            .First().First();

                        guessedCode = dom.NormalizedCode;
                        guessedNet = dom.LayerName;
                        isClosedBuilding = dom.Behavior == FieldFeatureBehavior.ClosedPolygonFeature;
                    }

                    // Проверяем, упирается ли контур в крону дерева — если да, обрываем и ставим '?'
                    bool touchesTree = approx.Any(pt =>
                        pt.Y >= 0 && pt.Y < treeMask.Rows && pt.X >= 0 && pt.X < treeMask.Cols &&
                        treeMask.At<byte>(pt.Y, pt.X) > 0);

                    var fittedPts = FitContourToSurveyPoints(worldPts, nearSurvey, isClosedBuilding && !touchesTree, snapToSurveyRadiusM);
                    if (fittedPts.Count < 2) continue;

                    var pts2D = fittedPts.Select(p => new Point2D(p.X, p.Y)).ToList();
                    if (isClosedBuilding && !touchesTree && pts2D.Count >= 3)
                        pts2D = SmartGeometryEngine.UntangleSimplePolygon(SmartGeometryEngine.EnsureClosed(pts2D));

                    var guideEnt = new CadPolylineEntity
                    {
                        LayerName = GuideLayerName,
                        NetworkType = guessedNet,
                        Material = guessedCode,
                        BlockName = GuideBlockTag,
                        FieldSemantics = touchesTree
                            ? $"VISION_Z{usedZoom}|NEEDS_REVIEW_TREE|TARGET={guessedNet}"
                            : $"VISION_Z{usedZoom}|TARGET={guessedNet}",
                        WorkStatus = EngineeringWorkStatus.Existing,
                        IsVisible = true
                    };

                    foreach (var wp in pts2D)
                    {
                        guideEnt.Points.Add((wp.X, wp.Y));
                        guideEnt.PointZ.Add(0.0);
                    }

                    project.CadEntities.Add(guideEnt);
                    addedGuides++;

                    if (touchesTree)
                    {
                        var stopPt = pts2D[^1];
                        AddReviewQuestionMarker(project, stopPt.X, stopPt.Y, "Контур ушёл под дерево — проверьте вручную");
                        reviewMarkers++;
                    }
                }

                if (addedGuides > 0 || reviewMarkers > 0)
                    project.RebuildLayerStatesFromEntities();

                if (usedZoom > 0)
                    SessionBlackBoxLogger.Log("Машинное зрение", $"Тайлы получены: источник {WorkingTileSource}, зум {usedZoom}.");
                else
                    SessionBlackBoxLogger.LogWarning("Машинное зрение", $"Тайлы не получены ({LastTileError}); использован экранный снимок.");

                string zoomLabel = usedZoom > 0 ? $"зум {usedZoom} ({WorkingTileSource})" : "экранный снимок";
                string summary = $"Космос ({zoomLabel}): контуров {addedGuides} (посажено на пикеты {matchedCount}), вопросов '?': {reviewMarkers}, отброшено шума: {rejected}.";
                SessionBlackBoxLogger.Log("Машинное зрение", summary);
                return new UnderlayAnalysisResult(addedGuides, matchedCount, reviewMarkers, usedZoom, summary);
            }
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

        private static SKBitmap? DownloadBestSatelliteCrop(double minLat, double minLon, double maxLat, double maxLon, out int foundZoom)
        {
            foundZoom = 21;
            for (int z = 21; z >= 18; z--)
            {
                try
                {
                    int x0 = LonToTileX(minLon, z);
                    int x1 = LonToTileX(maxLon, z);
                    int y0 = LatToTileY(maxLat, z);
                    int y1 = LatToTileY(minLat, z);

                    int tilesX = Math.Clamp(x1 - x0 + 1, 1, 6);
                    int tilesY = Math.Clamp(y1 - y0 + 1, 1, 6);

                    using var mosaic = new SKBitmap(tilesX * 256, tilesY * 256);
                    using var canvas = new SKCanvas(mosaic);
                    bool anyLoaded = false;

                    for (int tx = 0; tx < tilesX; tx++)
                    {
                        for (int ty = 0; ty < tilesY; ty++)
                        {
                            int gx = x0 + tx;
                            int gy = y0 + ty;

                            foreach (var src in TileSources)
                            {
                                try
                                {
                                    string url = src.Url(gx, gy, z);
                                    var bytes = TileHttp.GetByteArrayAsync(url).GetAwaiter().GetResult();
                                    if (bytes == null || bytes.Length < 200) continue;

                                    using var tileBmp = SKBitmap.Decode(bytes);
                                    if (tileBmp == null || tileBmp.Width < 64)
                                    {
                                        LastTileError = $"{src.Name} z={z}: ответ не является картинкой";
                                        continue;
                                    }

                                    canvas.DrawBitmap(tileBmp, tx * 256, ty * 256);
                                    anyLoaded = true;
                                    WorkingTileSource = src.Name;
                                    break;
                                }
                                catch (Exception ex)
                                {
                                    LastTileError = $"{src.Name} z={z}: {ex.GetType().Name} {ex.Message}";
                                }
                            }
                        }
                    }

                    if (anyLoaded)
                    {
                        double pxLeft = (LonToTileXExact(minLon, z) - x0) * 256.0;
                        double pxRight = (LonToTileXExact(maxLon, z) - x0) * 256.0;
                        double pxTop = (LatToTileYExact(maxLat, z) - y0) * 256.0;
                        double pxBottom = (LatToTileYExact(minLat, z) - y0) * 256.0;

                        int cx = Math.Clamp((int)Math.Floor(pxLeft), 0, mosaic.Width - 10);
                        int cy = Math.Clamp((int)Math.Floor(pxTop), 0, mosaic.Height - 10);
                        int cw = Math.Clamp((int)Math.Ceiling(pxRight - pxLeft), 10, mosaic.Width - cx);
                        int ch = Math.Clamp((int)Math.Ceiling(pxBottom - pxTop), 10, mosaic.Height - cy);

                        var cropped = new SKBitmap(cw, ch);
                        if (mosaic.ExtractSubset(cropped, new SKRectI(cx, cy, cx + cw, cy + ch)))
                        {
                            foundZoom = z;
                            return cropped;
                        }
                        cropped.Dispose();
                    }
                }
                catch
                {
                    // Если 21-й уровень недоступен — автоматически спускаемся на 20/19/18
                }
            }

            foundZoom = 0;
            return null;
        }

        private static int LonToTileX(double lon, int z) => (int)Math.Floor(LonToTileXExact(lon, z));
        private static int LatToTileY(double lat, int z) => (int)Math.Floor(LatToTileYExact(lat, z));
        private static double LonToTileXExact(double lon, int z) => (lon + 180.0) / 360.0 * (1 << z);

        private static double LatToTileYExact(double lat, int z)
        {
            double rad = lat * Math.PI / 180.0;
            return (1.0 - Math.Log(Math.Tan(rad) + 1.0 / Math.Cos(rad)) / Math.PI) / 2.0 * (1 << z);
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
                bool isBuilding = false;

                if (nearPickets.Count > 0)
                {
                    var dominant = nearPickets
                        .Select(p => FieldCodeDictionaryEngine.ClassifyCode(p.RawCode))
                        .GroupBy(info => info.NormalizedCode)
                        .OrderByDescending(group => group.Count())
                        .First().First();

                    code = dominant.NormalizedCode;
                    layer = dominant.LayerName;
                    isBuilding = dominant.Behavior == FieldFeatureBehavior.ClosedPolygonFeature;
                }

                // Если подходящих пикетов нет, сохраняем исходный контур, а не отбрасываем его.
                // При наличии строительных пикетов пробуем посадку; при неудаче оставляем растр-геометрию.
                List<Point2D> result = SmartGeometryEngine.EnsureClosed(poly2D).ToList();
                if (isBuilding && nearPickets.Count >= 2)
                {
                    var (snapped, _, snappedCount) = SmartGeometryEngine.SnapRasterContourToBuildingPickets(
                        result,
                        nearPickets.Select(p => new Point2D(p.X, p.Y)).ToList(),
                        corridorM,
                        snapRadiusM);

                    if (snapped.Count >= 4 && snappedCount >= 2)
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
                    NetworkType = isBuilding ? "Здания и сооружения" : "Ситуация",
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
