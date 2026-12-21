using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace ExpertNormCAD.Core;

/// <summary>
/// Builds a separate unified HCE600 point cloud from independently QA-verified local E/N/H blocks.
/// Pairwise ICP is deliberately constrained to small corrections so it cannot replace or freely
/// drift the absolute field georeference. Inputs are always opened read-only.
/// </summary>
public static class Hce600UnifiedSceneAssembler
{
    public sealed record BlockInput(string BlockKey, string Workspace, IReadOnlyList<string> SourceImages);

    public sealed record Options(
        double MaxCorrespondenceDistance = 0.25,
        double MaxTranslationCorrection = 0.10,
        double MaxRotationDegrees = 0.5,
        double VoxelDeduplicationSize = 0.01,
        int MaximumIcpSamples = 50000,
        int MinimumCorrespondences = 100,
        double MinimumInlierRatio = 0.10,
        double MaximumIcpRms = 0.05,
        int MaximumOverlapVoxels = 4000000);

    public sealed record IcpReport(
        string SourceBlock, string TargetBlock, int SharedSourceImages, string Status, string Message,
        int Correspondences, double InlierRatio, double RmsBefore, double RmsAfter,
        double TranslationCorrection, double RotationCorrectionDegrees);

    public sealed record AssemblyResult(
        bool Success, string Message, string OutputPath, string MetadataPath,
        long InputVertices, long OutputVertices, long RemovedOverlapVoxels,
        int InputBlocks, IReadOnlyList<IcpReport> IcpReports);

