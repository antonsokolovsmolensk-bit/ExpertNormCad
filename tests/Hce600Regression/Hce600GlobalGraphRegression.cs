using System.Globalization;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;
using Microsoft.Data.Sqlite;
using OpenCvSharp;

public static class Hce600GlobalGraphRegression
{
    public static void Run(string root)
    {
        TestSqliteBackupWithUnicodePathAndMissingDestinationDirectory(root);
        TestCompletedPooledBlockDatabaseCleanup(root);
        TestPooledRtkResidualClassificationAndSparseIntegrity(root);
        TestPooledSparseConnectivityGate(root);
        TestPooledResumePreflightPopulatesBlockListReadOnly(root);
        Require(Hce600LaptopComputePolicy.ClampColmapThreads(8) == 6 &&
            Hce600LaptopComputePolicy.ClampColmapThreads(12) == 6,
            "Laptop Safe must cap COLMAP worker threads at six even when callers request more.");
        Require(Hce600LaptopComputePolicy.GetAllowedLogicalProcessors(12, highLoad: false) == 6 &&
            Hce600LaptopComputePolicy.GetAllowedLogicalProcessors(12, highLoad: true) == 3,
            "Laptop Safe must use six logical CPUs normally and three under high system load.");
        Require(Hce600LaptopComputePolicy.GetAffinityMask(12, highLoad: false) == 63 &&
            Hce600LaptopComputePolicy.GetAffinityMask(12, highLoad: true) == 7,
            "Laptop Safe affinity masks must match the six/three logical CPU budget.");
        Require(Hce600LaptopComputePolicy.ClampColmapThreads(8, balancedMode: true) == 8 &&
            Hce600LaptopComputePolicy.ClampColmapThreads(12, balancedMode: true) == 8 &&
            Hce600LaptopComputePolicy.GetAllowedLogicalProcessors(12, highLoad: false, balancedMode: true) == 8 &&
            Hce600LaptopComputePolicy.GetAffinityMask(12, highLoad: false, balancedMode: true) == 255,
            "Balanced mode must allow up to eight logical CPUs while the default Safe profile remains capped at six.");
        Require(Hce600LaptopComputePolicy.GetJobCpuRateLimit(12, balancedMode: true) == 6000,
            "Balanced mode must use a separate 60% Job Object CPU cap.");
        Require(Hce600LaptopComputePolicy.DescribeAdaptiveLimits(12, highLoad: false, balancedMode: true)
                .Contains("Balanced: максимум 8 логических CPU; Normal priority; Job Object 60%", StringComparison.Ordinal) &&
            Hce600LaptopComputePolicy.DescribeAdaptiveLimits(12, highLoad: true, balancedMode: true)
                .Contains("адаптивное понижение не применяется", StringComparison.Ordinal),
            "Balanced resource diagnostics must report the actual eight-CPU/Normal/60% profile without Laptop Safe wording.");
        Require(Hce600LaptopComputePolicy.DescribeAdaptiveLimits(12, highLoad: false, balancedMode: false)
                .Contains("Laptop Safe: максимум 6 логических CPU; BelowNormal priority; Job Object 55%", StringComparison.Ordinal) &&
            Hce600LaptopComputePolicy.DescribeAdaptiveLimits(12, highLoad: true, balancedMode: false)
                .Contains("Laptop Safe: максимум 3 логических CPU; Idle priority; Job Object 55%", StringComparison.Ordinal),
            "Laptop Safe diagnostics must report its normal and high-load CPU limits accurately.");
        string priorPowerProfile = AppSettingsManager.Current.Hce600PowerProfile;
        try
        {
            AppSettingsManager.Current.Hce600PowerProfile = Hce600PowerProfilePolicy.LaptopSafe;
            var safeFeatureArgs = Hce600BlockStitchEngine.BuildPooledFeatureExtractionArguments(
                "database.db", "images", 12, 2500);
            int expectedLaptopThreads = Hce600PowerProfilePolicy.Resolve(
                Hce600PowerProfilePolicy.LaptopSafe).WorkerThreads;
            int safeThreadArgIndex = safeFeatureArgs.ToList().IndexOf("--FeatureExtraction.num_threads");
            Require(safeThreadArgIndex >= 0 &&
                    safeFeatureArgs[safeThreadArgIndex + 1] == expectedLaptopThreads.ToString(CultureInfo.InvariantCulture) &&
                    expectedLaptopThreads <= 8,
                "Pooled feature extraction must use the selected Laptop / Safe profile without exceeding eight workers or the host's available logical processors.");
            var simulatedLaptop = Hce600PowerProfilePolicy.Resolve(
                Hce600PowerProfilePolicy.LaptopSafe, logicalProcessorOverride: 12,
                physicalCoreOverride: 6, vramMbOverride: 0);
            Require(simulatedLaptop.WorkerThreads == 8,
                "Laptop / Safe must allow eight workers on a 12-logical-processor host.");
            AppSettingsManager.Current.Hce600PowerProfile = Hce600PowerProfilePolicy.WorkstationMaximum;
            var workstationFeatureArgs = Hce600BlockStitchEngine.BuildPooledFeatureExtractionArguments(
                "database.db", "images", 12, 2500);
            int expectedWorkstationThreads = Hce600PowerProfilePolicy.Resolve(
                Hce600PowerProfilePolicy.WorkstationMaximum).WorkerThreads;
            Require(workstationFeatureArgs[workstationFeatureArgs.ToList().IndexOf("--FeatureExtraction.num_threads") + 1] ==
                    expectedWorkstationThreads.ToString(CultureInfo.InvariantCulture),
                "Pooled feature extraction must apply the selected Workstation / Maximum thread budget.");
        }
        finally { AppSettingsManager.Current.Hce600PowerProfile = priorPowerProfile; }

        Require(Hce600LaptopComputePolicy.MaxOpenMvsWorkerThreads == 2,
            "HCE600 OpenMVS CPU densification must remain limited to two threads.");
        var levelOneDenseArgs = GroundOpenMvsCpuDenseEngine.BuildCpuDensifyArguments(
            "scene.mvs", 2, GroundOpenMvsCpuDenseEngine.DenseAlgorithm.CpuPatchMatch, resolutionLevel: 1);
        int levelArgIndex = levelOneDenseArgs.ToList().IndexOf("--resolution-level");
        Require(levelArgIndex >= 0 && levelOneDenseArgs[levelArgIndex + 1] == "1",
            "OpenMVS pooled dense arguments must preserve the selected Level 1 resolution.");
        Require(Hce600LaptopComputePolicy.GetJobCpuRateLimit(12) == 5500 &&
            Hce600LaptopComputePolicy.GetJobCpuRateLimit(8) == 5500 &&
            Hce600LaptopComputePolicy.GetJobCpuRateLimit(1) == 5500,
            "Windows Job Object hard cap must remain 55% of total machine capacity.");

        byte[] essentialBlob = Enumerable.Range(1, 9)
            .SelectMany(value => BitConverter.GetBytes((double)value)).ToArray();
        double[] decodedEssential = Hce600GlobalGraphPreflight.DecodeEssentialMatrixValues(essentialBlob);
        Require(decodedEssential.SequenceEqual(Enumerable.Range(1, 9).Select(value => (double)value)),
            "COLMAP Essential matrix decoding must copy all nine doubles, not nine bytes.");
        long forwardPairId = Hce600GlobalGraphPreflight.BuildColmapPairId(31, 12);
        long reversedPairId = Hce600GlobalGraphPreflight.BuildColmapPairId(12, 31);
        Require(forwardPairId == reversedPairId &&
                forwardPairId / 2147483647L == 12 &&
                forwardPairId % 2147483647L == 31,
            "COLMAP pair_id must canonicalize image IDs to low/high order even when frame order is reversed.");

        string database = Path.Combine(root, "hce600-global-graph.sqlite");
        using var store = new Hce600GlobalGraphStore(database);
        Require(string.Equals(store.JournalMode, "wal", StringComparison.OrdinalIgnoreCase),
            "Global graph database must use WAL mode.");

        string a = Hce600GlobalGraphStore.CreateStableFrameId("task-a", "images/a.jpg");
        string b = Hce600GlobalGraphStore.CreateStableFrameId("task-b", "images/b.jpg");
        var now = DateTime.UtcNow;
        var frames = new[]
        {
            new Hce600GlobalGraphStore.FrameRecord(a, "task-a", 0, "a.jpg", @"C:\fixture\a.jpg",
                null, 100, 200, 30, null, null, null, null, null, null, null,
                1600, 1200, 1000, "hash-a", "VALID", null, now),
            new Hce600GlobalGraphStore.FrameRecord(b, "task-b", 21, "b.jpg", @"C:\fixture\b.jpg",
                null, 101, 203, 30.2, null, null, null, null, null, null, null,
                1600, 1200, 1000, "hash-b", "VALID", null, now)
        };
        Require(store.UpsertFrames(frames) == 2, "Frame upsert count mismatch.");
        Require(store.CountRows("Frames") == 2, "Frame registry row count mismatch.");

        // Leave an earlier candidate without a verification row so candidate_edge_id
        // and verified_edge_id cannot accidentally coincide in this fixture.
        var unverifiedCandidate = new Hce600GlobalGraphStore.CandidateEdgeRecord(
            a, b, "TURNING", "test-v1", 3.0, 0.1);
        Require(store.InsertCandidateEdges(new[] { unverifiedCandidate }) == 1,
            "Unverified candidate seed insert failed.");
        var candidate = new Hce600GlobalGraphStore.CandidateEdgeRecord(
            b, a, "SPATIAL", "test-v1", 3.16, 0.2, null, null, 0.9, 0.9);
        Require(store.InsertCandidateEdges(new[] { candidate }) == 1,
            "Candidate edge insert failed.");
        var crossChannel = candidate with { Channel = "CROSS_IMAGE_TASK_SPATIAL_EXHAUSTIVE" };
        var reversedDuplicate = crossChannel with { FrameIdA = a, FrameIdB = b };
        var canonicalOverlap = Hce600GlobalGraphPreflight.CanonicalizeCandidateRecords(
            new[] { candidate, crossChannel, reversedDuplicate });
        Require(canonicalOverlap.Count == 2 &&
            canonicalOverlap.Select(x => x.Channel).Distinct().Count() == 2,
            "Persistence canonicalization must collapse reversed same-channel duplicates but retain channel provenance.");
        Require(store.InsertCandidateEdges(new[] { crossChannel, reversedDuplicate }) == 1 &&
            store.CountRows("CandidateEdges") == 3,
            "SQLite must accept CROSS_IMAGE_TASK_SPATIAL_EXHAUSTIVE and ignore only exact unique-key duplicates.");

        Require(store.InsertCandidateEdges(new[] { candidate }) == 0,
            "Candidate edge uniqueness was not enforced.");
        long edgeId = store.FindCandidateEdgeId(a, b, "SPATIAL", "test-v1")
            ?? throw new InvalidOperationException("Candidate edge ID was not persisted.");

        var verified = new Hce600GlobalGraphStore.VerifiedEdgeRecord(
            edgeId, "verify-1", 2, 100, 120, 0.83, 3.16, 4.2, 0.8,
            "GEOMETRY_VALID", true, true, true);
        Require(store.InsertVerifiedEdges(new[] { verified }) == 1,
            "Verified edge insert failed.");
        Require(store.CountRows("VerifiedEdges") == 1, "Verified edge row count mismatch.");

        long verifiedEdgeId = store.FindVerifiedEdgeId(edgeId, "verify-1")
            ?? throw new InvalidOperationException("Verified edge primary key was not persisted.");
        Require(verifiedEdgeId != edgeId,
            "Regression fixture must distinguish CandidateEdges and VerifiedEdges ID domains.");
        bool candidateIdRejectedAsBoundary = false;
        try
        {
            store.ReplaceBlockAssignments("assign-wrong-id", new[]
            {
                new Hce600GlobalGraphStore.BlockAssignmentRecord(b, "block-a", "CONTEXT",
                    "GRAPH_BOUNDARY_LINK", a, edgeId, "assign-wrong-id")
            });
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            candidateIdRejectedAsBoundary = true;
        }
        Require(candidateIdRejectedAsBoundary,
            "BlockAssignments must reject a CandidateEdgeId where a VerifiedEdgeId is required.");

        var assignments = new[]
        {
            new Hce600GlobalGraphStore.BlockAssignmentRecord(a, "block-a", "PRIMARY",
                "GRAPH_CLUSTER", null, null, "assign-1"),
            new Hce600GlobalGraphStore.BlockAssignmentRecord(b, "block-a", "CONTEXT",
                "GRAPH_BOUNDARY_LINK", a, verifiedEdgeId, "assign-1")
        };
        Require(store.ReplaceBlockAssignments("assign-1", assignments) == 2,
            "Block assignment insert failed.");
        Require(store.CountRows("BlockAssignments") == 2, "Block assignment count mismatch.");

        store.InsertProcessingRecord(new Hce600GlobalGraphStore.ProcessingRecord(
            "run-1", "GRAPH", null, "SCHEMA_INIT", "SUCCESS",
            now, DateTime.UtcNow, 0.1, 1024, 2, 2));
        Require(store.CountRows("ProcessingRecords") == 1,
            "Processing record was not persisted.");

        var track = Hce600GlobalGraphStore.CalculateTrackDirections(new[]
        {
            new Hce600GlobalGraphStore.TrackInput("t0", "task-a", 0, 200, 100, 30),
            new Hce600GlobalGraphStore.TrackInput("t1", "task-a", 1, 200.4, 100, 30),
            new Hce600GlobalGraphStore.TrackInput("t2", "task-a", 2, 200.4, 100, 30),
            new Hce600GlobalGraphStore.TrackInput("s0", "stationary-task", 0, 10, 10, 5),
            new Hce600GlobalGraphStore.TrackInput("s1", "stationary-task", 1, 10, 10, 5),
            new Hce600GlobalGraphStore.TrackInput("s2", "stationary-task", 2, 10, 10, 5)
        });
        Require(track.Count == 6 && track.Single(x => x.FrameId == "t1").AzimuthDeg.HasValue &&
            Math.Abs(track.Single(x => x.FrameId == "t1").AzimuthDeg!.Value - 90.0) < 1e-6,
            "Track azimuth must be clockwise from grid north.");
        Require(!track.Single(x => x.FrameId == "s2").AzimuthDeg.HasValue,
            "A stationary-only track must not invent a track azimuth.");

        TestCandidateBuilder();
        TestVisualRetrieval(root);
        TestNullableColmapGeometryBlobs();
        TestConsistentColmapSnapshot(root);
        TestBlockDatabaseSnapshotAndExhaustivePairList(root);
        TestSparseReprojectionQualityReader(root);
        TestRawMatchImporterExport(root);
        TestRawMatchesPreservedWhenRansacRejectsGeometry(root);
        TestRunPooledAsyncAcceptsRansacRejectedRawPairs(root);
        TestPooledMapperFallbackSelection();
        TestPooledModelAlignerReferenceExport(root);
        TestPooledResumeKeepsExistingBlockDatabase(root);
        TestPooledResumeInspectionDisplaysBlockDetails(root);
        TestResumePrefersLatestTopUpDatabase(root);
        TestFullOpenCvTriangulation();
        TestRealColmap411Fixture();
        TestPrimarySurfaceOwnership(root);
        TestGraphPartitioning();
        TestGateMetrics();
        TestMainComponentGateAllowsEightyPercent();
        TestPartitionerKeepsSecondaryComponents();
        TestDenseGraphBoundedSearch();
        TestGeometricIndependentDirections();
        TestConfig2ConnectivityWithoutAngle();
        TestFundamentalConnectivityAndSeparateScaleGate();
        TestPartitionerUsesAllVerifiedTopologyEdges();
    }

