# Persistent satellite source objects and indexed cache

## User workflow and goal

When a user adds a satellite layer to a project, it must become a persistent, named source object attached to that project. It is not a temporary display setting. The project must remember which source/style was added, its geographic coverage, zoom levels, alignment settings, cache/index location, and download state so the same imagery can be reused after closing and reopening the project.

Adding one source must not overwrite, merge with, or silently reuse another source's imagery.

## Source identity: provider and layer style are separate dimensions

A source identity must include at least:
- provider (for example Yandex, Google, ArcGIS, Bing);
- layer/style (for example satellite imagery, hybrid imagery, street/map labels);
- language/label configuration where it changes returned pixels;
- tile matrix / scheme and tile format/version where relevant.

Examples that must remain distinct:
- Yandex / Satellite;
- Yandex / Hybrid;
- Yandex / Map (if supported);
- Google / Satellite;
- Google / Hybrid.

The current enum values `YandexSatellite` and `YandexHybrid` are correctly distinct cache namespaces. Preserve this distinction in all future cache keys, source objects, manifests, and UI selection. Do not normalize a hybrid source to the satellite identity for storage, even if the imagery and labels are fetched from separate endpoints and composited for display.

## Project source object

Each project-level satellite source object should persist:
- stable source ID (GUID), display name, provider, style/layer, language and provider layer/version;
- project association and enabled/visible state;
- geographic coverage / requested region bounds;
- available zoom levels and tile matrix scheme;
- coordinate reference / georeferencing transform and provider-specific/manual alignment shifts;
- cache namespace and index/manifest references;
- per-region download state: total, available, failed/missing tiles, last checked/downloaded time;
- attribution and source terms/usage metadata where required;
- schema version for safe future migration.

The project object references a persistent cache namespace; it must not store a temporary bitmap or rely only on the current global `CurrentProvider` setting. Reopening a project restores its source objects and their selected visibility/settings.

## Persistent cache and index

Keep the existing provider/style-isolated on-disk tile layout as a compatibility baseline. Extend it with an explicit index/catalog:
- stable cache key: provider + style + language/configuration + tile matrix/version + zoom + X + Y;
- validate tile bytes before marking a tile available; record format, dimensions, byte size, checksum and retrieval time when available;
- index each region manifest and its source object ID, bounds, zoom, tile range, counts and missing tiles;
- write tiles, manifests and index updates atomically; interrupted downloads must be resumable;
- on project open, consult the index first and load valid local tiles without a network request;
- when a tile is absent or invalid, fetch only that tile, then update the index;
- keep a clear distinction between never requested, downloaded, unavailable from provider, failed temporarily, and locally corrupted;
- allow cache cleanup by source object, provider/style, zoom, or all satellite sources. Never clear project files, DXF/DWG, field points, orthophotos, or unrelated raster caches.

A cache can be shared on disk between projects only when the complete source identity and tile key match. Each project still keeps its own source-object record and coverage/visibility/alignment configuration. Removing a source object from a project must not silently delete shared cached tiles used by another project; offer a separate explicit cache cleanup action.

## Hybrid-layer handling

Hybrid is a distinct source object. If its pixels are composed from satellite imagery plus a separate label service, persist enough metadata to reproduce the exact composition:
- base imagery provider/style and label provider/style;
- composition order and opacity;
- label language and relevant service versions;
- per-component tile availability.

Do not permanently flatten or replace the separately cached base imagery with the hybrid result as the only copy. Retain the base and label components separately where feasible; a composed display tile may be cached as a derived, rebuildable artifact under the hybrid source namespace. If only a composed tile is retained in an initial implementation, mark it as derived and preserve the component provenance.

## User-facing workflow

When adding a source:
1. User chooses provider and exact layer/style (e.g. Yandex Satellite or Yandex Hybrid).
2. Program creates a source object in the active project and shows its name/style.
3. User selects or confirms the area and zoom levels.
4. Program downloads tiles, shows progress and counts, and builds/updates the index.
5. The source object remains in the project when saved and reopened; already cached tiles are reused.
6. The user can refresh missing tiles, change visibility, adjust alignment for this source only, or remove the source object without affecting other sources.

The UI must make clear whether imagery is already cached, partially cached, missing, or currently downloading. It must not claim complete coverage when the manifest contains failed/missing tiles.

## Preservation and regression requirements

- Switching from Yandex Satellite to Yandex Hybrid and back never mixes their cache entries.
- Switching providers/styles during an in-flight download cannot store a tile under the wrong source identity.
- Two projects using the same provider/style can reuse valid tile bytes but keep independent source-object settings and alignment.
- Deleting one project source object does not delete cache files still referenced by another source/project.
- Reopening a project restores its satellite source objects, selected style, coverage, zooms and per-source alignment.
- A partially downloaded region resumes only missing/invalid tiles.
- Cache cleanup scoped to one source does not remove other providers/styles, project data, field observations, DXF/DWG or unrelated bitmap caches.
- Hybrid base imagery, label layer and derived composition remain distinguishable and reproducible.
- Existing projects and current satellite display behavior remain compatible; migration is additive and non-destructive.

## Current implementation boundary

The current `SatelliteTileStore` already writes persistent tiles under provider-specific folders and region manifests; `YandexSatellite` and `YandexHybrid` already have separate provider enum values/namespaces. Hybrid display currently fetches satellite imagery and a separate ArcGIS label layer, then composites them before writing the tile under the hybrid provider namespace.

This is a useful foundation, but it is not yet the complete project-level source-object/catalog workflow described here. In particular, a durable per-project source object, an explicit indexed catalog with cross-project reference-safe cleanup, and independently retained hybrid components still require implementation and tests. This document is a specification, not a claim that those features are already complete.
