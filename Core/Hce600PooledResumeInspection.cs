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
        string blocksRoot = Path.Combine(root, "_PROCESS_QUEUE", "POOLED_BLOCKS");
        var queue = new Hce600QueueState();
        int colmapReady = 0, openMvsReady = 0, denseReady = 0, georefReady = 0;

        foreach (var block in manifest.Blocks)
        {
            string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(block.Key)))[..16];
            string workspace = Path.Combine(blocksRoot, id);
            string database = Path.Combine(workspace, "database.db");
            string sparse = Path.Combine(workspace, "sparse");
            string sparseTxt = Path.Combine(workspace, "sparse_txt", "images.txt");
            string denseImages = Path.Combine(workspace, "colmap_dense", "images");
            string scene = Path.Combine(workspace, "openmvs", "scene.mvs");
            string densePly = Path.Combine(workspace, "openmvs", "scene_dense.ply");
            var georef = Hce600GeoreferencedBlockCatalog.Inspect(workspace, block.Key);

            bool hasDatabase = File.Exists(database) && new FileInfo(database).Length > 0;
            bool hasSparse = Directory.Exists(sparse) && Directory.GetDirectories(sparse).Any(d =>
                File.Exists(Path.Combine(d, "images.bin")) &&
                File.Exists(Path.Combine(d, "cameras.bin")) &&
                File.Exists(Path.Combine(d, "points3D.bin")));
            bool hasSparseText = File.Exists(sparseTxt) && new FileInfo(sparseTxt).Length > 0;
            bool hasColmapDense = Directory.Exists(denseImages) && Directory.EnumerateFiles(denseImages).Any();
            bool hasScene = File.Exists(scene) && new FileInfo(scene).Length > 0;
            bool hasDense = File.Exists(densePly) && new FileInfo(densePly).Length >= 128;

            if (hasDatabase || hasSparse || hasSparseText || hasColmapDense) colmapReady++;
            if (hasScene) openMvsReady++;
            if (hasDense) denseReady++;
            if (georef.IsReady) georefReady++;

            string detail = $"COLMAP DB={(hasDatabase ? "да" : "нет")}; sparse={(hasSparse || hasSparseText ? "да" : "нет")}; undistorted images={(hasColmapDense ? "да" : "нет")}; OpenMVS scene={(hasScene ? "да" : "нет")}; dense PLY={(hasDense ? "да" : "нет")}; georeference QA={(georef.IsReady ? "PASS" : "нет")}. ";
            string status = georef.IsReady
                ? "[ГОТОВ] " + detail + $"Вершин: {georef.VertexCount:N0}."
                : hasDense ? "[DENSE ГОТОВ — ДОПРИВЯЗКА] " + detail + georef.Reason
                : hasScene ? "[OPENMVS SCENE ГОТОВА] " + detail
                : hasColmapDense ? "[COLMAP DENSE ГОТОВ] " + detail
                : hasSparse || hasSparseText ? "[COLMAP SPARSE ГОТОВ] " + detail
                : hasDatabase ? "[COLMAP DB ГОТОВА] " + detail
                : "[ОЖИДАЕТ] " + detail;

            manifest.States.TryGetValue(block.Key, out var savedState);
            bool needsReview = string.Equals(savedState?.Status, "NEEDS_REVIEW", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(savedState?.Status, "FAILED", StringComparison.OrdinalIgnoreCase);
            var item = new Hce600QueueBlockState
            {
                Key = block.Key,
                TaskName = "POOLED",
                BlockName = block.Key,
                Selected = false,
                Fingerprint = savedState?.Fingerprint ?? string.Empty,
                Error = string.IsNullOrWhiteSpace(savedState?.Error) ? null : savedState.Error,
                ResumeGuardLabel = georef.IsReady ? "[ГОТОВ]" : hasDense || needsReview ? "[ДОПРИВЯЗКА]" : "[ПРОДОЛЖИТЬ]",
                ResumeGuardReason = needsReview
                    ? status + " Saved pooled state=" + savedState!.Status + ". " + (savedState.Error ?? string.Empty)
                    : status
            };
            queue.Blocks.Add(item);
            progress?.Invoke($"Pooled read-only: {block.Key}: {status}");
        }

        return new Result(manifest, queue, colmapReady, openMvsReady, denseReady, georefReady);
    }
}
