using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace ExpertNormCAD.Core;

/// <summary>
/// Builds a single task-prefixed COLMAP workspace, extracts per-task calibrated features,
/// merges the feature databases, runs custom-pair matching with COLMAP geometric verification,
/// and resolves task-level graph edges from measured two-view geometry.
/// </summary>
public static class Hce600InterTaskGraphPipeline
{
    public sealed record TaskInput(string Name, string Directory, IReadOnlyList<string> Images,
        string BaseId, string CoordinateShiftId, bool IsMedia = false, string MaskDirectory = "",
        IReadOnlyList<string>? InventoryImages = null);

    private sealed record TaskWorkspace(string TaskName, string TaskId, string ImageList,
        string DatabasePath, int ImageCount, bool CalibrationUsable, bool SingleCameraPerFolder,
        string CalibrationFingerprint, string CalibrationMessage);

    private sealed record PairGeometry(string TaskA, string TaskB, string ImageA, string ImageB,
        int CandidateMatches, int VerifiedInliers, double? MedianSampsonErrorPx, int Config);
    private sealed record MediaSpatialQaItem(string Image, string VirtualImage, string Status,
        int CandidatePairs, int DescriptorMatchedPairs, int PairsWithoutDescriptorMatches,
        int RansacRejectedPairs, int VerifiedImagePairs, int DistinctImageTaskFrames, int VerifiedInliers,
        double InlierRatio, double? MedianSampsonResidualPx, string Reason);
    public sealed record MediaCameraIsolationResult(int MediaImages, int DistinctMediaCameraIds,
        int ImageTaskImages, int SharedCameraIds, bool Isolated);

    public sealed class MediaGeometryProfile
    {
        public double RansacMaxErrorPx { get; set; } = 6.0;
        public int RansacMinNumInliers { get; set; } = 8;
        public double RansacMinInlierRatio { get; set; } = 0.10;
        public double RansacConfidence { get; set; } = 0.999;
        public int RansacMaxNumTrials { get; set; } = 20000;
        public int MinimumVerifiedImagePairs { get; set; } = 2;
        public int MinimumDistinctImageTaskFrames { get; set; } = 2;
        public int MinimumVerifiedInliers { get; set; } = 24;
        public double MinimumInlierRatio { get; set; } = 0.10;
        public double MaximumMedianSampsonResidualPx { get; set; } = 3.5;
        public double Wgs84CandidateRadiusMeters { get; set; } = 50.0;
        public double ComparableLocalCandidateRadiusMeters { get; set; } = 35.0;
        public int MaximumCandidateNeighborsPerImage { get; set; } = 12;
    }

    private sealed class EdgeAccumulator
    {
        public string TaskA = "";
        public string TaskB = "";
        public long CandidateMatches;
        public long VerifiedInliers;
        public int VerifiedImagePairs;
        public readonly List<double> Residuals = new();
        public readonly HashSet<string> ImagesA = new(StringComparer.Ordinal);
        public readonly HashSet<string> ImagesB = new(StringComparer.Ordinal);
        public readonly List<string> PairNames = new();
    }

    public sealed record RunResult(string Status, string Workspace, int TaskCount,
        int ImageCount, int CandidatePairs, int VerifiedImagePairs, int AcceptedEdges,
        int Components, int IsolatedTasks, string SummaryJson, string EdgesCsv,
        string ComponentsCsv, string Message)
    {
        public string CommonDatabasePath { get; init; } = "";
    }

    public static async Task<RunResult> RunAsync(string colmap, string resultsRoot,
        IReadOnlyList<TaskInput> tasks,
        IReadOnlyList<Hce600TaskPairCandidateBuilder.ImagePosition> positions,
        int maxFeatures, int threads, CancellationToken token,
        IProgress<string>? progress = null, string? workspaceRoot = null,
        IReadOnlyList<Hce600GlobalGraphStore.CandidateEdgeRecord>? frameCandidates = null,
        IReadOnlyDictionary<string, (string TaskName, string RelativePath)>? frameSourceMap = null)
    {
        // Keep the user profile in the established 01_РЕЗУЛЬТАТЫ location while
        // allowing the QA workspace itself to live at the top level of the run folder.
        string workspace = Path.Combine(workspaceRoot ?? resultsRoot, "_IMAGE_TASK_GRAPH");
        MediaGeometryProfile mediaProfile = LoadMediaGeometryProfile(resultsRoot);
        string imagesRoot = Path.Combine(workspace, "images");
        string masksRoot = Path.Combine(workspace, "masks");
        string taskDbRoot = Path.Combine(workspace, "task-databases");
        string logsRoot = Path.Combine(workspace, "logs");
        Directory.CreateDirectory(imagesRoot);
        Directory.CreateDirectory(masksRoot);
        Directory.CreateDirectory(taskDbRoot);
        Directory.CreateDirectory(logsRoot);

        var sortedTasks = tasks.OrderBy(t => t.IsMedia ? 0 : 1)
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        int taskSequence = 0;
        var taskIds = sortedTasks.ToDictionary(t => t.Name,
            t => t.IsMedia ? "media" : $"task_{++taskSequence:D2}",
            StringComparer.OrdinalIgnoreCase);
        // Keep source task names in candidate records; the manifest and pair-list mapping
        // translate them to task_XX virtual paths below.
        var candidates = Hce600TaskPairCandidateBuilder.Build(positions,
            wgs84RadiusMeters: mediaProfile.Wgs84CandidateRadiusMeters,
            localRadiusMeters: mediaProfile.ComparableLocalCandidateRadiusMeters,
            maxNeighborsPerImage: mediaProfile.MaximumCandidateNeighborsPerImage);

        var taskWorkspaces = new List<TaskWorkspace>();
        var sourceToVirtual = new Dictionary<(string Task, string Relative), string>();
        int copiedImages = 0;
        foreach (var task in sortedTasks)
        {
            token.ThrowIfCancellationRequested();
            string taskId = taskIds[task.Name];
            string taskImageRoot = Path.Combine(imagesRoot, taskId);
            string taskMaskRoot = Path.Combine(masksRoot, taskId);
            Directory.CreateDirectory(taskImageRoot);
            Directory.CreateDirectory(taskMaskRoot);
            var imageList = new List<string>();
            foreach (string sourceImage in task.Images.Where(File.Exists))
            {
                string relative = Path.GetRelativePath(task.Directory, sourceImage);
                string virtualRelative = SafeRelativePath(relative);
                string destination = Path.Combine(taskImageRoot, virtualRelative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (!File.Exists(destination))
                    File.Copy(sourceImage, destination, overwrite: false);
                string virtualName = task.IsMedia
                    ? GetMediaVirtualImageName(relative)
                    : taskId + "/" + virtualRelative.Replace('\\', '/');
                imageList.Add(virtualName);
                sourceToVirtual[(task.Name, relative)] = virtualName;
                if (task.IsMedia && !string.IsNullOrWhiteSpace(task.MaskDirectory))
                {
                    string sourceMask = Path.Combine(task.MaskDirectory, relative + ".png");
                    if (File.Exists(sourceMask))
                    {
                        string maskDestination = Path.Combine(masksRoot,
                            GetMediaVirtualMaskRelativePath(relative).Replace('/', Path.DirectorySeparatorChar));
                        Directory.CreateDirectory(Path.GetDirectoryName(maskDestination)!);
                        File.Copy(sourceMask, maskDestination, overwrite: true);
                    }
                }
                copiedImages++;
            }

            string listPath = Path.Combine(workspace, taskId + "-images.txt");
            File.WriteAllLines(listPath, imageList, new UTF8Encoding(false));
            var calibration = task.IsMedia ? Hce600CameraCalibration.Read("") :
                Hce600CameraCalibration.Read(Path.Combine(task.Directory, "camera.txt"));
            string calibrationPath = Path.Combine(task.Directory, "camera.txt");
            string fingerprint = !task.IsMedia && File.Exists(calibrationPath)
                ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(calibrationPath))).ToLowerInvariant()
                : "";
            bool oneCamera = !task.IsMedia && calibration.IsUsable && HasSingleExifCameraAndDimensions(task.Images,
                calibration.Width, calibration.Height);
            string taskDb = Path.Combine(taskDbRoot, taskId + ".db");
            taskWorkspaces.Add(new TaskWorkspace(task.Name, taskId, listPath, taskDb,
                imageList.Count, calibration.IsUsable, oneCamera, fingerprint, calibration.Message));
            WriteTaskManifest(workspace, task, taskId, imageList.Count, calibration.IsUsable,
                oneCamera, fingerprint, calibration.Message);
        }

