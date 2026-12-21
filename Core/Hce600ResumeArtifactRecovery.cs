using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ExpertNormCAD.Core;

/// <summary>
/// Read-only recovery of task image order from the image-list files created alongside
/// the COLMAP task databases. It never creates, modifies, or deletes project artifacts.
/// </summary>
public static class Hce600ResumeArtifactRecovery
{
    public sealed record RecoveredTask(string TaskName, string TaskId, string SourceDirectory,
        bool IsMedia, IReadOnlyList<string> ImagePaths, IReadOnlyList<string> VirtualImageNames);

    public sealed record InspectionResult(IReadOnlyList<RecoveredTask> Tasks,
        int TotalImages, string CommonDatabasePath);

    public static InspectionResult Inspect(string graphRoot)
    {
        if (string.IsNullOrWhiteSpace(graphRoot))
            throw new ArgumentException("Graph root is required.", nameof(graphRoot));

        string root = Path.GetFullPath(graphRoot);
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException("The existing _IMAGE_TASK_GRAPH directory was not found.");

        string[] manifests = Directory.GetFiles(root, "task_*-manifest.json", SearchOption.TopDirectoryOnly)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
        if (manifests.Length == 0)
            throw new InvalidDataException("No task manifests were found; recovery is unsafe.");

        var recovered = new List<RecoveredTask>();
        var allVirtualNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string manifestPath in manifests)
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            JsonElement json = document.RootElement;
            string taskName = RequiredString(json, "task");
            string taskId = RequiredString(json, "taskId");
            string sourceDirectory = Path.GetFullPath(RequiredString(json, "sourceDirectory"));
            bool isMedia = json.TryGetProperty("isMedia", out var mediaValue) && mediaValue.ValueKind == JsonValueKind.True;
            int expectedCount = json.GetProperty("imageCount").GetInt32();
            string expectedRoot = "images/" + taskId;

