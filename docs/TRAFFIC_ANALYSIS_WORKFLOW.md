# Traffic Analysis — архитектура и рабочий процесс

Дата актуализации: 26.12.2026  
Статус: CPU decode + YOLOX-S COCO ONNX adapter/session, ByteTrack-style tracking, gate crossing, ручная 7-category/axle review, Traffic SQLite persistence и вкладка 7 UI. Модель скачивается по запросу и не включена в дистрибутив; real-world accuracy/FPS acceptance остаётся отдельным release gate.

## 1. Границы модуля

Traffic — отдельный пункт 7 камеральной обработки. Он не использует и не изменяет HCE600 pipeline, COLMAP/OpenMVS, HCE600 SQLite, очереди, manifests или артефакты. Все Traffic-таблицы находятся в собственной SQLite базе с собственным migration version.

Исходные видео открываются только для чтения. Кадры не складываются в массив целиком: декодер OpenCvSharp передаёт их через bounded Channel (default capacity = 3), обеспечивая backpressure. Каждый Mat принадлежит callback и освобождается после его завершения.

## 2. Локальное хранение и ObjectId

Traffic не использует:
- CompanyObjectCard.ServerFolderPath;
- AppSettingsManager.Current.FieldMediaRootFolder / FieldMediaEngine.GetUnifiedDatabaseRoot();
- LocalEncprojPath как корень данных;
- каталоги HCE600 и пути к его артефактам.

Единый per-user local root:
`%LOCALAPPDATA%\ExpertNormCAD`