        string pairsPath = Path.Combine(workspace, "pairs.txt");
        var pairLines = new List<string>();
        var imageTaskPairLines = new List<string>();
        var mediaPairLines = new List<string>();
        if (frameCandidates is not null)
        {
            if (frameSourceMap is null)
                throw new ArgumentNullException(nameof(frameSourceMap),
                    "Frame source map is required when global frame candidates are supplied.");
            foreach (var edge in frameCandidates)
            {
                if (!frameSourceMap.TryGetValue(edge.FrameIdA, out var sourceA) ||
                    !frameSourceMap.TryGetValue(edge.FrameIdB, out var sourceB) ||
                    !sourceToVirtual.TryGetValue((sourceA.TaskName, sourceA.RelativePath), out string? a) ||
                    !sourceToVirtual.TryGetValue((sourceB.TaskName, sourceB.RelativePath), out string? b) ||
                    a.Equals(b, StringComparison.Ordinal)) continue;
                imageTaskPairLines.Add(a + " " + b);
            }
            imageTaskPairLines = imageTaskPairLines.Distinct(StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal).ToList();
            pairLines.AddRange(imageTaskPairLines);
        }
        else
        {
            foreach (var pair in candidates.Pairs)
            {
                if (!sourceToVirtual.TryGetValue((pair.TaskA, pair.ImageA), out string? a) ||
                    !sourceToVirtual.TryGetValue((pair.TaskB, pair.ImageB), out string? b))
                    continue;
                if (a.Equals(b, StringComparison.Ordinal)) continue;
                string line = a + " " + b;
                pairLines.Add(line);
                bool mediaCrossPair =
                    pair.TaskA.Equals("MEDIA", StringComparison.OrdinalIgnoreCase) ^
                    pair.TaskB.Equals("MEDIA", StringComparison.OrdinalIgnoreCase);
                if (mediaCrossPair) mediaPairLines.Add(line);
                else imageTaskPairLines.Add(line);
            }
        }
        pairLines = pairLines.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        imageTaskPairLines = imageTaskPairLines.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        mediaPairLines = mediaPairLines.Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToList();
        File.WriteAllLines(pairsPath, pairLines, new UTF8Encoding(false));
        string imageTaskPairsPath = Path.Combine(workspace, "image-task-pairs.txt");
        string mediaPairsPath = Path.Combine(workspace, "media-image-task-pairs.txt");
        File.WriteAllLines(imageTaskPairsPath, imageTaskPairLines, new UTF8Encoding(false));
        File.WriteAllLines(mediaPairsPath, mediaPairLines, new UTF8Encoding(false));

        string candidateCsv = Path.Combine(workspace, "HCE600_INTER_TASK_CANDIDATE_PAIRS.csv");
        if (frameCandidates is null)
            WriteCandidateCsv(candidateCsv, candidates.Pairs, sourceToVirtual);
        else
        {
            var csv = new StringBuilder("FrameA,FrameB,Channel,SpatialDistance_m,HeightDifference_m,YawDifference_deg,TrackAzimuthDifference_deg,RetrievalScore,Protected\n");
            foreach (var edge in frameCandidates)
                csv.AppendLine(string.Join(",", new[] { Q(edge.FrameIdA), Q(edge.FrameIdB), Q(edge.Channel),
                    N(edge.SpatialDistanceM), N(edge.HeightDifferenceM), N(edge.YawDifferenceDeg),
                    N(edge.TrackAzimuthDifferenceDeg), N(edge.RetrievalScore), edge.IsProtected ? "true" : "false" }));
            File.WriteAllText(candidateCsv, csv.ToString(), new UTF8Encoding(false));
        }
        string commonDb = Path.Combine(workspace, "database.db");
        string featureLog = Path.Combine(logsRoot, "feature-extraction.log");
        string mergeLog = Path.Combine(logsRoot, "database-merge.log");
        string matchLog = Path.Combine(logsRoot, "matches-importer.log");

        var taskFeatureStatus = new List<object>();
        bool anyFeatureDatabase = false;
        foreach (var task in taskWorkspaces)
        {
            token.ThrowIfCancellationRequested();
            if (task.ImageCount == 0) continue;
            var args = new List<string>
            {
                "feature_extractor", "--database_path", task.DatabasePath,
                "--image_path", imagesRoot, "--image_list_path", task.ImageList,
                "--FeatureExtraction.use_gpu", "0",
                "--FeatureExtraction.num_threads", Math.Max(1, threads).ToString(CultureInfo.InvariantCulture),
                "--FeatureExtraction.max_image_size", "2400",
                "--SiftExtraction.max_num_features", Math.Clamp(maxFeatures, 500, 50000).ToString(CultureInfo.InvariantCulture)
            };
            var taskInput = sortedTasks.First(t => t.Name.Equals(task.TaskName, StringComparison.OrdinalIgnoreCase));
            var calibration = taskInput.IsMedia ? Hce600CameraCalibration.Read("") :
                Hce600CameraCalibration.Read(Path.Combine(taskInput.Directory, "camera.txt"));
            if (task.SingleCameraPerFolder)
                args.AddRange(new[] { "--ImageReader.single_camera_per_folder", "1" });
            if (taskInput.IsMedia)
            {
                args.AddRange(new[] { "--ImageReader.mask_path", masksRoot });
                args.AddRange(BuildMediaSiftExtractionArguments());
            }
            if (calibration.IsUsable)
                args.AddRange(new[] { "--ImageReader.camera_model", calibration.ColmapCameraModel,
                    "--ImageReader.camera_params", calibration.ToColmapParameters() });

            progress?.Report($"Межзадачный граф: признаки {task.TaskId} ({task.ImageCount:N0} кадров), одна база для объединения.");
            await RunColmap(colmap, args, workspace, featureLog, token).ConfigureAwait(false);
            if (taskInput.IsMedia)
                EnforceIndependentMediaCameraIds(task.DatabasePath);
            if (!File.Exists(task.DatabasePath))
                throw new InvalidDataException($"COLMAP не создал базу признаков для {task.TaskId}.");
            if (!anyFeatureDatabase)
            {
                File.Copy(task.DatabasePath, commonDb, overwrite: true);
                anyFeatureDatabase = true;
            }
            else
            {
                string merged = Path.Combine(workspace, "database-merged.db");
                if (File.Exists(merged)) File.Delete(merged);
                await RunColmap(colmap, new[]
                {
                    "database_merger", "--database_path1", commonDb,
                    "--database_path2", task.DatabasePath, "--merged_database_path", merged
                }, workspace, mergeLog, token).ConfigureAwait(false);
                if (!File.Exists(merged))
                    throw new InvalidDataException("COLMAP database_merger не создал объединённую базу.");
                File.Delete(commonDb);
                File.Move(merged, commonDb);
            }
            taskFeatureStatus.Add(new
            {
                task.TaskName, task.TaskId, task.ImageCount,
                task.CalibrationUsable, task.SingleCameraPerFolder,
                task.CalibrationFingerprint, featureExtraction = "SUCCESS"
            });
        }