    private static void TestConsistentColmapSnapshot(string root)
    {
        string sourceDirectory = Path.Combine(root, "исходная база с пробелами");
        string destinationRoot = Path.Combine(Path.GetTempPath(), "Экспертнормкад база с пробелами");
        const string snapshotFileName = "colmap-snapshot-copy.db";
        const int expectedSnapshotPathLength = 205;
        int paddingLength = expectedSnapshotPathLength - destinationRoot.Length -
            snapshotFileName.Length - 2;
        Require(paddingLength > 0 && paddingLength < 240,
            "The 205-character SQLite reader fixture path must fit in one Windows directory component.");
        string destinationDirectory = Path.Combine(destinationRoot, new string('я', paddingLength));
        Directory.CreateDirectory(sourceDirectory);
        string sourcePath = Path.Combine(sourceDirectory, "colmap-snapshot-source.db");
        string snapshotPath = Path.Combine(destinationDirectory, snapshotFileName);
        Require(Path.GetFullPath(snapshotPath).Length == expectedSnapshotPathLength &&
            snapshotPath.Contains("Экспертнормкад база с пробелами", StringComparison.Ordinal) &&
            snapshotPath.Contains('я'),
            "Production reader regression must use an exact 205-character Cyrillic path containing spaces.");

        // Keep a real WAL-mode SQLite writer/reader handle open with Windows
        // read/write sharing while the snapshot is copied. This reproduces the
        // pooled-reader handle that previously made File.Copy fail on database.db-wal.
        using (var writer = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = sourcePath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false
        }.ToString()))
        {
            writer.Open();
            using (var command = writer.CreateCommand())
            {
                command.CommandText = "PRAGMA journal_mode=WAL;";
                Require(Convert.ToString(command.ExecuteScalar())?.Equals("wal", StringComparison.OrdinalIgnoreCase) == true,
                    "Snapshot fixture must use WAL journal mode.");
                command.CommandText = "CREATE TABLE SnapshotProbe(value TEXT NOT NULL);";
                command.ExecuteNonQuery();
                command.CommandText = "INSERT INTO SnapshotProbe(value) VALUES('committed-wal-row');";
                command.ExecuteNonQuery();
                command.CommandText = "CREATE TABLE matches(pair_id INTEGER PRIMARY KEY, rows INTEGER NOT NULL);";
                command.ExecuteNonQuery();
                command.CommandText = "CREATE TABLE two_view_geometries(pair_id INTEGER PRIMARY KEY, rows INTEGER NOT NULL, config INTEGER NOT NULL);";
                command.ExecuteNonQuery();
                command.CommandText = "INSERT INTO matches(pair_id, rows) VALUES(12345, 7);";
                command.ExecuteNonQuery();
            }

            string walPath = sourcePath + "-wal";
            Require(File.Exists(walPath), "WAL-mode fixture must create database.db-wal.");
            using (var sharedWalReader = new FileStream(walPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete))
            {
                Hce600GlobalGraphPreflight.CreateConsistentColmapSnapshot(sourcePath, snapshotPath);
            }
        }
        Require(File.Exists(snapshotPath) && Directory.Exists(destinationDirectory),
            "Snapshot helper must create a missing nested destination directory and database.");

        using var copy = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = snapshotPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        copy.Open();
        using var verify = copy.CreateCommand();
        verify.CommandText = "SELECT value FROM SnapshotProbe;";
        Require(Convert.ToString(verify.ExecuteScalar()) == "committed-wal-row",
            "Closed-file snapshot must preserve all committed source rows.");

        // Exercise the production reader against the checkpointed destination copy,
        // not against the original DB. This is deliberately an exact 205-character
        // Cyrillic path containing spaces, and the fixture began with a non-empty WAL
        // but no copied SHM. The production reader must open this path using the same
        // minimal ReadWrite connection settings as the destination checkpoint.
        Require(snapshotPath.Length == 205,
            "ReadColmapPairStates regression must exercise the exact 205-character path.");
        var readPairStates = typeof(Hce600GlobalGraphPreflight).GetMethod(
            "ReadColmapPairStates", BindingFlags.NonPublic | BindingFlags.Static);
        Require(readPairStates is not null, "Production ReadColmapPairStates method must be discoverable for regression.");
        object? states = readPairStates!.Invoke(null,
            new object[] { snapshotPath, new long[] { 12345 }, CancellationToken.None });
        int stateCount = Convert.ToInt32(states!.GetType().GetProperty("Count")!.GetValue(states));
        Require(stateCount == 1,
            "ReadColmapPairStates must read the checkpointed DB+WAL snapshot successfully in ReadWrite mode.");

        // Reproduce the field failure exactly: an upstream caller accidentally
        // supplies a complete SQLite connection string to a method expecting a path.
        // The production reader must unwrap Data Source rather than nest it again.
        string accidentalConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = snapshotPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false
        }.ToString();
        object? normalizedStates = readPairStates!.Invoke(null,
            new object[] { accidentalConnectionString, new long[] { 12345 }, CancellationToken.None });
        int normalizedStateCount = Convert.ToInt32(normalizedStates!.GetType().GetProperty("Count")!.GetValue(normalizedStates));
        Require(normalizedStateCount == 1,
            "ReadColmapPairStates must unwrap a legacy Data Source=... connection string and never double-wrap it.");

        bool overwriteRejected = false;
        try { Hce600GlobalGraphPreflight.CreateConsistentColmapSnapshot(sourcePath, snapshotPath); }
        catch (IOException) { overwriteRejected = true; }
        Require(overwriteRejected, "Snapshot helper must never overwrite an existing destination.");
    }

    private static void TestBlockDatabaseSnapshotAndExhaustivePairList(string root)
    {
        string source = Path.Combine(root, "global-block-snapshot-source.db");
        string verifiedCopy = Path.Combine(root, "global-block-snapshot-verified.db");
        string missingCopy = Path.Combine(root, "global-block-snapshot-missing.db");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = source, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false
        }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
