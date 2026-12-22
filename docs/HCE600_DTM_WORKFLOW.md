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


## HCE600 raster orthophoto export (22.12.2026)

- The HCE600 / PrinCe i30VR field-processing window exposes **«Построить ортофотоплан (TIFF + TFW)…»** with a hover ToolTip and a parameter dialog. The dialog selects either a textured mesh PLY or a georeferenced RGB point-cloud PLY and accepts GSD in metres/pixel (default 0.02 m/pixel).
- Textured meshes use `Hce600OrthophotoEngine.BuildFromTexturedMeshPly`; the same engine also exports MapInfo TAB tie points. The new `BuildFromColoredPointCloudPly` path streams the PLY twice, keeps the maximum Z point per raster cell, and fills only isolated one-pixel gaps having at least five valid neighbours.
- Outputs are created in a separate `HCE600_Orthophoto_Exports` folder by default (or a user-selected folder): TIFF, TFW, TAB and JSON metadata. The TAB declares `CoordSys NonEarth Units "m"` and four corner pixel-centre tie points. TFW and TAB preserve source local E/N values without reprojection; no EPSG CRS or vertical datum is assigned.
- The raster size is bounded. If requested GSD would exceed the configured maximum dimension or 16 million pixels, the engine increases the actual pixel size and reports the resulting GSD. The source PLY remains read-only.
- This export is independent of `HCE600_Stitch_Current` and `HCE600_Stitch_Pooled`; the UI rejects output paths inside either work directory. No queue, block, manifest, Resume Guard, DSM or DTM files are changed.
- HCE600Regression covers both textured-mesh and RGB point-cloud TIFF/TFW/TAB generation, NonEarth metre declaration, pixel-centre coordinates, and conservative one-pixel gap filling.
- Product semantics: textured-mesh rasterization samples the topmost visible mesh face/texture; point-cloud rasterization selects the highest-Z RGB vertex per cell. Neither method is a certified bare-earth DTM, and vertical facades are not represented as a plan-view orthophoto.



## Pooled trajectory blocks and local coordinate precision (22.12.2026)

- Pooled intake retains ImageTask frame order. The planner no longer partitions on fixed Yaw sectors or fixed 60 m E/N cells: blocks grow sequentially along the capture path, including smooth turns and stair-step descent.
- A height-level split is allowed only for a plan-overlapping E/N position (default radius 2.5 m) whose H differs by more than 3 m. A bridge between adjacent levels is context-only; it does not own points and must never contribute duplicate DSM/DTM surface samples.
- Block target remains 450–500 total frames with 20–30% overlap. A final residue below 150 is merged into its predecessor only if the resulting block remains at or below 500 frames. Otherwise the planner preserves the separate tail rather than violating the hard cap.
- Georeferenced PLY XYZ is written as `double`/float64 in both the PLY header and binary payload. This is required for local МСК-25 coordinates around E≈400,000 / N≈4,700,000; float32 causes visible decimetre-scale bands. The 3D viewer performs centroid subtraction and rotation in double precision before creating float screen points.
- Source HCE600 PLY, DXF points and raster georeferencing remain in local МСК-25, Зона 1. TIFF/TFW/TAB copy E/N unchanged; no WGS-84, EPSG reprojection, axis swap or vertical datum conversion. MapInfo TAB declares `CoordSys NonEarth Units "m"` and records four pixel-centre tie points.
- Orthophoto output is isolated in `HCE600_Orthophoto_Exports`; `HCE600_Stitch_Current`, `HCE600_Stitch_Pooled`, their queue states, manifests and Resume Guard are not rewritten.



## Контрольная веха HCE600 и проверки CI (22.12.2026)