        if (!anyFeatureDatabase)
            return WriteBlockedResult(workspace, sortedTasks.Count(t => !t.IsMedia), copiedImages, pairLines.Count,
                candidates, taskFeatureStatus, "Нет ImageTask с доступными изображениями для feature extraction.");

        var mediaCameraIsolation = VerifyMediaCameraIsolation(commonDb);
        int verifiedImagePairs = 0;
        List<PairGeometry> pairGeometries = new();
        if (imageTaskPairLines.Count > 0)
        {
            progress?.Report($"ImageTask↔ImageTask: COLMAP RANSAC — {imageTaskPairLines.Count:N0} пар (основной уличный проход).");
            var args = new List<string>
            {
                "matches_importer", "--database_path", commonDb,
                "--match_list_path", imageTaskPairsPath, "--match_type", "pairs",
                "--FeatureMatching.use_gpu", "0",
                "--FeatureMatching.num_threads", Math.Max(1, threads).ToString(CultureInfo.InvariantCulture),
                "--TwoViewGeometry.max_error", "4",
                "--TwoViewGeometry.min_num_inliers", "15",
                "--TwoViewGeometry.min_inlier_ratio", "0.25",
                "--TwoViewGeometry.confidence", "0.999",
                "--TwoViewGeometry.max_num_trials", "10000"
            };
            await RunColmap(colmap, args, workspace, matchLog, token).ConfigureAwait(false);
        }
        if (mediaPairLines.Count > 0)
        {
            progress?.Report($"Media↔ImageTask: COLMAP RANSAC — {mediaPairLines.Count:N0} пар; профиль боковых/нижних ракурсов того же наземного приёмника (max error {mediaProfile.RansacMaxErrorPx:0.##} px).");
            var args = new List<string>
            {
                "matches_importer", "--database_path", commonDb,
                "--match_list_path", mediaPairsPath, "--match_type", "pairs",
                "--FeatureMatching.use_gpu", "0",
                "--FeatureMatching.num_threads", Math.Max(1, threads).ToString(CultureInfo.InvariantCulture)
            };
            args.AddRange(BuildMediaRansacArguments(mediaProfile));
            await RunColmap(colmap, args, workspace, matchLog, token).ConfigureAwait(false);
        }
        if (imageTaskPairLines.Count > 0 || mediaPairLines.Count > 0)
        {
            pairGeometries = ReadVerifiedPairGeometry(commonDb, taskIds);
            verifiedImagePairs = pairGeometries.Count(p => p.VerifiedInliers > 0);
        }

        var accumulatorMap = pairGeometries.GroupBy(p => (p.TaskA, p.TaskB))
            .ToDictionary(g => g.Key, g =>
            {
                var a = new EdgeAccumulator { TaskA = g.Key.TaskA, TaskB = g.Key.TaskB };
                foreach (var p in g)
                {
                    a.CandidateMatches += p.CandidateMatches;
                    a.VerifiedInliers += p.VerifiedInliers;
                    if (p.VerifiedInliers > 0)
                    {
                        a.VerifiedImagePairs++;
                        a.ImagesA.Add(p.ImageA);
                        a.ImagesB.Add(p.ImageB);
                    }
                    if (p.MedianSampsonErrorPx.HasValue) a.Residuals.Add(p.MedianSampsonErrorPx.Value);
                    a.PairNames.Add(p.ImageA + " <-> " + p.ImageB);
                }
                return a;
            });
        // Preserve candidate-only task edges in QA as explicit rejected edges, even
        // when COLMAP found no raw matches or no two-view geometry for that task pair.
        foreach (var candidateGroup in candidates.Pairs.GroupBy(p =>
        {
            string a = taskIds[p.TaskA], b = taskIds[p.TaskB];
            return StringComparer.Ordinal.Compare(a, b) <= 0 ? (a, b) : (b, a);
        }))
        {
            if (!accumulatorMap.ContainsKey(candidateGroup.Key))
                accumulatorMap[candidateGroup.Key] = new EdgeAccumulator
                { TaskA = candidateGroup.Key.Item1, TaskB = candidateGroup.Key.Item2 };
        }
        var accumulators = accumulatorMap.Values
            .Where(a => !a.TaskA.Equals("media", StringComparison.OrdinalIgnoreCase) &&
                        !a.TaskB.Equals("media", StringComparison.OrdinalIgnoreCase)).ToArray();

        var mediaQa = BuildMediaSpatialQa(sortedTasks, candidates.Pairs, pairGeometries, mediaProfile);
        WriteMediaSpatialQa(workspace, mediaQa, mediaProfile);
        var evidence = accumulators.Select(a =>
        {
            double ratio = a.CandidateMatches <= 0 ? 0 : (double)a.VerifiedInliers / a.CandidateMatches;
            double median = Median(a.Residuals);
            bool geometric = a.VerifiedImagePairs >= 2 && a.ImagesA.Count >= 2 &&
                a.ImagesB.Count >= 2 && a.Residuals.Count == a.VerifiedImagePairs &&
                double.IsFinite(median) && a.VerifiedInliers > 0;
            return new Hce600TaskLinkGraph.EdgeEvidence(
                a.TaskA, a.TaskB, (int)Math.Min(int.MaxValue, a.CandidateMatches),
                (int)Math.Min(int.MaxValue, a.VerifiedInliers), ratio, median,
                geometric, false, false,
                $"COLMAP_4.1.1_matches_importer_pairs; verified_image_pairs={a.VerifiedImagePairs}; distinct_images_a={a.ImagesA.Count}; distinct_images_b={a.ImagesB.Count}");
        }).ToArray();

