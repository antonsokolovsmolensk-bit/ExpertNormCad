using System;
using System.Globalization;
using System.IO;
using System.Linq;

namespace ExpertNormCAD.Core;

/// <summary>
/// Locates an existing pooled Global Graph run without creating, changing, or deleting anything.
/// A run is eligible only when its v2 queue manifest is present.
/// </summary>
public static class Hce600PooledRunLocator
{
    public static string? FindLatestExistingRun(string resultsDirectory)
    {
        if (string.IsNullOrWhiteSpace(resultsDirectory))
            throw new ArgumentException("HCE600 results directory is required.", nameof(resultsDirectory));

        string parent = Path.GetFullPath(resultsDirectory);
        if (!Directory.Exists(parent))
            return null;

        return Directory.GetDirectories(parent, "HCE600_Stitch_Pooled_GLOBAL_*", SearchOption.TopDirectoryOnly)
            .Select(path => new DirectoryInfo(path))
            .Where(directory =>
                File.Exists(Hce600PooledManifestStore.GetPath(directory.FullName)))
            .OrderByDescending(directory => GetRunTimestamp(directory.Name))
            .ThenByDescending(directory => directory.LastWriteTimeUtc)
            .Select(directory => directory.FullName)
            .FirstOrDefault();
    }

    public static string? FindLatestExistingRunForObject(string sourceRoot)
    {
        if (string.IsNullOrWhiteSpace(sourceRoot))
            throw new ArgumentException("HCE600 source directory is required.", nameof(sourceRoot));

        string source = Path.GetFullPath(sourceRoot);
        string parent = Directory.GetParent(source)?.FullName
            ?? throw new InvalidOperationException("HCE600 source directory has no parent.");
        string results = Path.Combine(parent, new DirectoryInfo(source).Name + "_ExpertNormCAD_Results");
        return FindLatestExistingRun(results);
    }

    public static string GetDefaultPooledRootForObject(string sourceRoot)
    {
        if (string.IsNullOrWhiteSpace(sourceRoot))
            throw new ArgumentException("HCE600 source directory is required.", nameof(sourceRoot));

        string source = Path.GetFullPath(sourceRoot);
        string parent = Directory.GetParent(source)?.FullName
            ?? throw new InvalidOperationException("HCE600 source directory has no parent.");
        return Path.Combine(parent, new DirectoryInfo(source).Name + "_ExpertNormCAD_Results",
            "HCE600_Stitch_Pooled");
    }

    private static DateTime GetRunTimestamp(string directoryName)
    {
        const string prefix = "HCE600_Stitch_Pooled_GLOBAL_";
        if (directoryName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
            DateTime.TryParseExact(directoryName.Substring(prefix.Length), "yyyyMMdd_HHmmss_fff",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out DateTime timestamp))
            return timestamp;

        return DateTime.MinValue;
    }
}
