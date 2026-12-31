using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ExpertNormCAD.Core
{
    public enum Hce600QueueBlockStatus
    {
        Queued,
        Running,
        Completed,
        Interrupted,
        Failed,
        Skipped
    }

    public enum Hce600ResumeStage
    {
        Inventory,
        FeatureExtraction,
        Matching,
        Mapper,
        Undistortion,
        OpenMvsImport,
        Densification,
        DenseValidation,
        FinalStitch,
        Products
    }

    public enum Hce600ResumeDisposition
    {
        SkipCompletedDense,
        DensifyFromScene,
        ImportThenDensify,
        UndistortThenImportAndDensify,
        ResumeFromMapper,
        FullSfMRequired,
        IncompleteWorkspace
    }

    public sealed class Hce600QueueState
    {
        public int SchemaVersion { get; set; } = 1;
        public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
        public List<Hce600QueueBlockState> Blocks { get; set; } = new();
        public Dictionary<string, List<string>> TaskImagePaths { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class Hce600QueueBlockState
    {
        public string Key { get; set; } = string.Empty;
        public string TaskName { get; set; } = string.Empty;
        public string BlockName { get; set; } = string.Empty;
        public bool Selected { get; set; } = true;
        public Hce600QueueBlockStatus Status { get; set; } = Hce600QueueBlockStatus.Queued;
        public Hce600ResumeStage CurrentStage { get; set; } = Hce600ResumeStage.Inventory;
        public Hce600ResumeStage? LastCompletedStage { get; set; }
        public string Fingerprint { get; set; } = string.Empty;
        public DateTime? LastAttemptUtc { get; set; }
        public string? Error { get; set; }
        public List<string> LogPaths { get; set; } = new();
        public List<string> ImagePaths { get; set; } = new();
        public bool RecoveredFromArtifacts { get; set; }
        [JsonIgnore]
        public int PrimaryFrameCount { get; set; }
        [JsonIgnore]
        public int ContextFrameCount { get; set; }
        [JsonIgnore]
        public string BlockType { get; set; } = string.Empty;
        [JsonIgnore]
        public string WorkspacePath { get; set; } = string.Empty;
        [JsonIgnore]
        public string OutputSummary { get; set; } = string.Empty;
        [JsonIgnore]
        public string PlannerParameters { get; set; } = string.Empty;
        [JsonIgnore]
        public string PrimaryFrameKeys { get; set; } = string.Empty;
        [JsonIgnore]
        public string ContextFrameKeys { get; set; } = string.Empty;
        [JsonIgnore]
        public string DisplayStatus { get; set; } = "[Ожидает]";
        [JsonIgnore]
        public string ResumeGuardLabel { get; set; } = "[ОЖИДАЕТ]";
        [JsonIgnore]
        public bool CanGeoreferenceExistingDense { get; set; }
        [JsonIgnore]
        public string ResumeGuardReason { get; set; } = string.Empty;
    }

    public sealed record Hce600ResumeInventory(
        Hce600ResumeDisposition Disposition,
        string Reason,
        string BlockDirectory,
        string? DensePlyPath,
        string? ScenePath,
        string? SparseModelDirectory,
        string? DenseWorkspace,
        int UndistortedImageCount);

    /// <summary>
    /// Durable, versioned per-block queue state and read-only resume inventory.
    /// No method in this type deletes or mutates photogrammetry artifacts.
    /// </summary>
    public static class Hce600ResumeQueueStore
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };

        public static string GetDefaultPath(string outputRoot) =>
            Path.Combine(outputRoot, "_PROCESS_QUEUE", "queue-state.json");

        public static Hce600QueueState LoadOrCreate(string manifestPath)
        {
            if (!File.Exists(manifestPath))
                return new Hce600QueueState();

            var state = JsonSerializer.Deserialize<Hce600QueueState>(
                File.ReadAllText(manifestPath, Encoding.UTF8), JsonOptions)
                ?? throw new InvalidDataException("Queue manifest is empty or invalid.");

            if (state.SchemaVersion != 1)
                throw new InvalidDataException("Unsupported HCE600 queue manifest schema: " + state.SchemaVersion);
            state.Blocks ??= new List<Hce600QueueBlockState>();
            state.TaskImagePaths ??= new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var block in state.Blocks)
            {
                if (string.IsNullOrWhiteSpace(block.Key) ||
                    string.IsNullOrWhiteSpace(block.TaskName) ||
                    string.IsNullOrWhiteSpace(block.BlockName))
                    throw new InvalidDataException("Queue manifest contains a block without a stable identity.");
                block.LogPaths ??= new List<string>();
                block.ImagePaths ??= new List<string>();
            }
            return state;
        }

        public static void SaveAtomic(string manifestPath, Hce600QueueState state)
        {
            if (string.IsNullOrWhiteSpace(manifestPath))
                throw new ArgumentException("Manifest path is required.", nameof(manifestPath));
            if (state == null) throw new ArgumentNullException(nameof(state));
            if (state.SchemaVersion != 1)
                throw new InvalidDataException("Unsupported HCE600 queue manifest schema.");

            string fullPath = Path.GetFullPath(manifestPath);
            string directory = Path.GetDirectoryName(fullPath)!;
            Directory.CreateDirectory(directory);
            state.UpdatedUtc = DateTime.UtcNow;
            string temporary = fullPath + ".tmp";
            string backup = fullPath + ".bak";
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions);

            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(fullPath))
            {
                try
                {
                    File.Replace(temporary, fullPath, backup, ignoreMetadataErrors: true);
                }
                catch (PlatformNotSupportedException)
                {
                    File.Copy(fullPath, backup, overwrite: true);
                    File.Move(temporary, fullPath, overwrite: true);
                }
                catch (IOException)
                {
                    File.Copy(fullPath, backup, overwrite: true);
                    File.Move(temporary, fullPath, overwrite: true);
                }
            }
            else
            {
                File.Move(temporary, fullPath);
            }
        }

        public static Hce600QueueBlockState Upsert(
            Hce600QueueState state, string key, string taskName, string blockName, string fingerprint)
        {
            if (state == null) throw new ArgumentNullException(nameof(state));
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("Stable block key is required.", nameof(key));
            var item = state.Blocks.FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.Ordinal));
            if (item == null)
            {
                item = new Hce600QueueBlockState { Key = key, TaskName = taskName, BlockName = blockName };
                state.Blocks.Add(item);
            }
            item.TaskName = taskName;
            item.BlockName = blockName;
            item.Fingerprint = fingerprint ?? string.Empty;
            return item;
        }

        public static void SetSelected(Hce600QueueState state, string key, bool selected)
        {
            var item = state.Blocks.FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.Ordinal));
            if (item == null) throw new KeyNotFoundException("Queue block not found: " + key);
            item.Selected = selected;
        }

        public static void SetAllSelected(Hce600QueueState state, bool selected)
        {
            foreach (var item in state.Blocks) item.Selected = selected;
        }

        public static IReadOnlyList<Hce600QueueBlockState> GetSelectedBlocks(Hce600QueueState state) =>
            state.Blocks.Where(x => x.Selected).OrderBy(x => x.TaskName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.BlockName, StringComparer.OrdinalIgnoreCase).ToArray();

        public static Hce600ResumeInventory InspectBlock(string blockDirectory)
        {
            string root = Path.GetFullPath(blockDirectory);
            string openMvs = Path.Combine(root, "openmvs");
            string densePly = Path.Combine(openMvs, "scene_dense.ply");
            string scene = Path.Combine(openMvs, "scene.mvs");
            string workspace = Path.Combine(root, "colmap_dense");
            int imageCount = CountImages(Path.Combine(workspace, "images"));
            string? workspaceSparse = FindSparseModel(Path.Combine(workspace, "sparse"));
            string? blockSparse = FindSparseModel(Path.Combine(root, "sparse"));
            string? sparse = workspaceSparse ?? blockSparse;

            if (IsValidDensePly(densePly))
                return new(Hce600ResumeDisposition.SkipCompletedDense,
                    "Validated scene_dense.ply exists; skip block densification.",
                    root, densePly, File.Exists(scene) ? scene : null, sparse,
                    Directory.Exists(workspace) ? workspace : null, imageCount);

            bool validScene = IsValidFile(scene, 256);
            bool validWorkspace = imageCount > 0;
            if (validScene && validWorkspace)
                return new(Hce600ResumeDisposition.DensifyFromScene,
                    "scene.mvs and undistorted images exist; skip COLMAP and InterfaceCOLMAP.",
                    root, null, scene, sparse, workspace, imageCount);

            if (sparse != null && validWorkspace)
                return new(Hce600ResumeDisposition.ImportThenDensify,
                    "Sparse model and undistorted images exist; run only InterfaceCOLMAP and DensifyPointCloud.",
                    root, null, validScene ? scene : null, sparse, workspace, imageCount);

            bool hasSparseDirectory = Directory.Exists(Path.Combine(root, "sparse")) ||
                Directory.Exists(Path.Combine(workspace, "sparse"));
            if (hasSparseDirectory && sparse == null)
                return new(Hce600ResumeDisposition.IncompleteWorkspace,
                    "Sparse directory exists but does not contain a complete COLMAP binary model; preserve it and do not overwrite automatically.",
                    root, null, validScene ? scene : null, null,
                    Directory.Exists(workspace) ? workspace : null, imageCount);

            if (sparse != null)
                return new(Hce600ResumeDisposition.UndistortThenImportAndDensify,
                    "Sparse model exists but undistorted workspace is missing; skip feature extraction, matching and mapper.",
                    root, null, validScene ? scene : null, sparse, null, 0);

            if (File.Exists(Path.Combine(root, "database.db")))
                return new(Hce600ResumeDisposition.FullSfMRequired,
                    "Only database/graph metadata was found; no validated sparse model is available for this block.",
                    root, null, validScene ? scene : null, null, null, imageCount);

            if (validScene || imageCount > 0)
                return new(Hce600ResumeDisposition.IncompleteWorkspace,
                    "Partial scene/workspace found without all dependencies; preserve artifacts and require safe recovery.",
                    root, null, validScene ? scene : null, sparse, validWorkspace ? workspace : null, imageCount);

            return new(Hce600ResumeDisposition.FullSfMRequired,
                "No reusable sparse, undistorted workspace, scene or dense output found.",
                root, null, null, null, null, 0);
        }

        private static bool IsValidFile(string path, long minimumBytes)
        {
            try { var info = new FileInfo(path); return info.Exists && info.Length >= minimumBytes; }
            catch { return false; }
        }

        private static int CountImages(string imagesDirectory)
        {
            if (!Directory.Exists(imagesDirectory)) return 0;
            string[] extensions = { ".jpg", ".jpeg", ".png", ".tif", ".tiff", ".bmp" };
            try
            {
                return Directory.EnumerateFiles(imagesDirectory, "*", SearchOption.AllDirectories)
                    .Count(path => extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase));
            }
            catch { return 0; }
        }

        private static string? FindSparseModel(string sparseRoot)
        {
            if (!Directory.Exists(sparseRoot)) return null;
            IEnumerable<string> candidates;
            try
            {
                candidates = Directory.GetDirectories(sparseRoot)
                    .Prepend(sparseRoot)
                    .OrderByDescending(path => IsValidFile(Path.Combine(path, "images.bin"), 32) &&
                                               IsValidFile(Path.Combine(path, "cameras.bin"), 16) &&
                                               IsValidFile(Path.Combine(path, "points3D.bin"), 16));
                return candidates.FirstOrDefault(path =>
                    IsValidFile(Path.Combine(path, "images.bin"), 32) &&
                    IsValidFile(Path.Combine(path, "cameras.bin"), 16) &&
                    IsValidFile(Path.Combine(path, "points3D.bin"), 16));
            }
            catch { return null; }
        }

        private static bool IsValidDensePly(string path)
        {
            if (!IsValidFile(path, 128)) return false;
            try
            {
                using var reader = new StreamReader(path, Encoding.ASCII, false, 1024);
                string? line;
                bool headerEnded = false;
                bool hasX = false, hasY = false, hasZ = false;
                bool inVertex = false;
                long vertices = 0;
                while ((line = reader.ReadLine()) != null)
                {
                    string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 0) continue;
                    if (parts[0] == "element" && parts.Length >= 3)
                    {
                        inVertex = parts[1] == "vertex";
                        if (inVertex && !long.TryParse(parts[2], out vertices)) return false;
                    }
                    else if (parts[0] == "property" && inVertex && parts.Length >= 3)
                    {
                        hasX |= parts[^1] == "x";
                        hasY |= parts[^1] == "y";
                        hasZ |= parts[^1] == "z";
                    }
                    else if (parts[0] == "end_header")
                    {
                        headerEnded = true;
                        break;
                    }
                }
                return headerEnded && vertices > 0 && hasX && hasY && hasZ;
            }
            catch { return false; }
        }
    }
}
