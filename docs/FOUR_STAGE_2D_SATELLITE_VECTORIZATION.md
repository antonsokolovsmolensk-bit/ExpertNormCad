# Four-stage 2D satellite vectorization pipeline

This workflow is strictly 2D. It does not invoke CMM, point-cloud processing, TIN, DTM, or 3D model construction.

## Shared raster source and zoom policy

Stages 1, 2, and 4 read the same provider-specific local satellite tile cache through `BuildCachedSatelliteRasterForMskBox`, requesting the highest complete cached zoom from Z21 down to Z14. Z22/Z23 are not assumed to be available or more detailed: the Cameral tab has a read-only probe that compares sampled child tiles with their parent quadrants at Z20→21→22→23 before any higher zoom is enabled for production. The selected zoom is reported in the result. No stage performs a network download. If the required cached coverage is unavailable, the stage stops with a diagnostic instead of silently switching to an unrelated raster.

## Stage 1 — source segmentation and interference hints

- Segment the source raster in Lab colour space using K-means.
- Preserve the generated first-pass contours as `RASTER_RAW_CONTOUR`.
- Attach tentative spectral hints: `GREEN_LIKE`, `SHADOW_LIKE`, or `OTHER`.
- These labels are navigation aids, not final semantic classifications. The operator decides which contours are actual interference and marks them as reversible `RASTER_FIRST_PASS_EXCLUSION`.
- Original contours and source tiles remain intact.

## Stage 2 — surface and object contour extraction

- Read the same highest complete cached zoom.
- Build an exclusion mask from operator-confirmed first-pass interference polygons and first-pass contours tagged `GREEN_LIKE` (automatically excluded from the non-vegetation pass, but retained for stage 4).
- Excluded pixels are omitted from K-means training and are masked again before contour extraction (including after morphology).
- `SHADOW_LIKE` contours are not automatically deleted: dark asphalt, roofs and genuine shadows overlap spectrally, so they remain review candidates unless the operator explicitly excludes them.
- Results are stored separately as `RASTER_STAGE2_RAW_CONTOUR`; no first-pass entities are deleted.

## Stage 3 — operator-assisted 2D geometry

- Review the second-pass candidate queue.
- Edit vertices, trim line ends, and draw separate manual 2D contours for sections hidden by shadows, vehicles, or other obstructions.
- Manual geometry is stored as `RASTER_STAGE3_MANUAL_CONTOUR`.
- Explicit confirmation changes the status to an accepted stage-2 or stage-3 entity.
- These actions do not create project routes, engineering networks, or 3D geometry, and do not call CMM.

## Stage 4 — vegetation candidates from the preserved first pass

- Re-read the same highest complete cached zoom from the local cache.
- Overlay accepted stage-2 polygons and accepted manual stage-3 geometry.
- Subtract those accepted areas from the first-pass candidate masks before analysing remaining pixels.
- Apply an explainable green-channel heuristic to the residual pixels and create separate `RASTER_STAGE4_VEGETATION_CANDIDATE` contours.
- These are probable vegetation candidates only. The current heuristic is not a trained classifier and cannot reliably distinguish every tree canopy, lawn, crop, shadow, vehicle, soil, or water surface. Operator review and explicit confirmation are required.
- Confirmed vegetation is stored separately as `RASTER_STAGE4_VEGETATION_ACCEPTED`. The first-pass contours remain preserved.

## Raster quality and candidate-count interpretation

- The mosaic builder validates cached and newly downloaded tiles before use. It rejects undecodable/small tiles, tiles with an almost completely black outer edge, and nearly all-black placeholder tiles; dark pixels inside a normal image remain valid. A complete tile manifest alone does not prove that the projected mosaic has no seams. Transparent pixels are excluded from clustering, and tile placement uses all four projected corners with overlap.
- The assembled-raster summary reports the actual output pixel dimensions and approximate metre-per-pixel step in the project CRS. If Z21 is incomplete or contains rejected black-edge tiles, the fallback to a lower complete zoom is explicitly reported instead of silently appearing as Z21.
- Large mosaics are currently capped at 64 million output pixels and 16384 pixels per side for memory safety. The selected tile zoom can still be Z21 while the assembled image is downsampled; the UI reports this explicitly. A region of about 920 standard 256×256 tiles is approximately 60.3 million source pixels and should fit if the projected output dimensions also remain within the side limit. Regions beyond either limit still require chunked processing.
- Stage 1 and stage 2 classify full-resolution pixels using centres trained on a reduced sample; they no longer stretch a coarse 768-pixel label map over the entire image.
- Stage 1, stage 2, and stage 4 do not discard candidates by a fixed minimum area. Components below 0.25 m² are retained and counted separately in the stage summary. Small fragments may be noise, but they must be classified/reviewed rather than silently deleted.
- A reported candidate count is the number of connected colour fragments that passed the filter, not a count of real buildings, roads, or other finished objects.

## Data preservation and acceptance criteria

- Never overwrite or delete the original satellite tiles, first-pass contours, field survey points, or unrelated CAD entities.
- Each pass has separate material/block tags and can be inspected independently.
- Re-running a pass may replace only its own temporary candidates; accepted results are retained.
- Stage 4 must not label a pixel already covered by accepted stage-2/stage-3 geometry as vegetation.
- All stages remain 2D. CMM and 3D workflows are outside this pipeline.
- A successful CI build verifies compilation only. Real-world validation requires running all four stages on the same project boundary and inspecting the results against the source imagery and survey data.


## Zoom source-detail probe

- The Cameral tab can sample the project area at five locations and compare Z20→21, Z21→22, and Z22→23.
- It downloads only the small set of comparison tiles for the selected provider; it does not change the project or persistent tile cache.
- A higher zoom is considered likely to add native detail only when the child tile has both a material pixel difference and a measurable high-frequency sharpness gain over the matching parent quadrant enlarged to the same size.
- "Likely upscaled" or "inconclusive" is not a reason to raise the production zoom. Provider responses can vary by location; the probe is a diagnostic sample, not a guarantee for every tile in the region.
