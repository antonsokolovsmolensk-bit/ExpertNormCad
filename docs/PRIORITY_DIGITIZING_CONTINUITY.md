# Priority digitizing and contour continuity

## Goal

Add an optional, non-destructive priority pass for linear infrastructure features (first target: road curbs / pavement edges) so that a strong shadow or a short image-contrast interruption does not fragment a geometrically consistent feature.

The first practical profile is the user's successful road-curb workflow around satellite zoom level 20. The implementation must use the actual image-to-ground scale of the selected frame; zoom number alone is not a metric tolerance.

## Important current-pipeline finding

`UnderlayVisionGuideEngine.ExtractRoofsInsideMskBox` currently performs Lab/K-means colour segmentation, closes one-pixel mask gaps, and traces external contours of colour clusters. This is useful for area candidates, but it is not yet a dedicated curb/edge line tracer. Therefore, continuity repair must not be bolted onto arbitrary polygon vertices and must not silently join cluster boundaries.

The new path should extract candidate linear edges separately from area contours, retaining the current area workflow unchanged.

## Proposed processing stages

1. **Priority profile**
   - User-selectable feature priority: curb / road edge, pavement edge, building outline, other.
   - First preset: curb / road edge at the user's zoom-20 working scale.
   - Derive pixel-to-ground resolution from the current raster bounds and image dimensions.
   - Express gap, search corridor, and snap tolerances in metres, then convert to pixels for image processing.

2. **Candidate edge extraction**
   - Build an edge/line candidate layer from the current displayed raster (no hidden provider requests).
   - Combine local luminance contrast, colour/Lab contrast, edge orientation, and local line continuity.
   - Use road/pavement context only as supporting evidence; do not assume every dark boundary is a curb.
   - Keep area segmentation and its raw contours intact.

3. **Continuity matching**
   - Consider only open line endpoints with compatible feature class.
   - Estimate incoming/outgoing tangent directions from several nearby vertices, not a single noisy segment.
   - Score endpoint pairs using: gap length, tangent-angle difference, curvature compatibility, local width/parallel-edge consistency, image evidence inside the gap, and (when available) ground-surface height/slope consistency.
   - Prefer a smooth continuation through a short low-confidence/shadow interval over starting a new unrelated fragment.
   - Reject or send to review joins across intersections, sharp genuine corners, large gaps, incompatible directions, or conflicting feature classes.

4. **Shadow/artifact evidence**
   - Detect possible shadow regions from relative brightness, saturation, local contrast, and neighbourhood context.
   - A shadow is only a candidate artifact, not a guaranteed classification.
   - Do not delete the original dark edge or contour. Preserve it as raw evidence and record why a proposed bridge was made.

5. **Elevation consistency**
   - If a correctly aligned and classified ground surface exists, compare candidate curb geometry with local robust ground profile / slope / residuals.
   - Use DTM/ground observations for road-surface continuity; do not use DSM height spikes from cars, vegetation, or roofs as road-ground evidence.
   - If CRS, vertical datum, or ground classification is uncertain, disable elevation scoring and report that limitation.
   - Do not smooth away real kerbs, drains, manholes, channels, joints, or grade breaks.

6. **Decision and review**
   - Preserve raw candidate geometry unchanged.
   - Store proposed geometry separately with status: `AcceptedByRules`, `NeedsReview`, or `NotConnected`.
   - Record confidence and reason codes (e.g. `ShortGap`, `TangentMismatch`, `ShadowLikely`, `HeightConflict`, `IntersectionRisk`).
   - Show before/after overlay; provide accept, reject, and undo. Never auto-delete the source contour.
   - Only accepted geometry may proceed to the existing separate "Плей" / CAD transfer stage.

## Initial tunable parameters

Defaults must be calibrated against the user's actual zoom-20 road sample, not guessed from zoom level alone:

- maximum bridge gap (metres and derived pixels);
- maximum tangent-angle difference;
- maximum curvature change;
- endpoint search corridor;
- minimum continuity score;
- shadow-likelihood threshold;
- optional ground-height residual / slope limits;
- minimum evidence required on both sides of a gap.

The UI should explain each parameter in plain language and show the measured pixel-to-ground scale. Provide conservative defaults and a preview rather than applying repairs invisibly.

## Acceptance tests

- A curb line interrupted by a short cast shadow is proposed as one continuous line when both sides agree in direction and curvature.
- A shadow edge parallel to a curb is not automatically substituted for the curb.
- A real curb corner remains a corner and is not straightened.
- Two nearby but unrelated road markings/edges are not joined.
- A gap at an intersection is sent to review unless there is strong unambiguous continuation evidence.
- A car and its shadow do not become a single road-ground feature.
- No source CAD entity, field point, original raster, or raw contour is deleted or overwritten.
- Results are stable when the display zoom changes but the same ground resolution is maintained.

## Delivery sequence

1. Add an isolated linear-edge candidate extractor and geometry-only continuity scorer.
2. Add deterministic tests for straight continuation, curve continuation, corner preservation, false parallel joins, and long-gap rejection.
3. Add image/shadow evidence as a second scoring layer.
4. Add optional DTM consistency after CRS / vertical datum checks.
5. Integrate a guided preview and review UI; only then expose the priority profile to users.

This is a design/implementation specification, not a claim that the feature is already available in the application.
