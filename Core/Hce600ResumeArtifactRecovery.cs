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

    /// <summary>
    /// Resolves the generated HCE600 stitch output folder from any supported user selection.
    /// The selected folder may be HCE600_Stitch_Current itself, its results parent, the original
    /// source export folder (legacy layout), or the _IMAGE_TASK_GRAPH folder itself.
    /// This method only checks existing directories and never creates or changes project data.
    /// </summary>
    public static string ResolveStitchOutputRoot(string selectedPath)
    {
        if (string.IsNullOrWhiteSpace(selectedPath))
            throw new ArgumentException("A project folder must be selected.", nameof(selectedPath));
        string selected = Path.GetFullPath(selectedPath.Trim());
        if (!Directory.Exists(selected))
            throw new DirectoryNotFoundException("Selected project folder does not exist: " + selected);

        var candidates = new List<string>();
        string selectedName = Path.GetFileName(selected.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (selectedName.Equals("_IMAGE_TASK_GRAPH", StringComparison.OrdinalIgnoreCase))
            candidates.Add(Directory.GetParent(selected)?.FullName ?? selected);
        candidates.Add(selected);
        candidates.Add(Path.Combine(selected, "HCE600_Stitch_Current"));

        DirectoryInfo? selectedInfo = Directory.GetParent(selected);
        if (selectedInfo != null)
            candidates.Add(Path.Combine(selectedInfo.FullName, selectedName + "_ExpertNormCAD_Results", "HCE600_Stitch_Current"));

        foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string fullCandidate = Path.GetFullPath(candidate);
            if (Directory.Exists(Path.Combine(fullCandidate, "_IMAGE_TASK_GRAPH")))
                return fullCandidate;
            if (Path.GetFileName(fullCandidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                .Equals("_IMAGE_TASK_GRAPH", StringComparison.OrdinalIgnoreCase) && Directory.Exists(fullCandidate))
                return Directory.GetParent(fullCandidate)?.FullName ?? fullCandidate;
        }

        throw new DirectoryNotFoundException(
            "Папка _IMAGE_TASK_GRAPH не найдена. Выберите HCE600_Stitch_Current, " +
            "папку результатов с вложенной HCE600_Stitch_Current или исходную папку выгрузки. " +
            "Проверены только существующие каталоги; данные проекта не изменялись.");
    }

    public static InspectionResult Inspect(string graphRoot, Action<string>? progress = null)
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
        progress?.Invoke($"Найдено манифестов задач: {manifests.Length}. Начинаю проверку image lists и SQLite image records…");
        int inspectedTasks = 0;
        foreach (string manifestPath in manifests)
        {
            string manifestName = Path.GetFileName(manifestPath);
            progress?.Invoke($"Задача {++inspectedTasks} из {manifests.Length}: манифест и список кадров — {manifestName}");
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

            progress?.Invoke($"Задача {inspectedTasks} из {manifests.Length}: читаю image records SQLite ({Path.GetFileName(taskDatabasePath)}); полная проверка страниц БД вынесена из быстрого preflight.");
            var dbNames = ReadDatabaseImageNames(taskDatabasePath, progress, Path.GetFileName(taskDatabasePath));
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
        progress?.Invoke("Общая database.db: сверяю image records с манифестами задач…");
        var commonNames = ReadDatabaseImageNames(commonDatabase, progress, "database.db");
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
            VerifyRecordedPath(qa, "commonDatabase", commonDatabase, root);
            VerifyRecordedPath(qa, "candidatePairsFile", candidatesPath, root);
            VerifyRecordedPath(qa, "verifiedEdgesFile", edgesPath, root);
            VerifyRecordedPath(qa, "componentsFile", componentsPath, root);
        }

        progress?.Invoke($"Read-only preflight завершён: задач {recovered.Count}, кадров {recovered.Sum(x => x.ImagePaths.Count)}. Полный SQLite quick_check не выполнялся.");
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

    /// <summary>
    /// Creates a disposable COLMAP database snapshot containing only the selected block.
    /// The verified task database is opened read-only and is never modified.
    /// Existing feature rows are retained; stale pair matches are cleared so the block
    /// can run its own intra-task matcher without repeating feature extraction.
    /// </summary>
    public static string CreateIsolatedBlockDatabase(InspectionResult inspection,
        string taskId, IReadOnlyList<string> blockImagePaths, string destinationPath)
    {
        if (inspection == null) throw new ArgumentNullException(nameof(inspection));
        if (string.IsNullOrWhiteSpace(taskId) || string.IsNullOrWhiteSpace(destinationPath))
            throw new ArgumentException("Task id and destination path are required.");
        if (blockImagePaths == null || blockImagePaths.Count < 3)
            throw new InvalidDataException("A block must contain at least three verified images.");

        RecoveredTask task = inspection.Tasks.SingleOrDefault(x =>
            string.Equals(x.TaskId, taskId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException("Task is not part of the verified inspection: " + taskId);
        var selected = new HashSet<string>(blockImagePaths.Select(Path.GetFullPath),
            StringComparer.OrdinalIgnoreCase);
        if (selected.Count != blockImagePaths.Count ||
            selected.Any(path => !task.ImagePaths.Contains(path, StringComparer.OrdinalIgnoreCase)))
            throw new InvalidDataException("Selected block contains duplicate or unverified source image paths.");

        var selectedVirtualNames = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < task.ImagePaths.Count; i++)
            if (selected.Contains(Path.GetFullPath(task.ImagePaths[i])))
                selectedVirtualNames.Add(task.VirtualImageNames[i]);

        string sourceDatabase = Path.Combine(Path.GetDirectoryName(inspection.CommonDatabasePath)!,
            "task-databases", taskId + ".db");
        if (!File.Exists(sourceDatabase))
            throw new FileNotFoundException("Verified task database is missing.", sourceDatabase);
        string destination = Path.GetFullPath(destinationPath);
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new IOException("Refusing to overwrite an existing isolated block database: " + destination);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

        var sourceBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = sourceDatabase, Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private, Pooling = false
        };
        var destinationBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = destination, Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Private, Pooling = false
        };
        using (var source = new SqliteConnection(sourceBuilder.ToString()))
        using (var target = new SqliteConnection(destinationBuilder.ToString()))
        {
            source.Open();
            target.Open();
            source.BackupDatabase(target);
        }

        try
        {
            using var connection = new SqliteConnection(destinationBuilder.ToString());
            connection.Open();
            using var transaction = connection.BeginTransaction();
            using (var create = connection.CreateCommand())
            {
                create.Transaction = transaction;
                create.CommandText = "CREATE TEMP TABLE selected_block_names(name TEXT PRIMARY KEY);";
                create.ExecuteNonQuery();
            }
            foreach (string name in selectedVirtualNames)
            {
                using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = "INSERT INTO selected_block_names(name) VALUES($name);";
                insert.Parameters.AddWithValue("$name", name);
                insert.ExecuteNonQuery();
            }

            var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var list = connection.CreateCommand())
            {
                list.Transaction = transaction;
                list.CommandText = "SELECT name FROM sqlite_master WHERE type='table';";
                using var reader = list.ExecuteReader();
                while (reader.Read()) tables.Add(reader.GetString(0));
            }
            // COLMAP 4.1.1 keypoints/descriptors are keyed by images.image_id.
            // pose_priors is NOT: it is keyed by pose_prior_id and uses corr_data_id /
            // corr_sensor_id / corr_sensor_type. This selected-block path deliberately
            // uses the standard mapper (not pose_prior_mapper), so remove priors from
            // the isolated clone rather than issuing an invalid image_id predicate.
            foreach (string table in new[] { "keypoints", "descriptors" })
            {
                if (!tables.Contains(table)) continue;
                using var prune = connection.CreateCommand();
                prune.Transaction = transaction;
                prune.CommandText = $"DELETE FROM \"{table}\" WHERE image_id NOT IN " +
                    "(SELECT image_id FROM images WHERE name IN (SELECT name FROM selected_block_names));";
                prune.ExecuteNonQuery();
            }
            if (tables.Contains("pose_priors"))
            {
                using var clearPriors = connection.CreateCommand();
                clearPriors.Transaction = transaction;
                clearPriors.CommandText = "DELETE FROM pose_priors;";
                clearPriors.ExecuteNonQuery();
            }
            foreach (string table in new[] { "matches", "two_view_geometries" })
            {
                if (!tables.Contains(table)) continue;
                using var clear = connection.CreateCommand();
                clear.Transaction = transaction;
                clear.CommandText = $"DELETE FROM \"{table}\";";
                clear.ExecuteNonQuery();
            }
            using (var pruneImages = connection.CreateCommand())
            {
                pruneImages.Transaction = transaction;
                pruneImages.CommandText = "DELETE FROM images WHERE name NOT IN (SELECT name FROM selected_block_names);";
                pruneImages.ExecuteNonQuery();
            }

            // COLMAP 4.1.1 stores image-to-frame membership in frame_data
            // (data_id=image_id, sensor_type=CAMERA), not in images.frame_id.
            // Prune camera frame-data for removed images first, then remove empty
            // frames and rigs. Keep camera calibration and all sensors belonging to
            // a still-used rig intact; COLMAP ignores cameras not referenced by images.
            if (tables.Contains("frames") || tables.Contains("frame_data") ||
                tables.Contains("rigs") || tables.Contains("rig_sensors"))
            {
                string[] requiredRigTables = { "frames", "frame_data", "rigs", "rig_sensors", "cameras" };
                foreach (string required in requiredRigTables)
                    if (!tables.Contains(required))
                        throw new InvalidDataException("Incomplete COLMAP 4.1.1 rig/frame schema: missing table " + required + ".");

                using (var pruneFrameData = connection.CreateCommand())
                {
                    pruneFrameData.Transaction = transaction;
                    pruneFrameData.CommandText =
                        "DELETE FROM frame_data WHERE sensor_type=0 AND data_id NOT IN (SELECT image_id FROM images);";
                    pruneFrameData.ExecuteNonQuery();
                }
                using (var pruneFrames = connection.CreateCommand())
                {
                    pruneFrames.Transaction = transaction;
                    pruneFrames.CommandText =
                        "DELETE FROM frames WHERE frame_id NOT IN " +
                        "(SELECT DISTINCT frame_id FROM frame_data WHERE sensor_type=0 " +
                        "AND data_id IN (SELECT image_id FROM images));";
                    pruneFrames.ExecuteNonQuery();
                }
                using (var pruneOtherFrameData = connection.CreateCommand())
                {
                    pruneOtherFrameData.Transaction = transaction;
                    pruneOtherFrameData.CommandText =
                        "DELETE FROM frame_data WHERE frame_id NOT IN (SELECT frame_id FROM frames);";
                    pruneOtherFrameData.ExecuteNonQuery();
                }
                using (var pruneRigSensors = connection.CreateCommand())
                {
                    pruneRigSensors.Transaction = transaction;
                    pruneRigSensors.CommandText =
                        "DELETE FROM rig_sensors WHERE rig_id NOT IN (SELECT rig_id FROM frames);";
                    pruneRigSensors.ExecuteNonQuery();
                }
                using (var pruneRigs = connection.CreateCommand())
                {
                    pruneRigs.Transaction = transaction;
                    pruneRigs.CommandText =
                        "DELETE FROM rigs WHERE rig_id NOT IN (SELECT rig_id FROM frames);";
                    pruneRigs.ExecuteNonQuery();
                }
            }
            transaction.Commit();

            using var check = connection.CreateCommand();
            check.CommandText = "PRAGMA quick_check;";
            if (!string.Equals(check.ExecuteScalar()?.ToString(), "ok", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Isolated block database failed SQLite quick_check.");
            using var count = connection.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM images;";
            if (Convert.ToInt32(count.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) != selected.Count)
                throw new InvalidDataException("Isolated block database image count does not match the selected block.");
        }
        catch
        {
            try { File.Delete(destination); } catch { }
            throw;
        }
        WriteIsolatedDatabaseQa(destination, selected.Count);
        return destination;
    }

    private static void WriteIsolatedDatabaseQa(string databasePath, int expectedImages)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private, Pooling = false
        }.ToString());
        connection.Open();

        long Scalar(string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }

        long imageCount = Scalar("SELECT COUNT(*) FROM images;");
        long cameraCount = Scalar("SELECT COUNT(DISTINCT camera_id) FROM images;");
        long missingCameras = Scalar("SELECT COUNT(*) FROM images i LEFT JOIN cameras c ON c.camera_id=i.camera_id WHERE c.camera_id IS NULL;");
        long frames = Scalar("SELECT COUNT(*) FROM frames;");
        long frameData = Scalar("SELECT COUNT(*) FROM frame_data WHERE sensor_type=0;");
        long missingFrameLinks = Scalar("SELECT COUNT(*) FROM images i LEFT JOIN frame_data fd ON fd.data_id=i.image_id AND fd.sensor_type=0 WHERE fd.data_id IS NULL;");
        long cameraSensorMismatches = Scalar("SELECT COUNT(*) FROM images i JOIN frame_data fd ON fd.data_id=i.image_id AND fd.sensor_type=0 WHERE fd.sensor_id<>i.camera_id;");
        long orphanCameraFrameData = Scalar("SELECT COUNT(*) FROM frame_data fd LEFT JOIN images i ON i.image_id=fd.data_id WHERE fd.sensor_type=0 AND i.image_id IS NULL;");
        long emptyFrames = Scalar("SELECT COUNT(*) FROM frames f LEFT JOIN frame_data fd ON fd.frame_id=f.frame_id AND fd.sensor_type=0 WHERE fd.frame_id IS NULL;");
        long orphanRigs = Scalar("SELECT COUNT(*) FROM rigs r LEFT JOIN frames f ON f.rig_id=r.rig_id WHERE f.frame_id IS NULL;");
        long rigSensors = Scalar("SELECT COUNT(*) FROM rig_sensors;");
        long rigs = Scalar("SELECT COUNT(*) FROM rigs;");
        long camerasWithPrior = Scalar("SELECT COUNT(DISTINCT c.camera_id) FROM cameras c JOIN images i ON i.camera_id=c.camera_id WHERE c.prior_focal_length<>0;");
        long invalidCameraDimensions = Scalar("SELECT COUNT(*) FROM (SELECT DISTINCT c.camera_id FROM cameras c JOIN images i ON i.camera_id=c.camera_id WHERE c.width<=0 OR c.height<=0 OR c.params IS NULL OR length(c.params)=0);");
        long invalidCameraParameterBlob = Scalar("SELECT COUNT(*) FROM (SELECT DISTINCT c.camera_id FROM cameras c JOIN images i ON i.camera_id=c.camera_id WHERE c.params IS NULL OR length(c.params)%8<>0);");

        if (imageCount != expectedImages || missingCameras != 0 ||
            missingFrameLinks != 0 || cameraSensorMismatches != 0 || orphanCameraFrameData != 0 ||
            emptyFrames != 0 || orphanRigs != 0 || invalidCameraDimensions != 0 ||
            invalidCameraParameterBlob != 0 || frameData != imageCount)
            throw new InvalidDataException(
                $"COLMAP 4.1.1 isolated database QA failed: images={imageCount}/{expectedImages}, " +
                $"missingCameras={missingCameras}, cameraFrameData={frameData}, missingFrameLinks={missingFrameLinks}, " +
                $"cameraSensorMismatches={cameraSensorMismatches}, orphanCameraFrameData={orphanCameraFrameData}, emptyFrames={emptyFrames}, orphanRigs={orphanRigs}, " +
                $"invalidCameraDimensions={invalidCameraDimensions}, invalidCameraParameterBlob={invalidCameraParameterBlob}.");

        var cameraRows = new List<object>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = @"
