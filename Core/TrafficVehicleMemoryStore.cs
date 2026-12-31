using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Core;

/// <summary>Project-local memory of manually confirmed vehicle crops and axle counts.</summary>
public sealed record TrafficVehicleMemoryExample(
    TrafficVehicleCategory Category, int AxleCount, byte[] Fingerprint, double AspectRatio,
    string DetectorLabel, double Confidence, string AnalysisId);

public sealed record TrafficVehicleMemoryMatch(
    TrafficVehicleCategory Category, int AxleCount, int HammingDistance, double AspectRatio);

public static class TrafficVehicleMemoryStore
{
    public static void EnsureSchema(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS traffic_vehicle_memory (
                memory_id INTEGER PRIMARY KEY AUTOINCREMENT,
                object_id TEXT NOT NULL,
                analysis_id TEXT NOT NULL,
                category TEXT NOT NULL,
                axle_count INTEGER NOT NULL CHECK(axle_count BETWEEN 2 AND 12),
                fingerprint BLOB NOT NULL CHECK(length(fingerprint)=8),
                crop_jpeg BLOB NOT NULL,
                aspect_ratio REAL NOT NULL CHECK(aspect_ratio > 0),
                detector_label TEXT NOT NULL,
                confidence REAL NOT NULL CHECK(confidence BETWEEN 0 AND 1),
                created_utc TEXT NOT NULL,
                UNIQUE(object_id, category, axle_count, fingerprint)
            );
            CREATE INDEX IF NOT EXISTS ix_traffic_vehicle_memory_object
                ON traffic_vehicle_memory(object_id, created_utc DESC);
            """;
        command.ExecuteNonQuery();
    }

    public static IReadOnlyList<TrafficVehicleMemoryExample> LoadExamples(string databasePath, string objectId, int limit = 500)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || !System.IO.File.Exists(databasePath))
            return Array.Empty<TrafficVehicleMemoryExample>();
        var result = new List<TrafficVehicleMemoryExample>();
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = System.IO.Path.GetFullPath(databasePath),
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        };
        using var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT category, axle_count, fingerprint, aspect_ratio, detector_label, confidence, analysis_id
            FROM traffic_vehicle_memory
            WHERE object_id=$object
            ORDER BY created_utc DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$object", objectId);
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 5000));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (!Enum.TryParse<TrafficVehicleCategory>(reader.GetString(0), true, out var category) ||
                reader.IsDBNull(2)) continue;
            result.Add(new TrafficVehicleMemoryExample(category, reader.GetInt32(1),
                (byte[])reader[2], reader.GetDouble(3), reader.GetString(4),
                reader.GetDouble(5), reader.GetString(6)));
        }
        return result;
    }

    public static void SaveExample(string databasePath, string objectId, string analysisId,
        TrafficVehicleCategory category, int axleCount, byte[] fingerprint, byte[] cropJpeg,
        double aspectRatio, string detectorLabel, double confidence)
    {
        if (fingerprint is not { Length: 8 } || cropJpeg is not { Length: > 0 } ||
            axleCount is < 2 or > 12 || !double.IsFinite(aspectRatio) || aspectRatio <= 0)
            throw new ArgumentException("Vehicle memory sample is incomplete.");
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = System.IO.Path.GetFullPath(databasePath),
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        };
        using var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO traffic_vehicle_memory
            (object_id,analysis_id,category,axle_count,fingerprint,crop_jpeg,aspect_ratio,detector_label,confidence,created_utc)
            VALUES ($object,$analysis,$category,$axles,$fingerprint,$crop,$aspect,$label,$confidence,$utc);
            """;
        command.Parameters.AddWithValue("$object", objectId);
        command.Parameters.AddWithValue("$analysis", analysisId ?? string.Empty);
        command.Parameters.AddWithValue("$category", category.ToString().ToUpperInvariant());
        command.Parameters.AddWithValue("$axles", axleCount);
        command.Parameters.AddWithValue("$fingerprint", fingerprint);
        command.Parameters.AddWithValue("$crop", cropJpeg);
        command.Parameters.AddWithValue("$aspect", aspectRatio);
        command.Parameters.AddWithValue("$label", detectorLabel ?? string.Empty);
        command.Parameters.AddWithValue("$confidence", Math.Clamp(confidence, 0, 1));
        command.Parameters.AddWithValue("$utc", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    public static TrafficVehicleMemoryMatch? FindMatch(
        IReadOnlyList<TrafficVehicleMemoryExample> examples, byte[] fingerprint, double aspectRatio)
    {
        if (examples is null || examples.Count == 0 || fingerprint is not { Length: 8 } ||
            !double.IsFinite(aspectRatio) || aspectRatio <= 0) return null;

        var ranked = examples.Select(x => new
            {
                Example = x,
                Distance = HammingDistance(x.Fingerprint, fingerprint),
                AspectDelta = Math.Abs(x.AspectRatio - aspectRatio) / Math.Max(0.1, x.AspectRatio)
            })
            .Where(x => x.Distance <= 8 && x.AspectDelta <= 0.25)
            .OrderBy(x => x.Distance).ThenBy(x => x.AspectDelta).ToArray();
        if (ranked.Length == 0) return null;

        var best = ranked[0];
        // Ambiguous nearest neighbours must not silently overwrite a live classification.
        if (ranked.Skip(1).Any(x =>
            (x.Example.Category != best.Example.Category || x.Example.AxleCount != best.Example.AxleCount) &&
            x.Distance <= best.Distance + 2))
            return null;

        return new TrafficVehicleMemoryMatch(best.Example.Category, best.Example.AxleCount,
            best.Distance, best.Example.AspectRatio);
    }

    internal static void InsertConfirmedExample(SqliteConnection connection, SqliteTransaction transaction,
        string analysisId, TrafficVehicleCategory category, int axleCount, byte[] fingerprint, byte[] cropJpeg,
        double aspectRatio, string detectorLabel, double confidence)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR IGNORE INTO traffic_vehicle_memory
            (object_id,analysis_id,category,axle_count,fingerprint,crop_jpeg,aspect_ratio,detector_label,confidence,created_utc)
            SELECT object_id,$analysis,$category,$axles,$fingerprint,$crop,$aspect,$label,$confidence,$utc
            FROM traffic_analyses WHERE analysis_id=$analysis;
            """;
        command.Parameters.AddWithValue("$analysis", analysisId);
        command.Parameters.AddWithValue("$category", category.ToString().ToUpperInvariant());
        command.Parameters.AddWithValue("$axles", axleCount);
        command.Parameters.AddWithValue("$fingerprint", fingerprint);
        command.Parameters.AddWithValue("$crop", cropJpeg);
        command.Parameters.AddWithValue("$aspect", aspectRatio);
        command.Parameters.AddWithValue("$label", detectorLabel ?? string.Empty);
        command.Parameters.AddWithValue("$confidence", Math.Clamp(confidence, 0, 1));
        command.Parameters.AddWithValue("$utc", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
    }

    private static int HammingDistance(byte[] left, byte[] right)
    {
        if (left is not { Length: 8 } || right is not { Length: 8 }) return int.MaxValue;
        int distance = 0;
        for (int i = 0; i < 8; i++)
        {
            byte value = (byte)(left[i] ^ right[i]);
            while (value != 0) { distance++; value &= (byte)(value - 1); }
        }
        return distance;
    }
}
