using System.IO.Compression;
using Microsoft.Data.Sqlite;
using System;
using System.Text.Json;
using System.IO;
using System.Linq;
using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;
using OpenCvSharp;

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

// Regression: project opening must invoke the automatic material discovery pipeline.
// This guards against silently leaving the loader implemented but disconnected from import.
string repoRoot = Directory.GetCurrentDirectory();
if (!File.Exists(Path.Combine(repoRoot, "MainWindow.xaml.cs")))
    repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../"));
string mainWindowSource = File.ReadAllText(Path.Combine(repoRoot, "MainWindow.xaml.cs"));
string buildWorkflowSource = File.ReadAllText(Path.Combine(repoRoot, ".github", "workflows", "windows-build.yml"));
string photogrammetryEngineSource = File.ReadAllText(Path.Combine(repoRoot, "Engines", "PhotogrammetryEngine.cs"));
Require(buildWorkflowSource.Contains("External COLMAP/OpenMVS runtimes remain outside publish-standard.", StringComparison.Ordinal) &&
        !buildWorkflowSource.Contains("publish-standard/COLMAP", StringComparison.Ordinal) &&
        !buildWorkflowSource.Contains("publish-standard/OpenMVS", StringComparison.Ordinal) &&
        buildWorkflowSource.Contains("External photogrammetry engines must not be bundled", StringComparison.Ordinal),
    "The main distribution workflow must exclude external COLMAP/OpenMVS runtimes and reject accidental bundling.");
Require(photogrammetryEngineSource.Contains("ResolveColmapExecutable", StringComparison.Ordinal) &&
        photogrammetryEngineSource.Contains("Path.Combine(directory, \"bin\", \"colmap.exe\")", StringComparison.Ordinal) &&
        photogrammetryEngineSource.Contains("psi.ArgumentList.Add(\"/c\")", StringComparison.Ordinal),
    "Photogrammetry must resolve an installed COLMAP CLI from its wrapper folder and support batch fallback.");
string groundPhotogrammetrySource = File.ReadAllText(Path.Combine(repoRoot, "Engines", "GroundMediaEngine.Photogrammetry.cs"));
Require(groundPhotogrammetrySource.Contains("ResolveGroundColmapExecutable", StringComparison.Ordinal) &&
        groundPhotogrammetrySource.Contains("GroundColmapProcessSupervisor.BeginOperation()", StringComparison.Ordinal) &&
        groundPhotogrammetrySource.Contains("psi.ArgumentList.Add(\"/c\")", StringComparison.Ordinal) &&
        groundPhotogrammetrySource.Contains("GroundColmapProcessSupervisor.Register(proc)", StringComparison.Ordinal),
    "The legacy sparse GoPro runner must use the installed COLMAP wrapper, shared operation gate and child-process supervisor.");