Пути:
- объектные рабочие данные/кэш: `%LOCALAPPDATA%\ExpertNormCAD\Objects\<ObjectId>\`
- Traffic SQLite: `%LOCALAPPDATA%\ExpertNormCAD\Traffic\<ObjectId>\TrafficAnalysis.sqlite`

Resolver: `Core/TrafficObjectDataRootResolver.cs`. Он проверяет ObjectId (ASCII letters/digits/-/_, max 64) и не создаёт/не переопределяет ServerFolderPath. Для legacy ObjectId сохраняется исходная строка; идентификатор не вычисляется из имени объекта.

Вызов для активного проекта:
`TrafficObjectDataRootResolver.InitializeTrafficDatabase(project.ObjectId)`
До вызова UI обязан проверить, что project.ObjectId не пуст и соответствует выбранной карточке объекта.

## 3. Состав конвейера

1. **Video stream** — `TrafficVideoStreamProcessor`: последовательное CPU decode, bounded buffer, timestamps, cancellation, progress.
2. **Preprocess** — модельно-зависимый resize/letterbox, цветовой порядок, нормализация и scale metadata. Должен быть зафиксирован вместе с моделью, не угадываться по одному имени файла.
3. **ONNX Runtime CPU** — `TrafficOnnxModelSession`, пакет `Microsoft.ML.OnnxRuntime`; CPU EP по умолчанию, sequential execution, intra-op threads ограничены 1–16 (по умолчанию до 4), без CUDA/GPU.
4. **Postprocess** — модельно-зависимое декодирование выходов и NMS в координаты исходного кадра. До подтверждения входов/выходов и golden tests модель не активировать в пользовательском UI.
5. **Tracking** — `TrafficByteTrack`: два этапа association (high-score затем low-score), глобальное IoU assignment, Kalman bbox prediction/update, track lifetime. Это ByteTrack-style implementation, не заявляется canonical ByteTrack parity.
6. **Gate crossing** — `TrafficGateCrossingDetector`: пользовательский створ задан двумя точками в координатах кадра; нижняя центральная точка bbox; signed-distance hysteresis, пересечение конечных отрезков, направление FORWARD/REVERSE и не более одного crossing на TrackId/gate. Минимальная скорость в пикселях/сек — настраиваемый фильтр дрожания; время и координата пересечения интерполируются по траектории между соседними кадрами; калибровка в м/с без геометрии камеры не подразумевается.
7. **Vehicle classification** — `TrafficVehicleClassifier`: 7 категорий, независимые confidence для категории и осности, статусы Confirmed / NeedsReview. При перекрытии колёс, частично видимом ТС, низкой уверенности или недопустимой оценке axle count возвращает null axle count и NEEDS_REVIEW; detector label `truck` сам по себе не доказывает число осей.
8. **Persistence/aggregation** — транзакционная запись analyses/videos/tracks/crossings и интервальных итогов в TrafficAnalysis.sqlite. Сводка в общие метрики публикуется только после явного завершения анализа и проверок качества.
9. **UI/reporting** — вкладка 7, интерактивный видео-кадр/створ, очередь длинных роликов, progress/cancel, таблица авт./ч и привед. ед./ч, CSV/XLSX/ПОС-АД.

## 4. YOLOX-S: модель и лицензия

YOLOX-S выбран как основной detector architecture candidate. Репозиторий исходной архитектуры и экспортный код имеют Apache-2.0; это не означает автоматического разрешения на распространение чужих pretrained weights. Для коммерческой поставки используется только собственная модель, обученная на датасете с отдельно проверенными правами, либо веса с самостоятельным документированным разрешением.

ONNX manifest обязан фиксировать:
- architecture = YOLOX-S, model version и SHA-256 бинарного ONNX;
- provenance и лицензию обучающего датасета;
- export flags, включая decode_in_inference;
- input/output tensor names, NCHW shape, class names, strides, confidence/NMS thresholds и NMS mode.

Core/TrafficYoloXOnnxAdapter.cs реализует BGR8 → BGR NCHW float preprocessing in 0–255, top-left letterbox with fill 114, модельный контракт, decoded/raw grid-stride decoding, objectness × class score, class-aware/agnostic NMS и обратное преобразование координат. TrafficYoloXModelManifest проверяет SHA-256 файла и имена/форму входного тензора до активации модели. Пока собственного ONNX binary нет, SHA-256 и training provenance остаются незаполненными, а фактический inference не заявляется.

## 5. ByteTrack и counting semantics

- High-score detections создают и подтверждают tracks; low-score detections используются только для продолжения существующих tracks.
- TrackId уникален в рамках одной сессии трекера; при сохранении формировать analysis-scoped id и сохранять tracker-local id отдельно.
- Crossing определяется только при смене устойчивой стороны относительно линии и пересечении конечного сегмента.
- Один TrackId учитывается не более одного раза на gate; для многокамерного/многовидеосценария дедупликация между видео требует отдельной логики.
- FORWARD/REVERSE определяются ориентацией концов створа (A→B). UI должен показывать направление стрелкой и позволять поменять ориентацию.
- Парковка/дрожание не должны давать событие: crossing требует устойчивой смены стороны и минимальной скорости. Для неподвижной камеры порог настраиваемый; для движущейся камеры необходима компенсация движения/стабилизация.
- Скорость в пикселях/сек используется только как фильтр дрожания, не как дорожная скорость.

## 6. QA и release gates

Перед включением модели:
- hash/metadata всех файлов модели записаны в manifest;
- входные tensor names/shapes/types и output names/shapes/types проверяются на старте;
- preprocessing и postprocessing покрыты golden fixtures;
- CPU-only smoke test создаёт InferenceSession и выполняет inference;
- проверены FPS и memory on 15/30/60-minute videos на типичном ноутбуке;
- synthetic tracking fixtures проверяют crossing, direction, one-count-only, low-score recovery, ID continuity и потерю объекта;
- video fixture с перекрытием проверяет NEEDS_REVIEW для осности;
- CI проходит Windows build и отдельный TrafficRegression;
- HCE600 regression remains unchanged and green.

## 7. Реализовано на 22.12.2026

- ObjectId в .encproj и legacy compatibility.
- TrafficAnalysisStore schema v1, отдельный migration ledger.
- TrafficRegression отделён от HCE600 regression.
- TrafficVideoStreamProcessor, default bounded capacity 3.
- TrafficObjectDataRootResolver на LocalApplicationData.
- Microsoft.ML.OnnxRuntime 1.32.0 CPU package.
- TrafficOnnxModelSession (CPU-only wrapper, tensor metadata/run API).
- TrafficByteTrack (two-stage score association + global IoU assignment + 8-state Kalman bbox prediction/update).
- TrafficGateCrossingDetector (finite gate, hysteresis, direction, single count).
- Synthetic regression coverage for decode, cancellation, object root, tensor layout, tracker ID and gate crossing.

## 8. Не реализовано / не подтверждено

- YOLOX-S ONNX binary is not bundled: it is downloaded on demand, then SHA-256 and tensor contract are checked. Automated CI does not depend on a locally cached model file.
- Production benchmark on representative road footage, long occlusions, camera motion, variable frame rate, accuracy and sustained FPS/memory acceptance.
- Training-backed seven-category classifier and image-based axle detector; uncertain cases are handled by the implemented manual `NEEDS_REVIEW` review UI.
- Publication of confirmed traffic aggregates into shared object metrics.


## 9. Kalman tracking update (22.12.2026)

TrafficByteTrack now maintains an 8-component constant-velocity box state:

- measured state: center X, center Y, width, height;
- velocity state: per-frame velocity for each measured component;
- prediction: constant-velocity transition with covariance propagation and process noise;
- correction: four-component bbox measurement update with innovation covariance and Kalman gain.

Association continues to use the predicted bounding boxes in both ByteTrack score stages. The global Hungarian assignment, IoU gate and maximum lost-frame lifetime remain in place. The filter operates in image pixels per frame; it is not a physical road-speed estimator.

The isolated TrafficRegression project now includes a synthetic overlap/recovery scenario: two vehicles approach, partially overlap, disappear for one frame, and reappear with detections supplied in reversed horizontal order. The test asserts that TrackIds remain attached to the same motion trajectories. This is a deterministic regression fixture, not yet a real-video ID-switch benchmark.

### Updated implementation status

- Kalman bbox prediction/update: implemented and passed CI #2712.
- Synthetic overlap/recovery test: implemented and passed CI #2712.
- Production acceptance on real traffic footage, long occlusions, camera motion, variable frame rate and crowded scenes: pending.
- Canonical ByteTrack parity and tuning against reference benchmark: not claimed.

## 10. YOLOX-S adapter and conservative vehicle classification (22.12.2026)

- Added TrafficYoloXOnnxAdapter: fixed-shape top-left letterbox preprocessing (114 fill), BGR8-to-BGR NCHW float conversion in 0–255 (official YOLOX ValTransform), decoded-output path and raw grid/stride decoding path.
- Added objectness × best-class confidence, configurable class-aware or class-agnostic NMS, clipping and inverse letterbox mapping to source-frame coordinates.
- Added TrafficYoloXModelManifest: requires architecture/version, SHA-256, dataset provenance/license and export flags; verifies the model file hash and ONNX tensor names/input shape. No third-party pretrained weights are bundled.
- Added TrafficVehicleClassifier: seven-category taxonomy and conservative axle evidence decision. Occluded wheels, partial vehicle visibility, low confidence and invalid axle estimates yield NEEDS_REVIEW with null axle count.
- TrafficRegression golden fixtures cover BGR channel order and 0–255 scale, top-left letterbox padding/scale, decoded output confidence, NMS, inverse coordinate mapping, raw grid/stride decode and axle review decisions.
- The adapter and evidence classification layer are deterministic code/test foundations. They do not constitute a trained seven-class classifier or axle detector. Actual ONNX inference remains pending until a legally cleared own-export model file and manifest are available.

### Preprocessing contract correction

The adapter follows the upstream YOLOX ValTransform default (legacy=false): OpenCV BGR channels are retained, the NCHW float tensor stays in the 0–255 range, and resized pixels are placed at the top-left with padding value 114 on the right/bottom. It does not apply RGB conversion or /255 normalization. Any custom export graph that embeds a different preprocessing contract must be described explicitly in its own manifest/export flags and must not silently reuse this adapter default. Golden tests assert BGR channel values, unnormalized pixel scale, top-left placement and inverse scale mapping.


## 11. Принятая первая стадия: YOLOX-S и ручной NEEDS_REVIEW (22.12.2026)

Владелец согласовал для первого выпуска базовое разделение стандартной COCO YOLOX-S и ручную допроверку спорных машин через `NEEDS_REVIEW`. Обученный семиклассовый классификатор и отдельный axle detector не являются обязательным условием первого этапа.

Текущая реализация:
- YOLOX-S COCO ONNX candidate скачивается по запросу, проверяется SHA-256 и ONNX tensor contract; manifest фиксирует OpenCV Zoo source, Apache-2.0 model artifact и отдельные условия COCO dataset.
- В окне Traffic есть таблица пересечений. Пользователь может исправить enum-категорию, указать число осей 2–12, отметить ручную проверку и сохранить изменения.
- Сохранение транзакционно обновляет tracks, crossings и interval totals в `TrafficAnalysis.sqlite`.
- Если осность не указана или ручное подтверждение не установлено, статус остаётся `NEEDS_REVIEW`. Экспорт отражает сохранённые значения.
- Статусы интервалов `CONFIRMED` только если все события интервала подтверждены; иначе `NEEDS_REVIEW`.

Ограничения:
- COCO labels car/bus/motorcycle/truck сами по себе не определяют все семь дорожных категорий и осность.
- Реальная точность, FPS и устойчивость на длинных видео ещё не приняты; до официальных отчётов нужен объектный коэффициент приведённых единиц вместо нейтрального provisional 1.0.
- CI #2742 подтвердил сборку и текущие regression projects, но не реальное видео и не публикацию ZIP.



## UI concurrency and legacy project identity (22.12.2026)

- The YOLOX-S download control is disabled before the asynchronous `.onnx.download` transfer starts. A re-entrancy guard ignores repeated clicks, and `finally` always restores the button after success or failure. The temporary file is not treated as a verified model until SHA-256 and ONNX tensor contract validation succeed.
- Legacy `.encproj` files may have an empty `ObjectId`. The required UX is a confirmation dialog from the «Открыть анализ трафика» entry point that creates a dedicated new registry card, assigns its generated stable ObjectId and saves the project in one action. Never derive ObjectId from project name, and never initialize a Traffic database under an empty or guessed ID.
- Current implementation status: YOLOX-S download busy-state is implemented. The legacy one-click binding flow is implemented in `CameralProcessingWindow`: confirmation creates a dedicated `CompanyObjectCard` with a generated GUID ObjectId, saves the registry and then persists the `.encproj` through the main-window callback. If project persistence fails, the new registry card and in-memory binding are rolled back and Traffic remains closed.


## 2026-12-22 — осность, нормативные коэффициенты и русскоязычный отчёт

- Для PassengerCar и Motorcycle задаётся предварительная осность 2 оси; COCO motorcycle маппится в отдельную категорию Motorcycle. При низкой уверенности категории статус может оставаться NEEDS_REVIEW, но значение 2 оси не обнуляется.
- Для truck/bus TrafficWheelArchDetector анализирует нижнюю часть bounding box: Hough-кандидаты тёмных круговых арок/колёс фильтруются по контакту с нижней кромкой и объединяются по центру. Грузовик предварительно относится к 2-, 3–4- или 5+ осевой категории. Пересечение bbox с другим ТС, выход рамки за кадр, недостаточное число арок и низкий контраст сохраняют NEEDS_REVIEW. Это эвристика, а не сертифицированный axle detector.
- Профиль Кпр: легковые 1,0; лёгкие грузовые/микроавтобусы до 3,5 т 1,5; средние 2-осные 2,0; тяжёлые 3-осные 2,5; автопоезда/тягачи 3,5; автобусы 2,5; мотоциклы 0,5. Для категории 3–4 оси применяется 2,5, для 5+ — 3,5. Лёгкий грузовой класс до 3,5 т требует подтверждения оператором: YOLOX COCO не определяет массу/грузоподъёмность.
- Приведённая интенсивность считается как сумма Кпр по пересечениям / фактическая длительность интервала × 3600. СГСИ рассчитывается Qсут = Qчас / 0,09 по умолчанию; доля часа пик настраивается в паспорте экспорта.
- Excel содержит листы «Паспорт», «Интенсивность», «СГСИ», «События». Паспорт включает объект из .encproj, пикетаж/адрес, дату/день недели, время, погоду, полосы, долю часа пик и нагрузку на ось. CSV и ПОС-АД экспортируют русские заголовки и значения.
- Нормативная нагрузка на ось по СП 34.13330.2021 зависит от типа дорожной одежды: 115 кН для капитальной и 100 кН для облегчённой/переходного типа. В отчёте значение явно настраивается (по умолчанию 115 кН), не вычисляется из Кпр или осности.
- Нормативная оговорка: коэффициенты выше — профиль коэффициентов, заданный владельцем проекта. Таблица 5.1.17 ОДМ 218.2.020-2012 содержит иную градацию по грузоподъёмности (мотоциклы 0,5, автобусы 2,6, грузовые по тоннажу); ГОСТ Р 59628-2021 для А-11,5 использует собственные суммарные коэффициенты и формульный расчёт по номинальным осевым нагрузкам. Поэтому экспорт не объявляет заданный профиль дословной таблицей каждого из трёх документов; для формальной нормативной экспертизы следует выбрать применимую методику/тип дороги и паспортные осевые нагрузки.
- Таблица traffic_crossings уже содержит gate_id, а TrafficGateCrossingDetector принимает независимый gateId. Для полной многосворовой сводки потребуется отдельная миграция traffic_interval_totals с gate_id и затем UI-коллекция створов на одном кадре; текущая UI-форма пока задаёт один створ.
- Регрессии проверяют коэффициенты, пересчёт СГСИ, маппинг motorcycle/truck и дефолт 2 оси. Точность Hough-эвристики требует отдельной приёмки на исходном 29-минутном видео 2560×1440 и ручной сверки.



## Контрольная веха Traffic и общий CI (22.12.2026)

- Русскоязычный отчётный контур включает листы Excel «Паспорт», «Интенсивность», «СГСИ», «События», русские заголовки CSV/ПОС-АД, направления «Прямое»/«Обратное», статусы «Подтверждено»/«Требует проверки», профиль Кпр владельца и нормативную нагрузку на ось как отдельный настраиваемый параметр.
- PassengerCar и Motorcycle получают предварительные 2 оси; для truck/bus применяется эвристика поиска колёсных арок/круговых тёмных кандидатов в нижней части bbox. При перекрытии, выходе bbox за кадр, низком контрасте/уверенности или недостаточных кандидатах событие остаётся «Требует проверки». Это вспомогательная эвристика, а не сертифицированный детектор осей.
- Лёгкий грузовой класс до 3,5 т требует подтверждения оператором: COCO label truck не определяет массу/грузоподъёмность. Коэффициенты Кпр являются согласованным проектным профилем, не универсальной заменой таблиц всех нормативных методик. Нагрузка 100/115 кН выбирается по типу дорожной одежды и не выводится из Кпр.
- СГСИ: Qсут = Qчас / долю часа пик; значение по умолчанию 0,09 настраивается. Для фактического применения проверить репрезентативность часа пик и выбранную методику.
- YOLOX-S download busy-state защищает от повторного запуска записи в `.onnx.download`; временный файл считается моделью только после проверки SHA-256 и ONNX tensor contract. Legacy `.encproj` без ObjectId связывается через подтверждение и создание отдельной карточки объекта с GUID; при ошибке сохранения выполняется откат.
- CI #2812 (commit `3f766dc1e67d3eb6787499153cafb225815a2cf5`, run `51074450763`) завершился успешно, включая изолированную Traffic identity/SQLite regression и Windows build. Это подтверждает регрессионные фикстуры, но не точность подсчёта на реальном 29-минутном видео 2560×1440, не sustained FPS и не production acceptance.
- Полная многосворовая сводка пока не реализована: текущая UI-форма задаёт один створ; для агрегации нескольких створов нужна миграция interval totals с gate_id и UI-коллекция створов.
- Постоянный GitHub Release и ZIP не подтверждены CI #2812. Workflow переведён на stable Release в коммите `6004d22bcfa40c1e527dd778ac8fa68315957caa`; CI #2813 / run `51075247115` ещё выполнялся на момент записи. После завершения проверить фактическое наличие полного ZIP asset и SHA-256.
- Реальная ручная приёмка Hough-эвристики на исходном видео остаётся обязательной; синтетический тест не подменяет такую проверку.


## Дополнение: русскоязычный отчёт, осность и состояние CI (22.12.2026)

- Для PassengerCar и Motorcycle задаётся предварительно 2 оси; для truck/bus эвристика анализирует нижнюю область bbox на тёмные круглые кандидаты колёсных арок. Низкая уверенность, перекрытие, обрезанный bbox и недостаток кандидатов сохраняют статус «Требует проверки». Синтетическая регрессия не заменяет проверку на реальном 29-минутном видео 2560×1440.
- Классификация COCO truck не определяет массу до 3,5 т; назначение лёгкого грузового класса требует ручного подтверждения. Не заявлять, что текущая модель автоматически различает все нормативные категории.
- Кпр — проектный профиль владельца: легковые 1,0; лёгкие грузовые до 3,5 т 1,5; средние 2-осные 2,0; тяжёлые 3-осные 2,5; автопоезда/тягачи 3,5; автобусы 2,5; мотоциклы 0,5. Это не универсальная подмена таблиц нормативных методик. Нагрузка на ось 100/115 кН задаётся отдельно по типу дорожной одежды.
- СГСИ: суточный показатель рассчитывается делением часового настраиваемого потока на долю часа пик (по умолчанию 0,09). Репрезентативность часа пик и применимость методики проверяются для каждого обследования.
- XLSX включает паспорт, интенсивность, СГСИ и события; CSV/ПОС-АД используют русские подписи и статусы. Полная агрегация нескольких створов пока не реализована: текущая форма поддерживает один створ; схема interval totals и UI требуют отдельной миграции.
- YOLOX-S download guard блокирует повторное нажатие во время записи `.onnx.download`; модель считается проверенной только после SHA-256 и проверки ONNX tensor contract. Legacy `.encproj` без ObjectId проходит подтверждение, создание отдельной карточки с GUID и сохранение; при ошибке выполняется rollback.
- CI #2812 — зелёные Windows/HCE600/Traffic regression tests. CI #2813 отменён до выполнения регрессий и упаковки. Ни один из этих статусов не подтверждает точность Traffic на реальном видео или постоянный Release с ZIP.
- Следующий единый CI должен подтвердить полный regression suite и создать ZIP + SHA-256; постоянный Release принимается только после проверки фактического asset и его метаданных. Реальное видео, sustained FPS/memory, multi-gate UI и production acceptance остаются открытыми.


## Release verification — 23.12.2026

- CI #2817 / run `51076070094` на commit `4913cd4947eeb7bc5170be98b8b8f21c93105ee0` завершился успешно, включая isolated Traffic identity/SQLite regression и Windows build.
- Постоянный GitHub Release контрольной вехи опубликован: https://github.com/antonsokolovsmolensk-bit/ExpertNormCad/releases/tag/control-51076070094 (`draft=false`, `prerelease=false`). Вложен полный ZIP `ExpertNormCAD-win-x64-1.10.15-build2817.zip` (139,978,457 bytes) и SHA-256 sidecar.
- Регрессионный успех не равен real-world acceptance: ручная проверка wheel-arch эвристики на исходном 29-минутном видео 2560×1440, FPS/memory benchmark и multi-gate UI остаются открытыми. COCO truck не выводит массу/грузоподъёмность до 3,5 т; проектный профиль Кпр не следует представлять как универсальную нормативную таблицу.


## Исправления экспорта и статусов — 23.12.2026

- CSV/ПОС-АД: столбцы разделяются точкой с запятой; все дробные показатели (включая Кпр) используют русскую десятичную запятую. Не применять InvariantCulture для дробных CSV-значений, иначе Excel/WPS может интерпретировать `2.5`/`3.5` как даты.
- XLSX: числовые значения коэффициентов и интенсивностей записываются как настоящие numeric cells типа double, с явным форматом `0.###`; не конвертировать коэффициенты в строки.
- Легковые автомобили и мотоциклы всегда получают 2 оси и `CONFIRMED` автоматически. `NEEDS_REVIEW` оставляется для грузовых категорий и автобусов, когда категория/осность определены неуверенно; для видимых уверенных грузовиков и автобусов сохраняется автоматическое подтверждение.
- Регрессия должна проверять CSV 2,5 и 3,5, round-trip XLSX numeric cells, автоматическое подтверждение легкового/мотоцикла при низкой уверенности/закрытых колёсах и NEEDS_REVIEW для автобуса с ненадёжной осностью.


