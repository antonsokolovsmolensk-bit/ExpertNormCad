using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ExpertNormCAD.Core;

/// <summary>
/// Traffic-only SQLite store. Its path is rooted below the selected object's data directory;
/// this class never discovers, opens, or migrates HCE600 databases.
/// </summary>
public sealed record TrafficManualReviewRecord(string TrackerLocalId,
    TrafficVehicleCategory Category, int? AxleCount, bool Confirmed,
    byte[]? Fingerprint = null, byte[]? CropJpeg = null, double AspectRatio = 0,
    string DetectorLabel = "", double Confidence = 0, bool ManualCorrection = false, bool Counted = true);

public sealed record TrafficManualReviewResult(int UpdatedTracks, int UpdatedCrossings, int IntervalRows);

public static class TrafficAnalysisStore
{
    private const int CurrentSchemaVersion = 2;

    private const string InitialSchemaSql = """
        CREATE TABLE traffic_analyses (
            analysis_id TEXT NOT NULL PRIMARY KEY,
            object_id TEXT NOT NULL,
            status TEXT NOT NULL,
            model_name TEXT NOT NULL,
            model_version TEXT NOT NULL,
            configuration_json TEXT NOT NULL,
            source_duration_seconds REAL NOT NULL DEFAULT 0 CHECK(source_duration_seconds >= 0),
            observed_vehicle_count INTEGER NOT NULL DEFAULT 0 CHECK(observed_vehicle_count >= 0),
            created_utc TEXT NOT NULL,
            completed_utc TEXT,
            is_published INTEGER NOT NULL DEFAULT 0 CHECK(is_published IN (0, 1))
        );

        CREATE INDEX ix_traffic_analyses_object_published
            ON traffic_analyses(object_id, is_published, completed_utc);

        CREATE TABLE traffic_videos (
            video_id TEXT NOT NULL PRIMARY KEY,
            analysis_id TEXT NOT NULL,
            source_path TEXT NOT NULL,
            source_file_name TEXT NOT NULL,
            sha256 TEXT NOT NULL,
            duration_seconds REAL NOT NULL CHECK(duration_seconds >= 0),
            frame_rate REAL NOT NULL DEFAULT 0 CHECK(frame_rate >= 0),
            width INTEGER NOT NULL DEFAULT 0 CHECK(width >= 0),
            height INTEGER NOT NULL DEFAULT 0 CHECK(height >= 0),
            captured_start_utc TEXT,
            FOREIGN KEY(analysis_id) REFERENCES traffic_analyses(analysis_id) ON DELETE CASCADE
        );

        CREATE INDEX ix_traffic_videos_analysis ON traffic_videos(analysis_id);

        CREATE TABLE traffic_tracks (
            track_id TEXT NOT NULL PRIMARY KEY,
            analysis_id TEXT NOT NULL,
            video_id TEXT NOT NULL,
            tracker_local_id TEXT NOT NULL,
            vehicle_category TEXT NOT NULL,
            axle_count INTEGER,
            axle_review_status TEXT NOT NULL DEFAULT 'NOT_REVIEWED',
            first_seen_seconds REAL NOT NULL CHECK(first_seen_seconds >= 0),
            last_seen_seconds REAL NOT NULL CHECK(last_seen_seconds >= first_seen_seconds),
            confidence REAL,
            FOREIGN KEY(analysis_id) REFERENCES traffic_analyses(analysis_id) ON DELETE CASCADE,
            FOREIGN KEY(video_id) REFERENCES traffic_videos(video_id) ON DELETE CASCADE,
            UNIQUE(video_id, tracker_local_id)
        );

        CREATE INDEX ix_traffic_tracks_analysis ON traffic_tracks(analysis_id);
        CREATE INDEX ix_traffic_tracks_category ON traffic_tracks(analysis_id, vehicle_category);

        CREATE TABLE traffic_crossings (
            crossing_id TEXT NOT NULL PRIMARY KEY,
            analysis_id TEXT NOT NULL,
            video_id TEXT NOT NULL,
            track_id TEXT NOT NULL,
            gate_id TEXT NOT NULL,
            direction TEXT NOT NULL CHECK(direction IN ('FORWARD', 'REVERSE')),
            crossing_seconds REAL NOT NULL CHECK(crossing_seconds >= 0),
            vehicle_category TEXT NOT NULL,
            axle_count INTEGER,
            equivalent_factor REAL NOT NULL DEFAULT 1 CHECK(equivalent_factor >= 0),
            is_counted INTEGER NOT NULL DEFAULT 1 CHECK(is_counted IN (0, 1)),
            FOREIGN KEY(analysis_id) REFERENCES traffic_analyses(analysis_id) ON DELETE CASCADE,
            FOREIGN KEY(video_id) REFERENCES traffic_videos(video_id) ON DELETE CASCADE,
            FOREIGN KEY(track_id) REFERENCES traffic_tracks(track_id) ON DELETE CASCADE,
            UNIQUE(analysis_id, video_id, track_id, gate_id)
        );

        CREATE INDEX ix_traffic_crossings_interval
            ON traffic_crossings(analysis_id, crossing_seconds, direction);

        CREATE TABLE traffic_interval_totals (
            analysis_id TEXT NOT NULL,
            interval_start_seconds INTEGER NOT NULL CHECK(interval_start_seconds >= 0),
            interval_duration_seconds INTEGER NOT NULL CHECK(interval_duration_seconds > 0),
            direction TEXT NOT NULL CHECK(direction IN ('FORWARD', 'REVERSE', 'BOTH')),
            vehicle_category TEXT NOT NULL,
            axle_count INTEGER,
            vehicle_count INTEGER NOT NULL DEFAULT 0 CHECK(vehicle_count >= 0),
            equivalent_count REAL NOT NULL DEFAULT 0 CHECK(equivalent_count >= 0),
            vehicles_per_hour REAL NOT NULL DEFAULT 0 CHECK(vehicles_per_hour >= 0),
            equivalent_per_hour REAL NOT NULL DEFAULT 0 CHECK(equivalent_per_hour >= 0),
            PRIMARY KEY(analysis_id, interval_start_seconds, interval_duration_seconds,
                        direction, vehicle_category, axle_count),
            FOREIGN KEY(analysis_id) REFERENCES traffic_analyses(analysis_id) ON DELETE CASCADE
        );

        CREATE TABLE traffic_schema_migrations (
            version INTEGER NOT NULL PRIMARY KEY,
            migration_name TEXT NOT NULL,
            applied_utc TEXT NOT NULL,
            checksum_sha256 TEXT NOT NULL
        );
        """;

