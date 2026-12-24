using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ExpertNormCAD.Core;

/// <summary>
/// Low-cost global visual retrieval used only to propose remote image pairs.
/// Its score is never treated as geometric evidence; COLMAP verifies every pair.
/// The dual grayscale/edge perceptual hashes deliberately favour recall over precision.
/// </summary>
public static class Hce600GlobalVisualRetrieval
{
    public sealed record ImageInput(string FrameId, string ImagePath, double? Elevation);
    private readonly record struct HashPair(ulong Gray, ulong Edge);
    private static readonly IComparer<(int Distance, ulong TieBreak)> RetrievalPriorityComparer = Comparer<(int Distance, ulong TieBreak)>.Create((left, right) => right.CompareTo(left));

    public static IReadOnlyList<Hce600GlobalGraphCandidateBuilder.VisualCandidate> BuildCandidates(
        IEnumerable<ImageInput> source, int neighborsPerImage = 8)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (neighborsPerImage < 1 || neighborsPerImage > 32)
            throw new ArgumentOutOfRangeException(nameof(neighborsPerImage));

        ImageInput[] images = source.ToArray();
        if (images.Select(x => x.FrameId).Distinct(StringComparer.Ordinal).Count() != images.Length)
            throw new ArgumentException("Visual retrieval input contains duplicate frame IDs.");

        var valid = new List<ImageInput>();
        var hashes = new List<HashPair>();
        foreach (ImageInput image in images)
        {
            try
            {
                hashes.Add(ComputeHash(image.ImagePath));
                valid.Add(image);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException &&
                ex is not OperationCanceledException)
            {
                // A failed decode is reported by the technical intake; retrieval is best-effort.
            }
        }

        int count = valid.Count;
        var nearest = new PriorityQueue<int, (int Distance, ulong TieBreak)>[count];
        var stableIds = valid.Select(x => StableHash64(x.FrameId)).ToArray();
        for (int i = 0; i < count; i++)
            nearest[i] = new PriorityQueue<int, (int Distance, ulong TieBreak)>(RetrievalPriorityComparer);

        for (int i = 0; i < count; i++)
        {
            for (int j = i + 1; j < count; j++)
            {
                int distance = HashDistance(hashes[i], hashes[j]);
                ulong tieBreak = PairTieBreak(stableIds[i], stableIds[j]);
                KeepNearest(nearest[i], j, distance, neighborsPerImage, tieBreak);
                KeepNearest(nearest[j], i, distance, neighborsPerImage, tieBreak);
            }
        }

        var pairs = new HashSet<(int A, int B)>();
        for (int i = 0; i < count; i++)
        {
            foreach (int j in nearest[i].UnorderedItems.Select(x => x.Element))
                pairs.Add(i < j ? (i, j) : (j, i));
        }