- Начальный `TrafficTrackSummary` для `PassengerCar` и `Motorcycle` уже содержит `AxleCount=2` и `CONFIRMED`, в том числе до пересечения контрольного створа; это значение сохраняется в Traffic SQLite.


## Постоянное хранение YOLOX-S между обновлениями приложения (23.12.2026)

- Единая модель для всех объектов хранится в `%LocalAppData%\\ExpertNormCAD\\Models\\Traffic\\object_detection_yolox_2022nov.onnx`, а не в папке установки или ObjectId-каталоге.
- Окно Traffic автоматически проверяет SHA-256/ONNX contract и подхватывает существующую модель. При отсутствии общей копии переносится только валидная legacy-модель из старого object-scoped каталога.
- Скачивание и проверка повреждённого файла выполняются в постоянном каталоге; обновление приложения не должно удалять модель.



## 23.12.2026 — Изоляция изменений HCE600 pooled recovery

Изменения окна «Пересчёт проблемных блоков» и pooled-конвейера HCE600 не меняют обработку видеопотоков, YOLOX-S ONNX, TrackId, створов, матрицы корреспонденций и экспорт CSV/XLSX. Для traffic regression сохраняются прежние входы и критерии; данный раздел фиксирует отсутствие связанного изменения алгоритма трафика.


