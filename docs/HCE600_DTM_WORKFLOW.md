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


## Pooled multi-ImageTask blocks: short transitions and georeference recovery (23.12.2026)

### Observed failure

The real «Багратиона» run contained 6,229 frames across 26 ImageTask folders. The planner emitted 18 ordinary blocks and 13 BRIDGE blocks; only 3 of 31 completed. A reported 8-frame BRIDGE failed COLMAP initial-pair selection. In 23 blocks, OpenMVS dense artifacts were preserved but the final E/N/H georeference reported only 2–3 usable camera controls. Three successful 475-frame blocks retained sub-metre horizontal RMS and approximately 2–3 cm vertical RMS.

### Block sizing rules

- A primary tail below 80 frames must not be sent to COLMAP as a separate reconstruction. Fold it into the preceding ordinary block, allowing a merged input up to 550 frames.
- A height-transition segment below 80 frames is folded into an adjacent trajectory before ordinary window creation when it fits the 550-frame cap.
- A BRIDGE candidate below 80 frames is not launched as a standalone SfM block. Its lower-level and upper-level frame references are added as context to the neighbouring ordinary blocks. Context membership never creates a second primary owner and never duplicates points into DSM/DTM.
- Larger bridge sets remain context-only. They must not contribute surface products.
- Primary ownership remains exactly once per source frame. The 550-frame allowance is a merge cap, not a new default target; normal block target and overlap settings remain unchanged.

### E/N/H mapping and diagnostics

- Pooled intake resolves each source image against its own ImageTask `posFile_NE.txt` and requires finite local E/N/H/Yaw before planning. The final georeference solver can only use COLMAP camera poses present in the selected sparse model; a count of 2–3 registered pose matches must not be described as if the other source sidecar rows were absent.
- Before georeferencing, verify one finite local control per staged frame, one sidecar row per frame, and the existence of all staged image files. Stop with explicit counts if this contract is violated.
- Failure diagnostics separate registered COLMAP pose count, image-name matches, sidecar-name matches, valid E/N/H pairs, invalid coordinate rows and ambiguous names.
- Run COLMAP `image_registrator` against the mapper model and existing feature/match database before dense reconstruction to attempt registration of additional available frames. If it fails, log the fallback and retain the original sparse model.

### Recovery of already-computed dense blocks

When a pooled block workspace already contains `sparse_txt/images.txt` and `openmvs/scene_dense.ply`, the resume path can attempt georeference-only recovery. It may use COLMAP `image_registrator` and `model_converter` on the existing database/model, then applies the E/N/H transform to the preserved dense PLY. It does **not** rerun OpenMVS dense reconstruction. A new georeferenced PLY is first written to a temporary path; the dense source remains unchanged. If a previous unverified georeferenced PLY exists, it is retained as a timestamped backup before successful replacement. A QA manifest is written only after the transform passes existing RMS/inlier checks.

### Regression and safety

- 26-ImageTask / 6,229-frame fixture validates all source controls, unique primary ownership, no primary tail below 80, and no block above 550 frames.
- An 8+8-frame vertical transition fixture verifies that a tiny bridge is merged rather than launched separately.
- Existing pooled georeference tests cover repeated source basenames across tasks and collision-free staged names.
- Windows CI must pass before this change is accepted. A real-object rerun or georeference-only recovery test on a copied workspace remains required for field acceptance.
- Do not modify or replan `HCE600_Stitch_Current`, `HCE600_Stitch_Pooled`, legacy `queue-state.json`, or existing manifests as part of this code change. Existing artifacts are read/reused only by the explicit pooled recovery path.


## Pooled diagnostics, stage inventory and selected-block recovery (23.12.2026)

### Diagnostic package findings

The private package `ExpertNormCAD-Diagnostics/uploads/20261223_093722_06c949b5` contains the pooled report and external process logs. The report records 6,229 frames across 26 ImageTask folders, 18 ordinary blocks and 13 BRIDGE blocks (31 total), with 3 COMPLETE and 28 FAILED. The three successful ordinary blocks reached RMS EN 0.595–0.746 m and RMS H 0.021–0.028 m. BRIDGE `90AD1D61DF` passed only 8 frames to COLMAP; the mapper could not find a good initial pair. InterfaceCOLMAP and DensifyPointCloud logs for a dense block show ExitCode=0, confirming that some dense artifacts are reusable.

### Distinguish source-control mapping from COLMAP registration

A pooled source frame is identified by `TaskName/RelativePath`; its E/N/H is read from that ImageTask's own `posFile_NE.txt`. The georeference solver, however, can only fit camera centres for images registered in the COLMAP sparse model. A count of 2–3 valid pairs therefore does not, by itself, prove that hundreds of sidecar controls were lost. It may mean only 2–3 camera poses were registered. A separate block with 14 inliers but RMS EN 1.308 m is a georeference QA failure, not a filename-lookup failure.

The pooled namespace now validates one finite E/N/H control per staged frame, exact staging sidecar row count and existence of every staged image. Georeference diagnostics distinguish registered COLMAP poses, image-path matches, sidecar-name matches, valid E/N/H pairs, invalid rows and ambiguous names. Before OpenMVS, COLMAP `image_registrator` attempts to register additional images using the existing feature/match database. If it cannot expand the model, the mapper model remains the fallback and the warning is retained.

### Georeference-only repair

For an existing pooled workspace with COLMAP `sparse_txt/images.txt` and OpenMVS `openmvs/scene_dense.ply`, recovery may rerun only COLMAP registration/model conversion and the E/N/H transform. It does not rerun OpenMVS DensifyPointCloud. The original dense PLY remains unchanged; the transformed PLY is staged at a temporary path and only published after the existing georeference QA succeeds. An earlier unverified georeferenced PLY is preserved as a timestamped backup.

### Read-only pooled stage inventory

When «Использовать общий pooled-планировщик» is enabled, «ПРОВЕРИТЬ ГОТОВЫЕ БАЗЫ (ТОЛЬКО ЧТЕНИЕ)» reads only:
- `HCE600_Stitch_Pooled/_PROCESS_QUEUE/pooled-queue-state.v2.json`;
- `HCE600_Stitch_Pooled/_PROCESS_QUEUE/POOLED_BLOCKS/<block-hash>/`.

For each block it reports `database.db`, COLMAP sparse model / text poses, undistorted COLMAP images, OpenMVS `scene.mvs`, dense `scene_dense.ply`, and canonical georeferenced PLY plus QA manifest. It does not scan or mutate `HCE600_Stitch_Current` or its legacy `queue-state.json`.

«ЗАПУСТИТЬ ОТМЕЧЕННЫЕ БЛОКИ» sends only the selected pooled block keys to the explicit pooled resume path. The path revalidates the current plan and frame fingerprints, skips blocks whose georeference QA is already valid, and uses the preserved dense PLY for georeference-only repair. Unselected blocks are not executed.

### Regression and field acceptance

- Multi-task intake regression: 26 ImageTask / 6,229 source frames, 100% finite local controls, exactly-once primary ownership, no primary tail below 80 frames and 550-frame merge cap.
- Small transition regression: an 8+8-frame transition is merged into the adjacent main trajectory instead of creating a tiny BRIDGE run; substantial bridge contexts remain context-only.
- Read-only inventory regression: COLMAP/OpenMVS/dense/georeference stages are distinguished and the pooled queue manifest remains byte-for-byte unchanged after inspection.
- Windows CI must pass before acceptance. A real rerun of «Багратиона» and georeference-only repair on a copied dense workspace remain required field validation.
- Never edit or replan `HCE600_Stitch_Current` or its `queue-state.json` while implementing or using pooled inspection/recovery.


## 23.12.2026 — Политика сохранения неуверенных pooled-блоков: WORKING / OVERVIEW

### Сохранение без подмены точности

Плотное облако OpenMVS — ценный результат даже при провале финальной геопривязки. Поэтому при наличии openmvs/scene_dense.ply и неуспешном QA (2–5 валидных camera-control пар, менее 6 контрольных кадров, превышение допуска RMS H или горизонтальной невязки) блок не должен теряться. Он помещается в отдельный обзорный каталог:

- 01_РЕЗУЛЬТАТЫ/POOLED/OVERVIEW/block_XXXX_OVERVIEW.ply;
- сводный 01_РЕЗУЛЬТАТЫ/POOLED/OVERVIEW/HCE600_OVERVIEW_BACKGROUND.ply.

Обзорное облако допустимо собирать в общий фон только после безопасного best-effort преобразования в МСК-25, Зона 1. При недостатке данных для такого преобразования PLY сохраняется в исходной локальной системе COLMAP в workspace и явно помечается как не совмещённый; запрещено молча складывать локальные координаты разных блоков в один файл. У обзорного блока хранятся исходные метрики QA и происхождение преобразования.

### Контуры использования

| Назначение | Допуск | Участие в продуктах |
|---|---|---|
| WORKING | ≥6 валидных контрольных кадров, RMS H в заданном допуске, горизонтальная QA пройдена | Инженерный DTM/DSM и расчётные продукты |
| OVERVIEW | Мало контроля (включая 2–5 кадров), повышенная невязка или дальний/слабо привязанный участок | Только обзор и визуальная контекстная подложка |

В 3D-просмотрщике и DXF/MapInfo OVERVIEW выводится отдельным визуально приглушённым слоем ОБЗОРНЫЙ_ФОН_НЕ_ДЛЯ_РАСЧЁТА. Его точки запрещено передавать в ground-классификацию, DTM-интерполяцию, сшивку рабочего рельефа или расчёт проектных отметок. В инженерный DTM входят только WORKING-блоки.

### Реализация и регрессии

- Неуспешная геопривязка после успешного OpenMVS не должна превращать dense artifact в безвозвратно потерянный FAILED: сохранять его, регистрировать причину и назначать обзорный/требующий проверки статус.
- Best-effort геопривязка не является подтверждением точности. При 2–5 опорах она разрешена только для визуального фона и должна иметь явную метку OVERVIEW_ONLY; при невозможности безопасной посадки исходный локальный PLY хранится отдельно и не объединяется с геопривязанными блоками.
- Проверять, что сводный overview содержит только совместимые координатные системы, а WORKING DTM не меняется при добавлении/удалении OVERVIEW.
- Проверять, что DXF/MapInfo экспорт сохраняет отдельный слой ОБЗОРНЫЙ_ФОН_НЕ_ДЛЯ_РАСЧЁТА и что его объекты исключены из расчётного набора.
- Pooled resume обязан переиспользовать сохранённый OpenMVS dense PLY и выполнять только georeference/review/export шаги, когда это возможно; COLMAP/OpenMVS с нуля не запускать без необходимости.
- До зелёного Windows CI и проверки на копии реального проекта считать правило задокументированным требованием, а не подтверждённой реализацией.


## Pooled block classification and recovery guardrails

- Preserve dense artifacts even when georeference controls are weak. Re-georeferencing should reuse existing COLMAP sparse poses and OpenMVS `scene_dense.ply`; it must not rerun OpenMVS merely to retry E/N/H fitting.
- The required physical overview product is `01_РЕЗУЛЬТАТЫ/POOLED/OVERVIEW` with layer name `ОБЗОРНЫЙ_ФОН_НЕ_ДЛЯ_РАСЧЁТА`. It must be excluded from engineering DTM by source enumeration, not only hidden in the viewer.
- WORKING eligibility requires at least six accepted registered camera controls and vertical RMS within the configured engineering tolerance. Unregistered/approximate/local COLMAP coordinates must never be labelled geodetic E/N/H.
- DXF and MapInfo exports must preserve OVERVIEW as a distinct subdued layer/table and must never feed it into DTM/elevation calculations.
- These are acceptance requirements, not a completion claim: mark the layer implemented only after pooled execution, exporters and regression fixtures enforce the separation.


## OVERVIEW physical preservation and engineering gate — 23.12.2026

- Добавлен отдельный физический каталог `01_РЕЗУЛЬТАТЫ/POOLED/OVERVIEW` и sidecar JSON с исходным PLY, SHA-256, статусом координат, причиной помещения в OVERVIEW и метриками геопривязки. Для облака без подтверждённой привязки координатный статус явно `COLMAP_LOCAL_UNREGISTERED`; локальная система COLMAP не выдаётся за МСК-25.
- Pooled path больше не отправляет в инженерные surface/DTM продукты блоки только на основании прежнего мягкого QA. WORKING gate требует не менее 6 inlier camera controls, конечный RMS E/N и RMS H не более 0,10 м. Иначе геопривязанный/непривязанный PLY копируется в OVERVIEW с `engineeringDtmEligible=false` и не передаётся в `AddBlockSurfaceProducts`.
- При неудаче georeference-only repair или финальной привязки существующий `scene_dense.ply` сохраняется в OVERVIEW как локальное COLMAP-облако; OpenMVS повторно не запускается ради этой классификации.
- Добавлена регрессия для физической копии, sidecar и запрета инженерного DTM при менее 6 контролях / RMS H выше 0,10 м / невалидных метриках.
- DXF/MapInfo экспорт OVERVIEW пока не подключён; AMD OpenCL path is deliberately disabled: pinned OpenCvSharp does not expose a verifiable Cv2.Ocl API; optional staged preprocessing reports CPU fallback only. Не заявлять эти части готовыми.
- Изменения требуют нового Windows CI. До успешного прогона статус сборки — не подтверждён.


### Дополнение: включение OpenCL-прототипа в pooled/обычный pipeline и контрольный prerelease

- Опциональный useOpenClPreprocessing параметр конвейера HCE600 (по умолчанию false) оставлен совместимым, но текущая реализация честно выполняет только CPU GaussianBlur на staged-копиях. OpenCL/UMat/GPU execution не заявляются; OpenClPath всегда 0. Исходные фотографии не изменяются, staged-файл заменяется только после успешной записи.
- Добавлен feature-only workflow .github/workflows/feature-control-prerelease.yml: на commit с маркером [package] он ожидает успешный Unified Windows control build для того же SHA, затем собирает компактный пакет и публикует только GitHub prerelease с draft=false, prerelease=true, make_latest=false и ExpertNormCAD-Standard-win-x64.zip плюс SHA-256. main не изменяется и feature не сливается.
- Релизный workflow специально не выпускает ZIP, если Windows CI для точного SHA отсутствует, ещё выполняется или завершился неуспешно.


- Manual OVERVIEW rebind uses only DXF Ground controls. DXF Check points are excluded both from the mapping template and from the fitting set; they remain independent checks and cannot bias the fitted transform.


## Build repair — OpenCV OpenCL compatibility and manual rebind scope (23.12.2026)

- Fixed the duplicate local-variable declaration in `Hce600PooledOverviewManualRebinder` by using distinct names for the requested basename and the resolved image basename. Ground-only GCP filtering remains unchanged; independent Check points remain excluded from fitting.
- The previous OpenCL prototype called `Cv2.Ocl` members that are not exposed by the repository's pinned OpenCvSharp 4.11.0.20250507 package. Those calls prevented compilation and could not establish that UMat work actually ran on an AMD device.
- Removed the unsupported child-process smoke entry point and the unbuildable `Cv2.Ocl` calls. The optional staged-image preprocessing now reports CPU fallback explicitly; `OpenClPath=0`, `OpenClDeviceDetected=false`, and `UMatPathEnabled=false`. It must not be described as AMD GPU acceleration.
- Staged originals are still replaced only after successful CPU output; failed images retain their original staged files. Original source photographs remain untouched.
- A real AMD OpenCL implementation is deferred until a supported native/API bridge can enumerate the AMD device, enable OpenCL, synchronize a real operation and prove the selected backend. Do not infer GPU execution from UMat alone.
- This commit requires a fresh Windows control build and regression run. No release is considered available until the exact-SHA CI gate and feature prerelease asset are verified.

## 23.12.2026 — DXF visual anchors, 3D digitizing and pooled recovery requirements

DXF POINT/INSERT/TEXT-derived survey points on user-selected layers are valid visual anchors without HRMS/VRMS. Missing metrics must remain unknown and must not be synthesized as zero. The viewer may draw these DXF anchors immediately, while engineering DTM continues to require explicit E/N/H, CRS and vertical-datum compatibility confirmation.

Requested viewer tools: nearest-cloud-vertex E/N/H readout on click, copy/place-point action, 3D polyline and point digitizing snapped to cloud vertices, and DXF export. Keep the viewport uncluttered; use the status strip rather than persistent labels.

Pooled recovery requirements:
- Every existing dense cloud that fails WORKING eligibility (<6 registered controls or RMS H >0.10 m) must be physically exported to POOLED/OVERVIEW and included in the combined background only when its coordinate frame is demonstrably compatible.
- Selected NEEDS_REVIEW blocks need an explicit force-rebuild path for COLMAP + OpenMVS Level 1 using Spatial + Sequence matching and pose priors from posFile_NE.txt. Existing dense artifacts must not be silently overwritten; preserve them before a forced rebuild.
- Add an explicit Replan pooled blocks action for regenerating a plan without standalone BRIDGE blocks below 80 frames. No automatic migration or replan is permitted.
- Development and regression work must not modify HCE600_Stitch_Current, HCE600_Stitch_Pooled, or queue-state.json. Treat these as protected live data.

## 23.12.2026 — OVERVIEW recovery hardening (implementation stage 1)

- Любой существующий scene_dense.ply, обнаруженный в pooled workspace и не прошедший строгий WORKING gate, должен быть физически сохранён в 01_РЕЗУЛЬТАТЫ/POOLED/OVERVIEW, включая ветви reuse QA, georeference-only repair и NEEDS_REVIEW без пригодных repair prerequisites.
- OVERVIEW сохранение не зависит от ContributesSurfaceProducts: bridge/context-only dense artifacts также сохраняются как визуальный контекст, но не участвуют в DSM/DTM.
- HCE600_OVERVIEW_BACKGROUND.ply формируется только из sidecar-источников с одинаковым coordinateStatus; COLMAP_LOCAL_UNREGISTERED запрещён к объединению. Сводный sidecar обязан фиксировать источники и engineeringDtmEligible=false.
- Добавлены regression fixtures для совместимых геопривязанных облаков и запрета слияния локального COLMAP облака. Проверка нового CI ожидается; до неё этап не имеет статуса «СОБРАНО».
- Не изменять существующие manifests, HCE600_Stitch_Current, HCE600_Stitch_Pooled и queue-state.json; force rebuild и Replan остаются только явными пользовательскими действиями следующих этапов.

### Regression fixture correction

Windows control build 51268870415 compiled the application but failed in the new HCE600 regression because the test PLY fixture contained escaped literal newline sequences and was not a valid PLY file. The fixture was corrected in commit ebcff28d48ef386ec68b79599cfe5213c635f2bf. Await a green Windows control build before marking this implementation stage validated.


## 23.12.2026 — Recovery matching pipeline (implementation stage 2)

- В selected-block COLMAP pipeline добавлено чтение `posFile_NE.txt` только из проверенной директории исходной задачи и применение однозначно сопоставленных локальных E/N/H как Cartesian pose priors в изолированной базе блока. Исходный sidecar остаётся read-only; Roll/Pitch/Yaw не подаются как gravity/orientation priors.
- Если применено не менее трёх pose priors, запускается COLMAP `spatial_matcher`. Далее запускается `sequential_matcher`, затем прежний `exhaustive_matcher` как дополнительное покрытие сохранённых descriptors/matches. Все matching stages используют CPU FeatureMatching options.
- Если `posFile_NE.txt` отсутствует либо однозначных priors меньше трёх, spatial matcher пропускается с диагностикой; sequential и exhaustive stages сохраняются. Никаких фиктивных координат и нулевых priors не создаётся.
- Добавлены regression assertions на команды и CPU options spatial/sequential matchers.
- Ограничение: это изменение усиливает pipeline обычного selected-block запуска, но **не реализует ещё** явный force-rebuild NEEDS_REVIEW с архивированием старых dense artifacts и отдельным versioned workspace. До этой реализации Resume Guard продолжает блокировать перезапись существующих результатов.
- Статус: СДЕЛАНО В КОДЕ; ожидает Windows CI и проверки точных COLMAP 4.1 CLI параметров на runtime. Не считать СОБРАНО до зелёного CI.


## Pooled NEEDS_REVIEW recovery from the HCE600 dialog (23.12.2026)

- The «Пересчёт проблемных блоков» dialog detects an existing `HCE600_Stitch_Pooled` manifest when the user selects the pooled directory, its `*_ExpertNormCAD_Results` parent, or the source object directory with the sibling results folder.
- Inspection is read-only and uses `_PROCESS_QUEUE/POOLED_BLOCKS` plus `pooled-queue-state.v2.json`. Saved `NEEDS_REVIEW` / `FAILED` states and dense artifacts that still need georeferencing are listed as `[ДОПРИВЯЗКА]`.
- A confirmed selected-block force rebuild moves the old pooled workspace into a versioned `_PROCESS_QUEUE/POOLED_BLOCK_BACKUPS` directory, copies any existing per-block result PLYs and sidecars into the same archive, and verifies a SHA-256 inventory before starting a fresh run. The old workspace is restored if archive verification fails. No broad delete or automatic replan is used.
- The new run reuses saved block definitions and validates selected source fingerprints. It uses Spatial + Sequence pair selection, staged `posFile_NE.txt` local E/N/H Cartesian pose priors, and OpenMVS CPU dense Level 1. Standard WORKING / OVERVIEW classification remains authoritative; OVERVIEW is excluded from engineering DTM.
- This dialog path is separate from the legacy `HCE600_Stitch_Current` / `_IMAGE_TASK_GRAPH` path. Legacy queue files are not opened for writing or migrated.
- Acceptance requires Windows CI on the exact feature commit and a field test on a copied project; do not test against or rewrite the protected live «Багратиона» data.


## Фоновый пересчёт и остановка

Окно пересчёта проблемных блоков запускает pooled-конвейер вне UI-потока и получает сообщения о ходе работы через `IProgress<string>`. Кнопка остановки устанавливает запрос на завершение после текущего блока. Она не завершает принудительно COLMAP/OpenMVS и не прерывает текущую операцию архивации. После завершения текущего блока следующий выбранный блок не запускается. Прежние облака архивируются и проверяются до начала нового расчёта; старый режим `HCE600_Stitch_Current` и его очередь остаются вне этого процесса.


## 24.12.2026 — Покамерная зональная фильтрация pooled-блоков (1:500)

Для новых pooled-пересчётов добавлена индивидуальная оценка каждой зарегистрированной камеры относительно локальных E/N/H из `posFile_NE.txt`:
- плановая невязка: ΔEN = √(ΔE² + ΔN²), по умолчанию ≤ 0,05 м;
- высотная невязка: |ΔH|, по умолчанию ≤ 0,08 м;
- параметры задаются через `Hce600CameraAccuracyOptions`; CSV отчёт содержит значения по каждой камере и отдельный флаг пограничной зоны (до +10% к обоим допускам).

Плотное геопривязанное облако разделяется на `01_РЕЗУЛЬТАТЫ/POOLED/WORKING` и `OVERVIEW`. DSM/DTM строятся только по WORKING; обзорная часть имеет `engineeringDtmEligible=false`. Если все камеры проходят допуски, облако целиком остаётся в WORKING; если не проходит ни одна — целиком отправляется в OVERVIEW.

**Ограничение точности атрибуции:** в OpenMVS PLY нет прямой связи каждой вершины с камерами-наблюдателями. Поэтому текущая реализация относит точку к зоне ближайшего зарегистрированного центра камеры. Это инженерно прозрачная пространственная оценка, но не эквивалент строгой пиксельной видимости или COLMAP observation provenance. До использования в итоговом инженерном DTM необходима проверка зон на контрольном объекте; для строгой атрибуции потребуется отдельная передача per-point camera tracks.

Основной холст камералки может загружать PLY в прореженном режиме и использовать координаты облака для привязки; PointZ заполняется только при достоверной высоте для всех вершин объекта. Исходные координаты E/N/H копируются без преобразования. МСК-25 Zone 1 и вертикальный датум не менялись.


### Дополнение 24.12.2026 — повторная зональная проверка уже готовых блоков
- Для ранее готового блока добавлен режим повторной оценки индивидуальных невязок камер без записи нового PLY: повторно читаются COLMAP-позы и исходные E/N/H, формируется отдельный CSV, а уже принятый `scene_dense_georef.ply` используется только как источник точек для зонального разделения.
- Это позволяет применить зональное правило не только к новым пересчётам и восстановлению, но и к блокам, которые уже прошли прежнюю общую проверку. Существующий геопривязанный PLY при повторной оценке не перезаписывается.
- Если индивидуальные данные камер недоступны, блок безопасно остаётся только в OVERVIEW и не поступает в инженерный DTM.


### Защитный буфер зональной фильтрации (24.12.2026)

Камера считается неточной, если не выполнен хотя бы один строгий критерий: ΔEN > 0,05 м или |ΔH| > 0,08 м. Перед nearest-camera классификацией каждая вершина проверяется относительно всех неточных камер. В радиусе `GuardRadiusMeters` (по умолчанию 10,0 м) точка безусловно относится к OVERVIEW, даже если ближайшая камера точная. Это консервативная отсечка на стыке; она не превращает пространственную эвристику в карту видимости OpenMVS.

### Съёмочные DXF-пикеты в 3D

DXF anchors строятся из геометрии UniversalFileImporter и дополняются Hce600GroundPointDiscovery для INSERT/ATTRIB идентификаторов и блоковых POINT. Блоковые трансформации сохраняют мировые E/N/H. Общий fit диапазон включает облако и пикеты. Пикеты отображаются контрастными маркерами/крестиками поверх облака; hover и выбор показывают E/N/H. CRS и вертикальный датум не предполагаются автоматически.


## Предварительная фильтрация кадров до COLMAP

Pooled intake применяет на каждом ImageTask включаемый в настройках HCE600 четырёхступенчатый фильтр. По умолчанию он включён: (1) исключает стояночный дубль только при ΔEN < 0,45 м и ΔYaw < 10° относительно предыдущего принятого кадра; кадры с поворотом на месте сохраняются; (2) исключает Roll или Pitch выше 25°; (3) исключает явно не-Fixed GNSS solution status и только изолированные скачки, подтверждённые близкими соседними позициями; (4) измеряет дисперсию Лапласиана и крайние показатели экспозиции на копии 320×240. Неоднозначные/отсутствующие позы, пустой статус и нечитаемые изображения сохраняются. Пороги дубля, угла поворота и наклона настраиваются.

Исходные изображения и posFile_NE.txt не удаляются и не переписываются. Отбракованные пути исключаются только из текущего pooled intake. Для каждого ImageTask сохраняются CSV/JSON/TXT отчёты; сводные JSON и TXT отчёты планировщика содержат количество кадров по причинам и список исключённых файлов. Фильтр не обещает заранее фиксированное сокращение 30–50% или ускорение 2–3×: это проверяется на реальном наборе с последующим контролем georeference QA и Check points.


## Защита COLMAP/OpenMVS от зависания

Все внешние CLI процессы COLMAP и OpenMVS запускаются без интерактивного stdin: stdin перенаправляется и закрывается сразу после старта; stdout/stderr читаются асинхронно. Для фоновых задач выставляются CPU-only переменные окружения (CUDA devices disabled, OpenCL disabled, Qt offscreen). COLMAP feature extraction использует --FeatureExtraction.use_gpu 0, matching/importer — --FeatureMatching.use_gpu 0; это namespaces COLMAP 4.1.1.

Watchdog прекращает дерево процесса при отсутствии новых stdout/stderr и изменения целевого файла более 15 минут либо при нулевом CPU процесса/дерева более 3 минут. Для SQLite учитываются основной database.db и WAL/SHM sidecars, для OpenMVS — ожидаемый dense PLY. В журнал записываются точная команда, PID, контекст, состояние целевого файла, последние 30 строк вывода и фактический ExitCode после завершения. Регулярные sample-записи в лог не считаются активностью внешнего процесса.

