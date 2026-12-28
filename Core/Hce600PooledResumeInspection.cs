using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace ExpertNormCAD.Core;

/// <summary>
/// Read-only inventory of pooled block workspaces. It never writes queue state or
/// photogrammetry artifacts; execution is delegated to the explicit pooled resume path.
/// </summary>
public static class Hce600PooledResumeInspection
{
    public sealed record Result(
        Hce600PooledManifestStore.Snapshot Manifest,
        Hce600QueueState Queue,
        int ColmapReady,
        int OpenMvsReady,
        int DenseReady,
        int GeoreferenceReady);

    public static Result Inspect(string outputRoot, Action<string>? progress = null)
    {
        if (string.IsNullOrWhiteSpace(outputRoot))
            throw new ArgumentException("Pooled output root is required.", nameof(outputRoot));

        string root = Path.GetFullPath(outputRoot);
        string manifestPath = Hce600PooledManifestStore.GetPath(root);
        if (!File.Exists(manifestPath))
            throw new FileNotFoundException(
                "Pooled queue manifest is missing; read-only inspection cannot reconstruct a plan safely.",
                manifestPath);

        progress?.Invoke("Читаю pooled-queue-state.v2.json (только чтение)…");
        var manifest = Hce600PooledManifestStore.Load(root);
        var queue = new Hce600QueueState();
        int colmapReady = 0, openMvsReady = 0, denseReady = 0, georefReady = 0;
        int blockNumber = 0;

        foreach (var block in manifest.Blocks)
        {
            blockNumber++;
            string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(block.Key)))[..16];
            // Resume workspaces may be versioned as <blockId>_RUN_<timestamp>; use the same
            // resolver as the execution engine so inspection sees the latest preserved run.
            string workspace = Hce600BlockStitchEngine.ResolvePooledBlockWorkspacePath(root, id);
            string database = Path.Combine(workspace, "database.db");
            string sparse = Path.Combine(workspace, "sparse");
            string sparseTxt = Path.Combine(workspace, "sparse_txt", "images.txt");
            string alignedFull = Path.Combine(workspace, "sparse_aligned_full");
            string filteredSparse = Path.Combine(workspace, "sparse_openmvs_filtered");
            string denseImages = Path.Combine(workspace, "colmap_dense", "images");
            string scene = Path.Combine(workspace, "openmvs", "scene.mvs");
            string densePly = Path.Combine(workspace, "openmvs", "scene_dense.ply");
            string localScene = Path.Combine(workspace, "openmvs_local", "scene.mvs");
            string localDensePly = Path.Combine(workspace, "openmvs_local", "scene_dense.ply");
            string resultsRoot = Path.Combine(root, "01_РЕЗУЛЬТАТЫ", "POOLED");
            string anchorCandidatePly = Path.Combine(resultsRoot, "ANCHOR_CANDIDATE",
                "block_" + blockNumber.ToString("D4", System.Globalization.CultureInfo.InvariantCulture) + "_ANCHOR_CANDIDATE.ply");
            string overviewCandidatePly = Path.Combine(resultsRoot, "OVERVIEW",
                "block_" + blockNumber.ToString("D4", System.Globalization.CultureInfo.InvariantCulture) + "_OVERVIEW_ONLY_ТОЛЬКО_ДЛЯ_ОБЗОРНОСТИ.ply");
            var georef = Hce600GeoreferencedBlockCatalog.Inspect(workspace, block.Key);