## 25.12.2026 — Gate workflow and video preview controls

- The existing Traffic information window and preview remain in place; no duplicate information window was introduced.
- Gate actions are now explicit: `+ Новый створ` begins a new gate and immediately waits for two clicks on the selected video frame; `Перерисовать линию` edits the selected existing gate. Drawing is guarded until a source video is selected.
- Preview now has play/pause, seek slider, and elapsed/duration display. It uses a dedicated OpenCV `VideoCapture`, separate from the analysis capture, so preview controls do not intentionally stop or reposition analysis.
- Playback currently decodes on the UI dispatcher. Actual codec/container compatibility and responsiveness must be checked on the user's video; do not promise universal codec support. No audio playback was added.
- Windows CI #3353 (run `51751432758`) passed compile and isolated Traffic identity/SQLite regression. This is not a real-video playback test and not field acceptance.


## 15. Онлайн-события, переход к кадру и консервативная осность (26.12.2026)

**Сделано в коде; Windows CI и приёмка на исходном видео ещё ожидаются.**

- `GridTrafficCrossings` теперь привязан к наблюдаемой коллекции до запуска `ProcessAsync`. Каждое пересечение добавляется через Dispatcher сразу после обнаружения. Это должно показывать события во время обработки, не ожидая окончания видео.
- В строке события есть кадр, время с миллисекундами, Track ID, YOLOX-S и класс объекта, направление, уверенность детектора, категория, предварительная оценка осей по аркам, отдельное поле для ручного числа осей, уверенность эвристики и понятная причина `NEEDS_REVIEW`.
- Выбор события останавливает только воспроизведение, переходит на соответствующий исходный кадр и рисует жёлтую рамку сохранённого bbox. Анализ использует собственный декодер и не останавливается от действий с просмотром. Продолжение видео/ручная перемотка убирают старую рамку.
- Из-за недостаточной надёжности Hough-эвристики все грузовики, автобусы, лёгкие грузовые и автопоезда требуют ручного подтверждения осности, даже если кандидаты арок выглядят уверенно. Количество арок показывается как предварительная подсказка, а не как подтверждённое число осей. Легковые и мотоциклы по-прежнему получают 2 оси автоматически.
- Регрессия теперь требует, чтобы даже высокоуверенная оценка автопоезда оставалась `NEEDS_REVIEW`. Синтетический тест обнаружения колёсных арок не считается доказательством реальной точности.
- Не закрытые проверки: работа онлайн-таблицы на исходном видео, переход к нескольким реальным событиям, отсутствие остановки анализа при клике, проверка рамки при разных размерах окна, ручная сверка грузовиков/автобусов и производительности CPU.



