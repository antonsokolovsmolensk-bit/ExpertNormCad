using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Explainable, non-destructive first-stage classifier for satellite-derived polygons.
    /// Scores are evidence, not trained probabilities. Ambiguous objects are sent to review.
    /// </summary>
    public static class RasterObjectClassificationEngine
    {
        public enum ObjectClass
        {
            Vegetation,
            BuildingRoof,
            Road,
            Pavement,
            VehicleCandidate,
            NoiseCandidate,
            Other,
            NeedsReview
        }

        public sealed class ObjectFeatures
        {
            public double AreaSquareMeters { get; init; }
            public double PerimeterMeters { get; init; }
            public double AspectRatio { get; init; } = 1.0;
            public double Rectangularity { get; init; }
            public double Solidity { get; init; }
            public double GreenIndex { get; init; }
            public double TextureStdDev { get; init; }
            public double MeanRed { get; init; }
            public double MeanGreen { get; init; }
            public double MeanBlue { get; init; }
            public double? HeightAboveGroundMeters { get; init; }
            public bool IsOnRoad { get; init; }
            public bool IsNearRoad { get; init; }
            public bool IsNearBuilding { get; init; }
            public bool IntersectsBuilding { get; init; }
            public bool IsInsidePavement { get; init; }
            public bool HasReliableHeight { get; init; }
        }

        public sealed record ScoreContribution(string Feature, double Value, string Explanation);

        public sealed record ClassificationResult(
            ObjectClass Class,
            double Confidence,
            double RunnerUpScore,
            IReadOnlyDictionary<ObjectClass, double> Scores,
            IReadOnlyList<ScoreContribution> Evidence,
            bool RequiresReview,
            string Summary);

        public sealed class ClassificationSettings
        {
            public double MinimumConfidence { get; set; } = 0.62;
            public double MinimumScoreMargin { get; set; } = 9.0;
            public double VehicleMinAreaM2 { get; set; } = 3.0;
            public double VehicleMaxAreaM2 { get; set; } = 60.0;
            public double NoiseMaxAreaM2 { get; set; } = 0.45;
        }

        public sealed record ClassifiedObject(CadPolylineEntity Source, ObjectFeatures Features, ClassificationResult Result);

        /// <summary>
        /// Scores every candidate independently. No object is deleted or modified.
        /// The feature provider can be fed by image texture, geometry and optional DSM-DTM data.
        /// </summary>
        public static IReadOnlyList<ClassifiedObject> Classify(
            IEnumerable<CadPolylineEntity> sourceContours,
            Func<CadPolylineEntity, ObjectFeatures?>? featureProvider = null,
            ClassificationSettings? settings = null)
        {
            if (sourceContours == null) throw new ArgumentNullException(nameof(sourceContours));
            settings ??= new ClassificationSettings();

            var output = new List<ClassifiedObject>();
            foreach (var contour in sourceContours)
            {
                if (contour == null || contour.Points.Count < 3 ||
                    VegetationBoundaryEngine.IsProtectedVegetation(contour) ||
                    string.Equals(contour.BlockName, "RASTER_SOURCE_ARCHIVE", StringComparison.Ordinal) ||
                    string.Equals(contour.BlockName, "RASTER_ACCEPTED", StringComparison.Ordinal) ||
                    string.Equals(contour.Material, "RASTER_SEMANTIC_CANDIDATE", StringComparison.Ordinal) ||
                    (contour.FieldSemantics ?? string.Empty).Contains("SEMANTIC_CANDIDATE", StringComparison.Ordinal))
                    continue;
                var features = featureProvider?.Invoke(contour) ?? BuildGeometryFeatures(contour);
                output.Add(new ClassifiedObject(contour, features, Score(features, settings)));
            }
            return output;
        }


        /// <summary>
        /// Extracts scale-aware geometric features directly from a CAD polygon.
        /// Spectral, texture, neighbourhood and elevation evidence can be layered on top later.
        /// </summary>
        public static ObjectFeatures BuildGeometryFeatures(CadPolylineEntity contour)
        {
            if (contour == null) throw new ArgumentNullException(nameof(contour));
            var points = contour.Points
                .Where(p => double.IsFinite(p.X) && double.IsFinite(p.Y))
                .Select(p => (X: p.X, Y: p.Y))
                .ToList();
            if (points.Count > 1 && points[0] == points[^1]) points.RemoveAt(points.Count - 1);
            if (points.Count < 3) return new ObjectFeatures();

            double area = Math.Abs(SignedArea(points));
            double perimeter = 0;
            for (int i = 0; i < points.Count; i++)
            {
                var a = points[i];
                var b = points[(i + 1) % points.Count];
                perimeter += Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
            }

            double minX = points.Min(p => p.X), maxX = points.Max(p => p.X);
            double minY = points.Min(p => p.Y), maxY = points.Max(p => p.Y);
            double width = maxX - minX, height = maxY - minY;
            double shortSide = Math.Min(width, height);
            double longSide = Math.Max(width, height);
            double boxArea = width * height;
            double hullArea = Math.Abs(SignedArea(ConvexHull(points)));
            return new ObjectFeatures
            {
                AreaSquareMeters = area,
                PerimeterMeters = perimeter,
                AspectRatio = shortSide > 1e-9 ? longSide / shortSide : Math.Max(1, longSide / 1e-9),
                Rectangularity = boxArea > 1e-9 ? Math.Clamp(area / boxArea, 0, 1) : 0,
                Solidity = hullArea > 1e-9 ? Math.Clamp(area / hullArea, 0, 1) : 0
            };
        }

        private static double SignedArea(IReadOnlyList<(double X, double Y)> points)
        {
            if (points.Count < 3) return 0;
            double sum = 0;
            for (int i = 0; i < points.Count; i++)
            {
                var a = points[i];
                var b = points[(i + 1) % points.Count];
                sum += a.X * b.Y - b.X * a.Y;
            }
            return sum * 0.5;
        }

        private static IReadOnlyList<(double X, double Y)> ConvexHull(List<(double X, double Y)> points)
        {
            var sorted = points.Distinct().OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
            if (sorted.Count <= 2) return sorted;
            static double Cross((double X, double Y) o, (double X, double Y) a, (double X, double Y) b) =>
                (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

            var lower = new List<(double X, double Y)>();
            foreach (var p in sorted)
            {
                while (lower.Count >= 2 && Cross(lower[^2], lower[^1], p) <= 0) lower.RemoveAt(lower.Count - 1);
                lower.Add(p);
            }
            var upper = new List<(double X, double Y)>();
            for (int i = sorted.Count - 1; i >= 0; i--)
            {
                var p = sorted[i];
                while (upper.Count >= 2 && Cross(upper[^2], upper[^1], p) <= 0) upper.RemoveAt(upper.Count - 1);
                upper.Add(p);
            }
            lower.RemoveAt(lower.Count - 1);
            upper.RemoveAt(upper.Count - 1);
            lower.AddRange(upper);
            return lower;
        }

        public static ClassificationResult Score(ObjectFeatures f, ClassificationSettings? settings = null)
        {
            if (f == null) throw new ArgumentNullException(nameof(f));
            settings ??= new ClassificationSettings();

            var scores = Enum.GetValues<ObjectClass>()
                .Where(c => c != ObjectClass.NeedsReview)
                .ToDictionary(c => c, _ => 0.0);
            var evidence = new List<ScoreContribution>();

            void Add(ObjectClass cls, double value, string feature, string explanation)
            {
                scores[cls] = Math.Clamp(scores[cls] + value, 0, 100);
                if (Math.Abs(value) >= 1.0)
                    evidence.Add(new ScoreContribution(feature, value, explanation));
            }

            double area = Math.Max(0, f.AreaSquareMeters);
            double aspect = Math.Max(1, f.AspectRatio);
            double rectangularity = Math.Clamp(f.Rectangularity, 0, 1);
            double solidity = Math.Clamp(f.Solidity, 0, 1);
            double green = Math.Clamp(f.GreenIndex, -1, 1);
            double texture = Math.Max(0, f.TextureStdDev);

            // Vegetation: green response, texture and (when available) positive height.
            Add(ObjectClass.Vegetation, green > 0 ? green * 55 : green * 20,
                "GreenIndex", "Спектральный признак зелени.");
            Add(ObjectClass.Vegetation, Math.Min(18, texture * 22),
                "Texture", "Неоднородная текстура поддерживает гипотезу растительности.");
            if (f.HeightAboveGroundMeters is double vegHeight && f.HasReliableHeight)
                Add(ObjectClass.Vegetation, vegHeight >= 1.2 ? 18 : vegHeight >= 0.5 ? 8 : -8,
                    "Height", "Высота над землёй по DSM-DTM.");

            // Roofs: compact, solid and often rectangular. No hard minimum area:
            // small garages and canopies must remain eligible.
            Add(ObjectClass.BuildingRoof, rectangularity * 34,
                "Rectangularity", "Прямоугольность контура.");
            Add(ObjectClass.BuildingRoof, solidity * 24,
                "Solidity", "Заполненность и цельность полигона.");
            Add(ObjectClass.BuildingRoof, aspect <= 2.8 ? 12 : aspect <= 5.0 ? 5 : -8,
                "AspectRatio", "Соотношение сторон.");
            if (f.IsNearBuilding) Add(ObjectClass.BuildingRoof, 12, "Neighbourhood", "Рядом есть здание.");
            if (f.IntersectsBuilding) Add(ObjectClass.BuildingRoof, -18, "Intersection", "Пересечение с известным зданием требует осторожности.");
            if (green > 0.22) Add(ObjectClass.BuildingRoof, -12, "GreenIndex", "Сильный зелёный отклик снижает вероятность крыши.");

            // Road and pavement: context is deliberately stronger than shape alone.
            if (f.IsOnRoad) Add(ObjectClass.Road, 38, "RoadContext", "Объект расположен на дорожной сети.");
            if (f.IsNearRoad) Add(ObjectClass.Road, 12, "RoadContext", "Объект расположен рядом с дорогой.");
            Add(ObjectClass.Road, aspect >= 3.0 ? 18 : aspect >= 1.8 ? 8 : 0,
                "Elongation", "Вытянутая форма может соответствовать дорожному фрагменту.");
            if (f.IsInsidePavement) Add(ObjectClass.Pavement, 42, "PavementMask", "Объект находится внутри маски покрытия.");
            Add(ObjectClass.Pavement, solidity * 15, "Solidity", "Цельная поверхность.");
            Add(ObjectClass.Pavement, green < 0.05 ? 10 : -10, "GreenIndex", "Низкий зелёный отклик характерен для твёрдого покрытия.");

            // Vehicles are candidates only: a rectangle on a road is not proof of a car.
            bool vehicleArea = area >= settings.VehicleMinAreaM2 && area <= settings.VehicleMaxAreaM2;
            if (vehicleArea) Add(ObjectClass.VehicleCandidate, 22, "Area", "Площадь находится в диапазоне возможного автомобиля.");
            Add(ObjectClass.VehicleCandidate, rectangularity * 20, "Rectangularity", "Компактная прямоугольная форма.");
            Add(ObjectClass.VehicleCandidate, aspect >= 1.35 && aspect <= 4.8 ? 18 : -8,
                "AspectRatio", "Соотношение сторон совместимо с транспортным средством.");
            if (f.IsOnRoad) Add(ObjectClass.VehicleCandidate, 28, "RoadContext", "Кандидат расположен на дороге.");
            if (f.HeightAboveGroundMeters is double vehicleHeight && f.HasReliableHeight)
                Add(ObjectClass.VehicleCandidate, vehicleHeight >= 0.7 && vehicleHeight <= 4.5 ? 12 : -6,
                    "Height", "Высота над поверхностью совместима с машиной.");

            if (area > 0 && area <= settings.NoiseMaxAreaM2)
                Add(ObjectClass.NoiseCandidate, 38, "SmallArea", "Очень малая площадь — возможный шумовой фрагмент.");
            if (texture > 0.55)
                Add(ObjectClass.NoiseCandidate, 18, "Texture", "Высокая локальная неоднородность.");
            if (solidity < 0.35)
                Add(ObjectClass.NoiseCandidate, 12, "Solidity", "Фрагмент имеет слабую заполненность.");
            if (f.IsOnRoad) Add(ObjectClass.NoiseCandidate, -12, "RoadContext", "На дороге объект может быть машиной или частью покрытия, поэтому автоматическое удаление нежелательно.");

            Add(ObjectClass.Other, 8, "Fallback", "Резервная категория для объектов без достаточных признаков.");

            var ordered = scores.OrderByDescending(x => x.Value).ToList();
            var winner = ordered[0];
            double runnerUp = ordered.Count > 1 ? ordered[1].Value : 0;
            double confidence = Math.Clamp(winner.Value / 100.0, 0, 1);
            bool review = confidence < settings.MinimumConfidence ||
                          winner.Value - runnerUp < settings.MinimumScoreMargin ||
                          (winner.Key == ObjectClass.VehicleCandidate && !f.IsOnRoad);

            ObjectClass finalClass = review ? ObjectClass.NeedsReview : winner.Key;
            string summary = review
                ? $"Неоднозначный объект: {winner.Key} ({confidence:P0}), требуется проверка."
                : $"{winner.Key}: оценка {confidence:P0}.";

            return new ClassificationResult(finalClass, confidence, runnerUp, scores, evidence, review, summary);
        }

        /// <summary>
        /// Builds derivative CAD entities on separate layers. Original raw contours are never changed.
        /// The caller decides when/how these derivatives are committed to the project.
        /// </summary>

        public enum MaskAction { Keep, SuppressNoiseDerivative, NeedsReview, NoMaskMatch }
        public sealed record PolygonMask(ObjectClass Class, IReadOnlyList<(double X, double Y)> Points);
        public sealed record PolygonMaskDecision(CadPolylineEntity Source, MaskAction Action,
            double CoverageRatio, ObjectClass? MaskClass, string Explanation);

        /// <summary>
        /// Applies contextual surface masks conservatively. Only noise derivatives may be suppressed;
        /// source contours are never deleted. Vegetation overlapping a surface without reliable height
        /// evidence is sent to review rather than erased.
        /// </summary>
        public static IReadOnlyList<PolygonMaskDecision> ApplyPolygonMasks(
            IEnumerable<ClassifiedObject> classified,
            IEnumerable<PolygonMask>? suppliedMasks = null,
            double suppressNoiseCoverage = 0.80)
        {
            if (classified == null) throw new ArgumentNullException(nameof(classified));
            var items = classified.ToList();
            var masks = suppliedMasks?.Where(m => m.Points != null && m.Points.Count >= 3).ToList()
                ?? items.Where(x => x.Result.Class is ObjectClass.BuildingRoof or ObjectClass.Road or ObjectClass.Pavement)
                    .Select(x => new PolygonMask(x.Result.Class, x.Source.Points.ToArray())).ToList();

            var decisions = new List<PolygonMaskDecision>();
            foreach (var item in items)
            {
                var best = masks
                    .Select(mask => (Mask: mask, Coverage: EstimateCoverage(item.Source.Points, mask.Points)))
                    .OrderByDescending(x => x.Coverage)
                    .FirstOrDefault();

                if (best.Mask == null || best.Coverage <= 0.0)
                {
                    decisions.Add(new PolygonMaskDecision(item.Source, MaskAction.NoMaskMatch, 0, null,
                        "Пересечения с масками зданий, дорог и покрытий не найдено."));
                    continue;
                }

                if (item.Result.Class == ObjectClass.NoiseCandidate && best.Coverage >= suppressNoiseCoverage)
                {
                    decisions.Add(new PolygonMaskDecision(item.Source, MaskAction.SuppressNoiseDerivative,
                        best.Coverage, best.Mask.Class,
                        "Шумовой производный контур почти полностью лежит внутри подтверждённой маски поверхности. Исходный контур сохранён."));
                }
                else if (item.Result.Class == ObjectClass.Vegetation &&
                         best.Coverage >= suppressNoiseCoverage &&
                         !item.Features.HasReliableHeight)
                {
                    decisions.Add(new PolygonMaskDecision(item.Source, MaskAction.NeedsReview,
                        best.Coverage, best.Mask.Class,
                        "Растительность перекрывается маской поверхности; без надёжной высоты автоматическое удаление запрещено."));
                }
                else if (best.Coverage >= 0.35 &&
                         item.Result.Class is ObjectClass.BuildingRoof or ObjectClass.Road or ObjectClass.Pavement)
                {
                    decisions.Add(new PolygonMaskDecision(item.Source, MaskAction.NeedsReview,
                        best.Coverage, best.Mask.Class,
                        "Пересечение двух площадных классов требует проверки топологии и границ."));
                }
                else
                {
                    decisions.Add(new PolygonMaskDecision(item.Source, MaskAction.Keep,
                        best.Coverage, best.Mask.Class,
                        "Объект сохранён: маска не даёт достаточного основания для удаления."));
                }
            }
            return decisions;
        }

        private static double EstimateCoverage(
            IReadOnlyList<(double X, double Y)> subject,
            IReadOnlyList<(double X, double Y)> mask)
        {
            if (subject == null || subject.Count < 3 || mask == null || mask.Count < 3) return 0;
            int inside = 0;
            int samples = subject.Count + 1;
            double cx = subject.Average(p => p.X);
            double cy = subject.Average(p => p.Y);
            if (PointInPolygon(cx, cy, mask)) inside++;
            foreach (var p in subject)
                if (PointInPolygon(p.X, p.Y, mask)) inside++;
            return (double)inside / samples;
        }

        private static bool PointInPolygon(double x, double y, IReadOnlyList<(double X, double Y)> polygon)
        {
            bool inside = false;
            for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
            {
                var a = polygon[i];
                var b = polygon[j];
                bool crosses = (a.Y > y) != (b.Y > y) &&
                    x < (b.X - a.X) * (y - a.Y) / ((b.Y - a.Y) == 0 ? double.Epsilon : (b.Y - a.Y)) + a.X;
                if (crosses) inside = !inside;
            }
            return inside;
        }

        public static IReadOnlyList<CadPolylineEntity> CreateDerivedLayerEntities(
            IEnumerable<ClassifiedObject> classified)
        {
            var result = new List<CadPolylineEntity>();
            foreach (var item in classified)
            {
                string layer = item.Result.Class switch
                {
                    ObjectClass.Vegetation => "VEGETATION_FINAL",
                    ObjectClass.BuildingRoof => "BUILDINGS_POLYGONS",
                    ObjectClass.Road => "ROADS_POLYGONS",
                    ObjectClass.Pavement => "PAVEMENT_POLYGONS",
                    ObjectClass.VehicleCandidate => "VEHICLE_CANDIDATES",
                    ObjectClass.NoiseCandidate => "NOISE_CANDIDATES",
                    ObjectClass.NeedsReview => "CLASSIFICATION_REVIEW",
                    _ => "RASTER_OTHER"
                };

                var copy = new CadPolylineEntity
                {
                    IsVisible = item.Source.IsVisible,
                    Material = item.Source.Material,
                    HandleId = item.Source.HandleId,
                    LayerName = layer,
                    SourceFileName = item.Source.SourceFileName,
                    NetworkType = item.Result.Class.ToString(),
                    BlockName = "RASTER_CLASSIFIED_DERIVATIVE",
                    FieldSemantics = $"CLASS={item.Result.Class};CONFIDENCE={item.Result.Confidence:F3};{item.Result.Summary}",
                    WorkStatus = item.Source.WorkStatus,
                    BalanceHolder = item.Source.BalanceHolder,
                    DiameterMm = item.Source.DiameterMm,
                    SlopePermille = item.Source.SlopePermille,
                    InvertDepthM = item.Source.InvertDepthM,
                    IsProposedOptimization = item.Source.IsProposedOptimization,
                    IsEngineeringNetwork = item.Source.IsEngineeringNetwork,
                    IsUserEdited = false,
                    CorridorWidthM = item.Source.CorridorWidthM
                };
                copy.Points.AddRange(item.Source.Points);
                copy.PointZ.AddRange(item.Source.PointZ);
                result.Add(copy);
            }
            return result;
        }
    }
}
