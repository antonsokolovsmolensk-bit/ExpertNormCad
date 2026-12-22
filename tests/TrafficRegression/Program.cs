using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;
using Microsoft.Data.Sqlite;
using OpenCvSharp;
using System.Threading;
using System.Threading.Tasks;

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

string root = Path.Combine(Path.GetTempPath(), "TrafficRegression_" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var newObjectCard = new CompanyObjectCard();
    Require(newObjectCard.ObjectId.Length == 32, "New object cards must use a full 128-bit GUID ObjectId.");
    var legacyObjectCard = new CompanyObjectCard { ObjectId = "A1B2C3D4" };
    Require(legacyObjectCard.ObjectId == "A1B2C3D4", "Legacy short ObjectId values must remain unchanged.");

    var projectIdentity = new UnifiedProjectModel { ObjectId = newObjectCard.ObjectId };
    var roundTrip = JsonSerializer.Deserialize<UnifiedProjectModel>(JsonSerializer.Serialize(projectIdentity));
    Require(roundTrip?.ObjectId == newObjectCard.ObjectId, "Project ObjectId did not survive JSON serialization.");

    string objectRoot = Path.Combine(root, "traffic-object-data");
    string objectId = "A1B2C3D4";
    string databasePath = TrafficAnalysisStore.Initialize(objectRoot, objectId);
    Require(File.Exists(databasePath), "Traffic SQLite database was not created.");
    Require(databasePath.EndsWith(Path.Combine("Traffic", objectId, "TrafficAnalysis.sqlite"), StringComparison.OrdinalIgnoreCase),
        "Traffic database path is not isolated under the object-specific Traffic directory.");

    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadWrite,
        Pooling = false,
        ForeignKeys = true
    }.ToString()))
    {
        connection.Open();
        using var version = connection.CreateCommand();
        version.CommandText = "PRAGMA user_version;";
        Require(Convert.ToInt32(version.ExecuteScalar(), CultureInfo.InvariantCulture) == 1,
            "Traffic schema version was not set to 1.");

        using var tables = connection.CreateCommand();
        tables.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN " +
            "('traffic_analyses','traffic_videos','traffic_tracks','traffic_crossings','traffic_interval_totals','traffic_schema_migrations');";
        Require(Convert.ToInt32(tables.ExecuteScalar(), CultureInfo.InvariantCulture) == 6,
            "Traffic schema is missing required tables.");

        using var migrations = connection.CreateCommand();
        migrations.CommandText = "SELECT COUNT(*) FROM traffic_schema_migrations WHERE version=1 AND migration_name='InitialTrafficSchema';";
        Require(Convert.ToInt32(migrations.ExecuteScalar(), CultureInfo.InvariantCulture) == 1,
            "Traffic migration audit row is missing or duplicated.");
    }

    string repeatedPath = TrafficAnalysisStore.Initialize(objectRoot, objectId);
    Require(string.Equals(databasePath, repeatedPath, StringComparison.OrdinalIgnoreCase),
        "Traffic database path changed between initialization calls.");

    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadOnly,
        Pooling = false
    }.ToString()))
    {
        connection.Open();
        using var migrations = connection.CreateCommand();
        migrations.CommandText = "SELECT COUNT(*) FROM traffic_schema_migrations;";
        Require(Convert.ToInt32(migrations.ExecuteScalar(), CultureInfo.InvariantCulture) == 1,
            "Traffic initialization is not idempotent.");
    }

    string secondObjectPath = TrafficAnalysisStore.GetDatabasePath(objectRoot, "SECOND01");
    Require(!string.Equals(databasePath, secondObjectPath, StringComparison.OrdinalIgnoreCase),
        "Different objects resolve to the same Traffic database.");

    bool rejectedTraversal = false;
    try { TrafficAnalysisStore.GetDatabasePath(objectRoot, "../HCE600_Stitch_Current"); }
    catch (ArgumentException) { rejectedTraversal = true; }
    Require(rejectedTraversal, "Traffic database path accepted an unsafe ObjectId.");

    // Exercise the bounded streaming decoder with a synthetic local video.
    string sampleVideo = Path.Combine(root, "traffic-stream-test.avi");
    using (var writer = new VideoWriter())
    {
        Require(writer.Open(sampleVideo, FourCC.MJPG, 10.0, new Size(64, 48)),
            "OpenCV could not create the synthetic Traffic decoder test video.");
        for (int i = 0; i < 12; i++)
        {
            using var image = new Mat(48, 64, MatType.CV_8UC3, new Scalar(i * 10, 30, 60));
            writer.Write(image);
        }
    }

    long previousFrame = -1;
    var streamResult = await TrafficVideoStreamProcessor.ProcessAsync(
        sampleVideo,
        async (frame, token) =>
        {
            Require(frame.FrameIndex == previousFrame + 1, "Traffic decoder emitted frames out of source order.");
            Require(frame.Width == 64 && frame.Height == 48, "Traffic decoder returned unexpected frame dimensions.");
            previousFrame = frame.FrameIndex;
            await Task.Delay(2, token);
        },
        bufferCapacity: 2);
    Require(streamResult.ProcessedFrameCount == 12 && streamResult.DecodedFrameCount == 12,
        "Traffic decoder did not deliver all frames from the synthetic video.");
    Require(streamResult.BufferCapacity == 2, "Traffic decoder did not retain the requested bounded buffer size.");

    using (var cancel = new CancellationTokenSource())
    {
        bool cancellationObserved = false;
        try
        {
            await TrafficVideoStreamProcessor.ProcessAsync(
                sampleVideo,
                (frame, token) =>
                {
                    if (frame.FrameIndex >= 1) cancel.Cancel();
                    return ValueTask.CompletedTask;
                },
                bufferCapacity: 1,
                cancellationToken: cancel.Token);
        }
        catch (OperationCanceledException)
        {
            cancellationObserved = true;
        }
        Require(cancellationObserved, "Traffic decoder did not propagate cancellation.");
    }

    Console.WriteLine("Traffic object identity and isolated SQLite migration regression: PASS");
}
finally
{
    try { Directory.Delete(root, true); } catch { }
}