### Дополнение от 26.12.2026 — headway и создание створов
- Для каждого события рассчитывается интервал от предыдущего пересечения того же створа и того же направления. Первое событие в последовательности показывает «—».
- Управление створом разделено на три понятных действия: создать новый подход с немедленным рисованием линии, изменить линию выбранного подхода или сбросить только линию без удаления подхода.


## 26.12.2026 — Онлайн-журнал пересечений и проверка событий

В рабочую ветку добавлен онлайн-вывод событий в существующем окне Traffic: строки пересечений появляются по мере обработки, без ожидания завершения всего видео. Для события сохраняются створ, направление, интервал от предыдущего пересечения того же створа в том же направлении, кадр/время, Track ID, класс и confidence.

Выбор строки останавливает только воспроизведение, переводит декодер на исходный кадр события и подсвечивает bbox транспортного средства; анализ должен продолжаться независимо. Возобновление воспроизведения/ручной seek снимает устаревшую подсветку. Окончательная полевая приёмка требует проверки синхронизации кадров, online-появления строк и независимости playback от analysis на реальном видео.

Оценка осности грузовых автомобилей, автобусов и автопоездов остаётся предварительной и требует ручного подтверждения: эвристика по колёсным аркам не объявляется достоверной осностью. Легковые и мотоциклы сохраняют предварительную оценку в пределах текущей логики, но общая real-world accuracy/FPS остаётся отдельным release gate.

