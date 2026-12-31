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
/// Creates a verified, versioned snapshot of selected-block dense products before a forced rerun.
/// Only explicitly approved artifact roots are traversed; reparse points and path escapes fail closed.
/// </summary>
public static class Hce600SelectedBlockArtifactArchive
{
    private sealed record Entry(string RelativePath, long Length, string Sha256);
    private sealed record Manifest(int SchemaVersion, string BlockKey, DateTime CreatedUtc,
        string SourceWorkspace, IReadOnlyList<Entry> Files);

    private static readonly string[] ApprovedDirectories =
        { "openmvs", "sparse", "mesh", "georeference", "dense" };
    private static readonly string[] ApprovedFiles =
        { "HCE600_POSE_PRIORS_REPORT.csv", "HCE600_MAPPER_PROFILE.json",
          "HCE600_SPARSE_MODEL_QA.json", "HCE600_GEOREFERENCE_QA.json",
          "HCE600_GEOREFERENCE_MANIFEST.json" };

    public static string CreateAndVerify(string outputRoot, string blockKey, string workspace,
        string? backupBaseDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(blockKey)) throw new ArgumentException("Block key is required.", nameof(blockKey));
        string root = Path.GetFullPath(outputRoot);
        string runsRoot = Path.GetFullPath(Path.Combine(root, "_SELECTED_BLOCK_RUNS"));
        string source = Path.GetFullPath(workspace);
        EnsureInside(source, runsRoot, "source workspace");
        RejectReparsePath(source, runsRoot);
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException(source);

        string backupRoot = Path.GetFullPath(backupBaseDirectory ??
            Path.Combine(root, "_SELECTED_BLOCK_BACKUPS"));
        EnsureOutside(backupRoot, runsRoot);
        RejectReparsePath(backupRoot, Path.GetPathRoot(backupRoot)!);
        Directory.CreateDirectory(backupRoot);
        RejectReparsePath(backupRoot, Path.GetPathRoot(backupRoot)!);
        string blockFolder = Path.Combine(backupRoot, SafeName(blockKey));
        RejectReparsePath(blockFolder, backupRoot);
        Directory.CreateDirectory(blockFolder);
        RejectReparsePath(blockFolder, backupRoot);
        string version = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture)
            + "_" + Guid.NewGuid().ToString("N")[..8];
        string destination = Path.Combine(blockFolder, version);
        RejectReparsePath(destination, blockFolder);
        Directory.CreateDirectory(destination);
        RejectReparsePath(destination, blockFolder);

        var entries = new List<Entry>();
        foreach (string directory in ApprovedDirectories)
        {
            string from = Path.Combine(source, directory);
            if (!Directory.Exists(from)) continue;
            CopyTree(from, Path.Combine(destination, directory), source, entries);
        }
        foreach (string file in ApprovedFiles)
        {
            string from = Path.Combine(source, file);
            if (!File.Exists(from)) continue;
            RejectReparseFile(from, source);
            CopyFile(from, Path.Combine(destination, file), file, entries);
        }
        if (entries.Count == 0)
            throw new InvalidDataException("No approved dense/mesh/georeference artifacts were found; force-rebuild is refused.");

        var manifest = new Manifest(1, blockKey, DateTime.UtcNow, source, entries);
        string manifestPath = Path.Combine(destination, "manifest.sha256.json");
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest,
            new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        Verify(destination, manifestPath);
        return destination;
    }

    public static void Verify(string archiveDirectory, string manifestPath)
    {
        string archive = Path.GetFullPath(archiveDirectory);
        string manifestFull = Path.GetFullPath(manifestPath);
        EnsureInside(manifestFull, archive, "archive manifest");
        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(manifestFull))
            ?? throw new InvalidDataException("Backup manifest is empty.");
        if (manifest.SchemaVersion != 1 || manifest.Files.Count == 0)
            throw new InvalidDataException("Backup manifest schema or file list is invalid.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Entry entry in manifest.Files)
        {
            string relative = entry.RelativePath.Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(relative) || relative.StartsWith("/", StringComparison.Ordinal) ||
                relative.Split('/').Any(x => x == "." || x == "..") || !seen.Add(relative))
                throw new InvalidDataException("Backup manifest contains an unsafe or duplicate path.");
            string path = Path.GetFullPath(Path.Combine(archive, relative.Replace('/', Path.DirectorySeparatorChar)));
            EnsureInside(path, archive, "backup artifact");
            RejectReparsePath(path, archive);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != entry.Length)
                throw new InvalidDataException("Backup artifact is missing or has changed length: " + relative);
            using var stream = File.OpenRead(path);
            string hash = Convert.ToHexString(SHA256.HashData(stream));
            if (!string.Equals(hash, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Backup SHA-256 verification failed: " + relative);
        }
    }

    private static void CopyTree(string source, string destination, string root, List<Entry> entries)
    {
        RejectReparsePath(source, root);
        Directory.CreateDirectory(destination);
        foreach (string directory in Directory.EnumerateDirectories(source, "*", SearchOption.TopDirectoryOnly))
        {
            RejectReparsePath(directory, root);
            CopyTree(directory, Path.Combine(destination, Path.GetFileName(directory)), root, entries);
        }
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.TopDirectoryOnly))
        {
            RejectReparseFile(file, root);
            string relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            CopyFile(file, Path.Combine(destination, Path.GetFileName(file)), relative, entries);
        }
    }

    private static void CopyFile(string source, string destination, string relative, List<Entry> entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            input.CopyTo(output);
        using var verify = File.OpenRead(destination);
        entries.Add(new Entry(relative, new FileInfo(destination).Length,
            Convert.ToHexString(SHA256.HashData(verify))));
    }

    private static void RejectReparseFile(string path, string root)
    {
        var info = new FileInfo(path);
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Backup refuses reparse-point file: " + path);
        EnsureInside(path, root, "backup source file");
    }

    private static void RejectReparsePath(string path, string root)
    {
        string current = Path.GetFullPath(path);
        string fullRoot = Path.GetFullPath(root);
        while (true)
        {
            if (Directory.Exists(current) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Backup refuses reparse-point directory: " + current);
            if (current.Equals(fullRoot, StringComparison.OrdinalIgnoreCase)) return;
            string? parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent)) throw new InvalidOperationException("Backup path escaped approved root.");
            current = parent;
        }
    }

    private static void EnsureInside(string path, string root, string label)
    {
        string full = Path.GetFullPath(path);
        string prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(label + " escapes its approved root.");
    }

    private static void EnsureOutside(string path, string protectedRoot)
    {
        string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string root = Path.GetFullPath(protectedRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (full.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Backup root must be outside selected-block workspaces.");
    }

    private static string SafeName(string value)
    {
        foreach (char ch in Path.GetInvalidFileNameChars()) value = value.Replace(ch, '_');
        return string.IsNullOrWhiteSpace(value) ? "block" : value;
    }
}