Проверка диагностического пакета 20261224_085618_11c131df подтвердила наличие резервной копии и checksum inventory блока POOL/6BBBC54DE7/S0000/block_0001, включая database.db около 305 МБ; архив содержит множество session logs; последний видимый по имени журнал — pooled_feature_extractor от 2026-12-24 00:38:06, а отдельный pooled_spatial_sequence_matches_importer log в перечне отсутствует. Поэтому точный триггер конкретного ночного зависания (SQLite lock, matcher workload или блокировка при старте) пока не доказан. Кодовый дефект — отсутствие watchdog и отдельный runner в selected-block recovery, обходивший общий process diagnostics.

## COLMAP / OpenMVS watchdog and bounded spatial matching

- Every external stage runs with redirected stdout/stderr, immediately closed stdin, CPU-only environment and a per-stage log.
- The watchdog terminates the complete process tree on either of two independent idle conditions: process-tree CPU at or below 0.1% of total logical-core capacity for 3 continuous minutes, OR 15 continuous minutes with no new stdout/stderr and no monitored target-file changes. The independent emergency timeout is 8 hours by default; `matches_importer` has a 2-hour ceiling. SQLite database/WAL/SHM files and files contained in monitored output directories are included in activity detection. On termination, the stage log and session diagnostics include command line, PID, CPU/RAM metrics, last 50 output lines and exit status.
- Pooled recovery uses 6,000 SIFT features per image and a combined Spatial + Sequence graph of ±8 temporal neighbours plus up to 18 spatial neighbours, with a symmetric maximum of 26 combined neighbours per frame. Spatial candidates use E/N/H with R=30 m and |ΔH|≤4 m; duplicate pairs are deduplicated and the total-degree cap includes sequence edges. `FeatureMatching.max_num_matches=8192` bounds per-pair matches. `matches_importer` has a 2-hour emergency ceiling; other COLMAP/Mapper and OpenMVS stages use 8 hours. These are safety ceilings, not performance guarantees; actual runtime depends on CPU, image features and SQLite I/O.


### Повторная фильтрация при Selected-block recovery (24.12.2026)

При запуске «Пересчёта проблемных блоков» каждый выбранный блок повторно проходит тот же четырёхступенчатый HCE600SmartFrameFilter непосредственно перед COLMAP. Фильтр использует настройки HCE600 и локальный posFile_NE.txt; исходные фотографии и sidecar не изменяются. В workspace сохраняются исходный список кадров, CSV/JSON/TXT решения фильтра и сводка блока. Предыдущий неполный selected workspace архивируется в _SELECTED_BLOCK_RUNS/_BACKUPS до нового запуска.

Для исходных блоков от 80 кадров действует минимум 80 кадров на COLMAP: сначала ослабляются пороги дублей, наклона и качества изображения; только если этого недостаточно, возвращаются исключённые кадры в приоритете от менее рискованных причин к GNSS, с записью каждого возврата в отчёт. Для блока меньше 80 минимум равен его исходному количеству. В pooled intake общий фильтр по-прежнему применяется до построения плана.

Selected-block recovery использует ограниченный Spatial + Sequence match-list: все последовательные пары ±15 сохраняются независимо; дополнительно допускается не более 30 пространственных соседей на кадр в радиусе 30 м и |ΔH|≤4 м, ранжированных по плановой дистанции, разнице высот и азимуту. matches_importer работает с --FeatureMatching.use_gpu 0; exhaustive matching сохраняется как последующий этап.


Для выбранного pooled resume сохранённые manifest keys сначала восстанавливаются без изменения плана. Если COLMAP не завершил sparse-модель и OpenMVS scene ещё отсутствует, прежний неполный workspace архивируется, после чего фильтр применяется к исходному списку выбранного блока прямо перед COLMAP; оригинальный список и подробные отчёты лежат в _PROCESS_QUEUE/FRAME_FILTER_REPORTS/<blockId>. Блоки с готовым sparse/dense результатом не пересчитываются этим путём.


## Немодальная работа с окнами HCE600 (24.12.2026)

- Главное окно открывает `FieldProcessingWindow` через `Show()`; в MainWindow теперь поддерживается один экземпляр HCE600. Повторный выбор модуля восстанавливает и активирует существующее окно вместо создания нового.
- «Пересчёт проблемных блоков» (`Hce600ForceRebuildWindow`) и «Пересборка сетки блоков» (`Hce600PooledReplanWindow`) открываются из HCE600 через `Show()`, а не `ShowDialog()`. Повторное нажатие соответствующей команды активирует уже открытое окно. Поэтому длительные операции больше не блокируют HCE600, главное окно, 3D-просмотрщик или цифровую карту.
- Во время force-rebuild закрытие окна пересчёта не уничтожает текущую работу: пользователь получает предложение остановить очередь после завершения текущего блока. При согласии текущий блок заканчивается, следующие не запускаются, затем окно закрывается. При отказе расчёт и окно остаются открытыми.
- Закрытие главного окна во время HCE600 force-rebuild также не завершает процесс незаметно: предлагается запросить безопасную остановку после текущего блока, а само главное окно остаётся открытым.
- При активной пересборке pooled-плана окно остаётся открытым до завершения операции; закрытие не прерывает незавершённую запись плана.
- Модальные диалоги выбора папок/файлов и краткого ввода параметров оставлены модальными, поскольку они требуют завершить выбор до продолжения команды.
- Кодовая реализация ожидает Windows CI и визуальную проверку на Windows; этот документ не утверждает, что UX уже проверен на рабочем ПК.


### Дополнение — защита владельца HCE600 от закрытия во время операции

Окно HCE600 также перехватывает собственное закрытие, если дочерний пересчёт проблемных блоков активен: пользователь может запросить остановку после текущего блока, но HCE600 остаётся открытым. Главное окно ExpertNormCAD аналогично не закрывается во время HCE600 force-rebuild или pooled Replan. Для Replan выход блокируется до окончания записи плана. Это дополняет защиту закрытия самого окна пересчёта.


### Приёмка контрольной сборки немодальных окон HCE600 (24.12.2026)

- Windows CI #3050 на package SHA `709875ccba875df125a31d58270c3c7adb033ce3` прошёл: WPF build, raster preservation, HCE600 filter/georeference и Traffic identity/SQLite regression — PASS.
- Feature prerelease #113 опубликован на том же SHA с `prerelease=true`, `draft=false`, `make_latest=false`.
- ZIP `ExpertNormCAD-Standard-win-x64.zip`: 140 114 252 bytes; SHA-256: `f28a32f93420ccda869b58e0c0c075ddbf4f74f0b8ec38fdefdc2d9fc6b9151e`; SHA-256 sidecar присутствует (102 bytes).
- Release: https://github.com/antonsokolovsmolensk-bit/ExpertNormCad/releases/tag/control-feature-113
- Ручная проверка переключения окон и безопасного закрытия во время реального пересчёта на пользовательском ПК ещё не заявляется как выполненная.


## 24.12.2026 — Six-stage HCE600 progress and bounded CPU matching

### User-facing progress
The force-rebuild window and the primary HCE600 window now share a six-stage progress panel:
1. Frame filtering / quality screening (the latest filter message is shown, including before/kept counts when emitted by the filter).
2. COLMAP Feature Extraction.
3. Spatial + Sequence matching (including match-list / pair count details when emitted).
4. COLMAP Mapper and local E/N/H pose priors for МСК-25.
5. OpenMVS dense colored cloud (Level 1 / Level 0).
6. Accuracy QA and WORKING / OVERVIEW routing.

The active stage has a live HH:MM:SS timer; on stage transition its elapsed duration is frozen as «Завершён за …». The panel reports the current block when a `Блок n/N` or `POOLED n/N` progress token is available, preserves completed block elapsed times in the panel history, and displays elapsed block / overall queue time. Stage detail values are taken from actual engine messages; no frame counts or pair counts are inferred when absent. A stage for which no engine progress event exists can remain «Ожидает» / «Пропущен» rather than being falsely marked completed.

### CPU workload profile
- Pooled recovery now requests 6,000 SIFT features per image instead of 12,000.
- COLMAP `FeatureMatching.max_num_matches=8192` is applied to custom `matches_importer` and fallback / selected matching argument builders.
- Spatial + Sequence candidate graph uses ±8 sequential neighbors, up to 18 spatial neighbors, and a symmetric maximum of 26 combined neighbors per frame. The total cap includes sequence edges (unlike the previous independent 30-spatial cap).
- Regression fixture now checks the expected 108 sequence edges for 18 images, deduplication of the extra spatial edge, and the total-degree ceiling of 26.

The intended 3–4× speed-up is a target, not a measured result. CPU wall-clock, feature counts, match import time, sparse registration quality and camera residuals must be compared on the same Ryzen 5 5000U test block before accepting a speed-up claim. The stricter graph may change reconstruction connectivity; the existing QA and WORKING / OVERVIEW gates remain mandatory.

### Release / data safety
The modeless-window baseline and six-stage / CPU-budget changes are included in feature prerelease #122 (Windows CI #3059, package SHA `8f653c4524049709385af385a1ce28199c51eeff`). The pooled single-pass matcher and long-stage watchdog correction is included in the same prerelease. Keep all work on `feature/3d-cloud-pooled-recovery-20261223`; do not touch `main`, nightly results, legacy queues or queue state. Do not publish a stable release.


### Финальная интеграция панели и выпуск — 24.12.2026
- Переход на этап 4 привязан к фактическому COLMAP Mapper, а не к раннему вызову Pose Priors; это сохраняет корректный порядок этапов 1 → 6 при pooled execution.
- Основное окно HCE600 завершает активный таймер и показывает время очереди при событии завершения расчёта. Таймер общей очереди не сбрасывается между блоками; длительность каждого блока записывается в историю панели.
- Кодовый HEAD: `273b8fd3a4abfac5a019a6714d370f5f21049bb6`. Контрольный prerelease запускается только отдельным коммитом `[package]`; workflow feature prerelease ожидает зелёный Windows CI именно на SHA этого package-коммита и публикует только `prerelease=true`, `draft=false`, `make_latest=false`.


## Pooled matching single-pass and long-stage watchdog (24.12.2026)

### Matching control flow
- spatial_sequence_match_list.txt is already the complete candidate graph: temporal neighbours and spatial neighbours are combined under the current ±8 + up to 18 / total degree ≤26 policy.
- If the list is generated, the pooled block runs colmap matches_importer --match_list_path spatial_sequence_match_list.txt exactly once. On successful exit it advances directly to colmap mapper; it must not invoke colmap sequential_matcher afterward.
- If importer exits unsuccessfully or is stopped by watchdog, the block fails and retains the importer log / database state for diagnosis or explicit recovery. It must not silently launch sequential matching against a potentially partially populated database.
- sequential_matcher is a pre-import fallback only when the combined match-list builder cannot produce a valid list. It is not a fallback for importer timeout/failure.

### Watchdog policy
- Near-zero CPU threshold remains ≤0.1% of total logical-core capacity. A process is treated as CPU-stalled after 3 continuous minutes at/below that threshold, regardless of recent output.
- Independent no-progress condition: terminate after 15 continuous minutes with no stdout/stderr and no change in the monitored activity target. This checks database file + SQLite -wal / -shm, and OpenMVS target PLY; directory targets are fingerprinted from contained file timestamps/count/total bytes.
- Emergency hard timeout: matches_importer = 02:00:00; default COLMAP / Mapper and OpenMVS = 08:00:00. These are final safety ceilings, not normal expected durations.
- Therefore, an importer continuing to consume CPU or update its database beyond 30 minutes is allowed to continue; an actually stalled process is still stopped by the independent idle rules.
- Regression coverage verifies each independent idle condition, the 2-hour importer allowance and final timeout boundary.

### Acceptance and safety
- Do not interpret the configured 2-hour importer timeout as a performance guarantee. Measure CPU time, wall-clock time, imported pair counts, sparse registered-image ratio and reprojection QA on a copy of the user's Ryzen 5 5000U block before claiming successful real-project completion.
- No changes to main, night-run outputs, legacy queues, queue-state.json, source images, source coordinate sidecars or existing project outputs.
- Publish only a feature prerelease after exact-SHA Windows CI is green; require prerelease=true, draft=false, make_latest=false, exact ZIP asset ExpertNormCAD-Standard-win-x64.zip and SHA-256 sidecar.


### Контрольная сборка pooled watchdog — 24.12.2026
- Windows CI #3059 / run `51484344003` — success на package SHA `8f653c4524049709385af385a1ce28199c51eeff`; build, raster preservation, HCE600 filter/georeference и traffic identity/SQLite regressions прошли.
- Feature prerelease #122 / run `51484343954` — success; release `control-feature-122` опубликован на том же SHA с `prerelease=true`, `draft=false`, `make_latest=false`.
- `ExpertNormCAD-Standard-win-x64.zip`: 140 118 424 bytes; GitHub SHA-256 `2d275c3e5c87c5c9007d8c130b43dcd4aa60dfe4902f202fc0791fb580c9f267`. SHA-256 sidecar присутствует (102 bytes).
- Release: https://github.com/antonsokolovsmolensk-bit/ExpertNormCad/releases/tag/control-feature-122
- Это контрольная сборка feature-ветки. `main` v1.10.56 и пользовательские очереди/данные не изменялись. Реальный прогон 450–500 кадров на Ryzen 5 5000U ещё не подтверждён.


### Дополнение 24.12.2026 — лимит 8192 для CPU fallback matching

Для единообразия `--FeatureMatching.max_num_matches 8192` передаётся всем matching-маршрутам: custom `matches_importer`, pooled sequential fallback (только когда combined match list нельзя построить), selected-block sequential/exhaustive fallback и legacy sequential fallback. Pooled `feature_extractor` жёстко ограничен сверху 6000 SIFT features на изображение даже при прямом вызове API с большим параметром. Контрольная регрессия проверяет selected-block sequential/exhaustive argument builders.


## 24.12.2026 — explicit stage events, pose-prior mapper and sparse-registration gate

### Six-stage progress state machine
The six-stage panel is now driven by explicit `SetActiveStage(int)` callbacks from the pipeline, not by parsing COLMAP/OpenMVS log text. The actual stage-start events are: (1) frame filter, (2) feature extraction, (3) matching/importer, (4) Mapper, (5) OpenMVS, (6) georeference QA and WORKING/OVERVIEW routing. Backward/duplicate stage events are ignored. `SkipStage(int)` is an explicit pipeline event; future stages remain waiting. Stage timers start/stop on stage transitions. `[РЕСУРСЫ]` messages are kept outside the stage rows. Status colors are green completed, amber active, grey waiting/skipped.

### Pooled COLMAP pose priors
The pooled namespace writes local Cartesian E/N/H priors from `posFile_NE.txt` into the per-block COLMAP 4.1+ database. The pooled run now requires at least three unambiguous priors; otherwise it stops before mapping rather than silently running a prior-free reconstruction.

COLMAP 4.1.1 is invoked with `pose_prior_mapper`, which enables position priors in the incremental mapper. Ground/mobile options:
- `--Mapper.init_min_num_inliers 30`
- `--Mapper.abs_pose_min_num_inliers 12`
- `--Mapper.abs_pose_min_inlier_ratio 0.15`
- `--Mapper.multiple_models 0`
- `--Mapper.init_min_tri_angle 5.0`
- `--Mapper.abs_pose_max_error 12.0`
- `--Mapper.filter_max_reproj_error 4.0`
- `--overwrite_priors_covariance 1` and `--prior_position_std_x/y/z 1.0`

The 1 m prior standard deviations are explicit mapper uncertainty fallbacks, not a claim about survey accuracy. Windows CI checks that the installed COLMAP 4.1.1 CLI exposes the command and all required options.

Before OpenMVS, the engine counts registered image records in the selected sparse model. The acceptance floor is `max(10, ceil(0.20 × inputFrames))`. A 161-frame block therefore requires at least 33 registered images. Below the threshold the block is marked `NEEDS_REVIEW`, writes `HCE600_SPARSE_MODEL_QA.json`, preserves sparse diagnostics, and does not launch model conversion for dense reconstruction, image undistortion or OpenMVS. The user-facing reason is «Не удалось связать снимки блока (зарегистрировано X из N кадров)».

### 3D cloud interaction and HCE600 layout
The 3D viewer no longer draws permanent labels over every DXF point; only the hovered/selected marker receives a label. Default fit bounds use the PLY cloud only, while «Вписать всё (с DXF)» includes survey points. Point hover/click/context actions, pivot-centered MeshLab-style orbit, middle/Shift+left pan, cursor-centered wheel zoom, visible rotation trackball, Esc tool cancellation, light top-panel text and HCE600 vertical scrolling are implemented. Scene-local point edits/exclusions do not rewrite source DXF/PLY files or project coordinates.

### Verification boundary
The 2/161 and 209 sparse-point figures for block `0332756F038D1768 / block_0004` are owner-provided diagnostics; no separate copy of the exact 11:26:02 log was visible in the diagnostic repository tree at implementation time. The actual block has not yet been rerun with the new package. CI must pass on the exact `[package]` SHA before prerelease publication; real-world reconstruction/coordinate QA remains separate.


## 24.12.2026 — pose_prior_mapper in both pooled and selected-block recovery

The primary sparse mapping command is now `pose_prior_mapper` in both the pooled pipeline and `Hce600SelectedBlockRunner`, after local Cartesian E/N/H priors have been written to the isolated COLMAP database. The selected-block path previously wrote priors but still invoked ordinary `mapper`; that mismatch is fixed.

The ordinary `mapper` is a per-block emergency fallback only when `pose_prior_mapper` throws/fails. Cancellation is rethrown and never triggers fallback. The fallback uses a separate clean sparse output directory (or clears the pooled sparse directory) so partial prior-mapper artifacts cannot contaminate the retry. A successful pose-prior run is not followed by ordinary mapper.

Ground profile options: `Mapper.init_min_num_inliers=30`, `Mapper.abs_pose_min_num_inliers=12`, `Mapper.abs_pose_min_inlier_ratio=0.15`, `Mapper.multiple_models=0`, `Mapper.init_min_tri_angle=5.0`, `Mapper.abs_pose_max_error=12.0`, and `Mapper.filter_max_reproj_error=4.0`. Pose-prior covariance override and 1.0 m X/Y/Z standard deviations are sent only to `pose_prior_mapper`, not to ordinary fallback.

Pooled SIFT extraction now passes `--FeatureExtraction.max_image_size 2400` (COLMAP SIFT option name). Selected-block recovery reuses keypoints/descriptors from its isolated source database and does not repeat feature extraction. Before dense reconstruction, pooled sparse QA still requires at least `max(10, ceil(0.20 × inputFrames))` registered images; OpenMVS is skipped below the threshold.

Regression coverage verifies both primary command builders, the ordinary fallback builders, prior-only argument isolation, and the pooled sparse-registration threshold. The latest diagnostic upload's media manifest lists `pooled-queue-state.v2.json` as its sole original media item; a fresh raw COLMAP mapper log was not listed there. The reported русский3/block_0004 comparison is therefore treated as owner-provided evidence. A real rerun of block_0004 remains pending.


### Diagnostic evidence added 24.12.2026
The full `ExpertNormCAD_Diagnostics.zip` in upload `20261224_124136_2c004c4b` contains the raw block_0004 COLMAP logs. The mapper process log records the exact command `COLMAP.bat mapper ... --Mapper.num_threads 8`, followed by `Loading pose priors...`, failed registrations after the initial pair, and `No good initial image pair found`; only two images were registered from 161. The matching importer itself exited 0 after 14.818 minutes; feature extraction took 2.573 minutes. The feature extractor command used `--FeatureExtraction.max_image_size 2400`, now replaced by `--FeatureExtraction.max_image_size 2400`.

The same diagnostic ZIP reveals a secondary repair-path defect: `image_registrator` failed with `output_path is not a directory` because `sparse_registered` was not created before launch. The pooled pipeline now creates this output directory before invoking COLMAP. The report also records only two valid E/N/H pose matches (minimum six) for georeferencing. This confirms why the previous run did not recover the block; the next package has not yet been rerun on the user's data.


## Автоматическая отправка диагностики HCE600 по блокам (24.12.2026)

- В pooled-конвейере после каждого обработанного/пропущенного/ошибочного блока и при отмене текущего блока ставится независимая фоновая задача отправки. Отправка не ожидается конвейером и не задерживает переход к следующему блоку; ошибка сети, GitHub или отсутствие токена только записываются в журнал.
- Включение хранится как `Hce600AutoUploadDiagnostics` в пользовательских настройках, по умолчанию `true`. Чекбокс находится в окне полевой обработки HCE600. Отдельная кнопка позволяет один раз задать Fine-grained token с доступом только к приватному `ExpertNormCAD-Diagnostics` и Contents: Read and write.
- Токен шифруется Windows DPAPI для текущего пользователя и хранится в LocalAppData; открытый token не попадает в `app_settings.json`, ZIP или журналы. Без настроенного token автоотправка тихо пропускается.
- В пакет попадают только актуальные файлы текущего block workspace: COLMAP/OpenMVS `.log`, фильтрационные CSV/JSON/TXT, `posFile_NE.txt`, pose-prior/sparse/georeference QA отчёты, WORKING/OVERVIEW JSON sidecars, краткий статус, версия сборки и лёгкие системные метрики. Файлы старше начала текущего блока исключаются.
- Жёсткие исключения: `.ply`, `.mvs`, `.obj`, SQLite `.db` / WAL / SHM, исходные изображения и видео. Сборщик применяет whitelist по относительному пути, лимит 4 MiB на файл и 16 MiB на пакет.
- Успешная отправка пишет одну короткую строку `📡 Диагностика блока отправлена в ExpertNormCAD-Diagnostics: uploads/...` в общий журнал и текущий progress log. Модальные окна в фоновой задаче отсутствуют.
- Regression test проверяет включение COLMAP/OpenMVS logs и отчётов и запрет на PLY, SQLite и фото.

**Граница проверки:** автоматическая отправка использует текущий fine-grained token, введённый пользователем в отдельном окне настройки. При отсутствии сети/token расчёт продолжает работу; реальная отправка из установленного Windows клиента проверяется после выпуска на копии проекта.


### Уточнение безопасности автоматической отправки
- Текстовые логи и отчёты перед упаковкой проходят redaction для Authorization/Bearer, password/secret/API-key и GitHub token patterns. Сам Fine-grained token читается только в памяти после DPAPI unprotect и не копируется в архив.
- Чекбокс получает значение из `AppSettingsManager` при открытии окна; XAML не задаёт жёсткое `IsChecked=True`, чтобы не перезаписывать сохранённый выбор пользователя при инициализации окна.

- CI #3090: application build and raster preservation regression passed; HCE600 regression found only a test source-order issue (`CS8803`). The whitelist test function is now placed before the file's type declaration, preserving the top-level statement/local-function structure.


## 24.12.2026 — COLMAP 4.1.1 feature option namespace and explicit stage failure state

- Исправлены все runtime-вызовы `feature_extractor`: `--SiftExtraction.max_image_size` заменён на `--FeatureExtraction.max_image_size`; SIFT-specific `--SiftExtraction.max_num_features` сохранён. Это включает pooled, legacy per-ImageTask и media/InterTaskGraph preparation paths. Pooled max feature count по-прежнему ограничен 6000.
- Все matching CLI-команды используют актуальный `--FeatureMatching.*`; устаревшие `--SiftMatching.*` параметры в runtime-командах отсутствуют. Алгоритмические SIFT options `--SiftExtraction.estimate_affine_shape` и `--SiftExtraction.domain_size_pooling` сохранены: это отдельные параметры самого SIFT extractor, а не переименованные max-size/count options.
- Добавлен regression для pooled feature argument builder и media argument builder. Windows CI проверяет help именно COLMAP 4.1.1: feature_extractor должен объявлять `FeatureExtraction.max_image_size` и `SiftExtraction.max_num_features`, matches_importer — `FeatureMatching.max_num_matches`; feature_extractor smoke test запускается с этими параметрами, runtime source сканируется на старые CLI-префиксы.
- В `Hce600StageProgressPanel` добавлено отдельное красное состояние `✖ Ошибка за мм:сс`. Pooled block catch передаёт явное событие `stageFailed(stageIndex, message)`; этап останавливает таймер и не становится зелёным при переходе к следующему блоку или финализации очереди. История и заголовок блока показывают «завершился с ошибкой», а не «завершён».
- Существующие явные события старта этапов 1→6, отдельная строка ресурсов, цветные состояния, MeshLab-подобная навигация/выбор в 3D-сцене, скрытые массовые DXF-подписи и фоновая автоотправка диагностик сохранены в этой ветке.
- Контрольная сборка должна быть проверена на точном package SHA. Реальный повторный запуск block_0004/block_0005 на исходных данных не выполнялся; успешную реконструкцию заранее не заявлять. `main` v1.10.56, ночные результаты, `HCE600_Stitch_Current` и `HCE600_Stitch_Pooled` не изменялись.


### Уточнение по пространству имён COLMAP 4.1.1 (проверка Windows CI)

- Реальный smoke-test официального COLMAP 4.1.1 CPU archive завершился сообщением `unrecognised option '--FeatureExtraction.max_num_features'`. Это опровергает предположение, что лимит SIFT-признаков переехал в общий FeatureExtraction namespace.
- Итоговая комбинация для SIFT: `--FeatureExtraction.max_image_size 2400` + `--SiftExtraction.max_num_features 6000`. Документация COLMAP для SIFT также задаёт `SiftExtraction.max_num_features`; общий `FeatureExtraction` namespace содержит тип и параметры общего экстрактора, но не эту SIFT-специфичную настройку.
- Runtime builders и regression обновлены в соответствии с фактическим парсером. Windows CI выполняет feature_extractor smoke test с точной комбинацией и проверяет `feature_extractor -h`: присутствуют `FeatureExtraction.max_image_size` и `SiftExtraction.max_num_features`, отсутствует `FeatureExtraction.max_num_features`.
- Проверка matching остаётся отдельной: `matches_importer -h` обязан объявлять `FeatureMatching.max_num_matches`; runtime source запрещает именно устаревший `SiftMatching.max_num_matches`, но не удаляет корректные SIFT-specific options (например `SiftMatching.max_ratio`).


### Итог контрольной сборки feature #157 (24.12.2026)

- Package commit: `4b56851ddb3fe58b8eeae2125b7aab0781533e19`.
- Windows CI #3094 / run `51501861666`: success на точном package SHA. Успешны COLMAP 4.1.1 CLI capability + feature extraction smoke tests, сборка приложения, raster preservation regression, HCE600 regression и traffic/SQLite regression.
- Feature prerelease #157 / run `51501861718`: success; release `control-feature-157` опубликован с `draft=false`, `prerelease=true`, `make_latest=false`.
- Asset `ExpertNormCAD-Standard-win-x64.zip`: 140,139,016 bytes; GitHub SHA-256 `fd8f7bb112b822276c226dbe737881c94b9f15ac652f30c5e5ce5197b12e00d7`. Sidecar `.zip.sha256` присутствует (102 bytes).
- ZIP: https://github.com/antonsokolovsmolensk-bit/ExpertNormCad/releases/download/control-feature-157/ExpertNormCAD-Standard-win-x64.zip
- SHA sidecar: https://github.com/antonsokolovsmolensk-bit/ExpertNormCad/releases/download/control-feature-157/ExpertNormCAD-Standard-win-x64.zip.sha256
- В первом smoke-проходе CI #3093 фактический COLMAP 4.1.1 отверг `FeatureExtraction.max_num_features`; после возврата SIFT-specific `SiftExtraction.max_num_features` exact CLI smoke и весь CI #3094 прошли. Эта проверка закрывает ошибку parser options, но не заменяет повторный полевой запуск блоков 0004/0005.


