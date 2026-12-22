using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ExpertNormCAD.Core;

/// <summary>
/// Generates a bounded set of cross-ImageTask candidate pairs from existing per-image
/// position indexes. Coordinates are used for candidate discovery only, never as proof
/// that two images depict the same scene.
/// </summary>
public static class Hce600TaskPairCandidateBuilder
{
    public sealed record ImagePosition(
        string TaskId,
        string ImageName,
        double? LatitudeWgs84,
        double? LongitudeWgs84,
        double? EastingLocal,
        double? NorthingLocal,
        string BaseId,
        string CoordinateShiftId);

    public sealed record CandidatePair(
        string TaskA,
        string ImageA,
        string TaskB,
        string ImageB,
        double? Wgs84DistanceMeters,
        double? LocalDistanceMeters,
        string EvidenceSource);

    public sealed record Result(
        IReadOnlyList<CandidatePair> Pairs,
        int InputImages,
        int ImagesWithWgs84,
        int ImagesWithComparableLocalCoordinates,
        int ImagesWithoutSpatialPosition,
        int CrossTaskCandidatesBeforeLimit);

    private readonly record struct GeoCell(int Lat, int Lon);
    private readonly record struct LocalCell(int East, int North);

    public static Result Build(IEnumerable<ImagePosition> source,
        double wgs84RadiusMeters = 30,
        double localRadiusMeters = 20,
        int maxNeighborsPerImage = 8)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (!double.IsFinite(wgs84RadiusMeters) || wgs84RadiusMeters <= 0 ||
            !double.IsFinite(localRadiusMeters) || localRadiusMeters <= 0 ||
            maxNeighborsPerImage < 1 || maxNeighborsPerImage > 100)
            throw new ArgumentOutOfRangeException(nameof(wgs84RadiusMeters));

        var images = source.Where(x => !string.IsNullOrWhiteSpace(x.TaskId) &&
                !string.IsNullOrWhiteSpace(x.ImageName))
            .GroupBy(x => (x.TaskId.Trim(), x.ImageName.Trim()),
                StringTupleComparer.Instance)
            .Select(g => g.First()).ToArray();

        bool HasWgs(ImagePosition x) => x.LatitudeWgs84 is >= -90 and <= 90 &&
            x.LongitudeWgs84 is >= -180 and <= 180;
        bool HasLocal(ImagePosition x) => x.EastingLocal.HasValue &&
            x.NorthingLocal.HasValue && double.IsFinite(x.EastingLocal.Value) &&
            double.IsFinite(x.NorthingLocal.Value) &&
            !string.IsNullOrWhiteSpace(x.BaseId) &&
            !string.IsNullOrWhiteSpace(x.CoordinateShiftId);

        var geo = new Dictionary<GeoCell, List<int>>();
        var local = new Dictionary<(string Base, string Shift, LocalCell Cell), List<int>>();
        for (int i = 0; i < images.Length; i++)
        {
            var p = images[i];
            if (HasWgs(p))
            {
                double lat = p.LatitudeWgs84!.Value;
                double lon = p.LongitudeWgs84!.Value;
                // 0.0001 degree cells are ~11 m north-south. Neighbour search below
                // is widened according to radius; longitude is conservatively bucketed.
                var cell = new GeoCell((int)Math.Floor(lat / 0.0001),
                    (int)Math.Floor(lon / 0.0001));
                Add(geo, cell, i);
            }
            if (HasLocal(p))
            {
                var cell = new LocalCell((int)Math.Floor(p.EastingLocal!.Value / localRadiusMeters),
                    (int)Math.Floor(p.NorthingLocal!.Value / localRadiusMeters));
                Add(local, (p.BaseId.Trim(), p.CoordinateShiftId.Trim(), cell), i);
            }
        }

