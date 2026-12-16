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
            IReadOnlyCollection<int>? allowedClusterIds = null)
        {
            int roads = 0, roofs = 0, largeAreas = 0, components = 0;
            const int maxPerClass = 1200;

            for (int clusterId = 0; clusterId < clusterCount; clusterId++)
            {
                if (allowedClusterIds != null && !allowedClusterIds.Contains(clusterId)) continue;
                using var mask = new Mat();
                Cv2.InRange(labelsFull, new Scalar(clusterId), new Scalar(clusterId), mask);

                // Сшиваем короткие разрывы внутри одного цветового класса до поиска
                // дорожных компонентов. Это только слой кандидатов на проверку:
                // крыши/дворовые площадки могут иметь похожую форму и не подтверждаются автоматически.
                using var roadJoinKernel = Cv2.GetStructuringElement(
                    MorphShapes.Ellipse, new Size(5, 5));
                Cv2.MorphologyEx(mask, mask, MorphTypes.Close, roadJoinKernel);

                Cv2.FindContours(mask, out Point[][] contours, out _,
                    RetrievalModes.External, ContourApproximationModes.ApproxSimple);

                foreach (var contour in contours)
                {
                    if (contour == null || contour.Length < 4) continue;
                    double area = Math.Abs(Cv2.ContourArea(contour));
                    if (area < 24.0) continue;
                    components++;

                    var rotated = Cv2.MinAreaRect(contour.Select(p => new Point2f(p.X, p.Y)).ToArray());
                    double width = Math.Max(1.0, rotated.Size.Width);
                    double height = Math.Max(1.0, rotated.Size.Height);
                    double longSide = Math.Max(width, height);
                    double shortSide = Math.Min(width, height);
                    double aspect = longSide / shortSide;
                    double rectangularity = area / Math.Max(1.0, width * height);

                    double perimeter = Math.Max(1.0, Cv2.ArcLength(contour, true));
                    double compactness = (4.0 * Math.PI * area) / (perimeter * perimeter);
                    // Более мягкий фильтр: дороги бывают широкими, криволинейными
                    // и частично закрытыми деревьями/машинами. Геометрия остаётся
                    // кандидатом с REVIEW_REQUIRED, а не автоматически принятой дорогой.
                    bool roadLike = area >= 60.0 && aspect >= 2.8 && longSide >= 24.0 &&
                                    shortSide >= 3.0 && shortSide <= 90.0 &&
                                    rectangularity >= 0.15 && compactness <= 0.82;
                    bool roofLike = area >= 80.0 && rectangularity >= 0.68 &&
                                    aspect <= 5.5 && shortSide >= 5.0 && compactness >= 0.18;

                    // Один компонент получает один основной класс: вытянутая крыша
                    // не должна одновременно дублироваться как дорога.
                    if (roads < maxPerClass && roadLike)
                    {
                        AddPolygon(contour, "ROAD", "Кандидат дорожного покрытия — проверить",
                            "VISION_ROAD_CANDIDATES", clusterId, area, aspect,
                            pixelToMsk, project, stageId, compactness);
                        roads++;
                    }
                    else if (roofs < maxPerClass && roofLike)
                    {
                        AddPolygon(contour, "ROOF", "Кандидат крыши — проверить",
                            "VISION_ROOF_CANDIDATES", clusterId, area, aspect,
                            pixelToMsk, project, stageId, compactness);
                        roofs++;
                    }

                    if (largeAreas < maxPerClass && area >= 500.0)
                    {
                        AddPolygon(contour, "LARGE_AREA", "Крупная однородная площадь — назначить класс",
                            "VISION_LARGE_AREA_REVIEW", clusterId, area, aspect,
                            pixelToMsk, project, stageId, compactness);
                        largeAreas++;
                    }
                }
            }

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
                FieldSemantics = $"RASTER|SEMANTIC_CANDIDATE|CLASS={semantic}|STAGE={stageId}|CLUSTER={clusterId}|AREA_PX={area:F1}|ASPECT={aspect:F2}|COMPACTNESS={compactness:F3}|HOLES_NOT_MODELED=1|REVIEW_REQUIRED=1",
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