            bool hasDatabase = File.Exists(database) && new FileInfo(database).Length > 0;
            bool hasSparse = Directory.Exists(sparse) && Directory.GetDirectories(sparse).Any(d =>
                File.Exists(Path.Combine(d, "images.bin")) &&
                File.Exists(Path.Combine(d, "cameras.bin")) &&
                File.Exists(Path.Combine(d, "points3D.bin")));
            bool hasMapperModel = HasSparseModel(Path.Combine(workspace, "sparse_mapper", "0"));
            bool hasAlignedFull = HasSparseModel(alignedFull);
            bool hasFilteredSparse = HasSparseModel(filteredSparse);
            bool hasSparseText = File.Exists(sparseTxt) && new FileInfo(sparseTxt).Length > 0;
            bool hasColmapDense = Directory.Exists(denseImages) && Directory.EnumerateFiles(denseImages).Any();
            bool hasScene = (File.Exists(scene) && new FileInfo(scene).Length > 0) ||
                (File.Exists(localScene) && new FileInfo(localScene).Length > 0);
            bool hasOpenMvsDense = File.Exists(densePly) && new FileInfo(densePly).Length >= 128;
            bool hasLocalDense = File.Exists(localDensePly) && new FileInfo(localDensePly).Length >= 128;
            bool hasAnchorCandidate = IsMatchingPooledResultPly(anchorCandidatePly, block.Key);
            bool hasOverviewCandidate = IsMatchingPooledResultPly(overviewCandidatePly, block.Key);
            bool hasDense = hasOpenMvsDense || hasLocalDense || hasAnchorCandidate || hasOverviewCandidate;
            bool canGeoreferenceExistingDense = !georef.IsReady && hasDense && hasDatabase && hasMapperModel;
            string denseSource = hasOpenMvsDense ? densePly : hasLocalDense ? localDensePly :
                hasAnchorCandidate ? anchorCandidatePly : hasOverviewCandidate ? overviewCandidatePly : "нет";

            if (hasDatabase || hasSparse || hasMapperModel || hasAlignedFull || hasFilteredSparse || hasSparseText || hasColmapDense) colmapReady++;
            if (hasScene) openMvsReady++;
            if (hasDense) denseReady++;
            if (georef.IsReady) georefReady++;