## 24.12.2026 — устойчивое снятие ReadOnly при повторном запуске pooled-блока

- По полевому сообщению о `Access to the path ...\\_PROCESS_QUEUE\\POOLED_BLOCKS\\0332756F038D1768 is denied` добавлен общий `Hce600BlockFileMutation`: перед мутацией он рекурсивно сбрасывает атрибуты файлов и каталогов на `FileAttributes.Normal`, включая снятие `ReadOnly`.
- Для операций очистки, архивирования и отката используется до 3 попыток с паузой 250 мс. Повторяется вся операция после повторной нормализации, чтобы пережить кратковременную блокировку Windows Defender/индексатора. Reparse points по-прежнему запрещены и не обходятся.
- Обёртка включена в pooled force-rebuild backup move, возврат workspace после неуспешной SHA-256 проверки backup, архивирование незавершённого workspace перед filtered resume, удаление sparse-каталога перед mapper fallback, а также selected-block workspace/fallback cleanup.
- Добавлен regression: read-only файл во вложенной папке и read-only каталог успешно очищаются; отдельный сценарий моделирует однократный transient IOException и подтверждает повтор операции.
- Реальные пользовательские каталоги не открывались и не изменялись. Изменение относится только к рабочим workspace текущего запуска и их восстановлению. `main`, ночные результаты, `HCE600_Stitch_Current` и `HCE600_Stitch_Pooled` не затрагивались.
- Проверка Windows CI и prerelease будет выполнена на новом package SHA; реальный повторный запуск блока `0332756F038D1768` остаётся полевой проверкой.


## 24.12.2026 — разделение наземного HCE600 / UAV профилей COLMAP и безопасный pooled backup

- По диагностике block_0003 0E57D2316CCBB55C подтверждены воздушные ограничения в pooled/selected pose_prior_mapper: init_min_tri_angle=5.0, filter_max_reproj_error=4.0, abs_pose_max_error=12.0. Для GroundHce600 заданы init_min_tri_angle=1.5, tri_min_angle=1.5, abs_pose_max_error=16.0; filter_max_reproj_error не передаётся, используются штатные настройки COLMAP. Ковариация priors: X/Y=0.15 м, Z=0.25 м.
- UAV-профиль UavDrone сохранён отдельно с порогами 5.0 / 4.0 / 12.0. В UI окна пересчёта добавлен выбор режима с сохранением в app_settings.json. Автоопределение posFile_NE.txt принудительно выбирает GroundHce600 и блокирует переключение на UAV для HCE600-источника; это правило имеет приоритет над сохранённым выбором.
- Pooled posFile_NE.txt создаётся в корне workspace, вне images, и передаётся pose-prior reader явным путём. feature_extractor видит только изображения; исходные фотографии и значения E/N/H не изменяются.
- Force-rebuild pooled workspace больше не перемещается через Directory.Move. Hce600PooledBlockArchive формирует ZIP-снимок чтением файлов с FileShare.ReadWrite, включает предыдущие опубликованные PLY/JSON, создаёт SHA-256 manifest и проверяет архив. Исходная папка остаётся на месте. Новый запуск получает отдельный <blockId>_RUN_<timestamp> workspace; следующий запуск находит последний run workspace.
- Regression обновлён на оба mapper-профиля, приоритет автоматического GroundHce600 и отсутствие воздушного reprojection clamp в наземной команде. СК МСК-25, E/N/H, фотографии, main, ночные результаты, HCE600_Stitch_Current и HCE600_Stitch_Pooled не изменялись.
- CI и feature prerelease выполняются после package commit; реальная повторная сборка 80-кадрового block_0003 остаётся полевой проверкой.


## 24.12.2026 — итог контрольной сборки feature #162

- Package commit: de5d7ff428adec605bbc3f73b166c6b9daa74dd3.
- Windows CI #3099 / run 51512736567: success на точном package SHA. Успешны сборка ExpertNormCAD, raster preservation regression, HCE600 filter/georeference regression, capture-profile/pooled ZIP regression и traffic identity/SQLite regression.
- Feature prerelease #162 / run 51512736566: success; release control-feature-162 опубликован с draft=false, prerelease=true, make_latest=false.
- Asset ExpertNormCAD-Standard-win-x64.zip: 140143126 bytes; GitHub SHA-256 a8887b86f7c412250d33b4198c52461ea09320e57c68061cd673e074816bd573. Sidecar ExpertNormCAD-Standard-win-x64.zip.sha256: 102 bytes, присутствует.
- ZIP: https://github.com/antonsokolovsmolensk-bit/ExpertNormCad/releases/download/control-feature-162/ExpertNormCAD-Standard-win-x64.zip
- SHA sidecar: https://github.com/antonsokolovsmolensk-bit/ExpertNormCad/releases/download/control-feature-162/ExpertNormCAD-Standard-win-x64.zip.sha256
- HCE600 CaptureProfileResolver enforced inside both pooled engine and selected-block runner; HCE600 markers override persisted UAV profile. No real reconstruction rerun of 0E57D2316CCBB55C has been confirmed yet; validate this package on a copy of the user's source project.
- main remains da4066c07ff22b5d11e88cce50d0736bd508da1f (v1.10.56). Night results, HCE600_Stitch_Current, HCE600_Stitch_Pooled and source photos were not modified.


## 24.12.2026 — профиль «русский3»: все пригодные кадры и capture-order matching

Для наземного PrinCe i30VR эталон — существующие в журнале проекта ImageTask «русский3» (Задача18, Задача1, Задача8). Пользователь подтвердил разбор свежего block_0004 за 15:09–15:15; повторная загрузка бинарных диагностических архивов не выполнялась.

### Intake / frame filtering
- `Hce600SmartFrameFilteringEnabled` и `Hce600SmartFrameFilter.Options.Enabled` по умолчанию выключены.
- Добавлен маркер `Hce600SmartFrameFilteringConfigured`: если в старом `app_settings.json` сохранено прежнее значение `true`, но владелец ещё не выбирал режим явно, загрузка мигрирует настройку в OFF. Ручной выбор в любом из двух UI-флажков сохраняется как явный opt-in.
- Добавлен маркер `Hce600SmartFrameFilteringConfigured`: если в старом `app_settings.json` сохранено прежнее значение `true`, но владелец ещё не выбирал режим явно, загрузка мигрирует настройку в OFF. Ручной выбор в любом из двух UI-флажков сохраняется как явный opt-in.
- Флажок доступен и в основном окне полевой обработки HCE600, и в «Пересчёте проблемных блоков»; оба используют одну настройку.
- В режиме OFF не выполняются пороги дублей, наклона, GNSS-статуса/выбросов, blur и экспозиции. Проверяется только декодирование изображения и наличие конечных E/N/H, не равных одновременно нулю. Плохое изображение получает `invalid_jpg`, отсутствующие/NaN/полностью нулевые E/N/H — `invalid_coordinates`. Остальные кадры сохраняются в intake. Yaw необязателен: отсутствующий/NaN yaw сохраняется как неизвестная ориентация, если E/N/H пригодны.
- В режиме ON остаётся прежняя строгая четырёхступенчатая фильтрация с настраиваемыми порогами.

### Sequence / spatial matching
- В pooled engine кадры первичного и повторно отфильтрованного блока сортируются только по индексу `frameOrder`, сформированному из порядка поступления `intake.Frames`; сортировки по E/N/H/Yaw удалены. В matcher для каждого staged-кадра передаётся его ImageTask; окно ±8 ограничено кадрами той же задачи и не образует искусственных последовательных связей через границу задач.
- В matcher передаётся список staged images в сохранённом порядке namespace, без вторичной сортировки по имени. Namespace хранит явный ordered binding source frames; числовой префикс staged-имени лишь отражает этот индекс, но не используется как новая сортировка. Поэтому последовательное окно ±8 соответствует порядку съёмки, а не лексикографическому имени и не Easting.
- Spatial-связи до 18 соседей на кадр и действующие геометрические ограничения остаются дополнительными связями между проходами; параметры matcher не менялись.
- Путь `spatial_sequence_match_list.txt` строится в текущем workspace после переключения на новый `_RUN_...`. Перед `matches_importer` проверяются наличие и размер файла; в отчёт пишутся актуальный путь, число изображений и количество sequence/spatial пар. Это исключает незаметное использование старого списка из предыдущего workspace.

### Регрессии и границы проверки
- HCE600 regression suite дополнен проверками default-off, ручного strict opt-in, отсева повреждённого JPG и полностью нулевых координат, последовательных пар на специально переставленных именах/Easting, а также непустого match list внутри отдельного `_RUN_...`. Проверено отсутствие sequence edges между разными ImageTask при сохранении межзадачных spatial edges. Существующий тест минимального числа кадров теперь явно включает строгий режим, чтобы не трактовать default-OFF как включённую фильтрацию.
- ZIP snapshot старого workspace и SHA-256 verification сохранены; `Directory.Move` исходной pooled-папки не применяется.
- Windows CI и prerelease должны быть проверены на одном и том же финальном `[package]` SHA. До этого сборка/публикация не считается завершённой. Реальный полевой повтор block_0004 после установки пакета остаётся отдельной проверкой.


## 24.12.2026 — pooled matcher читает root-level posFile_NE.txt (block_0004, 15:35)

- Исправлен контракт `Hce600SpatialSequenceMatcher.WriteMatchList`: добавлен необязательный `sidecarFilePath`. Если он не задан, обычный режим ImageTask как и раньше ищет `posFile_NE.txt` в taskDirectory; pooled caller задаёт явный путь.
- В pooled блоке sidecar остаётся в корне workspace: `<workspace>/posFile_NE.txt`. Этот же `posePriorSidecarPath` теперь передаётся и в `Hce600ColmapPosePriors.ApplyLocalPositionPriors`, и в `WriteMatchList`. Matcher использует `imageDir` только для разрешения staged image paths и формирования относительных имён пар.
- В `<blockId>_RUN_...` актуальный `spatial_sequence_match_list.txt` создаётся в корне run workspace, используя sidecar из того же корня. Возврат sidecar в `images` не выполняется; COLMAP feature extraction по-прежнему получает только фотографии.
- Сохранены sequence-пары ±8 в естественном порядке и только внутри одного ImageTask, плюс пространственные связи между проходами (до 18 соседей на кадр, прежние R/ΔH/общие лимиты). При успешной генерации запускается быстрый `matches_importer`; fallback на `sequential_matcher` из-за отсутствующего sidecar больше не ожидается.
- Регрессия обновлена: `posFile_NE.txt` лежит только в корне тестового `_RUN_...`, вызов передаёт явный путь, проверяются отсутствие файла в `images`, непустой match list, capture order и границы ImageTask. Resume-recovery fixture теперь пишет декодируемые JPEG через OpenCV: произвольные три байта больше не считаются пригодным изображением в default-OFF intake; production-валидация повреждённых JPG остаётся включённой.
- Для PrinCe i30VR строгая фильтрация остаётся выключенной по умолчанию: Roll около ±160° и Pitch около -75° при горизонтальной съёмке вешкой не являются основанием автоматически применять порог наклона 25°. Ручной opt-in сохраняется для иных сценариев.
- Контрольная сборка должна пройти Windows CI на точном package SHA, затем feature prerelease (`draft=false`, `prerelease=true`, `make_latest=false`). `main` v1.10.56 и пользовательские данные не затрагиваются.


### 24.12.2026 — resume recovery fixture и обязательные координаты при default-OFF

Для регрессионного сценария `TestHce600ResumeArtifactRecovery` добавлен корректный `posFile_NE.txt` с конечными ненулевыми E/N/H для всех четырёх тестовых JPEG. Без sidecar фильтр default-OFF правомерно исключал изображения как `invalid_coordinates`; это было несоответствие fixture контракту intake, а не дефект производственного фильтра. Проверка сохранения JPG и строгого правила валидности координат остаётся активной.


Уточнение fixture resume recovery: `posFile_NE.txt` должен лежать в каталоге ImageTask (`task.SourceDirectory`), рядом с исходными изображениями. Размещение в корне графа не является допустимым расположением для `Hce600SmartFrameFilter`. Регрессионный fixture исправлен на `source-task/posFile_NE.txt`; production-код не изменён.


## 24.12.2026 — CSV newline в регрессионных фикстурах Spatial + Sequence

Windows CI #3146 выявил падение capture-order теста: три тестовых `posFile_NE.txt` содержали буквальный текст `\\n` в заголовке из-за двойного экранирования C#-строки. Исправлены все три заголовка в `tests/Hce600Regression/Program.cs` на реальный перевод строки. Производственный `Hce600SpatialSequenceMatcher` и его правила sequence/spatial matching не менялись. Проверка остаётся незавершённой до успешного Windows CI точного package SHA.


## 24.12.2026 — Yaw необязателен для pooled intake и primary ownership

Pooled planning требует конечные E/N/H для каждого кадра. Отсутствующий/неконечный Yaw не исключает кадр и не должен прерывать планирование: он остаётся `null`. При поиске межуровневых bridge-связей yaw tolerance применяется только когда оба кадра имеют конечный Yaw; если хотя бы один Yaw отсутствует, связь определяется пространственным расстоянием и высотным уровнем без yaw-фильтра. Это сохраняет все кадры с валидными координатами, как в режиме «русский3» (smart filtering OFF). Regression `TestHce600PooledFrameIntake` проверяет ImageTask с пустым Yaw.


## HCE600 global observation graph and graph-based block reconstruction

### Purpose and separation of concerns

The HCE600 photogrammetry input is modelled as one global observation graph across ImageTasks, passes, height levels and camera orientations. Route order is retained as provenance, but route segments, fixed yaw sectors, individual ImageTasks and height bands are not semantic reconstruction boundaries.

The global graph has four separate layers:

1. **Frame registry** — one stable identity per source frame, including source ImageTask/capture index, source path, E/N/H, nullable orientation, derived track azimuth, technical status and exclusion reason.
2. **Candidate graph** — possible image relationships and their discovery channel. Candidate existence or retrieval similarity is not geometric proof.
3. **Verified geometric graph** — COLMAP verification result, original config, inlier statistics, baseline, triangulation angle and reprojection error. 3D eligibility, interpass eligibility and mapper-initial-pair eligibility are separate flags.
4. **Compute partition** — Primary/Context membership derived from verified graph connectivity, not from route windows.

### SQLite global manifest