            if (!Path.GetFileName(manifestPath).Equals(taskId + "-manifest.json", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Manifest filename and taskId do not match: " + manifestPath);
            if (!Directory.Exists(sourceDirectory))
                throw new DirectoryNotFoundException("Task source directory is missing: " + sourceDirectory);
            if (!json.TryGetProperty("virtualImageRoot", out var rootValue) ||
                !string.Equals(rootValue.GetString(), expectedRoot, StringComparison.Ordinal))
                throw new InvalidDataException("Unexpected virtual image root for " + taskId + ".");
            if (expectedCount < 0)
                throw new InvalidDataException("Negative imageCount in manifest for " + taskId + ".");

            string imageListPath = Path.Combine(root, taskId + "-images.txt");
            string taskDatabasePath = Path.Combine(root, "task-databases", taskId + ".db");
            if (!File.Exists(imageListPath) || !File.Exists(taskDatabasePath))
                throw new FileNotFoundException("Image list or task database is missing for " + taskId + ".");

            string[] virtualNames = File.ReadAllLines(imageListPath)
                .Select(x => x.Trim()).Where(x => x.Length > 0).ToArray();
            if (virtualNames.Length != expectedCount)
                throw new InvalidDataException("Manifest/image-list count mismatch for " + taskId + ".");
            if (virtualNames.Distinct(StringComparer.OrdinalIgnoreCase).Count() != virtualNames.Length)
                throw new InvalidDataException("Duplicate virtual image names in " + taskId + " image list.");

            var dbNames = ReadDatabaseImageNames(taskDatabasePath);
            if (dbNames.Count != virtualNames.Length ||
                !new HashSet<string>(dbNames, StringComparer.Ordinal).SetEquals(virtualNames))
                throw new InvalidDataException("Task database images do not match the saved image list for " + taskId + ".");

            var sourcePaths = new List<string>(virtualNames.Length);
            foreach (string virtualName in virtualNames)
            {
                if (!allVirtualNames.Add(virtualName))
                    throw new InvalidDataException("Virtual image name is shared by multiple tasks: " + virtualName);

                string relative = GetSourceRelativePath(virtualName, taskId, isMedia);
                string sourcePath = Path.GetFullPath(Path.Combine(sourceDirectory,
                    relative.Replace('/', Path.DirectorySeparatorChar)));
                string sourcePrefix = sourceDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                if (!sourcePath.StartsWith(sourcePrefix, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Virtual image path escapes its source directory: " + virtualName);
                if (!File.Exists(sourcePath))
                    throw new FileNotFoundException("Source image referenced by saved artifacts is missing: " + sourcePath);
                sourcePaths.Add(sourcePath);
            }

            recovered.Add(new RecoveredTask(taskName, taskId, sourceDirectory, isMedia,
                sourcePaths, virtualNames));
        }

        string commonDatabase = Path.Combine(root, "database.db");
        if (!File.Exists(commonDatabase))
            throw new FileNotFoundException("The merged COLMAP database is missing.", commonDatabase);
        var commonNames = ReadDatabaseImageNames(commonDatabase);
        if (!allVirtualNames.IsSubsetOf(new HashSet<string>(commonNames, StringComparer.Ordinal)))
            throw new InvalidDataException("Merged database is missing one or more task images.");

        string graphQaPath = Path.Combine(root, "HCE600_INTER_TASK_GRAPH_QA.json");
        string edgesPath = Path.Combine(root, "HCE600_INTER_TASK_VERIFIED_EDGES.csv");
        string componentsPath = Path.Combine(root, "HCE600_INTER_TASK_COMPONENTS.csv");
        string candidatesPath = Path.Combine(root, "HCE600_INTER_TASK_CANDIDATE_PAIRS.csv");
        if (!File.Exists(graphQaPath) || !File.Exists(edgesPath) ||
            !File.Exists(componentsPath) || !File.Exists(candidatesPath))
            throw new FileNotFoundException("Verified inter-task graph artifacts are incomplete; recovery is unsafe.");
        using (JsonDocument graphQa = JsonDocument.Parse(File.ReadAllText(graphQaPath)))
        {
            JsonElement qa = graphQa.RootElement;
            string status = RequiredString(qa, "status");
            if (status != "CONNECTED" && status != "PARTIAL" && status != "DISCONNECTED")
                throw new InvalidDataException("Inter-task graph QA has an unknown status.");
            int discovered = qa.GetProperty("discoveredTaskCount").GetInt32();
            int expected = recovered.Count(x => !x.IsMedia);
            if (discovered != expected)
                throw new InvalidDataException("Inter-task graph QA task count does not match recovered task manifests.");
            VerifyRecordedPath(qa, "commonDatabase", commonDatabase);
            VerifyRecordedPath(qa, "candidatePairsFile", candidatesPath);
            VerifyRecordedPath(qa, "verifiedEdgesFile", edgesPath);
            VerifyRecordedPath(qa, "componentsFile", componentsPath);
        }

        return new InspectionResult(recovered, recovered.Sum(x => x.ImagePaths.Count), commonDatabase);
    }

    /// <summary>
    /// Creates an in-memory queue over verified task databases and saved image order.
    /// Feature extraction is reusable, but intra-task matching has not been run by the
    /// inter-task graph pipeline; therefore the next stage is Matching, not Mapper.
    /// Media is intentionally excluded from the ImageTask dense-block queue.
    /// </summary>
    public static Hce600QueueState CreateFreshBlockQueue(InspectionResult inspection,
        int blockSize, int overlap)
    {
        if (inspection == null) throw new ArgumentNullException(nameof(inspection));
        if (blockSize < 20 || blockSize > 1000 || overlap < 3 || overlap >= blockSize)
            throw new ArgumentOutOfRangeException(nameof(blockSize));

        var state = new Hce600QueueState();
        foreach (RecoveredTask task in inspection.Tasks.Where(x => !x.IsMedia))
        {
            if (state.TaskImagePaths.ContainsKey(task.TaskName))
                throw new InvalidDataException("Duplicate task name prevents safe queue reconstruction: " + task.TaskName);
            state.TaskImagePaths[task.TaskName] = task.ImagePaths.ToList();

            int step = blockSize - overlap;
            int blockNumber = 0;
            for (int start = 0; start < task.ImagePaths.Count; start += step)
            {
                List<string> blockImages = task.ImagePaths.Skip(start).Take(blockSize).ToList();
                if (blockImages.Count < 3) break;
                blockNumber++;
                state.Blocks.Add(new Hce600QueueBlockState
                {
                    Key = task.TaskName + "/block_" + blockNumber.ToString("D4", System.Globalization.CultureInfo.InvariantCulture),
                    TaskName = task.TaskName,
                    BlockName = "block_" + blockNumber.ToString("D4", System.Globalization.CultureInfo.InvariantCulture),
                    Selected = true,
                    Status = Hce600QueueBlockStatus.Queued,
                    CurrentStage = Hce600ResumeStage.Matching,
                    LastCompletedStage = Hce600ResumeStage.FeatureExtraction,
                    ImagePaths = blockImages,
                    RecoveredFromArtifacts = true
                });
                if (start + blockSize >= task.ImagePaths.Count) break;
            }
        }

        if (state.Blocks.Count == 0)
            throw new InvalidDataException("No ImageTask blocks with at least three verified images can be reconstructed.");
        state.UpdatedUtc = DateTime.UtcNow;
        return state;
    }

    private static void VerifyRecordedPath(JsonElement json, string property, string expectedPath)
    {
        string recorded = RequiredString(json, property);
        if (!Path.GetFullPath(recorded).Equals(Path.GetFullPath(expectedPath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Inter-task graph QA path mismatch: " + property + ".");
    }

    private static string RequiredString(JsonElement json, string property)
    {
        if (!json.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(value.GetString()))
            throw new InvalidDataException("Required manifest field is missing: " + property);
        return value.GetString()!;
    }

    private static string GetSourceRelativePath(string virtualName, string taskId, bool isMedia)
    {
        string normalized = virtualName.Replace('\\', '/');
        string prefix = isMedia ? "media/" : taskId + "/";
        if (!normalized.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidDataException("Unexpected virtual image namespace: " + virtualName);

        string encodedRelative = normalized.Substring(prefix.Length);
        if (encodedRelative.Length == 0)
            throw new InvalidDataException("Empty relative image path in saved image list.");
        string[] parts = encodedRelative.Split('/');
        if (parts.Any(p => p.Length == 0 || p == "." || p == ".."))
            throw new InvalidDataException("Unsafe relative image path: " + virtualName);
        return string.Join("/", parts.Select(Uri.UnescapeDataString));
    }

    private static List<string> ReadDatabaseImageNames(string databasePath)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath),
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private
        };
        using var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        using (var check = connection.CreateCommand())
        {
            check.CommandText = "PRAGMA quick_check;";
            string? result = check.ExecuteScalar()?.ToString();
            if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("SQLite quick_check failed for " + databasePath + ": " + result);
        }

        var names = new List<string>();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM images ORDER BY image_id;";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            string name = reader.GetString(0).Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(name))
                throw new InvalidDataException("Empty image name in " + databasePath);
            names.Add(name);
        }
        return names;
    }
}
