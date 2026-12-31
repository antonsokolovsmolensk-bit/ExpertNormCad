using ClosedXML.Excel;
using ExpertNormCAD.Core;
using Microsoft.Data.Sqlite;
using Microsoft.ML.OnnxRuntime;
using Microsoft.Win32;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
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
    private const string ModelFileName = "object_detection_yolox_2022nov.onnx";
    private static readonly string[] CocoClasses = (
        "person,bicycle,car,motorcycle,airplane,bus,train,truck,boat,traffic light,fire hydrant,stop sign,parking meter,bench,bird,cat,dog,horse,sheep,cow,elephant,bear,zebra,giraffe,backpack,umbrella,handbag,tie,suitcase,frisbee,skis,snowboard,sports ball,kite,baseball bat,baseball glove,skateboard,surfboard,tennis racket,bottle,wine glass,cup,fork,knife,spoon,bowl,banana,apple,sandwich,orange,broccoli,carrot,hot dog,pizza,donut,cake,chair,couch,potted plant,bed,dining table,toilet,tv,laptop,mouse,remote,keyboard,cell phone,microwave,oven,toaster,sink,refrigerator,book,clock,vase,scissors,teddy bear,hair drier,toothbrush")
        .Split(',');

    private readonly string _objectId;
    private readonly ObservableCollection<TrafficCrossingRow> _crossings = new();
    private readonly Dictionary<string, double> _lastGateCrossingTimes = new(StringComparer.Ordinal);
    private TrafficCrossingRow? _selectedCrossing;
    private readonly Dictionary<string, TrafficTrackSummary> _tracks = new(StringComparer.Ordinal);
    private IReadOnlyList<TrafficVehicleMemoryExample> _vehicleMemory = Array.Empty<TrafficVehicleMemoryExample>();
    private string? _videoPath;
    private string? _modelPath;
    private double _videoFps;
    private double _videoDuration;
    private int _videoWidth;
    private int _videoHeight;
    private TrafficOnnxModelSession? _modelSession;
    private TrafficYoloXOnnxAdapter? _adapter;
    private TrafficGate? _gate;
    private readonly List<TrafficGateDefinition> _gates = new();
    private TrafficGateDefinition? _activeGate;
    private TrafficGatePairSettings? _pairedGateSettings;
    private IReadOnlyList<TrafficGateMovement> _movements = Array.Empty<TrafficGateMovement>();
    private bool _drawGate;
    private System.Windows.Point? _gateFirst;
    private CancellationTokenSource? _cancellation;
    private string? _analysisId;
    private string? _databasePath;
    private bool _isDownloadingModel;
    private readonly string _projectName;
    private readonly System.Windows.Threading.DispatcherTimer _playbackTimer;
    private VideoCapture? _playbackCapture;
    private bool _isUpdatingPlaybackPosition;
    private bool _suppressGateSelectionPrompt;

    public TrafficAnalysisWindow(string objectId, string projectName = "")
    {
        InitializeComponent();
        _playbackTimer = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _playbackTimer.Tick += PlaybackTimer_Tick;
        Closed += (_, _) => StopPlayback(disposeCapture: true);
        _projectName = string.IsNullOrWhiteSpace(projectName) ? "Не указано" : projectName.Trim();
        TxtSiteName.Text = _projectName;
        DateShoot.SelectedDate = DateTime.Today;
        if (string.IsNullOrWhiteSpace(objectId))
            throw new ArgumentException("Для анализа трафика требуется стабильный ObjectId объекта.", nameof(objectId));
        _objectId = objectId;
        LstGates.ItemsSource = _gates;
        GridTrafficCrossings.ItemsSource = _crossings;
        var categoryColumn = GridTrafficCrossings.Columns.OfType<DataGridComboBoxColumn>()
            .FirstOrDefault(c => string.Equals(c.Header?.ToString(), "Категория ТС", StringComparison.Ordinal));
        if (categoryColumn != null)
            categoryColumn.ItemsSource = Enum.GetValues<TrafficVehicleCategory>()
                .Select(c => new TrafficCategoryOption(c.ToString(), TrafficReportingRules.GetCategoryDisplayName(c)))
                .ToArray();
        var axleColumn = GridTrafficCrossings.Columns.OfType<DataGridComboBoxColumn>()
            .FirstOrDefault(c => string.Equals(c.Header?.ToString(), "Осность", StringComparison.Ordinal));
        if (axleColumn != null)
            axleColumn.ItemsSource = new[]
            {
                new TrafficAxleOption(2, "2"), new TrafficAxleOption(3, "3"),
                new TrafficAxleOption(4, "4"), new TrafficAxleOption(5, "5"),
                new TrafficAxleOption(6, "6+")
            };
        string db = TrafficObjectDataRootResolver.InitializeTrafficDatabase(objectId);
        _databasePath = db;
        _vehicleMemory = TrafficVehicleMemoryStore.LoadExamples(db, objectId);
        TxtTrafficStatus.Text = "Изолированная база объекта: " + db + $" · примеров памяти: {_vehicleMemory.Count}";
        Loaded += TrafficAnalysisWindow_Loaded;
    }

    private async void TrafficAnalysisWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= TrafficAnalysisWindow_Loaded;
        string sharedModelPath = TrafficObjectDataRootResolver.GetSharedTrafficModelPath();
        string legacyModelPath = Path.Combine(TrafficObjectDataRootResolver.GetLocalDataRoot(),
            "Traffic", _objectId, "Models", ModelFileName);
        try
        {
            if (!File.Exists(sharedModelPath) && File.Exists(legacyModelPath))
            {
                VerifySha256(legacyModelPath);
                Directory.CreateDirectory(Path.GetDirectoryName(sharedModelPath)!);
                File.Copy(legacyModelPath, sharedModelPath, overwrite: false);
            }

            if (!File.Exists(sharedModelPath))
            {
                TxtTrafficStatus.Text = "YOLOX-S ещё не загружена. Нажмите «Скачать YOLOX-S» один раз — модель сохранится для всех объектов и обновлений.";
                return;
            }

            VerifySha256(sharedModelPath);
            await LoadModelAsync(sharedModelPath);
            TxtTrafficStatus.Text = "YOLOX-S автоматически загружена из постоянного хранилища пользователя.";
        }
        catch (Exception ex)
        {
            TxtTrafficStatus.Text = "Не удалось автоматически загрузить сохранённую YOLOX-S: " + ex.Message;
        }
    }

    private async void DownloadModel_Click(object sender, RoutedEventArgs e)
    {
        if (_isDownloadingModel) return;
        _isDownloadingModel = true;
        BtnDownloadModel.IsEnabled = false;
        try
        {
            string modelDirectory = TrafficObjectDataRootResolver.GetSharedTrafficModelDirectory();
            Directory.CreateDirectory(modelDirectory);
            string destination = Path.Combine(modelDirectory, ModelFileName);
            if (File.Exists(destination))
            {
                try { VerifySha256(destination); }
                catch { File.Delete(destination); }
            }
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
        finally
        {
            _isDownloadingModel = false;
            BtnDownloadModel.IsEnabled = true;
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
            ConfidenceThreshold: 0.15, NmsThreshold: 0.45, ClassAgnosticNms: false);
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
            StopPlayback(disposeCapture: true);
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
            _isUpdatingPlaybackPosition = true;
            SldVideoPosition.Minimum = 0;
            SldVideoPosition.Maximum = Math.Max(0, frameCount > 0 ? frameCount - 1 : 0);
            SldVideoPosition.Value = 0;
            SldVideoPosition.IsEnabled = frameCount > 1;
            _isUpdatingPlaybackPosition = false;
            UpdatePlaybackTime(0);
            if (_videoDuration > 0)
                TxtEndTime.Text = TimeSpan.FromSeconds(_videoDuration).ToString(@"hh\:mm");
            using var frame = new Mat();
            if (!capture.Read(frame) || frame.Empty()) throw new InvalidDataException("Не удалось прочитать первый кадр видео.");
            ShowFrame(frame);
            BtnVideoPlay.Content = "▶ Воспроизвести";
            _gate = null;
            _gateFirst = null;
            foreach (var gateDefinition in _gates) gateDefinition.Gate = null;
            RefreshGateList();
            RedrawGate();
            TxtVideoInfo.Text = $"{Path.GetFileName(_videoPath)} · {_videoWidth}×{_videoHeight} · {_videoFps:0.###} FPS · {TimeSpan.FromSeconds(_videoDuration):hh\\:mm\\:ss}";
            TxtTrafficStatus.Text = "Видео загружено. Нажмите «Воспроизвести» для просмотра или «Новый створ» — чтобы сразу задать линию.";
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

    private void VideoPlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_playbackTimer.IsEnabled)
        {
            _playbackTimer.Stop();
            BtnVideoPlay.Content = "▶ Воспроизвести";
            return;
        }
        if (string.IsNullOrWhiteSpace(_videoPath))
        {
            TxtTrafficStatus.Text = "Сначала выберите видео.";
            return;
        }
        try
        {
            _selectedCrossing = null;
            RedrawGate();
            _playbackCapture ??= new VideoCapture(_videoPath, VideoCaptureAPIs.ANY);
            if (!_playbackCapture.IsOpened())
                throw new InvalidOperationException("Не удалось открыть видеопоток. Проверьте контейнер и доступный видеокодек FFmpeg/OpenCV.");
            long targetFrame = (long)Math.Clamp(SldVideoPosition.Value, 0, Math.Max(0, SldVideoPosition.Maximum));
            if (targetFrame >= SldVideoPosition.Maximum) targetFrame = 0;
            _playbackCapture.Set(VideoCaptureProperties.PosFrames, targetFrame);
            using var frame = new Mat();
            if (!_playbackCapture.Read(frame) || frame.Empty())
                throw new InvalidDataException("Декодер не смог прочитать кадр для воспроизведения.");
            ShowFrame(frame);
            _isUpdatingPlaybackPosition = true;
            SldVideoPosition.Value = targetFrame;
            _isUpdatingPlaybackPosition = false;
            UpdatePlaybackTime(targetFrame);
            _playbackTimer.Interval = TimeSpan.FromMilliseconds(
                Math.Clamp(1000.0 / Math.Max(1.0, _videoFps), 15.0, 100.0));
            _playbackTimer.Start();
            BtnVideoPlay.Content = "⏸ Пауза";
            RedrawGate();
        }
        catch (Exception ex)
        {
            StopPlayback(disposeCapture: true);
            TxtTrafficStatus.Text = "Не удалось запустить видео: " + ex.Message;
            MessageBox.Show(this, ex.Message, "Просмотр видео", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void PlaybackTimer_Tick(object? sender, EventArgs e)
    {
        if (_playbackCapture == null) { StopPlayback(disposeCapture: false); return; }
        using var frame = new Mat();
        if (!_playbackCapture.Read(frame) || frame.Empty())
        {
            StopPlayback(disposeCapture: false);
            return;
        }
        ShowFrame(frame);
        double position = Math.Max(0, _playbackCapture.Get(VideoCaptureProperties.PosFrames) - 1);
        _isUpdatingPlaybackPosition = true;
        SldVideoPosition.Value = Math.Clamp(position, SldVideoPosition.Minimum, SldVideoPosition.Maximum);
        _isUpdatingPlaybackPosition = false;
        UpdatePlaybackTime(position);
        RedrawGate();
    }

    private void VideoPosition_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingPlaybackPosition || _playbackTimer.IsEnabled || string.IsNullOrWhiteSpace(_videoPath))
            return;
        try
        {
            _playbackCapture ??= new VideoCapture(_videoPath, VideoCaptureAPIs.ANY);
            if (!_playbackCapture.IsOpened()) return;
            _selectedCrossing = null;
            long targetFrame = (long)Math.Clamp(e.NewValue, 0, Math.Max(0, SldVideoPosition.Maximum));
            _playbackCapture.Set(VideoCaptureProperties.PosFrames, targetFrame);
            using var frame = new Mat();
            if (_playbackCapture.Read(frame) && !frame.Empty())
            {
                ShowFrame(frame);
                UpdatePlaybackTime(targetFrame);
                RedrawGate();
            }
        }
        catch (Exception ex)
        {
            TxtTrafficStatus.Text = "Ошибка перемотки видео: " + ex.Message;
        }
    }

    private void UpdatePlaybackTime(double frameIndex)
    {
        double seconds = frameIndex / Math.Max(1.0, _videoFps);
        TxtPlaybackTime.Text = $"{TimeSpan.FromSeconds(Math.Max(0, seconds)):hh\\:mm\\:ss} / {TimeSpan.FromSeconds(Math.Max(0, _videoDuration)):hh\\:mm\\:ss}";
    }

    private void StopPlayback(bool disposeCapture)
    {
        _playbackTimer.Stop();
        BtnVideoPlay.Content = "▶ Воспроизвести";
        if (disposeCapture && _playbackCapture != null)
        {
            _playbackCapture.Release();
            _playbackCapture.Dispose();
            _playbackCapture = null;
        }
    }

    private void AddGate_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_videoPath))
        {
            MessageBox.Show(this, "Сначала выберите видео — новый створ сразу перейдёт к рисованию линии.", "Создание створа",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string name = TxtGateName.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            MessageBox.Show(this, "Введите название подхода, например «Луч 1».", "Добавление створа",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_gates.Any(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, "Подход с таким названием уже существует.", "Добавление створа",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string entryDirection = (CmbGateEntryDirection.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "FORWARD";
        var definition = new TrafficGateDefinition("GATE_" + (_gates.Count + 1).ToString("D2", CultureInfo.InvariantCulture),
            name, entryDirection);
        _gates.Add(definition);
        _activeGate = definition;
        RefreshGateList();
        _suppressGateSelectionPrompt = true;
        try { LstGates.SelectedItem = definition; }
        finally { _suppressGateSelectionPrompt = false; }
        _gate = null;
        _drawGate = true;
        _gateFirst = null;
        TxtGateName.Text = "Луч " + (_gates.Count + 1).ToString(CultureInfo.InvariantCulture);
        TxtTrafficStatus.Text = $"Создан подход «{name}». Теперь щёлкните две точки линии на кадре.";
    }

    private void GateSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _activeGate = LstGates.SelectedItem as TrafficGateDefinition;
        _gate = _activeGate?.Gate;
        _drawGate = false;
        _gateFirst = null;
        RefreshGateList();
        RedrawGate();
        if (!_suppressGateSelectionPrompt && _activeGate?.Gate.HasValue == true)
            PromptForControlGate(_activeGate);
    }

    private void RefreshGateList()
    {
        LstGates.Items.Refresh();
    }

    private void PromptForControlGate(TrafficGateDefinition primary)
    {
        var candidates = _gates.Where(g => !ReferenceEquals(g, primary) && g.Gate.HasValue).ToArray();
        if (candidates.Length == 0)
        {
            TxtTrafficStatus.Text = $"Луч «{primary.Name}» выбран. Чтобы назначить проверочный, сначала задайте линию второго луча.";
            return;
        }

        var dialog = new System.Windows.Window
        {
            Title = "Привязать проверочный луч",
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 410,
            Height = 190,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 39)),
            Foreground = Brushes.White
        };
        var layout = new StackPanel { Margin = new Thickness(16) };
        layout.Children.Add(new TextBlock
        {
            Text = $"Основной луч: {primary.Name}. Выберите второй луч, который будет проверочным.",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });
        var selector = new ComboBox
        {
            ItemsSource = candidates,
            DisplayMemberPath = "Name",
            SelectedItem = _pairedGateSettings?.PrimaryGateId == primary.GateId
                ? candidates.FirstOrDefault(g => g.GateId == _pairedGateSettings.ControlGateId)
                : candidates.FirstOrDefault(),
            MinHeight = 28,
            Margin = new Thickness(0, 0, 0, 14)
        };
        if (selector.SelectedItem == null) selector.SelectedIndex = 0;
        layout.Children.Add(selector);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var bind = new Button { Content = "Привязать", MinWidth = 100, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
        var cancel = new Button { Content = "Отмена", MinWidth = 90, Padding = new Thickness(10, 5, 10, 5), IsCancel = true };
        bind.Click += (_, _) => { if (selector.SelectedItem != null) dialog.DialogResult = true; };
        buttons.Children.Add(bind);
        buttons.Children.Add(cancel);
        layout.Children.Add(buttons);
        dialog.Content = layout;

        if (dialog.ShowDialog() == true && selector.SelectedItem is TrafficGateDefinition control)
        {
            _pairedGateSettings = new TrafficGatePairSettings(primary.GateId, control.GateId, 0.20, 60.0);
            TxtTrafficStatus.Text = $"Проверочный луч «{control.Name}» привязан к «{primary.Name}». Он только подтверждает проход; в подсчёт включается один проход по основному лучу.";
        }
        else
        {
            TxtTrafficStatus.Text = $"Луч «{primary.Name}» выбран. Привязка проверочного луча не изменена.";
        }
    }

    private void DrawGate_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_videoPath))
        {
            MessageBox.Show(this, "Сначала выберите видео.", "Створ", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_activeGate == null)
        {
            MessageBox.Show(this, "Сначала создайте новый створ или выберите существующий в списке.", "Створ",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _drawGate = true;
        _gateFirst = null;
        TxtTrafficStatus.Text = $"Подход «{_activeGate.Name}»: щёлкните две точки линии. { _activeGate.EntryDirection } означает въезд на перекрёсток.";
    }

    private void ClearGate_Click(object sender, RoutedEventArgs e)
    {
        _drawGate = false;
        _gateFirst = null;
        _gate = null;
        if (_activeGate != null)
        {
            _activeGate.Gate = null;
            _activeGate.CurrentFrameGate = null;
            if (_pairedGateSettings != null && (_pairedGateSettings.PrimaryGateId == _activeGate.GateId || _pairedGateSettings.ControlGateId == _activeGate.GateId))
                _pairedGateSettings = null;
        }
        RefreshGateList();
        RedrawGate();
        TxtTrafficStatus.Text = "Линия выбранного подхода сброшена. Сам подход и его направление сохранены.";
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
            if (_activeGate != null) _activeGate.Gate = _gate;
            RefreshGateList();
            RedrawGate();
            TxtTrafficStatus.Text = _gate.HasValue
                ? $"Створ «{_activeGate?.Name}» задан: A→B ({_gate.Value.X1:0.0},{_gate.Value.Y1:0.0}) → ({_gate.Value.X2:0.0},{_gate.Value.Y2:0.0})."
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
        foreach (var definition in _gates.Where(g => g.Gate.HasValue))
        {
            var gate = definition.CurrentFrameGate ?? definition.Gate!.Value;
            bool selected = ReferenceEquals(definition, _activeGate);
            var a = MapVideoToOverlay(gate.X1, gate.Y1);
            var b = MapVideoToOverlay(gate.X2, gate.Y2);
            PreviewOverlay.Children.Add(new System.Windows.Shapes.Line
            {
                X1 = a.X, Y1 = a.Y, X2 = b.X, Y2 = b.Y,
                Stroke = selected ? Brushes.OrangeRed : Brushes.DeepSkyBlue,
                StrokeThickness = selected ? 3 : 2
            });
            var label = new TextBlock
            {
                Text = definition.Name,
                Foreground = selected ? Brushes.OrangeRed : Brushes.LightSkyBlue,
                Background = new SolidColorBrush(Color.FromArgb(180, 15, 23, 42)),
                FontWeight = FontWeights.Bold,
                Padding = new Thickness(3, 1, 3, 1)
            };
            PreviewOverlay.Children.Add(label);
            Canvas.SetLeft(label, (a.X + b.X) / 2 + 5);
            Canvas.SetTop(label, (a.Y + b.Y) / 2 + 5);
            PreviewOverlay.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = 9, Height = 9, Fill = Brushes.LimeGreen
            });
            Canvas.SetLeft(PreviewOverlay.Children[^1], a.X - 4.5);
            Canvas.SetTop(PreviewOverlay.Children[^1], a.Y - 4.5);
            PreviewOverlay.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = 9, Height = 9, Fill = Brushes.Gold
            });
            Canvas.SetLeft(PreviewOverlay.Children[^1], b.X - 4.5);
            Canvas.SetTop(PreviewOverlay.Children[^1], b.Y - 4.5);
        }
        if (_selectedCrossing != null)
        {
            var box = _selectedCrossing.Box;
            var topLeft = MapVideoToOverlay(box.Left, box.Top);
            var bottomRight = MapVideoToOverlay(box.Right, box.Bottom);
            var highlight = new System.Windows.Shapes.Rectangle
            {
                Width = Math.Max(1, bottomRight.X - topLeft.X),
                Height = Math.Max(1, bottomRight.Y - topLeft.Y),
                Stroke = Brushes.Yellow,
                StrokeThickness = 3,
                Fill = new SolidColorBrush(Color.FromArgb(28, 250, 204, 21)),
                IsHitTestVisible = false
            };
            PreviewOverlay.Children.Add(highlight);
            Canvas.SetLeft(highlight, topLeft.X);
            Canvas.SetTop(highlight, topLeft.Y);
            var caption = new TextBlock
            {
                Text = $"Track {_selectedCrossing.TrackId} · {_selectedCrossing.DetectorLabel} · {_selectedCrossing.Confidence:P0}",
                Foreground = Brushes.Black,
                Background = Brushes.Yellow,
                FontWeight = FontWeights.Bold,
                Padding = new Thickness(4, 2, 4, 2),
                IsHitTestVisible = false
            };
            PreviewOverlay.Children.Add(caption);
            Canvas.SetLeft(caption, topLeft.X);
            Canvas.SetTop(caption, Math.Max(0, topLeft.Y - 24));
        }
    }

    private void GridTrafficCrossings_Sorting(object sender, DataGridSortingEventArgs e)
    {
        if (!string.Equals(e.Column.Header?.ToString(), "Track ID", StringComparison.Ordinal)) return;
        e.Handled = true;
        var direction = e.Column.SortDirection == ListSortDirection.Ascending
            ? ListSortDirection.Descending : ListSortDirection.Ascending;
        int CompareTrackIds(string left, string right)
        {
            static (string Prefix, long Number, bool HasNumber) Parse(string value)
            {
                int index = value.Length;
                while (index > 0 && char.IsDigit(value[index - 1])) index--;
                if (index == value.Length || !long.TryParse(value.AsSpan(index), NumberStyles.None,
                    CultureInfo.InvariantCulture, out long number)) return (value, 0, false);
                return (value[..index], number, true);
            }
            var a = Parse(left); var b = Parse(right);
            if (a.HasNumber && b.HasNumber && string.Equals(a.Prefix, b.Prefix, StringComparison.OrdinalIgnoreCase))
                return a.Number.CompareTo(b.Number);
            return string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
        }
        var comparer = Comparer<TrafficCrossingRow>.Create((a, b) => CompareTrackIds(a.TrackId, b.TrackId));
        var ordered = direction == ListSortDirection.Ascending
            ? _crossings.OrderBy(x => x, comparer).ToArray()
            : _crossings.OrderByDescending(x => x, comparer).ToArray();
        _crossings.Clear();
        foreach (var row in ordered) _crossings.Add(row);
        e.Column.SortDirection = direction;
    }

    private void GridTrafficCrossings_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GridTrafficCrossings.SelectedItem is not TrafficCrossingRow row || string.IsNullOrWhiteSpace(_videoPath))
            return;
        _selectedCrossing = row;
        _playbackTimer.Stop();
        BtnVideoPlay.Content = "▶ Воспроизвести";
        try
        {
            _playbackCapture ??= new VideoCapture(_videoPath, VideoCaptureAPIs.ANY);
            if (!_playbackCapture.IsOpened())
                throw new InvalidOperationException("Не удалось открыть видео для перехода к событию.");
            long targetFrame = Math.Clamp(row.FrameIndex, 0, (long)Math.Max(0, SldVideoPosition.Maximum));
            _playbackCapture.Set(VideoCaptureProperties.PosFrames, targetFrame);
            using var frame = new Mat();
            if (!_playbackCapture.Read(frame) || frame.Empty())
                throw new InvalidDataException($"Не удалось декодировать кадр {targetFrame} события.");
            ShowFrame(frame);
            _isUpdatingPlaybackPosition = true;
            SldVideoPosition.Value = targetFrame;
            _isUpdatingPlaybackPosition = false;
            UpdatePlaybackTime(targetFrame);
            RedrawGate();
            BtnVideoPlay.Content = "▶ Воспроизвести";
            TxtTrafficStatus.Text = $"Событие: кадр {row.FrameIndex:N0}, {row.TimeDisplay}, Track ID {row.TrackId}, {row.DetectorLabel}, уверенность {row.Confidence:P1}. Кадр показан неподвижно; воспроизведение остановлено.";
        }
        catch (Exception ex)
        {
            TxtTrafficStatus.Text = "Не удалось перейти к событию: " + ex.Message;
        }
    }

    private async void RunAnalysis_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_videoPath) || _modelSession == null || _adapter == null ||
            !_gates.Any(g => g.Gate.HasValue))
        {
            MessageBox.Show(this, "Требуются видео, проверенная YOLOX-S модель и хотя бы один нарисованный створ.", "Анализ трафика", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        BtnRunAnalysis.IsEnabled = false;
        // The visible preview is operator-controlled and must remain frozen while
        // the independent analysis decoder processes frames in the background.
        _playbackTimer.Stop();
        BtnVideoPlay.Content = "▶ Воспроизвести";
        _crossings.Clear();
        _lastGateCrossingTimes.Clear();
        _tracks.Clear();
        _movements = Array.Empty<TrafficGateMovement>();
        GridTrafficIntervals.ItemsSource = null;
        _selectedCrossing = null;
        _analysisId = null;
        _databasePath = null;
        _cancellation = new CancellationTokenSource();
        try
        {
            _databasePath = TrafficObjectDataRootResolver.InitializeTrafficDatabase(_objectId);
            _vehicleMemory = TrafficVehicleMemoryStore.LoadExamples(_databasePath, _objectId);
            var tracker = new TrafficByteTrack(lowThreshold: 0.15);
            var gateDetector = new TrafficGateCrossingDetector();
            using var cameraStabilizer = new TrafficCameraMotionStabilizer();
            foreach (var gateDefinition in _gates) gateDefinition.CurrentFrameGate = gateDefinition.Gate;
            var pairReconciler = _pairedGateSettings != null &&
                _gates.Any(g => g.GateId == _pairedGateSettings.PrimaryGateId && g.Gate.HasValue) &&
                _gates.Any(g => g.GateId == _pairedGateSettings.ControlGateId && g.Gate.HasValue)
                    ? new TrafficPairedGateReconciler(_pairedGateSettings) : null;
            var pairRowsByKey = new Dictionary<string, TrafficCrossingRow>(StringComparer.Ordinal);
            bool cameraMotionWasUntrusted = false;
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
                    var cameraMotion = cameraStabilizer.Update(bgr, tracked.Select(t => t.Box).ToArray());
                    bool suppressCrossingsForFrame = !cameraMotion.Applied;
                    if (cameraMotion.Applied)
                    {
                        gateDetector.ApplyFrameTransform(cameraMotion.Transform);
                        foreach (var gateDefinition in _gates)
                            if (gateDefinition.CurrentFrameGate.HasValue)
                                gateDefinition.CurrentFrameGate = cameraMotion.Transform.Apply(gateDefinition.CurrentFrameGate.Value);

                        if (cameraMotionWasUntrusted)
                        {
                            // Do not infer vehicle movement across frames where camera
                            // compensation was unavailable. Rebase current observations
                            // without emitting a crossing on the reacquisition frame.
                            foreach (var gateDefinition in _gates)
                            {
                                if (gateDefinition.CurrentFrameGate is not TrafficGate frameGate) continue;
                                gateDetector.RebaseTracks(gateDefinition.GateId, frameGate,
                                    tracked, frame.TimestampSeconds);
                            }
                            cameraMotionWasUntrusted = false;
                            suppressCrossingsForFrame = true;
                        }
                    }
                    else
                    {
                        cameraMotionWasUntrusted = true;
                    }

                    // No ShowFrame call here: analysis must never animate or replace the
                    // paused operator preview. The journal is the only analysis action
                    // that seeks the visible frame.

                    foreach (var item in tracked)
                    {
                        if (!_tracks.TryGetValue(item.TrackId, out var summary))
                            _tracks[item.TrackId] = summary = new TrafficTrackSummary(item.TrackId, item.Label,
                                frame.TimestampSeconds, frame.TimestampSeconds, item.Confidence);
                        summary.LastSeen = frame.TimestampSeconds;
                        summary.Confidence = Math.Max(summary.Confidence, item.Confidence);
                        foreach (var gateDefinition in _gates.Where(g => g.Gate.HasValue))
                        {
                            if (suppressCrossingsForFrame) continue;
                            var frameGate = gateDefinition.CurrentFrameGate ?? gateDefinition.Gate;
                            if (!frameGate.HasValue) continue;
                            var crossing = gateDetector.Observe(gateDefinition.GateId, frameGate.Value,
                                item, frame.TimestampSeconds);
                            if (crossing == null) continue;
                            var category = TrafficVehicleClassifier.RefineDetectorCategory(
                                crossing.VehicleLabel, crossing.Confidence, item.Box, bgr.Width, bgr.Height);
                            TrafficAxleEvidence evidence;
                            int? suggestedAxleCount = null;
                            string detectorAxleReason = string.Empty;
                            if (category is TrafficVehicleCategory.TwoAxleHeavyTruck or
                                TrafficVehicleCategory.ThreeOrFourAxleTruck or TrafficVehicleCategory.FivePlusAxleRoadTrain or
                                TrafficVehicleCategory.Bus)
                            {
                                var wheels = TrafficWheelArchDetector.Detect(bgr, item.Box);
                                suggestedAxleCount = wheels.EstimatedAxleCount >= 2 ? Math.Clamp(wheels.EstimatedAxleCount, 2, 6) : null;
                                detectorAxleReason = wheels.ReviewReason;
                                bool overlapped = tracked.Any(other => other.TrackId != item.TrackId &&
                                    item.Box.IntersectionOverUnion(other.Box) > 0.08);
                                evidence = new TrafficAxleEvidence(wheels.EstimatedAxleCount, wheels.Confidence,
                                    wheels.WheelsOccluded || overlapped, VehicleFullyVisible: !overlapped &&
                                    item.Box.Left >= 0 && item.Box.Top >= 0 && item.Box.Right <= bgr.Width && item.Box.Bottom <= bgr.Height);
                                if (category is TrafficVehicleCategory.TwoAxleHeavyTruck)
                                    category = TrafficVehicleClassifier.MapTruckCategory(wheels.EstimatedAxleCount > 0
                                        ? wheels.EstimatedAxleCount : null);
                            }
                            else
                                evidence = new TrafficAxleEvidence(2, 0.95, WheelsOccluded: false, VehicleFullyVisible: true);

                            var classification = TrafficVehicleClassifier.Classify(category, crossing.Confidence, evidence);
                            var memorySample = CaptureVehicleMemorySample(bgr, item.Box);
                            double aspectRatio = item.Box.Width / Math.Max(1.0, item.Box.Height);
                            var memoryMatch = TrafficVehicleMemoryStore.FindMatch(
                                _vehicleMemory, memorySample.Fingerprint, aspectRatio);
                            if (memoryMatch != null)
                            {
                                category = memoryMatch.Category;
                                classification = new TrafficVehicleClassification(category, memoryMatch.AxleCount,
                                    TrafficAxleReviewStatus.Confirmed, Math.Max(crossing.Confidence, 0.98),
                                    1.0, "MEMORY_MATCH");
                            }
                            string axleReviewReason = memoryMatch != null ? "MEMORY_MATCH" :
                                !string.IsNullOrWhiteSpace(detectorAxleReason)
                                    ? detectorAxleReason : classification.ReviewReason;
                            if (_tracks.TryGetValue(crossing.TrackId, out var trackSummary))
                            {
                                trackSummary.Category = category;
                                trackSummary.AxleCount = classification.AxleCount;
                                trackSummary.AxleStatus = classification.AxleStatus == TrafficAxleReviewStatus.NeedsReview
                                    ? "NEEDS_REVIEW" : "CONFIRMED";
                            }
                            string headwayKey = crossing.GateId + "|" + crossing.Direction;
                            double? headwaySeconds = _lastGateCrossingTimes.TryGetValue(headwayKey, out double previousCrossing)
                                ? Math.Max(0, crossing.TimestampSeconds - previousCrossing) : null;
                            _lastGateCrossingTimes[headwayKey] = crossing.TimestampSeconds;
                            string normalizedPairDirection = string.Equals(crossing.Direction.ToString(), gateDefinition.EntryDirection, StringComparison.OrdinalIgnoreCase)
                                ? "INBOUND" : "OUTBOUND";
                            var pairResult = pairReconciler?.Observe(crossing, normalizedPairDirection)
                                ?? new TrafficGatePairResult(false, true, "PAIR_NOT_APPLICABLE");
                            string physicalPassageId = string.IsNullOrWhiteSpace(crossing.PhysicalPassageId)
                                ? crossing.TrackId : crossing.PhysicalPassageId;
                            var crossingRow = new TrafficCrossingRow(
                                crossing.TrackId, physicalPassageId, crossing.GateId, crossing.TimestampSeconds, crossing.Direction.ToString().ToUpperInvariant(),
                                crossing.VehicleLabel, category.ToString(),
                                classification.AxleStatus == TrafficAxleReviewStatus.NeedsReview ? "NEEDS_REVIEW" : "CONFIRMED",
                                crossing.Confidence, classification.AxleCount, frame.FrameIndex, item.Box,
                                axleReviewReason, classification.AxleConfidence, suggestedAxleCount, headwaySeconds,
                                memorySample.Fingerprint, memorySample.CropJpeg, aspectRatio);
                            crossingRow.ManualReviewed = classification.AxleStatus == TrafficAxleReviewStatus.Confirmed;
                            crossingRow.PairDirectionKey = normalizedPairDirection;
                            crossingRow.IsCounted = !pairResult.PairConfigured ||
                                pairReconciler?.IsCountable(crossing.GateId, crossing.TrackId,
                                    normalizedPairDirection, physicalPassageId) == true;
                            crossingRow.PairStatus = !pairResult.PairConfigured ? "—" :
                                !pairResult.Confirmed
                                    ? (crossing.GateId == _pairedGateSettings!.PrimaryGateId
                                        ? "Ожидает проверочный луч" : "Ожидает основной луч")
                                    : crossing.GateId == _pairedGateSettings!.PrimaryGateId
                                        ? "Подтверждено проверочным лучом"
                                        : "Проверочный проход · не считать отдельно";
                            string pairRowKey = crossing.GateId + "|" + physicalPassageId + "|" + normalizedPairDirection;
                            pairRowsByKey[pairRowKey] = crossingRow;
                            if (pairResult.Confirmed && pairResult.MatchedGateId != null)
                            {
                                string partnerKey = pairResult.MatchedGateId + "|" + physicalPassageId + "|" + normalizedPairDirection;
                                if (pairRowsByKey.TryGetValue(partnerKey, out var partnerRow))
                                {
                                    partnerRow.IsCounted = pairReconciler.IsCountable(
                                        partnerRow.GateId, partnerRow.TrackId,
                                        partnerRow.PairDirectionKey, partnerRow.PhysicalPassageId);
                                    partnerRow.PairStatus = partnerRow.GateId == _pairedGateSettings.PrimaryGateId
                                        ? "Подтверждено проверочным лучом"
                                        : "Проверочный проход · не считать отдельно";
                                }
                            }
                            // Marshal each event to the UI-bound collection immediately; the analysis decoder keeps running independently.
                            await Dispatcher.InvokeAsync(() => _crossings.Add(crossingRow));
                        }
                    }
                    if (frame.FrameIndex % 100 == 0)
                        await Dispatcher.InvokeAsync(() => TxtTrafficStatus.Text =
                            $"Обработано {frame.FrameIndex + 1:N0} кадров; активных TrackId: {tracked.Count}; пересечений: {_crossings.Count:N0}." +
                            (suppressCrossingsForFrame ? " Створы временно не учитываются: камера не стабилизирована." : string.Empty));
                },
                progress, bufferCapacity: 3, cancellationToken: _cancellation.Token);

            if (result.WasCancelled)
            {
                TxtTrafficStatus.Text = "Анализ отменён. Частичный результат не опубликован.";
                return;
            }
            if (pairReconciler != null && _pairedGateSettings != null)
            {
                foreach (var row in pairRowsByKey.Values.Distinct())
                {
                    if (row.GateId != _pairedGateSettings.PrimaryGateId && row.GateId != _pairedGateSettings.ControlGateId)
                        continue;
                    if (!pairReconciler.IsConfirmed(row.GateId, row.TrackId, row.PairDirectionKey, row.PhysicalPassageId))
                    {
                        row.IsCounted = false;
                        row.PairStatus = "Нет подтверждения второго створа · кандидат";
                    }
                }
                GridTrafficCrossings.Items.Refresh();
            }
            foreach (var gateDefinition in _gates) gateDefinition.CurrentFrameGate = null;
            RedrawGate();
            double duration = _videoDuration > 0 ? _videoDuration : result.DecodedFrameCount / Math.Max(1, result.FramesPerSecond);
            _videoDuration = duration;
            var intervals = BuildIntervals(duration);
            GridTrafficIntervals.ItemsSource = intervals;
            _movements = BuildGateMovements();
            string dbPath = SaveAnalysisToDatabase(duration);
            if (_crossings.Any(x => x.ManualCorrected))
                PersistCurrentReview();
            TxtTrafficStatus.Text = $"Готово: кадров {result.ProcessedFrameCount:N0}; уникальных ТС, пересёкших створы {IntersectionTrackCount:N0}; пересечений створов {_crossings.Count:N0}; пар «въезд→выезд» {_movements.Count:N0}; БД: {dbPath}. Оценка осей грузовых ТС и автобусов предварительная по колёсным аркам; до ручного подтверждения все такие события остаются NEEDS_REVIEW.";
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
            GridTrafficCrossings.CommitEdit(DataGridEditingUnit.Cell, true);
            GridTrafficCrossings.CommitEdit(DataGridEditingUnit.Row, true);
            if (string.IsNullOrWhiteSpace(_analysisId) || string.IsNullOrWhiteSpace(_databasePath))
                throw new InvalidOperationException("Сначала завершите анализ, чтобы создать запись в базе данных.");

            var reviews = new List<TrafficManualReviewRecord>();
            foreach (var row in _crossings.GroupBy(x => x.TrackId, StringComparer.Ordinal).Select(g => g.Last()))
            {
                if (!Enum.TryParse<TrafficVehicleCategory>(row.Category, true, out var category) ||
                    !Enum.IsDefined(category))
                    throw new InvalidDataException($"Неизвестная категория «{row.Category}» у TrackId {row.TrackId}.");
                if (row.AxleCount.HasValue && row.AxleCount.Value is < 2 or > 6)
                    throw new InvalidDataException($"Число осей у TrackId {row.TrackId} должно быть от 2 до 6 (значение 6 означает 6+).");
                row.Category = category.ToString();
                reviews.Add(new TrafficManualReviewRecord(row.TrackId, category, row.AxleCount, row.ManualReviewed,
                    row.MemoryFingerprint, row.MemoryCropJpeg, row.AspectRatio, row.DetectorLabel, row.Confidence, row.ManualCorrected, row.IsCounted));
            }

            var saved = TrafficAnalysisStore.SaveManualReview(_databasePath, _analysisId,
                reviews, _videoDuration, intervalSeconds: 900);
            _vehicleMemory = TrafficVehicleMemoryStore.LoadExamples(_databasePath, _objectId);
            foreach (var row in _crossings)
                row.ReviewStatus = row.ManualReviewed && row.AxleCount.HasValue ? "CONFIRMED" : "NEEDS_REVIEW";
            GridTrafficIntervals.ItemsSource = BuildIntervals(_videoDuration);
            GridTrafficCrossings.Items.Refresh();
            TxtTrafficStatus.Text = $"Проверка сохранена: tracks={saved.UpdatedTracks}, crossings={saved.UpdatedCrossings}, строк отчёта={saved.IntervalRows}; память ТС: {_vehicleMemory.Count} подтверждённых примеров.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Ручная проверка трафика", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void GridTrafficCrossings_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.EditAction != DataGridEditAction.Commit || e.Row.Item is not TrafficCrossingRow row) return;
        bool countedEdit = string.Equals(e.Column.Header?.ToString(), "Учесть", StringComparison.Ordinal);
        // CellEditEnding runs while WPF may still hold the row in EditItem. Defer all
        // collection/view refresh work until the dispatcher has completed the commit.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
        {
            if (!GridTrafficCrossings.CommitEdit(DataGridEditingUnit.Row, true)) return;
            if (countedEdit)
            {
                foreach (var sameTrack in _crossings.Where(x => x.TrackId == row.TrackId))
                {
                    sameTrack.IsCounted = row.IsCounted &&
                        (_pairedGateSettings == null || sameTrack.GateId == _pairedGateSettings.PrimaryGateId);
                    sameTrack.PairStatus = !row.IsCounted ? "Отклонено вручную" :
                        _pairedGateSettings != null && sameTrack.GateId == _pairedGateSettings.ControlGateId
                            ? "Проверочный проход · не считать отдельно" : "Учтено вручную";
                }
                PersistCurrentReview();
                GridTrafficIntervals.ItemsSource = BuildIntervals(_videoDuration);
                GridTrafficCrossings.Items.Refresh();
                return;
            }
            if (Enum.TryParse<TrafficVehicleCategory>(row.Category, true, out var category) &&
                category is TrafficVehicleCategory.PassengerCar or TrafficVehicleCategory.Motorcycle)
                row.AxleCount = 2;
            if (row.AxleCount.HasValue)
                row.AxleCount = Math.Clamp(row.AxleCount.Value, 2, 6);
            row.ManualReviewed = true;
            row.ManualCorrected = true;
            foreach (var sameTrack in _crossings.Where(x => x.TrackId == row.TrackId))
            {
                sameTrack.Category = row.Category;
                sameTrack.AxleCount = row.AxleCount;
                sameTrack.ManualReviewed = true;
                sameTrack.ManualCorrected = true;
            }
            if (_tracks.TryGetValue(row.TrackId, out var summary) &&
                Enum.TryParse<TrafficVehicleCategory>(row.Category, true, out var correctedCategory))
            {
                summary.Category = correctedCategory;
                summary.AxleCount = row.AxleCount;
                summary.AxleStatus = row.AxleCount.HasValue ? "CONFIRMED" : "NEEDS_REVIEW";
            }
            PersistVehicleMemoryExample(row);
            PersistCurrentReview();
            GridTrafficIntervals.ItemsSource = BuildIntervals(_videoDuration);
            GridTrafficCrossings.Items.Refresh();
        }));
    }

    private void PersistCurrentReview()
    {
        if (string.IsNullOrWhiteSpace(_analysisId) || string.IsNullOrWhiteSpace(_databasePath)) return;
        try
        {
            var reviews = _crossings.GroupBy(x => x.TrackId, StringComparer.Ordinal).Select(g =>
            {
                var row = _pairedGateSettings == null
                    ? g.Last()
                    : g.FirstOrDefault(x => x.GateId == _pairedGateSettings.PrimaryGateId) ?? g.Last();
                if (!Enum.TryParse<TrafficVehicleCategory>(row.Category, true, out var category))
                    throw new InvalidDataException($"Неизвестная категория {row.Category}.");
                return new TrafficManualReviewRecord(row.TrackId, category, row.AxleCount,
                    row.ManualReviewed, row.MemoryFingerprint, row.MemoryCropJpeg, row.AspectRatio,
                    row.DetectorLabel, row.Confidence, row.ManualCorrected, row.IsCounted);
            }).ToArray();
            TrafficAnalysisStore.SaveManualReview(_databasePath, _analysisId, reviews, _videoDuration, 900);
            if (_pairedGateSettings != null)
            {
                using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = _databasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false
                }.ToString());
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "UPDATE traffic_crossings SET is_counted=0 WHERE analysis_id=$analysis AND gate_id=$control;";
                command.Parameters.AddWithValue("$analysis", _analysisId);
                command.Parameters.AddWithValue("$control", _pairedGateSettings.ControlGateId);
                command.ExecuteNonQuery();
            }
        }
        catch (Exception ex)
        {
            TxtTrafficStatus.Text = "Не удалось автоматически обновить текущую проверку: " + ex.Message;
        }
    }

    private void PersistVehicleMemoryExample(TrafficCrossingRow row)
    {
        if (string.IsNullOrWhiteSpace(_databasePath) || row.MemoryFingerprint is not { Length: 8 } ||
            row.MemoryCropJpeg is not { Length: > 0 } || !row.AxleCount.HasValue ||
            !Enum.TryParse<TrafficVehicleCategory>(row.Category, true, out var category) ||
            row.AxleCount.Value is < 2 or > 6) return;
        try
        {
            TrafficVehicleMemoryStore.SaveExample(_databasePath, _objectId, _analysisId ?? "LIVE_REVIEW",
                category, row.AxleCount.Value, row.MemoryFingerprint, row.MemoryCropJpeg,
                row.AspectRatio, row.DetectorLabel, row.Confidence);
            _vehicleMemory = TrafficVehicleMemoryStore.LoadExamples(_databasePath, _objectId);
            row.ReviewStatus = "CONFIRMED";
            TxtTrafficStatus.Text = $"Исправление автоматически сохранено: категория, осность и память ТС. Примеров: {_vehicleMemory.Count}.";
        }
        catch (Exception ex)
        {
            TxtTrafficStatus.Text = "Не удалось сохранить пример в памяти ТС: " + ex.Message;
        }
    }

    private static (byte[] Fingerprint, byte[] CropJpeg) CaptureVehicleMemorySample(Mat frame, TrafficBoundingBox box)
    {
        int left = Math.Clamp((int)Math.Floor(box.Left), 0, frame.Width - 1);
        int top = Math.Clamp((int)Math.Floor(box.Top), 0, frame.Height - 1);
        int right = Math.Clamp((int)Math.Ceiling(box.Right), left + 1, frame.Width);
        int bottom = Math.Clamp((int)Math.Ceiling(box.Bottom), top + 1, frame.Height);
        using var crop = new Mat(frame, new OpenCvSharp.Rect(left, top, right - left, bottom - top));
        using var gray = new Mat();
        using var resized = new Mat();
        Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
        Cv2.Resize(gray, resized, new OpenCvSharp.Size(9, 8), 0, 0, InterpolationFlags.Area);
        var fingerprint = new byte[8];
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++)
                if (resized.At<byte>(y, x) > resized.At<byte>(y, x + 1))
                    fingerprint[y] |= (byte)(1 << x);
        if (!Cv2.ImEncode(".jpg", crop, out byte[] jpeg))
            throw new InvalidDataException("Не удалось сохранить кадр транспортного средства для памяти.");
        return (fingerprint, jpeg);
    }

    private double PeakHourShare => ParsePositive(TxtPeakShare.Text, "Доля часа пик", 0.001, 1.0);
    private double NormativeAxleLoadKn => TrafficReportingRules.ValidateNormativeAxleLoad(
        ParsePositive(TxtAxleLoad.Text, "Нагрузка на ось", 1.0, 200.0));

    private static double ParsePositive(string value, string label, double min, double max)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.GetCultureInfo("ru-RU"), out double parsed) &&
            !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
            throw new InvalidDataException(label + ": введите число.");
        if (!double.IsFinite(parsed) || parsed < min || parsed > max)
            throw new InvalidDataException(label + $": значение должно быть от {min} до {max}.");
        return parsed;
    }

    private int IntersectionTrackCount => _crossings.Select(x => x.TrackId)
        .Distinct(StringComparer.Ordinal).Count();

    private IReadOnlyList<TrafficGateMovement> BuildGateMovements()
    {
        var gateDefinitions = _gates.Where(g => g.Gate.HasValue)
            .Select(g => new TrafficGateMovementGate(g.GateId, g.Name, g.EntryDirection));
        var passages = _crossings.Select(x => new TrafficGatePassage(
            x.TrackId, x.GateId, x.Direction, x.TimestampSeconds, x.Category));
        return TrafficGateMovementBuilder.Build(passages, gateDefinitions);
    }

    private List<TrafficIntervalRow> BuildIntervals(double duration)
    {
        const int intervalSeconds = 900;
        double peakShare = PeakHourShare;
        double axleLoad = NormativeAxleLoadKn;
        return _crossings.Where(x => x.IsCounted).GroupBy(x => new
            {
                Start = (int)(Math.Floor(x.TimestampSeconds / intervalSeconds) * intervalSeconds),
                x.GateId, x.Direction, x.Category, x.AxleCount
            })
            .OrderBy(g => g.Key.Start).ThenBy(g => g.Key.Direction).ThenBy(g => g.Key.Category)
            .Select(g =>
            {
                double exposure = Math.Max(1, Math.Min(intervalSeconds, duration - g.Key.Start));
                int count = g.Count();
                double equivalent = g.Sum(x => TrafficReportingRules.GetEquivalentFactor(
                    Enum.Parse<TrafficVehicleCategory>(x.Category, true)));
                double vehiclesPerHour = count * 3600.0 / exposure;
                double equivalentPerHour = equivalent * 3600.0 / exposure;
                return new TrafficIntervalRow(
                    g.Key.GateId,
                    $"{TimeSpan.FromSeconds(g.Key.Start):hh\\:mm}–{TimeSpan.FromSeconds(Math.Min(duration, g.Key.Start + intervalSeconds)):hh\\:mm}",
                    TrafficReportingRules.GetDirectionDisplayName(g.Key.Direction),
                    TrafficReportingRules.GetCategoryDisplayName(Enum.Parse<TrafficVehicleCategory>(g.Key.Category, true)),
                    TrafficReportingRules.GetAxleDisplayName(g.Key.AxleCount),
                    count, vehiclesPerHour, equivalentPerHour,
                    TrafficReportingRules.ToAverageDailyTraffic(vehiclesPerHour, peakShare),
                    TrafficReportingRules.ToAverageDailyTraffic(equivalentPerHour, peakShare),
                    equivalent / count, axleLoad,
                    g.All(x => x.ReviewStatus == "CONFIRMED") ? "Подтверждено" : "Требует проверки");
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
            gates = _gates.Select(g => new { g.GateId, g.Name, g.EntryDirection, g.Gate }).ToArray(),
            pairedGate = _pairedGateSettings,
            cameraStabilization = "background optical flow; moving vehicle boxes masked; per-frame similarity transform",
            intervalSeconds = 900,
            equivalentFactorProfile = "project-configured vehicle coefficients; see TrafficReportingRules",
            modelSha256 = ModelSha256,
            modelLicense = "Apache-2.0",
            axleClassifier = "wheel-arch heuristic; NEEDS_REVIEW when low confidence or occluded",
            equivalentFactors = "Passenger=1.0; LightTruck<=3.5t=1.5; TwoAxleHeavy=2.0; Heavy3Axle=2.5; RoadTrain=3.5; Bus=2.5; Motorcycle=0.5",
            peakHourShare = PeakHourShare,
            normativeAxleLoadKn = NormativeAxleLoadKn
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
            string category = track.Category.ToString().ToUpperInvariant();
            Execute(connection, transaction, """
                INSERT INTO traffic_tracks
                (track_id,analysis_id,video_id,tracker_local_id,vehicle_category,axle_count,axle_review_status,
                 first_seen_seconds,last_seen_seconds,confidence)
                VALUES ($track,$analysis,$video,$local,$category,$axles,$review,$first,$last,$confidence);
                """, ("$track", id), ("$analysis", analysisId), ("$video", videoId),
                ("$local", track.TrackId), ("$category", category),
                ("$axles", track.AxleCount.HasValue ? (object)track.AxleCount.Value : DBNull.Value),
                ("$review", track.AxleStatus), ("$first", track.FirstSeen),
                ("$last", track.LastSeen), ("$confidence", track.Confidence));
        }
        foreach (var crossing in _crossings)
        {
            if (!databaseTrackIds.TryGetValue(crossing.TrackId, out string? trackId)) continue;
            Execute(connection, transaction, """
                INSERT INTO traffic_crossings
                (crossing_id,analysis_id,video_id,track_id,gate_id,direction,crossing_seconds,
                 vehicle_category,axle_count,equivalent_factor,is_counted)
                VALUES ($crossing,$analysis,$video,$track,$gate,$direction,$seconds,$category,$axles,$factor,$counted);
                """, ("$crossing", Guid.NewGuid().ToString("N").ToUpperInvariant()),
                ("$analysis", analysisId), ("$video", videoId), ("$track", trackId),
                ("$gate", crossing.GateId), ("$direction", crossing.Direction), ("$seconds", crossing.TimestampSeconds),
                ("$category", crossing.Category.ToUpperInvariant()),
                ("$axles", crossing.AxleCount.HasValue ? (object)crossing.AxleCount.Value : DBNull.Value),
                ("$factor", TrafficReportingRules.GetEquivalentFactor(Enum.Parse<TrafficVehicleCategory>(crossing.Category, true))),
                ("$counted", crossing.IsCounted ? 1 : 0));
        }

        const int intervalSeconds = 900;
        foreach (var group in _crossings.Where(x => x.IsCounted).GroupBy(x => new
        {
            Start = (int)(Math.Floor(x.TimestampSeconds / intervalSeconds) * intervalSeconds),
            x.GateId, x.Direction, x.Category, x.AxleCount
        }))
        {
            int count = group.Count();
            double exposure = Math.Max(1, Math.Min(intervalSeconds, duration - group.Key.Start));
            Execute(connection, transaction, """
                INSERT INTO traffic_interval_totals
                (analysis_id,interval_start_seconds,interval_duration_seconds,gate_id,direction,vehicle_category,
                 axle_count,vehicle_count,equivalent_count,vehicles_per_hour,equivalent_per_hour)
                VALUES ($analysis,$start,$duration,$gate,$direction,$category,$axles,$count,$equivalent,$vph,$eph);
                """, ("$analysis", analysisId), ("$start", group.Key.Start), ("$duration", (int)Math.Ceiling(exposure)),
                ("$gate", group.Key.GateId), ("$direction", group.Key.Direction), ("$category", group.Key.Category.ToUpperInvariant()),
                ("$axles", group.Key.AxleCount.HasValue ? (object)group.Key.AxleCount.Value : DBNull.Value),
                ("$count", count), ("$equivalent", group.Sum(x => TrafficReportingRules.GetEquivalentFactor(
                    Enum.Parse<TrafficVehicleCategory>(x.Category, true)))),
                ("$vph", count * 3600.0 / exposure),
                ("$eph", group.Sum(x => TrafficReportingRules.GetEquivalentFactor(
                    Enum.Parse<TrafficVehicleCategory>(x.Category, true))) * 3600.0 / exposure));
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
        csv.AppendLine("Створ;Интервал;Направление;Категория ТС;Количество, ед.;Интенсивность, авт./ч;Приведённая интенсивность, прив. ед./ч;Осность;СГСИ, авт./сут;СГСИ, прив. ед./сут;Кпр;Нормативная нагрузка на ось, кН;Статус");
        foreach (var x in BuildIntervals(_videoDuration))
            csv.AppendLine(string.Join(";", Q(x.GateId), Q(x.Interval), Q(x.Direction), Q(x.CategoryDisplay),
                x.Count.ToString(CultureInfo.InvariantCulture), N(x.VehiclesPerHour), N(x.EquivalentPerHour),
                Q(x.AxleDisplay), N(x.AverageDailyVehicles), N(x.AverageDailyEquivalent), N(x.EquivalentFactor),
                N(x.NormativeAxleLoadKn), Q(x.ReviewStatusDisplay)));
        await File.WriteAllTextAsync(dialog.FileName, csv.ToString(), new UTF8Encoding(true));
        TxtTrafficStatus.Text = title + " экспортирован: " + dialog.FileName;
    }

    private async void ExportXlsx_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new SaveFileDialog { Title = "Экспорт XLSX", Filter = "Excel (*.xlsx)|*.xlsx", DefaultExt = ".xlsx" };
            if (dialog.ShowDialog(this) != true) return;
            double peakShare = PeakHourShare;
            double axleLoad = NormativeAxleLoadKn;
            using var workbook = new XLWorkbook();

            var passport = workbook.Worksheets.Add("Паспорт");
            string[,] passportRows =
            {
                { "Паспорт пункта учёта транспортного потока", "" },
                { "Наименование объекта", TxtSiteName.Text },
                { "Пикетаж / адрес", TxtLocation.Text },
                { "Дата съёмки", DateShoot.SelectedDate?.ToString("dd.MM.yyyy", CultureInfo.GetCultureInfo("ru-RU")) ?? "Не указана" },
                { "День недели", DateShoot.SelectedDate?.ToString("dddd", CultureInfo.GetCultureInfo("ru-RU")) ?? "Не указан" },
                { "Время начала", TxtStartTime.Text },
                { "Время окончания", TxtEndTime.Text },
                { "Погодные условия", TxtWeather.Text },
                { "Число полос", TxtLanes.Text },
                { "Исходное видео", _videoPath is null ? "" : Path.GetFileName(_videoPath) },
                { "Разрешение видео", _videoWidth + "×" + _videoHeight },
                { "Продолжительность, мин", (_videoDuration / 60.0).ToString("0.##", CultureInfo.GetCultureInfo("ru-RU")) },
                { "Доля часа пик Qч/Qсут", peakShare.ToString("0.###", CultureInfo.GetCultureInfo("ru-RU")) },
                { "Нормативная нагрузка на ось, кН", axleLoad.ToString("0.##", CultureInfo.GetCultureInfo("ru-RU")) },
                { "Нормативная база", "ГОСТ Р 59628-2021; СП 34.13330.2021; ОДМ 218.2.020-2012" },
                { "Примечание", "Кпр применены по профилю коэффициентов проекта; осность по эвристике колёсных арок требует проверки при низкой уверенности/перекрытии." }
            };
            for (int r = 0; r < passportRows.GetLength(0); r++)
            {
                passport.Cell(r + 1, 1).Value = passportRows[r, 0];
                passport.Cell(r + 1, 2).Value = passportRows[r, 1];
            }
            passport.Range(1, 1, 1, 2).Merge().Style.Font.Bold = true;
            passport.Columns().AdjustToContents();

            var summary = workbook.Worksheets.Add("Интенсивность");
            var intervalRows = BuildIntervals(_videoDuration);
            string[] headers = { "Створ", "Интервал", "Направление", "Категория ТС", "Количество, ед.", "Интенсивность, авт./ч",
                "Приведённая интенсивность, прив. ед./ч", "Осность", "СГСИ, авт./сут", "СГСИ, прив. ед./сут",
                "Кпр", "Нормативная нагрузка на ось, кН", "Статус" };
            for (int col = 0; col < headers.Length; col++) summary.Cell(1, col + 1).Value = headers[col];
            for (int i = 0; i < intervalRows.Count; i++)
            {
                var x = intervalRows[i];
                object[] values = { x.GateId, x.Interval, x.Direction, x.CategoryDisplay, x.Count, x.VehiclesPerHour,
                    x.EquivalentPerHour, x.AxleDisplay, x.AverageDailyVehicles, x.AverageDailyEquivalent, x.EquivalentFactor,
                    x.NormativeAxleLoadKn, x.ReviewStatusDisplay };
                for (int col = 0; col < values.Length; col++)
                    TrafficExportFormatting.SetXlsxValue(summary.Cell(i + 2, col + 1), values[col]);
            }
            summary.Columns().AdjustToContents();

            var sgsi = workbook.Worksheets.Add("СГСИ");
            sgsi.Cell(1, 1).Value = "Пересчёт часовой интенсивности в среднегодовую суточную";
            sgsi.Range(1, 1, 1, 3).Merge().Style.Font.Bold = true;
            sgsi.Cell(2, 1).Value = "Доля часа пик Qч/Qсут";
            sgsi.Cell(2, 2).Value = peakShare;
            sgsi.Cell(3, 1).Value = "Формула";
            sgsi.Cell(3, 2).Value = "СГСИ = интенсивность часа пик / доля часа пик";
            string[] sgsiHeaders = { "Направление", "Категория ТС", "Интенсивность, авт./ч",
                "Приведённая интенсивность, прив. ед./ч", "СГСИ, авт./сут", "СГСИ, прив. ед./сут" };
            for (int col = 0; col < sgsiHeaders.Length; col++) sgsi.Cell(5, col + 1).Value = sgsiHeaders[col];
            for (int i = 0; i < intervalRows.Count; i++)
            {
                var x = intervalRows[i];
                object[] values = { x.Direction, x.CategoryDisplay, x.VehiclesPerHour, x.EquivalentPerHour,
                    x.AverageDailyVehicles, x.AverageDailyEquivalent };
                for (int col = 0; col < values.Length; col++)
                    TrafficExportFormatting.SetXlsxValue(sgsi.Cell(i + 6, col + 1), values[col]);
            }
            sgsi.Columns().AdjustToContents();

            var events = workbook.Worksheets.Add("События");
            string[] eventHeaders = { "Створ", "Идентификатор ТС", "Время от начала видео, с", "Интервал", "Направление",
                "Категория ТС", "Осность", "Кпр", "Нормативная нагрузка на ось, кН", "Статус" };
            for (int col = 0; col < eventHeaders.Length; col++) events.Cell(1, col + 1).Value = eventHeaders[col];
            for (int i = 0; i < _crossings.Count; i++)
            {
                var x = _crossings[i];
                var category = Enum.Parse<TrafficVehicleCategory>(x.Category, true);
                object[] values = { x.GateId, x.TrackId, x.TimestampSeconds,
                    $"{TimeSpan.FromSeconds(Math.Floor(x.TimestampSeconds / 900) * 900):hh\\:mm}",
                    TrafficReportingRules.GetDirectionDisplayName(x.Direction),
                    TrafficReportingRules.GetCategoryDisplayName(category),
                    TrafficReportingRules.GetAxleDisplayName(x.AxleCount),
                    TrafficReportingRules.GetEquivalentFactor(category), axleLoad,
                    TrafficReportingRules.GetReviewDisplayName(x.ReviewStatus) };
                for (int col = 0; col < values.Length; col++)
                    TrafficExportFormatting.SetXlsxValue(events.Cell(i + 2, col + 1), values[col]);
            }
            events.Columns().AdjustToContents();

            var movementsSheet = workbook.Worksheets.Add("Корреспонденции");
            movementsSheet.Cell(1, 1).Value = "Уникальные ТС перекрёстка";
            movementsSheet.Cell(1, 2).Value = IntersectionTrackCount;
            movementsSheet.Cell(2, 1).Value = "Сформировано пар въезд → выезд";
            movementsSheet.Cell(2, 2).Value = _movements.Count;
            string[] movementHeaders = { "TrackId", "Откуда (въезд)", "Куда (выезд)",
                "Въезд, с", "Выезд, с", "Время на перекрёстке, с", "Категория ТС" };
            for (int col = 0; col < movementHeaders.Length; col++)
                movementsSheet.Cell(4, col + 1).Value = movementHeaders[col];
            for (int i = 0; i < _movements.Count; i++)
            {
                var movement = _movements[i];
                object[] values = { movement.TrackId, movement.FromName, movement.ToName,
                    movement.EntrySeconds, movement.ExitSeconds, movement.TravelSeconds,
                    (Enum.TryParse<TrafficVehicleCategory>(movement.VehicleCategory, true, out var movementCategory)
                        ? TrafficReportingRules.GetCategoryDisplayName(movementCategory) : movement.VehicleCategory) };
                for (int col = 0; col < values.Length; col++)
                    TrafficExportFormatting.SetXlsxValue(movementsSheet.Cell(i + 5, col + 1), values[col]);
            }

            var configuredGates = _gates.Where(g => g.Gate.HasValue).ToArray();
            int matrixHeaderRow = _movements.Count + 7;
            movementsSheet.Cell(matrixHeaderRow, 1).Value = "Матрица корреспонденций: откуда → куда (уникальные TrackId)";
            movementsSheet.Range(matrixHeaderRow, 1, matrixHeaderRow, Math.Max(2, configuredGates.Length + 1)).Merge().Style.Font.Bold = true;
            movementsSheet.Cell(matrixHeaderRow + 1, 1).Value = "Откуда / Куда";
            for (int i = 0; i < configuredGates.Length; i++)
                movementsSheet.Cell(matrixHeaderRow + 1, i + 2).Value = configuredGates[i].Name;
            for (int row = 0; row < configuredGates.Length; row++)
            {
                movementsSheet.Cell(matrixHeaderRow + 2 + row, 1).Value = configuredGates[row].Name;
                for (int col = 0; col < configuredGates.Length; col++)
                {
                    int count = _movements.Count(m => m.FromGateId == configuredGates[row].GateId &&
                        m.ToGateId == configuredGates[col].GateId);
                    movementsSheet.Cell(matrixHeaderRow + 2 + row, col + 2).Value = count;
                }
            }
            movementsSheet.Columns().AdjustToContents();
            workbook.SaveAs(dialog.FileName);
            TxtTrafficStatus.Text = "XLSX экспортирован: " + dialog.FileName;
            await Task.CompletedTask;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Экспорт XLSX", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static string Q(string value) => "\"" + (value ?? string.Empty).Replace("\"", "\"\"") + "\"";
    private static string N(double value) => TrafficExportFormatting.FormatCsvNumber(value);

    private void CancelAnalysis_Click(object sender, RoutedEventArgs e) => _cancellation?.Cancel();

    protected override void OnClosed(EventArgs e)
    {
        _cancellation?.Cancel();
        _modelSession?.Dispose();
        base.OnClosed(e);
    }

    private sealed record TrafficCategoryOption(string Value, string Display);

    private sealed class TrafficGateDefinition(string gateId, string name, string entryDirection)
    {
        public string GateId { get; } = gateId;
        public string Name { get; } = name;
        public string EntryDirection { get; } = entryDirection;
        public TrafficGate? Gate { get; set; }
        public TrafficGate? CurrentFrameGate { get; set; }
        public override string ToString() => $"{Name} · въезд {EntryDirection} · {(Gate.HasValue ? "линия задана" : "линия не задана")}";
    }

    private sealed class TrafficTrackSummary(string trackId, string label, double firstSeen, double lastSeen, double confidence)
    {
        public string TrackId { get; } = trackId;
        public string Label { get; } = label;
        public TrafficVehicleCategory Category { get; set; } = TrafficVehicleClassifier.MapCategory(label);
        public int? AxleCount { get; set; } = TrafficVehicleClassifier.MapCategory(label) is
            TrafficVehicleCategory.PassengerCar or TrafficVehicleCategory.Motorcycle ? 2 : null;
        public string AxleStatus { get; set; } = TrafficVehicleClassifier.MapCategory(label) is
            TrafficVehicleCategory.LightTruckOrMinibus or TrafficVehicleCategory.Bus or
            TrafficVehicleCategory.TwoAxleHeavyTruck or TrafficVehicleCategory.ThreeOrFourAxleTruck or
            TrafficVehicleCategory.FivePlusAxleRoadTrain ? "NEEDS_REVIEW" : "CONFIRMED";
        public double FirstSeen { get; } = firstSeen;
        public double LastSeen { get; set; } = lastSeen;
        public double Confidence { get; set; } = confidence;
    }

    private sealed class TrafficCrossingRow
    {
        public TrafficCrossingRow(string trackId, string physicalPassageId, string gateId, double timestampSeconds, string direction,
            string detectorLabel, string category, string reviewStatus, double confidence, int? axleCount,
            long frameIndex, TrafficBoundingBox box, string reviewReason, double axleConfidence, int? suggestedAxleCount,
            double? headwaySeconds, byte[] memoryFingerprint, byte[] memoryCropJpeg, double aspectRatio)
        {
            TrackId = trackId; PhysicalPassageId = physicalPassageId; GateId = gateId; TimestampSeconds = timestampSeconds; Direction = direction;
            DetectorLabel = detectorLabel; Category = category; ReviewStatus = reviewStatus;
            Confidence = confidence; AxleCount = axleCount; FrameIndex = frameIndex; Box = box;
            ReviewReason = reviewReason; AxleConfidence = axleConfidence; SuggestedAxleCount = suggestedAxleCount;
            HeadwaySeconds = headwaySeconds;
            MemoryFingerprint = memoryFingerprint;
            MemoryCropJpeg = memoryCropJpeg;
            AspectRatio = aspectRatio;
        }
        public byte[] MemoryFingerprint { get; }
        public byte[] MemoryCropJpeg { get; }
        public double AspectRatio { get; }
        public string TrackId { get; }
        public string PhysicalPassageId { get; }
        public string GateId { get; }
        public string PairDirectionKey { get; set; } = string.Empty;
        public string PairStatus { get; set; } = "—";
        public string PairStatusDisplay => PairStatus;
        public bool IsCounted { get; set; } = true;
        public double TimestampSeconds { get; }
        public string TimeDisplay => TimeSpan.FromSeconds(Math.Max(0, TimestampSeconds)).ToString(@"hh\:mm\:ss\.fff");
        public double? HeadwaySeconds { get; }
        public string HeadwayDisplay => HeadwaySeconds.HasValue ? HeadwaySeconds.Value.ToString("N2", CultureInfo.CurrentCulture) : "—";
        public long FrameIndex { get; }
        public TrafficBoundingBox Box { get; }
        public string Direction { get; }
        public string DirectionDisplay => TrafficReportingRules.GetDirectionDisplayName(Direction);
        public string DetectorLabel { get; }
        public string DetectorDisplay => "YOLOX-S / " + DetectorLabel;
        public string Category { get; set; }
        public int? AxleCount { get; set; }
        public bool ManualReviewed { get; set; }
        public bool ManualCorrected { get; set; }
        public string ReviewStatus { get; set; }
        public string ReviewStatusDisplay => TrafficReportingRules.GetReviewDisplayName(ReviewStatus) +
            (string.Equals(ReviewStatus, "NEEDS_REVIEW", StringComparison.OrdinalIgnoreCase) &&
             !string.IsNullOrWhiteSpace(ReviewReasonDisplay) ? " · " + ReviewReasonDisplay : string.Empty);
        public string ReviewReason { get; }
        public double AxleConfidence { get; }
        public string AxleConfidenceDisplay => AxleConfidence.ToString("P0", CultureInfo.CurrentCulture);
        public int? SuggestedAxleCount { get; }
        public string AxleSuggestionDisplay => SuggestedAxleCount.HasValue
            ? $"~{SuggestedAxleCount.Value} (по колёсным аркам; проверить)" : "нет надёжной оценки";
        public string ReviewReasonDisplay => ReviewReason switch
        {
            "INVALID_FRAME_OR_BOX" => "кадр или рамка некорректны",
            "BBOX_TOO_SMALL" => "рамка ТС слишком мала",
            "WHEEL_ROI_TOO_SMALL" => "мала область колёс",
            "NO_CLEAR_WHEEL_ARCS" => "не найдены чёткие колёсные арки",
            "VEHICLE_BBOX_CLIPPED" => "ТС обрезано границей кадра",
            "WHEEL_NEAR_BBOX_EDGE" => "колесо у края рамки",
            "INSUFFICIENT_WHEEL_ARCS" => "недостаточно колёсных арок",
            "LOW_ARCH_CONTRAST" => "низкий контраст колёсных арок",
            "LOW_CATEGORY_CONFIDENCE" => "низкая уверенность класса ТС",
            "WHEELS_OCCLUDED" => "колёса перекрыты",
            "VEHICLE_PARTIALLY_VISIBLE" => "ТС частично вне кадра",
            "LOW_AXLE_CONFIDENCE" => "низкая уверенность оценки осей",
            "AXLE_COUNT_OUT_OF_RANGE" => "оценка осей вне диапазона",
            "MANUAL_AXLE_CONFIRMATION_REQUIRED" => "эвристика не заменяет ручную проверку",
            _ => ReviewReason
        };
        public string CategoryDisplay => Enum.TryParse<TrafficVehicleCategory>(Category, true, out var parsed)
            ? TrafficReportingRules.GetCategoryDisplayName(parsed) : Category;
        public double Confidence { get; }
        public string ConfidenceDisplay => Confidence.ToString("P1", CultureInfo.CurrentCulture);
    }

    private sealed record TrafficAxleOption(int Value, string Display);

    private sealed record TrafficIntervalRow(string GateId, string Interval, string Direction, string CategoryDisplay, string AxleDisplay, int Count,
        double VehiclesPerHour, double EquivalentPerHour, double AverageDailyVehicles,
        double AverageDailyEquivalent, double EquivalentFactor, double NormativeAxleLoadKn, string ReviewStatusDisplay)
    {
        public string DirectionDisplay => Direction;
    }
}