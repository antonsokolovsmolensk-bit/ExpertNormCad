using System.Threading.Tasks;
using System.Diagnostics;
using System.Windows.Controls;
using System.Windows.Threading;
using ExpertNormCAD.Core;
using Microsoft.Win32;
using System.Collections.Generic;
using System.Linq;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;

namespace ExpertNormCAD;

public partial class PlyPointCloudViewerWindow : Window
{
    private PlyPointCloudReader.PointCloud? _cloud;
    private readonly List<PlyPointCloudReader.PointCloud> _overviewClouds = new();
    private readonly string? _initialPath;
    private IReadOnlyList<Hce600GroundControlPoint> _groundPoints = Array.Empty<Hce600GroundControlPoint>();
    private IReadOnlyList<Hce600GroundControlPoint> _checkPoints = Array.Empty<Hce600GroundControlPoint>();
    private Hce600GroundControlPoint? _hoveredSurveyPoint;
    private Hce600GroundControlPoint? _selectedSurveyPoint;
    private Hce600CloudDigitizing.Point3? _hoveredCloudPoint;
    private Hce600CloudDigitizing.Point3? _selectedCloudPoint;
    private readonly HashSet<string> _excludedCloudPoints = new(StringComparer.Ordinal);
    private bool _fitAllSurveyPoints;
    private bool _pivotSet;
    private double _pivotE, _pivotN, _pivotH;
    private bool _panDragging;
    private bool _dragMoved;
    private DispatcherTimer? _cameraZoomTimer;
    private double _cameraZoomStart, _cameraZoomTarget;
    private int _cameraZoomTick;
    private string _accuracyMetric = "VRMS";
    private Point _lastMouse;
    private bool _dragging;
    private double _yaw = 38;
    private double _pitch = 32;
    private double _zoom = 1;
    private double _panX;
    private double _panY;
    private bool _pointPickMode;
    private bool _rulerMode;
    private bool _polylineMode;
    private bool _picketMode;
    private readonly List<Hce600CloudDigitizing.Point3> _rulerPoints = new();
    private readonly List<Hce600CloudDigitizing.Point3> _digitizedPolyline = new();
    private readonly List<Hce600CloudDigitizing.Point3> _digitizedPickets = new();

    private static PlyPointCloudViewerWindow? _sharedViewer;
    public static event Action<double, double>? SharedOrientationChanged;

    /// <summary>Synchronize the shared 3D viewer with the project/map camera without creating another scene.</summary>
    public static void SyncSharedOrientation(double yaw, double pitch)
    {
        if (_sharedViewer == null || !_sharedViewer.IsVisible) return;
        _sharedViewer._yaw = yaw;
        _sharedViewer._pitch = Math.Clamp(pitch, -89.5, 89.5);
        _sharedViewer.CloudCanvas.InvalidateVisual();
    }

    /// <summary>Open or activate the single shared 3D cloud window from any workspace.</summary>
    public static void OpenShared(Window owner, string origin)
    {
        if (_sharedViewer == null)
        {
            _sharedViewer = new PlyPointCloudViewerWindow();
            _sharedViewer.Closed += (_, _) => _sharedViewer = null;
            _sharedViewer.Owner = owner;
            _sharedViewer.Show();
        }
        else
        {
            if (!_sharedViewer.IsVisible) _sharedViewer.Show();
            _sharedViewer.Activate();
        }
        _sharedViewer.TxtViewerStatus.Text = "Окно 3D-облака · источник: " + (origin ?? "рабочее окно");
    }

