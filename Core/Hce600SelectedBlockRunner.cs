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
using ExpertNormCAD.Engines;
using Microsoft.Data.Sqlite;

namespace ExpertNormCAD.Core;

/// <summary>
/// Runs recovered HCE600 blocks sequentially from immutable task database snapshots.
/// Each reconstruction invocation is isolated to one block and never calls the legacy batch pipeline.
/// </summary>
public static class Hce600SelectedBlockRunner
{
    public sealed record Result(string Workspace, string IsolatedDatabase, string DensePly,
        int ImageCount, string Message)
    {
        public bool GeoreferenceSucceeded { get; init; }
        public string GeoreferencedPly { get; init; } = string.Empty;
        public string GeoreferenceManifest { get; init; } = string.Empty;
        public string RoutedLayer { get; init; } = string.Empty;
        public IReadOnlyList<string> UsedImagePaths { get; init; } = Array.Empty<string>();
    }

    public sealed record BatchItemResult(string BlockKey, string Status, string Message, Result? RunResult = null)
    {
        public string ReportPath { get; init; } = string.Empty;
    }

    private sealed class PrefixProgress : IProgress<string>
    {
        private readonly IProgress<string> _inner;
        private readonly string _prefix;
        public PrefixProgress(IProgress<string> inner, string prefix) { _inner = inner; _prefix = prefix; }
        public void Report(string value) => _inner.Report(_prefix + " — " + value);
    }

    public delegate Task ColmapStageRunner(string executable, IEnumerable<string> arguments,
        string workingDirectory, string logPath, CancellationToken token);

    public delegate GroundOpenMvsCpuDenseEngine.Result OpenMvsStageRunner(string binDirectory,
        string colmapWorkspace, string outputDirectory, Action<string>? onProgress,
        CancellationToken token, string diagnosticContext);

    public sealed record ResumeGuardEvaluation(string Status, string Label, string Message, bool CanRun);

    /// <summary>
    /// The single authoritative read-only Resume Guard decision used by both the UI and
    /// the batch runner. It validates the same georeferenced QA manifest and refuses to
    /// overwrite existing dense/georeferenced products that require manual review.
    /// </summary>
    public static ResumeGuardEvaluation EvaluateResumeGuard(string outputRoot, Hce600QueueBlockState block)
    {
        if (block == null) throw new ArgumentNullException(nameof(block));
        string workspace = GetBlockWorkspacePath(outputRoot, block.Key);
        string runsRoot = Path.GetFullPath(Path.Combine(outputRoot, "_SELECTED_BLOCK_RUNS"));
        try
        {
            EnsureInside(workspace, runsRoot, "resume guard workspace");
            EnsureNoReparsePointPath(workspace, runsRoot);
            if (File.Exists(workspace))
                return new("NeedsReview", "[ТРЕБУЕТ ПРОВЕРКИ]",
                    "Путь workspace занят файлом; автоматическая очистка запрещена.", false);
            if (Directory.Exists(workspace) &&
                (File.GetAttributes(workspace) & FileAttributes.ReparsePoint) != 0)
                return new("NeedsReview", "[ТРЕБУЕТ ПРОВЕРКИ]",
                    "Workspace является reparse point; автоматический доступ запрещён.", false);

            var existing = Hce600GeoreferencedBlockCatalog.Inspect(workspace, block.Key, block.ImagePaths);
            if (existing.IsReady)
                return new("Ready", "[ГОТОВ]",
                    $"Геопривязанный PLY, QA manifest и SHA-256 подтверждены; вершин {existing.VertexCount:N0}.", false);

            string georefPath = Hce600GeoreferencedBlockCatalog.GetPointCloudPath(workspace);
            string georefManifest = Hce600GeoreferencedBlockCatalog.GetManifestPath(workspace);
            string legacyGeorefPath = Path.Combine(workspace, "openmvs", "dense_georeferenced_ENH_local.ply");
            if (File.Exists(georefPath) || File.Exists(georefManifest) || File.Exists(legacyGeorefPath))
                return new("NeedsReview", "[ТРЕБУЕТ ПРОВЕРКИ]",
                    "Геопривязанный PLY или QA manifest существует, но не прошёл Resume Guard: " +
                    existing.Reason, false);

            string densePath = Path.Combine(workspace, "openmvs", "scene_dense.ply");
            if (File.Exists(densePath) && new FileInfo(densePath).Length >= 128)
                return new("NeedsReview", "[ТРЕБУЕТ ПРОВЕРКИ]",
                    "Плотное облако существует без подтверждённой E/N/H геопривязки; повторный расчёт запрещён.", false);

            return new("Waiting", "[ОЖИДАЕТ]",
                "Подтверждённого геопривязанного результата нет; блок доступен для запуска.", true);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException ||
                                   ex is ArgumentException || ex is InvalidOperationException)
        {
            return new("NeedsReview", "[ТРЕБУЕТ ПРОВЕРКИ]",
                "Resume Guard не смог безопасно проверить workspace: " + ex.Message, false);
        }
    }

    public static string GetBlockWorkspacePath(string outputRoot, string blockKey)
    {
        if (string.IsNullOrWhiteSpace(outputRoot) || string.IsNullOrWhiteSpace(blockKey))
            throw new ArgumentException("Output root and block key are required.");
        return Path.GetFullPath(Path.Combine(Path.GetFullPath(outputRoot), "_SELECTED_BLOCK_RUNS",
            SafeName(blockKey.Replace('/', '_').Replace('\\', '_'))));
    }

    public static Task<Result> RunAsync(
        Hce600ResumeArtifactRecovery.InspectionResult inspection, Hce600QueueState queue,
        string blockKey, string outputRoot, int threads, CancellationToken cancellationToken,
        IProgress<string>? progress = null) =>
        RunCoreAsync(inspection, queue, blockKey, outputRoot, threads, cancellationToken, progress,
            ResolveColmap(), ResolveOpenMvsBin(), RunColmap, RunOpenMvs, validateToolchain: true);

    public static Task<Result> RunWithAdaptersAsync(
        Hce600ResumeArtifactRecovery.InspectionResult inspection, Hce600QueueState queue,
        string blockKey, string outputRoot, int threads, CancellationToken cancellationToken,
        IProgress<string>? progress, string colmapExecutable, string openMvsBinDirectory,
        ColmapStageRunner colmapRunner, OpenMvsStageRunner openMvsRunner) =>
        RunCoreAsync(inspection, queue, blockKey, outputRoot, threads, cancellationToken, progress,
            colmapExecutable, openMvsBinDirectory, colmapRunner, openMvsRunner, validateToolchain: false);

    /// <summary>
    /// Runs checked blocks sequentially. Valid georeferenced products are skipped; a workspace
    /// containing a dense but un-georeferenced PLY is preserved for review, never overwritten.
    /// </summary>
    public static Task<IReadOnlyList<BatchItemResult>> RunSelectedBlocksAsync(
        Hce600ResumeArtifactRecovery.InspectionResult inspection, Hce600QueueState queue,
        string outputRoot, int threads, CancellationToken cancellationToken,
        IProgress<string>? progress = null) =>
        RunSelectedBlocksCoreAsync(inspection, queue, outputRoot, threads, cancellationToken, progress,
            ResolveColmap(), ResolveOpenMvsBin(), RunColmap, RunOpenMvs, validateToolchain: true);

    public static Task<IReadOnlyList<BatchItemResult>> RunSelectedBlocksWithAdaptersAsync(
        Hce600ResumeArtifactRecovery.InspectionResult inspection, Hce600QueueState queue,
        string outputRoot, int threads, CancellationToken cancellationToken,
        IProgress<string>? progress, string colmapExecutable, string openMvsBinDirectory,
        ColmapStageRunner colmapRunner, OpenMvsStageRunner openMvsRunner) =>
        RunSelectedBlocksCoreAsync(inspection, queue, outputRoot, threads, cancellationToken, progress,
            colmapExecutable, openMvsBinDirectory, colmapRunner, openMvsRunner, validateToolchain: false);


    /// <summary>
    /// Explicit, single-block NEEDS_REVIEW force rebuild. A SHA-256 verified versioned
    /// archive is completed before a new isolated run starts; the previous workspace remains untouched.
    /// </summary>
    public static Task<Result> ForceRebuildNeedsReviewAsync(
        Hce600ResumeArtifactRecovery.InspectionResult inspection, Hce600QueueState queue,
        string blockKey, string outputRoot, int threads, CancellationToken cancellationToken,
        IProgress<string>? progress = null, Action<int>? stageChanged = null, Action<int>? stageSkipped = null,
        Hce600CaptureProfile captureProfile = Hce600CaptureProfile.GroundHce600) =>
        ForceRebuildNeedsReviewCoreAsync(inspection, queue, blockKey, outputRoot, threads,
            cancellationToken, progress, ResolveColmap(), ResolveOpenMvsBin(),
            RunColmap, RunOpenMvs, validateToolchain: true, stageChanged: stageChanged,
            stageSkipped: stageSkipped, captureProfile: captureProfile);

    public static Task<Result> ForceRebuildNeedsReviewWithAdaptersAsync(
        Hce600ResumeArtifactRecovery.InspectionResult inspection, Hce600QueueState queue,
        string blockKey, string outputRoot, int threads, CancellationToken cancellationToken,
        IProgress<string>? progress, string colmapExecutable, string openMvsBinDirectory,
        ColmapStageRunner colmapRunner, OpenMvsStageRunner openMvsRunner, Action<int>? stageChanged = null, Action<int>? stageSkipped = null) =>
        ForceRebuildNeedsReviewCoreAsync(inspection, queue, blockKey, outputRoot, threads,
            cancellationToken, progress, colmapExecutable, openMvsBinDirectory,
            colmapRunner, openMvsRunner, validateToolchain: false, stageChanged: stageChanged, stageSkipped: stageSkipped);