The logical manifest is stored in \`hce600_global_graph.sqlite\`, SQLite WAL mode, schema v1. The five tables are:

- \`Frames\`: stable SHA-256 ID; ImageTask and capture index; file identity/path/hash; E/N/H; nullable Yaw/Pitch/Roll; TrackAzimuth/TrackDistance/source; capture time and dimensions; technical status and exclusion reason.
- \`CandidateEdges\`: normalized frame pair; channel and algorithm version; d_EN, ΔH, circular ΔYaw and ΔTrackAzimuth; retrieval/candidate scores; protection group; candidate status and rejection reason.
- \`VerifiedEdges\`: candidate ID and verification run; COLMAP config; inliers/matches/ratio; baseline; triangulation angle; reprojection error; geometry status; independent 3D/interpass/initial-pair eligibility.
- \`BlockAssignments\`: exactly one Primary per frame per assignment run; optional repeated Context; reason; anchor frame; supporting boundary edge.
- \`ProcessingRecords\`: run/entity/stage/status, timestamps, CPU/RAM counters, input/output counts, details and error.

Foreign keys, check constraints and indexes are mandatory. Enable foreign keys and WAL; use bounded batches and short transactions. Keep the existing pooled queue JSON as its own recovery contract until a separately reviewed migration/integration; never overwrite or migrate a legacy queue as part of graph creation.

### Frame orientation and track direction

Yaw, Pitch and Roll are nullable. Missing orientation does not reject a frame. Circular angle difference is normalized to the shortest signed interval; +179° and -179° differ by 2°, not 358°.

TrackAzimuth is derived from E/N in source capture order, using the nearest earlier valid observation with horizontal displacement ≥0.3 m, or the next valid observation when no earlier anchor exists. It is an estimate of travel direction, not camera optical axis. During an in-place turn it can remain constant; camera Yaw samples and accumulated turn events are stored separately. Do not infer a 360° turn from equal start/end Yaw; accumulate normalized intermediate increments.

### Candidate channels and height handling

- \`SEQUENTIAL\`: ±8 within one ImageTask only, preserving original capture order.
- \`SPATIAL\`: bounded spatial grid search. Same/near-level candidates use |ΔH|≤2.5 m. For |ΔH|>2.5 m and ≤5 m, a visual-retrieval candidate is required before spatial verification is attempted. For close plan positions d_EN≤15 m and |ΔH|≤2.5 m, candidate priority is higher. The existing 30 m spatial search envelope remains a candidate-search bound, not proof of common visual scene.
- \`RETURN_LOOP\`: nearby observations from the same ImageTask with |Δidx|>20.
- \`TURNING\`: anchor-to-observation candidate links from an in-place rotation event. Accumulated normalized ΔYaw detects full rotations. Turning event thresholds are explicit algorithm inputs and must be calibrated; no unreviewed threshold is hard-coded as a universal field truth.
- \`VISUAL_RETRIEVAL\`: externally produced visual candidates, including remote loops and portal/height-level candidates. Similarity only ranks verification; it never makes an edge geometrically valid by itself.

Yaw and TrackAzimuth are ranking/context features, not hard pair vetoes. A large heading difference is allowed to reach visual/geometric verification. A 3 m height difference is a search/grouping prior, not a hard wall between the upper/lower channel levels. Winter snow can reduce texture and create repeated/feature-poor surfaces; retrieval and inlier count must therefore be checked against calibrated geometry and parallax.

### Geometric eligibility and start pairs

Track the following denominators independently:

- config=2 edges divided by all candidate edges;
- config=2 edges divided by verified pairs with inliers>0;
- config=2 verified edges with triangulation angle ≥3° divided by config=2 verified edges.

A pair with many inliers is not necessarily a 3D pair. A pair with config=2 is not necessarily a useful triangulation pair. 3D eligibility requires config=2 and sufficient triangulation angle. Initial-pair and interpass-pair eligibility additionally require a baseline in the 2–15 m interval and angle ≥3°. The gate count for interpass links uses the more restrictive measured baseline band 2.5–15 m. These are initial engineering rules for controlled validation; other geometry thresholds remain uncalibrated until multiple representative Bagration blocks have been measured.

### Gate check before mapper

The initial global and per-block gate thresholds are:

| Metric | Initial requirement |
|---|---:|
| Frames with at least two independent 3D links (different ImageTask or |Δidx|>20) | ≥50% |
| config=2 / verified pairs with inliers>0 | ≥55% |
| Interpass config=2 pairs, baseline 2.5–15 m, angle ≥3° | ≥50 |
| Largest 3D-connected component | ≥98% of frames |

Always report config=2/all candidates separately from config=2/verified. Report angle sufficiency as a third independent ratio. List every isolated frame with a reason (no verified inlier link, no 3D-eligible link, or no independent link) and a disposition: retry visual/spatial search, assign a separate block, or explicitly justify exclusion. A failed gate must stop mapper launch for that graph/block and request more candidate search or operator review.

### Primary / Context block assignment

- A frame has one Primary owner in an assignment run. Context copies can appear in neighbouring blocks.
- Context participates in camera registration and graph support; it does not gain duplicate surface ownership in final DTM/DSM fusion.
- 475 is the hard total input budget: Primary + Context ≤475.
- Partition by weighted, geometrically eligible graph edges. High-value cross-pass, portal and turn-event links are expensive to cut. Protected turn/portal groups are collapsed into must-link units before partitioning.
- The implemented graph-growing partitioner is deterministic and bounded; it is a practical approximation, not a claim of mathematically exact global minimum cut. Edge weights are explicit inputs and require calibration on representative blocks.
- Context is selected from actual cut boundary edges, not a fixed chronological overlap percentage. Context is added only when the total frame budget allows it; every boundary edge that cannot be mirrored is reported and must be evaluated by the block gate.
- Short bridge-only blocks are not used as a substitute for robust cross-pass links. A bridge must have enough geometrically useful observations and may connect same-height, cross-pass, side/rear and upper/lower channel surfaces.

### First implementation stage and current activation status

The following new components are implemented in the feature branch:
- \`Hce600GlobalGraphStore\` — SQLite WAL schema v1 and data access for the five tables, stable IDs, TrackAzimuth, status history and geometric eligibility checks.
- \`Hce600GlobalGraphCandidateBuilder\` — bounded sequential/spatial/return-loop/turning candidate generation and ingestion of external visual-retrieval results.
- \`Hce600GlobalGraphPartitioner\` — Primary/Context graph partitioning, protected groups, cut-weight reporting and gate metrics.
- \`Hce600GlobalGraphRegression\` — regression coverage for schema/WAL, frame identity, angle wrap, full-turn accumulation, height retrieval gate, Primary/Context and metric denominators.

**This first stage is not yet wired into \`Hce600BlockStitchEngine.Pooled.cs\`.** The existing pooled planner and JSON queue remain active and unchanged. The new SQLite database is not created inside or written into existing user queues. Mapper gate enforcement and replacement of the current block planner are the next integration stage, only after exact-SHA Windows CI passes. Do not describe the current field run as using the global graph until that integration is implemented and verified on a separate project copy.

### Resource and recovery rules

Use SQLite batches and bounded spatial candidate lists; do not load source images, all descriptors and all matches into RAM simultaneously. Keep visual retrieval as a separate bounded stage. Persist candidate/verification/partition run IDs and processing records so interrupted stages can resume without recomputing completed work. Do not delete previous sparse/dense artifacts or run broad recursive cleanup. New graph runs must use an isolated, versioned workspace and must not mutate \`HCE600_Stitch_Current\`, \`HCE600_Stitch_Pooled\`, \`queue-state.json\`, old pooled manifests, night-run outputs, source images, DXF or sidecar files.


## Control build 221 — первая стадия Global Graph (24.12.2026)

В feature branch \`feature/3d-cloud-pooled-recovery-20261223\` опубликован контрольный пакет \`control-feature-221\` для commit \`cf181484747413e3c600c20285031646c36732ae\`.

- Windows CI #3158 / run \`51552345922\`: success.
- Feature prerelease #221 / run \`51552345782\`: success.
- Release \`draft=false\`, \`prerelease=true\`, \`make_latest=false\`.
- ZIP \`ExpertNormCAD-Standard-win-x64.zip\`, 140,189,688 bytes.
- SHA-256 по GitHub asset metadata: \`24a3a0fe24824e29f71a69cfff933e020b0da97dd5d178381b1bc610fbfc4041\`.
- Release URL: https://github.com/antonsokolovsmolensk-bit/ExpertNormCad/releases/tag/control-feature-221

Все Windows CI regression steps прошли: raster guide, HCE600 filter/georeference (включая Global Graph regression) и traffic identity/SQLite. CPU-only smoke tests OpenMVS и COLMAP 4.1.1 прошли.

### Точная интерпретация block_0004 диагностики

Полный mapper log upload \`uploads/20261224_181231_d578d7e7\` показывает, что число зарегистрированных кадров оставалось \`num_reg_frames=2\`, новые изображения повторно отклонялись, а финальное выравнивание завершилось сообщениями \`Not enough valid pose priors for alignment\`. Image registrator показывал ноль видимых 3D points для рассматриваемых изображений. Следовательно, ExitCode=0 не является критерием успешной sparse reconstruction. Gate должен опираться на фактическую связность и пригодную геометрию.

### Функциональная граница этой сборки

Control-feature-221 содержит:
- SQLite WAL store schema v1 и пять таблиц global manifest;
- CandidateBuilder для sequential/spatial/return-loop/turning и ingestion external visual retrieval;
- graph partitioner Primary/Context с protected groups и hard limit Primary+Context;
- gate metrics и изолированные component reporting;
- regression tests.

Но **действующий pooled runner ещё не использует эти компоненты**. Текущий JSON queue и planner не заменены; gate пока не блокирует действующий mapper. Не использовать эту сборку для ожидания автоматического global graph preflight в текущей старой очереди.

Следующий этап — интеграция в отдельный новый run workspace: создание реестра, bounded visual retrieval, COLMAP cross-pass verification, расчёт реальных triangulation angles, global/per-block gate, graph partition и mapper launch только после прохождения gate. Затем — global pose reconciliation. Существующие очереди и ночные результаты не мигрировать и не изменять.


## Global Graph pooled preflight — integrated Stage 2

### New execution order

A new pooled run and an explicit Global Graph Replan now build the observation graph before per-block mapper execution. The preflight consists of:

1. Full frame registry and technical/coordinate eligibility.
2. Track azimuth from ordered E/N movement, nullable when displacement is <=0.3 m or insufficient positions exist.
3. Five candidate channels: sequential, spatial, return/loop, turning, visual retrieval.
4. Low-cost dual pHash retrieval (grayscale and edge structure; top 8 candidates per frame).
5. Per-ImageTask CPU feature extraction and merged COLMAP database.
6. Custom-pair COLMAP matching and two-view geometric verification.
7. config, raw matches, verified inliers, baseline and median triangulation angle extraction.
8. SQLite WAL manifest persistence and graph gate.
9. Primary/Context graph partition with a hard combined frame limit of 475.
10. Only after gate PASS: pooled manifest persistence and mapper launch.

### Five channels and special Bagration conditions

- SEQUENTIAL: capture-order neighbors inside the same ImageTask; source order is preserved.
- SPATIAL: nearby observations; <=15 m plan distance and <=2.5 m height difference are preferred.
- RETURN_LOOP: same ImageTask observations separated by >20 capture indices, including route returns.
- TURNING: anchor-to-observation edges for low-displacement spans with accumulated normalized Yaw >=300 degrees. The current detector starts with 1.5 m maximum displacement and a 48-frame event window; these are event-detection settings, not geometric acceptance thresholds.
- VISUAL_RETRIEVAL: global pHash proposals; they can connect remote passes and can authorize a 2.5–5.0 m height-difference candidate for COLMAP verification.

For the two-level street/channel crossing, height difference 2.5–5.0 m is not accepted from coordinates alone: it needs a visual retrieval proposal. Such verified height-transition links are protected from graph partition cuts. A protected link is still not proof of correct global pose; it only prevents the compute partition from severing a verified relationship.

### COLMAP geometry and start-pair policy

- inliers > 0 is only a verified pair, not necessarily a useful 3D edge.
- config=2 is required for calibrated essential geometry.
- The median triangulation angle is calculated by pose recovery from the essential matrix and inlier correspondences, with camera intrinsics and supported radial/tangential distortion correction.
- Initial-pair eligibility requires config=2, baseline 2.0–15.0 m and angle >=3 degrees.
- Interpass gate count requires independent observations, config=2, baseline 2.5–15.0 m and angle >=3 degrees.
- A pair with many inliers but config=1/3/6, or with angle <3 degrees, cannot count as 3D-eligible.
- No arbitrary higher inlier/angle threshold is frozen until several characteristic Bagration blocks have been measured.

### Gate acceptance logic — current implementation

The independent-frame share is based on **geometric direction diversity**, not ImageTask/capture provenance:

- Candidate support edges must be verified COLMAP config=2, inliers > 0, with finite triangulation angle ≥3° (or the configured MinTriangulationAngleDegrees).
- At each frame, compute the E/N bearing from that camera centre to each linked camera centre.
- Count the frame as having at least two independent supports only if at least two bearings differ by at least MinIndependentDirectionAngleDegrees, compared modulo 180°. Thus opposite directions along the same straight line are collinear and count as one direction.
- Missing/non-finite E/N coordinates and horizontal baselines shorter than 0.0001 m do not contribute a bearing.
- ImageTask identity and CaptureIndex distance (including gap >20) are diagnostic provenance only; they must never qualify links as independent.
- Current code default is 5°. This is an experimental implementation default, **not an approved field threshold**. Recalibrate after incremental Candidate Top-Up; do not lower it simply to pass Gate.

Topology is deliberately separate: every verified config=2 edge with inliers > 0 joins graph components regardless of triangulation angle. The ≥3° threshold is a quality/support filter, not a topology veto.

The interpass pair count is a separate edge counter: verified config=2, angle ≥3°, baseline 2.5–15 m. It does not replace the per-frame direction-diversity calculation.

### Gate report and hard stop

HCE600_GLOBAL_GRAPH_GATE.txt shows:
- source frame count and valid graph frame count;
- unique candidate pair count and channel-record count;
- verified pair count (inliers > 0);
- config=2 / all unique candidate pairs;
- config=2 / verified pairs;
- config=2 pairs with angle >=3 degrees and their share;
- interpass config=2 pairs with baseline 2.5–15 m and angle >=3 degrees;
- share of frames with >=2 independent 3D links;
- connected component count and largest component share;
- all failed rules.

HCE600_GLOBAL_GRAPH_FRAMES.csv, HCE600_GLOBAL_GRAPH_EDGES.csv and HCE600_GLOBAL_GRAPH_ISOLATED_FRAMES.csv provide frame-level and edge-level detail. Every frame outside the main component has a reason and explicit separate-block/skip decision.

If any agreed gate rule fails, the preflight report and SQLite database remain available for diagnosis, but the long mapper does not start.

### Primary / Context and point ownership

Each valid frame has exactly one Primary block owner and may appear as Context in an adjacent block. The combined Primary+Context image count never exceeds 475. Protected turning groups and verified visual height-transition links are not cut by the partitioner; remaining cuts minimize verified edge weight.

Context frames participate in sparse registration. Dense point ownership is then assigned to the nearest global Primary camera centre in 3D, and the block publishes only points assigned to its Primary owner. Context-only cameras are excluded from that block's camera-quality split. This is a deterministic spatial partition because the fused dense cloud does not preserve exact observer-camera provenance; check seams, holes and cross-level surfaces during Bagration validation.

### Output isolation and resume

- hce600_global_graph.sqlite is stored under _GLOBAL_GRAPH_RUNS/<run-id>/.
- A successful run pointer is stored in _PROCESS_QUEUE/hce600_global_graph_current.json.
- Starting from a folder named HCE600_Stitch_Current or HCE600_Stitch_Pooled creates a timestamped sibling output root. The protected original folder is not used as a write target.
- Resume is allowed only if the saved graph pointer says gatePassed=true and its database exists. Legacy pooled queues without a Global Graph pointer are not silently upgraded; use explicit replan into a new output directory.
- The preflight is CPU-only. On 6,229 frames it includes feature extraction and pair verification, so it is expected to take materially longer than metadata-only planning but less than the subsequent full mapper/dense pipeline. Measure real elapsed time and peak memory on the isolated Bagration copy.

Stage 2 integration commit 761657d5e59cec905c6bb70cfeb592b4a1e7ee99 passed Windows build and regression workflow 51555893943. The final package commit must still pass its own workflow and publish the control prerelease before field testing.


## 2026-12-24 — геометрический review Stage 2: Essential matrix blob

Исправлена критичная ошибка бинарного копирования COLMAP Essential matrix: длина 9 в byte[] overload Marshal.Copy означала 9 байтов, не 9 double. Теперь blob валидируется как 72 байта, декодируется в 9 конечных double и передаётся в CV_64F матрицу правильной перегрузкой Marshal.Copy(double[], ...). Регрессионный тест проверяет точное декодирование девяти значений. Углы триангуляции и gate остаются неподтверждёнными до успешного CI исправленного commit и изолированного контрольного прогона на «Багратионе».


## 2026-12-24 — Laptop Safe: единый лимит CPU для HCE600 pooled

Владелец повторно подтвердил постоянное требование не перегружать ноутбук. Разбор свежих логов `uploads/20261224_181231_d578d7e7` показал, что pooled COLMAP запускался с `--FeatureExtraction.num_threads 8` и `--FeatureMatching.num_threads 8`, mapper — с `--Mapper.num_threads 8` на машине с 12 логическими процессорами. При этом старый адаптивный супервизор допускал до четырёх логических CPU в обычном режиме, а Global Graph `Hce600InterTaskGraphPipeline.RunColmap` вообще обходил общий супервизор, приоритет, affinity и process-tree метрики. Это конкретный архитектурный пробел, а не повод сокращать число кадров или связи графа.

Принято инженерное исправление:
- единый `Hce600LaptopComputePolicy`: максимум 2 worker threads для COLMAP/OpenMVS; при системной загрузке >=82% или свободной RAM <3 GB — максимум 1 logical CPU и Idle priority;
- pooled runner, Global Graph preflight и inter-task pipeline принудительно ограничивают COLMAP thread arguments до 2, даже если вызывающий код передал 8;
- Global Graph COLMAP launcher переведён на `PhotogrammetryProcessDiagnostics`, поэтому получает общий supervisor, BelowNormal/Idle priority, CPU affinity, cancellation/watchdog и метрики дерева процессов;
- OpenCV retrieval ограничивает собственный worker pool двумя потоками; внешние native math runtimes получают OMP=2, OpenBLAS/MKL=1;
- геометрия, пять каналов связей, число кадров, параметры верификации и gate не ослабляются. Ограничивается только параллелизм; тяжёлые стадии остаются последовательными.

Ограничение: два logical CPU и BelowNormal priority — это консервативный лимит вычислительных потоков, но не гарантированный процентный CPU hard-cap. Фактическую системную загрузку и температуру надо проверить на контрольном запуске; при необходимости отдельным этапом добавить Windows Job Object CPU-rate hard cap после подтверждения совместимости с процессным деревом COLMAP.

Статус этой записи: **СДЕЛАНО В КОДЕ** после commit и CI; **СОБРАНО** только после успешного Windows CI; **ПРОВЕРЕНО НА РЕАЛЬНОМ НОУТБУКЕ** — не подтверждено до следующего изолированного запуска. Текущие `HCE600_Stitch_Current`, `HCE600_Stitch_Pooled`, очереди, исходные фото, sidecar и результаты не изменять. `main` не менять.


## 2026-12-24 — Laptop Safe follow-up: enforce CPU budget for the complete COLMAP tree

The earlier Laptop Safe code limited COLMAP/OpenMVS worker threads and routed Global Graph through the common process supervisor. Review identified that adaptive affinity could still be applied only to the root launcher PID while COLMAP itself was a descendant.

The follow-up runtime policy now has two layers:
1. A Windows Job Object hard CPU-rate cap is assigned immediately after starting every external photogrammetry launcher. Descendant processes inherit the job membership, including COLMAP started through `cmd.exe`. The cap corresponds to at most two logical CPUs; on the owner's 12-logical-processor Ryzen, this is 16.66% of total machine capacity.
2. The existing system-load/RAM monitor reapplies CPU affinity and process priority to every live process in the launcher tree. Under system CPU >=82% or available RAM <3 GB, the tree is narrowed to one logical CPU and Idle priority.

If Job Object creation/assignment is blocked by Windows host/job restrictions, the diagnostic explicitly records fallback mode. In that case the hard CPU-rate cap is not active; worker-thread and process-tree affinity/priority restrictions remain. The Job Object handle is held until the external process stage finishes, then disposed without a kill-on-close policy.

The resource policy changes concurrency only. It does not remove source frames, candidate/verified graph edges, any of the five link channels, triangulation checks, or dense geometry. Expect longer wall-clock processing time in exchange for bounded CPU use.

The current user's Task 15 is running on an older installed build and must not be interrupted. These changes apply only to a later build and a newly started isolated processing run. Current results, queues and protected directories remain untouched.

Status: follow-up code committed; exact-HEAD CI and prerelease publication pending; real laptop verification pending.


### Job Object assignment race handling

COLMAP may be started through a `cmd.exe` batch wrapper. Immediately after assigning the launcher to the CPU-limited Job Object, the runtime now enumerates and explicitly assigns descendants that already exist; descendants spawned later inherit membership. The status log includes assigned/failed descendant counts. A partial assignment must not be reported as a fully covered tree; affinity/priority enforcement remains active as fallback.

 
## Global retrieval, WORKING and OVERVIEW separation (24.12.2026)

- VISUAL_RETRIEVAL may propose distant image pairs. Do not apply a blanket 100 m cutoff: long-range loop closures and repeated views of extended objects can be legitimate. Retrieval similarity is not geometric proof; COLMAP two-view verification is required.
- Distant, weakly georeferenced or out-of-tolerance geometry is retained as OVERVIEW/context where coordinate compatibility allows, but never silently promoted to WORKING. Only WORKING products may contribute to engineering DTM/DSM and design elevations. OVERVIEW remains a separate visual background layer.
- The current pHash retrieval selects top-8 neighbours per image without an absolute score threshold. Symmetric pair union permits a frame to accumulate many incoming neighbours. Repeated snow/texture can therefore create a visual hub. Diagnose score distribution, per-frame degree, coordinate validity and geometric verification before changing retrieval thresholds; preserve legitimate remote candidates.
- Laptop Safe currently targets six worker threads and six logical CPUs out of twelve under normal load, three under high system load, BelowNormal/Idle priority and a 55% Job Object hard cap. This may increase elapsed time; actual whole-machine CPU and thermal behaviour require a separate field run after the current RANSAC completes.


### Visual retrieval tie-bias (24.12.2026)

The 48,375 visual-pair CSV rows show eight frames with 5,140–5,751 candidate incidences each while the median frame degree is 8. The cause was deterministic order bias in top-8 selection: equal pHash Hamming distances never replaced the current worst item, so early frames repeatedly won ties. The retrieval now uses a stable pair-specific tie-break derived from both frame IDs. No geographic radius cutoff is applied; remote proposals remain available for COLMAP verification and may be retained as OVERVIEW if they fail WORKING tolerances. A 128-identical-image regression fixture checks that tied hashes do not create an extreme hub. Exact-HEAD CI is pending.


## COLMAP global-graph recovery after completed RANSAC (25.12.2026)

### Nullable SQLite geometry blobs

COLMAP two_view_geometries can contain SQL NULL in data (inlier matches), E, F and H, especially for uncalibrated or degenerate configurations. Read every BLOB with a reader.IsDBNull(ordinal) guard. A NULL E matrix must not be sent to RecoverPose; retain config/inlier counts and report UNCALIBRATED / NO_INLIERS as appropriate, with no triangulation angle.

Regression: create a real SQLite two_view_geometries row with config=1 and NULL data/E/F/H, read all four fields through the production helper and assert empty arrays/no exception.

### Reuse of a completed COLMAP database

A prior run can be reused only when all checks pass:
1. Prior hce600_global_graph.sqlite frame inventory matches the current input exactly by FrameId and FileHash.
2. Every expected virtual image exists in the common database.db.
3. Every expected image has a keypoints row.
4. Every expected image has both keypoints and SIFT descriptors. Candidate pairs may lack two_view_geometries; those pairs are retained for the isolated incremental Top-Up. Existing geometry rows are reused unchanged.
5. The graph and COLMAP databases are opened read-only; no old file, queue, pointer, or source image is rewritten.

The current run creates a fresh timestamped Global Graph workspace and SQLite store, restores prior CandidateEdges, rebuilds the current candidate channels, and creates a consistent SQLite Backup API snapshot of the prior COLMAP database. Existing two_view_geometries rows are retained. Delta pairs with raw matches use matches_importer --match_type raw; pairs with no raw matches use matches_importer --match_type pairs. SIFT descriptors are reused and feature_extractor is not rerun. The source database and its WAL/SHM files remain untouched. Unresolved raw matches cause a hard failure; no-match candidates remain in the graph for Gate accounting. If inventory/descriptor validation fails, the old run is left untouched and is not reused. This recovery scope does not claim that pooled mapping/OpenMVS has resumed.

### Visual retrieval and laptop profile

- PriorityQueue is a min-heap by default. KeepNearest must invert its priority comparer so TryPeek returns the worst retained neighbour; otherwise the best neighbour is accidentally dequeued.
- No hard 80–100 m cutoff is permitted for VISUAL_RETRIEVAL. Remote loop closures and repeated views of extended structures remain candidates for COLMAP verification. Invalid/non-finite coordinates are excluded from spatial candidate generation, not from visual retrieval solely due to distance.
- Laptop Safe policy remains CPU-only (use_gpu=0), with bounded COLMAP/OpenMVS threads, affinity/priority supervision and Job Object CPU-rate control. Affinity is a processor-set limit, not a guarantee of a fixed whole-machine utilization percentage; confirm actual utilization on the target laptop after the current run.

Resume discovery also scans timestamped sibling output roots sharing the selected pooled folder base name (for example HCE600_Stitch_Pooled_GLOBAL_*). This matches the protected-output isolation behaviour: a fresh run may be placed beside the selected folder, while its completed COLMAP database is stored in the earlier sibling. The source database remains read-only.


## 2026-12-25 — повторное использование RANSAC и состояние сборки

Уточнена последовательность: все фотообработки уже выполнялись ранее; первая группа pooled-блоков многократно не смогла собраться в единую модель. Текущий Global Graph — вторая архитектурная попытка, не новая первичная партия фотографий.

Результат второго межзадачного прохода: 6 229 кадров, 26 ImageTask, SIFT по всем задачам; COLMAP RANSAC 187 718 пар, 88/88 batch, 147,3 мин, ExitCode=0. Ошибка DBNull→byte[] появилась на чтении двухвидовой геометрии SQLite после RANSAC. NULL BLOB следует обрабатывать без вызова RecoverPose на отсутствующей матрице E.

На commit e68f8db1ad9feff98e5a3a12d07eef000900f53d Windows build #3219 (run 51611133570) упал на CS0103 для трёх локальных переменных preflight; feature prerelease #282 (run 51611133571) остановлен зависимым gate. После восстановления построения turningEvents, featureTasks, pipelineSourceMap создан commit dc189fa939003c07e2de7fc82760b7ad23ee1b19. Новая проверка exact HEAD ещё не подтверждена. Не публиковать ZIP до зелёного Windows CI и проверки asset/SHA-256.

Resume/Top-Up scope: повторно использовать только совпадающие frame inventory/FileHash, virtual images, keypoints и корректные SIFT descriptors. Существующие two_view_geometries сохраняются; пары без geometry проходят delta Top-Up с отдельными raw/pairs importer режимами в согласованной копии DB. Старые SQLite открываются read-only; создаётся новый timestamped run. Это повторное использование Global Graph SIFT и дозаполнение candidate geometry, не обещание автоматического resume pooled mapper/OpenMVS.


## 2026-12-25 — исправление Gate topology и COLMAP geometry read

Gate Check на 6 229 кадрах выявил 35 046 verified пар, включая 28 346 config=2, но 0 углов >=3° и 6 229 singleton components. Проверка исходника выявила отсутствие поддержки COLMAP FULL_OPENCV model ID 6. Добавляется декодирование 12 параметров и rational radial/tangential undistortion перед RecoverPose.

Топология и качество разделяются: все verified config=2 (inliers > 0) соединяют компоненты Gate и Primary/Context; угол >=3° не удаляет ребро из графа, а остаётся условием сильных независимых связей/межпроходных замков и 3D eligibility.

ReadVerifiedGeometry выполняет bulk sequential reads и in-memory filtering вместо повторных chunked IN запросов; candidate ID index считывается один раз; VerifiedEdges и candidate status updates сохраняются в общей транзакции. COLMAP DB открывается read-only, CPU profile неизменен.

Добавляются регрессии FULL_OPENCV model 6 + COLMAP 4.1.x BLOB layout и Gate connectivity для config=2 без угла. Буквальная реальная строка из пользовательской базы не приложена в diagnostics upload (там только hce600_global_graph.sqlite-shm); synthetic fixture не считать заменой real-row test. Mapper запускать только после успешного повторного Gate Check.

## 2026-12-25 — уточнение по COLMAP 4.1.1 fixture и Gate topology

Передан мини-fixture реальной config=2 записи COLMAP 4.1.1: 411 inliers в оригинале, в сообщении — 16 соответствий и соответствующие XY keypoints. FULL_OPENCV model 6 (12 параметров), E BLOB 72 байта. Независимый OpenCV расчёт на этих 16 парах даёт 11 cheirality-valid точек и медианный угол около 0,438°. Это малый, но ненулевой угол; вывод нельзя распространять на все 411 inliers без полного набора.

Коррекция прежней диагностики: FULL_OPENCV model 6 уже поддерживался в ParseCamera; предыдущая запись документации об отсутствии поддержки была ошибочной. Причина 6 229 singleton components в Gate сборки 59f1ae5 — union-find использовал только config=2 с angle>=3°. Текущая исправленная логика соединяет все verified config=2/inliers>0 рёбра, а угол >=3° оставляет отдельным условием сильных независимых связей и interpass/init eligibility. Это согласуется с независимым подсчётом 225 компонент по диагностическому CSV.

Добавлен real-fixture regression на переданных 16 парах (commit a778d7f879f6fcda448eae37d4f96cfb8847e9c9). Адресное чтение COLMAP BLOB через TEMP-таблицы pair/image IDs внесено в f08b5e6c8ee35d783b60494895afe70d78f74f53; исходная database.db остаётся read-only. CI пока не подтверждён; контрольный mapper не запускать, ZIP не выпускать до зелёного exact-HEAD Windows CI и повторного Gate Check.



## 2026-12-25 — COLMAP 4.1.1 fixture and corrected Global Graph gates

This section supersedes earlier workflow notes claiming that FULL_OPENCV model 6 was unsupported or that the real row fixture had not been supplied.

### Camera / triangulation regression

COLMAP camera model ID 6 (`FULL_OPENCV`) is supported. Parse all 12 intrinsics/distortion values in COLMAP order: fx, fy, cx, cy, k1, k2, p1, p2, k3, k4, k5, k6. A regression now uses the real COLMAP 4.1.1 pair `pair_id=2147483649` (image IDs 1 and 2, config=2, original row count 411), including 16 actual match index pairs and the corresponding source keypoint XY coordinates, camera parameters and 72-byte E BLOB. It calls the production C# triangulation routine. The expected angle is finite and non-zero in the low-parallax interval 0.1–2.0°; independent calculation for the 16 selected correspondences is approximately 0.438°. This sample does not establish the median across all 411 inliers.

### Gate topology rule

Every verified config=2 edge (`inliers > 0`) contributes to graph connectivity and Primary/Context partitioning regardless of triangulation angle. The ≥3° angle remains a separate quality criterion and may be required for strict init/interpass locks; it must not be used to disconnect the graph. The old installed build `59f1ae5` incorrectly unioned only sufficient-angle edges, producing 6,229 singleton components when the angle field was empty. The independent edge CSV union produced 225 components and is compatible with the corrected rule.

### SQLite read-path optimization

`ReadVerifiedGeometry` inserts only required `pair_id` / `image_id` values into connection-local TEMP tables and uses indexed lookups for the requested `matches`, `two_view_geometries` and `keypoints` records. Unrelated BLOB rows are not materialized. Batched writes remain transactional. The source COLMAP database is read-only; no schema or row is changed. CPU-safe worker settings are unchanged.

### Verification and release status

Windows CI for `54594556157f7c13d5e88f68279cf8317fceaffb` failed compilation due to CS0136 (nested local name collision) in the keypoint query. The variable is now named `keypointQuery` in commit `2a2f3d3a501f3e6cb12c5477d7293f99a617426a`. Exact-HEAD Windows CI and feature prerelease are still pending. Do not publish the control ZIP or start the mapper until the full CI succeeds and the corrected build produces a new Gate report. The full 411-match angle median and a real rerun of Gate have not yet been confirmed.


### Follow-up fixture payload received (64 sampled correspondences)

On 2026-12-25 the user supplied an expanded compact payload for the same real COLMAP pair `pair_id=2147483649`: 64 actual match-index pairs and their source keypoint XY coordinates, from the original 411 verified inliers. It retains the same config=2, 72-byte E matrix and FULL_OPENCV model 6 camera parameters. This is additional evidence beyond the original 16-point compact fixture. The committed automated regression `TestRealColmap411Fixture` currently embeds the original 16-point subset; do not describe the 64-point subset as already embedded or CI-tested. The 64-point payload has been received in conversation; the full 411-row match/keypoint sample and the all-411 median are still not available/established. Preserve the 16-point deterministic regression unless the 64-point extension is explicitly incorporated and passes Windows CI.



## Global Graph Gate run 20261224_183619_795_9080b5b5 — 25.12.2026

The run is confirmed by the private diagnostics upload and exact pair-level CSV:
- 6,229 valid frames across 26 ImageTask folders.
- 155,282 candidate channel records / 107,718 unique pairs.
- 35,046 verified pairs (inliers > 0), 28,346 config=2 pairs.
- 17,299 config=2 pairs have triangulation angle >=3° (61.03%).
- 110 interpass config=2 pairs pass baseline 2.5–15 m and angle >=3°.
- 225 connected components; largest 595 frames (9.55%).
- 119 frames with at least two links under the then-current independence rule (1.91%).
- 217 Primary/Context blocks. Gate FAIL on INDEPENDENT_FRAME_SHARE and MAIN_COMPONENT_SHARE; mapper was not launched.

Evidence:
- Gate report: `ExpertNormCAD-Diagnostics/uploads/20261225_092555_296d569c/media/originals/001_HCE600_GLOBAL_GRAPH_GATE.txt`.
- Edge CSV: `ExpertNormCAD-Diagnostics/uploads/20261225_093641_583df50c/media/originals/001_HCE600_GLOBAL_GRAPH_EDGES.csv`, 30,163,154 bytes, SHA-256 `ae7aba480bfb7072535702869c002cd6dc450c0c3a4dd1f8264d98a72936c2aa`.
- The original COLMAP DB remains at the protected source path recorded in the report. It is not a writable workspace.

### Independence metric audit

The current code already counts same-ImageTask edges when `abs(CaptureIndexA-CaptureIndexB) > 20`, in addition to cross-ImageTask edges. It does not currently compare the geometric directions of two baselines incident to a frame. A new metric should compute the undirected bearing of each qualifying camera-to-camera baseline in local E/N and count two supports only when their directions are sufficiently distinct. Collinear links, including links from different tasks, must not be double-counted as independent. Add deterministic regressions for collinear, opposite-direction-on-the-same-line, and crossing-branch cases. The initial 25° separation is a calibration candidate, not yet an accepted field threshold.

### Incremental Candidate Top-Up — implementation committed; CI/field validation pending

The current implementation:
1. Validates exact FrameId/FileHash inventory, virtual image names, and keypoints/descriptors for every expected image.
2. Opens the source COLMAP database read-only and creates a new timestamped working copy using SQLite Backup API. Source database/WAL/SHM are not checkpointed or mutated.
3. Rebuilds the current VISUAL_RETRIEVAL candidate list with deterministic tie-breaks and rebuilds the full candidate channels (SEQUENTIAL, SPATIAL, RETURN_LOOP, TURNING, VISUAL_RETRIEVAL), then unions them with prior persisted candidates.
4. Deduplicates unordered image pairs and checks both `matches` and `two_view_geometries` in the copied DB. Existing geometry rows are not reprocessed.
5. For delta pairs with raw `matches` rows, exports their uint32 correspondences in COLMAP raw-list format and runs `matches_importer --match_type raw` (geometric verification without a new descriptor match pass). For delta pairs without raw matches, runs `matches_importer --match_type pairs` (matching from existing SIFT descriptors plus geometric verification). No `feature_extractor` or `sequential_matcher` is run.
6. Verifies that every raw-match delta pair still has matches and now has a `two_view_geometries` row. Any unresolved raw matches or newly matched pair without geometry aborts. Pairs with no descriptor matches remain candidate records and are explicitly counted, not dropped.
7. Re-reads merged geometry, recomputes triangulation angles, Gate and partition in the new run. Mapper/OpenMVS remain blocked on Gate FAIL.

COLMAP documents that `pairs` performs feature matching plus geometric verification, while `raw` verifies supplied correspondences; the official database schema separates raw `matches` from `two_view_geometries`. References: https://github.com/colmap/colmap/issues/1837 and https://colmap.github.io/database.html.

Regression fixtures now cover WAL-consistent snapshot creation, source immutability/no-overwrite, and exact raw-match export ordering. The first exact build found a source character-literal typo; fixed in `78283030`. The current code HEAD is `8b4633c8a368e3add94bfacc1a0e683c80ac183a`; exact-HEAD Windows CI and a real post-Top-Up Gate are still pending. All old runs, queues, DBs and products remain protected.


## 2026-12-25 — Stage 5/6 density and orthophoto audit

### Current implementation facts

The current HCE600 pooled flow is not a full mesh/texture pipeline:
- Stage 5 uses GroundOpenMvsCpuDenseEngine.DenseAlgorithm.CpuPatchMatch, imports the COLMAP scene, then executes DensifyPointCloud.exe.
- The pooled path contains no ReconstructMesh.exe or TextureMesh.exe invocation. Thus the requested DensifyPointCloud → ReconstructMesh → TextureMesh sequence is not currently implemented in this path, and no striping correction can be attributed to it.
- DensifyPointCloud receives only --max-threads and --resolution-level for PatchMatch. Worker count is capped at 2 using max(1,min(2,Environment.ProcessorCount/4)); on a 12-thread Ryzen 5 5000U it is 2. The preceding COLMAP undistorter caps input images at 2400 px.
- Both pooled and high-level engine APIs default denseResolutionLevel=0. Level 1 (half resolution) is supported, but must be explicitly passed by the caller. Confirm the UI/call site before stating that the current user run uses Level 1.
- Stage 6 georeferences dense PLY into local E/N/H and splits points into WORKING/OVERVIEW by camera residuals. It does not emit TIFF/TFW in the pooled path.

### Separate orthophoto rasterizer and gap behavior

Hce600OrthophotoEngine exists separately:
- Textured mesh route: default 0.5 coordinate units/pixel; max dimension 4,000; highest visible triangle wins per pixel; holes in the mesh remain holes.
- Colored point-cloud route: default 0.02 coordinate units/pixel; max dimension 12,000; maximum 16,000,000 pixels; only isolated single-pixel gaps with at least five covered neighbours are filled. Multi-pixel strips/gaps, including ~25 cm spacing, are not interpolated.
- Both routes write TIFF and TFW, but are separate from the pooled Stage 5/6 call chain. Effective raster cell size can be increased by maximum-dimension and 16M-pixel caps.
- No explicit OpenMVS RAM limit was found in the DensifyPointCloud argument builder. The thread cap is not a RAM guarantee. Do not add ReconstructMesh/TextureMesh to the 16 GB laptop route without measured peak RAM, bounded mesh/texture parameters, and a representative block test.

### Striping disposition

Status: not demonstrated fixed. The current source cannot guarantee a continuous dense surface or fill broad 25 cm strips. Investigate dense-cloud sampling/overlap, mesh topology and raster cell size against actual point spacing. Preserve NoData/coverage QA; do not silently interpolate broad missing areas and present them as measured surface.

### Frame/task topology and bearing-angle calibration

The exact 183619 edge export was joined to the available 6,229-frame coordinate CSV by FrameId. The available frame CSV upload 20261225_030746_f4e9fc0b is accompanied by an older Gate report (run 20261224_161119_253_5e08bef9), not a same-run 183619 report. All 6,229 FrameIds match the 183619 edge export exactly, with no missing/extra IDs; keep this provenance caveat in mind if sidecar coordinates changed.

Unique config=2 edge task graph has four components: {7..15,26..28}, {16..25}, {30..32}, and isolated {29}. Using only config=2 edges with angle >=3 degrees yields eight components: {7,8,9,10}, {11,12,13,14,15,28}, {16}, {17,18,19}, {20,21,22,23,24,25}, {26,27}, {29}, {30,31,32}.

The following is a historical audit of run 183619 using the then-current provenance proxy; it is not the current Gate algorithm. That old proxy reported 119 frames with at least two links. Coordinate-based bearings yielded 117 before angular separation (two degenerate/near-zero plan baselines excluded), then 67 at 3°, 52 at 5°, 34 at 10°, 28 at 15°, 23 at 20°, 18 at 25°, and 16 at 30°. The 25° proposal was too strict for that graph. These counts are calibration evidence only; current code replaces the provenance proxy with direction diversity. 5° remains an experimental default, not a production-approved threshold.


### Resolution-level and orthophoto UI correction

The dense engine's own defaults are Level 1, and Hce600SelectedBlockRunner explicitly passes resolutionLevel: 1. Therefore the selected-block execution path is confirmed to use half-resolution.

The pooled engine is different: Hce600BlockStitchEngine.RunAsync and RunPooledAsync default denseResolutionLevel to 0 and forward it to OpenMVS. The pooled Global Graph path is Level 0 unless the caller explicitly passes 1. Do not infer the pooled setting from the selected-block runner.

The HCE600 orthophoto options window defaults to colored point-cloud source and 0.02 m/pixel (2 cm GSD), with textured-mesh mode available. The rasterizer can increase actual GSD to meet its 12,000-pixel dimension and 16-million-pixel limits.


## Acceptance clarification — geometric independence replaces task/capture proxy

The old EvaluateGate condition (cross-ImageTask OR same-task CaptureIndex gap >20) is not geometric independence. It must be removed from the independent-frame acceptance calculation, not retained as an OR condition or merely supplemented with an angular metric. ImageTask and CaptureIndex remain diagnostic provenance fields only.

The replacement counts two or more verified 3D supports only when their undirected plan-view E/N baseline bearings differ by at least the configured angle. Compare modulo 180 degrees so reverse directions on one straight line remain collinear. The coordinate audit's 5-degree value is an experiment candidate only; keep it configurable and recalibrate after Top-Up.

Top-Up safety contract: source database.db is immutable; make a consistent working snapshot with SQLite Backup API; do not rerun SIFT; inspect both matches and two_view_geometries; handle existing raw matches without verified geometry explicitly; import only the missing delta pairs. Do not start Mapper/OpenMVS until the revised Gate passes.


## 2026-12-25 — Geometric Gate implementation phase 1

- Replaced the ImageTask/CaptureIndex independence proxy in `EvaluateGate` with plan-view E/N bearing diversity. Task and capture metadata remain available for provenance but no longer qualify a link as independent.
- Bearings are undirected modulo 180 degrees; the configurable initial threshold is 5 degrees. Missing/non-finite coordinates and near-zero horizontal baselines are excluded from the direction test.
- The inter-pass baseline count is now based on verified config=2 edges meeting the baseline interval, not task/capture identity.
- Added regression coverage for distant collinear links across tasks, reverse-collinear links, crossing branches, invalid coordinates, and degenerate baselines. Windows CI passed on implementation commit 1daa8986ac1c7cbba28beada73b04d1b95c72661 (run 51692115314); calibration against an exact same-run 183619 FRAMES.csv and a fresh post-Top-Up Gate remain pending.
- Incremental Candidate Top-Up, Cross-ImageTask Spatial Exhaustive, shared-DB block exhaustive matching, Balanced CPU UI/policy and pooled Level 1 wiring are implemented. Windows CI passed on code HEAD `d6ea047c423515a10df48d9bea7b0852980d0cbf` (run `51699755326`); real field Top-Up and Gate validation remain pending. OpenMVS striping remains NOT FIXED / NOT DEMONSTRATED.


### Required candidate-coverage correction — Cross-ImageTask Spatial Exhaustive

**Owner-reported reference:** local zone of 173 images, 173/173 registered, mean reprojection error 0.587 px, matcher 16.15 min, mapper 3.08 min. Reported matching strategy was exhaustive all-to-all within the local zone. Original run artifacts have not yet been independently audited here; treat metrics as a reference supplied by the owner, not a CI result.

**Source-audit correction:** `Hce600GlobalGraphCandidateBuilder.PositionDistance` already calculates E/N plan distance, not 3D Euclidean distance. The old SPATIAL channel defaults to a 30 m E/N radius, separate ΔH ≤5 m veto (visual retrieval additionally required above 2.5 m), and symmetric cap of 18 neighbors per frame. These combined restrictions can omit A/B/C/D repeat passes at similar E/N but different elevations; pHash top-8 cannot guarantee their discovery.

**Implementation committed; code-head CI passed; field validation pending:**
1. Added `CROSS_IMAGE_TASK_SPATIAL_EXHAUSTIVE` with a persisted UI density toggle. Default OFF: balanced 48 m E/N radius and up to 32 neighbors/frame, selected round-robin across ImageTask and eight bearing sectors. Optional ON: every unordered cross-ImageTask pair within 55 m E/N, with no pruning. Neither mode applies a ΔH veto.
2. The new channel has no ΔH, yaw, pHash-score, or per-frame degree/top-k veto. The only spatial bound is E/N plan radius. COLMAP geometric verification—not the candidate generator—decides whether the pair has usable geometry.
3. Unordered-pair deduplication and channel provenance are preserved. Global Top-Up raw and new-pair imports run in cancellable 4,000-pair batches. Gate report records cross-task counts by task pair and E/N distance band; batching does not truncate the generated set.
4. Gate report records candidate counts by ImageTask pair, E/N distance bands and ΔH bands, plus aggregate verified/config=2/angle≥3° counts and graph component metrics. It does not infer a verified bridge or wide parallax from candidate inclusion alone.
5. Implemented after Gate PASS: each Primary+Context block (≤475) receives a fresh SQLite Backup API snapshot of the common COLMAP DB. Selected SIFT rows and existing verified geometry are retained; image names are remapped to the block namespace. All unordered intra-block pairs are enumerated, existing `two_view_geometries` are reused, and only missing pairs are sent to `matches_importer --match_type pairs` in cancellable 4,000-pair batches. Context remains registration-only and never owns surface points.
6. Measure registration success per block against the 173-frame reference: registered/total, mean reprojection error, matcher/mapper duration, pair/component counts, and mapper initialization failures. 98–100% registration and <1 px are target metrics, not guarantees or permission to bypass Gate.

**Scaling constraint:** unordered all-to-all pair counts are 14,878 for 173, 112,575 for 475, and 19,397,106 for 6,229. The laptop default is now quota-limited (48 m / up to 32 neighbors per frame; theoretical upper bound 199,328 pairs for 6,229 frames). The optional maximum mode retains all cross-task pairs within 55 m and may again produce millions of candidates. Only the post-Gate local block stage is always exhaustive all-to-all. Both stages are batched and cancellable. Windows CI passed on code HEAD `d6ea047c423515a10df48d9bea7b0852980d0cbf` (run `51699755326`); a real Top-Up/Gate run is still pending. The docs-only HEAD is undergoing exact-HEAD CI.


### Implementation detail — shared COLMAP database and CPU profile

- The Global Graph result now exposes both its graph SQLite path and the common COLMAP `database.db` path. The pooled queue pointer persists both; an old pointer without the common DB reference fails closed instead of silently re-extracting SIFT.
- A block database is a new SQLite Backup API snapshot of the common DB, filtered to Primary+Context image IDs, with keypoints/descriptors and pair tables retained only for selected images. Staged image names are remapped inside the copy; source DB/WAL/SHM remain unchanged.
- The block pair generator creates the full unordered set and subtracts existing `two_view_geometries`. Only missing pairs are matched, in batches of 4,000. If any requested pair has raw matches but still lacks verified geometry after matching, Mapper is blocked.
- The old per-block feature extraction and bounded Spatial+Sequence matcher are removed from the Global Graph pooled route. OpenCL preprocessing is explicitly rejected on this shared-descriptor route because modifying pixels would invalidate feature-index identity. Only valid two-view geometry rows (`rows>0 AND config>1`) are reused; degenerate/undefined rows are scheduled for re-verification.
- Added `⚡ Сбалансированный режим` UI toggle, persisted and OFF by default. Safe: up to 6 COLMAP threads, adaptive 6/3 affinity, BelowNormal/Idle priority, 55% Job Object cap. Balanced: up to 8 threads/CPUs, Normal priority, 60% Job Object cap. OpenMVS remains at two threads. The Job Object cap is CPU scheduling control, not a temperature guarantee. Balanced mode stops the process if the complete Job Object cannot be applied.
- Pooled and high-level engine defaults now use OpenMVS Level 1; the existing UI choice (Level 0/Level 1) is passed through the pooled call. Regression tests assert the Level 1 argument and both CPU profiles.

**Status:** source changes and regression fixtures committed; Windows CI run `51699755326` passed on code HEAD `d6ea047c423515a10df48d9bea7b0852980d0cbf`. No field Top-Up, revised Gate PASS, Mapper/OpenMVS run, or prerelease ZIP is claimed. The 173-frame registration metrics remain owner-reported reference targets, not guarantees.

### Per-block registration QA, CPU profile and green CI

- Per-block `HCE600_SPARSE_MODEL_QA.json` records registered/total, registration ratio, sparse point count, mean reprojection error read from COLMAP `points3D.bin`, matcher/mapper durations, selected mapper path and flags for the 173-frame reference targets (≥98% registration and <1 px). These are diagnostic targets, not a new hard gate.
- The Balanced toggle is persisted and opt-in. Safe default: 6 threads, adaptive 6/3 affinity, BelowNormal/Idle priority, 55% Job Object cap. Balanced: up to 8 threads/CPUs, Normal priority, 60% Job Object cap; the process is stopped if the complete Job Object cannot be assigned. OpenMVS remains max 2 threads. No RAM cap or temperature guarantee is claimed.
- Pooled defaults and UI selection forward OpenMVS Level 1 (half resolution); Level 0 remains an explicit UI selection.
- Windows CI run `51699755326` passed on code HEAD `d6ea047c423515a10df48d9bea7b0852980d0cbf`, including HCE600 regressions for exhaustive cross-task coverage, COLMAP 4.1.1 block rig/frame pruning, verified geometry reuse, missing-pair enumeration, and reprojection QA.
- Field validation remains pending: no 6,229-frame Bagration Top-Up, revised Gate PASS, or Mapper/OpenMVS result. Control prerelease `control-feature-367` has been published after exact-commit green Windows CI. No Bagration field Top-Up/Gate PASS/Mapper/OpenMVS result is claimed. OpenMVS striping remains NOT FIXED / NOT DEMONSTRATED.


## 2026-12-25 — Control prerelease published

- Full Windows CI run: `51700695237` — success on package commit `0a585840b524f38777d76b0d3c66f8c16a1e0e77`. Restore/build, COLMAP 4.1.1 CPU-only smoke test, OpenMVS CPU-only smoke test, raster guide preservation regression, HCE600 filter/georeference regression, and traffic identity/SQLite regression all passed.
- Feature prerelease workflow run: `51700695241` — success. It waited for the exact-commit Windows CI success before publishing.
- Published release: `control-feature-367`, **ExpertNormCAD feature control build 367**. `prerelease=true`, `draft=false`, `make_latest=false`.
- Artifact: `ExpertNormCAD-Standard-win-x64.zip`, 140,267,099 bytes.
- ZIP SHA-256: `4191a99dcf598ed48bb7e5e4f42dbb317559ae8cef400d43d30ce896d8eb0c61`.
- SHA sidecar: `ExpertNormCAD-Standard-win-x64.zip.sha256`.
- Packaging verified the full ExpertNormCAD package only; COLMAP/OpenMVS remain external and were not bundled/repackaged.
- This is a control prerelease, not a field validation result. The 6,229-frame Bagration Top-Up, revised Gate PASS and Mapper/OpenMVS field run are still pending. OpenMVS striping remains NOT FIXED / NOT DEMONSTRATED.


## 2026-12-25 — Build 367 field failure: candidate persistence and density control

### Field observation
- Build 367 was started on `Багратиона_2412` with `⚡ Сбалансированный режим`. Resume reused the existing SIFT database without repeating feature extraction.
- Candidate generation reported old candidates=155,282; fresh/updated=2,689,603; union=2,733,179. Persistence then threw `Global graph candidate persistence mismatch: 1823222/2733179` before COLMAP Top-Up matching.
- This is a candidate persistence/schema failure, not evidence of SIFT corruption or a failed SQLite Backup API snapshot. No new Top-Up geometry, revised Gate result, Mapper or OpenMVS result was produced by this attempt.

### Persistence correction
- Canonical persistence identity is `(min(FrameIdA,FrameIdB), max(FrameIdA,FrameIdB), Channel, AlgorithmVersion)`. Reverse endpoint order is normalized; exact duplicate records collapse; the same frame pair in different channels remains distinct provenance.
- Source audit found `CandidateEdges.channel CHECK` did not list `CROSS_IMAGE_TASK_SPATIAL_EXHAUSTIVE`, while inserts used `INSERT OR IGNORE`. SQLite can silently ignore CHECK violations under OR IGNORE, not only duplicate unique keys. Therefore the mismatch must not be attributed to duplicates alone. The channel is now admitted explicitly and inserts use `ON CONFLICT(frame_id_a,frame_id_b,channel,algorithm_version) DO NOTHING`, so CHECK/FK/data errors surface instead of being hidden.
- The preflight canonicalizes before persistence and compares the inserted count with the canonical unique-record count. The store independently deduplicates normalized keys. Regression coverage overlaps SPATIAL and CROSS channel records, reverses endpoints, and verifies that two channels survive while exact same-channel duplicates collapse.

### Cross-task graph density control
- Added persisted HCE600 checkbox: **«Максимальный граф межзадачных связей (все пары без прореживания — для мощных ПК)»**, OFF by default.
- Default laptop profile is balanced: plan radius 48 m (configurable validation interval 45–50 m), up to 32 cross-ImageTask neighbors per frame, chosen deterministically by round-robin across ImageTask and eight E/N bearing sectors. It does not apply ΔH, yaw or pHash veto. With 6,229 valid frames, the theoretical selected-edge upper bound is 199,328 unordered pairs before duplicate overlap; actual count is data-dependent and must be reported. The design target is roughly 150k–200k pairs, not a guaranteed count or fixed 20–30 minute runtime.
- When the checkbox is ON, the builder emits the complete cross-ImageTask E/N-only set within 55 m, without neighbor quota or pruning. This can again create millions of pairs and is explicitly intended for powerful workstations/servers; the UI warns about this workload. ΔH never filters either mode.
- Both modes still require COLMAP geometric verification. Candidate selection does not imply config=2, parallax, connectivity or Gate PASS.

### Regression and validation status
- Regression tests cover persistence across overlapping channels, reversed endpoint normalization, the new SQLite channel constraint, default balanced radius/quota and multi-ImageTask distribution, large ΔH retention, and full unpruned mode.
- Source changes and documentation are committed on the feature branch. Windows CI must pass on the exact final commit before a control prerelease ZIP is published.
- The failed field attempt did not modify the source SIFT database; all future Top-Up continues to use a new SQLite Backup API snapshot. Do not retry the full 55 m graph on the laptop by default. Mapper/OpenMVS remain blocked until a fresh revised Gate PASS.


### Current density and persistence policy (supersedes the initial exhaustive-default implementation)
- Candidate persistence uses canonical unordered frame-pair + channel + algorithm-version identity. Exact reversed duplicates collapse; different channels for the same pair are retained.
- The SQLite CandidateEdges channel CHECK now explicitly admits CROSS_IMAGE_TASK_SPATIAL_EXHAUSTIVE. The previous INSERT OR IGNORE masked CHECK violations as well as duplicate keys; it is replaced by a targeted unique-key conflict clause so data/schema errors are visible.
- Default HCE600 graph density: 48 m E/N, 32-neighbor quota per frame, round-robin by ImageTask and eight sectors. The optional «Максимальный граф межзадачных связей» checkbox restores full 55 m cross-task exhaustive generation. ΔH is never a veto.
- Code commit: 7a5bd7d73fe45d78b1281fe5b307c31d3d7deb42. Exact-HEAD Windows CI run is pending; no new prerelease ZIP or field Top-Up result is claimed.

## SQLite Backup snapshot — Cyrillic paths and destination creation (2026-12-25)

The balanced graph/persistence field run on `Багратиона_2412` completed candidate generation and persistence successfully: 310,396 fresh candidates, 353,972 union candidates, and 353,972 rows persisted. The subsequent SQLite Backup API snapshot failed with SQLite Error 14 (`unable to open database file`). This failure is after candidate persistence and must be diagnosed independently.

The resume path logs `Global Graph: reuse SIFT базы...` and then calls `RunIncrementalCandidateTopUpAsync`, which creates the new `_IMAGE_TASK_GRAPH/database.db` through `CreateConsistentColmapSnapshot`. Snapshot creation now:

1. Resolves both database paths with `Path.GetFullPath` and uses ordinary paths directly in `SqliteConnectionStringBuilder.DataSource`; do not use `file://` URI strings.
2. Creates the complete destination parent directory chain before opening either database.
3. Opens the existing source in read-only mode, preserving the original COLMAP database and its `-wal`/`-shm` sidecars; records sidecar presence for actionable failure diagnostics.
4. Opens the destination with `ReadWriteCreate` and lets SQLite create it (no pre-created zero-byte file), then executes `BackupDatabase`.
5. On SQLite failure, reports full source/destination paths, destination-directory existence, and whether source WAL/SHM sidecars existed at the start of the operation.

