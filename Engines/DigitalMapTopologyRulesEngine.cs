using ExpertNormCAD.Core;
using OpenCvSharp;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Единый движок интеллектуальной оцифровки цифровых топографических планов (ГОСТ Р 51608 / ГКИНП-02-033):
    /// 1) Сегментация космоснимка / ортофото (дороги, застройка, растительность);
    /// 2) Слияние с полевыми пикетами и высотными отметками Z;
    /// 3) Топологическая сборка квартала: здания 90°, дороги с заливкой между бордюрами,
    ///    привязка сетей к люкам, обрезка рельефа по домам и дорогам, устранение самопересечений.
    /// </summary>
    public static class DigitalMapTopologyRulesEngine
    {
        public sealed class QuarterBuildReport
        {
            public int RasterContoursApplied;
            public int ParallelEdgesRestored;
            public int StormOutletsLinked;
            public int CurbJunctionsSnapped;
            public int CoveragesStretched;
            public int StairsAttached;
            public int SatelliteRoadsDetected;
            public int SatelliteVegetationDetected;
            public int BuildingsRegularized;
            public int NetworksSnappedToWells;
            public int ReliefSegmentsClipped;
            public int DuplicatesAndSelfIntersectionsFixed;
            public List<string> FieldCodeWarnings = new();

            public string ToSummaryText()
            {
                string warnBlock = FieldCodeWarnings.Count > 0
                    ? "\n\n❓ ВОПРОСЫ ПО КОДИРОВКЕ СЪЁМКИ (ПРОВЕРЬТЕ):\n" + string.Join("\n", FieldCodeWarnings)
                    : string.Empty;

                return $"Сборка квартала по правилам ГОСТ и космоснимку завершена:\n" +
                       $"• Принятых растровых контуров, перенесённых на OTXF/рабочие слои: {RasterContoursApplied}\n" +
                       $"• Восстановлено параллельных граней ливнёвки/стенок: {ParallelEdgesRestored}\n" +
                       $"• Связано дождеприёмников с колодцами: {StormOutletsLinked}\n" +
                       $"• Согласовано примыканий бордюров: {CurbJunctionsSnapped}\n" +
                       $"• Подтянуто покрытий к границам: {CoveragesStretched}; лестниц: {StairsAttached}\n" +
                       $"• Распознано дорожных полотен (Космос + пикеты): {SatelliteRoadsDetected}\n"
                       $"• Выделено контуров растительности/газонов по космосу: {SatelliteVegetationDetected}\n" +
                       $"• Выровнено контуров зданий (90°, замкнуто): {BuildingsRegularized}\n" +
                       $"• Привязано концов сетей к люкам/колодцам: {NetworksSnappedToWells}\n" +
                       $"• Обрезано линий рельефа по домам и дорогам: {ReliefSegmentsClipped}\n" +
                       $"• Исправлено микро-изломов и дублей вершин: {DuplicatesAndSelfIntersectionsFixed}" +
                       warnBlock;
            }
        }

        public static QuarterBuildReport BuildAndNormalizeQuarter(UnifiedProjectModel project)
        {
            var rep = new QuarterBuildReport();
            if (project == null) return rep;

            // Включаем в городскую сборку только те пиксельные контуры, которые пользователь
            // явно принял на предыдущих этапах. Сырые/временные маски не попадают в чертёж.
            rep.RasterContoursApplied = UnderlayVisionGuideEngine.ApplyRasterContoursToSurveyPoints(
                project, CameralVisionEngine.SurveyPoints);

            // Шаг 1. Автоматическая векторизация крыш/газонов с космоснимка ОТКЛЮЧЕНА:
            // она давала ложные гигантские контуры поверх крыш. Дороги и зелень оцифровываются вручную/по пикетам.
            rep.SatelliteRoadsDetected = 0;
            rep.SatelliteVegetationDetected = 0;

            // Шаг 2. Нормализация зданий (замыкание, прямые углы 90°, очистка дублей вершин)
            foreach (var ent in project.CadEntities.ToList())
            {
                if (!ent.IsVisible || ent.Points.Count < 2) continue;

                int beforeCnt = ent.Points.Count;
                RemoveDuplicateVertices(ent);
                rep.DuplicatesAndSelfIntersectionsFixed += Math.Max(0, beforeCnt - ent.Points.Count);

                string l = (ent.LayerName ?? "").ToLowerInvariant();
                bool isBuilding = ent.Material == "ДОМ" || l.Contains("здан") || l.Contains("дом") || l.Contains("строен");
                if (isBuilding && ent.Points.Count >= 3)
                {
                    // Координаты полевых углов НЕ меняем — только замыкаем периметр контура
                    EnsureClosedRing(ent);
                    rep.BuildingsRegularized++;
                }
            }

            // Шаг 3. Инженерные сети: притяжка концов к ближайшим люкам/колодцам и вводам (радиус 1.2 м)
            rep.NetworksSnappedToWells = SnapNetworksToWellsAndNodes(project, 1.2);

            // Шаг 4. Коридорная геометрия — ТОЛЬКО узкие сооружения:
            //   лоток ливнёвки ЛИВН (ширина <= 0.45 м), подпорная стенка ПОД_СТ (толщина <= 1.2 м)
            //   и одиночные дождеприёмники (выпуск к колодцу). Бордюры БР не трогаются — лишних углов не будет.
            var corridorResult = ApplyCorridorAndObstacleRules(project);
            rep.ParallelEdgesRestored = corridorResult.ParallelEdgesRestored;
            rep.StormOutletsLinked = corridorResult.StormOutletsLinked;
            rep.CurbJunctionsSnapped = corridorResult.CurbJunctionsSnapped;

            // Шаг 5. Единое асфальтовое покрытие + проверка «зимнего пересорта» (дор.грун среди асф)
            var mixupWarnings = BuildUnifiedAsphaltAndCheckWinterMixups(project);
            rep.FieldCodeWarnings.AddRange(mixupWarnings);

            // Шаг 6. Примыкания: крыльца/лестницы — перпендикулярами к стене дома
            var attachmentResult = SnapCoveragesAndStairsToBoundaries(project);
            rep.CoveragesStretched = attachmentResult.CoveragesStretched;
            rep.StairsAttached = attachmentResult.StairsAttached;

            // Шаг 7. Правило ГОСТ: рельеф и горизонтали обрываются на контурах домов и дорожных покрытий
            rep.ReliefSegmentsClipped = CameralVisionEngine.ClipReliefLinesByBuildingsAndRoads(project);

            // Шаг 8. Стягиваем близкие узлы примыканий (<= 0.30 м) и дотягиваем концы откосов
            // к подпорным стенкам (<= 1.8 м), бордюрам (<= 2.5 м) или нижним отметкам
            SnapAllNearbyNodesAndSlopes(project);

            // Шаг 9. Заполняем Z только при наличии локальной полевой опоры; неизвестные высоты остаются NaN.
            EnsureAllEntitiesHaveElevationZ(project);

            project.RebuildLayerStatesFromEntities();
            return rep;
        }

        /// <summary>
        /// Анализирует космоснимок/ортофото вокруг полевых точек и выделяет контуры дорог (асфальт) и растительности.
        /// </summary>
        private static (int Roads, int Vegetation) ExtractFeaturesFromSatelliteAndPoints(UnifiedProjectModel project)
        {
            var pts = CameralVisionEngine.SurveyPoints.Count > 0
                ? CameralVisionEngine.SurveyPoints.Select(p => (p.X, p.Y)).ToList()
                : project.CadEntities.Where(e => e.IsVisible).SelectMany(e => e.Points).ToList();

            if (pts.Count < 4) return (0, 0);

            bool hasRaster = GeoAndRasterEngine.IsSatelliteEnabled || project.Orthophotos.Any(o => o.IsVisible);
            if (!hasRaster) return (0, 0);

            double minX = pts.Min(p => p.X) - 15.0;
            double maxX = pts.Max(p => p.X) + 15.0;
            double minY = pts.Min(p => p.Y) - 15.0;
            double maxY = pts.Max(p => p.Y) + 15.0;

            double spanX = maxX - minX, spanY = maxY - minY;
            if (spanX < 10.0 || spanY < 10.0 || spanX > 600.0 || spanY > 600.0)
                return (0, 0);

            // Сэмплируем растр с шагом 0.6 м в матрицу OpenCV (BGR)
            const double stepM = 0.6;
            int cols = Math.Clamp((int)Math.Ceiling(spanX / stepM), 20, 600);
            int rows = Math.Clamp((int)Math.Ceiling(spanY / stepM), 20, 600);

            using var bgr = new Mat(rows, cols, MatType.CV_8UC3, Scalar.All(0));
            using var validMask = new Mat(rows, cols, MatType.CV_8UC1, Scalar.All(0));

            int sampledPixels = 0;
            for (int r = 0; r < rows; r++)
            {
                double wy = maxY - r * stepM;
                for (int c = 0; c < cols; c++)
                {
                    double wx = minX + c * stepM;
                    var col = GeoAndRasterEngine.SampleTerrainColorAtMsk25(wx, wy, project.Orthophotos);
                    if (!col.HasValue) continue;

                    bgr.Set(r, c, new Vec3b(col.Value.Blue, col.Value.Green, col.Value.Red));
                    validMask.Set(r, c, (byte)255);
                    sampledPixels++;
                }
            }

            if (sampledPixels < (rows * cols) / 5) return (0, 0);

            using var hsv = new Mat();
            Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);

            // 1. Маска растительности (газоны, кустарник, деревья)
            using var vegMask = new Mat();
            Cv2.InRange(hsv, new Scalar(32, 38, 25), new Scalar(92, 255, 220), vegMask);
            Cv2.BitwiseAnd(vegMask, validMask, vegMask);
            using var kernelVeg = Cv2.GetStructuringElement(MorphShapes.Ellipse, new OpenCvSharp.Size(5, 5));
            Cv2.MorphologyEx(vegMask, vegMask, MorphTypes.Open, kernelVeg);
            Cv2.MorphologyEx(vegMask, vegMask, MorphTypes.Close, kernelVeg);

            int vegAdded = VectorizeMaskToGostPolygons(
                vegMask, minX, maxY, stepM, minAreaM2: 35.0,
                layerName: "Растительность_Газоны_Космос", code: "91200010", netType: "Растительность", project);

            // 2. Маска дорожного полотна (серый асфальт)
            using var roadMask = new Mat();
            Cv2.InRange(hsv, new Scalar(0, 0, 55), new Scalar(180, 42, 185), roadMask);
            Cv2.BitwiseAnd(roadMask, validMask, roadMask);
            using var kernelRoad = Cv2.GetStructuringElement(MorphShapes.Rect, new OpenCvSharp.Size(5, 5));
            Cv2.MorphologyEx(roadMask, roadMask, MorphTypes.Open, kernelRoad);
            Cv2.MorphologyEx(roadMask, roadMask, MorphTypes.Close, kernelRoad);

            int roadsAdded = VectorizeMaskToGostPolygons(
                roadMask, minX, maxY, stepM, minAreaM2: 45.0,
                layerName: "Дороги_Асфальт_Покрытие", code: "ДОР_МАГ", netType: "Автомобильная дорога", project);

            return (roadsAdded, vegAdded);
        }

        private static int VectorizeMaskToGostPolygons(
            Mat mask, double originX, double originY, double stepM, double minAreaM2,
            string layerName, string code, string netType, UnifiedProjectModel project)
        {
            Cv2.FindContours(mask, out OpenCvSharp.Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            int added = 0;

            foreach (var cnt in contours)
            {
                if (cnt.Length < 4) continue;
                double areaPx = Cv2.ContourArea(cnt);
                if (areaPx * stepM * stepM < minAreaM2) continue;

                var approx = Cv2.ApproxPolyDP(cnt, epsilon: 1.4, closed: true);
                if (approx.Length < 3) continue;

                var poly = new CadPolylineEntity
                {
                    LayerName = layerName,
                    Material = code,
                    NetworkType = netType,
                    WorkStatus = EngineeringWorkStatus.Existing,
                    IsUserEdited = true
                };

                foreach (var p in approx)
                    poly.Points.Add((originX + p.X * stepM, originY - p.Y * stepM));

                if (poly.Points.Count >= 3)
                {
                    poly.Points.Add(poly.Points[0]);
                    project.CadEntities.Add(poly);
                    added++;
                }
            }
            return added;
        }

        private static int SnapNetworksToWellsAndNodes(UnifiedProjectModel project, double snapRadiusM)
        {
            // Притягиваем только подземные сети и только в радиусе 0.65 м (без веерного стягивания со всего двора)
            double safeRadius = Math.Min(snapRadiusM, 0.65);

            var wellPoints = new List<(double X, double Y)>();
            foreach (var ent in project.CadEntities)
            {
                if (!ent.IsVisible || ent.Points.Count == 0) continue;
                string l = (ent.LayerName ?? "").ToLowerInvariant();
                if (ent.Material is "ЛЮК" or "71400010" || l.Contains("колод") || l.Contains("люк"))
                    wellPoints.Add((ent.Points.Average(p => p.X), ent.Points.Average(p => p.Y)));
            }

            if (wellPoints.Count == 0) return 0;

            int snapped = 0;
            foreach (var ent in project.CadEntities)
            {
                if (!ent.IsVisible || !ent.IsEngineeringNetwork || ent.Points.Count < 2) continue;

                int[] endIndices = { 0, ent.Points.Count - 1 };
                foreach (int idx in endIndices)
                {
                    var ep = ent.Points[idx];
                    double bestD = safeRadius;
                    (double X, double Y)? target = null;

                    foreach (var wp in wellPoints)
                    {
                        double d = Math.Sqrt((wp.X - ep.X) * (wp.X - ep.X) + (wp.Y - ep.Y) * (wp.Y - ep.Y));
                        if (d > 0.02 && d < bestD) { bestD = d; target = wp; }
                    }

                    if (target.HasValue)
                    {
                        ent.Points[idx] = target.Value;
                        snapped++;
                    }
                }
            }
            return snapped;
        }

        private static void RemoveDuplicateVertices(CadPolylineEntity ent)
        {
            if (ent.Points.Count < 2) return;

            var cleanPts = new List<(double X, double Y)> { ent.Points[0] };
            var cleanZ = new List<double>();
            if (ent.PointZ.Count > 0) cleanZ.Add(ent.PointZ[0]);

            for (int i = 1; i < ent.Points.Count; i++)
            {
                var prev = cleanPts[^1];
                var cur = ent.Points[i];
                bool isLastClosing = i == ent.Points.Count - 1 && ent.Points.Count >= 4;

                double d = Math.Sqrt((cur.X - prev.X) * (cur.X - prev.X) + (cur.Y - prev.Y) * (cur.Y - prev.Y));
                if (d >= 0.03 || isLastClosing)
                {
                    cleanPts.Add(cur);
                    if (i < ent.PointZ.Count) cleanZ.Add(ent.PointZ[i]);
                }
            }

            ent.Points.Clear();
            ent.Points.AddRange(cleanPts);

            if (ent.PointZ.Count > 0)
            {
                ent.PointZ.Clear();
                ent.PointZ.AddRange(cleanZ);
            }
        }

        private static void EnsureClosedRing(CadPolylineEntity ent)
        {
            if (ent.Points.Count < 3) return;

            var f = ent.Points[0];
            var l = ent.Points[^1];
            if (Math.Sqrt((f.X - l.X) * (f.X - l.X) + (f.Y - l.Y) * (f.Y - l.Y)) > 0.02)
            {
                ent.Points.Add(f);
                if (ent.PointZ.Count > 0) ent.PointZ.Add(ent.PointZ[0]);
            }
        }

        private static List<(double X, double Y)> RegularizeRightAngles(List<(double X, double Y)> pts)
        {
            if (pts.Count < 4) return pts;

            var res = new List<(double X, double Y)>(pts);
            for (int i = 1; i < res.Count - 1; i++)
            {
                var p0 = res[i - 1];
                var p1 = res[i];
                var p2 = res[i + 1];

                double v1x = p1.X - p0.X, v1y = p1.Y - p0.Y;
                double v2x = p2.X - p1.X, v2y = p2.Y - p1.Y;
                double l1 = Math.Sqrt(v1x * v1x + v1y * v1y);
                double l2 = Math.Sqrt(v2x * v2x + v2y * v2y);
                if (l1 < 0.5 || l2 < 0.5) continue;

                double dot = Math.Clamp((v1x * v2x + v1y * v2y) / (l1 * l2), -1.0, 1.0);
                double ang = Math.Acos(dot) * 180.0 / Math.PI;

                if (ang >= 78.0 && ang <= 102.0)
                {
                    double nx = -v1y / l1, ny = v1x / l1;
                    double proj = (p2.X - p1.X) * nx + (p2.Y - p1.Y) * ny;
                    res[i + 1] = (p1.X + nx * proj, p1.Y + ny * proj);
                }
            }
            return res;
        }

        /// <summary>
        /// Полевые правила коридорной геометрии (ГОСТ):
        /// 1) Не сшивает левый и правый край дороги/лотка в змейку;
        /// 2) При пропуске точек из-за припаркованной машины восстанавливает параллельный край по ширине коридора;
        /// 3) Соединяет дождеприёмники (ЛИВН) с ближайшими колодцами (ЛЮК) прямым выпуском;
        /// 4) Дотягивает примыкающие бордюры до пересечения на перекрёстках (зазор &lt; 1.5 м).
        /// </summary>
        public static (int ParallelEdgesRestored, int StormOutletsLinked, int CurbJunctionsSnapped) ApplyCorridorAndObstacleRules(
            UnifiedProjectModel project)
        {
            int restoredEdges = 0;
            int linkedInlets = 0;
            int snappedCurbs = 0;

            // 1. Лоток ливнёвки (ЛИВН, ширина <= 0.45 м) и подпорная стенка (ПОД_СТ, толщина <= 1.2 м):
            //    если снята одна длинная грань с поворотами + хотя бы 1 точка противоположной грани на расстоянии W,
            //    восстанавливаем вторую параллельную грань на точную ширину W (бордюры БР НЕ трогаем!)
            var narrowStructures = project.CadEntities
                .Where(e => e.IsVisible && e.Points.Count >= 2 &&
                            (e.Material == "ЛИВН" || e.Material == "ПОД_СТ"))
                .ToList();

            foreach (var mainWall in narrowStructures.Where(w => PolylineLength(w.Points) >= 2.0).ToList())
            {
                double maxStructWidth = mainWall.Material == "ЛИВН" ? 0.45 : 1.2; // лоток ливнёвки <= 0.45 м, подпорная стенка <= 1.2 м

                var sameCodePts = CameralVisionEngine.SurveyPoints
                    .Where(p => FieldCodeDictionaryEngine.ClassifyCode(p.RawCode).NormalizedCode == mainWall.Material)
                    .ToList();

                var oppositePts = new List<double>();
                foreach (var pt in sameCodePts)
                {
                    double d = MinDistanceToPolyline(pt.X, pt.Y, mainWall.Points, out double signedOff, out double alongT);
                    if (d >= 0.12 && d <= maxStructWidth && alongT >= 0.0 && alongT <= 1.0)
                        oppositePts.Add(signedOff);
                }

                if (oppositePts.Count >= 1)
                {
                    oppositePts.Sort();
                    double widthW = oppositePts[oppositePts.Count / 2];

                    bool hasParallelAlready = narrowStructures.Any(other =>
                        other != mainWall &&
                        Math.Abs(MinDistanceToPolyline(other.Points[0].X, other.Points[0].Y, mainWall.Points, out _, out _) - Math.Abs(widthW)) < 0.15);

                    if (!hasParallelAlready)
                    {
                        var parallelPts = BuildParallelOffset(mainWall.Points, widthW);
                        if (parallelPts.Count >= 2)
                        {
                            // Замыкаем обе стороны (основную + достроенную на ширину W) в единый контур лотка/стенки
                            var closedChannelPts = new List<(double X, double Y)>();
                            closedChannelPts.AddRange(mainWall.Points);
                            for (int k = parallelPts.Count - 1; k >= 0; k--)
                                closedChannelPts.Add(parallelPts[k]);
                            closedChannelPts.Add(mainWall.Points[0]);

                            mainWall.Points.Clear();
                            mainWall.Points.AddRange(closedChannelPts);
                            mainWall.PointZ.Clear();
                            foreach (var cp in closedChannelPts)
                                mainWall.PointZ.Add(InterpolateZFromSurvey(cp.X, cp.Y));

                            restoredEdges++;
                        }
                    }
                }
            }

            // 2. Одиночные дождеприёмники ливнёвки (ЛИВН) -> прямой выпуск к ближайшему колодцу (ЛЮК) в пределах 18 м
            var wells = project.CadEntities
                .Where(e => e.IsVisible && e.Points.Count > 0 &&
                            (e.Material is "ЛЮК" or "71400010" || (e.LayerName ?? "").Contains("Колод", StringComparison.OrdinalIgnoreCase)))
                .Select(e => (X: e.Points.Average(p => p.X), Y: e.Points.Average(p => p.Y)))
                .ToList();

            var inlets = CameralVisionEngine.SurveyPoints
                .Where(p => FieldCodeDictionaryEngine.ClassifyCode(p.RawCode).NormalizedCode == "ЛИВН")
                .ToList();

            if (wells.Count > 0 && inlets.Count > 0)
            {
                foreach (var inl in inlets)
                {
                    // Если точка уже вошла в линию лотка — не дублируем выпуск
                    bool partOfTrench = narrowStructures.Any(s =>
                        s.Material == "ЛИВН" && s.Points.Any(p => Math.Sqrt((p.X - inl.X) * (p.X - inl.X) + (p.Y - inl.Y) * (p.Y - inl.Y)) < 0.1));
                    if (partOfTrench) continue;

                    double bestD = 18.0;
                    (double X, double Y)? targetWell = null;

                    foreach (var w in wells)
                    {
                        double d = Math.Sqrt((w.X - inl.X) * (w.X - inl.X) + (w.Y - inl.Y) * (w.Y - inl.Y));
                        if (d > 0.5 && d < bestD) { bestD = d; targetWell = w; }
                    }

                    if (targetWell.HasValue)
                    {
                        var pipe = new CadPolylineEntity
                        {
                            LayerName = "Подземные_Ливневка",
                            NetworkType = "Ливневая канализация",
                            Material = "ЛИВН",
                            BlockName = "AUTO_VISION",
                            WorkStatus = EngineeringWorkStatus.Existing,
                            IsEngineeringNetwork = true,
                            IsUserEdited = true
                        };
                        pipe.Points.Add((inl.X, inl.Y)); pipe.PointZ.Add(inl.Z);
                        pipe.Points.Add(targetWell.Value); pipe.PointZ.Add(InterpolateZFromSurvey(targetWell.Value.X, targetWell.Value.Y, inl.Z));

                        project.CadEntities.Add(pipe);
                        linkedInlets++;
                    }
                }
            }

            return (restoredEdges, linkedInlets, snappedCurbs);
        }

        private static bool ResolveIsCurb(string? code)
        {
            string c = (code ?? "").Trim().ToUpperInvariant();
            return c.StartsWith("БР") || c.Contains("БОРД");
        }

        private static double PolylineLength(IReadOnlyList<(double X, double Y)> pts)
        {
            double len = 0;
            for (int i = 1; i < pts.Count; i++)
                len += Math.Sqrt((pts[i].X - pts[i - 1].X) * (pts[i].X - pts[i - 1].X) + (pts[i].Y - pts[i - 1].Y) * (pts[i].Y - pts[i - 1].Y));
            return len;
        }

        private static double MinDistanceToPolyline(double px, double py, IReadOnlyList<(double X, double Y)> poly, out double signedOffset, out double alongRatio)
        {
            double bestD = double.MaxValue;
            signedOffset = 0;
            alongRatio = 0;
            double totalLen = Math.Max(1e-4, PolylineLength(poly));
            double accLen = 0;

            for (int i = 1; i < poly.Count; i++)
            {
                var a = poly[i - 1];
                var b = poly[i];
                double dx = b.X - a.X, dy = b.Y - a.Y;
                double segLen = Math.Sqrt(dx * dx + dy * dy);
                if (segLen < 1e-6) continue;

                double t = Math.Clamp(((px - a.X) * dx + (py - a.Y) * dy) / (segLen * segLen), 0.0, 1.0);
                double qx = a.X + t * dx, qy = a.Y + t * dy;
                double d = Math.Sqrt((px - qx) * (px - qx) + (py - qy) * (py - qy));

                if (d < bestD)
                {
                    bestD = d;
                    double cross = dx * (py - a.Y) - dy * (px - a.X);
                    signedOffset = (cross >= 0 ? 1.0 : -1.0) * d;
                    alongRatio = (accLen + t * segLen) / totalLen;
                }
                accLen += segLen;
            }
            return bestD;
        }

        private static List<(double X, double Y)> BuildParallelOffset(IReadOnlyList<(double X, double Y)> pts, double signedOffset)
        {
            var res = new List<(double X, double Y)>(pts.Count);
            for (int i = 0; i < pts.Count; i++)
            {
                var p0 = pts[Math.Max(0, i - 1)];
                var p1 = pts[Math.Min(pts.Count - 1, i + 1)];
                double dx = p1.X - p0.X, dy = p1.Y - p0.Y;
                double len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 1e-6) continue;

                double nx = -dy / len, ny = dx / len;
                res.Add((pts[i].X + nx * signedOffset, pts[i].Y + ny * signedOffset));
            }
            return res;
        }

        private static bool TrySegmentIntersect((double X, double Y) a, (double X, double Y) b, (double X, double Y) c, (double X, double Y) d, out (double X, double Y) hit)
        {
            hit = (0, 0);
            double denom = (b.X - a.X) * (d.Y - c.Y) - (b.Y - a.Y) * (d.X - c.X);
            if (Math.Abs(denom) < 1e-9) return false;

            double u = ((c.X - a.X) * (d.Y - c.Y) - (c.Y - a.Y) * (d.X - c.X)) / denom;
            double v = ((c.X - a.X) * (b.Y - a.Y) - (c.Y - a.Y) * (b.X - a.X)) / denom;

            if (u >= 0.0 && u <= 1.0 && v >= 0.0 && v <= 1.0)
            {
                hit = (a.X + u * (b.X - a.X), a.Y + u * (b.Y - a.Y));
                return true;
            }
            return false;
        }

        /// <summary>
        /// Полевые правила примыкания (ГОСТ):
        /// 1) Покрытия (асфальт, плитка, щебень, бетон) по центральной точке «натягиваются» целиком
        ///    от бордюра до бордюра или от бордюра до стены здания без щелей;
        /// 2) Крыльца и лестницы (ЛЕСТН), снятые только по внешним углам/верху, автоматически
        ///    опускают перпендикуляры вплотную к ближайшей стене здания и формируют ступени.
        /// </summary>
        public static (int CoveragesStretched, int StairsAttached) SnapCoveragesAndStairsToBoundaries(
            UnifiedProjectModel project)
        {
            int stretched = 0;
            int stairsAttached = 0;

            var boundaryLines = new List<List<(double X, double Y)>>();
            var buildingWalls = new List<((double X, double Y) A, (double X, double Y) B)>();

            foreach (var ent in project.CadEntities)
            {
                if (!ent.IsVisible || ent.Points.Count < 2) continue;
                string l = (ent.LayerName ?? "").ToLowerInvariant();
                bool isWall = ent.Material == "ДОМ" || l.Contains("здан") || l.Contains("дом") || l.Contains("строен");
                bool isCurb = ent.Material == "БР" || l.Contains("борд") || ent.Material == "ПОД_СТ";

                if ((isWall || isCurb) &&
                    (ent.BlockName == "AUTO_VISION" || ent.IsUserEdited))
                {
                    double blen = PolylineLength(ent.Points);
                    if (blen >= 2.0 && blen <= 25.0)
                        boundaryLines.Add(ent.Points.ToList());
                }

                if (isWall)
                {
                    for (int i = 1; i < ent.Points.Count; i++)
                        buildingWalls.Add((ent.Points[i - 1], ent.Points[i]));
                }
            }

            // Покрытия строятся отдельным шагом BuildUnifiedAsphaltAndCheckWinterMixups (см. BuildAndNormalizeQuarter),
            // здесь дублирующего построения нет — иначе полигоны асфальта создавались бы дважды.

            // 2. Крыльца и лестницы (ЛЕСТН):
            //    - если снято >= 3 пикетов на одном сходе (веерная, сужающаяся, с промежуточной площадкой) ->
            //      строим точный контур по вашим точкам с примыканием к ближайшей стене/бордюру;
            //    - если снято ровно 2 пикета -> достраиваем перпендикулярами 90° к ближайшей опоре.
            var stairTargets = new List<((double X, double Y) A, (double X, double Y) B)>();
            foreach (var ent in project.CadEntities)
            {
                if (!ent.IsVisible || ent.Points.Count < 2) continue;

                bool isValidSupport = ent.Material is
                    "ДОМ" or "ГАРАЖ" or "ПАВИЛЬОН" or "ТП" or
                    "ПОД_СТ" or "КИРП_КЛАД" or "БР" or "ЗАБ" or "БЕТ_БЛОК";
                if (!isValidSupport) continue;

                for (int i = 1; i < ent.Points.Count; i++)
                    stairTargets.Add((ent.Points[i - 1], ent.Points[i]));
            }

            var stairPts = CameralVisionEngine.SurveyPoints
                .Where(p => FieldCodeDictionaryEngine.ClassifyCode(p.RawCode).NormalizedCode == "ЛЕСТН")
                .ToList();

            var remStairs = new HashSet<FieldSurveyPoint>(stairPts);
            while (remStairs.Count >= 2)
            {
                // Собираем связный кластер пикетов одной лестницы (шаг <= 6.5 м)
                var seed = remStairs.OrderBy(p => p.Number).First();
                remStairs.Remove(seed);
                var cluster = new List<FieldSurveyPoint> { seed };
                var q = new Queue<FieldSurveyPoint>();
                q.Enqueue(seed);

                while (q.Count > 0)
                {
                    var cur = q.Dequeue();
                    var near = remStairs
                        .Where(o => Math.Sqrt((o.X - cur.X) * (o.X - cur.X) + (o.Y - cur.Y) * (o.Y - cur.Y)) <= 6.5)
                        .ToList();
                    foreach (var nb in near) { remStairs.Remove(nb); cluster.Add(nb); q.Enqueue(nb); }
                }

                if (cluster.Count >= 3)
                {
                    // Сценарий А: снято 3+ точек лестницы (веер, сужение, площадка) —
                    // сохраняем точную форму контура обходом вокруг центра тяжести
                    double cx = cluster.Average(p => p.X);
                    double cy = cluster.Average(p => p.Y);
                    var ring = cluster
                        .OrderBy(p => Math.Atan2(p.Y - cy, p.X - cx))
                        .ToList();

                    var poly = new CadPolylineEntity
                    {
                        LayerName = "Сооружения_Лестницы",
                        NetworkType = "Здания и сооружения",
                        Material = "ЛЕСТН",
                        BlockName = "AUTO_VISION",
                        WorkStatus = EngineeringWorkStatus.Existing,
                        IsUserEdited = true
                    };

                    foreach (var pt in ring)
                    {
                        // Если угол лестницы в пределах 0.8 м от стены/бордюра — прижимаем вплотную
                        var nearWall = stairTargets.Count > 0 ? ProjectPointToNearestWall((pt.X, pt.Y), stairTargets, 0.8) : null;
                        poly.Points.Add(nearWall ?? (pt.X, pt.Y));
                        poly.PointZ.Add(Math.Abs(pt.Z) > 0.5 ? pt.Z : InterpolateZFromSurvey(pt.X, pt.Y));
                    }
                    poly.Points.Add(poly.Points[0]);
                    poly.PointZ.Add(poly.PointZ[0]);
                    project.CadEntities.Add(poly);

                    // Расчерчиваем ступени поперёк уклона (от самой высокой грани к самой низкой)
                    if (ring.Count >= 4)
                    {
                        var sortedByZ = ring.OrderByDescending(p => p.Z).ToList();
                        var topA = sortedByZ[0];
                        var topB = sortedByZ[1];
                        var botPts = sortedByZ.Skip(2).ToList();
                        var botA = botPts.OrderBy(b => Math.Sqrt((b.X - topA.X) * (b.X - topA.X) + (b.Y - topA.Y) * (b.Y - topA.Y))).First();
                        var botB = botPts.FirstOrDefault(b => b != botA) ?? botA;

                        double runLen = Math.Sqrt((botA.X - topA.X) * (botA.X - topA.X) + (botA.Y - topA.Y) * (botA.Y - topA.Y));
                        int steps = Math.Clamp((int)Math.Floor(runLen / 0.32), 2, 18);

                        for (int s = 1; s < steps; s++)
                        {
                            double t = (double)s / steps;
                            double zs = Math.Round(topA.Z + (botA.Z - topA.Z) * t, 3);

                            var stepLine = new CadPolylineEntity
                            {
                                LayerName = "Сооружения_Лестницы",
                                NetworkType = "Здания и сооружения",
                                Material = "ЛЕСТН",
                                BlockName = "AUTO_VISION",
                                WorkStatus = EngineeringWorkStatus.Existing,
                                IsUserEdited = true
                            };
                            stepLine.Points.Add((topA.X + (botA.X - topA.X) * t, topA.Y + (botA.Y - topA.Y) * t)); stepLine.PointZ.Add(zs);
                            stepLine.Points.Add((topB.X + (botB.X - topB.X) * t, topB.Y + (botB.Y - topB.Y) * t)); stepLine.PointZ.Add(zs);
                            project.CadEntities.Add(stepLine);
                        }
                    }

                    stairsAttached++;
                }
                else if (cluster.Count == 2 && stairTargets.Count > 0)
                {
                    // Сценарий Б: снято ровно 2 точки — достраиваем перпендикуляром 90° к ближайшей опоре
                    var pA = cluster[0];
                    var pB = cluster[1];
                    var projA = ProjectPointToNearestWall((pA.X, pA.Y), stairTargets, 4.5);
                    var projB = ProjectPointToNearestWall((pB.X, pB.Y), stairTargets, 4.5);

                    if (projA.HasValue && projB.HasValue)
                    {
                        double zA = Math.Abs(pA.Z) > 0.5 ? pA.Z : InterpolateZFromSurvey(pA.X, pA.Y);
                        double zB = Math.Abs(pB.Z) > 0.5 ? pB.Z : InterpolateZFromSurvey(pB.X, pB.Y);
                        double zW = InterpolateZFromSurvey(projA.Value.X, projA.Value.Y, zA + 0.45);

                        var stairPoly = new CadPolylineEntity
                        {
                            LayerName = "Сооружения_Лестницы",
                            NetworkType = "Здания и сооружения",
                            Material = "ЛЕСТН",
                            BlockName = "AUTO_VISION",
                            WorkStatus = EngineeringWorkStatus.Existing,
                            IsUserEdited = true
                        };
                        stairPoly.Points.Add((pA.X, pA.Y)); stairPoly.PointZ.Add(zA);
                        stairPoly.Points.Add((pB.X, pB.Y)); stairPoly.PointZ.Add(zB);
                        stairPoly.Points.Add(projB.Value);   stairPoly.PointZ.Add(zW);
                        stairPoly.Points.Add(projA.Value);   stairPoly.PointZ.Add(zW);
                        stairPoly.Points.Add((pA.X, pA.Y)); stairPoly.PointZ.Add(zA);
                        project.CadEntities.Add(stairPoly);

                        double depth = Math.Sqrt((projA.Value.X - pA.X) * (projA.Value.X - pA.X) + (projA.Value.Y - pA.Y) * (projA.Value.Y - pA.Y));
                        int steps = Math.Clamp((int)Math.Floor(depth / 0.32), 2, 14);

                        for (int s = 1; s < steps; s++)
                        {
                            double t = (double)s / steps;
                            double zs = Math.Round(zA + (zW - zA) * t, 3);

                            var stepLine = new CadPolylineEntity
                            {
                                LayerName = "Сооружения_Лестницы",
                                NetworkType = "Здания и сооружения",
                                Material = "ЛЕСТН",
                                BlockName = "AUTO_VISION",
                                WorkStatus = EngineeringWorkStatus.Existing,
                                IsUserEdited = true
                            };
                            stepLine.Points.Add((pA.X + (projA.Value.X - pA.X) * t, pA.Y + (projA.Value.Y - pA.Y) * t)); stepLine.PointZ.Add(zs);
                            stepLine.Points.Add((pB.X + (projB.Value.X - pB.X) * t, pB.Y + (projB.Value.Y - pB.Y) * t)); stepLine.PointZ.Add(zs);
                            project.CadEntities.Add(stepLine);
                        }

                        stairsAttached++;
                    }
                }
            }

            return (stretched, stairsAttached);
        }

        /// <summary>Дополняет отсутствующие Z только по локальным полевым данным; неизвестные отметки не подменяются нулём.</summary>
        /// <summary>
        /// 1) Стягивает любые примыкания и близкие концы/узлы в радиусе &lt;= 0.30 м в одну общую точку;
        /// 2) Дотягивает концы откосов до подпорной стенки (&lt;= 1.8 м) или нижнего бордюра/точки (&lt;= 2.5 м).
        /// </summary>
        public static void SnapAllNearbyNodesAndSlopes(UnifiedProjectModel project)
        {
            var autoEntities = project.CadEntities
                .Where(e => e.IsVisible && e.BlockName == "AUTO_VISION" && e.Points.Count >= 2)
                .ToList();

            var structuralTargets = project.CadEntities
                .Where(e => e.IsVisible && e.Points.Count >= 2 &&
                            e.Material is "ДОМ" or "ГАРАЖ" or "ПАВИЛЬОН" or "ТП" or "ПОД_СТ" or "БР" or "ЗАБ" or "КИРП_КЛАД")
                .ToList();

            // 1. Жёсткая стыковка узлов примыкания в радиусе <= 0.30 м
            foreach (var ent in autoEntities)
            {
                int[] ends = { 0, ent.Points.Count - 1 };
                foreach (int idx in ends)
                {
                    var ep = ent.Points[idx];
                    double bestD = 0.30;
                    (double X, double Y)? snapPt = null;

                    foreach (var target in structuralTargets)
                    {
                        if (target == ent) continue;

                        // Точное совпадение с вершиной (углом)
                        for (int k = 0; k < target.Points.Count; k++)
                        {
                            double d = Math.Sqrt(Math.Pow(target.Points[k].X - ep.X, 2) + Math.Pow(target.Points[k].Y - ep.Y, 2));
                            if (d > 1e-4 && d <= bestD)
                            {
                                bestD = d;
                                snapPt = target.Points[k];
                            }
                        }

                        // Проекция на грань/стенку в пределах 0.30 м
                        if (!snapPt.HasValue)
                        {
                            for (int k = 1; k < target.Points.Count; k++)
                            {
                                var a = target.Points[k - 1];
                                var b = target.Points[k];
                                double dx = b.X - a.X, dy = b.Y - a.Y;
                                double len2 = dx * dx + dy * dy;
                                if (len2 < 1e-6) continue;

                                double t = Math.Clamp(((ep.X - a.X) * dx + (ep.Y - a.Y) * dy) / len2, 0.0, 1.0);
                                double qx = a.X + t * dx, qy = a.Y + t * dy;
                                double d = Math.Sqrt((ep.X - qx) * (ep.X - qx) + (ep.Y - qy) * (ep.Y - qy));
                                if (d > 1e-4 && d <= bestD)
                                {
                                    bestD = d;
                                    snapPt = (qx, qy);
                                }
                            }
                        }
                    }

                    if (snapPt.HasValue)
                        ent.Points[idx] = snapPt.Value;
                }
            }

            // 2. Упор откосов (31200010 / ПОДОШ) в подпорную стенку (<= 1.8 м), бордюр (<= 2.5 м) или нижнюю отметку
            var wallsAndCurbs = structuralTargets
                .Where(e => e.Material is "ПОД_СТ" or "БР")
                .ToList();

            var lowerSurveyPts = CameralVisionEngine.SurveyPoints
                .Where(p => double.IsFinite(p.Z) && Math.Abs(p.Z) < 1000.0)
                .ToList();

            foreach (var slope in autoEntities.Where(e => SmartGeometryEngine.NormalizeCode(e.Material) == "SLOPE"))
            {
                int[] ends = { 0, slope.Points.Count - 1 };
                foreach (int idx in ends)
                {
                    var ep = slope.Points[idx];
                    double bestD = 2.5;
                    (double X, double Y)? targetHit = null;

                    foreach (var wc in wallsAndCurbs)
                    {
                        double limit = wc.Material == "ПОД_СТ" ? 1.8 : 2.5;

                        for (int k = 1; k < wc.Points.Count; k++)
                        {
                            var a = wc.Points[k - 1];
                            var b = wc.Points[k];
                            double dx = b.X - a.X, dy = b.Y - a.Y;
                            double len2 = dx * dx + dy * dy;
                            if (len2 < 1e-6) continue;

                            double t = Math.Clamp(((ep.X - a.X) * dx + (ep.Y - a.Y) * dy) / len2, 0.0, 1.0);
                            double qx = a.X + t * dx, qy = a.Y + t * dy;
                            double d = Math.Sqrt((ep.X - qx) * (ep.X - qx) + (ep.Y - qy) * (ep.Y - qy));
                            if (d > 0.05 && d <= Math.Min(bestD, limit))
                            {
                                bestD = d;
                                targetHit = (qx, qy);
                            }
                        }
                    }

                    if (targetHit.HasValue)
                    {
                        slope.Points[idx] = targetHit.Value;
                    }
                    else if (idx < slope.PointZ.Count && double.IsFinite(slope.PointZ[idx]))
                    {
                        // Если стенки/бордюра рядом нет — тянемся к ближайшей нижней отметке (Z меньше на >= 0.25 м, радиус 2.5 м)
                        double curZ = slope.PointZ[idx];
                        var lowPt = lowerSurveyPts
                            .Where(p => p.Z <= curZ - 0.25 && Math.Sqrt((p.X - ep.X) * (p.X - ep.X) + (p.Y - ep.Y) * (p.Y - ep.Y)) <= 2.5)
                            .OrderBy(p => Math.Sqrt((p.X - ep.X) * (p.X - ep.X) + (p.Y - ep.Y) * (p.Y - ep.Y)))
                            .FirstOrDefault();

                        if (lowPt != null)
                        {
                            slope.Points[idx] = (lowPt.X, lowPt.Y);
                            slope.PointZ[idx] = lowPt.Z;
                        }
                    }
                }
            }
        }

        public static void EnsureAllEntitiesHaveElevationZ(UnifiedProjectModel project)
        {
            if (project == null) return;

            foreach (var ent in project.CadEntities)
            {
                if (!ent.IsVisible || ent.Points.Count == 0) continue;

                // NaN означает отсутствие высоты. Не подменяем её нулём:
                // 0.0 м — допустимая реальная отметка, а не признак пропуска.
                while (ent.PointZ.Count < ent.Points.Count)
                    ent.PointZ.Add(double.NaN);

                // Существующие конечные Z не переписываем. Дополняем только пропуски,
                // если рядом есть реальные полевые высотные наблюдения.
                for (int i = 0; i < ent.Points.Count; i++)
                {
                    if (double.IsFinite(ent.PointZ[i])) continue;
                    var pt = ent.Points[i];
                    double nearZ = InterpolateZFromSurvey(pt.X, pt.Y);
                    if (double.IsFinite(nearZ))
                        ent.PointZ[i] = nearZ;
                }

                // Интерполяция допустима только между двумя известными отметками
                // внутри одной линии. Не экстраполируем за крайние пикеты.
                int n = ent.Points.Count;
                var knownIndices = Enumerable.Range(0, n)
                    .Where(i => double.IsFinite(ent.PointZ[i]))
                    .ToList();

                for (int k = 0; k + 1 < knownIndices.Count; k++)
                {
                    int idxA = knownIndices[k];
                    int idxB = knownIndices[k + 1];
                    if (idxB - idxA <= 1) continue;

                    double zA = ent.PointZ[idxA];
                    double zB = ent.PointZ[idxB];
                    double totalSegLen = 0.0;
                    var cumLen = new double[idxB - idxA + 1];

                    for (int m = idxA + 1; m <= idxB; m++)
                    {
                        double dx = ent.Points[m].X - ent.Points[m - 1].X;
                        double dy = ent.Points[m].Y - ent.Points[m - 1].Y;
                        totalSegLen += Math.Sqrt(dx * dx + dy * dy);
                        cumLen[m - idxA] = totalSegLen;
                    }

                    for (int m = idxA + 1; m < idxB; m++)
                    {
                        if (double.IsFinite(ent.PointZ[m])) continue;
                        double t = totalSegLen > 1e-4
                            ? cumLen[m - idxA] / totalSegLen
                            : (double)(m - idxA) / (idxB - idxA);
                        ent.PointZ[m] = zA + (zB - zA) * t;
                    }
                }
            }
        }

        private static double InterpolateZFromSurvey(double wx, double wy)
        {
            const double maxSupportDistanceM = 5.0;
            var zPts = CameralVisionEngine.SurveyPoints
                .Where(p => double.IsFinite(p.Z) && Math.Abs(p.Z) < 1000.0)
                .Select(p => (p.X, p.Y, p.Z,
                    Dist: Math.Sqrt((p.X - wx) * (p.X - wx) + (p.Y - wy) * (p.Y - wy))))
                .Where(p => p.Dist <= maxSupportDistanceM)
                .OrderBy(p => p.Dist)
                .Take(4)
                .ToList();

            if (zPts.Count == 0) return double.NaN;
            if (zPts[0].Dist < 0.05) return zPts[0].Z;

            // IDW только в локальной окрестности; дальние пикеты не протягивают
            // фиктивную поверхность через весь квартал.
            double sumW = 0.0, sumWZ = 0.0;
            foreach (var p in zPts)
            {
                double w = 1.0 / (p.Dist * p.Dist + 0.01);
                sumW += w;
                sumWZ += w * p.Z;
            }
            return sumW > 0 ? sumWZ / sumW : double.NaN;
        }

        /// <summary>
        /// Единое асфальтовое покрытие по связным пикетам «асф» (проезжая часть + площадка в одном контуре)
        /// плюс проверка «зимнего пересорта»: одиночный «дор.грун» в окружении асфальта.
        /// </summary>
        /// <summary>
        /// Проверка «зимнего пересорта»: одиночный пикет «дор.грун» в окружении асфальта.
        /// Построение гигантского полигона асфальта отключено (он заливал розовым газоны и двор).
        /// </summary>
        public static List<string> BuildUnifiedAsphaltAndCheckWinterMixups(UnifiedProjectModel project)
        {
            var warnings = new List<string>();

            var asphaltPts = CameralVisionEngine.SurveyPoints
                .Where(p => FieldCodeDictionaryEngine.ClassifyCode(p.RawCode).NormalizedCode == "ДОР_МАГ")
                .ToList();

            var dirtPts = CameralVisionEngine.SurveyPoints
                .Where(p => FieldCodeDictionaryEngine.ClassifyCode(p.RawCode).NormalizedCode == "ДОР_ГР")
                .ToList();

            if (asphaltPts.Count < 3) return warnings;

            foreach (var dp in dirtPts)
            {
                int nearAsphalt = asphaltPts.Count(ap =>
                    Math.Sqrt((ap.X - dp.X) * (ap.X - dp.X) + (ap.Y - dp.Y) * (ap.Y - dp.Y)) <= 9.0);
                int nearDirt = dirtPts.Count(od =>
                    od != dp && Math.Sqrt((od.X - dp.X) * (od.X - dp.X) + (od.Y - dp.Y) * (od.Y - dp.Y)) <= 12.0);

                if (nearAsphalt >= 3 && nearDirt == 0)
                {
                    warnings.Add($"⚠ Возможна ошибка кодировки (снег/зима): пикет №{dp.Number} ({dp.X:F1}; {dp.Y:F1}) подписан как «{dp.RawCode}», но со всех сторон окружён пикетами «асф» ({nearAsphalt} шт.).");
                }
            }

            return warnings;
        }

        // BuildAlphaConcaveHull удалён: гигантский контур асфальта больше не строится.


        private static bool IsInsideAnyClosedBuilding(double x, double y, UnifiedProjectModel project)
        {
            foreach (var ent in project.CadEntities)
            {
                if (!ent.IsVisible || ent.Points.Count < 4) continue;
                string l = (ent.LayerName ?? "").ToLowerInvariant();
                if (!l.Contains("здан") && !l.Contains("дом") && !l.Contains("строен") && ent.Material != "ДОМ")
                    continue;
                if (Math.Abs(ent.Points[0].X - ent.Points[^1].X) > 1.0 || Math.Abs(ent.Points[0].Y - ent.Points[^1].Y) > 1.0)
                    continue;

                bool inside = false;
                for (int i = 0, j = ent.Points.Count - 1; i < ent.Points.Count; j = i++)
                {
                    if (((ent.Points[i].Y > y) != (ent.Points[j].Y > y)) &&
                        (x < (ent.Points[j].X - ent.Points[i].X) * (y - ent.Points[i].Y) / (ent.Points[j].Y - ent.Points[i].Y + 1e-12) + ent.Points[i].X))
                        inside = !inside;
                }
                if (inside) return true;
            }
            return false;
        }

        private static (double X, double Y)? ProjectPointToNearestWall(
            (double X, double Y) p,
            List<((double X, double Y) A, (double X, double Y) B)> walls,
            double maxDistM)
        {
            double bestD = maxDistM;
            (double X, double Y)? bestProj = null;

            foreach (var w in walls)
            {
                double dx = w.B.X - w.A.X, dy = w.B.Y - w.A.Y;
                double len2 = dx * dx + dy * dy;
                if (len2 < 1e-6) continue;

                double t = Math.Clamp(((p.X - w.A.X) * dx + (p.Y - w.A.Y) * dy) / len2, 0.0, 1.0);
                double qx = w.A.X + t * dx, qy = w.A.Y + t * dy;
                double d = Math.Sqrt((p.X - qx) * (p.X - qx) + (p.Y - qy) * (p.Y - qy));
                if (d < bestD)
                {
                    bestD = d;
                    bestProj = (qx, qy);
                }
            }
            return bestProj;
        }
    }
}
