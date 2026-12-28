using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace ExpertNormCAD.Core;

/// <summary>
/// Resolves the best preserved, unregistered local-coordinate PLY for pooled C# Sim3.
/// Source priority is intentionally stable: standard OpenMVS, local OpenMVS, preserved
/// pooled candidates / ready-catalog copies, then the COLMAP sparse fallback.
/// </summary>
public static class Hce600PooledInputPlyResolver
{
    public static string? Resolve(string blockWorkspace, string processingOutputRoot,
        int blockNumber, string blockKey)
    {
        if (string.IsNullOrWhiteSpace(blockWorkspace))
            throw new ArgumentException("Block workspace is required.", nameof(blockWorkspace));
        if (string.IsNullOrWhiteSpace(processingOutputRoot))
            throw new ArgumentException("Processing output root is required.", nameof(processingOutputRoot));
        if (blockNumber < 1) throw new ArgumentOutOfRangeException(nameof(blockNumber));
        if (string.IsNullOrWhiteSpace(blockKey))
            throw new ArgumentException("Block key is required.", nameof(blockKey));

        string workspace = Path.GetFullPath(blockWorkspace);
        string outputRoot = Path.GetFullPath(processingOutputRoot);
        string resultsRoot = Path.Combine(outputRoot, "01_РЕЗУЛЬТАТЫ", "POOLED");
        string objectRoot = Hce600ReadyPlyCatalog.ResolveObjectResultsRoot(outputRoot);
        string readyRoot = Hce600ReadyPlyCatalog.GetDirectory(objectRoot);
        string suffix = blockNumber.ToString("D4", System.Globalization.CultureInfo.InvariantCulture);

        string[] orderedCandidates =
        {
            Path.Combine(workspace, "openmvs", "scene_dense.ply"),
            Path.Combine(workspace, "openmvs_local", "scene_dense.ply"),
            Path.Combine(resultsRoot, "ANCHOR_CANDIDATE", "block_" + suffix + "_ANCHOR_CANDIDATE.ply"),
            Path.Combine(resultsRoot, "OVERVIEW", "block_" + suffix + "_OVERVIEW_ONLY_ТОЛЬКО_ДЛЯ_ОБЗОРНОСТИ.ply"),
            Path.Combine(readyRoot, "Блок_" + suffix + "_ПОСАДКА_НА_ТОЧКИ.ply"),
            Path.Combine(readyRoot, "Блок_" + suffix + "_ОБЗОРНЫЙ_ЛОКАЛЬНЫЙ.ply")
        };

        foreach (string candidate in orderedCandidates.Take(2))
            if (IsUsablePly(candidate)) return candidate;

        foreach (string candidate in orderedCandidates.Skip(2))
            if (IsMatchingUnregisteredProduct(candidate, blockKey)) return candidate;

        if (Directory.Exists(workspace))
        {
            foreach (string fallback in Directory.EnumerateFiles(workspace, "sparse_fallback_ply_*.ply",
                         SearchOption.TopDirectoryOnly)
                     .OrderByDescending(File.GetLastWriteTimeUtc)
                     .ThenByDescending(path => path, StringComparer.OrdinalIgnoreCase))
                if (IsUsablePly(fallback)) return fallback;
        }
        return null;
    }

    public static bool IsUsablePly(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
        try
        {
            var info = new FileInfo(path);
            if (info.Length < 128) return false;
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[3];
            return stream.Read(header) == 3 &&
                header[0] == (byte)'p' && header[1] == (byte)'l' && header[2] == (byte)'y';
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsMatchingUnregisteredProduct(string path, string expectedBlockKey)
    {
        if (!IsUsablePly(path)) return false;
        string metadataPath = Path.ChangeExtension(path, ".json");
        if (!File.Exists(metadataPath)) return false;
        try
        {
            using var metadata = JsonDocument.Parse(File.ReadAllText(metadataPath));
            var root = metadata.RootElement;
            if (!root.TryGetProperty("blockKey", out var key) ||
                !string.Equals(key.GetString(), expectedBlockKey, StringComparison.OrdinalIgnoreCase) ||
                !root.TryGetProperty("coordinateStatus", out var status))
                return false;
            string coordinateStatus = status.GetString() ?? string.Empty;
            return coordinateStatus.Equals("COLMAP_LOCAL_UNREGISTERED", StringComparison.OrdinalIgnoreCase) ||
                coordinateStatus.Equals("LOCAL_ENH_CAMERA_QA_UNAVAILABLE", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is JsonException)
        {
            return false;
        }
    }
}
