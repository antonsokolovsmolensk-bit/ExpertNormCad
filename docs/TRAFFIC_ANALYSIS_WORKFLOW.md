# Traffic Analysis — архитектура и рабочий процесс

Дата актуализации: 22.12.2026  
Статус: foundation + потоковый CPU decode + базовые ONNX/track/gate primitives. Полный PP-YOLOE inference adapter, осность, WPF UI и отчёты ещё в разработке.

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
5. **Tracking** — `TrafficByteTrack`: два этапа association (high-score затем low-score), глобальное IoU assignment, velocity-based box prediction, track lifetime. Текущая реализация — ByteTrack-style foundation; Kalman state estimator и benchmark/occlusion acceptance ещё не завершены, поэтому не считать её production-complete ByteTrack.
6. **Gate crossing** — `TrafficGateCrossingDetector`: пользовательский створ задан двумя точками в координатах кадра; нижняя центральная точка bbox; signed-distance hysteresis, пересечение конечных отрезков, направление FORWARD/REVERSE и не более одного crossing на TrackId/gate. Минимальная скорость в пикселях/сек — настраиваемый фильтр дрожания; время и координата пересечения интерполируются по траектории между соседними кадрами; калибровка в м/с без геометрии камеры не подразумевается.
7. **Vehicle classification** — следующий отдельный слой: 7 целевых категорий, отдельная осевая оценка, статусы CONFIRMED / NEEDS_REVIEW. Невидимые/перекрытые колёса не угадывать; NEEDS_REVIEW обязателен при недостаточной видимости/уверенности.
8. **Persistence/aggregation** — транзакционная запись analyses/videos/tracks/crossings и интервальных итогов в TrafficAnalysis.sqlite. Сводка в общие метрики публикуется только после явного завершения анализа и проверок качества.
9. **UI/reporting** — вкладка 7, интерактивный видео-кадр/створ, очередь длинных роликов, progress/cancel, таблица авт./ч и привед. ед./ч, CSV/XLSX/ПОС-АД.

## 4. PP-YOLOE-s: модель и лицензия

В официальной документации опубликована ссылка на готовый PP-YOLOE-s ONNX (640 px, COCO, w/o NMS). Документация указывает, что ONNX экспорт рассчитан на batch=1 и фиксированный input shape; preprocessing/output contract нужно воспроизвести точно.

Важное ограничение по лицензии: официальная документация PaddleYOLO прямо указывает GPL-3.0 для PaddleYOLO. В той же документации опубликован PP-YOLOE-s ONNX artifact. Лицензия на сам checkpoint/ONNX и права на обучающие данные не разъяснены отдельно в карточке артефакта. Поэтому:
- ONNX Runtime CPU dependency подключена;
- готовый ONNX артефакт найден;
- конкретный бинарный файл ещё не закреплён в поставке, пока не проверены его SHA-256, происхождение, model card/terms и применимость GPL-3.0 к распространению вместе с ExpertNormCAD;
- не скачивать и не встраивать модель в ZIP молча;
- требуется legal/compliance decision либо модель/веса с однозначной permissive license.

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
- TrafficByteTrack (two-stage score association + global IoU assignment; Kalman completion pending).
- TrafficGateCrossingDetector (finite gate, hysteresis, direction, single count).
- Synthetic regression coverage for decode, cancellation, object root, tensor layout, tracker ID and gate crossing.

## 8. Не реализовано / не подтверждено

- Production PP-YOLOE-s model adapter and actual model inference.
- Model binary hash, weight/data license clearance.
- Kalman filter and production ByteTrack validation.
- Seven-class vehicle classifier and axle classifier.
- Occlusion review workflow.
- Traffic SQLite repository/transactional CRUD and interval aggregation.
- WPF tab 7 and interactive gate editor.
- Object common-metrics publication.
- CSV/XLSX/ПОС-АД exports.
- Real-world road video benchmark and accuracy acceptance.


## 9. Kalman tracking update (22.12.2026)

TrafficByteTrack now maintains an 8-component constant-velocity box state:

- measured state: center X, center Y, width, height;
- velocity state: per-frame velocity for each measured component;
- prediction: constant-velocity transition with covariance propagation and process noise;
- correction: four-component bbox measurement update with innovation covariance and Kalman gain.

Association continues to use the predicted bounding boxes in both ByteTrack score stages. The global Hungarian assignment, IoU gate and maximum lost-frame lifetime remain in place. The filter operates in image pixels per frame; it is not a physical road-speed estimator.

The isolated TrafficRegression project now includes a synthetic overlap/recovery scenario: two vehicles approach, partially overlap, disappear for one frame, and reappear with detections supplied in reversed horizontal order. The test asserts that TrackIds remain attached to the same motion trajectories. This is a deterministic regression fixture, not yet a real-video ID-switch benchmark.

### Updated implementation status

- Kalman bbox prediction/update: implemented; awaiting the CI run for the new commit.
- Synthetic overlap/recovery test: implemented; awaiting CI.
- Production acceptance on real traffic footage, long occlusions, camera motion, variable frame rate and crowded scenes: pending.
- Canonical ByteTrack parity and tuning against reference benchmark: not claimed.