## 26.12.2026 — Интерфейс рабочей области

В основной оболочке центральная область получает пространство за счёт двух независимо сворачиваемых/изменяемых боковых панелей. Ширины и состояния сохраняются в пользовательском workspace layout. Редакторские команды собраны в меню «Инструменты»; закреплённые команды можно убирать крестиком и переставлять. «Настройки» остаются на прежнем месте, переключатель GoPro/фото/треков сохранён. Основные окна приложения остаются отдельными и перемещаемыми между мониторами.

Windows CI #3475 на commit `d6675a85` прошёл; новая общая сборка UI + Traffic + HCE600 выпускается только после нового зелёного CI на итоговом commit.


## 27.12.2026 — Память подтверждённых примеров, осность и антидубли

- COCO labels `van`, `minivan`, `minibus` и `light_truck` по умолчанию относятся к легковым ТС; компактная рамка `truck` с confidence ниже 70% также может быть уточнена как легковая. Большие и уверенные truck detections не переклассифицируются этим правилом.
- Лёгкие ТС категории B до 3,5 т используют коэффициент приведения 1,0 в профиле проекта. В итоговой таблице категория показывается кратко: «Легковой», «Грузовой», «Автобус», «Мотоцикл».
- Cross-class NMS car/truck применяется только к практически совпадающим рамкам с заметным преимуществом уверенности. Перекрытия car с bus/truck сохраняются, чтобы не терять встречный автомобиль.
- Для близких пространственно совпадающих точек пересечения одного направления действует антидубль 0,35 с; отдельные автомобили на разнесённых участках створа не объединяются.
- При ручном изменении категории или осности событие автоматически сохраняет crop исходного кадра, визуальный fingerprint, категорию и точное число осей в Traffic SQLite. Копировать/экспортировать кадр вручную не нужно. Подтверждённая память используется в будущих анализах только при строгом визуальном и геометрическом совпадении; неоднозначное совпадение не меняет распознавание.
- Это память подтверждённых примеров, а не мгновенное изменение весов YOLOX. Новая обученная модель может появиться позднее отдельным проверяемым этапом.
- В отчёте отображается точное подтверждённое количество осей (включая «5»), а не свёрнутое «5+». Изменения категории/осности пересчитывают интервальные и приведённые показатели ПОС-АД.
- Regression suite дополняется тестами compact truck refinement, cross-class NMS, антидубля, точного axle display и сохранения/поиска примера памяти. Контрольный релиз требует зелёного exact-HEAD Windows CI.


