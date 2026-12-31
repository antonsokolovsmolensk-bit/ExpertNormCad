﻿using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Controls;
using System.Windows.Input;

namespace ExpertNormCAD
{
    public partial class CameralProcessingWindow : Window
    {
        private readonly UnifiedProjectModel _project;
        private readonly Action? _onProjectUpdated;
        private readonly Func<Task<bool>>? _persistProjectAsync;

        private float _zoom = 1.0f;

        // --- Кэш тяжёлой подложки сцены (мгновенный отклик мыши) ---
        private long _lastHoverCheckTicks;
        private int _lastTrackClickCount = 1;
        private SKImage? _sceneCacheImage;
        private bool _sceneCacheDirty = true;
        private double _cacheZoom = -1, _cachePanX = 0, _cachePanY = 0;
        private int _cacheEntityCount = -1;

        private void TglDigitizeWorkspace_Changed(object sender, RoutedEventArgs e)
        {
            if (TglDigitizeWorkspace.IsChecked == true)
            {
                if (IsLoaded) OpenFloatingWorkspaceWindows();
            }
            else
            {
                CloseFloatingWorkspaceWindows();
            }
        }

        /// <summary>Закрытие всех плавающих окон цифровой карты.</summary>
        public void CloseFloatingWorkspaceWindows()
        {
            try { _floatingPalette?.Close(); } catch { }
            try { _floatingLegend?.Close(); } catch { }
            try { _floatingFilterOtk?.Close(); } catch { }
            try { _floatingInspector?.Close(); } catch { }
            try { _floatingSelection?.Close(); } catch { }

            _floatingPalette = null;
            _floatingLegend = null;
            _floatingFilterOtk = null;
            _floatingInspector = null;
            _floatingSelection = null;
        }

        public void InvalidateSceneCache()
        {
            _sceneCacheDirty = true;
            CameralCanvas?.InvalidateVisual();
        }
        private float _panX;
        private float _panY;
        private Point _lastMouse;
        private Point _mouseDown;
        private bool _isPanning;

        private enum CameralTool { None, StraightLine, Polyline, Rect90, SnapGap }
        private CameralTool _activeTool = CameralTool.None;
        private CameralCodePreset _activePreset;
        private readonly List<(double X, double Y)> _draftPts = new();
        private (double X, double Y) _cursorWorld;
        private (double X, double Y)? _snapWorld;
        private CadPolylineEntity? _selectedEnt;

        private int _photoSnapStep;
        private (double X, double Y) _photoSnapPt1;
        private bool _satelliteBoundaryDrawMode;
        private (double X, double Y)? _satelliteBoundaryFirstCorner;
        private (double X, double Y)? _satelliteBoundaryCurrentCorner;
        private bool _groundColmapLassoMode;
        private bool _groundColmapLassoDrawing;
        private readonly List<(double E, double N)> _groundColmapLassoPoints = new();
        private (double E, double N)? _groundColmapLassoCursor;
        private Point _groundColmapLassoLastScreen;
        private TaskCompletionSource<IReadOnlyList<(double E, double N)>?>? _groundColmapLassoCompletion;
        private bool _cameralSidebarOnRight;

        public CameralProcessingWindow(UnifiedProjectModel project, Action? onProjectUpdated = null, Func<Task<bool>>? persistProjectAsync = null)
        {
            InitializeComponent();
            InitClassifierAndTools();
            InitCameralPuiltAndLegend();
            InitInteractiveTrackSnapTool();
            InitCameralUndoAndGroupMoveTools();
            InitZInterpolationTool();
            InitBrushStitchTool();
            InitStepByStepWizard();
            InitAutoCleanTool();
            InitQuickGeometryEditTool();
            Closed += (_, _) => CloseFloatingWorkspaceWindows();

            // Панорамы/колодцы/планшеты должны быть в памяти до отрисовки
            Loaded += async (_, _) =>
            {
                if (TglDigitizeWorkspace.IsChecked == true)
                    OpenFloatingWorkspaceWindows();

                try
                {
                    if (FieldMediaEngine.LoadedMedia.Count == 0 && _project.CadEntities.Count > 0)
                    {
                        await System.Threading.Tasks.Task.Run(() =>
                            FieldMediaEngine.AutoScanAllDrivesAndMatchProject(_project, false, null));
                    }

                    if (GroundMediaEngine.Panoramas.Count == 0 && FieldMediaEngine.LoadedMedia.Count > 0)
                    {
                        var matched = FieldMediaEngine.LoadedMedia
                            .Where(m => GroundMediaEngine.LooksLikeGroundMedia(m) && File.Exists(m.FilePath))
                            .Select(m => m.FilePath)
                            .Concat(FieldMediaEngine.LoadedWellVideos
                                .Where(w => File.Exists(w.FilePath))
                                .Select(w => w.FilePath))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();

                        if (matched.Count > 0)
                            GroundMediaEngine.ImportFilesAndFolders(matched, _project, null);
                    }
                }
                catch { }

                CameralCanvas.InvalidateVisual();

                UiSpotlightHighlighter.Highlight(
                    BtnStitchPanoramas,
                    "Следующий шаг: нажмите «🧵 Панорамы → объект» для сшивки выезда или кликните по коричневому маркеру колодца / панораме на карте",
                    TxtCameralStatus);
            };

            PreviewKeyDown += (_, ke) =>
            {
                if (Keyboard.FocusedElement is TextBox) return;

                if (ke.Key == Key.F7)
                {
                    if (_wizardCurrentStage >= 1)
                    {
                        _wizardCurrentStage = 2;
                        RunWizardStage(2);
                        SetProminentTrackHint("ЭТАП 2 запущен по [F7]: дороги, бордюры с дугами, тротуары, плиты.", true);
                    }
                    else
                    {
                        SetProminentTrackHint("Сначала выполните Этап 1 «Домики» (кнопка мастера).", false);
                    }

                    ke.Handled = true;
                    return;
                }

                if (ke.Key is Key.Left or Key.Right or Key.Up or Key.Down)
                {
                    float stepPx = (Keyboard.Modifiers & (ModifierKeys.Shift | ModifierKeys.Control)) != 0 ? 220f : 80f;
                    switch (ke.Key)
                    {
                        case Key.Left: _panX += stepPx; break;
                        case Key.Right: _panX -= stepPx; break;
                        case Key.Up: _panY += stepPx; break;
                        case Key.Down: _panY -= stepPx; break;
                    }

                    _sceneCacheDirty = true;
                    CameralCanvas?.InvalidateVisual();
                    ke.Handled = true;
                    return;
                }

                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && ke.Key == Key.Z)
                {
                    PerformCameralUndo();
                    ke.Handled = true;
                    return;
                }
                if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && ke.Key == Key.Y)
                {
                    PerformCameralRedo();
                    ke.Handled = true;
                    return;
                }
                if (ke.Key == Key.Escape && HandleSmartEscapeInCameral())
                {
                    ke.Handled = true;
                    return;
                }

                if (HandleBrushStitchKeyDown(ke.Key))
                {
                    ke.Handled = true;
                    return;
                }

                if (HandleInteractiveTrackKeyDown(ke.Key)) { ke.Handled = true; return; }

                if (ke.Key == System.Windows.Input.Key.F9)
                {
                    OpenFloatingSelectionWindow();
                    ke.Handled = true;
                    return;
                }

                if (ke.Key == System.Windows.Input.Key.F5)
                {
                    OpenFloatingInspectorWindow();
                    ke.Handled = true;
                    return;
                }

                if (ke.Key == System.Windows.Input.Key.F8)
                {
                    BtnEditorSettingsF8_Click(this, new RoutedEventArgs());
                    ke.Handled = true;
                    return;
                }

                if (ke.Key == System.Windows.Input.Key.O && Keyboard.Modifiers == ModifierKeys.None)
                {
                    OnFloatingToolSelected("ToggleFill");
                    ke.Handled = true;
                    return;
                }

                if (ke.Key >= System.Windows.Input.Key.D1 && ke.Key <= System.Windows.Input.Key.D9)
                {
                    int hotIdx = ke.Key - System.Windows.Input.Key.D1;
                    if (hotIdx < CameralClassifierEngine.HotPalette.Count)
                    {
                        SelectObjItem(CameralClassifierEngine.HotPalette[hotIdx]);
                        ke.Handled = true;
                        return;
                    }
                }

                if (ke.Key == Key.Delete)
                {
                    var toDelete = new HashSet<CadPolylineEntity>();
                    if (_cameralSelectedEntity != null) toDelete.Add(_cameralSelectedEntity);
                    if (_selectedEnt != null) toDelete.Add(_selectedEnt);

                    // Собираем все объекты из текущей выборки (те, что подсвечены жёлтым ореолом на экране)
                    var batchField = GetType().GetField("_selectedEntities", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    if (batchField?.GetValue(this) is IEnumerable<CadPolylineEntity> batch)
                    {
                        foreach (var item in batch) toDelete.Add(item);
                    }

                    if (toDelete.Count > 0)
                    {
                        PushCameralUndoState($"Удаление объектов ({toDelete.Count} шт.)");
                        int removed = _project.CadEntities.RemoveAll(e => toDelete.Contains(e));

                        SetSelectionBatch(Array.Empty<CadPolylineEntity>(), false);
                        _cameralSelectedEntity = null;
                        _selectedEnt = null;

                        _project.RebuildLayerStatesFromEntities();
                        _sceneCacheDirty = true;
                        CameralCanvas?.InvalidateVisual();
                        _onProjectUpdated?.Invoke();
                        SetProminentTrackHint($"🗑 Удалено объектов: {removed} (откат: Ctrl+Z / «↶ Отменить»).", false);
                        ke.Handled = true;
                        return;
                    }
                }
                else if (ke.Key == System.Windows.Input.Key.Escape && _geometryPickMode)
                {
                    _geometryPickMode = false;
                    TxtCameralStatus.Text = "Выделение геометрии отменено.";
                    CameralCanvas?.InvalidateVisual();
                    ke.Handled = true;
                    return;
                }
                else if (ke.Key == System.Windows.Input.Key.Escape && _cameralSelectedEntity != null)
                {
                    _cameralSelectedEntity = null;
                    CameralCanvas.InvalidateVisual();
                    ke.Handled = true;
                }
            };
            _project = project;
            _onProjectUpdated = onProjectUpdated;
            _persistProjectAsync = persistProjectAsync;
            SyncCamSatelliteStageVisibilityControls();

            // Сохраняем выбранный в главном окне источник спутника, не переключаем провайдера при открытии камеральки.
            var providerTag = GeoAndRasterEngine.IsSatelliteEnabled
                ? GeoAndRasterEngine.CurrentProvider.ToString()
                : "NONE";
            var providerItem = CmbCamSatelliteProvider.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => string.Equals(item.Tag?.ToString(),
                    providerTag, StringComparison.OrdinalIgnoreCase));
            if (providerItem != null)
                CmbCamSatelliteProvider.SelectedItem = providerItem;

            LstCodePresets.ItemsSource = CameralVisionEngine.StandardPresets;
            _activePreset = CameralVisionEngine.StandardPresets.First(p => p.Code == "БР");
            LstCodePresets.SelectedItem = _activePreset;

            CameralVisionEngine.ExtractPointsFromProject(_project);
            PhotogrammetryEngine.ExtractDxfControlPoints(_project);
            PhotogrammetryEngine.BuildBlocksFromPolygon(_project);
            LstPhotoBlocks.ItemsSource = PhotogrammetryEngine.PolygonBlocks;

