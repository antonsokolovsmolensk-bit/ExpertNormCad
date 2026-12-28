using System;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ExpertNormCAD.Engines;

namespace ExpertNormCAD.Core;

public static partial class Hce600BlockStitchEngine
{
    public sealed record SparseModelReprojectionQuality(int PointCount, double? MeanReprojectionErrorPx);

    /// <summary>Reads COLMAP points3D.bin and computes the mean stored reprojection error in pixels.</summary>
    public static SparseModelReprojectionQuality ReadSparseModelReprojectionQuality(string modelDirectory)
    {
        string path = Path.Combine(Path.GetFullPath(modelDirectory), "points3D.bin");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        ulong pointCount = reader.ReadUInt64();
        if (pointCount > int.MaxValue)
            throw new InvalidDataException("COLMAP points3D.bin contains an unsupported point count.");
        double errorSum = 0;
        long validErrors = 0;
        for (ulong i = 0; i < pointCount; i++)
        {
            _ = reader.ReadUInt64(); // point3D_id
            _ = reader.ReadDouble(); _ = reader.ReadDouble(); _ = reader.ReadDouble(); // XYZ
            if (reader.ReadBytes(3).Length != 3)
                throw new EndOfStreamException("Truncated RGB value in COLMAP points3D.bin.");
            double error = reader.ReadDouble();
            ulong trackLength = reader.ReadUInt64();
            long remaining = stream.Length - stream.Position;
            if (trackLength > (ulong)Math.Max(0, remaining / 8))
                throw new InvalidDataException("COLMAP points3D.bin has an invalid track length.");
            if (double.IsFinite(error))
            {
                errorSum += error;
                validErrors++;
            }
            stream.Seek(checked((long)trackLength * 8L), SeekOrigin.Current);
        }
        return new SparseModelReprojectionQuality((int)pointCount,
            validErrors > 0 ? errorSum / validErrors : null);
    }

    /// <summary>
    /// Counts raw COLMAP matches that did not pass the configured two-view RANSAC verification.
    /// These are expected non-fatal rejections (e.g. fewer than 15 inliers), not missing data.
    /// RunPooledAsync reports the count and proceeds to Mapper.
    /// </summary>
    public static int CountPooledRansacRejectedRawPairs(
        string databasePath, IReadOnlyCollection<long> pairIds) =>
        Hce600GlobalGraphPreflight.CountMatchedBlockPairsWithoutGeometry(databasePath, pairIds);

