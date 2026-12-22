# DSM / DTM workspace — first integration stage

This window is an additive workflow over the existing terrain/TIN module.

## Inputs
- Visible vertices from the active CAD project with finite, non-zero Z values. These are copied into a temporary observation list; the source entities and DXF/DWG files are not changed.
- XYZ / CSV / TXT observations with X, Y, Z and an optional class column. A semicolon-delimited CSV is recommended when decimal commas are used.
- ESRI ASCII Grid (.asc) can be loaded as a separate external reference surface.

## Classification
- `Ground`: participates in DTM.
- `AboveGround`: building, vegetation, or other above-ground observation; participates in DSM.
- `Unknown`: remains unclassified and is never used in DTM. It is included in the initial DSM input and is visibly counted so it can be reviewed.

## Outputs
- DSM and DTM as ESRI ASCII Grid.
- Suspected outliers as a separate CSV. Original observations remain in the workspace and in the source project.

## Important boundaries
- The external ASCII grid is loaded for reference only. It is not fused with the project observations until the horizontal CRS and vertical datum are verified.
- Satellite imagery is a visual underlay, not a source of elevation values.
- GeoTIFF/COG reading, coordinate reprojection, online elevation-provider integration, and runtime validation are not included in this stage.
- The workspace does not replace or rewrite the existing TIN/contour workflow.
