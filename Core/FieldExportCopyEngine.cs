using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace ExpertNormCAD.Core;

/// <summary>
/// Creates a lossless, read-only-source snapshot of a user-selected field export tree.
/// Copies every file extension and preserves relative paths; existing destination files are never overwritten.
/// </summary>
public static class FieldExportCopyEngine
{
    public static FieldExportCopyResult CopyAll(string sourceRoot, string destinationRoot, Action<FieldExportCopyProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceRoot) || !Directory.Exists(sourceRoot))
            throw new DirectoryNotFoundException("Не найдена исходная папка полевой выгрузки.");
        if (string.IsNullOrWhiteSpace(destinationRoot))
            throw new ArgumentException("Не задана папка назначения.", nameof(destinationRoot));

        string source = Path.GetFullPath(sourceRoot);
        string destination = Path.GetFullPath(destinationRoot);
        if (IsSameOrChildPath(source, destination))
            throw new InvalidOperationException("Папка назначения не может находиться внутри исходной выгрузки.");

        var result = new FieldExportCopyResult { SourceRoot = source, DestinationRoot = destination };
        Directory.CreateDirectory(destination);
        var pending = new Stack<string>();
        pending.Push(source);

        while (pending.Count > 0 && !cancellationToken.IsCancellationRequested)
        {
            string current = pending.Pop();
            string relativeDirectory = Path.GetRelativePath(source, current);
            string targetDirectory = relativeDirectory == "." ? destination : Path.Combine(destination, relativeDirectory);
            try
            {
                Directory.CreateDirectory(targetDirectory);
                foreach (string directory in Directory.EnumerateDirectories(current))
                {
                    if (cancellationToken.IsCancellationRequested) break;
                    try
                    {
                        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0)
                            pending.Push(directory);
                        else
                            result.SkippedReparsePoints++;
                    }
                    catch (Exception ex) { result.Errors.Add(directory + " — " + ex.Message); }
                }

                foreach (string file in Directory.EnumerateFiles(current))
                {
                    if (cancellationToken.IsCancellationRequested) break;
                    string relativeFile = Path.GetRelativePath(source, file);
                    string targetFile = Path.Combine(destination, relativeFile);
                    try
                    {
                        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                        {
                            result.SkippedReparsePoints++;
                            continue;
                        }
                        var info = new FileInfo(file);
                        result.TotalFiles++;
                        result.TotalBytes += info.Length;
                        Directory.CreateDirectory(Path.GetDirectoryName(targetFile)!);

                        if (File.Exists(targetFile))
                        {
                            string sourceHash = ComputeSha256(file);
                            string targetHash = ComputeSha256(targetFile);
                            if (string.Equals(sourceHash, targetHash, StringComparison.OrdinalIgnoreCase))
                            {
                                result.AlreadyPresent++;
                                progress?.Invoke(new FieldExportCopyProgress(result, relativeFile));
                                continue;
                            }

                            result.Errors.Add(relativeFile + " — файл назначения уже существует с другим содержимым; исходник не перезаписан.");
                            continue;
                        }

                        File.Copy(file, targetFile, overwrite: false);
                        string copiedHash = ComputeSha256(targetFile);
                        string originalHash = ComputeSha256(file);
                        if (!string.Equals(originalHash, copiedHash, StringComparison.OrdinalIgnoreCase))
                        {
                            File.Delete(targetFile);
                            result.Errors.Add(relativeFile + " — SHA-256 копии не совпал; непроверенная копия удалена.");
                            continue;
                        }

                        File.SetLastWriteTimeUtc(targetFile, info.LastWriteTimeUtc);
                        result.CopiedFiles++;
                        result.CopiedBytes += info.Length;
                        progress?.Invoke(new FieldExportCopyProgress(result, relativeFile));
                    }
                    catch (Exception ex)
                    {
                        result.Errors.Add(relativeFile + " — " + ex.GetType().Name + ": " + ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                result.Errors.Add(relativeDirectory + " — " + ex.GetType().Name + ": " + ex.Message);
            }
        }

        result.WasCancelled = cancellationToken.IsCancellationRequested;
        return result;
    }

    private static string ComputeSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 1024 * 1024, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static bool IsSameOrChildPath(string root, string candidate)
    {
        string relative = Path.GetRelativePath(root, candidate);
        return relative == "." || (!Path.IsPathRooted(relative) &&
            relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal));
    }
}

public sealed class FieldExportCopyResult
{
    public string SourceRoot { get; set; } = string.Empty;
    public string DestinationRoot { get; set; } = string.Empty;
    public int TotalFiles { get; set; }
    public int CopiedFiles { get; set; }
    public int AlreadyPresent { get; set; }
    public int SkippedReparsePoints { get; set; }
    public long TotalBytes { get; set; }
    public long CopiedBytes { get; set; }
    public bool WasCancelled { get; set; }
    public List<string> Errors { get; } = new();
}


public sealed class FieldExportCopyProgress
{
    public FieldExportCopyProgress(FieldExportCopyResult result, string currentRelativePath)
    {
        TotalFiles = result.TotalFiles;
        CopiedFiles = result.CopiedFiles;
        AlreadyPresent = result.AlreadyPresent;
        CopiedBytes = result.CopiedBytes;
        CurrentRelativePath = currentRelativePath;
    }

    public int TotalFiles { get; }
    public int CopiedFiles { get; }
    public int AlreadyPresent { get; }
    public long CopiedBytes { get; }
    public string CurrentRelativePath { get; }
}
