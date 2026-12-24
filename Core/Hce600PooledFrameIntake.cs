using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ExpertNormCAD.Core;

/// <summary>
/// Builds the complete pooled intake from independent ImageTask inventories without
/// altering the existing per-ImageTask discovery or resume path.
/// </summary>
public static class Hce600PooledFrameIntake
{
    public sealed record TaskInput(
        string Name,
        string Directory,
        IReadOnlyList<string> Images,
        string BaseId,
        string CoordinateShiftId);

    public sealed record Result(
        Hce600PooledFrameNamespace Namespace,
        Hce600PooledFrameNamespace.LocalControlResult LocalControls,
        IReadOnlyList<Hce600PooledBlockPlanner.Frame> Frames,
        Hce600PooledBlockPlanner.Plan Plan,
        IReadOnlyList<string> Warnings);

    public static Result Build(
        IEnumerable<TaskInput> taskInputs,
        Hce600PooledBlockPlanner.Options? options = null)
    {
        ArgumentNullException.ThrowIfNull(taskInputs);
        var tasks = taskInputs.ToList();
        if (tasks.Count == 0) throw new InvalidDataException("Pooled intake has no ImageTask inputs.");
        if (tasks.Any(x => string.IsNullOrWhiteSpace(x.Name) ||
            string.IsNullOrWhiteSpace(x.Directory) || string.IsNullOrWhiteSpace(x.BaseId) ||
            string.IsNullOrWhiteSpace(x.CoordinateShiftId)))
            throw new InvalidDataException("Pooled intake requires explicit ImageTask name, directory, BaseId and CoordinateShiftId; unknown coordinate contexts are not pooled.");
        if (tasks.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != tasks.Count)
            throw new InvalidDataException("Pooled intake contains duplicate ImageTask names.");

        var provisional = new List<Hce600PooledBlockPlanner.Frame>();
        var taskDirectories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (TaskInput task in tasks)
        {
            string taskRoot = Path.GetFullPath(task.Directory);
            if (!Directory.Exists(taskRoot)) throw new DirectoryNotFoundException("ImageTask directory is missing: " + taskRoot);
            taskDirectories.Add(task.Name, taskRoot);
            foreach (string image in task.Images)
            {
                string full = Path.GetFullPath(image);
                string prefix = taskRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
                    throw new InvalidDataException("Pooled frame is outside its source ImageTask or missing: " + image);
                string relative = Path.GetRelativePath(taskRoot, full);
                provisional.Add(new Hce600PooledBlockPlanner.Frame(task.Name, relative, full,
                    task.BaseId.Trim(), task.CoordinateShiftId.Trim(), null, null, null, null));
            }
        }

        var namespaceMap = Hce600PooledFrameNamespace.Create(provisional);
        var local = namespaceMap.ReadLocalControls(taskDirectories);
        var missing = new List<string>();
        var completed = new List<Hce600PooledBlockPlanner.Frame>(provisional.Count);
        foreach (var frame in provisional)
        {
            string key = Hce600PooledBlockPlanner.FrameKey(frame);
            if (!local.Controls.TryGetValue(key, out var control) ||
                !control.Easting.HasValue || !control.Northing.HasValue ||
                !control.Elevation.HasValue ||
                !double.IsFinite(control.Easting.Value) || !double.IsFinite(control.Northing.Value) ||
                !double.IsFinite(control.Elevation.Value) ||
                (control.Easting.Value == 0 && control.Northing.Value == 0 && control.Elevation.Value == 0))
            {
                missing.Add(key);
                continue;
            }

            string cameraPath = Path.Combine(taskDirectories[frame.TaskName], "camera.txt");
            string calibrationFingerprint = Hce600CameraCalibration.GetCompatibilityFingerprint(
                cameraPath, frame.TaskName);
            completed.Add(frame with
            {
                E = control.Easting,
                N = control.Northing,
                H = control.Elevation,
                Yaw = control.Yaw.HasValue && double.IsFinite(control.Yaw.Value) ? control.Yaw : null,
                CalibrationFingerprint = calibrationFingerprint
            });
        }
        // Invalid-coordinate images remain in the source registry and diagnostics, but
        // are not admitted to the geometric candidate graph or compute blocks.
        var plan = Hce600PooledBlockPlanner.Build(completed, options);
        var warnings = local.Warnings.ToList();
        if (missing.Count > 0)
            warnings.Add("Excluded from graph planning because finite non-zero E/N/H are missing: " +
                missing.Count + " frames. First keys: " + string.Join(", ", missing.Take(12)));
        warnings.Add("Pooled intake uses local E/N/H/Yaw directly from each ImageTask posFile_NE.txt; no CRS, pole-height or WGS84 correction is applied.");
        warnings.Add("Camera calibration compatibility is included in the pooled coordinate context; missing/invalid calibration is isolated by ImageTask identity.");
        return new Result(namespaceMap, local, completed, plan, warnings);
    }
}