            string detail = $"COLMAP DB={(hasDatabase ? "да" : "нет")}; sparse={(hasSparse || hasSparseText ? "да" : "нет")}; undistorted images={(hasColmapDense ? "да" : "нет")}; OpenMVS scene={(hasScene ? "да" : "нет")}; dense PLY={(hasDense ? "да" : "нет")}; georeference QA={(georef.IsReady ? "PASS" : "нет")}. ";
            manifest.States.TryGetValue(block.Key, out var savedState);
            bool needsReview = string.Equals(savedState?.Status, "NEEDS_REVIEW", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(savedState?.Status, "FAILED", StringComparison.OrdinalIgnoreCase);
            int totalFrames = block.Primary.Count + block.Context.Count;
            string savedStatus = savedState?.Status ?? "PENDING";
            string displayStatus = string.Equals(savedStatus, "RUNNING", StringComparison.OrdinalIgnoreCase) ? "[В работе]"
                : totalFrames < 6 ? "[Пропущен <6 кадров]"
                : savedStatus.StartsWith("SKIPPED", StringComparison.OrdinalIgnoreCase) ? "[Пропущен]"
                : needsReview ? "[Ошибка]"
                : georef.IsReady || string.Equals(savedStatus, "COMPLETED", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(savedStatus, "OVERVIEW", StringComparison.OrdinalIgnoreCase) ? "[Готово]"
                : "[Ожидает]";
            // Keep the execution guard disposition separate from the human-readable queue status.
            // NEEDS_REVIEW with an existing dense product must remain eligible for georeference recovery.
            string resumeLabel = georef.IsReady ? "[ГОТОВ]" : canGeoreferenceExistingDense ? "[ДОПРИВЯЗКА]" :
                needsReview ? "[ТРЕБУЕТ ПРОВЕРКИ]" : "[ПРОДОЛЖИТЬ]";
            string sparseOutput = hasFilteredSparse ? filteredSparse : hasAlignedFull ? alignedFull :
                hasSparse ? sparse : hasSparseText ? sparseTxt : "нет";
            string outputs = $"database.db={(hasDatabase ? database : "нет")}; sparse={sparseOutput}; " +
                $"sparse_aligned_full={(hasAlignedFull ? alignedFull : "нет")}; sparse_openmvs_filtered={(hasFilteredSparse ? filteredSparse : "нет")}; " +
                $"undistorted={(hasColmapDense ? denseImages : "нет")}; scene.mvs={(hasScene ? scene : "нет")}; " +
                $"dense.ply={denseSource}; georef QA={(georef.IsReady ? "PASS" : "нет")}";
            string planner = $"Ярус H={block.HeightLayer}; yaw sector={block.YawSector}; cell E/N={block.CellE}/{block.CellN}; " +
                $"CoordinateContext={block.CoordinateContext}; bridge/context-only={(block.IsBridge ? "да" : "нет")}.";
            string status = displayStatus + " " + detail + outputs + (georef.IsReady ? $" Вершин: {georef.VertexCount:N0}." : " " + georef.Reason);
            if (hasDense && !georef.IsReady)
                status += " ГОТОВЫЙ PLY ДОСТУПЕН ДЛЯ ДОПРИВЯЗКИ: " + denseSource + "; допускается RANSAC Sim3 без повторного COLMAP/OpenMVS.";
            var item = new Hce600QueueBlockState
            {
                Key = block.Key,
                TaskName = "POOLED",
                BlockName = block.Key,
                Selected = false,
                Fingerprint = savedState?.Fingerprint ?? string.Empty,
                Error = string.IsNullOrWhiteSpace(savedState?.Error) ? null : savedState.Error,
                PrimaryFrameCount = block.Primary.Count,
                ContextFrameCount = block.Context.Count,
                BlockType = block.IsBridge ? "Связующий / только контекст" : "Основной блок",
                WorkspacePath = workspace,
                OutputSummary = outputs,
                PlannerParameters = planner,
                DisplayStatus = displayStatus,
                PrimaryFrameKeys = string.Join(Environment.NewLine, block.Primary),
                ContextFrameKeys = string.Join(Environment.NewLine, block.Context),
                ImagePaths = block.Primary.Concat(block.Context).ToList(),
                ResumeGuardLabel = resumeLabel,
                CanGeoreferenceExistingDense = canGeoreferenceExistingDense,
                ResumeGuardReason = status + Environment.NewLine + planner + Environment.NewLine +
                    "Workspace: " + workspace + Environment.NewLine +
                    "Выходы: " + outputs + Environment.NewLine +
                    "Сохранённый статус: " + savedStatus + Environment.NewLine +
                    (string.IsNullOrWhiteSpace(savedState?.Error) ? string.Empty : "Ошибка: " + savedState.Error)
            };
            queue.Blocks.Add(item);
            progress?.Invoke($"Pooled read-only: {block.Key}: {status}");
        }

        return new Result(manifest, queue, colmapReady, openMvsReady, denseReady, georefReady);
    }

    private static bool IsMatchingPooledResultPly(string path, string expectedBlockKey)
    {
        if (!File.Exists(path) || new FileInfo(path).Length < 128) return false;
        string metadataPath = Path.ChangeExtension(path, ".json");
        if (!File.Exists(metadataPath)) return false;
        try
        {
            using var metadata = System.Text.Json.JsonDocument.Parse(File.ReadAllText(metadataPath));
            return metadata.RootElement.TryGetProperty("blockKey", out var key) &&
                string.Equals(key.GetString(), expectedBlockKey, StringComparison.OrdinalIgnoreCase) &&
                metadata.RootElement.TryGetProperty("coordinateStatus", out var coordinateStatus) &&
                string.Equals(coordinateStatus.GetString(), "COLMAP_LOCAL_UNREGISTERED", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException || ex is System.Text.Json.JsonException) { return false; }
    }


    private static bool HasSparseModel(string path) =>
        Directory.Exists(path) &&
        File.Exists(Path.Combine(path, "images.bin")) &&
        File.Exists(Path.Combine(path, "cameras.bin")) &&
        File.Exists(Path.Combine(path, "points3D.bin"));
}
