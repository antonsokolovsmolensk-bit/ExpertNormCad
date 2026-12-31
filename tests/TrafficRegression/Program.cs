using System;
using ClosedXML.Excel;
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
    string sharedModelDirectory = TrafficObjectDataRootResolver.GetSharedTrafficModelDirectory(objectRoot);
    Require(sharedModelDirectory == Path.GetFullPath(Path.Combine(objectRoot, "Models", "Traffic")),
        "YOLOX model storage must be shared under the persistent user data root, not an object or application directory.");
    string sharedModelPath = Path.Combine(sharedModelDirectory, "object_detection_yolox_2022nov.onnx");
    Require(sharedModelPath.EndsWith(Path.Combine("Models", "Traffic", "object_detection_yolox_2022nov.onnx"), StringComparison.OrdinalIgnoreCase),
        "YOLOX shared model path does not match the persistent storage contract.");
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
        Require(Convert.ToInt32(version.ExecuteScalar(), CultureInfo.InvariantCulture) == 2,
            "Traffic schema version was not migrated to per-gate interval totals.");

        using var tables = connection.CreateCommand();
        tables.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN " +
            "('traffic_analyses','traffic_videos','traffic_tracks','traffic_crossings','traffic_interval_totals','traffic_schema_migrations');";
        Require(Convert.ToInt32(tables.ExecuteScalar(), CultureInfo.InvariantCulture) == 6,
            "Traffic schema is missing required tables.");

        using var migrations = connection.CreateCommand();
        migrations.CommandText = "SELECT COUNT(*) FROM traffic_schema_migrations WHERE version=1 AND migration_name='InitialTrafficSchema';";
        Require(Convert.ToInt32(migrations.ExecuteScalar(), CultureInfo.InvariantCulture) == 1,
            "Initial Traffic migration audit row is missing or duplicated.");
        using var gateColumn = connection.CreateCommand();
        gateColumn.CommandText = "SELECT COUNT(*) FROM pragma_table_info('traffic_interval_totals') WHERE name='gate_id';";
        Require(Convert.ToInt32(gateColumn.ExecuteScalar(), CultureInfo.InvariantCulture) == 1,
            "Traffic interval totals must persist GateId for separate approach counts.");
        using var gateMigration = connection.CreateCommand();
        gateMigration.CommandText = "SELECT COUNT(*) FROM traffic_schema_migrations WHERE version=2 AND migration_name='TrafficIntervalTotalsByGate';";
        Require(Convert.ToInt32(gateMigration.ExecuteScalar(), CultureInfo.InvariantCulture) == 1,
            "Per-gate interval migration audit row is missing or duplicated.");
    }

    const string reviewAnalysis = "REVIEW_ANALYSIS";
    const string reviewVideo = "REVIEW_VIDEO";
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false, ForeignKeys = true
    }.ToString()))
    {
        connection.Open();
        using var transaction = connection.BeginTransaction();
        void Seed(string sql)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        Seed($"""
            INSERT INTO traffic_analyses
            (analysis_id,object_id,status,model_name,model_version,configuration_json,source_duration_seconds,
             observed_vehicle_count,created_utc,completed_utc,is_published)
            VALUES ('{reviewAnalysis}','{objectId}','COMPLETED','YOLOX-S','test','null',1800,1,
                    '2026-12-22T00:00:00Z','2026-12-22T00:00:01Z',0);
            """);
        Seed($"""
            INSERT INTO traffic_videos
            (video_id,analysis_id,source_path,source_file_name,sha256,duration_seconds,frame_rate,width,height)
            VALUES ('{reviewVideo}','{reviewAnalysis}','test.avi','test.avi','hash',1800,10,64,48);
            """);
        Seed($"""
            INSERT INTO traffic_tracks
            (track_id,analysis_id,video_id,tracker_local_id,vehicle_category,axle_count,axle_review_status,
             first_seen_seconds,last_seen_seconds,confidence)
            VALUES ('{reviewAnalysis}_T-01','{reviewAnalysis}','{reviewVideo}','T-01','OTHER',NULL,'NEEDS_REVIEW',1,20,0.8);
            """);
        Seed($"""
            INSERT INTO traffic_tracks
            (track_id,analysis_id,video_id,tracker_local_id,vehicle_category,axle_count,axle_review_status,
             first_seen_seconds,last_seen_seconds,confidence)
            VALUES ('{reviewAnalysis}_T-02','{reviewAnalysis}','{reviewVideo}','T-02','OTHER',NULL,'NEEDS_REVIEW',1,20,0.8);
            """);
        Seed($"""
            INSERT INTO traffic_crossings
            (crossing_id,analysis_id,video_id,track_id,gate_id,direction,crossing_seconds,
             vehicle_category,axle_count,equivalent_factor,is_counted)
            VALUES ('CROSSING-01','{reviewAnalysis}','{reviewVideo}','{reviewAnalysis}_T-01',
                    'GATE_01','FORWARD',10,'OTHER',NULL,1.0,1);
            """);
        Seed($"""
            INSERT INTO traffic_crossings
            (crossing_id,analysis_id,video_id,track_id,gate_id,direction,crossing_seconds,
             vehicle_category,axle_count,equivalent_factor,is_counted)
            VALUES ('CROSSING-02','{reviewAnalysis}','{reviewVideo}','{reviewAnalysis}_T-01',
                    'GATE_02','REVERSE',12,'OTHER',NULL,1.0,1);
            """);
        Seed($"""
            INSERT INTO traffic_crossings
            (crossing_id,analysis_id,video_id,track_id,gate_id,direction,crossing_seconds,
             vehicle_category,axle_count,equivalent_factor,is_counted)
            VALUES ('CROSSING-03','{reviewAnalysis}','{reviewVideo}','{reviewAnalysis}_T-02',
                    'GATE_01','FORWARD',11,'OTHER',NULL,1.0,1);
            """);
        transaction.Commit();
    }

    var confirmedReview = TrafficAnalysisStore.SaveManualReview(databasePath, reviewAnalysis,
        new[]
        {
            new TrafficManualReviewRecord("T-01", TrafficVehicleCategory.TwoAxleHeavyTruck, 4, true),
            new TrafficManualReviewRecord("T-02", TrafficVehicleCategory.TwoAxleHeavyTruck, 4, true)
        },
        durationSeconds: 1800);
    Require(confirmedReview.UpdatedTracks == 2 && confirmedReview.UpdatedCrossings == 3 &&
            confirmedReview.IntervalRows == 2,
        "Manual traffic review did not update track, crossing and interval totals.");
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false
    }.ToString()))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT t.vehicle_category,t.axle_count,t.axle_review_status,
                   c.vehicle_category,c.axle_count,i.vehicle_count,i.equivalent_count
            FROM traffic_tracks t
            JOIN traffic_crossings c ON c.track_id=t.track_id
            JOIN traffic_interval_totals i ON i.analysis_id=t.analysis_id
                 AND i.gate_id=c.gate_id AND i.direction=c.direction
            WHERE t.analysis_id=$analysis AND c.gate_id='GATE_01' AND c.direction='FORWARD'
            LIMIT 1;
            """;
        command.Parameters.AddWithValue("$analysis", reviewAnalysis);
        using var reader = command.ExecuteReader();
        Require(reader.Read() &&
                reader.GetString(0) == "TWOAXLEHEAVYTRUCK" && reader.GetInt32(1) == 4 &&
                reader.GetString(2) == "CONFIRMED" &&
                reader.GetString(3) == "TWOAXLEHEAVYTRUCK" && reader.GetInt32(4) == 4 &&
                reader.GetInt32(5) == 2 && Math.Abs(reader.GetDouble(6) - 4.0) < 1e-9,
            "Manual traffic corrections were not persisted consistently into tracks, crossings and interval totals.");
    }
    var unresolvedReview = TrafficAnalysisStore.SaveManualReview(databasePath, reviewAnalysis,
        new[]
        {
            new TrafficManualReviewRecord("T-01", TrafficVehicleCategory.Other, null, false),
            new TrafficManualReviewRecord("T-02", TrafficVehicleCategory.Other, null, false)
        },
        durationSeconds: 1800);
    Require(unresolvedReview.UpdatedTracks == 2 && unresolvedReview.UpdatedCrossings == 3,
        "Unresolved manual review did not persist.");
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false
    }.ToString()))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT axle_count,axle_review_status FROM traffic_tracks WHERE analysis_id=$analysis;";
        command.Parameters.AddWithValue("$analysis", reviewAnalysis);
        using var reader = command.ExecuteReader();
        Require(reader.Read() && reader.IsDBNull(0) && reader.GetString(1) == "NEEDS_REVIEW",
            "A record without explicit axle count and confirmation must remain NEEDS_REVIEW.");
    }

    TrafficAnalysisStore.SaveManualReview(databasePath, reviewAnalysis,
        new[]
        {
            new TrafficManualReviewRecord("T-01", TrafficVehicleCategory.Other, null, false, Counted: false),
            new TrafficManualReviewRecord("T-02", TrafficVehicleCategory.Other, null, false, Counted: false)
        },
        durationSeconds: 1800);
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
    {
        DataSource = databasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false
    }.ToString()))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM traffic_crossings WHERE analysis_id=$analysis AND is_counted=0;";
        command.Parameters.AddWithValue("$analysis", reviewAnalysis);
        Require(Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 3,
            "Manual include/exclude decision for paired-gate candidates was not persisted to every crossing of the TrackId.");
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
        Require(Convert.ToInt32(migrations.ExecuteScalar(), CultureInfo.InvariantCulture) == 2,
            "Traffic initialization is not idempotent after the per-gate migration.");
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

    // The local Traffic storage root is per-user and independent from the shared field-media/server path.
    string localRoot = TrafficObjectDataRootResolver.GetLocalDataRoot();
    string expectedLocalRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ExpertNormCAD");
    Require(string.Equals(Path.GetFullPath(localRoot), Path.GetFullPath(expectedLocalRoot), StringComparison.OrdinalIgnoreCase),
        "Traffic local root must be rooted in LocalApplicationData, not FieldMediaRootFolder or ServerFolderPath.");
    string objectWorkspace = TrafficObjectDataRootResolver.GetObjectWorkspaceRoot(objectId);
    Require(objectWorkspace.Contains(Path.Combine("Objects", objectId), StringComparison.OrdinalIgnoreCase),
        "Per-object workspace root is not isolated by ObjectId.");

    // Verify NCHW tensor creation used by the CPU ONNX adapter.
    var tensor = TrafficOnnxModelSession.CreateNchwTensor(new float[] { 1, 2, 3, 4, 5, 6 }, 1, 2, 3);
    Require(tensor.Dimensions.SequenceEqual(new[] { 1, 1, 2, 3 }) && tensor.Buffer.Span[5] == 6,
        "Traffic ONNX NCHW tensor shape or data order is incorrect.");

    // Two-stage ByteTrack association keeps a stable TrackId through high- and low-score detections.
    var tracker = new TrafficByteTrack(
        highThreshold: 0.50, lowThreshold: 0.15, newTrackThreshold: 0.60,
        matchIouThreshold: 0.20, maxLostFrames: 5);
    var tracked1 = tracker.Update(new[]
    {
        new TrafficDetection(new TrafficBoundingBox(5, 0, 15, 20), 0.95, 2, "car")
    });
    Require(tracked1.Count == 1, "ByteTrack did not create a track for a high-confidence detection.");
    string stableTrackId = tracked1[0].TrackId;
    var tracked2 = tracker.Update(new[]
    {
        new TrafficDetection(new TrafficBoundingBox(6, 0, 16, 20), 0.92, 2, "car")
    });
    Require(tracked2.Count == 1 && tracked2[0].TrackId == stableTrackId,
        "ByteTrack did not preserve TrackId across adjacent frames.");
    var tracked3 = tracker.Update(new[]
    {
        new TrafficDetection(new TrafficBoundingBox(7, 0, 17, 20), 0.18, 2, "car")
    });
    Require(tracked3.Count == 1 && tracked3[0].TrackId == stableTrackId,
        "ByteTrack low-confidence second-stage association failed.");

    // Kalman prediction must preserve identities when two vehicles approach,
    // partially overlap, disappear for one frame, and emerge in reversed x-order.
    var occlusionTracker = new TrafficByteTrack(
        highThreshold: 0.50, lowThreshold: 0.10, newTrackThreshold: 0.60,
        matchIouThreshold: 0.08, maxLostFrames: 4);
    var overlap1 = occlusionTracker.Update(new[]
    {
        new TrafficDetection(new TrafficBoundingBox(11, 10, 29, 30), 0.96, 2, "car"),
        new TrafficDetection(new TrafficBoundingBox(51, 10, 69, 30), 0.95, 2, "car")
    });
    Require(overlap1.Count == 2, "Kalman overlap fixture did not create two tracks.");
    string leftToRightId = overlap1[0].TrackId;
    string rightToLeftId = overlap1[1].TrackId;

    var overlap2 = occlusionTracker.Update(new[]
    {
        new TrafficDetection(new TrafficBoundingBox(17, 10, 35, 30), 0.94, 2, "car"),
        new TrafficDetection(new TrafficBoundingBox(45, 10, 63, 30), 0.93, 2, "car")
    });
    Require(overlap2.Count == 2 && overlap2[0].TrackId == leftToRightId &&
        overlap2[1].TrackId == rightToLeftId, "Kalman tracker swapped identities during approach.");

    var overlap3 = occlusionTracker.Update(new[]
    {
        new TrafficDetection(new TrafficBoundingBox(23, 10, 41, 30), 0.91, 2, "car"),
        new TrafficDetection(new TrafficBoundingBox(39, 10, 57, 30), 0.92, 2, "car")
    });
    Require(overlap3.Count == 2 && overlap3[0].TrackId == leftToRightId &&
        overlap3[1].TrackId == rightToLeftId, "Kalman tracker swapped identities during partial overlap.");

    Require(occlusionTracker.Update(Array.Empty<TrafficDetection>()).Count == 0,
        "Occluded tracks must not be reported as visible detections.");
    var overlapRecovered = occlusionTracker.Update(new[]
    {
        // Detection order is now reversed: the right-moving vehicle is second.
        new TrafficDetection(new TrafficBoundingBox(27, 10, 45, 30), 0.90, 2, "car"),
        new TrafficDetection(new TrafficBoundingBox(35, 10, 53, 30), 0.91, 2, "car")
    });
    Require(overlapRecovered.Count == 2, "Kalman tracker failed to recover both tracks after one occluded frame.");
    var recoveredLeftToRight = overlapRecovered.Single(t => t.TrackId == leftToRightId);
    var recoveredRightToLeft = overlapRecovered.Single(t => t.TrackId == rightToLeftId);
    Require(recoveredLeftToRight.Box.CenterX > recoveredRightToLeft.Box.CenterX,
        "Kalman prediction failed to preserve vehicle identities after the overlap and reversed detection order.");

    // A finite gate crossing is counted once for a track; a parked/jittering track is not counted.
    var gateCounter = new TrafficGateCrossingDetector(hysteresisPixels: 1, minimumSpeedPixelsPerSecond: 2);
    var gate = new TrafficGate(15, 0, 15, 30);
    var gateTrackA = new TrafficTrackedObject("GATE-TRACK-1", new TrafficBoundingBox(5, 0, 10, 10), 0.9, 2, "car", 1);
    var gateTrackB = new TrafficTrackedObject("GATE-TRACK-1", new TrafficBoundingBox(10, 0, 15, 10), 0.9, 2, "car", 2);
    var gateTrackC = new TrafficTrackedObject("GATE-TRACK-1", new TrafficBoundingBox(15, 0, 20, 10), 0.9, 2, "car", 3);
    Require(gateCounter.Observe("GATE-1", gate, gateTrackA, 0) is null, "Gate counted a vehicle before crossing.");
    Require(gateCounter.Observe("GATE-1", gate, gateTrackB, 1) is null, "Gate counted a vehicle before the line segment was crossed.");
    var crossing = gateCounter.Observe("GATE-1", gate, gateTrackC, 2);
    Require(crossing is not null && crossing.TrackId == "GATE-TRACK-1",
        "Gate did not emit a crossing event after a valid segment intersection.");
    Require(Math.Abs(crossing!.TimestampSeconds - 1.5) < 1e-6 &&
        Math.Abs(crossing.ImageX - 15) < 1e-6,
        "Gate crossing time and image coordinate were not interpolated at the line intersection.");
    Require(gateCounter.Observe("GATE-1", gate, gateTrackC with { Box = new TrafficBoundingBox(20, 0, 25, 10) }, 3) is null,
        "Gate counted the same TrackId more than once.");


    TrafficTrackedObject MakeTrack(string id, double centerX, int age) =>
        new(id, new TrafficBoundingBox(centerX - 10, 0, centerX + 10, 20), .9, 2, "car", age);

    // A ByteTrack ID switch on the same predicted vehicle box must retain one physical passage.
    var idSwitchGate = new TrafficGateCrossingDetector(hysteresisPixels: 1, minimumSpeedPixelsPerSecond: 0.1);
    idSwitchGate.Observe("ID-SWITCH", gate, MakeTrack("A", 0, 1), 0);
    idSwitchGate.Observe("ID-SWITCH", gate, MakeTrack("A", 10, 2), .1);
    var switchedCrossing = idSwitchGate.Observe("ID-SWITCH", gate, MakeTrack("B", 20, 1), .2);
    Require(switchedCrossing != null && switchedCrossing.TrackId == "B" &&
            switchedCrossing.PhysicalPassageId == "A",
        "A new TrackId with a unique, high-IoU predicted continuation must inherit the crossing trajectory and its physical passage identity.");
    Require(idSwitchGate.Observe("ID-SWITCH", gate, MakeTrack("B", 30, 2), .3) is null &&
            idSwitchGate.Observe("ID-SWITCH", gate, MakeTrack("C", 40, 1), .4) is null,
        "The same physical vehicle was counted again after one or more TrackId switches.");

    // Two genuinely distinct vehicles following closely must both be counted, even inside 0.35 seconds.
    var followingGate = new TrafficGateCrossingDetector(hysteresisPixels: 1, minimumSpeedPixelsPerSecond: 0.1);
    TrafficGateCrossingEvent? firstFollowing = null;
    TrafficGateCrossingEvent? secondFollowing = null;
    for (int frame = 0; frame <= 4; frame++)
    {
        double time = frame * 0.1;
        var first = followingGate.Observe("FOLLOWING", gate, MakeTrack("CAR-A", frame * 10, frame + 1), time);
        var second = followingGate.Observe("FOLLOWING", gate, MakeTrack("CAR-B", frame * 10 - 20, frame + 1), time);
        if (first != null) firstFollowing = first;
        if (second != null) secondFollowing = second;
    }
    Require(firstFollowing != null && secondFollowing != null &&
            secondFollowing.TimestampSeconds - firstFollowing.TimestampSeconds < 0.35,
        "Two separate vehicles following in the same lane within 0.35 seconds must not be merged or suppressed.");

    // Multi-approach intersection: one TrackId crosses an inbound gate and a different outbound gate.
    var movementGates = new[]
    {
        new TrafficGateMovementGate("GATE_01", "Луч 1", "FORWARD"),
        new TrafficGateMovementGate("GATE_02", "Луч 2", "REVERSE"),
        new TrafficGateMovementGate("GATE_03", "Луч 3", "FORWARD"),
        new TrafficGateMovementGate("GATE_04", "Луч 4", "REVERSE"),
        new TrafficGateMovementGate("GATE_05", "Луч 5", "FORWARD")
    };
    var movementPassages = new[]
    {
        new TrafficGatePassage("CAR-001", "GATE_01", "FORWARD", 10, "PassengerCar"),
        new TrafficGatePassage("CAR-001", "GATE_02", "FORWARD", 15, "PassengerCar"),
        new TrafficGatePassage("CAR-001", "GATE_03", "REVERSE", 16, "PassengerCar"),
        new TrafficGatePassage("CAR-002", "GATE_04", "REVERSE", 20, "Bus"),
        new TrafficGatePassage("CAR-002", "GATE_05", "REVERSE", 27, "Bus"),
        new TrafficGatePassage("CAR-003", "GATE_01", "REVERSE", 30, "Motorcycle")
    };
    var movements = TrafficGateMovementBuilder.Build(movementPassages, movementGates);
    Require(movements.Count == 2, "Intersection movement pairing must emit at most one movement per TrackId and ignore unpaired entries.");
    Require(movements.Single(x => x.TrackId == "CAR-001").FromGateId == "GATE_01" &&
            movements.Single(x => x.TrackId == "CAR-001").ToGateId == "GATE_02",
        "Intersection movement must pair the first inbound gate with the first later outbound gate.");
    Require(movements.Single(x => x.TrackId == "CAR-001").TravelSeconds == 5,
        "Intersection movement travel time was not calculated from the paired crossings.");
    Require(movements.Select(x => x.TrackId).Distinct(StringComparer.Ordinal).Count() == movements.Count,
        "A TrackId must not be duplicated in the intersection-wide movement total.");
    Require(movements.Single(x => x.TrackId == "CAR-002").FromGateId == "GATE_04" &&
            movements.Single(x => x.TrackId == "CAR-002").ToGateId == "GATE_05",
        "Reverse-entry direction mapping for a multi-approach gate is incorrect.");

    // YOLOX-S golden fixtures: BGR NCHW letterbox, padding, decoded output, NMS and inverse mapping.
    var yoloContract = new TrafficYoloXModelContract(100, 100, "images", "output",
        new[] { "car", "truck" }, DecodeInInference: true, Strides: Array.Empty<int>(),
        ConfidenceThreshold: 0.25, NmsThreshold: 0.45);
    var yolo = new TrafficYoloXOnnxAdapter(yoloContract);
    byte[] solidBgr = Enumerable.Repeat(new byte[] { 10, 20, 30 }, 8).SelectMany(x => x).ToArray();
    var preprocessed = yolo.PreprocessBgr(solidBgr, 4, 2);
    Require(preprocessed.Transform.Scale == 25 && preprocessed.Transform.PadLeft == 0 &&
        preprocessed.Transform.PadTop == 0, "YOLOX letterbox transform golden value changed.");
    int plane = 100 * 100;
    Require(Math.Abs(preprocessed.Nchw[25 * 100 + 50] - 10f) < 1e-6 &&
        Math.Abs(preprocessed.Nchw[2 * plane + 25 * 100 + 50] - 30f) < 1e-6,
        "YOLOX preprocessing must preserve official BGR NCHW channel order and 0-255 scale.");
    Require(Math.Abs(preprocessed.Nchw[2 * plane + 99 * 100 + 99] - 114f) < 1e-6,
        "YOLOX letterbox padding must use pixel value 114.");

    float[] yoloOutput =
    {
        50, 50, 20, 20, .90f, .80f, .10f,
        51, 50, 20, 20, .85f, .70f, .05f,
        50, 50, 20, 20, .70f, .05f, .95f
    };
    var decodeTransform = new TrafficLetterboxTransform(100, 50, 100, 100, 1, 0, 0);
    var yoloDetections = yolo.Decode(yoloOutput, 3, decodeTransform);
    Require(yoloDetections.Count == 2, "YOLOX class-aware NMS did not suppress the duplicate car box.");
    Require(yoloDetections[0].Label == "car" && Math.Abs(yoloDetections[0].Confidence - .72) < 1e-5,
        "YOLOX objectness × class confidence golden value changed.");
    var mappedBox = yoloDetections[0].Box;
    Require(Math.Abs(mappedBox.Left - 40) < 1e-6 &&
        Math.Abs(mappedBox.Top - 40) < 1e-6 &&
        Math.Abs(mappedBox.Right - 60) < 1e-6 &&
        Math.Abs(mappedBox.Bottom - 50) < 1e-6,
        $"YOLOX inverse letterbox coordinate mapping golden value changed. Actual=({mappedBox.Left:R},{mappedBox.Top:R},{mappedBox.Right:R},{mappedBox.Bottom:R}); label={yoloDetections[0].Label}; confidence={yoloDetections[0].Confidence:R}; count={yoloDetections.Count}.");


    // Raw YOLOX head decoding: one stride-8 cell, exp(width/height) and grid offset.
    var crossClassContract = new TrafficYoloXModelContract(100, 100, "images", "output",
        new[] { "car", "truck", "bus" }, DecodeInInference: true, Strides: Array.Empty<int>(),
        ConfidenceThreshold: 0.25, NmsThreshold: 0.45);
    var crossClassAdapter = new TrafficYoloXOnnxAdapter(crossClassContract);
    float[] carTruckOverlap =
    {
        50, 50, 30, 20, .95f, .95f, .05f, .01f,
        50, 50, 30, 20, .95f, .05f, .70f, .01f
    };
    var crossClassSuppressed = crossClassAdapter.Decode(carTruckOverlap, 2, decodeTransform);
    Require(crossClassSuppressed.Count == 1 && crossClassSuppressed[0].Label == "car",
        "Near-identical car/truck cross-class detections must keep the more confident class.");
    float[] carTruckPartialOverlap =
    {
        50, 50, 30, 20, .95f, .95f, .05f, .01f,
        60, 50, 30, 20, .95f, .05f, .70f, .01f
    };
    Require(crossClassAdapter.Decode(carTruckPartialOverlap, 2, decodeTransform).Count == 2,
        "Cross-class car/truck detections with IoU below 0.65 must both survive to preserve partially occluded vehicles.");
    float[] carBusOverlap =
    {
        50, 50, 30, 20, .95f, .95f, .01f, .01f,
        50, 50, 30, 20, .95f, .01f, .01f, .70f
    };
    Require(crossClassAdapter.Decode(carBusOverlap, 2, decodeTransform).Count == 2,
        "Cross-class duplicate suppression must not erase a bus/car overlap.");
    
    var rawContract = new TrafficYoloXModelContract(16, 16, "images", "output",
        new[] { "car" }, DecodeInInference: false, Strides: new[] { 8 },
        ConfidenceThreshold: 0.25, NmsThreshold: 0.45);
    var rawAdapter = new TrafficYoloXOnnxAdapter(rawContract);
    float[] rawOutput = new float[4 * 6];
    rawOutput[0] = 1; rawOutput[1] = 1; rawOutput[2] = (float)Math.Log(2);
    rawOutput[3] = (float)Math.Log(2); rawOutput[4] = .9f; rawOutput[5] = .9f;
    var rawDetections = rawAdapter.Decode(rawOutput, 4,
        new TrafficLetterboxTransform(16, 16, 16, 16, 1, 0, 0));
    Require(rawDetections.Count == 1 && Math.Abs(rawDetections[0].Box.CenterX - 8) < 1e-5 &&
        Math.Abs(rawDetections[0].Box.Width - 16) < 1e-4,
        "YOLOX raw grid/stride decoding golden value changed.");

    var uncertainAxles = TrafficVehicleClassifier.Classify(
        TrafficVehicleCategory.ThreeOrFourAxleTruck, .95,
        new TrafficAxleEvidence(4, .92, WheelsOccluded: true, VehicleFullyVisible: true));
    Require(uncertainAxles.AxleStatus == TrafficAxleReviewStatus.NeedsReview && uncertainAxles.AxleCount is null &&
        uncertainAxles.ReviewReason == "WHEELS_OCCLUDED",
        "Occluded wheels must produce NEEDS_REVIEW and must not persist a guessed axle count.");
    var lowConfidencePassenger = TrafficVehicleClassifier.Classify(
        TrafficVehicleCategory.PassengerCar, .42,
        new TrafficAxleEvidence(2, .99, WheelsOccluded: false, VehicleFullyVisible: true));
    var lowConfidenceMotorcycle = TrafficVehicleClassifier.Classify(
        TrafficVehicleCategory.Motorcycle, .20,
        new TrafficAxleEvidence(0, 0, WheelsOccluded: true, VehicleFullyVisible: false));
    Require(lowConfidencePassenger.AxleStatus == TrafficAxleReviewStatus.Confirmed &&
            lowConfidencePassenger.AxleCount == 2 && lowConfidencePassenger.ReviewReason.Length == 0 &&
            lowConfidenceMotorcycle.AxleStatus == TrafficAxleReviewStatus.Confirmed &&
            lowConfidenceMotorcycle.AxleCount == 2 && lowConfidenceMotorcycle.ReviewReason.Length == 0,
        "Passenger cars and motorcycles must always be automatically confirmed with two axles.");

    var uncertainBus = TrafficVehicleClassifier.Classify(
        TrafficVehicleCategory.Bus, .95,
        new TrafficAxleEvidence(2, .30, WheelsOccluded: true, VehicleFullyVisible: true));
    Require(uncertainBus.AxleStatus == TrafficAxleReviewStatus.NeedsReview && uncertainBus.AxleCount is null,
        "A bus with uncertain axle evidence must remain NEEDS_REVIEW.");
    var visibleRoadTrain = TrafficVehicleClassifier.Classify(
        TrafficVehicleCategory.FivePlusAxleRoadTrain, .97,
        new TrafficAxleEvidence(6, .96, WheelsOccluded: false, VehicleFullyVisible: true));
    Require(visibleRoadTrain.AxleStatus == TrafficAxleReviewStatus.NeedsReview &&
            visibleRoadTrain.AxleCount is null &&
            visibleRoadTrain.ReviewReason == "MANUAL_AXLE_CONFIRMATION_REQUIRED",
        "Even high-confidence wheel-arch estimates for trucks/road trains must remain preliminary until manually confirmed.");


    Require(Math.Abs(TrafficReportingRules.GetEquivalentFactor(TrafficVehicleCategory.PassengerCar) - 1.0) < 1e-9 &&
            Math.Abs(TrafficReportingRules.GetEquivalentFactor(TrafficVehicleCategory.LightTruckOrMinibus) - 1.0) < 1e-9 &&
            Math.Abs(TrafficReportingRules.GetEquivalentFactor(TrafficVehicleCategory.TwoAxleHeavyTruck) - 2.0) < 1e-9 &&
            Math.Abs(TrafficReportingRules.GetEquivalentFactor(TrafficVehicleCategory.ThreeOrFourAxleTruck) - 2.5) < 1e-9 &&
            Math.Abs(TrafficReportingRules.GetEquivalentFactor(TrafficVehicleCategory.FivePlusAxleRoadTrain) - 3.5) < 1e-9 &&
            Math.Abs(TrafficReportingRules.GetEquivalentFactor(TrafficVehicleCategory.Bus) - 2.5) < 1e-9 &&
            Math.Abs(TrafficReportingRules.GetEquivalentFactor(TrafficVehicleCategory.Motorcycle) - 0.5) < 1e-9,
        "Traffic equivalent factors do not match the project profile.");
    Require(TrafficReportingRules.GetAxleDisplayName(5) == "5" && TrafficReportingRules.GetAxleDisplayName(4) == "4" &&
            TrafficReportingRules.GetAxleDisplayName(6) == "6+",
        "The report must display exact counts through five axles and the 6+ bucket.");
    Require(Math.Abs(TrafficReportingRules.ToAverageDailyTraffic(900, 0.09) - 10000) < 1e-9,
        "Peak-hour to average-daily conversion must divide by the peak-hour share.");
    Require(TrafficVehicleClassifier.MapCategory("motorcycle") == TrafficVehicleCategory.Motorcycle &&
            TrafficVehicleClassifier.MapCategory("truck") == TrafficVehicleCategory.TwoAxleHeavyTruck &&
            TrafficVehicleClassifier.MapCategory("minivan") == TrafficVehicleCategory.PassengerCar,
        "COCO motorcycle/truck or compact passenger-van labels were not mapped to traffic categories.");
    Require(TrafficVehicleClassifier.RefineDetectorCategory("truck", .55,
                new TrafficBoundingBox(100, 100, 220, 160), 2560, 1440) == TrafficVehicleCategory.PassengerCar &&
            TrafficVehicleClassifier.RefineDetectorCategory("truck", .82,
                new TrafficBoundingBox(100, 100, 220, 160), 2560, 1440) == TrafficVehicleCategory.TwoAxleHeavyTruck &&
            TrafficVehicleClassifier.RefineDetectorCategory("truck", .55,
                new TrafficBoundingBox(100, 100, 600, 300), 2560, 1440) == TrafficVehicleCategory.TwoAxleHeavyTruck,
        "Low-confidence compact truck detections must be refined to passenger cars without demoting large or confident trucks.");
    var passengerDefault = TrafficVehicleClassifier.Classify(TrafficVehicleCategory.PassengerCar, .95,
        new TrafficAxleEvidence(0, 0, WheelsOccluded: true, VehicleFullyVisible: false));
    var motorcycleDefault = TrafficVehicleClassifier.Classify(TrafficVehicleCategory.Motorcycle, .95,
        new TrafficAxleEvidence(0, 0, WheelsOccluded: true, VehicleFullyVisible: false));
    var impossibleBusAxles = TrafficVehicleClassifier.Classify(TrafficVehicleCategory.Bus, .95,
        new TrafficAxleEvidence(36, .95, WheelsOccluded: false, VehicleFullyVisible: true));
    Require(impossibleBusAxles.AxleCount is null && impossibleBusAxles.ReviewReason == "AXLE_COUNT_OUT_OF_RANGE",
        "Automatic bus axle estimates above six must be rejected and left for manual review.");
    Require(passengerDefault.AxleCount == 2 && motorcycleDefault.AxleCount == 2 &&
            passengerDefault.AxleStatus == TrafficAxleReviewStatus.Confirmed &&
            motorcycleDefault.AxleStatus == TrafficAxleReviewStatus.Confirmed,
        "Passenger cars and motorcycles must default to two axles.");
    Require(TrafficVehicleClassifier.MapTruckCategory(3) == TrafficVehicleCategory.ThreeOrFourAxleTruck &&
            TrafficVehicleClassifier.MapTruckCategory(5) == TrafficVehicleCategory.FivePlusAxleRoadTrain,
        "Truck axle count did not select the expected preliminary category.");


    using (var wheelFrame = new Mat(180, 500, MatType.CV_8UC3, new Scalar(190, 190, 190)))
    {
        foreach (int wheelX in new[] { 100, 220, 340 })
        {
            Cv2.Circle(wheelFrame, new OpenCvSharp.Point(wheelX, 130), 25, new Scalar(15, 15, 15), -1);
            Cv2.Circle(wheelFrame, new OpenCvSharp.Point(wheelX, 130), 25, new Scalar(235, 235, 235), 2);
        }
        var wheelEstimate = TrafficWheelArchDetector.Detect(wheelFrame, new TrafficBoundingBox(30, 10, 470, 160));
        Require(wheelEstimate.CandidateArcs >= 2 && wheelEstimate.EstimatedAxleCount >= 2 &&
                wheelEstimate.Confidence >= 0.75 && !wheelEstimate.WheelsOccluded,
            "Synthetic lower-bbox wheel arches were not detected with sufficient confidence.");
    }

    Require(TrafficExportFormatting.FormatCsvNumber(2.5) == "2,5" &&
            TrafficExportFormatting.FormatCsvNumber(3.5) == "3,5",
        "Russian CSV decimal formatting must use comma decimals for 2.5 and 3.5.");

    using (var workbookStream = new MemoryStream())
    {
        using (var workbook = new XLWorkbook())
        {
            var sheet = workbook.Worksheets.Add("Коэффициенты");
            TrafficExportFormatting.SetXlsxValue(sheet.Cell(1, 1), (object)2.5);
            TrafficExportFormatting.SetXlsxValue(sheet.Cell(1, 2), (object)3.5);
            workbook.SaveAs(workbookStream);
        }
        workbookStream.Position = 0;
        using var reopened = new XLWorkbook(workbookStream);
        var coefficients = reopened.Worksheet("Коэффициенты");
        Require(coefficients.Cell(1, 1).DataType == XLDataType.Number &&
                coefficients.Cell(1, 2).DataType == XLDataType.Number &&
                Math.Abs(coefficients.Cell(1, 1).GetDouble() - 2.5) < 1e-9 &&
                Math.Abs(coefficients.Cell(1, 2).GetDouble() - 3.5) < 1e-9,
            "XLSX coefficients must round-trip as numeric double cells, not date/text cells.");
    }

    var sampleFingerprint = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
    var sampleCrop = new byte[] { 255, 216, 255, 217 };
    TrafficVehicleMemoryStore.SaveExample(databasePath, objectId, "MEMORY_TEST",
        TrafficVehicleCategory.ThreeOrFourAxleTruck, 4, sampleFingerprint, sampleCrop,
        2.1, "truck", .64);
    var memoryExamples = TrafficVehicleMemoryStore.LoadExamples(databasePath, objectId);
    var memoryMatch = TrafficVehicleMemoryStore.FindMatch(memoryExamples,
        new byte[] { 1, 2, 3, 4, 5, 6, 7, 9 }, 2.12);
    Require(memoryMatch != null && memoryMatch.Category == TrafficVehicleCategory.ThreeOrFourAxleTruck &&
            memoryMatch.AxleCount == 4 && memoryMatch.HammingDistance == 1,
        "A manually confirmed vehicle category and exact axle count were not retained and matched by the project memory.");
    Require(TrafficVehicleMemoryStore.FindMatch(memoryExamples,
        new byte[] { 255, 255, 255, 255, 255, 255, 255, 255 }, 2.1) is null,
        "Vehicle memory must not force a classification when visual similarity is insufficient.");

    // Camera-motion stabilization: stationary road texture shifts with the camera, so the gate must follow it.
    using (var roadFrame = new Mat(360, 640, MatType.CV_8UC3, Scalar.Black))
    {
        for (int i = 0; i < 80; i++)
        {
            int x = (i * 73 + 19) % 620;
            int y = (i * 47 + 23) % 340;
            Cv2.Rectangle(roadFrame, new Rect(x, y, 8 + i % 9, 8 + i % 7),
                new Scalar((i * 31) % 255, (i * 67) % 255, (i * 97) % 255), -1);
            Cv2.Circle(roadFrame, new OpenCvSharp.Point((x + 31) % 640, (y + 17) % 360), 3 + i % 5,
                new Scalar(255 - (i * 11) % 255, (i * 19) % 255, (i * 43) % 255), 2);
        }
        using var shiftedRoad = new Mat();
        using var shiftMatrix = new Mat(2, 3, MatType.CV_64FC1);
        shiftMatrix.Set(0, 0, 1.0); shiftMatrix.Set(0, 1, 0.0); shiftMatrix.Set(0, 2, 9.0);
        shiftMatrix.Set(1, 0, 0.0); shiftMatrix.Set(1, 1, 1.0); shiftMatrix.Set(1, 2, -6.0);
        Cv2.WarpAffine(roadFrame, shiftedRoad, shiftMatrix, roadFrame.Size());
        using var stabilizer = new TrafficCameraMotionStabilizer();
        var initialized = stabilizer.Update(roadFrame);
        var motion = stabilizer.Update(shiftedRoad);
        Require(!initialized.Applied && motion.Applied && motion.InlierFeatures >= 12,
            "Camera-motion stabilizer did not initialize and then recover a robust background transform.");
        var stablePoint = motion.Transform.Apply(200, 200);
        Require(Math.Abs(stablePoint.X - 209) < 3.0 && Math.Abs(stablePoint.Y - 194) < 3.0,
            $"Camera-motion transform did not follow the stationary road features: ({stablePoint.X:F2},{stablePoint.Y:F2}).");
        var gateBefore = new TrafficGate(100, 150, 500, 150);
        var gateAfter = motion.Transform.Apply(gateBefore);
        Require(Math.Abs(gateAfter.Y1 - 144) < 3.0 && Math.Abs(gateAfter.Y2 - 144) < 3.0,
            "The traffic gate was not translated with the background when the camera shifted.");

        // A single abrupt 45-degree change remains fail-closed because LK cannot
        // establish enough reliable frame-to-frame correspondences. The trusted anchor
        // must survive and be reacquired when the camera returns.
        using var rotatedRoad = new Mat();
        using var rotationMatrix = Cv2.GetRotationMatrix2D(
            new Point2f(roadFrame.Width / 2f, roadFrame.Height / 2f), 45.0, 1.0);
        Cv2.WarpAffine(roadFrame, rotatedRoad, rotationMatrix, roadFrame.Size());
        using var returnStabilizer = new TrafficCameraMotionStabilizer();
        var returnInitialized = returnStabilizer.Update(roadFrame);
        var largePan = returnStabilizer.Update(rotatedRoad);
        Require(!returnInitialized.Applied && !largePan.Applied,
            "A 45-degree camera pan must not be accepted as a safe gate transform.");
        var reacquired = returnStabilizer.Update(roadFrame);
        Require(reacquired.Applied &&
                Math.Abs(reacquired.Transform.M00 - 1.0) < 0.03 &&
                Math.Abs(reacquired.Transform.M11 - 1.0) < 0.03 &&
                Math.Abs(reacquired.Transform.M02) < 3.0 &&
                Math.Abs(reacquired.Transform.M12) < 3.0,
            "The stabilizer lost its trusted anchor and could not reacquire the original view after the camera returned.");
    }

    // Gradual camera rotation is represented by a road-plane homography, not by a
    // fixed 12-degree affine-only envelope. A sequence of small steps accumulates to 45°.
    using (var gradualRoadFrame = new Mat(360, 640, MatType.CV_8UC3, Scalar.Black))
    {
        for (int i = 0; i < 180; i++)
        {
            int x = (i * 73 + 19) % 620;
            int y = (i * 47 + 23) % 340;
            Cv2.Rectangle(gradualRoadFrame, new Rect(x, y, 8 + i % 9, 8 + i % 7),
                new Scalar((i * 31) % 255, (i * 67) % 255, (i * 97) % 255), -1);
            Cv2.Circle(gradualRoadFrame, new OpenCvSharp.Point((x + 31) % 640, (y + 17) % 360),
                3 + i % 5, new Scalar(255 - (i * 11) % 255, (i * 19) % 255, (i * 43) % 255), 2);
        }
        using var gradualStabilizer = new TrafficCameraMotionStabilizer();
        gradualStabilizer.Update(gradualRoadFrame);
        var accumulatedGate = new TrafficGate(180, 230, 460, 230);
        bool allStepsTracked = true;
        for (int angle = 3; angle <= 45; angle += 3)
        {
            using var stepFrame = new Mat();
            using var stepMatrix = Cv2.GetRotationMatrix2D(
                new Point2f(gradualRoadFrame.Width / 2f, gradualRoadFrame.Height / 2f), angle, 1.0);
            Cv2.WarpAffine(gradualRoadFrame, stepFrame, stepMatrix, gradualRoadFrame.Size());
            var stepMotion = gradualStabilizer.Update(stepFrame);
            if (!stepMotion.Applied || stepMotion.InlierFeatures < 16)
            {
                allStepsTracked = false;
                break;
            }
            accumulatedGate = stepMotion.Transform.Apply(accumulatedGate);
        }
        Require(allStepsTracked,
            "The road-plane homography did not maintain a distributed inlier set during a gradual 45-degree camera pan.");
        Require(accumulatedGate.IsValid &&
                Math.Abs(accumulatedGate.X1 - 180) > 25 &&
                Math.Abs(accumulatedGate.Y1 - 230) > 25,
            "The temporary gate geometry did not follow the accumulated perspective camera motion.");
    }

    // A genuine perspective warp must produce a non-affine 3x3 road-plane transform.
    using (var perspectiveSource = new Mat(360, 640, MatType.CV_8UC3, Scalar.Black))
    {
        for (int i = 0; i < 180; i++)
        {
            int x = (i * 73 + 19) % 620;
            int y = (i * 47 + 23) % 340;
            Cv2.Rectangle(perspectiveSource, new Rect(x, y, 8 + i % 9, 8 + i % 7),
                new Scalar((i * 31) % 255, (i * 67) % 255, (i * 97) % 255), -1);
            Cv2.Circle(perspectiveSource, new OpenCvSharp.Point((x + 31) % 640, (y + 17) % 360),
                3 + i % 5, new Scalar(255 - (i * 11) % 255, (i * 19) % 255, (i * 43) % 255), 2);
        }
        using var knownHomography = new Mat(3, 3, MatType.CV_64FC1);
        knownHomography.Set(0, 0, 1.0); knownHomography.Set(0, 1, 0.015); knownHomography.Set(0, 2, 8.0);
        knownHomography.Set(1, 0, -0.01); knownHomography.Set(1, 1, 1.0); knownHomography.Set(1, 2, -5.0);
        knownHomography.Set(2, 0, 0.00012); knownHomography.Set(2, 1, -0.00008); knownHomography.Set(2, 2, 1.0);
        using var perspectiveFrame = new Mat();
        Cv2.WarpPerspective(perspectiveSource, perspectiveFrame, knownHomography, perspectiveSource.Size());
        using var perspectiveStabilizer = new TrafficCameraMotionStabilizer();
        perspectiveStabilizer.Update(perspectiveSource);
        var perspectiveMotion = perspectiveStabilizer.Update(perspectiveFrame);
        Require(perspectiveMotion.Applied && perspectiveMotion.InlierFeatures >= 16 &&
                (Math.Abs(perspectiveMotion.Transform.M20) + Math.Abs(perspectiveMotion.Transform.M21)) > 1e-6,
            "A genuine road-plane perspective warp was not recovered as a non-affine homography.");
        var expectedPoint = new TrafficProjectiveTransform(
            1.0, 0.015, 8.0, -0.01, 1.0, -5.0, 0.00012, -0.00008, 1.0).Apply(320, 270);
        var actualPoint = perspectiveMotion.Transform.Apply(320, 270);
        Require(Math.Sqrt(Math.Pow(expectedPoint.X - actualPoint.X, 2) +
                Math.Pow(expectedPoint.Y - actualPoint.Y, 2)) < 4.0,
            "The recovered projective transform does not map a road-plane point to its expected perspective position.");
    }

    // After untrusted camera motion, rebase visible tracks without fabricating a crossing.
    var rebaseDetector = new TrafficGateCrossingDetector(hysteresisPixels: 1, minimumSpeedPixelsPerSecond: 0.1);
    var rebaseGate = new TrafficGate(50, -100, 50, 100);
    rebaseDetector.Observe("REBASE", rebaseGate, MakeTrack("REBASE-A", 40, 1), 0);
    rebaseDetector.RebaseTracks("REBASE", rebaseGate,
        new[] { MakeTrack("REBASE-A", 80, 2) }, 1.0);
    Require(rebaseDetector.Observe("REBASE", rebaseGate, MakeTrack("REBASE-A", 90, 3), 1.1) is null,
        "Reacquisition after an untrusted camera interval must not fabricate a crossing from the blind gap.");

    var stabilizedGateDetector = new TrafficGateCrossingDetector(hysteresisPixels: 1, minimumSpeedPixelsPerSecond: 0.1);
    var staticRoadGate = new TrafficGate(0, 150, 300, 150);
    TrafficTrackedObject RoadTrack(double y) => new("CAMERA-SHAKE-TRACK",
        new TrafficBoundingBox(90, y - 20, 110, y), .9, 2, "car", 1);
    Require(stabilizedGateDetector.Observe("STABLE", staticRoadGate, RoadTrack(140), 0) is null,
        "A vehicle above the gate must not be counted before crossing.");
    var cameraShift = new TrafficAffineTransform(1, 0, 0, 0, 1, 10);
    stabilizedGateDetector.ApplyFrameTransform(cameraShift);
    var movedGate = cameraShift.Apply(staticRoadGate);
    Require(stabilizedGateDetector.Observe("STABLE", movedGate, RoadTrack(150), 1) is null,
        "A camera shift with the vehicle stationary relative to the road must not create a false crossing.");
    var actualCrossing = stabilizedGateDetector.Observe("STABLE", movedGate, RoadTrack(170), 2);
    Require(actualCrossing != null && Math.Abs(actualCrossing.TimestampSeconds - 1.5) < 1e-6,
        "A real vehicle crossing after camera-motion compensation was not detected at the corrected intersection time.");

    // Paired gate: the same TrackId and normalized direction confirms a passage; an unmatched detection remains review-only.
    var pairReconciler = new TrafficPairedGateReconciler(new TrafficGatePairSettings("MAIN", "CONTROL", 0.2, 30));
    var mainPassage = new TrafficGateCrossingEvent("MAIN", "T-25", TrafficCrossingDirection.Forward,
        10, 100, 100, 40, 2, "car", .9);
    var controlPassage = mainPassage with { GateId = "CONTROL", TimestampSeconds = 15, ImageY = 180 };
    Require(!pairReconciler.Observe(mainPassage, "INBOUND").Confirmed,
        "The first event at a paired gate must remain pending until the control gate confirms it.");
    var pairedResult = pairReconciler.Observe(controlPassage, "INBOUND");
    Require(pairedResult.Confirmed && pairedResult.MatchedGateId == "MAIN" &&
            pairReconciler.IsConfirmed("MAIN", "T-25", "INBOUND") &&
            pairReconciler.IsConfirmed("CONTROL", "T-25", "INBOUND") &&
            pairReconciler.IsCountable("MAIN", "T-25", "INBOUND") &&
            !pairReconciler.IsCountable("CONTROL", "T-25", "INBOUND"),
        "A paired control gate must confirm the same passage but never create a second countable vehicle event.");

    // A tracker ID switch between paired gates must still confirm the same physical passage.
    var switchedPairReconciler = new TrafficPairedGateReconciler(
        new TrafficGatePairSettings("MAIN", "CONTROL", 0.2, 30));
    var mainWithIdentity = mainPassage with { TrackId = "TRACK-OLD", PhysicalPassageId = "PASSAGE-42" };
    var controlWithSwitchedId = controlPassage with { TrackId = "TRACK-NEW", PhysicalPassageId = "PASSAGE-42" };
    Require(!switchedPairReconciler.Observe(mainWithIdentity, "INBOUND").Confirmed,
        "The first paired event should wait for its partner even with an explicit passage identity.");
    var switchedPairResult = switchedPairReconciler.Observe(controlWithSwitchedId, "INBOUND");
    Require(switchedPairResult.Confirmed &&
            switchedPairReconciler.IsConfirmed("MAIN", "TRACK-OLD", "INBOUND", "PASSAGE-42") &&
            switchedPairReconciler.IsConfirmed("CONTROL", "TRACK-NEW", "INBOUND", "PASSAGE-42"),
        "A TrackId switch between paired gates broke physical-passage reconciliation.");

    var separatePassage = controlWithSwitchedId with
    {
        TrackId = "TRACK-OTHER", PhysicalPassageId = "PASSAGE-43", TimestampSeconds = 15.1
    };
    Require(!switchedPairReconciler.Observe(separatePassage, "INBOUND").Confirmed,
        "A different physical passage must not inherit another vehicle's paired-gate confirmation.");
    var unpairedPassage = mainPassage with { TrackId = "T-249", TimestampSeconds = 25 };
    pairReconciler.Observe(unpairedPassage, "OUTBOUND");
    Require(pairReconciler.Complete().Count == 1 &&
            !pairReconciler.IsConfirmed("MAIN", "T-249", "OUTBOUND"),
        "An event without a second-gate confirmation must remain an uncounted review candidate.");

    Console.WriteLine("Traffic deduplication, paired gates, camera stabilization, passenger-vehicle refinement, confirmed vehicle memory, axle counts, coefficients and core pipeline regression: PASS");
}
finally
{
    try { Directory.Delete(root, true); } catch { }
}
