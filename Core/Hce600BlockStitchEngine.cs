using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ExpertNormCAD.Engines;

namespace ExpertNormCAD.Core
{
    /// <summary>Read-only source intake and independent overlapping COLMAP blocks for CHCNAV/LandStar photos.</summary>
    public static partial class Hce600BlockStitchEngine
    {
        private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
            { ".jpg", ".jpeg", ".png", ".tif", ".tiff" };

        /// <summary>
        /// Existing queue manifests are immutable under ordinary full-run entry points.
        /// Replanning is allowed only through the explicit resume/selection workflow.
        /// </summary>
        public static void ValidateQueueManifestMode(string manifestPath, bool resumeOnly)
        {
            if (!resumeOnly && File.Exists(manifestPath))
                throw new InvalidOperationException(
                    "Обнаружен существующий queue-state.json. Автоматическая перенарезка старого проекта запрещена; " +
                    "используйте режим «Допрогон из манифеста» для выбранных блоков. " +
                    "Манифест и сохранённые списки кадров не изменены.");
        }

        public static Task<string> RunResumeAsync(string sourceRoot, string outputRoot, int blockSize,
            int overlap, int matcherOverlap, int maxFeatures, int threads, CancellationToken token,
            IProgress<string>? progress = null, Func<bool>? stopAfterCurrentBlock = null) =>
            RunAsync(sourceRoot, outputRoot, blockSize, overlap, matcherOverlap, maxFeatures, threads,
                token, progress, stopAfterCurrentBlock, resumeOnly: true);

