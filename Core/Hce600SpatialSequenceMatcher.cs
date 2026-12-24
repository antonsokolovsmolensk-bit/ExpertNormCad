using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Core;

/// <summary>Builds bounded COLMAP custom image pairs from pass order and local E/N/H only.</summary>
public static class Hce600SpatialSequenceMatcher
{
    public const int SequenceWindow = 15;
    public const double SpatialRadiusMeters = 30.0;
    public const double MaximumHeightDifferenceMeters = 4.0;
    public const int MaximumSpatialNeighborsPerFrame = 30;

    public sealed record Result(bool Success, int ImageCount, int PositionedImages,
        int SequencePairs, int SpatialPairs, int TotalPairs, string Message)
    {
        public int MaxSpatialNeighborsPerFrameObserved { get; init; }
    }

    private sealed record Position(double E, double N, double H, double? Yaw);
    private sealed record SpatialCandidate(int A, int B, double DistanceSquared, double HeightDifference, double YawDifference);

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
            positions[i] = new(row.Easting.Value, row.Northing.Value, row.Elevation.Value, row.Yaw);
        }

        var pairs = new HashSet<long>();
        int sequencePairs = 0, spatialPairs = 0;
        for (int i = 0; i < images.Count; i++)
            for (int j = i + 1; j <= Math.Min(images.Count - 1, i + SequenceWindow); j++)
                if (pairs.Add(PairKey(i, j))) sequencePairs++;

        var grid = new Dictionary<(int E, int N), List<int>>();
        var candidates = new List<SpatialCandidate>(Math.Min(images.Count * MaximumSpatialNeighborsPerFrame, 250_000));
        var candidateKeys = new HashSet<long>();
        for (int i = 0; i < positions.Length; i++)
        {
            Position p = positions[i];
            int ce = (int)Math.Floor(p.E / SpatialRadiusMeters);
            int cn = (int)Math.Floor(p.N / SpatialRadiusMeters);
            var nearest = new List<SpatialCandidate>();
            for (int de = -1; de <= 1; de++)
            for (int dn = -1; dn <= 1; dn++)
            {
                if (!grid.TryGetValue((ce + de, cn + dn), out var bucket)) continue;
                foreach (int j in bucket)
                {
                    Position q = positions[j];
                    double e = p.E - q.E, n = p.N - q.N;
                    double distanceSquared = e * e + n * n;
                    if (Math.Abs(p.H - q.H) > MaximumHeightDifferenceMeters ||
                        distanceSquared > SpatialRadiusMeters * SpatialRadiusMeters)
                        continue;
                    nearest.Add(new SpatialCandidate(j, i, distanceSquared, Math.Abs(p.H - q.H), YawDifference(p.Yaw, q.Yaw)));
                }
            }

            foreach (SpatialCandidate candidate in nearest
                .Where(x => !pairs.Contains(PairKey(x.A, x.B)))
                .OrderBy(x => x.DistanceSquared)
                .ThenBy(x => x.HeightDifference)
                .ThenBy(x => x.YawDifference)
                .ThenBy(x => x.A)
                .Take(MaximumSpatialNeighborsPerFrame))
            {
                long key = PairKey(candidate.A, candidate.B);
                // The ±15 sequence graph is independent and never consumes spatial slots.
                if (candidateKeys.Add(key)) candidates.Add(candidate);
            }

            if (!grid.TryGetValue((ce, cn), out var cell)) grid[(ce, cn)] = cell = new();
            cell.Add(i);
        }

        candidates.Sort((a, b) =>
        {
            int byDistance = a.DistanceSquared.CompareTo(b.DistanceSquared);
            if (byDistance != 0) return byDistance;
            int byHeight = a.HeightDifference.CompareTo(b.HeightDifference);
            if (byHeight != 0) return byHeight;
            int byYaw = a.YawDifference.CompareTo(b.YawDifference);
            if (byYaw != 0) return byYaw;
            int byA = a.A.CompareTo(b.A);
            return byA != 0 ? byA : a.B.CompareTo(b.B);
        });

        var spatialDegree = new int[images.Count];
        foreach (SpatialCandidate candidate in candidates)
        {
            if (spatialDegree[candidate.A] >= MaximumSpatialNeighborsPerFrame ||
                spatialDegree[candidate.B] >= MaximumSpatialNeighborsPerFrame)
                continue;
            spatialDegree[candidate.A]++;
            spatialDegree[candidate.B]++;
            if (pairs.Add(PairKey(candidate.A, candidate.B))) spatialPairs++;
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
        int maxSpatialDegree = spatialDegree.Length == 0 ? 0 : spatialDegree.Max();
        return new(true, images.Count, positions.Length, sequencePairs, spatialPairs, pairs.Count,
            $"Spatial + Sequence: sequence={sequencePairs}; spatial={spatialPairs}; maxSpatialNeighborsPerFrame={maxSpatialDegree}/{MaximumSpatialNeighborsPerFrame}; candidates={candidates.Count}.")
        { MaxSpatialNeighborsPerFrameObserved = maxSpatialDegree };
    }

    private static double YawDifference(double? a, double? b)
    {
        if (!a.HasValue || !b.HasValue || !double.IsFinite(a.Value) || !double.IsFinite(b.Value))
            return 0;
        double delta = Math.Abs((a.Value - b.Value) % 360.0);
        return Math.Min(delta, 360.0 - delta);
    }

    private static long PairKey(int a, int b) => ((long)a << 32) | (uint)b;
}
