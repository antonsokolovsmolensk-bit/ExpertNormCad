using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

var project = new UnifiedProjectModel();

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

Console.WriteLine("PASS: transient preview cleanup preserves accepted contours, user geometry, source DXF entities, Z values, and metadata.");
