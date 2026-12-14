using ExpertNormCAD.Core;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Builds clean outer CAD boundaries from vegetation polygons.
    /// This is a post-processing operation: it does not classify pixels or run a satellite pass.
    /// </summary>
    public static class VegetationBoundaryEngine
    {
        public enum VegetationGroup
        {
            Grass,
            Trees,
            Shrubs,
            Uncertain
        }

        public sealed class Settings
        {
            /// <summary>Detached fragments below this area are noise and are discarded.</summary>
            public double MinimumDetachedAreaSquareMeters { get; set; } = 5.0;
            /// <summary>Large vegetation masses at/above this area are retained as one outer polygon.</summary>
            public double MainMassAreaSquareMeters { get; set; } = 50.0;
            /// <summary>Visible internal gaps at/above this area are retained as separate polygons.</summary>
            public double MinimumInternalFragmentAreaSquareMeters { get; set; } = 10.0;
            /// <summary>Maximum gap between major components of the same class that may be bridged by a straight connector.</summary>
            public double MaximumGapBridgeMeters { get; set; } = 10.0;
            /// <summary>Only bridge gaps between substantial masses; small isolated objects remain independent.</summary>
            public double MinimumBridgeMassAreaSquareMeters { get; set; } = 50.0;
            /// <summary>Width of the connector seam used to make the straight bridge topologically continuous.</summary>
            public double BridgeConnectorWidthMeters { get; set; } = 0.05;
            /// <summary>Douglas-Peucker tolerance in map units. Zero disables simplification.</summary>
            public double SimplificationToleranceMeters { get; set; } = 0.03;
        }

        public sealed record BuildResult(
            IReadOnlyList<CadPolylineEntity> Boundaries,
            int InputContours,
            int OutputContours,
            int RemovedSmallComponents,
            int RemovedInteriorRings,
            IReadOnlyDictionary<VegetationGroup, int> GroupCounts,
            string Message);

        private sealed record Ring(List<(double X, double Y)> Points, double Area);

        /// <summary>
        /// Unions contours within each semantic vegetation group only. Different groups never merge.
        /// Small isolated fragments are removed, while significant inner breaks remain separate locked polygons.
        /// </summary>
        public static BuildResult Build(IEnumerable<CadPolylineEntity> sourceContours, Settings? settings = null)
        {
            if (sourceContours == null) throw new ArgumentNullException(nameof(sourceContours));
            settings ??= new Settings();
            if (settings.MinimumDetachedAreaSquareMeters < 0) throw new ArgumentOutOfRangeException(nameof(settings.MinimumDetachedAreaSquareMeters));
            if (settings.MainMassAreaSquareMeters < 0) throw new ArgumentOutOfRangeException(nameof(settings.MainMassAreaSquareMeters));
            if (settings.MinimumInternalFragmentAreaSquareMeters < 0) throw new ArgumentOutOfRangeException(nameof(settings.MinimumInternalFragmentAreaSquareMeters));
            if (settings.MaximumGapBridgeMeters < 0) throw new ArgumentOutOfRangeException(nameof(settings.MaximumGapBridgeMeters));
            if (settings.MinimumBridgeMassAreaSquareMeters < 0) throw new ArgumentOutOfRangeException(nameof(settings.MinimumBridgeMassAreaSquareMeters));
            if (settings.BridgeConnectorWidthMeters <= 0) throw new ArgumentOutOfRangeException(nameof(settings.BridgeConnectorWidthMeters));
            if (settings.SimplificationToleranceMeters < 0) throw new ArgumentOutOfRangeException(nameof(settings.SimplificationToleranceMeters));

            var inputs = sourceContours
                .Where(e => e != null && e.Points.Count >= 3)
                .ToList();
            var output = new List<CadPolylineEntity>();
            var counts = new Dictionary<VegetationGroup, int>();
            int removedSmall = 0, removedInner = 0, retainedInternal = 0;

            if (inputs.Count == 0)
                return new BuildResult(output, 0, 0, 0, 0, counts, "Нет входных растительных контуров.");

            // Shift projected coordinates close to zero before converting to SKPoint (float).
            // This avoids losing centimetre-level precision in large national-grid coordinates.
            double originX = inputs.SelectMany(e => e.Points).Min(p => p.X);
            double originY = inputs.SelectMany(e => e.Points).Min(p => p.Y);

            foreach (VegetationGroup group in Enum.GetValues<VegetationGroup>())
            {
                var groupInputs = inputs.Where(e => DetectGroup(e) == group).ToList();
                if (groupInputs.Count == 0) continue;

                using var union = new SKPath();
                bool hasGeometry = false;
                foreach (var entity in groupInputs)
                {
                    var points = Normalize(entity.Points, originX, originY);
                    if (points.Count < 3 || Math.Abs(SignedArea(points)) <= 1e-8) continue;

                    using var polygon = new SKPath { FillType = SKPathFillType.Winding };
                    polygon.MoveTo((float)points[0].X, (float)points[0].Y);
                    for (int i = 1; i < points.Count; i++)
                        polygon.LineTo((float)points[i].X, (float)points[i].Y);
                    polygon.Close();

                    if (!hasGeometry)
                    {
                        union.AddPath(polygon);
                        hasGeometry = true;
                    }
                    else
                    {
                        using var merged = new SKPath();
                        if (!union.Op(polygon, SKPathOp.Union, merged))
                            throw new InvalidOperationException("Не удалось выполнить геометрическое объединение растительных контуров.");
                        union.Reset();
                        union.AddPath(merged);
                    }
                }

                if (!hasGeometry) continue;

                // Repair short breaks between substantial masses of the SAME semantic class.
                // A thin straight connector makes the union topologically continuous without
                // smoothing away the surrounding boundary or joining different vegetation classes.
                int bridgedGaps = BridgeMajorMassGaps(union, groupInputs, originX, originY, settings);
                var rings = ExtractRings(union, originX, originY);
                // Determine nesting depth. Even depths are vegetation islands; odd depths are
                // internal clearings/fragmentation. A significant internal break is kept as
                // its own closed CAD polygon; tiny gaps are filled by omitting their ring.
                var orderedRings = rings.OrderByDescending(r => r.Area).ToList();
                var depthByRing = new Dictionary<Ring, int>();
                foreach (var ring in orderedRings)
                {
                    int depth = orderedRings.Count(parent =>
                        parent.Area > ring.Area + 1e-8 && Contains(parent.Points, ring.Points[0]));
                    depthByRing[ring] = depth;
                }

                foreach (var ring in orderedRings)
                {
                    int depth = depthByRing[ring];
                    bool isInternalFragment = depth % 2 == 1;
                    if (isInternalFragment)
                    {
                        if (ring.Area < settings.MinimumInternalFragmentAreaSquareMeters)
                        {
                            removedInner++;
                            continue; // small internal holes are filled into the main mass
                        }
                        retainedInternal++;
                        AddBoundary(ring, group, true);
                        continue;
                    }

                    if (ring.Area < settings.MinimumDetachedAreaSquareMeters)
                    {
                        removedSmall++;
                        continue;
                    }

                    // A connected mass of 50 m² or more remains one outer polygon.
                    // Smaller independent patches are still retained when >= 5 m².
                    AddBoundary(ring, group, false);
                }

                void AddBoundary(Ring ring, VegetationGroup ringGroup, bool internalFragment)
                {
                    var simplified = settings.SimplificationToleranceMeters > 0
                        ? SimplifyClosed(ring.Points, settings.SimplificationToleranceMeters)
                        : ring.Points;
                    if (simplified.Count < 3) simplified = ring.Points;

                    var entity = new CadPolylineEntity
                    {
                        LayerName = internalFragment ? LayerForInternal(group) : LayerFor(group),
                        Material = internalFragment ? MaterialForInternal(group) : MaterialFor(group),
                        NetworkType = internalFragment
                            ? "Растительность / внутреннее дробление (отдельный полигон)"
                            : (ring.Area >= settings.MainMassAreaSquareMeters
                                ? "Растительность / основной массив >= 50 м²"
                                : "Растительность / отдельный массив 5–50 м²"),
                        BlockName = "VEGETATION_PROTECTED",
                        FieldSemantics = $"VEGETATION_LOCKED=1;GROUP={group};AREA_M2={ring.Area:F2};INTERNAL={(internalFragment ? 1 : 0)};MAIN_MASS={(ring.Area >= settings.MainMassAreaSquareMeters && !internalFragment ? 1 : 0)}",
                        IsVisible = true,
                        IsUserEdited = true
                    };
                    entity.Points.AddRange(simplified);
                    entity.Points.Add(simplified[0]);
                    output.Add(entity);
                    counts[group] = counts.TryGetValue(group, out int n) ? n + 1 : 1;
                }
            }

            string message = $"Границы зелени: входных контуров {inputs.Count}, итоговых {output.Count}; " +
                             $"прямых соединений крупных массивов с разрывом до {settings.MaximumGapBridgeMeters:0.##} м: " +
                             $"{(settings.MaximumGapBridgeMeters > 0 ? "выполнена проверка" : "отключено")}; " +
                             $"отдельные фрагменты меньше {settings.MinimumDetachedAreaSquareMeters:0.##} м² удалены: {removedSmall}; " +
                             $"внутренние разрывы от {settings.MinimumInternalFragmentAreaSquareMeters:0.##} м² сохранены отдельными полигонами: {retainedInternal}; " +
                             $"мелкие внутренние разрывы заполнены: {removedInner}. Массивы от {settings.MainMassAreaSquareMeters:0.##} м² формируются единым внешним полигоном.";
            return new BuildResult(output, inputs.Count, output.Count, removedSmall, removedInner, counts, message);
        }

        private static int BridgeMajorMassGaps(SKPath union, List<CadPolylineEntity> groupInputs,
            double originX, double originY, Settings settings)
        {
            if (settings.MaximumGapBridgeMeters <= 0 || groupInputs.Count < 2) return 0;

            var masses = groupInputs.Select(e => Normalize(e.Points, originX, originY))
                .Where(p => p.Count >= 3)
                .Select(p => new
                {
                    Points = p,
                    Area = Math.Abs(SignedArea(p)),
                    MinX = p.Min(v => v.X), MaxX = p.Max(v => v.X),
                    MinY = p.Min(v => v.Y), MaxY = p.Max(v => v.Y)
                })
                .Where(x => x.Area >= settings.MinimumBridgeMassAreaSquareMeters)
                .OrderBy(x => x.MinX).ToList();

            int bridged = 0;
            double maxGap = settings.MaximumGapBridgeMeters;
            for (int i = 0; i < masses.Count; i++)
            {
                var a = masses[i];
                for (int j = i + 1; j < masses.Count && masses[j].MinX <= a.MaxX + maxGap; j++)
                {
                    var b = masses[j];
                    if (b.MinY > a.MaxY + maxGap || b.MaxY < a.MinY - maxGap) continue;
                    if (a.MaxX < b.MinX && b.MinX - a.MaxX > maxGap) continue;
                    if (b.MaxX < a.MinX && a.MinX - b.MaxX > maxGap) continue;

                    var closest = FindClosestBoundaryPoints(a.Points, b.Points);
                    double dx = closest.B.X - closest.A.X, dy = closest.B.Y - closest.A.Y;
                    double distance = Math.Sqrt(dx * dx + dy * dy);
                    if (distance <= 1e-4 || distance > maxGap) continue;

                    double half = settings.BridgeConnectorWidthMeters * 0.5;
                    double nx = -dy / distance * half, ny = dx / distance * half;
                    using var connector = new SKPath { FillType = SKPathFillType.Winding };
                    connector.MoveTo((float)(closest.A.X + nx), (float)(closest.A.Y + ny));
                    connector.LineTo((float)(closest.B.X + nx), (float)(closest.B.Y + ny));
                    connector.LineTo((float)(closest.B.X - nx), (float)(closest.B.Y - ny));
                    connector.LineTo((float)(closest.A.X - nx), (float)(closest.A.Y - ny));
                    connector.Close();

                    using var merged = new SKPath();
                    if (union.Op(connector, SKPathOp.Union, merged))
                    {
                        union.Reset();
                        union.AddPath(merged);
                        bridged++;
                    }
                }
            }
            return bridged;
        }

        private static ((double X, double Y) A, (double X, double Y) B) FindClosestBoundaryPoints(
            List<(double X, double Y)> a, List<(double X, double Y)> b)
        {
            double best = double.PositiveInfinity;
            (double X, double Y) bestA = default, bestB = default;
            for (int i = 0; i < a.Count; i++)
            {
                var p = a[i];
                for (int j = 0; j < b.Count; j++)
                {
                    var q = ClosestPointOnSegment(p, b[j], b[(j + 1) % b.Count]);
                    Update(p, q);
                    var r = ClosestPointOnSegment(b[j], a[i], a[(i + 1) % a.Count]);
                    Update(r, b[j]);
                }
            }
            return (bestA, bestB);

            void Update((double X, double Y) p, (double X, double Y) q)
            {
                double dx = q.X - p.X, dy = q.Y - p.Y;
                double d = dx * dx + dy * dy;
                if (d < best) { best = d; bestA = p; bestB = q; }
            }
        }

        private static (double X, double Y) ClosestPointOnSegment(
            (double X, double Y) p, (double X, double Y) a, (double X, double Y) b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double length2 = dx * dx + dy * dy;
            if (length2 <= 1e-16) return a;
            double t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / length2, 0.0, 1.0);
            return (a.X + t * dx, a.Y + t * dy);
        }

        /// <summary>Marks a generated vegetation polygon as protected from later vectorization/classification.</summary>
        public static bool IsProtectedVegetation(CadPolylineEntity? entity) =>
            entity != null &&
            (string.Equals(entity.BlockName, "VEGETATION_PROTECTED", StringComparison.OrdinalIgnoreCase) ||
             (entity.FieldSemantics ?? string.Empty).Contains("VEGETATION_LOCKED=1", StringComparison.OrdinalIgnoreCase));

        /// <summary>Tests whether a map coordinate lies inside any protected vegetation polygon.</summary>
        public static bool IsInsideProtectedVegetation(IEnumerable<CadPolylineEntity> entities, double x, double y)
        {
            if (entities == null) return false;
            foreach (var entity in entities)
            {
                if (!IsProtectedVegetation(entity) || entity.Points.Count < 3) continue;
                var polygon = entity.Points.Select(p => (X: p.X, Y: p.Y)).ToList();
                if (Contains(polygon, (x, y))) return true;
            }
            return false;
        }

        private static VegetationGroup DetectGroup(CadPolylineEntity entity)
        {
            string tag = (entity.Material + " " + entity.LayerName + " " + entity.NetworkType + " " + entity.BlockName).ToLowerInvariant();
            if (ContainsAny(tag, "трава", "газон", "grass", "lawn")) return VegetationGroup.Grass;
            if (ContainsAny(tag, "дерев", "крон", "tree", "wood")) return VegetationGroup.Trees;
            if (ContainsAny(tag, "кустар", "shrub", "bush")) return VegetationGroup.Shrubs;
            return VegetationGroup.Uncertain;
        }

        private static bool ContainsAny(string value, params string[] terms) =>
            terms.Any(term => value.Contains(term, StringComparison.OrdinalIgnoreCase));

        private static string LayerFor(VegetationGroup group) => group switch
        {
            VegetationGroup.Grass => "Спутник_Зелень_Трава",
            VegetationGroup.Trees => "Спутник_Зелень_Деревья",
            VegetationGroup.Shrubs => "Спутник_Зелень_Кустарник",
            _ => "Спутник_Зелень_Неопределённая"
        };

        private static string MaterialFor(VegetationGroup group) => group switch
        {
            VegetationGroup.Grass => "ЗЕЛ_ТРАВА",
            VegetationGroup.Trees => "ЗЕЛ_ДЕРЕВЬЯ",
            VegetationGroup.Shrubs => "ЗЕЛ_КУСТАРНИК",
            _ => "ЗЕЛ_НЕОПР"
        };

        private static string LayerForInternal(VegetationGroup group) => LayerFor(group) + "_ВнутреннееДробление";
        private static string MaterialForInternal(VegetationGroup group) => MaterialFor(group) + "_ВНУТР";

        private static List<(double X, double Y)> Normalize(IEnumerable<(double X, double Y)> source, double ox, double oy)
        {
            var points = source.Where(p => double.IsFinite(p.X) && double.IsFinite(p.Y))
                .Select(p => (X: p.X - ox, Y: p.Y - oy)).ToList();
            if (points.Count > 1 && DistanceSquared(points[0], points[^1]) < 1e-12) points.RemoveAt(points.Count - 1);
            return points;
        }

        private static List<Ring> ExtractRings(SKPath path, double ox, double oy)
        {
            var result = new List<Ring>();
            using var iterator = path.CreateIterator(false);
            var buffer = new SKPoint[4];
            var current = new List<(double X, double Y)>();
            SKPathVerb verb;
            while ((verb = iterator.Next(buffer)) != SKPathVerb.Done)
            {
                if (verb == SKPathVerb.Move)
                {
                    AddRing();
                    current.Add((buffer[0].X + ox, buffer[0].Y + oy));
                }
                else if (verb == SKPathVerb.Line)
                {
                    current.Add((buffer[1].X + ox, buffer[1].Y + oy));
                }
                else if (verb == SKPathVerb.Close)
                {
                    AddRing();
                }
            }
            AddRing();
            return result;

            void AddRing()
            {
                if (current.Count >= 3)
                {
                    if (DistanceSquared(current[0], current[^1]) < 1e-10) current.RemoveAt(current.Count - 1);
                    double area = Math.Abs(SignedArea(current));
                    if (area > 1e-8) result.Add(new Ring(current, area));
                }
                current = new List<(double X, double Y)>();
            }
        }

        private static List<(double X, double Y)> SimplifyClosed(List<(double X, double Y)> points, double tolerance)
        {
            if (points.Count <= 4) return new List<(double X, double Y)>(points);
            var open = new List<(double X, double Y)>(points) { points[0] };
            var simplified = SimplifyOpen(open, tolerance);
            if (simplified.Count > 1 && DistanceSquared(simplified[0], simplified[^1]) < 1e-10)
                simplified.RemoveAt(simplified.Count - 1);
            return simplified.Count >= 3 ? simplified : new List<(double X, double Y)>(points);
        }

        private static List<(double X, double Y)> SimplifyOpen(List<(double X, double Y)> points, double tolerance)
        {
            var keep = new bool[points.Count];
            keep[0] = keep[^1] = true;
            var stack = new Stack<(int Start, int End)>();
            stack.Push((0, points.Count - 1));
            double tol2 = tolerance * tolerance;
            while (stack.Count > 0)
            {
                var (start, end) = stack.Pop();
                double max = tol2;
                int index = -1;
                for (int i = start + 1; i < end; i++)
                {
                    double d = DistanceToSegmentSquared(points[i], points[start], points[end]);
                    if (d > max) { max = d; index = i; }
                }
                if (index >= 0)
                {
                    keep[index] = true;
                    stack.Push((start, index));
                    stack.Push((index, end));
                }
            }
            return points.Where((_, i) => keep[i]).ToList();
        }

        private static bool Contains(List<(double X, double Y)> polygon, (double X, double Y) point)
        {
            bool inside = false;
            for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
            {
                var a = polygon[i]; var b = polygon[j];
                if ((a.Y > point.Y) != (b.Y > point.Y) &&
                    point.X < (b.X - a.X) * (point.Y - a.Y) / (b.Y - a.Y) + a.X)
                    inside = !inside;
            }
            return inside;
        }

        private static double SignedArea(IReadOnlyList<(double X, double Y)> points)
        {
            double sum = 0;
            for (int i = 0; i < points.Count; i++)
            {
                var a = points[i]; var b = points[(i + 1) % points.Count];
                sum += a.X * b.Y - b.X * a.Y;
            }
            return sum * 0.5;
        }

        private static double DistanceSquared((double X, double Y) a, (double X, double Y) b)
        {
            double dx = a.X - b.X, dy = a.Y - b.Y;
            return dx * dx + dy * dy;
        }

        private static double DistanceToSegmentSquared((double X, double Y) p, (double X, double Y) a, (double X, double Y) b)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double length = dx * dx + dy * dy;
            if (length < 1e-16) return DistanceSquared(p, a);
            double t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / length, 0, 1);
            return DistanceSquared(p, (a.X + t * dx, a.Y + t * dy));
        }
    }
}
