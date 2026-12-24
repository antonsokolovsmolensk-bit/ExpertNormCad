using System;
using System.Collections.Generic;
using System.IO;

namespace ExpertNormCAD.Core;

public enum Hce600CaptureProfile { GroundHce600, UavDrone }

public static class Hce600CaptureProfileResolver
{
    public static bool IsGroundHce600Source(string? sourceRoot)
    {
        if (string.IsNullOrWhiteSpace(sourceRoot) || !Directory.Exists(sourceRoot)) return false;
        string fullRoot = Path.GetFullPath(sourceRoot);
        string rootName = Path.GetFileName(fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (rootName.Equals("ImageTask", StringComparison.OrdinalIgnoreCase) ||
            rootName.StartsWith("ImageTask_", StringComparison.OrdinalIgnoreCase) ||
            rootName.StartsWith("ImageTask ", StringComparison.OrdinalIgnoreCase)) return true;
        var pending = new Stack<string>();
        pending.Push(fullRoot);
        while (pending.Count > 0)
        {
            string current = pending.Pop();
            if (File.Exists(Path.Combine(current, "posFile_NE.txt"))) return true;
            foreach (string directory in Directory.EnumerateDirectories(current, "*", SearchOption.TopDirectoryOnly))
            {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(directory); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                string name = Path.GetFileName(directory);
                if (name.Equals("ImageTask", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("ImageTask_", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("ImageTask ", StringComparison.OrdinalIgnoreCase)) return true;
                pending.Push(directory);
            }
        }
        return false;
    }

    public static Hce600CaptureProfile Resolve(string? sourceRoot, Hce600CaptureProfile requested) =>
        IsGroundHce600Source(sourceRoot) ? Hce600CaptureProfile.GroundHce600 : requested;
}