    public PlyPointCloudViewerWindow(string? initialPath = null)
    {
        InitializeComponent();
        _initialPath = initialPath;
        Loaded += async (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(_initialPath))
                await LoadPlyAsync(_initialPath);
        };
    }

    private async void OpenPly_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Открыть облако точек",
            Filter = "Файл облака точек (*.ply)|*.ply|Все файлы (*.*)|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) == true)
            await LoadPlyAsync(dialog.FileName);
    }

    private async Task LoadPlyAsync(string path)
    {
        try
        {
            TxtViewerStatus.Text = "Чтение облака точек…";
            TxtCloudInfo.Text = "Загрузка выполняется в фоновом потоке. Исходный файл открыт только для чтения.";
            var cloud = await Task.Run(() => PlyPointCloudReader.Load(path));
            _cloud = cloud;
            _yaw = 38;
            _pitch = 32;
            _zoom = 1;
            _panX = _panY = 0;
            _fitAllSurveyPoints = false;
            _pivotSet = false;
            _selectedCloudPoint = _hoveredCloudPoint = null;
            _excludedCloudPoints.Clear();
            Title = "3D-облако — " + Path.GetFileName(path);
            TxtViewerStatus.Text = "Загружено";
            string strideNote = cloud.DisplayStride > 1
                ? $" Отображается {cloud.DisplayVertices.Count:N0} точек из {cloud.VertexCount:N0} (шаг {cloud.DisplayStride})."
                : $" Отображаются все {cloud.VertexCount:N0} точек.";
            TxtCloudInfo.Text =
                $"Файл: {cloud.FilePath}{Environment.NewLine}" +
                $"Вершин в PLY: {cloud.VertexCount:N0}; отображаемых: {cloud.DisplayVertices.Count:N0}; формат: {cloud.Format}; RGB: {(cloud.HasColor ? "есть" : "нет")}." +
                $"{Environment.NewLine}X: {cloud.MinX.ToString("0.###", CultureInfo.InvariantCulture)} … {cloud.MaxX.ToString("0.###", CultureInfo.InvariantCulture)}; " +
                $"Y: {cloud.MinY.ToString("0.###", CultureInfo.InvariantCulture)} … {cloud.MaxY.ToString("0.###", CultureInfo.InvariantCulture)}; " +
                $"Z: {cloud.MinZ.ToString("0.###", CultureInfo.InvariantCulture)} … {cloud.MaxZ.ToString("0.###", CultureInfo.InvariantCulture)}." +
                strideNote + Environment.NewLine +
                "Координаты показаны как записаны в файле; CRS и вертикальный датум автоматически не предполагаются. ЛКМ — вращение; Shift + ЛКМ — панорамирование; колесо — масштаб.";
            CloudCanvas.InvalidateVisual();
        }
        catch (Exception ex)
        {
            _cloud = null;
            TxtViewerStatus.Text = "Не удалось открыть облако точек";
            TxtCloudInfo.Text = ex.GetType().Name + ": " + ex.Message;
            CloudCanvas.InvalidateVisual();
            MessageBox.Show(this, ex.Message, "Ошибка чтения облака", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ManualRebindOverview_Click(object sender, RoutedEventArgs e)
    {
        var overview = _overviewClouds.FirstOrDefault();
        if (overview == null)
        {
            MessageBox.Show(this, "Сначала загрузите облако из папки результатов фотограмметрии.", "Ручная допривязка", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var imagesDialog = new OpenFileDialog
        {
            Title = "Выберите список снимков выбранного блока",
            Filter = "Список снимков блока|images.txt|Текстовые файлы (*.txt)|*.txt",
            CheckFileExists = true
        };
        if (imagesDialog.ShowDialog(this) != true) return;
        var sourceDialog = new OpenFolderDialog { Title = "Выберите корневую папку исходных кадров этого блока" };
        if (sourceDialog.ShowDialog(this) != true) return;
        var gcpDialog = new OpenFileDialog
        {
            Title = "Выберите DXF с опорными пикетами в координатах проекта",
            Filter = "DXF (*.dxf)|*.dxf",
            CheckFileExists = true
        };
        if (gcpDialog.ShowDialog(this) != true) return;

        string overviewDirectory = Path.GetDirectoryName(overview.FilePath)!;
        string mappingTemplate = Path.Combine(overviewDirectory,
            Path.GetFileNameWithoutExtension(overview.FilePath) + "_manual_mapping.csv");
        if (!File.Exists(mappingTemplate))
        {
            try
            {
                Hce600PooledOverviewManualRebinder.CreateMappingTemplate(imagesDialog.FileName, gcpDialog.FileName, mappingTemplate);
                MessageBox.Show(this,
                    "Создан шаблон соответствий ImageName → PointId:\n" + mappingTemplate +
                    "\n\nОткройте CSV, для каждого кадра укажите ID соответствующего пикета из DXF (не менее 6 уникальных пар), сохраните файл и повторите команду. " +
                    "Проверьте, что DXF использует ту же горизонтальную CRS и вертикальный датум, что и проект.",
                    "Подготовка ручной привязки", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Не удалось создать шаблон", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }

        var mappingDialog = new OpenFileDialog
        {
            Title = "Выберите заполненную таблицу соответствий «снимок — опорная точка»",
            Filter = "CSV (*.csv)|*.csv",
            InitialDirectory = overviewDirectory,
            FileName = Path.GetFileName(mappingTemplate),
            CheckFileExists = true
        };
        if (mappingDialog.ShowDialog(this) != true) return;
        try
        {
            string resultsRoot = Directory.GetParent(Directory.GetParent(overviewDirectory)!.FullName)!.FullName;
            var result = Hce600PooledOverviewManualRebinder.Rebind(overview.FilePath,
                imagesDialog.FileName, sourceDialog.FolderName, gcpDialog.FileName,
                mappingDialog.FileName, resultsRoot, Path.GetFileNameWithoutExtension(overview.FilePath));
            if (!result.Success)
            {
                MessageBox.Show(this, result.Message, "Ручная привязка не прошла проверку", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var rebound = PlyPointCloudReader.Load(result.WorkingPlyPath!);
            _overviewClouds.Add(rebound);
            ChkShowOverviewLayer.IsChecked = true;
            TxtViewerStatus.Text = "Рабочий слой (ручная привязка; в модель рельефа не включён)";
            TxtCloudInfo.Text = result.Message + Environment.NewLine +
                $"Контроли: {result.InlierControls}/{result.MatchedControls}; RMS E/N={result.HorizontalRms:F3} м; RMS H={result.VerticalRms:F3} м." +
                Environment.NewLine + "Результат сохранён отдельно; инженерный DTM не пересчитан и не изменён.";
            CloudCanvas.InvalidateVisual();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Ошибка ручной привязки", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void LoadOverview_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите сохранённые обзорные облака",
            Filter = "Обзорные облака (*.ply)|*.ply",
            Multiselect = true,
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var loaded = await Task.Run(() => dialog.FileNames.Select(path => PlyPointCloudReader.Load(path)).ToArray());
            _overviewClouds.Clear();
            _overviewClouds.AddRange(loaded);
            ChkShowOverviewLayer.IsChecked = true;
            TxtViewerStatus.Text = $"Обзорный слой: {_overviewClouds.Count} блок(ов)";
            TxtCloudInfo.Text = "Обзорный слой отображается приглушённым фоном только после подтверждения совместимости координат с основным облаком. Облака из разных локальных систем координат нельзя считать согласованными.";
            CloudCanvas.InvalidateVisual();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Ошибка загрузки обзорного слоя", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ExportOverviewDxf_Click(object sender, RoutedEventArgs e) => ExportOverview(false);
    private void ExportOverviewMapInfo_Click(object sender, RoutedEventArgs e) => ExportOverview(true);

    private void ExportOverview(bool mapInfo)
    {
        var cloud = _overviewClouds.FirstOrDefault();
        if (cloud == null)
        {
            MessageBox.Show(this, "Сначала загрузите облако из папки результатов фотограмметрии.", "Экспорт обзорного слоя", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new SaveFileDialog
        {
            Title = mapInfo ? "Экспорт обзорного слоя в MIF/MID" : "Экспорт обзорного слоя DXF",
            Filter = mapInfo ? "Файлы карты MIF (*.mif)|*.mif" : "DXF (*.dxf)|*.dxf",
            DefaultExt = mapInfo ? ".mif" : ".dxf",
            FileName = Path.GetFileNameWithoutExtension(cloud.FilePath) + (mapInfo ? "_OVERVIEW.mif" : "_OVERVIEW.dxf")
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            string sidecar = Path.ChangeExtension(cloud.FilePath, ".json");
            string blockKey = Path.GetFileNameWithoutExtension(cloud.FilePath);
            string coordinateStatus = "UNVERIFIED_COORDINATE_FRAME";
            if (File.Exists(sidecar))
            {
                using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(sidecar));
                var root = document.RootElement;
                if (root.TryGetProperty("blockKey", out var key)) blockKey = key.GetString() ?? blockKey;
                if (root.TryGetProperty("coordinateStatus", out var status)) coordinateStatus = status.GetString() ?? coordinateStatus;
            }
            if (mapInfo)
            {
                var result = Hce600PooledOverviewExporter.ExportMapInfo(cloud.FilePath, dialog.FileName, blockKey, coordinateStatus);
                MessageBox.Show(this, $"Обзорный слой сохранён:\n{result.MifPath}\n{result.MidPath}\nСлой: {Hce600PooledOverviewExporter.LayerName}\nВ инженерную модель рельефа не включается.", "Экспорт завершён", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                string result = Hce600PooledOverviewExporter.ExportDxf(cloud.FilePath, dialog.FileName, blockKey, coordinateStatus);
                MessageBox.Show(this, $"Обзорный слой сохранён в чертёж:\n{result}\nСлой: {Hce600PooledOverviewExporter.LayerName}\nВ инженерную модель рельефа не включается.", "Экспорт завершён", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Ошибка экспорта обзорного слоя", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OverviewLayerChanged(object sender, RoutedEventArgs e) => CloudCanvas.InvalidateVisual();

    private async void LoadSurveyPoints_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Выберите съёмочные точки и высотные отметки",
            Filter = "Съёмочные точки (*.dxf;*.csv;*.txt;*.tsv)|*.dxf;*.csv;*.txt;*.tsv|DXF (*.dxf)|*.dxf|Таблицы (*.csv;*.txt;*.tsv)|*.csv;*.txt;*.tsv|Все файлы (*.*)|*.*",
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            if (Path.GetExtension(dialog.FileName).Equals(".dxf", StringComparison.OrdinalIgnoreCase))
            {
                TxtViewerStatus.Text = "Чтение геодезических объектов чертежа…";
                var parsed = await Task.Run(() => ReadSurveyPointsWithProjectDxfParser(dialog.FileName));
                var selectedLayers = ChooseDxfLayers(parsed.Layers);
                if (selectedLayers == null) return;
                var selected = parsed.Points.Where(p => selectedLayers.Contains(p.Classification,
                    StringComparer.OrdinalIgnoreCase)).ToArray();
                _groundPoints = selected.Where(p => !p.Id.StartsWith("КОНТР_", StringComparison.OrdinalIgnoreCase)).ToArray();
                _checkPoints = selected.Where(p => p.Id.StartsWith("КОНТР_", StringComparison.OrdinalIgnoreCase)).ToArray();
                ChkConfirmPointCoordinates.IsChecked = false;
                TxtViewerStatus.Text = $"Съёмочные точки: {_groundPoints.Count}; контрольные: {_checkPoints.Count}";
                TxtCloudInfo.Text =
                    $"Чертёж: {Path.GetFileName(dialog.FileName)}. Точек: {selected.Length}; подписей и высотных отметок: {parsed.LabelCount}." + Environment.NewLine +
                    "Объекты прочитаны тем же средством, что и на основной цифровой карте. Координаты МСК-25 X=E, Y=N, Z=H сохранены без преобразований." + Environment.NewLine +
                    "Отсутствующие сведения о точности остаются неизвестными; высота вехи повторно не вычитается.";
                CloudCanvas.InvalidateVisual();
                return;
            }

            var discovered = Hce600GroundPointDiscovery.ScanFile(dialog.FileName);
            _groundPoints = discovered.GroundPoints.ToArray();
            _checkPoints = discovered.CheckPoints.ToArray();
            ChkConfirmPointCoordinates.IsChecked = false;
            TxtViewerStatus.Text = $"Наземные точки: {_groundPoints.Count}; контрольные точки: {_checkPoints.Count}";
            TxtCloudInfo.Text =
                $"Пикеты: {Path.GetFileName(dialog.FileName)}. Наземные точки: {_groundPoints.Count}; независимые контрольные точки: {_checkPoints.Count}." + Environment.NewLine +
                "Координаты E/N/H сохранены без преобразований. Высота вехи повторно не вычитается.";
            CloudCanvas.InvalidateVisual();
        }
        catch (Exception ex)
        {
            _groundPoints = Array.Empty<Hce600GroundControlPoint>();
            _checkPoints = Array.Empty<Hce600GroundControlPoint>();
            TxtViewerStatus.Text = "Ошибка чтения съёмочных точек";
            MessageBox.Show(this, ex.Message, "Съёмочные точки", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private sealed record ParsedDxfSurvey(Hce600GroundControlPoint[] Points, string[] Layers, int LabelCount);

    private static ParsedDxfSurvey ReadSurveyPointsWithProjectDxfParser(string path)
    {
        var project = new ExpertNormCAD.Core.UnifiedProjectModel
        {
            ProjectName = "Временное чтение съёмочных точек"
        };
        ExpertNormCAD.Parsers.UniversalFileImporter.ImportFiles(new[] { path }, project);
        var entities = project.CadEntities.Where(entity => entity.IsSurveyPoint &&
            entity.Points.Count == 1 && entity.PointZ.Count == 1).ToArray();
        var layers = entities.Select(entity => string.IsNullOrWhiteSpace(entity.OriginalLayerName)
                ? entity.LayerName : entity.OriginalLayerName)
            .Where(layer => !string.IsNullOrWhiteSpace(layer))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(layer => layer, StringComparer.OrdinalIgnoreCase).ToArray();
        var labels = project.TextLabels.Where(label => !string.IsNullOrWhiteSpace(label.Text)).ToArray();
        var points = new List<Hce600GroundControlPoint>(entities.Length);
        int index = 0;
        foreach (var entity in entities)
        {
            index++;
            string layer = string.IsNullOrWhiteSpace(entity.OriginalLayerName) ? entity.LayerName : entity.OriginalLayerName;
            double east = entity.Points[0].X;
            double north = entity.Points[0].Y;
            double height = entity.PointZ[0];
            var nearest = labels.Select(label => new
                {
                    Label = label,
                    Distance = Math.Sqrt(Math.Pow(label.X - east, 2) + Math.Pow(label.Y - north, 2))
                })
                .Where(item => item.Distance <= 2.0)
                .OrderBy(item => item.Distance)
                .ThenBy(item => item.Label.Text, StringComparer.Ordinal)
                .FirstOrDefault();
            string labelText = nearest?.Label.Text.Trim() ?? string.Empty;
            bool isCheck = layer.Contains("CHECK", StringComparison.OrdinalIgnoreCase) ||
                layer.Contains("CONTROL", StringComparison.OrdinalIgnoreCase) ||
                layer.Contains("КОНТР", StringComparison.OrdinalIgnoreCase) ||
                layer.Contains("ПРОВЕР", StringComparison.OrdinalIgnoreCase);
            string id = string.IsNullOrWhiteSpace(labelText)
                ? (string.IsNullOrWhiteSpace(entity.HandleId) ? "Точка " + index : entity.HandleId)
                : labelText;
            points.Add(new Hce600GroundControlPoint
            {
                Id = (isCheck ? "КОНТР_" : "ТОЧКА_") + id,
                Easting = east,
                Northing = north,
                GroundElevation = height,
                HrmsMeters = 0,
                VrmsMeters = 0,
                QualityMetricsAvailable = false,
                Classification = layer,
                SourceFilePath = Path.GetFullPath(path),
                SourceRowNumber = index,
                HeightIsGroundElevation = true,
                PoleHeightCorrectionApplied = false,
                CoordinateReferenceStatus = "UNVERIFIED"
            });
        }
        var discovered = Hce600GroundPointDiscovery.ScanFile(path);
        foreach (var item in discovered.GroundPoints.Select(p => (Point: p, IsCheck: false))
                     .Concat(discovered.CheckPoints.Select(p => (Point: p, IsCheck: true))))
        {
            var candidate = item.Point;
            bool duplicate = points.Any(existing =>
                Math.Abs(existing.Easting - candidate.Easting) <= 0.001 &&
                Math.Abs(existing.Northing - candidate.Northing) <= 0.001 &&
                Math.Abs(existing.GroundElevation - candidate.GroundElevation) <= 0.001);
            if (!duplicate)
                points.Add(new Hce600GroundControlPoint
                {
                    Id = item.IsCheck ? "КОНТР_" + candidate.Id : "ТОЧКА_" + candidate.Id,
                    Easting = candidate.Easting, Northing = candidate.Northing,
                    GroundElevation = candidate.GroundElevation,
                    HrmsMeters = candidate.HrmsMeters, VrmsMeters = candidate.VrmsMeters,
                    QualityMetricsAvailable = candidate.QualityMetricsAvailable,
                    Classification = candidate.Classification, SourceFilePath = candidate.SourceFilePath,
                    SourceRowNumber = candidate.SourceRowNumber,
                    HeightIsGroundElevation = candidate.HeightIsGroundElevation,
                    PoleHeightCorrectionApplied = candidate.PoleHeightCorrectionApplied,
                    CoordinateReferenceStatus = candidate.CoordinateReferenceStatus
                });
        }
        var mergedLayers = points.Select(p => p.Classification)
            .Where(layer => !string.IsNullOrWhiteSpace(layer))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(layer => layer, StringComparer.OrdinalIgnoreCase).ToArray();
        return new ParsedDxfSurvey(points.ToArray(), mergedLayers.Length > 0 ? mergedLayers : layers, labels.Length);
    }

    private HashSet<string>? ChooseDxfLayers(IReadOnlyList<string> layers)
    {
        var panel = new System.Windows.Controls.DockPanel { Margin = new Thickness(12) };
        var buttons = new System.Windows.Controls.StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0)
        };
        var result = new HashSet<string>(layers, StringComparer.OrdinalIgnoreCase);
        var list = new System.Windows.Controls.StackPanel();
        foreach (string layer in layers)
        {
            var check = new System.Windows.Controls.CheckBox
            {
                Content = layer,
                IsChecked = true,
                Margin = new Thickness(4, 3, 4, 3),
                Tag = layer
            };
            check.Checked += (_, _) => result.Add(layer);
            check.Unchecked += (_, _) => result.Remove(layer);
            list.Children.Add(check);
        }
        var scroll = new System.Windows.Controls.ScrollViewer
        {
            Content = list,
            VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Disabled
        };
        System.Windows.Controls.DockPanel.SetDock(buttons, System.Windows.Controls.Dock.Bottom);
        panel.Children.Add(buttons);
        panel.Children.Add(scroll);
        var accept = new System.Windows.Controls.Button { Content = "Импортировать выбранные", MinWidth = 170, Padding = new Thickness(10, 5, 10, 5), Margin = new Thickness(6, 0, 0, 0), IsDefault = true };
        var cancel = new System.Windows.Controls.Button { Content = "Отмена", MinWidth = 85, Padding = new Thickness(10, 5, 10, 5), IsCancel = true };
        buttons.Children.Add(cancel);
        buttons.Children.Add(accept);
        var window = new Window
        {
            Title = "Слои DXF — включить в импорт пикетов",
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 380,
            Height = Math.Min(560, Math.Max(240, layers.Count * 30 + 110)),
            MinWidth = 300,
            MinHeight = 220,
            Background = System.Windows.Media.Brushes.White,
            Foreground = System.Windows.Media.Brushes.Black,
            Content = panel
        };
        accept.Click += (_, _) =>
        {
            if (result.Count == 0)
            {
                MessageBox.Show(window, "Выберите хотя бы один слой.", "Импорт DXF", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            window.DialogResult = true;
        };
        return window.ShowDialog() == true ? result : null;
    }

    private void OpenDtmWorkflow_Click(object sender, RoutedEventArgs e)
    {
        if (_cloud == null)
        {
            MessageBox.Show(this, "Сначала откройте облако точек с подтверждёнными координатами.", "Модель рельефа HCE600", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_groundPoints.Count < 3)
        {
            MessageBox.Show(this, "Сначала загрузите не менее трёх наземных точек, прошедших проверку точности.", "Модель рельефа HCE600", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (ChkConfirmPointCoordinates.IsChecked != true)
        {
            MessageBox.Show(this, "Перед построением модели рельефа подтвердите совпадение координатной системы и высотной основы точек и облака.", "Модель рельефа HCE600", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var window = new Hce600DtmWorkflowWindow(_cloud.FilePath, _groundPoints, _checkPoints) { Owner = this };
        window.ShowDialog();
    }

    private void PointAccuracy_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (CmbPointAccuracy?.SelectedIndex >= 0)
            _accuracyMetric = CmbPointAccuracy.SelectedIndex == 0 ? "HRMS" : "VRMS";
        if (TxtPointLegend != null)
            TxtPointLegend.Text = _accuracyMetric == "HRMS"
                ? "Плановая ошибка: зелёный ≈ 0 см → красный ≥ 8 см; круг — наземные, квадрат — контрольные."
                : "Высотная ошибка: зелёный ≈ 0 см → красный ≥ 10 см; круг — наземные, квадрат — контрольные.";
        CloudCanvas?.InvalidateVisual();
    }

    private void PointLayerChanged(object sender, RoutedEventArgs e) => CloudCanvas?.InvalidateVisual();

    private void FitCloud_Click(object sender, RoutedEventArgs e)
    {
        _fitAllSurveyPoints = false;
        _pivotSet = false;
        _zoom = 1;
        _panX = _panY = 0;
        CloudCanvas.InvalidateVisual();
    }

    private void FitAll_Click(object sender, RoutedEventArgs e)
    {
        _fitAllSurveyPoints = true;
        _pivotSet = false;
        _zoom = 1;
        _panX = _panY = 0;
        CloudCanvas.InvalidateVisual();
    }

    private void TopView_Click(object sender, RoutedEventArgs e)
    {
        _yaw = 0;
        _pitch = 0;
        _zoom = 1;
        _panX = _panY = 0;
        SharedOrientationChanged?.Invoke(_yaw, _pitch);
        CloudCanvas.InvalidateVisual();
    }

    private void IsoView_Click(object sender, RoutedEventArgs e)
    {
        _yaw = 38;
        _pitch = 32;
        _zoom = 1;
        _panX = _panY = 0;
        SharedOrientationChanged?.Invoke(_yaw, _pitch);
        CloudCanvas.InvalidateVisual();
    }

    private void CloudCanvas_PaintSurface(object? sender, SKPaintSurfaceEventArgs e)
    {
        SKCanvas canvas = e.Surface.Canvas;
        int width = e.Info.Width, height = e.Info.Height;
        canvas.Clear(new SKColor(5, 10, 18));
        if (_cloud == null || width <= 0 || height <= 0)
        {
            using var emptyPaint = new SKPaint { Color = new SKColor(148, 163, 184), IsAntialias = true };
            using var emptyFont = new SKFont(SKTypeface.Default, 18);
            canvas.DrawText("Откройте файл PLY, чтобы увидеть облако точек", 28, 42, SKTextAlign.Left, emptyFont, emptyPaint);
            return;
        }

        GetSceneBounds(out double minX, out double maxX, out double minY, out double maxY, out double minZ, out double maxZ);
        double spanX = Math.Max(1e-9, maxX - minX);
        double spanY = Math.Max(1e-9, maxY - minY);
        double spanZ = Math.Max(1e-9, maxZ - minZ);
        double span = Math.Max(spanX, Math.Max(spanY, spanZ));
        double scale = Math.Min(width, height) * 0.82 / span * _zoom;
        double cx = _pivotSet ? _pivotE : (minX + maxX) * 0.5;
        double cy = _pivotSet ? _pivotN : (minY + maxY) * 0.5;
        double cz = _pivotSet ? _pivotH : (minZ + maxZ) * 0.5;
        double yaw = _yaw * Math.PI / 180.0, pitch = _pitch * Math.PI / 180.0;
        double cosYaw = Math.Cos(yaw), sinYaw = Math.Sin(yaw);
        double cosPitch = Math.Cos(pitch), sinPitch = Math.Sin(pitch);

        // 4-bit RGB x 4 soft elevation-light bands keep draw calls bounded while
        // giving relief a readable ambient/depth cue (PLY point clouds have no surface normals).
        var buckets = new List<SKPoint>?[4096 * 4];
        foreach (var vertex in _cloud.DisplayVertices)
        {
            if (_excludedCloudPoints.Contains(CloudPointKey(vertex.X, vertex.Y, vertex.Z))) continue;
            double dx = vertex.X - cx, dy = vertex.Y - cy, dz = vertex.Z - cz;
            double rx = dx * cosYaw - dy * sinYaw;
            double ry = dx * sinYaw + dy * cosYaw;
            double screenY = ry * cosPitch - dz * sinPitch;
            float sx = (float)(width * 0.5 + _panX + rx * scale);
            float sy = (float)(height * 0.5 + _panY - screenY * scale);
            if (sx < -2 || sy < -2 || sx > width + 2 || sy > height + 2) continue;
            int colorKey = vertex.HasColor
                ? (vertex.R >> 4) << 8 | (vertex.G >> 4) << 4 | (vertex.B >> 4)
                : 0x6AD;
            double elevation = Math.Clamp((vertex.Z - minZ) / spanZ, 0.0, 1.0);
            int lightBand = Math.Clamp((int)Math.Round(elevation * 3.0), 0, 3);
            int key = colorKey * 4 + lightBand;
            (buckets[key] ??= new List<SKPoint>()).Add(new SKPoint(sx, sy));
        }

        using var paint = new SKPaint { IsAntialias = true, StrokeWidth = 2.6f, StrokeCap = SKStrokeCap.Round };
        for (int key = 0; key < buckets.Length; key++)
        {
            var points = buckets[key];
            if (points == null || points.Count == 0) continue;
            int colorKey = key / 4;
            int lightBand = key % 4;
            float ambient = 0.68f + lightBand * 0.105f;
            byte red = _cloud.HasColor ? (byte)(((colorKey >> 8) & 15) * 17) : (byte)90;
            byte green = _cloud.HasColor ? (byte)(((colorKey >> 4) & 15) * 17) : (byte)190;
            byte blue = _cloud.HasColor ? (byte)((colorKey & 15) * 17) : (byte)220;
            paint.Color = new SKColor(
                (byte)Math.Clamp((int)(red * ambient), 0, 255),
                (byte)Math.Clamp((int)(green * ambient), 0, 255),
                (byte)Math.Clamp((int)(blue * ambient), 0, 255));
            paint.StrokeWidth = 2.1f + lightBand * 0.18f;
            canvas.DrawPoints(SKPointMode.Points, points.ToArray(), paint);
        }

        if (_selectedCloudPoint is Hce600CloudDigitizing.Point3 selectedCloud)
        {
            double dx = selectedCloud.E - cx, dy = selectedCloud.N - cy, dz = selectedCloud.H - cz;
            double rx = dx * cosYaw - dy * sinYaw, ry = dx * sinYaw + dy * cosYaw;
            float sx = (float)(width * .5 + _panX + rx * scale);
            float sy = (float)(height * .5 + _panY - (ry * cosPitch - dz * sinPitch) * scale);
            using var selectedPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke,
                StrokeWidth = 2.5f, Color = new SKColor(255, 183, 77, 245) };
            canvas.DrawCircle(sx, sy, 10, selectedPaint);
            canvas.DrawLine(sx - 14, sy, sx + 14, sy, selectedPaint);
            canvas.DrawLine(sx, sy - 14, sx, sy + 14, selectedPaint);
        }

        if (ChkShowOverviewLayer.IsChecked == true && _overviewClouds.Count > 0)
        {
            using var overviewPaint = new SKPaint { IsAntialias = false, StrokeWidth = 1.5f, StrokeCap = SKStrokeCap.Round, Color = new SKColor(125, 135, 150, 100) };
            foreach (var overview in _overviewClouds)
            {
                foreach (var vertex in overview.DisplayVertices)
                {
                    double dx = vertex.X - cx, dy = vertex.Y - cy, dz = vertex.Z - cz;
                    double rx = dx * cosYaw - dy * sinYaw;
                    double ry = dx * sinYaw + dy * cosYaw;
                    double screenY = ry * cosPitch - dz * sinPitch;
                    float sx = (float)(width * 0.5 + _panX + rx * scale);
                    float sy = (float)(height * 0.5 + _panY - screenY * scale);
                    if (sx >= -2 && sy >= -2 && sx <= width + 2 && sy <= height + 2)
                        canvas.DrawPoint(sx, sy, overviewPaint);
                }
            }
        }

        // DXF survey points are visual reference markers immediately after layer selection.
        // CRS/datum confirmation remains mandatory for CSV/TXT overlays and engineering DTM.
        bool coordinatesConfirmed = ChkConfirmPointCoordinates.IsChecked == true;
        if (ChkShowGroundPoints.IsChecked == true)
        {
            var visibleGround = coordinatesConfirmed
                ? _groundPoints
                : _groundPoints.Where(p => Path.GetExtension(p.SourceFilePath).Equals(".dxf", StringComparison.OrdinalIgnoreCase)).ToArray();
            DrawSurveyPoints(canvas, visibleGround, false, width, height, cx, cy, cz, scale,
                cosYaw, sinYaw, cosPitch, sinPitch);
        }
        if (ChkShowCheckPoints.IsChecked == true)
        {
            var visibleChecks = coordinatesConfirmed
                ? _checkPoints
                : _checkPoints.Where(p => Path.GetExtension(p.SourceFilePath).Equals(".dxf", StringComparison.OrdinalIgnoreCase)).ToArray();
            DrawSurveyPoints(canvas, visibleChecks, true, width, height, cx, cy, cz, scale,
                cosYaw, sinYaw, cosPitch, sinPitch);
        }

        using var axisPaint = new SKPaint { IsAntialias = true, StrokeWidth = 2 };
        using var axisFont = new SKFont(SKTypeface.Default, 12);
        float ax = 28, ay = height - 34;
        axisPaint.Color = new SKColor(239, 100, 100); canvas.DrawLine(ax, ay, ax + 28, ay, axisPaint); canvas.DrawText("X", ax + 31, ay + 4, SKTextAlign.Left, axisFont, axisPaint);
        axisPaint.Color = new SKColor(100, 210, 140); canvas.DrawLine(ax, ay, ax, ay - 28, axisPaint); canvas.DrawText("Z", ax + 5, ay - 30, SKTextAlign.Left, axisFont, axisPaint);
        axisPaint.Color = new SKColor(110, 160, 245); canvas.DrawText("Y", ax + 5, ay + 18, SKTextAlign.Left, axisFont, axisPaint);

        // MeshLab-like translucent trackball guide, visible only during camera rotation.
        if (_dragging && !_panDragging)
        {
            float tx = (float)(width * .5 + _panX), ty = (float)(height * .5 + _panY);
            using var track = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.1f, Color = new SKColor(180, 210, 235, 65) };
            canvas.DrawCircle(tx, ty, 34, track);
            canvas.Save();
            canvas.RotateDegrees(55, tx, ty); canvas.DrawOval(tx, ty, 34, 17, track);
            canvas.RotateDegrees(65, tx, ty); canvas.DrawOval(tx, ty, 34, 17, track);
            canvas.Restore();
        }

        // Cardinal compass and the same Taj-Mahal motif used by the main-window orbit gizmo.
        float compassX = width - 58, compassY = 58;
        using (var compass = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.5f, Color = new SKColor(190, 210, 230, 190) })
        using (var compassText = new SKPaint { IsAntialias = true, Color = new SKColor(220, 230, 240) })
        using (var compassFont = new SKFont(SKTypeface.Default, 10))
        {
            canvas.DrawCircle(compassX, compassY, 29, compass);
            canvas.Save();
            canvas.RotateDegrees((float)-_yaw, compassX, compassY);
            DrawTajMahalMotif(canvas, compassX, compassY, 15f);
            canvas.Restore();
            canvas.DrawText("С", compassX - 3, compassY - 34, SKTextAlign.Center, compassFont, compassText);
            canvas.DrawText("Ю", compassX - 3, compassY + 43, SKTextAlign.Center, compassFont, compassText);
            canvas.DrawText("З", compassX - 43, compassY + 4, SKTextAlign.Center, compassFont, compassText);
            canvas.DrawText("В", compassX + 42, compassY + 4, SKTextAlign.Center, compassFont, compassText);
            float radians = (float)(-_yaw * Math.PI / 180.0);
            float nx = compassX + (float)Math.Sin(radians) * 22;
            float ny = compassY - (float)Math.Cos(radians) * 22;
            using var needle = new SKPaint { IsAntialias = true, StrokeWidth = 2.5f, Color = new SKColor(245, 120, 90) };
            canvas.DrawLine(compassX, compassY, nx, ny, needle);
        }

        // User-created geometry is drawn without permanent vertex labels.
        using (var digitizePaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke,
            StrokeWidth = 2.2f, Color = new SKColor(250, 190, 70, 230) })
        {
            SKPoint? previous = null;
            foreach (var p in _digitizedPolyline)
            {
                double dx = p.E - cx, dy = p.N - cy, dz = p.H - cz;
                double rx = dx * cosYaw - dy * sinYaw, ry = dx * sinYaw + dy * cosYaw;
                float sx = (float)(width * .5 + _panX + rx * scale);
                float sy = (float)(height * .5 + _panY - (ry * cosPitch - dz * sinPitch) * scale);
                var current = new SKPoint(sx, sy);
                if (previous.HasValue) canvas.DrawLine(previous.Value, current, digitizePaint);
                previous = current;
            }
        }
        using (var picketPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke,
            StrokeWidth = 2, Color = new SKColor(80, 230, 190, 230) })
        {
            foreach (var p in _digitizedPickets)
            {
                double dx = p.E - cx, dy = p.N - cy, dz = p.H - cz;
                double rx = dx * cosYaw - dy * sinYaw, ry = dx * sinYaw + dy * cosYaw;
                float sx = (float)(width * .5 + _panX + rx * scale);
                float sy = (float)(height * .5 + _panY - (ry * cosPitch - dz * sinPitch) * scale);
                canvas.DrawLine(sx - 6, sy, sx + 6, sy, picketPaint);
                canvas.DrawLine(sx, sy - 6, sx, sy + 6, picketPaint);
            }
        }
    }

    private void DrawSurveyPoints(SKCanvas canvas, IReadOnlyList<Hce600GroundControlPoint> points,
        bool isCheck, int width, int height, double cx, double cy, double cz, double scale,
        double cosYaw, double sinYaw, double cosPitch, double sinPitch)
    {
        using var markerPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        using var outlinePaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 2.5f, Color = SKColors.White };
        using var textFont = new SKFont(SKTypeface.Default, 12);
        using var textOutline = new SKPaint { IsAntialias = true, Color = new SKColor(5, 10, 18), Style = SKPaintStyle.Stroke, StrokeWidth = 3.5f };
        using var textPaint = new SKPaint { IsAntialias = true, Color = SKColors.White };
        foreach (var point in points)
        {
            double dx = point.Easting - cx, dy = point.Northing - cy, dz = point.GroundElevation - cz;
            double rx = dx * cosYaw - dy * sinYaw;
            double ry = dx * sinYaw + dy * cosYaw;
            double screenY = ry * cosPitch - dz * sinPitch;
            float sx = (float)(width * 0.5 + _panX + rx * scale);
            float sy = (float)(height * 0.5 + _panY - screenY * scale);
            if (sx < 0 || sy < 0 || sx > width || sy > height) continue;
            if (point.QualityMetricsAvailable)
            {
                double accuracy = _accuracyMetric == "HRMS" ? point.HrmsMeters : point.VrmsMeters;
                double limit = _accuracyMetric == "HRMS" ? 0.08 : 0.10;
                float t = (float)Math.Clamp(accuracy / limit, 0, 1);
                markerPaint.Color = new SKColor((byte)(40 + 210 * t), (byte)(210 - 155 * t), 70);
            }
            else
            {
                // Missing accuracy metadata is unknown, never a synthetic 0 m error.
                markerPaint.Color = new SKColor(255, 190, 40);
            }
            bool highlighted = ReferenceEquals(point, _hoveredSurveyPoint) ||
                ReferenceEquals(point, _selectedSurveyPoint);
            float markerRadius = highlighted ? 9f : 7f;
            using var halo = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke,
                StrokeWidth = highlighted ? 4.5f : 3.2f, Color = new SKColor(5, 10, 18, 245) };
            if (isCheck)
            {
                var rect = new SKRect(sx - markerRadius, sy - markerRadius, sx + markerRadius, sy + markerRadius);
                canvas.DrawRect(rect, markerPaint);
                canvas.DrawRect(rect, halo);
                canvas.DrawRect(rect, outlinePaint);
            }
            else
            {
                canvas.DrawCircle(sx, sy, markerRadius, markerPaint);
                canvas.DrawCircle(sx, sy, markerRadius, halo);
                canvas.DrawCircle(sx, sy, markerRadius, outlinePaint);
            }
            canvas.DrawLine(sx - 11, sy, sx + 11, sy, outlinePaint);
            canvas.DrawLine(sx, sy - 11, sx, sy + 11, outlinePaint);
            if (highlighted)
            {
                string label = (point.Id.StartsWith("ТОЧКА_", StringComparison.OrdinalIgnoreCase) ||
                    point.Id.StartsWith("КОНТР_", StringComparison.OrdinalIgnoreCase)
                    ? point.Id.Substring(point.Id.IndexOf('_') + 1) : point.Id) +
                    $"  H={point.GroundElevation:F3}";
                canvas.DrawText(label, sx + 9, sy - 8, SKTextAlign.Left, textFont, textOutline);
                canvas.DrawText(label, sx + 9, sy - 8, SKTextAlign.Left, textFont, textPaint);
            }
            else
            {
                canvas.DrawLine(sx - 10, sy, sx + 10, sy, outlinePaint);
                canvas.DrawLine(sx, sy - 10, sx, sy + 10, outlinePaint);
            }
        }
    }



    private static void DrawTajMahalMotif(SKCanvas canvas, float cx, float cy, float radius)
    {
        using var stroke = new SKPaint { Color = new SKColor(241, 245, 249, 225), StrokeWidth = 1.1f,
            Style = SKPaintStyle.Stroke, IsAntialias = true };
        using var fill = new SKPaint { Color = new SKColor(226, 232, 240, 205), Style = SKPaintStyle.Fill, IsAntialias = true };
        float m = radius * 0.43f;
        canvas.DrawRect(new SKRect(cx - m * .66f, cy + m * .12f, cx + m * .66f, cy + m * .58f), fill);
        canvas.DrawRect(new SKRect(cx - m * .78f, cy + m * .48f, cx + m * .78f, cy + m * .64f), fill);
        using (var dome = new SKPath())
        {
            dome.MoveTo(cx - m * .40f, cy + m * .16f);
            dome.CubicTo(cx - m * .42f, cy - m * .10f, cx - m * .17f, cy - m * .43f, cx, cy - m * .47f);
            dome.CubicTo(cx + m * .17f, cy - m * .43f, cx + m * .42f, cy - m * .10f, cx + m * .40f, cy + m * .16f);
            dome.Close(); canvas.DrawPath(dome, fill); canvas.DrawPath(dome, stroke);
        }
        canvas.DrawLine(cx, cy - m * .47f, cx, cy - m * .68f, stroke);
        canvas.DrawCircle(cx, cy - m * .70f, m * .035f, fill);
        foreach (float side in new[] { -1f, 1f })
        foreach (float offset in new[] { .70f, .91f })
        {
            float tx = cx + side * m * offset;
            canvas.DrawRect(new SKRect(tx - m * .045f, cy - m * .02f, tx + m * .045f, cy + m * .62f), fill);
            canvas.DrawCircle(tx, cy - m * .06f, m * .075f, fill);
            canvas.DrawLine(tx, cy - m * .12f, tx, cy - m * .22f, stroke);
        }
        canvas.DrawCircle(cx - m * .48f, cy + m * .02f, m * .15f, fill);
        canvas.DrawCircle(cx + m * .48f, cy + m * .02f, m * .15f, fill);
        canvas.DrawLine(cx - m * .98f, cy + m * .64f, cx + m * .98f, cy + m * .64f, stroke);
    }

    private void PointPickMode_Click(object sender, RoutedEventArgs e)
    {
        _pointPickMode = true; _rulerMode = _polylineMode = _picketMode = false;
        TxtViewerStatus.Text = "Щёлкните по облаку, чтобы увидеть координаты.";
    }

    private void RulerMode_Click(object sender, RoutedEventArgs e)
    {
        _rulerPoints.Clear();
        _rulerMode = true; _pointPickMode = _polylineMode = _picketMode = false;
        TxtViewerStatus.Text = "Измерение расстояния: выберите первую точку.";
    }

    private void PolylineMode_Click(object sender, RoutedEventArgs e)
    {
        _polylineMode = !_polylineMode;
        _pointPickMode = _rulerMode = _picketMode = false;
        TxtViewerStatus.Text = _polylineMode
            ? "Оцифровка активна: кликайте по вершинам облака; повторное нажатие завершит линию."
            : "Оцифровка полилинии завершена. Вершин: " + _digitizedPolyline.Count;
    }

    private void PicketMode_Click(object sender, RoutedEventArgs e)
    {
        _picketMode = true; _pointPickMode = _rulerMode = _polylineMode = false;
        TxtViewerStatus.Text = "Щёлкните по вершине облака, чтобы добавить съёмочную точку.";
    }

    private void ExportDigitizedDxf_Click(object sender, RoutedEventArgs e)
    {
        if (_digitizedPolyline.Count < 2 && _digitizedPickets.Count == 0)
        {
            MessageBox.Show(this, "Для DXF-экспорта добавьте 3D-полилинию (не менее двух вершин) или хотя бы один пикет.",
                "Пространственное черчение", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new SaveFileDialog { Title = "Экспорт 3D-оцифровки", Filter = "DXF (*.dxf)|*.dxf",
            FileName = "HCE600_3D_DIGITIZED.dxf", DefaultExt = ".dxf" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            Hce600CloudDigitizing.ExportDxf(dialog.FileName, _digitizedPolyline, _digitizedPickets);
            TxtViewerStatus.Text = "Чертёж сохранён: " + dialog.FileName;
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Сохранение чертежа", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private Hce600CloudDigitizing.Point3? FindNearestCloudVertex(string cloudPath, Point screen,
        double width, double height, double yawDegrees, double pitchDegrees, double zoom, double panX, double panY,
        double minX, double maxX, double minY, double maxY, double minZ, double maxZ)
    {
        if (string.IsNullOrWhiteSpace(cloudPath)) return null;
        if (width <= 0 || height <= 0) return null;
        double span = Math.Max(maxX - minX, Math.Max(maxY - minY, maxZ - minZ));
        double scale = Math.Min(width, height) * 0.82 / Math.Max(1e-9, span) * zoom;
        double cx = (minX + maxX) * .5, cy = (minY + maxY) * .5, cz = (minZ + maxZ) * .5;
        double yaw = yawDegrees * Math.PI / 180.0, pitch = pitchDegrees * Math.PI / 180.0;
        double cosYaw = Math.Cos(yaw), sinYaw = Math.Sin(yaw), cosPitch = Math.Cos(pitch), sinPitch = Math.Sin(pitch);
        double best = 14 * 14;
        Hce600CloudDigitizing.Point3? result = null;
        PlyPointCloudReader.ReadVertices(cloudPath, v =>
        {
            if (!double.IsFinite(v.X) || !double.IsFinite(v.Y) || !double.IsFinite(v.Z)) return;
            double dx = v.X - cx, dy = v.Y - cy, dz = v.Z - cz;
            double rx = dx * cosYaw - dy * sinYaw;
            double ry = dx * sinYaw + dy * cosYaw;
            double screenY = ry * cosPitch - dz * sinPitch;
            double sx = width * .5 + panX + rx * scale;
            double sy = height * .5 + panY - screenY * scale;
            double ddx = sx - screen.X, ddy = sy - screen.Y, distance = ddx * ddx + ddy * ddy;
            if (distance < best)
            {
                best = distance;
                result = new Hce600CloudDigitizing.Point3(v.X, v.Y, v.Z);
            }
        });
        return result;
    }

    private void AcceptDigitizedPick(Hce600CloudDigitizing.Point3 point)
    {
        if (_pointPickMode)
        {
            _pointPickMode = false;
            TxtCloudInfo.Text = $"Выбрана вершина: E={point.E:F3}; N={point.N:F3}; H={point.H:F3}.";
        }
        else if (_rulerMode)
        {
            _rulerPoints.Add(point);
            if (_rulerPoints.Count == 2)
            {
                var m = Hce600CloudDigitizing.Measure(_rulerPoints[0], _rulerPoints[1]);
                TxtCloudInfo.Text = $"3D={m.Distance3D:F3} м; dS={m.HorizontalDistance:F3} м; ΔH={m.DeltaH:F3} м; уклон={(m.SlopePerMille.HasValue ? m.SlopePerMille.Value.ToString("F1", CultureInfo.InvariantCulture) + "‰" : "не определён (dS=0)")}.";
                _rulerMode = false; _rulerPoints.Clear();
            }
            else TxtViewerStatus.Text = "Выберите вторую точку для измерения расстояния.";
        }
        else if (_polylineMode)
        {
            _digitizedPolyline.Add(point);
            TxtViewerStatus.Text = "В линии точек: " + _digitizedPolyline.Count;
        }
        else if (_picketMode)
        {
            _digitizedPickets.Add(point); _picketMode = false;
            TxtCloudInfo.Text = $"Добавлен пикет: E={point.E:F3}; N={point.N:F3}; H={point.H:F3}. Всего: {_digitizedPickets.Count}.";
        }
        CloudCanvas.InvalidateVisual();
    }

    private async void CloudCanvas_MouseDown(object sender, MouseButtonEventArgs e)
    {
        Point click = e.GetPosition(CloudCanvas);
        if (e.ChangedButton == MouseButton.Right)
        {
            SelectPointAt(click);
            if (_selectedSurveyPoint != null || _selectedCloudPoint.HasValue)
                ShowSelectedPointContextMenu();
            e.Handled = true;
            return;
        }

        if (e.ChangedButton == MouseButton.Middle ||
            (e.ChangedButton == MouseButton.Left && (Keyboard.Modifiers & ModifierKeys.Shift) != 0))
        {
            _dragging = true;
            _panDragging = true;
            _dragMoved = false;
            _lastMouse = click;
            CloudCanvas.CaptureMouse();
            e.Handled = true;
            return;
        }
        if (e.ChangedButton != MouseButton.Left) return;

        if (!_pointPickMode && !_rulerMode && !_polylineMode && !_picketMode &&
            click.X >= CloudCanvas.ActualWidth - 90 && click.X <= CloudCanvas.ActualWidth - 26 &&
            click.Y >= 26 && click.Y <= 90)
        {
            _yaw = 38; _pitch = 32; _zoom = 1; _panX = _panY = 0; _pivotSet = false;
            TxtViewerStatus.Text = "Общий вид восстановлен нажатием на компас.";
            SharedOrientationChanged?.Invoke(_yaw, _pitch);
            CloudCanvas.InvalidateVisual(); e.Handled = true; return;
        }

        if (_pointPickMode || _rulerMode || _polylineMode || _picketMode)
        {
            if (_cloud == null) { e.Handled = true; return; }
            TxtViewerStatus.Text = "Поиск ближайшей вершины…";
            string cloudPath = _cloud.FilePath;
            double width = CloudCanvas.ActualWidth, height = CloudCanvas.ActualHeight;
            double yaw = _yaw, pitch = _pitch, zoom = _zoom, panX = _panX, panY = _panY;
            GetSceneBounds(out double minX, out double maxX, out double minY, out double maxY, out double minZ, out double maxZ);
            var snapped = await Task.Run(() => FindNearestCloudVertex(cloudPath, click, width, height,
                yaw, pitch, zoom, panX, panY, minX, maxX, minY, maxY, minZ, maxZ));
            if (snapped.HasValue) AcceptDigitizedPick(snapped.Value);
            else TxtViewerStatus.Text = "Рядом с курсором нет вершины облака в радиусе привязки.";
            e.Handled = true;
            return;
        }

        if (e.ClickCount >= 2)
        {
            SelectPointAt(click);
            if (_selectedSurveyPoint != null)
                CenterOnPoint(_selectedSurveyPoint.Easting, _selectedSurveyPoint.Northing, _selectedSurveyPoint.GroundElevation);
            else if (_selectedCloudPoint is Hce600CloudDigitizing.Point3 selected)
                CenterOnPoint(selected.E, selected.N, selected.H);
            e.Handled = true;
            return;
        }

        _dragging = true;
        _panDragging = false;
        _dragMoved = false;
        _lastMouse = click;
        CloudCanvas.CaptureMouse();
        e.Handled = true;
    }

    private void CloudCanvas_MouseMove(object sender, MouseEventArgs e)
    {
        Point current = e.GetPosition(CloudCanvas);
        if (!_dragging || (e.LeftButton != MouseButtonState.Pressed && e.MiddleButton != MouseButtonState.Pressed))
        {
            if (TryHitSurveyPoint(current, out var surveyHit))
            {
                if (!ReferenceEquals(surveyHit, _hoveredSurveyPoint) || _hoveredCloudPoint.HasValue)
                {
                    _hoveredSurveyPoint = surveyHit;
                    _hoveredCloudPoint = null;
                    TxtViewerStatus.Text = $"Пикет {surveyHit!.Id}: E={surveyHit.Easting:F3}; N={surveyHit.Northing:F3}; H={surveyHit.GroundElevation:F3} м";
                    CloudCanvas.InvalidateVisual();
                }
            }
            else if (TryHitCloudDisplayVertex(current, out var cloudHit))
            {
                if (_hoveredSurveyPoint != null || !_hoveredCloudPoint.HasValue ||
                    CloudPointKey(_hoveredCloudPoint.Value.E, _hoveredCloudPoint.Value.N, _hoveredCloudPoint.Value.H) !=
                    CloudPointKey(cloudHit.E, cloudHit.N, cloudHit.H))
                {
                    _hoveredSurveyPoint = null;
                    _hoveredCloudPoint = cloudHit;
                    TxtViewerStatus.Text = $"Облако: E={cloudHit.E:F3}; N={cloudHit.N:F3}; H={cloudHit.H:F3} м";
                    CloudCanvas.InvalidateVisual();
                }
            }
            else if (_hoveredSurveyPoint != null || _hoveredCloudPoint.HasValue)
            {
                _hoveredSurveyPoint = null;
                _hoveredCloudPoint = null;
                CloudCanvas.InvalidateVisual();
            }
            return;
        }

        double dx = current.X - _lastMouse.X, dy = current.Y - _lastMouse.Y;
        if (Math.Abs(dx) + Math.Abs(dy) > 1.5) _dragMoved = true;
        if (_panDragging)
        {
            _panX += dx;
            _panY += dy;
        }
        else
        {
            _yaw += dx * 0.45;
            _pitch = Math.Clamp(_pitch + dy * 0.35, -89.5, 89.5);
            SharedOrientationChanged?.Invoke(_yaw, _pitch);
        }
        _lastMouse = current;
        CloudCanvas.InvalidateVisual();
    }

    private void CloudCanvas_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left && e.ChangedButton != MouseButton.Middle) return;
        bool wasPan = _panDragging;
        bool moved = _dragMoved;
        _dragging = false;
        _panDragging = false;
        CloudCanvas.ReleaseMouseCapture();
        if (!wasPan && !moved && e.ChangedButton == MouseButton.Left)
            SelectPointAt(e.GetPosition(CloudCanvas));
        CloudCanvas.InvalidateVisual();
    }

    private void CloudCanvas_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        Point cursor = e.GetPosition(CloudCanvas);
        double oldZoom = _zoom;
        double factor = e.Delta > 0 ? 1.08 : 1 / 1.08;
        _zoom = Math.Clamp(_zoom * factor, 0.02, 100);
        double ratio = _zoom / Math.Max(1e-9, oldZoom);
        double centerX = CloudCanvas.ActualWidth * 0.5 + _panX;
        double centerY = CloudCanvas.ActualHeight * 0.5 + _panY;
        _panX += (cursor.X - centerX) * (1 - ratio);
        _panY += (cursor.Y - centerY) * (1 - ratio);
        CloudCanvas.InvalidateVisual();
        e.Handled = true;
    }

    private void GetSceneBounds(out double minX, out double maxX, out double minY, out double maxY,
        out double minZ, out double maxZ)
    {
        if (_cloud == null)
        {
            minX = minY = minZ = -1;
            maxX = maxY = maxZ = 1;
            return;
        }
        minX = _cloud.MinX; maxX = _cloud.MaxX;
        minY = _cloud.MinY; maxY = _cloud.MaxY;
        minZ = _cloud.MinZ; maxZ = _cloud.MaxZ;

        if (_excludedCloudPoints.Count > 0)
        {
            var visible = _cloud.DisplayVertices.Where(v => !_excludedCloudPoints.Contains(CloudPointKey(v.X, v.Y, v.Z))).ToArray();
            if (visible.Length > 0)
            {
                minX = visible.Min(v => v.X); maxX = visible.Max(v => v.X);
                minY = visible.Min(v => v.Y); maxY = visible.Max(v => v.Y);
                minZ = visible.Min(v => v.Z); maxZ = visible.Max(v => v.Z);
            }
        }
        if (_fitAllSurveyPoints)
        {
            var anchors = _groundPoints.Concat(_checkPoints).ToArray();
            if (anchors.Length > 0)
            {
                minX = Math.Min(minX, anchors.Min(p => p.Easting)); maxX = Math.Max(maxX, anchors.Max(p => p.Easting));
                minY = Math.Min(minY, anchors.Min(p => p.Northing)); maxY = Math.Max(maxY, anchors.Max(p => p.Northing));
                minZ = Math.Min(minZ, anchors.Min(p => p.GroundElevation)); maxZ = Math.Max(maxZ, anchors.Max(p => p.GroundElevation));
            }
        }
    }

    private static string CloudPointKey(double e, double n, double h) =>
        $"{Math.Round(e, 3).ToString("F3", CultureInfo.InvariantCulture)}|" +
        $"{Math.Round(n, 3).ToString("F3", CultureInfo.InvariantCulture)}|" +
        $"{Math.Round(h, 3).ToString("F3", CultureInfo.InvariantCulture)}";

    private void SelectPointAt(Point screen)
    {
        if (TryHitSurveyPoint(screen, out var surveyHit))
        {
            _selectedSurveyPoint = surveyHit;
            _selectedCloudPoint = null;
            _hoveredSurveyPoint = surveyHit;
            _hoveredCloudPoint = null;
            string layer = string.IsNullOrWhiteSpace(surveyHit!.SourceFilePath) ? "(не задан)" : Path.GetFileName(surveyHit.SourceFilePath);
            TxtCloudInfo.Text = $"Тип: {surveyHit.Classification}\nИмя/код: {surveyHit.Id}\nСлой/источник: {layer}\nE={surveyHit.Easting:F3}; N={surveyHit.Northing:F3}; H={surveyHit.GroundElevation:F3} м";
            CloudCanvas.InvalidateVisual();
            return;
        }
        if (TryHitCloudDisplayVertex(screen, out var cloudHit))
        {
            _selectedCloudPoint = cloudHit;
            _selectedSurveyPoint = null;
            _hoveredCloudPoint = cloudHit;
            _hoveredSurveyPoint = null;
            TxtCloudInfo.Text = $"Тип: Вершина облака PLY\nИмя/код: vertex\nСлой/источник: {Path.GetFileName(_cloud?.FilePath ?? string.Empty)}\nE={cloudHit.E:F3}; N={cloudHit.N:F3}; H={cloudHit.H:F3} м";
            CloudCanvas.InvalidateVisual();
            return;
        }
        _selectedSurveyPoint = null;
        _selectedCloudPoint = null;
        CloudCanvas.InvalidateVisual();
    }

    private bool TryHitCloudDisplayVertex(Point screen, out Hce600CloudDigitizing.Point3 hit)
    {
        hit = default;
        if (_cloud == null || CloudCanvas.ActualWidth <= 0 || CloudCanvas.ActualHeight <= 0) return false;
        GetSceneBounds(out double minX, out double maxX, out double minY, out double maxY, out double minZ, out double maxZ);
        double span = Math.Max(1e-9, Math.Max(maxX - minX, Math.Max(maxY - minY, maxZ - minZ)));
        double scale = Math.Min(CloudCanvas.ActualWidth, CloudCanvas.ActualHeight) * 0.82 / span * _zoom;
        double cx = _pivotSet ? _pivotE : (minX + maxX) * 0.5;
        double cy = _pivotSet ? _pivotN : (minY + maxY) * 0.5;
        double cz = _pivotSet ? _pivotH : (minZ + maxZ) * 0.5;
        double yaw = _yaw * Math.PI / 180.0, pitch = _pitch * Math.PI / 180.0;
        double cosYaw = Math.Cos(yaw), sinYaw = Math.Sin(yaw), cosPitch = Math.Cos(pitch), sinPitch = Math.Sin(pitch);
        double best = 15 * 15;
        foreach (var vertex in _cloud.DisplayVertices)
        {
            if (_excludedCloudPoints.Contains(CloudPointKey(vertex.X, vertex.Y, vertex.Z))) continue;
            double dx = vertex.X - cx, dy = vertex.Y - cy, dz = vertex.Z - cz;
            double rx = dx * cosYaw - dy * sinYaw, ry = dx * sinYaw + dy * cosYaw;
            double sy3d = ry * cosPitch - dz * sinPitch;
            double sx = CloudCanvas.ActualWidth * .5 + _panX + rx * scale;
            double sy = CloudCanvas.ActualHeight * .5 + _panY - sy3d * scale;
            double d2 = Math.Pow(sx - screen.X, 2) + Math.Pow(sy - screen.Y, 2);
            if (d2 < best) { best = d2; hit = new Hce600CloudDigitizing.Point3(vertex.X, vertex.Y, vertex.Z); }
        }
        return best < 15 * 15;
    }

    private void CenterOnPoint(double e, double n, double h)
    {
        _pivotE = e; _pivotN = n; _pivotH = h; _pivotSet = true;
        _cameraZoomStart = _zoom;
        _cameraZoomTarget = Math.Clamp(_zoom * 1.45, 0.02, 100);
        _cameraZoomTick = 0;
        _cameraZoomTimer?.Stop();
        _cameraZoomTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _cameraZoomTimer.Tick += (_, _) =>
        {
            _cameraZoomTick++;
            double t = Math.Min(1, _cameraZoomTick / 12.0);
            double eased = 1 - Math.Pow(1 - t, 3);
            _zoom = _cameraZoomStart + (_cameraZoomTarget - _cameraZoomStart) * eased;
            CloudCanvas.InvalidateVisual();
            if (t >= 1) _cameraZoomTimer?.Stop();
        };
        _cameraZoomTimer.Start();
        TxtViewerStatus.Text = $"Центр вращения: E={e:F3}; N={n:F3}; H={h:F3} м";
    }

    private void ShowSelectedPointContextMenu()
    {
        var menu = new ContextMenu();
        var exclude = new MenuItem { Header = "Удалить / исключить из сцены" };
        exclude.Click += (_, _) => ExcludeSelectedPoint();
        menu.Items.Add(exclude);
        var edit = new MenuItem { Header = "Перенести / редактировать координаты E, N, H", IsEnabled = _selectedSurveyPoint != null };
        edit.Click += (_, _) => EditSelectedSurveyPoint();
        menu.Items.Add(edit);
        var ground = new MenuItem { Header = "Назначить опорной (Ground)", IsEnabled = _selectedSurveyPoint != null };
        ground.Click += (_, _) => AssignSelectedSurveyPoint(false);
        menu.Items.Add(ground);
        var check = new MenuItem { Header = "Назначить контрольной (Check)", IsEnabled = _selectedSurveyPoint != null };
        check.Click += (_, _) => AssignSelectedSurveyPoint(true);
        menu.Items.Add(check);
        var center = new MenuItem { Header = "Центрировать камеру на точке" };
        center.Click += (_, _) =>
        {
            if (_selectedSurveyPoint != null) CenterOnPoint(_selectedSurveyPoint.Easting, _selectedSurveyPoint.Northing, _selectedSurveyPoint.GroundElevation);
            else if (_selectedCloudPoint is Hce600CloudDigitizing.Point3 p) CenterOnPoint(p.E, p.N, p.H);
        };
        menu.Items.Add(center);
        var copy = new MenuItem { Header = "Скопировать координаты E, N, H" };
        copy.Click += (_, _) =>
        {
            if (_selectedSurveyPoint != null)
                Clipboard.SetText($"{_selectedSurveyPoint.Easting:F3}\t{_selectedSurveyPoint.Northing:F3}\t{_selectedSurveyPoint.GroundElevation:F3}");
            else if (_selectedCloudPoint is Hce600CloudDigitizing.Point3 p)
                Clipboard.SetText($"{p.E:F3}\t{p.N:F3}\t{p.H:F3}");
        };
        menu.Items.Add(copy);
        CloudCanvas.ContextMenu = menu;
        menu.PlacementTarget = CloudCanvas;
        menu.IsOpen = true;
    }

    private void ExcludeSelectedPoint()
    {
        if (_selectedSurveyPoint != null)
        {
            _groundPoints = _groundPoints.Where(p => !ReferenceEquals(p, _selectedSurveyPoint)).ToArray();
            _checkPoints = _checkPoints.Where(p => !ReferenceEquals(p, _selectedSurveyPoint)).ToArray();
            _selectedSurveyPoint = null;
        }
        else if (_selectedCloudPoint is Hce600CloudDigitizing.Point3 point)
        {
            _excludedCloudPoints.Add(CloudPointKey(point.E, point.N, point.H));
            _selectedCloudPoint = null;
        }
        CloudCanvas.InvalidateVisual();
    }

    private void EditSelectedSurveyPoint()
    {
        if (_selectedSurveyPoint == null) return;
        var point = _selectedSurveyPoint;
        var dialog = new Window { Title = "Редактировать координаты пикета", Owner = this,
            Width = 340, Height = 250, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize, Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(17, 28, 49)) };
        var panel = new StackPanel { Margin = new Thickness(14) };
        TextBox MakeField(string label, double value)
        {
            panel.Children.Add(new TextBlock { Text = label, Foreground = System.Windows.Media.Brushes.White, Margin = new Thickness(0, 5, 0, 2) });
            var box = new TextBox { Text = value.ToString("F3", CultureInfo.InvariantCulture), Padding = new Thickness(6) };
            panel.Children.Add(box);
            return box;
        }
        var eBox = MakeField("E", point.Easting);
        var nBox = MakeField("N", point.Northing);
        var hBox = MakeField("H", point.GroundElevation);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        var save = new Button { Content = "Сохранить", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Отмена", Padding = new Thickness(12, 5, 12, 5) };
        save.Click += (_, _) => dialog.DialogResult = true;
        cancel.Click += (_, _) => dialog.DialogResult = false;
        buttons.Children.Add(save); buttons.Children.Add(cancel); panel.Children.Add(buttons); dialog.Content = panel;
        if (dialog.ShowDialog() != true) return;
        if (!double.TryParse(eBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double e) ||
            !double.TryParse(nBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) ||
            !double.TryParse(hBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double h) ||
            !double.IsFinite(e) || !double.IsFinite(n) || !double.IsFinite(h))
        {
            MessageBox.Show(this, "Введите конечные координаты E, N, H (метры, десятичная точка).", "Координаты", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var updated = CloneSurveyPoint(point, e, n, h, point.Classification);
        _groundPoints = _groundPoints.Select(p => ReferenceEquals(p, point) ? updated : p).ToArray();
        _checkPoints = _checkPoints.Select(p => ReferenceEquals(p, point) ? updated : p).ToArray();
        _selectedSurveyPoint = updated;
        _selectedCloudPoint = null;
        _hoveredSurveyPoint = updated;
        TxtCloudInfo.Text = $"Пикет {updated.Id} перемещён: E={e:F3}; N={n:F3}; H={h:F3} м.";
        CloudCanvas.InvalidateVisual();
    }

    private void AssignSelectedSurveyPoint(bool toCheck)
    {
        if (_selectedSurveyPoint == null) return;
        var point = _selectedSurveyPoint;
        var updated = CloneSurveyPoint(point, point.Easting, point.Northing, point.GroundElevation, toCheck ? "CHECK" : "GROUND");
        _groundPoints = _groundPoints.Where(p => !ReferenceEquals(p, point)).ToArray();
        _checkPoints = _checkPoints.Where(p => !ReferenceEquals(p, point)).ToArray();
        if (toCheck) _checkPoints = _checkPoints.Append(updated).ToArray();
        else _groundPoints = _groundPoints.Append(updated).ToArray();
        _selectedSurveyPoint = updated;
        TxtViewerStatus.Text = toCheck ? "Точка назначена контрольной (Check)." : "Точка назначена опорной (Ground).";
        CloudCanvas.InvalidateVisual();
    }

    private static Hce600GroundControlPoint CloneSurveyPoint(Hce600GroundControlPoint p,
        double e, double n, double h, string classification) => new()
    {
        Id = p.Id, Easting = e, Northing = n, GroundElevation = h,
        HrmsMeters = p.HrmsMeters, VrmsMeters = p.VrmsMeters,
        QualityMetricsAvailable = p.QualityMetricsAvailable, Classification = classification,
        SourceFilePath = p.SourceFilePath, SourceRowNumber = p.SourceRowNumber,
        HeightIsGroundElevation = p.HeightIsGroundElevation,
        PoleHeightCorrectionApplied = p.PoleHeightCorrectionApplied,
        CoordinateReferenceStatus = p.CoordinateReferenceStatus
    };

    private bool TryHitSurveyPoint(Point screen, out Hce600GroundControlPoint? hit)
    {
        hit = null;
        if (_cloud == null || CloudCanvas.ActualWidth <= 0 || CloudCanvas.ActualHeight <= 0) return false;
        var anchors = _groundPoints.Concat(_checkPoints).ToArray();
        if (anchors.Length == 0) return false;
        GetSceneBounds(out double minX, out double maxX, out double minY, out double maxY, out double minZ, out double maxZ);
        double span = Math.Max(1e-9, Math.Max(maxX - minX, Math.Max(maxY - minY, maxZ - minZ)));
        double scale = Math.Min(CloudCanvas.ActualWidth, CloudCanvas.ActualHeight) * 0.82 / span * _zoom;
        double cx = _pivotSet ? _pivotE : (minX + maxX) * 0.5;
        double cy = _pivotSet ? _pivotN : (minY + maxY) * 0.5;
        double cz = _pivotSet ? _pivotH : (minZ + maxZ) * 0.5;
        double yaw = _yaw * Math.PI / 180.0, pitch = _pitch * Math.PI / 180.0;
        double cosYaw = Math.Cos(yaw), sinYaw = Math.Sin(yaw);
        double cosPitch = Math.Cos(pitch), sinPitch = Math.Sin(pitch);
        double best = 13 * 13;
        foreach (var point in anchors)
        {
            double dx = point.Easting - cx, dy = point.Northing - cy, dz = point.GroundElevation - cz;
            double rx = dx * cosYaw - dy * sinYaw, ry = dx * sinYaw + dy * cosYaw;
            double screenY = ry * cosPitch - dz * sinPitch;
            double sx = CloudCanvas.ActualWidth * 0.5 + _panX + rx * scale;
            double sy = CloudCanvas.ActualHeight * 0.5 + _panY - screenY * scale;
            double d2 = Math.Pow(sx - screen.X, 2) + Math.Pow(sy - screen.Y, 2);
            if (d2 < best) { best = d2; hit = point; }
        }
        return hit != null;
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        _pointPickMode = _rulerMode = _polylineMode = _picketMode = false;
        _rulerPoints.Clear();
        TxtViewerStatus.Text = "Инструмент завершён. Стандартная навигация 3D-сцены активна.";
        CloudCanvas.Focus();
        e.Handled = true;
    }
}
