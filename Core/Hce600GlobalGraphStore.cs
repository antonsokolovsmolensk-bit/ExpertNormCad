using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Data.Sqlite;
using ExpertNormCAD.Engines;

namespace ExpertNormCAD.Core;

/// <summary>
/// Versioned SQLite persistence for the HCE600 global observation graph.
/// This store is deliberately separate from the legacy pooled queue manifest.
/// </summary>
public sealed class Hce600GlobalGraphStore : IDisposable
{
    public const int SchemaVersion = 1;

    public sealed record FrameRecord(
        string FrameId, string SourceImageTaskId, int SourceCaptureIndex,
        string SourceFilename, string SourcePath, string? StagedPath,
        double? Northing, double? Easting, double? Elevation,
        double? YawDeg, double? PitchDeg, double? RollDeg,
        double? TrackAzimuthDeg, double? TrackDistanceM, string? TrackDirectionSource,
        string? CaptureTimeUtc, int? ImageWidth, int? ImageHeight,
        long FileSizeBytes, string FileHash, string FrameStatus,
        string? ExclusionReason, DateTime CreatedUtc);

    public sealed record CandidateEdgeRecord(
        string FrameIdA, string FrameIdB, string Channel, string AlgorithmVersion,
        double? SpatialDistanceM = null, double? HeightDifferenceM = null,
        double? YawDifferenceDeg = null, double? TrackAzimuthDifferenceDeg = null,
        double? RetrievalScore = null, double? CandidateScore = null,
        string? ProtectionGroupId = null, bool IsProtected = false,
        string CandidateStatus = "GENERATED", string? RejectionReason = null,
        DateTime? CreatedUtc = null);

    public sealed record VerifiedEdgeRecord(
        long CandidateEdgeId, string VerificationRunId, int? ColmapConfig,
        int InlierCount, int? MatchCount, double? InlierRatio,
        double? BaselineM, double? TriangulationAngleDeg, double? ReprojectionError,
        string GeometryStatus, bool Is3DEligible, bool IsInterpassPairEligible,
        bool IsInitialPairEligible, DateTime? CreatedUtc = null);

    public sealed record CandidateEdgeStatusUpdate(long CandidateEdgeId, string Status,
        string? RejectionReason = null);

    public sealed record BlockAssignmentRecord(
        string FrameId, string BlockId, string AssignmentRole, string AssignmentReason,
        string? AnchorFrameId, long? BoundaryEdgeId, string AssignmentRunId,
        DateTime? CreatedUtc = null);

    public sealed record ProcessingRecord(
        string RunId, string EntityType, string? EntityId, string Stage, string Status,
        DateTime? StartedUtc = null, DateTime? FinishedUtc = null,
        double? CpuSeconds = null, long? PeakMemoryBytes = null,
        long? InputCount = null, long? OutputCount = null,
        string? DetailsJson = null, string? ErrorText = null);

    public sealed record TrackInput(
        string FrameId, string ImageTaskId, int CaptureIndex,
        double? Easting, double? Northing, double? Elevation);

    public sealed record TrackDirection(
        string FrameId, double? AzimuthDeg, double? DistanceM, string? Source);

    private readonly SqliteConnection _connection;
    private bool _disposed;

    public string DatabasePath { get; }
    public string JournalMode { get; }

    public Hce600GlobalGraphStore(string databasePath)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
            throw new ArgumentException("Global graph database path is required.", nameof(databasePath));

