using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Data.Sqlite;

namespace ExpertNormCAD.Core;

/// <summary>
/// Read-only QA of COLMAP matching tables. It never writes to the COLMAP database.
/// </summary>
public static class Hce600MatcherDiagnostics
{
    private const long MaxImageId = 2147483647;

    public sealed record Result(
        int ImageCount,
        long MatchedCandidatePairs,
        int VerifiedPairs,
        long TotalInliers,
        int ConnectedComponents,
        int LargestComponentImages,
        int IsolatedImages,
        string CsvPath)
    {
        public double LargestComponentRatio => ImageCount == 0 ? 0 : (double)LargestComponentImages / ImageCount;
        public string Summary => string.Format(CultureInfo.InvariantCulture,
            "images={0}; matched_candidate_pairs={1}; verified_pairs={2}; total_inliers={3}; components={4}; largest_component={5}/{0} ({6:P1}); isolated_images={7}",
            ImageCount, MatchedCandidatePairs, VerifiedPairs, TotalInliers, ConnectedComponents,
            LargestComponentImages, LargestComponentRatio, IsolatedImages);
    }

    public static Result Inspect(string databasePath, string outputCsvPath)
    {
        if (string.IsNullOrWhiteSpace(databasePath)) throw new ArgumentException("COLMAP database path is required.", nameof(databasePath));
        if (string.IsNullOrWhiteSpace(outputCsvPath)) throw new ArgumentException("Output CSV path is required.", nameof(outputCsvPath));
        if (!File.Exists(databasePath)) throw new FileNotFoundException("COLMAP database not found.", databasePath);

        var images = new Dictionary<long, string>();
        var parent = new Dictionary<long, long>();
        var componentSize = new Dictionary<long, int>();
        var pairs = new List<(long PairId, long Image1, long Image2, int Inliers, int Config)>();
        long candidatePairs;

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath),
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Private
        }.ToString();

        using (var connection = new SqliteConnection(connectionString))
        {
            connection.Open();
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT image_id, name FROM images";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    long id = reader.GetInt64(0);
                    images[id] = reader.GetString(1);
                    parent[id] = id;
                    componentSize[id] = 1;
                }
            }

            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT COUNT(*) FROM matches";
                candidatePairs = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT pair_id, rows, config FROM two_view_geometries WHERE rows > 0 AND config > 0";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    long pairId = reader.GetInt64(0);
                    int inliers = reader.GetInt32(1);
                    int config = reader.GetInt32(2);
                    long image1 = pairId / MaxImageId;
                    long image2 = pairId % MaxImageId;
                    if (!images.ContainsKey(image1) || !images.ContainsKey(image2)) continue;
                    pairs.Add((pairId, image1, image2, inliers, config));
                    Union(image1, image2, parent, componentSize);
                }
            }
        }

        int largest = componentSize.Count == 0 ? 0 : componentSize.Values.Max();
        int components = componentSize.Count == 0 ? 0 :
            parent.Keys.Select(id => Find(id, parent)).Distinct().Count();
        int isolated = parent.Count(kv => Find(kv.Key, parent) == kv.Key && componentSize[Find(kv.Key, parent)] == 1);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputCsvPath))!);
        var csv = new StringBuilder();
        csv.AppendLine("PairId,ImageId1,Image1,ImageId2,Image2,InlierCount,GeometryConfig");
        foreach (var pair in pairs.OrderBy(p => p.PairId))
            csv.AppendLine(string.Join(",", new[]
            {
                pair.PairId.ToString(CultureInfo.InvariantCulture),
                pair.Image1.ToString(CultureInfo.InvariantCulture), Q(images[pair.Image1]),
                pair.Image2.ToString(CultureInfo.InvariantCulture), Q(images[pair.Image2]),
                pair.Inliers.ToString(CultureInfo.InvariantCulture),
                pair.Config.ToString(CultureInfo.InvariantCulture)
            }));
        File.WriteAllText(outputCsvPath, csv.ToString(), new UTF8Encoding(true));

        return new Result(images.Count, candidatePairs, pairs.Count,
            pairs.Sum(p => (long)p.Inliers), components, largest, isolated, outputCsvPath);
    }

    private static long Find(long id, Dictionary<long, long> parent)
    {
        long root = id;
        while (parent[root] != root) root = parent[root];
        while (parent[id] != id)
        {
            long next = parent[id];
            parent[id] = root;
            id = next;
        }
        return root;
    }

    private static void Union(long a, long b, Dictionary<long, long> parent, Dictionary<long, int> size)
    {
        long ra = Find(a, parent), rb = Find(b, parent);
        if (ra == rb) return;
        if (size[ra] < size[rb]) (ra, rb) = (rb, ra);
        parent[rb] = ra;
        size[ra] += size[rb];
        size.Remove(rb);
    }

    private static string Q(string value) => "\"" + (value ?? string.Empty).Replace("\"", "\"\"") + "\"";
}
