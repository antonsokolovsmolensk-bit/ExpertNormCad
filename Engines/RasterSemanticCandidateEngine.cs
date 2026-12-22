using ExpertNormCAD.Core;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Дополнительный семантический проход. Не меняет исходные цветовые контуры:
    /// добавляет отдельные проверочные гипотезы дорог, крыш и крупных площадей.
    /// </summary>
    public static class RasterSemanticCandidateEngine
    {
        public sealed record Result(int Roads, int Roofs, int LargeAreas, int Components);

        public static Result AddCandidates(
            Mat labelsFull,
            int clusterCount,
            Func<double, double, (double WX, double WY)> pixelToMsk,
            UnifiedProjectModel project,
            int stageId = 1,
            IReadOnlyCollection<int>? allowedClusterIds = null,
            Mat? excludedMask = null)
        {
            int roads = 0, roofs = 0, largeAreas = 0, components = 0;
            // Масштаб берём из геопривязки самого растра: пороги задаются в метрах,
            // а не в пикселях, поэтому не меняются при другом zoom/GSD.
            var origin = pixelToMsk(0, 0);
            var x1 = pixelToMsk(1, 0);
            var y1 = pixelToMsk(0, 1);
            double pixelWidthM = Math.Sqrt(Math.Pow(x1.WX - origin.WX, 2) + Math.Pow(x1.WY - origin.WY, 2));
            double pixelHeightM = Math.Sqrt(Math.Pow(y1.WX - origin.WX, 2) + Math.Pow(y1.WY - origin.WY, 2));
            double pixelAreaM2 = Math.Max(1e-8, pixelWidthM * pixelHeightM);

            // Повторный запуск заменяет только наш результат этого этапа.
            string stagePrefix = $"VISION_SEMANTIC_STAGE_{stageId}_";
            project.CadEntities.RemoveAll(e =>
                string.Equals(e.Material, "RASTER_SEMANTIC_CANDIDATE", StringComparison.Ordinal) &&
                (e.BlockName ?? string.Empty).StartsWith(stagePrefix, StringComparison.Ordinal));

            using var joinKernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(5, 5));
            for (int clusterId = 0; clusterId < clusterCount; clusterId++)
            {
                if (allowedClusterIds != null && !allowedClusterIds.Contains(clusterId)) continue;
                using var mask = new Mat();
                Cv2.InRange(labelsFull, new Scalar(clusterId), new Scalar(clusterId), mask);

                // Соединяем небольшие пиксельные разрывы до выделения связных областей.
                Cv2.MorphologyEx(mask, mask, MorphTypes.Close, joinKernel);
                // Закрытие не должно затягивать подтверждённые исключения/прозрачные швы.
                if (excludedMask != null && !excludedMask.Empty() &&
                    excludedMask.Rows == mask.Rows && excludedMask.Cols == mask.Cols)
                    mask.SetTo(Scalar.Black, excludedMask);
                Cv2.FindContours(mask, out Point[][] contours, out _,
                    RetrievalModes.External, ContourApproximationModes.ApproxSimple);

                foreach (var contour in contours)
                {
                    if (contour == null || contour.Length < 4) continue;
                    double areaPx = Math.Abs(Cv2.ContourArea(contour));
                    double areaM2 = areaPx * pixelAreaM2;
                    if (areaM2 < 12.0) continue;
                    components++;

                    // Геометрию оцениваем в локальных координатах МСК (float с локальным
                    // началом координат сохраняет точность при больших абсолютных E/N).
                    var worldPoints = contour.Select(p =>
                    {
                        var world = pixelToMsk(p.X, p.Y);
                        return new Point2f((float)(world.WX - origin.WX), (float)(world.WY - origin.WY));
                    }).ToArray();
                    var rotated = Cv2.MinAreaRect(worldPoints);
                    double width = Math.Max(0.01, rotated.Size.Width);
                    double height = Math.Max(0.01, rotated.Size.Height);
                    double longSide = Math.Max(width, height);
                    double shortSide = Math.Min(width, height);
                    double aspect = longSide / shortSide;
                    double rectangularity = areaM2 / Math.Max(0.01, width * height);
                    double perimeter = Math.Max(0.01, Cv2.ArcLength(worldPoints, true));
                    double compactness = (4.0 * Math.PI * areaM2) / (perimeter * perimeter);

                    // Пороговые размеры — физические, не зависят от разрешения растра.
                    // Это отбор крупных гипотез, а не окончательная семантическая модель.
                    bool roadLike = areaM2 >= 18.0 && aspect >= 2.2 &&
                                    longSide >= 8.0 && shortSide >= 1.8 && shortSide <= 25.0 &&
                                    rectangularity >= 0.12 && compactness <= 0.88;
                    bool roofLike = areaM2 >= 20.0 && rectangularity >= 0.58 &&
                                    aspect <= 5.5 && shortSide >= 3.0 && compactness >= 0.12;

                    if (roadLike)
                    {
                        AddPolygon(contour, "ROAD", "Кандидат дорожного покрытия — проверить",
                            "VISION_ROAD_CANDIDATES", clusterId, areaM2, aspect,
                            pixelToMsk, project, stageId, compactness);
                        roads++;
                    }
                    else if (roofLike)
                    {
                        AddPolygon(contour, "ROOF", "Кандидат здания/крыши — проверить",
                            "VISION_ROOF_CANDIDATES", clusterId, areaM2, aspect,
                            pixelToMsk, project, stageId, compactness);
                        roofs++;
                    }

                    if (areaM2 >= 200.0)
                    {
                        AddPolygon(contour, "LARGE_AREA", "Крупная площадь — проверить класс покрытия",
                            "VISION_LARGE_AREA_REVIEW", clusterId, areaM2, aspect,
                            pixelToMsk, project, stageId, compactness);
                        largeAreas++;
                    }
                }
            }

            project.RebuildLayerStatesFromEntities();
            return new Result(roads, roofs, largeAreas, components);
        }

        private static void AddPolygon(
            Point[] contour, string semantic, string title, string layer,
            int clusterId, double area, double aspect,
            Func<double, double, (double WX, double WY)> pixelToMsk,
            UnifiedProjectModel project, int stageId, double compactness)
        {
            var entity = new CadPolylineEntity
            {
                LayerName = layer,
                NetworkType = title,
                Material = "RASTER_SEMANTIC_CANDIDATE",
                BlockName = $"VISION_SEMANTIC_STAGE_{stageId}_{semantic}",
                FieldSemantics = $"RASTER|SEMANTIC_CANDIDATE|CLASS={semantic}|STAGE={stageId}|CLUSTER={clusterId}|AREA_M2={area:F2}|ASPECT={aspect:F2}|COMPACTNESS={compactness:F3}|HOLES_NOT_MODELED=1|REVIEW_REQUIRED=1",
                WorkStatus = EngineeringWorkStatus.Existing,
                IsVisible = true
            };

            foreach (var pixel in contour)
            {
                var world = pixelToMsk(pixel.X, pixel.Y);
                entity.Points.Add((world.WX, world.WY));
            }

            if (entity.Points.Count < 3) return;
            entity.Points.Add(entity.Points[0]);
            project.CadEntities.Add(entity);
        }
    }
}
