using System;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ExpertNormCAD.Core;
using Microsoft.Data.Sqlite;
using OpenCvSharp;
using ExpertNormCAD.Engines;

namespace ExpertNormCAD.Core;

/// <summary>
/// Runs the global graph preflight before any per-block mapper. It persists every
/// source frame, generates six candidate channels, performs COLMAP matching and
/// two-view verification, computes triangulation angles, evaluates the graph gate,
/// and creates the Primary/Context compute plan.
/// </summary>
public static class Hce600GlobalGraphPreflight
{
    private const int CandidateTopUpBatchSize = 4000;
    private const int BlockExhaustivePairBatchSize = 4000;
    public sealed record TaskInput(string Name, string Directory, IReadOnlyList<string> Images,
        string BaseId, string CoordinateShiftId);

    public sealed record Result(
        string RunId, string Workspace, string DatabasePath, string ColmapDatabasePath, string ReportPath,
        string FramesCsv, string EdgesCsv, string IsolatedCsv,
        int SourceFrameCount, int ValidFrameCount, int ExcludedFrameCount,
        int CandidatePairCount, int CandidateRecordCount, int VerifiedPairCount,
        Hce600GlobalGraphPartitioner.GateMetrics Gate,
        Hce600PooledBlockPlanner.Plan Plan);

    private sealed record CameraInfo(int Model, double Fx, double Fy, double Cx, double Cy,
        double K1, double K2, double P1, double P2,
        double K3, double K4, double K5, double K6, bool Supported);
    private sealed record Geometry(int Config, int Inliers, int Matches, double? Angle);
    private sealed record ImageInfo(long Id, string Name, long CameraId);

    public static async Task<Result> RunAsync(
        string colmap, string outputRoot,
        IReadOnlyList<Hce600GlobalGraphStore.FrameRecord> allFrameRecords,
        IReadOnlyList<Hce600PooledBlockPlanner.Frame> validFrames,
        IReadOnlyList<TaskInput> taskInputs,
        IReadOnlyDictionary<string, (string TaskName, string RelativePath)> frameSourceMap,
        IReadOnlyList<Hce600GlobalGraphStore.TrackInput> trackInputs,
        int maxFeatures, int threads, CancellationToken token,
        IProgress<string>? progress = null)
    {
        SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "Global Graph: вход в RunAsync", metrics: new Dictionary<string,string> { ["Output_Root"] = outputRoot ?? string.Empty, ["COLMAP"] = colmap ?? string.Empty, ["Source_Frames"] = allFrameRecords?.Count.ToString(CultureInfo.InvariantCulture) ?? "null", ["Valid_Frames"] = validFrames?.Count.ToString(CultureInfo.InvariantCulture) ?? "null" });
        ArgumentNullException.ThrowIfNull(allFrameRecords);
        ArgumentNullException.ThrowIfNull(validFrames);
        threads = Hce600LaptopComputePolicy.ClampColmapThreads(threads, AppSettingsManager.Current.Hce600BalancedModeEnabled);
        // pHash/edge retrieval runs in-process, so constrain OpenCV's own worker pool too.
        Cv2.SetNumThreads(threads);
        ArgumentNullException.ThrowIfNull(taskInputs);
        ArgumentNullException.ThrowIfNull(frameSourceMap);
        if (allFrameRecords.Count == 0 || validFrames.Count == 0)
            throw new InvalidDataException("Global graph preflight has no source or valid frames.");

