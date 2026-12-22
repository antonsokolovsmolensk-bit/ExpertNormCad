using ClosedXML.Excel;
using ExpertNormCAD.Core;
using Microsoft.Data.Sqlite;
using Microsoft.ML.OnnxRuntime;
using Microsoft.Win32;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ExpertNormCAD;

public partial class TrafficAnalysisWindow : System.Windows.Window
{
    private const string ModelSha256 = "c5c2d13e59ae883e6af3b45daea64af4833a4951c92d116ec270d9ddbe998063";
    private const string ModelUrl = "https://huggingface.co/opencv/opencv_zoo/resolve/main/models/object_detection_yolox/object_detection_yolox_2022nov.onnx";
    private const string ModelVersion = "OpenCV Zoo YOLOX-S 2022nov";
    private static readonly string[] CocoClasses = (
        "person,bicycle,car,motorcycle,airplane,bus,train,truck,boat,traffic light,fire hydrant,stop sign,parking meter,bench,bird,cat,dog,horse,sheep,cow,elephant,bear,zebra,giraffe,backpack,umbrella,handbag,tie,suitcase,frisbee,skis,snowboard,sports ball,kite,baseball bat,baseball glove,skateboard,surfboard,tennis racket,bottle,wine glass,cup,fork,knife,spoon,bowl,banana,apple,sandwich,orange,broccoli,carrot,hot dog,pizza,donut,cake,chair,couch,potted plant,bed,dining table,toilet,tv,laptop,mouse,remote,keyboard,cell phone,microwave,oven,toaster,sink,refrigerator,book,clock,vase,scissors,teddy bear,hair drier,toothbrush")
        .Split(',');

    private readonly string _objectId;
    private readonly List<TrafficCrossingRow> _crossings = new();
    private readonly Dictionary<string, TrafficTrackSummary> _tracks = new(StringComparer.Ordinal);
    private string? _videoPath;
    private string? _modelPath;
    private double _videoFps;
    private double _videoDuration;
    private int _videoWidth;
    private int _videoHeight;
    private TrafficOnnxModelSession? _modelSession;
    private TrafficYoloXOnnxAdapter? _adapter;
    private TrafficGate? _gate;
    private bool _drawGate;
    private System.Windows.Point? _gateFirst;
    private CancellationTokenSource? _cancellation;
    private string? _analysisId;
    private string? _databasePath;

    public TrafficAnalysisWindow(string objectId)
    {
        InitializeComponent();
        if (string.IsNullOrWhiteSpace(objectId))
            throw new ArgumentException("Для анализа трафика требуется стабильный ObjectId объекта.", nameof(objectId));
        _objectId = objectId;
        string db = TrafficObjectDataRootResolver.InitializeTrafficDatabase(objectId);
        TxtTrafficStatus.Text = "Изолированная база объекта: " + db;
    }