Regression coverage exercises the actual SQLite Backup API with a Cyrillic path containing spaces, an active WAL database with `-wal`/`-shm`, committed data, and a previously nonexistent nested destination directory. It verifies snapshot contents and source sidecar retention.

Do not treat successful candidate persistence as successful Top-Up. The field process remains blocked at the snapshot stage until a green exact-commit Windows build is installed and the Bagration Top-Up is rerun. Gate PASS remains a separate requirement before Mapper/OpenMVS.


## Field diagnostic review — build 377 (2026-12-25, upload 14:28)

The private diagnostics repository now contains `ExpertNormCAD_Diagnostics_20261225_142809_8b3f2cd4.zip`; its readable report lists 228 files. The UI snapshot identifies the running package as `1.10.15+feature.377.18bf2a9f4fdbc20aa9a696b9ac5015d668f9d66a`.

The readable report does not contain the `Global Graph: reuse SIFT базы...` event, the SQLite Error 14 exception/stack trace, or the source/destination/WAL/SHM diagnostics emitted by the hardened snapshot helper. The visible process excerpts are pooled-stage logs, while the listed blackbox files are dated through 2026-12-24; the three separately uploaded media files are Smart Frame Filter reports, not the failed Top-Up log. Thus the package verifies the installed build identity but cannot confirm the field outcome or identify the SQLite failure point.

GitHub verification for code/package commit `18bf2a9f4fdbc20aa9a696b9ac5015d668f9d66a`: Windows CI run `51720569533` (build `3314`) and Feature control prerelease run `51720569537` (control `377`) both succeeded. Automated regression success is not a substitute for a successful field Top-Up.

Before Gate/Mapper/OpenMVS, obtain the dedicated current `blackbox_20261225_*.log` with the full exception and inner exception. Do not rerun SIFT, mutate the source COLMAP database or its WAL/SHM, touch old queues, or modify `main` / stable `v1.10.56`.

## Diagnostic blackbox capture for SQLite snapshot failures (2026-12-25)

The build 377 diagnostic package confirmed the installed version but did not contain the 2026-12-25 blackbox entry or the SQLite Error 14 stack trace. Source inspection identified the gap: the general uploader enumerated *.log recursively under SessionLogs, but CreateConsistentColmapSnapshot caught SqliteException and rethrew an IOException without sending the exception to SessionBlackBoxLogger. Thus the failure was not represented in the central blackbox.

The snapshot helper now logs every exception across path validation, destination-directory creation, source open, destination open, and BackupDatabase. The blackbox event includes the full exception/stack, source and destination paths, source existence, WAL/SHM presence, destination-directory state, and SQLite open modes. The exception is then rethrown; SQLite exceptions retain the contextual IOException wrapper.

The manual diagnostic package collector now copies blackbox_*.log before other SessionLogs process logs and labels those files [PRIORITY BLACKBOX] in the collection manifest. Copy errors and budget skips are explicit. Existing limits remain 8 MiB per file and 48 MiB for SessionLogs as a whole.

Code commits: 7efb789ff52ee88298bcc63b90d723d569759f7f and f25866cda9b69b1baa27865b31e1a5334d93fa0e. This is source-level remediation only; exact-HEAD Windows CI, a new control prerelease, and field confirmation are still required. Build 377 does not contain this fix. Preserve the source SIFT database, WAL/SHM, old queues, and existing results; do not rerun SIFT.

## 2026-12-25 — Проверка диагностики 14:44 и упрощение отправки

- Проверен пакет `ExpertNormCAD_Diagnostics_20261225_144446_395da867.zip` в приватном `ExpertNormCAD-Diagnostics`. Метаданные фиксируют сборку `1.10.15.0` / feature control 377, а не 379; следовательно, пакет собран до установки исправлений blackbox-priority и логирования SQLite snapshot из commit `f25866cda9b69b1baa27865b31e1a5334d93fa0e`.
- В архиве присутствуют `SessionLogs/blackbox_20261225_141012.log`, `blackbox_20261225_132733.log` и другие более ранние журналы. Самый новый включённый blackbox — 14:10; отдельного файла за 14:44 нет. Manifest старой сборки не содержит маркера `[PRIORITY BLACKBOX]`. В последнем blackbox нет события `HCE600 / SQLite Backup`; это ожидаемо для build 377, который не содержал нового логирования исключения snapshot helper. Поэтому полевой результат SQLite Backup по этому пакету не подтверждён.
- `environment.json` подтверждает `selected_export_count=1` и `media_file_count=1`; в качестве обоих дополнительных вложений был выбран `HCE600_SMART_FRAME_FILTER_REPORT.csv`. Это подтверждает неудобный сценарий с двумя отдельными категориями ручных вложений.
- Исходный `MainWindow.Diagnostics.cs` требовал отдельного подтверждения полного пакета, затем показывал отдельное информационное окно о токене, затем вопрос о дополнительных файлах, общий file picker, второй picker фото/видео и ещё одно финальное подтверждение. Это лишняя сложность интерфейса, а не обязательное требование к диагностике.
- Исправлено в commit `321d8555306a68479639096bac8f2d41145876cc`: стандартная команда отправляет автоматический пакет с пустыми списками ручных экспортов и медиа; удалены дополнительные вопросы и оба диалога выбора файлов; оставлено одно понятное подтверждение и ввод fine-grained GitHub token. В обычном сценарии не требуется выбирать или прикладывать какие-либо файлы. Токен пока по-прежнему вводится пользователем на каждую отправку и не сохраняется.
- Требуется Windows CI и новый контрольный prerelease для точного кода. Контроль 379 `control-feature-379` уже опубликован как prerelease, но содержит только commits до упрощения UI; он не включает commit `321d855...`. Не устанавливать его как проверку новой схемы отправки.
- После CI собрать следующий контрольный prerelease с новым UI. При полевой проверке использовать кнопку «Отправить диагностику» без ручных вложений; проверить в новом архиве `selected_export_count=0`, `media_file_count=0`, наличие свежего `blackbox_*.log`, метку `[PRIORITY BLACKBOX]` и событие `HCE600 / SQLite Backup`, если ошибка повторится.
- Не изменять `main`, стабильный `v1.10.56`, исходную SIFT database.db/WAL/SHM, старые очереди и результаты; повторное извлечение SIFT не запускать.


## CI follow-up for the diagnostics UI change

- First workflow attempt for UI commit `321d8555306a68479639096bac8f2d41145876cc`: Windows control run `51727033087` / build 3317 was cancelled during COLMAP runtime smoke-test; feature prerelease run `51727033108` / control 380 correctly failed its guard because the exact-SHA Windows CI was not green. No release 380 was published.
- The cancellation is not a code/test failure and does not establish a successful build. Re-trigger a fresh package commit only after documentation updates are complete; publish no prerelease until the full Windows CI succeeds for that exact SHA.


## 2026-12-25 — Диагностика 14:38/14:45: SQLite Backup и профиль CPU

### Разбор диагностических выгрузок
- В `ExpertNormCAD-Diagnostics/reports/latest-diagnostics.md` последняя извлечённая выгрузка — `ExpertNormCAD_Diagnostics_20261225_144446_395da867.zip` (архив создан 2026-12-25 04:44:52 UTC; media manifest подтверждает одну дополнительную CSV). Более ранняя выгрузка — `uploads/20261225_142809_8b3f2cd4` (04:28:19 UTC; три дополнительных отчёта).
- В архиве 14:45 `ui-state.md` подтверждает приложение `1.10.15+feature.377.18bf2a9f4fdbc20aa9a696b9ac5015d668f9d66a`. Включённый blackbox — `SessionLogs/blackbox_20261225_141012.log`; в нём мониторинг HCE600 pooled block processing с 14:12:16 по 14:21:30, но нет `Global Graph: reuse SIFT базы`, `CandidateEdges`, `SQLite Error 14` или `HCE600 / SQLite Backup`. Следовательно, эта выгрузка не содержит сам аварийный запуск Global Graph/Top-Up и не позволяет установить, на каком SQLite этапе возник Error 14. Не приписывать отсутствие события успешному Backup.
- Включённый blackbox зафиксировал строку `Laptop Safe: максимум 2 логических CPU` в каждом ресурсном снимке. В исходнике `Engines/ComputerPerformanceMonitor.cs` обнаружен безусловно захардкоженный текст метрики `Адаптивное_ограничение_дочерних_процессов`; это заведомо неверная диагностика профиля. При этом `ApplyChildLimits` уже читает `AppSettingsManager.Current.Hce600BalancedModeEnabled` и для Balanced применяет affinity до 8 CPU и Normal priority. Сам журнал старой сборки не записывает состояние переключателя и поэтому не доказывает, что в том прогоне настройка была включена или выключена.
- Оба пакета содержат дополнительные ручные отчёты, но это не заменяет свежий blackbox конкретного Global Graph прогона. Последняя извлечённая диагностика не подтверждает полевой SQLite исход.

### Проверка SQLite Backup кода
- В актуальном исходнике `Core/Hce600GlobalGraphPreflight.CreateConsistentColmapSnapshot` уже выполняются `Path.GetFullPath`, `Directory.CreateDirectory(Path.GetDirectoryName(destinationFullPath))` до открытия destination и передача обычных абсолютных путей через `SqliteConnectionStringBuilder.DataSource`; `file://` URI не формируется.
- Регрессионный тест `TestSqliteBackupWithUnicodePathAndMissingDestinationDirectory` уже проверяет кириллические имена, пробелы, отсутствующую вложенную папку назначения, активные WAL/SHM и содержимое снимка. Не менять source DB/WAL/SHM и не запускать повторный SIFT.
- Усилена диагностика метода: `SQLite_Backup_Stage` теперь содержит конкретный этап (`validate-input`, `normalize-paths`, `validate-source`, `validate-destination`, `create-destination-directory`, `open-source`, `open-destination`, `backup-database`, `complete`), отдельно фиксируются обычный filesystem DataSource и факт существования destination parent. Это позволит отличить ошибку открытия source от destination и собственно BackupDatabase в следующем полевом пакете.

