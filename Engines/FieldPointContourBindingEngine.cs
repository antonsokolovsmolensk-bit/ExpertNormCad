using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Binds an accepted raster polygon to measured field points. The field-point code,
    /// not the raster colour or a guessed object class, determines the resulting CAD type.
    /// </summary>
    public sealed class FieldPointContourBinding
    {
        public FieldCodeInterpretation Type { get; init; } = new();
        public IReadOnlyList<Point2D> Coordinates { get; init; } = Array.Empty<Point2D>();
        public IReadOnlyList<double> ElevationsZ { get; init; } = Array.Empty<double>();
        public IReadOnlyList<FieldSurveyPoint> AnchorPoints { get; init; } = Array.Empty<FieldSurveyPoint>();
        public int NearbyPointCount { get; init; }
        public int SnappedVertices { get; init; }
        public bool AllMeasured { get; init; }
    }

    public static class FieldPointContourBindingEngine
    {
        /// <summary>
        /// Finds distinct survey points nearest to raster vertices, votes on their field code,
        /// and snaps only to points carrying the winning code. Ambiguous or non-area codes
        /// are rejected so a line/point code cannot accidentally become a filled polygon.
        /// </summary>
        public static bool TryBind(
            IReadOnlyList<Point2D> rasterContour,
            IReadOnlyList<FieldSurveyPoint> surveyPoints,
            UnifiedProjectModel project,
            out FieldPointContourBinding binding,
            double corridorMeters = 2.5,
            double snapRadiusMeters = 2.0)
        {
            binding = new FieldPointContourBinding();
            if (rasterContour == null || rasterContour.Count < 3 ||
                surveyPoints == null || surveyPoints.Count < 2 ||
                corridorMeters <= 0 || snapRadiusMeters <= 0)
                return false;

            var closedRaster = SmartGeometryEngine.EnsureClosed(rasterContour);
            if (closedRaster.Count < 4) return false;

            var nearby = surveyPoints
                .Where(p => SmartGeometryEngine.DistanceToPolyline(
                    new Point2D(p.X, p.Y), closedRaster) <= corridorMeters)
                .ToList();
            if (nearby.Count < 2) return false;

            var openRing = closedRaster.Take(closedRaster.Count - 1).ToList();
            var used = new HashSet<int>();
            var anchors = new List<(FieldSurveyPoint Point, FieldCodeInterpretation Info)>();

            foreach (var vertex in openRing)
            {
                var nearest = nearby
                    .Where(p => !used.Contains(p.Number))
                    .Select(p => (Point: p, Distance: SmartGeometryEngine.Distance(
                        vertex, new Point2D(p.X, p.Y))))
                    .Where(x => x.Distance <= snapRadiusMeters)
                    .OrderBy(x => x.Distance)
                    .FirstOrDefault();

                if (nearest.Point == null) continue;
                used.Add(nearest.Point.Number);
                var baseInfo = FieldCodeDictionaryEngine.ClassifyCode(nearest.Point.RawCode);
                var info = FieldCodeDictionaryEngine.RefineWithSpatialContext(
                    nearest.Point, baseInfo, surveyPoints, project);
                anchors.Add((nearest.Point, info));
            }

            if (anchors.Count < 2) return false;

            var votes = anchors
                .GroupBy(x => (x.Info.NormalizedCode, x.Info.LayerName, x.Info.NetworkType,
                               x.Info.Behavior, x.Info.IsEngineeringNetwork))
                .OrderByDescending(g => g.Count())
                .ToList();

            var winner = votes[0];
            // Ties are ambiguous; never select a type arbitrarily.
            if (votes.Count > 1 && votes[1].Count() == winner.Count()) return false;
            if (winner.Count() < 2 || winner.Count() * 2 <= anchors.Count) return false;

            // Keep semantics such as a TP number without splitting identical type votes.
            string semantics = winner.GroupBy(x => x.Info.ExtractedSemantics ?? string.Empty)
                .OrderByDescending(g => g.Count()).First().Key;
            var firstInfo = winner.First().Info;
            var type = new FieldCodeInterpretation
            {
                NormalizedCode = firstInfo.NormalizedCode,
                LayerName = firstInfo.LayerName,
                NetworkType = firstInfo.NetworkType,
                Behavior = firstInfo.Behavior,
                IsEngineeringNetwork = firstInfo.IsEngineeringNetwork,
                ExtractedSemantics = semantics
            };
            if (type.Behavior != FieldFeatureBehavior.ClosedPolygonFeature &&
                type.Behavior != FieldFeatureBehavior.CoverageSurface)
                return false;

            var anchorPoints = winner.Select(x => x.Point).ToList();
            var sameCodePoints = nearby
                .Where(p =>
                {
                    var baseInfo = FieldCodeDictionaryEngine.ClassifyCode(p.RawCode);
                    var info = FieldCodeDictionaryEngine.RefineWithSpatialContext(
                        p, baseInfo, surveyPoints, project);
                    return info.NormalizedCode == type.NormalizedCode &&
                           info.LayerName == type.LayerName &&
                           info.Behavior == type.Behavior;
                })
                .ToList();

            foreach (var anchor in anchorPoints)
                if (!sameCodePoints.Any(p => p.Number == anchor.Number))
                    sameCodePoints.Add(anchor);

            var snappedResult = SmartGeometryEngine.SnapRasterContourToBuildingPickets(
                openRing,
                sameCodePoints.Select(p => new Point2D(p.X, p.Y)).ToList(),
                corridorMeters,
                snapRadiusMeters);

            // Do not create a CAD surface if even one vertex lacks a measured field-point anchor.
            // A synthetic Z=0 would silently invent survey data.
            if (!snappedResult.AllMeasured) return false;

            var coordinates = SmartGeometryEngine.EnsureClosed(snappedResult.Poly);
            if (coordinates.Count < 4) return false;

            try
            {
                coordinates = SmartGeometryEngine.UntangleSimplePolygon(coordinates);
            }
            catch
            {
                // Keep the accepted raster geometry if topology repair cannot be completed.
                coordinates = SmartGeometryEngine.EnsureClosed(snappedResult.Poly);
            }

            if (coordinates.Count < 4) return false;

            var zValues = new List<double>(coordinates.Count);
            foreach (var vertex in coordinates)
            {
                var nearest = sameCodePoints
                    .Select(p => (Point: p, Distance: SmartGeometryEngine.Distance(
                        vertex, new Point2D(p.X, p.Y))))
                    .OrderBy(x => x.Distance)
                    .FirstOrDefault();

                if (nearest.Point == null || nearest.Distance > snapRadiusMeters ||
                    !double.IsFinite(nearest.Point.Z))
                    return false;
                zValues.Add(nearest.Point.Z);
            }

            binding = new FieldPointContourBinding
            {
                Type = type,
                Coordinates = coordinates,
                ElevationsZ = zValues,
                AnchorPoints = anchorPoints,
                NearbyPointCount = nearby.Count,
                SnappedVertices = snappedResult.SnappedCount,
                AllMeasured = snappedResult.AllMeasured
            };
            return true;
        }
    }
}
