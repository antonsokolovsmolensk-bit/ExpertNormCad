using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Buffers.Binary;
using Microsoft.Data.Sqlite;

namespace ExpertNormCAD.Core;

/// <summary>
/// Writes the already-established local E/N/H camera-center observations from
/// posFile_NE.txt into the COLMAP 4.1 pose_priors table. The database is the
/// disposable per-block workspace database; source photos and sidecars are read-only.
/// Roll/Pitch/Yaw are intentionally not injected as gravity priors until the
/// HCE600 R_c^n convention and camera/body extrinsics are independently verified.
/// </summary>
public static class Hce600ColmapPosePriors
{
    public const string AlgorithmVersion = "local-cartesian-position-priors-v1";
    public sealed record Result(int Matched, int Inserted, int Missing, int Ambiguous, string ReportPath)
    {
        public bool Usable => Inserted >= 3;
        public string Summary => $"COLMAP local Cartesian pose priors: inserted {Inserted}; matched {Matched}; missing {Missing}; ambiguous {Ambiguous}.";
    }

    public static Result ApplyLocalPositionPriors(
        string databasePath,
        string taskDirectory,
        IReadOnlyList<string> sourceImages,
        string reportPath,
        string? sidecarFilePath = null)
    {
        if (!File.Exists(databasePath)) throw new FileNotFoundException("COLMAP database not found.", databasePath);
        if (!Directory.Exists(taskDirectory)) throw new DirectoryNotFoundException("HCE600 task directory not found.");
        string sidecar = string.IsNullOrWhiteSpace(sidecarFilePath)
            ? Path.Combine(taskDirectory, "posFile_NE.txt") : Path.GetFullPath(sidecarFilePath);
        if (!File.Exists(sidecar)) throw new FileNotFoundException("posFile_NE.txt not found; no local pose priors can be supplied.", sidecar);

        var parsed = FieldPosNeFileParser.Parse(File.ReadAllText(sidecar));
        if (parsed.Errors.Count > 0) throw new InvalidDataException("posFile_NE.txt contains parsing errors: " + string.Join("; ", parsed.Errors));
        var poseGroups = parsed.Records
            .Where(x => !string.IsNullOrWhiteSpace(x.ImageName))
            .GroupBy(x => Path.GetFileName(x.ImageName!.Trim()), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count() == 1 ? g.Single() : null, StringComparer.OrdinalIgnoreCase);
        var sourceNameCounts = sourceImages
            .GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWrite
        }.ToString());
        connection.Open();

        using (var schema = connection.CreateCommand())
        {
            schema.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='pose_priors';";
            if (Convert.ToInt32(schema.ExecuteScalar(), CultureInfo.InvariantCulture) != 1)
                throw new InvalidDataException("COLMAP database does not contain pose_priors table; expected COLMAP 4.1+ schema.");
        }

        var rows = new List<(string Source, string ColmapName, long ImageId, long CameraId, FieldPosNeFileRecord Pose, string Status)>();
        int missing = 0, ambiguous = 0;
        using (var lookup = connection.CreateCommand())
        {
            lookup.CommandText = "SELECT image_id, camera_id FROM images WHERE name=$name LIMIT 2;";
            foreach (string source in sourceImages)
            {
                string name = Path.GetFileName(source);
                string colmapName = Path.GetRelativePath(taskDirectory, source).Replace('\\', '/');
                poseGroups.TryGetValue(name, out var pose);
                if (sourceNameCounts[name] != 1 || pose is null)
                {
                    ambiguous++;
                    rows.Add((source, colmapName, 0, 0, pose ?? new FieldPosNeFileRecord(), "AMBIGUOUS_SOURCE_OR_POSE"));
                    continue;
                }
                lookup.Parameters.Clear();
                lookup.Parameters.AddWithValue("$name", colmapName);
                using var reader = lookup.ExecuteReader();
                if (!reader.Read())
                {
                    missing++;
                    rows.Add((source, colmapName, 0, 0, pose, "COLMAP_IMAGE_NOT_FOUND"));
                    continue;
                }
                long imageId = reader.GetInt64(0);
                long cameraId = reader.GetInt64(1);
                if (reader.Read())
                {
                    ambiguous++;
                    rows.Add((source, colmapName, imageId, cameraId, pose, "DUPLICATE_COLMAP_IMAGE"));
                    continue;
                }
                if (!pose.Easting.HasValue || !pose.Northing.HasValue || !pose.Elevation.HasValue ||
                    !double.IsFinite(pose.Easting.Value) || !double.IsFinite(pose.Northing.Value) ||
                    !double.IsFinite(pose.Elevation.Value))
                {
                    missing++;
                    rows.Add((source, colmapName, imageId, cameraId, pose, "INCOMPLETE_LOCAL_ENH"));
                    continue;
                }
                rows.Add((source, colmapName, imageId, cameraId, pose, "READY"));
            }
        }

        int inserted = 0;
        using (var transaction = connection.BeginTransaction())
        using (var delete = connection.CreateCommand())
        using (var insert = connection.CreateCommand())
        {
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM pose_priors WHERE corr_data_id=$imageId AND corr_sensor_id=$cameraId AND corr_sensor_type=0;";
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO pose_priors (pose_prior_id,corr_data_id,corr_sensor_id,corr_sensor_type,position,position_covariance,coordinate_system,gravity) VALUES(NULL,$imageId,$cameraId,0,$position,NULL,1,NULL);";
            foreach (var row in rows.Where(x => x.Status == "READY"))
            {
                delete.Parameters.Clear();
                delete.Parameters.AddWithValue("$imageId", row.ImageId);
                delete.Parameters.AddWithValue("$cameraId", row.CameraId);
                delete.ExecuteNonQuery();

                insert.Parameters.Clear();
                insert.Parameters.AddWithValue("$imageId", row.ImageId);
                insert.Parameters.AddWithValue("$cameraId", row.CameraId);
                insert.Parameters.AddWithValue("$position", PackPosition(
                    row.Pose.Easting!.Value, row.Pose.Northing!.Value, row.Pose.Elevation!.Value));
                insert.ExecuteNonQuery();
                inserted++;
            }
            transaction.Commit();
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(reportPath))!);
        var csv = new StringBuilder("SourceImage,COLMAPImage,ImageId,CameraId,E_local,N_local,H_local,Roll_raw,Pitch_raw,Yaw_raw,Status\n");
        foreach (var row in rows)
        {
            csv.AppendLine(string.Join(",", new[]
            {
                Q(row.Source), Q(row.ColmapName),
                row.ImageId.ToString(CultureInfo.InvariantCulture),
                row.CameraId.ToString(CultureInfo.InvariantCulture),
                N(row.Pose.Easting), N(row.Pose.Northing), N(row.Pose.Elevation),
                N(row.Pose.Roll), N(row.Pose.Pitch), N(row.Pose.Yaw), Q(row.Status)
            }));
        }
        csv.AppendLine("# Position order is E,N,H from posFile_NE.txt; coordinate_system=CARTESIAN (COLMAP enum 1).");
        csv.AppendLine("# Position covariance is left unset; COLMAP applies its documented fallback prior uncertainty.");
        csv.AppendLine("# Roll/Pitch/Yaw are reported only; no gravity/orientation prior is injected before R_c^n and camera extrinsics are verified.");
        File.WriteAllText(reportPath, csv.ToString(), new UTF8Encoding(true));
        return new Result(rows.Count(x => x.Status == "READY"), inserted, missing, ambiguous, reportPath);
    }

    private static byte[] PackPosition(double east, double north, double height)
    {
        var bytes = new byte[24];
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(0, 8), BitConverter.DoubleToInt64Bits(east));
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(8, 8), BitConverter.DoubleToInt64Bits(north));
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(16, 8), BitConverter.DoubleToInt64Bits(height));
        return bytes;
    }

    private static string N(double? value) => value.HasValue
        ? value.Value.ToString("R", CultureInfo.InvariantCulture) : string.Empty;
    private static string Q(string? value) => "\"" + (value ?? string.Empty).Replace("\"", "\"\"") + "\"";
}