    /// <summary>
    /// Returns .../Traffic/{ObjectId}/TrafficAnalysis.sqlite.
    /// objectDataRoot must already identify the data root of one project/object.
    /// </summary>
    public static string GetDatabasePath(string objectDataRoot, string objectId)
    {
        if (string.IsNullOrWhiteSpace(objectDataRoot))
            throw new ArgumentException("Object data root is required.", nameof(objectDataRoot));
        ValidateObjectId(objectId);

        string root = Path.GetFullPath(objectDataRoot);
        return Path.Combine(root, "Traffic", objectId, "TrafficAnalysis.sqlite");
    }

    /// <summary>Creates the Traffic-only database if needed and applies pending schema migrations.</summary>
    public static string Initialize(string objectDataRoot, string objectId)
    {
        string databasePath = GetDatabasePath(objectDataRoot, objectId);
        string? directory = Path.GetDirectoryName(databasePath);
        if (string.IsNullOrWhiteSpace(directory))
            throw new InvalidOperationException("Cannot resolve Traffic database directory.");
        Directory.CreateDirectory(directory);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 10,
            ForeignKeys = true
        };

        using var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        Execute(connection, null, "PRAGMA foreign_keys=ON;");
        Execute(connection, null, "PRAGMA busy_timeout=10000;");
        Execute(connection, null, "PRAGMA journal_mode=WAL;");

