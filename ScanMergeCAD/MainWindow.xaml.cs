using Microsoft.Win32;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.DirectoryServices.ActiveDirectory;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace FrankenPlan
{
    public partial class MainWindow : System.Windows.Window
    {
        private readonly StitchEngine _engine = new();
        private readonly AiLayoutAssistant _aiAssistant = new();
        private readonly CadLayoutEngine _cadEngine = new();

        private readonly List<PlacedLayer> _layers = new();
        private readonly Stack<StitchHistorySnapshot> _undoStack = new();
        private Mat? _lastStitchedMat;

        private System.Windows.Point? _lastDragPoint;
        private bool _isDraggingLayer;
        private bool _isRightPanning;

        private FileSystemWatcher? _scanWatcher;
        private string _watchFolderPath = "";

        private CadLayoutPlan? _currentCadPlan;
        private Dictionary<int, TaxationRecord> _taxationRecords = new();

        private string _currentCadPath = "";

        private SatelliteMaskTool _activeMaskTool = SatelliteMaskTool.None;
        private readonly List<System.Windows.Point> _draftScreenPoints = new();

        public MainWindow()
        {
            InitializeComponent();
            this.Title += LicenseManager.GetStatusBanner();
            if (LicenseManager.ShowActivationDialog())
            {
                this.Title = "ScanMerge CAD v1.0" + LicenseManager.GetStatusBanner();
            }

            if (!LicenseManager.ValidateKey(LicenseManager.GetHardwareId(), AppSettingsManager.Current.LicenseKey))
                this.Title += DemoTrialGuard.GetRemainingTimeLabel();



            CmbTargetFormat.ItemsSource = SheetFormatInfo.GetStandardFormats();
            CmbTargetFormat.SelectedIndex = 0;

            var cadFormats = new List<SheetFormatInfo>
            {
                new SheetFormatInfo { Name = "Гибрид: Умный подбор (А0 — А4) по плотности", WidthMm = 297, HeightMm = 210 }
            };
            cadFormats.AddRange(SheetFormatInfo.GetStandardFormats().Skip(1));
            CmbCadFormat.ItemsSource = cadFormats;
            CmbCadFormat.SelectedIndex = 0;

            CmbMskZone.ItemsSource = MskZonePreset.GetPresets();
            CmbMskZone.SelectedIndex = 0;
            string icoPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "scanmerge.ico");
            if (!File.Exists(icoPath))
                icoPath = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"..\..\..\scanmerge.ico"));
            if (File.Exists(icoPath))
                this.Icon = BitmapFrame.Create(new Uri(icoPath, UriKind.Absolute));

            string savedLang = AppSettingsManager.Current.LanguageCode;
            foreach (ComboBoxItem item in CmbUiLanguage.Items)
            {
                if (item.Tag?.ToString() == savedLang)
                {
                    CmbUiLanguage.SelectedItem = item;
                    break;
                }
            }
            if (CmbUiLanguage.SelectedIndex < 0) CmbUiLanguage.SelectedIndex = 0;
            LocalizationManager.ApplyToMainWindow(this, savedLang);

        }

        private void SldOverlapPercent_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (TxtOverlapValue != null)
                TxtOverlapValue.Text = $"{(int)SldOverlapPercent.Value}%";
        }

        private void SaveUndoState(string actionDescription)
        {
            var snap = new StitchHistorySnapshot { Description = actionDescription };
            foreach (var l in _layers)
            {
                snap.Layers.Add(new PlacedLayer
                {
                    Fragment = l.Fragment,
                    OffsetX = l.OffsetX,
                    OffsetY = l.OffsetY,
                    AngleDeg = l.AngleDeg,
                    IsPlaced = l.IsPlaced
                });
            }
            _undoStack.Push(snap);
            BtnUndo.IsEnabled = true;
            BtnUndo.Content = $"↩ Отменить: {actionDescription}";
        }

        private void BtnUndo_Click(object sender, RoutedEventArgs e)
        {
            if (_undoStack.Count == 0) return;

            var snap = _undoStack.Pop();
            _layers.Clear();
            _layers.AddRange(snap.Layers);

            RefreshFragmentList();
            RebuildBigCanvas($"Отменено: {snap.Description}");

            if (_undoStack.Count == 0)
            {
                BtnUndo.IsEnabled = false;
                BtnUndo.Content = "↩ Отменить последнее действие";
            }
            else
            {
                BtnUndo.Content = $"↩ Отменить: {_undoStack.Peek().Description}";
            }
        }
        private void RefreshFragmentList()
        {
            int prevIdx = LstFragments.SelectedIndex;
            LstFragments.Items.Clear();
            foreach (var l in _layers)
            {
                string mark = l.IsPlaced ? "✓ [На плане]" : "• [Лист]";
                LstFragments.Items.Add($"#{l.Fragment.Index} {mark} {l.Fragment.SourceName} ({l.AngleDeg:0.#}°)");
            }
            if (prevIdx >= 0 && prevIdx < LstFragments.Items.Count)
                LstFragments.SelectedIndex = prevIdx;
        }

        private void RebuildBigCanvas(string statusMessage)
        {
            var fmt = CmbTargetFormat.SelectedItem as SheetFormatInfo;
            int dpi = GetSelectedDpi();

            _lastStitchedMat?.Dispose();
            _lastStitchedMat = _engine.RenderLayersCanvas(_layers, fmt, dpi);

            if (_lastStitchedMat != null && !_lastStitchedMat.Empty())
            {
                ImgPreview.Source = MatToBitmapSource(_lastStitchedMat);
                TxtPlaceholder.Visibility = Visibility.Collapsed;
                BtnSave.IsEnabled = true;
            }
            else
            {
                ImgPreview.Source = null;
                TxtPlaceholder.Visibility = Visibility.Visible;
                BtnSave.IsEnabled = false;
            }

            int placedCount = _layers.Count(l => l.IsPlaced);
            TxtStatus.Text = $"{statusMessage} | На плане слоёв: {placedCount} из {_layers.Count}";
            RefreshFragmentList();
        }

        private async void BtnLoadFiles_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                InitialDirectory = AppSettingsManager.GetValidOpenDir(),
                Multiselect = true,
                Title = "Выберите PDF-документы или изображения фрагментов",
                Filter = "Все поддерживаемые|*.pdf;*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff|PDF файлы|*.pdf|Изображения|*.png;*.jpg;*.jpeg;*.bmp;*.tif"
            };

            if (dlg.ShowDialog() == true)
            {
                if (dlg.FileNames.Length > 0)
                    AppSettingsManager.RememberOpenPath(dlg.FileNames[0]);
                await AddFilesAsync(dlg.FileNames);
            }
        }

        private async void PreviewArea_Drop(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                var files = (string[])e.Data.GetData(DataFormats.FileDrop);
                await AddFilesAsync(files);
            }
        }

        private async Task AddFilesAsync(IEnumerable<string> paths)
        {
            int dpi = GetSelectedDpi();
            TxtStatus.Text = "Загрузка и растеризация файлов...";
            BtnLoadFiles.IsEnabled = false;

            try
            {
                var loaded = await Task.Run(() => _engine.LoadFragmentsFromFiles(paths, dpi));
                foreach (var frag in loaded)
                {
                    frag.Index = _layers.Count + 1;
                    _layers.Add(new PlacedLayer { Fragment = frag, IsPlaced = false });
                }

                RefreshFragmentList();
                if (_layers.Count > 0 && _lastStitchedMat == null)
                {
                    LstFragments.SelectedIndex = 0;
                    TxtPlaceholder.Visibility = Visibility.Collapsed;
                }
                TxtStatus.Text = $"Загружено листов: {_layers.Count}. Нажмите «СШИТЬ ПЛАН» или «Разбить на листы».";
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Ошибка загрузки:\n{ex.Message}", "ScanMerge CAD", MessageBoxButton.OK, MessageBoxImage.Error);
                TxtStatus.Text = "Ошибка при загрузке файлов.";
            }
            finally
            {
                BtnLoadFiles.IsEnabled = true;
            }
        }
        private void BtnSplitPlan_Click(object sender, RoutedEventArgs e)
        {
            Mat? sourceToSplit = null;
            string baseName = "План";

            if (_lastStitchedMat != null && !_lastStitchedMat.Empty())
            {
                sourceToSplit = _lastStitchedMat.Clone();
            }
            else if (LstFragments.SelectedIndex >= 0 && LstFragments.SelectedIndex < _layers.Count)
            {
                var sel = _layers[LstFragments.SelectedIndex].Fragment;
                sourceToSplit = sel.Image.Clone();
                baseName = Path.GetFileNameWithoutExtension(sel.SourceName);
            }
            else if (_layers.Count > 0)
            {
                var first = _layers.First().Fragment;
                sourceToSplit = first.Image.Clone();
                baseName = Path.GetFileNameWithoutExtension(first.SourceName);
            }

            if (sourceToSplit == null || sourceToSplit.Empty())
            {
                MessageBox.Show("Загрузите большой план или PDF для разбиения на листы.", "ScanMerge CAD", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            SaveUndoState("Разбиение плана на листы");
            var fmt = CmbTargetFormat.SelectedItem as SheetFormatInfo;
            int dpi = GetSelectedDpi();
            double overlap = SldOverlapPercent.Value;

            var sheets = _engine.SplitLargeImageIntoSheets(sourceToSplit, baseName, fmt, dpi, overlap);
            sourceToSplit.Dispose();

            foreach (var sh in sheets)
            {
                sh.Index = _layers.Count + 1;
                _layers.Add(new PlacedLayer { Fragment = sh, IsPlaced = false });
            }

            RefreshFragmentList();
            if (_layers.Count > 0)
                LstFragments.SelectedIndex = _layers.Count - sheets.Count;

            TxtStatus.Text = $"План разбит на {sheets.Count} отдельных листов (нахлёст {overlap:0}%). Выберите любой лист в списке, чтобы вынести его в файл.";
        }

        private void BtnExportSingleSheet_Click(object sender, RoutedEventArgs e)
        {
            int idx = LstFragments.SelectedIndex;
            if (idx < 0 || idx >= _layers.Count)
            {
                MessageBox.Show("Выделите нужный лист в списке слева, чтобы вынести его в отдельный файл.", "ScanMerge CAD", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var layer = _layers[idx];
            string cleanName = string.Join("_", layer.Fragment.SourceName.Split(Path.GetInvalidFileNameChars()));
            var dlg = new SaveFileDialog
            {
                InitialDirectory = AppSettingsManager.GetValidSaveDir(),
                Title = "Вынести выбранный лист в отдельный файл",
                FileName = cleanName,
                Filter = "PDF документ|*.pdf|PNG изображение|*.png|JPEG изображение|*.jpg"
            };

            if (dlg.ShowDialog() == true)
            {
                AppSettingsManager.RememberSavePath(dlg.FileName);
                string ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
                if (ext == ".pdf")
                    PdfExporter.SaveMatAsPdf(layer.Fragment.Image, dlg.FileName, CmbTargetFormat.SelectedItem as SheetFormatInfo, GetSelectedDpi());
                else
                    Cv2.ImWrite(dlg.FileName, layer.Fragment.Image);

                TxtStatus.Text = $"Лист #{layer.Fragment.Index} вынесен в отдельный файл: {dlg.FileName}";
            }
        }

        private void BtnClear_Click(object sender, RoutedEventArgs e)
        {
            foreach (var l in _layers) l.Fragment.Dispose();
            _layers.Clear();
            _undoStack.Clear();
            BtnUndo.IsEnabled = false;
            BtnUndo.Content = "↩ Отменить последнее действие";

            LstFragments.Items.Clear();
            _lastStitchedMat?.Dispose();
            _lastStitchedMat = null;
            ImgPreview.Source = null;
            TxtPlaceholder.Visibility = Visibility.Visible;
            BtnSave.IsEnabled = false;
            TxtStatus.Text = "Список очищен.";
        }

        private void LstFragments_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            int idx = LstFragments.SelectedIndex;
            if (idx >= 0 && idx < _layers.Count)
            {
                var layer = _layers[idx];
                if (layer.IsPlaced && _lastStitchedMat != null && !_lastStitchedMat.Empty())
                {
                    ImgPreview.Source = MatToBitmapSource(_lastStitchedMat);
                    TxtStatus.Text = $"Выбран слой #{layer.Fragment.Index} — тащите левой кнопкой мыши или нажмите «Вынести лист».";
                }
                else
                {
                    ImgPreview.Source = MatToBitmapSource(layer.Fragment.Image);
                    TxtStatus.Text = $"Просмотр отдельного листа #{layer.Fragment.Index}: {layer.Fragment.SourceName}";
                }
                TxtPlaceholder.Visibility = Visibility.Collapsed;
            }
        }

        private void BtnRotateLeft_Click(object sender, RoutedEventArgs e) => RotateSelected(-90);
        private void BtnRotateRight_Click(object sender, RoutedEventArgs e) => RotateSelected(90);
        private void BtnFineRotateLeft_Click(object sender, RoutedEventArgs e) => RotateSelected(-1.0);
        private void BtnFineRotateRight_Click(object sender, RoutedEventArgs e) => RotateSelected(1.0);

        private void RotateSelected(double angleDeg)
        {
            int idx = LstFragments.SelectedIndex;
            if (idx < 0 || idx >= _layers.Count) return;

            SaveUndoState($"Поворот слоя #{_layers[idx].Fragment.Index} на {angleDeg}°");
            var layer = _layers[idx];

            if (Math.Abs(angleDeg) == 90)
            {
                int cw = angleDeg > 0 ? 90 : 270;
                Mat rotated = _engine.RotateImage90(layer.Fragment.Image, cw);
                layer.Fragment.Image.Dispose();
                layer.Fragment.Image = rotated;
            }
            else
            {
                layer.AngleDeg += angleDeg;
            }

            if (layer.IsPlaced)
                RebuildBigCanvas($"Слой #{layer.Fragment.Index} повёрнут");
            else
            {
                ImgPreview.Source = MatToBitmapSource(layer.Fragment.Image);
                RefreshFragmentList();
            }
        }
        private async void BtnStitch_Click(object sender, RoutedEventArgs e)
        {
            if (_layers.Count < 2)
            {
                MessageBox.Show("Загрузите минимум 2 фрагмента для сшивки.", "ScanMerge CAD", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            SaveUndoState("Автосшивка плана");
            int groupSize = int.Parse(((ComboBoxItem)CmbGroupSize.SelectedItem).Tag.ToString()!);
            int dpi = GetSelectedDpi();
            double overlap = SldOverlapPercent.Value;
            var targetFormat = CmbTargetFormat.SelectedItem as SheetFormatInfo;

            var batch = (groupSize > 0 && _layers.Count > groupSize)
                ? _layers.Take(groupSize).Select(l => l.Fragment).ToList()
                : _layers.Select(l => l.Fragment).ToList();

            BtnStitch.IsEnabled = false;
            TxtStatus.Text = $"Поиск общих линий в полосе нахлёста {overlap:0}%...";

            try
            {
                var result = await Task.Run(() => _engine.AutoStitchGroup(batch, targetFormat, dpi, overlap));

                for (int i = 0; i < batch.Count; i++)
                {
                    var layer = _layers.First(l => l.Fragment == batch[i]);
                    if (result.FailedFragmentIndices.Contains(batch[i].Index) || i >= result.LayerOffsetsX.Count)
                    {
                        layer.IsPlaced = false;
                    }
                    else
                    {
                        layer.IsPlaced = true;
                        layer.OffsetX = result.LayerOffsetsX[i];
                        layer.OffsetY = result.LayerOffsetsY[i];
                        layer.AngleDeg = i < result.LayerAnglesDeg.Count ? result.LayerAnglesDeg[i] : 0;
                    }
                }

                RebuildBigCanvas($"Автосшивка завершена (нахлёст {overlap:0}%)");

                if (result.FailedFragmentIndices.Count > 0)
                {
                    string failedList = string.Join(", ", result.FailedFragmentIndices.Select(idx => $"#{idx}"));
                    MessageBox.Show(
                        $"Часть фрагментов ({failedList}) не привязалась при нахлёсте {overlap:0}%.\n\n" +
                        "Попробуйте изменить ползунок «Нахлёст» (например, 15% или 50%) или состыкуйте вручную кнопкой «🎯 По точкам».",
                        "ScanMerge CAD — настройка наложения", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Ошибка при сшивке:\n{ex.Message}", "ScanMerge CAD", MessageBoxButton.OK, MessageBoxImage.Error);
                TxtStatus.Text = "Сбой при сшивке.";
            }
            finally
            {
                BtnStitch.IsEnabled = true;
            }
        }

        private void BtnManualStitch_Click(object sender, RoutedEventArgs e)
        {
            if (_layers.Count < 2)
            {
                MessageBox.Show("Загрузите минимум 2 фрагмента.", "ScanMerge CAD", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            int idx = LstFragments.SelectedIndex;
            if (idx < 0 || idx >= _layers.Count)
            {
                var unplaced = _layers.FirstOrDefault(l => !l.IsPlaced);
                idx = unplaced != null ? _layers.IndexOf(unplaced) : _layers.Count - 1;
                LstFragments.SelectedIndex = idx;
            }

            var targetLayer = _layers[idx];

            if (!_layers.Any(l => l.IsPlaced && l != targetLayer))
            {
                var firstOther = _layers.First(l => l != targetLayer);
                firstOther.IsPlaced = true;
                firstOther.OffsetX = 0;
                firstOther.OffsetY = 0;
                firstOther.AngleDeg = 0;
            }

            bool wasPlaced = targetLayer.IsPlaced;
            targetLayer.IsPlaced = false;
            using Mat baseCanvas = _engine.RenderLayersCanvas(_layers, null, GetSelectedDpi());
            targetLayer.IsPlaced = wasPlaced;

            if (baseCanvas.Empty())
            {
                MessageBox.Show("Сначала привяжите хотя бы один базовый лист.", "ScanMerge CAD", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var dlg = new ManualStitchWindow(baseCanvas, targetLayer.Fragment.Image) { Owner = this };
            if (dlg.ShowDialog() == true)
            {
                try
                {
                    SaveUndoState($"Привязка слоя #{targetLayer.Fragment.Index} по точкам");
                    _engine.AlignLayerByPoints(targetLayer, dlg.BasePoints, dlg.FragmentPoints);
                    RebuildBigCanvas($"Слой #{targetLayer.Fragment.Index} привязан по {dlg.BasePoints.Length} точкам");
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Не удалось привязать слой:\n{ex.Message}", "ScanMerge CAD", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }
        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            if (_lastStitchedMat == null || _lastStitchedMat.Empty()) return;

            var fmt = CmbTargetFormat.SelectedItem as SheetFormatInfo;
            string fmtTag = (fmt != null && fmt.WidthMm > 0) ? $"_{fmt.Name.Split(' ').First()}" : "";

            var dlg = new SaveFileDialog
            {
                InitialDirectory = AppSettingsManager.GetValidSaveDir(),
                Title = "Сохранить сшитый план",
                FileName = $"План_ScanMergeCAD{fmtTag}",
                Filter = "PDF документ|*.pdf|PNG изображение|*.png|JPEG изображение|*.jpg"
            };

            if (dlg.ShowDialog() == true)
            {
                AppSettingsManager.RememberSavePath(dlg.FileName);
                string ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
                if (ext == ".pdf")
                    PdfExporter.SaveMatAsPdf(_lastStitchedMat, dlg.FileName, fmt, GetSelectedDpi());
                else
                    Cv2.ImWrite(dlg.FileName, _lastStitchedMat);

                TxtStatus.Text = $"Результат сохранён: {dlg.FileName}";
            }
        }


        private void ImgScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            double zoom = e.Delta > 0 ? 1.15 : 0.87;
            double next = Math.Clamp(PreviewScale.ScaleX * zoom, 0.05, 4.0);
            PreviewScale.ScaleX = next;
            PreviewScale.ScaleY = next;
            e.Handled = true;
        }

        private int GetSelectedDpi()
        {
            if (CmbDpi.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out int dpi))
                return dpi;
            return 200;
        }

        private void BtnDeselect_Click(object sender, RoutedEventArgs e)
        {
            LstFragments.SelectedIndex = -1;
            if (_lastStitchedMat != null && !_lastStitchedMat.Empty())
            {
                ImgPreview.Source = MatToBitmapSource(_lastStitchedMat);
                TxtStatus.Text = "Режим лапки: левая кнопка мыши двигает весь план.";
            }
        }

        private void ImgScrollViewer_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (ImgPreview.Source == null) return;
            _lastDragPoint = e.GetPosition(ImgScrollViewer);

            if (e.ChangedButton == MouseButton.Left && LstFragments.SelectedIndex >= 0 && LstFragments.SelectedIndex < _layers.Count)
            {
                _isDraggingLayer = true;
                _isRightPanning = false;
                SaveUndoState("Перемещение фрагмента");
            }
            else
            {
                _isRightPanning = true;
                _isDraggingLayer = false;
            }

            ImgScrollViewer.CaptureMouse();
        }
        private void ImgScrollViewer_RightDown(object sender, MouseButtonEventArgs e)
        {
            if (ImgPreview.Source == null) return;
            _lastDragPoint = e.GetPosition(ImgScrollViewer);
            _isRightPanning = true;
            _isDraggingLayer = false;
            ImgScrollViewer.CaptureMouse();
        }

        private void ImgScrollViewer_MouseMove(object sender, MouseEventArgs e)
        {
            if (!ImgScrollViewer.IsMouseCaptured || _lastDragPoint == null) return;

            var pos = e.GetPosition(ImgScrollViewer);
            double dx = pos.X - _lastDragPoint.Value.X;
            double dy = pos.Y - _lastDragPoint.Value.Y;
            _lastDragPoint = pos;

            if (_isDraggingLayer && LstFragments.SelectedIndex >= 0 && LstFragments.SelectedIndex < _layers.Count)
            {
                var layer = _layers[LstFragments.SelectedIndex];
                layer.OffsetX += dx / PreviewScale.ScaleX;
                layer.OffsetY += dy / PreviewScale.ScaleY;
                RebuildBigCanvas("Перемещение фрагмента");
            }
            else if (_isRightPanning)
            {
                ImgScrollViewer.ScrollToHorizontalOffset(ImgScrollViewer.HorizontalOffset - dx);
                ImgScrollViewer.ScrollToVerticalOffset(ImgScrollViewer.VerticalOffset - dy);
            }
        }

        private void ImgScrollViewer_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (ImgScrollViewer.IsMouseCaptured)
                ImgScrollViewer.ReleaseMouseCapture();

            _isDraggingLayer = false;
            _isRightPanning = false;
            _lastDragPoint = null;
        }

        private async void BtnScanSheet_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var helperType = typeof(MainWindow).Assembly.GetType("FrankenPlan.WiaScannerHelper");
                var method = helperType?.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static).FirstOrDefault();
                if (method != null)
                {
                    var res = method.Invoke(null, method.GetParameters().Length == 0 ? null : new object[] { Path.GetTempPath() });
                    if (res is Task<string?> taskStr)
                    {
                        string? path = await taskStr;
                        if (!string.IsNullOrEmpty(path) && File.Exists(path))
                            await IngestNewScannedFileAsync(path);
                    }
                    else if (res is string path && !string.IsNullOrEmpty(path) && File.Exists(path))
                    {
                        await IngestNewScannedFileAsync(path);
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Ошибка сканирования:\n{ex.InnerException?.Message ?? ex.Message}", "ScanMerge CAD", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void ChkWatchScanner_Changed(object sender, RoutedEventArgs e)
        {
            if (ChkWatchScanner.IsChecked == true)
            {
                var dlg = new OpenFileDialog
                {
                    Title = "Выберите любой файл внутри папки, куда сохраняет сканер",
                    CheckFileExists = false,
                    FileName = "Выбор папки сканера"
                };

                if (dlg.ShowDialog() == true)
                {
                    _watchFolderPath = Path.GetDirectoryName(dlg.FileName) ?? "";
                    StartScannerWatcher(_watchFolderPath);
                    TxtStatus.Text = $"Слежение за сканером включено: {_watchFolderPath}";
                }
                else
                {
                    ChkWatchScanner.IsChecked = false;
                }
            }
            else
            {
                _scanWatcher?.Dispose();
                _scanWatcher = null;
                TxtStatus.Text = "Слежение за папкой сканера остановлено.";
            }
        }

        private void StartScannerWatcher(string folder)
        {
            _scanWatcher?.Dispose();
            _scanWatcher = new FileSystemWatcher(folder)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
                EnableRaisingEvents = true
            };

            _scanWatcher.Created += async (s, ev) =>
            {
                string ext = Path.GetExtension(ev.FullPath).ToLowerInvariant();
                if (ext is not (".jpg" or ".jpeg" or ".png" or ".tif" or ".tiff" or ".pdf")) return;

                await Task.Delay(1000);
                await Dispatcher.InvokeAsync(async () => await IngestNewScannedFileAsync(ev.FullPath));
            };
        }

        private async Task IngestNewScannedFileAsync(string filePath)
        {
            try
            {
                int dpi = GetSelectedDpi();
                double overlap = SldOverlapPercent.Value;
                var loaded = await Task.Run(() => _engine.LoadFragmentsFromFiles(new[] { filePath }, dpi));

                foreach (var frag in loaded)
                {
                    frag.Index = _layers.Count + 1;
                    var newLayer = new PlacedLayer { Fragment = frag, IsPlaced = false };

                    if (_layers.Count == 0 || _lastStitchedMat == null || _lastStitchedMat.Empty())
                    {
                        newLayer.IsPlaced = true;
                        _layers.Add(newLayer);
                        RefreshFragmentList();
                        RebuildBigCanvas("Лист #1 принят со сканера как основа. Прокатите следующий лист...");
                    }
                    else
                    {
                        SaveUndoState($"Приём листа #{frag.Index} со сканера");
                        var (attached, matches) = await Task.Run(() =>
                            _engine.TryAttachNewFragmentToCanvas(_lastStitchedMat, newLayer, overlap));

                        _layers.Add(newLayer);
                        RefreshFragmentList();

                        if (attached)
                            RebuildBigCanvas($"Лист #{frag.Index} пришит автоматически ({matches} общих точек)");
                        else
                        {
                            TxtStatus.Text = $"НЕТ ТОЧЕК ДЛЯ СШИВКИ: у листа #{frag.Index} найдено всего {matches} совпадений!";
                            MessageBox.Show(
                                $"Не удалось автоматически сшить лист #{frag.Index}.\n" +
                                $"Найдено общих точек: {matches} (нужно минимум 6).\n\n" +
                                "Измените ползунок «Нахлёст» или состыкуйте вручную кнопкой «🎯 По точкам».",
                                "ScanMerge CAD — нет точек для сшивки", MessageBoxButton.OK, MessageBoxImage.Warning);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                TxtStatus.Text = $"Ошибка при обработке скана: {ex.Message}";
            }
        }
        private async void BtnAiAutoArrange_Click(object sender, RoutedEventArgs e)
        {
            if (_layers.Count < 2)
            {
                MessageBox.Show("Загрузите минимум 2 фрагмента для анализа нейросетью.", "ScanMerge CAD — ИИ", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            SaveUndoState("ИИ-ориентация и сшивка");
            bool useOllama = ((ComboBoxItem)CmbAiEngine.SelectedItem).Tag?.ToString() == "OLLAMA";
            string keyOrModel = TxtAiKeyOrModel.Text;

            BtnAiAutoArrange.IsEnabled = false;
            TxtStatus.Text = useOllama
                ? "ИИ (Ollama) анализирует ориентацию и стыки фрагментов..."
                : "ИИ (GigaChat) анализирует чертёж...";

            try
            {
                var hints = await _aiAssistant.AnalyzeLayoutAsync(_layers, useOllama, keyOrModel);

                int rotatedCount = 0;
                foreach (var hint in hints)
                {
                    var layer = _layers.FirstOrDefault(l => l.Fragment.Index == hint.Index);
                    if (layer != null && (hint.RotateClockwiseDeg == 90 || hint.RotateClockwiseDeg == 180 || hint.RotateClockwiseDeg == 270))
                    {
                        Mat rotated = _engine.RotateImage90(layer.Fragment.Image, hint.RotateClockwiseDeg);
                        layer.Fragment.Image.Dispose();
                        layer.Fragment.Image = rotated;
                        rotatedCount++;
                    }
                }

                RefreshFragmentList();
                TxtStatus.Text = $"ИИ повернул листов: {rotatedCount}. Запускаю точную сшивку OpenCV...";
                BtnStitch_Click(sender, e);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Ошибка ИИ-помощника:\n{ex.Message}", "ScanMerge CAD — ИИ", MessageBoxButton.OK, MessageBoxImage.Warning);
                TxtStatus.Text = "Ошибка обращения к ИИ.";
            }
            finally
            {
                BtnAiAutoArrange.IsEnabled = true;
            }
        }

        private void BtnLoadCad_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                InitialDirectory = AppSettingsManager.GetValidOpenDir(),
                Title = "Выберите чертёж AutoCAD (DWG или DXF)",
                Filter = "Чертежи CAD|*.dwg;*.dxf|Все файлы|*.*"
            };

            if (dlg.ShowDialog() == true)
            {
                AppSettingsManager.RememberOpenPath(dlg.FileName);
                _currentCadPath = dlg.FileName;
                RecalculateCadGrid();
            }
        }

        private void CadParam_Changed(object sender, RoutedEventArgs e)
        {
            if (_sheetEditMode > 0) return;
            if (!string.IsNullOrEmpty(_currentCadPath))
                RecalculateCadGrid();
        }



        private void RecalculateCadGrid()
        {
            try
            {
                var allFormats = SheetFormatInfo.GetStandardFormats();
                var fmt = CmbCadFormat.SelectedItem as SheetFormatInfo ?? allFormats.First();
                bool isLand = ChkCadLandscape.IsChecked == true;
                bool coverFullPlan = ChkCadFullPlan?.IsChecked == true;
                int? forcedScale = null;
                if (CmbCadScale.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out int sc) && sc > 0)
                    forcedScale = sc;

                var prevSat = _currentCadPlan?.Satellite;
                var prevQuestions = _currentCadPlan?.ManualQuestions ?? new List<CadAuditIssue>();

                _currentCadPlan = _cadEngine.LoadAndAnalyze(_currentCadPath, fmt, isLand, forcedScale, 0.0, coverFullPlan);
                _currentCadPlan.Satellite = prevSat;
                _currentCadPlan.ManualQuestions = prevQuestions;
                _currentCadPlan.EnableAutoDeconflictLabels = ChkCadAutoLabels.IsChecked == true;
                _currentCadPlan.EnableTaxationGrouping = ChkCadTaxation.IsChecked == true;
                _currentCadPlan.TaxationRecords = _taxationRecords;

                RefreshCadPreviewImage();
                TxtCadPlaceholder.Visibility = Visibility.Collapsed;
                BtnExportCadPdf.IsEnabled = true;

                var breakdown = _currentCadPlan.Tiles
                    .GroupBy(t => t.TileFormat.Name.Split(' ').FirstOrDefault() ?? "")
                    .Select(g => $"{g.Key}: {g.Count()} шт.");

                TxtCadInfo.Text = $"Масштаб: 1:{_currentCadPlan.ActiveScale} (рек. 1:{_currentCadPlan.RecommendedScale})\n" +
                                  $"Состав альбома ({_currentCadPlan.Tiles.Count} л.): {string.Join(", ", breakdown)}\n" +
                                  $"Пустых участков отброшено: {_currentCadPlan.SkippedEmptyCount}";

                TxtStatus.Text = $"ScanMerge CAD: рассчитано {_currentCadPlan.Tiles.Count} заполненных листов (масштаб 1:{_currentCadPlan.ActiveScale}).";
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Ошибка чтения CAD-файла:\n{ex.Message}", "ScanMerge CAD", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async void BtnLoadSatellite_Click(object sender, RoutedEventArgs e)
        {
            if (_currentCadPlan == null)
            {
                MessageBox.Show("Сначала загрузите чертёж DWG или DXF.", "ScanMerge CAD", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            string tag = ((ComboBoxItem)CmbSatProvider.SelectedItem).Tag?.ToString() ?? "YANDEX";
            BtnLoadSatellite.IsEnabled = false;

            try
            {
                _currentCadPlan.Satellite?.Dispose();

                if (tag == "FILE")
                {
                    var dlg = new OpenFileDialog
                    {
                        Title = "Выберите файл космоснимка (PNG / JPG / TIF)",
                        Filter = "Изображения|*.png;*.jpg;*.jpeg;*.tif;*.tiff"
                    };
                    if (dlg.ShowDialog() == true)
                    {
                        _currentCadPlan.Satellite = SatelliteOverlayEngine.LoadWithAutoFit(
                            dlg.FileName,
                            _currentCadPlan.WorldMinX, _currentCadPlan.WorldMinY,
                            _currentCadPlan.WorldMaxX, _currentCadPlan.WorldMaxY);
                    }
                }
                else
                {
                    var zone = CmbMskZone.SelectedItem as MskZonePreset ?? MskZonePreset.GetPresets().First();
                    SatelliteProvider provider = tag switch
                    {
                        "YANDEX_HYBRID" => SatelliteProvider.YandexHybrid,
                        "GOOGLE_HYBRID" => SatelliteProvider.GoogleHybrid,
                        "YANDEX_SCHEME" => SatelliteProvider.YandexMapScheme,
                        "GOOGLE" => SatelliteProvider.GoogleSatellite,
                        "ESRI" => SatelliteProvider.EsriWorldImagery,
                        _ => SatelliteProvider.YandexSatellite
                    };

                    TxtStatus.Text = $"Скачивание космоснимка ({provider}) с пересчётом координат {zone.Name}...";
                    _currentCadPlan.Satellite = await SatelliteOverlayEngine.DownloadFromWebAsync(
                        provider,
                        zone,
                        _currentCadPlan.WorldMinX,
                        _currentCadPlan.WorldMinY,
                        _currentCadPlan.WorldMaxX,
                        _currentCadPlan.WorldMaxY,
                        _currentCadPlan.Tiles);
                }


            

                RefreshCadPreviewImage();
                TxtStatus.Text = "Космоснимок посажен в координаты плана! Выберите «Квадратом» или «Карандаш», чтобы обвести нужную зону.";
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Не удалось загрузить космоснимок:\n{ex.Message}", "ScanMerge CAD — Космос", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally
            {
                BtnLoadSatellite.IsEnabled = true;
            }
        }
        
        private List<List<(double wx, double wy)>> _pendingMaskPolygons = new();
        private bool _isPanMode = true;
        private bool _isPanningCad = false;
        private System.Windows.Point _panStartPoint;
        private double _panStartHOffset;
        private double _panStartVOffset;

        private void UpdateCadToolButtons()
        {
            BtnCadPan.Background = new System.Windows.Media.SolidColorBrush(

                 _isPanMode ? System.Windows.Media.Color.FromRgb(0, 122, 204) : System.Windows.Media.Color.FromRgb(60, 60, 60));
            BtnMaskRect.Background = new System.Windows.Media.SolidColorBrush(
                _activeMaskTool == SatelliteMaskTool.Rectangle ? System.Windows.Media.Color.FromRgb(0, 122, 204) : System.Windows.Media.Color.FromRgb(60, 60, 60));
            BtnMaskFreehand.Background = new System.Windows.Media.SolidColorBrush(
                _activeMaskTool == SatelliteMaskTool.Freehand ? System.Windows.Media.Color.FromRgb(0, 122, 204) : System.Windows.Media.Color.FromRgb(60, 60, 60));
        }

        private void BtnCadPan_Click(object sender, RoutedEventArgs e)
        {
            _isPanMode = true;
            _activeMaskTool = SatelliteMaskTool.None;
            CadPreviewViewport.Cursor = Cursors.Hand;
            UpdateCadToolButtons();
            TxtStatus.Text = "Режим «Лапка»: зажмите левую кнопку мыши для перетаскивания плана, колёсико — для приближения.";
        }

        private void BtnCadZoomReset_Click(object sender, RoutedEventArgs e)
        {
            CadPreviewScale.ScaleX = 1.0;
            CadPreviewScale.ScaleY = 1.0;
            CadPreviewTranslate.X = 0.0;
            CadPreviewTranslate.Y = 0.0;
            TxtStatus.Text = "Масштаб и положение чертежа сброшены на 100%.";
        }

        private void CadPreviewScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (_currentCadPlan == null) return;
            double factor = e.Delta > 0 ? 1.2 : (1.0 / 1.2);
            double newScale = Math.Clamp(CadPreviewScale.ScaleX * factor, 0.4, 10.0);
            CadPreviewScale.ScaleX = newScale;
            CadPreviewScale.ScaleY = newScale;
            e.Handled = true;
        }

        private void BtnMaskRect_Click(object sender, RoutedEventArgs e)
        {
            if (_currentCadPlan == null) return;
            _isPanMode = false;
            _activeMaskTool = SatelliteMaskTool.Rectangle;
            CadPreviewViewport.Cursor = Cursors.Cross;
            UpdateCadToolButtons();
            TxtStatus.Text = "Режим «Квадрат»: выделите участок для космоса (двигайте план зажатым колёсиком).";
        }

        private void BtnMaskFreehand_Click(object sender, RoutedEventArgs e)
        {
            if (_currentCadPlan == null) return;
            _isPanMode = false;
            _activeMaskTool = SatelliteMaskTool.Freehand;
            CadPreviewViewport.Cursor = Cursors.Pen;
            UpdateCadToolButtons();
            TxtStatus.Text = "Режим «Контур»: обведите нужный участок плана.";
        }

        private void BtnMaskClear_Click(object sender, RoutedEventArgs e)
        {
            int removedCount = _pendingMaskPolygons.Count;
            _pendingMaskPolygons.Clear();
            _draftScreenPoints.Clear();
            PolyCadMaskDraft.Points.Clear();
            PolyCadMaskDraft.Visibility = Visibility.Collapsed;

            if (_currentCadPlan?.Satellite != null)
            {
                removedCount = Math.Max(removedCount, _currentCadPlan.Satellite.WorldMaskPolygons.Count);
                _currentCadPlan.Satellite.WorldMaskPolygons.Clear();
                RefreshCadPreviewImage();
            }

            TxtStatus.Text = removedCount > 0
                ? $"Зоны космоснимка сброшены (очищено контуров: {removedCount})."
                : "Выделенные зоны космоснимка отсутствуют.";
        }

        private void BtnResetNotes_Click(object sender, RoutedEventArgs e)
        {
            TxtGostNotes.Text = LocalizationManager.T("DefaultNotes");
            TxtStatus.Text = LocalizationManager.T("StatusReady");
        }
        private int _sheetEditMode = 0; // 0 = нет, 1 = добавить лист, 2 = удалить лист, 3 = двигать лист
        private CadSheetTile? _draggedTile = null;
        private double _lastDragWorldX, _lastDragWorldY;

        private void UpdateSheetToolButtons()
        {
            var activeBg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0, 122, 204));
            var defaultMoveBg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(60, 60, 60));
            var defaultAddBg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(46, 125, 50));
            var defaultDelBg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(142, 36, 36));

            BtnMoveSheetTile.Background = (_sheetEditMode == 3) ? activeBg : defaultMoveBg;
            BtnAddSheetTile.Background = (_sheetEditMode == 1) ? activeBg : defaultAddBg;
            BtnDelSheetTile.Background = (_sheetEditMode == 2) ? activeBg : defaultDelBg;
        }

        private void BtnMoveSheetTile_Click(object sender, RoutedEventArgs e)
        {
            if (_currentCadPlan == null) return;
            _sheetEditMode = (_sheetEditMode == 3) ? 0 : 3;
            UpdateSheetToolButtons();
            TxtStatus.Text = _sheetEditMode == 3
                ? "Режим перемещения листов: зажмите левую кнопку мыши на листе и перетащите его."
                : "Режим перемещения листов выключен.";
        }

        private void BtnAddSheetTile_Click(object sender, RoutedEventArgs e)
        {
            if (_currentCadPlan == null) return;
            _sheetEditMode = (_sheetEditMode == 1) ? 0 : 1;
            UpdateSheetToolButtons();
            TxtStatus.Text = _sheetEditMode == 1
                ? "Режим добавления листа: кликните на план, куда приставить новый лист."
                : "Режим добавления листа выключен.";
        }

        private void BtnDelSheetTile_Click(object sender, RoutedEventArgs e)
        {
            if (_currentCadPlan == null) return;
            _sheetEditMode = (_sheetEditMode == 2) ? 0 : 2;
            UpdateSheetToolButtons();
            TxtStatus.Text = _sheetEditMode == 2
                ? "Режим удаления листа: кликните по ненужному листу, чтобы убрать его из альбома."
                : "Режим удаления листа выключен.";
        }


        private (double wx, double wy) ScreenToCadWorld(System.Windows.Point ptImg)
        {
            double vMinX = _currentCadPlan!.Tiles.Count > 0 ? Math.Min(_currentCadPlan.WorldMinX, _currentCadPlan.Tiles.Min(t => t.MinX)) : _currentCadPlan.WorldMinX;
            double vMinY = _currentCadPlan.Tiles.Count > 0 ? Math.Min(_currentCadPlan.WorldMinY, _currentCadPlan.Tiles.Min(t => t.MinY)) : _currentCadPlan.WorldMinY;
            double vMaxX = _currentCadPlan.Tiles.Count > 0 ? Math.Max(_currentCadPlan.WorldMaxX, _currentCadPlan.Tiles.Max(t => t.MaxX)) : _currentCadPlan.WorldMaxX;
            double vMaxY = _currentCadPlan.Tiles.Count > 0 ? Math.Max(_currentCadPlan.WorldMaxY, _currentCadPlan.Tiles.Max(t => t.MaxY)) : _currentCadPlan.WorldMaxY;

            double ctrlW = Math.Max(1.0, ImgCadPreview.ActualWidth);
            double ctrlH = Math.Max(1.0, ImgCadPreview.ActualHeight);

            if (ImgCadPreview.Source is BitmapSource bmp && bmp.PixelWidth > 0 && bmp.PixelHeight > 0)
            {
                double imgW = bmp.PixelWidth;
                double imgH = bmp.PixelHeight;
                double imgAspect = imgW / imgH;
                double ctrlAspect = ctrlW / ctrlH;

                double drawX = 0, drawY = 0, drawW = ctrlW, drawH = ctrlH;
                if (imgAspect > ctrlAspect)
                {
                    drawW = ctrlW;
                    drawH = ctrlW / imgAspect;
                    drawY = (ctrlH - drawH) * 0.5;
                }
                else
                {
                    drawH = ctrlH;
                    drawW = ctrlH * imgAspect;
                    drawX = (ctrlW - drawW) * 0.5;
                }

                // Переводим координаты клика в пиксели исходного битмапа (1600 x imgH)
                double px = ((ptImg.X - drawX) / Math.Max(1.0, drawW)) * imgW;
                double py = ((ptImg.Y - drawY) / Math.Max(1.0, drawH)) * imgH;

                // Точно обратная формула к RenderOverviewWithGridPng (pad = 45)
                double pad = 45.0;
                double spanX = Math.Max(1e-6, vMaxX - vMinX);
                double spanY = Math.Max(1e-6, vMaxY - vMinY);
                double scale = Math.Min((imgW - pad * 2.0) / spanX, (imgH - pad * 2.0) / spanY);

                double wx = vMinX + (px - pad) / scale;
                double wy = vMinY + (imgH - pad - py) / scale;
                return (wx, wy);
            }

            double nx = Math.Clamp(ptImg.X / ctrlW, 0.0, 1.0);
            double ny = Math.Clamp(ptImg.Y / ctrlH, 0.0, 1.0);
            return (vMinX + nx * (vMaxX - vMinX), vMaxY - ny * (vMaxY - vMinY));
        }

        private bool _isQuestionMode = false;

        private void BtnAddQuestionMode_Click(object sender, RoutedEventArgs e)
        {
            if (_currentCadPlan == null)
            {
                MessageBox.Show("Сначала откройте файл DWG или DXF.", "Ручные вопросы", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            _isQuestionMode = !_isQuestionMode;
            BtnAddQuestionMode.Background = new System.Windows.Media.SolidColorBrush(
                _isQuestionMode ? System.Windows.Media.Color.FromRgb(230, 81, 0) : System.Windows.Media.Color.FromRgb(21, 101, 192));
            CadPreviewViewport.Cursor = _isQuestionMode ? Cursors.Help : (_isPanMode ? Cursors.Hand : Cursors.Arrow);
            TxtStatus.Text = _isQuestionMode
                ? "Режим вопросов (?): кликните на нужное место чертежа, чтобы поставить отметку."
                : "Режим постановки вопросов выключен.";
        }

        private void BtnClearQuestions_Click(object sender, RoutedEventArgs e)
        {
            if (_currentCadPlan == null || _currentCadPlan.ManualQuestions.Count == 0) return;
            _currentCadPlan.ManualQuestions.Clear();
            RefreshCadPreviewImage();
            TxtStatus.Text = "Все ручные вопросы (?1, ?2...) очищены.";
        }

        private string PromptQuestionText(int index)
        {
            var win = new System.Windows.Window

            {
                Title = $"Вопрос ?{index} к чертежу",
                Width = 380,
                Height = 165,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(37, 37, 38)),
                Foreground = System.Windows.Media.Brushes.White,
                ResizeMode = ResizeMode.NoResize
            };

            var sp = new StackPanel { Margin = new Thickness(12) };
            sp.Children.Add(new TextBlock { Text = $"Введите текст замечания / вопроса для метки ?{index}:", Margin = new Thickness(0, 0, 0, 6) });
            var tb = new TextBox { Height = 28, Padding = new Thickness(4), Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(26, 26, 26)), Foreground = System.Windows.Media.Brushes.White };
            sp.Children.Add(tb);

            var btnPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
            var btnOk = new Button { Content = "Поставить ?" + index, Width = 110, Height = 28, IsDefault = true, Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(46, 125, 50)), Foreground = System.Windows.Media.Brushes.White, BorderThickness = new Thickness(0) };
            btnOk.Click += (_, _) => { win.DialogResult = true; win.Close(); };
            btnPanel.Children.Add(btnOk);
            sp.Children.Add(btnPanel);

            win.Content = sp;
            tb.Focus();
            return win.ShowDialog() == true ? tb.Text.Trim() : "";
        }

        private void CadPreview_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (_currentCadPlan == null) return;

            if (e.MiddleButton == MouseButtonState.Pressed)
            {
                _isPanningCad = true;
                _panStartPoint = e.GetPosition(CadPreviewViewport);
                _panStartHOffset = CadPreviewTranslate.X;
                _panStartVOffset = CadPreviewTranslate.Y;
                CadPreviewViewport.Cursor = Cursors.ScrollAll;
                CadPreviewViewport.CaptureMouse();
                e.Handled = true;
                return;
            }

            if (e.LeftButton == MouseButtonState.Pressed && _isQuestionMode && ImgCadPreview.ActualWidth > 0)
            {
                var (wx, wy) = ScreenToCadWorld(e.GetPosition(ImgCadPreview));
                int nextNum = _currentCadPlan.ManualQuestions.Count + 1;
                string qText = PromptQuestionText(nextNum);

                var tile = _cadEngine.FindTileAt(_currentCadPlan, wx, wy);
                _currentCadPlan.ManualQuestions.Add(new CadAuditIssue
                {
                    Index = nextNum,
                    X = wx,
                    Y = wy,
                    PageNumber = tile?.PageNumber ?? 0,
                    Category = "Вопрос",
                    Description = qText,
                    Severity = AuditIssueSeverity.Warning
                });

                RefreshCadPreviewImage();
                TxtStatus.Text = $"Добавлен вопрос ?{nextNum}" + (string.IsNullOrEmpty(qText) ? "" : $": {qText}");
                e.Handled = true;
                return;
            }

            if (e.LeftButton == MouseButtonState.Pressed && _sheetEditMode > 0 && ImgCadPreview.ActualWidth > 0)
            {
                var (wx, wy) = ScreenToCadWorld(e.GetPosition(ImgCadPreview));

                if (_sheetEditMode == 1) // Добавить лист
                {
                    var allFormats = SheetFormatInfo.GetStandardFormats();
                    var fmt = CmbCadFormat.SelectedItem as SheetFormatInfo ?? allFormats.First();
                    if (fmt.Name.StartsWith("Гибрид")) fmt = allFormats.First(f => f.Name.StartsWith("А3 "));
                    bool isLand = ChkCadLandscape.IsChecked == true;

                    _cadEngine.AddManualTileAt(_currentCadPlan, wx, wy, fmt, isLand);
                    _sheetEditMode = 0;
                    UpdateSheetToolButtons();
                    RefreshCadPreviewImage();
                    TxtStatus.Text = $"Добавлен лист (всего листов в альбоме: {_currentCadPlan.Tiles.Count}).";
                    e.Handled = true;
                    return;
                }
                else if (_sheetEditMode == 2) // Удалить лист
                {
                    if (_cadEngine.RemoveTileAt(_currentCadPlan, wx, wy))
                    {
                        RefreshCadPreviewImage();
                        TxtStatus.Text = $"Лист удалён (осталось листов: {_currentCadPlan.Tiles.Count}). Кликайте по следующему или нажмите «🗑 Лист» для выхода.";
                    }
                    e.Handled = true;
                    return;
                }
                else if (_sheetEditMode == 3) // Начать перетаскивание листа
                {
                    var hit = _cadEngine.FindTileAt(_currentCadPlan, wx, wy);
                    if (hit != null)
                    {
                        _draggedTile = hit;
                        _lastDragWorldX = wx;
                        _lastDragWorldY = wy;
                        CadPreviewViewport.Cursor = Cursors.SizeAll;
                        CadPreviewViewport.CaptureMouse();
                        e.Handled = true;
                        return;
                    }
                }
            }

            if (_isPanMode && e.LeftButton == MouseButtonState.Pressed)
            {
                _isPanningCad = true;
                _panStartPoint = e.GetPosition(CadPreviewViewport);
                _panStartHOffset = CadPreviewTranslate.X;
                _panStartVOffset = CadPreviewTranslate.Y;
                CadPreviewViewport.Cursor = Cursors.ScrollAll;
                CadPreviewViewport.CaptureMouse();
                e.Handled = true;
                return;
            }

            if (_activeMaskTool == SatelliteMaskTool.None || e.LeftButton != MouseButtonState.Pressed) return;
            _draftScreenPoints.Clear();
            _draftScreenPoints.Add(e.GetPosition(ImgCadPreview));

            PolyCadMaskDraft.Points.Clear();
            PolyCadMaskDraft.Points.Add(e.GetPosition(CadPreviewContainer));
            PolyCadMaskDraft.Fill = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(55, 0, 229, 255));
            PolyCadMaskDraft.Visibility = Visibility.Visible;
            CadPreviewViewport.CaptureMouse();
            e.Handled = true;
        }

        private DateTime _lastDragRenderUtc = DateTime.MinValue;

        private void CadPreview_MouseMove(object sender, MouseEventArgs e)
        {
            if (_draggedTile != null && _currentCadPlan != null && CadPreviewViewport.IsMouseCaptured)
            {
                var (wx, wy) = ScreenToCadWorld(e.GetPosition(ImgCadPreview));
                double dx = wx - _lastDragWorldX;
                double dy = wy - _lastDragWorldY;
                _lastDragWorldX = wx;
                _lastDragWorldY = wy;

                _cadEngine.MoveTileBy(_currentCadPlan, _draggedTile, dx, dy, snapToNeighbors: false);
                if ((DateTime.UtcNow - _lastDragRenderUtc).TotalMilliseconds >= 80)
                {
                    _lastDragRenderUtc = DateTime.UtcNow;
                    RefreshCadPreviewImage();
                }
                return;
            }

            if (_isPanningCad && CadPreviewViewport.IsMouseCaptured)
            {
                var cur = e.GetPosition(CadPreviewViewport);
                CadPreviewTranslate.X = _panStartHOffset + (cur.X - _panStartPoint.X);
                CadPreviewTranslate.Y = _panStartVOffset + (cur.Y - _panStartPoint.Y);
                return;
            }

            if (_activeMaskTool == SatelliteMaskTool.None || !CadPreviewViewport.IsMouseCaptured || _draftScreenPoints.Count == 0) return;
            var ptImg = e.GetPosition(ImgCadPreview);
            var ptCont = e.GetPosition(CadPreviewContainer);

            if (_activeMaskTool == SatelliteMaskTool.Freehand)
            {
                _draftScreenPoints.Add(ptImg);
                PolyCadMaskDraft.Points.Add(ptCont);
            }
            else if (_activeMaskTool == SatelliteMaskTool.Rectangle)
            {
                var p0Cont = PolyCadMaskDraft.Points.First();
                PolyCadMaskDraft.Points.Clear();
                PolyCadMaskDraft.Points.Add(p0Cont);
                PolyCadMaskDraft.Points.Add(new System.Windows.Point(ptCont.X, p0Cont.Y));
                PolyCadMaskDraft.Points.Add(ptCont);
                PolyCadMaskDraft.Points.Add(new System.Windows.Point(p0Cont.X, ptCont.Y));
                PolyCadMaskDraft.Points.Add(p0Cont);
            }
        }

        private void CadPreview_MouseUp(object sender, MouseEventArgs e)
        {
            if (CadPreviewViewport.IsMouseCaptured)
                CadPreviewViewport.ReleaseMouseCapture();

            if (_draggedTile != null && _currentCadPlan != null)
            {
                // При отпускании кнопки мыши аккуратно примагничиваем лист к соседнему, если подведён близко
                _cadEngine.MoveTileBy(_currentCadPlan, _draggedTile, 0, 0, snapToNeighbors: true);
                _draggedTile = null;
                CadPreviewViewport.Cursor = Cursors.Hand;
                RefreshCadPreviewImage();
                TxtStatus.Text = "Лист перемещён и привязан к сетке.";
                return;
            }

            if (_isPanningCad)
            {
                _isPanningCad = false;
                CadPreviewViewport.Cursor = _isPanMode ? Cursors.Hand : Cursors.Arrow;
                return;
            }

            PolyCadMaskDraft.Visibility = Visibility.Collapsed;
            if (_currentCadPlan == null || ImgCadPreview.ActualWidth <= 0 || ImgCadPreview.ActualHeight <= 0) return;

            var endImg = e.GetPosition(ImgCadPreview);
            var screenPoly = new List<System.Windows.Point>();

            if (_activeMaskTool == SatelliteMaskTool.Rectangle && _draftScreenPoints.Count > 0)
            {
                var p0 = _draftScreenPoints.First();
                screenPoly.Add(p0);
                screenPoly.Add(new System.Windows.Point(endImg.X, p0.Y));
                screenPoly.Add(endImg);
                screenPoly.Add(new System.Windows.Point(p0.X, endImg.Y));
            }
            else if (_activeMaskTool == SatelliteMaskTool.Freehand && _draftScreenPoints.Count >= 3)
            {
                screenPoly.AddRange(_draftScreenPoints);
            }

            _draftScreenPoints.Clear();

            if (screenPoly.Count >= 3)
            {
                var worldPoly = screenPoly.Select(sp => ScreenToCadWorld(sp)).ToList();
                _pendingMaskPolygons.Add(worldPoly);

                if (_currentCadPlan.Satellite == null)
                    BtnLoadSatellite_Click(this, new RoutedEventArgs());
                else
                {
                    _currentCadPlan.Satellite.WorldMaskPolygons.Add(worldPoly);
                    RefreshCadPreviewImage();
                    TxtStatus.Text = $"Добавлена зона космоснимка (всего контуров: {_currentCadPlan.Satellite.WorldMaskPolygons.Count}).";
                }
            }
        }


        private void RefreshCadPreviewImage()
        {
            if (_currentCadPlan == null) return;
            _currentCadPlan.EnableAutoDeconflictLabels = ChkCadAutoLabels.IsChecked == true;
            _currentCadPlan.EnableTaxationGrouping = ChkCadTaxation.IsChecked == true;
            _currentCadPlan.TaxationRecords = _taxationRecords;

            byte[] png = _cadEngine.RenderOverviewWithGridPng(_currentCadPlan);
            using var ms = new MemoryStream(png);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            ImgCadPreview.Source = bmp;
        }
        private string _directorSignPath = "";
        private string _approverSignPath = "";
        private string _authorSignPath = "";

        private string PickSignaturePng(string roleTitle)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = $"Выберите PNG-файл подписи ({roleTitle})",
                Filter = "Изображения PNG/JPG|*.png;*.jpg;*.jpeg"
            };
            return dlg.ShowDialog() == true ? dlg.FileName : "";
        }

        private void BtnSignDirector_Click(object sender, RoutedEventArgs e)
        {
            string p = PickSignaturePng("Руководитель");
            if (!string.IsNullOrEmpty(p)) { _directorSignPath = p; BtnSignDirector.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(46, 125, 50)); }
        }

        private void BtnSignApprover_Click(object sender, RoutedEventArgs e)
        {
            string p = PickSignaturePng("Утвердил");
            if (!string.IsNullOrEmpty(p)) { _approverSignPath = p; BtnSignApprover.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(46, 125, 50)); }
        }

        private void BtnSignAuthor_Click(object sender, RoutedEventArgs e)
        {
            string p = PickSignaturePng("Разработал");
            if (!string.IsNullOrEmpty(p)) { _authorSignPath = p; BtnSignAuthor.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(46, 125, 50)); }
        }



        private void BtnLoadTaxationTable_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                InitialDirectory = AppSettingsManager.GetValidOpenDir(),
                Title = "Выберите ведомость таксации (Excel .xlsx или .csv)",
                Filter = "Таблицы таксации (*.xlsx;*.csv;*.txt)|*.xlsx;*.csv;*.txt|Все файлы (*.*)|*.*"
            };
            if (dlg.ShowDialog() == true)
            {
                AppSettingsManager.RememberOpenPath(dlg.FileName);
                _taxationRecords = TaxationTableParser.LoadFromFile(dlg.FileName);
                ChkCadTaxation.IsChecked = true;
                if (_currentCadPlan != null)
                {
                    _currentCadPlan.EnableTaxationGrouping = true;
                    _currentCadPlan.TaxationRecords = _taxationRecords;
                }

                int redCount = _taxationRecords.Values.Count(v => v.Type == TaxationPlantType.RedBook);
                int bushCount = _taxationRecords.Values.Count(v => v.Type == TaxationPlantType.Bush);
                int treeCount = _taxationRecords.Values.Count(v => v.Type == TaxationPlantType.Tree);

                BtnLoadTaxationTable.Content = $"📊 Ведомость ({_taxationRecords.Count} шт.)";
                TxtStatus.Text = $"Ведомость загружена: деревьев {treeCount} (чёрн.), кустов {bushCount} (син.), краснокнижных {redCount} (красн.).";
                RefreshCadPreviewImage();
            }
        }

        private async void BtnExportCadPdf_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_currentCadPlan == null || _currentCadPlan.Tiles == null || _currentCadPlan.Tiles.Count == 0)
                {
                    MessageBox.Show("Сначала загрузите чертёж DWG или DXF.", "ScanMerge CAD", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                _currentCadPlan.EnableAutoDeconflictLabels = ChkCadAutoLabels.IsChecked == true;
                _currentCadPlan.EnableTaxationGrouping = ChkCadTaxation.IsChecked == true;
                _currentCadPlan.TaxationRecords = _taxationRecords;

                bool hasAuditIssues = (_currentCadPlan.AuditIssues != null && _currentCadPlan.AuditIssues.Count > 0)
                                   || (_currentCadPlan.ManualQuestions != null && _currentCadPlan.ManualQuestions.Count > 0);
                string defaultSuffix = hasAuditIssues ? "_ПРОВЕРКА" : "_ГОСТ";

                var dlg = new SaveFileDialog
                {
                    InitialDirectory = AppSettingsManager.GetValidSaveDir(),
                    Title = hasAuditIssues
                        ? "Сохранить чертёж с кружочками ПРОВЕРКИ (DWG/DXF) или альбом PDF"
                        : "Сохранить оформленный альбом ГОСТ",
                    FileName = $"{Path.GetFileNameWithoutExtension(_currentCadPath)}{defaultSuffix}",
                    Filter = hasAuditIssues
                        ? "Чертеж AutoCAD DWG (с кружками проверки)|*.dwg|Чертеж AutoCAD DXF (с кружками проверки)|*.dxf|PDF альбом по ГОСТ|*.pdf"
                        : "PDF альбом по ГОСТ|*.pdf|Чертеж AutoCAD DXF|*.dxf|Чертеж AutoCAD DWG|*.dwg"
                };

                if (dlg.ShowDialog() != true) return;

                AppSettingsManager.RememberSavePath(dlg.FileName);

                var stamp = new CadGostStampInfo
                {
                    ObjectName = TxtGostObject.Text.Trim(),
                    ProjectCode = TxtGostCode.Text.Trim(),
                    Organization = TxtGostOrg.Text.Trim(),
                    Stage = TxtGostStage.Text.Trim(),
                    Director = TxtGostDirector.Text.Trim(),
                    DirectorDate = TxtGostDirectorDate.Text.Trim(),
                    DirectorSignPath = _directorSignPath,
                    Approver = TxtGostApprover.Text.Trim(),
                    ApproverDate = TxtGostApproverDate.Text.Trim(),
                    ApproverSignPath = _approverSignPath,
                    Author = TxtGostAuthor.Text.Trim(),
                    AuthorDate = TxtGostAuthorDate.Text.Trim(),
                    AuthorSignPath = _authorSignPath,
                    Gip = TxtGostGip.Text.Trim(),
                    GipDate = TxtGostGipDate.Text.Trim(),
                    Checker = TxtGostChecker.Text.Trim(),
                    CheckerDate = TxtGostCheckerDate.Text.Trim(),
                    NotesText = TxtGostNotes.Text.Trim()
                };

                if (_currentCadPlan.HasDenseNodes)
                {
                    var askProbe = MessageBox.Show(
                        $"На Листе {_currentCadPlan.DensePageNumber} обнаружено большое скопление подписей.\n\n" +
                        $"Сначала открыть ПРОБНИК А4 этого места для проверки читаемости на принтере?",
                        "Проверка читаемости подписей (Пробник А4)",
                        MessageBoxButton.YesNoCancel,
                        MessageBoxImage.Question);

                    if (askProbe == MessageBoxResult.Cancel) return;

                    if (askProbe == MessageBoxResult.Yes)
                    {
                        string probePath = Path.Combine(Path.GetTempPath(), $"Пробник_А4_Лист_{_currentCadPlan.DensePageNumber}_{DateTime.Now:HHmmss}.pdf");

                        _cadEngine.ExportDenseProbeA4Pdf(_currentCadPlan, stamp, probePath);
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(probePath) { UseShellExecute = true });

                        var askGood = MessageBox.Show(
                            "Пробник А4 открыт. Вы можете распечатать его и проверить читаемость уменьшенных подписей.\n\n" +
                            "Подписи читаются ХОРОШО?\n" +
                            "• ДА — сохранить альбом в текущем масштабе\n" +
                            "• НЕТ — укрупнить масштаб на плотных листах и остановиться для проверки новой раскладки",
                            "Результат проверки пробника А4",
                            MessageBoxButton.YesNo,
                            MessageBoxImage.Question);

                        if (askGood == MessageBoxResult.No)
                        {
                            int newScale = _cadEngine.UpscaleDenseTiles(_currentCadPlan);
                            RefreshCadPreviewImage();
                            TxtStatus.Text = $"Масштаб укрупнён до 1:{newScale} ({_currentCadPlan.Tiles.Count} л.). Проверьте сетку и снова нажмите «Экспортировать альбом».";
                            MessageBox.Show(
                                string.Format(LocalizationManager.T("AskCheckNewGridBody"), newScale, _currentCadPlan.Tiles.Count),
                                LocalizationManager.T("AskCheckNewGridTitle"),
                                MessageBoxButton.OK,
                                MessageBoxImage.Information);
                            return;
                        }
                    }
                    _currentCadPlan.HasDenseNodes = false;
                }

                string ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
                if (ext != ".dxf" && ext != ".dwg" && _currentCadPlan.Tiles.Count > 12)
                {
                    var askKeyMap = MessageBox.Show(
                        string.Format(LocalizationManager.T("AskMiniKeyMapBody"), _currentCadPlan.Tiles.Count),
                        LocalizationManager.T("AskMiniKeyMapTitle"),
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question);
                    _currentCadPlan.ShowMiniKeyMapOnSheets = (askKeyMap == MessageBoxResult.Yes);
                }
                else
                {
                    _currentCadPlan.ShowMiniKeyMapOnSheets = true;
                }

                BtnExportCadPdf.IsEnabled = false;
                PrgWork.Visibility = Visibility.Visible;
                Mouse.OverrideCursor = Cursors.Wait;
                string origTitle = this.Title;
                TxtStatus.Text = $"Формирование альбома ({_currentCadPlan.Tiles.Count + 1} л.)...";

                try
                {
                    await Task.Run(() =>
                    {
                        if (ext == ".dxf" || ext == ".dwg")
                        {
                            _cadEngine.ExportAlbumToCadFile(_currentCadPlan, stamp, dlg.FileName);
                        }
                        else
                        {
                            _cadEngine.ExportAlbumToPdf(_currentCadPlan, stamp, dlg.FileName, (curPage, total) =>
                            {
                                Dispatcher.BeginInvoke(() =>
                                {
                                    string msg = $"Формирование PDF: лист {curPage} из {total}...";
                                    TxtStatus.Text = msg;
                                    this.Title = $"{origTitle} — [{msg}]";
                                });
                            });
                        }
                    });

                    TxtStatus.Text = $"Альбом ГОСТ ({_currentCadPlan.Tiles.Count + 1} л.) сохранён: {dlg.FileName}";
                    MessageBox.Show($"Готово! Альбом сохранён в файл:\n{dlg.FileName}", "ScanMerge CAD", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                finally
                {
                    this.Title = origTitle;
                    PrgWork.Visibility = Visibility.Collapsed;
                    Mouse.OverrideCursor = null;
                    BtnExportCadPdf.IsEnabled = true;
                }
            }
            catch (Exception ex)
            {
                PrgWork.Visibility = Visibility.Collapsed;
                Mouse.OverrideCursor = null;
                BtnExportCadPdf.IsEnabled = true;
                TxtStatus.Text = "Ошибка при экспорте альбома.";
                MessageBox.Show($"Ошибка при экспорте:\n{ex.Message}", "ScanMerge CAD", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }


        private void BtnAuditCadData_Click(object sender, RoutedEventArgs e)
        {
            if (_currentCadPlan == null)
            {
                MessageBox.Show("Сначала откройте файл DWG или DXF.", "Аудит данных", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var issues = CadDataAuditor.Analyze(_currentCadPlan);
            _currentCadPlan.AuditIssues = issues;
            RefreshCadPreviewImage();

            if (issues.Count == 0)
            {
                MessageBox.Show("Аномалий по отметкам высот, глубинам колодцев и геометрии сетей не обнаружено.",
                    "Аудит данных завершён", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"Найдено замечаний: {issues.Count} (отмечены красными кружками на схеме):\n");
            foreach (var iss in issues.Take(25))
            {
                string pageStr = iss.PageNumber > 0 ? $"Лист {iss.PageNumber}" : "Вне листов";
                sb.AppendLine($"#{iss.Index} [{pageStr}] {iss.Category}: {iss.Description}");
            }
            if (issues.Count > 25)
                sb.AppendLine($"\n...и ещё {issues.Count - 25} замечаний.");

            MessageBox.Show(sb.ToString(), "Результаты аудита высот и сетей", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        private static BitmapSource MatToBitmapSource(Mat mat)
        {
            byte[] pngBytes = mat.ToBytes(".png");
            using var ms = new MemoryStream(pngBytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
       

        private void CmbUiLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbUiLanguage.SelectedItem is ComboBoxItem item && item.Tag is string lang)
            {
                AppSettingsManager.Current.LanguageCode = lang;
                AppSettingsManager.Save();
                LocalizationManager.ApplyToMainWindow(this, lang);
            }
        }

        private void BtnLicenseInfo_Click(object sender, RoutedEventArgs e)
        {
            var win = new ActivationWindow(LicenseManager.GetHardwareId()) { Owner = this };
            win.ShowDialog();
        }
    }
}

    