        var taskIdsOnly = taskIds.Where(kv => !kv.Value.Equals("media", StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Value).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var graph = Hce600TaskLinkGraph.Resolve(taskIdsOnly, evidence,
            minimumInliers: 30, minimumInlierRatio: 0.25,
            maximumMedianGeometricResidualPx: 2.0);

        string edgesCsv = Path.Combine(workspace, "HCE600_INTER_TASK_VERIFIED_EDGES.csv");
        WriteEdgesCsv(edgesCsv, graph.Edges, accumulators);
        string componentsCsv = Path.Combine(workspace, "HCE600_INTER_TASK_COMPONENTS.csv");
        WriteComponentsCsv(componentsCsv, graph);
        string summaryJson = Path.Combine(workspace, "HCE600_INTER_TASK_GRAPH_QA.json");
        var componentSizes = graph.Components.Select(c => c.Tasks.Count).Concat(graph.IsolatedTasks.Select(_ => 1)).ToArray();
        int imageTaskCount = sortedTasks.Count(t => !t.IsMedia);
        bool allTasksInOneComponent = imageTaskCount == 26 &&
            graph.Components.Count == 1 && graph.Components[0].Tasks.Count == 26 &&
            graph.IsolatedTasks.Count == 0;
        var perTaskQa = taskWorkspaces.Select(task => new
        {
            task.TaskName,
            task.TaskId,
            task.ImageCount,
            candidateImagePairs = candidates.Pairs.Count(p =>
                p.TaskA.Equals(task.TaskName, StringComparison.OrdinalIgnoreCase) ||
                p.TaskB.Equals(task.TaskName, StringComparison.OrdinalIgnoreCase)),
            verifiedImagePairs = pairGeometries.Count(p => p.VerifiedInliers > 0 &&
                (p.TaskA.Equals(task.TaskId, StringComparison.Ordinal) ||
                 p.TaskB.Equals(task.TaskId, StringComparison.Ordinal))),
            acceptedTaskEdges = graph.Edges.Count(e => e.Accepted &&
                (e.Evidence.TaskA == task.TaskId || e.Evidence.TaskB == task.TaskId)),
            rejectedTaskEdges = graph.Edges.Count(e => !e.Accepted &&
                (e.Evidence.TaskA == task.TaskId || e.Evidence.TaskB == task.TaskId)),
            task.CalibrationUsable,
            task.SingleCameraPerFolder,
            task.CalibrationFingerprint
        }).ToArray();
        var summary = new
        {
            status = allTasksInOneComponent ? "CONNECTED" :
                graph.Edges.Any(e => e.Accepted) ? "PARTIAL" : "DISCONNECTED",
            generatedUtc = DateTime.UtcNow,
            expectedTaskCount = 26,
            discoveredTaskCount = sortedTasks.Count(t => !t.IsMedia),
            taskCountMatchesExpected = sortedTasks.Count(t => !t.IsMedia) == 26,
            mediaNamespacePresent = sortedTasks.Any(t => t.IsMedia),
            mediaImageCount = sortedTasks.Where(t => t.IsMedia)
                .Sum(t => (t.InventoryImages ?? t.Images).Count),
            mediaSpatialQa = mediaQa,
            mediaCameraIsolation,
            imageCount = copiedImages,
            imagesWithWgs84 = candidates.ImagesWithWgs84,
            imagesWithComparableLocalCoordinates = candidates.ImagesWithComparableLocalCoordinates,
            imagesWithoutSpatialPosition = candidates.ImagesWithoutSpatialPosition,
            candidateImagePairsBeforePerImageLimit = candidates.CrossTaskCandidatesBeforeLimit,
            candidateImagePairs = pairLines.Count,
            verifiedImagePairs,
            taskEdges = graph.Edges.Count,
            acceptedTaskEdges = graph.Edges.Count(e => e.Accepted),
            rejectedTaskEdges = graph.Edges.Count(e => !e.Accepted),
            connectedComponents = graph.Components,
            isolatedTasks = graph.IsolatedTasks,
            largestComponentTasks = componentSizes.Length == 0 ? 0 : componentSizes.Max(),
            largestComponentRatio = componentSizes.Length == 0 ? 0 : (double)componentSizes.Max() / Math.Max(1, imageTaskCount),
            perTaskQa,
            taskFeatureStatus,
            coordinateEvidenceIsCandidateOnly = true,
            geometricVerification = "COLMAP matches_importer --match_type pairs; COLMAP two-view geometric verification (RANSAC)",
            medianResidualMetric = "median of per-image-pair Sampson epipolar residuals from COLMAP fundamental matrix and verified inlier keypoints; px (not a bundle-adjustment reprojection residual)",
            imageTaskRansacProfile = new { maxErrorPx = 4.0, minimumInliers = 15, minimumInlierRatio = 0.25, confidence = 0.999, maximumTrials = 10000 },
            mediaGeometryProfile = mediaProfile,
            mediaGeometryProfileFile = Path.Combine(resultsRoot, "HCE600_MEDIA_GEOMETRY_PROFILE.json"),
            sourceImagesModified = false,
            commonDatabase = commonDb,
            candidatePairsFile = pairsPath,
            verifiedEdgesFile = edgesCsv,
            componentsFile = componentsCsv
        };
        File.WriteAllText(summaryJson, JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));

