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
            Func<CadPolylineEntity, ObjectFeatures?> featureProvider,
            ClassificationSettings? settings = null)
        {
            if (sourceContours == null) throw new ArgumentNullException(nameof(sourceContours));
            if (featureProvider == null) throw new ArgumentNullException(nameof(featureProvider));
            settings ??= new ClassificationSettings();

            var output = new List<ClassifiedObject>();
            foreach (var contour in sourceContours)
            {
                if (contour == null || contour.Points.Count < 3) continue;
                var features = featureProvider(contour);
                if (features == null) continue;
                output.Add(new ClassifiedObject(contour, features, Score(features, settings)));
            }
            return output;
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