CREATE TABLE rigs(rig_id INTEGER PRIMARY KEY,ref_sensor_id INTEGER NOT NULL,ref_sensor_type INTEGER NOT NULL);
CREATE TABLE rig_sensors(rig_id INTEGER NOT NULL,sensor_id INTEGER NOT NULL,sensor_type INTEGER NOT NULL,sensor_from_rig BLOB);
CREATE TABLE frames(frame_id INTEGER PRIMARY KEY,rig_id INTEGER NOT NULL);
CREATE TABLE frame_data(frame_id INTEGER NOT NULL,data_id INTEGER NOT NULL,sensor_id INTEGER NOT NULL,sensor_type INTEGER NOT NULL);
CREATE TABLE images(image_id INTEGER PRIMARY KEY,name TEXT NOT NULL UNIQUE,camera_id INTEGER NOT NULL);
CREATE TABLE pose_priors(pose_prior_id INTEGER PRIMARY KEY,corr_data_id INTEGER NOT NULL);
CREATE TABLE keypoints(image_id INTEGER PRIMARY KEY,rows INTEGER NOT NULL,cols INTEGER NOT NULL,data BLOB NOT NULL);
CREATE TABLE descriptors(image_id INTEGER PRIMARY KEY,rows INTEGER NOT NULL,cols INTEGER NOT NULL,data BLOB NOT NULL);
CREATE TABLE matches(pair_id INTEGER PRIMARY KEY,rows INTEGER NOT NULL,cols INTEGER NOT NULL,data BLOB NOT NULL);
CREATE TABLE two_view_geometries(pair_id INTEGER PRIMARY KEY,rows INTEGER NOT NULL,cols INTEGER NOT NULL,data BLOB NOT NULL,config INTEGER NOT NULL);
INSERT INTO rigs VALUES(1,1,0),(2,2,0),(3,3,0);
INSERT INTO rig_sensors VALUES(1,1,0,NULL),(2,2,0,NULL),(3,3,0,NULL);
INSERT INTO frames VALUES(1,1),(2,2),(3,3);
INSERT INTO frame_data VALUES(1,1,1,0),(2,2,2,0),(3,3,3,0);
INSERT INTO images VALUES(1,'task_01/a.jpg',1),(2,'task_02/b.jpg',2),(3,'task_03/c.jpg',3);
INSERT INTO pose_priors VALUES(1,1),(2,2),(3,3);
INSERT INTO keypoints VALUES(1,1,6,X'000000000000'),(2,1,6,X'000000000000'),(3,1,6,X'000000000000');
INSERT INTO descriptors VALUES(1,1,128,zeroblob(128)),(2,1,128,zeroblob(128)),(3,1,128,zeroblob(128));
INSERT INTO matches VALUES(2147483650,2,2,X'00000000000000000000000000000000');
INSERT INTO two_view_geometries VALUES(2147483649,2,2,X'00000000000000000000000000000000',2),(2147483650,1,2,X'00000000000000000000000000000000',1);";
            command.ExecuteNonQuery();
        }
        var verifiedMap = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["task_01/a.jpg"] = "__hce600_pooled/a.jpg",
            ["task_02/b.jpg"] = "__hce600_pooled/b.jpg"
        };
        var verified = Hce600GlobalGraphPreflight.CreateBlockDatabaseFromGlobalGraphSnapshot(
            source, verifiedCopy, verifiedMap);
        Require(verified.ImageCount == 2 && verified.ExistingVerifiedPairs == 1,
            "Block snapshot must retain the already verified two_view_geometries pair for its selected images.");
        using (var block = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = verifiedCopy, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString()))
        {
            block.Open();
            using var command = block.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM images WHERE name LIKE '__hce600_pooled/%';";
            Require(Convert.ToInt32(command.ExecuteScalar()) == 2,
                "Block snapshot must rename selected global images to the staged block namespace.");
            command.CommandText = "SELECT COUNT(*) FROM keypoints;";
            Require(Convert.ToInt32(command.ExecuteScalar()) == 2,
                "Block snapshot must preserve keypoints only for the selected block images.");
            command.CommandText = "SELECT COUNT(*) FROM frames;";
            Require(Convert.ToInt32(command.ExecuteScalar()) == 2,
                "COLMAP 4.1.1 block snapshot must prune rig frames to the selected images.");
            command.CommandText = "SELECT COUNT(*) FROM frame_data;";
            Require(Convert.ToInt32(command.ExecuteScalar()) == 2,
                "COLMAP 4.1.1 block snapshot must prune frame_data to the selected images.");
            command.CommandText = "SELECT COUNT(*) FROM rigs;";
            Require(Convert.ToInt32(command.ExecuteScalar()) == 2,
                "COLMAP 4.1.1 block snapshot must retain only rigs referenced by selected frames.");
            command.CommandText = "SELECT COUNT(*) FROM pose_priors;";
            Require(Convert.ToInt32(command.ExecuteScalar()) == 0,
                "Global pose priors must be removed before block-local priors are applied.");
        }
        var completePairs = Hce600GlobalGraphPreflight.WriteMissingBlockPairsList(
            verifiedCopy, Path.Combine(root, "block-verified-pairs.txt"));
        Require(completePairs.ImageCount == 2 && completePairs.TotalPossiblePairs == 1 &&
            completePairs.ExistingVerifiedPairs == 1 && completePairs.MissingPairIds.Count == 0,
            "Exhaustive block matcher must reuse the existing verified pair and schedule no duplicate work.");

        var missingMap = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["task_01/a.jpg"] = "__hce600_pooled/a.jpg",
            ["task_03/c.jpg"] = "__hce600_pooled/c.jpg"
        };
        var missing = Hce600GlobalGraphPreflight.CreateBlockDatabaseFromGlobalGraphSnapshot(
            source, missingCopy, missingMap);
        var pairList = Hce600GlobalGraphPreflight.WriteMissingBlockPairsList(
            missingCopy, Path.Combine(root, "block-missing-pairs.txt"));
        Require(missing.ImageCount == 2 && pairList.MissingPairIds.Count == 1 &&
            pairList.ExistingVerifiedPairs == 0,
            "Exhaustive block matcher must schedule a missing intra-block pair when no verified geometry exists.");
        Require(Hce600GlobalGraphPreflight.CountMatchedBlockPairsWithoutGeometry(
            missingCopy, pairList.MissingPairIds) == 1,
            "Block QA must detect raw matches that still lack verified geometry.");
        using var sourceCheck = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = source, Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        sourceCheck.Open();
        using var sourceQuery = sourceCheck.CreateCommand();
        sourceQuery.CommandText = "SELECT COUNT(*) FROM images;";
        Require(Convert.ToInt32(sourceQuery.ExecuteScalar()) == 3,
            "Block snapshot creation must never prune or rename the source Global Graph database.");
    }

    private static void TestSparseReprojectionQualityReader(string root)
    {
        string model = Path.Combine(root, "sparse-quality-model");
        Directory.CreateDirectory(model);
        string points = Path.Combine(model, "points3D.bin");
        using (var stream = new FileStream(points, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write((ulong)2);
            writer.Write((ulong)1);
            writer.Write(1.0); writer.Write(2.0); writer.Write(3.0);
            writer.Write((byte)10); writer.Write((byte)20); writer.Write((byte)30);
            writer.Write(0.5);
            writer.Write((ulong)1);
            writer.Write((uint)1); writer.Write((uint)0);
            writer.Write((ulong)2);
            writer.Write(4.0); writer.Write(5.0); writer.Write(6.0);
            writer.Write((byte)40); writer.Write((byte)50); writer.Write((byte)60);
            writer.Write(0.7);
            writer.Write((ulong)2);
            writer.Write((uint)1); writer.Write((uint)1);
            writer.Write((uint)2); writer.Write((uint)0);
        }
        var quality = Hce600BlockStitchEngine.ReadSparseModelReprojectionQuality(model);
        Require(quality.PointCount == 2 && quality.MeanReprojectionErrorPx.HasValue &&
            Math.Abs(quality.MeanReprojectionErrorPx.Value - 0.6) < 1e-9,
            "COLMAP points3D.bin QA reader must compute the mean reprojection error in pixels.");
    }

    private static void TestRawMatchImporterExport(string root)
    {
        string databasePath = Path.Combine(root, "colmap-raw-matches.db");
        string outputPath = Path.Combine(root, "colmap-raw-matches.txt");
        long pairId = 2147483647L * 3 + 9;
        byte[] raw = new byte[4 * sizeof(uint)];
        Buffer.BlockCopy(new uint[] { 2, 7, 11, 13 }, 0, raw, 0, raw.Length);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false
        }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE matches(pair_id INTEGER PRIMARY KEY, rows INTEGER NOT NULL, cols INTEGER NOT NULL, data BLOB NOT NULL); INSERT INTO matches(pair_id,rows,cols,data) VALUES($pair,2,2,$data);";
            command.Parameters.AddWithValue("$pair", pairId);
            command.Parameters.AddWithValue("$data", raw);
            command.ExecuteNonQuery();
        }
        Hce600GlobalGraphPreflight.ExportRawMatchesForColmapVerification(
            databasePath, new[] { pairId },
            new Dictionary<long, (string ImageA, string ImageB)> { [pairId] = ("task_01/a.jpg", "task_02/b.jpg") },
            outputPath);
        string[] lines = File.ReadAllLines(outputPath);
        Require(lines.Length >= 4 && lines[0] == "task_01/a.jpg task_02/b.jpg" &&
            lines[1] == "2 7" && lines[2] == "11 13",
            "Raw COLMAP matches must be exported with stable image order and exact uint32 feature indices.");

        string connectionStringInput = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private, Pooling = false
        }.ToString();
        Hce600GlobalGraphPreflight.ExportRawMatchesForColmapVerification(
            connectionStringInput, new[] { pairId },
            new Dictionary<long, (string ImageA, string ImageB)> { [pairId] = ("task_01/a.jpg", "task_02/b.jpg") },
            outputPath);
        Require(File.ReadAllLines(outputPath)[0] == "task_01/a.jpg task_02/b.jpg",
            "Raw-match export must defensively unwrap a legacy SQLite connection string to its database file path.");
    }

    private static void TestRawMatchesPreservedWhenRansacRejectsGeometry(string root)
    {
        string databasePath = Path.Combine(root, "colmap-raw-ransac-rejection.db");
        const long pairId = 2147483647L * 3 + 9;
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false
        }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
CREATE TABLE matches(pair_id INTEGER PRIMARY KEY, rows INTEGER NOT NULL);
CREATE TABLE two_view_geometries(pair_id INTEGER PRIMARY KEY, rows INTEGER NOT NULL, config INTEGER NOT NULL);
INSERT INTO matches(pair_id, rows) VALUES($pair, 14);";
            command.Parameters.AddWithValue("$pair", pairId);
            command.ExecuteNonQuery();
        }

        var readPairStates = typeof(Hce600GlobalGraphPreflight).GetMethod(
            "ReadColmapPairStates", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("ReadColmapPairStates must be discoverable.");
        var validate = typeof(Hce600GlobalGraphPreflight).GetMethod(
            "ValidateRawMatchPreservation", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("ValidateRawMatchPreservation must be discoverable.");

        object before = readPairStates.Invoke(null,
            new object[] { databasePath, new long[] { pairId }, CancellationToken.None })!;
        object after = readPairStates.Invoke(null,
            new object[] { databasePath, new long[] { pairId }, CancellationToken.None })!;
        int rejectedGeometry = Convert.ToInt32(validate.Invoke(null,
            new object[] { new long[] { pairId }, before, after }));
        Require(rejectedGeometry == 1,
            "A 14-correspondence matches row must be preserved and counted as a non-fatal RANSAC/geometry rejection when no two_view_geometries row exists.");

        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM matches WHERE pair_id=$pair;";
            command.Parameters.AddWithValue("$pair", pairId);
            command.ExecuteNonQuery();
        }
        object missingAfter = readPairStates.Invoke(null,
            new object[] { databasePath, new long[] { pairId }, CancellationToken.None })!;
        bool missingMatchRejected = false;
        try { validate.Invoke(null, new object[] { new long[] { pairId }, before, missingAfter }); }
        catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException)
        {
            missingMatchRejected = true;
        }
        Require(missingMatchRejected,
            "The raw-match validator must still fail when the original matches-table row is actually missing.");
    }

    private static void TestRunPooledAsyncAcceptsRansacRejectedRawPairs(string root)
    {
        string databasePath = Path.Combine(root, "pooled-ransac-rejected-pairs.db");
        const int rejectedCount = 651;
        var pairIds = Enumerable.Range(0, rejectedCount)
            .Select(i => 2147483647L * 3 + 1000 + i).ToArray();
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false
        }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
CREATE TABLE matches(pair_id INTEGER PRIMARY KEY, rows INTEGER NOT NULL);
CREATE TABLE two_view_geometries(pair_id INTEGER PRIMARY KEY, rows INTEGER NOT NULL, config INTEGER NOT NULL);";
            command.ExecuteNonQuery();
            command.CommandText = "INSERT INTO matches(pair_id, rows) VALUES($pair, 14);";
            var parameter = command.Parameters.Add("$pair", SqliteType.Integer);
            command.Prepare();
            foreach (long pairId in pairIds)
            {
                parameter.Value = pairId;
                command.ExecuteNonQuery();
            }
        }

        int ransacRejected = Hce600BlockStitchEngine.CountPooledRansacRejectedRawPairs(
            databasePath, pairIds);
        Require(ransacRejected == rejectedCount,
            "RunPooledAsync must report all 651 raw-match pairs rejected by the min_num_inliers=15 geometry gate and continue to Mapper; absence of two_view_geometries is not a block-fatal error.");
    }

    private static void TestPooledMapperFallbackSelection()
    {
        Require(Hce600BlockStitchEngine.ShouldRunPooledOrdinaryMapperFallback(3, 80),
            "A successful pose_prior_mapper process with only 3 registered frames must trigger ordinary mapper fallback.");
        Require(!Hce600BlockStitchEngine.ShouldRunPooledOrdinaryMapperFallback(80, 80),
            "The ordinary mapper fallback must not run when pose_prior_mapper reaches the registration minimum.");
        Require(Hce600BlockStitchEngine.ShouldPreferPooledOrdinaryMapperFallback(3, 120),
            "The fallback model must be selected when it registers more frames than the prior model.");
        Require(!Hce600BlockStitchEngine.ShouldPreferPooledOrdinaryMapperFallback(120, 3),
            "The fallback model must not replace a better pose-prior model.");
        Require(!Hce600BlockStitchEngine.ShouldPreferPooledOrdinaryMapperFallback(120, 120),
            "Equal-size models must keep the original pose-prior result deterministically.");
    }

    private static void TestPooledModelAlignerReferenceExport(string root)
    {
        string folder = Path.Combine(root, "pooled-model-aligner-reference-export");
        Directory.CreateDirectory(folder);
        var frames = new List<Hce600PooledBlockPlanner.Frame>();
        for (int i = 0; i < 6; i++)
        {
            string relative = "frame_" + i.ToString("D2") + ".jpg";
            string full = Path.Combine(folder, relative);
            File.WriteAllBytes(full, new byte[] { (byte)(i + 1) });
            frames.Add(new Hce600PooledBlockPlanner.Frame("task-A", relative, full,
                "base-A", "shift-A", 100 + i, 200 + i, 10 + i, 0));
        }
        var frameNamespace = Hce600PooledFrameNamespace.Create(frames);
        var controls = frames.ToDictionary(Hce600PooledBlockPlanner.FrameKey,
            frame => new Hce600PooledFrameNamespace.LocalControl(
                Hce600PooledBlockPlanner.FrameKey(frame), frame.E, frame.N, frame.H, frame.Yaw, 1),
            StringComparer.OrdinalIgnoreCase);
        string[] registered = frameNamespace.Bindings.Take(4)
            .Select(binding => binding.ColmapImageName).ToArray();
        string output = Path.Combine(folder, "references.txt");
        int rows = frameNamespace.WriteModelAlignerReferenceFile(output, controls, registered);
        string[] lines = File.ReadAllLines(output);
        Require(rows == 4 && lines.Length == 4 &&
            lines[0].StartsWith(frameNamespace.Bindings[0].ColmapImageName + " 100 200 10", StringComparison.Ordinal) &&
            !lines.Any(line => line.Contains(frameNamespace.Bindings[4].ColmapImageName, StringComparison.Ordinal)),
            "model_aligner reference export must use exact namespaced COLMAP image names and only registered cameras with finite local E/N/H.");
        Require(rows == 4 && lines.All(line => !string.IsNullOrWhiteSpace(line)),
            "pooled reference export must remain deterministic and contain only registered camera references; alignment is performed by in-process RANSAC Sim3, not COLMAP model_aligner.");
    }

    private static void TestPooledResumeKeepsExistingBlockDatabase(string root)
    {
        string databasePath = Path.Combine(root, "pooled-resume-existing-block.db");
        string[] imageNames = Enumerable.Range(1, 6)
            .Select(i => "__hce600_pooled/task_" + i.ToString("D2") + "/frame.jpg").ToArray();
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false
        }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = @"