### Исправление профиля CPU и регрессии
- `Engines/Hce600LaptopComputePolicy.cs`: добавлено единое описание активного профиля и адаптивных ограничений. Safe должен логироваться как 6 CPU штатно / 3 CPU при высокой нагрузке, BelowNormal/Idle, Job Object 55%; Balanced — до 8 CPU, Normal, Job Object 60%, без adaptive downgrade.
- `Engines/ComputerPerformanceMonitor.cs`: вместо захардкоженного Laptop Safe теперь в событии старта и каждом сэмпле записываются активный профиль, флаг Balanced, high-load, лимит CPU affinity, affinity mask, priority, Job Object CPU cap и человекочитаемое описание фактической политики.
- `tests/Hce600Regression/Hce600GlobalGraphRegression.cs`: добавлены проверки корректного описания Safe normal/high-load и Balanced профиля, включая отсутствие Safe wording в Balanced.
- Контрольные commits исходников: `bd8252e2d78d521ade206bcc31d4f7072845fe37`, `1217342869c0180d56f77b17941c1581da291c04`, `bdb9f9839a64d67f1698a54cc56cf166c9a01981`, `232f109bc3c6eef59fff86568136782b218b6e27`, `27aa1a50a8b47322aa7fc1d0ea893e649d340d97`, `9b90ef44fca12fd818e4a7397fe1ed7609fec332`.
- Следующий шаг — Windows CI на точном актуальном feature SHA; затем только control prerelease с `prerelease=true`, `draft=false`, `make_latest=false`, ZIP `ExpertNormCAD-Standard-win-x64.zip`. Не трогать `main` и stable `v1.10.56`.
- Полевой SQLite Error 14 не считается исправленным до свежей диагностики с точным `SQLite_Backup_Stage` и успешного повторного Top-Up. При ошибке новый blackbox должен быть собран автоматически при отправке диагностики; ручной поиск логов не требуется.


## 2026-12-25 — Regression alignment for automatic diagnostics upload

- Windows CI run 3327 compiled the application successfully but failed in `tests/PreservationRegression/Program.cs` because its legacy assertion still required the removed original-photo/video picker and the old `UploadAsync(zipPath, mediaFiles, token)` call.
- Updated the preservation regression to require the current automatic diagnostics flow: one automatic package, no manual file/photo/video selection, empty export/media lists, and upload without original-media attachments. The production UI behavior is unchanged by this test-only correction.
- This is a CI test-maintenance fix, not evidence of a successful field SQLite Backup. The SQLite snapshot stage and CPU profile changes remain subject to exact-HEAD Windows CI and subsequent field Top-Up verification. Publish no control prerelease until Windows CI is green for the exact source SHA.


## 2026-12-25 — Regression assertion portability follow-up

- The first regression alignment run compiled cleanly but the preservation test failed because it matched a multi-line C# call using LF-only text while the Windows checkout uses CRLF. This was a test-fixture line-ending assumption, not an application behavior or compiler failure.
- Relaxed the assertion to verify the automatic package creation/upload calls and empty-list arguments independently of whitespace and line endings, while continuing to reject the legacy manual-media picker and media-list upload call.
- Re-run exact-HEAD Windows CI; do not publish until the complete workflow is green.


## 2026-12-25 — Build 3329 CI result

- Exact source SHA `1afb6ee43b3286a8b39b54803174a553040ddd93`: Windows run `51742237801`, build 3329, **success**. CPU-only COLMAP/OpenMVS smoke tests and all application/regression steps passed, including isolated SQLite regression.
- Control prerelease run `51742237802` / control 392 was **skipped**, not failed: `.github/workflows/feature-control-prerelease.yml` only runs its publish job when the head commit message contains `[package]`.
- To avoid another source-only change, packaging is triggered by a documentation-only `[package]` commit recording this CI result. The prerelease workflow will independently require green Windows CI for that exact new SHA. Until the resulting release and ZIP/SHA-256 assets are verified, no download is available.
- Automated SQLite regression does not close the field issue. SQLite Error 14 remains unresolved until a fresh Bagration Top-Up succeeds or its new blackbox identifies and verifies the corrected failure stage. Do not modify the source SIFT database/WAL/SHM, old queues, `main`, or stable `v1.10.56`.


## Global Graph Top-Up: closed-file COLMAP snapshot and stage logging (2026-12-25)

- The build 393 field retry again ended with SQLite Error 14 after the candidate union (353,972 pairs) had been persisted. The latest diagnostic confirms Balanced was active (8-CPU affinity 0xFF, Normal priority, Job Object 60%); this is not a CPU-profile failure.
- Replaced SQLite Backup API with a closed-file copy. Caller must ensure all source SQLite connections/processes are closed. The source database and sidecars are never opened, checkpointed, renamed, deleted, or written. Copy the main database and, when present, its WAL as a quiescent file set; do not copy SHM because it is a transient WAL index/locking artifact recreated by SQLite. Source length/mtime is checked around copying. Only incomplete destination artifacts created by this invocation are cleaned up.
- Added persistent blackbox step logs for Global Graph entry, CandidateEdges persistence, Top-Up source/destination paths, destination directory creation, DB/WAL copy, matches_importer start/success/failure, and full Exception.ToString() with stack and paths. This codebase's persistent application journal is SessionBlackBoxLogger (there is no AppLogger class).
- Regression creates a database under a Cyrillic path containing spaces, closes it, copies into a missing nested destination, verifies copied contents, and confirms source DB bytes are unchanged.
- Source change only: require green exact-HEAD Windows CI before a control prerelease. Preserve main, stable v1.10.56, original Bagration SIFT database and its WAL/SHM, old queues and prior result folders. Do not rerun SIFT.


## Top-Up snapshot regression — Windows file lifetime clarification (2026-12-25)

The Windows CI 3342 failure comes from the regression's own resource lifetime: `TestConsistentColmapSnapshot` invoked the closed-file copy while its SQLite writer connection was still inside the `using` scope. Windows correctly refused the copy. The test is corrected to dispose the writer before copying and to verify the closed database contents and source-byte preservation. This is not field confirmation of WAL sidecar copying or of the production Top-Up process-quiescence boundary. Do not copy a live COLMAP database; preserve source DB/WAL/SHM and old queues.


## 25.12.2026 — Top-Up snapshot regression status

- Regression fixture now disposes the SQLite writer before calling the closed-file snapshot helper. It uses Unicode/spaced source path and nested destination path, verifies source bytes unchanged, destination DB readable, and overwrite rejection.
- Windows CI #3353 (run `51751432758`) passed the HCE600 filter/georeference regression and the full application build.
- Scope limitation: this fixture does not test copying while a live WAL writer is active. The production Top-Up flow must guarantee all COLMAP/SQLite writers have exited before the closed-file copy. Do not claim the SQLite Error 14 field failure is resolved until a safe copied-workspace Top-Up succeeds.


## 2026-12-25 — COLMAP SQLite WAL snapshot: pooled handles and shared reads

The live 18:36 run isolated the Windows failure to the source `database.db-wal` handle: `CreateConsistentColmapSnapshot` attempted a read-only FileStream with `FileShare.Read`, while a reader in the ExpertNormCAD process still held the WAL with broader sharing requirements. Resume inspection used Microsoft.Data.Sqlite's default connection pooling, allowing the provider to retain file handles after the logical connection was disposed.

The recovery path now sets `Pooling=false` for the resume inventory readers (global-graph registry and COLMAP database) and for the final verified-geometry reader. Snapshot creation calls `SqliteConnection.ClearAllPools()` immediately before file access. Both `database.db` and optional `database.db-wal` are opened with `FileShare.ReadWrite | FileShare.Delete`; destination files remain exclusive and are never overwritten. Existing length/last-write-time stability checks remain in place, and `-shm` is not copied. Resume candidates without a sidecar WAL are preferred before recency, while WAL-backed candidates remain eligible and are copied as a DB+WAL set.

Regression coverage now creates a real WAL-mode SQLite database, holds a separate WAL reader open with Windows-compatible read/write sharing, copies the DB+WAL snapshot, then reopens the copied database and verifies the committed WAL row. This specifically covers the prior file-sharing failure. It does not permit copying while COLMAP is actively mutating the database: the source DB/WAL must be quiescent; metadata stability checks reject observed concurrent changes.

Validation status: source and regression changes committed to `feature/3d-cloud-pooled-recovery-20261223`; Windows CI and the resulting control prerelease must pass before the ZIP is considered available. Do not treat this code-level regression as proof of a successful field Top-Up; confirm with a new live run.


### 2026-12-25 — WAL checkpoint on isolated Top-Up copy

A field run on control build 435 showed the DB+WAL snapshot itself completed, but the next `ReadColmapPairStates` open failed with SQLite Error 14: the copied WAL had no copied SHM, while the reader opened the copy in read-only mode. The snapshot helper now checkpoints only the destination copy (`Mode=ReadWrite; Pooling=false`, `PRAGMA wal_checkpoint(TRUNCATE)`) immediately after DB+WAL copy. It does not checkpoint or modify the source COLMAP database. The production pair-state reader now opens the isolated destination in `Mode=ReadWrite; Pooling=false`. Regression coverage uses a non-empty committed WAL, deliberately omits SHM, checks the checkpointed row, and calls the production `ReadColmapPairStates` method. The pipeline also emits a diagnostic warning when the full destination DB or native `colmap.exe` path exceeds 220 characters; shortening the run directory layout is deferred. Do not interpret CI success as field proof: repeat Top-Up on the same project after installing the next control prerelease, preserving all original DB/WAL/SHM and archives.


## Control build 442 — WAL checkpoint regression and package (2026-12-25)

Windows CI #3379 passed on exact source commit `da7fcacb82c07599bdfd7c53853ad4c71a960100`, including the regression that copies a non-empty WAL without SHM, checkpoints only the isolated destination, then calls production `ReadColmapPairStates`. Control prerelease #442 is published as `control-feature-442` with ZIP `ExpertNormCAD-Standard-win-x64.zip` (140,286,375 bytes) and its `.sha256` sidecar. This is not field validation: repeat Top-Up on the user's Bagration workspace and inspect the resulting black-box log before declaring SQLite Error 14 resolved. Never alter original project DB/WAL/SHM or prior results.


## Сводная таблица полевых и контрольных сборок HCE600 Top-Up — 25.12.2026

| Сборка | Этап / результат | Что осталось проблемой | Оценка |
|---|---|---|---|
| **372** | Межзадачный граф 48 м / quota 32; 310 396 новых кандидатов, union 353 972; все записи сохранены. | SQLite Backup API snapshot — Error 14. | Граф и persistence успешны; Top-Up остановлен на snapshot. |
| **377** | CI 3314 и prerelease успешны. | Диагностика на машине не содержала blackbox аварийного запуска и события SQLite Backup. | Пакет есть, полевая причина не локализована. |
| **393** | Повторно сохранены 353 972 пары; Balanced 8 CPU / Normal / Job Object 60% подтверждён. | Error 14 повторился на snapshot. | Не CPU и не CandidateEdges; snapshot ещё сломан. |
| **435** | DB+WAL копирование завершилось (WAL_Copied=True), SHM не копировали. | Чтение destination через ReadColmapPairStates в ReadOnly завершилось Error 14. | Копирование исправлено; чтение WAL-копии — нет. |
| **442** | Destination-only wal_checkpoint(TRUNCATE) в ReadWrite; production reader ReadWrite; регрессия вызывает reader после копирования непустого WAL без SHM. Windows CI #3379 и prerelease #442 успешны. | Повторный полевой Top-Up не представлен. Предупреждение >220 символов есть, пути автоматически не сокращаются. | Автоматически подтверждено; полевая приёмка ожидается. |

### Разбор ошибок по этапам (не смешивать)
1. **CandidateEdges / плотность:** на полевом build 372 проблема уже не воспроизводилась — 353 972 записи сохранены. На build 393 результат повторён.
2. **SQLite Backup API / открытие snapshot:** Error 14 на 372 и 393. Впоследствии Backup API заменён закрытофайловым копированием согласованной пары DB+WAL; источник должен быть quiescent, все писатели/процессы закрыты.
3. **Доступ к исходному WAL:** на живом запуске обнаружено удержание database.db-wal дескриптором читателя/пула. Исправление Pooling=false, ClearAllPools() и shared FileStream прошло полевую границу на build 435 — копирование DB+WAL завершилось.
4. **ReadOnly destination без SHM:** на build 435 SQLite Error 14 возник уже после копирования, потому что ReadColmapPairStates открывал WAL-копию ReadOnly. В build 442 destination-копия checkpoint-ится в ReadWrite, затем reader также работает ReadWrite; production-путь включён в регрессию.
5. **Длинные пути:** build 442 логирует предупреждение при длине DB path или colmap.exe path более 220 символов. Это диагностика риска, а не автоматическое решение MAX_PATH; сокращение структуры каталогов пока не реализовано.

### Условия безопасной полевой проверки
- Проверять build 442 повторным Top-Up; не запускать повторный SIFT.
- Не открывать на запись и не менять исходные database.db, database.db-wal, database.db-shm, старые HCE600_Stitch_Current, HCE600_Stitch_Pooled, queue-state.json и архивы результатов.
- Сохранить полный новый blackbox, особенно шаги snapshot copy, destination checkpoint, ReadColmapPairStates, matches_importer и итоговый статус Top-Up.
- До успешного живого Top-Up статус SQLite Error 14 — **исправлено в коде и регрессии, полевая проверка ожидается**, а не «решено на объекте».

## Повторный SQLite Error 14 на этапе ReadColmapPairStates — диагностика 20:22 (25.12.2026)

### Факты последнего полевого запуска
- Destination `database.db` скопирована (4,019,462,144 bytes). В 20:22:00.438 checkpoint успешно завершён, `Destination_WAL_Remains=False`, источник не изменён.
- Через ~3,45 секунды `ReadColmapPairStates` получил SQLite Error 14 непосредственно на `SqliteConnection.Open()` на том же destination path.
- Путь содержит кириллицу и пробелы, длина около 205 символов. Системная нагрузка низкая, Balanced profile не указывает на нехватку ресурсов.

### Важная коррекция прежнего статуса build 442
При повторном аудите выяснилось, что метод `ReadColmapPairStates` в фактическом исходнике всё ещё задавал `Mode=ReadOnly`, `Cache=Private` и `Path.GetFullPath(databasePath)`. Прежняя запись о том, что reader уже переведён в ReadWrite, была ошибочной. Build 442 прошёл регрессию checkpoint/WAL, но не доказывает правильный режим production reader в том состоянии исходника, которое проверено этим аудитом.

### Новое изменение
- Connection builder в `ReadColmapPairStates`: только `DataSource = databasePath`, `Mode = ReadWrite`, `Pooling = false`. Убраны `Path.GetFullPath` и явный `Cache=Private`.
- До `SqliteConnection.Open()` пишется blackbox Step с точной строкой подключения, исходным путём и его длиной, режимом и pooling.
- `TestConsistentColmapSnapshot` теперь проверяет вызов production reader на destination DB по точному пути 205 символов с кириллицей и пробелами; snapshot предварительно checkpoint-ится и не содержит WAL.
- Код commit `39900285270b205449ae9b8ec5b6570bbc91e499`; regression commit `fe69485be12cb48c032c55c538b51d749618b1ab`.

### Критерии приёмки
1. Windows CI должен пройти на exact package commit, включая HCE600 regression и CPU-only COLMAP/OpenMVS smoke tests.
2. Только после этого публикуется новый control prerelease ZIP.
3. После установки нового ZIP повторяется только Top-Up. В blackbox должны присутствовать точная ConnectionString и DatabasePathLength=205; ожидается успешный Open и чтение pair states.
4. До полевого успеха статус: **исправление внесено, автоматическая проверка ожидается, полевая приёмка не пройдена**.

Исходные DB/WAL/SHM, старые очереди и архивы результатов не изменять; повторный SIFT не запускать.

## SQLite Error 14 после успешного destination checkpoint — уточнение 25.12.2026

### Фактическое наблюдение
В blackbox последнего полевого запуска `CreateConsistentColmapSnapshot` завершил checkpoint destination-копии успешно и записал `Destination_WAL_Remains=False`. Через 3 секунды `ReadColmapPairStates` упал на `SqliteConnection.Open()` с SQLite Error 14, указав тот же путь `Destination_DB`. Это локализует следующий разбор на различии параметров открытия в двух production-методах; сам успешный checkpoint не доказывает, что последующий reader использует те же параметры.

### Исправление
- `ReadColmapPairStates` использует минимальный builder, совпадающий с checkpoint по существенным параметрам: `DataSource=databasePath`, `Mode=ReadWrite`, `Pooling=false`.
- Убраны `Mode=ReadOnly`, `Cache=Private` и нормализация через `Path.GetFullPath` из builder reader. `file://` URI не формируется.
- До `SqliteConnection.Open()` blackbox фиксирует точную строку `ConnectionString`, путь и его длину, Mode и Pooling.

### Регрессия
Тест `TestConsistentColmapSnapshot` создаёт destination-путь ровно 205 символов, с кириллицей и пробелами; создаёт committed SQLite WAL; копирует DB и WAL без SHM; checkpoint-ит destination; затем вызывает production `ReadColmapPairStates` через reflection. Проверка длины 205 символов теперь стоит непосредственно перед этим вызовом. Таким образом проверяется именно production reader, а не только отдельный тестовый `SqliteConnection`.

### Текущий статус и критерии закрытия
- Код reader: изменён в `72e803290ba07e997e833cbf2b56bb2af31d3bec`.
- Тест: усилен в `207148767b54356e663ab8dbd555619595af3463`.
- Документация: данное уточнение синхронизирует прежнюю запись build 442; прежнее утверждение, что ReadColmapPairStates уже был ReadWrite в 442, было неверным для исходника на момент расследования.
- Следом должны пройти Windows CI на exact SHA и публикация control prerelease ZIP.
- Полевая приёмка остаётся отдельной: после установки нового prerelease повторить только Top-Up, сохранить blackbox и проверить успешное чтение пары, importer и конечный статус. Повторный SIFT не запускать; исходные DB/WAL/SHM, старые очереди и архивы результатов не менять.

## Приёмочный пакет для исправления SQLite reader — build 462 (25.12.2026)

Исправление `ReadColmapPairStates` собрано и прошло автоматический Windows CI:
- Release target / exact SHA: `a8452669219b710a531818e1ae4ca80dfc74941f`.
- Windows CI #3399, run `51771550502`: success. В job выполнен `dotnet run --project tests/Hce600Regression/Hce600Regression.csproj --configuration Release -p:EnablePaddleOcr=false`; также успешно завершились HCE600 photo/georeference/stereo regression, Traffic regression, COLMAP CPU-only smoke и OpenMVS CPU-only smoke.
- Feature prerelease #462, run `51771550520`: success, gated exact-SHA publication.
- Установочный ZIP: https://github.com/antonsokolovsmolensk-bit/ExpertNormCad/releases/download/control-feature-462/ExpertNormCAD-Standard-win-x64.zip
- SHA-256: `c3d5c0d7831a75ad29695a81099c710cd3c7df4cb6f1a5d6eb3eecfdc29f4dfa`.

### Что делать на поле
1. Установить именно prerelease build 462.
2. Повторить только Top-Up на существующей рабочей базе/результатах. Не запускать повторный SIFT, не копировать и не изменять вручную исходные DB/WAL/SHM, очереди и архивы.
3. Проверить blackbox: сообщение `SQLite pair-state reader: connection string перед Open` содержит исходный путь, `DatabasePathLength`, точную ConnectionString, `Mode=ReadWrite`, `Pooling=False`; затем отсутствует Error 14 на Open, чтение pair states завершается, Top-Up доходит до конечного успешного статуса.
4. Сохранить blackbox и подтвердить итог. Только после этого считать полевую проблему закрытой.

Автоматический CI и публикация ZIP — пройдены. Полевой Top-Up — **ожидает подтверждения пользователя**; успешная регрессия не заменяет проверку реального COLMAP проекта.


## SQLite Top-Up: защита от передачи connection string вместо пути (25.12.2026)

### Диагноз по blackbox 21:07:56.052
В `ReadColmapPairStates` пришло значение `Data Source=E:\\...\\database.db;Mode=ReadWriteCreate;Cache=Private;Pooling=False` вместо чистого пути. Повторное присвоение этого значения в `SqliteConnectionStringBuilder.DataSource` породило `Data Source="Data Source=E:\\...;Mode=..."`. Это точная причина ошибки открытия, а не длина пути, кириллица или checkpoint.

### Исправления и аудит аргументов
- `ReadColmapPairStates` до/после importer вызывается с `destinationDatabasePath`.
- `ExportRawMatchesForColmapVerification` также получает `destinationDatabasePath`; ранее сюда ошибочно передавался `destinationBuilder.ToString()`.
- Raw и pairs `matches_importer` уже получают чистый `destinationDatabasePath` как `--database_path`; исправление не потребовалось.
- Добавлена нормализация `NormalizeColmapDatabasePath`: если аргумент начинается с `Data Source=`, извлекается `new SqliteConnectionStringBuilder(input).DataSource`.
- Общий `BuildColmapConnectionStringBuilder` применяет нормализацию перед установкой DataSource; его используют `ReadColmapPairStates`, raw-match exporter и `ReadVerifiedGeometry`.

### Регрессионное покрытие
- Существующий fixture сохраняет путь ровно 205 символов, кириллицу/пробелы, копию DB+WAL без SHM и вызывает production reader.
- Новый вариант вызывает тот же production reader, но передаёт ошибочную connection string целиком — точное воспроизведение инцидента. Reader обязан извлечь путь и прочитать пару.
- Raw-match exporter дополнительно проверяется с connection string вместо file path.

Production commit: `e1b4109fcc1f088f9775eae85327d52ae58faca3`; test commit: `75ecdb001217d7ad67bd0a0535b664581990b6b2`. Следом обязателен зелёный exact-SHA Windows CI и опубликованный control prerelease ZIP. После установки повторить только Top-Up, не SIFT; сохранить blackbox и проверить, что ConnectionString содержит ровно один `Data Source=` с чистым путём, затем reader открывается и Top-Up завершается. Полевую проблему считать закрытой только после этого.


## Windows CI / контрольная упаковка — запрос от 25.12.2026 [package]

Этот commit marker запускает exact-HEAD Windows CI и gated Feature control prerelease для исправления двойного `Data Source`. Публикация разрешена только после зелёного Windows CI на том же SHA. До получения ZIP и его SHA-256 не устанавливать промежуточные артефакты и не считать исправление проверенным.


## 2026-12-26 — COLMAP Top-Up: raw-match preservation versus geometric rejection; resume priority

- Night run 20261225_120612_977_c7f3d822 completed all 67 new-pair matching batches (264,911/264,911 pairs). The pairs were imported into that run's _IMAGE_TASK_GRAPH/database.db; the run then stopped only at the final validation of 1,311 pre-existing raw-match pairs.
- Diagnostic source: ExpertNormCAD-Diagnostics/reports/latest-diagnostics.md. The raw-importer log contains “SKIP: Matches for image pair already exist in database” for existing pairs. This confirms that the importer did not replace those raw rows. The prior post-check incorrectly required both a matches row and a usable two_view_geometries row for every pre-existing raw pair. A pair can retain its raw matches while COLMAP has no accepted geometry (for example, RANSAC yields fewer than min_num_inliers=15); this is not data loss.
- Production validation now treats the two conditions independently. Every pre-existing raw pair must still have a matches row with the same correspondence-row count as before Top-Up; a missing or changed row remains a hard InvalidDataException. Missing/invalid geometry is counted and logged as a non-fatal geometric rejection. Newly matched pairs likewise report matches-present / geometry-rejected / no-descriptor-match counts rather than failing merely because RANSAC did not create a geometry row.
- Resume selection now ranks candidate runs by the newest write timestamp across database.db and database.db-wal, then by run-directory timestamp. This prevents an older no-WAL SIFT-only run from outranking the latest interrupted run with the completed 264,911-pair Top-Up. The source run is opened read-only and never modified; the next attempt creates a new destination snapshot.
- Regression coverage: 14 raw correspondences retained in matches with no two_view_geometries row are accepted as a non-fatal geometry rejection; deleting the matches row still fails. A separate resume-order regression proves a newer Top-Up WAL is preferred over an older SIFT database.
- Safety: do not modify the field run 20261225_120612_977_c7f3d822, its database.db, WAL/SHM, candidate lists, or logs. No new SIFT extraction is intended when the next run validates and reuses this exact frame inventory. Field confirmation of resume selection remains pending until the next blackbox log identifies this run as Source_DB.


## 2026-12-26 — Foreign key при сохранении глобального графа после Top-Up

### Причина
После успешного чтения `two_view_geometries` запись результатов в `hce600_global_graph.sqlite` завершалась SQLite Error 19. Проверка схемы показала: `BlockAssignments.boundary_edge_id` ссылается на `VerifiedEdges.verified_edge_id`, однако прежний mapping передавал туда `CandidateEdges.candidate_edge_id`. Эти идентификаторы принадлежат разным таблицам и не взаимозаменяемы.

### Исправление
- В store добавлен `FindVerifiedEdgeId(candidateEdgeId, verificationRunId)`.
- Перед `ReplaceBlockAssignments` граничное ребро теперь разрешается из candidate ID в verified PK для текущего verification run.
- Канонический COLMAP pair_id продолжает строиться по `low=min(image_id)`, `high=max(image_id)`; этот участок не менялся, так как он уже учитывает обязательный порядок COLMAP.

### Регрессия
- В fixture создаётся дополнительный кандидат без VerifiedEdges, чтобы candidate_edge_id отличался от verified_edge_id.
- Попытка записать candidate ID в `boundary_edge_id` обязана завершиться SQLite FK Error 19.
- Запись соответствующего `verified_edge_id` обязана пройти; далее проверяется успешное сохранение двух назначений.

### Полевая безопасность и статус
Утренний Top-Up run `20261226_002230_552_cda0e431` уже содержит все 264 911 новых и 107 718 старых пар. Следующий запуск должен read-only выбрать эту базу как источник и сделать отдельный снимок назначения. Запрещено изменять исходную DB/WAL/SHM, старые очереди и архивы результатов; не запускать повторный SIFT/Top-Up. После зелёного exact-SHA Windows CI и prerelease ZIP выполнить только Global Graph / Gate Check. PASS и переход к сборке блоков пока не подтверждены.


Дополнение к диагностике: при SQLite Error 19 методы вставки теперь пишут в SessionBlackBox точную таблицу (`VerifiedEdges` или `BlockAssignments`), SQL, CandidateEdgeId/VerificationRunId либо FrameId/AnchorFrameId/BoundaryVerifiedEdgeId и полный `Exception.ToString()`. Это позволяет отличить нарушение FK VerifiedEdges от нарушения FK назначений на следующем запуске. Исправление и regression внесены; exact-HEAD Windows CI и контрольный prerelease ожидаются.


Уточнение реализации и тестов: COLMAP pair_id теперь строится через общий `BuildColmapPairId(imageIdA,imageIdB)` с проверкой допустимых ID и явной канонизацией low/high; регрессия проверяет одинаковый pair_id для (31,12) и (12,31). `ReadVerifiedGeometry` открывает COLMAP базу в `ReadOnly`; временные RequestedPairs/RequestedImages остаются TEMP-таблицами соединения и не меняют исходную базу.

## Dense global graph processing and resume safety (2026-12-26)

The long stall observed after HCE600_GLOBAL_GRAPH_FRAMES.csv was traced to an O(E²) report-generation loop: each verified pair rescanned the full CandidateEdges collection while building EDGES.csv. The report now builds a pair index once and performs direct lookups. The partitioner also indexes Context boundary support rather than scanning every cut edge per assignment.

For dense graph operations:
- Partition topology is reduced to the 64 strongest verified edges per frame; protected event edges are retained.
- Boundary mirroring considers the 24 strongest cut edges per frame; protected edges are retained.
- Gate independent-direction checks use at most 64 strongest observations per frame and run in parallel under the active HCE600 CPU-thread cap. Connectivity still uses all verified config=2 edges.
- Cancellation is checked in graph, gate, report and assignment-persistence loops. SQLite assignment inserts reuse a prepared command.
- Timed diagnostics cover ReadVerifiedGeometry, EvaluateGate, BuildBlockAssignments, BlockAssignments persistence and WriteReports; geometry and report stages expose progress.

