# HCE600 SOR / PMF / DTM workflow

## Purpose and safety

This workflow creates a separate provisional bare-earth DTM candidate from a georeferenced OpenMVS PLY. It does not modify source PLY, field point tables, task databases, block products or the unified scene. Existing output files are not overwritten.

The operator must confirm that the point table and PLY use the same horizontal CRS, metric E/N units and vertical datum. No reprojection, datum shift, axis swap or second pole-height correction is applied. If compatibility is unknown, do not run the workflow.

## Processing stages

1. **SOR** — stream all PLY vertices through the shared list-aware PLY reader, aggregate them into configurable 3D voxels, calculate local K-neighbour mean distances and reject voxel representatives above global mean + sigma multiplier in a bounded 3×3×3 voxel neighbourhood (maximum 2 million voxel cells). This is a voxel-centroid statistical outlier approximation, not point-level KNN SOR; parameters and counts are recorded.
2. **Ground anchors** — append only explicit Ground points that pass HRMS < 8 cm and VRMS < 10 cm to the temporary processing cloud. Their source E/N/H is unchanged.
3. **PMF** — use the existing progressive morphological opening candidate and distance-limited surface estimate. This remains a classification candidate; roofs, vegetation, steep slopes and occlusions require review.
4. **Exclusion polygons** — enter one or more named polygons as E;N coordinate pairs in metres. Separate polygons with a blank line; lines beginning with # name the next polygon. Cell centres inside any polygon become NoData. Check points in exclusion polygons are not scored.
5. **Independent validation** — interpolate the final DTM at Check point E/N and calculate signed bias and VRMS. Check points are never used in SOR, PMF, ground anchoring, interpolation or raster fitting.

## Acceptance

Default acceptance requires at least five independent Check points with valid bilinear samples and strict VRMS < 0.10 m. The report uses VRMS = sqrt(mean((DTM_H - Check_H)^2)); signed mean residual is reported separately. A per-PointID table records measured H, interpolated DTM H, signed residual, reported HRMS/VRMS, and whether the point was used, excluded by a polygon or outside DTM coverage. Fewer points, excluded zones and NoData coverage cannot produce a PASS. A PASS does not replace visual review and does not prove that the classification is physically correct.

## Outputs

- User-selected final HCE600_DTM.asc (ESRI ASCII Grid).
- Separate *_GROUND_CANDIDATE.asc and *_GROUND_SURFACE_ESTIMATE.asc intermediates.
- HCE600_DTM.asc.json and HCE600_DTM.asc.qa.json with source PLY hash, SOR/PMF settings, polygon coordinates, counts and independent VRMS/bias.
- HCE600_DTM.asc.raster-structural.qa.json with the complete independent structural raster audit; it is kept separate from the independent vertical-accuracy report.

The first release is intentionally conservative and uses an editable coordinate-text polygon editor. A graphical polygon digitizer and richer classification review can be added later without changing the source-data safety contract.
