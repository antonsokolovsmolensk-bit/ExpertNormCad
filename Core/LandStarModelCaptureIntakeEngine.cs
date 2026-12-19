using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