        DatabasePath = Path.GetFullPath(databasePath);
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true,
            DefaultTimeout = 30
        };
        _connection = new SqliteConnection(builder.ToString());
        _connection.Open();
        ExecutePragma("foreign_keys=ON");
        ExecutePragma("busy_timeout=30000");
        JournalMode = ExecuteScalarText("PRAGMA journal_mode=WAL;");
        ExecutePragma("synchronous=NORMAL");
        EnsureSchema();
    }

    public static string CreateStableFrameId(string imageTaskId, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(imageTaskId) || string.IsNullOrWhiteSpace(relativePath))
            throw new ArgumentException("ImageTask ID and relative image path are required.");
        string normalized = imageTaskId.Trim().Replace('\\', '/') + "/" +
            relativePath.Trim().Replace('\\', '/').TrimStart('/');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }

    /// <summary>
    /// Calculates a track azimuth from the nearest earlier valid observation at least
    /// minimumDistanceMeters away. If no earlier anchor exists, it uses the next valid
    /// observation. Azimuth is clockwise from grid north; stationary rotations remain null.
    /// </summary>
    public static IReadOnlyList<TrackDirection> CalculateTrackDirections(
        IEnumerable<TrackInput> source, double minimumDistanceMeters = 0.3)
    {
        if (source is null) throw new ArgumentNullException(nameof(source));
        if (!double.IsFinite(minimumDistanceMeters) || minimumDistanceMeters <= 0)
            throw new ArgumentOutOfRangeException(nameof(minimumDistanceMeters));

        TrackInput[] inputs = source.ToArray();
        var result = new List<TrackDirection>();
        foreach (var task in inputs.GroupBy(x => x.ImageTaskId, StringComparer.OrdinalIgnoreCase))
        {
            var ordered = task.OrderBy(x => x.CaptureIndex).ToArray();
            for (int i = 0; i < ordered.Length; i++)
            {
                TrackInput current = ordered[i];
                if (!ValidPosition(current))
                {
                    result.Add(new TrackDirection(current.FrameId, null, null, null));
                    continue;
                }

                TrackInput? anchor = null;
                string direction = "PREVIOUS";
                for (int j = i - 1; j >= 0; j--)
                {
                    if (!ValidPosition(ordered[j])) continue;
                    if (Distance(current, ordered[j]) >= minimumDistanceMeters)
                    {
                        anchor = ordered[j];
                        break;
                    }
                }

                if (anchor is null)
                {
                    direction = "NEXT";
                    for (int j = i + 1; j < ordered.Length; j++)
                    {
                        if (!ValidPosition(ordered[j])) continue;
                        if (Distance(current, ordered[j]) >= minimumDistanceMeters)
                        {
                            anchor = ordered[j];
                            break;
                        }
                    }
                }

                if (anchor is null)
                {
                    result.Add(new TrackDirection(current.FrameId, null, null, null));
                    continue;
                }

                double deltaE = current.Easting!.Value - anchor.Easting!.Value;
                double deltaN = current.Northing!.Value - anchor.Northing!.Value;
                if (direction == "NEXT")
                {
                    deltaE = anchor.Easting!.Value - current.Easting!.Value;
                    deltaN = anchor.Northing!.Value - current.Northing!.Value;
                }

                double distance = Math.Sqrt(deltaE * deltaE + deltaN * deltaN);
                double azimuth = NormalizeDegrees(Math.Atan2(deltaE, deltaN) * 180.0 / Math.PI);
                string directionSource = direction == "PREVIOUS"
                    ? "PREVIOUS:" + anchor.FrameId + "->" + current.FrameId
                    : "NEXT:" + current.FrameId + "->" + anchor.FrameId;
                result.Add(new TrackDirection(current.FrameId, azimuth, distance, directionSource));
            }
        }

        var order = inputs.Select((x, i) => (x.FrameId, i))
            .ToDictionary(x => x.FrameId, x => x.i, StringComparer.OrdinalIgnoreCase);
        return result.OrderBy(x => order.TryGetValue(x.FrameId, out int i) ? i : int.MaxValue).ToArray();
    }

    public int UpsertFrames(IEnumerable<FrameRecord> frames)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(frames);
        using var tx = _connection.BeginTransaction();
        int count = 0;
        foreach (FrameRecord f in frames)
        {
            ValidateFrame(f);
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
INSERT INTO Frames(frame_id,source_image_task_id,source_capture_index,source_filename,source_path,staged_path,
 northing,easting,elevation,yaw_deg,pitch_deg,roll_deg,track_azimuth_deg,track_distance_m,track_direction_source,
 capture_time_utc,image_width,image_height,file_size_bytes,file_hash,frame_status,exclusion_reason,created_utc)
VALUES(@id,@task,@idx,@name,@source,@staged,@n,@e,@h,@yaw,@pitch,@roll,@az,@dist,@dir,@time,@w,@ht,@size,@hash,@status,@reason,@created)
ON CONFLICT(frame_id) DO UPDATE SET
 source_image_task_id=excluded.source_image_task_id,source_capture_index=excluded.source_capture_index,
 source_filename=excluded.source_filename,source_path=excluded.source_path,staged_path=excluded.staged_path,
 northing=excluded.northing,easting=excluded.easting,elevation=excluded.elevation,
 yaw_deg=excluded.yaw_deg,pitch_deg=excluded.pitch_deg,roll_deg=excluded.roll_deg,
 track_azimuth_deg=excluded.track_azimuth_deg,track_distance_m=excluded.track_distance_m,
 track_direction_source=excluded.track_direction_source,capture_time_utc=excluded.capture_time_utc,
 image_width=excluded.image_width,image_height=excluded.image_height,file_size_bytes=excluded.file_size_bytes,
 file_hash=excluded.file_hash,frame_status=excluded.frame_status,exclusion_reason=excluded.exclusion_reason;";
            Add(cmd, "@id", f.FrameId); Add(cmd, "@task", f.SourceImageTaskId);
            Add(cmd, "@idx", f.SourceCaptureIndex); Add(cmd, "@name", f.SourceFilename);
            Add(cmd, "@source", f.SourcePath); Add(cmd, "@staged", f.StagedPath);
            Add(cmd, "@n", f.Northing); Add(cmd, "@e", f.Easting); Add(cmd, "@h", f.Elevation);
            Add(cmd, "@yaw", f.YawDeg); Add(cmd, "@pitch", f.PitchDeg); Add(cmd, "@roll", f.RollDeg);
            Add(cmd, "@az", f.TrackAzimuthDeg); Add(cmd, "@dist", f.TrackDistanceM);
            Add(cmd, "@dir", f.TrackDirectionSource); Add(cmd, "@time", f.CaptureTimeUtc);
            Add(cmd, "@w", f.ImageWidth); Add(cmd, "@ht", f.ImageHeight);
            Add(cmd, "@size", f.FileSizeBytes); Add(cmd, "@hash", f.FileHash);
            Add(cmd, "@status", f.FrameStatus); Add(cmd, "@reason", f.ExclusionReason);
            Add(cmd, "@created", Iso(f.CreatedUtc));
            count += cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return count;
    }

    public int InsertCandidateEdges(IEnumerable<CandidateEdgeRecord> edges)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(edges);
        using var tx = _connection.BeginTransaction();
        int count = 0;
        var seen = new HashSet<(string A, string B, string Channel, string Version)>();
        foreach (CandidateEdgeRecord original in edges)
        {
            CandidateEdgeRecord e = Normalize(original);
            if (!seen.Add((e.FrameIdA, e.FrameIdB, e.Channel, e.AlgorithmVersion))) continue;
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
INSERT INTO CandidateEdges(frame_id_a,frame_id_b,channel,algorithm_version,
 spatial_distance_m,height_difference_m,yaw_difference_deg,track_azimuth_difference_deg,
 retrieval_score,candidate_score,protection_group_id,is_protected,candidate_status,rejection_reason,created_utc)
VALUES(@a,@b,@channel,@version,@distance,@height,@yaw,@track,@retrieval,@score,@group,@protected,@status,@reason,@created)
ON CONFLICT(frame_id_a,frame_id_b,channel,algorithm_version) DO NOTHING;";
            Add(cmd, "@a", e.FrameIdA); Add(cmd, "@b", e.FrameIdB);
            Add(cmd, "@channel", e.Channel); Add(cmd, "@version", e.AlgorithmVersion);
            Add(cmd, "@distance", e.SpatialDistanceM); Add(cmd, "@height", e.HeightDifferenceM);
            Add(cmd, "@yaw", e.YawDifferenceDeg); Add(cmd, "@track", e.TrackAzimuthDifferenceDeg);
            Add(cmd, "@retrieval", e.RetrievalScore); Add(cmd, "@score", e.CandidateScore);
            Add(cmd, "@group", e.ProtectionGroupId); Add(cmd, "@protected", e.IsProtected ? 1 : 0);
            Add(cmd, "@status", e.CandidateStatus); Add(cmd, "@reason", e.RejectionReason);
            Add(cmd, "@created", Iso(e.CreatedUtc ?? DateTime.UtcNow));
            count += cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return count;
    }

    public Dictionary<(string FrameIdA, string FrameIdB, string Channel, string AlgorithmVersion), long>
        LoadCandidateEdgeIdIndex()
    {
        ThrowIfDisposed();
        var result = new Dictionary<(string, string, string, string), long>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT candidate_edge_id,frame_id_a,frame_id_b,channel,algorithm_version FROM CandidateEdges";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string a = reader.GetString(1), b = reader.GetString(2);
            if (string.CompareOrdinal(a, b) > 0) (a, b) = (b, a);
            result[(a, b, reader.GetString(3), reader.GetString(4))] = reader.GetInt64(0);
        }
        return result;
    }

    public long? FindCandidateEdgeId(string frameIdA, string frameIdB, string channel, string algorithmVersion)
    {
        ThrowIfDisposed();
        string a = frameIdA, b = frameIdB;
        if (string.CompareOrdinal(a, b) > 0) (a, b) = (b, a);
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT candidate_edge_id FROM CandidateEdges WHERE frame_id_a=@a AND frame_id_b=@b AND channel=@c AND algorithm_version=@v;";
        Add(cmd, "@a", a); Add(cmd, "@b", b); Add(cmd, "@c", channel); Add(cmd, "@v", algorithmVersion);
        object? value = cmd.ExecuteScalar();
        return value is null || value is DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    public Dictionary<long, long> LoadVerifiedEdgeIdIndex(string verificationRunId)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(verificationRunId))
            throw new ArgumentException("Verification run ID is required.", nameof(verificationRunId));
        var result = new Dictionary<long, long>();
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT candidate_edge_id,verified_edge_id FROM VerifiedEdges WHERE verification_run_id=@run;";
        Add(cmd, "@run", verificationRunId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) result[reader.GetInt64(0)] = reader.GetInt64(1);
        return result;
    }

    /// <summary>Returns the VerifiedEdges primary key for a candidate in one verification run.</summary>
    public long? FindVerifiedEdgeId(long candidateEdgeId, string verificationRunId)
    {
        ThrowIfDisposed();
        if (candidateEdgeId <= 0) throw new ArgumentOutOfRangeException(nameof(candidateEdgeId));
        if (string.IsNullOrWhiteSpace(verificationRunId))
            throw new ArgumentException("Verification run ID is required.", nameof(verificationRunId));
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = @"SELECT verified_edge_id FROM VerifiedEdges
WHERE candidate_edge_id=@candidate AND verification_run_id=@run;";
        Add(cmd, "@candidate", candidateEdgeId);
        Add(cmd, "@run", verificationRunId);
        object? value = cmd.ExecuteScalar();
        return value is null || value is DBNull ? null :
            Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    public int InsertVerifiedEdges(IEnumerable<VerifiedEdgeRecord> edges,
        IEnumerable<CandidateEdgeStatusUpdate>? candidateStatuses = null)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(edges);
        CandidateEdgeStatusUpdate[] statusUpdates = candidateStatuses?.ToArray() ?? Array.Empty<CandidateEdgeStatusUpdate>();
        using var tx = _connection.BeginTransaction();
        int count = 0;
        foreach (VerifiedEdgeRecord e in edges)
        {
            bool angleOk = e.TriangulationAngleDeg.HasValue &&
                double.IsFinite(e.TriangulationAngleDeg.Value) && e.TriangulationAngleDeg.Value >= 3.0;
            bool baselineOk = e.BaselineM.HasValue && double.IsFinite(e.BaselineM.Value) &&
                e.BaselineM.Value >= 2.0 && e.BaselineM.Value <= 15.0;
            if ((e.Is3DEligible || e.IsInitialPairEligible || e.IsInterpassPairEligible) &&
                e.InlierCount <= 0)
                throw new InvalidDataException("A geometrically eligible edge must have at least one verified inlier.");
            if (e.Is3DEligible && (e.ColmapConfig != 2 || !angleOk))
                throw new InvalidDataException("A 3D-eligible edge requires config=2 and triangulation angle >= 3 degrees.");
            if ((e.IsInitialPairEligible || e.IsInterpassPairEligible) &&
                (e.ColmapConfig != 2 || !angleOk || !baselineOk))
                throw new InvalidDataException("Initial/interpass pair eligibility requires config=2, baseline 2-15 m and angle >= 3 degrees.");
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
INSERT OR IGNORE INTO VerifiedEdges(candidate_edge_id,verification_run_id,colmap_config,inlier_count,
 match_count,inlier_ratio,baseline_m,triangulation_angle_deg,reprojection_error,geometry_status,
 is_3d_eligible,is_interpass_pair_eligible,is_initial_pair_eligible,created_utc)
VALUES(@edge,@run,@config,@inliers,@matches,@ratio,@baseline,@angle,@reproj,@status,@eligible,@interpass,@initial,@created);";
            Add(cmd, "@edge", e.CandidateEdgeId); Add(cmd, "@run", e.VerificationRunId);
            Add(cmd, "@config", e.ColmapConfig); Add(cmd, "@inliers", e.InlierCount);
            Add(cmd, "@matches", e.MatchCount); Add(cmd, "@ratio", e.InlierRatio);
            Add(cmd, "@baseline", e.BaselineM); Add(cmd, "@angle", e.TriangulationAngleDeg);
            Add(cmd, "@reproj", e.ReprojectionError); Add(cmd, "@status", e.GeometryStatus);
            Add(cmd, "@eligible", e.Is3DEligible ? 1 : 0);
            Add(cmd, "@interpass", e.IsInterpassPairEligible ? 1 : 0);
            Add(cmd, "@initial", e.IsInitialPairEligible ? 1 : 0);
            Add(cmd, "@created", Iso(e.CreatedUtc ?? DateTime.UtcNow));
            try
            {
                count += cmd.ExecuteNonQuery();
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                SessionBlackBoxLogger.LogStep("HCE600 / Global Graph",
                    "SQLite FOREIGN KEY violation while inserting VerifiedEdges",
                    metrics: new Dictionary<string, string>
                    {
                        ["Table"] = "VerifiedEdges",
                        ["SQL"] = cmd.CommandText,
                        ["CandidateEdgeId"] = e.CandidateEdgeId.ToString(CultureInfo.InvariantCulture),
                        ["VerificationRunId"] = e.VerificationRunId,
                        ["SQLiteErrorCode"] = ex.SqliteErrorCode.ToString(CultureInfo.InvariantCulture),
                        ["Exception"] = ex.ToString()
                    });
                throw;
            }
        }
        if (statusUpdates.Length > 0)
        {
            string[] allowed = { "GENERATED", "PENDING_VERIFICATION", "VERIFIED", "REJECTED", "DEFERRED", "ERROR" };
            using var statusCommand = _connection.CreateCommand();
            statusCommand.Transaction = tx;
            statusCommand.CommandText = "UPDATE CandidateEdges SET candidate_status=@status,rejection_reason=@reason WHERE candidate_edge_id=@id;";
            Add(statusCommand, "@status", "VERIFIED");
            Add(statusCommand, "@reason", null);
            Add(statusCommand, "@id", 0L);
            statusCommand.Prepare();
            foreach (CandidateEdgeStatusUpdate update in statusUpdates)
            {
                if (!allowed.Contains(update.Status, StringComparer.Ordinal))
                    throw new ArgumentOutOfRangeException(nameof(candidateStatuses), "Invalid candidate status: " + update.Status);
                statusCommand.Parameters["@status"].Value = update.Status;
                statusCommand.Parameters["@reason"].Value = update.RejectionReason is null ? DBNull.Value : update.RejectionReason;
                statusCommand.Parameters["@id"].Value = update.CandidateEdgeId;
                if (statusCommand.ExecuteNonQuery() != 1)
                    throw new KeyNotFoundException("Candidate edge not found: " + update.CandidateEdgeId);
            }
        }
        tx.Commit();
        return count;
    }

    public void UpdateCandidateEdgeStatus(long candidateEdgeId, string status, string? rejectionReason = null)
    {
        ThrowIfDisposed();
        string[] allowed = { "GENERATED", "PENDING_VERIFICATION", "VERIFIED", "REJECTED", "DEFERRED", "ERROR" };
        if (!allowed.Contains(status, StringComparer.Ordinal))
            throw new ArgumentOutOfRangeException(nameof(status));
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "UPDATE CandidateEdges SET candidate_status=@status,rejection_reason=@reason WHERE candidate_edge_id=@id;";
        Add(cmd, "@status", status); Add(cmd, "@reason", rejectionReason); Add(cmd, "@id", candidateEdgeId);
        if (cmd.ExecuteNonQuery() != 1)
            throw new KeyNotFoundException("Candidate edge not found: " + candidateEdgeId);
    }

    public int ReplaceBlockAssignments(string assignmentRunId, IEnumerable<BlockAssignmentRecord> assignments,
        CancellationToken cancellationToken = default, Action<string>? progress = null)
    {
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(assignmentRunId))
            throw new ArgumentException("Assignment run ID is required.", nameof(assignmentRunId));
        ArgumentNullException.ThrowIfNull(assignments);
        BlockAssignmentRecord[] rows = assignments.ToArray();
        using var tx = _connection.BeginTransaction();
        using (var delete = _connection.CreateCommand())
        {
            delete.Transaction = tx;
            delete.CommandText = "DELETE FROM BlockAssignments WHERE assignment_run_id=@run;";
            Add(delete, "@run", assignmentRunId);
            delete.ExecuteNonQuery();
        }

        int count = 0;
        using (var cmd = _connection.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = @"
INSERT INTO BlockAssignments(frame_id,block_id,assignment_role,assignment_reason,anchor_frame_id,
 boundary_edge_id,assignment_run_id,created_utc)
VALUES(@frame,@block,@role,@reason,@anchor,@edge,@run,@created);";
            Add(cmd, "@frame", ""); Add(cmd, "@block", ""); Add(cmd, "@role", "");
            Add(cmd, "@reason", ""); Add(cmd, "@anchor", null); Add(cmd, "@edge", null);
            Add(cmd, "@run", assignmentRunId); Add(cmd, "@created", Iso(DateTime.UtcNow));
            cmd.Prepare();
            foreach (BlockAssignmentRecord a in rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.Equals(a.AssignmentRunId, assignmentRunId, StringComparison.Ordinal))
                    throw new InvalidDataException("Assignment run ID mismatch.");
                cmd.Parameters["@frame"].Value = a.FrameId;
                cmd.Parameters["@block"].Value = a.BlockId;
                cmd.Parameters["@role"].Value = a.AssignmentRole;
                cmd.Parameters["@reason"].Value = a.AssignmentReason;
                cmd.Parameters["@anchor"].Value = a.AnchorFrameId is null ? DBNull.Value : a.AnchorFrameId;
                cmd.Parameters["@edge"].Value = a.BoundaryEdgeId.HasValue ? a.BoundaryEdgeId.Value : DBNull.Value;
                cmd.Parameters["@run"].Value = a.AssignmentRunId;
                cmd.Parameters["@created"].Value = Iso(a.CreatedUtc ?? DateTime.UtcNow);
                try { count += cmd.ExecuteNonQuery(); }
                catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
                {
                    SessionBlackBoxLogger.LogStep("HCE600 / Global Graph",
                        "SQLite FOREIGN KEY violation while inserting BlockAssignments",
                        metrics: new Dictionary<string, string>
                        {
                            ["Table"] = "BlockAssignments", ["SQL"] = cmd.CommandText,
                            ["FrameId"] = a.FrameId, ["AnchorFrameId"] = a.AnchorFrameId ?? string.Empty,
                            ["BoundaryVerifiedEdgeId"] = a.BoundaryEdgeId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                            ["AssignmentRunId"] = a.AssignmentRunId,
                            ["SQLiteErrorCode"] = ex.SqliteErrorCode.ToString(CultureInfo.InvariantCulture),
                            ["Exception"] = ex.ToString()
                        });
                    throw;
                }
                if ((count & 511) == 0) progress?.Invoke($"BlockAssignments SQLite: saved {count:N0}/{rows.Length:N0} rows.");
            }
        }
        tx.Commit();
        return count;
    }

    public long InsertProcessingRecord(ProcessingRecord record)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(record);
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = @"
INSERT INTO ProcessingRecords(run_id,entity_type,entity_id,stage,status,started_utc,finished_utc,
 cpu_seconds,peak_memory_bytes,input_count,output_count,details_json,error_text)
