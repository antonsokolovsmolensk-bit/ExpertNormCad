using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading;
using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;
using OpenCvSharp;
using Microsoft.Data.Sqlite;
using System.Windows.Media;
using System.Windows.Media.Imaging;

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static void TestHce600PowerProfilePolicy()
{
    Require(AppUpdaterEngine.ParseBuildNumberFromInformationalVersion("1.10.15+feature.836") == 836 &&
            AppUpdaterEngine.ParseBuildNumberFromInformationalVersion("1.10.15+build.2482") == 2482 &&
            AppUpdaterEngine.ParseBuildNumberFromInformationalVersion("1.10.15") == 0,
        "Updater must recognize feature and build suffixes so installed control build identity is not treated as zero.");

    var autoWorkstation = Hce600PowerProfilePolicy.Resolve("Auto", 16, 8, 12288);
    Require(autoWorkstation.Key == Hce600PowerProfilePolicy.WorkstationMaximum &&
            autoWorkstation.CpuLimitPercent == 90 && autoWorkstation.WorkerThreads == 14,
        "Auto must select the 90% workstation profile on 8-core/16-thread hardware with 12 GB dedicated NVIDIA VRAM.");

    var autoLaptop = Hce600PowerProfilePolicy.Resolve("Auto", 16, 8, 4096);
    Require(autoLaptop.Key == Hce600PowerProfilePolicy.LaptopSafe &&
            autoLaptop.CpuLimitPercent == 60 && autoLaptop.WorkerThreads == 8,
        "Auto must select the 60% laptop profile when dedicated GPU VRAM is below 6 GB.");

    var laptop = Hce600PowerProfilePolicy.Resolve("LaptopSafe", 16, 8, 12288);
    Require(laptop.CpuLimitPercent == 60 && laptop.WorkerThreads == 8 &&
            laptop.AllowedLogicalProcessors == 8 && laptop.Priority == "Normal",
        "Manual LaptopSafe must enforce 60%, at most eight worker threads, and Normal priority.");

    var workstation = Hce600PowerProfilePolicy.Resolve("WorkstationMaximum", 16, 8, 12288);
    Require(workstation.CpuLimitPercent == 90 && workstation.WorkerThreads == 14 &&
            workstation.AllowedLogicalProcessors == 16 && workstation.Priority == "Normal",
        "Manual WorkstationMaximum must enforce 90%, ProcessorCount-2 workers, and Normal priority.");
}

string root = Path.Combine(Path.GetTempPath(), "Hce600Regression_" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    Hce600GlobalGraphRegression.Run(root);
    TestPhotoFilter(root);
    TestPhotogrammetryWatchdogPolicy();
    TestHce600PowerProfilePolicy();
    TestGroundOpenMvsDensifyPolicy(root);
    TestSmartFrameFilter(root);
    TestGeoreference(root);
    TestColmapBinaryImageNameReader(root);
    TestLocalCoordinatesIndex(root);
    TestColmapPosePriors(root);
    TestCaptureProfileResolver(root);
    TestPooledBlockArchive(root);
    TestHce600CameraCalibration(root);
    TestHce600DenseCloudMerge(root);
    TestHce600DtmCandidate(root);
    TestHce600DtmWorkflow(root);
    TestHce600Orthophoto(root);
    TestHce600OrthophotoBinary(root);
    TestHce600PointCloudOrthophotoAndTab(root);
    TestHce600DsmSurface(root);
    TestHce600SurfaceRasterQa(root);
    TestHce600ConfirmedBreaklineQa(root);
    TestLegacyDxfPolylineVertex(root);
    TestHce600MeshTopologyQa(root);
    TestHce600OutputSourceGuard(root);
    TestHce600GroundPointDiscovery(root);
    TestHce600SparseBlockCoverage(root);
    TestHce600SparseModelOverlap(root);
    TestHce600MatcherDiagnostics(root);
    TestHce600MediaAuditAndOverlayMask(root);
    TestHce600PackedExifGpsParsing();
    TestHce600MediaFeatureExtractionArguments();
    TestHce600PooledFeatureExtractionArguments();
    TestHce600TaskLinkGraph();
    TestHce600TaskPairCandidateBuilder();
    TestHce600MediaGraphNamespaceAndCameras(root);
    TestHce600MediaGeometryProfile(root);
    TestHce600MapperArguments();
    TestGroundOpenMvsNestedUndistortedImages(root);
    TestGroundOpenMvsCpuArguments();
    TestHce600SelectedBlockRunnerArguments();
    TestHce600CloudDigitizing(root);
    TestHce600SelectedBlockArtifactArchive(root);
    TestHce600BlockFileMutation(root);
    TestHce600SparseModelSelection(root);
    TestPlyPointCloudReader(root);
    TestHce600GeoreferencedBlockCatalog(root);
    TestHce600GeoreferenceOnlyRecovery(root);
    TestHce600UnifiedSceneAssembler(root);
    TestHce600SelectedBlockBatchSkip(root);
    TestHce600StitchOutputRootResolution(root);
    TestHce600ResumeArtifactRecovery(root);
    TestHce600ResumeQueueStore(root);
    TestHce600SpatialSequenceMatcher(root);
    TestHce600PooledPlanner(root);
    TestHce600PooledOverviewLayer(root);
    TestHce600RtkResidualPolicy(root);
    TestHce600CentimetreConnectedFilteredAcceptance(root);
    TestHce600ReadyPlyCatalog(root);
    TestHce600SaveCameraZonedProductsDirectCSharpSim3(root);
    TestHce600PooledFrameNamespace(root);
    TestHce600PooledGeoreferenceEndToEnd(root);
    TestHce600RansacSim3(root);
    TestHce600PooledInputPlyResolverAndSim3(root);
    TestHce600ColmapBinarySim3(root);
    TestHce600ColmapBinaryFilter(root);
    TestHce600PooledZoneSplitter(root);
    TestHce600PooledFrameIntake(root);
    TestHce600Pooled26TaskIntake(root);
    TestHce600PooledResumeInspection(root);
    TestHce600PooledRunLocator(root);
    TestHce600PooledBlockDatabaseCleanup(root);
    TestHce600PooledExecutionLegacyGuard(root);
    TestHce600BlockDiagnosticsArtifactWhitelist();
    TestHce600StereoIntersection(root);
    TestSpatialPointAccuracy();
    Console.WriteLine("HCE600 photo filter, EN georeference and stereo regression: PASS");
}
finally
{
    try { Directory.Delete(root, true); } catch { }
}




static void TestHce600BlockFileMutation(string root)
{
    string workspace = Path.Combine(root, "pooled-readonly-workspace");
    string nested = Path.Combine(workspace, "logs", "colmap");
    Directory.CreateDirectory(nested);
    string log = Path.Combine(nested, "mapper.log");
    File.WriteAllText(log, "read-only diagnostic", new UTF8Encoding(false));
    File.SetAttributes(log, FileAttributes.ReadOnly);
    File.SetAttributes(Path.Combine(workspace, "logs"), FileAttributes.ReadOnly);

    Hce600BlockFileMutation.ExecuteWithAttributeResetRetry(
        () => Directory.Delete(workspace, recursive: true), workspace);
    Require(!Directory.Exists(workspace),
        "Pooled block cleanup must clear read-only attributes recursively before deleting the workspace.");

    string retryRoot = Path.Combine(root, "pooled-transient-lock");
    Directory.CreateDirectory(retryRoot);
    File.WriteAllText(Path.Combine(retryRoot, "state.txt"), "state", new UTF8Encoding(false));
    int attempts = 0;
    Hce600BlockFileMutation.ExecuteWithAttributeResetRetry(() =>
    {
        attempts++;
        if (attempts == 1) throw new IOException("Simulated transient Defender/indexer lock.");
    }, new[] { retryRoot }, maxAttempts: 3, retryDelayMilliseconds: 0);
    Require(attempts == 2,
        "Pooled block mutation must retry transient IO/access failures after resetting file attributes.");

    Hce600BlockFileMutation.ExecuteWithAttributeResetRetry(
        () => Directory.Delete(retryRoot, recursive: true), retryRoot);
}

static void TestHce600SelectedBlockArtifactArchive(string root)
{
    string output = Path.Combine(root, "force-rebuild-archive");
    string workspace = Path.Combine(output, "_SELECTED_BLOCK_RUNS", "block_0007");
    Directory.CreateDirectory(Path.Combine(workspace, "openmvs"));
    Directory.CreateDirectory(Path.Combine(workspace, "mesh"));
    File.WriteAllText(Path.Combine(workspace, "openmvs", "scene_dense.ply"),
        "old dense artifact", new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(workspace, "mesh", "scene_mesh.ply"),
        "old mesh artifact", new UTF8Encoding(false));
    string archive = Hce600SelectedBlockArtifactArchive.CreateAndVerify(output, "task/block_0007", workspace);
    string manifest = Path.Combine(archive, "manifest.sha256.json");
    Require(File.Exists(manifest), "Force-rebuild archive must write a versioned SHA-256 manifest.");
    Hce600SelectedBlockArtifactArchive.Verify(archive, manifest);
    Require(File.Exists(Path.Combine(workspace, "openmvs", "scene_dense.ply")),
        "Creating a verified archive must not modify or delete source dense artifacts.");
    string externalOutput = Path.Combine(root, "force-rebuild-external-output");
    string externalWorkspace = Path.Combine(externalOutput, "_SELECTED_BLOCK_RUNS", "block_0007");
    Directory.CreateDirectory(Path.Combine(externalWorkspace, "openmvs"));
    File.WriteAllText(Path.Combine(externalWorkspace, "openmvs", "scene_dense.ply"),
        "old dense artifact external", new UTF8Encoding(false));
    string externalBackupRoot = Path.Combine(root, "external-force-backups");
    string externalArchive = Hce600SelectedBlockArtifactArchive.CreateAndVerify(
        externalOutput, "task/block_0007", externalWorkspace, externalBackupRoot);
    Hce600SelectedBlockArtifactArchive.Verify(externalArchive,
        Path.Combine(externalArchive, "manifest.sha256.json"));
    Require(Directory.Exists(externalBackupRoot) &&
            File.Exists(Path.Combine(externalWorkspace, "openmvs", "scene_dense.ply")) &&
            !Directory.Exists(Path.Combine(externalOutput, "_SELECTED_BLOCK_BACKUPS")),
        "Force-rebuild must support an external verified archive root without writing into the protected legacy output root.");
    string archivedDense = Path.Combine(archive, "openmvs", "scene_dense.ply");
    File.AppendAllText(archivedDense, "tamper");
    bool mismatchRejected = false;
    try { Hce600SelectedBlockArtifactArchive.Verify(archive, manifest); }
    catch (InvalidDataException) { mismatchRejected = true; }
    Require(mismatchRejected, "Force-rebuild archive verification must reject SHA-256 mismatches.");
}


static void TestHce600CloudDigitizing(string root)
{
    var a = new Hce600CloudDigitizing.Point3(100, 200, 10);
    var b = new Hce600CloudDigitizing.Point3(103, 204, 22);
    var ruler = Hce600CloudDigitizing.Measure(a, b);
    Require(Math.Abs(ruler.HorizontalDistance - 5) < 1e-9 &&
            Math.Abs(ruler.DeltaH - 12) < 1e-9 &&
            Math.Abs(ruler.Distance3D - 13) < 1e-9 &&
            Math.Abs(ruler.SlopePerMille!.Value - 2400) < 1e-8,
        "3D ruler must return 3D distance, horizontal distance, height delta and slope per mille.");
    var vertical = Hce600CloudDigitizing.Measure(a, new Hce600CloudDigitizing.Point3(100, 200, 15));
    Require(vertical.HorizontalDistance == 0 && vertical.SlopePerMille == null,
        "Vertical-only ruler must report undefined slope instead of dividing by zero.");
    var snapped = Hce600CloudDigitizing.SnapNearest(
        new Hce600CloudDigitizing.Point3(100.01, 200, 10),
        new[] { a, b }, 0.1);
    Require(snapped == a, "3D snapping must select the nearest finite cloud vertex.");
    string picketsOnly = Path.Combine(root, "digitized-pickets-only.dxf");
    Hce600CloudDigitizing.ExportDxf(picketsOnly, Array.Empty<Hce600CloudDigitizing.Point3>(), new[] { a });
    string picketsText = File.ReadAllText(picketsOnly);
    Require(picketsText.Contains("POINT", StringComparison.Ordinal) &&
            !picketsText.Contains("POLYLINE", StringComparison.Ordinal),
        "Standalone 3D pickets must be exportable without forcing an empty polyline.");
    string dxf = Path.Combine(root, "digitized-3d.dxf");
    Hce600CloudDigitizing.ExportDxf(dxf, new[] { a, b }, new[] { a });
    string text = File.ReadAllText(dxf);
    Require(text.Contains("POLYLINE", StringComparison.Ordinal) &&
            text.Contains("VERTEX", StringComparison.Ordinal) &&
            text.Contains("HCE600_3D_POLYLINE", StringComparison.Ordinal) &&
            text.Contains("HCE600_3D_PICKETS", StringComparison.Ordinal),
        "3D DXF export must preserve a 3D POLYLINE and separate POINT picket layer.");
}

static void TestHce600PooledPlanner(string root)
{
    string dir=Path.Combine(root,"pooled-fixtures");Directory.CreateDirectory(dir);
    var frames=new List<Hce600PooledBlockPlanner.Frame>();
    for(int i=0;i<980;i++)
    {
        string task=i<490?"Задача07":"Задача08";
        string full=Path.Combine(dir,task+"_"+i.ToString("D4",CultureInfo.InvariantCulture)+".jpg");
        File.WriteAllBytes(full,new byte[]{1,2,3});
        frames.Add(new Hce600PooledBlockPlanner.Frame(task,"frames/"+(i%490).ToString("D4",CultureInfo.InvariantCulture)+"/0001.jpg",full,"BASE-A","SHIFT-A",1000+(i%490)*.05,2000+(i%490)*.03,10,5));
    }
    var plan=Hce600PooledBlockPlanner.Build(frames);
    // Smooth turns and a gradual stair-step descent must remain one trajectory.
    var trajectoryFrames=new List<Hce600PooledBlockPlanner.Frame>();
    for(int i=0;i<500;i++)
    {
        string full=Path.Combine(dir,"trajectory_"+i.ToString("D4",CultureInfo.InvariantCulture)+".jpg");
        File.WriteAllBytes(full,new byte[]{(byte)(i%251)});
        trajectoryFrames.Add(new Hce600PooledBlockPlanner.Frame("Trajectory","frames/"+i.ToString("D4",CultureInfo.InvariantCulture)+".jpg",
            full,"BASE-T","SHIFT-T",3000+i*.10,4000+i*.05,10+i*.02,(i*.55)%360));
    }
    // A second pass at the same plan position, more than 3 m higher, is a distinct level.
    for(int i=0;i<40;i++)
    {
        string full=Path.Combine(dir,"trajectory_upper_"+i.ToString("D4",CultureInfo.InvariantCulture)+".jpg");
        File.WriteAllBytes(full,new byte[]{(byte)(i%251)});
        trajectoryFrames.Add(new Hce600PooledBlockPlanner.Frame("Trajectory","upper/"+i.ToString("D4",CultureInfo.InvariantCulture)+".jpg",
            full,"BASE-T","SHIFT-T",3000+i*.10,4000+i*.05,25+i*.01,(i*.55)%360));
    }
    var trajectoryPlan=Hce600PooledBlockPlanner.Build(trajectoryFrames);
    var trajectoryBlocks=trajectoryPlan.Blocks.Where(b=>!b.IsBridge).ToArray();
    string trajectoryDebug = $"owners={trajectoryPlan.PrimaryOwners.Count}; primarySum={trajectoryBlocks.Sum(x=>x.Primary.Count)}; blocks={string.Join(",", trajectoryBlocks.Select(x => x.Primary.Count + "+" + x.Context.Count))}; bridges={trajectoryPlan.Blocks.Count(x => x.IsBridge)}";
    Require(trajectoryPlan.PrimaryOwners.Count==540 && trajectoryBlocks.Length>=1 &&
            trajectoryBlocks.Sum(x=>x.Primary.Count)==540 && trajectoryBlocks.All(x=>x.Primary.Count>=80) &&
            trajectoryBlocks.All(x=>x.Primary.Count+x.Context.Count<=550),
        "A 40-frame vertical transition must be absorbed before ordinary windowing; no small primary tail may remain. " + trajectoryDebug);
    Require(!trajectoryPlan.Blocks.Any(b=>b.IsBridge),
        "A transition segment below 80 frames must not create a standalone BRIDGE reconstruction.");

    Require(plan.PrimaryOwners.Count==980,"Every located source frame must have exactly one primary owner.");
    Require(plan.PrimaryOwners.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count()==980,"Namespaced keys must distinguish duplicate basenames.");
    Require(plan.Blocks.Where(b=>!b.IsBridge).All(b=>b.Primary.Count+b.Context.Count<=550),"Pooled block including context must not exceed the 550-frame expanded cap.");
    Require(plan.Blocks.Where(b=>!b.IsBridge&&!b.Key.EndsWith("block_0001",StringComparison.Ordinal)&&b.Primary.Count+b.Context.Count>=450).All(b=>b.Context.Count/(double)(b.Primary.Count+b.Context.Count)>=.20&&b.Context.Count/(double)(b.Primary.Count+b.Context.Count)<=.30),"Full pooled windows must keep context overlap between 20 and 30 percent.");
    Require(plan.Blocks.Where(b=>!b.IsBridge).SelectMany(b=>b.Primary).GroupBy(x=>x,StringComparer.OrdinalIgnoreCase).All(g=>g.Count()==1),"Primary ownership must be unique.");
    Require(Hce600PooledBlockPlanner.FrameKey(frames[0])!=Hce600PooledBlockPlanner.FrameKey(frames[490]),"Same basename from different tasks must have distinct keys.");
    bool rootedRejected = false;
    try { Hce600PooledBlockPlanner.FrameKey(frames[0] with { RelativePath = "/outside/frame.jpg" }); }
    catch (InvalidDataException) { rootedRejected = true; }
    Require(rootedRejected, "Pooled frame identity must reject rooted paths instead of trimming their root.");
    bool driveRootedRejected = false;
    try { Hce600PooledBlockPlanner.FrameKey(frames[0] with { RelativePath = "C:/outside/frame.jpg" }); }
    catch (InvalidDataException) { driveRootedRejected = true; }
    Require(driveRootedRejected, "Pooled frame identity must reject Windows drive-rooted paths on every host OS.");
    bool traversalRejected = false;
    try { Hce600PooledBlockPlanner.FrameKey(frames[0] with { RelativePath = "frames/../../outside.jpg" }); }
    catch (InvalidDataException) { traversalRejected = true; }
    Require(traversalRejected, "Pooled frame identity must reject parent-directory traversal.");
    var calibrationSplit = Hce600PooledBlockPlanner.Build(new[]
    {
        frames[0] with { CalibrationFingerprint = "CAMERA-A" },
        frames[490] with { CalibrationFingerprint = "CAMERA-B" }
    });
    Require(calibrationSplit.Blocks.Count == 2 &&
        calibrationSplit.Blocks.Select(x => x.CoordinateContext).Distinct(StringComparer.Ordinal).Count() == 2,
        "Pooled planning must not mix frames with incompatible camera calibration fingerprints.");
    string output=Path.Combine(root,"pooled-manifest-guard");Directory.CreateDirectory(Path.Combine(output,"_PROCESS_QUEUE"));
    string legacy=Hce600ResumeQueueStore.GetDefaultPath(output);File.WriteAllText(legacy,"{}");
    bool blocked=false;try{Hce600PooledManifestStore.ValidateNewPlanAllowed(legacy,Hce600PooledManifestStore.GetPath(output));}catch(InvalidOperationException){blocked=true;}
    Require(blocked,"Existing legacy queue-state.json must block pooled replanning.");
    File.Delete(legacy);Hce600PooledManifestStore.SaveNew(output,plan,frames);
    Require(File.Exists(Hce600PooledManifestStore.GetPath(output)),"New pooled project must persist separate v2 manifest.");
    var snapshot = Hce600PooledManifestStore.Load(output);
    Require(snapshot.Blocks.Count == plan.Blocks.Count &&
        snapshot.States.Values.All(x => x.Status == "PENDING" && x.Fingerprint.Length == 64),
        "Pooled manifest must persist every block with a deterministic fingerprint and initial state.");
    var frameMap = frames.ToDictionary(Hce600PooledBlockPlanner.FrameKey, StringComparer.OrdinalIgnoreCase);
    Require(snapshot.States[plan.Blocks[0].Key].Fingerprint ==
        Hce600PooledManifestStore.ComputeBlockFingerprint(plan.Blocks[0], frameMap),
        "Pooled manifest fingerprint must include exact source image bytes and local coordinate context.");
    string changedFrameKey = plan.Blocks[0].Primary.First();
    File.WriteAllBytes(frameMap[changedFrameKey].FullPath, File.ReadAllBytes(frameMap[changedFrameKey].FullPath).Concat(new byte[] { 9 }).ToArray());
    Require(snapshot.States[plan.Blocks[0].Key].Fingerprint !=
        Hce600PooledManifestStore.ComputeBlockFingerprint(plan.Blocks[0], frameMap),
        "A changed source image must invalidate the pooled block resume fingerprint.");
    string firstPooledKey = plan.Blocks[0].Key;
    var updated = Hce600PooledManifestStore.UpdateBlockState(output, firstPooledKey, "RUNNING");
    Require(updated.States[firstPooledKey].Status == "RUNNING",
        "Pooled block resume state must update atomically without changing the block definition.");
    string previousPlanBackup = Hce600PooledManifestStore.ReplanExplicitly(output, plan, frames);
    Require(File.Exists(previousPlanBackup) && File.Exists(previousPlanBackup + ".sha256"),
        "Explicit Replan must preserve the previous pooled manifest with a SHA-256 sidecar.");
    var replanned = Hce600PooledManifestStore.Load(output);
    Require(replanned.Blocks.Count == plan.Blocks.Count &&
            replanned.States.Values.All(x => x.Status == "PENDING") &&
            replanned.States.Values.All(x => x.Fingerprint.Length == 64),
        "Explicit Replan must replace the plan atomically and initialize new block fingerprints.");
    string protectedLegacyQueue = Hce600ResumeQueueStore.GetDefaultPath(output);
    Require(!File.Exists(protectedLegacyQueue),
        "Explicit Replan must not create or rewrite the protected legacy queue-state.json.");
    string bridgeDir = Path.Combine(root, "pooled-bridge-fixtures");
    Directory.CreateDirectory(bridgeDir);
    var bridgeFrames = new List<Hce600PooledBlockPlanner.Frame>();
    for (int layer = 0; layer < 2; layer++)
    for (int i = 0; i < 8; i++)
    {
        string task = "BridgeTask" + layer.ToString(CultureInfo.InvariantCulture);
        string full = Path.Combine(bridgeDir, task + "_" + i.ToString("D2", CultureInfo.InvariantCulture) + ".jpg");
        File.WriteAllBytes(full, new byte[] { 1, 2, 3 });
        bridgeFrames.Add(new Hce600PooledBlockPlanner.Frame(task, "frames/" + i.ToString("D2", CultureInfo.InvariantCulture) + ".jpg",
            full, "BASE-BRIDGE", "SHIFT-BRIDGE", 1000 + i * 0.2, 2000 + i * 0.2,
            layer == 0 ? 0.0 : 3.1, 5));
    }
    var bridgePlan = Hce600PooledBlockPlanner.Build(bridgeFrames);
    var bridgeBlocks = bridgePlan.Blocks.Where(b => b.IsBridge).ToArray();
    Require(bridgeBlocks.Length == 0 && bridgePlan.Blocks.Count == 1 &&
        bridgePlan.Blocks[0].Primary.Count == 16 &&
        bridgePlan.PrimaryOwners.Count == 16,
        "A tiny vertical transition must merge into its adjacent main block rather than create a small BRIDGE reconstruction.");
    Require(bridgePlan.Blocks.All(Hce600PooledBlockPlanner.ContributesSurfaceProducts),
        "Merged transition frames must have one primary owner and contribute to only their main block surface.");

    var largeBridgeFrames = new List<Hce600PooledBlockPlanner.Frame>();
    for (int layer = 0; layer < 2; layer++)
    for (int i = 0; i < (layer == 0 ? 500 : 100); i++)
    {
        string task = "LargeBridgeTask" + layer.ToString(CultureInfo.InvariantCulture);
        string full = Path.Combine(bridgeDir, task + "_" + i.ToString("D3", CultureInfo.InvariantCulture) + ".jpg");
        File.WriteAllBytes(full, new byte[] { 4, 5, 6 });
        largeBridgeFrames.Add(new Hce600PooledBlockPlanner.Frame(task, "large/" + i.ToString("D3", CultureInfo.InvariantCulture) + ".jpg",
            full, "BASE-LARGE-BRIDGE", "SHIFT-LARGE-BRIDGE", 3000 + i * 0.2, 4000 + i * 0.2,
            layer == 0 ? 0.0 : 3.1, 5));
    }
    var largeBridgePlan = Hce600PooledBlockPlanner.Build(largeBridgeFrames);
    Require(largeBridgePlan.Blocks.Any(b => b.IsBridge && b.Primary.Count == 0 && b.Context.Count >= 80) &&
        largeBridgePlan.Blocks.Where(b => b.IsBridge).All(b => !Hce600PooledBlockPlanner.ContributesSurfaceProducts(b)),
        "A substantial vertical overlap remains a context-only bridge and never owns DSM/DTM samples.");

}


static void TestHce600PooledOverviewLayer(string root)
{
    Require(Hce600PooledOverviewLayer.IsEngineeringEligible(6, 0.05, 0.099),
        "A six-control block within the vertical engineering tolerance should be eligible.");
    Require(!Hce600PooledOverviewLayer.IsEngineeringEligible(5, 0.01, 0.01) &&
            !Hce600PooledOverviewLayer.IsEngineeringEligible(8, 0.05, 0.101) &&
            !Hce600PooledOverviewLayer.IsEngineeringEligible(8, 0.101, 0.05) &&
            !Hce600PooledOverviewLayer.IsEngineeringEligible(8, double.NaN, 0.01),
        "Insufficient controls, excessive vertical RMS or invalid metrics must be excluded from engineering DTM.");
    string source = Path.Combine(root, "overview-source.ply");
    File.WriteAllText(source, "ply\nformat ascii 1.0\nelement vertex 1\nproperty float x\nproperty float y\nproperty float z\nend_header\n1 2 3\n");
    string saved = Hce600PooledOverviewLayer.Save(Path.Combine(root, "pooled-results"), source, 7,
        "POOL/TEST/block_0007", "Synthetic weak block", "COLMAP_LOCAL_UNREGISTERED", 2, double.NaN, double.NaN);
    Require(File.Exists(saved) && File.Exists(Path.ChangeExtension(saved, ".json")),
        "Uncertain dense cloud must be physically saved with sidecar metadata in OVERVIEW.");
    string compatibleRoot = Path.Combine(root, "pooled-compatible-overview");
    string compatibleSource = Path.Combine(root, "overview-compatible-source.ply");
    File.WriteAllText(compatibleSource, "ply\nformat ascii 1.0\nelement vertex 1\nproperty float x\nproperty float y\nproperty float z\nend_header\n4 5 6\n");
    Hce600PooledOverviewLayer.Save(compatibleRoot, compatibleSource, 1, "POOL/TEST/compatible_1",
        "Weak but georeferenced block", "LOCAL_ENH_APPROXIMATE_NOT_FOR_ENGINEERING", 6, 0.8, 0.12);
    Hce600PooledOverviewLayer.Save(compatibleRoot, compatibleSource, 2, "POOL/TEST/compatible_2",
        "Weak but georeferenced block", "LOCAL_ENH_APPROXIMATE_NOT_FOR_ENGINEERING", 6, 0.7, 0.11);
    string combinedOverview = Path.Combine(compatibleRoot, "OVERVIEW", "HCE600_OVERVIEW_BACKGROUND.ply");
    Require(File.Exists(combinedOverview) && File.ReadAllText(combinedOverview).Contains("element vertex 2") &&
            File.Exists(Path.ChangeExtension(combinedOverview, ".json")),
        "Compatible georeferenced OVERVIEW blocks must produce a combined background PLY.");
    string unregisteredRoot = Path.Combine(root, "pooled-unregistered-overview");
    Hce600PooledOverviewLayer.Save(unregisteredRoot, source, 1, "POOL/TEST/local_1",
        "Unregistered block", "COLMAP_LOCAL_UNREGISTERED", 0, double.NaN, double.NaN);
    Require(!File.Exists(Path.Combine(unregisteredRoot, "OVERVIEW", "HCE600_OVERVIEW_BACKGROUND.ply")),
        "COLMAP-local unregistered blocks must never be merged into a combined coordinate background.");
    using var metadataDocument = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(saved, ".json")));
    JsonElement metadata = metadataDocument.RootElement;
    Require(metadata.GetProperty("layerName").GetString() == Hce600PooledOverviewLayer.LayerName &&
            metadata.GetProperty("displayLabel").GetString() == "Только для обзорности" &&
            saved.Contains("OVERVIEW_ONLY_ТОЛЬКО_ДЛЯ_ОБЗОРНОСТИ", StringComparison.Ordinal) &&
            !metadata.GetProperty("engineeringDtmEligible").GetBoolean() &&
            metadata.GetProperty("coordinateStatus").GetString() == "COLMAP_LOCAL_UNREGISTERED",
        "Overview metadata must explicitly prohibit engineering DTM use and disclose local coordinate status.");
    string anchorCandidate = Hce600PooledAnchorCandidateLayer.Save(
        Path.Combine(root, "pooled-results"), source, 8, "POOL/TEST/anchor_0008",
        registeredCameras: 120, availableRtkControls: 3,
        meanReprojectionErrorPixels: 0.72,
        reason: "Sparse geometry is coherent but requires benchmark/anchor placement.");
    string anchorMetadataPath = Path.ChangeExtension(anchorCandidate, ".json");
    using (var anchorDocument = JsonDocument.Parse(File.ReadAllText(anchorMetadataPath)))
    {
        JsonElement anchor = anchorDocument.RootElement;
        Require(File.Exists(anchorCandidate) &&
                anchor.GetProperty("layerName").GetString() == "ANCHOR_CANDIDATE" &&
                anchor.GetProperty("displayLabel").GetString() == "Требует посадки на опорные точки / реперы" &&
                anchor.GetProperty("requiresSurveyAnchors").GetBoolean() &&
                !anchor.GetProperty("engineeringDtmEligible").GetBoolean() &&
                anchor.GetProperty("meanReprojectionErrorPixels").GetDouble() < 1.0,
            "Anchor-candidate product must be physically saved, explicitly labelled and excluded from engineering DTM.");
    }
    bool badAnchorRejected = false;
    try
    {
        Hce600PooledAnchorCandidateLayer.Save(Path.Combine(root, "pooled-results"), source, 9,
            "POOL/TEST/bad_anchor", 100, 4, 1.2, "Bad internal geometry.");
    }
    catch (ArgumentOutOfRangeException) { badAnchorRejected = true; }
    Require(badAnchorRejected, "Anchor candidates must require mean reprojection error strictly below 1 pixel.");

    string dxf = Hce600PooledOverviewExporter.ExportDxf(saved, Path.Combine(root, "overview-export.dxf"),
        "POOL/TEST/block_0007", "COLMAP_LOCAL_UNREGISTERED");
    Require(File.Exists(dxf) && File.ReadAllText(dxf).Contains(Hce600PooledOverviewExporter.LayerName) &&
            File.Exists(dxf + ".json"),
        "DXF export must create a dedicated subdued overview layer and a non-DTM metadata sidecar.");
    var mif = Hce600PooledOverviewExporter.ExportMapInfo(saved, Path.Combine(root, "overview-export.mif"),
        "POOL/TEST/block_0007", "COLMAP_LOCAL_UNREGISTERED");
    Require(File.Exists(mif.MifPath) && File.Exists(mif.MidPath) &&
            File.ReadAllText(mif.MifPath, Encoding.GetEncoding(1251)).Contains("Point 1 2") &&
            File.ReadAllText(mif.MidPath, Encoding.GetEncoding(1251)).Contains("\"NO\"") &&
            File.Exists(mif.MifPath + ".json"),
        "MapInfo export must preserve point XYZ/attributes in a separate OVERVIEW table marked DTM_ELIGIBLE=NO.");
}


static void TestHce600RtkResidualPolicy(string root)
{
    Require(Hce600PooledSparseModelQa.ClassifyResidual(0.05, 0.08) == "PASS",
        "RTK PASS boundary must include 5 cm plan and 8 cm height.");
    Require(Hce600PooledSparseModelQa.ClassifyResidual(0.075, 0.09) == "WARN_KEEP" &&
            Hce600PooledSparseModelQa.ClassifyResidual(0.10, 0.10) == "WARN_KEEP",
        "RTK 5–10 cm plan and 8–10 cm height residuals must remain as WARN.");
    Require(Hce600PooledSparseModelQa.ClassifyResidual(0.100001, 0.02) == "REJECT" &&
            Hce600PooledSparseModelQa.ClassifyResidual(0.02, 0.100001) == "REJECT",
        "Any plan or height residual above 10 cm must be rejected.");

    string task = Path.Combine(root, "rtk-policy-task");
    Directory.CreateDirectory(task);
    var frames = new List<Hce600PooledBlockPlanner.Frame>();
    for (int i = 0; i < 5; i++)
    {
        string image = Path.Combine(task, $"rtk_{i:D2}.jpg");
        File.WriteAllBytes(image, new byte[] { (byte)(i + 1), 2, 3 });
        frames.Add(new Hce600PooledBlockPlanner.Frame("RTKPolicy", $"rtk_{i:D2}.jpg",
            image, "BASE", "SHIFT", 100, 200, 10, i * 2.0, "CALIBRATION-RTK"));
    }
    var frameNamespace = Hce600PooledFrameNamespace.Create(frames);
    var controls = new Dictionary<string, Hce600PooledFrameNamespace.LocalControl>(StringComparer.OrdinalIgnoreCase);
    foreach (var binding in frameNamespace.Bindings.Take(4))
        controls[binding.FrameKey] = new Hce600PooledFrameNamespace.LocalControl(
            binding.FrameKey, 100, 200, 10, 0, 1);

    var residuals = new[]
    {
        new Hce600ColmapCameraCenter(frameNamespace.Bindings[0].ColmapImageName, 100.03, 200.04, 10.079999),
        new Hce600ColmapCameraCenter(frameNamespace.Bindings[1].ColmapImageName, 100.045, 200.060, 10.09),
        new Hce600ColmapCameraCenter(frameNamespace.Bindings[2].ColmapImageName, 100.1001, 200, 10.02),
        new Hce600ColmapCameraCenter(frameNamespace.Bindings[3].ColmapImageName, 100.02, 200, 10.1001),
        new Hce600ColmapCameraCenter(frameNamespace.Bindings[4].ColmapImageName, 100, 200, 10)
    };
    var report = Hce600PooledSparseModelQa.BuildResidualReport(residuals, frameNamespace, controls);
    Require(report.Accepted == 1 && report.WarningKept == 1 &&
            report.ExclusionCandidates == 2 && report.WithoutRtk == 1,
        "RTK report must separately count PASS, WARN, REJECT and cameras without RTK.");
    Require(report.Rows[0].Status == "PASS" &&
            report.Rows[1].Status == "WARN_KEEP" &&
            report.Rows[2].Status == "REJECT" &&
            report.Rows[3].Status == "REJECT" &&
            report.Rows[4].Status == "NO_RTK_KEEP",
        "RTK report must classify plan and height residuals independently and keep missing controls.");
    Require(Math.Abs(report.Rows[1].PlanResidualMeters!.Value - 0.075) < 1e-9 &&
            Math.Abs(report.Rows[1].HeightResidualMeters!.Value - 0.09) < 1e-9,
        "RTK report must preserve separate planimetric and height residual values.");

    string[] primaryKeys = frameNamespace.Bindings.Take(4).Select(x => x.FrameKey).ToArray();
    Require(Hce600PooledSparseModelQa.ShouldRebuildDenseForRejectedCoreCameras(report, primaryKeys),
        "Two REJECT cameras in a four-camera primary core must trigger filtered dense rebuild.");
    var oneReject = report with
    {
        Rows = report.Rows.Select((row, index) => index == 3
            ? row with { Status = "WARN_KEEP", ExcludeCandidate = false }
            : row).ToArray(),
        ExclusionCandidates = 1,
        WarningKept = 2
    };
    Require(!Hce600PooledSparseModelQa.ShouldRebuildDenseForRejectedCoreCameras(oneReject, primaryKeys),
        "A single isolated REJECT in the primary core must remain flagged without forcing a complete OpenMVS rebuild.");

    string csv = Path.Combine(root, "rtk-policy.csv");
    string json = Path.Combine(root, "rtk-policy.json");
    string excluded = Path.Combine(root, "rtk-policy-image-deleter.txt");
    Hce600PooledSparseModelQa.WriteResidualReports(report, csv, json, excluded);
    string csvText = File.ReadAllText(csv);
    string excludedText = File.ReadAllText(excluded);
    using var jsonDocument = JsonDocument.Parse(File.ReadAllText(json));
    Require(csvText.Contains("Residual_Plan_m") && csvText.Contains("Residual_Height_m") &&
            csvText.Contains("WARN_KEEP") && csvText.Contains("REJECT") &&
            excludedText.Contains(frameNamespace.Bindings[2].ColmapImageName) &&
            excludedText.Contains(frameNamespace.Bindings[3].ColmapImageName) &&
            !excludedText.Contains(frameNamespace.Bindings[1].ColmapImageName) &&
            !excludedText.Contains(frameNamespace.Bindings[4].ColmapImageName),
        "CSV/JSON and image_deleter list must expose WARN, reject only >10 cm, and preserve cameras without RTK.");
    Require(jsonDocument.RootElement.GetProperty("thresholdsMeters").GetProperty("planPassAtOrBelow").GetDouble() == 0.05 &&
            jsonDocument.RootElement.GetProperty("thresholdsMeters").GetProperty("heightPassAtOrBelow").GetDouble() == 0.08,
        "RTK JSON report must declare the centimetre-level PASS thresholds.");
}

static void TestHce600PooledFrameNamespace(string root)
{
    string taskA = Path.Combine(root, "pooled-ns-task-a");
    string taskB = Path.Combine(root, "pooled-ns-task-b");
    Directory.CreateDirectory(taskA);
    Directory.CreateDirectory(taskB);
    string imageA = Path.Combine(taskA, "same.jpg");
    string imageB = Path.Combine(taskB, "same.jpg");
    File.WriteAllBytes(imageA, new byte[] { 1, 2, 3 });
    File.WriteAllBytes(imageB, new byte[] { 4, 5, 6 });
    File.WriteAllText(Path.Combine(taskA, "posFile_NE.txt"),
        "ImgName,Northing,Easting,Elevation,Yaw\nsame.jpg,200,100,10,5\n");
    File.WriteAllText(Path.Combine(taskB, "posFile_NE.txt"),
        "ImgName,Northing,Easting,Elevation,Yaw\nsame.jpg,900,800,20,15\n");

    var frames = new[]
    {
        new Hce600PooledBlockPlanner.Frame("TaskA", "same.jpg", imageA, "BASE", "SHIFT", 100, 200, 10, 5),
        new Hce600PooledBlockPlanner.Frame("TaskB", "same.jpg", imageB, "BASE", "SHIFT", 800, 900, 20, 15)
    };
    var map = Hce600PooledFrameNamespace.Create(frames);
    Require(map.Bindings.Count == 2, "Namespace map must retain both source frames.");
    Require(map.Bindings.Select(x => x.ColmapImageName).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 2,
        "Duplicate basenames from different ImageTask directories must receive distinct COLMAP image names.");
    Require(map.TryResolveColmapName(map.Bindings.Single(x => x.TaskName == "TaskA").ColmapImageName, out var resolvedA) &&
        resolvedA.SourcePath == imageA, "COLMAP image name must resolve to its exact source ImageTask path.");
    string staging = Path.Combine(root, "pooled-ns-stage");
    map.Materialize(staging);
    Require(map.Bindings.All(x => File.Exists(Path.Combine(staging, x.ColmapImageName.Replace('/', Path.DirectorySeparatorChar)))),
        "Every namespaced source frame must be materialized in COLMAP staging.");
    var orderedStaged = map.GetStagedImagePaths(staging);
    Require(orderedStaged.Count == 2 && orderedStaged.All(File.Exists) &&
        Path.GetFileName(orderedStaged[0]).StartsWith("000000_", StringComparison.Ordinal) &&
        Path.GetFileName(orderedStaged[1]).StartsWith("000001_", StringComparison.Ordinal),
        "The pooled map must expose staged paths in original source order, not a secondary filename sort.");
    string manifest = Path.Combine(root, "pooled-ns-map.json");
    map.WriteManifest(manifest);
    Require(File.Exists(manifest), "Pooled staging namespace manifest must be persisted.");

    var controls = map.ReadLocalControls(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["TaskA"] = taskA, ["TaskB"] = taskB
    });
    Require(controls.Matched == 2 && controls.Missing == 0 && controls.Ambiguous == 0,
        "Task-scoped posFile_NE rows must map independently despite duplicate basenames across tasks.");
    var controlA = controls.Controls[Hce600PooledBlockPlanner.FrameKey(frames[0])];
    var controlB = controls.Controls[Hce600PooledBlockPlanner.FrameKey(frames[1])];
    Require(controlA.Easting == 100 && controlA.Northing == 200 && controlA.Elevation == 10 &&
        controlB.Easting == 800 && controlB.Northing == 900 && controlB.Elevation == 20,
        "Namespaced local E/N/H controls must preserve the correct source task coordinates.");
    int sidecarRows = map.WriteLocalNeSidecar(staging, controls.Controls);
    Require(sidecarRows == 2, "Pooled sidecar must include every resolved source coordinate row.");
    var stagedControls = FieldPosNeFileParser.Parse(File.ReadAllText(Path.Combine(staging, "posFile_NE.txt")));
    Require(stagedControls.Records.Count == 2 &&
        stagedControls.Records.Select(x => x.ImageName).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 2,
        "Pooled posFile_NE sidecar must use collision-free staged image basenames.");
    Require(stagedControls.Records.Any(x => x.Easting == 100 && x.Northing == 200 && x.Elevation == 10) &&
        stagedControls.Records.Any(x => x.Easting == 800 && x.Northing == 900 && x.Elevation == 20),
        "Pooled sidecar must preserve task-specific E/N/H values exactly.");
    var stagedPairs = Hce600SpatialSequenceMatcher.WriteMatchList(staging,
        map.GetStagedImagePaths(staging), Path.Combine(root, "pooled-ns-pairs.txt"));
    Require(stagedPairs.Success && stagedPairs.ImageCount == 2 && stagedPairs.PositionedImages == 2 &&
        stagedPairs.TotalPairs == 1,
        "Spatial + Sequence matching must receive all nested namespaced staged images and resolve their E/N/H sidecar rows.");
    string imagesTxt = Path.Combine(root, "pooled-ns-images.txt");
    var cameraRows = new List<string>();
    int cameraId = 1;
    foreach (var binding in map.Bindings.OrderBy(x => x.ColmapImageName, StringComparer.Ordinal))
    {
        cameraRows.Add($"{cameraId} 1 0 0 0 0 0 0 1 {binding.ColmapImageName}");
        cameraRows.Add(string.Empty);
        cameraId++;
    }
    File.WriteAllLines(imagesTxt, cameraRows);
    var georefMatch = map.TryGeoreferenceBlock(imagesTxt, staging, controls.Controls,
        Path.Combine(root, "not-created-dense.ply"), Path.Combine(root, "not-created-georef.ply"),
        Path.Combine(root, "pooled-georef-report.csv"));
    Require(!georefMatch.Success && georefMatch.MatchedCameraControls == 2 &&
        georefMatch.Message.Contains("минимум 6", StringComparison.OrdinalIgnoreCase),
        "COLMAP images.txt must resolve duplicate source basenames through exact staged names and task-specific E/N/H.");
}


static void TestHce600PooledZoneSplitter(string root)
{
    string source = Path.Combine(root, "zone-source.ply");
    File.WriteAllText(source, """
ply
format ascii 1.0
element vertex 4
property double x
property double y
property double z
property uchar red
property uchar green
property uchar blue
end_header
0 0 10 255 0 0
1 0 11 255 0 0
99 0 12 0 0 255
100 0 13 0 0 255
""", new UTF8Encoding(false));
    var cameras = new[]
    {
        new Hce600CameraAccuracy("good.jpg", 0, 0, 10, 0.02, 0.03, true, true, false),
        new Hce600CameraAccuracy("bad.jpg", 100, 0, 10, 0.08, 0.12, false, false, false)
    };
    string working = Path.Combine(root, "zone-results", "WORKING", "working.ply");
    string overview = Path.Combine(root, "zone-results", "OVERVIEW", "overview.ply");
    var split = Hce600PooledZoneSplitter.Split(source, working, overview, cameras);
    Require(split.WorkingPoints == 2 && split.OverviewPoints == 2,
        "Dense points must be partitioned by nearest camera zone and strict per-camera accuracy.");
    Require(File.ReadAllText(working).Contains("element vertex 2") &&
            File.ReadAllText(overview).Contains("element vertex 2"),
        "Both zonal PLY outputs must have correct vertex counts.");

    string guardSource = Path.Combine(root, "zone-guard-source.ply");
    File.WriteAllText(guardSource, """
ply
format ascii 1.0
element vertex 4
property double x
property double y
property double z
property uchar red
property uchar green
property uchar blue
end_header
1 0 10 255 0 0
5 0 10 255 0 0
-11 0 10 255 0 0
21 0 10 0 0 255
""", new UTF8Encoding(false));
    var guardCameras = new[] { cameras[0], cameras[1] with { Easting = 14, Northing = 0 } };
    var guardSplit = Hce600PooledZoneSplitter.Split(guardSource,
        Path.Combine(root, "zone-guard", "working.ply"),
        Path.Combine(root, "zone-guard", "overview.ply"), guardCameras);
    Require(guardSplit.WorkingPoints == 1 && guardSplit.OverviewPoints == 3,
        "Points inside 10 m of an inaccurate camera must be forced to OVERVIEW even when a good camera is nearer.");
    var noGood = Hce600PooledZoneSplitter.Split(source,
        Path.Combine(root, "zone-results", "none", "working.ply"),
        Path.Combine(root, "zone-results", "none", "overview.ply"),
        cameras.Select(c => c with { WithinEngineeringTolerance = false }).ToArray());
    Require(noGood.WorkingPoints == 0 && noGood.OverviewPoints == 4,
        "If no registered camera meets both tolerances, the entire cloud must be overview-only.");
    var allGood = Hce600PooledZoneSplitter.Split(source,
        Path.Combine(root, "zone-results", "all", "working.ply"),
        Path.Combine(root, "zone-results", "all", "overview.ply"),
        cameras.Select(c => c with { WithinEngineeringTolerance = true }).ToArray());
    Require(allGood.WorkingPoints == 4 && allGood.OverviewPoints == 0,
        "If every registered camera meets both tolerances and points lie inside the ground corridor, the entire cloud must be working.");

    string corridorSource = Path.Combine(root, "zone-ground-corridor.ply");
    File.WriteAllText(corridorSource, """
ply
format ascii 1.0
element vertex 4
property double x
property double y
property double z
end_header
0 0 11
0 0 25
25 0 10
3 4 10
""", new UTF8Encoding(false));
    var corridor = Hce600PooledZoneSplitter.Split(corridorSource,
        Path.Combine(root, "zone-ground-corridor", "working.ply"),
        Path.Combine(root, "zone-ground-corridor", "overview.ply"),
        cameras.Select(camera => camera with { WithinEngineeringTolerance = true }).ToArray(),
        groundCorridorRadiusMeters: 10.0);
    Require(corridor.WorkingPoints == 2 && corridor.OverviewPoints == 2,
        "Distant plan points and high-elevation points outside the 10 m 3D ground RTK corridor must be preserved in OVERVIEW_ONLY.");
}

static void TestHce600PooledGeoreferenceEndToEnd(string root)
{
    string taskA = Path.Combine(root, "pooled-georef-task-a");
    string taskB = Path.Combine(root, "pooled-georef-task-b");
    Directory.CreateDirectory(taskA);
    Directory.CreateDirectory(taskB);
    var frames = new List<Hce600PooledBlockPlanner.Frame>();
    var controls = new Dictionary<string, Hce600PooledFrameNamespace.LocalControl>(StringComparer.OrdinalIgnoreCase);
    var cameraRows = new List<string>();
    const double q = 0.7071067811865476;
    const double scale = 2.4;
    const double angle = 0.37;
    for (int i = 0; i < 20; i++)
    {
        string taskName = i < 10 ? "TaskA" : "TaskB";
        string taskRoot = i < 10 ? taskA : taskB;
        string basename = "frame_" + (i % 10).ToString("D3", CultureInfo.InvariantCulture) + ".jpg";
        string image = Path.Combine(taskRoot, basename);
        File.WriteAllBytes(image, new byte[] { (byte)i, 2, 3 });
        double x = i * 1.7;
        double y = Math.Sin(i * 0.55) * 2.3 + i * 0.12;
        double east = 5123.0 + scale * (Math.Cos(angle) * x - Math.Sin(angle) * y);
        double north = 8765.0 + scale * (Math.Sin(angle) * x + Math.Cos(angle) * y);
        var frame = new Hce600PooledBlockPlanner.Frame(taskName, basename, image,
            "BASE", "SHIFT", east, north, 10, i * 2.0, "CALIBRATION-A");
        frames.Add(frame);
        string key = Hce600PooledBlockPlanner.FrameKey(frame);
        controls[key] = new Hce600PooledFrameNamespace.LocalControl(key, east, north, 10, i * 2.0, i + 1);
    }

    var map = Hce600PooledFrameNamespace.Create(frames);
    string staging = Path.Combine(root, "pooled-georef-stage");
    map.Materialize(staging);
    Require(map.Bindings.Select(x => Path.GetFileName(x.ColmapImageName))
        .Distinct(StringComparer.OrdinalIgnoreCase).Count() == 20,
        "Repeated source basenames across ImageTask directories must remain unique in COLMAP.");
    string imagesTxt = Path.Combine(root, "pooled-georef-images.txt");
    int imageId = 1;
    foreach (var binding in map.Bindings.OrderBy(x => x.ColmapImageName, StringComparer.Ordinal))
    {
        int i = imageId - 1;
        double x = i * 1.7;
        double y = Math.Sin(i * 0.55) * 2.3 + i * 0.12;
        double tx = -x, ty = 0, tz = -y;
        cameraRows.Add($"{imageId} {q.ToString("R", CultureInfo.InvariantCulture)} {q.ToString("R", CultureInfo.InvariantCulture)} 0 0 {tx.ToString("R", CultureInfo.InvariantCulture)} {ty.ToString("R", CultureInfo.InvariantCulture)} {tz.ToString("R", CultureInfo.InvariantCulture)} 1 {binding.ColmapImageName}");
        cameraRows.Add(string.Empty);
        imageId++;
    }
    File.WriteAllLines(imagesTxt, cameraRows);
    string dense = Path.Combine(root, "pooled-georef-dense.ply");
    File.WriteAllText(dense,
        "ply\ncomment pooled georeference synthetic fixture\nformat ascii 1.0\nelement vertex 3\nproperty float x\nproperty float y\nproperty float z\nend_header\n0 0 0\n1 0 0\n0 1 1\n");
    string output = Path.Combine(root, "pooled-georef-output.ply");
    var result = map.TryGeoreferenceBlock(imagesTxt, staging, controls, dense, output,
        Path.Combine(root, "pooled-georef-report.csv"));
    Require(result.Success && result.MatchedCameraControls == 20 &&
        result.InlierCameraControls >= 6 && result.HeightApplied && File.Exists(output),
        "Pooled COLMAP namespaced image IDs must georeference successfully against task-specific E/N/H despite duplicate source basenames.");
    Require(result.CameraAccuracy.Count == 20 &&
        result.CameraAccuracy.All(camera => camera.WithinEngineeringTolerance) &&
        result.CameraAccuracy.All(camera => camera.DeltaEnMeters <= 0.05 && camera.DeltaHMeters <= 0.08),
        "Every registered camera must receive independent E/N/H residuals and strict 5 cm / 8 cm accuracy classification.");
    string cameraCsv = File.ReadAllText(Path.Combine(root, "pooled-georef-report.csv"));
    Require(cameraCsv.Contains("Projected_E") && cameraCsv.Contains("Within_1_500") && cameraCsv.Contains("Borderline_10pct"),
        "Per-camera georeference report must export project E/N/H, strict tolerance and borderline status.");
    string noWriteOutput = Path.Combine(root, "pooled-georef-no-write.ply");
    var qaOnly = map.TryGeoreferenceBlock(imagesTxt, staging, controls, dense, noWriteOutput,
        Path.Combine(root, "pooled-georef-qa-only.csv"),
        new Hce600CameraAccuracyOptions(0.05, 0.08), writeGeoreferencedPly: false);
    Require(qaOnly.Success && qaOnly.CameraAccuracy.Count == 20 && !File.Exists(noWriteOutput),
        "Existing georeferenced blocks must support per-camera QA re-evaluation without rewriting their dense PLY.");
}

static void TestHce600PooledFrameIntake(string root)
{
    string taskA = Path.Combine(root, "pooled-intake-a");
    string taskB = Path.Combine(root, "pooled-intake-b");
    Directory.CreateDirectory(taskA);
    Directory.CreateDirectory(taskB);
    string imageA = Path.Combine(taskA, "a.jpg");
    string imageB = Path.Combine(taskB, "b.jpg");
    File.WriteAllBytes(imageA, new byte[] { 1, 2, 3 });
    File.WriteAllBytes(imageB, new byte[] { 4, 5, 6 });
    File.WriteAllText(Path.Combine(taskA, "posFile_NE.txt"),
        "ImgName,Northing,Easting,Elevation,Yaw\na.jpg,200,100,10,5\n");
    File.WriteAllText(Path.Combine(taskB, "posFile_NE.txt"),
        "ImgName,Northing,Easting,Elevation,Yaw\nb.jpg,201,101,10.2,\n");
    const string calibration = "width=640\nheight=480\nfx=500\nfy=500\ncx=320\ncy=240\nk1=0.01\nk2=0.02\np1=0\np2=0\n";
    File.WriteAllText(Path.Combine(taskA, "camera.txt"), calibration);
    File.WriteAllText(Path.Combine(taskB, "camera.txt"), calibration);

    var tasks = new[]
    {
        new Hce600PooledFrameIntake.TaskInput("TaskA", taskA, new[] { imageA }, "BASE", "SHIFT"),
        new Hce600PooledFrameIntake.TaskInput("TaskB", taskB, new[] { imageB }, "BASE", "SHIFT")
    };
    var pooled = Hce600PooledFrameIntake.Build(tasks);
    Require(pooled.Frames.Count == 2 && pooled.LocalControls.Matched == 2,
        "Pooled intake must resolve each task's local E/N/H/Yaw before planning.");
    Require(pooled.Frames.Single(x => x.TaskName == "TaskB").Yaw is null,
        "A missing Yaw must not discard a frame whose E/N/H coordinates are valid.");
    Require(pooled.Plan.Blocks.Count == 1 &&
        pooled.Plan.Blocks[0].Primary.Count == 2 &&
        pooled.Plan.Blocks[0].CoordinateContext.Contains("BASE|SHIFT", StringComparison.Ordinal),
        "Compatible ImageTask coordinate contexts and identical camera calibration may share a pooled block.");

    File.WriteAllText(Path.Combine(taskB, "camera.txt"),
        calibration.Replace("fx=500", "fx=501", StringComparison.Ordinal));
    var split = Hce600PooledFrameIntake.Build(tasks);
    Require(split.Plan.Blocks.Count == 2 &&
        split.Plan.Blocks.Select(x => x.CoordinateContext).Distinct(StringComparer.Ordinal).Count() == 2,
        "A camera calibration mismatch must split pooled coordinate contexts before block planning.");
}

static void TestHce600Pooled26TaskIntake(string root)
{
    string fixture = Path.Combine(root, "pooled-26-task-6229");
    Directory.CreateDirectory(fixture);
    const string calibration = "width=640\nheight=480\nfx=500\nfy=500\ncx=320\ncy=240\nk1=0\nk2=0\np1=0\np2=0\n";
    var tasks = new List<Hce600PooledFrameIntake.TaskInput>();
    int global = 0;
    for (int taskIndex = 0; taskIndex < 26; taskIndex++)
    {
        string name = "ImageTask_" + (taskIndex + 1).ToString("D2", CultureInfo.InvariantCulture);
        string directory = Path.Combine(fixture, name);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "camera.txt"), calibration);
        int count = taskIndex == 25 ? 229 : 240;
        var images = new List<string>(count);
        var sidecar = new StringBuilder("ImgName,Northing,Easting,Elevation,Yaw\n");
        for (int i = 0; i < count; i++, global++)
        {
            string fileName = "frame_" + i.ToString("D4", CultureInfo.InvariantCulture) + ".jpg";
            string path = Path.Combine(directory, fileName);
            File.WriteAllBytes(path, new byte[] { (byte)(global % 251), 2, 3 });
            images.Add(path);
            sidecar.Append(fileName).Append(',')
                .Append((4700000.0 + global * 0.02).ToString("R", CultureInfo.InvariantCulture)).Append(',')
                .Append((400000.0 + global * 0.03).ToString("R", CultureInfo.InvariantCulture)).Append(',')
                .Append("100,5\n");
        }
        File.WriteAllText(Path.Combine(directory, "posFile_NE.txt"), sidecar.ToString());
        tasks.Add(new Hce600PooledFrameIntake.TaskInput(name, directory, images, "BAGRATION_BASE", "MSK25_ZONE1"));
    }

    var intake = Hce600PooledFrameIntake.Build(tasks);
    Require(global == 6229 && intake.Frames.Count == 6229 &&
        intake.LocalControls.Matched == 6229 && intake.LocalControls.Controls.Count == 6229,
        "A 26-ImageTask pooled intake must resolve all 6,229 source frames to their own finite E/N/H/Yaw controls.");
    Require(intake.Plan.PrimaryOwners.Count == 6229 &&
        intake.Plan.PrimaryOwners.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count() == 6229,
        "A 26-ImageTask plan must assign every source frame exactly one primary owner.");
    Require(intake.Plan.Blocks.All(b => b.Primary.Count >= 80 &&
        b.Primary.Count + b.Context.Count <= 550),
        "No pooled main block may retain a primary tail below 80 frames or exceed the 550-frame expanded cap.");
    Require(intake.Plan.Blocks.All(b => !b.IsBridge || b.Context.Count >= 80),
        "No small BRIDGE block may be created for a 26-ImageTask object.");
}

static void TestHce600PooledResumeInspection(string root)
{
    string output = Path.Combine(root, "pooled-readonly-inspection");
    string source = Path.Combine(root, "pooled-readonly-source");
    Directory.CreateDirectory(source);
    var frames = new List<Hce600PooledBlockPlanner.Frame>();
    for (int i = 0; i < 12; i++)
    {
        string path = Path.Combine(source, "frame_" + i.ToString("D3", CultureInfo.InvariantCulture) + ".jpg");
        File.WriteAllBytes(path, new byte[] { (byte)i, 7, 9 });
        frames.Add(new Hce600PooledBlockPlanner.Frame("InspectTask", "frames/frame_" + i.ToString("D3", CultureInfo.InvariantCulture) + ".jpg",
            path, "BASE-INSPECT", "SHIFT-INSPECT", 4700000 + i * .1, 400000 + i * .1, 100, 5));
    }
    var plan = Hce600PooledBlockPlanner.Build(frames);
    string validPlyFixture = "ply\nformat ascii 1.0\ncomment regression fixture with valid PLY header and sufficient bytes\nelement vertex 3\nproperty float x\nproperty float y\nproperty float z\nend_header\n0 0 0\n1 0 0\n0 1 1\n";
    Hce600PooledManifestStore.SaveNew(output, plan, frames);
    string key = plan.Blocks.Single().Key;
    Hce600PooledManifestStore.UpdateBlockState(output, key, "NEEDS_REVIEW",
        "Synthetic regression: pooled dense block requires explicit recovery.");
    string blockId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..16];
    string workspace = Path.Combine(output, "_PROCESS_QUEUE", "POOLED_BLOCKS", blockId);
    Directory.CreateDirectory(Path.Combine(workspace, "openmvs"));
    Directory.CreateDirectory(Path.Combine(workspace, "sparse", "0"));
    File.WriteAllText(Path.Combine(workspace, "database.db"), "SQLite placeholder");
    File.WriteAllBytes(Path.Combine(workspace, "sparse", "0", "images.bin"), new byte[] { 1, 2, 3 });
    File.WriteAllBytes(Path.Combine(workspace, "sparse", "0", "cameras.bin"), new byte[] { 1, 2, 3 });
    File.WriteAllBytes(Path.Combine(workspace, "sparse", "0", "points3D.bin"), new byte[] { 1, 2, 3 });
    string mapperForReview = Path.Combine(workspace, "sparse_mapper", "0");
    Directory.CreateDirectory(mapperForReview);
    foreach (string file in new[] { "images.bin", "cameras.bin", "points3D.bin" })
        File.WriteAllBytes(Path.Combine(mapperForReview, file), new byte[] { 1, 2, 3 });
    File.WriteAllText(Path.Combine(workspace, "openmvs", "scene.mvs"), "OpenMVS scene placeholder");
    File.WriteAllText(Path.Combine(workspace, "openmvs", "scene_dense.ply"), validPlyFixture, new UTF8Encoding(false));

    string manifestPath = Hce600PooledManifestStore.GetPath(output);
    string before = File.ReadAllText(manifestPath);
    var inspection = Hce600PooledResumeInspection.Inspect(output);
    string after = File.ReadAllText(manifestPath);
    Require(inspection.Queue.Blocks.Count == 1 && inspection.ColmapReady == 1 &&
        inspection.OpenMvsReady == 1 && inspection.DenseReady == 1 && inspection.GeoreferenceReady == 0,
        "Pooled read-only inspection must report COLMAP, OpenMVS scene and dense PLY stage readiness independently.");
    Require(inspection.Queue.Blocks[0].Key == key &&
        inspection.Queue.Blocks[0].ResumeGuardReason.Contains("ГОТОВЫЙ PLY ДОСТУПЕН ДЛЯ ДОПРИВЯЗКИ", StringComparison.Ordinal) &&
        inspection.Queue.Blocks[0].DisplayStatus == "[Ошибка]" &&
        inspection.Queue.Blocks[0].ResumeGuardLabel == "[ДОПРИВЯЗКА]" &&
        inspection.Queue.Blocks[0].Error!.Contains("Synthetic regression", StringComparison.Ordinal),
        "Pooled inspection must expose saved NEEDS_REVIEW blocks as [ДОПРИВЯЗКА] with the stored reason.");
    Require(string.Equals(before, after, StringComparison.Ordinal),
        "Pooled read-only inspection must not mutate pooled-queue-state.v2.json.");

    string completedOutput = Path.Combine(root, "pooled-completed-anchor-inspection");
    Hce600PooledManifestStore.SaveNew(completedOutput, plan, frames);
    Hce600PooledManifestStore.UpdateBlockState(completedOutput, key, "COMPLETED",
        "Synthetic regression: block completed with ANCHOR_CANDIDATE.");
    string completedWorkspace = Path.Combine(completedOutput, "_PROCESS_QUEUE", "POOLED_BLOCKS", blockId);
    Directory.CreateDirectory(Path.Combine(completedWorkspace, "openmvs_local"));
    File.WriteAllText(Path.Combine(completedWorkspace, "openmvs_local", "scene_dense.ply"), validPlyFixture, new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(completedWorkspace, "database.db"), "SQLite placeholder");
    string savedMapper = Path.Combine(completedWorkspace, "sparse_mapper", "0");
    Directory.CreateDirectory(savedMapper);
    foreach (string file in new[] { "images.bin", "cameras.bin", "points3D.bin" })
        File.WriteAllBytes(Path.Combine(savedMapper, file), new byte[] { 1, 2, 3 });
    string candidateDirectory = Path.Combine(completedOutput, "01_РЕЗУЛЬТАТЫ", "POOLED", "ANCHOR_CANDIDATE");
    Directory.CreateDirectory(candidateDirectory);
    string candidatePly = Path.Combine(candidateDirectory, "block_0001_ANCHOR_CANDIDATE.ply");
    File.WriteAllText(candidatePly, validPlyFixture, new UTF8Encoding(false));
    File.WriteAllText(Path.ChangeExtension(candidatePly, ".json"),
        JsonSerializer.Serialize(new { blockKey = key, pointCloudPath = candidatePly, coordinateStatus = "COLMAP_LOCAL_UNREGISTERED" }));
    var completedInspection = Hce600PooledResumeInspection.Inspect(completedOutput);
    var completedBlock = completedInspection.Queue.Blocks.Single();
    Require(completedBlock.DisplayStatus == "[Готово]" &&
            completedBlock.ResumeGuardLabel == "[ДОПРИВЯЗКА]" &&
            completedBlock.CanGeoreferenceExistingDense,
        "A [Готово]/COMPLETED block with openmvs_local scene_dense.ply and ANCHOR_CANDIDATE must remain selectable for georeference-only recovery.");

    string fallbackOutput = Path.Combine(root, "pooled-sparse-fallback-inspection");
    Hce600PooledManifestStore.SaveNew(fallbackOutput, plan, frames);
    Hce600PooledManifestStore.UpdateBlockState(fallbackOutput, key, "NEEDS_REVIEW",
        "Synthetic regression: only sparse fallback PLY is available.");
    string fallbackWorkspace = Path.Combine(fallbackOutput, "_PROCESS_QUEUE", "POOLED_BLOCKS", blockId);
    Directory.CreateDirectory(fallbackWorkspace);
    File.WriteAllText(Path.Combine(fallbackWorkspace, "database.db"), "SQLite placeholder");
    string fallbackMapper = Path.Combine(fallbackWorkspace, "sparse_mapper", "0");
    Directory.CreateDirectory(fallbackMapper);
    foreach (string file in new[] { "images.bin", "cameras.bin", "points3D.bin" })
        File.WriteAllBytes(Path.Combine(fallbackMapper, file), new byte[] { 1, 2, 3 });
    File.WriteAllText(Path.Combine(fallbackWorkspace, "sparse_fallback_ply_20261228_000000_000.ply"),
        validPlyFixture, new UTF8Encoding(false));
    var fallbackInspection = Hce600PooledResumeInspection.Inspect(fallbackOutput);
    var fallbackBlock = fallbackInspection.Queue.Blocks.Single();
    Require(fallbackInspection.DenseReady == 1 && fallbackBlock.CanGeoreferenceExistingDense &&
            fallbackBlock.ResumeGuardLabel == "[ДОПРИВЯЗКА]" &&
            fallbackBlock.OutputSummary.Contains("sparse_fallback_ply_", StringComparison.Ordinal),
        "A block with only sparse_fallback_ply_*.ply plus its saved DB/mapper must be eligible for the georeference button.");
}

static void TestHce600PooledRunLocator(string root)
{
    string source = Path.Combine(root, "Bagrationa_2412");
    Directory.CreateDirectory(source);
    string results = Path.Combine(root, "Bagrationa_2412_ExpertNormCAD_Results");
    string earlier = Path.Combine(results, "HCE600_Stitch_Pooled_GLOBAL_20261227_070123_044");
    string latest = Path.Combine(results, "HCE600_Stitch_Pooled_GLOBAL_20261227_140233_108");
    string newerWithoutManifest = Path.Combine(results, "HCE600_Stitch_Pooled_GLOBAL_20261228_000000_000");
    foreach (string directory in new[] { earlier, latest, newerWithoutManifest })
        Directory.CreateDirectory(directory);

    string frameRoot = Path.Combine(root, "pooled-locator-source-frames");
    Directory.CreateDirectory(frameRoot);
    var frames = new List<Hce600PooledBlockPlanner.Frame>();
    for (int i = 0; i < 12; i++)
    {
        string path = Path.Combine(frameRoot, "frame_" + i.ToString("D3", CultureInfo.InvariantCulture) + ".jpg");
        File.WriteAllBytes(path, new byte[] { (byte)i, 7, 9 });
        frames.Add(new Hce600PooledBlockPlanner.Frame("LocatorTask", "frames/frame_" + i.ToString("D3", CultureInfo.InvariantCulture) + ".jpg",
            path, "BASE-LOCATOR", "SHIFT-LOCATOR", 4700000 + i * .1, 400000 + i * .1, 100, 5));
    }
    var plan = Hce600PooledBlockPlanner.Build(frames);
    Hce600PooledManifestStore.SaveNew(earlier, plan, frames);
    Hce600PooledManifestStore.SaveNew(latest, plan, frames);

    string? found = Hce600PooledRunLocator.FindLatestExistingRun(results);
    string? foundForObject = Hce600PooledRunLocator.FindLatestExistingRunForObject(source);
    var loaded = found is null ? null : Hce600PooledResumeInspection.Inspect(found);
    Require(string.Equals(found, latest, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(foundForObject, latest, StringComparison.OrdinalIgnoreCase) &&
            loaded?.Queue.Blocks.Count == plan.Blocks.Count,
        "Pooled resume discovery must select and load the newest timestamped sibling containing a valid pooled-queue-state.v2.json.");
    Require(Directory.Exists(earlier) && Directory.Exists(latest) && Directory.Exists(newerWithoutManifest) &&
            Directory.GetDirectories(results, "HCE600_Stitch_Pooled_GLOBAL_*", SearchOption.TopDirectoryOnly).Length == 3,
        "Pooled run discovery must be read-only: it must neither delete sibling runs nor create a replacement run.");

    string emptyResults = Path.Combine(root, "Bagrationa_2412_empty_ExpertNormCAD_Results");
    Directory.CreateDirectory(emptyResults);
    Require(Hce600PooledRunLocator.FindLatestExistingRun(emptyResults) is null &&
            Directory.GetDirectories(emptyResults, "HCE600_Stitch_Pooled_GLOBAL_*", SearchOption.TopDirectoryOnly).Length == 0,
        "When no pooled manifest exists, discovery must return null without creating an empty Global run.");
}

static void TestHce600PooledBlockDatabaseCleanup(string root)
{
    string output = Path.Combine(root, "HCE600_Stitch_Pooled_GLOBAL_cleanup-regression");
    string blockKey = "TaskA/block_0001";
    string blockId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        Encoding.UTF8.GetBytes(blockKey)))[..16];
    string workspace = Path.Combine(output, "_PROCESS_QUEUE", "POOLED_BLOCKS", blockId);
    string openMvs = Path.Combine(workspace, "openmvs");
    string sparseMapper = Path.Combine(workspace, "sparse_mapper", "0");
    Directory.CreateDirectory(openMvs);
    Directory.CreateDirectory(sparseMapper);

    string database = Path.Combine(workspace, "database.db");
    File.WriteAllText(database, "block-local SQLite database", new UTF8Encoding(false));
    File.WriteAllText(database + "-wal", "block-local WAL", new UTF8Encoding(false));
    File.WriteAllText(database + "-shm", "block-local SHM", new UTF8Encoding(false));
    File.WriteAllBytes(Path.Combine(sparseMapper, "images.bin"), new byte[] { 1, 2, 3 });
    File.WriteAllBytes(Path.Combine(sparseMapper, "cameras.bin"), new byte[] { 4, 5, 6 });
    File.WriteAllBytes(Path.Combine(sparseMapper, "points3D.bin"), new byte[] { 7, 8, 9 });

    string globalGraph = Path.Combine(output, "_IMAGE_TASK_GRAPH");
    Directory.CreateDirectory(globalGraph);
    string sharedDatabase = Path.Combine(globalGraph, "database.db");
    File.WriteAllText(sharedDatabase, "shared Global Graph database", new UTF8Encoding(false));
    string manifest = Hce600PooledManifestStore.GetPath(output);
    Directory.CreateDirectory(Path.GetDirectoryName(manifest)!);
    File.WriteAllText(manifest, "{ pooled queue must survive cleanup }", new UTF8Encoding(false));

    string ply = Hce600GeoreferencedBlockCatalog.GetPointCloudPath(workspace);
    string skipped = Hce600BlockStitchEngine.TryCleanupCompletedPooledBlockDatabase(output, workspace, ply);
    Require(File.Exists(database) && File.Exists(database + "-wal") && File.Exists(database + "-shm") &&
            skipped.Contains("not verified", StringComparison.OrdinalIgnoreCase),
        "A block database and its SQLite sidecars must be retained until a canonical georeferenced PLY exists.");

    File.WriteAllText(ply,
        "ply\nformat ascii 1.0\nelement vertex 3\nproperty double x\nproperty double y\nproperty double z\nend_header\n" +
        "400000 4700000 100\n400001 4700000 100\n400000 4700001 101\n" +
        new string(' ', 160), new UTF8Encoding(false));
    string[] sourceImages = Enumerable.Range(0, 6)
        .Select(i => Path.Combine(root, "cleanup-frame-" + i.ToString("D2", CultureInfo.InvariantCulture) + ".jpg"))
        .ToArray();
    Hce600GeoreferencedBlockCatalog.WriteManifest(workspace, blockKey, sourceImages.Length,
        new Hce600GeoreferenceResult
        {
            Success = true, GeoreferencedPlyPath = ply, MatchedCameraControls = 6,
            InlierCameraControls = 6, RmsResidual = 0.02, MedianResidual = 0.015,
            Scale = 1.0, HeightApplied = true, VerticalSignKnown = true,
            RmsHeightResidual = 0.03, MedianHeightResidual = 0.02
        }, sourceImages);

    string versionedWorkspace = Path.Combine(output, "_PROCESS_QUEUE", "POOLED_BLOCKS", blockId + "_RUN_20261228_000001");
    Directory.CreateDirectory(Path.Combine(versionedWorkspace, "openmvs"));
    string versionedPly = Hce600GeoreferencedBlockCatalog.GetPointCloudPath(versionedWorkspace);
    File.WriteAllText(versionedPly,
        "ply\nformat ascii 1.0\nelement vertex 3\nproperty double x\nproperty double y\nproperty double z\nend_header\n" +
        "400000 4700000 100\n400001 4700000 100\n400000 4700001 101\n" + new string(' ', 160),
        new UTF8Encoding(false));
    string versionedDatabase = Path.Combine(versionedWorkspace, "database.db");
    File.WriteAllText(versionedDatabase, "versioned backup database", new UTF8Encoding(false));
    File.WriteAllText(versionedDatabase + "-wal", "versioned backup WAL", new UTF8Encoding(false));
    File.WriteAllText(versionedDatabase + "-shm", "versioned backup SHM", new UTF8Encoding(false));
    Hce600GeoreferencedBlockCatalog.WriteManifest(versionedWorkspace, blockKey, sourceImages.Length,
        new Hce600GeoreferenceResult
        {
            Success = true, GeoreferencedPlyPath = versionedPly, MatchedCameraControls = 6,
            InlierCameraControls = 6, RmsResidual = 0.02, MedianResidual = 0.015,
            Scale = 1.0, HeightApplied = true, VerticalSignKnown = true,
            RmsHeightResidual = 0.03, MedianHeightResidual = 0.02
        }, sourceImages);

    string cleanup = Hce600BlockStitchEngine.CleanupCompletedPooledBlockDatabaseCopies(output, blockId, blockKey);
    Require(!File.Exists(database) && !File.Exists(database + "-wal") && !File.Exists(database + "-shm"),
        "After verified georeferenced PLY and QA manifest, only the canonical block-local database and its sidecars may be removed.");
    Require(File.Exists(versionedDatabase) && File.Exists(versionedDatabase + "-wal") && File.Exists(versionedDatabase + "-shm"),
        "Versioned pooled workspace copies must remain untouched even when they contain their own verified georeferenced PLY.");
    Require(File.Exists(ply) && Directory.Exists(sparseMapper) &&
            File.Exists(Path.Combine(sparseMapper, "images.bin")) &&
            File.Exists(Path.Combine(sparseMapper, "cameras.bin")) &&
            File.Exists(Path.Combine(sparseMapper, "points3D.bin")) &&
            File.Exists(sharedDatabase) && File.Exists(manifest) && Directory.Exists(output),
        "Successful block DB cleanup must preserve the run, pooled manifest, Global Graph DB, sparse_mapper/0 and verified PLY.");
    Require(cleanup.Contains("SUCCESS", StringComparison.Ordinal),
        "Pooled block DB cleanup report must identify successful local cleanup.");
}

static void TestHce600PooledExecutionLegacyGuard(string root)
{
    string source = Path.Combine(root, "pooled-legacy-source");
    string output = Path.Combine(root, "pooled-legacy-output");
    Directory.CreateDirectory(source);
    Directory.CreateDirectory(Path.GetDirectoryName(Hce600ResumeQueueStore.GetDefaultPath(output))!);
    File.WriteAllText(Hce600ResumeQueueStore.GetDefaultPath(output), "{ legacy: true }");

    bool blocked = false;
    try
    {
        Hce600BlockStitchEngine.RunPooledAsync(source, output, matcherOverlap: 10,
            maxFeatures: 4000, threads: 2, CancellationToken.None).GetAwaiter().GetResult();
    }
    catch (InvalidOperationException ex)
    {
        blocked = ex.Message.Contains("legacy queue-state.json", StringComparison.OrdinalIgnoreCase);
    }
    Require(blocked,
        "The integrated pooled executor must stop before discovery/runtime startup when a legacy queue-state.json exists.");

    foreach (string protectedName in new[] { "HCE600_Stitch_Current", "HCE600_Stitch_Pooled" })
    foreach (string protectedRoot in new[]
    {
        Path.Combine(root, protectedName),
        Path.Combine(root, protectedName, "nested-output")
    })
    {
        bool protectedRootRejected = false;
        try
        {
            Hce600BlockStitchEngine.RunPooledAsync(source, protectedRoot, matcherOverlap: 10,
                maxFeatures: 4000, threads: 2, token: CancellationToken.None,
                explicitReplan: true, planOnly: true).GetAwaiter().GetResult();
        }
        catch (InvalidOperationException ex)
        {
            protectedRootRejected = ex.Message.Contains("protected legacy", StringComparison.OrdinalIgnoreCase);
        }
        Require(protectedRootRejected && !Directory.Exists(protectedRoot),
            "Explicit Replan must refuse protected legacy roots and every nested output path without creating or modifying them: " + protectedRoot);
    }
}

static void TestHce600GeoreferencedBlockCatalog(string root)
{
    string workspace = Path.Combine(root, "georef-catalog", "task_block_0001");
    string openMvs = Path.Combine(workspace, "openmvs");
    Directory.CreateDirectory(openMvs);
    string ply = Hce600GeoreferencedBlockCatalog.GetPointCloudPath(workspace);
    File.WriteAllText(ply,
        "ply\ncomment regression fixture has a file length above the Resume Guard minimum\nformat ascii 1.0\nelement vertex 3\nproperty float x\nproperty float y\nproperty float z\nend_header\n0 0 0\n1 0 0\n0 1 1\n");
    var result = new Hce600GeoreferenceResult
    {
        Success = true, GeoreferencedPlyPath = ply, MatchedCameraControls = 6,
        InlierCameraControls = 6, RmsResidual = 0.025, MedianResidual = 0.018,
        Scale = 1.0, HeightApplied = true, VerticalSignKnown = true,
        RmsHeightResidual = 0.031, MedianHeightResidual = 0.020
    };
    string[] sourceImages = Enumerable.Range(0, 43)
        .Select(i => Path.Combine(root, "georef-source-" + i.ToString("D2", CultureInfo.InvariantCulture) + ".jpg")).ToArray();
    string manifest = Hce600GeoreferencedBlockCatalog.WriteManifest(
        workspace, "task/block_0001", 43, result, sourceImages);
    Require(File.Exists(manifest), "Accepted georeferenced block must persist its QA manifest.");
    var accepted = Hce600GeoreferencedBlockCatalog.Inspect(workspace, "task/block_0001", sourceImages);
    Require(accepted.IsReady && accepted.VertexCount == 3 && accepted.InlierCameraControls == 6,
        "A georeferenced PLY with matching manifest, source-image fingerprint and SHA-256 must be accepted.");
    var wrongKey = Hce600GeoreferencedBlockCatalog.Inspect(workspace, "task/block_0002", sourceImages);
    Require(!wrongKey.IsReady, "A QA manifest from another block must not be accepted.");
    string[] changedImages = sourceImages.ToArray();
    changedImages[0] = Path.Combine(root, "replacement-frame.jpg");
    var changedDefinition = Hce600GeoreferencedBlockCatalog.Inspect(workspace, "task/block_0001", changedImages);
    Require(!changedDefinition.IsReady && changedDefinition.Reason.Contains("fingerprint", StringComparison.OrdinalIgnoreCase),
        "A previous georeferenced PLY must not be skipped when the recovered block image list changes.");
    File.AppendAllText(ply, "\n");
    var changed = Hce600GeoreferencedBlockCatalog.Inspect(workspace, "task/block_0001", sourceImages);
    Require(!changed.IsReady &&
        (changed.Reason.Contains("SHA-256", StringComparison.Ordinal) ||
         changed.Reason.Contains("length", StringComparison.OrdinalIgnoreCase)),
        "A modified georeferenced PLY must fail the stored length or SHA-256 check.");
}


static void TestHce600GeoreferenceOnlyRecovery(string root)
{
    string outputRoot = Path.Combine(root, "georef-only-output");
    string workspace = Hce600SelectedBlockRunner.GetBlockWorkspacePath(outputRoot, "task/block_0001");
    string task = Path.Combine(root, "georef-only-task");
    string openMvs = Path.Combine(workspace, "openmvs");
    string sparseText = Path.Combine(workspace, "sparse_txt");
    Directory.CreateDirectory(openMvs);
    Directory.CreateDirectory(sparseText);
    Directory.CreateDirectory(task);
    string dense = Path.Combine(openMvs, "scene_dense.ply");
    File.WriteAllText(dense,
        "ply\ncomment completed OpenMVS dense fixture for georeference-only recovery\nformat ascii 1.0\nelement vertex 1\nproperty float x\nproperty float y\nproperty float z\nend_header\n2 3 1\n");
    string imagesTxt = Path.Combine(sparseText, "images.txt");
    const double q = 0.7071067811865476;
    const double scale = 2.4;
    const double angle = 0.37;
    var lines = new List<string>();
    var poses = new List<string> { "ImgName,Northing,Easting,Elevation,Roll,Pitch,Yaw" };
    var sourcePaths = new List<string>();
    var virtualNames = new List<string>();
    for (int i = 0; i < 20; i++)
    {
        double x = i * 1.7;
        double y = Math.Sin(i * 0.55) * 2.3 + i * 0.12;
        double tx = -x, ty = 0, tz = -y;
        string name = "frame_" + (i + 1).ToString("D3", CultureInfo.InvariantCulture) + ".jpg";
        string image = Path.Combine(task, name);
        File.WriteAllBytes(image, new byte[] { 1, 2, 3 });
        sourcePaths.Add(image);
        virtualNames.Add("task/" + name);
        lines.Add($"{i + 1} {q.ToString("R", CultureInfo.InvariantCulture)} {q.ToString("R", CultureInfo.InvariantCulture)} 0 0 {tx.ToString("R", CultureInfo.InvariantCulture)} {ty.ToString("R", CultureInfo.InvariantCulture)} {tz.ToString("R", CultureInfo.InvariantCulture)} 1 {name}");
        lines.Add("");
        double east = 5123.0 + scale * (Math.Cos(angle) * x - Math.Sin(angle) * y);
        double north = 8765.0 + scale * (Math.Sin(angle) * x + Math.Cos(angle) * y);
        poses.Add($"{name},{north.ToString("R", CultureInfo.InvariantCulture)},{east.ToString("R", CultureInfo.InvariantCulture)},10,0,0,0");
    }
    File.WriteAllLines(imagesTxt, lines);
    File.WriteAllLines(Path.Combine(task, "posFile_NE.txt"), poses);
    string sparseModel = Path.Combine(workspace, "sparse", "0");
    WriteSyntheticSparseModel(sparseModel, 20, 500, 1.0);
    File.WriteAllText(Path.Combine(workspace, "HCE600_SPARSE_MODEL_QA.json"),
        JsonSerializer.Serialize(new
        {
            selectedModel = sparseModel,
            inputImages = 20,
            registeredImages = 20,
            registeredRatio = 1.0,
            minimumRegisteredImages = 15,
            pointCount = 500,
            meanReprojectionErrorPixels = 1.0,
            p95ReprojectionErrorPixels = 1.0,
            maximumMeanReprojectionErrorPixels = 2.0,
            maximumP95ReprojectionErrorPixels = 4.0,
            accepted = true
        }));
    string graph = Path.Combine(root, "georef-only-graph");
    Directory.CreateDirectory(graph);
    string commonDb = Path.Combine(graph, "database.db");
    File.WriteAllBytes(commonDb, new byte[] { 7, 8, 9 });

    var inspection = new Hce600ResumeArtifactRecovery.InspectionResult(
        new[] { new Hce600ResumeArtifactRecovery.RecoveredTask(
            "task", "task-id", task, false, sourcePaths, virtualNames) },
        sourcePaths.Count, commonDb);
    var queue = new Hce600QueueState();
    queue.Blocks.Add(new Hce600QueueBlockState
    {
        Key = "task/block_0001", TaskName = "task", BlockName = "block_0001",
        Selected = true, ImagePaths = sourcePaths.ToList(), RecoveredFromArtifacts = true
    });

    byte[] denseBefore = File.ReadAllBytes(dense);
    var result = Hce600SelectedBlockRunner.GeoreferenceExistingDenseBlock(
        inspection, queue, "task/block_0001", outputRoot);
    Require(result.Success && File.Exists(result.GeoreferencedPly) && File.Exists(result.ManifestPath),
        "Georeference-only mode must create and validate a separate georeferenced PLY.");
    Require(File.ReadAllBytes(dense).SequenceEqual(denseBefore),
        "Georeference-only mode must preserve the original OpenMVS dense PLY byte-for-byte.");
    var qa = Hce600GeoreferencedBlockCatalog.Inspect(workspace, "task/block_0001", sourcePaths);
    Require(qa.IsReady && qa.VertexCount == 1,
        "Georeference-only output must pass the block manifest and source-image fingerprint QA.");
    Require(File.ReadAllBytes(commonDb).SequenceEqual(new byte[] { 7, 8, 9 }),
        "Georeference-only mode must not touch the common SQLite database.");
}

static void TestHce600UnifiedSceneAssembler(string root)
{
    string sceneRoot = Path.Combine(root, "unified-scene-test");
    string workspaceA = Path.Combine(sceneRoot, "block-a");
    string workspaceB = Path.Combine(sceneRoot, "block-b");
    Directory.CreateDirectory(Path.Combine(workspaceA, "openmvs"));
    Directory.CreateDirectory(Path.Combine(workspaceB, "openmvs"));
    string plyA = Hce600GeoreferencedBlockCatalog.GetPointCloudPath(workspaceA);
    string plyB = Hce600GeoreferencedBlockCatalog.GetPointCloudPath(workspaceB);
    var rowsA = new List<string>();
    var rowsB = new List<string>();
    double theta = 0.1 * Math.PI / 180.0;
    double cos = Math.Cos(theta), sin = Math.Sin(theta);
    const double center = 0.95;
    for (int iy = 0; iy < 20; iy++)
    for (int ix = 0; ix < 20; ix++)
    {
        double x = ix * 0.1;
        double y = iy * 0.1;
        double z = 0.03 * x + 0.02 * y + 0.01 * Math.Sin(x * 1.7 + y * 0.8);
        double bx = center + cos * (x - center) - sin * (y - center) + 0.02;
        double by = center + sin * (x - center) + cos * (y - center);
        rowsA.Add($"{x.ToString("R", CultureInfo.InvariantCulture)} {y.ToString("R", CultureInfo.InvariantCulture)} {z.ToString("R", CultureInfo.InvariantCulture)} 200 100 50");
        rowsB.Add($"{bx.ToString("R", CultureInfo.InvariantCulture)} {by.ToString("R", CultureInfo.InvariantCulture)} {z.ToString("R", CultureInfo.InvariantCulture)} 200 100 50");
    }
    string header = "ply\nformat ascii 1.0\nelement vertex 400\nproperty float x\nproperty float y\nproperty float z\nproperty uchar red\nproperty uchar green\nproperty uchar blue\nend_header\n";
    File.WriteAllText(plyA, header + string.Join("\n", rowsA) + "\n");
    File.WriteAllText(plyB, header + string.Join("\n", rowsB) + "\n");
    string[] imagesA = { "block-a-1.jpg", "block-a-2.jpg", "block-a-3.jpg" };
    string[] imagesB = { "block-b-1.jpg", "block-b-2.jpg", "block-b-3.jpg" };
    Hce600GeoreferencedBlockCatalog.WriteManifest(workspaceA, "task-a/block_0001", 3,
        new Hce600GeoreferenceResult
        {
            Success = true, GeoreferencedPlyPath = plyA, MatchedCameraControls = 6,
            InlierCameraControls = 6, RmsResidual = 0.01, MedianResidual = 0.01,
            Scale = 1.0, HeightApplied = true, VerticalSignKnown = true,
            RmsHeightResidual = 0.02, MedianHeightResidual = 0.02
        }, imagesA);
    Hce600GeoreferencedBlockCatalog.WriteManifest(workspaceB, "task-b/block_0001", 3,
        new Hce600GeoreferenceResult
        {
            Success = true, GeoreferencedPlyPath = plyB, MatchedCameraControls = 6,
            InlierCameraControls = 6, RmsResidual = 0.01, MedianResidual = 0.01,
            Scale = 1.0, HeightApplied = true, VerticalSignKnown = true,
            RmsHeightResidual = 0.02, MedianHeightResidual = 0.02
        }, imagesB);
    byte[] originalA = File.ReadAllBytes(plyA);
    byte[] originalB = File.ReadAllBytes(plyB);
    string output = Path.Combine(sceneRoot, "assembled", "HCE600_UNIFIED_SCENE.ply");
    var options = new Hce600UnifiedSceneAssembler.Options(
        MaxCorrespondenceDistance: 0.25, MaxTranslationCorrection: 0.10,
        MaxRotationDegrees: 0.5, VoxelDeduplicationSize: 0.01,
        MaximumIcpSamples: 1000, MinimumCorrespondences: 100,
        MinimumInlierRatio: 0.10, MaximumIcpRms: 0.05, MaximumOverlapVoxels: 12000);
    var result = Hce600UnifiedSceneAssembler.Assemble(
        new[]
        {
            new Hce600UnifiedSceneAssembler.BlockInput("task-a/block_0001", workspaceA, imagesA),
            new Hce600UnifiedSceneAssembler.BlockInput("task-b/block_0001", workspaceB, imagesB)
        }, output, true, options);
    Require(result.Success && result.InputBlocks == 2 && result.InputVertices == 800,
        "Unified scene assembler must include both QA-approved block clouds.");
    Require(result.IcpReports.Any(x => x.Status == "Accepted" &&
            x.TranslationCorrection > 0.01 && x.TranslationCorrection < 0.03 &&
            x.RotationCorrectionDegrees > 0.05 && x.RotationCorrectionDegrees < 0.2 &&
            x.RmsAfter < x.RmsBefore),
        "Pairwise ICP must recover the small relative translation and rotation and improve seam residual.");
    Require(result.OutputVertices < result.InputVertices && result.RemovedOverlapVoxels > 300,
        "Overlap voxel deduplication must remove duplicate points after ICP alignment.");
    var merged = PlyPointCloudReader.Load(output);
    Require(merged.VertexCount == result.OutputVertices && merged.HasColor,
        "Unified scene must be a readable XYZ/RGB PLY.");
    Require(File.Exists(result.MetadataPath) &&
            File.ReadAllText(result.MetadataPath).Contains("independentAccuracy"),
        "Unified scene metadata must preserve ICP/dedup details and separate VRMS acceptance.");
    Require(File.ReadAllBytes(plyA).SequenceEqual(originalA) &&
            File.ReadAllBytes(plyB).SequenceEqual(originalB),
        "Unified scene assembly must leave all input block PLYs unchanged.");

    bool confirmationRequired = false;
    try
    {
        Hce600UnifiedSceneAssembler.Assemble(
            new[]
            {
                new Hce600UnifiedSceneAssembler.BlockInput("task-a/block_0001", workspaceA, imagesA),
                new Hce600UnifiedSceneAssembler.BlockInput("task-b/block_0001", workspaceB, imagesB)
            }, Path.Combine(sceneRoot, "assembled", "must-not-exist.ply"), false, options);
    }
    catch (InvalidOperationException) { confirmationRequired = true; }
    Require(confirmationRequired, "Unified scene assembly must require explicit common E/N/H context confirmation.");
}

static void TestHce600SelectedBlockBatchSkip(string root)
{
    string outputRoot = Path.Combine(root, "batch-skip-output");
    string runsRoot = Path.Combine(outputRoot, "_SELECTED_BLOCK_RUNS");
    string readyWorkspace = Path.Combine(runsRoot, "task_block_0001");
    string reviewWorkspace = Path.Combine(runsRoot, "task_block_0002");
    Directory.CreateDirectory(Path.Combine(readyWorkspace, "openmvs"));
    Directory.CreateDirectory(Path.Combine(reviewWorkspace, "openmvs"));
    string readyPly = Hce600GeoreferencedBlockCatalog.GetPointCloudPath(readyWorkspace);
    File.WriteAllText(readyPly,
        "ply\ncomment regression fixture above 128 bytes for Resume Guard\nformat ascii 1.0\nelement vertex 3\nproperty float x\nproperty float y\nproperty float z\nend_header\n0 0 0\n1 0 0\n0 1 1\n");
    string[] readyImages = { "a.jpg", "b.jpg", "c.jpg" };
    Hce600GeoreferencedBlockCatalog.WriteManifest(readyWorkspace, "task/block_0001", 3,
        new Hce600GeoreferenceResult
        {
            Success = true, GeoreferencedPlyPath = readyPly, MatchedCameraControls = 6,
            InlierCameraControls = 6, RmsResidual = 0.01, MedianResidual = 0.01,
            Scale = 1.0, HeightApplied = true, VerticalSignKnown = true,
            RmsHeightResidual = 0.02, MedianHeightResidual = 0.02
        }, readyImages);
    string unverifiedDense = Path.Combine(reviewWorkspace, "openmvs", "scene_dense.ply");
    File.WriteAllText(unverifiedDense,
        "ply\ncomment fixture keeps the dense result above the minimum size guard\nformat ascii 1.0\nelement vertex 3\nproperty float x\nproperty float y\nproperty float z\nend_header\n0 0 0\n1 0 0\n0 1 1\n");

    string readyWorkspace4 = Path.Combine(runsRoot, "task_block_0004");
    Directory.CreateDirectory(Path.Combine(readyWorkspace4, "openmvs"));
    string readyPly4 = Hce600GeoreferencedBlockCatalog.GetPointCloudPath(readyWorkspace4);
    File.WriteAllText(readyPly4,
        "ply\ncomment ready block after a failed item; file exceeds Resume Guard threshold\nformat ascii 1.0\nelement vertex 3\nproperty float x\nproperty float y\nproperty float z\nend_header\n0 0 0\n1 0 0\n0 1 1\n");
    string[] readyImages4 = { "j.jpg", "k.jpg", "l.jpg" };
    Hce600GeoreferencedBlockCatalog.WriteManifest(readyWorkspace4, "task/block_0004", 3,
        new Hce600GeoreferenceResult
        {
            Success = true, GeoreferencedPlyPath = readyPly4, MatchedCameraControls = 6,
            InlierCameraControls = 6, RmsResidual = 0.01, MedianResidual = 0.01,
            Scale = 1.0, HeightApplied = true, VerticalSignKnown = true,
            RmsHeightResidual = 0.02, MedianHeightResidual = 0.02
        }, readyImages4);
    var queue = new Hce600QueueState();
    queue.Blocks.Add(new Hce600QueueBlockState
    {
        Key = "task/block_0001", TaskName = "task", BlockName = "block_0001",
        Selected = true, ImagePaths = readyImages.ToList()
    });
    queue.Blocks.Add(new Hce600QueueBlockState
    {
        Key = "task/block_0002", TaskName = "task", BlockName = "block_0002",
        Selected = true, ImagePaths = new List<string> { "d.jpg", "e.jpg", "f.jpg" }
    });
    queue.Blocks.Add(new Hce600QueueBlockState
    {
        Key = "task/block_0003", TaskName = "missing-task", BlockName = "block_0003",
        Selected = true, ImagePaths = new List<string> { "g.jpg", "h.jpg", "i.jpg" }
    });
    queue.Blocks.Add(new Hce600QueueBlockState
    {
        Key = "task/block_0004", TaskName = "task", BlockName = "block_0004",
        Selected = true, ImagePaths = readyImages4.ToList()
    });
    var inspection = new Hce600ResumeArtifactRecovery.InspectionResult(
        Array.Empty<Hce600ResumeArtifactRecovery.RecoveredTask>(), 0, string.Empty);
    Task NeverColmap(string executable, IEnumerable<string> arguments, string workingDirectory,
        string logPath, CancellationToken token) =>
        throw new InvalidOperationException("Batch skip/review test must not start COLMAP.");
    GroundOpenMvsCpuDenseEngine.Result NeverOpenMvs(string binDirectory, string colmapWorkspace,
        string outputDirectory, Action<string>? onProgress, CancellationToken token, string diagnosticContext) =>
        throw new InvalidOperationException("Batch skip/review test must not start OpenMVS.");

    var readyGuard = Hce600SelectedBlockRunner.EvaluateResumeGuard(outputRoot, queue.Blocks[0]);
    Require(readyGuard.Status == "Ready" && readyGuard.Label == "[ГОТОВ]" && !readyGuard.CanRun,
        "UI Resume Guard status must report the same verified-ready result as the batch runner.");
    var reviewGuard = Hce600SelectedBlockRunner.EvaluateResumeGuard(outputRoot, queue.Blocks[1]);
    Require(reviewGuard.Status == "NeedsReview" && reviewGuard.Label == "[ТРЕБУЕТ ПРОВЕРКИ]" && !reviewGuard.CanRun,
        "UI Resume Guard status must flag an existing dense cloud without georeferencing for review.");
    var waitingGuard = Hce600SelectedBlockRunner.EvaluateResumeGuard(outputRoot,
        new Hce600QueueBlockState { Key = "task/block_0005", ImagePaths = new List<string> { "m.jpg", "n.jpg", "o.jpg" } });
    Require(waitingGuard.Status == "Waiting" && waitingGuard.Label == "[ОЖИДАЕТ]" && waitingGuard.CanRun,
        "UI Resume Guard status must show an unprocessed block as waiting, independent of partial-file heuristics.");

    var results = Hce600SelectedBlockRunner.RunSelectedBlocksWithAdaptersAsync(
        inspection, queue, outputRoot, 2, CancellationToken.None, null,
        "fake-colmap", "fake-openmvs", NeverColmap, NeverOpenMvs).GetAwaiter().GetResult();
    Require(results.Count == 4, "Batch runner must report every selected block, including items after an error.");
    Require(results[0].Status == "SkippedReady",
        "A georeferenced block with verified manifest and hash must be skipped.");
    Require(results[1].Status == "NeedsReview" && File.Exists(unverifiedDense),
        "A dense but un-georeferenced block must be preserved and sent to review, not overwritten.");
    Require(results[2].Status == "Failed" && results[3].Status == "SkippedReady",
        "A failed block must be reported and the sequential queue must continue to later blocks.");
    string batchReport = results[0].ReportPath;
    Require(File.Exists(batchReport) &&
        File.ReadAllText(batchReport).Contains("task/block_0003", StringComparison.Ordinal) &&
        File.ReadAllText(batchReport).Contains("task/block_0004", StringComparison.Ordinal),
        "Batch report must be persisted with per-block statuses, including failures and later items.");
    Require(queue.Blocks.All(x => x.Selected),
        "Batch orchestration must not mutate the user's multi-selection.");
}

static void TestPlyPointCloudReader(string root)
{
    Require(PlyPointCloudReader.DefaultMaximumDisplayPoints >= 2_000_000,
        "The 3D PLY viewer must retain a display sample budget of at least two million vertices.");
    string asciiPath = Path.Combine(root, "viewer-ascii.ply");
    File.WriteAllText(asciiPath,
        "ply\nformat ascii 1.0\nelement vertex 3\nproperty float x\nproperty float y\nproperty float z\nproperty uchar red\nproperty uchar green\nproperty uchar blue\nend_header\n" +
        "1 2 3 255 0 0\n4 5 6 0 255 0\n7 8 9 0 0 255\n",
        System.Text.Encoding.ASCII);
    var ascii = PlyPointCloudReader.Load(asciiPath, maximumDisplayPoints: 2);
    Require(ascii.VertexCount == 3 && ascii.DisplayVertices.Count == 2,
        "PLY ASCII reader must report full vertex count and cap display sample.");
    Require(ascii.DisplayStride == 2 && ascii.HasColor,
        "PLY ASCII reader must expose deterministic sampling stride and RGB availability.");
    Require(Math.Abs(ascii.MinX - 1) < 1e-9 && Math.Abs(ascii.MaxZ - 9) < 1e-9,
        "PLY ASCII reader must calculate bounds from all source vertices, not only sampled points.");

    string binaryPath = Path.Combine(root, "viewer-binary.ply");
    using (var stream = File.Create(binaryPath))
    using (var writer = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: false))
    {
        writer.Write(System.Text.Encoding.ASCII.GetBytes(
            "ply\nformat binary_little_endian 1.0\nelement vertex 2\nproperty float x\nproperty float y\nproperty float z\nproperty uchar red\nproperty uchar green\nproperty uchar blue\nend_header\n"));
        writer.Write(10f); writer.Write(20f); writer.Write(30f); writer.Write((byte)12); writer.Write((byte)34); writer.Write((byte)56);
        writer.Write(40f); writer.Write(50f); writer.Write(60f); writer.Write((byte)78); writer.Write((byte)90); writer.Write((byte)123);
    }
    var binary = PlyPointCloudReader.Load(binaryPath);
    Require(binary.VertexCount == 2 && binary.DisplayVertices.Count == 2 && binary.HasColor,
        "PLY binary little-endian reader must load XYZ and RGB vertices.");
    Require(Math.Abs(binary.MinX - 10) < 1e-6 && Math.Abs(binary.MaxY - 50) < 1e-6,
        "PLY binary reader must calculate coordinate bounds.");

    string asciiListPath = Path.Combine(root, "viewer-ascii-list.ply");
    File.WriteAllText(asciiListPath,
        "ply\nformat ascii 1.0\nelement vertex 2\nproperty list uchar int camera_ids\nproperty float x\nproperty float y\nproperty float z\nproperty uchar red\nproperty uchar green\nproperty uchar blue\nproperty list uchar float confidence\nend_header\n" +
        "2 4 9 1 2 3 255 0 0 2 0.25 0.75\n1 7 4 5 6 0 255 0 1 0.5\n",
        System.Text.Encoding.ASCII);
    var asciiList = PlyPointCloudReader.Load(asciiListPath);
    Require(asciiList.VertexCount == 2 && asciiList.HasColor &&
            Math.Abs(asciiList.MinX - 1) < 1e-9 && Math.Abs(asciiList.MaxZ - 6) < 1e-9,
        "PLY ASCII reader must skip variable-length vertex lists before and after XYZ/RGB.");

    string binaryListPath = Path.Combine(root, "viewer-binary-list.ply");
    using (var stream = File.Create(binaryListPath))
    using (var writer = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: false))
    {
        writer.Write(System.Text.Encoding.ASCII.GetBytes(
            "ply\nformat binary_little_endian 1.0\nelement vertex 2\nproperty float x\nproperty list uchar int visibility\nproperty float y\nproperty float z\nproperty uchar red\nproperty uchar green\nproperty uchar blue\nend_header\n"));
        writer.Write(1f); writer.Write((byte)2); writer.Write(101); writer.Write(202); writer.Write(2f); writer.Write(3f); writer.Write((byte)10); writer.Write((byte)20); writer.Write((byte)30);
        writer.Write(4f); writer.Write((byte)1); writer.Write(303); writer.Write(5f); writer.Write(6f); writer.Write((byte)40); writer.Write((byte)50); writer.Write((byte)60);
    }
    var binaryList = PlyPointCloudReader.Load(binaryListPath);
    Require(binaryList.VertexCount == 2 && binaryList.HasColor &&
            Math.Abs(binaryList.MinX - 1) < 1e-6 && Math.Abs(binaryList.MaxY - 5) < 1e-6,
        "PLY binary reader must skip variable-length vertex visibility lists.");
    var streamedAscii = new List<PlyPointCloudReader.Vertex>();
    long streamedAsciiCount = PlyPointCloudReader.ReadVertices(asciiListPath, streamedAscii.Add);
    Require(streamedAsciiCount == 2 && streamedAscii.Count == 2 && streamedAscii[1].G == 255,
        "Streaming PLY reader must return every ASCII vertex and skip list properties.");
    var streamedBinary = new List<PlyPointCloudReader.Vertex>();
    long streamedBinaryCount = PlyPointCloudReader.ReadVertices(binaryListPath, streamedBinary.Add);
    Require(streamedBinaryCount == 2 && streamedBinary.Count == 2 &&
            streamedBinary[0].R == 10 && streamedBinary[1].B == 60,
        "Streaming PLY reader must return every binary vertex and skip list properties.");

    string transformedListPath = Path.Combine(root, "viewer-binary-list-transformed.ply");
    Hce600ColmapGeoreference.TransformPlyCoordinates(
        binaryListPath, transformedListPath,
        point => (point.X + 10, point.Y + 20, point.Z + 30),
        normal => normal);
    var transformedList = PlyPointCloudReader.Load(transformedListPath);
    Require(Math.Abs(transformedList.MinX - 11) < 1e-6 && Math.Abs(transformedList.MaxY - 25) < 1e-6,
        "PLY georeference writer must transform XYZ in records containing variable-length lists.");
    byte[] transformedBytes = File.ReadAllBytes(transformedListPath);
    byte[] headerEnd = System.Text.Encoding.ASCII.GetBytes("end_header\n");
    int dataOffset = -1;
    for (int i = 0; i <= transformedBytes.Length - headerEnd.Length; i++)
    {
        if (transformedBytes.AsSpan(i, headerEnd.Length).SequenceEqual(headerEnd))
        {
            dataOffset = i + headerEnd.Length;
            break;
        }
    }
    Require(dataOffset >= 0 && transformedBytes[dataOffset + 8] == 2 &&
            BitConverter.ToInt32(transformedBytes, dataOffset + 9) == 101 &&
            BitConverter.ToInt32(transformedBytes, dataOffset + 13) == 202,
        "PLY georeference writer must preserve binary list count and visibility payload byte-for-byte.");

    string asciiTransformedPath = Path.Combine(root, "viewer-ascii-list-transformed.ply");
    Hce600ColmapGeoreference.TransformPlyCoordinates(
        asciiListPath, asciiTransformedPath,
        point => (point.X + 10, point.Y + 20, point.Z + 30),
        normal => normal);
    var asciiTransformed = PlyPointCloudReader.Load(asciiTransformedPath);
    string[] transformedRows = File.ReadAllLines(asciiTransformedPath);
    Require(asciiTransformed.HasColor && Math.Abs(asciiTransformed.MinX - 11) < 1e-9 &&
            transformedRows.Any(row => row.Contains("2 4 9 11 22 33 255 0 0 2 0.25 0.75", StringComparison.Ordinal)),
        "ASCII PLY georeference rewrite must transform XYZ and preserve list payloads.");

    // Large local MSK E/N values must not be quantized back to float32 on export.
    string largeCoordinateInput = Path.Combine(root, "large-coordinate-float-input.ply");
    string largeCoordinateOutput = Path.Combine(root, "large-coordinate-float64-output.ply");
    string largeHeader = "ply\nformat binary_little_endian 1.0\nelement vertex 1\n" +
        "property float x\nproperty float y\nproperty float z\nend_header\n";
    using (var stream = File.Create(largeCoordinateInput))
    using (var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: false))
    {
        writer.Write(Encoding.ASCII.GetBytes(largeHeader));
        writer.Write(1.25f); writer.Write(2.5f); writer.Write(3.75f);
    }
    string sim3TransformPath = Path.Combine(root, "colmap-sim3-transform.txt");
    string sim3PlyPath = Path.Combine(root, "colmap-sim3-transformed.ply");
    File.WriteAllText(sim3TransformPath, "2 1 0 0 0 10 20 30", Encoding.ASCII);
    Hce600ColmapGeoreference.TransformPlyWithColmapSim3(
        largeCoordinateInput, sim3PlyPath, sim3TransformPath);
    var sim3Vertices = new List<PlyPointCloudReader.Vertex>();
    PlyPointCloudReader.ReadVertices(sim3PlyPath, sim3Vertices.Add);
    Require(sim3Vertices.Count == 1 &&
            Math.Abs(sim3Vertices[0].X - 12.5) < 1e-8 &&
            Math.Abs(sim3Vertices[0].Y - 25.0) < 1e-8 &&
            Math.Abs(sim3Vertices[0].Z - 37.5) < 1e-8,
        "COLMAP Sim3 transform file must apply scale and translation to the preserved local dense PLY.");

    const double largeE = 400000.123456789;
    const double largeN = 4700000.987654321;
    const double largeH = 125.123456789;
    Hce600ColmapGeoreference.TransformPlyCoordinates(
        largeCoordinateInput, largeCoordinateOutput,
        _ => (largeE, largeN, largeH), normal => normal);
    string largeOutputText = File.ReadAllText(largeCoordinateOutput, Encoding.ASCII);
    Require(largeOutputText.Contains("property double x") &&
            largeOutputText.Contains("property double y") &&
            largeOutputText.Contains("property double z"),
        "Georeferenced PLY must promote all XYZ properties to float64.");
    var largeVertices = new List<PlyPointCloudReader.Vertex>();
    PlyPointCloudReader.ReadVertices(largeCoordinateOutput, largeVertices.Add);
    Require(largeVertices.Count == 1 &&
            Math.Abs(largeVertices[0].X - largeE) < 1e-8 &&
            Math.Abs(largeVertices[0].Y - largeN) < 1e-8 &&
            Math.Abs(largeVertices[0].Z - largeH) < 1e-8,
        "Large MSK E/N/H coordinates must retain sub-micrometre double precision in binary PLY.");

    string truncatedPath = Path.Combine(root, "viewer-truncated.ply");
    File.WriteAllBytes(truncatedPath, System.Text.Encoding.ASCII.GetBytes(
        "ply\nformat binary_little_endian 1.0\nelement vertex 1\nproperty float x\nproperty float y\nproperty float z\nend_header\n"));
    bool rejected = false;
    try { _ = PlyPointCloudReader.Load(truncatedPath); }
    catch (EndOfStreamException) { rejected = true; }
    Require(rejected, "PLY reader must reject truncated binary vertex data.");
}

static void TestHce600StitchOutputRootResolution(string root)
{
    string source = Path.Combine(root, "source-export");
    Directory.CreateDirectory(source);
    string results = Path.Combine(root, "source-export_ExpertNormCAD_Results");
    string stitch = Path.Combine(results, "HCE600_Stitch_Current");
    string graph = Path.Combine(stitch, "_IMAGE_TASK_GRAPH");
    Directory.CreateDirectory(graph);

    Require(Hce600ResumeArtifactRecovery.ResolveStitchOutputRoot(stitch) == Path.GetFullPath(stitch),
        "Output-root resolver must accept HCE600_Stitch_Current directly.");
    Require(Hce600ResumeArtifactRecovery.ResolveStitchOutputRoot(results) == Path.GetFullPath(stitch),
        "Output-root resolver must accept the parent results folder.");
    Require(Hce600ResumeArtifactRecovery.ResolveStitchOutputRoot(source) == Path.GetFullPath(stitch),
        "Output-root resolver must preserve legacy source-export folder selection.");
    Require(Hce600ResumeArtifactRecovery.ResolveStitchOutputRoot(graph) == Path.GetFullPath(stitch),
        "Output-root resolver must accept the graph folder directly.");
}

static void TestHce600ResumeArtifactRecovery(string root)
{
    string graph = Path.Combine(root, "resume-artifact-recovery");
    string source = Path.Combine(graph, "source-task");
    string dbRoot = Path.Combine(graph, "task-databases");
    Directory.CreateDirectory(source);
    Directory.CreateDirectory(dbRoot);

    string[] names = { "frame 01.jpg", "nested/frame_02.jpg", "frame_03.jpg", "frame_04.jpg" };
    foreach (string name in names)
    {
        string path = Path.Combine(source, name.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var fixtureImage = new Mat(24, 32, MatType.CV_8UC3, new Scalar(80, 120, 160));
        Require(Cv2.ImWrite(path, fixtureImage),
            "Resume artifact fixture must create decodable JPGs now that default intake rejects corrupt images.");
    }

    // Default-OFF intake still requires valid, non-zero E/N/H for every source frame.
    // Supply a realistic sidecar so this recovery integration fixture tests resume orchestration,
    // not the separate invalid-coordinate rejection path.
    File.WriteAllText(Path.Combine(source, "posFile_NE.txt"),
        "ImgName,Northing,Easting,Elevation,Yaw\n" +
        "frame 01.jpg,200,100,10,5\n" +
        "frame_02.jpg,200.5,100.5,10,5\n" +
        "frame_03.jpg,201,101,10,5\n" +
        "frame_04.jpg,201.5,101.5,10,5\n", new UTF8Encoding(false));

    string taskId = "task_01";
    string[] virtualNames = { "task_01/frame%2001.jpg", "task_01/nested/frame_02.jpg", "task_01/frame_03.jpg", "task_01/frame_04.jpg" };
    File.WriteAllLines(Path.Combine(graph, taskId + "-images.txt"), virtualNames);
    File.WriteAllText(Path.Combine(graph, taskId + "-manifest.json"),
        System.Text.Json.JsonSerializer.Serialize(new
        {
            task = "Task A", taskId, sourceDirectory = source, isMedia = false,
            imageCount = 4, virtualImageRoot = "images/task_01"
        }));

    foreach (string database in new[] { Path.Combine(dbRoot, taskId + ".db"), Path.Combine(graph, "database.db") })
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = database, Mode = SqliteOpenMode.ReadWriteCreate }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"
CREATE TABLE rigs(rig_id INTEGER PRIMARY KEY AUTOINCREMENT, ref_sensor_id INTEGER NOT NULL, ref_sensor_type INTEGER NOT NULL);
CREATE TABLE rig_sensors(rig_id INTEGER NOT NULL, sensor_id INTEGER NOT NULL, sensor_type INTEGER NOT NULL, sensor_from_rig BLOB);
CREATE TABLE cameras(camera_id INTEGER PRIMARY KEY AUTOINCREMENT, model INTEGER NOT NULL, width INTEGER NOT NULL, height INTEGER NOT NULL, params BLOB, prior_focal_length INTEGER NOT NULL);
CREATE TABLE frames(frame_id INTEGER PRIMARY KEY AUTOINCREMENT, rig_id INTEGER NOT NULL);
CREATE TABLE frame_data(frame_id INTEGER NOT NULL, data_id INTEGER NOT NULL, sensor_id INTEGER NOT NULL, sensor_type INTEGER NOT NULL);
CREATE TABLE images(image_id INTEGER PRIMARY KEY, name TEXT NOT NULL, camera_id INTEGER NOT NULL);
CREATE TABLE keypoints(image_id INTEGER PRIMARY KEY, rows INTEGER NOT NULL, cols INTEGER NOT NULL, data BLOB);
CREATE TABLE descriptors(image_id INTEGER PRIMARY KEY, rows INTEGER NOT NULL, cols INTEGER NOT NULL, data BLOB);
CREATE TABLE matches(pair_id INTEGER PRIMARY KEY, rows INTEGER NOT NULL, cols INTEGER NOT NULL, data BLOB);
CREATE TABLE two_view_geometries(pair_id INTEGER PRIMARY KEY, rows INTEGER NOT NULL, cols INTEGER NOT NULL, data BLOB, config INTEGER NOT NULL, F BLOB, E BLOB, H BLOB, qvec BLOB, tvec BLOB);
CREATE TABLE pose_priors(pose_prior_id INTEGER PRIMARY KEY NOT NULL,corr_data_id INTEGER NOT NULL,corr_sensor_id INTEGER NOT NULL,corr_sensor_type INTEGER NOT NULL,position BLOB,position_covariance BLOB,gravity BLOB,coordinate_system INTEGER NOT NULL);
CREATE UNIQUE INDEX pose_prior_data_assignment ON pose_priors(corr_data_id,corr_sensor_id,corr_sensor_type);
INSERT INTO rigs(rig_id,ref_sensor_id,ref_sensor_type) VALUES(1,1,0);
INSERT INTO rig_sensors(rig_id,sensor_id,sensor_type,sensor_from_rig) VALUES(1,1,0,NULL);
INSERT INTO cameras(camera_id,model,width,height,params,prior_focal_length) VALUES(1,0,1600,1200,zeroblob(24),1);
INSERT INTO frames(frame_id,rig_id) VALUES(1,1),(2,1),(3,1),(4,1);
INSERT INTO frame_data(frame_id,data_id,sensor_id,sensor_type) VALUES(1,1,1,0),(2,2,1,0),(3,3,1,0),(4,4,1,0);
INSERT INTO images(image_id,name,camera_id) VALUES(1,'task_01/frame%2001.jpg',1),(2,'task_01/nested/frame_02.jpg',1),(3,'task_01/frame_03.jpg',1),(4,'task_01/frame_04.jpg',1);
INSERT INTO keypoints(image_id,rows,cols) VALUES(1,10,2),(2,10,2),(3,10,2),(4,10,2);
INSERT INTO descriptors(image_id,rows,cols) VALUES(1,10,128),(2,10,128),(3,10,128),(4,10,128);
INSERT INTO matches(pair_id,rows,cols) VALUES(2147483649,20,2);
INSERT INTO two_view_geometries(pair_id,rows,cols,config) VALUES(2147483649,7,2,2);
INSERT INTO pose_priors(pose_prior_id,corr_data_id,corr_sensor_id,corr_sensor_type,coordinate_system) VALUES(1,1,1,1,0);";
        command.ExecuteNonQuery();
    }

    string commonDb = Path.Combine(graph, "database.db");
    string graphQaPath = Path.Combine(graph, "HCE600_INTER_TASK_GRAPH_QA.json");
    string edgesPath = Path.Combine(graph, "HCE600_INTER_TASK_VERIFIED_EDGES.csv");
    string componentsPath = Path.Combine(graph, "HCE600_INTER_TASK_COMPONENTS.csv");
    string candidatesPath = Path.Combine(graph, "HCE600_INTER_TASK_CANDIDATE_PAIRS.csv");
    File.WriteAllText(graphQaPath, System.Text.Json.JsonSerializer.Serialize(new
    {
        status = "PARTIAL", discoveredTaskCount = 1, commonDatabase = commonDb,
        // The production QA writer may persist artifact paths relative to _IMAGE_TASK_GRAPH.
        candidatePairsFile = "pairs.txt",
        verifiedEdgesFile = edgesPath, componentsFile = componentsPath
    }));
    File.WriteAllText(Path.Combine(graph, "pairs.txt"), "legacy candidate pairs\n");
    File.WriteAllText(edgesPath, "TaskA,TaskB,Accepted\n");
    File.WriteAllText(componentsPath, "Task,Component\n");
    File.WriteAllText(candidatesPath, "TaskA,ImageA,TaskB,ImageB\n");
    long beforeLength = new FileInfo(commonDb).Length;
    DateTime beforeWriteUtc = File.GetLastWriteTimeUtc(commonDb);
    var inspectionProgress = new List<string>();
    var result = Hce600ResumeArtifactRecovery.Inspect(graph, inspectionProgress.Add);
    Require(inspectionProgress.Any(x => x.Contains("task_01.db", StringComparison.Ordinal)) &&
        inspectionProgress.Any(x => x.Contains("database.db", StringComparison.Ordinal)) &&
        inspectionProgress.Any(x => x.Contains("preflight завершён", StringComparison.OrdinalIgnoreCase)),
        "Read-only preflight must report task/common database progress and completion.");
    Require(result.Tasks.Count == 1 && result.TotalImages == 4,
        "Resume artifact recovery must inventory the complete task image set.");
    Require(result.Tasks[0].ImagePaths[0].EndsWith("frame 01.jpg", StringComparison.Ordinal) &&
        result.Tasks[0].ImagePaths[1].EndsWith(Path.Combine("nested", "frame_02.jpg"), StringComparison.Ordinal) &&
        result.Tasks[0].ImagePaths[2].EndsWith("frame_03.jpg", StringComparison.Ordinal),
        "Resume recovery must preserve the saved image-list order and decode escaped path segments.");
    Require(new FileInfo(commonDb).Length == beforeLength && File.GetLastWriteTimeUtc(commonDb) == beforeWriteUtc,
        "Read-only resume inspection must not modify the merged COLMAP database.");

    var freshQueue = Hce600ResumeArtifactRecovery.CreateFreshBlockQueue(result, 20, 3);
    Require(freshQueue.Blocks.Count == 1 && freshQueue.Blocks[0].ImagePaths.Count == 4,
        "Fresh resume queue must use the verified image list and not invent old block boundaries.");
    Require(freshQueue.Blocks[0].CurrentStage == Hce600ResumeStage.Matching &&
        freshQueue.Blocks[0].LastCompletedStage == Hce600ResumeStage.FeatureExtraction &&
        freshQueue.Blocks[0].RecoveredFromArtifacts,
        "Recovered blocks must reuse existing features but still run intra-task matching.");

    // A selected-block integration pass with deterministic process adapters exercises the
    // real isolation/copy/queue/command orchestration without invoking photogrammetry on CI data.
    string runnerOutput = Path.Combine(Path.GetDirectoryName(graph)!, "selected-runner-output");
    var originalTaskDb = Path.Combine(dbRoot, taskId + ".db");
    long taskDbLengthBefore = new FileInfo(originalTaskDb).Length;
    DateTime taskDbWriteBefore = File.GetLastWriteTimeUtc(originalTaskDb);
    var stageNames = new List<string>();
    Hce600SelectedBlockRunner.ColmapStageRunner fakeColmap = async (exe, args, cwd, log, token) =>
    {
        token.ThrowIfCancellationRequested();
        string[] values = args.ToArray();
        string stage = values[0];
        stageNames.Add(stage);
        if (stage == "exhaustive_matcher")
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = values[Array.IndexOf(values, "--database_path") + 1], Mode = SqliteOpenMode.ReadOnly }.ToString());
            db.Open();
            using var count = db.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM images;";
            Require(Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture) == 4,
                "Matcher adapter must receive the four-image isolated database.");
        }
        else if (stage is "pose_prior_mapper" or "mapper")
        {
            string outputPath = values[Array.IndexOf(values, "--output_path") + 1];
            string modelPath = Path.Combine(outputPath, "0");
            WriteSyntheticSparseModel(modelPath, 4, 30, 0.5);
        }
        else if (stage == "model_converter")
        {
            string outputPath = values[Array.IndexOf(values, "--output_path") + 1];
            Directory.CreateDirectory(outputPath);
            File.WriteAllText(Path.Combine(outputPath, "images.txt"), "# synthetic model with no pose sidecar in this isolation fixture\n");
        }
        else if (stage == "image_undistorter")
        {
            string sourceImages = values[Array.IndexOf(values, "--image_path") + 1];
            string outputPath = values[Array.IndexOf(values, "--output_path") + 1];
            string targetImages = Path.Combine(outputPath, "images");
            Directory.CreateDirectory(targetImages);
            foreach (string file in Directory.GetFiles(sourceImages, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(sourceImages, file);
                string target = Path.Combine(targetImages, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
        }
        await File.WriteAllTextAsync(log, "fake stage completed", token);
    };
    int openMvsCalls = 0;
    Hce600SelectedBlockRunner.OpenMvsStageRunner fakeOpenMvs = (bin, denseWorkspace, outputDirectory, onProgress, token, context) =>
    {
        openMvsCalls++;
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(outputDirectory);
        string ply = Path.Combine(outputDirectory, "scene_dense.ply");
        File.WriteAllText(ply, "ply\nformat ascii 1.0\ncomment synthetic regression fixture padded beyond readiness threshold\nelement vertex 1\nproperty float x\nproperty float y\nproperty float z\nend_header\n0 0 0\n");
        return new ExpertNormCAD.Engines.GroundOpenMvsCpuDenseEngine.Result(
            true, "fake CPU dense pass", Path.Combine(outputDirectory, "scene.mvs"), ply,
            1, false, Path.Combine(outputDirectory, "logs"), "test adapter");
    };
    string selectedWorkspaceName = freshQueue.Blocks[0].Key.Replace('/', '_');
    foreach (char invalid in Path.GetInvalidFileNameChars())
        selectedWorkspaceName = selectedWorkspaceName.Replace(invalid, '_');
    string incompleteWorkspace = Path.Combine(runnerOutput, "_SELECTED_BLOCK_RUNS", selectedWorkspaceName);
    Directory.CreateDirectory(Path.Combine(incompleteWorkspace, "logs"));
    string staleMarker = Path.Combine(incompleteWorkspace, "logs", "old-matching.log");
    File.WriteAllText(staleMarker, "interrupted previous attempt");
    bool sparseCompletenessRejected = false;
    try
    {
        Hce600SelectedBlockRunner.RunWithAdaptersAsync(
            result, freshQueue, freshQueue.Blocks[0].Key, runnerOutput, 1, CancellationToken.None,
            null, "fake-colmap", "fake-openmvs", fakeColmap, fakeOpenMvs).GetAwaiter().GetResult();
    }
    catch (InvalidDataException ex) when (ex.Message.Contains("at least 15", StringComparison.OrdinalIgnoreCase))
    {
        sparseCompletenessRejected = true;
    }
    Require(!File.Exists(staleMarker),
        "An incomplete selected-block workspace without a ready scene_dense.ply must be replaced before retry.");
    Require(sparseCompletenessRejected &&
        stageNames.SequenceEqual(new[] { "sequential_matcher", "exhaustive_matcher", "pose_prior_mapper" }) && openMvsCalls == 0,
        "Selected-block recovery must run pose_prior_mapper first, and a sparse model below the 15-image minimum must stop before model conversion, undistortion and OpenMVS.");
    Require(File.Exists(Path.Combine(incompleteWorkspace, "HCE600_SPARSE_MODEL_QA.json")),
        "Sparse completeness rejection must persist a machine-readable QA report.");
    Require(Directory.GetFiles(Path.Combine(incompleteWorkspace, "images"), "*", SearchOption.AllDirectories).Length == 4,
        "Selected-block workspace must contain only the selected block's copied images.");
    string protectedPly = Path.Combine(incompleteWorkspace, "openmvs", "scene_dense.ply");
    Directory.CreateDirectory(Path.GetDirectoryName(protectedPly)!);
    File.WriteAllText(protectedPly, "ply\nformat ascii 1.0\nelement vertex 1\nproperty float x\nproperty float y\nproperty float z\nend_header\n0 0 0\n" + new string(' ', 160));
    bool completedWorkspaceProtected = false;
    try
    {
        Hce600SelectedBlockRunner.RunWithAdaptersAsync(
            result, freshQueue, freshQueue.Blocks[0].Key, runnerOutput, 1, CancellationToken.None,
            null, "fake-colmap", "fake-openmvs", fakeColmap, fakeOpenMvs).GetAwaiter().GetResult();
    }
    catch (IOException ex) when (ex.Message.Contains("ready scene_dense.ply", StringComparison.OrdinalIgnoreCase))
    {
        completedWorkspaceProtected = true;
    }
    Require(completedWorkspaceProtected,
        "A selected-block workspace containing a ready scene_dense.ply must never be overwritten.");
    Require(new FileInfo(originalTaskDb).Length == taskDbLengthBefore &&
        File.GetLastWriteTimeUtc(originalTaskDb) == taskDbWriteBefore &&
        new FileInfo(commonDb).Length == beforeLength && File.GetLastWriteTimeUtc(commonDb) == beforeWriteUtc,
        "Selected-block orchestration must preserve original task and common databases.");

    string rejectedOutput = Path.Combine(Path.GetDirectoryName(graph)!, "unchecked-block-output");
    freshQueue.Blocks[0].Selected = false;
    bool uncheckedRejected = false;
    try
    {
        Hce600SelectedBlockRunner.RunWithAdaptersAsync(result, freshQueue, freshQueue.Blocks[0].Key,
            rejectedOutput, 1, CancellationToken.None, null, "fake-colmap", "fake-openmvs",
            fakeColmap, fakeOpenMvs).GetAwaiter().GetResult();
    }
    catch (InvalidOperationException) { uncheckedRejected = true; }
    Require(uncheckedRejected && !Directory.Exists(rejectedOutput),
        "An unchecked block must be rejected before creating any workspace.");
    freshQueue.Blocks[0].Selected = true;
    Require(new FileInfo(commonDb).Length == beforeLength && File.GetLastWriteTimeUtc(commonDb) == beforeWriteUtc,
        "Building an in-memory queue must not modify the merged COLMAP database.");

    string isolatedDb = Path.Combine(graph, "isolated-block", "database.db");
    string createdDb = Hce600ResumeArtifactRecovery.CreateIsolatedBlockDatabase(
        result, taskId, result.Tasks[0].ImagePaths.Take(3).ToArray(), isolatedDb);
    Require(File.Exists(createdDb), "An isolated per-block COLMAP database must be created.");
    using (var isolated = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = createdDb, Mode = SqliteOpenMode.ReadOnly }.ToString()))
    {
        isolated.Open();
        using var count = isolated.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM images;";
        Require(Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture) == 3,
            "The isolated block database must contain only the selected images.");
        count.CommandText = "SELECT COUNT(*) FROM keypoints;";
        Require(Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture) == 3,
            "The isolated block must retain selected-image keypoints.");
        count.CommandText = "SELECT COUNT(*) FROM descriptors;";
        Require(Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture) == 3,
            "The isolated block must retain selected-image descriptors.");
        count.CommandText = "SELECT COUNT(*) FROM pose_priors;";
        Require(Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture) == 0,
            "The standard-mapper isolated block must clear COLMAP 4.1.1 pose_priors without image_id filtering.");
        count.CommandText = "SELECT COUNT(*) FROM matches;";
        Require(Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture) == 0,
            "The isolated block must clear pair_id-keyed matches.");
        count.CommandText = "SELECT COUNT(*) FROM two_view_geometries;";
        Require(Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture) == 0,
            "The isolated block must clear pair_id-keyed two-view geometries.");
        count.CommandText = "SELECT COUNT(*) FROM frames;";
        Require(Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture) == 3,
            "COLMAP 4.1.1 isolated DB must prune frames belonging only to removed images.");
        count.CommandText = "SELECT COUNT(*) FROM frame_data WHERE sensor_type=0;";
        Require(Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture) == 3,
            "COLMAP 4.1.1 frame_data must retain exactly the selected camera-image links.");
        count.CommandText = "SELECT COUNT(*) FROM rigs;";
        Require(Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture) == 1,
            "A rig still referenced by selected frames must be retained.");
        count.CommandText = "SELECT COUNT(*) FROM cameras WHERE prior_focal_length=1;";
        Require(Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture) == 1,
            "Camera calibration and prior_focal_length must remain unchanged in the isolated clone.");
        Require(File.Exists(Path.Combine(Path.GetDirectoryName(createdDb)!, "HCE600_SELECTED_BLOCK_DATABASE_QA.json")),
            "The isolated database must emit its COLMAP 4.1.1 schema/camera QA report.");
    }
    using (var original = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = Path.Combine(dbRoot, taskId + ".db"), Mode = SqliteOpenMode.ReadOnly }.ToString()))
    {
        original.Open();
        using var count = original.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM images;";
        Require(Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture) == 4,
            "Creating an isolated block database must preserve all original task database images.");
        count.CommandText = "SELECT COUNT(*) FROM pose_priors;";
        Require(Convert.ToInt32(count.ExecuteScalar(), CultureInfo.InvariantCulture) == 1,
            "Creating an isolated block database must preserve original task database pose priors.");
    }

    File.WriteAllLines(Path.Combine(graph, taskId + "-images.txt"), new[] { virtualNames[0] });
    bool rejected = false;
    try { Hce600ResumeArtifactRecovery.Inspect(graph); }
    catch (InvalidDataException) { rejected = true; }
    Require(rejected, "Resume recovery must fail closed when manifest and saved image-list counts disagree.");
}

static void TestHce600ResumeQueueStore(string root)
{
    string queueDirectory = Path.Combine(root, "resume-queue");
    string manifest = ExpertNormCAD.Core.Hce600ResumeQueueStore.GetDefaultPath(queueDirectory);
    var state = ExpertNormCAD.Core.Hce600ResumeQueueStore.LoadOrCreate(manifest);
    state.TaskImagePaths["TaskA"] = new List<string> { "Images/frame_001.jpg", "Images/frame_002.jpg", "Images/frame_003.jpg" };
    var blockState = ExpertNormCAD.Core.Hce600ResumeQueueStore.Upsert(
        state, "TaskA/block_0001", "TaskA", "block_0001", "fingerprint-1");
    blockState.Selected = false;
    blockState.Status = Hce600QueueBlockStatus.Interrupted;
    blockState.CurrentStage = Hce600ResumeStage.Densification;
    blockState.LastCompletedStage = Hce600ResumeStage.OpenMvsImport;
    blockState.Error = "cancelled";
    blockState.ImagePaths.Add("Images/frame_001.jpg");
    ExpertNormCAD.Core.Hce600ResumeQueueStore.SetAllSelected(state, true);
    ExpertNormCAD.Core.Hce600ResumeQueueStore.SetSelected(state, "TaskA/block_0001", false);
    Require(ExpertNormCAD.Core.Hce600ResumeQueueStore.GetSelectedBlocks(state).Count == 0,
        "Batch selection controls did not preserve the unchecked state.");
    ExpertNormCAD.Core.Hce600ResumeQueueStore.SaveAtomic(manifest, state);

    var restored = ExpertNormCAD.Core.Hce600ResumeQueueStore.LoadOrCreate(manifest);
    Require(restored.Blocks.Count == 1 &&
            !restored.Blocks[0].Selected &&
            restored.Blocks[0].Status == Hce600QueueBlockStatus.Interrupted &&
            restored.Blocks[0].CurrentStage == Hce600ResumeStage.Densification &&
            restored.Blocks[0].LastCompletedStage == Hce600ResumeStage.OpenMvsImport &&
            restored.Blocks[0].ImagePaths.SequenceEqual(new[] { "Images/frame_001.jpg" }) &&
            restored.TaskImagePaths.TryGetValue("TaskA", out var restoredTaskImages) &&
            restoredTaskImages.SequenceEqual(new[] { "Images/frame_001.jpg", "Images/frame_002.jpg", "Images/frame_003.jpg" }),
        "Persistent HCE600 queue state did not survive reload.");

    bool fullRunRejected = false;
    try { Hce600BlockStitchEngine.ValidateQueueManifestMode(manifest, resumeOnly: false); }
    catch (InvalidOperationException) { fullRunRejected = true; }
    Require(fullRunRejected,
        "An existing queue-state.json must block ordinary full-run replanning.");
    Hce600BlockStitchEngine.ValidateQueueManifestMode(manifest, resumeOnly: true);
    var afterGuard = Hce600ResumeQueueStore.LoadOrCreate(manifest);
    Require(afterGuard.Blocks.Count == restored.Blocks.Count &&
            afterGuard.TaskImagePaths["TaskA"].SequenceEqual(restored.TaskImagePaths["TaskA"]),
        "Manifest mode guard must not mutate saved block identities or image lists.");

    string block = Path.Combine(root, "resume-block");
    string openMvs = Path.Combine(block, "openmvs");
    string workspaceImages = Path.Combine(block, "colmap_dense", "images", "nested");
    string workspaceSparse = Path.Combine(block, "colmap_dense", "sparse", "0");
    Directory.CreateDirectory(openMvs);
    Directory.CreateDirectory(workspaceImages);
    Directory.CreateDirectory(workspaceSparse);
    File.WriteAllBytes(Path.Combine(workspaceImages, "frame.jpg"), new byte[] { 1, 2, 3 });
    File.WriteAllBytes(Path.Combine(workspaceSparse, "cameras.bin"), new byte[32]);
    File.WriteAllBytes(Path.Combine(workspaceSparse, "images.bin"), new byte[64]);
    File.WriteAllBytes(Path.Combine(workspaceSparse, "points3D.bin"), new byte[64]);
    File.WriteAllBytes(Path.Combine(openMvs, "scene.mvs"), new byte[512]);

    var sceneInventory = ExpertNormCAD.Core.Hce600ResumeQueueStore.InspectBlock(block);
    Require(sceneInventory.Disposition == Hce600ResumeDisposition.DensifyFromScene &&
            sceneInventory.UndistortedImageCount == 1,
        "A validated OpenMVS scene with nested undistorted images must resume at densification.");

    string densePly = Path.Combine(openMvs, "scene_dense.ply");
    string plyHeader = "ply\nformat ascii 1.0\nelement vertex 1\nproperty float x\nproperty float y\nproperty float z\nend_header\n0 0 0\n";
    File.WriteAllText(densePly, plyHeader + new string(' ', Math.Max(0, 160 - plyHeader.Length)));
    var denseInventory = ExpertNormCAD.Core.Hce600ResumeQueueStore.InspectBlock(block);
    Require(denseInventory.Disposition == Hce600ResumeDisposition.SkipCompletedDense,
        "A structurally valid dense PLY must be skipped on resume.");

    string sparseOnlyBlock = Path.Combine(root, "resume-sparse-only");
    string sparseModel = Path.Combine(sparseOnlyBlock, "sparse", "0");
    Directory.CreateDirectory(sparseModel);
    File.WriteAllBytes(Path.Combine(sparseModel, "cameras.bin"), new byte[32]);
    File.WriteAllBytes(Path.Combine(sparseModel, "images.bin"), new byte[64]);
    File.WriteAllBytes(Path.Combine(sparseModel, "points3D.bin"), new byte[64]);
    var sparseInventory = ExpertNormCAD.Core.Hce600ResumeQueueStore.InspectBlock(sparseOnlyBlock);
    Require(sparseInventory.Disposition == Hce600ResumeDisposition.UndistortThenImportAndDensify,
        "A valid sparse model without undistorted images must resume after mapper, not restart SfM.");

    Require(File.Exists(Path.Combine(openMvs, "scene.mvs")) &&
            File.Exists(Path.Combine(workspaceSparse, "images.bin")),
        "Resume inventory must never delete source artifacts.");

    string incomplete = Path.Combine(root, "resume-incomplete-sparse");
    string incompleteModel = Path.Combine(incomplete, "sparse", "0");
    Directory.CreateDirectory(incompleteModel);
    File.WriteAllBytes(Path.Combine(incompleteModel, "cameras.bin"), new byte[32]);
    File.WriteAllBytes(Path.Combine(incompleteModel, "images.bin"), new byte[64]);
    var incompleteInventory = ExpertNormCAD.Core.Hce600ResumeQueueStore.InspectBlock(incomplete);
    Require(incompleteInventory.Disposition == Hce600ResumeDisposition.IncompleteWorkspace,
        "An incomplete sparse model must be retained and must not trigger destructive full SfM.");
}

static void TestLegacyDxfPolylineVertex(string root)
{
    string path = Path.Combine(root, "legacy-polyline-vertex.dxf");
    string dxf =
        "0\nSECTION\n2\nENTITIES\n" +
        // Closed 3D legacy POLYLINE: three VERTEX records, with a non-zero Z on each.
        "0\nPOLYLINE\n8\nOLD_3D_CLOSED\n70\n9\n10\n0\n20\n0\n30\n0\n" +
        "0\nVERTEX\n8\nOLD_3D_CLOSED\n70\n32\n10\n10\n20\n20\n30\n1.25\n" +
        "0\nVERTEX\n8\nOLD_3D_CLOSED\n70\n32\n10\n11\n20\n20\n30\n2.5\n" +
        "0\nVERTEX\n8\nOLD_3D_CLOSED\n70\n32\n10\n11\n20\n21\n30\n3.75\n" +
        "0\nSEQEND\n8\nOLD_3D_CLOSED\n" +
        // Open 2D legacy POLYLINE: absent Z must remain marked as implicit.
        "0\nPOLYLINE\n8\nOLD_2D_OPEN\n70\n0\n10\n0\n20\n0\n" +
        "0\nVERTEX\n8\nOLD_2D_OPEN\n70\n0\n10\n1\n20\n2\n" +
        "0\nVERTEX\n8\nOLD_2D_OPEN\n70\n0\n10\n3\n20\n4\n" +
        "0\nSEQEND\n8\nOLD_2D_OPEN\n" +
        "0\nENDSEC\n0\nEOF\n";
    File.WriteAllText(path, dxf, new System.Text.UTF8Encoding(false));
    byte[] before = File.ReadAllBytes(path);
    var project = new UnifiedProjectModel();
    int count = ExpertNormCAD.Engines.FastDxfReader.Read(
        path, project,
        layer => ("CAD", false),
        _ => "Не определён");
    Require(count == 2 && project.CadEntities.Count == 2,
        "Legacy POLYLINE/VERTEX entities were not imported as two independent features.");
    var closed = project.CadEntities[0];
    Require(closed.IsClosed && closed.Points.Count == 4 &&
            closed.Points[0] == closed.Points[^1],
        "Closed legacy POLYLINE must retain its closure flag and closing segment.");
    Require(closed.PointZ.Count == 4 &&
            Math.Abs(closed.PointZ[0] - 1.25) < 1e-9 &&
            Math.Abs(closed.PointZ[1] - 2.5) < 1e-9 &&
            Math.Abs(closed.PointZ[2] - 3.75) < 1e-9 &&
            closed.PointZIsExplicit.Take(3).All(x => x),
        "Legacy 3D VERTEX Z values or explicit-Z markers were not preserved.");
    var open = project.CadEntities[1];
    Require(!open.IsClosed && open.Points.Count == 2 &&
            open.PointZ.Count == 2 && open.PointZIsExplicit.All(x => !x),
        "Open legacy 2D POLYLINE must remain open and retain missing-Z markers.");
    Require(before.SequenceEqual(File.ReadAllBytes(path)),
        "Legacy DXF import must not modify its source file.");
}

static void TestHce600GroundPointDiscovery(string root)
{
    string task = Path.Combine(root, "ground-point-discovery");
    Directory.CreateDirectory(task);
    File.WriteAllText(Path.Combine(task, "survey_points.csv"),
        "PointID,Easting,Northing,Elevation,Code,HRMS_m,VRMS_cm\n" +
        "G-01,140001.25,357001.50,82.375,GROUND,0.05,9.9\n" +
        "G-02,140002.25,357002.50,82.475,GROUND,0.08,5.0\n" +
        "G-03,140003.25,357003.50,82.575,GROUND,0.04,10.0\n" +
        "C-01,140004.25,357004.50,82.675,CHECK,0.02,2.0\n" +
        "C-02,140006.25,357006.50,82.875,CHECK,0.09,15.0\n" +
        "U-01,140005.25,357005.50,82.775,OTHER,0.02,2.0\n");
    File.WriteAllText(Path.Combine(task, "posFile_NE.txt"),
        "ImgName,Easting,Northing,Elevation\nframe.jpg,140000,357000,82\n");

    var result = Hce600GroundPointDiscovery.Scan(task);
    Require(result.Files.Count == 1, "Only a candidate survey-point sidecar should be discovered; image pose sidecars must be excluded.");
    var file = result.Files[0];
    Require(file.PointCount == 6 && file.GroundLabelCount == 3 &&
            file.CheckPointLabelCount == 2 && file.UnknownLabelCount == 1,
        "Ground/check/unknown point labels were not counted correctly.");
    Require(file.Status == "READY_STRUCTURED_POINTS" && file.AcceptedGroundPointCount == 1 &&
            file.AcceptedCheckPointCount == 2 && result.Status == "READY_STRUCTURED_POINTS" &&
            result.GroundPoints.Count == 1 && result.CheckPoints.Count == 2,
        "Only explicitly classified ground points passing both accuracy thresholds should become structured anchors.");

    var independentCheck = result.CheckPoints.Single(p => p.Id == "C-02");
    Require(Math.Abs(independentCheck.Easting - 140006.25) < 1e-9 &&
            Math.Abs(independentCheck.GroundElevation - 82.875) < 1e-9 &&
            Math.Abs(independentCheck.VrmsMeters - 0.15) < 1e-12 &&
            !independentCheck.PoleHeightCorrectionApplied,
        "Independent check points must retain source E/N/H and be kept separate even when reported VRMS is >= 10 cm.");

    var singleFile = Hce600GroundPointDiscovery.ScanFile(Path.Combine(task, "survey_points.csv"));
    Require(singleFile.GroundPoints.Count == 1 && singleFile.CheckPoints.Count == 2 &&
            singleFile.Files.Count == 1,
        "ScanFile must read only the explicitly selected point file.");

    var point = result.GroundPoints.Single();
    Require(point.Id == "G-01" && Math.Abs(point.Easting - 140001.25) < 1e-9 &&
            Math.Abs(point.Northing - 357001.50) < 1e-9 &&
            Math.Abs(point.GroundElevation - 82.375) < 1e-9,
        "Structured ground point coordinates and elevation must be copied unchanged.");
    Require(Math.Abs(point.HrmsMeters - 0.05) < 1e-12 &&
            Math.Abs(point.VrmsMeters - 0.099) < 1e-12,
        "Accuracy values with explicit metre/centimetre units were not normalized to metres.");
    Require(point.HeightIsGroundElevation && !point.PoleHeightCorrectionApplied,
        "Ground elevation must be passed through without subtracting pole height.");
    Require(point.CoordinateReferenceStatus == "UNVERIFIED" &&
            file.Note.Contains("CRS", StringComparison.OrdinalIgnoreCase),
        "Structured coordinates must retain an explicit CRS/datum verification gate.");

    string dxfPath = Path.Combine(task, "survey_points.dxf");
    File.WriteAllText(dxfPath, string.Join("\n", new[]
    {
        "0","SECTION","2","BLOCKS",
        "0","BLOCK","2","SURVEY_MARKER","10","1","20","2","30","3",
        "0","POINT","8","GROUND","10","2","20","2","30","4",
        "0","ENDBLK","0","ENDSEC",
        "0","SECTION","2","ENTITIES",
        "0","POINT","8","GROUND","10","140010.25","20","357010.50","30","82.125",
        "0","TEXT","8","GROUND","10","140010.35","20","357010.50","30","0","1","DXF-G-01",
        "0","INSERT","8","CONTROL","2","SURVEY_POINT","10","140020.25","20","357020.50","30","83.125",
        "0","ATTRIB","8","CONTROL","2","POINTID","1","DXF-C-01",
        "0","ATTRIB","8","CONTROL","2","CLASS","1","CHECK",
        "0","SEQEND",
        "0","INSERT","8","GROUND","2","SURVEY_MARKER","10","140040","20","357040","30","80","41","2","42","3","43","1","50","90",
        "0","ATTRIB","8","GROUND","2","POINTID","1","DXF-T-01",
        "0","SEQEND",
        "0","POINT","8","CONTOURS","10","140030","20","357030","30","84",
        "0","ENDSEC","0","EOF",""
    }), new UTF8Encoding(false));
    var dxf = Hce600GroundPointDiscovery.ScanFile(dxfPath);
    Require(dxf.GroundPoints.Count == 2 && dxf.CheckPoints.Count == 1 &&
            dxf.GroundPoints.Any(p => p.Id == "DXF-G-01") &&
            dxf.GroundPoints.Any(p => p.Id == "DXF-T-01") &&
            dxf.CheckPoints[0].Id == "DXF-C-01",
        "DXF POINT/TEXT and INSERT/ATTRIB must resolve ground/check PointId values and filter contour layers.");
    Require(Math.Abs(dxf.GroundPoints[0].Easting - 140010.25) < 1e-9 &&
            Math.Abs(dxf.GroundPoints[0].Northing - 357010.50) < 1e-9 &&
            Math.Abs(dxf.GroundPoints[0].GroundElevation - 82.125) < 1e-9 &&
            !dxf.GroundPoints[0].QualityMetricsAvailable &&
            !dxf.GroundPoints[0].PoleHeightCorrectionApplied,
        "DXF coordinates must preserve X=E, Y=N, Z=H without inventing accuracy or applying pole-height correction.");
    var onlyGroundLayer = Hce600GroundPointDiscovery.ScanFile(dxfPath,
        new GroundPointDiscoverySettings
        {
            DxfIncludedLayers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "GROUND" }
        });
    Require(onlyGroundLayer.GroundPoints.Count == 2 && onlyGroundLayer.CheckPoints.Count == 0 &&
            onlyGroundLayer.GroundPoints.All(p => p.Classification.StartsWith("GROUND|", StringComparison.OrdinalIgnoreCase)),
        "DXF include-layer allow-list must exclude all points and check points from unselected layers.");

    var transformedInsert = dxf.GroundPoints.Single(p => p.Id == "DXF-T-01");
    Require(Math.Abs(transformedInsert.Easting - 140040) < 1e-8 &&
            Math.Abs(transformedInsert.Northing - 357042) < 1e-8 &&
            Math.Abs(transformedInsert.GroundElevation - 81) < 1e-8,
        "DXF INSERT must apply block base point, non-uniform scale, rotation and insertion translation to POINT geometry.");

    var tighter = Hce600GroundPointDiscovery.ScanFile(Path.Combine(task, "survey_points.csv"),
        new GroundPointDiscoverySettings { MaximumHrmsMeters = 0.04 });
    Require(tighter.GroundPoints.Count == 0 && tighter.CheckPoints.Count == 2,
        "The configurable HRMS threshold must be applied strictly to structured ground anchors while independent checks remain available.");

    string unknownUnits = Path.Combine(root, "ground-point-unknown-units");
    Directory.CreateDirectory(unknownUnits);
    File.WriteAllText(Path.Combine(unknownUnits, "ground_points.csv"),
        "PointID,Easting,Northing,Elevation,Code,HRMS,VRMS\n" +
        "G-01,1,2,3,GROUND,0.02,0.03\n");
    var unknown = Hce600GroundPointDiscovery.Scan(unknownUnits);
    Require(unknown.GroundPoints.Count == 0 &&
            unknown.Files.Single().Status == "UNKNOWN_ACCURACY_UNITS",
        "Unknown HRMS/VRMS units must fail closed instead of being guessed.");

    string cameraOnly = Path.Combine(root, "camera-only-no-ground-points");
    Directory.CreateDirectory(cameraOnly);
    File.WriteAllText(Path.Combine(cameraOnly, "posFile_NE.txt"),
        "ImgName,Easting,Northing,Elevation\nframe.jpg,140000,357000,82\n");
    var noPoints = Hce600GroundPointDiscovery.Scan(cameraOnly);
    Require(noPoints.GroundPoints.Count == 0 && noPoints.CanContinueWithoutGroundPoints &&
            noPoints.Status == "NO_GROUND_POINTS_OPTIONAL",
        "A camera-only survey without ground points must remain a valid optional-input scenario.");
}


static void TestHce600SparseBlockCoverage(string root)
{
    string taskOutput = Path.Combine(root, "sparse-coverage");
    string sparseRoot = Path.Combine(taskOutput, "sparse_blocks");
    Directory.CreateDirectory(sparseRoot);

    void AddModel(string name, bool includeCameras = true)
    {
        string directory = Path.Combine(sparseRoot, name);
        Directory.CreateDirectory(directory);
        if (includeCameras) File.WriteAllBytes(Path.Combine(directory, "cameras.bin"), new byte[32]);
        File.WriteAllBytes(Path.Combine(directory, "images.bin"), new byte[64]);
        File.WriteAllBytes(Path.Combine(directory, "points3D.bin"), new byte[64]);
    }

    AddModel("block_0001_aaaaaaaa_old");
    AddModel("block_0001_aaaaaaaa_current");
    AddModel("block_0001_deadbeef_stale");
    AddModel("block_0003_cccccccc_current");
    AddModel("block_0002_bbbbbbbb_incomplete", includeCameras: false);

    var expected = new Dictionary<int, string>
    {
        [1] = "aaaaaaaa11111111",
        [2] = "bbbbbbbb22222222",
        [3] = "cccccccc33333333"
    };
    var partial = Hce600BlockStitchEngine.InspectSparseBlockCoverage(taskOutput, expected);
    Require(partial.ExpectedBlockCount == 3 && partial.AvailableBlockCount == 2 &&
            partial.MissingBlockNumbers.SequenceEqual(new[] { 2 }) && !partial.IsComplete,
        "Final task stitching must be blocked when any planned block lacks a complete fingerprint-matched sparse model; duplicate attempts count once and stale fingerprints are ignored.");

    AddModel("block_0002_bbbbbbbb_current");
    var complete = Hce600BlockStitchEngine.InspectSparseBlockCoverage(taskOutput, expected);
    Require(complete.IsComplete && complete.AvailableBlockCount == 3 &&
            complete.MissingBlockNumbers.Count == 0,
        "Final task stitching may proceed only when every planned block has a complete sparse model.");

    var partialMerge = new Hce600BlockStitchEngine.Hce600SparseMergeResult(2, 1, "merged_sparse");
    Require(!partialMerge.IsComplete,
        "A model_merger failure must prevent global dense reconstruction from a partial sparse model.");
    var fullMerge = new Hce600BlockStitchEngine.Hce600SparseMergeResult(3, 0, "merged_sparse");
    Require(fullMerge.IsComplete,
        "Global dense reconstruction may proceed only after every sparse block merged successfully.");
}

static void TestHce600MediaAuditAndOverlayMask(string root)
{
    string media = Path.Combine(root, "media-audit-source");
    string nested = Path.Combine(media, "side-and-bottom");
    string output = Path.Combine(root, "media-audit-output");
    Directory.CreateDirectory(nested);
    int width = 64, height = 48, stride = width * 4;
    byte[] bgra = new byte[stride * height];
    for (int i = 0; i < width * height; i++)
    {
        bgra[i * 4 + 0] = 40; bgra[i * 4 + 1] = 80;
        bgra[i * 4 + 2] = 120; bgra[i * 4 + 3] = 255;
    }
    // Synthetic red overlay glyph.
    for (int y = 8; y <= 13; y++)
    for (int x = 10; x <= 14; x++)
    {
        int p = y * stride + x * 4;
        bgra[p + 0] = 20; bgra[p + 1] = 20; bgra[p + 2] = 245;
    }
    var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, bgra, stride);
    bitmap.Freeze();
    string source = Path.Combine(nested, "overlay.png");
    var encoder = new PngBitmapEncoder();
    encoder.Frames.Add(BitmapFrame.Create(bitmap));
    using (var stream = File.Create(source)) encoder.Save(stream);
    string originalHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source)));

    var result = Hce600MediaAudit.Run(media, output);
    Require(result.FileCount == 1 && result.SpatiallyVerified == 0,
        "Media audit must inventory nested media but never spatially verify it automatically.");
    var item = result.Items.Single();
    Require(item.RedOverlayDetected && item.RedOverlayCandidatePixels >= 30 && !string.IsNullOrWhiteSpace(item.MaskRelativePath),
        "Red overlay candidate pixels and a derived mask must be recorded.");
    string maskPath = Path.Combine(output, item.MaskRelativePath);
    Require(item.MaskRelativePath == Path.Combine("MASKS", "side-and-bottom", "overlay.png.png"),
        "COLMAP mask path must preserve the complete image filename and append .png.");
    Require(File.Exists(maskPath), "Media overlay mask file was not created in the results directory.");
    using (var maskStream = File.OpenRead(maskPath))
    {
        var maskFrame = BitmapDecoder.Create(maskStream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        var gray = new FormatConvertedBitmap(maskFrame, PixelFormats.Gray8, null, 0);
        byte[] mask = new byte[width * height];
        gray.CopyPixels(mask, width, 0);
        Require(mask[10 * width + 12] == 0, "Detected red overlay pixels must be excluded (black) in the COLMAP mask.");
        Require(mask[30 * width + 30] == 255, "Unmarked scene pixels must remain eligible (white) in the COLMAP mask.");
        Require(mask[10 * width + 17] == 0, "Overlay exclusion mask must include the 3-pixel safety dilation.");
    }
    string afterHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source)));
    Require(originalHash == afterHash, "Media audit must not modify source image bytes.");
    Require(File.Exists(result.CsvPath) && File.Exists(result.JsonPath),
        "Media audit CSV/JSON outputs are required.");

    var empty = Hce600MediaAudit.Run(Path.Combine(root, "missing-media-root"), Path.Combine(root, "empty-media-audit"));
    Require(empty.FileCount == 0 && empty.SpatiallyVerified == 0,
        "A missing Media folder must produce an empty audit without failure.");
}

static void TestHce600PackedExifGpsParsing()
{
    const string packedLatitude = "4294967338/4294967355/42949673503937";
    const string packedLongitude = "4294967427/4294967349/42949673529566";
    Require(Hce600BlockStitchEngine.TryParseMediaGps(packedLatitude, "N", false, out double latitude),
        "Packed EXIF latitude rational values were not parsed.");
    Require(Hce600BlockStitchEngine.TryParseMediaGps(packedLongitude, "E", true, out double longitude),
        "Packed EXIF longitude rational values were not parsed.");
    double expectedLatitude = 42.0 + 59.0 / 60.0 + 54.3937 / 3600.0;
    double expectedLongitude = 131.0 + 53.0 / 60.0 + 56.9566 / 3600.0;
    Require(Math.Abs(latitude - expectedLatitude) < 1e-9 &&
            Math.Abs(longitude - expectedLongitude) < 1e-9,
        "Packed EXIF GPS rational values decoded to incorrect WGS84 coordinates.");
    Require(Hce600BlockStitchEngine.TryParseMediaGps(packedLatitude, "S", false, out double south) &&
            south < 0 && Math.Abs(south + expectedLatitude) < 1e-9,
        "Packed EXIF GPS hemisphere sign was not applied.");
    Require(!Hce600BlockStitchEngine.TryParseMediaGps(packedLongitude, "N", false, out _),
        "Latitude values above 90 degrees must be rejected.");
}

static void TestHce600MediaFeatureExtractionArguments()
{
    var args = Hce600BlockStitchEngine.BuildMediaFeatureExtractionArguments(
        "media-features.db", "Media", "media-image-list.txt", "MASKS", 6, 2500);
    Require(args[0] == "feature_extractor",
        "Media masked preparation must use COLMAP feature_extractor only.");
    Require(args.Contains("--ImageReader.mask_path") &&
            args[args.ToList().IndexOf("--ImageReader.mask_path") + 1] == "MASKS",
        "COLMAP Media feature extraction must receive the generated mask root.");
    Require(args.Contains("--image_list_path") &&
            args[args.ToList().IndexOf("--image_list_path") + 1] == "media-image-list.txt",
        "Media feature extraction must be restricted to the audited image list.");
    Require(!args.Contains("mapper") && !args.Contains("pose_prior_mapper") &&
            !args.Contains("exhaustive_matcher"),
        "Media feature preparation must not start matching or reconstruction before spatial verification.");
    Require(args.Contains("--FeatureExtraction.use_gpu") &&
            args[args.ToList().IndexOf("--FeatureExtraction.use_gpu") + 1] == "0",
        "Media feature extraction must stay CPU-only in the control profile.");
    Require(args.Contains("--FeatureExtraction.max_image_size") &&
            args.Contains("--SiftExtraction.max_num_features") &&
            !args.Contains("--FeatureExtraction.max_num_features"),
        "Media feature extraction must use COLMAP 4.1.1 FeatureExtraction image-size and SIFT-specific feature-count options.");
}


static void TestHce600PooledFeatureExtractionArguments()
{
    var args = Hce600BlockStitchEngine.BuildPooledFeatureExtractionArguments(
        "pooled.db", "images", 6, 2500);
    string Value(string option) => args[Array.IndexOf(args.ToArray(), option) + 1];
    Require(args[0] == "feature_extractor" &&
        Value("--FeatureExtraction.max_image_size") == "2400" &&
        Value("--SiftExtraction.max_num_features") == "2500",
        "Pooled feature extraction must use COLMAP 4.1.1 FeatureExtraction image-size and SIFT feature-count options.");
    Require(!args.Contains("--SiftExtraction.max_image_size") &&
        !args.Contains("--FeatureExtraction.max_num_features"),
        "Pooled feature extraction must not pass unrecognised/legacy max-size or SIFT-count options.");
    var capped = Hce600BlockStitchEngine.BuildPooledFeatureExtractionArguments(
        "pooled.db", "images", 6, 12000);
    Require(capped[Array.IndexOf(capped.ToArray(), "--SiftExtraction.max_num_features") + 1] == "6000",
        "Pooled feature extraction must cap max_num_features at 6000.");
}

static void TestHce600TaskLinkGraph()
{
    var names = new[] { "pass-01", "pass-02", "pass-03", "pass-04" };
    var evidence = new[]
    {
        new Hce600TaskLinkGraph.EdgeEvidence("pass-01", "pass-02", 120, 74, 0.62, 0.8, true, true, true, "synthetic-cross-task-geometry"),
        new Hce600TaskLinkGraph.EdgeEvidence("pass-02", "pass-03", 90, 51, 0.57, 1.1, true, false, true, "different-facade-visual-geometry"),
        new Hce600TaskLinkGraph.EdgeEvidence("pass-03", "pass-04", 500, 4, 0.01, 8.0, false, true, false, "gnss-only-candidate")
    };
    var result = Hce600TaskLinkGraph.Resolve(names, evidence);
    Require(result.Edges.Count == 3 && result.Edges.Count(x => x.Accepted) == 2,
        "Only geometrically verified cross-task edges should be accepted.");
    Require(result.Components.Count == 1 && result.Components[0].Tasks.Count == 3,
        "Two verified links should form one three-task component, including different-facade evidence.");
    Require(result.IsolatedTasks.SequenceEqual(new[] { "pass-04" }),
        "A GNSS-compatible but geometrically unverified task must remain isolated.");
    Require(result.Edges[2].Reason.Contains("геометрическая проверка", StringComparison.OrdinalIgnoreCase),
        "Rejected GNSS-only edge must explain why it was rejected.");

    var disconnected = Hce600TaskLinkGraph.Resolve(names, Array.Empty<Hce600TaskLinkGraph.EdgeEvidence>());
    Require(disconnected.Components.Count == 0 && disconnected.IsolatedTasks.Count == 4,
        "No evidence must never cause artificial stitching.");
}

static void TestHce600TaskPairCandidateBuilder()
{
    var images = new[]
    {
        new Hce600TaskPairCandidateBuilder.ImagePosition("task-01", "DJI_0001.JPG", 43.000000, 131.900000, 1000, 2000, "BASE-A", "SHIFT-1"),
        new Hce600TaskPairCandidateBuilder.ImagePosition("task-02", "DJI_0001.JPG", 43.000050, 131.900020, 1004, 2003, "BASE-A", "SHIFT-1"),
        // Same local numbers but a different coordinate context must not produce a local-coordinate candidate.
        new Hce600TaskPairCandidateBuilder.ImagePosition("task-03", "DJI_0001.JPG", null, null, 1001, 2001, "BASE-B", "SHIFT-2"),
        new Hce600TaskPairCandidateBuilder.ImagePosition("task-04", "far.jpg", 43.010000, 131.910000, null, null, "", ""),
        new Hce600TaskPairCandidateBuilder.ImagePosition("MEDIA", "overlay/frame.jpg", 43.000020, 131.900010, null, null, "", "")
    };
    var result = Hce600TaskPairCandidateBuilder.Build(images, wgs84RadiusMeters: 30,
        localRadiusMeters: 20, maxNeighborsPerImage: 4);
    Require(result.InputImages == 5 && result.ImagesWithWgs84 == 4,
        "Candidate builder image and WGS84 inventory counts mismatch.");
    Require(result.Pairs.Any(p => p.TaskA == "task-01" && p.TaskB == "task-02" &&
        p.Wgs84DistanceMeters.HasValue && p.LocalDistanceMeters.HasValue),
        "Nearby WGS84 images in a shared local context should produce one combined candidate.");
    Require(!result.Pairs.Any(p => p.TaskA == "task-01" && p.TaskB == "task-03"),
        "Local coordinates from different BaseId/CoordinateShiftId contexts must never be compared.");
    Require(!result.Pairs.Any(p => p.TaskA == "task-01" && p.TaskB == "task-04"),
        "Spatially distant tasks must not be paired by this bounded candidate generator.");
    Require(result.Pairs.Any(p => p.TaskA == "MEDIA" && p.TaskB == "task-01" &&
        p.ImageA == "overlay/frame.jpg"),
        "Media GPS may create a cross-type candidate against ImageTask frames.");
    Require(!result.Pairs.Any(p => p.TaskA == "MEDIA" && p.TaskB == "MEDIA"),
        "Media frames must not be paired to each other in the Media↔ImageTask candidate pass.");
}

static void TestHce600MediaGraphNamespaceAndCameras(string root)
{
    Require(Hce600InterTaskGraphPipeline.GetMediaVirtualImageName(@"nested\frame.jpg") ==
            "media/nested/frame.jpg",
        "Media images must use a stable media/<relative-path> namespace.");
    Require(Hce600InterTaskGraphPipeline.GetMediaVirtualMaskRelativePath(@"nested\frame.jpg") ==
            "media/nested/frame.jpg.png",
        "Mirrored masks must preserve the complete image filename and append .png.");
    Require(Hce600InterTaskGraphPipeline.NormalizeColmapImageName(@"media\nested\frame.jpg") ==
            "media/nested/frame.jpg",
        "COLMAP image names must normalize Windows separators before namespace parsing.");

    string db = Path.Combine(root, "media-camera-isolation.db");
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = db, Mode = SqliteOpenMode.ReadWriteCreate }.ToString()))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"
CREATE TABLE cameras(camera_id INTEGER PRIMARY KEY AUTOINCREMENT, model INTEGER NOT NULL,
 width INTEGER NOT NULL, height INTEGER NOT NULL, params BLOB NOT NULL, prior_focal_length INTEGER NOT NULL);
CREATE TABLE images(image_id INTEGER PRIMARY KEY, name TEXT NOT NULL, camera_id INTEGER NOT NULL);
INSERT INTO cameras(camera_id,model,width,height,params,prior_focal_length)
 VALUES(1,1,1600,1200,X'0000000000000000',0);
INSERT INTO images(image_id,name,camera_id) VALUES(1,'task_01/drone.jpg',1),(2,'media/a.jpg',1),(3,'media/b.jpg',1);";
        command.ExecuteNonQuery();
    }
    Hce600InterTaskGraphPipeline.EnforceIndependentMediaCameraIds(db);
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = db, Mode = SqliteOpenMode.ReadOnly }.ToString()))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(DISTINCT camera_id), COUNT(*) FROM images";
        using var reader = command.ExecuteReader();
        Require(reader.Read() && reader.GetInt64(0) == 3 && reader.GetInt64(1) == 3,
            "Every Media frame must receive an independent COLMAP camera_id.");
    }
    var isolation = Hce600InterTaskGraphPipeline.VerifyMediaCameraIsolation(db);
    Require(isolation.Isolated && isolation.MediaImages == 2 &&
        isolation.DistinctMediaCameraIds == 2 && isolation.ImageTaskImages == 1 &&
        isolation.SharedCameraIds == 0,
        "Merged Media camera IDs must be unique and disjoint from ImageTask camera IDs.");
}

static void TestHce600MediaGeometryProfile(string root)
{
    var profile = Hce600InterTaskGraphPipeline.LoadMediaGeometryProfile(root);
    Require(File.Exists(Path.Combine(root, "HCE600_MEDIA_GEOMETRY_PROFILE.json")),
        "A user-editable Media geometry profile must be emitted outside the source tree.");
    Require(profile.RansacMaxErrorPx == 6.0 && profile.RansacMinNumInliers == 8 &&
        profile.RansacMinInlierRatio == 0.10 && profile.MinimumVerifiedInliers == 24 &&
        profile.MaximumMedianSampsonResidualPx == 3.5 &&
        profile.Wgs84CandidateRadiusMeters == 50.0 &&
        profile.ComparableLocalCandidateRadiusMeters == 35.0 &&
        profile.MaximumCandidateNeighborsPerImage == 12,
        "Ground Media profile defaults must be more permissive than the primary same-pass ImageTask profile.");
    profile.RansacMaxErrorPx = 8.5;
    profile.RansacMinNumInliers = 10;
    profile.MinimumVerifiedInliers = 20;
    var args = Hce600InterTaskGraphPipeline.BuildMediaRansacArguments(profile);
    Require(args.Contains("--TwoViewGeometry.max_error") &&
        args.Contains("8.5") && args.Contains("--TwoViewGeometry.min_num_inliers") &&
        args.Contains("10") && args.Contains("--TwoViewGeometry.min_inlier_ratio"),
        "Media RANSAC CLI arguments must reflect configurable profile values.");

    var sift = Hce600InterTaskGraphPipeline.BuildMediaSiftExtractionArguments();
    Require(sift.SequenceEqual(new[]
        {
            "--SiftExtraction.estimate_affine_shape", "1",
            "--SiftExtraction.domain_size_pooling", "1"
        }), "Affine SIFT and domain-size pooling must be enabled only through the Media-specific argument helper.");
}

static void TestHce600SparseModelOverlap(string root)
{
    string first = Path.Combine(root, "overlap-first");
    string second = Path.Combine(root, "overlap-second");
    string twoFrames = Path.Combine(root, "overlap-two-frame");
    string weakRatio = Path.Combine(root, "overlap-weak-ratio");
    string wideFirst = Path.Combine(root, "overlap-wide-first");
    WriteSparseImageNames(first, Enumerable.Range(1, 10).Select(i => $"task/frame-{i:D3}.jpg").ToArray());
    WriteSparseImageNames(second, new[] { "task/frame-001.jpg", "task/frame-002.jpg", "task/frame-003.jpg", "task/other-004.jpg" });
    WriteSparseImageNames(twoFrames, new[] { "task/frame-001.jpg", "task/frame-002.jpg" });
    WriteSparseImageNames(wideFirst, new[] { "task/frame-001.jpg", "task/frame-002.jpg", "task/frame-003.jpg" }
        .Concat(Enumerable.Range(1, 37).Select(i => $"task/wide-{i:D3}.jpg")).ToArray());
    WriteSparseImageNames(weakRatio, Enumerable.Range(1, 20).Select(i => $"task/weak-{i:D3}.jpg")
        .Concat(new[] { "task/frame-001.jpg", "task/frame-002.jpg", "task/frame-003.jpg" }).ToArray());
    var accepted = Hce600BlockStitchEngine.AssessSparseModelOverlap(first, second);
    Require(accepted.CanMerge && accepted.CommonImageCount == 3 && accepted.FirstImageCount == 10,
        "Sparse merge preflight must accept a real three-image overlap with sufficient smaller-model ratio.");
    var rejectedSmall = Hce600BlockStitchEngine.AssessSparseModelOverlap(first, twoFrames);
    Require(!rejectedSmall.CanMerge && rejectedSmall.CommonImageCount == 2,
        "Sparse merge preflight must reject a tiny two-frame fragment even if every image overlaps.");
    var rejectedRatio = Hce600BlockStitchEngine.AssessSparseModelOverlap(wideFirst, weakRatio);
    Require(!rejectedRatio.CanMerge && rejectedRatio.CommonImageCount == 3 && rejectedRatio.SmallerModelOverlapRatio < 0.25,
        "Sparse merge preflight must reject a weak relative overlap.");
}

static void WriteSparseImageNames(string directory, IReadOnlyList<string> names)
{
    Directory.CreateDirectory(directory);
    File.WriteAllBytes(Path.Combine(directory, "cameras.bin"), new byte[32]);
    File.WriteAllBytes(Path.Combine(directory, "points3D.bin"), new byte[32]);
    using var stream = new FileStream(Path.Combine(directory, "images.bin"), FileMode.Create, FileAccess.Write, FileShare.None);
    using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: false);
    writer.Write((ulong)names.Count);
    int id = 1;
    foreach (string name in names)
    {
        writer.Write(id++);
        for (int i = 0; i < 7; i++) writer.Write(i == 0 ? 1.0 : 0.0);
        writer.Write(1);
        writer.Write(System.Text.Encoding.UTF8.GetBytes(name));
        writer.Write((byte)0);
        writer.Write((ulong)0);
    }
}

static void TestHce600MatcherDiagnostics(string root)
{
    string db = Path.Combine(root, "matcher-qa.db");
    string csv = Path.Combine(root, "matcher-qa.csv");
    var cs = new SqliteConnectionStringBuilder { DataSource = db, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
    using (var connection = new SqliteConnection(cs))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"
CREATE TABLE images(image_id INTEGER PRIMARY KEY, name TEXT NOT NULL);
CREATE TABLE matches(pair_id INTEGER PRIMARY KEY, rows INTEGER NOT NULL, cols INTEGER NOT NULL, data BLOB);
CREATE TABLE two_view_geometries(pair_id INTEGER PRIMARY KEY, rows INTEGER NOT NULL, cols INTEGER NOT NULL, data BLOB, config INTEGER NOT NULL, F BLOB, E BLOB, H BLOB, qvec BLOB, tvec BLOB);
INSERT INTO images(image_id,name) VALUES (1,'a.jpg'),(2,'b.jpg'),(3,'c.jpg'),(4,'d.jpg');
INSERT INTO matches(pair_id,rows,cols) VALUES (2147483649,20,2),(6442450945,18,2);
INSERT INTO two_view_geometries(pair_id,rows,cols,config) VALUES (2147483649,7,2,2),(6442450945,5,2,2);";
        command.ExecuteNonQuery();
    }

    var result = Hce600MatcherDiagnostics.Inspect(db, csv);
    Require(result.ImageCount == 4, "Matcher QA image count mismatch.");
    Require(result.MatchedCandidatePairs == 2 && result.VerifiedPairs == 2,
        "Matcher QA candidate/verified pair counts mismatch.");
    Require(result.TotalInliers == 12, "Matcher QA inlier total mismatch.");
    Require(result.ConnectedComponents == 2 && result.LargestComponentImages == 2 &&
            result.IsolatedImages == 0 && Math.Abs(result.LargestComponentRatio - 0.5) < 1e-9,
        "Matcher QA connected-component metrics mismatch.");
    Require(File.Exists(csv) && File.ReadAllLines(csv).Length == 3,
        "Matcher QA pair CSV missing or malformed.");
}

static void TestHce600MapperArguments()
{
    var priorArgs = Hce600BlockStitchEngine.BuildMappingArguments("database.db", "images", "sparse", 12, true);
    Require(priorArgs[0] == "pose_prior_mapper",
        "COLMAP pose priors must use the dedicated pose_prior_mapper command.");
    Require(!priorArgs.Contains("--Mapper.use_prior_position"),
        "Legacy Mapper.use_prior_position flag must never be passed.");
    int threadsIndex = priorArgs.ToList().IndexOf("--Mapper.num_threads");
    Require(threadsIndex >= 0 && priorArgs[threadsIndex + 1] == "8",
        "COLMAP pose_prior_mapper must be capped at eight CPU threads in the 12-thread gentle profile.");

    var standardArgs = Hce600BlockStitchEngine.BuildMappingArguments("database.db", "images", "sparse", 2, false);
    Require(standardArgs[0] == "mapper", "Without usable priors, standard mapper must be used.");
    int lowThreadsIndex = standardArgs.ToList().IndexOf("--Mapper.num_threads");
    Require(lowThreadsIndex >= 0 && standardArgs[lowThreadsIndex + 1] == "2",
        "Mapper thread cap must preserve lower resource profiles.");
}

static void TestHce600RansacSim3(string root)
{
    string dir=Path.Combine(root,"ransac-sim3");Directory.CreateDirectory(dir);
    string images=Path.Combine(dir,"images.txt"),refs=Path.Combine(dir,"HCE600_MODEL_ALIGNER_REFERENCE_IMAGES.txt");
    var local=new (double X,double Y,double Z)[]{
        (0,0,0),(12,0,1),(0,14,2),(12,14,3),(5,4,8),(18,7,5),(3,20,6),(17,19,9),(9,11,12)
    };
    double angle=0.37,scale=1.35,cs=Math.Cos(angle),sn=Math.Sin(angle),tx=500000,ty=6900000,tz=42;
    var imageLines=new List<string>();var refLines=new List<string>();
    for(int i=0;i<local.Length;i++){
        var p=local[i];double e=scale*(cs*p.X-sn*p.Y)+tx,n=scale*(sn*p.X+cs*p.Y)+ty,h=scale*p.Z+tz;
        if(i==8)e+=87.086407;
        string name=$"frame_{i:D3}.jpg";
        refLines.Add($"{name} {e.ToString("R",CultureInfo.InvariantCulture)} {n.ToString("R",CultureInfo.InvariantCulture)} {h.ToString("R",CultureInfo.InvariantCulture)}");
        imageLines.Add($"{i+1} 1 0 0 0 {(-p.X).ToString("R",CultureInfo.InvariantCulture)} {(-p.Y).ToString("R",CultureInfo.InvariantCulture)} {(-p.Z).ToString("R",CultureInfo.InvariantCulture)} 1 {name}");
        imageLines.Add("");
    }
    File.WriteAllLines(images,imageLines);File.WriteAllLines(refs,refLines);
    File.WriteAllText(Path.Combine(dir,"cameras.txt"),"1 PINHOLE 640 480 500 500 320 240\n");
    File.WriteAllText(Path.Combine(dir,"points3D.txt"),"1 1 2 3 255 255 255 0.1 1 0 0\n");
    var fit=Hce600RansacSim3.FitFromFiles(images,refs);
    Require(fit.InlierImageNames.Count==8 && fit.InlierImageNames.All(x=>x!="frame_008.jpg"),
        "RANSAC Sim3 must reject the 87 m RTK camera outlier and retain eight clean camera centres.");
    Require(Math.Abs(fit.Scale-scale)<1e-5 && fit.RmsPlanMeters<0.01 && fit.RmsHeightMeters<0.01,
        "Umeyama SVD must recover the known 3D Sim3 to centimetre precision.");
    string transformed=Path.Combine(dir,"aligned_txt");
    Hce600RansacSim3.TransformColmapTextModel(dir,transformed,fit);
    var aligned=Hce600ColmapGeoreference.ReadRegisteredCameraCenters(Path.Combine(transformed,"images.txt"));
    Require(aligned.Count==9 && aligned.Where(x=>x.ImageName!="frame_008.jpg").All(x=>double.IsFinite(x.X)&&double.IsFinite(x.Y)&&double.IsFinite(x.Z)),
        "C# Sim3 must transform COLMAP camera poses without invoking model_aligner.");
    string localDense=Path.Combine(dir,"scene_dense.ply");
    File.WriteAllText(localDense,"ply\nformat ascii 1.0\nelement vertex 3\nproperty float x\nproperty float y\nproperty float z\nend_header\n0 0 0\n12 0 1\n0 14 2\n");
    string workingPly=Path.Combine(dir,"WORKING","block_0001_WORKING.ply");
    Hce600RansacSim3.TransformDensePly(localDense,workingPly,fit);
    var workingCloud=PlyPointCloudReader.Load(workingPly,maximumDisplayPoints:3);
    Require(workingCloud.VertexCount==3 &&
            Math.Abs(workingCloud.DisplayVertices[0].X-tx)<0.01 &&
            Math.Abs(workingCloud.DisplayVertices[0].Y-ty)<0.01 &&
            Math.Abs(workingCloud.DisplayVertices[0].Z-tz)<0.01,
        "A ready local scene_dense.ply must be transformed directly into the WORKING MSK-25 category without OpenMVS.");
    string csv=Path.Combine(dir,"rtk_camera_residuals.csv"),json=Path.Combine(dir,"rtk_camera_residuals.json");
    Hce600RansacSim3.WriteResidualReports(Path.Combine(transformed,"images.txt"),refs,csv,json,fit);
    Require(File.Exists(csv)&&File.Exists(json)&&File.ReadAllText(csv).Contains("REJECT"),
        "Sim3 must emit CSV/JSON residual reports and identify the gross camera outlier as REJECT.");
}

static void TestHce600PooledInputPlyResolverAndSim3(string root)
{
    string fitRoot = Path.Combine(root, "pooled-input-ply-sim3-fit");
    Directory.CreateDirectory(fitRoot);
    string images = Path.Combine(fitRoot, "images.txt");
    string references = Path.Combine(fitRoot, "references.txt");
    var local = new (double X, double Y, double Z)[]
    {
        (0,0,0), (12,0,1), (0,14,2), (12,14,3),
        (5,4,8), (18,7,5), (3,20,6), (17,19,9)
    };
    const double scale = 1.35, angle = 0.37, tx = 500000, ty = 6900000, tz = 42;
    double cs = Math.Cos(angle), sn = Math.Sin(angle);
    var imageLines = new List<string>();
    var referenceLines = new List<string>();
    for (int i = 0; i < local.Length; i++)
    {
        var point = local[i];
        double east = scale * (cs * point.X - sn * point.Y) + tx;
        double north = scale * (sn * point.X + cs * point.Y) + ty;
        double height = scale * point.Z + tz;
        string name = $"frame_{i:D3}.jpg";
        imageLines.Add($"{i + 1} 1 0 0 0 {(-point.X).ToString("R", CultureInfo.InvariantCulture)} {(-point.Y).ToString("R", CultureInfo.InvariantCulture)} {(-point.Z).ToString("R", CultureInfo.InvariantCulture)} 1 {name}");
        imageLines.Add("");
        referenceLines.Add($"{name} {east.ToString("R", CultureInfo.InvariantCulture)} {north.ToString("R", CultureInfo.InvariantCulture)} {height.ToString("R", CultureInfo.InvariantCulture)}");
    }
    File.WriteAllLines(images, imageLines);
    File.WriteAllLines(references, referenceLines);
    var fit = Hce600RansacSim3.FitFromFiles(images, references);
    Require(fit.InlierImageNames.Count == local.Length && fit.RmsPlanMeters < 0.01 && fit.RmsHeightMeters < 0.01,
        "Input-source regression must first calculate a valid C# RANSAC Sim3 from the synthetic camera controls.");

    const string blockKey = "GLOBAL/HCE600-GRAPH-0001";
    string ply = """
ply
format ascii 1.0
element vertex 3
property double x
property double y
property double z
property uchar red
property uchar green
property uchar blue
end_header
0 0 0 255 0 0
12 0 1 255 0 0
0 14 2 255 0 0
""";
    var primaryCamera = new Hce600CameraAccuracy(
        "frame_000.jpg", tx, ty, tz, 0.0099, 0.0105, true, true, false);
    var georeference = new Hce600GeoreferenceResult
    {
        Success = true,
        CameraAccuracy = new[] { primaryCamera },
        InlierCameraControls = local.Length,
        MatchedCameraControls = local.Length,
        RmsResidual = 0.0099,
        RmsHeightResidual = 0.0105
    };

    foreach (string sourceKind in new[] { "openmvs_local", "sparse_fallback" })
    {
        string objectRoot = Path.Combine(root, "pooled-input-" + sourceKind);
        string runRoot = Path.Combine(objectRoot, "HCE600_Stitch_Pooled_SIM3_TEST");
        string workspace = Path.Combine(runRoot, "_PROCESS_QUEUE", "POOLED_BLOCKS", "fixture");
        Directory.CreateDirectory(workspace);
        string sourcePath;
        if (sourceKind == "openmvs_local")
        {
            string localDenseDirectory = Path.Combine(workspace, "openmvs_local");
            Directory.CreateDirectory(localDenseDirectory);
            sourcePath = Path.Combine(localDenseDirectory, "scene_dense.ply");
        }
        else
        {
            sourcePath = Path.Combine(workspace, "sparse_fallback_ply_20261228_000000_000.ply");
        }
        File.WriteAllText(sourcePath, ply, new UTF8Encoding(false));
        Require(!File.Exists(Path.Combine(workspace, "openmvs", "scene_dense.ply")),
            "The local-dense and sparse-fallback fixtures must not contain standard openmvs/scene_dense.ply.");

        string? resolved = Hce600PooledInputPlyResolver.Resolve(workspace, runRoot, 1, blockKey);
        Require(string.Equals(resolved, sourcePath, StringComparison.OrdinalIgnoreCase),
            "The pooled input resolver must find openmvs_local/scene_dense.ply and sparse_fallback_ply_*.ply when the standard OpenMVS PLY is absent.");

        string transformed = Path.Combine(workspace, "openmvs", "scene_dense_georef.ply");
        Directory.CreateDirectory(Path.GetDirectoryName(transformed)!);
        Hce600RansacSim3.TransformDensePly(resolved!, transformed, fit);
        var transformedCloud = PlyPointCloudReader.Load(transformed, maximumDisplayPoints: 3);
        Require(transformedCloud.VertexCount == 3 &&
                Math.Abs(transformedCloud.DisplayVertices[0].X - tx) < 0.01 &&
                Math.Abs(transformedCloud.DisplayVertices[0].Y - ty) < 0.01 &&
                Math.Abs(transformedCloud.DisplayVertices[0].Z - tz) < 0.01,
            "C# RANSAC Sim3 must transform either fallback source into real MSK-25 coordinates.");

        georeference.GeoreferencedPlyPath = transformed;
        string resultsRoot = Path.Combine(runRoot, "01_РЕЗУЛЬТАТЫ", "POOLED");
        var zones = Hce600PooledBlockProductSaver.SaveCameraZonedProducts(
            transformed, 1, blockKey, georeference, true,
            new[] { "frame_000.jpg" }, null, resultsRoot, runRoot, null,
            CancellationToken.None,
            Hce600CameraAccuracyOptions.Default with { GuardRadiusMeters = 0, GroundCorridorRadiusMeters = 0 },
            (_, _) => { }, _ => { });
        string readyPly = Path.Combine(Hce600ReadyPlyCatalog.GetDirectory(objectRoot),
            "Блок_0001_МСК25_РАБОЧИЙ.ply");
        Require(zones.WorkingPoints == 3 && File.Exists(readyPly),
            "Both openmvs_local and sparse fallback Sim3 paths must publish Блок_0001_МСК25_РАБОЧИЙ.ply in 00_ГОТОВЫЕ_3D_PLY.");
        var readyCloud = PlyPointCloudReader.Load(readyPly, maximumDisplayPoints: 3);
        Require(Math.Abs(readyCloud.DisplayVertices[0].X - tx) < 0.01 &&
                Math.Abs(readyCloud.DisplayVertices[0].Y - ty) < 0.01 &&
                Math.Abs(readyCloud.DisplayVertices[0].Z - tz) < 0.01,
            "The published WORKING PLY must contain transformed MSK-25 coordinates, not the original local coordinates.");
    }

    string priorityObject = Path.Combine(root, "pooled-input-priority");
    string priorityRun = Path.Combine(priorityObject, "HCE600_Stitch_Pooled_PRIORITY_TEST");
    string priorityWorkspace = Path.Combine(priorityRun, "_PROCESS_QUEUE", "POOLED_BLOCKS", "fixture");
    Directory.CreateDirectory(Path.Combine(priorityWorkspace, "openmvs"));
    Directory.CreateDirectory(Path.Combine(priorityWorkspace, "openmvs_local"));
    File.WriteAllText(Path.Combine(priorityWorkspace, "openmvs", "scene_dense.ply"), ply, new UTF8Encoding(false));
    File.WriteAllText(Path.Combine(priorityWorkspace, "openmvs_local", "scene_dense.ply"), ply, new UTF8Encoding(false));
    Require(string.Equals(Hce600PooledInputPlyResolver.Resolve(priorityWorkspace, priorityRun, 1, blockKey),
            Path.Combine(priorityWorkspace, "openmvs", "scene_dense.ply"), StringComparison.OrdinalIgnoreCase),
        "The standard openmvs/scene_dense.ply must retain the highest source priority.");
}

static void TestGroundOpenMvsNestedUndistortedImages(string root)
{
    string workspace = Path.Combine(root, "путь-с-кириллицей", "colmap-dense-nested");
    string images = Path.Combine(workspace, "images", "images");
    Directory.CreateDirectory(images);
    File.WriteAllBytes(Path.Combine(images, "frame-001.jpg"), new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
    File.WriteAllText(Path.Combine(images, "readme.txt"), "not an image");
    Require(ExpertNormCAD.Engines.GroundOpenMvsCpuDenseEngine.CountUndistortedImages(workspace) == 1,
        "OpenMVS workspace validation must recursively detect nested undistorted images.");
    File.Delete(Path.Combine(images, "frame-001.jpg"));
    Require(ExpertNormCAD.Engines.GroundOpenMvsCpuDenseEngine.CountUndistortedImages(workspace) == 0,
        "OpenMVS workspace validation must reject a nested folder containing no image files.");
}

static void TestGroundOpenMvsCpuArguments()
{
    var args = Hce600SelectedBlockRunner.BuildSelectedBlockDensifyArguments(
        @"C:\\work\\scene.mvs", 2);
    Require(args.SequenceEqual(new[] { @"C:\\work\\scene.mvs", "--max-threads", "2", "--resolution-level", "1",
            "--number-views-fuse", "3", "--filter-point-cloud", "1" }),
        "Selected-block CPU OpenMVS must preserve the pinned Level 1 and two-thread limit while enabling three-view fusion and strict point-cloud filtering.");
    var level2 = ExpertNormCAD.Engines.GroundOpenMvsCpuDenseEngine.BuildCpuDensifyArguments(
        @"C:\\work\\scene.mvs", 6, ExpertNormCAD.Engines.GroundOpenMvsCpuDenseEngine.DenseAlgorithm.CpuPatchMatch, 2);
    var safeRetryArgs = ExpertNormCAD.Engines.GroundOpenMvsCpuDenseEngine.BuildSafeDensifyRetryArguments(@"C:\\work\\scene.mvs");
    Require(safeRetryArgs.SequenceEqual(new[] { @"C:\\work\\scene.mvs", "--max-threads", "1", "--resolution-level", "2", "--number-views", "4", "--number-views-fuse", "3", "--filter-point-cloud", "1" }),
        "OpenMVS safe retry must use one CPU thread, resolution level 2, four views, three fuse views and strict point-cloud filtering.");
    int densifyCalls = 0;
    var retryResult = ExpertNormCAD.Engines.GroundOpenMvsCpuDenseEngine.RunDensifyWithSingleSafeRetry(
        level2, @"C:\\work\\scene.mvs", args =>
        {
            densifyCalls++;
            return densifyCalls == 1
                ? (false, "ExitCode=-1073740791 (0xC0000409)")
                : (true, "safe retry succeeded");
        });
    Require(retryResult.Success && retryResult.Retried && densifyCalls == 2 &&
            retryResult.Message.Contains("0xC0000409", StringComparison.Ordinal),
        "An OpenMVS 0xC0000409 failure must trigger exactly one safe retry and preserve the original failure in diagnostics.");
    Require(level2.Contains("--resolution-level") && level2[Array.IndexOf(level2.ToArray(), "--resolution-level") + 1] == "2",
        "OpenMVS Level 2 must be supported for Balanced CPU densification.");
    Require(ExpertNormCAD.Engines.GroundOpenMvsCpuDenseEngine.ResolveDensifyResolutionLevel(1, true) == 2 &&
            ExpertNormCAD.Engines.GroundOpenMvsCpuDenseEngine.ResolveDensifyResolutionLevel(1, false) == 1,
        "Balanced mode must promote DensifyPointCloud to quarter-resolution while conservative mode keeps its requested level.");
    bool invalidLevelRejected = false;
    try { ExpertNormCAD.Engines.GroundOpenMvsCpuDenseEngine.BuildCpuDensifyArguments("scene.mvs", 2, resolutionLevel: 3); }
    catch (ArgumentOutOfRangeException) { invalidLevelRejected = true; }
    Require(invalidLevelRejected, "Unsupported resolution levels must be rejected before starting OpenMVS.");
    Require(!args.Contains("--cuda-device", StringComparer.OrdinalIgnoreCase),
        "CPU OpenMVS arguments must never contain --cuda-device.");
    Require(Hce600SelectedBlockRunner.SelectedBlockDenseAlgorithm ==
            ExpertNormCAD.Engines.GroundOpenMvsCpuDenseEngine.DenseAlgorithm.CpuPatchMatch,
        "Selected-block runner must remain pinned to the CPU PatchMatch implementation.");
    bool rejected = false;
    try
    {
        ExpertNormCAD.Engines.GroundOpenMvsCpuDenseEngine.BuildCpuDensifyArguments("scene.mvs", 17);
    }
    catch (ArgumentOutOfRangeException) { rejected = true; }
    Require(rejected, "OpenMVS argument builder must reject worker counts above the supported sixteen-thread ceiling.");
    var sparsePlyExportArgs = Hce600BlockStitchEngine.BuildSparsePlyExportArguments(
        @"C:\\work\\sparse_mapper\\0", @"C:\\work\\sparse_fallback.ply");
    Require(sparsePlyExportArgs.SequenceEqual(new[] { "model_converter", "--input_path",
            @"C:\\work\\sparse_mapper\\0", "--output_path", @"C:\\work\\sparse_fallback.ply", "--output_type", "PLY" }),
        "COLMAP sparse fallback must export to an explicit .ply file path, not a directory.");
    bool invalidPlyOutputRejected = false;
    try { _ = Hce600BlockStitchEngine.BuildSparsePlyExportArguments(@"C:\\work\\sparse_mapper\\0", @"C:\\work\\fallback_folder"); }
    catch (ArgumentException) { invalidPlyOutputRejected = true; }
    Require(invalidPlyOutputRejected, "Sparse fallback export must reject a directory path without a .ply extension.");
    Require(Hce600BlockStitchEngine.CanResumeFromSavedMapper(true, true) &&
            Hce600BlockStitchEngine.CanResumeFromSavedMapper(true, true) &&
            Hce600BlockStitchEngine.ShouldUseSparsePlyFallback(false, 0.676) &&
            !Hce600BlockStitchEngine.ShouldUseSparsePlyFallback(false, 1.0) &&
            !Hce600BlockStitchEngine.ShouldUseSparsePlyFallback(true, 0.5),
        "Pooled recovery must reuse sparse_mapper/0 despite an existing dense scene and allow sparse PLY fallback only after a failed dense build with reprojection <1 px.");
}

static void TestHce600SelectedBlockRunnerArguments()
{
    var matcher = Hce600SelectedBlockRunner.BuildMatcherArguments(@"C:\\isolated\\database.db", 4);
    Require(matcher[0] == "exhaustive_matcher" &&
        matcher.Contains("--database_path") &&
        matcher.Contains("--FeatureMatching.use_gpu") &&
        matcher.Contains("--FeatureMatching.num_threads") &&
        matcher.Contains("0"),
        "Selected-block SfM must use COLMAP 4.1.1 FeatureMatching CPU options.");
    Require(!matcher.Any(x => x.Contains("SiftMatching", StringComparison.OrdinalIgnoreCase)),
        "Selected-block matching must not pass legacy SiftMatching options.");
    var spatialMatcher = Hce600SelectedBlockRunner.BuildSpatialMatcherArguments(@"C:\\isolated\\database.db", 3);
    Require(spatialMatcher[0] == "spatial_matcher" &&
        spatialMatcher.Contains("--database_path") &&
        spatialMatcher.Contains("--FeatureMatching.use_gpu") &&
        spatialMatcher.Contains("--FeatureMatching.num_threads") &&
        spatialMatcher.Contains("0"),
        "Recovery spatial matching must use COLMAP's spatial_matcher with CPU feature matching.");
    var sequentialMatcher = Hce600SelectedBlockRunner.BuildSequentialMatcherArguments(@"C:\\isolated\\database.db", 2);
    Require(sequentialMatcher[0] == "sequential_matcher" &&
        sequentialMatcher.Contains("--database_path") &&
        sequentialMatcher.Contains("--FeatureMatching.use_gpu") &&
        sequentialMatcher.Contains("--FeatureMatching.num_threads") &&
        sequentialMatcher.Contains("0"),
        "Recovery sequence matching must use COLMAP's sequential_matcher with CPU feature matching.");
    var pooledMapper = Hce600BlockStitchEngine.BuildPooledPosePriorMappingArguments(
        "database.db", "images", "sparse", 4);
    string PooledArg(string name) => pooledMapper[Array.IndexOf(pooledMapper.ToArray(), name) + 1];
    Require(pooledMapper[0] == "mapper" &&
        PooledArg("--Mapper.init_min_num_inliers") == "30" &&
        PooledArg("--Mapper.abs_pose_min_num_inliers") == "12" &&
        PooledArg("--Mapper.abs_pose_min_inlier_ratio") == "0.15" &&
        PooledArg("--Mapper.multiple_models") == "0" &&
        PooledArg("--Mapper.ba_refine_focal_length") == "0" &&
        PooledArg("--Mapper.ba_refine_extra_params") == "0" &&
        PooledArg("--Mapper.init_min_tri_angle") == "4.0" &&
        PooledArg("--Mapper.tri_min_angle") == "1.5" &&
        PooledArg("--Mapper.abs_pose_max_error") == "24.0" &&
        !pooledMapper.Contains("--overwrite_priors_covariance") &&
        !pooledMapper.Contains("--prior_position_std_x"),
        "Pooled GroundHce600 must use a free-frame ordinary mapper, fixed calibrated focal/distortion, 4-degree initialization parallax and relaxed 24 px PnP.");
    var pooledFallback = Hce600BlockStitchEngine.BuildPooledPosePriorMappingArguments(
        "database.db", "images", "sparse", 4, usePosePriors: false);
    Require(pooledFallback.SequenceEqual(pooledMapper),
        "GroundHce600 must not switch back to a pose-prior path for mapper fallback.");
    Require(Hce600RansacSim3.MinimumInliers == 6 &&
        Hce600RansacSim3.InlierPlanThresholdMeters == 0.10 &&
        Hce600RansacSim3.InlierHeightThresholdMeters == 0.10,
        "Pooled alignment must use C# RANSAC/Umeyama with six cameras and 10 cm plan/height inliers.");
    var uavPooledMapper = Hce600BlockStitchEngine.BuildPooledPosePriorMappingArguments(
        "database.db", "images", "sparse", 4, captureProfile: Hce600CaptureProfile.UavDrone);
    string UavPooledArg(string name) => uavPooledMapper[Array.IndexOf(uavPooledMapper.ToArray(), name) + 1];
    Require(UavPooledArg("--Mapper.init_min_tri_angle") == "5.0" &&
        UavPooledArg("--Mapper.abs_pose_max_error") == "12.0" &&
        UavPooledArg("--Mapper.filter_max_reproj_error") == "4.0",
        "UavDrone preset retains aerial-scene constraints and remains separate from GroundHce600.");
    Require(Hce600BlockStitchEngine.MinimumPooledRegisteredImages(40) == 10 &&
        Hce600BlockStitchEngine.MinimumPooledRegisteredImages(161) == 33 &&
        Hce600BlockStitchEngine.MinimumPooledRegisteredImages(500) == 100 &&
        !Hce600BlockStitchEngine.IsPooledSparseModelUsable(2, 161) &&
        !Hce600BlockStitchEngine.IsPooledSparseModelUsable(32, 161) &&
        Hce600BlockStitchEngine.IsPooledSparseModelUsable(33, 161) &&
        !Hce600BlockStitchEngine.IsPooledSparseModelUsable(9, 20) &&
        Hce600BlockStitchEngine.IsPooledSparseModelUsable(10, 20),
        "Pooled sparse QA must enforce at least 10 registered images and at least 20 percent of input frames, and reject 2/161 before OpenMVS.");

    var mapper = Hce600SelectedBlockRunner.BuildSelectedBlockMappingArguments(
        "database.db", "images", "sparse", 4, calibratedCamera: true);
    Require(mapper[0] == "pose_prior_mapper" &&
        !mapper.Any(x => x.Contains("SiftMatching", StringComparison.OrdinalIgnoreCase) ||
                         x.Contains("FeatureMatching", StringComparison.OrdinalIgnoreCase)),
        "Selected-block recovery must use COLMAP pose_prior_mapper as the primary mapping command.");
    string Arg(string[] args, string name) => args[Array.IndexOf(args, name) + 1];
    Require(Arg(mapper.ToArray(), "--Mapper.init_min_num_inliers") == "30" &&
        Arg(mapper.ToArray(), "--Mapper.init_min_tri_angle") == "1.5" &&
        Arg(mapper.ToArray(), "--Mapper.tri_min_angle") == "1.5" &&
        Arg(mapper.ToArray(), "--Mapper.abs_pose_max_error") == "16.0" &&
        !mapper.Contains("--Mapper.filter_max_reproj_error") &&
        Arg(mapper.ToArray(), "--Mapper.abs_pose_min_num_inliers") == "12" &&
        Arg(mapper.ToArray(), "--Mapper.abs_pose_min_inlier_ratio") == "0.15" &&
        Arg(mapper.ToArray(), "--Mapper.multiple_models") == "0" &&
        Arg(mapper.ToArray(), "--overwrite_priors_covariance") == "1" &&
        Arg(mapper.ToArray(), "--Mapper.ba_refine_focal_length") == "0" &&
        Arg(mapper.ToArray(), "--Mapper.ba_refine_extra_params") == "0" &&
        Arg(mapper.ToArray(), "--prior_position_std_x") == "0.15" &&
        Arg(mapper.ToArray(), "--prior_position_std_y") == "0.15" &&
        Arg(mapper.ToArray(), "--prior_position_std_z") == "0.25",
        "Selected-block GroundHce600 profile must use relaxed ground thresholds, RTK prior covariance, one model, and hold verified camera calibration fixed.");
    var selectedUavMapper = Hce600SelectedBlockRunner.BuildSelectedBlockMappingArguments(
        "database.db", "images", "sparse", 4, calibratedCamera: true,
        captureProfile: Hce600CaptureProfile.UavDrone);
    Require(Arg(selectedUavMapper.ToArray(), "--Mapper.init_min_tri_angle") == "5.0" &&
        Arg(selectedUavMapper.ToArray(), "--Mapper.abs_pose_max_error") == "12.0" &&
        Arg(selectedUavMapper.ToArray(), "--Mapper.filter_max_reproj_error") == "4.0",
        "Selected-block UavDrone profile must be isolated from the GroundHce600 thresholds.");
    var fallbackMapper = Hce600SelectedBlockRunner.BuildSelectedBlockMappingArguments(
        "database.db", "images", "sparse", 4, calibratedCamera: true, usePosePriors: false);
    Require(fallbackMapper[0] == "mapper" &&
        !fallbackMapper.Contains("--overwrite_priors_covariance"),
        "Ordinary mapper is only the explicit error fallback and must not receive pose-prior-only options.");
    var uncalibratedMapper = Hce600SelectedBlockRunner.BuildSelectedBlockMappingArguments(
        "database.db", "images", "sparse", 4, calibratedCamera: false);
    Require(Arg(uncalibratedMapper.ToArray(), "--Mapper.ba_refine_focal_length") == "1" &&
        Arg(uncalibratedMapper.ToArray(), "--Mapper.ba_refine_extra_params") == "1" &&
        Arg(uncalibratedMapper.ToArray(), "--Mapper.ba_refine_principal_point") == "0",
        "Without a verified camera.txt calibration, pose-prior mapper must retain focal/distortion refinement but keep principal point fixed.");
    Require(!matcher.Contains("feature_extractor", StringComparer.OrdinalIgnoreCase),
        "Selected-block SfM must not repeat Feature Extraction.");
    Require(!matcher.Any(x => x.Contains("cuda", StringComparison.OrdinalIgnoreCase)),
        "Selected-block COLMAP matching must not request CUDA.");

    var undistorter = Hce600SelectedBlockRunner.BuildUndistorterArguments("images", "sparse", "dense");
    Require(undistorter[0] == "image_undistorter" && undistorter.Contains("COLMAP"),
        "Selected-block SfM must export the mapper result as a COLMAP workspace.");
    Require(!undistorter.Any(x => x.Contains("cuda", StringComparison.OrdinalIgnoreCase)),
        "Selected-block undistorter must not request CUDA.");

    bool rejected = false;
    try { Hce600SelectedBlockRunner.BuildMatcherArguments("database.db", 9); }
    catch (ArgumentOutOfRangeException) { rejected = true; }
    Require(rejected, "Selected-block matcher must enforce the bounded thread count.");
}

static void WriteSyntheticSparseModel(string directory, int registeredImages, int pointCount, double reprojectionError)
{
    Directory.CreateDirectory(directory);
    File.WriteAllBytes(Path.Combine(directory, "cameras.bin"), new byte[32]);
    using (var stream = File.Create(Path.Combine(directory, "images.bin")))
    using (var writer = new BinaryWriter(stream))
    {
        writer.Write((ulong)registeredImages);
        for (int i = 0; i < registeredImages; i++)
        {
            writer.Write(i + 1);
            writer.Write(1.0); writer.Write(0.0); writer.Write(0.0); writer.Write(0.0);
            writer.Write(0.0); writer.Write(0.0); writer.Write(0.0);
            writer.Write(1);
            writer.Write(System.Text.Encoding.UTF8.GetBytes("frame_" + (i + 1).ToString("D3", CultureInfo.InvariantCulture) + ".jpg"));
            writer.Write((byte)0);
            writer.Write((ulong)0);
        }
    }
    using (var stream = File.Create(Path.Combine(directory, "points3D.bin")))
    using (var writer = new BinaryWriter(stream))
    {
        writer.Write((ulong)pointCount);
        for (int i = 0; i < pointCount; i++)
        {
            writer.Write((ulong)(i + 1));
            writer.Write((double)i); writer.Write(0.0); writer.Write(1.0);
            writer.Write((byte)100); writer.Write((byte)120); writer.Write((byte)140);
            writer.Write(reprojectionError);
            writer.Write((ulong)0);
        }
    }
}

static void TestHce600SparseModelSelection(string root)
{
    string sparse = Path.Combine(root, "sparse-model-selection");
    WriteSyntheticSparseModel(Path.Combine(sparse, "0"), 16, 40, 0.8);
    WriteSyntheticSparseModel(Path.Combine(sparse, "1"), 20, 50, 0.9);
    WriteSyntheticSparseModel(Path.Combine(sparse, "2"), 18, 60, 0.2);
    var selected = Hce600SelectedBlockRunner.SelectBestSparseModel(sparse);
    Require(Path.GetFileName(selected.Directory) == "1" && selected.RegisteredImages == 20 &&
        selected.PointCount == 50 && Math.Abs(selected.MeanReprojectionError - 0.9) < 1e-9,
        "Sparse selection must prefer the model with the most registered cameras, then use reprojection quality as a tie-breaker.");
    WriteSyntheticSparseModel(Path.Combine(sparse, "3"), 20, 50, 3.0);
    WriteSyntheticSparseModel(Path.Combine(sparse, "4"), 20, 55, 0.4);
    var tied = Hce600SelectedBlockRunner.SelectBestSparseModel(sparse);
    Require(Path.GetFileName(tied.Directory) == "4",
        "Equal-camera sparse models must prefer lower mean reprojection error.");
}

static void TestHce600OutputSourceGuard(string root)
{
    string source = Path.Combine(root, "source-tree-guard");
    Directory.CreateDirectory(source);
    bool rejected = false;
    try
    {
        Hce600BlockStitchEngine.RunAsync(
            source, Path.Combine(source, "results"), 200, 30, 4, 2500, 1, CancellationToken.None)
            .GetAwaiter().GetResult();
    }
    catch (InvalidOperationException ex) when (ex.Message.Contains("внутри исходной папки", StringComparison.OrdinalIgnoreCase))
    {
        rejected = true;
    }
    Require(rejected, "HCE600 must reject an output directory inside the source export tree.");
}

static void TestPhotogrammetryWatchdogPolicy()
{
    TimeSpan total = PhotogrammetryWatchdogPolicy.DefaultStageTimeout;
    Require(!PhotogrammetryWatchdogPolicy.ShouldTerminate(TimeSpan.FromMinutes(14.9),
            TimeSpan.FromMinutes(2.9), true, TimeSpan.FromMinutes(20), total),
        "Watchdog must not terminate before either idle threshold.");

    bool cpuBusy = PhotogrammetryWatchdogPolicy.IsOpenMvsWorkActive(16.23, false, false);
    Require(cpuBusy && !PhotogrammetryWatchdogPolicy.ShouldTerminate(TimeSpan.FromMinutes(15),
            TimeSpan.Zero, false, TimeSpan.FromMinutes(20), total, activeWorkDetected: cpuBusy),
        "OpenMVS must not be killed after 15 minutes of silent stdout while CPU usage remains above 1%.");

    bool depthMapOrLogChanged = PhotogrammetryWatchdogPolicy.IsOpenMvsWorkActive(0.0, false, true);
    Require(depthMapOrLogChanged && !PhotogrammetryWatchdogPolicy.ShouldTerminate(TimeSpan.FromMinutes(15),
            TimeSpan.FromMinutes(10), true, TimeSpan.FromMinutes(20), total, activeWorkDetected: depthMapOrLogChanged),
        "OpenMVS depth*.dmap or DensifyPointCloud*.log updates must suppress both idle watchdogs even when CPU is momentarily near zero.");

    bool ioWriteIncreased = PhotogrammetryWatchdogPolicy.IsOpenMvsWorkActive(0.0, true, false);
    Require(ioWriteIncreased && !PhotogrammetryWatchdogPolicy.ShouldTerminate(TimeSpan.FromMinutes(15),
            TimeSpan.FromMinutes(1), true, TimeSpan.FromMinutes(20), total, activeWorkDetected: ioWriteIncreased),
        "Increasing process-tree io_write_bytes must count as active OpenMVS work.");
    Require(PhotogrammetryWatchdogPolicy.ShouldMonitorOpenMvsActivityFile("DensifyPointCloud-123.log") &&
            PhotogrammetryWatchdogPolicy.ShouldMonitorOpenMvsActivityFile("depth0001.dmap") &&
            !PhotogrammetryWatchdogPolicy.ShouldMonitorOpenMvsActivityFile(Path.Combine("logs", "densify-point-cloud.log")),
        "OpenMVS activity monitoring must include native depth maps/logs but exclude the supervisor's own periodic diagnostic log.");

    Require(PhotogrammetryWatchdogPolicy.ShouldTerminate(TimeSpan.Zero,
            TimeSpan.FromMinutes(3), true, TimeSpan.FromMinutes(20), total),
        "Watchdog must terminate a genuinely idle process after 3 minutes of near-zero CPU.");
    Require(PhotogrammetryWatchdogPolicy.ShouldTerminate(TimeSpan.FromMinutes(15),
            TimeSpan.Zero, false, TimeSpan.FromMinutes(20), total),
        "Watchdog must terminate a silent process after 15 minutes when no monitored files, CPU or IO show activity.");
    Require(!PhotogrammetryWatchdogPolicy.ShouldTerminate(TimeSpan.FromMinutes(15),
            TimeSpan.Zero, false, TimeSpan.FromMinutes(20), total, activeWorkDetected: true),
        "OpenMVS activity must not suppress the independent overall stage timeout.");
    Require(!PhotogrammetryWatchdogPolicy.ShouldTerminate(TimeSpan.Zero,
            TimeSpan.Zero, false, TimeSpan.FromHours(1).Add(TimeSpan.FromMinutes(59)), PhotogrammetryWatchdogPolicy.MatchesImporterTimeout),
        "A live matches_importer must be allowed to run for at least two hours.");
    Require(PhotogrammetryWatchdogPolicy.ShouldTerminate(TimeSpan.Zero,
            TimeSpan.Zero, false, PhotogrammetryWatchdogPolicy.MatchesImporterTimeout, PhotogrammetryWatchdogPolicy.MatchesImporterTimeout),
        "The two-hour importer timeout must remain a final emergency ceiling.");
    Require(PhotogrammetryWatchdogPolicy.ShouldTerminate(TimeSpan.Zero,
            TimeSpan.Zero, false, total, total),
        "Watchdog must enforce the overall per-stage emergency timeout.");
    Require(PhotogrammetryWatchdogPolicy.MatchesImporterTimeout == TimeSpan.FromHours(2),
        "matches_importer must have a two-hour emergency timeout.");
    Require(!PhotogrammetryWatchdogPolicy.ShouldFailBalancedJobObject(rootAssignedToJobObject: true, rootExitedSuccessfully: false),
        "A root process already attached to the Job Object must not fail because a short-lived child disappeared during assignment.");
    Require(!PhotogrammetryWatchdogPolicy.ShouldFailBalancedJobObject(rootAssignedToJobObject: false, rootExitedSuccessfully: true),
        "A launcher that already exited successfully must not be reported as a CPU cap failure.");
    Require(PhotogrammetryWatchdogPolicy.ShouldFailBalancedJobObject(rootAssignedToJobObject: false, rootExitedSuccessfully: false),
        "A live root process without Job Object assignment must remain a blocking Balanced-mode failure.");
}

static void TestGroundOpenMvsDensifyPolicy(string root)
{
    Require(GroundOpenMvsCpuDenseEngine.ResolveDensifyThreadCount(12, balancedMode: true) == 6,
        "Balanced mode on the 12-logical-CPU Ryzen 5 5560U must use six OpenMVS densification workers.");
    Require(GroundOpenMvsCpuDenseEngine.ResolveDensifyThreadCount(16, balancedMode: true) == 8,
        "Balanced mode may scale to eight OpenMVS workers on a 16-logical-CPU machine.");
    Require(GroundOpenMvsCpuDenseEngine.ResolveDensifyThreadCount(12, balancedMode: false) == 2,
        "Non-balanced mode must retain the conservative two-worker cap.");

    var balancedArgs = GroundOpenMvsCpuDenseEngine.BuildCpuDensifyArguments("scene.mvs", 6);
    int threadsIndex = balancedArgs.ToList().IndexOf("--max-threads");
    Require(threadsIndex >= 0 && balancedArgs[threadsIndex + 1] == "6",
        "Balanced OpenMVS DensifyPointCloud arguments must pass --max-threads 6.");

    string colmapWorkspace = Path.Combine(root, "openmvs-resume-colmap");
    string images = Path.Combine(colmapWorkspace, "images", "task");
    Directory.CreateDirectory(images);
    for (int i = 0; i < 4; i++)
        File.WriteAllBytes(Path.Combine(images, "frame_" + i.ToString("D2", CultureInfo.InvariantCulture) + ".jpg"), new byte[] { 1, 2, 3 });
    Require(GroundOpenMvsCpuDenseEngine.CountUndistortedImages(colmapWorkspace) == 4,
        "Resume must recognize the already prepared nested COLMAP undistorted images.");

    string openMvsWorkspace = Path.Combine(root, "openmvs-resume-workspace");
    Directory.CreateDirectory(openMvsWorkspace);
    File.WriteAllBytes(Path.Combine(openMvsWorkspace, "scene.mvs"), new byte[512]);
    File.WriteAllBytes(Path.Combine(openMvsWorkspace, "depth0001.dmap"), new byte[64]);
    File.WriteAllBytes(Path.Combine(openMvsWorkspace, "depth0002.dmap"), new byte[64]);
    File.WriteAllText(Path.Combine(openMvsWorkspace, "DensifyPointCloud-resume.log"), "depth map progress", new UTF8Encoding(false));
    Require(GroundOpenMvsCpuDenseEngine.CountOpenMvsDepthMaps(openMvsWorkspace) == 2 &&
            File.Exists(Path.Combine(openMvsWorkspace, "scene.mvs")) &&
            File.Exists(Path.Combine(openMvsWorkspace, "depth0001.dmap")) &&
            File.Exists(Path.Combine(openMvsWorkspace, "depth0002.dmap")),
        "Resume inventory must retain the imported scene and partially computed depth maps for OpenMVS reuse.");
}
static void TestPhotoFilter(string root)
{
    string task = Path.Combine(root, "filter");
    Directory.CreateDirectory(task);
    string[] names = { "same-a.jpg", "same-b.jpg", "different-near.jpg", "far-duplicate.jpg" };
    for (int i = 0; i < names.Length; i++)
    {
        using var image = new Mat(180, 240, MatType.CV_8UC3);
        for (int y = 0; y < image.Rows; y++)
            for (int x = 0; x < image.Cols; x++)
            {
                Vec3b pixel = i == 2
                    ? new Vec3b((byte)((x * 7 + y * 3) % 255), (byte)((x * 2 + y * 11) % 255), (byte)((x * 13 + y) % 255))
                    : new Vec3b((byte)((x + y) % 255), (byte)((x * 2 + y) % 255), (byte)((x + y * 3) % 255));
                image.Set(y, x, pixel);
            }
        Cv2.ImWrite(Path.Combine(task, names[i]), image);
    }
    string sidecar = "ImgName,Northing,Easting,Elevation,Roll,Pitch,Yaw\n" +
        "same-a.jpg,357000.00,140000.00,10,0,0,0\n" +
        "same-b.jpg,357000.10,140000.10,10,0,0,0\n" +
        "different-near.jpg,357000.20,140000.20,10,0,0,30\n" +
        "far-duplicate.jpg,357010.00,140010.00,10,0,0,0\n";
    File.WriteAllText(Path.Combine(task, "posFile_NE.txt"), sidecar);
    string[] images = names.Select(n => Path.Combine(task, n)).ToArray();
    string report = Path.Combine(root, "filter-report.csv");
    var result = Hce600PhotoPreFilter.Filter(task, images, report);
    Require(result.InputCount == 4, "Filter input count mismatch.");
    Require(result.ExcludedCount == 1, "Expected exactly one near-identical frame to be excluded.");
    Require(result.SelectedImages.Any(p => p.EndsWith("different-near.jpg", StringComparison.OrdinalIgnoreCase)),
        "A visually different nearby frame must be retained.");
    Require(result.SelectedImages.Any(p => p.EndsWith("far-duplicate.jpg", StringComparison.OrdinalIgnoreCase)),
        "A spatially distant frame must be retained.");
    Require(result.ElapsedMilliseconds >= 0 && File.Exists(report), "Filter timing/report missing.");
}

static void TestSmartFrameFilter(string root)
{
    string task = Path.Combine(root, "smart-filter");
    Directory.CreateDirectory(task);
    string[] names = { "base.jpg", "duplicate.jpg", "turn.jpg", "tilt.jpg", "float.jpg",
        "spike-before.jpg", "spike.jpg", "spike-after.jpg", "blur.jpg", "overexposed.jpg" };
    for (int i = 0; i < names.Length; i++)
    {
        using var image = new Mat(960, 1280, MatType.CV_8UC1);
        for (int y = 0; y < image.Rows; y++)
            for (int x = 0; x < image.Cols; x++)
                image.Set(y, x, (byte)(((x / 32 + y / 32) % 2 == 0) ? 20 + (i % 3) * 5 : 230 - (i % 3) * 5));
        if (i == 8) Cv2.GaussianBlur(image, image, new Size(201, 201), 0);
        if (i == 9) image.SetTo(new Scalar(255));
        Cv2.ImWrite(Path.Combine(task, names[i]), image);
    }
    string[] rows =
    {
        "ImgName,Northing,Easting,Elevation,Roll,Pitch,Yaw,SolutionStatus",
        "base.jpg,200,100,10,0,0,0,Fixed",
        "duplicate.jpg,200,100.10,10,0,0,0,Fixed",
        "turn.jpg,200,100.20,10,0,0,45,Fixed",
        "tilt.jpg,200,100.70,10,26,0,45,Fixed",
        "float.jpg,200,101.00,10,0,0,45,Float",
        "spike-before.jpg,200,102.00,10,0,0,45,Fixed",
        "spike.jpg,200,102.60,10.50,0,0,45,Fixed",
        "spike-after.jpg,200,103.20,10,0,0,45,Fixed",
        "blur.jpg,200,105.00,10,0,0,45,Fixed",
        "overexposed.jpg,200,106.00,10,0,0,45,Fixed"
    };
    File.WriteAllLines(Path.Combine(task, "posFile_NE.txt"), rows);
    string[] images = names.Select(n => Path.Combine(task, n)).ToArray();
    var defaultOptions = new Hce600SmartFrameFilter.Options();
    Require(!defaultOptions.Enabled,
        "Strict HCE600 smart filtering must be disabled by default.");
    string defaultCsv = Path.Combine(root, "smart-filter-default-off.csv");
    var defaultResult = Hce600SmartFrameFilter.Filter(task, images, defaultCsv, defaultOptions);
    Require(defaultResult.SelectedImages.Count == images.Length && defaultResult.ExcludedImages.Count == 0,
        "Default-off filtering must preserve every valid ImageTask frame.");

    string intakeTask = Path.Combine(root, "smart-filter-default-validation");
    Directory.CreateDirectory(intakeTask);
    string validJpg = Path.Combine(intakeTask, "valid.jpg");
    File.Copy(images[0], validJpg);
    string corruptJpg = Path.Combine(intakeTask, "corrupt.jpg");
    File.WriteAllBytes(corruptJpg, new byte[] { 1, 2, 3, 4, 5 });
    string zeroJpg = Path.Combine(intakeTask, "zero.jpg");
    File.Copy(images[0], zeroJpg);
    File.WriteAllLines(Path.Combine(intakeTask, "posFile_NE.txt"), new[]
    {
        "ImgName,Northing,Easting,Elevation,Yaw",
        "valid.jpg,200,100,10,0",
        "corrupt.jpg,201,101,11,0",
        "zero.jpg,0,0,0,0"
    });
    var defaultValidation = Hce600SmartFrameFilter.Filter(intakeTask,
        new[] { validJpg, corruptJpg, zeroJpg },
        Path.Combine(root, "smart-filter-default-validation.csv"), defaultOptions);
    Require(defaultValidation.SelectedImages.Count == 1 &&
            defaultValidation.SelectedImages[0] == validJpg &&
            defaultValidation.ExcludedByReason.GetValueOrDefault("invalid_jpg") == 1 &&
            defaultValidation.ExcludedByReason.GetValueOrDefault("invalid_coordinates") == 1,
        "Default-off mode must exclude only undecodable JPGs and zero/NaN E/N/H, not apply strict quality/pose thresholds.");
    string csv = Path.Combine(root, "smart-filter.csv");
    var result = Hce600SmartFrameFilter.Filter(task, images, csv,
        new Hce600SmartFrameFilter.Options(Enabled: true));
    Require(result.InputCount == 10 && result.SelectedImages.Count == 4,
        "Smart filter must retain the base, in-place yaw turn and the two valid GNSS neighbours.");
    Require(result.ExcludedByReason.GetValueOrDefault("duplicate_stationary") == 1,
        "A same-position/same-yaw stationary duplicate must be excluded.");
    Require(result.ExcludedByReason.GetValueOrDefault("pole_tilt") == 1,
        "A pole tilt above 25 degrees must be excluded.");
    Require(result.ExcludedByReason.GetValueOrDefault("gnss_non_fixed") == 1,
        "A non-Fixed GNSS solution must be excluded from exact pooled calculation.");
    Require(result.ExcludedByReason.GetValueOrDefault("gnss_spike") == 1,
        "An isolated GNSS height spike above 0.30 m must be excluded.");
    Require(result.ExcludedByReason.GetValueOrDefault("blur") == 1,
        "A visibly blurred frame must be excluded.");
    Require(result.ExcludedByReason.GetValueOrDefault("exposure") == 1,
        "A critically overexposed frame must be excluded.");
    Require(result.SelectedImages.Any(p => p.EndsWith("turn.jpg", StringComparison.OrdinalIgnoreCase)),
        "An in-place camera rotation must be retained for tie coverage.");
    Require(File.Exists(csv) && File.Exists(Path.ChangeExtension(csv, ".json")) &&
            File.Exists(Path.ChangeExtension(csv, ".txt")),
        "Smart frame filter must write CSV, JSON and text reports.");
    string floorCsv = Path.Combine(root, "smart-filter-floor.csv");
    var floor = Hce600SmartFrameFilter.Filter(task, images, floorCsv,
        new Hce600SmartFrameFilter.Options(Enabled: true), minimumAcceptedCount: 8);
    Require(floor.SelectedImages.Count >= 8 && floor.SelectedImages.Count <= images.Length,
        "Selected-block filtering must preserve the configured minimum frame floor.");
    Require(floor.SelectedImages.All(File.Exists) &&
            File.Exists(Path.ChangeExtension(floorCsv, ".json")) &&
            File.ReadAllText(Path.ChangeExtension(floorCsv, ".txt")).Contains("MINIMUM-FRAME POLICY", StringComparison.Ordinal),
        "Minimum-frame fallback must keep source images and explain any threshold relaxation/restoration in reports.");
}

static void TestGeoreference(string root)
{
    string task = Path.Combine(root, "geo");
    Directory.CreateDirectory(task);
    string imagesTxt = Path.Combine(root, "images.txt");
    string densePly = Path.Combine(root, "dense.ply");
    string outputPly = Path.Combine(root, "geo.ply");
    string report = Path.Combine(root, "geo-report.csv");
    const double q = 0.7071067811865476;
    const double scale = 2.4;
    const double angle = 0.37;
    var lines = new List<string>();
    var poses = new List<string> { "ImgName,Northing,Easting,Elevation,Roll,Pitch,Yaw" };
    for (int i = 0; i < 12; i++)
    {
        double x = i * 1.7;
        double y = Math.Sin(i * 0.55) * 2.3 + i * 0.12;
        double z = 0.0;
        double tx = -x, ty = z, tz = -y;
        string sourceName = "source_" + (i + 1).ToString("D2", CultureInfo.InvariantCulture) + ".jpg";
        // Recovered task DBs may namespace image names (task_XX/...), while
        // posFile_NE.txt retains the original basename. Resolve only unique basenames.
        lines.Add($"{i + 1} {q.ToString("R", CultureInfo.InvariantCulture)} {q.ToString("R", CultureInfo.InvariantCulture)} 0 0 {tx.ToString("R", CultureInfo.InvariantCulture)} {ty.ToString("R", CultureInfo.InvariantCulture)} {tz.ToString("R", CultureInfo.InvariantCulture)} 1 task_16/{sourceName}");
        lines.Add("");
        double east = 5123.0 + scale * (Math.Cos(angle) * x - Math.Sin(angle) * y);
        double north = 8765.0 + scale * (Math.Sin(angle) * x + Math.Cos(angle) * y);
        poses.Add($"{sourceName},{north.ToString("R", CultureInfo.InvariantCulture)},{east.ToString("R", CultureInfo.InvariantCulture)},10,0,0,0");
    }
    File.WriteAllLines(imagesTxt, lines);
    File.WriteAllLines(Path.Combine(task, "posFile_NE.txt"), poses);
    File.WriteAllText(densePly, "ply\nformat ascii 1.0\nelement vertex 1\nproperty float x\nproperty float y\nproperty float z\nend_header\n2 3 1\n");
    string[] sources = Enumerable.Range(1, 12).Select(i => Path.Combine(task, "source_" + i.ToString("D2", CultureInfo.InvariantCulture) + ".jpg")).ToArray();
    var result = Hce600ColmapGeoreference.TryGeoreferenceBlock(imagesTxt, sources, task, densePly, outputPly, report);
    Require(result.Success, "Synthetic EN georeference failed: " + result.Message);
    Require(result.InlierCameraControls == 12, "Synthetic control cameras were not all accepted.");
    Require(result.SourceImageCount == 12 && result.SourceCoordinateRows == 12 &&
            result.RegisteredColmapCameras == 12 && result.RegisteredImagePathMatches == 12 &&
            result.PosFileNameMatches == 12 && result.ValidEnhPairs == 12,
        "Source posFile rows, source images, registered COLMAP cameras and matched E/N/H pairs must be reported independently.");
    Require(File.Exists(report + ".matching.json") &&
            File.ReadAllText(report + ".matching.json").Contains("\"registeredColmapCameraPoses\": 12") &&
            File.ReadAllText(report + ".matching.json").Contains("\"sourcePosFileCoordinateRows\": 12"),
        "Independent source-coordinate and registered-camera diagnostic report missing.");
    Require(result.RmsResidual < 0.001, "Synthetic transform residual is too large: " + result.RmsResidual);
    Require(result.HeightApplied && result.RmsHeightResidual < 0.001,
        "Synthetic local H plane was not applied or its residual is too large: " + result.RmsHeightResidual);
    Require(File.Exists(outputPly) && File.Exists(report) && File.Exists(report + ".json"),
        "Georeference outputs/reports missing.");
    string[] outputLines = File.ReadAllLines(outputPly);
    int end = Array.IndexOf(outputLines, "end_header");
    Require(end >= 0 && outputLines.Length > end + 1, "Transformed PLY is malformed.");
    string[] xyz = outputLines[end + 1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
    Require(double.Parse(xyz[0], CultureInfo.InvariantCulture) > 5000 &&
            double.Parse(xyz[1], CultureInfo.InvariantCulture) > 8600,
        "PLY vertices were not transformed into the expected local EN range.");
    Require(Math.Abs(double.Parse(xyz[2], CultureInfo.InvariantCulture) - 12.4) < 0.01,
        "PLY Z was not transformed into the local H frame using camera height controls.");
}


static void TestLocalCoordinatesIndex(string root)
{
    string task = Path.Combine(root, "local-coordinates");
    Directory.CreateDirectory(task);
    string[] names = { "frame-a.jpg", "frame-b.jpg" };
    foreach (string name in names) File.WriteAllBytes(Path.Combine(task, name), new byte[] { 1, 2, 3 });
    File.WriteAllText(Path.Combine(task, "posFile_NE.txt"),
        "ImgName,Easting,Northing,H,Roll,Pitch,Yaw\n" +
        "frame-a.jpg,140123.25,357456.50,82.375,0,0,0\n" +
        "frame-b.jpg,140124.25,357457.50,82.625,0,0,0\n" +
        "missing.jpg,140125,357458,82.875,0,0,0\n");
    string output = Path.Combine(root, "local-coordinates.csv");
    var result = Hce600LocalNeIndex.Build(task,
        names.Select(name => Path.Combine(task, name)), output);
    Require(result.ImagesMatched == 2 && result.ImagesMissing == 1 && result.ImagesAmbiguous == 0,
        "Local E/N/H frame-to-pose matching counts are incorrect.");
    string csv = File.ReadAllText(output);
    Require(result.ImagesWithCompleteEnh == 2 && result.ImagesWithoutEn == 0 &&
            result.ImagesWithoutHeight == 0,
        "Complete local E/N/H rows were not counted correctly.");
    Require(csv.Contains("Elevation_local_source") &&
            csv.Contains("140123.25") && csv.Contains("357456.5") && csv.Contains("82.375") &&
            csv.Contains("140124.25") && csv.Contains("357457.5") && csv.Contains("82.625") &&
            csv.Contains("LOCAL_ENH_PRESENT") && !csv.Contains("PREFIX_MISMATCH") &&
            !result.Warnings.Any(x => x.Contains("E=14", StringComparison.OrdinalIgnoreCase)),
        "Local E/N/H source values must be copied verbatim without coordinate conversion or arbitrary prefix warnings.");
}

static void TestCaptureProfileResolver(string root)
{
    string source = Path.Combine(root, "CaptureProfile");
    string task = Path.Combine(source, "ImageTask_01");
    Directory.CreateDirectory(task);
    Require(Hce600CaptureProfileResolver.IsGroundHce600Source(source),
        "An ImageTask folder itself must auto-detect GroundHce600.");
    File.WriteAllText(Path.Combine(task, "posFile_NE.txt"), "ImgName,Northing,Easting,Elevation\n");
    Require(Hce600CaptureProfileResolver.IsGroundHce600Source(source) &&
        Hce600CaptureProfileResolver.Resolve(source, Hce600CaptureProfile.UavDrone) == Hce600CaptureProfile.GroundHce600,
        "A posFile_NE.txt marker must force GroundHce600 even when the persisted profile is UAV.");
}

static void TestPooledBlockArchive(string root)
{
    string source = Path.Combine(root, "pooled-backup-source");
    string backup = Path.Combine(root, "pooled-backup");
    Directory.CreateDirectory(source);
    string payload = Path.Combine(source, "nested", "open-file.log");
    Directory.CreateDirectory(Path.GetDirectoryName(payload)!);
    File.WriteAllText(payload, "diagnostic payload");
    using var heldOpen = new FileStream(payload, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    string archivePath = Hce600PooledBlockArchive.CreateAndVerify(source, backup, "block-test", Array.Empty<string>());
    Require(Directory.Exists(source) && File.Exists(payload) && File.Exists(archivePath) &&
        File.Exists(archivePath + ".sha256.txt"),
        "Pooled backup must create a verified ZIP using shared reads and leave the source directory in place.");
}

static void TestColmapPosePriors(string root)
{
    string task = Path.Combine(root, "colmap-priors");
    string images = Path.Combine(task, "images");
    Directory.CreateDirectory(images);
    string database = Path.Combine(task, "database.db");
    var sourcePaths = new List<string>();
    var poseRows = new List<string> { "ImgName,Easting,Northing,Elevation,Roll,Pitch,Yaw" };
    using (var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + database))
    {
        connection.Open();
        using var create = connection.CreateCommand();
        create.CommandText = "CREATE TABLE images(image_id INTEGER PRIMARY KEY, name TEXT NOT NULL, camera_id INTEGER NOT NULL); CREATE TABLE pose_priors(pose_prior_id INTEGER PRIMARY KEY NOT NULL,corr_data_id INTEGER NOT NULL,corr_sensor_id INTEGER NOT NULL,corr_sensor_type INTEGER NOT NULL,position BLOB,position_covariance BLOB,gravity BLOB,coordinate_system INTEGER NOT NULL); CREATE UNIQUE INDEX pose_prior_data_assignment ON pose_priors(corr_data_id,corr_sensor_id,corr_sensor_type);";
        create.ExecuteNonQuery();
        for (int i = 1; i <= 4; i++)
        {
            string name = "frame_" + i.ToString("D2", CultureInfo.InvariantCulture) + ".jpg";
            string source = Path.Combine(task, name);
            File.WriteAllBytes(source, new byte[] { (byte)i, 2, 3 });
            sourcePaths.Add(source);
            poseRows.Add($"{name},{5000 + i},{8000 + i},{20 + i},0,0,0");
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO images(image_id,name,camera_id) VALUES($id,$name,1);";
            insert.Parameters.AddWithValue("$id", i);
            insert.Parameters.AddWithValue("$name", name);
            insert.ExecuteNonQuery();
        }
    }
    File.WriteAllLines(Path.Combine(task, "posFile_NE.txt"), poseRows);
    string report = Path.Combine(task, "pose-priors.csv");
    var result = Hce600ColmapPosePriors.ApplyLocalPositionPriors(database, task, sourcePaths, report);
    Require(result.Inserted == 4 && result.Usable, "Expected four COLMAP local position priors: " + result.Summary);
    using var verify = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + database);
    verify.Open();
    using var query = verify.CreateCommand();
    query.CommandText = "SELECT position,coordinate_system,corr_sensor_type FROM pose_priors ORDER BY corr_data_id;";
    using var reader = query.ExecuteReader();
    int count = 0;
    while (reader.Read())
    {
        byte[] blob = (byte[])reader["position"];
        Require(blob.Length == 24, "COLMAP position prior must contain three float64 values.");
        double east = BitConverter.Int64BitsToDouble(System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(blob.AsSpan(0, 8)));
        double north = BitConverter.Int64BitsToDouble(System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(blob.AsSpan(8, 8)));
        double height = BitConverter.Int64BitsToDouble(System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(blob.AsSpan(16, 8)));
        Require(Math.Abs(east - (5001 + count)) < 1e-9 &&
                Math.Abs(north - (8001 + count)) < 1e-9 &&
                Math.Abs(height - (21 + count)) < 1e-9,
            "COLMAP local position prior axis/order was changed.");
        Require(reader.GetInt32(1) == 1 && reader.GetInt32(2) == 0,
            "COLMAP prior must be Cartesian and associated with a camera sensor.");
        count++;
    }
    Require(count == 4 && File.Exists(report), "COLMAP prior rows/report missing.");
}

static void TestHce600CameraCalibration(string root)
{
    string path = Path.Combine(root, "camera.txt");
    File.WriteAllText(path,
        "width = 1600\nheight = 1200\nfx = 1565.1\nfy = 1565.1\npx = 777.3\npy = 603.0\n" +
        "k1=-0.0472270\nk2=0.2573310\nk3=-0.4776070\np1=-0.0012720\np2=0.0010820\n",
        new System.Text.UTF8Encoding(false));
    var calibration = Hce600CameraCalibration.Read(path);
    Require(calibration.IsUsable && calibration.Width == 1600 && calibration.Height == 1200,
        "HCE600 camera.txt intrinsics were not parsed.");
    Require(calibration.ColmapCameraModel == "FULL_OPENCV",
        "HCE600 k3 distortion must select COLMAP FULL_OPENCV.");
    string[] parameters = calibration.ToColmapParameters().Split(',');
    Require(parameters.Length == 12 &&
            Math.Abs(double.Parse(parameters[8], CultureInfo.InvariantCulture) - (-0.4776070)) < 1e-9 &&
            Math.Abs(double.Parse(parameters[6], CultureInfo.InvariantCulture) - (-0.0012720)) < 1e-9,
        "FULL_OPENCV distortion parameters/order were not preserved.");

    File.WriteAllText(path,
        "width=640\nheight=480\nfx=500\nfy=500\ncx=320\ncy=240\nk1=0.01\nk2=0.02\np1=0\np2=0\n",
        new System.Text.UTF8Encoding(false));
    var basic = Hce600CameraCalibration.Read(path);
    Require(basic.IsUsable && basic.ColmapCameraModel == "OPENCV" &&
            basic.ToColmapParameters().Split(',').Length == 8,
        "Basic OPENCV calibration must remain compatible.");

    string fingerprintA = Hce600CameraCalibration.GetCompatibilityFingerprint(path, "task-A");
    string fingerprintSame = Hce600CameraCalibration.GetCompatibilityFingerprint(path, "task-B");
    Require(fingerprintA == fingerprintSame,
        "Identical verified camera calibration must be compatible across ImageTask directories.");
    File.WriteAllText(path,
        "width=640\nheight=480\nfx=501\nfy=500\ncx=320\ncy=240\nk1=0.01\nk2=0.02\np1=0\np2=0\n",
        new System.Text.UTF8Encoding(false));
    string fingerprintChanged = Hce600CameraCalibration.GetCompatibilityFingerprint(path, "task-A");
    Require(fingerprintA != fingerprintChanged,
        "A changed camera intrinsic must create a different pooled calibration context.");
    string missingFingerprintA = Hce600CameraCalibration.GetCompatibilityFingerprint(Path.Combine(root, "missing-camera-A.txt"), "task-A");
    string missingFingerprintB = Hce600CameraCalibration.GetCompatibilityFingerprint(Path.Combine(root, "missing-camera-B.txt"), "task-B");
    Require(missingFingerprintA != missingFingerprintB,
        "Missing camera calibration must isolate tasks instead of assuming compatibility.");
    File.WriteAllText(path,
        "width=640\nheight=480\nfx=500\nfy=500\ncx=320\ncy=240\nk1=0.01\nk2=0.02\np1=0\np2=0\n",
        new System.Text.UTF8Encoding(false));

    string databasePath = Path.Combine(root, "camera-calibration-match.db");
    byte[] parameterBlob;
    using (var stream = new MemoryStream())
    using (var writer = new BinaryWriter(stream))
    {
        foreach (string value in basic.ToColmapParameters().Split(','))
            writer.Write(double.Parse(value, CultureInfo.InvariantCulture));
        parameterBlob = stream.ToArray();
    }
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = databasePath, Mode = SqliteOpenMode.ReadWriteCreate }.ToString()))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"
CREATE TABLE cameras(camera_id INTEGER PRIMARY KEY, model INTEGER, width INTEGER, height INTEGER, params BLOB, prior_focal_length INTEGER);
CREATE TABLE images(image_id INTEGER PRIMARY KEY, name TEXT, camera_id INTEGER);
INSERT INTO cameras(camera_id,model,width,height,params,prior_focal_length) VALUES(1,4,640,480,$params,1);
INSERT INTO images(image_id,name,camera_id) VALUES(1,'frame.jpg',1);";
        command.Parameters.Add("$params", SqliteType.Blob).Value = parameterBlob;
        command.ExecuteNonQuery();
    }
    Require(Hce600SelectedBlockRunner.AreSelectedCamerasConsistentWithCalibration(databasePath, basic),
        "Mapper must recognize a camera DB row whose full OPENCV params exactly match camera.txt.");
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = databasePath, Mode = SqliteOpenMode.ReadWrite }.ToString()))
    {
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE cameras SET params=$params WHERE camera_id=1;";
        byte[] changed = (byte[])parameterBlob.Clone();
        BitConverter.GetBytes(501.0).CopyTo(changed, 0);
        command.Parameters.Add("$params", SqliteType.Blob).Value = changed;
        command.ExecuteNonQuery();
    }
    Require(!Hce600SelectedBlockRunner.AreSelectedCamerasConsistentWithCalibration(databasePath, basic),
        "A camera DB row with changed focal/distortion bytes must not be treated as verified calibration.");
}

static void TestHce600DenseCloudMerge(string root)
{
    string first = Path.Combine(root, "merge-first.ply");
    string second = Path.Combine(root, "merge-second.ply");
    string header = "ply\nformat ascii 1.0\nelement vertex 2\nproperty float x\nproperty float y\nproperty float z\nproperty uchar red\nproperty uchar green\nproperty uchar blue\nend_header\n";
    File.WriteAllText(first, header + "0 0 1 255 0 0\n1 0 2 0 255 0\n", new System.Text.UTF8Encoding(false));
    File.WriteAllText(second, header + "2 1 3 0 0 255\n3 1 4 255 255 255\n", new System.Text.UTF8Encoding(false));
    string mergedPath = Path.Combine(root, "merged-cloud.ply");
    var merged = Hce600DenseCloudMergeEngine.Merge(new[] { first, second }, mergedPath);
    Require(merged.Success && merged.TotalVertices == 4 && File.Exists(merged.MetadataPath),
        "ASCII georeferenced dense PLY concatenation failed.");
    Require(File.ReadAllText(mergedPath).Contains("element vertex 4"),
        "Merged PLY header has an incorrect vertex count.");
    var dsm = Hce600SurfaceProductEngine.BuildDsmFromPly(mergedPath, Path.Combine(root, "merged-cloud.asc"), 0.5);
    Require(dsm.InputVertices == 4, "Merged PLY is not readable by the streaming DSM engine.");
    Require(File.ReadAllText(merged.MetadataPath).Contains("not spatially deduplicated", StringComparison.OrdinalIgnoreCase),
        "Merged PLY metadata must disclose overlap duplicates.");

    string duplicateInput = Path.Combine(root, "merge-duplicate.ply");
    File.WriteAllText(duplicateInput, header +
        "0 0 1 1 2 3\n" +
        "0.000001 0 1 9 8 7\n", new System.Text.UTF8Encoding(false));
    string deduplicatedPath = Path.Combine(root, "deduplicated-cloud.ply");
    var deduplicated = Hce600DenseCloudMergeEngine.DeduplicateExactXyz(
        new[] { first, duplicateInput }, deduplicatedPath);
    Require(deduplicated.Success && deduplicated.InputVertices == 4 &&
        deduplicated.OutputVertices == 3 && deduplicated.RemovedExactDuplicates == 1,
        "Exact XYZ deduplication must remove only the repeated coordinate.");
    string deduplicatedText = File.ReadAllText(deduplicatedPath);
    Require(deduplicatedText.Contains("element vertex 3") &&
        deduplicatedText.Contains("0 0 1 255 0 0") &&
        deduplicatedText.Contains("0.000001 0 1 9 8 7"),
        "Deduplication must preserve the first complete vertex record and retain near-but-distinct points.");
    Require(File.ReadAllText(deduplicated.MetadataPath).Contains("No proximity/voxel tolerance"),
        "Deduplication metadata must disclose that no proximity tolerance was applied.");
    Require(File.ReadAllText(first).Contains("0 0 1 255 0 0"),
        "Deduplication must not modify source PLY files.");

    string binaryHeader = "ply\nformat binary_little_endian 1.0\nelement vertex 2\n" +
        "property float x\nproperty float y\nproperty float z\n" +
        "property uchar red\nproperty uchar green\nproperty uchar blue\nend_header\n";
    string binaryFirst = Path.Combine(root, "merge-binary-first.ply");
    string binarySecond = Path.Combine(root, "merge-binary-second.ply");
    WriteBinaryPly(binaryFirst, binaryHeader, new[]
    {
        (0f, 0f, 1f, (byte)255, (byte)0, (byte)0),
        (1f, 0f, 2f, (byte)0, (byte)255, (byte)0)
    });
    WriteBinaryPly(binarySecond, binaryHeader, new[]
    {
        (0f, 0f, 1f, (byte)1, (byte)2, (byte)3),
        (0.000001f, 0f, 1f, (byte)9, (byte)8, (byte)7)
    });
    byte[] binarySourceBefore = File.ReadAllBytes(binaryFirst);
    string binaryOutput = Path.Combine(root, "deduplicated-binary-cloud.ply");
    var binaryDedup = Hce600DenseCloudMergeEngine.DeduplicateExactXyz(
        new[] { binaryFirst, binarySecond }, binaryOutput);
    Require(binaryDedup.Success && binaryDedup.InputVertices == 4 &&
        binaryDedup.OutputVertices == 3 && binaryDedup.RemovedExactDuplicates == 1 &&
        binaryDedup.Format == "binary_little_endian",
        "Binary little-endian exact XYZ deduplication failed.");
    byte[] binaryResult = File.ReadAllBytes(binaryOutput);
    string binaryText = System.Text.Encoding.ASCII.GetString(binaryResult);
    int payloadOffset = binaryText.IndexOf("end_header\n", StringComparison.Ordinal) + "end_header\n".Length;
    Require(payloadOffset >= "end_header\n".Length && binaryText.Contains("element vertex 3"),
        "Binary deduplicated PLY header is invalid.");
    using (var payload = new MemoryStream(binaryResult, payloadOffset, binaryResult.Length - payloadOffset))
    using (var reader = new BinaryReader(payload))
    {
        Require(reader.ReadSingle() == 0f && reader.ReadSingle() == 0f && reader.ReadSingle() == 1f &&
            reader.ReadByte() == 255 && reader.ReadByte() == 0 && reader.ReadByte() == 0,
            "Binary deduplication must preserve the first complete vertex record, including RGB.");
        reader.BaseStream.Position = 2 * (sizeof(float) * 3 + 3);
        Require(Math.Abs(reader.ReadSingle() - 0.000001f) < 1e-9 &&
            reader.ReadSingle() == 0f && reader.ReadSingle() == 1f,
            "Binary deduplication must retain near-but-distinct XYZ coordinates.");
    }
    Require(binarySourceBefore.SequenceEqual(File.ReadAllBytes(binaryFirst)),
        "Binary deduplication must leave source PLY bytes unchanged.");

    static void WriteBinaryPly(string path, string header,
        (float X, float Y, float Z, byte R, byte G, byte B)[] vertices)
    {
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: false);
        writer.Write(System.Text.Encoding.ASCII.GetBytes(header));
        foreach (var v in vertices)
        {
            writer.Write(v.X); writer.Write(v.Y); writer.Write(v.Z);
            writer.Write(v.R); writer.Write(v.G); writer.Write(v.B);
        }
    }
}

static void TestHce600DtmCandidate(string root)
{
    string ply = Path.Combine(root, "ground-roof.ply");
    var text = new System.Text.StringBuilder();
    text.AppendLine("ply");
    text.AppendLine("format ascii 1.0");
    text.AppendLine("element vertex 121");
    text.AppendLine("property float x");
    text.AppendLine("property float y");
    text.AppendLine("property float z");
    text.AppendLine("end_header");
    for (int y = 0; y <= 10; y++)
    for (int x = 0; x <= 10; x++)
    {
        bool roof = x >= 3 && x <= 7 && y >= 3 && y <= 7;
        text.Append(x.ToString(CultureInfo.InvariantCulture)).Append(' ')
            .Append(y.ToString(CultureInfo.InvariantCulture)).Append(' ')
            .Append(roof ? "5" : "0").AppendLine();
    }
    File.WriteAllText(ply, text.ToString(), new System.Text.UTF8Encoding(false));
    string dtmPath = Path.Combine(root, "DTM_GROUND_CANDIDATE_ENH_local.asc");
    var candidate = Hce600SurfaceProductEngine.BuildDtmGroundCandidateFromPly(ply, dtmPath, 0.5);
    var raster = ExpertNormCAD.Engines.SurfaceRaster.ReadEsriAscii(dtmPath);
    Require(candidate.Success && candidate.OccupiedCells > 0, "PMF ground candidate DTM was not generated.");
    Require(Math.Abs(raster.Values[20, 0]) < 1e-6,
        "Ground candidate filter must retain observed terrain points.");
    Require(raster.Values[10, 10] == raster.NoDataValue,
        "PMF ground candidate filter must reject a raised roof cell.");
    string estimatePath = dtmPath.Replace("DTM_GROUND_CANDIDATE", "DTM_GROUND_SURFACE_ESTIMATE", StringComparison.OrdinalIgnoreCase);
    var estimateRaster = ExpertNormCAD.Engines.SurfaceRaster.ReadEsriAscii(estimatePath);
    Require(double.IsFinite(estimateRaster.Values[10, 10]) &&
        Math.Abs(estimateRaster.Values[10, 10]) < 1e-6,
        "Distance-limited PMF opening should estimate the ground baseline below a small raised roof.");
    Require(File.ReadAllText(estimatePath + ".json").Contains("maximumFillDistanceCells"),
        "DTM surface estimate must disclose its distance-limited interpolation.");
    Require(File.ReadAllText(candidate.MetadataPath).Contains("not a certified bare-earth DTM"),
        "DTM candidate metadata must disclose provisional classification.");
}

static void TestHce600DtmWorkflow(string root)
{
    string ply = Path.Combine(root, "sor-pmf-input-list-properties.ply");
    var sb = new System.Text.StringBuilder();
    sb.AppendLine("ply");
    sb.AppendLine("format ascii 1.0");
    sb.AppendLine("element vertex 1024");
    sb.AppendLine("property list uchar int visibility");
    sb.AppendLine("property float x");
    sb.AppendLine("property float y");
    sb.AppendLine("property float z");
    sb.AppendLine("end_header");
    for (int y = 0; y < 32; y++)
    for (int x = 0; x < 32; x++)
    {
        double e = x * 0.1, n = y * 0.1;
        sb.Append("2 7 9 ")
            .Append(e.ToString("R", CultureInfo.InvariantCulture)).Append(' ')
            .Append(n.ToString("R", CultureInfo.InvariantCulture)).Append(" 1.0").AppendLine();
    }
    File.WriteAllText(ply, sb.ToString(), new System.Text.UTF8Encoding(false));

    Hce600GroundControlPoint Ground(string id, double e, double n) => new()
    {
        Id = id, Easting = e, Northing = n, GroundElevation = 1.0,
        HrmsMeters = 0.04, VrmsMeters = 0.08, Classification = "GROUND",
        HeightIsGroundElevation = true, PoleHeightCorrectionApplied = false,
        CoordinateReferenceStatus = "CONFIRMED"
    };
    Hce600GroundControlPoint Check(string id, double e, double n, double reportedVrms) => new()
    {
        Id = id, Easting = e, Northing = n, GroundElevation = 1.0,
        HrmsMeters = 0.04, VrmsMeters = reportedVrms, Classification = "CHECK",
        HeightIsGroundElevation = true, PoleHeightCorrectionApplied = false,
        CoordinateReferenceStatus = "CONFIRMED"
    };
    var ground = new[]
    {
        Ground("G1", 0.55, 0.55), Ground("G2", 2.55, 0.55),
        Ground("G3", 0.55, 2.55), Ground("G4", 2.55, 2.55)
    };
    var checks = new[]
    {
        Check("C1", 0.55, 0.55, 0.03), Check("C2", 2.55, 0.55, 0.04),
        Check("C3", 0.55, 2.55, 0.05), Check("C4", 2.55, 2.55, 0.06),
        Check("C5", 1.05, 2.05, 0.15), Check("C6", 1.55, 1.55, 0.02)
    };
    var polygon = new Hce600DtmWorkflowEngine.ExclusionPolygon("TEST_EXCLUSION", new[]
    {
        new Hce600DtmWorkflowEngine.PolygonVertex(1.45, 1.45),
        new Hce600DtmWorkflowEngine.PolygonVertex(1.65, 1.45),
        new Hce600DtmWorkflowEngine.PolygonVertex(1.65, 1.65),
        new Hce600DtmWorkflowEngine.PolygonVertex(1.45, 1.65)
    });
    string output = Path.Combine(root, "HCE600_DTM_WORKFLOW.asc");
    var result = Hce600DtmWorkflowEngine.Build(ply, output, ground, checks, new[] { polygon },
        coordinateSystemsConfirmed: true,
        new Hce600DtmWorkflowEngine.Options(CellSize: 0.1, SorVoxelSize: 0.2,
            SorNeighbors: 8, SorStandardDeviationMultiplier: 1.0, MinimumIndependentCheckPoints: 5));
    Require(result.Success && File.Exists(output) && File.Exists(result.MetadataPath) &&
            File.Exists(output + ".qa.json") && File.Exists(output + ".raster-structural.qa.json"),
        "HCE600 SOR/PMF DTM workflow must create separate raster and QA products.");
    Require(result.SorVoxels > 100 && result.SorRetainedVoxels > 100 &&
            result.GroundAnchors == 4 && result.ExcludedCells > 0,
        "SOR voxel filtering, Ground anchor inclusion and manual polygon masking must be recorded.");
    Require(result.CheckPointsUsed == 5 && result.CheckPointsOutsideCoverage == 1 &&
            result.AccuracyStatus == "PASS_VRMS_LT_THRESHOLD" &&
            result.CheckVrmsMeters < 0.10,
        "Independent Check points must be evaluated after polygon exclusion and meet the strict VRMS threshold.");
    string metadata = File.ReadAllText(result.MetadataPath);
    Require(metadata.Contains("Check points are never used") &&
            metadata.Contains("no second pole-height correction") &&
            metadata.Contains("voxelized SOR approximation") &&
            metadata.Contains("C5") && metadata.Contains("USED_FOR_INDEPENDENT_VALIDATION"),
        "DTM report must disclose independent-check separation, pole-height policy and SOR approximation.");
    bool rejectedUnconfirmed = false;
    try
    {
        Hce600DtmWorkflowEngine.Build(ply, Path.Combine(root, "unconfirmed-dtm.asc"),
            ground, checks, Array.Empty<Hce600DtmWorkflowEngine.ExclusionPolygon>(),
            coordinateSystemsConfirmed: false);
    }
    catch (InvalidOperationException) { rejectedUnconfirmed = true; }
    Require(rejectedUnconfirmed, "DTM workflow must fail closed until coordinate-system compatibility is confirmed.");
}

static void TestHce600Orthophoto(string root)
{
    string texturePath = Path.Combine(root, "ortho_texture.png");
    using (var texture = new OpenCvSharp.Mat(2, 2, OpenCvSharp.MatType.CV_8UC3, new OpenCvSharp.Scalar(0, 0, 255)))
        Require(OpenCvSharp.Cv2.ImWrite(texturePath, texture), "Could not create orthophoto texture fixture.");
    string ply = Path.Combine(root, "textured-mesh.ply");
    string content = "ply\nformat ascii 1.0\ncomment TextureFile ortho_texture.png\nelement vertex 3\n" +
        "property float x\nproperty float y\nproperty float z\nelement face 1\n" +
        "property list uchar int vertex_indices\nproperty list uchar float texcoord\nproperty int texnumber\nend_header\n" +
        "0 0 0\n2 0 0\n0 2 0\n3 0 1 2 6 0 0 1 0 0 1 0\n";
    File.WriteAllText(ply, content, new System.Text.UTF8Encoding(false));
    string output = Path.Combine(root, "orthophoto.tif");
    var result = Hce600OrthophotoEngine.BuildFromTexturedMeshPly(ply, output, 0.5, 512);
    Require(result.Success && result.CoveredPixels > 0 && File.Exists(result.WorldFilePath),
        "Top-down textured mesh orthophoto was not generated.");
    Require(File.ReadAllText(result.MetadataPath).Contains("Local E/N only"),
        "Orthophoto metadata must preserve the unassigned local coordinate reference.");
    Require(File.Exists(result.TabPath) && File.ReadAllText(result.TabPath).Contains("CoordSys NonEarth Units \"m\"") && File.ReadAllText(result.TabPath).Contains("MSK-25 Zone 1"),
        "Textured-mesh orthophoto must also create a MapInfo TAB with NonEarth metre coordinates.");
}


static void TestHce600PointCloudOrthophotoAndTab(string root)
{
    string ply = Path.Combine(root, "scene_dense_geo-ortho-fixture.ply");
    var points = new List<string>();
    for (int row = 0; row < 3; row++)
    for (int col = 0; col < 3; col++)
    {
        if (row == 1 && col == 1) continue;
        double x = col * 0.03;
        double y = (2 - row) * 0.03;
        points.Add($"{x.ToString("R", CultureInfo.InvariantCulture)} {y.ToString("R", CultureInfo.InvariantCulture)} 10 20 80 140");
    }
    points.Add("0 0.06 25 250 10 5");
    string header = "ply\nformat ascii 1.0\nelement vertex " + points.Count.ToString(CultureInfo.InvariantCulture) +
        "\nproperty float x\nproperty float y\nproperty float z\nproperty uchar red\nproperty uchar green\nproperty uchar blue\nend_header\n";
    File.WriteAllText(ply, header + string.Join("\n", points) + "\n", new UTF8Encoding(false));
    string output = Path.Combine(root, "pointcloud-orthophoto.tif");
    var result = Hce600OrthophotoEngine.BuildFromColoredPointCloudPly(ply, output, 0.02, 128);
    Require(result.Success && File.Exists(output) && File.Exists(result.WorldFilePath) &&
            File.Exists(result.TabPath) && File.Exists(result.MetadataPath),
        "RGB point-cloud orthophoto must generate TIFF, TFW, TAB and metadata.");
    Require(result.Width == 3 && result.Height == 3 && Math.Abs(result.PixelSizeCoordinateUnits - 0.02) < 1e-9,
        "Point-cloud orthophoto must preserve requested 2 cm GSD when within raster limits.");
    Require(result.CoveredPixels == 9 &&
            File.ReadAllText(result.MetadataPath).Contains("\"filledSinglePixelGaps\": 1"),
        "Point-cloud orthophoto must fill one isolated one-pixel gap without broad interpolation.");
    string[] world = File.ReadAllLines(result.WorldFilePath);
    Require(world.Length == 6 &&
            Math.Abs(double.Parse(world[0], CultureInfo.InvariantCulture) - 0.02) < 1e-9 &&
            Math.Abs(double.Parse(world[4], CultureInfo.InvariantCulture) - 0.01) < 1e-9 &&
            Math.Abs(double.Parse(world[5], CultureInfo.InvariantCulture) - 0.05) < 1e-9,
        "TFW must preserve the source E/N grid and pixel-centre convention.");
    string tab = File.ReadAllText(result.TabPath);
    Require(tab.Contains("CoordSys NonEarth Units \"m\"") && tab.Contains("MSK-25 Zone 1") &&
            tab.Contains("Label \"Top Left\"") && tab.Contains("Label \"Bottom Right\"") &&
            tab.Contains("pointcloud-orthophoto.tif"),
        "MapInfo TAB must reference the TIFF and contain four corner tie points in NonEarth metres.");
}

static void TestHce600OrthophotoBinary(string root)
{
    string texturePath = Path.Combine(root, "ortho_texture_binary.png");
    using (var texture = new OpenCvSharp.Mat(2, 2, OpenCvSharp.MatType.CV_8UC3, new OpenCvSharp.Scalar(0, 255, 0)))
        Require(OpenCvSharp.Cv2.ImWrite(texturePath, texture), "Could not create binary orthophoto texture fixture.");

    string ply = Path.Combine(root, "textured-mesh-binary.ply");
    string header = "ply\nformat binary_little_endian 1.0\ncomment TextureFile ortho_texture_binary.png\n" +
        "element vertex 3\nproperty float x\nproperty float y\nproperty float z\n" +
        "property float nx\nproperty float ny\nproperty float nz\n" +
        "property uchar red\nproperty uchar green\nproperty uchar blue\n" +
        "element face 1\nproperty list uchar int vertex_indices\n" +
        "property list uchar float texcoord\nproperty int texnumber\nend_header\n";
    using (var stream = new FileStream(ply, FileMode.Create, FileAccess.Write, FileShare.None))
    {
        byte[] headerBytes = System.Text.Encoding.ASCII.GetBytes(header);
        stream.Write(headerBytes, 0, headerBytes.Length);
        using var writer = new BinaryWriter(stream, System.Text.Encoding.ASCII, leaveOpen: true);
        WriteVertex(writer, 0, 0, 0, 0, 0, 1, 255, 255, 255);
        WriteVertex(writer, 2, 0, 0, 0, 0, 1, 255, 255, 255);
        WriteVertex(writer, 0, 2, 0, 0, 0, 1, 255, 255, 255);
        writer.Write((byte)3);
        writer.Write(0); writer.Write(1); writer.Write(2);
        writer.Write((byte)6);
        writer.Write(0f); writer.Write(0f);
        writer.Write(1f); writer.Write(0f);
        writer.Write(0f); writer.Write(1f);
        writer.Write(0);
    }
    static void WriteVertex(BinaryWriter writer, float x, float y, float z,
        float nx, float ny, float nz, byte red, byte green, byte blue)
    {
        writer.Write(x); writer.Write(y); writer.Write(z);
        writer.Write(nx); writer.Write(ny); writer.Write(nz);
        writer.Write(red); writer.Write(green); writer.Write(blue);
    }

    string output = Path.Combine(root, "orthophoto-binary.tif");
    var result = Hce600OrthophotoEngine.BuildFromTexturedMeshPly(ply, output, 0.5, 512);
    Require(result.Success && result.CoveredPixels > 0 && File.Exists(output),
        "Binary little-endian OpenMVS PLY orthophoto was not generated.");
}

static void TestHce600DsmSurface(string root)
{
    string asciiPly = Path.Combine(root, "surface-ascii.ply");
    File.WriteAllText(asciiPly,
        "ply\nformat ascii 1.0\nelement vertex 4\nproperty float x\nproperty float y\nproperty float z\nproperty uchar red\nproperty uchar green\nproperty uchar blue\nend_header\n" +
        "0.1 0.1 10 255 0 0\n0.2 0.2 12 0 255 0\n1.1 0.1 8 0 0 255\n0.1 1.1 9 255 255 255\n",
        new System.Text.UTF8Encoding(false));
    string asciiDsm = Path.Combine(root, "surface-ascii.asc");
    var ascii = Hce600SurfaceProductEngine.BuildDsmFromPly(asciiPly, asciiDsm, 0.5);
    Require(ascii.Success && ascii.InputVertices == 4 && ascii.OccupiedCells == 3,
        "ASCII dense PLY DSM cell counts are incorrect.");
    var asciiRaster = ExpertNormCAD.Engines.SurfaceRaster.ReadEsriAscii(asciiDsm);
    Require(Math.Abs(asciiRaster.Values[2, 0] - 12.0) < 1e-6,
        "DSM must preserve the highest observed Z in a cell.");

    string boundaryPly = Path.Combine(root, "surface-boundary.ply");
    File.WriteAllText(boundaryPly,
        "ply\nformat ascii 1.0\nelement vertex 3\nproperty float x\nproperty float y\nproperty float z\nend_header\n" +
        "0.1 0.1 2\n1.0 0.1 14\n0.1 1.0 3\n", new System.Text.UTF8Encoding(false));
    var boundary = Hce600SurfaceProductEngine.BuildDsmFromPly(boundaryPly, Path.Combine(root, "surface-boundary.asc"), 0.5);
    var boundaryRaster = ExpertNormCAD.Engines.SurfaceRaster.ReadEsriAscii(boundary.RasterPath);
    Require(boundary.Columns == 3 && boundary.Rows == 3 &&
            Math.Abs(boundaryRaster.Values[2, 2] - 14.0) < 1e-6,
        "DSM must include points exactly on the maximum grid boundary.");
    Require(File.Exists(ascii.MetadataPath) &&
            File.ReadAllText(ascii.MetadataPath).Contains("NOT_CREATED"),
        "DSM metadata must explicitly state that DTM was not inferred.");

    string binaryPly = Path.Combine(root, "surface-binary.ply");
    using (var stream = File.Create(binaryPly))
    {
        byte[] header = System.Text.Encoding.ASCII.GetBytes(
            "ply\nformat binary_little_endian 1.0\nelement vertex 3\nproperty float x\nproperty float y\nproperty float z\nproperty uchar red\nproperty uchar green\nproperty uchar blue\nend_header\n");
        stream.Write(header);
        using var writer = new BinaryWriter(stream, System.Text.Encoding.ASCII, true);
        foreach (var point in new[] { (0.1f, 0.1f, 10f), (0.2f, 0.2f, 13f), (1.1f, 0.1f, 8f) })
        {
            writer.Write(point.Item1); writer.Write(point.Item2); writer.Write(point.Item3);
            writer.Write((byte)100); writer.Write((byte)120); writer.Write((byte)140);
        }
    }
    string binaryDsm = Path.Combine(root, "surface-binary.asc");
    var binary = Hce600SurfaceProductEngine.BuildDsmFromPly(binaryPly, binaryDsm, 0.5);
    Require(binary.Success && binary.InputVertices == 3, "Binary little-endian PLY DSM failed.");
    var binaryRaster = ExpertNormCAD.Engines.SurfaceRaster.ReadEsriAscii(binaryDsm);
    Require(Math.Abs(binaryRaster.Values[0, 0] - 13.0) < 1e-6,
        "Binary PLY DSM did not preserve the maximum cell elevation.");

    string mosaicPath = Path.Combine(root, "surface-mosaic.asc");
    var mosaic = Hce600SurfaceProductEngine.MergeDsmRasters(new[] { asciiDsm, binaryDsm }, mosaicPath);
    var mosaicRaster = ExpertNormCAD.Engines.SurfaceRaster.ReadEsriAscii(mosaicPath);
    Require(mosaic.Success && Math.Abs(mosaicRaster.Values[2, 0] - 13.0) < 1e-6,
        "DSM mosaic must keep the upper envelope across overlapping blocks.");
}


static void TestHce600SurfaceRasterQa(string root)
{
    string source = Path.Combine(root, "qa-surface.asc");
    File.WriteAllText(source,
        "ncols 3\nnrows 3\nxllcorner 100\nyllcorner 200\ncellsize 0.5\nNODATA_value -9999\n" +
        "4 5 -9999\n-9999 -9999 -9999\n6 -9999 7\n",
        new System.Text.UTF8Encoding(false));
    byte[] before = File.ReadAllBytes(source);

    foreach (string product in new[] { "DSM", "DTM_GROUND_CANDIDATE", "DTM_GROUND_SURFACE_ESTIMATE" })
    {
        string report = Path.Combine(root, product + ".qa.json");
        var qa = Hce600SurfaceRasterQaEngine.Audit(source, product, report);
        Require(qa.Status == "WARN" && qa.StructuralStatus == "WARN",
            product + " with NoData gaps must remain WARN, not PASS.");
        Require(qa.VerticalValidationStatus == "NOT_INDEPENDENTLY_VALIDATED",
            product + " raster QA must not claim independent vertical validation.");
        Require(qa.Columns == 3 && qa.Rows == 3 && Math.Abs(qa.CellSize - 0.5) < 1e-12 &&
                Math.Abs(qa.XMin - 100) < 1e-12 && Math.Abs(qa.YMin - 200) < 1e-12 &&
                Math.Abs(qa.XMax - 101.5) < 1e-12 && Math.Abs(qa.YMax - 201.5) < 1e-12,
            product + " grid dimensions/cell size/extents are incorrect.");
        Require(qa.TotalCells == 9 && qa.ValidCells == 4 && qa.NoDataCells == 5 &&
                qa.ValidComponents8 == 3 && qa.LargestValidComponentCells == 2,
            product + " valid/NoData/component metrics are incorrect.");
        Require(Math.Abs(qa.MinZ!.Value - 4) < 1e-12 && Math.Abs(qa.MedianZ!.Value - 5.5) < 1e-12 &&
                Math.Abs(qa.MaxZ!.Value - 7) < 1e-12,
            product + " height statistics are incorrect.");
        Require(File.Exists(report) &&
                File.ReadAllText(report).Contains("NOT_INDEPENDENTLY_VALIDATED"),
            product + " QA JSON report was not written with its validation limitation.");
    }

    Require(before.SequenceEqual(File.ReadAllBytes(source)),
        "Raster QA must leave the source ASC bytes unchanged.");

    string empty = Path.Combine(root, "qa-empty.asc");
    File.WriteAllText(empty,
        "ncols 2\nnrows 2\nxllcorner 0\nyllcorner 0\ncellsize 1\nNODATA_value -9999\n" +
        "-9999 -9999\n-9999 -9999\n",
        new System.Text.UTF8Encoding(false));
    var failed = Hce600SurfaceRasterQaEngine.Audit(empty, "DSM", Path.Combine(root, "qa-empty.json"));
    Require(failed.Status == "FAIL" && failed.StructuralStatus == "FAIL" && failed.ValidCells == 0,
        "A raster with no finite elevation cells must fail structural QA.");
}

static void TestHce600ConfirmedBreaklineQa(string root)
{
    string dxf = Path.Combine(root, "confirmed-breaklines.dxf");
    string report = Path.Combine(root, "confirmed-breaklines.qa.json");
    string content =
        "0\nSECTION\n2\nENTITIES\n" +
        "0\nLWPOLYLINE\n8\nBRK_CONFIRMED\n70\n0\n" +
        "10\n100\n20\n200\n30\n10\n" +
        "10\n101\n20\n200\n30\n10.1\n" +
        "10\n102\n20\n201\n30\n10.2\n" +
        "0\nPOLYLINE\n8\nBRK_CONFIRMED\n70\n1\n" +
        "0\nVERTEX\n8\nBRK_CONFIRMED\n10\n110\n20\n210\n30\n11\n" +
        "0\nVERTEX\n8\nBRK_CONFIRMED\n10\n111\n20\n210\n30\n11.5\n" +
        "0\nVERTEX\n8\nBRK_CONFIRMED\n10\n111\n20\n211\n30\n12\n" +
        "0\nSEQEND\n8\nBRK_CONFIRMED\n" +
        "0\nLWPOLYLINE\n8\nORDINARY_POLYLINE\n70\n0\n" +
        "10\n0\n20\n0\n10\n1\n20\n1\n" +
        "0\nENDSEC\n0\nEOF\n";
    File.WriteAllText(dxf, content, new System.Text.UTF8Encoding(false));
    byte[] before = File.ReadAllBytes(dxf);
    var result = Hce600BreaklineQaEngine.AuditDxf(dxf, new[] { "BRK_CONFIRMED" }, report);
    Require(result.Status == "PASS" && result.FeatureCount == 2 && result.Layers.Length == 1,
        "Only explicitly confirmed breakline layers should be audited, including legacy POLYLINE.");
    Require(result.Layers[0].VertexCount == 6 && result.Layers[0].SegmentCount == 5 &&
            result.Layers[0].ZeroLengthSegments == 0 && result.Layers[0].ClosedFeatures == 1,
        "Breakline parser must preserve LWPOLYLINE and closed legacy POLYLINE/VERTEX geometry.");
    Require(Math.Abs(result.Layers[0].MinZ - 10.0) < 1e-9 &&
            Math.Abs(result.Layers[0].MaxZ - 12.0) < 1e-9,
        "Breakline QA must preserve explicit Z values from both modern and legacy entities.");
    Require(before.SequenceEqual(File.ReadAllBytes(dxf)),
        "Breakline QA must not modify the source DXF.");

    var unavailable = Hce600BreaklineQaEngine.AuditDxf(dxf, Array.Empty<string>(),
        Path.Combine(root, "no-confirmed-breaklines.json"));
    Require(unavailable.Status == "NOT_AVAILABLE",
        "No explicitly confirmed breakline layers must remain NOT_AVAILABLE.");
}

static void TestHce600MeshTopologyQa(string root)
{
    string mesh = Path.Combine(root, "closed-tetrahedron.ply");
    string texture = Path.Combine(root, "mesh-texture.png");
    File.WriteAllBytes(texture, new byte[] { 1, 2, 3 });
    string header = "ply\nformat ascii 1.0\ncomment TextureFile mesh-texture.png\n" +
        "element vertex 4\nproperty float x\nproperty float y\nproperty float z\n" +
        "element face 4\nproperty list uchar int vertex_indices\n" +
        "property list uchar float texcoord\nend_header\n";
    string faces =
        "3 0 2 1 6 0 0 1 0 0 1\n" +
        "3 0 1 3 6 0 0 1 0 0 1\n" +
        "3 1 2 3 6 0 0 1 0 0 1\n" +
        "3 2 0 3 6 0 0 1 0 0 1\n";
    File.WriteAllText(mesh, header + "0 0 0\n1 0 0\n0 1 0\n0 0 1\n" + faces,
        new System.Text.UTF8Encoding(false));
    byte[] before = File.ReadAllBytes(mesh);
    var qa = Hce600MeshTopologyQaEngine.Audit(mesh, Path.Combine(root, "mesh-topology.json"));
    Require(qa.Status == "PASS" && qa.VertexCount == 4 && qa.FaceCount == 4 &&
            qa.ConnectedComponents == 1 && qa.BoundaryEdges == 0 && qa.NonManifoldEdges == 0,
        "Closed tetrahedron mesh topology QA failed.");
    Require(qa.FacesWithUv == 4 && qa.TextureFilesDeclared == 1 && qa.TextureFilesFound == 1,
        "Mesh UV and texture coverage metrics are incorrect.");
    Require(before.SequenceEqual(File.ReadAllBytes(mesh)),
        "Mesh topology QA must not modify source PLY.");

    string cloud = Path.Combine(root, "point-cloud-not-mesh.ply");
    File.WriteAllText(cloud, "ply\nformat ascii 1.0\nelement vertex 3\n" +
        "property float x\nproperty float y\nproperty float z\nend_header\n" +
        "0 0 0\n1 0 0\n0 1 0\n", new System.Text.UTF8Encoding(false));
    var unavailable = Hce600MeshTopologyQaEngine.Audit(cloud, Path.Combine(root, "cloud-topology.json"));
    Require(unavailable.Status == "NOT_AVAILABLE" && unavailable.FaceCount == 0,
        "A dense point cloud without faces must not be reported as a mesh.");
}

static void TestHce600StereoIntersection(string root)
{
    using var rays = new DisposableRaySet();
    var target = new Hce600StereoIntersection.Vec3(0.0, 0.0, 12.0);
    var cameras = new[]
    {
        new Hce600StereoIntersection.Vec3(-2.0, 0.0, 0.0),
        new Hce600StereoIntersection.Vec3( 2.0, 0.0, 0.0),
        new Hce600StereoIntersection.Vec3( 0.0, 1.5, 0.0)
    };
    var observations = cameras.Select((camera, i) =>
    {
        var direction = target - camera;
        direction /= direction.Length;
        return new Hce600RayObservation("frame_" + i, camera, direction);
    }).ToArray();
    var result = Hce600StereoIntersection.Intersect(observations, 1.0);
    Require(result.Success, "Synthetic multi-ray intersection failed: " + result.Message);
    Require(Math.Abs(result.Point.X - target.X) < 1e-8 &&
            Math.Abs(result.Point.Y - target.Y) < 1e-8 &&
            Math.Abs(result.Point.Z - target.Z) < 1e-8,
        "Synthetic stereo point differs from known XYZ.");
    Require(result.RmsRayResidual < 1e-8 && result.MinimumIntersectionAngleDegrees > 1.0,
        "Stereo QA residual or intersection angle is incorrect.");

    var weak = Hce600StereoIntersection.Intersect(new[]
    {
        new Hce600RayObservation("a", new Hce600StereoIntersection.Vec3(0,0,0), new Hce600StereoIntersection.Vec3(0,0,1)),
        new Hce600RayObservation("b", new Hce600StereoIntersection.Vec3(0.001,0,0), new Hce600StereoIntersection.Vec3(0,0,1))
    });
    Require(!weak.Success, "Near-parallel rays must be rejected.");

    var identity = new double[] { 1,0,0, 0,1,0, 0,0,1 };
    bool leverOk = Hce600StereoIntersection.TryApplyLeverArm(
        new Hce600StereoIntersection.Vec3(100,200,30),
        new Hce600StereoIntersection.Vec3(0.2,-0.1,0.5),
        identity, out var cameraPosition, out var leverError);
    Require(leverOk, "Identity lever-arm transform failed: " + leverError);
    Require(Math.Abs(cameraPosition.X - 100.2) < 1e-10 &&
            Math.Abs(cameraPosition.Y - 199.9) < 1e-10 &&
            Math.Abs(cameraPosition.Z - 30.5) < 1e-10,
        "Lever-arm translation was not applied in the declared body frame.");
    var reflection = new double[] { -1,0,0, 0,1,0, 0,0,1 };
    Require(!Hce600StereoIntersection.TryApplyLeverArm(
        new Hce600StereoIntersection.Vec3(0,0,0),
        new Hce600StereoIntersection.Vec3(1,0,0),
        reflection, out _, out _),
        "Reflected/non-right-handed orientation must be rejected.");

    // COLMAP identity pose, centred pixel, zero distortion: ray must be +Z
    // and camera centre must be (0,0,0).
    bool rayOk = Hce600StereoIntersection.TryCreateColmapRay(
        "center.jpg", 640, 360, 1,0,0,0, 0,0,0,
        800,800,640,360, 0,0,0,0, out var ray, out var rayError);
    Require(rayOk, "COLMAP ray creation failed: " + rayError);
    Require(ray.Origin.Length < 1e-12 &&
            Math.Abs(ray.Direction.X) < 1e-12 &&
            Math.Abs(ray.Direction.Y) < 1e-12 &&
            Math.Abs(ray.Direction.Z - 1) < 1e-12,
        "COLMAP centre pixel ray convention is incorrect.");
}

static void TestSpatialPointAccuracy()
{
    var settings = new SpatialPointQualitySettings();
    Require(SpatialPointAccuracyEngine.ClassifyPlanAccuracy(0.0399, settings) == PointAccuracyBand.Green,
        "HRMS below 4 cm must be normal.");
    Require(SpatialPointAccuracyEngine.ClassifyPlanAccuracy(0.04, settings) == PointAccuracyBand.Yellow,
        "HRMS at 4 cm must enter yellow.");
    Require(SpatialPointAccuracyEngine.ClassifyPlanAccuracy(0.0599, settings) == PointAccuracyBand.Yellow,
        "HRMS below 6 cm must remain yellow.");
    Require(SpatialPointAccuracyEngine.ClassifyPlanAccuracy(0.06, settings) == PointAccuracyBand.Blue,
        "HRMS at 6 cm must enter blue.");
    Require(SpatialPointAccuracyEngine.ClassifyPlanAccuracy(0.08, settings) == PointAccuracyBand.Blue,
        "HRMS at 8 cm must remain blue.");
    Require(SpatialPointAccuracyEngine.ClassifyPlanAccuracy(0.080001, settings) == PointAccuracyBand.Red,
        "HRMS above 8 cm must be red.");

    Require(SpatialPointAccuracyEngine.ClassifyHeightAccuracy(0.0399, settings) == PointAccuracyBand.Green,
        "VRMS below 4 cm must be normal.");
    Require(SpatialPointAccuracyEngine.ClassifyHeightAccuracy(0.04, settings) == PointAccuracyBand.Yellow,
        "VRMS at 4 cm must enter yellow.");
    Require(SpatialPointAccuracyEngine.ClassifyHeightAccuracy(0.0599, settings) == PointAccuracyBand.Yellow,
        "VRMS below 6 cm must remain yellow.");
    Require(SpatialPointAccuracyEngine.ClassifyHeightAccuracy(0.06, settings) == PointAccuracyBand.Blue,
        "VRMS at 6 cm must enter blue.");
    Require(SpatialPointAccuracyEngine.ClassifyHeightAccuracy(0.0999, settings) == PointAccuracyBand.Blue,
        "VRMS below 10 cm must remain blue.");
    Require(SpatialPointAccuracyEngine.ClassifyHeightAccuracy(0.10, settings) == PointAccuracyBand.Red,
        "VRMS at 10 cm must be red.");

    Require(SpatialPointAccuracyEngine.ClassifyPlanAccuracy(null, settings) == PointAccuracyBand.Unknown,
        "Missing HRMS must remain unknown.");
    Require(SpatialPointAccuracyEngine.ClassifyHeightAccuracy(double.NaN, settings) == PointAccuracyBand.Unknown,
        "Invalid VRMS must remain unknown.");

    var assessment = SpatialPointAccuracyEngine.Assess(0.08, 0.05, settings);
    Require(assessment.PlanBand == PointAccuracyBand.Blue &&
            assessment.HeightBand == PointAccuracyBand.Yellow &&
            assessment.OverallBand == PointAccuracyBand.Blue,
        "Plan and height bands must be independent; overall must retain the worse known value.");

    settings.PlanYellowMaxCm = 3.0;
    bool invalidThresholdsRejected = false;
    try { SpatialPointAccuracyEngine.Assess(0.05, 0.05, settings); }
    catch (ArgumentOutOfRangeException) { invalidThresholdsRejected = true; }
    Require(invalidThresholdsRejected, "Invalid profile thresholds must be rejected.");
}

static void TestHce600SpatialSequenceMatcher(string root)
{
    string dir = Path.Combine(root, "spatial-sequence-fixture");
    Directory.CreateDirectory(dir);
    var images = new List<string>();
    var csv = new StringBuilder("ImgName,Northing,Easting,Elevation\n");
    for (int i = 0; i < 18; i++)
    {
        string name = "frame_" + i.ToString("D2", CultureInfo.InvariantCulture) + ".jpg";
        string path = Path.Combine(dir, name);
        File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
        images.Add(path);
        double east = i == 17 ? 10 : i * 100;
        double height = i == 1 ? 10 : 0;
        csv.AppendLine($"{name},0,{east.ToString(CultureInfo.InvariantCulture)},{height.ToString(CultureInfo.InvariantCulture)}");
    }
    File.WriteAllText(Path.Combine(dir, "posFile_NE.txt"), csv.ToString(), new UTF8Encoding(false));
    string list = Path.Combine(dir, "match_list.txt");
    var result = Hce600SpatialSequenceMatcher.WriteMatchList(dir, images, list);
    Require(result.Success, "Spatial + Sequence matcher did not create a match list: " + result.Message);
    Require(result.SequencePairs == 108, "Sequence matcher must include the ±8 sequential neighborhood.");
    Require(result.SpatialPairs == 1, "Spatial matcher must add only the distant same-height pair and reject |ΔH| > 4 m.");
    Require(result.TotalPairs == 109, "Duplicate sequence/spatial pairs must be deduplicated.");
    Require(result.MaxSpatialNeighborsPerFrameObserved <= Hce600SpatialSequenceMatcher.MaximumSpatialNeighborsPerFrame &&
            result.MaxTotalNeighborsPerFrameObserved <= Hce600SpatialSequenceMatcher.MaximumTotalNeighborsPerFrame,
        "Spatial matcher must enforce the configured per-frame neighbor cap.");
    var importerArgs = Hce600SelectedBlockRunner.BuildMatchesImporterArguments("database.db", "pairs.txt", 4);
    Require(importerArgs.Contains("matches_importer") && importerArgs.Contains("--match_list_path") &&
            importerArgs.Contains("--FeatureMatching.use_gpu") && importerArgs.Contains("0") &&
            importerArgs.Contains("--FeatureMatching.max_num_matches") && importerArgs.Contains("8192"),
        "Selected-block recovery must use bounded custom pair import in CPU mode.");
    var sequentialArgs = Hce600SelectedBlockRunner.BuildSequentialMatcherArguments("database.db", 4);
    var exhaustiveArgs = Hce600SelectedBlockRunner.BuildMatcherArguments("database.db", 4);
    Require(sequentialArgs.Contains("--FeatureMatching.max_num_matches") &&
            sequentialArgs[sequentialArgs.ToList().IndexOf("--FeatureMatching.max_num_matches") + 1] == "8192" &&
            exhaustiveArgs.Contains("--FeatureMatching.max_num_matches") &&
            exhaustiveArgs[exhaustiveArgs.ToList().IndexOf("--FeatureMatching.max_num_matches") + 1] == "8192",
        "Sequential and exhaustive CPU fallback matchers must share the 8192 match cap.");
    string[] lines = File.ReadAllLines(list);
    Require(lines.Length == result.TotalPairs, "match_list.txt line count differs from the reported pair count.");
    Require(lines.Any(x => x.Contains("frame_00.jpg", StringComparison.Ordinal) &&
                           x.Contains("frame_17.jpg", StringComparison.Ordinal)),
        "Spatially close first/last frames must be included despite a large sequence gap.");


    // The input order is the ImageTask capture order, even when filenames and E coordinates disagree.
    string orderDir = Path.Combine(root, "spatial-sequence-capture-order");
    Directory.CreateDirectory(orderDir);
    string[] captureNames = { "z_first.jpg", "a_second.jpg", "m_third.jpg" };
    double[] captureEastings = { 300, 100, 200 };
    var captureImages = new List<string>();
    var captureCsv = new StringBuilder("ImgName,Northing,Easting,Elevation\n");
    for (int i = 0; i < captureNames.Length; i++)
    {
        string image = Path.Combine(orderDir, captureNames[i]);
        File.WriteAllBytes(image, new byte[] { 1, 2, 3 });
        captureImages.Add(image);
        captureCsv.AppendLine($"{captureNames[i]},0,{captureEastings[i].ToString(CultureInfo.InvariantCulture)},0");
    }
    File.WriteAllText(Path.Combine(orderDir, "posFile_NE.txt"), captureCsv.ToString(), new UTF8Encoding(false));
    string captureList = Path.Combine(orderDir, "capture-order-match-list.txt");
    var captureResult = Hce600SpatialSequenceMatcher.WriteMatchList(orderDir, captureImages, captureList);
    Require(captureResult.Success && captureResult.SequencePairs == 3,
        "Capture-order fixture must produce all three sequential pairs.");
    string firstCapturePair = File.ReadAllLines(captureList)[0];
    Require(firstCapturePair.StartsWith("z_first.jpg a_second.jpg", StringComparison.Ordinal),
        "The ±8 sequence window must preserve supplied ImageTask order, not filename or Easting order.");
    string groupedList = Path.Combine(orderDir, "grouped-match-list.txt");
    var groupedResult = Hce600SpatialSequenceMatcher.WriteMatchList(orderDir, captureImages,
        groupedList, new[] { "ImageTask_A", "ImageTask_A", "ImageTask_B" });
    Require(groupedResult.Success && groupedResult.SequencePairs == 1 && groupedResult.TotalPairs == 1,
        "The ±8 sequential window must restart at each ImageTask boundary and must not bridge separate tasks.");

    string runWorkspace = Path.Combine(root, "pooled-block_RUN_order-fixture");
    string runImages = Path.Combine(runWorkspace, "images");
    Directory.CreateDirectory(runImages);
    var runStaged = new List<string>();
    var runSidecar = new StringBuilder("ImgName,Northing,Easting,Elevation\n");
    for (int i = 0; i < captureNames.Length; i++)
    {
        string stagedName = i.ToString("D6", CultureInfo.InvariantCulture) + "_" + captureNames[i];
        string stagedPath = Path.Combine(runImages, stagedName);
        File.Copy(captureImages[i], stagedPath);
        runStaged.Add(stagedPath);
        runSidecar.AppendLine($"{stagedName},0,{captureEastings[i].ToString(CultureInfo.InvariantCulture)},0");
    }
    string runSidecarPath = Path.Combine(runWorkspace, "posFile_NE.txt");
    File.WriteAllText(runSidecarPath, runSidecar.ToString(), new UTF8Encoding(false));
    Require(!File.Exists(Path.Combine(runImages, "posFile_NE.txt")),
        "Pooled posFile_NE.txt must remain at the _RUN_ workspace root, outside images.");
    string runMatchList = Path.Combine(runWorkspace, "spatial_sequence_match_list.txt");
    var runResult = Hce600SpatialSequenceMatcher.WriteMatchList(runImages, runStaged, runMatchList,
        new[] { "ImageTask_A", "ImageTask_A", "ImageTask_B" }, sidecarFilePath: runSidecarPath);
    Require(runResult.Success && File.Exists(runMatchList) && new FileInfo(runMatchList).Length > 0 &&
            runResult.SequencePairs == 1 &&
            File.ReadAllLines(runMatchList)[0].StartsWith("000000_z_first.jpg 000001_a_second.jpg", StringComparison.Ordinal),
        "A fresh _RUN_ workspace must build a non-empty capture-order match list from the root sidecar, while keeping sequential windows ImageTask-local.");

    string denseDir = Path.Combine(root, "spatial-sequence-dense-fixture");
    Directory.CreateDirectory(denseDir);
    var denseImages = new List<string>();
    var denseCsv = new StringBuilder("ImgName,Northing,Easting,Elevation,Yaw\n");
    for (int i = 0; i < 120; i++)
    {
        string name = "dense_" + i.ToString("D3", CultureInfo.InvariantCulture) + ".jpg";
        string path = Path.Combine(denseDir, name);
        File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
        denseImages.Add(path);
        denseCsv.AppendLine($"{name},0,{(i * 0.1).ToString(CultureInfo.InvariantCulture)},0,{(i * 3).ToString(CultureInfo.InvariantCulture)}");
    }
    File.WriteAllText(Path.Combine(denseDir, "posFile_NE.txt"), denseCsv.ToString(), new UTF8Encoding(false));
    var dense = Hce600SpatialSequenceMatcher.WriteMatchList(denseDir, denseImages,
        Path.Combine(denseDir, "match_list.txt"));
    Require(dense.Success && dense.SpatialPairs > 0 &&
            dense.MaxSpatialNeighborsPerFrameObserved <= Hce600SpatialSequenceMatcher.MaximumSpatialNeighborsPerFrame &&
            dense.MaxTotalNeighborsPerFrameObserved <= Hce600SpatialSequenceMatcher.MaximumTotalNeighborsPerFrame,
        "Dense spatial matching must cap every frame to at most 18 spatial neighbors and 26 total neighbors per frame.");
}

static void TestHce600BlockDiagnosticsArtifactWhitelist()
{
    Require(Hce600BlockDiagnosticsAutoUploadEngine.IsWorkspaceArtifactAllowed("logs/COLMAP/pooled_feature_extractor.log"),
        "Per-block COLMAP logs must be included in automatic diagnostics.");
    Require(Hce600BlockDiagnosticsAutoUploadEngine.IsWorkspaceArtifactAllowed("logs/OpenMVS/DensifyPointCloud.log"),
        "Per-block OpenMVS logs must be included in automatic diagnostics.");
    Require(Hce600BlockDiagnosticsAutoUploadEngine.IsWorkspaceArtifactAllowed("HCE600_POSE_PRIORS_REPORT.csv"),
        "Pose-prior report must be included in automatic diagnostics.");
    Require(Hce600BlockDiagnosticsAutoUploadEngine.IsWorkspaceArtifactAllowed("HCE600_SPARSE_MODEL_QA.json"),
        "Sparse QA report must be included in automatic diagnostics.");
    Require(Hce600BlockDiagnosticsAutoUploadEngine.IsWorkspaceArtifactAllowed("images/posFile_NE.txt"),
        "The block-local E/N/H pose-prior sidecar must be included.");
    Require(!Hce600BlockDiagnosticsAutoUploadEngine.IsWorkspaceArtifactAllowed("database.db"),
        "SQLite database must never be included in automatic diagnostics.");
    Require(!Hce600BlockDiagnosticsAutoUploadEngine.IsWorkspaceArtifactAllowed("openmvs/scene_dense.ply"),
        "Dense point clouds must never be included in automatic diagnostics.");
    Require(!Hce600BlockDiagnosticsAutoUploadEngine.IsWorkspaceArtifactAllowed("images/frame_0001.jpg"),
        "Source photographs must never be included in automatic diagnostics.");
    Require(Hce600BlockDiagnosticsAutoUploadEngine.IsFilterReportArtifactAllowed("Task18_HCE600_FRAME_FILTER.csv"),
        "Per-block frame-filter reports must be included.");
    Require(!Hce600BlockDiagnosticsAutoUploadEngine.IsFilterReportArtifactAllowed("frame_0001.ply"),
        "Frame-filter artifacts must remain text-only.");
}

static void TestColmapBinaryImageNameReader(string root)
{
    string path = Path.Combine(root, "colmap-images-binary-fixture.bin");
    using (var stream = File.Create(path))
    using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: false))
    {
        writer.Write((ulong)1); // num_images
        writer.Write(7); // image_id
        writer.Write(1.0); writer.Write(0.0); writer.Write(0.0); writer.Write(0.0); // qvec
        writer.Write(0.0); writer.Write(0.0); writer.Write(0.0); // tvec
        writer.Write(3); // camera_id
        writer.Write(Encoding.UTF8.GetBytes("task_01/frame_0007.jpg"));
        writer.Write((byte)0); // null-terminated image name
        writer.Write((ulong)2); // num_points2D
        writer.Write(10.0); writer.Write(20.0); writer.Write((long)-1);
        writer.Write(30.0); writer.Write(40.0); writer.Write((long)1234);
    }

    var names = Hce600ColmapGeoreference.ReadRegisteredImageNamesFromBinary(path);
    Require(names.Count == 1 && names[0] == "task_01/frame_0007.jpg",
        "COLMAP images.bin fallback must parse registered image names and skip point observations correctly.");
}



static void TestHce600ColmapBinarySim3(string root)
{
    const int observationCount = 24000;
    const int trackCount = 24000;
    string source = Path.Combine(root, "colmap-binary-sim3-source");
    string aligned = Path.Combine(root, "sparse_aligned_full_BUILD");
    Directory.CreateDirectory(source);

    using (var writer = new BinaryWriter(File.Create(Path.Combine(source, "cameras.bin"))))
    {
        writer.Write((ulong)1);
        writer.Write(1); // camera_id
        writer.Write(0); // SIMPLE_PINHOLE
        writer.Write((ulong)640);
        writer.Write((ulong)480);
        writer.Write(500d); writer.Write(320d); writer.Write(240d);
    }

    using (var writer = new BinaryWriter(File.Create(Path.Combine(source, "images.bin"))))
    {
        writer.Write((ulong)1);
        writer.Write(1); // image_id
        writer.Write(1d); writer.Write(0d); writer.Write(0d); writer.Write(0d); // qw qx qy qz
        writer.Write(-10d); writer.Write(-20d); writer.Write(-30d); // camera center = (10,20,30)
        writer.Write(1); // camera_id
        writer.Write(Encoding.UTF8.GetBytes("frame_long_track.jpg"));
        writer.Write((byte)0);
        writer.Write((ulong)observationCount);
        for (int i = 0; i < observationCount; i++)
        {
            writer.Write((double)(i % 1920));
            writer.Write((double)(i % 1080));
            writer.Write((ulong)7);
        }
    }

    using (var writer = new BinaryWriter(File.Create(Path.Combine(source, "points3D.bin"))))
    {
        writer.Write((ulong)1);
        writer.Write((ulong)7);
        writer.Write(10d); writer.Write(20d); writer.Write(30d);
        writer.Write((byte)120); writer.Write((byte)130); writer.Write((byte)140);
        writer.Write(0.25d);
        writer.Write((ulong)trackCount);
        for (int i = 0; i < trackCount; i++)
        {
            writer.Write(1); // image_id
            writer.Write(i); // point2D_idx
        }
    }

    var fit = new Hce600Sim3Fit(1d,
        new double[,] { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } },
        1399000d, 468000d, 125d, new[] { "frame_long_track.jpg" }, 0d, 0d);
    var stats = Hce600ColmapBinarySim3.TransformModel(source, aligned, fit);
    Require(stats.Cameras == 1 && stats.Images == 1 && stats.Points3D == 1 &&
            stats.Observations == observationCount && stats.TrackElements == trackCount,
        "C# binary Sim3 must preserve the complete long 2D observation list and 3D track.");

    using (var reader = new BinaryReader(File.OpenRead(Path.Combine(aligned, "images.bin"))))
    {
        Require(reader.ReadUInt64() == 1, "Aligned binary model must contain the original image.");
        int imageId = reader.ReadInt32();
        double qw = reader.ReadDouble(), qx = reader.ReadDouble(), qy = reader.ReadDouble(), qz = reader.ReadDouble();
        double tx = reader.ReadDouble(), ty = reader.ReadDouble(), tz = reader.ReadDouble();
        int cameraId = reader.ReadInt32();
        string imageName = ReadBinaryNullTerminatedUtf8(reader);
        ulong observations = reader.ReadUInt64();
        Require(imageId == 1 && cameraId == 1 && imageName == "frame_long_track.jpg" &&
                Math.Abs(qw - 1) < 1e-12 && Math.Abs(qx) < 1e-12 && Math.Abs(qy) < 1e-12 && Math.Abs(qz) < 1e-12 &&
                Math.Abs(tx + 1399010d) < 1e-6 && Math.Abs(ty + 468020d) < 1e-6 && Math.Abs(tz + 155d) < 1e-6,
            "C# binary Sim3 must transform the camera pose into large MSK-25 coordinates.");
        Require(observations == observationCount, "Aligned images.bin must retain all long 2D observations.");
        for (int i = 0; i < observationCount; i++)
        {
            Require(reader.ReadDouble() == (double)(i % 1920) &&
                    reader.ReadDouble() == (double)(i % 1080) &&
                    reader.ReadUInt64() == 7,
                "Binary Sim3 must preserve each 2D pixel and point3D association without text round-tripping.");
        }
        Require(reader.BaseStream.Position == reader.BaseStream.Length, "Aligned images.bin must have no trailing or truncated data.");
    }

    using (var reader = new BinaryReader(File.OpenRead(Path.Combine(aligned, "points3D.bin"))))
    {
        Require(reader.ReadUInt64() == 1 && reader.ReadUInt64() == 7, "Aligned points3D.bin must preserve the point ID.");
        Require(Math.Abs(reader.ReadDouble() - 1399010d) < 1e-6 &&
                Math.Abs(reader.ReadDouble() - 468020d) < 1e-6 &&
                Math.Abs(reader.ReadDouble() - 155d) < 1e-6,
            "C# binary Sim3 must transform 3D points into MSK-25 coordinates.");
        Require(reader.ReadByte() == 120 && reader.ReadByte() == 130 && reader.ReadByte() == 140 &&
                reader.ReadDouble() == 0.25d && reader.ReadUInt64() == trackCount,
            "Binary Sim3 must preserve point color, reprojection error and the full 3D track.");
        for (int i = 0; i < trackCount; i++)
            Require(reader.ReadInt32() == 1 && reader.ReadInt32() == i,
                "Binary Sim3 must preserve every point track element.");
        Require(reader.BaseStream.Position == reader.BaseStream.Length, "Aligned points3D.bin must have no trailing or truncated data.");
    }

    string localPly = Path.Combine(root, "local_scene_dense_binary_sim3.ply");
    File.WriteAllText(localPly,
        "ply\nformat ascii 1.0\nelement vertex 2\nproperty float x\nproperty float y\nproperty float z\nend_header\n10 20 30\n11 21 31\n");
    string workingPly = Path.Combine(root, "01_РЕЗУЛЬТАТЫ", "POOLED", "WORKING", "block_0001_WORKING.ply");
    Hce600RansacSim3.TransformDensePly(localPly, workingPly, fit);
    var cloud = PlyPointCloudReader.Load(workingPly, maximumDisplayPoints: 2);
    Require(cloud.VertexCount == 2 &&
            Math.Abs(cloud.DisplayVertices[0].X - 1399010d) < 0.01 &&
            Math.Abs(cloud.DisplayVertices[0].Y - 468020d) < 0.01 &&
            Math.Abs(cloud.DisplayVertices[0].Z - 155d) < 0.01,
        "A ready dense PLY must be written directly to POOLED/WORKING in MSK-25 without an external COLMAP process.");
    Require(!File.Exists(Path.Combine(aligned, "images.txt")) &&
            !Directory.Exists(Path.Combine(root, "sparse_aligned_full_TXT_BUILD")),
        "Binary sparse alignment must not create an intermediate TXT model for TXT-to-BIN conversion.");
}

static void TestHce600ColmapBinaryFilter(string root)
{
    const int sourceImages = 600;
    const int excludedImages = 283;
    const int retainedImages = sourceImages - excludedImages;
    const int ringPoints = retainedImages;
    const ulong invalidPoint = ulong.MaxValue;
    string source = Path.Combine(root, "binary-rtk-filter-source");
    string filtered = Path.Combine(root, "binary-rtk-filtered");
    string excludedPath = Path.Combine(root, "HCE600_RTK_EXCLUDE_IMAGE_NAMES.txt");
    Directory.CreateDirectory(source);

    using (var writer = new BinaryWriter(File.Create(Path.Combine(source, "cameras.bin"))))
    {
        writer.Write((ulong)1);
        writer.Write(1); writer.Write(0); writer.Write((ulong)640); writer.Write((ulong)480);
        writer.Write(500d); writer.Write(320d); writer.Write(240d);
    }
    using (var writer = new BinaryWriter(File.Create(Path.Combine(source, "images.bin"))))
    {
        writer.Write((ulong)sourceImages);
        for (int i = 0; i < sourceImages; i++)
        {
            int imageId = i + 1;
            writer.Write(imageId);
            writer.Write(1d); writer.Write(0d); writer.Write(0d); writer.Write(0d);
            // sparse_aligned_full_ransac already stores MSK-25 camera poses.
            writer.Write(-(1399000d + i)); writer.Write(-468000d); writer.Write(-155d);
            writer.Write(1);
            string name = "frame_" + i.ToString("D4", CultureInfo.InvariantCulture) + ".jpg";
            writer.Write(Encoding.UTF8.GetBytes(name)); writer.Write((byte)0);
            writer.Write((ulong)3);
            if (i < excludedImages)
            {
                writer.Write(0d); writer.Write(0d); writer.Write(i == 0 ? 9999UL : invalidPoint);
                writer.Write(1d); writer.Write(1d); writer.Write(invalidPoint);
                writer.Write(2d); writer.Write(2d); writer.Write(invalidPoint);
            }
            else
            {
                int local = i - excludedImages;
                ulong nextPoint = (ulong)(1000 + local);
                ulong previousPoint = (ulong)(1000 + ((local + retainedImages - 1) % retainedImages));
                writer.Write(0d); writer.Write(0d); writer.Write(nextPoint);
                writer.Write(1d); writer.Write(1d); writer.Write(previousPoint);
                writer.Write(2d); writer.Write(2d); writer.Write(local == 0 ? 9999UL : invalidPoint);
            }
        }
    }
    using (var writer = new BinaryWriter(File.Create(Path.Combine(source, "points3D.bin"))))
    {
        writer.Write((ulong)(ringPoints + 1));
        for (int i = 0; i < ringPoints; i++)
        {
            ulong pointId = (ulong)(1000 + i);
            int firstImage = excludedImages + i + 1;
            int secondImage = excludedImages + ((i + 1) % retainedImages) + 1;
            writer.Write(pointId);
            writer.Write(1399000d + i); writer.Write(468000d + i); writer.Write(155d);
            writer.Write((byte)100); writer.Write((byte)110); writer.Write((byte)120);
            writer.Write(0.1d);
            writer.Write((ulong)2);
            writer.Write(firstImage); writer.Write(0);
            writer.Write(secondImage); writer.Write(1);
        }
        writer.Write(9999UL);
        writer.Write(1399500d); writer.Write(468500d); writer.Write(155d);
        writer.Write((byte)1); writer.Write((byte)2); writer.Write((byte)3);
        writer.Write(0.5d);
        writer.Write((ulong)2);
        writer.Write(284); writer.Write(2); // one retained observation
        writer.Write(1); writer.Write(0);   // one excluded observation
    }
    File.WriteAllLines(excludedPath, Enumerable.Range(0, excludedImages)
        .Select(i => "frame_" + i.ToString("D4", CultureInfo.InvariantCulture) + ".jpg"),
        new UTF8Encoding(false));

    byte[] camerasBefore = File.ReadAllBytes(Path.Combine(source, "cameras.bin"));
    var stats = Hce600ColmapBinaryFilter.FilterModel(source, filtered, excludedPath);
    Require(stats.Cameras == 1 && stats.SourceImages == sourceImages &&
            stats.RetainedImages == retainedImages && stats.ExcludedImages == excludedImages,
        "C# RTK filter must remove exactly 283 excluded images from the MSK-25 binary sparse model.");
    Require(stats.SourcePoints == ringPoints + 1 && stats.RetainedPoints == ringPoints &&
            stats.RemovedPoints == 1 && stats.SourceTrackElements == (ulong)(ringPoints * 2 + 2) &&
            stats.RetainedTrackElements == (ulong)(ringPoints * 2) &&
            stats.ClearedImageObservations == 1,
        "C# RTK filter must remove points with fewer than two surviving observations and repair dangling image observations.");
    Require(camerasBefore.SequenceEqual(File.ReadAllBytes(Path.Combine(filtered, "cameras.bin"))),
        "RTK binary filter must copy cameras.bin byte-for-byte.");
    Require(!File.Exists(Path.Combine(filtered, "images.txt")) &&
            !File.Exists(Path.Combine(filtered, "points3D.txt")),
        "RTK binary filter must not serialize the filtered model through TXT.");

    var retainedObservationMap = new Dictionary<(int ImageId, int Point2DIndex), ulong>();
    using (var reader = new BinaryReader(File.OpenRead(Path.Combine(filtered, "images.bin"))))
    {
        Require(reader.ReadUInt64() == retainedImages, "Filtered images.bin has the wrong image count.");
        for (int i = 0; i < retainedImages; i++)
        {
            int imageId = reader.ReadInt32();
            _ = reader.ReadDouble(); _ = reader.ReadDouble(); _ = reader.ReadDouble(); _ = reader.ReadDouble();
            double tx = reader.ReadDouble(), ty = reader.ReadDouble(), tz = reader.ReadDouble();
            int cameraId = reader.ReadInt32();
            string name = ReadBinaryNullTerminatedUtf8(reader);
            ulong observations = reader.ReadUInt64();
            Require(imageId == excludedImages + i + 1 && cameraId == 1 &&
                    name == "frame_" + (excludedImages + i).ToString("D4", CultureInfo.InvariantCulture) + ".jpg" &&
                    Math.Abs(tx + (1399000d + excludedImages + i)) < 1e-6 &&
                    Math.Abs(ty + 468000d) < 1e-6 && Math.Abs(tz + 155d) < 1e-6 &&
                    observations == 3,
                "Filtered image records must retain their original names, camera poses and observation counts in MSK-25.");
            for (int j = 0; j < 3; j++)
            {
                _ = reader.ReadDouble(); _ = reader.ReadDouble();
                ulong pointId = reader.ReadUInt64();
                if (pointId != invalidPoint)
                    retainedObservationMap[(imageId, j)] = pointId;
                if (i == 0 && j == 2)
                    Require(pointId == invalidPoint, "A retained image must not reference a 3D point discarded with its excluded-camera track.");
            }
        }
        Require(reader.BaseStream.Position == reader.BaseStream.Length, "Filtered images.bin contains trailing data.");
    }

    using (var reader = new BinaryReader(File.OpenRead(Path.Combine(filtered, "points3D.bin"))))
    {
        Require(reader.ReadUInt64() == ringPoints, "Filtered points3D.bin has the wrong point count.");
        for (int i = 0; i < ringPoints; i++)
        {
            ulong pointId = reader.ReadUInt64();
            double x = reader.ReadDouble(), y = reader.ReadDouble(), z = reader.ReadDouble();
            _ = reader.ReadByte(); _ = reader.ReadByte(); _ = reader.ReadByte(); _ = reader.ReadDouble();
            ulong trackLength = reader.ReadUInt64();
            Require(pointId == (ulong)(1000 + i) && trackLength == 2 &&
                    Math.Abs(x - (1399000d + i)) < 1e-6 &&
                    Math.Abs(y - (468000d + i)) < 1e-6 && Math.Abs(z - 155d) < 1e-6,
                "Filtered points3D.bin must retain only points with two surviving observations and preserve MSK-25 coordinates.");
            for (int j = 0; j < 2; j++)
            {
                int imageId = reader.ReadInt32();
                int point2DIndex = reader.ReadInt32();
                Require(retainedObservationMap.TryGetValue((imageId, point2DIndex), out ulong observedPoint) &&
                        observedPoint == pointId,
                    "Every retained 3D track element must reference the reciprocal point3D observation in images.bin.");
            }
        }
        Require(reader.BaseStream.Position == reader.BaseStream.Length, "Filtered points3D.bin contains trailing data.");
    }
}

static string ReadBinaryNullTerminatedUtf8(BinaryReader reader)
{
    using var bytes = new MemoryStream();
    while (true)
    {
        byte value = reader.ReadByte();
        if (value == 0) return Encoding.UTF8.GetString(bytes.ToArray());
        bytes.WriteByte(value);
    }
}




static void TestHce600CentimetreConnectedFilteredAcceptance(string root)
{
    string directory = Path.Combine(root, "centimetre-connected-filtered-qa");
    Directory.CreateDirectory(directory);
    string fullImages = Path.Combine(directory, "full_images.txt");
    string fullPoints = Path.Combine(directory, "full_points3D.txt");
    string filteredImages = Path.Combine(directory, "filtered_images.txt");
    string filteredPoints = Path.Combine(directory, "filtered_points3D.txt");
    var full = new StringBuilder();
    for (int i = 0; i < 1365; i++)
    {
        int id = i + 1;
        full.AppendLine(FormattableString.Invariant($"{id} 1 0 0 0 {-i * 10.0:R} 0 0 1 full_{id:D4}.jpg"));
        full.AppendLine("0 0 0 0");
    }
    File.WriteAllText(fullImages, full.ToString(), new UTF8Encoding(false));
    File.WriteAllText(fullPoints, string.Empty, new UTF8Encoding(false));

    var kept = new StringBuilder();
    for (int i = 0; i < 156; i++)
    {
        int id = i + 1;
        kept.AppendLine(FormattableString.Invariant($"{id} 1 0 0 0 {-i * 0.1:R} 0 0 1 kept_{id:D4}.jpg"));
        kept.AppendLine("0 0 0 0");
    }
    File.WriteAllText(filteredImages, kept.ToString(), new UTF8Encoding(false));

    var points = new StringBuilder();
    for (int i = 0; i < 156; i++)
    {
        int id = i + 1, next = (i + 1) % 156 + 1;
        points.AppendLine(FormattableString.Invariant($"{id} 0 0 0 255 255 255 0.1 {id} 0 {next} 0"));
    }
    File.WriteAllText(filteredPoints, points.ToString(), new UTF8Encoding(false));
    var rows = Enumerable.Range(1, 156).Select(i => new Hce600RtkCameraResidualRow(
        $"kept_{i:D4}.jpg", $"frame_{i:D4}", 1399000 + i, 468000 + i, 10,
        Math.Sqrt(0.0099 * 0.0099 + 0.0105 * 0.0105), "PASS", false,
        0.0099, 0.0105)).ToArray();
    var residuals = new Hce600RtkCameraResidualReport(156, 156, 156, 0, 0, 0, rows);
    var result = Hce600PooledSparseModelQa.EvaluateFilteredModel(
        fullImages, fullPoints, filteredImages, filteredPoints, residuals);
    Require(result.IsValid && result.FilteredCameraCount == 156 &&
            result.LargestComponentCameras == 156 && result.LargestComponentShare == 1.0 &&
            result.IsolatedCameras == 0 && result.CoverageRatio < 0.50 &&
            result.CentimetreConnectedAcceptance &&
            Math.Abs(result.RmsPlanMeters - 0.0099) < 1e-9 &&
            Math.Abs(result.RmsHeightMeters - 0.0105) < 1e-9,
        "A 156-camera fully connected filtered model with 9.9/10.5 mm RMS must pass despite low source-block coverage.");
}

static void TestHce600SaveCameraZonedProductsDirectCSharpSim3(string root)
{
    // Mirrors the direct C# RANSAC Sim3 -> SaveCameraZonedProducts hand-off:
    // a georeferenced dense PLY, primary camera centres and the shared ready-product catalog.
    string source = Path.Combine(root, "direct-csharp-sim3-georeferenced.ply");
    File.WriteAllText(source, """
ply
format ascii 1.0
element vertex 3
property double x
property double y
property double z
property uchar red
property uchar green
property uchar blue
end_header
1398730.62 365372.77 28.08 255 0 0
1398730.63 365372.78 28.09 255 0 0
1398730.64 365372.79 28.10 255 0 0
""", new UTF8Encoding(false));

    var primaryCamera = new Hce600CameraAccuracy(
        "primary_0001.jpg", 1398730.62, 365372.77, 28.08,
        0.0099, 0.0105, true, true, false);
    string objectResultsRoot = Path.Combine(root, "direct-sim3-object-results");
    string pooledRunRoot = Path.Combine(objectResultsRoot, "HCE600_Stitch_Pooled_GLOBAL_test");
    string pooledResultsRoot = Path.Combine(pooledRunRoot, "01_РЕЗУЛЬТАТЫ", "POOLED");
    var georeference = new Hce600GeoreferenceResult
    {
        Success = true,
        GeoreferencedPlyPath = source,
        CameraAccuracy = new[] { primaryCamera },
        InlierCameraControls = 1,
        RmsResidual = 0.0099,
        RmsHeightResidual = 0.0105
    };

    // Mirror pooled georeference-only execution with cameraAccuracyOptions: null:
    // the engine must resolve the geodetic defaults before calling the shared saver.
    var resolvedAccuracy = Hce600BlockStitchEngine.ResolveCameraAccuracyOptions(null);
    Require(Math.Abs(resolvedAccuracy.PlanToleranceMeters - 0.05) < 1e-12 &&
            Math.Abs(resolvedAccuracy.HeightToleranceMeters - 0.08) < 1e-12 &&
            Math.Abs(resolvedAccuracy.PlanRejectToleranceMeters - 0.10) < 1e-12 &&
            Math.Abs(resolvedAccuracy.HeightRejectToleranceMeters - 0.10) < 1e-12,
        "A null camera-accuracy policy in pooled georeference-only execution must resolve to 5 cm / 8 cm / 10 cm geodetic defaults.");
    // Exercise the same SaveCameraZonedProducts helper used by the direct C# Sim3 branch,
    // with null optional Primary-name and rejected-residual arguments.
    var split = Hce600PooledBlockProductSaver.SaveCameraZonedProducts(
        source, 1, "GLOBAL/HCE600-GRAPH-0001", georeference, true,
        null, null, pooledResultsRoot, pooledRunRoot, null,
        CancellationToken.None,
        resolvedAccuracy with { GuardRadiusMeters = 0, GroundCorridorRadiusMeters = 0 },
        (_, _) => { }, _ => { });
    string readyPly = Path.Combine(Hce600ReadyPlyCatalog.GetDirectory(objectResultsRoot),
        "Блок_0001_МСК25_РАБОЧИЙ.ply");
    Require(split.WorkingPoints == 3 && File.Exists(readyPly) &&
            File.ReadAllText(readyPly).Contains("element vertex 3"),
        "Direct C# RANSAC Sim3 camera zoning must save the WORKING PLY to 00_ГОТОВЫЕ_3D_PLY without a null-argument failure.");
    Require(File.Exists(source) && File.ReadAllText(source).Contains("element vertex 3"),
        "Direct Sim3 product publishing must preserve the georeferenced source PLY.");
    var cameraQaUnavailable = new Hce600GeoreferenceResult { Success = georeference.Success, GeoreferencedPlyPath = georeference.GeoreferencedPlyPath, PlanToleranceMeters = georeference.PlanToleranceMeters, HeightToleranceMeters = georeference.HeightToleranceMeters, PlanRejectToleranceMeters = georeference.PlanRejectToleranceMeters, HeightRejectToleranceMeters = georeference.HeightRejectToleranceMeters, CameraAccuracy = Array.Empty<Hce600CameraAccuracy>(), InlierCameraControls = georeference.InlierCameraControls, RmsResidual = georeference.RmsResidual, RmsHeightResidual = georeference.RmsHeightResidual };
    var preservedWithoutCameraRows = Hce600PooledBlockProductSaver.SaveCameraZonedProducts(
        source, 2, "GLOBAL/HCE600-GRAPH-0002", cameraQaUnavailable, true,
        null, null, pooledResultsRoot, pooledRunRoot, null,
        CancellationToken.None,
        resolvedAccuracy with { GuardRadiusMeters = 0, GroundCorridorRadiusMeters = 0 },
        (_, _) => { }, _ => { });
    string readyWithoutCameraRows = Path.Combine(Hce600ReadyPlyCatalog.GetDirectory(objectResultsRoot),
        "Блок_0002_МСК25_РАБОЧИЙ.ply");
    Require(preservedWithoutCameraRows.WorkingPoints == 3 && File.Exists(readyWithoutCameraRows),
        "Missing per-camera RTK QA rows must not prevent preserving the already georeferenced whole-block dense PLY.");

}

static void TestHce600ReadyPlyCatalog(string root)
{
    string objectRoot = Path.Combine(root, "ready-ply-object-results");
    string source = Path.Combine(root, "ready-ply-sources");
    Directory.CreateDirectory(source);
    string working = Path.Combine(source, "working.ply");
    string anchor = Path.Combine(source, "anchor.ply");
    string overview = Path.Combine(source, "overview.ply");
    string merged = Path.Combine(source, "merged.ply");
    foreach (string path in new[] { working, anchor, overview, merged })
        File.WriteAllText(path, "ply\nformat ascii 1.0\nelement vertex 0\nend_header\n" + Path.GetFileName(path),
            new UTF8Encoding(false));
    Hce600ReadyPlyCatalog.PublishBlockProducts(objectRoot, 1, working, anchor, overview);
    Hce600ReadyPlyCatalog.PublishMergedCloud(objectRoot, merged);
    string directory = Hce600ReadyPlyCatalog.GetDirectory(objectRoot);
    string pooledRunRoot = Path.Combine(objectRoot, "HCE600_Stitch_Pooled_GLOBAL_regression");
    Require(string.Equals(Hce600ReadyPlyCatalog.ResolveObjectResultsRoot(pooledRunRoot),
                objectRoot, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Hce600ReadyPlyCatalog.TryFindObjectResultsRoot(
                Path.Combine(pooledRunRoot, "01_РЕЗУЛЬТАТЫ", "POOLED", "merged.ply")),
                objectRoot, StringComparison.OrdinalIgnoreCase),
        "Pooled run and nested 01_РЕЗУЛЬТАТЫ/POOLED paths must resolve to the object-level ready PLY catalog.");
    Require(File.Exists(Path.Combine(directory, "Блок_0001_МСК25_РАБОЧИЙ.ply")) &&
            File.Exists(Path.Combine(directory, "Блок_0001_ПОСАДКА_НА_ТОЧКИ.ply")) &&
            File.Exists(Path.Combine(directory, "Блок_0001_ОБЗОРНЫЙ_ЛОКАЛЬНЫЙ.ply")) &&
            File.Exists(Path.Combine(directory, "Сводное_облако_МСК25.ply")) &&
            Hce600ReadyPlyCatalog.List(objectRoot).Count == 4,
        "All four HCE600 PLY product types must be copied into the shared Russian-named object-results folder.");
    Require(File.ReadAllText(working).EndsWith("working.ply", StringComparison.Ordinal) &&
            File.ReadAllText(Path.Combine(directory, "Блок_0001_МСК25_РАБОЧИЙ.ply")).EndsWith("working.ply", StringComparison.Ordinal),
        "Publishing a ready PLY must preserve the original source and copy its contents.");
}

sealed class DisposableRaySet : IDisposable
{
    public void Dispose() { }
}
