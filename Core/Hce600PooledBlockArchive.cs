using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace ExpertNormCAD.Core;

/// <summary>Read-only pooled workspace snapshot using FileShare.ReadWrite; source is never moved.</summary>
public static class Hce600PooledBlockArchive
{
    public static string CreateAndVerify(string sourceDirectory, string backupRoot, string blockKey,
        IEnumerable<string> additionalFiles)
    {
        string source = Path.GetFullPath(sourceDirectory);
        if (!Directory.Exists(source)) throw new DirectoryNotFoundException(source);
        RejectReparse(source);
        string blockFolder = Path.Combine(Path.GetFullPath(backupRoot), SafeName(blockKey));
        Directory.CreateDirectory(blockFolder);
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) +
            "_" + Guid.NewGuid().ToString("N")[..8];
        string archivePath = Path.Combine(blockFolder, stamp + ".zip");
        var files = new List<(string Source, string Entry)>();
        var pending = new Stack<string>(); pending.Push(source);
        while (pending.Count > 0)
        {
            string dir = pending.Pop(); RejectReparse(dir);
            foreach (string child in Directory.EnumerateDirectories(dir, "*", SearchOption.TopDirectoryOnly))
            { RejectReparse(child); pending.Push(child); }
            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
            { RejectReparse(file); files.Add((file, Path.GetRelativePath(source, file).Replace('\\', '/'))); }
        }
        foreach (string extra in additionalFiles ?? Array.Empty<string>())
        {
            if (!File.Exists(extra)) continue;
            RejectReparse(extra);
            string entry = "previous_results/" + Path.GetFileName(extra);
            if (!files.Any(x => x.Entry.Equals(entry, StringComparison.OrdinalIgnoreCase))) files.Add((extra, entry));
        }
        using (var output = new FileStream(archivePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read))
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create))
        {
            foreach (var item in files.OrderBy(x => x.Entry, StringComparer.OrdinalIgnoreCase))
            {
                var entry = zip.CreateEntry(item.Entry, CompressionLevel.Fastest);
                using var input = new FileStream(item.Source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var target = entry.Open(); input.CopyTo(target);
            }
        }
        Verify(archivePath);
        return archivePath;
    }

    public static void Verify(string archivePath)
    {
        string manifestPath = archivePath + ".sha256.txt";
        var lines = new List<string> { "HCE600_POOLED_BLOCK_BACKUP_ZIP_V1", "Archive=" + Path.GetFileName(archivePath) };
        using (var input = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var zip = new ZipArchive(input, ZipArchiveMode.Read))
        {
            foreach (var entry in zip.Entries.Where(x => !string.IsNullOrEmpty(x.Name)).OrderBy(x => x.FullName, StringComparer.OrdinalIgnoreCase))
            {
                using var stream = entry.Open();
                lines.Add(entry.FullName.Replace('\\', '/') + "|" + entry.Length.ToString(CultureInfo.InvariantCulture) +
                    "|" + Convert.ToHexString(SHA256.HashData(stream)));
            }
        }
        if (lines.Count <= 2) throw new InvalidDataException("Pooled backup ZIP contains no files.");
        File.WriteAllLines(manifestPath, lines, new UTF8Encoding(false));
        var expected = lines.Skip(2).Select(line => line.Split('|')).ToDictionary(x => x[0], StringComparer.OrdinalIgnoreCase);
        using var verifyInput = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var verifyZip = new ZipArchive(verifyInput, ZipArchiveMode.Read);
        foreach (var entry in verifyZip.Entries.Where(x => !string.IsNullOrEmpty(x.Name)))
        {
            if (!expected.TryGetValue(entry.FullName, out string[]? fields))
                throw new InvalidDataException("Unexpected entry in pooled backup ZIP: " + entry.FullName);
            using var stream = entry.Open();
            if (entry.Length != long.Parse(fields[1], CultureInfo.InvariantCulture) ||
                !Convert.ToHexString(SHA256.HashData(stream)).Equals(fields[2], StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Pooled backup ZIP SHA-256 verification failed: " + entry.FullName);
        }
    }

    private static void RejectReparse(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Pooled backup refuses a reparse point: " + path);
    }
    private static string SafeName(string value)
    {
        foreach (char ch in Path.GetInvalidFileNameChars()) value = value.Replace(ch, '_');
        return string.IsNullOrWhiteSpace(value) ? "block" : value;
    }
}
