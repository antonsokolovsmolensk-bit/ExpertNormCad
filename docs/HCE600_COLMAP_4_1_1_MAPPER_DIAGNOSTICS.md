# HCE600 / COLMAP 4.1.1: диагностика Mapper и изолированной базы

Дата: 22.12.2026  
Диагностический пакет: [uploads/20261222_010819_eee62b4b](https://github.com/antonsokolovsmolensk-bit/ExpertNormCAD-Diagnostics/tree/main/uploads/20261222_010819_eee62b4b)  
Блок: `ImageTask\\Задача16\\block_0001`, 200 кадров, контрольная сборка 2531.

## Что установлено по фактическим артефактам

- `matching.log`: exhaustive CPU matching завершился за 18.895 минут.
- `mapper.log`: COLMAP загрузил 1 rig, 1 camera, **213 frames**, **200 images** (199 connected/loaded), 2 228 verified match pairs.
- В Mapper зафиксировано **209** предупреждений `Linear solver failure. Failed to compute a step: Eigen failure. Unable to perform dense Cholesky factorization.`
- Попытки регистрации видят как обычные 2D–3D observations, так и сотни/тысячи structure-less correspondences, но изображения не регистрируются; небольшие реконструкции отбрасываются как insufficient size.
- Сохранённые `images.bin` содержат 2 registered images; `points3D.bin` — 143 точки. `cameras.bin` описывает модель FULL_OPENCV 1600×1200 с 12 параметрами.
- `project.ini` показывает использованные настройки: `init_min_tri_angle=16`, `abs_pose_max_error=12`, `filter_max_reproj_error=4`, `ba_refine_focal_length=true`, `ba_refine_extra_params=true`. 16° — штатный COLMAP порог, который может быть чрезмерным для малой базы наземной съёмки.
- В диагностическом архиве нет самого SQLite `database.db` и отдельного `HCE600_SPARSE_MODEL_QA.json`; численный итог QA 2/200 получен из сообщения пользователя и бинарной sparse-модели. Поэтому исходные DB camera params и `prior_focal_length` нельзя считать непосредственно проверенными по этой копии. Sparse `cameras.bin` — результат Mapper, а не исходная таблица `cameras`. В нём присутствуют экстремальные FULL_OPENCV distortion coefficients (k1≈-4.17, k2≈-9.71, k3≈270.30, k4≈-4.12, k5≈-10.81, k6≈277.53) после неустойчивой оптимизации. Это согласуется с overfitting/плохой обусловленностью, но не доказывает исходную ошибку калибровки.

## Подтверждённая причина несогласованности схемы

В COLMAP 4.1.1 связь image↔frame находится в `frame_data`: `data_id` соответствует `images.image_id`, `sensor_type=CAMERA (0)`; `frame_data.frame_id` указывает на `frames.frame_id`. Frames ссылаются на rigs; rigs содержат rig sensors. Простое удаление невыбранных строк из `images` без фильтрации `frame_data`, `frames` и неиспользуемых rigs оставляет в snapshot orphan frame records. Разница 213 frames / 200 images в mapper.log — прямой сигнал такой несогласованности изолированной копии.

Официальные ссылки на схему и rig/frame semantics:
- https://colmap.github.io/database.html
- https://colmap.github.io/rigs.html
- https://github.com/colmap/colmap/blob/4.1.1/src/colmap/scene/database_sqlite.cc

## Исправления в коде

### Isolated database clone
`Core/Hce600ResumeArtifactRecovery.cs` после удаления невыбранных images теперь:
1. Удаляет `frame_data` camera rows, у которых `data_id` больше не соответствует оставшимся `images.image_id`.
2. Удаляет frames без camera frame_data для оставшихся images.
3. Удаляет frame_data для уже удалённых frames.
4. Удаляет rig_sensors и rigs, не используемые оставшимися frames.
5. Сохраняет cameras и все sensor definitions у ещё используемых rigs; исходная калибровка не переписывается.
6. Выполняет fail-closed QA: число image↔camera-frame links должно совпадать с image count; не допускаются missing camera, orphan camera frame_data, пустые frames, orphan rigs, несовпадение camera sensor ID и image camera ID, пустые/невалидные camera dimensions/params.
7. Записывает `HCE600_SELECTED_BLOCK_DATABASE_QA.json` с counts и параметрами referenced cameras, включая `prior_focal_length`.

### Ground/mobile Mapper profile
`Core/Hce600SelectedBlockRunner.cs` теперь использует отдельный профиль для selected-block, не меняя общий batch pipeline:
- `Mapper.init_min_tri_angle=5.0°` вместо дефолтных 16° — допускает малый базис; это повышает риск слабой глубины, поэтому остаётся обязательным sparse QA.
- `abs_pose_max_error=12 px` и `filter_max_reproj_error=4 px` оставлены на штатных значениях; не расширяем reprojection gates без доказательств.
- `abs_pose_min_num_inliers=20`, `abs_pose_min_inlier_ratio=0.15` вместо 30/0.25, чтобы PnP не отвергал кадр только из-за слишком строгой доли inliers при малом baseline.
- Если `camera.txt` проходит проверку, а все используемые DB cameras совпадают с её моделью (OPENCV/FULL_OPENCV), размерами кадра, размером params blob и `prior_focal_length=1`, focal length и distortion refinement отключаются: калибровка фиксируется.
- Если любая проверка не проходит, focal length и extra-parameter refinement остаются включёнными; principal point остаётся фиксированным.
- Значения camera table не переписываются автоматически. `HCE600_MAPPER_PROFILE.json` сохраняет выбранный режим и параметры профиля; `HCE600_SELECTED_BLOCK_DATABASE_QA.json` — фактические camera IDs/model/dimensions/params bytes/prior flags.

## Регрессии и границы доказательства

- Fixture теперь использует COLMAP 4.1.1 таблицы `rigs`, `rig_sensors`, `cameras`, `frames`, `frame_data`, `images`.
- Проверяется, что при выделении 3 из 4 изображений остаются ровно 3 camera frame_data/frames, используемый rig и исходная camera prior.
- Проверяется генерация `HCE600_SELECTED_BLOCK_DATABASE_QA.json`.
- Проверяются ground mapper args для calibrated/uncalibrated camera mode.
- Fake adapters проверяют только orchestration/SQL/CLI contracts. Они не подтверждают реальную SfM реконструкцию.
- Реальный повторный запуск `Задача16\\block_0001` разрешён только после установки нового ZIP, read-only preflight и отдельного решения пользователя. Этот commit не запускает обработку.

## Критерий следующей контрольной проверки

После установки сборки:
1. read-only preflight исходного проекта;
2. один согласованный запуск `Задача16\\block_0001`;
3. подтвердить в `HCE600_SELECTED_BLOCK_DATABASE_QA.json`: images=200, cameraFrameData=200, missingFrameLinks=0, orphanCameraFrameData=0, emptyFrames=0, orphanRigs=0;
4. в mapper.log проверить, что Loading frames согласуется с числом уникальных выбранных кадров, а 209 повторяющихся Cholesky failures не повторяются;
5. проверить registered images, sparse reprojection QA; только затем рассматривать OpenMVS.

До такой реальной проверки исправление считается обоснованным программным/схемным исправлением, но не доказательством, что все причины неудачной реконструкции устранены.


## 26.12.2026 — Global Graph: Fundamental topology vs calibrated scale support

Реальный запуск #507 на «Багратиона_2412»: 6 229 валидных кадров; 301 268 уникальных candidate pairs; 36 858 verified pairs; config=2 — 29 271; config=2 с angle >=3° — 17 827; connected components — 182; largest — 2 081 кадр (33,41%); Gate FAIL по MAIN_COMPONENT_SHARE.

Важное уточнение по коду COLMAP 4.1.1: config=3 — uncalibrated Fundamental geometry, а не calibrated triangulation. Поэтому её можно использовать для топологии только с минимальным числом inliers (25), но нельзя засчитывать как подтверждение масштаба. config=2 рёбра с углами 1,0–2,8° остаются полезными для связности, но не проходят строгую >=3° оценку независимых направлений и межпроходной опоры.

Топология и block assignment используют общий предикат: config=2 angle >=1,0° (или angle unavailable, без регрессии старого поведения) либо config=3 с inliers >=25. Качество масштаба остаётся отдельным строгим gate: config=2 + angle >=3,0° + существующие baseline/independent-direction условия. Нельзя отключать Gate или запускать Mapper при его FAIL.

Диагностический ZIP должен всегда содержать свежие `photogrammetry/HCE600/HCE600_GLOBAL_GRAPH_GATE.txt`, `HCE600_GLOBAL_GRAPH_FRAMES.csv` и `HCE600_GLOBAL_GRAPH_EDGES.csv` из точного latest run. Manifest `SessionLogs/HCE600/latest-run.json` связывает ZIP с runId и путями отчётов.
