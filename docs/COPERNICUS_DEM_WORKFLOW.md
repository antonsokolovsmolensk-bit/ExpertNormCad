# Copernicus DEM workflow (MSK-25 project)

## Current implementation boundary

The DSM/DTM workspace contains an OAuth-based Copernicus Data Space Process API downloader. Credentials are entered into the application; the client secret is not persisted by the downloader. The download is stored as a GeoTIFF with a JSON sidecar identifying the source, requested WGS84 bounds, resolution, and vertical datum (EGM2008 orthometric heights).

The workspace now has an **Auto area from project points** action. It derives a bounding rectangle from the finite XY coordinates currently loaded in the workspace, adds a 50 m margin in the project's metric coordinates, and converts all four corners to WGS84. The resulting WGS84 bbox is shown in editable fields before download. This is a point-extent workflow, not yet CAD closed-boundary polygon clipping or selected-entity picking.

## Coordinate handling

Use the project's MSK-25 parameters from `GeoAndRasterEngine.MskParams`. The dedicated `Msk25ToWgs84ForGeodesy` and `Wgs84ToMsk25ForGeodesy` transforms exclude satellite provider/tile display offsets. Existing display-oriented transform methods retain their prior behavior.

Do not apply satellite image shifts to elevation data. Keep the downloaded Copernicus DSM separate from field DTM and project DSM until vertical datum and control-point residuals have been checked.

## Current limitations — do not treat as complete 3D integration

The current downloader saves and validates the TIFF container signature and metadata. It does not yet decode GeoTIFF pixels into the project's `SurfaceRaster`, transform/regrid the elevation samples into MSK-25, persist a Copernicus surface layer in the project, or render it in the 3D scene. The 50 m margin is currently fixed. A later integration step must add a tested GeoTIFF reader (including compression, sample format, NoData and georeferencing), MSK-25 raster reprojection, layer controls, and QA reporting.

## Operator sequence

1. Open a project whose coordinate setup is configured for the correct MSK-25 zone and local calibration.
2. Open DSM / DTM and add the project's survey points.
3. Choose the point set relevant to the site (the current auto-area command uses all rows loaded in this workspace).
4. Click **Auto area from project points** and inspect the WGS84 bounds.
5. Register an OAuth client in Copernicus Data Space and enter its Client ID and Secret only in the application.
6. Select GLO-30 or GLO-90 and download the GeoTIFF.
7. Preserve the GeoTIFF and sidecar as source evidence; do not treat the download alone as a verified terrain surface.

The project must be checked against independent survey control before Copernicus heights are used for engineering decisions.