## 28.12.2026 — сохранение опорного кадра стабилизации камеры

TrafficCameraMotionStabilizer сохраняет последний доверенный reference frame и набор фоновых признаков, если текущая оценка движения не прошла проверку. Это позволяет повторно сопоставить фон при возвращении камеры к прежнему ракурсу и не закреплять случайный кадр, снятый во время потери трекинга. Проверка 45-градусного поворота и возврата добавлена в TrafficRegression. Пока камера находится вне безопасного диапазона, её створ не считается достоверно компенсированным; временные линии в дорожной плоскости и приёмка на реальном видео остаются отдельными задачами.


## 28.12.2026 — физическая идентичность пересечения створов

Gate detector теперь пытается продолжить физическую траекторию при смене TrackId только при однозначном совпадении предсказанного bbox (высокий IoU, близкие размеры, тот же класс, короткий интервал и запас по score относительно второго кандидата). Снята общая 0,35-секундная блокировка пересечений, которая могла подавлять отдельный автомобиль в плотном потоке. Regression проверяет ID switch и два самостоятельных автомобиля с интервалом менее 0,35 с. Парные створы при смене TrackId и проверка на реальном видео остаются отдельными задачами.


## 28.12.2026 — связь парных створов при смене TrackId

Событие пересечения передаёт `PhysicalPassageId`, который gate detector наследует при однозначном продолжении траектории после смены TrackId. Сопоставитель парных створов и таблица событий теперь используют эту идентичность, а фактический TrackId сохраняется в строке для аудита. Регрессия проверяет смену TrackId между MAIN и CONTROL и отдельный соседний проход. Решение не является визуальной re-identification по внешности: оно зависит от того, удалось ли локальному детектору сохранить одну физическую траекторию на обоих створах.