            Loaded += (_, _) => FitToScreen();
        }

        private async void BtnOpenTrafficAnalysis_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_project.ObjectId))
            {
                var answer = MessageBox.Show(this,
                    "Это Legacy-проект без ObjectId. Создать для него отдельную карточку объекта, присвоить стабильный ObjectId и сохранить его в проекте сейчас?",
                    "Привязка Legacy-проекта к объекту", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (answer != MessageBoxResult.Yes) return;

                ProjectAndSyncEngine.LoadObjectsRegistry();
                string oldId = _project.ObjectId;
                var card = new CompanyObjectCard
                {
                    Code = "LEGACY-" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant(),
                    Name = string.IsNullOrWhiteSpace(_project.ProjectName) ? "Legacy-проект" : _project.ProjectName.Trim(),
                    ServerFolderPath = string.Empty
                };
                ProjectAndSyncEngine.ObjectsRegistry.Add(card);
                if (!ProjectAndSyncEngine.TrySaveObjectsRegistry())
                {
                    ProjectAndSyncEngine.ObjectsRegistry.Remove(card);
                    MessageBox.Show(this, "Не удалось записать карточку объекта в реестр. Анализ трафика не открыт.",
                        "Анализ трафика", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                _project.ObjectId = card.ObjectId;
                ProjectAndSyncEngine.ActiveObject = card;
                bool saved = _persistProjectAsync != null && await _persistProjectAsync();
                if (!saved)
                {
                    _project.ObjectId = oldId;
                    ProjectAndSyncEngine.ObjectsRegistry.Remove(card);
                    ProjectAndSyncEngine.ActiveObject = null;
                    ProjectAndSyncEngine.TrySaveObjectsRegistry();
                    MessageBox.Show(this,
                        "ObjectId не закреплён: файл проекта не удалось сохранить. Карточка откатана из реестра; Traffic не запущен.",
                        "Анализ трафика", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                _onProjectUpdated?.Invoke();
            }

            var window = new TrafficAnalysisWindow(_project.ObjectId, _project.ProjectName) { Owner = this };
            window.Show();
        }

        private void LstCodePresets_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LstCodePresets.SelectedItem is CameralCodePreset preset)
            {
                _activePreset = preset;
                TxtCameralStatus.Text = $"Выбран код: [{preset.Code}] {preset.Title} -> слой «{preset.LayerName}»";
            }
        }

        private void CanvasOption_Changed(object sender, RoutedEventArgs e)
        {
            GroundMediaEngine.ShowVideoGpsTracks = ChkShowPhotoMesh?.IsChecked == true;
            _sceneCacheDirty = true;
            CameralCanvas?.InvalidateVisual();
        }

        private void BtnStitchVision_Click(object sender, RoutedEventArgs e)
        {
            if (CameralVisionEngine.SurveyPoints.Count == 0)
                CameralVisionEngine.ExtractPointsFromProject(_project);

            var res = CameralVisionEngine.StitchSurveyPointsWithVision(_project, 24.0, true);
            CameralCanvas.InvalidateVisual();
            TxtCameralStatus.Text = $"Автосшивка + Зрение завершена: построено {res.BuiltLines} линий/контуров, подавлено выбросов: {res.SuppressedOutliers}.";
        }

        private void BtnToolPolyline_Click(object sender, RoutedEventArgs e)
        {
            bool enable = _activeTool != CameralTool.Polyline || _isPolygonMode;
            ClearAllModes();
            if (enable) _activeTool = CameralTool.Polyline;
            UpdateLegacyToolButtonStates();
            TxtCameralStatus.Text = _activeTool == CameralTool.Polyline
                ? $"Полилиния [{_activePreset.Code}]: кликайте точки на плане, правый клик — завершить."
                : "Режим выбора: рисование полилинии выключено.";
            CameralCanvas.InvalidateVisual();
        }

        private void BtnToolStraightLine_Click(object sender, RoutedEventArgs e)
        {
            bool enable = _activeTool != CameralTool.StraightLine;
            ClearAllModes();
            if (enable) _activeTool = CameralTool.StraightLine;
            UpdateLegacyToolButtonStates();
            TxtCameralStatus.Text = _activeTool == CameralTool.StraightLine
                ? $"Отрезок [{_activePreset.Code}]: укажите начало и конец двумя кликами. Привязка к узлам работает."
                : "Режим отрезка выключен; активен выбор.";
            CameralCanvas.InvalidateVisual();
        }

        private void BtnToolRect90_Click(object sender, RoutedEventArgs e)
        {
            bool enable = _activeTool != CameralTool.Rect90;
            ClearAllModes();
            if (enable) _activeTool = CameralTool.Rect90;
            UpdateLegacyToolButtonStates();
            TxtCameralStatus.Text = _activeTool == CameralTool.Rect90
                ? $"Дом / контур 90° [{_activePreset.Code}]: укажите 2 угла фасада, затем ширину здания (3-й клик)."
                : "Режим 90° выключен; активен выбор.";
            CameralCanvas.InvalidateVisual();
        }

        private void BtnToolSnap_Click(object sender, RoutedEventArgs e)
        {
            bool enable = _activeTool != CameralTool.SnapGap;
            ClearAllModes();
            if (enable) _activeTool = CameralTool.SnapGap;
            UpdateLegacyToolButtonStates();
            TxtCameralStatus.Text = _activeTool == CameralTool.SnapGap
                ? "Стыковка разрыва: кликните по линии, чтобы примагнитить её конец к ближайшему узлу."
                : "Режим стыковки выключен; активен выбор.";
            CameralCanvas.InvalidateVisual();
        }

        /// <summary>
        /// Наземные выезды GoPro / Insta360: отдельный модуль, надирный конвейер не затрагивает.
        /// Показывает состав выездов — папки, даты, кадры, панорамы и видео.
        /// </summary>
        private void BtnGroundSessions_Click(object sender, RoutedEventArgs e)
        {
            int count = GroundMediaEngine.BuildSessions();
            string report = GroundMediaEngine.BuildReport();

            MessageBox.Show(report, count > 0 ? "Наземные выезды GoPro / Insta360" : "Наземные выезды — не найдено");

            if (TxtCameralStatus != null)
                TxtCameralStatus.Text = count > 0
                    ? $"Наземных выездов GoPro: {count}, кадров {GroundMediaEngine.Sessions.Sum(s => s.Count)}."
                    : "Наземных выездов GoPro не найдено.";
        }

        /// <summary>
        /// Отдельный прогон COLMAP по наземным кадрам GoPro. Не вызывает надирный конвейер,
        /// поэтому ортофотопланы БПЛА не пересчитываются.
        /// </summary>
        /// <summary>
        /// Выбор конкретного выезда (место и дата) и сшивка панорам 360° в единое изображение объекта.
        /// Отдельный прогон, надирный конвейер БПЛА не затрагивается.
        /// </summary>
        private async void BtnStitchPanoramas_Click(object sender, RoutedEventArgs e)
        {
            if (GroundMediaEngine.Sessions.Count == 0)
                GroundMediaEngine.BuildSessions();

            var items = new List<(string Title, string FolderPath, DateTime Date, string Info)>();

            foreach (var s in GroundMediaEngine.Sessions)
            {
                string dir = s.Folder ?? string.Empty;
                if (File.Exists(dir)) dir = Path.GetDirectoryName(dir) ?? dir;
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
                if (items.Any(x => x.FolderPath.Equals(dir, StringComparison.OrdinalIgnoreCase))) continue;

                items.Add((Path.GetFileName(dir), dir, Directory.GetLastWriteTime(dir), s.Summary));
            }

            foreach (var db in FieldMediaEngine.DatabaseSessions.Where(x => x.GroundPhotosCount > 0 || x.VideoFiles.Count > 0))
            {
                if (string.IsNullOrWhiteSpace(db.FolderPath) || !Directory.Exists(db.FolderPath)) continue;
                if (items.Any(x => x.FolderPath.Equals(db.FolderPath, StringComparison.OrdinalIgnoreCase))) continue;

                items.Add((db.Title, db.FolderPath, db.SurveyTime,
                    $"{db.SurveyTime:dd.MM.yyyy} | {db.Title} | фото: {db.GroundPhotosCount}, видео: {db.VideoFiles.Count}"));
            }

            items = items.OrderByDescending(x => x.Date).ToList();

            var dlg = new Window
            {
                Title = "🎥 Выбор места и даты выезда GoPro / Insta360",
                Width = 680,
                Height = 420,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 26, 34)),
                Foreground = System.Windows.Media.Brushes.White
            };

            var root = new DockPanel { Margin = new Thickness(14) };
            var hint = new TextBlock
            {
                Text = "Выберите конкретный выезд (место и дату), по которому нужно сшить сплошную панораму объекта:",
                Foreground = System.Windows.Media.Brushes.LightSkyBlue,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8)
            };
            DockPanel.SetDock(hint, Dock.Top);
            root.Children.Add(hint);

            var list = new ListBox
            {
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 36, 48)),
                Foreground = System.Windows.Media.Brushes.White,
                BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(51, 65, 85))
            };
            foreach (var it in items)
            {
                list.Items.Add(new ListBoxItem
                {
                    Content = $"📅 {it.Date:dd.MM.yyyy}  |  📍 {it.Title}\n     {it.FolderPath}",
                    Tag = it.FolderPath
                });
            }
            if (list.Items.Count > 0) list.SelectedIndex = 0;

            string? chosenFolder = null;
            var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };

            var btnBrowse = new Button
            {
                Content = "📂 Указать папку вручную...",
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(0, 0, 8, 0),
                Background = System.Windows.Media.Brushes.DimGray,
                Foreground = System.Windows.Media.Brushes.White
            };
            btnBrowse.Click += (_, _) =>
            {
                var fd = new Microsoft.Win32.OpenFolderDialog { Title = "Выберите папку конкретного выезда GoPro / Insta360" };
                if (fd.ShowDialog() == true)
                {
                    chosenFolder = fd.FolderName;
                    dlg.DialogResult = true;
                }
            };

            var btnRun = new Button
            {
                Content = "▶ Сшить панораму выбранного выезда",
                Padding = new Thickness(12, 5, 12, 5),
                Background = System.Windows.Media.Brushes.SeaGreen,
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.Bold
            };
            btnRun.Click += (_, _) =>
            {
                if (list.SelectedItem is ListBoxItem li && li.Tag is string path)
                {
                    chosenFolder = path;
                    dlg.DialogResult = true;
                }
            };
            list.MouseDoubleClick += (_, _) => btnRun.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

            btnRow.Children.Add(btnBrowse);
            btnRow.Children.Add(btnRun);

            var modePanel = new StackPanel { Margin = new Thickness(0, 8, 0, 4) };
            modePanel.Children.Add(new TextBlock
            {
                Text = "Формат и профиль сжатия (вес / разрешение):",
                Foreground = System.Windows.Media.Brushes.LightSkyBlue,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4)
            });

            var cmbOutputMode = new ComboBox { Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 0, 6) };
            cmbOutputMode.Items.Add(new ComboBoxItem
            {
                Content = "📦 GoPro MAX 360° — облегчённый (4096×2048, ~1.5–2 МБ, качество 84%)",
                Tag = "GOPRO_LITE",
                IsSelected = true
            });
            cmbOutputMode.Items.Add(new ComboBoxItem
            {
                Content = "🌐 GoPro MAX 360° — стандартный (5376×2688, ~3.5–4 МБ, качество 88%)",
                Tag = "GOPRO_STD"
            });
            cmbOutputMode.Items.Add(new ComboBoxItem
            {
                Content = "🎯 GoPro MAX 360° — максимальный оригинал (без уменьшения, качество 93%)",
                Tag = "GOPRO_MAX"
            });
            cmbOutputMode.Items.Add(new ComboBoxItem
            {
                Content = "🖼 Обычный сферический JPEG 2:1 без XMP (4096×2048, качество 84%)",
                Tag = "PLAIN_LITE"
            });
            cmbOutputMode.Items.Add(new ComboBoxItem
            {
                Content = "🧵 Сшить выезд в единую линейную полосу объекта",
                Tag = "STITCH_STRIP"
            });
            modePanel.Children.Add(cmbOutputMode);

            var chkExportToDisk = new CheckBox
            {
                Content = "Выбрать папку назначения на ПК (иначе сохранится в подпапку GoPro_360_Export)",
                IsChecked = true,
                Foreground = System.Windows.Media.Brushes.White,
                Margin = new Thickness(0, 2, 0, 4)
            };
            var chkOpenInViewer = new CheckBox
            {
                Content = "Сразу открыть результат в сферическом просмотрщике 360°",
                IsChecked = false,
                Foreground = System.Windows.Media.Brushes.White,
                Margin = new Thickness(0, 0, 0, 6)
            };
            modePanel.Children.Add(chkExportToDisk);
            modePanel.Children.Add(chkOpenInViewer);

            var bottomDock = new StackPanel();
            bottomDock.Children.Add(modePanel);
            bottomDock.Children.Add(btnRow);
            DockPanel.SetDock(bottomDock, Dock.Bottom);
            root.Children.Add(bottomDock);
            root.Children.Add(list);
            dlg.Content = root;

            if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(chosenFolder))
                return;

            string selectedMode = (cmbOutputMode.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "GOPRO_LITE";

            if (selectedMode == "STITCH_STRIP")
            {
                TxtCameralStatus.Text = $"Сшивка панорам GoPro / Insta360: {Path.GetFileName(chosenFolder)}...";

                var res = await Task.Run(() => GroundMediaEngine.StitchSingleDayPanoramasToObject(
                    chosenFolder, _project, msg => Dispatcher.BeginInvoke(() => TxtCameralStatus.Text = msg)));

                TxtCameralStatus.Text = res.Message;
                if (!res.Ok) { MessageBox.Show(res.Message, "Сшивка панорам GoPro"); return; }

                var stitchedFrame = GroundMediaEngine.Panoramas
                    .FirstOrDefault(p => p.FilePath.Equals(res.OutputPath, StringComparison.OrdinalIgnoreCase));

                GroundMediaEngine.OpenViewerWindow(this, _project, stitchedFrame, () =>
                {
                    CameralCanvas.InvalidateVisual();
                    _onProjectUpdated?.Invoke();
                });
                return;
            }

            (int maxW, int quality, bool embedXmp) = selectedMode switch
            {
                "GOPRO_STD" => (5376, 88, true),
                "GOPRO_MAX" => (0, 93, true),
                "PLAIN_LITE" => (4096, 84, false),
                _ => (4096, 84, true)
            };

            string outDir = Path.Combine(chosenFolder, "GoPro_360_Export");
            if (chkExportToDisk.IsChecked == true)
            {
                var outDlg = new Microsoft.Win32.OpenFolderDialog
                {
                    Title = "Выберите папку для сохранения облегчённых панорам (.jpg 2:1)",
                    InitialDirectory = chosenFolder
                };
                if (outDlg.ShowDialog() == true)
                    outDir = outDlg.FolderName;
            }

            var srcFiles = Directory.EnumerateFiles(chosenFolder, "*.*", SearchOption.AllDirectories)
                .Where(f => !f.StartsWith(outDir, StringComparison.OrdinalIgnoreCase) &&
                            (f.EndsWith(".insp", StringComparison.OrdinalIgnoreCase) ||
                             f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                             f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (srcFiles.Count == 0)
            {
                MessageBox.Show("В выбранной папке не найдено снимков (.insp / .jpg).", "Конвертер / Сжатие 360°");
                return;
            }

            int gpsTracksLoaded = GroundMediaEngine.LoadExternalGpsTracksFromFolder(chosenFolder);
            long beforeBytes = srcFiles.Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
            int doneCount = 0;
            var bag = new System.Collections.Concurrent.ConcurrentBag<string>();
            var failures = new System.Collections.Concurrent.ConcurrentBag<string>();
            var gpsWarnings = new System.Collections.Concurrent.ConcurrentBag<string>();
            TxtCameralStatus.Text = $"Сжатие и конвертация 0 из {srcFiles.Count}... GPS-треков: {gpsTracksLoaded}";

            await Task.Run(() =>
            {
                Parallel.ForEach(
                    srcFiles,
                    new ParallelOptions { MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount - 1) },
                    src =>
                    {
                        try
                        {
                            string outJpg = Insta360ToGoProPanoConverter.ConvertInspToGoProJpg(src, outDir, embedXmp, maxW, quality);
                            bag.Add(outJpg);
                            if (GroundMediaEngine.ReadPanoramaOrPhotoMetadata(outJpg, GroundMediaEngine.Tracks) == null)
                                gpsWarnings.Add($"{Path.GetFileName(src)}: панорама создана без координат; геопривязанная сшивка её не использует.");
                        }
                        catch (Exception ex)
                        {
                            failures.Add($"{Path.GetFileName(src)}: {ex.GetType().Name}: {ex.Message}");
                        }

                        int c = System.Threading.Interlocked.Increment(ref doneCount);
                        if (c % 5 == 0 || c == srcFiles.Count)
                            Dispatcher.BeginInvoke(() => TxtCameralStatus.Text = $"Обработано {c} из {srcFiles.Count}...");
                    });
            });

            var readyFiles = bag.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
            long afterBytes = readyFiles.Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
            double mbBefore = beforeBytes / (1024.0 * 1024.0);
            double mbAfter = afterBytes / (1024.0 * 1024.0);

            TxtCameralStatus.Text = $"Готово: {readyFiles.Count}/{srcFiles.Count}; ошибок {failures.Count}; без GPS {gpsWarnings.Count}; {mbBefore:F1} → {mbAfter:F1} МБ. Папка: {outDir}";
            if (!failures.IsEmpty || !gpsWarnings.IsEmpty)
            {
                string details = string.Join("\n", failures.Take(8).Concat(gpsWarnings.Take(8)));
                MessageBox.Show(
                    $"GPS-треков загружено: {gpsTracksLoaded}. Ошибок конвертации: {failures.Count}. Панорам без GPS: {gpsWarnings.Count}.\n\n{details}",
                    "Диагностика конвертации GoPro / Insta360",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

            if (readyFiles.Count > 0 && chkOpenInViewer.IsChecked == true)
            {
                GroundMediaEngine.ImportFilesAndFolders(readyFiles, _project, null);

                var frames = readyFiles.Select(p =>
                    GroundMediaEngine.Panoramas.FirstOrDefault(x => x.FilePath.Equals(p, StringComparison.OrdinalIgnoreCase)) ??
                    new GroundPanoramaFrame
                    {
                        FilePath = p,
                        FileName = Path.GetFileName(p),
                        CameraModel = "GoPro MAX 360°",
                        IsEquirectangular360 = true,
                        CapturedAtUtc = File.GetLastWriteTimeUtc(p),
                        StationText = "Панорама 360°"
                    }).ToList();

                CameralCanvas.InvalidateVisual();
                GroundMediaEngine.OpenViewerWindow(this, _project, frames, frames[0], () =>
                {
                    CameralCanvas.InvalidateVisual();
                    _onProjectUpdated?.Invoke();
                });
            }
            else if (readyFiles.Count > 0)
            {
                MessageBox.Show(
                    $"Готово! Обработано файлов: {readyFiles.Count}\nОбщий размер: было {mbBefore:F1} МБ → стало {mbAfter:F1} МБ\nПапка: {outDir}",
                    "Сжатие и конвертация 360° завершены");
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(outDir) { UseShellExecute = true }); } catch { }
            }
        }


        private void BtnResetGpsShift_Click(object sender, RoutedEventArgs e)
        {
            var before = FieldMediaEngine.GpsOffsetMsk25;
            FieldMediaEngine.ResetGpsOffsetToZero();
            TxtCameralStatus.Text = $"Сдвиг фотосъёмки сброшен: было ΔE={before.ShiftE:F2}, ΔN={before.ShiftN:F2} → 0,00 / 0,00.";
            CameralCanvas?.InvalidateVisual();
        }

        /// <summary>
        /// Сшивка панорам 360° выезда в единый геопривязанный ортоснимок объекта (МСК-25)
        /// и добавление его как фотоподложки на холст камеральной обработки.
        /// </summary>
        private async void BtnGoProOrtho_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (GroundMediaEngine.Sessions.Count == 0)
                    GroundMediaEngine.BuildSessions();

                string folder = GroundMediaEngine.Sessions.FirstOrDefault()?.Folder ?? string.Empty;
                var dlg = new Microsoft.Win32.OpenFolderDialog
                {
                    Title = "Выберите папку выезда GoPro / Insta360 для орто-плана"
                };
                if (dlg.ShowDialog() == true)
                    folder = dlg.FolderName;

                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                {
                    MessageBox.Show("Папка выезда не выбрана или не существует.", "Орто-план GoPro");
                    return;
                }

                if (TxtCameralStatus != null) TxtCameralStatus.Text = "Сшивка панорам в орто-снимок объекта...";

                var progress = new Progress<string>(msg =>
                {
                    if (TxtCameralStatus != null) TxtCameralStatus.Text = msg;
                });

                // Новый движок: нарезка панорам на плоские ракурсы + наземный COLMAP + ортопроекция в МСК-25
                var res = await Task.Run(() => GroundOrthophotoEngine.BuildGoProOrthoFromSession(
                    folder,
                    _project,
                    msg => Dispatcher.BeginInvoke(() => TxtCameralStatus.Text = msg)));

                if (TxtCameralStatus != null) TxtCameralStatus.Text = res.Message;
                MessageBox.Show(res.Message, res.Success ? "Орто-план GoPro" : "Орто-план GoPro — ошибка");

                if (res.Success)
                {
                    CameralCanvas?.InvalidateVisual();
                    _onProjectUpdated?.Invoke();
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("Ошибка орто-плана GoPro: " + ex.Message, "Орто-план GoPro");
            }
        }

        /// <summary>
        /// Ортоплан наземного выезда через COLMAP: нарезка панорам 360° на 4 плоских ракурса,
        /// пространственная связка и ортопроекция в МСК-25 по траектории камер.
        /// </summary>
        private async void BtnGoProOrthoColmap_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // Сбор сессий может пройти по десяткам тысяч уже проиндексированных
                // медиафайлов и выполнять File.Exists для каждого. Не блокируем WPF UI:
                // иначе окно белеет ещё до показа выбора «папка / лассо».
                if (TxtCameralStatus != null)
                    TxtCameralStatus.Text = "COLMAP: подготавливаю список включённых папок фото и GoPro...";
                await Task.Run(() => GroundMediaEngine.BuildSessions());

                var activeFolders = GroundMediaEngine.Sessions
                    .Where(s => !string.IsNullOrWhiteSpace(s.Folder) &&
                                Directory.Exists(s.Folder) && s.Frames.Count > 0)
                    .Select(s => s.Folder)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(p => p.Length)
                    .ToList();

                var choice = MessageBox.Show(
                    "Как ограничить исходные фотографии для COLMAP?\n\n" +
                    "ДА — выбрать одну папку (сначала будет предложена уже включённая папка).\n" +
                    "НЕТ — обвести область на карте свободным лассо; будут взяты только кадры из включённых папок.\n" +
                    "ОТМЕНА — выйти без запуска.",
                    "COLMAP — выбор исходных данных",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question);
                if (choice == MessageBoxResult.Cancel) return;

                string primaryFolder;
                List<string>? additionalFolders = null;
                IReadOnlyList<(double E, double N)>? selectionPolygon = null;
                bool explicitFolderSelection = false;

                if (choice == MessageBoxResult.Yes)
                {
                    primaryFolder = SelectGroundColmapFolder(activeFolders);
                    if (string.IsNullOrWhiteSpace(primaryFolder)) return;
                    explicitFolderSelection = true;
                }
                else
                {
                    if (activeFolders.Count == 0)
                    {
                        MessageBox.Show(
                            "Для выбора по полигону нет включённых папок с наземными фотографиями. " +
                            "Сначала включите нужные папки в первом окне «Фото и GoPro».",
                            "COLMAP — нет источников", MessageBoxButton.OK, MessageBoxImage.Information);
                        return;
                    }

                    primaryFolder = activeFolders[0];
                    additionalFolders = activeFolders.Skip(1).ToList();
                    selectionPolygon = await CaptureGroundColmapLassoAsync();
                    if (selectionPolygon == null) return;
                }

                TxtCameralStatus.Text = selectionPolygon != null
                    ? $"COLMAP: область лассо принята ({selectionPolygon.Count} вершин), фильтрация кадров по координатам..."
                    : $"COLMAP: выбран источник «{Path.GetFileName(primaryFolder)}», подготовка кадров...";

                var modeDialog = new Window
                {
                    Title = "GoPro MAX — метод реконструкции",
                    Width = 620,
                    Height = 360,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    Owner = this,
                    ResizeMode = ResizeMode.NoResize,
                    Background = new SolidColorBrush(Color.FromRgb(22, 26, 34)),
                    Foreground = Brushes.White
                };
                var modePanel = new StackPanel { Margin = new Thickness(18) };
                modePanel.Children.Add(new TextBlock
                {
                    Text = "Выберите способ обработки исходных панорам 360°:",
                    FontSize = 16,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.LightSkyBlue,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 12)
                });
                var rbRig = new RadioButton
                {
                    Content = "1. Перспективные сектора + camera rig (текущий проверенный маршрут)",
                    IsChecked = true,
                    Foreground = Brushes.White,
                    Margin = new Thickness(0, 6, 0, 6)
                };
                var rbSphere = new RadioButton
                {
                    Content = "2. Нативная сферическая модель EQUIRECTANGULAR (эксперимент)",
                    Foreground = Brushes.White,
                    Margin = new Thickness(0, 6, 0, 6)
                };
                var rbCompare = new RadioButton
                {
                    Content = "3. Сравнить оба метода последовательно (сначала сфера, затем rig)",
                    Foreground = Brushes.White,
                    Margin = new Thickness(0, 6, 0, 6)
                };
                modePanel.Children.Add(rbRig);
                modePanel.Children.Add(rbSphere);
                modePanel.Children.Add(rbCompare);
                modePanel.Children.Add(new TextBlock
                {
                    Text = "Сравнение запускает два независимых расчёта по очереди. Результаты не смешиваются. " +
                           "Сферический этап пока сохраняет отдельную sparse-модель; 2D-орто и плотная MVS для него ещё не подключены.",
                    Foreground = Brushes.LightGray,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 12, 0, 14)
                });
                var modeButtons = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right
                };
                var btnModeCancel = new Button { Content = "Отмена", Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(0, 0, 8, 0) };
                btnModeCancel.Click += (_, _) => modeDialog.DialogResult = false;
                var btnModeStart = new Button { Content = "Запустить", Padding = new Thickness(18, 6, 18, 6), IsDefault = true };
                btnModeStart.Click += (_, _) => modeDialog.DialogResult = true;
                modeButtons.Children.Add(btnModeCancel);
                modeButtons.Children.Add(btnModeStart);
                modePanel.Children.Add(modeButtons);
                modeDialog.Content = modePanel;
                if (modeDialog.ShowDialog() != true) return;

                var reconstructionMode = rbSphere.IsChecked == true
                    ? GroundOrthophotoEngine.GoProReconstructionMode.SphericalNative
                    : rbCompare.IsChecked == true
                        ? GroundOrthophotoEngine.GoProReconstructionMode.CompareSequential
                        : GroundOrthophotoEngine.GoProReconstructionMode.PerspectiveRig;

                var res = await Task.Run(() => GroundOrthophotoEngine.BuildGoProOrthoFromSession(
                    primaryFolder,
                    _project,
                    msg => Dispatcher.BeginInvoke(() =>
                    {
                        if (TxtCameralStatus != null) TxtCameralStatus.Text = msg;
                    }),
                    additionalFolders,
                    selectionPolygon,
                    explicitFolderSelection,
                    reconstructionMode));

                if (GroundOrthophotoEngine.LastSphericalSparseMapPoints.Count > 0)
                {
                    ChkShowSphericalSparse.IsChecked = true;
                    CameralCanvas?.InvalidateVisual();
                }

                if (res.Success)
                {
                    CameralCanvas?.InvalidateVisual();
                    _onProjectUpdated?.Invoke();
                }

                TxtCameralStatus.Text = res.Success
                    ? reconstructionMode == GroundOrthophotoEngine.GoProReconstructionMode.SphericalNative
                        ? $"Сферическая sparse-модель готова: {GroundOrthophotoEngine.LastSphericalSparseMapPoints.Count:N0} точек для карты."
                        : "COLMAP завершён: результат подготовлен."
                    : "COLMAP завершён без полного результата.";
                string resultTitle = reconstructionMode == GroundOrthophotoEngine.GoProReconstructionMode.SphericalNative
                    ? "COLMAP — сферическая sparse-модель"
                    : "COLMAP + плотная модель";
                MessageBox.Show(res.Message,
                    resultTitle,
                    MessageBoxButton.OK,
                    res.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Ошибка COLMAP + плотная модель: " + ex.Message,
                    "COLMAP + плотная модель", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private string SelectGroundColmapFolder(IReadOnlyList<string> activeFolders)
        {
            var dlg = new Window
            {
                Title = "COLMAP — выбор папки фотографий",
                Width = 760,
                Height = 470,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 26, 34)),
                Foreground = System.Windows.Media.Brushes.White
            };
            var root = new DockPanel { Margin = new Thickness(14) };
            var hint = new TextBlock
            {
                Text = "Сначала показаны папки, включённые в первом окне. Можно выбрать другую папку вручную — тогда обрабатывается только выбранное дерево.",
                TextWrapping = TextWrapping.Wrap,
                Foreground = System.Windows.Media.Brushes.LightSkyBlue,
                Margin = new Thickness(0, 0, 0, 10)
            };
            DockPanel.SetDock(hint, Dock.Top);
            root.Children.Add(hint);

            var list = new ListBox
            {
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 36, 48)),
                Foreground = System.Windows.Media.Brushes.White,
                BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(71, 85, 105))
            };
            foreach (string folder in activeFolders)
                list.Items.Add(new ListBoxItem
                {
                    Content = "📁 " + Path.GetFileName(folder) + Environment.NewLine + folder,
                    Tag = folder,
                    Padding = new Thickness(7, 5, 7, 5)
                });
            if (list.Items.Count > 0) list.SelectedIndex = 0;
            root.Children.Add(list);

            string? selected = null;
            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 10, 0, 0)
            };
            DockPanel.SetDock(buttons, Dock.Bottom);
            root.Children.Add(buttons);

            var browse = new Button
            {
                Content = "📂 Другая папка...",
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 8, 0)
            };
            browse.Click += (_, _) =>
            {
                var picker = new Microsoft.Win32.OpenFolderDialog
                {
                    Title = "Выберите папку с исходными фотографиями GoPro / Insta360"
                };
                if (picker.ShowDialog() == true)
                {
                    selected = picker.FolderName;
                    dlg.DialogResult = true;
                }
            };
            buttons.Children.Add(browse);

            var run = new Button
            {
                Content = "Использовать выбранную папку",
                Padding = new Thickness(12, 6, 12, 6),
                Background = System.Windows.Media.Brushes.SeaGreen,
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.SemiBold
            };
            run.Click += (_, _) =>
            {
                if (list.SelectedItem is ListBoxItem item && item.Tag is string path)
                {
                    selected = path;
                    dlg.DialogResult = true;
                }
            };
            buttons.Children.Add(run);
            list.MouseDoubleClick += (_, _) => run.RaiseEvent(
                new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

            dlg.Content = root;
            return dlg.ShowDialog() == true ? selected ?? string.Empty : string.Empty;
        }

        private async Task<IReadOnlyList<(double E, double N)>?> CaptureGroundColmapLassoAsync()
        {
            var completion = new TaskCompletionSource<IReadOnlyList<(double E, double N)>?>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _groundColmapLassoCompletion = completion;
            _groundColmapLassoMode = true;
            _groundColmapLassoDrawing = false;
            _groundColmapLassoPoints.Clear();
            _groundColmapLassoCursor = null;
            TxtCameralStatus.Text =
                "ЛАССО COLMAP: зажмите левую кнопку и обведите нужную область. Отпустите для подтверждения; ПКМ или Esc — отмена.";
            CameralCanvas.Focusable = true;
            CameralCanvas.Focus();
            CameralCanvas.InvalidateVisual();

            KeyEventHandler escapeHandler = (_, args) =>
            {
                if (args.Key == Key.Escape && _groundColmapLassoMode)
                {
                    _groundColmapLassoCompletion?.TrySetResult(null);
                    args.Handled = true;
                }
            };
            PreviewKeyDown += escapeHandler;
            try
            {
                return await completion.Task;
            }
            finally
            {
                PreviewKeyDown -= escapeHandler;
                _groundColmapLassoMode = false;
                _groundColmapLassoDrawing = false;
                _groundColmapLassoCompletion = null;
                _groundColmapLassoPoints.Clear();
                _groundColmapLassoCursor = null;
                CameralCanvas.ReleaseMouseCapture();
                CameralCanvas.InvalidateVisual();
            }
        }

        private async void BtnGroundReconstruct_Click(object sender, RoutedEventArgs e)
        {
            if (GroundMediaEngine.Sessions.Count == 0)
                GroundMediaEngine.BuildSessions();

            if (GroundMediaEngine.Sessions.Count == 0)
            {
                MessageBox.Show(GroundMediaEngine.BuildReport(), "Наземная съёмка GoPro");
                return;
            }

            var session = GroundMediaEngine.Sessions[0];
            var answer = MessageBox.Show(
                $"Считать наземный выезд?\n\n{session.Summary}\n\n" +
                "Это отдельный прогон: кадры наземки идут с моделью «рыбий глаз», " +
                "надирный конвейер БПЛА не запускается.",
                "Наземная съёмка GoPro", MessageBoxButton.OKCancel);

            if (answer != MessageBoxResult.OK) return;

            if (TxtCameralStatus != null) TxtCameralStatus.Text = "Наземная реконструкция GoPro...";

            var res = await Task.Run(() => GroundMediaEngine.RunReconstruction(session, 150,
                msg => Dispatcher.BeginInvoke(() => { if (TxtCameralStatus != null) TxtCameralStatus.Text = msg; })));

            if (TxtCameralStatus != null) TxtCameralStatus.Text = res.Ok ? "Готово" : "Остановлено";
            MessageBox.Show(res.Message, res.Ok ? "Наземная модель GoPro" : "Ошибка наземной реконструкции");
        }

        /// <summary>
        /// Автообработка поля: пикеты из DXF/DWG → коды съёмки → сшивка машинным зрением.
        /// Один клик вместо последовательности ручных инструментов.
        /// </summary>
        private void BtnAutoField_Click(object sender, RoutedEventArgs e)
        {
            var res = CameralVisionEngine.RunFieldAutoProcessing(_project);

            if (res.Points < 2)
            {
                MessageBox.Show(res.Report, "Автообработка поля");
                return;
            }

            MessageBox.Show(res.Report, "Автообработка поля — готово");

            if (TxtCameralStatus != null)
                TxtCameralStatus.Text = $"Автообработка: пикетов {res.Points}, линий {res.Lines}, выбросов {res.Outliers}.";

            CameralCanvas?.InvalidateVisual();
        }

        private void BtnToolDelete_Click(object sender, RoutedEventArgs e)
        {
            if (_cameralSelectedEntity != null)
            {
                DeleteSelectedInCameral();
                return;
            }

            BtnToolDelete_Click_Original(sender, e);
        }

        private void BtnToolDelete_Click_Original(object sender, RoutedEventArgs e)
        {
            if (_selectedEnt == null) return;
            _project.CadEntities.Remove(_selectedEnt);
            _selectedEnt = null;
            CameralCanvas.InvalidateVisual();
            TxtCameralStatus.Text = "Выбранный контур удалён.";
        }

        private async void BtnRunOneBlock_Click(object sender, RoutedEventArgs e)
        {
            bool onlyDrones = PhotogrammetryEngine.ActiveSourceFilter != "GOPRO";
            var allUnique = PhotogrammetryEngine.PreparePolygonFrames(_project, onlyDrones, null);
            if (allUnique.Length < 3)
            {
                TxtCameralStatus.Text = "В выбранном полигоне недостаточно снимков (нужно минимум 3 кадра).";
                return;
            }

            int fastCount = Math.Min(allUnique.Length, Math.Max(14, allUnique.Length / 3));
            double estFullMin = Math.Round(allUnique.Length * 0.06 + 0.5, 1);
            double estFastMin = Math.Round(fastCount * 0.06 + 0.4, 1);

            var dlg = new Window
            {
                Title = "Параметры сшивки единого бесшовного полигона",
                Width = 500,
                Height = 320,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 26, 34)),
                Foreground = System.Windows.Media.Brushes.White
            };

            var sp = new StackPanel { Margin = new Thickness(16) };
            sp.Children.Add(new TextBlock
            {
                Text = $"Уникальных кадров в полигоне (без дубликатов зависания): {allUnique.Length} шт.",
                FontWeight = FontWeights.Bold,
                Foreground = System.Windows.Media.Brushes.LightSkyBlue,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10)
            });

            var rbFast = new RadioButton
            {
                Content = $"⚡ Быстрое единое ортополотно: {fastCount} равномерных кадров (~{estFastMin} мин)",
                Foreground = System.Windows.Media.Brushes.White,
                IsChecked = true,
                Margin = new Thickness(0, 4, 0, 4)
            };
            var rbFull = new RadioButton
            {
                Content = $"🎯 Полная детальная сшивка всего полигона: {allUnique.Length} кадров (~{estFullMin} мин)",
                Foreground = System.Windows.Media.Brushes.White,
                Margin = new Thickness(0, 4, 0, 8)
            };
            var rbCustom = new RadioButton
            {
                Content = "🔢 Своё количество равномерных кадров по полигону:",
                Foreground = System.Windows.Media.Brushes.White,
                Margin = new Thickness(0, 4, 0, 4)
            };
            var tbCustom = new TextBox
            {
                Text = Math.Min(45, allUnique.Length).ToString(),
                Width = 100,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(22, 0, 0, 12),
                Padding = new Thickness(4)
            };

            sp.Children.Add(rbFast);
            sp.Children.Add(rbFull);
            sp.Children.Add(rbCustom);
            sp.Children.Add(tbCustom);

            int chosenCount = fastCount;
            var btnStart = new Button
            {
                Content = "▶ Запустить бесшовную сшивку единого полотна",
                Background = System.Windows.Media.Brushes.SeaGreen,
                Foreground = System.Windows.Media.Brushes.White,

                FontWeight = FontWeights.Bold,
                Padding = new Thickness(12, 6, 12, 6)
            };
            btnStart.Click += (_, _) =>
            {
                if (rbFull.IsChecked == true) chosenCount = allUnique.Length;
                else if (rbCustom.IsChecked == true && int.TryParse(tbCustom.Text.Trim(), out int c))
                    chosenCount = Math.Clamp(c, 4, allUnique.Length);
                else chosenCount = fastCount;
                dlg.DialogResult = true;
            };
            sp.Children.Add(btnStart);
            dlg.Content = sp;

            if (dlg.ShowDialog() != true) return;

            var framesToRun = PhotogrammetryEngine.PreparePolygonFrames(_project, onlyDrones, chosenCount);
            string workDir = Path.Combine(Path.GetTempPath(), "ExpertNormCAD_PhotoBlocks");
            TxtCameralStatus.Text = $"Старт бесшовной сшивки ({framesToRun.Length} кадров)...";

            var res = await Task.Run(() => PhotogrammetryEngine.ReconstructSelectedFramesWholePolygon(framesToRun, workDir, msg =>
            {
                Dispatcher.BeginInvoke(() => TxtCameralStatus.Text = msg);
            }));

            foreach (var ortho in PhotogrammetryEngine.BakedOrthophotos)
                if (!_project.Orthophotos.Any(o => o.FilePath == ortho.FilePath))
                    _project.Orthophotos.Add(ortho);

            LstPhotoBlocks.Items.Refresh();
            CameralCanvas.InvalidateVisual();
            TxtCameralStatus.Text = res.Message;
        }

        private async void BtnRunNightQueue_Click(object sender, RoutedEventArgs e)
        {
            string workDir = Path.Combine(Path.GetTempPath(), "ExpertNormCAD_PhotoBlocks");
            var res = await Task.Run(() => PhotogrammetryEngine.RunNightQueue(workDir, msg =>
            {
            Dispatcher.BeginInvoke(() =>
            {
                TxtCameralStatus.Text = msg;
                LstPhotoBlocks.Items.Refresh();
                CameralCanvas.InvalidateVisual();
            });
            }));
            LstPhotoBlocks.Items.Refresh();
            CameralCanvas.InvalidateVisual();
            TxtCameralStatus.Text = res.Summary;
        }
        private void BtnStopBlocks_Click(object sender, RoutedEventArgs e)
        {
            PhotogrammetryEngine.CancelReconstruction();
            TxtCameralStatus.Text = "Сшивка остановлена пользователем.";
        }
        private void BtnSnapPhotoToDxf_Click(object sender, RoutedEventArgs e)
        {
            if (PhotogrammetryEngine.HighResTerrainTexture == null && FieldMediaEngine.LoadedMedia.Count == 0)
            {
                TxtCameralStatus.Text = "Нет загруженных точек БПЛА/GoPro или ортополотна для привязки.";
                return;
            }
            if (_photoSnapStep > 0)
            {
                _photoSnapStep = 0;
                BtnSnapPhotoToDxf.Content = "🎯 Привязать по DXF";
                TxtCameralStatus.Text = "Посадка трека/фотополотна отменена.";
                return;
            }
            _photoSnapStep = 1;
            BtnSnapPhotoToDxf.Content = "1) Клик на точку/фото";
            TxtCameralStatus.Text = "Шаг 1: кликните по точке трека (GoPro/БПЛА) или по углу дома/люку НА ФОТОПОЛОТНЕ.";
        }
        private void BtnApplyToMain_Click(object sender, RoutedEventArgs e)
        {
            _project.RebuildLayerStatesFromEntities();
            _onProjectUpdated?.Invoke();
            TxtCameralStatus.Text = "Сшитое ортополотно и камеральные слои переданы в главный проект!";
        }
        private void CmbPhotoSourceFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbPhotoSourceFilter?.SelectedItem is not ComboBoxItem item || item.Tag is not string tag || LstPhotoBlocks == null) return;
            PhotogrammetryEngine.ActiveSourceFilter = tag;
            PhotogrammetryEngine.BuildBlocksFromPolygon(_project);
            LstPhotoBlocks.ItemsSource = null;
            LstPhotoBlocks.ItemsSource = PhotogrammetryEngine.PolygonBlocks;
            CameralCanvas?.InvalidateVisual();
            TxtCameralStatus.Text = $"Фильтр съёмки: {item.Content}.";
        }
        private static (double X, double Y) GetDisplayCoordinates(string? layerName, double x, double y)
        {
            if (layerName?.StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase) == true)
                return AdminTabletsEngine.TransformTabletCoordinatesForDisplay(x, y);
            return (x, y);
        }

        private void FitToScreen()
        {
            _sceneCacheDirty = true;
            var rawPts = _project.CadEntities
            .Where(e => e.IsVisible)
            .SelectMany(e => e.Points.Select(p => GetDisplayCoordinates(e.LayerName, p.X, p.Y)))
            .Concat(CameralVisionEngine.SurveyPoints.Select(p => (p.X, p.Y)))
            .Where(p => double.IsFinite(p.X) && double.IsFinite(p.Y) &&
                        (Math.Abs(p.X) > 100 || Math.Abs(p.Y) > 100))
            .ToList();
            double w = CameralCanvas.ActualWidth, h = CameralCanvas.ActualHeight;
            if (rawPts.Count == 0 || w <= 0 || h <= 0) return;
            var sortedX = rawPts.Select(p => p.X).OrderBy(x => x).ToList();
            var sortedY = rawPts.Select(p => p.Y).OrderBy(y => y).ToList();
            double minX = sortedX.ElementAt(Math.Max(0, (int)(sortedX.Count * 0.01)));
            double maxX = sortedX.ElementAt(Math.Min(sortedX.Count - 1, (int)(sortedX.Count * 0.99)));
            double minY = sortedY.ElementAt(Math.Max(0, (int)(sortedY.Count * 0.01)));
            double maxY = sortedY.ElementAt(Math.Min(sortedY.Count - 1, (int)(sortedY.Count * 0.99)));
            _zoom = Math.Min((float)(w * 0.88 / Math.Max(1.0, maxX - minX)), (float)(h * 0.88 / Math.Max(1.0, maxY - minY)));
            _panX = (float)(w * 0.5 - (minX + maxX) * 0.5 * _zoom);
            _panY = (float)(h * 0.5 + (minY + maxY) * 0.5 * _zoom);
            CameralCanvas.InvalidateVisual();
        }
        private (float SX, float SY) WorldToScreen(double wx, double wy) => ((float)(wx * _zoom + _panX), (float)(-wy * _zoom + _panY));

        /// <summary>Координаты мыши в пикселях Skia-холста (с учётом DPI).</summary>
        private Point GetSkiaMousePos(MouseEventArgs e)
        {
            var p = e.GetPosition(CameralCanvas);
            var dpi = VisualTreeHelper.GetDpi(CameralCanvas);
            return new Point(p.X * dpi.DpiScaleX, p.Y * dpi.DpiScaleY);
        }

        /// <summary>
        /// Спутниковая подложка на холсте камеральной обработки: те же тайлы и то же
        /// преобразование WGS-84 ↔ МСК-25, что в главном окне.
        /// </summary>
        private void DrawCameralSatelliteTiles(SKCanvas canvas, int width, int height)
        {
            if (!GeoAndRasterEngine.IsSatelliteEnabled) return;
            

            try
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

                for (int tx = x0; tx <= x1; tx++)
                {
                    for (int ty = y0; ty <= y1; ty++)
                    {
                        var bmp = GeoAndRasterEngine.GetSatelliteTile(zoom, tx, ty,
                            () => Dispatcher.BeginInvoke(() => InvalidateSceneCache()));

                        var nw = GeoAndRasterEngine.TileToLatLon(tx, ty, zoom);
                        var se = GeoAndRasterEngine.TileToLatLon(tx + 1, ty + 1, zoom);
                        var cadNw = GeoAndRasterEngine.Wgs84ToMsk25(nw.Lat, nw.Lon);
                        var cadSe = GeoAndRasterEngine.Wgs84ToMsk25(se.Lat, se.Lon);

                        var s1 = WorldToScreen(cadNw.CadX + shiftE, cadNw.CadY + shiftN);
                        var s2 = WorldToScreen(cadSe.CadX + shiftE, cadSe.CadY + shiftN);

                        // Перекрытие закрывает субпиксельные щели после преобразования
                        // каждого тайла из WebMercator в МСК-25.
                        const float seamOverlapPx = 2.0f;
                        var dst = new SKRect(
                            Math.Min(s1.SX, s2.SX) - seamOverlapPx,
                            Math.Min(s1.SY, s2.SY) - seamOverlapPx,
                            Math.Max(s1.SX, s2.SX) + seamOverlapPx,
                            Math.Max(s1.SY, s2.SY) + seamOverlapPx);

                        // Ищем ближайший доступный родительский тайл на любом меньшем
                        // уровне: Z22/Z23 и отдельные пропуски Z21 не оставляют чёрных полос.
                        for (int fallbackZoom = zoom - 1; fallbackZoom >= 10; fallbackZoom--)
                        {
                            int delta = zoom - fallbackZoom;
                            int divisor = 1 << delta;
                            var parent = GeoAndRasterEngine.GetSatelliteTile(fallbackZoom, tx / divisor, ty / divisor,
                                () => Dispatcher.BeginInvoke(() => InvalidateSceneCache()));
                            if (parent == null) continue;

                            int sx = Math.Clamp((int)Math.Floor((tx % divisor) * (double)parent.Width / divisor), 0, parent.Width - 1);
                            int sy = Math.Clamp((int)Math.Floor((ty % divisor) * (double)parent.Height / divisor), 0, parent.Height - 1);
                            int cropW = Math.Max(1, (int)Math.Ceiling(parent.Width / (double)divisor));
                            int cropH = Math.Max(1, (int)Math.Ceiling(parent.Height / (double)divisor));
                            var src = new SKRect(sx, sy,
                                Math.Min(parent.Width, sx + cropW),
                                Math.Min(parent.Height, sy + cropH));
                            if (src.Width <= 0 || src.Height <= 0) continue;

                            canvas.DrawBitmap(parent, src, dst);
                            break;
                        }

                        // Детальный тайл рисуем поверх родительского. Если он ещё загружается,
                        // остаётся виден родительский фрагмент; если в нём есть прозрачные края,
                        // они также заполнены подложкой предыдущего уровня.
                        if (bmp != null)
                            canvas.DrawBitmap(bmp, dst);
                    }
                }
            }
            catch { }
        }

        private void DrawStaticMapScene(SKCanvas canvas, int viewW, int viewH, SKPath sharedPath)
        {
            // Спутниковая подложка (та же, что в главном окне, по общему флагу)
            DrawCameralSatelliteTiles(canvas, viewW, viewH);
            double visMinX = (0 - _panX) / _zoom - 20.0;
            double visMaxX = (viewW - _panX) / _zoom + 20.0;
            double visMaxY = -(0 - _panY) / _zoom + 20.0;
            double visMinY = -(viewH - _panY) / _zoom - 20.0;
            if (ChkShowPhotoMesh.IsChecked == true && PhotogrammetryEngine.HighResTerrainTexture != null)
            {
                var b = PhotogrammetryEngine.TerrainTextureBounds;
                var topLeft = WorldToScreen(b.MinE, b.MaxN);
                var botRight = WorldToScreen(b.MaxE, b.MinN);
                using var bmpPaint = new SKPaint { IsAntialias = true, Color = new SKColor(255, 255, 255, 230) };
                canvas.DrawBitmap(PhotogrammetryEngine.HighResTerrainTexture, new SKRect(topLeft.SX, topLeft.SY, botRight.SX, botRight.SY), bmpPaint);
            }
            DrawCameralDenseCloud(canvas, visMinX, visMinY, visMaxX, visMaxY);
            using var blkPaint = new SKPaint { StrokeWidth = 1.6f, Style = SKPaintStyle.Stroke, PathEffect = SKPathEffect.CreateDash(new[] { 8f, 4f }, 0f) };
            foreach (var blk in PhotogrammetryEngine.PolygonBlocks)
            {
                if (blk.BoundsPolygon.Length < 3) continue;
                blkPaint.Color = blk.IsCompleted ? new SKColor(52, 211, 153, 190) : new SKColor(251, 191, 36, 150);
                sharedPath.Rewind();
                for (int i = 0; i < blk.BoundsPolygon.Length; i++)
                {
                    var s = WorldToScreen(blk.BoundsPolygon[i].X, blk.BoundsPolygon[i].Y);
                    if (i == 0) sharedPath.MoveTo(s.SX, s.SY); else sharedPath.LineTo(s.SX, s.SY);
                }
                sharedPath.Close();
                canvas.DrawPath(sharedPath, blkPaint);
            }
            var hiddenLayers = new HashSet<string>(_project.LayerStates.Where(l => !l.IsVisible).Select(l => l.LayerName));

            using var entPaint = new SKPaint { Style = SKPaintStyle.Stroke, IsAntialias = true };
            foreach (var ent in _project.CadEntities)
            {
                if (ent.Points.Count < 1 || !ent.IsVisible || hiddenLayers.Contains(ent.LayerName)) continue;
                bool isAdminTablet = ent.LayerName.StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase);

                // Геометрия планшета хранится в исходной МСК Владивостока, но камера,
                // как и главное окно, должна рисовать её в целевой МСК-25.
                double entMinX = double.PositiveInfinity, entMinY = double.PositiveInfinity;
                double entMaxX = double.NegativeInfinity, entMaxY = double.NegativeInfinity;
                foreach (var point in ent.Points)
                {
                    var displayPoint = GetDisplayCoordinates(ent.LayerName, point.X, point.Y);
                    entMinX = Math.Min(entMinX, displayPoint.X);
                    entMinY = Math.Min(entMinY, displayPoint.Y);
                    entMaxX = Math.Max(entMaxX, displayPoint.X);
                    entMaxY = Math.Max(entMaxY, displayPoint.Y);
                }
                if (entMaxX < visMinX || entMinX > visMaxX ||
                    entMaxY < visMinY || entMinY > visMaxY)
                    continue;

                if (!isAdminTablet && TryDrawGostStyledEntity(canvas, ent, sharedPath)) continue;
                var preset = CameralVisionEngine.ResolvePresetByCode(ent.Material);
                SKColor baseCol = (preset.Code == "БР" && !ent.LayerName.Contains("Дороги_Бордюры"))
                ? new SKColor(226, 232, 240, 225)
                : preset.PreviewColor;

                // Результаты разных прогонов должны различаться и оставаться видимыми одновременно.
                // Первый проход сохраняет штатный цвет материала; последующие получают отдельные цвета.
                string material = ent.Material ?? string.Empty;
                bool isStage2 = string.Equals(material, "RASTER_STAGE2_RAW_CONTOUR", StringComparison.Ordinal);
                bool isStage3 = string.Equals(material, "RASTER_STAGE3_MANUAL_CONTOUR", StringComparison.Ordinal);
                bool isStage4 = material is "RASTER_STAGE4_VEGETATION_CANDIDATE" or "RASTER_STAGE4_VEGETATION_ACCEPTED";
                if (isStage2) baseCol = new SKColor(249, 115, 22, 245);       // 2-й проход — оранжевый
                else if (isStage3) baseCol = new SKColor(56, 189, 248, 250);  // 3-й этап — голубой
                else if (isStage4) baseCol = new SKColor(163, 230, 53, 245);  // растительность — лаймовый

                entPaint.Color = ent == _selectedEnt ? SKColors.Yellow : baseCol;
                entPaint.StrokeWidth = ent == _selectedEnt ? 3.8f :
                    isStage2 || isStage3 || isStage4 ? 2.4f : 1.8f;
                sharedPath.Rewind();
                for (int i = 0; i < ent.Points.Count; i++)
                {
                    var rawPoint = ent.Points[i];
                    var displayPoint = GetDisplayCoordinates(ent.LayerName, rawPoint.X, rawPoint.Y);
                    var s = WorldToScreen(displayPoint.X, displayPoint.Y);
                    if (i == 0) sharedPath.MoveTo(s.SX, s.SY); else sharedPath.LineTo(s.SX, s.SY);
                }
                canvas.DrawPath(sharedPath, entPaint);
            }
            if (ChkShowPhotoMesh?.IsChecked == true && FieldMediaEngine.LoadedMedia.Count > 0)
            {
                using var gpPaint = new SKPaint { Color = new SKColor(245, 158, 11), Style = SKPaintStyle.Fill, IsAntialias = true };
                using var dronePaint = new SKPaint { Color = new SKColor(56, 189, 248), Style = SKPaintStyle.Fill, IsAntialias = true };

                foreach (var m in FieldMediaScaleFilter.FilterMediaByScale(
                    FieldMediaEngine.LoadedMedia, _zoom, visMinX, visMinY, visMaxX, visMaxY))
                {
                    if (!FieldMediaEngine.IsMediaFolderEnabled(m.FilePath)) continue;

                    double mx = m.MskX + FieldMediaEngine.GpsOffsetMsk25.ShiftE;
                    double my = m.MskY + FieldMediaEngine.GpsOffsetMsk25.ShiftN;
                    var s = WorldToScreen(mx, my);
                    canvas.DrawCircle(s.SX, s.SY, m.MediaType == "БПЛА" ? 4.5f : 3.5f, m.MediaType == "БПЛА" ? dronePaint : gpPaint);
                }
            }
            if (ChkShowDxfControlPoints?.IsChecked == true && PhotogrammetryEngine.DxfControlPoints.Count > 0)
            {
                using var hatchPaint = new SKPaint { Color = new SKColor(249, 115, 22), StrokeWidth = 2.2f, Style = SKPaintStyle.Stroke, IsAntialias = true };
                using var cornerPaint = new SKPaint { Color = new SKColor(52, 211, 153), StrokeWidth = 2.0f, Style = SKPaintStyle.Stroke, IsAntialias = true };
                foreach (var gcp in PhotogrammetryEngine.DxfControlPoints)
                {
                    if (gcp.E < visMinX || gcp.E > visMaxX || gcp.N < visMinY || gcp.N > visMaxY) continue;
                    var s = WorldToScreen(gcp.E, gcp.N);
                    if (gcp.Kind == "Люк")
                        canvas.DrawCircle(s.SX, s.SY, 6.5f, hatchPaint);
                    else
                        canvas.DrawRect(s.SX - 5f, s.SY - 5f, 10f, 10f, cornerPaint);
                }
            }
            if (ChkShowPoints.IsChecked == true && CameralVisionEngine.SurveyPoints.Count > 0)
            {
                using var okPt = new SKPaint { Color = new SKColor(56, 189, 248), Style = SKPaintStyle.Fill };
                using var badPt = new SKPaint { Color = new SKColor(239, 68, 68), Style = SKPaintStyle.Fill };
                using var font = new SKFont(SKTypeface.Default, 10f);
                using var txt = new SKPaint { Color = SKColors.White, IsAntialias = true };
                foreach (var pt in CameralVisionEngine.SurveyPoints)
                {
                    if (pt.X < visMinX || pt.X > visMaxX || pt.Y < visMinY || pt.Y > visMaxY) continue;
                    var s = WorldToScreen(pt.X, pt.Y);
                    canvas.DrawCircle(s.SX, s.SY, pt.IsOutlier ? 4.5f : 3.0f, pt.IsOutlier ? badPt : okPt);
                    if (_zoom > 0.45f && !string.IsNullOrWhiteSpace(pt.RawCode))
                        canvas.DrawText(pt.RawCode, s.SX + 5f, s.SY - 3f, SKTextAlign.Left, font, txt);
                }
            }
            RenderUnifiedCameralWorkspace(canvas, viewW, viewH, (wx, wy) => WorldToScreen(wx, wy));

        }

        private void CameralCanvas_PaintSurface(object sender, SKPaintSurfaceEventArgs e)
        {
            var canvas = e.Surface.Canvas;
            int viewW = e.Info.Width, viewH = e.Info.Height;
            using var sharedPath = new SKPath();

            // При перетаскивании карты не перестраиваем всю тяжёлую сцену на каждом MouseMove.
            // Показываем предыдущий кэш с временным экранным преобразованием; полный рендер
            // выполняется один раз после отпускания кнопки мыши.
            bool deferSceneRebuild = _isPanning && _sceneCacheImage != null &&
                                     _sceneCacheImage.Width == viewW && _sceneCacheImage.Height == viewH;
            bool sceneNeedsRebuild = _sceneCacheDirty || _sceneCacheImage == null ||
                                     _sceneCacheImage.Width != viewW || _sceneCacheImage.Height != viewH ||
                                     Math.Abs(_cacheZoom - _zoom) > 1e-9 ||
                                     Math.Abs(_cachePanX - _panX) > 0.01 ||
                                     Math.Abs(_cachePanY - _panY) > 0.01 ||
                                     _cacheEntityCount != _project.CadEntities.Count;
            if (sceneNeedsRebuild && !deferSceneRebuild)
            {
                using var sceneSurface = SKSurface.Create(new SKImageInfo(viewW, viewH));
                var bgCanvas = sceneSurface.Canvas;
                bgCanvas.Clear(new SKColor(14, 17, 23));
                try
                {
                    DrawStaticMapScene(bgCanvas, viewW, viewH, sharedPath);
                    // Публикуем новый кэш только после полностью успешной отрисовки.
                    var nextSceneImage = sceneSurface.Snapshot();
                    _sceneCacheImage?.Dispose();
                    _sceneCacheImage = nextSceneImage;
                    _cacheZoom = _zoom; _cachePanX = _panX; _cachePanY = _panY;
                    _cacheEntityCount = _project.CadEntities.Count;
                    _sceneCacheDirty = false;
                }
                catch (InvalidOperationException ex) when (
                    ex.Message.Contains("Collection was modified", StringComparison.OrdinalIgnoreCase))
                {
                    // Фоновый импорт мог изменить коллекцию во время PaintSurface.
                    // Не роняем всё приложение и сохраняем последний корректный кадр.
                    _sceneCacheDirty = true;
                    try { ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Camera Raw",
                        "Отрисовка пропущена: коллекция проекта изменилась во время кадра. Предыдущий кэш сохранён. " + ex); }
                    catch { }
                }
                catch (Exception ex)
                {
                    _sceneCacheDirty = true;
                    try { ExpertNormCAD.Engines.SessionBlackBoxLogger.Log("Camera Raw",
                        "Ошибка построения кадра; предыдущий кэш сохранён. " + ex); }
                    catch { }
                }
            }

            if (_sceneCacheImage != null)
            {
                if (deferSceneRebuild)
                {
                    float scale = (float)(_zoom / Math.Max(1e-9, _cacheZoom));
                    float offsetX = _panX - (float)(_cachePanX * scale);
                    float offsetY = _panY - (float)(_cachePanY * scale);
                    canvas.Save();
                    canvas.Translate(offsetX, offsetY);
                    canvas.Scale(scale);
                    canvas.DrawImage(_sceneCacheImage, 0, 0);
                    canvas.Restore();
                }
                else
                {
                    canvas.DrawImage(_sceneCacheImage, 0, 0);
                }
            }

            // Поверх кэша рисуем ТОЛЬКО лёгкие интерактивные слои
            if (_draftPts.Count > 0)
            {
                using var draftPaint = new SKPaint { Color = _activePreset.PreviewColor, StrokeWidth = 2.4f, Style = SKPaintStyle.Stroke };
                var previewPts = BuildPreviewVertices();
                sharedPath.Rewind();
                for (int i = 0; i < previewPts.Count; i++)
                {
                    var s = WorldToScreen(previewPts[i].X, previewPts[i].Y);
                    if (i == 0) sharedPath.MoveTo(s.SX, s.SY); else sharedPath.LineTo(s.SX, s.SY);
                }
                canvas.DrawPath(sharedPath, draftPaint);
            }

            if (_snapWorld.HasValue)
            {
                var sp = WorldToScreen(_snapWorld.Value.X, _snapWorld.Value.Y);
                using var snapPaint = new SKPaint { Color = new SKColor(52, 211, 153), StrokeWidth = 2f, Style = SKPaintStyle.Stroke };
                canvas.DrawCircle(sp.SX, sp.SY, 8f, snapPaint);
            }

            DrawCameralToolsOverlay(canvas);
            DrawBrushStitchLassoOverlay(canvas);
            DrawGroundColmapLassoOverlay(canvas);
            DrawLiveCaptureCircleSkia(canvas);
            DrawSelectionHighlightSkia(canvas);
            DrawInteractiveMovePreviewSkia(canvas);
            DrawInteractiveTrackVerifyOverlay(canvas);
            DrawGroupMove2PtsOverlay(canvas);
            CameralRealtimeTopologyGuard.DrawIssuesAndCursorTooltip(
                canvas, _activeTopologyIssues, _lastScreenCursor, _hoverObjectTooltip, (wx, wy) => WorldToScreen(wx, wy));
        }
        private void DrawGroundColmapLassoOverlay(SKCanvas canvas)
        {
            if (!_groundColmapLassoMode || _groundColmapLassoPoints.Count == 0) return;
            using var path = new SKPath();
            for (int i = 0; i < _groundColmapLassoPoints.Count; i++)
            {
                var p = _groundColmapLassoPoints[i];
                var screen = WorldToScreen(p.E, p.N);
                if (i == 0) path.MoveTo(screen.SX, screen.SY);
                else path.LineTo(screen.SX, screen.SY);
            }

            if (_groundColmapLassoCursor.HasValue)
            {
                var cursor = WorldToScreen(_groundColmapLassoCursor.Value.E, _groundColmapLassoCursor.Value.N);
                path.LineTo(cursor.SX, cursor.SY);
            }

            if (_groundColmapLassoPoints.Count >= 3)
            {
                using var fill = new SKPaint
                {
                    Color = new SKColor(14, 165, 233, 42),
                    Style = SKPaintStyle.Fill,
                    IsAntialias = true
                };
                using var fillPath = new SKPath(path);
                fillPath.Close();
                canvas.DrawPath(fillPath, fill);
            }

            using var stroke = new SKPaint
            {
                Color = new SKColor(56, 189, 248, 255),
                StrokeWidth = 2.8f,
                Style = SKPaintStyle.Stroke,
                IsAntialias = true
            };
            canvas.DrawPath(path, stroke);

            using var vertexPaint = new SKPaint { Color = new SKColor(224, 242, 254), Style = SKPaintStyle.Fill, IsAntialias = true };
            foreach (var p in _groundColmapLassoPoints)
            {
                var screen = WorldToScreen(p.E, p.N);
                canvas.DrawCircle(screen.SX, screen.SY, 2.7f, vertexPaint);
            }
        }

        private List<(double X, double Y)> BuildPreviewVertices()
        {
            if (_activeToolId == "NewObj" && _draftPts.Count == 1)
            {
                if (_geomInputShape == "RectBox")
                {
                    var p1 = _draftPts[0];
                    return new List<(double X, double Y)> { p1, (_cursorWorld.X, p1.Y), _cursorWorld, (p1.X, _cursorWorld.Y), p1 };
                }
                if (_geomInputShape == "CircleRad")
                {
                    var c = _draftPts[0];
                    double r = Math.Max(0.1, Math.Sqrt(Math.Pow(_cursorWorld.X - c.X, 2) + Math.Pow(_cursorWorld.Y - c.Y, 2)));
                    var ring = new List<(double X, double Y)>();
                    for (int i = 0; i <= 36; i++)
                    {
                        double a = i * 2.0 * Math.PI / 36.0;
                        ring.Add((c.X + r * Math.Cos(a), c.Y + r * Math.Sin(a)));
                    }
                    return ring;
                }
            }
            if ((_activeTool == CameralTool.Rect90 || (_activeToolId == "NewObj" && _selectedObjItem.GeomKind == ObjGeometryKind.Rect90)) && _draftPts.Count == 2)
            {
                var p1 = _draftPts.ElementAt(0);
                var p2 = _draftPts.ElementAt(1);
                double dx = p2.X - p1.X, dy = p2.Y - p1.Y;
                double len = Math.Max(1e-4, Math.Sqrt(dx * dx + dy * dy));
                double nx = -dy / len, ny = dx / len;
                double width = (_cursorWorld.X - p2.X) * nx + (_cursorWorld.Y - p2.Y) * ny;
                var p3 = (p2.X + nx * width, p2.Y + ny * width);
                var p4 = (p1.X + nx * width, p1.Y + ny * width);
                return new List<(double X, double Y)> { p1, p2, p3, p4, p1 };
            }
            return new List<(double X, double Y)>(_draftPts) { _cursorWorld };
        }
        /// <summary>
        /// Единый рендер камеральной вкладки в МСК-25: фотоподложки (сшитый GoPro-план и ортофото БПЛА),
        /// дежурные планшеты М 1:500 и коричневые маркеры колодцев.
        /// Чертёж и маркеры съёмки уже рисуются основным проходом — здесь только то, чего там нет.
        /// </summary>
        private void RenderUnifiedCameralWorkspace(SKCanvas canvas, int w, int h,
            Func<double, double, (float SX, float SY)> worldToScreen)
        {
            // 1. Фотоподложки: сшитый общий снимок GoPro и ортофото БПЛА
            foreach (var ortho in _project.Orthophotos.Where(o => o.IsVisible))
            {
                var bmp = GeoAndRasterEngine.GetOrDecodeBitmap(ortho.FilePath, out _);
                if (bmp == null) continue;

                var tl = worldToScreen(ortho.TopLeftX, ortho.TopLeftY);
                var br = worldToScreen(
                    ortho.TopLeftX + bmp.Width * Math.Abs(ortho.PixelSizeX),
                    ortho.TopLeftY - bmp.Height * Math.Abs(ortho.PixelSizeY));
                canvas.DrawBitmap(bmp, new SKRect(tl.SX, tl.SY, br.SX, br.SY));
            }

            // 2. Дежурные планшеты Администрации — пунктиром
            using var tabPaint = new SKPaint
            {
                Color = new SKColor(251, 191, 36, 160),
                StrokeWidth = 1.1f,
                Style = SKPaintStyle.Stroke,
                PathEffect = SKPathEffect.CreateDash(new[] { 6f, 4f }, 0f)
            };
            using var path = new SKPath();
            foreach (var ent in _project.CadEntities)
            {
                if (ent.Points.Count < 2 || !ent.LayerName.StartsWith("[Планшет_Адм]")) continue;

                path.Rewind();
                for (int i = 0; i < ent.Points.Count; i++)
                {
                    var displayPoint = GetDisplayCoordinates(ent.LayerName, ent.Points[i].X, ent.Points[i].Y);
                    var s = worldToScreen(displayPoint.X, displayPoint.Y);
                    if (i == 0) path.MoveTo(s.SX, s.SY);
                    else path.LineTo(s.SX, s.SY);
                }
                canvas.DrawPath(path, tabPaint);
            }

            // 3. Коричневые маркеры колодцев / трафика
            var (se, sn) = FieldMediaEngine.GpsOffsetMsk25;
            using var wellPaint = new SKPaint { Color = new SKColor(146, 64, 14, 240), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var wellRing = new SKPaint { Color = new SKColor(253, 224, 71, 220), StrokeWidth = 1.3f, Style = SKPaintStyle.Stroke, IsAntialias = true };
            foreach (var wv in FieldMediaScaleFilter.FilterMediaByScale(
                FieldMediaEngine.LoadedWellVideos.Where(w => FieldMediaEngine.IsMediaFolderEnabled(w.FilePath)).ToList(), _zoom, double.MinValue, double.MinValue, double.MaxValue, double.MaxValue))
            {
                var s = worldToScreen(wv.MskX + se, wv.MskY + sn);
                canvas.DrawCircle(s.SX, s.SY, 5.0f, wellPaint);
                canvas.DrawCircle(s.SX, s.SY, 5.0f, wellRing);
            }
        
            // Панорамы 360°, треки и маркеры дефектов — чтобы клик по ним был по видимым объектам
            if (ChkShowPhotoMesh?.IsChecked == true)
            {
                GroundMediaEngine.DrawGroundMediaOverlay(
                    canvas, is3D: false,
                    sampleGroundZ: (_, _) => 0.0,
                    baseElevationZ: 0.0,
                    worldToScreen: (wx, wy, _) => worldToScreen(wx, wy));
            }

            // Разреженные точки нативной сферической модели: только после подтверждённой посадки в МСК-25.
            if (ChkShowSphericalSparse?.IsChecked == true && GroundOrthophotoEngine.LastSphericalSparseMapPoints.Count > 0)
            {
                using var sparsePaint = new SKPaint
                {
                    Color = new SKColor(34, 211, 238, 190),
                    Style = SKPaintStyle.Fill,
                    IsAntialias = true
                };
                float radius = (float)Math.Clamp(_zoom * 1.15, 0.8, 2.2);
                foreach (var point in GroundOrthophotoEngine.LastSphericalSparseMapPoints)
                {
                    var screen = worldToScreen(point.E, point.N);
                    canvas.DrawCircle(screen.SX, screen.SY, radius, sparsePaint);
                }
            }

            // Always show the committed download boundary; while drawing, show a live preview rectangle.
            var boundary = _project.ProjectBoundaryPolygon;
            bool hasBoundary = boundary != null && boundary.Count >= 4;
            bool showPreview = _satelliteBoundaryDrawMode &&
                               _satelliteBoundaryFirstCorner.HasValue &&
                               _satelliteBoundaryCurrentCorner.HasValue;
            if (hasBoundary || showPreview)
            {
                using var boundaryPath = new SKPath();
                if (showPreview)
                {
                    var a = _satelliteBoundaryFirstCorner!.Value;
                    var b = _satelliteBoundaryCurrentCorner!.Value;
                    var p0 = worldToScreen(a.X, a.Y);
                    var p1 = worldToScreen(b.X, a.Y);
                    var p2 = worldToScreen(b.X, b.Y);
                    var p3 = worldToScreen(a.X, b.Y);
                    boundaryPath.MoveTo(p0.SX, p0.SY);
                    boundaryPath.LineTo(p1.SX, p1.SY);
                    boundaryPath.LineTo(p2.SX, p2.SY);
                    boundaryPath.LineTo(p3.SX, p3.SY);
                    boundaryPath.Close();
                }
                else
                {
                    for (int i = 0; i < boundary.Count; i++)
                    {
                        var p = worldToScreen(boundary[i].X, boundary[i].Y);
                        if (i == 0) boundaryPath.MoveTo(p.SX, p.SY);
                        else boundaryPath.LineTo(p.SX, p.SY);
                    }
                    boundaryPath.Close();
                }

                using var boundaryFill = new SKPaint
                {
                    Color = showPreview ? new SKColor(14, 165, 233, 38) : new SKColor(34, 197, 94, 28),
                    Style = SKPaintStyle.Fill,
                    IsAntialias = true
                };
                using var boundaryStroke = new SKPaint
                {
                    Color = showPreview ? new SKColor(56, 189, 248, 245) : new SKColor(74, 222, 128, 245),
                    StrokeWidth = 2.5f,
                    Style = SKPaintStyle.Stroke,
                    IsAntialias = true,
                    PathEffect = showPreview ? SKPathEffect.CreateDash(new[] { 9f, 5f }, 0f) : null
                };
                canvas.DrawPath(boundaryPath, boundaryFill);
                canvas.DrawPath(boundaryPath, boundaryStroke);
            }
}

        private void CameralCanvas_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Delete && _cameralSelectedEntity != null)
            {
                DeleteSelectedInCameral();
                e.Handled = true;
            }
        }

        /// <summary>Отметка Z по ближайшей вершине чертежа.</summary>
        private double TerrainZNear(double wx, double wy)
        {
            double bestDist = double.MaxValue;
            double bestZ = 0.0;

            foreach (var en in _project.CadEntities)
            {
                if (en.PointZ.Count == 0) continue;
                for (int i = 0; i < en.Points.Count && i < en.PointZ.Count; i++)
                {
                    double dx = en.Points[i].X - wx;
                    double dy = en.Points[i].Y - wy;
                    double d = dx * dx + dy * dy;
                    if (d < bestDist) { bestDist = d; bestZ = en.PointZ[i]; }
                }
            }

            return bestZ;
        }

        private void BtnCamClearTracks_Click(object sender, RoutedEventArgs e)
        {
            // Скрываем визуализацию, но не удаляем импортированные исходные GPS-треки.
            GroundMediaEngine.ShowVideoGpsTracks = false;
            _sceneCacheDirty = true;
            CameralCanvas.InvalidateVisual();
            if (TxtCameralStatus != null)
                TxtCameralStatus.Text = "GPS-треки скрыты с плана. Исходные данные и смещённые точки сохранены; включите «Фото 360°/БПЛА», чтобы показать их снова.";
        }

        private void BtnCamMovePoint_Click(object sender, RoutedEventArgs e)
        {
            bool on = FieldMediaDragController.ToolMode == MediaMoveToolMode.MoveSinglePoint;
            FieldMediaDragController.SetToolMode(on ? MediaMoveToolMode.Off : MediaMoveToolMode.MoveSinglePoint);

            BtnCamMovePoint.Content = on ? "🧲 Двигать точку" : "🧲 Двигать точку: ВКЛ";
            BtnCamMoveBatch.Content = "🧲 Весь трек";
            TxtCameralStatus.Text = on
                ? "Перенос точек съёмки выключен."
                : "Режим «Двигать точку»: ЛКМ по маркеру, затем ЛКМ по месту на чертеже.";
        }

        private void BtnCamMoveBatch_Click(object sender, RoutedEventArgs e)
        {
            bool on = FieldMediaDragController.ToolMode == MediaMoveToolMode.MoveEntireBatch;
            FieldMediaDragController.SetToolMode(on ? MediaMoveToolMode.Off : MediaMoveToolMode.MoveEntireBatch);

            BtnCamMoveBatch.Content = on ? "🧲 Весь трек" : "🧲 Весь трек: ВКЛ";
            BtnCamMovePoint.Content = "🧲 Двигать точку";
            TxtCameralStatus.Text = on
                ? "Перенос массива съёмок выключен."
                : "Режим «Весь трек»: ЛКМ по любой точке съёмки, затем ЛКМ по месту — сдвинется вся съёмка объекта.";
        }

        private void BtnToggleSidebarSide_Click(object sender, RoutedEventArgs e)
        {
            _cameralSidebarOnRight = !_cameralSidebarOnRight;
            if (_cameralSidebarOnRight)
            {
                LeftCameralSidebarCol.Width = new GridLength(1, GridUnitType.Star);
                RightCameralCanvasCol.Width = new GridLength(280);
                Grid.SetColumn(BdPhotoSidebar, 2);
                Grid.SetColumn(BdStepHint, 0);
                Grid.SetColumn(CameralCanvas, 0);
                TxtCameralStatus.Text = "Боковая панель перенесена вправо. Синюю разделительную полосу можно перетаскивать.";
            }
            else
            {
                LeftCameralSidebarCol.Width = new GridLength(280);
                RightCameralCanvasCol.Width = new GridLength(1, GridUnitType.Star);
                Grid.SetColumn(BdPhotoSidebar, 0);
                Grid.SetColumn(BdStepHint, 2);
                Grid.SetColumn(CameralCanvas, 2);
                TxtCameralStatus.Text = "Боковая панель возвращена влево. Синюю разделительную полосу можно перетаскивать.";
            }
            CameralCanvas.InvalidateVisual();
        }

        private static bool IsPointInsideFilledEntity(CadPolylineEntity entity, double x, double y)
        {
            bool inside = false;
            var pts = entity.Points;
            int count = pts.Count;
            if (count > 1 && Math.Abs(pts[0].X - pts[count - 1].X) < 1e-8 &&
                Math.Abs(pts[0].Y - pts[count - 1].Y) < 1e-8) count--;
            if (count < 3) return false;

            for (int i = 0, j = count - 1; i < count; j = i++)
            {
                var a = pts[i];
                var b = pts[j];
                bool crosses = ((a.Y > y) != (b.Y > y)) &&
                    (x < (b.X - a.X) * (y - a.Y) / ((b.Y - a.Y) == 0 ? 1e-20 : (b.Y - a.Y)) + a.X);
                if (crosses) inside = !inside;
            }
            return inside;
        }

        private void CameralCanvas_MouseDown(object sender, MouseButtonEventArgs e)
        {
            _lastTrackClickCount = e.ClickCount;
            _mouseDown = GetSkiaMousePos(e);
            _lastMouse = _mouseDown;

            if (_groundColmapLassoMode)
            {
                if (e.ChangedButton == MouseButton.Right)
                {
                    _groundColmapLassoCompletion?.TrySetResult(null);
                    e.Handled = true;
                    return;
                }
                if (e.ChangedButton == MouseButton.Left)
                {
                    _groundColmapLassoDrawing = true;
                    _groundColmapLassoPoints.Clear();
                    _groundColmapLassoLastScreen = _mouseDown;
                    _groundColmapLassoCursor = ((_mouseDown.X - _panX) / _zoom, -(_mouseDown.Y - _panY) / _zoom);
                    _groundColmapLassoPoints.Add(_groundColmapLassoCursor.Value);
                    CameralCanvas.CaptureMouse();
                    CameralCanvas.InvalidateVisual();
                    e.Handled = true;
                    return;
                }
                e.Handled = true;
                return;
            }

            if (_satelliteBoundaryDrawMode)
            {
                if (e.ChangedButton == MouseButton.Right)
                {
                    _satelliteBoundaryDrawMode = false;
                    _satelliteBoundaryFirstCorner = null;
                    _satelliteBoundaryCurrentCorner = null;
                    BtnCamSetSatelliteBoundary.Content = _project.ProjectBoundaryPolygon.Count >= 3 ? "▭ Область задана ✓" : "▭ Обвести область";
                    CameralCanvas.InvalidateVisual();
                    TxtCamSatelliteGuide.Text = "Выделение области отменено. Граница проекта не изменена.";
                    e.Handled = true;
                    return;
                }
                if (e.ChangedButton == MouseButton.Left)
                {
                    double bx = (_mouseDown.X - _panX) / _zoom;
                    double by = -(_mouseDown.Y - _panY) / _zoom;
                    if (_satelliteBoundaryFirstCorner == null)
                    {
                        _satelliteBoundaryFirstCorner = (bx, by);
                        _satelliteBoundaryCurrentCorner = (bx, by);
                        TxtCamSatelliteGuide.Text = $"Первый угол: E={bx:F2}, N={by:F2}. Перемещайте курсор: рамка покажет область. Щёлкните по противоположному углу.";
                        CameralCanvas.InvalidateVisual();
                    }
                    else
                    {
                        var a = _satelliteBoundaryFirstCorner.Value;
                        double minE = Math.Min(a.X, bx), maxE = Math.Max(a.X, bx);
                        double minN = Math.Min(a.Y, by), maxN = Math.Max(a.Y, by);
                        if (maxE - minE < 0.5 || maxN - minN < 0.5)
                        {
                            TxtCamSatelliteGuide.Text = "Область слишком мала. Укажите противоположный угол дальше от первой точки.";
                        }
                        else
                        {
                            _project.ProjectBoundaryPolygon.Clear();
                            _project.ProjectBoundaryPolygon.AddRange(new[]
                            {
                                (minE, minN), (maxE, minN), (maxE, maxN), (minE, maxN), (minE, minN)
                            });
                            _satelliteBoundaryDrawMode = false;
                            _satelliteBoundaryFirstCorner = null;
                            _satelliteBoundaryCurrentCorner = null;
                            BtnCamSetSatelliteBoundary.Content = "▭ Область задана ✓";
                            TxtCamSatelliteGuide.Text = $"Область задана: {maxE-minE:F1} × {maxN-minN:F1} м. Теперь нажмите «Скачать область».";
                            _onProjectUpdated?.Invoke();
                        }
                    }
                    e.Handled = true;
                    return;
                }
            }

            // Зажатое колёсико (средняя кнопка) или Пробел+ЛКМ — сдвиг карты ВСЕГДА, даже при активном карандаше
            if (e.MiddleButton == MouseButtonState.Pressed ||
                (e.LeftButton == MouseButtonState.Pressed && Keyboard.IsKeyDown(Key.Space)))
            {
                _isPanning = true;
                CameralCanvas.CaptureMouse();
                return;
            }

            if (e.LeftButton == MouseButtonState.Pressed && FieldMediaDragController.IsActiveTool)
            {
                double dwx = (_mouseDown.X - _panX) / _zoom;
                double dwy = -(_mouseDown.Y - _panY) / _zoom;

                if (FieldMediaDragController.HandleLeftMouseDown((float)_mouseDown.X, (float)_mouseDown.Y, dwx, dwy,
                        (a, b) => WorldToScreen(a, b), _project, out string hint))
                {
                    PushCameralUndoState("Перенос точки/трека фотосъёмки");

                    if (!string.IsNullOrEmpty(hint)) TxtCameralStatus.Text = hint;
                    CameralCanvas.InvalidateVisual();
                    return;
                }
            }

            double mouseWorldX = (_mouseDown.X - _panX) / _zoom;
            double mouseWorldY = -(_mouseDown.Y - _panY) / _zoom;
            if (_isQuickEditMode && HandleQuickEditMouseDown(mouseWorldX, mouseWorldY, e.ChangedButton)) return;
            if (HandleBrushStitchMouseDown(mouseWorldX, mouseWorldY, e.ChangedButton)) return;

            // Инструменты метрики (карандаш и др.)
            if (e.LeftButton == MouseButtonState.Pressed &&
                HandleMetricToolMouseDown((_mouseDown.X - _panX) / _zoom, -(_mouseDown.Y - _panY) / _zoom, MouseButton.Left))
                return;

            bool isDrawingOrEditMode = _activeTool != CameralTool.None ||
                                       _activeToolId != "Select" ||
                                       _isPointSignMode ||
                                       _isRadiusDotMode ||
                                       _isRadiusDeleteMode ||
                                       _groupSnapStage != GroupSnapStage.Off ||
                                       _trackVerifyState != TrackVerifyState.Off ||
                                       _isBrushStitchMode;

            if (e.MiddleButton == MouseButtonState.Pressed ||
                (e.LeftButton == MouseButtonState.Pressed && !isDrawingOrEditMode && _geomInputShape != "Freehand" && _photoSnapStep == 0))
            {
                _isPanning = true;
                CameralCanvas.CaptureMouse();
            }
        }
        private void CameralCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            var pos = GetSkiaMousePos(e);
            double wx = (pos.X - _panX) / _zoom, wy = -(pos.Y - _panY) / _zoom;

            if (_groundColmapLassoMode)
            {
                _groundColmapLassoCursor = (wx, wy);
                if (_groundColmapLassoDrawing && e.LeftButton == MouseButtonState.Pressed)
                {
                    double dx = pos.X - _groundColmapLassoLastScreen.X;
                    double dy = pos.Y - _groundColmapLassoLastScreen.Y;
                    if (dx * dx + dy * dy >= 9.0)
                    {
                        _groundColmapLassoPoints.Add((wx, wy));
                        _groundColmapLassoLastScreen = pos;
                    }
                }
                CameralCanvas.InvalidateVisual();
                return;
            }

            // Live preview of the satellite download rectangle while the second corner is being chosen.
            if (_satelliteBoundaryDrawMode && _satelliteBoundaryFirstCorner != null)
            {
                _satelliteBoundaryCurrentCorner = (wx, wy);
                CameralCanvas.InvalidateVisual();
            }

            if (_isPanning && (Math.Abs(pos.X - _mouseDown.X) > 2.0 || Math.Abs(pos.Y - _mouseDown.Y) > 2.0))
            {
                _panX += (float)(pos.X - _lastMouse.X);
                _panY += (float)(pos.Y - _lastMouse.Y);
                _lastMouse = pos;
                _sceneCacheDirty = true;
                CameralCanvas.InvalidateVisual();
                return;
            }

            if (_isQuickEditMode && HandleQuickEditMouseMove(wx, wy))
            {
                CameralCanvas.InvalidateVisual();
                return;
            }
            if (HandleBrushStitchMouseMove(wx, wy)) return;

            if (HandleMetricToolMouseMove(wx, wy)) return;

            if (_activeToolId == "DotCircle" || _activeToolId == "DelCircle")
            {
                var polylines = _project.CadEntities
                    .Where(en => en.IsVisible && en.Points.Count >= 1)
                    .Select(en => (IList<System.Windows.Point>)en.Points
                        .Select(pt => new System.Windows.Point(pt.X, pt.Y)).ToList())
                    .ToList();

                UpdateLiveCaptureCircle(
                    pos,
                    new System.Windows.Point(wx, wy),
                    polylines,
                    p => { var sc = WorldToScreen(p.X, p.Y); return new System.Windows.Point(sc.SX, sc.SY); });
            }

            if (FieldMediaDragController.IsDragging &&
                FieldMediaDragController.HandleLeftMouseMove(wx, wy, _project))
            {
                CameralCanvas.InvalidateVisual();
                return;
            }

            TxtCameralCoords.Text = $"МСК-25: E={wx:F2}; N={wy:F2}";

            // Панорамирование карты
            if (_isPanning && (Math.Abs(pos.X - _mouseDown.X) > 5.0 || Math.Abs(pos.Y - _mouseDown.Y) > 5.0))
            {
                _panX += (float)(pos.X - _lastMouse.X);
                _panY += (float)(pos.Y - _lastMouse.Y);
                _lastMouse = pos;
                _sceneCacheDirty = true;
                CameralCanvas.InvalidateVisual();
                return;
            }

            // Магнитную привязку считаем только когда включён инструмент рисования или редактирования
            bool needSnap = !_isBrushStitchMode &&
                            (_activeTool != CameralTool.None ||
                             _activeToolId is "NewObj" or "MoveNode" or "MoveSeg" or "AddNode" or "DelNode" or "Join");
            var prevSnap = _snapWorld;
            _snapWorld = needSnap ? FindSnapPoint(wx, wy, 12.0 / Math.Max(0.1, _zoom)) : null;
            _cursorWorld = _snapWorld ?? (wx, wy);

            bool needOverlayRedraw = _draftPts.Count > 0 || prevSnap != _snapWorld ||
                                     _groupSnapStage == GroupSnapStage.PickTargetMapPoint ||
                                     _activeToolId is "DotCircle" or "DelCircle" or "MoveNode" or "MoveSeg";

            // Тяжёлый поиск подсказок — только в режиме выбора и не чаще 1 раза в 180 мс
            long nowTicks = Environment.TickCount64;
            if (_activeToolId == "NewObj")
            {
                if (nowTicks - _lastHoverCheckTicks > 90)
                {
                    UpdateRealtimeTopologyAndTooltip(pos, wx, wy);
                    _lastHoverCheckTicks = nowTicks;
                    needOverlayRedraw = true;
                }
            }
            else if (_activeToolId == "Select" && _trackVerifyState == TrackVerifyState.Off && nowTicks - _lastHoverCheckTicks > 180)
            {
                UpdateRealtimeTopologyAndTooltip(pos, wx, wy);
                _lastHoverCheckTicks = nowTicks;
                needOverlayRedraw = true;
            }

            if (needOverlayRedraw)
                CameralCanvas.InvalidateVisual();
        }
        private void CameralCanvas_MouseUp(object sender, MouseButtonEventArgs e)
        {
            var pos = GetSkiaMousePos(e);

            if (_groundColmapLassoMode && e.ChangedButton == MouseButton.Left && _groundColmapLassoDrawing)
            {
                double wx = (pos.X - _panX) / _zoom, wy = -(pos.Y - _panY) / _zoom;
                if (_groundColmapLassoPoints.Count == 0 ||
                    Math.Pow(pos.X - _groundColmapLassoLastScreen.X, 2) +
                    Math.Pow(pos.Y - _groundColmapLassoLastScreen.Y, 2) >= 1.0)
                    _groundColmapLassoPoints.Add((wx, wy));
                _groundColmapLassoDrawing = false;
                CameralCanvas.ReleaseMouseCapture();

                double twiceArea = 0;
                for (int i = 0, j = _groundColmapLassoPoints.Count - 1; i < _groundColmapLassoPoints.Count; j = i++)
                    twiceArea += _groundColmapLassoPoints[j].E * _groundColmapLassoPoints[i].N -
                                 _groundColmapLassoPoints[i].E * _groundColmapLassoPoints[j].N;

                if (_groundColmapLassoPoints.Count >= 3 && Math.Abs(twiceArea) >= 2.0)
                {
                    TxtCameralStatus.Text = $"Область лассо подтверждена: {_groundColmapLassoPoints.Count} вершин. Начинаю отбор фотографий...";
                    _groundColmapLassoCompletion?.TrySetResult(_groundColmapLassoPoints.ToArray());
                }
                else
                {
                    TxtCameralStatus.Text = "Контур слишком мал. Обведите область ещё раз; Esc — отмена.";
                    _groundColmapLassoPoints.Clear();
                    _groundColmapLassoCursor = null;
                }
                CameralCanvas.InvalidateVisual();
                e.Handled = true;
                return;
            }

            if (e.ChangedButton == MouseButton.Left && FieldMediaDragController.IsActiveTool)
            {
                double uwx = (pos.X - _panX) / _zoom;
                double uwy = -(pos.Y - _panY) / _zoom;

                if (FieldMediaDragController.HandleLeftMouseUp(uwx, uwy, out string upHint))
                {
                    if (!string.IsNullOrEmpty(upHint)) TxtCameralStatus.Text = upHint;
                    CameralCanvas.InvalidateVisual();
                    return;
                }
            }
            // Завершение карандаша / прямоугольника / окружности — до проверки «это клик или протяжка»
            double mwx = (pos.X - _panX) / _zoom, mwy = -(pos.Y - _panY) / _zoom;
            if (e.ChangedButton == MouseButton.Left && _geometryPickMode)
            {
                var pickedFill = _project.CadEntities.LastOrDefault(ent =>
                    ent.IsVisible && ent.Points.Count >= 4 &&
                    !VegetationBoundaryEngine.IsProtectedVegetation(ent) &&
                    IsVegetationSourceContour(ent) && IsPointInsideFilledEntity(ent, mwx, mwy));
                _geometryPickMode = false;
                if (pickedFill != null)
                {
                    _selectedEnt = pickedFill;
                    
                }
                else
                {
                    
                    TxtCameralStatus.Text = "В этой точке не найден залитый контур растительности. Повторите выбор внутри заливки.";
                }
                CameralCanvas.InvalidateVisual();
                return;
            }
            if (_isQuickEditMode && HandleQuickEditMouseUp(e.ChangedButton))
            {
                CameralCanvas.InvalidateVisual();
                return;
            }
            if (HandleMetricToolMouseUp(mwx, mwy, e.ChangedButton)) return;

            bool isClick = Math.Sqrt(Math.Pow(pos.X - _mouseDown.X, 2) + Math.Pow(pos.Y - _mouseDown.Y, 2)) < 5.0;
            bool wasPanning = _isPanning;
            _isPanning = false;
            CameralCanvas.ReleaseMouseCapture();

            if (!isClick)
            {
                if (wasPanning)
                {
                    _sceneCacheDirty = true;
                    CameralCanvas.InvalidateVisual();
                }
                return;
            }

            if (ExecuteMetricEditClick(mwx, mwy, e.ChangedButton)) return;
            if (ExecuteExtraToolClick(mwx, mwy, e.ChangedButton)) return;
            if (HandleInteractiveTrackMouseUp(mwx, mwy, e.ChangedButton, _lastTrackClickCount)) return;
            if (HandleGroupMoveToPointClick(mwx, mwy, e.ChangedButton)) return;

            if (e.ChangedButton == MouseButton.Left && _activeToolId == "Select" && !_isHandPanMode)
            {
                if (TryOpenCameralMediaAt(mwx, mwy))
                    return;

                var picked = FindEntityNearWorld(mwx, mwy, 10.0 / Math.Max(0.15, _zoom), out _, out _);

                if (picked != null)
                    SetSelectionBatch(new[] { picked }, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
                else if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                    ClearSelectionBatch();

                return;
            }

            // Отдельный замкнутый ручной контур третьего этапа 2D.
            if (e.ChangedButton == MouseButton.Right && _activeToolId == "SatelliteManual")
            {
                if (_draftPts.Count >= 3)
                {
                    PushCameralUndoState("Ручной контур спутниковой 2D-векторизации — этап 3");
                    var pts = _draftPts.ToList();
                    if (Math.Sqrt(Math.Pow(pts[^1].X - pts[0].X, 2) + Math.Pow(pts[^1].Y - pts[0].Y, 2)) > 0.02) pts.Add(pts[0]);
                    var entity = new CadPolylineEntity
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
                    };
                    foreach (var p in pts) { entity.Points.Add(p); entity.PointZ.Add(0.0); }
                    _project.CadEntities.Add(entity);
                    _project.RebuildLayerStatesFromEntities();
                    _selectedEnt = entity;
                    _cameralSelectedEntity = entity;
                    SetSelectionBatch(new[] { entity }, false);
                    TxtCameralStatus.Text = $"Ручной 2D-контур создан: вершин {pts.Count - 1}. Он отдельный и ожидает подтверждения.";
                }
                else TxtCameralStatus.Text = "Для ручного замкнутого контура нужно минимум три вершины. Нажмите Esc для отмены.";
                _draftPts.Clear();
                _activeToolId = "Select";
                _sceneCacheDirty = true;
                CameralCanvas.InvalidateVisual();
                _onProjectUpdated?.Invoke();
                return;
            }

            // ---- Инструменты плавающего пульта ----
            if (e.ChangedButton == MouseButton.Right && _activeToolId == "NewObj")
            {
                bool isPoly = _selectedObjItem.GeomKind == ObjGeometryKind.Polygon || _selectedObjItem.GeomKind == ObjGeometryKind.Rect90;
                int minPts = isPoly ? 3 : 2;

                if (_draftPts.Count >= minPts)
                {
                    CommitObjItemEntity(_draftPts);
                    _draftPts.Clear();
                    CameralCanvas.InvalidateVisual();
                }
                else
                {
                    TxtCameralStatus.Text = isPoly
                        ? $"Для площадного объекта «{_selectedObjItem.Name}» нужно минимум 3 точки (сейчас: {_draftPts.Count})."
                        : "Для линии нужно минимум 2 точки.";
                }
                return;
            }

            if (e.ChangedButton == MouseButton.Left && _activeToolId != "Select")
            {
                if (_activeToolId == "SatelliteManual")
                {
                    _draftPts.Add(_cursorWorld);
                    TxtCameralStatus.Text = $"Ручной контур этапа 3: добавлена вершина {_draftPts.Count}. ПКМ — замкнуть; Esc — отменить.";
                    CameralCanvas.InvalidateVisual();
                    return;
                }
                if (_activeToolId == "DotCircle")
                {
                    var polylines = _project.CadEntities.Where(en => en.IsVisible && en.Points.Count > 0)
                        .Select(en => (IList<Point>)en.Points.Select(p => new Point(p.X, p.Y)).ToList()).ToList();

                    int cnt = CameralTopologyEngineV2.MergeVerticesInCircle(
                        new Point(_cursorWorld.X, _cursorWorld.Y),
                        CameralClassifierEngineV2.Settings.CaptureRadiusMeters, polylines);

                    int pi = 0;
                    foreach (var en in _project.CadEntities)
                    {
                        if (!en.IsVisible || en.Points.Count == 0) continue;
                        var src = polylines[pi++];
                        en.Points.Clear();
                        foreach (var p in src) en.Points.Add((p.X, p.Y));
                    }

                    TxtCameralStatus.Text = $"Круг .dot: стянуто вершин в общую точку: {cnt}";
                    CameralCanvas.InvalidateVisual();
                    return;
                }

                if (_activeToolId == "DelCircle")
                {
                    double r = CameralClassifierEngineV2.Settings.CaptureRadiusMeters;
                    int removed = 0;

                    foreach (var en in _project.CadEntities.Where(x => x.IsVisible && x.Points.Count > 2).ToList())
                    {
                        int before = en.Points.Count;
                        en.Points.RemoveAll(p => (p.X - _cursorWorld.X) * (p.X - _cursorWorld.X) +
                                                 (p.Y - _cursorWorld.Y) * (p.Y - _cursorWorld.Y) <= r * r
                                                 && en.Points.Count > 2);
                        removed += (before - en.Points.Count);
                    }

                    TxtCameralStatus.Text = $"Круг .del: удалено вершин: {removed}";
                    CameralCanvas.InvalidateVisual();
                    return;
                }

                if (_activeToolId == "NewObj")
                {
                    if (_selectedObjItem.GeomKind == ObjGeometryKind.Point)
                    {
                        CommitObjItemEntity(new List<(double X, double Y)> { _cursorWorld });
                        CameralCanvas.InvalidateVisual();
                        return;
                    }

                    if (_selectedObjItem.GeomKind == ObjGeometryKind.Rect90)
                    {
                        _draftPts.Add(_cursorWorld);
                        if (_draftPts.Count == 3)
                        {
                            var p1 = _draftPts[0];
                            var p2 = _draftPts[1];
                            double dx = p2.X - p1.X, dy = p2.Y - p1.Y;
                            double len = Math.Max(1e-4, Math.Sqrt(dx * dx + dy * dy));
                            double nx = -dy / len, ny = dx / len;
                            double w = (_cursorWorld.X - p2.X) * nx + (_cursorWorld.Y - p2.Y) * ny;

                            var box = new List<(double X, double Y)>
                            {
                                p1, p2,
                                (p2.X + nx * w, p2.Y + ny * w),
                                (p1.X + nx * w, p1.Y + ny * w),
                                p1
                            };

                            CommitObjItemEntity(box);
                            _draftPts.Clear();
                        }
                        CameralCanvas.InvalidateVisual();
                        return;
                    }

                    _draftPts.Add(_cursorWorld);
                    CameralCanvas.InvalidateVisual();
                    return;
                }
            }

            // Камеральные режимы точечной правки
            if (e.ChangedButton == MouseButton.Left)
            {
                if (_isRadiusDeleteMode)
                {
                    int delCnt = CameralTopologyEngine.DeleteVerticesInRadius(
                        _project, _cursorWorld.X, _cursorWorld.Y, CameralClassifierEngine.Settings.CursorRadiusMeters);

                    TxtCameralStatus.Text = $"Режим .del: удалено вершин {delCnt}.";
                    CameralCanvas.InvalidateVisual();
                    return;
                }

                if (_isRadiusDotMode)
                {
                    int snapCnt = CameralTopologyEngine.SnapVerticesInRadius(
                        _project, _cursorWorld.X, _cursorWorld.Y, CameralClassifierEngine.Settings.CursorRadiusMeters);

                    TxtCameralStatus.Text = $"Режим .dot: согласовано вершин {snapCnt}.";
                    CameralCanvas.InvalidateVisual();
                    return;
                }

                if (_isPointSignMode)
                {
                    var ptEnt = new CadPolylineEntity
                    {
                        LayerName = _activeObjItem.LayerName,
                        Material = _activeObjItem.Code,
                        NetworkType = _activeObjItem.NetworkType,
                        IsEngineeringNetwork = _activeObjItem.IsEngineeringNetwork,
                        IsUserEdited = true
                    };

                    ptEnt.Points.Add((_cursorWorld.X - 0.25, _cursorWorld.Y - 0.25));
                    ptEnt.Points.Add((_cursorWorld.X + 0.25, _cursorWorld.Y + 0.25));

                    _project.CadEntities.Add(ptEnt);
                    _selectedEnt = ptEnt;

                    CameralClassifierEngine.RegisterHotItem(_activeObjItem);
                    RefreshHotPalette();

                    TxtCameralStatus.Text = $"Установлен знак [{_activeObjItem.Code}] «{_activeObjItem.Title}».";
                    CameralCanvas.InvalidateVisual();
                    return;
                }
            }

            if (e.ChangedButton == MouseButton.Right && _activeTool == CameralTool.StraightLine)
            {
                _draftPts.Clear();
                _activeTool = CameralTool.None;
                UpdateLegacyToolButtonStates();
                TxtCameralStatus.Text = "Построение отрезка отменено. Геометрия проекта не изменена.";
                CameralCanvas.InvalidateVisual();
                return;
            }

            if (e.ChangedButton == MouseButton.Right && _activeTool == CameralTool.Polyline && _draftPts.Count >= 2)
            {
                CommitDrawnEntity(_draftPts);
                _draftPts.Clear();
                _activeTool = CameralTool.None;
                return;
            }
            if (e.ChangedButton == MouseButton.Left)
            {
                // Единый клик: колодец / панорама / кадр / линия схемы
                if (_activeTool == CameralTool.None && _photoSnapStep == 0)
                {
                    if (HandleCameralCanvasClick((float)pos.X, (float)pos.Y,
                            (wx, wy) => WorldToScreen(wx, wy),
                            (wx, wy) => TerrainZNear(wx, wy)))
                        return;
                }

                if (_photoSnapStep == 1)
                {
                    double wx = (pos.X - _panX) / _zoom, wy = -(pos.Y - _panY) / _zoom;
                    _photoSnapPt1 = (wx, wy);
                    _photoSnapStep = 2;
                    BtnSnapPhotoToDxf.Content = "2) Клик на угол/люк DXF";
                    TxtCameralStatus.Text = "Шаг 2: теперь кликните на этот же угол здания, люк или поворот бордюра на чертеже DXF.";
                    return;
                }
                if (_photoSnapStep == 2)
                {
                    double dx = _cursorWorld.X - _photoSnapPt1.X;
                    double dy = _cursorWorld.Y - _photoSnapPt1.Y;

                    FieldMediaEngine.GpsOffsetMsk25 = (
                        FieldMediaEngine.GpsOffsetMsk25.ShiftE + dx,
                        FieldMediaEngine.GpsOffsetMsk25.ShiftN + dy);

                    if (PhotogrammetryEngine.HighResTerrainTexture != null)
                    {
                        var b = PhotogrammetryEngine.TerrainTextureBounds;
                        PhotogrammetryEngine.TerrainTextureBounds = (b.MinE + dx, b.MaxE + dx, b.MinN + dy, b.MaxN + dy);
                    }
                    foreach (var ortho in _project.Orthophotos)
                    {
                        ortho.TopLeftX += dx;
                        ortho.TopLeftY += dy;
                    }

                    PhotogrammetryEngine.BuildBlocksFromPolygon(_project);
                    LstPhotoBlocks.ItemsSource = null;
                    LstPhotoBlocks.ItemsSource = PhotogrammetryEngine.PolygonBlocks;

                    _photoSnapStep = 0;
                    BtnSnapPhotoToDxf.Content = "🎯 Привязать по DXF";
                    TxtCameralStatus.Text = $"Посадка выполнена и сохранена! Сдвиг: ΔE={FieldMediaEngine.GpsOffsetMsk25.ShiftE:F2} м, ΔN={FieldMediaEngine.GpsOffsetMsk25.ShiftN:F2} м.";
                    CameralCanvas.InvalidateVisual();
                    _onProjectUpdated?.Invoke();
                    return;
                }
                if (_activeTool == CameralTool.StraightLine)
                {
                    if (_draftPts.Count == 0)
                    {
                        _draftPts.Add(_cursorWorld);
                        TxtCameralStatus.Text = $"Начало отрезка задано: E={_cursorWorld.X:F2}; N={_cursorWorld.Y:F2}. Укажите конечную точку.";
                        CameralCanvas.InvalidateVisual();
                        return;
                    }

                    var start = _draftPts[0];
                    var end = _cursorWorld;
                    double dx = end.X - start.X;
                    double dy = end.Y - start.Y;
                    if (Math.Sqrt(dx * dx + dy * dy) < 0.001)
                    {
                        TxtCameralStatus.Text = "Конечная точка слишком близко к начальной. Укажите другую точку или ПКМ для отмены.";
                        return;
                    }

                    CommitDrawnEntity(new List<(double X, double Y)> { start, end });
                    _draftPts.Clear();
                    _activeTool = CameralTool.None;
                    UpdateLegacyToolButtonStates();
                    CameralCanvas.InvalidateVisual();
                    return;
                }

                if (_activeTool == CameralTool.Polyline)
                {
                    _draftPts.Add(_cursorWorld);
                    CameralCanvas.InvalidateVisual();
                }
                else if (_activeTool == CameralTool.Rect90)
                {
                    _draftPts.Add(_cursorWorld);
                    if (_draftPts.Count == 3)
                    {
                        var rectPts = BuildPreviewVertices();
                        CommitDrawnEntity(rectPts);
                        _draftPts.Clear();
                        _activeTool = CameralTool.None;
                    }
                    CameralCanvas.InvalidateVisual();
                }
            }
        }
        /// <summary>Сохранение нарисованного объекта по коду ГОСТ (пульт/Легенда).</summary>
        private void CommitObjItemEntity(List<(double X, double Y)> pts)
        {
            PushCameralUndoState($"Создание [{_selectedObjItem.Code}] {_selectedObjItem.Name}");
            bool isProject = _isProjectDesignActive;
            var ent = new CadPolylineEntity
            {
                LayerName = isProject ? $"{_selectedObjItem.LayerName}_Проект" : _selectedObjItem.LayerName,
                Material = _selectedObjItem.Code,
                WorkStatus = isProject ? EngineeringWorkStatus.Projected : EngineeringWorkStatus.Existing,
                IsUserEdited = true
            };

            ent.Points.AddRange(pts);

            if ((_selectedObjItem.GeomKind == ObjGeometryKind.Polygon || _selectedObjItem.GeomKind == ObjGeometryKind.Rect90) &&
                ent.Points.Count >= 3 && ent.Points[0] != ent.Points[^1])
                ent.Points.Add(ent.Points[0]);
            var denseHeights = ent.Points.Select(point =>
                TryGetDenseCloudHeight(point.X, point.Y, 0.08, out double h) ? (double?)h : null).ToArray();
            if (denseHeights.All(h => h.HasValue))
                ent.PointZ.AddRange(denseHeights.Select(h => h!.Value));

            _project.CadEntities.Add(ent);
            _selectedEnt = ent;
            CameralClassifierEngineV2.MarkUsed(_selectedObjItem);
            _floatingLegend?.RefreshHotWorkset();

            TxtCameralStatus.Text = $"Создан объект [{_selectedObjItem.Code}] «{_selectedObjItem.Name}» → слой [{ent.LayerName}] ({(isProject ? "проектное решение СП" : "существующая съёмка ГОСТ")})";

            bool isClosedObj = _selectedObjItem.GeomKind == ObjGeometryKind.Polygon || _selectedObjItem.GeomKind == ObjGeometryKind.Rect90;
            _activeTopologyIssues = CameralRealtimeTopologyGuard.InspectDraftAndEntity(
                ent.Points, isClosedObj, CameralClassifierEngineV2.Settings.SharpTurnAngleDeg);

            if (_activeTopologyIssues.Count > 0)
                TxtCameralStatus.Text = $"⚠ Внимание! {_activeTopologyIssues[0].Message} — объект [{_selectedObjItem.Code}] подсвечен красным.";
        }

        private void CommitDrawnEntity(List<(double X, double Y)> pts)
        {
            PushCameralUndoState($"Создание [{_activePreset.Code}] {_activePreset.Title}");
            var ent = new CadPolylineEntity
            {
                LayerName = _activePreset.LayerName,
                NetworkType = _activePreset.NetworkType,
                Material = _activePreset.Code,
                WorkStatus = EngineeringWorkStatus.Existing,
                IsEngineeringNetwork = _activePreset.IsEngineeringNetwork,
                IsUserEdited = true
            };
            ent.Points.AddRange(pts);
            if (_activePreset.IsClosedPolygon && ent.Points.Count >= 3 && ent.Points.First() != ent.Points.Last())
                ent.Points.Add(ent.Points.First());
            var denseHeights = ent.Points.Select(point =>
                TryGetDenseCloudHeight(point.X, point.Y, 0.08, out double h) ? (double?)h : null).ToArray();
            if (denseHeights.All(h => h.HasValue))
                ent.PointZ.AddRange(denseHeights.Select(h => h!.Value));
            _project.CadEntities.Add(ent);
            _selectedEnt = ent;
            CameralClassifierEngine.RegisterHotItem(_activeObjItem);
            RefreshHotPalette();

            CameralCanvas.InvalidateVisual();
            TxtCameralStatus.Text = $"Добавлен объект [{_activePreset.Code}] в слой «{_activePreset.LayerName}».";
        }
        private (double X, double Y)? FindSnapPoint(double wx, double wy, double maxDist)
        {
            double best = maxDist;
            (double X, double Y)? res = null;

            foreach (var gcp in PhotogrammetryEngine.DxfControlPoints)
            {
                if (Math.Abs(gcp.E - wx) > best || Math.Abs(gcp.N - wy) > best) continue;
                double gdx = gcp.E - wx, gdy = gcp.N - wy;
                double d = Math.Sqrt(gdx * gdx + gdy * gdy);
                if (d < best) { best = d; res = (gcp.E, gcp.N); }
            }

            foreach (var pt in CameralVisionEngine.SurveyPoints)
            {
                if (Math.Abs(pt.X - wx) > best || Math.Abs(pt.Y - wy) > best) continue;
                double pdx = pt.X - wx, pdy = pt.Y - wy;
                double d = Math.Sqrt(pdx * pdx + pdy * pdy);
                if (d < best) { best = d; res = (pt.X, pt.Y); }
            }
            var cloudSnap = FindDenseCloudSnap(wx, wy, best);
            if (cloudSnap.HasValue)
            {
                best = cloudSnap.Value.Distance;
                res = (cloudSnap.Value.E, cloudSnap.Value.N);
            }

            foreach (var ent in _project.CadEntities)
            {
                int cnt = ent.Points.Count;
                if (!ent.IsVisible || cnt == 0) continue;

                // Быстрое отсечение длинных объектов по габаритам крайних точек
                var first = ent.Points[0];
                var last = ent.Points[cnt - 1];
                double approxSpan = Math.Abs(last.X - first.X) + Math.Abs(last.Y - first.Y) + 25.0;
                if (Math.Abs(first.X - wx) > approxSpan + best && Math.Abs(last.X - wx) > approxSpan + best)
                    continue;

                for (int i = 0; i < cnt; i++)
                {
                    var p = ent.Points[i];
                    if (Math.Abs(p.X - wx) > best || Math.Abs(p.Y - wy) > best) continue;
                    double dx = p.X - wx, dy = p.Y - wy;
                    double d = Math.Sqrt(dx * dx + dy * dy);
                    if (d < best) { best = d; res = p; }
                }
            }

            return res;
        }
        private void CameralCanvas_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            _sceneCacheDirty = true;
            float factor = e.Delta > 0 ? 1.15f : 0.87f;
            var pos = GetSkiaMousePos(e);
            _panX = (float)pos.X - ((float)pos.X - _panX) * factor;
            _panY = (float)pos.Y - ((float)pos.Y - _panY) * factor;
            _zoom *= factor;
            CameralCanvas.InvalidateVisual();
        }
    }
}