        var result = new List<Hce600GlobalGraphCandidateBuilder.VisualCandidate>(pairs.Count);
        foreach (var pair in pairs.OrderBy(x => x.A).ThenBy(x => x.B))
        {
            int distance = HashDistance(hashes[pair.A], hashes[pair.B]);
            double score = 1.0 - distance / 128.0;
            double? h1 = valid[pair.A].Elevation, h2 = valid[pair.B].Elevation;
            double dh = h1.HasValue && h2.HasValue ? Math.Abs(h1.Value - h2.Value) : double.NaN;
            bool heightTransition = double.IsFinite(dh) && dh > 2.5 && dh <= 5.0;
            string? protection = heightTransition
                ? "HEIGHT-" + valid[pair.A].FrameId + "-" + valid[pair.B].FrameId
                : null;
            result.Add(new Hce600GlobalGraphCandidateBuilder.VisualCandidate(
                valid[pair.A].FrameId, valid[pair.B].FrameId, score,
                protection, heightTransition));
        }
        return result;
    }

    private static void KeepNearest(
        PriorityQueue<int, (int Distance, ulong TieBreak)> queue,
        int index, int distance, int limit, ulong tieBreak)
    {
        var priority = (distance, tieBreak);
        if (queue.Count < limit)
        {
            queue.Enqueue(index, priority);
            return;
        }
        if (queue.TryPeek(out _, out var worst) &&
            RetrievalPriorityComparer.Compare(priority, worst) < 0)
        {
            queue.Dequeue();
            queue.Enqueue(index, priority);
        }
    }

    private static ulong StableHash64(string value)
    {
        // FNV-1a is used only as a deterministic seed, not as a security hash.
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        ulong hash = offset;
        foreach (char ch in value)
        {
            hash ^= ch;
            hash *= prime;
        }
        return hash;
    }

    private static ulong PairTieBreak(ulong a, ulong b)
    {
        // Pair-specific mixing prevents the same early frame IDs from winning every tie.
        ulong x = a ^ (b + 0x9E3779B97F4A7C15UL + (a << 6) + (a >> 2));
        x ^= x >> 30;
        x *= 0xBF58476D1CE4E5B9UL;
        x ^= x >> 27;
        x *= 0x94D049BB133111EBUL;
        x ^= x >> 31;
        return x;
    }

    private static int HashDistance(HashPair a, HashPair b) =>
        BitOperations.PopCount(a.Gray ^ b.Gray) + BitOperations.PopCount(a.Edge ^ b.Edge);

    private static HashPair ComputeHash(string path)
    {
        using var stream = File.OpenRead(path);
        BitmapDecoder decoder = BitmapDecoder.Create(stream,
            BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        BitmapFrame frame = decoder.Frames.FirstOrDefault()
            ?? throw new InvalidDataException("Image contains no decodable frame.");
        var gray = new FormatConvertedBitmap(frame, PixelFormats.Gray8, null, 0);
        var scaled = new TransformedBitmap(gray,
            new ScaleTransform(32.0 / gray.PixelWidth, 32.0 / gray.PixelHeight));
        var pixels = new byte[32 * 32];
        scaled.CopyPixels(pixels, 32, 0);

        var edge = new byte[pixels.Length];
        for (int y = 0; y < 32; y++)
        for (int x = 0; x < 32; x++)
        {
            int right = x < 31 ? Math.Abs(pixels[y * 32 + x + 1] - pixels[y * 32 + x]) : 0;
            int down = y < 31 ? Math.Abs(pixels[(y + 1) * 32 + x] - pixels[y * 32 + x]) : 0;
            edge[y * 32 + x] = (byte)Math.Min(255, right + down);
        }

        double[,] cos = new double[8, 32];
        for (int u = 0; u < 8; u++)
        for (int x = 0; x < 32; x++)
            cos[u, x] = Math.Cos(Math.PI * (2 * x + 1) * u / 64.0);

        double[] grayDct = DctLow8(pixels, cos);
        double[] edgeDct = DctLow8(edge, cos);
        return new HashPair(ToHash(grayDct), ToHash(edgeDct));
    }

    private static double[] DctLow8(byte[] pixels, double[,] cos)
    {
        var values = new double[64];
        int index = 0;
        for (int v = 0; v < 8; v++)
        for (int u = 0; u < 8; u++)
        {
            double sum = 0;
            for (int y = 0; y < 32; y++)
            for (int x = 0; x < 32; x++)
                sum += pixels[y * 32 + x] * cos[u, x] * cos[v, y];
            values[index++] = sum;
        }
        return values;
    }

    private static ulong ToHash(double[] coefficients)
    {
        double[] sorted = coefficients.Skip(1).OrderBy(x => x).ToArray();
        double median = sorted[sorted.Length / 2];
        ulong hash = 0;
        for (int i = 1; i < coefficients.Length; i++)
            if (coefficients[i] > median) hash |= 1UL << (i - 1);
        return hash;
    }
}