## 28.12.2026 — последовательные TrackId switch и парные створы

При успешном сопоставлении нового TrackId старая запись траектории переносится на новый ключ, а не дублируется. Это предотвращает повторное наследование устаревшей записи следующими ID и сохраняет один PhysicalPassageId через цепочку смен. Regression проверяет несколько смен TrackId и передачу PhysicalPassageId между MAIN и CONTROL. Временные лучи в дорожной плоскости во время крупного поворота камеры пока не реализованы; до появления достоверной компенсации пересечения по старой геометрии не принимаются.


## 28.12.2026 — запрет ложных пересечений во время потери стабилизации

Если camera motion estimate не прошла проверку, обработка продолжает видео и трекинг, но не регистрирует события пересечения по устаревшей геометрии. На первом снова достоверном кадре gate detector делает rebase активных bbox/TrackId без генерации crossing event через слепой интервал. В статусе окна отображается, что учёт створов временно приостановлен. Это безопасный временный режим, пока не реализованы временные линии в дорожной плоскости с перспективной геометрией.


## 28.12.2026 — projective compensation of road-plane candidate

Стабилизатор перешёл с similarity-only на 3×3 homography по optical-flow точкам нижней части кадра (предполагаемая область дороги); рамки ТС маскируются. Приёмка требует распределённых inliers, достаточной доли совпадений, конечной проекции и невырожденного контура ROI. Homography переносит створ в перспективную геометрию кадра; при сомнительной оценке действует fail-closed пауза учёта. Это ещё не метрическая калибровка камеры: нижняя область кадра — эвристический road-plane ROI, поэтому нужны проверки на реальной записи, особенно при параллаксе и движении объектов вне дороги.


## 28.12.2026 — видимые временные створы и true-perspective regression

Во время анализа PreviewImage обновляется с ограничением примерно 3 кадра/с; RedrawGate отображает `CurrentFrameGate`, то есть компенсированную перспективную линию, а не только исходный створ. После анализа возвращается исходная геометрия. TrafficRegression дополнена реальным синтетическим projective warp (M20/M21 ≠ 0) и проверкой положения контрольной точки. Частота обновления предпросмотра ограничена, чтобы не перегружать CPU на рабочей станции без CUDA.