        string runId = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture)
            + "_" + Guid.NewGuid().ToString("N")[..8];
        string runRoot = Path.Combine(outputRoot, "_GLOBAL_GRAPH_RUNS", runId);
        Directory.CreateDirectory(runRoot);
        string databasePath = Path.Combine(runRoot, "hce600_global_graph.sqlite");
        int nativePathLength = Math.Max(databasePath.Length, Path.GetFullPath(colmap).Length);
        if (nativePathLength > 220)
        {
            string warning = $"HCE600: путь к рабочей БД/COLMAP для нативного процесса имеет {nativePathLength} символов (>220); возможен риск Windows MAX_PATH. Рекомендуется более короткий корневой каталог результатов.";
            progress?.Report(warning);
            SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "Предупреждение о длине нативного пути", metrics: new Dictionary<string,string> { ["Warning"] = warning, ["COLMAP_Path_Length"] = Path.GetFullPath(colmap).Length.ToString(CultureInfo.InvariantCulture), ["Database_Path_Length"] = databasePath.Length.ToString(CultureInfo.InvariantCulture), ["Database_Path"] = databasePath, ["COLMAP_Path"] = Path.GetFullPath(colmap) });
        }
        string reportPath = Path.Combine(runRoot, "HCE600_GLOBAL_GRAPH_GATE.txt");
        string framesCsv = Path.Combine(runRoot, "HCE600_GLOBAL_GRAPH_FRAMES.csv");
        string edgesCsv = Path.Combine(runRoot, "HCE600_GLOBAL_GRAPH_EDGES.csv");
        string isolatedCsv = Path.Combine(runRoot, "HCE600_GLOBAL_GRAPH_ISOLATED_FRAMES.csv");

        var started = DateTime.UtcNow;
        using var store = new Hce600GlobalGraphStore(databasePath);
        if (!string.Equals(store.JournalMode, "wal", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Global graph SQLite did not enter WAL mode.");

        store.UpsertFrames(allFrameRecords);
        var trackDirections = Hce600GlobalGraphStore.CalculateTrackDirections(trackInputs);
        var trackByFrame = trackDirections.ToDictionary(x => x.FrameId, StringComparer.Ordinal);
        var sourceIndexByFrame = allFrameRecords.ToDictionary(x => x.FrameId, x => x.SourceCaptureIndex,
            StringComparer.Ordinal);
        var graphFrames = validFrames.Select(frame =>
        {
            string id = Hce600GlobalGraphStore.CreateStableFrameId(frame.TaskName, frame.RelativePath);
            trackByFrame.TryGetValue(id, out var track);
            return new Hce600GlobalGraphCandidateBuilder.Frame(
                id, frame.TaskName, sourceIndexByFrame.TryGetValue(id, out int sourceIndex) ? sourceIndex : 0,
                frame.E, frame.N, frame.H, frame.Yaw, track?.AzimuthDeg);
        }).ToArray();

        // Build the deterministic COLMAP task namespace before either fresh processing
        // or resume validation. The same mapping is required to resolve stored geometry.
        var turningTimer = Stopwatch.StartNew();
        SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "EvaluateTurns: старт", metrics: new Dictionary<string,string> { ["Frames"] = graphFrames.Length.ToString(CultureInfo.InvariantCulture) });
        progress?.Report($"EvaluateTurns: анализ разворотов для {graphFrames.Length:N0} кадров.");
        var turningEvents = Hce600GlobalGraphCandidateBuilder.DetectInPlaceTurningEvents(
            graphFrames, maxDisplacementMeters: 1.5,
            minimumAccumulatedYawDegrees: 300.0, maxEventFrames: 48);
        turningTimer.Stop();
        SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "EvaluateTurns: финиш", metrics: new Dictionary<string,string> { ["Turning_Events"] = turningEvents.Count.ToString(CultureInfo.InvariantCulture), ["Elapsed_Seconds"] = turningTimer.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture) });
        progress?.Report($"EvaluateTurns: найдено разворотов={turningEvents.Count:N0}; {turningTimer.Elapsed.TotalSeconds:F1} с.");
        var taskMap = taskInputs.ToDictionary(x => x.Name, StringComparer.OrdinalIgnoreCase);
        var featureTasks = validFrames.GroupBy(x => x.TaskName, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                TaskInput task = taskMap[g.Key];
                string[] images = g.OrderBy(x => task.Images.IndexOfPath(x.FullPath))
                    .Select(x => x.FullPath).ToArray();
                return new Hce600InterTaskGraphPipeline.TaskInput(
                    task.Name, task.Directory, images, task.BaseId, task.CoordinateShiftId);
            }).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        var pipelineSourceMap = frameSourceMap;

        progress?.Report($"Global Graph: визуальный поиск для {graphFrames.Length:N0} пригодных кадров.");
        var frameIdByVirtual = BuildVirtualImageMap(featureTasks, frameSourceMap);
        var reusable = TryLoadReusableRun(outputRoot, runRoot, allFrameRecords, frameIdByVirtual, progress);
        var candidateOptions = new Hce600GlobalGraphCandidateBuilder.Options(
            MaximumCrossImageTaskGraph: AppSettingsManager.Current.Hce600MaximumCrossImageTaskGraphEnabled);
        IReadOnlyList<Hce600GlobalGraphStore.CandidateEdgeRecord> candidates;
        IReadOnlyList<Hce600GlobalGraphCandidateBuilder.VisualCandidate> visualCandidates;
        if (reusable is not null)
        {
            // Resume the expensive SIFT database, but do not freeze its old candidate
            // inventory: rebuild the current deterministic candidate channels and top
            // up only pairs that have no two_view_geometries row in a safe DB snapshot.
            visualCandidates = Hce600GlobalVisualRetrieval.BuildCandidates(
                validFrames.Select(frame => new Hce600GlobalVisualRetrieval.ImageInput(
                    Hce600GlobalGraphStore.CreateStableFrameId(frame.TaskName, frame.RelativePath),
                    frame.FullPath, frame.H)), neighborsPerImage: 8);
            var freshCandidates = Hce600GlobalGraphCandidateBuilder.Build(
                graphFrames, visualCandidates, turningEvents, candidateOptions);
            candidates = MergeCandidateRecords(reusable.Candidates, freshCandidates);
            progress?.Report($"Global Graph: reuse SIFT базы; старых candidates={reusable.Candidates.Count:N0}; новых/обновлённых={freshCandidates.Count:N0}; union={candidates.Count:N0}; межзадачный граф={(candidateOptions.MaximumCrossImageTaskGraph ? "МАКСИМАЛЬНЫЙ exhaustive 55 м" : $"сбалансированный 48 м / квота {candidateOptions.BalancedCrossImageTaskNeighborQuota}")}.");
        }
        else
        {
            visualCandidates = Hce600GlobalVisualRetrieval.BuildCandidates(
                validFrames.Select(frame => new Hce600GlobalVisualRetrieval.ImageInput(
                    Hce600GlobalGraphStore.CreateStableFrameId(frame.TaskName, frame.RelativePath),
                    frame.FullPath, frame.H)), neighborsPerImage: 8);
            candidates = Hce600GlobalGraphCandidateBuilder.Build(graphFrames, visualCandidates, turningEvents, candidateOptions);
        }
        candidates = CanonicalizeCandidateRecords(candidates);
        SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "CandidateEdges: запись начата", metrics: new Dictionary<string,string> { ["Database"] = databasePath, ["Candidates"] = candidates.Count.ToString(CultureInfo.InvariantCulture) });
        int insertedCandidates = store.InsertCandidateEdges(candidates);
        SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "CandidateEdges: запись завершена", metrics: new Dictionary<string,string> { ["Database"] = databasePath, ["Persisted"] = insertedCandidates.ToString(CultureInfo.InvariantCulture), ["Expected"] = candidates.Count.ToString(CultureInfo.InvariantCulture) });
        if (insertedCandidates != candidates.Count)
            throw new InvalidDataException($"Global graph candidate persistence mismatch: persisted={insertedCandidates}; canonical_unique={candidates.Count}.");

        var frameById = validFrames.ToDictionary(
            x => Hce600GlobalGraphStore.CreateStableFrameId(x.TaskName, x.RelativePath),
            StringComparer.Ordinal);
        string commonDatabasePath;
        if (reusable is not null)
        {
            commonDatabasePath = Path.Combine(runRoot, "_IMAGE_TASK_GRAPH", "database.db");
            SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "Top-Up: переход к копированию SIFT базы", metrics: new Dictionary<string,string> { ["Source_DB"] = reusable.CommonDatabasePath, ["Destination_DB"] = commonDatabasePath, ["Run_Root"] = runRoot });
            await RunIncrementalCandidateTopUpAsync(colmap, reusable.CommonDatabasePath,
                commonDatabasePath, runRoot, candidates, frameIdByVirtual, threads, token, progress)
                .ConfigureAwait(false);
        }
        else
        {
            progress?.Report($"Global Graph: COLMAP CPU feature extraction и geometric verification ({candidates.Select(x => PairKey(x.FrameIdA, x.FrameIdB)).Distinct().Count():N0} уникальных пар).");
            var colmapRun = await Hce600InterTaskGraphPipeline.RunAsync(
                colmap, runRoot, featureTasks,
                Array.Empty<Hce600TaskPairCandidateBuilder.ImagePosition>(),
                maxFeatures, threads, token, progress, runRoot,
                candidates, pipelineSourceMap).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(colmapRun.CommonDatabasePath) ||
                !File.Exists(colmapRun.CommonDatabasePath))
                throw new InvalidDataException("COLMAP global feature database was not produced; mapper is blocked.");
            commonDatabasePath = colmapRun.CommonDatabasePath;
        }

        var geometryTimer = Stopwatch.StartNew();
        SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "ReadVerifiedGeometry: старт", metrics: new Dictionary<string,string> { ["COLMAP_DB"] = commonDatabasePath, ["Candidates"] = candidates.Count.ToString(CultureInfo.InvariantCulture) });
        progress?.Report($"ReadVerifiedGeometry: старт; кандидатов={candidates.Count:N0}.");
        var geometryByPair = ReadVerifiedGeometry(commonDatabasePath, candidates, frameIdByVirtual, frameById, token, progress);
        geometryTimer.Stop();
        SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "ReadVerifiedGeometry: финиш", metrics: new Dictionary<string,string> { ["Geometry_Pairs"] = geometryByPair.Count.ToString(CultureInfo.InvariantCulture), ["Elapsed_Seconds"] = geometryTimer.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture) });
        progress?.Report($"ReadVerifiedGeometry: завершено за {geometryTimer.Elapsed.TotalSeconds:F1} с; геометрий={geometryByPair.Count:N0}.");

        var candidateGroups = candidates.GroupBy(x => PairKey(x.FrameIdA, x.FrameIdB), StringComparer.Ordinal)
            .ToArray();
        var gateEdges = new List<Hce600GlobalGraphPartitioner.GateEdge>(candidateGroups.Length);
        var verifiedRecords = new List<Hce600GlobalGraphStore.VerifiedEdgeRecord>(candidateGroups.Length);
        var candidateStatusUpdates = new List<Hce600GlobalGraphStore.CandidateEdgeStatusUpdate>(candidates.Count);
        var candidateEdgeIdIndex = store.LoadCandidateEdgeIdIndex();
        var canonicalByPair = new Dictionary<string, Hce600GlobalGraphStore.CandidateEdgeRecord>(StringComparer.Ordinal);
        string verificationRunId = runId + "-COLMAP";
        foreach (var group in candidateGroups)
        {
            token.ThrowIfCancellationRequested();
            string pair = group.Key;
            var canonical = group.OrderBy(x => ChannelPriority(x.Channel))
                .ThenByDescending(x => x.IsProtected).First();
            canonicalByPair[pair] = canonical;
            Geometry? geometry = geometryByPair.TryGetValue(pair, out var measured) ? measured : null;
            int inliers = geometry?.Inliers ?? 0;
            int? config = geometry?.Config;
            double? baseline = PositionDistance(frameById[canonical.FrameIdA], frameById[canonical.FrameIdB]);
            double? angle = geometry?.Angle;
            int matches = geometry?.Matches ?? 0;
            double ratio = matches > 0 ? inliers / (double)matches : 0;
            bool angleOk = config == 2 && angle.HasValue && double.IsFinite(angle.Value) && angle.Value >= 3.0;
            bool baselineOk = baseline.HasValue && baseline.Value >= 2.0 && baseline.Value <= 15.0;
            string geometryStatus = inliers <= 0 ? "NO_INLIERS" :
                config switch
                {
                    1 => "DEGENERATE",
                    3 => inliers >= 15 ? "UNCALIBRATED_FUNDAMENTAL_CONNECTIVITY" : "FUNDAMENTAL_BELOW_15_INLIERS",
                    4 => "PLANAR",
                    5 => "PANORAMIC",
                    6 => "PLANAR_OR_PANORAMIC",
                    2 when !angle.HasValue => "CALIBRATED_ANGLE_UNAVAILABLE",
                    2 when angle.Value < 3.0 => "CALIBRATED_LOW_PARALLAX",
                    2 => "GEOMETRY_VALID",
                    _ => "VERIFICATION_ERROR"
                };
            if (!candidateEdgeIdIndex.TryGetValue(CandidateLookupKey(canonical.FrameIdA,
                canonical.FrameIdB, canonical.Channel, canonical.AlgorithmVersion), out long candidateId))
                throw new InvalidDataException("Canonical candidate edge was not persisted in the bulk ID index.");
            verifiedRecords.Add(new Hce600GlobalGraphStore.VerifiedEdgeRecord(
                candidateId, verificationRunId, config, inliers, matches, ratio,
                baseline, angle, null, geometryStatus, angleOk,
                angleOk && baselineOk, angleOk && baselineOk, DateTime.UtcNow));

            foreach (var edge in group)
            {
                if (!candidateEdgeIdIndex.TryGetValue(CandidateLookupKey(edge.FrameIdA,
                    edge.FrameIdB, edge.Channel, edge.AlgorithmVersion), out long edgeId))
                    throw new InvalidDataException("Candidate edge disappeared from the bulk ID index.");
                candidateStatusUpdates.Add(new Hce600GlobalGraphStore.CandidateEdgeStatusUpdate(
                    edgeId, inliers > 0 ? "VERIFIED" : "REJECTED",
                    inliers > 0 ? null : "COLMAP produced no verified inlier geometry for this pair."));
            }
            gateEdges.Add(new Hce600GlobalGraphPartitioner.GateEdge(
                canonical.FrameIdA, canonical.FrameIdB, inliers, config, baseline, angle));
        }
        store.InsertVerifiedEdges(verifiedRecords, candidateStatusUpdates);

        var gateFrames = graphFrames.Select(x =>
            new Hce600GlobalGraphPartitioner.GateFrame(
                x.FrameId, x.ImageTaskId, x.CaptureIndex, x.Easting, x.Northing)).ToArray();
        var gateTimer = Stopwatch.StartNew();
        SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "EvaluateGate: старт", metrics: new Dictionary<string,string> { ["Frames"] = gateFrames.Length.ToString(CultureInfo.InvariantCulture), ["Edges"] = gateEdges.Count.ToString(CultureInfo.InvariantCulture) });
        progress?.Report($"EvaluateGate: старт; кадров={gateFrames.Length:N0}; рёбер={gateEdges.Count:N0}.");
        var gate = Hce600GlobalGraphPartitioner.EvaluateGate(gateFrames, gateEdges, candidateGroups.Length,
            cancellationToken: token,
            progress: message => { progress?.Report(message); SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "EvaluateGate: прогресс", metrics: new Dictionary<string,string> { ["Detail"] = message }); },
            maxDegreeOfParallelism: threads);
        gateTimer.Stop();
        SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "EvaluateGate: финиш", metrics: new Dictionary<string,string> { ["Passed"] = gate.Passed.ToString(), ["Components"] = gate.ConnectedComponents.ToString(CultureInfo.InvariantCulture), ["Elapsed_Seconds"] = gateTimer.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture) });
        progress?.Report($"EvaluateGate: завершено за {gateTimer.Elapsed.TotalSeconds:F1} с; компонентов={gate.ConnectedComponents:N0}.");
        var turnGroupByFrame = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var turn in turningEvents)
            foreach (string id in turn.FrameIds)
                turnGroupByFrame.TryAdd(id, turn.EventId);
        var partitionFrames = graphFrames.Select(x => new Hce600GlobalGraphPartitioner.GraphFrame(
            x.FrameId, x.ImageTaskId, x.CaptureIndex,
            turnGroupByFrame.TryGetValue(x.FrameId, out string? group) ? group : null)).ToArray();
        var partitionEdges = new List<Hce600GlobalGraphPartitioner.GraphEdge>();
        foreach (var edge in gateEdges.Where(x =>
            Hce600GlobalGraphPartitioner.IsConnectivityEligibleEdge(x)))
        {
            string pair = PairKey(edge.FrameA, edge.FrameB);
            var candidate = canonicalByPair[pair];
            double ratio = Math.Min(1.0, edge.InlierCount / 500.0);
            double angleWeight = edge.TriangulationAngleDeg.HasValue && double.IsFinite(edge.TriangulationAngleDeg.Value)
                ? Math.Sin(Math.Clamp(edge.TriangulationAngleDeg.Value, 0.0, 89.0) * Math.PI / 180.0)
                : 0.05;
            double channelWeight = candidate.Channel switch
            {
                "TURNING" => 2.0,
                "VISUAL_RETRIEVAL" => 1.8,
                "RETURN_LOOP" => 1.6,
                "SPATIAL" => 1.3,
                _ => 1.0
            };
            partitionEdges.Add(new Hce600GlobalGraphPartitioner.GraphEdge(
                edge.FrameA, edge.FrameB,
                Math.Max(0.1, Math.Log(1 + edge.InlierCount) * Math.Max(0.05, ratio) *
                    Math.Max(0.05, angleWeight) * channelWeight),
                candidate.Channel, true, candidate.IsProtected));
        }
        var partitionTimer = Stopwatch.StartNew();
        SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "BuildBlockAssignments: старт", metrics: new Dictionary<string,string> { ["Frames"] = partitionFrames.Length.ToString(CultureInfo.InvariantCulture), ["Edges"] = partitionEdges.Count.ToString(CultureInfo.InvariantCulture) });
        progress?.Report($"BuildBlockAssignments: старт; кадров={partitionFrames.Length:N0}; рёбер={partitionEdges.Count:N0}.");
        var partition = Hce600GlobalGraphPartitioner.Build(partitionFrames, partitionEdges, 475, token,
            message => { progress?.Report(message); SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "BuildBlockAssignments: прогресс", metrics: new Dictionary<string,string> { ["Detail"] = message }); }, threads);
        partitionTimer.Stop();
        SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "BuildBlockAssignments: финиш", metrics: new Dictionary<string,string> { ["Blocks"] = partition.Blocks.Count.ToString(CultureInfo.InvariantCulture), ["Assignments"] = partition.Assignments.Count.ToString(CultureInfo.InvariantCulture), ["Elapsed_Seconds"] = partitionTimer.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture) });
        progress?.Report($"BuildBlockAssignments: завершено за {partitionTimer.Elapsed.TotalSeconds:F1} с; блоков={partition.Blocks.Count:N0}.");

        var frameKeyById = validFrames.ToDictionary(
            x => Hce600GlobalGraphStore.CreateStableFrameId(x.TaskName, x.RelativePath),
            Hce600PooledBlockPlanner.FrameKey, StringComparer.Ordinal);
        var pooledBlocks = partition.Blocks.Select((block, index) =>
            new Hce600PooledBlockPlanner.Block(
                "GLOBAL/" + block.BlockId,
                "GLOBAL", -1, -1, 0, 0,
                block.Primary.Select(id => frameKeyById[id]).ToArray(),
                block.Context.Select(id => frameKeyById[id]).ToArray(),
                block.Primary.Count == 0)).ToArray();
        var owners = partition.PrimaryOwners.ToDictionary(
            x => frameKeyById[x.Key], x => "GLOBAL/" + x.Value, StringComparer.OrdinalIgnoreCase);
        var warnings = partition.Warnings.ToList();
        if (!gate.Passed) warnings.AddRange(gate.FailedRules.Select(x => "GATE: " + x));
        var plan = new Hce600PooledBlockPlanner.Plan(pooledBlocks, owners, warnings);

        var assignmentRunId = runId + "-PARTITION";
        // BlockAssignments.boundary_edge_id references VerifiedEdges.verified_edge_id,
        // not CandidateEdges.candidate_edge_id. Resolve the FK in the correct ID domain.
        var edgeIdByKey = new Dictionary<string, long>(StringComparer.Ordinal);
        var verifiedIdByCandidate = store.LoadVerifiedEdgeIdIndex(verificationRunId);
        foreach (var group in candidateGroups)
        {
            token.ThrowIfCancellationRequested();
            var c = canonicalByPair[group.Key];
            if (!candidateEdgeIdIndex.TryGetValue(CandidateLookupKey(c.FrameIdA, c.FrameIdB, c.Channel, c.AlgorithmVersion), out long candidateId)) continue;
            if (verifiedIdByCandidate.TryGetValue(candidateId, out long verifiedId)) edgeIdByKey[group.Key] = verifiedId;
        }
        SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "BlockAssignments: bulk FK index готов", metrics: new Dictionary<string,string> { ["Pairs"] = candidateGroups.Length.ToString(CultureInfo.InvariantCulture), ["Verified_FK_Ids"] = edgeIdByKey.Count.ToString(CultureInfo.InvariantCulture) });
        var assignments = partition.Assignments.Select(a =>
        {
            long? boundary = null;
            if (!string.IsNullOrWhiteSpace(a.BoundaryEdgeKey) &&
                edgeIdByKey.TryGetValue(a.BoundaryEdgeKey, out long edgeId)) boundary = edgeId;
            return new Hce600GlobalGraphStore.BlockAssignmentRecord(
                a.FrameId, "GLOBAL/" + a.BlockId, a.Role, a.Reason,
                a.AnchorFrameId, boundary, assignmentRunId);
        }).ToArray();
        var assignmentTimer = Stopwatch.StartNew();
        SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "BlockAssignments SQLite: старт", metrics: new Dictionary<string,string> { ["Rows"] = assignments.Length.ToString(CultureInfo.InvariantCulture), ["Database"] = databasePath });
        int savedAssignments = store.ReplaceBlockAssignments(assignmentRunId, assignments, token,
            message => { progress?.Report(message); SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "BlockAssignments SQLite: прогресс", metrics: new Dictionary<string,string> { ["Detail"] = message }); });
        assignmentTimer.Stop();
        SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "BlockAssignments SQLite: финиш", metrics: new Dictionary<string,string> { ["Saved"] = savedAssignments.ToString(CultureInfo.InvariantCulture), ["Elapsed_Seconds"] = assignmentTimer.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture) });
        progress?.Report($"BlockAssignments SQLite: сохранено {savedAssignments:N0} строк за {assignmentTimer.Elapsed.TotalSeconds:F1} с.");
        store.InsertProcessingRecord(new Hce600GlobalGraphStore.ProcessingRecord(
            runId, "GLOBAL_GRAPH", null, "PREFLIGHT", gate.Passed ? "SUCCESS" : "FAILED",
            started, DateTime.UtcNow, null, null, allFrameRecords.Count,
            gateFrames.Length, JsonSerializer.Serialize(new
            {
                gate, candidateRecords = candidates.Count, candidatePairs = candidateGroups.Length,
                turningEvents = turningEvents.Count, visualCandidates = visualCandidates.Count,
                colmapDatabase = commonDatabasePath, reusedColmapDatabase = reusable is not null, planBlocks = pooledBlocks.Length
            }), gate.Passed ? null : string.Join("; ", gate.FailedRules)));

        var reportTimer = Stopwatch.StartNew();
        SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "WriteReports: старт", metrics: new Dictionary<string,string> { ["Frames"] = allFrameRecords.Count.ToString(CultureInfo.InvariantCulture), ["Candidate_Records"] = candidates.Count.ToString(CultureInfo.InvariantCulture), ["Unique_Pairs"] = gateEdges.Count.ToString(CultureInfo.InvariantCulture) });
        progress?.Report($"WriteReports: старт; кандидатов={candidates.Count:N0}; пар={gateEdges.Count:N0}.");
        WriteReports(runId, allFrameRecords, candidates, gateEdges, gate, partition, frameById, frameKeyById, framesCsv, edgesCsv, isolatedCsv, reportPath, visualCandidates.Count, turningEvents.Count, commonDatabasePath, pooledBlocks.Length, token, progress);
        reportTimer.Stop();
        SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "WriteReports: финиш", metrics: new Dictionary<string,string> { ["Elapsed_Seconds"] = reportTimer.Elapsed.TotalSeconds.ToString("F1", CultureInfo.InvariantCulture), ["Frames_CSV"] = framesCsv, ["Edges_CSV"] = edgesCsv });
        progress?.Report($"WriteReports: завершено за {reportTimer.Elapsed.TotalSeconds:F1} с.");

        var currentPointer = Path.Combine(outputRoot, "_PROCESS_QUEUE", "hce600_global_graph_current.json");
        Directory.CreateDirectory(Path.GetDirectoryName(currentPointer)!);
        File.WriteAllText(currentPointer, JsonSerializer.Serialize(new
        {
            runId,
            databasePath = Path.GetRelativePath(outputRoot, databasePath),
            colmapDatabasePath = Path.GetRelativePath(outputRoot, commonDatabasePath),
            reportPath = Path.GetRelativePath(outputRoot, reportPath),
            gatePassed = gate.Passed,
            createdUtc = DateTime.UtcNow
        }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

        // Point the diagnostics collector at this exact run, including failed-gate runs.
        // The existing graph DB and COLMAP DB remain immutable inputs to a later Resume/Top-Up.
        try
        {
            string latestManifest = Path.Combine(AppDomain.CurrentDomain.BaseDirectory,
                "SessionLogs", "HCE600", "latest-run.json");
            Directory.CreateDirectory(Path.GetDirectoryName(latestManifest)!);
            string temporaryManifest = latestManifest + ".tmp";
            var latestRun = new
            {
                schema = "HCE600_GLOBAL_GRAPH_RUN_V2",
                createdUtc = DateTime.UtcNow,
                outputRoot = Path.GetFullPath(outputRoot),
                runId,
                runRoot = Path.GetFullPath(runRoot),
                reportPath = Path.GetFullPath(reportPath),
                framesCsvPath = Path.GetFullPath(framesCsv),
                edgesCsvPath = Path.GetFullPath(edgesCsv),
                isolatedCsvPath = Path.GetFullPath(isolatedCsv),
                graphDatabasePath = Path.GetFullPath(databasePath),
                colmapDatabasePath = Path.GetFullPath(commonDatabasePath),
                gatePassed = gate.Passed
            };
            File.WriteAllText(temporaryManifest,
                JsonSerializer.Serialize(latestRun, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));
            File.Move(temporaryManifest, latestManifest, true);
            SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "Latest run manifest updated",
                metrics: new Dictionary<string,string> { ["Manifest"] = latestManifest, ["RunId"] = runId });
        }
        catch (Exception ex)
        {
            SessionBlackBoxLogger.LogWarning("HCE600 / Global Graph",
                "Не удалось обновить latest-run.json для диагностического ZIP: " + ex);
        }

        progress?.Report($"Global Graph gate: {(gate.Passed ? "PASS" : "FAIL")}; valid={gate.FrameCount:N0}; " +
            $"candidates={gate.CandidateCount:N0}; verified={gate.VerifiedPairCount:N0}; " +
            $"connectivity={gate.ConnectivityPairCount:N0} (config3 Fundamental={gate.FundamentalConnectivityPairCount:N0}); " +
            $"config2={gate.Config2PairCount:N0}; strict-angle interpass={gate.InterpassConfig2Pairs:N0}; " +
            $"main component={gate.LargestComponentShare:P1}; report={reportPath}");

        return new Result(runId, runRoot, databasePath, commonDatabasePath, reportPath, framesCsv, edgesCsv,
            isolatedCsv, allFrameRecords.Count, gate.FrameCount,
            allFrameRecords.Count - gate.FrameCount, candidateGroups.Length, candidates.Count,
            gate.VerifiedPairCount, gate, plan);
    }

    private static Dictionary<string, Geometry> ReadVerifiedGeometry(
        string databasePath,
        IReadOnlyList<Hce600GlobalGraphStore.CandidateEdgeRecord> candidates,
        IReadOnlyDictionary<string, string> frameIdByVirtual,
        IReadOnlyDictionary<string, Hce600PooledBlockPlanner.Frame> frameById,
        CancellationToken token, IProgress<string>? progress = null)
    {
        var result = new Dictionary<string, Geometry>(StringComparer.Ordinal);
        var stageTimer = Stopwatch.StartNew();
        long lastHeartbeat = DateTime.UtcNow.Ticks;
        void Heartbeat(string stage, int count)
        {
            long now = DateTime.UtcNow.Ticks, previous = Interlocked.Read(ref lastHeartbeat);
            if (now - previous < TimeSpan.FromSeconds(5).Ticks ||
                Interlocked.CompareExchange(ref lastHeartbeat, now, previous) != previous) return;
            string message = $"ReadVerifiedGeometry: {stage}; processed={count:N0}; elapsed={stageTimer.Elapsed.TotalSeconds:F0}s.";
            progress?.Report(message);
            SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "ReadVerifiedGeometry: progress",
                metrics: new Dictionary<string,string> { ["Stage"] = stage, ["Processed"] = count.ToString(CultureInfo.InvariantCulture), ["Elapsed_Seconds"] = stageTimer.Elapsed.TotalSeconds.ToString("F0", CultureInfo.InvariantCulture) });
        }
        // Also tolerate callers that accidentally pass a connection string.
        var connectionString = BuildColmapConnectionStringBuilder(databasePath,
            SqliteOpenMode.ReadOnly, includePrivateCache: true).ToString();
        using var connection = new SqliteConnection(connectionString);
        connection.Open();

        var virtualByFrame = frameIdByVirtual.ToDictionary(x => x.Value, x => x.Key, StringComparer.Ordinal);
        var images = new Dictionary<long, ImageInfo>();
        var imageIdByName = new Dictionary<string, long>(StringComparer.Ordinal);
        var cameraById = new Dictionary<long, CameraInfo>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT image_id,name,camera_id FROM images";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var image = new ImageInfo(reader.GetInt64(0),
                    reader.GetString(1).Replace('\\', '/'), reader.GetInt64(2));
                images[image.Id] = image;
                imageIdByName[image.Name] = image.Id;
                if ((images.Count & 1023) == 0) { token.ThrowIfCancellationRequested(); Heartbeat("images", images.Count); }
            }
        }
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT camera_id,model,params FROM cameras";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                cameraById[reader.GetInt64(0)] = ParseCamera(reader.GetInt32(1), (byte[])reader[2]);
            }
        }

        var pairToIds = new Dictionary<long, (string Key, long A, long B)>();
        int mappedPairCount = 0;
        foreach (var group in candidates.GroupBy(x => PairKey(x.FrameIdA, x.FrameIdB)))
        {
            if ((++mappedPairCount & 1023) == 0) { token.ThrowIfCancellationRequested(); Heartbeat("pair-id mapping", mappedPairCount); }
            var c = group.First();
            if (!virtualByFrame.TryGetValue(c.FrameIdA, out string? virtualA) ||
                !virtualByFrame.TryGetValue(c.FrameIdB, out string? virtualB))
                continue;
            if (!imageIdByName.TryGetValue(virtualA, out long idA) ||
                !imageIdByName.TryGetValue(virtualB, out long idB)) continue;
            long low = Math.Min(idA, idB), high = Math.Max(idA, idB);
            long pairId = BuildColmapPairId(idA, idB);
            pairToIds[pairId] = (group.Key, low, high);
        }

        var matchCounts = new Dictionary<long, int>(pairToIds.Count);
        var geometryRows = new Dictionary<long, (int Rows, byte[] Data, int Config, byte[] E)>();

        // The source COLMAP database stays read-only. Requested IDs are staged in
        // TEMP tables so SQLite can seek by the tables' primary-key indexes instead
        // of scanning and materializing unrelated geometry/keypoint BLOBs.
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "CREATE TEMP TABLE RequestedPairs(pair_id INTEGER PRIMARY KEY);";
            command.ExecuteNonQuery();
        }
        using (var tx = connection.BeginTransaction())
        using (var command = connection.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = "INSERT OR IGNORE INTO RequestedPairs(pair_id) VALUES($id);";
            var parameter = command.Parameters.Add("$id", SqliteType.Integer);
            command.Prepare();
            int inserted = 0;
            foreach (long pairId in pairToIds.Keys)
            {
                if ((++inserted & 4095) == 0) token.ThrowIfCancellationRequested();
                parameter.Value = pairId;
                command.ExecuteNonQuery();
            }
            tx.Commit();
        }
        using (var command = connection.CreateCommand())
        {
            command.CommandText = @"SELECT m.pair_id,m.rows FROM matches AS m
 WHERE m.pair_id IN (SELECT pair_id FROM RequestedPairs);";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                matchCounts[reader.GetInt64(0)] = reader.GetInt32(1);
                Heartbeat("matches", matchCounts.Count);
            }
        }
        using (var command = connection.CreateCommand())
        {
            command.CommandText = @"SELECT g.pair_id,g.rows,g.data,g.config,g.E FROM two_view_geometries AS g
 WHERE g.pair_id IN (SELECT pair_id FROM RequestedPairs);";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                long id = reader.GetInt64(0);
                geometryRows[id] = (reader.GetInt32(1), ReadNullableBlob(reader, 2),
                    reader.GetInt32(3), ReadNullableBlob(reader, 4));
                Heartbeat("two_view_geometries", geometryRows.Count);
            }
        }
        var requiredKeypointIds = geometryRows
            .Where(x => x.Value.Config == 2 && x.Value.Rows > 0 && x.Value.E.Length == 9 * sizeof(double))
            .SelectMany(x => new[] { pairToIds[x.Key].A, pairToIds[x.Key].B }).ToHashSet();
        var keypoints = new Dictionary<long, (int Rows, int Cols, byte[] Data)>(requiredKeypointIds.Count);
        if (requiredKeypointIds.Count > 0)
        {
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "CREATE TEMP TABLE RequestedImages(image_id INTEGER PRIMARY KEY);";
                command.ExecuteNonQuery();
            }
            using (var tx = connection.BeginTransaction())
            using (var command = connection.CreateCommand())
            {
                command.Transaction = tx;
                command.CommandText = "INSERT OR IGNORE INTO RequestedImages(image_id) VALUES($id);";
                var parameter = command.Parameters.Add("$id", SqliteType.Integer);
                command.Prepare();
                int inserted = 0;
                foreach (long imageId in requiredKeypointIds)
                {
                    if ((++inserted & 1023) == 0) token.ThrowIfCancellationRequested();
                    parameter.Value = imageId;
                    command.ExecuteNonQuery();
                }
                tx.Commit();
            }
            using var keypointQuery = connection.CreateCommand();
            keypointQuery.CommandText = @"SELECT k.image_id,k.rows,k.cols,k.data FROM keypoints AS k
 WHERE k.image_id IN (SELECT image_id FROM RequestedImages);";
            using var reader = keypointQuery.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                long id = reader.GetInt64(0);
                keypoints[id] = (reader.GetInt32(1), reader.GetInt32(2), ReadNullableBlob(reader, 3));
                Heartbeat("keypoints", keypoints.Count);
            }
        }

        int geometryPairsDone = 0;
        foreach (var pair in pairToIds)
        {
            token.ThrowIfCancellationRequested();
            if ((++geometryPairsDone & 1023) == 0) Heartbeat("triangulation angles", geometryPairsDone);
            if (!geometryRows.TryGetValue(pair.Key, out var row))
            {
                result[pair.Value.Key] = new Geometry(0, 0,
                    matchCounts.TryGetValue(pair.Key, out int m) ? m : 0, null);
                continue;
            }
            double? angle = null;
            if (row.Config == 2 && row.Rows > 0 && row.E.Length == 9 * sizeof(double) &&
                keypoints.TryGetValue(pair.Value.A, out var kp1) &&
                keypoints.TryGetValue(pair.Value.B, out var kp2) &&
                images.TryGetValue(pair.Value.A, out var im1) &&
                images.TryGetValue(pair.Value.B, out var im2) &&
                cameraById.TryGetValue(im1.CameraId, out var cam1) &&
                cameraById.TryGetValue(im2.CameraId, out var cam2))
            {
                angle = ComputeMedianTriangulationAngle(row.E, row.Data, row.Rows,
                    kp1, kp2, cam1, cam2);
            }
            result[pair.Value.Key] = new Geometry(row.Config, row.Rows,
                matchCounts.TryGetValue(pair.Key, out int raw) ? raw : 0, angle);
        }
        stageTimer.Stop();
        progress?.Report($"ReadVerifiedGeometry: завершено; пар={result.Count:N0}; {stageTimer.Elapsed.TotalSeconds:F1} с.");
        return result;
    }

    /// <summary>
    /// Encodes a COLMAP image pair using its required low-image-ID/high-image-ID order,
    /// regardless of the order in which the caller discovered the two frames.
    /// </summary>
    public static long BuildColmapPairId(long imageIdA, long imageIdB)
    {
        const long maxImageId = 2147483647L;
        if (imageIdA <= 0 || imageIdA >= maxImageId ||
            imageIdB <= 0 || imageIdB >= maxImageId || imageIdA == imageIdB)
            throw new ArgumentOutOfRangeException(nameof(imageIdA),
                "COLMAP pair IDs require two distinct positive image IDs below MAX_IMAGE_ID.");
        long low = Math.Min(imageIdA, imageIdB);
        long high = Math.Max(imageIdA, imageIdB);
        return maxImageId * low + high;
    }

    /// <summary>Reads a nullable SQLite BLOB without casting DBNull to byte[].</summary>
    public static byte[] ReadNullableBlob(SqliteDataReader reader, int ordinal)
    {
        if (reader is null) throw new ArgumentNullException(nameof(reader));
        if (ordinal < 0 || ordinal >= reader.FieldCount) throw new ArgumentOutOfRangeException(nameof(ordinal));
        return reader.IsDBNull(ordinal) ? Array.Empty<byte>() :
            reader.GetValue(ordinal) as byte[] ?? Array.Empty<byte>();
    }

    /// <summary>Regression seam for COLMAP 4.1.x Essential, match and keypoint BLOBs.</summary>
    public static double? ComputeMedianTriangulationAngleFromColmapBlobs(
        int cameraModel1, byte[] cameraParams1, int cameraModel2, byte[] cameraParams2,
        byte[] essential, byte[] matches, int rows,
        int keypointRows1, int keypointCols1, byte[] keypointData1,
        int keypointRows2, int keypointCols2, byte[] keypointData2)
    {
        ArgumentNullException.ThrowIfNull(cameraParams1);
        ArgumentNullException.ThrowIfNull(cameraParams2);
        return ComputeMedianTriangulationAngle(essential, matches, rows,
            (keypointRows1, keypointCols1, keypointData1),
            (keypointRows2, keypointCols2, keypointData2),
            ParseCamera(cameraModel1, cameraParams1), ParseCamera(cameraModel2, cameraParams2));
    }

    private static double? ComputeMedianTriangulationAngle(byte[] essential, byte[] matches, int rows,
        (int Rows, int Cols, byte[] Data) kp1, (int Rows, int Cols, byte[] Data) kp2,
        CameraInfo cam1, CameraInfo cam2)
    {
        if (!cam1.Supported || !cam2.Supported || kp1.Cols < 2 || kp2.Cols < 2 ||
            matches.Length < rows * 2 * sizeof(uint)) return null;
        var points1 = new List<Vec2f>();
        var points2 = new List<Vec2f>();
        for (int i = 0; i < rows; i++)
        {
            int offset = i * 2 * sizeof(uint);
            int ix1 = BitConverter.ToInt32(matches, offset);
            int ix2 = BitConverter.ToInt32(matches, offset + sizeof(uint));
            if (ix1 < 0 || ix1 >= kp1.Rows || ix2 < 0 || ix2 >= kp2.Rows) continue;
            double u1 = BitConverter.ToSingle(kp1.Data, (ix1 * kp1.Cols) * sizeof(float));
            double v1 = BitConverter.ToSingle(kp1.Data, (ix1 * kp1.Cols + 1) * sizeof(float));
            double u2 = BitConverter.ToSingle(kp2.Data, (ix2 * kp2.Cols) * sizeof(float));
            double v2 = BitConverter.ToSingle(kp2.Data, (ix2 * kp2.Cols + 1) * sizeof(float));
            var n1 = Undistort(u1, v1, cam1);
            var n2 = Undistort(u2, v2, cam2);
            points1.Add(new Vec2f((float)n1.X, (float)n1.Y));
            points2.Add(new Vec2f((float)n2.X, (float)n2.Y));
        }
        if (points1.Count < 8) return null;

        using var e = new Mat(3, 3, MatType.CV_64FC1);
        double[] essentialValues = DecodeEssentialMatrixValues(essential);
        Marshal.Copy(essentialValues, 0, e.Data, essentialValues.Length);
        using var p1 = new Mat(points1.Count, 1, MatType.CV_32FC2);
        using var p2 = new Mat(points2.Count, 1, MatType.CV_32FC2);
        for (int i = 0; i < points1.Count; i++)
        {
            p1.Set(i, 0, points1[i]);
            p2.Set(i, 0, points2[i]);
        }
        using var identity = Mat.Eye(3, 3, MatType.CV_64FC1).ToMat();
        using var rotation = new Mat();
        using var translation = new Mat();
        using var mask = new Mat();
        int recovered = Cv2.RecoverPose(e, p1, p2, identity, rotation, translation, mask);
        if (recovered < 8) return null;

        var angles = new List<double>(recovered);
        for (int i = 0; i < points1.Count; i++)
        {
            if (mask.At<byte>(i, 0) == 0) continue;
            Vec2f a = points1[i], b = points2[i];
            double r2x = rotation.At<double>(0, 0) * b.Item0 +
                         rotation.At<double>(1, 0) * b.Item1 + rotation.At<double>(2, 0);
            double r2y = rotation.At<double>(0, 1) * b.Item0 +
                         rotation.At<double>(1, 1) * b.Item1 + rotation.At<double>(2, 1);
            double r2z = rotation.At<double>(0, 2) * b.Item0 +
                         rotation.At<double>(1, 2) * b.Item1 + rotation.At<double>(2, 2);
            double dot = a.Item0 * r2x + a.Item1 * r2y + r2z;
            double norm1 = Math.Sqrt(a.Item0 * a.Item0 + a.Item1 * a.Item1 + 1);
            double norm2 = Math.Sqrt(r2x * r2x + r2y * r2y + r2z * r2z);
            if (norm1 <= 0 || norm2 <= 0) continue;
            double cosine = Math.Clamp(dot / (norm1 * norm2), -1.0, 1.0);
            double angle = Math.Acos(cosine) * 180.0 / Math.PI;
            if (double.IsFinite(angle)) angles.Add(angle);
        }
        if (angles.Count < 8) return null;
        angles.Sort();
        int middle = angles.Count / 2;
        return angles.Count % 2 == 0
            ? (angles[middle - 1] + angles[middle]) / 2.0 : angles[middle];
    }

    /// <summary>
    /// Decodes COLMAP's row-major 3x3 Essential matrix blob (nine IEEE-754 doubles).
    /// Kept public so the binary layout is covered by the regression suite.
    /// </summary>
    public static double[] DecodeEssentialMatrixValues(byte[] essential)
    {
        if (essential is null) throw new ArgumentNullException(nameof(essential));
        if (essential.Length != 9 * sizeof(double))
            throw new InvalidDataException("COLMAP Essential matrix must contain exactly nine doubles.");
        var values = new double[9];
        Buffer.BlockCopy(essential, 0, values, 0, essential.Length);
        if (values.Any(value => !double.IsFinite(value)))
            throw new InvalidDataException("COLMAP Essential matrix contains a non-finite value.");
        return values;
    }

    private static CameraInfo ParseCamera(int model, byte[] bytes)
    {
        if (bytes is null || bytes.Length % sizeof(double) != 0)
            return new CameraInfo(model, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, false);
        int count = bytes.Length / sizeof(double);
        var p = new double[count];
        for (int i = 0; i < count; i++) p[i] = BitConverter.ToDouble(bytes, i * sizeof(double));
        CameraInfo Create(double fx, double fy, double cx, double cy,
            double k1 = 0, double k2 = 0, double p1 = 0, double p2 = 0,
            double k3 = 0, double k4 = 0, double k5 = 0, double k6 = 0)
        {
            bool supported = fx > 0 && fy > 0 && double.IsFinite(fx) && double.IsFinite(fy) &&
                new[] { cx, cy, k1, k2, p1, p2, k3, k4, k5, k6 }.All(double.IsFinite);
            return new CameraInfo(model, fx, fy, cx, cy, k1, k2, p1, p2,
                k3, k4, k5, k6, supported);
        }
        // COLMAP camera model IDs: 0 SIMPLE_PINHOLE, 1 PINHOLE,
        // 2 SIMPLE_RADIAL, 3 RADIAL, 4 OPENCV, 6 FULL_OPENCV.
        if (model == 0 && p.Length >= 3) return Create(p[0], p[0], p[1], p[2]);
        if (model == 1 && p.Length >= 4) return Create(p[0], p[1], p[2], p[3]);
        if (model == 2 && p.Length >= 4) return Create(p[0], p[0], p[1], p[2], p[3]);
        if (model == 3 && p.Length >= 5) return Create(p[0], p[0], p[1], p[2], p[3], p[4]);
        if (model == 4 && p.Length >= 8) return Create(p[0], p[1], p[2], p[3], p[4], p[5], p[6], p[7]);
        if (model == 6 && p.Length >= 12)
            return Create(p[0], p[1], p[2], p[3], p[4], p[5], p[6], p[7], p[8], p[9], p[10], p[11]);
        return new CameraInfo(model, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, false);
    }

    private static (double X, double Y) Undistort(double u, double v, CameraInfo c)
    {
        double xd = (u - c.Cx) / c.Fx, yd = (v - c.Cy) / c.Fy;
        double x = xd, y = yd;
        // Invert OPENCV/FULL_OPENCV: rational radial k1..k6 + tangential p1,p2.
        for (int i = 0; i < 15; i++)
        {
            double r2 = x * x + y * y, r4 = r2 * r2, r6 = r4 * r2;
            double numerator = 1 + c.K1 * r2 + c.K2 * r4 + c.K3 * r6;
            double denominator = 1 + c.K4 * r2 + c.K5 * r4 + c.K6 * r6;
            if (!double.IsFinite(numerator) || !double.IsFinite(denominator) || Math.Abs(denominator) < 1e-12) break;
            double radial = numerator / denominator;
            double dx = 2 * c.P1 * x * y + c.P2 * (r2 + 2 * x * x);
            double dy = c.P1 * (r2 + 2 * y * y) + 2 * c.P2 * x * y;
            if (!double.IsFinite(radial) || Math.Abs(radial) < 1e-12) break;
            double nx = (xd - dx) / radial, ny = (yd - dy) / radial;
            if (!double.IsFinite(nx) || !double.IsFinite(ny)) break;
            x = nx; y = ny;
        }
        return (x, y);
    }

    private sealed record ReusableRun(
        string CommonDatabasePath,
        IReadOnlyList<Hce600GlobalGraphStore.CandidateEdgeRecord> Candidates);

    // Rank resumable runs by the newest durable COLMAP database/WAL write. The
    // interrupted Top-Up run is normally the most advanced matching database;
    // preferring an older no-WAL sibling would silently discard hours of matching.
    private static IOrderedEnumerable<string> OrderReusableRunDirectories(IEnumerable<string> runDirectories) =>
        runDirectories
            .OrderByDescending(GetReusableDatabaseLastWriteUtc)
            .ThenByDescending(Directory.GetLastWriteTimeUtc);

    private static DateTime GetReusableDatabaseLastWriteUtc(string runDirectory)
    {
        DateTime latest = DateTime.MinValue;
        string database = Path.Combine(runDirectory, "_IMAGE_TASK_GRAPH", "database.db");
        foreach (string path in new[] { database, database + "-wal" })
        {
            if (!File.Exists(path)) continue;
            DateTime timestamp = File.GetLastWriteTimeUtc(path);
            if (timestamp > latest) latest = timestamp;
        }
        return latest;
    }

    /// <summary>
    /// Finds a prior interrupted Global Graph run for the exact same frame inventory.
    /// Both databases are opened read-only; the previous run is never modified.
    /// Reuse is accepted only when every expected image has keypoints and SIFT
    /// descriptors. Missing two_view_geometries rows are intentionally eligible
    /// for incremental Top-Up on a new SQLite snapshot.
    /// </summary>
    private static ReusableRun? TryLoadReusableRun(
        string outputRoot, string currentRunRoot,
        IReadOnlyList<Hce600GlobalGraphStore.FrameRecord> currentFrames,
        IReadOnlyDictionary<string, string> frameIdByVirtual,
        IProgress<string>? progress)
    {
        var searchRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(outputRoot) };
        string rootName = Path.GetFileName(Path.TrimEndingDirectorySeparator(outputRoot));
        int generatedSuffix = rootName.IndexOf("_GLOBAL_", StringComparison.OrdinalIgnoreCase);
        string baseName = generatedSuffix > 0 ? rootName[..generatedSuffix] : rootName;
        string? parentDirectory = Directory.GetParent(Path.GetFullPath(outputRoot))?.FullName;
        if (!string.IsNullOrWhiteSpace(parentDirectory) && Directory.Exists(parentDirectory))
        {
            foreach (string sibling in Directory.GetDirectories(parentDirectory, baseName + "*"))
                searchRoots.Add(sibling);
        }
        var runDirectories = OrderReusableRunDirectories(searchRoots
            .Where(Directory.Exists)
            .SelectMany(root => {
                string runs = Path.Combine(root, "_GLOBAL_GRAPH_RUNS");
                return Directory.Exists(runs) ? Directory.GetDirectories(runs) : Array.Empty<string>();
            })
            .Distinct(StringComparer.OrdinalIgnoreCase)).ToArray();
        if (runDirectories.Length == 0) return null;
        string currentRunFullPath = Path.GetFullPath(currentRunRoot);
        var exactInventoryRuns = new List<string>();
        var reuseFailures = new List<string>();
        var expectedHashes = currentFrames.ToDictionary(x => x.FrameId, x => x.FileHash, StringComparer.Ordinal);
        var expectedVirtual = frameIdByVirtual.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        foreach (string runDirectory in runDirectories)
        {
            if (string.Equals(Path.GetFullPath(runDirectory), currentRunFullPath,
                StringComparison.OrdinalIgnoreCase)) continue;
            string graphPath = Path.Combine(runDirectory, "hce600_global_graph.sqlite");
            string commonPath = Path.Combine(runDirectory, "_IMAGE_TASK_GRAPH", "database.db");
            if (!File.Exists(graphPath)) continue;
            try
            {
                var graphConnectionString = new SqliteConnectionStringBuilder
                {
                    DataSource = Path.GetFullPath(graphPath), Mode = SqliteOpenMode.ReadOnly,
                    Cache = SqliteCacheMode.Private, Pooling = false
                }.ToString();
                using var graph = new SqliteConnection(graphConnectionString);
                graph.Open();
                var storedHashes = new Dictionary<string, string>(StringComparer.Ordinal);
                using (var command = graph.CreateCommand())
                {
                    command.CommandText = "SELECT frame_id,file_hash FROM Frames";
                    using var reader = command.ExecuteReader();
                    while (reader.Read()) storedHashes[reader.GetString(0)] = reader.GetString(1);
                }
                if (storedHashes.Count != expectedHashes.Count ||
                    expectedHashes.Any(x => !storedHashes.TryGetValue(x.Key, out string? hash) ||
                        !string.Equals(hash, x.Value, StringComparison.OrdinalIgnoreCase)))
                    continue;
                exactInventoryRuns.Add(runDirectory);
                if (!File.Exists(commonPath))
                {
                    reuseFailures.Add($"{Path.GetFileName(runDirectory)}: matching graph exists but COLMAP database.db is missing");
                    continue;
                }

                var persistedCandidates = new List<Hce600GlobalGraphStore.CandidateEdgeRecord>();
                using (var command = graph.CreateCommand())
                {
                    command.CommandText = @"SELECT frame_id_a,frame_id_b,channel,algorithm_version,
 spatial_distance_m,height_difference_m,yaw_difference_deg,track_azimuth_difference_deg,
 retrieval_score,candidate_score,protection_group_id,is_protected,candidate_status,rejection_reason
 FROM CandidateEdges ORDER BY candidate_edge_id";
                    using var reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        persistedCandidates.Add(new Hce600GlobalGraphStore.CandidateEdgeRecord(
                            reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                            reader.IsDBNull(4) ? null : reader.GetDouble(4),
                            reader.IsDBNull(5) ? null : reader.GetDouble(5),
                            reader.IsDBNull(6) ? null : reader.GetDouble(6),
                            reader.IsDBNull(7) ? null : reader.GetDouble(7),
                            reader.IsDBNull(8) ? null : reader.GetDouble(8),
                            reader.IsDBNull(9) ? null : reader.GetDouble(9),
                            reader.IsDBNull(10) ? null : reader.GetString(10),
                            reader.GetInt32(11) != 0,
                            reader.GetString(12),
                            reader.IsDBNull(13) ? null : reader.GetString(13)));
                    }
                }
                if (persistedCandidates.Count == 0)
                {
                    reuseFailures.Add($"{Path.GetFileName(runDirectory)}: matching graph has no persisted CandidateEdges");
                    continue;
                }
                if (persistedCandidates.Any(x => !expectedHashes.ContainsKey(x.FrameIdA) ||
                    !expectedHashes.ContainsKey(x.FrameIdB)))
                {
                    reuseFailures.Add($"{Path.GetFileName(runDirectory)}: CandidateEdges reference frames outside the exact inventory");
                    continue;
                }

                var dbConnectionString = new SqliteConnectionStringBuilder
                {
                    DataSource = Path.GetFullPath(commonPath), Mode = SqliteOpenMode.ReadOnly,
                    Cache = SqliteCacheMode.Private, Pooling = false
                }.ToString();
                using var db = new SqliteConnection(dbConnectionString);
                db.Open();
                var imageIdByName = new Dictionary<string, long>(StringComparer.Ordinal);
                using (var command = db.CreateCommand())
                {
                    command.CommandText = "SELECT image_id,name FROM images";
                    using var reader = command.ExecuteReader();
                    while (reader.Read()) imageIdByName[reader.GetString(1).Replace('\\', '/')] = reader.GetInt64(0);
                }
                if (expectedVirtual.Keys.Any(name => !imageIdByName.ContainsKey(name)))
                {
                    reuseFailures.Add($"{Path.GetFileName(runDirectory)}: one or more expected virtual images are absent from database.db");
                    continue;
                }

                var imageIds = expectedVirtual.Keys.Select(name => imageIdByName[name]).ToArray();
                int keypointImageCount;
                using (var command = db.CreateCommand())
                {
                    command.CommandText = "SELECT COUNT(*) FROM keypoints WHERE image_id IN (" +
                        string.Join(",", imageIds.Select((_, i) => "$k" + i)) + ")";
                    for (int i = 0; i < imageIds.Length; i++)
                        command.Parameters.AddWithValue("$k" + i, imageIds[i]);
                    keypointImageCount = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
                }
                if (keypointImageCount != expectedVirtual.Count)
                {
                    reuseFailures.Add($"{Path.GetFileName(runDirectory)}: keypoints rows {keypointImageCount}/{expectedVirtual.Count}");
                    continue;
                }

                var virtualByFrame = expectedVirtual.ToDictionary(x => x.Value, x => x.Key, StringComparer.Ordinal);
                var pairIds = new HashSet<long>();
                foreach (var group in persistedCandidates.GroupBy(x => PairKey(x.FrameIdA, x.FrameIdB), StringComparer.Ordinal))
                {
                    var edge = group.First();
                    if (!virtualByFrame.TryGetValue(edge.FrameIdA, out string? va) ||
                        !virtualByFrame.TryGetValue(edge.FrameIdB, out string? vb) ||
                        !imageIdByName.TryGetValue(va, out long ia) ||
                        !imageIdByName.TryGetValue(vb, out long ib))
                        throw new InvalidDataException("Persisted candidate has no matching COLMAP image-name mapping.");
                    long low = Math.Min(ia, ib), high = Math.Max(ia, ib);
                    pairIds.Add(2147483647L * low + high);
                }
                int descriptorImageCount;
                using (var command = db.CreateCommand())
                {
                    command.CommandText = @"SELECT COUNT(*) FROM descriptors AS d
 JOIN keypoints AS k ON k.image_id=d.image_id
 WHERE d.image_id IN (" + string.Join(",", imageIds.Select((_, i) => "$d" + i)) + @")
 AND d.rows=k.rows AND d.cols=128 AND length(d.data)=d.rows*d.cols;";
                    for (int i = 0; i < imageIds.Length; i++)
                        command.Parameters.AddWithValue("$d" + i, imageIds[i]);
                    descriptorImageCount = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
                }
                if (descriptorImageCount != expectedVirtual.Count)
                {
                    reuseFailures.Add($"{Path.GetFileName(runDirectory)}: SIFT descriptor rows {descriptorImageCount}/{expectedVirtual.Count}");
                    continue;
                }

                int geometryCount = 0;
                int rawMatchCount = 0;
                foreach (var chunk in pairIds.Chunk(350))
                {
                    using var command = db.CreateCommand();
                    var names = new List<string>();
                    for (int i = 0; i < chunk.Length; i++)
                    {
                        string parameter = "$p" + i.ToString(CultureInfo.InvariantCulture);
                        names.Add(parameter);
                        command.Parameters.AddWithValue(parameter, chunk[i]);
                    }
                    string inClause = string.Join(",", names);
                    command.CommandText = "SELECT COUNT(*) FROM two_view_geometries WHERE pair_id IN (" + inClause + ")";
                    geometryCount += Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
                    command.CommandText = "SELECT COUNT(*) FROM matches WHERE pair_id IN (" + inClause + ")";
                    rawMatchCount += Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
                }
                if (geometryCount > pairIds.Count || rawMatchCount > pairIds.Count) continue;
                progress?.Report($"Global Graph: найден безопасный resume-кандидат {Path.GetFileName(runDirectory)}; frames={storedHashes.Count:N0}; SIFT descriptors={descriptorImageCount:N0}; geometry={geometryCount:N0}/{pairIds.Count:N0}; raw matches={rawMatchCount:N0}. Missing geometry will be handled by incremental Top-Up.");
                return new ReusableRun(commonPath, persistedCandidates);
            }
            catch (Exception ex) when (ex is SqliteException || ex is IOException ||
                ex is InvalidDataException || ex is ArgumentException)
            {
                // A stale or incomplete sibling is not modified and is not reused.
                if (exactInventoryRuns.Contains(runDirectory, StringComparer.OrdinalIgnoreCase))
                    reuseFailures.Add($"{Path.GetFileName(runDirectory)}: {ex.Message}");
                progress?.Report($"Global Graph: пропуск неполного resume-кандидата {Path.GetFileName(runDirectory)}: {ex.Message}");
            }
        }
        if (exactInventoryRuns.Count > 0)
            throw new InvalidDataException("An exact prior Global Graph inventory was found, but no reusable COLMAP database passed SIFT/keypoint/image validation. Refusing to silently fall back to full SIFT extraction. " + string.Join("; ", reuseFailures));
        return null;
    }

    private static Dictionary<string, string> BuildVirtualImageMap(
        IReadOnlyList<Hce600InterTaskGraphPipeline.TaskInput> tasks,
        IReadOnlyDictionary<string, (string TaskName, string RelativePath)> sourceMap)
    {
        var sorted = tasks.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        var taskIds = sorted.Select((task, i) => (task.Name, Id: $"task_{i + 1:D2}"))
            .ToDictionary(x => x.Name, x => x.Id, StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in sourceMap)
        {
            if (!taskIds.TryGetValue(item.Value.TaskName, out string? taskId)) continue;
            string safe = string.Join(Path.DirectorySeparatorChar.ToString(),
                item.Value.RelativePath.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                    StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
            result[taskId + "/" + safe.Replace('\\', '/')] = item.Key;
        }
        return result;
    }

    private static void WriteReports(
        string runId, IReadOnlyList<Hce600GlobalGraphStore.FrameRecord> frames,
        IReadOnlyList<Hce600GlobalGraphStore.CandidateEdgeRecord> candidates,
        IReadOnlyList<Hce600GlobalGraphPartitioner.GateEdge> edges,
        Hce600GlobalGraphPartitioner.GateMetrics gate,
        Hce600GlobalGraphPartitioner.Plan partition,
        IReadOnlyDictionary<string, Hce600PooledBlockPlanner.Frame> validById,
        IReadOnlyDictionary<string, string> frameKeyById,
        string framesPath, string edgesPath, string isolatedPath, string reportPath,
        int visualCandidates, int turningEvents, string colmapDatabase, int blockCount,
        CancellationToken token = default, IProgress<string>? progress = null)
    {
        var frameCsv = new StringBuilder("FrameId,ImageTask,SourceCaptureIndex,SourceFilename,Northing,Easting,Elevation,Yaw,Pitch,Roll,TrackAzimuth,Status,ExclusionReason\n");
        int frameRows = 0;
        foreach (var f in frames)
        {
            if ((++frameRows & 1023) == 0) token.ThrowIfCancellationRequested();
            frameCsv.AppendLine(string.Join(",", new[] { Q(f.FrameId), Q(f.SourceImageTaskId),
                f.SourceCaptureIndex.ToString(CultureInfo.InvariantCulture), Q(f.SourceFilename),
                N(f.Northing), N(f.Easting), N(f.Elevation), N(f.YawDeg), N(f.PitchDeg),
                N(f.RollDeg), N(f.TrackAzimuthDeg), Q(f.FrameStatus), Q(f.ExclusionReason ?? "") }));
        }
        File.WriteAllText(framesPath, frameCsv.ToString(), new UTF8Encoding(false));
        progress?.Report($"WriteReports: FRAMES.csv записан ({frameRows:N0} строк); формируется EDGES.csv.");

        var edgeCsv = new StringBuilder("FrameA,FrameB,Channel,Inliers,Config,Baseline_m,TriangulationAngle_deg,GeometryStatus\n");
        // Pair index makes report construction O(E), not O(E^2). The previous
        // candidates.Where(...) inside this loop rescanned the full inventory per edge.
        var candidatesByPair = candidates.GroupBy(x => PairKey(x.FrameIdA, x.FrameIdB), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        int edgeRows = 0;
        foreach (var e in edges)
        {
            if ((++edgeRows & 1023) == 0)
            {
                token.ThrowIfCancellationRequested();
                progress?.Report($"WriteReports: EDGES.csv {edgeRows:N0}/{edges.Count:N0} unique pairs.");
            }
            string pair = PairKey(e.FrameA, e.FrameB);
            if (!candidatesByPair.TryGetValue(pair, out var group)) continue;
            foreach (var c in group)
                edgeCsv.AppendLine(string.Join(",", new[] { Q(e.FrameA), Q(e.FrameB), Q(c.Channel),
                    e.InlierCount.ToString(CultureInfo.InvariantCulture),
                    e.ColmapConfig?.ToString(CultureInfo.InvariantCulture) ?? "",
                    N(e.BaselineM), N(e.TriangulationAngleDeg),
                    Q(e.InlierCount <= 0 ? "NO_INLIERS" :
                        Hce600GlobalGraphPartitioner.IsConnectivityEligibleEdge(e) && e.ColmapConfig == 3
                            ? "FUNDAMENTAL_CONNECTIVITY_ONLY" :
                        e.ColmapConfig == 2 && e.TriangulationAngleDeg is double angle && angle >= 3.0
                            ? "GEOMETRY_VALID" :
                        Hce600GlobalGraphPartitioner.IsConnectivityEligibleEdge(e)
                            ? "CALIBRATED_CONNECTIVITY_ONLY" : "NOT_CONNECTIVITY_ELIGIBLE") }));
        }
        File.WriteAllText(edgesPath, edgeCsv.ToString(), new UTF8Encoding(false));
        progress?.Report($"WriteReports: EDGES.csv записан ({edgeRows:N0} уникальных пар).");

        var isolatedCsv = new StringBuilder("FrameId,FrameKey,Reason,Decision\n");
        int isolatedRows = 0;
        foreach (var isolated in gate.IsolatedFrames)
        {
            if ((++isolatedRows & 1023) == 0) token.ThrowIfCancellationRequested();
            string decision = isolated.Reason == "OUTSIDE_MAIN_COMPONENT"
                ? "SEPARATE_PRIMARY_BLOCK"
                : "SEPARATE_PRIMARY_BLOCK_AND_SKIP_IF_TOO_SMALL";
            isolatedCsv.AppendLine(string.Join(",", new[] { Q(isolated.FrameId),
                Q(frameKeyById.TryGetValue(isolated.FrameId, out string? key) ? key : ""),
                Q(isolated.Reason), Q(decision) }));
        }
        File.WriteAllText(isolatedPath, isolatedCsv.ToString(), new UTF8Encoding(false));

        var channelCounts = candidates.GroupBy(x => x.Channel, StringComparer.Ordinal)
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => x.Key + "=" + x.Count().ToString(CultureInfo.InvariantCulture)).ToArray();
        var frameStatusCounts = frames.GroupBy(x => x.FrameStatus, StringComparer.Ordinal)
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .Select(x => x.Key + "=" + x.Count().ToString(CultureInfo.InvariantCulture)).ToArray();
        int framesWithoutPlanCoordinates = frames.Count(x =>
            !x.Easting.HasValue || !x.Northing.HasValue ||
            !double.IsFinite(x.Easting.Value) || !double.IsFinite(x.Northing.Value));
        var taskByFrame = frames.ToDictionary(x => x.FrameId, x => x.SourceImageTaskId, StringComparer.Ordinal);
        var exhaustiveCrossTask = candidates.Where(x => x.Channel == "CROSS_IMAGE_TASK_SPATIAL_EXHAUSTIVE").ToArray();
        var exhaustiveByTaskPair = exhaustiveCrossTask
            .GroupBy(x =>
            {
                string a = taskByFrame.TryGetValue(x.FrameIdA, out string? ta) ? ta : "<unknown>";
                string b = taskByFrame.TryGetValue(x.FrameIdB, out string? tb) ? tb : "<unknown>";
                return string.Compare(a, b, StringComparison.OrdinalIgnoreCase) <= 0 ? a + " <-> " + b : b + " <-> " + a;
            }, StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Key + "=" + x.Count().ToString(CultureInfo.InvariantCulture)).ToArray();
        var exhaustiveDistanceBands = new[]
        {
            ("0-15m", exhaustiveCrossTask.Count(x => x.SpatialDistanceM is >= 0 and < 15)),
            ("15-30m", exhaustiveCrossTask.Count(x => x.SpatialDistanceM is >= 15 and < 30)),
            ("30-45m", exhaustiveCrossTask.Count(x => x.SpatialDistanceM is >= 30 and < 45)),
            ("45-60m", exhaustiveCrossTask.Count(x => x.SpatialDistanceM is >= 45 and <= 60))
        };
        var exhaustiveHeightBands = new[]
        {
            ("0-2.5m", exhaustiveCrossTask.Count(x => x.HeightDifferenceM is >= 0 and < 2.5)),
            ("2.5-5m", exhaustiveCrossTask.Count(x => x.HeightDifferenceM is >= 2.5 and < 5)),
            ("5-10m", exhaustiveCrossTask.Count(x => x.HeightDifferenceM is >= 5 and < 10)),
            ("10m+", exhaustiveCrossTask.Count(x => x.HeightDifferenceM is >= 10)),
            ("unknown", exhaustiveCrossTask.Count(x => !x.HeightDifferenceM.HasValue || !double.IsFinite(x.HeightDifferenceM.Value)))
        };
        var edgeByPair = edges.ToDictionary(x => PairKey(x.FrameA, x.FrameB), StringComparer.Ordinal);
        int exhaustiveVerified = exhaustiveCrossTask.Count(x =>
            edgeByPair.TryGetValue(PairKey(x.FrameIdA, x.FrameIdB), out var edge) && edge.InlierCount > 0 && edge.ColmapConfig is int config && config > 1);
        int exhaustiveConfig2 = exhaustiveCrossTask.Count(x =>
            edgeByPair.TryGetValue(PairKey(x.FrameIdA, x.FrameIdB), out var edge) &&
            edge.InlierCount > 0 && edge.ColmapConfig == 2);
        int exhaustiveFundamentalConnectivity = exhaustiveCrossTask.Count(x =>
            edgeByPair.TryGetValue(PairKey(x.FrameIdA, x.FrameIdB), out var edge) &&
            Hce600GlobalGraphPartitioner.IsConnectivityEligibleEdge(edge) && edge.ColmapConfig == 3);
        int exhaustiveStrongAngle = exhaustiveCrossTask.Count(x =>
            edgeByPair.TryGetValue(PairKey(x.FrameIdA, x.FrameIdB), out var edge) &&
            edge.InlierCount > 0 && edge.ColmapConfig == 2 &&
            edge.TriangulationAngleDeg is double angle && double.IsFinite(angle) && angle >= 3.0);
        var report = new StringBuilder();
        report.AppendLine("HCE600 GLOBAL GRAPH PREFLIGHT");
        report.AppendLine("Run: " + runId);
        report.AppendLine("Source frames: " + frames.Count.ToString("N0", CultureInfo.InvariantCulture));
        report.AppendLine("Valid graph frames: " + gate.FrameCount.ToString("N0", CultureInfo.InvariantCulture));
        report.AppendLine("Excluded/review frames: " + (frames.Count - gate.FrameCount).ToString("N0", CultureInfo.InvariantCulture));
        report.AppendLine("Candidate channel records: " + candidates.Count.ToString("N0", CultureInfo.InvariantCulture));
        report.AppendLine("Candidate records by channel: " + string.Join("; ", channelCounts));
        report.AppendLine("Cross-ImageTask Spatial Exhaustive pairs by ImageTask pair: " +
            (exhaustiveByTaskPair.Length == 0 ? "none" : string.Join("; ", exhaustiveByTaskPair)));
        report.AppendLine("Cross-ImageTask Spatial Exhaustive pairs by E/N distance band: " +
            string.Join("; ", exhaustiveDistanceBands.Select(x => x.Item1 + "=" + x.Item2.ToString(CultureInfo.InvariantCulture))));
        report.AppendLine("Cross-ImageTask Spatial Exhaustive pairs by ΔH band: " +
            string.Join("; ", exhaustiveHeightBands.Select(x => x.Item1 + "=" + x.Item2.ToString(CultureInfo.InvariantCulture))));
        report.AppendLine($"Cross-ImageTask Spatial Exhaustive geometry: verified={exhaustiveVerified:N0}; config=2={exhaustiveConfig2:N0}; config=2 with angle >=3°={exhaustiveStrongAngle:N0}.");
        report.AppendLine("Cross-ImageTask config=3 Fundamental connectivity pairs (inliers >=25): " +
            exhaustiveFundamentalConnectivity.ToString("N0", CultureInfo.InvariantCulture));
        report.AppendLine("Cross-ImageTask config=3 Fundamental connectivity pairs (inliers >=25): " +
            exhaustiveFundamentalConnectivity.ToString("N0", CultureInfo.InvariantCulture));
        report.AppendLine("Cross-ImageTask Spatial Exhaustive candidate radius: plan-view E/N only; configured default 55 m (allowed calibration range 45-60 m); no ΔH/yaw/pHash/degree veto.");
        report.AppendLine("Frames with missing/invalid E/N (not eligible for Cross-ImageTask Spatial Exhaustive): " +
            framesWithoutPlanCoordinates.ToString("N0", CultureInfo.InvariantCulture));
        report.AppendLine("Source frame statuses: " + string.Join("; ", frameStatusCounts));
        report.AppendLine("Unique candidate pairs: " + gate.CandidateCount.ToString("N0", CultureInfo.InvariantCulture) +
            " (denominator for config=2 / all candidates; channel duplicates are not counted twice)");
        report.AppendLine("Verified pairs (inliers > 0): " + gate.VerifiedPairCount.ToString("N0", CultureInfo.InvariantCulture));
        report.AppendLine("Connectivity-eligible pairs (all verified config=2; config=3 Fundamental with inliers >=15): " +
            gate.ConnectivityPairCount.ToString("N0", CultureInfo.InvariantCulture));
        report.AppendLine("config=3 Fundamental connectivity pairs (inliers >=15): " +
            gate.FundamentalConnectivityPairCount.ToString("N0", CultureInfo.InvariantCulture));
        report.AppendLine("config=2 pairs: " + gate.Config2PairCount.ToString("N0", CultureInfo.InvariantCulture));
        report.AppendLine("config=2 / all candidate pairs: " + gate.Config2ShareOfAllCandidates.ToString("P2", CultureInfo.InvariantCulture));
        report.AppendLine("config=2 / verified pairs: " + gate.Config2ShareOfVerifiedPairs.ToString("P2", CultureInfo.InvariantCulture));
        report.AppendLine("Connectivity rule: all verified config=2 and config=3 Fundamental with >=15 inliers; no triangulation-angle cutoff. These edges establish topology only.");
        report.AppendLine("config=2 with angle >= 3 deg: " + gate.Config2WithSufficientAngle.ToString("N0", CultureInfo.InvariantCulture));
        report.AppendLine("Sufficient angle / config=2: " + gate.SufficientAngleShareOfConfig2.ToString("P2", CultureInfo.InvariantCulture));
        report.AppendLine("Interpass config=2 pairs, baseline 2.5-15m, angle >= 3 deg: " + gate.InterpassConfig2Pairs.ToString("N0", CultureInfo.InvariantCulture));
        report.AppendLine("Frames with >=2 independent 3D links: " + gate.FramesWithTwoIndependentLinks.ToString("N0", CultureInfo.InvariantCulture) +
            " (" + gate.IndependentFrameShare.ToString("P2", CultureInfo.InvariantCulture) + ")");
        report.AppendLine("Connected components: " + gate.ConnectedComponents.ToString(CultureInfo.InvariantCulture));
        report.AppendLine("Largest component: " + gate.LargestComponentFrames.ToString("N0", CultureInfo.InvariantCulture) +
            " (" + gate.LargestComponentShare.ToString("P2", CultureInfo.InvariantCulture) + ")");
        report.AppendLine("Visual retrieval proposals: " + visualCandidates.ToString("N0", CultureInfo.InvariantCulture));
        report.AppendLine("Turning events: " + turningEvents.ToString(CultureInfo.InvariantCulture));
        report.AppendLine("Primary/Context blocks: " + blockCount.ToString(CultureInfo.InvariantCulture));
        report.AppendLine("COLMAP database: " + colmapDatabase);
        report.AppendLine("Gate: " + (gate.Passed ? "PASS" : "FAIL"));
        foreach (string failure in gate.FailedRules) report.AppendLine("FAILED: " + failure);
        report.AppendLine("Isolated/non-main frames: " + gate.IsolatedFrames.Count.ToString(CultureInfo.InvariantCulture));
        report.AppendLine("Every non-main frame is explicitly assigned to a separate Primary block; blocks below six images are skipped before mapper.");
        report.AppendLine("Detailed files: " + framesPath + "; " + edgesPath + "; " + isolatedPath);
        File.WriteAllText(reportPath, report.ToString(), new UTF8Encoding(false));
    }

    /// <summary>
    /// Copies a quiescent COLMAP database file set without opening or mutating the source.
    /// Microsoft.Data.Sqlite inspection readers use Pooling=false and all provider pools
    /// are cleared before copy; source streams allow existing read/write/delete sharing.
    /// The caller must still ensure no COLMAP writer is mutating the source. The database
    /// and optional WAL are copied as a pair; SHM is transient and is recreated by SQLite.
    /// </summary>
    public static void CreateConsistentColmapSnapshot(string sourceDatabasePath, string destinationDatabasePath)
    {
        string source = sourceDatabasePath ?? string.Empty, destination = destinationDatabasePath ?? string.Empty;
        string? directory = null; string stage = "validate-input";
        string wal = string.Empty, shm = string.Empty;
        try
        {
            if (string.IsNullOrWhiteSpace(sourceDatabasePath)) throw new ArgumentException("Source database path is required.", nameof(sourceDatabasePath));
            if (string.IsNullOrWhiteSpace(destinationDatabasePath)) throw new ArgumentException("Destination database path is required.", nameof(destinationDatabasePath));
            stage = "normalize-paths"; source = Path.GetFullPath(sourceDatabasePath); destination = Path.GetFullPath(destinationDatabasePath);
            wal = source + "-wal"; shm = source + "-shm"; directory = Path.GetDirectoryName(destination);
            SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "SQLite snapshot: пути источника и назначения", metrics: new Dictionary<string,string> { ["Source_DB"] = source, ["Destination_DB"] = destination, ["Source_WAL"] = File.Exists(wal).ToString(), ["Source_SHM"] = File.Exists(shm).ToString() });
            stage = "validate-source"; if (!File.Exists(source)) throw new FileNotFoundException("COLMAP source database does not exist.", source);
            stage = "validate-destination"; if (File.Exists(destination) || File.Exists(destination + "-wal")) throw new IOException("Refusing to overwrite an existing snapshot: " + destination);
            if (string.IsNullOrWhiteSpace(directory)) throw new InvalidDataException("Snapshot destination has no parent directory: " + destination);
            stage = "create-destination-directory"; Directory.CreateDirectory(directory);
            SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "SQLite snapshot: целевая директория создана", metrics: new Dictionary<string,string> { ["Directory"] = directory, ["Exists"] = Directory.Exists(directory).ToString() });
            // Inspection connections use Pooling=false, but clear any provider pools left by
            // earlier code paths before touching the source file set on Windows.
            SqliteConnection.ClearAllPools();
            stage = "copy-database"; var dbBefore = new FileInfo(source); long dbLength = dbBefore.Length; DateTime dbWrite = dbBefore.LastWriteTimeUtc;
            using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None)) input.CopyTo(output);
            var dbAfter = new FileInfo(source); if (dbAfter.Length != dbLength || dbAfter.LastWriteTimeUtc != dbWrite) throw new IOException("Source database changed during closed-file copy: " + source);
            SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "SQLite snapshot: database.db скопирован", metrics: new Dictionary<string,string> { ["Source_DB"] = source, ["Destination_DB"] = destination, ["Bytes"] = dbLength.ToString(CultureInfo.InvariantCulture) });
            stage = "copy-wal"; if (File.Exists(wal)) { var before = new FileInfo(wal); long length = before.Length; DateTime write = before.LastWriteTimeUtc; using (var input = new FileStream(wal, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) using (var output = new FileStream(destination + "-wal", FileMode.CreateNew, FileAccess.Write, FileShare.None)) input.CopyTo(output); var after = new FileInfo(wal); if (after.Length != length || after.LastWriteTimeUtc != write) throw new IOException("Source WAL changed during closed-file copy: " + wal); }
            // SHM is a transient WAL index and lock file; do not clone it.
            stage = "verify-copy"; if (!File.Exists(destination) || new FileInfo(destination).Length != dbLength) throw new IOException("Copied database size mismatch.");
            if (File.Exists(wal) != File.Exists(destination + "-wal")) throw new IOException("Copied WAL presence differs from source.");
            // The snapshot is isolated from COLMAP. Open only this copy read/write so
            // SQLite can create its own SHM index and checkpoint the copied WAL into DB.
            stage = "checkpoint-destination-wal";
            var checkpointBuilder = new SqliteConnectionStringBuilder
            {
                DataSource = destination, Mode = SqliteOpenMode.ReadWrite,
                Cache = SqliteCacheMode.Private, Pooling = false
            };
            using (var checkpointConnection = new SqliteConnection(checkpointBuilder.ToString()))
            {
                checkpointConnection.Open();
                using var checkpoint = checkpointConnection.CreateCommand();
                checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                using var reader = checkpoint.ExecuteReader();
                if (reader.Read() && reader.GetInt64(0) != 0)
                    throw new IOException("SQLite could not checkpoint the copied WAL because the destination remained busy.");
            }
            SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "SQLite snapshot: WAL скопии checkpoint выполнен", metrics: new Dictionary<string,string> { ["Destination_DB"] = destination, ["Destination_WAL_Remains"] = File.Exists(destination + "-wal").ToString(), ["Source_DB_Touched"] = "false" });
            SessionBlackBoxLogger.LogStep("HCE600 / Global Graph", "SQLite snapshot: копирование завершено", metrics: new Dictionary<string,string> { ["Source_DB"] = source, ["Destination_DB"] = destination, ["WAL_Copied"] = File.Exists(destination + "-wal").ToString(), ["SHM_Copied"] = "false; SQLite creates it on isolated copy" });
        }
        catch (Exception ex)
        {
            var metrics = new Dictionary<string,string> { ["Source_DB"] = source, ["Destination_DB"] = destination, ["Destination_Directory"] = directory ?? string.Empty, ["Source_WAL"] = !string.IsNullOrEmpty(wal) && File.Exists(wal) ? "present" : "absent", ["Source_SHM"] = !string.IsNullOrEmpty(shm) && File.Exists(shm) ? "present" : "absent", ["Snapshot_Stage"] = stage, ["Full_Exception"] = ex.ToString() };
            SessionBlackBoxLogger.LogError("HCE600 / SQLite file snapshot", "Closed-file COLMAP snapshot failed; source files were not intentionally modified.", ex, metrics);
            try { if (File.Exists(destination)) File.Delete(destination); } catch { } try { if (File.Exists(destination + "-wal")) File.Delete(destination + "-wal"); } catch { }
            throw new IOException($"COLMAP closed-file snapshot failed at stage '{stage}'. Source='{source}', destination='{destination}', directory='{directory}'. {ex}", ex);
        }
    }
    public sealed record BlockDatabaseSnapshotResult(int ImageCount,
        int ExistingVerifiedPairs, int ExistingRawMatchPairs);

    public sealed record MissingBlockPairsResult(int ImageCount, int TotalPossiblePairs,
        int ExistingVerifiedPairs, IReadOnlyList<long> MissingPairIds,
        IReadOnlyList<string> BatchFiles);

    /// <summary>
    /// Reuses the global Top-Up database for one pooled block. A new SQLite Backup API
    /// snapshot is made first; the copy is reduced to the requested images, their SIFT
    /// rows, and already verified/raw pair rows, then image names are mapped to the
    /// block's collision-free staging names. The global source remains read-only.
    /// </summary>
    public static BlockDatabaseSnapshotResult CreateBlockDatabaseFromGlobalGraphSnapshot(
        string sourceDatabasePath, string destinationDatabasePath,
        IReadOnlyDictionary<string, string> virtualToStagedNames)
    {
        ArgumentNullException.ThrowIfNull(virtualToStagedNames);
        if (virtualToStagedNames.Count < 2)
            throw new ArgumentException("A pooled block requires at least two mapped images.", nameof(virtualToStagedNames));
        if (virtualToStagedNames.Values.Distinct(StringComparer.Ordinal).Count() != virtualToStagedNames.Count)
            throw new InvalidDataException("Pooled block staging image names are not unique.");
        SessionBlackBoxLogger.LogStep("HCE600 / Global Graph Top-Up", "Top-Up: директория назначения готова", metrics: new Dictionary<string,string> { ["Source_DB"] = sourceDatabasePath, ["Destination_DB"] = destinationDatabasePath, ["Destination_Directory"] = Path.GetDirectoryName(Path.GetFullPath(destinationDatabasePath)) ?? string.Empty });
        CreateConsistentColmapSnapshot(sourceDatabasePath, destinationDatabasePath);
        SessionBlackBoxLogger.LogStep("HCE600 / Global Graph Top-Up", "Top-Up: копия COLMAP базы готова", metrics: new Dictionary<string,string> { ["Source_DB"] = sourceDatabasePath, ["Destination_DB"] = destinationDatabasePath });
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(destinationDatabasePath),
            Mode = SqliteOpenMode.ReadWrite, Cache = SqliteCacheMode.Private, Pooling = false
        };
        using var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        using var transaction = connection.BeginTransaction();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "CREATE TEMP TABLE KeepBlockImages(source_name TEXT PRIMARY KEY,target_name TEXT NOT NULL UNIQUE);";
            command.ExecuteNonQuery();
            command.CommandText = "INSERT INTO KeepBlockImages(source_name,target_name) VALUES($source,$target);";
            var source = command.Parameters.Add("$source", SqliteType.Text);
            var target = command.Parameters.Add("$target", SqliteType.Text);
            command.Prepare();
            foreach (var item in virtualToStagedNames.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                source.Value = item.Key.Replace('\\', '/');
                target.Value = item.Value.Replace('\\', '/');
                command.ExecuteNonQuery();
            }
        }
        var selectedIds = new List<long>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = @"SELECT i.image_id,i.name FROM images AS i
 INNER JOIN KeepBlockImages AS k ON k.source_name=i.name ORDER BY i.image_id;";
            using var reader = command.ExecuteReader();
            while (reader.Read()) selectedIds.Add(reader.GetInt64(0));
        }
        if (selectedIds.Count != virtualToStagedNames.Count)
            throw new InvalidDataException($"Global COLMAP snapshot contains only {selectedIds.Count}/{virtualToStagedNames.Count} requested block images. Refusing to rebuild local SIFT or silently lose verified geometry.");
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            bool hasFrames = SqliteTableExists(connection, transaction, "frames");
            bool hasFrameData = SqliteTableExists(connection, transaction, "frame_data");
            bool hasRigs = SqliteTableExists(connection, transaction, "rigs");
            bool hasRigSensors = SqliteTableExists(connection, transaction, "rig_sensors");
            if (hasFrames != hasFrameData || (hasFrames && (!hasRigs || !hasRigSensors)))
                throw new InvalidDataException("COLMAP 4.1.1 rig/frame schema is incomplete; refusing to create a pooled block database.");
            command.CommandText = "CREATE TEMP TABLE KeepBlockImageIds(image_id INTEGER PRIMARY KEY);";
            command.ExecuteNonQuery();
            command.CommandText = "INSERT INTO KeepBlockImageIds(image_id) VALUES($id);";
            var id = command.Parameters.Add("$id", SqliteType.Integer);
            command.Prepare();
            foreach (long imageId in selectedIds) { id.Value = imageId; command.ExecuteNonQuery(); }
            if (hasFrames)
            {
                command.CommandText = "CREATE TEMP TABLE KeepBlockFrameIds(frame_id INTEGER PRIMARY KEY);";
                command.ExecuteNonQuery();
                command.CommandText = @"INSERT INTO KeepBlockFrameIds(frame_id)
 SELECT DISTINCT frame_id FROM frame_data
 WHERE sensor_type=0 AND data_id IN (SELECT image_id FROM KeepBlockImageIds);";
                command.ExecuteNonQuery();
                command.CommandText = @"SELECT COUNT(DISTINCT data_id) FROM frame_data
 WHERE sensor_type=0 AND data_id IN (SELECT image_id FROM KeepBlockImageIds);";
                int framedImages = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
                if (framedImages != selectedIds.Count)
                    throw new InvalidDataException($"COLMAP rig/frame snapshot maps only {framedImages}/{selectedIds.Count} selected images to frames. Mapper is blocked.");
                command.CommandText = "DELETE FROM frame_data WHERE data_id NOT IN (SELECT image_id FROM KeepBlockImageIds);";
                command.ExecuteNonQuery();
                command.CommandText = "DELETE FROM frames WHERE frame_id NOT IN (SELECT frame_id FROM KeepBlockFrameIds);";
                command.ExecuteNonQuery();
                if (SqliteTableExists(connection, transaction, "rig_sensors"))
                {
                    command.CommandText = "DELETE FROM rig_sensors WHERE rig_id NOT IN (SELECT rig_id FROM frames);";
                    command.ExecuteNonQuery();
                }
                if (SqliteTableExists(connection, transaction, "rigs"))
                {
                    command.CommandText = "DELETE FROM rigs WHERE rig_id NOT IN (SELECT rig_id FROM frames);";
                    command.ExecuteNonQuery();
                }
            }
            if (SqliteTableExists(connection, transaction, "pose_priors"))
            {
                // Global priors are not block-local; ApplyLocalPositionPriors writes the
                // exact Primary+Context priors after the snapshot has been staged.
                command.CommandText = "DELETE FROM pose_priors;";
                command.ExecuteNonQuery();
            }
            const string outsidePair = "(pair_id / 2147483647) NOT IN (SELECT image_id FROM KeepBlockImageIds) OR (pair_id % 2147483647) NOT IN (SELECT image_id FROM KeepBlockImageIds)";
            command.CommandText = "DELETE FROM matches WHERE " + outsidePair + ";";
            command.ExecuteNonQuery();
            command.CommandText = "DELETE FROM two_view_geometries WHERE " + outsidePair + ";";
            command.ExecuteNonQuery();
            command.CommandText = "DELETE FROM keypoints WHERE image_id NOT IN (SELECT image_id FROM KeepBlockImageIds);";
            command.ExecuteNonQuery();
            command.CommandText = "DELETE FROM descriptors WHERE image_id NOT IN (SELECT image_id FROM KeepBlockImageIds);";
            command.ExecuteNonQuery();
            command.CommandText = "DELETE FROM images WHERE image_id NOT IN (SELECT image_id FROM KeepBlockImageIds);";
            command.ExecuteNonQuery();
            command.CommandText = @"UPDATE images SET name=(SELECT target_name FROM KeepBlockImages k
 WHERE k.source_name=images.name);";
            command.ExecuteNonQuery();
            transaction.Commit();
        }
        int verified, raw;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM two_view_geometries WHERE rows>0 AND config>1;";
            verified = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            command.CommandText = "SELECT COUNT(*) FROM matches WHERE rows>0;";
            raw = Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
        }
        return new BlockDatabaseSnapshotResult(selectedIds.Count, verified, raw);
    }

    private static bool SqliteTableExists(SqliteConnection connection,
        SqliteTransaction transaction, string tableName)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name LIMIT 1;";
        command.Parameters.AddWithValue("$name", tableName);
        return command.ExecuteScalar() is not null;
    }

    /// <summary>
    /// Writes every missing unordered pair inside a block. Existing two_view_geometries
    /// are reused verbatim; only absent verified pairs are sent to matches_importer.
    /// </summary>
    public static MissingBlockPairsResult WriteMissingBlockPairsList(
        string databasePath, string outputPath, CancellationToken token = default)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath),
            Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private, Pooling = false
        };
        using var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        var images = new List<(long Id, string Name)>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT image_id,name FROM images ORDER BY name;";
            using var reader = command.ExecuteReader();
            while (reader.Read()) images.Add((reader.GetInt64(0), reader.GetString(1)));
        }
        var verified = new HashSet<long>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT pair_id FROM two_view_geometries WHERE rows>0 AND config>1;";
            using var reader = command.ExecuteReader();
            while (reader.Read()) verified.Add(reader.GetInt64(0));
        }
        long total = (long)images.Count * (images.Count - 1) / 2;
        var missing = new List<long>();
        var batchFiles = new List<string>();
        string fullOutputPath = Path.GetFullPath(outputPath);
        string? directory = Path.GetDirectoryName(fullOutputPath);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        string stem = Path.GetFileNameWithoutExtension(fullOutputPath);
        string extension = Path.GetExtension(fullOutputPath);
        StreamWriter? output = null;
        int batchNumber = 0, pairsInBatch = 0;
        void OpenNextBatch()
        {
            batchNumber++;
            string batchPath = batchNumber == 1 ? fullOutputPath :
                Path.Combine(directory ?? "", $"{stem}_{batchNumber:D4}{extension}");
            output = new StreamWriter(new FileStream(batchPath, FileMode.CreateNew,
                FileAccess.Write, FileShare.Read), new UTF8Encoding(false));
            batchFiles.Add(batchPath);
        }
        try
        {
            for (int i = 0; i < images.Count; i++)
            for (int j = i + 1; j < images.Count; j++)
            {
                if ((((long)i * images.Count + j) & 4095L) == 0) token.ThrowIfCancellationRequested();
                long low = Math.Min(images[i].Id, images[j].Id);
                long high = Math.Max(images[i].Id, images[j].Id);
                long pairId = 2147483647L * low + high;
                if (verified.Contains(pairId)) continue;
                if (output is null) OpenNextBatch();
                missing.Add(pairId);
                output!.Write(images[i].Name);
                output.Write(' ');
                output.WriteLine(images[j].Name);
                pairsInBatch++;
                if (pairsInBatch >= BlockExhaustivePairBatchSize)
                {
                    output.Dispose();
                    output = null;
                    pairsInBatch = 0;
                }
            }
        }
        finally { output?.Dispose(); }
        return new MissingBlockPairsResult(images.Count, checked((int)Math.Min(int.MaxValue, total)),
            verified.Count, missing, batchFiles);
    }

    /// <summary>
    /// Validates that a saved pooled-block database is safe to resume without replacing it
    /// with a fresh Global Graph snapshot. Every expected staged image must still have SIFT
    /// keypoints and descriptors; raw matches and two-view geometry may legitimately be sparse.
    /// </summary>
    public static bool HasReusablePooledBlockDatabase(
        string databasePath, IReadOnlyCollection<string> expectedImageNames)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath) ||
            expectedImageNames is null || expectedImageNames.Count < 2)
            return false;
        string[] names = expectedImageNames.Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (names.Length != expectedImageNames.Count) return false;
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.GetFullPath(databasePath),
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Private,
                Pooling = false
            }.ToString());
            connection.Open();
            using (var create = connection.CreateCommand())
            {
                create.CommandText = "CREATE TEMP TABLE ExpectedPooledImages(name TEXT PRIMARY KEY);";
                create.ExecuteNonQuery();
            }
            using (var transaction = connection.BeginTransaction())
            using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText = "INSERT OR IGNORE INTO ExpectedPooledImages(name) VALUES($name);";
                var parameter = insert.Parameters.Add("$name", SqliteType.Text);
                insert.Prepare();
                foreach (string name in names)
                {
                    parameter.Value = name;
                    insert.ExecuteNonQuery();
                }
                transaction.Commit();
            }
            using var query = connection.CreateCommand();
            query.CommandText = @"SELECT COUNT(DISTINCT e.name)