        var candidateMap = new Dictionary<string, CandidatePair>(StringComparer.Ordinal);
        int beforeLimit = 0;
        var perImage = new Dictionary<int, List<(int Other, double Score, CandidatePair Pair)>>();
        for (int i = 0; i < images.Length; i++)
        {
            var p = images[i];
            var found = new Dictionary<int, (double? Geo, double? Local)>();
            if (HasWgs(p))
            {
                double lat = p.LatitudeWgs84!.Value;
                double lon = p.LongitudeWgs84!.Value;
                double latStep = Math.Max(0.0001, wgs84RadiusMeters / 111_000.0);
                double lonStep = Math.Max(0.0001, wgs84RadiusMeters /
                    (111_000.0 * Math.Max(0.05, Math.Cos(lat * Math.PI / 180.0))));
                int latCells = (int)Math.Ceiling(latStep / 0.0001) + 1;
                int lonCells = (int)Math.Ceiling(lonStep / 0.0001) + 1;
                var c = new GeoCell((int)Math.Floor(lat / 0.0001), (int)Math.Floor(lon / 0.0001));
                for (int dy = -latCells; dy <= latCells; dy++)
                for (int dx = -lonCells; dx <= lonCells; dx++)
                    if (geo.TryGetValue(new GeoCell(c.Lat + dy, c.Lon + dx), out var bucket))
                    foreach (int j in bucket)
                    {
                        if (j == i || images[j].TaskId.Equals(p.TaskId, StringComparison.OrdinalIgnoreCase)) continue;
                        double d = Haversine(lat, lon, images[j].LatitudeWgs84!.Value, images[j].LongitudeWgs84!.Value);
                        if (d <= wgs84RadiusMeters) Merge(found, j, d, null);
                    }
            }
            if (HasLocal(p))
            {
                var cell = new LocalCell((int)Math.Floor(p.EastingLocal!.Value / localRadiusMeters),
                    (int)Math.Floor(p.NorthingLocal!.Value / localRadiusMeters));
                for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                    if (local.TryGetValue((p.BaseId.Trim(), p.CoordinateShiftId.Trim(),
                        new LocalCell(cell.East + dx, cell.North + dy)), out var bucket))
                    foreach (int j in bucket)
                    {
                        if (j == i || images[j].TaskId.Equals(p.TaskId, StringComparison.OrdinalIgnoreCase) ||
                            !HasLocal(images[j])) continue;
                        double de = p.EastingLocal.Value - images[j].EastingLocal!.Value;
                        double dn = p.NorthingLocal.Value - images[j].NorthingLocal!.Value;
                        double d = Math.Sqrt(de * de + dn * dn);
                        if (d <= localRadiusMeters) Merge(found, j, null, d);
                    }
            }

            var ranked = found.Select(kv =>
            {
                var other = images[kv.Key];
                string taskA = p.TaskId, imageA = p.ImageName;
                string taskB = other.TaskId, imageB = other.ImageName;
                if (Compare(taskA, imageA, taskB, imageB) > 0)
                    (taskA, imageA, taskB, imageB) = (taskB, imageB, taskA, imageA);
                string sourceName = kv.Value.Geo.HasValue && kv.Value.Local.HasValue
                    ? "WGS84+SHARED_LOCAL_CONTEXT"
                    : kv.Value.Geo.HasValue ? "WGS84_PROXIMITY_CANDIDATE" : "SHARED_LOCAL_CONTEXT_CANDIDATE";
                var pair = new CandidatePair(taskA, imageA, taskB, imageB,
                    kv.Value.Geo, kv.Value.Local, sourceName);
                double score = Math.Min(kv.Value.Geo ?? double.MaxValue,
                    kv.Value.Local ?? double.MaxValue);
                return (Other: kv.Key, Score: score, Pair: pair);
            }).OrderBy(x => x.Score).ThenBy(x => x.Pair.TaskB, StringComparer.Ordinal)
              .ThenBy(x => x.Pair.ImageB, StringComparer.Ordinal).ToList();

            beforeLimit += ranked.Count;
            perImage[i] = ranked.Take(maxNeighborsPerImage).ToList();
        }

        foreach (var list in perImage.Values)
        foreach (var item in list)
        {
            string key = PairKey(item.Pair.TaskA, item.Pair.ImageA, item.Pair.TaskB, item.Pair.ImageB);
            candidateMap[key] = item.Pair;
        }

        int wgs = images.Count(HasWgs);
        int localCount = images.Count(HasLocal);
        return new Result(candidateMap.Values.OrderBy(x => x.TaskA, StringComparer.Ordinal)
                .ThenBy(x => x.ImageA, StringComparer.Ordinal)
                .ThenBy(x => x.TaskB, StringComparer.Ordinal)
                .ThenBy(x => x.ImageB, StringComparer.Ordinal).ToArray(),
            images.Length, wgs, localCount, images.Length - images.Count(x => HasWgs(x) || HasLocal(x)),
            beforeLimit);
    }

    private static void Merge(Dictionary<int, (double? Geo, double? Local)> map,
        int index, double? geo, double? local)
    {
        map.TryGetValue(index, out var old);
        map[index] = (Min(old.Geo, geo), Min(old.Local, local));
    }

    private static double? Min(double? a, double? b) =>
        !a.HasValue ? b : !b.HasValue ? a : Math.Min(a.Value, b.Value);

    private static void Add<TKey>(Dictionary<TKey, List<int>> map, TKey key, int index) where TKey : notnull
    {
        if (!map.TryGetValue(key, out var list)) map[key] = list = new List<int>();
        list.Add(index);
    }

    private static double Haversine(double lat1, double lon1, double lat2, double lon2)
    {
        const double radius = 6371008.8;
        double ToRad(double d) => d * Math.PI / 180.0;
        double dLat = ToRad(lat2 - lat1), dLon = ToRad(lon2 - lon1);
        double a = Math.Pow(Math.Sin(dLat / 2), 2) +
            Math.Cos(ToRad(lat1)) * Math.Cos(ToRad(lat2)) * Math.Pow(Math.Sin(dLon / 2), 2);
        return 2 * radius * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    private static int Compare(string taskA, string imageA, string taskB, string imageB)
    {
        int c = StringComparer.Ordinal.Compare(taskA, taskB);
        return c != 0 ? c : StringComparer.Ordinal.Compare(imageA, imageB);
    }

    private static string PairKey(string a, string ai, string b, string bi) =>
        a + "\0" + ai + "\0" + b + "\0" + bi;

    private sealed class StringTupleComparer : IEqualityComparer<(string, string)>
    {
        public static readonly StringTupleComparer Instance = new();
        public bool Equals((string, string) x, (string, string) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.Item1, y.Item1) &&
            StringComparer.OrdinalIgnoreCase.Equals(x.Item2, y.Item2);
        public int GetHashCode((string, string) obj) =>
            HashCode.Combine(StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Item1),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Item2));
    }
}