        int version = ReadSchemaVersion(connection);
        if (version > CurrentSchemaVersion)
            throw new InvalidDataException(
                $"Traffic database schema {version} is newer than supported schema {CurrentSchemaVersion}.");

        if (version < 1)
        {
            ApplyInitialSchema(connection);
            version = 1;
        }
        if (version < 2)
            ApplyGateIdMigration(connection);

        TrafficVehicleMemoryStore.EnsureSchema(connection);
        return databasePath;
    }

    /// <summary>
    /// Persists human corrections and rebuilds interval totals in one SQLite transaction.
    /// A track is CONFIRMED only when the reviewer explicitly confirms it and supplies axle count.
    /// </summary>
    public static TrafficManualReviewResult SaveManualReview(string databasePath, string analysisId,
        IReadOnlyCollection<TrafficManualReviewRecord> reviews, double durationSeconds, int intervalSeconds = 900)
    {
        if (string.IsNullOrWhiteSpace(databasePath) || !File.Exists(databasePath))
            throw new FileNotFoundException("TrafficAnalysis.sqlite was not found.", databasePath);
        if (string.IsNullOrWhiteSpace(analysisId))
            throw new ArgumentException("AnalysisId is required.", nameof(analysisId));
        if (reviews == null || reviews.Count == 0)
            throw new ArgumentException("At least one manual review record is required.", nameof(reviews));
        if (!double.IsFinite(durationSeconds) || durationSeconds < 0)
            throw new ArgumentOutOfRangeException(nameof(durationSeconds));
        if (intervalSeconds < 1 || intervalSeconds > 86400)
            throw new ArgumentOutOfRangeException(nameof(intervalSeconds));

        var rows = reviews.GroupBy(x => x.TrackerLocalId, StringComparer.Ordinal)
            .Select(g => g.Last()).ToArray();
        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.TrackerLocalId))
                throw new InvalidDataException("Manual review contains an empty TrackId.");
            if (!Enum.IsDefined(row.Category))
                throw new InvalidDataException("Manual review contains an unknown traffic category.");
            if (row.AxleCount.HasValue && row.AxleCount.Value is < 2 or > 6)
                throw new InvalidDataException($"Axle count for TrackId {row.TrackerLocalId} must be between 2 and 6 (6 means 6+).");
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = Path.GetFullPath(databasePath),
            Mode = SqliteOpenMode.ReadWrite,
            ForeignKeys = true,
            Pooling = false
        };
        using var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        using var transaction = connection.BeginTransaction();
        int updatedTracks = 0, updatedCrossings = 0;
        foreach (var row in rows)
        {
            string category = row.Category.ToString().ToUpperInvariant();
            string reviewStatus = row.Confirmed && row.AxleCount.HasValue ? "CONFIRMED" : "NEEDS_REVIEW";
            string trackId = analysisId + "_" + row.TrackerLocalId;
            updatedTracks += Execute(connection, transaction, """
                UPDATE traffic_tracks
                SET vehicle_category=$category, axle_count=$axles, axle_review_status=$review
                WHERE analysis_id=$analysis AND tracker_local_id=$local;
                """, ("$category", category),
                ("$axles", row.AxleCount.HasValue ? (object)row.AxleCount.Value : DBNull.Value),
                ("$review", reviewStatus), ("$analysis", analysisId), ("$local", row.TrackerLocalId));
            updatedCrossings += Execute(connection, transaction, """
                UPDATE traffic_crossings
                SET vehicle_category=$category, axle_count=$axles, equivalent_factor=$factor, is_counted=$counted
                WHERE analysis_id=$analysis AND track_id=$track;
                """, ("$category", category),
                ("$axles", row.AxleCount.HasValue ? (object)row.AxleCount.Value : DBNull.Value),
                ("$factor", TrafficReportingRules.GetEquivalentFactor(row.Category)), ("$counted", row.Counted ? 1 : 0),
                ("$analysis", analysisId), ("$track", trackId));
        }
        if (updatedTracks != rows.Length || updatedCrossings < rows.Length)
            throw new InvalidDataException("Manual review did not match every selected track and at least one crossing per track.");

        foreach (var row in rows.Where(x => x.Confirmed && x.ManualCorrection && x.AxleCount.HasValue &&
                     x.Fingerprint is { Length: 8 } && x.CropJpeg is { Length: > 0 }))
            TrafficVehicleMemoryStore.InsertConfirmedExample(connection, transaction, analysisId,
                row.Category, row.AxleCount!.Value, row.Fingerprint!, row.CropJpeg!,
                row.AspectRatio, row.DetectorLabel, row.Confidence);

        Execute(connection, transaction, "DELETE FROM traffic_interval_totals WHERE analysis_id=$analysis;",
            ("$analysis", analysisId));
        var aggregates = new Dictionary<(int Start, string GateId, string Direction, string Category, int? Axles), (int Count, double Equivalent)>();
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT crossing_seconds,gate_id,direction,vehicle_category,equivalent_factor,axle_count
                FROM traffic_crossings
                WHERE analysis_id=$analysis AND is_counted=1;
                """;
            command.Parameters.AddWithValue("$analysis", analysisId);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                double seconds = reader.GetDouble(0);
                string gateId = reader.GetString(1);
                string direction = reader.GetString(2);
                string category = reader.GetString(3);
                double factor = reader.GetDouble(4);
                int? axles = reader.IsDBNull(5) ? null : reader.GetInt32(5);
                int start = (int)(Math.Floor(seconds / intervalSeconds) * intervalSeconds);
                var key = (start, gateId, direction, category, axles);
                aggregates.TryGetValue(key, out var current);
                aggregates[key] = (current.Count + 1, current.Equivalent + factor);
            }
        }

        int intervalRows = 0;
        foreach (var pair in aggregates)
        {
            int exposure = Math.Max(1, (int)Math.Ceiling(Math.Max(0,
                Math.Min(intervalSeconds, durationSeconds > pair.Key.Start
                    ? durationSeconds - pair.Key.Start : intervalSeconds))));
            Execute(connection, transaction, """
                INSERT INTO traffic_interval_totals
                (analysis_id,interval_start_seconds,interval_duration_seconds,gate_id,direction,vehicle_category,
                 axle_count,vehicle_count,equivalent_count,vehicles_per_hour,equivalent_per_hour)
                VALUES ($analysis,$start,$duration,$gate,$direction,$category,$axles,$count,$equivalent,$vph,$eph);
                """, ("$analysis", analysisId), ("$start", pair.Key.Start), ("$duration", exposure),
                ("$gate", pair.Key.GateId), ("$direction", pair.Key.Direction), ("$category", pair.Key.Category),
                ("$axles", pair.Key.Axles.HasValue ? (object)pair.Key.Axles.Value : DBNull.Value),
                ("$count", pair.Value.Count), ("$equivalent", pair.Value.Equivalent),
                ("$vph", pair.Value.Count * 3600.0 / exposure),
                ("$eph", pair.Value.Equivalent * 3600.0 / exposure));
            intervalRows++;
        }
        transaction.Commit();
        return new TrafficManualReviewResult(updatedTracks, updatedCrossings, intervalRows);
    }

    private static void ApplyInitialSchema(SqliteConnection connection)
    {
        string checksum = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(InitialSchemaSql)));
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, InitialSchemaSql);

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO traffic_schema_migrations
                    (version, migration_name, applied_utc, checksum_sha256)
                VALUES ($version, $name, $utc, $checksum);
                """;
            command.Parameters.AddWithValue("$version", 1);
            command.Parameters.AddWithValue("$name", "InitialTrafficSchema");
            command.Parameters.AddWithValue("$utc", DateTime.UtcNow.ToString("O"));
            command.Parameters.AddWithValue("$checksum", checksum);
            command.ExecuteNonQuery();
        }

        Execute(connection, transaction, "PRAGMA user_version=1;");
        transaction.Commit();
    }

    private static void ApplyGateIdMigration(SqliteConnection connection)
    {
        const string migrationSql = """
            ALTER TABLE traffic_interval_totals RENAME TO traffic_interval_totals_v1;
            CREATE TABLE traffic_interval_totals (
                analysis_id TEXT NOT NULL,
                interval_start_seconds INTEGER NOT NULL CHECK(interval_start_seconds >= 0),
                interval_duration_seconds INTEGER NOT NULL CHECK(interval_duration_seconds > 0),
                gate_id TEXT NOT NULL DEFAULT 'GATE_01',
                direction TEXT NOT NULL CHECK(direction IN ('FORWARD', 'REVERSE', 'BOTH')),
                vehicle_category TEXT NOT NULL,
                axle_count INTEGER,
                vehicle_count INTEGER NOT NULL DEFAULT 0 CHECK(vehicle_count >= 0),
                equivalent_count REAL NOT NULL DEFAULT 0 CHECK(equivalent_count >= 0),
                vehicles_per_hour REAL NOT NULL DEFAULT 0 CHECK(vehicles_per_hour >= 0),
                equivalent_per_hour REAL NOT NULL DEFAULT 0 CHECK(equivalent_per_hour >= 0),
                PRIMARY KEY(analysis_id, interval_start_seconds, interval_duration_seconds,
                            gate_id, direction, vehicle_category, axle_count),
                FOREIGN KEY(analysis_id) REFERENCES traffic_analyses(analysis_id) ON DELETE CASCADE
            );
            INSERT INTO traffic_interval_totals
                (analysis_id,interval_start_seconds,interval_duration_seconds,gate_id,direction,
                 vehicle_category,axle_count,vehicle_count,equivalent_count,vehicles_per_hour,equivalent_per_hour)
            SELECT analysis_id,interval_start_seconds,interval_duration_seconds,'GATE_01',direction,
                   vehicle_category,axle_count,vehicle_count,equivalent_count,vehicles_per_hour,equivalent_per_hour
            FROM traffic_interval_totals_v1;
            DROP TABLE traffic_interval_totals_v1;
            """;
        string checksum = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(migrationSql)));
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, migrationSql);
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO traffic_schema_migrations
                    (version,migration_name,applied_utc,checksum_sha256)
                VALUES (2,'TrafficIntervalTotalsByGate',$utc,$checksum);
                """;
            command.Parameters.AddWithValue("$utc", DateTime.UtcNow.ToString("O"));
            command.Parameters.AddWithValue("$checksum", checksum);
            command.ExecuteNonQuery();
        }
        Execute(connection, transaction, "PRAGMA user_version=2;");
        transaction.Commit();
    }

    private static int ReadSchemaVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        object? value = command.ExecuteScalar();
        return Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static int Execute(SqliteConnection connection, SqliteTransaction? transaction,
        string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var parameter in parameters)
            command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
        return command.ExecuteNonQuery();
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void ValidateObjectId(string objectId)
    {
        if (string.IsNullOrWhiteSpace(objectId) || objectId.Length > 64)
            throw new ArgumentException("A non-empty ObjectId of at most 64 characters is required.", nameof(objectId));

        foreach (char character in objectId)
        {
            bool allowed = character is >= 'a' and <= 'z'
                or >= 'A' and <= 'Z'
                or >= '0' and <= '9'
                or '-' or '_';
            if (!allowed)
                throw new ArgumentException("ObjectId may contain only ASCII letters, digits, '-' and '_'.", nameof(objectId));
        }
    }
}
