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
            int stageId = 1)
        {
            int roads = 0, roofs = 0, largeAreas = 0, components = 0;
            const int maxPerClass = 1200;

            for (int clusterId = 0; clusterId < clusterCount; clusterId++)
            {
                using var mask = new Mat();
                Cv2.InRange(labelsFull, new Scalar(clusterId), new Scalar(clusterId), mask);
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

                    if (roads < maxPerClass && aspect >= 3.5 && longSide >= 18.0 &&
                        rectangularity >= 0.30)
                    {
                        AddPolygon(contour, "ROAD", "Кандидат дорожного покрытия — проверить",
                            "VISION_ROAD_CANDIDATES", clusterId, area, aspect,
                            pixelToMsk, project, stageId);
                        roads++;
                    }

                    if (roofs < maxPerClass && area >= 30.0 && rectangularity >= 0.70 &&
                        aspect <= 10.0 && shortSide >= 4.0)
                    {
                        AddPolygon(contour, "ROOF", "Кандидат крыши — проверить",
                            "VISION_ROOF_CANDIDATES", clusterId, area, aspect,
                            pixelToMsk, project, stageId);
                        roofs++;
                    }

                    if (largeAreas < maxPerClass && area >= 500.0)
                    {
                        AddPolygon(contour, "LARGE_AREA", "Крупная однородная площадь — назначить класс",
                            "VISION_LARGE_AREA_REVIEW", clusterId, area, aspect,
                            pixelToMsk, project, stageId);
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
            UnifiedProjectModel project, int stageId)
        {
            var entity = new CadPolylineEntity
            {
                LayerName = layer,
                NetworkType = title,
                Material = "RASTER_SEMANTIC_CANDIDATE",
                BlockName = $"VISION_SEMANTIC_STAGE_{stageId}_{semantic}",
                FieldSemantics = $"RASTER|SEMANTIC_CANDIDATE|CLASS={semantic}|STAGE={stageId}|CLUSTER={clusterId}|AREA_PX={area:F1}|ASPECT={aspect:F2}|REVIEW_REQUIRED=1",
                WorkStatus = EngineeringWorkStatus.Existing,
                IsVisible = true
            };

            foreach (var pixel in contour)
            {
                var world = pixelToMsk(pixel.X, pixel.Y);
                entity.Points.Add((world.WX, world.WY));
                entity.PointZ.Add(0.0);
            }

            if (entity.Points.Count < 3) return;
            entity.Points.Add(entity.Points[0]);
            entity.PointZ.Add(0.0);
            project.CadEntities.Add(entity);
        }
    }
}