SELECT c.camera_id, c.model, c.width, c.height, c.params, c.prior_focal_length,
       COUNT(i.image_id)
FROM cameras c JOIN images i ON i.camera_id=c.camera_id
GROUP BY c.camera_id, c.model, c.width, c.height, c.params, c.prior_focal_length
ORDER BY c.camera_id;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cameraRows.Add(new
                {
                    cameraId = reader.GetInt64(0), modelId = reader.GetInt64(1),
                    width = reader.GetInt64(2), height = reader.GetInt64(3),
                    parameterBytes = ((byte[])reader["params"]).Length,
                    parameterValues = Enumerable.Range(0, ((byte[])reader["params"]).Length / sizeof(double))
                        .Select(index => BitConverter.ToDouble((byte[])reader["params"], index * sizeof(double))).ToArray(),
                    priorFocalLength = reader.GetInt64(5) != 0,
                    images = reader.GetInt64(6)
                });
            }
        }

        string qaPath = Path.Combine(Path.GetDirectoryName(databasePath)!,
            "HCE600_SELECTED_BLOCK_DATABASE_QA.json");
        var qa = new
        {
            schema = "COLMAP 4.1.1",
            databasePath,
            images = imageCount,
            referencedCameras = cameraCount,
            camerasWithPriorFocalLength = camerasWithPrior,
            frames,
            cameraFrameData = frameData,
            rigs,
            rigSensors,
            missingCameras,
            missingFrameLinks,
            cameraSensorMismatches,
            orphanCameraFrameData,
            emptyFrames,
            orphanRigs,
            invalidCameraDimensions,
            invalidCameraParameterBlob,
            cameraRows
        };
        File.WriteAllText(qaPath, JsonSerializer.Serialize(qa,
            new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void VerifyRecordedPath(JsonElement json, string property, string expectedPath,
        string artifactDirectory)
    {
        string recorded = RequiredString(json, property).Trim().Trim('"');
        string normalizedRecorded = recorded.Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);
        string resolvedRecorded;
        try
        {
            // QA files may store absolute paths or paths relative to the graph artifact folder.
            // Resolve relative paths against the folder containing HCE600_INTER_TASK_GRAPH_QA.json,
            // not the application's current working directory.
            resolvedRecorded = Path.GetFullPath(normalizedRecorded, Path.GetFullPath(artifactDirectory));
        }
        catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException ||
                                   ex is PathTooLongException)
        {
            throw new InvalidDataException("Inter-task graph QA contains an invalid path: " + property + ".", ex);
        }

        string normalizedExpected = Path.GetFullPath(expectedPath);
        // Legacy night runs recorded the candidate-pairs artifact as pairs.txt.
        // Accept this one historical name only when it resolves directly inside the
        // graph directory and the referenced file is present. All other QA paths
        // continue to require an exact canonical-path match.
        string legacyPairsPath = Path.GetFullPath(Path.Combine(artifactDirectory, "pairs.txt"));
        if (property.Equals("candidatePairsFile", StringComparison.Ordinal) &&
            resolvedRecorded.Equals(legacyPairsPath, StringComparison.OrdinalIgnoreCase) &&
            File.Exists(legacyPairsPath))
            return;

        if (!resolvedRecorded.Equals(normalizedExpected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Inter-task graph QA path mismatch: " + property +
                " (recorded: " + recorded + "; expected: " + normalizedExpected + ").");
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

    private static List<string> ReadDatabaseImageNames(
        string databasePath, Action<string>? progress = null, string? displayName = null)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath),
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 5
        };
        using var connection = new SqliteConnection(builder.ToString());
        connection.Open();

        // The interactive preflight must not run PRAGMA quick_check here: it scans every
        // database page and was repeated for every task DB plus database.db. On large
        // COLMAP databases this turns a lightweight inventory into minutes of disk I/O.
        // Validate that the expected table exists, then perform the required indexed
        // image-record comparison. A full integrity scan belongs in a separate,
        // explicitly requested maintenance/diagnostic operation.
        using (var schema = connection.CreateCommand())
        {
            schema.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name='images' LIMIT 1;";
            if (schema.ExecuteScalar() is null)
                throw new InvalidDataException("SQLite images table is missing in " + databasePath);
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
            if (names.Count % 5000 == 0)
                progress?.Invoke($"{displayName ?? Path.GetFileName(databasePath)}: прочитано image records {names.Count:N0}…");
        }
        progress?.Invoke($"{displayName ?? Path.GetFileName(databasePath)}: image records проверены ({names.Count:N0}).");
        return names;
    }
}