VALUES(@run,@type,@id,@stage,@status,@started,@finished,@cpu,@memory,@input,@output,@details,@error);
SELECT last_insert_rowid();";
        Add(cmd, "@run", record.RunId); Add(cmd, "@type", record.EntityType);
        Add(cmd, "@id", record.EntityId); Add(cmd, "@stage", record.Stage);
        Add(cmd, "@status", record.Status); Add(cmd, "@started", Iso(record.StartedUtc));
        Add(cmd, "@finished", Iso(record.FinishedUtc)); Add(cmd, "@cpu", record.CpuSeconds);
        Add(cmd, "@memory", record.PeakMemoryBytes); Add(cmd, "@input", record.InputCount);
        Add(cmd, "@output", record.OutputCount); Add(cmd, "@details", record.DetailsJson);
        Add(cmd, "@error", record.ErrorText);
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public long CountRows(string tableName)
    {
        ThrowIfDisposed();
        string table = tableName switch
        {
            "Frames" or "CandidateEdges" or "VerifiedEdges" or "BlockAssignments" or "ProcessingRecords" => tableName,
            _ => throw new ArgumentOutOfRangeException(nameof(tableName))
        };
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM " + table + ";";
        return Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private void EnsureSchema()
    {
        long version = Convert.ToInt64(ExecuteScalarText("PRAGMA user_version;"), CultureInfo.InvariantCulture);
        if (version > SchemaVersion)
            throw new InvalidDataException($"Global graph schema {version} is newer than supported {SchemaVersion}.");
        if (version == SchemaVersion) return;

        using var tx = _connection.BeginTransaction();
        using var cmd = _connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
CREATE TABLE IF NOT EXISTS Frames(
 frame_id TEXT PRIMARY KEY NOT NULL,
 source_image_task_id TEXT NOT NULL,
 source_capture_index INTEGER NOT NULL,
 source_filename TEXT NOT NULL,
 source_path TEXT NOT NULL,
 staged_path TEXT NULL,
 northing REAL NULL,
 easting REAL NULL,
 elevation REAL NULL,
 yaw_deg REAL NULL,
 pitch_deg REAL NULL,
 roll_deg REAL NULL,
 track_azimuth_deg REAL NULL,
 track_distance_m REAL NULL,
 track_direction_source TEXT NULL,
 capture_time_utc TEXT NULL,
 image_width INTEGER NULL,
 image_height INTEGER NULL,
 file_size_bytes INTEGER NOT NULL DEFAULT 0,
 file_hash TEXT NOT NULL DEFAULT '',
 frame_status TEXT NOT NULL CHECK(frame_status IN ('VALID','SUSPECT','INVALID_IMAGE','INVALID_COORDINATES','EXCLUDED_MANUAL','PENDING_REVIEW')),
 exclusion_reason TEXT NULL,
 created_utc TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS IX_Frames_Task_Order ON Frames(source_image_task_id,source_capture_index);
CREATE INDEX IF NOT EXISTS IX_Frames_Position ON Frames(northing,easting);
CREATE INDEX IF NOT EXISTS IX_Frames_Status ON Frames(frame_status);
CREATE INDEX IF NOT EXISTS IX_Frames_Hash ON Frames(file_hash);
CREATE INDEX IF NOT EXISTS IX_Frames_CaptureTime ON Frames(capture_time_utc);

CREATE TABLE IF NOT EXISTS CandidateEdges(
 candidate_edge_id INTEGER PRIMARY KEY AUTOINCREMENT,
 frame_id_a TEXT NOT NULL REFERENCES Frames(frame_id),
 frame_id_b TEXT NOT NULL REFERENCES Frames(frame_id),
 channel TEXT NOT NULL CHECK(channel IN ('SEQUENTIAL','SPATIAL','TURNING','RETURN_LOOP','VISUAL_RETRIEVAL','CROSS_IMAGE_TASK_SPATIAL_EXHAUSTIVE')),
 algorithm_version TEXT NOT NULL,
 spatial_distance_m REAL NULL,
 height_difference_m REAL NULL,
 yaw_difference_deg REAL NULL,
 track_azimuth_difference_deg REAL NULL,
 retrieval_score REAL NULL,
 candidate_score REAL NULL,
 protection_group_id TEXT NULL,
 is_protected INTEGER NOT NULL DEFAULT 0 CHECK(is_protected IN (0,1)),
 candidate_status TEXT NOT NULL CHECK(candidate_status IN ('GENERATED','PENDING_VERIFICATION','VERIFIED','REJECTED','DEFERRED','ERROR')),
 rejection_reason TEXT NULL,
 created_utc TEXT NOT NULL,
 CHECK(frame_id_a < frame_id_b),
 UNIQUE(frame_id_a,frame_id_b,channel,algorithm_version)
);
CREATE INDEX IF NOT EXISTS IX_CandidateEdges_A_B ON CandidateEdges(frame_id_a,frame_id_b);
CREATE INDEX IF NOT EXISTS IX_CandidateEdges_Channel_Status ON CandidateEdges(channel,candidate_status);
CREATE INDEX IF NOT EXISTS IX_CandidateEdges_Status_Score ON CandidateEdges(candidate_status,candidate_score);
CREATE INDEX IF NOT EXISTS IX_CandidateEdges_A_Channel ON CandidateEdges(frame_id_a,channel);
CREATE INDEX IF NOT EXISTS IX_CandidateEdges_B_Channel ON CandidateEdges(frame_id_b,channel);

CREATE TABLE IF NOT EXISTS VerifiedEdges(
 verified_edge_id INTEGER PRIMARY KEY AUTOINCREMENT,
 candidate_edge_id INTEGER NOT NULL REFERENCES CandidateEdges(candidate_edge_id),
 verification_run_id TEXT NOT NULL,
 colmap_config INTEGER NULL,
 inlier_count INTEGER NOT NULL DEFAULT 0,
 match_count INTEGER NULL,
 inlier_ratio REAL NULL,
 baseline_m REAL NULL,
 triangulation_angle_deg REAL NULL,
 reprojection_error REAL NULL,
 geometry_status TEXT NOT NULL CHECK(geometry_status IN ('GEOMETRY_VALID','CALIBRATED_LOW_PARALLAX','PLANAR_ONLY','DEGENERATE','UNCALIBRATED','NO_INLIERS','VERIFICATION_ERROR')),
 is_3d_eligible INTEGER NOT NULL CHECK(is_3d_eligible IN (0,1)),
 is_interpass_pair_eligible INTEGER NOT NULL CHECK(is_interpass_pair_eligible IN (0,1)),
 is_initial_pair_eligible INTEGER NOT NULL CHECK(is_initial_pair_eligible IN (0,1)),
 created_utc TEXT NOT NULL,
 UNIQUE(candidate_edge_id,verification_run_id)
);
CREATE INDEX IF NOT EXISTS IX_VerifiedEdges_Run_Status ON VerifiedEdges(verification_run_id,geometry_status);
CREATE INDEX IF NOT EXISTS IX_VerifiedEdges_Config_Inliers ON VerifiedEdges(colmap_config,inlier_count);
CREATE INDEX IF NOT EXISTS IX_VerifiedEdges_3D ON VerifiedEdges(is_3d_eligible,triangulation_angle_deg,baseline_m);
CREATE INDEX IF NOT EXISTS IX_VerifiedEdges_Interpass ON VerifiedEdges(is_interpass_pair_eligible,verification_run_id);
CREATE INDEX IF NOT EXISTS IX_VerifiedEdges_Initial ON VerifiedEdges(is_initial_pair_eligible,verification_run_id);

CREATE TABLE IF NOT EXISTS BlockAssignments(
 assignment_id INTEGER PRIMARY KEY AUTOINCREMENT,
 frame_id TEXT NOT NULL REFERENCES Frames(frame_id),
 block_id TEXT NOT NULL,
 assignment_role TEXT NOT NULL CHECK(assignment_role IN ('PRIMARY','CONTEXT')),
 assignment_reason TEXT NOT NULL,
 anchor_frame_id TEXT NULL REFERENCES Frames(frame_id),
 boundary_edge_id INTEGER NULL REFERENCES VerifiedEdges(verified_edge_id),
 assignment_run_id TEXT NOT NULL,
 created_utc TEXT NOT NULL,
 UNIQUE(frame_id,block_id,assignment_role,assignment_run_id)
);
CREATE UNIQUE INDEX IF NOT EXISTS UX_BlockAssignments_OnePrimary
 ON BlockAssignments(frame_id,assignment_run_id) WHERE assignment_role='PRIMARY';
CREATE INDEX IF NOT EXISTS IX_BlockAssignments_Block_Role ON BlockAssignments(assignment_run_id,block_id,assignment_role);
CREATE INDEX IF NOT EXISTS IX_BlockAssignments_Frame ON BlockAssignments(frame_id,assignment_run_id);

CREATE TABLE IF NOT EXISTS ProcessingRecords(
 record_id INTEGER PRIMARY KEY AUTOINCREMENT,
 run_id TEXT NOT NULL,
 entity_type TEXT NOT NULL,
 entity_id TEXT NULL,
 stage TEXT NOT NULL,
 status TEXT NOT NULL CHECK(status IN ('PENDING','RUNNING','SUCCESS','WARNING','FAILED','CANCELLED','RECOVERED')),
 started_utc TEXT NULL,
 finished_utc TEXT NULL,
 cpu_seconds REAL NULL,
 peak_memory_bytes INTEGER NULL,
 input_count INTEGER NULL,
 output_count INTEGER NULL,
 details_json TEXT NULL,
 error_text TEXT NULL
);
CREATE INDEX IF NOT EXISTS IX_ProcessingRecords_Run_Stage ON ProcessingRecords(run_id,stage,status);
CREATE INDEX IF NOT EXISTS IX_ProcessingRecords_Entity ON ProcessingRecords(entity_type,entity_id);
PRAGMA user_version=1;";
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    private static CandidateEdgeRecord Normalize(CandidateEdgeRecord e)
    {
        if (string.IsNullOrWhiteSpace(e.FrameIdA) || string.IsNullOrWhiteSpace(e.FrameIdB) ||
            string.Equals(e.FrameIdA, e.FrameIdB, StringComparison.Ordinal))
            throw new InvalidDataException("Candidate edge requires two different frame IDs.");
        if (string.CompareOrdinal(e.FrameIdA, e.FrameIdB) <= 0) return e;
        return e with { FrameIdA = e.FrameIdB, FrameIdB = e.FrameIdA };
    }

    private static void ValidateFrame(FrameRecord f)
    {
        if (string.IsNullOrWhiteSpace(f.FrameId) || string.IsNullOrWhiteSpace(f.SourceImageTaskId) ||
            string.IsNullOrWhiteSpace(f.SourcePath) || string.IsNullOrWhiteSpace(f.SourceFilename))
            throw new InvalidDataException("Frame identity, ImageTask, filename and source path are required.");
        bool hasCoordinates = f.Northing.HasValue && f.Easting.HasValue && f.Elevation.HasValue &&
            double.IsFinite(f.Northing.Value) && double.IsFinite(f.Easting.Value) && double.IsFinite(f.Elevation.Value);
        if (string.Equals(f.FrameStatus, "VALID", StringComparison.Ordinal) && !hasCoordinates)
            throw new InvalidDataException("VALID frame requires finite E/N/H; invalid frames remain in the registry with nullable coordinates.");
        if (f.YawDeg.HasValue && !double.IsFinite(f.YawDeg.Value) ||
            f.PitchDeg.HasValue && !double.IsFinite(f.PitchDeg.Value) ||
            f.RollDeg.HasValue && !double.IsFinite(f.RollDeg.Value))
            throw new InvalidDataException("Optional orientation values must be finite or null.");
    }

    private static bool ValidPosition(TrackInput x) =>
        x.Easting.HasValue && x.Northing.HasValue &&
        double.IsFinite(x.Easting.Value) && double.IsFinite(x.Northing.Value);

    private static double Distance(TrackInput a, TrackInput b)
    {
        double de = a.Easting!.Value - b.Easting!.Value;
        double dn = a.Northing!.Value - b.Northing!.Value;
        return Math.Sqrt(de * de + dn * dn);
    }

    private static double NormalizeDegrees(double value) => (value % 360.0 + 360.0) % 360.0;
    private static string Iso(DateTime? value) => value.HasValue
        ? value.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) : null!;

    private static void Add(SqliteCommand command, string name, object? value) =>
        command.Parameters.AddWithValue(name, value ?? DBNull.Value);

    private void ExecutePragma(string pragma)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "PRAGMA " + pragma + ";";
        cmd.ExecuteNonQuery();
    }

    private string ExecuteScalarText(string sql)
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar(), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(Hce600GlobalGraphStore));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _connection.Dispose();
    }
}
