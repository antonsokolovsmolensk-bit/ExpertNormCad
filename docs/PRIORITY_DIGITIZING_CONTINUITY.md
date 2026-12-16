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


## Topology-aware artifact and noise assessment

Continuity repair is not the only response to bad raster geometry. A separate second-stage quality engine must assess complete candidate figures and fragment groups before any candidate is promoted to the active working layer. It must recognize malformed artifacts such as vehicle/shadow contours, road-surface noise, and fragmented shapes with incoherent topology, while protecting legitimate small or complex survey features.

### Evidence groups

The classifier should produce explainable diagnostics from independent evidence groups:

- **Topology and connectivity:** open/closed state, connected-component count, endpoint count, graph node degree/branching, disconnected fragments, dangling chains, and whether fragments form a coherent network.
- **Geometric integrity:** self-intersections and near-intersections, duplicate/overlapping segments, tiny-segment ratio, extreme segment-length variation, abrupt direction changes, zigzags, spikes, loops, and polygon validity.
- **Shape and scale:** perimeter/area relationship, compactness, elongation, bounding-box proportions, and measurements normalized by actual pixel-to-ground resolution. Area or compactness alone must never reject a feature: curbs are long and narrow, and small sheds/pavilions are legitimate.
- **Image evidence:** local contrast and edge continuity, texture consistency, shadow likelihood, and whether the candidate is supported by a stable visible boundary. Keep this evidence separate from topology.
- **Spatial context:** relation to road corridors, curb candidates, parallel edges, building outlines, nearby stable features, and local candidate density.
- **Elevation evidence (optional):** DTM profile, slope, and residual checks only when horizontal CRS, vertical datum, alignment, and ground classification are verified. DSM returns from cars, vegetation, and roofs must not be treated as road-ground evidence.

The implementation must distinguish area contours from linear-feature graphs. A fragmented polygon candidate and a set of broken curb-line segments are not the same topology problem and must not be scored with an identical representation.

### Classification and reversibility

- LikelyValid / Keep: preserve as an active candidate.
- NeedsReview: uncertain, conflicting, or insufficient evidence.
- LikelyNoise / QuarantineAsLikelyArtifact: strong multi-evidence indication of artifact; exclude from downstream active geometry by default, but retain in a reversible quarantine/archive layer.
- Manual user rejection is a separate action and must never be confused with automatic classification.

The engine must report an explainable quality score and reason codes, for example: ManyDisconnectedFragments, HighTinySegmentRatio, SelfIntersections, UnstableDirection, NoSupportingImageEdge, ShadowLikely, RoadContextMismatch, or HeightConflict. The score is not a calibrated probability. Do not display a claim such as “95% probability” until it has been calibrated against labelled examples from the user's real imagery. A configurable high-confidence threshold may later be tuned from that validation set.

No candidate is destructively deleted. Raw raster contours, original DXF/CAD entities, field observations, and accepted geometry remain unchanged. Quarantine is a reversible status/overlay with an audit trail. Ambiguous cases remain reviewable. The continuity engine may attempt to reconstruct a fragmented curb only after the candidate has passed the appropriate quality checks; an obviously incoherent figure must not be “repaired” by blindly extending a line through it.

### Road / vehicle / shadow decision model

For the road scene, combine evidence rather than relying on colour alone:

1. Recognize coherent road structure from the main road boundary and the curved/oval intersection geometry, using continuity, tangent direction, curvature, and compatible neighbouring edge fragments.
2. Treat a vehicle plus its cast shadow as a possible compound artifact. Assess whether its contours form a coherent road feature; inspect fragmentation, branches, abrupt turns, shape inconsistency, image texture, and surrounding road context.
3. Where a straight curb is obscured by a vehicle-shadow overlap and image evidence is weak, consult verified DTM/ground profile for the road and curb transition. If no reliable DTM exists, lower confidence and request review rather than inventing a height-based decision.
4. Keep separate outcomes for “valid curb with a short gap”, “likely vehicle/shadow artifact”, “ambiguous edge”, and “real road junction/corner”.

### Deterministic acceptance tests