    private async void DownloadModel_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string modelDirectory = Path.Combine(TrafficObjectDataRootResolver.GetLocalDataRoot(), "Traffic", _objectId, "Models");
            Directory.CreateDirectory(modelDirectory);
            string destination = Path.Combine(modelDirectory, "object_detection_yolox_2022nov.onnx");
            if (!File.Exists(destination))
            {
                string temporary = destination + ".download";
                using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
                TxtTrafficStatus.Text = "Скачивание стандартной YOLOX-S COCO модели (~36 MB)…";
                using var response = await client.GetAsync(ModelUrl, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();
                await using (var source = await response.Content.ReadAsStreamAsync())
                await using (var target = File.Create(temporary))
                    await source.CopyToAsync(target);
                VerifySha256(temporary);
                File.Move(temporary, destination, overwrite: true);
            }
            await LoadModelAsync(destination);
        }
        catch (Exception ex)
        {
            TxtTrafficStatus.Text = "Ошибка загрузки/проверки модели: " + ex.Message;
            MessageBox.Show(this, ex.Message, "YOLOX-S", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void SelectModel_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите стандартную YOLOX-S COCO ONNX модель",
            Filter = "ONNX model (*.onnx)|*.onnx|Все файлы (*.*)|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;
        try { await LoadModelAsync(dialog.FileName); }
        catch (Exception ex)
        {
            TxtTrafficStatus.Text = "Модель отклонена: " + ex.Message;
            MessageBox.Show(this, ex.Message, "YOLOX-S", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private Task LoadModelAsync(string path)
    {
        VerifySha256(path);
        var contract = new TrafficYoloXModelContract(640, 640, "images", "output",
            CocoClasses, DecodeInInference: false, Strides: new[] { 8, 16, 32 },
            ConfidenceThreshold: 0.25, NmsThreshold: 0.45, ClassAgnosticNms: false);
        var manifest = new TrafficYoloXModelManifest(
            "YOLOX-S", ModelVersion, ModelSha256,
            "COCO 2017; dataset/source image terms apply; model artifact separately licensed by OpenCV Zoo",
            "OpenCV Zoo YOLOX-S ONNX artifact: Apache-2.0; COCO source-image terms are not re-labelled as Apache-2.0",
            "FP32 ONNX, 640x640, input images NCHW, raw YOLOX head [1,8400,85], strides 8/16/32",
            contract);
        manifest.VerifyModelFile(path);
        string manifestPath = path + ".manifest.json";
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(new
        {
            sourceRepository = "opencv/opencv_zoo",
            sourceUrl = ModelUrl,
            modelArtifactLicense = "Apache-2.0",
            trainingDatasetProvenance = "COCO 2017; dataset/source image terms apply independently",
            sha256 = ModelSha256,
            manifest
        }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        var session = new TrafficOnnxModelSession(path);
        try { manifest.ValidateSession(session); }
        catch { session.Dispose(); throw; }
        _modelSession?.Dispose();
        _modelSession = session;
        _adapter = new TrafficYoloXOnnxAdapter(contract);
        _modelPath = Path.GetFullPath(path);
        TxtModelInfo.Text = $"YOLOX-S COCO: SHA-256 verified · CPU · {Path.GetFileName(path)}";
        TxtModelInfo.Foreground = Brushes.LightGreen;
        TxtTrafficStatus.Text = "Модель проверена по SHA-256 и ONNX tensor contract.";
        return Task.CompletedTask;
    }

    private static void VerifySha256(string path)
    {
        using var stream = File.OpenRead(path);
        string actual = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        if (!string.Equals(actual, ModelSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Файл не совпадает с утверждённым OpenCV Zoo YOLOX-S checkpoint. Ожидался SHA-256 {ModelSha256}, получен {actual}.");
    }

    private void SelectVideo_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите видео транспортного потока",
            Filter = "Видео (*.mp4;*.avi;*.mov;*.mkv;*.wmv)|*.mp4;*.avi;*.mov;*.mkv;*.wmv|Все файлы (*.*)|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            _videoPath = Path.GetFullPath(dialog.FileName);
            using var capture = new VideoCapture(_videoPath);
            if (!capture.IsOpened()) throw new InvalidDataException("OpenCV не смог открыть выбранное видео.");
            _videoFps = capture.Get(VideoCaptureProperties.Fps);
            double frameCount = capture.Get(VideoCaptureProperties.FrameCount);
            _videoWidth = (int)capture.Get(VideoCaptureProperties.FrameWidth);
            _videoHeight = (int)capture.Get(VideoCaptureProperties.FrameHeight);
            if (!double.IsFinite(_videoFps) || _videoFps <= 0 || _videoWidth <= 0 || _videoHeight <= 0)
                throw new InvalidDataException("Видео не содержит корректных FPS или размеров кадра.");
            _videoDuration = double.IsFinite(frameCount) && frameCount > 0 ? frameCount / _videoFps : 0;
            using var frame = new Mat();
            if (!capture.Read(frame) || frame.Empty()) throw new InvalidDataException("Не удалось прочитать первый кадр видео.");
            ShowFrame(frame);
            _gate = null;
            _gateFirst = null;
            RedrawGate();
            TxtVideoInfo.Text = $"{Path.GetFileName(_videoPath)} · {_videoWidth}×{_videoHeight} · {_videoFps:0.###} FPS · {TimeSpan.FromSeconds(_videoDuration):hh\\:mm\\:ss}";
            TxtTrafficStatus.Text = "Видео загружено. Нажмите «Рисовать створ» и задайте две точки на линии подсчёта.";
        }
        catch (Exception ex)
        {
            _videoPath = null;
            TxtTrafficStatus.Text = "Ошибка открытия видео: " + ex.Message;
            MessageBox.Show(this, ex.Message, "Видео трафика", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ShowFrame(Mat source)
    {
        using var bgr = new Mat();
        if (source.Channels() == 3) source.CopyTo(bgr);
        else if (source.Channels() == 4) Cv2.CvtColor(source, bgr, ColorConversionCodes.BGRA2BGR);
        else if (source.Channels() == 1) Cv2.CvtColor(source, bgr, ColorConversionCodes.GRAY2BGR);
        else throw new InvalidDataException("Поддерживаются только 1/3/4-канальные кадры.");
        int stride = bgr.Width * 3;
        byte[] pixels = new byte[stride * bgr.Height];
        for (int y = 0; y < bgr.Height; y++)
            Marshal.Copy(bgr.Ptr(y), pixels, y * stride, stride);
        var bitmap = BitmapSource.Create(bgr.Width, bgr.Height, 96, 96,
            PixelFormats.Bgr24, null, pixels, stride);
        bitmap.Freeze();
        PreviewImage.Source = bitmap;
    }

    private void DrawGate_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_videoPath))
        {
            MessageBox.Show(this, "Сначала выберите видео.", "Створ", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _drawGate = true;
        _gateFirst = null;
        TxtTrafficStatus.Text = "Щёлкните две точки створа на кадре. Направление FORWARD — от первой точки ко второй.";
    }

    private void ClearGate_Click(object sender, RoutedEventArgs e)
    {
        _drawGate = false;
        _gateFirst = null;
        _gate = null;
        RedrawGate();
        TxtTrafficStatus.Text = "Створ очищен.";
    }

    private void PreviewOverlay_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_drawGate || _videoWidth <= 0 || _videoHeight <= 0) return;
        if (!TryMapOverlayToVideo(e.GetPosition(PreviewOverlay), out var videoPoint)) return;
        if (_gateFirst == null)
        {
            _gateFirst = videoPoint;
            TxtTrafficStatus.Text = "Первая точка створа задана. Укажите вторую.";
        }
        else
        {
            _gate = new TrafficGate(_gateFirst.Value.X, _gateFirst.Value.Y,
                videoPoint.X, videoPoint.Y);
            _drawGate = false;
            _gateFirst = null;
            if (!_gate.Value.IsValid) _gate = null;
            RedrawGate();
            TxtTrafficStatus.Text = _gate.HasValue
                ? $"Створ задан: A→B ({_gate.Value.X1:0.0},{_gate.Value.Y1:0.0}) → ({_gate.Value.X2:0.0},{_gate.Value.Y2:0.0})."
                : "Створ некорректен; задайте две различные точки.";
        }
        RedrawGate();
    }

    private bool TryMapOverlayToVideo(System.Windows.Point point, out System.Windows.Point video)
    {
        video = default;
        double w = PreviewOverlay.ActualWidth, h = PreviewOverlay.ActualHeight;
        if (w <= 0 || h <= 0 || _videoWidth <= 0 || _videoHeight <= 0) return false;
        double scale = Math.Min(w / _videoWidth, h / _videoHeight);
        double shownW = _videoWidth * scale, shownH = _videoHeight * scale;
        double ox = (w - shownW) / 2, oy = (h - shownH) / 2;
        double x = (point.X - ox) / scale, y = (point.Y - oy) / scale;
        if (x < 0 || y < 0 || x > _videoWidth || y > _videoHeight) return false;
        video = new System.Windows.Point(x, y);
        return true;
    }

    private System.Windows.Point MapVideoToOverlay(double x, double y)
    {
        double w = PreviewOverlay.ActualWidth, h = PreviewOverlay.ActualHeight;
        double scale = Math.Min(w / Math.Max(1, _videoWidth), h / Math.Max(1, _videoHeight));
        double ox = (w - _videoWidth * scale) / 2, oy = (h - _videoHeight * scale) / 2;
        return new System.Windows.Point(ox + x * scale, oy + y * scale);
    }

    private void RedrawGate()
    {
        PreviewOverlay.Children.Clear();
        if (_gate is not { } gate) return;
        var a = MapVideoToOverlay(gate.X1, gate.Y1);
        var b = MapVideoToOverlay(gate.X2, gate.Y2);
        PreviewOverlay.Children.Add(new System.Windows.Shapes.Line
        {
            X1 = a.X, Y1 = a.Y, X2 = b.X, Y2 = b.Y,
            Stroke = Brushes.OrangeRed, StrokeThickness = 3
        });
        PreviewOverlay.Children.Add(new System.Windows.Shapes.Ellipse { Width = 10, Height = 10, Fill = Brushes.LimeGreen });
        Canvas.SetLeft(PreviewOverlay.Children[^1], a.X - 5);
        Canvas.SetTop(PreviewOverlay.Children[^1], a.Y - 5);
        PreviewOverlay.Children.Add(new System.Windows.Shapes.Ellipse { Width = 10, Height = 10, Fill = Brushes.Gold });
        Canvas.SetLeft(PreviewOverlay.Children[^1], b.X - 5);
        Canvas.SetTop(PreviewOverlay.Children[^1], b.Y - 5);
    }

    private async void RunAnalysis_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_videoPath) || _modelSession == null || _adapter == null || _gate == null)
        {
            MessageBox.Show(this, "Требуются видео, проверенная YOLOX-S модель и заданный створ.", "Анализ трафика", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        BtnRunAnalysis.IsEnabled = false;
        _crossings.Clear();
        _tracks.Clear();
        GridTrafficIntervals.ItemsSource = null;
        GridTrafficCrossings.ItemsSource = null;
        _analysisId = null;
        _databasePath = null;
        _cancellation = new CancellationTokenSource();
        try
        {
            var tracker = new TrafficByteTrack();
            var gateDetector = new TrafficGateCrossingDetector();
            var progress = new Progress<TrafficVideoStreamProgress>(p =>
                TxtTrafficStatus.Text = $"Кадр {p.ProcessedFrames:N0}; t={TimeSpan.FromSeconds(p.CurrentTimestampSeconds):hh\\:mm\\:ss}; событий {_crossings.Count:N0}.");
            var result = await TrafficVideoStreamProcessor.ProcessAsync(_videoPath,
                async (frame, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    using var bgr = new Mat();
                    if (frame.Image.Channels() == 3) frame.Image.CopyTo(bgr);
                    else if (frame.Image.Channels() == 4) Cv2.CvtColor(frame.Image, bgr, ColorConversionCodes.BGRA2BGR);
                    else if (frame.Image.Channels() == 1) Cv2.CvtColor(frame.Image, bgr, ColorConversionCodes.GRAY2BGR);
                    else throw new InvalidDataException("Неподдерживаемое число каналов кадра.");
                    int stride = bgr.Width * 3;
                    byte[] bytes = new byte[stride * bgr.Height];
                    for (int y = 0; y < bgr.Height; y++)
                        Marshal.Copy(bgr.Ptr(y), bytes, y * stride, stride);

                    var preprocessed = _adapter.PreprocessBgr(bytes, bgr.Width, bgr.Height);
                    var tensor = TrafficOnnxModelSession.CreateNchwTensor(preprocessed.Nchw, 3, 640, 640);
                    var input = NamedOnnxValue.CreateFromTensor("images", tensor);
                    using var outputs = _modelSession.Run(new[] { input });
                    var output = outputs.First(x => x.Name == "output").AsTensor<float>().ToArray();
                    if (output.Length % 85 != 0) throw new InvalidDataException($"YOLOX output length {output.Length} does not match 85 values per COCO candidate.");
                    var detections = _adapter.Decode(output, output.Length / 85, preprocessed.Transform)
                        .Where(d => d.Label is "car" or "motorcycle" or "bus" or "truck")
                        .Select(d => new TrafficDetection(
                            new TrafficBoundingBox(d.Box.Left, d.Box.Top, d.Box.Right, d.Box.Bottom),
                            d.Confidence, d.ClassId, d.Label)).ToArray();
                    var tracked = tracker.Update(detections);
                    foreach (var item in tracked)
                    {
                        if (!_tracks.TryGetValue(item.TrackId, out var summary))
                            _tracks[item.TrackId] = summary = new TrafficTrackSummary(item.TrackId, item.Label,
                                frame.TimestampSeconds, frame.TimestampSeconds, item.Confidence);
                        summary.LastSeen = frame.TimestampSeconds;
                        summary.Confidence = Math.Max(summary.Confidence, item.Confidence);
                        var crossing = gateDetector.Observe("GATE_01", _gate.Value, item, frame.TimestampSeconds);
                        if (crossing != null)
                        {
                            var category = TrafficVehicleClassifier.MapCategory(crossing.VehicleLabel);
                            var classification = TrafficVehicleClassifier.Classify(category, crossing.Confidence,
                                new TrafficAxleEvidence(0, 0, WheelsOccluded: true, VehicleFullyVisible: false));
                            _crossings.Add(new TrafficCrossingRow(
                                crossing.TrackId, crossing.TimestampSeconds, crossing.Direction.ToString().ToUpperInvariant(),
                                crossing.VehicleLabel, category.ToString(),
                                classification.AxleStatus == TrafficAxleReviewStatus.NeedsReview ? "NEEDS_REVIEW" : "CONFIRMED",
                                crossing.Confidence));
                        }
                    }
                    if (frame.FrameIndex % 100 == 0)
                        await Dispatcher.InvokeAsync(() => TxtTrafficStatus.Text =
                            $"Обработано {frame.FrameIndex + 1:N0} кадров; активных TrackId: {tracked.Count}; пересечений: {_crossings.Count:N0}.");
                },
                progress, bufferCapacity: 3, cancellationToken: _cancellation.Token);

            if (result.WasCancelled)
            {
                TxtTrafficStatus.Text = "Анализ отменён. Частичный результат не опубликован.";
                return;
            }
            double duration = _videoDuration > 0 ? _videoDuration : result.DecodedFrameCount / Math.Max(1, result.FramesPerSecond);
            _videoDuration = duration;
            var intervals = BuildIntervals(duration);
            GridTrafficIntervals.ItemsSource = intervals;
            string dbPath = SaveAnalysisToDatabase(duration);
            GridTrafficCrossings.ItemsSource = _crossings;
            TxtTrafficStatus.Text = $"Готово: кадров {result.ProcessedFrameCount:N0}; TrackId { _tracks.Count:N0}; пересечений {_crossings.Count:N0}; БД: {dbPath}. Все осевые классы без отдельного axle-detector помечены NEEDS_REVIEW.";
        }
        catch (OperationCanceledException)
        {
            TxtTrafficStatus.Text = "Анализ отменён.";
        }
        catch (Exception ex)
        {
            TxtTrafficStatus.Text = "Ошибка анализа: " + ex.Message;
            MessageBox.Show(this, ex.Message, "Анализ трафика", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _cancellation?.Dispose();
            _cancellation = null;
            BtnRunAnalysis.IsEnabled = true;
        }
    }

    private void SaveManualReview_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            GridTrafficCrossings.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Cell, true);
            GridTrafficCrossings.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Row, true);
            if (string.IsNullOrWhiteSpace(_analysisId) || string.IsNullOrWhiteSpace(_databasePath))
                throw new InvalidOperationException("Сначала завершите анализ, чтобы создать запись в базе данных.");
            foreach (var row in _crossings)
            {
                if (!Enum.TryParse<TrafficVehicleCategory>(row.Category, true, out var category) ||
                    !Enum.IsDefined(category))
                    throw new InvalidDataException($"Неизвестная категория «{row.Category}» у TrackId {row.TrackId}. Допустимы: {string.Join(", ", Enum.GetNames<TrafficVehicleCategory>())}.");
                if (row.AxleCount.HasValue && row.AxleCount.Value is < 2 or > 12)
                    throw new InvalidDataException($"Число осей у TrackId {row.TrackId} должно быть от 2 до 12.");
                row.ReviewStatus = row.ManualReviewed && row.AxleCount.HasValue ? "CONFIRMED" : "NEEDS_REVIEW";
            }

            var builder = new SqliteConnectionStringBuilder { DataSource = _databasePath, ForeignKeys = true, Pooling = false };
            using var connection = new SqliteConnection(builder.ToString());
            connection.Open();
            using var transaction = connection.BeginTransaction();
            foreach (var row in _crossings.GroupBy(x => x.TrackId).Select(g => g.Last()))
            {
                string dbTrackId = _analysisId + "_" + row.TrackId;
                Execute(connection, transaction, """
                    UPDATE traffic_tracks
                    SET vehicle_category=$category, axle_count=$axles, axle_review_status=$review
                    WHERE analysis_id=$analysis AND tracker_local_id=$local;
                    """, ("$category", row.Category.ToUpperInvariant()),
                    ("$axles", row.AxleCount.HasValue ? (object)row.AxleCount.Value : DBNull.Value),
                    ("$review", row.ReviewStatus), ("$analysis", _analysisId), ("$local", row.TrackId));
                Execute(connection, transaction, """
                    UPDATE traffic_crossings
                    SET vehicle_category=$category, axle_count=$axles
                    WHERE analysis_id=$analysis AND track_id=$track;
                    """, ("$category", row.Category.ToUpperInvariant()),
                    ("$axles", row.AxleCount.HasValue ? (object)row.AxleCount.Value : DBNull.Value),
                    ("$analysis", _analysisId), ("$track", dbTrackId));
            }

            Execute(connection, transaction, "DELETE FROM traffic_interval_totals WHERE analysis_id=$analysis;",
                ("$analysis", _analysisId));
            const int intervalSeconds = 900;
            foreach (var group in _crossings.GroupBy(x => new
            {
                Start = (int)(Math.Floor(x.TimestampSeconds / intervalSeconds) * intervalSeconds),
                x.Direction, x.Category
            }))
            {
                int count = group.Count();
                double exposure = Math.Max(1, Math.Min(intervalSeconds, _videoDuration - group.Key.Start));
                Execute(connection, transaction, """
                    INSERT INTO traffic_interval_totals
                    (analysis_id,interval_start_seconds,interval_duration_seconds,direction,vehicle_category,
                     axle_count,vehicle_count,equivalent_count,vehicles_per_hour,equivalent_per_hour)
                    VALUES ($analysis,$start,$duration,$direction,$category,NULL,$count,$equivalent,$vph,$eph);
                    """, ("$analysis", _analysisId), ("$start", group.Key.Start),
                    ("$duration", (int)Math.Ceiling(exposure)), ("$direction", group.Key.Direction),
                    ("$category", group.Key.Category.ToUpperInvariant()), ("$count", count),
                    ("$equivalent", count), ("$vph", count * 3600.0 / exposure),
                    ("$eph", count * 3600.0 / exposure));
            }
            transaction.Commit();
            GridTrafficIntervals.ItemsSource = BuildIntervals(_videoDuration);
            GridTrafficCrossings.Items.Refresh();
            TxtTrafficStatus.Text = "Ручная проверка сохранена в TrafficAnalysis.sqlite. Неотмеченные или без числа осей записи остаются NEEDS_REVIEW.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Ручная проверка трафика", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private List<TrafficIntervalRow> BuildIntervals(double duration)
    {
        const int intervalSeconds = 900;
        return _crossings.GroupBy(x => new
            {
                Start = (int)(Math.Floor(x.TimestampSeconds / intervalSeconds) * intervalSeconds),
                x.Direction, x.Category
            })
            .OrderBy(g => g.Key.Start).ThenBy(g => g.Key.Direction).ThenBy(g => g.Key.Category)
            .Select(g =>
            {
                double exposure = Math.Max(1, Math.Min(intervalSeconds, duration - g.Key.Start));
                int count = g.Count();
                double equivalent = count; // neutral 1.0 until a project-specific coefficient profile is entered
                return new TrafficIntervalRow(
                    $"{TimeSpan.FromSeconds(g.Key.Start):hh\\:mm}–{TimeSpan.FromSeconds(Math.Min(duration, g.Key.Start + intervalSeconds)):hh\\:mm}",
                    g.Key.Direction, g.Key.Category, count,
                    count * 3600.0 / exposure, equivalent * 3600.0 / exposure,
                    g.All(x => x.ReviewStatus == "CONFIRMED") ? "CONFIRMED" : "NEEDS_REVIEW");
            }).ToList();
    }

    private string SaveAnalysisToDatabase(double duration)
    {
        string dbPath = TrafficObjectDataRootResolver.InitializeTrafficDatabase(_objectId);
        string analysisId = Guid.NewGuid().ToString("N").ToUpperInvariant();
        _analysisId = analysisId;
        _databasePath = dbPath;
        string videoId = Guid.NewGuid().ToString("N").ToUpperInvariant();
        string videoHash;
        using (var stream = File.OpenRead(_videoPath!))
            videoHash = Convert.ToHexString(SHA256.HashData(stream));
        string configuration = JsonSerializer.Serialize(new
        {
            gate = _gate,
            intervalSeconds = 900,
            equivalentFactor = "1.0 provisional; configure before official reporting",
            modelSha256 = ModelSha256,
            modelLicense = "Apache-2.0",
            axleClassifier = "NOT_CONFIGURED; NEEDS_REVIEW"
        });

        var builder = new SqliteConnectionStringBuilder { DataSource = dbPath, ForeignKeys = true, Pooling = false };
        using var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        using var transaction = connection.BeginTransaction();
        Execute(connection, transaction, """
            INSERT INTO traffic_analyses
            (analysis_id, object_id, status, model_name, model_version, configuration_json,
             source_duration_seconds, observed_vehicle_count, created_utc, completed_utc, is_published)
            VALUES ($analysis,$object,'COMPLETED','YOLOX-S COCO',$version,$config,$duration,$count,$created,$completed,0);
            """, ("$analysis", analysisId), ("$object", _objectId), ("$version", ModelVersion),
            ("$config", configuration), ("$duration", duration), ("$count", _tracks.Count),
            ("$created", DateTime.UtcNow.ToString("O")), ("$completed", DateTime.UtcNow.ToString("O")));
        Execute(connection, transaction, """
            INSERT INTO traffic_videos
            (video_id,analysis_id,source_path,source_file_name,sha256,duration_seconds,frame_rate,width,height)
            VALUES ($video,$analysis,$path,$name,$hash,$duration,$fps,$width,$height);
            """, new (string Name, object Value)[]
            {
                ("$video", videoId), ("$analysis", analysisId), ("$path", _videoPath!),
                ("$name", Path.GetFileName(_videoPath!)), ("$hash", videoHash), ("$duration", duration),
                ("$fps", _videoFps), ("$width", _videoWidth), ("$height", _videoHeight)
            });

        var databaseTrackIds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var track in _tracks.Values)
        {
            string id = analysisId + "_" + track.TrackId;
            databaseTrackIds[track.TrackId] = id;
            string category = TrafficVehicleClassifier.MapCategory(track.Label).ToString().ToUpperInvariant();
            Execute(connection, transaction, """
                INSERT INTO traffic_tracks
                (track_id,analysis_id,video_id,tracker_local_id,vehicle_category,axle_count,axle_review_status,
                 first_seen_seconds,last_seen_seconds,confidence)
                VALUES ($track,$analysis,$video,$local,$category,NULL,'NEEDS_REVIEW',$first,$last,$confidence);
                """, ("$track", id), ("$analysis", analysisId), ("$video", videoId),
                ("$local", track.TrackId), ("$category", category), ("$first", track.FirstSeen),
                ("$last", track.LastSeen), ("$confidence", track.Confidence));
        }
        foreach (var crossing in _crossings)
        {
            if (!databaseTrackIds.TryGetValue(crossing.TrackId, out string? trackId)) continue;
            Execute(connection, transaction, """
                INSERT INTO traffic_crossings
                (crossing_id,analysis_id,video_id,track_id,gate_id,direction,crossing_seconds,
                 vehicle_category,axle_count,equivalent_factor,is_counted)
                VALUES ($crossing,$analysis,$video,$track,'GATE_01',$direction,$seconds,$category,NULL,1.0,1);
                """, ("$crossing", Guid.NewGuid().ToString("N").ToUpperInvariant()),
                ("$analysis", analysisId), ("$video", videoId), ("$track", trackId),
                ("$direction", crossing.Direction), ("$seconds", crossing.TimestampSeconds),
                ("$category", crossing.Category.ToUpperInvariant()));
        }

        const int intervalSeconds = 900;
        foreach (var group in _crossings.GroupBy(x => new
        {
            Start = (int)(Math.Floor(x.TimestampSeconds / intervalSeconds) * intervalSeconds),
            x.Direction, x.Category
        }))
        {
            int count = group.Count();
            double exposure = Math.Max(1, Math.Min(intervalSeconds, duration - group.Key.Start));
            Execute(connection, transaction, """
                INSERT INTO traffic_interval_totals
                (analysis_id,interval_start_seconds,interval_duration_seconds,direction,vehicle_category,
                 axle_count,vehicle_count,equivalent_count,vehicles_per_hour,equivalent_per_hour)
                VALUES ($analysis,$start,$duration,$direction,$category,NULL,$count,$equivalent,$vph,$eph);
                """, ("$analysis", analysisId), ("$start", group.Key.Start), ("$duration", (int)Math.Ceiling(exposure)),
                ("$direction", group.Key.Direction), ("$category", group.Key.Category.ToUpperInvariant()),
                ("$count", count), ("$equivalent", count), ("$vph", count * 3600.0 / exposure),
                ("$eph", count * 3600.0 / exposure));
        }
        transaction.Commit();
        return dbPath;
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction transaction,
        string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var parameter in parameters)
            command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private async void ExportCsv_Click(object sender, RoutedEventArgs e) =>
        await ExportCrossingsAsync("CSV", ".csv");

    private async void ExportPosAd_Click(object sender, RoutedEventArgs e) =>
        await ExportCrossingsAsync("ПОС-АД CSV", ".csv");

    private async Task ExportCrossingsAsync(string title, string extension)
    {
        var dialog = new SaveFileDialog { Title = "Экспорт " + title, Filter = "CSV (*.csv)|*.csv", DefaultExt = extension };
        if (dialog.ShowDialog(this) != true) return;
        var csv = new StringBuilder();
        csv.AppendLine("TrackId;Время_с;Направление;Транспорт_COCO;Категория_7;Осность;Статус");
        foreach (var x in _crossings)
            csv.AppendLine(string.Join(";", Q(x.TrackId), N(x.TimestampSeconds), Q(x.Direction),
                Q(x.DetectorLabel), Q(x.Category), x.AxleCount?.ToString(CultureInfo.InvariantCulture) ?? "", Q(x.ReviewStatus)));
        await File.WriteAllTextAsync(dialog.FileName, csv.ToString(), new UTF8Encoding(true));
        TxtTrafficStatus.Text = title + " экспортирован: " + dialog.FileName;
    }

    private async void ExportXlsx_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { Title = "Экспорт XLSX", Filter = "Excel (*.xlsx)|*.xlsx", DefaultExt = ".xlsx" };
        if (dialog.ShowDialog(this) != true) return;
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("Пересечения");
        string[] headers = { "TrackId", "Время, с", "Направление", "COCO label", "Категория", "Осность", "Статус" };
        for (int i = 0; i < headers.Length; i++) sheet.Cell(1, i + 1).Value = headers[i];
        for (int i = 0; i < _crossings.Count; i++)
        {
            var x = _crossings[i];
            sheet.Cell(i + 2, 1).Value = x.TrackId;
            sheet.Cell(i + 2, 2).Value = x.TimestampSeconds;
            sheet.Cell(i + 2, 3).Value = x.Direction;
            sheet.Cell(i + 2, 4).Value = x.DetectorLabel;
            sheet.Cell(i + 2, 5).Value = x.Category;
            sheet.Cell(i + 2, 6).Value = x.AxleCount?.ToString(CultureInfo.InvariantCulture) ?? "Не определено";
            sheet.Cell(i + 2, 7).Value = x.ReviewStatus;
        }
        sheet.Columns().AdjustToContents();
        var summary = workbook.Worksheets.Add("Интенсивность");
        summary.Cell(1, 1).InsertTable(BuildIntervals(_videoDuration));
        summary.Columns().AdjustToContents();
        workbook.SaveAs(dialog.FileName);
        TxtTrafficStatus.Text = "XLSX экспортирован: " + dialog.FileName;
        await Task.CompletedTask;
    }

    private static string Q(string value) => "\"" + (value ?? string.Empty).Replace("\"", "\"\"") + "\"";
    private static string N(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private void CancelAnalysis_Click(object sender, RoutedEventArgs e) => _cancellation?.Cancel();

    protected override void OnClosed(EventArgs e)
    {
        _cancellation?.Cancel();
        _modelSession?.Dispose();
        base.OnClosed(e);
    }

    private sealed class TrafficTrackSummary(string trackId, string label, double firstSeen, double lastSeen, double confidence)
    {
        public string TrackId { get; } = trackId;
        public string Label { get; } = label;
        public double FirstSeen { get; } = firstSeen;
        public double LastSeen { get; set; } = lastSeen;
        public double Confidence { get; set; } = confidence;
    }

    private sealed class TrafficCrossingRow
    {
        public TrafficCrossingRow(string trackId, double timestampSeconds, string direction,
            string detectorLabel, string category, string reviewStatus, double confidence)
        {
            TrackId = trackId; TimestampSeconds = timestampSeconds; Direction = direction;
            DetectorLabel = detectorLabel; Category = category; ReviewStatus = reviewStatus; Confidence = confidence;
        }
        public string TrackId { get; }
        public double TimestampSeconds { get; }
        public string Direction { get; }
        public string DetectorLabel { get; }
        public string Category { get; set; }
        public int? AxleCount { get; set; }
        public bool ManualReviewed { get; set; }
        public string ReviewStatus { get; set; }
        public double Confidence { get; }
    }

    private sealed record TrafficIntervalRow(string Interval, string Direction, string Category, int Count,
        double VehiclesPerHour, double EquivalentPerHour, string ReviewStatus);
}