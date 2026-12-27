using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ExpertNormCAD.Core;

/// <summary>
/// Immutable bridge between source ImageTask paths, collision-free COLMAP image names,
/// and the task-namespaced identity used by the pooled planner.
/// </summary>
public sealed class Hce600PooledFrameNamespace
{
    public sealed record Binding(
        string FrameKey,
        string TaskName,
        string RelativePath,
        string SourcePath,
        string ColmapImageName);

    public sealed record LocalControl(
        string FrameKey,
        double? Easting,
        double? Northing,
        double? Elevation,
        double? Yaw,
        int SourceLine);

    public sealed record LocalControlResult(
        IReadOnlyDictionary<string, LocalControl> Controls,
        int Matched,
        int Missing,
        int Ambiguous,
        IReadOnlyList<string> Warnings);

    private readonly Dictionary<string, Binding> _byColmapName;
    private readonly Dictionary<string, Binding> _byFrameKey;
    private readonly Binding[] _orderedBindings;

    private Hce600PooledFrameNamespace(IEnumerable<Binding> bindings)
    {
        _byColmapName = new Dictionary<string, Binding>(StringComparer.OrdinalIgnoreCase);
        _byFrameKey = new Dictionary<string, Binding>(StringComparer.OrdinalIgnoreCase);
        _orderedBindings = bindings.ToArray();
        foreach (Binding binding in _orderedBindings)
        {
            if (!_byColmapName.TryAdd(Normalize(binding.ColmapImageName), binding))
                throw new InvalidDataException("COLMAP image-name collision: " + binding.ColmapImageName);
            if (!_byFrameKey.TryAdd(binding.FrameKey, binding))
                throw new InvalidDataException("Duplicate pooled frame key: " + binding.FrameKey);
        }
    }

    public IReadOnlyList<Binding> Bindings => _orderedBindings;