CREATE TABLE images(image_id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE);
CREATE TABLE keypoints(image_id INTEGER PRIMARY KEY, rows INTEGER NOT NULL);
CREATE TABLE descriptors(image_id INTEGER PRIMARY KEY, rows INTEGER NOT NULL);";
            command.ExecuteNonQuery();
            for (int i = 0; i < imageNames.Length; i++)
            {
                command.Parameters.Clear();
                command.CommandText = "INSERT INTO images(image_id,name) VALUES($id,$name); INSERT INTO keypoints(image_id,rows) VALUES($id,120); INSERT INTO descriptors(image_id,rows) VALUES($id,120);";
                command.Parameters.AddWithValue("$id", i + 1);
                command.Parameters.AddWithValue("$name", imageNames[i]);
                command.ExecuteNonQuery();
            }
        }
        Require(Hce600GlobalGraphPreflight.HasReusablePooledBlockDatabase(databasePath, imageNames),
            "Resume must retain a saved pooled block database when every staged image still has SIFT keypoints and descriptors.");
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false
        }.ToString()))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM descriptors WHERE image_id=6;";
            command.ExecuteNonQuery();
        }
        Require(!Hce600GlobalGraphPreflight.HasReusablePooledBlockDatabase(databasePath, imageNames),
            "Resume must not trust a saved block database when an expected image has lost its SIFT descriptors.");
    }

    private static void TestPooledResumeInspectionDisplaysBlockDetails(string root)
    {
        string outputRoot = Path.Combine(root, "pooled-resume-ui-inspection");
        string[] smallPrimary = Enumerable.Range(1, 5).Select(i => "task-small/frame_" + i + ".jpg").ToArray();
        string[] runningPrimary = Enumerable.Range(1, 6).Select(i => "task-running/frame_" + i + ".jpg").ToArray();
        string[] runningContext = new[] { "task-context/frame_1.jpg", "task-context/frame_2.jpg" };
        string[] overviewPrimary = Enumerable.Range(1, 6).Select(i => "task-overview/frame_" + i + ".jpg").ToArray();
        var small = new Hce600PooledBlockPlanner.Block("POOL/TEST/SMALL", "ctx-small", 0, 1, 2, 3,
            smallPrimary, Array.Empty<string>(), false);
        var running = new Hce600PooledBlockPlanner.Block("POOL/TEST/RUNNING", "ctx-running", 2, 4, 5, 6,
            runningPrimary, runningContext, false);
        var overview = new Hce600PooledBlockPlanner.Block("POOL/TEST/OVERVIEW", "ctx-overview", 3, 5, 6, 7,
            overviewPrimary, Array.Empty<string>(), false);
        var allPrimary = smallPrimary.Concat(runningPrimary).Concat(overviewPrimary).ToArray();
        var owners = allPrimary.ToDictionary(x => x,
            x => x.StartsWith("task-small/", StringComparison.Ordinal) ? small.Key
                : x.StartsWith("task-running/", StringComparison.Ordinal) ? running.Key : overview.Key,
            StringComparer.OrdinalIgnoreCase);
        Hce600PooledManifestStore.SaveNew(outputRoot,
            new Hce600PooledBlockPlanner.Plan(new[] { small, running, overview }, owners, Array.Empty<string>()));
        Hce600PooledManifestStore.UpdateBlockState(outputRoot, running.Key, "RUNNING");
        Hce600PooledManifestStore.UpdateBlockState(outputRoot, overview.Key, "OVERVIEW", "Completed as overview-only output.");

        string blockId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(running.Key)))[..16];
        string latestRunWorkspace = Path.Combine(outputRoot, "_PROCESS_QUEUE", "POOLED_BLOCKS",
            blockId + "_RUN_20261227_010000_test");
        Directory.CreateDirectory(latestRunWorkspace);
        File.WriteAllText(Path.Combine(latestRunWorkspace, "database.db"), "preserved pooled database");

        var inspected = Hce600PooledResumeInspection.Inspect(outputRoot);
        var smallItem = inspected.Queue.Blocks.Single(x => x.Key == small.Key);
        var runningItem = inspected.Queue.Blocks.Single(x => x.Key == running.Key);
        var overviewItem = inspected.Queue.Blocks.Single(x => x.Key == overview.Key);
        Require(smallItem.DisplayStatus == "[Пропущен <6 кадров]" &&
            smallItem.PrimaryFrameCount == 5 && smallItem.ContextFrameCount == 0,
            "Pooled inspection UI must show the explicit skipped-under-six status and Primary/Context counts.");
        Require(runningItem.DisplayStatus == "[В работе]" &&
            runningItem.PrimaryFrameCount == 6 && runningItem.ContextFrameCount == 2 &&
            runningItem.ImagePaths.Count == 8,
            "Pooled inspection UI must expose the running status and the complete Primary/Context frame inventory.");
        Require(overviewItem.DisplayStatus == "[Готово]" && overviewItem.Error == "Completed as overview-only output.",
            "Pooled inspection must distinguish a completed overview product from an error state.");
        Require(string.Equals(runningItem.WorkspacePath, latestRunWorkspace, StringComparison.OrdinalIgnoreCase) &&
            runningItem.OutputSummary.Contains(Path.Combine(latestRunWorkspace, "database.db"), StringComparison.OrdinalIgnoreCase) &&
            runningItem.PlannerParameters.Contains("Ярус H=2", StringComparison.Ordinal) &&
            runningItem.PrimaryFrameKeys.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length == 6 &&
            runningItem.ContextFrameKeys.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries).Length == 2,
            "Pooled inspection must resolve the latest preserved _RUN_ workspace and expose planner/output paths and exact Primary/Context membership.");
    }

    private static void TestResumePrefersLatestTopUpDatabase(string root)
    {
        string olderRun = Path.Combine(root, "resume-old-run");
        string latestRun = Path.Combine(root, "resume-latest-topup-run");
        string olderDb = Path.Combine(olderRun, "_IMAGE_TASK_GRAPH", "database.db");
        string latestDb = Path.Combine(latestRun, "_IMAGE_TASK_GRAPH", "database.db");
        Directory.CreateDirectory(Path.GetDirectoryName(olderDb)!);
        Directory.CreateDirectory(Path.GetDirectoryName(latestDb)!);
        File.WriteAllText(olderDb, "older SIFT base");
        File.WriteAllText(latestDb, "latest Top-Up base");
        File.WriteAllText(latestDb + "-wal", "latest durable Top-Up WAL");
        DateTime olderTime = DateTime.UtcNow.AddHours(-2);
        DateTime latestTime = DateTime.UtcNow.AddMinutes(-1);
        File.SetLastWriteTimeUtc(olderDb, olderTime);
        File.SetLastWriteTimeUtc(latestDb, olderTime);
        File.SetLastWriteTimeUtc(latestDb + "-wal", latestTime);

        var order = typeof(Hce600GlobalGraphPreflight).GetMethod(
            "OrderReusableRunDirectories", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("OrderReusableRunDirectories must be discoverable.");
        var ordered = ((IEnumerable<string>)order.Invoke(null,
            new object[] { new[] { olderRun, latestRun } })!).ToArray();
        Require(ordered.Length == 2 && string.Equals(ordered[0], latestRun, StringComparison.OrdinalIgnoreCase),
            "Resume must prefer the run with the newest database/WAL write, preserving the completed overnight Top-Up instead of an older SIFT-only base.");
    }

    private static void TestCandidateBuilder()
    {
        var crossLevelFrames = new[]
        {
            new Hce600GlobalGraphCandidateBuilder.Frame("low-a", "lower", 0, 100, 200, 30, 179, 90),
            new Hce600GlobalGraphCandidateBuilder.Frame("low-b", "lower", 1, 100.5, 200, 30, -179, 90),
            new Hce600GlobalGraphCandidateBuilder.Frame("upper-a", "upper", 0, 101, 200, 33, null, null),
            new Hce600GlobalGraphCandidateBuilder.Frame("remote-a", "remote", 0, 260, 200, 30, null, null)
        };
        var withoutRetrieval = Hce600GlobalGraphCandidateBuilder.Build(crossLevelFrames);
        Require(!withoutRetrieval.Any(x => x.Channel == "SPATIAL" &&
            x.FrameIdA.Contains("low-a") && x.FrameIdB.Contains("upper-a")),
            "Cross-level spatial candidates above 2.5 m require visual retrieval.");
        var withRetrieval = Hce600GlobalGraphCandidateBuilder.Build(crossLevelFrames,
            new[] { new Hce600GlobalGraphCandidateBuilder.VisualCandidate("low-a", "upper-a", 0.92) });
        var crossLevel = withRetrieval.Single(x => x.Channel == "SPATIAL" &&
            x.FrameIdA == "low-a" && x.FrameIdB == "upper-a");
        Require(crossLevel.RetrievalScore == 0.92,
            "Cross-level spatial candidate must retain the retrieval score.");
        var remoteRetrieval = Hce600GlobalGraphCandidateBuilder.Build(crossLevelFrames,
            new[] { new Hce600GlobalGraphCandidateBuilder.VisualCandidate("low-a", "remote-a", 0.99) });
        Require(remoteRetrieval.Any(x => x.Channel == "VISUAL_RETRIEVAL" &&
            x.FrameIdA == "low-a" && x.FrameIdB == "remote-a"),
            "Distant visual retrieval candidates must remain available for global loop closure.");
        var wrap = withRetrieval.Single(x => x.Channel == "SEQUENTIAL" &&
            x.FrameIdA == "low-a" && x.FrameIdB == "low-b");
        Require(wrap.YawDifferenceDeg.HasValue &&
            Math.Abs(wrap.YawDifferenceDeg.Value - 2.0) < 1e-6,
            "Yaw wrap at +179/-179 degrees must produce a 2-degree circular difference.");

        var exhaustiveFrames = new List<Hce600GlobalGraphCandidateBuilder.Frame>
        {
            new("task-a-anchor", "ImageTask_A", 0, 1000, 2000, 10, 0, null)
        };
        for (int i = 0; i < 24; i++)
        {
            double angle = i * (Math.PI * 2.0 / 24.0);
            exhaustiveFrames.Add(new Hce600GlobalGraphCandidateBuilder.Frame(
                "task-b-" + i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture),
                "ImageTask_B", i, 1000 + Math.Cos(angle) * 54.0,
                2000 + Math.Sin(angle) * 54.0, 100 + i * 7.5, null, null));
        }
        exhaustiveFrames.Add(new Hce600GlobalGraphCandidateBuilder.Frame(
            "task-c-outside", "ImageTask_C", 0, 1056, 2000, 10, null, null));
        var exhaustive = Hce600GlobalGraphCandidateBuilder.Build(exhaustiveFrames,
            options: new Hce600GlobalGraphCandidateBuilder.Options(MaximumCrossImageTaskGraph: true));
        var exhaustiveAnchorPairs = exhaustive.Where(x =>
            x.Channel == "CROSS_IMAGE_TASK_SPATIAL_EXHAUSTIVE" &&
            x.FrameIdA == "task-a-anchor").ToArray();
        Require(exhaustiveAnchorPairs.Length == 24,
            "Cross-ImageTask exhaustive spatial channel must retain every in-radius pair beyond the legacy 18-neighbor cap.");
        Require(exhaustiveAnchorPairs.All(x => x.SpatialDistanceM <= 55.0 &&
            x.HeightDifferenceM.HasValue && x.HeightDifferenceM.Value >= 90.0),
            "Cross-ImageTask exhaustive spatial channel must use E/N radius only and must not veto large elevation differences.");
        Require(!exhaustive.Any(x => x.Channel == "CROSS_IMAGE_TASK_SPATIAL_EXHAUSTIVE" &&
            (x.FrameIdA == "task-a-anchor" && x.FrameIdB == "task-c-outside")),
            "Cross-ImageTask exhaustive spatial channel must enforce its configured plan radius.");

        var balancedFrames = new List<Hce600GlobalGraphCandidateBuilder.Frame>();
        for (int task = 0; task < 4; task++)
        for (int i = 0; i < 40; i++)
        {
            double angle = i * (Math.PI * 2.0 / 40.0);
            balancedFrames.Add(new Hce600GlobalGraphCandidateBuilder.Frame(
                $"balanced-{task}-{i:D2}", $"ImageTask_{(char)('A' + task)}", i,
                Math.Cos(angle) * 18.0, Math.Sin(angle) * 18.0,
                task * 1000.0 + i, null, null));
        }
        var balanced = Hce600GlobalGraphCandidateBuilder.Build(balancedFrames);
        var balancedCross = balanced.Where(x =>
            x.Channel == "CROSS_IMAGE_TASK_SPATIAL_EXHAUSTIVE").ToArray();
        Require(balancedCross.Length > 0 && balancedCross.Length <= balancedFrames.Count * 32,
            "Default cross-task graph must use a bounded per-frame quota rather than full all-pairs expansion.");
        Require(balancedCross.All(x => x.SpatialDistanceM <= 48.0 &&
            x.HeightDifferenceM.HasValue && x.HeightDifferenceM.Value >= 900.0),
            "Balanced cross-task graph must use 48 m E/N radius and must not apply a height veto.");
        var anchorEdges = balancedCross.Where(x =>
            x.FrameIdA == "balanced-0-00" || x.FrameIdB == "balanced-0-00").ToArray();
        Require(anchorEdges.Select(x => x.FrameIdA == "balanced-0-00" ? x.FrameIdB : x.FrameIdA)
                .Select(id => id.Split('-')[1]).Distinct().Count() >= 3,
            "Balanced quota must distribute selected bridges across neighboring ImageTasks.");
        var defaultOptions = new Hce600GlobalGraphCandidateBuilder.Options();
        Require(!defaultOptions.MaximumCrossImageTaskGraph &&
            defaultOptions.BalancedCrossImageTaskNeighborQuota == 32 &&
            Math.Abs(defaultOptions.BalancedCrossImageTaskSpatialRadiusMeters - 48.0) < 1e-9,
            "Default candidate density must be the laptop-safe balanced 48 m / 32-neighbor profile.");

        var turnFrames = new[]
        {
            new Hce600GlobalGraphCandidateBuilder.Frame("turn-0", "turn-task", 0, 10, 10, 5, 0, null),
            new Hce600GlobalGraphCandidateBuilder.Frame("turn-1", "turn-task", 1, 10.1, 10, 5, 90, null),
            new Hce600GlobalGraphCandidateBuilder.Frame("turn-2", "turn-task", 2, 10.1, 10.1, 5, 180, null),
            new Hce600GlobalGraphCandidateBuilder.Frame("turn-3", "turn-task", 3, 10, 10.1, 5, -90, null),
            new Hce600GlobalGraphCandidateBuilder.Frame("turn-4", "turn-task", 4, 10, 10, 5, 0, null)
        };
        var turns = Hce600GlobalGraphCandidateBuilder.DetectInPlaceTurningEvents(
            turnFrames, maxDisplacementMeters: 1.0, minimumAccumulatedYawDegrees: 300, maxEventFrames: 10);
        Require(turns.Count == 1 && Math.Abs(Math.Abs(turns[0].AccumulatedYawDegrees) - 360) < 1e-6,
            "In-place full rotation must accumulate normalized intermediate yaw increments.");
        var turnEdges = Hce600GlobalGraphCandidateBuilder.Build(turnFrames, turningEvents: turns);
        var protectedTurnEdges = turnEdges.Where(x => x.Channel == "TURNING").ToArray();
        Require(protectedTurnEdges.Length == 4 &&
            protectedTurnEdges.All(x => x.IsProtected && x.ProtectionGroupId == turns[0].EventId),
            "Turning event must create protected anchor links to every intermediate view.");
        Require(turnEdges.Where(x => x.Channel == "SEQUENTIAL").All(x => !x.IsProtected),
            "Ordinary sequential edges must not inherit turning-event protection.");
    }

    private static void TestVisualRetrieval(string root)
    {
        string aPath = Path.Combine(root, "global-retrieval-a.png");
        string bPath = Path.Combine(root, "global-retrieval-b.png");
        string cPath = Path.Combine(root, "global-retrieval-c.png");
        using var a = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(20));
        using var b = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(20));
        using var d = new Mat(64, 64, MatType.CV_8UC1, Scalar.All(235));
        Cv2.Rectangle(a, new Rect(8, 8, 24, 40), Scalar.All(220), -1);
        Cv2.Rectangle(b, new Rect(8, 8, 24, 40), Scalar.All(220), -1);
        Cv2.Circle(d, new Point(32, 32), 20, Scalar.All(10), -1);
        Require(Cv2.ImWrite(aPath, a) && Cv2.ImWrite(bPath, b) && Cv2.ImWrite(cPath, d),
            "Visual retrieval image fixtures could not be written.");

        var candidates = Hce600GlobalVisualRetrieval.BuildCandidates(new[]
        {
            new Hce600GlobalVisualRetrieval.ImageInput("a", aPath, 30),
            new Hce600GlobalVisualRetrieval.ImageInput("b", bPath, 30),
            new Hce600GlobalVisualRetrieval.ImageInput("c", cPath, 33)
        }, neighborsPerImage: 1);
        Require(candidates.Count > 0 && candidates.All(x =>
            double.IsFinite(x.SimilarityScore) && x.FrameA != x.FrameB),
            "Perceptual visual retrieval must return finite, distinct frame proposals.");
        Require(candidates.Any(x => (x.FrameA == "a" && x.FrameB == "b") ||
            (x.FrameA == "b" && x.FrameB == "a")),
            "Visually identical frames should rank as retrieval neighbours.");

        var tiedInputs = Enumerable.Range(0, 128)
            .Select(i => new Hce600GlobalVisualRetrieval.ImageInput(
                "tie-frame-" + i.ToString("D3"), aPath, 30))
            .ToArray();
        var tiedCandidates = Hce600GlobalVisualRetrieval.BuildCandidates(tiedInputs, neighborsPerImage: 8);
        var tiedDegrees = tiedInputs.ToDictionary(x => x.FrameId, _ => 0, StringComparer.Ordinal);
        foreach (var pair in tiedCandidates)
        {
            tiedDegrees[pair.FrameA]++;
            tiedDegrees[pair.FrameB]++;
        }
        Require(tiedDegrees.Values.Max() <= 40,
            "Equal pHash distances must not create early-frame visual hubs through index-order tie bias.");
    }

    private static void TestNullableColmapGeometryBlobs()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using (var create = connection.CreateCommand())
        {
            create.CommandText = "CREATE TABLE two_view_geometries (pair_id INTEGER, rows INTEGER, data BLOB, config INTEGER, E BLOB, F BLOB, H BLOB);" +
                "INSERT INTO two_view_geometries VALUES (1, 0, NULL, 1, NULL, NULL, NULL);";
            create.ExecuteNonQuery();
        }
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT data,E,F,H FROM two_view_geometries WHERE pair_id=1;";
        using var reader = command.ExecuteReader();
        Require(reader.Read(), "SQLite NULL-blob regression row was not created.");
        for (int ordinal = 0; ordinal < 4; ordinal++)
            Require(Hce600GlobalGraphPreflight.ReadNullableBlob(reader, ordinal).Length == 0,
                "COLMAP two_view_geometries NULL BLOB values must be read as empty arrays without throwing.");
    }

    private static void TestPrimarySurfaceOwnership(string root)
    {
        string source = Path.Combine(root, "global-owner-source.ply");
        File.WriteAllText(source,
            "ply\nformat ascii 1.0\nelement vertex 2\nproperty double x\nproperty double y\nproperty double z\nproperty uchar red\nproperty uchar green\nproperty uchar blue\nend_header\n" +
            "1 0 0 255 0 0\n9 0 0 0 255 0\n", System.Text.Encoding.ASCII);
        var cameras = new[]
        {
            new Hce600CameraAccuracy("cam-a", 0, 0, 0, 0, 0, true, true, false),
            new Hce600CameraAccuracy("cam-b", 10, 0, 0, 0, 0, true, true, false)
        };
        var owners = new[]
        {
            new Hce600PooledZoneSplitter.PrimaryOwnerCamera("frame-a", "BLOCK-A", 0, 0, 0),
            new Hce600PooledZoneSplitter.PrimaryOwnerCamera("frame-b", "BLOCK-B", 10, 0, 0)
        };
        var a = Hce600PooledZoneSplitter.Split(source,
            Path.Combine(root, "owner-a-working.ply"), Path.Combine(root, "owner-a-overview.ply"),
            cameras, globalPrimaryOwners: owners, currentBlockId: "BLOCK-A");
        var b = Hce600PooledZoneSplitter.Split(source,
            Path.Combine(root, "owner-b-working.ply"), Path.Combine(root, "owner-b-overview.ply"),
            cameras, globalPrimaryOwners: owners, currentBlockId: "BLOCK-B");
        Require(a.WorkingPoints == 1 && b.WorkingPoints == 1 &&
            a.WorkingPoints + b.WorkingPoints == 2,
            "Global Primary ownership must assign each point to exactly one block.");
    }

    private static void TestDenseGraphBoundedSearch()
    {
        const int frameCount = 300;
        var frames = Enumerable.Range(0, frameCount).Select(i =>
        {
            double angle = 2.0 * Math.PI * i / frameCount;
            return new Hce600GlobalGraphPartitioner.GateFrame(
                "D" + i.ToString("D4"), "dense-task", i,
                Math.Cos(angle) * 100.0, Math.Sin(angle) * 100.0);
        }).ToArray();
        var edges = new List<Hce600GlobalGraphPartitioner.GateEdge>();
        var graphEdges = new List<Hce600GlobalGraphPartitioner.GraphEdge>();
        for (int i = 0; i < frameCount; i++)
        for (int j = i + 1; j < frameCount; j++)
        {
            string a = frames[i].FrameId, b = frames[j].FrameId;
            edges.Add(new Hce600GlobalGraphPartitioner.GateEdge(a, b, 120, 2, 4.0, 5.0));
            graphEdges.Add(new Hce600GlobalGraphPartitioner.GraphEdge(a, b, 8.0, "DENSE", true));
        }

        var gate = Hce600GlobalGraphPartitioner.EvaluateGate(
            frames, edges, edges.Count, cancellationToken: CancellationToken.None,
            maxDegreeOfParallelism: 2);
        Require(gate.ConnectedComponents == 1 && gate.FramesWithTwoIndependentLinks == frameCount,
            "Dense graph gate must retain complete verified connectivity and independent direction support.");

        var plan = Hce600GlobalGraphPartitioner.Build(
            frames.Select(x => new Hce600GlobalGraphPartitioner.GraphFrame(
                x.FrameId, x.ImageTaskId, x.CaptureIndex)),
            graphEdges, 80, CancellationToken.None, maxDegreeOfParallelism: 2);
        Require(plan.PrimaryOwners.Count == frameCount && plan.Blocks.Count > 1,
            "Dense graph partition must assign every frame while bounding per-node topology and boundary edges.");

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        bool gateCancelled = false, partitionCancelled = false;
        try { Hce600GlobalGraphPartitioner.EvaluateGate(frames, edges, edges.Count, cancellationToken: cancelled.Token); }
        catch (OperationCanceledException) { gateCancelled = true; }
        try { Hce600GlobalGraphPartitioner.Build(
            frames.Select(x => new Hce600GlobalGraphPartitioner.GraphFrame(x.FrameId, x.ImageTaskId, x.CaptureIndex)),
            graphEdges, 80, cancelled.Token); }
        catch (OperationCanceledException) { partitionCancelled = true; }
        Require(gateCancelled && partitionCancelled,
            "Dense graph gate and partition must observe cancellation tokens.");
    }

    private static void TestGraphPartitioning()
    {
        var frames = new[]
        {
            new Hce600GlobalGraphPartitioner.GraphFrame("A", "T1", 0, "portal-upper"),
            new Hce600GlobalGraphPartitioner.GraphFrame("B", "T1", 1, "portal-upper"),
            new Hce600GlobalGraphPartitioner.GraphFrame("C", "T2", 30, "portal-lower"),
            new Hce600GlobalGraphPartitioner.GraphFrame("D", "T2", 31, "portal-lower"),
            new Hce600GlobalGraphPartitioner.GraphFrame("E", "T3", 0)
        };
        var edges = new[]
        {
            new Hce600GlobalGraphPartitioner.GraphEdge("A", "C", 10, "VISUAL_RETRIEVAL", true)
        };
        var plan = Hce600GlobalGraphPartitioner.Build(frames, edges, 3);
        Require(plan.PrimaryOwners.Count == frames.Length,
            "Every graph frame must have exactly one Primary owner.");
        Require(plan.PrimaryOwners["A"] == plan.PrimaryOwners["B"],
            "A protected portal group must never be split.");
        Require(plan.PrimaryOwners["C"] == plan.PrimaryOwners["D"],
            "A protected lower-level group must never be split.");
        Require(plan.Blocks.All(x => x.TotalFrames <= 3),
            "Primary plus Context must respect the hard block budget.");
        Require(plan.Assignments.Any(x => x.Role == "CONTEXT"),
            "A boundary edge should be mirrored with Context when capacity permits.");
        Require(plan.CutWeight == 10,
            "Graph partitioner must report the weight of the cut boundary.");
    }

    private static void TestGateMetrics()
    {
        var frames = new[]
        {
            new Hce600GlobalGraphPartitioner.GateFrame("A", "T1", 0, 0, 0),
            new Hce600GlobalGraphPartitioner.GateFrame("B", "T2", 0, 10, 0),
            new Hce600GlobalGraphPartitioner.GateFrame("C", "T3", 0, 0, 10),
            new Hce600GlobalGraphPartitioner.GateFrame("D", "T4", 0, 10, 10)
        };
        var edges = new[]
        {
            new Hce600GlobalGraphPartitioner.GateEdge("A", "B", 100, 2, 3.0, 4.0),
            new Hce600GlobalGraphPartitioner.GateEdge("A", "C", 100, 2, 4.0, 5.0),
            new Hce600GlobalGraphPartitioner.GateEdge("B", "C", 100, 2, 3.5, 4.5),
            new Hce600GlobalGraphPartitioner.GateEdge("C", "D", 100, 2, 4.0, 4.0)
        };
        var options = new Hce600GlobalGraphPartitioner.GateOptions(
            MinIndependentFrameShare: 0.50,
            MinConfig2VerifiedShare: 0.55,
            MinInterpassConfig2Pairs: 3,
            MinMainComponentShare: 0.98);
        var metrics = Hce600GlobalGraphPartitioner.EvaluateGate(frames, edges, 8, options);
        Require(metrics.Passed, "A graph meeting the explicit gate fixture must pass.");
        Require(Math.Abs(metrics.Config2ShareOfAllCandidates - 0.5) < 1e-9,
            "config=2 share of all candidate pairs must use candidate count denominator.");
        Require(Math.Abs(metrics.Config2ShareOfVerifiedPairs - 1.0) < 1e-9,
            "config=2 share of verified pairs must use inliers>0 denominator.");
        Require(Math.Abs(metrics.SufficientAngleShareOfConfig2 - 1.0) < 1e-9,
            "Sufficient triangulation-angle share must be reported separately.");
        Require(metrics.InterpassConfig2Pairs == 4,
            "Interpass pair count must apply the baseline and triangulation gates.");
        Require(metrics.LargestComponentShare == 1.0,
            "All 3D-connected frames must form one main component.");

        var disconnectedFrames = frames.Concat(new[]
        {
            new Hce600GlobalGraphPartitioner.GateFrame("E", "T5", 0),
            new Hce600GlobalGraphPartitioner.GateFrame("F", "T6", 0)
        }).ToArray();
        var disconnectedEdges = edges.Concat(new[]
        {
            new Hce600GlobalGraphPartitioner.GateEdge("E", "F", 80, 2, 3.0, 4.0)
        }).ToArray();
        var disconnected = Hce600GlobalGraphPartitioner.EvaluateGate(
            disconnectedFrames, disconnectedEdges, 9, options);
        Require(!disconnected.Passed && disconnected.IsolatedFrames.Count == 2 &&
            disconnected.IsolatedFrames.All(x => x.Reason == "OUTSIDE_MAIN_COMPONENT"),
            "Gate must report every frame in a secondary component, not only degree-zero vertices.");
    }

    private static void TestMainComponentGateAllowsEightyPercent()
    {
        var frames = new[]
        {
            new Hce600GlobalGraphPartitioner.GateFrame("A", "T1", 0, 0, 0),
            new Hce600GlobalGraphPartitioner.GateFrame("B", "T2", 0, 10, 0),
            new Hce600GlobalGraphPartitioner.GateFrame("C", "T3", 0, 0, 10),
            new Hce600GlobalGraphPartitioner.GateFrame("D", "T4", 0, 10, 10),
            new Hce600GlobalGraphPartitioner.GateFrame("E", "T5", 0)
        };
        var edges = new[]
        {
            new Hce600GlobalGraphPartitioner.GateEdge("A", "B", 100, 2, 10.0, 4.0),
            new Hce600GlobalGraphPartitioner.GateEdge("A", "C", 100, 2, 10.0, 5.0),
            new Hce600GlobalGraphPartitioner.GateEdge("B", "D", 100, 2, 10.0, 4.5)
        };
        var options = new Hce600GlobalGraphPartitioner.GateOptions(
            MinIndependentFrameShare: 0, MinConfig2VerifiedShare: 0, MinInterpassConfig2Pairs: 0);
        var accepted = Hce600GlobalGraphPartitioner.EvaluateGate(frames, edges, 3, options);
        Require(accepted.Passed && Math.Abs(accepted.LargestComponentShare - 0.80) < 1e-9 &&
            accepted.IsolatedFrames.Count == 1,
            "An 80% main component must pass the default gate when all scale/independence checks are satisfied.");
        var sixFrames = frames.Concat(new[] { new Hce600GlobalGraphPartitioner.GateFrame("F", "T6", 0) }).ToArray();
        var rejected = Hce600GlobalGraphPartitioner.EvaluateGate(sixFrames, edges, 3, options);
        Require(!rejected.Passed && rejected.FailedRules.Any(x => x.StartsWith("MAIN_COMPONENT_SHARE<80", StringComparison.Ordinal)),
            "A main component below 80% must remain blocked even when all other gate thresholds are disabled.");
    }

    private static void TestPartitionerKeepsSecondaryComponents()
    {
        var frames = Enumerable.Range(0, 27).Select(i =>
            new Hce600GlobalGraphPartitioner.GraphFrame("F" + i.ToString("D2"), "T" + (i / 3).ToString("D2"), i)).ToArray();
        var edges = new List<Hce600GlobalGraphPartitioner.GraphEdge>();
        void AddChain(int start, int count)
        {
            for (int i = start; i < start + count - 1; i++)
                edges.Add(new Hce600GlobalGraphPartitioner.GraphEdge("F" + i.ToString("D2"),
                    "F" + (i + 1).ToString("D2"), 10, "TEST", true));
        }
        AddChain(0, 4); AddChain(4, 20); AddChain(24, 3);
        var plan = Hce600GlobalGraphPartitioner.Build(frames, edges, 475);
        Require(plan.Blocks.Count == 3 && plan.PrimaryOwners.Count == 27,
            "The main and all secondary components must remain separately assigned for block-level scheduling.");
        Require(plan.Blocks.Any(x => x.Primary.Count == 20) && plan.Blocks.Any(x => x.Primary.Count == 4) &&
            plan.Blocks.Any(x => x.Primary.Count == 3),
            "Secondary components must not be discarded; the pooled runner applies its <6-frame skip.");
    }
    private static void TestFullOpenCvTriangulation()
    {
        const int count = 16;
        const double fx = 1000, fy = 1000;
        var kp1 = new List<byte>(); var kp2 = new List<byte>(); var matches = new List<byte>();
        for (int i = 0; i < count; i++)
        {
            double x = ((i % 4) - 1.5) * 0.35, y = ((i / 4) - 1.5) * 0.25, z = 6.0 + i * 0.15;
            foreach (float v in new[] { (float)(fx * x / z), (float)(fy * y / z), 1f, 0f, 0f, 0f })
                kp1.AddRange(BitConverter.GetBytes(v));
            foreach (float v in new[] { (float)(fx * (x - 1.0) / z), (float)(fy * y / z), 1f, 0f, 0f, 0f })
                kp2.AddRange(BitConverter.GetBytes(v));
            matches.AddRange(BitConverter.GetBytes((uint)i));
            matches.AddRange(BitConverter.GetBytes((uint)i));
        }
        // COLMAP FULL_OPENCV ID 6: fx,fy,cx,cy,k1,k2,p1,p2,k3,k4,k5,k6.
        byte[] camera = new[] { fx, fy, 0d, 0d, 0d, 0d, 0d, 0d, 0d, 0d, 0d, 0d }
            .SelectMany(BitConverter.GetBytes).ToArray();
        // Row-major E for horizontal translation; matches are uint32 index pairs.
        byte[] essential = new[] { 0d, 0d, 0d, 0d, 0d, 1d, 0d, -1d, 0d }
            .SelectMany(BitConverter.GetBytes).ToArray();
        double? angle = Hce600GlobalGraphPreflight.ComputeMedianTriangulationAngleFromColmapBlobs(
            6, camera, 6, camera, essential, matches.ToArray(), count,
            count, 6, kp1.ToArray(), count, 6, kp2.ToArray());
        Require(angle.HasValue && double.IsFinite(angle.Value) && angle.Value > 3.0,
            "COLMAP FULL_OPENCV model 6 must produce a finite triangulation angle above 3 degrees.");
    }


    private static void TestRealColmap411Fixture()
    {
        // Real COLMAP 4.1.1 fixture: pair_id=2147483649, image IDs 1/2,
        // FULL_OPENCV model 6, 16 sampled rows from 411 verified inliers.
        // Only X/Y are reconstructed because the triangulation routine intentionally
        // ignores the remaining keypoint columns.
        byte[] camera = Convert.FromBase64String(
            "ZmZmZmZ0mEBmZmZmZnSYQGZmZmZmSohAAAAAAADYgkBN9PkoIy6ov3TOT3EceNA/Ff2hmSfXVL+CO1CnPLpRP5LNVfMckd6/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA");
        byte[] essential = Convert.FromBase64String(
            "HelCj6Tdur+gStRX1J/tPzrcoXA6utE/bQjJ9x3w7b/4T/o/CMCkv0260TfB7NS/7FhkKSUWw79luCaX2zbMP84jcH7G+Jg/");
        (uint A, uint B)[] pairs =
        {
            (49,87),(15,155),(23,205),(1866,214),(77,215),(78,216),(32,219),(93,223),
            (94,224),(247,231),(81,241),(124,242),(311,277),(364,306),(333,323),(398,334)
        };
        (int Index, float X, float Y)[] xy1 =
        {
            (49,1377.1524658203125f,55.29955291748047f),(15,544.8228149414062f,29.0340633392334f),
            (23,28.603763580322266f,37.988372802734375f),(1866,213.7537384033203f,67.23531341552734f),
            (77,265.6302490234375f,72.62174987792969f),(78,265.6302490234375f,72.62174987792969f),
            (32,29.041757583618164f,48.81437301635742f),(93,279.1517028808594f,85.79764556884766f),
            (94,279.1517028808594f,85.79764556884766f),(247,1204.38232421875f,194.43455505371094f),
            (81,29.685985565185547f,76.72966003417969f),(124,317.35699462890625f,109.722412109375f),
            (311,1271.1898193359375f,241.91546630859375f),(364,1353.221923828125f,265.69854736328125f),
            (333,1103.295654296875f,250.504150390625f),(398,1335.72021484375f,279.4361877441406f)
        };
        (int Index, float X, float Y)[] xy2 =
        {
            (87,1521.383056640625f,249.5137176513672f),(155,668.3302001953125f,324.2128601074219f),
            (205,176.63314819335938f,382.8476257324219f),(214,357.30487060546875f,392.5508728027344f),
            (215,406.4460144042969f,392.3890686035156f),(216,406.4460144042969f,392.3890686035156f),
            (219,177.04920959472656f,393.3476257324219f),(223,419.31207275390625f,402.4645080566406f),
            (224,419.31207275390625f,402.4645080566406f),(231,1322.5565185546875f,406.9632568359375f),
            (241,178.69256591796875f,420.6902160644531f),(242,457.6136169433594f,421.1509399414062f),
            (277,1412.62744140625f,446.3101196289062f),(306,1525.951416015625f,462.24249267578125f),
            (323,1238.4652099609375f,470.6973876953125f),(334,1509.8955078125f,475.9571838378906f)
        };
        byte[] matches = new byte[pairs.Length * 2 * sizeof(uint)];
        for (int i = 0; i < pairs.Length; i++)
        {
            Buffer.BlockCopy(BitConverter.GetBytes(pairs[i].A), 0, matches, i * 8, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(pairs[i].B), 0, matches, i * 8 + 4, 4);
        }
        byte[] keypoints1 = new byte[4548 * 2 * sizeof(float)];
        byte[] keypoints2 = new byte[3986 * 2 * sizeof(float)];
        foreach (var point in xy1)
        {
            Buffer.BlockCopy(BitConverter.GetBytes(point.X), 0, keypoints1, point.Index * 8, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(point.Y), 0, keypoints1, point.Index * 8 + 4, 4);
        }
        foreach (var point in xy2)
        {
            Buffer.BlockCopy(BitConverter.GetBytes(point.X), 0, keypoints2, point.Index * 8, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(point.Y), 0, keypoints2, point.Index * 8 + 4, 4);
        }

        double? angle = Hce600GlobalGraphPreflight.ComputeMedianTriangulationAngleFromColmapBlobs(
            6, camera, 6, camera, essential, matches, pairs.Length,
            4548, 2, keypoints1, 3986, 2, keypoints2);
        Require(angle.HasValue && double.IsFinite(angle.Value) && angle.Value > 0.1 && angle.Value < 2.0,
            "Real COLMAP 4.1.1 FULL_OPENCV fixture must decode E/matches/keypoints and return a non-zero low-parallax angle.");
    }

    private static void TestGeometricIndependentDirections()
    {
        var collinearFrames = new[]
        {
            new Hce600GlobalGraphPartitioner.GateFrame("C", "task-a", 0, 0, 0),
            new Hce600GlobalGraphPartitioner.GateFrame("E1", "task-b", 100, 10, 0),
            new Hce600GlobalGraphPartitioner.GateFrame("E2", "task-c", 200, 20, 0),
            new Hce600GlobalGraphPartitioner.GateFrame("W1", "task-d", 300, -10, 0)
        };
        var collinearEdges = new[]
        {
            new Hce600GlobalGraphPartitioner.GateEdge("C", "E1", 40, 2, 10, 4),
            new Hce600GlobalGraphPartitioner.GateEdge("C", "E2", 40, 2, 20, 4),
            new Hce600GlobalGraphPartitioner.GateEdge("C", "W1", 40, 2, 10, 4)
        };
        var collinear = Hce600GlobalGraphPartitioner.EvaluateGate(
            collinearFrames, collinearEdges, 2,
            new Hce600GlobalGraphPartitioner.GateOptions(MinIndependentFrameShare: 0));
        Require(collinear.FramesWithTwoIndependentLinks == 0,
            "Distant links on the same plan line must not count as independent, even across ImageTasks.");

        var crossingFrames = new[]
        {
            new Hce600GlobalGraphPartitioner.GateFrame("C", "task-a", 0, 0, 0),
            new Hce600GlobalGraphPartitioner.GateFrame("E", "task-a", 1, 10, 0),
            new Hce600GlobalGraphPartitioner.GateFrame("N", "task-a", 2, 0, 10)
        };
        var crossingEdges = new[]
        {
            new Hce600GlobalGraphPartitioner.GateEdge("C", "E", 40, 2, 10, 4),
            new Hce600GlobalGraphPartitioner.GateEdge("C", "N", 40, 2, 10, 4)
        };
        var crossing = Hce600GlobalGraphPartitioner.EvaluateGate(
            crossingFrames, crossingEdges, 2,
            new Hce600GlobalGraphPartitioner.GateOptions(MinIndependentFrameShare: 0));
        Require(crossing.FramesWithTwoIndependentLinks == 1,
            "Crossing plan-view branches must count as independent directions.");

        var invalidFrames = new[]
        {
            new Hce600GlobalGraphPartitioner.GateFrame("C", "task-a", 0, 0, 0),
            new Hce600GlobalGraphPartitioner.GateFrame("Z", "task-b", 1, double.NaN, 0),
            new Hce600GlobalGraphPartitioner.GateFrame("D", "task-c", 2, 0, 0)
        };
        var invalidEdges = new[]
        {
            new Hce600GlobalGraphPartitioner.GateEdge("C", "Z", 40, 2, 0, 4),
            new Hce600GlobalGraphPartitioner.GateEdge("C", "D", 40, 2, 0, 4)
        };
        var invalid = Hce600GlobalGraphPartitioner.EvaluateGate(
            invalidFrames, invalidEdges, 2,
            new Hce600GlobalGraphPartitioner.GateOptions(MinIndependentFrameShare: 0));
        Require(invalid.FramesWithTwoIndependentLinks == 0,
            "Invalid coordinates and zero-length baselines must not create independent directions.");
    }

    private static void TestConfig2ConnectivityWithoutAngle()
    {
        var frames = new[]
        {
            new Hce600GlobalGraphPartitioner.GateFrame("A", "T1", 0),
            new Hce600GlobalGraphPartitioner.GateFrame("B", "T2", 0),
            new Hce600GlobalGraphPartitioner.GateFrame("C", "T3", 0)
        };
        var edges = new[]
        {
            new Hce600GlobalGraphPartitioner.GateEdge("A", "B", 25, 2, 4.0, null),
            new Hce600GlobalGraphPartitioner.GateEdge("B", "C", 30, 2, 5.0, 1.5)
        };
        var metrics = Hce600GlobalGraphPartitioner.EvaluateGate(frames, edges, 3);
        Require(metrics.ConnectedComponents == 1 && metrics.LargestComponentFrames == 3 &&
            Math.Abs(metrics.LargestComponentShare - 1.0) < 1e-9,
            "Every verified config=2 edge must contribute to graph connectivity without an angle threshold.");
        Require(metrics.Config2WithSufficientAngle == 0,
            "The 3-degree threshold must remain a separate quality metric.");
    }

    private static void TestFundamentalConnectivityAndSeparateScaleGate()
    {
        var frames = new[]
        {
            new Hce600GlobalGraphPartitioner.GateFrame("A", "T1", 0, 0, 0),
            new Hce600GlobalGraphPartitioner.GateFrame("B", "T2", 0, 10, 0),
            new Hce600GlobalGraphPartitioner.GateFrame("C", "T3", 0, 20, 0),
            new Hce600GlobalGraphPartitioner.GateFrame("D", "T4", 0, 30, 0),
            new Hce600GlobalGraphPartitioner.GateFrame("E", "T5", 0, 40, 0)
        };
        var edges = new[]
        {
            new Hce600GlobalGraphPartitioner.GateEdge("A", "B", 80, 2, 4.0, 0.15),
            new Hce600GlobalGraphPartitioner.GateEdge("B", "C", 25, 3, 4.0, null),
            new Hce600GlobalGraphPartitioner.GateEdge("C", "D", 24, 3, 4.0, null),
            new Hce600GlobalGraphPartitioner.GateEdge("D", "E", 14, 3, 4.0, null)
        };
        var options = new Hce600GlobalGraphPartitioner.GateOptions(
            MinIndependentFrameShare: 0,
            MinConfig2VerifiedShare: 0,
            MinInterpassConfig2Pairs: 0,
            MinMainComponentShare: 0.80,
            MinTriangulationAngleDegrees: 3.0,
            MinConnectivityTriangulationAngleDegrees: 0.0,
            MinFundamentalInliersForConnectivity: 15);
        var metrics = Hce600GlobalGraphPartitioner.EvaluateGate(frames, edges, 4, options);
        Require(metrics.ConnectedComponents == 2 && metrics.LargestComponentFrames == 4 &&
            Math.Abs(metrics.LargestComponentShare - 0.80) < 1e-9,
            "Config=2 at 0.15 degrees and config=3 with 25/24 inliers must connect; config=3 with 14 must not.");
        Require(metrics.ConnectivityPairCount == 3 && metrics.FundamentalConnectivityPairCount == 2,
            "Connectivity metrics must count all eligible calibrated and >=15-inlier Fundamental edges.");
        Require(metrics.Config2WithSufficientAngle == 0 && metrics.InterpassConfig2Pairs == 0,
            "Near-zero-angle config=2 and config=3 Fundamental edges must not count as strict >=3-degree scale support.");
        Require(Hce600GlobalGraphPartitioner.IsConnectivityEligibleEdge(edges[0], 0.0, 15) &&
            Hce600GlobalGraphPartitioner.IsConnectivityEligibleEdge(edges[1], 0.0, 15) &&
            Hce600GlobalGraphPartitioner.IsConnectivityEligibleEdge(edges[2], 0.0, 15) &&
            !Hce600GlobalGraphPartitioner.IsConnectivityEligibleEdge(edges[3], 0.0, 15),
            "Topology must accept every verified config=2 edge and config=3 from 15 inliers.");

        var graphFrames = frames.Select(x => new Hce600GlobalGraphPartitioner.GraphFrame(
            x.FrameId, x.ImageTaskId, x.CaptureIndex)).ToArray();
        var graphEdges = edges.Take(3).Select(x => new Hce600GlobalGraphPartitioner.GraphEdge(
            x.FrameA, x.FrameB, Math.Max(0.1, x.InlierCount), "TEST", true)).ToArray();
        var plan = Hce600GlobalGraphPartitioner.Build(graphFrames, graphEdges, 10);
        // D-E has only 14 Fundamental inliers and is intentionally excluded.
        // The eligible A-B-C-D component must stay together; E must remain a
        // separate singleton rather than being incorrectly pulled in by the
        // rejected low-inlier edge.
        Require(plan.Blocks.Count == 2 &&
            plan.PrimaryOwners.Count == frames.Length &&
            new[] { "A", "B", "C", "D" }.All(id =>
                plan.PrimaryOwners["A"] == plan.PrimaryOwners[id]) &&
            plan.PrimaryOwners["E"] != plan.PrimaryOwners["A"],
            "BuildBlockAssignments must preserve the eligible A-B-C-D topology and exclude the 14-inlier D-E Fundamental edge.");
    }

    private static void TestPartitionerUsesAllVerifiedTopologyEdges()
    {
        const int leafCount = 67;
        var frames = Enumerable.Range(0, leafCount + 1)
            .Select(i => new Hce600GlobalGraphPartitioner.GraphFrame(
                i == 0 ? "HUB" : "LEAF" + i.ToString("D2"), "task", i)).ToArray();
        var edges = Enumerable.Range(1, leafCount)
            .Select(i => new Hce600GlobalGraphPartitioner.GraphEdge(
                "HUB", "LEAF" + i.ToString("D2"), i, "SEQUENTIAL", true)).ToArray();
        var plan = Hce600GlobalGraphPartitioner.Build(frames, edges, leafCount + 1);
        Require(plan.Blocks.Count == 1 && plan.PrimaryOwners.Count == leafCount + 1,
            "The partitioner must not drop verified links beyond the former top-K=64 per-endpoint cap.");
    }

    private static void TestSqliteBackupWithUnicodePathAndMissingDestinationDirectory(string root)
    {
        string unicodeRoot = Path.Combine(root, "кириллица путь with spaces"); Directory.CreateDirectory(unicodeRoot);
        string sourcePath = Path.Combine(unicodeRoot, "исходная база database.db");
        string destinationPath = Path.Combine(unicodeRoot, "не создано", "вложенная папка", "снимок database.db");
        var builder = new SqliteConnectionStringBuilder { DataSource = Path.GetFullPath(sourcePath), Mode = SqliteOpenMode.ReadWriteCreate, Cache = SqliteCacheMode.Private, Pooling = false };
        using (var source = new SqliteConnection(builder.ToString())) { source.Open(); using var command = source.CreateCommand(); command.CommandText = "CREATE TABLE backup_probe(value TEXT NOT NULL); INSERT INTO backup_probe(value) VALUES ('кириллица и пробелы');"; command.ExecuteNonQuery(); }
        byte[] original = File.ReadAllBytes(sourcePath);
        Require(!Directory.Exists(Path.GetDirectoryName(destinationPath)!), "Destination folder must initially be absent.");
        Hce600GlobalGraphPreflight.CreateConsistentColmapSnapshot(sourcePath, destinationPath);
        Require(File.Exists(destinationPath), "Snapshot must create DB in a missing nested directory.");
        Require(original.SequenceEqual(File.ReadAllBytes(sourcePath)), "Snapshot must not change source database bytes.");
        var read = new SqliteConnectionStringBuilder { DataSource = Path.GetFullPath(destinationPath), Mode = SqliteOpenMode.ReadOnly, Cache = SqliteCacheMode.Private, Pooling = false };
        using var copy = new SqliteConnection(read.ToString()); copy.Open(); using var verify = copy.CreateCommand(); verify.CommandText = "SELECT value FROM backup_probe;";
        Require(string.Equals(verify.ExecuteScalar() as string, "кириллица и пробелы", StringComparison.Ordinal), "Copied database must preserve contents on Cyrillic path with spaces.");
    }
    private static void TestCompletedPooledBlockDatabaseCleanup(string root)
    {
        string outputRoot = Path.Combine(root, "pooled-db-cleanup-regression");
        string pooledRoot = Path.Combine(outputRoot, "_PROCESS_QUEUE", "POOLED_BLOCKS");
        string workspace = Path.Combine(pooledRoot, "block-001");
        string openMvs = Path.Combine(workspace, "openmvs");
        Directory.CreateDirectory(openMvs);
        string blockDb = Path.Combine(workspace, "database.db");
        string wal = blockDb + "-wal";
        string shm = blockDb + "-shm";
        string globalDb = Path.Combine(outputRoot, "_IMAGE_TASK_GRAPH", "database.db");
        Directory.CreateDirectory(Path.GetDirectoryName(globalDb)!);
        File.WriteAllBytes(blockDb, new byte[] { 1, 2, 3, 4 });
        File.WriteAllBytes(wal, new byte[] { 5, 6 });
        File.WriteAllBytes(shm, new byte[] { 7, 8 });
        byte[] globalBytes = { 9, 8, 7, 6, 5 };
        File.WriteAllBytes(globalDb, globalBytes);
        string ply = Path.Combine(openMvs, "scene_dense_georef.ply");
        File.WriteAllText(ply, "ply\nformat ascii 1.0\nelement vertex 8\nproperty float x\nproperty float y\nproperty float z\nend_header\n" + string.Join("\n", Enumerable.Repeat("0 0 0", 8)) + "\n");

        string result = Hce600BlockStitchEngine.TryCleanupCompletedPooledBlockDatabase(
            outputRoot, workspace, ply);
        Require(result.Contains("SUCCESS", StringComparison.Ordinal) &&
            !File.Exists(blockDb) && !File.Exists(wal) && !File.Exists(shm),
            "A completed pooled block must remove its disposable database.db and SQLite WAL/SHM sidecars.");
        Require(File.Exists(ply) && File.Exists(globalDb) &&
            globalBytes.SequenceEqual(File.ReadAllBytes(globalDb)),
            "Pooled DB cleanup must preserve the verified georeferenced PLY and the shared Global Graph database byte-for-byte.");

        string retainedWorkspace = Path.Combine(pooledRoot, "block-002");
        Directory.CreateDirectory(Path.Combine(retainedWorkspace, "openmvs"));
        string retainedDb = Path.Combine(retainedWorkspace, "database.db");
        File.WriteAllBytes(retainedDb, new byte[] { 4, 3, 2, 1 });
        string missingPly = Path.Combine(retainedWorkspace, "openmvs", "scene_dense_georef.ply");
        _ = Hce600BlockStitchEngine.TryCleanupCompletedPooledBlockDatabase(
            outputRoot, retainedWorkspace, missingPly);
        Require(File.Exists(retainedDb),
            "An incomplete block without a verified scene_dense_georef.ply must retain its database for Resume.");
    }

    private static void TestPooledRtkResidualClassificationAndSparseIntegrity(string root)
    {
        Require(Hce600PooledSparseModelQa.ClassifyResidual(0.05, 0.08) == "PASS" &&
            Hce600PooledSparseModelQa.ClassifyResidual(0.075, 0.09) == "WARN_KEEP" &&
            Hce600PooledSparseModelQa.ClassifyResidual(0.10, 0.10) == "WARN_KEEP" &&
            Hce600PooledSparseModelQa.ClassifyResidual(0.100001, 0.02) == "REJECT" &&
            Hce600PooledSparseModelQa.ClassifyResidual(0.02, 0.100001) == "REJECT",
            "RTK policy must PASS at 5/8 cm, WARN and keep through 10/10 cm, and REJECT above 10 cm on either axis.");

        string sourceImage = Path.Combine(root, "pooled-rtk-residual-frame.jpg");
        File.WriteAllBytes(sourceImage, new byte[] { 1, 2, 3 });
        var frame = new Hce600PooledBlockPlanner.Frame(
            "rtk-test-task", "frame.jpg", sourceImage, "base", "shift",
            10, 20, 30, 0);
        var frameNamespace = Hce600PooledFrameNamespace.Create(new[] { frame });
        string frameKey = Hce600PooledBlockPlanner.FrameKey(frame);
        string colmapName = frameNamespace.Bindings.Single().ColmapImageName;
        var outlierControl = new Dictionary<string, Hce600PooledFrameNamespace.LocalControl>(
            StringComparer.OrdinalIgnoreCase)
        {
            [frameKey] = new Hce600PooledFrameNamespace.LocalControl(
                frameKey, 10, 20, 30, 0, 1)
        };
        var outlier = Hce600PooledSparseModelQa.BuildResidualReport(
            new[] { new Hce600ColmapCameraCenter(colmapName, 12, 20, 30) },
            frameNamespace, outlierControl);
        Require(outlier.ExclusionCandidates == 1 &&
            outlier.Rows.Single().Status == "REJECT",
            "A camera with a 2 m RTK residual must be reported as an exclusion candidate.");
        var noRtk = Hce600PooledSparseModelQa.BuildResidualReport(
            new[] { new Hce600ColmapCameraCenter(colmapName, 12, 20, 30) },
            frameNamespace,
            new Dictionary<string, Hce600PooledFrameNamespace.LocalControl>());
        Require(noRtk.WithoutRtk == 1 && !noRtk.Rows.Single().ExcludeCandidate &&
            noRtk.Rows.Single().Status == "NO_RTK_KEEP",
            "A camera without RTK control must remain in the OpenMVS model.");

        string reportRoot = Path.Combine(root, "pooled-rtk-residual-regression");
        string csv = Path.Combine(reportRoot, "rtk_camera_residuals.csv");
        string json = Path.Combine(reportRoot, "rtk_camera_residuals.json");
        string removeList = Path.Combine(reportRoot, "remove-images.txt");
        Hce600PooledSparseModelQa.WriteResidualReports(outlier, csv, json, removeList);
        Require(File.Exists(csv) && File.Exists(json) &&
            File.ReadAllLines(removeList).SequenceEqual(new[] { colmapName }),
            "RTK report writer must create CSV/JSON and list only >0.10 m REJECT cameras for image_deleter.");

        string sourceModel = Path.Combine(root, "pooled-rtk-source-model");
        Directory.CreateDirectory(sourceModel);
        foreach (string file in new[] { "cameras.bin", "images.bin", "points3D.bin" })
            File.WriteAllBytes(Path.Combine(sourceModel, file), new byte[] { 1, 2, 3, 4, 5 });
        string references = Path.Combine(root, "pooled-rtk-reference-images.txt");
        File.WriteAllText(references, "frame.jpg 10 20 30\n");
        var sourceSnapshots = Directory.GetFiles(sourceModel)
            .ToDictionary(path => path, File.ReadAllBytes);
        string sourceSignature = Hce600PooledSparseModelQa.ComputeAlignmentInputSignature(sourceModel, references);
        Require(sourceSignature.Length == 64 && sourceSnapshots.All(pair =>
                pair.Value.SequenceEqual(File.ReadAllBytes(pair.Key))),
            "RTK QA/signature calculation must read, not mutate, the source sparse model files.");

        string fullImages = Path.Combine(reportRoot, "full-images.txt");
        string fullPoints = Path.Combine(reportRoot, "full-points3D.txt");
        string filteredImages = Path.Combine(reportRoot, "filtered-images.txt");
        string filteredPoints = Path.Combine(reportRoot, "filtered-points3D.txt");
        var imageLines = new List<string>();
        for (int i = 1; i <= 6; i++)
        {
            imageLines.Add($"{i} 1 0 0 0 {-i} 0 0 1 image{i}.jpg");
            imageLines.Add(string.Empty); // COLMAP 2D observations row
        }
        File.WriteAllLines(fullImages, imageLines);
        File.WriteAllLines(fullPoints, Enumerable.Range(1, 6).Select(i =>
        {
            int imageA = i == 6 ? 1 : i;
            int imageB = i == 6 ? 6 : i + 1;
            return $"{i} 0 0 0 255 255 255 0 {imageA} 0 {imageB} 0";
        }));
        File.Copy(fullImages, filteredImages, overwrite: true);
        File.Copy(fullPoints, filteredPoints, overwrite: true);
        var intact = Hce600PooledSparseModelQa.EvaluateFilteredModel(
            fullImages, fullPoints, filteredImages, filteredPoints);
        Require(intact.IsValid && intact.FilteredCameraCount == 6 &&
            intact.LargestComponentShare == 1.0 && intact.CoverageRatio == 1.0,
            "An unchanged connected sparse model with valid tracks and full spatial coverage must pass integrity QA.");

        File.WriteAllLines(filteredImages, imageLines.Take(10));
        File.WriteAllLines(filteredPoints, Enumerable.Range(1, 4).Select(i =>
            $"{i} 0 0 0 255 255 255 0 {i} 0 {i + 1} 0"));
        var broken = Hce600PooledSparseModelQa.EvaluateFilteredModel(
            fullImages, fullPoints, filteredImages, filteredPoints);
        Require(!broken.IsValid && broken.FilteredCameraCount == 5 &&
            broken.Failures.Any(x => x.Contains("registered cameras", StringComparison.Ordinal)),
            "A filtered sparse model below the minimum camera count must be rejected before OpenMVS.");
    }

    private static void TestPooledResumePreflightPopulatesBlockListReadOnly(string root)
    {
        string outputRoot = Path.Combine(root, "pooled-preflight-list-regression");
        string blockKey = "task-A|height-0|yaw-0|cell-0-0";
        var block = new Hce600PooledBlockPlanner.Block(
            blockKey, "local-context", 0, 0, 0, 0,
            new[] { "task-A/frame-001.jpg", "task-A/frame-002.jpg" },
            new[] { "task-A/frame-003.jpg" }, false);
        var plan = new Hce600PooledBlockPlanner.Plan(
            new[] { block },
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["task-A/frame-001.jpg"] = blockKey,
                ["task-A/frame-002.jpg"] = blockKey
            },
            Array.Empty<string>());
        Hce600PooledManifestStore.SaveNew(outputRoot, plan);
        Hce600PooledManifestStore.UpdateBlockState(outputRoot, blockKey, "RUNNING", "fixture running");
        string workspace = Hce600BlockStitchEngine.ResolvePooledBlockWorkspacePath(
            outputRoot, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(blockKey)))[..16]);
        string alignedModel = Path.Combine(workspace, "sparse_aligned_full");
        Directory.CreateDirectory(alignedModel);
        File.WriteAllBytes(Path.Combine(alignedModel, "images.bin"), new byte[] { 1, 2, 3 });
        File.WriteAllBytes(Path.Combine(alignedModel, "cameras.bin"), new byte[] { 1, 2, 3 });
        File.WriteAllBytes(Path.Combine(alignedModel, "points3D.bin"), new byte[] { 1, 2, 3 });
        string manifestPath = Hce600PooledManifestStore.GetPath(outputRoot);
        byte[] manifestBefore = File.ReadAllBytes(manifestPath);

        var inspection = Hce600PooledResumeInspection.Inspect(outputRoot);
        Require(inspection.Queue.Blocks.Count == 1 &&
            inspection.Queue.Blocks[0].Key == blockKey &&
            inspection.Queue.Blocks[0].PrimaryFrameCount == 2 &&
            inspection.Queue.Blocks[0].ContextFrameCount == 1 &&
            inspection.Queue.Blocks[0].DisplayStatus == "[В работе]" &&
            inspection.ColmapReady == 1 &&
            inspection.Queue.Blocks[0].OutputSummary.Contains("sparse_aligned_full", StringComparison.Ordinal),
            "Pooled preflight must repopulate the block list with the saved stable key, Primary/Context counts and RUNNING status.");
        Require(manifestBefore.SequenceEqual(File.ReadAllBytes(manifestPath)),
            "Pooled preflight list inspection must be read-only and must not rewrite the saved manifest.");
    }

    private static void TestPooledSparseConnectivityGate(string root)
    {
        string folder = Path.Combine(root, "pooled-sparse-connectivity-regression");
        Directory.CreateDirectory(folder);
        string images = Path.Combine(folder, "images.txt");
        string points = Path.Combine(folder, "points3D.txt");
        string filteredImages = Path.Combine(folder, "filtered-images.txt");
        string filteredPoints = Path.Combine(folder, "filtered-points3D.txt");
        var imageLines = new List<string>();
        for (int i = 1; i <= 6; i++)
        {
            imageLines.Add($"{i} 1 0 0 0 {-i} 0 0 1 image{i}.jpg");
            imageLines.Add(string.Empty);
        }
        File.WriteAllLines(images, imageLines);
        File.WriteAllLines(points, Enumerable.Range(1, 6).Select(i =>
        {
            int a = i == 6 ? 1 : i <= 3 ? i : i;
            int b = i == 6 ? 6 : i <= 3 ? i + 1 : i == 4 ? 5 : 6;
            return $"{i} 0 0 0 255 255 255 0 {a} 0 {b} 0";
        }));
        File.Copy(images, filteredImages, overwrite: true);
        File.WriteAllLines(filteredPoints, new[]
        {
            "1 0 0 0 255 255 255 0 1 0 2 0",
            "2 0 0 0 255 255 255 0 2 0 3 0",
            "3 0 0 0 255 255 255 0 1 0 3 0",
            "4 0 0 0 255 255 255 0 4 0 5 0",
            "5 0 0 0 255 255 255 0 5 0 6 0",
            "6 0 0 0 255 255 255 0 4 0 6 0"
        });
        var result = Hce600PooledSparseModelQa.EvaluateFilteredModel(
            images, points, filteredImages, filteredPoints);
        Require(!result.IsValid && result.FilteredCameraCount == 6 &&
            result.LargestComponentShare == 0.5 &&
            result.Failures.Any(x => x.Contains("connectivity failed", StringComparison.Ordinal)),
            "A filtered sparse model split into two disconnected camera components must be rejected before OpenMVS.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