Add synthetic and fixture-based tests for:
- clean straight curb;
- curb interrupted by a short shadow but aligned fragments on both sides;
- coherent curved/oval road junction;
- vehicle plus cast shadow producing a chaotic multi-fragment contour;
- a noisy road patch with poor connectivity;
- a legitimate small closed shed/pavilion;
- a sharp real curb corner;
- self-intersecting false contour;
- disconnected multi-piece candidate;
- noisy but valid boundary that must remain reviewable.

Tests must assert both classification and preservation: raw inputs remain byte-/value-equivalent, quarantine can be reversed, and no legitimate small feature is rejected solely due to size or elongation.

### Delivery sequence

1. Audit current guide clearing and entity lifecycle to prove raw, accepted, and source geometry cannot be lost.
2. Implement an isolated topology/geometry diagnostics engine with no mutation of project entities.
3. Add deterministic tests and tune explainable scores against labelled examples.
4. Add image/shadow evidence, then optional verified DTM evidence.
5. Integrate quarantine/review overlays and user-controlled restore/accept/reject.
6. Connect curb continuity reconstruction as a separate downstream proposal stage.

This section is a specification only. It does not claim that topology classification, vehicle/shadow recognition, or DTM-assisted decisions are implemented in the application.


## Preservation audit finding — must resolve before classifier integration

A source review of the current branch found that ExtractRoofsInsideMskBox calls ClearGuides(project) before generating a new analysis. ClearGuides currently removes every CAD entity whose BlockName equals VISION_GUIDE_TEMP OR whose LayerName equals VISION_UNDERLAY_GUIDE. AcceptAllGuides changes the block tag to RASTER_ACCEPTED but does not move the entity off the guide layer. Consequently, a later extraction can remove previously accepted raster contours because they still belong to VISION_UNDERLAY_GUIDE.

This is a concrete preservation risk and must be fixed before adding topology classification or quarantine. The safe design is to separate transient, unaccepted preview candidates from accepted/reviewed/quarantined candidates using explicit lifecycle state and/or separate layers. Clearing a preview may remove only transient preview entities created by that preview operation; it must never delete accepted candidates, quarantined candidates, user-edited geometry, source DXF entities, or field observations. Add regression tests that accept candidates, run extraction again, and verify accepted candidates and their metadata remain unchanged. Also test restore from quarantine and repeated analysis.

Do not work around this by simply skipping ClearGuides globally: stale transient preview geometry still needs a controlled cleanup path. The cleanup predicate must identify only transient entities owned by the current preview lifecycle.


## End-to-end automation pipeline and final guided manual pass

The user workflow is a staged pipeline, not a collection of unrelated tools. Run the automatic stages in order, show a compact report after each stage, and open the manual queue only after the final automatic stage has completed.

### Ordered stages

1. **2D image/vector analysis**
   - Analyze the currently selected raster/orthophoto and existing raw candidate geometry.
   - Extract candidate lines and area contours using the existing workflow; add image-edge, shadow, and local continuity evidence without replacing the existing extractor.
   - Report counts: candidates examined, accepted/retained, likely artifacts quarantined, and unresolved candidates.
   - Preserve source raster and all raw geometry.

2. **Surface / elevation analysis (ЦММ)**
   - Run only when a compatible surface or usable ground observations are available.
   - Compare candidates with the available surface using the correct semantic source: DTM/ground for road and terrain, DSM only for above-ground context where appropriate.
   - Report how many candidates received valid elevation evidence, how many were supported/conflicted, and how many could not be checked because the surface, CRS, datum, alignment, or ground class is missing/uncertain.
   - If no reliable surface is available, mark this stage as skipped/not available; never fabricate a height decision or block the rest of the workflow.

3. **Topology and geometric-quality analysis**
   - Assess whole area figures and linear-feature graphs using their separate representations.
   - Combine topology, geometric integrity, scale-normalized shape, image evidence, spatial context, and optional verified elevation evidence.
   - Assign each candidate a reversible outcome: Keep, NeedsReview, or QuarantineAsLikelyArtifact. Quarantine is not deletion.
   - Report counts and the main reason codes. Preserve ambiguous cases for the manual queue.

