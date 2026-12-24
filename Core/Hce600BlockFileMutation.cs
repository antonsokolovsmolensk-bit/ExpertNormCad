using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace ExpertNormCAD.Core;

/// <summary>
/// Clears Windows file attributes before mutating generated HCE600 block workspaces.
/// Retries short-lived Defender/indexer locks without following reparse points.
/// </summary>
public static class Hce600BlockFileMutation
{
    private const int DefaultAttempts = 3;
    private const int DefaultDelayMilliseconds = 250;

    public static void ExecuteWithAttributeResetRetry(Action operation, params string[] paths)
        => ExecuteWithAttributeResetRetry(operation, (IReadOnlyCollection<string>)paths,
            DefaultAttempts, DefaultDelayMilliseconds);

    public static void ExecuteWithAttributeResetRetry(Action operation,
        IReadOnlyCollection<string> paths, int maxAttempts, int retryDelayMilliseconds)
    {
        if (operation is null) throw new ArgumentNullException(nameof(operation));
        if (paths is null) throw new ArgumentNullException(nameof(paths));
        if (maxAttempts < 1 || maxAttempts > 5) throw new ArgumentOutOfRangeException(nameof(maxAttempts));
        if (retryDelayMilliseconds < 0 || retryDelayMilliseconds > 5000)
            throw new ArgumentOutOfRangeException(nameof(retryDelayMilliseconds));

        for (int attempt = 1; ; attempt++)
        {
            try
            {
                foreach (string path in paths)
                    ResetTreeAttributes(path);
                operation();
                return;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                if (attempt >= maxAttempts) throw;
                if (retryDelayMilliseconds > 0) Thread.Sleep(retryDelayMilliseconds);
            }
        }
    }

    private static void ResetTreeAttributes(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        string fullPath = Path.GetFullPath(path);
        if (File.Exists(fullPath))
        {
            ResetFileAttributes(fullPath);
            return;
        }
        if (!Directory.Exists(fullPath)) return;

        var pending = new Stack<string>();
        pending.Push(fullPath);
        while (pending.Count > 0)
        {
            string directory = pending.Pop();
            ResetFileAttributes(directory);
            foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
                ResetFileAttributes(file);
            foreach (string child in Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly))
                pending.Push(child);
        }
    }

    private static void ResetFileAttributes(string path)
    {
        FileAttributes attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("HCE600 block mutation refuses a reparse point: " + path);
        if (attributes != FileAttributes.Normal)
            File.SetAttributes(path, FileAttributes.Normal);
    }
}
