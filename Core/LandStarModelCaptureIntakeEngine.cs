using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Globalization;
using System.Threading;

namespace ExpertNormCAD.Core
{
    /// <summary>
    /// Read-only inventory of LandStar ModelCapture passes. It preserves task identity,
    /// discovers camera/task/precision/position sidecars and never modifies source data.
    /// </summary>
    public static class LandStarModelCaptureIntakeEngine
    {
        private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".png", ".tif", ".tiff", ".bmp" };

        private static readonly HashSet<string> SidecarNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "camera.txt", "task_info.txt", "precisionCoefficient.txt",
            "posFile.txt", "posFile_NE.txt"
        };

        public static LandStarModelCaptureIntakeReport Inspect(string root, CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                throw new DirectoryNotFoundException("Не найдена выбранная папка LandStar.");

            string fullRoot = Path.GetFullPath(root);
            var report = new LandStarModelCaptureIntakeReport
            {
                RootDirectory = fullRoot,
                StartedUtc = DateTime.UtcNow
            };

            var allDirectories = new List<string>();
            var allFiles = new List<string>();
            var pending = new Stack<string>();
            pending.Push(fullRoot);

            while (pending.Count > 0)
            {
                token.ThrowIfCancellationRequested();
                string directory = pending.Pop();
                allDirectories.Add(directory);
                try
                {
                    foreach (string file in Directory.EnumerateFiles(directory))
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                                allFiles.Add(file);
                        }
                        catch (Exception ex)
                        {
                            report.Warnings.Add(Path.GetRelativePath(fullRoot, file) + ": " + ex.Message);
                        }
                    }

                    foreach (string child in Directory.EnumerateDirectories(directory))
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                                pending.Push(child);
                            else
                                report.SkippedReparseDirectories.Add(Path.GetRelativePath(fullRoot, child));
                        }
                        catch (Exception ex)
                        {
                            report.Warnings.Add(Path.GetRelativePath(fullRoot, child) + ": " + ex.Message);
                        }
                    }
                }
                catch (Exception ex)
                {
                    report.Warnings.Add(Path.GetRelativePath(fullRoot, directory) + ": " + ex.GetType().Name + ": " + ex.Message);
                }
            }

            report.TotalFiles = allFiles.Count;
            report.TotalImageFiles = allFiles.Count(f => ImageExtensions.Contains(Path.GetExtension(f)));
            report.TotalBytes = allFiles.Sum(f => SafeLength(f));

            var taskRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string imageTaskDirectory in allDirectories.Where(d =>
                Path.GetFileName(d).Equals("ImageTask", StringComparison.OrdinalIgnoreCase)))
            {
                token.ThrowIfCancellationRequested();
                string[] children;
                try { children = Directory.GetDirectories(imageTaskDirectory); }
                catch (Exception ex)
                {
                    report.Warnings.Add(Path.GetRelativePath(fullRoot, imageTaskDirectory) + ": " + ex.Message);
                    continue;
                }

                if (children.Length == 0)
                    taskRoots.Add(imageTaskDirectory);
                else
                    foreach (string child in children)
                        taskRoots.Add(child);
            }

            foreach (string taskRoot in taskRoots.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                string prefix = taskRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                var taskFiles = allFiles.Where(f =>
                    f.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();

                var task = new LandStarModelCaptureTask
                {
                    TaskName = Path.GetFileName(taskRoot),
                    RelativeDirectory = Path.GetRelativePath(fullRoot, taskRoot),
                    ImageCount = taskFiles.Count(f => ImageExtensions.Contains(Path.GetExtension(f))),
                    TotalBytes = taskFiles.Sum(SafeLength)
                };

                foreach (string file in taskFiles)
                {
                    string name = Path.GetFileName(file);
                    if (!SidecarNames.Contains(name)) continue;
                    var sidecar = new LandStarModelCaptureSidecar
                    {
                        FileName = name,
                        RelativePath = Path.GetRelativePath(fullRoot, file),
                        SizeBytes = SafeLength(file)
                    };
                    ReadRawPreview(file, sidecar, report.Warnings);
                    task.Sidecars.Add(sidecar);
                }

                // Build a typed task passport from the real sidecars. Keep the two pose
                // coordinate contexts separate and pair frames only inside this task.
                var imageNameCounts = taskFiles
                    .Where(f => ImageExtensions.Contains(Path.GetExtension(f)))
                    .GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

                string? cameraPath = taskFiles.FirstOrDefault(f =>
                    Path.GetFileName(f).Equals("camera.txt", StringComparison.OrdinalIgnoreCase));
                if (cameraPath != null)
                    ParseCameraCalibration(cameraPath, task);

                string? taskInfoPath = taskFiles.FirstOrDefault(f =>
                    Path.GetFileName(f).Equals("task_info.txt", StringComparison.OrdinalIgnoreCase));
                if (taskInfoPath != null)
                    ParseTaskInfo(taskInfoPath, task);

                string? precisionPath = taskFiles.FirstOrDefault(f =>
                    Path.GetFileName(f).Equals("precisionCoefficient.txt", StringComparison.OrdinalIgnoreCase));
                if (precisionPath != null)
                {
                    try { task.PrecisionCoefficientRaw = File.ReadAllText(precisionPath).Trim(); }
                    catch (Exception ex) { task.Warnings.Add("precisionCoefficient.txt: " + ex.Message); }
                }

                string? posPath = taskFiles.FirstOrDefault(f =>
                    Path.GetFileName(f).Equals("posFile.txt", StringComparison.OrdinalIgnoreCase));
                if (posPath != null)
                {
                    try
                    {
                        var parsed = FieldPosFileParser.Parse(File.ReadAllText(posPath));
                        task.GeographicPoseRows = parsed.Records.Count;
                        task.GeographicPoseWarnings.AddRange(parsed.Warnings);
                        task.GeographicPoseErrors.AddRange(parsed.Errors);
                        CountPoseImageMatches(parsed.Records.Select(r => r.ImageName), imageNameCounts,
                            out int matched, out int missing, out int ambiguous);
                        task.GeographicPoseImageMatches = matched;
                        task.GeographicPoseImagesMissing = missing;
                        task.GeographicPoseImagesAmbiguous = ambiguous;
                    }
                    catch (Exception ex) { task.Warnings.Add("posFile.txt: " + ex.Message); }
                }

                string? posNePath = taskFiles.FirstOrDefault(f =>
                    Path.GetFileName(f).Equals("posFile_NE.txt", StringComparison.OrdinalIgnoreCase));
                if (posNePath != null)
                {
                    try
                    {
                        var parsed = FieldPosNeFileParser.Parse(File.ReadAllText(posNePath));
                        task.LocalPoseRows = parsed.Records.Count;
                        task.LocalPoseWarnings.AddRange(parsed.Warnings);
                        task.LocalPoseErrors.AddRange(parsed.Errors);
                        CountPoseImageMatches(parsed.Records.Select(r => r.ImageName), imageNameCounts,
                            out int matched, out int missing, out int ambiguous);
                        task.LocalPoseImageMatches = matched;
                        task.LocalPoseImagesMissing = missing;
                        task.LocalPoseImagesAmbiguous = ambiguous;
                    }
                    catch (Exception ex) { task.Warnings.Add("posFile_NE.txt: " + ex.Message); }
                }

                task.CoordinateContextKey = string.IsNullOrWhiteSpace(task.BaseId) &&
                    string.IsNullOrWhiteSpace(task.CoordinateShiftId)
                    ? "Unresolved"
                    : "base:" + task.BaseId + ";shift:" + task.CoordinateShiftId;

                report.Tasks.Add(task);
            }

            foreach (string file in allFiles.Where(f => SidecarNames.Contains(Path.GetFileName(f))))
            {
                string relative = Path.GetRelativePath(fullRoot, file);
                if (report.Tasks.Any(t => relative.StartsWith(
                    t.RelativeDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                    continue;

                var sidecar = new LandStarModelCaptureSidecar
                {
                    FileName = Path.GetFileName(file),
                    RelativePath = relative,
                    SizeBytes = SafeLength(file)
                };
                ReadRawPreview(file, sidecar, report.Warnings);
                report.ProjectSidecars.Add(sidecar);
            }

            report.CompletedUtc = DateTime.UtcNow;
            return report;
        }

        private static void CountPoseImageMatches(IEnumerable<string?> imageNames,
            IReadOnlyDictionary<string, int> availableImages,
            out int matched, out int missing, out int ambiguous)
        {
            matched = missing = ambiguous = 0;
            foreach (string? raw in imageNames)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                string name = Path.GetFileName(raw.Trim());
                if (!availableImages.TryGetValue(name, out int count)) missing++;
                else if (count != 1) ambiguous++;
                else matched++;
            }
        }

        private static void ParseTaskInfo(string path, LandStarModelCaptureTask task)
        {
            try
            {
                task.TaskInfoRaw = File.ReadAllText(path);
                using var document = JsonDocument.Parse(task.TaskInfoRaw);
                JsonElement root = document.RootElement;
                task.BaseId = ReadJsonScalar(root, "mBaseId");
                task.CoordinateShiftId = ReadJsonScalar(root, "mCorsShiftId");
                task.TaskFid = ReadJsonScalar(root, "mFid");
                task.TaskDisplayName = ReadJsonScalar(root, "mName");
                task.TaskCreateTimeRaw = ReadJsonScalar(root, "mTaskCreateTime");
                task.WorkMode = ReadJsonScalar(root, "mTaskWorkMode");
                task.ComputeWay = ReadJsonScalar(root, "mVrtkComputeWay");
            }
            catch (Exception ex) { task.Warnings.Add("task_info.txt: " + ex.Message); }
        }

        private static string ReadJsonScalar(JsonElement root, string name)
        {
            if (!root.TryGetProperty(name, out JsonElement value)) return string.Empty;
            return value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.ToString();
        }

        private static void ParseCameraCalibration(string path, LandStarModelCaptureTask task)
        {
            try
            {
                foreach (string rawLine in File.ReadLines(path))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                    int split = line.IndexOfAny(new[] { ' ', '\\t', '=', ':' });
                    if (split <= 0) continue;
                    string key = line.Substring(0, split).Trim().ToLowerInvariant();
                    string value = line.Substring(split + 1).Trim();
                    if (key == "sn") task.CameraSerialNumber = value;
                    else if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) &&
                             double.IsFinite(number))
                    {
                        switch (key)
                        {
                            case "width": if (number > 0 && number <= int.MaxValue) task.CameraWidth = (int)number; break;
                            case "height": if (number > 0 && number <= int.MaxValue) task.CameraHeight = (int)number; break;
                            case "fx": task.CameraFx = number; break;
                            case "fy": task.CameraFy = number; break;
                            case "cx": case "px": task.CameraCx = number; break;
                            case "cy": case "py": task.CameraCy = number; break;
                            case "k1": task.CameraK1 = number; break;
                            case "k2": task.CameraK2 = number; break;
                            case "k3": task.CameraK3 = number; break;
                            case "k4": task.CameraK4 = number; break;
                            case "k5": task.CameraK5 = number; break;
                            case "k6": task.CameraK6 = number; break;
                            case "p1": task.CameraP1 = number; break;
                            case "p2": task.CameraP2 = number; break;
                            case "sensorsize": task.CameraSensorSize = number; break;
                            case "focallength": task.CameraFocalLength = number; break;
                        }
                    }
                    else task.Warnings.Add("camera.txt: не распознано значение " + key + "=" + value);
                }
            }
            catch (Exception ex) { task.Warnings.Add("camera.txt: " + ex.Message); }
        }

        private static long SafeLength(string path)
        {
            try { return new FileInfo(path).Length; }
            catch { return 0; }
        }

        private static void ReadRawPreview(string path, LandStarModelCaptureSidecar sidecar, List<string> warnings)
        {
            try
            {
                if (sidecar.SizeBytes > 4 * 1024 * 1024)
                {
                    sidecar.Preview = "[preview skipped: file exceeds 4 MB; source file retained unchanged]";
                    return;
                }

                using var reader = new StreamReader(path, detectEncodingFromByteOrderMarks: true);
                var lines = new List<string>();
                int chars = 0;
                while (lines.Count < 40 && chars < 16000 && reader.ReadLine() is string line)
                {
                    lines.Add(line);
                    chars += line.Length;
                }
                sidecar.Preview = string.Join(Environment.NewLine, lines);
                if (reader.Peek() >= 0)
                    sidecar.Preview += Environment.NewLine + "[preview truncated; original file is not modified]";
            }
            catch (Exception ex)
            {
                warnings.Add(sidecar.RelativePath + ": preview failed: " + ex.Message);
            }
        }
    }

    public sealed class LandStarModelCaptureIntakeReport
    {
        public string RootDirectory { get; set; } = string.Empty;
        public DateTime StartedUtc { get; set; }
        public DateTime? CompletedUtc { get; set; }
        public int TotalFiles { get; set; }
        public int TotalImageFiles { get; set; }
        public long TotalBytes { get; set; }
        public List<LandStarModelCaptureTask> Tasks { get; set; } = new();
        public List<LandStarModelCaptureSidecar> ProjectSidecars { get; set; } = new();
        public List<string> SkippedReparseDirectories { get; set; } = new();
        public List<string> Warnings { get; set; } = new();
    }

    public sealed class LandStarModelCaptureTask
    {
        public string TaskName { get; set; } = string.Empty;
        public string RelativeDirectory { get; set; } = string.Empty;
        public int ImageCount { get; set; }
        public long TotalBytes { get; set; }
        public string BaseId { get; set; } = string.Empty;
        public string CoordinateShiftId { get; set; } = string.Empty;
        public string CoordinateContextKey { get; set; } = "Unresolved";
        public string TaskFid { get; set; } = string.Empty;
        public string TaskDisplayName { get; set; } = string.Empty;
        public string TaskCreateTimeRaw { get; set; } = string.Empty;
        public string WorkMode { get; set; } = string.Empty;
        public string ComputeWay { get; set; } = string.Empty;
        public string TaskInfoRaw { get; set; } = string.Empty;
        public string CameraSerialNumber { get; set; } = string.Empty;
        public int? CameraWidth { get; set; }
        public int? CameraHeight { get; set; }
        public double? CameraFx { get; set; }
        public double? CameraFy { get; set; }
        public double? CameraCx { get; set; }
        public double? CameraCy { get; set; }
        public double? CameraK1 { get; set; }
        public double? CameraK2 { get; set; }
        public double? CameraK3 { get; set; }
        public double? CameraK4 { get; set; }
        public double? CameraK5 { get; set; }
        public double? CameraK6 { get; set; }
        public double? CameraP1 { get; set; }
        public double? CameraP2 { get; set; }
        public double? CameraSensorSize { get; set; }
        public double? CameraFocalLength { get; set; }
        public string PrecisionCoefficientRaw { get; set; } = string.Empty;
        public int GeographicPoseRows { get; set; }
        public int GeographicPoseImageMatches { get; set; }
        public int GeographicPoseImagesMissing { get; set; }
        public int GeographicPoseImagesAmbiguous { get; set; }
        public int LocalPoseRows { get; set; }
        public int LocalPoseImageMatches { get; set; }
        public int LocalPoseImagesMissing { get; set; }
        public int LocalPoseImagesAmbiguous { get; set; }
        public List<string> GeographicPoseWarnings { get; set; } = new();
        public List<string> GeographicPoseErrors { get; set; } = new();
        public List<string> LocalPoseWarnings { get; set; } = new();
        public List<string> LocalPoseErrors { get; set; } = new();
        public List<string> Warnings { get; set; } = new();
        public List<LandStarModelCaptureSidecar> Sidecars { get; set; } = new();
    }

    public sealed class LandStarModelCaptureSidecar
    {
        public string FileName { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public long SizeBytes { get; set; }
        public string Preview { get; set; } = string.Empty;
    }
}