    public static Hce600PooledFrameNamespace Create(IEnumerable<Hce600PooledBlockPlanner.Frame> frames)
    {
        ArgumentNullException.ThrowIfNull(frames);
        var bindings = new List<Binding>();
        int sequenceIndex = 0;
        foreach (var frame in frames)
        {
            string key = Hce600PooledBlockPlanner.FrameKey(frame);
            string relative = Normalize(frame.RelativePath);
            if (relative.Length == 0 || relative.Split('/').Any(x => x is "." or ".."))
                throw new InvalidDataException("Unsafe relative image path: " + frame.RelativePath);
            if (!File.Exists(frame.FullPath))
                throw new FileNotFoundException("Pooled source image is missing.", frame.FullPath);

            // A stable task hash prevents equal relative paths/basenames from different
            // ImageTask directories from colliding inside COLMAP's single image_path.
            string uniqueFileName = sequenceIndex.ToString("D6", CultureInfo.InvariantCulture) +
                "_" + Hash(key)[..16] + Path.GetExtension(relative);
            string colmapName = "__hce600_pooled/" + uniqueFileName;
            bindings.Add(new Binding(key, frame.TaskName, relative,
                Path.GetFullPath(frame.FullPath), colmapName));
            sequenceIndex++;
        }
        if (bindings.Select(x => x.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != bindings.Count)
            throw new InvalidDataException("A physical source image is assigned to more than one pooled frame identity.");
        return new Hce600PooledFrameNamespace(bindings);
    }

    public bool TryResolveColmapName(string colmapImageName, out Binding binding) =>
        _byColmapName.TryGetValue(Normalize(colmapImageName), out binding!);

    public IReadOnlyList<string> GetStagedImagePaths(string stagingImageRoot)
    {
        string root = Path.GetFullPath(stagingImageRoot);
        return _orderedBindings.Select(binding => Path.GetFullPath(Path.Combine(root,
                binding.ColmapImageName.Replace('/', Path.DirectorySeparatorChar))))
            .ToArray();
    }

    public bool TryResolveFrameKey(string frameKey, out Binding binding) =>
        _byFrameKey.TryGetValue(frameKey, out binding!);

    public void Materialize(string stagingImageRoot)
    {
        if (string.IsNullOrWhiteSpace(stagingImageRoot))
            throw new ArgumentException("Staging image root is required.", nameof(stagingImageRoot));
        string root = Path.GetFullPath(stagingImageRoot);
        Directory.CreateDirectory(root);
        foreach (Binding binding in _byFrameKey.Values)
        {
            string destination = Path.GetFullPath(Path.Combine(root,
                binding.ColmapImageName.Replace('/', Path.DirectorySeparatorChar)));
            string prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            if (!destination.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("COLMAP staging path escapes its root.");
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (File.Exists(destination))
            {
                if (new FileInfo(destination).Length != new FileInfo(binding.SourcePath).Length ||
                    !File.ReadAllBytes(destination).AsSpan().SequenceEqual(File.ReadAllBytes(binding.SourcePath)))
                    throw new IOException("Refusing to overwrite a different staged image: " + binding.ColmapImageName);
            }
            else File.Copy(binding.SourcePath, destination);
        }
    }

    /// <summary>
    /// Writes a staging-root posFile_NE.txt keyed by collision-free staged basenames.
    /// This lets the existing georeference solver consume pooled controls without ever
    /// matching duplicate source basenames across ImageTask directories.
    /// </summary>
    public Hce600GeoreferenceResult TryGeoreferenceBlock(
        string colmapImagesTxt,
        string stagingImageRoot,
        IReadOnlyDictionary<string, LocalControl> localControls,
        string densePlyPath,
        string outputPlyPath,
        string reportPath,
        Hce600CameraAccuracyOptions? accuracyOptions = null,
        bool writeGeoreferencedPly = true)
    {
        ArgumentNullException.ThrowIfNull(localControls);
        int validControls = localControls.Values.Count(control =>
            control.Easting is double east && control.Northing is double north &&
            control.Elevation is double height && double.IsFinite(east) &&
            double.IsFinite(north) && double.IsFinite(height));
        if (validControls < 6)
            throw new InvalidDataException($"Pooled block has only {validControls} valid RTK E/N/H controls; at least six are required. Cameras without RTK remain in the sparse model and are not auto-excluded.");

        int sidecarRows = WriteLocalNeSidecar(stagingImageRoot, localControls);
        if (sidecarRows < 6)
            throw new InvalidDataException($"Pooled staging posFile_NE.txt contains only {sidecarRows} valid RTK rows; at least six are required. Cameras without RTK remain eligible for dense reconstruction.");

        IReadOnlyList<string> stagedImages = GetStagedImagePaths(stagingImageRoot);
        if (stagedImages.Count != _byFrameKey.Count || stagedImages.Any(path => !File.Exists(path)))
            throw new InvalidDataException($"Pooled staging image inventory mismatch: expected={_byFrameKey.Count}; staged={stagedImages.Count}.");

        return Hce600ColmapGeoreference.TryGeoreferenceBlock(
            colmapImagesTxt, stagedImages, stagingImageRoot,
            densePlyPath, outputPlyPath, reportPath, accuracyOptions, writeGeoreferencedPly);
    }

    /// <summary>
    /// Writes COLMAP model_aligner reference camera centers in local Cartesian E/N/H.
    /// Only cameras present in the selected sparse reconstruction are emitted.
    /// </summary>
    public int WriteModelAlignerReferenceFile(
        string outputPath,
        IReadOnlyDictionary<string, LocalControl> localControls,
        IReadOnlyCollection<string> registeredImageNames)
    {
        ArgumentNullException.ThrowIfNull(localControls);
        ArgumentNullException.ThrowIfNull(registeredImageNames);
        var registered = new HashSet<string>(registeredImageNames.Select(Normalize),
            StringComparer.OrdinalIgnoreCase);
        var lines = new StringBuilder();
        int rows = 0;
        foreach (Binding binding in _byFrameKey.Values.OrderBy(x => x.ColmapImageName, StringComparer.Ordinal))
        {
            if (!registered.Contains(Normalize(binding.ColmapImageName)) ||
                !localControls.TryGetValue(binding.FrameKey, out LocalControl? control))
                continue;
            if (control.Easting is not double east || control.Northing is not double north ||
                control.Elevation is not double height ||
                !double.IsFinite(east) || !double.IsFinite(north) || !double.IsFinite(height))
                continue;
            lines.Append(binding.ColmapImageName).Append(' ')
                .Append(Number(east)).Append(' ')
                .Append(Number(north)).Append(' ')
                .Append(Number(height)).AppendLine();
            rows++;
        }
        string fullPath = Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, lines.ToString(), new UTF8Encoding(false));
        return rows;
    }

    public int WriteLocalNeSidecar(
        string stagingImageRoot,
        IReadOnlyDictionary<string, LocalControl> localControls,
        string? outputPath = null)
    {
        ArgumentNullException.ThrowIfNull(localControls);
        string root = Path.GetFullPath(stagingImageRoot);
        Directory.CreateDirectory(root);
        var csv = new StringBuilder();
        csv.AppendLine("ImgName,Northing,Easting,Elevation,Roll,Pitch,Yaw");
        int rows = 0;
        foreach (Binding binding in _byFrameKey.Values.OrderBy(x => x.ColmapImageName, StringComparer.Ordinal))
        {
            if (!localControls.TryGetValue(binding.FrameKey, out LocalControl? control) ||
                control.Northing is not double north || control.Easting is not double east ||
                control.Elevation is not double height || !double.IsFinite(north) ||
                !double.IsFinite(east) || !double.IsFinite(height))
                continue;
            csv.AppendLine(string.Join(",", new[]
            {
                Csv(Path.GetFileName(binding.ColmapImageName)),
                Number(control.Northing), Number(control.Easting), Number(control.Elevation),
                string.Empty, string.Empty, Number(control.Yaw)
            }));
            rows++;
        }
        string destination = string.IsNullOrWhiteSpace(outputPath)
            ? Path.Combine(root, "posFile_NE.txt") : Path.GetFullPath(outputPath);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        string temporary = destination + ".tmp";
        File.WriteAllText(temporary, csv.ToString(), new UTF8Encoding(false));
        File.Move(temporary, destination, overwrite: true);
        return rows;
    }

    public void WriteManifest(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary = path + ".tmp";
        var payload = new
        {
            schema = "HCE600_POOLED_FRAME_NAMESPACE_V1",
            generatedUtc = DateTime.UtcNow,
            frames = _byFrameKey.Values.OrderBy(x => x.FrameKey, StringComparer.Ordinal)
        };
        File.WriteAllText(temporary, JsonSerializer.Serialize(payload,
            new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>
    /// Reads each task's own posFile_NE.txt and resolves rows to namespaced frames.
    /// Basename fallback is permitted only when unique in both the task's frame set and
    /// that task's coordinate file; duplicate basenames are never guessed.
    /// </summary>
    public LocalControlResult ReadLocalControls(
        IReadOnlyDictionary<string, string> taskDirectories)
    {
        ArgumentNullException.ThrowIfNull(taskDirectories);
        var controls = new Dictionary<string, LocalControl>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        int missing = 0, ambiguous = 0;

        foreach (var taskGroup in _byFrameKey.Values.GroupBy(x => x.TaskName, StringComparer.OrdinalIgnoreCase))
        {
            if (!taskDirectories.TryGetValue(taskGroup.Key, out string? taskDirectory) ||
                string.IsNullOrWhiteSpace(taskDirectory))
                throw new InvalidDataException("Task directory mapping is missing: " + taskGroup.Key);
            string source = Path.Combine(taskDirectory, "posFile_NE.txt");
            if (!File.Exists(source))
            {
                missing += taskGroup.Count();
                warnings.Add(taskGroup.Key + ": posFile_NE.txt отсутствует.");
                continue;
            }

            var parsed = FieldPosNeFileParser.Parse(File.ReadAllText(source));
            warnings.AddRange(parsed.Warnings.Select(x => taskGroup.Key + ": " + x));
            warnings.AddRange(parsed.Errors.Select(x => taskGroup.Key + ": " + x));
            var frames = taskGroup.ToList();
            var records = parsed.Records.Where(x => !string.IsNullOrWhiteSpace(x.ImageName)).ToList();
            var exact = records.GroupBy(x => Normalize(x.ImageName!), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            var frameBasenames = frames.GroupBy(x => Path.GetFileName(x.RelativePath), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            var recordBasenames = records.GroupBy(x => Path.GetFileName(Normalize(x.ImageName!)), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

            foreach (Binding frame in frames)
            {
                FieldPosNeFileRecord? row = null;
                if (exact.TryGetValue(frame.RelativePath, out var exactRows))
                {
                    if (exactRows.Count == 1) row = exactRows[0];
                    else { ambiguous++; continue; }
                }
                else
                {
                    string basename = Path.GetFileName(frame.RelativePath);
                    if (frameBasenames[basename].Count != 1 ||
                        !recordBasenames.TryGetValue(basename, out var candidates) || candidates.Count != 1)
                    {
                        if (recordBasenames.ContainsKey(basename)) ambiguous++;
                        else missing++;
                        continue;
                    }
                    row = candidates[0];
                }

                controls.Add(frame.FrameKey, new LocalControl(frame.FrameKey,
                    row.Easting, row.Northing, row.Elevation, row.Yaw, row.SourceLineNumber));
            }
        }

        return new LocalControlResult(controls, controls.Count, missing, ambiguous, warnings);
    }

    private static string Normalize(string value) => (value ?? string.Empty).Replace('\\', '/').TrimStart('/');
    private static string Number(double? value) => value.HasValue
        ? value.Value.ToString("R", CultureInfo.InvariantCulture) : string.Empty;
    private static string Csv(string value) => "\"" + (value ?? string.Empty).Replace("\"", "\"\"") + "\"";
    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value ?? string.Empty)));
}
