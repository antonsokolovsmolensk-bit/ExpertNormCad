using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Builds a first, review-only vector layer for road and paved-area hypotheses
    /// from the contours already produced by satellite pass 2. It deliberately
    /// does not claim semantic certainty: every result remains REVIEW_REQUIRED.
    /// </summary>
    public static class RoadAndSurfaceCandidateEngine
    {
        public sealed record Result(int Roads, int PavedAreas, int SourceContours);

        public static Result BuildFromSecondPass(UnifiedProjectModel project)
        {
            if (project == null) return new Result(0, 0, 0);

            // Replace only our own derived preview. Original raster contours and
            // manually accepted geometry are never deleted or modified.
            project.CadEntities.RemoveAll(e =>
                string.Equals(e.Material, "ROAD_SURFACE_CANDIDATE", StringComparison.Ordinal));

            var sources = project.CadEntities.Where(e =>
                string.Equals(e.Material, "RASTER_STAGE2_RAW_CONTOUR", StringComparison.Ordinal) &&
                string.Equals(e.BlockName, "VISION_GUIDE_STAGE2_TEMP", StringComparison.Ordinal) &&
                e.Points != null && e.Points.Count >= 4).ToList();

            int roads = 0, areas = 0;
            foreach (var source in sources)
            {
                var pts = source.Points
                    .Where(p => double.IsFinite(p.X) && double.IsFinite(p.Y))
                    .ToList();
                if (pts.Count < 4) continue;

                double minX = pts.Min(p => p.X), maxX = pts.Max(p => p.X);
                double minY = pts.Min(p => p.Y), maxY = pts.Max(p => p.Y);
                double width = maxX - minX, height = maxY - minY;
                double longSide = Math.Max(width, height);
                double shortSide = Math.Max(0.01, Math.Min(width, height));
                double aspect = longSide / shortSide;
                double area = PolygonArea(pts);
                if (area < 8.0 || longSide < 3.0) continue;

                // Wide, elongated shapes are road-like. Broad compact shapes
                // become paved-site candidates; roofs and courtyards can still
                // resemble them, so neither class is auto-accepted.
                bool roadLike = area >= 8.0 && aspect >= 2.4 &&
                                shortSide >= 1.2 && shortSide <= 35.0 &&
                                longSide >= 5.0;
                bool pavedAreaLike = !roadLike && area >= 20.0 &&
                                     longSide >= 4.0 && shortSide >= 3.0 &&
                                     aspect <= 4.0;
                if (!roadLike && !pavedAreaLike) continue;

                string semantic = roadLike ? "ROAD" : "PAVED_AREA";
                string layer = roadLike ? "VISION_ROAD_CANDIDATES" : "VISION_PAVED_AREA_CANDIDATES";
                var candidate = new CadPolylineEntity
                {
                    LayerName = layer,
                    NetworkType = roadLike
                        ? "Кандидат дорожного покрытия — проверить"
                        : "Кандидат площадки с твёрдым покрытием — проверить",
                    Material = "ROAD_SURFACE_CANDIDATE",
                    BlockName = "ROAD_SURFACE_REVIEW_" + semantic,
                    FieldSemantics = $"SATELLITE|SEMANTIC_CANDIDATE|CLASS={semantic}|AREA_M2={area:F2}|ASPECT={aspect:F2}|SOURCE=STAGE2|REVIEW_REQUIRED=1",
                    WorkStatus = EngineeringWorkStatus.Existing,
                    IsVisible = true
                };
                foreach (var p in pts) candidate.Points.Add((p.X, p.Y));
                if (candidate.Points.Count >= 3)
                {
                    if (Distance(candidate.Points[0], candidate.Points[^1]) > 0.02)
                        candidate.Points.Add(candidate.Points[0]);
                    project.CadEntities.Add(candidate);
                    if (roadLike) roads++; else areas++;
                }
            }

            project.RebuildLayerStatesFromEntities();
            return new Result(roads, areas, sources.Count);
        }

        private static double PolygonArea(IReadOnlyList<(double X, double Y)> points)
        {
            double sum = 0;
            for (int i = 0; i < points.Count; i++)
            {
                var a = points[i];
                var b = points[(i + 1) % points.Count];
                sum += a.X * b.Y - b.X * a.Y;
            }
            return Math.Abs(sum) * 0.5;
        }

        private static double Distance((double X, double Y) a, (double X, double Y) b)
        {
            double dx = a.X - b.X, dy = a.Y - b.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }
    }
}