    private readonly record struct Point3(double X, double Y, double Z)
    {
        public static Point3 operator +(Point3 a, Point3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        public static Point3 operator -(Point3 a, Point3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        public static Point3 operator *(Point3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
        public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);
    }

    private readonly record struct Cell(long X, long Y, long Z);
    private sealed record Bounds(Point3 Min, Point3 Max);
    private sealed record OverlapBox(Point3 Min, Point3 Max);
    private sealed record Pair(Point3 Source, Point3 Target, double DistanceSquared);
    private sealed record CloudInput(BlockInput Input, string PlyPath, string ManifestPath,
        string Sha256, string ManifestSha256, Hce600GeoreferencedBlockCatalog.Inspection Qa,
        PlyPointCloudReader.PointCloud Cloud, Point3[] Sample);
    private sealed record RigidTransform(double[,] R, Point3 T)
    {
        public static RigidTransform Identity => new(new double[,] {
            { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } }, new Point3(0, 0, 0));

        public Point3 Apply(Point3 p) => new(
            R[0, 0] * p.X + R[0, 1] * p.Y + R[0, 2] * p.Z + T.X,
            R[1, 0] * p.X + R[1, 1] * p.Y + R[1, 2] * p.Z + T.Y,
            R[2, 0] * p.X + R[2, 1] * p.Y + R[2, 2] * p.Z + T.Z);

        public RigidTransform Then(RigidTransform after)
        {
            double[,] r = Multiply(after.R, R);
            Point3 t = Add(Multiply(after.R, T), after.T);
            return new RigidTransform(r, t);
        }

        public double RotationDegrees
        {
            get
            {
                double trace = R[0, 0] + R[1, 1] + R[2, 2];
                return Math.Acos(Math.Clamp((trace - 1.0) * 0.5, -1.0, 1.0)) * 180.0 / Math.PI;
            }
        }
    }

    public static AssemblyResult Assemble(
        IReadOnlyList<BlockInput> blocks,
        string outputPath,
        bool userConfirmedCommonLocalEnhMetresAndHeightReference,
        Options? options = null,
        Action<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new Options();
        ValidateOptions(options);
        if (!userConfirmedCommonLocalEnhMetresAndHeightReference)
            throw new InvalidOperationException("Сборка отменена: требуется подтверждение общей локальной E/N/H системы, метровых единиц и единой высотной основы.");
        if (blocks == null || blocks.Count < 2)
            throw new ArgumentException("Для единой сцены нужны как минимум два геопривязанных блока.", nameof(blocks));
        if (blocks.Any(x => x == null || string.IsNullOrWhiteSpace(x.BlockKey) ||
                            string.IsNullOrWhiteSpace(x.Workspace) || x.SourceImages == null || x.SourceImages.Count < 3))
            throw new InvalidDataException("Каждый блок должен иметь ключ, workspace и проверяемый список исходных кадров.");
        if (blocks.Select(x => x.BlockKey).Distinct(StringComparer.Ordinal).Count() != blocks.Count)
            throw new InvalidDataException("Список входов содержит повторяющиеся ключи блоков.");

        string fullOutput = Path.GetFullPath(outputPath);
        string metadataPath = fullOutput + ".json";
        if (File.Exists(fullOutput) || File.Exists(metadataPath))
            throw new IOException("Итоговая единая сцена уже существует. Она не будет перезаписана: выберите новый отдельный каталог/имя.");
        foreach (BlockInput block in blocks)
        {
            string workspace = Path.GetFullPath(block.Workspace).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string workspacePrefix = workspace + Path.DirectorySeparatorChar;
            if (fullOutput.Equals(workspace, StringComparison.OrdinalIgnoreCase) ||
                fullOutput.StartsWith(workspacePrefix, StringComparison.OrdinalIgnoreCase) ||
                metadataPath.StartsWith(workspacePrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Unified scene output must be outside every input block workspace.");
        }

        var inputs = new List<CloudInput>();
        foreach (BlockInput block in blocks)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var qa = Hce600GeoreferencedBlockCatalog.Inspect(block.Workspace, block.BlockKey, block.SourceImages);
            if (!qa.IsReady)
                throw new InvalidDataException($"Блок {block.BlockKey} не прошёл геопривязанную QA-проверку: {qa.Reason}");
            var cloud = PlyPointCloudReader.Load(qa.PointCloudPath, options.MaximumIcpSamples, cancellationToken);
            if (cloud.VertexCount <= 0 || cloud.DisplayVertices.Count < options.MinimumCorrespondences)
                throw new InvalidDataException($"Блок {block.BlockKey} содержит недостаточно точек для устойчивой ICP-проверки.");
            inputs.Add(new CloudInput(block, qa.PointCloudPath, qa.ManifestPath, qa.Sha256,
                ComputeSha256(qa.ManifestPath), qa, cloud,
                cloud.DisplayVertices.Select(v => new Point3(v.X, v.Y, v.Z)).ToArray()));
        }

        string coordinateFrame = "HCE600 local E/N/H from posFile_NE.txt";
        var transforms = Enumerable.Repeat(RigidTransform.Identity, inputs.Count).ToArray();
        var globalBounds = new Bounds[inputs.Count];
        var overlapBoxes = new List<OverlapBox>();
        var overlapBoxesByInput = Enumerable.Range(0, inputs.Count).Select(_ => new List<OverlapBox>()).ToArray();
        var icpReports = new List<IcpReport>();

        globalBounds[0] = BoundsOf(inputs[0].Cloud);
        for (int i = 1; i < inputs.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var acceptedCandidates = new List<(int TargetIndex, RigidTransform Transform, IcpReport Report, OverlapBox Box)>();
            bool hadGeometricOverlapCandidate = false;
            for (int j = 0; j < i; j++)
            {
                Bounds targetBounds = globalBounds[j];
                Bounds sourceBounds = BoundsOf(inputs[i].Cloud);
                int sharedSourceImages = inputs[i].Input.SourceImages.Intersect(
                    inputs[j].Input.SourceImages, StringComparer.OrdinalIgnoreCase).Count();
                if (!TryGetOverlap(targetBounds, sourceBounds, options.MaxCorrespondenceDistance,
                        out OverlapBox overlap, out double overlapRatio))
                {
                    if (sharedSourceImages >= 3)
                        throw new InvalidDataException($"Блоки {inputs[i].Input.BlockKey} и {inputs[j].Input.BlockKey} имеют {sharedSourceImages} общих исходных кадров, но их геометрические границы не пересекаются.");
                    continue;
                }
                if (overlapRatio < 0.01 && sharedSourceImages < 3) continue;

                hadGeometricOverlapCandidate = true;
                Point3[] targetPoints = inputs[j].Sample.Select(transforms[j].Apply).ToArray();
                progress?.Invoke($"ICP стыка {inputs[i].Input.BlockKey} ↔ {inputs[j].Input.BlockKey}: перекрытие {overlapRatio:P1}...");
                var registration = Register(inputs[i].Sample, targetPoints, options, cancellationToken);
                var report = new IcpReport(inputs[i].Input.BlockKey, inputs[j].Input.BlockKey,
                    sharedSourceImages, registration.Accepted ? "Accepted" : "Rejected", registration.Message,
                    registration.Correspondences, registration.InlierRatio, registration.RmsBefore,
                    registration.RmsAfter, registration.TranslationCorrection, registration.Transform.RotationDegrees);
                icpReports.Add(report);
                if (!registration.Accepted)
                    throw new InvalidDataException($"Стык {inputs[i].Input.BlockKey} ↔ {inputs[j].Input.BlockKey} не принят ICP: {registration.Message}");
                acceptedCandidates.Add((j, registration.Transform, report, overlap));
            }

            if (acceptedCandidates.Count > 0)
            {
                var best = acceptedCandidates.OrderBy(x => x.Report.RmsAfter).ThenByDescending(x => x.Report.Correspondences).First();
                foreach (var other in acceptedCandidates)
                {
                    Point3 sourceCentroid = Mean(inputs[i].Sample);
                    if (TranslationDifference(best.Transform, other.Transform, sourceCentroid) > options.MaxTranslationCorrection ||
                        RotationDifferenceDegrees(best.Transform, other.Transform) > options.MaxRotationDegrees)
                        throw new InvalidDataException($"Противоречивые ICP-привязки блока {inputs[i].Input.BlockKey}; единая сцена не опубликована.");
                }
                transforms[i] = best.Transform;
                globalBounds[i] = TransformBounds(BoundsOf(inputs[i].Cloud), transforms[i]);
                foreach (var candidate in acceptedCandidates)
                {
                    if (TryGetOverlap(globalBounds[i], globalBounds[candidate.TargetIndex], options.MaxCorrespondenceDistance, out var finalOverlap, out _))
                    {
                        overlapBoxes.Add(finalOverlap);
                        overlapBoxesByInput[i].Add(finalOverlap);
                        overlapBoxesByInput[candidate.TargetIndex].Add(finalOverlap);
                    }
                }
            }
            else
            {
                if (hadGeometricOverlapCandidate)
                    throw new InvalidDataException($"Для блока {inputs[i].Input.BlockKey} найдено перекрытие, но нет принятого ICP-стыка.");
                transforms[i] = RigidTransform.Identity;
                globalBounds[i] = BoundsOf(inputs[i].Cloud);
                icpReports.Add(new IcpReport(inputs[i].Input.BlockKey, string.Empty, 0, "NoOverlap",
                    "Геометрическое перекрытие с ранее добавленными блоками не обнаружено; исходная абсолютная E/N/H привязка сохранена.",
                    0, 0, 0, 0, 0, 0));
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(fullOutput)!);
        string spool = fullOutput + ".vertices.tmp";
        string temporary = fullOutput + ".tmp";
        long inputVertices = 0, outputVertices = 0, removed = 0;
        bool spoolCreated = false, temporaryCreated = false;
        var seenOverlapVoxels = new HashSet<Cell>();
        try
        {
            using (var spoolStream = new FileStream(spool, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                1024 * 1024, FileOptions.SequentialScan))
            {
                spoolCreated = true;
                using var writer = new BinaryWriter(spoolStream, Encoding.UTF8, leaveOpen: true);
            {
                for (int i = 0; i < inputs.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int index = i;
                    progress?.Invoke($"Потоковая сборка {i + 1}/{inputs.Count}: {inputs[i].Input.BlockKey}...");
                    long read = PlyPointCloudReader.ReadVertices(inputs[i].PlyPath, vertex =>
                    {
                        Point3 point = transforms[index].Apply(new Point3(vertex.X, vertex.Y, vertex.Z));
                        bool inOverlap = overlapBoxesByInput[index].Any(box => Contains(box, point));
                        if (inOverlap)
                        {
                            var cell = new Cell(
                                checked((long)Math.Round(point.X / options.VoxelDeduplicationSize, MidpointRounding.AwayFromZero)),
                                checked((long)Math.Round(point.Y / options.VoxelDeduplicationSize, MidpointRounding.AwayFromZero)),
                                checked((long)Math.Round(point.Z / options.VoxelDeduplicationSize, MidpointRounding.AwayFromZero)));
                            if (!seenOverlapVoxels.Add(cell))
                            {
                                removed++;
                                return;
                            }
                            if (seenOverlapVoxels.Count > options.MaximumOverlapVoxels)
                                throw new InvalidDataException("Перекрытия превысили безопасный лимит voxel-дедупликации; исходные облака сохранены, единая сцена не опубликована.");
                        }

                        writer.Write(point.X); writer.Write(point.Y); writer.Write(point.Z);
                        writer.Write(vertex.HasColor ? vertex.R : (byte)190);
                        writer.Write(vertex.HasColor ? vertex.G : (byte)205);
                        writer.Write(vertex.HasColor ? vertex.B : (byte)220);
                        outputVertices++;
                        if (outputVertices > int.MaxValue)
                            throw new InvalidDataException("Количество точек превышает предел PLY vertex count.");
                    }, cancellationToken);
                    inputVertices = checked(inputVertices + read);
                }
                writer.Flush();
                spoolStream.Flush(true);
            }

            string header = BuildOutputHeader(outputVertices);
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                1024 * 1024, FileOptions.SequentialScan))
            {
                temporaryCreated = true;
                using var input = new FileStream(spool, FileMode.Open, FileAccess.Read, FileShare.Read,
                    1024 * 1024, FileOptions.SequentialScan);
                byte[] headerBytes = Encoding.ASCII.GetBytes(header);
                output.Write(headerBytes);
                input.CopyTo(output);
                output.Flush(true);
            }
            File.Move(temporary, fullOutput, overwrite: false);
            temporaryCreated = false;
        }
        catch
        {
            try { if (temporaryCreated && File.Exists(temporary)) File.Delete(temporary); } catch { }
            try { if (spoolCreated && File.Exists(spool)) File.Delete(spool); } catch { }
            throw;
        }
        finally
        {
            try { if (spoolCreated && File.Exists(spool)) File.Delete(spool); } catch { }
        }

        var metadata = new
        {
            schemaVersion = 1,
            algorithm = "hce600-georeferenced-block-anchored-icp-consensus-voxel-dedup-v1",
            product = "Unified HCE600 local E/N/H dense point cloud",
            coordinateFrame,
            coordinateUnit = "metre (explicitly confirmed by user at assembly time)",
            verticalReference = "common HCE600 local H reference (explicitly confirmed by user at assembly time); no external vertical datum is assigned",
            absoluteGeoreferencePolicy = "The first block is the fixed absolute anchor. Later blocks are registered to already anchored overlapping blocks; multiple accepted edges must agree within the correction limits. This is a bounded sequential overlap-graph consensus, not an unconstrained global least-squares pose-graph relaxation. No free scale is permitted.",
            userConfirmedCommonLocalEnhMetresAndHeightReference = true,
            options,
            inputs = inputs.Select((x, i) => new
            {
                x.Input.BlockKey, x.PlyPath, x.ManifestPath, x.Sha256,
                manifestSha256 = x.ManifestSha256,
                sourceImageCount = x.Input.SourceImages.Count,
                sourceImageFingerprint = ReadManifestString(x.ManifestPath, "sourceImageFingerprint"),
                georeferenceQa = new
                {
                    x.Qa.InlierCameraControls,
                    horizontalRmsResidual = x.Qa.HorizontalRms,
                    verticalRmsResidual = x.Qa.VerticalRms,
                    x.Qa.VertexCount
                },
                coordinateFrame,
                coordinateUnit = "metre (explicitly confirmed by user at assembly time)",
                verticalReference = "common HCE600 local H reference (explicitly confirmed by user at assembly time)",
                x.Cloud.VertexCount, transform = DescribeTransform(transforms[i])
            }).ToArray(),
            inputVertices,
            outputVertices,
            removedOverlapVoxels = removed,
            overlapBoxes,
            icpReports,
            attributePolicy = "Unified output preserves XYZ and RGB. OpenMVS list/visibility properties and other non-XYZ/RGB vertex attributes are parsed safely but are not copied into the final terrain-oriented point cloud.",
            sourcePolicy = "All block PLYs and QA manifests were read-only; the unified scene is a new separate file.",
            deduplication = "Within accepted block-overlap AABBs, one point is retained per nearest-center 3D voxel cell (round-to-nearest). Points outside overlap areas are retained. No averaging or surface smoothing is performed.",
            alignmentLimitations = "The first block is the fixed anchor; pairwise ICP edges are checked for consistency but no full global bundle/pose-graph optimization is run. Weak, conflicting or unregistered overlaps abort assembly for manual review.",
            independentAccuracy = "This assembly report does not certify VRMS. Independent HCE600 check-point VRMS < 0.10 m remains a separate acceptance gate before DTM."
        };
        File.WriteAllText(metadataPath, JsonSerializer.Serialize(metadata,
            new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

        return new AssemblyResult(true,
            $"Единая сцена создана: блоков {inputs.Count}, точек {outputVertices:N0}, удалено voxel-дубликатов в перекрытиях {removed:N0}. VRMS ещё требует независимой проверки по пикетам.",
            fullOutput, metadataPath, inputVertices, outputVertices, removed, inputs.Count, icpReports);
    }

    private sealed record Registration(bool Accepted, string Message, RigidTransform Transform,
        int Correspondences, double InlierRatio, double RmsBefore, double RmsAfter,
        double TranslationCorrection);

    private static Registration Register(Point3[] source, Point3[] target, Options options,
        CancellationToken token)
    {
        var grid = new Dictionary<Cell, List<Point3>>();
        foreach (Point3 point in target)
        {
            Cell cell = ToCell(point, options.MaxCorrespondenceDistance);
            if (!grid.TryGetValue(cell, out var list)) grid[cell] = list = new List<Point3>();
            list.Add(point);
        }

        RigidTransform transform = RigidTransform.Identity;
        double rmsBefore = double.NaN, rmsAfter = double.NaN;
        List<Pair> lastPairs = new();
        for (int iteration = 0; iteration < 35; iteration++)
        {
            token.ThrowIfCancellationRequested();
            var pairs = FindPairs(source, grid, transform, options.MaxCorrespondenceDistance);
            if (iteration == 0 && pairs.Count > 0)
                rmsBefore = Math.Sqrt(pairs.Average(x => x.DistanceSquared));
            if (pairs.Count < options.MinimumCorrespondences)
                return new Registration(false, $"Найдено соответствий {pairs.Count}, требуется не менее {options.MinimumCorrespondences}.",
                    transform, pairs.Count, pairs.Count / (double)Math.Max(1, source.Length), rmsBefore, double.NaN,
                    CorrectionAtCentroid(transform, Mean(source)));

            pairs = pairs.OrderBy(x => x.DistanceSquared).Take(Math.Max(options.MinimumCorrespondences,
                (int)Math.Ceiling(pairs.Count * 0.80))).ToList();
            RigidTransform delta = FitRigid(pairs);
            transform = transform.Then(delta);
            lastPairs = pairs;
            double shift = delta.T.Length;
            if (shift < 1e-6 && delta.RotationDegrees < 1e-5) break;
        }

        var finalPairs = FindPairs(source, grid, transform, options.MaxCorrespondenceDistance);
        if (finalPairs.Count < options.MinimumCorrespondences)
            return new Registration(false, "После ICP осталось недостаточно устойчивых соответствий.",
                transform, finalPairs.Count, finalPairs.Count / (double)Math.Max(1, source.Length), rmsBefore, double.NaN,
                CorrectionAtCentroid(transform, Mean(source)));
        rmsAfter = Math.Sqrt(finalPairs.Average(x => x.DistanceSquared));
        double ratio = finalPairs.Count / (double)Math.Max(1, source.Length);
        double translation = CorrectionAtCentroid(transform, Mean(source));
        double rotation = transform.RotationDegrees;
        bool accepted = finalPairs.Count >= options.MinimumCorrespondences &&
            ratio >= options.MinimumInlierRatio &&
            double.IsFinite(rmsAfter) && rmsAfter <= options.MaximumIcpRms &&
            translation <= options.MaxTranslationCorrection &&
            rotation <= options.MaxRotationDegrees;
        string message = accepted
            ? $"ICP принят: RMS {rmsBefore:F4} → {rmsAfter:F4}; correction {translation:F4} m / {rotation:F4}°."
            : $"ICP отклонён: matches={finalPairs.Count}, ratio={ratio:P1}, RMS={rmsAfter:F4}, correction={translation:F4} m / {rotation:F4}°.";
        return new Registration(accepted, message, transform, finalPairs.Count, ratio, rmsBefore, rmsAfter, translation);
    }

    private static List<Pair> FindPairs(Point3[] source, Dictionary<Cell, List<Point3>> grid,
        RigidTransform transform, double maxDistance)
    {
        double maxSquared = maxDistance * maxDistance;
        var result = new List<Pair>(Math.Min(source.Length, 100000));
        foreach (Point3 raw in source)
        {
            Point3 moving = transform.Apply(raw);
            Cell center = ToCell(moving, maxDistance);
            Point3? best = null;
            double bestSquared = maxSquared;
            for (int dx = -1; dx <= 1; dx++)
            for (int dy = -1; dy <= 1; dy++)
            for (int dz = -1; dz <= 1; dz++)
            {
                var key = new Cell(center.X + dx, center.Y + dy, center.Z + dz);
                if (!grid.TryGetValue(key, out var candidates)) continue;
                foreach (Point3 candidate in candidates)
                {
                    double squared = (moving - candidate).Length;
                    squared *= squared;
                    if (squared < bestSquared) { bestSquared = squared; best = candidate; }
                }
            }
            if (best.HasValue) result.Add(new Pair(moving, best.Value, bestSquared));
        }
        return result;
    }

    private static RigidTransform FitRigid(IReadOnlyList<Pair> pairs)
    {
        Point3 sourceMean = Mean(pairs.Select(x => x.Source));
        Point3 targetMean = Mean(pairs.Select(x => x.Target));
        double[,] s = new double[3, 3];
        foreach (Pair pair in pairs)
        {
            Point3 a = pair.Source - sourceMean;
            Point3 b = pair.Target - targetMean;
            s[0, 0] += a.X * b.X; s[0, 1] += a.X * b.Y; s[0, 2] += a.X * b.Z;
            s[1, 0] += a.Y * b.X; s[1, 1] += a.Y * b.Y; s[1, 2] += a.Y * b.Z;
            s[2, 0] += a.Z * b.X; s[2, 1] += a.Z * b.Y; s[2, 2] += a.Z * b.Z;
        }
        double[,] n =
        {
            { s[0,0] + s[1,1] + s[2,2], s[1,2] - s[2,1], s[2,0] - s[0,2], s[0,1] - s[1,0] },
            { s[1,2] - s[2,1], s[0,0] - s[1,1] - s[2,2], s[0,1] + s[1,0], s[2,0] + s[0,2] },
            { s[2,0] - s[0,2], s[0,1] + s[1,0], -s[0,0] + s[1,1] - s[2,2], s[1,2] + s[2,1] },
            { s[0,1] - s[1,0], s[2,0] + s[0,2], s[1,2] + s[2,1], -s[0,0] - s[1,1] + s[2,2] }
        };
        double[] q = LargestEigenvectorSymmetric4(n);
        double w = q[0], x = q[1], y = q[2], z = q[3];
        double[,] rotation =
        {
            { 1 - 2 * (y*y + z*z), 2 * (x*y - z*w), 2 * (x*z + y*w) },
            { 2 * (x*y + z*w), 1 - 2 * (x*x + z*z), 2 * (y*z - x*w) },
            { 2 * (x*z - y*w), 2 * (y*z + x*w), 1 - 2 * (x*x + y*y) }
        };
        Point3 rotatedMean = Multiply(rotation, sourceMean);
        Point3 translation = targetMean - rotatedMean;
        return new RigidTransform(rotation, translation);
    }

    private static double[] LargestEigenvectorSymmetric4(double[,] source)
    {
        double[,] a = (double[,])source.Clone();
        double[,] v = { { 1,0,0,0 }, { 0,1,0,0 }, { 0,0,1,0 }, { 0,0,0,1 } };
        for (int iteration = 0; iteration < 100; iteration++)
        {
            int p = 0, q = 1;
            double maximum = 0;
            for (int i = 0; i < 4; i++)
            for (int j = i + 1; j < 4; j++)
                if (Math.Abs(a[i,j]) > maximum) { maximum = Math.Abs(a[i,j]); p = i; q = j; }
            if (maximum < 1e-12) break;
            double tau = (a[q,q] - a[p,p]) / (2 * a[p,q]);
            double t = (tau >= 0 ? 1 : -1) / (Math.Abs(tau) + Math.Sqrt(1 + tau * tau));
            double cosine = 1 / Math.Sqrt(1 + t * t), sine = t * cosine;
            double app = a[p,p], aqq = a[q,q], apq = a[p,q];
            a[p,p] = app - t * apq; a[q,q] = aqq + t * apq; a[p,q] = a[q,p] = 0;
            for (int k = 0; k < 4; k++)
            {
                if (k != p && k != q)
                {
                    double akp = a[k,p], akq = a[k,q];
                    a[k,p] = a[p,k] = cosine * akp - sine * akq;
                    a[k,q] = a[q,k] = sine * akp + cosine * akq;
                }
                double vkp = v[k,p], vkq = v[k,q];
                v[k,p] = cosine * vkp - sine * vkq;
                v[k,q] = sine * vkp + cosine * vkq;
            }
        }
        int largest = Enumerable.Range(0, 4).OrderByDescending(i => a[i,i]).First();
        double[] result = Enumerable.Range(0, 4).Select(i => v[i,largest]).ToArray();
        double norm = Math.Sqrt(result.Sum(x => x * x));
        if (norm < 1e-12) throw new InvalidDataException("ICP quaternion eigenvector is degenerate.");
        return result.Select(x => x / norm).ToArray();
    }

    private static Point3 Mean(IEnumerable<Point3> points)
    {
        double x = 0, y = 0, z = 0; long count = 0;
        foreach (Point3 point in points) { x += point.X; y += point.Y; z += point.Z; count++; }
        if (count == 0) throw new InvalidDataException("ICP has no correspondences.");
        return new Point3(x / count, y / count, z / count);
    }

    private static Bounds BoundsOf(PlyPointCloudReader.PointCloud cloud) =>
        new(new Point3(cloud.MinX, cloud.MinY, cloud.MinZ), new Point3(cloud.MaxX, cloud.MaxY, cloud.MaxZ));

    private static Bounds TransformBounds(Bounds bounds, RigidTransform transform)
    {
        var corners = new List<Point3>();
        foreach (double x in new[] { bounds.Min.X, bounds.Max.X })
        foreach (double y in new[] { bounds.Min.Y, bounds.Max.Y })
        foreach (double z in new[] { bounds.Min.Z, bounds.Max.Z })
            corners.Add(transform.Apply(new Point3(x, y, z)));
        return new Bounds(new Point3(corners.Min(p => p.X), corners.Min(p => p.Y), corners.Min(p => p.Z)),
            new Point3(corners.Max(p => p.X), corners.Max(p => p.Y), corners.Max(p => p.Z)));
    }

    private static bool TryGetOverlap(Bounds a, Bounds b, double verticalTolerance, out OverlapBox box, out double ratio)
    {
        Point3 min = new(Math.Max(a.Min.X, b.Min.X), Math.Max(a.Min.Y, b.Min.Y), Math.Max(a.Min.Z, b.Min.Z));
        Point3 max = new(Math.Min(a.Max.X, b.Max.X), Math.Min(a.Max.Y, b.Max.Y), Math.Min(a.Max.Z, b.Max.Z));
        double width = max.X - min.X, depth = max.Y - min.Y, height = max.Z - min.Z;
        double areaA = Math.Max(1e-9, (a.Max.X - a.Min.X) * (a.Max.Y - a.Min.Y));
        double areaB = Math.Max(1e-9, (b.Max.X - b.Min.X) * (b.Max.Y - b.Min.Y));
        double area = Math.Max(0, width) * Math.Max(0, depth);
        ratio = area / Math.Min(areaA, areaB);
        if (width <= 0 || depth <= 0 || height < -verticalTolerance)
        {
            box = new OverlapBox(new Point3(0,0,0), new Point3(0,0,0));
            return false;
        }
        // Expand vertical bounds by the ICP correspondence gate; terrain surfaces can be locally thin.
        box = new OverlapBox(new Point3(min.X, min.Y, Math.Min(a.Min.Z, b.Min.Z)),
            new Point3(max.X, max.Y, Math.Max(a.Max.Z, b.Max.Z)));
        return true;
    }

    private static bool Contains(OverlapBox box, Point3 point) =>
        point.X >= box.Min.X && point.X <= box.Max.X &&
        point.Y >= box.Min.Y && point.Y <= box.Max.Y &&
        point.Z >= box.Min.Z && point.Z <= box.Max.Z;

    private static Cell ToCell(Point3 point, double size) => new(
        checked((long)Math.Floor(point.X / size)),
        checked((long)Math.Floor(point.Y / size)),
        checked((long)Math.Floor(point.Z / size)));

    private static double CorrectionAtCentroid(RigidTransform transform, Point3 centroid) =>
        (transform.Apply(centroid) - centroid).Length;

    private static double TranslationDifference(RigidTransform a, RigidTransform b, Point3 centroid) =>
        (a.Apply(centroid) - b.Apply(centroid)).Length;

    private static double RotationDifferenceDegrees(RigidTransform a, RigidTransform b)
    {
        double[,] relative = Multiply(Transpose(a.R), b.R);
        double trace = relative[0,0] + relative[1,1] + relative[2,2];
        return Math.Acos(Math.Clamp((trace - 1) * 0.5, -1, 1)) * 180 / Math.PI;
    }

    private static double[,] Multiply(double[,] a, double[,] b)
    {
        var result = new double[3,3];
        for (int i = 0; i < 3; i++)
        for (int j = 0; j < 3; j++)
        for (int k = 0; k < 3; k++) result[i,j] += a[i,k] * b[k,j];
        return result;
    }

    private static double[,] Transpose(double[,] a)
    {
        var result = new double[3,3];
        for (int i = 0; i < 3; i++)
        for (int j = 0; j < 3; j++) result[i,j] = a[j,i];
        return result;
    }

    private static Point3 Multiply(double[,] a, Point3 p) => new(
        a[0,0] * p.X + a[0,1] * p.Y + a[0,2] * p.Z,
        a[1,0] * p.X + a[1,1] * p.Y + a[1,2] * p.Z,
        a[2,0] * p.X + a[2,1] * p.Y + a[2,2] * p.Z);

    private static Point3 Add(Point3 a, Point3 b) => a + b;

    private static string ComputeSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string ReadManifestString(string path, string property)
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        if (!document.RootElement.TryGetProperty(property, out var value) ||
            value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
            throw new InvalidDataException("Georeferenced-block manifest field is missing: " + property);
        return value.GetString()!;
    }

    private static string BuildOutputHeader(long vertices) =>
        "ply\nformat binary_little_endian 1.0\ncomment HCE600 unified scene; local E/N/H; see sidecar QA JSON\nelement vertex " +
        vertices.ToString(CultureInfo.InvariantCulture) +
        "\nproperty double x\nproperty double y\nproperty double z\nproperty uchar red\nproperty uchar green\nproperty uchar blue\nend_header\n";

    private static object DescribeTransform(RigidTransform transform) => new
    {
        rotation = new[]
        {
            new[] { transform.R[0,0], transform.R[0,1], transform.R[0,2] },
            new[] { transform.R[1,0], transform.R[1,1], transform.R[1,2] },
            new[] { transform.R[2,0], transform.R[2,1], transform.R[2,2] }
        },
        translation = new[] { transform.T.X, transform.T.Y, transform.T.Z },
        translationMagnitude = transform.T.Length,
        rotationDegrees = transform.RotationDegrees
    };

    private static void ValidateOptions(Options options)
    {
        if (!double.IsFinite(options.MaxCorrespondenceDistance) || options.MaxCorrespondenceDistance <= 0 ||
            !double.IsFinite(options.MaxTranslationCorrection) || options.MaxTranslationCorrection <= 0 ||
            !double.IsFinite(options.MaxRotationDegrees) || options.MaxRotationDegrees <= 0 ||
            !double.IsFinite(options.VoxelDeduplicationSize) || options.VoxelDeduplicationSize <= 0 ||
            options.MaximumIcpSamples < options.MinimumCorrespondences || options.MinimumCorrespondences < 6 ||
            !double.IsFinite(options.MinimumInlierRatio) || options.MinimumInlierRatio <= 0 || options.MinimumInlierRatio > 1 ||
            !double.IsFinite(options.MaximumIcpRms) || options.MaximumIcpRms <= 0 ||
            options.MaximumOverlapVoxels < 1000)
            throw new ArgumentOutOfRangeException(nameof(options), "ICP and overlap-deduplication parameters are invalid.");
    }
}