FROM ExpectedPooledImages e
INNER JOIN images i ON i.name=e.name
INNER JOIN keypoints k ON k.image_id=i.image_id AND k.rows>0
INNER JOIN descriptors d ON d.image_id=i.image_id AND d.rows>0;";
            return Convert.ToInt32(query.ExecuteScalar(), CultureInfo.InvariantCulture) == names.Length;
        }
        catch (SqliteException) { return false; }
        catch (IOException) { return false; }
        catch (InvalidDataException) { return false; }
    }

    /// <summary>Counts missing verified geometry for pairs that already have raw matches.</summary>
    public static int CountMatchedBlockPairsWithoutGeometry(
        string databasePath, IReadOnlyCollection<long> pairIds)
    {
        if (pairIds.Count == 0) return 0;
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath), Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private, Pooling = false
        };
        using var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "CREATE TEMP TABLE RequestedBlockPairs(pair_id INTEGER PRIMARY KEY);";
            command.ExecuteNonQuery();
        }
        using (var transaction = connection.BeginTransaction())
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "INSERT OR IGNORE INTO RequestedBlockPairs(pair_id) VALUES($id);";
            var id = command.Parameters.Add("$id", SqliteType.Integer);
            command.Prepare();
            foreach (long pairId in pairIds) { id.Value = pairId; command.ExecuteNonQuery(); }
            transaction.Commit();
        }
        using var query = connection.CreateCommand();
        query.CommandText = @"SELECT COUNT(*) FROM matches m
 INNER JOIN RequestedBlockPairs r ON r.pair_id=m.pair_id
 LEFT JOIN two_view_geometries g ON g.pair_id=m.pair_id AND g.rows>0 AND g.config>1
 WHERE m.rows>0 AND g.pair_id IS NULL;";
        return Convert.ToInt32(query.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>Maps a source task-relative path to the stable Global Graph COLMAP name.</summary>
    public static string BuildVirtualImageName(string taskName, string relativePath,
        IEnumerable<string> allTaskNames)
    {
        string[] names = allTaskNames.Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
        int index = Array.FindIndex(names, x => string.Equals(x, taskName, StringComparison.OrdinalIgnoreCase));
        if (index < 0) throw new InvalidDataException("ImageTask is absent from the Global Graph task namespace: " + taskName);
        string safe = string.Join("/", relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.EscapeDataString));
        return "task_" + (index + 1).ToString("D2", CultureInfo.InvariantCulture) + "/" + safe;
    }

    /// <summary>
    /// Exports existing COLMAP raw uint32 feature correspondences in the text format
    /// accepted by matches_importer --match_type raw. Pair image order must match
    /// the lower/higher COLMAP image IDs used by the database pair_id.
    /// </summary>
    public static void ExportRawMatchesForColmapVerification(
        string databasePath, IReadOnlyCollection<long> pairIds,
        IReadOnlyDictionary<long, (string ImageA, string ImageB)> imageNames,
        string outputPath, CancellationToken token = default)
    {
        WriteRawMatchImporterList(databasePath, pairIds, imageNames, outputPath, token);
    }

    private static IReadOnlyList<Hce600GlobalGraphStore.CandidateEdgeRecord> MergeCandidateRecords(
        IReadOnlyList<Hce600GlobalGraphStore.CandidateEdgeRecord> existing,
        IReadOnlyList<Hce600GlobalGraphStore.CandidateEdgeRecord> additions) =>
        CanonicalizeCandidateRecords(existing.Concat(additions));

    public static IReadOnlyList<Hce600GlobalGraphStore.CandidateEdgeRecord> CanonicalizeCandidateRecords(
        IEnumerable<Hce600GlobalGraphStore.CandidateEdgeRecord> source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var unique = new Dictionary<
            (string FrameIdA, string FrameIdB, string Channel, string AlgorithmVersion),
            Hce600GlobalGraphStore.CandidateEdgeRecord>();
        foreach (var edge in source)
        {
            var key = CandidateLookupKey(edge.FrameIdA, edge.FrameIdB, edge.Channel, edge.AlgorithmVersion);
            var normalized = edge with { FrameIdA = key.FrameIdA, FrameIdB = key.FrameIdB };
            if (!unique.TryGetValue(key, out var existing) ||
                (normalized.IsProtected && !existing.IsProtected) ||
                (!string.IsNullOrWhiteSpace(normalized.ProtectionGroupId) &&
                 string.IsNullOrWhiteSpace(existing.ProtectionGroupId)))
                unique[key] = normalized;
        }
        return unique.Values.OrderBy(x => x.Channel, StringComparer.Ordinal)
            .ThenBy(x => x.FrameIdA, StringComparer.Ordinal)
            .ThenBy(x => x.FrameIdB, StringComparer.Ordinal)
            .ThenBy(x => x.AlgorithmVersion, StringComparer.Ordinal).ToArray();
    }

    private sealed record ColmapPairState(int MatchRows, bool HasGeometry)
    {
        public bool HasMatches => MatchRows > 0;
    }

    /// <summary>
    /// Creates a transactionally consistent SQLite snapshot of the previous COLMAP
    /// database, then runs COLMAP matching/geometric verification only for candidate
    /// pairs without a two_view_geometries row. The source database is opened read-only
    /// and is never checkpointed, modified, or deleted.
    /// </summary>
    private static async Task RunIncrementalCandidateTopUpAsync(
        string colmap, string sourceDatabasePath, string destinationDatabasePath,
        string runRoot,
        IReadOnlyList<Hce600GlobalGraphStore.CandidateEdgeRecord> candidates,
        IReadOnlyDictionary<string, string> frameIdByVirtual,
        int threads, CancellationToken token, IProgress<string>? progress)
    {
        try
        {
            await RunIncrementalCandidateTopUpCoreAsync(colmap, sourceDatabasePath, destinationDatabasePath,
                runRoot, candidates, frameIdByVirtual, threads, token, progress).ConfigureAwait(false);
            SessionBlackBoxLogger.LogStep("HCE600 / Global Graph Top-Up", "Top-Up: метод завершён успешно",
                metrics: new Dictionary<string, string> { ["Source_DB"] = sourceDatabasePath, ["Destination_DB"] = destinationDatabasePath });
        }
        catch (Exception ex)
        {
            SessionBlackBoxLogger.LogError("HCE600 / Global Graph Top-Up",
                "Top-Up аварийно завершён; полный стек и пути исходной/целевой базы записаны.", ex,
                new Dictionary<string, string> { ["Source_DB"] = sourceDatabasePath, ["Destination_DB"] = destinationDatabasePath,
                    ["Run_Root"] = runRoot, ["Full_Exception"] = ex.ToString() });
            throw;
        }
    }

    private static async Task RunIncrementalCandidateTopUpCoreAsync(
        string colmap, string sourceDatabasePath, string destinationDatabasePath,
        string runRoot,
        IReadOnlyList<Hce600GlobalGraphStore.CandidateEdgeRecord> candidates,
        IReadOnlyDictionary<string, string> frameIdByVirtual,
        int threads, CancellationToken token, IProgress<string>? progress)
    {
        SessionBlackBoxLogger.LogStep("HCE600 / Global Graph Top-Up", "Top-Up: вход в метод", metrics: new Dictionary<string,string> { ["Source_DB"] = sourceDatabasePath ?? string.Empty, ["Destination_DB"] = destinationDatabasePath ?? string.Empty, ["Run_Root"] = runRoot, ["Candidates"] = candidates.Count.ToString(CultureInfo.InvariantCulture) });
        if (!File.Exists(sourceDatabasePath))
            throw new FileNotFoundException("Previous COLMAP database for incremental Top-Up was not found.", sourceDatabasePath);
        string workspace = Path.GetDirectoryName(destinationDatabasePath)!;
        Directory.CreateDirectory(workspace);
        if (File.Exists(destinationDatabasePath))
            throw new IOException("Refusing to overwrite an existing Top-Up database: " + destinationDatabasePath);

        CreateConsistentColmapSnapshot(sourceDatabasePath, destinationDatabasePath);
        var destinationBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(destinationDatabasePath),
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        };

        var virtualByFrame = frameIdByVirtual.ToDictionary(x => x.Value, x => x.Key, StringComparer.Ordinal);
        var pairIds = new Dictionary<long, string>();
        var candidateByPair = candidates.GroupBy(x => PairKey(x.FrameIdA, x.FrameIdB), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var imageIdByName = new Dictionary<string, long>(StringComparer.Ordinal);
        var imageNameById = new Dictionary<long, string>();
        using (var connection = new SqliteConnection(destinationBuilder.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT image_id,name FROM images;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                string name = reader.GetString(1).Replace('\\', '/');
                long id = reader.GetInt64(0);
                imageIdByName[name] = id;
                imageNameById[id] = name;
            }
        }

        var rawNamesByPairId = new Dictionary<long, (string ImageA, string ImageB)>();
        foreach (var group in candidates.GroupBy(x => PairKey(x.FrameIdA, x.FrameIdB), StringComparer.Ordinal))
        {
            var edge = group.First();
            if (!virtualByFrame.TryGetValue(edge.FrameIdA, out string? virtualA) ||
                !virtualByFrame.TryGetValue(edge.FrameIdB, out string? virtualB))
                throw new InvalidDataException("Top-Up candidate references a frame without a virtual COLMAP image name.");
            if (!imageIdByName.TryGetValue(virtualA, out long imageA) ||
                !imageIdByName.TryGetValue(virtualB, out long imageB))
                throw new InvalidDataException("Top-Up candidate image is absent from the copied COLMAP database: " + PairKey(virtualA, virtualB));
            long low = Math.Min(imageA, imageB), high = Math.Max(imageA, imageB);
            long pairId = checked(2147483647L * low + high);
            pairIds[pairId] = group.Key;
            rawNamesByPairId[pairId] = (imageNameById[low], imageNameById[high]);
        }

        Dictionary<long, ColmapPairState> before = ReadColmapPairStates(destinationDatabasePath, pairIds.Keys, token);
        var delta = pairIds.Where(x => !before.TryGetValue(x.Key, out ColmapPairState? state) || !state.HasGeometry)
            .ToArray();
        long[] rawDeltaIds = delta.Where(x =>
            before.TryGetValue(x.Key, out ColmapPairState? state) && state.HasMatches)
            .Select(x => x.Key).ToArray();
        var rawDeltaSet = rawDeltaIds.ToHashSet();
        long[] pairDeltaIds = delta.Where(x => !rawDeltaSet.Contains(x.Key)).Select(x => x.Key).ToArray();
        int alreadyVerified = pairIds.Count - delta.Length;
        int rawBatchCount = (rawDeltaIds.Length + CandidateTopUpBatchSize - 1) / CandidateTopUpBatchSize;
        int pairBatchCount = (pairDeltaIds.Length + CandidateTopUpBatchSize - 1) / CandidateTopUpBatchSize;
        progress?.Report($"Global Graph Top-Up: snapshot готов; pairs={pairIds.Count:N0}; уже имеют two_view_geometries={alreadyVerified:N0}; delta={delta.Length:N0}; raw matches без geometry={rawDeltaIds.Length:N0} ({rawBatchCount} batches); без raw matches={pairDeltaIds.Length:N0} ({pairBatchCount} batches); batch size={CandidateTopUpBatchSize:N0}.");

        if (delta.Length > 0)
        {
            string logsRoot = Path.Combine(workspace, "logs");
            Directory.CreateDirectory(logsRoot);

            // Existing raw correspondences are exported from the copied DB and fed
            // through COLMAP's raw importer, which performs geometric verification
            // without replacing them with a fresh descriptor-matching pass.
            if (rawDeltaIds.Length > 0)
            {
                int batchNumber = 0;
                foreach (long[] batch in rawDeltaIds.Chunk(CandidateTopUpBatchSize))
                {
                    token.ThrowIfCancellationRequested();
                    batchNumber++;
                    string rawMatchListPath = Path.Combine(workspace,
                        $"candidate-top-up-raw-matches_{batchNumber:D4}.txt");
                    ExportRawMatchesForColmapVerification(destinationDatabasePath, batch,
                        rawNamesByPairId, rawMatchListPath, token);
                    await RunTopUpMatchesImporterAsync(colmap, destinationDatabasePath,
                        rawMatchListPath, "raw", workspace,
                        Path.Combine(logsRoot, $"candidate-top-up-raw-verification_{batchNumber:D4}.log"),
                        threads, token).ConfigureAwait(false);
                    progress?.Report($"Global Graph Top-Up: raw verification batch {batchNumber}; pairs={batch.Length:N0}/{rawDeltaIds.Length:N0}.");
                }
            }

            // Pairs with no raw correspondences use existing SIFT descriptors to
            // compute matches and verify geometry; no SIFT extraction is repeated.
            if (pairDeltaIds.Length > 0)
            {
                int batchNumber = 0;
                foreach (long[] batch in pairDeltaIds.Chunk(CandidateTopUpBatchSize))
                {
                    token.ThrowIfCancellationRequested();
                    batchNumber++;
                    string matchListPath = Path.Combine(workspace,
                        $"candidate-top-up-pairs_{batchNumber:D4}.txt");
                    var lines = new List<string>(batch.Length);
                    foreach (long pairId in batch)
                    {
                        token.ThrowIfCancellationRequested();
                        string framePair = pairIds[pairId];
                        var edge = candidateByPair[framePair];
                        lines.Add(virtualByFrame[edge.FrameIdA] + " " + virtualByFrame[edge.FrameIdB]);
                    }
                    File.WriteAllLines(matchListPath, lines.OrderBy(x => x, StringComparer.Ordinal),
                        new UTF8Encoding(false));
                    await RunTopUpMatchesImporterAsync(colmap, destinationDatabasePath,
                        matchListPath, "pairs", workspace,
                        Path.Combine(logsRoot, $"candidate-top-up-pairs-matching_{batchNumber:D4}.log"),
                        threads, token).ConfigureAwait(false);
                    progress?.Report($"Global Graph Top-Up: new-pair matching batch {batchNumber}; pairs={batch.Length:N0}/{pairDeltaIds.Length:N0}.");
                }
            }

            Dictionary<long, ColmapPairState> after = ReadColmapPairStates(destinationDatabasePath, delta.Select(x => x.Key), token);

            // Preservation and geometric acceptance are separate outcomes. Existing
            // raw matches must remain in the matches table with the same row count;
            // absence of a usable two_view_geometries row is a normal geometric
            // rejection (for example, RANSAC yields fewer than 15 inliers).
            int preExistingRawWithoutGeometry = ValidateRawMatchPreservation(
                rawDeltaIds, before, after);
            int preExistingRawGeometryAccepted = rawDeltaIds.Length - preExistingRawWithoutGeometry;
            if (preExistingRawWithoutGeometry > 0)
            {
                string message = $"Global Graph Top-Up: pre-existing raw matches preserved={rawDeltaIds.Length:N0}/{rawDeltaIds.Length:N0}; geometry accepted={preExistingRawGeometryAccepted:N0}; RANSAC/no-valid-geometry rejections={preExistingRawWithoutGeometry:N0} (non-fatal; min_num_inliers=15).";
                progress?.Report(message);
                SessionBlackBoxLogger.LogStep("HCE600 / Global Graph Top-Up",
                    "Pre-existing raw matches preserved; geometry rejection is non-fatal",
                    metrics: new Dictionary<string, string>
                    {
                        ["Raw_Pairs_Expected"] = rawDeltaIds.Length.ToString(CultureInfo.InvariantCulture),
                        ["Raw_Matches_Preserved"] = rawDeltaIds.Length.ToString(CultureInfo.InvariantCulture),
                        ["Geometry_Accepted"] = preExistingRawGeometryAccepted.ToString(CultureInfo.InvariantCulture),
                        ["RANSAC_Rejected_No_Valid_Geometry"] = preExistingRawWithoutGeometry.ToString(CultureInfo.InvariantCulture),
                        ["Min_Num_Inliers"] = "15"
                    });
            }

            int verifiedGeometry = delta.Count(x =>
                after.TryGetValue(x.Key, out ColmapPairState? state) && state.HasGeometry);
            int noDescriptorMatches = pairDeltaIds.Count(id =>
                !after.TryGetValue(id, out ColmapPairState? state) || !state.HasMatches);
            int newPairGeometryRejected = pairDeltaIds.Count(id =>
                after.TryGetValue(id, out ColmapPairState? state) && state.HasMatches && !state.HasGeometry);
            int newPairMatchesPreserved = pairDeltaIds.Count(id =>
                after.TryGetValue(id, out ColmapPairState? state) && state.HasMatches);
            progress?.Report($"Global Graph Top-Up: verification complete; geometry rows added={verifiedGeometry:N0}; pre-existing raw matches preserved={rawDeltaIds.Length:N0}/{rawDeltaIds.Length:N0}; pre-existing raw geometry rejected={preExistingRawWithoutGeometry:N0}; new-pair matches={newPairMatchesPreserved:N0}; new-pair geometry rejected={newPairGeometryRejected:N0}; no descriptor matches={noDescriptorMatches:N0}.");
        }
    }

    private static async Task RunTopUpMatchesImporterAsync(
        string colmap, string databasePath, string matchListPath, string matchType,
        string workspace, string logPath, int threads, CancellationToken token)
    {
        string[] arguments =
        {
            "matches_importer", "--database_path", databasePath,
            "--match_list_path", matchListPath, "--match_type", matchType,
            "--FeatureMatching.use_gpu", "0",
            "--FeatureMatching.num_threads", Math.Max(1, threads).ToString(CultureInfo.InvariantCulture),
            "--TwoViewGeometry.max_error", "4",
            "--TwoViewGeometry.min_num_inliers", "15",
            "--TwoViewGeometry.min_inlier_ratio", "0.25",
            "--TwoViewGeometry.confidence", "0.999",
            "--TwoViewGeometry.max_num_trials", "10000"
        };
        bool batch = colmap.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
        var psi = new ProcessStartInfo
        {
            FileName = batch ? (Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe") : colmap,
            WorkingDirectory = workspace, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        if (batch)
        {
            psi.ArgumentList.Add("/d");
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(colmap);
        }
        foreach (string argument in arguments) psi.ArgumentList.Add(argument);
        SessionBlackBoxLogger.LogStep("HCE600 / Global Graph Top-Up", "matches_importer: запуск", metrics: new Dictionary<string,string> { ["Database"] = databasePath, ["Match_List"] = matchListPath, ["Match_Type"] = matchType, ["Log"] = logPath });
        try { await PhotogrammetryProcessDiagnostics.RunAsync(psi, "COLMAP", "matches_importer-" + matchType, logPath, "pipeline=HCE600-GlobalGraph-IncrementalCandidateTopUp", token, activityFilePath: databasePath).ConfigureAwait(false); SessionBlackBoxLogger.LogStep("HCE600 / Global Graph Top-Up", "matches_importer: завершён успешно", metrics: new Dictionary<string,string> { ["Database"] = databasePath, ["Match_List"] = matchListPath, ["Match_Type"] = matchType, ["Log"] = logPath }); }
        catch (Exception ex) { SessionBlackBoxLogger.LogError("HCE600 / Global Graph Top-Up", "matches_importer: исключение", ex, new Dictionary<string,string> { ["Database"] = databasePath, ["Match_List"] = matchListPath, ["Match_Type"] = matchType, ["Log"] = logPath, ["Full_Exception"] = ex.ToString() }); throw; }
    }

    private static void WriteRawMatchImporterList(
        string databasePath, IReadOnlyCollection<long> pairIds,
        IReadOnlyDictionary<long, (string ImageA, string ImageB)> imageNames,
        string outputPath, CancellationToken token)
    {
        // Keep this deliberately identical in shape to the successful destination
        // checkpoint connection: plain filesystem DataSource, ReadWrite, no pooling,
        // and no URI/cache overrides. The isolated snapshot is writable by this process.
        var connectionBuilder = BuildColmapConnectionStringBuilder(databasePath,
            SqliteOpenMode.ReadWrite);
        string connectionString = connectionBuilder.ToString();
        SessionBlackBoxLogger.LogStep("HCE600 / Global Graph",
            "SQLite pair-state reader: открытие destination-копии",
            metrics: new Dictionary<string, string>
            {
                ["DatabasePath"] = databasePath,
                ["DatabasePathLength"] = databasePath.Length.ToString(CultureInfo.InvariantCulture),
                ["ConnectionString"] = connectionString,
                ["Mode"] = connectionBuilder.Mode.ToString(),
                ["Pooling"] = connectionBuilder.Pooling.ToString()
            });
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "CREATE TEMP TABLE RequestedRawPairs(pair_id INTEGER PRIMARY KEY);";
            command.ExecuteNonQuery();
        }
        using (var transaction = connection.BeginTransaction())
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "INSERT OR IGNORE INTO RequestedRawPairs(pair_id) VALUES($id);";
            var parameter = command.Parameters.Add("$id", SqliteType.Integer);
            command.Prepare();
            int count = 0;
            foreach (long id in pairIds)
            {
                if ((++count & 4095) == 0) token.ThrowIfCancellationRequested();
                parameter.Value = id;
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        using var output = new StreamWriter(outputPath, false, new UTF8Encoding(false));
        using (var command = connection.CreateCommand())
        {
            command.CommandText = @"SELECT m.pair_id,m.rows,m.cols,m.data FROM matches AS m
 WHERE m.pair_id IN (SELECT pair_id FROM RequestedRawPairs) ORDER BY m.pair_id;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                long pairId = reader.GetInt64(0);
                int rows = reader.GetInt32(1);
                int cols = reader.GetInt32(2);
                byte[] data = ReadNullableBlob(reader, 3);
                if (rows <= 0) continue;
                if (cols != 2 || data.Length != checked(rows * 2 * sizeof(uint)))
                    throw new InvalidDataException($"COLMAP raw matches BLOB is malformed for pair_id={pairId}: rows={rows}, cols={cols}, bytes={data.Length}.");
                if (!imageNames.TryGetValue(pairId, out var names))
                    throw new InvalidDataException("Missing image-name mapping for raw COLMAP pair_id=" + pairId);
                output.Write(names.ImageA);
                output.Write(' ');
                output.WriteLine(names.ImageB);
                for (int i = 0; i < rows; i++)
                {
                    uint indexA = BitConverter.ToUInt32(data, i * 2 * sizeof(uint));
                    uint indexB = BitConverter.ToUInt32(data, (i * 2 + 1) * sizeof(uint));
                    output.Write(indexA.ToString(CultureInfo.InvariantCulture));
                    output.Write(' ');
                    output.WriteLine(indexB.ToString(CultureInfo.InvariantCulture));
                }
                output.WriteLine();
            }
        }
    }

    // Accept either a filesystem path or a legacy SQLite connection string. This
    // boundary prevents a connection string from ever being nested as Data Source.
    private static string NormalizeColmapDatabasePath(string databasePathOrConnectionString)
    {
        if (string.IsNullOrWhiteSpace(databasePathOrConnectionString))
            throw new ArgumentException("COLMAP database path must not be empty.", nameof(databasePathOrConnectionString));

        string input = databasePathOrConnectionString.Trim();
        if (input.StartsWith("Data Source=", StringComparison.OrdinalIgnoreCase))
        {
            string dataSource = new SqliteConnectionStringBuilder(input).DataSource;
            if (string.IsNullOrWhiteSpace(dataSource))
                throw new ArgumentException("SQLite connection string does not contain a database Data Source.", nameof(databasePathOrConnectionString));
            return dataSource;
        }
        return input;
    }

    private static SqliteConnectionStringBuilder BuildColmapConnectionStringBuilder(
        string databasePathOrConnectionString, SqliteOpenMode mode, bool includePrivateCache = false)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = NormalizeColmapDatabasePath(databasePathOrConnectionString),
            Mode = mode,
            Pooling = false
        };
        if (includePrivateCache) builder.Cache = SqliteCacheMode.Private;
        return builder;
    }

    private static Dictionary<long, ColmapPairState> ReadColmapPairStates(
        string databasePath, IEnumerable<long> requestedPairIds, CancellationToken token)
    {
        long[] ids = requestedPairIds.Distinct().ToArray();
        var result = new Dictionary<long, ColmapPairState>();
        if (ids.Length == 0) return result;
        // Accept a file path and defensively unwrap any legacy connection string.
        // Keep the resulting reader connection minimal, matching the checkpoint.
        var connectionBuilder = BuildColmapConnectionStringBuilder(databasePath,
            SqliteOpenMode.ReadWrite);
        string connectionString = connectionBuilder.ToString();
        SessionBlackBoxLogger.LogStep("HCE600 / Global Graph",
            "SQLite pair-state reader: connection string перед Open",
            metrics: new Dictionary<string, string>
            {
                ["DatabasePath"] = databasePath,
                ["DatabasePathLength"] = databasePath.Length.ToString(CultureInfo.InvariantCulture),
                ["ConnectionString"] = connectionString,
                ["Mode"] = connectionBuilder.Mode.ToString(),
                ["Pooling"] = connectionBuilder.Pooling.ToString()
            });
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "CREATE TEMP TABLE RequestedTopUpPairs(pair_id INTEGER PRIMARY KEY);";
            command.ExecuteNonQuery();
        }
        using (var transaction = connection.BeginTransaction())
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "INSERT OR IGNORE INTO RequestedTopUpPairs(pair_id) VALUES($id);";
            var parameter = command.Parameters.Add("$id", SqliteType.Integer);
            command.Prepare();
            int count = 0;
            foreach (long id in ids)
            {
                if ((++count & 4095) == 0) token.ThrowIfCancellationRequested();
                parameter.Value = id;
                command.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        var matches = new Dictionary<long, int>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT pair_id,rows FROM matches WHERE pair_id IN (SELECT pair_id FROM RequestedTopUpPairs);";
            using var reader = command.ExecuteReader();
            while (reader.Read()) matches[reader.GetInt64(0)] = reader.GetInt32(1);
        }
        var geometry = new HashSet<long>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT pair_id FROM two_view_geometries WHERE rows>0 AND config>1 AND pair_id IN (SELECT pair_id FROM RequestedTopUpPairs);";
            using var reader = command.ExecuteReader();
            while (reader.Read()) geometry.Add(reader.GetInt64(0));
        }
        foreach (long id in ids) result[id] = new ColmapPairState(matches.TryGetValue(id, out int rows) ? rows : 0, geometry.Contains(id));
        return result;
    }

    private static int ValidateRawMatchPreservation(
        IEnumerable<long> rawPairIds,
        IReadOnlyDictionary<long, ColmapPairState> before,
        IReadOnlyDictionary<long, ColmapPairState> after)
    {
        long[] ids = rawPairIds.Distinct().ToArray();
        long[] missingOrChanged = ids.Where(id =>
            !before.TryGetValue(id, out ColmapPairState? oldState) || oldState is null ||
            !oldState.HasMatches ||
            !after.TryGetValue(id, out ColmapPairState? newState) || newState is null ||
            !newState.HasMatches || newState.MatchRows != oldState.MatchRows).ToArray();
        if (missingOrChanged.Length > 0)
            throw new InvalidDataException(
                $"COLMAP Top-Up lost or changed matches-table rows for {missingOrChanged.Length} pre-existing raw-match pairs. Refusing to continue; inspect the raw-verification log.");
        return ids.Count(id => !after[id].HasGeometry);
    }


    private static int ChannelPriority(string channel) => channel switch
    {
        "TURNING" => 0,
        "VISUAL_RETRIEVAL" => 1,
        "RETURN_LOOP" => 2,
        "CROSS_IMAGE_TASK_SPATIAL_EXHAUSTIVE" => 3,
        "SPATIAL" => 4,
        _ => 5
    };

    private static double? PositionDistance(Hce600PooledBlockPlanner.Frame a,
        Hce600PooledBlockPlanner.Frame b)
    {
        if (!a.E.HasValue || !a.N.HasValue || !a.H.HasValue ||
            !b.E.HasValue || !b.N.HasValue || !b.H.HasValue) return null;
        double de = a.E.Value - b.E.Value, dn = a.N.Value - b.N.Value;
        double dh = a.H.Value - b.H.Value;
        double d = Math.Sqrt(de * de + dn * dn + dh * dh);
        return double.IsFinite(d) ? d : null;
    }

    private static int CaptureIndex(TaskInput task, string path)
    {
        for (int i = 0; i < task.Images.Count; i++)
            if (string.Equals(Path.GetFullPath(task.Images[i]), Path.GetFullPath(path),
                StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    private static string PairKey(string a, string b) =>
        string.CompareOrdinal(a, b) <= 0 ? a + "|" + b : b + "|" + a;

    private static (string FrameIdA, string FrameIdB, string Channel, string AlgorithmVersion)
        CandidateLookupKey(string a, string b, string channel, string version)
    {
        if (string.CompareOrdinal(a, b) > 0) (a, b) = (b, a);
        return (a, b, channel, version);
    }

    private static string N(double? value) => value.HasValue && double.IsFinite(value.Value)
        ? value.Value.ToString("R", CultureInfo.InvariantCulture) : "";
    private static string Q(string value) => "\"" + (value ?? "").Replace("\"", "\"\"") + "\"";
}

internal static class Hce600GlobalGraphPathExtensions
{
    public static int IndexOfPath(this IReadOnlyList<string> paths, string path)
    {
        string full = Path.GetFullPath(path);
        for (int i = 0; i < paths.Count; i++)
            if (string.Equals(Path.GetFullPath(paths[i]), full, StringComparison.OrdinalIgnoreCase)) return i;
        return int.MaxValue;
    }
}
