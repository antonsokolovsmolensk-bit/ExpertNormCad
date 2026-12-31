
using ExpertNormCAD.Core;
using ExpertNormCAD.Shared;
using ExpertNormCAD.Engines;
using ExpertNormCAD.Parsers;
using Microsoft.Win32;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using System;
using System.Diagnostics;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace ExpertNormCAD
{
    public partial class MainWindow : Window
    {
        private readonly UnifiedProjectModel _project = new();
        // Путь активного файла нужен для немедленного сохранения калибровки спутника.
        private string? _currentProjectFilePath;
        private bool _isSavingProject;
        private CameralProcessingWindow? _cameralProcessingWindow;
        private FieldProcessingWindow? _fieldProcessingWindow;
        private NormativeDatabase _normDb;
        private FileSystemWatcher? _serverWatcher;

        private float _zoom = 1.0f;
        private float _panX = 0f;
        private float _panY = 0f;
        private Point _lastMousePos;
        private Point _mouseDownPos;
        private bool _isPanning;
        private bool _isRotating3D;
        private bool _isDraggingGizmo;
        private bool _isDraggingOrbitOverlay;
        private Point _lastOrbitOverlayPosition;
        private double _yaw3D = 35.0;
        private double _pitch3D = 55.0;
        private double _sceneCenterX;

        // Режим 3D-вида: All — всё вместе, Surface — только ЦМР и ортофото, Plan — только чертёж
        private string _view3DMode = "All";
        private double _sceneCenterY;
        private double _orbitPivotX;
        private double _orbitPivotY;
        private double _orbitPivotZ;
        private bool _suppressProjectComboChange;
        private bool _hasCustomPivot;
        private bool _isMapFullScreen;
        private double _leftPanelExpandedWidth = 265;
        private double _rightPanelExpandedWidth = 320;
        private bool _sourcesPanelCollapsed;
        private bool _auditPanelCollapsed;
        private string WorkspaceLayoutPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ExpertNormCAD", "workspace-layout.json");

        private CadPolylineEntity? _selectedEntity;
        private (double X, double Y)? _highlightedTargetPoint;
        private string _activeHolderFilter = "Все";
        private int _auditPageIndex = 0;
        private const int AuditPageSize = 150;

        private enum CanvasToolMode { None, DrawPolyline, EditNodes, SetBoundaryPolygon, TrimEntity, BoxSelect, LassoSelect }
        private CanvasToolMode _toolMode = CanvasToolMode.None;
        private bool _isStage3ManualDrawMode;
        private SatelliteVectorizationWizardWindow? _satelliteVectorizationWizard;
        private readonly List<(double X, double Y)> _draftPoints = new();
        private (double X, double Y) _currentMouseWorld;
        private int _draggedVertexIndex = -1;
        private (double X, double Y, string SnapType)? _activeSnapPoint;

        // Выбор объектов: рамка (слева-направо — внутри, справа-налево — пересекающие) и лассо
        private readonly List<CadPolylineEntity> _selectionSet = new();
        private bool _isBoxSelecting;
        private (double X, double Y) _boxStartScreen;
        private (double X, double Y) _boxCurrentScreen;
        private (double X, double Y) _boxStartWorld;
        private (double X, double Y) _boxCurrentWorld;
        private bool _isLassoSelecting;
        private readonly List<(double X, double Y)> _lassoWorld = new();

        private string _palette3D = "Maket";
        private byte _buildingAlpha3D = 245;
        private int _calibrateStep;
        private (double X, double Y) _calibPoint1;
        private double _baseElevationZ;
        private const double TerrainCellSize = 20.0;
        private readonly Dictionary<(int GX, int GY), double> _terrainGrid = new();
        private readonly Dictionary<(int GX, int GY), SKColor> _terrainTextureCache = new();
        private SatelliteProvider _cachedTextureProvider;
        private SKBitmap? _cached3DTerrainTexture;
        private string _cached3DTerrainTextureKey = string.Empty;

       
                private async Task CheckForGitHubUpdatesOnStartupAsync()
        {
            try
            {
                // Проверка не прерывает работу и не предлагает скачивание.
                await Task.Delay(1800);
                var check = await AppUpdaterEngine.CheckForGitHubUpdatesAsync();
                if (check.HasUpdate && check.Manifest != null)
                {
                    ShowUpdateSettingsIndicator("Доступна новая версия ExpertNormCAD");
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Проверка обновлений: {ex.Message}");
            }
            finally
            {
                await CheckForControlBuildNotificationOnStartupAsync();
            }
        }

        private async Task CheckForControlBuildNotificationOnStartupAsync()
        {
            try
            {
                await Task.Delay(2600);
                var result = await AppUpdaterEngine.GetLatestControlBuildAsync();
                var build = result.Build;
                if (build == null || build.BuildNumber <= AppUpdaterEngine.GetCurrentBuildNumber()) return;

                ShowUpdateSettingsIndicator($"Доступна контрольная сборка {build.BuildNumber}");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Проверка контрольных сборок: {ex.Message}");
            }
        }

        private System.Windows.Threading.DispatcherTimer? _updateSettingsIndicatorTimer;
        private bool _updateSettingsIndicatorActive;

        private void ShowUpdateSettingsIndicator(string tooltip)
        {
            if (BtnAppSettings == null) return;
            if (!_updateSettingsIndicatorActive) UiSound.PlayNotice();
            _updateSettingsIndicatorActive = true;
            _updateSettingsIndicatorTimer?.Stop();
            BtnAppSettings.Content = "🔴 Настройка";
            BtnAppSettings.Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(127, 29, 29));
            BtnAppSettings.Foreground = System.Windows.Media.Brushes.White;
            BtnAppSettings.ToolTip = tooltip + ". Индикатор исчезнет автоматически примерно через две минуты.";
            var timer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMinutes(2)
            };
            _updateSettingsIndicatorTimer = timer;
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                if (BtnAppSettings == null) return;
                BtnAppSettings.Content = "⚙️";
                BtnAppSettings.Background = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(37, 43, 54));
                BtnAppSettings.Foreground = System.Windows.Media.Brushes.White;
                BtnAppSettings.ToolTip = "Настройки";
                _updateSettingsIndicatorTimer = null;
                _updateSettingsIndicatorActive = false;
            };
            timer.Start();
        }

        private static string GetBuildVersionDisplay()
        {
            var assembly = System.Reflection.Assembly.GetExecutingAssembly();
            var attribute = (System.Reflection.AssemblyInformationalVersionAttribute?)
                Attribute.GetCustomAttribute(assembly, typeof(System.Reflection.AssemblyInformationalVersionAttribute));
            string version = attribute?.InformationalVersion ?? assembly.GetName().Version?.ToString(3) ?? "unknown";
            int featureMarker = version.IndexOf("+feature.", StringComparison.OrdinalIgnoreCase);
            if (featureMarker >= 0)
                return $"v{version.Substring(0, featureMarker)} · контрольная сборка №{version.Substring(featureMarker + 9)}";
            int buildMarker = version.IndexOf("+build.", StringComparison.OrdinalIgnoreCase);
            if (buildMarker >= 0)
                return $"v{version.Substring(0, buildMarker)} · сборка №{version.Substring(buildMarker + 7)}";
            return $"v{version}";
        }


        private void OnShared3DOrientationChanged(double yaw, double pitch)
        {
            _yaw3D = yaw;
            _pitch3D = Math.Clamp(pitch, -88.0, 88.0);
            CadCanvas?.InvalidateVisual();
            OrbitGizmoOverlay?.InvalidateVisual();
        }

        private void SetMainWindowTitle(string? context = null)
        {
            string version = GetBuildVersionDisplay();
            Title = string.IsNullOrWhiteSpace(context)
                ? $"ExpertNormCAD {version}"
                : $"ExpertNormCAD {version} — {context}";
        }

        public MainWindow()
        {
            InitializeComponent();
            LoadWorkspaceLayout();
            PlyPointCloudViewerWindow.SharedOrientationChanged += OnShared3DOrientationChanged;
            Closed += (_, _) => PlyPointCloudViewerWindow.SharedOrientationChanged -= OnShared3DOrientationChanged;
            Closing += OnMainWindowClosing;
            Closing += (_, _) => SaveWorkspaceLayout();
            SetMainWindowTitle();
            this.MaxHeight = SystemParameters.MaximizedPrimaryScreenHeight;
            this.MaxWidth = SystemParameters.MaximizedPrimaryScreenWidth;
            this.WindowState = WindowState.Maximized;
            SessionBlackBoxLogger.Initialize();
            _normDb = NormativeDatabaseManager.LoadOrCreateDefault();
            RefreshDatabaseGrids();
            UpdateLicenseBadge();
            RefreshRecentProjectsCombo();
            ApplyAppearance(); // фоновая картинка/тема должны применяться и после перезапуска

            // Фоновый watcher отключён: новые файлы не индексируются без явного согласия пользователя.
            SessionBlackBoxLogger.Log("Фоновый поиск",
                "Автоматический watcher дисков отключён; поиск новых/изменённых материалов запускается только после подтверждения пользователя или вручную.");

            // Открытие объекта использует сохранённый индекс; новые поисковые проходы требуют подтверждения.
            Loaded += (_, _) =>
            {
                if (_project.SourceFiles.Count == 0 && _project.CadEntities.Count == 0)
                {
                    UiSpotlightHighlighter.Highlight(BtnOpenFolder, "Шаг 1: Нажмите «+ Папка» для загрузки комплекта документов", TxtNextStep);
                    Dispatcher.BeginInvoke(new Action(OpenWorkflowNavigator), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                }

                // Автоматически проверяем официальный GitHub Release при запуске.
                // Пользователь больше не должен вручную выбирать папку обновлений.
                _ = CheckForGitHubUpdatesOnStartupAsync();
            };
        }

        

        private void OnMainWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_fieldProcessingWindow?.IsHce600ReconstructionRunning == true)
            {
                var hceChoice = MessageBox.Show(this,
                    "В окне HCE600 выполняется пересчёт проблемных блоков.\n\n" +
                    "ДА — запросить безопасную остановку после текущего блока и оставить ExpertNormCAD открытым.\n" +
                    "НЕТ — вернуться к работе без остановки.",
                    "ExpertNormCAD — активный пересчёт HCE600",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (hceChoice == MessageBoxResult.Yes)
                    _fieldProcessingWindow.RequestSafeStopAfterCurrentBlock();
                e.Cancel = true;
                return;
            }

            if (_fieldProcessingWindow?.IsHce600ReplanRunning == true)
            {
                e.Cancel = true;
                MessageBox.Show(this,
                    "В окне HCE600 ещё выполняется пересборка pooled-сетки. Дождитесь завершения операции перед выходом из программы.",
                    "ExpertNormCAD — активная пересборка HCE600",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (!GroundColmapProcessSupervisor.IsBusy) return;

            int jobs = GroundColmapProcessSupervisor.ActiveOperationCount;
            int processes = GroundColmapProcessSupervisor.ActiveProcessCount;

            if (processes == 0)
            {
                var preparationChoice = MessageBox.Show(
                    $"Идёт задание фотограмметрии (активных заданий: {jobs}), но прямо сейчас внешний процесс COLMAP/OpenMVS не запущен.\n\n" +
                    "На этом этапе оставить вычисление в фоне нельзя: после закрытия ExpertNormCAD оно не сможет продолжиться.\n\n" +
                    "ДА — остановить задание и закрыть программу.\nНЕТ — вернуться в программу.",
                    "ExpertNormCAD — подготовка фотограмметрии",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (preparationChoice != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }

                SessionBlackBoxLogger.Log("GoPro",
                    $"Пользователь закрыл ExpertNormCAD во время подготовки фотограмметрии. Заданий: {jobs}; активных внешних процессов нет — запуск следующих стадий запрещён.");
                GroundOrthophotoEngine.StopForApplicationExit();
                return;
            }

            string details = $"Активных заданий фотограмметрии: {jobs}.\nЗапущенных процессов COLMAP/OpenMVS: {processes}.";
            var choice = MessageBox.Show(
                "Сейчас выполняется обработка COLMAP / OpenMVS.\n\n" + details +
                "\n\nДА — оставить уже запущенные внешние процессы работать в фоне после закрытия ExpertNormCAD. " +
                "Важно: последующие этапы, которые должна запускать сама ExpertNormCAD, после её закрытия не продолжатся.\n\n" +
                "НЕТ — остановить все запущенные этим заданием процессы и закрыть программу.\n\n" +
                "ОТМЕНА — вернуться в программу, ничего не закрывать.",
                "ExpertNormCAD — активная фоновая обработка",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Warning);

            if (choice == MessageBoxResult.Cancel)
            {
                e.Cancel = true;
                return;
            }

            if (choice == MessageBoxResult.Yes)
            {
                GroundColmapProcessSupervisor.DetachAll();
                SessionBlackBoxLogger.Log("GoPro",
                    $"Пользователь закрыл ExpertNormCAD и явно оставил текущие внешние процессы в фоне. Заданий: {jobs}; процессов: {processes}. Последующие стадии приложения не продолжатся.");
                return;
            }

            SessionBlackBoxLogger.Log("GoPro",
                $"Пользователь закрыл ExpertNormCAD и запросил остановку обработки. Заданий: {jobs}; процессов: {processes}.");
            GroundOrthophotoEngine.StopForApplicationExit();
        }

        private (double ScaleX, double ScaleY) GetDpiScale()
        {
            var src = PresentationSource.FromVisual(this);
            if (src?.CompositionTarget != null)
            {
                var m = src.CompositionTarget.TransformToDevice;
                return (m.M11, m.M22);
            }
            return (1.0, 1.0);
        }

        private Point GetCanvasPixelPos(MouseEventArgs e)
        {
            var p = e.GetPosition(CadCanvas);
            var (sx, sy) = GetDpiScale();
            return new Point(p.X * sx, p.Y * sy);
        }

        private void BtnShowMap_Click(object sender, RoutedEventArgs e)
        {
            if (MainTabs != null) MainTabs.SelectedIndex = 0;
        }

        private void BtnProjectView_Click(object sender, RoutedEventArgs e)
        {
            foreach (var ls in _project.LayerStates)
                ls.IsVisible = ls.WorkStatus == EngineeringWorkStatus.Projected;
            if (ChkShowTextLabels != null) ChkShowTextLabels.IsChecked = false;
            FilterLayersList();

            var proj = _project.CadEntities
                .Where(en => en.LayerName != null &&
                             (en.LayerName.StartsWith("ПР_") || en.LayerName.StartsWith("ЦММ_")))
                .SelectMany(en => en.Points).ToList();
            if (proj.Count > 0)
                FitBoundsToScreen(proj.Min(p => p.X), proj.Min(p => p.Y), proj.Max(p => p.X), proj.Max(p => p.Y));

            CadCanvas.InvalidateVisual();
            RoadProfileCanvas?.InvalidateVisual();
            RoadsDesignCanvas?.InvalidateVisual();
            TxtStatus.Text = "Проектный вид: показаны только проектируемые слои.";
            SetNextStep("проектный вид включён; вернуть съёмку — «Слои» → «Существующие».");
        }

        private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (AuditSidePanel == null) return;
            bool onRoads = ReferenceEquals(MainTabs.SelectedItem, TabRoadsBridges);
            AuditSidePanel.Visibility = onRoads ? Visibility.Collapsed : Visibility.Visible;
            if (RightPanelCol != null)
                RightPanelCol.Width = onRoads ? new GridLength(0) : new GridLength(320);
            if (onRoads) RoadsDesignCanvas?.InvalidateVisual();

            // Синхронизируем верхний выбор направления с реально открытой вкладкой.
            // Иначе после выхода из отдельного окна «Камеральная обработка» в Audit
            // в комбобоксе продолжала подсвечиваться шестая позиция.
            string? activeTag =
                ReferenceEquals(MainTabs.SelectedItem, TabMapMain) ? "Audit" :
                ReferenceEquals(MainTabs.SelectedItem, TabRoadsBridges) ? "Roads" :
                ReferenceEquals(MainTabs.SelectedItem, TabStructures) ? "Concrete" :
                ReferenceEquals(MainTabs.SelectedItem, TabTenderPir) ? "Pir" : null;
            if (activeTag != null && CmbWorkModule != null)
            {
                var activeItem = CmbWorkModule.Items.OfType<ComboBoxItem>()
                    .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), activeTag, StringComparison.Ordinal));
                if (activeItem != null && !ReferenceEquals(CmbWorkModule.SelectedItem, activeItem))
                    CmbWorkModule.SelectedItem = activeItem;
            }
        }

        private void UpdateLicenseBadge()
        {
            if (TxtLicenseStatus == null) return;

            if (LicenseManager.IsActivated)
                TxtLicenseStatus.Text = "Лицензия: активна";
            else if (!LicenseManager.IsLicenseSystemProvisioned)
                TxtLicenseStatus.Text = "Лицензия: не настроена";
            else if (string.IsNullOrWhiteSpace(LicenseManager.SavedKey))
                TxtLicenseStatus.Text = "Лицензия: требуется активация";
            else
                TxtLicenseStatus.Text = "Лицензия: недействительна / истекла";
        }

        private void BtnLicenseMenu_Click(object sender, RoutedEventArgs e)
        {
            var menu = new ContextMenu
            {
                PlacementTarget = BtnLicenseMenu,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
                HasDropShadow = true
            };

            string status = LicenseManager.IsActivated
                ? "Статус: лицензия активирована"
                : !LicenseManager.IsLicenseSystemProvisioned
                    ? "Статус: нет открытого ключа проверки в этой сборке"
                    : string.IsNullOrWhiteSpace(LicenseManager.SavedKey)
                        ? "Статус: требуется активация"
                        : "Статус: ключ недействителен или истёк";

            menu.Items.Add(new MenuItem { Header = "Лицензия ExpertNormCAD", IsEnabled = false, FontWeight = FontWeights.Bold });
            menu.Items.Add(new MenuItem { Header = status, IsEnabled = false });
            menu.Items.Add(new Separator());

            var copyHwid = new MenuItem { Header = "Копировать код оборудования (HWID)" };
            copyHwid.Click += (_, _) =>
            {
                Clipboard.SetText(LicenseManager.GetHardwareId());
                TxtStatus.Text = "Код оборудования скопирован.";
            };
            menu.Items.Add(copyHwid);

            var activate = new MenuItem
            {
                Header = LicenseManager.IsActivated ? "Просмотреть / заменить лицензионный ключ" : "Ввести лицензионный ключ"
            };
            activate.Click += (_, _) =>
            {
                if (!LicenseManager.IsLicenseSystemProvisioned)
                {
                    MessageBox.Show(
                        "Эта сборка пока не содержит открытый ключ проверки лицензий. Выданный ключ нельзя проверить до включения соответствующего публичного PEM в сборку. Это не означает, что программа намеренно работает в демо-режиме.",
                        "Лицензирование не настроено",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                LicenseManager.ShowActivationDialog(this);
                UpdateLicenseBadge();
            };
            menu.Items.Add(activate);

            var admin = new MenuItem { Header = "Настройки и выпуск лицензий…" };
            admin.Click += (_, _) => BtnAppSettings_Click(this, new RoutedEventArgs());
            menu.Items.Add(admin);

            menu.IsOpen = true;
        }

        /// <summary>Подсказка в нижней синей строке: что делать дальше.</summary>
        private void SetNextStep(string hint)
        {
            if (TxtNextStep == null) return;
            TxtNextStep.Text = "Следующий шаг: " + hint;
        }

        /// <summary>Журнал мастера трассы/моста — чтобы разбирать сбои по факту, а не по памяти.</summary>
        private static void DesignLog(string message)
        {
            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "design_log.txt");
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
                SessionBlackBoxLogger.Log("Модуль", message);
            }
            catch
            {
                // журнал не должен ломать проектирование
            }
        }

        private void RefreshDatabaseGrids()
        {
            if (GridNormatives != null)
            {
                GridNormatives.ItemsSource = null;
                GridNormatives.ItemsSource = _normDb.Rules;
            }
        }

        private void SyncProjectSettings()
        {
            // Сдвиг спутника принадлежит проекту, а не общему профилю компьютера.
            _project.SatelliteCalibrationShiftE = GeoAndRasterEngine.MskParams.UserShiftE;
            _project.SatelliteCalibrationShiftN = GeoAndRasterEngine.MskParams.UserShiftN;
            _project.Region = CmbRegionPreset?.Text?.Trim() ?? TxtRegion.Text.Trim();
            if (double.TryParse(TxtFrostDepth.Text.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double fd))
                _project.FrostDepthMeters = fd;
            if (double.TryParse(TxtRainQ20.Text.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double q20))
                _project.RainIntensityQ20 = q20;
            if (TxtSeismic != null && double.TryParse(TxtSeismic.Text.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double seis))
                _project.SeismicIntensityPoints = seis;
        }

        /// <summary>Сохраняет привязку спутника в активный файл проекта сразу после изменения.</summary>
        private bool PersistActiveProjectAfterSatelliteCalibration()
        {
            SyncProjectSettings();
            if (string.IsNullOrWhiteSpace(_currentProjectFilePath))
            {
                TxtStatus.Text = "Привязка применена в текущем сеансе, но проект ещё не сохранён в файл. Сохраните проект (.encproj), чтобы привязка пережила перезапуск.";
                return false;
            }

            try
            {
                AppSettingsManager.SaveProjectToFile(_currentProjectFilePath, _project);
                TxtStatus.Text = $"Привязка спутника автоматически сохранена в проект: ΔE={_project.SatelliteCalibrationShiftE:F2} м, ΔN={_project.SatelliteCalibrationShiftN:F2} м.";
                return true;
            }
            catch (Exception ex)
            {
                TxtStatus.Text = "Не удалось сохранить привязку спутника в файл проекта: " + ex.Message;
                return false;
            }
        }

        private void LoadWorkspaceLayout()
        {
            try
            {
                WorkspaceLayoutState? state = File.Exists(WorkspaceLayoutPath)
                    ? JsonSerializer.Deserialize<WorkspaceLayoutState>(File.ReadAllText(WorkspaceLayoutPath))
                    : null;
                if (state != null)
                {
                    if (double.IsFinite(state.LeftPanelWidth) && state.LeftPanelWidth >= 180 && state.LeftPanelWidth <= 700)
                        _leftPanelExpandedWidth = state.LeftPanelWidth;
                    if (double.IsFinite(state.RightPanelWidth) && state.RightPanelWidth >= 220 && state.RightPanelWidth <= 700)
                        _rightPanelExpandedWidth = state.RightPanelWidth;
                    _sourcesPanelCollapsed = state.SourcesCollapsed;
                    _auditPanelCollapsed = state.AuditCollapsed;
                    if (state.PinnedTools != null)
                        _pinnedToolIds = state.PinnedTools.Where(IsKnownTool).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Workspace layout load: " + ex.Message);
            }
            ApplyWorkspacePanelState();
            RefreshPinnedTools();
        }

        private List<string> _pinnedToolIds = new() { "Polyline", "Corridor", "NodeEdit", "BoxSelect", "Undo", "Redo" };

        private void SaveWorkspaceLayout()
        {
            try
            {
                if (LeftPanelCol.ActualWidth >= 180) _leftPanelExpandedWidth = LeftPanelCol.ActualWidth;
                if (RightPanelCol.ActualWidth >= 220) _rightPanelExpandedWidth = RightPanelCol.ActualWidth;
                string? directory = Path.GetDirectoryName(WorkspaceLayoutPath);
                if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
                var state = new WorkspaceLayoutState
                {
                    LeftPanelWidth = _leftPanelExpandedWidth,
                    RightPanelWidth = _rightPanelExpandedWidth,
                    SourcesCollapsed = _sourcesPanelCollapsed,
                    AuditCollapsed = _auditPanelCollapsed,
                    PinnedTools = _pinnedToolIds.ToList()
                };
                File.WriteAllText(WorkspaceLayoutPath, JsonSerializer.Serialize(state));
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("Workspace layout save: " + ex.Message);
            }
        }

        private void ApplyWorkspacePanelState()
        {
            LeftPanelCol.Width = _sourcesPanelCollapsed ? new GridLength(0) : new GridLength(_leftPanelExpandedWidth);
            LeftPanelSplitterCol.Width = _sourcesPanelCollapsed ? new GridLength(0) : new GridLength(5);
            LeftPanelSplitter.Visibility = _sourcesPanelCollapsed ? Visibility.Collapsed : Visibility.Visible;
            RightPanelCol.Width = _auditPanelCollapsed ? new GridLength(0) : new GridLength(_rightPanelExpandedWidth);
            RightPanelSplitterCol.Width = _auditPanelCollapsed ? new GridLength(0) : new GridLength(5);
            RightPanelSplitter.Visibility = _auditPanelCollapsed ? Visibility.Collapsed : Visibility.Visible;
            if (BtnToggleSourcesPanel != null)
                BtnToggleSourcesPanel.Content = _sourcesPanelCollapsed ? "▣ Источники +" : "▣ Источники";
            if (BtnToggleAuditPanel != null)
                BtnToggleAuditPanel.Content = _auditPanelCollapsed ? "☷ Рекомендации +" : "☷ Рекомендации";
        }

        private void BtnToggleSourcesPanel_Click(object sender, RoutedEventArgs e)
        {
            _sourcesPanelCollapsed = !_sourcesPanelCollapsed;
            ApplyWorkspacePanelState();
            SaveWorkspaceLayout();
        }

        private void BtnToggleAuditPanel_Click(object sender, RoutedEventArgs e)
        {
            _auditPanelCollapsed = !_auditPanelCollapsed;
            ApplyWorkspacePanelState();
            SaveWorkspaceLayout();
        }

        private void WorkspaceSplitter_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
        {
            SaveWorkspaceLayout();
        }

        private static bool IsKnownTool(string id) => id is "Polyline" or "Corridor" or "Labels" or "Boundary" or
            "BoxSelect" or "LassoSelect" or "NodeEdit" or "SnapExtend" or "Trim" or "MoveMediaPoint" or
            "MoveMediaBatch" or "Delete" or "Undo" or "Redo";

        private static string GetToolCaption(string id) => id switch
        {
            "Polyline" => "✏ Полилиния",
            "Corridor" => "🛣 Коридор",
            "Labels" => "Надписи",
            "Boundary" => "✂ Граница",
            "BoxSelect" => "⬚ Рамка",
            "LassoSelect" => "🖊 Лассо",
            "NodeEdit" => "🧲 Узлы",
            "SnapExtend" => "Дотянуть",
            "Trim" => "Обрезать",
            "MoveMediaPoint" => "Двигать точку",
            "MoveMediaBatch" => "Весь трек",
            "Delete" => "Удалить",
            "Undo" => "↶",
            "Redo" => "↷",
            _ => id
        };

        private void RefreshPinnedTools()
        {
            if (PinnedToolsPanel == null) return;
            PinnedToolsPanel.Children.Clear();
            for (int index = 0; index < _pinnedToolIds.Count; index++)
            {
                string id = _pinnedToolIds[index];
                if (!IsKnownTool(id)) continue;
                var group = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 5, 0) };
                var run = new Button
                {
                    Content = GetToolCaption(id), Tag = id, Padding = new Thickness(6, 3, 6, 3),
                    FontSize = 11, Margin = new Thickness(0, 0, 1, 0),
                    Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(37, 43, 54)),
                    Foreground = System.Windows.Media.Brushes.White,
                    ToolTip = "Запустить инструмент " + GetToolCaption(id)
                };
                run.Click += PinnedTool_Click;
                var up = new Button
                {
                    Content = "↑", Tag = id, Padding = new Thickness(3, 2, 3, 2), FontSize = 9,
                    IsEnabled = index > 0, ToolTip = "Переместить левее"
                };
                up.Click += MovePinnedToolUp_Click;
                var down = new Button
                {
                    Content = "↓", Tag = id, Padding = new Thickness(3, 2, 3, 2), FontSize = 9,
                    IsEnabled = index < _pinnedToolIds.Count - 1, ToolTip = "Переместить правее"
                };
                down.Click += MovePinnedToolDown_Click;
                var remove = new Button
                {
                    Content = "×", Tag = id, Padding = new Thickness(4, 3, 4, 3),
                    FontSize = 10, Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(55, 35, 40)),
                    Foreground = System.Windows.Media.Brushes.Salmon, ToolTip = "Убрать с панели; инструмент останется в меню"
                };
                remove.Click += RemovePinnedTool_Click;
                group.Children.Add(run);
                group.Children.Add(up);
                group.Children.Add(down);
                group.Children.Add(remove);
                PinnedToolsPanel.Children.Add(group);
            }
        }

        private void PinTool_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem item || item.Tag is not string id || !IsKnownTool(id)) return;
            if (!_pinnedToolIds.Contains(id, StringComparer.OrdinalIgnoreCase))
                _pinnedToolIds.Add(id);
            RefreshPinnedTools();
            SaveWorkspaceLayout();
        }

        private void MovePinnedToolUp_Click(object sender, RoutedEventArgs e) => MovePinnedTool(sender, -1);
        private void MovePinnedToolDown_Click(object sender, RoutedEventArgs e) => MovePinnedTool(sender, 1);

        private void MovePinnedTool(object sender, int offset)
        {
            if (sender is not Button button || button.Tag is not string id) return;
            int index = _pinnedToolIds.FindIndex(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
            int target = index + offset;
            if (index < 0 || target < 0 || target >= _pinnedToolIds.Count) return;
            // Reordering changes only the user's workspace preference; the command remains available in the Tools menu.
            (_pinnedToolIds[index], _pinnedToolIds[target]) = (_pinnedToolIds[target], _pinnedToolIds[index]);
            RefreshPinnedTools();
            SaveWorkspaceLayout();
        }

        private void RemovePinnedTool_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is string id)
            {
                _pinnedToolIds.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
                RefreshPinnedTools();
                SaveWorkspaceLayout();
            }
        }

        private void PinnedTool_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button button && button.Tag is string id)
                ExecuteWorkspaceTool(id);
        }

        private void ToolMenu_Click(object sender, RoutedEventArgs e)
        {
            if (sender is MenuItem item && item.Tag is string id)
                ExecuteWorkspaceTool(id);
        }

        private void ExecuteWorkspaceTool(string id)
        {
            var args = new RoutedEventArgs();
            switch (id)
            {
                case "Polyline": BtnDrawPolyline_Click(this, args); break;
                case "Corridor": BtnCorridorFromBoundary_Click(this, args); break;
                case "Labels": ChkShowTextLabels.IsChecked = !(ChkShowTextLabels.IsChecked ?? false); break;
                case "Boundary": BtnSetBoundary_Click(this, args); break;
                case "BoxSelect": BtnBoxSelect_Click(this, args); break;
                case "LassoSelect": BtnLassoSelect_Click(this, args); break;
                case "NodeEdit": BtnToggleNodeEdit_Click(this, args); break;
                case "SnapExtend": BtnSnapExtendEndpoint_Click(this, args); break;
                case "Trim": BtnTrimEntity_Click(this, args); break;
                case "MoveMediaPoint": BtnMoveMediaPoint_Click(this, args); break;
                case "MoveMediaBatch": BtnMoveMediaBatch_Click(this, args); break;
                case "Delete": BtnDeleteSelected_Click(this, args); break;
                case "Undo": BtnUndo_Click(this, args); break;
                case "Redo": BtnRedo_Click(this, args); break;
            }
        }

        private sealed class WorkspaceLayoutState
        {
            public double LeftPanelWidth { get; set; } = 265;
            public double RightPanelWidth { get; set; } = 320;
            public bool SourcesCollapsed { get; set; }
            public bool AuditCollapsed { get; set; }
            public List<string>? PinnedTools { get; set; }
        }

        private void BtnToggleRegionClimate_Click(object sender, RoutedEventArgs e)
        {
            bool show = RegionClimatePanel.Visibility != Visibility.Visible;
            RegionClimatePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            BtnToggleRegionClimate.Content = show ? "Регион / климат ▾" : "Регион / климат ▸";
        }

        private void CmbRegionPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbRegionPreset?.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                var parts = tag.Split('|');
                if (parts.Length >= 5 && TxtFrostDepth != null && TxtRainQ20 != null && TxtSeismic != null)
                {
                    TxtFrostDepth.Text = parts.ElementAt(0);
                    TxtRainQ20.Text = parts.ElementAt(1);
                    TxtSeismic.Text = parts.ElementAt(2);
                    if (double.TryParse(parts.ElementAt(3), NumberStyles.Any, CultureInfo.InvariantCulture, out double snow))
                        _project.SnowLoadKPa = snow;
                    if (double.TryParse(parts.ElementAt(4), NumberStyles.Any, CultureInfo.InvariantCulture, out double wind))
                        _project.WindPressureKPa = wind;
                    SyncProjectSettings();
                    TxtStatus.Text = $"Регион обновлён: {_project.Region} (промерзание {_project.FrostDepthMeters} м, q20={_project.RainIntensityQ20}, сейсмика {_project.SeismicIntensityPoints} б.).";
                }
            }
        }


      
        private string _placeDocumentsCacheKey = string.Empty;
        private List<LoadedSourceFile> _placeDocumentsCache = new();

        private sealed class MediaFolderFilterItem
        {
            public string FolderPath { get; set; } = string.Empty;
            public string DisplayTitle { get; set; } = string.Empty;
            public bool IsEnabled { get; set; } = true;
        }

        private void RefreshMediaFoldersSidebar()
        {
            if (LstMediaFolders == null || MediaSessionsPanel == null) return;

            var groups = FieldMediaEngine.LoadedMedia
                .Where(m => m.HasCoordinates && !string.IsNullOrWhiteSpace(m.FilePath))
                .GroupBy(m => Path.GetDirectoryName(m.FilePath) ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Key.Contains("GoPro_360_Export", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(g => g.Count())
                .Select(g => new MediaFolderFilterItem
                {
                    FolderPath = g.Key,
                    DisplayTitle = $"{Path.GetFileName(g.Key)} ({g.Count()} шт.)",
                    IsEnabled = !FieldMediaEngine.ExcludedMediaFolders.Contains(g.Key)
                })
                .ToList();

            LstMediaFolders.ItemsSource = groups;
            MediaSessionsPanel.Visibility = groups.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void MediaFolderCheck_Changed(object sender, RoutedEventArgs e)
        {
            if (LstMediaFolders?.ItemsSource is not IEnumerable<MediaFolderFilterItem> items) return;

            FieldMediaEngine.ExcludedMediaFolders.Clear();
            foreach (var it in items)
            {
                if (!it.IsEnabled && !string.IsNullOrWhiteSpace(it.FolderPath))
                    FieldMediaEngine.ExcludedMediaFolders.Add(it.FolderPath);
            }

            CadCanvas?.InvalidateVisual();
            TxtStatus.Text = $"Фильтр съёмок обновлён: активных папок {items.Count(x => x.IsEnabled)} из {items.Count()}.";
        }

        private void BtnHideRawMediaFolders_Click(object sender, RoutedEventArgs e)
        {
            if (LstMediaFolders?.ItemsSource is not IEnumerable<MediaFolderFilterItem> items) return;

            var list = items.ToList();
            bool hasExported = list.Any(x => x.FolderPath.Contains("GoPro_360_Export", StringComparison.OrdinalIgnoreCase));
            if (!hasExported)
            {
                TxtStatus.Text = "Папка GoPro_360_Export не найдена — нечего скрывать.";
                return;
            }

            foreach (var it in list)
            {
                bool isExport = it.FolderPath.Contains("GoPro_360_Export", StringComparison.OrdinalIgnoreCase);
                it.IsEnabled = isExport;
            }

            LstMediaFolders.Items.Refresh();
            MediaFolderCheck_Changed(sender, e);
        }

        private void RefreshPlaceDocumentsList(bool force = false)
        {
            if (LstPlaceDocuments == null || PlaceDocumentsPanel == null) return;

            string sessionSpatialKey = string.Join(";", FieldMediaEngine.DatabaseSessions
                .Select(s => $"{s.SessionId}:{s.CenterE:F1}:{s.CenterN:F1}"));
            string cacheKey = string.Join("|",
                _project.ProjectName,
                _project.SourceFiles.Count,
                FieldMediaEngine.DatabaseSessions.Count,
                FieldMediaEngine.DatabaseSessions.Sum(s => s.FlightDataFiles?.Count ?? 0),
                sessionSpatialKey,
                FieldMediaEngine.LoadedMedia.Count,
                FieldMediaEngine.LoadedUnlocatedMedia.Count,
                FieldMediaEngine.LoadedWellVideos.Count);
            if (!force && string.Equals(cacheKey, _placeDocumentsCacheKey, StringComparison.Ordinal))
                return;

            _placeDocumentsCacheKey = cacheKey;
            try
            {
                _placeDocumentsCache = FieldMediaEngine.GetIndexedProjectDocumentFiles(_project)
                    .Select(path =>
                    {
                        string ext = Path.GetExtension(path).ToLowerInvariant();
                        string name = Path.GetFileName(path);
                        bool gnss = ext is ".ubx" or ".jps" or ".tps" or ".obs" or ".nav" or ".pos" or ".dat";
                        bool flightLog = name.Contains("DJIFlightRecord", StringComparison.OrdinalIgnoreCase) ||
                                         name.Contains("flight", StringComparison.OrdinalIgnoreCase) ||
                                         name.Contains("полет", StringComparison.OrdinalIgnoreCase) ||
                                         name.Contains("полёт", StringComparison.OrdinalIgnoreCase) ||
                                         name.Contains("geoscan", StringComparison.OrdinalIgnoreCase) ||
                                         name.Contains("геоскан", StringComparison.OrdinalIgnoreCase);
                        return new LoadedSourceFile
                        {
                            FilePath = path,
                            FileName = name,
                            FormatType = ext.TrimStart('.').ToUpperInvariant(),
                            DetectedDiscipline = gnss ? "Полётные данные GNSS" :
                                                 flightLog ? "Журнал полёта" : "Документ по объекту",
                            Summary = gnss
                                ? "Исходный GNSS/RINEX-файл полётной сессии; оригинал не изменяется"
                                : flightLog
                                    ? "Журнал/трек полётной сессии; оригинал не изменяется"
                                    : "Найден в источниках проекта или связанной полевой сессии",
                            IsIncluded = true
                        };
                    })
                    .ToList();

                LstPlaceDocuments.ItemsSource = null;
                LstPlaceDocuments.ItemsSource = _placeDocumentsCache;
                PlaceDocumentsPanel.Visibility = _placeDocumentsCache.Count > 0
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                PlaceDocumentsPanel.Visibility = Visibility.Collapsed;
                DesignLog($"Документы по объекту: {ex.Message}");
            }
        }

        private void LstPlaceDocuments_DoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (LstPlaceDocuments?.SelectedItem is not LoadedSourceFile document ||
                string.IsNullOrWhiteSpace(document.FilePath) || !File.Exists(document.FilePath))
                return;

            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = document.FilePath,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Не удалось открыть документ:\n{document.FilePath}\n\n{ex.Message}",
                    "Документы по этому месту", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void RefreshAllViews()
        {
            foreach (var l in _project.LayerStates)
            {
                if (l.WorkStatus == EngineeringWorkStatus.Existing)
                    l.WorkStatus = CadLayerState.DetectStatusFromLayerName(l.LayerName);
            }

            // Галочка источника = есть видимые объекты/подписи этого файла
            foreach (var src in _project.SourceFiles)
            {
                bool hasEntities = _project.CadEntities.Any(e =>
                                       e.SourceFileName.Equals(src.FileName, StringComparison.OrdinalIgnoreCase)) ||
                                   _project.TextLabels.Any(l =>
                                       l.SourceFile.Equals(src.FileName, StringComparison.OrdinalIgnoreCase));

                if (hasEntities)
                {
                    src.IsIncluded = _project.CadEntities.Any(e =>
                                          e.SourceFileName.Equals(src.FileName, StringComparison.OrdinalIgnoreCase) && e.IsVisible) ||
                                      _project.TextLabels.Any(l =>
                                          l.SourceFile.Equals(src.FileName, StringComparison.OrdinalIgnoreCase) && l.IsVisible);
                }
            }

            // Снимок списка источников через Dispatcher: фоновая загрузка не сможет изменить
            // коллекцию во время измерения/отрисовки LstSources
            if (Dispatcher.CheckAccess())
            {
                LstSources.ItemsSource = null;
                LstSources.ItemsSource = _project.SourceFiles.ToList();
            }
            else
            {
                Dispatcher.Invoke(() =>
                {
                    LstSources.ItemsSource = null;
                    LstSources.ItemsSource = _project.SourceFiles.ToList();
                });
            }

            RefreshPlaceDocumentsList();

            FilterLayersList();
            RefreshOrthophotoLayersList();

            GridSoil.ItemsSource = null;
            GridSoil.ItemsSource = _project.SoilLayers;

            GridLoads.ItemsSource = null;
            GridLoads.ItemsSource = _project.StructuralLoads;

            GridBalanceHolders.ItemsSource = null;
            GridBalanceHolders.ItemsSource = _project.BalanceHolders;

            if (GridEstimates != null)
            {
                GridEstimates.ItemsSource = null;
                GridEstimates.ItemsSource = _project.EstimateItems;
            }

            if (GridContracts != null)
            {
                GridContracts.ItemsSource = null;
                GridContracts.ItemsSource = _project.ContractRisks;
            }

            RefreshPirAndTasksSummary();

            ApplyAuditFilter();
            CadCanvas.InvalidateVisual();
                    RefreshMediaFoldersSidebar();
}

        private void BtnWatchServerFolder_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFolderDialog { Title = "Выберите сетевую/серверную папку объекта для автоподхвата файлов" };
            if (dlg.ShowDialog() != true) return;

            _project.ServerSyncFolder = dlg.FolderName;
            _serverWatcher?.Dispose();
            _serverWatcher = new FileSystemWatcher(dlg.FolderName)
            {
                IncludeSubdirectories = true,
                EnableRaisingEvents = true
            };
            _serverWatcher.Created += (_, args) =>
            {
                Dispatcher.BeginInvoke(async () =>
                {
                    if (File.Exists(args.FullPath))
                    {
                        TxtStatus.Text = $"Сервер: обнаружен новый файл {Path.GetFileName(args.FullPath)}, подгружаю...";
                        await RunImportWithProgressAsync(new[] { args.FullPath }, null);
                    }
                });
            };
            TxtStatus.Text = $"Подключено автослежение за серверной папкой: {dlg.FolderName}";
        }

        private void BtnRemoveSourceFile_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is LoadedSourceFile src)
            {
                // Нажатие на крестик уже является явным действием пользователя.
                // Убираем повторное подтверждение, чтобы исключать источники по одному без лишних окон.
                _project.RemoveSourceFileCompletely(src.FileName);
                RefreshAllViews();
                UiSpotlightHighlighter.Highlight(BtnRunAudit, "Источник удалён из проекта. При необходимости загрузите его снова.", TxtNextStep);
                UiSpotlightHighlighter.Highlight(BtnExportWord);
                TxtStatus.Text = $"Источник «{src.FileName}» и связанные объекты удалены из текущего проекта; файл на диске сохранён.";
            }
        }

        private void SyncAdminTabletVisibilityToggle()
        {
            if (ChkShowAdminTablets == null) return;
            // Переключатель управляет только отображением планшетов, а не их
            // включением в рабочую модель. Показываем все найденные листы сразу;
            // отдельный флаг IsIncluded остаётся решением пользователя для экспорта.
            ChkShowAdminTablets.IsChecked = _project.SourceFiles.Any(source =>
                string.Equals(source.DetectedDiscipline, "Планшет", StringComparison.OrdinalIgnoreCase));
        }

        private void SourceFileCheck_Changed(object sender, RoutedEventArgs e)
        {
            SyncAdminTabletVisibilityToggle();
            var excludedFiles = new HashSet<string>(
                _project.SourceFiles.Where(f => !f.IsIncluded).Select(f => f.FileName),
                StringComparer.OrdinalIgnoreCase);

            foreach (var ent in _project.CadEntities.ToArray())
            {
                if (ent.LayerName.StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase))
                {
                    // Административные планшеты остаются доступными для просмотра/инспекции
                    // независимо от включения источника в рабочую модель. Отображение регулирует
                    // отдельный переключатель «Планшеты».
                    ent.IsVisible = true;
                }
                else if (!string.IsNullOrEmpty(ent.SourceFileName))
                    ent.IsVisible = !excludedFiles.Contains(ent.SourceFileName);
            }

            foreach (var lbl in _project.TextLabels)
            {
                if (lbl.LayerName.StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase))
                    lbl.IsVisible = true;
                else if (!string.IsNullOrEmpty(lbl.SourceFile))
                    lbl.IsVisible = !excludedFiles.Contains(lbl.SourceFile);
            }
            FilterLayersList();
            ApplyAuditFilter();
            CadCanvas.InvalidateVisual();
        }

        private void FilterLayersList()
        {
            if (LstLayers == null) return;
            string q = TxtLayerSearch?.Text?.Trim() ?? string.Empty;
            LstLayers.ItemsSource = null;
            var ordered = _project.LayerStates
                .OrderBy(l => l.NetworkType, StringComparer.CurrentCultureIgnoreCase)
                .ThenByDescending(l => l.WorkStatus == EngineeringWorkStatus.Projected)
                .ThenBy(l => l.LayerName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            LstLayers.ItemsSource = string.IsNullOrEmpty(q)
                ? ordered
                : ordered.Where(l => l.LayerName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                                     l.NetworkType.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        private void TxtLayerSearch_TextChanged(object sender, TextChangedEventArgs e) => FilterLayersList();
        /// <summary>Отдельный список растров/ортофото: они не являются CAD LayerStates.</summary>
        private void RefreshOrthophotoLayersList()
        {
            if (LstOrthophotos == null) return;
            var orthos = _project.Orthophotos
                .Where(o => !string.IsNullOrWhiteSpace(o.FilePath))
                .OrderBy(o => o.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            LstOrthophotos.ItemsSource = null;
            LstOrthophotos.ItemsSource = orthos;
            if (TxtNoOrthophotos != null)
                TxtNoOrthophotos.Visibility = orthos.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OrthophotoVisibility_Changed(object sender, RoutedEventArgs e)
        {
            if (_project == null) return;
            Invalidate3DTerrainTexture();
            CadCanvas?.InvalidateVisual();
            TxtStatus.Text = "Видимость растровых/GoPro-слоёв изменена. Данные и файлы не удалены.";
        }

        private void BtnOrthoVisibilityAll_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button button || !bool.TryParse(button.Tag?.ToString(), out bool visible)) return;
            foreach (var ortho in _project.Orthophotos) ortho.IsVisible = visible;
            if (LstOrthophotos != null) LstOrthophotos.Items.Refresh();
            Invalidate3DTerrainTexture();
            CadCanvas?.InvalidateVisual();
            TxtStatus.Text = visible
                ? "Все растровые/GoPro-слои показаны."
                : "Все растровые/GoPro-слои скрыты. Файлы и результаты сохранены.";
        }


        private void BtnLayerCategoryFilter_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string tag) return;
            foreach (var l in _project.LayerStates)
            {
                string low = l.LayerName.ToLowerInvariant();
                string net = l.NetworkType.ToLowerInvariant();
                l.IsVisible = tag switch
                {
                    "ALL" => true,
                    "CITY" => net.Contains("город") || net.Contains("насел") || net.Contains("благоустрой") ||
                              net.Contains("площад") || low.Contains("улиц") || low.Contains("квартал") ||
                              low.Contains("двор") || low.Contains("тротуар") || low.Contains("пешеход") ||
                              low.Contains("парк") || low.Contains("сквер") || low.Contains("застрой"),
                    "NET" => net.Contains("водопровод") || net.Contains("канализац") || net.Contains("ливнев") ||
                             net.Contains("тепло") || net.Contains("электро") || net.Contains("связ") || net.Contains("газ"),
                    "BLD" => net.Contains("здан") || low.Contains("здан") || low.Contains("дом") || low.Contains("паркинг"),
                    "ROAD" => net.Contains("дорог") || low.Contains("дорог") || low.Contains("удс") || low.Contains("проезд"),
                    "REL" => net.Contains("рельеф") || low.Contains("рельеф") || low.Contains("горизонт") || low.Contains("отметк"),
                    "NO_ZPR" => !low.Contains("зпр_") && !low.Contains("отступ") && !low.Contains("границ") && !low.Contains("зоуит"),
                    _ => l.IsVisible
                };
            }
            LstLayers.Items.Refresh();
            CadCanvas.InvalidateVisual();
        }

        private void BtnLayerStatusToggle_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string statusTag) return;
            if (!Enum.TryParse<EngineeringWorkStatus>(statusTag, out var targetStatus)) return;

            var matching = _project.LayerStates.Where(l => l.WorkStatus == targetStatus).ToList();
            bool anyVisible = matching.Any(l => l.IsVisible);
            foreach (var l in matching) l.IsVisible = !anyVisible;

            LstLayers.Items.Refresh();
            CadCanvas.InvalidateVisual();
            TxtStatus.Text = $"Статус «{statusTag}»: {(anyVisible ? "скрыт" : "включён")} ({matching.Count} слоёв).";
        }

        private void BtnPurgeHiddenLayers_Click(object sender, RoutedEventArgs e)
        {
            var hiddenNames = new HashSet<string>(_project.LayerStates.Where(l => !l.IsVisible).Select(l => l.LayerName));
            if (hiddenNames.Count == 0)
            {
                TxtStatus.Text = "Нет скрытых слоёв для удаления.";
                return;
            }
            int hiddenEntityCount = _project.CadEntities.Count(ent => hiddenNames.Contains(ent.LayerName));
            var answer = MessageBox.Show(
                $"Будут удалены {hiddenNames.Count:N0} скрытых слоёв и {hiddenEntityCount:N0} CAD-объектов из активного проекта. " +
                "Это не просто скрытие; продолжить?\nОперацию можно отменить через Ctrl+Z, если снимок проекта сохранён.",
                "Удаление скрытых слоёв", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;

            PushUndo("Удаление скрытых слоёв");
            int removed = _project.CadEntities.RemoveAll(ent => hiddenNames.Contains(ent.LayerName));
            _project.RebuildLayerStatesFromEntities();
            FilterLayersList();
            ComputeBaseElevationZ();
            CadCanvas.InvalidateVisual();
            TxtStatus.Text = $"Удалено скрытых слоёв: {hiddenNames.Count} ({removed} объектов вычищено из памяти).";
        }
        private void BtnSetBoundary_Click(object sender, RoutedEventArgs e)
        {
            PushUndo("Граница объекта");

            if (_selectedEntity != null && _selectedEntity.Points.Count >= 3)
            {
                _project.ProjectBoundaryPolygon.Clear();
                _project.ProjectBoundaryPolygon.AddRange(_selectedEntity.Points);
                TrimProjectToBoundary();
                return;
            }

            _draftPoints.Clear();
            _toolMode = _toolMode == CanvasToolMode.SetBoundaryPolygon ? CanvasToolMode.None : CanvasToolMode.SetBoundaryPolygon;
            TxtStatus.Text = _toolMode == CanvasToolMode.SetBoundaryPolygon
                ? "Обведите границу объекта левой кнопкой мыши по точкам (правый клик — завершить и обрезать лишнее)."
                : "Задание границы отменено.";
        }

        private void TrimProjectToBoundary()
        {
            if (_project.ProjectBoundaryPolygon.Count < 3) return;
            _project.BoundaryBufferMeters = 0.0;
            int before = _project.CadEntities.Count;

            var keptEntities = new List<CadPolylineEntity>();
            foreach (var ent in _project.CadEntities.ToArray())
            {
                if (ent.Points.Count == 0) continue;

                // Разбиваем длинные линии на куски строго внутри контура границы
                var currentSegment = new List<(double X, double Y)>();
                var currentZ = new List<double>();
                var currentExplicitZ = new List<bool>();

                for (int i = 0; i < ent.Points.Count; i++)
                {
                    var pt = ent.Points[i];
                    bool inside = _project.IsPointInsideProjectBoundary(pt.X, pt.Y, 0.0);

                    if (inside)
                    {
                        currentSegment.Add(pt);
                        currentZ.Add(i < ent.PointZ.Count ? ent.PointZ[i] : 0.0);
                        currentExplicitZ.Add(i < ent.PointZIsExplicit.Count && ent.PointZIsExplicit[i]);
                    }
                    else if (currentSegment.Count >= 2)
                    {
                        var subEnt = CloneEntityWithPoints(ent, currentSegment, currentZ, currentExplicitZ);
                        keptEntities.Add(subEnt);
                        currentSegment.Clear();
                        currentZ.Clear();
                        currentExplicitZ.Clear();
                    }
                    else
                    {
                        currentSegment.Clear();
                        currentZ.Clear();
                        currentExplicitZ.Clear();
                    }
                }

                if (currentSegment.Count >= 2)
                    keptEntities.Add(CloneEntityWithPoints(ent, currentSegment, currentZ, currentExplicitZ));
            }

            _project.CadEntities.Clear();
            _project.CadEntities.AddRange(keptEntities);
            _project.RebuildLayerStatesFromEntities();
            FilterLayersList();
            FitPlanToScreen(includeOrtho: false);
            CadCanvas.InvalidateVisual();
            TxtStatus.Text = $"Жёсткая обрезка по границе: оставлено {_project.CadEntities.Count} сегментов из {before} исходных.";
        }

        private static CadPolylineEntity CloneEntityWithPoints(CadPolylineEntity src, List<(double X, double Y)> pts, List<double> zs, List<bool> explicitZ)
        {
            var copy = new CadPolylineEntity
            {
                Material = src.Material,
                BlockName = src.BlockName,
                FieldSemantics = src.FieldSemantics,
                CorridorWidthM = src.CorridorWidthM,
                HandleId = src.HandleId,
                LayerName = src.LayerName,
                SourceFileName = src.SourceFileName,
                NetworkType = src.NetworkType,
                WorkStatus = src.WorkStatus,
                BalanceHolder = src.BalanceHolder,
                DiameterMm = src.DiameterMm,
                SlopePermille = src.SlopePermille,
                InvertDepthM = src.InvertDepthM,
                IsProposedOptimization = src.IsProposedOptimization,
                IsEngineeringNetwork = src.IsEngineeringNetwork,
                IsUserEdited = true
            };
            copy.Points.AddRange(pts);
            copy.PointZ.AddRange(zs);
            copy.PointZIsExplicit.AddRange(explicitZ);
            return copy;
        }

        private void BtnPrevAuditPage_Click(object sender, RoutedEventArgs e)
        {
            if (_auditPageIndex > 0)
            {
                _auditPageIndex--;
                ApplyAuditFilter();
            }
        }

        private void BtnNextAuditPage_Click(object sender, RoutedEventArgs e)
        {
            _auditPageIndex++;
            ApplyAuditFilter();
        }

        private void TxtAuditSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            _auditPageIndex = 0;
            ApplyAuditFilter();
        }

        private void ChkOnlyCriticalAudit_Changed(object sender, RoutedEventArgs e)
        {
            _auditPageIndex = 0;
            ApplyAuditFilter();
        }

        private void ApplyAuditFilter()
        {
            var excludedFiles = new HashSet<string>(
                _project.SourceFiles.Where(f => !f.IsIncluded).Select(f => f.FileName),
                StringComparer.OrdinalIgnoreCase);

            IEnumerable<AuditIssueAndImprovement> filtered = _project.AuditResults
                .Where(a => !a.IsIgnored && (string.IsNullOrEmpty(a.SourceFileName) || !excludedFiles.Contains(a.SourceFileName)));

            if (_activeHolderFilter != "Все")
            {
                filtered = filtered.Where(a =>
                    a.BalanceHolderTag.Equals(_activeHolderFilter, StringComparison.OrdinalIgnoreCase) ||
                    a.BalanceHolderTag.Contains(_activeHolderFilter, StringComparison.OrdinalIgnoreCase));
            }

            if (ChkOnlyCriticalAudit?.IsChecked == true)
            {
                filtered = filtered.Where(a => a.Severity == IssueSeverity.Critical);
            }

            string q = TxtAuditSearch?.Text?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(q))
            {
                filtered = filtered.Where(a =>
                    (a.Location?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (a.ProblemDescription?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (a.NormativeReference?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
                    (a.BalanceHolderTag?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false));
            }

            var allFiltered = filtered.ToList();
            int totalPages = Math.Max(1, (int)Math.Ceiling(allFiltered.Count / (double)AuditPageSize));
            if (_auditPageIndex >= totalPages) _auditPageIndex = totalPages - 1;
            if (_auditPageIndex < 0) _auditPageIndex = 0;

            var visiblePage = allFiltered.Skip(_auditPageIndex * AuditPageSize).Take(AuditPageSize).ToList();
            LstAudit.ItemsSource = null;
            LstAudit.ItemsSource = visiblePage;

            int critTotal = allFiltered.Count(a => a.Severity == IssueSeverity.Critical);
            TxtAuditHeader.Text = $"РЕКОМЕНДАЦИИ ({visiblePage.Count} из {allFiltered.Count}, 🔴 {critTotal}) [{_activeHolderFilter}]";
            if (TxtAuditPageInfo != null)
                TxtAuditPageInfo.Text = $"Стр. {_auditPageIndex + 1} из {totalPages}";
        }

        private void Invalidate3DTerrainTexture()
        {
            _terrainTextureCache.Clear();
            _cached3DTerrainTexture?.Dispose();
            _cached3DTerrainTexture = null;
            _cached3DTerrainTextureKey = string.Empty;
        }

        private SKBitmap? GetOrBuild3DTerrainTexture(double minE, double minN, double maxE, double maxN)
        {
            var visibleOrthos = _project.Orthophotos.Where(o => o.IsVisible && !string.IsNullOrWhiteSpace(o.FilePath)).ToList();
            string orthoKey = string.Join("|", visibleOrthos.Select(o =>
            {
                try { var info = new FileInfo(o.FilePath); return $"{o.FilePath}:{info.Length}:{info.LastWriteTimeUtc.Ticks}"; }
                catch { return o.FilePath; }
            }));
            string key = $"{GeoAndRasterEngine.CurrentProvider}|{minE:R}|{minN:R}|{maxE:R}|{maxN:R}|{orthoKey}";
            if (_cached3DTerrainTexture != null && key == _cached3DTerrainTextureKey)
                return _cached3DTerrainTexture;

            _cached3DTerrainTexture?.Dispose();
            _cached3DTerrainTexture = null;
            _cached3DTerrainTextureKey = key;

            // 256 px keeps the 3D ortho legible while bounding synchronous paint-time sampling.
            // The former 128 px bitmap blurred the whole project footprint into one small patch.
            const int textureSize = 256;
            var bitmap = new SKBitmap(new SKImageInfo(textureSize, textureSize, SKColorType.Bgra8888, SKAlphaType.Premul));
            int valid = 0;
            for (int py = 0; py < textureSize; py++)
            {
                double northing = maxN - (py + 0.5) / textureSize * (maxN - minN);
                for (int px = 0; px < textureSize; px++)
                {
                    double easting = minE + (px + 0.5) / textureSize * (maxE - minE);
                    var color = GeoAndRasterEngine.SampleTerrainColorAtMsk25(easting, northing, visibleOrthos);
                    if (color.HasValue)
                    {
                        bitmap.SetPixel(px, py, color.Value.WithAlpha(255));
                        valid++;
                    }
                    else
                    {
                        bitmap.SetPixel(px, py, SKColors.Transparent);
                    }
                }
            }

            // Do not cache an empty/black texture: a later tile arrival must be able to trigger a rebuild.
            if (valid < textureSize * textureSize / 100)
            {
                bitmap.Dispose();
                _cached3DTerrainTextureKey = string.Empty;
                return null;
            }

            _cached3DTerrainTexture = bitmap;
            return bitmap;
        }

        private void Cmb3DPalette_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (Cmb3DPalette?.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                _palette3D = tag;
                Invalidate3DTerrainTexture();
                CadCanvas?.InvalidateVisual();
            }
        }

        private void Slider3DOpacity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            _buildingAlpha3D = (byte)Math.Clamp((int)e.NewValue, 60, 255);
            CadCanvas?.InvalidateVisual();
        }

        private void BtnResetSatelliteShift_Click(object sender, RoutedEventArgs e)
        {
            // Сбрасываем калибровку только активного проекта; не записываем её в общий профиль.
            GeoAndRasterEngine.MskParams.UserShiftE = 0.0;
            GeoAndRasterEngine.MskParams.UserShiftN = 0.0;
            _project.SatelliteCalibrationShiftE = 0.0;
            _project.SatelliteCalibrationShiftN = 0.0;
            bool persisted = PersistActiveProjectAfterSatelliteCalibration();
            Invalidate3DTerrainTexture();
            CadCanvas?.InvalidateVisual();
            if (persisted)
                TxtStatus.Text = $"Сдвиг спутника ({GeoAndRasterEngine.CurrentProvider}) сброшен и сохранён в активном проекте.";
            else if (!string.IsNullOrWhiteSpace(_currentProjectFilePath))
                TxtStatus.Text = "Сдвиг спутника сброшен в сеансе, но файл проекта не удалось сохранить. Проверьте доступ к файлу.";
        }

        private async void BtnDownloadSatelliteArea_Click(object sender, RoutedEventArgs e)
        {
            if (_project.ProjectBoundaryPolygon == null || _project.ProjectBoundaryPolygon.Count < 3)
            {
                MessageBox.Show(this, "Сначала задайте границу проекта кнопкой «Граница». Нужен замкнутый контур минимум из трёх точек.",
                    "Загрузка спутниковой области", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            int zoom = 21;
            if (CmbSatelliteDownloadZoom.SelectedItem is ComboBoxItem levelItem &&
                int.TryParse(levelItem.Tag?.ToString(), out int selectedZoom))
                zoom = selectedZoom;

            var wgs = _project.ProjectBoundaryPolygon
                .Select(p => GeoAndRasterEngine.Msk25ToWgs84(p.X, p.Y))
                .Where(p => double.IsFinite(p.Lat) && double.IsFinite(p.Lon) &&
                            p.Lat >= -85.05112878 && p.Lat <= 85.05112878)
                .ToList();

            if (wgs.Count < 3)
            {
                MessageBox.Show(this, "Не удалось преобразовать границу проекта в WGS-84.",
                    "Загрузка спутниковой области", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            double minLat = wgs.Min(p => p.Lat), maxLat = wgs.Max(p => p.Lat);
            double minLon = wgs.Min(p => p.Lon), maxLon = wgs.Max(p => p.Lon);

            BtnDownloadSatelliteArea.IsEnabled = false;
            CmbSatelliteProvider.IsEnabled = false;
            CmbSatelliteDownloadZoom.IsEnabled = false;
            BusyOverlay.Visibility = Visibility.Visible;
            OverlayProgressBar.Minimum = 0;
            OverlayProgressBar.Maximum = 1;
            OverlayProgressBar.Value = 0;
            TxtOverlayTitle.Text = $"Подготовка полной области Z{zoom}";
            TxtOverlayDetail.Text = $"Источник: {GeoAndRasterEngine.CurrentProvider}. Рассчитываем все тайлы границы проекта...";

            try
            {
                var progress = new Progress<SatelliteRegionDownloadProgress>(p =>
                {
                    OverlayProgressBar.Maximum = Math.Max(1, p.TotalTiles);
                    OverlayProgressBar.Value = p.CompletedTiles;
                    TxtOverlayTitle.Text = $"Загрузка спутниковых тайлов Z{p.Zoom}: {p.CompletedTiles:N0}/{p.TotalTiles:N0}";
                    TxtOverlayDetail.Text = $"Доступно: {p.AvailableTiles:N0}; не получено: {p.FailedTiles:N0}. Источник: {GeoAndRasterEngine.CurrentProvider}.";
                });

                var result = await GeoAndRasterEngine.DownloadSatelliteRegionAsync(
                    minLat, minLon, maxLat, maxLon, zoom, progress);

                TxtStatus.Text = $"Область Z{result.Zoom}: получено {result.AvailableTiles:N0} из {result.TotalTiles:N0} тайлов; " +
                                 $"не получено {result.FailedTiles:N0}. Манифест: {result.ManifestPath}";
                _satelliteVectorizationWizard?.SetStatus(TxtStatus.Text);
                if (result.FailedTiles == 0)
                    UiSpotlightHighlighter.Highlight(BtnVectorizeSatelliteArea,
                        "Область скачана полностью. Теперь запустите первый проход 2D-векторизации.",
                        TxtStatus);
                if (result.FailedTiles > 0)
                    MessageBox.Show(this,
                        $"Загрузка завершена не полностью.\nПолучено: {result.AvailableTiles:N0} из {result.TotalTiles:N0}.\n" +
                        $"Отсутствуют/недоступны: {result.FailedTiles:N0}.\n\nСписок всех тайлов сохранён в манифесте:\n{result.ManifestPath}",
                        "Загрузка спутниковой области", MessageBoxButton.OK, MessageBoxImage.Warning);
                else
                    MessageBox.Show(this,
                        $"Полная область Z{result.Zoom} загружена.\nТайлов: {result.AvailableTiles:N0}.\n\n" +
                        $"Кэш: {result.CacheDirectory}\nМанифест: {result.ManifestPath}",
                        "Загрузка спутниковой области", MessageBoxButton.OK, MessageBoxImage.Information);

                // Satellite tiles may have arrived after the previous 3D texture was cached.
                // Force the terrain texture to be rebuilt from the newly completed tile mosaic.
                Invalidate3DTerrainTexture();
                CadCanvas?.InvalidateVisual();
            }
            catch (OperationCanceledException)
            {
                TxtStatus.Text = "Загрузка спутниковой области отменена.";
            }
            catch (Exception ex)
            {
                TxtStatus.Text = "Ошибка загрузки спутниковой области: " + ex.Message;
                MessageBox.Show(this, ex.Message, "Ошибка загрузки спутниковой области",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                BusyOverlay.Visibility = Visibility.Collapsed;
                CmbSatelliteProvider.IsEnabled = true;
                CmbSatelliteDownloadZoom.IsEnabled = true;
                BtnDownloadSatelliteArea.IsEnabled = true;
            }
        }

        private void BtnOpenSatelliteWizard_Click(object sender, RoutedEventArgs e)
        {
            if (_satelliteVectorizationWizard != null && _satelliteVectorizationWizard.IsLoaded)
            {
                _satelliteVectorizationWizard.Activate();
                return;
            }

            var wizard = new SatelliteVectorizationWizardWindow { Owner = this };
            _satelliteVectorizationWizard = wizard;
            wizard.ActionRequested += HandleSatelliteWizardAction;
            wizard.Closed += (_, _) =>
            {
                if (ReferenceEquals(_satelliteVectorizationWizard, wizard))
                    _satelliteVectorizationWizard = null;
            };
            wizard.Show();
        }

        private void HandleSatelliteWizardAction(int action)
        {
            switch (action)
            {
                case 0:
                    BtnDownloadSatelliteArea_Click(this, new RoutedEventArgs());
                    break;
                case 1:
                    BtnVectorizeSatelliteArea_Click(this, new RoutedEventArgs());
                    if (_project.CadEntities.Any(e =>
                        string.Equals(e.Material, "RASTER_RAW_CONTOUR", StringComparison.Ordinal) &&
                        string.Equals(e.BlockName, UnderlayVisionGuideEngine.GuideBlockTag, StringComparison.Ordinal)))
                        UiSpotlightHighlighter.Highlight(BtnRegisterNoiseExclusions,
                            "Первый проход готов. Выберите на карте только явно ложные контуры, затем отметьте их как шум.",
                            TxtStatus);
                    break;
                case 2:
                    BtnRegisterNoiseExclusions_Click(this, new RoutedEventArgs());
                    if (_project.CadEntities.Any(e =>
                        string.Equals(e.Material, "RASTER_FIRST_PASS_EXCLUSION", StringComparison.Ordinal)))
                        UiSpotlightHighlighter.Highlight(BtnSecondPassSatellite,
                            "Помехи отмечены. Теперь можно запустить второй проход по тому же растру.",
                            TxtStatus);
                    break;
                case 3:
                    BtnRestoreNoiseExclusions_Click(this, new RoutedEventArgs());
                    break;
                case 4:
                    BtnSecondPassSatellite_Click(this, new RoutedEventArgs());
                    if (_project.CadEntities.Any(e =>
                        string.Equals(e.Material, "RASTER_STAGE2_RAW_CONTOUR", StringComparison.Ordinal) &&
                        string.Equals(e.BlockName, "VISION_GUIDE_STAGE2_TEMP", StringComparison.Ordinal)))
                        UiSpotlightHighlighter.Highlight(BtnStage3Review,
                            "Второй проход создал черновые кандидаты. Откройте очередь и выберите контур для ручной проверки.",
                            TxtStatus);
                    break;
                case 5:
                    BtnStage3Review_Click(this, new RoutedEventArgs());
                    if (_toolMode == CanvasToolMode.EditNodes)
                        UiSpotlightHighlighter.Highlight(BtnToggleNodeEdit,
                            "Режим узлов включён. Перемещайте вершины выбранного контура; Esc выключает инструмент.",
                            TxtStatus);
                    break;
                case 6:
                    BtnDrawStage3Contour_Click(this, new RoutedEventArgs());
                    break;
                case 7:
                    BtnConfirmStage2_Click(this, new RoutedEventArgs());
                    if (TxtStatus.Text.StartsWith("Подтверждено проверенных 2D-контуров:", StringComparison.Ordinal))
                        UiSpotlightHighlighter.Highlight(BtnStage4Vegetation,
                            "После проверки и подтверждения 2D-контуров можно перейти к поиску кандидатов растительности.",
                            TxtStatus);
                    break;
                case 8:
                    BtnStage4Vegetation_Click(this, new RoutedEventArgs());
                    if (_project.CadEntities.Any(e =>
                        string.Equals(e.Material, "RASTER_STAGE4_VEGETATION_CANDIDATE", StringComparison.Ordinal) &&
                        string.Equals(e.BlockName, "VISION_GUIDE_STAGE4_VEGETATION_TEMP", StringComparison.Ordinal)))
                        UiSpotlightHighlighter.Highlight(BtnConfirmVegetation,
                            "Просмотрите найденные зоны и выделите только те, которые действительно являются растительностью.",
                            TxtStatus);
                    break;
                case 9:
                    BtnConfirmVegetation_Click(this, new RoutedEventArgs());
                    break;
                case 10:
                    UndoAction();
                    break;
                case 11:
                    CancelActiveMapTool();
                    break;
            }

            _satelliteVectorizationWizard?.SetStatus(TxtStatus.Text);
        }

        private async void BtnVectorizeSatelliteArea_Click(object sender, RoutedEventArgs e)
        {
            var boundary = _project.ProjectBoundaryPolygon;
            if (boundary == null || boundary.Count < 3)
            {
                MessageBox.Show(this, "Сначала задайте границу проекта кнопкой «Граница».",
                    "Векторизация спутника", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            double minE = boundary.Min(p => p.X);
            double maxE = boundary.Max(p => p.X);
            double minN = boundary.Min(p => p.Y);
            double maxN = boundary.Max(p => p.Y);
            double spanE = maxE - minE;
            double spanN = maxN - minN;
            double shortSpan = Math.Min(spanE, spanN);
            double longSpan = Math.Max(spanE, spanN);
            double aspect = longSpan / Math.Max(0.001, shortSpan);

            // Очень узкая рамка часто означает, что вместо границы участка выбрана
            // одна линия/узкий фрагмент. Не запрещаем коридорную съёмку, но просим подтверждение.
            if (shortSpan < 5.0 && aspect > 20.0)
            {
                var confirm = MessageBox.Show(this,
                    $"Граница для первого прохода выглядит очень узкой и вытянутой:\n" +
                    $"по E: {spanE:F2} м; по N: {spanN:F2} м; отношение сторон: {aspect:F1}:1.\n\n" +
                    "Это действительно коридор такой ширины? Если нет, отмените операцию и проверьте границу проекта.\n\n" +
                    "Продолжить обработку этой области?",
                    "Проверка границы спутниковой обработки",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes) return;
            }

            bool hasCreatedLayer = false;
            BtnVectorizeSatelliteArea.IsEnabled = false;
            BusyOverlay.Visibility = Visibility.Visible;
            OverlayProgressBar.IsIndeterminate = true;
            TxtOverlayTitle.Text = "Первый проход: анализ спутниковой области";
            TxtOverlayDetail.Text = "Подготовка локального растра и поиск контуров. Исходные CAD-объекты не изменяются.";

            try
            {
                // Первый проход создаёт плоские 2D-контуры. В 3D спутниковая подложка
                // скрывается, а режим Surface может скрыть сами векторные кандидаты.
                // Поэтому переводим рабочее окно в плановый 2D-вид до начала анализа.
                if (_project.Is3DViewMode)
                {
                    _project.Is3DViewMode = false;
                    BtnToggle3D.Content = "3D: ВЫКЛ";
                    Toolbar3D.Visibility = Visibility.Collapsed;
                }

                if (CameralVisionEngine.SurveyPoints.Count == 0)
                    CameralVisionEngine.ExtractPointsFromProject(_project);

                // Копируем пикеты на UI-потоке. В фоне анализируем отдельную временную модель,
                // чтобы не менять рабочий CAD-проект во время отрисовки.
                var surveyPoints = CameralVisionEngine.SurveyPoints.ToList();
                var analysis = await Task.Run(() =>
                {
                    var temporaryProject = new UnifiedProjectModel();
                    var result = UnderlayVisionGuideEngine.ExtractBothPassesFromSatelliteZoom(
                        minE, minN, maxE, maxN, temporaryProject,
                        surveyPoints, GeoAndRasterEngine.Msk25ToWgs84);
                    var candidates = temporaryProject.CadEntities.ToList();
                    return (Result: result, Candidates: candidates);
                });

                var result = analysis.Result;
                // Заменяем только временные кандидаты первого прохода и только после
                // успешной сегментации. Исходная геометрия, принятые контуры и XYZ остаются нетронутыми.
                if (result.Summary.StartsWith("Векторизация открытого растра", StringComparison.Ordinal))
                {
                    PushUndo("Векторизация спутниковой области — два цветовых прохода");
                    UnderlayVisionGuideEngine.ClearGuides(_project);
                    _project.CadEntities.AddRange(analysis.Candidates);
                    _project.RebuildLayerStatesFromEntities();
                    var candidateLayers = analysis.Candidates
                        .Select(e => e.LayerName)
                        .Where(name => !string.IsNullOrWhiteSpace(name))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    foreach (var layer in _project.LayerStates)
                        if (candidateLayers.Contains(layer.LayerName)) layer.IsVisible = true;
                    string? archiveLayerName = analysis.Candidates
                        .FirstOrDefault(e => string.Equals(e.BlockName, "RASTER_SOURCE_ARCHIVE", StringComparison.Ordinal))
                        ?.LayerName;
                    if (!string.IsNullOrWhiteSpace(archiveLayerName))
                    {
                        var archiveLayer = _project.LayerStates.FirstOrDefault(
                            l => string.Equals(l.LayerName, archiveLayerName, StringComparison.OrdinalIgnoreCase));
                        if (archiveLayer != null) archiveLayer.IsVisible = false;
                    }
                    var guideLayer = _project.LayerStates.FirstOrDefault(
                        l => string.Equals(l.LayerName, UnderlayVisionGuideEngine.GuideLayerName,
                            StringComparison.OrdinalIgnoreCase));
                    if (guideLayer != null) guideLayer.IsVisible = true;
                    FilterLayersList();
                    // Показываем именно обработанную область, с небольшим полем вокруг узкого коридора.
                    double viewMargin = Math.Max(10.0, shortSpan * 0.5);
                    FitBoundsToScreen(minE - viewMargin, minN - viewMargin,
                        maxE + viewMargin, maxN + viewMargin);
                    hasCreatedLayer = true;
                }

                TxtStatus.Text = result.Summary;
                CadCanvas?.InvalidateVisual();
                _satelliteVectorizationWizard?.SetStatus(result.Summary);

                if (result.ContoursDetected == 0)
                    MessageBox.Show(this, result.Summary, "Векторизация спутника",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                else
                    MessageBox.Show(this,
                        $"По локальному спутниковому кэшу создано кандидатов: {result.ContoursDetected}.\n" +
                        $"Использован уровень: Z{result.UsedZoom}.\n" +
                        "Контуры добавлены во временный видимый слой для проверки. Исходные CAD-объекты и точки не менялись.",
                        "Векторизация спутника", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Ошибка векторизации спутника",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                BusyOverlay.Visibility = Visibility.Collapsed;
                BtnVectorizeSatelliteArea.IsEnabled = true;
                if (!hasCreatedLayer) CadCanvas?.InvalidateVisual();
            }
        }

        private void BtnRegisterNoiseExclusions_Click(object sender, RoutedEventArgs e)
        {
            var selected = _selectionSet.ToList();
            if (_selectedEntity != null && !selected.Contains(_selectedEntity))
                selected.Add(_selectedEntity);

            var eligible = selected.Where(e => _project.CadEntities.Contains(e) &&
                (string.Equals(e.BlockName, UnderlayVisionGuideEngine.GuideBlockTag, StringComparison.Ordinal) ||
                 string.Equals(e.BlockName, "RASTER_ACCEPTED", StringComparison.Ordinal)) &&
                string.Equals(e.Material, "RASTER_RAW_CONTOUR", StringComparison.Ordinal) &&
                e.Points.Count >= 3).ToList();
            if (eligible.Count == 0)
            {
                MessageBox.Show(this,
                    "Сначала выделите один или несколько ложных контуров первого прохода. Эта команда не очищает полосы в самом изображении.",
                    "Исключение шумовых контуров", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            PushUndo("Пометка шумовых контуров первого прохода");
            int registered = UnderlayVisionGuideEngine.RegisterFirstPassNoiseExclusions(_project, eligible);
            if (registered == 0)
            {
                MessageBox.Show(this,
                    "Выделите контуры первого прохода (временные или принятые RASTER_RAW_CONTOUR), которые подтверждены как всплески/шум. Реальные объекты не отмечайте.",
                    "Исключения первого уровня", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            TxtStatus.Text = $"Для второго уровня сохранено исключений первого прохода: {registered}. Исходные контуры оставлены в проекте.";
            CadCanvas?.InvalidateVisual();
        }

        private void BtnRestoreNoiseExclusions_Click(object sender, RoutedEventArgs e)
        {
            int exclusionsCount = _project.CadEntities.Count(e =>
                string.Equals(e.Material, "RASTER_FIRST_PASS_EXCLUSION", StringComparison.Ordinal));
            if (exclusionsCount > 0) PushUndo("Возврат шумовых контуров первого прохода");
            int restored = UnderlayVisionGuideEngine.RestoreFirstPassNoiseExclusions(_project);
            TxtStatus.Text = restored > 0
                ? $"Отменено исключений первого уровня: {restored}. Исходные контуры снова доступны обычному отображению."
                : "Нет помеченных исключений первого уровня для восстановления.";
            CadCanvas?.InvalidateVisual();
        }

        private void BtnSecondPassSatellite_Click(object sender, RoutedEventArgs e)
        {
            var boundary = _project.ProjectBoundaryPolygon;
            if (boundary == null || boundary.Count < 3)
            {
                MessageBox.Show(this, "Сначала задайте границу проекта кнопкой «Граница».",
                    "Второй уровень", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            double minE = boundary.Min(p => p.X);
            double maxE = boundary.Max(p => p.X);
            double minN = boundary.Min(p => p.Y);
            double maxN = boundary.Max(p => p.Y);

            try
            {
                PushUndo("Второй проход спутниковой 2D-векторизации");
                var result = UnderlayVisionGuideEngine.ExtractSecondPassFromSatelliteCache(
                    minE, minN, maxE, maxN, _project, GeoAndRasterEngine.Msk25ToWgs84);

                TxtStatus.Text = result.Summary;
                CadCanvas?.InvalidateVisual();
                MessageBox.Show(this,
                    result.Summary + "\n\nПервый проход повторно не запускался. Если шумовые области были подтверждены, их маска исключила эти пиксели и при обучении кластеров, и перед поиском контуров. При отсутствии исключений второй проход обработал весь растр. Исходные контуры и спутниковые тайлы сохранены.",
                    "Второй уровень", MessageBoxButton.OK,
                    result.ContoursDetected > 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Ошибка второго уровня",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnStage4Vegetation_Click(object sender, RoutedEventArgs e)
        {
            var boundary = _project.ProjectBoundaryPolygon;
            if (boundary == null || boundary.Count < 3)
            {
                MessageBox.Show(this, "Сначала задайте границу проекта кнопкой «Граница».",
                    "Четвёртый этап 2D", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            double minE = boundary.Min(p => p.X);
            double maxE = boundary.Max(p => p.X);
            double minN = boundary.Min(p => p.Y);
            double maxN = boundary.Max(p => p.Y);
            try
            {
                PushUndo("Поиск кандидатов растительности — этап 4");
                var result = UnderlayVisionGuideEngine.ExtractVegetationCandidatesFromFirstPassCache(
                    minE, minN, maxE, maxN, _project, GeoAndRasterEngine.Msk25ToWgs84);
                TxtStatus.Text = result.Summary;
                CadCanvas?.InvalidateVisual();
                MessageBox.Show(this,
                    result.Summary + "\n\nЭтап 4 не удаляет контуры первого прохода и не меняет принятую геометрию этапов 2/3. Найденные зоны — только кандидаты растительности; проверьте и подтвердите их вручную.",
                    "Четвёртый этап 2D", MessageBoxButton.OK,
                    result.ContoursDetected > 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Ошибка четвёртого этапа",
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnConfirmVegetation_Click(object sender, RoutedEventArgs e)
        {
            var selected = _selectionSet.ToList();
            if (_selectedEntity != null && !selected.Contains(_selectedEntity))
                selected.Add(_selectedEntity);
            if (selected.Count == 0)
            {
                MessageBox.Show(this, "Выделите кандидатов растительности, которые проверены и готовы к принятию.",
                    "Подтверждение зелени", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            PushUndo("Подтверждение зелёных зон этапа 4");
            int confirmed = UnderlayVisionGuideEngine.ConfirmStage4VegetationCandidates(_project, selected);
            TxtStatus.Text = confirmed > 0
                ? $"Подтверждено зелёных зон 2D: {confirmed}. Исходные контуры первого прохода сохранены."
                : "В выделении нет временных кандидатов растительности четвёртого этапа.";
            CadCanvas?.InvalidateVisual();
        }

        private void BtnStage3Review_Click(object sender, RoutedEventArgs e)
        {
            var selected = _selectionSet.ToList();
            if (_selectedEntity != null && !selected.Contains(_selectedEntity))
                selected.Add(_selectedEntity);

            var selectedStage2 = selected.Where(e => _project.CadEntities.Contains(e) &&
                string.Equals(e.Material, "RASTER_STAGE2_RAW_CONTOUR", StringComparison.Ordinal) &&
                (string.Equals(e.BlockName, "VISION_GUIDE_STAGE2_TEMP", StringComparison.Ordinal) ||
                 string.Equals(e.BlockName, "RASTER_STAGE2_ACCEPTED", StringComparison.Ordinal)) &&
                e.Points.Count >= 2).ToList();

            // Любое постороннее выделение не должно блокировать очередь проверки.
            if (selectedStage2.Count == 0)
            {
                double CandidateAreaM2(CadPolylineEntity entity)
                {
                    if (entity.Points.Count < 3) return 0;
                    double twiceArea = 0;
                    for (int i = 0; i < entity.Points.Count; i++)
                    {
                        var a = entity.Points[i];
                        var b = entity.Points[(i + 1) % entity.Points.Count];
                        twiceArea += a.X * b.Y - b.X * a.Y;
                    }
                    return Math.Abs(twiceArea) * 0.5;
                }

                var pending = _project.CadEntities
                    .Where(e => string.Equals(e.Material, "RASTER_STAGE2_RAW_CONTOUR", StringComparison.Ordinal) &&
                                ((e.FieldSemantics ?? string.Empty).Contains("STAGE3=REVIEW_REQUIRED", StringComparison.Ordinal) ||
                                 (e.FieldSemantics ?? string.Empty).Contains("STAGE3=MANUAL_REVIEW", StringComparison.Ordinal)))
                    .OrderByDescending(CandidateAreaM2)
                    .ToList();
                if (pending.Count == 0)
                {
                    MessageBox.Show(this,
                        "Очередь проверки пуста. Сначала выполните второй проход по спутниковому растру.",
                        "Третий этап 2D", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                var reviewWindow = new Window
                {
                    Title = "Очередь ручной проверки — 2D-векторизация",
                    Width = 620,
                    Height = 480,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Owner = this,
                    Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 27, 32)),
                    Foreground = System.Windows.Media.Brushes.White
                };
                var root = new DockPanel { Margin = new Thickness(12) };
                var queueInfo = new TextBlock
                {
                    Text = $"В очереди {pending.Count:N0} цветовых фрагментов, а не готовых объектов. Список отсортирован по площади: крупные контуры показаны первыми.",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = System.Windows.Media.Brushes.LightSkyBlue,
                    Margin = new Thickness(0, 0, 0, 10)
                };
                DockPanel.SetDock(queueInfo, Dock.Top);
                root.Children.Add(queueInfo);

                var list = new ListBox
                {
                    Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 36, 48)),
                    Foreground = System.Windows.Media.Brushes.White,
                    BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(55, 65, 81)),
                    DisplayMemberPath = "Value",
                    ItemsSource = pending.Select((ent, index) =>
                    {
                        string semantics = ent.FieldSemantics ?? string.Empty;
                        string cluster = semantics.Contains("CLUSTER=", StringComparison.Ordinal)
                            ? semantics.Substring(semantics.IndexOf("CLUSTER=", StringComparison.Ordinal)).Split('|')[0]
                            : "группа не указана";
                        return new KeyValuePair<CadPolylineEntity, string>(
                            ent,
                            $"{index + 1}. {cluster} | площадь {CandidateAreaM2(ent):N1} м² | вершин {ent.Points.Count}");
                    }).ToList()
                };
                VirtualizingPanel.SetIsVirtualizing(list, true);
                VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
                ScrollViewer.SetCanContentScroll(list, true);

                var selectButton = new Button
                {
                    Content = "Выбрать контур и перейти к доводке",
                    Padding = new Thickness(12, 7, 12, 7),
                    Margin = new Thickness(0, 8, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Background = System.Windows.Media.Brushes.SeaGreen,
                    Foreground = System.Windows.Media.Brushes.White,
                    FontWeight = FontWeights.SemiBold
                };
                selectButton.Click += (_, _) =>
                {
                    if (list.SelectedItem is not KeyValuePair<CadPolylineEntity, string> item)
                    {
                        MessageBox.Show(reviewWindow, "Выберите контур из очереди.", "Проверка 2D",
                            MessageBoxButton.OK, MessageBoxImage.Information);
                        return;
                    }
                    var entity = item.Key;
                    _selectedEntity = entity;
                    _selectionSet.Clear();
                    _selectionSet.Add(entity);
                    ShowEntityBanner(entity);
                    CadCanvas?.InvalidateVisual();
                    reviewWindow.DialogResult = true;
                    reviewWindow.Close();
                };
                DockPanel.SetDock(selectButton, Dock.Bottom);
                root.Children.Add(selectButton);
                root.Children.Add(list);
                reviewWindow.Content = root;
                if (reviewWindow.ShowDialog() == true)
                    BtnStage3Review_Click(sender, e);
                return;
            }

            PushUndo("Отметить контуры второго прохода для проверки");
            int marked = UnderlayVisionGuideEngine.MarkSecondPassGuidesForReview(_project, selectedStage2);
            if (marked == 0)
            {
                MessageBox.Show(this,
                    "В выделении нет кандидатов второго прохода. Третий этап принимает контуры RASTER_STAGE2_RAW_CONTOUR.",
                    "Третий этап 2D", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _toolMode = CanvasToolMode.EditNodes;
            _draggedVertexIndex = -1;
            _activeSnapPoint = null;
            if (BtnToggleNodeEdit != null) BtnToggleNodeEdit.Content = "🧲 Узлы: ВКЛ";
            TxtStatus.Text =
                $"Для ручной проверки отмечено контуров: {marked}. " +
                "Используйте «Узлы» для правки вершин, «Обрезку» для снятия крайнего сегмента, " +
                "«Ручной 2D-контур» для дорисовки закрытых помехами участков. Новая геометрия остаётся в 2D и не запускает CMM.";
            CadCanvas?.InvalidateVisual();
        }

        private void BtnDrawStage3Contour_Click(object sender, RoutedEventArgs e)
        {
            _draftPoints.Clear();
            _isStage3ManualDrawMode = true;
            _toolMode = CanvasToolMode.DrawPolyline;
            if (BtnDrawStage3Contour != null) BtnDrawStage3Contour.Content = "✏ Ручной 2D: ВКЛ";
            TxtStatus.Text =
                "Ручная 2D-дорисовка этапа 3: кликайте по узлам контура; правый клик завершает линию. " +
                "Создаётся отдельная 2D-геометрия, не проектная трасса и не 3D/CMM.";
            CadCanvas?.InvalidateVisual();
        }

        private void BtnConfirmStage2_Click(object sender, RoutedEventArgs e)
        {
            var selected = _selectionSet.ToList();
            if (_selectedEntity != null && !selected.Contains(_selectedEntity))
                selected.Add(_selectedEntity);

            if (selected.Count == 0)
            {
                MessageBox.Show(this,
                    "Выделите контуры второго прохода, которые вы уже проверили и довели вручную.",
                    "Подтверждение 2D", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            PushUndo("Подтверждение проверенных контуров второго прохода");
            int confirmed = UnderlayVisionGuideEngine.ConfirmSecondPassGuides(_project, selected);
            TxtStatus.Text = confirmed > 0
                ? $"Подтверждено проверенных 2D-контуров: {confirmed}. Геометрия сохранена отдельно от исходного первого прохода."
                : "В выделении нет подходящих контуров второго прохода.";
            CadCanvas?.InvalidateVisual();
        }

        private void BtnMoveMediaPoint_Click(object sender, RoutedEventArgs e)
        {
            bool on = FieldMediaDragController.ToolMode == MediaMoveToolMode.MoveSinglePoint;
            FieldMediaDragController.SetToolMode(on ? MediaMoveToolMode.Off : MediaMoveToolMode.MoveSinglePoint);

            BtnMoveMediaPoint.Content = on ? "🧲 Двигать точку" : "🧲 Двигать точку: ВКЛ";
            BtnMoveMediaBatch.Content = "🧲 Весь трек";
            TxtStatus.Text = on
                ? "Перенос точек съёмки выключен."
                : "Режим «Двигать точку»: ЛКМ по маркеру, затем ЛКМ по месту на чертеже (или перетащите мышью).";
        }

        private void BtnMoveMediaBatch_Click(object sender, RoutedEventArgs e)
        {
            bool on = FieldMediaDragController.ToolMode == MediaMoveToolMode.MoveEntireBatch;
            FieldMediaDragController.SetToolMode(on ? MediaMoveToolMode.Off : MediaMoveToolMode.MoveEntireBatch);

            BtnMoveMediaBatch.Content = on ? "🧲 Весь трек" : "🧲 Весь трек: ВКЛ";
            BtnMoveMediaPoint.Content = "🧲 Двигать точку";
            TxtStatus.Text = on
                ? "Перенос массива съёмок выключен."
                : "Режим «Весь трек»: ЛКМ по любой точке съёмки, затем ЛКМ по месту на чертеже — сдвинется вся съёмка объекта.";
        }

        private void BtnCalibrateSatellite_Click(object sender, RoutedEventArgs e)
        {
            if (_calibrateStep > 0)
            {
                _calibrateStep = 0;
                BtnCalibrateSatellite.Content = "Привязать";
                TxtStatus.Text = "Привязка космоснимка отменена.";
                return;
            }
            if (!_project.ShowSatelliteMap)
            {
                _project.ShowSatelliteMap = true;
            // кнопка спутника заменена пунктом «не показывать»
                CadCanvas.InvalidateVisual();
            }
            _calibrateStep = 1;
            BtnCalibrateSatellite.Content = "1) Клик на космосе...";
            TxtStatus.Text = $"Калибровка ({GeoAndRasterEngine.CurrentProvider}): кликните в угол здания на космоснимке.";
        }

        private void BtnIgnoreSimilar_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not AuditIssueAndImprovement item) return;
            var matches = System.Text.RegularExpressions.Regex.Matches(item.ProblemDescription, @"«([^»]+)»")
                .Cast<System.Text.RegularExpressions.Match>()
                .Select(m => m.Groups.Cast<System.Text.RegularExpressions.Group>().ElementAt(1).Value)
                .ToList();

            string key = matches.Count >= 2 ? matches.Last() : (matches.FirstOrDefault() ?? item.Location.Split('(').First().Trim());

            int count = 0;
            foreach (var r in _project.AuditResults)
            {
                if (!r.IsIgnored && (r.ProblemDescription.Contains(key, StringComparison.OrdinalIgnoreCase) || r.Location.Contains(key, StringComparison.OrdinalIgnoreCase)))
                {
                    r.IsIgnored = true;
                    count++;
                }
            }
            ApplyAuditFilter();
            TxtStatus.Text = $"Исключено аналогичных замечаний по «{key}»: {count} шт.";
        }

        private async void BtnLoadFiles_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "Выберите файлы проекта (DWG, DXF, MapInfo MIF/TAB, PDF, Excel, Word)",
                Multiselect = true,
                Filter = "Все файлы (*.*)|*.*|Чертежи и ГИС (*.dwg;*.dxf;*.mif;*.tab)|*.dwg;*.dxf;*.mif;*.tab|Документы PDF (*.pdf)|*.pdf|Таблицы Excel/CSV (*.xlsx;*.csv;*.txt)|*.xlsx;*.xlsm;*.csv;*.txt|Отчёты Word (*.docx)|*.docx"
            };
            if (dlg.ShowDialog() != true) return;

            if (dlg.FileNames.Length == 1 &&
                (Path.GetExtension(dlg.FileNames[0]).Equals(".dxf", StringComparison.OrdinalIgnoreCase) ||
                 Path.GetExtension(dlg.FileNames[0]).Equals(".dwg", StringComparison.OrdinalIgnoreCase)) &&
                _project.CadEntities.Count > 0)
            {
                // A single CAD file opened over an active project is treated as an administrative
                // tablet. Its source CRS is the documented MSK Vladivostok profile; do not ask the
                // operator to guess Yes/No or choose the transform direction.
                BusyOverlay.Visibility = Visibility.Visible;
                OverlayProgressBar.IsIndeterminate = true;
                TxtOverlayTitle.Text = "Открытие планшета МСК Владивосток → МСК-25...";
                TxtOverlayDetail.Text = Path.GetFileName(dlg.FileNames[0]);
                try
                {
                    var result = await Task.Run(() =>
                        AdminTabletsEngine.LoadSingleTabletForProject(dlg.FileNames[0], _project, 250.0));
                    RefreshAllViews();
                    TxtStatus.Text = $"Одиночный планшет: найдено листов {result.MatchedTablets}, добавлено объектов {result.AddedEntities}. {AdminTabletsEngine.LastLoadDiagnostics}";
                    if (result.MatchedTablets == 0 || result.AddedEntities == 0)
                    {
                        MessageBox.Show(
                            AdminTabletsEngine.LastLoadDiagnostics + "\n\nПланшет не добавлен: исходный файл и координаты проекта не изменены.",
                            "Планшет не сопоставлен с активным объектом",
                            MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
                finally
                {
                    BusyOverlay.Visibility = Visibility.Collapsed;
                    OverlayProgressBar.IsIndeterminate = false;
                }
                return;
            }

            await RunImportWithProgressAsync(dlg.FileNames, null);
        }

        private async void BtnLoadFolder_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFolderDialog { Title = "Выберите папку проекта (со всеми томами, DWG, MapInfo, PDF, Excel, Word)" };
            if (dlg.ShowDialog() != true) return;

            string folderPath = dlg.FolderName;

            // Разделяем комплект по объектам: основной, вспомогательные схемы ППР/ОТС, посторонние сооружения
            var clusters = ProjectObjectFilterWindow.BuildClustersFromFolder(folderPath);
            List<string>? selectedFiles = null;

            if (clusters.Count >= 1)
            {
                // Повторный импорт той же папки: подставляем запомненный выбор и не спрашиваем заново.
                // Перевыбрать объекты можно, удерживая Ctrl при нажатии «+ Папка».
                var savedSelection = GetSavedObjectSelection(folderPath);
                bool forceAsk = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;

                if (savedSelection.Count > 0 && !forceAsk)
                {
                    // Сохранённый выбор только предзаполняет галочки — окно показываем всегда,
                    // чтобы перед загрузкой было видно, какой объект и под каким названием берётся в работу.
                    var savedSet = new HashSet<string>(savedSelection, StringComparer.OrdinalIgnoreCase);
                    foreach (var cl in clusters)
                        cl.IsSelected = cl.FilePaths.Any(savedSet.Contains);

                    if (clusters.Any(c => c.IsSelected))
                        TxtStatus.Text = $"Восстановлен предыдущий выбор объектов ({savedSelection.Count} файлов).";
                }

                if (selectedFiles == null)
                {
                    var filterDlg = new ProjectObjectFilterWindow(clusters) { Owner = this };
                    if (filterDlg.ShowDialog() != true) return;

                    selectedFiles = filterDlg.SelectedFiles;
                    SaveObjectSelection(folderPath, selectedFiles);

                    if (!string.IsNullOrWhiteSpace(filterDlg.SelectedMainTitle))
                        _project.ProjectName = filterDlg.SelectedMainTitle;
                    foreach (var warn in filterDlg.UnselectedForeignWarnings)
                    {
                        _project.AuditResults.Add(new AuditIssueAndImprovement
                        {
                            Severity = IssueSeverity.Critical,
                            Category = IssueCategory.NormativesAndText,
                            ProblemDescription = warn,
                            Location = Path.GetFileName(folderPath),
                            NormativeReference = "ГОСТ Р 21.101-2020, ПП РФ № 87",
                            ProposedImprovement = "Убрать документы посторонних объектов из папки комплекта либо разложить их в отдельный каталог.",
                            ActionButtonTitle = "Проверить комплект",
                            ActionCode = "CHECK_FOREIGN_OBJECTS"
                        });
                    }
                }
            }

            _project.ProjectName = Path.GetFileName(folderPath);
            if (!_project.LoadedFolderPaths.Contains(folderPath, StringComparer.OrdinalIgnoreCase))
                _project.LoadedFolderPaths.Add(folderPath);

            if (selectedFiles != null && selectedFiles.Count > 0)
                await RunImportWithProgressAsync(selectedFiles.ToArray(), null, isBulkFolderMode: true);
            else
                await RunImportWithProgressAsync(null, folderPath, isBulkFolderMode: true);
        }

        /// <summary>
        /// Автоподхват всех проиндексированных материалов (планшеты, БПЛА, GoPro 360°, колодцы)
        /// в буфере +300 м вокруг границы открытого объекта — без ручного нажатия кнопок.
        /// </summary>
        private bool _isAutoPopulating;

        private async Task AutoPopulateMatchedMaterialsForProjectAsync()
        {
            if (_isAutoPopulating || _project.CadEntities.Count == 0)
                return;

            _isAutoPopulating = true;
            FieldMediaEngine.CancelScanRequested = false;
            const double matchBufferMeters = 300.0;

            try
            {
                // Сначала мгновенно поднимаем уже сохранённый индекс — как в быстрых релизах:
                // старые GPS-материалы и планшеты показываются сразу, не дожидаясь обхода дисков.
                BusyOverlay.Visibility = Visibility.Visible;
                OverlayProgressBar.IsIndeterminate = true;
                TxtOverlayTitle.Text = "Загрузка сохранённого индекса объекта...";
                TxtOverlayDetail.Text = "Восстановление ранее найденных планшетов, GoPro и полётных данных";
                int cachedMedia = await Task.Run(() =>
                    FieldMediaEngine.LoadCachedIndexForProject(_project));
                SessionBlackBoxLogger.Log("Автоподхват",
                    $"Сохранённый индекс поднят без обхода дисков: GPS-материалов объекта {cachedMedia}; " +
                    $"сессий {FieldMediaEngine.DatabaseSessions.Count}.");
                // Большой экран ожидания нужен только для чтения сохранённого индекса.
                // Подключение уже известных материалов и последующее обновление идут без overlay.
                BusyOverlay.Visibility = Visibility.Collapsed;
                TxtStatus.Text = "Сохранённый индекс объекта загружен. Подключение найденных материалов…";
                // Не ждём построения каталога планшетов: уже известные GPS-материалы
                // немедленно появляются на плане, пока следующие этапы работают в фоне.
                RefreshAllViews();
                CadCanvas?.InvalidateVisual();
                RefreshMediaFoldersSidebar();

                if (FieldMediaEngine.CancelScanRequested)
                {
                    TxtStatus.Text = "Автопоиск остановлен. Уже сохранённый индекс и найденные материалы сохранены.";
                    return;
                }

                // Планшеты из кэшированного индекса подключаются до фонового обновления.
                // Поэтому ручной запуск поиска данных для их отображения не требуется.
                var cachedTabletStats = await Task.Run(() =>
                {
                    var indexedTabletFiles = FieldMediaEngine.GetIndexedAdminTabletDxfs();
                    if (indexedTabletFiles.Count > 0)
                    {
                        var indexedPaths = new HashSet<string>(indexedTabletFiles, StringComparer.OrdinalIgnoreCase);
                        var catalogPaths = new HashSet<string>(
                            AdminTabletsEngine.CurrentCatalog?.Entries.Select(e => e.FilePath) ?? Enumerable.Empty<string>(),
                            StringComparer.OrdinalIgnoreCase);
                        if (AdminTabletsEngine.CurrentCatalog == null || !indexedPaths.SetEquals(catalogPaths) ||
                            AdminTabletsEngine.CurrentCatalog.Entries.Any(e => !e.IsMskVladivostok || e.BoundsAreRawCoordinates))
                            AdminTabletsEngine.BuildCatalogFromFiles(indexedTabletFiles, null);
                    }
                    TabletAndArchiveIndexEngine.RefreshUnifiedTabletBankFromAdminCatalog();
                    if (FieldMediaEngine.CancelScanRequested) return (MatchedTablets: 0, AddedEntities: 0);
                    return AdminTabletsEngine.LoadMatchingTabletsForProject(_project, matchBufferMeters, null);
                });

                // Восстанавливаем общий переключатель по сохранённому выбору отдельных планшетов.
                SyncAdminTabletVisibilityToggle();
                RefreshAllViews();
                CadCanvas?.InvalidateVisual();
                RefreshMediaFoldersSidebar();

                if (FieldMediaEngine.CancelScanRequested)
                {
                    TxtStatus.Text = "Автопоиск остановлен. Уже подключённые материалы сохранены.";
                    return;
                }

                // Подключаем снимок уже найденных материалов без отдельного большого окна.
                // Длительное обновление индекса будет показано компактным индикатором в строке состояния.
                var stats = await Task.Run(() =>
                {
                    if (FieldMediaEngine.CancelScanRequested)
                        return (Tablets: 0, Added: 0, Media: FieldMediaEngine.LoadedMedia.Count + FieldMediaEngine.LoadedWellVideos.Count,
                            Panos: 0, Wells: FieldMediaEngine.LoadedWellVideos.Count, ArchivedDxf: 0);

                    // 1. Городские планшеты из индекса (МСК Владивосток → МСК-25, поиск с буфером +300 м)
                    var indexedTabletFiles = FieldMediaEngine.GetIndexedAdminTabletDxfs();
                    if (indexedTabletFiles.Count > 0)
                    {
                        var indexedPaths = new HashSet<string>(indexedTabletFiles, StringComparer.OrdinalIgnoreCase);
                        var catalogPaths = new HashSet<string>(
                            AdminTabletsEngine.CurrentCatalog?.Entries.Select(e => e.FilePath) ?? Enumerable.Empty<string>(),
                            StringComparer.OrdinalIgnoreCase);
                        if (AdminTabletsEngine.CurrentCatalog == null || !indexedPaths.SetEquals(catalogPaths) || AdminTabletsEngine.CurrentCatalog.Entries.Any(e => !e.IsMskVladivostok || e.BoundsAreRawCoordinates))
                            AdminTabletsEngine.BuildCatalogFromFiles(indexedTabletFiles, null);
                    }

                    TabletAndArchiveIndexEngine.RefreshUnifiedTabletBankFromAdminCatalog();
                    var tablets = AdminTabletsEngine.LoadMatchingTabletsForProject(_project, matchBufferMeters, null);
                    if (FieldMediaEngine.CancelScanRequested)
                        return (Tablets: tablets.MatchedTablets, Added: tablets.AddedEntities,
                            Media: FieldMediaEngine.LoadedMedia.Count + FieldMediaEngine.LoadedWellVideos.Count,
                            Panos: 0, Wells: FieldMediaEngine.LoadedWellVideos.Count, ArchivedDxf: 0);

                    // Индекс уже обновлён перед подбором; здесь используем только снимок материалов текущего объекта.
                    int mediaCount = FieldMediaEngine.LoadedMedia.Count + FieldMediaEngine.LoadedWellVideos.Count;

                    // 3. Архивные полевые DXF/DWG по району объекта (добавляются выключенными)
                    int archivedDxf = FieldMediaEngine.CancelScanRequested
                        ? 0
                        : FieldMediaEngine.LoadArchivedDxfNearProject(_project, 100.0);
                    if (FieldMediaEngine.CancelScanRequested)
                        return (Tablets: tablets.MatchedTablets, Added: tablets.AddedEntities,
                            Media: mediaCount, Panos: 0, Wells: FieldMediaEngine.LoadedWellVideos.Count, ArchivedDxf: archivedDxf);

                    // Автоматически импортируем не весь глобальный no-GPS каталог, а только
                    // сессии, связанные с текущей областью: по GPS-кадрам, центру сессии или имени объекта.
                    var matchedGroundFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var m in FieldMediaEngine.LoadedMedia
                        .Where(m => m.HasCoordinates && GroundMediaEngine.LooksLikeGroundMedia(m) && File.Exists(m.FilePath)))
                    {
                        string dir = Path.GetDirectoryName(m.FilePath) ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(dir)) matchedGroundFolders.Add(dir);
                    }
                    foreach (var w in FieldMediaEngine.LoadedWellVideos.Where(w => File.Exists(w.FilePath)))
                    {
                        string dir = Path.GetDirectoryName(w.FilePath) ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(dir)) matchedGroundFolders.Add(dir);
                    }

                    var mediaExtentEntities = _project.CadEntities.Where(entity =>
                        entity.IsVisible && !entity.LayerName.StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase)).ToList();
                    int totalCadPoints = mediaExtentEntities.Sum(entity => entity.Points.Count);
                    int sampleStride = Math.Max(1, totalCadPoints / 20000);
                    var projectMediaPoints = new List<(double X, double Y)>(Math.Min(totalCadPoints, 20000));
                    int sampledCadPointIndex = 0;
                    foreach (var entity in mediaExtentEntities)
                    {
                        foreach (var point in entity.Points)
                        {
                            if (sampledCadPointIndex++ % sampleStride != 0) continue;
                            if (!double.IsFinite(point.X) || !double.IsFinite(point.Y) ||
                                Math.Abs(point.X) <= 100 || Math.Abs(point.Y) <= 100) continue;
                            projectMediaPoints.Add((point.X, point.Y));
                        }
                    }
                    if (projectMediaPoints.Count >= 2)
                    {
                        var xs = projectMediaPoints.Select(p => p.X).OrderBy(x => x).ToList();
                        var ys = projectMediaPoints.Select(p => p.Y).OrderBy(y => y).ToList();
                        int lo = Math.Max(0, (int)(xs.Count * 0.05));
                        int hi = Math.Min(xs.Count - 1, (int)(xs.Count * 0.95));
                        double minE = xs[lo] - 100.0, maxE = xs[hi] + 100.0;
                        double minN = ys[lo] - 100.0, maxN = ys[hi] + 100.0;
                        var mediaShift = FieldMediaEngine.GpsOffsetMsk25;
                        foreach (var db in FieldMediaEngine.DatabaseSessions)
                        {
                            if (db.GroundPhotosCount < 1 && db.VideoFiles.Count < 1) continue;
                            double sessionE = db.CenterE + mediaShift.ShiftE;
                            double sessionN = db.CenterN + mediaShift.ShiftN;
                            if (!double.IsFinite(sessionE) || !double.IsFinite(sessionN) ||
                                Math.Abs(sessionE) < 1000 || Math.Abs(sessionN) < 1000) continue;
                            if (sessionE < minE || sessionE > maxE || sessionN < minN || sessionN > maxN) continue;
                            if (!string.IsNullOrWhiteSpace(db.FolderPath) && Directory.Exists(db.FolderPath))
                                matchedGroundFolders.Add(db.FolderPath);
                        }
                    }

                    // No-GPS папки не подхватываются автоматически к объекту.
                    // Их открывают вручную в отдельном модуле GoPro/Insta360.
                    // Если GPS-кадры из папки найдены выше, весь каталог передаётся GroundMediaEngine
                    // вместе с GPX/CSV/GPMF для временной интерполяции интервальных кадров.

                    int panos = 0;
                    if (matchedGroundFolders.Count > 0)
                    {
                        // Передаём каталоги сессий, чтобы вместе с кадрами подхватить парные GPX/CSV.
                        var gRes = GroundMediaEngine.ImportFilesAndFolders(matchedGroundFolders, _project, null, respectCancellation: true, onlyIndexedGpsVideos: true);
                        panos = gRes.PanoramasAdded + gRes.RegularPhotosAdded;
                    }
                    else
                    {
                        GroundMediaEngine.RefreshMsk25AndStationing(_project);
                    }

                    return (
                        Tablets: tablets.MatchedTablets,
                        Added: tablets.AddedEntities,
                        Media: mediaCount,
                        Panos: panos,
                        Wells: FieldMediaEngine.LoadedWellVideos.Count,
                        ArchivedDxf: archivedDxf
                    );
                });

                if (FieldMediaEngine.CancelScanRequested)
                {
                    RefreshAllViews();
                    CadCanvas?.InvalidateVisual();
                    TxtStatus.Text = "Поиск остановлен. Уже найденные и сохранённые материалы оставлены в проекте.";
                    return;
                }

                // Найденные планшеты остаются выключенными, пока пользователь сам их не выберет.
                // Сам факт автоматического обнаружения не меняет сохранённые настройки видимости.
                RefreshAllViews();
                CadCanvas?.InvalidateVisual();

                TxtStatus.Text = "Материалы объекта подключены. Идёт фоновый поиск новых и изменённых данных…";
                if (TxtBackgroundSearch != null)
                    TxtBackgroundSearch.Visibility = Visibility.Visible;

                // Сначала показываем все уже проиндексированные данные. Любой новый обход дисков
                // выполняется только после явного согласия пользователя.
                var scanApproval = MessageBox.Show(this,
                    "Сохранённый индекс объекта уже подключён.\n\n" +
                    "Выполнить дополнительный поиск новых и изменённых материалов на локальных дисках C:, D:, E: и F:?\n" +
                    "Поиск может занять время и добавить новые записи в общую базу съёмок.\n\n" +
                    "Без подтверждения никаких новых папок и файлов программа искать не будет.",
                    "Разрешение на дополнительный поиск",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question,
                    MessageBoxResult.No);
                bool scanApproved = scanApproval == MessageBoxResult.Yes;
                SessionBlackBoxLogger.Log("Подтверждение действий",
                    scanApproved
                        ? "Пользователь разрешил дополнительный инкрементальный поиск после открытия объекта."
                        : "Пользователь отказал в дополнительном поиске; обход дисков не запускался.");
                if (!scanApproved)
                {
                    if (TxtBackgroundSearch != null)
                        TxtBackgroundSearch.Visibility = Visibility.Collapsed;
                    TxtStatus.Text = "Подключён сохранённый индекс. Дополнительный поиск не запускался (нет разрешения).";
                    return;
                }

                // Только после Yes выполняется инкрементальный поиск новых/изменённых данных.
                var backgroundProject = _project;
                _ = Task.Run(() => FieldMediaEngine.AutoScanAllDrivesAndMatchProject(
                        backgroundProject, forceFullRescan: false, progress: null, preserveCancellation: true))
                    .ContinueWith(scanTask =>
                    {
                        if (scanTask.IsFaulted)
                        {
                            DesignLog("Фоновое обновление индекса: " +
                                (scanTask.Exception?.GetBaseException().Message ?? "неизвестная ошибка"));
                            Dispatcher.BeginInvoke(new Action(() =>
                            {
                                if (TxtBackgroundSearch != null)
                                    TxtBackgroundSearch.Visibility = Visibility.Collapsed;
                                TxtStatus.Text = "Фоновый поиск не завершён. Подробности записаны в диагностику.";
                            }));
                            return;
                        }
                        if (scanTask.IsCanceled || FieldMediaEngine.CancelScanRequested)
                        {
                            Dispatcher.BeginInvoke(new Action(() =>
                            {
                                if (TxtBackgroundSearch != null)
                                    TxtBackgroundSearch.Visibility = Visibility.Collapsed;
                                TxtStatus.Text = "Фоновый поиск остановлен.";
                            }));
                            return;
                        }

                        Dispatcher.BeginInvoke(new Action(async () =>
                        {
                            try
                            {
                                // Появившиеся в фоне планшеты также подключаются автоматически.
                                var refreshedTablets = await Task.Run(() =>
                                {
                                    var files = FieldMediaEngine.GetIndexedAdminTabletDxfs();
                                    if (files.Count > 0)
                                    {
                                        var fileSet = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
                                        var catalogSet = new HashSet<string>(
                                            AdminTabletsEngine.CurrentCatalog?.Entries.Select(e => e.FilePath)
                                                ?? Enumerable.Empty<string>(),
                                            StringComparer.OrdinalIgnoreCase);
                                        if (AdminTabletsEngine.CurrentCatalog == null ||
                                            !fileSet.SetEquals(catalogSet) ||
                                            AdminTabletsEngine.CurrentCatalog.Entries.Any(e =>
                                                !e.IsMskVladivostok || e.BoundsAreRawCoordinates))
                                            AdminTabletsEngine.BuildCatalogFromFiles(files, null);
                                    }
                                    TabletAndArchiveIndexEngine.RefreshUnifiedTabletBankFromAdminCatalog();
                                    return AdminTabletsEngine.LoadMatchingTabletsForProject(
                                        backgroundProject, matchBufferMeters, null);
                                });

                                // Новые планшеты добавляются выключенными; ранее выбранные сохраняют видимость.
                                RefreshAllViews();
                                CadCanvas?.InvalidateVisual();
                                RefreshMediaFoldersSidebar();
                                if (TxtBackgroundSearch != null)
                                    TxtBackgroundSearch.Visibility = Visibility.Collapsed;
                                TxtStatus.Text = "Фоновый поиск завершён. Данные объекта обновлены.";
                            }
                            catch (Exception refreshEx)
                            {
                                DesignLog("Подключение новых материалов из фонового индекса: " + refreshEx.Message);
                                if (TxtBackgroundSearch != null)
                                    TxtBackgroundSearch.Visibility = Visibility.Collapsed;
                                TxtStatus.Text = "Фоновый поиск завершился с ошибкой. Подробности записаны в диагностику.";
                            }
                        }));
                    }, TaskScheduler.Default);
            }
            catch (Exception ex)
            {
                DesignLog($"Автоподхват материалов: {ex.Message}");
                if (TxtBackgroundSearch != null)
                    TxtBackgroundSearch.Visibility = Visibility.Collapsed;
            }
            finally
            {
                BusyOverlay.Visibility = Visibility.Collapsed;
                OverlayProgressBar.IsIndeterminate = false;
                _isAutoPopulating = false;
            }
        }

        private async Task RunImportWithProgressAsync(string[]? files, string? folderPath, bool isBulkFolderMode = false)
        {
            SyncProjectSettings();
            BusyOverlay.Visibility = Visibility.Visible;
            OverlayProgressBar.IsIndeterminate = true;
            TxtOverlayTitle.Text = "Загрузка, отсев дублей и сшивка данных проекта...";
            TxtOverlayDetail.Text = "Сканирование файлов...";

            var progress = new Progress<(int Current, int Total, string FileName)>(p =>
            {
                OverlayProgressBar.IsIndeterminate = false;
                OverlayProgressBar.Maximum = Math.Max(1, p.Total);
                OverlayProgressBar.Value = p.Current;
                TxtOverlayTitle.Text = $"Обработка: {p.Current} из {p.Total}";
                TxtOverlayDetail.Text = p.FileName;
                TxtStatus.Text = $"Загрузка ({p.Current}/{p.Total}): {p.FileName}";
            });

            ForeignCadClusterPlan? foreignPlan = null;

            await Task.Run(() =>
            {
                if (!string.IsNullOrEmpty(folderPath))
                    UniversalFileImporter.ImportFolder(folderPath, _project, progress);
                else if (files != null)
                    UniversalFileImporter.ImportFiles(files, _project, progress, isBulkFolderImport: isBulkFolderMode);

                // Если есть геодезические координаты МСК-25, вычищаем остатки локальных бумажных рамок
                bool hasMsk = _project.CadEntities.Any(en => !IsLocalPaperSpaceEntity(en));
                if (hasMsk)
                    _project.CadEntities.RemoveAll(IsLocalPaperSpaceEntity);

                // Ищем посторонние кластеры; удаление — только после подтверждения пользователем
                foreignPlan = PlanForeignCadClusterRemoval(_project);

                _project.RebuildLayerStatesFromEntities();
            });

            BusyOverlay.Visibility = Visibility.Collapsed;

            // Подтверждение удаления постороннего объекта — никогда не режем геометрию молча
            if (foreignPlan != null && foreignPlan.DoomedIslands > 0)
            {
                var answer = MessageBox.Show(
                    $"Обнаружен удалённый посторонний участок за пределами объекта.\n\n" +
                    $"Островов всего: {foreignPlan.IslandsTotal}, из них посторонних: {foreignPlan.DoomedIslands} " +
                    $"(объектов: {foreignPlan.DoomedEntities}). Основной объект: {foreignPlan.MainIslandEntities} объектов.\n\n" +
                    "Исключить посторонний участок со схемы и из расчётов?",
                    "Посторонний объект в комплекте",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                if (answer == MessageBoxResult.Yes)
                {
                    ApplyForeignCadClusterRemoval(_project, foreignPlan);
                    _project.RebuildLayerStatesFromEntities();
                    RefreshAllViews();
                }
                else
                {
                    ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Фильтр объектов", "Пользователь отказался удалять посторонний кластер — геометрия оставлена без изменений.");
                }
            }

            ProjectVolumeDataExtractor.PopulateProjectTablesFromReports(_project);

            if (MainTabs != null) MainTabs.SelectedIndex = 0;
            FitPlanToScreen(includeOrtho: true);
            RefreshAllViews();

            TxtStatus.Text = $"Загружено без дублей: {_project.SourceFiles.Count} файлов. Объектов на схеме: {_project.CadEntities.Count}.";
            ExpertNormCAD.Core.UiSound.PlayDone();
            SetNextStep("нажмите «Аудит» для проверки сетей, ПОС/ОДД и нормативов или «📄 Отчёт».");
            UiSpotlightHighlighter.Highlight(BtnRunAudit);
            UiSpotlightHighlighter.Highlight(BtnExportWord);

            // Папка или комплект — подтягиваем всё по границе.
            // Один файл — тоже подтягиваем архив по району, но включённым оставляем только открытый файл.
            bool isSingleFileOnly = string.IsNullOrEmpty(folderPath) && files != null && files.Length == 1;
            var primaryFileNames = new HashSet<string>(
                (files ?? Array.Empty<string>()).Where(File.Exists).Select(Path.GetFileName)!,
                StringComparer.OrdinalIgnoreCase);

            // Автоматически индексируем доступные источники и подхватываем материалы,
            // пространственно относящиеся к открытому объекту.
            var sourcePathsBeforeAutoAttach = new HashSet<string>(
                _project.SourceFiles.Select(source => source.FilePath), StringComparer.OrdinalIgnoreCase);
            await AutoPopulateMatchedMaterialsForProjectAsync();
            var autoMatchedSourceNames = new HashSet<string>(
                _project.SourceFiles
                    .Where(source => !sourcePathsBeforeAutoAttach.Contains(source.FilePath))
                    .Select(source => Path.GetFileName(source.FilePath)),
                StringComparer.OrdinalIgnoreCase);

            if (isSingleFileOnly && primaryFileNames.Count > 0)
            {
                foreach (var ent in _project.CadEntities.ToArray())
                {
                    bool isPrimary = !string.IsNullOrWhiteSpace(ent.SourceFileName) &&
                                     primaryFileNames.Contains(Path.GetFileName(ent.SourceFileName));
                    bool isTablet = ent.LayerName?.StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase) == true;
                    bool isMatchedSurvey = !string.IsNullOrWhiteSpace(ent.SourceFileName) &&
                                           autoMatchedSourceNames.Contains(Path.GetFileName(ent.SourceFileName));
                    // Keep project-matched field surveys visible together with the primary drawing.
                    if (!isPrimary && !isTablet && !isMatchedSurvey) ent.IsVisible = false;
                }

                foreach (var lbl in _project.TextLabels)
                {
                    bool isPrimary = !string.IsNullOrWhiteSpace(lbl.SourceFile) &&
                                     primaryFileNames.Contains(Path.GetFileName(lbl.SourceFile));
                    bool isMatchedSurvey = !string.IsNullOrWhiteSpace(lbl.SourceFile) &&
                                           autoMatchedSourceNames.Contains(Path.GetFileName(lbl.SourceFile));
                    if (!isPrimary && !isMatchedSurvey) lbl.IsVisible = false;
                }

                RefreshAllViews();
                CadCanvas.InvalidateVisual();
                int tabletSources = _project.SourceFiles.Count(s =>
                    string.Equals(s.DetectedDiscipline, "Планшет", StringComparison.OrdinalIgnoreCase) && s.IsIncluded);
                TxtStatus.Text = $"Открыт файл: {Path.GetFileName(files![0])} (планшеты: {tabletSources}; дополнительно подключено исходных съёмок: {autoMatchedSourceNames.Count}).";
            }
        }


        private async void BtnRunAudit_Click(object sender, RoutedEventArgs e)
        {
            SyncProjectSettings();
            BusyOverlay.Visibility = Visibility.Visible;
            OverlayProgressBar.IsIndeterminate = true;
            TxtOverlayTitle.Text = "Выполняется единый аудит...";
            TxtOverlayDetail.Text = "Сверка сетей, ИГИ, смет и актуальных нормативов...";

            ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Аудит", "Старт единого аудита");

            await Task.Run(() =>
            {
                // Топологическая сборка сетей и осей трасс — только перед инженерным аудитом
                UniversalFileImporter.StitchCadSegments(_project);
                ProjectAuditEngine.RunFullAudit(_project, _normDb);
            });

            ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Аудит",
                $"Проверки завершены, замечаний: {_project.AuditResults.Count}");

            BusyOverlay.Visibility = Visibility.Collapsed;
            _auditPageIndex = 0;
            RefreshAllViews();
            UiSpotlightHighlighter.Highlight(BtnExportWord, "Аудит выполнен! Нажмите «📄 Отчёт» для выгрузки ведомости со Светофором или «🗂 Блоки проекта»", TxtNextStep);
            TxtStatus.Text = $"Единый аудит завершён. Найдено замечаний: {_project.AuditResults.Count}.";
            ExpertNormCAD.Core.UiSound.PlayDone();
            SetNextStep("просмотрите замечания аудита и устраните критические до выгрузки комплекта.");
        }

        private async void BtnOptimize90_Click(object sender, RoutedEventArgs e)
        {
            BusyOverlay.Visibility = Visibility.Visible;
            OverlayProgressBar.IsIndeterminate = true;
            TxtOverlayTitle.Text = "Построение обходов 90° по ГОСТ...";
            TxtOverlayDetail.Text = "Поиск пересечений инженерных сетей с дорогами и расстановка колодцев...";

            var result = await Task.Run(() =>
            {
                var built = GostNetworkRouter.BuildOptimizedOrthogonalRoutes(_project, 3.5);
                ProjectAuditEngine.RunFullAudit(_project, _normDb);
                return built;
            });

            BusyOverlay.Visibility = Visibility.Collapsed;
            RefreshAllViews();

            if (result.BuiltCount > 0)
            {
                _highlightedTargetPoint = (result.FirstRouteX, result.FirstRouteY);
                var (sx, sy) = GetDpiScale();
                double wPx = CadCanvas.ActualWidth * sx;
                double hPx = CadCanvas.ActualHeight * sy;
                if (wPx > 0 && hPx > 0)
                {
                    _zoom = Math.Max(_zoom, 6.0f);
                    _panX = (float)(wPx * 0.5 - result.FirstRouteX * _zoom);
                    _panY = (float)(hPx * 0.5 + result.FirstRouteY * _zoom);
                }
                CadCanvas.InvalidateVisual();
                TxtStatus.Text = $"Построено трасс 90° по ГОСТ: {result.BuiltCount}. Камера наведена на первый узел.";
            }
            else
            {
                TxtStatus.Text = "Не найдено пересечений инженерных сетей с дорогами, требующих перетрассировки под 90°.";
            }

        }

        private async void BtnUpdateNorms_Click(object sender, RoutedEventArgs e)
        {
           
            TxtStatus.Text = "Актуализация нормативов и реестра подразделений/руководителей...";
            var res = await NormativeDatabaseManager.UpdateFromNetworkAsync(_normDb);
            RefreshDatabaseGrids();
          
            TxtStatus.Text = res.Message;
            MessageBox.Show(res.Message, "Актуализация базы ExpertNormCAD");
        }

        private void BtnFullScreenMap_Click(object sender, RoutedEventArgs e)
        {
            _isMapFullScreen = !_isMapFullScreen;
            TopHeaderRow.Height = _isMapFullScreen ? new GridLength(0) : GridLength.Auto;
            if (_isMapFullScreen)
            {
                LeftPanelCol.Width = new GridLength(0);
                LeftPanelSplitterCol.Width = new GridLength(0);
                RightPanelCol.Width = new GridLength(0);
                RightPanelSplitterCol.Width = new GridLength(0);
                LeftPanelSplitter.Visibility = Visibility.Collapsed;
                RightPanelSplitter.Visibility = Visibility.Collapsed;
            }
            else ApplyWorkspacePanelState();
            BtnFullScreenMap.Content = _isMapFullScreen ? "↙" : "⛶";
            CadCanvas.InvalidateVisual();
        }

        private void BtnToggleLayers_Click(object sender, RoutedEventArgs e)
        {
            LayersPanel.Visibility = LayersPanel.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        }

        private void LayerCheckBox_Changed(object sender, RoutedEventArgs e) => CadCanvas.InvalidateVisual();
        private void ChkShowAdminTablets_Changed(object sender, RoutedEventArgs e) => CadCanvas?.InvalidateVisual();

        private void BtnToggle3D_Click(object sender, RoutedEventArgs e)
        {
            // Запоминаем мировую точку под центром экрана до переключения,
            // чтобы после смены проекции она осталась в центре и план «не улетал».
            var (dpiX, dpiY) = GetDpiScale();
            double cx = CadCanvas.ActualWidth * dpiX * 0.5;
            double cy = CadCanvas.ActualHeight * dpiY * 0.5;
            double wcx = (cx - _panX) / Math.Max(0.01, _zoom);
            double wcy = -(cy - _panY) / Math.Max(0.01, _zoom);

            _project.Is3DViewMode = !_project.Is3DViewMode;
            BtnToggle3D.Content = _project.Is3DViewMode ? "3D: ВКЛ" : "3D: ВЫКЛ";
            Toolbar3D.Visibility = _project.Is3DViewMode ? Visibility.Visible : Visibility.Collapsed;
            OrbitGizmoOverlay.Visibility = _project.Is3DViewMode ? Visibility.Visible : Visibility.Collapsed;
            OrbitGizmoOverlay.InvalidateVisual();

            double zc = _project.Is3DViewMode ? (SampleTerrainGridZ(wcx, wcy) - _baseElevationZ) : 0.0;
            var (px, py) = _project.Is3DViewMode
                ? GeoAndRasterEngine.ProjectPoint3D(wcx, wcy, zc, _sceneCenterX, _sceneCenterY, _yaw3D, _pitch3D, _project.VerticalExaggeration3D)
                : (wcx, wcy);

            _panX = (float)(cx - px * _zoom);
            _panY = (float)(cy + py * _zoom);

            CadCanvas.InvalidateVisual();
        }

        /// <summary>Режим 3D-вида: всё вместе, только ЦММ/ортофото, только чертёж.</summary>
        private void Btn3DViewMode_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string mode)
            {
                _view3DMode = mode;
                bool hasDtm = _projectSurfaceModel.DtmTin != null || _projectSurfaceModel.DtmRaster != null ||
                              _terrainResult?.Surface != null;
                bool hasDsm = _projectSurfaceModel.DsmTin != null || _projectSurfaceModel.DsmRaster != null;
                TxtStatus.Text = mode switch
                {
                    "Surface" when !hasDtm && !hasDsm =>
                        "Режим ЦММ выбран, но поверхность ещё не построена. Откройте «DSM / DTM», выполните «Автокласс по слоям», проверьте Ground и нажмите «Построить DSM / DTM».",
                    "Surface" => $"3D: только ЦММ и ортофотоплан. DTM: {(hasDtm ? "есть" : "нет")}; DSM: {(hasDsm ? "есть" : "нет")}.",
                    "Plan" => "3D: только чертёж DXF/DWG.",
                    _ => "3D: полная модель — рельеф, ортофото, сети и здания."
                };
                CadCanvas.InvalidateVisual();
            }
        }

        private void Btn3DTop_Click(object sender, RoutedEventArgs e) { _yaw3D = 0; _pitch3D = 0; CadCanvas.InvalidateVisual(); OrbitGizmoOverlay?.InvalidateVisual(); }
        private void Btn3DOrbit_Click(object sender, RoutedEventArgs e)
        {
            _yaw3D = 35;
            _pitch3D = 55;
            TxtStatus.Text = "3D Orbit: обзорный ракурс включён. Перетаскивайте отдельный индикатор ORBIT в правой верхней части карты; также доступно вращение средней/правой кнопкой мыши.";
            CadCanvas.InvalidateVisual();
            OrbitGizmoOverlay?.InvalidateVisual();
        }
        private void Btn3DIsoSW_Click(object sender, RoutedEventArgs e) { _yaw3D = 35; _pitch3D = 55; CadCanvas.InvalidateVisual(); OrbitGizmoOverlay?.InvalidateVisual(); }
        private void Btn3DIsoSE_Click(object sender, RoutedEventArgs e) { _yaw3D = -35; _pitch3D = 55; CadCanvas.InvalidateVisual(); OrbitGizmoOverlay?.InvalidateVisual(); }
        private void Btn3DSide_Click(object sender, RoutedEventArgs e) { _yaw3D = 0; _pitch3D = 82; CadCanvas.InvalidateVisual(); OrbitGizmoOverlay?.InvalidateVisual(); }

        private void Cmb3DZScale_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (Cmb3DZScale?.SelectedItem is ComboBoxItem item &&
                item.Tag is string tag &&
                double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out double z) &&
                z > 0)
            {
                _project.VerticalExaggeration3D = z;
                CadCanvas?.InvalidateVisual();
                OrbitGizmoOverlay?.InvalidateVisual();
                if (TxtStatus != null)
                    TxtStatus.Text = $"Вертикальное преувеличение рельефа: Z × {z.ToString("0.##", CultureInfo.InvariantCulture)}.";
            }
        }

        private void Btn3DZScale_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string s && double.TryParse(s, out double z))
            {
                _project.VerticalExaggeration3D = z;
                CadCanvas.InvalidateVisual();
            }
        }

        private void CmbSatelliteProvider_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbSatelliteProvider.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
                Enum.TryParse<SatelliteProvider>(tag, out var provider))
            {
                GeoAndRasterEngine.CurrentProvider = provider;

                // «— не показывать —» гасит подложку сразу в обоих окнах
                GeoAndRasterEngine.IsSatelliteEnabled = !string.Equals(tag, "None", StringComparison.OrdinalIgnoreCase);

                Invalidate3DTerrainTexture();
                if (CadCanvas != null)
                    CadCanvas.InvalidateVisual();
            }
        }
private async void BtnSearchPlanetary_Click(object sender, RoutedEventArgs e)
        {
            var options = new PlanetarySearchOptionsWindow { Owner = this };
            if (options.ShowDialog() != true) return;

            var sourcePoints = _project.ProjectBoundaryPolygon.Count >= 3
                ? _project.ProjectBoundaryPolygon.ToList()
                : _project.CadEntities.SelectMany(entity => entity.Points).ToList();
            if (sourcePoints.Count < 3)
            {
                MessageBox.Show(this, "Сначала задайте границу проекта или загрузите CAD-геометрию. По ней будет рассчитана область поиска снимков.",
                    "Planetary Computer", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            double minE = sourcePoints.Min(p => p.X), maxE = sourcePoints.Max(p => p.X);
            double minN = sourcePoints.Min(p => p.Y), maxN = sourcePoints.Max(p => p.Y);
            // Ручные сдвиги подложки относятся только к совмещению растра,
            // а не к координатам проекта для STAC-поиска. Компенсируем их перед
            // обратным преобразованием, чтобы bbox не зависел от выбранного провайдера.
            var providerShift = GeoAndRasterEngine.GetCurrentProviderShift();
            double correctionE = GeoAndRasterEngine.MskParams.UserShiftE + providerShift.ShiftE;
            double correctionN = GeoAndRasterEngine.MskParams.UserShiftN + providerShift.ShiftN;
            var corners = new[]
            {
                GeoAndRasterEngine.Msk25ToWgs84(minE + correctionE, minN + correctionN),
                GeoAndRasterEngine.Msk25ToWgs84(minE + correctionE, maxN + correctionN),
                GeoAndRasterEngine.Msk25ToWgs84(maxE + correctionE, minN + correctionN),
                GeoAndRasterEngine.Msk25ToWgs84(maxE + correctionE, maxN + correctionN)
            };
            double west = corners.Min(p => p.Lon), east = corners.Max(p => p.Lon);
            double south = corners.Min(p => p.Lat), north = corners.Max(p => p.Lat);

            try
            {
                BusyOverlay.Visibility = Visibility.Visible;
                OverlayProgressBar.IsIndeterminate = true;
                TxtOverlayTitle.Text = "Поиск Sentinel-2 и сборка мозаики...";
                TxtOverlayDetail.Text = $"WGS-84: {west:F5}, {south:F5} — {east:F5}, {north:F5}";
                var result = await PlanetaryComputerSearchEngine.SearchAndRegisterAsync(
                    west, south, east, north, options.FromDate, options.ToDate, options.MaxCloudCover);

                AppSettingsManager.Current.PlanetaryComputerTileUrlTemplate = result.TileTemplate;
                AppSettingsManager.Save();
                GeoAndRasterEngine.CurrentProvider = SatelliteProvider.PlanetaryComputer;
                GeoAndRasterEngine.IsSatelliteEnabled = true;
                foreach (var item in CmbSatelliteProvider.Items)
                    if (item is ComboBoxItem combo && string.Equals(combo.Tag as string, "PlanetaryComputer", StringComparison.Ordinal))
                    { CmbSatelliteProvider.SelectedItem = combo; break; }
                Invalidate3DTerrainTexture();
                CadCanvas?.InvalidateVisual();
                TxtStatus.Text = $"Planetary Computer: найдено сцен Sentinel-2 — {result.MatchingScenes}; мозаика подключена.";
                string preview = string.Join(Environment.NewLine, result.Scenes.Take(5).Select(s =>
                    $"{s.Acquired?.ToString("yyyy-MM-dd") ?? "дата неизвестна"} | облачность {s.CloudCover?.ToString("F1") ?? "—"}% | {s.Id}"));
                MessageBox.Show(this,
                    $"Найдено сцен: {result.MatchingScenes}. Мозаика автоматически зарегистрирована и подключена как подложка.\n\nПервые сцены:\n{preview}",
                    "Sentinel-2 подключён", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Не удалось получить снимки Planetary Computer",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                TxtStatus.Text = "Planetary Computer: поиск/регистрация не завершились.";
            }
            finally
            {
                BusyOverlay.Visibility = Visibility.Collapsed;
            }
        }

        private void BtnLoadOrtho_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog { Title = "Выберите файл ортофотоплана (.Tif / .Tiff / .Jpg / .Png)", Filter = "Все файлы|*.*" };
            if (dlg.ShowDialog() == true)
            {
                BusyOverlay.Visibility = Visibility.Visible;
                OverlayProgressBar.IsIndeterminate = true;
                TxtOverlayTitle.Text = "Загрузка ортофотоплана...";
                TxtOverlayDetail.Text = Path.GetFileName(dlg.FileName);
                var ortho = GeoAndRasterEngine.LoadOrthophotoWithWorldFile(dlg.FileName);
                BusyOverlay.Visibility = Visibility.Collapsed;
                if (ortho != null)
                {
                    _project.Orthophotos.Add(ortho);
                    RefreshOrthophotoLayersList();
                    Invalidate3DTerrainTexture();
                    FitPlanToScreen(includeOrtho: true);
                    TxtStatus.Text = $"Ортофотоплан «{ortho.Name}» загружен.";
                    CadCanvas.InvalidateVisual();
                }
            }
        }

        private void ShowEntityBanner(CadPolylineEntity ent)
        {
            double length = 0;
            for (int i = 0; i < ent.Points.Count - 1; i++)
                length += Hypot2D(ent.Points[i + 1].X - ent.Points[i].X, ent.Points[i + 1].Y - ent.Points[i].Y);

            double depth = GetEntityDepthMeters(ent);
            string source = string.IsNullOrWhiteSpace(ent.SourceFileName) ? "не указан" : ent.SourceFileName;
            string handle = string.IsNullOrWhiteSpace(ent.HandleId) ? "не указан" : ent.HandleId;
            string block = string.IsNullOrWhiteSpace(ent.BlockName) ? "не указан" : ent.BlockName;
            string semantics = string.IsNullOrWhiteSpace(ent.FieldSemantics) ? "не заданы" : ent.FieldSemantics;
            string material = string.IsNullOrWhiteSpace(ent.Material) ? "не указан" : ent.Material;
            string holder = string.IsNullOrWhiteSpace(ent.BalanceHolder) ? "не указан" : ent.BalanceHolder;
            string diameter = ent.DiameterMm > 0 ? $"{ent.DiameterMm:F1} мм" : "не указан";
            string slope = ent.SlopePermille != 0 ? $"{ent.SlopePermille:F2}‰" : "не указан";
            string firstPoint = ent.Points.Count > 0
                ? $"E={ent.Points[0].X:F3}; N={ent.Points[0].Y:F3}"
                : "нет координат";
            string lastPoint = ent.Points.Count > 1
                ? $"E={ent.Points[^1].X:F3}; N={ent.Points[^1].Y:F3}"
                : firstPoint;
            string sourceType = ent.LayerName.StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase)
                ? "Административный планшет"
                : ent.IsEngineeringNetwork ? "Инженерная сеть" : "CAD-объект";

            TxtSelectedTitle.Text = $"{sourceType}: {ent.NetworkType} — слой «{ent.LayerName}»";
            TxtSelectedDetails.Text =
                $"Источник: {source} | Handle: {handle} | Блок: {block}\n" +
                $"Материал: {material} | Владелец: {holder} | Диаметр: {diameter} | Глубина: {depth:F2} м | Уклон: {slope}\n" +
                $"Длина: {length:F2} м | Вершин: {ent.Points.Count} | Начало: {firstPoint} | Конец: {lastPoint}\n" +
                $"Семантика: {semantics}";

            BtnLetterForSelected.Visibility = ent.IsEngineeringNetwork ? Visibility.Visible : Visibility.Collapsed;
            SelectionInfoBanner.Visibility = Visibility.Visible;
        }

        private void BtnDrawPolyline_Click(object sender, RoutedEventArgs e)
        {
            _isStage3ManualDrawMode = false;
            if (BtnDrawStage3Contour != null) BtnDrawStage3Contour.Content = "✏ Дорисовать 2D";
            _draftPoints.Clear();
            _toolMode = _toolMode == CanvasToolMode.DrawPolyline ? CanvasToolMode.None : CanvasToolMode.DrawPolyline;
            TxtStatus.Text = _toolMode == CanvasToolMode.DrawPolyline
                ? "Рисование полилинии: кликайте левой кнопкой (магнит к узлам), правый клик — завершить."
                : "Рисование полилинии отменено.";
            CadCanvas.InvalidateVisual();
        }

        private void BtnToggleNodeEdit_Click(object sender, RoutedEventArgs e)
        {
            _isStage3ManualDrawMode = false;
            _draggedVertexIndex = -1;
            _activeSnapPoint = null;
            _toolMode = _toolMode == CanvasToolMode.EditNodes ? CanvasToolMode.None : CanvasToolMode.EditNodes;
            BtnToggleNodeEdit.Content = _toolMode == CanvasToolMode.EditNodes ? "🧲 Узлы: ВКЛ" : "🧲 Узлы";
            TxtStatus.Text = _toolMode == CanvasToolMode.EditNodes
                ? "Правка узлов: выберите трассу и перетаскивайте квадратные вершины мышью."
                : "Правка узлов выключена.";
            CadCanvas.InvalidateVisual();
        }

        private void BtnTrimEntity_Click(object sender, RoutedEventArgs e)
        {
            _isStage3ManualDrawMode = false;
            _toolMode = _toolMode == CanvasToolMode.TrimEntity ? CanvasToolMode.None : CanvasToolMode.TrimEntity;
            TxtStatus.Text = _toolMode == CanvasToolMode.TrimEntity
                ? "Обрезка/разрез: кликните по линии, чтобы отсечь крайний сегмент."
                : "Режим обрезки выключен.";
        }

        /// <summary>Delete удаляет выделение; Ctrl+Z/Y отменяет/возвращает; Esc выключает активный инструмент.</summary>
        private void MainWindow_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (Keyboard.FocusedElement is TextBox || Keyboard.FocusedElement is PasswordBox ||
                Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase)
                return;

            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
            bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;

            if (e.Key == Key.Delete)
            {
                DeleteSelection();
                e.Handled = true;
                return;
            }
            if (ctrl && shift && e.Key == Key.Z)
            {
                RedoAction();
                e.Handled = true;
                return;
            }
            if (ctrl && e.Key == Key.Z)
            {
                UndoAction();
                e.Handled = true;
                return;
            }
            if (ctrl && e.Key == Key.Y)
            {
                RedoAction();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape)
            {
                CancelActiveMapTool();
                e.Handled = true;
            }
        }

        private void CancelActiveMapTool()
        {
            if (FieldMediaDragController.IsActiveTool)
            {
                FieldMediaDragController.SetToolMode(MediaMoveToolMode.Off);
                if (BtnMoveMediaPoint != null) BtnMoveMediaPoint.Content = "🧲 Двигать точку";
                if (BtnMoveMediaBatch != null) BtnMoveMediaBatch.Content = "🧲 Весь трек";
            }

            if (_isDrawingLasso3D)
            {
                _isDrawingLasso3D = false;
                PhotogrammetryEngine.FragmentLassoPolygon.Clear();
                if (BtnDrawFragment3D != null) BtnDrawFragment3D.Content = "🖍 Фото-3D: участок";
            }

            _isBoxSelecting = false;
            _isLassoSelecting = false;
            _lassoWorld.Clear();
            _toolMode = CanvasToolMode.None;
            _isStage3ManualDrawMode = false;
            _draftPoints.Clear();
            _draggedVertexIndex = -1;
            _activeSnapPoint = null;
            if (BtnDrawStage3Contour != null) BtnDrawStage3Contour.Content = "✏ Дорисовать 2D";
            if (BtnToggleNodeEdit != null) BtnToggleNodeEdit.Content = "🧲 Узлы";
            _selectionSet.Clear();
            _selectedEntity = null;
            SelectionInfoBanner.Visibility = Visibility.Collapsed;
            CadCanvas?.InvalidateVisual();
            TxtStatus.Text = "Активный инструмент выключен. Незавершённый контур отменён; принятая геометрия не изменена.";
            _satelliteVectorizationWizard?.SetStatus(TxtStatus.Text);
        }

        // ================= ОТМЕНА И ВОЗВРАТ ДЕЙСТВИЙ =================

        private sealed class UndoFrame
        {
            public string Title = string.Empty;
            public List<CadPolylineEntity> Entities = new();
            public List<(double X, double Y)> Boundary = new();
        }

        private readonly List<UndoFrame> _undoStack = new();
        private readonly List<UndoFrame> _redoStack = new();
        private const int UndoLimit = 40;

        /// <summary>Копия объекта чертежа: свойства + содержимое списков точек.</summary>
        private static CadPolylineEntity CloneEntity(CadPolylineEntity src)
        {
            var copy = new CadPolylineEntity();
            foreach (var prop in typeof(CadPolylineEntity).GetProperties())
            {
                if (!prop.CanRead) continue;
                try
                {
                    var value = prop.GetValue(src);
                    if (prop.Name is "Points" or "PointZ")
                    {
                        var dst = prop.GetValue(copy);
                        if (value is IEnumerable srcList && dst is IList dstList)
                        {
                            dstList.Clear();
                            foreach (var item in srcList) dstList.Add(item);
                        }
                    }
                    else if (prop.CanWrite)
                    {
                        prop.SetValue(copy, value);
                    }
                }
                catch
                {
                    // отдельные свойства могут быть вычисляемыми — пропускаем
                }
            }
            return copy;
        }

        private UndoFrame CaptureFrame(string title) => new()
        {
            Title = title,
            Entities = _project.CadEntities.Select(CloneEntity).ToList(),
            Boundary = _project.ProjectBoundaryPolygon.ToList()
        };

        /// <summary>Запомнить состояние до изменения. Вызывать перед любой правкой чертежа.</summary>
        private void PushUndo(string title)
        {
            _undoStack.Add(CaptureFrame(title));
            _redoStack.Clear();
            if (_undoStack.Count > UndoLimit) _undoStack.RemoveAt(0);
        }

        private void ApplyFrame(UndoFrame frame)
        {
            _project.CadEntities.Clear();
            foreach (var e in frame.Entities) _project.CadEntities.Add(CloneEntity(e));

            _project.ProjectBoundaryPolygon.Clear();
            _project.ProjectBoundaryPolygon.AddRange(frame.Boundary);

            _selectedEntity = null;
            _selectionSet.Clear();
            SelectionInfoBanner.Visibility = Visibility.Collapsed;
            _project.RebuildLayerStatesFromEntities();
            FilterLayersList();
            CadCanvas.InvalidateVisual();
        }

        private void UndoAction()
        {
            if (_undoStack.Count == 0)
            {
                TxtStatus.Text = "Отменять нечего.";
                return;
            }

            var frame = _undoStack[^1];
            _undoStack.RemoveAt(_undoStack.Count - 1);
            _redoStack.Add(CaptureFrame(frame.Title));

            ApplyFrame(frame);
            TxtStatus.Text = $"Отменено: {frame.Title}. Осталось отмен: {_undoStack.Count}.";
        }

        private void RedoAction()
        {
            if (_redoStack.Count == 0)
            {
                TxtStatus.Text = "Возвращать нечего.";
                return;
            }

            var frame = _redoStack[^1];
            _redoStack.RemoveAt(_redoStack.Count - 1);
            _undoStack.Add(CaptureFrame(frame.Title));

            ApplyFrame(frame);
            TxtStatus.Text = $"Возвращено: {frame.Title}. Доступно возвратов: {_redoStack.Count}.";
        }

        private void BtnUndo_Click(object sender, RoutedEventArgs e) => UndoAction();
        private void BtnRedo_Click(object sender, RoutedEventArgs e) => RedoAction();

        // ================= ВЫБОР ОБЪЕКТОВ КАК В AUTOCAD =================

        private void BtnBoxSelect_Click(object sender, RoutedEventArgs e)
        {
            _toolMode = CanvasToolMode.BoxSelect;
            _isLassoSelecting = false;
            _selectionSet.Clear();
            _selectedEntity = null;
            SelectionInfoBanner.Visibility = Visibility.Collapsed;
            TxtStatus.Text = "Выбор рамкой: слева-направо — только объекты внутри, справа-налево — все, кто попал и пересекает.";
            CadCanvas.InvalidateVisual();
        }

        private void BtnLassoSelect_Click(object sender, RoutedEventArgs e)
        {
            _toolMode = CanvasToolMode.LassoSelect;
            _isBoxSelecting = false;
            _selectionSet.Clear();
            _selectedEntity = null;
            SelectionInfoBanner.Visibility = Visibility.Collapsed;
            TxtStatus.Text = "Выбор карандашом: обведите объекты. Слева-направо — внутри контура, справа-налево — пересекающие.";
            CadCanvas.InvalidateVisual();
        }

        private void DeleteSelection()
        {
            if (_selectionSet.Count == 0 && _selectedEntity == null)
            {
                TxtStatus.Text = "Ничего не выбрано — удалять нечего.";
                return;
            }

            PushUndo("Удаление объектов");

            int removed = 0;
            foreach (var ent in _selectionSet.ToList())
                if (_project.CadEntities.Remove(ent)) removed++;
            if (_selectedEntity != null && _project.CadEntities.Remove(_selectedEntity)) removed++;

            _selectedEntity = null;
            _selectionSet.Clear();
            SelectionInfoBanner.Visibility = Visibility.Collapsed;
            _project.RebuildLayerStatesFromEntities();
            FilterLayersList();
            CadCanvas.InvalidateVisual();
            TxtStatus.Text = $"Удалено объектов: {removed}.";
        }

        private void BtnDeleteSelected_Click(object sender, RoutedEventArgs e) => DeleteSelection();

        private static bool PointInRect((double X, double Y) p, double minX, double minY, double maxX, double maxY)
            => p.X >= minX && p.X <= maxX && p.Y >= minY && p.Y <= maxY;

        private static bool PointInPolygon(List<(double X, double Y)> poly, (double X, double Y) p)
        {
            bool inside = false;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            {
                if ((poly[i].Y > p.Y) != (poly[j].Y > p.Y) &&
                    p.X < (poly[j].X - poly[i].X) * (p.Y - poly[i].Y) / (poly[j].Y - poly[i].Y + 1e-12) + poly[i].X)
                    inside = !inside;
            }
            return inside;
        }

        private static bool SegmentIntersectsRect((double X, double Y) a, (double X, double Y) b,
                                                  double minX, double minY, double maxX, double maxY)
        {
            if (Math.Max(a.X, b.X) < minX || Math.Min(a.X, b.X) > maxX ||
                Math.Max(a.Y, b.Y) < minY || Math.Min(a.Y, b.Y) > maxY) return false;
            if (PointInRect(a, minX, minY, maxX, maxY) || PointInRect(b, minX, minY, maxX, maxY)) return true;

            static bool Cross((double X, double Y) p1, (double X, double Y) p2,
                              (double X, double Y) p3, (double X, double Y) p4)
            {
                double d1 = (p2.X - p1.X) * (p3.Y - p1.Y) - (p2.Y - p1.Y) * (p3.X - p1.X);
                double d2 = (p2.X - p1.X) * (p4.Y - p1.Y) - (p2.Y - p1.Y) * (p4.X - p1.X);
                double d3 = (p4.X - p3.X) * (p1.Y - p3.Y) - (p4.Y - p3.Y) * (p1.X - p3.X);
                double d4 = (p4.X - p3.X) * (p2.Y - p3.Y) - (p4.Y - p3.Y) * (p2.X - p3.X);
                return ((d1 > 0) != (d2 > 0)) && ((d3 > 0) != (d4 > 0));
            }

            return Cross(a, b, (minX, minY), (maxX, minY)) ||
                   Cross(a, b, (maxX, minY), (maxX, maxY)) ||
                   Cross(a, b, (maxX, maxY), (minX, maxY)) ||
                   Cross(a, b, (minX, maxY), (minX, minY));
        }

        /// <summary>Отбор рамкой: window (только внутри) или crossing (всё, что попало и пересекает).</summary>
        private void ApplyBoxSelection(bool crossing)
        {
            double minX = Math.Min(_boxStartWorld.X, _boxCurrentWorld.X);
            double maxX = Math.Max(_boxStartWorld.X, _boxCurrentWorld.X);
            double minY = Math.Min(_boxStartWorld.Y, _boxCurrentWorld.Y);
            double maxY = Math.Max(_boxStartWorld.Y, _boxCurrentWorld.Y);

            _selectionSet.Clear();
            if (maxX - minX < 0.05 && maxY - minY < 0.05) return;

            var hiddenLayers = new HashSet<string>(_project.LayerStates.Where(l => !l.IsVisible).Select(l => l.LayerName));

            foreach (var ent in _project.CadEntities.ToArray())
            {
                if (ent.Points.Count == 0) continue;
                if (hiddenLayers.Contains(ent.LayerName)) continue;

                bool hit;
                if (!crossing)
                {
                    hit = ent.Points.All(p => PointInRect((p.X, p.Y), minX, minY, maxX, maxY));
                }
                else
                {
                    hit = ent.Points.Any(p => PointInRect((p.X, p.Y), minX, minY, maxX, maxY));
                    if (!hit)
                    {
                        for (int i = 1; i < ent.Points.Count; i++)
                        {
                            if (SegmentIntersectsRect((ent.Points[i - 1].X, ent.Points[i - 1].Y),
                                                      (ent.Points[i].X, ent.Points[i].Y),
                                                      minX, minY, maxX, maxY))
                            {
                                hit = true;
                                break;
                            }
                        }
                    }
                }

                if (hit) _selectionSet.Add(ent);
            }

            TxtStatus.Text = crossing
                ? $"Рамка (справа-налево): выбрано {_selectionSet.Count} объектов, включая пересекающие."
                : $"Рамка (слева-направо): выбрано {_selectionSet.Count} объектов внутри.";
        }

        /// <summary>Отбор карандашом: window (внутри контура) или crossing (пересекающие контур).</summary>
        private void ApplyLassoSelection(bool crossing)
        {
            _selectionSet.Clear();
            if (_lassoWorld.Count < 3) return;

            var hiddenLayers = new HashSet<string>(_project.LayerStates.Where(l => !l.IsVisible).Select(l => l.LayerName));

            foreach (var ent in _project.CadEntities.ToArray())
            {
                if (ent.Points.Count == 0) continue;
                if (hiddenLayers.Contains(ent.LayerName)) continue;

                bool hit;
                if (!crossing)
                {
                    hit = ent.Points.All(p => PointInPolygon(_lassoWorld, (p.X, p.Y)));
                }
                else
                {
                    hit = ent.Points.Any(p => PointInPolygon(_lassoWorld, (p.X, p.Y)));
                    if (!hit)
                    {
                        // проверяем пересечение сегментов с контуром лассо
                        for (int i = 1; i < ent.Points.Count && !hit; i++)
                        {
                            var a = (ent.Points[i - 1].X, ent.Points[i - 1].Y);
                            var b = (ent.Points[i].X, ent.Points[i].Y);
                            for (int k = 0, m = _lassoWorld.Count - 1; k < _lassoWorld.Count; m = k++)
                            {
                                if (SegmentIntersectsRect(a, b, Math.Min(_lassoWorld[k].X, _lassoWorld[m].X),
                                                          Math.Min(_lassoWorld[k].Y, _lassoWorld[m].Y),
                                                          Math.Max(_lassoWorld[k].X, _lassoWorld[m].X),
                                                          Math.Max(_lassoWorld[k].Y, _lassoWorld[m].Y)))
                                {
                                    hit = true;
                                    break;
                                }
                            }
                        }
                    }
                }

                if (hit) _selectionSet.Add(ent);
            }

            TxtStatus.Text = crossing
                ? $"Лассо (справа-налево): выбрано {_selectionSet.Count} объектов, включая пересекающие."
                : $"Лассо (слева-направо): выбрано {_selectionSet.Count} объектов внутри контура.";
        }

        private void DrawSelectionOverlay(SKCanvas canvas)
        {
            // Подсветка выбранных объектов
            if (_selectionSet.Count > 0)
            {
                using var selPaint = new SKPaint
                {
                    Color = new SKColor(56, 189, 248, 255),
                    StrokeWidth = 3.0f,
                    Style = SKPaintStyle.Stroke,
                    IsAntialias = true
                };

                foreach (var ent in _selectionSet)
                {
                    using var path = new SKPath();
                    for (int i = 0; i < ent.Points.Count; i++)
                    {
                        var s = WorldToScreen(ent.Points[i].X, ent.Points[i].Y, 0);
                        if (i == 0) path.MoveTo(s.SX, s.SY);
                        else path.LineTo(s.SX, s.SY);
                    }
                    canvas.DrawPath(path, selPaint);
                }
            }

            // Резиновая рамка
            if (_isBoxSelecting)
            {
                double minX = Math.Min(_boxStartScreen.X, _boxCurrentScreen.X);
                double maxX = Math.Max(_boxStartScreen.X, _boxCurrentScreen.X);
                double minY = Math.Min(_boxStartScreen.Y, _boxCurrentScreen.Y);
                double maxY = Math.Max(_boxStartScreen.Y, _boxCurrentScreen.Y);

                bool crossing = _boxCurrentScreen.X < _boxStartScreen.X;

                using var boxPaint = new SKPaint
                {
                    Color = crossing ? new SKColor(34, 197, 94, 230) : new SKColor(59, 130, 246, 230),
                    StrokeWidth = 1.6f,
                    Style = SKPaintStyle.Stroke,
                    IsAntialias = true,
                    PathEffect = crossing ? SKPathEffect.CreateDash(new[] { 8f, 4f }, 0f) : null
                };
                using var fillPaint = new SKPaint
                {
                    Color = crossing ? new SKColor(34, 197, 94, 28) : new SKColor(59, 130, 246, 28),
                    Style = SKPaintStyle.Fill
                };

                var rect = new SKRect((float)minX, (float)minY, (float)maxX, (float)maxY);
                canvas.DrawRect(rect, fillPaint);
                canvas.DrawRect(rect, boxPaint);
            }

            // Контур лассо
            if (_isLassoSelecting && _lassoWorld.Count > 1)
            {
                using var lassoPaint = new SKPaint
                {
                    Color = new SKColor(250, 204, 21, 235),
                    StrokeWidth = 2.0f,
                    Style = SKPaintStyle.Stroke,
                    IsAntialias = true
                };

                using var path = new SKPath();
                for (int i = 0; i < _lassoWorld.Count; i++)
                {
                    var s = WorldToScreen(_lassoWorld[i].X, _lassoWorld[i].Y, 0);
                    if (i == 0) path.MoveTo(s.SX, s.SY);
                    else path.LineTo(s.SX, s.SY);
                }
                canvas.DrawPath(path, lassoPaint);
            }
        }

        private void BtnSnapExtendEndpoint_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedEntity == null || _selectedEntity.Points.Count < 2) return;
            PushUndo("Дотянуть линию");
            int[] ends = { 0, _selectedEntity.Points.Count - 1 };
            double bestDist = 15.0;
            int bestIdx = -1;
            (double X, double Y, string SnapType) bestTarget = (0, 0, "");

            foreach (int idx in ends)
            {
                var pt = _selectedEntity.Points[idx];
                var snap = FindMagneticSnapWorld(pt.X, pt.Y, _selectedEntity, 15.0);
                if (snap.HasValue)
                {
                    double d = Hypot2D(snap.Value.X - pt.X, snap.Value.Y - pt.Y);
                    if (d > 0.02 && d < bestDist) { bestDist = d; bestIdx = idx; bestTarget = snap.Value; }
                }
            }

            if (bestIdx >= 0)
            {
                _selectedEntity.Points[bestIdx] = (bestTarget.X, bestTarget.Y);
                _selectedEntity.IsUserEdited = true;
                ShowEntityBanner(_selectedEntity);
                CadCanvas.InvalidateVisual();
                TxtStatus.Text = $"Трасса дотянута до «{bestTarget.SnapType}» ({bestDist:F2} м).";
            }
            else
            {
                TxtStatus.Text = "В радиусе 15 м не найдено узла или стены для стыковки.";
            }
        }

        private void BtnCopyFromTablet_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedEntity == null || _selectedEntity.Points.Count == 0) return;
            var mid = _selectedEntity.Points[_selectedEntity.Points.Count / 2];

            CadPolylineEntity? nearestTablet = null;
            double bestDist = 5.0;
            foreach (var tab in _project.CadEntities.Where(x => x.LayerName.StartsWith("[Планшет_Адм]") && x.Points.Count > 0))
            {
                foreach (var p in tab.Points)
                {
                    double d = Hypot2D(p.X - mid.X, p.Y - mid.Y);
                    if (d < bestDist) { bestDist = d; nearestTablet = tab; }
                }
            }

            if (nearestTablet == null)
            {
                TxtStatus.Text = "Рядом (в радиусе 5 м) не найдено сети на дежурном планшете Администрации.";
                return;
            }

            if (nearestTablet.DiameterMm > 0) _selectedEntity.DiameterMm = nearestTablet.DiameterMm;
            if (!string.IsNullOrWhiteSpace(nearestTablet.Material)) _selectedEntity.Material = nearestTablet.Material;
            if (nearestTablet.InvertDepthM > 0) _selectedEntity.InvertDepthM = nearestTablet.InvertDepthM;
            if (!string.IsNullOrWhiteSpace(nearestTablet.BalanceHolder) && nearestTablet.BalanceHolder != "Не определён")
                _selectedEntity.BalanceHolder = nearestTablet.BalanceHolder;

            _selectedEntity.IsUserEdited = true;
            ShowEntityBanner(_selectedEntity);
            TxtStatus.Text = $"Параметры перенесены с планшета: Ø{_selectedEntity.DiameterMm} мм, {_selectedEntity.Material}, владелец: {_selectedEntity.BalanceHolder}.";
        }

        private void BtnHideSelectedLayer_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedEntity == null) return;

            string layerName = _selectedEntity.LayerName;
            var ls = _project.LayerStates.FirstOrDefault(l => l.LayerName == layerName);
            if (ls != null) ls.IsVisible = false;

            _selectedEntity = null;
            SelectionInfoBanner.Visibility = Visibility.Collapsed;
            LstLayers?.Items.Refresh();
            CadCanvas.InvalidateVisual();
            TxtStatus.Text = $"Слой «{layerName}» скрыт (вернуть можно через кнопку «Слои»).";
        }

        private void BtnDeleteSelectedLayer_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedEntity == null) return;

            string layerName = _selectedEntity.LayerName;
            int entCount = _project.CadEntities.Count(x => x.LayerName == layerName);
            int lblCount = _project.TextLabels.Count(x => x.LayerName == layerName);

            var files = _project.CadEntities
                .Where(x => x.LayerName == layerName && !string.IsNullOrWhiteSpace(x.SourceFileName))
                .Select(x => x.SourceFileName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            string filesInfo = files.Count > 0 ? string.Join(", ", files.Take(4)) : "ручной / текущий чертёж";

            var confirm = MessageBox.Show(
                $"Слой: «{layerName}»\n" +
                $"Файлы-источники: {filesInfo}\n" +
                $"Будет удалено объектов: {entCount:N0} шт., подписей: {lblCount:N0} шт.\n\n" +
                "Удалить весь слой со схемы? (Откат — кнопка ↶ или Ctrl+Z)",
                "Удаление слоя со схемы",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes) return;

            PushUndo($"Удаление слоя «{layerName}»");
            _project.CadEntities.RemoveAll(x => x.LayerName == layerName);
            _project.TextLabels.RemoveAll(x => x.LayerName == layerName);

            _selectedEntity = null;
            _selectionSet.Clear();
            SelectionInfoBanner.Visibility = Visibility.Collapsed;
            _project.RebuildLayerStatesFromEntities();
            FilterLayersList();
            CadCanvas.InvalidateVisual();
            TxtStatus.Text = $"Слой «{layerName}» удалён ({entCount:N0} объектов). Откат — кнопка ↶ или Ctrl+Z.";
        }

        private void BtnSelectSimilarEntities_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new CadCleanupAndSelectWindow(
                _project,
                _selectedEntity,
                matched =>
                {
                    _selectionSet.Clear();
                    _selectionSet.AddRange(matched);
                    CadCanvas.InvalidateVisual();
                },
                (toDelete, reasonTitle) =>
                {
                    if (toDelete.Count == 0) return;

                    PushUndo(reasonTitle);
                    var delSet = new HashSet<CadPolylineEntity>(toDelete);
                    int removed = _project.CadEntities.RemoveAll(delSet.Contains);

                    if (_selectedEntity != null && delSet.Contains(_selectedEntity))
                        _selectedEntity = null;

                    _selectionSet.Clear();
                    SelectionInfoBanner.Visibility = Visibility.Collapsed;
                    _project.RebuildLayerStatesFromEntities();
                    FilterLayersList();
                    CadCanvas.InvalidateVisual();
                    TxtStatus.Text = $"{reasonTitle}: удалено {removed:N0} объектов (откат — кнопка ↶ или Ctrl+Z).";
                })
            { Owner = this };

            dlg.ShowDialog();
        }

        private void BtnEditPipeProps_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedEntity == null) return;
            var dlg = new Window
            {
                Title = "Параметры участка сети",
                Width = 340,
                Height = 260,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = System.Windows.Media.Brushes.DimGray
            };
            var sp = new StackPanel { Margin = new Thickness(12) };
            var tbDiam = new TextBox { Text = _selectedEntity.DiameterMm.ToString(CultureInfo.InvariantCulture), Margin = new Thickness(0, 2, 0, 6) };
            var tbMat = new TextBox { Text = _selectedEntity.Material, Margin = new Thickness(0, 2, 0, 6) };
            var tbDepth = new TextBox { Text = GetEntityDepthMeters(_selectedEntity).ToString("F2", CultureInfo.InvariantCulture), Margin = new Thickness(0, 2, 0, 6) };
            var tbSlope = new TextBox { Text = _selectedEntity.SlopePermille.ToString("F1", CultureInfo.InvariantCulture), Margin = new Thickness(0, 2, 0, 10) };

            sp.Children.Add(new TextBlock { Text = "Диаметр, мм:", Foreground = System.Windows.Media.Brushes.White });
            sp.Children.Add(tbDiam);
            sp.Children.Add(new TextBlock { Text = "Материал (ПЭ100, Ст, ЖБ):", Foreground = System.Windows.Media.Brushes.White });
            sp.Children.Add(tbMat);
            sp.Children.Add(new TextBlock { Text = "Глубина заложения, м:", Foreground = System.Windows.Media.Brushes.White });
            sp.Children.Add(tbDepth);
            sp.Children.Add(new TextBlock { Text = "Уклон, ‰:", Foreground = System.Windows.Media.Brushes.White });
            sp.Children.Add(tbSlope);

            var btnOk = new Button { Content = "Сохранить в схему", Padding = new Thickness(10, 5, 10, 5) };
            btnOk.Click += (_, _) =>
            {
            if (double.TryParse(tbDiam.Text.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double d)) _selectedEntity.DiameterMm = d;
            _selectedEntity.Material = tbMat.Text.Trim();
            if (double.TryParse(tbDepth.Text.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double h)) _selectedEntity.InvertDepthM = h;
            if (double.TryParse(tbSlope.Text.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double sl)) _selectedEntity.SlopePermille = sl;
                _selectedEntity.IsUserEdited = true;
                dlg.DialogResult = true;
            };
            sp.Children.Add(btnOk);
            dlg.Content = sp;
            if (dlg.ShowDialog() == true)
            {
                ShowEntityBanner(_selectedEntity);
                CadCanvas.InvalidateVisual();
                TxtStatus.Text = "Параметры трубы обновлены и включены в чертёж.";
            }
        }
        private void BtnDesignRoadTrace_Click(object sender, RoutedEventArgs e)
        {
            CmbWorkModule.SelectedIndex = 0;
            _draftPoints.Clear();
            _toolMode = CanvasToolMode.DrawPolyline;
            TxtStatus.Text = "Модуль 2 (Дороги): укажите точки оси проектируемой автодороги на плане (правый клик — завершить).";
        }

        private void BtnDesignBridgePiers_Click(object sender, RoutedEventArgs e)
        {
            TxtRoadBridgeSummary.Text += $"\n[{DateTime.Now:HH:mm}] Расчёт опор моста: учтена сейсмика {_project.SeismicIntensityPoints} б., глубина промерзания {_project.FrostDepthMeters} м.";
        }

        private void BtnDesignRoadUtilities_Click(object sender, RoutedEventArgs e) => BtnOptimize90_Click(sender, e);
        private void BtnCalcTenderPir_Click(object sender, RoutedEventArgs e)
        {
            if (_project.PirEstimateItems.Count == 0)
            {
                BtnObjectWizard_Click(sender, e);
                return;
            }

            var drillRow = _project.PirEstimateItems.FirstOrDefault(i => i.WorkName.Contains("бурение", StringComparison.OrdinalIgnoreCase));
            if (drillRow != null && _project.Boreholes.Count > 0)
            {
                drillRow.EditableQuantity = _project.Boreholes.Where(b => b.IsIncludedInEstimate).Sum(b => b.DepthMeters);
            }

            RefreshPirAndTasksSummary();
            TxtStatus.Text = $"Смета ПИР пересчитана: {_project.PirEstimateItems.Sum(x => x.TotalRub):N0} ₽.";
        }

        private void BtnEditBoreholes_Click(object sender, RoutedEventArgs e)
        {
            if (_project.Boreholes.Count == 0)
            {
                MessageBox.Show("Список скважин пуст. Сначала загрузите ТЗ через «🧾 Объект по ТЗ».", "Редактор скважин ИГИ");
                return;
            }

            var dlg = new Window
            {
                Title = "🛢 Редактор скважин ИГИ (пересчёт метража и сметы ПИР)",
                Width = 640,
                Height = 440,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 27, 32)),
                Foreground = System.Windows.Media.Brushes.White
            };

            var root = new DockPanel { Margin = new Thickness(12) };
            var grid = new DataGrid
            {
                ItemsSource = _project.Boreholes,
                AutoGenerateColumns = false,
                CanUserAddRows = true,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 36, 48)),
                Foreground = System.Windows.Media.Brushes.White,
                RowBackground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 36, 48)),
                AlternatingRowBackground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(37, 44, 59))
            };
            grid.Columns.Add(new DataGridCheckBoxColumn { Header = "В смету", Binding = new Binding("IsIncludedInEstimate"), Width = 70 });
            grid.Columns.Add(new DataGridTextColumn { Header = "Скважина", Binding = new Binding("BoreholeId"), Width = 110 });
            grid.Columns.Add(new DataGridTextColumn { Header = "Глубина, м", Binding = new Binding("DepthMeters"), Width = 100 });
            grid.Columns.Add(new DataGridTextColumn { Header = "Коорд. E", Binding = new Binding("X"), Width = 120 });
            grid.Columns.Add(new DataGridTextColumn { Header = "Коорд. N", Binding = new Binding("Y"), Width = 120 });

            var btnOk = new Button
            {
                Content = "Применить и пересчитать ПИР",
                Padding = new Thickness(14, 6, 14, 6),
                Margin = new Thickness(0, 8, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                Background = System.Windows.Media.Brushes.SeaGreen,
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.Bold
            };
            btnOk.Click += (_, _) =>
            {
                BtnCalcTenderPir_Click(sender, e);
                dlg.Close();
            };

            DockPanel.SetDock(btnOk, Dock.Bottom);
            root.Children.Add(btnOk);
            root.Children.Add(grid);
            dlg.Content = root;
            dlg.ShowDialog();
        }
        private bool _isCrossSectionMode;
        private readonly List<(double X, double Y)> _sectionLinePts = new();
        private readonly List<(CadPolylineEntity Building, SKPath HitPath)> _building3DHitAreas = new();

        private async void BtnLoadFieldMedia_Click(object sender, RoutedEventArgs e)
        {
            if (_isAutoPopulating)
            {
                TxtStatus.Text = "Сейчас уже выполняется автоподхват материалов по границе объекта — дождитесь завершения.";
                return;
            }

            _isAutoPopulating = true;
            try
            {

            bool forceRescan = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;

            BusyOverlay.Visibility = Visibility.Visible;
            OverlayProgressBar.IsIndeterminate = false;
            TxtOverlayTitle.Text = forceRescan
                ? "Полный поиск DXF, БПЛА и GoPro по всем дискам компьютера..."
                : "Поиск полевых DXF и фотосъёмок по объекту в базе...";
            TxtOverlayDetail.Text = "Проверка координат МСК-25...";

            var prog = new Progress<(int Done, int Total, string FileName)>(p =>
            {
                OverlayProgressBar.Maximum = Math.Max(1, p.Total);
                OverlayProgressBar.Value = p.Done;
                TxtOverlayTitle.Text = $"Сканирование базы: {p.Done} из {p.Total}";
                TxtOverlayDetail.Text = p.FileName;
            });

            var scanWatch = System.Diagnostics.Stopwatch.StartNew();
            ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Медиа",
                $"+ GoPro/БПЛА: старт поиска (полный обход = {forceRescan})");

            // Фоновый проход только обновляет индекс и готовит снимок GPS-медиа.
            // Импорт CAD-файлов здесь не выполняется: он не относится к кнопке GoPro/БПЛА
            // и не должен менять коллекции проекта из фонового потока.
            int mediaCount = await Task.Run(() =>
                FieldMediaEngine.AutoScanAllDrivesAndMatchProject(_project, forceRescan, prog));

            ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Медиа",
                $"+ GoPro/БПЛА: найдено GPS-фото/видео {mediaCount}, время {scanWatch.Elapsed.TotalSeconds:F1} с");

            TxtOverlayTitle.Text = "Загрузка найденных GoPro/БПЛА в проект...";
            TxtOverlayDetail.Text = "Импорт фотографий, видео и GPS-данных";
            if (mediaCount > 0) RefreshAllViews();
            else CadCanvas.InvalidateVisual();

            // Догрузка наземной съёмки (GoPro / Insta360 / колодцы) строго в границе открытого объекта:
            // берём только то, что уже прошло фильтр окна проекта (LoadedMedia / LoadedWellVideos).
            int groundFrames = 0;
            try
            {
                var matchedFiles = FieldMediaEngine.AllLoadedMedia
                    .Where(m => GroundMediaEngine.LooksLikeGroundMedia(m) && File.Exists(m.FilePath))
                    .Select(m => m.FilePath)
                    .Concat(FieldMediaEngine.LoadedWellVideos
                        .Where(w => File.Exists(w.FilePath))
                        .Select(w => w.FilePath))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (matchedFiles.Count > 0)
                {
                    var ground = GroundMediaEngine.ImportFilesAndFolders(matchedFiles, _project, null, respectCancellation: true);
                    groundFrames = ground.PanoramasAdded + ground.RegularPhotosAdded;
                }
                else
                {
                    GroundMediaEngine.RefreshMsk25AndStationing(_project);
                }
            }
            catch (Exception ex)
            {
                DesignLog($"Наземная съёмка: {ex.Message}");
            }

            RefreshPlaceDocumentsList(force: true);

            TxtStatus.Text = $"Найдено в области объекта (+300 м): GPS-фото/видео — {mediaCount} кадров" +
                             (groundFrames > 0 ? $", панорам/кадров 360° — {groundFrames}" : "") +
                             ". (Чтобы пересканировать все диски заново — нажмите Shift + «+ GoPro/БПЛА»)";
        
            }
            finally
            {
                BusyOverlay.Visibility = Visibility.Collapsed;
                OverlayProgressBar.IsIndeterminate = false;
                _isAutoPopulating = false;
            }
        }


        private void BtnCrossSection_Click(object sender, RoutedEventArgs e)
        {
            _sectionLinePts.Clear();
            _isCrossSectionMode = !_isCrossSectionMode;
            TxtStatus.Text = _isCrossSectionMode
                ? "Режим поперечника: кликните 2 точки (начало и конец линии разреза) на плане."
                : "Режим поперечника выключен.";
            CadCanvas.InvalidateVisual();
        }



        private byte _groundAlpha3D = 215;
        private bool _isDrawingLasso3D;
        private bool _isResizingCrossSection;
        private double _resizeStartY;
        private double _resizeStartHeight;

        private void Slider3DGroundAlpha_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            _groundAlpha3D = (byte)Math.Clamp((int)e.NewValue, 25, 255);
            CadCanvas?.InvalidateVisual();
        }

        private async void BtnSaveProject_Click(object sender, RoutedEventArgs e)
        {
            if (_isSavingProject) return;
            SyncProjectSettings();
            var dlg = new SaveFileDialog
            {
                Title = "Сохранить проект ExpertNormCAD (.encproj)",
                Filter = "Проект ExpertNormCAD (*.encproj)|*.encproj",
                FileName = $"{_project.ProjectName}.encproj"
            };
            if (dlg.ShowDialog() == true)
                await SaveProjectToPathAsync(dlg.FileName);
        }

        private async Task SaveProjectToPathAsync(string filePath)
        {
            if (_isSavingProject || string.IsNullOrWhiteSpace(filePath)) return;
            _isSavingProject = true;
            IsEnabled = false;
            TxtStatus.Text = "Сохранение проекта…";
            try
            {
                string fullPath = Path.GetFullPath(filePath);
                await Task.Run(() => AppSettingsManager.SaveProjectToFile(fullPath, _project));
                _currentProjectFilePath = fullPath;
                RefreshRecentProjectsCombo();
                TxtStatus.Text = $"Проект сохранён: {fullPath}";
            }
            catch (Exception ex)
            {
                TxtStatus.Text = "Ошибка сохранения проекта: " + ex.Message;
                MessageBox.Show(ex.Message, "Не удалось сохранить проект", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                IsEnabled = true;
                _isSavingProject = false;
            }
        }

        private void RefreshRecentProjectsCombo()
        {
            if (CmbActiveProject == null) return;
            CmbActiveProject.Items.Clear();
            foreach (var path in AppSettingsManager.Current.RecentProjects.Where(File.Exists))
                CmbActiveProject.Items.Add(new ComboBoxItem { Content = Path.GetFileNameWithoutExtension(path), Tag = path });
        }
        private async void BtnQuickSaveProject_Click(object sender, RoutedEventArgs e)
        {
            if (_isSavingProject) return;
            if (string.IsNullOrWhiteSpace(_currentProjectFilePath))
            {
                BtnSaveProject_Click(sender, e);
                return;
            }

            SyncProjectSettings();
            await SaveProjectToPathAsync(_currentProjectFilePath);
        }

       
                    private void BtnQuickLoadProject_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "Открыть сохранённый проект (.encproj)",
                Filter = "Проект ExpertNormCAD (*.encproj)|*.encproj"
            };
            if (dlg.ShowDialog() != true) return;

            ApplyLoadedProjectFromFile(dlg.FileName);
            RefreshRecentProjectsCombo();

            _suppressProjectComboChange = true;
            try
            {
                for (int i = 0; i < CmbActiveProject.Items.Count; i++)
                {
                    if (CmbActiveProject.Items[i] is ComboBoxItem ci &&
                        string.Equals(ci.Tag as string, dlg.FileName, StringComparison.OrdinalIgnoreCase))
                    {
                        CmbActiveProject.SelectedIndex = i;
                        break;
                    }
                }
            }
            finally
            {
                _suppressProjectComboChange = false;
            }
        }


        

        private void CmbActiveProject_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressProjectComboChange) return;
            if (CmbActiveProject?.SelectedItem is ComboBoxItem item && item.Tag is string path && File.Exists(path))
            {
                ApplyLoadedProjectFromFile(path);
            }
        }

        private async void ApplyLoadedProjectFromFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

            var loaded = AppSettingsManager.LoadProjectFromFile(path);
            if (loaded == null)
            {
                MessageBox.Show("Не удалось прочитать файл проекта (.encproj).", "Открытие проекта");
                return;
            }

            _currentProjectFilePath = Path.GetFullPath(path);
            _project.ProjectName = loaded.ProjectName;
            // Keep the object's stable registry identity with the project file.
            // Legacy .encproj files remain unbound until an operator selects an object.
            _project.ObjectId = loaded.ObjectId ?? string.Empty;
            if (ProjectAndSyncEngine.ObjectsRegistry.Count == 0)
                ProjectAndSyncEngine.LoadObjectsRegistry();
            ProjectAndSyncEngine.ActiveObject = string.IsNullOrWhiteSpace(_project.ObjectId)
                ? null
                : ProjectAndSyncEngine.ObjectsRegistry.FirstOrDefault(x =>
                    string.Equals(x.ObjectId, _project.ObjectId, StringComparison.OrdinalIgnoreCase));
            _project.Region = loaded.Region;
            _project.FrostDepthMeters = loaded.FrostDepthMeters;
            _project.RainIntensityQ20 = loaded.RainIntensityQ20;
            _project.SeismicIntensityPoints = loaded.SeismicIntensityPoints;
            _project.SnowLoadKPa = loaded.SnowLoadKPa;
            _project.WindPressureKPa = loaded.WindPressureKPa;
            _project.ServerSyncFolder = loaded.ServerSyncFolder;
            _project.Is3DViewMode = loaded.Is3DViewMode;
            _project.VerticalExaggeration3D = loaded.VerticalExaggeration3D;
            if (BtnToggle3D != null) BtnToggle3D.Content = _project.Is3DViewMode ? "3D: ВКЛ" : "3D: ВЫКЛ";
            if (Toolbar3D != null) Toolbar3D.Visibility = _project.Is3DViewMode ? Visibility.Visible : Visibility.Collapsed;
            _project.SatelliteCalibrationShiftE = loaded.SatelliteCalibrationShiftE;
            _project.SatelliteCalibrationShiftN = loaded.SatelliteCalibrationShiftN;
            // В активном сеансе преобразование координат использует сдвиг открытого проекта.
            GeoAndRasterEngine.MskParams.UserShiftE = _project.SatelliteCalibrationShiftE;
            GeoAndRasterEngine.MskParams.UserShiftN = _project.SatelliteCalibrationShiftN;
            if (loaded.SenderHeader != null) _project.SenderHeader = loaded.SenderHeader;

            _project.ProjectBoundaryPolygon.Clear();
            _project.ProjectBoundaryPolygon.AddRange(loaded.ProjectBoundaryPolygon);

            _project.SourceFiles.Clear();
            _project.SourceFiles.AddRange(loaded.SourceFiles);

            _project.CadEntities.Clear();
            _project.CadEntities.AddRange(loaded.CadEntities);

            // Restore the classified survey observations as well as CAD geometry.
            // These are the persisted inputs required to reconstruct DTM/DSM on reopen.
            _project.SurfaceObservations.Clear();
            _project.SurfaceObservations.AddRange(loaded.SurfaceObservations);

            _project.TextLabels.Clear();
            _project.TextLabels.AddRange(loaded.TextLabels);

            _project.LayerStates.Clear();
            _project.LayerStates.AddRange(loaded.LayerStates);

            _project.Orthophotos.Clear();
            _project.Orthophotos.AddRange(loaded.Orthophotos);
            RefreshOrthophotoLayersList();

            _project.AuditResults.Clear();
            _project.AuditResults.AddRange(loaded.AuditResults);

            _project.EstimateItems.Clear();
            _project.EstimateItems.AddRange(loaded.EstimateItems);

            _project.PirEstimateItems.Clear();
            _project.PirEstimateItems.AddRange(loaded.PirEstimateItems);

            _project.TaskAssignments.Clear();
            _project.TaskAssignments.AddRange(loaded.TaskAssignments);

            _project.Boreholes.Clear();
            _project.Boreholes.AddRange(loaded.Boreholes);

            _project.LoadedFolderPaths.Clear();
            _project.LoadedFolderPaths.AddRange(loaded.LoadedFolderPaths);

            _project.SoilLayers.Clear();
            _project.SoilLayers.AddRange(loaded.SoilLayers);

            _project.StructuralLoads.Clear();
            _project.StructuralLoads.AddRange(loaded.StructuralLoads);

            _project.BalanceHolders.Clear();
            _project.BalanceHolders.AddRange(loaded.BalanceHolders);

            _project.ContractRisks.Clear();
            _project.ContractRisks.AddRange(loaded.ContractRisks);

            _project.ReportSections.Clear();
            _project.ReportSections.AddRange(loaded.ReportSections);

            Invalidate3DTerrainTexture();
            _selectedEntity = null;
            _selectionSet.Clear();
            SelectionInfoBanner.Visibility = Visibility.Collapsed;

            SetMainWindowTitle(_project.ProjectName);
            RefreshPirAndTasksSummary();
            FitPlanToScreen(includeOrtho: true);
            RefreshAllViews();
            TxtStatus.Text = $"Открыт проект «{_project.ProjectName}» (объектов: {_project.CadEntities.Count}, подписей: {_project.TextLabels.Count}, смет: {_project.EstimateItems.Count}).";

            // Сохранённый .encproj — такой же вход в активный проект, как открытие DWG/DXF.
            // После восстановления его геометрии запускаем тот же автоподхват связанных материалов.
            await AutoPopulateMatchedMaterialsForProjectAsync();

            // Rebuild derived 3D surfaces from persisted, classified observations in the background.
            _ = RestoreLoadedSurfaceModelAsync();
        }


        /// <summary>Небольшой модальный ввод строки: пароль сервера или код из Google Authenticator.</summary>
        private string? PromptText(string title, string label, bool mask)
        {
            var dlg = new Window
            {
                Title = title,
                Width = 400,
                Height = 170,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 27, 32)),
                Foreground = System.Windows.Media.Brushes.White
            };

            var sp = new StackPanel { Margin = new Thickness(14) };
            sp.Children.Add(new TextBlock
            {
                Text = label,
                Foreground = System.Windows.Media.Brushes.LightSkyBlue,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap
            });

            var tb = new TextBox { Margin = new Thickness(0, 6, 0, 10), Padding = new Thickness(6, 4, 6, 4) };
            var pb = new PasswordBox { Margin = new Thickness(0, 6, 0, 10), Padding = new Thickness(6, 4, 6, 4) };
            sp.Children.Add(mask ? pb : tb);

            var btn = new Button
            {
                Content = "ОК",
                Padding = new Thickness(16, 5, 16, 5),
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 0, 0, 0)
            };
            btn.Click += (_, _) => dlg.DialogResult = true;
            sp.Children.Add(btn);

            dlg.Content = sp;
            dlg.Loaded += (_, _) => { if (mask) pb.Focus(); else tb.Focus(); };

            if (dlg.ShowDialog() != true) return null;
            return mask ? pb.Password : tb.Text.Trim();
        }

        /// <summary>
        /// Проверка связи с Seafile: вход по логину и паролю, при необходимости — код из
        /// Google Authenticator, затем список доступных библиотек.
        /// </summary>
        private async Task TestSeafileConnectionAsync(string serverUrl, string login)
        {
            if (string.IsNullOrWhiteSpace(serverUrl))
            {
                MessageBox.Show("Сначала укажите адрес сервера.", "Seafile");
                return;
            }
            if (string.IsNullOrWhiteSpace(login))
            {
                MessageBox.Show("Сначала укажите логин (e-mail) на сервере.", "Seafile");
                return;
            }

            string? password = PromptText("Сервер Seafile", $"Пароль для {login}:", true);
            if (string.IsNullOrEmpty(password)) return;

            var res = await SeafileClient.LoginAsync(serverUrl, login, password);
            if (res.TwoFactorRequired)
            {
                string? otp = PromptText("Двухфакторный вход", "Код из Google Authenticator (6 цифр):", false);
                if (string.IsNullOrWhiteSpace(otp)) return;
                res = await SeafileClient.LoginAsync(serverUrl, login, password, otp);
            }

            if (!res.Success || string.IsNullOrWhiteSpace(res.Token))
            {
                MessageBox.Show(res.Message, "Сервер Seafile — вход не выполнен");
                return;
            }

            var (ok, msg, repos) = await SeafileClient.GetReposAsync(serverUrl, res.Token);
            if (!ok)
            {
                MessageBox.Show(msg, "Сервер Seafile — ошибка списка библиотек");
                return;
            }

            string list = repos.Count == 0
                ? "  (библиотек не найдено)"
                : string.Join("\n", repos.Take(20).Select(r => $"  • {r.Name}  ({r.Modified:dd.MM.yyyy})"));

            MessageBox.Show($"Связь есть. {msg}\n\n{list}", "Сервер Seafile — подключение работает");
            TxtStatus.Text = $"Сервер Seafile: подключение успешно, библиотек {repos.Count}.";
        }

        private void ExportFullProgramLogWithPicker()
        {
            try
            {
                string defaultDir = _project.LoadedFolderPaths.FirstOrDefault(Directory.Exists)
                                    ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
                string safeProj = SafeFileName(_project.ProjectName);

                var dlg = new SaveFileDialog
                {
                    Title = "Куда выгрузить полный лог работы программы (.md)",
                    Filter = "Отчёт Markdown (*.md)|*.md|Текстовый лог (*.txt)|*.txt",
                    InitialDirectory = defaultDir,
                    FileName = $"ExpertNormCAD_FullLog_{safeProj}_{stamp}.md"
                };

                if (dlg.ShowDialog() != true) return;

                string targetFile = dlg.FileName;
                string targetDir = Path.GetDirectoryName(targetFile) ?? defaultDir;
                Directory.CreateDirectory(targetDir);

                var state = new Dictionary<string, string>
                {
                    ["Время_выгрузки"] = DateTime.Now.ToString("dd.MM.yyyy HH:mm:ss"),
                    ["Проект"] = string.IsNullOrWhiteSpace(_project.ProjectName) ? "Без имени" : _project.ProjectName,
                    ["Регион"] = _project.Region,
                    ["Папки_проекта"] = _project.LoadedFolderPaths.Count > 0 ? string.Join("; ", _project.LoadedFolderPaths) : "не заданы",
                    ["Файлов_источников"] = _project.SourceFiles.Count.ToString(),
                    ["Разделов_текста_и_OCR"] = _project.ReportSections.Count.ToString(),
                    ["Слоёв_ИГЭ"] = _project.SoilLayers.Count.ToString(),
                    ["Скважин"] = _project.Boreholes.Count.ToString(),
                    ["Нагрузок_конструкций"] = _project.StructuralLoads.Count.ToString(),
                    ["Объектов_CAD"] = _project.CadEntities.Count.ToString(),
                    ["Слоёв_CAD"] = _project.LayerStates.Count.ToString(),
                    ["Замечаний_аудита"] = _project.AuditResults.Count.ToString(),
                    ["Позиций_сметы_СМР"] = _project.EstimateItems.Count.ToString(),
                    ["Позиций_сметы_ПИР"] = _project.PirEstimateItems.Count.ToString(),
                    ["Ортофото"] = _project.Orthophotos.Count.ToString(),
                    ["Фото_БПЛА_GoPro"] = FieldMediaEngine.AllLoadedMedia.Count().ToString(),
                    ["Фото_без_GPS"] = FieldMediaEngine.LoadedUnlocatedMedia.Count.ToString(),
                    ["Режим_3D"] = _project.Is3DViewMode ? "ВКЛ" : "ВЫКЛ",
                    ["ЦММ_точек_legacy_TIN"] = (_terrainResult?.Surface?.Points.Count ?? 0).ToString(),
                    ["Высотных_наблюдений_XYZ"] = _project.SurfaceObservations.Count.ToString(),
                    ["Ground_наблюдений"] = _project.SurfaceObservations.Count(p => string.Equals(p.ClassName, "Ground", StringComparison.OrdinalIgnoreCase)).ToString(),
                    ["AboveGround_наблюдений"] = _project.SurfaceObservations.Count(p => string.Equals(p.ClassName, "AboveGround", StringComparison.OrdinalIgnoreCase)).ToString(),
                    ["Unknown_наблюдений"] = _project.SurfaceObservations.Count(p => string.Equals(p.ClassName, "Unknown", StringComparison.OrdinalIgnoreCase)).ToString(),
                    ["DTM_TIN_вершин"] = (_projectSurfaceModel.DtmTin?.Points.Count ?? 0).ToString(),
                    ["DTM_TIN_треугольников"] = (_projectSurfaceModel.DtmTin?.TriangleCount ?? 0).ToString(),
                    ["DSM_TIN_вершин"] = (_projectSurfaceModel.DsmTin?.Points.Count ?? 0).ToString(),
                    ["DSM_TIN_треугольников"] = (_projectSurfaceModel.DsmTin?.TriangleCount ?? 0).ToString()
                };

                SessionBlackBoxLogger.Log("Лог", $"Полная выгрузка лога запрошена в: {targetFile}");
                string savedPath = SessionBlackBoxLogger.ExportFullLogToFile(targetFile, state);

                TxtStatus.Text = $"Полный лог программы сохранён: {savedPath}";
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{targetFile}\"") { UseShellExecute = true });
                }
                catch { }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Ошибка при выгрузке лога:\n{ex.Message}", "Выгрузка лога");
            }
        }


        // Keep the legacy settings button on the same reviewed upload path as the current diagnostics UI.
        // This path offers separate original-media selection and records the media manifest/contact sheet.
        private async Task UploadDiagnosticsToPrivateGitHubAsync()
        {
            await UploadDiagnosticsFromSettingsAsync();
        }

        private void BtnAppSettings_Click(object sender, RoutedEventArgs e)
        {
            var cfg = AppSettingsManager.Current;
            var dlg = new Window
            {
                Title = "⚙️ Настройки ExpertNormCAD",
                Width = 540,
                SizeToContent = SizeToContent.Height,
                MaxHeight = SystemParameters.WorkArea.Height - 40,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 27, 32)),
                Foreground = System.Windows.Media.Brushes.White
            };

            var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var sp = new StackPanel { Margin = new Thickness(16) };
            // Поля конфигурации распределены по сворачиваемым группам, чтобы основной экран настроек был компактнее.
            Panel fieldTarget = sp;

            // Показываем версию именно запущенного экземпляра, не требуя предварительной проверки обновлений.
            var installedBuildPanel = new StackPanel
            {
                Margin = new Thickness(0, 0, 0, 14),
                Background = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(25, 48, 65))
            };
            installedBuildPanel.Children.Add(new TextBlock
            {
                Text = "ТЕКУЩАЯ УСТАНОВЛЕННАЯ СБОРКА",
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                Foreground = System.Windows.Media.Brushes.LightSkyBlue,
                Margin = new Thickness(10, 9, 10, 4)
            });
            installedBuildPanel.Children.Add(new TextBlock
            {
                Text = GetBuildVersionDisplay(),
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                Foreground = System.Windows.Media.Brushes.White,
                Margin = new Thickness(10, 0, 10, 4)
            });
            installedBuildPanel.Children.Add(new TextBlock
            {
                Text = "Это версия, которая сейчас запущена. Она не зависит от того, проверяли ли вы наличие новой сборки и устанавливали ли её.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Media.Brushes.LightGray,
                Margin = new Thickness(10, 0, 10, 9)
            });
            sp.Children.Add(installedBuildPanel);

            // Лицензия должна быть доступна пользователю непосредственно из общих настроек.
            var licensePanel = new StackPanel
            {
                Margin = new Thickness(0, 0, 0, 14),
                Background = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(34, 39, 48))
            };
            licensePanel.Children.Add(new TextBlock
            {
                Text = "🔐 Лицензия ExpertNormCAD",
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                Foreground = System.Windows.Media.Brushes.LightSkyBlue,
                Margin = new Thickness(10, 9, 10, 5)
            });
            licensePanel.Children.Add(new TextBlock
            {
                Text = LicenseManager.IsActivated
                    ? "Статус: лицензия активирована"
                    : (LicenseManager.IsLicenseSystemProvisioned
                        ? "Статус: требуется активация"
                        : "Статус: система проверки лицензии ещё не настроена (нет открытого ключа проверки в сборке)"),
                TextWrapping = TextWrapping.Wrap,
                Foreground = LicenseManager.IsActivated
                    ? System.Windows.Media.Brushes.LightGreen
                    : System.Windows.Media.Brushes.Khaki,
                Margin = new Thickness(10, 0, 10, 8)
            });
            if (LicenseManager.GetLicenseExpiryUtc() is DateTimeOffset licenseExpiryUtc)
            {
                licensePanel.Children.Add(new TextBlock
                {
                    Text = $"Срок действия до (UTC): {licenseExpiryUtc:dd.MM.yyyy HH:mm}",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = System.Windows.Media.Brushes.LightGreen,
                    Margin = new Thickness(10, 0, 10, 8)
                });
            }
            var hardwareCodeBox = new TextBox
            {
                Text = LicenseManager.GetHardwareId(),
                IsReadOnly = true,
                FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                Padding = new Thickness(7),
                Margin = new Thickness(10, 0, 10, 7),
                Background = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(24, 27, 32)),
                Foreground = System.Windows.Media.Brushes.White
            };
            licensePanel.Children.Add(new TextBlock
            {
                Text = "Код оборудования для выпуска персональной лицензии:",
                Foreground = System.Windows.Media.Brushes.LightGray,
                Margin = new Thickness(10, 0, 10, 3)
            });
            licensePanel.Children.Add(hardwareCodeBox);
            var licenseActions = new WrapPanel { Margin = new Thickness(10, 0, 10, 9) };
            var copyHardwareCode = new Button
            {
                Content = "Копировать код оборудования",
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 8, 0)
            };
            copyHardwareCode.Click += (_, _) =>
            {
                Clipboard.SetText(LicenseManager.GetHardwareId());
                MessageBox.Show("Код оборудования скопирован.", "ExpertNormCAD",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            };
            var openLicenseActivation = new Button
            {
                Content = LicenseManager.IsActivated ? "Просмотреть / заменить ключ" : "Ввести лицензионный ключ",
                Padding = new Thickness(10, 6, 10, 6),
                Background = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(37, 99, 235)),
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.SemiBold
            };
            openLicenseActivation.Click += (_, _) =>
            {
                if (!LicenseManager.IsLicenseSystemProvisioned)
                {
                    MessageBox.Show(
                        "В этой сборке пока отсутствует открытый ключ проверки лицензий. " +
                        "Код оборудования можно скопировать, но выданный ключ не активируется, " +
                        "пока разработчик не встроит соответствующий открытый ключ и не выпустит обновление.",
                        "Лицензирование ещё не настроено",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                LicenseManager.ShowActivationDialog(dlg);
                UpdateLicenseBadge();
                dlg.Close();
            };
            licenseActions.Children.Add(copyHardwareCode);
            licenseActions.Children.Add(openLicenseActivation);
            licensePanel.Children.Add(licenseActions);
            var licenseMenuContent = new StackPanel();
            licenseMenuContent.Children.Add(licensePanel);

            // Нижний административный блок: генератор ключей находится в тех же общих настройках.
            var adminPanel = new StackPanel
            {
                Margin = new Thickness(0, 0, 0, 14),
                Background = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(29, 34, 43))
            };
            adminPanel.Children.Add(new TextBlock
            {
                Text = "🛠 Администратор — выпуск лицензий",
                FontSize = 14, FontWeight = FontWeights.Bold,
                Foreground = System.Windows.Media.Brushes.LightSkyBlue,
                Margin = new Thickness(10, 9, 10, 5)
            });
            adminPanel.Children.Add(new TextBlock
            {
                Text = "Этот блок предназначен владельцу программы. При первой настройке создаётся пара подписи: закрытая часть остаётся зашифрованной на этом компьютере, открытая часть сохраняется отдельно для встраивания в сборку. Для каждого выпуска требуется секретное слово.",
                TextWrapping = TextWrapping.Wrap, Foreground = System.Windows.Media.Brushes.LightGray,
                Margin = new Thickness(10, 0, 10, 8)
            });
            var adminPassword = new PasswordBox
            {
                Padding = new Thickness(7), Margin = new Thickness(10, 0, 10, 6),
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 27, 32)),
                Foreground = System.Windows.Media.Brushes.White
            };
            adminPanel.Children.Add(new TextBlock { Text = "Секретное слово администратора:", Foreground = System.Windows.Media.Brushes.LightGray, Margin = new Thickness(10, 0, 10, 3) });
            adminPanel.Children.Add(adminPassword);
            var adminConfirm = new PasswordBox
            {
                Padding = new Thickness(7), Margin = new Thickness(10, 0, 10, 6),
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 27, 32)),
                Foreground = System.Windows.Media.Brushes.White
            };
            var adminConfirmLabel = new TextBlock { Text = "Повторите секретное слово (только при первом создании):", Foreground = System.Windows.Media.Brushes.LightGray, Margin = new Thickness(10, 0, 10, 3) };
            adminConfirm.Visibility = LicenseAdminService.IsInitialized ? Visibility.Collapsed : Visibility.Visible;
            adminConfirmLabel.Visibility = LicenseAdminService.IsInitialized ? Visibility.Collapsed : Visibility.Visible;
            adminPanel.Children.Add(adminConfirmLabel);
            adminPanel.Children.Add(adminConfirm);
            var adminHwid = new TextBox
            {
                Text = LicenseManager.GetHardwareId(), Padding = new Thickness(7),
                Margin = new Thickness(10, 0, 10, 6),
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 27, 32)),
                Foreground = System.Windows.Media.Brushes.White
            };
            adminPanel.Children.Add(new TextBlock { Text = "HWID получателя лицензии (можно заменить на код другого компьютера):", Foreground = System.Windows.Media.Brushes.LightGray, Margin = new Thickness(10, 0, 10, 3) });
            adminPanel.Children.Add(adminHwid);
            var adminStatus = new TextBlock
            {
                Text = LicenseAdminService.IsInitialized
                    ? "Хранилище администратора найдено на этом компьютере."
                    : "Ключевая пара ещё не создана. Сначала выполните первичную настройку.",
                TextWrapping = TextWrapping.Wrap, Foreground = System.Windows.Media.Brushes.Khaki,
                Margin = new Thickness(10, 0, 10, 7)
            };
            adminPanel.Children.Add(adminStatus);
            var adminOutput = new TextBox
            {
                IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                MinHeight = 76, Padding = new Thickness(7), Margin = new Thickness(10, 0, 10, 7),
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 27, 32)),
                Foreground = System.Windows.Media.Brushes.LightGreen,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            adminPanel.Children.Add(new TextBlock { Text = "Готовый лицензионный ключ:", Foreground = System.Windows.Media.Brushes.LightGray, Margin = new Thickness(10, 0, 10, 3) });
            adminPanel.Children.Add(adminOutput);
            var adminButtons = new WrapPanel { Margin = new Thickness(10, 0, 10, 10) };
            var setupAdmin = new Button
            {
                Content = LicenseAdminService.IsInitialized ? "Ключевая пара создана" : "Создать ключевую пару",
                IsEnabled = !LicenseAdminService.IsInitialized,
                Padding = new Thickness(10, 6, 10, 6), Margin = new Thickness(0, 0, 8, 6),
                Background = System.Windows.Media.Brushes.DarkSlateBlue,
                Foreground = System.Windows.Media.Brushes.White
            };
            setupAdmin.Click += (_, _) =>
            {
                try
                {
                    string publicPath = LicenseAdminService.Initialize(adminPassword.Password, adminConfirm.Password);
                    adminPassword.Clear(); adminConfirm.Clear();
                    adminConfirm.Visibility = Visibility.Collapsed;
                    adminConfirmLabel.Visibility = Visibility.Collapsed;
                    setupAdmin.IsEnabled = false;
                    adminStatus.Text = "Ключевая пара создана. Закрытый ключ зашифрован и оставлен на этом компьютере. Открытый PEM: " + publicPath;
                    adminStatus.Foreground = System.Windows.Media.Brushes.LightGreen;
                    MessageBox.Show(
                        "Первичная настройка завершена. Закрытый ключ не отправляйте и не помещайте в репозиторий.\n\nОткрытый файл для встраивания в ExpertNormCAD:\n" + publicPath,
                        "Администраторская пара создана", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(ex.Message, "Не удалось создать ключевую пару", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            };
            var issueAdmin = new Button
            {
                Content = "Сгенерировать ключ", Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 8, 6),
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(37, 99, 235)),
                Foreground = System.Windows.Media.Brushes.White, FontWeight = FontWeights.SemiBold
            };
            issueAdmin.Click += (_, _) =>
            {
                try
                {
                    string token = LicenseAdminService.Issue(adminHwid.Text, adminPassword.Password);
                    adminOutput.Text = token;
                    adminPassword.Clear();
                    adminStatus.Text = "Ключ создан на 3 календарных месяца. Получатель должен активировать его в ExpertNormCAD на компьютере с указанным HWID.";
                    adminStatus.Foreground = System.Windows.Media.Brushes.LightGreen;
                    if (!LicenseManager.IsLicenseSystemProvisioned)
                        adminStatus.Text += " ВНИМАНИЕ: открытый PEM ещё не встроен в эту сборку, поэтому активация в текущей версии пока не пройдёт.";
                }
                catch (Exception ex)
                {
                    adminPassword.Clear();
                    MessageBox.Show(ex.Message, "Не удалось выпустить лицензию", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            };
            var copyIssued = new Button
            {
                Content = "Копировать ключ", Padding = new Thickness(10, 6, 10, 6),
                Background = System.Windows.Media.Brushes.SeaGreen,
                Foreground = System.Windows.Media.Brushes.White
            };
            copyIssued.Click += (_, _) =>
            {
                if (string.IsNullOrWhiteSpace(adminOutput.Text)) return;
                Clipboard.SetText(adminOutput.Text);
                MessageBox.Show("Лицензионный ключ скопирован.", "ExpertNormCAD",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            };
            adminButtons.Children.Add(setupAdmin);
            adminButtons.Children.Add(issueAdmin);
            adminButtons.Children.Add(copyIssued);
            adminPanel.Children.Add(adminButtons);
            licenseMenuContent.Children.Add(adminPanel);
            var licenseExpander = new Expander
            {
                Header = "🔐 Лицензия",
                IsExpanded = false,
                Margin = new Thickness(0, 0, 0, 12),
                Padding = new Thickness(8, 6, 8, 6),
                Background = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(34, 39, 48)),
                Foreground = System.Windows.Media.Brushes.White,
                Content = licenseMenuContent
            };
            sp.Children.Add(licenseExpander);

            TextBox AddField(string label, string val)
            {
                fieldTarget.Children.Add(new TextBlock { Text = label, Foreground = System.Windows.Media.Brushes.LightSkyBlue, FontSize = 11, Margin = new Thickness(0, 6, 0, 2) });
                var tb = new TextBox { Text = val, Padding = new Thickness(6, 4, 6, 4), Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(35, 39, 48)), Foreground = System.Windows.Media.Brushes.White };
                fieldTarget.Children.Add(tb);
                return tb;
            }

            sp.Children.Add(new TextBlock { Text = "Язык интерфейса / Language / Мова:", Foreground = System.Windows.Media.Brushes.LightSkyBlue, FontSize = 11 });
            var cmbLang = new ComboBox { Margin = new Thickness(0, 2, 0, 6) };
            cmbLang.Items.Add(new ComboBoxItem { Content = "Русский (RU)", Tag = "RU", IsSelected = cfg.Language == "RU" });
            cmbLang.Items.Add(new ComboBoxItem { Content = "English (EN)", Tag = "EN", IsSelected = cfg.Language == "EN" });
            cmbLang.Items.Add(new ComboBoxItem { Content = "Беларуская (BY)", Tag = "BY", IsSelected = cfg.Language == "BY" });
            sp.Children.Add(cmbLang);

            sp.Children.Add(new TextBlock
            {
                Text = "Внешний вид и диагностика",
                Foreground = System.Windows.Media.Brushes.LightSkyBlue,
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 12, 0, 4)
            });

            var btnAppearanceInSettings = new Button
            {
                Content = "🎨 Настроить оформление главного окна",
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(0, 0, 0, 6),
                Background = System.Windows.Media.Brushes.DarkSlateBlue,
                Foreground = System.Windows.Media.Brushes.White
            };
            btnAppearanceInSettings.Click += (_, _) => BtnAppearance_Click(this, new RoutedEventArgs());
            sp.Children.Add(btnAppearanceInSettings);

            var btnTrainingInSettings = new Button
            {
                Content = "🎓 Ознакомительный курс и подсказки по этапам",
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(0, 0, 0, 6),
                Background = System.Windows.Media.Brushes.Teal,
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.SemiBold,
                ToolTip = "Открыть краткий курс по XYZ, ЦММ, DTM/DSM, TIN, спутниковой геометрии и 2D/3D-сверке"
            };
            btnTrainingInSettings.Click += (_, _) => OpenTrainingGuide();
            sp.Children.Add(btnTrainingInSettings);

            var btnUploadDiagnosticsInSettings = new Button
            {
                Content = "☁️ Отправить диагностику в GitHub",
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(0, 0, 0, 6),
                Background = System.Windows.Media.Brushes.DarkSlateBlue,
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.SemiBold,
                ToolTip = "Собрать MD-журнал и выбранные диагностические данные; состав пакета будет показан перед отправкой"
            };
            btnUploadDiagnosticsInSettings.Click += async (_, _) => await UploadDiagnosticsToPrivateGitHubAsync();
            sp.Children.Add(btnUploadDiagnosticsInSettings);

            var tbPhoto3D = AddField("Путь к движку SfM (COLMAP.bat / colmap.exe):", cfg.PhotogrammetryExePath);
            var btnBrowseColmap = new Button
            {
                Content = "📂 Выбрать COLMAP.bat / colmap.exe",
                Padding = new Thickness(9, 5, 9, 5),
                Margin = new Thickness(0, 3, 0, 8),
                Background = System.Windows.Media.Brushes.SlateGray,
                Foreground = System.Windows.Media.Brushes.White
            };
            btnBrowseColmap.Click += (_, _) =>
            {
                string? currentDirectory = Path.GetDirectoryName(tbPhoto3D.Text.Trim());
                var filePicker = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "Выберите COLMAP.bat или colmap.exe",
                    Filter = "COLMAP launcher (*.bat;*.cmd;*.exe)|*.bat;*.cmd;*.exe|Batch files (*.bat;*.cmd)|*.bat;*.cmd|Executable (*.exe)|*.exe|All files (*.*)|*.*",
                    CheckFileExists = true,
                    InitialDirectory = !string.IsNullOrWhiteSpace(currentDirectory) && Directory.Exists(currentDirectory)
                        ? currentDirectory : AppDomain.CurrentDomain.BaseDirectory
                };
                if (filePicker.ShowDialog() == true)
                    tbPhoto3D.Text = filePicker.FileName;
            };
            sp.Children.Add(btnBrowseColmap);
            var tbOpenMvs = AddField("Папка OpenMVS\\bin (необязательно — программа ищет её автоматически):", cfg.OpenMvsBinDirectory);
            var btnBrowseOpenMvs = new Button
            {
                Content = "📂 Выбрать папку OpenMVS bin",
                Padding = new Thickness(9, 5, 9, 5),
                Margin = new Thickness(0, 3, 0, 8),
                Background = System.Windows.Media.Brushes.SlateGray,
                Foreground = System.Windows.Media.Brushes.White
            };
            btnBrowseOpenMvs.Click += (_, _) =>
            {
                var folderPicker = new Microsoft.Win32.OpenFolderDialog
                {
                    Title = "Выберите папку OpenMVS bin",
                    InitialDirectory = Directory.Exists(tbOpenMvs.Text) ? tbOpenMvs.Text : AppDomain.CurrentDomain.BaseDirectory
                };
                if (folderPicker.ShowDialog() == true)
                    tbOpenMvs.Text = folderPicker.FolderName;
            };
            sp.Children.Add(btnBrowseOpenMvs);
            var btnCheckGroundBackends = new Button
            {
                Content = "🔎 Проверить доступность GoPro / CUDA / CPU",
                Padding = new Thickness(9, 5, 9, 5),
                Margin = new Thickness(0, 0, 0, 8),
                Background = System.Windows.Media.Brushes.Teal,
                Foreground = System.Windows.Media.Brushes.White
            };
            btnCheckGroundBackends.Click += (_, _) =>
            {
                var detected = GroundDenseBackendDiscovery.Detect();
                string colmapPath = tbPhoto3D.Text.Trim();
                bool colmapFound = !string.IsNullOrWhiteSpace(colmapPath) && File.Exists(colmapPath);
                string openMvsBin = GroundDenseBackendDiscovery.FindOpenMvsBinDirectory(tbOpenMvs.Text);
                string status = colmapFound
                    ? "COLMAP: файл найден — " + colmapPath
                    : "COLMAP: НЕ НАЙДЕН. Выберите COLMAP.bat или colmap.exe; без него доступен только предварительный GPS-просмотр.";
                status += detected.NvidiaCudaDeviceDetected
                    ? "\nNVIDIA: " + detected.NvidiaDeviceName
                    : "\nNVIDIA/CUDA: не обнаружена — будет выбран CPU путь";
                status += string.IsNullOrWhiteSpace(openMvsBin)
                    ? "\nOpenMVS CPU: НЕ НАЙДЕН. Укажите папку уже установленного OpenMVS\\bin или установите его отдельно."
                    : "\nOpenMVS CPU: найден — " + openMvsBin;
                bool ready = colmapFound && !string.IsNullOrWhiteSpace(openMvsBin);
                MessageBox.Show(status + "\n\nЕсли вы только что выбрали пути, нажмите «Сохранить настройки».",
                    "Проверка движков GoPro", MessageBoxButton.OK,
                    ready ? MessageBoxImage.Information : MessageBoxImage.Warning);
            };
            sp.Children.Add(btnCheckGroundBackends);
            sp.Children.Add(new TextBlock
            {
                Text = "Для полноценной 3D-реконструкции нужны два движка: COLMAP (SfM — выберите COLMAP.bat или colmap.exe выше) и OpenMVS (плотное CPU-облако). COLMAP и OpenMVS не входят в дистрибутив ExpertNormCAD: используются уже установленные на компьютере внешние программы. Укажите их пути здесь. Если движок не найден или не запускается, программа может показать только предварительный GPS-просмотр — не принимайте его за готовое ортофото.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Media.Brushes.LightGray,
                FontSize = 10,
                Margin = new Thickness(0, 0, 0, 8)
            });

            // Отдельная инструкция установки OpenMVS CPU-only: пользователь скачивает официальный архив,
            // распаковывает его и указывает каталог с двумя CLI-файлами.
            var openMvsInstallPanel = new StackPanel
            {
                Margin = new Thickness(0, 4, 0, 12),
                Background = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(34, 39, 48))
            };
            openMvsInstallPanel.Children.Add(new TextBlock
            {
                Text = "🧩 OpenMVS 2.4.0 — CPU-only для Windows x64",
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                Foreground = System.Windows.Media.Brushes.LightSkyBlue,
                Margin = new Thickness(0, 0, 0, 6)
            });
            openMvsInstallPanel.Children.Add(new TextBlock
            {
                Text = "Для компьютеров без NVIDIA/CUDA. Скачайте официальный ZIP, распакуйте его в постоянную папку (например, C:\\Tools\\OpenMVS-2.4.0), затем нажмите «Выбрать папку OpenMVS bin» выше и укажите именно каталог, где лежат InterfaceCOLMAP.exe и DensifyPointCloud.exe. После этого нажмите «Проверить доступность GoPro / CUDA / CPU» и сохраните настройки. OpenMVS не включается в дистрибутив ExpertNormCAD. Сначала укажите уже установленную папку OpenMVS\\bin; скачивание ниже — отдельный запасной вариант только если движок действительно отсутствует.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Media.Brushes.White,
                Margin = new Thickness(0, 0, 0, 8)
            });
            var openMvsActions = new WrapPanel { Margin = new Thickness(0, 0, 0, 6) };
            var btnDownloadOpenMvs = new Button
            {
                Content = "⬇ Скачать OpenMVS 2.4.0 CPU-only",
                Padding = new Thickness(9, 5, 9, 5),
                Margin = new Thickness(0, 0, 8, 6),
                Background = System.Windows.Media.Brushes.SeaGreen,
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.SemiBold
            };
            btnDownloadOpenMvs.Click += (_, _) =>
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    "https://github.com/cdcseacave/openMVS/releases/download/v2.4.0/OpenMVS_Windows_x64.zip")
                { UseShellExecute = true });
            var btnCopyOpenMvsHash = new Button
            {
                Content = "📋 Копировать SHA-256",
                Padding = new Thickness(9, 5, 9, 5),
                Margin = new Thickness(0, 0, 0, 6),
                Background = System.Windows.Media.Brushes.SlateGray,
                Foreground = System.Windows.Media.Brushes.White
            };
            btnCopyOpenMvsHash.Click += (_, _) =>
            {
                Clipboard.SetText("0c31660c15c9ebc4c106873cf67564d9570d404aef7a6403451da1b6178b2167");
                MessageBox.Show("Контрольная сумма SHA-256 скопирована.", "OpenMVS 2.4.0",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            };
            openMvsActions.Children.Add(btnDownloadOpenMvs);
            openMvsActions.Children.Add(btnCopyOpenMvsHash);
            openMvsInstallPanel.Children.Add(openMvsActions);
            openMvsInstallPanel.Children.Add(new TextBlock
            {
                Text = "Архив: OpenMVS_Windows_x64.zip • 22 363 227 байт\nSHA-256: 0c31660c15c9ebc4c106873cf67564d9570d404aef7a6403451da1b6178b2167\nВажно: не скачивайте CUDA-вариант OpenMVS_Windows_x64_CUDA.7z для CPU-only установки.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Media.Brushes.LightGray,
                FontSize = 10
            });
            sp.Children.Add(openMvsInstallPanel);
            var dataSourcesPanel = new StackPanel { Margin = new Thickness(10, 4, 10, 8) };
            fieldTarget = dataSourcesPanel;
            var tbSatUrl = AddField("Свой XYZ URL ({z}, {x}, {y}, {quadkey}, {key}):", cfg.CustomSatelliteUrlTemplate);
            var tbPlanetaryUrl = AddField("Planetary Computer — шаблон XYZ из TileJSON ({z}, {x}, {y}):", cfg.PlanetaryComputerTileUrlTemplate);
            var tbSatKey = AddField("API-ключ MapTiler / пользовательского источника:", cfg.SatelliteApiKey);
            var tbTablets = AddField("Корневая папка дежурных планшетов Администрации:", cfg.AdminTabletsRootFolder);
            var tbMedia = AddField("Корневой архив фото GoPro / Insta360 / БПЛА:", cfg.FieldMediaRootFolder);
            var dataSourcesExpander = new Expander
            {
                Header = "🗺️ Геоданные и внешние источники (XYZ, API, планшеты, фото)",
                IsExpanded = false,
                Margin = new Thickness(0, 8, 0, 8),
                Padding = new Thickness(8, 5, 8, 5),
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(34, 39, 48)),
                Foreground = System.Windows.Media.Brushes.White,
                Content = dataSourcesPanel
            };
            sp.Children.Add(dataSourcesExpander);

            var organizationServerPanel = new StackPanel { Margin = new Thickness(10, 4, 10, 8) };
            fieldTarget = organizationServerPanel;
            var tbCompany = AddField("Наименование организации (для бланков писем):", cfg.CompanyName);
            var tbSigner = AddField("Подписант (должность и ФИО):", $"{cfg.SignerPosition} — {cfg.SignerName}");
            var tbDrillRate = AddField("Ставка ПИР: бурение ИГИ (руб./п.м.):", cfg.RateDrillingPerMeterRub.ToString(CultureInfo.InvariantCulture));

            var tbServerUrl = AddField("Адрес сервера Seafile (доступен через VPN Pritunl):", cfg.ServerUrl);
            var tbServerLogin = AddField("Логин на сервере (e-mail):", cfg.ServerLogin);

            var btnTestServer = new Button
            {
                Content = "🔌 Проверить связь с сервером",
                Margin = new Thickness(0, 10, 0, 0),
                Padding = new Thickness(12, 6, 12, 6),
                Background = System.Windows.Media.Brushes.SeaGreen,
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.Bold
            };
            btnTestServer.Click += async (_, _) =>
                await TestSeafileConnectionAsync(tbServerUrl.Text.Trim(), tbServerLogin.Text.Trim());
            organizationServerPanel.Children.Add(btnTestServer);
            var organizationServerExpander = new Expander
            {
                Header = "🏢 Организация, документы и сервер Seafile",
                IsExpanded = false,
                Margin = new Thickness(0, 0, 0, 8),
                Padding = new Thickness(8, 5, 8, 5),
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(34, 39, 48)),
                Foreground = System.Windows.Media.Brushes.White,
                Content = organizationServerPanel
            };
            sp.Children.Add(organizationServerExpander);
            fieldTarget = sp;

            var btnSave = new Button { Content = "💾 Сохранить настройки", Margin = new Thickness(0, 14, 0, 0), Padding = new Thickness(12, 6, 12, 6), Background = System.Windows.Media.Brushes.RoyalBlue, Foreground = System.Windows.Media.Brushes.White, FontWeight = FontWeights.Bold };
            btnSave.Click += (_, _) =>
            {
                if (cmbLang.SelectedItem is ComboBoxItem li && li.Tag is string lTag) cfg.Language = lTag;
                cfg.PhotogrammetryExePath = tbPhoto3D.Text.Trim();
                cfg.OpenMvsBinDirectory = tbOpenMvs.Text.Trim();
                cfg.CustomSatelliteUrlTemplate = tbSatUrl.Text.Trim();
                cfg.PlanetaryComputerTileUrlTemplate = tbPlanetaryUrl.Text.Trim();
                cfg.SatelliteApiKey = tbSatKey.Text.Trim();
                // Папка обновлений уже сохраняется при обзоре/проверке; здесь только переносим в профиль
                cfg.UpdatesFolder = AppSettingsManager.Current.UpdatesFolder ?? cfg.UpdatesFolder;
                cfg.AdminTabletsRootFolder = tbTablets.Text.Trim();
                cfg.FieldMediaRootFolder = tbMedia.Text.Trim();
                cfg.ServerUrl = tbServerUrl.Text.Trim();
                cfg.ServerLogin = tbServerLogin.Text.Trim();
                cfg.CompanyName = tbCompany.Text.Trim();
                _project.SenderHeader.CompanyName = cfg.CompanyName;
                if (double.TryParse(tbDrillRate.Text.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double dr)) cfg.RateDrillingPerMeterRub = dr;
                AppSettingsManager.Save();
                ApplyLanguageLabels(cfg.Language);
                dlg.DialogResult = true;
            };
            sp.Children.Add(btnSave);

            // === Обновление программы и очистка кэша ===
            sp.Children.Add(new TextBlock
            {
                Text = @"Дополнительная папка обновлений (GitHub Releases проверяется автоматически):",
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 10, 0, 4)
            });

            var updPathRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
            var tbUpdatesFolder = new TextBox
            {
                Text = AppUpdaterEngine.ResolveUpdatesFolder(),
                Width = 340,
                Margin = new Thickness(0, 0, 6, 0),
                Padding = new Thickness(4, 3, 4, 3)
            };

            var btnBrowseUpd = new Button { Content = "📂 Обзор...", Padding = new Thickness(8, 3, 8, 3) };
            btnBrowseUpd.Click += (_, _) =>
            {
                var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Выберите папку с обновлениями ExpertNormCAD" };
                if (dlg.ShowDialog() == true)
                {
                    tbUpdatesFolder.Text = dlg.FolderName;
                    AppSettingsManager.Current.UpdatesFolder = dlg.FolderName;
                    AppSettingsManager.Save();
                }
            };

            updPathRow.Children.Add(tbUpdatesFolder);
            updPathRow.Children.Add(btnBrowseUpd);
            sp.Children.Add(updPathRow);

            // Отдельный канал контрольных сборок: ZIP не заменяет установленную программу.
            sp.Children.Add(new TextBlock { Text = "КОНТРОЛЬНЫЕ СБОРКИ (ТЕСТОВЫЙ КАНАЛ)", Foreground = System.Windows.Media.Brushes.LightSkyBlue, FontSize = 12, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 14, 0, 4) });
            sp.Children.Add(new TextBlock { Text = "Промежуточные версии из ветки разработки. Программа сама найдёт последнюю успешно опубликованную сборку, скачает её и установит после вашего подтверждения. Проектные файлы и чертежи не входят в пакет.", TextWrapping = TextWrapping.Wrap, Foreground = System.Windows.Media.Brushes.LightGray, Margin = new Thickness(0, 0, 0, 6) });
            var controlBuildStatus = new TextBlock { Text = "Нажмите «Найти и установить свежую сборку». Доступны только контрольные сборки после успешного CI.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) }; sp.Children.Add(controlBuildStatus);
            ControlBuildInfo? latestControlBuild = null; var controlBuildButtons = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
            var btnCheckControlBuild = new Button { Content = "🔄 Найти и установить свежую сборку", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 8, 6), Background = System.Windows.Media.Brushes.DarkSlateBlue, Foreground = System.Windows.Media.Brushes.White, FontWeight = FontWeights.Bold };
            var btnDownloadControlBuild = new Button { Content = "⬇ Скачать ZIP отдельно", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 0, 6), Background = System.Windows.Media.Brushes.SeaGreen, Foreground = System.Windows.Media.Brushes.White, FontWeight = FontWeights.Bold, IsEnabled = false };
            btnCheckControlBuild.Click += async (_, _) =>
            {
                btnCheckControlBuild.IsEnabled = false;
                btnDownloadControlBuild.IsEnabled = false;
                UpdateProgressWindow? progressWindow = null;
                try
                {
                    controlBuildStatus.Text = "Ищем последнюю успешно собранную контрольную версию…";
                    var result = await AppUpdaterEngine.GetLatestControlBuildAsync();
                    latestControlBuild = result.Build;
                    if (latestControlBuild == null)
                    {
                        controlBuildStatus.Text = result.StatusMessage;
                        return;
                    }

                    controlBuildStatus.Text = $"{latestControlBuild.Name}\nОпубликована: {latestControlBuild.PublishedAt}\nТег: {latestControlBuild.Tag}\n{latestControlBuild.Notes}";
                    btnDownloadControlBuild.IsEnabled = true;

                    var answer = MessageBox.Show(
                        $"Найдена свежая контрольная сборка {latestControlBuild.Tag}.\n\n{latestControlBuild.Notes}\n\nСкачать её и автоматически заменить текущие файлы программы? Перед заменой установщик подготовит временную резервную копию и восстановит файлы при сбое. Проектные данные не входят в пакет программы.",
                        "Контрольная сборка ExpertNormCAD",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question);
                    if (answer != MessageBoxResult.Yes) return;

                    var manifest = new AppUpdateManifest
                    {
                        Version = latestControlBuild.Tag,
                        ReleaseDate = latestControlBuild.PublishedAt,
                        Notes = latestControlBuild.Notes,
                        PackageFileName = "ExpertNormCAD-Standard-win-x64.zip",
                        PackageDownloadUrl = latestControlBuild.DownloadUrl,
                        ReleasePageUrl = latestControlBuild.ReleasePageUrl
                    };
                    progressWindow = new UpdateProgressWindow(latestControlBuild.Tag) { Owner = dlg };
                    progressWindow.Show();
                    var progress = new Progress<UpdateProgress>(progressWindow.SetProgress);
                    var installed = await AppUpdaterEngine.InstallUpdateAndRestartAsync(
                        AppUpdaterEngine.ResolveUpdatesFolder(), manifest, progress);
                    progressWindow.Close();
                    progressWindow = null;
                    if (!installed.Ok)
                        MessageBox.Show(installed.Message, "Не удалось установить контрольную сборку", MessageBoxButton.OK, MessageBoxImage.Warning);
                    else
                        controlBuildStatus.Text = installed.Message;
                }
                catch (Exception ex)
                {
                    controlBuildStatus.Text = "Ошибка проверки/установки: " + ex.Message;
                    MessageBox.Show(ex.Message, "Контрольная сборка", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                finally
                {
                    progressWindow?.Close();
                    btnCheckControlBuild.IsEnabled = true;
                }
            };
            btnDownloadControlBuild.Click += async (_, _) =>
            {
                if (latestControlBuild == null) return;
                var save = new Microsoft.Win32.SaveFileDialog
                {
                    Title = "Сохранить контрольную сборку ExpertNormCAD",
                    FileName = $"ExpertNormCAD-{latestControlBuild.Tag}-win-x64.zip",
                    Filter = "ZIP-архив (*.zip)|*.zip",
                    DefaultExt = ".zip",
                    AddExtension = true
                };
                if (save.ShowDialog(dlg) != true) return;
                btnDownloadControlBuild.IsEnabled = false;
                UpdateProgressWindow? progressWindow = null;
                try
                {
                    progressWindow = new UpdateProgressWindow(latestControlBuild.Tag) { Owner = dlg };
                    progressWindow.Show();
                    var progress = new Progress<UpdateProgress>(progressWindow.SetProgress);
                    await AppUpdaterEngine.DownloadControlBuildAsync(latestControlBuild, save.FileName, progress);
                    MessageBox.Show($"Контрольная сборка скачана:\n{save.FileName}\n\nУстановленная программа не изменена.", "Загрузка завершена", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Не удалось скачать контрольную сборку: {ex.Message}", "Ошибка загрузки", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                finally
                {
                    progressWindow?.Close();
                    btnDownloadControlBuild.IsEnabled = latestControlBuild != null;
                }
            };
            controlBuildButtons.Children.Add(btnCheckControlBuild);
            controlBuildButtons.Children.Add(btnDownloadControlBuild);
            sp.Children.Add(controlBuildButtons);
            // Ручной откат к предыдущей установленной версии. Точки создаются перед каждым обновлением.
            sp.Children.Add(new TextBlock
            {
                Text = "ВОССТАНОВЛЕНИЕ ПРЕДЫДУЩЕЙ СБОРКИ",
                Foreground = System.Windows.Media.Brushes.LightSkyBlue,
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 14, 0, 4)
            });
            sp.Children.Add(new TextBlock
            {
                Text = "Перед каждым обновлением программа сохраняет отдельную копию текущей версии в профиле Windows. Здесь можно выбрать её и вернуть программу назад. Проекты, чертежи и пользовательские данные не заменяются.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Media.Brushes.LightGray,
                Margin = new Thickness(0, 0, 0, 6)
            });
            var rollbackRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
            var rollbackPicker = new ComboBox { Width = 340, MinHeight = 28, Margin = new Thickness(0, 0, 6, 0), Background = System.Windows.Media.Brushes.White, Foreground = System.Windows.Media.Brushes.Black };
            void RefreshRollbackPoints()
            {
                rollbackPicker.Items.Clear();
                foreach (var point in AppUpdaterEngine.GetRollbackPoints())
                {
                    rollbackPicker.Items.Add(new ComboBoxItem
                    {
                        Content = $"Версия {point.Version} — {point.CreatedUtc.ToLocalTime():dd.MM.yyyy HH:mm}",
                        Tag = point
                    });
                }
                if (rollbackPicker.Items.Count > 0) rollbackPicker.SelectedIndex = 0;
            }
            RefreshRollbackPoints();
            rollbackRow.Children.Add(rollbackPicker);
            var btnRefreshRollback = new Button { Content = "↻", ToolTip = "Обновить список копий", Padding = new Thickness(8, 3, 8, 3) };
            btnRefreshRollback.Click += (_, _) => RefreshRollbackPoints();
            rollbackRow.Children.Add(btnRefreshRollback);
            sp.Children.Add(rollbackRow);
            var btnRollback = new Button
            {
                Content = "↶ Вернуть предыдущую сборку",
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(0, 0, 0, 8),
                Background = System.Windows.Media.Brushes.DarkOrange,
                Foreground = System.Windows.Media.Brushes.Black,
                FontWeight = FontWeights.Bold,
                IsEnabled = rollbackPicker.Items.Count > 0
            };
            rollbackPicker.SelectionChanged += (_, _) => btnRollback.IsEnabled = rollbackPicker.SelectedItem is ComboBoxItem item && item.Tag is AppUpdaterEngine.RollbackPointInfo;
            btnRollback.Click += async (_, _) =>
            {
                if (rollbackPicker.SelectedItem is not ComboBoxItem item || item.Tag is not AppUpdaterEngine.RollbackPointInfo point) return;
                var answer = MessageBox.Show(
                    $"Вернуть ExpertNormCAD к версии {point.Version}, сохранённой {point.CreatedUtc.ToLocalTime():dd.MM.yyyy HH:mm}?\\n\\nПрограмма закроется и запустится снова. Текущие проекты и пользовательские данные не затрагиваются.",
                    "Подтверждение отката",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (answer != MessageBoxResult.Yes) return;
                btnRollback.IsEnabled = false;
                var result = await AppUpdaterEngine.RollbackAndRestartAsync(point);
                if (!result.Ok)
                {
                    MessageBox.Show(result.Message, "Не удалось выполнить откат", MessageBoxButton.OK, MessageBoxImage.Warning);
                    btnRollback.IsEnabled = true;
                }
            };
            sp.Children.Add(btnRollback);
            if (rollbackPicker.Items.Count == 0)
                sp.Children.Add(new TextBlock { Text = "Резервных копий пока нет. Первая копия появится автоматически перед следующим обновлением.", TextWrapping = TextWrapping.Wrap, Foreground = System.Windows.Media.Brushes.Khaki, Margin = new Thickness(0, 0, 0, 8) });

            var actionBtnsRow = new WrapPanel { Margin = new Thickness(0, 2, 0, 8) };

            var btnCheckUpdate = new Button
            {
                Content = "🔄 Проверить и установить обновление",
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(0, 0, 8, 6),
                Background = System.Windows.Media.Brushes.SteelBlue,
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.Bold
            };
            btnCheckUpdate.Click += async (_, _) =>
            {
                string folder = tbUpdatesFolder.Text.Trim();
                AppSettingsManager.Current.UpdatesFolder = folder;
                AppSettingsManager.Save();

                // Сначала проверяем официальный GitHub Release, затем — прежнюю локальную/сетевую папку.
                var githubCheck = await AppUpdaterEngine.CheckForGitHubUpdatesAsync();
                var localCheck = AppUpdaterEngine.CheckForUpdates(folder);
                var check = githubCheck;

                if (localCheck.HasUpdate && localCheck.Manifest != null &&
                    (!githubCheck.HasUpdate || githubCheck.Manifest == null ||
                     (Version.TryParse(localCheck.Manifest.Version, out var localVersion) &&
                      Version.TryParse(githubCheck.Manifest.Version, out var githubVersion) &&
                      localVersion > githubVersion)))
                {
                    check = localCheck;
                }

                if (!check.HasUpdate || check.Manifest == null)
                {
                    string status = githubCheck.StatusMessage;
                    if (!string.IsNullOrWhiteSpace(localCheck.StatusMessage))
                        status += "\n\nЛокальный источник: " + localCheck.StatusMessage;
                    MessageBox.Show(status, "Обновление ExpertNormCAD",
                        MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                var ask = MessageBox.Show(
                    $"{check.StatusMessage}\nДата: {check.Manifest.ReleaseDate}\n\n" +
                    $"Изменения:\n{check.Manifest.Notes}\n\n" +
                    "Да — скачать и установить автоматически. Нет — открыть страницу исправлений на GitHub. Отмена — закрыть.",
                    "Доступно обновление ExpertNormCAD",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question);

                if (ask == MessageBoxResult.Yes)
                {
                    var updateWindow = new UpdateProgressWindow(check.Manifest.Version) { Owner = this };
                    updateWindow.Show();
                    var updateProgress = new Progress<UpdateProgress>(updateWindow.SetProgress);
                    var inst = await AppUpdaterEngine.InstallUpdateAndRestartAsync(folder, check.Manifest, updateProgress);
                    updateWindow.Close();
                    if (!inst.Ok) MessageBox.Show(inst.Message, "Ошибка обновления");
                }
                else if (ask == MessageBoxResult.No && !string.IsNullOrWhiteSpace(check.Manifest.ReleasePageUrl))
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(check.Manifest.ReleasePageUrl)
                    {
                        UseShellExecute = true
                    });
                }
            };

            var btnDiagnosticsUpload = new Button
            {
                Content = "📤 Отправить диагностику",
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(0, 0, 8, 6),
                Background = System.Windows.Media.Brushes.DarkSlateBlue,
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.Bold,
                ToolTip = "Собрать MD-журналы, ошибки и выбранные экспорты и отправить в приватный GitHub-репозиторий"
            };
            btnDiagnosticsUpload.Click += async (_, _) => await UploadDiagnosticsFromSettingsAsync();

            var btnClearCache = new Button
            {
                Content = "🧹 Очистить кэш чертежей, PDF и спутниковых тайлов",
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(0, 0, 0, 6),
                Background = System.Windows.Media.Brushes.DarkRed,
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.Bold
            };
            btnClearCache.Click += (_, _) =>
            {
                var askClear = MessageBox.Show(
                    "Будут удалены локальные спутниковые тайлы всех провайдеров и уровней Z, региональные манифесты, " +
                    "а также кэш разбора чертежей и PDF. Исходные проекты и DXF/DWG не затрагиваются. Продолжить?",
                    "Полная очистка кэша",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (askClear != MessageBoxResult.Yes) return;

                var (count, mb) = Parsers.UniversalFileImporter.ClearAllParseCaches();
                var satellite = GeoAndRasterEngine.ClearSatelliteCache();
                double satelliteMb = satellite.BytesFreed / (1024.0 * 1024.0);
                MessageBox.Show(
                    $"Кэш разбора очищен: {count} файлов, {mb:F1} МБ.\n" +
                    $"Спутниковый кэш: {satellite.FilesDeleted} файлов, {satelliteMb:F1} МБ.\n" +
                    (satellite.Success
                        ? "Тайлы и манифесты удалены. При следующем просмотре или загрузке они будут получены заново."
                        : "При очистке спутникового кэша возникла ошибка: " + satellite.Message),
                    "Результат очистки кэша",
                    MessageBoxButton.OK,
                    satellite.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
            };

            actionBtnsRow.Children.Add(btnCheckUpdate);
            actionBtnsRow.Children.Add(btnDiagnosticsUpload);
            actionBtnsRow.Children.Add(btnClearCache);
            sp.Children.Add(actionBtnsRow);

            var btnRebuild = new Button { Content = "🔨 Применить правки и перезапустить (без VS)", Margin = new Thickness(0, 8, 0, 0), Padding = new Thickness(12, 6, 12, 6), Background = System.Windows.Media.Brushes.SeaGreen, Foreground = System.Windows.Media.Brushes.White, FontWeight = FontWeights.Bold };
            btnRebuild.Click += BtnApplyAndRestart_Click;
            sp.Children.Add(btnRebuild);

            var btnExportLogInSettings = new Button
            {
                Content = "📟 Выгрузить полный лог программы (.md)",
                Margin = new Thickness(0, 8, 0, 0),
                Padding = new Thickness(12, 6, 12, 6),
                Background = System.Windows.Media.Brushes.SlateBlue,
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.Bold
            };
            btnExportLogInSettings.Click += (_, _) => ExportFullProgramLogWithPicker();
            sp.Children.Add(btnExportLogInSettings);

            scroll.Content = sp;
            dlg.Content = scroll;

            if (dlg.ShowDialog() == true)
                TxtStatus.Text = "Настройки сохранены в app_settings.json.";
        }


        /// <summary>Результат поиска посторонних кластеров — удаление выполняется только после подтверждения.</summary>
        private sealed class ForeignCadClusterPlan
        {
            public int IslandsTotal;
            public int DoomedIslands;
            public int DoomedEntities;
            public int MainIslandEntities;
            public readonly HashSet<CadPolylineEntity> Entities = new();
            public readonly HashSet<(long Cx, long Cy)> Cells = new();
        }

        /// <summary>
        /// Ищет посторонние объекты (чужой участок, отдельно стоящую КНС) без удаления.
        /// Геометрия разбивается на связные «острова» по сетке 250×250 м; удаляются только острова,
        /// которые одновременно малы (≤ 15% сущностей) и удалены от главного более чем на 2,5 км.
        /// При сильной фрагментации чертежа (> 25 островов) фильтр не применяется вовсе.
        /// </summary>
        private static ForeignCadClusterPlan? PlanForeignCadClusterRemoval(UnifiedProjectModel project)
        {
            if (project.CadEntities.Count < 20) return null;

            const double cellSize = 250.0;
            var cellToEntities = new Dictionary<(long Cx, long Cy), List<CadPolylineEntity>>();

            foreach (var en in project.CadEntities)
            {
                if (en.Points.Count == 0) continue;
                var visitedCells = new HashSet<(long, long)>();
                foreach (var p in en.Points)
                {
                    if (double.IsNaN(p.X) || double.IsNaN(p.Y)) continue;
                    var cell = ((long)Math.Floor(p.X / cellSize), (long)Math.Floor(p.Y / cellSize));
                    if (visitedCells.Add(cell))
                    {
                        if (!cellToEntities.TryGetValue(cell, out var list))
                        {
                            list = new List<CadPolylineEntity>();
                            cellToEntities[cell] = list;
                        }
                        list.Add(en);
                    }
                }
            }

            if (cellToEntities.Count <= 1) return null;

            var visitedAllCells = new HashSet<(long Cx, long Cy)>();
            var islands = new List<(HashSet<(long Cx, long Cy)> Cells, HashSet<CadPolylineEntity> Entities)>();

            foreach (var startCell in cellToEntities.Keys)
            {
                if (!visitedAllCells.Add(startCell)) continue;

                var compCells = new HashSet<(long Cx, long Cy)> { startCell };
                var compEntities = new HashSet<CadPolylineEntity>();
                var queue = new Queue<(long Cx, long Cy)>();
                queue.Enqueue(startCell);

                while (queue.Count > 0)
                {
                    var cur = queue.Dequeue();
                    if (cellToEntities.TryGetValue(cur, out var ents))
                    {
                        foreach (var e in ents) compEntities.Add(e);
                    }

                    // Связность через 2 ячейки (≈500 м): разреженная графика одного объекта
                    // не распадается на тысячи «островов», а посторонний участок через километры
                    // пустоты по-прежнему остаётся отдельным островом.
                    for (long dx = -2; dx <= 2; dx++)
                    {
                        for (long dy = -2; dy <= 2; dy++)
                        {
                            if (dx == 0 && dy == 0) continue;
                            var nb = (cur.Cx + dx, cur.Cy + dy);
                            if (cellToEntities.ContainsKey(nb) && visitedAllCells.Add(nb))
                            {
                                compCells.Add(nb);
                                queue.Enqueue(nb);
                            }
                        }
                    }
                }

                if (compEntities.Count > 0)
                    islands.Add((compCells, compEntities));
            }

            if (islands.Count <= 1) return null;

            // Защита 1: сильно фрагментированный чертёж — эвристика недостоверна, ничего не удаляем
            if (islands.Count > 25)
            {
                ExpertNormCAD.Engines.SessionBlackBoxLogger.Log(
                    "Фильтр объектов",
                    $"Фильтр пропущен: геометрия фрагментирована ({islands.Count} островов) — удаление отменено, чтобы не потерять данные.");
                return null;
            }

            var titleKeywords = ExtractCanonicalObjectKeywords(project);

            int bestIndex = 0;
            double bestScore = double.MinValue;

            for (int i = 0; i < islands.Count; i++)
            {
                var isl = islands[i];
                int uniqueFiles = isl.Entities
                    .Select(e => e.SourceFileName)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count();

                int keywordHits = 0;
                if (titleKeywords.Count > 0)
                {
                    foreach (var lbl in project.TextLabels)
                    {
                        if (string.IsNullOrWhiteSpace(lbl.Text)) continue;
                        var lCell = ((long)Math.Floor(lbl.X / cellSize), (long)Math.Floor(lbl.Y / cellSize));
                        if (!isl.Cells.Contains(lCell)) continue;

                        string lowLbl = lbl.Text.ToLowerInvariant();
                        foreach (var kw in titleKeywords)
                        {
                            if (lowLbl.Contains(kw))
                            {
                                keywordHits++;
                                break;
                            }
                        }
                    }
                }

                double score = keywordHits * 500.0 + uniqueFiles * 200.0 + Math.Min(5000, isl.Entities.Count);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestIndex = i;
                }
            }

            var mainIsland = islands[bestIndex];
            double mainCx = mainIsland.Cells.Average(c => (c.Cx + 0.5) * cellSize);
            double mainCy = mainIsland.Cells.Average(c => (c.Cy + 0.5) * cellSize);
            const double farRadiusSq = 2500.0 * 2500.0;

            var plan = new ForeignCadClusterPlan
            {
                IslandsTotal = islands.Count,
                MainIslandEntities = mainIsland.Entities.Count
            };

            for (int i = 0; i < islands.Count; i++)
            {
                if (i == bestIndex) continue;

                var isl = islands[i];

                // Защита 2: крупный фрагмент — это часть того же чертежа, не трогаем
                if (isl.Entities.Count > project.CadEntities.Count * 0.15) continue;

                // Защита 3: удалённость от центра главного острова
                double cx = isl.Cells.Average(c => (c.Cx + 0.5) * cellSize);
                double cy = isl.Cells.Average(c => (c.Cy + 0.5) * cellSize);
                if ((cx - mainCx) * (cx - mainCx) + (cy - mainCy) * (cy - mainCy) <= farRadiusSq) continue;

                plan.DoomedIslands++;
                foreach (var c in isl.Cells) plan.Cells.Add(c);
                foreach (var e in isl.Entities) plan.Entities.Add(e);
            }

            plan.DoomedEntities = plan.Entities.Count;
            return plan.DoomedIslands > 0 ? plan : null;
        }

        /// <summary>Применяет ранее найденный план удаления посторонних кластеров (вызывается после подтверждения).</summary>
        private static void ApplyForeignCadClusterRemoval(UnifiedProjectModel project, ForeignCadClusterPlan plan)
        {
            int beforeCount = project.CadEntities.Count;

            project.CadEntities.RemoveAll(en => en.Points.Count > 0 && plan.Entities.Contains(en));
            project.TextLabels.RemoveAll(lbl =>
            {
                var lCell = ((long)Math.Floor(lbl.X / 250.0), (long)Math.Floor(lbl.Y / 250.0));
                return plan.Cells.Contains(lCell);
            });

            int removed = beforeCount - project.CadEntities.Count;
            ExpertNormCAD.Engines.SessionBlackBoxLogger.Log(
                "Фильтр объектов",
                $"Пользователь подтвердил удаление посторонних островов: {plan.DoomedIslands} из {plan.IslandsTotal} (сущностей: {removed}, основной остров — {plan.MainIslandEntities}).");
        }



        /// <summary>
        /// Ключевые слова названия объекта из первых страниц ПЗ/ТЗ — для выбора «главного» острова.
        /// </summary>
        private static HashSet<string> ExtractCanonicalObjectKeywords(UnifiedProjectModel project)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "объект", "участок", "дороги", "автомобильной", "реконструкция", "строительство",
                "капитальный", "ремонт", "мост", "мостовой", "переход", "через", "реку", "районе",
                "города", "края", "раздел", "проект", "документация", "изм", "лист", "схема", "план"
            };

            var headerTexts = project.ReportSections
                .Where(s => s.PageOrSectionNumber <= 3 && !string.IsNullOrWhiteSpace(s.RawText))
                .Select(s => s.RawText!)
                .Take(10)
                .ToList();

            foreach (var txt in headerTexts)
            {
                var m = System.Text.RegularExpressions.Regex.Match(txt,
                    @"(?:Наименование\s*объекта|Объект\s*капитального\s*строительства)\s*[:—-]\s*([^\r\n]{10,160})",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                if (!m.Success) continue;

                foreach (System.Text.RegularExpressions.Match wm in System.Text.RegularExpressions.Regex.Matches(m.Groups[1].Value, @"[а-яА-ЯёЁ]{5,}"))
                {
                    string w = wm.Value.ToLowerInvariant();
                    if (!stopWords.Contains(w))
                        result.Add(w.Length > 6 ? w[..6] : w);
                }
                if (result.Count >= 3) break;
            }

            return result;
        }

        private const int MaxRememberedObjectSelections = 30;

        private static List<string> GetSavedObjectSelection(string folderPath)
        {
            try
            {
                var map = AppSettingsManager.Current.ObjectSelectionByFolder;
                if (map == null) return new List<string>();
                foreach (var kv in map)
                {
                    if (string.Equals(kv.Key, folderPath, StringComparison.OrdinalIgnoreCase))
                        return kv.Value?.Where(File.Exists).ToList() ?? new List<string>();
                }
            }
            catch { }
            return new List<string>();
        }

        private static void SaveObjectSelection(string folderPath, List<string> files)
        {
            try
            {
                var map = AppSettingsManager.Current.ObjectSelectionByFolder;
                if (map == null)
                {
                    map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                    AppSettingsManager.Current.ObjectSelectionByFolder = map;
                }

                string? existingKey = map.Keys.FirstOrDefault(k => string.Equals(k, folderPath, StringComparison.OrdinalIgnoreCase));
                if (existingKey != null) map.Remove(existingKey);
                map[folderPath] = new List<string>(files);

                // Не раздуваем настройки: держим только последние N папок
                while (map.Count > MaxRememberedObjectSelections)
                    map.Remove(map.Keys.First());

                AppSettingsManager.Save();
            }
            catch { }
        }

        /// <summary>
        /// Быстрая сборка результата «харвеста» из уже загруженного комплекта (_project):
        /// без повторного чтения PDF и без 35-страничного OCR. Используется кнопками «Аудит» и «Отчёт».
        /// </summary>
        private static DossierHarvestResult BuildHarvestFromLoadedProject(UnifiedProjectModel project, string? fallbackFolder)
        {
            var harvest = new DossierHarvestResult
            {
                RootFolder = project.LoadedFolderPaths.FirstOrDefault() ?? fallbackFolder ?? string.Empty,
                TotalFilesScanned = project.SourceFiles.Count
            };

            var sectionsByFile = project.ReportSections
                .Where(s => !string.IsNullOrWhiteSpace(s.SourceFile))
                .GroupBy(s => s.SourceFile!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.OrderBy(x => x.PageOrSectionNumber).ToList(), StringComparer.OrdinalIgnoreCase);

            var rxCode = new Regex(@"\b\d{2}\.\d{3}-\d{2}\b", RegexOptions.Compiled);
            var rxNorm = new Regex(@"(?:СП|СНиП|ГОСТ(?:\s+Р)?)\s*[\d.]+(?:-\d{2,4})?", RegexOptions.Compiled);

            foreach (var src in project.SourceFiles)
            {
                sectionsByFile.TryGetValue(src.FileName, out var secs);
                string fullText = secs != null && secs.Count > 0
                    ? string.Join("\n", secs.Select(x =>
                        $"\n--- Страница {x.PageOrSectionNumber} ---\n" + (x.RawText ?? string.Empty)))
                    : string.Empty;

                bool usedOcr = (src.Summary ?? string.Empty).Contains("OCR", StringComparison.OrdinalIgnoreCase) ||
                               (secs?.Any(x => (x.Title ?? string.Empty).Contains("OCR", StringComparison.OrdinalIgnoreCase)) ?? false);

                long size = src.FileSizeBytes;
                if (size <= 0)
                {
                    try { if (File.Exists(src.FilePath)) size = new FileInfo(src.FilePath).Length; } catch { }
                }

                string baseName = Path.GetFileNameWithoutExtension(src.FileName);
                var vol = new Engines.HarvestedVolume
                {
                    FilePath = src.FilePath,
                    FileName = src.FileName,
                    RelativePath = src.FileName,
                    Category = src.DetectedDiscipline ?? string.Empty,
                    SizeBytes = size,
                    StatusNote = src.Summary ?? string.Empty,
                    SummarySnippet = fullText.Length > 1500 ? fullText[..1500] : fullText,
                    FullText = fullText,
                    Revision = 0
                };

                // Восстанавливаем шифр и нормативные ссылки, иначе проверки шифров/нормативов ослепнут
                foreach (Match cm in rxCode.Matches(baseName + "\n" + (fullText.Length > 2500 ? fullText[..2500] : fullText)))
                {
                    if (!vol.ProjectCodes.Any(c => string.Equals(c, cm.Value, StringComparison.OrdinalIgnoreCase)))
                        vol.ProjectCodes.Add(cm.Value);
                }

                foreach (Match nm in rxNorm.Matches(fullText))
                {
                    string norm = Regex.Replace(nm.Value, @"\s+", " ").Trim();
                    if (!vol.NormReferences.Any(r => string.Equals(r, norm, StringComparison.OrdinalIgnoreCase)))
                        vol.NormReferences.Add(norm);
                }

                if (usedOcr && fullText.Length < 200)
                    vol.IsScanOrEmpty = true;

                // Локальные дефекты (как в полном харвестере): без них проверки единиц и опечаток мертвы
                string extLow = Path.GetExtension(src.FileName).ToLowerInvariant();
                bool isOffice = extLow is ".docx" or ".xlsx" or ".xlsm";

                if (src.FileName.Contains("!!!") || Regex.IsMatch(src.FileName, @"^\d+,\d+"))
                    vol.LocalDefects.Add($"Черновое/неформатное имя файла для экспертизы: «{src.FileName}»");

                // Коммерческие предложения, счета и прайсы — не проектная документация:
                // опечатки и единицы в них не являются замечаниями к ПД.
                bool isCommercial = Regex.IsMatch(src.FileName, @"(?:КП|ТКП|Счет|Счёт|Коммерческ|прайс|предложени)", RegexOptions.IgnoreCase);

                if (!isCommercial && fullText.Length > 0)
                {
                    // Опечатки — только в Word/Excel: в OCR это ошибки распознавания, а не автора
                    if (isOffice)
                    {
                        foreach (Match typo in Regex.Matches(fullText, @"\b(?:склдирован\w*|щебенест\w*|дейсвтующ\w*)\b", RegexOptions.IgnoreCase))
                            vol.LocalDefects.Add($"Опечатка в тексте: «{typo.Value}»");
                    }

                    // мм² — ошибка только для труб/футляров (диаметр), но не для кабелей и сечений жил
                    foreach (Match unitErr in Regex.Matches(fullText,
                        @"(?:диаметр\w*|труб\w*|футляр\w*|(?<![А-Яа-я])Ду)\s*[^\n]{0,40}?\b\d{2,4}\s*мм2\b",
                        RegexOptions.IgnoreCase))
                    {
                        int uAt = Math.Max(0, unitErr.Index - 80);
                        string uCtx = fullText.Substring(uAt, Math.Min(fullText.Length - uAt, unitErr.Length + 140));
                        if (Regex.IsMatch(uCtx, @"кабел\w*|провод\w*|жил\w*|сечен\w*|зажим\w*|клемм\w*", RegexOptions.IgnoreCase))
                            continue;
                        vol.LocalDefects.Add($"Неверная единица измерения диаметра (указана площадь мм²): «{unitErr.Value}»");
                    }

                    if (isOffice)
                    {
                        foreach (Match spErr in Regex.Matches(fullText, @"\bСП\s*\d{5,}\.\d{4}\b", RegexOptions.IgnoreCase))
                        {
                            // «399.1325800.2018» — легитимный код СП, а не пропущенная точка
                            if (spErr.Value.Contains("1325800", StringComparison.Ordinal)) continue;
                            vol.LocalDefects.Add($"Опечатка в номере СП (пропущена точка): «{spErr.Value}»");
                        }
                    }
                }

                harvest.ActiveVolumes.Add(vol);
            }

            harvest.CrossVolumeAlerts.Add($"Быстрый режим: аудит выполнен по загруженному комплекту ({project.SourceFiles.Count} файлов) без повторного чтения PDF.");
            return harvest;
        }

        /// <summary>Markdown-пакет для ИИ: используется, когда харвест собран из памяти (без MarkdownReport).</summary>
        private static string BuildFallbackPipelineMarkdown(DossierHarvestResult harvest, TechnicalAuditReport audit)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"# Пакет ПД для ИИ — {Path.GetFileName(harvest.RootFolder)}");
            sb.AppendLine();
            sb.AppendLine($"Дата: {DateTime.Now:dd.MM.yyyy HH:mm} | Основной шифр: {audit.MainProjectCode}");
            sb.AppendLine($"Томов: {harvest.ActiveVolumes.Count} | Замечаний: {audit.Items.Count} " +
                          $"(критично: {audit.Items.Count(i => i.Risk == ExpertiseRiskLevel.CriticalRefusal)}, " +
                          $"на грани: {audit.Items.Count(i => i.Risk == ExpertiseRiskLevel.BorderlineMargin)})");
            sb.AppendLine();
            sb.AppendLine("## Тома комплекта");
            foreach (var v in harvest.ActiveVolumes.OrderBy(v => v.FileName, StringComparer.OrdinalIgnoreCase))
            {
                string len = string.IsNullOrEmpty(v.FullText) ? "нет текста" : $"{v.FullText.Length} симв.";
                sb.AppendLine($"- **{v.FileName}** — {v.Category}; {len}; {v.StatusNote}");
            }

            sb.AppendLine();
            sb.AppendLine("## Ведомость замечаний");
            foreach (var item in audit.Items.OrderBy(i => i.Risk))
            {
                sb.AppendLine();
                sb.AppendLine($"### [{item.Risk}] {item.Category}");
                sb.AppendLine($"- Где: {item.Location}");
                sb.AppendLine($"- Факт: {item.FoundIssue}");
                sb.AppendLine($"- Как должно быть: {item.HowItShouldBe}");
                sb.AppendLine($"- Действие: {item.ActionToFix}");
            }

            return sb.ToString();
        }

        private async void BtnApplyAndRestart_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string? dir = AppDomain.CurrentDomain.BaseDirectory;
                string? csproj = null;
                while (!string.IsNullOrEmpty(dir))
                {
                    var found = Directory.GetFiles(dir, "ExpertNormCAD.csproj").FirstOrDefault();
                    if (found != null) { csproj = found; break; }
                    dir = Directory.GetParent(dir)?.FullName;
                }

                if (string.IsNullOrEmpty(csproj))
                {
                    MessageBox.Show("Не найден файл проекта ExpertNormCAD.csproj рядом с программой.", "Пересборка");
                    return;
                }

                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "dotnet",
                    Arguments = $"build \"{csproj}\" -c Debug",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                    StandardOutputEncoding = System.Text.Encoding.UTF8,
                    StandardErrorEncoding = System.Text.Encoding.UTF8
                };
                psi.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";

                using var proc = System.Diagnostics.Process.Start(psi);
                if (proc == null) return;

                string output = await proc.StandardOutput.ReadToEndAsync();
                string err = await proc.StandardError.ReadToEndAsync();
                await proc.WaitForExitAsync();

                if (proc.ExitCode != 0)
                {
                    MessageBox.Show($"Ошибка компиляции:\n{err}\n{output}", "Сбой обновления");
                    return;
                }

                string exePath = Environment.ProcessPath ?? System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName ?? "";
                if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exePath) { UseShellExecute = true });
                    Application.Current.Shutdown();
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Ошибка перезапуска: {ex.Message}", "Сбой обновления");
            }
        }

        private void ApplyLanguageLabels(string lang)
        {
            if (BtnAppSettings == null) return;
            BtnAppSettings.Content = lang == "EN" ? "⚙️ Settings" : (lang == "BY" ? "⚙️ Налады" : "⚙️ Настр");
        }


        private void BtnDrawFragment3D_Click(object sender, RoutedEventArgs e)
        {
            if (_project.Is3DViewMode)
            {
                _project.Is3DViewMode = false;
                BtnToggle3D.Content = "3D: ВЫКЛ";
                Toolbar3D.Visibility = Visibility.Collapsed;
            }
            PhotogrammetryEngine.FragmentLassoPolygon.Clear();
            _isDrawingLasso3D = !_isDrawingLasso3D;
            BtnDrawFragment3D.Content = _isDrawingLasso3D
                ? "🖍 Фото-3D: ОБВОДКА ВКЛ"
                : "🖍 Фото-3D: участок";
            TxtStatus.Text = _isDrawingLasso3D
                ? "Отдельный инструмент фотограмметрии: удерживайте ЛКМ и обведите участок, затем отпустите. Esc отменяет; это не этап 2D-векторизации."
                : "Обводка участка для фото-3D отменена.";
            CadCanvas.InvalidateVisual();
        }

        private System.Windows.Threading.DispatcherTimer? _photoRunTimer;
        private DateTime _photoRunStart;
        private int _photoRunFrames;
        private double _photoRunEstimateSec;

        /// <summary>
        /// Оценка времени сшивки по фактическим замерам на этом ПК:
        /// 23 кадра — 2:05, 31 — 2:24, 47 — 5:34. Отсюда T ≈ 0,15·N² сек + 1,5 сек на кадр
        /// плюс 3 минуты на уравнивание и рендер.
        /// </summary>
        private static double EstimateStitchSeconds(int frames)
        {
            if (frames < 3) return 0.0;
            return 0.15 * frames * frames + 1.5 * frames + 180.0;
        }

        private static string FormatDuration(double seconds)
        {
            if (seconds <= 0) return "0 с";
            if (seconds < 60) return $"{(int)Math.Round(seconds)} с";
            int totalMinutes = (int)Math.Round(seconds / 60.0);
            if (totalMinutes < 60) return $"{totalMinutes} мин";
            return $"{totalMinutes / 60} ч {totalMinutes % 60:00} мин";
        }

        private void StartPhotoRunTimer(int frames)
        {
            StopPhotoRunTimer();
            _photoRunFrames = frames;
            _photoRunEstimateSec = EstimateStitchSeconds(frames);
            _photoRunStart = DateTime.Now;

            _photoRunTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _photoRunTimer.Tick += (s, e) => UpdatePhotoRunProgress();
            _photoRunTimer.Start();
            UpdatePhotoRunProgress();
        }

        private void StopPhotoRunTimer()
        {
            if (_photoRunTimer != null)
            {
                _photoRunTimer.Stop();
                _photoRunTimer = null;
            }
        }

        private void UpdatePhotoRunProgress()
        {
            double elapsed = (DateTime.Now - _photoRunStart).TotalSeconds;
            double remaining = Math.Max(0.0, _photoRunEstimateSec - elapsed);
            double fraction = _photoRunEstimateSec > 0 ? Math.Clamp(elapsed / _photoRunEstimateSec, 0.0, 1.0) : 0.0;

            OverlayProgressBar.IsIndeterminate = false;
            OverlayProgressBar.Minimum = 0;
            OverlayProgressBar.Maximum = 100;
            OverlayProgressBar.Value = fraction * 100.0;

            TxtOverlayTitle.Text =
                $"Сшивка {_photoRunFrames} кадров · прошло {FormatDuration(elapsed)} · осталось ~{FormatDuration(remaining)}";
        }

        /// <summary>
        /// Автопривязка по полевой съёмке: собрать из чертежа опорные точки (люки, углы, бордюры)
        /// и показать состав. Сама посадка выполняется при сшивке — по этим точкам, а не только по GPS.
        /// </summary>
        private void BtnAutoTieSurvey_Click(object sender, RoutedEventArgs e)
        {
            int total = PhotogrammetryEngine.ExtractDxfControlPoints(_project);
            if (total == 0)
            {
                MessageBox.Show(
                    "В загруженных чертежах не нашлось опорных точек.\n\n" +
                    "Опорными считаются:\n" +
                    "  • точки на слоях люк / колод / коллек / смотров / камер;\n" +
                    "  • точки на слоях угол / борд / бров / привяз;\n" +
                    "  • замкнутые квадраты 0,4–1,25 м (люки, нарисованные контуром);\n" +
                    "  • углы контуров зданий и бордюров.\n\n" +
                    "Если чертёж не загружен как источник — точек не будет.",
                    "Автопривязка по съёмке");
                return;
            }

            var byKind = PhotogrammetryEngine.DxfControlPoints
                .GroupBy(p => p.Kind)
                .OrderByDescending(g => g.Count())
                .Select(g => $"  • {g.Key}: {g.Count()}")
                .ToArray();

            TxtStatus.Text = $"Автопривязка по съёмке: опорных точек найдено {total}.";
            MessageBox.Show(
                $"Найдено опорных точек: {total}\n\n{string.Join("\n", byKind)}\n\n" +
                "При следующей сшивке посадка уточнится по этим точкам: программа найдёт каждую " +
                "в облаке, возьмёт медиану остатков и сдвинет модель к чертежу.",
                "Автопривязка по съёмке");
        }

        private async void BtnBuildPhoto3D_Click(object sender, RoutedEventArgs e)
        {
            // Опорные точки полевой съёмки — чтобы посадка шла по люкам и углам, а не только по GPS
            PhotogrammetryEngine.ExtractDxfControlPoints(_project);

            var frames = PhotogrammetryEngine.PreparePolygonFrames(_project, true, null);
            if (frames.Length < 3)
            {
                MessageBox.Show("В выделенном фрагменте или проекте меньше 3 кадров БПЛА.", "Фото-3D");
                return;
            }

            BusyOverlay.Visibility = Visibility.Visible;
            OverlayProgressBar.IsIndeterminate = true;

            // Оценка времени по фактическим замерам: T ≈ 0,15·N² + 1,5·N секунд + уравнивание.
            StartPhotoRunTimer(frames.Length);

            string workDir = Path.Combine(Path.GetTempPath(), "ExpertNormCAD_PhotoBlocks");
            var res = await Task.Run(() => PhotogrammetryEngine.ReconstructSelectedFramesWholePolygon(frames, workDir, msg =>
            {
                Dispatcher.BeginInvoke(() => TxtOverlayDetail.Text = msg);
            }));

            double elapsedSeconds = (DateTime.Now - _photoRunStart).TotalSeconds;
            StopPhotoRunTimer();
            OverlayProgressBar.IsIndeterminate = true;
            BusyOverlay.Visibility = Visibility.Collapsed;
            foreach (var ortho in PhotogrammetryEngine.BakedOrthophotos)
                if (!_project.Orthophotos.Any(o => o.FilePath == ortho.FilePath))
                    _project.Orthophotos.Add(ortho);

            if (res.Success)
            {
                _project.Is3DViewMode = true;
                BtnToggle3D.Content = "3D: ВКЛ";
                Toolbar3D.Visibility = Visibility.Visible;
                TxtStatus.Text = $"{res.Message} Фактически: {FormatDuration(elapsedSeconds)} (оценка была {FormatDuration(EstimateStitchSeconds(frames.Length))}).";
            }
            else
            {
                MessageBox.Show(res.Message, "Фото-3D сшивка");
            }
            CadCanvas.InvalidateVisual();
        }


        private void BtnOpenObjectsRegistry_Click(object sender, RoutedEventArgs e)
        {
            var win = new ObjectRegistryAndSyncWindow(_project, card =>
            {
                if (card != null) SetMainWindowTitle($"[{card.Code}] {card.Name}");
                RefreshAllViews();
            })
            { Owner = this };
            win.Show();
        }
        private void CmbWorkModule_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbWorkModule?.SelectedItem is not ComboBoxItem item || item.Tag is not string tag || MainTabs == null) return;

            if (tag == "ScanMerge")
            {
                _ = LaunchScanMergeCADAsync();
                CmbWorkModule.SelectedIndex = 0;
                HighlightWorkflowStep(tag);
                SetNextStep("загрузите основной DWG/DXF в ExpertNormCAD; ScanMergeCAD получит тот же файл и спутниковые тайлы автоматически.");
                return;
            }

            if (tag == "FieldProcessing")
            {
                if (_fieldProcessingWindow != null && _fieldProcessingWindow.IsLoaded)
                {
                    if (_fieldProcessingWindow.WindowState == WindowState.Minimized)
                        _fieldProcessingWindow.WindowState = WindowState.Normal;
                    if (!_fieldProcessingWindow.IsVisible)
                        _fieldProcessingWindow.Show();
                    _fieldProcessingWindow.Activate();
                    _fieldProcessingWindow.Focus();
                    HighlightWorkflowStep(tag);
                    return;
                }

                var fieldWindow = new FieldProcessingWindow(_project, () =>
                {
                    RefreshAllViews();
                    if (!string.IsNullOrWhiteSpace(_currentProjectFilePath))
                    {
                        try
                        {
                            AppSettingsManager.SaveProjectToFile(_currentProjectFilePath, _project);
                            TxtStatus.Text = "Пространственный продукт подключён и сохранён в активном проекте.";
                        }
                        catch (Exception ex)
                        {
                            TxtStatus.Text = "Продукт подключён в текущем сеансе, но автосохранение проекта не удалось: " + ex.Message;
                        }
                    }
                    else
                    {
                        TxtStatus.Text = "Продукт подключён в текущем сеансе. Сохраните проект (.encproj), чтобы сохранить подключение.";
                    }
                }) { Owner = this };
                _fieldProcessingWindow = fieldWindow;
                fieldWindow.Closed += (_, _) =>
                {
                    if (ReferenceEquals(_fieldProcessingWindow, fieldWindow))
                        _fieldProcessingWindow = null;
                };
                fieldWindow.Show();
                HighlightWorkflowStep(tag);
                SetNextStep("В отдельном окне «Полевая обработка» выберите корневую папку выгрузки LandStar/i30VR и выполните предварительную инвентаризацию.");
                return;
            }

            if (tag == "Cameral")
            {
                // Камеральная обработка — самостоятельное шестое направление.
                // Не сбрасываем выбор на «Аудит»: пользователь должен видеть,
                // в каком модуле работает, пока окно камеральной обработки открыто.
                BtnOpenCameralWindow_Click(sender, e);
                HighlightWorkflowStep(tag);
                return;
            }

            if (tag == "Audit") MainTabs.SelectedItem = TabMapMain;
            else if (tag == "Roads") MainTabs.SelectedItem = TabRoadsBridges;
            else if (tag == "Concrete") MainTabs.SelectedItem = TabStructures;
            else if (tag == "Pir") MainTabs.SelectedItem = TabTenderPir;
            HighlightWorkflowStep(tag);
        }

private async Task LaunchScanMergeCADAsync()
        {
            if (LicenseManager.IsLicenseSystemProvisioned && !LicenseManager.IsActivated && !LicenseManager.ShowActivationDialog(this))
                return;

            string scanMergeDir = Path.Combine(AppContext.BaseDirectory, "ScanMergeCAD");
            string scanMergeExe = Path.Combine(scanMergeDir, "ScanMergeCAD.exe");
            if (!File.Exists(scanMergeExe))
            {
                MessageBox.Show("ScanMergeCAD отсутствует в этой сборке. Проверьте состав контрольного ZIP.",
                    "ScanMergeCAD", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var cadSource = _project.SourceFiles
                .Where(file => file.IsIncluded &&
                    (string.Equals(Path.GetExtension(file.FilePath), ".dwg", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(Path.GetExtension(file.FilePath), ".dxf", StringComparison.OrdinalIgnoreCase)) &&
                    File.Exists(file.FilePath))
                .OrderByDescending(file => file.LoadedAt)
                .FirstOrDefault();

            if (cadSource == null)
            {
                MessageBox.Show("Сначала загрузите основной DWG/DXF в ExpertNormCAD. ScanMergeCAD получит этот же файл автоматически — повторный выбор не потребуется.",
                    "Нет исходного чертежа", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            bool hasExplicitBoundary = _project.ProjectBoundaryPolygon.Count >= 3;
            var boundsPoints = hasExplicitBoundary
                ? _project.ProjectBoundaryPolygon.Select(point => (point.X, point.Y)).ToList()
                : _project.CadEntities.Where(entity => entity.IsVisible)
                    .SelectMany(entity => entity.Points)
                    .Select(point => (point.X, point.Y))
                    .ToList();

            if (boundsPoints.Count < 3)
            {
                MessageBox.Show("В открытом проекте не найдены координаты границы или геометрии для расчёта области передачи.",
                    "Нет границ проекта", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            double minX = boundsPoints.Min(point => point.X);
            double minY = boundsPoints.Min(point => point.Y);
            double maxX = boundsPoints.Max(point => point.X);
            double maxY = boundsPoints.Max(point => point.Y);
            // Только реально заданный замкнутый контур передаём как внешнюю границу.
            // Если его нет, ScanMergeCAD использует собственные правила поиска границы в DWG/DXF.
            var transferBoundary = hasExplicitBoundary
                ? _project.ProjectBoundaryPolygon.Select(point => new ScanMergeBoundaryPoint { X = point.X, Y = point.Y }).ToList()
                : new List<ScanMergeBoundaryPoint>();

            int zoom = 18;
            if (GeoAndRasterEngine.IsSatelliteEnabled)
            {
                var center = GeoAndRasterEngine.Msk25ToWgs84((minX + maxX) * 0.5, (minY + maxY) * 0.5);
                if (!double.IsNaN(center.Lat))
                {
                    double metersPerPixel = 1.0 / Math.Max(0.0001, _zoom);
                    zoom = Math.Clamp((int)Math.Round(Math.Log2(
                        156543.03392 * Math.Cos(center.Lat * Math.PI / 180.0) / metersPerPixel)), 10, 20);
                }
            }

            try
            {
                StartBusy("Передача проекта в ScanMergeCAD",
                    "Копируем исходный чертёж и получаем спутниковые тайлы текущего провайдера ExpertNormCAD...");
                string manifestPath = await ScanMergeTransferEngine.CreateJobAsync(
                    cadSource.FilePath,
                    _project.ProjectName,
                    minX, minY, maxX, maxY,
                    transferBoundary,
                    GeoAndRasterEngine.IsSatelliteEnabled,
                    zoom);

                var startInfo = new ProcessStartInfo
                {
                    FileName = scanMergeExe,
                    WorkingDirectory = scanMergeDir,
                    UseShellExecute = true
                };
                startInfo.ArgumentList.Add("--job");
                startInfo.ArgumentList.Add(manifestPath);
                Process.Start(startInfo);
                TxtStatus.Text = "ScanMergeCAD запущена с чертежом и спутниковой подложкой из главного окна.";
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Не удалось передать проект в ScanMergeCAD:\n{ex.Message}",
                    "ScanMergeCAD", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                BusyOverlay.Visibility = Visibility.Collapsed;
            }
        }

        private void BtnCancelBusyOperation_Click(object sender, RoutedEventArgs e)
        {
            FieldMediaEngine.CancelScanRequested = true;
            PhotogrammetryEngine.CancelReconstruction();
            _harvestCts?.Cancel();
            SessionBlackBoxLogger.Log("Автоподхват",
                "Пользователь нажал «Остановить и сохранить»: отмена поиска, индексации планшетов и импорта наземных медиа; уже сохранённый индекс не удаляется.");
            TxtOverlayTitle.Text = "Останавливаем поиск...";
            TxtOverlayDetail.Text = "Сохраняем уже найденные данные и завершаем текущий безопасный этап.";
        }

        // ---- Индикатор «программа работает» (крутящийся значок + время) ----
        private System.Windows.Threading.DispatcherTimer? _busyTimer;
        private DateTime _busyStart;
        private int _busyFrame;

        private void StartBusy(string title, string detail = "Пожалуйста, подождите...")
        {
            if (BusyOverlay == null) return;
            BusyOverlay.Visibility = Visibility.Visible;
            if (OverlayProgressBar != null) OverlayProgressBar.IsIndeterminate = true;
            if (TxtOverlayTitle != null) TxtOverlayTitle.Text = title;
            if (TxtOverlayDetail != null) TxtOverlayDetail.Text = detail;

            _busyStart = DateTime.Now;
            _busyFrame = 0;

            _busyTimer ??= new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _busyTimer.Tick -= BusyTimer_Tick;
            _busyTimer.Tick += BusyTimer_Tick;
            _busyTimer.Start();
        }

        private void BusyTimer_Tick(object? sender, EventArgs e)
        {
            const string frames = "◐◓◑◒";
            _busyFrame = (_busyFrame + 1) % frames.Length;
            if (TxtBusySpinner != null) TxtBusySpinner.Text = frames[_busyFrame].ToString();

            if (TxtBusyElapsed != null)
            {
                var elapsed = DateTime.Now - _busyStart;
                TxtBusyElapsed.Text = elapsed.TotalSeconds < 60
                    ? $"работает {elapsed.TotalSeconds:F0} с"
                    : $"работает {elapsed.Minutes} мин {elapsed.Seconds:00} с";
            }
        }

        private void StopBusy()
        {
            _busyTimer?.Stop();
            if (BusyOverlay != null) BusyOverlay.Visibility = Visibility.Collapsed;
        }

        /// <summary>
        /// Мастер объекта по ТЗ: разбирает техническое задание (.docx / .pdf), вытаскивает вид объекта,
        /// протяжённость, категорию и район, считает предварительную смету строго на ПИР.
        /// </summary>
        private async void BtnObjectWizard_Click(object sender, RoutedEventArgs e)
        {
            var pick = new OpenFileDialog
            {
                Title = "Выберите техническое задание (.docx или .pdf)",
                Filter = "Техническое задание|*.docx;*.doc;*.pdf;*.txt|Все файлы|*.*"
            };
            if (pick.ShowDialog() != true) return;

            StartBusy("Чтение технического задания…", Path.GetFileName(pick.FileName));

            ObjectSpec spec;
            try
            {
                spec = await Task.Run(() => ObjectWizardEngine.ParseSpec(pick.FileName));
            }
            finally
            {
                StopBusy();
            }

            if (string.IsNullOrWhiteSpace(ObjectWizardEngine.LastRawText))
            {
                MessageBox.Show(
                    "Текст ТЗ прочитать не удалось.\n\n" +
                    "Файл защищён, скан без текстового слоя или формат не поддерживается. " +
                    "Для сканов нужен распознанный PDF (с текстом), а не картинка.",
                    "Мастер объекта по ТЗ");
                return;
            }

            var estimate = ObjectWizardEngine.BuildEstimate(spec);
            ShowObjectWizardDialog(spec, estimate);
        }

        private void ShowObjectWizardDialog_Dummy() { }

        private void ShowObjectWizardDialog(ObjectSpec spec, PitEstimate estimate)
        {
            var dlg = new Window
            {
                Title = "🧾 Объект по ТЗ — смета ПИР и направления работ",
                Width = 1040,
                Height = 660,
                MaxHeight = SystemParameters.WorkArea.Height - 40,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Owner = this,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 27, 32)),
                Foreground = System.Windows.Media.Brushes.White
            };

            var root = new DockPanel { Margin = new Thickness(14) };

            var header = new TextBlock
            {
                Text = (spec.ObjectName.Length > 0 ? spec.ObjectName + "\n" : string.Empty) +
                       $"Объект: {spec.ObjectKind} · протяжённость {(spec.HasLength ? spec.LengthMeters.ToString("N0") + " м" : "не найдена")}" +
                       $" · категория {(spec.RoadCategory.Length > 0 ? spec.RoadCategory : "—")}" +
                       $" · район {(spec.District.Length > 0 ? spec.District : "—")}",
                Foreground = System.Windows.Media.Brushes.LightSkyBlue,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8)
            };
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);

            DataGrid MakeGrid() => new DataGrid
            {
                AutoGenerateColumns = false,
                CanUserAddRows = false,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 36, 48)),
                Foreground = System.Windows.Media.Brushes.White,
                RowBackground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 36, 48)),
                AlternatingRowBackground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(37, 44, 59)),
                GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                HeadersVisibility = DataGridHeadersVisibility.Column
            };

            var tabs = new TabControl
            {
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(20, 24, 31)),
                Foreground = System.Windows.Media.Brushes.White,
                BorderThickness = new Thickness(0)
            };

            // ================= ВКЛАДКА 1: СМЕТА ПИР =================
            var items = ObjectWizardEngine.BuildLineItems(spec);
            var gridEst = MakeGrid();
            gridEst.ItemsSource = items;
            gridEst.Columns.Add(new DataGridCheckBoxColumn { Header = "Вкл", Binding = new Binding("Enabled"), Width = 45 });
            gridEst.Columns.Add(new DataGridTextColumn { Header = "Группа", Binding = new Binding("Group"), Width = 140, IsReadOnly = true });
            gridEst.Columns.Add(new DataGridTextColumn { Header = "Наименование", Binding = new Binding("Name"), Width = 330 });
            gridEst.Columns.Add(new DataGridTextColumn { Header = "Ед.", Binding = new Binding("Unit"), Width = 60 });
            gridEst.Columns.Add(new DataGridTextColumn { Header = "Кол-во", Binding = new Binding("Quantity"), Width = 80 });
            gridEst.Columns.Add(new DataGridTextColumn { Header = "Ставка, ₽", Binding = new Binding("Rate"), Width = 95 });
            gridEst.Columns.Add(new DataGridTextColumn { Header = "Сумма, ₽", Binding = new Binding("Amount") { Mode = BindingMode.OneWay }, Width = 120, IsReadOnly = true });

            var totalText = new TextBlock
            {
                Text = $"ИТОГО: {ObjectWizardEngine.TotalOf(items):N0} ₽",
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(52, 211, 153)),
                VerticalAlignment = VerticalAlignment.Center
            };

            var estButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            estButtons.Children.Add(totalText);

            var btnAddLine = new Button
            {
                Content = "➕ Статья",
                Margin = new Thickness(16, 0, 4, 0),
                Padding = new Thickness(10, 4, 10, 4),
                Background = System.Windows.Media.Brushes.SlateGray,
                Foreground = System.Windows.Media.Brushes.White
            };
            btnAddLine.Click += (_, _) =>
            {
                items.Add(new PitLineItem { Group = "Дополнительно", Name = "Новая статья затрат", Unit = "компл.", Quantity = 1, Rate = 0 });
                gridEst.Items.Refresh();
            };
            estButtons.Children.Add(btnAddLine);

            var btnDelLine = new Button
            {
                Content = "🗑 Убрать",
                Padding = new Thickness(10, 4, 10, 4),
                Background = System.Windows.Media.Brushes.Firebrick,
                Foreground = System.Windows.Media.Brushes.White
            };
            btnDelLine.Click += (_, _) =>
            {
                if (gridEst.SelectedItem is PitLineItem row)
                {
                    items.Remove(row);
                    gridEst.Items.Refresh();
                    totalText.Text = $"ИТОГО: {ObjectWizardEngine.TotalOf(items):N0} ₽";
                }
            };
            estButtons.Children.Add(btnDelLine);

            gridEst.CellEditEnding += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
            {
                gridEst.Items.Refresh();
                totalText.Text = $"ИТОГО: {ObjectWizardEngine.TotalOf(items):N0} ₽";
            }));

            var estPanel = new DockPanel { Margin = new Thickness(8) };
            DockPanel.SetDock(estButtons, Dock.Bottom);
            estPanel.Children.Add(estButtons);
            estPanel.Children.Add(gridEst);
            tabs.Items.Add(new TabItem { Header = "Смета ПИР", Content = estPanel });

            // ================= ВКЛАДКА 2: НАПРАВЛЕНИЯ И ОТВЕТСТВЕННЫЕ =================
            var rows = ObjectWizardEngine.BuildTaskMatrix(spec, ObjectWizardEngine.LastRawText);
            var gridTasks = MakeGrid();
            gridTasks.ItemsSource = rows;
            gridTasks.Columns.Add(new DataGridTextColumn { Header = "Направление", Binding = new Binding("Direction"), Width = 170 });
            gridTasks.Columns.Add(new DataGridTextColumn { Header = "Задача", Binding = new Binding("Task"), Width = 330 });
            gridTasks.Columns.Add(new DataGridTextColumn { Header = "Тип", Binding = new Binding("OrgType"), Width = 110 });
            gridTasks.Columns.Add(new DataGridTextColumn { Header = "Организация", Binding = new Binding("Organization"), Width = 230 });
            gridTasks.Columns.Add(new DataGridTextColumn { Header = "Ответственный", Binding = new Binding("Responsible"), Width = 170 });
            gridTasks.Columns.Add(new DataGridTextColumn { Header = "Контакт", Binding = new Binding("Contact"), Width = 160 });
            gridTasks.Columns.Add(new DataGridTextColumn { Header = "Срок, дн", Binding = new Binding("DueDays"), Width = 80 });
            gridTasks.Columns.Add(new DataGridTextColumn { Header = "Статус", Binding = new Binding("Status"), Width = 120 });

            var taskHint = new TextBlock
            {
                Text = "Направления определены по тексту ТЗ. Организации, ответственные, контакты и сроки правятся прямо в таблице — это и есть основа для работы по объекту.",
                Foreground = System.Windows.Media.Brushes.Gray,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0)
            };

            var taskButtons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
            var btnAddTask = new Button
            {
                Content = "➕ Направление",
                Margin = new Thickness(0, 0, 4, 0),
                Padding = new Thickness(10, 4, 10, 4),
                Background = System.Windows.Media.Brushes.SlateGray,
                Foreground = System.Windows.Media.Brushes.White
            };
            btnAddTask.Click += (_, _) =>
            {
                rows.Add(new TzTaskRow { Direction = "Новое направление", Task = "Новая задача", Organization = "ООО «Интеркарто»", Responsible = "—", DueDays = 10 });
                gridTasks.Items.Refresh();
            };
            taskButtons.Children.Add(btnAddTask);

            var btnDelTask = new Button
            {
                Content = "🗑 Убрать",
                Padding = new Thickness(10, 4, 10, 4),
                Background = System.Windows.Media.Brushes.Firebrick,
                Foreground = System.Windows.Media.Brushes.White
            };
            btnDelTask.Click += (_, _) =>
            {
                if (gridTasks.SelectedItem is TzTaskRow r)
                {
                    rows.Remove(r);
                    gridTasks.Items.Refresh();
                }
            };
            taskButtons.Children.Add(btnDelTask);

            var taskPanel = new DockPanel { Margin = new Thickness(8) };
            DockPanel.SetDock(taskButtons, Dock.Bottom);
            taskPanel.Children.Add(taskButtons);
            DockPanel.SetDock(taskHint, Dock.Bottom);
            taskPanel.Children.Add(taskHint);
            taskPanel.Children.Add(gridTasks);
            tabs.Items.Add(new TabItem { Header = $"Направления и ответственные ({rows.Count})", Content = taskPanel });

            var bottomActions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 8, 0, 0)
            };

            var btnApplyToProject = new Button
            {
                Content = "💾 Применить в проект (.encproj)",
                Padding = new Thickness(16, 6, 16, 6),
                Margin = new Thickness(0, 0, 8, 0),
                Background = System.Windows.Media.Brushes.SeaGreen,
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.Bold
            };
            btnApplyToProject.Click += (_, _) =>
            {
                ApplyWizardDataToProject(spec, items, rows);
                dlg.DialogResult = true;
            };

            var close = new Button
            {
                Content = "Закрыть",
                Padding = new Thickness(16, 6, 16, 6),
                Background = System.Windows.Media.Brushes.DimGray,
                Foreground = System.Windows.Media.Brushes.White
            };
            close.Click += (_, _) => dlg.Close();

            bottomActions.Children.Add(btnApplyToProject);
            bottomActions.Children.Add(close);
            DockPanel.SetDock(bottomActions, Dock.Bottom);
            root.Children.Add(bottomActions);
            root.Children.Add(tabs);


            dlg.Content = root;
            dlg.ShowDialog();

            TxtStatus.Text = $"Мастер по ТЗ: {spec.ObjectKind}; смета ПИР {ObjectWizardEngine.TotalOf(items):N0} ₽; направлений {rows.Count}.";
        }

        private void ApplyWizardDataToProject(ObjectSpec spec, List<PitLineItem> items, List<TzTaskRow> rows)
        {
            if (!string.IsNullOrWhiteSpace(spec.ObjectName))
                _project.ProjectName = spec.ObjectName.Length > 90 ? spec.ObjectName[..90] : spec.ObjectName;
            if (!string.IsNullOrWhiteSpace(spec.District))
                _project.Region = spec.District;

            _project.PirEstimateItems.Clear();
            foreach (var it in items)
            {
                _project.PirEstimateItems.Add(new PirEstimateItem
                {
                    SectionCode = it.Group,
                    WorkName = it.Name,
                    Unit = it.Unit,
                    NormativeQuantity = it.Quantity,
                    EditableQuantity = it.Quantity,
                    UnitRateRub = it.Rate,
                    RegionalCoeff = 1.0,
                    IsIncluded = it.Enabled
                });
            }

            _project.Boreholes.Clear();
            var drillItem = items.FirstOrDefault(i => i.Enabled && i.Name.Contains("бурение", StringComparison.OrdinalIgnoreCase));
            if (drillItem != null && drillItem.Quantity > 0)
            {
                double depth = spec.ObjectKind.Contains("мост", StringComparison.OrdinalIgnoreCase) ? 25.0 : 12.0;
                int bhCount = Math.Max(2, (int)Math.Round(drillItem.Quantity / depth));
                for (int i = 1; i <= bhCount; i++)
                {
                    _project.Boreholes.Add(new BoreholeRecord
                    {
                        BoreholeId = $"СКВ-{i:D2}",
                        DepthMeters = depth,
                        IsIncludedInEstimate = true
                    });
                }
            }

            _project.TaskAssignments.Clear();
            foreach (var r in rows)
            {
                _project.TaskAssignments.Add(new ProjectTaskAssignment
                {
                    SectionCode = r.Direction,
                    TaskTitle = r.Task,
                    AssigneeName = string.IsNullOrWhiteSpace(r.Responsible) ? r.Organization : $"{r.Responsible} ({r.Organization})",
                    AssigneeEmail = r.Contact,
                    Status = r.Status,
                    MissingDataNote = $"Срок: {r.DueDays} дн. | Тип: {r.OrgType}"
                });
            }

            RefreshPirAndTasksSummary();
            SetMainWindowTitle(_project.ProjectName);
            TxtStatus.Text = $"Данные ТЗ применены в проект: смета ПИР {_project.PirEstimateItems.Sum(x => x.TotalRub):N0} ₽, задач {_project.TaskAssignments.Count}.";
        }

        private void RefreshPirAndTasksSummary()
        {
            if (GridPirEstimate != null)
            {
                GridPirEstimate.ItemsSource = null;
                GridPirEstimate.ItemsSource = _project.PirEstimateItems;
            }

            if (GridProjectTasks != null)
            {
                GridProjectTasks.ItemsSource = null;
                GridProjectTasks.ItemsSource = _project.TaskAssignments;
            }

            double totalPir = _project.PirEstimateItems.Sum(x => x.TotalRub);
            int activeBh = _project.Boreholes.Count(b => b.IsIncludedInEstimate);
            double totalMeters = _project.Boreholes.Where(b => b.IsIncludedInEstimate).Sum(b => b.DepthMeters);

            if (TxtPirTotalSummary != null)
            {
                TxtPirTotalSummary.Text = _project.PirEstimateItems.Count == 0
                    ? "Смета ПИР не сформирована. Нажмите «🧾 Загрузить ТЗ»."
                    : $"Итого ПИР: {totalPir:N0} ₽ | Скважин ИГИ: {activeBh} шт. ({totalMeters:N0} п.м) | Задач: {_project.TaskAssignments.Count}";
            }
        }

        private void GridPirEstimate_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                GridPirEstimate?.Items.Refresh();
                double totalPir = _project.PirEstimateItems.Sum(x => x.TotalRub);
                int activeBh = _project.Boreholes.Count(b => b.IsIncludedInEstimate);
                double totalMeters = _project.Boreholes.Where(b => b.IsIncludedInEstimate).Sum(b => b.DepthMeters);
                if (TxtPirTotalSummary != null)
                    TxtPirTotalSummary.Text = $"Итого ПИР: {totalPir:N0} ₽ | Скважин ИГИ: {activeBh} шт. ({totalMeters:N0} п.м) | Задач: {_project.TaskAssignments.Count}";
            }));
        }

        private void SendSelectedTask_Click(object sender, RoutedEventArgs e)
        {
            if (GridProjectTasks?.SelectedItem is not ProjectTaskAssignment task)
            {
                MessageBox.Show("Сначала выделите строку задачи в таблице ниже.", "Отправка задачи");
                return;
            }

            string channel = (sender as Button)?.Tag as string ?? "MAX";
            switch (channel)
            {
                case "MAX":
                    TaskDispatchEngine.SendViaMax(_project, task);
                    task.Status = "Отправлено в MAX";
                    TxtStatus.Text = $"Текст задачи скопирован в буфер, открыт MAX ({task.AssigneeName}).";
                    break;

                case "WA":
                    TaskDispatchEngine.SendViaWhatsApp(_project, task);
                    task.Status = "Отправлено в WhatsApp";
                    TxtStatus.Text = $"Задача передана в WhatsApp ({task.AssigneeName}).";
                    break;

                case "MAIL":
                    TaskDispatchEngine.SendViaEmail(_project, task);
                    task.Status = "Отправлено по E-mail";
                    TxtStatus.Text = $"Открыто письмо для {task.AssigneeEmail}.";
                    break;

                case "DOCX":
                    var save = new SaveFileDialog
                    {
                        Title = "Сохранить официальное задание (.docx)",
                        Filter = "Документ Word (*.docx)|*.docx",
                        FileName = $"Задание_{task.SectionCode}_{DateTime.Now:yyyyMMdd}.docx"
                    };
                    if (save.ShowDialog() == true)
                    {
                        TaskDispatchEngine.GenerateOfficialTaskDocx(save.FileName, _project, task);
                        task.Status = "Письмо сформировано";
                        TxtStatus.Text = $"Письмо-задание сохранено: {save.FileName}";
                        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(save.FileName) { UseShellExecute = true }); } catch { }
                    }
                    break;
            }

            GridProjectTasks.Items.Refresh();
        }
        /// <summary>
        /// Оптимизация трассы по заданному направлению: упрощение геометрии, сглаживание продольного
        /// профиля по рельефу с балансом выемки/насыпи, объёмы, площадь покрытия и стоимость.
        /// </summary>
        private void BtnOptimizeRoute_Click(object sender, RoutedEventArgs e)
        {
            var road = _selectedEntity;
            if (road == null || road.Points.Count < 2)
            {
                road = _project.CadEntities.FirstOrDefault(ent =>
                    ent.Points.Count >= 2 &&
                    (ent.NetworkType == "Автомобильная дорога" ||
                     (ent.NetworkType ?? string.Empty).Contains("дорог", StringComparison.OrdinalIgnoreCase)));
            }

            if (road == null || road.Points.Count < 2)
            {
                MessageBox.Show(
                    "Не найдена ось дороги.\n\n" +
                    "Выберите на плане полилинию трассы или загрузите чертёж, где дорога лежит на слое с типом «Автомобильная дорога».",
                    "Оптимизация трассы");
                return;
            }

            var raw = road.Points.Select(p => (p.X, p.Y)).ToList();

            // Перед расчётом уточняем параметры: из ТЗ или по нормативу
            var designSpec = ObjectWizardEngine.LastSpec ?? new ObjectSpec();
            if (!ShowDesignClarifications(designSpec))
            {
                TxtStatus.Text = "Оптимизация трассы отменена: параметры не подтверждены.";
                return;
            }

            var res = RouteOptimizer.Optimize(raw, (x, y) => SampleTerrainGridZ(x, y), _designRoadWidthM);

            TxtRoadBridgeSummary.Text = res.Report;
            TxtStatus.Text = $"Оптимизация трассы: {res.OptimizedLengthM:N0} м, стоимость {res.TotalCost:N0} ₽.";

            if (res.Points.Count < 2) return;

            var answer = MessageBox.Show(
                res.Report + "\n\nПрименить оптимизированную геометрию к оси на плане?",
                "Оптимизация трассы", MessageBoxButton.YesNo);

            if (answer != MessageBoxResult.Yes) return;

            road.Points.Clear();
            road.PointZ.Clear();
            foreach (var p in res.Points)
            {
                road.Points.Add((p.E, p.N));
                road.PointZ.Add(p.Z);
            }
            road.IsUserEdited = true;
            CadCanvas.InvalidateVisual();
            TxtStatus.Text = "Оптимизированная трасса применена к оси на плане.";
            SetNextStep("постройте профиль и ведомости или перейдите к меню «🌉 Мосты».");
        }

        /// <summary>
        /// Расчётный инструмент по геологии: R, давление под подошвой, осадка и несущая способность сваи.
        /// Слои ИГЭ берутся ТОЛЬКО из загруженных томов ИГИ — синтетические значения не подставляются.
        /// </summary>
        private void BtnFoundationCalc_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Window
            {
                Title = "📐 Расчёт основания и сваи (СП 22.13330 / СП 24.13330)",
                Width = 900,
                Height = 620,
                MaxHeight = SystemParameters.WorkArea.Height - 40,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Owner = this,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 27, 32)),
                Foreground = System.Windows.Media.Brushes.White
            };

            var root = new DockPanel { Margin = new Thickness(14) };

            var extractedLayers = ProjectVolumeDataExtractor.ExtractSoilProfileFromProject(_project)
                .GroupBy(s => s.IgeCode, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderBy(s => s.TopDepthM).First())
                .OrderBy(s => s.TopDepthM)
                .ToList();

            if (extractedLayers.Count == 0)
            {
                MessageBox.Show(
                    "В загруженных томах не найдено ни одного ИГЭ с фактическими характеристиками (E или Rc).\n\n" +
                    "Синтетические слои не подставляются. Загрузите отчёт ИГИ (.pdf) кнопкой «📄 Загрузить ИГЭ из отчёта ИГИ» " +
                    "или добавьте том ИГИ в папку проекта и повторите расчёт.",
                    "Нет данных ИГЭ", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var layers = extractedLayers.Select(s => new SoilLayer
            {
                Name = $"{s.IgeCode} {s.Name}".Trim(),
                ThicknessM = Math.Max(0.1, s.BottomDepthM - s.TopDepthM),
                UnitWeightKnM3 = s.GammaDesign_TPerM3 > 0 ? Math.Round(s.GammaDesign_TPerM3 * 9.81, 2) : 0,
                DeformationModulusMpa = s.ModulusE_MPa,
                FrictionAngleDeg = s.PhiDesign_Deg,
                CohesionKpa = Math.Round(s.CohesionDesign_TPerM2 * 9.81, 1)
            }).ToList();

            var grid = new DataGrid
            {
                ItemsSource = layers,
                AutoGenerateColumns = false,
                CanUserAddRows = false,
                Height = 190,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 36, 48)),
                Foreground = System.Windows.Media.Brushes.White,
                RowBackground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 36, 48)),
                AlternatingRowBackground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(37, 44, 59)),
                GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                HeadersVisibility = DataGridHeadersVisibility.Column
            };
            grid.Columns.Add(new DataGridTextColumn { Header = "Слой", Binding = new Binding("Name"), Width = 240 });
            grid.Columns.Add(new DataGridTextColumn { Header = "h, м", Binding = new Binding("ThicknessM"), Width = 70 });
            grid.Columns.Add(new DataGridTextColumn { Header = "γ, кН/м³", Binding = new Binding("UnitWeightKnM3"), Width = 85 });
            grid.Columns.Add(new DataGridTextColumn { Header = "E, МПа", Binding = new Binding("DeformationModulusMpa"), Width = 80 });
            grid.Columns.Add(new DataGridTextColumn { Header = "φ, °", Binding = new Binding("FrictionAngleDeg"), Width = 70 });
            grid.Columns.Add(new DataGridTextColumn { Header = "c, кПа", Binding = new Binding("CohesionKpa"), Width = 80 });
            var btnLoadIge = new Button
            {
                Content = "📄 Загрузить ИГЭ из отчёта ИГИ (.pdf)",
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 0, 6),
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = System.Windows.Media.Brushes.SteelBlue,
                Foreground = System.Windows.Media.Brushes.White
            };
            btnLoadIge.Click += (_, _) =>
            {
                var pick = new OpenFileDialog
                {
                    Title = "Отчёт ИГИ (PDF)",
                    Filter = "Отчёт ИГИ|*.pdf|Все файлы|*.*"
                };
                if (pick.ShowDialog() != true) return;

                StartBusy("Разбор отчёта ИГИ…", Path.GetFileName(pick.FileName));
                var parsed = GeologyEngine.ParseReport(pick.FileName);
                StopBusy();
                if (parsed.Count == 0)
                {
                    MessageBox.Show(GeologyEngine.LastLog, "ИГЭ не найдены в отчёте");
                    return;
                }

                var fresh = GeologyEngine.ToSoilLayers(parsed);
                layers.Clear();
                foreach (var l in fresh) layers.Add(l);
                grid.Items.Refresh();
                TxtStatus.Text = $"ИГЭ из отчёта: {parsed.Count} шт. ({string.Join(", ", parsed.Select(p => "ИГЭ-" + p.Code))}).";
            };
            DockPanel.SetDock(btnLoadIge, Dock.Top);
            root.Children.Add(btnLoadIge);

            DockPanel.SetDock(grid, Dock.Top);
            root.Children.Add(grid);

            TextBox Field(string label, string value, out TextBox box)
            {
                var sp = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
                sp.Children.Add(new TextBlock { Text = label, Foreground = System.Windows.Media.Brushes.LightSkyBlue, FontSize = 11 });
                box = new TextBox { Text = value, Padding = new Thickness(4), Width = 90 };
                sp.Children.Add(box);
                return null!;
            }

            var inputs = new WrapPanel { Margin = new Thickness(0, 8, 0, 8) };
            var tbLoad = new TextBox { Text = "3500", Width = 90, Padding = new Thickness(4), Margin = new Thickness(0, 0, 12, 0) };
            var tbB = new TextBox { Text = "2.0", Width = 70, Padding = new Thickness(4), Margin = new Thickness(0, 0, 12, 0) };
            var tbL = new TextBox { Text = "6.0", Width = 70, Padding = new Thickness(4), Margin = new Thickness(0, 0, 12, 0) };
            var tbD = new TextBox { Text = "2.5", Width = 70, Padding = new Thickness(4), Margin = new Thickness(0, 0, 12, 0) };
            var tbPileD = new TextBox { Text = "0.6", Width = 70, Padding = new Thickness(4), Margin = new Thickness(0, 0, 12, 0) };
            var tbPileL = new TextBox { Text = "12", Width = 70, Padding = new Thickness(4), Margin = new Thickness(0, 0, 12, 0) };

            void AddInput(string label, TextBox tb)
            {
                inputs.Children.Add(new TextBlock
                {
                    Text = label,
                    Foreground = System.Windows.Media.Brushes.LightSkyBlue,
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 6, 0)
                });
                inputs.Children.Add(tb);
            }

            AddInput("N, кН:", tbLoad);
            AddInput("ширина, м:", tbB);
            AddInput("длина, м:", tbL);
            AddInput("d, м:", tbD);
            AddInput("Ø сваи, м:", tbPileD);
            AddInput("длина сваи, м:", tbPileL);

            var btnCalc = new Button
            {
                Content = "🧮 Рассчитать",
                Padding = new Thickness(14, 5, 14, 5),
                Margin = new Thickness(0, 0, 0, 8),
                Background = System.Windows.Media.Brushes.SeaGreen,
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Left
            };

            var report = new TextBox
            {
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.NoWrap,
                FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                FontSize = 12,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(18, 21, 27)),
                Foreground = System.Windows.Media.Brushes.White,
                Padding = new Thickness(8)
            };

            double Num(TextBox tb, double fallback) =>
                double.TryParse(tb.Text.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double v) && v > 0 ? v : fallback;

            btnCalc.Click += (_, _) =>
            {
                var res = FoundationCalcEngine.Calculate(
                    layers,
                    Num(tbLoad, 3500), Num(tbB, 2.0), Num(tbL, 6.0), Num(tbD, 2.5),
                    Num(tbPileD, 0.6), Num(tbPileL, 12.0));

                _lastFoundation = res;
                _lastFoundationLayers = layers.ToList();
                _lastFoundationLoad = Num(tbLoad, 3500);
                _lastFoundationB = Num(tbB, 2.0);
                _lastFoundationL = Num(tbL, 6.0);
                _lastFoundationD = Num(tbD, 2.5);
                _lastPileD = Num(tbPileD, 0.6);
                _lastPileL = Num(tbPileL, 12.0);

                report.Text = res.Report;
                TxtStatus.Text = $"Основание: R={res.DesignResistanceKpa:N0} кПа, σ={res.PressureKpa:N0} кПа, " +
                                 $"осадка {res.SettlementCm:N1} см, свая {res.PileCapacityKn:N0} кН.";
            };

            var body = new DockPanel();
            DockPanel.SetDock(inputs, Dock.Top);
            body.Children.Add(inputs);
            DockPanel.SetDock(btnCalc, Dock.Top);
            body.Children.Add(btnCalc);
            body.Children.Add(report);

            root.Children.Add(body);
            dlg.Content = root;
            dlg.Loaded += (_, _) => btnCalc.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            dlg.ShowDialog();
        }

        /// <summary>
        /// Автоматическая презентация объекта: снимки текущего плана и 3D-вида, смета ПИР,
        /// направления и ответственные — всё в один файл PowerPoint.
        /// </summary>
        private void BtnPresentation_Click(object sender, RoutedEventArgs e)
        {
            var save = new SaveFileDialog
            {
                Title = "Сохранить презентацию объекта",
                Filter = "Презентация PowerPoint|*.pptx",
                FileName = $"Presentation_{DateTime.Now:yyyyMMdd_HHmm}.pptx"
            };
            if (save.ShowDialog() != true) return;

            StartBusy("Сборка презентации…", "Снимок плана, смета и направления");
            string workDir = Path.Combine(Path.GetTempPath(), "ExpertNormCAD_Presentation");
            Directory.CreateDirectory(workDir);
            string mapPng = Path.Combine(workDir, "map.png");
            string viewPng = Path.Combine(workDir, "view3d.png");

            try
            {
                if (_project.Is3DViewMode)
                    CaptureCanvasToPng(CadCanvas, viewPng);
                else
                    CaptureCanvasToPng(CadCanvas, mapPng);
            }
            catch
            {
                // снимок не критичен: презентация соберётся и без него
            }

            var spec = ObjectWizardEngine.LastSpec ?? new ObjectSpec();
            var estimate = ObjectWizardEngine.BuildEstimate(spec);
            var lines = ObjectWizardEngine.BuildLineItems(spec);
            var tasks = ObjectWizardEngine.BuildTaskMatrix(spec, ObjectWizardEngine.LastRawText);

            string title = string.IsNullOrWhiteSpace(_project.ProjectName) ? "Объект ExpertNormCAD" : _project.ProjectName;
            var slides = PresentationEngine.BuildForProject(title, spec, estimate, lines, tasks, mapPng, viewPng);
            var res = PresentationEngine.Build(save.FileName, title, slides);
            StopBusy();

            MessageBox.Show(res.Message, "Презентация объекта");
            if (res.Ok) TxtStatus.Text = $"Презентация собрана: {save.FileName} ({slides.Count} слайдов).";
        }

        /// <summary>Снимок элемента WPF (холста) в PNG для вставки в презентацию.</summary>
        private static void CaptureCanvasToPng(System.Windows.FrameworkElement element, string path)
        {
            if (element.ActualWidth < 10 || element.ActualHeight < 10) return;

            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                (int)element.ActualWidth, (int)element.ActualHeight, 96, 96,
                System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(element);

            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            using var fs = File.Create(path);
            encoder.Save(fs);
        }

        // Параметры проектирования, выбранные в мастере уточнений
        private double _designRoadWidthM = 7.0;
        private double _designMinRadiusM = 600.0;
        private double _designMaxGradePermille = 50.0;
        private string _designCategory = "III";
        private double _designSpeedKmh = 100.0;

        /// <summary>
        /// Мастер уточнений: что не определено в ТЗ — берём по нормативу; где ТЗ расходится
        /// с нормативом — показываем предупреждение и даём выбор: как в ТЗ или по нормативу.
        /// Возвращает false, если инженер отказался продолжать.
        /// </summary>
        private bool ShowDesignClarifications(ObjectSpec spec)
        {
            var parameters = DesignNorms.Resolve(spec, ObjectWizardEngine.LastRawText);

            var dlg = new Window
            {
                Title = "🧩 Уточнение параметров проектирования",
                Width = 940,
                Height = 620,
                MinWidth = 780,
                MinHeight = 460,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 27, 32)),
                Foreground = System.Windows.Media.Brushes.White
            };

            var root = new Grid { Margin = new Thickness(14) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var header = new TextBlock
            {
                Text = "Параметры взяты из ТЗ, недостающие — по нормативам (СП 34.13330).\n" +
                       "Если ТЗ расходится с нормативом, это отмечено — выберите, что принять.",
                Foreground = System.Windows.Media.Brushes.LightSkyBlue,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8)
            };
            Grid.SetRow(header, 0);
            root.Children.Add(header);

            var grid = new DataGrid
            {
                ItemsSource = parameters,
                AutoGenerateColumns = false,
                CanUserAddRows = false,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 36, 48)),
                Foreground = System.Windows.Media.Brushes.White,
                RowBackground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 36, 48)),
                AlternatingRowBackground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(37, 44, 59)),
                GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                HeadersVisibility = DataGridHeadersVisibility.Column
            };
            grid.Columns.Add(new DataGridTextColumn { Header = "Параметр", Binding = new Binding("Name"), Width = 230, IsReadOnly = true });
            grid.Columns.Add(new DataGridTextColumn { Header = "Значение", Binding = new Binding("Value"), Width = 90 });
            grid.Columns.Add(new DataGridTextColumn { Header = "Ед.", Binding = new Binding("Unit"), Width = 60, IsReadOnly = true });
            grid.Columns.Add(new DataGridTextColumn { Header = "Источник", Binding = new Binding("SourceText"), Width = 130, IsReadOnly = true });
            grid.Columns.Add(new DataGridTextColumn { Header = "Примечание", Binding = new Binding("Note"), Width = 300, IsReadOnly = true });

            Grid.SetRow(grid, 1);
            root.Children.Add(grid);

            var warning = new TextBlock
            {
                Text = DesignNorms.BuildWarnings(parameters),
                Foreground = System.Windows.Media.Brushes.Gold,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0)
            };

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };

            var btnNorm = new Button
            {
                Content = "Принять по нормативу",
                Padding = new Thickness(12, 5, 12, 5),
                Margin = new Thickness(0, 0, 8, 0),
                Background = System.Windows.Media.Brushes.SeaGreen,
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.Bold
            };
            buttons.Children.Add(btnNorm);

            var btnApply = new Button
            {
                Content = "Применить и продолжить",
                Padding = new Thickness(12, 5, 12, 5),
                Margin = new Thickness(0, 0, 8, 0),
                Background = System.Windows.Media.Brushes.RoyalBlue,
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.Bold
            };
            buttons.Children.Add(btnApply);

            var btnCancel = new Button
            {
                Content = "Отмена",
                Padding = new Thickness(12, 5, 12, 5),
                Background = System.Windows.Media.Brushes.DimGray,
                Foreground = System.Windows.Media.Brushes.White
            };
            buttons.Children.Add(btnCancel);

            Grid.SetRow(warning, 2);
            root.Children.Add(warning);
            Grid.SetRow(buttons, 3);
            root.Children.Add(buttons);


            bool accepted = false;

            btnNorm.Click += (_, _) =>
            {
                foreach (var p in parameters)
                {
                    if (p.Conflict && !double.IsNaN(p.NormValue))
                    {
                        p.Value = p.NormValue;
                        p.Source = ParamSource.FromNorm;
                        p.Conflict = false;
                        p.Note = "принято по нормативу";
                    }
                }
                grid.Items.Refresh();
                warning.Text = "Все расхождения приведены к нормативу.";
            };

            btnApply.Click += (_, _) =>
            {
                var catParam = parameters.FirstOrDefault(p => p.Name.StartsWith("Категория"));
                var radiusParam = parameters.FirstOrDefault(p => p.Name.StartsWith("Минимальный радиус"));
                var gradeParam = parameters.FirstOrDefault(p => p.Name.StartsWith("Предельный продольный"));
                var widthParam = parameters.FirstOrDefault(p => p.Name.StartsWith("Ширина проезжей"));

                if (radiusParam != null) _designMinRadiusM = radiusParam.Value;
                if (gradeParam != null) _designMaxGradePermille = gradeParam.Value;
                if (widthParam != null) _designRoadWidthM = widthParam.Value;
                if (catParam != null) _designCategory = catParam.Note;

                accepted = true;
                dlg.DialogResult = true;
            };

            btnCancel.Click += (_, _) => dlg.DialogResult = false;

            dlg.Content = root;
            dlg.ShowDialog();

            if (accepted)
                TxtStatus.Text = $"Параметры проектирования: ширина {_designRoadWidthM:F1} м, радиус ≥ {_designMinRadiusM:F0} м, уклон ≤ {_designMaxGradePermille:F0}‰.";

            return accepted;
        }

        /// <summary>
        /// Коридор как исходные данные: выбрать замкнутый контур (существующий или обведённый)
        /// и получить ось + ширину. Ось появляется слоем ПР_Ось_Коридор и доступна всем мастерам.
        /// </summary>
        private void BtnCorridorFromBoundary_Click(object sender, RoutedEventArgs e)
        {
            var boundary = _selectedEntity;
            bool selectedIsBoundary = boundary != null && boundary.Points.Count >= 4 &&
                                      CorridorEngine.LooksLikeBoundary(boundary.Points, out _);
            if (!selectedIsBoundary)
            {
                boundary = _project.CadEntities
                    .Where(en => en.Points.Count >= 4 && en.IsUserEdited && en.LayerName.StartsWith("ПР_") &&
                                 CorridorEngine.LooksLikeBoundary(en.Points, out _))
                    .OrderByDescending(en => en.Points.Count)
                    .FirstOrDefault();
            }

            if (boundary == null)
            {
                MessageBox.Show(
                    "Не найден контур коридора.\n\n" +
                    "1) Нарисуйте границу инструментом «✏️ Полилиния»: обойдите коридор по кругу и замкните контур.\n" +
                    "2) Выделите контур на плане и нажмите «🛣 Коридор по границе» ещё раз.\n\n" +
                    "Ось рисовать не обязательно — программа построит её по границе.",
                    "Коридор по границе");
                return;
            }

            if (!CorridorEngine.TryBuildAxis(boundary.Points, out var fit, out string error))
            {
                MessageBox.Show("Не удалось построить ось по контуру.\n" + error +
                                "\n\nОбведите коридор по внешней границе, без самопересечений, и замкните контур.",
                    "Коридор по границе");
                return;
            }

            // Показываем, какой именно объект взят за контур: слой, файл, размеры
            string source = string.IsNullOrWhiteSpace(boundary.SourceFileName)
                ? "нарисован вручную"
                : $"из файла «{boundary.SourceFileName}»";
            string confirmText =
                $"Контур: слой «{boundary.LayerName}», {source}, вершин {boundary.Points.Count}.\n\n" +
                fit.Report() +
                "\n\nСоздать ось по этому контуру?" +
                (fit.LengthM < fit.WidthM * 1.2
                    ? "\n\nВНИМАНИЕ: контур почти квадратный — похоже, это не коридор дороги."
                    : string.Empty);
            if (MessageBox.Show(confirmText, "Коридор по границе: проверка", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                return;

            PushUndo("Коридор: ось по границе");
            var axis = new CadPolylineEntity
            {
                LayerName = "ПР_Ось_Коридор",
                NetworkType = "Автомобильная дорога",
                WorkStatus = EngineeringWorkStatus.Projected,
                IsEngineeringNetwork = true,
                IsUserEdited = true,
                CorridorWidthM = fit.WidthM
            };
            foreach (var p in fit.Axis)
            {
                axis.Points.Add(p);
                axis.PointZ.Add(SampleTerrainGridZ(p.X, p.Y));
            }
            _project.CadEntities.Add(axis);
            _designRoadWidthM = Math.Clamp(fit.WidthM, 3.0, 60.0);

            _project.RebuildLayerStatesFromEntities();
            FilterLayersList();
            if (MainTabs != null) MainTabs.SelectedIndex = 0;
            FitPlanToScreen();
            CadCanvas.InvalidateVisual();

            TxtStatus.Text = $"Коридор: ось {fit.LengthM:N0} м, ширина {fit.WidthM:F1} м.";
            SetNextStep("нажмите «🛤 Мастер трассы» — он возьмёт построенную ось и ширину коридора.");
            MessageBox.Show(
                fit.Report() +
                $"\n\nСоздана ось: ПР_Ось_Коридор (точек {axis.Points.Count})." +
                $"\nШирина {_designRoadWidthM:F1} м передана мастеру трассы." +
                $"\nВсего объектов: {_project.CadEntities.Count:N0}. Зум {_zoom:F4}.",
                "Коридор: диагностика");
        }

        /// <summary>Выбор исходной линии: ось или контур коридора, если ничего не выделено.</summary>
        private CadPolylineEntity? PickDesignSource(string title)
        {
            var candidates = _project.CadEntities
                .Where(en => en.Points.Count >= 2 && en.IsUserEdited && en.LayerName.StartsWith("ПР_"))
                .OrderByDescending(en => en.Points.Count)
                .ToList();
            if (candidates.Count == 0) return null;

            static double Len(CadPolylineEntity en)
            {
                double len = 0;
                for (int i = 1; i < en.Points.Count; i++)
                    len += Math.Sqrt(Math.Pow(en.Points[i].X - en.Points[i - 1].X, 2) +
                                     Math.Pow(en.Points[i].Y - en.Points[i - 1].Y, 2));
                return len;
            }

            var dlg = new Window
            {
                Title = title,
                Width = 640,
                Height = 440,
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 27, 32)),
                Foreground = System.Windows.Media.Brushes.White
            };
            var panel = new StackPanel { Margin = new Thickness(14) };
            panel.Children.Add(new TextBlock
            {
                Text = "Выберите ось или контур коридора. Контур программа превратит в ось сама.",
                Foreground = System.Windows.Media.Brushes.LightSkyBlue,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8)
            });

            var list = new ListBox
            {
                Height = 280,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(28, 32, 38)),
                Foreground = System.Windows.Media.Brushes.White,
                BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(55, 65, 81))
            };
            foreach (var en in candidates)
            {
                bool isBoundary = CorridorEngine.LooksLikeBoundary(en.Points, out _);
                string kind = isBoundary ? "КОНТУР" : "ось";
                string text = isBoundary
                    ? $"{kind}: {Len(en):N0} м по границе, вершин {en.Points.Count}, слой «{en.LayerName}»"
                    : $"{kind}: {Len(en):N0} м, вершин {en.Points.Count}, слой «{en.LayerName}»";
                list.Items.Add(new ListBoxItem { Content = text, Tag = en });
            }
            list.SelectedIndex = 0;
            panel.Children.Add(list);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
            var btnOk = new Button
            {
                Content = "Проектировать",
                Padding = new Thickness(16, 6, 16, 6),
                Margin = new Thickness(0, 0, 8, 0),
                Background = System.Windows.Media.Brushes.RoyalBlue,
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.Bold
            };
            var btnCancel = new Button
            {
                Content = "Отмена",
                Padding = new Thickness(16, 6, 16, 6),
                Background = System.Windows.Media.Brushes.DimGray,
                Foreground = System.Windows.Media.Brushes.White
            };
            buttons.Children.Add(btnOk);
            buttons.Children.Add(btnCancel);
            panel.Children.Add(buttons);
            dlg.Content = panel;

            CadPolylineEntity? picked = null;
            void Accept()
            {
                if (list.SelectedItem is ListBoxItem item && item.Tag is CadPolylineEntity ent)
                {
                    picked = ent;
                    dlg.DialogResult = true;
                }
            }
            btnOk.Click += (_, _) => Accept();
            btnCancel.Click += (_, _) => dlg.DialogResult = false;
            list.MouseDoubleClick += (_, _) => Accept();

            dlg.ShowDialog();
            return picked;
        }

        /// <summary>Тип улицы и расчётная скорость: от них пересчитываются ширина, радиус и уклон.</summary>
        private bool ShowRoadTypeDialog()
        {
            var types = new (string Title, string Category)[]
            {
                ("Магистральная улица общегородского значения", "II"),
                ("Магистральная улица районного значения", "III"),
                ("Улица местного значения / квартальная", "IV"),
                ("Жилая улица, местный проезд", "V"),
                ("Загородная дорога I категории", "I")
            };

            var dlg = new Window
            {
                Title = "Дорога: тип улицы и расчётная скорость",
                Width = 520,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 27, 32)),
                Foreground = System.Windows.Media.Brushes.White
            };
            var panel = new StackPanel { Margin = new Thickness(16) };
            panel.Children.Add(new TextBlock
            {
                Text = "Выберите тип улицы. Скорость можно изменить — ширина, радиус и уклон пересчитаются по категории.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Media.Brushes.LightSkyBlue,
                Margin = new Thickness(0, 0, 0, 10)
            });

            var cmbType = new ComboBox { Width = 460, Margin = new Thickness(0, 0, 0, 8) };
            foreach (var t in types) cmbType.Items.Add(t.Title);
            cmbType.SelectedIndex = 2;

            var speedBox = new TextBox { Width = 90, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8) };
            var info = new TextBlock { Foreground = System.Windows.Media.Brushes.Gold, TextWrapping = TextWrapping.Wrap };
            var normText = new TextBlock { Foreground = System.Windows.Media.Brushes.LightGray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };

            panel.Children.Add(new TextBlock { Text = "Тип улицы", FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 4) });
            panel.Children.Add(cmbType);
            panel.Children.Add(new TextBlock { Text = "Расчётная скорость, км/ч", FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 4) });
            panel.Children.Add(speedBox);
            panel.Children.Add(info);
            panel.Children.Add(normText);

            bool updating = false;
            void ApplyNorm(string category, double speed)
            {
                var n = DesignNorms.ForCategory(category);
                _designCategory = category;
                _designSpeedKmh = speed;
                _designRoadWidthM = n.LaneWidthM * n.Lanes;
                _designMinRadiusM = n.MinRadiusM;
                _designMaxGradePermille = n.MaxGradePermille;
                info.Text = $"Проезжая часть: {_designRoadWidthM:F1} м; минимальный радиус: {n.MinRadiusM:F0} м; " +
                            $"предельный уклон: {n.MaxGradePermille:F0}‰";
                normText.Text = n.Reference + ". При изменении скорости категория выбирается по ближайшей нормативной.";
            }

            void RefreshFromType()
            {
                if (updating) return;
                updating = true;
                var n = DesignNorms.ForCategory(types[Math.Max(0, cmbType.SelectedIndex)].Category);
                speedBox.Text = n.DesignSpeedKmh.ToString("F0");
                ApplyNorm(n.Category, n.DesignSpeedKmh);
                updating = false;
            }

            void RefreshFromSpeed()
            {
                if (updating) return;
                if (!double.TryParse(speedBox.Text.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double speed))
                    return;
                speed = Math.Clamp(speed, 20, 150);
                updating = true;
                string bestCat = "V";
                double bestDiff = double.MaxValue;
                foreach (string cat in new[] { "I", "II", "III", "IV", "V" })
                {
                    var n = DesignNorms.ForCategory(cat);
                    double diff = Math.Abs(n.DesignSpeedKmh - speed);
                    if (diff < bestDiff) { bestDiff = diff; bestCat = cat; }
                }
                int idx = Array.FindIndex(types, t => t.Category == bestCat);
                if (idx >= 0) cmbType.SelectedIndex = idx;
                ApplyNorm(bestCat, speed);
                updating = false;
            }

            cmbType.SelectionChanged += (_, _) => RefreshFromType();
            speedBox.LostFocus += (_, _) => RefreshFromSpeed();
            speedBox.KeyDown += (_, ev) => { if (ev.Key == Key.Enter) RefreshFromSpeed(); };
            RefreshFromType();

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
            var btnOk = new Button { Content = "Проектировать", Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(0, 0, 8, 0), Background = System.Windows.Media.Brushes.RoyalBlue, Foreground = System.Windows.Media.Brushes.White, FontWeight = FontWeights.Bold };
            var btnCancel = new Button { Content = "Отмена", Padding = new Thickness(16, 6, 16, 6), Background = System.Windows.Media.Brushes.DimGray, Foreground = System.Windows.Media.Brushes.White };
            buttons.Children.Add(btnOk);
            buttons.Children.Add(btnCancel);
            panel.Children.Add(buttons);
            dlg.Content = panel;

            btnOk.Click += (_, _) =>
            {
                RefreshFromSpeed();
                dlg.DialogResult = true;
            };
            btnCancel.Click += (_, _) => dlg.DialogResult = false;
            return dlg.ShowDialog() == true;
        }

        /// <summary>Мастер трассы: по выбранной линии A→Б строит варианты коридора и выбирает лучший по стоимости.</summary>
        private async void BtnRouteMaster_Click(object sender, RoutedEventArgs e)
        {
            DesignLog($"Мастер трассы: старт. Выделено: {(_selectedEntity == null ? "нет" : _selectedEntity.LayerName + ", точек " + _selectedEntity.Points.Count)}");
            // Берём именно нарисованную ось: последняя пользовательская линия, а не случайный объект из DXF
            double LineLength(CadPolylineEntity en)
            {
                double len = 0;
                for (int i = 1; i < en.Points.Count; i++)
                    len += Math.Sqrt(Math.Pow(en.Points[i].X - en.Points[i - 1].X, 2) + Math.Pow(en.Points[i].Y - en.Points[i - 1].Y, 2));
                return len;
            }

            var drawn = _project.CadEntities
                .Where(en => en.Points.Count >= 2 && en.IsUserEdited && en.LayerName.StartsWith("ПР_") &&
                             !CorridorEngine.LooksLikeBoundary(en.Points, out _))
                .ToList();

            // Контуры коридора, обведённые пользователем (ось не обязательна)
            var drawnBoundaries = _project.CadEntities
                .Where(en => en.Points.Count >= 4 && en.IsUserEdited && en.LayerName.StartsWith("ПР_") &&
                             CorridorEngine.LooksLikeBoundary(en.Points, out _))
                .OrderByDescending(en => en.Points.Count)
                .ToList();

            CadPolylineEntity MakeAxis(CorridorFit fit)
            {
                var axis = new CadPolylineEntity
                {
                    LayerName = "ПР_Ось_Коридор",
                    NetworkType = "Автомобильная дорога",
                    WorkStatus = EngineeringWorkStatus.Projected,
                    IsEngineeringNetwork = true,
                    IsUserEdited = true,
                    CorridorWidthM = fit.WidthM
                };
                foreach (var p in fit.Axis)
                {
                    axis.Points.Add(p);
                    axis.PointZ.Add(SampleTerrainGridZ(p.X, p.Y));
                }
                return axis;
            }

            var line = _selectedEntity;
            CorridorFit? corridor = null;

            // Выбран замкнутый контур коридора — строим ось по нему, ось рисовать не нужно
            if (line != null && line.Points.Count >= 4 && CorridorEngine.LooksLikeBoundary(line.Points, out _))
            {
                if (!CorridorEngine.TryBuildAxis(line.Points, out var fit, out string fitError))
                {
                    MessageBox.Show("Не удалось построить ось по контуру коридора.\n" + fitError +
                                    "\n\nПроверьте, что контур замкнут и обведён по границе коридора.", "Мастер трассы");
                    return;
                }
                corridor = fit;
                line = MakeAxis(fit);
            }

            if (line != null && line.Points.Count >= 2 && LineLength(line) > 5000)
                line = drawn.Where(en => LineLength(en) <= 5000).OrderByDescending(en => en.Points.Count).FirstOrDefault();
            if (line == null)
                line = drawn.Where(en => LineLength(en) <= 5000).OrderByDescending(en => en.Points.Count).FirstOrDefault();

            // Оси нет, но есть контур коридора — работаем от коридора
            if ((line == null || line.Points.Count < 2) && drawnBoundaries.Count > 0)
            {
                if (CorridorEngine.TryBuildAxis(drawnBoundaries[0].Points, out var fit2, out string fitError2))
                {
                    corridor = fit2;
                    line = MakeAxis(fit2);
                }
                else
                {
                    MessageBox.Show("Не удалось построить ось по контуру коридора.\n" + fitError2, "Мастер трассы");
                    return;
                }
            }

            if (line == null || line.Points.Count < 2)
            {
                // Ничего не выделено: даём выбрать ось/контур явно, а не угадываем
                var picked = PickDesignSource("Мастер трассы: выберите ось или контур");
                if (picked != null)
                {
                    _selectedEntity = picked;
                    ShowEntityBanner(picked);
                    CadCanvas.InvalidateVisual();
                    BtnRouteMaster_Click(sender, e);
                    return;
                }

                MessageBox.Show("Не найдена ни ось, ни контур коридора.\n\n" +
                                "1) Нарисуйте ось: «✏️ Полилиния» → 2–3 точки → правый клик.\n" +
                                "2) Или обведите границу коридора и замкните её.\n" +
                                "3) Затем снова «Мастер трассы» или выберите линию в списке.",
                    "Мастер трассы");
                return;
            }

            if (LineLength(line) > 5000)
            {
                MessageBox.Show("Выбранная линия длиннее 5 км — это объект съёмки, а не ось дороги. Нарисуйте ось или контур коридора.", "Мастер трассы");
                return;
            }

            double corridorWidth = corridor?.WidthM ?? (line.CorridorWidthM > 0 ? line.CorridorWidthM : 0);
            // Ширина контура — это весь коридор (проезжая часть + обочины), а не только асфальт
            double roadWidth = corridorWidth > 0
                ? Math.Clamp(corridorWidth - 4.0, 3.0, 60.0)
                : Math.Clamp(_designRoadWidthM, 3.0, 60.0);
            if (corridorWidth > 0) _designRoadWidthM = roadWidth;
            double offsetRange = corridorWidth > 0
                ? Math.Max(0.5, (corridorWidth - roadWidth) / 2.0 - 0.5)
                : 30.0;
            int variantCount = corridorWidth > 0 ? 3 : 5;

            _lastDesignNote = corridor != null
                ? $"Источник: контур ({corridor.BoundaryVertices} вершин), ось {corridor.LengthM:N0} м, ширина {corridor.WidthM:F1} м, метод «{corridor.Method}»."
                : $"Источник: ось {LineLength(line):N0} м" +
                  (line.CorridorWidthM > 0 ? $", ширина коридора {line.CorridorWidthM:F1} м." : ".");

            // Одно окно проверки исходных данных: размеры, предупреждения, подтверждение
            if (corridor != null)
            {
                string warnings = string.Empty;
                if (corridor.LengthM < 25.0 || corridor.WidthM < 3.0)
                    warnings += "\n\nВНИМАНИЕ: контур слишком мал для дороги — проверьте, что выбран нужный объект.";
                if (corridor.LengthM > 5000 || corridor.WidthM > 80)
                    warnings += "\n\nВНИМАНИЕ: контур крупный — похоже на границу объекта, а не на коридор дороги.";

                var confirmSource = MessageBox.Show(
                    $"Исходные данные — контур коридора:\n\n{corridor.Report()}\n\n" +
                    $"Дорога будет построена ВНУТРИ контура: проезжая часть {Math.Max(3.0, corridor.WidthM - 4.0):F1} м, " +
                    "обочины по 2 м, внешняя кромка — по границе контура." +
                    warnings +
                    "\n\nПродолжить проектирование по этому контуру?\n" +
                    "Если это не тот контур — нажмите «Нет», выделите нужный и повторите.",
                    "Мастер трассы: проверка контура", MessageBoxButton.YesNo);
                if (confirmSource != MessageBoxResult.Yes) return;
            }

            // Автоматически строим ЦММ, если пользователь не сделал этого вручную
            if (_terrainResult?.Surface == null && _project.CadEntities.Count > 0)
            {
                try
                {
                    TxtStatus.Text = "Мастер трассы: строю ЦММ по съёмке автоматически...";
                    var entitiesSnapshot = _project.CadEntities.ToList();
                    var labelsSnapshot = _project.TextLabels.ToList();
                    var auto = await Task.Run(() => TerrainEngine.Build(entitiesSnapshot,
                        new TerrainSettings { GridStepM = 3.0, MaxTinPoints = 40000, ContourIntervalsM = Array.Empty<double>() },
                        null, labelsSnapshot));
                    if (auto.Surface != null)
                    {
                        _terrainResult = auto;
                        DesignLog($"Авто-ЦММ: точек {auto.Surface.Points.Count:N0}, TIN {auto.Surface.TriangleCount:N0}, DEM {auto.Surface.DemNx}×{auto.Surface.DemNy}.");
                        TxtStatus.Text = $"ЦММ построена автоматически: {auto.Surface.Points.Count:N0} точек.";
                    }
                    else
                    {
                        DesignLog("Авто-ЦММ не построена: " + string.Join("; ", auto.Warnings));
                    }
                }
                catch (Exception ex)
                {
                    DesignLog("Авто-ЦММ, ошибка: " + ex.Message);
                }
            }

            DesignLog(_lastDesignNote + $" Ширина {roadWidth:F1} м, радиус {_designMinRadiusM:F0} м, уклон {_designMaxGradePermille:F0}‰.");
            if (!ShowRoadTypeDialog()) { DesignLog("Мастер трассы: пользователь отменил выбор типа улицы."); return; }
            _lastDesignNote += $" Категория {_designCategory}, скорость {_designSpeedKmh:F0} км/ч.";

            // Для обычной оси ширину мог изменить мастер уточнений; для контура она задана границей
            // Ширина контура — весь коридор; проезжая часть берётся по типу улицы, а не по всему контуру
            if (corridorWidth >= 9.0 && _designRoadWidthM < 5.5) _designRoadWidthM = 6.0;
            roadWidth = Math.Clamp(_designRoadWidthM, 3.5, corridorWidth > 0 ? Math.Max(3.5, corridorWidth - 1.0) : 60.0);
            offsetRange = corridorWidth > 0
                ? Math.Max(0.5, (corridorWidth - roadWidth) / 2.0 - 0.5)
                : 30.0;

            var start = (line.Points[0].X, line.Points[0].Y);
            var finish = (line.Points[^1].X, line.Points[^1].Y);

            // Сети нужны для оценки перекладки
            var networks = _project.CadEntities
                .Where(en => en.IsEngineeringNetwork && en.Points.Count >= 2)
                .Select(en => en.Points.Select(p => (p.X, p.Y)).ToArray())
                .ToList();

            var boundPoly = (corridor != null && line != null)
                ? (_selectedEntity != null && CorridorEngine.LooksLikeBoundary(_selectedEntity.Points, out _) ? _selectedEntity.Points : drawnBoundaries.FirstOrDefault()?.Points)
                : (_project.ProjectBoundaryPolygon.Count >= 3 ? _project.ProjectBoundaryPolygon : null);

            var axisPoints = line.Points.Select(p => (p.X, p.Y)).ToList();
            var variants = RouteVariantsEngine.BuildAlongAxis(axisPoints,
                (x, y) => SampleTerrainGridZ(x, y),
                roadWidth, _designMinRadiusM, _designMaxGradePermille,
                offsetRange, variantCount, networks, boundPoly);
            _lastRouteVariants = variants;

            if (variants.Count == 0)
            {
                DesignLog($"Мастер трассы: вариантов 0. Точек оси {axisPoints.Count}, длина {LineLength(line):N0} м.");
                MessageBox.Show("Не удалось построить варианты: ось короче 20 м или содержит только повторяющиеся точки.\n" +
                                $"Точек в оси: {axisPoints.Count}, длина {LineLength(line):N0} м.",
                    "Мастер трассы");
                return;
            }

            string report = RouteVariantsEngine.BuildReport(variants, roadWidth, _designMinRadiusM, _designMaxGradePermille);
            if (corridor != null)
                report = corridor.Report() + "\n\n" + report;
            TxtRoadBridgeSummary.Text = report;

            _lastRoadWidth = roadWidth;
            _lastCorridorWidth = corridorWidth;
            DrawRouteVariantsOnPlan(variants);
            TxtStatus.Text = $"Построено вариантов: {variants.Count}. Выберите нужный на плане.";
            SetNextStep("щёлкните по варианту на плане и нажмите «✅ Применить вариант».");
            MessageBox.Show($"На план нанесены {variants.Count} вариантов трассы.\n\nЩёлкните нужный вариант на плане и нажмите «✅ Применить вариант».", "Мастер трассы");
            return;
        }

        /// <summary>Нанести все варианты на план для выбора пользователем.</summary>
        private void DrawRouteVariantsOnPlan(List<RouteVariant> variants)
        {
            foreach (var old in _project.CadEntities.Where(e => e.LayerName.StartsWith("ПР_Вариант", StringComparison.Ordinal)).ToList())
                _project.CadEntities.Remove(old);
            _variantMap.Clear();
            foreach (var v in variants)
            {
                var variantEnt = new CadPolylineEntity
                {
                    LayerName = $"ПР_Вариант_{v.Index}",
                    NetworkType = "Вариант трассы",
                    WorkStatus = EngineeringWorkStatus.Projected,
                    IsProposedOptimization = true,
                    IsUserEdited = true
                };
                foreach (var pt in v.Points) { variantEnt.Points.Add((pt.E, pt.N)); variantEnt.PointZ.Add(pt.Z); }
                _project.CadEntities.Add(variantEnt);
                _variantMap[variantEnt] = v;
            }
            _project.RebuildLayerStatesFromEntities();
            FilterLayersList();
            var all = variants.SelectMany(v => v.Points).ToList();
            if (all.Count > 0) FitBoundsToScreen(all.Min(p => p.E), all.Min(p => p.N), all.Max(p => p.E), all.Max(p => p.N));
            var firstVariant = _variantMap.Keys.FirstOrDefault();
            if (firstVariant != null)
            {
                _selectedEntity = firstVariant;
                ShowEntityBanner(firstVariant);
                TxtStatus.Text = "Вариант 1 выбран. Щёлкните другой вариант или нажмите «✅ Применить выбранный вариант».";
            }
            CadCanvas.InvalidateVisual();
            RoadProfileCanvas?.InvalidateVisual();
            RoadsDesignCanvas?.InvalidateVisual();
        }

        private void BtnExportProjectRoad_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Экспорт проекта дороги",
                Filter = "AutoCAD DXF (*.dxf)|*.dxf",
                FileName = "Проект_дороги_МСК25.dxf"
            };
            if (dlg.ShowDialog() != true) return;

            var variant = (_selectedEntity != null && _variantMap.TryGetValue(_selectedEntity, out var sel)) ? sel : _lastRouteVariants.FirstOrDefault();
            var dxf = ProjectRoadExportEngine.ExportDxfAndDwg(dlg.FileName, _project, variant, _lastRoadWidth, (x, y) => SampleTerrainGridZ(x, y));
            string pdfPath = System.IO.Path.ChangeExtension(dlg.FileName, ".pdf");
            var pdf = ProjectRoadExportEngine.ExportPdfAlbum(pdfPath, _project, variant, _lastRoadWidth,
                _designCategory, _designSpeedKmh, TxtRoadBridgeSummary.Text, (x, y) => SampleTerrainGridZ(x, y));
            MessageBox.Show(dxf.Message + "\n" + pdf.Message, "Экспорт проекта дороги");
        }

        private void BtnOpenRoadEditor_Click(object sender, RoutedEventArgs e)
        {
            if (_lastRouteVariants.Count == 0)
            {
                MessageBox.Show("Сначала постройте трассу через «🛣 Мастер трассы».", "Редактор трассы");
                return;
            }
            var current = (_selectedEntity != null && _variantMap.TryGetValue(_selectedEntity, out var sel)) ? sel : _lastRouteVariants[0];
            var dlg = new RoadInteractiveEditorWindow(_project, current.Points, current.DesignZ, _lastRoadWidth,
                (x, y) => SampleTerrainGridZ(x, y),
                (newPts, newDz) =>
                {
                    current.Points.Clear();
                    current.Points.AddRange(newPts);
                    current.DesignZ.Clear();
                    current.DesignZ.AddRange(newDz);
                    ApplyRouteVariant(current, _lastRoadWidth, _lastCorridorWidth);
                }) { Owner = this };
            dlg.ShowDialog();
        }

        private void BtnOpenRelocationWindow_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new NetworkRelocationWindow(_project) { Owner = this };
            dlg.ShowDialog();
        }

        private void TglTabletGrid_Changed(object sender, RoutedEventArgs e)
        {
            Engines.TabletAndArchiveIndexEngine.ShowTabletGridOverlay = TglTabletGrid.IsChecked == true;
            CadCanvas?.InvalidateVisual();
        }

        private void LstSources_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            // Большой список источников прокручивается сам, даже если колесо мыши
            // иначе перехватывается внешним контейнером панели.
            var viewer = FindDescendantScrollViewer(LstSources);
            if (viewer == null) return;

            viewer.ScrollToVerticalOffset(viewer.VerticalOffset - e.Delta * 0.75);
            e.Handled = true;
        }

        private static ScrollViewer? FindDescendantScrollViewer(DependencyObject root)
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is ScrollViewer viewer) return viewer;
                var nested = FindDescendantScrollViewer(child);
                if (nested != null) return nested;
            }
            return null;
        }

        private async void BtnImportPrinCe_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_currentProjectFilePath) || !File.Exists(_currentProjectFilePath))
            {
                MessageBox.Show("Сначала сохраните текущий проект (.encproj). Импортированные материалы будут помещены рядом с ним в отдельный каталог данных, чтобы их можно было восстановить при повторном открытии именно этого проекта.",
                    "Импорт i30VR / LandStar", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            BusyOverlay.Visibility = Visibility.Visible;
            OverlayProgressBar.IsIndeterminate = true;
            TxtOverlayTitle.Text = "Поиск PrinCe i30VR и LandStar...";
            TxtOverlayDetail.Text = "Проверяются подключённые USB-накопители. Исходные данные на устройстве не изменяются.";
            try
            {
                var scan = await Task.Run(() => PrinCeDeviceImportEngine.ScanConnectedStorage());
                string devices = scan.ReceiverRoots.Count > 0
                    ? "i30VR: " + string.Join(", ", scan.ReceiverRoots)
                    : "i30VR: не обнаружен как USB-диск.";
                string controllers = scan.LandStarProjectRoots.Count > 0
                    ? "LandStar: " + string.Join(", ", scan.LandStarProjectRoots)
                    : "LandStar: папка CHCNAV/Projects не обнаружена среди дисков.";
                string warningText = scan.Warnings.Count > 0 ? "\n\nПримечания:\n" + string.Join("\n", scan.Warnings.Take(8)) : string.Empty;
                if (scan.CandidateFiles == 0)
                {
                    MessageBox.Show(devices + "\n" + controllers + warningText +
                        "\n\nНайденных файлов для импорта нет. Android MTP-устройства без буквы диска пока не копируются: для них нужен отдельный Windows Portable Devices-адаптер.",
                        "Поиск оборудования", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                var choice = MessageBox.Show(devices + "\n" + controllers +
                    $"\n\nНайдено файлов: {scan.CandidateFiles:N0}; объём: {scan.CandidateBytes / 1024d / 1024d:N1} МБ." +
                    "\n\nСкопировать найденные данные в каталог текущего проекта? Исходники на приборах останутся нетронутыми." + warningText,
                    "Импорт GNSS / LandStar", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (choice != MessageBoxResult.Yes) return;

                string projectFolder = Path.GetDirectoryName(_currentProjectFilePath)!;
                string dataRoot = Path.Combine(projectFolder,
                    Path.GetFileNameWithoutExtension(_currentProjectFilePath) + ".data", "DeviceImports");
                OverlayProgressBar.IsIndeterminate = false;
                var progress = new Progress<(int Done, int Total, string Current)>(p =>
                {
                    OverlayProgressBar.Maximum = Math.Max(1, p.Total);
                    OverlayProgressBar.Value = p.Done;
                    TxtOverlayTitle.Text = $"Копирование данных: {p.Done:N0} / {p.Total:N0}";
                    TxtOverlayDetail.Text = p.Current;
                });
                var imported = await PrinCeDeviceImportEngine.CopyAsync(scan, dataRoot, progress);
                var existing = new HashSet<string>(_project.SourceFiles.Select(s => s.FilePath), StringComparer.OrdinalIgnoreCase);
                foreach (var source in imported.Sources)
                    if (existing.Add(source.FilePath)) _project.SourceFiles.Add(source);

                await SaveProjectToPathAsync(_currentProjectFilePath);
                RefreshAllViews();
                TxtStatus.Text = $"Импорт оборудования завершён: скопировано {imported.Copied:N0}, без изменений {imported.Unchanged:N0}, ошибок {imported.Errors.Count:N0}.";
                string errors = imported.Errors.Count > 0
                    ? "\n\nПервые ошибки:\n" + string.Join("\n", imported.Errors.Take(10))
                    : string.Empty;
                MessageBox.Show($"Импорт завершён.\nСкопировано файлов: {imported.Copied:N0}\nУже актуальны: {imported.Unchanged:N0}\nДобавлено источников проекта: {imported.Sources.Count:N0}\nОшибок: {imported.Errors.Count:N0}\n\nКаталог: {dataRoot}" + errors,
                    "Импорт PrinCe / LandStar", MessageBoxButton.OK,
                    imported.Errors.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                TxtStatus.Text = "Ошибка импорта i30VR / LandStar: " + ex.Message;
                SessionBlackBoxLogger.Log("GNSS", "Ошибка импорта PrinCe/LandStar: " + ex);
                MessageBox.Show(ex.Message, "Импорт GNSS / LandStar", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                BusyOverlay.Visibility = Visibility.Collapsed;
                OverlayProgressBar.IsIndeterminate = false;
            }
        }

        private async void BtnForceFullRescan_Click(object sender, RoutedEventArgs e)
        {
            BusyOverlay.Visibility = Visibility.Visible;
            OverlayProgressBar.IsIndeterminate = true;
            TxtOverlayTitle.Text = "Индексация GoPro, БПЛА и наземной съёмки...";
            TxtOverlayDetail.Text = "Инкрементальное обновление GPS-медиа; планшеты подхватываются автоматически при открытии объекта.";
            TxtStatus.Text = "⏳ Индексация выполняется. Текущий этап отображается в окне процесса.";

            try
            {
                var progress = new Progress<(int Done, int Total, string FileName)>(p =>
                {
                    OverlayProgressBar.IsIndeterminate = false;
                    OverlayProgressBar.Maximum = Math.Max(1, p.Total);
                    OverlayProgressBar.Value = p.Done;
                    TxtOverlayTitle.Text = $"Индексация: обработано {p.Done} из {p.Total}";
                    TxtOverlayDetail.Text = p.FileName;
                });

                int cnt = await Task.Run(() =>
                    Engines.FieldMediaEngine.AutoScanAllDrivesAndMatchProject(_project, forceFullRescan: false, progress));

                TxtStatus.Text = $"Индекс медиа обновлён: {cnt} GPS-материалов в области объекта. Планшеты подключаются автоматически при открытии проекта.";
                CadCanvas?.InvalidateVisual();
            }
            catch (Exception ex)
            {
                TxtStatus.Text = "Ошибка индексации: " + ex.Message;
                DesignLog("Индексация: " + ex);
                MessageBox.Show("Индексация завершилась с ошибкой:\n\n" + ex.Message,
                    "Индексация ExpertNormCAD", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                BusyOverlay.Visibility = Visibility.Collapsed;
                OverlayProgressBar.IsIndeterminate = false;
            }
        }

        private void BtnExportGostCad_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Экспорт оцифрованной карты в AutoCAD (DXF / DWG)",
                Filter = "AutoCAD DXF (*.dxf)|*.dxf|AutoCAD DWG (*.dwg)|*.dwg",
                FileName = "Цифровая_карта_ГОСТ.dxf"
            };

            if (dlg.ShowDialog() == true)
            {
                var issues = Engines.DigitalMapInterchangeEngine.ValidateExchange(_project);
                if (issues.Count > 0)
                {
                    string report = "Перед экспортом обнаружены замечания:\n\n" +
                        string.Join("\n", issues.Select(x => "• " + x)) +
                        "\n\nПродолжить экспорт? Неизвестные высоты будут явно помечены в семантических данных.";
                    if (MessageBox.Show(report, "Проверка цифровой карты", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                        return;
                }
                string msg = Engines.CameralGostExportEngine.ExportToDxfOrDwg(dlg.FileName, _project);
                TxtStatus.Text = msg;
                MessageBox.Show(msg, "Экспорт в AutoCAD завершён", MessageBoxButton.OK,
                    issues.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
            }
        }

        private void BtnOpenNormativeMappings_Click(object sender, RoutedEventArgs e)
        {
            var window = new NormativeMappingWindow(this);
            window.ShowDialog();
        }

        private void BtnExportMapInfo_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Экспорт цифровой карты в MapInfo",
                Filter = "MapInfo Interchange (*.mif)|*.mif",
                FileName = "Цифровая_карта_ExpertNormCAD.mif",
                AddExtension = true
            };
            if (dlg.ShowDialog() != true) return;

            var issues = Engines.DigitalMapInterchangeEngine.ValidateExchange(_project);
            if (issues.Count > 0)
            {
                string report = "Перед экспортом обнаружены замечания:\n\n" +
                    string.Join("\n", issues.Select(x => "• " + x)) +
                    "\n\nПродолжить экспорт с сохранением исходных координат и признаков неизвестных данных?";
                if (MessageBox.Show(report, "Проверка цифровой карты", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                    return;
            }

            try
            {
                string msg = Engines.DigitalMapInterchangeEngine.ExportMapInfo(dlg.FileName, _project);
                TxtStatus.Text = msg;
                MessageBox.Show(msg, "Экспорт MapInfo завершён", MessageBoxButton.OK,
                    issues.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                string msg = "Ошибка экспорта MapInfo: " + ex.Message;
                TxtStatus.Text = msg;
                MessageBox.Show(msg, "Экспорт MapInfo", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnExportNewRoadProject_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFolderDialog { Title = "Выберите папку для выгрузки нового проекта (DXF/DWG и PDF)" };
            if (dlg.ShowDialog() != true) return;

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmm");
            string dxfPath = Path.Combine(dlg.FolderName, $"Проект_дороги_МСК25_{stamp}.dxf");
            string pdfPath = Path.Combine(dlg.FolderName, $"Альбом_ПД_Дорога_{stamp}.pdf");

            var current = _lastRouteVariants.FirstOrDefault();
            var rDxf = ProjectRoadExportEngine.ExportDxfAndDwg(dxfPath, _project, current, _lastRoadWidth, (x, y) => SampleTerrainGridZ(x, y));
            var rPdf = ProjectRoadExportEngine.ExportPdfAlbum(pdfPath, _project, current, _lastRoadWidth, _designCategory, _designSpeedKmh,
                TxtRoadBridgeSummary.Text ?? "", (x, y) => SampleTerrainGridZ(x, y));

            TxtStatus.Text = "Новый проект выгружен в DXF/DWG и PDF.";
            MessageBox.Show(
                "Комплект чертежей нового проекта успешно сформирован:\n" +
                "• Файл DXF / DWG в координатах МСК-25 со слоями проектной дороги (ПР_*), откосами, ливнёвкой, опорами освещения и пикетажем.\n" +
                "• Векторный PDF-альбом (3 листа со штампом ГОСТ 21.101): план дороги, продольный профиль с ведомостью выемки/отсыпки и схема перекладки сетей.\n\n" +
                $"{rDxf.Message}\n{rPdf.Message}", "Выгрузка проекта дороги");
        }

        private void BtnApplySelectedVariant_Click(object sender, RoutedEventArgs e)
        {
            if (_lastRouteVariants.Count == 0) { MessageBox.Show("Сначала выполните «Мастер трассы».", "Выбор варианта"); return; }
            if (_selectedEntity == null || !_variantMap.TryGetValue(_selectedEntity, out var chosen))
            {
                MessageBox.Show("Щёлкните по линии варианта на плане, затем нажмите «✅ Применить вариант».", "Выбор варианта");
                return;
            }
            ApplyRouteVariant(chosen, _lastRoadWidth, _lastCorridorWidth);
        }

        /// <summary>Живой продольный профиль и поперечник выбранного варианта дороги.</summary>
        /// <summary>Чистый проектный план во вкладке «Дороги и мосты»: только ПР_*, без съёмки.</summary>
        private double _lastDesignMidE, _lastDesignMidN, _lastDesignScale = 1.0;
        private bool _designIs3D;
        private double _designYaw3D = 32.0, _designPitch3D = 52.0;

        private (float SX, float SY) ProjectDesignPoint(double x, double y, double zRel, int w, int h)
        {
            double px = x, py = y;
            if (_designIs3D)
                (px, py) = GeoAndRasterEngine.ProjectPoint3D(x, y, zRel, _lastDesignMidE, _lastDesignMidN, _designYaw3D, _designPitch3D, 2.0);
            return ((float)((px - _lastDesignMidE) * _lastDesignScale + w * 0.5 + _designPanX),
                    (float)(h * 0.5 - (py - _lastDesignMidN) * _lastDesignScale + _designPanY));
        }

        private void RoadsDesignCanvas_PaintSurface(object sender, SKPaintSurfaceEventArgs e)
        {
            var canvas = e.Surface.Canvas;
            int w = e.Info.Width, h = e.Info.Height;
            canvas.Clear(new SKColor(11, 18, 32));

            using var titleFont = new SKFont(SKTypeface.Default, 13f);
            using var font = new SKFont(SKTypeface.Default, 10f);
            using var text = new SKPaint { Color = new SKColor(226, 232, 240), IsAntialias = true };
            using var dim = new SKPaint { Color = new SKColor(148, 163, 184), IsAntialias = true };

            bool hasApplied = _project.CadEntities.Any(x => x.LayerName == "ПР_Трасса_оптимум");
            var entities = _project.CadEntities
                .Where(x => x.LayerName != null && x.LayerName.StartsWith("ПР_") && x.Points.Count > 0)
                .Where(x => x.LayerName != "ПР_Перекладка" && x.LayerName != "ПР_Новая_линия")
                .Where(x => hasApplied || !x.LayerName.StartsWith("ПР_Вариант"))
                .ToList();
            if (entities.Count == 0)
            {
                canvas.DrawText("Второе окно проектирования дороги: обведите коридор/ось и нажмите «🛣 Мастер трассы».",
                    16, 30, SKTextAlign.Left, titleFont, dim);
                return;
            }

            var focus = entities.Where(x => x.LayerName is "ПР_Трасса_оптимум" or "ПР_Кромка" or "ПР_Обочина" or "ПР_ПолосаОтвода" or "ПР_Вариант_1").ToList();
            if (focus.Count == 0) focus = entities;

            double minE = focus.SelectMany(x => x.Points).Min(p => p.X);
            double maxE = focus.SelectMany(x => x.Points).Max(p => p.X);
            double minN = focus.SelectMany(x => x.Points).Min(p => p.Y);
            double maxN = focus.SelectMany(x => x.Points).Max(p => p.Y);
            _lastDesignMidE = (minE + maxE) / 2;
            _lastDesignMidN = (minN + maxN) / 2;
            _lastDesignScale = Math.Clamp(Math.Min((w - 80) / Math.Max(10, maxE - minE), (h - 90) / Math.Max(10, maxN - minN)), 0.05, 40) * _designZoom;

            double zBase = SampleTerrainGridZ(_lastDesignMidE, _lastDesignMidN);
            SKPoint P(double x, double y, double zOff = 0)
            {
                double zr = _designIs3D ? (SampleTerrainGridZ(x, y) - zBase + zOff) : 0;
                var s = ProjectDesignPoint(x, y, zr, w, h);
                return new SKPoint(s.SX, s.SY);
            }

            if (_designIs3D)
            {
                using var meshPaint = new SKPaint { Color = new SKColor(56, 189, 248, 45), StrokeWidth = 1f, Style = SKPaintStyle.Stroke };
                int steps = 20;
                double dE = (maxE - minE + 60) / steps, dN = (maxN - minN + 60) / steps;
                for (int i = 0; i <= steps; i++)
                {
                    double gx = minE - 30 + i * dE;
                    using var p1 = new SKPath();
                    for (int j = 0; j <= steps; j++)
                    {
                        var sp = P(gx, minN - 30 + j * dN);
                        if (j == 0) p1.MoveTo(sp); else p1.LineTo(sp);
                    }
                    canvas.DrawPath(p1, meshPaint);
                }
            }
            else
            {
                using var surveyLine = new SKPaint { Color = new SKColor(100, 116, 139, 50), StrokeWidth = 1f, Style = SKPaintStyle.Stroke };
                foreach (var bg in _project.CadEntities)
                {
                    if ((bg.LayerName != null && bg.LayerName.StartsWith("ПР_")) || bg.Points.Count < 2) continue;
                    if (bg.Points.Max(p => p.X) < minE - 60 || bg.Points.Min(p => p.X) > maxE + 60) continue;
                    if (bg.Points.Max(p => p.Y) < minN - 60 || bg.Points.Min(p => p.Y) > maxN + 60) continue;
                    using var pth = new SKPath();
                    for (int i = 0; i < bg.Points.Count; i++)
                    {
                        var sp = P(bg.Points[i].X, bg.Points[i].Y);
                        if (i == 0) pth.MoveTo(sp); else pth.LineTo(sp);
                    }
                    canvas.DrawPath(pth, surveyLine);
                }
            }

            var edges = entities.Where(x => x.LayerName == "ПР_Кромка" && x.Points.Count >= 2).ToList();
            if (edges.Count >= 2)
            {
                using var roadPoly = new SKPath();
                for (int i = 0; i < edges[0].Points.Count; i++)
                {
                    var sp = P(edges[0].Points[i].X, edges[0].Points[i].Y, 0.35);
                    if (i == 0) roadPoly.MoveTo(sp); else roadPoly.LineTo(sp);
                }
                for (int i = edges[1].Points.Count - 1; i >= 0; i--)
                    roadPoly.LineTo(P(edges[1].Points[i].X, edges[1].Points[i].Y, 0.35));
                roadPoly.Close();
                using var asphaltFill = new SKPaint { Color = new SKColor(51, 65, 85, 210), Style = SKPaintStyle.Fill, IsAntialias = true };
                canvas.DrawPath(roadPoly, asphaltFill);
            }

            foreach (var ent in entities)
            {
                var color = ent == _selectedEntity ? SKColors.White : GetPdfStandardNetworkColor(ent);
                if (ent.LayerName == "ПР_Откос_Выемка") color = new SKColor(248, 113, 113, 210);
                if (ent.LayerName == "ПР_Откос_Насыпь") color = new SKColor(52, 211, 153, 210);

                if (ent.LayerName is "ПР_Дождеприемник" or "ПР_Освещение")
                {
                    double cx = ent.Points.Average(p => p.X), cy = ent.Points.Average(p => p.Y);
                    var spBase = P(cx, cy, 0.35);
                    using var fill = new SKPaint { Color = color, Style = SKPaintStyle.Fill, IsAntialias = true };
                    canvas.DrawCircle(spBase.X, spBase.Y, ent.LayerName == "ПР_Освещение" ? 3.5f : 2.8f, fill);
                    if (_designIs3D && ent.LayerName == "ПР_Освещение")
                    {
                        var spTop = P(cx, cy, 7.5);
                        using var poleLine = new SKPaint { Color = new SKColor(253, 224, 71), StrokeWidth = 2.0f, Style = SKPaintStyle.Stroke };
                        canvas.DrawLine(spBase, spTop, poleLine);
                    }
                    continue;
                }

                if (ent.LayerName is "ПР_Откос_Выемка" or "ПР_Откос_Насыпь")
                {
                    using var tickPaint = new SKPaint { Color = color, StrokeWidth = 1.3f, Style = SKPaintStyle.Stroke, IsAntialias = true };
                    for (int i = 1; i < ent.Points.Count; i++)
                    {
                        var a = P(ent.Points[i - 1].X, ent.Points[i - 1].Y);
                        var b = P(ent.Points[i].X, ent.Points[i].Y);
                        canvas.DrawLine(a, b, tickPaint);
                        float dx = b.X - a.X, dy = b.Y - a.Y;
                        float len = (float)Math.Sqrt(dx * dx + dy * dy);
                        if (len > 4f)
                        {
                            float nx = -dy / len, ny = dx / len;
                            float tickLen = (i % 2 == 0) ? 7f : 4f;
                            canvas.DrawLine(a.X, a.Y, a.X + nx * tickLen, a.Y + ny * tickLen, tickPaint);
                        }
                    }
                    continue;
                }

                using var path = new SKPath();
                for (int i = 0; i < ent.Points.Count; i++)
                {
                    var sp = P(ent.Points[i].X, ent.Points[i].Y, 0.35);
                    if (i == 0) path.MoveTo(sp); else path.LineTo(sp);
                }
                using var paint = new SKPaint
                {
                    Color = color,
                    StrokeWidth = ent == _selectedEntity ? 3.5f : (ent.LayerName == "ПР_Трасса_оптимум" ? 2.6f : (ent.LayerName == "ПР_Подпорная_стена" ? 3.4f : 1.8f)),
                    Style = SKPaintStyle.Stroke,
                    IsAntialias = true,
                    PathEffect = ent.LayerName == "ПР_Трасса_оптимум" ? SKPathEffect.CreateDash(new float[] { 10f, 6f }, 0) : null
                };
                canvas.DrawPath(path, paint);
            }

            var mainAxis = entities.FirstOrDefault(x => x.LayerName == "ПР_Трасса_оптимум");
            if (mainAxis != null)
            {
                double acc = 0, nextMark = 0;
                for (int i = 0; i < mainAxis.Points.Count; i++)
                {
                    if (i > 0) acc += Hypot2D(mainAxis.Points[i].X - mainAxis.Points[i - 1].X, mainAxis.Points[i].Y - mainAxis.Points[i - 1].Y);
                    if (acc < nextMark) continue;
                    nextMark += 100;
                    var sp = P(mainAxis.Points[i].X, mainAxis.Points[i].Y, 0.5);
                    double zVal = SampleTerrainGridZ(mainAxis.Points[i].X, mainAxis.Points[i].Y);
                    canvas.DrawText($"ПК{Math.Floor(acc / 100):F0}+00 ({zVal:F1}м)", sp.X + 6, sp.Y - 4, SKTextAlign.Left, font, text);
                }
            }

            string modeTxt = _designIs3D ? $"3D-ВИД ВКЛ ({_designYaw3D:F0}°/{_designPitch3D:F0}°) — ПКМ вращать | [Переключить в 2D]" : "2D-ПЛАН — [Включить 3D-вращение]";
            canvas.DrawText(modeTxt, w - 14, 20, SKTextAlign.Right, font, text);
            canvas.DrawText("РАБОЧИЙ ПЛАН ДОРОГИ (перекладка вынесена в отдельное окно)", 12, 20, SKTextAlign.Left, titleFont, text);
            canvas.DrawText("Красн. штрихи — откос выемки | Зел. штрихи — откос насыпи | Голуб. — ливнёвка | Розов. — подпорная стена | Жёлт. — ось и фонари",
                12, h - 12, SKTextAlign.Left, font, dim);
        }
        private void RoadsDesignCanvas_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            float factor = e.Delta > 0 ? 1.2f : 0.83f;
            _designZoom = Math.Clamp(_designZoom * factor, 0.3f, 60f);
            RoadsDesignCanvas.InvalidateVisual();
            e.Handled = true;
        }

        private void RoadsDesignCanvas_MouseDown(object sender, MouseButtonEventArgs e)
        {
            var pos = e.GetPosition(RoadsDesignCanvas);
            if (pos.Y <= 30 && pos.X >= RoadsDesignCanvas.ActualWidth - 360)
            {
                _designIs3D = !_designIs3D;
                RoadsDesignCanvas.InvalidateVisual();
                return;
            }
            _designDragging = true;
            _designDragLast = pos;
            RoadsDesignCanvas.CaptureMouse();
            if (!_designIs3D && _variantMap.Count > 0 && _lastDesignScale > 0)
            {
                double wx = _lastDesignMidE + (pos.X - RoadsDesignCanvas.ActualWidth * 0.5 - _designPanX) / _lastDesignScale;
                double wy = _lastDesignMidN - (pos.Y - RoadsDesignCanvas.ActualHeight * 0.5 - _designPanY) / _lastDesignScale;
                CadPolylineEntity? hitVar = null;
                double bestD = 18.0 / _lastDesignScale;
                foreach (var kv in _variantMap)
                {
                    for (int i = 1; i < kv.Key.Points.Count; i++)
                    {
                        double d = DistancePointToSegment(wx, wy, kv.Key.Points[i - 1].X, kv.Key.Points[i - 1].Y, kv.Key.Points[i].X, kv.Key.Points[i].Y);
                        if (d < bestD) { bestD = d; hitVar = kv.Key; }
                    }
                }
                if (hitVar != null)
                {
                    _selectedEntity = hitVar;
                    var v = _variantMap[hitVar];
                    TxtStatus.Text = $"Выбран Вариант {v.Index} ({v.Title}): выемка {v.CutM3:N0} м³, насыпь {v.FillM3:N0} м³, стоимость {v.TotalCost:N0} ₽.";
                    RoadsDesignCanvas.InvalidateVisual();
                    RoadProfileCanvas?.InvalidateVisual();
                    if (e.ClickCount == 2) ApplyRouteVariant(v, _lastRoadWidth, _lastCorridorWidth);
                }
            }
        }

        private void RoadsDesignCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_designDragging) return;
            var p = e.GetPosition(RoadsDesignCanvas);
            bool rotate = _designIs3D && (e.RightButton == MouseButtonState.Pressed || (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift);
            if (rotate)
            {
                _designYaw3D += (p.X - _designDragLast.X) * 0.55;
                _designPitch3D = Math.Clamp(_designPitch3D + (p.Y - _designDragLast.Y) * 0.45, 5.0, 88.0);
            }
            else
            {
                _designPanX += (float)(p.X - _designDragLast.X);
                _designPanY += (float)(p.Y - _designDragLast.Y);
            }
            _designDragLast = p;
            RoadsDesignCanvas.InvalidateVisual();
        }

        private void RoadsDesignCanvas_MouseUp(object sender, MouseButtonEventArgs e)
        {
            _designDragging = false;
            RoadsDesignCanvas.ReleaseMouseCapture();
        }
        private void RoadProfileCanvas_PaintSurface(object sender, SKPaintSurfaceEventArgs e)
        {
            var canvas = e.Surface.Canvas;
            int w = e.Info.Width, h = e.Info.Height;
            canvas.Clear(new SKColor(16, 20, 27));
            using var titleFont = new SKFont(SKTypeface.Default, 12f);
            using var smallFont = new SKFont(SKTypeface.Default, 10f);
            using var textPaint = new SKPaint { Color = new SKColor(226, 232, 240), IsAntialias = true };
            using var dimPaint = new SKPaint { Color = new SKColor(148, 163, 184), IsAntialias = true };

            if (_lastRouteVariants.Count == 0)
            {
                canvas.DrawText("Постройте трассу — здесь появятся Выемка / Отсыпка грунта по профилю и поперечник", 16, 28, SKTextAlign.Left, titleFont, dimPaint);
                return;
            }

            var variant = (_selectedEntity != null && _variantMap.TryGetValue(_selectedEntity, out var sel)) ? sel : _lastRouteVariants[0];
            var pts = variant.Points;
            if (pts.Count < 2) return;

            float profRight = w * 0.65f;
            float left = 46, top = 28, bottom = h - 26;
            var stations = new double[pts.Count];
            for (int i = 1; i < pts.Count; i++)
                stations[i] = stations[i - 1] + Math.Sqrt(Math.Pow(pts[i].E - pts[i - 1].E, 2) + Math.Pow(pts[i].N - pts[i - 1].N, 2));
            double total = Math.Max(1, stations[^1]);

            var designZ = variant.DesignZ.Count == pts.Count ? variant.DesignZ : pts.Select(p => p.Z).ToList();
            double zMin = Math.Min(pts.Min(p => p.Z), designZ.Min()) - 0.6;
            double zMax = Math.Max(pts.Max(p => p.Z), designZ.Max()) + 0.6;
            float PlotX(double s) => (float)(left + (profRight - left) * s / total);
            float PlotY(double z) => (float)(bottom - (bottom - top) * (z - zMin) / Math.Max(0.5, zMax - zMin));

            // Заливка Выемки (красно-оранжевая) и Отсыпки/насыпи (изумрудная) между землёй и проектной линией
            using var cutFill = new SKPaint { Color = new SKColor(239, 68, 68, 95), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var fillFill = new SKPaint { Color = new SKColor(16, 185, 129, 95), Style = SKPaintStyle.Fill, IsAntialias = true };
            for (int i = 1; i < pts.Count; i++)
            {
                float x0 = PlotX(stations[i - 1]), x1 = PlotX(stations[i]);
                float yg0 = PlotY(pts[i - 1].Z), yg1 = PlotY(pts[i].Z);
                float yd0 = PlotY(designZ[i - 1]), yd1 = PlotY(designZ[i]);
                using var quad = new SKPath();
                quad.MoveTo(x0, yg0); quad.LineTo(x1, yg1); quad.LineTo(x1, yd1); quad.LineTo(x0, yd0); quad.Close();
                bool isEmbankment = (designZ[i - 1] + designZ[i]) >= (pts[i - 1].Z + pts[i].Z);
                canvas.DrawPath(quad, isEmbankment ? fillFill : cutFill);
            }

            using var groundPath = new SKPath();
            using var designPath = new SKPath();
            for (int i = 0; i < pts.Count; i++)
            {
                float x = PlotX(stations[i]);
                if (i == 0) { groundPath.MoveTo(x, PlotY(pts[i].Z)); designPath.MoveTo(x, PlotY(designZ[i])); }
                else { groundPath.LineTo(x, PlotY(pts[i].Z)); designPath.LineTo(x, PlotY(designZ[i])); }
            }
            using var groundPaint = new SKPaint { Color = new SKColor(74, 222, 128), StrokeWidth = 2.0f, Style = SKPaintStyle.Stroke, IsAntialias = true };
            using var designPaint = new SKPaint { Color = new SKColor(248, 113, 113), StrokeWidth = 2.5f, Style = SKPaintStyle.Stroke, IsAntialias = true };
            canvas.DrawPath(groundPath, groundPaint);
            canvas.DrawPath(designPath, designPaint);

            // Рабочие отметки выемки (-) и отсыпки (+) на пикетах
            int stepMark = Math.Max(1, pts.Count / 6);
            for (int i = 0; i < pts.Count; i += stepMark)
            {
                double dh = designZ[i] - pts[i].Z;
                float x = PlotX(stations[i]);
                string tag = dh >= 0 ? $"+{dh:F2}" : $"{dh:F2}";
                canvas.DrawText(tag, x - 10, PlotY(designZ[i]) - 6, SKTextAlign.Left, smallFont, textPaint);
                canvas.DrawText($"ПК{Math.Floor(stations[i] / 100):F0}+{stations[i] % 100:F0}", x - 14, h - 8, SKTextAlign.Left, smallFont, dimPaint);
            }
            canvas.DrawText($"Земляные работы: ВЫЕМКА {variant.CutM3:N0} м³ (красн.) | ОТСЫПКА (насыпь) {variant.FillM3:N0} м³ (зел.)", left, 16, SKTextAlign.Left, titleFont, textPaint);

            // Поперечник справа
            float csLeft = profRight + 24, csCenter = (csLeft + w - 12) * 0.5f, csY = h * 0.55f;
            float halfRoadPx = Math.Clamp((w - csLeft) * 0.24f, 36f, 80f);
            float shPx = halfRoadPx * (2.0f / Math.Max(3.5f, (float)_lastRoadWidth));
            using var subbase = new SKPaint { Color = new SKColor(180, 140, 90), Style = SKPaintStyle.Fill };
            using var asphalt = new SKPaint { Color = new SKColor(71, 85, 105), Style = SKPaintStyle.Fill };
            using var slopeLine = new SKPaint { Color = new SKColor(74, 222, 128), StrokeWidth = 1.8f, Style = SKPaintStyle.Stroke };
            canvas.DrawRect(csCenter - halfRoadPx - shPx, csY - 5, 2 * (halfRoadPx + shPx), 10, subbase);
            canvas.DrawRect(csCenter - halfRoadPx, csY - 7, 2 * halfRoadPx, 8, asphalt);
            canvas.DrawLine(csCenter - halfRoadPx - shPx, csY - 5, csCenter - halfRoadPx - shPx - 24, csY + 16, slopeLine);
            canvas.DrawLine(csCenter + halfRoadPx + shPx, csY - 5, csCenter + halfRoadPx + shPx + 24, csY + 16, slopeLine);
            canvas.DrawText("Типовой поперечник", csLeft, 16, SKTextAlign.Left, titleFont, textPaint);
            canvas.DrawText($"Проезжая: {_lastRoadWidth:F1} м | Обочины: 2×2.0 м", csLeft, h - 14, SKTextAlign.Left, smallFont, textPaint);
        }
        private void ApplyRouteVariant(RouteVariant best, double roadWidth, double corridorWidth)
        {
            PushUndo("Мастер трассы");
            // Заменяем предыдущую дорогу и убираем варианты в рамках одного шага отмены
            _project.CadEntities.RemoveAll(en =>
                en.LayerName.StartsWith("ПР_Вариант", StringComparison.Ordinal) ||
                en.LayerName is "ПР_Трасса_оптимум" or "ПР_Кромка" or "ПР_Обочина" or "ПР_ПолосаОтвода" or
                               "ПР_Лоток" or "ПР_Ливневка" or "ПР_Дождеприемник" or "ПР_Подпорная_стена" or
                               "ПР_Освещение" or "ПР_Кабель" or "ПР_Выпуск");
            _variantMap.Clear();
            var ent = new CadPolylineEntity
            {
                LayerName = "ПР_Трасса_оптимум",
                NetworkType = "Автомобильная дорога",
                WorkStatus = EngineeringWorkStatus.Projected,
                IsUserEdited = true,
                CorridorWidthM = corridorWidth > 0 ? roadWidth : 0
            };
            foreach (var p in best.Points) ent.Points.Add((p.E, p.N));
            _project.CadEntities.Add(ent);

            // Дорожное полотно: кромки, обочины, бровки и граница полосы отвода
            var axisPts = best.Points.Select(p => (p.E, p.N)).ToList();
            var body = RoadBodyEngine.Build(axisPts, roadWidth, 2.0, corridorWidth > 0 ? 0.0 : 3.0);
            foreach (var el in body.Where(b => b.Layer != "ПР_Ось"))
            {
                var be = new CadPolylineEntity
                {
                    LayerName = el.Layer,
                    NetworkType = "Автомобильная дорога",
                    WorkStatus = EngineeringWorkStatus.Projected,
                    IsUserEdited = true
                };
                foreach (var pt in el.Points) be.Points.Add(pt);
                if (be.Points.Count >= 2) _project.CadEntities.Add(be);
            }

            TxtRoadBridgeSummary.Text += "\n\n" + RoadBodyEngine.BuildReport(body, roadWidth, 2.0, best.LengthM);
            TxtRoadBridgeSummary.Text += $"\n\nТип улицы: {_designCategory}, расчётная скорость {_designSpeedKmh:F0} км/ч; " +
                                         $"проезжая часть {roadWidth:F1} м, радиус ≥ {_designMinRadiusM:F0} м, уклон ≤ {_designMaxGradePermille:F0}‰.";

            // Сквозной комплекс: ливнёвка, подпорные стены, освещение, смета
            var pipeline = RoadCorridorPipelineEngine.Design(axisPts, roadWidth, 2.0,
                (x, y) => SampleTerrainGridZ(x, y));
            int pipelineAdded = 0;
            foreach (var pe in pipeline.Elements)
            {
                if (pe.Points.Count < 2) continue;
                var peEnt = new CadPolylineEntity
                {
                    LayerName = pe.Layer,
                    NetworkType = "Автомобильная дорога",
                    WorkStatus = EngineeringWorkStatus.Projected,
                    IsUserEdited = true,
                    CorridorWidthM = corridorWidth > 0 ? roadWidth : 0
                };
                foreach (var pt in pe.Points) { peEnt.Points.Add(pt); peEnt.PointZ.Add(SampleTerrainGridZ(pt.E, pt.N)); }
                if (pe.Closed && pe.Points.Count >= 3)
                {
                    peEnt.Points.Add(pe.Points[0]);
                    peEnt.PointZ.Add(peEnt.PointZ[0]);
                }
                _project.CadEntities.Add(peEnt);
                pipelineAdded++;
            }
            TxtRoadBridgeSummary.Text += "\n\n" + pipeline.Report;
            DesignLog($"Комплекс: ливнёвка {pipeline.StormLengthM:N0} м, дождеприёмников {pipeline.Inlets}, " +
                      $"стены {pipeline.WallLengthM:N0} м / {pipeline.WallVolumeM3:N1} м³, опор {pipeline.Poles}, " +
                      $"освещённость {pipeline.IlluminanceLux:F1} лк, элементов {pipelineAdded}, смета {pipeline.TotalCostRub:N0} ₽.");

            // Вынос существующих сетей из зоны работ — с учётом типа сети
            var relocNetworks = _project.CadEntities
                .Where(en => en.IsEngineeringNetwork && en.Points.Count >= 2 &&
                             !en.LayerName.StartsWith(NetworkVariantLayerPrefix, StringComparison.Ordinal))
                .Select(en => (Name: string.IsNullOrWhiteSpace(en.NetworkType) ? en.LayerName : en.NetworkType,
                               Type: en.NetworkType ?? "Канализация",
                               Points: en.Points.Select(pt => (pt.X, pt.Y)).ToList()))
                .ToList();

            var relocPlan = NetworkRelocationEngine.Analyze(axisPts, roadWidth / 2.0 + 8.0, relocNetworks);
            AddRelocationGeometry(relocPlan, axisPts, roadWidth);
            AddSlopeGeometry(axisPts, roadWidth);
            TxtRoadBridgeSummary.Text += "\n\n" + relocPlan.BuildReport("Дорога");
            _project.RebuildLayerStatesFromEntities();

            // Новая ось — пересчитываем пикетаж ПК+ для панорам и треков наземной съёмки
            GroundMediaEngine.RefreshMsk25AndStationing(_project);
            FilterLayersList();
            _designZoom = 1f; _designPanX = 0f; _designPanY = 0f;
            CadCanvas.InvalidateVisual();
            RoadProfileCanvas?.InvalidateVisual();
            RoadsDesignCanvas?.InvalidateVisual();
            TxtStatus.Text = $"Трасса применена: {best.LengthM:N0} м, {best.TotalCost:N0} ₽.";
            DesignLog($"Мастер трассы: применён вариант {best.Index}, {best.LengthM:N0} м, элементов полотна {body.Count}, всего объектов {_project.CadEntities.Count}.");
            SetNextStep("профиль и ведомость — в этой же вкладке под кнопками; документы — меню «📄 Документы и сметы»; мост — меню «🌉 Мосты».");
            ShowPlanAfterDesign();
        }

        // ================= Р1. РЕЛЬЕФ И ЦММ =================

        private TerrainBuildResult? _terrainResult;
        private bool _terrainBusy;
        /// <summary>Что именно взято за исходные данные последнего мастера (ось/контур, длина, ширина).</summary>
        private string _lastDesignNote = string.Empty;
        private SKBitmap? _appearanceBgBitmap;
        private string _appearanceBgCachePath = string.Empty;

        /// <summary>Параметры ЦММ: шаг сетки, интервалы горизонталей, предел точек.</summary>
        private bool ShowTerrainSettingsDialog(out TerrainSettings settings)
        {
            settings = new TerrainSettings();
            var cfg = settings;
            var dlg = new Window
            {
                Title = "ЦММ: параметры построения",
                Width = 480,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(17, 24, 39)),
                Foreground = System.Windows.Media.Brushes.White
            };

            var panel = new StackPanel { Margin = new Thickness(16) };
            var note = new TextBlock
            {
                Text = "Точки с отметкой Z → фильтр выбросов (медиана/MAD, 3σ) → TIN Делоне → горизонтали и сетка отметок.\n" +
                       "Подземные сети и кровли в поверхность не включаются.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Media.Brushes.LightSkyBlue,
                Margin = new Thickness(0, 0, 0, 10)
            };
            panel.Children.Add(note);

            TextBlock Label(string text) => new()
            {
                Text = text,
                Margin = new Thickness(0, 8, 0, 2),
                FontWeight = FontWeights.Bold
            };

            panel.Children.Add(Label("Шаг регулярной сетки (DEM), м"));
            var stepBox = new ComboBox { Width = 160, HorizontalAlignment = HorizontalAlignment.Left };
            foreach (var v in new[] { "1", "2", "3", "5" }) stepBox.Items.Add(v);
            stepBox.SelectedIndex = 1;
            panel.Children.Add(stepBox);

            panel.Children.Add(Label("Интервалы горизонталей, м"));
            var cbHalf = new CheckBox { Content = "0,5 м", Margin = new Thickness(0, 2, 0, 0) };
            var cbOne = new CheckBox { Content = "1,0 м", IsChecked = true, Margin = new Thickness(0, 2, 0, 0) };
            var cbFive = new CheckBox { Content = "5,0 м", IsChecked = true, Margin = new Thickness(0, 2, 0, 0) };
            panel.Children.Add(cbHalf);
            panel.Children.Add(cbOne);
            panel.Children.Add(cbFive);

            panel.Children.Add(Label("Предел точек в триангуляции"));
            var txtMax = new TextBox { Text = "60000", Width = 160, HorizontalAlignment = HorizontalAlignment.Left };
            panel.Children.Add(txtMax);

            var cbSlopes = new CheckBox
            {
                Content = "Строить сетку уклонов и направление стока",
                IsChecked = true,
                Margin = new Thickness(0, 10, 0, 0)
            };
            panel.Children.Add(cbSlopes);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
            var btnOk = new Button
            {
                Content = "Построить",
                Padding = new Thickness(14, 6, 14, 6),
                Margin = new Thickness(0, 0, 8, 0),
                Background = System.Windows.Media.Brushes.RoyalBlue,
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.Bold
            };
            var btnCancel = new Button
            {
                Content = "Отмена",
                Padding = new Thickness(14, 6, 14, 6),
                Background = System.Windows.Media.Brushes.DimGray,
                Foreground = System.Windows.Media.Brushes.White
            };
            buttons.Children.Add(btnOk);
            buttons.Children.Add(btnCancel);
            panel.Children.Add(buttons);
            dlg.Content = panel;

            btnOk.Click += (_, _) =>
            {
                cfg.GridStepM = double.TryParse((string)stepBox.SelectedItem, NumberStyles.Any, CultureInfo.InvariantCulture, out double st) ? st : 2.0;
                var intervals = new List<double>();
                if (cbHalf.IsChecked == true) intervals.Add(0.5);
                if (cbOne.IsChecked == true) intervals.Add(1.0);
                if (cbFive.IsChecked == true) intervals.Add(5.0);
                if (intervals.Count == 0) intervals.Add(1.0);
                cfg.ContourIntervalsM = intervals.ToArray();
                if (int.TryParse(txtMax.Text, NumberStyles.Any, CultureInfo.InvariantCulture, out int mx))
                    cfg.MaxTinPoints = Math.Clamp(mx, 3000, 200000);
                cfg.BuildSlopeModel = cbSlopes.IsChecked == true;
                dlg.DialogResult = true;
            };
            btnCancel.Click += (_, _) => dlg.DialogResult = false;

            return dlg.ShowDialog() == true;
        }

        private async void BtnBuildTerrain_Click(object sender, RoutedEventArgs e)
        {
            if (_terrainBusy) { TxtStatus.Text = "ЦММ уже строится — дождитесь завершения."; return; }
            if (_project.CadEntities.Count == 0)
            {
                MessageBox.Show("Чертёж пуст. Загрузите DXF/DWG с высотными POINT XYZ. Многовершинные автоматические полилинии в TIN не используются.", "ЦММ");
                return;
            }
            if (!ShowTerrainSettingsDialog(out var settings)) return;

            var cfg = settings;
            _terrainBusy = true;
            var snapshot = _project.CadEntities.ToList();
            var labelsSnapshot = _project.TextLabels.ToList();
            IProgress<string> progress = new Progress<string>(msg => TxtStatus.Text = "ЦММ: " + msg);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                TxtStatus.Text = "ЦММ: сбор точек...";
                var result = await Task.Run(() =>
                {
                    var r = TerrainEngine.Build(snapshot, cfg, progress, labelsSnapshot);
                    if (r.Surface != null)
                    {
                        progress.Report("Построение горизонталей...");
                        r.Contours.AddRange(r.Surface.BuildContours(cfg.ContourIntervalsM));
                    }
                    return r;
                });
                sw.Stop();
                _terrainResult = result;
                TxtTerrainSummary.Text = result.ReportText();
                SetNextStep("проверьте горизонтали и уклоны; затем вернитесь к коридору/трассе или выгрузите DXF и Excel.");
                if (MainTabs != null) MainTabs.SelectedItem = TabTerrain;

                string summary =
                    $"ЦММ построена за {sw.Elapsed.TotalSeconds:F1} с.\n" +
                    $"Точек в TIN: {result.Surface?.Points.Count ?? 0:N0}, треугольников: {result.Surface?.TriangleCount ?? 0:N0}\n" +
                    $"Горизонталей: {result.Contours.Count:N0}\n" +
                    $"Выбросов отбраковано: {result.RejectedOutliers:N0}\n\n" +
                    "Добавить горизонтали на план (слои ЦММ_*)?";
                if (result.Surface != null && MessageBox.Show(summary, "ЦММ: что построено", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                    AddTerrainContoursToPlan(result);

                if (result.Surface == null)
                    MessageBox.Show(result.ReportText(), "ЦММ: поверхность не построена");
            }
            catch (Exception ex)
            {
                MessageBox.Show("Ошибка построения ЦММ: " + ex.Message + "\n" + ex.GetType().Name, "ЦММ");
            }
            finally
            {
                _terrainBusy = false;
            }
        }

        /// <summary>Положить горизонтали на план и показать диагностику: сколько создано, габарит, зум.</summary>
        private void AddTerrainContoursToPlan(TerrainBuildResult result)
        {
            if (result.Contours.Count == 0) return;
            PushUndo("ЦММ: горизонтали");

            const int MaxPlanContours = 6000;
            var forPlan = result.Contours
                .OrderByDescending(c => Math.Abs(c.Level % 5.0) < 1e-6)
                .ThenBy(c => c.Level)
                .Take(MaxPlanContours)
                .ToList();
            int created = 0, points = 0;
            foreach (var c in forPlan)
            {
                if (c.Points.Count < 2) continue;
                var ent = new CadPolylineEntity
                {
                    LayerName = $"ЦММ_Горизонталь_{c.Level:0.0}".Replace(',', '_'),
                    NetworkType = "Рельеф и ЦММ",
                    WorkStatus = EngineeringWorkStatus.Projected,
                    IsUserEdited = true
                };
                foreach (var p in c.Points)
                {
                    ent.Points.Add(p);
                    ent.PointZ.Add(c.Level);
                    points++;
                }
                if (c.IsClosed && c.Points.Count > 2)
                {
                    ent.Points.Add(c.Points[0]);
                    ent.PointZ.Add(c.Level);
                }
                _project.CadEntities.Add(ent);
                created++;
            }

            _project.RebuildLayerStatesFromEntities();
            FilterLayersList();
            if (MainTabs != null) MainTabs.SelectedIndex = 0;
            FitPlanToScreen();
            CadCanvas.InvalidateVisual();

            int prCount = _project.CadEntities.Count(en => en.LayerName != null && en.LayerName.StartsWith("ПР_"));
            string info =
                $"Создано горизонталей: {created:N0} (точек {points:N0})" +
                (result.Contours.Count > MaxPlanContours ? $"\nОграничение показа: {result.Contours.Count - MaxPlanContours:N0} линий не выведены (используйте выгрузку в DXF)." : "") +
                $"\nСлоёв ЦММ: {_project.LayerStates.Count(l => l.LayerName.StartsWith("ЦММ_"))}" +
                $"\nВсего объектов: {_project.CadEntities.Count:N0}, из них ПР_*: {prCount:N0}" +
                $"\nГабарит ЦММ: X {result.Surface?.MinX:F1}…{result.Surface?.MaxX:F1}, Y {result.Surface?.MinY:F1}…{result.Surface?.MaxY:F1}" +
                $"\nЗум {_zoom:F4}, панорама {_panX:F0}/{_panY:F0}.";
            TxtStatus.Text = $"ЦММ: создано {created:N0} горизонталей.";
            MessageBox.Show(info, "ЦММ: диагностика после построения");
                    CameralVisionEngine.ClipReliefLinesByBuildingsAndRoads(_project);

}

        private void BtnTerrainExportDxf_Click(object sender, RoutedEventArgs e)
        {
            if (_terrainResult?.Surface == null) { MessageBox.Show("Сначала постройте ЦММ.", "ЦММ"); return; }
            if (_terrainResult.Contours.Count == 0) { MessageBox.Show("Горизонтали не построены.", "ЦММ"); return; }
            var dlg = new SaveFileDialog
            {
                Title = "Сохранить горизонтали в DXF",
                Filter = "DXF (*.dxf)|*.dxf",
                FileName = "ЦММ_горизонтали.dxf"
            };
            if (dlg.ShowDialog() != true) return;
            TerrainEngine.ExportContoursToDxf(dlg.FileName, _terrainResult.Contours);
            TxtStatus.Text = $"Горизонтали выгружены: {dlg.FileName} ({_terrainResult.Contours.Count:N0} линий).";
        }

        private void BtnTerrainExportGrid_Click(object sender, RoutedEventArgs e)
        {
            if (_terrainResult?.Surface == null) { MessageBox.Show("Сначала постройте ЦММ.", "ЦММ"); return; }
            var dlg = new SaveFileDialog
            {
                Title = "Сетка отметок в Excel",
                Filter = "Excel (*.xlsx)|*.xlsx",
                FileName = "ЦММ_сетка_отметок.xlsx"
            };
            if (dlg.ShowDialog() != true) return;
            TerrainEngine.ExportGridToExcel(dlg.FileName, _terrainResult.Surface, _terrainResult.Settings.GridStepM);
            TxtStatus.Text = $"Сетка отметок выгружена: {dlg.FileName}.";
        }

        private void BtnTerrainExportSlopes_Click(object sender, RoutedEventArgs e)
        {
            if (_terrainResult?.Surface == null) { MessageBox.Show("Сначала постройте ЦММ.", "ЦММ"); return; }
            var dlg = new SaveFileDialog
            {
                Title = "Карта уклонов и стока в Excel",
                Filter = "Excel (*.xlsx)|*.xlsx",
                FileName = "ЦММ_уклоны_сток.xlsx"
            };
            if (dlg.ShowDialog() != true) return;
            TerrainEngine.ExportSlopeMapToExcel(dlg.FileName, _terrainResult.Surface, _terrainResult.Settings.GridStepM);
            TxtStatus.Text = $"Карта уклонов выгружена: {dlg.FileName}.";
        }

        private void BtnTerrainExportRegister_Click(object sender, RoutedEventArgs e)
        {
            if (_terrainResult?.Surface == null) { MessageBox.Show("Сначала постройте ЦММ.", "ЦММ"); return; }
            var dlg = new SaveFileDialog
            {
                Title = "Ведомость горизонталей в Excel",
                Filter = "Excel (*.xlsx)|*.xlsx",
                FileName = "ЦММ_ведомость_горизонталей.xlsx"
            };
            if (dlg.ShowDialog() != true) return;
            TerrainEngine.ExportContourRegister(dlg.FileName, _terrainResult.Contours);
            TxtStatus.Text = $"Ведомость горизонталей выгружена: {dlg.FileName}.";
        }

        /// <summary>Диагностика импорта: есть ли вообще отметки Z и по каким слоям.</summary>
        private void BtnTerrainDiagnostics_Click(object sender, RoutedEventArgs e)
        {
            if (_terrainResult != null)
            {
                TxtTerrainSummary.Text = _terrainResult.ReportText();
                string usedExamples = _terrainResult.ElevationLabels.Count > 0
                    ? string.Join(", ", _terrainResult.ElevationLabels.Take(6).Select(t => $"«{t.Text}»"))
                    : "нет";
                MessageBox.Show(
                    $"Объектов в чертеже: {_project.CadEntities.Count:N0}\n" +
                    $"Из них с ненулевой Z: {_project.CadEntities.Count(en => en.PointZ.Any(z => Math.Abs(z) > 1e-6)):N0}\n" +
                    $"Одиночных точек (POINT): {_project.CadEntities.Count(en => en.Points.Count == 1):N0}\n" +
                    $"Надписей прочитано: {_terrainResult.LabelsRead:N0}, распознано отметок: {_terrainResult.ElevationLabelsUsed:N0}\n" +
                    $"Примеры отметок: {usedExamples}\n\n" +
                    "Если объектов с Z и отметок нет — DXF не содержит высотных данных либо импорт выполнен старой версией.",
                    "ЦММ: диагностика импорта");
                return;
            }

            var byLayer = _project.CadEntities
                .Where(en => en.PointZ.Any(z => Math.Abs(z) > 1e-6))
                .GroupBy(en => en.LayerName)
                .Select(g => (Layer: g.Key, Count: g.Count(), MinZ: g.Min(e => e.PointZ.Where(z => Math.Abs(z) > 1e-6).Min()),
                              MaxZ: g.Max(e => e.PointZ.Max())))
                .OrderByDescending(x => x.Count)
                .Take(20)
                .ToList();

            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"Объектов в чертеже: {_project.CadEntities.Count:N0}");
            sb.AppendLine($"С ненулевой Z: {_project.CadEntities.Count(en => en.PointZ.Any(z => Math.Abs(z) > 1e-6)):N0}");
            sb.AppendLine($"Одиночных точек: {_project.CadEntities.Count(en => en.Points.Count == 1):N0}");
            sb.AppendLine($"Надписей (TEXT/MTEXT/ATTRIB): {_project.TextLabels.Count:N0}");
            sb.AppendLine();
            if (byLayer.Count == 0)
                sb.AppendLine("Слоёв с отметками нет: проверьте, что загружен DXF с Z (POINT / LWPOLYLINE elevation / 3D-полилинии).");
            else
            {
                sb.AppendLine("Слои с отметками (топ-20):");
                foreach (var l in byLayer)
                    sb.AppendLine($"  {l.Layer,-40} объектов {l.Count,6:N0}, Z {l.MinZ:F1}…{l.MaxZ:F1}");
            }

            if (_project.TextLabels.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Надписи по слоям (топ-10):");
                foreach (var g in _project.TextLabels.GroupBy(t => t.LayerName)
                             .OrderByDescending(g => g.Count()).Take(10))
                {
                    var sample = g.First().Text;
                    if (sample.Length > 24) sample = sample[..23] + "…";
                    sb.AppendLine($"  {g.Key,-40} надписей {g.Count(),6:N0}, пример «{sample}»");
                }
            }
            sb.AppendLine();
            sb.AppendLine("ЦММ ещё не строилась. Нажмите «Построить ЦММ».");
            TxtTerrainSummary.Text = sb.ToString();
            MessageBox.Show(sb.ToString(), "ЦММ: диагностика импорта");
        }


        /// <summary>Мастер моста: по створу раскладывает типовые пролёты и опоры, считает стоимость.</summary>
        private void BtnBridgeMaster_Click(object sender, RoutedEventArgs e)
        {
            var line = _selectedEntity;

            // Допускаем контур коридора вместо оси створа: ось строится по границе
            if (line != null && line.Points.Count >= 4 && CorridorEngine.LooksLikeBoundary(line.Points, out _))
            {
                if (!CorridorEngine.TryBuildAxis(line.Points, out var corridorFit, out string corridorError))
                {
                    MessageBox.Show("Не удалось построить створ по контуру коридора.\n" + corridorError, "Мастер моста");
                    return;
                }
                var corridorAxis = new CadPolylineEntity
                {
                    LayerName = "ПР_Ось_Коридор",
                    NetworkType = "Автомобильная дорога",
                    WorkStatus = EngineeringWorkStatus.Projected,
                    IsEngineeringNetwork = true,
                    IsUserEdited = true,
                    CorridorWidthM = corridorFit.WidthM
                };
                foreach (var p in corridorFit.Axis)
                {
                    corridorAxis.Points.Add(p);
                    corridorAxis.PointZ.Add(SampleTerrainGridZ(p.X, p.Y));
                }
                line = corridorAxis;
                _designRoadWidthM = Math.Clamp(corridorFit.WidthM, 3.0, 60.0);
                TxtStatus.Text = $"Мост: створ из коридора {corridorFit.LengthM:N0} м, ширина {corridorFit.WidthM:F1} м.";
                _lastDesignNote = $"Источник: контур, створ {corridorFit.LengthM:N0} м, ширина {corridorFit.WidthM:F1} м, метод «{corridorFit.Method}».";
            }

            if (line == null || line.Points.Count < 2)
            {
                MessageBox.Show("Выберите на плане линию створа моста (пересекающую водоток) или замкнутый контур коридора.", "Мастер моста");
                return;
            }

            if (!line.LayerName.StartsWith("ПР_Ось_Коридор", StringComparison.Ordinal))
            {
                double bridgeLen = 0;
                for (int i = 1; i < line.Points.Count; i++)
                    bridgeLen += Math.Sqrt(Math.Pow(line.Points[i].X - line.Points[i - 1].X, 2) +
                                           Math.Pow(line.Points[i].Y - line.Points[i - 1].Y, 2));
                _lastDesignNote = $"Источник: створ {bridgeLen:N0} м.";
            }

            var spec = ObjectWizardEngine.LastSpec ?? new ObjectSpec();
            if (!ShowDesignClarifications(spec)) return;

            var start = (line.Points[0].X, line.Points[0].Y);
            var finish = (line.Points[^1].X, line.Points[^1].Y);

            var (schemes, valleyWidth, lowStation, lowZ) = BridgeEngine.Design(
                start, finish, (x, y) => SampleTerrainGridZ(x, y), _designRoadWidthM + 3.0);
            _lastBridgeSchemes = schemes;
            _lastValleyWidth = valleyWidth; _lastLowStation = lowStation; _lastLowZ = lowZ;
            _lastBridgeDeckWidth = _designRoadWidthM + 3.0;

            if (schemes.Count == 0)
            {
                MessageBox.Show("Створ слишком короткий — руcло не определилось.", "Мастер моста");
                return;
            }

            string report = BridgeEngine.BuildReport(schemes, valleyWidth, lowStation, lowZ, _designRoadWidthM + 3.0);
            TxtRoadBridgeSummary.Text = report;

            // Вынос сетей из пятна моста
            var bridgeNetworks = _project.CadEntities
                .Where(en => en.IsEngineeringNetwork && en.Points.Count >= 2 &&
                             !en.LayerName.StartsWith(NetworkVariantLayerPrefix, StringComparison.Ordinal))
                .Select(en => (Name: string.IsNullOrWhiteSpace(en.NetworkType) ? en.LayerName : en.NetworkType,
                               Type: en.NetworkType ?? "Канализация",
                               Points: en.Points.Select(pt => (pt.X, pt.Y)).ToList()))
                .ToList();

            var bridgeZone = new List<(double E, double N)> { start, finish };
            var bridgeRelocation = NetworkRelocationEngine.Analyze(bridgeZone, (_designRoadWidthM + 3.0) / 2.0 + 6.0, bridgeNetworks);
            TxtRoadBridgeSummary.Text += "\n\n" + bridgeRelocation.BuildReport("Мост");
            var answer = MessageBox.Show(report + "\n\nПоставить опоры рекомендованной схемы на план?",
                "Мастер моста", MessageBoxButton.YesNo);
            if (answer != MessageBoxResult.Yes) return;

            var best = schemes[0];
            PushUndo("Мастер моста");
            // Мостовое полотно
            var deck = RoadBodyEngine.BuildBridgeDeck(start, finish, _designRoadWidthM + 3.0);
            if (deck.Points.Count >= 3)
            {
                var deckEnt = new CadPolylineEntity
                {
                    LayerName = "ПР_Мост",
                    NetworkType = "Здания и сооружения",
                    WorkStatus = EngineeringWorkStatus.Projected,
                    IsUserEdited = true
                };
                foreach (var pt in deck.Points) deckEnt.Points.Add(pt);
                _project.CadEntities.Add(deckEnt);
            }

            // Контуры опор в плане
            foreach (var pier in RoadBodyEngine.BuildPierFootprints(best.Piers))
            {
                var pe = new CadPolylineEntity
                {
                    LayerName = pier.Layer,
                    NetworkType = "Здания и сооружения",
                    WorkStatus = EngineeringWorkStatus.Projected,
                    IsUserEdited = true
                };
                foreach (var pt in pier.Points) pe.Points.Add(pt);
                _project.CadEntities.Add(pe);
            }

            _project.RebuildLayerStatesFromEntities();
            FilterLayersList();
            CadCanvas.InvalidateVisual();
            TxtStatus.Text = $"Мост: русло {valleyWidth:F0} м, схема {best.Title}, опор {best.PiersCount}, стоимость {best.EstimatedCost:N0} ₽.";
            SetNextStep("выполните «🌉 Мосты → Расчёт моста СП 35» и выгрузите документы по мосту.");
            ShowPlanAfterDesign();
        }

        // Последние расчёты — для выгрузки ведомостей в Excel
        private List<RouteVariant> _lastRouteVariants = new();
        private float _designZoom = 1f;
        private float _designPanX = 0f;
        private float _designPanY = 0f;
        private bool _designDragging;
        private Point _designDragLast;
        private double _lastRoadWidth = 7.0;
        private double _lastCorridorWidth = 0.0;
        private readonly Dictionary<CadPolylineEntity, RouteVariant> _variantMap = new();
        private List<BridgeScheme> _lastBridgeSchemes = new();
        private double _lastValleyWidth, _lastLowStation, _lastLowZ, _lastBridgeDeckWidth = 12;
        private FoundationResult? _lastFoundation;
        private List<SoilLayer> _lastFoundationLayers = new();
        private double _lastFoundationLoad = 3500, _lastFoundationB = 2, _lastFoundationL = 6, _lastFoundationD = 2.5;
        private double _lastPileD = 0.6, _lastPileL = 12;

        /// <summary>Выгрузка всех имеющихся расчётов в Excel: варианты трассы, мост, ИГЭ, основание.</summary>
        private void BtnExportCalcReports_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFolderDialog { Title = "Куда сохранить ведомости" };
            if (dlg.ShowDialog() != true) return;

            string folder = dlg.FolderName;
            var written = new List<string>();
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmm");

            try
            {
                if (_lastRouteVariants.Count > 0)
                {
                    string p = Path.Combine(folder, $"Ведомость_варианты_трассы_{stamp}.xlsx");
                    CalcReportExportEngine.ExportRouteVariants(p, _lastRouteVariants, _designRoadWidthM, _designMinRadiusM, _designMaxGradePermille);
                    written.Add("варианты трассы");
                }

                if (_lastBridgeSchemes.Count > 0)
                {
                    string p = Path.Combine(folder, $"Ведомость_мост_{stamp}.xlsx");
                    CalcReportExportEngine.ExportBridgeSchemes(p, _lastBridgeSchemes, _lastValleyWidth, _lastLowStation, _lastLowZ);
                    written.Add("схемы моста");
                }

                if (GeologyEngine.LastParsed.Count > 0)
                {
                    string p = Path.Combine(folder, $"Ведомость_ИГЭ_{stamp}.xlsx");
                    CalcReportExportEngine.ExportGeology(p, GeologyEngine.LastParsed);
                    written.Add("характеристики ИГЭ");
                }

                if (_lastFoundation != null && _lastFoundationLayers.Count > 0)
                {
                    string p = Path.Combine(folder, $"Расчёт_основания_{stamp}.xlsx");
                    CalcReportExportEngine.ExportFoundation(p, _lastFoundationLayers,
                        _lastFoundationLoad, _lastFoundationB, _lastFoundationL, _lastFoundationD,
                        _lastPileD, _lastPileL, _lastFoundation);
                    written.Add("основание и свая");
                }

                if (written.Count == 0)
                {
                    MessageBox.Show("Пока нечего выгружать: сначала выполните расчёт трассы, моста, основания или загрузите ИГЭ.",
                        "Ведомости Excel");
                    return;
                }

                TxtStatus.Text = $"Выгружено в Excel: {string.Join(", ", written)}.";
                MessageBox.Show($"Сохранено в папку:\n{folder}\n\nЛисты: {string.Join(", ", written)}.", "Ведомости Excel");
            }
            catch (Exception ex)
            {
                MessageBox.Show("Ошибка выгрузки: " + ex.Message, "Ведомости Excel");
            }
        }

        /// <summary>
        /// Проектные документы: продольный профиль, схема моста, перекладка сетей,
        /// режим светофора и план работ — DXF для чертежей, Excel для ведомостей.
        /// </summary>
        private void BtnDesignDocs_Click(object sender, RoutedEventArgs e)
        {
            var line = _lastRouteVariants.FirstOrDefault()?.Points;
            if (line == null || line.Count < 2)
            {
                var sel = _selectedEntity;
                if (sel != null && sel.Points.Count >= 2)
                    line = sel.Points.Select(p => (p.X, p.Y, SampleTerrainGridZ(p.X, p.Y))).ToList();
            }

            if (line == null || line.Count < 2)
            {
                MessageBox.Show("Сначала постройте трассу мастером (🛤) или выберите линию на плане.", "Проектные документы");
                return;
            }

            var folderDlg = new OpenFolderDialog { Title = "Куда сохранить проектные документы" };
            if (folderDlg.ShowDialog() != true) return;
            string folder = folderDlg.FolderName;

            string objectName = string.IsNullOrWhiteSpace(_project.ProjectName) ? "Объект" : _project.ProjectName;
            var written = new List<string>();

            try
            {
                // 1. Продольный профиль
                var profile = DesignDocsEngine.BuildProfile(line);
                if (profile.Count > 1)
                {
                    string dxf = Path.Combine(folder, "Профиль_продольный.dxf");
                    DesignDocsEngine.ExportProfileDxf(dxf, profile);
                    written.Add("Профиль (DXF)");

                    string xlsx = Path.Combine(folder, "Профиль_ведомость.xlsx");
                    DesignDocsEngine.ExportProfileExcel(xlsx, profile, objectName);
                    written.Add("Профиль (Excel)");
                }

                // 2. Схема моста
                if (_lastBridgeSchemes.Count > 0)
                {
                    string dxf = Path.Combine(folder, "Схема_моста.dxf");
                    DesignDocsEngine.ExportBridgeDxf(dxf, _lastBridgeSchemes[0], _lastBridgeDeckWidth);
                    written.Add("Схема моста (DXF)");
                }

                // 3. Перекладка сетей
                var networks = _project.CadEntities
                    .Where(en => en.IsEngineeringNetwork && en.Points.Count >= 2)
                    .Select(en => (Name: string.IsNullOrWhiteSpace(en.NetworkType) ? en.LayerName : en.NetworkType,
                                   Points: en.Points.Select(p => (p.X, p.Y)).ToList()))
                    .ToList();

                if (networks.Count > 0)
                {
                    var center = line.Select(p => (p.E, p.N)).ToList();
                    var relocations = DesignDocsEngine.BuildRelocations(center, _designRoadWidthM / 2.0 + 5.0, networks);
                    if (relocations.Count > 0)
                    {
                        string dxf = Path.Combine(folder, "Перекладка_сетей.dxf");
                        DesignDocsEngine.ExportRelocationsDxf(dxf, networks, relocations);
                        written.Add($"Перекладка сетей ({relocations.Count}) DXF");

                        string xlsx = Path.Combine(folder, "Перекладка_ведомость.xlsx");
                        DesignDocsEngine.ExportRelocationsExcel(xlsx, relocations);
                        written.Add("Перекладка (Excel)");
                    }
                }

                // 4. Режим светофора
                string? flow1 = PromptText("Схема движения", "Интенсивность фазы 1 (основное направление), авт/ч:", false);
                string? flow2 = PromptText("Схема движения", "Интенсивность фазы 2 (пересекающее), авт/ч:", false);
                double f1 = double.TryParse((flow1 ?? "600").Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double v1) ? v1 : 600;
                double f2 = double.TryParse((flow2 ?? "400").Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double v2) ? v2 : 400;

                var traffic = DesignDocsEngine.CalcTrafficPhases(f1, f2);
                string txl = Path.Combine(folder, "Режим_светофора.xlsx");
                DesignDocsEngine.ExportTrafficExcel(txl, traffic, objectName);
                written.Add($"Светофор (цикл {traffic.CycleSec:F0} с)");

                // 5. План работ
                var spec = ObjectWizardEngine.LastSpec ?? new ObjectSpec();
                var tasks = ObjectWizardEngine.BuildTaskMatrix(spec, ObjectWizardEngine.LastRawText);
                if (tasks.Count > 0)
                {
                    string pxl = Path.Combine(folder, "План_работ.xlsx");
                    DesignDocsEngine.ExportWorkPlanExcel(pxl, tasks, DateTime.Today);
                    written.Add($"План работ ({tasks.Count} задач)");
                }

                TxtStatus.Text = $"Проектные документы: {written.Count} файлов в {folder}.";
                SetNextStep("проверьте DXF/Excel и добавьте документы в комплект тома ПД.");
                MessageBox.Show("Сохранено:\n  • " + string.Join("\n  • ", written) + $"\n\nПапка: {folder}",
                    "Проектные документы");
            }
            catch (Exception ex)
            {
                MessageBox.Show("Ошибка формирования документов: " + ex.Message, "Проектные документы");
            }
        }

        // ================= МАСТЕР СЕТИ =================
        private List<NetworkVariant> _lastNetworkVariants = new();
        private NetworkDesignParams _lastNetworkParams = new();
        private const string NetworkVariantLayerPrefix = "СЕТЬ_ВАРИАНТ_";

        /// <summary>При смене типа сети подставляем нормативные значения по умолчанию.</summary>
        private void CmbNetKind_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (TxtNetDiameter == null || TxtNetDepth == null || TxtNetMaxDepth == null || TxtNetWellSpacing == null) return;

            string kind = (CmbNetKind.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Канализация";
            var profile = NetworkTypeProfiles.Get(kind);

            TxtNetDiameter.Text = profile.DefaultDiameterMm.ToString("F0", CultureInfo.InvariantCulture);
            TxtNetDepth.Text = profile.MinDepthM.ToString("F1", CultureInfo.InvariantCulture).Replace('.', ',');
            TxtNetMaxDepth.Text = profile.MaxDepthM.ToString("F0", CultureInfo.InvariantCulture);
            TxtNetWellSpacing.Text = Math.Max(10, profile.WellIntervalM).ToString("F0", CultureInfo.InvariantCulture);
        }
        private NetworkDesignParams ReadNetworkParams()
        {
            string kind = (CmbNetKind.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Канализация";
            var profile = NetworkTypeProfiles.Get(kind);

            string material = (CmbNetMaterial.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Авто";
            if (material == "Авто" || !profile.Materials.ContainsKey(material)) material = profile.DefaultMaterial;

            double.TryParse((TxtNetDiameter.Text ?? "200").Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double d);
            double.TryParse((TxtNetDepth.Text ?? "1.2").Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double depth);
            double.TryParse((TxtNetCorridor.Text ?? "40").Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double corridor);
            double.TryParse((TxtNetWellSpacing.Text ?? "50").Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double wellSpacing);
            double.TryParse((TxtNetFlow.Text ?? "12").Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double flow);
            double.TryParse((TxtNetMaxDepth.Text ?? "6").Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double maxDepth);

            double diameter = d > 0 ? d : profile.DefaultDiameterMm;

            var p = new NetworkDesignParams
            {
                NetworkKind = profile.Name,
                DiameterMm = diameter,
                MinDepthM = depth > 0 ? depth : profile.MinDepthM,
                CorridorHalfWidthM = corridor > 0 ? corridor : 40,
                WellSpacingM = wellSpacing > 0 ? wellSpacing : profile.WellIntervalM,
                FlowLps = flow > 0 ? flow : 12,
                MaxGravityDepthM = maxDepth > 0 ? maxDepth : profile.MaxDepthM,

                MinSlope = profile.MinSlope,
                MaxSlope = profile.MaxSlope,

                Material = material,
                PipeRatePerM = profile.PipeRate(material, diameter),
                WellRateEach = profile.WellRateEach,
                WellName = profile.WellName,

                HasChambers = profile.HasChambers,
                ChamberIntervalM = profile.ChamberIntervalM,
                ChamberRateEach = profile.ChamberRateEach,
                HasCompensators = profile.HasCompensators,
                CompensatorIntervalM = profile.CompensatorIntervalM,
                CompensatorRateEach = profile.CompensatorRateEach,
                NeedsCasingAtCrossings = profile.NeedsCasingAtCrossings,
                CasingRateEach = profile.CasingRateEach
            };

            return p;
        }

        private void BtnNetworkMaster_Click(object sender, RoutedEventArgs e)
        {
            var line = _selectedEntity;
            if (line == null || line.Points.Count < 2)
            {
                MessageBox.Show("Выберите на плане линию A→Б (нарисуйте полилинией по направлению сети).", "Мастер сети");
                return;
            }

            var p = ReadNetworkParams();
            var start = (line.Points[0].X, line.Points[0].Y);
            var finish = (line.Points[^1].X, line.Points[^1].Y);

            var existing = _project.CadEntities
                .Where(en => en.IsEngineeringNetwork && en.Points.Count >= 2 &&
                             !en.LayerName.StartsWith(NetworkVariantLayerPrefix, StringComparison.Ordinal))
                .Select(en => (Name: string.IsNullOrWhiteSpace(en.NetworkType) ? en.LayerName : en.NetworkType,
                               Points: en.Points.Select(pt => (pt.X, pt.Y)).ToList()))
                .ToList();

            StartBusy("Расчёт вариантов сети…", $"Коридор ±{p.CorridorHalfWidthM:F0} м, учитываем сетей: {existing.Count}");
            List<NetworkVariant> variants;
            try
            {
                variants = NetworkRouteEngine.Build(start, finish, (x, y) => SampleTerrainGridZ(x, y), p, existing);
            }
            finally
            {
                StopBusy();
            }

            if (variants.Count == 0)
            {
                MessageBox.Show("Не удалось построить варианты: слишком короткая линия.", "Мастер сети");
                return;
            }

            _lastNetworkVariants = variants;
            _lastNetworkParams = p;

            string report = NetworkRouteEngine.BuildReport(variants, p);
            TxtNetworkSummary.Text = report;

            // Показать все варианты на плане
            PushUndo("Мастер сети");
            foreach (var v in variants)
            {
                var ent = new CadPolylineEntity
                {
                    LayerName = NetworkVariantLayerPrefix + v.Index,
                    NetworkType = $"{p.NetworkKind} (вариант {v.Index})",
                    WorkStatus = EngineeringWorkStatus.Projected,
                    IsEngineeringNetwork = true,
                    IsUserEdited = true
                };
                foreach (var pt in v.Points) ent.Points.Add((pt.E, pt.N));
                _project.CadEntities.Add(ent);
            }

            _project.RebuildLayerStatesFromEntities();
            FilterLayersList();
            CadCanvas.InvalidateVisual();

            // Колодцы лучшего варианта — точками на плане
            foreach (var well in variants[0].Wells)
            {
                var wellEnt = new CadPolylineEntity
                {
                    LayerName = "СЕТЬ_КОЛОДЦЫ",
                    NetworkType = "Колодец",
                    WorkStatus = EngineeringWorkStatus.Projected,
                    IsUserEdited = true
                };
                wellEnt.Points.Add((well.E, well.N));
                _project.CadEntities.Add(wellEnt);
            }

            var bestVariant = variants[0];
            TxtStatus.Text = $"Мастер сети: {variants.Count} вариантов. Лучший — {bestVariant.Title}, {bestVariant.LengthM:N0} м, {bestVariant.TotalCost:N0} ₽.";
            ShowPlanAfterDesign();
        }

        private void BtnNetworkApplyBest_Click(object sender, RoutedEventArgs e)
        {
            if (_lastNetworkVariants.Count == 0)
            {
                MessageBox.Show("Сначала выполните «🧭 Мастер сети».", "Мастер сети");
                return;
            }

            var best = _lastNetworkVariants[0];
            PushUndo("Применение варианта сети");

            // Удаляем вспомогательные варианты, оставляем лучший как проектную сеть
            var toRemove = _project.CadEntities
                .Where(en => en.LayerName.StartsWith(NetworkVariantLayerPrefix, StringComparison.Ordinal))
                .ToList();
            foreach (var ent in toRemove) _project.CadEntities.Remove(ent);

            var applied = new CadPolylineEntity
            {
                LayerName = "ПР_Сеть_проект",
                NetworkType = $"{_lastNetworkParams.NetworkKind} Ø{_lastNetworkParams.DiameterMm:F0}",
                WorkStatus = EngineeringWorkStatus.Projected,
                IsEngineeringNetwork = true,
                IsUserEdited = true
            };
            foreach (var pt in best.Points) applied.Points.Add((pt.E, pt.N));
            _project.CadEntities.Add(applied);

            _project.RebuildLayerStatesFromEntities();
            FilterLayersList();
            CadCanvas.InvalidateVisual();
            TxtStatus.Text = $"Применён вариант {best.Index}: {best.LengthM:N0} м, {best.Crossings} пересечений, {best.TotalCost:N0} ₽.";
            SetNextStep("выгрузите «📁 Документы сети» или переходите к следующей сети.");
        }

        private void BtnNetworkClearVariants_Click(object sender, RoutedEventArgs e)
        {
            var toRemove = _project.CadEntities
                .Where(en => en.LayerName.StartsWith(NetworkVariantLayerPrefix, StringComparison.Ordinal))
                .ToList();
            if (toRemove.Count == 0)
            {
                TxtStatus.Text = "Вспомогательных вариантов на плане нет.";
                return;
            }

            PushUndo("Удаление вариантов сети");
            foreach (var ent in toRemove) _project.CadEntities.Remove(ent);
            _project.RebuildLayerStatesFromEntities();
            FilterLayersList();
            CadCanvas.InvalidateVisual();
            TxtStatus.Text = $"Удалено вариантов: {toRemove.Count}.";
        }

        private void BtnNetworkDocs_Click(object sender, RoutedEventArgs e)
        {
            if (_lastNetworkVariants.Count == 0)
            {
                MessageBox.Show("Сначала выполните «🧭 Мастер сети».", "Документы сети");
                return;
            }

            var dlg = new OpenFolderDialog { Title = "Куда сохранить документы по сети" };
            if (dlg.ShowDialog() != true) return;

            try
            {
                string folder = dlg.FolderName;
                string dxf = Path.Combine(folder, "Сеть_варианты.dxf");
                string xlsx = Path.Combine(folder, "Сеть_ведомость_вариантов.xlsx");

                NetworkRouteEngine.ExportDxf(dxf, _lastNetworkVariants, _lastNetworkVariants[0].Index);
                NetworkRouteEngine.ExportExcel(xlsx, _lastNetworkVariants, _lastNetworkParams);

                MessageBox.Show($"Сохранено:\n  • {dxf}\n  • {xlsx}", "Документы сети");
                TxtStatus.Text = "Документы сети выгружены.";
            }
            catch (Exception ex)
            {
                MessageBox.Show("Ошибка выгрузки: " + ex.Message, "Документы сети");
            }
        }

        /// <summary>Библиотека нормативов: офлайн-поиск по требованиям и переход в онлайн-базу.</summary>
        private void BtnNormLibrary_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Window
            {
                Title = "📚 Библиотека нормативов и проверка комплекта ПД",
                Width = 960,
                Height = 640,
                MinWidth = 760,
                MinHeight = 480,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 27, 32)),
                Foreground = System.Windows.Media.Brushes.White
            };

            var root = new Grid { Margin = new Thickness(12) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.6, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var searchRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
            var tbQuery = new TextBox
            {
                Width = 280,
                Padding = new Thickness(6, 3, 6, 3),
                Margin = new Thickness(0, 0, 6, 4),
                FontSize = 12,
                Text = string.Empty,
                ToolTip = "Введите код или слово (например: СП 35, СП 42, уклон, радиус, свая) или оставьте пустым для полного списка"
            };

            Button MakeTopBtn(string text, System.Windows.Media.Brush bg, string? tip = null) => new()
            {
                Content = text,
                Padding = new Thickness(9, 3, 9, 3),
                Margin = new Thickness(0, 0, 5, 4),
                FontSize = 11.5,
                Background = bg,
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.SemiBold,
                BorderThickness = new Thickness(0),
                ToolTip = tip
            };

            var btnFind = MakeTopBtn("🔎 Найти", System.Windows.Media.Brushes.RoyalBlue, "Поиск по встроенной базе и папке Norms");
            var btnOnline = MakeTopBtn("🌐 Онлайн (PDF/Минстрой)", System.Windows.Media.Brushes.SeaGreen, "Поиск актуального текста норматива в открытых источниках");
            searchRow.Children.Add(tbQuery);
            searchRow.Children.Add(btnFind);
            searchRow.Children.Add(btnOnline);

            var sectionBg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 58, 95));
            void AddSectionButton(string caption, IReadOnlyList<LibrarySection> sections)
            {
                var b = MakeTopBtn(caption, sectionBg);
                b.Click += (_, _) => ShowTextWindow(caption, string.Join("\n\n", sections.Select(s => s.Title + "\n" + s.Text)), 900, 640);
                searchRow.Children.Add(b);
            }

            AddSectionButton("ℹ️ О программе", HelpContent.About);
            AddSectionButton("📘 Инструкция", HelpContent.Manual);
            AddSectionButton("🌐 Ссылки", HelpContent.Links);

            var btnHarvest = MakeTopBtn("📦 Собрать пакет ПД", System.Windows.Media.Brushes.DarkCyan, "Быстрый разбор папки ПД (без зависаний, отсев .sig и старых изм.)");
            btnHarvest.Click += (s, args) =>
            {
                dlg.Close();
                BtnHarvestDossier_Click(s, args);
            };
            searchRow.Children.Add(btnHarvest);

            var btnExportDiag = MakeTopBtn("📟 Лог работы (.md)", System.Windows.Media.Brushes.SlateBlue, "Выгрузить отчёт «Чёрный ящик» о работе программы для проверки");
            btnExportDiag.Click += (_, _) =>
            {
                var state = new Dictionary<string, string>
                {
                    ["Проект"] = _project.ProjectName ?? "Без имени",
                    ["Файлов_источников"] = _project.SourceFiles.Count.ToString(),
                    ["Объектов_CAD"] = _project.CadEntities.Count.ToString(),
                    ["Ортофото"] = _project.Orthophotos.Count.ToString(),
                    ["Фото_БПЛА_GoPro"] = FieldMediaEngine.AllLoadedMedia.Count().ToString(),
                    ["Фото_без_GPS"] = FieldMediaEngine.LoadedUnlocatedMedia.Count.ToString(),
                    ["Режим_3D"] = _project.Is3DViewMode ? "ВКЛ" : "ВЫКЛ",
                    ["ЦММ_точек_legacy_TIN"] = (_terrainResult?.Surface?.Points.Count ?? 0).ToString(),
                    ["Высотных_наблюдений_XYZ"] = _project.SurfaceObservations.Count.ToString(),
                    ["Ground_наблюдений"] = _project.SurfaceObservations.Count(p => string.Equals(p.ClassName, "Ground", StringComparison.OrdinalIgnoreCase)).ToString(),
                    ["AboveGround_наблюдений"] = _project.SurfaceObservations.Count(p => string.Equals(p.ClassName, "AboveGround", StringComparison.OrdinalIgnoreCase)).ToString(),
                    ["Unknown_наблюдений"] = _project.SurfaceObservations.Count(p => string.Equals(p.ClassName, "Unknown", StringComparison.OrdinalIgnoreCase)).ToString(),
                    ["DTM_TIN_вершин"] = (_projectSurfaceModel.DtmTin?.Points.Count ?? 0).ToString(),
                    ["DTM_TIN_треугольников"] = (_projectSurfaceModel.DtmTin?.TriangleCount ?? 0).ToString(),
                    ["DSM_TIN_вершин"] = (_projectSurfaceModel.DsmTin?.Points.Count ?? 0).ToString(),
                    ["DSM_TIN_треугольников"] = (_projectSurfaceModel.DsmTin?.TriangleCount ?? 0).ToString()
                };
                string outDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "SessionLogs");
                string mdFile = SessionBlackBoxLogger.ExportMarkdownForAI(outDir, state);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(mdFile) { UseShellExecute = true });
            };

            searchRow.Children.Add(btnExportDiag);


            var btnLoadNorms = MakeTopBtn("📥 Загрузить Norms", new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(120, 53, 15)), "Проиндексировать локальные PDF/TXT/MD из папки Norms");
            btnLoadNorms.Click += (_, _) =>
            {
                StartBusy("Чтение папки Norms…", "TXT, MD, PDF");
                int count;
                string rep;
                try { count = NormsFolderIndex.Load(out rep); }
                finally { StopBusy(); }

                MessageBox.Show(count > 0
                        ? $"Загружено документов: {count}.\nПапка: {NormsFolderIndex.FolderPath}\n\nТеперь поиск идёт и по этим текстам."
                        : $"В папке пока нет документов.\nПоложите нужные СП/ГОСТ (PDF, TXT, MD) в папку:\n{NormsFolderIndex.FolderPath}",
                    "Локальная база нормативов");
            };
            searchRow.Children.Add(btnLoadNorms);

            var btnOpenNorms = MakeTopBtn("📂", new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(51, 65, 85)), "Открыть папку Norms в проводнике");
            btnOpenNorms.Click += (_, _) =>
            {
                try
                {
                    Directory.CreateDirectory(NormsFolderIndex.FolderPath);
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(NormsFolderIndex.FolderPath) { UseShellExecute = true });
                }
                catch (Exception ex) { MessageBox.Show(ex.Message, "Папка Norms"); }
            };
            searchRow.Children.Add(btnOpenNorms);
            Grid.SetRow(searchRow, 0);
            root.Children.Add(searchRow);

            var list = new ListBox
            {
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 36, 48)),
                Foreground = System.Windows.Media.Brushes.White,
                FontSize = 12.5
            };
            Grid.SetRow(list, 1);
            root.Children.Add(list);

            var details = new TextBox
            {
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(20, 24, 32)),
                Foreground = System.Windows.Media.Brushes.LightCyan,
                BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(55, 65, 81)),
                Padding = new Thickness(10),
                Margin = new Thickness(0, 8, 0, 0),
                FontSize = 12
            };
            Grid.SetRow(details, 2);
            root.Children.Add(details);

            var hint = new TextBlock
            {
                Text = "Оставьте строку пустой для просмотра всего каталога или введите шифр СП/ГОСТ. Свои PDF-нормативы можно положить в папку Norms (кнопка 📂).",
                Foreground = System.Windows.Media.Brushes.Gray,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0)
            };
            Grid.SetRow(hint, 3);
            root.Children.Add(hint);

            void RunSearch()
            {
                var results = NormLibrary.Search(tbQuery.Text);
                list.ItemsSource = results;
                list.DisplayMemberPath = "Header";
                if (results.Count > 0)
                {
                    list.SelectedIndex = 0;
                }
                else
                {
                    details.Text = "По данному запросу в локальной базе записей нет. Нажмите «🌐 Онлайн (PDF/Минстрой)» или положите нужный PDF в папку Norms.";
                }
            }

            list.SelectionChanged += (_, _) =>
            {
                if (list.SelectedItem is NormEntry entry)
                {
                    details.Text =
                        $"{entry.Code}\n{entry.Title}\nРаздел: {entry.Section}\n\n{entry.Text}\n\n" +
                        $"Ключевые слова: {entry.Keywords}";
                }
            };

            btnFind.Click += (_, _) => RunSearch();
            tbQuery.KeyDown += (_, ke) => { if (ke.Key == Key.Enter) RunSearch(); };

            btnOnline.Click += (_, _) =>
            {
                string rawQ = list.SelectedItem is NormEntry entry
                    ? $"{entry.Code} {entry.Title}"
                    : (string.IsNullOrWhiteSpace(tbQuery.Text) ? "СП 35.13330 СП 34.13330 СП 42.13330 действующая редакция" : tbQuery.Text.Trim());
                string url = "https://yandex.ru" + Uri.EscapeDataString(rawQ + " действующая редакция pdf");
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    MessageBox.Show("Не удалось открыть браузер: " + ex.Message, "Библиотека нормативов");
                }
            };

            dlg.Content = root;
            RunSearch();
            dlg.ShowDialog();
        }
        private BridgeSpanResult? _lastSpanResult;
        private BridgePierResult? _lastPierResult;
        private HydrologyResult? _lastHydrology;
        private List<SmrItem> _lastSmrItems = new();

        private static List<SoilProfileLayer> BuildProfile24087()
        {
            return new List<SoilProfileLayer>
            {
                new() { IgeCode = "ИГЭ-1", Name = "Насыпь: дресвяный грунт с суглинистым заполнителем", TopDepthM = 0.0, BottomDepthM = 4.5, GammaDesign_TPerM3 = 2.00, PhiDesign_Deg = 0, CohesionDesign_TPerM2 = 0, ModulusE_MPa = 0, LiquidityIndexIL = -0.11 },
                new() { IgeCode = "ИГЭ-2", Name = "Суглинок лёгкий твёрдый щебенистый", TopDepthM = 4.5, BottomDepthM = 10.5, GammaDesign_TPerM3 = 1.93, PhiDesign_Deg = 22, CohesionDesign_TPerM2 = 2.45, ModulusE_MPa = 14, LiquidityIndexIL = -0.24 },
                new() { IgeCode = "ИГЭ-3", Name = "Туфобрекчии прочные сильновыветрелые сильнотрещиноватые", TopDepthM = 10.5, BottomDepthM = 14.0, GammaDesign_TPerM3 = 2.56, PhiDesign_Deg = 0, CohesionDesign_TPerM2 = 0, ModulusE_MPa = 0, RockRc_MPa = 67.0, SofteningKsof = 0.89 },
                new() { IgeCode = "ИГЭ-4", Name = "Песчаник средней прочности слабовыветрелый", TopDepthM = 14.0, BottomDepthM = 20.0, GammaDesign_TPerM3 = 2.48, PhiDesign_Deg = 0, CohesionDesign_TPerM2 = 0, ModulusE_MPa = 0, RockRc_MPa = 29.0, SofteningKsof = 0.81 },
                new() { IgeCode = "ИГЭ-5", Name = "Туфобрекчии прочные слабовыветрелые", TopDepthM = 20.0, BottomDepthM = 25.0, GammaDesign_TPerM3 = 2.70, PhiDesign_Deg = 0, CohesionDesign_TPerM2 = 0, ModulusE_MPa = 0, RockRc_MPa = 78.0, SofteningKsof = 0.88 }
            };
        }

        private void BtnRunReverseCalc_Click(object sender, RoutedEventArgs e)
        {
            var profile = BuildProfile24087();
            var pile = new BoreholePileInput
            {
                PierName = "Опора 1 (24.087-05)",
                DiameterM = 0.80,
                PileLengthM = 11.5,
                PitDepthM = 4.5,
                RockEmbedmentM = 0.54,
                N_Ton = 157.0,
                M_TonM = 33.2,
                Q_Ton = 4.88
            };

            var channel = new ChannelStructureInput
            {
                StructureName = "Канал теплосети 2Ду1000 (РО3)",
                LengthM = 43.5,
                TotalWidthM = 7.7,
                TotalHeightM = 2.0,
                CellsCount = 2,
                BaseSlabThicknessM = 0.25,
                CoverSlabThicknessM = 0.30,
                BaseDepthM = 4.0,
                TotalVerticalLoadTon = 1661.57,
                MomentX_TonM = 0.0
            };

            var checks = LiraAndReverseCheckEngine.RunReverseVerification(profile, pile, channel);

            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"ОБРАТНЫЙ РАСЧЁТ КОНСТРУКЦИЙ — {_project.ProjectName}");
            sb.AppendLine(new string('=', 72));
            foreach (var c in checks)
            {
                sb.AppendLine($"{c.Status}  K_исп = {c.UtilizationK:F3}");
                sb.AppendLine($"  Элемент:   {c.ElementName}");
                sb.AppendLine($"  Норматив:  {c.NormativeDoc}");
                sb.AppendLine($"  Исходные:  {c.InputSummary}");
                sb.AppendLine($"  Результат: {c.ActingValue} {c.Unit} / {c.LimitValue} {c.Unit}");
                sb.AppendLine();
            }

            ShowTextWindow("🧮 Обратный расчёт СП 24 / СП 63 и сверка с РО5 / РО3", sb.ToString(), 1100, 680);
        }

        private void BtnExportLira_Click(object sender, RoutedEventArgs e)
        {
            var profile = BuildProfile24087();
            var channel = new ChannelStructureInput
            {
                StructureName = "Канал теплосети 2Ду1000 (РО3)",
                LengthM = 43.5,
                TotalWidthM = 7.7,
                TotalHeightM = 2.0,
                CellsCount = 2,
                BaseSlabThicknessM = 0.25,
                CoverSlabThicknessM = 0.30,
                BaseDepthM = 4.0,
                TotalVerticalLoadTon = 1661.57
            };

            var save = new SaveFileDialog
            {
                Title = "Сохранить исходные данные для ЛИРА-САПР",
                Filter = "Текстовый файл (*.txt)|*.txt",
                FileName = $"Лира_САПР_{SafeFileName(_project.ProjectName)}_{DateTime.Now:yyyyMMdd}.txt"
            };
            if (save.ShowDialog() != true) return;

            LiraAndReverseCheckEngine.ExportToLiraSaprTxt(save.FileName, _project.ProjectName, profile, channel);
            TxtStatus.Text = $"Файл для ЛИРА-САПР сохранён: {save.FileName}";
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{save.FileName}\"") { UseShellExecute = true }); } catch { }
        }
        private void BtnOpenDigitalTwin_Click(object sender, RoutedEventArgs e)
        {
            var win = new DigitalTwin3DWindow(_project) { Owner = this };
            win.Show();
        }

        private void BtnOpenRcCalcWindow_Click(object sender, RoutedEventArgs e)
        {
            var win = new ReinforcedConcreteWindow(_project) { Owner = this };
            win.Show();
        }

        private void BtnTrainingGuide_Click(object sender, RoutedEventArgs e)
        {
            OpenTrainingGuide();
        }

        private void OpenTrainingGuide(string? topicHint = null)
        {
            var guide = new TrainingGuideWindow(topicHint) { Owner = this };
            guide.ShowDialog();
        }

        private void BtnTrainingSurfaceHelp_Click(object sender, RoutedEventArgs e)
        {
            OpenTrainingGuide("DTM, DSM");
        }

        private void BtnTrainingTerrainHelp_Click(object sender, RoutedEventArgs e)
        {
            OpenTrainingGuide("Полевые точки XYZ");
        }

        private void BtnWorkflowNavigator_Click(object sender, RoutedEventArgs e)
        {
            OpenWorkflowNavigator();
        }

        private void OpenWorkflowNavigator()
        {
            var nav = new WorkflowLauncherWindow { Owner = this };
            if (nav.ShowDialog() != true || string.IsNullOrEmpty(nav.SelectedModuleTag)) return;

            string tag = nav.SelectedModuleTag;
            foreach (ComboBoxItem item in CmbWorkModule.Items)
            {
                if (item.Tag?.ToString() == tag)
                {
                    CmbWorkModule.SelectedItem = item;
                    break;
                }
            }

            HighlightWorkflowStep(tag);
        }

        private void HighlightWorkflowStep(string moduleTag)
        {
            switch (moduleTag)
            {
                case "Audit":
                    MainTabs.SelectedItem = TabMapMain;
                    UiSpotlightHighlighter.Highlight(BtnOpenFolder, "Нажмите «+ Папка» или «+ Файлы», затем «Аудит» для полной проверки комплекта", TxtNextStep);
                    UiSpotlightHighlighter.Highlight(BtnRunAudit);
                    break;
                case "Roads":
                    MainTabs.SelectedItem = TabRoadsBridges;
                    UiSpotlightHighlighter.Highlight(BtnOpenFiles, "Загрузите топосъёмку DXF/DWG или откройте меню трассы/мостов", TxtNextStep);
                    break;
                case "Concrete":
                    MainTabs.SelectedItem = TabStructures;
                    UiSpotlightHighlighter.Highlight(BtnReverseCalc, "Выберите расчёт: Обратный расчёт, Конструкции ↔ Грунт, Расчёт ЖБК или 3D-двойник", TxtNextStep);
                    UiSpotlightHighlighter.Highlight(BtnExportLiraMain);
                    UiSpotlightHighlighter.Highlight(BtnOpenUnifiedSoilCalc);
                    UiSpotlightHighlighter.Highlight(BtnOpenRcCalc);
                    UiSpotlightHighlighter.Highlight(BtnOpenDigitalTwin);
                    break;
                case "Pir":
                    MainTabs.SelectedItem = TabTenderPir;
                    UiSpotlightHighlighter.Highlight(BtnObjectWizard, "Нажмите «Объект по ТЗ» или «Пересчитать ПИР»", TxtNextStep);
                    UiSpotlightHighlighter.Highlight(BtnCalcTenderPir);
                    break;
                case "Cameral":
                    MainTabs.SelectedItem = TabMapMain;
                    UiSpotlightHighlighter.Highlight(BtnLoadFieldMedia, "Нажмите «+ GoPro/БПЛА» или «+ Ортофото», затем «Фото-3D»", TxtNextStep);
                    UiSpotlightHighlighter.Highlight(BtnBuildPhoto3D);
                    break;
                case "Admin":
                    MainTabs.SelectedItem = TabMapMain;
                    UiSpotlightHighlighter.Highlight(BtnOpenObjectsRegistry, "Откройте «Объекты»; связанные планшеты и съёмки подхватываются автоматически", TxtNextStep);

                    break;
            }
        }

        private void BtnOpenUnifiedSoilCalc_Click(object sender, RoutedEventArgs e)
        {
            // Старый .encproj может не иметь разрезов: подтягиваем их из ИГИ перед открытием окна
            if (_project.SoilLayers.Count < 2 || _project.Boreholes.Count == 0)
            {
                try { ExpertNormCAD.Engines.ProjectVolumeDataExtractor.PopulateProjectTablesFromReports(_project); }
                catch (Exception ex) { ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Геология", "Не удалось обновить разрезы: " + ex.Message); }
            }

            var win = new UnifiedSoilStructureWindow(_project) { Owner = this };
            win.Show();
        }

        private static string SafeFileName(string s)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            return string.IsNullOrWhiteSpace(s) ? "Объект" : s;
        }

        private void ShowTextWindow(string title, string text, int width = 980, int height = 640)
        {
            var dlg = new Window
            {
                Title = title,
                Width = width,
                Height = height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 27, 32)),
                Foreground = System.Windows.Media.Brushes.White
            };

            var tb = new TextBox
            {
                Text = text,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                FontSize = 12,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(20, 24, 32)),
                Foreground = System.Windows.Media.Brushes.LightCyan,
                Padding = new Thickness(10),
                BorderThickness = new Thickness(0)
            };

            dlg.Content = tb;
            dlg.ShowDialog();
        }

        private void BtnExpertiseAudit_Click(object sender, RoutedEventArgs e)
        {
            var checks = ExpertiseAuditEngine.BuildChecklist(
                hasGeology: GeologyEngine.LastParsed.Count > 0,
                hasHydrology: _lastHydrology != null,
                hasRouteGeometry: _lastRouteVariants.Count > 0,
                hasBridgeScheme: _lastBridgeSchemes.Count > 0);

            string objectName = string.IsNullOrWhiteSpace(_project.ProjectName) ? "Объект" : _project.ProjectName;
            string report = ExpertiseAuditEngine.BuildReport(checks, objectName);

            // Проверка самой схемы: геометрия, стыковка, пересечения без зазора
            var schemeEntities = _project.CadEntities
                .Where(en => en.Points.Count >= 2)
                .Select(en => (Name: string.IsNullOrWhiteSpace(en.NetworkType) ? en.LayerName : en.NetworkType,
                               Type: en.NetworkType ?? en.LayerName,
                               Points: en.Points.Select((p, idx) => (p.X, p.Y, idx < en.PointZ.Count ? en.PointZ[idx] : 0.0)).ToList()))
                .ToList();

            var schemeIssues = SchemeCheckEngine.Check(schemeEntities);
            report += "\n" + SchemeCheckEngine.BuildReport(schemeIssues);

            TxtRoadBridgeSummary.Text = report;
            ShowTextWindow("🔍 Аудит готовности к госэкспертизе", report, 1020, 700);
        }

        private void BtnBridgeCalc_Click(object sender, RoutedEventArgs e)
        {
            if (_lastBridgeSchemes.Count == 0)
            {
                MessageBox.Show("Сначала выполните «🌉 Мастер моста» — нужна схема с опорами.", "Расчёт моста");
                return;
            }

            var scheme = _lastBridgeSchemes[0];
            double deckWidth = _lastBridgeDeckWidth > 0 ? _lastBridgeDeckWidth : 12;

            var span = BridgeCalcEngine.CheckSpan(scheme.SpanLengthM, deckWidth, 1.2, 2, 6);

            double reaction = span.MaxShearKn;
            double pierHeight = Math.Max(4, scheme.MaxPierHeightM);
            var pier = BridgeCalcEngine.CheckPier(reaction, pierHeight, 2.5, (int)_project.SeismicIntensityPoints);

            // Гидрология: значения можно поправить
            string? wl = PromptText("Гидрология", "РУВВ (расчётный уровень воды), м:", false);
            string? flow = PromptText("Гидрология", "Расход воды, м³/с:", false);
            double wlValue = double.TryParse((wl ?? "3.5").Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double v1) ? v1 : 3.5;
            double flowValue = double.TryParse((flow ?? "30").Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double v2) ? v2 : 30;

            double deckBottom = scheme.Piers.Max(p => p.GroundZ) + 8.0;
            var hydrology = BridgeCalcEngine.CheckHydrology(wlValue, flowValue,
                Math.Max(10, _lastValleyWidth), 0.003, deckBottom);

            _lastSpanResult = span;
            _lastPierResult = pier;
            _lastHydrology = hydrology;

            string report = span.Report + "\n" + pier.Report + "\n" + hydrology.Report;
            TxtRoadBridgeSummary.Text = report;
            ShowTextWindow("🌉 Расчёт моста (СП 35.13330)", report, 1000, 660);
        }

        private void BtnSmrEstimate_Click(object sender, RoutedEventArgs e)
        {
            double length = _lastRouteVariants.Count > 0 ? _lastRouteVariants[0].LengthM : 0;
            if (length <= 0 && _selectedEntity != null && _selectedEntity.Points.Count >= 2)
            {
                length = 0;
                for (int i = 1; i < _selectedEntity.Points.Count; i++)
                    length += Math.Sqrt(Math.Pow(_selectedEntity.Points[i].X - _selectedEntity.Points[i - 1].X, 2) +
                                        Math.Pow(_selectedEntity.Points[i].Y - _selectedEntity.Points[i - 1].Y, 2));
            }

            if (length <= 0)
            {
                MessageBox.Show("Нужна построенная трасса (мастер трассы) или выделенная линия.", "Смета СМР");
                return;
            }

            double cut = _lastRouteVariants.Count > 0 ? _lastRouteVariants[0].CutM3 : 0;
            double fill = _lastRouteVariants.Count > 0 ? _lastRouteVariants[0].FillM3 : 0;

            bool hasBridge = _lastBridgeSchemes.Count > 0;
            double bridgeLength = hasBridge ? _lastBridgeSchemes[0].TotalLengthM : 0;
            int piers = hasBridge ? _lastBridgeSchemes[0].PiersCount : 0;
            double pileLength = hasBridge ? piers * 12.0 : 0;
            double relocation = _lastRouteVariants.Count > 0 ? _lastRouteVariants[0].RelocationCost : 0;

            var items = ConstructionEstimateEngine.Build(length, _designRoadWidthM, 2.0, cut, fill,
                hasBridge, bridgeLength, _lastBridgeDeckWidth > 0 ? _lastBridgeDeckWidth : 12, piers, pileLength, relocation);

            _lastSmrItems = items;
            string objectName = string.IsNullOrWhiteSpace(_project.ProjectName) ? "Объект" : _project.ProjectName;
            string report = ConstructionEstimateEngine.BuildReport(items, objectName);

            TxtRoadBridgeSummary.Text = report;

            var save = new SaveFileDialog
            {
                Title = "Сохранить смету СМР",
                Filter = "Excel|*.xlsx",
                FileName = $"Смета_СМР_{DateTime.Now:yyyyMMdd_HHmm}.xlsx"
            };

            if (save.ShowDialog() == true)
            {
                ConstructionEstimateEngine.ExportExcel(save.FileName, items, objectName);
                MessageBox.Show($"{report}\n\nФайл сохранён: {save.FileName}", "Смета СМР");
            }
            else
            {
                ShowTextWindow("💰 Смета СМР", report, 1000, 660);
            }
        }

        private void BtnDossier_Click(object sender, RoutedEventArgs e)
        {
            var save = new SaveFileDialog
            {
                Title = "Сохранить каркас тома проектной документации",
                Filter = "Документ Word|*.docx",
                FileName = $"Том_ПД_{DateTime.Now:yyyyMMdd_HHmm}.docx"
            };
            if (save.ShowDialog() != true) return;

            string objectName = string.IsNullOrWhiteSpace(_project.ProjectName) ? "Объект" : _project.ProjectName;
            string customer = _project.SenderHeader?.CompanyName ?? "Заказчик";
            string designer = "ООО «Интеркарто»";

            var materials = TxtRoadBridgeSummary.Text ?? string.Empty;
            if (_lastSmrItems.Count > 0)
                materials += "\n" + ConstructionEstimateEngine.BuildReport(_lastSmrItems, objectName);

            var res = ProjectDossierEngine.Build(save.FileName, objectName, customer, designer, materials);
            MessageBox.Show(res.Message, "Каркас тома ПД");
            if (res.Ok) TxtStatus.Text = $"Каркас тома ПД сформирован: {res.Sections} разделов.";
        }

        /// <summary>Оформление: тема, фоновая картинка и её положение (лево/центр/право).</summary>
        private void BtnAppearance_Click(object sender, RoutedEventArgs e)
        {
            var cfg = AppSettingsManager.Current;

            var dlg = new Window
            {
                Title = "🎨 Оформление программы",
                Width = 620,
                Height = 460,
                MinWidth = 520,
                MaxHeight = SystemParameters.WorkArea.Height - 40,
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 27, 32)),
                Foreground = System.Windows.Media.Brushes.White
            };

            var panel = new StackPanel { Margin = new Thickness(18) };

            panel.Children.Add(new TextBlock
            {
                Text = "Тема интерфейса",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 4)
            });

            var cmbTheme = new ComboBox { Width = 260, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 12) };
            cmbTheme.Items.Add("Тёмная (CAD)");
            cmbTheme.Items.Add("Светлая");
            cmbTheme.Items.Add("С фоновой картинкой");
            cmbTheme.SelectedIndex = cfg.AppearanceTheme == "Light" ? 1 : cfg.AppearanceTheme == "Image" ? 2 : 0;
            panel.Children.Add(cmbTheme);

            panel.Children.Add(new TextBlock
            {
                Text = "Фоновая картинка (пустые области и фон окна)",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 4)
            });

            var pathBox = new TextBox
            {
                Text = cfg.BackgroundImagePath ?? string.Empty,
                IsReadOnly = true,
                Width = 380,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 6)
            };
            panel.Children.Add(pathBox);

            var btnPick = new Button
            {
                Content = "🖼 Выбрать картинку…",
                Padding = new Thickness(12, 5, 12, 5),
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(37, 99, 235)),
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 12)
            };
            btnPick.Click += (_, _) =>
            {
                var pick = new OpenFileDialog
                {
                    Title = "Фоновая картинка",
                    Filter = "Изображения|*.png;*.jpg;*.jpeg;*.bmp;*.webp|Все файлы|*.*"
                };
                if (pick.ShowDialog() == true)
                {
                    pathBox.Text = pick.FileName;
                    cmbTheme.SelectedIndex = 2; // сразу включаем режим «с фоновой картинкой»
                }
            };
            panel.Children.Add(btnPick);

            panel.Children.Add(new TextBlock
            {
                Text = "Положение картинки",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 4)
            });

            var cmbAlign = new ComboBox { Width = 200, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 12) };
            cmbAlign.Items.Add("Слева");
            cmbAlign.Items.Add("По центру");
            cmbAlign.Items.Add("Справа");
            cmbAlign.SelectedIndex = cfg.BackgroundImageAlignment == "Left" ? 0 : cfg.BackgroundImageAlignment == "Right" ? 2 : 1;
            panel.Children.Add(cmbAlign);

            panel.Children.Add(new TextBlock
            {
                Text = "Насыщенность картинки (чтобы не мешала чертежу)",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 0, 0, 4)
            });
            var sliderOpacity = new Slider
            {
                Minimum = 0.05,
                Maximum = 1.0,
                Value = Math.Clamp(cfg.BackgroundImageOpacity, 0.05, 1.0),
                Width = 260,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 12),
                TickFrequency = 0.1,
                IsSnapToTickEnabled = false
            };
            panel.Children.Add(sliderOpacity);

            // Навигационный образ 3D Orbit настраивается здесь же, рядом с выбором фоновой картинки.
            panel.Children.Add(new TextBlock
            {
                Text = "Навигация 3D Orbit — внешний образ миниатюры",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 8, 0, 4)
            });
            var cmbOrbitStyle = new ComboBox
            {
                Width = 260,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 6)
            };
            cmbOrbitStyle.Items.Add(new ComboBoxItem { Content = "Тадж-Махал (фирменный)", Tag = "TajMahal" });
            cmbOrbitStyle.Items.Add(new ComboBoxItem { Content = "Земля", Tag = "Earth" });
            cmbOrbitStyle.Items.Add(new ComboBoxItem { Content = "Рельефный участок", Tag = "Terrain" });
            cmbOrbitStyle.Items.Add(new ComboBoxItem { Content = "Человек", Tag = "Human" });
            cmbOrbitStyle.Items.Add(new ComboBoxItem { Content = "Компас / минималистичный", Tag = "Compass" });
            foreach (ComboBoxItem item in cmbOrbitStyle.Items)
                if (string.Equals(item.Tag as string, cfg.OrbitNavigationStyle, StringComparison.OrdinalIgnoreCase))
                    cmbOrbitStyle.SelectedItem = item;
            if (cmbOrbitStyle.SelectedItem == null) cmbOrbitStyle.SelectedIndex = 0;
            panel.Children.Add(cmbOrbitStyle);

            panel.Children.Add(new TextBlock
            {
                Text = "Размер миниатюры Orbit",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 4, 0, 2)
            });
            var sliderOrbitScale = new Slider
            {
                Minimum = 0.75,
                Maximum = 1.35,
                Value = Math.Clamp(cfg.OrbitNavigationScale, 0.75, 1.35),
                Width = 260,
                HorizontalAlignment = HorizontalAlignment.Left,
                TickFrequency = 0.05,
                IsSnapToTickEnabled = false,
                Margin = new Thickness(0, 0, 0, 10)
            };
            panel.Children.Add(sliderOrbitScale);
            panel.Children.Add(new TextBlock
            {
                Text = "Образ меняет только навигационный индикатор. Камера, координаты и геометрия проекта остаются общими и неизменными.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Media.Brushes.LightGray,
                Margin = new Thickness(0, 0, 0, 10)
            });

            var btnApply = new Button
            {
                Content = "Применить",
                Padding = new Thickness(18, 6, 18, 6),
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(5, 150, 105)),
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.Bold
            };
            btnApply.Click += (_, _) =>
            {
                cfg.AppearanceTheme = cmbTheme.SelectedIndex == 1 ? "Light" : cmbTheme.SelectedIndex == 2 ? "Image" : "Dark";
                cfg.BackgroundImagePath = pathBox.Text ?? string.Empty;
                cfg.BackgroundImageAlignment = cmbAlign.SelectedIndex == 0 ? "Left" : cmbAlign.SelectedIndex == 2 ? "Right" : "Center";
                cfg.BackgroundImageOpacity = sliderOpacity.Value;
                if (cmbOrbitStyle.SelectedItem is ComboBoxItem orbitItem && orbitItem.Tag is string orbitStyle)
                    cfg.OrbitNavigationStyle = orbitStyle;
                cfg.OrbitNavigationScale = sliderOrbitScale.Value;
                AppSettingsManager.Save();
                ApplyAppearance();
                dlg.Close();
            };
            panel.Children.Add(btnApply);

            dlg.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            dlg.ShowDialog();
        }

        /// <summary>Применить оформление: тема + фоновая картинка с затемнением.</summary>
        private void ApplyAppearance()
        {
            var cfg = AppSettingsManager.Current;

            var baseColor = cfg.AppearanceTheme == "Light"
                ? System.Windows.Media.Color.FromRgb(226, 232, 240)
                : System.Windows.Media.Color.FromRgb(27, 58, 92);

            var group = new System.Windows.Media.DrawingGroup();

            if (cfg.AppearanceTheme == "Light")
            {
                Foreground = System.Windows.Media.Brushes.Black;
            }
            else
            {
                Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(243, 244, 246));
            }

            group.Children.Add(new System.Windows.Media.GeometryDrawing(
                new System.Windows.Media.SolidColorBrush(baseColor),
                null,
                new System.Windows.Media.RectangleGeometry(new Rect(0, 0, 1, 1))));

            if (!string.IsNullOrWhiteSpace(cfg.BackgroundImagePath) && File.Exists(cfg.BackgroundImagePath))
            {
                try
                {
                    var bmp = new System.Windows.Media.Imaging.BitmapImage();
                    bmp.BeginInit();
                    bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    bmp.UriSource = new Uri(cfg.BackgroundImagePath);
                    bmp.EndInit();

                    var imgBrush = new System.Windows.Media.ImageBrush(bmp);
                    imgBrush.Opacity = Math.Clamp(cfg.BackgroundImageOpacity, 0.05, 1.0);
                    var drawing = new System.Windows.Media.GeometryDrawing(imgBrush, null,
                        new System.Windows.Media.RectangleGeometry(new Rect(0, 0, 1, 1)));
                    group.Children.Add(drawing);
                }
                catch
                {
                    // картинка не читается — останется градиент/цвет
                }
            }

            var brush = new System.Windows.Media.DrawingBrush(group)
            {
                Stretch = System.Windows.Media.Stretch.UniformToFill,
                AlignmentX = cfg.BackgroundImageAlignment == "Left"
                    ? System.Windows.Media.AlignmentX.Left
                    : cfg.BackgroundImageAlignment == "Right"
                        ? System.Windows.Media.AlignmentX.Right
                        : System.Windows.Media.AlignmentX.Center
            };

            Background = brush;

            if (!string.Equals(_appearanceBgCachePath, cfg.BackgroundImagePath, StringComparison.OrdinalIgnoreCase))
            {
                _appearanceBgBitmap?.Dispose();
                _appearanceBgBitmap = null;
                _appearanceBgCachePath = cfg.BackgroundImagePath;
            }
            CadCanvas?.InvalidateVisual();
        }

        /// <summary>Фоновая картинка внутри холста: иначе она полностью перекрыта панелями.</summary>
        private void DrawAppearanceBackground(SKCanvas canvas, int width, int height)
        {
            var cfg = AppSettingsManager.Current;
            if (cfg.AppearanceTheme != "Image" || string.IsNullOrWhiteSpace(cfg.BackgroundImagePath))
                return;
            if (!File.Exists(cfg.BackgroundImagePath)) return;

            try
            {
                if (_appearanceBgBitmap == null || !string.Equals(_appearanceBgCachePath, cfg.BackgroundImagePath, StringComparison.OrdinalIgnoreCase))
                {
                    _appearanceBgBitmap?.Dispose();
                    _appearanceBgBitmap = SKBitmap.Decode(cfg.BackgroundImagePath);
                    _appearanceBgCachePath = cfg.BackgroundImagePath;
                }
                if (_appearanceBgBitmap == null) return;

                byte alpha = (byte)Math.Clamp(cfg.BackgroundImageOpacity * 255.0, 13, 255);
                using var paint = new SKPaint { Color = new SKColor(255, 255, 255, alpha) };
                canvas.DrawBitmap(_appearanceBgBitmap, new SKRect(0, 0, width, height), paint);

                // лёгкое затемнение, чтобы сетка и чертёж читались поверх фото
                using var veil = new SKPaint { Color = new SKColor(10, 14, 20, 80) };
                canvas.DrawRect(0, 0, width, height, veil);
            }
            catch
            {
                // битая картинка не должна ломать отрисовку
            }
        }

        private void BtnOpenCameralWindow_Click(object sender, RoutedEventArgs e)
        {
            if (_cameralProcessingWindow != null && _cameralProcessingWindow.IsLoaded)
            {
                // Activate() не восстанавливает свёрнутое окно и не показывает скрытое.
                if (_cameralProcessingWindow.WindowState == WindowState.Minimized)
                    _cameralProcessingWindow.WindowState = WindowState.Normal;
                if (!_cameralProcessingWindow.IsVisible)
                    _cameralProcessingWindow.Show();
                _cameralProcessingWindow.Activate();
                _cameralProcessingWindow.Focus();
                return;
            }

            var win = new CameralProcessingWindow(_project, () =>
            {
                RefreshAllViews();
                TxtStatus.Text = "Изменения из окна «Камеральная обработка» применены в основной проект.";
            }, async () =>
            {
                SyncProjectSettings();
                string targetPath = _currentProjectFilePath ?? string.Empty;
                if (string.IsNullOrWhiteSpace(targetPath))
                {
                    var saveDialog = new SaveFileDialog
                    {
                        Title = "Сохранить Legacy-проект с новым ObjectId",
                        Filter = "Проект ExpertNormCAD (*.encproj)|*.encproj",
                        FileName = $"{_project.ProjectName}.encproj"
                    };
                    if (saveDialog.ShowDialog(this) != true) return false;
                    targetPath = saveDialog.FileName;
                }
                try
                {
                    string fullPath = Path.GetFullPath(targetPath);
                    await Task.Run(() => AppSettingsManager.SaveProjectToFile(fullPath, _project));
                    _currentProjectFilePath = fullPath;
                    RefreshRecentProjectsCombo();
                    TxtStatus.Text = "Legacy-проект сохранён вместе с новым ObjectId.";
                    return true;
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "Не удалось сохранить ObjectId в проекте: " + ex.Message,
                        "Сохранение Legacy-проекта", MessageBoxButton.OK, MessageBoxImage.Error);
                    return false;
                }
            })
            {
                Owner = this
            };

            _cameralProcessingWindow = win;
            win.Closed += (_, _) =>
            {
                if (ReferenceEquals(_cameralProcessingWindow, win))
                    _cameralProcessingWindow = null;

                // После закрытия отдельного окна возвращаем навигатор к Audit.
                // Иначе в ComboBox остаётся выбранным Cameral, и повторный клик
                // по тому же пункту не вызывает SelectionChanged: пользователь
                // вынужден сначала выбирать Audit, а затем снова Cameral.
                var auditItem = CmbWorkModule?.Items.OfType<ComboBoxItem>()
                    .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), "Audit", StringComparison.Ordinal));
                if (auditItem != null)
                    CmbWorkModule.SelectedItem = auditItem;
            };
            win.Show();
        }


        private void CrossSectionResizeGrip_MouseDown(object sender, MouseButtonEventArgs e)
        {
            _isResizingCrossSection = true;
            _resizeStartY = e.GetPosition(this).Y;
            _resizeStartHeight = CrossSectionPanel.Height;
            ((UIElement)sender).CaptureMouse();
        }
        private void CrossSectionResizeGrip_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_isResizingCrossSection) return;
            double delta = _resizeStartY - e.GetPosition(this).Y;
            CrossSectionPanel.Height = Math.Clamp(_resizeStartHeight + delta, 150, 720);
            CrossSectionCanvas.InvalidateVisual();
        }
        private void CrossSectionResizeGrip_MouseUp(object sender, MouseButtonEventArgs e)
        {
            _isResizingCrossSection = false;
            ((UIElement)sender).ReleaseMouseCapture();
        }
        private void BtnExpandCrossSection_Click(object sender, RoutedEventArgs e)
        {
            CrossSectionPanel.Height = CrossSectionPanel.Height < 450 ? 640 : 240;
            CrossSectionCanvas.InvalidateVisual();
        }
        private void BtnCloseCrossSection_Click(object sender, RoutedEventArgs e)
        {
            CrossSectionPanel.Visibility = Visibility.Collapsed;
            _sectionLinePts.Clear();
            CadCanvas.InvalidateVisual();
        }
        private void CrossSectionCanvas_PaintSurface(object sender, SKPaintSurfaceEventArgs e)
        {
            var canvas = e.Surface.Canvas;
            int w = e.Info.Width, h = e.Info.Height;
            canvas.Clear(new SKColor(16, 20, 27));
            if (_sectionLinePts.Count < 2) return;

            var pA = _sectionLinePts.First();
            var pB = _sectionLinePts.Last();
            double totalDist = Hypot2D(pB.X - pA.X, pB.Y - pA.Y);
            if (totalDist < 0.5) return;

            const int samples = 80;
            var groundProfile = new List<(double Dist, double Z)>();
            for (int i = 0; i <= samples; i++)
            {
                double t = (double)i / samples;
                groundProfile.Add((t * totalDist, SampleTerrainGridZ(pA.X + (pB.X - pA.X) * t, pA.Y + (pB.Y - pA.Y) * t)));
            }

            double minZ = Math.Floor(groundProfile.Min(p => p.Z) - 4.5);
            double maxZ = Math.Ceiling(groundProfile.Max(p => p.Z) + 1.5);
            float padL = 62f, padR = 28f, padT = 22f, padB = 34f;
            float plotW = Math.Max(60f, w - padL - padR);
            float plotH = Math.Max(50f, h - padT - padB);

            float ToScrX(double dist) => padL + (float)(dist / totalDist) * plotW;
            float ToScrY(double z) => padT + plotH - (float)((z - minZ) / Math.Max(0.5, maxZ - minZ)) * plotH;

            using var gridLine = new SKPaint { Color = new SKColor(51, 65, 85, 110), StrokeWidth = 1f, Style = SKPaintStyle.Stroke };
            using var axisFont = new SKFont(SKTypeface.Default, 10f);
            using var axisTxt = new SKPaint { Color = new SKColor(148, 163, 184), IsAntialias = true };

            // Вертикальная линейка абсолютных отметок (верх / низ)
            double zStep = (maxZ - minZ) > 12 ? 2.0 : 1.0;
            for (double zTick = minZ; zTick <= maxZ; zTick += zStep)
            {
                float y = ToScrY(zTick);
                canvas.DrawLine(padL, y, w - padR, y, gridLine);
                canvas.DrawText($"{zTick:F1} м", 6f, y + 3f, SKTextAlign.Left, axisFont, axisTxt);
            }

            // Горизонтальная линейка расстояний (шаг 5 или 10 м)
            double dStep = totalDist > 80 ? 10.0 : 5.0;
            for (double dTick = 0; dTick <= totalDist; dTick += dStep)
            {
                float x = ToScrX(dTick);
                canvas.DrawLine(x, padT, x, padT + plotH, gridLine);
                canvas.DrawText($"{dTick:F0}м", x, padT + plotH + 14f, SKTextAlign.Center, axisFont, axisTxt);
            }

            // Профиль земли и линия промерзания
            using var groundPaint = new SKPaint { Color = new SKColor(52, 211, 153), StrokeWidth = 2.6f, Style = SKPaintStyle.Stroke, IsAntialias = true };
            using var frostPaint = new SKPaint { Color = new SKColor(96, 165, 250, 190), StrokeWidth = 1.4f, Style = SKPaintStyle.Stroke, PathEffect = SKPathEffect.CreateDash(new[] { 6f, 4f }, 0f) };
            using var gPath = new SKPath();
            using var fPath = new SKPath();

            for (int i = 0; i < groundProfile.Count; i++)
            {
                float sx = ToScrX(groundProfile[i].Dist);
                float sy = ToScrY(groundProfile[i].Z);
                float fy = ToScrY(groundProfile[i].Z - _project.FrostDepthMeters);
                if (i == 0) { gPath.MoveTo(sx, sy); fPath.MoveTo(sx, fy); }
                else { gPath.LineTo(sx, sy); fPath.LineTo(sx, fy); }
            }
            canvas.DrawPath(gPath, groundPaint);
            canvas.DrawPath(fPath, frostPaint);

            // Пересекаемые трубы: отметка верха (ОВТ), низа/лотка (ОНТ) и расстояния между сетями
            var hiddenLayers = new HashSet<string>(_project.LayerStates.Where(l => !l.IsVisible).Select(l => l.LayerName));
            var crossedPipes = new List<(double Dist, double ZGround, double ZTop, double ZBottom, double DiamM, CadPolylineEntity Ent)>();

            foreach (var ent in _project.CadEntities.Where(x => x.IsEngineeringNetwork && !hiddenLayers.Contains(x.LayerName) && !x.LayerName.StartsWith("[Планшет_Адм]")))
            {
                for (int i = 0; i < ent.Points.Count - 1; i++)
                {
                    if (TrySegmentIntersection(pA, pB, ent.Points[i], ent.Points[i + 1], out var hit, out double tSection))
                    {
                        double distAlong = tSection * totalDist;
                        double zGround = SampleTerrainGridZ(hit.X, hit.Y);
                        double depth = GetEntityDepthMeters(ent);
                        double diamM = (ent.DiameterMm > 0 ? ent.DiameterMm : 200.0) / 1000.0;
                        double zBottom = zGround - depth;
                        double zTop = zBottom + diamM;
                        crossedPipes.Add((distAlong, zGround, zTop, zBottom, diamM, ent));
                    }
                }
            }

            crossedPipes = crossedPipes.OrderBy(p => p.Dist).ToList();
            using var lblFont = new SKFont(SKTypeface.Default, 10.5f);
            using var lblTxt = new SKPaint { Color = SKColors.White, IsAntialias = true };
            using var dimLine = new SKPaint { Color = new SKColor(250, 204, 21), StrokeWidth = 1.2f, Style = SKPaintStyle.Stroke };

            for (int i = 0; i < crossedPipes.Count; i++)
            {
                var p = crossedPipes[i];
                float cx = ToScrX(p.Dist);
                float cyMid = ToScrY((p.ZTop + p.ZBottom) * 0.5);
                float rPx = Math.Clamp((float)(p.DiamM * 0.5 * (plotH / Math.Max(1.0, maxZ - minZ))), 4.5f, 15f);

                using var pipeFill = new SKPaint { Color = GetPdfStandardNetworkColor(p.Ent), Style = SKPaintStyle.Fill, IsAntialias = true };
                canvas.DrawCircle(cx, cyMid, rPx, pipeFill);

                // Выноска с отметками верха (ОВТ) и низа/лотка (ОНТ)
                float labelY = padT + 14f + (i % 3) * 26f;
                canvas.DrawLine(cx, cyMid - rPx, cx, labelY, dimLine);
                string shortName = p.Ent.NetworkType.Split(' ').First();
                string diamStr = p.Ent.DiameterMm > 0 ? $" Ø{p.Ent.DiameterMm}" : "";
                canvas.DrawText($"{shortName}{diamStr} | Верх:{p.ZTop:F2} Низ:{p.ZBottom:F2}", cx + 3f, labelY, SKTextAlign.Left, lblFont, lblTxt);

                // Расстояние между соседними трубами по горизонтали
                if (i > 0)
                {
                    var prev = crossedPipes[i - 1];
                    double gapM = p.Dist - prev.Dist;
                    float xPrev = ToScrX(prev.Dist);
                    float yDim = ToScrY(Math.Min(prev.ZBottom, p.ZBottom)) + 16f;
                    canvas.DrawLine(xPrev, yDim, cx, yDim, dimLine);
                    canvas.DrawText($"{gapM:F2} м", (xPrev + cx) * 0.5f, yDim - 3f, SKTextAlign.Center, axisFont, dimLine);
                }
            }

            canvas.DrawText($"Разрез: {totalDist:F1} м | Промерзание: {_project.FrostDepthMeters:F2} м | Пересечено сетей: {crossedPipes.Count}", padL, h - 6f, SKTextAlign.Left, lblFont, lblTxt);
        }

        private static bool IsBuildingLayerOrEntity(CadPolylineEntity ent)
        {
            string l = ent.LayerName.ToLowerInvariant();
            if (l.Contains("парков") || l.Contains("размет") || l.Contains("машин") || l.Contains("границ") || l.Contains("зоуит") || l.Contains("отступ"))
                return false;
            return ent.NetworkType == "Здания и сооружения" || l.Contains("здан") || l.Contains("дом") || l.Contains("строен") || l.Contains("сооруж");
        }

        private void Draw3DBuildingVolume(SKCanvas canvas, CadPolylineEntity ent, double heightMeters)
        {
            if (ent.Points.Count < 4) return;
            if (Hypot2D(ent.Points.First().X - ent.Points.Last().X, ent.Points.First().Y - ent.Points.Last().Y) > 2.0)
                return;

            double minX = ent.Points.Min(p => p.X), maxX = ent.Points.Max(p => p.X);
            double minY = ent.Points.Min(p => p.Y), maxY = ent.Points.Max(p => p.Y);
            if ((maxX - minX) > 120.0 || (maxY - minY) > 120.0 || (maxX - minX) < 3.0 || (maxY - minY) < 3.0)
                return;

            double baseZ = ent.Points.Average(p => SampleTerrainGridZ(p.X, p.Y) - _baseElevationZ);
            double zScale = Math.Max(1.0, _project.VerticalExaggeration3D);
            double effectiveHeight = heightMeters / Math.Sqrt(zScale);

            byte a = _buildingAlpha3D;
            bool isCad = _palette3D == "Cad";
            bool isSelected = ent == _selectedEntity;
            using var wallLight = new SKPaint { Color = isSelected ? new SKColor(96, 165, 250, a) : (isCad ? new SKColor(148, 163, 184, (byte)(a * 0.45)) : new SKColor(160, 174, 192, a)), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var wallDark = new SKPaint { Color = isSelected ? new SKColor(59, 130, 246, a) : (isCad ? new SKColor(100, 116, 139, (byte)(a * 0.45)) : new SKColor(100, 116, 139, a)), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var roofFill = new SKPaint { Color = isSelected ? new SKColor(147, 197, 253, a) : (isCad ? new SKColor(203, 213, 225, (byte)(a * 0.6)) : new SKColor(226, 232, 240, a)), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var edgePaint = new SKPaint { Color = isSelected ? SKColors.White : new SKColor(30, 41, 59, 230), StrokeWidth = isSelected ? 2.0f : 1.1f, Style = SKPaintStyle.Stroke, IsAntialias = true };

            var fullHitPath = new SKPath { FillType = SKPathFillType.Winding };
            using var roofPath = new SKPath();
            for (int i = 0; i < ent.Points.Count; i++)
            {
                var b0 = WorldToScreen(ent.Points[i].X, ent.Points[i].Y, baseZ);
                var t0 = WorldToScreen(ent.Points[i].X, ent.Points[i].Y, baseZ + effectiveHeight);
                if (i == 0) roofPath.MoveTo(t0.SX, t0.SY);
                else roofPath.LineTo(t0.SX, t0.SY);
                if (i < ent.Points.Count - 1)
                {
                    var b1 = WorldToScreen(ent.Points[i + 1].X, ent.Points[i + 1].Y, baseZ);
                    var t1 = WorldToScreen(ent.Points[i + 1].X, ent.Points[i + 1].Y, baseZ + effectiveHeight);
                    using var face = new SKPath();
                    face.MoveTo(b0.SX, b0.SY); face.LineTo(b1.SX, b1.SY); face.LineTo(t1.SX, t1.SY); face.LineTo(t0.SX, t0.SY); face.Close();
                    canvas.DrawPath(face, i % 2 == 0 ? wallLight : wallDark);
                    canvas.DrawPath(face, edgePaint);
                    fullHitPath.AddPath(face);
                }
            }
            roofPath.Close();
            canvas.DrawPath(roofPath, roofFill);
            canvas.DrawPath(roofPath, edgePaint);
            fullHitPath.AddPath(roofPath);
            _building3DHitAreas.Add((ent, fullHitPath));
        }
        /// <summary>
        /// Открывает снимок/кадр в нашем просмотрщике (со стрелками по кадрам выезда), без внешних программ.
        /// </summary>
        /// <summary>Реальная дата съёмки из EXIF (через WPF BitmapMetadata), иначе — из файла/индекса.</summary>
        private static DateTime ReadExifOrFileDateUtc(string path, DateTime fallbackUtc)
        {
            try
            {
                var frame = System.Windows.Media.Imaging.BitmapFrame.Create(
                    new Uri(path, UriKind.Absolute),
                    System.Windows.Media.Imaging.BitmapCreateOptions.DelayCreation,
                    System.Windows.Media.Imaging.BitmapCacheOption.None);

                if (frame.Metadata is System.Windows.Media.Imaging.BitmapMetadata meta)
                {
                    object? raw = meta.GetQuery("/app1/ifd/exif/{ushort=36867}")
                                  ?? meta.GetQuery("/app1/ifd/{ushort=306}");

                    if (raw is string s && DateTime.TryParseExact(s.Trim('\0', ' '),
                            new[] { "yyyy:MM:dd HH:mm:ss", "yyyy-MM-dd HH:mm:ss" },
                            CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt))
                        return dt.ToUniversalTime();
                }
            }
            catch { }

            return fallbackUtc > DateTime.MinValue ? fallbackUtc : File.GetLastWriteTimeUtc(path);
        }

        private void OpenMediaInBuiltInViewer(FieldMediaItem clickedItem)
        {
            string folder = Path.GetDirectoryName(clickedItem.FilePath) ?? string.Empty;

            var rawItems = FieldMediaEngine.AllLoadedMedia
                .Where(m => string.Equals(Path.GetDirectoryName(m.FilePath), folder, StringComparison.OrdinalIgnoreCase)
                            && File.Exists(m.FilePath))
                .ToList();

            if (rawItems.All(x => !string.Equals(x.FilePath, clickedItem.FilePath, StringComparison.OrdinalIgnoreCase))
                && File.Exists(clickedItem.FilePath))
                rawItems.Add(clickedItem);

            // Строгая дедупликация по пути + реальная дата съёмки из EXIF
            var batch = rawItems
                .GroupBy(m => m.FilePath, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .Select(m =>
                {
                    DateTime realUtc = ReadExifOrFileDateUtc(m.FilePath, m.CapturedAt);
                    m.CapturedAt = realUtc;

                    double e = m.MskX + FieldMediaEngine.GpsOffsetMsk25.ShiftE;
                    double n = m.MskY + FieldMediaEngine.GpsOffsetMsk25.ShiftN;

                    return new GroundPanoramaFrame
                    {
                        FilePath = m.FilePath,
                        FileName = Path.GetFileName(m.FilePath),
                        StationText = $"E={e:F0}, N={n:F0}",
                        CapturedAtUtc = realUtc,
                        MskE = e,
                        MskN = n,
                        PoseHeadingDeg = m.HeadingDeg,
                        IsEquirectangular360 = false,
                        CameraModel = m.MediaType == "БПЛА" ? "БПЛА / Дрон" : "Полевая съёмка"
                    };
                })
                .OrderBy(f => f.CapturedAtUtc)
                .ThenBy(f => f.FileName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (batch.Count == 0) return;

            var startFrame = batch.FirstOrDefault(f =>
                string.Equals(f.FilePath, clickedItem.FilePath, StringComparison.OrdinalIgnoreCase)) ?? batch[0];

            FieldMediaEngine.SetActiveMediaSelection(startFrame.FilePath, startFrame.CapturedAtUtc);
            CadCanvas.InvalidateVisual();

            GroundMediaEngine.OpenViewerWindow(this, _project, batch, startFrame, () =>
            {
                Dispatcher.BeginInvoke(() => CadCanvas.InvalidateVisual());
            });
        }

        private void SelectEntityAtScreenPoint(float sx, float sy)
        {
            // 1. В 3D проверяем попадание в любой фасад/крышу здания (и строгий ограничивающий прямоугольник + полигон) — не пробивает в парковку!
            if (_project.Is3DViewMode)
            {
                for (int i = _building3DHitAreas.Count - 1; i >= 0; i--)
                {
                    var hit = _building3DHitAreas[i];
                    if (hit.HitPath.Bounds.Contains(sx, sy) && hit.HitPath.Contains(sx, sy))
                    {
                        _selectedEntity = hit.Building;
                        ShowEntityBanner(_selectedEntity);
                        CadCanvas.InvalidateVisual();
                        return;
                    }
                }
            }
            // 2. Клик по маркеру панорамы 360° — сразу открываем сферический просмотрщик на этом пикете
            var hitPano = GroundMediaEngine.HitTestPanoramaAtScreen(
                sx, sy,
                _project.Is3DViewMode,
                (wx, wy) => SampleTerrainGridZ(wx, wy),
                _baseElevationZ,
                (wx, wy, wz) => WorldToScreen(wx, wy, wz));
            if (hitPano != null)
            {
                TxtStatus.Text = $"Панорама 360°: {hitPano.StationText} ({hitPano.FileName})";
                GroundMediaEngine.OpenViewerWindow(this, _project, hitPano, () =>
                {
                    RefreshAllViews();
                    CadCanvas.InvalidateVisual();
                });
                return;
            }

            // 2b. Клик по коричневому маркеру колодца — паспорт ревизии колодца
            foreach (var wv in FieldMediaEngine.LoadedWellVideos)
            {
                double wx = wv.MskX + FieldMediaEngine.GpsOffsetMsk25.ShiftE;
                double wy = wv.MskY + FieldMediaEngine.GpsOffsetMsk25.ShiftN;
                double wz = _project.Is3DViewMode ? (SampleTerrainGridZ(wx, wy) - _baseElevationZ + 1.0) : 0;
                var wsp = WorldToScreen(wx, wy, wz);
                if (Hypot2D(sx - wsp.SX, sy - wsp.SY) <= 10.0)
                {
                    double groundZ = SampleTerrainGridZ(wx, wy);
                    var inspector = new ExpertNormCAD.Engines.WellRevisionInspectorWindow(_project, wv, groundZ, () =>
                    {
                        RefreshAllViews();
                        CadCanvas.InvalidateVisual();
                    })
                    { Owner = this };
                    inspector.Show();
                    return;
                }
            }

            // 3. Единый поиск фото/панорамы по клику (FieldMediaEngine + GroundMediaEngine)
            var (clickShiftE, clickShiftN) = FieldMediaEngine.GpsOffsetMsk25;
            FieldMediaItem? hitField = null;
            double bestDistPx = 14.0;

            foreach (var m in FieldMediaEngine.LoadedMedia)
            {
                if (!FieldMediaEngine.IsMediaFolderEnabled(m.FilePath)) continue;
                double mx = m.MskX + clickShiftE;
                double my = m.MskY + clickShiftN;
                double mz = _project.Is3DViewMode ? (SampleTerrainGridZ(mx, my) - _baseElevationZ + (m.MediaType == "БПЛА" ? 18.0 : 1.5)) : 0;

                var sp = WorldToScreen(mx, my, mz);
                double d = Math.Sqrt(Math.Pow(sx - sp.SX, 2) + Math.Pow(sy - sp.SY, 2));

                if (d < bestDistPx)
                {
                    bestDistPx = d;
                    hitField = m;
                }
            }

            GroundPanoramaFrame? hitPanoClick = null;
            foreach (var p in GroundMediaEngine.Panoramas)
            {
                if (!p.HasCoordinates) continue;
                double mz = _project.Is3DViewMode ? (SampleTerrainGridZ(p.MskE, p.MskN) - _baseElevationZ + 1.5) : 0;
                var sp = WorldToScreen(p.MskE, p.MskN, mz);
                double d = Math.Sqrt(Math.Pow(sx - sp.SX, 2) + Math.Pow(sy - sp.SY, 2));

                if (d < bestDistPx)
                {
                    bestDistPx = d;
                    hitPanoClick = p;
                    hitField = null;
                }
            }

            if (hitPano != null)
            {
                hitField = new FieldMediaItem
                {
                    FilePath = hitPano.FilePath,
                    FileName = hitPano.FileName,
                    CapturedAt = hitPano.CapturedAtUtc,
                    MskX = hitPano.MskE - clickShiftE,
                    MskY = hitPano.MskN - clickShiftN,
                    HeadingDeg = hitPano.PoseHeadingDeg,
                    MediaType = "GoPro"
                };
            }

            if (hitField != null)
            {
                if (!File.Exists(hitField.FilePath))
                {
                    MessageBox.Show(
                        $"Файл снимка не найден на диске (возможно, съёмный диск отключён):\n{hitField.FilePath}",
                        "Файл не найден", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                // Ctrl + клик — сразу внешняя программа
                if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
                {
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(hitField.FilePath) { UseShellExecute = true }); } catch { }
                    return;
                }

                FieldMediaEngine.SetActiveMediaSelection(hitField.FilePath, hitField.CapturedAt);
                TxtStatus.Text = $"Открываю фото: {hitField.FileName}";
                OpenMediaInBuiltInViewer(hitField);
                return;
            }
            var hiddenLayers = new HashSet<string>(_project.LayerStates.Where(l => !l.IsVisible).Select(l => l.LayerName));

            bool showAdminTabletsForHitTest = ChkShowAdminTablets?.IsChecked == true;
            var visibleEntities = _project.CadEntities
                .Where(e => e.IsVisible && !hiddenLayers.Contains(e.LayerName) &&
                    (!e.LayerName.StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase) ||
                     showAdminTabletsForHitTest))
                .ToList();
            // Сначала варианты трассы: иначе клик цепляет старую ось/сеть и «Применить» не срабатывает
            var variantHit = FindClosestEntity(visibleEntities.Where(e => _variantMap.ContainsKey(e)), sx, sy, 16.0);
            _selectedEntity = variantHit
                ?? FindClosestEntity(visibleEntities.Where(e => e.IsEngineeringNetwork), sx, sy, 14.0)
                ?? FindClosestEntity(visibleEntities.Where(e => !e.IsEngineeringNetwork), sx, sy, 10.0);
            if (_selectedEntity != null && _selectedEntity.Points.Count > 0)
            {
                double cx = _selectedEntity.Points.Average(p => GetDisplayCoordinates(_selectedEntity.LayerName, p.X, p.Y).X);
                double cy = _selectedEntity.Points.Average(p => GetDisplayCoordinates(_selectedEntity.LayerName, p.X, p.Y).Y);
                double cz = _project.Is3DViewMode ? (SampleTerrainGridZ(cx, cy) - _baseElevationZ) : 0.0;
                FocusOrbitPivotOnWorld(cx, cy, cz);
                ShowEntityBanner(_selectedEntity);
            }
            else if (_selectedEntity != null) ShowEntityBanner(_selectedEntity);
            else SelectionInfoBanner.Visibility = Visibility.Collapsed;
            CadCanvas.InvalidateVisual();
            RoadProfileCanvas?.InvalidateVisual();
        }
        private static bool TrySegmentIntersection((double X, double Y) a1, (double X, double Y) a2, (double X, double Y) b1, (double X, double Y) b2, out (double X, double Y) hit, out double tA)
        {
            hit = (0, 0); tA = 0;
            double d = (a2.X - a1.X) * (b2.Y - b1.Y) - (a2.Y - a1.Y) * (b2.X - b1.X);
            if (Math.Abs(d) < 1e-9) return false;
            double u = ((b1.X - a1.X) * (b2.Y - b1.Y) - (b1.Y - a1.Y) * (b2.X - b1.X)) / d;
            double v = ((b1.X - a1.X) * (a2.Y - a1.Y) - (b1.Y - a1.Y) * (a2.X - a1.X)) / d;
            if (u >= 0.0 && u <= 1.0 && v >= 0.0 && v <= 1.0)
            {
                tA = u;
                hit = (a1.X + u * (a2.X - a1.X), a1.Y + u * (a2.Y - a1.Y));
                return true;
            }
            return false;
        }

        private void BtnCloseBanner_Click(object sender, RoutedEventArgs e) => SelectionInfoBanner.Visibility = Visibility.Collapsed;

        private void BtnLetterForSelected_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedEntity == null || !_selectedEntity.IsEngineeringNetwork) return;
            double length = 0;
            for (int i = 0; i < _selectedEntity.Points.Count - 1; i++)
                length += Hypot2D(_selectedEntity.Points[i + 1].X - _selectedEntity.Points[i].X, _selectedEntity.Points[i + 1].Y - _selectedEntity.Points[i].Y);

            SaveLetterDialog(new BalanceHolderRequirement
            {
                OrganizationName = _selectedEntity.BalanceHolder,
                FacilityName = $"{_selectedEntity.NetworkType} — слой «{_selectedEntity.LayerName}» ({length:F1} м)",
                DocumentNumberAndDate = "По результатам CAD-аудита ExpertNormCAD",
                RequestedMethod = _selectedEntity.NetworkType,
                RequirementSummary = $"Переустройство сети ({_selectedEntity.NetworkType}) с переходом 90° по ГОСТ",
                EstimatedLengthM = Math.Max(10.0, length)
            });
        }

        private void SaveLetterDialog(BalanceHolderRequirement req)
        {
            var dlg = new SaveFileDialog
            {
                Title = "Сохранить официальное письмо-ответ (.docx)",
                Filter = "Документ Word (*.docx)|*.docx",
                FileName = $"Письмо_ответ_{req.OrganizationName.Replace('«', '_').Replace('»', '_').Replace(' ', '_')}.docx"
            };
            if (dlg.ShowDialog() == true)
            {
                RelocationAndLetterEngine.GenerateBalanceHolderResponseDocx(dlg.FileName, _project, req, _normDb);
                TxtStatus.Text = $"Письмо-ответ сохранено: {dlg.FileName}";
            }
        }

        private void BtnFilterHolder_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string tag)
            {
                _activeHolderFilter = tag;
                _auditPageIndex = 0;
                ApplyAuditFilter();
            }
        }

        private void BtnCardAction_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not AuditIssueAndImprovement item) return;
            if (item.ActionCode == "DRAW_ROUTE_90") BtnOptimize90_Click(sender, e);
            else if (item.ActionCode == "GEN_LETTER")
                SaveLetterDialog(_project.BalanceHolders.FirstOrDefault() ?? new BalanceHolderRequirement { OrganizationName = item.BalanceHolderTag, FacilityName = item.Location, RequirementSummary = item.ProblemDescription, EstimatedLengthM = 100 });
            else if (item.ActionCode == "LOAD_FILE") BtnLoadFiles_Click(sender, e);
            else { item.IsApplied = true; TxtStatus.Text = $"Решение принято: {item.Location}"; }
        }

        private void LstAudit_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LstAudit.SelectedItem is not AuditIssueAndImprovement selected) return;
            TxtStatus.Text = $"Узел: {selected.Location} | {selected.NormativeReference}";
            if (selected.HasCoordinates && CadCanvas.ActualWidth > 0 && CadCanvas.ActualHeight > 0)
            {
                MainTabs.SelectedIndex = 0;
                _highlightedTargetPoint = (selected.TargetX, selected.TargetY);
                var (sx, sy) = GetDpiScale();
                _zoom = Math.Max(_zoom, 6.0f);
                _panX = (float)(CadCanvas.ActualWidth * sx * 0.5 - selected.TargetX * _zoom);
                _panY = (float)(CadCanvas.ActualHeight * sy * 0.5 + selected.TargetY * _zoom);
                CadCanvas.InvalidateVisual();
            }
            else if (!string.IsNullOrWhiteSpace(selected.SourceFileName))
            {
                var sec = _project.ReportSections.FirstOrDefault(s => s.SourceFile == selected.SourceFileName && (selected.SourcePageNumber <= 0 || s.PageOrSectionNumber == selected.SourcePageNumber));
                TxtDocViewerHeader.Text = $"Документ: {selected.SourceFileName} (стр. {selected.SourcePageNumber})";
                TxtDocViewerBody.Text = sec != null ? $"{selected.DocumentExcerpt}\n\n{sec.RawText}" : selected.DocumentExcerpt;
                MainTabs.SelectedItem = TabDocumentViewer;
            }
        }

        private void BtnExportDxf_Click(object sender, RoutedEventArgs e)
        {
            if (LicenseManager.IsLicenseSystemProvisioned && !LicenseManager.IsActivated) { LicenseManager.ShowActivationDialog(this); UpdateLicenseBadge(); return; }
            var dlg = new SaveFileDialog { Title = "Сохранить чертёж DXF", Filter = "AutoCAD DXF (*.dxf)|*.dxf", FileName = "План_ExpertNormCAD.dxf" };
            if (dlg.ShowDialog() == true) { GostNetworkRouter.ExportOptimizedRoutesToDxf(dlg.FileName, _project); TxtStatus.Text = $"Экспортировано: {dlg.FileName}"; }
        }

        private static bool IsLocalPaperSpaceEntity(CadPolylineEntity ent)
        {
            if (ent.Points.Count == 0) return true;
            return ent.Points.All(p => Math.Abs(p.X) < 10000.0 && Math.Abs(p.Y) < 10000.0);
        }





        private async void BtnDockedBlockSelect_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string tag) return;

            if (tag == "TABLETS")
            {
                foreach (var lyr in _project.LayerStates)
                    lyr.IsVisible = lyr.LayerName.Contains("Планшет", StringComparison.OrdinalIgnoreCase) ||
                                    lyr.LayerName.Contains("Tablet", StringComparison.OrdinalIgnoreCase) ||
                                    lyr.LayerName.Contains("ГОСТ", StringComparison.OrdinalIgnoreCase);

                CadCanvas?.InvalidateVisual();
                TxtStatus.Text = "Фильтр схемы: показаны ТОЛЬКО дежурные планшеты.";
                return;
            }

            if (btn.Parent is Panel parentPanel)
            {
                foreach (var child in parentPanel.Children.OfType<Button>())
                    child.Style = (Style)FindResource(child == btn ? "PrimaryButton" : "ModernButton");
            }

            if (_project.CadEntities.Count == 0)
            {
                string? knownFolder = _project.LoadedFolderPaths.FirstOrDefault(Directory.Exists);
                if (!string.IsNullOrEmpty(knownFolder))
                    await RunImportWithProgressAsync(null, knownFolder);
                else
                {
                    BtnLoadFolder_Click(sender, e);
                    return;
                }
            }

            if (_project.CadEntities.Count == 0)
            {
                TxtStatus.Text = "В выбранной папке не найдены чертежи DWG/DXF.";
                return;
            }

            // Отсекаем бумажные листы деталей/узлов (0..500), если есть координаты МСК-25
            bool hasMskCoords = _project.CadEntities.Any(en => !IsLocalPaperSpaceEntity(en));
            if (hasMskCoords)
            {
                int purged = _project.CadEntities.RemoveAll(IsLocalPaperSpaceEntity);
                if (purged > 0)
                    _project.RebuildLayerStatesFromEntities();
            }

            var matchingFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var sf in _project.SourceFiles)
            {
                string fn = sf.FileName.ToLowerInvariant();
                if (fn.Contains("узел") || fn.Contains("узлы") || fn.Contains("детал") ||
                    fn.Contains("разрез") || fn.Contains("сечен") || fn.Contains("специф") ||
                    fn.Contains("ведомост") || fn.Contains("титул") || fn.Contains("облож"))
                    continue;

                bool match = tag switch
                {
                    "ALL" => true,
                    "GENPLAN" => fn.Contains("гп") || fn.Contains("топо") || fn.Contains("планшет") || fn.Contains("ситуац") || fn.Contains("съем") || fn.Contains("съём"),
                    "BRIDGE" => fn.Contains("мост") || fn.Contains("ро5") || fn.Contains("исс") || fn.Contains("опор"),
                    "ROAD" => System.Text.RegularExpressions.Regex.IsMatch(fn, @"(?<![а-яa-z])(?:ткр\.ад\d*|ад1|ад2|дорог\w*)(?![а-яa-z])"),
                    "HYDRO" => fn.Contains("ливн") || fn.Contains("к2") || fn.Contains("водоотв") || fn.Contains("труб") || fn.Contains("игми") || fn.Contains("ткр.лк"),
                    "NETS" => System.Text.RegularExpressions.Regex.IsMatch(fn, @"(?<![а-яa-z])(?:тс\d*|эс\d*|сс\d*|нвк|эко|сети)(?![а-яa-z])"),
                    "DEMO" => fn.Contains("демонт") || fn.Contains("снос") ||
                              System.Text.RegularExpressions.Regex.IsMatch(fn, @"(?<![а-яa-z])(?:пос\d*|одд\d*)(?![а-яa-z])") ||
                              fn.Contains("городок") || fn.Contains("защит") || fn.Contains("отвод"),
                    _ => true
                };
                if (match) matchingFileNames.Add(sf.FileName);
            }

            // Быстрый словарь слоёв, относящихся к файлам выбранного раздела
            var layersFromMatchingFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (tag != "ALL" && matchingFileNames.Count > 0)
            {
                foreach (var en in _project.CadEntities)
                {
                    if (!string.IsNullOrEmpty(en.SourceFileName) && matchingFileNames.Contains(en.SourceFileName))
                        layersFromMatchingFiles.Add(en.LayerName);
                }
            }

            foreach (var ls in _project.LayerStates)
            {
                string l = ls.LayerName.ToLowerInvariant();
                string n = ls.NetworkType.ToLowerInvariant();

                bool byLayer = tag switch
                {
                    "ALL" => true,
                    "GENPLAN" => n.Contains("рельеф") || l.Contains("гориз") || l.Contains("границ") || l.Contains("отметк") || l.Contains("съёмк") || l.Contains("съемк") || l.Contains("здан") || l.Contains("дом"),
                    "BRIDGE" => l.Contains("мост") || l.Contains("опор") || l.Contains("сва") || l.Contains("пролет") || l.Contains("пролёт") ||
                                l.Contains("бнс") || l.Contains("ростверк") || l.Contains("балк") || l.Contains("усто") || l.Contains("шкафн") ||
                                l.Contains("насадк") || l.Contains("ригел") || l.Contains("конус") || l.Contains("конструкц") || l.Contains("жб") ||
                                l.Contains("ось") || l.Contains("оси") || n.Contains("здания"),
                    "ROAD" => n.Contains("дорог") || l.Contains("дорог") || l.Contains("ось") || l.Contains("кромк") || l.Contains("обочин") ||
                              l.Contains("проезж") || l.Contains("покрыт") || l.Contains("асфальт") || l.Contains("бордюр") || l.Contains("борт") ||
                              l.Contains("тротуар") || l.Contains("бровк") || l.Contains("кювет") || l.Contains("разметк") || l.Contains("знак") ||
                              l.Contains("пк") || l.Contains("пикет") || l.Contains("трасс") || l.StartsWith("пр_"),
                    "HYDRO" => n.Contains("ливнев") || l.Contains("ливн") || l.Contains("к2") || l.Contains("русл") || l.Contains("вод") || l.Contains("лоток") || l.Contains("труб"),
                    "NETS" => n.Contains("водопровод") || n.Contains("канализация") || l.Contains("тепло") || l.Contains("электро") || l.Contains("связи") || l.Contains("кабел") || l.Contains("в1") || l.Contains("к1"),
                    "DEMO" => ls.WorkStatus == EngineeringWorkStatus.Dismantled || l.Contains("демонт") || l.Contains("снос") || l.Contains("пос") || l.Contains("одд") || l.Contains("городок"),
                    _ => true
                };

                ls.IsVisible = byLayer || layersFromMatchingFiles.Contains(ls.LayerName);
            }

            int visLayers = _project.LayerStates.Count(x => x.IsVisible);
            if (visLayers == 0)
            {
                foreach (var ls in _project.LayerStates) ls.IsVisible = true;
                visLayers = _project.LayerStates.Count;
            }

            _project.Is3DViewMode = true;
            if (BtnToggle3D != null) BtnToggle3D.Content = "3D: ВКЛ";
            if (Toolbar3D != null) Toolbar3D.Visibility = Visibility.Visible;
            _yaw3D = 35.0;
            _pitch3D = 58.0;
            _hasCustomPivot = false;

            ComputeBaseElevationZ();
            FilterLayersList();
            CenterViewSmart();
            CadCanvas.InvalidateVisual();
            TxtStatus.Text = $"3D-блок схемы: {btn.Content} (видимых слоёв: {visLayers} из {_project.LayerStates.Count}).";
        }

        private static (double MinX, double MinY, double MaxX, double MaxY, bool Valid) ComputeDenseCoreBounds(IReadOnlyList<(double X, double Y)> pts)
        {
            // Берём все ненулевые геодезические точки (> 50 км от нуля, отсекая бумажные листы 0..5000)
            var geoPts = pts
                .Where(p => !double.IsNaN(p.X) && !double.IsNaN(p.Y) &&
                            Math.Abs(p.X) >= 50_000.0 && Math.Abs(p.Y) >= 50_000.0 &&
                            Math.Abs(p.X) < 10_000_000.0 && Math.Abs(p.Y) < 10_000_000.0)
                .ToList();

            var validPts = geoPts.Count >= 2
                ? geoPts
                : pts.Where(p => !double.IsNaN(p.X) && !double.IsNaN(p.Y) &&
                                 (Math.Abs(p.X) > 1.0 || Math.Abs(p.Y) > 1.0))
                     .ToList();

            if (validPts.Count < 2)
                return (0, 0, 0, 0, false);

            // Универсальный поиск доминирующей 100-км зоны МСК (работает в любом регионе РФ без жёстких координат)
            var dominantSector = validPts
                .GroupBy(p => ((long)Math.Floor(p.X / 100_000.0), (long)Math.Floor(p.Y / 100_000.0)))
                .OrderByDescending(g => g.Count())
                .First()
                .ToList();

            var sx = dominantSector.Select(p => p.X).OrderBy(x => x).ToList();
            var sy = dominantSector.Select(p => p.Y).OrderBy(y => y).ToList();

            double medX = sx[sx.Count / 2];
            double medY = sy[sy.Count / 2];

            var corePts = dominantSector
                .Where(p => Math.Abs(p.X - medX) <= 8000.0 && Math.Abs(p.Y - medY) <= 8000.0)
                .ToList();

            if (corePts.Count < 2)
                corePts = dominantSector;

            var cx = corePts.Select(p => p.X).OrderBy(x => x).ToList();
            var cy = corePts.Select(p => p.Y).OrderBy(y => y).ToList();

            double minX = cx[(int)(cx.Count * 0.01)];
            double maxX = cx[Math.Min(cx.Count - 1, (int)(cx.Count * 0.99))];
            double minY = cy[(int)(cy.Count * 0.01)];
            double maxY = cy[Math.Min(cy.Count - 1, (int)(cy.Count * 0.99))];

            return (minX, minY, maxX, maxY, true);
        }









        private void CenterViewSmart()
        {
            var visible = new HashSet<string>(_project.LayerStates.Where(l => l.IsVisible).Select(l => l.LayerName));
            var visiblePts = _project.CadEntities
                .Where(en => visible.Contains(en.LayerName))
                .SelectMany(en => en.Points)
                .ToList();

            var core = ComputeDenseCoreBounds(visiblePts);
            if (!core.Valid)
            {
                FitPlanToScreen(includeOrtho: false);
                return;
            }

            _sceneCenterX = (core.MinX + core.MaxX) * 0.5;
            _sceneCenterY = (core.MinY + core.MaxY) * 0.5;
            _hasCustomPivot = false;

            if (_project.Is3DViewMode)
            {
                var corners = new[]
                {
                    GeoAndRasterEngine.ProjectPoint3D(core.MinX, core.MinY, 0, _sceneCenterX, _sceneCenterY, _yaw3D, _pitch3D, _project.VerticalExaggeration3D),
                    GeoAndRasterEngine.ProjectPoint3D(core.MaxX, core.MinY, 0, _sceneCenterX, _sceneCenterY, _yaw3D, _pitch3D, _project.VerticalExaggeration3D),
                    GeoAndRasterEngine.ProjectPoint3D(core.MaxX, core.MaxY, 0, _sceneCenterX, _sceneCenterY, _yaw3D, _pitch3D, _project.VerticalExaggeration3D),
                    GeoAndRasterEngine.ProjectPoint3D(core.MinX, core.MaxY, 0, _sceneCenterX, _sceneCenterY, _yaw3D, _pitch3D, _project.VerticalExaggeration3D)
                };
                FitBoundsToScreen(
                    corners.Min(c => c.ProjX),
                    corners.Min(c => c.ProjY),
                    corners.Max(c => c.ProjX),
                    corners.Max(c => c.ProjY));
            }
            else
            {
                FitBoundsToScreen(core.MinX, core.MinY, core.MaxX, core.MaxY);
            }
        }







        private void BtnProjectBlocks_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Window
            {
                Title = "🗂 Диспетчер блоков объекта (изоляция разделов на чертеже)",
                Width = 520,
                Height = 470,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new SolidColorBrush(Color.FromRgb(20, 24, 31)),
                Foreground = Brushes.White
            };

            var sp = new StackPanel { Margin = new Thickness(16) };
            sp.Children.Add(new TextBlock
            {
                Text = "Выберите раздел, чтобы изолировать его на схеме (скрыть лишние из 800 файлов):",
                TextWrapping = TextWrapping.Wrap,
                Foreground = Brushes.LightSkyBlue,
                Margin = new Thickness(0, 0, 0, 12)
            });

            void AddBlockBtn(string title, Func<CadLayerState, bool> predicate)
            {
                var b = new Button
                {
                    Content = title,
                    Padding = new Thickness(12, 7, 12, 7),
                    Margin = new Thickness(0, 0, 0, 7),
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.SemiBold
                };
                b.Click += (_, _) =>
                {
                    foreach (var ls in _project.LayerStates)
                        ls.IsVisible = predicate(ls);
                    FilterLayersList();
                    MainTabs.SelectedItem = TabMapMain;
                    FitPlanToScreen(includeOrtho: false);
                    CadCanvas.InvalidateVisual();
                    TxtStatus.Text = $"Изолирован блок: {title}";
                    dlg.Close();
                };
                sp.Children.Add(b);
            }

            AddBlockBtn("👁 Показать ВСЕ слои проекта", _ => true);
            AddBlockBtn("1. 🗺 Генплан и топосъёмка (Рельеф / Границы)", l => l.NetworkType.Contains("Рельеф") || l.LayerName.Contains("гориз", StringComparison.OrdinalIgnoreCase));
            AddBlockBtn("2. 🌉 Мостовое сооружение и опоры (ПР_Мост / Здания)", l => l.LayerName.Contains("мост", StringComparison.OrdinalIgnoreCase) || l.NetworkType.Contains("Здания"));
            AddBlockBtn("3. 🛣 Автомобильная дорога и ОДД", l => l.NetworkType.Contains("дорог", StringComparison.OrdinalIgnoreCase) || l.LayerName.Contains("ПР_"));
            AddBlockBtn("4. 💧 Гидрология и ливневая канализация (К2)", l => l.NetworkType.Contains("Ливневая") || l.LayerName.Contains("ливн", StringComparison.OrdinalIgnoreCase));
            AddBlockBtn("5. 🔌 Переустройство сетей (В1, К1, ТС, ЭС, СС)", l => l.NetworkType.Contains("Водопровод") || l.NetworkType.Contains("Канализация") || l.NetworkType.Contains("Тепло") || l.NetworkType.Contains("Электро") || l.NetworkType.Contains("связи"));
            AddBlockBtn("6. 🚧 Демонтируемые объекты и сети", l => l.WorkStatus == EngineeringWorkStatus.Dismantled);

            dlg.Content = sp;
            dlg.ShowDialog();
        }

        private async void BtnExportDocx_Click(object sender, RoutedEventArgs e)
        {
            SyncProjectSettings();
            string? folder = _project.LoadedFolderPaths.FirstOrDefault(Directory.Exists)
                             ?? _project.SourceFiles.Select(f => Path.GetDirectoryName(f.FilePath)).FirstOrDefault(d => !string.IsNullOrEmpty(d) && Directory.Exists(d));

            if (!string.IsNullOrEmpty(folder))
            {
                StartBusy("Формирование единого отчёта со «Светофором»...", "Сверка томов ПД, расчётов, ПОС/ОДД и сетей...");
                var (harvest, audit) = await Task.Run(() =>
                {
                    // Сшивка сетей и осей — чтобы в ведомость попали цельные нити и корректные уклоны,
                    // даже если кнопку «Аудит» перед выгрузкой не нажимали.
                    UniversalFileImporter.StitchCadSegments(_project);

                    // Комплект уже загружен: берём тексты из памяти, без повторного OCR по 35 страниц
                    DossierHarvestResult h = (_project.SourceFiles.Count > 0 && _project.ReportSections.Count > 0)
                        ? BuildHarvestFromLoadedProject(_project, folder)
                        : DossierHarvesterEngine.HarvestFolder(folder, null, System.Threading.CancellationToken.None);

                    var a = TechnicalAuditEngine.RunFullTechnicalAudit(h, System.Threading.CancellationToken.None, _project);
                    return (h, a);
                });
                StopBusy();

                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmm");
                string docxPath = Path.Combine(folder, $"Сводный_отчет_Светофор_{stamp}.docx");
                string xlsxPath = Path.Combine(folder, $"Ведомость_исправлений_экспертиза_{stamp}.xlsx");
                string mdPath = Path.Combine(folder, $"Пакет_ПД_для_ИИ_{stamp}.md");

                if (string.IsNullOrWhiteSpace(harvest.MarkdownReport))
                    harvest.MarkdownReport = BuildFallbackPipelineMarkdown(harvest, audit);

                await File.WriteAllTextAsync(mdPath, harvest.MarkdownReport, System.Text.Encoding.UTF8);
                TechnicalAuditEngine.ExportToDocx(docxPath, audit, harvest);
                TechnicalAuditEngine.ExportToExcel(xlsxPath, audit, harvest);

                ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Отчёт",
                    $"Сформирован DOCX: {Path.GetFileName(docxPath)} | замечаний: {audit.Items.Count}");
                TxtStatus.Text = $"Сформирован единый отчёт со «Светофором»: {docxPath}";
                ExpertNormCAD.Core.UiSound.PlayDone();
                ShowRemediationWindow(harvest, audit, docxPath, xlsxPath, mdPath);
                return;
            }

            var dlg = new SaveFileDialog { Title = "Сохранить отчёт Word", Filter = "Word (*.docx)|*.docx", FileName = "Сводный_отчет_ExpertNormCAD.docx" };
            if (dlg.ShowDialog() == true)
            {
                ReportExportEngine.ExportUnifiedAuditReportToDocx(dlg.FileName, _project);
                TxtStatus.Text = $"Отчёт сохранён: {dlg.FileName}";
            }
        }

        private void BtnLicense_Click(object sender, RoutedEventArgs e) { LicenseManager.ShowActivationDialog(this); UpdateLicenseBadge(); }
        private void BtnFitView_Click(object sender, RoutedEventArgs e) { _highlightedTargetPoint = null; FitPlanToScreen(includeOrtho: true); CadCanvas.InvalidateVisual(); }

        private static bool IsTerrainOrReliefLayer(CadPolylineEntity ent)
        {
            if (ent.IsEngineeringNetwork) return false;
            string l = ent.LayerName.ToLowerInvariant();
            string t = ent.NetworkType.ToLowerInvariant();
            if (l.Contains("здан") || l.Contains("дом") || l.Contains("опор") || l.Contains("столб") || l.Contains("крыш") || l.Contains("планшет")) return false;
            return t.Contains("рельеф") || l.Contains("рельеф") || l.Contains("горизонт") || l.Contains("отметк") || l.Contains("пикет") || l.Contains("поверхн") || l.Contains("relief") || l.Contains("contour");
        }

        private static bool HasUsableEntityElevation(CadPolylineEntity ent, int idx)
        {
            if (idx < 0 || idx >= ent.PointZ.Count) return false;
            double z = ent.PointZ[idx];
            if (!double.IsFinite(z) || z >= 800.0) return false;
            if (z > 0.5) return true; // backward compatibility for older imported projects
            return z >= 0.0 && idx < ent.PointZIsExplicit.Count && ent.PointZIsExplicit[idx];
        }

        private void ComputeBaseElevationZ()
        {
            if (_projectSurfaceModel.DtmTin != null)
            {
                _baseElevationZ = _projectSurfaceModel.DtmTin.MedianZ;
                return;
            }
            if (_projectSurfaceModel.DtmRaster != null)
            {
                var values = _projectSurfaceModel.DtmRaster.Values.Cast<double>()
                    .Where(z => double.IsFinite(z) && z != _projectSurfaceModel.DtmRaster.NoDataValue)
                    .OrderBy(z => z).ToList();
                if (values.Count > 0)
                {
                    _baseElevationZ = values[values.Count / 2];
                    return;
                }
            }
            if (_terrainResult?.Surface != null)
            {
                _baseElevationZ = _terrainResult.Surface.MedianZ;
                return;
            }
            _terrainGrid.Clear();
            var rawPoints = new List<(double X, double Y, double Z)>();
            foreach (var ent in _project.CadEntities.ToArray())
            {
                if (!IsTerrainOrReliefLayer(ent)) continue;
                // The fallback terrain grid follows the same POINT-only rule as both TIN builders.
                if (ent.Points.Count != 1 || ent.PointZ.Count != 1) continue;
                for (int i = 0; i < ent.Points.Count && i < ent.PointZ.Count; i++)
                    if (HasUsableEntityElevation(ent, i)) rawPoints.Add((ent.Points[i].X, ent.Points[i].Y, ent.PointZ[i]));
            }
            if (rawPoints.Count == 0) { _baseElevationZ = 0.0; return; }
            var sortedZ = rawPoints.Select(p => p.Z).OrderBy(z => z).ToList();
            double minValidZ = sortedZ[(int)(sortedZ.Count * 0.01)];
            double maxValidZ = sortedZ[Math.Min(sortedZ.Count - 1, (int)(sortedZ.Count * 0.99))];
            _baseElevationZ = sortedZ[sortedZ.Count / 2];

            var cellBuckets = new Dictionary<(int GX, int GY), List<double>>();
            foreach (var p in rawPoints)
            {
                if (p.Z < minValidZ || p.Z > maxValidZ) continue;
                var key = ((int)Math.Floor(p.X / TerrainCellSize), (int)Math.Floor(p.Y / TerrainCellSize));
                if (!cellBuckets.TryGetValue(key, out var list)) { list = new List<double>(); cellBuckets[key] = list; }
                list.Add(p.Z);
            }
            foreach (var kv in cellBuckets) { kv.Value.Sort(); _terrainGrid[kv.Key] = kv.Value[kv.Value.Count / 2]; }
        }

        /// <summary>Strict height lookup for 2D-to-3D draping: never invents a fallback elevation.</summary>
        private bool TrySampleDrapeGroundZ(double wx, double wy, out double z)
        {
            if (_projectSurfaceModel.TrySampleGroundZ(wx, wy, out z)) return true;
            if (_terrainResult?.Surface != null && _terrainResult.Surface.TrySampleZ(wx, wy, out z)) return true;
            z = double.NaN;
            return false;
        }

        private double SampleTerrainGridZ(double wx, double wy)
        {
            // Prefer exact piecewise-planar interpolation from the classified-ground TIN.
            // Outside its triangulated footprint, retain the raster and legacy fallbacks.
            if (_projectSurfaceModel.TrySampleGroundZ(wx, wy, out double projectGroundZ))
                return projectGroundZ;
            if (_terrainResult?.Surface != null && _terrainResult.Surface.TrySampleZ(wx, wy, out double legacyTinZ))
                return legacyTinZ;
            if (_terrainGrid.Count == 0) return _baseElevationZ;
            double fx = wx / TerrainCellSize - 0.5, fy = wy / TerrainCellSize - 0.5;
            int gx0 = (int)Math.Floor(fx), gy0 = (int)Math.Floor(fy);
            double tx = Math.Clamp(fx - gx0, 0.0, 1.0), ty = Math.Clamp(fy - gy0, 0.0, 1.0);
            double z00 = GetCellOrNearestZ(gx0, gy0), z10 = GetCellOrNearestZ(gx0 + 1, gy0);
            double z01 = GetCellOrNearestZ(gx0, gy0 + 1), z11 = GetCellOrNearestZ(gx0 + 1, gy0 + 1);
            return (z00 * (1.0 - tx) + z10 * tx) * (1.0 - ty) + (z01 * (1.0 - tx) + z11 * tx) * ty;
        }

        private double GetCellOrNearestZ(int gx, int gy)
        {
            if (_terrainGrid.TryGetValue((gx, gy), out double exact)) return exact;
            for (int r = 1; r <= 6; r++)
            {
                double sum = 0; int count = 0;
                for (int dx = -r; dx <= r; dx++)
                    for (int dy = -r; dy <= r; dy++)
                        if ((Math.Abs(dx) == r || Math.Abs(dy) == r) && _terrainGrid.TryGetValue((gx + dx, gy + dy), out double z)) { sum += z; count++; }
                if (count > 0) return sum / count;
            }
            return _baseElevationZ;
        }
        private double GetVertexGroundZ(CadPolylineEntity ent, int idx)
        {
            if (idx < 0 || idx >= ent.Points.Count) return 0.0;
            if (IsTerrainOrReliefLayer(ent) && HasUsableEntityElevation(ent, idx))
                return ent.PointZ[idx] - _baseElevationZ;

            if (ent.IsEngineeringNetwork && ent.PointZ.Count == ent.Points.Count)
            {
                double zStart = ent.PointZ.First();
                double zEnd = ent.PointZ.Last();
                bool hasStart = HasUsableEntityElevation(ent, 0);
                bool hasEnd = HasUsableEntityElevation(ent, ent.PointZ.Count - 1);
                double terrainAtPt = SampleTerrainGridZ(ent.Points[idx].X, ent.Points[idx].Y);
                if (HasUsableEntityElevation(ent, idx) && Math.Abs(ent.PointZ[idx] - terrainAtPt) < 12.0)
                    return ent.PointZ[idx] - _baseElevationZ;

                if (hasStart && hasEnd && ent.Points.Count > 2)
                {
                    double totalLen = 0.0, targetLen = 0.0;
                    for (int i = 0; i < ent.Points.Count - 1; i++)
                    {
                        double seg = Hypot2D(ent.Points[i + 1].X - ent.Points[i].X, ent.Points[i + 1].Y - ent.Points[i].Y);
                        if (i < idx) targetLen += seg;
                        totalLen += seg;
                    }
                    double ratio = totalLen > 1e-4 ? (targetLen / totalLen) : 0.0;
                    return (zStart + (zEnd - zStart) * ratio) - _baseElevationZ;
                }
            }
            return SampleTerrainGridZ(ent.Points[idx].X, ent.Points[idx].Y) - _baseElevationZ;
        }

        /// <summary>Показать результат проектирования: переключить на «Схему», включить слои, вписать в экран.</summary>
        private void ShowPlanAfterDesign(string what = "Трасса")
        {
            string info;
            try
            {
                int switched = 0;
                foreach (var ls in _project.LayerStates)
                {
                    if (ls.LayerName != null && (ls.LayerName.StartsWith("ПР_") || ls.LayerName.StartsWith("СЕТЬ_") || ls.LayerName.StartsWith("ЦММ_")))
                    {
                        if (!ls.IsVisible) switched++;
                        ls.IsVisible = true;
                    }
                }

                FilterLayersList();
                FitPlanToScreen();
                CadCanvas.InvalidateVisual();

                var projEntities = _project.CadEntities
                    .Where(en => en.LayerName != null &&
                                 (en.LayerName.StartsWith("ПР_") || en.LayerName.StartsWith("ЦММ_")))
                    .ToList();

                double minE = double.MaxValue, maxE = double.MinValue, minN = double.MaxValue, maxN = double.MinValue;
                int pts = 0;
                foreach (var en in projEntities)
                {
                    foreach (var pt in en.Points)
                    {
                        pts++;
                        minE = Math.Min(minE, pt.X); maxE = Math.Max(maxE, pt.X);
                        minN = Math.Min(minN, pt.Y); maxN = Math.Max(maxN, pt.Y);
                    }
                }

                // Показываем именно созданное: иначе на фоне съёмки новый объект теряется
                if (projEntities.Count > 0 && maxE > minE)
                {
                    FitBoundsToScreen(minE, minN, maxE, maxN);
                    CadCanvas.InvalidateVisual();
                }

                info = (_lastDesignNote.Length > 0 ? _lastDesignNote + "\n" : string.Empty) +
                       $"Объектов ПР_*/ЦММ_*: {projEntities.Count} (точек {pts}); слоёв включено: {switched}.\n" +
                       $"Габарит: E {minE:F1}…{maxE:F1}, N {minN:F1}…{maxN:F1}.\n" +
                       $"Всего объектов: {_project.CadEntities.Count}. Зум {_zoom:F3}, панорама {_panX:F0}/{_panY:F0}.";

                TxtStatus.Text = $"После мастера: объектов ПР_*/ЦММ_* {projEntities.Count}, точек {pts}.";
            }
            catch (Exception ex)
            {
                info = "Ошибка показа результата: " + ex.Message;
            }

            MessageBox.Show(info, $"{what}: что создано");
        }
        /// <summary>Вписать в экран только что созданные объекты (а не весь чертёж).</summary>
        private void FitBoundsToScreen(double minX, double minY, double maxX, double maxY)
        {
            var (sx, sy) = GetDpiScale();
            double wPx = CadCanvas.ActualWidth * sx, hPx = CadCanvas.ActualHeight * sy;
            if (wPx <= 0 || hPx <= 0) return;
            double w = Math.Max(1.0, maxX - minX), h = Math.Max(1.0, maxY - minY);
            _sceneCenterX = (minX + maxX) * 0.5;
            _sceneCenterY = (minY + maxY) * 0.5;
            _zoom = (float)Math.Clamp(Math.Min(wPx * 0.72 / w, hPx * 0.72 / h), 1e-5, 25.0);
            _panX = (float)(wPx * 0.5 - _sceneCenterX * _zoom);
            _panY = (float)(hPx * 0.5 + _sceneCenterY * _zoom);
        }

        private List<(double X, double Y)> GetCorePlanPointsForCamera()
        {
            var visibleLayers = new HashSet<string>(_project.LayerStates.Where(l => l.IsVisible).Select(l => l.LayerName));
            var visibleEntities = _project.CadEntities
                .Where(en => en.Points.Count > 0 && (visibleLayers.Count == 0 || visibleLayers.Contains(en.LayerName)))
                .ToList();

            if (visibleEntities.Count == 0)
                visibleEntities = _project.CadEntities.Where(en => en.Points.Count > 0).ToList();

            // Берём топ-4 самых насыщенных чертежа (генплан / съёмка / сводный план сетей), чтобы единичные выноски не сбивали масштаб
            var heavyFiles = visibleEntities
                .Where(e => !string.IsNullOrWhiteSpace(e.SourceFileName))
                .GroupBy(e => e.SourceFileName, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Sum(x => x.Points.Count))
                .Take(4)
                .Select(g => g.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var coreEntities = heavyFiles.Count > 0
                ? visibleEntities.Where(e => !string.IsNullOrWhiteSpace(e.SourceFileName) && heavyFiles.Contains(e.SourceFileName)).ToList()
                : visibleEntities;

            return coreEntities.SelectMany(e => e.Points).ToList();
        }

        private void FitPlanToScreen(bool includeOrtho = true)
        {
            ComputeBaseElevationZ();
            var rawPts = GetCorePlanPointsForCamera();
            if (rawPts.Count < 2)
                rawPts = _project.CadEntities.SelectMany(e => e.Points).ToList();

            if (includeOrtho)
            {
                foreach (var o in _project.Orthophotos.Where(x => x.IsVisible && (x.TopLeftX != 0 || x.TopLeftY != 0)))
                {
                    var bmp = GeoAndRasterEngine.GetOrDecodeBitmap(o.FilePath, out _);
                    rawPts.Add((o.TopLeftX, o.TopLeftY));
                    rawPts.Add((o.TopLeftX + (bmp?.Width ?? 2000) * Math.Abs(o.PixelSizeX), o.TopLeftY - (bmp?.Height ?? 2000) * Math.Abs(o.PixelSizeY)));
                }
            }

            var (sx, sy) = GetDpiScale();
            double wPx = CadCanvas.ActualWidth * sx, hPx = CadCanvas.ActualHeight * sy;
            if (wPx <= 10 || hPx <= 10)
            {
                wPx = Math.Max(800, SystemParameters.PrimaryScreenWidth - 700);
                hPx = Math.Max(500, SystemParameters.PrimaryScreenHeight - 160);
            }

            var core = ComputeDenseCoreBounds(rawPts);
            if (!core.Valid)
            {
                _zoom = 1.0f;
                _panX = 0f;
                _panY = 0f;
                return;
            }

            _sceneCenterX = (core.MinX + core.MaxX) * 0.5;
            _sceneCenterY = (core.MinY + core.MaxY) * 0.5;
            _hasCustomPivot = false;

            if (_project.Is3DViewMode)
            {
                CenterViewSmart();
                return;
            }

            _zoom = (float)Math.Clamp(
                Math.Min(wPx * 0.85 / Math.Max(1.0, core.MaxX - core.MinX), hPx * 0.85 / Math.Max(1.0, core.MaxY - core.MinY)),
                1e-4, 50.0);
            _panX = (float)(wPx * 0.5 - _sceneCenterX * _zoom);
            _panY = (float)(hPx * 0.5 + _sceneCenterY * _zoom);
        }



        private static double GetEntityDepthMeters(CadPolylineEntity ent)
        {
            if (ent.InvertDepthM > 0) return ent.InvertDepthM;
            if (!ent.IsEngineeringNetwork) return 0.0;
            if (ent.NetworkType.Contains("Канализация (К1)")) return 2.4;
            if (ent.NetworkType.Contains("Ливневая")) return 1.8;
            if (ent.NetworkType.Contains("Водопровод")) return 2.0;
            if (ent.NetworkType.Contains("Тепловые")) return 1.4;
            if (ent.NetworkType.Contains("Электросети")) return 0.9;
            if (ent.NetworkType.Contains("связи")) return 0.8;
            return 0.0;
        }
        private static (double X, double Y) GetDisplayCoordinates(string? layerName, double x, double y)
        {
            if (layerName?.StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase) == true)
            {
                return AdminTabletsEngine.TransformTabletCoordinatesForDisplay(x, y);
            }
            return (x, y);
        }

        private (float SX, float SY) WorldToScreen(double wx, double wy, double wzRelativeMeters)
        {
            double px = wx, py = wy;
            if (_project.Is3DViewMode)
            {
                double pivX = _hasCustomPivot ? _orbitPivotX : _sceneCenterX;
                double pivY = _hasCustomPivot ? _orbitPivotY : _sceneCenterY;
                double zRel = wzRelativeMeters - (_hasCustomPivot ? _orbitPivotZ : 0.0);
                (px, py) = GeoAndRasterEngine.ProjectPoint3D(wx, wy, zRel, pivX, pivY, _yaw3D, _pitch3D, _project.VerticalExaggeration3D);
            }
            return ((float)(px * _zoom + _panX), (float)(-py * _zoom + _panY));
        }

        private void FocusOrbitPivotOnWorld(double wx, double wy, double wzRel = 0.0)
        {
            _orbitPivotX = wx;
            _orbitPivotY = wy;
            _orbitPivotZ = wzRel;
            _hasCustomPivot = true;
        }
        /// <summary>Заставка пустого холста: стилизованный мост с дорогой и подсказка, что делать.</summary>
        private void DrawEmptyStateHint(SKCanvas canvas, int width, int height)
        {
            float cx = width / 2f, cy = height / 2f;

            using var horizon = new SKPaint
            {
                Color = new SKColor(56, 189, 248, 60),
                StrokeWidth = 2f,
                Style = SKPaintStyle.Stroke,
                IsAntialias = true
            };

            // Линия рельефа
            using var relief = new SKPath();
            relief.MoveTo(cx - 320, cy + 40);
            relief.LineTo(cx - 210, cy - 10);
            relief.LineTo(cx - 100, cy + 25);
            relief.LineTo(cx + 20, cy - 25);
            relief.LineTo(cx + 150, cy + 15);
            relief.LineTo(cx + 320, cy - 5);
            canvas.DrawPath(relief, horizon);

            // Мост
            using var bridgePaint = new SKPaint
            {
                Color = new SKColor(125, 211, 252, 150),
                StrokeWidth = 3f,
                Style = SKPaintStyle.Stroke,
                IsAntialias = true
            };
            canvas.DrawLine(cx - 150, cy - 40, cx + 150, cy - 40, bridgePaint);
            for (int i = 0; i < 5; i++)
            {
                float x = cx - 150 + i * 75;
                canvas.DrawLine(x, cy - 40, x, cy + 45, bridgePaint);
            }

            // Ось дороги
            using var roadPaint = new SKPaint
            {
                Color = new SKColor(250, 204, 21, 140),
                StrokeWidth = 2f,
                Style = SKPaintStyle.Stroke,
                PathEffect = SKPathEffect.CreateDash(new[] { 14f, 10f }, 0f),
                IsAntialias = true
            };
            canvas.DrawLine(cx - 330, cy + 90, cx + 330, cy + 90, roadPaint);


            using var titlePaint = new SKPaint { Color = new SKColor(226, 232, 240, 210), IsAntialias = true };
            using var titleFont = new SKFont(SKTypeface.Default, 22f);
            canvas.DrawText("Холст пуст", cx, cy + 140, SKTextAlign.Center, titleFont, titlePaint);

            using var hintPaint = new SKPaint { Color = new SKColor(148, 163, 184, 200), IsAntialias = true };
            using var hintFont = new SKFont(SKTypeface.Default, 14f);
            canvas.DrawText("Откройте проект через «+ Файлы» или «+ Папка»; связанные планшеты и съёмки подхватятся автоматически", cx, cy + 172, SKTextAlign.Center, hintFont, hintPaint);
            canvas.DrawText("либо нарисуйте ось дороги инструментом «✏️ Полилиния»", cx, cy + 196, SKTextAlign.Center, hintFont, hintPaint);
        }

        private void CadCanvas_PaintSurface(object sender, SKPaintSurfaceEventArgs e)
        {
            var canvas = e.Surface.Canvas;
            canvas.Clear(new SKColor(15, 17, 21));
            DrawAppearanceBackground(canvas, e.Info.Width, e.Info.Height);

            // Разграфка планшетов МСК-25 поверх фоновой подложки (включается кнопкой ⊞ Сетка)
            Engines.TabletAndArchiveIndexEngine.DrawTabletGridOverlay(canvas, _project, (wx, wy) => WorldToScreen(wx, wy, 0));

            // Пустой холст — мягкая векторная подсказка вместо чёрного экрана
            if (_project.CadEntities.Count == 0 && !_project.Is3DViewMode)
            {
                DrawEmptyStateHint(canvas, e.Info.Width, e.Info.Height);
                return;
            }

            canvas.Save();
            if (!_project.Is3DViewMode && _project.ProjectBoundaryPolygon.Count >= 3)
            {
                using var clipPath = new SKPath();
                for (int i = 0; i < _project.ProjectBoundaryPolygon.Count; i++)
                {
                    var s = WorldToScreen(_project.ProjectBoundaryPolygon[i].X, _project.ProjectBoundaryPolygon[i].Y, 0);
                    if (i == 0) clipPath.MoveTo(s.SX, s.SY);
                    else clipPath.LineTo(s.SX, s.SY);
                }
                clipPath.Close();
                canvas.ClipPath(clipPath, SKClipOperation.Intersect, true);
            }

            if (_project.ShowSatelliteMap && GeoAndRasterEngine.IsSatelliteEnabled && !_project.Is3DViewMode &&
                (_project.CadEntities.Count > 0 || _project.Orthophotos.Count > 0))
                DrawSatelliteLayer(canvas, e.Info.Width, e.Info.Height);

            if (!_project.Is3DViewMode)
            {
                foreach (var ortho in _project.Orthophotos.Where(o => o.IsVisible))
                {
                    var bmp = GeoAndRasterEngine.GetOrDecodeBitmap(ortho.FilePath, out _);
                    if (bmp == null) continue;
                    var tl = WorldToScreen(ortho.TopLeftX, ortho.TopLeftY, 0);
                    var br = WorldToScreen(ortho.TopLeftX + bmp.Width * Math.Abs(ortho.PixelSizeX), ortho.TopLeftY - bmp.Height * Math.Abs(ortho.PixelSizeY), 0);
                    canvas.DrawBitmap(bmp, new SKRect(tl.SX, tl.SY, br.SX, br.SY));
                }
            }

            if (_project.CadEntities.Count == 0 && _project.Orthophotos.Count == 0)
            {
                canvas.Restore();
                using var font = new SKFont(SKTypeface.Default, 15);
                using var paint = new SKPaint { Color = new SKColor(156, 163, 175), IsAntialias = true };
                canvas.DrawText("Нажмите «+ Папка» или «+ Файлы» вверху, чтобы загрузить чертежи, MapInfo, PDF и сметы", 40, e.Info.Height / 2f, SKTextAlign.Left, font, paint);
                return;
            }

            if (!_project.Is3DViewMode) Draw2DHypsometricSurface(canvas);

            if (_project.Is3DViewMode && _view3DMode != "Plan")
                Draw3DGroundSurface(canvas);

            // Слой 2: плотное 3D-облако фасадов, опор и кранов из наземной съёмки
            if (_project.Is3DViewMode && _view3DMode == "All" && GroundOrthophotoEngine.LastDense3DPoints.Count > 0)
            {
                using var densePaint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = false };
                int denseStep = Math.Max(1, GroundOrthophotoEngine.LastDense3DPoints.Count / 35000);

                for (int di = 0; di < GroundOrthophotoEngine.LastDense3DPoints.Count; di += denseStep)
                {
                    var dp = GroundOrthophotoEngine.LastDense3DPoints[di];
                    var scr = WorldToScreen(dp.E, dp.N, dp.Z);
                    densePaint.Color = new SKColor(dp.ColorBgra);
                    canvas.DrawRect(scr.SX - 1.5f, scr.SY - 1.5f, 3f, 3f, densePaint);
                }
            }

            var hiddenLayers = new HashSet<string>(_project.LayerStates.Where(l => !l.IsVisible).Select(l => l.LayerName));

            int w = e.Info.Width, h = e.Info.Height;
            double visWorldMinX = (_panX * -1.0) / _zoom - 50.0;
            double visWorldMaxX = (w - _panX) / _zoom + 50.0;
            double visWorldMinY = (_panY - h) / _zoom - 50.0;
            double visWorldMaxY = _panY / _zoom + 50.0;
            bool isZoomedFarOut = _zoom < 0.35 && _project.CadEntities.Count > 25000;

            using var sharedLinePaint = new SKPaint { Style = SKPaintStyle.Stroke, IsAntialias = true };
            using var sharedDashPaint = new SKPaint
            {
                Style = SKPaintStyle.Stroke,
                IsAntialias = true,
                PathEffect = SKPathEffect.CreateDash(new float[] { 8f, 5f }, 0f)
            };
            using var sharedDropPaint = new SKPaint { StrokeWidth = 1.1f, Style = SKPaintStyle.Stroke };
            using var sharedDotPaint = new SKPaint { Style = SKPaintStyle.Stroke, IsAntialias = true };
            using var sharedZFont = new SKFont(SKTypeface.Default, 10f);
            using var sharedZPaint = new SKPaint { Color = new SKColor(253, 230, 138, 235), IsAntialias = true };
            using var sharedPath = new SKPath();

            bool showAdminTablets = ChkShowAdminTablets?.IsChecked == true;
            double zExag = Math.Max(1.0, _project.VerticalExaggeration3D);
            int drawnCount = 0;
            const int maxRenderEntities = 45000;

            // Снимок коллекции: фоновая догрузка тайлов/съёмки может менять CadEntities во время отрисовки
            foreach (var ent in _project.CadEntities.ToArray())
            {
                if (ent == null) continue;
                if (ent.Points.Count == 0) continue;
                if (!ent.IsVisible) continue;
                if (hiddenLayers.Contains(ent.LayerName)) continue;

                bool isAdminTablet = ent.LayerName.StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase);
                if (isAdminTablet && !showAdminTablets) continue;
                var pFirst = GetDisplayCoordinates(ent.LayerName, ent.Points[0].X, ent.Points[0].Y);
                var pLast = GetDisplayCoordinates(ent.LayerName, ent.Points[^1].X, ent.Points[^1].Y);
                if (!_project.Is3DViewMode)
                {
                    // Полилиния может пересекать экран промежуточными вершинами, даже
                    // когда её первая и последняя точки находятся за одной границей.
                    // Для планшетов сначала учитываем преобразованные координаты каждой вершины.
                    double entityMinX = double.PositiveInfinity, entityMinY = double.PositiveInfinity;
                    double entityMaxX = double.NegativeInfinity, entityMaxY = double.NegativeInfinity;
                    foreach (var rawPoint in ent.Points)
                    {
                        var displayPoint = GetDisplayCoordinates(ent.LayerName, rawPoint.X, rawPoint.Y);
                        entityMinX = Math.Min(entityMinX, displayPoint.X);
                        entityMinY = Math.Min(entityMinY, displayPoint.Y);
                        entityMaxX = Math.Max(entityMaxX, displayPoint.X);
                        entityMaxY = Math.Max(entityMaxY, displayPoint.Y);
                    }
                    if (entityMaxX < visWorldMinX || entityMinX > visWorldMaxX ||
                        entityMaxY < visWorldMinY || entityMinY > visWorldMaxY)
                        continue;
                }

                // Пропускаем микро-отрезки меньше 1.2 пикселя на экране, чтобы 300 000 штрихов не вешали рендер
                if (!ent.IsEngineeringNetwork && !ent.IsProposedOptimization && ent != _selectedEntity && ent.Points.Count == 2)
                {
                    double screenSpan = (Math.Abs(pLast.X - pFirst.X) + Math.Abs(pLast.Y - pFirst.Y)) * _zoom;
                    if (screenSpan < 1.2) continue;
                }

                if (ent.Points.Count == 1)
                {
                    if (_project.Is3DViewMode) continue;
                    var sp = WorldToScreen(pFirst.X, pFirst.Y, 0);
                    if (sp.SX < -30 || sp.SY < -30 || sp.SX > w + 30 || sp.SY > h + 30) continue;
                    bool sel = ent == _selectedEntity;
                    sharedDotPaint.Color = sel ? SKColors.White : new SKColor(250, 204, 21, 235);
                    sharedDotPaint.StrokeWidth = sel ? 2.2f : 1.5f;
                    canvas.DrawLine(sp.SX - 3.5f, sp.SY, sp.SX + 3.5f, sp.SY, sharedDotPaint);
                    canvas.DrawLine(sp.SX, sp.SY - 3.5f, sp.SX, sp.SY + 3.5f, sharedDotPaint);

                    double zVal = ent.PointZ.Count > 0 ? ent.PointZ[0] : 0;
                    if (zVal > 0.5 && zVal < 1000 && _zoom > 0.08)
                        canvas.DrawText(zVal.ToString("F2", CultureInfo.InvariantCulture), sp.SX + 5, sp.SY - 4, SKTextAlign.Left, sharedZFont, sharedZPaint);
                    continue;
                }

                if (ent.Points.Count < 2) continue;

                if (ent.LayerName is "ПР_Дождеприемник" or "ПР_Освещение")
                {
                    double cx = ent.Points.Average(p => p.X);
                    double cy = ent.Points.Average(p => p.Y);
                    var sp = WorldToScreen(cx, cy, 0);
                    bool isPole = ent.LayerName == "ПР_Освещение";
                    using var fill = new SKPaint { Color = isPole ? new SKColor(253, 224, 71) : new SKColor(34, 211, 238), Style = SKPaintStyle.Fill, IsAntialias = true };
                    using var ring = new SKPaint { Color = new SKColor(15, 23, 42), Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, IsAntialias = true };
                    float r = isPole ? 5.0f : 4.0f;
                    canvas.DrawCircle(sp.SX, sp.SY, r, fill);
                    canvas.DrawCircle(sp.SX, sp.SY, r, ring);
                    continue;
                }


                bool isBuilding = IsBuildingLayerOrEntity(ent);
                if (_project.Is3DViewMode && _view3DMode == "Surface") continue;
                if (_project.Is3DViewMode && isBuilding) continue;

                // Временные контуры машинного зрения должны отображаться даже в проектах
                // с сотнями тысяч CAD-объектов: общий лимит обычной геометрии не применяется к ним.
                bool isRasterGuideCandidate =
                    string.Equals(ent.Material, "RASTER_RAW_CONTOUR", StringComparison.Ordinal) &&
                    string.Equals(ent.BlockName, UnderlayVisionGuideEngine.GuideBlockTag, StringComparison.Ordinal);
                if (!isAdminTablet && !ent.IsEngineeringNetwork && !ent.IsProposedOptimization &&
                    ent != _selectedEntity && !isRasterGuideCandidate && ++drawnCount > maxRenderEntities)
                    continue;

                SKColor strokeColor = ent == _selectedEntity ? SKColors.White : GetPdfStandardNetworkColor(ent);
                float strokeWidth = ent.IsProposedOptimization ? 3.5f : (ent == _selectedEntity ? 4.4f : (ent.IsEngineeringNetwork ? 2.4f : 1.1f));
                if (ent.LayerName.StartsWith("ПР_"))
                {
                    strokeWidth = ent.LayerName switch
                    {
                        "ПР_Трасса_оптимум" or "ПР_Ось_Коридор" => 3.2f,
                        "ПР_Кромка" => 2.4f,
                        "ПР_Обочина" => 1.8f,
                        "ПР_ПолосаОтвода" => 2.0f,
                        "ПР_Ливневка" or "ПР_Лоток" => 2.6f,
                        "ПР_Подпорная_стена" => 3.4f,
                        "ПР_Кабель" => 2.2f,
                        _ => strokeWidth
                    };
                }

                var paint = isAdminTablet ? sharedDashPaint : sharedLinePaint;
                paint.Color = strokeColor;
                paint.StrokeWidth = strokeWidth;

                double depth = _project.Is3DViewMode ? (GetEntityDepthMeters(ent) / zExag) : 0.0;
                sharedPath.Reset();

                if (_project.Is3DViewMode && ent.Points.Count > 1)
                {
                    // Sample the entire 2D segment against a real DTM height source.
                    // A missing sample breaks the path; it is never replaced with the
                    // nearest arbitrary cell or the project's base elevation.
                    const double maxDrapeSegmentMeters = 2.0;
                    const int maxSamplesPerSegment = 4096;
                    bool previousSampleValid = false;
                    for (int segment = 0; segment + 1 < ent.Points.Count; segment++)
                    {
                        var aRaw = ent.Points[segment];
                        var bRaw = ent.Points[segment + 1];
                        var a = GetDisplayCoordinates(ent.LayerName, aRaw.X, aRaw.Y);
                        var b = GetDisplayCoordinates(ent.LayerName, bRaw.X, bRaw.Y);
                        double length = Hypot2D(b.X - a.X, b.Y - a.Y);
                        int samples = Math.Clamp((int)Math.Ceiling(length / maxDrapeSegmentMeters),
                            1, maxSamplesPerSegment);
                        for (int sample = 0; sample <= samples; sample++)
                        {
                            double t = sample / (double)samples;
                            double x = a.X + (b.X - a.X) * t;
                            double y = a.Y + (b.Y - a.Y) * t;
                            if (!TrySampleDrapeGroundZ(x, y, out double groundZ))
                            {
                                previousSampleValid = false;
                                continue;
                            }

                            var screen = WorldToScreen(x, y, groundZ - _baseElevationZ - depth);
                            if (previousSampleValid) sharedPath.LineTo(screen.SX, screen.SY);
                            else sharedPath.MoveTo(screen.SX, screen.SY);
                            previousSampleValid = true;
                        }
                    }
                }
                else
                {
                    int ptStep = (_zoom < 0.25 && ent.Points.Count > 40) ? 2 : 1;
                    for (int i = 0; i < ent.Points.Count; i += ptStep)
                    {
                        var displayPoint = GetDisplayCoordinates(ent.LayerName, ent.Points[i].X, ent.Points[i].Y);
                        double zg = _project.Is3DViewMode ? (SampleTerrainGridZ(displayPoint.X, displayPoint.Y) - _baseElevationZ) : 0.0;
                        var (sx, sy) = WorldToScreen(displayPoint.X, displayPoint.Y, zg - depth);
                        if (i == 0) sharedPath.MoveTo(sx, sy);
                        else sharedPath.LineTo(sx, sy);
                    }
                    if (ptStep > 1 && (ent.Points.Count - 1) % ptStep != 0)
                    {
                        var lastPt = ent.Points[^1];
                        var displayLast = GetDisplayCoordinates(ent.LayerName, lastPt.X, lastPt.Y);
                        double zg = _project.Is3DViewMode ? (SampleTerrainGridZ(displayLast.X, displayLast.Y) - _baseElevationZ) : 0.0;
                        var (sx, sy) = WorldToScreen(displayLast.X, displayLast.Y, zg - depth);
                        sharedPath.LineTo(sx, sy);
                    }
                }
                // Заливка площадных объектов по ГОСТ (гидрография — синяя, здания — серо-бежевые, асфальт — графит, зелень — зелёная)
            if (!_project.Is3DViewMode && ent.Points.Count >= 3)
            {
                var gostObj = CameralClassifierEngineV2.FindByCode(ent.Material);
                bool isClosedPoly = (Math.Abs(ent.Points[0].X - ent.Points[^1].X) < 0.05 &&
                                     Math.Abs(ent.Points[0].Y - ent.Points[^1].Y) < 0.05) ||
                                    gostObj?.GeomKind is ObjGeometryKind.Polygon or ObjGeometryKind.Rect90;

                if (isClosedPoly && !isAdminTablet)
                {
                    SKColor? fillColor = null;
                    if (gostObj != null && !string.IsNullOrWhiteSpace(gostObj.FillHex))
                    {
                        bool isProj = ent.WorkStatus == EngineeringWorkStatus.Projected ||
                                      ent.LayerName.EndsWith("_Проект", StringComparison.OrdinalIgnoreCase);
                        fillColor = isProj ? new SKColor(244, 63, 94, 55) : SKColor.Parse(gostObj.FillHex);
                    }
                    else
                    {
                        string lLow = ent.LayerName.ToLowerInvariant();
                        if (lLow.Contains("гидро") || lLow.Contains("вод") || lLow.Contains("река") || lLow.Contains("озер"))
                            fillColor = new SKColor(59, 130, 246, 65);   // Синяя гидрография
                        else if (lLow.Contains("асфальт") || lLow.Contains("покрыт") || lLow.Contains("проезж"))
                            fillColor = new SKColor(71, 85, 105, 85);    // Асфальт
                        else if (IsBuildingLayerOrEntity(ent))
                            fillColor = new SKColor(148, 163, 184, 65);  // Здания
                        else if (lLow.Contains("растительн") || lLow.Contains("газон") || lLow.Contains("лес") || lLow.Contains("болот"))
                            fillColor = new SKColor(34, 197, 94, 50);    // Зелень
                    }

                    if (fillColor.HasValue)
                    {
                        using var polyFill = new SKPaint
                        {
                            Style = SKPaintStyle.Fill,
                            Color = fillColor.Value,
                            IsAntialias = true
                        };
                        sharedPath.Close();
                        canvas.DrawPath(sharedPath, polyFill);
                    }
                }
            }

            canvas.DrawPath(sharedPath, paint);

                if (_project.Is3DViewMode && ent.IsEngineeringNetwork && depth > 0.1)
                {
                    sharedDropPaint.Color = strokeColor.WithAlpha(160);
                    int stepDrop = Math.Max(1, ent.Points.Count / 4);
                    for (int k = 0; k < ent.Points.Count; k += stepDrop)
                    {
                        double zSurf = SampleTerrainGridZ(ent.Points[k].X, ent.Points[k].Y) - _baseElevationZ;
                        var pTop = WorldToScreen(ent.Points[k].X, ent.Points[k].Y, zSurf);
                        var pBot = WorldToScreen(ent.Points[k].X, ent.Points[k].Y, zSurf - depth);
                        canvas.DrawLine(pTop.SX, pTop.SY, pBot.SX, pBot.SY, sharedDropPaint);
                    }
                }
            }


            DrawImportedTextLabels(canvas, hiddenLayers);
            DrawRoadLegend(canvas, e.Info.Width, e.Info.Height);
            DrawRoadAxisLabels(canvas);

            foreach (var oldHit in _building3DHitAreas) oldHit.HitPath.Dispose();
            _building3DHitAreas.Clear();

            if (_project.Is3DViewMode && _view3DMode != "Surface")
            {
                var buildings3D = _project.CadEntities
                    .Where(ent => ent.Points.Count >= 4 && ent.Points.Count <= 60 && !hiddenLayers.Contains(ent.LayerName) &&
                                  !ent.LayerName.StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase) &&
                                  IsBuildingLayerOrEntity(ent))
                    .Select(ent => new { Entity = ent, DepthScore = GetCameraDepthScore(ent.Points.Average(p => p.X), ent.Points.Average(p => p.Y)) })
                    .OrderBy(x => x.DepthScore)
                    .ToList();

                foreach (var b in buildings3D)
                    Draw3DBuildingVolume(canvas, b.Entity, 12.0);
            }


            if (ChkShowGroundMedia?.IsChecked == true &&
                (!_project.Is3DViewMode || _view3DMode == "All") &&
                FieldMediaEngine.LoadedMedia.Count > 0)
            {
                using var gpPaint = new SKPaint { Color = new SKColor(245, 158, 11), Style = SKPaintStyle.Fill, IsAntialias = true };
                using var dronePaint = new SKPaint { Color = new SKColor(56, 189, 248), Style = SKPaintStyle.Fill, IsAntialias = true };
                using var sameDayHalo = new SKPaint { Color = new SKColor(250, 204, 21, 210), StrokeWidth = 1.6f, Style = SKPaintStyle.Stroke, IsAntialias = true };
                using var activeWhiteRing = new SKPaint { Color = SKColors.White, StrokeWidth = 2.0f, Style = SKPaintStyle.Stroke, IsAntialias = true };
                using var activeRedFill = new SKPaint { Color = new SKColor(239, 68, 68, 255), Style = SKPaintStyle.Fill, IsAntialias = true };

                foreach (var m in FieldMediaScaleFilter.FilterMediaByScale(
                    FieldMediaEngine.LoadedMedia.Where(m => FieldMediaEngine.IsMediaFolderEnabled(m.FilePath)).ToList(), _zoom, double.MinValue, double.MinValue, double.MaxValue, double.MaxValue))
                {
                    double mx = m.MskX + FieldMediaEngine.GpsOffsetMsk25.ShiftE;
                    double my = m.MskY + FieldMediaEngine.GpsOffsetMsk25.ShiftN;
                    double mz = _project.Is3DViewMode ? (SampleTerrainGridZ(mx, my) - _baseElevationZ + (m.MediaType == "БПЛА" ? 18.0 : 1.5)) : 0;
                    var s = WorldToScreen(mx, my, mz);
                    float mr = m.MediaType == "БПЛА" ? 4.5f : 3.5f;

                    bool isSameDay = FieldMediaEngine.ActiveSelectedSurveyDate.HasValue &&
                                     m.CapturedAt > DateTime.MinValue &&
                                     m.CapturedAt.ToLocalTime().Date == FieldMediaEngine.ActiveSelectedSurveyDate.Value;

                    bool isActiveShot = !string.IsNullOrEmpty(FieldMediaEngine.ActiveSelectedMediaPath) &&
                                        string.Equals(m.FilePath, FieldMediaEngine.ActiveSelectedMediaPath, StringComparison.OrdinalIgnoreCase);

                    if (isSameDay && !isActiveShot)
                        canvas.DrawCircle(s.SX, s.SY, mr + 2.5f, sameDayHalo);

                    canvas.DrawCircle(s.SX, s.SY, mr, m.MediaType == "БПЛА" ? dronePaint : gpPaint);

                    if (isActiveShot)
                    {
                        canvas.DrawCircle(s.SX, s.SY, mr + 5.0f, activeWhiteRing);
                        canvas.DrawCircle(s.SX, s.SY, mr + 3.0f, activeRedFill);
                    }
                }
            }

            // Коричневые маркеры обследования колодцев и трафика в границе объекта
            if (ChkShowGroundMedia?.IsChecked == true && FieldMediaEngine.LoadedWellVideos.Count > 0)
            {
                using var wellFill = new SKPaint { Color = new SKColor(146, 64, 14, 240), Style = SKPaintStyle.Fill, IsAntialias = true };
                using var wellRing = new SKPaint { Color = new SKColor(253, 224, 71, 220), StrokeWidth = 1.4f, Style = SKPaintStyle.Stroke, IsAntialias = true };
                foreach (var wv in FieldMediaEngine.LoadedWellVideos.Where(w => FieldMediaEngine.IsMediaFolderEnabled(w.FilePath)))
                {
                    double wx = wv.MskX + FieldMediaEngine.GpsOffsetMsk25.ShiftE;
                    double wy = wv.MskY + FieldMediaEngine.GpsOffsetMsk25.ShiftN;
                    double wz = _project.Is3DViewMode ? (SampleTerrainGridZ(wx, wy) - _baseElevationZ + 1.0) : 0;
                    var ws = WorldToScreen(wx, wy, wz);

                    bool isActiveWell = !string.IsNullOrEmpty(FieldMediaEngine.ActiveSelectedMediaPath) &&
                                        string.Equals(wv.FilePath, FieldMediaEngine.ActiveSelectedMediaPath, StringComparison.OrdinalIgnoreCase);

                    FieldMediaEngine.DrawWellVideoMarker(canvas, ws.SX, ws.SY, wv.FileName, isActiveWell, _zoom);
                }
            }

            // Наземная съёмка: треки GPMF, конусы обзора панорам 360° и маркеры дефектов
            if (ChkShowGroundMedia?.IsChecked == true)
                GroundMediaEngine.DrawGroundMediaOverlay(
                canvas,
                _project.Is3DViewMode,
                (wx, wy) => SampleTerrainGridZ(wx, wy),
                _baseElevationZ,
                (wx, wy, wz) => WorldToScreen(wx, wy, wz));

            if (!_project.Is3DViewMode && _selectedEntity != null)
            {
                using var nodeFill = new SKPaint { Color = new SKColor(250, 204, 21), Style = SKPaintStyle.Fill };
                foreach (var pt in _selectedEntity.Points)
                {
                    var (nx, ny) = WorldToScreen(pt.X, pt.Y, 0);
                    canvas.DrawRect(nx - 4.5f, ny - 4.5f, 9f, 9f, nodeFill);
                }
            }

            if (!_project.Is3DViewMode && _draftPoints.Count > 0)
            {
                using var draftPaint = new SKPaint { Color = new SKColor(52, 211, 153), StrokeWidth = 2.5f, Style = SKPaintStyle.Stroke };
                using var draftPath = new SKPath();
                for (int i = 0; i < _draftPoints.Count; i++)
                {
                    var s = WorldToScreen(_draftPoints[i].X, _draftPoints[i].Y, 0);
                    if (i == 0) draftPath.MoveTo(s.SX, s.SY);
                    else draftPath.LineTo(s.SX, s.SY);
                }
                var curS = WorldToScreen(_currentMouseWorld.X, _currentMouseWorld.Y, 0);
                draftPath.LineTo(curS.SX, curS.SY);
                canvas.DrawPath(draftPath, draftPaint);
            }

            if (!_project.Is3DViewMode && _sectionLinePts.Count > 0)
            {
                using var secPaint = new SKPaint { Color = new SKColor(56, 189, 248), StrokeWidth = 2.8f, Style = SKPaintStyle.Stroke };
                var s1 = WorldToScreen(_sectionLinePts.First().X, _sectionLinePts.First().Y, 0);
                var s2 = _sectionLinePts.Count >= 2
                    ? WorldToScreen(_sectionLinePts.Last().X, _sectionLinePts.Last().Y, 0)
                    : WorldToScreen(_currentMouseWorld.X, _currentMouseWorld.Y, 0);
                canvas.DrawLine(s1.SX, s1.SY, s2.SX, s2.SY, secPaint);
            }

            // Текущий активный жёлтый контур-карандаш
            if (PhotogrammetryEngine.FragmentLassoPolygon.Count >= 2)
            {
                using var lassoPaint = new SKPaint { Color = new SKColor(250, 204, 21), StrokeWidth = 2.4f, Style = SKPaintStyle.Stroke, PathEffect = SKPathEffect.CreateDash(new[] { 8f, 4f }, 0f) };
                using var lPath = new SKPath();
                for (int i = 0; i < PhotogrammetryEngine.FragmentLassoPolygon.Count; i++)
                {
                    var s = WorldToScreen(PhotogrammetryEngine.FragmentLassoPolygon[i].X, PhotogrammetryEngine.FragmentLassoPolygon[i].Y, 0);
                    if (i == 0) lPath.MoveTo(s.SX, s.SY);
                    else lPath.LineTo(s.SX, s.SY);
                }
                if (!_isDrawingLasso3D && PhotogrammetryEngine.FragmentLassoPolygon.Count >= 3) lPath.Close();
                canvas.DrawPath(lPath, lassoPaint);
            }

            // Фиолетовые границы уже обработанных 3D-участков
            if (PhotogrammetryEngine.CompletedFragmentPolygons.Count > 0)
            {
                using var donePaint = new SKPaint { Color = new SKColor(168, 85, 247), StrokeWidth = 2.2f, Style = SKPaintStyle.Stroke, PathEffect = SKPathEffect.CreateDash(new[] { 10f, 5f }, 0f) };
                foreach (var poly in PhotogrammetryEngine.CompletedFragmentPolygons)
                {
                    if (poly.Count < 3) continue;
                    using var dPath = new SKPath();
                    for (int i = 0; i < poly.Count; i++)
                    {
                        var s = WorldToScreen(poly[i].X, poly[i].Y, 0);
                        if (i == 0) dPath.MoveTo(s.SX, s.SY);
                        else dPath.LineTo(s.SX, s.SY);
                    }
                    dPath.Close();
                    canvas.DrawPath(dPath, donePaint);
                }
            }
            if (_activeSnapPoint.HasValue && !_project.Is3DViewMode)
            {
                var (sx, sy) = WorldToScreen(_activeSnapPoint.Value.X, _activeSnapPoint.Value.Y, 0);
                using var snapPaint = new SKPaint { Color = new SKColor(52, 211, 153), StrokeWidth = 2.2f, Style = SKPaintStyle.Stroke };
                canvas.DrawCircle(sx, sy, 9f, snapPaint);
            }
            if (_project.ProjectBoundaryPolygon.Count >= 3 && !_project.Is3DViewMode)
            {
                using var boundPaint = new SKPaint { Color = new SKColor(236, 72, 153), StrokeWidth = 2.2f, Style = SKPaintStyle.Stroke, PathEffect = SKPathEffect.CreateDash(new[] { 10f, 6f }, 0f) };
                using var bPath = new SKPath();
                for (int i = 0; i < _project.ProjectBoundaryPolygon.Count; i++)
                {
                    var s = WorldToScreen(_project.ProjectBoundaryPolygon[i].X, _project.ProjectBoundaryPolygon[i].Y, 0);
                    if (i == 0) bPath.MoveTo(s.SX, s.SY);
                    else bPath.LineTo(s.SX, s.SY);
                }
                bPath.Close();
                canvas.DrawPath(bPath, boundPaint);
            }
            if (_highlightedTargetPoint.HasValue)
            {
                var (tx, ty) = WorldToScreen(_highlightedTargetPoint.Value.X, _highlightedTargetPoint.Value.Y, 0);
                using var targetPaint = new SKPaint { Color = new SKColor(239, 68, 68), StrokeWidth = 3.0f, Style = SKPaintStyle.Stroke, IsAntialias = true };
                canvas.DrawCircle(tx, ty, 18f, targetPaint);
                canvas.DrawCircle(tx, ty, 6f, targetPaint);
            }

            if (!_project.Is3DViewMode)
                DrawSelectionOverlay(canvas);

            canvas.Restore();
            // Индикатор ORBIT вынесен в отдельный WPF-слой поверх панелей карты.
        }


        private double GetCameraDepthScore(double wx, double wy)
        {
            double yawRad = _yaw3D * Math.PI / 180.0;
            // Обратный знак по Y, чтобы дальние здания рисовались первыми, а ближние перекрывали их
            return (wx - _sceneCenterX) * Math.Sin(yawRad) - (wy - _sceneCenterY) * Math.Cos(yawRad);
        }


        private void Draw3DGroundSurface(SKCanvas canvas) => Draw3DGroundSurfaceBody(canvas);

        private bool TrySampleLegacySurface(double x, double y, out double z)
        {
            if (_terrainResult?.Surface != null && _terrainResult.Surface.TrySampleZ(x, y, out z)) return true;
            z = double.NaN;
            return false;
        }

        private void Draw3DGroundSurfaceBody(SKCanvas canvas)
        {
            bool useDsm = string.Equals(_surface3DDisplayMode, "DSM", StringComparison.OrdinalIgnoreCase);
            TerrainSurface? displayTin = useDsm ? _projectSurfaceModel.DsmTin : _projectSurfaceModel.DtmTin;
            if (!useDsm && displayTin == null) displayTin = _terrainResult?.Surface;
            bool hasModelBounds = _projectSurfaceModel.TryGetBounds(useDsm, out double minE, out double minN, out double maxE, out double maxN);
            if (displayTin != null)
            {
                minE = displayTin.MinX; minN = displayTin.MinY;
                maxE = displayTin.MaxX; maxN = displayTin.MaxY;
                hasModelBounds = maxE > minE && maxN > minN;
            }
            if (useDsm && !hasModelBounds)
            {
                using var missingFont = new SKFont(SKTypeface.Default, 15f);
                using var missingPaint = new SKPaint { Color = new SKColor(255, 210, 120), IsAntialias = true };
                canvas.DrawText("DSM ещё не построена. Откройте «DSM / DTM».", 24, 82, SKTextAlign.Left, missingFont, missingPaint);
                return;
            }
            if (!hasModelBounds)
            {
                using var missingFont = new SKFont(SKTypeface.Default, 15f);
                using var missingPaint = new SKPaint { Color = new SKColor(255, 210, 120), IsAntialias = true };
                canvas.DrawText("DTM не построена. Откройте «DSM / DTM» и выполните построение.", 24, 82, SKTextAlign.Left, missingFont, missingPaint);
                return;
            }

            // Рисуем фактические грани TIN напрямую. Ранее поверхность пересэмплировалась
            // в прямоугольную сетку, и каждая ячейка отбрасывалась, если хотя бы один угол
            // лежал вне выпуклой оболочки TIN. На разреженной/непрямоугольной съёмке это
            // могло удалить почти все ячейки и визуально оставить 3D пустым.
            double spanE = Math.Max(1.0, maxE - minE), spanN = Math.Max(1.0, maxN - minN);
            int cols = Math.Clamp((int)Math.Round(spanE / 8.0), 24, 96);
            int rows = Math.Clamp((int)Math.Round(spanN / 8.0), 24, 96);
            double dE = spanE / cols, dN = spanN / rows;
            using var gridFill = new SKPaint { Color = new SKColor(28, 35, 46, _groundAlpha3D), Style = SKPaintStyle.Fill, IsAntialias = true };

            using var surfacePath = new SKPath();
            if (displayTin != null && displayTin.TriangleCount > 0 && _showHypsometric && _palette3D != "Satellite")
            {
                DrawHypsometricTin(canvas, displayTin, _baseElevationZ, _groundAlpha3D, true);
            }
            else if (displayTin != null && displayTin.TriangleCount > 0)
            {
                var tinPoints = displayTin.Points;
                var triangleIndices = displayTin.TriangleIndices;
                for (int i = 0; i + 2 < triangleIndices.Count; i += 3)
                {
                    int ia = triangleIndices[i], ib = triangleIndices[i + 1], ic = triangleIndices[i + 2];
                    if ((uint)ia >= (uint)tinPoints.Count || (uint)ib >= (uint)tinPoints.Count || (uint)ic >= (uint)tinPoints.Count)
                        continue;
                    var a = tinPoints[ia]; var b = tinPoints[ib]; var c = tinPoints[ic];
                    var sa = WorldToScreen(a.X, a.Y, a.Z - _baseElevationZ);
                    var sb = WorldToScreen(b.X, b.Y, b.Z - _baseElevationZ);
                    var sc = WorldToScreen(c.X, c.Y, c.Z - _baseElevationZ);
                    surfacePath.MoveTo(sa.SX, sa.SY);
                    surfacePath.LineTo(sb.SX, sb.SY);
                    surfacePath.LineTo(sc.SX, sc.SY);
                    surfacePath.Close();
                }
            }
            else
            {
                for (int ix = 0; ix < cols; ix++)
                {
                    for (int iy = 0; iy < rows; iy++)
                    {
                        double e0 = minE + ix * dE, e1 = e0 + dE;
                        double n0 = minN + iy * dN, n1 = n0 + dN;
                        double z00, z10, z11, z01;
                        bool v00, v10, v11, v01;
                        if (hasModelBounds)
                        {
                            v00 = _projectSurfaceModel.TrySampleDisplayZ(useDsm, e0, n0, out z00);
                            v10 = _projectSurfaceModel.TrySampleDisplayZ(useDsm, e1, n0, out z10);
                            v11 = _projectSurfaceModel.TrySampleDisplayZ(useDsm, e1, n1, out z11);
                            v01 = _projectSurfaceModel.TrySampleDisplayZ(useDsm, e0, n1, out z01);
                        }
                        else
                        {
                            v00 = TrySampleLegacySurface(e0, n0, out z00);
                            v10 = TrySampleLegacySurface(e1, n0, out z10);
                            v11 = TrySampleLegacySurface(e1, n1, out z11);
                            v01 = TrySampleLegacySurface(e0, n1, out z01);
                        }
                        if (!(v00 && v10 && v11 && v01)) continue;
                        var s00 = WorldToScreen(e0, n0, z00 - _baseElevationZ);
                        var s10 = WorldToScreen(e1, n0, z10 - _baseElevationZ);
                        var s11 = WorldToScreen(e1, n1, z11 - _baseElevationZ);
                        var s01 = WorldToScreen(e0, n1, z01 - _baseElevationZ);
                        surfacePath.MoveTo(s00.SX, s00.SY);
                        surfacePath.LineTo(s10.SX, s10.SY);
                        surfacePath.LineTo(s11.SX, s11.SY);
                        surfacePath.LineTo(s01.SX, s01.SY);
                        surfacePath.Close();
                    }
                }
            }
            canvas.DrawPath(surfacePath, gridFill);

            // 2. Спутниковая/ортофототекстура на том же рельефном mesh.
            // Используем геопривязанные ортофото прежде спутникового тайлового кэша;
            // mesh покрывает всю область поверхности, а не один выбранный фрагмент.
            if (_palette3D == "Satellite")
            {
                var terrainTexture = GetOrBuild3DTerrainTexture(minE, minN, maxE, maxN);
                if (terrainTexture != null)
                {
                    const int texCols = 128, texRows = 128;
                    double texStepE = (maxE - minE) / texCols;
                    double texStepN = (maxN - minN) / texRows;
                    var vertices = new List<SKPoint>((texCols + 1) * (texRows + 1));
                    var texCoords = new List<SKPoint>((texCols + 1) * (texRows + 1));
                    var indices = new List<ushort>(texCols * texRows * 6);

                    for (int iy = 0; iy <= texRows; iy++)
                    {
                        for (int ix = 0; ix <= texCols; ix++)
                        {
                            double x = minE + ix * texStepE;
                            double y = maxN - iy * texStepN;
                            double z = SampleTerrainGridZ(x, y) - _baseElevationZ;
                            var screen = WorldToScreen(x, y, z);
                            vertices.Add(new SKPoint(screen.SX, screen.SY));
                            texCoords.Add(new SKPoint(
                                (float)ix / texCols * terrainTexture.Width,
                                (float)iy / texRows * terrainTexture.Height));
                        }
                    }

                    for (int iy = 0; iy < texRows; iy++)
                    {
                        for (int ix = 0; ix < texCols; ix++)
                        {
                            ushort i00 = (ushort)(iy * (texCols + 1) + ix);
                            ushort i10 = (ushort)(i00 + 1);
                            ushort i01 = (ushort)(i00 + texCols + 1);
                            ushort i11 = (ushort)(i01 + 1);
                            indices.Add(i00); indices.Add(i10); indices.Add(i11);
                            indices.Add(i00); indices.Add(i11); indices.Add(i01);
                        }
                    }

                    using var satelliteShader = SKShader.CreateBitmap(
                        terrainTexture, SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
                    using var satellitePaint = new SKPaint { Shader = satelliteShader, IsAntialias = true };
                    canvas.DrawVertices(SKVertexMode.Triangles, vertices.ToArray(),
                        texCoords.ToArray(), null, indices.ToArray(), satellitePaint);
                }
            }

            // 2. Реальная фототекстура местности из кадров БПЛА, натянутая на 3D-склон
            if (PhotogrammetryEngine.HighResTerrainTexture != null)
            {
                var tex = PhotogrammetryEngine.HighResTerrainTexture;
                var b = PhotogrammetryEngine.TerrainTextureBounds;
                int gCols = 48, gRows = 48;
                double stepE = (b.MaxE - b.MinE) / gCols;
                double stepN = (b.MaxN - b.MinN) / gRows;

                var verts = new List<SKPoint>();
                var texCoords = new List<SKPoint>();
                var indices = new List<ushort>();

                for (int iy = 0; iy <= gRows; iy++)
                {
                    for (int ix = 0; ix <= gCols; ix++)
                    {
                        double we = b.MinE + ix * stepE;
                        double wn = b.MaxN - iy * stepN;
                        double wz = SampleTerrainGridZ(we, wn) - _baseElevationZ;
                        var sp = WorldToScreen(we, wn, wz);
                        verts.Add(new SKPoint(sp.SX, sp.SY));
                        texCoords.Add(new SKPoint((float)ix / gCols * tex.Width, (float)iy / gRows * tex.Height));
                    }
                }

                for (int iy = 0; iy < gRows; iy++)
                {
                    for (int ix = 0; ix < gCols; ix++)
                    {
                        ushort i00 = (ushort)(iy * (gCols + 1) + ix);
                        ushort i10 = (ushort)(i00 + 1);
                        ushort i01 = (ushort)((iy + 1) * (gCols + 1) + ix);
                        ushort i11 = (ushort)(i01 + 1);
                        indices.Add(i00); indices.Add(i10); indices.Add(i11);
                        indices.Add(i00); indices.Add(i11); indices.Add(i01);
                    }
                }

                using var shader = SKShader.CreateBitmap(tex, SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
                using var texPaint = new SKPaint { Shader = shader, IsAntialias = true };
                canvas.DrawVertices(SKVertexMode.Triangles, verts.ToArray(), texCoords.ToArray(), null, indices.ToArray(), texPaint);
            }
        }


        private double Get3DOrbitRadius() =>
            46.0 * Math.Clamp(AppSettingsManager.Current.OrbitNavigationScale, 0.75, 1.35);

        private void OrbitGizmoOverlay_PaintSurface(object sender, SKPaintSurfaceEventArgs e)
        {
            var canvas = e.Surface.Canvas;
            canvas.Clear(SKColors.Transparent);
            if (!_project.Is3DViewMode) return;
            float radius = Math.Min(e.Info.Width, e.Info.Height) * 0.37f;
            Draw3DOrientationGizmo(canvas, e.Info.Width * 0.5f, e.Info.Height * 0.5f, radius);
        }

        private void OrbitGizmoOverlay_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!_project.Is3DViewMode) return;
            _isDraggingOrbitOverlay = true;
            _lastOrbitOverlayPosition = e.GetPosition(OrbitGizmoOverlay);
            OrbitGizmoOverlay.CaptureMouse();
            e.Handled = true;
        }

        private void OrbitGizmoOverlay_MouseMove(object sender, MouseEventArgs e)
        {
            if (!_isDraggingOrbitOverlay || e.LeftButton != MouseButtonState.Pressed) return;
            Point current = e.GetPosition(OrbitGizmoOverlay);
            _yaw3D += (current.X - _lastOrbitOverlayPosition.X) * 0.75;
            _pitch3D = Math.Clamp(_pitch3D + (current.Y - _lastOrbitOverlayPosition.Y) * 0.65, -88.0, 88.0);
            _lastOrbitOverlayPosition = current;
            CadCanvas?.InvalidateVisual();
            OrbitGizmoOverlay.InvalidateVisual();
            e.Handled = true;
        }

        private void OrbitGizmoOverlay_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (!_isDraggingOrbitOverlay) return;
            _isDraggingOrbitOverlay = false;
            OrbitGizmoOverlay.ReleaseMouseCapture();
            e.Handled = true;
        }

        private void Draw3DOrientationGizmo(SKCanvas canvas, float cx, float cy, float radius)
        {
            PlyPointCloudViewerWindow.SyncSharedOrientation(_yaw3D, _pitch3D);
            // Внешний образ настраивается отдельно; оси всегда показывают фактическую камеру.
            string orbitStyle = AppSettingsManager.Current.OrbitNavigationStyle ?? "TajMahal";
            SKColor[] sphereColors = orbitStyle switch
            {
                "Earth" => new[] { new SKColor(34, 139, 190, 245), new SKColor(12, 72, 116, 248), new SKColor(2, 20, 42, 252) },
                "Terrain" => new[] { new SKColor(117, 153, 111, 245), new SKColor(57, 91, 73, 248), new SKColor(18, 38, 35, 252) },
                "Human" => new[] { new SKColor(125, 139, 166, 245), new SKColor(59, 73, 101, 248), new SKColor(17, 24, 39, 252) },
                "Compass" => new[] { new SKColor(100, 116, 139, 245), new SKColor(38, 52, 72, 248), new SKColor(10, 17, 31, 252) },
                _ => new[] { new SKColor(178, 153, 120, 245), new SKColor(93, 73, 62, 248), new SKColor(25, 22, 27, 252) }
            };
            using var sphereShader = SKShader.CreateRadialGradient(
                new SKPoint(cx - radius * 0.32f, cy - radius * 0.32f),
                radius * 1.35f,
                sphereColors,
                new[] { 0.0f, 0.62f, 1.0f },
                SKShaderTileMode.Clamp);
            using var spherePaint = new SKPaint { Shader = sphereShader, Style = SKPaintStyle.Fill, IsAntialias = true };
            using var rimPaint = new SKPaint { Color = new SKColor(96, 165, 250, 225), StrokeWidth = 1.8f, Style = SKPaintStyle.Stroke, IsAntialias = true };
            using var gridRingPaint = new SKPaint { Color = new SKColor(148, 163, 184, 85), StrokeWidth = 1.0f, Style = SKPaintStyle.Stroke, IsAntialias = true };

            canvas.DrawCircle(cx, cy, radius, spherePaint);
            canvas.DrawCircle(cx, cy, radius, rimPaint);

            // Миниатюра темы рисуется под осями и не влияет на геометрию или камеру.
            using var motifStroke = new SKPaint { Color = new SKColor(241, 245, 249, 205), StrokeWidth = 1.65f, Style = SKPaintStyle.Stroke, IsAntialias = true };
            using var motifFill = new SKPaint { Color = new SKColor(226, 232, 240, 190), Style = SKPaintStyle.Fill, IsAntialias = true };
            float m = radius * 0.43f;
            switch (orbitStyle)
            {
                case "Earth":
                    canvas.DrawOval(new SKRect(cx - m, cy - m * 0.42f, cx + m, cy + m * 0.42f), motifStroke);
                    canvas.DrawOval(new SKRect(cx - m * 0.42f, cy - m, cx + m * 0.42f, cy + m), motifStroke);
                    canvas.DrawLine(cx - m * 0.92f, cy, cx + m * 0.92f, cy, motifStroke);
                    canvas.DrawCircle(cx - m * 0.18f, cy - m * 0.18f, m * 0.22f, motifFill);
                    break;
                case "Terrain":
                    using (var ridge = new SKPath())
                    {
                        ridge.MoveTo(cx - m, cy + m * 0.55f); ridge.LineTo(cx - m * 0.28f, cy - m * 0.35f);
                        ridge.LineTo(cx + m * 0.05f, cy + m * 0.05f); ridge.LineTo(cx + m * 0.48f, cy - m * 0.55f);
                        ridge.LineTo(cx + m, cy + m * 0.55f);
                        canvas.DrawPath(ridge, motifStroke);
                    }
                    canvas.DrawOval(new SKRect(cx - m * 0.85f, cy + m * 0.22f, cx + m * 0.85f, cy + m * 0.58f), motifStroke);
                    break;
                case "Human":
                    canvas.DrawCircle(cx, cy - m * 0.48f, m * 0.2f, motifFill);
                    canvas.DrawLine(cx, cy - m * 0.22f, cx, cy + m * 0.45f, motifStroke);
                    canvas.DrawLine(cx, cy - m * 0.02f, cx - m * 0.48f, cy + m * 0.22f, motifStroke);
                    canvas.DrawLine(cx, cy - m * 0.02f, cx + m * 0.48f, cy + m * 0.22f, motifStroke);
                    canvas.DrawLine(cx, cy + m * 0.42f, cx - m * 0.32f, cy + m * 0.82f, motifStroke);
                    canvas.DrawLine(cx, cy + m * 0.42f, cx + m * 0.32f, cy + m * 0.82f, motifStroke);
                    break;
                case "Compass":
                    canvas.DrawLine(cx, cy - m, cx, cy + m, motifStroke);
                    canvas.DrawLine(cx - m, cy, cx + m, cy, motifStroke);
                    canvas.DrawLine(cx - m * 0.7f, cy - m * 0.7f, cx + m * 0.7f, cy + m * 0.7f, motifStroke);
                    canvas.DrawLine(cx + m * 0.7f, cy - m * 0.7f, cx - m * 0.7f, cy + m * 0.7f, motifStroke);
                    break;
                default: // Более узнаваемый силуэт Тадж-Махала: центральный купол, портал и четыре минарета.
                    canvas.DrawRect(new SKRect(cx - m * 0.66f, cy + m * 0.12f, cx + m * 0.66f, cy + m * 0.58f), motifFill);
                    canvas.DrawRect(new SKRect(cx - m * 0.78f, cy + m * 0.48f, cx + m * 0.78f, cy + m * 0.64f), motifFill);
                    using (var mainDome = new SKPath())
                    {
                        mainDome.MoveTo(cx - m * 0.40f, cy + m * 0.16f);
                        mainDome.CubicTo(cx - m * 0.42f, cy - m * 0.10f, cx - m * 0.17f, cy - m * 0.43f, cx, cy - m * 0.47f);
                        mainDome.CubicTo(cx + m * 0.17f, cy - m * 0.43f, cx + m * 0.42f, cy - m * 0.10f, cx + m * 0.40f, cy + m * 0.16f);
                        mainDome.Close();
                        canvas.DrawPath(mainDome, motifFill);
                        canvas.DrawPath(mainDome, motifStroke);
                    }
                    canvas.DrawLine(cx, cy - m * 0.47f, cx, cy - m * 0.68f, motifStroke);
                    canvas.DrawCircle(cx, cy - m * 0.70f, m * 0.035f, motifFill);
                    // Четыре тонких минарета с небольшими куполами.
                    foreach (float side in new[] { -1f, 1f })
                    {
                        foreach (float offset in new[] { 0.70f, 0.91f })
                        {
                            float tx = cx + side * m * offset;
                            canvas.DrawRect(new SKRect(tx - m * 0.045f, cy - m * 0.02f, tx + m * 0.045f, cy + m * 0.62f), motifFill);
                            canvas.DrawCircle(tx, cy - m * 0.06f, m * 0.075f, motifFill);
                            canvas.DrawLine(tx, cy - m * 0.12f, tx, cy - m * 0.22f, motifStroke);
                        }
                    }
                    // Малые купола по сторонам центрального купола.
                    canvas.DrawCircle(cx - m * 0.48f, cy + m * 0.02f, m * 0.15f, motifFill);
                    canvas.DrawCircle(cx + m * 0.48f, cy + m * 0.02f, m * 0.15f, motifFill);
                    canvas.DrawLine(cx - m * 0.98f, cy + m * 0.64f, cx + m * 0.98f, cy + m * 0.64f, motifStroke);
                    break;
            }

            double yaw = _yaw3D * Math.PI / 180.0;
            double pitch = _pitch3D * Math.PI / 180.0;
            float rAxis = radius * 0.84f;

            // Экваториальный эллипс 3D-сферы
            float eqRy = Math.Max(4f, (float)(rAxis * Math.Abs(Math.Cos(pitch))));
            canvas.DrawOval(new SKRect(cx - rAxis, cy - eqRy, cx + rAxis, cy + eqRy), gridRingPaint);

            // Проекция 3D-вектора (vx, vy, vz) на экран
            SKPoint ProjVec(double vx, double vy, double vz)
            {
                double rx = vx * Math.Cos(yaw) - vy * Math.Sin(yaw);
                double ry = vx * Math.Sin(yaw) + vy * Math.Cos(yaw);
                double sx = rx;
                double sy = ry * Math.Cos(pitch) + vz * Math.Sin(pitch);
                return new SKPoint(cx + (float)(sx * rAxis), cy - (float)(sy * rAxis));
            }

            var pE = ProjVec(1, 0, 0);   // Восток (X)
            var pN = ProjVec(0, 1, 0);   // Север (Y)
            var pZ = ProjVec(0, 0, 1);   // Высота (Z)

            using var paintX = new SKPaint { Color = new SKColor(56, 189, 248), StrokeWidth = 2.0f, IsAntialias = true };
            using var paintY = new SKPaint { Color = new SKColor(239, 68, 68), StrokeWidth = 2.2f, IsAntialias = true };
            using var paintZ = new SKPaint { Color = new SKColor(74, 222, 128), StrokeWidth = 2.0f, IsAntialias = true };
            using var font = new SKFont(SKTypeface.Default, 10.5f);
            using var txt = new SKPaint { Color = new SKColor(248, 250, 252), IsAntialias = true };

            canvas.DrawLine(cx, cy, pE.X, pE.Y, paintX);
            canvas.DrawLine(cx, cy, pN.X, pN.Y, paintY);
            canvas.DrawLine(cx, cy, pZ.X, pZ.Y, paintZ);

            canvas.DrawCircle(pE.X, pE.Y, 3.0f, paintX);
            canvas.DrawCircle(pN.X, pN.Y, 3.2f, paintY);
            canvas.DrawCircle(pZ.X, pZ.Y, 3.0f, paintZ);

            canvas.DrawText("В", pE.X + 4, pE.Y + 3, SKTextAlign.Left, font, txt);
            canvas.DrawText("С", pN.X + 4, pN.Y + 3, SKTextAlign.Left, font, txt);
            canvas.DrawText("Z", pZ.X + 4, pZ.Y + 3, SKTextAlign.Left, font, txt);
            using var orbitLabelFont = new SKFont(SKTypeface.Default, 9.5f);
            using var orbitLabelPaint = new SKPaint { Color = new SKColor(226, 232, 240, 235), IsAntialias = true };
            canvas.DrawText("ORBIT · drag", cx, cy + radius + 13f, SKTextAlign.Center, orbitLabelFont, orbitLabelPaint);
        }

        private void DrawSatelliteLayer(SKCanvas canvas, int width, int height)
        {
            double worldLeft = (0 - _panX) / _zoom, worldRight = (width - _panX) / _zoom;
            double worldTop = -(0 - _panY) / _zoom, worldBottom = -(height - _panY) / _zoom;
            var centerWgs = GeoAndRasterEngine.Msk25ToWgs84((worldLeft + worldRight) * 0.5, (worldTop + worldBottom) * 0.5);
            if (double.IsNaN(centerWgs.Lat) || centerWgs.Lat < -85 || centerWgs.Lat > 85) return;
            double metersPerPixel = 1.0 / Math.Max(0.0001, _zoom);
            int zoom = Math.Clamp((int)Math.Round(Math.Log2(156543.03392 * Math.Cos(centerWgs.Lat * Math.PI / 180.0) / metersPerPixel)), 10, 23);
            var topLeftWgs = GeoAndRasterEngine.Msk25ToWgs84(worldLeft, worldTop);
            var botRightWgs = GeoAndRasterEngine.Msk25ToWgs84(worldRight, worldBottom);
            var tMin = GeoAndRasterEngine.LatLonToTile(topLeftWgs.Lat, topLeftWgs.Lon, zoom);
            var tMax = GeoAndRasterEngine.LatLonToTile(botRightWgs.Lat, botRightWgs.Lon, zoom);
            int maxTile = (1 << zoom) - 1;
            int x0 = Math.Clamp((int)Math.Floor(Math.Min(tMin.TileX, tMax.TileX)), 0, maxTile);
            int x1 = Math.Clamp((int)Math.Floor(Math.Max(tMin.TileX, tMax.TileX)), 0, maxTile);
            int y0 = Math.Clamp((int)Math.Floor(Math.Min(tMin.TileY, tMax.TileY)), 0, maxTile);
            int y1 = Math.Clamp((int)Math.Floor(Math.Max(tMin.TileY, tMax.TileY)), 0, maxTile);
            var (shiftE, shiftN) = GeoAndRasterEngine.GetCurrentProviderShift();
            int drawn = 0;
            for (int tx = x0; tx <= x1; tx++)
            {
                for (int ty = y0; ty <= y1; ty++)
                {
                    var bmp = GeoAndRasterEngine.GetSatelliteTile(zoom, tx, ty, () => Dispatcher.BeginInvoke(() => CadCanvas.InvalidateVisual()));
                    var nw = GeoAndRasterEngine.TileToLatLon(tx, ty, zoom);
                    var se = GeoAndRasterEngine.TileToLatLon(tx + 1, ty + 1, zoom);
                    var cadNw = GeoAndRasterEngine.Wgs84ToMsk25(nw.Lat, nw.Lon);
                    var cadSe = GeoAndRasterEngine.Wgs84ToMsk25(se.Lat, se.Lon);
                    var s1 = WorldToScreen(cadNw.CadX + shiftE, cadNw.CadY + shiftN, 0);
                    var s2 = WorldToScreen(cadSe.CadX + shiftE, cadSe.CadY + shiftN, 0);

                    // Чуть перекрываем соседние тайлы, чтобы убрать субпиксельные щели
                    // после преобразования координат в МСК-25.
                    const double seamOverlapPx = 2.0;
                    var tileRect = new SKRect(
                        (float)(Math.Min(s1.SX, s2.SX) - seamOverlapPx),
                        (float)(Math.Min(s1.SY, s2.SY) - seamOverlapPx),
                        (float)(Math.Max(s1.SX, s2.SX) + seamOverlapPx),
                        (float)(Math.Max(s1.SY, s2.SY) + seamOverlapPx));

                    // Ищем ближайший доступный родительский тайл на любом меньшем
                    // уровне: Z22/Z23 и отдельные пропуски Z21 не оставляют чёрных полос.
                    for (int fallbackZoom = zoom - 1; fallbackZoom >= 10; fallbackZoom--)
                    {
                        int delta = zoom - fallbackZoom;
                        int divisor = 1 << delta;
                        var parent = GeoAndRasterEngine.GetSatelliteTile(fallbackZoom, tx / divisor, ty / divisor,
                            () => Dispatcher.BeginInvoke(() => CadCanvas.InvalidateVisual()));
                        if (parent == null) continue;

                        int sx = Math.Clamp((int)Math.Floor((tx % divisor) * (double)parent.Width / divisor), 0, parent.Width - 1);
                        int sy = Math.Clamp((int)Math.Floor((ty % divisor) * (double)parent.Height / divisor), 0, parent.Height - 1);
                        int cropW = Math.Max(1, (int)Math.Ceiling(parent.Width / (double)divisor));
                        int cropH = Math.Max(1, (int)Math.Ceiling(parent.Height / (double)divisor));
                        var src = new SKRect(sx, sy,
                            Math.Min(parent.Width, sx + cropW),
                            Math.Min(parent.Height, sy + cropH));
                        if (src.Width <= 0 || src.Height <= 0) continue;

                        canvas.DrawBitmap(parent, src, tileRect);
                        break;
                    }

                    // Детальный тайл закрывает родительский там, где он загружен.
                    if (bmp != null)
                    {
                        canvas.DrawBitmap(bmp, tileRect);
                        drawn++;
                    }
                }
            }
            // статус спутника показывается в подсказке слоя
        }
        private (double X, double Y, string SnapType)? FindMagneticSnapWorld(double wx, double wy, CadPolylineEntity? excludeEntity, double maxDistMeters)
        {
            double bestDist = maxDistMeters;
            (double X, double Y, string SnapType)? best = null;
            var hiddenLayers = new HashSet<string>(_project.LayerStates.Where(l => !l.IsVisible).Select(l => l.LayerName));
            foreach (var other in _project.CadEntities)
            {
                if (other == excludeEntity || other.Points.Count == 0 || hiddenLayers.Contains(other.LayerName) || other.LayerName.StartsWith("[Планшет_Адм]")) continue;
                foreach (var p in other.Points)
                {
                    double d = Hypot2D(p.X - wx, p.Y - wy);
                    if (d < bestDist) { bestDist = d; best = (p.X, p.Y, "узел"); }
                }
            }
            return best;
        }
        private void CadCanvas_MouseDown(object sender, MouseButtonEventArgs e)
        {
            var pos = GetCanvasPixelPos(e);
            _mouseDownPos = pos; _lastMousePos = pos;
            var (sx, sy) = GetDpiScale();
            double wx = (pos.X - _panX) / _zoom, wy = -(pos.Y - _panY) / _zoom;

            // Перенос съёмок: только ЛКМ, до остальной логики
            if (e.LeftButton == MouseButtonState.Pressed && FieldMediaDragController.IsActiveTool)
            {
                if (FieldMediaDragController.HandleLeftMouseDown((float)pos.X, (float)pos.Y, wx, wy,
                        (a, b) => WorldToScreen(a, b, 0), _project, out string dragHint))
                {
                    if (!string.IsNullOrEmpty(dragHint)) TxtStatus.Text = dragHint;
                    CadCanvas.InvalidateVisual();
                    return;
                }
            }

            if (!_project.Is3DViewMode && e.LeftButton == MouseButtonState.Pressed &&
                (_toolMode == CanvasToolMode.BoxSelect || _toolMode == CanvasToolMode.LassoSelect))
            {
                if (_toolMode == CanvasToolMode.BoxSelect)
                {
                    _isBoxSelecting = true;
                    _boxStartScreen = (pos.X, pos.Y);
                    _boxCurrentScreen = (pos.X, pos.Y);
                    _boxStartWorld = (wx, wy);
                    _boxCurrentWorld = (wx, wy);
                }
                else
                {
                    _isLassoSelecting = true;
                    _lassoWorld.Clear();
                    _lassoWorld.Add((wx, wy));
                }
                CadCanvas.CaptureMouse();
                return;
            }

            if (_isDrawingLasso3D && e.LeftButton == MouseButtonState.Pressed)
            {
                PhotogrammetryEngine.FragmentLassoPolygon.Clear();
                PhotogrammetryEngine.FragmentLassoPolygon.Add((wx, wy));
                CadCanvas.CaptureMouse();
                return;
            }

            // ORBIT теперь обрабатывается отдельным верхним WPF-слоем OrbitGizmoOverlay.

            if (!_project.Is3DViewMode && e.LeftButton == MouseButtonState.Pressed && _toolMode == CanvasToolMode.EditNodes && _selectedEntity != null)
            {
                for (int i = 0; i < _selectedEntity.Points.Count; i++)
                {
                    var vp = WorldToScreen(_selectedEntity.Points[i].X, _selectedEntity.Points[i].Y, 0);
                    if (Hypot2D(pos.X - vp.SX, pos.Y - vp.SY) <= 12.0)
                    {
                        PushUndo("Правка узла");
                        _draggedVertexIndex = i;
                        CadCanvas.CaptureMouse();
                        return;
                    }
                }
            }

            bool shiftPressed = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
            if (_project.Is3DViewMode && (e.MiddleButton == MouseButtonState.Pressed || e.RightButton == MouseButtonState.Pressed || (e.LeftButton == MouseButtonState.Pressed && shiftPressed)))
            {
                _isRotating3D = true;
                CadCanvas.CaptureMouse();
            }
            else if (e.MiddleButton == MouseButtonState.Pressed || (e.LeftButton == MouseButtonState.Pressed && _toolMode == CanvasToolMode.None && !_isCrossSectionMode))
            {
                _isPanning = true;
                CadCanvas.CaptureMouse();
            }
        }

        private void CadCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            var pos = GetCanvasPixelPos(e);
            double wx = (pos.X - _panX) / _zoom, wy = -(pos.Y - _panY) / _zoom;

            if (FieldMediaDragController.IsDragging &&
                FieldMediaDragController.HandleLeftMouseMove(wx, wy, _project))
            {
                CadCanvas.InvalidateVisual();
                return;
            }

            if (_isBoxSelecting)
            {
                _boxCurrentScreen = (pos.X, pos.Y);
                _boxCurrentWorld = (wx, wy);
                CadCanvas.InvalidateVisual();
                return;
            }

            if (_isLassoSelecting)
            {
                var (lx, ly) = _lassoWorld.Count > 0 ? _lassoWorld[_lassoWorld.Count - 1] : (wx, wy);
                if (Hypot2D(wx - lx, wy - ly) > 0.5)
                {
                    _lassoWorld.Add((wx, wy));
                    CadCanvas.InvalidateVisual();
                }
                return;
            }

            var (lat, lon) = GeoAndRasterEngine.Msk25ToWgs84(wx, wy);
            TxtCursorCoords.Text = _project.Is3DViewMode
                ? $"3D: {_yaw3D:F0}° / {_pitch3D:F0}° | МСК-25: {wx:F1}; {wy:F1}"
                : $"МСК-25: E={wx:F2}; N={wy:F2} | WGS-84: {lat:F5}°, {lon:F5}°";

            if (_isDrawingLasso3D && e.LeftButton == MouseButtonState.Pressed && PhotogrammetryEngine.FragmentLassoPolygon.Count > 0)
            {
                var last = PhotogrammetryEngine.FragmentLassoPolygon.Last();
                if (Hypot2D(wx - last.X, wy - last.Y) > 1.0)
                {
                    PhotogrammetryEngine.FragmentLassoPolygon.Add((wx, wy));
                    CadCanvas.InvalidateVisual();
                }
                return;
            }

            if (!_project.Is3DViewMode && (_toolMode == CanvasToolMode.DrawPolyline || _toolMode == CanvasToolMode.EditNodes || _toolMode == CanvasToolMode.SetBoundaryPolygon || _isCrossSectionMode))
            {
                _activeSnapPoint = FindMagneticSnapWorld(wx, wy, _selectedEntity, 14.0 / Math.Max(0.1, _zoom));
                _currentMouseWorld = _activeSnapPoint.HasValue ? (_activeSnapPoint.Value.X, _activeSnapPoint.Value.Y) : (wx, wy);
                if (_draggedVertexIndex >= 0 && _selectedEntity != null)
                {
                    _selectedEntity.Points[_draggedVertexIndex] = _currentMouseWorld;
                    _selectedEntity.IsUserEdited = true;
                }
                CadCanvas.InvalidateVisual();
            }

            if (_isDraggingGizmo || _isRotating3D)
            {
                _yaw3D += (pos.X - _lastMousePos.X) * 0.55;
                _pitch3D = Math.Clamp(_pitch3D + (pos.Y - _lastMousePos.Y) * 0.45, -88.0, 88.0);
                _lastMousePos = pos;
                CadCanvas.InvalidateVisual();
                OrbitGizmoOverlay?.InvalidateVisual();
            }
            else if (_isPanning)
            {
                _panX += (float)(pos.X - _lastMousePos.X);
                _panY += (float)(pos.Y - _lastMousePos.Y);
                _lastMousePos = pos;
                CadCanvas.InvalidateVisual();
            }
        }

        private void CadCanvas_MouseUp(object sender, MouseButtonEventArgs e)
        {
            var pos = GetCanvasPixelPos(e);

            if (e.ChangedButton == MouseButton.Left && FieldMediaDragController.IsActiveTool)
            {
                double uwx = (pos.X - _panX) / _zoom, uwy = -(pos.Y - _panY) / _zoom;
                if (FieldMediaDragController.HandleLeftMouseUp(uwx, uwy, out string upHint))
                {
                    if (!string.IsNullOrEmpty(upHint)) TxtStatus.Text = upHint;
                    CadCanvas.InvalidateVisual();
                    return;
                }
            }

            // Обычный клик ЛКМ по точке полёта/фото — сразу открываем именно этот снимок
            bool isSimpleClick = Math.Abs(pos.X - _mouseDownPos.X) < 4.0 && Math.Abs(pos.Y - _mouseDownPos.Y) < 4.0;

            if (e.ChangedButton == MouseButton.Left && isSimpleClick && !_isPanning &&
                !FieldMediaDragController.IsActiveTool)
            {
                var (se, sn) = FieldMediaEngine.GpsOffsetMsk25;
                FieldMediaItem? hitPhoto = null;
                double bestPx = 15.0;

                foreach (var m in FieldMediaEngine.LoadedMedia)
                {
                    if (!FieldMediaEngine.IsMediaFolderEnabled(m.FilePath)) continue;
                    double mx = m.MskX + se, my = m.MskY + sn;
                    double mz = _project.Is3DViewMode ? (SampleTerrainGridZ(mx, my) - _baseElevationZ + (m.MediaType == "БПЛА" ? 18.0 : 1.5)) : 0;
                    var sp = WorldToScreen(mx, my, mz);
                    double d = Math.Sqrt(Math.Pow(pos.X - sp.SX, 2) + Math.Pow(pos.Y - sp.SY, 2));

                    if (d < bestPx)
                    {
                        bestPx = d;
                        hitPhoto = m;
                    }
                }

                foreach (var p in GroundMediaEngine.Panoramas)
                {
                    if (!p.HasCoordinates) continue;
                    double mz = _project.Is3DViewMode ? (SampleTerrainGridZ(p.MskE, p.MskN) - _baseElevationZ + 1.5) : 0;
                    var sp = WorldToScreen(p.MskE, p.MskN, mz);
                    double d = Math.Sqrt(Math.Pow(pos.X - sp.SX, 2) + Math.Pow(pos.Y - sp.SY, 2));

                    if (d < bestPx)
                    {
                        bestPx = d;
                        hitPhoto = new FieldMediaItem
                        {
                            FilePath = p.FilePath,
                            FileName = p.FileName,
                            CapturedAt = p.CapturedAtUtc,
                            MskX = p.MskE - se,
                            MskY = p.MskN - sn,
                            HeadingDeg = p.PoseHeadingDeg,
                            MediaType = p.IsEquirectangular360 ? "360" : "GoPro"
                        };
                    }
                }

                if (hitPhoto != null)
                {
                    if (!File.Exists(hitPhoto.FilePath))
                    {
                        TxtStatus.Text = $"Файл не найден на диске: {hitPhoto.FilePath}";
                        return;
                    }

                    FieldMediaEngine.SetActiveMediaSelection(hitPhoto.FilePath, hitPhoto.CapturedAt);
                    TxtStatus.Text = $"Открываю фото: {hitPhoto.FileName}";
                    OpenMediaInBuiltInViewer(hitPhoto);
                    return;
                }
            }

            if (_isBoxSelecting)
            {
                _isBoxSelecting = false;
                bool crossing = _boxCurrentScreen.X < _boxStartScreen.X;
                ApplyBoxSelection(crossing);
                CadCanvas.ReleaseMouseCapture();
                CadCanvas.InvalidateVisual();
                return;
            }

            if (_isLassoSelecting)
            {
                _isLassoSelecting = false;
                bool crossing = _lassoWorld.Count > 1 && _lassoWorld[_lassoWorld.Count - 1].X < _lassoWorld[0].X;
                ApplyLassoSelection(crossing);
                _lassoWorld.Clear();
                CadCanvas.ReleaseMouseCapture();
                CadCanvas.InvalidateVisual();
                return;
            }
            bool wasClick = Hypot2D(pos.X - _mouseDownPos.X, pos.Y - _mouseDownPos.Y) < 5.0;
            _isPanning = false; _isRotating3D = false; _isDraggingGizmo = false;
            if (_draggedVertexIndex >= 0 && _selectedEntity != null) { _draggedVertexIndex = -1; ShowEntityBanner(_selectedEntity); }
            CadCanvas.ReleaseMouseCapture();

            if (_isDrawingLasso3D && e.ChangedButton == MouseButton.Left)
            {
                _isDrawingLasso3D = false;
                BtnDrawFragment3D.Content = "🖍 Фото-3D: участок";
                int inCount = PhotogrammetryEngine.GetMediaInFragmentOrAll(_project).Length;

                TxtStatus.Text = $"Контур-карандаш 3D-фрагмента замкнут ({PhotogrammetryEngine.FragmentLassoPolygon.Count} точек, попало снимков: {inCount}). Нажмите «📷 Фото-3D».";
                CadCanvas.InvalidateVisual();
                return;
            }

            double wx = (pos.X - _panX) / _zoom, wy = -(pos.Y - _panY) / _zoom;
            var snapPt = _activeSnapPoint.HasValue ? (_activeSnapPoint.Value.X, _activeSnapPoint.Value.Y) : (wx, wy);

            if (wasClick && e.ChangedButton == MouseButton.Right && !_project.Is3DViewMode)
            {
                if (_toolMode == CanvasToolMode.DrawPolyline && _draftPoints.Count >= 2)
                {
                    bool stage3Manual = _isStage3ManualDrawMode;
                    var finalDraftPoints = _draftPoints.ToList();
                    int clickedPointCount = finalDraftPoints.Count;
                    bool manualContourClosed = false;
                    if (stage3Manual && finalDraftPoints.Count >= 3)
                    {
                        var first = finalDraftPoints[0];
                        var last = finalDraftPoints[^1];
                        if (Hypot2D(last.X - first.X, last.Y - first.Y) > 0.05)
                            finalDraftPoints.Add(first);
                        manualContourClosed = true;
                    }

                    PushUndo(stage3Manual ? "Ручной 2D-контур этапа 3" : "Полилиния");
                    var newEnt = stage3Manual
                        ? new CadPolylineEntity
                        {
                            LayerName = "VISION_UNDERLAY_GUIDE_STAGE3",
                            NetworkType = "Ручной 2D-контур — требует проверки",
                            Material = "RASTER_STAGE3_MANUAL_CONTOUR",
                            BlockName = "VISION_GUIDE_STAGE3_MANUAL_TEMP",
                            FieldSemantics = "RASTER|STAGE=3|MANUAL_DRAW|STAGE3=MANUAL_REVIEW",
                            WorkStatus = EngineeringWorkStatus.Existing,
                            IsEngineeringNetwork = false,
                            IsUserEdited = true,
                            IsVisible = true
                        }
                        : new CadPolylineEntity
                        {
                            LayerName = "ПР_Новая_линия",
                            NetworkType = "Проектируемый объект / Трасса",
                            WorkStatus = EngineeringWorkStatus.Projected,
                            IsEngineeringNetwork = true,
                            IsUserEdited = true
                        };
                    foreach (var p in finalDraftPoints)
                    {
                        newEnt.Points.Add(p);
                        newEnt.PointZ.Add(stage3Manual ? 0.0 : SampleTerrainGridZ(p.X, p.Y));
                    }
                    int draftCount = finalDraftPoints.Count;
                    double draftLen = 0;
                    for (int i = 1; i < finalDraftPoints.Count; i++)
                        draftLen += Math.Sqrt(Math.Pow(finalDraftPoints[i].X - finalDraftPoints[i - 1].X, 2) +
                                              Math.Pow(finalDraftPoints[i].Y - finalDraftPoints[i - 1].Y, 2));
                    _project.CadEntities.Add(newEnt); _project.RebuildLayerStatesFromEntities(); FilterLayersList();
                    _selectionSet.Clear();
                    _selectedEntity = newEnt; ShowEntityBanner(newEnt); _draftPoints.Clear(); _toolMode = CanvasToolMode.None;
                    _isStage3ManualDrawMode = false;
                    if (BtnDrawStage3Contour != null) BtnDrawStage3Contour.Content = "✏ Дорисовать 2D";
                    CadCanvas.InvalidateVisual();
                    if (stage3Manual)
                    {
                        string closureNote = manualContourClosed
                            ? "Контур автоматически замкнут."
                            : "Создан открытый 2D-фрагмент.";
                        TxtStatus.Text = $"Ручной 2D-контур создан: {draftLen:N1} м, отмечено вершин {clickedPointCount}. {closureNote} Он сохранён отдельно и ожидает подтверждения.";
                        UiSpotlightHighlighter.Highlight(BtnConfirmStage2,
                            "Контур завершён и выбран. Проверьте его геометрию, затем подтвердите 2D-контур.",
                            TxtStatus);
                    }
                    else
                    {
                        TxtStatus.Text = $"Линия создана: {draftLen:N0} м, точек {draftCount}, слой ПР_Новая_линия.";
                        SetNextStep("нажмите «🛤 Мастер трассы» или выберите «🛣 Трасса → Мастер трассы».");
                        if (draftLen >= 20 &&
                            MessageBox.Show($"Линия создана: длина {draftLen:N0} м, точек {draftCount}.\n\n" +
                                            "Спроектировать дорогу по этой линии сейчас?",
                                "Ось трассы", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                            BtnRouteMaster_Click(this, new RoutedEventArgs());
                    }
                    return;
                }
                if (_toolMode == CanvasToolMode.SetBoundaryPolygon && _draftPoints.Count >= 3)
                {
                    _project.ProjectBoundaryPolygon.Clear(); _project.ProjectBoundaryPolygon.AddRange(_draftPoints); _draftPoints.Clear(); _toolMode = CanvasToolMode.None; TrimProjectToBoundary(); return;
                }
            }

            if (wasClick && e.ChangedButton == MouseButton.Left)
            {
                if (!_project.Is3DViewMode && _isCrossSectionMode)
                {
                    _sectionLinePts.Add((wx, wy));
                    if (_sectionLinePts.Count >= 2)
                    {
                        _isCrossSectionMode = false;
                        CrossSectionPanel.Visibility = Visibility.Visible;
                        CrossSectionCanvas.InvalidateVisual();
                        TxtStatus.Text = "Поперечник построен.";
                    }
                    CadCanvas.InvalidateVisual();
                    return;
                }
                if (!_project.Is3DViewMode && (_toolMode == CanvasToolMode.DrawPolyline || _toolMode == CanvasToolMode.SetBoundaryPolygon)) { _draftPoints.Add(snapPt); CadCanvas.InvalidateVisual(); return; }
                if (!_project.Is3DViewMode && _toolMode == CanvasToolMode.TrimEntity)
                {
                    SelectEntityAtScreenPoint((float)pos.X, (float)pos.Y);
                    if (_selectedEntity != null && _selectedEntity.Points.Count > 2)
                    {
                        PushUndo("Обрезка крайнего сегмента");
                        _selectedEntity.Points.RemoveAt(_selectedEntity.Points.Count - 1);
                        _selectedEntity.IsUserEdited = true;
                        ShowEntityBanner(_selectedEntity);
                        CadCanvas.InvalidateVisual();
                    }
                    _toolMode = CanvasToolMode.None; return;
                }
                if (_calibrateStep == 1) { _calibPoint1 = (wx, wy); _calibrateStep = 2; BtnCalibrateSatellite.Content = "2) Клик на DWG..."; return; }
                if (_calibrateStep == 2)
                {
                    // Единый сдвиг: двигает и спутник, и наземную съёмку относительно чертежа
                    double deltaE = wx - _calibPoint1.X;
                    double deltaN = wy - _calibPoint1.Y;

                    GeoAndRasterEngine.MskParams.UserShiftE += deltaE;
                    GeoAndRasterEngine.MskParams.UserShiftN += deltaN;
                    _project.SatelliteCalibrationShiftE = GeoAndRasterEngine.MskParams.UserShiftE;
                    _project.SatelliteCalibrationShiftN = GeoAndRasterEngine.MskParams.UserShiftN;

                    _calibrateStep = 0;
                    BtnCalibrateSatellite.Content = "Привязать";
                    Invalidate3DTerrainTexture();
                    CadCanvas.InvalidateVisual();

                    PersistActiveProjectAfterSatelliteCalibration();
                    if (string.IsNullOrWhiteSpace(_currentProjectFilePath))
                        TxtStatus.Text = $"Привязка применена: ΔE={GeoAndRasterEngine.MskParams.UserShiftE:F2} м, " +
                                         $"ΔN={GeoAndRasterEngine.MskParams.UserShiftN:F2} м. Для сохранения после перезапуска сначала сохраните проект.";
                    return;
                }
                if (_project.CadEntities.Count > 0) SelectEntityAtScreenPoint((float)pos.X, (float)pos.Y);
                if (e.ClickCount == 2 && _selectedEntity != null && _variantMap.ContainsKey(_selectedEntity))
                {
                    BtnApplySelectedVariant_Click(sender, e);
                    return;
                }
            }
        }


        private void ChkShowTextLabels_Changed(object sender, RoutedEventArgs e) => CadCanvas?.InvalidateVisual();
        private void ChkShowGroundMedia_Changed(object sender, RoutedEventArgs e)
        {
            GroundMediaEngine.ShowVideoGpsTracks = ChkShowGroundMedia?.IsChecked == true;
            CadCanvas?.InvalidateVisual();
        }

        /// <summary>Отметки и пикетаж вдоль построенной оси дороги.</summary>
        private void DrawRoadAxisLabels(SKCanvas canvas)
        {
            var axis = _project.CadEntities.FirstOrDefault(e => e.LayerName == "ПР_Трасса_оптимум");
            if (axis == null || axis.Points.Count < 2) return;
            using var font = new SKFont(SKTypeface.Default, 10f);
            using var paint = new SKPaint { Color = new SKColor(253, 230, 138, 245), IsAntialias = true };
            using var stationPaint = new SKPaint { Color = new SKColor(226, 232, 240, 220), IsAntialias = true };
            double acc = 0, next = 0;
            for (int i = 0; i < axis.Points.Count; i++)
            {
                if (i > 0)
                    acc += Math.Sqrt(Math.Pow(axis.Points[i].X - axis.Points[i - 1].X, 2) +
                                     Math.Pow(axis.Points[i].Y - axis.Points[i - 1].Y, 2));
                if (acc < next) continue;
                next += 50;
                var p = axis.Points[i];
                double z = SampleTerrainGridZ(p.X, p.Y);
                var s = WorldToScreen(p.X, p.Y, 0);
                canvas.DrawText($"{z:F2}", s.SX + 6, s.SY - 8, SKTextAlign.Left, font, paint);
                double pk = Math.Floor(acc / 100);
                canvas.DrawText($"ПК{pk:F0}+{acc - pk * 100:F0}", s.SX + 6, s.SY + 10, SKTextAlign.Left, font, stationPaint);
            }
        }

        /// <summary>Схематические трассы перекладки сетей вдоль границы коридора.</summary>
        private void AddRelocationGeometry(RelocationPlan plan, List<(double E, double N)> axis, double roadWidth)
        {
            double shift = roadWidth / 2.0 + 6.0;
            foreach (var item in plan.Items)
            {
                if (item.Affected.Count < 2) continue;
                var moved = new List<(double E, double N)>();
                foreach (var p in item.Affected)
                {
                    double bestD = double.MaxValue, side = 1;
                    (double E, double N) proj = axis[0];
                    for (int i = 1; i < axis.Count; i++)
                    {
                        double dx = axis[i].E - axis[i - 1].E, dy = axis[i].N - axis[i - 1].N;
                        double len2 = dx * dx + dy * dy;
                        if (len2 < 1e-9) continue;
                        double t = Math.Clamp(((p.E - axis[i - 1].E) * dx + (p.N - axis[i - 1].N) * dy) / len2, 0, 1);
                        double pe = axis[i - 1].E + dx * t, pn = axis[i - 1].N + dy * t;
                        double d = Math.Pow(p.E - pe, 2) + Math.Pow(p.N - pn, 2);
                        if (d < bestD)
                        {
                            bestD = d; proj = (pe, pn);
                            side = Math.Sign(dx * (p.N - pn) - dy * (p.E - pe));
                            if (side == 0) side = 1;
                        }
                    }
                    double vx = p.E - proj.E, vy = p.N - proj.N;
                    double vlen = Math.Sqrt(vx * vx + vy * vy);
                    if (vlen < 0.01) { vx = 0; vy = 1; vlen = 1; }
                    moved.Add((proj.E + vx / vlen * shift, proj.N + vy / vlen * shift));
                }
                var ent = new CadPolylineEntity
                {
                    LayerName = "ПР_Перекладка",
                    NetworkType = item.Type,
                    WorkStatus = EngineeringWorkStatus.Projected,
                    IsUserEdited = true,
                    IsEngineeringNetwork = true
                };
                foreach (var p in moved) ent.Points.Add(p);
                _project.CadEntities.Add(ent);
            }
        }

        /// <summary>Откосы насыпи/выемки по кромкам дороги.</summary>
        private void AddSlopeGeometry(List<(double E, double N)> axis, double roadWidth)
        {
            double edgeOff = roadWidth / 2.0 + 2.0;
            for (int side = -1; side <= 1; side += 2)
            {
                var edge = RoadBodyEngine.Offset(axis, side * edgeOff);
                var outer = RoadBodyEngine.Offset(axis, side * (edgeOff + 5.0));
                int start = -1; bool fill = false;
                void Close(int end)
                {
                    if (start < 0 || end - start < 2) { start = -1; return; }
                    var el = new CadPolylineEntity
                    {
                        LayerName = fill ? "ПР_Откос_Насыпь" : "ПР_Откос_Выемка",
                        NetworkType = "Земляное полотно",
                        WorkStatus = EngineeringWorkStatus.Projected,
                        IsUserEdited = true
                    };
                    for (int k = start; k <= end && k < edge.Count; k++) el.Points.Add(edge[k]);
                    _project.CadEntities.Add(el);
                    start = -1;
                }
                for (int i = 0; i < Math.Min(edge.Count, outer.Count); i++)
                {
                    double zEdge = SampleTerrainGridZ(edge[i].E, edge[i].N);
                    double zOut = SampleTerrainGridZ(outer[i].E, outer[i].N);
                    if (Math.Abs(zEdge - zOut) >= 0.45)
                    {
                        if (start < 0) { start = i; fill = zEdge > zOut; }
                    }
                    else if (start >= 0) Close(i - 1);
                }
                Close(Math.Min(edge.Count, outer.Count) - 1);
            }
        }

        /// <summary>Легенда проектной дороги и нормативы прямо на плане.</summary>
        private void DrawRoadLegend(SKCanvas canvas, int width, int height)
        {
            if (_lastRouteVariants.Count == 0 || _lastRoadWidth <= 0) return;
            float x = 12, y = height - 158, bw = 286, bh = 146;
            using var bg = new SKPaint { Color = new SKColor(15, 23, 42, 225), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var border = new SKPaint { Color = new SKColor(96, 165, 250), StrokeWidth = 1.2f, Style = SKPaintStyle.Stroke, IsAntialias = true };
            canvas.DrawRoundRect(new SKRect(x, y, x + bw, y + bh), 7, 7, bg);
            canvas.DrawRoundRect(new SKRect(x, y, x + bw, y + bh), 7, 7, border);

            using var font = new SKFont(SKTypeface.Default, 10f);
            using var titleFont = new SKFont(SKTypeface.Default, 11f);
            using var text = new SKPaint { Color = new SKColor(226, 232, 240), IsAntialias = true };
            using var dim = new SKPaint { Color = new SKColor(148, 163, 184), IsAntialias = true };
            canvas.DrawText("ПРОЕКТНАЯ ДОРОГА", x + 10, y + 17, SKTextAlign.Left, titleFont, text);

            var rows = new (string Name, SKColor Color)[]
            {
                ("Ось / кромки", new SKColor(253, 224, 71)),
                ("Обочины", new SKColor(234, 179, 8)),
                ("Полоса отвода", new SKColor(244, 114, 182)),
                ("Ливнёвка / лотки", new SKColor(34, 211, 238)),
                ("Подпорные стены", new SKColor(251, 113, 133)),
                ("Освещение / кабель", new SKColor(251, 146, 60))
            };
            float yy = y + 30;
            foreach (var row in rows)
            {
                using var swatch = new SKPaint { Color = row.Color, Style = SKPaintStyle.Fill };
                canvas.DrawRect(x + 10, yy - 7, 10, 7, swatch);
                canvas.DrawText(row.Name, x + 26, yy, SKTextAlign.Left, font, dim);
                yy += 15;
            }
            canvas.DrawText($"Кат. {_designCategory} · {_designSpeedKmh:F0} км/ч", x + 10, y + bh - 26, SKTextAlign.Left, font, text);
            canvas.DrawText($"Г-{_lastRoadWidth:F1} · R≥{_designMinRadiusM:F0} м · i≤{_designMaxGradePermille:F0}‰",
                x + 10, y + bh - 12, SKTextAlign.Left, font, text);
        }

        /// <summary>Надписи из DXF (отметки, подписи): рисуем поверх чертежа с отсечением по экрану.</summary>
        private void DrawImportedTextLabels(SKCanvas canvas, HashSet<string> hiddenLayers)
        {
            if (_project.Is3DViewMode || _project.TextLabels.Count == 0) return;
            if (ChkShowTextLabels?.IsChecked != true) return;
            if (_zoom < 0.015) return;

            var clip = canvas.DeviceClipBounds;
            var fonts = new Dictionary<int, SKFont>();
            using var elevPaint = new SKPaint { Color = new SKColor(253, 230, 138, 240), IsAntialias = true };
            using var notePaint = new SKPaint { Color = new SKColor(203, 213, 225, 230), IsAntialias = true };

            SKFont Font(float size)
            {
                int key = (int)Math.Round(size);
                if (!fonts.TryGetValue(key, out var f))
                {
                    f = new SKFont(SKTypeface.Default, key);
                    fonts[key] = f;
                }
                return f;
            }

            int step = _project.TextLabels.Count > 5000 ? 2 : 1;
            var occupied = new HashSet<(int, int)>();
            for (int i = 0; i < _project.TextLabels.Count; i += step)
            {
                var label = _project.TextLabels[i];
                if (!label.IsVisible) continue;
                bool isTabletLabel = label.LayerName.StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase);
                if (isTabletLabel && ChkShowAdminTablets?.IsChecked != true) continue;
                if (string.IsNullOrWhiteSpace(label.Text)) continue;
                string labelText = label.Text.Trim();
                // Поля AutoCAD (%NUMBER%, ELEVATION%%, Габарит1%%) — это не отметки, а нераскрытые шаблоны
                if (labelText.Contains('%') ||
                    labelText.Contains("ELEVATION", StringComparison.OrdinalIgnoreCase) ||
                    labelText.Contains("NUMBER", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.IsNullOrEmpty(label.LayerName) && hiddenLayers.Contains(label.LayerName)) continue;

                var displayLabelPoint = GetDisplayCoordinates(label.LayerName, label.X, label.Y);
                var s = WorldToScreen(displayLabelPoint.X, displayLabelPoint.Y, 0);
                if (s.SX < clip.Left - 40 || s.SX > clip.Right + 40 || s.SY < clip.Top - 20 || s.SY > clip.Bottom + 20) continue;

                // не рисуем надписи «друг на друге»
                if (!occupied.Add(((int)(s.SX / 70f), (int)(s.SY / 15f)))) continue;

                float size = (float)Math.Clamp((label.Height > 0 ? label.Height : 1.5) * _zoom, 7.0, 15.0);
                string text = label.Text.Length > 40 ? label.Text[..40] : label.Text;
                bool numeric = IsNumericElevationLabel(text);
                canvas.DrawText(text, s.SX, s.SY, SKTextAlign.Left, Font(size), numeric ? elevPaint : notePaint);
            }

            foreach (var f in fonts.Values) f.Dispose();
        }

        private static bool IsNumericElevationLabel(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > 16) return false;
            int digits = 0;
            foreach (char c in text)
            {
                if (char.IsDigit(c)) { digits++; continue; }
                if (c is ',' or '.' or '+' or '-' or ' ' or 'м' or 'M' or 'm') continue;
                return false;
            }
            return digits >= 2;
        }

        private static SKColor GetPdfStandardNetworkColor(CadPolylineEntity ent)
        {
            string layerLow = ent.LayerName?.ToLowerInvariant() ?? string.Empty;
            if (layerLow.StartsWith("пр_вариант"))
            {
                if (layerLow.EndsWith("_1")) return new SKColor(52, 211, 153);
                if (layerLow.EndsWith("_2")) return new SKColor(56, 189, 248);
                if (layerLow.EndsWith("_3")) return new SKColor(251, 191, 36);
                if (layerLow.EndsWith("_4")) return new SKColor(244, 114, 182);
                return new SKColor(167, 139, 250);
            }
            if (ent.IsProposedOptimization) return new SKColor(52, 211, 153);
            string t = ent.NetworkType, l = ent.LayerName.ToLowerInvariant();

            // Проектные слои дороги — яркие, чтобы читались поверх съёмки
            if (l.StartsWith("пр_"))
            {
                if (l.Contains("ось") || l.Contains("трасса_оптимум")) return new SKColor(253, 224, 71);
                if (l.Contains("кромка")) return new SKColor(248, 250, 252);
                if (l.Contains("обочина")) return new SKColor(234, 179, 8);
                if (l.Contains("полосаотвода")) return new SKColor(244, 114, 182);
                if (l.Contains("подпорная")) return new SKColor(251, 113, 133);
                if (l.Contains("ливнев") || l.Contains("лоток")) return new SKColor(34, 211, 238);
                if (l.Contains("выпуск")) return new SKColor(59, 130, 246);
                if (l.Contains("кабель")) return new SKColor(251, 146, 60);
                if (l.Contains("перекладка")) return new SKColor(250, 204, 21);
                if (l.Contains("откос")) return new SKColor(180, 140, 90);
                if (l.Contains("освещ")) return new SKColor(253, 224, 71);
                if (l.Contains("дождепри")) return new SKColor(34, 211, 238);
            }

            if (t.Contains("Электросети")) return new SKColor(239, 68, 68);
            if (t.Contains("Тепловые")) return new SKColor(255, 122, 0);
            if (t.Contains("связи")) return new SKColor(34, 197, 94);
            if (t.Contains("Ливневая")) return new SKColor(6, 182, 212);
            if (t.Contains("Канализация (К1)")) return new SKColor(217, 119, 6);
            if (t.Contains("Водопровод")) return new SKColor(59, 130, 246);
            if (t.Contains("Газопровод")) return new SKColor(250, 204, 21);
            if (l.Contains("границ") || l.Contains("съёмк") || l.Contains("съемк")) return new SKColor(217, 70, 239);
            if (l.Contains("рельеф") || l.Contains("горизонт") || l.Contains("отметк") || l.Contains("поверхн") || l.Contains("гориз"))
                return new SKColor(125, 175, 205);
            if (t == "Автомобильная дорога") return new SKColor(175, 180, 190);
            return new SKColor(148, 163, 184);
        }
        private void CadCanvas_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            bool fast = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
            float step = fast ? 1.75f : 1.32f;
            float factor = e.Delta > 0 ? step : (1.0f / step);
            float newZoom = Math.Clamp(_zoom * factor, 1e-4f, 120.0f);
            float actualFactor = newZoom / Math.Max(1e-6f, _zoom);
            var pos = GetCanvasPixelPos(e);
            _panX = (float)pos.X - ((float)pos.X - _panX) * actualFactor;
            _panY = (float)pos.Y - ((float)pos.Y - _panY) * actualFactor;
            _zoom = newZoom;
            CadCanvas.InvalidateVisual();
        }


      

        private CadPolylineEntity? FindClosestEntity(IEnumerable<CadPolylineEntity> entities, float sx, float sy, double maxDist)
        {
            CadPolylineEntity? best = null; double bestDist = maxDist;
            foreach (var ent in entities)
            {
                double depth = GetEntityDepthMeters(ent);
                if (ent.Points.Count == 1)
                {
                    var display = GetDisplayCoordinates(ent.LayerName, ent.Points[0].X, ent.Points[0].Y);
                    var pointScreen = WorldToScreen(display.X, display.Y, GetVertexGroundZ(ent, 0) - depth);
                    double pointDistance = Hypot2D(sx - pointScreen.SX, sy - pointScreen.SY);
                    if (pointDistance < bestDist) { bestDist = pointDistance; best = ent; }
                    continue;
                }
                for (int i = 0; i < ent.Points.Count - 1; i++)
                {
                    var raw1 = ent.Points[i];
                    var raw2 = ent.Points[i + 1];
                    var display1 = GetDisplayCoordinates(ent.LayerName, raw1.X, raw1.Y);
                    var display2 = GetDisplayCoordinates(ent.LayerName, raw2.X, raw2.Y);
                    var p1 = WorldToScreen(display1.X, display1.Y, GetVertexGroundZ(ent, i) - depth);
                    var p2 = WorldToScreen(display2.X, display2.Y, GetVertexGroundZ(ent, i + 1) - depth);
                    double d = DistancePointToSegment(sx, sy, p1.SX, p1.SY, p2.SX, p2.SY);
                    if (d < bestDist) { bestDist = d; best = ent; }
                }
            }
            return best;
        }

        private static double DistancePointToSegment(double px, double py, double x1, double y1, double x2, double y2)
        {
            double dx = x2 - x1, dy = y2 - y1, lenSq = dx * dx + dy * dy;
            if (lenSq < 1e-6) return Hypot2D(px - x1, py - y1);
            double t = Math.Clamp(((px - x1) * dx + (py - y1) * dy) / lenSq, 0.0, 1.0);
            return Hypot2D(px - (x1 + t * dx), py - (y1 + t * dy));
        }
        private static double Hypot2D(double dx, double dy) => Math.Sqrt(dx * dx + dy * dy);
        private System.Threading.CancellationTokenSource? _harvestCts;

        private async void BtnHarvestDossier_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFolderDialog
            {
                Title = "Выберите корневую папку комплекта ПД и изысканий (с подпапками и изм.)"
            };
            if (dlg.ShowDialog() != true) return;

            _harvestCts?.Cancel();
            _harvestCts = new System.Threading.CancellationTokenSource();
            var token = _harvestCts.Token;

            StartBusy("Проверка комплекта ПД для экспертизы…", "Анализ томов, расчётов, шифров и нормативов...");
            try
            {
                var progress = new Progress<(int Done, int Total, string Current)>(p =>
                {
                    if (OverlayProgressBar != null)
                    {
                        OverlayProgressBar.IsIndeterminate = false;
                        OverlayProgressBar.Maximum = Math.Max(1, p.Total);
                        OverlayProgressBar.Value = p.Done;
                    }
                    if (TxtOverlayTitle != null)
                        TxtOverlayTitle.Text = $"Проверка томов ПД: {p.Done} из {p.Total}";
                    if (TxtOverlayDetail != null)
                        TxtOverlayDetail.Text = p.Current;
                });

                var (harvest, audit) = await Task.Run(() =>
                {
                    // Та же сшивка перед аудитом: выгрузка ведомости без предварительного «Аудита»
                    UniversalFileImporter.StitchCadSegments(_project);

                    DossierHarvestResult h = (_project.SourceFiles.Count > 0 && _project.ReportSections.Count > 0)
                        ? BuildHarvestFromLoadedProject(_project, dlg.FolderName)
                        : DossierHarvesterEngine.HarvestFolder(dlg.FolderName, progress, token);

                    var a = TechnicalAuditEngine.RunFullTechnicalAudit(h, token, _project);
                    return (h, a);
                }, token);

                StopBusy();

                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmm");
                string mdPath = Path.Combine(dlg.FolderName, $"Пакет_ПД_для_ИИ_{stamp}.md");
                string docxPath = Path.Combine(dlg.FolderName, $"Ведомость_исправлений_экспертиза_{stamp}.docx");
                string xlsxPath = Path.Combine(dlg.FolderName, $"Ведомость_исправлений_экспертиза_{stamp}.xlsx");

                if (string.IsNullOrWhiteSpace(harvest.MarkdownReport))
                    harvest.MarkdownReport = BuildFallbackPipelineMarkdown(harvest, audit);

                await File.WriteAllTextAsync(mdPath, harvest.MarkdownReport, System.Text.Encoding.UTF8);
                TechnicalAuditEngine.ExportToDocx(docxPath, audit, harvest);
                TechnicalAuditEngine.ExportToExcel(xlsxPath, audit, harvest);

                int crit = audit.Items.Count(i => i.Risk == ExpertiseRiskLevel.CriticalRefusal);
                int bord = audit.Items.Count(i => i.Risk == ExpertiseRiskLevel.BorderlineMargin);
                TxtStatus.Text = $"Проверка завершена: критичных {crit}, на грани допуска {bord}. Сохранены Word, Excel и MD.";

                ShowRemediationWindow(harvest, audit, docxPath, xlsxPath, mdPath);
            }
            catch (OperationCanceledException)
            {
                StopBusy();
                TxtStatus.Text = "Проверка комплекта ПД остановлена.";
            }
            catch (Exception ex)
            {
                StopBusy();
                MessageBox.Show("Ошибка при проверке комплекта ПД:\n" + ex.Message, "Проверка ПД");
            }
        }

        private void ShowRemediationWindow(
            DossierHarvestResult harvest,
            TechnicalAuditReport audit,
            string docxPath,
            string xlsxPath,
            string mdPath)
        {
            var sortedItems = audit.Items
                .OrderBy(i => i.Risk)
                .ThenBy(i => i.Category)
                .ToList();

            var dlg = new Window
            {
                Title = $"🔍 Ведомость исправлений для экспертизы — шифр {audit.MainProjectCode}",
                Width = 1180,
                Height = 750,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(20, 24, 31)),
                Foreground = System.Windows.Media.Brushes.White
            };

            var root = new Grid { Margin = new Thickness(12) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.45, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.0, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            int crit = sortedItems.Count(i => i.Risk == ExpertiseRiskLevel.CriticalRefusal);
            int bord = sortedItems.Count(i => i.Risk == ExpertiseRiskLevel.BorderlineMargin);
            int edit = sortedItems.Count(i => i.Risk == ExpertiseRiskLevel.EditorialAndSync);

            var header = new TextBlock
            {
                Text = $"Шифр проекта: {audit.MainProjectCode} | Проверено томов: {harvest.ActiveVolumes.Count} | " +
                       $"🔴 Критично: {crit}   🟠 На грани допуска: {bord}   🟡 Оформление/увязка: {edit}",
                FontSize = 13,
                FontWeight = FontWeights.Bold,
                Foreground = System.Windows.Media.Brushes.LightSkyBlue,
                Margin = new Thickness(0, 0, 0, 8)
            };
            Grid.SetRow(header, 0);
            root.Children.Add(header);

            var headerStyle = new Style(typeof(System.Windows.Controls.Primitives.DataGridColumnHeader));
            headerStyle.Setters.Add(new Setter(Control.BackgroundProperty, new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 41, 59))));
            headerStyle.Setters.Add(new Setter(Control.ForegroundProperty, System.Windows.Media.Brushes.White));
            headerStyle.Setters.Add(new Setter(Control.FontWeightProperty, FontWeights.Bold));
            headerStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 6, 8, 6)));
            headerStyle.Setters.Add(new Setter(Control.BorderBrushProperty, new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(71, 85, 105))));
            headerStyle.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0, 0, 1, 1)));

            var grid = new DataGrid
            {
                ItemsSource = sortedItems,
                AutoGenerateColumns = false,
                CanUserAddRows = false,
                ColumnHeaderStyle = headerStyle,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(28, 34, 46)),
                Foreground = System.Windows.Media.Brushes.White,
                RowBackground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(28, 34, 46)),
                AlternatingRowBackground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(35, 42, 56)),
                GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                HeadersVisibility = DataGridHeadersVisibility.Column
            };

            grid.LoadingRow += (_, args) =>
            {
                if (args.Row.Item is RemediationItem item)
                {
                    args.Row.Foreground = item.Risk switch
                    {
                        ExpertiseRiskLevel.CriticalRefusal => new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(252, 165, 165)),
                        ExpertiseRiskLevel.BorderlineMargin => new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(253, 186, 116)),
                        _ => new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(253, 224, 71))
                    };
                }
            };

            grid.Columns.Add(new DataGridCheckBoxColumn { Header = "В работу", Binding = new Binding("IsSelectedForFix"), Width = 68 });
            grid.Columns.Add(new DataGridTextColumn { Header = "Раздел / Риск", Binding = new Binding("Category"), Width = 250, IsReadOnly = true });
            grid.Columns.Add(new DataGridTextColumn { Header = "Где находится", Binding = new Binding("Location"), Width = 260, IsReadOnly = true });
            grid.Columns.Add(new DataGridTextColumn { Header = "Что найдено (ошибка)", Binding = new Binding("FoundIssue"), Width = 550, IsReadOnly = true });

            var tabs = new TabControl
            {
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(20, 24, 31)),
                Foreground = System.Windows.Media.Brushes.White,
                BorderThickness = new Thickness(0)
            };
            tabs.Items.Add(new TabItem { Header = $"📋 Тома, расчёты и сметы ({sortedItems.Count})", Content = grid });

            var dxfGrid = new DataGrid
            {
                ItemsSource = audit.DxfFindings,
                AutoGenerateColumns = false,
                CanUserAddRows = false,
                ColumnHeaderStyle = headerStyle,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(28, 34, 46)),
                Foreground = System.Windows.Media.Brushes.White,
                RowBackground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(28, 34, 46)),
                AlternatingRowBackground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(35, 42, 56)),
                GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
                HeadersVisibility = DataGridHeadersVisibility.Column
            };
            dxfGrid.Columns.Add(new DataGridTextColumn { Header = "Файл DXF", Binding = new Binding("FileName"), Width = 200, IsReadOnly = true });
            dxfGrid.Columns.Add(new DataGridTextColumn { Header = "Слой", Binding = new Binding("LayerName"), Width = 170, IsReadOnly = true });
            dxfGrid.Columns.Add(new DataGridTextColumn { Header = "Тип дефекта", Binding = new Binding("DefectType"), Width = 240, IsReadOnly = true });
            dxfGrid.Columns.Add(new DataGridTextColumn { Header = "Координаты МСК-25", Binding = new Binding("CoordinatesMsk25"), Width = 190, IsReadOnly = true });
            dxfGrid.Columns.Add(new DataGridTextColumn { Header = "Описание", Binding = new Binding("Description"), Width = 320, IsReadOnly = true });
            tabs.Items.Add(new TabItem { Header = $"📐 Чертежи DXF ({audit.DxfFindings.Count})", Content = dxfGrid });

            Grid.SetRow(tabs, 1);
            root.Children.Add(tabs);

            var detailsBox = new RichTextBox
            {
                IsReadOnly = true,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(15, 18, 24)),
                Foreground = System.Windows.Media.Brushes.White,
                Padding = new Thickness(10),
                Margin = new Thickness(0, 8, 0, 8),
                FontSize = 12.5,
                BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(51, 65, 85)),
                BorderThickness = new Thickness(1)
            };
            Grid.SetRow(detailsBox, 2);
            root.Children.Add(detailsBox);

            string CleanMd(string s) => (s ?? string.Empty).Replace("**", "").Replace("`", "");

            void ShowLiveContextInViewer(RemediationItem it)
            {
                var doc = new System.Windows.Documents.FlowDocument
                {
                    PagePadding = new Thickness(2),
                    FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
                    FontSize = 12.5
                };

                void AddBlock(string title, string body, System.Windows.Media.Brush titleBrush)
                {
                    var p = new System.Windows.Documents.Paragraph { Margin = new Thickness(0, 0, 0, 6) };
                    p.Inlines.Add(new System.Windows.Documents.Run(title + " ") { FontWeight = FontWeights.Bold, Foreground = titleBrush });
                    p.Inlines.Add(new System.Windows.Documents.Run(CleanMd(body)) { Foreground = System.Windows.Media.Brushes.WhiteSmoke });
                    doc.Blocks.Add(p);
                }

                AddBlock("📌 РАЗДЕЛ / АДРЕС:", $"{it.Category}  |  {it.Location}", System.Windows.Media.Brushes.LightSkyBlue);
                AddBlock("❌ СУТЬ ОШИБКИ:", it.FoundIssue, System.Windows.Media.Brushes.Salmon);
                AddBlock("✅ КАК ДОЛЖНО БЫТЬ:", it.HowItShouldBe, System.Windows.Media.Brushes.LightGreen);
                AddBlock("🛠 ЧТО ИСПРАВИТЬ:", it.ActionToFix, System.Windows.Media.Brushes.Khaki);

                var vol = harvest.ActiveVolumes.FirstOrDefault(v =>
                    (!string.IsNullOrEmpty(it.FilePath) && string.Equals(v.FilePath, it.FilePath, StringComparison.OrdinalIgnoreCase)) ||
                    it.Location.Contains(v.FileName, StringComparison.OrdinalIgnoreCase));

                string needle = !string.IsNullOrWhiteSpace(it.FindText) ? it.FindText : string.Empty;
                if (vol != null && !string.IsNullOrEmpty(vol.FullText))
                {
                    int idx = !string.IsNullOrEmpty(needle)
                        ? vol.FullText.IndexOf(needle, StringComparison.OrdinalIgnoreCase)
                        : -1;

                    if (idx < 0)
                    {
                        var mToken = System.Text.RegularExpressions.Regex.Match(CleanMd(it.FoundIssue), @"(?:\d{2}\.\d{3}-\d{2}|СНиП\s*[\d.-]+|СП\s*[\d.-]+|«([^»]+)»)");
                        if (mToken.Success)
                        {
                            needle = mToken.Groups[1].Success ? mToken.Groups[1].Value : mToken.Value;
                            idx = vol.FullText.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
                        }
                    }

                    if (idx >= 0)
                    {
                        int from = Math.Max(0, idx - 160);
                        int afterStart = Math.Min(vol.FullText.Length, idx + needle.Length);
                        int afterLen = Math.Min(260, vol.FullText.Length - afterStart);

                        string before = (from > 0 ? "…" : "") + vol.FullText.Substring(from, idx - from);
                        string hit = vol.FullText.Substring(idx, Math.Min(needle.Length, vol.FullText.Length - idx));
                        string after = vol.FullText.Substring(afterStart, afterLen) + (afterStart + afterLen < vol.FullText.Length ? "…" : "");

                        var pCtx = new System.Windows.Documents.Paragraph
                        {
                            Margin = new Thickness(0, 6, 0, 0),
                            Padding = new Thickness(8),
                            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(26, 32, 44))
                        };
                        pCtx.Inlines.Add(new System.Windows.Documents.Run("🔎 ЖИВОЙ ФРАГМЕНТ ИЗ ДОКУМЕНТА (МЕСТО ОШИБКИ ПОДСВЕЧЕНО):\n")
                        {
                            FontWeight = FontWeights.Bold,
                            Foreground = System.Windows.Media.Brushes.Cyan
                        });
                        pCtx.Inlines.Add(new System.Windows.Documents.Run(before) { Foreground = System.Windows.Media.Brushes.LightGray });
                        pCtx.Inlines.Add(new System.Windows.Documents.Run(hit)
                        {
                            FontWeight = FontWeights.Bold,
                            Foreground = System.Windows.Media.Brushes.White,
                            Background = System.Windows.Media.Brushes.Crimson
                        });
                        pCtx.Inlines.Add(new System.Windows.Documents.Run(after) { Foreground = System.Windows.Media.Brushes.LightGray });
                        doc.Blocks.Add(pCtx);
                    }
                }

                detailsBox.Document = doc;
            }

            grid.SelectionChanged += (_, _) =>
            {
                if (grid.SelectedItem is RemediationItem it)
                    ShowLiveContextInViewer(it);
            };

            dxfGrid.SelectionChanged += (_, _) =>
            {
                if (dxfGrid.SelectedItem is DxfAuditFinding df)
                {
                    var doc = new System.Windows.Documents.FlowDocument
                    {
                        PagePadding = new Thickness(2),
                        FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
                        FontSize = 12.5
                    };
                    var p1 = new System.Windows.Documents.Paragraph();
                    p1.Inlines.Add(new System.Windows.Documents.Run("ЧЕРТЁЖ DXF: ") { FontWeight = FontWeights.Bold, Foreground = System.Windows.Media.Brushes.Cyan });
                    p1.Inlines.Add(new System.Windows.Documents.Run($"{df.FileName} | СЛОЙ: {df.LayerName}") { Foreground = System.Windows.Media.Brushes.WhiteSmoke });
                    doc.Blocks.Add(p1);

                    var p2 = new System.Windows.Documents.Paragraph { Margin = new Thickness(0, 6, 0, 6) };
                    p2.Inlines.Add(new System.Windows.Documents.Run("КООРДИНАТЫ МСК-25: ") { FontWeight = FontWeights.Bold, Foreground = System.Windows.Media.Brushes.LightSkyBlue });
                    p2.Inlines.Add(new System.Windows.Documents.Run(df.CoordinatesMsk25)
                    {
                        FontWeight = FontWeights.Bold,
                        Foreground = System.Windows.Media.Brushes.White,
                        Background = System.Windows.Media.Brushes.Crimson
                    });
                    doc.Blocks.Add(p2);

                    var p3 = new System.Windows.Documents.Paragraph();
                    p3.Inlines.Add(new System.Windows.Documents.Run("❌ ДЕФЕКТ ГЕОМЕТРИИ:\n") { FontWeight = FontWeights.Bold, Foreground = System.Windows.Media.Brushes.Salmon });
                    p3.Inlines.Add(new System.Windows.Documents.Run(df.Description) { Foreground = System.Windows.Media.Brushes.WhiteSmoke });
                    doc.Blocks.Add(p3);

                    var p4 = new System.Windows.Documents.Paragraph { Margin = new Thickness(0, 6, 0, 0) };
                    p4.Inlines.Add(new System.Windows.Documents.Run("🛠 РЕКОМЕНДАЦИЯ:\n") { FontWeight = FontWeights.Bold, Foreground = System.Windows.Media.Brushes.Khaki });
                    p4.Inlines.Add(new System.Windows.Documents.Run(df.Recommendation) { Foreground = System.Windows.Media.Brushes.WhiteSmoke });
                    doc.Blocks.Add(p4);

                    detailsBox.Document = doc;
                }
            };

            var btnPanel = new WrapPanel();
            Button MakeBtn(string text, System.Windows.Media.Brush bg) => new()
            {
                Content = text,
                Padding = new Thickness(11, 5, 11, 5),
                Margin = new Thickness(0, 0, 6, 4),
                Background = bg,
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.SemiBold,
                BorderThickness = new Thickness(0)
            };

            void OpenFileSafe(string target)
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true }); }
                catch (Exception ex) { MessageBox.Show("Не удалось открыть файл:\n" + ex.Message); }
            }

            var btnOpenSrc = MakeBtn("📂 Открыть файл и скопировать фразу (Ctrl+F)", System.Windows.Media.Brushes.SteelBlue);
            btnOpenSrc.Click += (_, _) =>
            {
                if (grid.SelectedItem is not RemediationItem it) return;
                string searchPhrase = !string.IsNullOrWhiteSpace(it.FindText) ? it.FindText : CleanMd(it.FoundIssue).Split(':').Last().Trim();
                if (!string.IsNullOrWhiteSpace(searchPhrase))
                {
                    try { Clipboard.SetText(searchPhrase); } catch { }
                }

                string targetPath = !string.IsNullOrWhiteSpace(it.FilePath) && File.Exists(it.FilePath)
                    ? it.FilePath
                    : (harvest.ActiveVolumes.FirstOrDefault(v => it.Location.Contains(v.FileName, StringComparison.OrdinalIgnoreCase))?.FilePath ?? harvest.RootFolder);

                var mPage = System.Text.RegularExpressions.Regex.Match(it.Location, @"Стр.?\s*(\d+)");
                if (targetPath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) && mPage.Success)
                {
                    string uri = new Uri(targetPath).AbsoluteUri + "#page=" + mPage.Groups[1].Value;
                    OpenFileSafe(uri);
                }
                else
                {
                    OpenFileSafe(targetPath);
                }
                TxtStatus.Text = $"Открыт том для перепроверки. В буфер скопировано: «{searchPhrase}» (нажмите Ctrl+F → Ctrl+V).";
            };

            var btnWord = MakeBtn("📄 Открыть Word (.docx)", System.Windows.Media.Brushes.RoyalBlue);
            btnWord.Click += (_, _) => OpenFileSafe(docxPath);
            var btnExcel = MakeBtn("📊 Открыть Excel (.xlsx)", System.Windows.Media.Brushes.SeaGreen);
            btnExcel.Click += (_, _) => OpenFileSafe(xlsxPath);
            var btnMd = MakeBtn("📝 Открыть MD", System.Windows.Media.Brushes.DimGray);
            btnMd.Click += (_, _) => OpenFileSafe(mdPath);
            var btnAutoFix = MakeBtn("🛠 Автоисправить отмеченные (в копии)", System.Windows.Media.Brushes.DarkOrange);
            btnAutoFix.Click += (_, _) =>
            {
                var resFix = TechnicalAuditEngine.ApplyAutoFixesToCopy(harvest, audit);
                MessageBox.Show(
                    $"Безопасное автоисправление выполнено в отдельной папке (оригиналы не затронуты):\n{resFix.OutputFolder}\n\n" +
                    $"Обновлено файлов (.docx / .xlsx): {resFix.ModifiedFiles}\n" +
                    $"Выполнено замен (СНиП/ГОСТ, опечатки, единицы измерения): {resFix.ReplacementsDone}",
                    "Автоисправление завершено");
                OpenFileSafe(resFix.OutputFolder);
            };

            var btnTrainDecoder = MakeBtn("🧬 Обучить декодер PDF (словарь)", System.Windows.Media.Brushes.MediumPurple);
            btnTrainDecoder.Click += (_, _) =>
            {
                var trainDlg = new Window
                {
                    Title = "🧬 Обучение декодера PDF",
                    Width = 560,
                    Height = 280,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Owner = dlg,
                    ResizeMode = ResizeMode.NoResize,
                    Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 30, 40)),
                    Foreground = System.Windows.Media.Brushes.White
                };
                var spTrain = new StackPanel { Margin = new Thickness(14) };
                spTrain.Children.Add(new TextBlock
                {
                    Text = "Вставь кривой фрагмент из PDF и его правильный вид.\nПравило сохранится и будет применяться на всех будущих проверках.",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = System.Windows.Media.Brushes.LightGreen,
                    Margin = new Thickness(0, 0, 0, 10)
                });
                var tbGarbled = new TextBox { Text = "лгй.АД", Margin = new Thickness(0, 0, 0, 8), Padding = new Thickness(6) };
                var tbClean = new TextBox { Text = "ТКР.АД", Margin = new Thickness(0, 0, 0, 12), Padding = new Thickness(6) };
                spTrain.Children.Add(new TextBlock { Text = "Как в PDF:", Margin = new Thickness(0, 0, 0, 2) });
                spTrain.Children.Add(tbGarbled);
                spTrain.Children.Add(new TextBlock { Text = "Как должно быть:", Margin = new Thickness(0, 0, 0, 2) });
                spTrain.Children.Add(tbClean);
                var btnSaveRule = new Button
                {
                    Content = "💾 Сохранить правило",
                    Padding = new Thickness(12, 6, 12, 6),
                    Background = System.Windows.Media.Brushes.MediumSeaGreen,
                    Foreground = System.Windows.Media.Brushes.White,
                    BorderThickness = new Thickness(0),
                    HorizontalAlignment = HorizontalAlignment.Left
                };
                btnSaveRule.Click += (_, _) =>
                {
                    if (string.IsNullOrWhiteSpace(tbGarbled.Text)) return;
                    PdfDecoderDictionary.AddOrUpdateRule(tbGarbled.Text, tbClean.Text);
                    TxtStatus.Text = $"Правило декодера сохранено: «{tbGarbled.Text}» → «{tbClean.Text}»";
                    trainDlg.Close();
                };
                spTrain.Children.Add(btnSaveRule);
                trainDlg.Content = spTrain;
                trainDlg.ShowDialog();
            };
            btnPanel.Children.Add(btnTrainDecoder);

            var btnSendReport = MakeBtn("📤 Отправить отчёт (Браузер / Сервер / Поделиться)", System.Windows.Media.Brushes.MediumSeaGreen);
            btnSendReport.Click += (_, _) =>
            {
                var filesToSend = new System.Collections.Specialized.StringCollection();
                if (File.Exists(docxPath)) filesToSend.Add(docxPath);
                if (File.Exists(xlsxPath)) filesToSend.Add(xlsxPath);

                if (filesToSend.Count == 0)
                {
                    MessageBox.Show("Файлы отчёта не найдены на диске.");
                    return;
                }

                try { Clipboard.SetFileDropList(filesToSend); } catch { }

                var sendDlg = new Window
                {
                    Title = "📤 Отправка ведомости исправлений",
                    Width = 520,
                    Height = 275,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Owner = dlg,
                    ResizeMode = ResizeMode.NoResize,
                    Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 30, 40)),
                    Foreground = System.Windows.Media.Brushes.White
                };

                var sp = new StackPanel { Margin = new Thickness(14) };
                sp.Children.Add(new TextBlock
                {
                    Text = "✅ Файлы Word (.docx) и Excel (.xls) уже скопированы в буфер обмена!\nВыберите способ отправки:",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = System.Windows.Media.Brushes.LightGreen,
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, 0, 0, 12)
                });

                Button MakeChoiceBtn(string caption, System.Windows.Media.Brush bg) => new()
                {
                    Content = caption,
                    Padding = new Thickness(10, 7, 10, 7),
                    Margin = new Thickness(0, 0, 0, 8),
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Background = bg,
                    Foreground = System.Windows.Media.Brushes.White,
                    FontWeight = FontWeights.SemiBold,
                    BorderThickness = new Thickness(0)
                };

                var bWebMax = MakeChoiceBtn("🌐 1. Открыть Max в браузере (вставить файлы по Ctrl+V)", System.Windows.Media.Brushes.RoyalBlue);
                bWebMax.Click += (_, _) =>
                {
                    OpenFileSafe("https://max.ru");
                    TxtStatus.Text = "Открыт Max в браузере. Выберите нужный чат и нажмите Ctrl+V — файлы отчёта прикрепятся.";
                    sendDlg.Close();
                };

                var bServer = MakeChoiceBtn("📁 2. Сохранить в общую папку / на сервер (Seafile / сеть)", System.Windows.Media.Brushes.SeaGreen);
                bServer.Click += (_, _) =>
                {
                    var folderDlg = new Microsoft.Win32.OpenFolderDialog { Title = "Выберите сетевую папку или папку Seafile для выгрузки отчёта" };
                    if (folderDlg.ShowDialog() == true && Directory.Exists(folderDlg.FolderName))
                    {
                        foreach (string src in filesToSend)
                        {
                            if (src != null && File.Exists(src))
                                File.Copy(src, Path.Combine(folderDlg.FolderName, Path.GetFileName(src)), overwrite: true);
                        }
                        TxtStatus.Text = $"Отчёты скопированы в папку: {folderDlg.FolderName}";
                        OpenFileSafe(folderDlg.FolderName);
                    }
                    sendDlg.Close();
                };

                var bWinShare = MakeChoiceBtn("🪟 3. Системное окно Windows «Поделиться» / Показать в папке", System.Windows.Media.Brushes.DimGray);
                bWinShare.Click += (_, _) =>
                {
                    if (!TryShowWindowsShareSheet(new System.Windows.Interop.WindowInteropHelper(dlg).Handle, docxPath, xlsxPath))
                    {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{docxPath}\"") { UseShellExecute = true });
                    }
                    sendDlg.Close();
                };

                sp.Children.Add(bWebMax);
                sp.Children.Add(bServer);
                sp.Children.Add(bWinShare);
                sendDlg.Content = sp;
                sendDlg.ShowDialog();
            };
            btnPanel.Children.Add(btnSendReport);
            btnPanel.Children.Add(btnOpenSrc);
            btnPanel.Children.Add(btnWord);
            btnPanel.Children.Add(btnExcel);
            btnPanel.Children.Add(btnMd);
            btnPanel.Children.Add(btnAutoFix);
            Grid.SetRow(btnPanel, 3);
            root.Children.Add(btnPanel);

            if (sortedItems.Count > 0) grid.SelectedIndex = 0;
            dlg.Content = root;
            dlg.ShowDialog();
        }

        private bool TryShowWindowsShareSheet(IntPtr ownerHandle, string docxPath, string xlsxPath)
        {
            try
            {
                string target = File.Exists(docxPath) ? docxPath : xlsxPath;
                if (!File.Exists(target)) return false;
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{target}\"") { UseShellExecute = true });
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
