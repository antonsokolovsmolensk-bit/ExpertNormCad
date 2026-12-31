using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace ExpertNormCAD.Engines
{
    public enum FieldPixelModelVariant
    {
        A_LabCentroid,
        B_LabVariance,
        C_LabNearestNeighbors
    }

    public sealed class FieldPixelTrainingSample
    {
        public string NormalizedCode { get; set; } = string.Empty;
        public string RawCode { get; set; } = string.Empty;
        public string SourceFile { get; set; } = string.Empty;
        public int PointNumber { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
        public byte R { get; set; }
        public byte G { get; set; }
        public byte B { get; set; }
        public double L { get; set; }
        public double A { get; set; }
        public double LabB { get; set; }
    }

    public sealed class FieldPixelTrainingResult
    {
        public FieldPixelModelVariant Variant { get; init; }
        public int NewSamples { get; init; }
        public int TotalSamples { get; init; }
        public int Classes { get; init; }
        public int SkippedPoints { get; init; }
        public int ValidationCount { get; init; }
        public int CorrectCount { get; init; }
        public double Accuracy => ValidationCount == 0 ? 0 : (double)CorrectCount / ValidationCount;
        public string DatasetPath { get; init; } = string.Empty;
        public string ModelPath { get; init; } = string.Empty;
        public IReadOnlyDictionary<string, int> SamplesByCode { get; init; } = new Dictionary<string, int>();
        public IReadOnlyDictionary<string, double> AccuracyByCode { get; init; } = new Dictionary<string, double>();
        public string Summary { get; init; } = string.Empty;
    }

    /// <summary>
    /// First safe training stage: learn pixel colour signatures from georeferenced field points.
    /// It never edits CAD geometry. Visible orthophotos are sampled first when available;
    /// otherwise the existing satellite tile cache is used.
    /// </summary>
    public static class FieldPointPixelTrainingEngine
    {
        private sealed class ModelFile
        {
            public string Variant { get; set; } = string.Empty;
            public DateTimeOffset TrainedUtc { get; set; }
            public int TrainingSamples { get; set; }
            public Dictionary<string, Prototype> Prototypes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        }

        private sealed class Prototype
        {
            public int Count { get; set; }
            public double MeanL { get; set; }
            public double MeanA { get; set; }
            public double MeanB { get; set; }
            public double StdL { get; set; }
            public double StdA { get; set; }
            public double StdB { get; set; }
        }

        private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
        private static string TrainingFolder => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ExpertNormCAD", "VisionTraining");

        public static FieldPixelTrainingResult TrainAndEvaluate(
            UnifiedProjectModel project, FieldPixelModelVariant variant)
        {
            if (project == null) throw new ArgumentNullException(nameof(project));

            CameralVisionEngine.ExtractPointsFromProject(project);
            var fieldPoints = CameralVisionEngine.SurveyPoints.ToList();
            if (fieldPoints.Count == 0)
                return Empty(variant, "В проекте не найдены полевые точки с кодами.");

            Directory.CreateDirectory(TrainingFolder);
            string datasetPath = Path.Combine(TrainingFolder, "field-pixel-samples.json");
            var allSamples = LoadSamples(datasetPath);
            var knownKeys = new HashSet<string>(allSamples.Select(SampleKey), StringComparer.Ordinal);
            int skipped = 0, added = 0;

            foreach (var point in fieldPoints)
            {
                var code = FieldCodeDictionaryEngine.ClassifyCode(point.RawCode);
                if (code.Behavior is FieldFeatureBehavior.ElevationOnlyPoint
                    or FieldFeatureBehavior.GcpOrthoAnchor
                    or FieldFeatureBehavior.PointSymbol
                    or FieldFeatureBehavior.WellRimCircle
                    or FieldFeatureBehavior.SupportBrace
                    or FieldFeatureBehavior.StairToBuilding ||
                    string.IsNullOrWhiteSpace(code.NormalizedCode) ||
                    code.NormalizedCode == "ОТМ" ||
                    code.LayerName == "Ситуация_Прочее")
                {
                    skipped++;
                    continue;
                }

                // Avoid re-sampling the same point when the operator trains A, B and C in sequence.
                // The cumulative dataset is shared by all three experiments.
                var sampleKey = $"{point.SourceFile}|{point.Number}|{code.NormalizedCode}|{Math.Round(point.X, 3)}|{Math.Round(point.Y, 3)}";
                if (knownKeys.Contains(sampleKey)) continue;

                // Keep point roles distinct: asphalt, gravel, concrete, curb, building, etc.
                // Unknown codes are never silently mapped to a training class.
                // Satellite imagery is the primary source. A visible orthophoto is a fallback
                // only when the satellite tile cache has no pixel for this field coordinate.
                var color = GeoAndRasterEngine.SampleTerrainColorAtMsk25(
                    point.X, point.Y, Array.Empty<OrthophotoLayer>());
                if (!color.HasValue)
                    color = GeoAndRasterEngine.SampleTerrainColorAtMsk25(
                        point.X, point.Y, project.Orthophotos);
                if (!color.HasValue)
                {
                    skipped++;
                    continue;
                }

                var lab = RgbToLab(color.Value.Red, color.Value.Green, color.Value.Blue);
                var sample = new FieldPixelTrainingSample
                {
                    NormalizedCode = code.NormalizedCode,
                    RawCode = point.RawCode ?? string.Empty,
                    SourceFile = point.SourceFile ?? string.Empty,
                    PointNumber = point.Number,
                    X = point.X,
                    Y = point.Y,
                    R = color.Value.Red,
                    G = color.Value.Green,
                    B = color.Value.Blue,
                    L = lab.L,
                    A = lab.A,
                    LabB = lab.B
                };

                if (knownKeys.Add(SampleKey(sample)))
                {
                    allSamples.Add(sample);
                    added++;
                }
            }

            File.WriteAllText(datasetPath, JsonSerializer.Serialize(allSamples, JsonOptions));

            var usable = allSamples.Where(s => !string.IsNullOrWhiteSpace(s.NormalizedCode)).ToList();
            var groups = usable.GroupBy(s => s.NormalizedCode, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            var validation = EvaluateLeaveOneOut(usable, variant);
            var prototypes = groups.ToDictionary(g => g.Key, g => BuildPrototype(g.Value),
                StringComparer.OrdinalIgnoreCase);

            string modelPath = Path.Combine(TrainingFolder, $"model-{variant}.json");
            var model = new ModelFile
            {
                Variant = variant.ToString(),
                TrainedUtc = DateTimeOffset.UtcNow,
                TrainingSamples = usable.Count,
                Prototypes = prototypes
            };
            File.WriteAllText(modelPath, JsonSerializer.Serialize(model, JsonOptions));

            var byCode = groups.ToDictionary(g => g.Key, g => g.Value.Count,
                StringComparer.OrdinalIgnoreCase);
            string accuracyText = validation.Total == 0
                ? "недостаточно образцов для независимой проверки"
                : $"{validation.Correct}/{validation.Total} ({validation.Accuracy:P1})";
            string summary =
                $"Модель {variant}: новых пиксельных образцов {added}; всего {usable.Count}; " +
                $"классов {groups.Count}; пропущено точек {skipped}; " +
                $"проверка leave-one-out: {accuracyText}. Геометрия проекта не изменялась.";
            return new FieldPixelTrainingResult
            {
                Variant = variant,
                NewSamples = added,
                TotalSamples = usable.Count,
                Classes = groups.Count,
                SkippedPoints = skipped,
                ValidationCount = validation.Total,
                CorrectCount = validation.Correct,
                DatasetPath = datasetPath,
                ModelPath = modelPath,
                SamplesByCode = byCode,
                AccuracyByCode = validation.ByCode,
                Summary = summary
            };
        }

        private static FieldPixelTrainingResult Empty(FieldPixelModelVariant variant, string message) =>
            new() { Variant = variant, Summary = message };

        private static List<FieldPixelTrainingSample> LoadSamples(string path)
        {
            if (!File.Exists(path)) return new List<FieldPixelTrainingSample>();
            try
            {
                return JsonSerializer.Deserialize<List<FieldPixelTrainingSample>>(File.ReadAllText(path))
                    ?? new List<FieldPixelTrainingSample>();
            }
            catch
            {
                // Preserve an unreadable prior dataset for recovery rather than silently deleting it.
                string backup = path + ".unreadable-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
                File.Copy(path, backup, false);
                return new List<FieldPixelTrainingSample>();
            }
        }

        private static string SampleKey(FieldPixelTrainingSample s) =>
            $"{s.SourceFile}|{s.PointNumber}|{s.NormalizedCode}|{Math.Round(s.X, 3)}|{Math.Round(s.Y, 3)}";

        private static Prototype BuildPrototype(IReadOnlyList<FieldPixelTrainingSample> samples)
        {
            double ml = samples.Average(s => s.L);
            double ma = samples.Average(s => s.A);
            double mb = samples.Average(s => s.LabB);
            return new Prototype
            {
                Count = samples.Count,
                MeanL = ml, MeanA = ma, MeanB = mb,
                StdL = Std(samples.Select(s => s.L), ml),
                StdA = Std(samples.Select(s => s.A), ma),
                StdB = Std(samples.Select(s => s.LabB), mb)
            };
        }

        private static double Std(IEnumerable<double> values, double mean)
        {
            var a = values.ToList();
            if (a.Count < 2) return 8.0;
            return Math.Sqrt(a.Sum(v => (v - mean) * (v - mean)) / (a.Count - 1));
        }

        private sealed record ValidationResult(int Total, int Correct, double Accuracy,
            Dictionary<string, double> ByCode);

        private static ValidationResult EvaluateLeaveOneOut(
            IReadOnlyList<FieldPixelTrainingSample> samples, FieldPixelModelVariant variant)
        {
            int total = 0, correct = 0;
            var perClass = new Dictionary<string, (int Total, int Correct)>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < samples.Count; i++)
            {
                var actual = samples[i];
                var training = samples.Where((_, index) => index != i).ToList();
                bool hasSameClass = training.Any(s =>
                    s.NormalizedCode.Equals(actual.NormalizedCode, StringComparison.OrdinalIgnoreCase));
                bool hasOtherClass = training.Any(s =>
                    !s.NormalizedCode.Equals(actual.NormalizedCode, StringComparison.OrdinalIgnoreCase));
                if (!hasSameClass || !hasOtherClass) continue;

                string predicted = Predict(actual, training, variant);
                total++;
                bool ok = predicted.Equals(actual.NormalizedCode, StringComparison.OrdinalIgnoreCase);
                if (ok) correct++;
                perClass.TryGetValue(actual.NormalizedCode, out var tally);
                perClass[actual.NormalizedCode] = (tally.Total + 1, tally.Correct + (ok ? 1 : 0));
            }

            var rates = perClass.ToDictionary(p => p.Key,
                p => p.Value.Total == 0 ? 0 : (double)p.Value.Correct / p.Value.Total,
                StringComparer.OrdinalIgnoreCase);
            return new ValidationResult(total, correct,
                total == 0 ? 0 : (double)correct / total, rates);
        }

        private static string Predict(FieldPixelTrainingSample sample,
            IReadOnlyList<FieldPixelTrainingSample> training, FieldPixelModelVariant variant)
        {
            if (variant == FieldPixelModelVariant.C_LabNearestNeighbors)
            {
                return training.Select(s => (Sample: s, Distance: LabDistance(sample, s)))
                    .OrderBy(x => x.Distance).Take(Math.Min(5, training.Count))
                    .GroupBy(x => x.Sample.NormalizedCode, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new { Code = g.Key, Score = g.Sum(x => 1.0 / (0.25 + x.Distance)) })
                    .OrderByDescending(x => x.Score).First().Code;
            }

            var candidates = new List<(string Code, double Score)>();
            foreach (var group in training.GroupBy(s => s.NormalizedCode, StringComparer.OrdinalIgnoreCase))
            {
                var list = group.ToList();
                double ml = list.Average(s => s.L);
                double ma = list.Average(s => s.A);
                double mb = list.Average(s => s.LabB);
                double score;
                if (variant == FieldPixelModelVariant.A_LabCentroid)
                {
                    score = LabDistance(sample, ml, ma, mb);
                }
                else
                {
                    double sl = Math.Max(5.0, Std(list.Select(s => s.L), ml));
                    double sa = Math.Max(5.0, Std(list.Select(s => s.A), ma));
                    double sb = Math.Max(5.0, Std(list.Select(s => s.LabB), mb));
                    score = Math.Sqrt(
                        Math.Pow((sample.L - ml) / sl, 2) +
                        Math.Pow((sample.A - ma) / sa, 2) +
                        Math.Pow((sample.LabB - mb) / sb, 2));
                }
                candidates.Add((group.Key, score));
            }
            return candidates.OrderBy(x => x.Score).First().Code;
        }

        private static double LabDistance(FieldPixelTrainingSample a, FieldPixelTrainingSample b) =>
            LabDistance(a, b.L, b.A, b.LabB);

        private static double LabDistance(FieldPixelTrainingSample a, double l, double aa, double bb) =>
            Math.Sqrt(Math.Pow(a.L - l, 2) + Math.Pow(a.A - aa, 2) + Math.Pow(a.LabB - bb, 2));

        private static (double L, double A, double B) RgbToLab(byte r, byte g, byte b)
        {
            static double Linear(byte v)
            {
                double x = v / 255.0;
                return x > 0.04045 ? Math.Pow((x + 0.055) / 1.055, 2.4) : x / 12.92;
            }
            double rr = Linear(r), gg = Linear(g), bb = Linear(b);
            double x = (rr * 0.4124 + gg * 0.3576 + bb * 0.1805) / 0.95047;
            double y = (rr * 0.2126 + gg * 0.7152 + bb * 0.0722);
            double z = (rr * 0.0193 + gg * 0.1192 + bb * 0.9505) / 1.08883;
            static double F(double t) => t > 0.008856
                ? Math.Pow(t, 1.0 / 3.0)
                : 7.787 * t + 16.0 / 116.0;
            return (116.0 * F(y) - 16.0,
                500.0 * (F(x) - F(y)),
                200.0 * (F(y) - F(z)));
        }
    }
}