        public static async Task<string> RunAsync(string sourceRoot, string outputRoot, int blockSize,
            int overlap, int matcherOverlap, int maxFeatures, int threads, CancellationToken token, IProgress<string>? progress = null,
            Func<bool>? stopAfterCurrentBlock = null, bool resumeOnly = false,
            bool pooledMode = false, Hce600PooledBlockPlanner.Options? pooledOptions = null,
            int denseResolutionLevel = 1, bool useSpatialSequenceMatching = false,
            IReadOnlyCollection<string>? selectedPooledBlockKeys = null,
            bool useOpenClPreprocessing = false,
            Action<int>? stageChanged = null, Action<int>? stageSkipped = null,
            Action<int, string>? stageFailed = null)
        {
            if (pooledMode)
                return await RunPooledAsync(sourceRoot, outputRoot, matcherOverlap, maxFeatures, threads,
                    token, progress, stopAfterCurrentBlock, resumeOnly, pooledOptions, denseResolutionLevel,
                    selectedPooledBlockKeys, useOpenClPreprocessing, stageChanged: stageChanged, stageSkipped: stageSkipped, stageFailed: stageFailed).ConfigureAwait(false);
            if (!Directory.Exists(sourceRoot)) throw new DirectoryNotFoundException("Папка HCE600 не найдена.");
            string canonicalSourceRoot = Path.GetFullPath(sourceRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string canonicalOutputRoot = Path.GetFullPath(outputRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string sourcePrefix = canonicalSourceRoot + Path.DirectorySeparatorChar;
            if (string.Equals(canonicalSourceRoot, canonicalOutputRoot, StringComparison.OrdinalIgnoreCase) ||
                canonicalOutputRoot.StartsWith(sourcePrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    "Безопасность исходных данных: каталог результатов находится внутри исходной папки HCE600. " +
                    "Выберите или используйте каталог результатов вне всего дерева исходной выгрузки.");
            if (blockSize < 20 || blockSize > 1000 || overlap < 3 || overlap >= blockSize || matcherOverlap < 1 || matcherOverlap > 30 || maxFeatures < 500 || maxFeatures > 50000 || threads < 1 || threads > 64)
                throw new ArgumentOutOfRangeException(nameof(blockSize));
            string colmap = ResolveColmap();
            if (string.IsNullOrWhiteSpace(colmap))
                throw new FileNotFoundException("COLMAP не найден. Укажите путь в Настройках или положите COLMAP в Tools/COLMAP рядом с программой.");
            string openMvsBin = ResolveOpenMvsBin();
            if (string.IsNullOrWhiteSpace(openMvsBin))
                throw new FileNotFoundException("OpenMVS runtime не найден. Укажите папку bin в Настройках или положите OpenMVS в Tools/OpenMVS рядом с программой.");

            using var lease = await Task.Run(() => GroundColmapProcessSupervisor.BeginOperation(), token);
            using var resourceMonitor = ComputerPerformanceMonitor.Start("HCE600 — блочная фотограмметрия", snapshot => progress?.Report("[РЕСУРСЫ] " + snapshot));
            string preflight = ComputerPerformanceMonitor.GetPreflightSummary(outputRoot);
            progress?.Report("Проверка компьютера: " + preflight);
            Directory.CreateDirectory(outputRoot);
            string hceDiagnosticDirectory = Path.Combine(outputRoot, "_diagnostics", "HCE600");
            Directory.CreateDirectory(hceDiagnosticDirectory);
            File.WriteAllText(Path.Combine(hceDiagnosticDirectory, "latest-run.json"),
                JsonSerializer.Serialize(new { outputRoot = Path.GetFullPath(outputRoot),
                    startedUtc = DateTime.UtcNow, algorithm = "HCE600-COLMAP-OpenMVS-surface-first-v1" },
                    new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            string resultsRoot = Path.Combine(outputRoot, "01_РЕЗУЛЬТАТЫ");
            Directory.CreateDirectory(resultsRoot);
            string graphDirectory = Path.Combine(outputRoot, "_IMAGE_TASK_GRAPH");
            Directory.CreateDirectory(graphDirectory);
            string graphStatusPath = Path.Combine(graphDirectory, "HCE600_INTER_TASK_GRAPH_STATUS.json");
            File.WriteAllText(graphStatusPath, JsonSerializer.Serialize(new
            {
                schema = "HCE600_INTER_TASK_GRAPH_STATUS_V1",
                status = "WAITING_FOR_IMAGE_TASK_BLOCKS",
                generatedUtc = DateTime.UtcNow,
                message = "The standalone Media audit is written before block processing; the inter-task graph starts after the ImageTask block queue.",
                sourceImagesModified = false
            }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            string fullRoot = Path.GetFullPath(sourceRoot);
            // Media audit is a standalone stage and is persisted at the results root immediately.
            string mediaRoot = Path.Combine(fullRoot, "Media");
            string mediaAuditDirectory = Path.Combine(outputRoot, "_MEDIA_AUDIT");
            var mediaAudit = Hce600MediaAudit.Run(mediaRoot, mediaAuditDirectory);
            string mediaFeatureSummary = "feature extraction будет выполнен непосредственно в общей базе _IMAGE_TASK_GRAPH/database.db после подготовки ImageTask.";
            progress?.Report($"Отдельный аудит Media: {mediaAudit.FileCount:N0} файлов; " +
                $"METADATA_ONLY={mediaAudit.MetadataOnly:N0}; AUDIT_PENDING={mediaAudit.AuditPending:N0}; " +
                $"признаки: {mediaFeatureSummary}. Пространственно подтверждённых=0; Media не передаются в mapper/dense scene.");
            var tasks = DiscoverTasks(fullRoot);
            if (tasks.Count == 0) throw new InvalidDataException("В выбранной папке не найдены ImageTask с фотографиями и служебными файлами задачи.");
            // Read task_info identities once so independent passes are merged only
            // when BaseId and CorsShiftId explicitly match.
            var intake = LandStarModelCaptureIntakeEngine.Inspect(fullRoot, token);
            var identityByDirectory = intake.Tasks
                .GroupBy(t => Path.GetFullPath(Path.Combine(fullRoot, t.RelativeDirectory)), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            tasks = tasks.Select(task =>
            {
                string directory = Path.GetFullPath(task.Directory);
                return identityByDirectory.TryGetValue(directory, out var identity)
                    ? task with { BaseId = identity.BaseId, CoordinateShiftId = identity.CoordinateShiftId }
                    : task;
            }).ToList();
            string queueManifestPath = Hce600ResumeQueueStore.GetDefaultPath(outputRoot);
            ValidateQueueManifestMode(queueManifestPath, resumeOnly);
            var durableQueue = Hce600ResumeQueueStore.LoadOrCreate(queueManifestPath);
            var prefilterSummary = new List<string>();
            if (resumeOnly)
            {
                foreach (var task in tasks)
                {
                    token.ThrowIfCancellationRequested();
                    if (!durableQueue.TaskImagePaths.TryGetValue(task.Name, out var savedPaths) || savedPaths.Count < 3)
                    {
                        // Backward compatibility: older manifests persisted each block's ordered
                        // image paths. Reconstruct the task sequence by joining their saved overlaps.
                        var savedBlocks = durableQueue.Blocks
                            .Where(x => string.Equals(x.TaskName, task.Name, StringComparison.OrdinalIgnoreCase) && x.ImagePaths.Count >= 3)
                            .OrderBy(x => x.BlockName, StringComparer.OrdinalIgnoreCase).ToList();
                        var reconstructed = new List<string>();
                        foreach (var savedBlock in savedBlocks)
                        {
                            if (reconstructed.Count == 0)
                            {
                                reconstructed.AddRange(savedBlock.ImagePaths);
                                continue;
                            }
                            int overlapCount = Math.Min(reconstructed.Count, savedBlock.ImagePaths.Count);
                            while (overlapCount > 0 &&
                                !reconstructed.Skip(reconstructed.Count - overlapCount)
                                    .SequenceEqual(savedBlock.ImagePaths.Take(overlapCount), StringComparer.OrdinalIgnoreCase))
                                overlapCount--;
                            reconstructed.AddRange(savedBlock.ImagePaths.Skip(overlapCount));
                        }
                        if (reconstructed.Count < 3)
                            throw new InvalidDataException($"Resume-only остановлен: в манифесте нет сохранённых списков фото для задачи '{task.Name}'. Повторный фотоотбор не запускался.");
                        savedPaths = reconstructed;
                        durableQueue.TaskImagePaths[task.Name] = reconstructed;
                        Hce600ResumeQueueStore.SaveAtomic(queueManifestPath, durableQueue);
                    }
                    var restoredImages = new List<string>(savedPaths.Count);
                    string taskPrefix = Path.GetFullPath(task.Directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    foreach (string relativePath in savedPaths)
                    {
                        if (Path.IsPathRooted(relativePath))
                            throw new InvalidDataException($"Resume-only: абсолютный путь в манифесте запрещён ({relativePath}).");
                        string imagePath = Path.GetFullPath(Path.Combine(task.Directory, relativePath));
                        if (!imagePath.StartsWith(taskPrefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(imagePath))
                            throw new FileNotFoundException($"Resume-only: сохранённый кадр отсутствует или выходит за каталог задачи: {relativePath}", imagePath);
                        restoredImages.Add(imagePath);
                    }
                    task.Images.Clear();
                    task.Images.AddRange(restoredImages);
                    prefilterSummary.Add($"RESUME-ONLY {task.Name}: восстановлено {restoredImages.Count} кадров из манифеста; повторный фотоотбор отключён.");
                }
            }
            else
            {
                foreach (var task in tasks)
                {
                    token.ThrowIfCancellationRequested();
                    string filterDirectory = Path.Combine(outputRoot, SafeName(task.Name));
                    Directory.CreateDirectory(filterDirectory);
                    TryMarkHidden(filterDirectory);
                    prefilterSummary.Add($"Task coordinate identity {task.Name}: BaseId={task.BaseId}; CorsShiftId={task.CoordinateShiftId}.");
                    string precisionPath = Path.Combine(task.Directory, "precisionCoefficient.txt");
                    if (File.Exists(precisionPath))
                    {
                        string rawPrecision = File.ReadAllText(precisionPath).Trim();
                        prefilterSummary.Add("  precisionCoefficient.txt raw (meaning/units unconfirmed): " + rawPrecision);
                    }
                    stageChanged?.Invoke(1);
                    var filter = Hce600PhotoPreFilter.Filter(task.Directory, task.Images,
                        Path.Combine(filterDirectory, "HCE600_PHOTO_FILTER_REPORT.csv"), token,
                        message => progress?.Report($"Предварительный отбор {task.Name}: {message}"));
                    task.Images.Clear();
                    task.Images.AddRange(filter.SelectedImages);
                    prefilterSummary.Add($"Предварительный отбор {task.Name}: исходно {filter.InputCount}; оставлено {filter.SelectedImages.Count}; исключено {filter.ExcludedCount}; проверено близких пар {filter.CandidatePairsCompared}; время {filter.ElapsedMilliseconds} мс.");
                    SessionBlackBoxLogger.Log("HCE600 / фильтр кадров", "Предварительный отбор кадров завершён.", new Dictionary<string, string> { ["Задача"] = task.Name, ["Исходно"] = filter.InputCount.ToString(CultureInfo.InvariantCulture), ["Оставлено"] = filter.SelectedImages.Count.ToString(CultureInfo.InvariantCulture), ["Исключено"] = filter.ExcludedCount.ToString(CultureInfo.InvariantCulture), ["Сравнено_пар"] = filter.CandidatePairsCompared.ToString(CultureInfo.InvariantCulture), ["Длительность_мс"] = filter.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture), ["Отчёт"] = filter.ReportPath });
                    foreach (string note in filter.Notes) prefilterSummary.Add("  FILTER: " + note);
                    prefilterSummary.Add("  FILTER CSV: " + filter.ReportPath);
                    durableQueue.TaskImagePaths[task.Name] = task.Images.Select(p => Path.GetRelativePath(task.Directory, p)).ToList();
                }
                Hce600ResumeQueueStore.SaveAtomic(queueManifestPath, durableQueue);
            }
            int totalImages = tasks.Sum(t => t.Images.Count);
            int plannedBlocks = tasks.Sum(t => CountPlannedBlocks(t.Images.Count, blockSize, overlap));
            int mediaImages = mediaAudit.FileCount;
            var totalTimer = Stopwatch.StartNew();
            SessionBlackBoxLogger.Log("HCE600 / запуск", "Начата блочная фотограмметрия.", new Dictionary<string, string> { ["Источник"] = fullRoot, ["Выход"] = outputRoot, ["COLMAP"] = colmap, ["OpenMVS_bin"] = openMvsBin, ["Задач"] = tasks.Count.ToString(CultureInfo.InvariantCulture), ["Кадров_после_фильтра"] = totalImages.ToString(CultureInfo.InvariantCulture), ["Блоков_план"] = plannedBlocks.ToString(CultureInfo.InvariantCulture), ["Размер_блока"] = blockSize.ToString(CultureInfo.InvariantCulture), ["Перекрытие_блоков"] = overlap.ToString(CultureInfo.InvariantCulture), ["Matcher_overlap"] = matcherOverlap.ToString(CultureInfo.InvariantCulture), ["Max_features"] = maxFeatures.ToString(CultureInfo.InvariantCulture), ["Потоков"] = threads.ToString(CultureInfo.InvariantCulture) });
            var report = new List<string> { "HCE600 — БЛОЧНАЯ СШИВКА ФОТО", "Аппаратная проверка: " + preflight, "Источник: " + sourceRoot,
                "COLMAP: " + colmap, "OpenMVS bin: " + openMvsBin,
                $"Размер блока: {blockSize}; перекрытие блоков: {overlap}; matcher overlap: {matcherOverlap}; max features: {maxFeatures}; CPU threads: {threads}",
                "Исходники не изменяются. ImageTask обрабатываются раздельно.",
                resumeOnly ? "РЕЖИМ: ДОПРОГОН ИЗ МАНИФЕСТА; повторный фотоотбор отключён; обрабатываются только отмеченные блоки." : "РЕЖИМ: ОБЫЧНЫЙ ПОЛНЫЙ ЗАПУСК.",
                "Каждый блок: COLMAP SfM -> undistorted COLMAP workspace -> OpenMVS CPU dense cloud.", "" };
            report.AddRange(prefilterSummary);
            report.Add($"Media audit: files={mediaAudit.FileCount}; AUDIT_PENDING={mediaAudit.AuditPending}; METADATA_ONLY={mediaAudit.MetadataOnly}; SPATIALLY_VERIFIED={mediaAudit.SpatiallyVerified}; REJECTED/AMBIGUOUS={mediaAudit.RejectedOrAmbiguous}.");
            report.Add("Media audit CSV: " + mediaAudit.CsvPath);
            report.Add("Media audit JSON: " + mediaAudit.JsonPath);
            report.Add("Media masked feature extraction: " + mediaFeatureSummary);
            report.Add("Media: read-only аудит и маски немедленно сохранены в _MEDIA_AUDIT; межтиповое сопоставление и RANSAC выполняются в общей базе _IMAGE_TASK_GRAPH после обработки ImageTask.");
            report.Add($"План обработки: {tasks.Count} задач ImageTask; {totalImages:N0} фото после предварительного отбора; {plannedBlocks:N0} блоков по {blockSize} кадров, block overlap {overlap}, matcher overlap {matcherOverlap}, max features {maxFeatures}; COLMAP/OpenMVS CPU, до {threads} потоков.");
            if (mediaImages > 0) report.Add($"Отдельно обнаружено Media-фото: {mediaImages:N0}. Они не смешиваются с ImageTask до подтверждения автоматической парности и траекторной привязки.");
            progress?.Report($"План готов: {tasks.Count} задач, {totalImages:N0} фото ImageTask, {plannedBlocks:N0} блоков. Щадящий CPU-режим; предварительный ETA уточнится после первого блока.");
            var interTaskGraphPositions = new List<Hce600TaskPairCandidateBuilder.ImagePosition>();
            // Materialize the complete queue before processing so blocks not reached after
            // stop-after-current remain durably visible as Queued.
            foreach (var queuedTask in tasks)
            {
                int queuedStep = blockSize - overlap;
                int queuedBlockNo = 0;
                for (int queuedStart = 0; queuedStart < queuedTask.Images.Count; queuedStart += queuedStep)
                {
                    var queuedImages = queuedTask.Images.Skip(queuedStart).Take(blockSize).ToList();
                    if (queuedImages.Count < 3) break;
                    queuedBlockNo++;
                    string queuedFingerprint = ComputeBlockFingerprint(queuedTask.Directory, queuedImages,
                        blockSize, overlap, matcherOverlap, maxFeatures, threads, useSpatialSequenceMatching);
                    string queuedKey = queuedTask.Name + "/" + $"block_{queuedBlockNo:D4}";
                    var existing = durableQueue.Blocks.FirstOrDefault(x => string.Equals(x.Key, queuedKey, StringComparison.Ordinal));
                    string previousFingerprint = existing?.Fingerprint ?? string.Empty;
                    var queuedState = Hce600ResumeQueueStore.Upsert(durableQueue, queuedKey,
                        queuedTask.Name, $"block_{queuedBlockNo:D4}", queuedFingerprint);
                    if (!string.IsNullOrEmpty(previousFingerprint) &&
                        !string.Equals(previousFingerprint, queuedFingerprint, StringComparison.Ordinal))
                    {
                        queuedState.Status = Hce600QueueBlockStatus.Queued;
                        queuedState.LastCompletedStage = null;
                        queuedState.Error = "Fingerprint входных данных изменился; требуется повторная проверка артефактов.";
                    }
                    queuedState.ImagePaths = queuedImages.Select(p => Path.GetRelativePath(queuedTask.Directory, p)).ToList();
                }
            }
            Hce600ResumeQueueStore.SaveAtomic(queueManifestPath, durableQueue);
            int attempted = 0, completed = 0, resumed = 0, newlyCompleted = 0, failedBlocks = 0;
            bool stopRequested = false;
            foreach (var task in tasks)
            {
                token.ThrowIfCancellationRequested();
                string taskOut = Path.Combine(outputRoot, SafeName(task.Name));
                Directory.CreateDirectory(taskOut);
                TryMarkHidden(taskOut);
                report.Add($"Задача {task.Name}: фото {task.Images.Count}");
                SessionBlackBoxLogger.Log("HCE600 / задача", "Начата обработка ImageTask.", new Dictionary<string, string> { ["Задача"] = task.Name, ["Каталог"] = task.Directory, ["Кадров"] = task.Images.Count.ToString(CultureInfo.InvariantCulture) });
                var poseIndex = Hce600PoseIndex.Build(task.Directory, task.Images,
                    Path.Combine(taskOut, "HCE600_CAMERA_POSE_INDEX.csv"));
                var localNeIndex = Hce600LocalNeIndex.Build(task.Directory, task.Images,
                    Path.Combine(taskOut, "HCE600_LOCAL_NE_COORDINATES.csv"));
                interTaskGraphPositions.AddRange(BuildTaskGraphPositions(task, poseIndex.OutputPath, localNeIndex.OutputPath));
                SessionBlackBoxLogger.Log("HCE600 / координаты", "Сопоставление локальных E/N/H с кадрами завершено.", new Dictionary<string, string> { ["Задача"] = task.Name, ["Строк_источника"] = localNeIndex.SourceRows.ToString(CultureInfo.InvariantCulture), ["Matched"] = localNeIndex.ImagesMatched.ToString(CultureInfo.InvariantCulture), ["Ambiguous"] = localNeIndex.ImagesAmbiguous.ToString(CultureInfo.InvariantCulture), ["Missing"] = localNeIndex.ImagesMissing.ToString(CultureInfo.InvariantCulture), ["CSV"] = localNeIndex.OutputPath });
                report.Add($"  Local E/N/H: rows={localNeIndex.SourceRows}; matched={localNeIndex.ImagesMatched}; " +
                    $"complete E/N/H={localNeIndex.ImagesWithCompleteEnh}; missing E/N={localNeIndex.ImagesWithoutEn}; " +
                    $"missing H={localNeIndex.ImagesWithoutHeight}; ambiguous={localNeIndex.ImagesAmbiguous}; " +
                    $"missing image match={localNeIndex.ImagesMissing}. Source coordinates are used directly.");
                if (!string.IsNullOrWhiteSpace(localNeIndex.OutputPath))
                    report.Add("  Local NE CSV (source coordinates, no transformation): " + localNeIndex.OutputPath);
                foreach (string warning in localNeIndex.Warnings) report.Add("  LOCAL NE WARNING: " + warning);
                foreach (string error in localNeIndex.Errors) report.Add("  LOCAL NE ERROR: " + error);
                foreach (string warning in localNeIndex.Warnings) SessionBlackBoxLogger.LogWarning("HCE600 / координаты", warning, new Dictionary<string, string> { ["Задача"] = task.Name, ["Источник"] = "posFile_NE.txt" });
                foreach (string error in localNeIndex.Errors) SessionBlackBoxLogger.LogError("HCE600 / координаты", error, null, new Dictionary<string, string> { ["Задача"] = task.Name, ["Источник"] = "posFile_NE.txt" });
                SessionBlackBoxLogger.Log("HCE600 / позы", "Индекс GNSS/IMU и поз камер построен.", new Dictionary<string, string> { ["Задача"] = task.Name, ["Строк_источника"] = poseIndex.SourceRows.ToString(CultureInfo.InvariantCulture), ["Matched"] = poseIndex.ImagesMatched.ToString(CultureInfo.InvariantCulture), ["WGS84_2D"] = poseIndex.ValidWgs84Positions.ToString(CultureInfo.InvariantCulture), ["WGS84_3D"] = poseIndex.ValidWgs84Positions3D.ToString(CultureInfo.InvariantCulture), ["Без_позы"] = poseIndex.ImagesWithoutPose.ToString(CultureInfo.InvariantCulture), ["Ambiguous"] = poseIndex.ImagesAmbiguous.ToString(CultureInfo.InvariantCulture) });
                report.Add($"  GNSS/IMU diagnostic index: rows={poseIndex.SourceRows}; matched={poseIndex.ImagesMatched}; " +
                    $"WGS84 2D={poseIndex.ValidWgs84Positions}; WGS84 3D={poseIndex.ValidWgs84Positions3D}; " +
                    $"ambiguous={poseIndex.ImagesAmbiguous}; no-pose={poseIndex.ImagesWithoutPose}; " +
                    $"invalid-WGS84={poseIndex.ImagesWithoutValidWgs84}");
                if (!string.IsNullOrWhiteSpace(poseIndex.OutputPath))
                    report.Add("  Pose index CSV: " + poseIndex.OutputPath);
                foreach (string warning in poseIndex.Warnings) report.Add("  POSE WARNING: " + warning);
                foreach (string error in poseIndex.Errors) report.Add("  POSE ERROR: " + error);
                int step = blockSize - overlap, blockNo = 0;
                var taskGeoreferencedDsmRasters = new List<string>();
                var taskDtmCandidateRasters = new List<string>();
                var taskDtmEstimateRasters = new List<string>();
                for (int start = 0; start < task.Images.Count; start += step)
                {
                    token.ThrowIfCancellationRequested();
                    var images = task.Images.Skip(start).Take(blockSize).ToList();
                    if (images.Count < 3) break;
                    blockNo++;
                    string block = Path.Combine(taskOut, $"block_{blockNo:D4}");
                    string checkpointPath = Path.Combine(block, "HCE600_BLOCK_COMPLETE.json");
                    string fingerprint = ComputeBlockFingerprint(task.Directory, images, blockSize, overlap, matcherOverlap, maxFeatures, threads, useSpatialSequenceMatching);
                    string queueKey = task.Name + "/" + $"block_{blockNo:D4}";
                    var selectionState = durableQueue.Blocks.FirstOrDefault(x => string.Equals(x.Key, queueKey, StringComparison.Ordinal));
                    bool fingerprintChanged = selectionState?.Error?.StartsWith(
                        "Fingerprint входных данных изменился", StringComparison.OrdinalIgnoreCase) == true;

                    // In Resume-only mode, inventory every block before applying the selection gate.
                    // This preserves sparse models of unchecked blocks for a complete task-level merge.
                    if (resumeOnly && !fingerprintChanged)
                    {
                        var savedInventory = Hce600ResumeQueueStore.InspectBlock(block);
                        if (savedInventory.SparseModelDirectory is string reusableSparse &&
                            IsCompleteSparseModel(reusableSparse))
                        {
                            string sparseBlocks = Path.Combine(taskOut, "sparse_blocks");
                            Directory.CreateDirectory(sparseBlocks);
                            string retainedPrefix = $"block_{blockNo:D4}_{fingerprint[..8]}";
                            bool alreadyRetained = Directory.GetDirectories(sparseBlocks)
                                .Any(d => Path.GetFileName(d).StartsWith(retainedPrefix, StringComparison.OrdinalIgnoreCase) &&
                                    IsCompleteSparseModel(d));
                            if (!alreadyRetained)
                            {
                                string retained = Path.Combine(sparseBlocks,
                                    $"block_{blockNo:D4}_{fingerprint[..8]}");
                                if (Directory.Exists(retained))
                                    retained += "_" + Guid.NewGuid().ToString("N");
                                CopyDirectory(reusableSparse, retained);
                                report.Add($"  RESUME INVENTORY: sparse unchecked/previous block {blockNo:D4} retained for final task merge.");
                            }
                        }
                    }

                    if (resumeOnly && (selectionState == null || !selectionState.Selected))
                    {
                        report.Add($"  {queueKey}: пропущен — блок не отмечен в сохранённой очереди.");
                        continue;
                    }
                    attempted++;
                    SessionBlackBoxLogger.Log("HCE600 / блок", "Начата подготовка блока.", new Dictionary<string, string> { ["Задача"] = task.Name, ["Блок"] = blockNo.ToString(CultureInfo.InvariantCulture), ["Попытка"] = attempted.ToString(CultureInfo.InvariantCulture), ["План"] = plannedBlocks.ToString(CultureInfo.InvariantCulture), ["Кадров"] = images.Count.ToString(CultureInfo.InvariantCulture), ["Первый_индекс"] = start.ToString(CultureInfo.InvariantCulture), ["Размер_блока"] = blockSize.ToString(CultureInfo.InvariantCulture), ["Перекрытие"] = overlap.ToString(CultureInfo.InvariantCulture), ["Fingerprint"] = fingerprint });
                    string blockQaPath = Path.Combine(taskOut, $"block_{blockNo:D4}_QA.json");
                    var durableBlock = Hce600ResumeQueueStore.Upsert(durableQueue,
                        queueKey, task.Name, $"block_{blockNo:D4}", fingerprint);
                    durableBlock.Status = Hce600QueueBlockStatus.Running;
                    durableBlock.CurrentStage = Hce600ResumeStage.Inventory;
                    durableBlock.LastAttemptUtc = DateTime.UtcNow;
                    durableBlock.Error = null;
                    durableBlock.ImagePaths = images.Select(p => Path.GetRelativePath(task.Directory, p)).ToList();
                    durableBlock.LogPaths = new List<string>
                    {
                        Path.Combine(block, "logs", "COLMAP"),
                        Path.Combine(block, "openmvs", "logs")
                    };
                    Hce600ResumeQueueStore.SaveAtomic(queueManifestPath, durableQueue);
                    try
                    {
                    WriteBlockQa(blockQaPath, "RUNNING", task.Name, blockNo, block, images.Count, fingerprint);
                    if (resumeOnly && fingerprintChanged)
                        throw new InvalidDataException("Resume-only остановлен: fingerprint входных кадров изменился; прежние COLMAP/OpenMVS артефакты не будут переименованы или использованы как данные новой версии блока.");
                    if (TryLoadBlockCheckpoint(checkpointPath, block, outputRoot, fingerprint, blockSize, overlap, matcherOverlap, maxFeatures, threads, images.Count, out var savedCheckpoint))
                    {
                        string promotedPath = PromoteBlockResult(resultsRoot, task.Name, blockNo, savedCheckpoint!);
                        if (!string.Equals(promotedPath, savedCheckpoint!.DensePlyPath, StringComparison.OrdinalIgnoreCase))
                        {
                            savedCheckpoint = savedCheckpoint with { DensePlyPath = promotedPath };
                            SaveBlockCheckpoint(checkpointPath, savedCheckpoint);
                        }
                        bool resumedGeoreferenced = Path.GetFileName(promotedPath).Contains("ENH_local", StringComparison.OrdinalIgnoreCase);
                        string? resumedDsm = BuildBlockDsm(promotedPath, Path.Combine(resultsRoot, SafeName(task.Name)),
                            blockNo, resumedGeoreferenced, task.Name, report, progress);
                        if (resumedGeoreferenced && !string.IsNullOrWhiteSpace(resumedDsm))
                            taskGeoreferencedDsmRasters.Add(resumedDsm);
                        if (resumedGeoreferenced)
                        {
                            string? resumedDtm = BuildBlockDtmCandidate(promotedPath,
                                Path.Combine(resultsRoot, SafeName(task.Name)), blockNo, task.Name, report, progress);
                            if (!string.IsNullOrWhiteSpace(resumedDtm))
                            {
                                taskDtmCandidateRasters.Add(resumedDtm);
                                string estimate = GetDtmEstimatePath(resumedDtm);
                                if (File.Exists(estimate)) taskDtmEstimateRasters.Add(estimate);
                            }
                        }
                        string resumedOpenMvs = Path.Combine(block, "openmvs");
                        if (plannedBlocks == 1 && Directory.Exists(resumedOpenMvs) &&
                            File.Exists(Path.Combine(resumedOpenMvs, "scene_dense.mvs")))
                        {
                            string resumedDense = File.Exists(Path.Combine(resumedOpenMvs, "scene_dense.ply"))
                                ? Path.Combine(resumedOpenMvs, "scene_dense.ply") : promotedPath;
                            await BuildMeshAndTextureTaskAsync(openMvsBin, task, taskOut,
                                Path.Combine(resultsRoot, SafeName(task.Name)), Path.Combine(block, "sparse_txt"),
                                resumedOpenMvs, resumedDense, token, report, progress);
                        }
                        CleanupCompletedBlockWorkspace(block);
                        durableBlock.Status = Hce600QueueBlockStatus.Completed;
                        durableBlock.CurrentStage = Hce600ResumeStage.DenseValidation;
                        durableBlock.LastCompletedStage = Hce600ResumeStage.DenseValidation;
                        durableBlock.Error = null;
                        Hce600ResumeQueueStore.SaveAtomic(queueManifestPath, durableQueue);
                        completed++;
                        resumed++;
                        WriteBlockQa(blockQaPath, "COMPLETE", task.Name, blockNo, block, images.Count, fingerprint,
                            detail: "Restored from a validated block checkpoint.");
                        report.Add($"  block_{blockNo:D4}: уже готов, пропущен при возобновлении; dense={savedCheckpoint!.DensePlyPath}");
                        progress?.Report($"Блок {attempted}/{plannedBlocks}: {task.Name} / {blockNo} уже готов — повторный расчёт не требуется.");
                        if (stopAfterCurrentBlock?.Invoke() == true)
                        {
                            stopRequested = true;
                            report.Add("ОЧЕРЕДЬ ОСТАНОВЛЕНА ПО ЗАПРОСУ ВЛАДЕЛЬЦА после проверки готового блока.");
                            break;
                        }
                        if (start + blockSize >= task.Images.Count) break;
                        continue;
                    }
                    await WaitForMemoryHeadroomAsync(token, progress);
                    var blockTimer = Stopwatch.StartNew();
                    var resumeInventory = Hce600ResumeQueueStore.InspectBlock(block);
                    string txt = Path.Combine(block, "sparse_txt");
                    Directory.CreateDirectory(txt);
                    GroundOpenMvsCpuDenseEngine.Result dense;

                    if (resumeInventory.Disposition == Hce600ResumeDisposition.IncompleteWorkspace)
                    {
                        throw new InvalidDataException("Найден неполный COLMAP/OpenMVS workspace. Все артефакты сохранены; автоматическая очистка и повторный SfM запрещены. " + resumeInventory.Reason);
                    }
                    else if (resumeInventory.Disposition == Hce600ResumeDisposition.SkipCompletedDense)
                    {
                        if (!GroundOpenMvsCpuDenseEngine.TryReadPlyHeader(
                            resumeInventory.DensePlyPath!, out long existingVertices, out bool existingRgb, out string plyError))
                            throw new InvalidDataException("Существующий dense PLY не прошёл структурную проверку: " + plyError);
                        dense = new GroundOpenMvsCpuDenseEngine.Result(true,
                            "Повторно использовано готовое плотное облако; DensifyPointCloud пропущен.",
                            resumeInventory.ScenePath ?? Path.Combine(block, "openmvs", "scene.mvs"),
                            resumeInventory.DensePlyPath!, existingVertices, existingRgb,
                            Path.Combine(block, "openmvs", "logs"), "Reused validated OpenMVS dense PLY");
                        report.Add("  RESUME GUARD: валидный scene_dense.ply найден; COLMAP и DensifyPointCloud пропущены.");
                        if (resumeInventory.SparseModelDirectory is string savedSparse &&
                            !File.Exists(Path.Combine(txt, "images.txt")))
                        {
                            await Run(colmap, new[] { "model_converter", "--input_path", savedSparse,
                                "--output_path", txt, "--output_type", "TXT" },
                                block, token, task.Name, blockNo, "resume_model_converter", progress);
                        }
                    }
                    else if (resumeInventory.Disposition == Hce600ResumeDisposition.DensifyFromScene ||
                             resumeInventory.Disposition == Hce600ResumeDisposition.ImportThenDensify ||
                             resumeInventory.Disposition == Hce600ResumeDisposition.UndistortThenImportAndDensify)
                    {
                        string denseWorkspace = Path.Combine(block, "colmap_dense");
                        string imageDir = Path.Combine(block, "images");
                        string? sparseModel = resumeInventory.SparseModelDirectory;
                        if (resumeInventory.Disposition != Hce600ResumeDisposition.DensifyFromScene && sparseModel == null)
                            throw new InvalidDataException("Resume Guard не нашёл валидную COLMAP sparse-модель; ранние стадии не пропускаются.");

                        if (resumeInventory.UndistortedImageCount == 0)
                        {
                            if (sparseModel == null)
                                throw new InvalidDataException("Нельзя восстановить undistorted workspace без валидной sparse-модели.");
                            Directory.CreateDirectory(imageDir);
                            int existingInputImages = Directory.Exists(imageDir)
                                ? Directory.EnumerateFiles(imageDir, "*", SearchOption.AllDirectories)
                                    .Count(p => Extensions.Contains(Path.GetExtension(p)))
                                : 0;
                            if (existingInputImages == 0)
                            {
                                foreach (string sourceImage in images)
                                {
                                    token.ThrowIfCancellationRequested();
                                    string relative = Path.GetRelativePath(task.Directory, sourceImage);
                                    string destination = Path.Combine(imageDir, relative);
                                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                                    if (!File.Exists(destination)) File.Copy(sourceImage, destination);
                                }
                            }
                            Directory.CreateDirectory(denseWorkspace);
                            progress?.Report($"Блок {attempted}/{plannedBlocks}: {task.Name} / {blockNo} — восстановление только undistorted workspace из готовой sparse-модели");
                            durableBlock.CurrentStage = Hce600ResumeStage.Undistortion;
                        Hce600ResumeQueueStore.SaveAtomic(queueManifestPath, durableQueue);
                        await Run(colmap, new[] { "image_undistorter", "--image_path", imageDir,
                                "--input_path", sparseModel, "--output_path", denseWorkspace,
                                "--output_type", "COLMAP", "--max_image_size", "2400" },
                                block, token, task.Name, blockNo, "resume_image_undistorter", progress);
                        }

                        int resumeImageCount = GroundOpenMvsCpuDenseEngine.CountUndistortedImages(denseWorkspace);
                        if (resumeImageCount == 0)
                            throw new InvalidDataException("Resume Guard не получил undistorted images; все исходные артефакты сохранены.");

                        Directory.CreateDirectory(txt);
                        if (sparseModel != null && !File.Exists(Path.Combine(txt, "images.txt")))
                        {
                            await Run(colmap, new[] { "model_converter", "--input_path", sparseModel,
                                "--output_path", txt, "--output_type", "TXT" },
                                block, token, task.Name, blockNo, "resume_model_converter", progress);
                        }

                        report.Add($"  RESUME GUARD: {resumeInventory.Reason} Sparse={sparseModel ?? "(не найден)"}; undistorted={resumeImageCount}.");
                        durableBlock.CurrentStage = Hce600ResumeStage.Densification;
                        Hce600ResumeQueueStore.SaveAtomic(queueManifestPath, durableQueue);
                        durableBlock.CurrentStage = Hce600ResumeStage.Densification;
                        Hce600ResumeQueueStore.SaveAtomic(queueManifestPath, durableQueue);
                        dense = await Task.Run(() => GroundOpenMvsCpuDenseEngine.BuildFromColmapWorkspace(
                            openMvsBin, denseWorkspace, Path.Combine(block, "openmvs"),
                            GroundOpenMvsCpuDenseEngine.DenseAlgorithm.CpuPatchMatch,
                            message => progress?.Report($"Блок {attempted}/{plannedBlocks}: {task.Name} / {blockNo} — {message}"), token,
                            $"pipeline=HCE600-Resume; task={task.Name}; block={blockNo:D4}", denseResolutionLevel), token);
                    }
                    else
                    {
                        durableBlock.CurrentStage = Hce600ResumeStage.FeatureExtraction;
                        Hce600ResumeQueueStore.SaveAtomic(queueManifestPath, durableQueue);
                                            // Existing block workspaces are never deleted during retries.
                                            report.Add("  RESUME: повторное использование/сохранение найденных артефактов; destructive cleanup запрещён.");
                                            string imageDir = Path.Combine(block, "images");
                                            string db = Path.Combine(block, "database.db");
                                            string sparse = Path.Combine(block, "sparse");
                                            Directory.CreateDirectory(imageDir); Directory.CreateDirectory(sparse);
                                            progress?.Report($"Блок {attempted}/{plannedBlocks}: {task.Name} / {blockNo} — копирование {images.Count} кадров");
                                            for (int i = 0; i < images.Count; i++)
                                            {
                                                token.ThrowIfCancellationRequested();
                                                // Preserve the image path relative to the task root. COLMAP stores this
                                                // relative name in images.txt and the georeference matcher uses the same key.
                                                // OpenMVS workspace validation is recursive and therefore accepts this nesting.
                                                string relativeImagePath = Path.GetRelativePath(task.Directory, images[i]);
                                                string dest = Path.Combine(imageDir, relativeImagePath);
                                                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                                                if (!File.Exists(dest)) File.Copy(images[i], dest);
                                            }
                                            if (useOpenClPreprocessing)
                                            {
                                                var prep = Hce600OpenClPreprocessor.PreprocessDirectory(imageDir, token,
                                                    message => progress?.Report($"Блок {attempted}/{plannedBlocks}: OpenCV UMat — {message}"));
                                                report.Add($"  OpenCV UMat preprocessing: processed={prep.Processed}; OpenCL path={prep.OpenClPath}; CPU fallback={prep.CpuFallback}; failed={prep.Failed}.");
                                            }
                                            stageChanged?.Invoke(2);
                                            progress?.Report($"Блок {attempted}/{plannedBlocks}: {task.Name} / {blockNo} — извлечение признаков COLMAP");
                                            var calibration = Hce600CameraCalibration.Read(Path.Combine(task.Directory, "camera.txt"));
                                            var featureArgs = new List<string> { "feature_extractor", "--database_path", db, "--image_path", imageDir,
                                                "--ImageReader.single_camera", "1", "--FeatureExtraction.use_gpu", "0",
                                                "--FeatureExtraction.num_threads", Math.Max(1, threads).ToString(CultureInfo.InvariantCulture),
                                                "--FeatureExtraction.max_image_size", "2400", "--SiftExtraction.max_num_features", maxFeatures.ToString(CultureInfo.InvariantCulture) };
                                            if (calibration.IsUsable)
                                            {
                                                featureArgs.Add("--ImageReader.camera_model");
                                                featureArgs.Add(calibration.ColmapCameraModel);
                                                featureArgs.Add("--ImageReader.camera_params");
                                                featureArgs.Add(calibration.ToColmapParameters());
                                                report.Add($"  camera.txt: {calibration.ColmapCameraModel} {calibration.Width}x{calibration.Height}; fx={calibration.Fx:G8}; fy={calibration.Fy:G8}; cx={calibration.Cx:G8}; cy={calibration.Cy:G8}; k1={calibration.K1:G6}; k2={calibration.K2:G6}; p1={calibration.P1:G6}; p2={calibration.P2:G6}; k3={calibration.K3:G6}; k4={calibration.K4:G6}; k5={calibration.K5:G6}; k6={calibration.K6:G6}");
                                            }
                                            else
                                            {
                                                report.Add("  camera.txt: полная калибровка OPENCV не подтверждена; COLMAP использует штатную оценку камеры. " + calibration.Message);
                                            }
                                            durableBlock.CurrentStage = Hce600ResumeStage.FeatureExtraction;
                    Hce600ResumeQueueStore.SaveAtomic(queueManifestPath, durableQueue);
                    await Run(colmap, featureArgs, block, token, task.Name, blockNo, "feature_extractor", progress);
                    durableBlock.LastCompletedStage = Hce600ResumeStage.FeatureExtraction;
                    Hce600ResumeQueueStore.SaveAtomic(queueManifestPath, durableQueue);
                                            stageChanged?.Invoke(3);
                                            progress?.Report($"Блок {attempted}/{plannedBlocks}: {task.Name} / {blockNo} — сопоставление соседних кадров");
                                            durableBlock.CurrentStage = Hce600ResumeStage.Matching;
                    Hce600ResumeQueueStore.SaveAtomic(queueManifestPath, durableQueue);
                    int effectiveMatcherOverlap = matcherOverlap;
                                            Hce600MatcherDiagnostics.Result? matcherQa = null;
                                            bool customPairsUsed = false;
                                            if (useSpatialSequenceMatching)
                                            {
                                                string matchList = Path.Combine(block, "match_list.txt");
                                                var pairList = Hce600SpatialSequenceMatcher.WriteMatchList(task.Directory, images, matchList);
                                                if (pairList.Success)
                                                {
                                                    try
                                                    {
                                                        progress?.Report($"Блок {attempted}/{plannedBlocks}: {task.Name} / {blockNo} — Spatial + Sequence matching ({pairList.TotalPairs} пар)");
                                                        await Run(colmap, new[] { "matches_importer", "--database_path", db,
                                                            "--match_list_path", matchList, "--match_type", "pairs",
                                                            "--FeatureMatching.use_gpu", "0",
                                                            "--FeatureMatching.max_num_matches", "8192",
                                                            "--FeatureMatching.num_threads", Math.Max(1, threads).ToString(CultureInfo.InvariantCulture) },
                                                            block, token, task.Name, blockNo, "spatial_sequence_matches_importer", progress);
                                                        customPairsUsed = true;
                                                        report.Add($"  {pairList.Message} Match list: {matchList}");
                                                    }
                                                    catch (Exception ex) when (ex is not OperationCanceledException)
                                                    {
                                                        report.Add("  Spatial + Sequence matching failed; safe fallback to sequential_matcher: " + ex.Message);
                                                    }
                                                }
                                                else report.Add("  Spatial + Sequence fallback: " + pairList.Message);
                                            }
                                            if (!customPairsUsed)
                                            while (true)
                                            {
                                                string matcherStage = "sequential_matcher_overlap" + effectiveMatcherOverlap.ToString(CultureInfo.InvariantCulture);
                                                progress?.Report($"Блок {attempted}/{plannedBlocks}: {task.Name} / {blockNo} — сопоставление кадров (overlap {effectiveMatcherOverlap})");
                                                await Run(colmap, new[] { "sequential_matcher", "--database_path", db,
                                                    "--SequentialMatching.overlap", effectiveMatcherOverlap.ToString(CultureInfo.InvariantCulture),
                                                    "--FeatureMatching.use_gpu", "0",
                                                    "--FeatureMatching.max_num_matches", "8192",
                                                    "--FeatureMatching.num_threads", Math.Max(1, threads).ToString(CultureInfo.InvariantCulture) },
                                                    block, token, task.Name, blockNo, matcherStage, progress);
                        durableBlock.LastCompletedStage = Hce600ResumeStage.Matching;
                        Hce600ResumeQueueStore.SaveAtomic(queueManifestPath, durableQueue);
                                                try
                                                {
                                                    matcherQa = Hce600MatcherDiagnostics.Inspect(db, Path.Combine(block, "HCE600_MATCHER_QA.csv"));
                                                    report.Add($"  MATCHER QA overlap={effectiveMatcherOverlap}: {matcherQa.Summary}; CSV={matcherQa.CsvPath}");
                                                    SessionBlackBoxLogger.Log("HCE600 / matcher QA", "Проверен граф verified image pairs COLMAP.",
                                                        new Dictionary<string, string> {
                                                            ["Задача"] = task.Name, ["Блок"] = blockNo.ToString(CultureInfo.InvariantCulture),
                                                            ["Matcher_overlap"] = effectiveMatcherOverlap.ToString(CultureInfo.InvariantCulture),
                                                            ["Matched_candidate_pairs"] = matcherQa.MatchedCandidatePairs.ToString(CultureInfo.InvariantCulture),
                                                            ["Verified_pairs"] = matcherQa.VerifiedPairs.ToString(CultureInfo.InvariantCulture),
                                                            ["Total_inliers"] = matcherQa.TotalInliers.ToString(CultureInfo.InvariantCulture),
                                                            ["Connected_components"] = matcherQa.ConnectedComponents.ToString(CultureInfo.InvariantCulture),
                                                            ["Largest_component_images"] = matcherQa.LargestComponentImages.ToString(CultureInfo.InvariantCulture),
                                                            ["Image_count"] = matcherQa.ImageCount.ToString(CultureInfo.InvariantCulture),
                                                            ["Isolated_images"] = matcherQa.IsolatedImages.ToString(CultureInfo.InvariantCulture),
                                                            ["QA_CSV"] = matcherQa.CsvPath
                                                        });
                                                }
                                                catch (Exception ex)
                                                {
                                                    report.Add("  MATCHER QA WARNING: не удалось прочитать COLMAP matching database: " + ex.Message);
                                                    SessionBlackBoxLogger.LogWarning("HCE600 / matcher QA", "Не удалось извлечь метрики COLMAP matching database.",
                                                        new Dictionary<string, string> { ["Задача"] = task.Name, ["Блок"] = blockNo.ToString(CultureInfo.InvariantCulture), ["Ошибка"] = ex.Message });
                                                    matcherQa = null;
                                                }
                        
                                                if (matcherQa == null || matcherQa.LargestComponentRatio >= 0.90 || effectiveMatcherOverlap >= 12)
                                                    break;
                        
                                                int nextOverlap = Math.Min(12, effectiveMatcherOverlap * 2);
                                                report.Add($"  MATCHER AUTO-EXPANSION: крупнейшая связная компонента {matcherQa.LargestComponentImages}/{matcherQa.ImageCount}; расширяем overlap {effectiveMatcherOverlap} -> {nextOverlap}.");
                                                effectiveMatcherOverlap = nextOverlap;
                                            }
                                            stageChanged?.Invoke(4);
                                            progress?.Report($"Блок {attempted}/{plannedBlocks}: {task.Name} / {blockNo} — построение sparse-модели");
                                            durableBlock.CurrentStage = Hce600ResumeStage.Mapper;
                    Hce600ResumeQueueStore.SaveAtomic(queueManifestPath, durableQueue);
                    // Local E/N/H observations are used only after SfM for robust
                    // dense-cloud georeferencing. Do not write pose_priors with NULL
                    // position_covariance or invoke pose_prior_mapper: residual/Jacobian
                    // evaluation can become non-finite for this legacy COLMAP schema.
                    var mapperArgs = BuildMappingArguments(db, imageDir, sparse, threads, false).ToList();
                    int mapperThreads = int.Parse(mapperArgs[mapperArgs.IndexOf("--Mapper.num_threads") + 1], CultureInfo.InvariantCulture);
                    const string mappingCommand = "mapper";
                    report.Add($"  COLMAP mapper: {mapperThreads} CPU threads; pose priors disabled; local E/N/H will be applied after dense reconstruction.");
                    await Run(colmap, mapperArgs, block, token, task.Name, blockNo, mappingCommand, progress);
                                            durableBlock.LastCompletedStage = Hce600ResumeStage.Mapper;
                    Hce600ResumeQueueStore.SaveAtomic(queueManifestPath, durableQueue);
                    string? model = new[] { sparse }
                                                .Where(Directory.Exists)
                                                .SelectMany(d => Directory.GetDirectories(d))
                                                .Where(d => File.Exists(Path.Combine(d, "images.bin")) &&
                                                            File.Exists(Path.Combine(d, "cameras.bin")) &&
                                                            File.Exists(Path.Combine(d, "points3D.bin")))
                                                .OrderByDescending(d => new FileInfo(Path.Combine(d, "images.bin")).Length)
                                                .FirstOrDefault();
                                            if (model == null)
                                                throw new InvalidOperationException("COLMAP mapper не сформировал sparse-модель; OpenMVS и image_undistorter пропущены.");
                                            else
                                            {
                                                txt = Path.Combine(block, "sparse_txt"); Directory.CreateDirectory(txt);
                                                await Run(colmap, new[] { "model_converter", "--input_path", model, "--output_path", txt, "--output_type", "TXT" }, block, token, task.Name, blockNo, "model_converter", progress);
                                                int cameras = File.Exists(Path.Combine(txt, "images.txt")) ? File.ReadLines(Path.Combine(txt, "images.txt"))
                                                    .Count(l => !string.IsNullOrWhiteSpace(l) && !l.StartsWith("#") &&
                                                        Extensions.Contains(Path.GetExtension(l.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? string.Empty))) : 0;
                                                int points = File.Exists(Path.Combine(txt, "points3D.txt")) ? File.ReadLines(Path.Combine(txt, "points3D.txt"))
                                                    .Count(l => !string.IsNullOrWhiteSpace(l) && !l.StartsWith("#")) : 0;
                                                string sparseBlocksDirectory = Path.Combine(taskOut, "sparse_blocks");
                                                string retainedSparse = Path.Combine(sparseBlocksDirectory, $"block_{blockNo:D4}_{fingerprint[..8]}");
                                                Directory.CreateDirectory(sparseBlocksDirectory);
                                                if (Directory.Exists(retainedSparse))
                                                    retainedSparse = Path.Combine(sparseBlocksDirectory, $"block_{blockNo:D4}_{fingerprint[..8]}_{Guid.NewGuid():N}");
                                                CopyDirectory(model, retainedSparse);
                                                report.Add($"  block_{blockNo:D4}: registered cameras={cameras}; sparse points={points:N0}; {block}");
                                                report.Add($"  Сохранена sparse-модель блока для последующей увязки: {Path.GetRelativePath(outputRoot, retainedSparse)}");
                                                SessionBlackBoxLogger.Log("HCE600 / COLMAP sparse", "Sparse-модель сформирована.", new Dictionary<string, string> { ["Задача"] = task.Name, ["Блок"] = blockNo.ToString(CultureInfo.InvariantCulture), ["Камер"] = cameras.ToString(CultureInfo.InvariantCulture), ["Sparse_точек"] = points.ToString(CultureInfo.InvariantCulture), ["Каталог"] = model, ["База_байт"] = File.Exists(db) ? new FileInfo(db).Length.ToString(CultureInfo.InvariantCulture) : "0" });
                        
                                                string denseWorkspace = Path.Combine(block, "colmap_dense");
                                                progress?.Report($"Блок {attempted}/{plannedBlocks}: {task.Name} / {blockNo} — подготовка dense workspace COLMAP");
                                                await Run(colmap, new[] { "image_undistorter", "--image_path", imageDir,
                                                    "--input_path", model, "--output_path", denseWorkspace,
                                                    "--output_type", "COLMAP", "--max_image_size", "2400" }, block, token, task.Name, blockNo, "image_undistorter", progress);
                                                int undistortedImages = GroundOpenMvsCpuDenseEngine.CountUndistortedImages(denseWorkspace);
                                                string undistortedSparse = Path.Combine(denseWorkspace, "sparse");
                                                if (undistortedImages == 0)
                                                    throw new InvalidDataException("COLMAP image_undistorter завершился без выходных изображений. " +
                                                        $"Workspace={denseWorkspace}; sparseOutputExists={Directory.Exists(undistortedSparse)}; " +
                                                        $"inputImages={images.Count}; журнал={Path.Combine(block, "logs", "COLMAP", "image_undistorter.log")}");
                                                durableBlock.LastCompletedStage = Hce600ResumeStage.Undistortion;
                        Hce600ResumeQueueStore.SaveAtomic(queueManifestPath, durableQueue);
                        report.Add($"  image_undistorter QA: undistortedImages={undistortedImages}; sparseOutputExists={Directory.Exists(undistortedSparse)}; workspace={denseWorkspace}");
                                                SessionBlackBoxLogger.Log("HCE600 / image_undistorter",
                                                    "Выходной COLMAP dense workspace проверен до запуска OpenMVS.",
                                                    new Dictionary<string, string> { ["Задача"] = task.Name, ["Блок"] = blockNo.ToString(CultureInfo.InvariantCulture),
                                                        ["Входных_кадров"] = images.Count.ToString(CultureInfo.InvariantCulture),
                                                        ["Выпрямленных_кадров"] = undistortedImages.ToString(CultureInfo.InvariantCulture),
                                                        ["Sparse_output"] = Directory.Exists(undistortedSparse).ToString(),
                                                        ["Workspace"] = denseWorkspace });
                        
                                                stageChanged?.Invoke(5);
                                                progress?.Report($"Блок {attempted}/{plannedBlocks}: {task.Name} / {blockNo} — плотная реконструкция OpenMVS CPU");
                                                dense = await Task.Run(() => GroundOpenMvsCpuDenseEngine.BuildFromColmapWorkspace(
                                                    openMvsBin, denseWorkspace, Path.Combine(block, "openmvs"),
                                                    GroundOpenMvsCpuDenseEngine.DenseAlgorithm.CpuPatchMatch,
                                                    message => progress?.Report($"Блок {attempted}/{plannedBlocks}: {task.Name} / {blockNo} — {message}"), token,
                                                    $"pipeline=HCE600; task={task.Name}; block={blockNo:D4}", denseResolutionLevel), token);
                        
                    }
                    if (resumeInventory.SparseModelDirectory is string reusableSparse &&
                        Directory.Exists(reusableSparse))
                    {
                        string sparseBlocksDirectory = Path.Combine(taskOut, "sparse_blocks");
                        string retainedSparse = Path.Combine(sparseBlocksDirectory, $"block_{blockNo:D4}_{fingerprint[..8]}");
                        Directory.CreateDirectory(sparseBlocksDirectory);
                        if (!Directory.Exists(retainedSparse))
                            CopyDirectory(reusableSparse, retainedSparse);
                        report.Add("  RESUME GUARD: сохранённая sparse-модель включена в финальную межблочную увязку: " + retainedSparse);
                    }
                        if (!dense.Success)
                        {
                            report.Add($"  block_{blockNo:D4}: OpenMVS DENSE FAILED: {dense.Message}");
                            throw new InvalidOperationException($"OpenMVS не построил плотное облако для {task.Name}/block_{blockNo:D4}: {dense.Message}");
                        }
                        durableBlock.CurrentStage = Hce600ResumeStage.DenseValidation;
                        durableBlock.LastCompletedStage = Hce600ResumeStage.DenseValidation;
                        Hce600ResumeQueueStore.SaveAtomic(queueManifestPath, durableQueue);
                        report.Add($"  block_{blockNo:D4}: OpenMVS dense vertices {dense.VertexCount:N0}; RGB={dense.HasRgb}; backend={dense.Backend}; PLY={dense.DensePlyPath}");
                        var denseInfo = new FileInfo(dense.DensePlyPath);
                        SessionBlackBoxLogger.Log("HCE600 / OpenMVS dense", "Плотное облако OpenMVS проверено.", new Dictionary<string, string> { ["Задача"] = task.Name, ["Блок"] = blockNo.ToString(CultureInfo.InvariantCulture), ["Вершин"] = dense.VertexCount.ToString(CultureInfo.InvariantCulture), ["RGB"] = dense.HasRgb.ToString(), ["Backend"] = dense.Backend, ["PLY"] = dense.DensePlyPath, ["PLY_байт"] = denseInfo.Exists ? denseInfo.Length.ToString(CultureInfo.InvariantCulture) : "0", ["Scene_MVS"] = dense.ScenePath, ["Логи"] = dense.LogDirectory });
                        string checkpointDensePath = dense.DensePlyPath;
                        string georeferencedPly = Path.Combine(block, "openmvs", "dense_georeferenced_ENH.ply");
                        stageChanged?.Invoke(6);
                        var georeference = Hce600ColmapGeoreference.TryGeoreferenceBlock(
                            Path.Combine(txt, "images.txt"), images, task.Directory, dense.DensePlyPath,
                            georeferencedPly, Path.Combine(block, "HCE600_GEOREFERENCING_REPORT.csv"));
                        report.Add("  GEOREFERENCING: " + georeference.Message);
                        SessionBlackBoxLogger.Log(georeference.Success ? "HCE600 / геопривязка" : "HCE600 / геопривязка предупреждение", georeference.Message, new Dictionary<string, string> { ["Задача"] = task.Name, ["Блок"] = blockNo.ToString(CultureInfo.InvariantCulture), ["Успех"] = georeference.Success.ToString(), ["Controls_inlier"] = georeference.InlierCameraControls.ToString(CultureInfo.InvariantCulture), ["Controls_matched"] = georeference.MatchedCameraControls.ToString(CultureInfo.InvariantCulture), ["RMS_EN"] = georeference.RmsResidual.ToString("F4", CultureInfo.InvariantCulture), ["RMS_H"] = georeference.RmsHeightResidual.ToString("F4", CultureInfo.InvariantCulture), ["Height_applied"] = georeference.HeightApplied.ToString(), ["Vertical_sign_known"] = georeference.VerticalSignKnown.ToString(), ["QA_CSV"] = Path.Combine(block, "HCE600_GEOREFERENCING_REPORT.csv") });
                        if (georeference.Success)
                        {
                            checkpointDensePath = georeference.GeoreferencedPlyPath;
                            report.Add($"  GEOREFERENCING QA: controls={georeference.InlierCameraControls}/{georeference.MatchedCameraControls}; RMS E/N={georeference.RmsResidual:F3}; RMS H={georeference.RmsHeightResidual:F3}; median H={georeference.MedianHeightResidual:F3}; local H applied={georeference.HeightApplied}; vertical sign known={georeference.VerticalSignKnown}.");
                            report.Add("  GEOREFERENCED PLY: " + checkpointDensePath);
                            SessionBlackBoxLogger.Log("HCE600 / геопривязка", "Геопривязанный PLY прошёл внутренние проверки.", new Dictionary<string, string> { ["Задача"] = task.Name, ["Блок"] = blockNo.ToString(CultureInfo.InvariantCulture), ["PLY"] = checkpointDensePath, ["RMS_EN"] = georeference.RmsResidual.ToString("F4", CultureInfo.InvariantCulture), ["RMS_H"] = georeference.RmsHeightResidual.ToString("F4", CultureInfo.InvariantCulture) });
                        }
                        string resultDirectory = Path.Combine(resultsRoot, SafeName(task.Name));
                        Directory.CreateDirectory(resultDirectory);
                        string resultSuffix = georeference.Success ? "ENH_local" : "COLMAP_local";
                        string userResultPly = Path.Combine(resultDirectory, $"block_{blockNo:D4}_{resultSuffix}.ply");
                        if (!string.Equals(Path.GetFullPath(checkpointDensePath), Path.GetFullPath(userResultPly), StringComparison.OrdinalIgnoreCase))
                            File.Copy(checkpointDensePath, userResultPly, overwrite: true);
                        checkpointDensePath = userResultPly;
                        report.Add("  ПОЛЬЗОВАТЕЛЬСКИЙ РЕЗУЛЬТАТ: " + Path.GetRelativePath(outputRoot, userResultPly));
                        string? blockDsm = BuildBlockDsm(userResultPly, resultDirectory, blockNo,
                            georeference.Success, task.Name, report, progress);
                        if (georeference.Success && !string.IsNullOrWhiteSpace(blockDsm))
                            taskGeoreferencedDsmRasters.Add(blockDsm);
                        if (georeference.Success)
                        {
                            string? blockDtm = BuildBlockDtmCandidate(userResultPly, resultDirectory,
                                blockNo, task.Name, report, progress);
                            if (!string.IsNullOrWhiteSpace(blockDtm))
                            {
                                taskDtmCandidateRasters.Add(blockDtm);
                                string estimate = GetDtmEstimatePath(blockDtm);
                                if (File.Exists(estimate)) taskDtmEstimateRasters.Add(estimate);
                            }
                        }
                        SaveBlockCheckpoint(checkpointPath, new BlockCheckpoint(
                            Version: 2, Fingerprint: fingerprint, BlockSize: blockSize, Overlap: overlap, MatcherOverlap: matcherOverlap, MaxFeatures: maxFeatures,
                            Threads: threads, ImageCount: images.Count, DensePlyPath: checkpointDensePath,
                            CompletedUtc: DateTime.UtcNow));
                        durableBlock.Status = Hce600QueueBlockStatus.Completed;
                        durableBlock.CurrentStage = Hce600ResumeStage.DenseValidation;
                        durableBlock.LastCompletedStage = Hce600ResumeStage.DenseValidation;
                        durableBlock.Error = null;
                        Hce600ResumeQueueStore.SaveAtomic(queueManifestPath, durableQueue);
                        var resultInfo = new FileInfo(checkpointDensePath);
                        SessionBlackBoxLogger.Log("HCE600 / checkpoint", "Контрольная точка блока сохранена.", new Dictionary<string, string> { ["Задача"] = task.Name, ["Блок"] = blockNo.ToString(CultureInfo.InvariantCulture), ["Checkpoint"] = checkpointPath, ["Результат"] = checkpointDensePath, ["Результат_байт"] = resultInfo.Exists ? resultInfo.Length.ToString(CultureInfo.InvariantCulture) : "0", ["Fingerprint"] = fingerprint });
                        if (plannedBlocks == 1)
                        {
                            string blockOpenMvs = Path.Combine(block, "openmvs");
                            string meshDensePly = File.Exists(dense.DensePlyPath) ? dense.DensePlyPath : userResultPly;
                            await BuildMeshAndTextureTaskAsync(openMvsBin, task, taskOut, resultDirectory,
                                txt, blockOpenMvs, meshDensePly, token, report, progress);
                        }
                        CleanupCompletedBlockWorkspace(block);
                        completed++;
                        newlyCompleted++;
                        WriteBlockQa(blockQaPath, "COMPLETE", task.Name, blockNo, block, images.Count, fingerprint,
                            detail: "COLMAP sparse, image_undistorter, OpenMVS dense and block post-processing completed.");
                    }
                    blockTimer.Stop();
                    SessionBlackBoxLogger.Log("HCE600 / блок", "Завершён цикл обработки блока.", new Dictionary<string, string> { ["Задача"] = task.Name, ["Блок"] = blockNo.ToString(CultureInfo.InvariantCulture), ["Успешно_готово"] = completed.ToString(CultureInfo.InvariantCulture), ["План"] = plannedBlocks.ToString(CultureInfo.InvariantCulture), ["Длительность_мс"] = blockTimer.Elapsed.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture), ["Новых_в_сессии"] = newlyCompleted.ToString(CultureInfo.InvariantCulture), ["Восстановлено"] = resumed.ToString(CultureInfo.InvariantCulture) });
                    int processedBlocks = completed + failedBlocks;
                    double percent = plannedBlocks == 0 ? 100.0 : processedBlocks * 100.0 / plannedBlocks;
                    string etaText = newlyCompleted > 0
                        ? FormatDuration(TimeSpan.FromSeconds(Math.Max(0,
                            totalTimer.Elapsed.TotalSeconds / newlyCompleted * (plannedBlocks - processedBlocks))))
                        : failedBlocks > 0
                            ? "ожидается первый успешно завершённый блок для оценки"
                            : "уточняется после первого успешно завершённого блока";
                    report.Add($"  Время блока: {FormatDuration(blockTimer.Elapsed)}; обработано: {processedBlocks}/{plannedBlocks} (успешно {completed}, ошибок {failedBlocks}; {percent:F1}%); предварительный остаток: {etaText}.");
                    progress?.Report($"Обработано блоков: {processedBlocks}/{plannedBlocks} (успешно {completed}, ошибок {failedBlocks}; {percent:F1}%). Последний блок: {FormatDuration(blockTimer.Elapsed)}; осталось примерно {etaText}. Оценка пересчитывается по фактической скорости.");
                    if (stopAfterCurrentBlock?.Invoke() == true)
                    {
                        stopRequested = true;
                        report.Add("ОЧЕРЕДЬ ОСТАНОВЛЕНА ПО ЗАПРОСУ ВЛАДЕЛЬЦА после сохранения контрольной точки текущего блока.");
                        SessionBlackBoxLogger.Log("HCE600 / остановка", "Остановка очереди по запросу владельца после сохранения блока.", new Dictionary<string, string> { ["Задача"] = task.Name, ["Блок"] = blockNo.ToString(CultureInfo.InvariantCulture), ["Готово"] = completed.ToString(CultureInfo.InvariantCulture), ["План"] = plannedBlocks.ToString(CultureInfo.InvariantCulture) });
                        break;
                    }
                    if (start + blockSize >= task.Images.Count) break;
                    }
                    catch (OperationCanceledException)
                    {
                        durableBlock.Status = Hce600QueueBlockStatus.Interrupted;
                        durableBlock.Error = "Операция отменена пользователем; сохранены последняя стадия и имеющиеся артефакты.";
                        Hce600ResumeQueueStore.SaveAtomic(queueManifestPath, durableQueue);
                        throw;
                    }
                    catch (Exception blockEx)
                    {
                        durableBlock.Status = Hce600QueueBlockStatus.Failed;
                        durableBlock.Error = blockEx.ToString();
                        Hce600ResumeQueueStore.SaveAtomic(queueManifestPath, durableQueue);
                        failedBlocks++;
                        string failureMessage = blockEx.ToString();
                        report.Add($"  block_{blockNo:D4}: FAILED; очередь продолжится со следующим блоком. {blockEx.Message}");
                        WriteBlockQa(blockQaPath, "FAILED", task.Name, blockNo, block, images.Count, fingerprint,
                            error: failureMessage, detail: "This block failed independently; subsequent blocks remain eligible.");
                        SessionBlackBoxLogger.LogError("HCE600 / блок",
                            "Ошибка изолирована в одном блоке; пакетная очередь продолжится.",
                            blockEx, new Dictionary<string, string> { ["Задача"] = task.Name,
                                ["Блок"] = blockNo.ToString(CultureInfo.InvariantCulture),
                                ["План"] = plannedBlocks.ToString(CultureInfo.InvariantCulture),
                                ["QA"] = blockQaPath });
                        progress?.Report($"Блок {attempted}/{plannedBlocks}: {task.Name} / {blockNo} — ОШИБКА; перехожу к следующему блоку. {blockEx.Message}");
                        continue;
                    }
                }
                if (taskDtmCandidateRasters.Count > 0)
                {
                    try
                    {
                        string taskDtm = Path.Combine(resultsRoot, SafeName(task.Name), "DTM_GROUND_CANDIDATE_ENH_local.asc");
                        var candidate = Hce600SurfaceProductEngine.MergeDtmCandidateRasters(taskDtmCandidateRasters, taskDtm,
                            message => progress?.Report("Фоновая классификация земли: " + message));
                        report.Add("  DTM GROUND CANDIDATE: " + candidate.Message + " Файл: " + candidate.RasterPath);
                        report.Add("  DTM QA: предварительный PMF GroundCandidate; требуется проверка. Большие плоские крыши могут быть ошибочно классифицированы; закрытая зданиями земля остаётся NoData.");
                    }
                    catch (Exception ex)
                    {
                        report.Add("  DTM GROUND CANDIDATE WARNING: " + ex.Message);
                        SessionBlackBoxLogger.LogError("HCE600 / DTM candidate", "Не удалось объединить PMF ground candidate блоков.", ex,
                            new Dictionary<string, string> { ["Task"] = task.Name });
                    }
                }
                if (taskDtmEstimateRasters.Count > 0)
                {
                    try
                    {
                        string estimatePath = Path.Combine(resultsRoot, SafeName(task.Name), "DTM_GROUND_SURFACE_ESTIMATE_ENH_local.asc");
                        var estimate = Hce600SurfaceProductEngine.MergeDtmEstimateRasters(taskDtmEstimateRasters, estimatePath,
                            message => progress?.Report("Фоновая интерполяция наземной поверхности: " + message));
                        report.Add("  DTM GROUND SURFACE ESTIMATE: " + estimate.Message + " Файл: " + estimate.RasterPath);
                        progress?.Report("DTM ESTIMATE ГОТОВО: " + estimate.RasterPath +
                            "; предварительная наземная поверхность, требуется проверка.");
                    }
                    catch (Exception ex)
                    {
                        report.Add("  DTM GROUND SURFACE ESTIMATE WARNING: " + ex.Message);
                        SessionBlackBoxLogger.LogError("HCE600 / DTM estimate", "Не удалось объединить предварительные наземные поверхности блоков.", ex,
                            new Dictionary<string, string> { ["Task"] = task.Name });
                    }
                }

                if (taskGeoreferencedDsmRasters.Count > 0)
                {
                    try
                    {
                        string taskDsm = Path.Combine(resultsRoot, SafeName(task.Name), "DSM_ENH_local.asc");
                        var mosaic = Hce600SurfaceProductEngine.MergeDsmRasters(taskGeoreferencedDsmRasters, taskDsm,
                            message => progress?.Report("Фоновая обработка поверхности: " + message));
                        report.Add("  ПОВЕРХНОСТЬ ГОТОВА: " + mosaic.Message + " Файл: " + mosaic.RasterPath);
                        SessionBlackBoxLogger.Log("HCE600 / DSM mosaic", mosaic.Message,
                            new Dictionary<string, string> { ["Task"] = task.Name, ["DSM"] = mosaic.RasterPath,
                                ["Blocks"] = taskGeoreferencedDsmRasters.Count.ToString(CultureInfo.InvariantCulture),
                                ["Cells"] = mosaic.OccupiedCells.ToString(CultureInfo.InvariantCulture),
                                ["CellSize"] = mosaic.CellSize.ToString("R", CultureInfo.InvariantCulture) });
                        progress?.Report("ПОВЕРХНОСТЬ ГОТОВА: " + mosaic.RasterPath +
                            "; DSM зарегистрирован в проекте как отключённый Preview; дальнейшие задачи и увязка продолжаются в фоновом режиме.");
                    }
                    catch (Exception ex)
                    {
                        report.Add("  DSM MOSAIC WARNING: " + ex.Message);
                        SessionBlackBoxLogger.LogError("HCE600 / DSM mosaic", "Не удалось объединить DSM-растр блоков.", ex,
                            new Dictionary<string, string> { ["Task"] = task.Name });
                    }
                }
                else report.Add("  DSM MOSAIC: нет блоков с подтверждённой локальной геопривязкой; доступны только отдельные локальные preview, они не публикуются как проектная поверхность.");

                if (stopRequested) break;
                var expectedSparseFingerprints = new Dictionary<int, string>();
                int expectedBlockNo = 0;
                for (int expectedStart = 0; expectedStart < task.Images.Count; expectedStart += step)
                {
                    var expectedImages = task.Images.Skip(expectedStart).Take(blockSize).ToList();
                    if (expectedImages.Count < 3) break;
                    expectedBlockNo++;
                    expectedSparseFingerprints[expectedBlockNo] = ComputeBlockFingerprint(task.Directory,
                        expectedImages, blockSize, overlap, matcherOverlap, maxFeatures, threads, useSpatialSequenceMatching);
                }
                var sparseCoverage = InspectSparseBlockCoverage(taskOut, expectedSparseFingerprints);
                if (!sparseCoverage.IsComplete)
                {
                    string missing = string.Join(", ", sparseCoverage.MissingBlockNumbers.Select(n => n.ToString("D4", CultureInfo.InvariantCulture)));
                    report.Add($"  FINAL TASK STITCH SKIPPED: sparse-модели есть для {sparseCoverage.AvailableBlockCount}/{sparseCoverage.ExpectedBlockCount} блоков; отсутствуют: {missing}. Частичная выборка не выдаётся за полную увязку.");
                }
                else
                {
                    var sparseMerge = await MergeTaskSparseBlocksAsync(colmap, taskOut, task.Name,
                        expectedSparseFingerprints, blockSize, overlap, token, report, progress);
                    if (!sparseMerge.IsComplete || sparseMerge.MergedBlockCount != expectedSparseFingerprints.Count)
                    {
                        report.Add($"  GLOBAL DENSE SKIPPED: объединены {sparseMerge.MergedBlockCount}/{expectedSparseFingerprints.Count} sparse-блоков; не объединено {sparseMerge.UnmergedBlockCount}. Частичная модель не передаётся в глобальную плотную реконструкцию.");
                    }
                    else if (sparseMerge.MergedBlockCount > 1)
                        await BuildGlobalDenseTaskAsync(colmap, openMvsBin, task, taskOut, resultsRoot, token, report, progress, denseResolutionLevel);
                }
                report.Add("");
            }
            if (stopRequested)
            {
                report.Add($"Готовых блоков на момент остановки: {completed} из {plannedBlocks}; ошибок блоков: {failedBlocks}; восстановлено из контрольных точек: {resumed}; новых завершено в этой сессии: {newlyCompleted}; общее время: {FormatDuration(totalTimer.Elapsed)}.");
                report.Add("Очередь можно возобновить повторным запуском: валидные завершённые блоки будут пропущены.");
                string stoppedReportPath = Path.Combine(outputRoot, "HCE600_BLOCK_STITCH_REPORT.txt");
                await File.WriteAllLinesAsync(stoppedReportPath, report, token);
                WriteUserFacingSummary(outputRoot, resultsRoot, report, stopped: true);
                progress?.Report($"Очередь остановлена после блока. Готово {completed}/{plannedBlocks}; повторный запуск продолжит с незавершённого блока.");
                return "ОЧЕРЕДЬ ОСТАНОВЛЕНА ПО ЗАПРОСУ ВЛАДЕЛЬЦА" + Environment.NewLine +
                    string.Join(Environment.NewLine, report) + Environment.NewLine + "Отчёт: " + stoppedReportPath;
            }
            try
            {
                var graphInputs = tasks.Select(t =>
                {
                    var context = ReadTaskCoordinateContext(t.Directory);
                    return new Hce600InterTaskGraphPipeline.TaskInput(
                        t.Name, t.Directory, t.Images, context.BaseId, context.CoordinateShiftId);
                }).ToList();
                string mediaMaskRoot = Path.Combine(mediaAuditDirectory, "MASKS");
                var mediaFrames = mediaAudit.Items
                    .Where(item => !string.IsNullOrWhiteSpace(item.MaskRelativePath) &&
                        File.Exists(Path.Combine(mediaAuditDirectory, item.MaskRelativePath)))
                    .Select(item => Path.Combine(mediaRoot, item.RelativePath))
                    .Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                if (mediaAudit.Items.Count > 0)
                {
                    var allMediaInventory = mediaAudit.Items.Select(item =>
                        Path.Combine(mediaRoot, item.RelativePath)).Where(File.Exists)
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    graphInputs.Add(new Hce600InterTaskGraphPipeline.TaskInput(
                        "MEDIA", mediaRoot, mediaFrames, "", "", IsMedia: true,
                        MaskDirectory: mediaMaskRoot, InventoryImages: allMediaInventory));
                    foreach (var item in mediaAudit.Items.Where(item => mediaFrames.Contains(
                        Path.Combine(mediaRoot, item.RelativePath), StringComparer.OrdinalIgnoreCase)))
                    {
                        string latitudeRaw = !string.IsNullOrWhiteSpace(item.GpsLatitude)
                            ? item.GpsLatitude : item.XmpGpsLatitude;
                        string longitudeRaw = !string.IsNullOrWhiteSpace(item.GpsLongitude)
                            ? item.GpsLongitude : item.XmpGpsLongitude;
                        string latitudeRef = item.GpsLatitudeRef;
                        string longitudeRef = item.GpsLongitudeRef;
                        if (TryParseMediaGps(latitudeRaw, latitudeRef, false, out double latitude) &&
                            TryParseMediaGps(longitudeRaw, longitudeRef, true, out double longitude))
                            interTaskGraphPositions.Add(new Hce600TaskPairCandidateBuilder.ImagePosition(
                                "MEDIA", item.RelativePath, latitude, longitude, null, null, "", ""));
                    }
                }
                var graphRun = await Hce600InterTaskGraphPipeline.RunAsync(colmap, resultsRoot,
                    graphInputs, interTaskGraphPositions, maxFeatures, threads, token, progress,
                    workspaceRoot: outputRoot);
                File.WriteAllText(graphStatusPath, JsonSerializer.Serialize(new
                {
                    schema = "HCE600_INTER_TASK_GRAPH_STATUS_V1",
                    status = graphRun.Status,
                    generatedUtc = DateTime.UtcNow,
                    summaryJson = graphRun.SummaryJson,
                    message = graphRun.Message,
                    sourceImagesModified = false
                }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                report.Add($"INTER-TASK GRAPH: {graphRun.Status}; {graphRun.Message}");
                report.Add($"  Common workspace: {graphRun.Workspace}");
                report.Add($"  QA summary: {graphRun.SummaryJson}");
                if (!string.IsNullOrWhiteSpace(graphRun.EdgesCsv)) report.Add($"  Verified edges: {graphRun.EdgesCsv}");
                if (!string.IsNullOrWhiteSpace(graphRun.ComponentsCsv)) report.Add($"  Components: {graphRun.ComponentsCsv}");
                SessionBlackBoxLogger.Log("HCE600 / inter-task graph", "Завершён общий COLMAP межзадачный граф и QA.",
                    new Dictionary<string, string> { ["Status"] = graphRun.Status, ["Tasks"] = graphRun.TaskCount.ToString(CultureInfo.InvariantCulture),
                        ["Images"] = graphRun.ImageCount.ToString(CultureInfo.InvariantCulture),
                        ["Candidates"] = graphRun.CandidatePairs.ToString(CultureInfo.InvariantCulture),
                        ["VerifiedPairs"] = graphRun.VerifiedImagePairs.ToString(CultureInfo.InvariantCulture),
                        ["AcceptedEdges"] = graphRun.AcceptedEdges.ToString(CultureInfo.InvariantCulture),
                        ["Components"] = graphRun.Components.ToString(CultureInfo.InvariantCulture),
                        ["IsolatedTasks"] = graphRun.IsolatedTasks.ToString(CultureInfo.InvariantCulture) });
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception graphEx)
            {
                Directory.CreateDirectory(graphDirectory);
                string blockedQaPath = Path.Combine(graphDirectory, "HCE600_INTER_TASK_GRAPH_QA.json");
                File.WriteAllText(graphStatusPath, JsonSerializer.Serialize(new
                {
                    schema = "HCE600_INTER_TASK_GRAPH_STATUS_V1",
                    status = "BLOCKED",
                    generatedUtc = DateTime.UtcNow,
                    message = graphEx.Message,
                    sourceImagesModified = false
                }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                File.WriteAllText(blockedQaPath, JsonSerializer.Serialize(new
                {
                    status = "BLOCKED",
                    generatedUtc = DateTime.UtcNow,
                    expectedTaskCount = 26,
                    discoveredTaskCount = tasks.Count,
                    imageCount = tasks.Sum(t => t.Images.Count),
                    taskInventory = tasks.Select(t => new { task = t.Name, imageCount = t.Images.Count }).ToArray(),
                    acceptedTaskEdges = 0,
                    sourceImagesModified = false,
                    error = graphEx.ToString()
                }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
                report.Add("INTER-TASK GRAPH STATUS: BLOCKED; independent per-task outputs are preserved. " + graphEx.Message);
                report.Add("  Blocked QA manifest: " + blockedQaPath);
                SessionBlackBoxLogger.LogError("HCE600 / inter-task graph", "Межзадачный граф не завершён; независимые продукты ImageTask сохранены.", graphEx);
                progress?.Report("Межзадачный граф заблокирован ошибкой; независимые продукты ImageTask сохранены. " + graphEx.Message);
            }
            await MergeMatchingCoordinateContextTasksAsync(tasks, resultsRoot, token, report, progress);
            report.Add($"Готовых блоков: {completed} из {plannedBlocks}; ошибок блоков: {failedBlocks}; попыток в этой сессии: {attempted}; восстановлено из контрольных точек: {resumed}; новых завершено: {newlyCompleted}; общее время: {FormatDuration(totalTimer.Elapsed)}.");
            SessionBlackBoxLogger.Log("HCE600 / итог", "Обработка очереди завершена.", new Dictionary<string, string> { ["Готово"] = completed.ToString(CultureInfo.InvariantCulture), ["План"] = plannedBlocks.ToString(CultureInfo.InvariantCulture), ["Попыток"] = attempted.ToString(CultureInfo.InvariantCulture), ["Восстановлено"] = resumed.ToString(CultureInfo.InvariantCulture), ["Новых"] = newlyCompleted.ToString(CultureInfo.InvariantCulture), ["Длительность_мс"] = totalTimer.Elapsed.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture), ["Результаты"] = resultsRoot });
            report.Add($"Media-фото: {mediaImages:N0}; read-only inventory и маски находятся в _MEDIA_AUDIT; межтиповой граф и итоговые статусы кадров — в _IMAGE_TASK_GRAPH (HCE600_MEDIA_SPATIAL_QA.csv/json). Только SPATIALLY_VERIFIED допускаются к дальнейшему включению; остальные статусы остаются исключёнными.");
            report.Add("Dense cloud: OpenMVS CPU PatchMatch, отдельно для каждого COLMAP-блока. После каждого блока немедленно создаётся DSM preview; геопривязанные DSM объединяются в общий DSM ImageTask. DTM не создаётся автоматически до безопасной классификации Ground.");
            report.Add("Локальная привязка: posFile_NE.txt читается в исходных E/N без пересчёта. Координаты E с началом 14 и N с началом 35 отмечаются как соответствующие рабочему диапазону; значения не сдвигаются и не преобразуются. Для каждого ImageTask создан отдельный HCE600_LOCAL_NE_COORDINATES.csv с точным сопоставлением имени кадра.");
            report.Add("WGS84 posFile.txt сохраняется только как исходная GNSS/IMU диагностика; его повторное преобразование не используется вместо готовой локальной привязки posFile_NE.txt.");
            report.Add("Геопривязка блоков: для блоков с минимум 6 однозначно сопоставленными кадрами с локальными E/N/H и устойчивыми остатками dense PLY преобразуется в систему исходных E/N/H; высота берётся из Elevation в posFile_NE.txt, оценивается по высотной плоскости камеры и проверяется отдельной RMS_H. Для успешного блока сохраняются CSV/JSON QA и dense_georeferenced_ENH.ply. При недостатке связей/плохом остатке исходный PLY сохраняется без преобразования.");
            report.Add("ОГРАНИЧЕНИЕ: перекрывающиеся COLMAP sparse-блоки объединяются внутри каждого ImageTask, если найдено достаточно общих зарегистрированных кадров. После успешной sparse-увязки двух и более блоков запускается отдельная глобальная OpenMVS dense reconstruction внутри ImageTask; отдельные PLY блоков сохраняются. Независимые ImageTask объединяются только при совпадении непустых BaseId и CorsShiftId; перекрывающиеся точки в общей PLY пока не дедуплицируются. DSM создаётся из плотного облака и объединяется в пределах ImageTask только при успешной E/N/H-геопривязке. DTM, Ground/AboveGround/Unknown классификация, OpenMVS ReconstructMesh/TextureMesh запускаются после глобального dense stage при наличии соответствующих runtime executables; ортофото и автоматические контуры зданий ещё не реализованы.");
            progress?.Report($"Очередь завершена: готово {completed}/{plannedBlocks} блоков; восстановлено без пересчёта {resumed}.");
            string reportPath = Path.Combine(outputRoot, "HCE600_BLOCK_STITCH_REPORT.txt");
            await File.WriteAllLinesAsync(reportPath, report, token);
            WriteUserFacingSummary(outputRoot, resultsRoot, report, stopped: false);
            return string.Join(Environment.NewLine, report) + Environment.NewLine + "Отчёт: " + reportPath;
        }

        private static void WriteBlockQa(string path, string status, string taskName, int blockNo,
            string workspace, int imageCount, string fingerprint, string? error = null, string? detail = null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(new
            {
                schema = "HCE600_BLOCK_QA_V1",
                status,
                generatedUtc = DateTime.UtcNow,
                task = taskName,
                block = $"block_{blockNo:D4}",
                imageCount,
                fingerprint,
                workspace,
                colmapLogs = Path.Combine(workspace, "logs", "COLMAP"),
                openMvsLogs = Path.Combine(workspace, "openmvs", "logs"),
                detail,
                error,
                sourceImagesModified = false
            }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.Move(temporary, path, overwrite: true);
        }

        private static async Task MergeMatchingCoordinateContextTasksAsync(
            IReadOnlyList<TaskImages> tasks, string resultsRoot, CancellationToken token,
            List<string> report, IProgress<string>? progress)
        {
            var groups = tasks.Where(t => !string.IsNullOrWhiteSpace(t.BaseId) &&
                    !string.IsNullOrWhiteSpace(t.CoordinateShiftId))
                .GroupBy(t => t.BaseId.Trim() + "|" + t.CoordinateShiftId.Trim(), StringComparer.Ordinal)
                .Where(g => g.Count() > 1).ToList();
            foreach (var group in groups)
            {
                token.ThrowIfCancellationRequested();
                var denseInputs = new List<string>();
                var dsmInputs = new List<string>();
                var dtmInputs = new List<string>();
                var dtmEstimateInputs = new List<string>();
                int contributingTasks = 0;
                foreach (var task in group)
                {
                    string directory = Path.Combine(resultsRoot, SafeName(task.Name));
                    string globalPly = Path.Combine(directory, "merged_dense_ENH_local.ply");
                    List<string> taskPlys = File.Exists(globalPly)
                        ? new List<string> { globalPly }
                        : Directory.Exists(directory)
                            ? Directory.GetFiles(directory, "block_*_ENH_local.ply").OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList()
                            : new List<string>();
                    if (taskPlys.Count > 0)
                    {
                        denseInputs.AddRange(taskPlys);
                        contributingTasks++;
                    }
                    string globalDsm = Path.Combine(directory, "DSM_ENH_local_GLOBAL.asc");
                    string taskDsm = Path.Combine(directory, "DSM_ENH_local.asc");
                    if (File.Exists(globalDsm)) dsmInputs.Add(globalDsm);
                    else if (File.Exists(taskDsm)) dsmInputs.Add(taskDsm);
                    string globalDtm = Path.Combine(directory, "DTM_GROUND_CANDIDATE_ENH_local_GLOBAL.asc");
                    string taskDtm = Path.Combine(directory, "DTM_GROUND_CANDIDATE_ENH_local.asc");
                    if (File.Exists(globalDtm)) dtmInputs.Add(globalDtm);
                    else if (File.Exists(taskDtm)) dtmInputs.Add(taskDtm);
                    string globalEstimate = Path.Combine(directory, "DTM_GROUND_SURFACE_ESTIMATE_ENH_local_GLOBAL.asc");
                    string taskEstimate = Path.Combine(directory, "DTM_GROUND_SURFACE_ESTIMATE_ENH_local.asc");
                    if (File.Exists(globalEstimate)) dtmEstimateInputs.Add(globalEstimate);
                    else if (File.Exists(taskEstimate)) dtmEstimateInputs.Add(taskEstimate);
                }

                if (contributingTasks < 2 || denseInputs.Count < 2)
                {
                    report.Add($"COORDINATE CONTEXT {group.Key}: общая увязка ImageTask пропущена — геопривязанные плотные результаты есть менее чем у двух задач.");
                    continue;
                }

                string unifiedDirectory = Path.Combine(resultsRoot,
                    "Unified_" + SafeName(group.First().BaseId) + "_" + SafeName(group.First().CoordinateShiftId));
                Directory.CreateDirectory(unifiedDirectory);
                try
                {
                    progress?.Report($"Фоновое объединение ImageTask в общей системе координат {group.Key}...");
                    var merged = Hce600DenseCloudMergeEngine.Merge(denseInputs,
                        Path.Combine(unifiedDirectory, "Unified_dense_ENH_local.ply"),
                        message => progress?.Report(message));
                    report.Add($"COORDINATE CONTEXT {group.Key}: {merged.Message}");
                    if (dsmInputs.Count >= 2)
                    {
                        var surface = Hce600SurfaceProductEngine.MergeDsmRasters(dsmInputs,
                            Path.Combine(unifiedDirectory, "Unified_DSM_ENH_local.asc"),
                            message => progress?.Report(message));
                        report.Add("  Unified DSM: " + surface.Message + " " + surface.RasterPath);
                        progress?.Report("ПОВЕРХНОСТЬ ГОТОВА: " + surface.RasterPath +
                            "; общая поверхность совместимых ImageTask готова.");
                    }
                    if (dtmInputs.Count >= 2)
                    {
                        var dtm = Hce600SurfaceProductEngine.MergeDtmCandidateRasters(dtmInputs,
                            Path.Combine(unifiedDirectory, "Unified_DTM_GROUND_CANDIDATE_ENH_local.asc"),
                            message => progress?.Report(message));
                        report.Add("  Unified DTM ground candidate: " + dtm.Message + " " + dtm.RasterPath);
                    }
                    if (dtmEstimateInputs.Count >= 2)
                    {
                        var estimate = Hce600SurfaceProductEngine.MergeDtmEstimateRasters(dtmEstimateInputs,
                            Path.Combine(unifiedDirectory, "Unified_DTM_GROUND_SURFACE_ESTIMATE_ENH_local.asc"),
                            message => progress?.Report(message));
                        report.Add("  Unified DTM ground surface estimate: " + estimate.Message + " " + estimate.RasterPath);
                        progress?.Report("DTM ESTIMATE ГОТОВО: " + estimate.RasterPath +
                            "; предварительная общая наземная поверхность совместимых ImageTask.");
                    }
                    SessionBlackBoxLogger.Log("HCE600 / unified coordinate context",
                        "Объединены геопривязанные ImageTask с одинаковыми BaseId и CorsShiftId.",
                        new Dictionary<string, string> { ["BaseId"] = group.First().BaseId,
                            ["CorsShiftId"] = group.First().CoordinateShiftId,
                            ["Tasks"] = string.Join(";", group.Select(t => t.Name)),
                            ["DenseInputs"] = denseInputs.Count.ToString(CultureInfo.InvariantCulture),
                            ["DenseOutput"] = merged.OutputPath,
                            ["DsmInputs"] = dsmInputs.Count.ToString(CultureInfo.InvariantCulture) });
                }
                catch (Exception ex)
                {
                    report.Add($"COORDINATE CONTEXT WARNING {group.Key}: {ex.Message}. Отдельные ImageTask сохранены.");
                    SessionBlackBoxLogger.LogError("HCE600 / unified coordinate context",
                        "Не удалось объединить ImageTask; индивидуальные результаты сохранены.", ex,
                        new Dictionary<string, string> { ["BaseId"] = group.First().BaseId,
                            ["CorsShiftId"] = group.First().CoordinateShiftId });
                }
            }
        }

        private static string GetDtmEstimatePath(string candidatePath)
        {
            string name = Path.GetFileName(candidatePath).Replace(
                "DTM_GROUND_CANDIDATE", "DTM_GROUND_SURFACE_ESTIMATE", StringComparison.OrdinalIgnoreCase);
            return Path.Combine(Path.GetDirectoryName(candidatePath) ?? string.Empty, name);
        }

        private static string? BuildBlockDtmCandidate(string plyPath, string resultDirectory,
            int blockNo, string taskName, List<string> report, IProgress<string>? progress)
        {
            string dtmPath = Path.Combine(resultDirectory, $"block_{blockNo:D4}_DTM_GROUND_CANDIDATE_ENH_local.asc");
            try
            {
                var candidate = Hce600SurfaceProductEngine.BuildDtmGroundCandidateFromPly(plyPath, dtmPath, 0.5,
                    message => progress?.Report($"HCE600 {taskName} / блок {blockNo}: {message}"));
                report.Add($"  DTM GROUND CANDIDATE: {candidate.Message} Файл: {candidate.RasterPath}");
                SessionBlackBoxLogger.Log("HCE600 / DTM candidate", candidate.Message,
                    new Dictionary<string, string> { ["Task"] = taskName, ["Block"] = blockNo.ToString(CultureInfo.InvariantCulture),
                        ["PLY"] = plyPath, ["DTM"] = candidate.RasterPath, ["Cells"] = candidate.OccupiedCells.ToString(CultureInfo.InvariantCulture),
                        ["CellSizeCoordinateUnits"] = candidate.CellSize.ToString("R", CultureInfo.InvariantCulture),
                        ["Classification"] = "PROVISIONAL_GROUND_CANDIDATE" });
                return candidate.RasterPath;
            }
            catch (Exception ex)
            {
                report.Add($"  DTM GROUND CANDIDATE WARNING block_{blockNo:D4}: {ex.Message}");
                SessionBlackBoxLogger.LogError("HCE600 / DTM candidate", "Не удалось построить предварительный GroundCandidate DTM.",
                    ex, new Dictionary<string, string> { ["Task"] = taskName, ["Block"] = blockNo.ToString(CultureInfo.InvariantCulture),
                        ["PLY"] = plyPath, ["DTM"] = dtmPath });
                return null;
            }
        }

        private static string? BuildBlockDsm(string plyPath, string resultDirectory, int blockNo,
            bool georeferenced, string taskName, List<string> report, IProgress<string>? progress)
        {
            string suffix = georeferenced ? "ENH_local" : "COLMAP_local";
            string dsmPath = Path.Combine(resultDirectory, $"block_{blockNo:D4}_DSM_{suffix}.asc");
            try
            {
                var surface = Hce600SurfaceProductEngine.BuildDsmFromPly(plyPath, dsmPath, 0.5,
                    message => progress?.Report($"HCE600 {taskName} / блок {blockNo}: {message}"));
                report.Add($"  DSM BLOCK: {surface.Message} Файл: {surface.RasterPath}");
                if (georeferenced)
                    progress?.Report("ПОВЕРХНОСТЬ ГОТОВА: " + surface.RasterPath +
                        "; доступна первая поверхность завершённого блока, дальнейшая обработка идёт в фоне.");
                if (!georeferenced)
                    report.Add("  DSM BLOCK WARNING: preview рассчитан в локальной системе COLMAP и не является проектной геопривязанной поверхностью.");
                SessionBlackBoxLogger.Log("HCE600 / DSM block", surface.Message,
                    new Dictionary<string, string> { ["Task"] = taskName, ["Block"] = blockNo.ToString(CultureInfo.InvariantCulture),
                        ["Georeferenced"] = georeferenced.ToString(), ["PLY"] = plyPath,
                        ["DSM"] = surface.RasterPath, ["Cells"] = surface.OccupiedCells.ToString(CultureInfo.InvariantCulture),
                        ["CellSize"] = surface.CellSize.ToString("R", CultureInfo.InvariantCulture) });
                return surface.RasterPath;
            }
            catch (Exception ex)
            {
                report.Add($"  DSM BLOCK WARNING block_{blockNo:D4}: {ex.Message}");
                SessionBlackBoxLogger.LogError("HCE600 / DSM block", "Не удалось построить первичную поверхность блока.", ex,
                    new Dictionary<string, string> { ["Task"] = taskName, ["Block"] = blockNo.ToString(CultureInfo.InvariantCulture),
                        ["PLY"] = plyPath, ["DSM"] = dsmPath });
                return null;
            }
        }

        private static async Task BuildMeshAndTextureTaskAsync(string openMvsBin, TaskImages task,
            string taskOutput, string resultDirectory, string sparseTxt, string openMvsOutput,
            string densePlyPath, CancellationToken token, List<string> report, IProgress<string>? progress)
        {
            string reconstructExe = Path.Combine(openMvsBin, "ReconstructMesh.exe");
            string refineExe = Path.Combine(openMvsBin, "RefineMesh.exe");
            string textureExe = Path.Combine(openMvsBin, "TextureMesh.exe");
            if (!File.Exists(reconstructExe) || !File.Exists(textureExe))
            {
                report.Add("  MESH/TEXTURE: OpenMVS ReconstructMesh.exe or TextureMesh.exe отсутствует; dense PLY и DSM сохранены.");
                return;
            }

            try
            {
                string denseMvs = Path.Combine(openMvsOutput, "scene_dense.mvs");
                string meshPly = Path.Combine(openMvsOutput, "scene_dense_mesh.ply");
                string refinedMvs = Path.Combine(openMvsOutput, "scene_dense_mesh_refined.mvs");
                string refinedPly = Path.Combine(openMvsOutput, "scene_dense_mesh_refined.ply");
                string texturedMvs = Path.Combine(openMvsOutput, "scene_dense_mesh_refined_texture.mvs");
                string texturedPly = Path.Combine(openMvsOutput, "scene_dense_mesh_refined_texture.ply");
                foreach (string file in new[] { meshPly, refinedMvs, refinedPly, texturedMvs, texturedPly })
                    if (File.Exists(file)) File.Delete(file);

                await WaitForMemoryHeadroomAsync(token, progress);
                progress?.Report($"Фоновая 3D-модель {task.Name}: OpenMVS ReconstructMesh...");
                // Official OpenMVS CLI: ReconstructMesh scene_dense.mvs -p scene_dense.ply
                await Run(reconstructExe, new[] { denseMvs, "-p", densePlyPath, "--max-threads", "2" },
                    openMvsOutput, token, task.Name, 9998, "global_reconstruct_mesh", progress);
                if (!File.Exists(meshPly))
                    throw new InvalidDataException("ReconstructMesh завершился без scene_dense_mesh.ply.");

                string meshForTexture = meshPly;
                if (File.Exists(refineExe))
                {
                    try
                    {
                        await WaitForMemoryHeadroomAsync(token, progress);
                        progress?.Report($"Фоновое уточнение сетки {task.Name}: OpenMVS RefineMesh...");
                        await Run(refineExe, new[] { denseMvs, "-m", meshPly, "-o", refinedMvs,
                            "--scales", "1", "--max-threads", "2" },
                            openMvsOutput, token, task.Name, 9997, "global_refine_mesh", progress);
                        if (File.Exists(refinedPly)) meshForTexture = refinedPly;
                        else report.Add("  RefineMesh не создал refined PLY; TextureMesh использует исходную сетку.");
                    }
                    catch (Exception refineError) when (refineError is not OperationCanceledException)
                    {
                        report.Add("  RefineMesh warning: " + refineError.Message + "; продолжаем с исходной сеткой.");
                    }
                }

                bool hasTexturePly = false;
                try
                {
                    await WaitForMemoryHeadroomAsync(token, progress);
                    progress?.Report($"Фоновая текстуризация {task.Name}: OpenMVS TextureMesh...");
                    // Official OpenMVS CLI: TextureMesh scene_dense.mvs -m mesh.ply -o textured.mvs
                    await Run(textureExe, new[] { denseMvs, "-m", meshForTexture, "-o", texturedMvs, "--max-threads", "2" },
                        openMvsOutput, token, task.Name, 9996, "global_texture_mesh", progress);
                    hasTexturePly = File.Exists(texturedPly);
                }
                catch (Exception textureError) when (textureError is not OperationCanceledException)
                {
                    report.Add("  TextureMesh warning: " + textureError.Message + "; сохраняем mesh без текстур.");
                }

                string meshSource = hasTexturePly ? texturedPly : meshForTexture;
                string georeferencedMesh = Path.Combine(openMvsOutput, "scene_dense_mesh_ENH_local.ply");
                var meshGeoreference = Hce600ColmapGeoreference.TryGeoreferenceBlock(
                    Path.Combine(sparseTxt, "images.txt"), task.Images, task.Directory,
                    meshSource, georeferencedMesh,
                    Path.Combine(openMvsOutput, "HCE600_MESH_GEOREFERENCING_REPORT.csv"));
                string suffix = meshGeoreference.Success ? "ENH_local" : "COLMAP_local";
                string resultName = hasTexturePly ? $"merged_mesh_textured_{suffix}.ply" : $"merged_mesh_{suffix}.ply";
                string finalMesh = Path.Combine(resultDirectory, resultName);
                File.Copy(meshGeoreference.Success ? georeferencedMesh : meshSource, finalMesh, overwrite: true);

                // Keep the original local mesh inputs beside the MVS scene; the MVS file may reference them by filename.
                foreach (string meshSidecar in new[] { meshForTexture, texturedPly, texturedMvs }.Where(File.Exists))
                {
                    string target = Path.Combine(resultDirectory, Path.GetFileName(meshSidecar));
                    if (!string.Equals(Path.GetFullPath(meshSidecar), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
                        File.Copy(meshSidecar, target, overwrite: true);
                }
                string textureBase = Path.GetFileNameWithoutExtension(texturedMvs);
                foreach (string sidecar in Directory.EnumerateFiles(openMvsOutput)
                    .Where(f => Path.GetFileName(f).StartsWith(textureBase, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(Path.GetFullPath(f), Path.GetFullPath(texturedMvs), StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(Path.GetFullPath(f), Path.GetFullPath(texturedPly), StringComparison.OrdinalIgnoreCase)))
                {
                    string target = Path.Combine(resultDirectory, Path.GetFileName(sidecar));
                    if (!string.Equals(Path.GetFullPath(sidecar), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
                        File.Copy(sidecar, target, overwrite: true);
                }

                if (meshGeoreference.Success)
                {
                    try
                    {
                        await WaitForMemoryHeadroomAsync(token, progress);
                        string orthoPath = Path.Combine(resultDirectory, "ORTHOPHOTO_ENH_local.tif");
                        var orthophoto = Hce600OrthophotoEngine.BuildFromTexturedMeshPly(finalMesh, orthoPath, 0.5, 4000,
                            message => progress?.Report($"Ортофото / {task.Name}: {message}"));
                        report.Add("  ORTHOPHOTO: " + orthophoto.Message + " Файл: " + orthophoto.OutputPath);
                        SessionBlackBoxLogger.Log("HCE600 / orthophoto", orthophoto.Message,
                            new Dictionary<string, string> { ["Task"] = task.Name, ["Mesh"] = finalMesh,
                                ["Orthophoto"] = orthophoto.OutputPath, ["WorldFile"] = orthophoto.WorldFilePath,
                                ["PixelSizeCoordinateUnits"] = orthophoto.PixelSizeCoordinateUnits.ToString("R", CultureInfo.InvariantCulture),
                                ["CoveredPixels"] = orthophoto.CoveredPixels.ToString(CultureInfo.InvariantCulture) });
                        progress?.Report("ОРТОФОТО ГОТОВО: " + orthophoto.OutputPath +
                            "; локальная E/N привязка, CRS и вертикальный датум не назначены.");
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception orthoError)
                    {
                        report.Add("  ORTHOPHOTO WARNING: " + orthoError.Message + ". Mesh/texture и DSM сохранены.");
                        SessionBlackBoxLogger.LogError("HCE600 / orthophoto",
                            "Не удалось построить ортофото из textured mesh; mesh и поверхности сохранены.", orthoError,
                            new Dictionary<string, string> { ["Task"] = task.Name, ["Mesh"] = finalMesh });
                    }
                }
                report.Add($"  OPENMVS MESH: {(hasTexturePly ? "textured" : "untextured")} mesh сохранён: {finalMesh}");
                report.Add($"  OPENMVS TEXTURE SCENE: {(File.Exists(texturedMvs) ? Path.Combine(resultDirectory, Path.GetFileName(texturedMvs)) : "не создана")}");
                report.Add($"  MESH GEOREFERENCE: {(meshGeoreference.Success ? meshGeoreference.Message : "не подтверждена; mesh оставлен в системе COLMAP: " + meshGeoreference.Message)}");
                SessionBlackBoxLogger.Log("HCE600 / mesh texture",
                    "OpenMVS ReconstructMesh/RefineMesh/TextureMesh completed for dense scene.",
                    new Dictionary<string, string> { ["Task"] = task.Name, ["Mesh"] = finalMesh,
                        ["Textured"] = hasTexturePly.ToString(), ["Georeferenced"] = meshGeoreference.Success.ToString(),
                        ["TextureScene"] = texturedMvs, ["OpenMVS"] = openMvsOutput });
                progress?.Report("МОДЕЛЬ ГОТОВА: " + finalMesh +
                    "; 3D mesh сохранён, CRS/вертикальный датум требуют проверки.");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                report.Add($"  OPENMVS MESH/TEXTURE WARNING ({task.Name}): {ex.Message}. Dense PLY/DSM сохранены.");
                SessionBlackBoxLogger.LogError("HCE600 / mesh texture",
                    "OpenMVS mesh/texture stage failed; dense cloud and surface products remain available.", ex,
                    new Dictionary<string, string> { ["Task"] = task.Name, ["OpenMVS"] = openMvsOutput });
            }
        }

        private static async Task BuildGlobalDenseTaskAsync(string colmap, string openMvsBin,
            TaskImages task, string taskOutput, string resultsRoot, CancellationToken token,
            List<string> report, IProgress<string>? progress, int denseResolutionLevel)
        {
            string runSuffix = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N")[..8];
            string mergedSparse = Path.Combine(taskOutput, "merged_sparse");
            string sparseTxt = Path.Combine(taskOutput, "merged_sparse_txt_" + runSuffix);
            string denseWorkspace = Path.Combine(taskOutput, "global_dense_workspace_" + runSuffix);
            string openMvsOutput = Path.Combine(taskOutput, "global_openmvs_" + runSuffix);
            string resultDirectory = Path.Combine(resultsRoot, SafeName(task.Name));
            try
            {
                await WaitForMemoryHeadroomAsync(token, progress);
                progress?.Report($"Фоновая увязка {task.Name}: подготовка общей sparse-модели...");
                await Run(colmap, new[] { "model_converter", "--input_path", mergedSparse,
                    "--output_path", sparseTxt, "--output_type", "TXT" },
                    taskOutput, token, task.Name, 9999, "global_model_converter", progress);

                progress?.Report($"Фоновая плотная реконструкция {task.Name}: COLMAP undistortion...");
                await Run(colmap, new[] { "image_undistorter", "--image_path", task.Directory,
                    "--input_path", mergedSparse, "--output_path", denseWorkspace,
                    "--output_type", "COLMAP", "--max_image_size", "1600" },
                    taskOutput, token, task.Name, 9999, "global_image_undistorter", progress);

                progress?.Report($"Фоновая плотная реконструкция {task.Name}: OpenMVS CPU PatchMatch...");
                var dense = GroundOpenMvsCpuDenseEngine.BuildFromColmapWorkspace(openMvsBin,
                    denseWorkspace, openMvsOutput, GroundOpenMvsCpuDenseEngine.DenseAlgorithm.CpuPatchMatch,
                    message => progress?.Report($"OpenMVS / {task.Name}: {message}"),
                    token, "HCE600-global-" + task.Name, denseResolutionLevel);
                if (!dense.Success || !File.Exists(dense.DensePlyPath))
                    throw new InvalidDataException("Глобальная плотная реконструкция OpenMVS не дала PLY: " + dense.Message);

                string georeferencedPly = Path.Combine(openMvsOutput, "dense_georeferenced_ENH.ply");
                var georeference = Hce600ColmapGeoreference.TryGeoreferenceBlock(
                    Path.Combine(sparseTxt, "images.txt"), task.Images, task.Directory,
                    dense.DensePlyPath, georeferencedPly,
                    Path.Combine(openMvsOutput, "HCE600_GEOREFERENCING_REPORT.csv"));
                string suffix = georeference.Success ? "ENH_local" : "COLMAP_local";
                string finalPly = Path.Combine(resultDirectory, $"merged_dense_{suffix}.ply");
                Directory.CreateDirectory(resultDirectory);
                string sourcePly = georeference.Success ? georeferencedPly : dense.DensePlyPath;
                File.Copy(sourcePly, finalPly, overwrite: true);

                string dsmPath = Path.Combine(resultDirectory,
                    georeference.Success ? "DSM_ENH_local_GLOBAL.asc" : "DSM_COLMAP_local_GLOBAL.asc");
                var surface = Hce600SurfaceProductEngine.BuildDsmFromPly(finalPly, dsmPath, 0.5,
                    message => progress?.Report($"DSM / {task.Name}: {message}"));
                report.Add($"  GLOBAL DENSE: {dense.Message}");
                report.Add($"  GLOBAL GEOREFERENCE: {(georeference.Success ? georeference.Message : "не подтверждена; итоговый PLY оставлен в системе COLMAP: " + georeference.Message)}");
                report.Add($"  GLOBAL DENSE PLY: {finalPly}");
                report.Add($"  GLOBAL DSM: {surface.Message} Файл: {surface.RasterPath}");
                progress?.Report("ПОВЕРХНОСТЬ ГОТОВА: " + surface.RasterPath +
                    "; глобальный DSM готов и будет зарегистрирован в проекте как отключённый Preview.");
                if (georeference.Success)
                {
                    try
                    {
                        string globalDtmPath = Path.Combine(resultDirectory, "DTM_GROUND_CANDIDATE_ENH_local_GLOBAL.asc");
                        var globalDtm = Hce600SurfaceProductEngine.BuildDtmGroundCandidateFromPly(finalPly, globalDtmPath, 0.5,
                            message => progress?.Report($"DTM candidate / {task.Name}: {message}"));
                        report.Add("  GLOBAL DTM GROUND CANDIDATE: " + globalDtm.Message + " Файл: " + globalDtm.RasterPath);
                        string globalEstimate = GetDtmEstimatePath(globalDtm.RasterPath);
                        if (File.Exists(globalEstimate))
                            progress?.Report("DTM ESTIMATE ГОТОВО: " + globalEstimate +
                                "; предварительная наземная поверхность глобального dense блока.");
                    }
                    catch (Exception dtmError)
                    {
                        report.Add("  GLOBAL DTM GROUND CANDIDATE WARNING: " + dtmError.Message);
                    }
                }
                await BuildMeshAndTextureTaskAsync(openMvsBin, task, taskOutput, resultDirectory,
                    sparseTxt, openMvsOutput, dense.DensePlyPath, token, report, progress);
                SessionBlackBoxLogger.Log("HCE600 / global dense", "Завершена фоновая плотная реконструкция объединённой sparse-модели ImageTask.",
                    new Dictionary<string, string> { ["Task"] = task.Name, ["RegisteredSparseBlocks"] = "2+",
                        ["Georeferenced"] = georeference.Success.ToString(), ["DensePly"] = finalPly,
                        ["DSM"] = surface.RasterPath, ["OpenMVS"] = openMvsOutput,
                        ["DenseMessage"] = dense.Message, ["GeoreferenceMessage"] = georeference.Message });
                progress?.Report($"Глобальное плотное облако {task.Name} готово; DSM сохранён. Остальные ImageTask продолжают фоновую очередь.");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                report.Add($"  GLOBAL DENSE WARNING ({task.Name}): {ex.Message}. Отдельные плотные PLY/DSM блоков сохранены.");
                SessionBlackBoxLogger.LogError("HCE600 / global dense", "Не удалось выполнить глобальную плотную реконструкцию ImageTask; результаты отдельных блоков сохранены.",
                    ex, new Dictionary<string, string> { ["Task"] = task.Name, ["MergedSparse"] = mergedSparse });
            }
        }

        public sealed record Hce600SparseBlockCoverage(
            int ExpectedBlockCount, int AvailableBlockCount, IReadOnlyList<int> MissingBlockNumbers)
        {
            public bool IsComplete => ExpectedBlockCount > 0 && MissingBlockNumbers.Count == 0;
        }

        public sealed record Hce600SparseMergeResult(
            int MergedBlockCount, int UnmergedBlockCount, string? MergedModelPath)
        {
            public bool IsComplete => MergedModelPath != null &&
                MergedBlockCount > 0 && UnmergedBlockCount == 0;
        }

        public static Hce600SparseBlockCoverage InspectSparseBlockCoverage(
            string taskOutput, IReadOnlyDictionary<int, string> expectedFingerprints)
        {
            if (expectedFingerprints == null) throw new ArgumentNullException(nameof(expectedFingerprints));
            string blocksDirectory = Path.Combine(taskOutput, "sparse_blocks");
            var available = new HashSet<int>();
            if (Directory.Exists(blocksDirectory))
            {
                foreach (var expected in expectedFingerprints)
                {
                    if (expected.Key < 1 || string.IsNullOrWhiteSpace(expected.Value) || expected.Value.Length < 8)
                        continue;
                    string prefix = $"block_{expected.Key:D4}_{expected.Value[..8]}";
                    bool found = Directory.GetDirectories(blocksDirectory)
                        .Where(d => Path.GetFileName(d).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        .Any(IsCompleteSparseModel);
                    if (found) available.Add(expected.Key);
                }
            }

            var missing = expectedFingerprints.Keys.OrderBy(n => n).Where(n => !available.Contains(n)).ToArray();
            return new Hce600SparseBlockCoverage(expectedFingerprints.Count, available.Count, missing);
        }

        public sealed record SparseModelOverlapResult(
            bool CanMerge, int FirstImageCount, int SecondImageCount, int CommonImageCount,
            int RequiredCommonImageCount, double SmallerModelOverlapRatio, string Message);

        /// <summary>Reads registered image names from COLMAP images.bin before sparse merging.</summary>
        public static SparseModelOverlapResult AssessSparseModelOverlap(
            string firstModelDirectory, string secondModelDirectory,
            int minimumCommonImages = 3, double minimumSmallerModelRatio = 0.25)
        {
            if (minimumCommonImages < 1) throw new ArgumentOutOfRangeException(nameof(minimumCommonImages));
            if (minimumSmallerModelRatio <= 0 || minimumSmallerModelRatio > 1 || double.IsNaN(minimumSmallerModelRatio))
                throw new ArgumentOutOfRangeException(nameof(minimumSmallerModelRatio));
            int requiredCommon = Math.Max(3, minimumCommonImages);
            try
            {
                HashSet<string> first = ReadRegisteredImageNames(firstModelDirectory);
                HashSet<string> second = ReadRegisteredImageNames(secondModelDirectory);
                int common = first.Count(name => second.Contains(name));
                int smaller = Math.Min(first.Count, second.Count);
                double ratio = smaller == 0 ? 0 : (double)common / smaller;
                bool enough = first.Count > 0 && second.Count > 0 && common >= requiredCommon && ratio >= minimumSmallerModelRatio;
                string message = enough
                    ? $"registered overlap {common}/{smaller} ({ratio:P0}); accepted"
                    : $"registered overlap {common}; models={first.Count}/{second.Count}; smaller-model ratio={ratio:P0}; required >= {requiredCommon} common images and >= {minimumSmallerModelRatio:P0} of smaller model";
                return new SparseModelOverlapResult(enough, first.Count, second.Count, common, requiredCommon, ratio, message);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException || ex is EndOfStreamException || ex is OverflowException)
            {
                return new SparseModelOverlapResult(false, 0, 0, 0, requiredCommon, 0, "could not inspect registered image names: " + ex.Message);
            }
        }

        private static HashSet<string> ReadRegisteredImageNames(string modelDirectory)
        {
            string path = Path.Combine(modelDirectory, "images.bin");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            if (stream.Length < sizeof(ulong)) throw new InvalidDataException("COLMAP images.bin header is truncated: " + path);
            ulong imageCount = reader.ReadUInt64();
            if (imageCount > 1_000_000) throw new InvalidDataException("COLMAP images.bin image count is unreasonable: " + imageCount);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (ulong i = 0; i < imageCount; i++)
            {
                if (stream.Length - stream.Position < 64) throw new InvalidDataException("COLMAP images.bin image record is truncated: " + path);
                reader.ReadInt32();
                for (int q = 0; q < 7; q++) reader.ReadDouble();
                reader.ReadInt32();
                var nameBytes = new List<byte>();
                byte value;
                do
                {
                    if (stream.Position >= stream.Length) throw new InvalidDataException("COLMAP image name is not null-terminated: " + path);
                    value = reader.ReadByte();
                    if (value != 0) nameBytes.Add(value);
                } while (value != 0);
                string name = Encoding.UTF8.GetString(nameBytes.ToArray()).Replace('\\', '/').Trim();
                if (name.Length == 0) throw new InvalidDataException("COLMAP images.bin contains an empty image name: " + path);
                names.Add(name);
                if (stream.Length - stream.Position < sizeof(ulong)) throw new InvalidDataException("COLMAP images.bin point count is truncated: " + path);
                ulong pointCount = reader.ReadUInt64();
                if (pointCount > (ulong)(stream.Length - stream.Position) / 24UL)
                    throw new InvalidDataException("COLMAP images.bin 2D point table is truncated: " + path);
                stream.Seek(checked((long)pointCount * 24L), SeekOrigin.Current);
            }
            return names;
        }

        private static bool IsCompleteSparseModel(string directory)
        {
            static bool HasMinimumSize(string path, long minimumBytes)
            {
                try { var info = new FileInfo(path); return info.Exists && info.Length >= minimumBytes; }
                catch { return false; }
            }
            return HasMinimumSize(Path.Combine(directory, "cameras.bin"), 16) &&
                HasMinimumSize(Path.Combine(directory, "images.bin"), 32) &&
                HasMinimumSize(Path.Combine(directory, "points3D.bin"), 16);
        }

        private static async Task<Hce600SparseMergeResult> MergeTaskSparseBlocksAsync(string colmap, string taskOutput, string taskName,
            IReadOnlyDictionary<int, string> expectedFingerprints, int blockSize, int blockOverlap,
            CancellationToken token, List<string> report, IProgress<string>? progress)
        {
            string blocksDirectory = Path.Combine(taskOutput, "sparse_blocks");
            if (!Directory.Exists(blocksDirectory)) return new Hce600SparseMergeResult(0, 0, null);
            if (blockSize < 1 || blockOverlap < 1 || blockOverlap >= blockSize)
                throw new ArgumentOutOfRangeException(nameof(blockOverlap), "Sparse merge requires the original positive block size and overlap.");
            // Require at least half the planned block-overlap fraction, bounded to 1%-25%.
            // The absolute three-image floor below remains mandatory for tiny fragments.
            double requiredOverlapRatio = Math.Min(0.25, Math.Max(0.01, 0.5 * blockOverlap / (double)blockSize));
            var models = expectedFingerprints.OrderBy(x => x.Key)
                .Select(expected =>
                {
                    string prefix = $"block_{expected.Key:D4}_{expected.Value[..8]}";
                    return Directory.GetDirectories(blocksDirectory)
                        .Where(d => Path.GetFileName(d).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        .Where(IsCompleteSparseModel)
                        .OrderByDescending(d => Directory.GetLastWriteTimeUtc(d))
                        .FirstOrDefault();
                })
                .Where(d => d != null)
                .Cast<string>()
                .ToList();
            if (models.Count == 0) return new Hce600SparseMergeResult(0, 0, null);

            string merged = Path.Combine(taskOutput, "merged_sparse");
            string working = Path.Combine(taskOutput, "merged_sparse_work_" +
                DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N")[..8]);
            string? current = null;
            int mergedCount = 0, unmergedCount = 0;
            foreach (string model in models)
            {
                token.ThrowIfCancellationRequested();
                if (current is null)
                {
                    CopyDirectory(model, working);
                    current = working;
                    mergedCount = 1;
                    continue;
                }

                var overlap = AssessSparseModelOverlap(current, model, minimumSmallerModelRatio: requiredOverlapRatio);
                if (!overlap.CanMerge)
                {
                    unmergedCount++;
                    string warning = $"  GLOBAL SPARSE SKIP: {Path.GetFileName(model)} оставлен отдельной sparse-моделью; model_merger не запускался: {overlap.Message}.";
                    report.Add(warning);
                    progress?.Report(warning.Trim());
                    continue;
                }
                report.Add($"  GLOBAL SPARSE PREFLIGHT: {Path.GetFileName(model)} — {overlap.Message}.");
                string candidate = Path.Combine(taskOutput, "merged_sparse_candidate_" + Guid.NewGuid().ToString("N"));
                try
                {
                    progress?.Report($"Увязка COLMAP sparse {taskName}: {Path.GetFileName(model)} с предыдущими блоками; {overlap.Message}…");
                    await Run(colmap, new[] { "model_merger", "--input_path1", current, "--input_path2", model,
                        "--output_path", candidate }, taskOutput, token, taskName, mergedCount + unmergedCount + 1, "model_merger", progress);
                    if (!IsCompleteSparseModel(candidate))
                        throw new InvalidDataException("COLMAP model_merger завершился без полной sparse-модели (cameras/images/points3D).");
                    string previous = current + "_previous_" + Guid.NewGuid().ToString("N");
                    Directory.Move(current, previous);
                    Directory.Move(candidate, working);
                    current = working;
                    mergedCount++;
                    report.Add($"  GLOBAL SPARSE: {Path.GetFileName(model)} добавлен; объединённых блоков: {mergedCount}.");
                }
                catch (Exception ex)
                {
                    unmergedCount++;
                    report.Add($"  GLOBAL SPARSE WARNING: {Path.GetFileName(model)} не объединён с текущей моделью (нет достаточного общего набора зарегистрированных кадров или ошибка COLMAP): {ex.Message}");
                    // Keep a partial model_merger candidate as diagnostics/checkpoint; never delete it.
                }
            }

            if (current != null && !string.Equals(Path.GetFullPath(current), Path.GetFullPath(merged), StringComparison.OrdinalIgnoreCase))
            {
                if (Directory.Exists(merged))
                {
                    string previousFinal = Path.Combine(taskOutput, "merged_sparse_previous_" + Guid.NewGuid().ToString("N"));
                    Directory.Move(merged, previousFinal);
                }
                Directory.Move(current, merged);
            }

            report.Add($"  Итог sparse-увязки ImageTask: объединено блоков {mergedCount}; отдельно оставлено {unmergedCount}; каталог: {Path.GetRelativePath(taskOutput, merged)}.");
            SessionBlackBoxLogger.Log("HCE600 / global sparse", "Завершена попытка увязки перекрывающихся COLMAP-блоков внутри ImageTask.",
                new Dictionary<string, string> { ["Task"] = taskName, ["MergedBlocks"] = mergedCount.ToString(CultureInfo.InvariantCulture),
                    ["UnmergedBlocks"] = unmergedCount.ToString(CultureInfo.InvariantCulture), ["Model"] = merged });
            return new Hce600SparseMergeResult(mergedCount, unmergedCount,
                Directory.Exists(merged) ? merged : null);
        }

        private static void CopyDirectory(string source, string destination)
        {
            Directory.CreateDirectory(destination);
            foreach (string file in Directory.EnumerateFiles(source))
                File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
            foreach (string directory in Directory.EnumerateDirectories(source))
                CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }

        private static List<TaskImages> DiscoverTasks(string root)
        {
            var found = new List<TaskImages>();
            var stack = new Stack<string>();
            stack.Push(root);

            while (stack.Count > 0)
            {
                string dir = stack.Pop();
                // Media is a separate source class. Never promote any directory below
                // a Media folder to ImageTask, even if it happens to contain sidecars.
                string relativeDirectory = Path.GetRelativePath(root, dir);
                bool insideMedia = relativeDirectory.Split(
                    new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                    StringSplitOptions.RemoveEmptyEntries)
                    .Any(segment => segment.Equals("Media", StringComparison.OrdinalIgnoreCase));
                if (insideMedia) continue;

                string[] files, dirs;
                try { files = Directory.GetFiles(dir); dirs = Directory.GetDirectories(dir); }
                catch { continue; }

                bool hasTaskSidecar = files.Any(f =>
                {
                    string name = Path.GetFileName(f);
                    return new[] { "posFile.txt", "posFile_NE.txt", "camera.txt", "task_info.txt", "task_info.json" }
                        .Contains(name, StringComparer.OrdinalIgnoreCase);
                });

                string? imagesDirectory = dirs.FirstOrDefault(d =>
                    Path.GetFileName(d).Equals("images", StringComparison.OrdinalIgnoreCase));
                List<string> photos = imagesDirectory != null
                    ? Directory.GetFiles(imagesDirectory).Where(f => Extensions.Contains(Path.GetExtension(f)))
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList()
                    : files.Where(f => Extensions.Contains(Path.GetExtension(f)))
                        .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();

                // A task is the parent directory containing camera/pose/task sidecars.
                // Its images/ child is only a photo container, never a separate task.
                // Media\Picture and other arbitrary leaf folders are deliberately not
                // promoted to ImageTask: they need their own verified pairing metadata.
                if (hasTaskSidecar && photos.Count >= 3)
                {
                    string? poseFile = files.FirstOrDefault(f =>
                        Path.GetFileName(f).Equals("posFile.txt", StringComparison.OrdinalIgnoreCase));
                    if (poseFile != null)
                    {
                        try
                        {
                            var pose = FieldPosFileParser.Parse(File.ReadAllText(poseFile));
                            var order = pose.Records
                                .Where(r => !string.IsNullOrWhiteSpace(r.ImageName))
                                .Select((r, index) => new { Name = Path.GetFileName(r.ImageName!.Trim()), Index = index })
                                .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                                .Where(g => g.Count() == 1)
                                .ToDictionary(g => g.Key, g => g.First().Index, StringComparer.OrdinalIgnoreCase);
                            photos = photos.OrderBy(p => order.TryGetValue(Path.GetFileName(p), out int index) ? index : int.MaxValue)
                                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
                        }
                        catch { /* Preserve every source photo; parser diagnostics are handled by the intake report. */ }
                    }

                    string relative = Path.GetRelativePath(root, dir);
                    string taskName = relative == "." ? Path.GetFileName(root) : relative;
                    // Keep the legacy merge gate closed; coordinate-context IDs are
                    // read separately only by the candidate generator.
                    found.Add(new TaskImages(taskName, dir, photos));
                }

                foreach (string child in dirs)
                {
                    if (imagesDirectory != null && string.Equals(child, imagesDirectory, StringComparison.OrdinalIgnoreCase))
                        continue;
                    try
                    {
                        if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                            stack.Push(child);
                    }
                    catch { }
                }
            }

            return found.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static (string BaseId, string CoordinateShiftId) ReadTaskCoordinateContext(string taskDirectory)
        {
            string baseId = string.Empty;
            string shiftId = string.Empty;
            string jsonPath = Path.Combine(taskDirectory, "task_info.json");
            if (File.Exists(jsonPath))
            {
                try
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(jsonPath));
                    void Visit(JsonElement element)
                    {
                        if (element.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var property in element.EnumerateObject())
                            {
                                string key = new string(property.Name.Where(char.IsLetterOrDigit)
                                    .Select(char.ToLowerInvariant).ToArray());
                                string value = property.Value.ValueKind == JsonValueKind.String
                                    ? property.Value.GetString() ?? string.Empty
                                    : property.Value.ValueKind == JsonValueKind.Number
                                        ? property.Value.ToString() : string.Empty;
                                if (key == "baseid" && string.IsNullOrWhiteSpace(baseId)) baseId = value.Trim();
                                if ((key == "corsshiftid" || key == "coordinateshiftid" || key == "shiftid") &&
                                    string.IsNullOrWhiteSpace(shiftId)) shiftId = value.Trim();
                                Visit(property.Value);
                            }
                        }
                        else if (element.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var child in element.EnumerateArray()) Visit(child);
                        }
                    }
                    Visit(document.RootElement);
                }
                catch { /* Missing/invalid context metadata disables local-coordinate candidate matching. */ }
            }

            string textPath = Path.Combine(taskDirectory, "task_info.txt");
            if (File.Exists(textPath))
            {
                try
                {
                    foreach (string line in File.ReadLines(textPath))
                    {
                        int split = line.IndexOfAny(new[] { '=', ':' });
                        if (split <= 0) continue;
                        string key = new string(line[..split].Where(char.IsLetterOrDigit)
                            .Select(char.ToLowerInvariant).ToArray());
                        string value = line[(split + 1)..].Trim();
                        if (key == "baseid" && string.IsNullOrWhiteSpace(baseId)) baseId = value;
                        if ((key == "corsshiftid" || key == "coordinateshiftid" || key == "shiftid") &&
                            string.IsNullOrWhiteSpace(shiftId)) shiftId = value;
                    }
                }
                catch { }
            }
            return (baseId, shiftId);
        }

        private static async Task WaitForMemoryHeadroomAsync(CancellationToken token, IProgress<string>? progress)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                double availableGb = ComputerPerformanceMonitor.GetAvailableMemoryGb();
                if (double.IsNaN(availableGb) || availableGb >= 3.5) return;
                progress?.Report($"[РЕСУРСЫ] Автопауза между блоками: свободно RAM {availableGb:F1} ГБ; продолжу, когда станет не менее 3,5 ГБ.");
                await Task.Delay(TimeSpan.FromSeconds(15), token);
            }
        }

        private static int CountPlannedBlocks(int imageCount, int blockSize, int overlap)
        {
            int step = blockSize - overlap;
            int count = 0;
            for (int start = 0; start < imageCount; start += step)
            {
                if (Math.Min(blockSize, imageCount - start) < 3) break;
                count++;
                if (start + blockSize >= imageCount) break;
            }
            return count;
        }

        private static int CountMediaImages(string mediaRoot)
        {
            if (!Directory.Exists(mediaRoot)) return 0;
            try
            {
                return Directory.EnumerateFiles(mediaRoot, "*.*", SearchOption.AllDirectories)
                    .Count(f => Extensions.Contains(Path.GetExtension(f)));
            }
            catch { return 0; }
        }

        private static string FormatDuration(TimeSpan value)
        {
            if (value < TimeSpan.Zero) value = TimeSpan.Zero;
            if (value.TotalDays >= 1) return $"{(int)value.TotalDays} д {value.Hours:D2}:{value.Minutes:D2}";
            if (value.TotalHours >= 1) return $"{(int)value.TotalHours} ч {value.Minutes:D2} мин";
            return $"{Math.Max(0, (int)value.TotalMinutes)} мин";
        }

        private static void TryMarkHidden(string directory)
        {
            try { File.SetAttributes(directory, File.GetAttributes(directory) | FileAttributes.Hidden); }
            catch { }
        }

        private static string PromoteBlockResult(string resultsRoot, string taskName, int blockNo, BlockCheckpoint checkpoint)
        {
            string source = checkpoint.DensePlyPath;
            bool georeferenced = Path.GetFileName(source).Contains("georeferenced", StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(source).Contains("ENH_local", StringComparison.OrdinalIgnoreCase);
            string directory = Path.Combine(resultsRoot, SafeName(taskName));
            Directory.CreateDirectory(directory);
            string target = Path.Combine(directory, $"block_{blockNo:D4}_{(georeferenced ? "ENH_local" : "COLMAP_local")}.ply");
            if (!string.Equals(Path.GetFullPath(source), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
            {
                if (!File.Exists(source) && !File.Exists(target))
                    throw new FileNotFoundException("Контрольная точка ссылается на отсутствующее облако.", source);
                if (!File.Exists(target) && File.Exists(source))
                    File.Copy(source, target, overwrite: false);
                // If both exist, keep both. Prefer the checkpoint's source path for this
                // run rather than deleting or silently replacing either saved artifact.
                else if (File.Exists(source) && File.Exists(target))
                    return source;
            }
            return target;
        }

        private static void CleanupCompletedBlockWorkspace(string blockDirectory)
        {
            // Intentionally retain all resumable artifacts. The owner requires sparse,
            // undistorted images, COLMAP database, scene.mvs, scene_dense.mvs/PLY and
            // process logs to survive success, failure, cancellation and later retries.
            // Disk usage can be reclaimed only by a separate explicit user action with
            // a reviewed inventory; automatic block cleanup is forbidden.
        }

        private static void WriteUserFacingSummary(string outputRoot, string resultsRoot, List<string> report, bool stopped)
        {
            var lines = new List<string>
            {
                "EXPERTNORMCAD — РЕЗУЛЬТАТ ПОЛЕВОЙ ФОТОГРАММЕТРИИ",
                "",
                stopped ? "СТАТУС: ОЧЕРЕДЬ ОСТАНОВЛЕНА ПОСЛЕ БЛОКА." : "СТАТУС: ОБРАБОТКА ОЧЕРЕДИ ЗАВЕРШЕНА.",
                "Результаты отдельных блоков находятся в папке: 01_РЕЗУЛЬТАТЫ",
                "",
                "ВАЖНО: PLY может быть облаком отдельного блока, общей dense-моделью ImageTask или объединением ImageTask с одинаковыми BaseId/CorsShiftId. Перекрытия пока могут содержать повторные точки.",
                "ENH_local означает QA-геопривязку E/N/H к posFile_NE.txt; единицы координат и вертикальный датум не назначаются автоматически.",
                "COLMAP_local означает, что привязка к локальным E/N/H не прошла QA; геометрия оставлена в системе реконструкции COLMAP.",
                "DSM — верхняя наблюдаемая поверхность. DTM_GROUND_CANDIDATE — предварительный PMF-кандидат земли, не сертифицированный bare-earth DTM.",
                "Промежуточные каталоги блоков очищаются после контрольной точки; глобальные OpenMVS-сцены и журналы сохраняются для диагностики и текстурных sidecar.",
                "",
                "ФАЙЛЫ РЕЗУЛЬТАТОВ (PLY/ASC/MVS/texture):"
            };
            if (Directory.Exists(resultsRoot))
            {
                foreach (string file in Directory.EnumerateFiles(resultsRoot, "*.*", SearchOption.AllDirectories)
                    .Where(x => new[] { ".ply", ".asc", ".mvs", ".obj", ".mtl", ".jpg", ".png" }.Contains(Path.GetExtension(x), StringComparer.OrdinalIgnoreCase)).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    var info = new FileInfo(file);
                    lines.Add($"- {Path.GetRelativePath(outputRoot, file)} | {info.Length / 1024d / 1024d:F1} MiB");
                }
            }
            lines.Add("");
            lines.Add("Подробный журнал: HCE600_BLOCK_STITCH_REPORT.txt");
            lines.Add("Ограничения и QA каждого блока указаны в подробном журнале и HCE600_GEOREFERENCING_REPORT.csv.");
            File.WriteAllLines(Path.Combine(outputRoot, "00_ПРОЧИТАТЬ_СНАЧАЛА.txt"), lines, new UTF8Encoding(true));
        }

        private sealed record BlockCheckpoint(
            int Version, string Fingerprint, int BlockSize, int Overlap, int MatcherOverlap, int MaxFeatures, int Threads,
            int ImageCount, string DensePlyPath, DateTime CompletedUtc);

        private static string ComputeBlockFingerprint(
            string taskDirectory, IReadOnlyList<string> images, int blockSize, int overlap, int matcherOverlap, int maxFeatures, int threads, bool useSpatialSequenceMatching = false)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            void Append(string value) => hash.AppendData(Encoding.UTF8.GetBytes(value + "\n"));
            Append($"checkpoint-v5|{Hce600PhotoPreFilter.AlgorithmVersion}|{Hce600CameraCalibration.AlgorithmVersion}|{Hce600ColmapPosePriors.AlgorithmVersion}|{Hce600ColmapGeoreference.AlgorithmVersion}|{blockSize}|{overlap}|{matcherOverlap}|{maxFeatures}|{threads}|spatialSequence={useSpatialSequenceMatching}|{images.Count}");
            foreach (string sidecarName in new[] { "camera.txt", "posFile.txt", "posFile_NE.txt", "task_info.txt", "task_info.json" })
            {
                string sidecar = Path.Combine(taskDirectory, sidecarName);
                if (!File.Exists(sidecar)) { Append(sidecarName + "|missing"); continue; }
                var info = new FileInfo(sidecar);
                Append($"{sidecarName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}");
            }
            foreach (string image in images)
            {
                var info = new FileInfo(image);
                Append($"{Path.GetRelativePath(taskDirectory, image)}|{info.Length}|{info.LastWriteTimeUtc.Ticks}");
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }

        private static bool TryLoadBlockCheckpoint(
            string checkpointPath, string blockDirectory, string outputRoot, string fingerprint,
            int blockSize, int overlap, int matcherOverlap, int maxFeatures, int threads, int imageCount, out BlockCheckpoint? checkpoint)
        {
            checkpoint = null;
            try
            {
                if (!File.Exists(checkpointPath)) return false;
                var saved = JsonSerializer.Deserialize<BlockCheckpoint>(File.ReadAllText(checkpointPath));
                if (saved == null || saved.Version != 2 ||
                    !string.Equals(saved.Fingerprint, fingerprint, StringComparison.Ordinal) ||
                    saved.BlockSize != blockSize || saved.Overlap != overlap ||
                    saved.MatcherOverlap != matcherOverlap || saved.MaxFeatures != maxFeatures || saved.Threads != threads || saved.ImageCount != imageCount ||
                    string.IsNullOrWhiteSpace(saved.DensePlyPath))
                    return false;

                string outputPrefix = Path.GetFullPath(outputRoot) + Path.DirectorySeparatorChar;
                string densePath = Path.GetFullPath(saved.DensePlyPath);
                if (!densePath.StartsWith(outputPrefix, StringComparison.OrdinalIgnoreCase)) return false;
                var denseInfo = new FileInfo(densePath);
                if (!denseInfo.Exists || denseInfo.Length < 128) return false;
                checkpoint = saved;
                return true;
            }
            catch { return false; }
        }

        private static void SaveBlockCheckpoint(string checkpointPath, BlockCheckpoint checkpoint)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(checkpointPath)!);
            string temporary = checkpointPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(checkpoint), new UTF8Encoding(false));
            File.Move(temporary, checkpointPath, overwrite: true);
        }

        private static string ResolveOpenMvsBin()
        {
            string configured = AppSettingsManager.Current.OpenMvsBinDirectory ?? "";
            if (Directory.Exists(configured) &&
                File.Exists(Path.Combine(configured, "InterfaceCOLMAP.exe")) &&
                File.Exists(Path.Combine(configured, "DensifyPointCloud.exe")))
                return configured;

            string root = AppDomain.CurrentDomain.BaseDirectory;
            foreach (string folder in new[] { Path.Combine(root, "OpenMVS"), Path.Combine(root, "Tools", "OpenMVS") })
            {
                if (!Directory.Exists(folder)) continue;
                string? interfaceExe = Directory.GetFiles(folder, "InterfaceCOLMAP.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (interfaceExe == null) continue;
                string candidate = Path.GetDirectoryName(interfaceExe)!;
                if (File.Exists(Path.Combine(candidate, "DensifyPointCloud.exe"))) return candidate;
            }
            return "";
        }

        private static string ResolveColmap()
        {
            string configured = AppSettingsManager.Current.PhotogrammetryExePath ?? "";
            if (File.Exists(configured)) return configured;
            string root = AppDomain.CurrentDomain.BaseDirectory;
            foreach (string folder in new[] { Path.Combine(root, "COLMAP"), Path.Combine(root, "Tools", "COLMAP") })
            {
                if (!Directory.Exists(folder)) continue;
                string? bat = Directory.GetFiles(folder, "COLMAP.bat", SearchOption.AllDirectories).FirstOrDefault();
                if (bat != null) return bat;
                string? exe = Directory.GetFiles(folder, "colmap.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (exe != null) return exe;
            }
            return "";
        }

        /// <summary>
        /// Builds the COLMAP mapping command. Current COLMAP releases expose pose-prior
        /// reconstruction as the dedicated pose_prior_mapper command rather than the
        /// legacy Mapper.use_prior_position switch.
        /// </summary>
        public static IReadOnlyList<string> BuildMappingArguments(string databasePath, string imagePath,
            string outputPath, int threads, bool usePosePriors)
        {
            int mapperThreads = Math.Min(8, Math.Max(1, threads));
            return new[]
            {
                usePosePriors ? "pose_prior_mapper" : "mapper",
                "--database_path", databasePath, "--image_path", imagePath,
                "--output_path", outputPath, "--Mapper.num_threads",
                mapperThreads.ToString(CultureInfo.InvariantCulture)
            };
        }

        /// <summary>
        /// Ground-scene pooled mapper profile. Uses COLMAP 4.1.1 pose_prior_mapper
        /// (the supported alias for mapper with prior positions enabled) and local E/N/H
        /// priors already written into this block's disposable database.
        /// </summary>
        public static string ResolvePooledBlockWorkspacePath(string outputRoot, string blockId)
        {
            string parent = Path.Combine(outputRoot, "_PROCESS_QUEUE", "POOLED_BLOCKS");
            string basePath = Path.Combine(parent, blockId);
            if (!Directory.Exists(parent)) return basePath;
            string prefix = blockId + "_RUN_";
            return Directory.EnumerateDirectories(parent, prefix + "*", SearchOption.TopDirectoryOnly)
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase).LastOrDefault() ?? basePath;
        }

        public static string CreatePooledBlockRunWorkspacePath(string currentWorkspace)
        {
            string parent = Path.GetDirectoryName(Path.GetFullPath(currentWorkspace))!;
            string name = Path.GetFileName(currentWorkspace);
            int marker = name.IndexOf("_RUN_", StringComparison.OrdinalIgnoreCase);
            string blockId = marker >= 0 ? name[..marker] : name;
            return Path.Combine(parent, blockId + "_RUN_" +
                DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) + "_" +
                Guid.NewGuid().ToString("N")[..8]);
        }

        public static int MinimumPooledRegisteredImages(int inputImages)
        {
            if (inputImages < 1) throw new ArgumentOutOfRangeException(nameof(inputImages));
            return Math.Max(10, (int)Math.Ceiling(inputImages * 0.20));
        }

        public static bool IsPooledSparseModelUsable(int registeredImages, int inputImages) =>
            inputImages > 0 && registeredImages >= MinimumPooledRegisteredImages(inputImages);

        public static bool ShouldRunPooledOrdinaryMapperFallback(int priorRegisteredImages, int minimumRegisteredImages)
        {
            if (priorRegisteredImages < 0) throw new ArgumentOutOfRangeException(nameof(priorRegisteredImages));
            if (minimumRegisteredImages < 1) throw new ArgumentOutOfRangeException(nameof(minimumRegisteredImages));
            return priorRegisteredImages < minimumRegisteredImages;
        }

        public static bool ShouldPreferPooledOrdinaryMapperFallback(int priorRegisteredImages, int fallbackRegisteredImages)
        {
            if (priorRegisteredImages < 0) throw new ArgumentOutOfRangeException(nameof(priorRegisteredImages));
            if (fallbackRegisteredImages < 0) throw new ArgumentOutOfRangeException(nameof(fallbackRegisteredImages));
            return fallbackRegisteredImages > priorRegisteredImages;
        }

        public static IReadOnlyList<string> BuildPooledPosePriorMappingArguments(
            string databasePath, string imagePath, string outputPath, int threads, bool usePosePriors = true,
            Hce600CaptureProfile captureProfile = Hce600CaptureProfile.GroundHce600)
        {
            if (string.IsNullOrWhiteSpace(databasePath) || string.IsNullOrWhiteSpace(imagePath) ||
                string.IsNullOrWhiteSpace(outputPath))
                throw new ArgumentException("Pooled mapper paths are required.");
            if (threads < 1 || threads > 8) throw new ArgumentOutOfRangeException(nameof(threads));
            // Ground HCE600 reconstruction is solved in a free relative coordinate
            // frame first. RTK coordinates are applied afterwards by model_aligner;
            // inserting metric position priors before the initial baseline is known
            // makes the first bundle adjustment numerically ill-conditioned.
            if (captureProfile == Hce600CaptureProfile.GroundHce600)
            {
                return new List<string>
                {
                    "mapper",
                    "--database_path", databasePath,
                    "--image_path", imagePath,
                    "--output_path", outputPath,
                    "--Mapper.num_threads", Math.Min(8, threads).ToString(CultureInfo.InvariantCulture),
                    "--Mapper.init_min_num_inliers", "30",
                    "--Mapper.abs_pose_min_num_inliers", "12",
                    "--Mapper.abs_pose_min_inlier_ratio", "0.15",
                    "--Mapper.multiple_models", "0",
                    "--Mapper.ba_refine_focal_length", "0",
                    "--Mapper.ba_refine_extra_params", "0",
                    "--Mapper.init_min_tri_angle", "4.0",
                    "--Mapper.tri_min_angle", "1.5",
                    "--Mapper.abs_pose_max_error", "24.0"
                };
            }

            var args = new List<string>
            {
                usePosePriors ? "pose_prior_mapper" : "mapper",
                "--database_path", databasePath,
                "--image_path", imagePath,
                "--output_path", outputPath,
                "--Mapper.num_threads", Math.Min(8, threads).ToString(CultureInfo.InvariantCulture),
                "--Mapper.init_min_num_inliers", "30",
                "--Mapper.abs_pose_min_num_inliers", "12",
                "--Mapper.abs_pose_min_inlier_ratio", "0.15",
                "--Mapper.multiple_models", "0",
                "--Mapper.abs_pose_max_error", "12.0",
                "--Mapper.init_min_tri_angle", "5.0",
                "--Mapper.filter_max_reproj_error", "4.0"
            };
            if (usePosePriors)
                args.AddRange(new[] { "--overwrite_priors_covariance", "1",
                    "--prior_position_std_x", "1.0", "--prior_position_std_y", "1.0",
                    "--prior_position_std_z", "1.0" });
            return args;
        }

        public static IReadOnlyList<string> BuildPooledModelAlignerArguments(
            string inputPath, string outputPath, string referenceImagesPath, string transformPath)
        {
            if (string.IsNullOrWhiteSpace(inputPath) || string.IsNullOrWhiteSpace(outputPath) ||
                string.IsNullOrWhiteSpace(referenceImagesPath) || string.IsNullOrWhiteSpace(transformPath))
                throw new ArgumentException("Pooled model_aligner paths are required.");
            return new[]
            {
                "model_aligner",
                "--input_path", inputPath,
                "--output_path", outputPath,
                "--ref_images_path", referenceImagesPath,
                "--ref_is_gps", "0",
                "--alignment_type", "custom",
                "--alignment_max_error", "1.0",
                "--min_common_images", "6",
                "--transform_path", transformPath
            };
        }

        public static IReadOnlyList<string> BuildMediaFeatureExtractionArguments(string databasePath,
            string imagePath, string imageListPath, string maskPath, int threads, int maxFeatures)
        {
            if (string.IsNullOrWhiteSpace(databasePath) || string.IsNullOrWhiteSpace(imagePath) ||
                string.IsNullOrWhiteSpace(imageListPath) || string.IsNullOrWhiteSpace(maskPath))
                throw new ArgumentException("Media feature extraction paths must be non-empty.");
            if (threads < 1 || maxFeatures < 500) throw new ArgumentOutOfRangeException(nameof(threads));
            return new[]
            {
                "feature_extractor", "--database_path", databasePath,
                "--image_path", imagePath, "--image_list_path", imageListPath,
                "--ImageReader.mask_path", maskPath,
                "--FeatureExtraction.use_gpu", "0",
                "--FeatureExtraction.num_threads", Math.Max(1, threads).ToString(CultureInfo.InvariantCulture),
                "--FeatureExtraction.max_image_size", "2400",
                "--SiftExtraction.max_num_features", maxFeatures.ToString(CultureInfo.InvariantCulture)
            };
        }

    // WPF exposes EXIF GPS RATIONAL[3] entries as packed UInt64 values:
    // denominator in the high 32 bits and numerator in the low 32 bits.
    // Treating those packed values as ordinary doubles produces coordinates
    // millions of degrees outside the valid range.
    public static bool TryParseMediaGps(string raw, string reference, bool longitude, out double value)
    {
        value = double.NaN;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var tokens = raw.Split(new[] { '/', ',', ';', ' ', '\t' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        double degrees;
        if (tokens.Length == 3 && tokens.All(token =>
                ulong.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong packed) &&
                packed > uint.MaxValue))
        {
            var components = new double[3];
            for (int i = 0; i < tokens.Length; i++)
            {
                ulong packed = ulong.Parse(tokens[i], NumberStyles.Integer, CultureInfo.InvariantCulture);
                uint denominator = (uint)(packed >> 32);
                uint numerator = (uint)(packed & uint.MaxValue);
                if (denominator == 0) return false;
                components[i] = numerator / (double)denominator;
            }
            degrees = Math.Abs(components[0]) + components[1] / 60.0 + components[2] / 3600.0;
        }
        else
        {
            var numbers = new List<double>();
            foreach (string token in tokens)
            {
                if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) &&
                    double.IsFinite(n)) numbers.Add(n);
            }
            if (numbers.Count == 0) return false;
            if (numbers.Count >= 6)
            {
                double d = numbers[1] == 0 ? double.NaN : numbers[0] / numbers[1];
                double m = numbers[3] == 0 ? double.NaN : numbers[2] / numbers[3];
                double sec = numbers[5] == 0 ? double.NaN : numbers[4] / numbers[5];
                degrees = d + m / 60.0 + sec / 3600.0;
            }
            else if (numbers.Count >= 3)
                degrees = Math.Abs(numbers[0]) + numbers[1] / 60.0 + numbers[2] / 3600.0;
            else if (numbers.Count == 2)
                degrees = Math.Abs(numbers[0]) + numbers[1] / 60.0;
            else degrees = numbers[0];
        }

        string hemisphere = (reference ?? "").Trim().ToUpperInvariant();
        if (hemisphere is "S" or "W") degrees = -Math.Abs(degrees);
        else if (hemisphere is "N" or "E") degrees = Math.Abs(degrees);
        double limit = longitude ? 180 : 90;
        if (!double.IsFinite(degrees) || Math.Abs(degrees) > limit) return false;
        value = degrees;
        return true;
    }

    private static List<Hce600TaskPairCandidateBuilder.ImagePosition> BuildTaskGraphPositions(
        TaskImages task, string poseIndexCsv, string localIndexCsv)
    {
        var result = new List<Hce600TaskPairCandidateBuilder.ImagePosition>();
        var poseByName = new Dictionary<string, List<(double? Latitude, double? Longitude)>>(StringComparer.OrdinalIgnoreCase);
        var localByName = new Dictionary<string, List<(double? Easting, double? Northing)>>(StringComparer.OrdinalIgnoreCase);

        static double? ReadNumber(FieldDelimitedTableRow row, string field)
        {
            if (!row.Fields.TryGetValue(field, out string? raw) ||
                !double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
                !double.IsFinite(value)) return null;
            return value;
        }

        if (!string.IsNullOrWhiteSpace(poseIndexCsv) && File.Exists(poseIndexCsv))
        {
            try
            {
                var parsed = FieldDelimitedTableParser.Parse(File.ReadAllText(poseIndexCsv));
                foreach (var row in parsed.Rows)
                {
                    if (!row.Fields.TryGetValue("ImageName", out string? imageName) ||
                        string.IsNullOrWhiteSpace(imageName)) continue;
                    string key = Path.GetFileName(imageName.Trim());
                    if (!poseByName.TryGetValue(key, out var list))
                        poseByName[key] = list = new List<(double?, double?)>();
                    list.Add((ReadNumber(row, "Latitude_deg_WGS84"),
                        ReadNumber(row, "Longitude_deg_WGS84")));
                }
            }
            catch { /* Index generation already reports parser errors; this task remains partially indexed. */ }
        }

        if (!string.IsNullOrWhiteSpace(localIndexCsv) && File.Exists(localIndexCsv))
        {
            try
            {
                var parsed = FieldDelimitedTableParser.Parse(File.ReadAllText(localIndexCsv));
                foreach (var row in parsed.Rows)
                {
                    if (!row.Fields.TryGetValue("ImageName", out string? imageName) ||
                        string.IsNullOrWhiteSpace(imageName)) continue;
                    string key = Path.GetFileName(imageName.Trim());
                    if (!localByName.TryGetValue(key, out var list))
                        localByName[key] = list = new List<(double?, double?)>();
                    list.Add((ReadNumber(row, "Easting_local_source"),
                        ReadNumber(row, "Northing_local_source")));
                }
            }
            catch { /* Keep the per-task index QA and continue with other tasks. */ }
        }

        // Read coordinate-context IDs for candidate filtering only. Do not populate
        // TaskImages.BaseId/CoordinateShiftId here: the legacy cross-task cloud merge
        // must not be activated by metadata discovery before graph QA.
        var coordinateContext = ReadTaskCoordinateContext(task.Directory);
        foreach (string image in task.Images.Where(File.Exists))
        {
            string name = Path.GetFileName(image);
            var pose = poseByName.TryGetValue(name, out var poses) && poses.Count == 1
                ? poses[0] : (Latitude: (double?)null, Longitude: (double?)null);
            var local = localByName.TryGetValue(name, out var locals) && locals.Count == 1
                ? locals[0] : (Easting: (double?)null, Northing: (double?)null);
            result.Add(new Hce600TaskPairCandidateBuilder.ImagePosition(
                task.Name, Path.GetRelativePath(task.Directory, image),
                pose.Latitude, pose.Longitude, local.Easting, local.Northing,
                coordinateContext.BaseId, coordinateContext.CoordinateShiftId));
        }
        return result;
    }

    private static void WriteInterTaskCandidateReport(string directory,
        Hce600TaskPairCandidateBuilder.Result result, IReadOnlyList<TaskImages> tasks)
    {
        Directory.CreateDirectory(directory);
        string csvPath = Path.Combine(directory, "HCE600_INTER_TASK_CANDIDATE_PAIRS.csv");
        var csv = new StringBuilder();
        csv.AppendLine("TaskA,ImageA,TaskB,ImageB,Wgs84Distance_m,LocalDistance_m,EvidenceSource");
        foreach (var pair in result.Pairs)
            csv.AppendLine(string.Join(",", new[]
            {
                Csv(pair.TaskA), Csv(pair.ImageA), Csv(pair.TaskB), Csv(pair.ImageB),
                pair.Wgs84DistanceMeters?.ToString("R", CultureInfo.InvariantCulture) ?? "",
                pair.LocalDistanceMeters?.ToString("R", CultureInfo.InvariantCulture) ?? "",
                Csv(pair.EvidenceSource)
            }));
        File.WriteAllText(csvPath, csv.ToString(), new UTF8Encoding(true));
        var json = new
        {
            status = "CANDIDATES_ONLY_NOT_GEOMETRICALLY_VERIFIED",
            generatedUtc = DateTime.UtcNow,
            expectedImageTaskCount = 26,
            discoveredImageTaskCount = tasks.Count,
            imageTaskCountStatus = tasks.Count == 26 ? "EXPECTED_COUNT_MATCH" : "COUNT_MISMATCH",
            imageTasks = tasks.Select(t => new { task = t.Name, imagesAfterPreFilter = t.Images.Count, baseId = t.BaseId, coordinateShiftId = t.CoordinateShiftId }).ToArray(),
            result.InputImages, result.ImagesWithWgs84,
            result.ImagesWithComparableLocalCoordinates, result.ImagesWithoutSpatialPosition,
            result.CrossTaskCandidatesBeforeLimit,
            candidatePairsAfterPerImageLimit = result.Pairs.Count,
            wgs84IsCandidateEvidenceOnly = true,
            localCoordinatesComparedOnlyWithinMatchingBaseAndShiftIds = true,
            acceptedTaskEdges = 0,
            sourceImagesModified = false
        };
        File.WriteAllText(Path.Combine(directory, "HCE600_INTER_TASK_CANDIDATE_SUMMARY.json"),
            JsonSerializer.Serialize(json, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
    }

        private static async Task<string> ExtractMediaFeaturesAsync(string colmap, string mediaRoot,
            Hce600MediaAudit.Result audit, string auditDirectory, string workspace,
            int maxFeatures, int threads, CancellationToken token, IProgress<string>? progress)
        {
            if (!Directory.Exists(mediaRoot) || audit.Items.Count == 0)
                return "0 кадров; каталог Media пуст или отсутствует.";
            string maskRoot = Path.Combine(auditDirectory, "MASKS");
            var eligible = audit.Items
                .Where(item => !string.IsNullOrWhiteSpace(item.MaskRelativePath) &&
                    File.Exists(Path.Combine(auditDirectory, item.MaskRelativePath)))
                .Select(item => item.RelativePath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
            if (eligible.Length == 0)
                return "0 кадров; нет успешно декодированных изображений с готовыми масками.";
            Directory.CreateDirectory(workspace);
            string imageListPath = Path.Combine(workspace, "media-image-list.txt");
            string databasePath = Path.Combine(workspace, "media-features.db");
            File.WriteAllLines(imageListPath, eligible, new UTF8Encoding(false));
            var args = BuildMediaFeatureExtractionArguments(databasePath, mediaRoot,
                imageListPath, maskRoot, threads, maxFeatures);
            progress?.Report($"Media: COLMAP feature_extractor с масками для {eligible.Length:N0} кадров; без mapper и без включения в сцену.");
            await Run(colmap, args, workspace, token, "Media", 0, "media_feature_extractor_masked", progress);
            return $"извлечены признаки для {eligible.Length:N0} кадров с масками; DB={databasePath}; Media остаются вне реконструкции.";
        }

        private static async Task Run(string executable, IEnumerable<string> args, string cwd, CancellationToken token,
            string taskName, int blockNo, string stage, IProgress<string>? progress = null)
        {
            bool batch = executable.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
            var psi = new ProcessStartInfo { FileName = batch ? (Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe") : executable,
                WorkingDirectory = cwd, UseShellExecute = false, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            if (batch) { psi.ArgumentList.Add("/d"); psi.ArgumentList.Add("/c"); psi.ArgumentList.Add(executable); }
            string[] arguments = args.ToArray();
            foreach (string arg in arguments) psi.ArgumentList.Add(arg);
            string executableName = Path.GetFileName(executable);
            bool isOpenMvs = executableName.Equals("DensifyPointCloud.exe", StringComparison.OrdinalIgnoreCase) ||
                executableName.Equals("ReconstructMesh.exe", StringComparison.OrdinalIgnoreCase) ||
                executableName.Equals("TextureMesh.exe", StringComparison.OrdinalIgnoreCase) ||
                executableName.Equals("RefineMesh.exe", StringComparison.OrdinalIgnoreCase);
            string engineName = isOpenMvs ? "OpenMVS" : "COLMAP";
            string logDirectory = Path.Combine(cwd, "logs", engineName);
            Directory.CreateDirectory(logDirectory);
            string logPath = Path.Combine(logDirectory, stage + ".log");
            string context = $"pipeline=HCE600; task={taskName}; block={blockNo:D4}; stage={stage}";
            string? activityFile = isOpenMvs
                ? (arguments.Length > 0 && Path.IsPathRooted(arguments[0])
                    ? Path.GetDirectoryName(arguments[0]) : cwd)
                : null;
            if (!isOpenMvs)
            {
                for (int i = 0; i + 1 < arguments.Length; i++)
                    if (arguments[i] is "--database_path" or "--output_path" or "--output_dir")
                    {
                        activityFile = Path.IsPathRooted(arguments[i + 1]) ? arguments[i + 1] : Path.GetFullPath(Path.Combine(cwd, arguments[i + 1]));
                        break;
                    }
            }
            TimeSpan? stageTimeout = stage.Contains("matches_importer", StringComparison.OrdinalIgnoreCase)
                ? PhotogrammetryWatchdogPolicy.MatchesImporterTimeout
                : PhotogrammetryWatchdogPolicy.DefaultStageTimeout;
            await PhotogrammetryProcessDiagnostics.RunAsync(psi, engineName, stage, logPath, context, token,
                message => progress?.Report($"Блок {blockNo}: {message}"), activityFile, stageTimeout).ConfigureAwait(false);
        }
        private static string Csv(string? value) => "\"" + (value ?? string.Empty).Replace("\"", "\"\"") + "\"";
        private static string SafeName(string name) { foreach (char ch in Path.GetInvalidFileNameChars()) name = name.Replace(ch, '_'); return string.IsNullOrWhiteSpace(name) ? "task" : name; }
        private sealed record TaskImages(string Name, string Directory, List<string> Images, string BaseId = "", string CoordinateShiftId = "");
    }
}