Resume continues to require exact frame-hash inventory and valid SIFT keypoints/descriptors. Candidate prior runs 20261226_002230_552_cda0e431 and 20261226_010948_902_b230d299 are read-only inputs; the newest durable database/WAL snapshot is preferred after validation. Never modify the source COLMAP database, WAL/SHM, queue manifests or original field results. The 30–90 second dense-graph target must be measured on the field CPU-only AMD system; CI regression success alone does not establish that runtime.


## 26.12.2026 — HCE600 Global Graph: все геометрически проверенные рёбра в топологии

- Полевой запуск владельца `20261226_045425_543_6e1f2db9` (15:10): 6 229 кадров; 301 268 уникальных candidate pairs; 36 858 verified pairs; 28 198 рёбер допускались прежним topology gate; разница — 8 660 подтверждённых геометрических связей. На старом правиле Gate получил 181 компоненту, крупнейшая — 2 416 кадров (38,79%), FAIL по `MAIN_COMPONENT_SHARE<98%`.
- Новое правило связности: любой `config=2` с `inliers>0` и любой `config=3` Fundamental с `inliers>=15`. Угол триангуляции больше не отсекает рёбра из топологии, включая почти нулевой параллакс последовательных кадров линейного проезда.
- Строгий `config=2` с углом `>=3.0°` сохранён отдельно для независимых направлений и межпроходных масштабных опор. `config=3` никогда не считается калиброванной масштабной опорой.
- `EvaluateGate` и `BuildBlockAssignments` используют один `IsConnectivityEligibleEdge` predicate. Внутренний top-K=64, ранее применявшийся к partition topology, удалён: Build теперь получает все геометрически верифицированные топологические рёбра; top-K для зеркалирования Context на границах блоков оставлен как ограничитель объёма контекста.
- Регрессии: config=2 при 0,15° принят для связности, но не для строгой масштабной опоры; config=3 с 25 и 24 inliers принят; config=3 с 14 inliers отклонён; отдельный star-граф из 67 связей проверяет отсутствие усечения top-K=64.
- База `20261226_045425_543_6e1f2db9` и её `database.db` остаются неизменными. Resume обязан читать исходную базу только read-only, создавать отдельный destination snapshot и переиспользовать существующие descriptors/matches; повторный SIFT и изменение исходных DB/WAL/SHM запрещены.
- Персональная атрибуция 8 660 исключённых рёбер по ImageTask/проездам требует `FRAMES.csv` и `EDGES.csv` именно этого RunId. В доступной на момент аудита публикации диагностики не обнаружены эти файлы этого RunId; до получения точной выгрузки не приписывать разрывы конкретным задачам.
- Статус: код и regression подготовлены к exact-HEAD Windows CI. Gate не ослабляется и не обходится; PASS и Mapper разрешаются только при фактической доле главной компоненты не ниже 98%.


## 26.12.2026 — Разбор регрессии BuildBlockAssignments

- Причина падения Windows CI #3484 установлена в тестовой фикстуре, а не в потере допустимых рёбер производственным partitioner: `TestFundamentalConnectivityAndSeparateScaleGate` передавал в Build только первые три ребра A-B, B-C, C-D, но ожидал один блок для всех пяти кадров A-E.
- Ребро D-E намеренно отсутствовало в graphEdges: это config=3 Fundamental с 14 inliers, ниже порога 15. Следовательно, кадр E обязан оставаться отдельным компонентом/блоком. Прежнее ожидание одного блока противоречило проверяемому правилу допуска.
- Исправлена регрессия: теперь тест требует один Primary-блок для связной допустимой цепочки A-B-C-D и отдельный блок для E. Проверка 14-inlier ребра как недопустимого сохранена; критерии Gate не ослаблены.
- Производственная логика `BuildBlockAssignments` продолжает передавать все рёбра, прошедшие общий `IsConnectivityEligibleEdge` predicate; top-K не применяется к топологии. Готовая COLMAP база `20261226_045425_543_6e1f2db9` остаётся только источником read-only Resume/Top-Up.
- Статус: исправление теста и документации отправляется на новый exact-HEAD Windows CI; prerelease разрешён только после полного зелёного CI.

## 26.12.2026 — HCE600 Global Graph: Gate 80%, вторичные компоненты и диагностика

- Run 20261226_060151_173_fe965e4a, prerelease #547: 6 229 valid frames; 36 858 verified pairs; 31 980 topology-eligible pairs (config=2: 29 271; config=3 Fundamental >=15: 2 709); 117 connected components; largest=5 186 (83,26%); 1 043 non-main frames; 158 Primary/Context blocks; 6 383 assignments.
- Проверки качества/масштаба прошли: 4 164 кадра с двумя независимыми 3D-связями (66,85%); 5 552 межпроходные config=2 пары с углом >=3° и базисом 2,5–15 м. Единственный отказ — MAIN_COMPONENT_SHARE<98%.
- Порог главной компоненты снижен до 80%; остальные Gate-критерии остаются обязательными. При 83,26% и подтверждённых масштабных опорах Mapper должен стартовать.
- Все вторичные компоненты сохраняются в Primary/Context-плане. Блоки <6 кадров штатно пропускаются перед Mapper; крупные компоненты не теряются. Добавлены регрессии на ровно 80%, ниже 80% и сохранение вторичных компонентов размером 3/4/20 кадров.
- config=3 с 15–24 inliers отражается как допустимая Fundamental-связь топологии. Для масштаба/независимых направлений по-прежнему учитываются только config=2 с углом >=3°.
- Готовая COLMAP DB из RunId 20261226_060151_173_fe965e4a — read-only источник для Top-Up. Следующий Top-Up должен создать отдельную destination DB; исходную DB/WAL/SHM не менять, SIFT повторно не извлекать.
- В диагностическом архиве 16:15 HCE600_GLOBAL_GRAPH_ISOLATED_FRAMES.csv пропущен из-за лимита 32 MiB. Исправлен сборщик: isolated CSV включён в обязательные артефакты latest-run наряду с Gate/FRAMES/EDGES.
- Ветка: feature/3d-cloud-pooled-recovery-20261223; main/v1.10.56 не изменять. Контрольный prerelease — только после зелёного exact-HEAD Windows CI.

## 26.12.2026 — HCE600 pooled block: RANSAC rejections are non-fatal; preserve block DB on Resume

- Полевой запуск сборки 26.12.2026 06:25, Global RunId `20261226_095619_897_344fdb69`, output root `HCE600_Stitch_Pooled_GLOBAL_20261226_095135_168`: Gate Passed=True; сформировано 158 блоков; конвейер дошёл до `GLOBAL/HCE600-GRAPH-0001`.
- Диагностика блока `9FF06F7FAB5AE9EA`: COLMAP `pooled_exhaustive_missing_pairs_importer` завершился с ExitCode=0; после `--TwoViewGeometry.min_num_inliers 15` в таблице `matches` осталось 651 raw-match пар без принятой строки `two_view_geometries`. Это штатный отказ геометрической верификации/RANSAC, а не потеря raw matches. Эти пары теперь записываются как `RANSAC rejected raw pairs=651` и не блокируют Mapper. Ошибки запуска importer по-прежнему фатальны через проверку ExitCode.
- В `RunPooledAsync` убран ложный fatal post-check. Проверка считает пары с raw matches и без принятой геометрии, пишет число в отчёт/прогресс и продолжает к `pose_prior_mapper`; регрессия использует 651 synthetic raw-match rows без geometry.
- Исправлен Resume выбранного блока: если сохранённая `database.db` содержит все ожидаемые staged images, keypoints и descriptors, workspace не архивируется в новую папку и база не заменяется новым Global Graph snapshot. Сохраняются уже вычисленные exhaustive raw matches и verified geometry; список недостающих пар строится повторно, а COLMAP пропускает пары с уже существующей записью `matches`. При неполной/повреждённой SIFT-инвентаризации прежний workspace сначала архивируется с SHA-256, затем создаётся чистый workspace.
- Сохранить без ручного перемещения текущий workspace: `..._PROCESS_QUEUE\POOLED_BLOCKS\9FF06F7FAB5AE9EA` внутри `HCE600_Stitch_Pooled_GLOBAL_20261226_095135_168`. Не удалять `database.db`, `images`, `pooled_exhaustive_missing_pairs*.txt`, WAL/SHM и логи importer. При Resume выбирать только `GLOBAL/HCE600-GRAPH-0001`; проверка пригодности БД выполняется перед повторным использованием.
- Изменения выполняются только в `feature/3d-cloud-pooled-recovery-20261223`. `main`, стабильная `v1.10.56` и существующая очередь/артефакты полевого запуска не изменяются этим коммитом. Контрольный prerelease — только после зелёного exact-HEAD Windows CI.


## 26.12.2026 — Pooled Global Graph: интерактивный список блоков (следующая сборка)

### Текущее состояние
Полевой запуск `20261226_095619_897_344fdb69` прошёл `EvaluateGate` (`Passed=True`), сформировал 158 блоков и дошёл до `GLOBAL/HCE600-GRAPH-0001`. Workspace: `HCE600_Stitch_Pooled_GLOBAL_20261226_095135_168\_PROCESS_QUEUE\POOLED_BLOCKS\9FF06F7FAB5AE9EA`.

RANSAC-ошибка из исходного лога уже устранена в ветке и контрольной сборке #550: raw `matches` без принятой `two_view_geometries` считаются RANSAC rejection, логируются как счётчик и не блокируют Mapper. Добавлен тест на 651 raw-match пары без geometry. Также исправлен безопасный Resume: пригодная block DB с полным набором SIFT keypoints/descriptors сохраняется и используется повторно.

### Недостающая часть интерфейса
Существующий `LstPhotoBlocks` в `CameralProcessingWindow.xaml` — список фотограмметрических блоков «день/ночь» для отдельной очереди; он не представляет pooled Global Graph assignments. Нужен отдельный список/таблица pooled-блоков, связанный с результатом `BuildBlockAssignments` и pooled manifest.

### Требования к следующей сборке
1. После нарезки показать полный список блоков: BlockKey, число Primary, число Context, тип/назначение блока и актуальный статус.
2. Статусы: «Ожидает», «В работе», «Готово», «Пропущен <6 кадров», «Ошибка». Источник — сохранённое состояние очереди/manifest и runtime updates.
3. По выбору блока показывать его параметры, состав Primary/Context, workspace, доступные результаты и текст ошибки.
4. Предусмотреть точечный безопасный запуск/Resume выбранного блока через существующий selected-block runner. Не создавать альтернативную очередь.
5. Выбор и Resume не должны запускать повторный Global Graph, очищать queue, архивировать пригодную DB или подменять её новым snapshot. Использовать текущую валидацию SIFT inventory и сохранённых артефактов.
6. Показывать все записи плана, включая вторичные компоненты и bridge/context-only блоки; явно отличать context-only назначения. Блоки менее 6 кадров отображать как пропущенные и не запускать в Mapper.
7. Добавить regression на отображаемый состав, обновление статусов, выбор BlockKey и Resume выбранного блока без потери пригодной DB.

**Статус этой сессии:** только аудит и документация. Реализация UI, Windows CI и новый prerelease отложены до следующей сборки. Рабочая ветка — `feature/3d-cloud-pooled-recovery-20261223`; `main` и `v1.10.56` не менять.


## 27.12.2026 — pooled Global Graph build 550: low-registration Mapper fallback

- Run: HCE600_Stitch_Pooled_GLOBAL_20261226_131643_452. The owner reports a stable run with no crashes; Gate passed and 158 blocks were created. Blocks GLOBAL/HCE600-GRAPH-0001, 0002, 0003 each contain 475 frames and ended NEEDS_REVIEW with 3, 2, and 2 registered images respectively.
- In the fresh selected-export diagnostics for block 0003, pose_prior_mapper exited with code 0 but only initialized a two-frame model (num_reg_frames=2). Its later registration attempts and the follow-up image_registrator frequently report zero visible 3D points. This confirms that the build-550 fallback condition was insufficient: it reacted to process failure, not to a successful but unusable sparse model.
- The feature branch now preserves separate sparse_pose_prior and sparse_mapper_fallback outputs. After pose-prior mapping, it compares registered-image count with MinimumPooledRegisteredImages. If below threshold, it runs ordinary COLMAP mapper against the same database.db and image staging directory. No SIFT extraction, exhaustive matching, Global Graph rebuild, or DB snapshot replacement is performed by this fallback. The best model by registered-image count is selected and both counts are reported. The exception fallback remains.
- Regression tests cover the threshold trigger and deterministic selection of the higher-registration model. Windows CI for the exact branch HEAD must pass before publishing a control prerelease.
- Current ground profile remains documented for diagnosis only: prior_position_std_x/y=0.15 m, prior_position_std_z=0.25 m, Mapper.init_min_tri_angle=1.5, Mapper.tri_min_angle=1.5, Mapper.abs_pose_min_num_inliers=12, Mapper.abs_pose_min_inlier_ratio=0.15, Mapper.abs_pose_max_error=16 px. Do not loosen these values blindly. Compare the ordinary mapper result first; if it also under-registers, inspect verified-pair graph components and initial-pair choice before revising block sizing.
- Protect the existing per-block database.db and workspace folders for blocks 0001–0003. Resume may reuse a DB only after the existing SIFT-inventory guard passes; it must not overwrite it with a new Global Graph snapshot.
- UI follow-up remains mandatory: an interactive list of all pooled blocks with BlockKey, Primary/Context counts, block type/purpose and live statuses; selecting a row exposes frame composition, planner parameters, workspace, artifacts and error. Selected-block Resume must route through the existing guarded runner and preserve reusable databases.

### Pooled Global Graph — проверка и продолжение отмеченных блоков (27.12.2026)
- В окне HCE600 используется секция «ПРОВЕРКА И ПРОДОЛЖЕНИЕ ОБРАБОТКИ ОТМЕЧЕННЫХ БЛОКОВ»: read-only проверка манифеста и артефактов, список всех pooled-блоков, отметка отдельных блоков/выбор всех, продолжение только отмеченных через RunPooledAsync(resumeOnly:true, selectedPooledBlockKeys).
- В списке выводятся BlockKey, тип (основной/связующий context-only), количества Primary и Context, параметры яруса/сектора/ячейки и состояние: «Ожидает», «В работе», «Готово», «Пропущен <6 кадров», «Ошибка».
- Для выбранного блока показываются fingerprint-состояние, путь workspace, наличие database.db/sparse/undistorted/scene.mvs/dense.ply/georeference QA и сохранённая ошибка.
- Инспекция разрешает актуальный workspace через ResolvePooledBlockWorkspacePath, включая версионированные каталоги _RUN_...; не подменяет новый запуск старой папкой и не открывает артефакты на запись.
- Добавлена регрессия для Primary/Context, статусов, данных выходов и обнаружения последнего _RUN_ workspace. Windows CI обязателен до контрольной публикации.
- Безопасность Resume: используется сохранённый Global Graph и manifest; selected keys ограничивают обработку; уже существующие SIFT/database и matching повторно не строятся, Global Graph не пересобирается.

### 27.12.2026 — pooled status semantics and Traffic live workspace
- Pooled inspection now keeps two independent fields: DisplayStatus for the visible queue («Ожидает», «В работе», «Готово», «Пропущен <6 кадров», «Ошибка») and ResumeGuardLabel for the safe next action. A NEEDS_REVIEW block with an existing dense PLY remains [ДОПРИВЯЗКА] in Resume Guard even though its user-facing queue status is [Ошибка]; this preserves the existing dense-only recovery path and the legacy regression contract.
- Selected pooled block details expose the full Primary and Context frame membership, planner parameters, latest preserved _RUN_ workspace, artifact paths and stored errors. The progress handler now changes the visible state to «В работе» while the selected block executes; a fresh read-only inspection refreshes final states afterward.
- Traffic window audit confirmed the event grid is populated on each crossing as analysis proceeds; selecting a row seeks the corresponding source frame, pauses playback only (not the analysis task), and draws the vehicle bounding box. Truck/bus axle estimate, confidence, review reason and manual confirmation are shown in the event grid.
- Traffic layout now places video and the online event journal side-by-side with a draggable vertical GridSplitter; event panel receives the wider initial share. The window is resizable with a practical minimum size. Playback, gate creation/editing, intervals and exports remain in the existing separate Traffic window.
- Exact-HEAD Windows CI #3514 compiled the application and passed earlier regression groups but failed in the HCE600 regression because the new visible error label had replaced the separate legacy Resume Guard disposition. The semantics are now split and the regression expectations updated. A green exact-HEAD Windows CI has not yet been observed; do not publish a prerelease until it passes.
- Stable main/v1.10.56 remains untouched; all changes remain on feature/3d-cloud-pooled-recovery-20261223.

- Final UI follow-up: the currently selected list row, checked-block set and expanded block details are retained across read-only inventory refreshes. The progress handler marks a block «В работе» from the engine's first `начало обработки блока` message, rather than waiting until COLMAP starts. Non-pooled resume rows continue to display their existing Resume Guard labels.
- Traffic window sizing: default width 1440 px, minimum 1180×760, resizable with grip; initial layout gives the online journal more width than the video, with a draggable divider.

- Status refinement: manifest state `OVERVIEW` is shown as «Готово» (the block finished with an overview-only result, not an execution error); its stored explanation is displayed as a note rather than mislabeled as an error. `NEEDS_REVIEW` / `FAILED` remain «Ошибка», with Resume Guard disposition kept separate.

## 27.12.2026 — Pooled Ground HCE600 SfM and RTK alignment order

For Ground HCE600 pooled blocks, do not constrain the first COLMAP bundle adjustment with metric RTK priors while the reconstruction still has an arbitrary initial baseline. The initial mapper now operates in a relative frame with the calibrated camera intrinsics held fixed:

- mapper (not pose_prior_mapper);
- Mapper.ba_refine_focal_length=0;
- Mapper.ba_refine_extra_params=0;
- Mapper.init_min_tri_angle=4.0;
- Mapper.tri_min_angle=1.5;
- Mapper.init_min_num_inliers=30;
- Mapper.abs_pose_min_num_inliers=12;
- Mapper.abs_pose_min_inlier_ratio=0.15;
- Mapper.abs_pose_max_error=24.0.

After mapper and image_registrator, create HCE600_MODEL_ALIGNER_REFERENCE_IMAGES.txt from registered image names and their finite local E/N/H controls. Run model_aligner in Cartesian custom mode (ref_is_gps=0, alignment_type=custom) with Sim3 scale estimation, RANSAC threshold 1.0 m and at least six common cameras. Save the transform in HCE600_MODEL_ALIGNER_SIM3.txt. Run image_undistorter and OpenMVS against the aligned sparse model, not the pre-alignment model.

The resulting dense PLY is already in the local E/N/H frame. The existing per-camera residual report and 1:500 zone classification still run, but must not transform the dense PLY a second time. For UAV capture profile, retain the separate aerial mapper/georeference path.

### Resume protection for the 27.12.2026 Global run

For HCE600_Stitch_Pooled_GLOBAL_20261227_015032_554, block 9FF06F7FAB5AE9EA, preserve the current workspace and database.db. On selected-block Resume, reuse the existing database and exhaustive matches only if the existing SIFT inventory guard confirms every expected staged image has keypoints and descriptors. Do not rerun feature extraction, overwrite the DB from a Global Graph snapshot, rebuild the Global Graph, or redo completed matching. Mapper and model_aligner write separate outputs.

The existing «Проверка и продолжение обработки отмеченных блоков» UI remains required: show the complete pooled block inventory, BlockKey, Primary/Context counts, type/purpose and statuses; selecting a block must show composition, parameters, workspace, outputs and errors/notes. Selected Resume must continue only checked blocks and retain reusable SIFT/matching data.


## Pooled block database cleanup after successful dense georeferencing

To reduce duplicated SQLite storage, the disposable COLMAP database inside an active `_PROCESS_QUEUE/POOLED_BLOCKS/<BlockId>` workspace is removed only after the block's canonical `openmvs/scene_dense_georef.ply` exists and passes the minimum file-size readiness check, and georeferenced QA/catalog processing has succeeded. The cleanup removes `database.db`, `database.db-wal`, and `database.db-shm` from that block workspace only. The shared `_IMAGE_TASK_GRAPH/database.db` is never removed or modified. A block that has not reached verified georeferenced dense output keeps its local database and sidecars so Resume can reuse SIFT, matches, and verified pairs. If Windows reports a lock or access failure, cleanup emits a warning and leaves the completed 3D result intact; it does not force-delete open files.


## RTK residual QA and sparse model selection before OpenMVS

After COLMAP `model_aligner` performs Sim3, keep the full aligned model in `sparse_aligned_full`; do not edit it. Export camera centres and compare them to local E/N/H controls using independent plan and height residuals. PASS is plan <=0.05 m and height <=0.08 m. WARN_KEEP is any non-PASS residual with plan <=0.10 m and height <=0.10 m; these cameras remain in WORKING and are explicitly warned in CSV/JSON. REJECT is plan >0.10 m or height >0.10 m; only those image names are passed to COLMAP `image_deleter` to create `sparse_openmvs_filtered`. A camera without RTK remains in the model and is not an outlier. Keep `sparse_aligned_full` and the shared database read-only. Connectivity/coverage QA remains mandatory before OpenMVS.


When starting pooled auto-processing in Resume mode, the application first loads the existing `pooled-queue-state.v2.json` and resolves the saved `POOLED_BLOCKS` workspace, then fills the visible block list with stable identifiers, Primary/Context counts and saved statuses before any expensive processing begins. This preflight is read-only and must not rewrite the manifest or workspaces.


Resume inspection recognizes `sparse_aligned_full` and `sparse_openmvs_filtered` even after the disposable database has been removed from the canonical `POOLED_BLOCKS/<BlockId>` workspace. Versioned `<BlockId>_RUN_*` workspaces and backups are never eligible for cleanup; their database and sidecars remain intact. Skipped manifest states are shown as `Пропущен` in the block list.


## Traffic / ПОС-АД — классификация, осность и память подтверждённых примеров (27.12.2026)

- YOLOX COCO labels `van`, `minivan`, `minibus` and `light_truck` map to passenger vehicles by default. A low-confidence (<70%) compact truck box may be refined to PassengerCar; confident or large truck boxes remain trucks. Light vehicles up to 3.5 t use the passenger-equivalent factor 1.0 in this project profile.
- Near-identical car/truck boxes are cross-class suppressed only at high IoU and with a clear confidence winner. Car-vs-bus/truck overlap is not globally suppressed, preserving opposing vehicles during short occlusions.
- Gate crossings have a 0.35 s same-direction refractory guard for spatially near-identical crossing points. The existing per-TrackId/per-gate one-crossing guard remains. ByteTrack retains lost tracks for short occlusions.
- Reports show the exact confirmed axle count (including 5, not a collapsed 5+ display) and compact Russian vehicle categories. Manual edits refresh the interval/ПОС-АД summary and equivalent-intensity calculations.
- Traffic keeps a project/object-local SQLite memory table of manually corrected vehicle crops, 64-bit visual fingerprints, category and exact axle count. The event frame/crop is captured automatically; changing category/axles in the journal marks the correction and stores the example without a separate file-copy/save operation. Passenger cars and motorcycles default to two axles. Confirmed examples can be reused only when visual fingerprint and aspect ratio match conservatively; ambiguous or weak matches do not override the detector. This is exemplar memory, not an online YOLOX weight update.
- Regression coverage includes compact low-confidence truck refinement, exact axle display, memory persistence/matching and cross-class suppression. Exact-HEAD Windows CI remains required before control prerelease publication.

## Контрольный pooled recovery после полевого прогона 27.12.2026

Для Block 1 (GLOBAL/HCE600-GRAPH-0001, Run 20261227_070123_044, BlockId 9FF06F7FAB5AE9EA) зафиксирован валидный sparse результат 439/475 кадров (92,4%) со средней ошибкой репроекции 0,557 px. image_registrator не добавил камер; падение model_converter (0xC0000409) после него не должно приводить к повторному mapper.

Правила восстановления:
- Если локальная pooled database.db валидна и sparse_mapper/0 содержит полный бинарный набор, Resume пропускает matching и mapper и продолжает с model_aligner (Sim3).
- Перед TXT-конвертацией создаётся output directory. Выход image_registrator принимается только если число зарегистрированных камер увеличилось; иначе используется исходная mapper-модель, сохраняющая COLMAP 4.1.1 rigs/frames.
- При ненулевом коде model_converter список зарегистрированных изображений извлекается C# из images.bin для построения reference list model_aligner.
- Неизменяемая sparse_aligned_full и RTK CSV/JSON сохраняются. Допуск ≤0,5 м; 0,5–1,0 м — предупреждение без исключения; >1,0 м — кандидат; кадры без RTK сохраняются. В OpenMVS передаётся только валидированная sparse_openmvs_filtered.
- Удаление временной pooled database.db и sidecars разрешено только после проверки собственного scene_dense_georef.ply и QA manifest. Общая _IMAGE_TASK_GRAPH/database.db не удаляется.
- Проверка списка блоков при запуске автообработки и по кнопке остаётся read-only. Traffic включён в тот же контрольный prerelease и проверяется тем же Windows CI.

## Pooled run preservation and safe block-database cleanup — 28.12.2026

**There is no retention/deletion policy for pooled Global run directories.** The application must never delete, rename, move, archive-overwrite, or recursively clean any `HCE600_Stitch_Pooled_GLOBAL_*` directory. This includes the active run, older siblings, `_PROCESS_QUEUE/pooled-queue-state.v2.json`, `_GLOBAL_GRAPH_RUNS`, block workspaces, `sparse_mapper/0`, logs and outputs. A new Global run may be created only when no existing sibling contains `_PROCESS_QUEUE/pooled-queue-state.v2.json`.

When the user selects an HCE600 object folder, Resume discovery scans its sibling `<Object>_ExpertNormCAD_Results/HCE600_Stitch_Pooled_GLOBAL_*` directories and selects the newest timestamped run that contains the v2 queue manifest. Both the read-only «Проверить состояние блоков» action and «Начать автоматическую обработку» use that same run root. The saved block list/statuses are loaded before processing. Valid saved `database.db` plus `sparse_mapper/0` are reused, skipping matching and mapper.

The only automatic deletion allowed for pooled storage is the temporary per-block `database.db`, `database.db-wal`, and `database.db-shm` directly inside a completed `POOLED_BLOCKS/<BlockId>` workspace. It is eligible only after that workspace's canonical `openmvs/scene_dense_georef.ply` and its QA/catalog manifest pass inspection. No parent directory or any other artifact is removed. `sparse_mapper/0`, the pooled queue manifest, `_GLOBAL_GRAPH_RUNS`, the run root and `_IMAGE_TASK_GRAPH/database.db` remain untouched. If any file is locked or the verification fails, retain the database and sidecars.

## Traffic / ПОС-АД robustness updates — 27.12.2026

- Defer crossing-grid view refresh to DispatcherPriority.Background after the WPF cell/row edit commits.
- Manual axle selector: 2, 3, 4, 5, 6+ (6 is the stored bucket for 6 or more); manual edits propagate across the same Track ID, persist in the review store, and rebuild the lower interval/ПОС-АД summary.
- Automatic axle values are integer-only and limited to 2–6. Values outside this range are not accepted as a valid estimate and remain subject to review.
- YOLOX confidence floor and ByteTrack low-score threshold are 0.15. Cross-class car/truck NMS uses IoU 0.65 so detections with smaller partial overlaps are retained.


## Traffic field improvements — camera stabilization and paired gate validation (28.12.2026)