    public static IReadOnlyList<string> BuildPooledFeatureExtractionArguments(
        string databasePath, string imagePath, int threads, int maxFeatures)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || string.IsNullOrWhiteSpace(imagePath))
            throw new ArgumentException("Pooled feature extraction paths must be non-empty.");
        if (threads < 1 || maxFeatures < 500)
            throw new ArgumentOutOfRangeException(nameof(threads));
        threads = Hce600LaptopComputePolicy.ClampColmapThreads(threads, AppSettingsManager.Current.Hce600BalancedModeEnabled);
        return new[]
        {
            "feature_extractor", "--database_path", databasePath, "--image_path", imagePath,
            "--ImageReader.single_camera", "1",
            "--FeatureExtraction.use_gpu", "0",
            "--FeatureExtraction.num_threads", Math.Max(1, threads).ToString(CultureInfo.InvariantCulture),
            "--FeatureExtraction.max_image_size", "2400",
            "--SiftExtraction.max_num_features", Math.Min(maxFeatures, 6000).ToString(CultureInfo.InvariantCulture)
        };
    }

    /// <summary>
    /// Explicit pooled execution path. The legacy RunAsync path remains unchanged unless
    /// pooledMode is selected; an existing legacy queue-state.json is an unconditional stop.
    /// </summary>

    /// <summary>
    /// Explicit plan-only pooled replan. It never starts COLMAP/OpenMVS and preserves
    /// the previous pooled manifest before replacing it. Legacy queues are fail-closed.
    /// </summary>
    public static Task<string> ReplanPooledBlocksAsync(
        string sourceRoot, string outputRoot, CancellationToken token,
        IProgress<string>? progress = null, Hce600PooledBlockPlanner.Options? pooledOptions = null) =>
        RunPooledAsync(sourceRoot, outputRoot, matcherOverlap: 8, maxFeatures: 6000,
            threads: Math.Clamp(Environment.ProcessorCount, 1, 8), token: token, progress: progress,
            resumeOnly: false, pooledOptions: pooledOptions, explicitReplan: true, planOnly: true);

    public static async Task<string> RunPooledAsync(
        string sourceRoot,
        string outputRoot,
        int matcherOverlap,
        int maxFeatures,
        int threads,
        CancellationToken token,
        IProgress<string>? progress = null,
        Func<bool>? stopAfterCurrentBlock = null,
        bool resumeOnly = false,
        Hce600PooledBlockPlanner.Options? pooledOptions = null,
        int denseResolutionLevel = 1,
        IReadOnlyCollection<string>? selectedBlockKeys = null,
        bool useOpenClPreprocessing = false,
        bool explicitReplan = false,
        bool planOnly = false,
        bool forceRebuildSelected = false,
        Hce600CameraAccuracyOptions? cameraAccuracyOptions = null,
        Action<int>? stageChanged = null,
        Action<int>? stageSkipped = null,
        Action<int, string>? stageFailed = null,
        Hce600CaptureProfile captureProfile = Hce600CaptureProfile.GroundHce600,
        bool georeferenceOnly = false)
    {
        if (georeferenceOnly && (!resumeOnly || selectedBlockKeys is null || selectedBlockKeys.Count != 1))
            throw new InvalidOperationException("Georeference-only pooled recovery requires Resume mode and exactly one selected block.");
        if (!Directory.Exists(sourceRoot))
            throw new DirectoryNotFoundException("Папка HCE600 не найдена.");
        if (matcherOverlap < 1 || matcherOverlap > 30 || maxFeatures < 500 ||
            maxFeatures > 50000 || threads < 1 || threads > 64)
            throw new ArgumentOutOfRangeException(nameof(matcherOverlap));
        if (explicitReplan && (!planOnly || resumeOnly))
            throw new InvalidOperationException("Explicit Replan is a plan-only operation and cannot run reconstruction.");
        if (planOnly && !explicitReplan)
            throw new InvalidOperationException("Plan-only mode is available only through the explicit Replan command.");

        string source = Path.GetFullPath(sourceRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string output = Path.GetFullPath(outputRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        DirectoryInfo? protectedAncestor = null;
        for (DirectoryInfo? current = new DirectoryInfo(output); current is not null; current = current.Parent)
        {
            if (current.Name.Equals("HCE600_Stitch_Current", StringComparison.OrdinalIgnoreCase) ||
                current.Name.Equals("HCE600_Stitch_Pooled", StringComparison.OrdinalIgnoreCase))
            {
                protectedAncestor = current;
                break;
            }
        }

        // If a caller passes the pooled base folder, continue the newest saved Global run.
        // Never create a new timestamped run while a valid v2 queue manifest already exists.
        if (!resumeOnly && !explicitReplan && protectedAncestor is not null)
        {
            string parent = protectedAncestor.Parent?.FullName
                ?? throw new InvalidOperationException("Protected HCE600 output has no safe parent directory.");
            string? existingRun = protectedAncestor.Name.Equals("HCE600_Stitch_Pooled", StringComparison.OrdinalIgnoreCase)
                ? Hce600PooledRunLocator.FindLatestExistingRun(parent)
                : null;
            if (!string.IsNullOrWhiteSpace(existingRun))
            {
                outputRoot = existingRun;
                output = Path.GetFullPath(existingRun);
                resumeOnly = true;
                progress?.Report("Найден сохранённый pooled Global Graph run; продолжаю без создания нового каталога: " + outputRoot);
            }
            else
            {
                string isolatedName = protectedAncestor.Name + "_GLOBAL_" +
                    DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
                outputRoot = Path.Combine(parent, isolatedName);
                output = Path.GetFullPath(outputRoot);
                progress?.Report("Существующий pooled manifest не найден. Новый Global Graph run будет создан отдельно: " + outputRoot);
            }
        }

        // Also recognize a run directory supplied directly by API callers.
        if (!resumeOnly && !explicitReplan &&
            File.Exists(Hce600PooledManifestStore.GetPath(outputRoot)))
        {
            resumeOnly = true;
            progress?.Report("Передан существующий pooled run с manifest; включён безопасный Resume: " + outputRoot);
        }
        // Enforce profile detection inside the engine too; direct API callers cannot force UAV settings onto HCE600 inputs.
        captureProfile = Hce600CaptureProfileResolver.Resolve(source, captureProfile);
        bool balancedMode = AppSettingsManager.Current.Hce600BalancedModeEnabled;
        threads = Hce600LaptopComputePolicy.ClampColmapThreads(threads, balancedMode);
        progress?.Report($"Профиль {(balancedMode ? "Balanced" : "Laptop Safe")}: COLMAP до {threads} рабочих потоков; OpenMVS до {Hce600LaptopComputePolicy.MaxOpenMvsWorkerThreads}; геометрия и набор кадров не сокращаются.");
        if (explicitReplan)
        {
            for (DirectoryInfo? ancestor = new DirectoryInfo(output); ancestor != null; ancestor = ancestor.Parent)
            {
                if (ancestor.Name.Equals("HCE600_Stitch_Current", StringComparison.OrdinalIgnoreCase) ||
                    ancestor.Name.Equals("HCE600_Stitch_Pooled", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Explicit Replan must write to a new dedicated output directory outside protected legacy HCE600_Stitch_Current/HCE600_Stitch_Pooled folders.");
            }
        }
        if (string.Equals(source, output, StringComparison.OrdinalIgnoreCase) ||
            output.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Каталог результатов не может находиться внутри исходного дерева HCE600.");

        string legacyManifest = Hce600ResumeQueueStore.GetDefaultPath(outputRoot);
        string pooledManifest = Hce600PooledManifestStore.GetPath(outputRoot);
        if (File.Exists(legacyManifest))
            throw new InvalidOperationException("Обнаружен legacy queue-state.json. Pooled-режим запрещён для старой очереди; используйте per-ImageTask режим без перенарезки.");
        if (resumeOnly && !File.Exists(pooledManifest))
            throw new FileNotFoundException("Pooled resume запрошен, но pooled-queue-state.v2.json отсутствует.", pooledManifest);
        string globalGraphPointer = Path.Combine(outputRoot, "_PROCESS_QUEUE", "hce600_global_graph_current.json");
        if (resumeOnly && !File.Exists(globalGraphPointer))
            throw new InvalidDataException("Сохранённая pooled-очередь создана до Global Graph. Она не мигрируется автоматически; выполните отдельный Global Graph Replan в новом каталоге.");

        string colmap = planOnly ? string.Empty : ResolveColmap();
        if (!planOnly && string.IsNullOrWhiteSpace(colmap))
            throw new FileNotFoundException("COLMAP не найден. Укажите путь в Настройках или Tools/COLMAP.");
        string openMvsBin = planOnly ? string.Empty : ResolveOpenMvsBin();
        if (!planOnly && string.IsNullOrWhiteSpace(openMvsBin))
            throw new FileNotFoundException("OpenMVS runtime не найден. Укажите каталог bin в Настройках или Tools/OpenMVS.");

        using var lease = await Task.Run(() => GroundColmapProcessSupervisor.BeginOperation(), token);
        using var resourceMonitor = ComputerPerformanceMonitor.Start("HCE600 — pooled block processing",
            snapshot => progress?.Report("[РЕСУРСЫ] " + snapshot));
        Directory.CreateDirectory(outputRoot);
        string resultsRoot = Path.Combine(outputRoot, "01_РЕЗУЛЬТАТЫ", "POOLED");
        Directory.CreateDirectory(resultsRoot);

        var tasks = DiscoverTasks(source);
        if (tasks.Count == 0)
            throw new InvalidDataException("Не найдены ImageTask с фотографиями и служебными файлами.");

        var identity = LandStarModelCaptureIntakeEngine.Inspect(source, token);
        var identityByDirectory = identity.Tasks
            .GroupBy(t => Path.GetFullPath(Path.Combine(source, t.RelativeDirectory)), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        tasks = tasks.Select(task =>
        {
            string directory = Path.GetFullPath(task.Directory);
            return identityByDirectory.TryGetValue(directory, out var item)
                ? task with { BaseId = item.BaseId, CoordinateShiftId = item.CoordinateShiftId }
                : task;
        }).ToList();

        var taskDirectories = tasks.ToDictionary(x => x.Name, x => Path.GetFullPath(x.Directory),
            StringComparer.OrdinalIgnoreCase);
        var taskInputs = new List<Hce600PooledFrameIntake.TaskInput>();
        var frameFilterReports = new List<object>();
        var frameExclusionMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        bool deferFilterToSavedBlock = resumeOnly && selectedBlockKeys is not null;
        var filterSettings = ExpertNormCAD.Core.AppSettingsManager.Current;
        var filterOptions = new Hce600SmartFrameFilter.Options(
            filterSettings.Hce600SmartFrameFilteringEnabled,
            filterSettings.Hce600DuplicateStepMeters,
            filterSettings.Hce600DuplicateYawDegrees,
            filterSettings.Hce600MaxPoleTiltDegrees);
        filterOptions.Validate();
        var report = new List<string>
        {
            "HCE600 — POOLED BLOCK PROCESSING",
            "Mode: explicit pooled execution; legacy per-ImageTask queue is not modified.",
            "Target block size: " + (pooledOptions ?? new Hce600PooledBlockPlanner.Options()).TargetBlockSize,
            "Source: " + source,
            "Output: " + output,
            "COLMAP: " + colmap,
            "OpenMVS: " + openMvsBin,
            ""
        };

        foreach (var task in tasks)
        {
            token.ThrowIfCancellationRequested();
            string filterRoot = Path.Combine(outputRoot, "_POOLED_INTAKE", SafeName(task.Name));
            Directory.CreateDirectory(filterRoot);
            var filter = Hce600SmartFrameFilter.Filter(task.Directory, task.Images,
                Path.Combine(filterRoot, "HCE600_SMART_FRAME_FILTER_REPORT.csv"), filterOptions, token,
                message => progress?.Report("Pooled smart frame filter " + task.Name + ": " + message));
            foreach (var exclusion in filter.Exclusions)
                frameExclusionMap[Path.GetFullPath(exclusion.ImagePath)] = exclusion.Reason;
            if (!deferFilterToSavedBlock && filter.SelectedImages.Count < 3)
                throw new InvalidDataException("ImageTask " + task.Name + " содержит менее трёх кадров после предварительной фильтрации.");
            // A saved-block resume must first reconstruct its immutable original frame map.
            // Its selected incomplete blocks are filtered below, immediately before COLMAP.
            taskInputs.Add(new Hce600PooledFrameIntake.TaskInput(task.Name, task.Directory,
                deferFilterToSavedBlock ? task.Images : filter.SelectedImages, task.BaseId, task.CoordinateShiftId));
            frameFilterReports.Add(new
            {
                taskName = task.Name,
                options = filterOptions,
                inputCount = filter.InputCount,
                acceptedCount = filter.SelectedImages.Count,
                excludedCount = filter.ExcludedCount,
                excludedByReason = filter.ExcludedByReason,
                unreadableImageCount = filter.UnreadableImageCount,
                elapsedMilliseconds = filter.ElapsedMilliseconds,
                excludedFiles = filter.Exclusions,
                csvReport = filter.ReportCsvPath,
                jsonReport = filter.ReportJsonPath,
                textReport = filter.ReportTextPath,
                filterDeferredToSelectedSavedBlock = deferFilterToSavedBlock
            });
            report.Add($"ImageTask {task.Name}: input={filter.InputCount}; intakeAccepted={(deferFilterToSavedBlock ? task.Images.Count : filter.SelectedImages.Count)}; prefilterAccepted={filter.SelectedImages.Count}; excluded={filter.ExcludedCount}; deferredToBlock={deferFilterToSavedBlock}; reasons={string.Join(", ", filter.ExcludedByReason.Select(x => x.Key + "=" + x.Value))}; BaseId={task.BaseId}; CoordinateShiftId={task.CoordinateShiftId}.");
            foreach (var excluded in filter.Exclusions)
                report.Add($"  EXCLUDED [{excluded.Reason}] {excluded.ImagePath}: {excluded.Details}");
        }

        var intake = Hce600PooledFrameIntake.Build(taskInputs, pooledOptions);
        Hce600GlobalGraphPreflight.Result? globalGraph = null;
        string globalGraphDatabasePath = string.Empty;
        Hce600PooledBlockPlanner.Plan selectedPlan = intake.Plan;
        if (!resumeOnly)
        {
            var registrySourceFrames = new List<Hce600PooledBlockPlanner.Frame>();
            var sourceCaptureIndexByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var task in tasks)
            for (int i = 0; i < task.Images.Count; i++)
            {
                string full = Path.GetFullPath(task.Images[i]);
                string relative = Path.GetRelativePath(task.Directory, full);
                var frame = new Hce600PooledBlockPlanner.Frame(
                    task.Name, relative, full, task.BaseId, task.CoordinateShiftId,
                    null, null, null, null);
                registrySourceFrames.Add(frame);
                sourceCaptureIndexByKey[Hce600PooledBlockPlanner.FrameKey(frame)] = i;
            }
            var registryNamespace = Hce600PooledFrameNamespace.Create(registrySourceFrames);
            var registryControls = registryNamespace.ReadLocalControls(taskDirectories);
            var validKeys = intake.Frames.Select(Hce600PooledBlockPlanner.FrameKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var trackInputs = new List<Hce600GlobalGraphStore.TrackInput>(registrySourceFrames.Count);
            var sourceMap = new Dictionary<string, (string TaskName, string RelativePath)>(StringComparer.Ordinal);
            foreach (var frame in registrySourceFrames)
            {
                string key = Hce600PooledBlockPlanner.FrameKey(frame);
                string id = Hce600GlobalGraphStore.CreateStableFrameId(frame.TaskName, frame.RelativePath);
                registryControls.Controls.TryGetValue(key, out var control);
                double? easting = control?.Easting, northing = control?.Northing, elevation = control?.Elevation;
                trackInputs.Add(new Hce600GlobalGraphStore.TrackInput(
                    id, frame.TaskName, sourceCaptureIndexByKey[key],
                    easting, northing, elevation));
                sourceMap[id] = (frame.TaskName, frame.RelativePath);
            }
            var trackByFrame = Hce600GlobalGraphStore.CalculateTrackDirections(trackInputs)
                .ToDictionary(x => x.FrameId, StringComparer.Ordinal);
            var registryRecords = new List<Hce600GlobalGraphStore.FrameRecord>(registrySourceFrames.Count);
            for (int i = 0; i < registrySourceFrames.Count; i++)
            {
                var frame = registrySourceFrames[i];
                string key = Hce600PooledBlockPlanner.FrameKey(frame);
                string id = Hce600GlobalGraphStore.CreateStableFrameId(frame.TaskName, frame.RelativePath);
                registryControls.Controls.TryGetValue(key, out var control);
                string? exclusion = frameExclusionMap.TryGetValue(frame.FullPath, out string? reason) ? reason : null;
                bool validCoordinates = control?.Easting is double e && double.IsFinite(e) &&
                    control.Northing is double n && double.IsFinite(n) &&
                    control.Elevation is double h && double.IsFinite(h) &&
                    !(e == 0 && n == 0 && h == 0);
                bool accepted = validKeys.Contains(key);
                string status = exclusion is not null
                    ? (exclusion.Contains("manual", StringComparison.OrdinalIgnoreCase) ? "EXCLUDED_MANUAL" :
                       exclusion.Contains("coordinate", StringComparison.OrdinalIgnoreCase) ? "INVALID_COORDINATES" :
                       "INVALID_IMAGE")
                    : !validCoordinates ? "INVALID_COORDINATES"
                    : accepted ? "VALID" : "SUSPECT";
                trackByFrame.TryGetValue(id, out var track);
                long fileSize = 0;
                try { fileSize = new FileInfo(frame.FullPath).Length; } catch { }
                registryRecords.Add(new Hce600GlobalGraphStore.FrameRecord(
                    id, frame.TaskName, sourceCaptureIndexByKey[key], Path.GetFileName(frame.FullPath), frame.FullPath, null,
                    control?.Northing, control?.Easting, control?.Elevation, control?.Yaw,
                    null, null, track?.AzimuthDeg, track?.DistanceM, track?.Source,
                    null, null, null, fileSize, "", status, exclusion, DateTime.UtcNow));
            }
            var preflightTasks = tasks.Select(task =>
            {
                string[] images = intake.Frames.Where(x =>
                        x.TaskName.Equals(task.Name, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(x => task.Images.IndexOfPath(x.FullPath))
                    .Select(x => x.FullPath).ToArray();
                return new Hce600GlobalGraphPreflight.TaskInput(
                    task.Name, task.Directory, images, task.BaseId, task.CoordinateShiftId);
            }).Where(x => x.Images.Count > 0).ToArray();
            var validSourceMap = intake.Frames.ToDictionary(
                x => Hce600GlobalGraphStore.CreateStableFrameId(x.TaskName, x.RelativePath),
                x => (x.TaskName, x.RelativePath), StringComparer.Ordinal);
            globalGraph = await Hce600GlobalGraphPreflight.RunAsync(
                colmap, outputRoot, registryRecords, intake.Frames, preflightTasks,
                validSourceMap, trackInputs, Math.Min(maxFeatures, 6000), threads,
                token, progress).ConfigureAwait(false);
            globalGraphDatabasePath = globalGraph.ColmapDatabasePath;
            if (!globalGraph.Gate.Passed)
                throw new InvalidDataException(
                    "HCE600 Global Graph gate не пройден; mapper не запускался. " +
                    string.Join("; ", globalGraph.Gate.FailedRules) +
                    ". Подробный отчёт: " + globalGraph.ReportPath);
            selectedPlan = globalGraph.Plan;
            report.Add("Global Graph SQLite: " + globalGraph.DatabasePath);
            report.Add("Global Graph gate: PASS; source frames=" + globalGraph.SourceFrameCount +
                "; valid=" + globalGraph.ValidFrameCount + "; candidates=" + globalGraph.CandidatePairCount +
                "; verified=" + globalGraph.VerifiedPairCount + "; blocks=" + globalGraph.Plan.Blocks.Count +
                "; report=" + globalGraph.ReportPath);
        }
        else
        {
            string pointer = File.ReadAllText(globalGraphPointer);
            using var pointerDoc = System.Text.Json.JsonDocument.Parse(pointer);
            bool savedGatePassed = pointerDoc.RootElement.TryGetProperty("gatePassed", out var gateValue) &&
                gateValue.ValueKind == System.Text.Json.JsonValueKind.True;
            if (!savedGatePassed)
                throw new InvalidDataException("Saved Global Graph did not pass its gate; mapper resume is blocked.");
            string relativeDb = pointerDoc.RootElement.GetProperty("databasePath").GetString() ?? "";
            string savedDb = Path.GetFullPath(Path.Combine(outputRoot, relativeDb));
            if (!File.Exists(savedDb))
                throw new FileNotFoundException("Saved Global Graph SQLite is missing; pooled resume is stopped.", savedDb);
            if (!pointerDoc.RootElement.TryGetProperty("colmapDatabasePath", out var colmapDbValue))
                throw new InvalidDataException("Saved pooled pointer predates the shared COLMAP database reference. Resume is stopped rather than re-extracting per-block SIFT; run a fresh Global Graph in an isolated output root.");
            string relativeColmapDb = colmapDbValue.GetString() ?? "";
            globalGraphDatabasePath = Path.GetFullPath(Path.Combine(outputRoot, relativeColmapDb));
            if (!File.Exists(globalGraphDatabasePath))
                throw new FileNotFoundException("Saved shared COLMAP database is missing; pooled resume is stopped.", globalGraphDatabasePath);
        }
        var frameMap = intake.Frames.ToDictionary(Hce600PooledBlockPlanner.FrameKey,
            StringComparer.OrdinalIgnoreCase);
        var frameOrder = intake.Frames.Select((frame, index) => (Key: Hce600PooledBlockPlanner.FrameKey(frame), Index: index))
            .ToDictionary(x => x.Key, x => x.Index, StringComparer.OrdinalIgnoreCase);
        var selectedKeys = selectedBlockKeys is null
            ? null
            : new HashSet<string>(selectedBlockKeys.Where(x => !string.IsNullOrWhiteSpace(x)), StringComparer.Ordinal);
        if (selectedKeys is not null && selectedKeys.Count == 0)
            throw new InvalidOperationException("No pooled block keys were selected.");

        Hce600PooledManifestStore.Snapshot manifest;
        IReadOnlyList<Hce600PooledBlockPlanner.Block> executionBlocks = selectedPlan.Blocks;
        if (resumeOnly)
        {
            manifest = Hce600PooledManifestStore.Load(outputRoot);
            executionBlocks = manifest.Blocks;
            foreach (var block in executionBlocks.Where(x => selectedKeys is null || selectedKeys.Contains(x.Key)))
            {
                foreach (string key in block.Primary.Concat(block.Context))
                    if (!frameMap.ContainsKey(key))
                        throw new InvalidDataException("Saved Global Graph block references a source frame that is no longer available: " + key);
                string fingerprint = Hce600PooledManifestStore.ComputeBlockFingerprint(block, frameMap);
                if (!manifest.States.TryGetValue(block.Key, out var state) ||
                    !string.Equals(state.Fingerprint, fingerprint, StringComparison.Ordinal))
                    throw new InvalidDataException("Global Graph resume stopped: source images or E/N/H/Yaw changed for block " + block.Key);
            }
            report.Add("Resume uses the immutable Primary/Context assignments saved by the successful Global Graph preflight. No replanning or queue migration is performed.");
        }
        else
        {
            if (explicitReplan)
            {
                string priorPlanBackup = Hce600PooledManifestStore.ReplanExplicitly(outputRoot, selectedPlan, intake.Frames);
                report.Add("Explicit Replan: prior pooled manifest archived and SHA-256 verified at " + priorPlanBackup);
            }
            else
            {
                Hce600PooledManifestStore.ValidateNewPlanAllowed(legacyManifest, pooledManifest);
                Hce600PooledManifestStore.SaveNew(outputRoot, selectedPlan, intake.Frames);
            }
            manifest = Hce600PooledManifestStore.Load(outputRoot);
            if (globalGraph is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(globalGraphPointer)!);
                File.WriteAllText(globalGraphPointer, System.Text.Json.JsonSerializer.Serialize(new
                {
                    runId = globalGraph.RunId,
                    databasePath = Path.GetRelativePath(outputRoot, globalGraph.DatabasePath),
                    colmapDatabasePath = Path.GetRelativePath(outputRoot, globalGraph.ColmapDatabasePath),
                    reportPath = Path.GetRelativePath(outputRoot, globalGraph.ReportPath),
                    gatePassed = globalGraph.Gate.Passed,
                    createdUtc = DateTime.UtcNow
                }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            }
        }

        if (selectedKeys is not null)
        {
            var known = executionBlocks.Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
            string[] unknown = selectedKeys.Where(x => !known.Contains(x)).ToArray();
            if (unknown.Length > 0)
                throw new InvalidDataException("Selected pooled blocks are not present in the validated plan: " + string.Join(", ", unknown));
        }

        report.Add("");
        report.Add($"Pooled intake: frames={intake.Frames.Count}; ordinary blocks={executionBlocks.Count(x => !x.IsBridge)}; bridge blocks={executionBlocks.Count(x => x.IsBridge)}.");
        report.Add("Pooled namespace map: exact TaskName/RelativePath identity; staging names are unique and collision-free.");
        report.Add("Local controls: direct E/N/H/Yaw from each ImageTask posFile_NE.txt; no coordinate conversion or pole-height correction.");
        foreach (string warning in intake.Warnings) report.Add("WARNING: " + warning);

        if (planOnly)
        {
            string planReportDirectory = Path.Combine(outputRoot, "_PROCESS_QUEUE");
            Directory.CreateDirectory(planReportDirectory);
            string planReportPath = Path.Combine(planReportDirectory,
                "HCE600_POOLED_REPLAN_REPORT_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) + ".txt");
            report.Add("PLAN ONLY: no COLMAP/OpenMVS stages were started and no block workspace was modified.");
            report.Add("Standalone BRIDGE blocks below 80 frames are folded by the planner; existing block artifacts are untouched.");
            File.WriteAllLines(planReportPath, report, new UTF8Encoding(false));
            string planJsonPath = Path.ChangeExtension(planReportPath, ".json");
            File.WriteAllText(planJsonPath, System.Text.Json.JsonSerializer.Serialize(new
            {
                createdUtc = DateTime.UtcNow,
                sourceRoot = source,
                outputRoot = output,
                frameFiltering = frameFilterReports,
                blockCount = executionBlocks.Count,
                blocks = executionBlocks,
                warnings = intake.Warnings,
                reportTextPath = planReportPath
            }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            progress?.Report("Replan pooled blocks завершён. План и отчёты: " + planReportPath + "; " + planJsonPath);
            return planReportPath;
        }

        var dsmRasters = new List<string>();
        var dtmRasters = new List<string>();
        var dtmEstimateRasters = new List<string>();
        int blockNumber = 0, completed = 0, skipped = 0, failed = 0;
        void AddBlockSurfaceProducts(string sourcePly, int number)
        {
            string? dsm = BuildBlockDsm(sourcePly, resultsRoot, number, true, "POOLED", report, progress);
            if (!string.IsNullOrWhiteSpace(dsm)) dsmRasters.Add(dsm);
            string? dtm = BuildBlockDtmCandidate(sourcePly, resultsRoot, number, "POOLED", report, progress);
            if (!string.IsNullOrWhiteSpace(dtm))
            {
                dtmRasters.Add(dtm);
                string estimate = GetDtmEstimatePath(dtm);
                if (File.Exists(estimate)) dtmEstimateRasters.Add(estimate);
            }
        }

        string NormalizeColmapName(string value) =>
            (value ?? "").Replace('\\', '/').TrimStart('/');

        var globalPrimaryOwners = executionBlocks.SelectMany(block =>
            block.Primary.Select(key =>
            {
                if (!frameMap.TryGetValue(key, out var frame))
                    throw new InvalidDataException("Global Primary owner frame is missing from the source registry: " + key);
                if (!frame.E.HasValue || !frame.N.HasValue || !frame.H.HasValue)
                    throw new InvalidDataException("Global Primary owner has no finite E/N/H: " + key);
                return new Hce600PooledZoneSplitter.PrimaryOwnerCamera(
                    Hce600GlobalGraphStore.CreateStableFrameId(frame.TaskName, frame.RelativePath),
                    block.Key, frame.E.Value, frame.N.Value, frame.H.Value);
            })).ToArray();
        if (globalPrimaryOwners.Length == 0)
            throw new InvalidDataException("Global Graph plan contains no Primary surface owners.");

        Hce600PooledZoneSplitter.Result SaveCameraZonedProducts(
            string georeferencedPly, int number, string blockKey,
            Hce600GeoreferenceResult georeference, bool contributesSurface,
            IReadOnlyCollection<string> primaryColmapNames,
            IReadOnlyList<Hce600RtkCameraResidualRow>? rejectedResidualRows = null)
        {
            // The direct C# Sim3 path may omit optional camera/name collections. Keep the
            // successful georeference and dense PLY, but normalize nullable inputs before zoning.
            if (georeference is null)
                throw new InvalidDataException("C# Sim3 georeference result is null; camera-zoned products cannot be saved.");
            if (string.IsNullOrWhiteSpace(georeferencedPly) || !File.Exists(georeferencedPly))
                throw new FileNotFoundException("Геопривязанное плотное облако для зонального сохранения не найдено.", georeferencedPly);

            var safePrimaryColmapNames = primaryColmapNames ?? Array.Empty<string>();
            var primaryNameSet = safePrimaryColmapNames
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(NormalizeColmapName)
                .SelectMany(x => new[] { x, Path.GetFileName(x) })
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var zoningResidualRows = rejectedResidualRows ?? Array.Empty<Hce600RtkCameraResidualRow>();
            var primaryAccuracy = (georeference.CameraAccuracy ?? Array.Empty<Hce600CameraAccuracy>())
                .Where(camera => camera is not null &&
                    (primaryNameSet.Count == 0 ||
                     primaryNameSet.Contains(NormalizeColmapName(camera.ImagePath)) ||
                     primaryNameSet.Contains(Path.GetFileName(NormalizeColmapName(camera.ImagePath)))))
                .ToArray();
            // The direct C# Sim3 result can carry its per-camera residual report separately
            // while CameraAccuracy is absent. Rehydrate PASS/WARN camera centres from that
            // report so a valid georeferenced dense cloud still reaches WORKING.
            if (primaryAccuracy.Length == 0 && zoningResidualRows.Count > 0)
            {
                primaryAccuracy = zoningResidualRows
                    .Where(row => row is not null &&
                        (row.Status == "PASS" || row.Status == "WARN") &&
                        row.CameraX.HasValue && row.CameraY.HasValue && row.CameraZ.HasValue &&
                        (primaryNameSet.Count == 0 ||
                         primaryNameSet.Contains(NormalizeColmapName(row.ImageName)) ||
                         primaryNameSet.Contains(Path.GetFileName(NormalizeColmapName(row.ImageName)))))
                    .Select(row => new Hce600CameraAccuracy(row.ImageName,
                        row.CameraX!.Value, row.CameraY!.Value, row.CameraZ!.Value,
                        row.PlanResidualMeters ?? double.MaxValue,
                        row.HeightResidualMeters ?? double.MaxValue,
                        true, true, row.Status == "WARN"))
                    .ToArray();
            }
            var rejectedPrimaryAccuracy = zoningResidualRows
                .Where(row => row is not null && row.Status == "REJECT" && row.CameraX.HasValue && row.CameraY.HasValue &&
                    row.CameraZ.HasValue &&
                    (primaryNameSet.Contains(NormalizeColmapName(row.ImageName)) ||
                     primaryNameSet.Contains(Path.GetFileName(NormalizeColmapName(row.ImageName)))))
                .Select(row => new Hce600CameraAccuracy(row.ImageName,
                    row.CameraX!.Value, row.CameraY!.Value, row.CameraZ!.Value,
                    row.PlanResidualMeters ?? double.MaxValue,
                    row.HeightResidualMeters ?? double.MaxValue,
                    false, false, false))
                .ToArray();
            var zoningCameras = primaryAccuracy.Concat(rejectedPrimaryAccuracy).ToArray();
            if (zoningCameras.Length == 0)
                throw new InvalidDataException("No registered Primary or rejected RTK camera centres are available for surface ownership in block " + blockKey + ".");
            string workingDirectory = Path.Combine(resultsRoot, "WORKING", $"block_{number:D4}");
            Directory.CreateDirectory(workingDirectory);
            string workingPly = Path.Combine(workingDirectory, "scene_dense_georef.ply");
            string overviewPly = Path.Combine(resultsRoot, "OVERVIEW", $"block_{number:D4}_OVERVIEW.ply");
            var split = Hce600PooledZoneSplitter.Split(georeferencedPly, workingPly, overviewPly,
                zoningCameras, token, cameraAccuracyOptions.GuardRadiusMeters,
                globalPrimaryOwners, blockKey, cameraAccuracyOptions.GroundCorridorRadiusMeters);
            if (split.WorkingPoints > 0 && contributesSurface)
                AddBlockSurfaceProducts(split.WorkingPath, number);
            string? overviewProductPath = null;
            if (split.OverviewPoints > 0)
                overviewProductPath = Hce600PooledOverviewLayer.Save(resultsRoot, split.OverviewPath, number, blockKey,
                    "Точки отнесены к зонам камер, не прошедших индивидуальные допуски 1:500.",
                    "LOCAL_ENH_CAMERA_ZONED_OVERVIEW", georeference.InlierCameraControls,
                    georeference.RmsResidual, georeference.RmsHeightResidual);
            Hce600ReadyPlyCatalog.PublishBlockProducts(outputRoot, number,
                split.WorkingPoints > 0 ? split.WorkingPath : null, null, overviewProductPath);
            File.WriteAllText(Path.ChangeExtension(workingPly, ".json"),
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    blockKey,
                    layerName = "WORKING",
                    displayLabel = "В геодезических допусках МСК-25",
                    pointCount = split.WorkingPoints,
                    engineeringDtmEligible = contributesSurface && split.WorkingPoints > 0,
                    planPassToleranceMeters = georeference.PlanToleranceMeters,
                    heightPassToleranceMeters = georeference.HeightToleranceMeters,
                    planRejectAboveMeters = georeference.PlanRejectToleranceMeters,
                    heightRejectAboveMeters = georeference.HeightRejectToleranceMeters,
                    passCameraCount = primaryAccuracy.Count(c => c.WithinEngineeringTolerance && !c.Borderline),
                    warningCameraCount = primaryAccuracy.Count(c => c.Borderline),
                    rejectCameraCount = rejectedPrimaryAccuracy.Length,
                    rejectedCameraGuardRadiusMeters = cameraAccuracyOptions.GuardRadiusMeters,
                    groundCorridorRadiusMeters = cameraAccuracyOptions.GroundCorridorRadiusMeters,
                    warningPolicy = "WARN cameras remain in WORKING and must be reviewed in rtk_camera_residuals.csv/.json",
                    cameraAssignment = "nearest registered camera centre in project E/N; OpenMVS does not expose per-point source-camera provenance",
                    createdUtc = DateTime.UtcNow
                }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));
            report.Add($"  Зональное разделение: WORKING={split.WorkingPoints:N0}; OVERVIEW_ONLY={split.OverviewPoints:N0}; PASS={primaryAccuracy.Count(c => c.WithinEngineeringTolerance && !c.Borderline)}; WARN kept in WORKING={primaryAccuracy.Count(c => c.Borderline)}; REJECT cameras guarded={rejectedPrimaryAccuracy.Length}; PASS thresholds ΔEN≤{georeference.PlanToleranceMeters:F3} м, |ΔH|≤{georeference.HeightToleranceMeters:F3} м; reject above ΔEN>{georeference.PlanRejectToleranceMeters:F3} м or |ΔH|>{georeference.HeightRejectToleranceMeters:F3} м.");
            return split;
        }
        foreach (var blockPlan in executionBlocks)
        {
            token.ThrowIfCancellationRequested();
            blockNumber++;
            if (selectedKeys is not null && !selectedKeys.Contains(blockPlan.Key))
                continue;
            DateTime blockStartedUtc = DateTime.UtcNow;
            int activeStage = 0;
            void StartStage(int stage)
            {
                activeStage = stage;
                stageChanged?.Invoke(stage);
            }
            string blockId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(blockPlan.Key)))[..16];
            string workspace = ResolvePooledBlockWorkspacePath(outputRoot, blockId);
            string filterReportRoot = Path.Combine(outputRoot, "_PROCESS_QUEUE", "FRAME_FILTER_REPORTS", blockId);
            string[] keys = blockPlan.Primary.Concat(blockPlan.Context)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            int diagnosticFrameCount = keys.Length;
            void QueueBlockDiagnostics(string status, string message) =>
                Hce600BlockDiagnosticsAutoUploadEngine.Enqueue(outputRoot, workspace, filterReportRoot,
                    resultsRoot, blockId, blockPlan.Key, blockNumber, diagnosticFrameCount,
                    status, message, progress, blockStartedUtc);
            if (keys.Length < 6)
            {
                Hce600PooledManifestStore.UpdateBlockState(outputRoot, blockPlan.Key,
                    "SKIPPED_INSUFFICIENT_CONTROLS", "Block has fewer than six source frames; SfM/georeference was not started.");
                skipped++;
                report.Add($"[{blockNumber}/{executionBlocks.Count}] {blockPlan.Key}: skipped, only {keys.Length} frames.");
                QueueBlockDiagnostics("SKIPPED_INSUFFICIENT_CONTROLS", $"Only {keys.Length} source frames; SfM/georeference was not started.");
                continue;
            }

            progress?.Report($"POOLED {blockNumber}/{executionBlocks.Count}: начало обработки блока {blockPlan.Key} ({keys.Length} кадров).");
            var blockFrames = keys.Select(key => frameMap[key])
                .OrderBy(x => frameOrder[Hce600PooledBlockPlanner.FrameKey(x)])
                .ToList();
            var blockControls = keys.Where(intake.LocalControls.Controls.ContainsKey)
                .ToDictionary(key => key, key => intake.LocalControls.Controls[key],
                    StringComparer.OrdinalIgnoreCase);
            var blockNamespace = Hce600PooledFrameNamespace.Create(blockFrames);
            string imageDir = Path.Combine(workspace, "images");
            string database = Path.Combine(workspace, "database.db");
            string sparse = Path.Combine(workspace, "sparse");
            string txt = Path.Combine(workspace, "sparse_txt");
            string denseWorkspace = Path.Combine(workspace, "colmap_dense");
            string openMvsOutput = Path.Combine(workspace, "openmvs");
            string georeferencedPly = Hce600GeoreferencedBlockCatalog.GetPointCloudPath(workspace);
            string[] sourceImages = blockFrames.Select(x => x.FullPath).ToArray();

            // Read-only ZIP snapshot: never move POOLED_BLOCKS/<blockId>, which may be open in Explorer.
            if (forceRebuildSelected && selectedKeys is not null && selectedKeys.Contains(blockPlan.Key) &&
                Directory.Exists(workspace))
            {
                string backupRoot = Path.Combine(outputRoot, "_PROCESS_QUEUE", "POOLED_BLOCK_BACKUPS", blockId);
                var resultFiles = Directory.EnumerateFiles(resultsRoot, $"pooled_block_{blockNumber:D4}_*.ply", SearchOption.TopDirectoryOnly)
                    .SelectMany(file => File.Exists(file + ".json") ? new[] { file, file + ".json" } : new[] { file }).ToArray();
                string archive = Hce600PooledBlockArchive.CreateAndVerify(workspace, backupRoot, blockPlan.Key, resultFiles);
                progress?.Report("Прежний pooled workspace сохранён в ZIP и проверен SHA-256 без перемещения исходной папки: " + archive);
                workspace = CreatePooledBlockRunWorkspacePath(workspace);
                imageDir = Path.Combine(workspace, "images");
                database = Path.Combine(workspace, "database.db");
                sparse = Path.Combine(workspace, "sparse");
                txt = Path.Combine(workspace, "sparse_txt");
                denseWorkspace = Path.Combine(workspace, "colmap_dense");
                openMvsOutput = Path.Combine(workspace, "openmvs");
                georeferencedPly = Hce600GeoreferencedBlockCatalog.GetPointCloudPath(workspace);
            }

            string existingDenseArtifact = Path.Combine(openMvsOutput, "scene_dense.ply");
            if (blockPlan.IsBridge && keys.Length < 80 &&
                (!File.Exists(existingDenseArtifact) || new FileInfo(existingDenseArtifact).Length < 128))
            {
                Hce600PooledManifestStore.UpdateBlockState(outputRoot, blockPlan.Key,
                    "SKIPPED_SMALL_LEGACY_BRIDGE",
                    "Legacy saved BRIDGE contains fewer than 80 frames and has no reusable dense PLY. It is not relaunched as a standalone COLMAP/OpenMVS block.");
                skipped++;
                report.Add($"[{blockNumber}/{executionBlocks.Count}] {blockPlan.Key}: skipped small legacy BRIDGE ({keys.Length} frames); no dense artifact to recover.");
                QueueBlockDiagnostics("SKIPPED_SMALL_LEGACY_BRIDGE", "Small legacy BRIDGE block was not relaunched.");
                continue;
            }

            var inspection = Hce600GeoreferencedBlockCatalog.Inspect(workspace, blockPlan.Key, sourceImages);
            if (inspection.IsReady)
            {
                string cameraQaReport = Path.Combine(workspace, "HCE600_CAMERA_ACCURACY_RECHECK.csv");
                string cameraQaOutput = Path.Combine(openMvsOutput, "camera_accuracy_only.no-write.ply");
                var cameraQa = blockNamespace.TryGeoreferenceBlock(
                    Path.Combine(txt, "images.txt"), imageDir, blockControls,
                    Path.Combine(openMvsOutput, "scene_dense.ply"), cameraQaOutput,
                    cameraQaReport, cameraAccuracyOptions, writeGeoreferencedPly: false);
                if (cameraQa.Success && cameraQa.CameraAccuracy.Count > 0)
                {
                    var zones = SaveCameraZonedProducts(inspection.PointCloudPath, blockNumber,
                        blockPlan.Key, cameraQa, Hce600PooledBlockPlanner.ContributesSurfaceProducts(blockPlan),
                        blockNamespace.Bindings.Where(x => blockPlan.Primary.Contains(x.FrameKey, StringComparer.OrdinalIgnoreCase))
                            .Select(x => x.ColmapImageName).ToArray());
                    bool hasWorking = zones.WorkingPoints > 0;
                    Hce600PooledManifestStore.UpdateBlockState(outputRoot, blockPlan.Key,
                        hasWorking ? "COMPLETED" : "OVERVIEW",
                        "Существующее облако повторно проверено по индивидуальным невязкам камер и разделено на зоны.");
                    completed++;
                    report.Add($"[{blockNumber}/{executionBlocks.Count}] {blockPlan.Key}: zonal QA recheck; WORKING={zones.WorkingPoints:N0}; OVERVIEW={zones.OverviewPoints:N0}; camera controls={cameraQa.CameraAccuracy.Count}.");
                }
                else
                {
                    string overviewProduct = Hce600PooledOverviewLayer.Save(resultsRoot, inspection.PointCloudPath, blockNumber,
                        blockPlan.Key, "Не удалось получить индивидуальную оценку всех камер; сохранено только для обзора.",
                        "LOCAL_ENH_CAMERA_QA_UNAVAILABLE", inspection.InlierCameraControls,
                        inspection.HorizontalRms, inspection.VerticalRms);
                    Hce600ReadyPlyCatalog.PublishBlockProduct(outputRoot, blockNumber,
                        Hce600ReadyPlyCatalog.ProductKind.OverviewLocal, overviewProduct);
                    Hce600PooledManifestStore.UpdateBlockState(outputRoot, blockPlan.Key, "OVERVIEW",
                        "OVERVIEW_ONLY: Только для обзорности; инженерный DTM не формировался. Product=" + overviewProduct);
                    completed++;
                    report.Add($"[{blockNumber}/{executionBlocks.Count}] {blockPlan.Key}: camera QA unavailable; preserved in OVERVIEW. {cameraQa.Message}");
                }
                string existingCleanup = CleanupCompletedPooledBlockDatabaseCopies(
                    outputRoot, blockId, blockPlan.Key);
                if (!string.IsNullOrWhiteSpace(existingCleanup))
                    report.Add("  Pooled DB cleanup: " + existingCleanup);
                QueueBlockDiagnostics(cameraQa.Success && cameraQa.CameraAccuracy.Count > 0
                    ? (File.Exists(Path.Combine(resultsRoot, "WORKING", $"pooled_block_{blockNumber:D4}_WORKING.json")) ? "COMPLETED" : "OVERVIEW")
                    : "OVERVIEW", "Existing georeferenced block received a camera QA recheck.");
                continue;
            }
            bool selectedSavedResume = deferFilterToSavedBlock && selectedKeys!.Contains(blockPlan.Key);
            bool reuseExistingBlockDatabase = false;
            bool reuseSavedSparseMapper = false;
            string savedMapperModel = Path.Combine(workspace, "sparse_mapper", "0");
            if (selectedSavedResume)
            {
                bool hasDenseArtifact = File.Exists(existingDenseArtifact) && new FileInfo(existingDenseArtifact).Length >= 128;
                bool hasSparseModel = Directory.Exists(sparse) && Directory.GetDirectories(sparse).Any(d =>
                    File.Exists(Path.Combine(d, "images.bin")) &&
                    File.Exists(Path.Combine(d, "cameras.bin")) &&
                    File.Exists(Path.Combine(d, "points3D.bin")));
                bool hasReusableMapperModel =
                    File.Exists(Path.Combine(savedMapperModel, "images.bin")) &&
                    File.Exists(Path.Combine(savedMapperModel, "cameras.bin")) &&
                    File.Exists(Path.Combine(savedMapperModel, "points3D.bin"));
                bool hasOpenMvsScene = File.Exists(Path.Combine(openMvsOutput, "scene.mvs"));
                string[] expectedBlockImageNames = blockNamespace.Bindings
                    .Select(binding => binding.ColmapImageName).ToArray();
                bool hasReusableBlockDatabase = Directory.Exists(workspace) &&
                    Hce600GlobalGraphPreflight.HasReusablePooledBlockDatabase(database, expectedBlockImageNames);
                if (georeferenceOnly && !CanResumeFromSavedMapper(
                    hasReusableBlockDatabase, hasReusableMapperModel))
                    throw new InvalidDataException("Georeference-only recovery stopped: a reusable block database.db and sparse_mapper/0 are both required. Matching/mapper will not be rerun.");
                // Keep a saved block DB when it still contains the complete image/SIFT inventory.
                // Replacing it with a fresh Global Graph snapshot would discard exhaustive raw
                // matches already computed by matches_importer before an interrupted/failed block.
                if (CanResumeFromSavedMapper(hasReusableBlockDatabase, hasReusableMapperModel))
                {
                    reuseExistingBlockDatabase = true;
                    reuseSavedSparseMapper = true;
                    report.Add("  Resume: valid database.db and sparse_mapper/0 found; matching and mapper are skipped even when an OpenMVS scene.mvs from the failed dense attempt exists.");
                    progress?.Report("POOLED " + blockNumber + ": reusable sparse_mapper/0 and block database found; skipping matching and mapper.");
                }
                else if (hasReusableBlockDatabase && !hasDenseArtifact && !hasSparseModel && !hasOpenMvsScene)
                {
                    reuseExistingBlockDatabase = true;
                    report.Add("  Resume: existing block database.db retained; all staged images have SIFT keypoints/descriptors. Existing raw/verified pairs will be reused.");
                    progress?.Report($"POOLED {blockNumber}: resume retains the existing block database and its exhaustive raw/verified pairs.");
                }
                else if (Directory.Exists(workspace) && !hasDenseArtifact && !hasSparseModel && !hasOpenMvsScene)
                {
                    string backupRoot = Path.Combine(outputRoot, "_PROCESS_QUEUE", "POOLED_BLOCK_BACKUPS", blockId);
                    string archive = Hce600PooledBlockArchive.CreateAndVerify(
                        workspace, backupRoot, blockPlan.Key, Array.Empty<string>());
                    report.Add("  Incomplete COLMAP workspace ZIP-архивирован и проверен SHA-256 без перемещения: " + archive);
                    workspace = CreatePooledBlockRunWorkspacePath(workspace);
                    imageDir = Path.Combine(workspace, "images");
                    database = Path.Combine(workspace, "database.db");
                    sparse = Path.Combine(workspace, "sparse");
                    txt = Path.Combine(workspace, "sparse_txt");
                    denseWorkspace = Path.Combine(workspace, "colmap_dense");
                    openMvsOutput = Path.Combine(workspace, "openmvs");
                    georeferencedPly = Hce600GeoreferencedBlockCatalog.GetPointCloudPath(workspace);
                }

                if (!Directory.Exists(workspace))
                {
                    StartStage(1);
                    int originalBlockFrameCount = sourceImages.Length;
                    Directory.CreateDirectory(filterReportRoot);
                    File.WriteAllLines(Path.Combine(filterReportRoot, "HCE600_FRAME_FILTER_ORIGINAL.txt"),
                        sourceImages, new UTF8Encoding(false));
                    var filteredKeys = new List<string>();
                    foreach (var taskGroup in blockFrames.GroupBy(x => x.TaskName, StringComparer.OrdinalIgnoreCase))
                    {
                        var orderedTaskFrames = taskGroup
                            .OrderBy(x => frameOrder[Hce600PooledBlockPlanner.FrameKey(x)]).ToArray();
                        string[] taskImages = orderedTaskFrames.Select(x => x.FullPath).ToArray();
                        var blockFilter = Hce600SmartFrameFilter.Filter(taskDirectories[taskGroup.Key], taskImages,
                            Path.Combine(filterReportRoot, SafeName(taskGroup.Key) + "_HCE600_FRAME_FILTER.csv"),
                            filterOptions, token, message => progress?.Report($"Saved pooled block {blockPlan.Key}: {message}"),
                            minimumAcceptedCount: Math.Min(80, taskImages.Length));
                        var accepted = new HashSet<string>(blockFilter.SelectedImages.Select(Path.GetFullPath),
                            StringComparer.OrdinalIgnoreCase);
                        foreach (var frame in orderedTaskFrames)
                            if (accepted.Contains(Path.GetFullPath(frame.FullPath)))
                                filteredKeys.Add(Hce600PooledBlockPlanner.FrameKey(frame));
                        report.Add($"  Saved-block filter {taskGroup.Key}: input={blockFilter.InputCount}; accepted={blockFilter.SelectedImages.Count}; excluded={blockFilter.ExcludedCount}; reasons={string.Join(", ", blockFilter.ExcludedByReason.Select(x => x.Key + "=" + x.Value))}; reports={blockFilter.ReportCsvPath}");
                    }
                    if (filteredKeys.Count < Math.Min(80, keys.Length))
                        throw new InvalidDataException($"Saved pooled block {blockPlan.Key}: filtering left {filteredKeys.Count} frames, below the protected minimum {Math.Min(80, keys.Length)}.");
                    keys = filteredKeys.ToArray();
                    blockFrames = keys.Select(key => frameMap[key])
                        .OrderBy(x => frameOrder[Hce600PooledBlockPlanner.FrameKey(x)])
                        .ToList();
                    blockControls = keys.Where(intake.LocalControls.Controls.ContainsKey)
                        .ToDictionary(key => key, key => intake.LocalControls.Controls[key], StringComparer.OrdinalIgnoreCase);
                    blockNamespace = Hce600PooledFrameNamespace.Create(blockFrames);
                    sourceImages = blockFrames.Select(x => x.FullPath).ToArray();
                    File.WriteAllLines(Path.Combine(filterReportRoot, "HCE600_FRAME_FILTER_ACCEPTED.txt"),
                        sourceImages, new UTF8Encoding(false));
                    report.Add($"  Saved-block filter result: original={originalBlockFrameCount}; calculation={sourceImages.Length}; minimum={Math.Min(80, originalBlockFrameCount)}; reports={filterReportRoot}.");
                }
            }

            if (Directory.Exists(workspace) && !reuseExistingBlockDatabase)
            {
                // Recovery path: if COLMAP sparse poses and OpenMVS dense PLY already
                // exist, retry only E/N/H georeferencing. Never rerun OpenMVS or overwrite
                // the preserved dense artifacts for a failed final alignment.
                string existingImagesTxt = Path.Combine(txt, "images.txt");
                string existingDensePly = Path.Combine(openMvsOutput, "scene_dense.ply");
                string existingQaManifest = Hce600GeoreferencedBlockCatalog.GetManifestPath(workspace);
                if (!georeferenceOnly && File.Exists(existingImagesTxt) && File.Exists(existingDensePly) &&
                    !File.Exists(existingQaManifest))
                {
                    string repairPly = Path.Combine(openMvsOutput, "scene_dense_georef.repair.tmp.ply");
                    try
                    {
                        blockNamespace.Materialize(imageDir);
                        string repairImagesTxt = existingImagesTxt;
                        string? existingSparseModel = Directory.Exists(sparse)
                            ? Directory.GetDirectories(sparse)
                                .Where(path => File.Exists(Path.Combine(path, "images.bin")) &&
                                    File.Exists(Path.Combine(path, "cameras.bin")) &&
                                    File.Exists(Path.Combine(path, "points3D.bin")))
                                .OrderByDescending(path => new FileInfo(Path.Combine(path, "images.bin")).Length)
                                .FirstOrDefault()
                            : null;
                        if (existingSparseModel is not null && File.Exists(database))
                        {
                            string repairRegisteredModel = Path.Combine(workspace, "sparse_georef_repair");
                            if (!File.Exists(Path.Combine(repairRegisteredModel, "images.bin")))
                            {
                                try
                                {
                                    await Run(colmap, new[]
                                    {
                                        "image_registrator", "--database_path", database,
                                        "--input_path", existingSparseModel,
                                        "--output_path", repairRegisteredModel
                                    }, workspace, token, "POOLED", blockNumber,
                                        "pooled_georeference_repair_image_registrator", progress);
                                }
                                catch (OperationCanceledException) { throw; }
                                catch (Exception ex)
                                {
                                    progress?.Report($"POOLED {blockNumber}: georeference repair keeps original sparse model: {ex.Message}");
                                }
                            }
                            if (File.Exists(Path.Combine(repairRegisteredModel, "images.bin")) &&
                                File.Exists(Path.Combine(repairRegisteredModel, "cameras.bin")) &&
                                File.Exists(Path.Combine(repairRegisteredModel, "points3D.bin")))
                            {
                                string repairTxt = Path.Combine(workspace, "sparse_txt_georef_repair");
                                Directory.CreateDirectory(repairTxt);
                                await Run(colmap, new[]
                                {
                                    "model_converter", "--input_path", repairRegisteredModel,
                                    "--output_path", repairTxt, "--output_type", "TXT"
                                }, workspace, token, "POOLED", blockNumber,
                                    "pooled_georeference_repair_model_converter", progress);
                                string candidateImagesTxt = Path.Combine(repairTxt, "images.txt");
                                if (File.Exists(candidateImagesTxt)) repairImagesTxt = candidateImagesTxt;
                            }
                        }
                        StartStage(6);
                        var repair = blockNamespace.TryGeoreferenceBlock(repairImagesTxt, imageDir,
                            blockControls, existingDensePly, repairPly,
                            Path.Combine(workspace, "HCE600_GEOREFERENCING_REPORT_REPAIR.csv"), cameraAccuracyOptions);
                        if (!repair.Success)
                            throw new InvalidOperationException(repair.Message);

                        if (File.Exists(georeferencedPly))
                        {
                            string backup = georeferencedPly + ".before-repair-" +
                                DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture) + ".ply";
                            File.Move(georeferencedPly, backup, overwrite: false);
                        }
                        File.Move(repairPly, georeferencedPly, overwrite: true);
                        Hce600GeoreferencedBlockCatalog.WriteManifest(workspace, blockPlan.Key,
                            sourceImages.Length, repair, sourceImages);
                        var repairZones = SaveCameraZonedProducts(georeferencedPly, blockNumber, blockPlan.Key,
                            repair, Hce600PooledBlockPlanner.ContributesSurfaceProducts(blockPlan),
                            blockNamespace.Bindings.Where(x => blockPlan.Primary.Contains(x.FrameKey, StringComparer.OrdinalIgnoreCase))
                                .Select(x => x.ColmapImageName).ToArray());
                        bool repairEngineering = repairZones.WorkingPoints > 0;
                        Hce600PooledManifestStore.UpdateBlockState(outputRoot, blockPlan.Key,
                            repairEngineering ? "COMPLETED" : "OVERVIEW",
                            "Recovered E/N/H georeferencing from preserved COLMAP/OpenMVS artifacts; point zones split by individual camera residuals; OpenMVS was not rerun.");
                        completed++;
                        report.Add($"[{blockNumber}/{executionBlocks.Count}] {blockPlan.Key}: {(repairEngineering ? "WORKING" : "OVERVIEW")}; georeference-only repair; OpenMVS not rerun; controls={repair.InlierCameraControls}/{repair.MatchedCameraControls}; RMS EN={repair.RmsResidual:F3}; RMS H={repair.RmsHeightResidual:F3}.");
                        QueueBlockDiagnostics(repairEngineering ? "COMPLETED" : "OVERVIEW",
                            "Georeference-only repair completed; OpenMVS was not rerun.");
                        continue;
                    }
                    catch (Exception repairError)
                    {
                        try { if (File.Exists(repairPly)) File.Delete(repairPly); } catch { }
                        string repairOverviewProduct = string.Empty;
                        if (File.Exists(existingDensePly))
                            repairOverviewProduct = Hce600PooledOverviewLayer.Save(resultsRoot, existingDensePly, blockNumber, blockPlan.Key,
                                "Georeference-only repair failed; preserved dense cloud is unregistered/local COLMAP geometry.",
                                "COLMAP_LOCAL_UNREGISTERED", 0, double.NaN, double.NaN);
                        if (!string.IsNullOrWhiteSpace(repairOverviewProduct))
                            Hce600ReadyPlyCatalog.PublishBlockProduct(outputRoot, blockNumber,
                                Hce600ReadyPlyCatalog.ProductKind.OverviewLocal, repairOverviewProduct);
                        Hce600PooledManifestStore.UpdateBlockState(outputRoot, blockPlan.Key,
                            "NEEDS_REVIEW", "OVERVIEW_ONLY: Только для обзорности; georeference-only repair failed. Product=" + repairOverviewProduct + ". " + repairError.Message);
                        failed++;
                        report.Add($"[{blockNumber}/{executionBlocks.Count}] {blockPlan.Key}: NEEDS_REVIEW; existing dense artifacts preserved; georeference-only repair failed. {repairError.Message}");
                        QueueBlockDiagnostics("NEEDS_REVIEW", "Georeference-only repair failed: " + repairError.Message);
                        continue;
                    }
                }

                if (File.Exists(existingDenseArtifact) && new FileInfo(existingDenseArtifact).Length >= 128)
                {
                    try
                    {
                        string overviewProduct = Hce600PooledOverviewLayer.Save(resultsRoot, existingDenseArtifact, blockNumber, blockPlan.Key,
                            "Existing dense cloud is available, but georeference-only repair prerequisites or a valid QA manifest are missing.",
                            "COLMAP_LOCAL_UNREGISTERED", 0, double.NaN, double.NaN);
                        Hce600ReadyPlyCatalog.PublishBlockProduct(outputRoot, blockNumber,
                            Hce600ReadyPlyCatalog.ProductKind.OverviewLocal, overviewProduct);
                        report.Add($"[{blockNumber}/{executionBlocks.Count}] {blockPlan.Key}: OVERVIEW_ONLY (Только для обзорности) physically preserved; product={overviewProduct}; georeference repair prerequisites unavailable.");
                    }
                    catch (Exception overviewError)
                    {
                        report.Add($"[{blockNumber}/{executionBlocks.Count}] OVERVIEW copy warning: {overviewError.Message}");
                    }
                }
                Hce600PooledManifestStore.UpdateBlockState(outputRoot, blockPlan.Key, "NEEDS_REVIEW", inspection.Reason);
                failed++;
                report.Add($"[{blockNumber}/{executionBlocks.Count}] {blockPlan.Key}: NEEDS_REVIEW; existing workspace preserved. No compatible COLMAP images.txt + OpenMVS scene_dense.ply pair was available for georeference-only repair. {inspection.Reason}");
                QueueBlockDiagnostics("NEEDS_REVIEW", inspection.Reason);
                continue;
            }

            Hce600PooledManifestStore.UpdateBlockState(outputRoot, blockPlan.Key, "RUNNING");
            string selectedModelForRecovery = string.Empty;
            int registeredImagesForRecovery = 0;
            bool sparseRegistrationAcceptedForRecovery = false;
            double? meanReprojectionForRecovery = null;
            string? sparseFallbackPlyForRecovery = null;
            try
            {
                Directory.CreateDirectory(workspace);
                Directory.CreateDirectory(imageDir);
                Directory.CreateDirectory(sparse);
                Directory.CreateDirectory(txt);
                blockNamespace.Materialize(imageDir);
                string posePriorSidecarPath = Path.Combine(workspace, "posFile_NE.txt");
                blockNamespace.WriteLocalNeSidecar(imageDir, blockControls, posePriorSidecarPath);
                if (useOpenClPreprocessing && !reuseSavedSparseMapper)
                {
                    var prep = Hce600OpenClPreprocessor.PreprocessDirectory(imageDir, token,
                        message => progress?.Report($"POOLED {blockNumber}: OpenCV UMat — {message}"));
                    report.Add($"  OpenCV UMat preprocessing: processed={prep.Processed}; OpenCL path={prep.OpenClPath}; CPU fallback={prep.CpuFallback}; failed={prep.Failed}.");
                }

                if (useOpenClPreprocessing && !reuseSavedSparseMapper)
                    throw new InvalidOperationException("OpenCL image preprocessing cannot be combined with reusing Global Graph SIFT descriptors and verified geometry. Disable preprocessing to preserve feature-index identity.");

                string? model = null;
                int minimumRegisteredImages = Hce600BlockStitchEngine.MinimumPooledRegisteredImages(keys.Length);
                bool groundRelativeMapper = captureProfile == Hce600CaptureProfile.GroundHce600;
                string mapperCommand = reuseSavedSparseMapper ? "mapper_resume" : string.Empty;
                var matcherStopwatch = new Stopwatch();
                var mapperStopwatch = new Stopwatch();
                if (reuseSavedSparseMapper)
                {
                    model = savedMapperModel;
                    report.Add("  Resume: sparse_mapper/0 reused without feature matching, matches_importer or mapper.");
                    stageSkipped?.Invoke(2);
                    stageSkipped?.Invoke(3);
                    stageSkipped?.Invoke(4);
                }
                else
                {
                    StartStage(2);
                    var allValidTaskNames = intake.Frames.Select(x => x.TaskName)
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    var virtualToStagedNames = blockNamespace.Bindings.ToDictionary(
                        binding => Hce600GlobalGraphPreflight.BuildVirtualImageName(
                            binding.TaskName, binding.RelativePath, allValidTaskNames),
                        binding => binding.ColmapImageName, StringComparer.Ordinal);
                    if (reuseExistingBlockDatabase)
                    {
                        stageSkipped?.Invoke(2);
                        report.Add("  Block DB resume: existing SQLite database retained; global SIFT descriptors, raw matches and verified geometry are reused without a new snapshot.");
                        progress?.Report($"POOLED {blockNumber}: reusing saved block database.db; no Global Graph snapshot overwrite.");
                    }
                    else
                    {
                        var blockDatabaseSnapshot = Hce600GlobalGraphPreflight.CreateBlockDatabaseFromGlobalGraphSnapshot(
                            globalGraphDatabasePath, database, virtualToStagedNames);
                        stageSkipped?.Invoke(2);
                        report.Add($"  Block DB snapshot: reused global SIFT for {blockDatabaseSnapshot.ImageCount} images; existing two_view_geometries={blockDatabaseSnapshot.ExistingVerifiedPairs:N0}; raw matches={blockDatabaseSnapshot.ExistingRawMatchPairs:N0}. No per-block feature extraction.");
                        progress?.Report($"POOLED {blockNumber}: SQLite Backup API snapshot reused {blockDatabaseSnapshot.ExistingVerifiedPairs:N0} verified global pairs for this block.");
                    }
    
                    // Apply the block-local E/N/H priors to the isolated database snapshot.
                    var stagedPoseImages = blockNamespace.GetStagedImagePaths(imageDir);
                    var posePriors = Hce600ColmapPosePriors.ApplyLocalPositionPriors(
                        database, imageDir, stagedPoseImages,
                        Path.Combine(workspace, "HCE600_POSE_PRIORS_REPORT.csv"),
                        sidecarFilePath: posePriorSidecarPath);
                    report.Add($"  {posePriors.Summary} Report: {posePriors.ReportPath}");
                    progress?.Report($"POOLED {blockNumber}: {posePriors.Summary}");
                    if (!posePriors.Usable)
                        throw new InvalidDataException("Pooled pose-prior mapper requires at least three unambiguous E/N/H priors from posFile_NE.txt. " + posePriors.Summary);
    
                    // Dense all-to-all within Primary + Context. Existing verified pairs from
                    // the Global Graph snapshot are retained; only missing geometry pairs are
                    // sent to COLMAP, which reuses the already stored SIFT descriptors.
                    matcherStopwatch = Stopwatch.StartNew();
                    string pooledMatchList = Path.Combine(workspace, "pooled_exhaustive_missing_pairs.txt");
                    var pooledPairList = Hce600GlobalGraphPreflight.WriteMissingBlockPairsList(
                        database, pooledMatchList, token);
                    report.Add($"  Exhaustive block matching: images={pooledPairList.ImageCount}; possiblePairs={pooledPairList.TotalPossiblePairs:N0}; reusedVerified={pooledPairList.ExistingVerifiedPairs:N0}; missingPairs={pooledPairList.MissingPairIds.Count:N0}; batches={pooledPairList.BatchFiles.Count:N0}.");
                    progress?.Report($"POOLED {blockNumber}: exhaustive intra-block matching; existing geometry reused={pooledPairList.ExistingVerifiedPairs:N0}; missing pairs={pooledPairList.MissingPairIds.Count:N0}.");
                    if (pooledPairList.MissingPairIds.Count > 0)
                    {
                        if (pooledPairList.BatchFiles.Count == 0)
                            throw new InvalidDataException("Exhaustive block matcher found missing pairs but produced no bounded batch files.");
                        StartStage(3);
                        for (int batchIndex = 0; batchIndex < pooledPairList.BatchFiles.Count; batchIndex++)
                        {
                            token.ThrowIfCancellationRequested();
                            string batchPath = pooledPairList.BatchFiles[batchIndex];
                            await Run(colmap, new[]
                            {
                                "matches_importer", "--database_path", database,
                                "--match_list_path", batchPath, "--match_type", "pairs",
                                "--FeatureMatching.use_gpu", "0",
                                "--FeatureMatching.max_num_matches", "8192",
                                "--FeatureMatching.num_threads", Math.Max(1, threads).ToString(CultureInfo.InvariantCulture),
                                "--TwoViewGeometry.max_error", "4",
                                "--TwoViewGeometry.min_num_inliers", "15",
                                "--TwoViewGeometry.min_inlier_ratio", "0.25",
                                "--TwoViewGeometry.confidence", "0.999",
                                "--TwoViewGeometry.max_num_trials", "10000"
                            }, workspace, token, "POOLED", blockNumber,
                                $"pooled_exhaustive_missing_pairs_importer_{batchIndex + 1:D4}", progress);
                            progress?.Report($"POOLED {blockNumber}: exhaustive matching batch {batchIndex + 1}/{pooledPairList.BatchFiles.Count} completed.");
                        }
                        int ransacRejectedRawPairs = CountPooledRansacRejectedRawPairs(
                            database, pooledPairList.MissingPairIds);
                        report.Add($"  RANSAC rejected raw pairs={ransacRejectedRawPairs:N0}; raw matches exist but COLMAP did not create an accepted two_view_geometries row at min_num_inliers=15. This is non-fatal and does not block Mapper.");
                        if (ransacRejectedRawPairs > 0)
                            progress?.Report($"POOLED {blockNumber}: RANSAC rejected raw pairs={ransacRejectedRawPairs:N0}; continuing to COLMAP Mapper.");
                    }
                    else
                    {
                        report.Add("  Exhaustive block matching skipped: all intra-block pairs already have verified geometry.");
                        stageSkipped?.Invoke(3);
                    }
                    matcherStopwatch.Stop();
    
                    StartStage(4);
                    // Keep both reconstruction attempts isolated. A successful process exit is
                    // not proof of a usable model: COLMAP can return ExitCode=0 after registering
                    // only the initial pair. Preserve that model for diagnostics and run the
                    // ordinary mapper against the same saved database/matches when it under-registers.
                    string priorSparse = Path.Combine(workspace, "sparse_mapper");
                    string fallbackSparse = Path.Combine(workspace, "sparse_mapper_fallback");
                    foreach (string mapperOutput in new[] { priorSparse, fallbackSparse })
                    {
                        if (Directory.Exists(mapperOutput))
                            Hce600BlockFileMutation.ExecuteWithAttributeResetRetry(
                                () => Directory.Delete(mapperOutput, recursive: true), mapperOutput);
                        Directory.CreateDirectory(mapperOutput);
                    }
                    // groundRelativeMapper is shared with the Resume path below.
                    var mapperArgs = BuildPooledPosePriorMappingArguments(database, imageDir, priorSparse, threads,
                        captureProfile: captureProfile);
                    mapperCommand = groundRelativeMapper ? "mapper" : "pose_prior_mapper";
                    bool fallbackAttempted = groundRelativeMapper;
                    mapperStopwatch = Stopwatch.StartNew();
                    try
                    {
                        progress?.Report(groundRelativeMapper
                            ? $"POOLED {blockNumber}: запускаю обычный COLMAP mapper в относительной системе; RTK-привязка будет выполнена после SfM."
                            : $"POOLED {blockNumber}: запускаю COLMAP pose_prior_mapper для профиля UAV.");
                        await Run(colmap, mapperArgs, workspace, token, "POOLED", blockNumber,
                            groundRelativeMapper ? "pooled_mapper" : "pooled_pose_prior_mapper", progress);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception priorMapperError)
                    {
                        if (groundRelativeMapper) throw;
                        fallbackAttempted = true;
                        mapperCommand = "mapper_fallback_process_error";
                        progress?.Report($"POOLED {blockNumber}: pose_prior_mapper завершился ошибкой; fallback на обычный mapper для этого блока: {priorMapperError.Message}");
                        report.Add($"  pose_prior_mapper failed; ordinary mapper fallback: {priorMapperError.Message}");
                        var fallbackArgs = BuildPooledPosePriorMappingArguments(database, imageDir, fallbackSparse, threads,
                            usePosePriors: false, captureProfile: captureProfile);
                        await Run(colmap, fallbackArgs, workspace, token, "POOLED", blockNumber, "pooled_mapper_fallback", progress);
                    }
                    static string? FindPooledSparseModel(string root) =>
                        Directory.Exists(root)
                            ? Directory.GetDirectories(root)
                                .Where(d => File.Exists(Path.Combine(d, "images.bin")) &&
                                    File.Exists(Path.Combine(d, "cameras.bin")) &&
                                    File.Exists(Path.Combine(d, "points3D.bin")))
                                .OrderByDescending(d => new FileInfo(Path.Combine(d, "images.bin")).Length)
                                .FirstOrDefault()
                            : null;
    
                    string? priorModel = FindPooledSparseModel(priorSparse);
                    int priorRegisteredImages = priorModel is null ? 0 :
                        Hce600SelectedBlockRunner.CountRegisteredImagesInModel(priorModel);
                    minimumRegisteredImages = Hce600BlockStitchEngine.MinimumPooledRegisteredImages(keys.Length);
                    if (!groundRelativeMapper && !fallbackAttempted && Hce600BlockStitchEngine.ShouldRunPooledOrdinaryMapperFallback(
                        priorRegisteredImages, minimumRegisteredImages))
                    {
                        fallbackAttempted = true;
                        report.Add($"  pose_prior_mapper returned ExitCode=0 but registered only {priorRegisteredImages}/{keys.Length}; below minimum {minimumRegisteredImages}. Running ordinary mapper against the same database.db (no feature extraction or matching).");
                        progress?.Report($"POOLED {blockNumber}: pose_prior_mapper зарегистрировал {priorRegisteredImages}/{keys.Length}; запускаю обычный COLMAP mapper на той же базе без повторного matching.");
                        var fallbackArgs = BuildPooledPosePriorMappingArguments(database, imageDir, fallbackSparse, threads,
                            usePosePriors: false, captureProfile: captureProfile);
                        await Run(colmap, fallbackArgs, workspace, token, "POOLED", blockNumber, "pooled_mapper_fallback_low_registration", progress);
                    }
    
                    string? fallbackModel = FindPooledSparseModel(fallbackSparse);
                    int fallbackRegisteredImages = fallbackModel is null ? 0 :
                        Hce600SelectedBlockRunner.CountRegisteredImagesInModel(fallbackModel);
                    bool preferFallback = Hce600BlockStitchEngine.ShouldPreferPooledOrdinaryMapperFallback(
                        priorRegisteredImages, fallbackRegisteredImages);
                    model = preferFallback ? fallbackModel : priorModel;
                    if (model is null)
                        throw new InvalidOperationException("COLMAP pose_prior_mapper и обычный mapper не сформировали sparse-модель pooled-блока.");
                    if (preferFallback || priorModel is null)
                        mapperCommand = "mapper_fallback";
                    mapperStopwatch.Stop();
                    report.Add($"  Mapper selection: primary={priorRegisteredImages}/{keys.Length}; ordinaryFallback={fallbackRegisteredImages}/{keys.Length}; selected={(preferFallback || priorModel is null ? "ordinary mapper" : mapperCommand)}.");
                }

                // COLMAP mapper may leave usable frames unregistered in the initial model.
                // Expand registration against the already extracted features/matches before
                // OpenMVS so the georeference stage has the maximum available camera poses.
                string selectedModel = model;
                selectedModelForRecovery = selectedModel;
                int selectedRegisteredBeforeImageRegistrator = Hce600SelectedBlockRunner.CountRegisteredImagesInModel(selectedModel);
                string registeredModel = Path.Combine(workspace, "sparse_registered");
                if (reuseSavedSparseMapper)
                {
                    report.Add("  Resume: image_registrator skipped; continuing directly from saved sparse_mapper/0 to model_aligner.");
                }
                else
                {
                    try
                    {
                        // Clear stale output before COLMAP writes a new derived model.
                        if (Directory.Exists(registeredModel))
                            Hce600BlockFileMutation.ExecuteWithAttributeResetRetry(
                                () => Directory.Delete(registeredModel, recursive: true), registeredModel);
                        Directory.CreateDirectory(registeredModel);
                        await Run(colmap, new[]
                        {
                            "image_registrator", "--database_path", database,
                            "--input_path", model, "--output_path", registeredModel
                        }, workspace, token, "POOLED", blockNumber, "pooled_image_registrator", progress);
                        if (File.Exists(Path.Combine(registeredModel, "images.bin")) &&
                            File.Exists(Path.Combine(registeredModel, "cameras.bin")) &&
                            File.Exists(Path.Combine(registeredModel, "points3D.bin")))
                        {
                            int registeredAfterImageRegistrator = Hce600SelectedBlockRunner.CountRegisteredImagesInModel(registeredModel);
                            if (registeredAfterImageRegistrator > selectedRegisteredBeforeImageRegistrator)
                            {
                                selectedModel = registeredModel;
                                progress?.Report($"POOLED {blockNumber}: COLMAP image_registrator expanded registered cameras {selectedRegisteredBeforeImageRegistrator} -> {registeredAfterImageRegistrator}.");
                            }
                            else
                            {
                                report.Add($"  image_registrator added no cameras ({selectedRegisteredBeforeImageRegistrator} -> {registeredAfterImageRegistrator}); preserving the original mapper model and its rigs/frames structure.");
                            }
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        progress?.Report($"POOLED {blockNumber}: image_registrator fallback to mapper model: {ex.Message}");
                    }
                }

                selectedModelForRecovery = selectedModel;
                int registeredImages = Hce600SelectedBlockRunner.CountRegisteredImagesInModel(selectedModel);
                bool sparseRegistrationAccepted = Hce600BlockStitchEngine.IsPooledSparseModelUsable(registeredImages, keys.Length);
                registeredImagesForRecovery = registeredImages;
                sparseRegistrationAcceptedForRecovery = sparseRegistrationAccepted;
                SparseModelReprojectionQuality? reprojectionQuality = null;
                string? reprojectionQualityWarning = null;
                try { reprojectionQuality = Hce600BlockStitchEngine.ReadSparseModelReprojectionQuality(selectedModel); }
                catch (Exception ex) { reprojectionQualityWarning = ex.Message; }
                meanReprojectionForRecovery = reprojectionQuality?.MeanReprojectionErrorPx;
                string sparseQaPath = Path.Combine(workspace, "HCE600_SPARSE_MODEL_QA.json");
                File.WriteAllText(sparseQaPath, System.Text.Json.JsonSerializer.Serialize(new
                {
                    blockKey = blockPlan.Key,
                    inputImages = keys.Length,
                    registeredImages,
                    registeredRatio = registeredImages / (double)Math.Max(1, keys.Length),
                    minimumRegisteredImages,
                    accepted = sparseRegistrationAccepted,
                    benchmarkRegistrationTargetMet = registeredImages / (double)Math.Max(1, keys.Length) >= 0.98,
                    benchmarkReprojectionTargetMet = reprojectionQuality?.MeanReprojectionErrorPx is double reprojectionError && reprojectionError < 1.0,
                    matcherDurationMs = matcherStopwatch.Elapsed.TotalMilliseconds,
                    mapperDurationMs = mapperStopwatch.Elapsed.TotalMilliseconds,
                    sparsePointCount = reprojectionQuality?.PointCount,
                    meanReprojectionErrorPx = reprojectionQuality?.MeanReprojectionErrorPx,
                    reprojectionQualityWarning,
                    mapperCommand,
                    selectedModel
                }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                if (!sparseRegistrationAccepted)
                {
                    string reason = $"Не удалось связать снимки блока (зарегистрировано {registeredImages} из {keys.Length} кадров).";
                    Hce600PooledManifestStore.UpdateBlockState(outputRoot, blockPlan.Key, "NEEDS_REVIEW", reason);
                    report.Add($"[{blockNumber}/{executionBlocks.Count}] {blockPlan.Key}: NEEDS_REVIEW; {reason} Minimum={minimumRegisteredImages}; sparse model and QA were preserved at {sparseQaPath}. OpenMVS and georeferencing were not started.");
                    progress?.Report($"POOLED {blockNumber}: {reason} OpenMVS пропущен; sparse-модель сохранена для диагностики.");
                    failed++;
                    stageSkipped?.Invoke(5);
                    stageSkipped?.Invoke(6);
                    QueueBlockDiagnostics("NEEDS_REVIEW", reason);
                    continue;
                }

                bool benchmarkRegistrationTargetMet = registeredImages / (double)Math.Max(1, keys.Length) >= 0.98;
                bool benchmarkReprojectionTargetMet = reprojectionQuality?.MeanReprojectionErrorPx is double meanErrorTarget && meanErrorTarget < 1.0;
                report.Add($"  Sparse registration QA: {registeredImages}/{keys.Length} ({registeredImages / (double)keys.Length:P1}); benchmark targets: registration >=98%={(benchmarkRegistrationTargetMet ? "PASS" : "NOT MET")}, mean reprojection <1 px={(benchmarkReprojectionTargetMet ? "PASS" : "NOT MET")}; mean error={(reprojectionQuality?.MeanReprojectionErrorPx is double meanError ? meanError.ToString("F3", CultureInfo.InvariantCulture) + " px" : "n/a")}; matcher={matcherStopwatch.Elapsed}; mapper={mapperStopwatch.Elapsed} ({mapperCommand}); minimum={minimumRegisteredImages}; {sparseQaPath}");
                if (reprojectionQualityWarning is not null)
                    report.Add("  Sparse reprojection QA warning: " + reprojectionQualityWarning);
                string imagesTxt;
                string localDensePlyPath = Path.Combine(workspace, "openmvs_local", "scene_dense.ply");
                string pooledSim3TransformPath = Path.Combine(workspace, "HCE600_MODEL_ALIGNER_SIM3.txt");
                bool requiresFilteredDenseRebuild = false;
                bool usedSparseFallback = false;
                Hce600RtkCameraResidualReport? residualReportForZoning = null;
                Hce600Sim3Fit? sim3Fit = null;
                if (groundRelativeMapper)
                {
                    // Preserve a local-coordinate dense cloud before any georeference step.
                    // If Sim3/RTK later fails, this artifact remains visible as an unregistered overview.
                    StartStage(5);
                    string localDenseWorkspace = Path.Combine(workspace, "colmap_dense_local");
                    string localOpenMvsOutput = Path.Combine(workspace, "openmvs_local");
                    if (!File.Exists(localDensePlyPath) || new FileInfo(localDensePlyPath).Length < 128)
                    {
                        string standardDensePly = Path.Combine(openMvsOutput, "scene_dense.ply");
                        if (File.Exists(standardDensePly) && new FileInfo(standardDensePly).Length >= 128)
                            localDensePlyPath = standardDensePly;
                    }
                    if (!File.Exists(localDensePlyPath) || new FileInfo(localDensePlyPath).Length < 128)
                    {
                        string? preservedCandidate = FindExistingPooledRecoveryPly(resultsRoot, blockNumber, blockPlan.Key);
                        if (!string.IsNullOrWhiteSpace(preservedCandidate))
                        {
                            localDensePlyPath = preservedCandidate;
                            report.Add("  Recovery: reusing preserved ANCHOR_CANDIDATE/OVERVIEW_ONLY PLY without rerunning COLMAP or OpenMVS: " + preservedCandidate);
                            progress?.Report("POOLED " + blockNumber + ": found preserved PLY candidate; running only RANSAC Sim3 / RTK QA.");
                        }
                        else
                        {
                            if (georeferenceOnly)
                                throw new FileNotFoundException("Georeference-only recovery found no openmvs_local/scene_dense.ply or matching ANCHOR_CANDIDATE/OVERVIEW PLY. OpenMVS is not allowed in this mode.");
                            int existingUndistortedImages = GroundOpenMvsCpuDenseEngine.CountUndistortedImages(localDenseWorkspace);
                            if (existingUndistortedImages > 0)
                            {
                                report.Add("  RESUME OpenMVS: colmap_dense_local is reused (" + existingUndistortedImages + " undistorted images); image_undistorter is skipped.");
                                progress?.Report("POOLED " + blockNumber + ": Resume reuses " + existingUndistortedImages + " undistorted images.");
                            }
                            else
                            {
                                Directory.CreateDirectory(localDenseWorkspace);
                                await Run(colmap, new[]
                                {
                                    "image_undistorter", "--image_path", imageDir,
                                    "--input_path", selectedModel, "--output_path", localDenseWorkspace,
                                    "--output_type", "COLMAP", "--max_image_size", "2400"
                                }, workspace, token, "POOLED", blockNumber, "pooled_image_undistorter_local", progress);
                                if (GroundOpenMvsCpuDenseEngine.CountUndistortedImages(localDenseWorkspace) == 0)
                                    throw new InvalidDataException("COLMAP image_undistorter не создал локальные undistorted images.");
                            }
                            var localDense = await Task.Run(() => GroundOpenMvsCpuDenseEngine.BuildFromColmapWorkspace(
                                openMvsBin, localDenseWorkspace, localOpenMvsOutput,
                                GroundOpenMvsCpuDenseEngine.DenseAlgorithm.CpuPatchMatch,
                                message => progress?.Report("POOLED " + blockNumber + ": local dense cloud — " + message),
                                token, "pipeline=HCE600-Pooled; block=" + blockPlan.Key + "; coordinates=COLMAP_LOCAL",
                                denseResolutionLevel), token);
                            bool densePlyReady = localDense.Success && File.Exists(localDense.DensePlyPath) &&
                                new FileInfo(localDense.DensePlyPath).Length >= 128;
                            if (!densePlyReady)
                            {
                                if (!ShouldUseSparsePlyFallback(densePlyReady, reprojectionQuality?.MeanReprojectionErrorPx))
                                    throw new InvalidOperationException("OpenMVS не сформировал плотное облако; sparse PLY fallback разрешён только при mean reprojection <1 px. " + localDense.Message);
                                string fallbackPly = Path.Combine(workspace,
                                    "sparse_fallback_ply_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) + ".ply");
                                await Run(colmap, BuildSparsePlyExportArguments(selectedModel, fallbackPly),
                                    workspace, token, "POOLED", blockNumber, "pooled_sparse_fallback_model_converter_ply", progress);
                                if (!GroundOpenMvsCpuDenseEngine.TryReadPlyHeader(fallbackPly,
                                    out long fallbackVertices, out _, out string fallbackPlyError) || fallbackVertices < 1)
                                    throw new InvalidDataException("COLMAP sparse PLY fallback is invalid: " + fallbackPlyError);
                                localDensePlyPath = fallbackPly;
                                sparseFallbackPlyForRecovery = fallbackPly;
                                usedSparseFallback = true;
                                report.Add("  OpenMVS failed; sparse COLMAP model exported to PLY because mean reprojection is below 1 px. C# RANSAC Sim3 will georeference the fallback. PLY=" + fallbackPly + "; vertices=" + fallbackVertices.ToString(CultureInfo.InvariantCulture) + "; OpenMVS=" + localDense.Message);
                                progress?.Report("POOLED " + blockNumber + ": OpenMVS failed; sparse PLY exported for RANSAC Sim3 georeferencing.");
                            }
                            else
                            {
                                localDensePlyPath = localDense.DensePlyPath;
                            }
                        }
                    }
                    report.Add("  Local dense fallback: scene_dense.ply сохранён в block workspace до Sim3/RTK; слой продукта будет назначен только после завершения RTK QA.");
                    progress?.Report($"POOLED {blockNumber}: локальное scene_dense.ply сохранено до геопривязки.");
                }
                if (groundRelativeMapper)
                {
                    // Export the unaligned model only to obtain the exact registered image names.
                    string preAlignTxt = Path.Combine(workspace, "sparse_txt_pre_alignment");
                    // If image_registrator added no cameras, selectedModel is still the untouched
                    // mapper output. COLMAP 4.1.1 may rewrite rigs/frames even without new images.
                    Directory.CreateDirectory(preAlignTxt);
                    IReadOnlyList<string> preAlignImageNames;
                    try
                    {
                        await Run(colmap, new[]
                        {
                            "model_converter", "--input_path", selectedModel,
                            "--output_path", preAlignTxt, "--output_type", "TXT"
                        }, workspace, token, "POOLED", blockNumber, "pooled_model_converter_pre_alignment", progress);
                        string preAlignImagesTxt = Path.Combine(preAlignTxt, "images.txt");
                        if (!File.Exists(preAlignImagesTxt))
                            throw new InvalidDataException("COLMAP model_converter не создал images.txt для model_aligner.");
                        preAlignImageNames = Hce600ColmapGeoreference.ReadRegisteredImageNames(preAlignImagesTxt);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception converterError)
                    {
                        string binaryImages = Path.Combine(selectedModel, "images.bin");
                        if (!File.Exists(binaryImages))
                            throw new InvalidDataException("COLMAP model_converter завершился ошибкой, а images.bin для C# fallback отсутствует.", converterError);
                        preAlignImageNames = Hce600ColmapGeoreference.ReadRegisteredImageNamesFromBinary(binaryImages);
                        if (preAlignImageNames.Count == 0)
                            throw new InvalidDataException("C# fallback прочитал ноль зарегистрированных кадров из images.bin.", converterError);
                        report.Add($"  Pre-alignment model_converter fallback: parsed {preAlignImageNames.Count} registered image names directly from images.bin; converter error: {converterError.Message}");
                    }

                    string alignerReferences = Path.Combine(workspace, "HCE600_MODEL_ALIGNER_REFERENCE_IMAGES.txt");
                    int alignerReferenceCount = blockNamespace.WriteModelAlignerReferenceFile(
                        alignerReferences, blockControls, preAlignImageNames);
                    if (alignerReferenceCount < 6)
                        throw new InvalidDataException($"Для C# RANSAC Sim3 найдено только {alignerReferenceCount} зарегистрированных кадров с E/N/H; требуется минимум 6.");
                    string alignedModel = Path.Combine(workspace, "sparse_aligned_full_ransac");
                    string alignerTransform = pooledSim3TransformPath;
                    string alignmentSignature = Hce600PooledSparseModelQa.ComputeAlignmentInputSignature(
                        selectedModel, alignerReferences);
                    // Robust C# RANSAC + Umeyama SVD: reject centimetre-inconsistent camera
                    // centres before transforming either sparse model or the preserved dense PLY.
                    sim3Fit = Hce600RansacSim3.FitFromFiles(
                        Path.Combine(preAlignTxt, "images.txt"), alignerReferences);
                    Hce600RansacSim3.WriteTransform(alignerTransform, sim3Fit);
                    string alignedMetadata = Path.Combine(alignedModel, "HCE600_SPARSE_ALIGNED_FULL.meta.json");
                    bool reuseAlignedFull = Directory.Exists(alignedModel);
                    if (reuseAlignedFull)
                    {
                        if (!File.Exists(Path.Combine(alignedModel, "images.bin")) ||
                            !File.Exists(Path.Combine(alignedModel, "cameras.bin")) ||
                            !File.Exists(Path.Combine(alignedModel, "points3D.bin")) ||
                            !File.Exists(alignedMetadata))
                            throw new InvalidDataException("sparse_aligned_full уже существует, но не имеет полного набора COLMAP-файлов и метаданных происхождения; неизменяемая модель сохранена, перезапись запрещена.");
                        using var metadataDocument = System.Text.Json.JsonDocument.Parse(File.ReadAllText(alignedMetadata));
                        string savedSignature = metadataDocument.RootElement.GetProperty("alignmentInputSignature").GetString() ?? string.Empty;
                        if (!savedSignature.Equals(alignmentSignature, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Существующая sparse_aligned_full относится к другому исходному sparse-моделю или набору RTK-привязок; модель сохранена без перезаписи.");
                        report.Add("  sparse_aligned_full: immutable C# Sim3 model reused; input signature matches.");
                    }
                    else
                    {
                        string alignedBuild = Path.Combine(workspace, "sparse_aligned_full_BUILD");
                        if (Directory.Exists(alignedBuild))
                            Hce600BlockFileMutation.ExecuteWithAttributeResetRetry(
                                () => Directory.Delete(alignedBuild, recursive: true), alignedBuild);

                        // Transform the original binary model in C#: preserve every 2D observation
                        // and 3D track verbatim. Never serialize long images.txt tracks and feed
                        // them back through COLMAP model_converter (the TXT -> BIN path can crash).
                        var binaryTransform = Hce600ColmapBinarySim3.TransformModel(
                            selectedModel, alignedBuild, sim3Fit);
                        if (!File.Exists(Path.Combine(alignedBuild, "images.bin")) ||
                            !File.Exists(Path.Combine(alignedBuild, "cameras.bin")) ||
                            !File.Exists(Path.Combine(alignedBuild, "points3D.bin")))
                            throw new InvalidDataException("C# binary Sim3 transform did not create a complete sparse model.");
                        report.Add($"  C# binary Sim3: cameras={binaryTransform.Cameras}; images={binaryTransform.Images}; " +
                            $"2D observations preserved={binaryTransform.Observations}; 3D points={binaryTransform.Points3D}; " +
                            $"track elements preserved={binaryTransform.TrackElements}; no TXT->BIN converter invoked.");
                        File.WriteAllText(Path.Combine(alignedBuild, "HCE600_SPARSE_ALIGNED_FULL.meta.json"),
                            System.Text.Json.JsonSerializer.Serialize(new
                            {
                                schema = "HCE600_SPARSE_ALIGNED_FULL_V2_RANSAC_UMEYAMA",
                                createdUtc = DateTime.UtcNow,
                                alignmentInputSignature = alignmentSignature,
                                sourceModel = selectedModel,
                                referenceFile = alignerReferences,
                                transformFile = alignerTransform,
                                referenceCameraCount = alignerReferenceCount,
                                algorithm = "CSharp_RANSAC_Umeyama_SVD",
                                inlierPlanThresholdMeters = Hce600RansacSim3.InlierPlanThresholdMeters,
                                inlierHeightThresholdMeters = Hce600RansacSim3.InlierHeightThresholdMeters,
                                inlierCameraCount = sim3Fit.InlierImageNames.Count,
                                scale = sim3Fit.Scale,
                                rmsPlanMeters = sim3Fit.RmsPlanMeters,
                                rmsHeightMeters = sim3Fit.RmsHeightMeters
                            }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }),
                            new UTF8Encoding(false));
                        Directory.Move(alignedBuild, alignedModel);
                        report.Add("  sparse_aligned_full: C# RANSAC + Umeyama SVD Sim3 model committed; COLMAP model_aligner was not invoked.");
                    }
                    selectedModel = alignedModel;
                    report.Add($"  C# RANSAC + Umeyama SVD Sim3: reference cameras={alignerReferenceCount}; inliers={sim3Fit.InlierImageNames.Count}; RMS plan={sim3Fit.RmsPlanMeters:F4} m; RMS height={sim3Fit.RmsHeightMeters:F4} m; threshold=0.10 m; transform={alignerTransform}.");
                }

                if (groundRelativeMapper)
                {
                    string fullTxt = Path.Combine(workspace, "sparse_aligned_full_txt");
                    Directory.CreateDirectory(fullTxt);
                    await Run(colmap, new[]
                    {
                        "model_converter", "--input_path", selectedModel,
                        "--output_path", fullTxt, "--output_type", "TXT"
                    }, workspace, token, "POOLED", blockNumber, "pooled_model_converter_aligned_full", progress);
                    string fullImagesTxt = Path.Combine(fullTxt, "images.txt");
                    string fullPointsTxt = Path.Combine(fullTxt, "points3D.txt");
                    if (!File.Exists(fullImagesTxt) || !File.Exists(fullPointsTxt))
                        throw new InvalidDataException("Не удалось экспортировать sparse_aligned_full в TXT для RTK QA.");

                    var residualReport = Hce600PooledSparseModelQa.BuildResidualReport(
                        Hce600ColmapGeoreference.ReadRegisteredCameraCenters(fullImagesTxt),
                        blockNamespace, blockControls);
                    residualReportForZoning = residualReport;
                    string residualCsv = Path.Combine(workspace, "rtk_camera_residuals.csv");
                    string residualJson = Path.Combine(workspace, "rtk_camera_residuals.json");
                    string excludedNames = Path.Combine(workspace, "HCE600_RTK_EXCLUDE_IMAGE_NAMES.txt");
                    Hce600PooledSparseModelQa.WriteResidualReports(
                        residualReport, residualCsv, residualJson, excludedNames);
                    report.Add($"  RTK residual QA: registered={residualReport.RegisteredCameras}; PASS (plan≤0.05 m, height≤0.08 m)={residualReport.Accepted}; WARN kept (plan≤0.10 m, height≤0.10 m)={residualReport.WarningKept}; REJECT (>0.10 m on either axis)={residualReport.ExclusionCandidates}; no RTK kept for anchor review={residualReport.WithoutRtk}. Reports: {residualCsv}; {residualJson}.");
                    requiresFilteredDenseRebuild = Hce600PooledSparseModelQa.ShouldRebuildDenseForRejectedCoreCameras(residualReport, blockPlan.Primary);
                    report.Add("  RTK dense rebuild policy: threshold=10% primary cameras (minimum 2 REJECT).");

                    if (requiresFilteredDenseRebuild)
                    {
                        string filteredModel = Path.Combine(workspace, "sparse_openmvs_filtered");
                        if (Directory.Exists(filteredModel))
                            Hce600BlockFileMutation.ExecuteWithAttributeResetRetry(
                                () => Directory.Delete(filteredModel, recursive: true), filteredModel);

                        var filterStats = Hce600ColmapBinaryFilter.FilterModel(
                            selectedModel, filteredModel, excludedNames);
                        if (!File.Exists(Path.Combine(filteredModel, "images.bin")) ||
                            !File.Exists(Path.Combine(filteredModel, "cameras.bin")) ||
                            !File.Exists(Path.Combine(filteredModel, "points3D.bin")))
                            throw new InvalidDataException("C# binary RTK filter did not create a complete sparse_openmvs_filtered model.");
                        report.Add($"  C# binary RTK filter: images={filterStats.RetainedImages}/{filterStats.SourceImages}; " +
                            $"excluded={filterStats.ExcludedImages}; points={filterStats.RetainedPoints}/{filterStats.SourcePoints}; " +
                            $"tracks={filterStats.RetainedTrackElements}/{filterStats.SourceTrackElements}; " +
                            $"cleared dangling 2D references={filterStats.ClearedImageObservations}; " +
                            "cameras.bin copied unchanged; external COLMAP image_deleter was not invoked.");

                        // Keep the established read-only TXT export for the existing graph/coverage QA.
                        // Filtering and track repair themselves are performed entirely on the BIN model above.
                        string filteredTxt = Path.Combine(workspace, "sparse_openmvs_filtered_txt");
                        Directory.CreateDirectory(filteredTxt);
                        await Run(colmap, new[]
                        {
                            "model_converter", "--input_path", filteredModel,
                            "--output_path", filteredTxt, "--output_type", "TXT"
                        }, workspace, token, "POOLED", blockNumber, "pooled_model_converter_filtered", progress);
                        string filteredImagesTxt = Path.Combine(filteredTxt, "images.txt");
                        string filteredPointsTxt = Path.Combine(filteredTxt, "points3D.txt");
                        if (!File.Exists(filteredImagesTxt) || !File.Exists(filteredPointsTxt))
                            throw new InvalidDataException("Не удалось экспортировать sparse_openmvs_filtered для проверки геометрии.");

                        var integrity = Hce600PooledSparseModelQa.EvaluateFilteredModel(
                            fullImagesTxt, fullPointsTxt, filteredImagesTxt, filteredPointsTxt, residualReport);
                        string integrityPath = Path.Combine(workspace, "HCE600_SPARSE_OPENMVS_FILTER_QA.json");
                        File.WriteAllText(integrityPath,
                            System.Text.Json.JsonSerializer.Serialize(new { filter = filterStats, integrity },
                                new System.Text.Json.JsonSerializerOptions { WriteIndented = true }),
                            new UTF8Encoding(false));
                        report.Add($"  sparse_openmvs_filtered integrity: valid={integrity.IsValid}; cameras={integrity.FilteredCameraCount}/{integrity.FullCameraCount}; largest component={integrity.LargestComponentCameras} ({integrity.LargestComponentShare:P1}); isolated={integrity.IsolatedCameras}; coverage={integrity.CoverageRatio:P1}; RMS plan/height={integrity.RmsPlanMeters:F4}/{integrity.RmsHeightMeters:F4} m from {integrity.RmsCameraCount} RTK cameras; centimetre-connected acceptance={integrity.CentimetreConnectedAcceptance}; observations={integrity.TrackObservations}; QA={integrityPath}.");
                        int expectedFilteredCameras = residualReport.RegisteredCameras - residualReport.ExclusionCandidates;
                        if (filterStats.RetainedImages != (ulong)expectedFilteredCameras ||
                            integrity.FilteredCameraCount != expectedFilteredCameras)
                            throw new InvalidDataException($"C# binary filter retained {filterStats.RetainedImages} images, but RTK report expected {expectedFilteredCameras}; filtered model was rejected.");
                        if (!integrity.IsValid)
                            throw new InvalidDataException("RTK-фильтрация нарушила целостность sparse-модели; OpenMVS остановлен. Полная sparse_aligned_full и отчёты сохранены. " + string.Join("; ", integrity.Failures));
                        selectedModel = filteredModel;
                    }
                    else if (residualReport.ExclusionCandidates > 0)
                    {
                        report.Add("RTK REJECT cameras below primary-core threshold; no dense rebuild required.");
                    }
                }

                if (groundRelativeMapper && requiresFilteredDenseRebuild && File.Exists(localDensePlyPath))
                {
                    // The dense cloud is already complete. The filtered sparse model is
                    // retained for RTK QA, while the existing local PLY is Sim3-transformed
                    // exactly once below; rejected camera zones are removed by product zoning.
                    requiresFilteredDenseRebuild = false;
                    report.Add("  RTK filter: reusing existing openmvs_local/scene_dense.ply; C# Sim3 will be applied once to the ready dense cloud, and REJECT camera zones will be excluded during WORKING routing. OpenMVS dense rebuild is skipped.");
                }
                else if (georeferenceOnly && requiresFilteredDenseRebuild)
                {
                    if (!File.Exists(localDensePlyPath))
                        throw new FileNotFoundException("Georeference-only RTK filtering requires the existing openmvs_local/scene_dense.ply.", localDensePlyPath);
                    requiresFilteredDenseRebuild = false;
                    report.Add("  Georeference-only mode: the ready local dense PLY is preserved for one C# Sim3 transform; rejected camera zones are excluded during WORKING routing.");
                }

                Directory.CreateDirectory(txt);
                await Run(colmap, new[]
                {
                    "model_converter", "--input_path", selectedModel,
                    "--output_path", txt, "--output_type", "TXT"
                }, workspace, token, "POOLED", blockNumber, "pooled_model_converter", progress);
                imagesTxt = Path.Combine(txt, "images.txt");
                if (!File.Exists(imagesTxt))
                    throw new InvalidDataException("COLMAP model_converter не создал images.txt после SfM/model_aligner.");

                string finalDensePlyPath;
                if (groundRelativeMapper && usedSparseFallback && requiresFilteredDenseRebuild)
                {
                    string filteredFallbackPly = Path.Combine(workspace,
                        "sparse_filtered_fallback_ply_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) + ".ply");
                    await Run(colmap, BuildSparsePlyExportArguments(selectedModel, filteredFallbackPly),
                        workspace, token, "POOLED", blockNumber, "pooled_filtered_sparse_fallback_model_converter_ply", progress);
                    if (!GroundOpenMvsCpuDenseEngine.TryReadPlyHeader(filteredFallbackPly,
                        out long filteredFallbackVertices, out _, out string filteredFallbackError) || filteredFallbackVertices < 1)
                        throw new InvalidDataException("Filtered sparse PLY fallback is invalid: " + filteredFallbackError);
                    finalDensePlyPath = filteredFallbackPly;
                    report.Add("  RTK core REJECT threshold met; exported the already Sim3-aligned filtered sparse model instead of retrying failed OpenMVS. PLY=" + filteredFallbackPly + "; vertices=" + filteredFallbackVertices.ToString(CultureInfo.InvariantCulture));
                }
                else if (groundRelativeMapper && !requiresFilteredDenseRebuild)
                {
                    Hce600RansacSim3.TransformDensePly(
                        localDensePlyPath, georeferencedPly, sim3Fit ?? throw new InvalidOperationException("RANSAC Sim3 was not fitted before PLY transform."));
                    finalDensePlyPath = georeferencedPly;
                    report.Add(usedSparseFallback
                        ? "  Sparse fallback Sim3: COLMAP sparse PLY transformed to MSK-25 by C# RANSAC + Umeyama; OpenMVS was not rerun."
                        : "  Dense Sim3: local scene_dense.ply transformed with C# RANSAC Sim3; OpenMVS was not rerun.");
                }
                else
                {
                    await Run(colmap, new[]
                    {
                        "image_undistorter", "--image_path", imageDir,
                        "--input_path", selectedModel, "--output_path", denseWorkspace,
                        "--output_type", "COLMAP", "--max_image_size", "2400"
                    }, workspace, token, "POOLED", blockNumber, "pooled_image_undistorter", progress);
                    if (GroundOpenMvsCpuDenseEngine.CountUndistortedImages(denseWorkspace) == 0)
                        throw new InvalidDataException("COLMAP image_undistorter не создал undistorted images.");

                    StartStage(5);
                    var dense = await Task.Run(() => GroundOpenMvsCpuDenseEngine.BuildFromColmapWorkspace(
                        openMvsBin, denseWorkspace, openMvsOutput,
                        GroundOpenMvsCpuDenseEngine.DenseAlgorithm.CpuPatchMatch,
                        message => progress?.Report($"POOLED {blockNumber}: {message}"), token,
                        $"pipeline=HCE600-Pooled; block={blockPlan.Key}; coordinates=MSK25_FILTERED",
                        denseResolutionLevel), token);
                    if (!dense.Success)
                        throw new InvalidOperationException("OpenMVS filtered dense reconstruction failed: " + dense.Message);
                    finalDensePlyPath = dense.DensePlyPath;
                }

                StartStage(6);
                var georeference = blockNamespace.TryGeoreferenceBlock(imagesTxt, imageDir,
                    blockControls, finalDensePlyPath, georeferencedPly,
                    Path.Combine(workspace, "HCE600_GEOREFERENCING_REPORT.csv"),
                    cameraAccuracyOptions, writeGeoreferencedPly: !groundRelativeMapper);
                if (!georeference.Success)
                    throw new InvalidOperationException("Pooled E/N/H camera QA failed: " + georeference.Message);
                if (groundRelativeMapper)
                {
                    if (!string.Equals(finalDensePlyPath, georeferencedPly, StringComparison.OrdinalIgnoreCase))
                        File.Copy(finalDensePlyPath, georeferencedPly, overwrite: true);
                    georeference.GeoreferencedPlyPath = georeferencedPly;
                }

                Hce600GeoreferencedBlockCatalog.WriteManifest(workspace, blockPlan.Key,
                    sourceImages.Length, georeference, sourceImages);
                var zones = SaveCameraZonedProducts(georeferencedPly, blockNumber, blockPlan.Key,
                    georeference, Hce600PooledBlockPlanner.ContributesSurfaceProducts(blockPlan),
                    blockNamespace.Bindings.Where(x => blockPlan.Primary.Contains(x.FrameKey, StringComparer.OrdinalIgnoreCase))
                        .Select(x => x.ColmapImageName).ToArray(), residualReportForZoning?.Rows);
                bool engineeringEligible = zones.WorkingPoints > 0;
                string overviewOnlyProduct = Path.Combine(resultsRoot, "OVERVIEW",
                    $"block_{blockNumber:D4}_OVERVIEW_ONLY_ТОЛЬКО_ДЛЯ_ОБЗОРНОСТИ.ply");
                string layerStatusNote = zones.OverviewPoints > 0
                    ? " OVERVIEW_ONLY: Только для обзорности; product=" + overviewOnlyProduct + "."
                    : string.Empty;
                Hce600PooledManifestStore.UpdateBlockState(outputRoot, blockPlan.Key,
                    engineeringEligible ? "COMPLETED" : "OVERVIEW",
                    (engineeringEligible
                        ? "WORKING сформирован; PASS/WARN остаются в рабочем расчёте, WARN помечены в RTK отчёте."
                        : "WORKING не сформирован; блок сохранён только как OVERVIEW_ONLY: Только для обзорности.") +
                    layerStatusNote);
                completed++;
                string completionMessage = $"{(engineeringEligible ? "WORKING" : "OVERVIEW_ONLY")}; WORKING points={zones.WorkingPoints:N0}; OVERVIEW_ONLY points={zones.OverviewPoints:N0}; frames={keys.Length}; controls={georeference.InlierCameraControls}/{georeference.MatchedCameraControls}; RMS EN={georeference.RmsResidual:F3}; RMS H={georeference.RmsHeightResidual:F3}.";
                report.Add($"[{blockNumber}/{executionBlocks.Count}] {blockPlan.Key}: {(blockPlan.IsBridge ? "BRIDGE/TIE-ONLY" : "SURFACE")}; {completionMessage}");
                if (georeferenceOnly)
                {
                    report.Add("  Georeference-only: database.db and SQLite -wal/-shm sidecars are preserved; no database cleanup is performed.");
                }
                else
                {
                    string databaseCleanup = CleanupCompletedPooledBlockDatabaseCopies(
                        outputRoot, blockId, blockPlan.Key);
                    if (!string.IsNullOrWhiteSpace(databaseCleanup))
                    {
                        report.Add("  Pooled DB cleanup: " + databaseCleanup);
                        progress?.Report($"POOLED {blockNumber}: {databaseCleanup}");
                    }
                }
                QueueBlockDiagnostics(engineeringEligible ? "COMPLETED" : "OVERVIEW", completionMessage);
            }
            catch (OperationCanceledException)
            {
                Hce600PooledManifestStore.UpdateBlockState(outputRoot, blockPlan.Key, "INTERRUPTED",
                    "Cancelled by user; existing workspace and artifacts were preserved.");
                QueueBlockDiagnostics("INTERRUPTED", "Queue cancellation/stop requested while this block was running; existing artifacts were preserved.");
                throw;
            }
            catch (Exception ex)
            {
                if (activeStage > 0) stageFailed?.Invoke(activeStage, ex.Message);
                bool anchorCandidateSaved = false;
                bool overviewOnlySaved = false;
                string anchorCandidateProductPath = string.Empty;
                string overviewOnlyProductPath = string.Empty;
                string preservedDense = Path.Combine(openMvsOutput, "scene_dense.ply");
                if (!File.Exists(preservedDense))
                    preservedDense = Path.Combine(workspace, "openmvs_local", "scene_dense.ply");
                if (!File.Exists(preservedDense) &&
                    !string.IsNullOrWhiteSpace(sparseFallbackPlyForRecovery) &&
                    File.Exists(sparseFallbackPlyForRecovery))
                    preservedDense = sparseFallbackPlyForRecovery;
                if (File.Exists(preservedDense))
                {
                    try
                    {
                        if (sparseRegistrationAcceptedForRecovery &&
                            meanReprojectionForRecovery is double meanReprojection &&
                            double.IsFinite(meanReprojection) && meanReprojection < 1.0)
                        {
                            string anchorCandidate = Hce600PooledAnchorCandidateLayer.Save(
                                resultsRoot, preservedDense, blockNumber, blockPlan.Key,
                                registeredImagesForRecovery, blockControls.Count, meanReprojection,
                                "Внутренняя геометрия связного sparse-блока пригодна (mean reprojection < 1 px), " +
                                "но RTK-центров недостаточно или их точность не позволяет подтвердить посадку в МСК-25. " +
                                "Требуется независимая посадка по опорным точкам / реперам. " + ex.Message);
                            anchorCandidateSaved = true;
                            anchorCandidateProductPath = anchorCandidate;
                            Hce600ReadyPlyCatalog.PublishBlockProduct(outputRoot, blockNumber,
                                Hce600ReadyPlyCatalog.ProductKind.AnchorCandidate, anchorCandidate);
                            report.Add($"[{blockNumber}/{executionBlocks.Count}] ANCHOR_CANDIDATE saved: {anchorCandidate}; mean reprojection={meanReprojection:F3} px; registered={registeredImagesForRecovery}; RTK controls={blockControls.Count}; not eligible for engineering DTM.");
                        }
                        else
                        {
                            overviewOnlyProductPath = Hce600PooledOverviewLayer.Save(resultsRoot, preservedDense, blockNumber, blockPlan.Key,
                                "Dense reconstruction preserved but E/N/H georeference/engineering QA did not pass; only for visual overview.",
                                "COLMAP_LOCAL_UNREGISTERED", 0, double.NaN, double.NaN);
                            overviewOnlySaved = true;
                            Hce600ReadyPlyCatalog.PublishBlockProduct(outputRoot, blockNumber,
                                Hce600ReadyPlyCatalog.ProductKind.OverviewLocal, overviewOnlyProductPath);
                            report.Add($"[{blockNumber}/{executionBlocks.Count}] OVERVIEW_ONLY saved: Только для обзорности; product={overviewOnlyProductPath}.");
                        }
                    }
                    catch (Exception overviewError)
                    {
                        report.Add($"[{blockNumber}/{executionBlocks.Count}] non-working layer copy warning: {overviewError.Message}");
                    }
                }
                string finalBlockStatus = anchorCandidateSaved || overviewOnlySaved ? "OVERVIEW" : "FAILED";
                string finalBlockMessage = anchorCandidateSaved
                    ? "ANCHOR_CANDIDATE: внутренняя геометрия связного блока сохранена; требуется посадка на опорные точки / реперы. Product=" + anchorCandidateProductPath + ". " + ex.Message
                    : overviewOnlySaved
                        ? "OVERVIEW_ONLY: Только для обзорности; продукт не пригоден для рабочей геодезии. Product=" + overviewOnlyProductPath + ". " + ex.Message
                        : ex.ToString();
                Hce600PooledManifestStore.UpdateBlockState(outputRoot, blockPlan.Key, finalBlockStatus, finalBlockMessage);
                if (anchorCandidateSaved || overviewOnlySaved) completed++; else failed++;
                report.Add($"[{blockNumber}/{executionBlocks.Count}] {blockPlan.Key}: {finalBlockStatus}; artifacts preserved. {ex.Message}");
                SessionBlackBoxLogger.LogError("HCE600 / pooled block",
                    "Ошибка изолирована в pooled-блоке; существующие артефакты сохранены.", ex,
                    new Dictionary<string, string> { ["BlockKey"] = blockPlan.Key, ["Workspace"] = workspace });
                QueueBlockDiagnostics(finalBlockStatus, finalBlockMessage);
            }

            if (stopAfterCurrentBlock?.Invoke() == true)
            {
                report.Add("POOLED QUEUE STOPPED after the current block; rerun in pooled resume mode to continue.");
                break;
            }
        }

        if (dsmRasters.Count > 0)
        {
            try
            {
                var mosaic = Hce600SurfaceProductEngine.MergeDsmRasters(dsmRasters,
                    Path.Combine(resultsRoot, "POOLED_DSM_ENH_local.asc"),
                    message => progress?.Report("Pooled DSM mosaic: " + message));
                report.Add("POOLED DSM MOSAIC: " + mosaic.Message + " File: " + mosaic.RasterPath);
            }
            catch (Exception ex) { report.Add("POOLED DSM MOSAIC WARNING: " + ex.Message); }
        }
        if (dtmRasters.Count > 0)
        {
            try
            {
                var candidate = Hce600SurfaceProductEngine.MergeDtmCandidateRasters(dtmRasters,
                    Path.Combine(resultsRoot, "POOLED_DTM_GROUND_CANDIDATE_ENH_local.asc"),
                    message => progress?.Report("Pooled DTM merge: " + message));
                report.Add("POOLED DTM CANDIDATE: " + candidate.Message + " File: " + candidate.RasterPath);
            }
            catch (Exception ex) { report.Add("POOLED DTM MERGE WARNING: " + ex.Message); }
        }
        if (dtmEstimateRasters.Count > 0)
        {
            try
            {
                var estimate = Hce600SurfaceProductEngine.MergeDtmEstimateRasters(dtmEstimateRasters,
                    Path.Combine(resultsRoot, "POOLED_DTM_GROUND_SURFACE_ESTIMATE_ENH_local.asc"),
                    message => progress?.Report("Pooled DTM estimate merge: " + message));
                report.Add("POOLED DTM ESTIMATE: " + estimate.Message + " File: " + estimate.RasterPath);
            }
            catch (Exception ex) { report.Add("POOLED DTM ESTIMATE WARNING: " + ex.Message); }
        }

        report.Add("");
        report.Add(selectedKeys is null
            ? $"Pooled blocks: completed={completed}; skipped={skipped}; failed/needs-review={failed}; planned={executionBlocks.Count}."
            : $"Pooled selected-block run: selected={selectedKeys.Count}; completed={completed}; skipped={skipped}; failed/needs-review={failed}; total planned={executionBlocks.Count}.");
        report.Add("Legacy queue-state.json was not created or modified by pooled execution.");
        string reportPath = Path.Combine(outputRoot, "HCE600_POOLED_BLOCK_STITCH_REPORT.txt");
        await File.WriteAllLinesAsync(reportPath, report, token);
        string reportJsonPath = Path.ChangeExtension(reportPath, ".json");
        await File.WriteAllTextAsync(reportJsonPath, System.Text.Json.JsonSerializer.Serialize(new
        {
            createdUtc = DateTime.UtcNow,
            sourceRoot = source,
            outputRoot = output,
            frameFiltering = frameFilterReports,
            completedBlocks = completed,
            skippedBlocks = skipped,
            failedBlocks = failed,
            plannedBlocks = executionBlocks.Count,
            reportLines = report
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false), token);
        progress?.Report($"Pooled processing finished: {completed} completed, {skipped} skipped, {failed} failed/needs-review.");
        return string.Join(Environment.NewLine, report) + Environment.NewLine + "Report: " + reportPath;
    }

    public static IReadOnlyList<string> BuildSparsePlyExportArguments(string inputModel, string outputPly)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputModel);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPly);
        if (!string.Equals(Path.GetExtension(outputPly), ".ply", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("COLMAP PLY export requires a full .ply output file path.", nameof(outputPly));
        return new[] { "model_converter", "--input_path", inputModel,
            "--output_path", outputPly, "--output_type", "PLY" };
    }

    public static bool CanResumeFromSavedMapper(bool hasReusableBlockDatabase,
        bool hasReusableMapperModel) =>
        hasReusableBlockDatabase && hasReusableMapperModel;

    public static bool ShouldUseSparsePlyFallback(bool densePlyReady, double? meanReprojectionErrorPixels) =>
        !densePlyReady && meanReprojectionErrorPixels is double error &&
        double.IsFinite(error) && error < 1.0;

    private static string? FindExistingPooledRecoveryPly(string resultsRoot, int blockNumber, string blockKey)
    {
        string anchor = Path.Combine(resultsRoot, "ANCHOR_CANDIDATE",
            "block_" + blockNumber.ToString("D4", CultureInfo.InvariantCulture) + "_ANCHOR_CANDIDATE.ply");
        string overview = Path.Combine(resultsRoot, "OVERVIEW",
            "block_" + blockNumber.ToString("D4", CultureInfo.InvariantCulture) + "_OVERVIEW_ONLY_ТОЛЬКО_ДЛЯ_ОБЗОРНОСТИ.ply");
        foreach (string candidate in new[] { anchor, overview })
        {
            if (!File.Exists(candidate) || new FileInfo(candidate).Length < 128) continue;
            string metadataPath = Path.ChangeExtension(candidate, ".json");
            if (!File.Exists(metadataPath)) continue;
            try
            {
                using var metadata = System.Text.Json.JsonDocument.Parse(File.ReadAllText(metadataPath));
                if (metadata.RootElement.TryGetProperty("blockKey", out var key) &&
                    string.Equals(key.GetString(), blockKey, StringComparison.OrdinalIgnoreCase) &&
                    metadata.RootElement.TryGetProperty("coordinateStatus", out var coordinateStatus) &&
                    string.Equals(coordinateStatus.GetString(), "COLMAP_LOCAL_UNREGISTERED", StringComparison.OrdinalIgnoreCase))
                    return candidate;
            }
            catch (Exception ex) when (ex is IOException || ex is System.Text.Json.JsonException) { }
        }
        return null;
    }

    public static string CleanupCompletedPooledBlockDatabaseCopies(
        string outputRoot, string blockId, string blockKey)
    {
        string pooledRoot = Path.GetFullPath(Path.Combine(outputRoot, "_PROCESS_QUEUE", "POOLED_BLOCKS"));
        if (!Directory.Exists(pooledRoot)) return "SKIPPED: POOLED_BLOCKS does not exist.";

        // Strict scope: only the canonical POOLED_BLOCKS/<BlockId> workspace belonging
        // to this completed block is eligible. Versioned backups and other run copies stay intact.
        string workspace = Path.GetFullPath(Path.Combine(pooledRoot, blockId));
        if (!Directory.Exists(workspace))
            return "SKIPPED: canonical POOLED_BLOCKS/<BlockId> workspace does not exist.";

        var inspection = Hce600GeoreferencedBlockCatalog.Inspect(workspace, blockKey);
        if (!inspection.IsReady)
            return "SKIPPED: canonical block workspace has no verified georeferenced PLY/QA manifest; database retained.";

        return blockId + ": " + TryCleanupCompletedPooledBlockDatabase(
            outputRoot, workspace, inspection.PointCloudPath);
    }

    /// <summary>
    /// Removes only the disposable per-block COLMAP database after the canonical,
    /// georeferenced dense cloud has been verified. The shared Global Graph DB is never eligible.
    /// </summary>
    public static string TryCleanupCompletedPooledBlockDatabase(
        string outputRoot, string blockWorkspace, string verifiedGeoreferencedPly)
    {
        try
        {
            string root = Path.GetFullPath(outputRoot);
            string pooledRoot = Path.GetFullPath(Path.Combine(root, "_PROCESS_QUEUE", "POOLED_BLOCKS"));
            string workspace = Path.GetFullPath(blockWorkspace);
            string expectedPly = Hce600GeoreferencedBlockCatalog.GetPointCloudPath(workspace);
            string ply = Path.GetFullPath(verifiedGeoreferencedPly);
            if (!string.Equals(Path.GetDirectoryName(workspace), pooledRoot, StringComparison.OrdinalIgnoreCase))
                return "SKIPPED: workspace is not a direct POOLED_BLOCKS child; no files were removed.";
            if (!ply.Equals(expectedPly, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(ply) || new FileInfo(ply).Length < 128)
                return "SKIPPED: canonical scene_dense_georef.ply is not verified; block database retained.";

            string database = Path.GetFullPath(Path.Combine(workspace, "database.db"));
            string globalDatabase = Path.GetFullPath(Path.Combine(root, "_IMAGE_TASK_GRAPH", "database.db"));
            if (database.Equals(globalDatabase, StringComparison.OrdinalIgnoreCase))
                return "SKIPPED: path resolves to the shared Global Graph database.";

            bool removed = false;
            // Remove SQLite sidecars first. If Windows reports a lock, retain the main DB
            // rather than leaving a successfully deleted DB with orphaned WAL/SHM files.
            foreach (string sidecar in new[] { database + "-wal", database + "-shm" })
            {
                if (File.Exists(sidecar))
                {
                    File.Delete(sidecar);
                    removed = true;
                }
            }
            if (File.Exists(database))
            {
                File.Delete(database);
                removed = true;
            }
            return removed
                ? "SUCCESS: disposable block database.db and any -wal/-shm sidecars removed; shared _IMAGE_TASK_GRAPH/database.db and dense results preserved."
                : "OK: no disposable block database or SQLite sidecars remained; shared database and dense results preserved.";
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            return "WARNING: could not remove disposable block database/sidecars; block results remain valid and files were not force-deleted. " + ex.Message;
        }
    }

}