        string status = graph.Edges.Any(e => e.Accepted) ? "GEOMETRIC_GRAPH_BUILT" : "NO_ACCEPTED_INTER_TASK_EDGES";
        string message = $"tasks={sortedTasks.Length}/26; images={copiedImages}; candidates={pairLines.Count}; " +
            $"verified image pairs={verifiedImagePairs}; accepted task edges={graph.Edges.Count(e => e.Accepted)}; " +
            $"components={graph.Components.Count}; isolated tasks={graph.IsolatedTasks.Count}.";
        return new RunResult(status, workspace, imageTaskCount, copiedImages, pairLines.Count,
            verifiedImagePairs, graph.Edges.Count(e => e.Accepted), graph.Components.Count,
            graph.IsolatedTasks.Count, summaryJson, edgesCsv, componentsCsv, message)
        {
            CommonDatabasePath = File.Exists(commonDb) ? commonDb : ""
        };
    }

    public static MediaGeometryProfile LoadMediaGeometryProfile(string resultsRoot)
    {
        string path = Path.Combine(resultsRoot, "HCE600_MEDIA_GEOMETRY_PROFILE.json");
        Directory.CreateDirectory(resultsRoot);
        if (!File.Exists(path))
        {
            var defaults = new MediaGeometryProfile();
            File.WriteAllText(path, JsonSerializer.Serialize(defaults,
                new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            return defaults;
        }
        var profile = JsonSerializer.Deserialize<MediaGeometryProfile>(File.ReadAllText(path))
            ?? throw new InvalidDataException("Media geometry profile JSON is empty or invalid.");
        ValidateMediaGeometryProfile(profile);
        return profile;
    }

    public static IReadOnlyList<string> BuildMediaSiftExtractionArguments() => new[]
    {
        "--SiftExtraction.estimate_affine_shape", "1",
        "--SiftExtraction.domain_size_pooling", "1"
    };

    public static IReadOnlyList<string> BuildMediaRansacArguments(MediaGeometryProfile profile)
    {
        ValidateMediaGeometryProfile(profile);
        return new[]
        {
            "--TwoViewGeometry.max_error", profile.RansacMaxErrorPx.ToString("R", CultureInfo.InvariantCulture),
            "--TwoViewGeometry.min_num_inliers", profile.RansacMinNumInliers.ToString(CultureInfo.InvariantCulture),
            "--TwoViewGeometry.min_inlier_ratio", profile.RansacMinInlierRatio.ToString("R", CultureInfo.InvariantCulture),
            "--TwoViewGeometry.confidence", profile.RansacConfidence.ToString("R", CultureInfo.InvariantCulture),
            "--TwoViewGeometry.max_num_trials", profile.RansacMaxNumTrials.ToString(CultureInfo.InvariantCulture)
        };
    }

    private static void ValidateMediaGeometryProfile(MediaGeometryProfile p)
    {
        if (!double.IsFinite(p.RansacMaxErrorPx) || p.RansacMaxErrorPx < 1 || p.RansacMaxErrorPx > 20 ||
            p.RansacMinNumInliers < 8 || p.RansacMinNumInliers > 1000 ||
            !double.IsFinite(p.RansacMinInlierRatio) || p.RansacMinInlierRatio < 0.01 || p.RansacMinInlierRatio > 1 ||
            !double.IsFinite(p.RansacConfidence) || p.RansacConfidence < 0.9 || p.RansacConfidence > 0.99999 ||
            p.RansacMaxNumTrials < 1000 || p.RansacMaxNumTrials > 1000000 ||
            p.MinimumVerifiedImagePairs < 2 || p.MinimumVerifiedImagePairs > 100 ||
            p.MinimumDistinctImageTaskFrames < 2 || p.MinimumDistinctImageTaskFrames > 100 ||
            p.MinimumVerifiedInliers < p.RansacMinNumInliers || p.MinimumVerifiedInliers > 100000 ||
            !double.IsFinite(p.MinimumInlierRatio) || p.MinimumInlierRatio < 0.01 || p.MinimumInlierRatio > 1 ||
            !double.IsFinite(p.MaximumMedianSampsonResidualPx) || p.MaximumMedianSampsonResidualPx < 0.5 ||
            p.MaximumMedianSampsonResidualPx > 20 ||
            !double.IsFinite(p.Wgs84CandidateRadiusMeters) || p.Wgs84CandidateRadiusMeters < 25 ||
            p.Wgs84CandidateRadiusMeters > 250 ||
            !double.IsFinite(p.ComparableLocalCandidateRadiusMeters) || p.ComparableLocalCandidateRadiusMeters < 25 ||
            p.ComparableLocalCandidateRadiusMeters > 250 ||
            p.MaximumCandidateNeighborsPerImage < 4 || p.MaximumCandidateNeighborsPerImage > 100)
            throw new InvalidDataException("Media geometry profile contains out-of-range values. Review HCE600_MEDIA_GEOMETRY_PROFILE.json.");
    }

    public static string GetMediaVirtualImageName(string relativePath) =>
        "media/" + SafeRelativePath(relativePath).Replace('\\', '/');

    public static string GetMediaVirtualMaskRelativePath(string relativePath) =>
        GetMediaVirtualImageName(relativePath) + ".png";

    public static string NormalizeColmapImageName(string imageName) =>
        (imageName ?? "").Replace('\\', '/');

    public static MediaCameraIsolationResult VerifyMediaCameraIsolation(string databasePath)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath),
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private
        }.ToString();
        using var connection = new SqliteConnection(cs);
        connection.Open();
        var mediaIds = new List<long>();
        var taskIds = new HashSet<long>();
        int mediaImages = 0, taskImages = 0;
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name,camera_id FROM images";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                string name = NormalizeColmapImageName(reader.GetString(0));
                long cameraId = reader.GetInt64(1);
                if (name.StartsWith("media/", StringComparison.OrdinalIgnoreCase))
                {
                    mediaImages++;
                    mediaIds.Add(cameraId);
                }
                else if (name.StartsWith("task_", StringComparison.OrdinalIgnoreCase))
                {
                    taskImages++;
                    taskIds.Add(cameraId);
                }
            }
        }
        int distinctMedia = mediaIds.Distinct().Count();
        int shared = mediaIds.Distinct().Count(taskIds.Contains);
        bool isolated = distinctMedia == mediaImages && shared == 0;
        if (!isolated)
            throw new InvalidDataException($"Media camera isolation failed: media images={mediaImages}, distinct Media camera IDs={distinctMedia}, shared with ImageTask={shared}.");
        return new MediaCameraIsolationResult(mediaImages, distinctMedia, taskImages, shared, isolated);
    }

    public static void EnforceIndependentMediaCameraIds(string databasePath)
    {
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath),
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private
        }.ToString();
        using var connection = new SqliteConnection(cs);
        connection.Open();
        using var transaction = connection.BeginTransaction();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = @"SELECT image_id, camera_id FROM images ORDER BY image_id";
            var rows = new List<(long ImageId, long CameraId)>();
            using (var reader = command.ExecuteReader())
                while (reader.Read()) rows.Add((reader.GetInt64(0), reader.GetInt64(1)));
            foreach (var row in rows)
            {
                using var clone = connection.CreateCommand();
                clone.Transaction = transaction;
                clone.CommandText = @"INSERT INTO cameras(model,width,height,params,prior_focal_length)
                    SELECT model,width,height,params,prior_focal_length FROM cameras WHERE camera_id=$camera";
                clone.Parameters.AddWithValue("$camera", row.CameraId);
                clone.ExecuteNonQuery();
                using var idQuery = connection.CreateCommand();
                idQuery.Transaction = transaction;
                idQuery.CommandText = "SELECT last_insert_rowid()";
                long newCameraId = Convert.ToInt64(idQuery.ExecuteScalar(), CultureInfo.InvariantCulture);
                using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = "UPDATE images SET camera_id=$newCamera WHERE image_id=$image";
                update.Parameters.AddWithValue("$newCamera", newCameraId);
                update.Parameters.AddWithValue("$image", row.ImageId);
                update.ExecuteNonQuery();
            }
        }
        transaction.Commit();
    }

    private static List<MediaSpatialQaItem> BuildMediaSpatialQa(
        IReadOnlyList<TaskInput> tasks,
        IReadOnlyList<Hce600TaskPairCandidateBuilder.CandidatePair> candidates,
        IReadOnlyList<PairGeometry> geometries, MediaGeometryProfile profile)
    {
        var media = tasks.FirstOrDefault(t => t.IsMedia);
        if (media == null) return new List<MediaSpatialQaItem>();
        var rows = new List<MediaSpatialQaItem>();
        var featureImages = new HashSet<string>(media.Images.Select(Path.GetFullPath),
            StringComparer.OrdinalIgnoreCase);
        foreach (string image in (media.InventoryImages ?? media.Images))
        {
            string relative = Path.GetRelativePath(media.Directory, image);
            bool featureEligible = featureImages.Contains(Path.GetFullPath(image));
            string virtualName = GetMediaVirtualImageName(relative);
            var pairResults = geometries.Where(g =>
                g.ImageA.Equals(virtualName, StringComparison.OrdinalIgnoreCase) ||
                g.ImageB.Equals(virtualName, StringComparison.OrdinalIgnoreCase)).ToArray();
            var related = pairResults.Where(g => g.VerifiedInliers > 0 &&
                (g.ImageA.StartsWith("task_", StringComparison.OrdinalIgnoreCase) ||
                 g.ImageB.StartsWith("task_", StringComparison.OrdinalIgnoreCase))).ToArray();
            int candidateCount = candidates.Count(c =>
                (c.TaskA.Equals(media.Name, StringComparison.OrdinalIgnoreCase) &&
                    c.ImageA.Equals(relative, StringComparison.OrdinalIgnoreCase)) ||
                (c.TaskB.Equals(media.Name, StringComparison.OrdinalIgnoreCase) &&
                    c.ImageB.Equals(relative, StringComparison.OrdinalIgnoreCase)));
            int descriptorMatchedPairs = pairResults.Length;
            int ransacRejectedPairs = pairResults.Count(g => g.VerifiedInliers == 0);
            int pairsWithoutDescriptorMatches = Math.Max(0, candidateCount - descriptorMatchedPairs);
            int distinctTaskFrames = related.Select(g =>
                g.ImageA.StartsWith("media/", StringComparison.OrdinalIgnoreCase) ? g.ImageB : g.ImageA)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count();
            int inliers = related.Sum(g => g.VerifiedInliers);
            int raw = related.Sum(g => g.CandidateMatches);
            double ratio = raw <= 0 ? 0 : (double)inliers / raw;
            double[] residuals = related.Where(g => g.MedianSampsonErrorPx.HasValue)
                .Select(g => g.MedianSampsonErrorPx!.Value).ToArray();
            double median = Median(residuals);
            bool verified = related.Length >= profile.MinimumVerifiedImagePairs &&
                distinctTaskFrames >= profile.MinimumDistinctImageTaskFrames &&
                inliers >= profile.MinimumVerifiedInliers &&
                ratio >= profile.MinimumInlierRatio &&
                residuals.Length == related.Length && double.IsFinite(median) &&
                median <= profile.MaximumMedianSampsonResidualPx;
            string state = !featureEligible ? "REJECTED" : verified ? "SPATIALLY_VERIFIED" :
                candidateCount == 0 ? "METADATA_ONLY" :
                related.Length == 0 ? "REJECTED" : "AMBIGUOUS";
            string reason;
            if (!featureEligible)
                reason = "Image decode or mirrored-mask generation failed; frame excluded before matching.";
            else if (verified)
                reason = "Media↔ImageTask RANSAC geometry passed the separate ground-camera profile and all aggregate QA thresholds.";
            else if (candidateCount == 0)
                reason = "No spatial candidate; metadata alone is not spatial proof.";
            else if (descriptorMatchedPairs == 0)
                reason = $"No descriptor matches for {candidateCount} spatial candidate pairs; frame is REJECTED from spatial admission (metadata only is not proof).";
            else if (related.Length == 0)
                reason = $"RANSAC rejected all {ransacRejectedPairs} descriptor-matched pairs or they failed the configured minimum inliers/ratio; max_error={profile.RansacMaxErrorPx:0.##} px, min_inliers={profile.RansacMinNumInliers}, min_ratio={profile.RansacMinInlierRatio:0.###}.";
            else if (residuals.Length != related.Length)
                reason = "Some verified pairs have no supported F-matrix Sampson residual; geometry is insufficient for spatial admission.";
            else
                reason = $"Geometric support is partial: verified_pairs={related.Length}/{profile.MinimumVerifiedImagePairs}, distinct_ImageTask_frames={distinctTaskFrames}/{profile.MinimumDistinctImageTaskFrames}, inliers={inliers}/{profile.MinimumVerifiedInliers}, ratio={ratio:0.###}/{profile.MinimumInlierRatio:0.###}, median_Sampson={median:0.###}/{profile.MaximumMedianSampsonResidualPx:0.###} px.";
            rows.Add(new MediaSpatialQaItem(relative, virtualName, state, candidateCount,
                descriptorMatchedPairs, pairsWithoutDescriptorMatches, ransacRejectedPairs,
                related.Length, distinctTaskFrames,
                inliers, ratio, double.IsFinite(median) ? median : (double?)null, reason));
        }
        return rows;
    }

    private static void WriteMediaSpatialQa(string workspace,
        IReadOnlyList<MediaSpatialQaItem> items, MediaGeometryProfile profile)
    {
        var csv = new StringBuilder("Image,VirtualImage,Status,CandidatePairs,DescriptorMatchedPairs,PairsWithoutDescriptorMatches,RansacRejectedPairs,VerifiedImagePairs,DistinctImageTaskFrames,VerifiedInliers,InlierRatio,MedianSampsonResidual_px,Reason\n");
        foreach (var item in items)
            csv.AppendLine(string.Join(",", new[] { Q(item.Image), Q(item.VirtualImage), Q(item.Status),
                item.CandidatePairs.ToString(CultureInfo.InvariantCulture),
                item.DescriptorMatchedPairs.ToString(CultureInfo.InvariantCulture),
                item.PairsWithoutDescriptorMatches.ToString(CultureInfo.InvariantCulture),
                item.RansacRejectedPairs.ToString(CultureInfo.InvariantCulture),
                item.VerifiedImagePairs.ToString(CultureInfo.InvariantCulture),
                item.DistinctImageTaskFrames.ToString(CultureInfo.InvariantCulture),
                item.VerifiedInliers.ToString(CultureInfo.InvariantCulture),
                item.InlierRatio.ToString("R", CultureInfo.InvariantCulture),
                item.MedianSampsonResidualPx?.ToString("R", CultureInfo.InvariantCulture) ?? "",
                Q(item.Reason) }));
        File.WriteAllText(Path.Combine(workspace, "HCE600_MEDIA_SPATIAL_QA.csv"),
            csv.ToString(), new UTF8Encoding(true));
        var json = new
        {
            schema = "HCE600_MEDIA_SPATIAL_QA_V2",
            generatedUtc = DateTime.UtcNow,
            namespaceName = "media/<relative-path>",
            cameraPolicy = "all ImageTask and Media frames originate from the same ground-based PrinCe i30VR receiver; Media frames retain independent COLMAP camera_id values and do not share IDs with task_XX",
            sourceImagesModified = false,
            geometricVerification = "Separate COLMAP matches_importer run for Media↔ImageTask pairs with TwoViewGeometry RANSAC profile; Sampson residual is post-verification QA, not a bundle-adjustment reprojection residual.",
            profile,
            profileFile = "HCE600_MEDIA_GEOMETRY_PROFILE.json",
            statusCounts = new
            {
                spatiallyVerified = items.Count(x => x.Status == "SPATIALLY_VERIFIED"),
                rejected = items.Count(x => x.Status == "REJECTED"),
                ambiguous = items.Count(x => x.Status == "AMBIGUOUS"),
                metadataOnly = items.Count(x => x.Status == "METADATA_ONLY")
            },
            items
        };
        File.WriteAllText(Path.Combine(workspace, "HCE600_MEDIA_SPATIAL_QA.json"),
            JsonSerializer.Serialize(json, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(false));
    }

    private static List<PairGeometry> ReadVerifiedPairGeometry(string databasePath,
        IReadOnlyDictionary<string, string> taskIds)
    {
        var result = new List<PairGeometry>();
        var imageNames = new Dictionary<long, string>();
        var geometryRows = new List<(long PairId, long Image1, long Image2, int Rows,
            byte[] MatchData, byte[] Fundamental, int Config)>();
        var candidateCounts = new Dictionary<long, int>();
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath),
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private
        }.ToString();
        using var connection = new SqliteConnection(connectionString);
        connection.Open();

        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT image_id, name FROM images";
            using var reader = command.ExecuteReader();
            while (reader.Read()) imageNames[reader.GetInt64(0)] = NormalizeColmapImageName(reader.GetString(1));
        }

        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT pair_id, rows FROM matches";
            using var reader = command.ExecuteReader();
            while (reader.Read()) candidateCounts[reader.GetInt64(0)] = reader.GetInt32(1);
        }

        var requiredKeypointIds = new HashSet<long>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT pair_id, rows, data, config, F FROM two_view_geometries WHERE rows > 0 AND config > 0";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                long pairId = reader.GetInt64(0);
                long image1Id = pairId / 2147483647L;
                long image2Id = pairId % 2147483647L;
                if (!imageNames.TryGetValue(image1Id, out string? name1) ||
                    !imageNames.TryGetValue(image2Id, out string? name2)) continue;
                string[] parts1 = name1.Split('/');
                string[] parts2 = name2.Split('/');
                if (parts1.Length < 2 || parts2.Length < 2 || parts1[0] == parts2[0]) continue;
                if (!taskIds.Values.Contains(parts1[0], StringComparer.Ordinal) ||
                    !taskIds.Values.Contains(parts2[0], StringComparer.Ordinal)) continue;
                byte[] fData = reader.IsDBNull(4) ? Array.Empty<byte>() : (byte[])reader[4];
                geometryRows.Add((pairId, image1Id, image2Id, reader.GetInt32(1),
                    (byte[])reader[2], fData, reader.GetInt32(3)));
                requiredKeypointIds.Add(image1Id);
                requiredKeypointIds.Add(image2Id);
            }
        }

        // Load keypoints only for images participating in verified inter-task pairs.
        // Loading every feature blob from a large 26-task database can consume multiple GB.
        var keypoints = new Dictionary<long, (int Rows, int Cols, byte[] Data)>();
        foreach (var chunk in requiredKeypointIds.Chunk(400))
        {
            using var command = connection.CreateCommand();
            var parameters = new List<string>();
            for (int i = 0; i < chunk.Length; i++)
            {
                string parameter = "$id" + i.ToString(CultureInfo.InvariantCulture);
                parameters.Add(parameter);
                command.Parameters.AddWithValue(parameter, chunk[i]);
            }
            command.CommandText = "SELECT image_id, rows, cols, data FROM keypoints WHERE image_id IN (" +
                string.Join(",", parameters) + ")";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                keypoints[reader.GetInt64(0)] = (reader.GetInt32(1), reader.GetInt32(2), (byte[])reader[3]);
        }

        var geometryPairIds = new HashSet<long>();
        foreach (var row in geometryRows)
        {
            geometryPairIds.Add(row.PairId);
            if (!keypoints.TryGetValue(row.Image1, out var kp1) ||
                !keypoints.TryGetValue(row.Image2, out var kp2) ||
                !imageNames.TryGetValue(row.Image1, out string? name1) ||
                !imageNames.TryGetValue(row.Image2, out string? name2)) continue;
            var residuals = ComputeSampsonResiduals(row.MatchData, row.Rows, kp1, kp2, row.Fundamental);
            double? median = residuals.Count == 0 ? null : Median(residuals);
            string[] parts1 = name1.Split('/');
            string[] parts2 = name2.Split('/');
            string taskA = parts1[0], taskB = parts2[0];
            string imageA = name1, imageB = name2;
            if (StringComparer.Ordinal.Compare(taskA, taskB) > 0)
                (taskA, taskB, imageA, imageB) = (taskB, taskA, imageB, imageA);
            result.Add(new PairGeometry(taskA, taskB, imageA, imageB,
                candidateCounts.TryGetValue(row.PairId, out int raw) ? raw : 0,
                row.Rows, median, row.Config));
        }
        // Raw descriptor matches that fail geometric verification are retained with
        // zero inliers, rather than silently disappearing from the graph QA.
        foreach (var candidate in candidateCounts)
        {
            if (geometryPairIds.Contains(candidate.Key)) continue;
            long image1Id = candidate.Key / 2147483647L;
            long image2Id = candidate.Key % 2147483647L;
            if (!imageNames.TryGetValue(image1Id, out string? name1) ||
                !imageNames.TryGetValue(image2Id, out string? name2)) continue;
            string[] parts1 = name1.Split('/');
            string[] parts2 = name2.Split('/');
            if (parts1.Length < 2 || parts2.Length < 2 || parts1[0] == parts2[0]) continue;
            string taskA = parts1[0], taskB = parts2[0];
            string imageA = name1, imageB = name2;
            if (StringComparer.Ordinal.Compare(taskA, taskB) > 0)
                (taskA, taskB, imageA, imageB) = (taskB, taskA, imageB, imageA);
            result.Add(new PairGeometry(taskA, taskB, imageA, imageB,
                candidate.Value, 0, null, 0));
        }
        return result;
    }

    private static List<double> ComputeSampsonResiduals(byte[] matches, int rows,
        (int Rows, int Cols, byte[] Data) kp1, (int Rows, int Cols, byte[] Data) kp2,
        byte[] fundamental)
    {
        var values = new List<double>();
        if (fundamental.Length != 9 * sizeof(double) || kp1.Cols < 2 || kp2.Cols < 2 ||
            matches.Length < rows * 2 * sizeof(uint) ||
            kp1.Data.Length < kp1.Rows * kp1.Cols * sizeof(float) ||
            kp2.Data.Length < kp2.Rows * kp2.Cols * sizeof(float)) return values;
        var f = new double[9];
        for (int i = 0; i < 9; i++) f[i] = BitConverter.ToDouble(fundamental, i * sizeof(double));
        for (int i = 0; i < rows; i++)
        {
            int offset = i * 2 * sizeof(uint);
            int ix1 = BitConverter.ToInt32(matches, offset);
            int ix2 = BitConverter.ToInt32(matches, offset + sizeof(uint));
            if (ix1 < 0 || ix1 >= kp1.Rows || ix2 < 0 || ix2 >= kp2.Rows) continue;
            double x1 = BitConverter.ToSingle(kp1.Data, (ix1 * kp1.Cols) * sizeof(float));
            double y1 = BitConverter.ToSingle(kp1.Data, (ix1 * kp1.Cols + 1) * sizeof(float));
            double x2 = BitConverter.ToSingle(kp2.Data, (ix2 * kp2.Cols) * sizeof(float));
            double y2 = BitConverter.ToSingle(kp2.Data, (ix2 * kp2.Cols + 1) * sizeof(float));
            double fx1 = f[0] * x1 + f[1] * y1 + f[2];
            double fx2 = f[3] * x1 + f[4] * y1 + f[5];
            double fx3 = f[6] * x1 + f[7] * y1 + f[8];
            double ftx1 = f[0] * x2 + f[3] * y2 + f[6];
            double ftx2 = f[1] * x2 + f[4] * y2 + f[7];
            double numerator = x2 * fx1 + y2 * fx2 + fx3;
            double denominator = fx1 * fx1 + fx2 * fx2 + ftx1 * ftx1 + ftx2 * ftx2;
            if (denominator <= 1e-12 || !double.IsFinite(denominator)) continue;
            double error = Math.Sqrt((numerator * numerator) / denominator);
            if (double.IsFinite(error)) values.Add(error);
        }
        return values;
    }

    private static bool HasSingleExifCameraAndDimensions(IReadOnlyList<string> images,
        int expectedWidth, int expectedHeight)
    {
        var cameraIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in images.Where(File.Exists))
        {
            try
            {
                using var stream = File.OpenRead(path);
                var decoder = System.Windows.Media.Imaging.BitmapDecoder.Create(stream,
                    System.Windows.Media.Imaging.BitmapCreateOptions.DelayCreation,
                    System.Windows.Media.Imaging.BitmapCacheOption.None);
                var frame = decoder.Frames.FirstOrDefault();
                if (frame == null || frame.PixelWidth != expectedWidth || frame.PixelHeight != expectedHeight)
                    return false;
                if (frame.Metadata is System.Windows.Media.Imaging.BitmapMetadata metadata)
                {
                    string make = metadata.GetQuery("/app1/ifd/{ushort=271}")?.ToString() ?? "";
                    string model = metadata.GetQuery("/app1/ifd/{ushort=272}")?.ToString() ?? "";
                    string lens = metadata.GetQuery("/app1/ifd/{ushort=42036}")?.ToString() ?? "";
                    string focal = metadata.GetQuery("/app1/ifd/exif/{ushort=37386}")?.ToString() ?? "";
                    string id = string.Join("|", new[] { make, model, lens, focal }.Where(x => !string.IsNullOrWhiteSpace(x)));
                    if (!string.IsNullOrWhiteSpace(id)) cameraIds.Add(id);
                }
            }
            catch { return false; }
        }
        return cameraIds.Count == 1;
    }

    private static string SafeRelativePath(string relative)
    {
        var parts = relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
            StringSplitOptions.RemoveEmptyEntries);
        return Path.Combine(parts.Select(p => Uri.EscapeDataString(p)).ToArray());
    }

    private static void WriteTaskManifest(string workspace, TaskInput task, string taskId,
        int imageCount, bool calibrationUsable, bool singleCamera, string fingerprint, string message)
    {
        var item = new
        {
            task = task.Name, taskId, sourceDirectory = task.Directory,
            isMedia = task.IsMedia,
            imageCount, virtualImageRoot = "images/" + taskId,
            mirroredMaskRoot = "masks/" + taskId,
            masksPresent = task.IsMedia && !string.IsNullOrWhiteSpace(task.MaskDirectory),
            cameraCalibrationUsable = calibrationUsable,
            singleCameraPerFolderEnabled = singleCamera,
            cameraTxtSha256 = fingerprint,
            calibrationMessage = message,
            baseId = task.BaseId, coordinateShiftId = task.CoordinateShiftId,
            sourceModified = false
        };
        File.WriteAllText(Path.Combine(workspace, taskId + "-manifest.json"),
            JsonSerializer.Serialize(item, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
    }

    private static void WriteCandidateCsv(string path,
        IReadOnlyList<Hce600TaskPairCandidateBuilder.CandidatePair> pairs,
        IReadOnlyDictionary<(string Task, string Relative), string> mapping)
    {
        var csv = new StringBuilder("TaskA,ImageA,TaskB,ImageB,Wgs84Distance_m,LocalDistance_m,EvidenceSource\n");
        foreach (var p in pairs)
        {
            mapping.TryGetValue((p.TaskA, p.ImageA), out string? a);
            mapping.TryGetValue((p.TaskB, p.ImageB), out string? b);
            csv.AppendLine(string.Join(",", new[]
            {
                Q(p.TaskA), Q(a ?? ""), Q(p.TaskB), Q(b ?? ""),
                p.Wgs84DistanceMeters?.ToString("R", CultureInfo.InvariantCulture) ?? "",
                p.LocalDistanceMeters?.ToString("R", CultureInfo.InvariantCulture) ?? "", Q(p.EvidenceSource)
            }));
        }
        File.WriteAllText(path, csv.ToString(), new UTF8Encoding(true));
    }

    private static void WriteEdgesCsv(string path,
        IReadOnlyList<Hce600TaskLinkGraph.EdgeDecision> edges, IReadOnlyList<EdgeAccumulator> accumulators)
    {
        var byKey = accumulators.ToDictionary(x => x.TaskA + "\0" + x.TaskB, StringComparer.Ordinal);
        var csv = new StringBuilder("TaskA,TaskB,Accepted,Reason,CandidateMatches,VerifiedInliers,InlierRatio,VerifiedImagePairs,MedianSampsonEpipolarResidual_px,EvidenceSource\n");
        foreach (var e in edges)
        {
            byKey.TryGetValue(e.Evidence.TaskA + "\0" + e.Evidence.TaskB, out var a);
            csv.AppendLine(string.Join(",", new[]
            {
                Q(e.Evidence.TaskA), Q(e.Evidence.TaskB), e.Accepted ? "true" : "false", Q(e.Reason),
                e.Evidence.CandidateMatches.ToString(CultureInfo.InvariantCulture),
                e.Evidence.VerifiedInliers.ToString(CultureInfo.InvariantCulture),
                e.Evidence.InlierRatio.ToString("R", CultureInfo.InvariantCulture),
                (a?.VerifiedImagePairs ?? 0).ToString(CultureInfo.InvariantCulture),
                double.IsFinite(e.Evidence.MedianGeometricResidualPx)
                    ? e.Evidence.MedianGeometricResidualPx.ToString("R", CultureInfo.InvariantCulture) : "",
                Q(e.Evidence.EvidenceSource)
            }));
        }
        File.WriteAllText(path, csv.ToString(), new UTF8Encoding(true));
    }

    private static void WriteComponentsCsv(string path, Hce600TaskLinkGraph.Result graph)
    {
        var csv = new StringBuilder("Component,Task,Status\n");
        foreach (var c in graph.Components)
            foreach (string task in c.Tasks)
                csv.AppendLine($"{c.Index},{Q(task)},CONNECTED");
        foreach (string task in graph.IsolatedTasks)
            csv.AppendLine($"0,{Q(task)},ISOLATED");
        File.WriteAllText(path, csv.ToString(), new UTF8Encoding(true));
    }

    private static RunResult WriteBlockedResult(string workspace, int tasks, int images,
        int candidates, Hce600TaskPairCandidateBuilder.Result result, IReadOnlyList<object> featureStatus,
        string message)
    {
        string summary = Path.Combine(workspace, "HCE600_INTER_TASK_GRAPH_QA.json");
        File.WriteAllText(summary, JsonSerializer.Serialize(new
        {
            status = "BLOCKED", expectedTaskCount = 26, discoveredTaskCount = tasks,
            imageCount = images, candidatePairs = candidates, acceptedTaskEdges = 0,
            featureStatus, message, sourceImagesModified = false
        }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        return new RunResult("BLOCKED", workspace, tasks, images, candidates, 0, 0, 0, tasks,
            summary, "", "", message);
    }

    private static async Task RunColmap(string executable, IEnumerable<string> args,
        string workingDirectory, string logPath, CancellationToken token)
    {
        bool batch = executable.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
        var psi = new ProcessStartInfo
        {
            FileName = batch ? (Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe") : executable,
            WorkingDirectory = workingDirectory, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        if (batch) { psi.ArgumentList.Add("/d"); psi.ArgumentList.Add("/c"); psi.ArgumentList.Add(executable); }
        foreach (string arg in args) psi.ArgumentList.Add(arg);
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        using var process = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (stdout) stdout.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (stderr) stderr.AppendLine(e.Data); };
        if (!process.Start()) throw new InvalidOperationException("Не удалось запустить COLMAP: " + executable);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try { await process.WaitForExitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        string output;
        string error;
        lock (stdout) output = stdout.ToString();
        lock (stderr) error = stderr.ToString();
        File.WriteAllText(logPath, output + Environment.NewLine + error, new UTF8Encoding(false));
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"COLMAP завершился с кодом {process.ExitCode}; журнал: {logPath}\n{error}");
    }

    private static double Median(IReadOnlyCollection<double> values)
    {
        if (values.Count == 0) return double.NaN;
        var ordered = values.Where(double.IsFinite).OrderBy(x => x).ToArray();
        if (ordered.Length == 0) return double.NaN;
        int middle = ordered.Length / 2;
        return ordered.Length % 2 == 0 ? (ordered[middle - 1] + ordered[middle]) / 2 : ordered[middle];
    }

    private static string N(double? value) => value.HasValue && double.IsFinite(value.Value)
        ? value.Value.ToString("R", CultureInfo.InvariantCulture) : "";

    private static string Q(string value) => "\"" + (value ?? "").Replace("\"", "\"\"") + "\"";
}
