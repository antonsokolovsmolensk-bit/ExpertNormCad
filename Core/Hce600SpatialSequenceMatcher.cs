using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Core;

/// <summary>Builds COLMAP custom image pairs from pass order and local E/N/H only.</summary>
public static class Hce600SpatialSequenceMatcher
{
    public const int SequenceWindow = 15;
    public const double SpatialRadiusMeters = 30.0;
    public const double MaximumHeightDifferenceMeters = 4.0;

    public sealed record Result(bool Success, int ImageCount, int PositionedImages,
        int SequencePairs, int SpatialPairs, int TotalPairs, string Message);
    private sealed record Position(double E, double N, double H);

    public static Result WriteMatchList(string taskDirectory, IReadOnlyList<string> images, string matchListPath)
    {
        ArgumentNullException.ThrowIfNull(images);
        if (images.Count < 2) return new(false, images.Count, 0, 0, 0, 0, "Недостаточно кадров.");
        string sidecar = Path.Combine(taskDirectory, "posFile_NE.txt");
        if (!File.Exists(sidecar)) return new(false, images.Count, 0, 0, 0, 0, "posFile_NE.txt отсутствует.");
        var parsed = FieldPosNeFileParser.Parse(File.ReadAllText(sidecar));
        if (parsed.Errors.Count > 0) return new(false, images.Count, 0, 0, 0, 0,
            "Ошибка posFile_NE.txt: " + string.Join("; ", parsed.Errors));

        var rows = parsed.Records.Where(x => !string.IsNullOrWhiteSpace(x.ImageName))
            .GroupBy(x => Path.GetFileName(x.ImageName!.Trim()), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count() == 1 ? g.Single() : null, StringComparer.OrdinalIgnoreCase);
        var names = new string[images.Count];
        var positions = new Position[images.Count];
        for (int i = 0; i < images.Count; i++)
        {
            string full = Path.GetFullPath(images[i]);
            string relative = Path.GetRelativePath(taskDirectory, full);
            if (Path.IsPathRooted(relative) || relative == ".." ||
                relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                return new(false, images.Count, i, 0, 0, 0, "Кадр вне ImageTask: " + images[i]);
            names[i] = relative.Replace('\\', '/');
            if (!rows.TryGetValue(Path.GetFileName(full), out FieldPosNeFileRecord? row) ||
                row is null || !row.Easting.HasValue || !row.Northing.HasValue || !row.Elevation.HasValue ||
                !double.IsFinite(row.Easting.Value) || !double.IsFinite(row.Northing.Value) ||
                !double.IsFinite(row.Elevation.Value))
                return new(false, images.Count, i, 0, 0, 0,
                    "Нет однозначных конечных E/N/H для " + Path.GetFileName(full) +
                    "; стандартный COLMAP matching сохранён.");
            positions[i] = new(row.Easting.Value, row.Northing.Value, row.Elevation.Value);
        }

        var pairs = new HashSet<long>();
        int sequencePairs = 0, spatialPairs = 0;
        for (int i = 0; i < images.Count; i++)
            for (int j = i + 1; j <= Math.Min(images.Count - 1, i + SequenceWindow); j++)
                if (pairs.Add(PairKey(i, j))) sequencePairs++;

        var grid = new Dictionary<(int E, int N), List<int>>();
        for (int i = 0; i < positions.Length; i++)
        {
            Position p = positions[i];
            int ce = (int)Math.Floor(p.E / SpatialRadiusMeters);
            int cn = (int)Math.Floor(p.N / SpatialRadiusMeters);
            for (int de = -1; de <= 1; de++)
            for (int dn = -1; dn <= 1; dn++)
            {
                if (!grid.TryGetValue((ce + de, cn + dn), out var candidates)) continue;
                foreach (int j in candidates)
                {
                    Position q = positions[j];
                    double e = p.E - q.E, n = p.N - q.N;
                    if (Math.Abs(p.H - q.H) <= MaximumHeightDifferenceMeters &&
                        e * e + n * n <= SpatialRadiusMeters * SpatialRadiusMeters &&
                        pairs.Add(PairKey(j, i))) spatialPairs++;
                }
            }
            if (!grid.TryGetValue((ce, cn), out var bucket)) grid[(ce, cn)] = bucket = new();
            bucket.Add(i);
        }
        if (pairs.Count == 0) return new(false, images.Count, positions.Length, sequencePairs,
            spatialPairs, 0, "Список пар пуст; стандартный COLMAP matching сохранён.");

        string path = Path.GetFullPath(matchListPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
        foreach (long key in pairs.OrderBy(x => x))
        {
            int a = (int)(key >> 32), b = (int)(key & 0xffffffff);
            writer.Write(names[a]); writer.Write(' '); writer.WriteLine(names[b]);
        }
        return new(true, images.Count, positions.Length, sequencePairs, spatialPairs, pairs.Count,
            $"Spatial + Sequence: sequence={sequencePairs}; spatial={spatialPairs}; total={pairs.Count}.");
    }

    private static long PairKey(int a, int b) => ((long)a << 32) | (uint)b;
}