var heavyOperationLease = GroundColmapProcessSupervisor.BeginOperation();
heavyOperationLease.Dispose();
heavyOperationLease.Dispose();
var heavyGateField = typeof(GroundColmapProcessSupervisor).GetField(
    "HeavyOperationGate", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
var heavyGate = heavyGateField?.GetValue(null) as System.Threading.SemaphoreSlim;
Require(heavyGate is not null && heavyGate.CurrentCount == 1 &&
        GroundColmapProcessSupervisor.ActiveOperationCount == 0,
    "Disposing a heavy photogrammetry operation lease twice over-released the global single-operation gate.");
string mainWindowXaml = File.ReadAllText(Path.Combine(repoRoot, "MainWindow.xaml"));
string diagnosticsUploadSource = File.ReadAllText(Path.Combine(repoRoot, "MainWindow.Diagnostics.cs"));
string fieldProcessingSource = File.ReadAllText(Path.Combine(repoRoot, "FieldProcessingWindow.xaml.cs"));
int chooseFieldFolderStart = fieldProcessingSource.IndexOf("private void BtnChooseFolder_Click", StringComparison.Ordinal);
int analyzeFieldFolderStart = fieldProcessingSource.IndexOf("private async void BtnAnalyze_Click", chooseFieldFolderStart, StringComparison.Ordinal);
Require(chooseFieldFolderStart >= 0 && analyzeFieldFolderStart > chooseFieldFolderStart &&
        fieldProcessingSource.Substring(chooseFieldFolderStart, analyzeFieldFolderStart - chooseFieldFolderStart)
            .Contains("BtnPrepareModelCapture.IsEnabled = BtnAnalyze.IsEnabled;", StringComparison.Ordinal) &&
        !fieldProcessingSource.Substring(chooseFieldFolderStart, analyzeFieldFolderStart - chooseFieldFolderStart)
            .Contains("TxtInventory.Clear();", StringComparison.Ordinal),
    "Choosing a field folder must enable the ModelCapture passport action without clearing the previous report.");

int legacyDiagnosticsStart = mainWindowSource.IndexOf("private async Task UploadDiagnosticsToPrivateGitHubAsync", StringComparison.Ordinal);
int legacyDiagnosticsEnd = mainWindowSource.IndexOf("private void BtnAppSettings_Click", legacyDiagnosticsStart, StringComparison.Ordinal);
Require(legacyDiagnosticsStart >= 0 && legacyDiagnosticsEnd > legacyDiagnosticsStart &&
        mainWindowSource.Substring(legacyDiagnosticsStart, legacyDiagnosticsEnd - legacyDiagnosticsStart)
            .Contains("await UploadDiagnosticsFromSettingsAsync();", StringComparison.Ordinal),
    "Legacy diagnostics entry point no longer delegates to the media-aware upload flow.");
Require(diagnosticsUploadSource.Contains("Отправить автоматический диагностический пакет ExpertNormCAD", StringComparison.Ordinal) &&
        diagnosticsUploadSource.Contains("Выбирать файлы, фотографии или видео не нужно.", StringComparison.Ordinal) &&
        diagnosticsUploadSource.Contains("DiagnosticsUploaderEngine.CreatePackage(\n                    Array.Empty<string>(), Array.Empty<string>())", StringComparison.Ordinal) &&
        diagnosticsUploadSource.Contains("DiagnosticsUploaderEngine.UploadAsync(\n                    zipPath, Array.Empty<string>(), token)", StringComparison.Ordinal) &&
        !diagnosticsUploadSource.Contains("Отдельно выберите оригинальные фото и видео", StringComparison.Ordinal) &&
        !diagnosticsUploadSource.Contains("DiagnosticsUploaderEngine.UploadAsync(zipPath, mediaFiles, token)", StringComparison.Ordinal),
    "Diagnostics upload must send the automatic package without separate export or original-media selection.");

string fieldMediaSource = File.ReadAllText(Path.Combine(repoRoot, "Engines", "FieldMediaEngine.cs"));
int importMethodStart = mainWindowSource.IndexOf("private async Task RunImportWithProgressAsync", StringComparison.Ordinal);
int auditMethodStart = mainWindowSource.IndexOf("private async void BtnRunAudit_Click", importMethodStart, StringComparison.Ordinal);
Require(importMethodStart >= 0 && auditMethodStart > importMethodStart &&
        mainWindowSource.Substring(importMethodStart, auditMethodStart - importMethodStart)
            .Contains("await AutoPopulateMatchedMaterialsForProjectAsync();", StringComparison.Ordinal),
    "Project import no longer invokes automatic material discovery after the primary drawing is loaded.");
int savedProjectMethodStart = mainWindowSource.IndexOf("private async void ApplyLoadedProjectFromFile", StringComparison.Ordinal);
int promptMethodStart = mainWindowSource.IndexOf("private string? PromptText", savedProjectMethodStart, StringComparison.Ordinal);
Require(savedProjectMethodStart >= 0 && promptMethodStart > savedProjectMethodStart &&
        mainWindowSource.Substring(savedProjectMethodStart, promptMethodStart - savedProjectMethodStart)
            .Contains("await AutoPopulateMatchedMaterialsForProjectAsync();", StringComparison.Ordinal),
    "Reopening a saved .encproj does not invoke automatic material discovery.");
int autoMethodStart = mainWindowSource.IndexOf("private async Task AutoPopulateMatchedMaterialsForProjectAsync", StringComparison.Ordinal);
int nextMethodStart = mainWindowSource.IndexOf("private async Task RunImportWithProgressAsync", autoMethodStart, StringComparison.Ordinal);
Require(autoMethodStart >= 0 && nextMethodStart > autoMethodStart &&
        mainWindowSource.Substring(autoMethodStart, nextMethodStart - autoMethodStart)
            .Contains("AutoScanAllDrivesAndMatchProject", StringComparison.Ordinal),
    "Automatic material discovery does not refresh the survey index before matching the project.");
Require(!mainWindowXaml.Contains("BtnLoadAdminTablets", StringComparison.Ordinal) &&
        !mainWindowSource.Contains("BtnLoadAdminTablets", StringComparison.Ordinal),
    "The obsolete manual + Tablets button or its handler has returned.");
Require(fieldMediaSource.Contains("ext is \".dxf\" or \".dwg\"", StringComparison.Ordinal) &&
        fieldMediaSource.Contains("CadFilesIndexed", StringComparison.Ordinal),
    "Survey indexing does not include DWG sources or migrate existing sessions to the expanded CAD index.");

var project = new UnifiedProjectModel();

// Regression: administrative tablet coordinates are transformed for display only.
// The source CAD vertices and Z values must remain untouched in the project model.
var rawTabletEntity = new CadPolylineEntity
{
    LayerName = "[Планшет_Адм] TEST",
    SourceFileName = "tablet-source.dxf",
    IsVisible = true
};
rawTabletEntity.Points.Add((100000.0, 300000.0));
rawTabletEntity.PointZ.Add(17.25);
var rawTabletPointsBefore = rawTabletEntity.Points.ToArray();
var rawTabletZBefore = rawTabletEntity.PointZ.ToArray();
var tabletDisplayPoint = AdminTabletsEngine.TransformTabletCoordinatesForDisplay(
    rawTabletEntity.Points[0].X, rawTabletEntity.Points[0].Y);
Require(Math.Abs(tabletDisplayPoint.X - 1464758.135060789) < 1e-6 &&
        Math.Abs(tabletDisplayPoint.Y - 618448.1161015213) < 1e-6,
    "Administrative tablet display transform no longer matches the accepted Vladivostok-to-MSK-25 formula.");
Require(rawTabletEntity.Points.SequenceEqual(rawTabletPointsBefore) &&
        rawTabletEntity.PointZ.SequenceEqual(rawTabletZBefore),
    "Display-only tablet transform modified source CAD XY/Z coordinates.");


// Regression: the controller explicitly defines X=North and Y=East.
// These expected geodetic coordinates are a code-path check, not a surveyed control point.
var vladikProfile = GeoAndRasterEngine.MskVladik;
Require(Math.Abs(vladikProfile.DxNorth - (-295819.208562371)) < 1e-9, "Verified Vladivostok DxNorth was not loaded.");
Require(Math.Abs(vladikProfile.DyEast - (-1373948.08218182)) < 1e-9, "Verified Vladivostok DyEast was not loaded.");
Require(Math.Abs(vladikProfile.RotationSec - (52.0 * 60.0 + 38.38231)) < 1e-9, "Verified Vladivostok rotation was not loaded.");
Require(Math.Abs(vladikProfile.PlanScaleK - 0.999869774474568) < 1e-12, "Verified Vladivostok scale was not loaded.");
var vladikGeo = GeoAndRasterEngine.MskVladivostokToWgs84(31000.0, 40000.0);
Require(Math.Abs(vladikGeo.Lat - 43.0125266174) < 1e-6 &&
        Math.Abs(vladikGeo.Lon - 132.0531884115) < 1e-6,
    $"Vladivostok controller axis-order regression failed: {vladikGeo.Lat:F8}, {vladikGeo.Lon:F8}.");

// Regression: tablet imports add new layer names after the ordinary project importer has run.
// Those layers must immediately enter LayerStates so the map renderer and layer panel can see them.
var tabletLayerProject = new UnifiedProjectModel();
tabletLayerProject.CadEntities.Add(new CadPolylineEntity
{
    LayerName = "[Планшет_Адм] 0",
    SourceFileName = "136-12.dwg",
    IsVisible = true
});
tabletLayerProject.RebuildLayerStatesFromEntities();
Require(tabletLayerProject.LayerStates.Any(x =>
        x.LayerName == "[Планшет_Адм] 0" && x.IsVisible && x.EntityCount == 1),
    "Imported administrative tablet layer was not registered as visible.");

// Regression: GoPro/Insta360 markers must remain individually visible at overview scales.
// Only UAV markers may be adaptively thinned.
var mediaScaleItems = Enumerable.Range(0, 100).Select(i => new FieldMediaItem
{
    FilePath = $"C:\\test\\gopro_{i:D4}.jpg",
    FileName = $"gopro_{i:D4}.jpg",
    MediaType = "GoPro",
    MskX = 1_400_000.0 + i * 0.1,
    MskY = 360_000.0 + i * 0.1,
    HasCoordinates = true
}).ToList();
var instaScaleItem = new FieldMediaItem
{
    FilePath = @"C:\test\insta_0001.jpg",
    FileName = "insta_0001.jpg",
    MediaType = "Insta360",
    MskX = 1_400_000.0,
    MskY = 360_000.0,
    HasCoordinates = true
};
mediaScaleItems.Add(instaScaleItem);
var mediaScaleVisible = FieldMediaScaleFilter.FilterMediaByScale(
    mediaScaleItems, 0.1, double.MinValue, double.MinValue, double.MaxValue, double.MaxValue);
Require(mediaScaleVisible.Count == 101,
    $"GoPro/Insta360 markers were hidden by scale filtering: expected 101, got {mediaScaleVisible.Count}.");

var uavScaleItems = Enumerable.Range(0, 100).Select(i => new FieldMediaItem
{
    FilePath = $"C:\\test\\uav_{i:D4}.jpg",
    FileName = $"uav_{i:D4}.jpg",
    MediaType = "БПЛА",
    MskX = 1_400_000.0 + i * 0.1,
    MskY = 360_000.0 + i * 0.1,
    HasCoordinates = true
}).ToList();
var uavScaleVisible = FieldMediaScaleFilter.FilterMediaByScale(
    uavScaleItems, 0.1, double.MinValue, double.MinValue, double.MaxValue, double.MaxValue);
Require(uavScaleVisible.Count < uavScaleItems.Count,
    "UAV overview decluttering unexpectedly stopped filtering UAV markers.");


var accepted = new CadPolylineEntity
{
    LayerName = UnderlayVisionGuideEngine.GuideLayerName,
    BlockName = "RASTER_ACCEPTED",
    Material = "RASTER_RAW_CONTOUR",
    FieldSemantics = "code=БОРДЮР;review=accepted",
    NetworkType = "Бордюр",
    IsUserEdited = true
};
accepted.Points.Add((100.125, 200.25));
accepted.Points.Add((101.5, 202.75));
accepted.PointZ.Add(12.345);
accepted.PointZ.Add(12.456);
project.CadEntities.Add(accepted);

var preview = new CadPolylineEntity
{
    LayerName = UnderlayVisionGuideEngine.GuideLayerName,
    BlockName = UnderlayVisionGuideEngine.GuideBlockTag,
    Material = "RASTER_RAW_CONTOUR"
};
preview.Points.Add((1, 2));
project.CadEntities.Add(preview);

var reviewMarker = new CadPolylineEntity
{
    LayerName = UnderlayVisionGuideEngine.GuideLayerName,
    BlockName = UnderlayVisionGuideEngine.GuideBlockTag,
    Material = "NEEDS_REVIEW_Q",
    FieldSemantics = "? shadow overlap"
};
reviewMarker.Points.Add((3, 4));
project.CadEntities.Add(reviewMarker);

var unrelatedGuideLayerEntity = new CadPolylineEntity
{
    LayerName = UnderlayVisionGuideEngine.GuideLayerName,
    BlockName = "USER_OBJECT",
    Material = "USER_DRAWING",
    IsUserEdited = true
};
unrelatedGuideLayerEntity.Points.Add((5, 6));
project.CadEntities.Add(unrelatedGuideLayerEntity);

var sameTagDifferentLayer = new CadPolylineEntity
{
    LayerName = "USER_LAYER",
    BlockName = UnderlayVisionGuideEngine.GuideBlockTag,
    Material = "USER_OBJECT"
};
sameTagDifferentLayer.Points.Add((7, 8));
project.CadEntities.Add(sameTagDifferentLayer);

var sourceDxfEntity = new CadPolylineEntity
{
    LayerName = "DXF_SOURCE",
    SourceFileName = "survey-original.dxf",
    BlockName = "FIELD_SOURCE",
    Material = "ORIGINAL"
};
sourceDxfEntity.Points.Add((9, 10));
sourceDxfEntity.PointZ.Add(99.9);
project.CadEntities.Add(sourceDxfEntity);

var acceptedPoints = accepted.Points.ToArray();
var acceptedZ = accepted.PointZ.ToArray();
var acceptedSemantics = accepted.FieldSemantics;
var acceptedMaterial = accepted.Material;
var acceptedBlock = accepted.BlockName;
var acceptedEdited = accepted.IsUserEdited;

var removed = UnderlayVisionGuideEngine.ClearGuides(project);

Require(removed == 2, $"Expected exactly 2 transient preview entities removed, got {removed}.");
Require(!project.CadEntities.Contains(preview), "Transient preview contour was not removed.");
Require(!project.CadEntities.Contains(reviewMarker), "Transient review marker was not removed.");
Require(project.CadEntities.Contains(accepted), "Accepted raster contour was deleted.");
Require(project.CadEntities.Contains(unrelatedGuideLayerEntity), "Unrelated user geometry on guide layer was deleted.");
Require(project.CadEntities.Contains(sameTagDifferentLayer), "Entity outside guide layer was deleted.");
Require(project.CadEntities.Contains(sourceDxfEntity), "Original DXF entity was deleted.");

Require(accepted.Points.SequenceEqual(acceptedPoints), "Accepted contour XY geometry changed.");
Require(accepted.PointZ.SequenceEqual(acceptedZ), "Accepted contour Z values changed.");
Require(accepted.FieldSemantics == acceptedSemantics, "Accepted contour field metadata changed.");
Require(accepted.Material == acceptedMaterial && accepted.BlockName == acceptedBlock, "Accepted contour classification metadata changed.");
Require(accepted.IsUserEdited == acceptedEdited, "Accepted contour edit state changed.");

var secondPassRemoved = UnderlayVisionGuideEngine.ClearGuides(project);
Require(secondPassRemoved == 0, $"Repeated cleanup unexpectedly removed {secondPassRemoved} entities.");
Require(project.CadEntities.Contains(accepted), "Accepted contour did not survive repeated cleanup.");


static CadPolylineEntity AddRawLine(UnifiedProjectModel target,
    (double X, double Y) a, (double X, double Y) b)
{
    var entity = new CadPolylineEntity
    {
        LayerName = "VISION_LINEAR_EDGE_REVIEW",
        Material = "RASTER_RAW_LINE",
        BlockName = "VISION_LINEAR_EDGE_STAGE_2",
        NetworkType = "Raw linear edge test"
    };
    entity.Points.Add(a);
    entity.PointZ.Add(0.0);
    entity.Points.Add(b);
    entity.PointZ.Add(0.0);
    target.CadEntities.Add(entity);
    return entity;
}

static UnifiedProjectModel BuildContinuityProject(
    params ((double X, double Y) A, (double X, double Y) B)[] lines)
{
    var target = new UnifiedProjectModel();
    foreach (var line in lines) AddRawLine(target, line.A, line.B);
    return target;
}

// Synthetic image test: Canny/Hough must extract review-only segments using metric GSD.
using (var syntheticImage = new Mat(256, 256, MatType.CV_8UC3, Scalar.Black))
using (var labels = new Mat(256, 256, MatType.CV_8UC1, Scalar.Black))
using (var invalidMask = new Mat(256, 256, MatType.CV_8UC1, Scalar.Black))
{
    Cv2.Line(syntheticImage, new Point(20, 128), new Point(235, 128), new Scalar(255, 255, 255), 3);
    var edgeProject = new UnifiedProjectModel();
    var extraction = SatelliteLinearEdgeCandidateEngine.AddReviewCandidates(
        syntheticImage, labels, new[] { 0 }, invalidMask,
        (x, y) => (x * 0.1, y * 0.1), edgeProject, stageId: 2);
    Require(extraction.Candidates > 0, "Canny/Hough did not extract a synthetic linear edge.");
    Require(edgeProject.CadEntities.All(e =>
        e.Material == "RASTER_RAW_LINE" && e.Points.Count == 2 &&
        (e.FieldSemantics ?? string.Empty).Contains("CLASS=UNASSIGNED", StringComparison.Ordinal)),
        "Linear edge extraction produced a non-review or non-linear entity.");

    var repeated = SatelliteLinearEdgeCandidateEngine.AddReviewCandidates(
        syntheticImage, labels, new[] { 0 }, invalidMask,
        (x, y) => (x * 0.1, y * 0.1), edgeProject, stageId: 2);
    Require(repeated.Candidates == extraction.Candidates,
        "Repeated linear edge extraction did not replace its own previous candidates.");
    Require(edgeProject.CadEntities.Count == repeated.Candidates,
        "Repeated extraction accumulated duplicate raw linear candidates.");
}

// Straight short gap: propose one chain while retaining both source segments.
var straightProject = BuildContinuityProject(
    ((0.0, 0.0), (10.0, 0.0)),
    ((11.0, 0.0), (20.0, 0.0)));
var straight = SatelliteLinearEdgeContinuityEngine.AddReviewProposals(straightProject);
Require(straight.Proposals == 1, $"Straight short gap should produce one proposal, got {straight.Proposals}.");
Require(straight.SegmentsInProposals == 2, "Straight proposal did not retain both source segments.");
Require(straightProject.CadEntities.Count(e => e.Material == "RASTER_RAW_LINE") == 2,
    "Continuity proposal removed source Hough segments.");
var chain = straightProject.CadEntities.Single(e => e.Material == "RASTER_EDGE_CHAIN_PROPOSAL");
Require(chain.Points.Count == 4 &&
        (chain.FieldSemantics ?? string.Empty).Contains("REVIEW_REQUIRED=1", StringComparison.Ordinal),
    "Continuity proposal geometry or review metadata is incomplete.");

// Re-running continuity replaces only its own proposals.
var straightAgain = SatelliteLinearEdgeContinuityEngine.AddReviewProposals(straightProject);
Require(straightAgain.Proposals == 1 &&
        straightProject.CadEntities.Count(e => e.Material == "RASTER_EDGE_CHAIN_PROPOSAL") == 1,
    "Repeated continuity pass accumulated duplicate proposals.");

// Real corners and long gaps must not be joined.
var cornerProject = BuildContinuityProject(
    ((0.0, 0.0), (10.0, 0.0)),
    ((10.5, 0.0), (10.5, 10.0)));
Require(SatelliteLinearEdgeContinuityEngine.AddReviewProposals(cornerProject).Proposals == 0,
    "A genuine right-angle corner was incorrectly joined.");

var longGapProject = BuildContinuityProject(
    ((0.0, 0.0), (10.0, 0.0)),
    ((12.0, 0.0), (20.0, 0.0)));
Require(SatelliteLinearEdgeContinuityEngine.AddReviewProposals(longGapProject).Proposals == 0,
    "A gap longer than the configured maximum was incorrectly joined.");

// A junction with two plausible continuations is ambiguous and must remain unjoined.
var branchProject = BuildContinuityProject(
    ((0.0, 0.0), (10.0, 0.0)),
    ((11.0, 0.0), (20.0, 0.0)),
    ((11.0, 0.2), (20.0, 0.2)));
var branchResult = SatelliteLinearEdgeContinuityEngine.AddReviewProposals(branchProject);
Require(branchResult.Proposals == 0 && branchResult.AmbiguousEndpoints > 0,
    "An ambiguous junction was automatically connected.");

// A gentle curved continuation is eligible for review, not automatic acceptance.
var curveProject = BuildContinuityProject(
    ((0.0, 0.0), (10.0, 0.0)),
    ((10.5, 0.2), (20.0, 2.0)));
Require(SatelliteLinearEdgeContinuityEngine.AddReviewProposals(curveProject).Proposals == 1,
    "A gentle continuation across a short gap was not proposed.");

// Clearing the non-green pass removes only its raw/proposed lines, preserving accepted geometry.
var acceptedLine = new CadPolylineEntity
{
    LayerName = "ROAD_EDGE_ACCEPTED",
    Material = "RASTER_RAW_LINE",
    BlockName = "RASTER_ACCEPTED",
    IsUserEdited = true
};
acceptedLine.Points.Add((30, 0));
acceptedLine.Points.Add((40, 0));
straightProject.CadEntities.Add(acceptedLine);
int cleared = UnderlayVisionGuideEngine.ClearVectorizationPass(
    straightProject, RasterVectorizationPass.NonGreenContours);
Require(cleared == 3, $"Expected two raw lines and one proposal cleared, got {cleared}.");
Require(straightProject.CadEntities.Count == 1 &&
        ReferenceEquals(straightProject.CadEntities[0], acceptedLine),
    "Clearing non-green candidates deleted accepted geometry or left temporary line results.");

Console.WriteLine("PASS: transient cleanup preserves accepted/source geometry; Canny/Hough extraction and conservative linear continuity tests passed.");

// Spatial scene persistence regression: legacy project JSON without SpatialScene must remain readable.
var legacyProject = JsonSerializer.Deserialize<UnifiedProjectModel>("{}");
Require(legacyProject is not null && legacyProject.SpatialScene is not null &&
        legacyProject.SpatialScene.SchemaVersion == 1 &&
        legacyProject.SpatialScene.RegistrationStatus == "Unregistered",
    "A legacy project without SpatialScene did not receive safe default scene metadata.");

// New scene round-trip preserves disabled-by-default sources, point/media identities,
// separate adjustment/check points and external geometry provenance.
var spatialProject = new UnifiedProjectModel();
var fieldSource = new SpatialSourceRecord
{
    Id = "source-landstar",
    SourceKind = "LandStar8",
    CoordinateSystem = "МСК-25, зона 1",
    VerticalDatum = "TEST_DATUM",
    IsIncluded = false
};
var lowerPhoto = new SpatialSourceRecord
{
    Id = "media-lower",
    SourceKind = "i30VR-LowerPhoto",
    CoordinateSystem = "МСК-25, зона 1",
    VerticalDatum = "TEST_DATUM"
};
var frontPhoto = new SpatialSourceRecord
{
    Id = "media-front",
    SourceKind = "i30VR-FrontPhoto",
    CoordinateSystem = "МСК-25, зона 1",
    VerticalDatum = "TEST_DATUM"
};
spatialProject.SpatialScene.Sources.AddRange(new[] { fieldSource, lowerPhoto, frontPhoto });
spatialProject.SpatialScene.PointObservations.Add(new SpatialPointObservation
{
    SourceId = fieldSource.Id,
    PointId = "P-001",
    Easting = 1000.25,
    Northing = 2000.5,
    Height = 12.75,
    PlanAccuracyM = 0.025,
    HeightAccuracyM = 0.052,
    SigmaEastM = 0.012,
    SigmaNorthM = 0.018,
    SigmaHeightM = 0.031,
    TiltDeg = 1.4,
    AccuracyValueKind = "ControllerReported",
    AccuracySourceField = "GNSSAccuracy",
    CoordinateSystem = "МСК-25, зона 1",
    VerticalDatum = "TEST_DATUM",
    LowerCameraMediaSourceId = lowerPhoto.Id,
    FrontCameraMediaSourceId = frontPhoto.Id,
    MediaLinkStatus = "Verified"
});
spatialProject.SpatialScene.ControlPoints.Add(new SpatialControlPoint
{
    Id = "gcp-1", PointName = "GCP-1", Easting = 1000, Northing = 2000, Height = 12,
    CoordinateSystem = "МСК-25, зона 1", VerticalDatum = "TEST_DATUM", UseForAdjustment = true
});
spatialProject.SpatialScene.ControlPoints.Add(new SpatialControlPoint
{
    Id = "check-1", PointName = "CHECK-1", Easting = 1010, Northing = 2010, Height = 13,
    CoordinateSystem = "МСК-25, зона 1", VerticalDatum = "TEST_DATUM", UseAsIndependentCheck = true
});
spatialProject.SpatialScene.Registrations.Add(new SpatialRegistrationRecord
{
    Id = "registration-1", Status = "Verified",
    CoordinateSystem = "МСК-25, зона 1", VerticalDatum = "TEST_DATUM",
    SourceIds = new() { fieldSource.Id },
    AdjustmentPointIds = new() { "gcp-1" },
    IndependentCheckPointIds = new() { "check-1" },
    RmsE = 0.01, RmsN = 0.02, RmsZ = 0.03
});
spatialProject.SpatialScene.GeometryProducts.Add(new SpatialGeometryProduct
{
    ProductKind = "PointCloud", DisplayName = "Combined preview",
    RegistrationId = "registration-1", SourceIds = new() { fieldSource.Id },
    GeometryStatus = "Georeferenced"
});
spatialProject.SpatialScene.RegistrationStatus = "Verified";
var spatialJson = JsonSerializer.Serialize(spatialProject);
var restoredSpatialProject = JsonSerializer.Deserialize<UnifiedProjectModel>(spatialJson);
Require(restoredSpatialProject is not null &&
        restoredSpatialProject.SpatialScene.Sources.Count == 3 &&
        !restoredSpatialProject.SpatialScene.Sources.Single(x => x.Id == "source-landstar").IsIncluded &&
        restoredSpatialProject.SpatialScene.PointObservations.Single().PointId == "P-001" &&
        restoredSpatialProject.SpatialScene.PointObservations.Single().PlanAccuracyM == 0.025 &&
        restoredSpatialProject.SpatialScene.PointObservations.Single().HeightAccuracyM == 0.052 &&
        restoredSpatialProject.SpatialScene.PointObservations.Single().TiltDeg == 1.4 &&
        restoredSpatialProject.SpatialScene.PointObservations.Single().AccuracySourceField == "GNSSAccuracy" &&
        restoredSpatialProject.SpatialScene.PointObservations.Single().LowerCameraMediaSourceId == "media-lower" &&
        restoredSpatialProject.SpatialScene.PointObservations.Single().FrontCameraMediaSourceId == "media-front" &&
        restoredSpatialProject.SpatialScene.ControlPoints.Count == 2 &&
        restoredSpatialProject.SpatialScene.Registrations.Single().IndependentCheckPointIds.Single() == "check-1" &&
        restoredSpatialProject.SpatialScene.GeometryProducts.Single().RegistrationId == "registration-1",
    "Spatial scene serialization lost source toggles, point/media links, control roles or geometry provenance.");
Require(SpatialSceneValidator.Validate(restoredSpatialProject!.SpatialScene).Count == 0,
    "A valid synthetic spatial scene failed validation.");

// Safety regression: a point cannot be used for adjustment and independent checking simultaneously.
restoredSpatialProject.SpatialScene.ControlPoints[0].UseAsIndependentCheck = true;
Require(SpatialSceneValidator.Validate(restoredSpatialProject.SpatialScene)
        .Any(x => x.Contains("both an adjustment point", StringComparison.Ordinal)),
    "Spatial scene validator accepted a control point reused as an independent check point.");
restoredSpatialProject.SpatialScene.ControlPoints[0].UseAsIndependentCheck = false;

// Safety regression: an unverified registration must never support a georeferenced product.
restoredSpatialProject.SpatialScene.Registrations[0].Status = "Unverified";
Require(SpatialSceneValidator.Validate(restoredSpatialProject.SpatialScene)
        .Any(x => x.Contains("without a verified registration", StringComparison.Ordinal)),
    "Spatial scene validator accepted a georeferenced product backed only by an unverified registration.");

Console.WriteLine("PASS: spatial scene legacy/new project persistence, point-photo provenance, GCP/check separation and georeference gating.");

 // Field-point accuracy assessment: configurable plan/height bands, independent axis status,
 // exact inclusive boundaries, and explicit unknown state for missing controller values.
 var pointQualitySettings = new SpatialPointQualitySettings();
 Require(pointQualitySettings.PlanGreenMaxCm == 4.0 &&
         pointQualitySettings.PlanYellowMaxCm == 6.0 &&
         pointQualitySettings.PlanBlueMaxCm == 8.0 &&
         pointQualitySettings.HeightGreenMaxCm == 4.0 &&
         pointQualitySettings.HeightYellowMaxCm == 6.0 &&
         pointQualitySettings.HeightBlueMaxCm == 10.0,
     "Default field point quality thresholds do not match the agreed HRMS/VRMS limits.");
 var planBelowGreen = SpatialPointAccuracyEngine.ClassifyPlanAccuracy(0.039);
 var planAtGreen = SpatialPointAccuracyEngine.ClassifyPlanAccuracy(0.04);
 var planAtYellow = SpatialPointAccuracyEngine.ClassifyPlanAccuracy(0.06);
 var planAtBlue = SpatialPointAccuracyEngine.ClassifyPlanAccuracy(0.08);
 var planAboveBlue = SpatialPointAccuracyEngine.ClassifyPlanAccuracy(0.080001);
 var heightBelowGreen = SpatialPointAccuracyEngine.ClassifyHeightAccuracy(0.039);
 var heightAtGreen = SpatialPointAccuracyEngine.ClassifyHeightAccuracy(0.04);
 var heightAtYellow = SpatialPointAccuracyEngine.ClassifyHeightAccuracy(0.06);
 var heightBelowRed = SpatialPointAccuracyEngine.ClassifyHeightAccuracy(0.0999);
 var heightAtRed = SpatialPointAccuracyEngine.ClassifyHeightAccuracy(0.10);
 Require(planBelowGreen == PointAccuracyBand.Green &&
         planAtGreen == PointAccuracyBand.Yellow &&
         planAtYellow == PointAccuracyBand.Blue &&
         planAtBlue == PointAccuracyBand.Blue &&
         planAboveBlue == PointAccuracyBand.Red &&
         heightBelowGreen == PointAccuracyBand.Green &&
         heightAtGreen == PointAccuracyBand.Yellow &&
         heightAtYellow == PointAccuracyBand.Blue &&
         heightBelowRed == PointAccuracyBand.Blue &&
         heightAtRed == PointAccuracyBand.Red,
     "Field point quality thresholds do not classify the agreed HRMS/VRMS boundary semantics.");
 var mixedQuality = SpatialPointAccuracyEngine.Assess(0.02, 0.08);
 Require(mixedQuality.PlanBand == PointAccuracyBand.Green &&
         mixedQuality.HeightBand == PointAccuracyBand.Blue &&
         mixedQuality.OverallBand == PointAccuracyBand.Blue,
     "Overall point quality did not take the worse axis while preserving plan/height details.");
 var unknownQuality = SpatialPointAccuracyEngine.Assess(null, 0.02);
 Require(unknownQuality.PlanBand == PointAccuracyBand.Unknown &&
         unknownQuality.OverallBand == PointAccuracyBand.Unknown,
     "Missing controller accuracy was incorrectly classified as acceptable.");
 var knownCriticalWithMissingAxis = SpatialPointAccuracyEngine.Assess(0.11, null);
 Require(knownCriticalWithMissingAxis.OverallBand == PointAccuracyBand.Red,
     "A known critical plan error was hidden by a missing height accuracy value.");
 pointQualitySettings.PlanGreenMaxCm = 4.0;
 pointQualitySettings.PlanYellowMaxCm = 7.0;
 pointQualitySettings.HeightGreenMaxCm = 5.0;
 pointQualitySettings.HeightYellowMaxCm = 8.0;
 spatialProject.SpatialScene.PointQualitySettings = pointQualitySettings;
 var qualityRoundTrip = JsonSerializer.Deserialize<UnifiedProjectModel>(JsonSerializer.Serialize(spatialProject));
 Require(qualityRoundTrip is not null &&
         qualityRoundTrip.SpatialScene.PointQualitySettings.PlanGreenMaxCm == 4.0 &&
         qualityRoundTrip.SpatialScene.PointQualitySettings.HeightYellowMaxCm == 8.0,
     "Custom field point quality thresholds were not preserved in the project file.");
 Console.WriteLine("PASS: field point quality thresholds, independent plan/height bands, unknown-state handling and project persistence.");


// Loaded-media bridge regression: copy only existing in-memory indexes, never initiate a scan.
// Repeated sync must preserve source identity and the user's include/exclude toggle.
var mediaSyncProject = new UnifiedProjectModel();
var loadedMediaFixture = new FieldMediaItem
{
    FilePath = @"C:\FieldData\GoPro\PANO001.jpg",
    FileName = "PANO001.jpg",
    MediaType = "GoPro",
    HasCoordinates = true,
    MskX = 1400000.25,
    MskY = 360000.75,
    AltitudeM = 117.9,
    HeadingDeg = 45.0
};
var loadedPanoramaFixture = new GroundPanoramaFrame
{
    FilePath = @"C:\FieldData\GoPro\PANO001.jpg",
    FileName = "PANO001.jpg",
    IsEquirectangular360 = true,
    HasCoordinates = true,
    MskE = 1400000.25,
    MskN = 360000.75,
    AltitudeM = 117.9,
    PoseHeadingDeg = 45.0,
    CapturedAtUtc = new DateTime(2026, 12, 19, 8, 0, 0, DateTimeKind.Utc)
};
int mediaAddedFirst = SpatialSceneSyncEngine.SyncLoadedMedia(
    mediaSyncProject, new[] { loadedMediaFixture }, new[] { loadedPanoramaFixture });
Require(mediaAddedFirst == 1 && mediaSyncProject.SpatialScene.Sources.Count == 1,
    "Loaded-media bridge did not deduplicate the same image from the two in-memory indexes.");
var syncedMediaSource = mediaSyncProject.SpatialScene.Sources.Single();
Require(syncedMediaSource.SourceKind == "Spherical360" &&
        syncedMediaSource.HasPlanCoordinates &&
        Math.Abs(syncedMediaSource.Easting - 1400000.25) < 1e-9 &&
        Math.Abs(syncedMediaSource.Northing - 360000.75) < 1e-9 &&
        syncedMediaSource.CoordinateSystem == "МСК-25, зона 1" &&
        string.IsNullOrEmpty(syncedMediaSource.VerticalDatum) &&
        !syncedMediaSource.IsIncluded,
    "Loaded-media bridge lost source type/plan coordinates or incorrectly inferred vertical datum/include state.");
string stableMediaSourceId = syncedMediaSource.Id;
syncedMediaSource.IsIncluded = true;
int mediaAddedSecond = SpatialSceneSyncEngine.SyncLoadedMedia(
    mediaSyncProject, new[] { loadedMediaFixture }, new[] { loadedPanoramaFixture });
Require(mediaAddedSecond == 0 &&
        mediaSyncProject.SpatialScene.Sources.Count == 1 &&
        mediaSyncProject.SpatialScene.Sources[0].Id == stableMediaSourceId &&
        mediaSyncProject.SpatialScene.Sources[0].IsIncluded,
    "Repeated loaded-media sync duplicated the source or reset the user's layer toggle.");

Console.WriteLine("PASS: existing in-memory ground media sync is deterministic, deduplicated and does not infer a vertical datum.");

// Video/GNSS trajectory bridge regression: preserve the timestamped metric path separately
// from image sources and leave vertical datum explicitly unresolved.
var trajectoryProject = new UnifiedProjectModel();
var trackFixture = new GroundTrackRecord
{
    SourceFilePath = @"C:\FieldData\GoPro\walkaround.mp4",
    SourceFileName = "walkaround.mp4",
    DeviceKind = "GoPro GPMF",
    Samples = new List<GpsTrackSample>
    {
        new() { TimestampUtc = new DateTime(2026, 12, 19, 8, 0, 0, DateTimeKind.Utc), VideoOffsetSec = 0, MskE = 1400000, MskN = 360000, AltitudeM = 117.5, HeadingDeg = 10, SpeedMps = 0.8, FixQuality = 3, Dop = 1.2 },
        new() { TimestampUtc = new DateTime(2026, 12, 19, 8, 0, 1, DateTimeKind.Utc), VideoOffsetSec = 1, MskE = 1400001, MskN = 360001, AltitudeM = 117.6, HeadingDeg = 12, SpeedMps = 0.9, FixQuality = 3, Dop = 1.1 }
    }
};
int tracksAdded = SpatialSceneSyncEngine.SyncLoadedMedia(
    trajectoryProject, Array.Empty<FieldMediaItem>(), Array.Empty<GroundPanoramaFrame>(), new[] { trackFixture });
Require(tracksAdded == 1 &&
        trajectoryProject.SpatialScene.Trajectories.Count == 1 &&
        trajectoryProject.SpatialScene.Trajectories[0].Samples.Count == 2 &&
        trajectoryProject.SpatialScene.Trajectories[0].CoordinateSystem == "МСК-25, зона 1" &&
        string.IsNullOrEmpty(trajectoryProject.SpatialScene.Trajectories[0].VerticalDatum),
    "Loaded GNSS video track was not persisted as a separate timestamped trajectory with explicit datum uncertainty.");
Require(SpatialSceneValidator.Validate(trajectoryProject.SpatialScene).Count == 0,
    "A valid loaded GNSS trajectory failed scene validation.");

Console.WriteLine("PASS: existing GNSS video tracks persist as timestamped trajectories without inventing vertical datum.");


// GNSS base-station styling regression: identity colors are stable and independent
// from the shared plan/height accuracy thresholds.
var stationStyleScene = new SpatialReconstructionScene();
var stationA = SpatialBaseStationStyleEngine.GetOrCreate(stationStyleScene, "BASE-01", "База 01");
var stationB = SpatialBaseStationStyleEngine.GetOrCreate(stationStyleScene, "BASE-02", "База 02");
Require(stationA.ColorHex == "#2F80ED" && stationB.ColorHex == "#F2994A" &&
        stationA.ColorHex != stationB.ColorHex,
    "Different GNSS base stations did not receive distinct stable display colors.");
var stationAAgain = SpatialBaseStationStyleEngine.GetOrCreate(stationStyleScene, "BASE-01", "База 01 обновлена");
Require(ReferenceEquals(stationA, stationAAgain) &&
        stationAAgain.ColorHex == "#2F80ED" &&
        stationAAgain.DisplayName == "База 01 обновлена" &&
        stationStyleScene.BaseStationAppearances.Count == 2,
    "Repeated base-station style lookup changed its color or duplicated the station.");
var stationObservation = new SpatialPointObservation
{
    PointId = "P-001",
    BaseStationId = "BASE-02",
    PlanAccuracyM = 0.01,
    HeightAccuracyM = 0.02
};
var stationSceneRoundTrip = JsonSerializer.Deserialize<SpatialReconstructionScene>(
    JsonSerializer.Serialize(stationStyleScene));
var stationObservationRoundTrip = JsonSerializer.Deserialize<SpatialPointObservation>(
    JsonSerializer.Serialize(stationObservation));
Require(stationSceneRoundTrip is not null &&
        stationSceneRoundTrip.BaseStationAppearances.Count == 2 &&
        SpatialBaseStationStyleEngine.GetColor(stationSceneRoundTrip, "BASE-02") == "#F2994A" &&
        stationObservationRoundTrip?.BaseStationId == "BASE-02",
    "Base-station identity or display colors were not preserved in project serialization.");
var stationQuality = SpatialPointAccuracyEngine.Assess(
    stationObservation.PlanAccuracyM, stationObservation.HeightAccuracyM, new SpatialPointQualitySettings());
Require(stationQuality.PlanBand == PointAccuracyBand.Green &&
        stationQuality.HeightBand == PointAccuracyBand.Green &&
        stationStyleScene.PointQualitySettings.PlanGreenMaxCm == 4.0 &&
        stationStyleScene.PointQualitySettings.HeightGreenMaxCm == 4.0,
    "Base-station display styling altered the common point-quality thresholds or assessment.");
Console.WriteLine("PASS: GNSS base stations have persistent distinct display colors; accuracy thresholds remain common across stations.");

// i30VR posFile parser: header-driven columns, quoted filenames, invariant numbers,
// preservation of every original field, and no inferred CRS or vertical datum.
var posFileFixture = "ImgName,Latitude,Longitude,Altitude,Roll,Pitch,Yaw,FS,GPSWeek,ImgGPSTime,IMUGPSTime,R_c^n,SolutionStatus,Accuracy,LatStd,LonStd,AltStd,PitchStd,RollStd,YawStd\n" +
    "\"IMG,0001.jpg\",43.104,131.963,117.984,1.25,-2.5,179.75,0,2440,123456.5,123456.4,raw-matrix,FIX,0.02,0.01,0.01,0.03,0.1,0.1,0.2\n";
var parsedPosFile = FieldPosFileParser.Parse(posFileFixture);
Require(parsedPosFile.Errors.Count == 0 && parsedPosFile.Records.Count == 1,
    "posFile parser did not read the synthetic documented-header fixture.");
var parsedPose = parsedPosFile.Records[0];
Require(parsedPose.ImageName == "IMG,0001.jpg" &&
        parsedPose.Latitude == 43.104 && parsedPose.Longitude == 131.963 &&
        parsedPose.Altitude == 117.984 && parsedPose.Roll == 1.25 &&
        parsedPose.Pitch == -2.5 && parsedPose.Yaw == 179.75,
    "posFile parser mapped one of the first seven documented fields incorrectly.");
Require(parsedPose.RawValues["SolutionStatus"] == "FIX" &&
        parsedPose.RawValues["R_c^n"] == "raw-matrix" &&
        parsedPose.RawValues["Accuracy"] == "0.02" &&
        parsedPosFile.SourceColumns.Count == 20,
    "posFile parser failed to preserve source fields beyond the interpreted camera pose.");
Require(parsedPose.FS == "0" && parsedPose.GPSWeek == 2440 &&
        parsedPose.ImgGPSTime == "123456.5" && parsedPose.IMUGPSTime == "123456.4" &&
        parsedPose.RotationMatrix == "raw-matrix" && parsedPose.SolutionStatus == "FIX" &&
        parsedPose.Accuracy == 0.02 && parsedPose.LatStd == 0.01 &&
        parsedPose.LonStd == 0.01 && parsedPose.AltStd == 0.03 &&
        parsedPose.PitchStd == 0.1 && parsedPose.RollStd == 0.1 && parsedPose.YawStd == 0.2,
    "posFile parser did not expose the documented extended timing, quality and uncertainty fields as typed properties.");
var misspelledPitchStd = FieldPosFileParser.Parse(
    "ImgName,PithStd,RollStd,YawStd\nframe.jpg,0.12,0.13,0.14\n");
Require(misspelledPitchStd.Records.Count == 1 &&
        misspelledPitchStd.Records[0].PitchStd == 0.12 &&
        misspelledPitchStd.Records[0].RollStd == 0.13 &&
        misspelledPitchStd.Records[0].YawStd == 0.14,
    "posFile parser did not accept the documented PithStd spelling.");
var extendedOnlyPosFile = FieldPosFileParser.Parse(
    "ImgName,Latitude,Longitude,Altitude,Roll,Pitch,Yaw,FS,GPSWeek,ImgGPSTime,IMUGPSTime,R_c^n,SolutionStatus,Accuracy,LatStd,LonStd,AltStd,PithStd,RollStd,YawStd\n" +
    ",,,,,,,1,2440,123,122,matrix,FIX,0.02,0.01,0.01,0.03,0.1,0.1,0.2\n");
Require(extendedOnlyPosFile.Records.Count == 1 &&
        extendedOnlyPosFile.Records[0].SolutionStatus == "FIX" &&
        !extendedOnlyPosFile.Warnings.Any(x => x.Contains("нет распознанных значений", StringComparison.Ordinal)),
    "posFile parser incorrectly treated a row with only extended documented fields as unrecognized.");
var reorderedPosFile = FieldPosFileParser.Parse(
    "Yaw;ImgName;Longitude;Latitude;Altitude;Roll;Pitch;SolutionStatus\n" +
    "90;frame_02.jpg;132.5;43.2;12.3;0;1;FLOAT\n");
Require(reorderedPosFile.Records.Count == 1 &&
        reorderedPosFile.Records[0].ImageName == "frame_02.jpg" &&
        reorderedPosFile.Records[0].Latitude == 43.2 &&
        reorderedPosFile.Records[0].Yaw == 90,
    "posFile parser depended on fixed column order or comma delimiter.");
var invalidPosFile = FieldPosFileParser.Parse(
    "ImgName,Latitude,Longitude,Altitude,Roll,Pitch,Yaw\nframe.jpg,not-a-number,132.0,,0,0,0\n");
Require(invalidPosFile.Records.Count == 1 &&
        invalidPosFile.Records[0].Latitude is null &&
        invalidPosFile.Records[0].RawValues["Latitude"] == "not-a-number" &&
        invalidPosFile.Warnings.Count > 0,
    "posFile parser did not preserve malformed numeric source data as unknown with a warning.");

var realHceCompactPosFile = FieldPosFileParser.Parse(
    "##ImgName,Lat,Lon,Alt,Roll,Pitch,Yaw\n" +
    "IMG0000.jpg,42.998128674635645,131.90066063129967,42.280641483908866,-165.3402349885111,-81.58607772936033,-179.22335057350804,0,2449,530696.0,530696.0,0.9707504,0.0019833,0.2400836,-0.2372183,-0.1463072,0.9603756,0.0370307,-0.9892368,-0.1415574,4,0.6253447071198494,0.0,0.0,0.0,0.0,0.0,0.0,2026-12-19 03:24:40\n");
Require(realHceCompactPosFile.Errors.Count == 0 && realHceCompactPosFile.Records.Count == 1,
    "Real HCE600 compact-header posFile row was not read.");
var realHcePose = realHceCompactPosFile.Records[0];
Require(realHcePose.ImageName == "IMG0000.jpg" &&
        Math.Abs(realHcePose.Latitude!.Value - 42.998128674635645) < 1e-12 &&
        Math.Abs(realHcePose.Longitude!.Value - 131.90066063129967) < 1e-12 &&
        Math.Abs(realHcePose.Altitude!.Value - 42.280641483908866) < 1e-9,
    "HCE600 abbreviated Lat/Lon/Alt aliases were not mapped to the geographic pose.");
Require(realHcePose.FS == "0" && realHcePose.GPSWeek == 2449 &&
        realHcePose.ImgGPSTime == "530696.0" && realHcePose.IMUGPSTime == "530696.0" &&
        realHcePose.RotationMatrix?.Split(',').Length == 9 &&
        realHcePose.SolutionStatus == "4" &&
        Math.Abs(realHcePose.Accuracy!.Value - 0.6253447071198494) < 1e-12 &&
        realHcePose.CaptureTimestampRaw == "2026-12-19 03:24:40" &&
        realHcePose.ExtraValues.Count == 22 &&
        realHcePose.RawValues["GPSWeek"] == "2449",
    "HCE600's 22 trailing GNSS/IMU, matrix, quality and timestamp fields were not mapped losslessly.");
Require(!realHceCompactPosFile.Warnings.Any(x => x.Contains("отсутствует столбец Latitude", StringComparison.Ordinal)),
    "HCE600 Lat alias incorrectly triggered a missing Latitude warning.");

var realHceLocalPose = FieldPosNeFileParser.Parse(
    "##ImgName,Northing,Easting,Elevation,Roll,Pitch,Yaw\n" +
    "IMG0000.jpg,346657.9177310975,1396460.5791166266,15.63065734858791,-165.3402349885111,-81.58607772936033,-179.22335057350804\n");
Require(realHceLocalPose.Errors.Count == 0 && realHceLocalPose.Records.Count == 1 &&
        realHceLocalPose.Records[0].ImageName == "IMG0000.jpg" &&
        Math.Abs(realHceLocalPose.Records[0].Northing!.Value - 346657.9177310975) < 1e-9 &&
        Math.Abs(realHceLocalPose.Records[0].Easting!.Value - 1396460.5791166266) < 1e-9 &&
        Math.Abs(realHceLocalPose.Records[0].Elevation!.Value - 15.63065734858791) < 1e-9,
    "HCE600 posFile_NE local Northing/Easting/Elevation fields were not parsed separately from WGS84.");
Console.WriteLine("PASS: real HCE600 compact posFile and local posFile_NE layouts are parsed without conflating coordinate systems.");

string hceInspectorRoot = Path.Combine(Path.GetTempPath(), "enc-hce-inspector-" + Guid.NewGuid().ToString("N"));
try
{
    string taskRoot = Path.Combine(hceInspectorRoot, "ImageTask", "Задача1");
    string imagesRoot = Path.Combine(taskRoot, "Images");
    Directory.CreateDirectory(imagesRoot);
    File.WriteAllBytes(Path.Combine(imagesRoot, "IMG0000.jpg"), new byte[] { 1, 2, 3 });
    File.WriteAllText(Path.Combine(taskRoot, "posFile.txt"),
        "##ImgName,Lat,Lon,Alt,Roll,Pitch,Yaw\n" +
        "IMG0000.jpg,42.998128674635645,131.90066063129967,42.280641483908866,-165.3402349885111,-81.58607772936033,-179.22335057350804,0,2449,530696.0,530696.0,0.9707504,0.0019833,0.2400836,-0.2372183,-0.1463072,0.9603756,0.0370307,-0.9892368,-0.1415574,4,0.6253447071198494,0,0,0,0,0,0,2026-12-19 03:24:40\n");
    File.WriteAllText(Path.Combine(taskRoot, "posFile_NE.txt"),
        "##ImgName,Northing,Easting,Elevation,Roll,Pitch,Yaw\n" +
        "IMG0000.jpg,346657.9177310975,1396460.5791166266,15.63065734858791,-165.3402349885111,-81.58607772936033,-179.22335057350804\n");
    var inspection = FieldImageTaskInspector.InspectFolder(hceInspectorRoot);
    var geographic = inspection.Files.Single(x => !x.IsLocalCoordinateSidecar);
    var local = inspection.Files.Single(x => x.IsLocalCoordinateSidecar);
    Require(geographic.RowsWithLatitudeLongitude == 1 && geographic.RowsWithAltitude == 1 &&
            geographic.MatchedImageNames.Contains("IMG0000.jpg") &&
            geographic.TimeReferenceSamples[0].GpsWeek == "2449",
        "HCE600 ImageTask inspector did not interpret and match the real compact geographic pose row.");
    Require(local.RowsWithNorthingEasting == 1 && local.RowsWithAltitude == 1 &&
            local.MatchedImageNames.Contains("IMG0000.jpg"),
        "HCE600 ImageTask inspector did not interpret and match the separate local NE pose row.");
}
finally
{
    if (Directory.Exists(hceInspectorRoot)) Directory.Delete(hceInspectorRoot, true);
}
Console.WriteLine("PASS: ImageTask inspector matches both geographic and local pose sidecars to task-scoped image files.");


Console.WriteLine("PASS: i30VR posFile parser is header-driven, delimiter-aware and preserves raw fields without geodetic assumptions.");



// Full field export snapshot: every extension is copied, relative paths are retained,
// each new copy is SHA-256 verified, repeated runs are idempotent, and conflicts never overwrite.
string fieldCopyTemp = Path.Combine(Path.GetTempPath(), "ExpertNormCAD_FieldCopyTest_" + Guid.NewGuid().ToString("N"));
string fieldCopySource = Path.Combine(fieldCopyTemp, "source");
string fieldCopyDestination = Path.Combine(fieldCopyTemp, "destination");
Directory.CreateDirectory(Path.Combine(fieldCopySource, "CHCNAV", "Projects", "ImageTask"));
File.WriteAllText(Path.Combine(fieldCopySource, "unknown-device-format.bin"), "opaque source bytes");
File.WriteAllText(Path.Combine(fieldCopySource, "CHCNAV", "Projects", "ImageTask", "camera.custom"), "camera metadata");
try
{
    var firstCopy = FieldExportCopyEngine.CopyAll(fieldCopySource, fieldCopyDestination);
    Require(firstCopy.TotalFiles == 2 && firstCopy.CopiedFiles == 2 &&
            firstCopy.AlreadyPresent == 0 && firstCopy.Errors.Count == 0,
        "Full field export snapshot did not copy every file extension and nested directory.");
    Require(File.ReadAllText(Path.Combine(fieldCopyDestination, "unknown-device-format.bin")) == "opaque source bytes" &&
            File.ReadAllText(Path.Combine(fieldCopyDestination, "CHCNAV", "Projects", "ImageTask", "camera.custom")) == "camera metadata",
        "Full field export snapshot changed file contents or relative paths.");

    var secondCopy = FieldExportCopyEngine.CopyAll(fieldCopySource, fieldCopyDestination);
    Require(secondCopy.CopiedFiles == 0 && secondCopy.AlreadyPresent == 2 && secondCopy.Errors.Count == 0,
        "Repeated full field export snapshot was not idempotent for identical files.");

    File.WriteAllText(Path.Combine(fieldCopyDestination, "unknown-device-format.bin"), "different destination bytes");
    var conflictCopy = FieldExportCopyEngine.CopyAll(fieldCopySource, fieldCopyDestination);
    Require(conflictCopy.Errors.Count == 1 &&
            File.ReadAllText(Path.Combine(fieldCopyDestination, "unknown-device-format.bin")) == "different destination bytes",
        "Full field export snapshot overwrote a conflicting destination file.");

    bool rejectedNestedDestination = false;
    try
    {
        FieldExportCopyEngine.CopyAll(fieldCopySource, Path.Combine(fieldCopySource, "inside"));
    }
    catch (InvalidOperationException) { rejectedNestedDestination = true; }
    Require(rejectedNestedDestination, "Full field export snapshot accepted a destination nested inside the source tree.");
}
finally
{
    if (Directory.Exists(fieldCopyTemp))
        Directory.Delete(fieldCopyTemp, recursive: true);
}
Console.WriteLine("PASS: full field export copy preserves unknown files and paths, verifies hashes, resumes safely and never overwrites conflicts.");


// Cooperative cancellation stops before the next file and reports a resumable partial snapshot.
string fieldCancelTemp = Path.Combine(Path.GetTempPath(), "ExpertNormCAD_FieldCancelTest_" + Guid.NewGuid().ToString("N"));
string fieldCancelSource = Path.Combine(fieldCancelTemp, "source");
Directory.CreateDirectory(fieldCancelSource);
File.WriteAllText(Path.Combine(fieldCancelSource, "large.raw"), "source data");
try
{
    using var alreadyCancelled = new System.Threading.CancellationTokenSource();
    alreadyCancelled.Cancel();
    var cancelledCopy = FieldExportCopyEngine.CopyAll(fieldCancelSource, Path.Combine(fieldCancelTemp, "destination"),
        cancellationToken: alreadyCancelled.Token);
    Require(cancelledCopy.WasCancelled && cancelledCopy.CopiedFiles == 0,
        "Full field export snapshot did not honor cancellation before processing the next file.");
}
finally
{
    if (Directory.Exists(fieldCancelTemp))
        Directory.Delete(fieldCancelTemp, recursive: true);
}
Console.WriteLine("PASS: field export snapshot cancellation is cooperative and leaves a resumable verified partial copy.");


// Generic LandStar/posFile_NE delimited table reader: preserve all raw columns, duplicate headers,
// quoted delimiters, sparse rows, extra cells and physical source line numbers.
var landStarTableFixture = "\nPoint ID;Code;Easting;Northing;Height;Point ID\n" +
    "P-001;\"EDGE;CURB\";360001.25;1400001.5;12.75;source-id-1\n" +
    "P-002;WALL;360002.0;1400002.0;13.0;source-id-2\n" +
    "P-003;SPOT\n";
var landStarTable = FieldDelimitedTableParser.Parse(landStarTableFixture);
Require(landStarTable.Errors.Count == 0 && landStarTable.Delimiter == ';' &&
        landStarTable.Columns.Count == 6 && landStarTable.Rows.Count == 3,
    "Generic field table parser did not read a semicolon-delimited LandStar fixture.");
Require(landStarTable.Rows[0].Fields["Code"] == "EDGE;CURB" &&
        landStarTable.Rows[0].Fields["Point ID#2"] == "source-id-1" &&
        landStarTable.Rows[0].SourceLineNumber == 3,
    "Generic field table parser lost quoted content, duplicate header identity or source line number.");
Require(landStarTable.Rows[2].MissingValueCount == 4 &&
        landStarTable.Rows[2].SourceLineNumber == 5,
    "Generic field table parser did not retain sparse rows and physical line numbers.");
var tabTable = FieldDelimitedTableParser.Parse("Image\tLocalE\tLocalN\nframe.jpg\t500.25\t700.75\n");
Require(tabTable.Delimiter == '\t' && tabTable.Rows.Count == 1 &&
        tabTable.Rows[0].Fields["LocalE"] == "500.25" &&
        tabTable.Rows[0].Fields["LocalN"] == "700.75",
    "Generic field table parser did not support tab-delimited local-coordinate metadata.");
Console.WriteLine("PASS: generic LandStar/posFile_NE table reader preserves raw headers, values, delimiters and row provenance.");


// Carlson RW5: preserve raw total-station/GNSS records, interpret only documented fields,
// retain source units from MO/UN, and never reduce observations or assign a project CRS.
var rw5Fixture =
    "JB,NMSAMPLE,DT06-27-2003,TM14:21:53\n" +
    "MO,AD0,UN1,SF1.00000000,EC1,EO0.0,AU0\n" +
    "OC,OP1,N 5000.00000,E 5000.00000,EL100.000,--CP\n" +
    "BK,OP1,BP2,BS315.0000,BC0.0044\n" +
    "LS,HI5.000000,HR6.000000\n" +
    "SS,OP1,FP2,AR0.044,ZE86.0133,SD10.313750,--FENCE1\n" +
    "SP,PN100,N 5002.0000,E 5000.0000,EL100.0000,--PP\n" +
    "GPS,PN701,LA42.214630920,LN-71.081409184,EL-21.8459,--CP\n" +
    "G1,BP0,PN3,DX-3444.43582,DY-4918.56294,DZ3862.46787\n" +
    "G2,VX0.00013303,VY0.00008997,VZ0.00014449\n" +
    "G3,XY-0.00005549,XZ0.00010642,YZ-0.00005627\n" +
    "G4,BVARP,RVAPC\n" +
    "XX,FOO1,UNPARSED";
var rw5 = FieldRw5RawParser.Parse(rw5Fixture);
Require(rw5.Errors.Count == 0 && rw5.Records.Count == 13 &&
        rw5.JobName == "SAMPLE" && rw5.JobDate == "06-27-2003" &&
        rw5.JobTime == "14:21:53" && rw5.DistanceUnitCode == 1 &&
        rw5.DistanceUnitName == "Metres" && rw5.ScaleFactor == 1.0,
    "RW5 parser did not preserve job metadata and the documented MO/UN distance unit.");
var rw5Occupy = rw5.Records.Single(x => x.RecordType == "OC");
Require(rw5Occupy.PointName == "1" && rw5Occupy.Northing == 5000.0 &&
        rw5Occupy.Easting == 5000.0 && rw5Occupy.Elevation == 100.0 &&
        rw5Occupy.Notes == "CP" && rw5Occupy.CoordinateKind.StartsWith("Grid", StringComparison.Ordinal),
    "RW5 parser did not read an OC grid-coordinate record and note.");
var rw5SideShot = rw5.Records.Single(x => x.RecordType == "SS");
Require(rw5SideShot.PointName == "2" && rw5SideShot.OccupyPointName == "1" &&
        rw5SideShot.ForesightPointName == "2" && rw5SideShot.AngleRight == 0.044 &&
        rw5SideShot.ZenithAngle == 86.0133 && rw5SideShot.SlopeDistance == 10.31375 &&
        rw5SideShot.CoordinateKind.Contains("not reduced", StringComparison.Ordinal),
    "RW5 parser incorrectly lost or reduced a total-station sideshot observation.");
var rw5Gps = rw5.Records.Single(x => x.RecordType == "GPS");
Require(rw5Gps.PointName == "701" && rw5Gps.Latitude == 42.214630920 &&
        rw5Gps.Longitude == -71.081409184 && rw5Gps.Elevation == -21.8459 &&
        rw5Gps.CoordinateKind.StartsWith("WGS84", StringComparison.Ordinal),
    "RW5 parser did not distinguish WGS84 GNSS positions from local grid coordinates.");
var rw5Vector = rw5.Records.Single(x => x.RecordType == "G1");
Require(rw5Vector.DeltaX == -3444.43582 && rw5Vector.DeltaY == -4918.56294 &&
        rw5Vector.DeltaZ == 3862.46787 &&
        rw5.Records.Single(x => x.RecordType == "G2").VarianceX == 0.00013303 &&
        rw5.Records.Single(x => x.RecordType == "G3").CovarianceXY == -0.00005549,
    "RW5 parser did not preserve GNSS vector, variance and covariance records.");
Require(rw5.UnknownRecordTypes.Contains("XX") &&
        rw5.Records.Single(x => x.RecordType == "XX").UnknownTokens.Contains("FOO1") &&
        rw5.FieldCodes.Count == rw5.FieldCodes.Distinct(StringComparer.OrdinalIgnoreCase).Count(),
    "RW5 parser did not preserve unknown record types/tokens or return unique field codes.");
Console.WriteLine("PASS: Carlson RW5 parser preserves raw records, source units, GNSS vectors and total-station observations without coordinate reduction.");


// Read-only LandStar database reconnaissance: detect SQLite by file signature even with
// an unknown extension, inspect schema and quoted identifiers, and never read table rows.
string dbInspectTemp = Path.Combine(Path.GetTempPath(), "ExpertNormCAD_FieldDbTest_" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(dbInspectTemp);
string landStarDbPath = Path.Combine(dbInspectTemp, "LandStarProject.customdata");
string secondDbPath = Path.Combine(dbInspectTemp, "SurveyCache.db");
try
{
    var dbBuilder = new SqliteConnectionStringBuilder { DataSource = landStarDbPath, Pooling = false };
    using (var db = new SqliteConnection(dbBuilder.ToString()))
    {
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText =
            "CREATE TABLE \"Survey Points\" (\"Point Code\" TEXT PRIMARY KEY, \"Easting\" REAL NOT NULL, \"Northing\" REAL NOT NULL);" +
            "CREATE VIEW \"Point View\" AS SELECT \"Point Code\", \"Easting\", \"Northing\" FROM \"Survey Points\";" +
            "INSERT INTO \"Survey Points\" VALUES ('P-001', 500001.25, 7000001.50);";
        command.ExecuteNonQuery();
    }

    var secondBuilder = new SqliteConnectionStringBuilder { DataSource = secondDbPath, Pooling = false };
    using (var db = new SqliteConnection(secondBuilder.ToString()))
    {
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "CREATE TABLE MediaLinks (PointId TEXT, MediaPath TEXT);";
        command.ExecuteNonQuery();
    }

    string backupZipPath = Path.Combine(dbInspectTemp, "system_prj_backup.zip");
    using (var archive = ZipFile.Open(backupZipPath, ZipArchiveMode.Create))
        archive.CreateEntryFromFile(landStarDbPath, "backup/ProjectDB.dat");

    var dbInspection = FieldDatabaseInspector.InspectFolder(dbInspectTemp);
    Require(dbInspection.OpenedDatabases == 3 && dbInspection.TotalTables == 3 && dbInspection.TotalViews == 2,
        "Field database inspector did not detect both SQLite databases and their tables/views.");
    var landStarDb = dbInspection.Files.Single(f => f.RelativePath == "LandStarProject.customdata");
    Require(landStarDb.LooksLikeDatabase && landStarDb.Error == null &&
            landStarDb.Tables.Any(t => t.ObjectType == "table" && t.Name == "Survey Points") &&
            landStarDb.Tables.Any(t => t.ObjectType == "view" && t.Name == "Point View"),
        "Field database inspector failed to detect a SQLite file with an unknown extension or its schema objects.");
    var embeddedDb = dbInspection.Files.Single(f => f.RelativePath == "system_prj_backup.zip!/backup/ProjectDB.dat");
    Require(embeddedDb.LooksLikeDatabase && embeddedDb.Error == null &&
            embeddedDb.Tables.Any(t => t.Name == "Survey Points"),
        "Field database inspector did not inspect a SQLite database embedded in a LandStar-style ZIP backup.");

    var pointTable = landStarDb.Tables.Single(t => t.Name == "Survey Points");
    Require(pointTable.Columns.Count == 3 &&
            pointTable.Columns.Single(x => x.Name == "Point Code").PrimaryKeyOrder == 1 &&
            pointTable.Columns.Single(x => x.Name == "Easting").NotNull,
        "Field database inspector did not preserve column names, declared constraints or primary key metadata.");

    using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = landStarDbPath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
    {
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM \"Survey Points\";";
        Require(Convert.ToInt32(command.ExecuteScalar()) == 1,
            "Read-only field database inspection unexpectedly changed project table rows.");
    }
}
finally
{
    if (Directory.Exists(dbInspectTemp))
        Directory.Delete(dbInspectTemp, recursive: true);
}
Console.WriteLine("PASS: read-only field database inspector detects unknown-extension SQLite files and preserves LandStar-style schema metadata.");


// i30VR USB Mass Storage export must copy unknown file extensions as well as GNSS files,
// preserve source files and never overwrite a previously imported different version.
string receiverImportTemp = Path.Combine(Path.GetTempPath(), "ExpertNormCAD_ReceiverImportTest_" + Guid.NewGuid().ToString("N"));
string receiverRoot = Path.Combine(receiverImportTemp, "repo_TEST");
string receiverData = Path.Combine(receiverRoot, "record_1", "20261219", "hcn");
string receiverDestination = Path.Combine(receiverImportTemp, "project-data");
Directory.CreateDirectory(receiverData);
string unknownReceiverFile = Path.Combine(receiverData, "opaque-device-payload.qxyz");
string rinexReceiverFile = Path.Combine(receiverData, "station.obs");
File.WriteAllText(unknownReceiverFile, "unknown binary payload placeholder");
File.WriteAllText(rinexReceiverFile, "RINEX observation placeholder");
try
{
    var receiverScan = new PrinCeDeviceScanResult();
    receiverScan.ReceiverRoots.Add(receiverRoot);

    var firstImport = await PrinCeDeviceImportEngine.CopyAsync(receiverScan, receiverDestination);
    string importedUnknown = Path.Combine(receiverDestination, "PrinCe_i30VR", "repo_TEST",
        "record_1", "20261219", "hcn", "opaque-device-payload.qxyz");
    string importedRinex = Path.Combine(receiverDestination, "PrinCe_i30VR", "repo_TEST",
        "record_1", "20261219", "hcn", "station.obs");
    Require(firstImport.Copied == 2 && firstImport.Errors.Count == 0 &&
            File.ReadAllText(importedUnknown) == "unknown binary payload placeholder" &&
            File.ReadAllText(importedRinex) == "RINEX observation placeholder",
        "i30VR USB importer did not preserve all extensions and relative directory structure.");

    var secondImport = await PrinCeDeviceImportEngine.CopyAsync(receiverScan, receiverDestination);
    Require(secondImport.Unchanged == 2 && secondImport.Copied == 0,
        "i30VR USB importer did not detect already imported identical files.");

    File.WriteAllText(unknownReceiverFile, "newer unknown device payload");
    var thirdImport = await PrinCeDeviceImportEngine.CopyAsync(receiverScan, receiverDestination);
    string[] importedVersions = Directory.GetFiles(Path.GetDirectoryName(importedUnknown)!,
        "opaque-device-payload.source-*.qxyz");
    Require(thirdImport.Copied == 1 && thirdImport.Unchanged == 1 &&
            File.ReadAllText(importedUnknown) == "unknown binary payload placeholder" &&
            importedVersions.Length == 1 &&
            File.ReadAllText(importedVersions[0]) == "newer unknown device payload",
        "i30VR USB importer overwrote an older version instead of preserving both source versions.");
}
finally
{
    if (Directory.Exists(receiverImportTemp))
        Directory.Delete(receiverImportTemp, recursive: true);
}
Console.WriteLine("PASS: i30VR USB import copies every extension, preserves source versions and resumes without overwriting conflicts.");


// ImageTask sidecar inspection: parse manufacturer posFile fields, preserve local sidecar columns,
// and match only exact image filenames while reporting missing references.
string imageTaskTemp = Path.Combine(Path.GetTempPath(), "ExpertNormCAD_ImageTaskTest_" + Guid.NewGuid().ToString("N"));
string imageTaskRoot = Path.Combine(imageTaskTemp, "CHCNAV", "Projects", "SurveyA", "ImageTask");
Directory.CreateDirectory(Path.Combine(imageTaskRoot, "images"));
File.WriteAllText(Path.Combine(imageTaskRoot, "images", "frame_001.jpg"), "image-one");
File.WriteAllText(Path.Combine(imageTaskRoot, "images", "frame_002.jpg"), "image-two");
File.WriteAllText(Path.Combine(imageTaskRoot, "posFile.txt"),
    "ImgName;Latitude;Longitude;Altitude;Roll;Pitch;Yaw;SolutionStatus;Accuracy;GPSWeek;ImgGPSTime;IMUGPSTime;LatStd;LonStd;AltStd\n" +
    "frame_001.jpg;43.100;131.900;117.9;0;0;90;FIX;0.02;2415;345600.125;345600.100;0.005;0.006;0.010\n" +
    "images/frame_002.jpg;43.200;131.800;118.1;1;2;89;FIX;0.03;2415;345601.125;345601.100;0.005;0.006;0.010\n" +
    "missing.jpg;43.300;131.700;119.1;0;0;88;FIX;0.04;2415;345602.125;345602.100;0.005;0.006;0.010\n");
File.WriteAllText(Path.Combine(imageTaskRoot, "posFile_NE.txt"),
    "ImgName;LocalE;LocalN;Heading\n" +
    "frame_001.jpg;500001.25;7000001.50;90.0\n" +
    "frame_002.jpg;500002.25;7000002.50;89.0\n");
try
{
    var imageTaskInspection = FieldImageTaskInspector.InspectFolder(imageTaskTemp);
    Require(imageTaskInspection.Files.Count == 2,
        "ImageTask inspector did not find both posFile sidecars.");
    var posFile = imageTaskInspection.Files.Single(f => !f.IsLocalCoordinateSidecar);
    Require(posFile.RecordCount == 3 && posFile.ImageReferences == 3 &&
            posFile.MatchedImageNames.Count == 2 && posFile.MissingImageNames.Count == 1 &&
            posFile.RowsWithLatitudeLongitude == 3 && posFile.RowsWithAltitude == 3 &&
            posFile.RowsWithOrientation == 3,
        "ImageTask inspector did not parse posFile metadata or match exact image filenames.");
    Require(posFile.TimeReferenceSamples.Count == 3 &&
            posFile.TimeReferenceSamples[0].GpsWeek == "2415" &&
            posFile.TimeReferenceSamples[0].ImageGpsTime == "345600.125" &&
            posFile.TimeReferenceSamples[0].ImuGpsTime == "345600.100" &&
            posFile.TimeReferenceSamples[0].AltitudeStd == "0.010",
        "ImageTask inspector did not preserve raw GPS/IMU timing and standard-deviation fields from posFile.");

    var posFileNe = imageTaskInspection.Files.Single(f => f.IsLocalCoordinateSidecar);
    Require(posFileNe.RecordCount == 2 &&
            posFileNe.SourceColumns.Contains("LocalE") &&
            posFileNe.SourceColumns.Contains("LocalN") &&
            posFileNe.SourceColumns.Contains("Heading"),
        "ImageTask inspector did not preserve posFile_NE local coordinate and orientation columns.");
}
finally
{
    if (Directory.Exists(imageTaskTemp))
        Directory.Delete(imageTaskTemp, recursive: true);
}
Console.WriteLine("PASS: ImageTask inspector parses posFile/posFile_NE sidecars and reports exact image links without assigning a CRS.");


// Video metadata reconnaissance must inventory unsupported/corrupt video containers without
// modifying them or attempting frame extraction.
string videoInspectTemp = Path.Combine(Path.GetTempPath(), "ExpertNormCAD_VideoInspectTest_" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(videoInspectTemp);
string invalidVideoPath = Path.Combine(videoInspectTemp, "field_capture.mp4");
File.WriteAllText(invalidVideoPath, "not a real video stream");
try
{
    var videoInspection = FieldVideoMetadataInspector.InspectFolder(videoInspectTemp);
    Require(videoInspection.Videos.Count == 1 &&
            videoInspection.Videos[0].RelativePath == "field_capture.mp4" &&
            !string.IsNullOrWhiteSpace(videoInspection.Videos[0].Error),
        "Video metadata inspector did not safely report an unsupported or invalid video container.");
    Require(File.ReadAllText(invalidVideoPath) == "not a real video stream",
        "Video metadata inspection modified its source file.");
}
finally
{
    if (Directory.Exists(videoInspectTemp))
        Directory.Delete(videoInspectTemp, recursive: true);
}
Console.WriteLine("PASS: video metadata inspection inventories invalid containers without modifying files or extracting frames.");


// Structural inspection of LandStar ASCII/CSV exports keeps unknown columns and raw sample values.
string tableInspectTemp = Path.Combine(Path.GetTempPath(), "ExpertNormCAD_TableInspectTest_" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tableInspectTemp);
File.WriteAllText(Path.Combine(tableInspectTemp, "LandStar_Points.csv"),
    "PointName;Code;Easting;Northing;Height;Quality\n" +
    "P-001;\"EDGE;CURB\";500001.25;7000001.50;12.75;FIX\n" +
    "P-002;WALL;500002.25;7000002.50;13.75;FIX\n" +
    "P-003;SPOT\n");
File.WriteAllText(Path.Combine(tableInspectTemp, "SurveyAttributes.dat"),
    "Point\tAttribute\tValue\nP-001\tSurface\tAsphalt\n");
File.WriteAllText(Path.Combine(tableInspectTemp, "SurveyRaw.rw5"), rw5Fixture);
File.WriteAllText(Path.Combine(tableInspectTemp, "posFile.txt"),
    "ImgName;Latitude;Longitude\nframe.jpg;43.1;131.9\n");
try
{
    var tableInspection = FieldTabularExportInspector.InspectFolder(tableInspectTemp);
    Require(tableInspection.Files.Count == 3,
        "Tabular export inspector did not distinguish ordinary field tables from the dedicated posFile sidecar.");
    var pointExport = tableInspection.Files.Single(f => f.RelativePath == "LandStar_Points.csv");
    Require(pointExport.Columns.Contains("Easting") && pointExport.Columns.Contains("Quality") &&
            pointExport.RowCount == 3 && pointExport.ShortRows == 1 &&
            pointExport.SampleRows[0].Values[1] == "EDGE;CURB",
        "Tabular export inspector did not preserve LandStar columns, quoted values and incomplete rows.");
    var rawSurveyExport = tableInspection.Files.Single(f => f.RelativePath == "SurveyRaw.rw5");
    Require(rawSurveyExport.FormatKind == "Carlson RW5 raw survey" &&
            rawSurveyExport.RowCount == 13 && rawSurveyExport.RecognizedRecordCount == 12 &&
            rawSurveyExport.UnknownRecordCount == 1 &&
            rawSurveyExport.RecordTypes.Contains("SS=1") &&
            rawSurveyExport.Note.Contains("CRS", StringComparison.Ordinal),
        "Tabular export inspector did not classify and summarize RW5 raw survey records.");
    var attributeExport = tableInspection.Files.Single(f => f.RelativePath == "SurveyAttributes.dat");
    Require(attributeExport.Delimiter == '\t' && attributeExport.Columns.Contains("Attribute") &&
            attributeExport.RowCount == 1,
        "Tabular export inspector did not read tab-separated DAT field exports.");
}
finally
{
    if (Directory.Exists(tableInspectTemp))
        Directory.Delete(tableInspectTemp, recursive: true);
}
Console.WriteLine("PASS: tabular export inspector preserves LandStar CSV/DAT headers and raw values without guessing column semantics.");


// Video frame extraction validates the sampling plan before opening or modifying the source.
string invalidFrameTemp = Path.Combine(Path.GetTempPath(), "ExpertNormCAD_InvalidFrameTest_" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(invalidFrameTemp);
string invalidFrameVideo = Path.Combine(invalidFrameTemp, "source.mp4");
File.WriteAllText(invalidFrameVideo, "dummy");
try
{
    bool invalidFrameIntervalRejected = false;
    try
    {
        FieldVideoFrameExtractionEngine.ExtractFrames(invalidFrameVideo,
            Path.Combine(invalidFrameTemp, "frames"), 0, 10);
    }
    catch (ArgumentOutOfRangeException) { invalidFrameIntervalRejected = true; }
    Require(invalidFrameIntervalRejected,
        "Video frame extraction accepted a zero-second sampling interval.");
}
finally
{
    if (Directory.Exists(invalidFrameTemp))
        Directory.Delete(invalidFrameTemp, recursive: true);
}
Console.WriteLine("PASS: video frame extraction rejects invalid sampling intervals before touching source media.");


// Exercise real frame extraction when the CI OpenCV build has a working MJPEG encoder/decoder.
// The test is skipped only when that optional codec is unavailable.
string syntheticFrameTemp = Path.Combine(Path.GetTempPath(), "ExpertNormCAD_FrameExtractTest_" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(syntheticFrameTemp);
string syntheticVideo = Path.Combine(syntheticFrameTemp, "synthetic.avi");
try
{
    bool writerOpened = false;
    try
    {
        using var writer = new VideoWriter(syntheticVideo, FourCC.MJPG, 10.0, new Size(64, 48));
        writerOpened = writer.IsOpened();
        if (writerOpened)
        {
            using var syntheticFrame = new Mat(48, 64, MatType.CV_8UC3, Scalar.All(96));
            for (int frameIndex = 0; frameIndex < 30; frameIndex++)
                writer.Write(syntheticFrame);
        }
    }
    catch (OpenCvSharpException) { writerOpened = false; }

    bool decoderOpened = false;
    if (writerOpened && File.Exists(syntheticVideo))
    {
        using var capture = new VideoCapture(syntheticVideo, VideoCaptureAPIs.ANY);
        decoderOpened = capture.IsOpened();
    }

    if (decoderOpened)
    {
        string extractedFrames = Path.Combine(syntheticFrameTemp, "frames");
        var extraction = FieldVideoFrameExtractionEngine.ExtractFrames(
            syntheticVideo, extractedFrames, 1.0, 10);
        Require(string.IsNullOrWhiteSpace(extraction.Error) && extraction.Frames.Count >= 2 &&
                extraction.Frames.Count <= 10,
            "Video frame extraction did not produce the expected sampled frame set.");
        Require(extraction.Frames.All(frame =>
                File.Exists(Path.Combine(extractedFrames, frame.FileName)) &&
                frame.Sha256.Length == 64 && frame.Width == 64 && frame.Height == 48),
            "Video frame extraction produced missing, unhashed or incorrectly sized frame files.");
        Require(extraction.Frames.Zip(extraction.Frames.Skip(1),
                (left, right) => right.FrameIndex > left.FrameIndex &&
                                 right.VideoOffsetMilliseconds > left.VideoOffsetMilliseconds).All(x => x),
            "Video frame extraction did not preserve monotonic frame indexes and video offsets.");
        Console.WriteLine("PASS: synthetic MJPEG video frames were sampled, written separately and SHA-256 recorded.");
    }
    else
    {
        Console.WriteLine("SKIP: synthetic MJPEG frame extraction because the optional CI video codec is unavailable.");
    }
}
finally
{
    if (Directory.Exists(syntheticFrameTemp))
        Directory.Delete(syntheticFrameTemp, recursive: true);
}

// Regression: attaching a derived spatial product is explicit, provenance-aware and idempotent.
var attachmentProject = new UnifiedProjectModel();
var attachmentSource = new SpatialSourceRecord
{
    Id = "capture-russky3-task10",
    SourceKind = "LandStarImageTask",
    DisplayName = "Русский 3 — Задача10",
    OriginalPath = "C:\\capture\\Русский 3\\ImageTask\\Задача10"
};
attachmentProject.SpatialScene.Sources.Add(attachmentSource);
string attachmentTemp = Path.Combine(Path.GetTempPath(), "enc-spatial-product-" + Guid.NewGuid().ToString("N") + ".ply");
try
{
    File.WriteAllText(attachmentTemp, "ply\nformat ascii 1.0\nelement vertex 1\nend_header\n0 0 0\n");
    var firstAttachment = SpatialGeometryProductAttachmentEngine.Attach(
        attachmentProject, attachmentTemp, "Русский 3 — облако точек", "PointCloud",
        new[] { attachmentSource.Id }, "МСК-25, зона 1", "", notes: "synthetic regression");
    Require(firstAttachment.Added, "First spatial product attachment was not added.");
    Require(firstAttachment.Product.DisplayName == "Русский 3 — облако точек",
        "Spatial product display name did not preserve the LandStar project name.");
    Require(firstAttachment.Product.SourceIds.SequenceEqual(new[] { attachmentSource.Id }),
        "Spatial product did not preserve source provenance.");
    Require(!firstAttachment.Product.IsIncluded && firstAttachment.Product.GeometryStatus == "Preview",
        "Newly attached product must remain disabled and unverified until explicitly reviewed.");
    Require(firstAttachment.Product.Notes.Contains("SHA256=", StringComparison.Ordinal),
        "Attached product does not retain a content hash.");

    var repeatedAttachment = SpatialGeometryProductAttachmentEngine.Attach(
        attachmentProject, attachmentTemp, "Русский 3 — облако точек", "PointCloud",
        new[] { attachmentSource.Id }, "МСК-25, зона 1");
    Require(!repeatedAttachment.Added && repeatedAttachment.Product.Id == firstAttachment.Product.Id,
        "Reattaching the same file/hash created a duplicate product.");

    bool rejectedMissingSource = false;
    try
    {
        SpatialGeometryProductAttachmentEngine.Attach(
            attachmentProject, attachmentTemp, "Invalid source product", "PointCloud",
            new[] { "missing-source-id" });
    }
    catch (InvalidOperationException) { rejectedMissingSource = true; }
    Require(rejectedMissingSource, "Attachment accepted an unknown provenance source ID.");

    bool rejectedMissingFile = false;
    try
    {
        SpatialGeometryProductAttachmentEngine.Attach(
            attachmentProject, attachmentTemp + ".missing", "Missing product", "PointCloud");
    }
    catch (FileNotFoundException) { rejectedMissingFile = true; }
    Require(rejectedMissingFile, "Attachment accepted a product file that does not exist.");
}
finally
{
    if (File.Exists(attachmentTemp)) File.Delete(attachmentTemp);
}

// Regression: ModelCapture intake preserves per-ImageTask grouping and raw sidecar previews.
string modelCaptureRoot = Path.Combine(Path.GetTempPath(), "enc-modelcapture-" + Guid.NewGuid().ToString("N"));
try
{
    string task10 = Path.Combine(modelCaptureRoot, "LandStar", "ImageTask", "Задача10");
    string task11 = Path.Combine(modelCaptureRoot, "LandStar", "ImageTask", "Задача11");
    Directory.CreateDirectory(task10);
    Directory.CreateDirectory(task11);
    File.WriteAllBytes(Path.Combine(task10, "frame001.jpg"), new byte[] { 1, 2, 3 });
    File.WriteAllBytes(Path.Combine(task10, "frame002.jpg"), new byte[] { 4, 5, 6 });
    File.WriteAllBytes(Path.Combine(task11, "frame001.jpg"), new byte[] { 7, 8, 9 });
    File.WriteAllText(Path.Combine(task10, "camera.txt"),
        "SN 4111344\nwidth 1600\nheight 1200\nfx 1565.1\nfy 1565.1\npx 777.3\npy 603.0\nk1 -0.0472270\n");
    File.WriteAllText(Path.Combine(task10, "task_info.txt"),
        "{\"mBaseId\":14625,\"mCorsShiftId\":2,\"mFid\":\"fid-task10\",\"mTaskWorkMode\":\"MODELLING\",\"mVrtkComputeWay\":\"LOCAL_COMPUTE\"}");
    File.WriteAllText(Path.Combine(task10, "precisionCoefficient.txt"), "1.352,0.018,0.024");
    File.WriteAllText(Path.Combine(task10, "posFile.txt"), "##ImgName,Lat,Lon,Alt,Roll,Pitch,Yaw\nframe001.jpg,43,131,12,0,0,90\n");
    File.WriteAllText(Path.Combine(task11, "posFile_NE.txt"), "ImgName,E,N\nframe001.jpg,100,200\n");

    var intake = LandStarModelCaptureIntakeEngine.Inspect(modelCaptureRoot);
    Require(intake.Tasks.Count == 2, "ModelCapture intake did not preserve separate ImageTask directories.");
    Require(intake.Tasks.Sum(x => x.ImageCount) == 3, "ModelCapture intake did not count all task images.");
    Require(intake.Tasks.Any(x => x.TaskName == "Задача10" && x.Sidecars.Any(y => y.FileName == "camera.txt")),
        "ModelCapture intake did not discover camera.txt.");
    Require(intake.Tasks.Any(x => x.TaskName == "Задача10" && x.Sidecars.Any(y => y.FileName == "precisionCoefficient.txt")),
        "ModelCapture intake did not discover precisionCoefficient.txt.");
    Require(intake.Tasks.Any(x => x.TaskName == "Задача11" && x.Sidecars.Any(y => y.FileName == "posFile_NE.txt")),
        "ModelCapture intake did not discover posFile_NE.txt.");
    var typedTask10 = intake.Tasks.First(x => x.TaskName == "Задача10");
    Require(typedTask10.BaseId == "14625" && typedTask10.CoordinateShiftId == "2" &&
            typedTask10.TaskFid == "fid-task10" && typedTask10.WorkMode == "MODELLING" &&
            typedTask10.ComputeWay == "LOCAL_COMPUTE",
        "ModelCapture intake did not preserve per-task BaseId/coordinate shift identity.");
    Require(typedTask10.CameraSerialNumber == "4111344" && typedTask10.CameraWidth == 1600 &&
            typedTask10.CameraHeight == 1200 && typedTask10.CameraFx == 1565.1 &&
            typedTask10.CameraCx == 777.3 && typedTask10.CameraK1 == -0.0472270,
        "ModelCapture intake did not parse the camera calibration sidecar.");
    Require(typedTask10.GeographicPoseRows == 1 && typedTask10.GeographicPoseImageMatches == 1 &&
            typedTask10.GeographicPoseImagesMissing == 0 &&
            typedTask10.PrecisionCoefficientRaw == "1.352,0.018,0.024",
        "ModelCapture intake did not type the task pose count, task-scoped image match or raw precision coefficient.");
    Require(typedTask10.Sidecars.First(x => x.FileName == "camera.txt").Preview.Contains("SN 4111344", StringComparison.Ordinal),
        "ModelCapture intake did not preserve the raw camera.txt preview.");
}
finally
{
    if (Directory.Exists(modelCaptureRoot)) Directory.Delete(modelCaptureRoot, true);
}

