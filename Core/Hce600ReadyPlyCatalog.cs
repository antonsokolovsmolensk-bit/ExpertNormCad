using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ExpertNormCAD.Core;

/// <summary>One read-friendly index of every completed HCE600 PLY product for an object.</summary>
public static class Hce600ReadyPlyCatalog
{
    public const string DirectoryName = "00_ГОТОВЫЕ_3D_PLY";
    public enum ProductKind { WorkingMsk25, AnchorCandidate, OverviewLocal }

    public static string GetDirectory(string objectResultsRoot)
    {
        if (string.IsNullOrWhiteSpace(objectResultsRoot))
            throw new ArgumentException("Object results root is required.", nameof(objectResultsRoot));
        return Path.Combine(Path.GetFullPath(objectResultsRoot), DirectoryName);
    }

    public static string PublishBlockProduct(string objectResultsRoot, int blockNumber,
        ProductKind kind, string sourcePly)
    {
        if (blockNumber < 1) throw new ArgumentOutOfRangeException(nameof(blockNumber));
        if (string.IsNullOrWhiteSpace(sourcePly) || !File.Exists(sourcePly))
            throw new FileNotFoundException("Готовый PLY для каталога продуктов не найден.", sourcePly);
        string name = kind switch
        {
            ProductKind.WorkingMsk25 => $"Блок_{blockNumber:D4}_МСК25_РАБОЧИЙ.ply",
            ProductKind.AnchorCandidate => $"Блок_{blockNumber:D4}_ПОСАДКА_НА_ТОЧКИ.ply",
            ProductKind.OverviewLocal => $"Блок_{blockNumber:D4}_ОБЗОРНЫЙ_ЛОКАЛЬНЫЙ.ply",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        return CopyProduct(objectResultsRoot, sourcePly, name);
    }

    public static void PublishBlockProducts(string objectResultsRoot, int blockNumber,
        string? workingPly, string? anchorCandidatePly, string? overviewPly)
    {
        if (!string.IsNullOrWhiteSpace(workingPly))
            PublishBlockProduct(objectResultsRoot, blockNumber, ProductKind.WorkingMsk25, workingPly);
        if (!string.IsNullOrWhiteSpace(anchorCandidatePly))
            PublishBlockProduct(objectResultsRoot, blockNumber, ProductKind.AnchorCandidate, anchorCandidatePly);
        if (!string.IsNullOrWhiteSpace(overviewPly))
            PublishBlockProduct(objectResultsRoot, blockNumber, ProductKind.OverviewLocal, overviewPly);
    }

    public static string PublishMergedCloud(string objectResultsRoot, string sourcePly) =>
        CopyProduct(objectResultsRoot, sourcePly, "Сводное_облако_МСК25.ply");

    public static IReadOnlyList<string> List(string objectResultsRoot)
    {
        string directory = GetDirectory(objectResultsRoot);
        return Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*.ply", SearchOption.TopDirectoryOnly)
                .OrderBy(Path.GetFileName, StringComparer.CurrentCultureIgnoreCase).ToArray()
            : Array.Empty<string>();
    }

    /// <summary>
    /// Resolves either an object-results root or a HCE600 processing/run directory
    /// to the object-level results folder that owns 00_ГОТОВЫЕ_3D_PLY.
    /// </summary>
    public static string ResolveObjectResultsRoot(string processingOutputRoot)
    {
        if (string.IsNullOrWhiteSpace(processingOutputRoot))
            throw new ArgumentException("Processing output root is required.", nameof(processingOutputRoot));
        string fullPath = Path.GetFullPath(processingOutputRoot);
        var directory = new DirectoryInfo(fullPath);
        for (DirectoryInfo? current = directory; current != null; current = current.Parent)
        {
            if (current.Name.Equals("HCE600_Stitch_Current", StringComparison.OrdinalIgnoreCase) ||
                current.Name.StartsWith("HCE600_Stitch_Pooled", StringComparison.OrdinalIgnoreCase))
                return current.Parent?.FullName ?? current.FullName;
            if (current.Name.Equals("01_РЕЗУЛЬТАТЫ", StringComparison.OrdinalIgnoreCase))
            {
                DirectoryInfo? processingRoot = current.Parent;
                if (processingRoot is not null &&
                    (processingRoot.Name.Equals("HCE600_Stitch_Current", StringComparison.OrdinalIgnoreCase) ||
                     processingRoot.Name.StartsWith("HCE600_Stitch_Pooled", StringComparison.OrdinalIgnoreCase)))
                    return processingRoot.Parent?.FullName ?? processingRoot.FullName;
                return processingRoot?.FullName ?? current.FullName;
            }
        }
        return fullPath;
    }

    public static string? TryFindObjectResultsRoot(string productPath)
    {
        if (string.IsNullOrWhiteSpace(productPath)) return null;
        DirectoryInfo? directory = new FileInfo(Path.GetFullPath(productPath)).Directory;
        while (directory != null)
        {
            if (string.Equals(directory.Name, "01_РЕЗУЛЬТАТЫ", StringComparison.OrdinalIgnoreCase))
            {
                string? processingRoot = directory.Parent?.FullName;
                return string.IsNullOrWhiteSpace(processingRoot)
                    ? null
                    : ResolveObjectResultsRoot(processingRoot);
            }
            directory = directory.Parent;
        }
        return null;
    }

    private static string CopyProduct(string objectResultsRoot, string sourcePly, string fileName)
    {
        if (!File.Exists(sourcePly)) throw new FileNotFoundException("Источник PLY не найден.", sourcePly);
        string directory = GetDirectory(objectResultsRoot);
        Directory.CreateDirectory(directory);
        string destination = Path.Combine(directory, fileName);
        string fullSource = Path.GetFullPath(sourcePly);
        if (!string.Equals(fullSource, destination, StringComparison.OrdinalIgnoreCase))
        {
            string temporary = destination + ".tmp";
            try
            {
                File.Copy(fullSource, temporary, overwrite: true);
                File.Move(temporary, destination, overwrite: true);
                string sourceMetadata = Path.ChangeExtension(fullSource, ".json");
                if (File.Exists(sourceMetadata))
                    File.Copy(sourceMetadata, Path.ChangeExtension(destination, ".json"), overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        return destination;
    }
}