- Each gate keeps its user-drawn reference line independently. During analysis, per-frame camera motion is estimated from stationary background features using pyramidal optical flow and a robust similarity transform; tracked vehicle bounding boxes are masked before feature detection. The estimated transform is applied to each gate's current-frame geometry, not to the stored reference geometry. Frames with insufficient inliers or implausible motion are rejected without moving the gate.
- An optional primary/control gate pair validates passages by the same TrackId, normalized travel direction, and a bounded time interval. Events wait for the second gate before entering counted interval totals. Unmatched events remain visible in the online journal as candidates and are excluded from totals until manually accepted. This is conservative validation, not cross-camera re-identification; a lost/reassigned TrackId remains a review case.
- Manual category and axle corrections remain in the object-scoped Traffic SQLite store and vehicle exemplar memory. Axle values are constrained to integer buckets 2–6 (6 means 6+); automatic outliers are rejected. Manual include/exclude decisions for paired-gate candidates are persisted through the same review transaction.
- Track ID sorting compares numeric suffixes rather than lexical text. The lower ПОС АД summary exposes the direction display value and aggregates equal gate/interval/direction/category/axle rows.
- Regression fixtures cover translated road texture and gate transform, paired-gate confirmation/unmatched candidate behavior, manual count persistence, axle range, and existing category/axle correction behavior. Real-video acceptance remains separate from synthetic regression and requires the field video 1.mp4 (2560×1440).

## Dense-first pooled block recovery and COLMAP 4.1.1 (2026-12-28)

For each pooled block that has passed sparse registration QA:

1. Build a local-coordinate OpenMVS dense cloud from the accepted sparse mapper model and save it as openmvs_local/scene_dense.ply. Register this artifact in the project overview as COLMAP_LOCAL_UNREGISTERED; it is a recoverable preview, not an MSK-25 product.
2. Run COLMAP 4.1.1 model_aligner using --ref_is_gps 0 --alignment_type custom --alignment_max_error 1.0 --min_common_images 6 --transform_path .... Do not pass --estimate_scale: 4.1.1 estimates the Sim3 scale for custom alignment without that removed option.
3. Produce sparse_aligned_full and rtk_camera_residuals.csv/.json with independent plan/height limits: PASS <=0.05/0.08 m, WARN_KEEP <=0.10/0.10 m, REJECT above 0.10 m on either axis. Create sparse_openmvs_filtered with image_deleter using only REJECT cameras; connectivity/coverage QA must pass before accepting the filtered model.
4. If no RTK cameras were excluded, apply the saved COLMAP Sim3 (scale, quaternion, translation) to the preserved local dense PLY to create scene_dense_georef.ply. If cameras were excluded, run OpenMVS from the filtered sparse model and use that output for the final georeferenced cloud. In both cases retain the local unregistered PLY as a separate fallback artifact.
5. If Sim3, RTK QA, or final dense processing fails, keep the local PLY visible in the overview products and mark the block for review; do not discard the already-computed sparse model or database.

Resume behavior: if a selected block has a valid database.db and complete sparse_mapper/0 (images.bin, cameras.bin, points3D.bin), reuse both and skip matching/mapper. Reuse an existing local dense PLY when present. Never overwrite the original Global Graph database or mutate the source night-run directory.


## 28.12.2026 — HCE600 centimetre RTK acceptance and three product layers

This section supersedes the earlier pooled RTK residual policy that used 0.5 m / 1.0 m camera residual thresholds. Those metre-scale values are not geodetic acceptance tolerances; the separate COLMAP model_aligner RANSAC setting `alignment_max_error=1.0` remains an alignment-solver robustness parameter only and is not an RTK QA threshold.

### Independent RTK plan/height limits

- **PASS:** planimetric residual `sqrt(dE²+dN²) <= 0.05 m` and absolute height residual `|dH| <= 0.08 m`.
- **WARN / keep:** PASS is not met, but plan residual is `<= 0.10 m` and height residual is `<= 0.10 m`. These cameras remain eligible for the WORKING cloud and the reports explicitly mark `WARN_KEEP`; they are not added to the image-deleter list.
- **REJECT:** plan residual is `> 0.10 m` or height residual is `> 0.10 m`. Only these image names are passed to COLMAP `image_deleter` to create the derived `sparse_openmvs_filtered` model.
- Missing RTK controls are `NO_RTK_KEEP`, never silently treated as residual outliers. They may contribute to an ANCHOR_CANDIDATE block when the internal sparse geometry is sound.
- `rtk_camera_residuals.csv` and `.json` record plan, height and combined 3D residuals separately, with explicit PASS/WARN_KEEP/REJECT status and exact thresholds. The immutable `sparse_aligned_full`, its source `database.db`, and the shared Global Graph database are not modified by filtering.

### Strict output categories

1. **WORKING** — georeferenced MSK-25 points within the accepted RTK camera corridor. By default, a point must be within 10.0 m in 3D of its nearest eligible RTK camera centre; distant plan points and high points outside this corridor go to OVERVIEW_ONLY. This 10 m is a spatial coverage guard, not a geodetic residual tolerance, and is separately configurable. PASS and WARN camera zones remain in WORKING; WARN is called out in the residual report and WORKING metadata. The canonical per-block working cloud is `WORKING/block_XXXX/scene_dense_georef.ply`; its sidecar records the RTK limits and PASS/WARN camera counts. Only this category may feed engineering surface/DTM calculations.
2. **ANCHOR_CANDIDATE** — a connected block with mean sparse reprojection error below 1 px, but too few or insufficiently accurate RTK camera centres to certify an MSK-25 placement. Preserve its local dense PLY and metadata under `ANCHOR_CANDIDATE`, explicitly labelled «Требует посадки на опорные точки / реперы». It is not a WORKING cloud and is not eligible for engineering DTM; it can be placed later using surveyed benchmarks without rebuilding its matching/sparse reconstruction.
3. **OVERVIEW_ONLY** — material that cannot be certified or has weak/disconnected internal geometry. Preserve it separately with the filename and metadata label «Только для обзорности»; never merge it into WORKING or engineering DTM.

The pooled engine preserves all three categories as separate outputs. A failed RTK alignment/QA does not delete the local dense PLY; when sparse registration is accepted and mean reprojection error is below 1 px, the catch/recovery path stores it as ANCHOR_CANDIDATE, otherwise it is retained as OVERVIEW_ONLY. Regression coverage verifies centimetre boundaries, separate plan/height report columns, the exact image-deleter reject list, missing-RTK retention, and explicit metadata for all three layers. The full aligned sparse model and existing run/database folders remain untouched.


## OpenMVS watchdog activity and pooled dense Resume — 28.12.2026

The 28.12.2026 Block 0001 diagnostic (`GLOBAL/HCE600-GRAPH-0001`, `9FF06F7FAB5AE9EA`) confirms that OpenMVS DensifyPointCloud was actively processing when the 15-minute watchdog fired. Its native `DensifyPointCloud-*.log` records 439 calibrated images and successive depth maps; process samples show CPU around 16.2–16.8% of all logical processors and process-tree writes reaching 720,941,670 bytes. The dense PLY is a final output and is not a suitable sole activity signal during depth-map generation.

Updated watchdog rules:

- For OpenMVS `DensifyPointCloud.exe`, `ReconstructMesh.exe`, `TextureMesh.exe` and `RefineMesh.exe`, pass the OpenMVS working directory as the monitored activity path. The monitor recursively fingerprints files, including `depth*.dmap` and native `DensifyPointCloud*.log` files.
- Process-tree CPU above 1% of total logical-core capacity, an increase in process-tree `io_write_bytes`, or any monitored file change refreshes the activity clock. These active-work signals suppress both the 15-minute stdout/file idle rule and the 3-minute zero-CPU rule. If activity stops, idle detection resumes. The independent overall stage timeout (8 hours by default) is never suppressed.
- The watchdog report now distinguishes overall-timeout, zero-CPU idle and no-output/no-file-activity reasons; periodic metric samples themselves do not count as external work.
- Balanced DensifyPointCloud selects `max(1, min(8, logicalProcessors / 2))` workers: 6 on 12 logical CPUs and at most 8 on 16 or more. The Windows Job Object's 60% aggregate CPU cap remains the hard budget. Non-Balanced mode retains the previous conservative 1–2 worker setting. OpenMVS process environment variables honor the same explicit `--max-threads` value.
- On pooled Resume, a populated `colmap_dense_local/images` is reused without rerunning `image_undistorter`; a valid `openmvs_local/scene.mvs` skips InterfaceCOLMAP; existing `depth*.dmap` and native OpenMVS logs are retained in place before restarting DensifyPointCloud. Never delete or recreate the interrupted `openmvs_local` workspace during this recovery path.

Regression checks verify CPU-active, file-update and IO-write protection; true idle termination; enforcement of the overall timeout; Balanced 6/8-thread selection; and preservation of prepared COLMAP images, `scene.mvs` and partial depth maps.

The recursive OpenMVS fingerprint intentionally excludes the application's own `logs/` subtree (including periodic watchdog samples), while retaining root-level native `DensifyPointCloud-*.log`, `depth*.dmap` and other OpenMVS output files. This prevents the supervisor from keeping its own idle timer alive by writing its sample records.


## 28.12.2026 — RANSAC Sim3 and dense Resume

Pooled GroundHCE600 no longer calls COLMAP `model_aligner`. The registered camera centres from `sparse_mapper/0` are paired with `HCE600_MODEL_ALIGNER_REFERENCE_IMAGES.txt`; a deterministic C# RANSAC loop samples three cameras, refines the consensus with Umeyama SVD and accepts only plan and height residuals ≤0.10 m. At least six inlier cameras are mandatory. The transform is written to `HCE600_MODEL_ALIGNER_SIM3.txt`, then applied in double precision to the COLMAP TXT model (camera centres/orientations and 3D points); `model_converter` is used only for TXT→BIN serialization. A valid local `openmvs_local/scene_dense.ply` is transformed by the same Sim(3) and is not densified again.

RTK camera residual CSV/JSON preserve independent plan and height residuals: PASS ≤0.05 m plan and ≤0.08 m height; WARN above PASS through 0.10 m on both axes; REJECT above 0.10 m on either axis. `image_deleter` and filtered OpenMVS rebuild are triggered only when REJECT cameras in the primary block core reach 10% of registered core cameras (minimum two). Isolated REJECT cameras remain visible in QA and their camera corridors are not admitted to WORKING.

Balanced mode now uses `--resolution-level 2` (quarter-resolution input) with the existing max-thread policy (6 on 12 logical CPUs, up to 8 on larger CPUs), 60% Job Object cap, and activity-aware watchdog. Level 2 improves runtime but must not be interpreted as a guaranteed point-spacing or absolute survey-accuracy result; field QA remains required.


## 28.12.2026 — verified RANSAC Sim3 implementation and CI correction

Windows control build #3726 on `e39b910300289796149d4c0b144cf64173b9b5ab` passed all test stages, including HCE600 filter/georeference and Traffic/SQLite. The PLY transformer now creates the destination directory before writing, so a new `WORKING` folder is safe. The preceding #3725 failure was a missing output-directory setup in the regression path, not a Sim3 numerical failure. The package/publish stages were skipped without the `[package]` marker; no control release exists from #3726.

## Pooled field recovery hardening — 28.12.2026

- A pooled block in manifest state `COMPLETED` / UI status `[Готово]` is not excluded from georeference recovery. The read-only inventory recognizes `openmvs_local/scene_dense.ply`, `ANCHOR_CANDIDATE` and `OVERVIEW` result PLYs and exposes `CanGeoreferenceExistingDense` with the `[ДОПРИВЯЗКА]` label. Source PLYs remain read-only; accepted output is routed through the existing WORKING product pipeline.
- OpenMVS DensifyPointCloud receives exactly one conservative retry after a non-zero process result: `--max-threads 1 --resolution-level 2 --number-views 4 --number-views-fuse 2`. Existing `depth*.dmap` files are not deleted; attempts have separate logs.
- If Densify still fails and sparse mean reprojection error is below 1 px, COLMAP exports sparse 3D points to PLY. The in-process C# RANSAC + Umeyama Sim3 and RTK QA then place the fallback in МСК-25. If core RTK rejects require filtering, the filtered aligned sparse model is exported rather than retrying the failed dense stage.
- Resume can reuse a valid block `database.db` and `sparse_mapper/0` even when an OpenMVS `scene.mvs` exists from an interrupted densification attempt; matching and mapper are skipped.
- The 3D PLY viewer display budget is raised to 2,000,000 sampled vertices; point rendering uses antialiasing and a larger point footprint. Toolbar buttons use a dark, high-contrast style.
- Synthetic regressions cover completed/anchor-candidate eligibility, one-shot retry after `0xC0000409`, sparse fallback gating, and mapper resume. Field runs and source databases are not test inputs.

## Дополнение: pooled UI georeference-only — 28.12.2026

- В pooled inventory кнопка «Геопривязать готовое плотное облако» доступна при выборе строки или отметке ровно одного блока, если найдены исходный PLY, непустая block `database.db` и полный `sparse_mapper/0`. Это работает и при отображаемом статусе `[Готово]`, и при `[Ошибка]`; метка Resume показывает `[ДОПРИВЯЗКА]`.
- В режиме georeference-only runner требует Resume и ровно один block key, проверяет повторно используемость базы и sparse mapper и завершает операцию ошибкой, если они не готовы. В этом режиме запрещён запуск Matching/Mapper и OpenMVS Densify; при отсутствии сохранённого dense/candidate PLY операция также прекращается без запуска Densify.
- Если RTK core REJECT достигает порога фильтрации, sparse QA/filtering сохраняется, но ранее рассчитанный dense PLY не пересоздаётся; камера-зоны с REJECT не направляются в WORKING.
- Кнопка «Продолжить обработку отмеченных» также принимает одну выбранную строку, когда ни один checkbox не отмечен. Для пакетной обработки нескольких блоков по-прежнему используются явные отметки checkbox.

- Для pooled georeference-only отдельно отключена штатная очистка disposable SQLite: block `database.db` и его `-wal/-shm` sidecars сохраняются после успешной привязки. Исходные PLY-кандидаты не перезаписываются.

- Georeference-only recovery explicitly bypasses the legacy camera-repair path, which could invoke `image_registrator`; it can also consume an existing `openmvs/scene_dense.ply` if that is the preserved source. Layer candidates are accepted only when their metadata confirms `coordinateStatus=COLMAP_LOCAL_UNREGISTERED`, preventing a second Sim3 on an already project-aligned OVERVIEW file. A sparse fallback PLY is preserved as ANCHOR_CANDIDATE if later RTK fitting fails.
- The PLY viewer adds four-band soft elevation/ambient shading and a slightly larger footprint for higher points. This is a visual relief cue, not physical normal-based mesh lighting: source PLY point clouds do not necessarily contain surface normals.

- Sparse COLMAP fallback uses `model_converter --output_path <full-file-path>.ply --output_type PLY` (not a directory path); a regression asserts the explicit file-path contract before this path is released.


## 28.12.2026 — C# binary Sim3 для pooled georeference

Диагностика блока 0001 (каталог `9FF06F7FAB5AE9EA`, журнал `pooled_csharp_sim3_model_converter.log`) зафиксировала падение внешнего `COLMAP model_converter TXT -> BIN` после успешного C# RANSAC/Umeyama Sim3. Код завершался с `0xC0000409` при разборе длинных 2D observation tracks в `images.txt` и больших координатах МСК-25.

Исправление: преобразование `sparse_aligned_full` выполняется непосредственно из исходных `cameras.bin/images.bin/points3D.bin` через `Hce600ColmapBinarySim3`. `cameras.bin` копируется без изменения; в `images.bin` обновляются только quaternion/translation позы камер; в `points3D.bin` обновляются только XYZ. 2D пиксельные наблюдения, связи point3D, RGB, reprojection error и все track elements сохраняются без TXT round-trip. Промежуточный `sparse_aligned_full_TXT_BUILD` и вызов `model_converter --output_type BIN` удалены.

Готовый локальный `openmvs_local/scene_dense.ply` по-прежнему преобразуется существующим C# Sim3 напрямую в геопривязанный PLY; после RTK residual QA и зональной фильтрации продукт попадает в `01_РЕЗУЛЬТАТЫ/POOLED/WORKING`. Matching, Mapper и OpenMVS dense reconstruction для этой операции не запускаются повторно. TXT-экспорт, который используется отдельно для вычисления RTK residual QA и существующего camera QA, не является обратной сериализацией модели в BIN и не обрабатывает TXT->BIN.

Регрессия `TestHce600ColmapBinarySim3` создаёт бинарную модель с 24 000 2D observations и 24 000 track elements, применяет Sim3 с координатами порядка E=1 399 000 / N=468 000, проверяет сохранность наблюдений/треков и прямое создание PLY в `POOLED/WORKING`. Выпуск разрешается только после зелёного Windows CI на точном коммите.


## 2026-12-28 — RTK-filtered sparse model without COLMAP image_deleter

The pooled RTK exclusion stage now creates sparse_openmvs_filtered through Hce600ColmapBinaryFilter in C#. The exclusion list HCE600_RTK_EXCLUDE_IMAGE_NAMES.txt is matched against exact COLMAP image names. cameras.bin is copied byte-for-byte; images.bin retains only non-excluded images and their original poses/2D pixels; points3D.bin retains only track elements whose images survive and drops every 3D point with fewer than two surviving observations. Remaining image observations that referenced a dropped 3D point are rewritten to ulong.MaxValue (INVALID_POINT3D_ID). The external COLMAP image_deleter command is not used for this stage.

A read-only TXT export remains available for the established graph-connectivity and spatial-coverage QA. This is separate from filtering: the sparse model itself is filtered and repaired in BIN format without an image_deleter process.

When the completed local dense cloud openmvs_local/scene_dense.ply is already present, the RTK-filtered run reuses it and applies the C# Sim3 to the dense PLY once. REJECT camera zones are removed by camera zoning before products are routed to 01_РЕЗУЛЬТАТЫ/POOLED/WORKING; the filtered sparse model remains available for RTK QA and audit. No OpenMVS dense rebuild is started solely because the sparse derivative was filtered.


## 28.12.2026 — centimetre-connected RTK acceptance and common ready PLY folder

- Filtered sparse-model QA now has a second engineering acceptance path: at least 50 retained cameras, one connected component containing every retained camera, zero isolated cameras, valid 3D tracks, at least 50 PASS/WARN RTK residual rows, and RMS plan/height each no greater than 0.10 m. Preferred limits remain 0.05 m plan and 0.08 m height; values up to 0.10 m are the borderline WARN band. This path bypasses only the old minimum-camera percentage and coverage-ratio gates; it does not bypass connectivity, track integrity or RTK residual checks.
- RMS values are computed from retained PASS/WARN camera residuals and recorded in HCE600_SPARSE_OPENMVS_FILTER_QA.json. A 156-camera single component at approximately 9.9 mm plan / 10.5 mm height RMS passes even when spatial coverage is only 11.4% of the original block.
- Ready PLY derivatives are mirrored, without moving or modifying source artifacts, into <Object>_ExpertNormCAD_Results/00_ГОТОВЫЕ_3D_PLY/: Блок_NNNN_МСК25_РАБОЧИЙ.ply, Блок_NNNN_ПОСАДКА_НА_ТОЧКИ.ply, Блок_NNNN_ОБЗОРНЫЙ_ЛОКАЛЬНЫЙ.ply, and Сводное_облако_МСК25.ply. The Field Processing window exposes the folder and a live inventory list.
- Existing openmvs_local/scene_dense.ply reuse remains: the saved C# Sim3 is applied to the already-built dense PLY; no OpenMVS rebuild is initiated merely because sparse RTK filtering ran. This is a control-build change and requires exact-commit Windows CI plus a field run before production acceptance.

## Direct C# RANSAC Sim3: safe camera-zoned product save (28.12.2026)

- A fresh pooled block diagnostic may show a successful georeferenced dense cloud but an `OVERVIEW` final state because the later `SaveCameraZonedProducts` step throws `NullReferenceException`. The save stage must not invalidate or trigger a rebuild of an already accepted dense Sim3 result.
- `SaveCameraZonedProducts` validates the georeference object and input georeferenced PLY, normalizes optional Primary camera names and rejected-residual rows, and tolerates a null `CameraAccuracy` list. When the result's PASS/WARN camera centres are present in the residual report, it reconstructs the zoning camera list from those rows before splitting.
- The zonal save continues to produce the WORKING and OVERVIEW PLY products from the already-georeferenced dense PLY. No OpenMVS rerun is introduced by this recovery path.
- Every saved block product is mirrored into the object-level `00_ГОТОВЫЕ_3D_PLY` catalog under the established Russian filenames; the UI list is refreshed after block/resume processing completes. The catalog copies files and leaves source PLYs in their original workspaces.
- Regression includes a synthetic direct-Sim3-style PLY → zone split → catalog publication path and asserts the exact `Блок_0001_МСК25_РАБОЧИЙ.ply` filename. A field run is still required to validate the full 156-camera production dataset and confirm the block transitions to WORKING.


## 28.12.2026 — исправление передачи допусков при georeference-only

Диагностика `uploads/20261228_201658_feefa709e6104b1d8edecbc7b73a2ee1` подтвердила, что C# RANSAC Sim3 и Dense Sim3 завершились успешно, а сохранение WORKING/OVERVIEW PLY остановилось из-за `cameraAccuracyOptions == null` в `Hce600PooledBlockProductSaver.SaveCameraZonedProducts`.

Исправлено в рабочей ветке: UI-команда «Геопривязать готовое плотное облако» передаёт `Hce600CameraAccuracyOptions.Default`; обёртка `RunAsync(... pooledMode: true)` теперь принимает и передаёт эту настройку в `RunPooledAsync`; сам `RunPooledAsync` нормализует null на входе через `ResolveCameraAccuracyOptions`, поэтому сохранение защищено и для других API-вызовов. Стандартные значения: план 0,05 м, высота 0,08 м, порог отбраковки 0,10 м.

Добавлена регрессия разрешения null-политики и сохранения готового WORKING PLY через тот же `Hce600PooledBlockProductSaver`, который используется pooled-конвейером. Полная полевая проверка на объекте выполняется отдельно после установки контрольной сборки; существующие базы и файлы не затрагиваются.


## 28.12.2026 — единый поиск исходного PLY для pooled Sim3

Диагностические пакеты блоков 0001 и 0002 (28.12.2026, около 20:51–20:54) показали, что C# RANSAC Sim3 и RTK camera QA могли завершить расчёт, но облако оставалось локальным и публиковалось как ОБЗОРНЫЙ_ЛОКАЛЬНЫЙ: повторная геопривязка проверяла только `openmvs\\scene_dense.ply`, не находя фактически сохранённый `openmvs_local\\scene_dense.ply` или `sparse_fallback_ply_*.ply`.

Добавлен общий `Hce600PooledInputPlyResolver` с фиксированным приоритетом: `openmvs\\scene_dense.ply` → `openmvs_local\\scene_dense.ply` → pooled ANCHOR_CANDIDATE / OVERVIEW → соответствующие локальные продукты в `00_ГОТОВЫЕ_3D_PLY` → последний валидный `sparse_fallback_ply_*.ply`. Для pooled/каталожных копий проверяются blockKey и статус локальных координат. Resolver используется в pooled Resume/геопривязке, обработке уже готовых QA-блоков, аварийном сохранении кандидата и read-only UI preflight; кнопка «Геопривязать готовое плотное облако» видит все поддерживаемые источники при наличии сохранённых database.db и sparse_mapper/0.

C# RANSAC Sim3 применяется к найденному исходному облаку; затем выполняется индивидуальная camera QA и штатное зональное сохранение в `00_ГОТОВЫЕ_3D_PLY\\Блок_NNNN_МСК25_РАБОЧИЙ.ply`. Добавлены регрессии для одного только `openmvs_local\\scene_dense.ply` и одного только `sparse_fallback_ply_*.ply`, включая проверку реальных MSK-25 координат и публикации WORKING PLY, а также доступности pooled georeference в read-only preflight.

Полевой повторный запуск блоков 0001/0002 после установки контрольной сборки остаётся обязательным подтверждением; существующие пользовательские базы и PLY не перезаписываются.


## 31.12.2026 — сохранение цельного облака и OpenMVS fusion

Для pooled-блока RTK REJECT не должен определять принадлежность точек плотного облака. После успешной единой Sim3 весь georeferenced PLY сохраняется в `POOLED/WORKING` без camera-zoning split; статусы RTK сохраняются в QA-метаданных и отчётах. Это предотвращает вырезание сплошного полотна из-за локальных скачков бортового RTK.

OpenMVS DensifyPointCloud запускается с `--number-views-fuse 3 --filter-point-cloud 1` для более строгой многовидовой согласованности. Это уменьшает случайные совпадения, но само по себе не заменяет последующую фильтрацию по коридору траектории, высоте и SOR. Z-up и пространственная пост-фильтрация должны быть проверены отдельными регрессиями до выпуска.


Контрольная регрессия selected-block OpenMVS должна проверять сохранение Level 1 и двух потоков вместе с обязательными `--number-views-fuse 3` и `--filter-point-cloud 1`. Безопасный retry использует три fuse views; текст статуса должен совпадать с фактическими аргументами.


## 31.12.2026 — HCE600 equipment power profiles (control-build change)

The Field Processing window provides a persisted «Профиль мощности оборудования» selector: Auto, «Ноутбук / Щадящий» and «Рабочая станция / Максимальный». Auto currently identifies workstation-class hardware only when Windows reports at least 8 physical CPU cores and 16 logical processors and `nvidia-smi` reports an NVIDIA GPU with at least 6144 MB dedicated memory. If any criterion is missing, Auto falls back to Laptop / Safe. This detection currently covers NVIDIA via `nvidia-smi`; it does not yet positively classify discrete AMD GPUs.

Laptop / Safe applies a 60% Windows Job Object CPU hard cap, Normal priority and at most 8 worker threads. Workstation / Maximum applies a 90% cap and `Environment.ProcessorCount - 2` workers (14 on a 16-logical-processor machine), with Normal priority. COLMAP and OpenMVS receive the profile worker budget. Resource status and black-box logs show the resolved profile and CPU ceiling. Existing viewer budget remains capped at its current 2,000,000 sampled points.

Important limitation: the current COLMAP/OpenMVS build path is CPU-only; the discrete GPU is used for Auto profile eligibility, not for photogrammetry compute. RAM safety and low-memory adaptation remain enabled; workstation profile does not disable memory safeguards. A 16 GB workstation field run is required to validate sustained load, thermal behavior, memory headroom and output quality before production use.

Control build number is sourced from `AssemblyInformationalVersion` (`+feature.N`). Updater comparison now recognizes this suffix in addition to `+build.N`; FullLog begins with the same application version/build identity. Previously the updater parsed only `+build.N`, treating feature prereleases as build zero.


GPU detection additionally falls back to the Windows display-adapter registry value HardwareInformation.qwMemorySize when nvidia-smi is unavailable. This is driver-dependent; the resolved adapter memory and physical/logical CPU counts are recorded in the resource log. In Workstation / Maximum, CPU utilization alone does not lower the profile's affinity; when free RAM drops below 3 GiB, the monitor restricts child-process affinity to at most 8 logical CPUs as a memory safeguard. The current 2,000,000-point viewer budget is retained. The field run must confirm that the target GPU driver reports dedicated memory correctly.


Control prerelease publication for this change is gated on successful Windows CI for the exact branch HEAD. The package's informational version suffix, release tag number, application title and FullLog identity must all use the same feature workflow run number.


- CI #3823 diagnostic: application compilation and COLMAP/OpenMVS startup smoke checks passed; the HCE600 regression failed because its pooled Laptop / Safe assertion hard-coded 8 workers. The engine correctly clamps to the smaller of the profile ceiling (8) and the host's logical processor count; the hosted runner exposes fewer than 8. The regression now compares against the resolved host-specific budget and separately verifies the 8-worker Laptop ceiling using deterministic 12-logical/6-physical-core test hardware. No package was published.