    private static async Task<Result> ForceRebuildNeedsReviewCoreAsync(
        Hce600ResumeArtifactRecovery.InspectionResult inspection, Hce600QueueState queue,
        string blockKey, string outputRoot, int threads, CancellationToken cancellationToken,
        IProgress<string>? progress, string colmapExecutable, string openMvsBinDirectory,
        ColmapStageRunner colmapRunner, OpenMvsStageRunner openMvsRunner, bool validateToolchain,
        Action<int>? stageChanged = null, Action<int>? stageSkipped = null,
        Hce600CaptureProfile captureProfile = Hce600CaptureProfile.GroundHce600)
    {
        if (inspection == null) throw new ArgumentNullException(nameof(inspection));
        if (queue == null) throw new ArgumentNullException(nameof(queue));
        if (threads < 1 || threads > 8) throw new ArgumentOutOfRangeException(nameof(threads));
        var selected = queue.Blocks.Where(x => x.Selected).ToArray();
        if (selected.Length != 1 || !string.Equals(selected[0].Key, blockKey, StringComparison.Ordinal))
            throw new InvalidOperationException("Force-rebuild требует ровно один явно выбранный NEEDS_REVIEW-блок.");
        string root = Path.GetFullPath(outputRoot);
        var guard = EvaluateResumeGuard(root, selected[0]);
        if (!string.Equals(guard.Status, "NeedsReview", StringComparison.Ordinal))
            throw new InvalidOperationException("Force-rebuild разрешён только для блока, который Resume Guard классифицировал как NEEDS_REVIEW: " + guard.Message);
        string workspace = GetBlockWorkspacePath(root, blockKey);
        string parent = Directory.GetParent(root)?.FullName
            ?? throw new InvalidOperationException("Force-rebuild requires an output root with a parent directory.");
        string backupBase = Path.Combine(parent, Path.GetFileName(root) + "_SELECTED_BLOCK_BACKUPS");
        string archive = Hce600SelectedBlockArtifactArchive.CreateAndVerify(root, blockKey, workspace, backupBase);
        Hce600SelectedBlockArtifactArchive.Verify(archive,
            Path.Combine(archive, "manifest.sha256.json"));
        progress?.Report("Предыдущие dense/mesh/georeference artifacts архивированы и SHA-256 проверены: " + archive);
        progress?.Report("Старый workspace и legacy queue оставлены без изменений. Запускаю пересчёт в новом изолированном каталоге.");
        string newRunRoot = Path.Combine(parent, Path.GetFileName(root) + "_FORCE_REBUILD_" +
            DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) + "_" +
            Guid.NewGuid().ToString("N")[..8]);
        if (Directory.Exists(newRunRoot) || File.Exists(newRunRoot))
            throw new IOException("Force-rebuild run workspace already exists; refusing to overwrite it.");
        var singleQueue = CreateSingleBlockQueue(queue, blockKey);
        Result run;
        try
        {
            run = await RunCoreAsync(inspection, singleQueue, blockKey, newRunRoot, threads,
                cancellationToken, progress, colmapExecutable, openMvsBinDirectory,
                colmapRunner, openMvsRunner, validateToolchain, stageChanged, stageSkipped,
                captureProfile).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception pipelineError)
        {
            string partialWorkspace = GetBlockWorkspacePath(newRunRoot, blockKey);
            string partialDense = Path.Combine(partialWorkspace, "openmvs", "scene_dense.ply");
            if (File.Exists(partialDense) && new FileInfo(partialDense).Length >= 128)
            {
                try
                {
                    string partialResults = Path.Combine(newRunRoot, "01_РЕЗУЛЬТАТЫ", "POOLED");
                    string overview = Hce600PooledOverviewLayer.Save(partialResults, partialDense, 1,
                        blockKey, "Force-rebuild pipeline did not complete all QA stages; partial dense output is retained as context only.",
                        "COLMAP_LOCAL_UNREGISTERED", 0, double.NaN, double.NaN);
                    progress?.Report("Force-rebuild pipeline завершился с ошибкой; частичное dense-облако сохранено в OVERVIEW: " + overview);
                    throw new InvalidOperationException("Force-rebuild pipeline failed after producing dense output; partial cloud was preserved in OVERVIEW: " + overview, pipelineError);
                }
                catch (InvalidOperationException) { throw; }
                catch (Exception overviewError)
                {
                    throw new AggregateException("Force-rebuild pipeline failed; partial dense PLY remains at " +
                        partialDense + ", but OVERVIEW routing also failed.", pipelineError, overviewError);
                }
            }
            throw;
        }
        string pooledResults = Path.Combine(newRunRoot, "01_РЕЗУЛЬТАТЫ", "POOLED");
        Directory.CreateDirectory(pooledResults);
        if (run.GeoreferenceSucceeded)
        {
            var qa = Hce600GeoreferencedBlockCatalog.Inspect(run.Workspace, blockKey, selected[0].ImagePaths);
            if (qa.IsReady && Hce600PooledOverviewLayer.IsEngineeringEligible(
                qa.InlierCameraControls, qa.HorizontalRms, qa.VerticalRms))
            {
                string workingDirectory = Path.Combine(pooledResults, "WORKING");
                Directory.CreateDirectory(workingDirectory);
                string workingPly = Path.Combine(workingDirectory, SafeName(blockKey) + "_WORKING_ENH.ply");
                File.Copy(qa.PointCloudPath, workingPly, overwrite: false);
                using var workingStream = File.OpenRead(workingPly);
                string workingHash = Convert.ToHexString(SHA256.HashData(workingStream));
                File.WriteAllText(Path.ChangeExtension(workingPly, ".json"),
                    JsonSerializer.Serialize(new
                    {
                        schemaVersion = 1, blockKey, status = "WORKING",
                        pointCloudPath = workingPly, sha256 = workingHash,
                        qaManifest = qa.ManifestPath, qaPassed = true,
                        engineeringDtmEligible = true,
                        inlierCameraControls = qa.InlierCameraControls,
                        horizontalRmsMeters = qa.HorizontalRms,
                        verticalRmsMeters = qa.VerticalRms,
                        sourceWorkspace = run.Workspace, createdUtc = DateTime.UtcNow
                    }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                progress?.Report("Force-rebuild QA routing: WORKING — E/N/H QA and engineering vertical RMS gate passed.");
                return run with { RoutedLayer = "WORKING",
                    Message = run.Message + " QA routing: WORKING; verified E/N/H copy: " + workingPly };
            }

            string overviewGeoref = Hce600PooledOverviewLayer.Save(pooledResults, qa.PointCloudPath,
                1, blockKey, qa.Reason, "LOCAL_ENH_APPROXIMATE_NOT_FOR_ENGINEERING",
                qa.InlierCameraControls, qa.HorizontalRms, qa.VerticalRms);
            progress?.Report("Force-rebuild QA routing: OVERVIEW — georeference passed basic QA but not the engineering DTM gate.");
            return run with { RoutedLayer = "OVERVIEW",
                Message = run.Message + " QA routing: OVERVIEW (excluded from engineering DTM): " + overviewGeoref };
        }

        if (File.Exists(run.DensePly))
        {
            string overview = Hce600PooledOverviewLayer.Save(pooledResults, run.DensePly,
                1, blockKey, "Force-rebuild did not produce an accepted E/N/H QA manifest; retained as local/unregistered context.",
                "COLMAP_LOCAL_UNREGISTERED", 0, double.NaN, double.NaN);
            progress?.Report("Force-rebuild QA routing: OVERVIEW — dense artifacts retained outside engineering DTM.");
            return run with { RoutedLayer = "OVERVIEW",
                Message = run.Message + " QA routing: OVERVIEW (unregistered/context-only): " + overview };
        }
        return run with { RoutedLayer = "NEEDS_REVIEW",
            Message = run.Message + " QA routing: NEEDS_REVIEW; no usable dense PLY was produced." };
    }

    private static async Task<IReadOnlyList<BatchItemResult>> RunSelectedBlocksCoreAsync(
        Hce600ResumeArtifactRecovery.InspectionResult inspection, Hce600QueueState queue,
        string outputRoot, int threads, CancellationToken cancellationToken, IProgress<string>? progress,
        string colmap, string openMvs, ColmapStageRunner colmapRunner,
        OpenMvsStageRunner openMvsRunner, bool validateToolchain)
    {
        if (inspection == null) throw new ArgumentNullException(nameof(inspection));
        if (queue == null) throw new ArgumentNullException(nameof(queue));
        if (threads < 1 || threads > 8) throw new ArgumentOutOfRangeException(nameof(threads));
        string root = Path.GetFullPath(outputRoot);
        var selected = queue.Blocks.Where(x => x.Selected).ToArray();
        if (selected.Length == 0) throw new InvalidOperationException("Отметьте хотя бы один блок для пакетного запуска.");
        if (selected.Select(x => x.Key).Distinct(StringComparer.Ordinal).Count() != selected.Length)
            throw new InvalidDataException("Пакетная очередь содержит повторяющиеся ключи блоков.");

        Directory.CreateDirectory(root);
        string reportPath = Path.Combine(root,
            "HCE600_SELECTED_BLOCK_BATCH_REPORT_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) + ".json");
        var results = new List<BatchItemResult>();
        string reportWriteError = string.Empty;

        void SaveReport(string currentBlock, int currentIndex)
        {
            try
            {
                var report = new
                {
                    schemaVersion = 1,
                    createdUtc = DateTime.UtcNow,
                    totalSelected = selected.Length,
                    processed = results.Count,
                    currentBlock,
                    currentIndex,
                    reportWriteError,
                    items = results.Select(x => new
                    {
                        x.BlockKey, x.Status, x.Message,
                        workspace = x.RunResult?.Workspace,
                        isolatedDatabase = x.RunResult?.IsolatedDatabase,
                        densePly = x.RunResult?.DensePly,
                        imageCount = x.RunResult?.ImageCount,
                        georeferenceSucceeded = x.RunResult?.GeoreferenceSucceeded,
                        georeferencedPly = x.RunResult?.GeoreferencedPly,
                        georeferenceManifest = x.RunResult?.GeoreferenceManifest
                    }).ToArray()
                };
                File.WriteAllText(reportPath, JsonSerializer.Serialize(report,
                    new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                reportWriteError = ex.Message;
                progress?.Report("Не удалось обновить JSON-отчёт пакетной очереди: " + ex.Message);
            }
        }

        for (int index = 0; index < selected.Length; index++)
        {
            var block = selected[index];
            string prefix = $"Блок {index + 1} из {selected.Length}: {block.Key}";
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                string workspace = GetBlockWorkspacePath(root, block.Key);
                var guard = EvaluateResumeGuard(root, block);
                if (guard.Status == "Ready")
                {
                    results.Add(new BatchItemResult(block.Key, "SkippedReady", guard.Message) { ReportPath = reportPath });
                    progress?.Report(prefix + " — " + guard.Message);
                    SaveReport(block.Key, index + 1);
                    continue;
                }
                if (!guard.CanRun)
                {
                    results.Add(new BatchItemResult(block.Key, "NeedsReview", guard.Message) { ReportPath = reportPath });
                    progress?.Report(prefix + " — " + guard.Label + " " + guard.Message);
                    SaveReport(block.Key, index + 1);
                    continue;
                }

                var singleQueue = CreateSingleBlockQueue(queue, block.Key);
                progress?.Report(prefix + $" — запуск ({block.ImagePaths.Count} кадров).");
                IProgress<string>? blockProgress = progress == null ? null : new PrefixProgress(progress, prefix);
                Result run = await RunCoreAsync(inspection, singleQueue, block.Key, root, threads,
                    cancellationToken, blockProgress, colmap, openMvs, colmapRunner, openMvsRunner,
                    validateToolchain).ConfigureAwait(false);
                var verified = Hce600GeoreferencedBlockCatalog.Inspect(run.Workspace, block.Key,
                    run.UsedImagePaths.Count > 0 ? run.UsedImagePaths : block.ImagePaths);
                if (!verified.IsReady)
                {
                    string message = "Реконструкция завершилась, но геопривязанный PLY не прошёл Resume Guard: " +
                        verified.Reason;
                    results.Add(new BatchItemResult(block.Key, "NeedsReview", message, run) { ReportPath = reportPath });
                    progress?.Report(prefix + " — результат требует review.");
                }
                else
                {
                    string message = $"Готов: геопривязанный PLY подтверждён, {verified.VertexCount:N0} вершин.";
                    results.Add(new BatchItemResult(block.Key, "Completed", message, run) { ReportPath = reportPath });
                    progress?.Report(prefix + " — " + message);
                }
                SaveReport(block.Key, index + 1);
            }
            catch (OperationCanceledException)
            {
                results.Add(new BatchItemResult(block.Key, "Cancelled",
                    "Пакетный запуск отменён; текущий workspace и диагностика сохранены.") { ReportPath = reportPath });
                SaveReport(block.Key, index + 1);
                break;
            }
            catch (Exception ex)
            {
                results.Add(new BatchItemResult(block.Key, "Failed", ex.ToString()) { ReportPath = reportPath });
                progress?.Report(prefix + " — ОШИБКА: " + ex.Message + ". Перехожу к следующему блоку.");
                SaveReport(block.Key, index + 1);
                // Continue deliberately: one block failure must not terminate the night queue.
            }
        }

        SaveReport(string.Empty, results.Count);
        return results;
    }

    private static Hce600QueueState CreateSingleBlockQueue(Hce600QueueState source, string selectedKey)
    {
        var clone = new Hce600QueueState
        {
            SchemaVersion = source.SchemaVersion,
            UpdatedUtc = source.UpdatedUtc,
            TaskImagePaths = source.TaskImagePaths.ToDictionary(x => x.Key, x => x.Value.ToList(),
                StringComparer.OrdinalIgnoreCase)
        };
        foreach (var item in source.Blocks)
        {
            clone.Blocks.Add(new Hce600QueueBlockState
            {
                Key = item.Key, TaskName = item.TaskName, BlockName = item.BlockName,
                Selected = string.Equals(item.Key, selectedKey, StringComparison.Ordinal),
                Status = item.Status, CurrentStage = item.CurrentStage,
                LastCompletedStage = item.LastCompletedStage, Fingerprint = item.Fingerprint,
                LastAttemptUtc = item.LastAttemptUtc, Error = item.Error,
                LogPaths = item.LogPaths.ToList(), ImagePaths = item.ImagePaths.ToList(),
                RecoveredFromArtifacts = item.RecoveredFromArtifacts
            });
        }
        return clone;
    }

    private static async Task<Result> RunCoreAsync(
        Hce600ResumeArtifactRecovery.InspectionResult inspection,
        Hce600QueueState queue,
        string blockKey,
        string outputRoot,
        int threads,
        CancellationToken cancellationToken,
        IProgress<string>? progress,
        string colmap,
        string openMvs,
        ColmapStageRunner colmapRunner,
        OpenMvsStageRunner openMvsRunner,
        bool validateToolchain,
        Action<int>? stageChanged = null, Action<int>? stageSkipped = null,
        Hce600CaptureProfile captureProfile = Hce600CaptureProfile.GroundHce600)
    {
        if (inspection == null) throw new ArgumentNullException(nameof(inspection));
        if (queue == null) throw new ArgumentNullException(nameof(queue));
        if (string.IsNullOrWhiteSpace(blockKey)) throw new ArgumentException("Block key is required.", nameof(blockKey));
        if (threads < 1 || threads > 8) throw new ArgumentOutOfRangeException(nameof(threads));

        var block = queue.Blocks.SingleOrDefault(x => string.Equals(x.Key, blockKey, StringComparison.Ordinal))
            ?? throw new InvalidDataException("Selected block is not present in the recovered queue.");
        if (!block.Selected)
            throw new InvalidOperationException("The requested block must be checked before it can be run.");
        if (block.ImagePaths.Count < 3) throw new InvalidDataException("A selected block must contain at least three images.");
        var task = inspection.Tasks.SingleOrDefault(x => string.Equals(x.TaskName, block.TaskName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("Selected block task is not present in the verified inspection.");
        // HCE600 source markers override any persisted UAV profile even when the runner is called outside the UI.
        captureProfile = Hce600CaptureProfileResolver.Resolve(task.SourceDirectory, captureProfile);

        string selectedRunsRoot = Path.GetFullPath(Path.Combine(outputRoot, "_SELECTED_BLOCK_RUNS"));
        string workspace = GetBlockWorkspacePath(outputRoot, block.Key);
        EnsureNoReparsePointPath(workspace, selectedRunsRoot);
        string graphRoot = Path.GetDirectoryName(inspection.CommonDatabasePath)!;
        EnsureOutside(workspace, graphRoot, "selected workspace");
        EnsureOutside(workspace, task.SourceDirectory, "selected workspace");
        string selectedRunsPrefix = selectedRunsRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!workspace.StartsWith(selectedRunsPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Selected-block workspace escaped _SELECTED_BLOCK_RUNS.");
        if (File.Exists(workspace))
            throw new IOException("Selected-block workspace path is an existing file: " + workspace);
        if (Directory.Exists(workspace))
        {
            if ((File.GetAttributes(workspace) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Refusing to replace a reparse-point selected-block workspace: " + workspace);
            bool hasReadyDenseScene = Directory.EnumerateFiles(workspace, "scene_dense.ply", SearchOption.AllDirectories)
                .Any(path => new FileInfo(path).Length >= 128);
            if (hasReadyDenseScene)
                throw new IOException("Refusing to overwrite a selected-block workspace containing a ready scene_dense.ply: " + workspace);
            // Preserve every previous incomplete artifact before creating a filtered rerun.
            string backupRoot = Path.Combine(selectedRunsRoot, "_BACKUPS", SafeName(block.Key));
            Directory.CreateDirectory(backupRoot);
            if ((File.GetAttributes(backupRoot) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Refusing to archive into a reparse-point selected-block backup directory.");
            string backupPath = Path.Combine(backupRoot,
                DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N")[..8]);
            Hce600BlockFileMutation.ExecuteWithAttributeResetRetry(
                () => Directory.Move(workspace, backupPath), workspace);
        }

        if (validateToolchain && (string.IsNullOrWhiteSpace(colmap) || !File.Exists(colmap)))
            throw new FileNotFoundException("COLMAP executable was not found in application settings or Tools/COLMAP.");
        if (validateToolchain && (string.IsNullOrWhiteSpace(openMvs) ||
            !File.Exists(Path.Combine(openMvs, "InterfaceCOLMAP.exe")) ||
            !File.Exists(Path.Combine(openMvs, "DensifyPointCloud.exe"))))
            throw new FileNotFoundException("A complete CPU-only OpenMVS runtime was not found.");
        if (colmapRunner == null || openMvsRunner == null)
            throw new ArgumentNullException("Selected-block stage adapters are required.");

        Directory.CreateDirectory(workspace);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string imageRoot = Path.Combine(workspace, "images");
            Directory.CreateDirectory(imageRoot);
            var originalBlockImages = block.ImagePaths.Select(Path.GetFullPath).ToList();
            File.WriteAllLines(Path.Combine(workspace, "HCE600_SELECTED_BLOCK_FRAME_FILTER_ORIGINAL.txt"),
                originalBlockImages, new UTF8Encoding(false));
            var filterSettings = AppSettingsManager.Current;
            var filterOptions = new Hce600SmartFrameFilter.Options(
                filterSettings.Hce600SmartFrameFilteringEnabled,
                filterSettings.Hce600DuplicateStepMeters,
                filterSettings.Hce600DuplicateYawDegrees,
                filterSettings.Hce600MaxPoleTiltDegrees);
            string filterCsv = Path.Combine(workspace, "HCE600_SELECTED_BLOCK_FRAME_FILTER_REPORT.csv");
            stageChanged?.Invoke(1);
            var frameFilter = Hce600SmartFrameFilter.Filter(task.SourceDirectory, originalBlockImages,
                filterCsv, filterOptions, cancellationToken,
                message => progress?.Report("Selected-block smart filter: " + message),
                minimumAcceptedCount: Math.Min(80, originalBlockImages.Count));
            block.ImagePaths = frameFilter.SelectedImages.Select(Path.GetFullPath).ToList();
            if (block.ImagePaths.Count < 3)
                throw new InvalidDataException("Selected block contains fewer than three images after smart filtering.");
            File.WriteAllText(Path.Combine(workspace, "HCE600_SELECTED_BLOCK_FRAME_FILTER_SUMMARY.json"),
                JsonSerializer.Serialize(new
                {
                    blockKey = block.Key,
                    originalFrameCount = originalBlockImages.Count,
                    calculationFrameCount = block.ImagePaths.Count,
                    excludedFrameCount = frameFilter.ExcludedCount,
                    excludedByReason = frameFilter.ExcludedByReason,
                    originalListBackup = "HCE600_SELECTED_BLOCK_FRAME_FILTER_ORIGINAL.txt",
                    csvReport = Path.GetFileName(frameFilter.ReportCsvPath),
                    jsonReport = Path.GetFileName(frameFilter.ReportJsonPath),
                    textReport = Path.GetFileName(frameFilter.ReportTextPath),
                    minimumFrameFloor = Math.Min(80, originalBlockImages.Count),
                    notes = frameFilter.Notes
                }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            progress?.Report($"Selected-block filter: исходно {originalBlockImages.Count}; в COLMAP {block.ImagePaths.Count}; исключено {frameFilter.ExcludedCount}. Отчёт: {filterCsv}");
            var selected = new HashSet<string>(block.ImagePaths.Select(Path.GetFullPath), StringComparer.OrdinalIgnoreCase);
            if (selected.Count != block.ImagePaths.Count || selected.Any(x => !task.ImagePaths.Contains(x, StringComparer.OrdinalIgnoreCase)))
                throw new InvalidDataException("Block contains duplicate or unverified source paths.");

            var indexByPath = task.ImagePaths.Select((path, index) => (Path: Path.GetFullPath(path), Index: index))
                .ToDictionary(x => x.Path, x => x.Index, StringComparer.OrdinalIgnoreCase);
            var copiedNames = new List<string>();
            foreach (string sourcePathRaw in block.ImagePaths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string sourcePath = Path.GetFullPath(sourcePathRaw);
                int index = indexByPath[sourcePath];
                string virtualName = task.VirtualImageNames[index].Replace('\\', '/');
                string targetPath = Path.GetFullPath(Path.Combine(imageRoot, virtualName.Replace('/', Path.DirectorySeparatorChar)));
                EnsureInside(targetPath, imageRoot, "copied image");
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                CopyVerified(sourcePath, targetPath);
                copiedNames.Add(virtualName);
            }

            string database = Hce600ResumeArtifactRecovery.CreateIsolatedBlockDatabase(
                inspection, task.TaskId, block.ImagePaths, Path.Combine(workspace, "database.db"));
            string sparse = Path.Combine(workspace, "sparse");
            Directory.CreateDirectory(sparse);
            string logs = Path.Combine(workspace, "logs");
            Directory.CreateDirectory(logs);

            // Recovery matching is deliberately additive: verified local E/N/H pose priors
            // enable spatial matching, sequence matching adds temporal neighbors, and the
            // existing exhaustive matcher remains as a coverage fallback. Source sidecars stay read-only.
            string posePriorReport = Path.Combine(workspace, "HCE600_POSE_PRIORS_REPORT.csv");
            string posePriorSidecar = Path.Combine(task.SourceDirectory, "posFile_NE.txt");
            bool spatialPriorsUsable = false;
            if (File.Exists(posePriorSidecar))
            {
                var priors = Hce600ColmapPosePriors.ApplyLocalPositionPriors(
                    database, task.SourceDirectory, block.ImagePaths, posePriorReport);
                spatialPriorsUsable = priors.Usable;
                progress?.Report("COLMAP pose priors: " + priors.Summary);
            }
            else
            {
                File.WriteAllText(posePriorReport,
                    "Status,Message\\r\\nMISSING,posFile_NE.txt not found; spatial matcher skipped.\\r\\n",
                    new UTF8Encoding(false));
                progress?.Report("COLMAP spatial matching пропущен: нет posFile_NE.txt; sequence/exhaustive matching остаются доступны.");
            }

            bool boundedSpatialSequenceUsed = false;
            if (spatialPriorsUsable)
            {
                string boundedMatchList = Path.Combine(workspace, "HCE600_SELECTED_BLOCK_SPATIAL_SEQUENCE_MATCH_LIST.txt");
                var boundedPairs = Hce600SpatialSequenceMatcher.WriteMatchList(
                    task.SourceDirectory, block.ImagePaths, boundedMatchList);
                if (boundedPairs.Success)
                {
                    progress?.Report("COLMAP Spatial + Sequence: " + boundedPairs.Message);
                    stageChanged?.Invoke(3);
                    await colmapRunner(colmap, BuildMatchesImporterArguments(database, boundedMatchList, threads),
                        workspace, Path.Combine(logs, "spatial-sequence-matches-importer.log"), cancellationToken).ConfigureAwait(false);
                    boundedSpatialSequenceUsed = true;
                }
                else
                {
                    progress?.Report("COLMAP bounded Spatial + Sequence недоступен: " + boundedPairs.Message);
                }
            }
            if (!boundedSpatialSequenceUsed)
            {
                stageChanged?.Invoke(3);
                progress?.Report("COLMAP Sequential Matching: использую CPU sequence fallback.");
                await colmapRunner(colmap, BuildSequentialMatcherArguments(database, threads),
                    workspace, Path.Combine(logs, "sequential-matching.log"), cancellationToken).ConfigureAwait(false);
            }

            progress?.Report("COLMAP Exhaustive Matching: дополняю покрытие сохранёнными keypoints/descriptors.");
            await colmapRunner(colmap, BuildMatcherArguments(database, threads),
                workspace, Path.Combine(logs, "matching.log"), cancellationToken).ConfigureAwait(false);

            stageChanged?.Invoke(4);
            progress?.Report("COLMAP pose_prior_mapper: строю sparse-модель выбранного блока с E/N/H priors.");
            Hce600CameraCalibration calibration = Hce600CameraCalibration.Read(
                Path.Combine(task.SourceDirectory, "camera.txt"));
            bool calibratedCamera = calibration.IsUsable &&
                AreSelectedCamerasConsistentWithCalibration(database, calibration);
            var mapper = BuildSelectedBlockMappingArguments(
                database, imageRoot, sparse, threads, calibratedCamera, usePosePriors: true,
                captureProfile: captureProfile);
            File.WriteAllText(Path.Combine(workspace, "HCE600_MAPPER_PROFILE.json"),
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    profile = captureProfile.ToString(),
                    primaryMapperCommand = "pose_prior_mapper",
                    ordinaryMapperFallback = "only-after-pose_prior_mapper-error",
                    calibratedCamera,
                    cameraTxtUsable = calibration.IsUsable,
                    cameraModel = calibration.IsUsable ? calibration.ColmapCameraModel : null,
                    cameraWidth = calibration.IsUsable ? calibration.Width : 0,
                    cameraHeight = calibration.IsUsable ? calibration.Height : 0,
                    cameraCalibrationMessage = calibration.Message,
                    initMinTriAngleDegrees = captureProfile == Hce600CaptureProfile.GroundHce600 ? 1.5 : 5.0,
                    triMinAngleDegrees = captureProfile == Hce600CaptureProfile.GroundHce600 ? 1.5 : (double?)null,
                    absPoseMaxErrorPixels = captureProfile == Hce600CaptureProfile.GroundHce600 ? 16.0 : 12.0,
                    initMinNumInliers = 30,
                    absPoseMinNumInliers = 12,
                    absPoseMinInlierRatio = 0.15,
                    multipleModels = false,
                    filterMaxReprojectionErrorPixels = captureProfile == Hce600CaptureProfile.GroundHce600 ? (double?)null : 4.0,
                    refineFocalLength = !calibratedCamera,
                    refinePrincipalPoint = false,
                    refineExtraParams = !calibratedCamera
                }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            progress?.Report(calibratedCamera
                ? "Pose-prior mapper profile: наземная съёмка, подтверждённая camera.txt калибровка зафиксирована."
                : "Pose-prior mapper profile: наземная съёмка, калибровка не подтверждена; focal/distortion refinement включён.");
            try
            {
                progress?.Report("COLMAP pose_prior_mapper: запускаю разреженную сборку с локальными E/N/H pose priors.");
                await colmapRunner(colmap, mapper, workspace, Path.Combine(logs, "pose-prior-mapper.log"), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception priorMapperError)
            {
                progress?.Report("COLMAP pose_prior_mapper завершился ошибкой; запускаю обычный mapper как fallback только для этого блока: " + priorMapperError.Message);
                string fallbackSparse = Path.Combine(workspace, "sparse_mapper_fallback");
                Hce600BlockFileMutation.ExecuteWithAttributeResetRetry(() =>
                {
                    if (Directory.Exists(fallbackSparse)) Directory.Delete(fallbackSparse, recursive: true);
                }, fallbackSparse);
                Directory.CreateDirectory(fallbackSparse);
                var fallbackMapper = BuildSelectedBlockMappingArguments(
                    database, imageRoot, fallbackSparse, threads, calibratedCamera, usePosePriors: false);
                await colmapRunner(colmap, fallbackMapper, workspace,
                    Path.Combine(logs, "mapper-fallback.log"), cancellationToken).ConfigureAwait(false);
                sparse = fallbackSparse;
            }
            SparseModelQuality quality = SelectBestSparseModel(sparse);
            int minimumRegistered = Math.Max(15, (int)Math.Ceiling(block.ImagePaths.Count * 0.75));
            string qaPath = Path.Combine(workspace, "HCE600_SPARSE_MODEL_QA.json");
            var qa = new
            {
                selectedModel = quality.Directory,
                inputImages = block.ImagePaths.Count,
                registeredImages = quality.RegisteredImages,
                registeredRatio = quality.RegisteredImages / (double)block.ImagePaths.Count,
                minimumRegisteredImages = minimumRegistered,
                pointCount = quality.PointCount,
                meanReprojectionErrorPixels = quality.MeanReprojectionError,
                p95ReprojectionErrorPixels = quality.P95ReprojectionError,
                maximumMeanReprojectionErrorPixels = 2.0,
                maximumP95ReprojectionErrorPixels = 4.0,
                accepted = quality.RegisteredImages >= minimumRegistered &&
                    quality.MeanReprojectionError <= 2.0 && quality.P95ReprojectionError <= 4.0
            };
            File.WriteAllText(qaPath, System.Text.Json.JsonSerializer.Serialize(qa,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            if (quality.RegisteredImages < minimumRegistered)
            {
                stageSkipped?.Invoke(5);
                stageSkipped?.Invoke(6);
                throw new InvalidDataException($"COLMAP sparse QA rejected all models: best model registered {quality.RegisteredImages}/{block.ImagePaths.Count} images; required at least {minimumRegistered} (75% and minimum 15). QA: {qaPath}");
            }
            if (!double.IsFinite(quality.MeanReprojectionError) || quality.MeanReprojectionError > 2.0 ||
                !double.IsFinite(quality.P95ReprojectionError) || quality.P95ReprojectionError > 4.0)
            {
                stageSkipped?.Invoke(5);
                stageSkipped?.Invoke(6);
                throw new InvalidDataException($"COLMAP sparse QA rejected model: mean reprojection error {quality.MeanReprojectionError:F3}px (limit 2.0), P95 {quality.P95ReprojectionError:F3}px (limit 4.0). QA: {qaPath}");
            }
            string model = quality.Directory;
            progress?.Report($"COLMAP sparse QA: {quality.RegisteredImages}/{block.ImagePaths.Count} registered, {quality.PointCount} 3D points, reprojection mean {quality.MeanReprojectionError:F3}px / P95 {quality.P95ReprojectionError:F3}px.");

            string sparseText = Path.Combine(workspace, "sparse_txt");
            Directory.CreateDirectory(sparseText);
            progress?.Report("COLMAP model_converter: экспортирую sparse-модель для геопривязки E/N/H.");
            await colmapRunner(colmap, new[]
            {
                "model_converter", "--input_path", model, "--output_path", sparseText,
                "--output_type", "TXT"
            }, workspace, Path.Combine(logs, "model-converter.log"), cancellationToken).ConfigureAwait(false);
            string colmapImagesText = Path.Combine(sparseText, "images.txt");
            if (!File.Exists(colmapImagesText))
                throw new InvalidDataException("COLMAP model_converter did not create sparse_txt/images.txt.");

            string denseWorkspace = Path.Combine(workspace, "colmap_dense");
            progress?.Report("COLMAP image_undistorter: готовлю workspace для OpenMVS.");
            await colmapRunner(colmap, BuildUndistorterArguments(imageRoot, model, denseWorkspace),
                workspace, Path.Combine(logs, "image-undistorter.log"), cancellationToken).ConfigureAwait(false);

            int undistorted = GroundOpenMvsCpuDenseEngine.CountUndistortedImages(denseWorkspace);
            if (undistorted != quality.RegisteredImages)
                throw new InvalidDataException($"Undistorted image count mismatch: selected sparse model registered {quality.RegisteredImages}, but undistorter produced {undistorted}.");

            cancellationToken.ThrowIfCancellationRequested();
            stageChanged?.Invoke(5);
            progress?.Report("OpenMVS: CPU-only InterfaceCOLMAP + DensifyPointCloud; CUDA options are not passed.");
            string openMvsOutput = Path.Combine(workspace, "openmvs");
            var dense = openMvsRunner(
                openMvs, denseWorkspace, openMvsOutput,
                progress == null ? null : message => progress.Report(message),
                cancellationToken, "HCE600 selected block " + block.Key);
            if (!dense.Success || !File.Exists(dense.DensePlyPath))
                throw new InvalidDataException("OpenMVS CPU reconstruction failed: " + dense.Message);

            cancellationToken.ThrowIfCancellationRequested();
            string georeferencedPly = Hce600GeoreferencedBlockCatalog.GetPointCloudPath(workspace);
            string georeferenceReport = Path.Combine(workspace, "HCE600_GEOREFERENCING_REPORT.csv");
            stageChanged?.Invoke(6);
            var georeference = Hce600ColmapGeoreference.TryGeoreferenceBlock(
                colmapImagesText, block.ImagePaths, task.SourceDirectory, dense.DensePlyPath,
                georeferencedPly, georeferenceReport);
            string georeferenceManifest = string.Empty;
            bool georeferenceReady = false;
            if (georeference.Success)
            {
                try
                {
                    georeferenceManifest = Hce600GeoreferencedBlockCatalog.WriteManifest(
                        workspace, block.Key, block.ImagePaths.Count, georeference, block.ImagePaths);
                    georeferenceReady = true;
                }
                catch (Exception qaError)
                {
                    progress?.Report("Геопривязка сформировала PLY, но QA manifest не принят: " + qaError.Message);
                }
            }
            string finalPly = georeferenceReady ? georeference.GeoreferencedPlyPath : dense.DensePlyPath;
            string finalMessage = dense.Message + " Геопривязка E/N/H: " + georeference.Message +
                (georeferenceReady ? " Геопривязанный PLY прошёл первичную проверку и SHA-256 зафиксирован." :
                    " Геопривязанный продукт не считается готовым; требуется review.");
            progress?.Report(finalMessage);
            progress?.Report("Выбранный блок завершён; исходные task_XX.db и database.db не изменялись.");
            return new Result(workspace, database, finalPly, block.ImagePaths.Count, finalMessage)
            {
                GeoreferenceSucceeded = georeferenceReady,
                GeoreferencedPly = georeferenceReady ? georeference.GeoreferencedPlyPath : string.Empty,
                GeoreferenceManifest = georeferenceManifest,
                UsedImagePaths = block.ImagePaths.ToArray()
            };
        }
        catch
        {
            // Keep the unique workspace and logs for diagnosis. Never clean up or touch source artifacts.
            throw;
        }
    }


    public sealed record GeoreferenceOnlyResult(
        bool Success, string Workspace, string DensePly, string GeoreferencedPly,
        string ManifestPath, long VertexCount, string Message);

    /// <summary>
    /// Applies E/N/H georeferencing to an already completed OpenMVS dense PLY.
    /// It does not invoke COLMAP/OpenMVS and never edits the dense source or SQLite databases.
    /// </summary>
    public static GeoreferenceOnlyResult GeoreferenceExistingDenseBlock(
        Hce600ResumeArtifactRecovery.InspectionResult inspection,
        Hce600QueueState queue, string blockKey, string outputRoot,
        IProgress<string>? progress = null)
    {
        if (inspection == null) throw new ArgumentNullException(nameof(inspection));
        if (queue == null) throw new ArgumentNullException(nameof(queue));
        if (string.IsNullOrWhiteSpace(blockKey)) throw new ArgumentException("Block key is required.", nameof(blockKey));
        var selected = queue.Blocks.Where(x => x.Selected).ToArray();
        if (selected.Length != 1 || !string.Equals(selected[0].Key, blockKey, StringComparison.Ordinal))
            throw new InvalidOperationException("Для геопривязки готового облака отметьте ровно один соответствующий блок.");
        var block = selected[0];
        if (block.ImagePaths.Count < 3)
            throw new InvalidDataException("A georeference block must contain at least three source images.");
        var task = inspection.Tasks.SingleOrDefault(x =>
            string.Equals(x.TaskName, block.TaskName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("Selected block task is not present in the verified inspection.");

        string root = Path.GetFullPath(outputRoot);
        string runsRoot = Path.GetFullPath(Path.Combine(root, "_SELECTED_BLOCK_RUNS"));
        string workspace = GetBlockWorkspacePath(root, block.Key);
        EnsureInside(workspace, runsRoot, "georeference workspace");
        EnsureNoReparsePointPath(workspace, runsRoot);
        EnsureOutside(workspace, Path.GetDirectoryName(inspection.CommonDatabasePath)!,
            "georeference workspace");
        EnsureOutside(workspace, task.SourceDirectory, "georeference workspace");
        if (!Directory.Exists(workspace))
            throw new DirectoryNotFoundException("Selected-block workspace does not exist: " + workspace);

        var accepted = Hce600GeoreferencedBlockCatalog.Inspect(workspace, block.Key, block.ImagePaths);
        if (accepted.IsReady)
            return new GeoreferenceOnlyResult(true, workspace,
                Path.Combine(workspace, "openmvs", "scene_dense.ply"),
                accepted.PointCloudPath, accepted.ManifestPath, accepted.VertexCount,
                "Геопривязанный PLY уже готов и прошёл проверку; повторное преобразование пропущено.");

        string densePly = Path.Combine(workspace, "openmvs", "scene_dense.ply");
        if (!File.Exists(densePly) || new FileInfo(densePly).Length < 128)
            throw new FileNotFoundException("Completed OpenMVS scene_dense.ply was not found or is incomplete.", densePly);
        string imagesTxt = Path.Combine(workspace, "sparse_txt", "images.txt");
        if (!File.Exists(imagesTxt))
            throw new FileNotFoundException("COLMAP sparse_txt/images.txt is required; georeference-only mode will not rerun COLMAP.", imagesTxt);
        SparseModelQa sparseQa = ValidateSparseModelQa(workspace, block.ImagePaths.Count);
        int registeredImageCount = ValidateSparseImageList(imagesTxt, task, block);
        if (registeredImageCount != sparseQa.RegisteredImages)
            throw new InvalidDataException($"Sparse QA records {sparseQa.RegisteredImages} registered images but images.txt contains {registeredImageCount}.");
        string outputPly = Hce600GeoreferencedBlockCatalog.GetPointCloudPath(workspace);
        if (File.Exists(outputPly))
            throw new IOException("scene_dense_georef.ply already exists without a matching accepted manifest; preserve it for review.");
        string existingManifest = Hce600GeoreferencedBlockCatalog.GetManifestPath(workspace);
        if (File.Exists(existingManifest))
            throw new IOException("An unaccepted georeferenced-block QA manifest already exists; preserve it for review.");

        var sourceCloud = PlyPointCloudReader.Load(densePly, maximumDisplayPoints: 1);
        if (sourceCloud.VertexCount <= 0)
            throw new InvalidDataException("OpenMVS dense PLY contains no vertices.");
        progress?.Report($"Проверяю существующее плотное облако: {sourceCloud.VertexCount:N0} вершин. Matching/Mapper/OpenMVS повторно не запускаются.");

        string reportPath = Path.Combine(workspace, "HCE600_GEOREFERENCING_REPORT.csv");
        var georeference = Hce600ColmapGeoreference.TryGeoreferenceBlock(
            imagesTxt, block.ImagePaths, task.SourceDirectory, densePly, outputPly, reportPath);
        if (!georeference.Success)
            return new GeoreferenceOnlyResult(false, workspace, densePly, string.Empty, string.Empty,
                sourceCloud.VertexCount, georeference.Message);

        string manifest;
        try
        {
            manifest = Hce600GeoreferencedBlockCatalog.WriteManifest(
                workspace, block.Key, block.ImagePaths.Count, georeference, block.ImagePaths);
        }
        catch (Exception ex)
        {
            return new GeoreferenceOnlyResult(false, workspace, densePly, outputPly, string.Empty,
                sourceCloud.VertexCount, "PLY геопривязки создан, но QA manifest не принят: " + ex.Message);
        }

        var verified = Hce600GeoreferencedBlockCatalog.Inspect(workspace, block.Key, block.ImagePaths);
        if (!verified.IsReady)
            return new GeoreferenceOnlyResult(false, workspace, densePly, outputPly, manifest,
                sourceCloud.VertexCount, "Геопривязка рассчитана, но финальная QA-проверка не пройдена: " + verified.Reason);

        progress?.Report($"Геопривязка E/N/H завершена: inliers={georeference.InlierCameraControls}, RMS E/N={georeference.RmsResidual:F3}, RMS H={georeference.RmsHeightResidual:F3}.");
        return new GeoreferenceOnlyResult(true, workspace, densePly, outputPly, manifest,
            verified.VertexCount, georeference.Message);
    }

    public sealed record SparseModelQuality(string Directory, int RegisteredImages, int PointCount,
        double MeanReprojectionError, double P95ReprojectionError);

    /// <summary>Reads actual registered camera records and 3D-point reprojection errors from COLMAP binary model files.</summary>
    public static SparseModelQuality SelectBestSparseModel(string sparseRoot)
    {
        if (!Directory.Exists(sparseRoot)) throw new DirectoryNotFoundException("COLMAP sparse output directory is missing: " + sparseRoot);
        var candidates = new List<SparseModelQuality>();
        var errors = new List<string>();
        foreach (string directory in Directory.GetDirectories(sparseRoot))
        {
            try
            {
                foreach (string file in new[] { "cameras.bin", "images.bin", "points3D.bin" })
                    if (!File.Exists(Path.Combine(directory, file)))
                        throw new InvalidDataException("missing " + file);
                int registered = ReadRegisteredImageCount(Path.Combine(directory, "images.bin"));
                var reprojection = ReadReprojectionErrors(Path.Combine(directory, "points3D.bin"));
                if (reprojection.Count == 0) throw new InvalidDataException("points3D.bin contains no 3D points");
                double[] sorted = reprojection.OrderBy(x => x).ToArray();
                double mean = sorted.Average();
                double p95 = sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(sorted.Length * 0.95) - 1)];
                candidates.Add(new SparseModelQuality(Path.GetFullPath(directory), registered, sorted.Length, mean, p95));
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is OverflowException)
            {
                errors.Add(Path.GetFileName(directory) + ": " + ex.Message);
            }
        }
        var best = candidates.OrderByDescending(x => x.RegisteredImages)
            .ThenBy(x => x.MeanReprojectionError).ThenByDescending(x => x.PointCount).FirstOrDefault();
        if (best == null)
            throw new InvalidDataException("COLMAP Mapper did not create a readable sparse model. " + string.Join("; ", errors));
        return best;
    }

    public static int CountRegisteredImagesInModel(string modelDirectory)
    {
        if (string.IsNullOrWhiteSpace(modelDirectory)) throw new ArgumentException("Sparse model directory is required.", nameof(modelDirectory));
        string path = Path.Combine(Path.GetFullPath(modelDirectory), "images.bin");
        if (!File.Exists(path)) throw new FileNotFoundException("COLMAP sparse model images.bin is missing.", path);
        return ReadRegisteredImageCount(path);
    }

    private static int ReadRegisteredImageCount(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        ulong count = reader.ReadUInt64();
        if (count > 1000000) throw new InvalidDataException("images.bin image count is unreasonable.");
        for (ulong i = 0; i < count; i++)
        {
            reader.ReadInt32();
            for (int j = 0; j < 7; j++) reader.ReadDouble();
            reader.ReadInt32();
            bool terminated = false;
            for (int j = 0; j < 1024 * 1024; j++)
            {
                if (reader.ReadByte() == 0) { terminated = true; break; }
            }
            if (!terminated) throw new InvalidDataException("images.bin image name is not null-terminated.");
            ulong observations = reader.ReadUInt64();
            if (observations > 100000000) throw new InvalidDataException("images.bin observation count is unreasonable.");
            long bytes = checked((long)observations * 24L);
            if (bytes > stream.Length - stream.Position) throw new EndOfStreamException("images.bin observation records are truncated.");
            stream.Seek(bytes, SeekOrigin.Current);
        }
        if (stream.Position != stream.Length) throw new InvalidDataException("images.bin has trailing or malformed data.");
        return checked((int)count);
    }

    private static List<double> ReadReprojectionErrors(string path)
    {
        var errors = new List<double>();
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream);
        ulong count = reader.ReadUInt64();
        if (count > 100000000) throw new InvalidDataException("points3D.bin point count is unreasonable.");
        for (ulong i = 0; i < count; i++)
        {
            reader.ReadUInt64();
            for (int j = 0; j < 3; j++) reader.ReadDouble();
            reader.ReadBytes(3);
            double error = reader.ReadDouble();
            ulong trackLength = reader.ReadUInt64();
            if (trackLength > 100000000) throw new InvalidDataException("points3D.bin track length is unreasonable.");
            long trackBytes = checked((long)trackLength * 8L);
            if (trackBytes > stream.Length - stream.Position) throw new EndOfStreamException("points3D.bin track records are truncated.");
            stream.Seek(trackBytes, SeekOrigin.Current);
            if (double.IsFinite(error) && error >= 0) errors.Add(error);
        }
        if (stream.Position != stream.Length) throw new InvalidDataException("points3D.bin has trailing or malformed data.");
        return errors;
    }

    /// <summary>
    /// Ground/mobile close-range Mapper profile. A verified camera.txt calibration
    /// with COLMAP prior_focal_length set is held fixed; without it, focal/distortion
    /// refinement remains enabled. Small-baseline initialization is allowed at 5 deg.
    /// </summary>
    public static IReadOnlyList<string> BuildSelectedBlockMappingArguments(
        string databasePath, string imagePath, string outputPath, int threads, bool calibratedCamera,
        bool usePosePriors = true, Hce600CaptureProfile captureProfile = Hce600CaptureProfile.GroundHce600)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || string.IsNullOrWhiteSpace(imagePath) ||
            string.IsNullOrWhiteSpace(outputPath))
            throw new ArgumentException("Selected-block mapper paths are required.");
        if (threads < 1 || threads > 8) throw new ArgumentOutOfRangeException(nameof(threads));
        var args = new List<string>
        {
            usePosePriors ? "pose_prior_mapper" : "mapper",
            "--database_path", databasePath,
            "--image_path", imagePath, "--output_path", outputPath,
            "--Mapper.num_threads", Math.Min(8, threads).ToString(CultureInfo.InvariantCulture),
            "--Mapper.init_min_num_inliers", "30",
            "--Mapper.abs_pose_min_num_inliers", "12",
            "--Mapper.abs_pose_min_inlier_ratio", "0.15",
            "--Mapper.multiple_models", "0",
            "--Mapper.ba_refine_focal_length", calibratedCamera ? "0" : "1",
            "--Mapper.ba_refine_principal_point", "0",
            "--Mapper.ba_refine_extra_params", calibratedCamera ? "0" : "1"
        };
        if (captureProfile == Hce600CaptureProfile.GroundHce600)
            args.AddRange(new[] { "--Mapper.init_min_tri_angle", "1.5",
                "--Mapper.tri_min_angle", "1.5", "--Mapper.abs_pose_max_error", "16.0" });
        else
            args.AddRange(new[] { "--Mapper.init_min_tri_angle", "5.0",
                "--Mapper.abs_pose_max_error", "12.0", "--Mapper.filter_max_reproj_error", "4.0" });
        if (usePosePriors)
            args.AddRange(captureProfile == Hce600CaptureProfile.GroundHce600
                ? new[] { "--overwrite_priors_covariance", "1",
                    "--prior_position_std_x", "0.15", "--prior_position_std_y", "0.15",
                    "--prior_position_std_z", "0.25" }
                : new[] { "--overwrite_priors_covariance", "1",
                    "--prior_position_std_x", "1.0", "--prior_position_std_y", "1.0",
                    "--prior_position_std_z", "1.0" });
        return args;
    }

    public static bool AreSelectedCamerasConsistentWithCalibration(
        string databasePath, Hce600CameraCalibration calibration)
    {
        long expectedModel = calibration.UseFullOpenCv ? 6 : 4; // COLMAP FULL_OPENCV / OPENCV
        var expected = new List<double>
        {
            calibration.Fx, calibration.Fy, calibration.Cx, calibration.Cy,
            calibration.K1, calibration.K2, calibration.P1, calibration.P2
        };
        if (calibration.UseFullOpenCv)
            expected.AddRange(new[] { calibration.K3, calibration.K4, calibration.K5, calibration.K6 });

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private, Pooling = false
        }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"
SELECT DISTINCT c.camera_id, c.model, c.width, c.height, c.params, c.prior_focal_length
FROM images i JOIN cameras c ON c.camera_id=i.camera_id
ORDER BY c.camera_id;";
        using var reader = command.ExecuteReader();
        int matchedCameras = 0;
        while (reader.Read())
        {
            if (reader.GetInt64(1) != expectedModel ||
                reader.GetInt64(2) != calibration.Width ||
                reader.GetInt64(3) != calibration.Height ||
                reader.GetInt64(5) == 0)
                return false;

            byte[] parameterBlob = reader.GetFieldValue<byte[]>(4);
            if (parameterBlob.Length != expected.Count * sizeof(double))
                return false;
            for (int i = 0; i < expected.Count; i++)
            {
                double actual = BitConverter.ToDouble(parameterBlob, i * sizeof(double));
                double tolerance = Math.Max(1e-10, Math.Abs(expected[i]) * 1e-10);
                if (!double.IsFinite(actual) || Math.Abs(actual - expected[i]) > tolerance)
                    return false;
            }
            matchedCameras++;
        }
        return matchedCameras > 0;
    }

    public static IReadOnlyList<string> BuildSpatialMatcherArguments(string databasePath, int threads)
    {
        if (string.IsNullOrWhiteSpace(databasePath)) throw new ArgumentException("Database path is required.", nameof(databasePath));
        if (threads < 1 || threads > 8) throw new ArgumentOutOfRangeException(nameof(threads));
        return new[]
        {
            "spatial_matcher", "--database_path", databasePath,
            "--FeatureMatching.use_gpu", "0",
            "--FeatureMatching.max_num_matches", "8192",
            "--FeatureMatching.num_threads", threads.ToString(CultureInfo.InvariantCulture)
        };
    }

    public static IReadOnlyList<string> BuildMatchesImporterArguments(string databasePath, string matchListPath, int threads)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || string.IsNullOrWhiteSpace(matchListPath))
            throw new ArgumentException("Database and match-list paths are required.");
        if (threads < 1 || threads > 8) throw new ArgumentOutOfRangeException(nameof(threads));
        return new[]
        {
            "matches_importer", "--database_path", databasePath,
            "--match_list_path", matchListPath, "--match_type", "pairs",
            "--FeatureMatching.use_gpu", "0",
            "--FeatureMatching.max_num_matches", "8192",
            "--FeatureMatching.num_threads", threads.ToString(CultureInfo.InvariantCulture)
        };
    }

    public static IReadOnlyList<string> BuildSequentialMatcherArguments(string databasePath, int threads)
    {
        if (string.IsNullOrWhiteSpace(databasePath)) throw new ArgumentException("Database path is required.", nameof(databasePath));
        if (threads < 1 || threads > 8) throw new ArgumentOutOfRangeException(nameof(threads));
        return new[]
        {
            "sequential_matcher", "--database_path", databasePath,
            "--FeatureMatching.use_gpu", "0",
            "--FeatureMatching.max_num_matches", "8192",
            "--FeatureMatching.num_threads", threads.ToString(CultureInfo.InvariantCulture)
        };
    }

    public static IReadOnlyList<string> BuildMatcherArguments(string databasePath, int threads)
    {
        if (string.IsNullOrWhiteSpace(databasePath)) throw new ArgumentException("Database path is required.", nameof(databasePath));
        if (threads < 1 || threads > 8) throw new ArgumentOutOfRangeException(nameof(threads));
        return new[]
        {
            "exhaustive_matcher", "--database_path", databasePath,
            "--FeatureMatching.use_gpu", "0",
            "--FeatureMatching.max_num_matches", "8192",
            "--FeatureMatching.num_threads", threads.ToString(CultureInfo.InvariantCulture)
        };
    }

    public static IReadOnlyList<string> BuildUndistorterArguments(string imagePath, string sparsePath, string outputPath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || string.IsNullOrWhiteSpace(sparsePath) ||
            string.IsNullOrWhiteSpace(outputPath)) throw new ArgumentException("Undistorter paths are required.");
        return new[]
        {
            "image_undistorter", "--image_path", imagePath,
            "--input_path", sparsePath, "--output_path", outputPath,
            "--output_type", "COLMAP"
        };
    }

    // Pin the selected-block path to CPU PatchMatch; regression tests exercise this exact setting.
    public static GroundOpenMvsCpuDenseEngine.DenseAlgorithm SelectedBlockDenseAlgorithm =>
        GroundOpenMvsCpuDenseEngine.DenseAlgorithm.CpuPatchMatch;

    public static IReadOnlyList<string> BuildSelectedBlockDensifyArguments(string scenePath, int threads) =>
        GroundOpenMvsCpuDenseEngine.BuildCpuDensifyArguments(scenePath, threads, SelectedBlockDenseAlgorithm);

    private static GroundOpenMvsCpuDenseEngine.Result RunOpenMvs(string binDirectory,
        string colmapWorkspace, string outputDirectory, Action<string>? onProgress,
        CancellationToken token, string diagnosticContext) =>
        GroundOpenMvsCpuDenseEngine.BuildFromColmapWorkspace(
            binDirectory, colmapWorkspace, outputDirectory,
            SelectedBlockDenseAlgorithm,
            onProgress, token, diagnosticContext, resolutionLevel: 1);

    private static async Task RunColmap(string executable, IEnumerable<string> args, string cwd,
        string logPath, CancellationToken token)
    {
        bool batch = executable.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
        var psi = new ProcessStartInfo
        {
            FileName = batch ? (Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe") : executable,
            WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        if (batch) { psi.ArgumentList.Add("/d"); psi.ArgumentList.Add("/c"); psi.ArgumentList.Add(executable); }
        string[] arguments = args.ToArray();
        foreach (string arg in arguments) psi.ArgumentList.Add(arg);
        string? activityFile = null;
        for (int i = 0; i + 1 < arguments.Length; i++)
            if (arguments[i] is "--database_path" or "--output_path" or "--output_dir")
            {
                activityFile = Path.IsPathRooted(arguments[i + 1]) ? arguments[i + 1] : Path.GetFullPath(Path.Combine(cwd, arguments[i + 1]));
                break;
            }
        string stage = Path.GetFileNameWithoutExtension(logPath);
        TimeSpan stageTimeout = stage.Contains("matches_importer", StringComparison.OrdinalIgnoreCase)
            ? PhotogrammetryWatchdogPolicy.MatchesImporterTimeout
            : PhotogrammetryWatchdogPolicy.DefaultStageTimeout;
        await PhotogrammetryProcessDiagnostics.RunAsync(psi, "COLMAP", stage, logPath,
            "pipeline=HCE600 selected-block; cwd=" + cwd, token,
            activityFilePath: activityFile, overallTimeout: stageTimeout).ConfigureAwait(false);
    }

    private static void CopyVerified(string source, string destination)
    {
        string copiedHash;
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.SequentialScan))
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 1024 * 1024, FileOptions.SequentialScan))
            {
                byte[] buffer = new byte[1024 * 1024];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    output.Write(buffer, 0, read);
                }
                output.Flush(true);
            }
            copiedHash = Convert.ToHexString(hash.GetHashAndReset());
        }
        using var verify = File.OpenRead(destination);
        string verifiedHash = Convert.ToHexString(SHA256.HashData(verify));
        if (!string.Equals(copiedHash, verifiedHash, StringComparison.Ordinal))
            throw new IOException("Copied image SHA-256 verification failed: " + source);
    }

    private sealed record SparseModelQa(int InputImages, int RegisteredImages,
        int MinimumRegisteredImages, double MeanReprojectionError, double P95ReprojectionError);

    private static SparseModelQa ValidateSparseModelQa(string workspace, int expectedInputImages)
    {
        string path = Path.Combine(workspace, "HCE600_SPARSE_MODEL_QA.json");
        if (!File.Exists(path))
            throw new FileNotFoundException("HCE600_SPARSE_MODEL_QA.json is required for georeference-only recovery.", path);
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement json = document.RootElement;
        bool accepted = json.TryGetProperty("accepted", out var acceptedElement) &&
            acceptedElement.ValueKind == JsonValueKind.True;
        int inputImages = json.TryGetProperty("inputImages", out var inputElement) ? inputElement.GetInt32() : 0;
        int registeredImages = json.TryGetProperty("registeredImages", out var registeredElement) ? registeredElement.GetInt32() : 0;
        int minimumRegistered = json.TryGetProperty("minimumRegisteredImages", out var minimumElement) ? minimumElement.GetInt32() : 0;
        double mean = json.TryGetProperty("meanReprojectionErrorPixels", out var meanElement) ? meanElement.GetDouble() : double.NaN;
        double p95 = json.TryGetProperty("p95ReprojectionErrorPixels", out var p95Element) ? p95Element.GetDouble() : double.NaN;
        string selectedModel = json.TryGetProperty("selectedModel", out var modelElement) &&
            modelElement.ValueKind == JsonValueKind.String ? modelElement.GetString() ?? string.Empty : string.Empty;
        int pointCount = json.TryGetProperty("pointCount", out var pointElement) ? pointElement.GetInt32() : 0;
        int required = Math.Max(15, (int)Math.Ceiling(expectedInputImages * 0.75));
        if (!accepted || inputImages != expectedInputImages || registeredImages < required ||
            minimumRegistered < required || registeredImages < minimumRegistered ||
            !double.IsFinite(mean) || mean > 2.0 || !double.IsFinite(p95) || p95 > 4.0 ||
            string.IsNullOrWhiteSpace(selectedModel) || pointCount <= 0)
            throw new InvalidDataException("Existing sparse model QA is missing, rejected, stale, or below the 75%/reprojection gates; georeference-only mode will not use it.");

        string sparseRoot = Path.GetFullPath(Path.Combine(workspace, "sparse"));
        string selectedModelPath = Path.GetFullPath(Path.IsPathRooted(selectedModel)
            ? selectedModel : Path.Combine(workspace, selectedModel));
        EnsureInside(selectedModelPath, sparseRoot, "selected sparse model");
        if (!Directory.Exists(selectedModelPath))
            throw new DirectoryNotFoundException("Sparse QA selected model directory is missing: " + selectedModelPath);
        SparseModelQuality actual = SelectBestSparseModel(sparseRoot);
        if (!selectedModelPath.Equals(actual.Directory, StringComparison.OrdinalIgnoreCase) ||
            actual.RegisteredImages != registeredImages || actual.PointCount != pointCount ||
            Math.Abs(actual.MeanReprojectionError - mean) > 1e-6 ||
            Math.Abs(actual.P95ReprojectionError - p95) > 1e-6)
            throw new InvalidDataException("HCE600 sparse QA JSON does not match the current selected COLMAP binary model.");
        return new SparseModelQa(inputImages, registeredImages, minimumRegistered, mean, p95);
    }

    private static int ValidateSparseImageList(
        string imagesTxtPath,
        Hce600ResumeArtifactRecovery.RecoveredTask task,
        Hce600QueueBlockState block)
    {
        if (task.VirtualImageNames.Count != task.ImagePaths.Count)
            throw new InvalidDataException("Recovered task virtual image-name mapping is incomplete.");
        var virtualByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < task.ImagePaths.Count; i++)
            virtualByPath[Path.GetFullPath(task.ImagePaths[i])] = NormalizeColmapImageName(task.VirtualImageNames[i]);

        var expectedVirtual = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var basenameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (string imagePath in block.ImagePaths)
        {
            string full = Path.GetFullPath(imagePath);
            if (!virtualByPath.TryGetValue(full, out string? virtualName))
                throw new InvalidDataException("Selected block image is not present in the recovered task image-name map: " + imagePath);
            expectedVirtual.Add(virtualName);
            string basename = GetColmapImageBasename(virtualName);
            basenameCounts[basename] = basenameCounts.TryGetValue(basename, out int count) ? count + 1 : 1;
        }

        var registered = ReadColmapRegisteredImageNames(imagesTxtPath);
        int required = Math.Max(15, (int)Math.Ceiling(block.ImagePaths.Count * 0.75));
        if (registered.Count < required || registered.Count > block.ImagePaths.Count)
            throw new InvalidDataException($"Existing sparse model registers {registered.Count}/{block.ImagePaths.Count} images; georeference-only mode requires at least {required} and will not use a stale/incomplete model.");
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string rawName in registered)
        {
            string name = NormalizeColmapImageName(rawName);
            if (!unique.Add(name))
                throw new InvalidDataException("COLMAP images.txt contains duplicate registered image names: " + rawName);
            if (expectedVirtual.Contains(name)) continue;
            string basename = GetColmapImageBasename(name);
            if (!basenameCounts.TryGetValue(basename, out int count) || count != 1)
                throw new InvalidDataException("COLMAP registered image does not map unambiguously to the selected block: " + rawName);
        }
        return registered.Count;
    }

    private static List<string> ReadColmapRegisteredImageNames(string imagesTxtPath)
    {
        string[] lines = File.ReadAllLines(imagesTxtPath);
        var names = new List<string>();
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
            string[] parts = line.Split((char[]?)null, 10, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 10 ||
                !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out _) ||
                !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                !double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                !double.TryParse(parts[5], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                !double.TryParse(parts[6], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                !double.TryParse(parts[7], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                !int.TryParse(parts[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out _) ||
                string.IsNullOrWhiteSpace(parts[9]))
                throw new InvalidDataException($"Malformed COLMAP images.txt image record at line {i + 1}.");
            names.Add(parts[9]);
            if (i + 1 < lines.Length) i++; // skip the following 2D-observation line
        }
        return names;
    }

    private static string NormalizeColmapImageName(string name)
    {
        string normalized = (name ?? string.Empty).Trim().Replace('\\', '/');
        while (normalized.StartsWith("./", StringComparison.Ordinal)) normalized = normalized[2..];
        if (normalized.StartsWith("/", StringComparison.Ordinal) ||
            normalized.Split('/').Any(part => part == ".." || part == "."))
            throw new InvalidDataException("COLMAP image name contains an absolute or parent-relative path: " + name);
        return normalized;
    }

    private static string GetColmapImageBasename(string name)
    {
        int slash = name.LastIndexOf('/');
        return slash >= 0 ? name[(slash + 1)..] : name;
    }

    private static void EnsureNoReparsePointPath(string path, string allowedRoot)
    {
        string current = Path.GetFullPath(path);
        string root = Path.GetFullPath(allowedRoot);
        while (true)
        {
            if (Directory.Exists(current) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Refusing to access a selected-block path containing a reparse point: " + current);
            if (current.Equals(root, StringComparison.OrdinalIgnoreCase)) break;
            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) ||
                !current.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                    Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Selected-block path escaped its approved root.");
            current = parent;
        }
    }

    private static void EnsureInside(string path, string allowedRoot, string label)
    {
        string full = Path.GetFullPath(path);
        string root = Path.GetFullPath(allowedRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(label + " escapes its isolated workspace: " + full);
    }

    private static void EnsureOutside(string path, string protectedRoot, string label)
    {
        string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string root = Path.GetFullPath(protectedRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (full.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(label + " must be outside protected source/artifact tree: " + root);
    }

    private static string SafeName(string value)
    {
        foreach (char ch in Path.GetInvalidFileNameChars()) value = value.Replace(ch, '_');
        return string.IsNullOrWhiteSpace(value) ? "block" : value;
    }

    private static string ResolveColmap()
    {
        string configured = AppSettingsManager.Current.PhotogrammetryExePath ?? "";
        if (File.Exists(configured)) return configured;
        string root = AppDomain.CurrentDomain.BaseDirectory;
        foreach (string folder in new[] { Path.Combine(root, "COLMAP"), Path.Combine(root, "Tools", "COLMAP") })
        {
            if (!Directory.Exists(folder)) continue;
            string? batch = Directory.GetFiles(folder, "COLMAP.bat", SearchOption.AllDirectories).FirstOrDefault();
            if (batch != null) return batch;
            string? exe = Directory.GetFiles(folder, "colmap.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (exe != null) return exe;
        }
        return "";
    }

    private static string ResolveOpenMvsBin()
    {
        string configured = AppSettingsManager.Current.OpenMvsBinDirectory ?? "";
        if (Directory.Exists(configured) && File.Exists(Path.Combine(configured, "InterfaceCOLMAP.exe")) &&
            File.Exists(Path.Combine(configured, "DensifyPointCloud.exe"))) return configured;
        string root = AppDomain.CurrentDomain.BaseDirectory;
        foreach (string folder in new[] { Path.Combine(root, "OpenMVS"), Path.Combine(root, "Tools", "OpenMVS") })
        {
            if (!Directory.Exists(folder)) continue;
            string? exe = Directory.GetFiles(folder, "InterfaceCOLMAP.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (exe == null) continue;
            string candidate = Path.GetDirectoryName(exe)!;
            if (File.Exists(Path.Combine(candidate, "DensifyPointCloud.exe"))) return candidate;
        }
        return "";
    }
}