4. **Final automatic summary and manual queue preparation**
   - Deduplicate overlapping review issues where they refer to the same underlying candidate, while retaining links to every source/evidence item.
   - Group issues by location and feature context; prioritize the most consequential/clearest cases first.
   - Present a summary such as: total candidates, kept, quarantined, accepted by automatic rules, and N manual decisions required. These are counts, not a claim that the software has solved every case.
   - The queue must contain only unresolved/ambiguous items, not every successfully processed contour.

### Guided manual review: one issue at a time

When the user starts the manual pass, open the first queued issue automatically and focus/zoom the drawing to its location. Do not make the user search the map or select the next issue manually.

Each issue view should show:
- the local raster crop and current CAD/vector overlay;
- the candidate geometry and neighbouring context;
- the feature hypothesis (for example curb, building outline, road edge, or unknown);
- a short plain-language reason why automation could not decide (for example shadow overlap, disconnected fragments, conflicting topology/image evidence, or unavailable DTM);
- any proposed continuation or cleanup as a preview, never silently applied;
- queue progress, e.g. “Issue 1 of 50”, plus Previous / Next navigation.

The user's primary interaction should be a fast drawing/correction action, followed by automatic advancement to the next issue. Provide explicit actions such as Accept suggestion, Draw/correct, Keep as-is, Quarantine, Reject manually, and Undo. A manual rejection is a user decision and must remain distinct from an automatic likely-noise classification.

### Drawing interaction and direction guidance

Do not make freehand pencil strokes the default precision tool. Use a CAD-aware assisted drawing mode selected from the candidate type:

- **Curb / road edge / other linear feature:** assisted polyline. The user places a start point and one or more direction/shape points; show live tangent/direction guidance and optional snapping to compatible endpoints, parallel edges, or a smooth continuation. Preserve real corners and intersections rather than forcing every segment straight.
- **Building / pavilion / other area feature:** closed polyline/polygon mode with endpoint snapping and optional orthogonal/angle constraints. Do not force rectangles or right angles unless the user enables that constraint.
- **Unclear feature type:** neutral polyline mode; do not apply feature-specific constraints until the user confirms the type.

The “direction vector” is an optional constraint/hint, not an instruction to extend a line blindly. It may be defined by two user clicks or inferred from the stable neighbouring segment. Display the proposed direction and allow the user to accept, adjust, or disable it. Offer simple line/arc or tangent continuation assistance where supported by the CAD geometry model; keep a freehand pencil as an optional fallback, not the main tool.

### Completion, audit, and preservation

- After each manual decision, save the decision and its provenance, then advance automatically to the next queued issue.
- Keep original raster evidence, raw contours, source DXF/CAD entities, field observations, accepted automatic geometry, and user-edited geometry separate and recoverable.
- Store whether a result came from automatic 2D analysis, surface analysis, topology analysis, or a manual edit, plus the user action and timestamp where the application supports it.
- Support Previous, Undo, revisit, and restore from quarantine. Re-running an automatic stage must not erase manual decisions or accepted geometry.
- When the queue is complete, show a final report: issues reviewed, accepted/corrected, kept unchanged, quarantined, manually rejected, and still unresolved. Unresolved items remain visible and exportable as review tasks.
- Only geometry explicitly accepted under the existing CAD-transfer workflow may proceed to downstream “Плей” / CAD transfer. Never silently send quarantined or unresolved candidates.

### Acceptance tests for the end-to-end workflow

- The stages execute in the defined order and each produces a report before the next stage begins.
- Missing or invalid DTM is reported as unavailable; 2D and topology processing still complete without invented elevation evidence.
- A batch with 50 unresolved issues opens issue 1 automatically, shows “1 of 50”, and advances to issue 2 after a completed decision.
- Previous/Next navigation does not lose edits; Undo reverses the most recent decision without changing source geometry.
- Linear curb issues open assisted polyline mode; area/building issues open closed polygon mode; unknown issues use neutral drawing mode.
- Direction guidance can be adjusted or disabled and does not flatten real corners or intersections.
- Completing or rerunning the queue preserves accepted geometry, manual edits, raw contours, source DXF entities, and field points.
- The final report reconciles the initial unresolved count with the per-item outcomes and lists any remaining unresolved items.