- В HCE600 regression fixture для pooled bridge исправлены тестовые высоты: 0,0 и 3,1 м. Это соответствует правилу разделения при перепаде более 3 м; прежняя пара 2,9/3,1 м не должна была создавать отдельный ярус. Исправление относится к корректности теста, не к изменению производственного алгоритма.
- CI #2812 (commit `3f766dc1e67d3eb6787499153cafb225815a2cf5`, run `51074450763`) завершился успешно: Windows build, raster preservation regression, HCE600 filter/georeference regression и Traffic identity/SQLite regression — success.
- В той же вехе фирменная иконка назначается глобальным стилем WPF `Window` в `App.xaml`; `CameralProcessingWindow` имеет явный `Icon`. Основное окно и ApplicationIcon уже используют `Assets/ExpertNormCAD.ico`. CI подтверждает сборку XAML, но не заменяет ручную визуальную проверку всех диалогов на целевой машине.
- Ортофотоплан остаётся отдельным read-only экспортом в локальной МСК-25, Зона 1; TIFF/TFW/TAB/JSON не изменяют исходный PLY, блоки, DSM/DTM или очереди. Он не должен интерпретироваться как bare-earth DTM.
- Постоянный GitHub Release с полным ZIP ещё не подтверждён: CI #2812 завершился без Package/Release шагов. Для публикации workflow переведён с prerelease на stable Release в коммите `6004d22bcfa40c1e527dd778ac8fa68315957caa`; CI #2813 / run `51075247115` на момент записи выполнялся. Проверить наличие реального ZIP asset и SHA-256 после завершения.
- Защищённые каталоги `HCE600_Stitch_Current` и `HCE600_Stitch_Pooled`, старый `queue-state.json` и рабочие данные большого объекта не использовать для тестов/публикации и не перезаписывать.


## Дополнение к вехе HCE600 / ортофотоплан (22.12.2026)

- Геопривязанный PLY для локальной МСК-25, Зона 1 сохраняет XYZ в float64; тесты проверяют чтение/запись точности. Это требование к формату геоданных, не основание преобразовывать координаты в WGS-84.
- Pooled planner работает по порядку кадров вдоль траектории, поддерживает целевой размер 450–500 кадров и перекрытие; bridge-блоки между ярусами являются только контекстом и не добавляют поверхность в DSM/DTM. Регрессионный fixture использует перепад 0,0 → 3,1 м для проверки порога более 3 м.
- DXF-пикеты HCE600 импортируются в локальном E/N/H-контексте проекта; высоту вехи повторно не вычитать: LandStar 8 уже учитывает её при записи локальных высот.
- Ортофотоплан экспортируется независимо от stitch queues: textured mesh или цветной point-cloud PLY → TIFF/TFW/TAB/JSON. Источник не модифицируется; локальные E/N копируются без CRS-перепроецирования, осевого обмена или вертикальной трансформации.
- CI #2812 подтвердил Windows build и HCE600 regression. CI #2813 отменён до регрессий/упаковки; не считать его проверкой. Полный stable package должен пройти следующий единый прогон с ZIP/SHA256 и постоянным Release.
- Фирменный ICO задан как ApplicationIcon, для WPF Window применяется общий стиль в App.xaml; CameralProcessingWindow также имеет явный Icon. CI проверяет сборку XAML, но не заявляет ручной визуальный осмотр каждого окна.
- Защита данных: `HCE600_Stitch_Current`, `HCE600_Stitch_Pooled`, старый `queue-state.json`, manifests, Resume Guard и работающий расчёт большого объекта остаются вне тестового/публикационного контура.


## Release verification — 23.12.2026

- CI #2817 / run `51076070094` на commit `4913cd4947eeb7bc5170be98b8b8f21c93105ee0` завершился успешно: Windows build, HCE600 filter/georeference regression и пакетирование ExpertNormCAD-only прошли.
- Постоянный Release: https://github.com/antonsokolovsmolensk-bit/ExpertNormCad/releases/tag/control-51076070094 (`draft=false`, `prerelease=false`). Полный `ExpertNormCAD-win-x64-1.10.15-build2817.zip` прикреплён (139,978,457 bytes), рядом опубликован `.sha256` sidecar.
- Иконка `Assets/ExpertNormCAD.ico` применяется через `ApplicationIcon` и общий WPF Window style в `App.xaml`; `CameralProcessingWindow` дополнительно задаёт явный `Icon`. Иконка MainWindow уже задана явно. CI подтверждает компиляцию, но не визуальную проверку всех окон на конечном рабочем месте.
- Сохранить исходные ограничения: верхний orthophoto — не bare-earth DTM; E/N/H в МСК-25 Зона 1 не перепроецируются; не вычитать повторно высоту вехи LandStar 8; старые stitch queues и `queue-state.json` не менять.
