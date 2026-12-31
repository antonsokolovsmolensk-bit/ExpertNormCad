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
            /// <summary>Area below which a detached fragment is routed to review, not silently deleted.</summary>
            public double MinimumDetachedAreaSquareMeters { get; set; } = 5.0;
            /// <summary>Keep sub-threshold detached vegetation as reversible review candidates.</summary>
            public bool PreserveSmallDetachedAsReview { get; set; } = true;
            /// <summary>Large vegetation masses at/above this area are retained as one outer polygon.</summary>
            public double MainMassAreaSquareMeters { get; set; } = 50.0;
            /// <summary>Visible internal gaps at/above this area are retained as separate polygons.</summary>
            public double MinimumInternalFragmentAreaSquareMeters { get; set; } = 10.0;
            /// <summary>Maximum chord length for replacing a short inward boundary notch with a straight segment.</summary>
            public double MaximumBoundaryRepairMeters { get; set; } = 10.0;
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
            if (settings.MaximumBoundaryRepairMeters < 0) throw new ArgumentOutOfRangeException(nameof(settings.MaximumBoundaryRepairMeters));
            if (settings.SimplificationToleranceMeters < 0) throw new ArgumentOutOfRangeException(nameof(settings.SimplificationToleranceMeters));

            var inputs = sourceContours
                .Where(e => e != null && e.Points.Count >= 3)
                .ToList();
            var output = new List<CadPolylineEntity>();
            var counts = new Dictionary<VegetationGroup, int>();
            int removedSmall = 0, retainedSmallForReview = 0, removedInner = 0, retainedInternal = 0, totalRepairedNotches = 0;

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

                // Merge touching/overlapping vegetation fragments across satellite shade clusters.
                // Keep the source cluster IDs as metadata so the shade analysis is not lost.
                // Stage IV remains a separate source family to avoid silently mixing two
                // independently generated candidate sets.
                foreach (var sourceFamily in groupInputs.GroupBy(GetSourceFamilyKey))
                {
                var clusterInputs = sourceFamily.ToList();
                string sourceClusterIds = string.Join(",", clusterInputs
                    .SelectMany(GetColorClusterIds)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(value => value, StringComparer.Ordinal));
                using var union = new SKPath();
                bool hasGeometry = false;
                foreach (var entity in clusterInputs)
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

                var rings = ExtractRings(union, originX, originY);
                // Replace only short inward dents in a boundary by the straight chord between
                // the stable points before and after the defect. Do not join separate masses.
                totalRepairedNotches += RepairShortBoundaryNotches(rings, settings.MaximumBoundaryRepairMeters);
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
                        if (settings.PreserveSmallDetachedAsReview)
                        {
                            AddBoundary(ring, group, false, reviewOnly: true);
                            retainedSmallForReview++;
                        }
                        else
                        {
                            removedSmall++;
                        }
                        continue;
                    }

                    // A connected mass of 50 m² or more remains one outer polygon.
                    // Smaller independent patches are still retained when >= 5 m².
                    AddBoundary(ring, group, false);
                }

                void AddBoundary(Ring ring, VegetationGroup ringGroup, bool internalFragment, bool reviewOnly = false)
                {
                    var simplified = settings.SimplificationToleranceMeters > 0
                        ? SimplifyClosed(ring.Points, settings.SimplificationToleranceMeters)
                        : ring.Points;
                    if (simplified.Count < 3) simplified = ring.Points;

                    var entity = new CadPolylineEntity
                    {
                        LayerName = reviewOnly ? LayerForSmallReview(group) :
                            (internalFragment ? LayerForInternal(group) : LayerFor(group)),
                        Material = reviewOnly ? "ЗЕЛ_ПРОВЕРКА_МЕЛКИХ" :
                            (internalFragment ? MaterialForInternal(group) : MaterialFor(group)),
                        NetworkType = reviewOnly
                            ? "Растительность / малый самостоятельный фрагмент — проверить"
                            : internalFragment
                                ? "Растительность / внутреннее дробление (отдельный полигон)"
                                : (ring.Area >= settings.MainMassAreaSquareMeters
                                    ? "Растительность / основной массив"
                                    : "Растительность / отдельный массив"),
                        BlockName = reviewOnly ? "VEGETATION_REVIEW" : "VEGETATION_PROTECTED",
                        FieldSemantics = $"VEGETATION_LOCKED={(reviewOnly ? 0 : 1)};VEGETATION_REVIEW={(reviewOnly ? 1 : 0)};GROUP={group};SOURCE_FAMILY={sourceFamily.Key};SOURCE_CLUSTERS={sourceClusterIds};AREA_M2={ring.Area:F2};INTERNAL={(internalFragment ? 1 : 0)};MAIN_MASS={(ring.Area >= settings.MainMassAreaSquareMeters && !internalFragment ? 1 : 0)};REVIEW_REASON={(reviewOnly ? "BELOW_AREA_THRESHOLD_NOT_PROVEN_NOISE" : "NONE")}",
                        IsVisible = true,
                        IsUserEdited = true
                    };
                    entity.Points.AddRange(simplified);
                    entity.Points.Add(simplified[0]);
                    output.Add(entity);
                    counts[group] = counts.TryGetValue(group, out int n) ? n + 1 : 1;
                }
                }
            }

            string message = $"Границы зелени: входных контуров {inputs.Count}, итоговых {output.Count}; " +
                             $"коротких вогнутых дефектов границы, заменённых прямой до {settings.MaximumBoundaryRepairMeters:0.##} м: {totalRepairedNotches}; " +
                             $"малые отдельные фрагменты меньше {settings.MinimumDetachedAreaSquareMeters:0.##} м² сохранены в слое «Спутник_Зелень_ПроверкаМелких»: {retainedSmallForReview}; " +
                             $"малые фрагменты, удалённые только при отключённом режиме сохранения: {removedSmall}; " +
                             $"внутренние разрывы от {settings.MinimumInternalFragmentAreaSquareMeters:0.##} м² сохранены отдельными полигонами: {retainedInternal}; " +
                             $"мелкие внутренние разрывы заполнены: {removedInner}. Массивы от {settings.MainMassAreaSquareMeters:0.##} м² формируются единым внешним полигоном.";
            return new BuildResult(output, inputs.Count, output.Count, removedSmall, removedInner, counts, message);
        }

        private static int RepairShortBoundaryNotches(List<Ring> rings, double maximumChordMeters)
        {
            if (maximumChordMeters <= 0) return 0;
            int repaired = 0;

            foreach (var ring in rings)
            {
                var points = ring.Points;
                bool changed = true;
                int safety = 0;
                while (changed && points.Count >= 4 && safety++ < 1000)
                {
                    changed = false;
                    int count = points.Count;
                    double orientation = Math.Sign(SignedArea(points));
                    if (orientation == 0) break;

                    for (int i = 0; i < count && !changed; i++)
                    {
                        double arcLength = 0;
                        for (int step = 1; step < count; step++)
                        {
                            int previous = (i + step - 1) % count;
                            int j = (i + step) % count;
                            arcLength += Math.Sqrt(DistanceSquared(points[previous], points[j]));
                            if (arcLength > maximumChordMeters * 2.0) break;
                            if (step < 2) continue;

                            double chord = Math.Sqrt(DistanceSquared(points[i], points[j]));
                            if (chord <= 0.05 || chord > maximumChordMeters || arcLength <= chord * 1.25)
                                continue;

                            double maxDeviation = 0;
                            bool oneConcaveSide = true;
                            double sideSign = 0;
                            for (int k = 1; k < step; k++)
                            {
                                var p = points[(i + k) % count];
                                double cross = (points[j].X - points[i].X) * (p.Y - points[i].Y) -
                                               (points[j].Y - points[i].Y) * (p.X - points[i].X);
                                if (Math.Abs(cross) > 1e-8)
                                {
                                    double sign = Math.Sign(cross);
                                    if (sideSign == 0) sideSign = sign;
                                    else if (sign != sideSign) oneConcaveSide = false;
                                }
                                maxDeviation = Math.Max(maxDeviation,
                                    Math.Sqrt(DistanceToSegmentSquared(p, points[i], points[j])));
                            }

                            // For a consistently oriented ring, a true inward notch has its
                            // boundary arc on the polygon-interior side of the chord while the
                            // chord midpoint itself lies outside the filled polygon.
                            if (!oneConcaveSide || sideSign != orientation ||
                                maxDeviation > maximumChordMeters ||
                                Contains(points, ((points[i].X + points[j].X) * 0.5,
                                                  (points[i].Y + points[j].Y) * 0.5)))
                                continue;

                            var remaining = new List<(double X, double Y)>();
                            int cursor = j;
                            while (true)
                            {
                                remaining.Add(points[cursor]);
                                if (cursor == i) break;
                                cursor = (cursor + 1) % count;
                            }
                            if (remaining.Count < 3) continue;
                            points.Clear();
                            points.AddRange(remaining);
                            repaired++;
                            changed = true;
                            break;
                        }
                    }
                }
            }
            return repaired;
        }

        /// <summary>Marks a generated vegetation polygon as protected from later vectorization/classification.</summary>
        public static bool IsProtectedVegetation(CadPolylineEntity? entity) =>
            entity != null &&
            (string.Equals(entity.BlockName, "VEGETATION_PROTECTED", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(entity.BlockName, "VEGETATION_REVIEW", StringComparison.OrdinalIgnoreCase) ||
             (entity.FieldSemantics ?? string.Empty).Contains("VEGETATION_LOCKED=1", StringComparison.OrdinalIgnoreCase) ||
             (entity.FieldSemantics ?? string.Empty).Contains("VEGETATION_REVIEW=1", StringComparison.OrdinalIgnoreCase));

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

        private static string GetSourceFamilyKey(CadPolylineEntity entity)
        {
            string semantics = entity.FieldSemantics ?? string.Empty;
            foreach (string part in semantics.Split(new[] { '|', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.StartsWith("PASS=", StringComparison.OrdinalIgnoreCase))
                    return part;
            }

            if (string.Equals(entity.Material, "RASTER_STAGE4_VEGETATION_CANDIDATE", StringComparison.Ordinal) ||
                string.Equals(entity.Material, "RASTER_STAGE4_VEGETATION_ACCEPTED", StringComparison.Ordinal))
                return "STAGE4_VEGETATION";

            return "OTHER_VEGETATION_SOURCE";
        }

        private static IEnumerable<string> GetColorClusterIds(CadPolylineEntity entity)
        {
            string semantics = entity.FieldSemantics ?? string.Empty;
            foreach (string part in semantics.Split(new[] { '|', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.StartsWith("CLUSTER=", StringComparison.OrdinalIgnoreCase))
                {
                    yield return part.Substring("CLUSTER=".Length);
                    yield break;
                }
            }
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
        private static string LayerForSmallReview(VegetationGroup group) => "Спутник_Зелень_ПроверкаМелких";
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
