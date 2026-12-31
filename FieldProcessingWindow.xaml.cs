using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Threading;
using System.Windows;
using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;

namespace ExpertNormCAD
{
    public partial class FieldProcessingWindow : Window
    {
        private string? _selectedRoot;
        private bool _isAnalyzing;
        private volatile bool _hce600StopAfterCurrentBlock;
        private CancellationTokenSource? _copyCancellation;
        private PortableDeviceContentInventory? _lastMtpInventory;
        private CancellationTokenSource? _frameCancellation;
        private readonly UnifiedProjectModel? _project;
        private readonly Action? _projectUpdated;
        private Hce600ResumeArtifactRecovery.InspectionResult? _resumeInspection;
        private Hce600QueueState? _resumeQueue;
        private string? _resumeOutputRoot;
        private bool _resumeIsPooled;
        private Hce600ForceRebuildWindow? _forceRebuildWindow;
        private Hce600PooledReplanWindow? _pooledReplanWindow;
        private Hce600StageProgressPanel? _hce600Stages;

        public bool IsHce600ReconstructionRunning => _forceRebuildWindow?.IsReconstructionRunning == true;
        public bool IsHce600ReplanRunning => _pooledReplanWindow?.IsReplanning == true;

        public void RequestSafeStopAfterCurrentBlock() =>
            _forceRebuildWindow?.RequestStopAfterCurrentBlock();

        public FieldProcessingWindow(UnifiedProjectModel? project = null, Action? projectUpdated = null)
        {
            InitializeComponent();
            _hce600Stages = new Hce600StageProgressPanel();
            Hce600StageProgressHost.Children.Add(_hce600Stages);
            Closing += OnFieldProcessingWindowClosing;
            _project = project;
            _projectUpdated = projectUpdated;
            SelectHce600PowerProfile(AppSettingsManager.Current.Hce600PowerProfile);
            ChkHce600MaximumCrossImageTaskGraph.IsChecked = AppSettingsManager.Current.Hce600MaximumCrossImageTaskGraphEnabled;
            int savedResolution = Math.Clamp(AppSettingsManager.Current.Hce600DenseResolutionLevel, 0, 1);
            CmbHce600DenseResolution.SelectedIndex = savedResolution;
            ChkHce600SpatialSequenceMatching.IsChecked = AppSettingsManager.Current.Hce600UseSpatialSequenceMatching;
            ChkHce600SmartFrameFiltering.IsChecked = AppSettingsManager.Current.Hce600SmartFrameFilteringEnabled;
            ChkHce600AutoDiagnostics.IsChecked = AppSettingsManager.Current.Hce600AutoUploadDiagnostics;
            RefreshSpatialProducts();
        }


        private void OnFieldProcessingWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            if (_forceRebuildWindow?.IsReconstructionRunning == true)
            {
                e.Cancel = true;
                var answer = MessageBox.Show(this,
                    "В окне «Пересчёт проблемных блоков» выполняется обработка.\n\n" +
                    "ДА — остановить очередь после текущего блока. Окно HCE600 останется открытым до завершения.\n" +
                    "НЕТ — продолжить расчёт без изменений.",
                    "HCE600 — активный пересчёт", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (answer == MessageBoxResult.Yes)
                    RequestSafeStopAfterCurrentBlock();
                return;
            }

            if (_pooledReplanWindow?.IsReplanning == true)
            {
                e.Cancel = true;
                MessageBox.Show(this,
                    "Пересборка pooled-сетки ещё выполняется. Дождитесь завершения операции; окно HCE600 останется открытым.",
                    "HCE600 — пересборка сетки", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void SelectHce600PowerProfile(string? key)
        {
            if (CmbHce600PowerProfile == null) return;
            foreach (var item in CmbHce600PowerProfile.Items.OfType<System.Windows.Controls.ComboBoxItem>())
            {
                if (string.Equals(item.Tag?.ToString(), key, StringComparison.OrdinalIgnoreCase))
                {
                    CmbHce600PowerProfile.SelectedItem = item;
                    return;
                }
            }
            CmbHce600PowerProfile.SelectedIndex = 0;
        }

        private void CmbHce600PowerProfile_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (CmbHce600PowerProfile?.SelectedItem is not System.Windows.Controls.ComboBoxItem selected) return;
            string key = selected.Tag?.ToString() ?? Hce600PowerProfilePolicy.Auto;
            AppSettingsManager.Current.Hce600PowerProfile = key;
            AppSettingsManager.Save();
            var profile = Hce600PowerProfilePolicy.Resolve(key);
            if (TxtHce600PowerProfileStatus != null)
                TxtHce600PowerProfileStatus.Text = Hce600PowerProfilePolicy.Describe(profile) +
                    (profile.Key == Hce600PowerProfilePolicy.WorkstationMaximum
                        ? ". CUDA/OpenMVS GPU compute используется только при наличии соответствующего backend; текущий COLMAP/OpenMVS CPU-only путь остаётся CPU."
                        : ". Режим снижает нагрузку на ноутбуке.");
        }

        private static int GetHce600WorkerThreads()
            => Hce600PowerProfilePolicy.Resolve(AppSettingsManager.Current.Hce600PowerProfile).WorkerThreads;

        private void ChkHce600MaximumCrossImageTaskGraph_Changed(object sender, RoutedEventArgs e)
        {
            if (ChkHce600MaximumCrossImageTaskGraph == null) return;
            AppSettingsManager.Current.Hce600MaximumCrossImageTaskGraphEnabled =
                ChkHce600MaximumCrossImageTaskGraph.IsChecked == true;
            AppSettingsManager.Save();
        }

        private void ChkHce600SpatialSequenceMatching_Changed(object sender, RoutedEventArgs e)
        {
            if (ChkHce600SpatialSequenceMatching == null) return;
            AppSettingsManager.Current.Hce600UseSpatialSequenceMatching = ChkHce600SpatialSequenceMatching.IsChecked == true;
            AppSettingsManager.Save();
        }

        private void ChkHce600SmartFrameFiltering_Changed(object sender, RoutedEventArgs e)
        {
            if (ChkHce600SmartFrameFiltering == null) return;
            AppSettingsManager.Current.Hce600SmartFrameFilteringEnabled = ChkHce600SmartFrameFiltering.IsChecked == true;
            AppSettingsManager.Current.Hce600SmartFrameFilteringConfigured = true;
            AppSettingsManager.Save();
        }

        private void ChkHce600AutoDiagnostics_Changed(object sender, RoutedEventArgs e)
        {
            if (ChkHce600AutoDiagnostics == null) return;
            AppSettingsManager.Current.Hce600AutoUploadDiagnostics = ChkHce600AutoDiagnostics.IsChecked == true;
            AppSettingsManager.Save();
        }

        private void BtnConfigureHce600DiagnosticsToken_Click(object sender, RoutedEventArgs e)
        {
            var password = new System.Windows.Controls.PasswordBox
            {
                Width = 390, Padding = new Thickness(7), Margin = new Thickness(0, 8, 0, 12)
            };
            var ok = new System.Windows.Controls.Button
            {
                Content = "Сохранить защищённо", IsDefault = true,
                Padding = new Thickness(12, 6, 12, 6), HorizontalAlignment = HorizontalAlignment.Right
            };
            var panel = new System.Windows.Controls.StackPanel { Margin = new Thickness(16), Width = 430 };
            panel.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = "Fine-grained GitHub token (github_pat_…). Разрешите только репозиторий antonsokolovsmolensk-bit/ExpertNormCAD-Diagnostics и Contents: Read and write.",
                TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(password);
            panel.Children.Add(ok);
            var dialog = new Window
            {
                Title = "HCE600 — защищённый токен диагностики", Owner = this, Content = panel,
                SizeToContent = SizeToContent.WidthAndHeight, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize
            };
            ok.Click += (_, _) =>
            {
                try
                {
                    Hce600DiagnosticsTokenStore.Save(password.Password);
                    dialog.DialogResult = true;
                }
                catch (Exception ex)
                {
                    MessageBox.Show(dialog, ex.Message, "Не удалось сохранить token",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            };
            if (dialog.ShowDialog() == true)
                MessageBox.Show(this, "GitHub token сохранён в Windows DPAPI для текущего пользователя. Открытый текст не записывается в app_settings.json.",
                    "Автоотправка диагностики", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void CmbHce600DenseResolution_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (CmbHce600DenseResolution?.SelectedItem is not System.Windows.Controls.ComboBoxItem item ||
                !int.TryParse(item.Tag?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int level) ||
                level is < 0 or > 1) return;
            AppSettingsManager.Current.Hce600DenseResolutionLevel = level;
            AppSettingsManager.Save();
        }

        private void AppendGroundPointDiscovery(string sourceRoot)
        {
            try
            {
                var discovery = Hce600GroundPointDiscovery.Scan(sourceRoot);
                TxtInventory.AppendText(Environment.NewLine + "АВТОПОИСК ПОЛЕВЫХ ТОЧЕК ДЛЯ ПОСАДОЧНОЙ/НАЗЕМНОЙ ПОВЕРХНОСТИ" + Environment.NewLine);
                if (discovery.Files.Count == 0)
                    TxtInventory.AppendText("Подходящие текстовые файлы с явными столбцами ID/E/N/H не обнаружены. Это не ошибка фотограмметрии." + Environment.NewLine);
                foreach (var item in discovery.Files)
                {
                    TxtInventory.AppendText($"Кандидат: {item.Path}" + Environment.NewLine);
                    TxtInventory.AppendText($"Точек XYZ: {item.PointCount}; наземных меток: {item.GroundLabelCount}; контрольных меток: {item.CheckPointLabelCount}; назначение не определено: {item.UnknownLabelCount}." + Environment.NewLine);
                    TxtInventory.AppendText($"Столбцы: ID={item.IdColumn}, E={item.EastingColumn}, N={item.NorthingColumn}, H={item.HeightColumn}, класс={item.ClassificationColumn ?? "—"}." + Environment.NewLine);
                    TxtInventory.AppendText(item.Status + ": " + item.Note + Environment.NewLine);
                }
                foreach (string warning in discovery.Warnings)
                    TxtInventory.AppendText("Предупреждение чтения точек: " + warning + Environment.NewLine);
            }
            catch (Exception ex)
            {
                TxtInventory.AppendText("Автопоиск полевых точек пропущен; остальные результаты обработки сохраняются: " + ex.Message + Environment.NewLine);
            }
        }

        private string? GetObjectResultsRoot()
        {
            if (!string.IsNullOrWhiteSpace(_resumeOutputRoot))
                return Hce600ReadyPlyCatalog.ResolveObjectResultsRoot(_resumeOutputRoot);
            if (string.IsNullOrWhiteSpace(_selectedRoot) || !Directory.Exists(_selectedRoot)) return null;
            var source = new DirectoryInfo(Path.GetFullPath(_selectedRoot));
            if (source.Parent == null) return null;
            return Path.Combine(source.Parent.FullName, source.Name + "_ExpertNormCAD_Results");
        }

        private void RefreshReadyPlyProducts()
        {
            if (LstReadyPlyProducts == null) return;
            string? root = GetObjectResultsRoot();
            var products = string.IsNullOrWhiteSpace(root)
                ? Array.Empty<string>()
                : Hce600ReadyPlyCatalog.List(root).Select(path => Path.GetFileName(path) + " — " +
                    (new FileInfo(path).Length / (1024d * 1024d)).ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " MB").ToArray();
            LstReadyPlyProducts.ItemsSource = products;
        }

        private void RefreshSpatialProducts()
        {
            RefreshReadyPlyProducts();
            if (LstSpatialProducts == null) return;
            var products = _project?.SpatialScene?.GeometryProducts ?? new List<SpatialGeometryProduct>();
            LstSpatialProducts.ItemsSource = products;
            if (TxtSpatialProductStatus != null)
                TxtSpatialProductStatus.Text = products.Count == 0
                    ? "Готовые облака точек/поверхности пока не подключены."
                    : $"В проекте зарегистрировано продуктов: {products.Count}. Новые продукты по умолчанию выключены.";
        }

        private void SpatialProductInclude_Changed(object sender, RoutedEventArgs e)
        {
            // IsIncluded is bound two-way to the project product. Saving is delegated to the owner window.
            _projectUpdated?.Invoke();
        }

        private void TryAutoAttachHce600Dsm(string progressMessage)
        {
            const string dsmPrefix = "ПОВЕРХНОСТЬ ГОТОВА:";
            const string orthoPrefix = "ОРТОФОТО ГОТОВО:";
            const string dtmPrefix = "DTM ESTIMATE ГОТОВО:";
            bool isDsm = progressMessage.StartsWith(dsmPrefix, StringComparison.OrdinalIgnoreCase);
            bool isOrtho = progressMessage.StartsWith(orthoPrefix, StringComparison.OrdinalIgnoreCase);
            bool isDtmEstimate = progressMessage.StartsWith(dtmPrefix, StringComparison.OrdinalIgnoreCase);
            if (_project == null || string.IsNullOrWhiteSpace(_selectedRoot) ||
                !Directory.Exists(_selectedRoot) || (!isDsm && !isOrtho && !isDtmEstimate))
                return;

            string prefix = isDsm ? dsmPrefix : isOrtho ? orthoPrefix : dtmPrefix;
            string payload = progressMessage.Substring(prefix.Length).Trim();
            int separator = payload.IndexOf(';');
            string path = (separator >= 0 ? payload[..separator] : payload).Trim().Trim('"');
            if (!Path.IsPathRooted(path) || !File.Exists(path))
                return;
            if (isDsm && (!Path.GetFileName(path).Contains("DSM_ENH_local", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetExtension(path), ".asc", StringComparison.OrdinalIgnoreCase)))
                return;
            if (isOrtho && (!Path.GetFileName(path).Contains("ORTHOPHOTO_ENH_local", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetExtension(path), ".tif", StringComparison.OrdinalIgnoreCase)))
                return;
            if (isDtmEstimate && (!Path.GetFileName(path).Contains("DTM_GROUND_SURFACE_ESTIMATE", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetExtension(path), ".asc", StringComparison.OrdinalIgnoreCase)))
                return;

            try
            {
                _project.SpatialScene ??= new SpatialReconstructionScene();
                string root = Path.GetFullPath(_selectedRoot);
                string sourceId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                    root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant()))).Substring(0, 32);
                var source = _project.SpatialScene.Sources.FirstOrDefault(x => x.Id == sourceId);
                if (source == null)
                {
                    string setName = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    source = new SpatialSourceRecord
                    {
                        Id = sourceId,
                        SourceKind = "LandStarProject",
                        DisplayName = setName,
                        OriginalPath = root,
                        ImportAdapter = "HCE600Photogrammetry",
                        ImportStatus = "Discovered",
                        IsIncluded = false,
                        Notes = "HCE600 source registered read-only; source photos and sidecars are not modified."
                    };
                    _project.SpatialScene.Sources.Add(source);
                }

                string taskName = Path.GetFileName(Path.GetDirectoryName(path) ?? string.Empty);
                string displayName = isDsm ? "HCE600 DSM — " + taskName :
                    isOrtho ? "HCE600 Orthophoto — " + taskName : "HCE600 DTM estimate — " + taskName;
                string productNotes = isDsm
                    ? "Automatically attached as a disabled Preview. DSM is the observed upper surface; local coordinate system and vertical datum are not assigned until verified."
                    : isOrtho
                        ? "Automatically attached as a disabled Preview. Orthophoto is rasterized from the georeferenced textured mesh; local CRS and vertical datum are not assigned."
                        : "Automatically attached as a disabled Preview. Provisional PMF ground surface estimate; not a certified bare-earth DTM, and local CRS/vertical datum are not assigned.";
                var attached = SpatialGeometryProductAttachmentEngine.Attach(
                    _project, path, displayName, "RasterSurfaceOrOrthophoto",
                    new[] { source.Id }, string.Empty, string.Empty, notes: productNotes);
                if (attached.Added)
                {
                    RefreshSpatialProducts();
                    _projectUpdated?.Invoke();
                    if (TxtSpatialProductStatus != null)
                        TxtSpatialProductStatus.Text = $"{attached.Product.DisplayName} автоматически подключён как Preview (выключен). Проверьте систему координат и включите слой только после проверки.";
                }
            }
            catch (Exception ex)
            {
                SessionBlackBoxLogger.LogError("HCE600 / auto attach DSM",
                    "Не удалось автоматически зарегистрировать DSM в пространственной сцене проекта.", ex,
                    new Dictionary<string, string> { ["DSM"] = path });
            }
        }

        private void BtnAttachSpatialProduct_Click(object sender, RoutedEventArgs e)
        {
            if (_project == null)
            {
                MessageBox.Show("Окно открыто без активного проекта. Подключение продукта недоступно.",
                    "Пространственный продукт", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (string.IsNullOrWhiteSpace(_selectedRoot) || !Directory.Exists(_selectedRoot))
            {
                MessageBox.Show("Сначала выберите корневую папку копии LandStar, чтобы сохранить происхождение продукта.",
                    "Пространственный продукт", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dlg = new OpenFileDialog
            {
                Title = "Выберите уже построенный пространственный продукт",
                Filter = "Пространственные продукты|*.ply;*.las;*.laz;*.pcd;*.xyz;*.e57;*.obj;*.tif;*.tiff;*.asc|Облака точек|*.ply;*.las;*.laz;*.pcd;*.xyz;*.e57|Сетка / поверхность|*.obj;*.tif;*.tiff;*.asc|Все файлы|*.*",
                CheckFileExists = true,
                Multiselect = false
            };
            if (dlg.ShowDialog(this) != true) return;

            string setName = string.IsNullOrWhiteSpace(TxtSpatialProductName.Text)
                ? Path.GetFileName(_selectedRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                : TxtSpatialProductName.Text.Trim();
            string extension = Path.GetExtension(dlg.FileName).ToLowerInvariant();
            string productKind = extension switch
            {
                ".ply" when Path.GetFileNameWithoutExtension(dlg.FileName).Contains("mesh", StringComparison.OrdinalIgnoreCase) => "Mesh",
                ".ply" or ".las" or ".laz" or ".pcd" or ".xyz" or ".e57" => "PointCloud",
                ".obj" => "Mesh",
                ".tif" or ".tiff" or ".asc" => "RasterSurfaceOrOrthophoto",
                _ => "SpatialFile"
            };

            try
            {
                _project.SpatialScene ??= new SpatialReconstructionScene();
                string root = Path.GetFullPath(_selectedRoot);
                string sourceId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                    root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToUpperInvariant()))).Substring(0, 32);
                var source = _project.SpatialScene.Sources.FirstOrDefault(x => x.Id == sourceId);
                if (source == null)
                {
                    source = new SpatialSourceRecord
                    {
                        Id = sourceId,
                        SourceKind = "LandStarProject",
                        DisplayName = setName,
                        OriginalPath = root,
                        ImportAdapter = "FieldProcessingWindow",
                        ImportStatus = "Discovered",
                        IsIncluded = false,
                        Notes = "Root folder selected by user; source files remain read-only."
                    };
                    _project.SpatialScene.Sources.Add(source);
                }

                string productName = $"{setName} — {Path.GetFileNameWithoutExtension(dlg.FileName)}";
                var attached = SpatialGeometryProductAttachmentEngine.Attach(
                    _project, dlg.FileName, productName, productKind,
                    new[] { source.Id }, string.Empty,
                    string.Empty, notes: "Explicitly attached by user from Field Processing window; CRS/vertical datum remain unassigned until verified.");

                RefreshSpatialProducts();
                _projectUpdated?.Invoke();
                TxtSpatialProductStatus.Text = attached.Added
                    ? $"Подключён: {attached.Product.DisplayName}. SHA-256 проверен; статус Preview; продукт выключен."
                    : $"Этот файл уже подключён: {attached.Product.DisplayName}. Дубликат не создан.";
            }
            catch (Exception ex)
            {
                MessageBox.Show("Не удалось подключить пространственный продукт:\n" + ex.Message,
                    "Пространственный продукт", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }


        private async void BtnBuildHce600Orthophoto_Click(object sender, RoutedEventArgs e)
        {
            var options = new Hce600OrthophotoOptionsWindow { Owner = this };
            if (options.ShowDialog() != true) return;
            var sourceDialog = new OpenFileDialog
            {
                Title = options.SourceMode == Hce600OrthophotoOptionsWindow.TexturedMeshMode
                    ? "Выберите геопривязанную текстурированную PLY-модель"
                    : "Выберите геопривязанное цветное облако PLY",
                Filter = options.SourceMode == Hce600OrthophotoOptionsWindow.TexturedMeshMode
                    ? "Текстурированная PLY-модель (*.ply)|*.ply|Все файлы (*.*)|*.*"
                    : "Цветное облако PLY (*.ply)|*.ply|Все файлы (*.*)|*.*",
                CheckFileExists = true, Multiselect = false
            };
            if (sourceDialog.ShowDialog(this) != true) return;
            string sourcePath = Path.GetFullPath(sourceDialog.FileName);
            string exportRoot = !string.IsNullOrWhiteSpace(_selectedRoot) && Directory.Exists(_selectedRoot)
                ? Path.Combine(_selectedRoot, "HCE600_Orthophoto_Exports")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ExpertNormCAD", "HCE600_Orthophoto_Exports");
            Directory.CreateDirectory(exportRoot);
            var saveDialog = new SaveFileDialog
            {
                Title = "Сохранить растровый ортофотоплан", InitialDirectory = exportRoot,
                FileName = Path.GetFileNameWithoutExtension(sourcePath) + "_ORTHOPHOTO.tif",
                DefaultExt = ".tif", AddExtension = true, OverwritePrompt = true,
                Filter = "GeoTIFF / TIFF (*.tif)|*.tif|TIFF (*.tiff)|*.tiff"
            };
            if (saveDialog.ShowDialog(this) != true) return;
            string outputPath = Path.GetFullPath(saveDialog.FileName);
            string outputDirectory = Path.GetDirectoryName(outputPath)!;
            if (!string.IsNullOrWhiteSpace(_selectedRoot))
            {
                string root = Path.GetFullPath(_selectedRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                foreach (string protectedName in new[] { "HCE600_Stitch_Current", "HCE600_Stitch_Pooled" })
                {
                    string protectedRoot = Path.Combine(root, protectedName).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    if (outputDirectory.StartsWith(protectedRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        MessageBox.Show("Ортофотоплан нельзя сохранять внутрь рабочих каталогов HCE600_Stitch_Current или HCE600_Stitch_Pooled. Выберите отдельную папку экспорта.",
                            "Защита рабочих каталогов", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }
                }
            }
            if (string.Equals(sourcePath, outputPath, StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show("Выходной TIFF не может заменять исходный PLY.", "Ортофотоплан",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            string sourceMode = options.SourceMode;
            double pixelSize = options.PixelSize;
            BtnBuildHce600Orthophoto.IsEnabled = false;
            try
            {
                IProgress<string> progress = new Progress<string>(message => TxtHce600Progress.Text = message);
                TxtHce600Progress.Text = "Ортофотоплан: подготовка…";
                var result = await Task.Run(() =>
                {
                    Action<string> report = message => progress.Report(message);
                    return sourceMode == Hce600OrthophotoOptionsWindow.TexturedMeshMode
                        ? Hce600OrthophotoEngine.BuildFromTexturedMeshPly(sourcePath, outputPath, pixelSize, 12000, report)
                        : Hce600OrthophotoEngine.BuildFromColoredPointCloudPly(sourcePath, outputPath, pixelSize, 12000, report);
                });
                TxtHce600Progress.Text = result.Message;
                MessageBox.Show(result.Message + Environment.NewLine + Environment.NewLine +
                    "TIFF: " + result.OutputPath + Environment.NewLine +
                    "TFW: " + result.WorldFilePath + Environment.NewLine +
                    "TAB: " + result.TabPath + Environment.NewLine +
                    "Метаданные: " + result.MetadataPath + Environment.NewLine +
                    "Фактический GSD: " + result.PixelSizeCoordinateUnits.ToString("0.####", CultureInfo.InvariantCulture) + " координатных единиц/пиксель.",
                    "Ортофотоплан HCE600", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                TxtHce600Progress.Text = "Ортофотоплан: ошибка — " + ex.Message;
                MessageBox.Show("Не удалось построить ортофотоплан:\n" + ex.Message,
                    "Ортофотоплан HCE600", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            finally { BtnBuildHce600Orthophoto.IsEnabled = true; }
        }

        private void BtnReplanPooledBlocks_Click(object sender, RoutedEventArgs e)
        {
            if (_pooledReplanWindow != null && _pooledReplanWindow.IsLoaded)
            {
                RestoreAndActivate(_pooledReplanWindow);
                return;
            }

            var window = new Hce600PooledReplanWindow { Owner = this };
            _pooledReplanWindow = window;
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_pooledReplanWindow, window))
                    _pooledReplanWindow = null;
            };
            window.Show();
            window.Activate();
        }

        private void BtnForceRebuildNeedsReview_Click(object sender, RoutedEventArgs e)
        {
            if (_forceRebuildWindow != null && _forceRebuildWindow.IsLoaded)
            {
                RestoreAndActivate(_forceRebuildWindow);
                return;
            }

            var window = new Hce600ForceRebuildWindow { Owner = this };
            _forceRebuildWindow = window;
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_forceRebuildWindow, window))
                    _forceRebuildWindow = null;
            };
            window.Show();
            window.Activate();
        }

        private static void RestoreAndActivate(Window window)
        {
            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;
            if (!window.IsVisible)
                window.Show();
            window.Activate();
            window.Focus();
        }

        private void BtnOpenReadyPlyFolder_Click(object sender, RoutedEventArgs e)
        {
            string? root = GetObjectResultsRoot();
            if (string.IsNullOrWhiteSpace(root))
            {
                MessageBox.Show(this, "Сначала выберите папку объекта HCE600.",
                    "Готовые 3D PLY", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            string directory = Hce600ReadyPlyCatalog.GetDirectory(root);
            Directory.CreateDirectory(directory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = directory,
                UseShellExecute = true
            });
        }

        private void BtnOpenPlyViewer_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "Открыть результат 3D-реконструкции (PLY)",
                Filter = "Облако точек PLY (*.ply)|*.ply|Все файлы (*.*)|*.*",
                CheckFileExists = true,
                Multiselect = false
            };
            if (dialog.ShowDialog(this) != true) return;
            var viewer = new PlyPointCloudViewerWindow(dialog.FileName) { Owner = this };
            viewer.Show();
        }

        private async void BtnDiscoverMtp_Click(object sender, RoutedEventArgs e)
        {
            if (_isAnalyzing)
                return;

            _isAnalyzing = true;
            BtnDiscoverMtp.IsEnabled = false;
            BtnInspectDatabases.IsEnabled = false;
            BtnInspectImageTask.IsEnabled = BtnInspectDatabases.IsEnabled;
            BtnInspectVideos.IsEnabled = BtnInspectImageTask.IsEnabled;
            BtnInspectTables.IsEnabled = BtnInspectVideos.IsEnabled;
            BtnExtractFrames.IsEnabled = BtnInspectTables.IsEnabled;
            TxtMtpStatus.Text = "Запрашиваю список Windows Portable Devices…";
            _lastMtpInventory = null;
            BtnCopyMtpData.IsEnabled = false;
            LstPortableDevices.ItemsSource = null;
            try
            {
                var devices = await Task.Run(() => WindowsPortableDeviceDiscovery.Enumerate());
                LstPortableDevices.ItemsSource = devices;
                TxtMtpStatus.Text = devices.Count == 0
                    ? "Windows не обнаружила MTP/WPD-устройств. Проверьте USB-C, режим «Передача данных» на HCE600 и разрешение доступа на экране контроллера."
                    : $"Найдено MTP/WPD-устройств: {devices.Count}. Выберите контроллер для следующего этапа чтения.";
            }
            catch (Exception ex)
            {
                TxtMtpStatus.Text = "Не удалось запросить Windows Portable Devices: " + ex.Message;
            }
            finally
            {
                _isAnalyzing = false;
                BtnDiscoverMtp.IsEnabled = true;
                BtnInspectDatabases.IsEnabled = !string.IsNullOrWhiteSpace(_selectedRoot) && Directory.Exists(_selectedRoot);
            BtnInspectImageTask.IsEnabled = BtnInspectDatabases.IsEnabled;
            BtnInspectVideos.IsEnabled = BtnInspectImageTask.IsEnabled;
            BtnInspectTables.IsEnabled = BtnInspectVideos.IsEnabled;
            BtnExtractFrames.IsEnabled = BtnInspectTables.IsEnabled;
            }
        }

        private void LstPortableDevices_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            bool hasSelectedDevice = LstPortableDevices.SelectedItem is PortableDeviceDescriptor;
            BtnReadMtpContents.IsEnabled = !_isAnalyzing && hasSelectedDevice;
            BtnCopyMtpData.IsEnabled = !_isAnalyzing && hasSelectedDevice && _lastMtpInventory != null &&
                string.Equals(((PortableDeviceDescriptor)LstPortableDevices.SelectedItem!).DeviceId, _lastMtpInventory.DeviceId, StringComparison.Ordinal);
        }

        private async void BtnReadMtpContents_Click(object sender, RoutedEventArgs e)
        {
            if (_isAnalyzing || LstPortableDevices.SelectedItem is not PortableDeviceDescriptor selectedDevice)
                return;

            _isAnalyzing = true;
            _lastMtpInventory = null;
            BtnCopyMtpData.IsEnabled = false;
            BtnDiscoverMtp.IsEnabled = false;
            BtnReadMtpContents.IsEnabled = false;
            BtnInspectDatabases.IsEnabled = false;
            BtnInspectImageTask.IsEnabled = BtnInspectDatabases.IsEnabled;
            BtnInspectVideos.IsEnabled = BtnInspectImageTask.IsEnabled;
            BtnInspectTables.IsEnabled = BtnInspectVideos.IsEnabled;
            BtnExtractFrames.IsEnabled = BtnInspectTables.IsEnabled;
            BtnChooseFolder.IsEnabled = false;
            TxtMtpStatus.Text = "Открываю выбранное MTP-устройство только для чтения и перечисляю дерево объектов…";
            SessionBlackBoxLogger.LogStep("Полевая обработка / HCE600 MTP", "Начато чтение структуры выбранного устройства", null,
                new System.Collections.Generic.Dictionary<string, string>
                {
                    ["Устройство"] = selectedDevice.FriendlyName ?? string.Empty,
                    ["Производитель"] = selectedDevice.Manufacturer ?? string.Empty,
                    ["Этап"] = "ReadContentTree"
                });
            try
            {
                var inventory = await Task.Run(() => WindowsPortableDeviceContentReader.Read(selectedDevice));
                _lastMtpInventory = inventory;
                int folders = inventory.Objects.Count(o => o.IsFolder);
                int files = inventory.Objects.Count - folders;
                var report = new StringBuilder();
                report.AppendLine("СТРУКТУРА WINDOWS PORTABLE DEVICE / MTP");
                report.AppendLine($"Устройство: {inventory.DeviceName}");
                report.AppendLine($"Производитель: {inventory.Manufacturer}");
                report.AppendLine($"Объектов: {inventory.Objects.Count:N0}; папок: {folders:N0}; файлов: {files:N0}");
                report.AppendLine($"Известный суммарный размер файлов: {inventory.TotalFileBytes:N0} байт");
                report.AppendLine($"Предупреждений: {inventory.Warnings.Count:N0}");
                report.AppendLine();
                foreach (var item in inventory.Objects)
                {
                    string kind = item.IsFolder ? "[ПАПКА]" : "[ФАЙЛ]";
                    string size = item.SizeBytes.HasValue ? item.SizeBytes.Value.ToString("N0") + " байт" : "размер неизвестен";
                    report.AppendLine($"{kind} {item.RelativePath}    {size}");
                    if (!string.IsNullOrWhiteSpace(item.MetadataError))
                        report.AppendLine("    Метаданные: " + item.MetadataError);
                }
                if (inventory.Warnings.Count > 0)
                {
                    report.AppendLine();
                    report.AppendLine("ПРЕДУПРЕЖДЕНИЯ:");
                    foreach (string warning in inventory.Warnings)
                        report.AppendLine(warning);
                }
                TxtInventory.Text = report.ToString();
                BtnCopyMtpData.IsEnabled = inventory.ReadCompletedUtc.HasValue && LstPortableDevices.SelectedItem is PortableDeviceDescriptor current &&
                    string.Equals(current.DeviceId, inventory.DeviceId, StringComparison.Ordinal);
                SessionBlackBoxLogger.LogStep("Полевая обработка / HCE600 MTP", "Чтение структуры завершено",
                    (inventory.ReadCompletedUtc - inventory.ReadStartedUtc)?.TotalMilliseconds,
                    new System.Collections.Generic.Dictionary<string, string>
                    {
                        ["Устройство"] = inventory.DeviceName ?? string.Empty,
                        ["Объектов"] = inventory.Objects.Count.ToString(),
                        ["Предупреждений"] = inventory.Warnings.Count.ToString()
                    });
                TxtMtpStatus.Text = inventory.Warnings.Count == 0
                    ? "Чтение структуры завершено. На контроллере ничего не изменялось; файлы пока не копировались."
                    : $"Структура прочитана с {inventory.Warnings.Count:N0} предупреждениями. Копирование доступных объектов возможно, но проверьте список.";
            }
            catch (Exception ex)
            {
                ExpertNormCAD.Core.UiSound.PlayError();
                SessionBlackBoxLogger.LogError("Полевая обработка / HCE600 MTP",
                    "Не удалось прочитать структуру контроллера на этапе ReadContentTree", ex,
                    new System.Collections.Generic.Dictionary<string, string>
                    {
                        ["Устройство"] = selectedDevice.FriendlyName ?? string.Empty,
                        ["Производитель"] = selectedDevice.Manufacturer ?? string.Empty,
                        ["Этап"] = "ReadContentTree",
                        ["HRESULT_или_тип"] = ex.HResult.ToString("X8"),
                        ["Полный_ID_устройства_не_записывался"] = "true"
                    });
                TxtMtpStatus.Text = "Не удалось прочитать структуру контроллера: " + ex.Message;
            }
            finally
            {
                _isAnalyzing = false;
                BtnDiscoverMtp.IsEnabled = true;
                BtnInspectDatabases.IsEnabled = !string.IsNullOrWhiteSpace(_selectedRoot) && Directory.Exists(_selectedRoot);
            BtnInspectImageTask.IsEnabled = BtnInspectDatabases.IsEnabled;
            BtnInspectVideos.IsEnabled = BtnInspectImageTask.IsEnabled;
            BtnInspectTables.IsEnabled = BtnInspectVideos.IsEnabled;
            BtnExtractFrames.IsEnabled = BtnInspectTables.IsEnabled;
                BtnReadMtpContents.IsEnabled = LstPortableDevices.SelectedItem is PortableDeviceDescriptor;
                BtnCopyMtpData.IsEnabled = _lastMtpInventory != null && LstPortableDevices.SelectedItem is PortableDeviceDescriptor current &&
                    string.Equals(current.DeviceId, _lastMtpInventory.DeviceId, StringComparison.Ordinal);
                BtnChooseFolder.IsEnabled = true;
            }
        }

        private async void BtnCopyMtpData_Click(object sender, RoutedEventArgs e)
        {
            if (_isAnalyzing || LstPortableDevices.SelectedItem is not PortableDeviceDescriptor selectedDevice ||
                _lastMtpInventory == null || !string.Equals(selectedDevice.DeviceId, _lastMtpInventory.DeviceId, StringComparison.Ordinal))
                return;

            var dialog = new OpenFolderDialog
            {
                Title = "Выберите папку, куда выгрузить все файлы контроллера HCE600",
                Multiselect = false
            };
            if (dialog.ShowDialog(this) != true)
                return;

            string deviceFolderName = string.IsNullOrWhiteSpace(selectedDevice.FriendlyName)
                ? "HCE600"
                : selectedDevice.FriendlyName;
            foreach (char invalid in Path.GetInvalidFileNameChars())
                deviceFolderName = deviceFolderName.Replace(invalid, '_');
            string destination = Path.Combine(dialog.FolderName, "ExpertNormCAD_HCE600_" + deviceFolderName.Trim());
            if (File.Exists(destination))
            {
                TxtMtpStatus.Text = "В выбранной папке уже существует файл с именем каталога выгрузки.";
                return;
            }

            _isAnalyzing = true;
            _copyCancellation = new CancellationTokenSource();
            BtnDiscoverMtp.IsEnabled = false;
            BtnReadMtpContents.IsEnabled = false;
            BtnCopyMtpData.IsEnabled = false;
            BtnInspectDatabases.IsEnabled = false;
            BtnInspectImageTask.IsEnabled = BtnInspectDatabases.IsEnabled;
            BtnInspectVideos.IsEnabled = BtnInspectImageTask.IsEnabled;
            BtnInspectTables.IsEnabled = BtnInspectVideos.IsEnabled;
            BtnExtractFrames.IsEnabled = BtnInspectTables.IsEnabled;
            BtnCancelMtpCopy.IsEnabled = true;
            BtnChooseFolder.IsEnabled = false;
            TxtMtpStatus.Text = "Читаю содержимое контроллера по MTP. Исходные данные на контроллере не изменяются…";
            try
            {
                IProgress<PortableDeviceCopyProgress> progress = new Progress<PortableDeviceCopyProgress>(p =>
                    TxtMtpStatus.Text = $"MTP-копирование: {p.CopiedFiles:N0} файлов, {p.CopiedBytes:N0} байт завершено; текущий файл {p.CurrentFileBytes:N0} байт: {p.CurrentRelativePath}");
                var token = _copyCancellation.Token;
                var copy = await Task.Run(() => WindowsPortableDeviceContentReader.CopyAll(
                    selectedDevice, _lastMtpInventory, destination, progress, token));

                Directory.CreateDirectory(destination);
                var manifest = new
                {
                    schema = "ExpertNormCAD.HCE600.WpdImportManifest",
                    schema_version = 1,
                    generated_utc = DateTime.UtcNow,
                    device_name = _lastMtpInventory.DeviceName,
                    manufacturer = _lastMtpInventory.Manufacturer,
                    inventory_read_started_utc = _lastMtpInventory.ReadStartedUtc,
                    inventory_read_completed_utc = _lastMtpInventory.ReadCompletedUtc,
                    objects = _lastMtpInventory.Objects,
                    inventory_warnings = _lastMtpInventory.Warnings,
                    copy_result = copy
                };
                string manifestJson = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
                string manifestName = "HCE600-ImportManifest_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmssfff") + ".json";
                await File.WriteAllTextAsync(Path.Combine(destination, manifestName),
                    manifestJson, new UTF8Encoding(false));

                TxtInventory.Text =
                    $"ВЫГРУЗКА HCE600 / MTP: {copy.DestinationRoot}{Environment.NewLine}" +
                    $"Объектов в прочитанной структуре: {_lastMtpInventory.Objects.Count:N0}{Environment.NewLine}" +
                    $"Файлов к копированию: {copy.TotalFiles:N0}{Environment.NewLine}" +
                    $"Скопировано; размер проверен, SHA-256 записан: {copy.CopiedFiles:N0}{Environment.NewLine}" +
                    $"Уже имелись с тем же SHA-256: {copy.AlreadyPresent:N0}{Environment.NewLine}" +
                    $"Создано папок: {copy.CreatedFolders:N0}{Environment.NewLine}" +
                    $"Скопировано байт: {copy.CopiedBytes:N0}{Environment.NewLine}" +
                    $"Ошибок: {copy.Errors.Count:N0}{Environment.NewLine}" +
                    $"Предупреждений чтения структуры: {_lastMtpInventory.Warnings.Count:N0}{Environment.NewLine}" +
                    $"Манифест: {manifestName}" +
                    (copy.Errors.Count == 0 ? string.Empty : Environment.NewLine + string.Join(Environment.NewLine, copy.Errors));
                TxtMtpStatus.Text = copy.WasCancelled
                    ? "Копирование остановлено по команде. Уже проверенные файлы и манифест сохранены; повторный запуск сверит их по SHA-256."
                    : copy.Errors.Count == 0
                        ? "Выгрузка завершена. Размер каждого файла сверяется с данными устройства, SHA-256 вычислен и записан в манифест; источник на контроллере не изменён."
                        : "Выгрузка завершена с ошибками. Ничего на контроллере не изменялось; проверьте список и повторите после устранения причины.";
            }
            catch (Exception ex)
            {
                TxtMtpStatus.Text = "Не удалось выполнить полную выгрузку MTP: " + ex.Message;
            }
            finally
            {
                _copyCancellation?.Dispose();
                _copyCancellation = null;
                BtnCancelMtpCopy.IsEnabled = false;
                _isAnalyzing = false;
                BtnDiscoverMtp.IsEnabled = true;
                BtnInspectDatabases.IsEnabled = !string.IsNullOrWhiteSpace(_selectedRoot) && Directory.Exists(_selectedRoot);
            BtnInspectImageTask.IsEnabled = BtnInspectDatabases.IsEnabled;
            BtnInspectVideos.IsEnabled = BtnInspectImageTask.IsEnabled;
            BtnInspectTables.IsEnabled = BtnInspectVideos.IsEnabled;
            BtnExtractFrames.IsEnabled = BtnInspectTables.IsEnabled;
                BtnReadMtpContents.IsEnabled = LstPortableDevices.SelectedItem is PortableDeviceDescriptor;
                BtnCopyMtpData.IsEnabled = _lastMtpInventory != null && LstPortableDevices.SelectedItem is PortableDeviceDescriptor current &&
                    string.Equals(current.DeviceId, _lastMtpInventory.DeviceId, StringComparison.Ordinal);
                BtnChooseFolder.IsEnabled = true;
            }
        }

        private void BtnCancelMtpCopy_Click(object sender, RoutedEventArgs e)
        {
            _copyCancellation?.Cancel();
            BtnCancelMtpCopy.IsEnabled = false;
            TxtMtpStatus.Text = "Запрошена отмена MTP-копирования. Текущий блок завершится, временный незавершённый файл не будет опубликован.";
        }

        private string GetHce600StitchOutputRoot()
        {
            if (string.IsNullOrWhiteSpace(_selectedRoot) || !Directory.Exists(_selectedRoot))
                throw new InvalidOperationException("Сначала выберите папку проекта HCE600.");
            return Hce600ResumeArtifactRecovery.ResolveStitchOutputRoot(_selectedRoot);
        }

        private string GetHce600PooledOutputRoot(bool requireExistingRun = false)
        {
            if (string.IsNullOrWhiteSpace(_selectedRoot) || !Directory.Exists(_selectedRoot))
                throw new InvalidOperationException("Сначала выберите папку проекта HCE600.");

            string? existingRun = Hce600PooledRunLocator.FindLatestExistingRunForObject(_selectedRoot);
            if (!string.IsNullOrWhiteSpace(existingRun))
                return existingRun;

            if (requireExistingRun)
                throw new DirectoryNotFoundException(
                    "Не найден существующий HCE600_Stitch_Pooled_GLOBAL_* с _PROCESS_QUEUE\\pooled-queue-state.v2.json. Новый каталог при проверке не создаётся.");

            return Hce600PooledRunLocator.GetDefaultPooledRootForObject(_selectedRoot);
        }

        private async void BtnInspectResumeBlocks_Click(object sender, RoutedEventArgs e)
        {
            if (_isAnalyzing) return;
            try
            {
                bool pooledMode = ChkUsePooledHce600.IsChecked == true;
                string outputRoot = pooledMode ? GetHce600PooledOutputRoot(requireExistingRun: true) : GetHce600StitchOutputRoot();
                string graphRoot = Path.Combine(outputRoot, "_IMAGE_TASK_GRAPH");
                _isAnalyzing = true;
                BtnInspectResumeBlocks.IsEnabled = false;
                BtnRunSelectedResumeBlocks.IsEnabled = false;
                BtnGeoreferenceExistingDenseBlock.IsEnabled = false;
                BtnAssembleHce600UnifiedScene.IsEnabled = false;
                BtnChooseFolder.IsEnabled = false;
                TxtResumeStatus.Text = "Подготовка read-only preflight…";
                IProgress<string> inspectionProgress = new Progress<string>(message => TxtResumeStatus.Text = message);
                // Keep all filesystem and SQLite work off the WPF dispatcher; report
                // task/database progress back through the captured UI SynchronizationContext.
                if (pooledMode)
                {
                    var pooled = await Task.Run(() =>
                        Hce600PooledResumeInspection.Inspect(outputRoot,
                            message => inspectionProgress.Report(message)), CancellationToken.None);
                    _resumeInspection = null;
                    _resumeIsPooled = true;
                    _resumeQueue = pooled.Queue;
                    _resumeOutputRoot = outputRoot;
                    LstResumeBlocks.ItemsSource = null;
                    LstResumeBlocks.ItemsSource = pooled.Queue.Blocks;
                    UpdateResumeBlockSelection();
                    TxtResumeStatus.Text = $"Pooled read-only: блоков {pooled.Queue.Blocks.Count}; COLMAP {pooled.ColmapReady}; OpenMVS {pooled.OpenMvsReady}; dense {pooled.DenseReady}; georeference QA {pooled.GeoreferenceReady}.";
                    TxtInventory.AppendText(Environment.NewLine + "READ-ONLY HCE600 POOLED PREFLIGHT: PASS" + Environment.NewLine +
                        $"Blocks={pooled.Queue.Blocks.Count}; COLMAP artifacts={pooled.ColmapReady}; OpenMVS scenes={pooled.OpenMvsReady}; dense PLY={pooled.DenseReady}; georeference QA={pooled.GeoreferenceReady}" + Environment.NewLine +
                        "Pooled manifest, database.db, COLMAP and OpenMVS artifacts были открыты только для чтения." + Environment.NewLine);
                }
                else
                {
                    var inspection = await Task.Run(() =>
                        Hce600ResumeArtifactRecovery.Inspect(graphRoot, message => inspectionProgress.Report(message)),
                        CancellationToken.None);
                    var queue = Hce600ResumeArtifactRecovery.CreateFreshBlockQueue(inspection, blockSize: 200, overlap: 30);
                    foreach (var block in queue.Blocks)
                    {
                        block.Selected = false;
                        var guard = Hce600SelectedBlockRunner.EvaluateResumeGuard(outputRoot, block);
                        block.ResumeGuardLabel = guard.Label;
                        block.DisplayStatus = guard.Label;
                        block.ResumeGuardReason = guard.Message;
                    }
                    _resumeInspection = inspection;
                    _resumeIsPooled = false;
                    _resumeQueue = queue;
                    _resumeOutputRoot = outputRoot;
                    LstResumeBlocks.ItemsSource = null;
                    LstResumeBlocks.ItemsSource = queue.Blocks;
                    UpdateResumeBlockSelection();
                    TxtResumeStatus.Text = $"Проверка успешна: задач {inspection.Tasks.Count}, кадров {inspection.TotalImages}, блоков {queue.Blocks.Count}. " +
                        "Признаки будут взяты из готовых баз; следующий этап — Matching.";
                    TxtInventory.AppendText(Environment.NewLine + "READ-ONLY HCE600 RESUME PREFLIGHT: PASS" + Environment.NewLine +
                        $"Tasks={inspection.Tasks.Count}; images={inspection.TotalImages}; blocks={queue.Blocks.Count}" + Environment.NewLine +
                        "Исходные task_XX.db и database.db не изменялись." + Environment.NewLine);
                }
            }
            catch (Exception ex)
            {
                _resumeInspection = null;
                _resumeQueue = null;
                _resumeOutputRoot = null;
                _resumeIsPooled = false;
                LstResumeBlocks.ItemsSource = null;
                TxtResumeStatus.Text = "Проверка остановлена: " + ex.Message;
                BtnRunSelectedResumeBlocks.IsEnabled = false;
                BtnGeoreferenceExistingDenseBlock.IsEnabled = false;
                BtnAssembleHce600UnifiedScene.IsEnabled = false;
            }
            finally
            {
                _isAnalyzing = false;
                BtnInspectResumeBlocks.IsEnabled = !string.IsNullOrWhiteSpace(_selectedRoot) && Directory.Exists(_selectedRoot);
                BtnChooseFolder.IsEnabled = true;
            }
        }

        private void ResumeBlockSelection_Changed(object sender, RoutedEventArgs e)
        {
            UpdateResumeBlockSelection();
        }

        private void UpdateResumeBlockSelection()
        {
            if (BtnRunSelectedResumeBlocks == null) return;
            var checkedBlocks = _resumeQueue?.Blocks.Where(x => x.Selected).ToArray() ?? Array.Empty<Hce600QueueBlockState>();
            var rowBlock = LstResumeBlocks.SelectedItem as Hce600QueueBlockState;
            var effectiveSelection = checkedBlocks.Length > 0
                ? checkedBlocks
                : rowBlock is null ? Array.Empty<Hce600QueueBlockState>() : new[] { rowBlock };
            bool ready = !_isAnalyzing && (_resumeIsPooled || _resumeInspection != null) &&
                !string.IsNullOrWhiteSpace(_resumeOutputRoot);
            BtnRunSelectedResumeBlocks.IsEnabled = ready && effectiveSelection.Length > 0;
            var georeferenceTarget = checkedBlocks.Length == 1 ? checkedBlocks[0] :
                checkedBlocks.Length == 0 ? rowBlock : null;
            BtnGeoreferenceExistingDenseBlock.IsEnabled = ready && georeferenceTarget != null &&
                (!_resumeIsPooled || georeferenceTarget.CanGeoreferenceExistingDense);
            BtnAssembleHce600UnifiedScene.IsEnabled = ready && !_resumeIsPooled && (_resumeQueue?.Blocks.Count ?? 0) >= 2;
            if (_resumeQueue != null)
            {
                TxtResumeStatus.Text = effectiveSelection.Length == 0
                    ? "Отметьте блок флажком или выберите строку. Пакетный запуск идёт последовательно; готовые геопривязанные результаты пропускаются только после Resume Guard."
                    : $"Выбрано блоков: {effectiveSelection.Length} из {_resumeQueue.Blocks.Count}. Обработка будет строго последовательной.";
                var detailBlock = LstResumeBlocks.SelectedItem as Hce600QueueBlockState ??
                    _resumeQueue.Blocks.FirstOrDefault(x => x.Selected);
                if (TxtPooledBlockDetails != null && _resumeIsPooled && detailBlock != null)
                    TxtPooledBlockDetails.Text = $"{detailBlock.Key} — {detailBlock.DisplayStatus}{Environment.NewLine}" +
                        $"Тип: {detailBlock.BlockType}; Primary: {detailBlock.PrimaryFrameCount}; Context: {detailBlock.ContextFrameCount}{Environment.NewLine}" +
                        detailBlock.PlannerParameters + Environment.NewLine +
                        "Workspace: " + detailBlock.WorkspacePath + Environment.NewLine +
                        "Выходы: " + detailBlock.OutputSummary + Environment.NewLine +
                        "PRIMARY (" + detailBlock.PrimaryFrameCount + "):" + Environment.NewLine + detailBlock.PrimaryFrameKeys + Environment.NewLine +
                        "CONTEXT (" + detailBlock.ContextFrameCount + "):" + Environment.NewLine + detailBlock.ContextFrameKeys + Environment.NewLine +
                        (string.IsNullOrWhiteSpace(detailBlock.Error) ? detailBlock.ResumeGuardReason :
                            (detailBlock.DisplayStatus == "[Ошибка]" ? "Ошибка: " : "Примечание: ") + detailBlock.Error + Environment.NewLine + detailBlock.ResumeGuardReason);
                else if (TxtPooledBlockDetails != null && !_resumeIsPooled)
                    TxtPooledBlockDetails.Text = "Для pooled-блоков здесь отображаются Primary/Context, параметры, workspace, выходы и ошибки.";
            }
        }

        private void BtnSelectAllResumeBlocks_Click(object sender, RoutedEventArgs e)
        {
            if (_resumeQueue == null || _isAnalyzing) return;
            foreach (var block in _resumeQueue.Blocks) block.Selected = true;
            LstResumeBlocks.Items.Refresh();
            UpdateResumeBlockSelection();
        }

        private void BtnClearResumeBlocks_Click(object sender, RoutedEventArgs e)
        {
            if (_resumeQueue == null || _isAnalyzing) return;
            foreach (var block in _resumeQueue.Blocks) block.Selected = false;
            LstResumeBlocks.Items.Refresh();
            UpdateResumeBlockSelection();
        }

        private async void BtnGeoreferenceExistingDenseBlock_Click(object sender, RoutedEventArgs e)
        {
            if (_isAnalyzing || (!_resumeIsPooled && _resumeInspection == null) || _resumeQueue == null ||
                string.IsNullOrWhiteSpace(_resumeOutputRoot)) return;
            var selected = _resumeQueue.Blocks.Where(x => x.Selected).ToArray();
            if (selected.Length == 0 && LstResumeBlocks.SelectedItem is Hce600QueueBlockState rowSelection)
                selected = new[] { rowSelection };
            if (selected.Length != 1) return;
            if (_resumeIsPooled && !selected[0].CanGeoreferenceExistingDense) return;
            string prompt = _resumeIsPooled
                ? $"Для pooled-блока {selected[0].Key} будет выполнена геопривязка сохранённого исходного PLY по приоритету: openmvs\\scene_dense.ply, openmvs_local\\scene_dense.ply, ANCHOR_CANDIDATE/00_ГОТОВЫЕ_3D_PLY и sparse_fallback_ply_*.ply. Будут повторно использованы существующие database.db и sparse_mapper/0; Matching/Mapper и OpenMVS Densify не запускаются. Исходные PLY и базы не перезаписываются. Продолжить?"
                : $"Для блока {selected[0].Key} будет выполнена только геопривязка уже существующего openmvs\\scene_dense.ply. " +
                  "COLMAP Matching/Mapper и OpenMVS повторно запускаться не будут. Исходный dense PLY и SQLite-базы останутся без изменений; " +
                  "новый scene_dense_georef.ply и QA manifest будут записаны отдельно. Продолжить?";
            if (MessageBox.Show(this, prompt, "Геопривязка готового облака",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;

            _isAnalyzing = true;
            BtnInspectResumeBlocks.IsEnabled = false;
            BtnRunSelectedResumeBlocks.IsEnabled = false;
            BtnGeoreferenceExistingDenseBlock.IsEnabled = false;
            BtnAssembleHce600UnifiedScene.IsEnabled = false;
            BtnChooseFolder.IsEnabled = false;
            try
            {
                IProgress<string> progress = new Progress<string>(message =>
                {
                    TxtResumeStatus.Text = message;
                    TxtInventory.AppendText(message + Environment.NewLine);
                    TxtInventory.ScrollToEnd();
                });
                if (_resumeIsPooled)
                {
                    string sourceRoot = _selectedRoot ??
                        throw new InvalidOperationException("Не выбрана исходная папка ImageTask для pooled georeference recovery.");
                int threads = GetHce600WorkerThreads();
                    string pooledReport = await Task.Run(() => Hce600BlockStitchEngine.RunAsync(
                        sourceRoot, _resumeOutputRoot, blockSize: 200, overlap: 30,
                        matcherOverlap: 4, maxFeatures: 2500, threads: threads,
                        token: CancellationToken.None, progress: progress, resumeOnly: true, pooledMode: true,
                        pooledOptions: new Hce600PooledBlockPlanner.Options(
                            TargetBlockSize: 475, OverlapFraction: 0.25, HeightLayerMeters: 3.0),
                        denseResolutionLevel: AppSettingsManager.Current.Hce600DenseResolutionLevel,
                        useSpatialSequenceMatching: AppSettingsManager.Current.Hce600UseSpatialSequenceMatching,
                        selectedPooledBlockKeys: new[] { selected[0].Key },
                        cameraAccuracyOptions: Hce600CameraAccuracyOptions.Default,
                        georeferenceOnly: true,
                        stageChanged: stage => Dispatcher.Invoke(() => _hce600Stages?.SetActiveStage(stage)),
                        stageSkipped: stage => Dispatcher.Invoke(() => _hce600Stages?.SkipStage(stage)),
                        stageFailed: (stage, error) => Dispatcher.Invoke(() => _hce600Stages?.FailActiveStage(stage, error))));
                    RefreshReadyPlyProducts();
                    TxtResumeStatus.Text = "Pooled georeference-only recovery завершён для блока " + selected[0].Key + ".";
                    TxtInventory.AppendText("HCE600 POOLED GEOREFERENCE-ONLY RESULT" + Environment.NewLine +
                        pooledReport + Environment.NewLine);
                    TxtInventory.ScrollToEnd();
                }
                else
                {
                    var result = await Task.Run(() => Hce600SelectedBlockRunner.GeoreferenceExistingDenseBlock(
                        _resumeInspection!, _resumeQueue, selected[0].Key, _resumeOutputRoot, progress));
                    TxtResumeStatus.Text = result.Success
                        ? "Геопривязка готового облака подтверждена: " + result.Message
                        : "Геопривязка не принята; исходное плотное облако сохранено: " + result.Message;
                    TxtInventory.AppendText("HCE600 GEOREFERENCE-ONLY RESULT" + Environment.NewLine +
                        $"Workspace: {result.Workspace}" + Environment.NewLine +
                        $"Source dense PLY: {result.DensePly}" + Environment.NewLine +
                        $"Georeferenced PLY: {result.GeoreferencedPly}" + Environment.NewLine +
                        $"QA manifest: {result.ManifestPath}" + Environment.NewLine +
                        $"Vertices: {result.VertexCount:N0}" + Environment.NewLine +
                        $"Status: {result.Success}" + Environment.NewLine + result.Message + Environment.NewLine);
                    TxtInventory.ScrollToEnd();
                }
            }
            catch (Exception ex)
            {
                TxtResumeStatus.Text = "Геопривязка готового облака остановлена: " + ex.Message;
                TxtInventory.AppendText(ex + Environment.NewLine);
            }
            finally
            {
                _isAnalyzing = false;
                RefreshResumeGuardStatuses();
                BtnInspectResumeBlocks.IsEnabled = !string.IsNullOrWhiteSpace(_selectedRoot) && Directory.Exists(_selectedRoot);
                BtnChooseFolder.IsEnabled = true;
                UpdateResumeBlockSelection();
            }
        }

        private async void BtnAssembleHce600UnifiedScene_Click(object sender, RoutedEventArgs e)
        {
            if (_isAnalyzing || _resumeInspection == null || _resumeQueue == null ||
                string.IsNullOrWhiteSpace(_resumeOutputRoot)) return;

            _isAnalyzing = true;
            BtnInspectResumeBlocks.IsEnabled = false;
            BtnRunSelectedResumeBlocks.IsEnabled = false;
            BtnGeoreferenceExistingDenseBlock.IsEnabled = false;
            BtnAssembleHce600UnifiedScene.IsEnabled = false;
            BtnChooseFolder.IsEnabled = false;
            try
            {
                TxtResumeStatus.Text = "Проверяю QA-манифесты, fingerprint кадров и SHA-256 всех готовых геопривязанных блоков…";
                var inventory = await Task.Run(() =>
                {
                    var ready = new List<Hce600UnifiedSceneAssembler.BlockInput>();
                    var review = new List<string>();
                    foreach (var block in _resumeQueue.Blocks)
                    {
                        string workspace = Hce600SelectedBlockRunner.GetBlockWorkspacePath(_resumeOutputRoot, block.Key);
                        var qa = Hce600GeoreferencedBlockCatalog.Inspect(workspace, block.Key, block.ImagePaths);
                        if (qa.IsReady)
                            ready.Add(new Hce600UnifiedSceneAssembler.BlockInput(block.Key, workspace, block.ImagePaths));
                        else
                            review.Add(block.Key + ": " + qa.Reason);
                    }
                    return (Ready: ready, Review: review);
                });

                if (inventory.Ready.Count < 2)
                {
                    TxtResumeStatus.Text = $"Для единой сцены нужно минимум два проверенных геопривязанных блока. Сейчас готово: {inventory.Ready.Count}.";
                    foreach (string item in inventory.Review.Take(20))
                        TxtInventory.AppendText("BLOCK NOT READY: " + item + Environment.NewLine);
                    return;
                }

                string prompt = $"Найдено готовых блоков: {inventory.Ready.Count}; требуют review: {inventory.Review.Count}. " +
                    "Подтвердите, что E/N/H всех этих блоков относятся к одной локальной системе HCE600, координатные единицы — метры, а локальная высотная основа H общая. " +
                    "ICP будет ограничен поправкой до 10 см и 0,5°, дедупликация — voxel 1 см только в зонах перекрытия. " +
                    "Это не подтверждает VRMS: контроль по независимым пикетам остаётся обязательным. Собрать отдельную единую сцену?";
                if (MessageBox.Show(this, prompt, "Подтверждение общей системы E/N/H",
                        MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                {
                    TxtResumeStatus.Text = "Сборка единой сцены отменена пользователем; исходные облака не изменены.";
                    return;
                }

                string output = Path.Combine(_resumeOutputRoot, "_UNIFIED_SCENE", "HCE600_UNIFIED_SCENE.ply");
                IProgress<string> progress = new Progress<string>(message =>
                {
                    TxtResumeStatus.Text = message;
                    TxtInventory.AppendText(message + Environment.NewLine);
                    TxtInventory.ScrollToEnd();
                });
                var result = await Task.Run(() => Hce600UnifiedSceneAssembler.Assemble(
                    inventory.Ready, output, userConfirmedCommonLocalEnhMetresAndHeightReference: true,
                    progress: message => progress.Report(message)));
                Hce600ReadyPlyCatalog.PublishMergedCloud(Hce600ReadyPlyCatalog.ResolveObjectResultsRoot(_resumeOutputRoot), result.OutputPath);
                RefreshReadyPlyProducts();
                TxtResumeStatus.Text = result.Message;
                TxtInventory.AppendText("HCE600 UNIFIED SCENE RESULT" + Environment.NewLine +
                    $"Output: {result.OutputPath}" + Environment.NewLine +
                    $"Metadata: {result.MetadataPath}" + Environment.NewLine +
                    $"Blocks: {result.InputBlocks}; input vertices: {result.InputVertices:N0}; output vertices: {result.OutputVertices:N0}; removed overlap voxels: {result.RemovedOverlapVoxels:N0}" + Environment.NewLine);
                foreach (var edge in result.IcpReports)
                    TxtInventory.AppendText($"ICP {edge.SourceBlock} ↔ {edge.TargetBlock}: {edge.Status}; shared frames={edge.SharedSourceImages}; matches={edge.Correspondences}; RMS {edge.RmsBefore:F4} → {edge.RmsAfter:F4}; correction={edge.TranslationCorrection:F4} m / {edge.RotationCorrectionDegrees:F4}°; {edge.Message}" + Environment.NewLine);
                foreach (string item in inventory.Review.Take(20))
                    TxtInventory.AppendText("NOT INCLUDED — REVIEW REQUIRED: " + item + Environment.NewLine);
                TxtInventory.AppendText("Важно: итоговый VRMS не сертифицирован; сначала независимая проверка по пикетам HCE600, затем SOR/PMF и DTM." + Environment.NewLine);
                TxtInventory.ScrollToEnd();
            }
            catch (Exception ex)
            {
                TxtResumeStatus.Text = "Сборка единой сцены остановлена; исходные облака сохранены: " + ex.Message;
                TxtInventory.AppendText(ex + Environment.NewLine);
            }
            finally
            {
                _isAnalyzing = false;
                RefreshResumeGuardStatuses();
                BtnInspectResumeBlocks.IsEnabled = !string.IsNullOrWhiteSpace(_selectedRoot) && Directory.Exists(_selectedRoot);
                BtnChooseFolder.IsEnabled = true;
                UpdateResumeBlockSelection();
            }
        }

        private async void BtnRunSelectedResumeBlocks_Click(object sender, RoutedEventArgs e)
        {
            if (_isAnalyzing || _resumeQueue == null ||
                (!_resumeIsPooled && _resumeInspection == null) ||
                string.IsNullOrWhiteSpace(_resumeOutputRoot)) return;

            var selected = _resumeQueue.Blocks.Where(x => x.Selected).ToArray();
            if (selected.Length == 0 && LstResumeBlocks.SelectedItem is Hce600QueueBlockState rowSelection)
                selected = new[] { rowSelection };
            if (selected.Length == 0) return;
            string summary = $"Будет обработано последовательно: {selected.Length} блок(ов), строго по одному. " +
                "Готовые геопривязанные облака с пройденным QA будут пропущены. " +
                "Повреждённые или непроверенные результаты будут отправлены на review без перезаписи. " +
                "Ошибка отдельного блока попадёт в отчёт, после чего очередь продолжится. " +
                "Исходные базы и фотографии не изменяются. Продолжить?";
            if (MessageBox.Show(this, summary, "Подтверждение пакетной обработки",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return;

            _isAnalyzing = true;
            BtnInspectResumeBlocks.IsEnabled = false;
            BtnRunSelectedResumeBlocks.IsEnabled = false;
            BtnGeoreferenceExistingDenseBlock.IsEnabled = false;
            BtnAssembleHce600UnifiedScene.IsEnabled = false;
            BtnChooseFolder.IsEnabled = false;
            IReadOnlyList<Hce600SelectedBlockRunner.BatchItemResult>? batchResults = null;
            try
            {
                IProgress<string> progress = new Progress<string>(message =>
                {
                    TxtResumeStatus.Text = message;
                    foreach (var block in selected)
                    {
                        bool blockStarted = message.Contains("начало обработки блока", StringComparison.OrdinalIgnoreCase) ||
                            message.Contains("запускаю", StringComparison.OrdinalIgnoreCase) ||
                            message.Contains("running", StringComparison.OrdinalIgnoreCase);
                        if (message.Contains(block.Key, StringComparison.OrdinalIgnoreCase) && blockStarted)
                        {
                            block.DisplayStatus = "[В работе]";
                            block.ResumeGuardLabel = "[В РАБОТЕ]";
                            block.ResumeGuardReason = message;
                        }
                    }
                    LstResumeBlocks.Items.Refresh();
                    TxtInventory.AppendText(message + Environment.NewLine);
                    TxtInventory.ScrollToEnd();
                });
                int threads = GetHce600WorkerThreads();
                if (_resumeIsPooled)
                {
                    string sourceRoot = _selectedRoot ??
                        throw new InvalidOperationException("Не выбрана исходная папка ImageTask для pooled resume.");
                    string pooledReport = await Task.Run(() => Hce600BlockStitchEngine.RunAsync(
                        sourceRoot, _resumeOutputRoot, blockSize: 200, overlap: 30,
                        matcherOverlap: 4, maxFeatures: 2500, threads: threads,
                        token: CancellationToken.None, progress: progress, resumeOnly: true, pooledMode: true,
                        pooledOptions: new Hce600PooledBlockPlanner.Options(
                            TargetBlockSize: 475, OverlapFraction: 0.25, HeightLayerMeters: 3.0),
                        denseResolutionLevel: AppSettingsManager.Current.Hce600DenseResolutionLevel,
                        useSpatialSequenceMatching: AppSettingsManager.Current.Hce600UseSpatialSequenceMatching,
                        selectedPooledBlockKeys: selected.Select(x => x.Key).ToArray(),
                        stageChanged: stage => Dispatcher.Invoke(() => _hce600Stages?.SetActiveStage(stage)),
                        stageSkipped: stage => Dispatcher.Invoke(() => _hce600Stages?.SkipStage(stage)),
                        stageFailed: (stage, error) => Dispatcher.Invoke(() => _hce600Stages?.FailActiveStage(stage, error))));
                    RefreshReadyPlyProducts();
                    TxtResumeStatus.Text = "Pooled выбранные блоки обработаны; проверка и отчёт завершены.";
                    TxtInventory.AppendText("HCE600 POOLED SELECTED-BLOCK RUN" + Environment.NewLine +
                        pooledReport + Environment.NewLine);
                    TxtInventory.ScrollToEnd();
                    return;
                }
                batchResults = await Task.Run(() => Hce600SelectedBlockRunner.RunSelectedBlocksAsync(
                    _resumeInspection!, _resumeQueue, _resumeOutputRoot, threads,
                    CancellationToken.None, progress));
                var results = batchResults;
                int completed = results.Count(x => x.Status == "Completed");
                int skipped = results.Count(x => x.Status == "SkippedReady");
                int review = results.Count(x => x.Status == "NeedsReview");
                int failed = results.Count(x => x.Status == "Failed");
                string reportPath = results.FirstOrDefault()?.ReportPath ?? string.Empty;
                TxtResumeStatus.Text = $"Пакет завершён: готово {completed}, пропущено {skipped}, review {review}, ошибок {failed}.";
                TxtInventory.AppendText("HCE600 SELECTED-BLOCK BATCH SUMMARY" + Environment.NewLine +
                    (string.IsNullOrWhiteSpace(reportPath) ? string.Empty : "JSON report: " + reportPath + Environment.NewLine));
                foreach (var item in results)
                    TxtInventory.AppendText($"{item.BlockKey}: {item.Status switch { "SkippedReady" => "Готов (пропущен)", "Completed" => "Готов", "NeedsReview" => "Требуется проверка", "Failed" => "Ошибка", "Cancelled" => "Отменён", _ => item.Status }} — {item.Message}" + Environment.NewLine);
                TxtInventory.ScrollToEnd();
            }
            catch (Exception ex)
            {
                TxtResumeStatus.Text = "Пакетный запуск остановлен: " + ex.Message;
                TxtInventory.AppendText(ex + Environment.NewLine);
            }
            finally
            {
                _isAnalyzing = false;
                RefreshResumeGuardStatuses(batchResults);
                BtnInspectResumeBlocks.IsEnabled = !string.IsNullOrWhiteSpace(_selectedRoot) && Directory.Exists(_selectedRoot);
                BtnChooseFolder.IsEnabled = true;
                UpdateResumeBlockSelection();
            }
        }

        private void RefreshResumeGuardStatuses(
            IReadOnlyList<Hce600SelectedBlockRunner.BatchItemResult>? results = null)
        {
            if (_resumeQueue == null || string.IsNullOrWhiteSpace(_resumeOutputRoot)) return;
            if (_resumeIsPooled)
            {
                try
                {
                    string? selectedKey = (LstResumeBlocks.SelectedItem as Hce600QueueBlockState)?.Key;
                    var checkedKeys = _resumeQueue.Blocks.Where(x => x.Selected)
                        .Select(x => x.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var pooled = Hce600PooledResumeInspection.Inspect(_resumeOutputRoot);
                    foreach (var block in pooled.Queue.Blocks)
                        block.Selected = checkedKeys.Contains(block.Key);
                    _resumeQueue = pooled.Queue;
                    LstResumeBlocks.ItemsSource = null;
                    LstResumeBlocks.ItemsSource = pooled.Queue.Blocks;
                    if (!string.IsNullOrWhiteSpace(selectedKey))
                        LstResumeBlocks.SelectedItem = pooled.Queue.Blocks.FirstOrDefault(x =>
                            string.Equals(x.Key, selectedKey, StringComparison.OrdinalIgnoreCase));
                    return;
                }
                catch (Exception ex)
                {
                    TxtResumeStatus.Text = "Не удалось обновить pooled inventory: " + ex.Message;
                    return;
                }
            }
            var resultByKey = results?.GroupBy(x => x.BlockKey, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
            foreach (var block in _resumeQueue.Blocks)
            {
                if (resultByKey != null && resultByKey.TryGetValue(block.Key, out var item) &&
                    item.Status == "Failed")
                {
                    block.ResumeGuardLabel = "[ОШИБКА]";
                    block.DisplayStatus = block.ResumeGuardLabel;
                    block.ResumeGuardReason = item.Message;
                    continue;
                }
                if (resultByKey != null && resultByKey.TryGetValue(block.Key, out item) &&
                    item.Status == "Cancelled")
                {
                    block.ResumeGuardLabel = "[ОЖИДАЕТ]";
                    block.DisplayStatus = block.ResumeGuardLabel;
                    block.ResumeGuardReason = item.Message;
                    continue;
                }
                var guard = Hce600SelectedBlockRunner.EvaluateResumeGuard(_resumeOutputRoot, block);
                block.ResumeGuardLabel = guard.Label;
                block.DisplayStatus = guard.Label;
                block.ResumeGuardReason = guard.Message;
            }
            LstResumeBlocks.Items.Refresh();
        }

        private void BtnChooseFolder_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFolderDialog
            {
                Title = "Выберите корневую папку экспортированного проекта LandStar / i30VR",
                Multiselect = false
            };

            if (dialog.ShowDialog(this) != true)
                return;

            _selectedRoot = dialog.FolderName;
            _resumeInspection = null;
            _resumeQueue = null;
            _resumeOutputRoot = null;
            _resumeIsPooled = false;
            LstResumeBlocks.ItemsSource = null;
            BtnInspectResumeBlocks.IsEnabled = true;
            BtnRunSelectedResumeBlocks.IsEnabled = false;
            BtnGeoreferenceExistingDenseBlock.IsEnabled = false;
            BtnAssembleHce600UnifiedScene.IsEnabled = false;
            TxtSelectedFolder.Text = _selectedRoot;
            BtnAnalyze.IsEnabled = !string.IsNullOrWhiteSpace(_selectedRoot) && Directory.Exists(_selectedRoot);
            BtnRunHce600.IsEnabled = BtnAnalyze.IsEnabled;
            BtnInspectDatabases.IsEnabled = BtnAnalyze.IsEnabled;
            BtnInspectImageTask.IsEnabled = BtnInspectDatabases.IsEnabled;
            BtnPrepareModelCapture.IsEnabled = BtnAnalyze.IsEnabled;
            BtnInspectVideos.IsEnabled = BtnInspectImageTask.IsEnabled;
            BtnInspectTables.IsEnabled = BtnInspectVideos.IsEnabled;
            BtnExtractFrames.IsEnabled = BtnInspectTables.IsEnabled;
            BtnManifest.IsEnabled = BtnAnalyze.IsEnabled;
            BtnCopyAll.IsEnabled = BtnAnalyze.IsEnabled;
            TxtScanStatus.Text = string.IsNullOrWhiteSpace(TxtInventory.Text)
                ? "Папка выбрана. Нажмите «НАЧАТЬ АВТОМАТИЧЕСКУЮ ОБРАБОТКУ» — программа сама проверит данные и начнёт расчёт."
                : "Папка выбрана. Предыдущие результаты сохранены; запуск продолжит работу по готовым контрольным точкам.";
        }

        private async void BtnAnalyze_Click(object sender, RoutedEventArgs e)
        {
            if (_isAnalyzing || string.IsNullOrWhiteSpace(_selectedRoot) || !Directory.Exists(_selectedRoot))
                return;

            _isAnalyzing = true;
            BtnAnalyze.IsEnabled = false;
            BtnInspectDatabases.IsEnabled = false;
            BtnInspectImageTask.IsEnabled = BtnInspectDatabases.IsEnabled;
            BtnInspectVideos.IsEnabled = BtnInspectImageTask.IsEnabled;
            BtnInspectTables.IsEnabled = BtnInspectVideos.IsEnabled;
            BtnExtractFrames.IsEnabled = BtnInspectTables.IsEnabled;
            BtnChooseFolder.IsEnabled = false;
            BtnManifest.IsEnabled = false;
            BtnCopyAll.IsEnabled = false;
            TxtScanStatus.Text = "Проверяю выбранную папку…";
            try
            {
                string report = await Task.Run(() => BuildInventory(_selectedRoot));
                TxtInventory.Text = report;
                TxtScanStatus.Text = "Инвентаризация завершена. Исходные файлы не изменялись.";
            }
            catch (Exception ex)
            {
                TxtScanStatus.Text = "Ошибка инвентаризации: " + ex.Message;
            }
            finally
            {
                _isAnalyzing = false;
                BtnAnalyze.IsEnabled = !string.IsNullOrWhiteSpace(_selectedRoot) && Directory.Exists(_selectedRoot);
                BtnInspectDatabases.IsEnabled = BtnAnalyze.IsEnabled;
            BtnInspectImageTask.IsEnabled = BtnInspectDatabases.IsEnabled;
            BtnInspectVideos.IsEnabled = BtnInspectImageTask.IsEnabled;
            BtnInspectTables.IsEnabled = BtnInspectVideos.IsEnabled;
            BtnExtractFrames.IsEnabled = BtnInspectTables.IsEnabled;
                BtnManifest.IsEnabled = BtnAnalyze.IsEnabled;
                BtnCopyAll.IsEnabled = BtnAnalyze.IsEnabled;
                BtnChooseFolder.IsEnabled = true;
            }
        }

        private async void BtnInspectDatabases_Click(object sender, RoutedEventArgs e)
        {
            if (_isAnalyzing || string.IsNullOrWhiteSpace(_selectedRoot) || !Directory.Exists(_selectedRoot))
                return;

            _isAnalyzing = true;
            BtnAnalyze.IsEnabled = false;
            BtnInspectDatabases.IsEnabled = false;
            BtnInspectImageTask.IsEnabled = BtnInspectDatabases.IsEnabled;
            BtnInspectVideos.IsEnabled = BtnInspectImageTask.IsEnabled;
            BtnInspectTables.IsEnabled = BtnInspectVideos.IsEnabled;
            BtnExtractFrames.IsEnabled = BtnInspectTables.IsEnabled;
            BtnManifest.IsEnabled = false;
            BtnCopyAll.IsEnabled = false;
            BtnChooseFolder.IsEnabled = false;
            TxtScanStatus.Text = "Ищу SQLite-базы в выбранной выгрузке и читаю только схему таблиц…";
            try
            {
                var inspection = await Task.Run(() => FieldDatabaseInspector.InspectFolder(_selectedRoot));
                var report = new StringBuilder();
                report.AppendLine("READ-ONLY ИССЛЕДОВАНИЕ БАЗ ПОЛЕВОГО ПРОЕКТА");
                report.AppendLine($"Папка: {inspection.RootDirectory}");
                report.AppendLine($"Открыто SQLite-баз: {inspection.OpenedDatabases:N0}");
                report.AppendLine($"Таблиц: {inspection.TotalTables:N0}; представлений: {inspection.TotalViews:N0}");
                report.AppendLine($"Ошибок обхода: {inspection.Warnings.Count:N0}");
                report.AppendLine();

                if (inspection.Files.Count == 0)
                    report.AppendLine("Файлы с SQLite-сигнатурой или типичными расширениями БД не найдены.");

                foreach (var file in inspection.Files)
                {
                    report.AppendLine($"{(file.LooksLikeDatabase ? "[SQLITE]" : "[КАНДИДАТ]")} {file.RelativePath} — {file.FileSizeBytes:N0} байт");
                    if (!string.IsNullOrWhiteSpace(file.Error))
                        report.AppendLine("    " + file.Error);
                    foreach (var table in file.Tables)
                    {
                        report.AppendLine($"    {table.ObjectType}: {table.Name}");
                        foreach (var column in table.Columns)
                        {
                            string flags = column.PrimaryKeyOrder > 0 ? $" PK#{column.PrimaryKeyOrder}" : string.Empty;
                            if (column.NotNull) flags += " NOT NULL";
                            if (!string.IsNullOrWhiteSpace(column.DefaultValue)) flags += " DEFAULT=" + column.DefaultValue;
                            report.AppendLine($"        {column.Name} : {column.DeclaredType}{flags}");
                        }
                    }
                }
                if (inspection.Warnings.Count > 0)
                {
                    report.AppendLine();
                    report.AppendLine("ПРЕДУПРЕЖДЕНИЯ:");
                    foreach (string warning in inspection.Warnings)
                        report.AppendLine(warning);
                }

                TxtInventory.Text = report.ToString();
                TxtScanStatus.Text = "Исследование завершено. Базы открывались только для чтения; строки таблиц и BLOB-файлы не загружались.";
            }
            catch (Exception ex)
            {
                TxtScanStatus.Text = "Не удалось исследовать базы полевого проекта: " + ex.Message;
            }
            finally
            {
                _isAnalyzing = false;
                BtnAnalyze.IsEnabled = !string.IsNullOrWhiteSpace(_selectedRoot) && Directory.Exists(_selectedRoot);
                BtnInspectDatabases.IsEnabled = BtnAnalyze.IsEnabled;
            BtnInspectImageTask.IsEnabled = BtnInspectDatabases.IsEnabled;
            BtnInspectVideos.IsEnabled = BtnInspectImageTask.IsEnabled;
            BtnInspectTables.IsEnabled = BtnInspectVideos.IsEnabled;
            BtnExtractFrames.IsEnabled = BtnInspectTables.IsEnabled;
                BtnManifest.IsEnabled = BtnAnalyze.IsEnabled;
                BtnCopyAll.IsEnabled = BtnAnalyze.IsEnabled;
                BtnChooseFolder.IsEnabled = true;
            }
        }



        private async void BtnOneTaskCoordinates_Click(object sender, RoutedEventArgs e)
        {
            if (_isAnalyzing) return;

            var dialog = new OpenFolderDialog
            {
                Title = "Выберите папку одной задачи HCE600 (одна папка ImageTask)"
            };
            if (dialog.ShowDialog(this) != true) return;

            string taskDirectory = Path.GetFullPath(dialog.FolderName);
            string poseFile = Path.Combine(taskDirectory, "posFile_NE.txt");
            if (!File.Exists(poseFile))
            {
                MessageBox.Show("В выбранной задаче не найден posFile_NE.txt. Выберите именно папку одной задачи ImageTask.",
                    "Координаты E/N/H", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _isAnalyzing = true;
            BtnChooseFolder.IsEnabled = false;
            BtnOneTaskCoordinates.IsEnabled = false;
            try
            {
                TxtScanStatus.Text = "Сопоставляю кадры одной задачи с локальными координатами E/N/H…";
                string[] imageExtensions = { ".jpg", ".jpeg", ".png", ".tif", ".tiff", ".bmp" };
                string[] images = Directory.EnumerateFiles(taskDirectory, "*", SearchOption.AllDirectories)
                    .Where(path => imageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                    .ToArray();

                string imageTaskRoot = Directory.GetParent(taskDirectory)?.FullName
                    ?? throw new InvalidOperationException("Не удалось определить корень ImageTask.");
                string exportRoot = Directory.GetParent(imageTaskRoot)?.FullName
                    ?? throw new InvalidOperationException("Не удалось определить корень исходной выгрузки.");
                string outputParent = Directory.GetParent(exportRoot)?.FullName
                    ?? throw new InvalidOperationException("Не удалось определить каталог вне исходной выгрузки.");
                string outputDirectory = Path.Combine(outputParent,
                    new DirectoryInfo(exportRoot).Name + "_ExpertNormCAD_Results", "HCE600_Coordinates",
                    new DirectoryInfo(taskDirectory).Name);
                string outputCsv = Path.Combine(outputDirectory, "HCE600_FrameCoordinates_ENH.csv");
                var result = await Task.Run(() =>
                    Hce600LocalNeIndex.Build(taskDirectory, images, outputCsv));

                var source = FieldPosNeFileParser.Parse(await File.ReadAllTextAsync(poseFile));
                int heightRows = source.Records.Count(row => row.Elevation.HasValue);
                int completeRows = source.Records.Count(row =>
                    row.Easting.HasValue && row.Northing.HasValue && row.Elevation.HasValue);
                var preview = new StringBuilder();
                preview.AppendLine("ОДНА ЗАДАЧА HCE600 — ЛОКАЛЬНЫЕ КООРДИНАТЫ КАДРОВ");
                preview.AppendLine("Плановые координаты и высота взяты напрямую из posFile_NE.txt; WGS84 не используется.");
                preview.AppendLine($"Кадров найдено: {images.Length}; сопоставлено: {result.ImagesMatched}; неоднозначных: {result.ImagesAmbiguous}; строк без пары: {result.ImagesMissing}.");
                preview.AppendLine($"Строк с H: {heightRows}; полных E/N/H: {completeRows}.");
                preview.AppendLine("Первые строки результата (E, N, H):");
                preview.AppendLine("Кадр | E_local | N_local | H_local");
                foreach (var row in source.Records.Where(row => !string.IsNullOrWhiteSpace(row.ImageName))
                    .Take(25))
                {
                    preview.AppendLine($"{Path.GetFileName(row.ImageName)} | " +
                        $"{row.Easting?.ToString("F3", CultureInfo.InvariantCulture) ?? "—"} | " +
                        $"{row.Northing?.ToString("F3", CultureInfo.InvariantCulture) ?? "—"} | " +
                        $"{row.Elevation?.ToString("F3", CultureInfo.InvariantCulture) ?? "—"}");
                }
                preview.AppendLine();
                preview.AppendLine("CSV: " + outputCsv);
                foreach (string warning in result.Warnings) preview.AppendLine("Проверка: " + warning);
                TxtInventory.Text = preview.ToString();
                TxtScanStatus.Text = result.ImagesMatched > 0 && completeRows > 0
                    ? "Координаты одной задачи прочитаны и сопоставлены. E/N/H сохранены в локальной системе."
                    : "Файл создан, но полное сопоставление E/N/H требует проверки исходных строк.";
                TxtInventory.ScrollToHome();
            }
            catch (Exception ex)
            {
                TxtScanStatus.Text = "Не удалось подготовить координаты одной задачи: " + ex.Message;
                TxtInventory.Text = ex.ToString();
            }
            finally
            {
                _hce600Stages?.Complete();
                _isAnalyzing = false;
                BtnChooseFolder.IsEnabled = true;
                BtnOneTaskCoordinates.IsEnabled = true;
            }
        }

        private async void BtnRunSingleHceBlock_Click(object sender, RoutedEventArgs e)
        {
            if (_isAnalyzing) return;

            var dialog = new OpenFolderDialog
            {
                Title = "Выберите папку одной задачи HCE600 (одна папка ImageTask)"
            };
            if (dialog.ShowDialog(this) != true) return;

            string taskDirectory = Path.GetFullPath(dialog.FolderName);
            if (!File.Exists(Path.Combine(taskDirectory, "posFile_NE.txt")))
            {
                MessageBox.Show("В выбранной папке не найден posFile_NE.txt. Выберите папку конкретной задачи ImageTask.",
                    "Один блок HCE600", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            string imageTaskRoot = Directory.GetParent(taskDirectory)?.FullName
                ?? throw new InvalidOperationException("Не удалось определить корень ImageTask.");
            string exportRoot = Directory.GetParent(imageTaskRoot)?.FullName
                ?? throw new InvalidOperationException("Не удалось определить корень исходной выгрузки.");
            string outputParent = Directory.GetParent(exportRoot)?.FullName
                ?? throw new InvalidOperationException("Не удалось определить каталог вне исходной выгрузки.");
            string taskName = new DirectoryInfo(taskDirectory).Name;
            string output = Path.Combine(outputParent,
                new DirectoryInfo(exportRoot).Name + "_ExpertNormCAD_Results", "HCE600_OneBlock", taskName);
            _isAnalyzing = true;
            _hce600StopAfterCurrentBlock = true;
            BtnChooseFolder.IsEnabled = false;
            BtnOneTaskCoordinates.IsEnabled = false;
            BtnRunSingleHceBlock.IsEnabled = false;
            BtnStitchHceBlocks.IsEnabled = false;
            BtnStopHce600.IsEnabled = false;
            PrgHce600.Minimum = 0;
            PrgHce600.Maximum = 1;
            PrgHce600.Value = 0;
            TxtHce600Progress.Text = "Один блок: подготовка выбранной задачи…";
            TxtInventory.Clear();
            try
            {
                IProgress<string> progress = new Progress<string>(message =>
                {
                    if (message.StartsWith("[РЕСУРСЫ] ", StringComparison.Ordinal))
                    {
                        TxtResourceStatus.Text = message.Substring("[РЕСУРСЫ] ".Length);
                        return;
                    }
                    UpdateHce600Progress(message);
                    TryAutoAttachHce600Dsm(message);
                    RefreshReadyPlyProducts();
                    TxtScanStatus.Text = message;
                    TxtInventory.AppendText(message + Environment.NewLine);
                    TxtInventory.ScrollToEnd();
                });
                int threads = GetHce600WorkerThreads();
                // Run the complete HCE600 pipeline away from the WPF dispatcher.
                // Progress callbacks still return to the UI through Progress<string>.
                string report = await Task.Run(() => Hce600BlockStitchEngine.RunAsync(taskDirectory, output,
                    blockSize: 200, overlap: 30, matcherOverlap: 4, maxFeatures: 2500, threads: threads, CancellationToken.None, progress,
                    () => true, stageChanged: stage => Dispatcher.Invoke(() => _hce600Stages?.SetActiveStage(stage)),
                    stageSkipped: stage => Dispatcher.Invoke(() => _hce600Stages?.SkipStage(stage)),
                    stageFailed: (stage, error) => Dispatcher.Invoke(() => _hce600Stages?.FailActiveStage(stage, error))), CancellationToken.None);
                string[] extensions = { ".jpg", ".jpeg", ".png", ".tif", ".tiff", ".bmp" };
                string[] images = Directory.EnumerateFiles(taskDirectory, "*", SearchOption.AllDirectories)
                    .Where(path => extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                    .ToArray();
                string coordinateCsv = Path.Combine(output, "HCE600_FrameCoordinates_ENH.csv");
                var coordinates = Hce600LocalNeIndex.Build(taskDirectory, images, coordinateCsv);
                TxtInventory.AppendText(Environment.NewLine + report + Environment.NewLine);
                TxtInventory.AppendText($"Локальные координаты кадров: сопоставлено {coordinates.ImagesMatched}; неоднозначно {coordinates.ImagesAmbiguous}; пропущено {coordinates.ImagesMissing}." + Environment.NewLine);
                TxtInventory.AppendText("Таблица E/N/H: " + coordinateCsv + Environment.NewLine);
                AppendGroundPointDiscovery(taskDirectory);
                bool stoppedAfterBlock = report.Contains("ОЧЕРЕДЬ ОСТАНОВЛЕНА ПО ЗАПРОСУ ВЛАДЕЛЬЦА",
                    StringComparison.Ordinal);
                TxtScanStatus.Text = stoppedAfterBlock
                    ? "Один блок завершён и сохранён. Остальные блоки этой задачи и другие задачи не запускались."
                    : "Обработка выбранной задачи завершена. Проверяйте состав результатов и QA.";
                TxtInventory.ScrollToEnd();
            }
            catch (Exception ex)
            {
                _hce600Stages?.FailActiveStage(ex.Message);
                TxtScanStatus.Text = "Ошибка обработки одного блока: " + ex.Message;
                TxtInventory.AppendText(Environment.NewLine + ex);
            }
            finally
            {
                _isAnalyzing = false;
                BtnChooseFolder.IsEnabled = true;
                BtnOneTaskCoordinates.IsEnabled = true;
                BtnRunSingleHceBlock.IsEnabled = true;
                BtnStitchHceBlocks.IsEnabled = true;
            }
        }

        private async void BtnStitchHceBlocks_Click(object sender, RoutedEventArgs e)
        {
            if (_isAnalyzing || string.IsNullOrWhiteSpace(_selectedRoot) || !Directory.Exists(_selectedRoot))
            {
                TxtScanStatus.Text = "Сначала выберите корневую папку выгрузки HCE600.";
                return;
            }

            string fullRoot = Path.GetFullPath(_selectedRoot);
            bool pooledMode = ChkUsePooledHce600.IsChecked == true;
            string output = pooledMode
                ? GetHce600PooledOutputRoot()
                : GetHce600StitchOutputRoot();
            bool resumePooled = pooledMode && File.Exists(Hce600PooledManifestStore.GetPath(output));

            _isAnalyzing = true;
            _hce600StopAfterCurrentBlock = false;
            BtnChooseFolder.IsEnabled = false;
            BtnRunHce600.IsEnabled = false;
            BtnStitchHceBlocks.IsEnabled = false;
            BtnStopHce600.IsEnabled = true;
            PrgHce600.Minimum = 0;
            PrgHce600.Maximum = 1;
            PrgHce600.Value = 0;
            TxtHce600Progress.Text = "Прогресс очереди: подсчёт задач и блоков…";
            TxtScanStatus.Text = "Проверяю состав задач, ресурсы компьютера и план блоков…";
            try
            {
                TxtInventory.Clear();

                // In pooled resume mode, load the saved manifest and its block workspaces
                // before starting any expensive intake, matching, Mapper or OpenMVS work.
                // Inspection is read-only and runs off the WPF dispatcher.
                if (pooledMode && resumePooled)
                {
                    TxtHce600Progress.Text = "Pooled: чтение manifest и состояний POOLED_BLOCKS…";
                    IProgress<string> pooledInspectionProgress =
                        new Progress<string>(message => TxtScanStatus.Text = message);
                    var pooledPreflight = await Task.Run(() =>
                        Hce600PooledResumeInspection.Inspect(output,
                            message => pooledInspectionProgress.Report(message)), CancellationToken.None);
                    _resumeInspection = null;
                    _resumeIsPooled = true;
                    _resumeQueue = pooledPreflight.Queue;
                    _resumeOutputRoot = output;
                    LstResumeBlocks.ItemsSource = null;
                    LstResumeBlocks.ItemsSource = pooledPreflight.Queue.Blocks;
                    UpdateResumeBlockSelection();
                    TxtResumeStatus.Text = $"Pooled preflight загружен до расчётов: блоков {pooledPreflight.Queue.Blocks.Count}; COLMAP {pooledPreflight.ColmapReady}; OpenMVS {pooledPreflight.OpenMvsReady}; dense {pooledPreflight.DenseReady}; QA {pooledPreflight.GeoreferenceReady}.";
                    TxtInventory.AppendText("POOLED AUTO-PREFLIGHT — READ ONLY" + Environment.NewLine +
                        $"Blocks={pooledPreflight.Queue.Blocks.Count}; COLMAP={pooledPreflight.ColmapReady}; OpenMVS={pooledPreflight.OpenMvsReady}; dense={pooledPreflight.DenseReady}; georeference QA={pooledPreflight.GeoreferenceReady}" + Environment.NewLine +
                        "Manifest и POOLED_BLOCKS/workspaces прочитаны до запуска расчётов; идентификаторы блоков сохранены." + Environment.NewLine);
                }
                else if (!pooledMode)
                {
                    _resumeInspection = null;
                    _resumeQueue = null;
                    _resumeOutputRoot = null;
                    _resumeIsPooled = false;
                    LstResumeBlocks.ItemsSource = null;
                }

                IProgress<string> progress = new Progress<string>(message =>
                {
                    if (message.StartsWith("[РЕСУРСЫ] ", StringComparison.Ordinal))
                    {
                        TxtResourceStatus.Text = message.Substring("[РЕСУРСЫ] ".Length);
                        return;
                    }
                    UpdateHce600Progress(message);
                    TryAutoAttachHce600Dsm(message);
                    RefreshReadyPlyProducts();
                    TxtScanStatus.Text = message;
                    TxtInventory.AppendText(message + Environment.NewLine);
                    TxtInventory.ScrollToEnd();
                });
                int threads = GetHce600WorkerThreads();
                // Parsing, filtering, georeferencing and raster generation are synchronous
                // CPU/I/O stages; keep the whole queue off the UI thread so other tabs remain usable.
                var pooledOptions = pooledMode ? new Hce600PooledBlockPlanner.Options(
                    TargetBlockSize: 475, OverlapFraction: 0.25, HeightLayerMeters: 3.0) : null;
                _resumeOutputRoot = output;
                RefreshReadyPlyProducts();
                string report = await Task.Run(() => Hce600BlockStitchEngine.RunAsync(fullRoot, output,
                    blockSize: 200, overlap: 30, matcherOverlap: 4, maxFeatures: 2500, threads: threads, CancellationToken.None, progress,
                    () => _hce600StopAfterCurrentBlock, resumeOnly: resumePooled,
                    pooledMode: pooledMode, pooledOptions: pooledOptions,
                    denseResolutionLevel: AppSettingsManager.Current.Hce600DenseResolutionLevel,
                    useSpatialSequenceMatching: AppSettingsManager.Current.Hce600UseSpatialSequenceMatching,
                    stageChanged: stage => Dispatcher.Invoke(() => _hce600Stages?.SetActiveStage(stage)),
                    stageSkipped: stage => Dispatcher.Invoke(() => _hce600Stages?.SkipStage(stage)),
                    stageFailed: (stage, error) => Dispatcher.Invoke(() => _hce600Stages?.FailActiveStage(stage, error))), CancellationToken.None);
                RefreshReadyPlyProducts();
                TxtInventory.Text = report;
                AppendGroundPointDiscovery(fullRoot);
                bool stoppedAtBoundary = report.Contains("ОЧЕРЕДЬ ОСТАНОВЛЕНА ПО ЗАПРОСУ ВЛАДЕЛЬЦА", StringComparison.Ordinal);
                TxtScanStatus.Text = stoppedAtBoundary
                    ? "Очередь остановлена после завершения блока. Готовые блоки сохранены; для продолжения снова запустите обработку."
                    : "Блочная реконструкция завершена. Результаты сохранены: " + output +
                      ". Важно: облака блоков пока не являются окончательно геопривязанной моделью.";
                if (stoppedAtBoundary) TxtHce600Progress.Text += " · остановлено по команде";
            }
            catch (Exception ex)
            {
                _hce600Stages?.FailActiveStage(ex.Message);
                TxtScanStatus.Text = "Обработка остановлена с ошибкой: " + ex.Message;
                TxtInventory.Text = "Результаты/журналы могут находиться здесь: " + output +
                    Environment.NewLine + ex;
            }
            finally
            {
                _isAnalyzing = false;
                BtnStopHce600.IsEnabled = false;
                BtnStopHce600.Content = "ОСТАНОВИТЬ ПОСЛЕ ТЕКУЩЕГО БЛОКА";
                BtnChooseFolder.IsEnabled = true;
                BtnRunHce600.IsEnabled = !string.IsNullOrWhiteSpace(_selectedRoot) && Directory.Exists(_selectedRoot);
                BtnStitchHceBlocks.IsEnabled = true;
                BtnPrepareModelCapture.IsEnabled = !string.IsNullOrWhiteSpace(_selectedRoot) && Directory.Exists(_selectedRoot);
                BtnAnalyze.IsEnabled = BtnPrepareModelCapture.IsEnabled;
            }
        }

        private void BtnStopHce600_Click(object sender, RoutedEventArgs e)
        {
            if (!_isAnalyzing) return;
            _hce600StopAfterCurrentBlock = true;
            BtnStopHce600.IsEnabled = false;
            BtnStopHce600.Content = "ОСТАНОВКА ЗАПРОШЕНА";
            TxtScanStatus.Text = "Запрошена остановка. Программа завершит текущий блок, сохранит его контрольную точку и остановит очередь.";
        }

        private void UpdateHce600Progress(string message)
        {
            _hce600Stages?.Report(message);
            if (message.StartsWith("Очередь завершена:", StringComparison.OrdinalIgnoreCase) ||
                message.StartsWith("Pooled processing finished:", StringComparison.OrdinalIgnoreCase))
                _hce600Stages?.Complete();
            if (message.StartsWith("План готов:", StringComparison.Ordinal))
            {
                string? blockPart = message.Split(',').FirstOrDefault(s => s.Contains("блоков", StringComparison.Ordinal));
                if (blockPart != null)
                {
                    string digits = new string(blockPart.Where(char.IsDigit).ToArray());
                    if (int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int plannedTotal) && plannedTotal > 0)
                    {
                        PrgHce600.Maximum = plannedTotal;
                        PrgHce600.Value = 0;
                        TxtHce600Progress.Text = $"Прогресс очереди: 0 из {plannedTotal} блоков (0%)";
                    }
                }
            }

            string? fraction = null;
            if (message.StartsWith("Готово блоков: ", StringComparison.Ordinal))
                fraction = message.Substring("Готово блоков: ".Length).Split(' ')[0];
            else if (message.StartsWith("Очередь завершена: готово ", StringComparison.Ordinal))
                fraction = message.Substring("Очередь завершена: готово ".Length).Split(' ')[0];

            if (message.StartsWith("Блок ", StringComparison.Ordinal))
            {
                TxtHce600Progress.Text = message;
                if (fraction == null) return;
            }
            if (fraction == null) return;
            string[] parts = fraction.Split('/');
            if (parts.Length != 2 ||
                !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int done) ||
                !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int total) ||
                total <= 0) return;

            PrgHce600.Maximum = total;
            PrgHce600.Value = Math.Clamp(done, 0, total);
            double percent = 100.0 * done / total;
            TxtHce600Progress.Text = $"Прогресс очереди: {done} из {total} блоков ({percent:F1}%)";
        }

        private async void BtnPrepareModelCapture_Click(object sender, RoutedEventArgs e)
        {
            if (_isAnalyzing || string.IsNullOrWhiteSpace(_selectedRoot) || !Directory.Exists(_selectedRoot))
                return;

            var dialog = new SaveFileDialog
            {
                Title = "Сохранить паспорт ModelCapture для анализа",
                Filter = "JSON отчёт|*.json",
                FileName = "ModelCapture-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            };
            if (dialog.ShowDialog(this) != true) return;

            _isAnalyzing = true;
            BtnAnalyze.IsEnabled = false;
            BtnInspectImageTask.IsEnabled = false;
            BtnPrepareModelCapture.IsEnabled = false;
            BtnChooseFolder.IsEnabled = false;
            TxtScanStatus.Text = "Читаю структуру ImageTask, перечень фотографий и текстовые sidecar. Исходники не изменяются…";
            try
            {
                var report = await Task.Run(() => LandStarModelCaptureIntakeEngine.Inspect(_selectedRoot));
                var options = new JsonSerializerOptions { WriteIndented = true };
                await File.WriteAllTextAsync(dialog.FileName,
                    JsonSerializer.Serialize(report, options), new UTF8Encoding(false));

                var summary = new StringBuilder();
                summary.AppendLine("LANDSTAR MODELCAPTURE — ПАСПОРТ ВХОДНЫХ ДАННЫХ");
                summary.AppendLine($"Папка: {report.RootDirectory}");
                summary.AppendLine($"Файлов: {report.TotalFiles:N0}; фото: {report.TotalImageFiles:N0}; объём: {report.TotalBytes / 1024d / 1024d:N1} МБ");
                summary.AppendLine($"Обнаружено задач ImageTask: {report.Tasks.Count:N0}");
                summary.AppendLine();
                foreach (var task in report.Tasks)
                {
                    summary.AppendLine($"{task.TaskName} | {task.ImageCount:N0} фото | {task.TotalBytes / 1024d / 1024d:N1} МБ");
                    summary.AppendLine($"  Контекст задачи: Base={task.BaseId}; Shift={task.CoordinateShiftId}; Mode={task.WorkMode}; Compute={task.ComputeWay}");
                    summary.AppendLine($"  Камера: SN={task.CameraSerialNumber}; {task.CameraWidth}×{task.CameraHeight}; fx/fy={task.CameraFx}/{task.CameraFy}; cx/cy={task.CameraCx}/{task.CameraCy}");
                    summary.AppendLine($"  posFile WGS84: строк={task.GeographicPoseRows}; фото сопоставлено={task.GeographicPoseImageMatches}; нет фото={task.GeographicPoseImagesMissing}; неоднозначно={task.GeographicPoseImagesAmbiguous}");
                    summary.AppendLine($"  posFile_NE local: строк={task.LocalPoseRows}; фото сопоставлено={task.LocalPoseImageMatches}; нет фото={task.LocalPoseImagesMissing}; неоднозначно={task.LocalPoseImagesAmbiguous}");
                    if (!string.IsNullOrWhiteSpace(task.PrecisionCoefficientRaw))
                        summary.AppendLine($"  precisionCoefficient (raw): {task.PrecisionCoefficientRaw}");
                    foreach (string warning in task.Warnings.Concat(task.GeographicPoseWarnings).Concat(task.LocalPoseWarnings))
                        summary.AppendLine("  ПРЕДУПРЕЖДЕНИЕ: " + warning);
                    foreach (var sidecar in task.Sidecars)
                        summary.AppendLine($"  [{sidecar.FileName}] {sidecar.RelativePath} ({sidecar.SizeBytes:N0} байт)");
                }
                summary.AppendLine();
                summary.AppendLine($"Общие sidecar проекта: {report.ProjectSidecars.Count:N0}");
                foreach (var sidecar in report.ProjectSidecars)
                    summary.AppendLine($"  [{sidecar.FileName}] {sidecar.RelativePath}");
                summary.AppendLine($"Пропущено reparse-point каталогов: {report.SkippedReparseDirectories.Count:N0}");
                summary.AppendLine($"Предупреждений обхода: {report.Warnings.Count:N0}");
                summary.AppendLine();
                summary.AppendLine("Сырые первые строки camera.txt / task_info.txt / precisionCoefficient.txt / posFile*.txt сохранены в JSON, чтобы проверить реальный формат без догадок.");
                summary.AppendLine("Это подготовительный паспорт, не запуск COLMAP и не реконструкция.");
                summary.AppendLine($"Отчёт: {dialog.FileName}");
                TxtInventory.Text = summary.ToString();
                TxtScanStatus.Text = report.Tasks.Count == 0
                    ? "Папки ImageTask не обнаружены. Проверьте выбранный корень."
                    : $"Паспорт ModelCapture сохранён. Найдено задач: {report.Tasks.Count}; фото: {report.TotalImageFiles}.";
            }
            catch (Exception ex)
            {
                TxtScanStatus.Text = "Не удалось сформировать паспорт ModelCapture: " + ex.Message;
            }
            finally
            {
                _isAnalyzing = false;
                BtnAnalyze.IsEnabled = !string.IsNullOrWhiteSpace(_selectedRoot) && Directory.Exists(_selectedRoot);
                BtnInspectImageTask.IsEnabled = BtnAnalyze.IsEnabled;
                BtnPrepareModelCapture.IsEnabled = BtnAnalyze.IsEnabled;
                BtnChooseFolder.IsEnabled = true;
            }
        }

        private async void BtnInspectImageTask_Click(object sender, RoutedEventArgs e)
        {
            if (_isAnalyzing || string.IsNullOrWhiteSpace(_selectedRoot) || !Directory.Exists(_selectedRoot))
                return;

            _isAnalyzing = true;
            BtnAnalyze.IsEnabled = false;
            BtnInspectDatabases.IsEnabled = false;
            BtnInspectImageTask.IsEnabled = false;
            BtnInspectVideos.IsEnabled = BtnInspectImageTask.IsEnabled;
            BtnInspectTables.IsEnabled = BtnInspectVideos.IsEnabled;
            BtnExtractFrames.IsEnabled = BtnInspectTables.IsEnabled;
            BtnManifest.IsEnabled = false;
            BtnCopyAll.IsEnabled = false;
            BtnChooseFolder.IsEnabled = false;
            TxtScanStatus.Text = "Ищу ImageTask и читаю posFile.txt / posFile_NE.txt без изменения исходников…";
            try
            {
                var inspection = await Task.Run(() => FieldImageTaskInspector.InspectFolder(_selectedRoot));
                var report = new StringBuilder();
                report.AppendLine("IMAGE TASK / POSFILE — READ-ONLY ПРОВЕРКА");
                report.AppendLine($"Папка: {inspection.RootDirectory}");
                report.AppendLine($"Файлов метаданных: {inspection.Files.Count:N0}");
                report.AppendLine($"Предупреждений обхода: {inspection.Warnings.Count:N0}");
                report.AppendLine();

                foreach (var file in inspection.Files)
                {
                    report.AppendLine($"{(file.IsLocalCoordinateSidecar ? "[posFile_NE]" : "[posFile]")} {file.RelativePath}");
                    report.AppendLine($"    Записей: {file.RecordCount:N0}; разделитель: {(file.Delimiter == '\t' ? "TAB" : file.Delimiter.ToString())}; размер: {file.FileSizeBytes:N0} байт");
                    if (!file.IsLocalCoordinateSidecar)
                    {
                        report.AppendLine($"    Ссылок на изображения: {file.ImageReferences:N0}; найдено: {file.MatchedImageNames.Count:N0}; отсутствует: {file.MissingImageNames.Count:N0}; неоднозначно: {file.AmbiguousImageNames.Count:N0}");
                        report.AppendLine($"    Строк с Lat/Lon: {file.RowsWithLatitudeLongitude:N0}; с Altitude: {file.RowsWithAltitude:N0}; с Roll/Pitch/Yaw: {file.RowsWithOrientation:N0}");
                        foreach (var timing in file.TimeReferenceSamples)
                            report.AppendLine($"    Время/качество, строка {timing.SourceLineNumber}: Img={timing.ImageName}; GPSWeek={timing.GpsWeek}; ImgGPSTime={timing.ImageGpsTime}; IMUGPSTime={timing.ImuGpsTime}; Status={timing.SolutionStatus}; Accuracy={timing.Accuracy}; Lat/Lon/AltStd={timing.LatitudeStd}/{timing.LongitudeStd}/{timing.AltitudeStd}");
                    }
                    else
                    {
                        report.AppendLine($"    Ссылок на изображения: {file.ImageReferences:N0}; найдено: {file.MatchedImageNames.Count:N0}; отсутствует: {file.MissingImageNames.Count:N0}; неоднозначно: {file.AmbiguousImageNames.Count:N0}");
                        report.AppendLine($"    Строк с Northing/Easting: {file.RowsWithNorthingEasting:N0}; с Elevation: {file.RowsWithAltitude:N0}; с Roll/Pitch/Yaw: {file.RowsWithOrientation:N0}");
                    }
                    foreach (string missing in file.MissingImageNames.Take(100))
                        report.AppendLine("    НЕ НАЙДЕНО ФОТО: " + missing);
                    foreach (string ambiguous in file.AmbiguousImageNames.Take(100))
                        report.AppendLine("    НЕОДНОЗНАЧНОЕ ФОТО: " + ambiguous);
                    report.AppendLine("    Столбцы: " + string.Join(", ", file.SourceColumns));
                    report.AppendLine("    " + file.Note);
                    foreach (string warning in file.Warnings)
                        report.AppendLine("    ПРЕДУПРЕЖДЕНИЕ: " + warning);
                    foreach (string error in file.Errors)
                        report.AppendLine("    ОШИБКА: " + error);
                }

                foreach (string warning in inspection.Warnings)
                    report.AppendLine("ПРЕДУПРЕЖДЕНИЕ ОБХОДА: " + warning);

                TxtInventory.Text = report.ToString();
                TxtScanStatus.Text = inspection.Files.Count == 0
                    ? "Файлы ImageTask/posFile не найдены в выбранной папке."
                    : "Проверка завершена. Сопоставление выполнялось только по именам файлов; координатная система и точность не назначались.";
            }
            catch (Exception ex)
            {
                TxtScanStatus.Text = "Не удалось проверить ImageTask / posFile: " + ex.Message;
            }
            finally
            {
                _isAnalyzing = false;
                BtnAnalyze.IsEnabled = !string.IsNullOrWhiteSpace(_selectedRoot) && Directory.Exists(_selectedRoot);
                BtnInspectDatabases.IsEnabled = BtnAnalyze.IsEnabled;
                BtnInspectImageTask.IsEnabled = BtnInspectDatabases.IsEnabled;
            BtnInspectVideos.IsEnabled = BtnInspectImageTask.IsEnabled;
            BtnInspectTables.IsEnabled = BtnInspectVideos.IsEnabled;
            BtnExtractFrames.IsEnabled = BtnInspectTables.IsEnabled;
                BtnManifest.IsEnabled = BtnAnalyze.IsEnabled;
                BtnCopyAll.IsEnabled = BtnAnalyze.IsEnabled;
                BtnChooseFolder.IsEnabled = true;
            }
        }

        private async void BtnInspectVideos_Click(object sender, RoutedEventArgs e)
        {
            if (_isAnalyzing || string.IsNullOrWhiteSpace(_selectedRoot) || !Directory.Exists(_selectedRoot))
                return;

            _isAnalyzing = true;
            BtnAnalyze.IsEnabled = false;
            BtnInspectDatabases.IsEnabled = false;
            BtnInspectImageTask.IsEnabled = false;
            BtnInspectVideos.IsEnabled = false;
            BtnInspectTables.IsEnabled = BtnInspectVideos.IsEnabled;
            BtnExtractFrames.IsEnabled = BtnInspectTables.IsEnabled;
            BtnManifest.IsEnabled = false;
            BtnCopyAll.IsEnabled = false;
            BtnChooseFolder.IsEnabled = false;
            TxtScanStatus.Text = "Последовательно проверяю метаданные видеоконтейнеров. Кадры не извлекаются…";
            try
            {
                var inspection = await Task.Run(() => FieldVideoMetadataInspector.InspectFolder(_selectedRoot));
                var report = new StringBuilder();
                report.AppendLine("ВИДЕО ПОЛЕВОЙ ВЫГРУЗКИ — МЕТАДАННЫЕ");
                report.AppendLine($"Папка: {inspection.RootDirectory}");
                report.AppendLine($"Видео найдено: {inspection.Videos.Count:N0}");
                report.AppendLine($"Предупреждений обхода: {inspection.Warnings.Count:N0}");
                report.AppendLine();

                foreach (var video in inspection.Videos)
                {
                    report.AppendLine("[VIDEO] " + video.RelativePath);
                    report.AppendLine($"    Размер: {video.FileSizeBytes:N0} байт");
                    report.AppendLine($"    Кадр: {(video.Width.HasValue ? video.Width.Value.ToString() : "?")} × {(video.Height.HasValue ? video.Height.Value.ToString() : "?")}");
                    report.AppendLine($"    FPS: {(video.FramesPerSecond.HasValue ? video.FramesPerSecond.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) : "неизвестно")}");
                    report.AppendLine($"    Кадров: {(video.FrameCount.HasValue ? video.FrameCount.Value.ToString("0", System.Globalization.CultureInfo.InvariantCulture) : "неизвестно")}");
                    if (video.DurationSeconds.HasValue)
                    {
                        var duration = TimeSpan.FromSeconds(Math.Max(0, video.DurationSeconds.Value));
                        report.AppendLine($"    Длительность: {(int)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}");
                    }
                    if (!string.IsNullOrWhiteSpace(video.FourCc))
                        report.AppendLine("    FOURCC: " + video.FourCc);
                    if (!string.IsNullOrWhiteSpace(video.Error))
                        report.AppendLine("    ОШИБКА: " + video.Error);
                    foreach (string warning in video.Warnings)
                        report.AppendLine("    ПРЕДУПРЕЖДЕНИЕ: " + warning);
                }

                foreach (string warning in inspection.Warnings)
                    report.AppendLine("ПРЕДУПРЕЖДЕНИЕ ОБХОДА: " + warning);

                TxtInventory.Text = report.ToString();
                TxtScanStatus.Text = inspection.Videos.Count == 0
                    ? "Видеофайлы поддерживаемых контейнеров не найдены."
                    : "Проверка завершена. Видео не перекодировалось, кадры не извлекались, исходники не менялись.";
            }
            catch (Exception ex)
            {
                TxtScanStatus.Text = "Не удалось проверить видео: " + ex.Message;
            }
            finally
            {
                _isAnalyzing = false;
                BtnAnalyze.IsEnabled = !string.IsNullOrWhiteSpace(_selectedRoot) && Directory.Exists(_selectedRoot);
                BtnInspectDatabases.IsEnabled = BtnAnalyze.IsEnabled;
                BtnInspectImageTask.IsEnabled = BtnInspectDatabases.IsEnabled;
                BtnInspectVideos.IsEnabled = BtnInspectImageTask.IsEnabled;
            BtnInspectTables.IsEnabled = BtnInspectVideos.IsEnabled;
            BtnExtractFrames.IsEnabled = BtnInspectTables.IsEnabled;
                BtnManifest.IsEnabled = BtnAnalyze.IsEnabled;
                BtnCopyAll.IsEnabled = BtnAnalyze.IsEnabled;
                BtnChooseFolder.IsEnabled = true;
            }
        }

        private async void BtnInspectTables_Click(object sender, RoutedEventArgs e)
        {
            if (_isAnalyzing || string.IsNullOrWhiteSpace(_selectedRoot) || !Directory.Exists(_selectedRoot))
                return;

            _isAnalyzing = true;
            BtnAnalyze.IsEnabled = false;
            BtnInspectDatabases.IsEnabled = false;
            BtnInspectImageTask.IsEnabled = false;
            BtnInspectVideos.IsEnabled = false;
            BtnInspectTables.IsEnabled = false;
            BtnExtractFrames.IsEnabled = BtnInspectTables.IsEnabled;
            BtnManifest.IsEnabled = false;
            BtnCopyAll.IsEnabled = false;
            BtnChooseFolder.IsEnabled = false;
            TxtScanStatus.Text = "Читаю CSV/DAT/TXT и структуру сырых RW5-наблюдений. Координаты не преобразуются…";
            try
            {
                var inspection = await Task.Run(() => FieldTabularExportInspector.InspectFolder(_selectedRoot));
                var report = new StringBuilder();
                report.AppendLine("ТАБЛИЧНЫЕ ЭКСПОРТЫ И RW5 LANDSTAR / ПОЛЕВОЙ ВЫГРУЗКИ");
                report.AppendLine($"Папка: {inspection.RootDirectory}");
                report.AppendLine($"Табличных файлов: {inspection.Files.Count:N0}");
                report.AppendLine($"Предупреждений обхода: {inspection.Warnings.Count:N0}");
                report.AppendLine();

                foreach (var file in inspection.Files)
                {
                    report.AppendLine("[FILE] " + file.RelativePath);
                    report.AppendLine($"    Формат: {file.FormatKind}; размер: {file.FileSizeBytes:N0} байт; записей/строк: {file.RowCount:N0}");
                    if (file.FormatKind.Contains("RW5", StringComparison.OrdinalIgnoreCase))
                    {
                        report.AppendLine($"    Распознанных типов записей: {file.RecognizedRecordCount:N0}; неизвестных типов: {file.UnknownRecordCount:N0}");
                        report.AppendLine("    Типы записей: " + string.Join(" | ", file.RecordTypes));
                    }
                    else
                    {
                        report.AppendLine($"    Столбцов: {file.Columns.Count:N0}; разделитель: {(file.Delimiter == '\t' ? "TAB" : file.Delimiter.ToString())}");
                        report.AppendLine($"    Коротких строк: {file.ShortRows:N0}; лишних ячеек: {file.ExtraCellRows:N0}");
                        report.AppendLine("    Заголовки: " + string.Join(" | ", file.Columns));
                    }
                    if (!string.IsNullOrWhiteSpace(file.Note))
                        report.AppendLine("    Примечание: " + file.Note);
                    foreach (var sample in file.SampleRows)
                        report.AppendLine($"    Строка {sample.SourceLineNumber}: " + string.Join(" | ", sample.Values));
                    foreach (string warning in file.Warnings)
                        report.AppendLine("    ПРЕДУПРЕЖДЕНИЕ: " + warning);
                    foreach (string error in file.Errors)
                        report.AppendLine("    ОШИБКА: " + error);
                }

                foreach (string warning in inspection.Warnings)
                    report.AppendLine("ПРЕДУПРЕЖДЕНИЕ ОБХОДА: " + warning);

                TxtInventory.Text = report.ToString();
                TxtScanStatus.Text = inspection.Files.Count == 0
                    ? "Табличные CSV/DAT/TXT и RW5-файлы не найдены."
                    : "Структура табличных и RW5-файлов прочитана. Данные не изменялись, CRS-преобразования не выполнялись.";
            }
            catch (Exception ex)
            {
                TxtScanStatus.Text = "Не удалось изучить табличные экспорты: " + ex.Message;
            }
            finally
            {
                _isAnalyzing = false;
                BtnAnalyze.IsEnabled = !string.IsNullOrWhiteSpace(_selectedRoot) && Directory.Exists(_selectedRoot);
                BtnInspectDatabases.IsEnabled = BtnAnalyze.IsEnabled;
                BtnInspectImageTask.IsEnabled = BtnInspectDatabases.IsEnabled;
                BtnInspectVideos.IsEnabled = BtnInspectImageTask.IsEnabled;
                BtnInspectTables.IsEnabled = BtnInspectVideos.IsEnabled;
            BtnExtractFrames.IsEnabled = BtnInspectTables.IsEnabled;
                BtnManifest.IsEnabled = BtnAnalyze.IsEnabled;
                BtnCopyAll.IsEnabled = BtnAnalyze.IsEnabled;
                BtnChooseFolder.IsEnabled = true;
            }
        }

        private async void BtnExtractFrames_Click(object sender, RoutedEventArgs e)
        {
            if (_isAnalyzing || string.IsNullOrWhiteSpace(_selectedRoot) || !Directory.Exists(_selectedRoot))
                return;

            if (!TryParsePositiveDouble(TxtFrameInterval.Text, out double intervalSeconds) ||
                intervalSeconds > 3600)
            {
                TxtScanStatus.Text = "Укажите шаг выборки в секундах: число больше 0 и не более 3600.";
                return;
            }
            if (!int.TryParse(TxtFrameLimit.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int maximumFrames) ||
                maximumFrames < 1 || maximumFrames > 100000)
            {
                TxtScanStatus.Text = "Лимит кадров должен быть целым числом от 1 до 100 000.";
                return;
            }

            var videoDialog = new OpenFileDialog
            {
                Title = "Выберите видео из выбранной полевой выгрузки",
                Filter = "Видеофайлы|*.mp4;*.mov;*.avi;*.mkv;*.m4v;*.3gp;*.mts;*.m2ts|Все файлы|*.*",
                CheckFileExists = true,
                Multiselect = false,
                InitialDirectory = _selectedRoot
            };
            if (videoDialog.ShowDialog(this) != true)
                return;

            string sourceVideo = Path.GetFullPath(videoDialog.FileName);
            string rootPrefix = Path.GetFullPath(_selectedRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            if (!sourceVideo.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                TxtScanStatus.Text = "Выберите видео внутри ранее выбранной папки полевой выгрузки.";
                return;
            }

            var folderDialog = new OpenFolderDialog
            {
                Title = "Выберите папку, куда сохранить извлечённые кадры",
                Multiselect = false
            };
            if (folderDialog.ShowDialog(this) != true)
                return;

            string videoBaseName = Path.GetFileNameWithoutExtension(sourceVideo);
            foreach (char invalid in Path.GetInvalidFileNameChars())
                videoBaseName = videoBaseName.Replace(invalid, '_');
            string outputFolderName = "ExpertNormCAD_Frames_" + videoBaseName + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string destination = Path.Combine(folderDialog.FolderName, outputFolderName);
            int suffix = 1;
            while (Directory.Exists(destination) || File.Exists(destination))
                destination = Path.Combine(folderDialog.FolderName, outputFolderName + "_" + (suffix++).ToString("D2"));

            _isAnalyzing = true;
            _frameCancellation = new CancellationTokenSource();
            BtnAnalyze.IsEnabled = false;
            BtnInspectDatabases.IsEnabled = false;
            BtnInspectImageTask.IsEnabled = false;
            BtnInspectVideos.IsEnabled = false;
            BtnInspectTables.IsEnabled = false;
            BtnExtractFrames.IsEnabled = false;
            BtnManifest.IsEnabled = false;
            BtnCopyAll.IsEnabled = false;
            BtnDiscoverMtp.IsEnabled = false;
            BtnReadMtpContents.IsEnabled = false;
            BtnCopyMtpData.IsEnabled = false;
            BtnChooseFolder.IsEnabled = false;
            BtnCancelFrames.IsEnabled = true;
            TxtScanStatus.Text = "Последовательно декодирую видео и сохраняю выбранные кадры. Исходный ролик не изменяется…";
            try
            {
                IProgress<FieldVideoFrameExtractionProgress> progress = new Progress<FieldVideoFrameExtractionProgress>(p =>
                    TxtScanStatus.Text = $"Кадры: {p.ExtractedFrames:N0}; просмотрено кадров: {p.DecodedFrames:N0}; позиция: {TimeSpan.FromMilliseconds(p.CurrentVideoOffsetMilliseconds):hh\\:mm\\:ss}");
                var token = _frameCancellation.Token;
                var extraction = await Task.Run(() => FieldVideoFrameExtractionEngine.ExtractFrames(
                    sourceVideo, destination, intervalSeconds, maximumFrames, progress, token));

                string manifestName = "FrameExtractionManifest_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmssfff") + ".json";
                var manifest = new
                {
                    schema = "ExpertNormCAD.FieldVideoFrames",
                    schema_version = 1,
                    source_video_relative_path = Path.GetRelativePath(_selectedRoot, sourceVideo),
                    source_video_size_bytes = new FileInfo(sourceVideo).Length,
                    source_video_last_write_utc = File.GetLastWriteTimeUtc(sourceVideo),
                    extraction
                };
                await File.WriteAllTextAsync(Path.Combine(destination, manifestName),
                    JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }),
                    new UTF8Encoding(false));

                TxtInventory.Text =
                    $"ИЗВЛЕЧЕНИЕ КАДРОВ: {destination}{Environment.NewLine}" +
                    $"Исходное видео: {Path.GetRelativePath(_selectedRoot, sourceVideo)}{Environment.NewLine}" +
                    $"FPS: {extraction.FramesPerSecond.ToString("0.###", CultureInfo.InvariantCulture)}{Environment.NewLine}" +
                    $"Шаг выборки: {extraction.IntervalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} сек. (~каждые {extraction.FrameStep} кадров){Environment.NewLine}" +
                    $"Декодировано кадров: {extraction.DecodedFrames:N0}{Environment.NewLine}" +
                    $"Извлечено изображений: {extraction.Frames.Count:N0}{Environment.NewLine}" +
                    $"Манифест: {manifestName}{Environment.NewLine}" +
                    (string.IsNullOrWhiteSpace(extraction.Error) ? string.Empty : "Ошибка извлечения: " + extraction.Error + Environment.NewLine) +
                    "Координаты/GPS/CRS не назначались; время кадра — смещение от начала видео.";
                TxtScanStatus.Text = extraction.WasCancelled
                    ? "Извлечение остановлено. Уже записанные кадры и манифест сохранены."
                    : !string.IsNullOrWhiteSpace(extraction.Error)
                        ? "Извлечение завершилось с ошибкой. Уже записанные кадры и манифест сохранены; проверьте сообщение."
                        : extraction.WasTruncated
                            ? "Достигнут заданный лимит кадров. Частичный набор сохранён; увеличьте лимит, если нужно продолжить."
                            : "Извлечение завершено. Исходное видео не изменялось; кадры сохранены отдельно.";
            }
            catch (Exception ex)
            {
                TxtScanStatus.Text = "Не удалось извлечь кадры: " + ex.Message;
            }
            finally
            {
                _frameCancellation?.Dispose();
                _frameCancellation = null;
                BtnCancelFrames.IsEnabled = false;
                _isAnalyzing = false;
                BtnAnalyze.IsEnabled = !string.IsNullOrWhiteSpace(_selectedRoot) && Directory.Exists(_selectedRoot);
                BtnInspectDatabases.IsEnabled = BtnAnalyze.IsEnabled;
                BtnInspectImageTask.IsEnabled = BtnInspectDatabases.IsEnabled;
                BtnInspectVideos.IsEnabled = BtnInspectImageTask.IsEnabled;
                BtnInspectTables.IsEnabled = BtnInspectVideos.IsEnabled;
                BtnExtractFrames.IsEnabled = BtnInspectTables.IsEnabled;
                BtnManifest.IsEnabled = BtnAnalyze.IsEnabled;
                BtnCopyAll.IsEnabled = BtnAnalyze.IsEnabled;
                BtnDiscoverMtp.IsEnabled = true;
                BtnReadMtpContents.IsEnabled = LstPortableDevices.SelectedItem is PortableDeviceDescriptor;
                BtnCopyMtpData.IsEnabled = _lastMtpInventory != null && LstPortableDevices.SelectedItem is PortableDeviceDescriptor selected &&
                    string.Equals(selected.DeviceId, _lastMtpInventory.DeviceId, StringComparison.Ordinal);
                BtnChooseFolder.IsEnabled = true;
            }
        }

        private void BtnCancelFrames_Click(object sender, RoutedEventArgs e)
        {
            _frameCancellation?.Cancel();
            BtnCancelFrames.IsEnabled = false;
            TxtScanStatus.Text = "Запрошена отмена. Текущий кадр завершится, затем сохранятся все уже извлечённые кадры и манифест.";
        }

        private static bool TryParsePositiveDouble(string? text, out double value)
        {
            return double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value) ||
                   double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                   ? double.IsFinite(value) && value > 0
                   : false;
        }

        private async void BtnManifest_Click(object sender, RoutedEventArgs e)
        {
            if (_isAnalyzing || string.IsNullOrWhiteSpace(_selectedRoot) || !Directory.Exists(_selectedRoot))
                return;

            var dialog = new SaveFileDialog
            {
                Title = "Сохранить манифест полевой выгрузки",
                Filter = "JSON manifest (*.json)|*.json",
                FileName = "FieldExportManifest.json",
                AddExtension = true,
                DefaultExt = ".json"
            };
            if (dialog.ShowDialog(this) != true)
                return;

            _isAnalyzing = true;
            BtnAnalyze.IsEnabled = false;
            BtnInspectDatabases.IsEnabled = false;
            BtnInspectImageTask.IsEnabled = BtnInspectDatabases.IsEnabled;
            BtnInspectVideos.IsEnabled = BtnInspectImageTask.IsEnabled;
            BtnInspectTables.IsEnabled = BtnInspectVideos.IsEnabled;
            BtnExtractFrames.IsEnabled = BtnInspectTables.IsEnabled;
            BtnManifest.IsEnabled = false;
            BtnCopyAll.IsEnabled = false;
            BtnChooseFolder.IsEnabled = false;
            TxtScanStatus.Text = "Считаю SHA-256. Большие видеофайлы могут обрабатываться несколько минут…";
            try
            {
                var manifest = await Task.Run(() => CreateManifest(_selectedRoot));
                var options = new JsonSerializerOptions { WriteIndented = true };
                string json = JsonSerializer.Serialize(manifest, options);
                await File.WriteAllTextAsync(dialog.FileName, json, new UTF8Encoding(false));
                TxtInventory.Text = $"МАНИФЕСТ СОЗДАН: {dialog.FileName}{Environment.NewLine}" +
                    $"Файлов: {manifest.Files.Count}{Environment.NewLine}" +
                    $"Успешно рассчитан SHA-256: {manifest.Files.Count(f => f.Sha256 != null)}{Environment.NewLine}" +
                    $"Ошибок чтения: {manifest.Files.Count(f => f.Error != null)}{Environment.NewLine}" +
                    $"Общий размер: {manifest.Files.Sum(f => f.SizeBytes):N0} байт";
                TxtScanStatus.Text = "Манифест сохранён отдельно. Исходная выгрузка не изменена.";
            }
            catch (Exception ex)
            {
                TxtScanStatus.Text = "Не удалось создать манифест: " + ex.Message;
            }
            finally
            {
                _isAnalyzing = false;
                BtnAnalyze.IsEnabled = !string.IsNullOrWhiteSpace(_selectedRoot) && Directory.Exists(_selectedRoot);
                BtnInspectDatabases.IsEnabled = BtnAnalyze.IsEnabled;
            BtnInspectImageTask.IsEnabled = BtnInspectDatabases.IsEnabled;
            BtnInspectVideos.IsEnabled = BtnInspectImageTask.IsEnabled;
            BtnInspectTables.IsEnabled = BtnInspectVideos.IsEnabled;
            BtnExtractFrames.IsEnabled = BtnInspectTables.IsEnabled;
                BtnManifest.IsEnabled = BtnAnalyze.IsEnabled;
                BtnCopyAll.IsEnabled = BtnAnalyze.IsEnabled;
                BtnChooseFolder.IsEnabled = true;
            }
        }

        private async void BtnCopyAll_Click(object sender, RoutedEventArgs e)
        {
            if (_isAnalyzing || string.IsNullOrWhiteSpace(_selectedRoot) || !Directory.Exists(_selectedRoot))
                return;

            var dialog = new OpenFolderDialog
            {
                Title = "Выберите папку, в которую сохранить полную копию полевой выгрузки",
                Multiselect = false
            };
            if (dialog.ShowDialog(this) != true)
                return;

            string parent = dialog.FolderName;
            string sourceName = new DirectoryInfo(_selectedRoot).Name;
            if (string.IsNullOrWhiteSpace(sourceName))
                sourceName = "Root";
            string folderName = "ExpertNormCAD_FieldExport_" + sourceName;
            string destination = Path.Combine(parent, folderName);
            if (File.Exists(destination))
            {
                TxtScanStatus.Text = "По выбранному пути уже существует файл с именем папки снимка.";
                return;
            }

            _isAnalyzing = true;
            _copyCancellation = new CancellationTokenSource();
            BtnAnalyze.IsEnabled = false;
            BtnInspectDatabases.IsEnabled = false;
            BtnInspectImageTask.IsEnabled = BtnInspectDatabases.IsEnabled;
            BtnInspectVideos.IsEnabled = BtnInspectImageTask.IsEnabled;
            BtnInspectTables.IsEnabled = BtnInspectVideos.IsEnabled;
            BtnExtractFrames.IsEnabled = BtnInspectTables.IsEnabled;
            BtnManifest.IsEnabled = false;
            BtnCopyAll.IsEnabled = false;
            BtnCancelCopy.IsEnabled = true;
            BtnChooseFolder.IsEnabled = false;
            TxtScanStatus.Text = "Создаю полную копию всех файлов. Исходная папка открыта только для чтения…";
            try
            {
                IProgress<FieldExportCopyProgress> progress = new Progress<FieldExportCopyProgress>(p =>
                    TxtScanStatus.Text = $"Копирование: {p.CopiedFiles:N0} файлов, {p.CopiedBytes:N0} байт; сейчас: {p.CurrentRelativePath}");
                var token = _copyCancellation.Token;
                var copy = await Task.Run(() => FieldExportCopyEngine.CopyAll(_selectedRoot, destination,
                    p => progress.Report(p), token));
                TxtInventory.Text =
                    $"ПОЛНАЯ КОПИЯ ВЫГРУЗКИ: {copy.DestinationRoot}{Environment.NewLine}" +
                    $"Всего файлов обнаружено: {copy.TotalFiles:N0}{Environment.NewLine}" +
                    $"Скопировано и проверено SHA-256: {copy.CopiedFiles:N0}{Environment.NewLine}" +
                    $"Уже присутствовали с тем же SHA-256: {copy.AlreadyPresent:N0}{Environment.NewLine}" +
                    $"Общий размер исходников: {copy.TotalBytes:N0} байт{Environment.NewLine}" +
                    $"Скопировано: {copy.CopiedBytes:N0} байт{Environment.NewLine}" +
                    $"Пропущено reparse points: {copy.SkippedReparsePoints:N0}{Environment.NewLine}" +
                    $"Ошибок: {copy.Errors.Count:N0}" +
                    (copy.Errors.Count == 0 ? string.Empty : Environment.NewLine + string.Join(Environment.NewLine, copy.Errors));
                TxtScanStatus.Text = copy.WasCancelled
                    ? "Копирование остановлено по команде. Уже проверенные файлы сохранены; повторный запуск продолжит без дублирования."
                    : copy.Errors.Count == 0
                        ? "Полная копия завершена; SHA-256 каждой новой копии проверен."
                        : "Копирование завершено с ошибками. Исходники не изменялись; проверьте список ошибок.";
            }
            catch (Exception ex)
            {
                TxtScanStatus.Text = "Не удалось создать полную копию: " + ex.Message;
            }
            finally
            {
                _copyCancellation?.Dispose();
                _copyCancellation = null;
                BtnCancelCopy.IsEnabled = false;
                _isAnalyzing = false;
                BtnAnalyze.IsEnabled = !string.IsNullOrWhiteSpace(_selectedRoot) && Directory.Exists(_selectedRoot);
                BtnInspectDatabases.IsEnabled = BtnAnalyze.IsEnabled;
            BtnInspectImageTask.IsEnabled = BtnInspectDatabases.IsEnabled;
            BtnInspectVideos.IsEnabled = BtnInspectImageTask.IsEnabled;
            BtnInspectTables.IsEnabled = BtnInspectVideos.IsEnabled;
            BtnExtractFrames.IsEnabled = BtnInspectTables.IsEnabled;
                BtnManifest.IsEnabled = BtnAnalyze.IsEnabled;
                BtnCopyAll.IsEnabled = BtnAnalyze.IsEnabled;
                BtnChooseFolder.IsEnabled = true;
            }
        }

        private void BtnCancelCopy_Click(object sender, RoutedEventArgs e)
        {
            _copyCancellation?.Cancel();
            BtnCancelCopy.IsEnabled = false;
            TxtScanStatus.Text = "Запрошена отмена. Текущий файл будет завершён и проверен, затем копирование остановится.";
        }

        private static FieldExportManifest CreateManifest(string root)
        {
            var manifest = new FieldExportManifest
            {
                RootDirectory = root,
                CreatedUtc = DateTime.UtcNow
            };
            var pending = new Stack<string>();
            pending.Push(root);
            while (pending.Count > 0)
            {
                string current = pending.Pop();
                try
                {
                    foreach (string directory in Directory.EnumerateDirectories(current))
                    {
                        try
                        {
                            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0)
                                pending.Push(directory);
                        }
                        catch (Exception ex) { manifest.Errors.Add(directory + " — " + ex.Message); }
                    }
                    foreach (string path in Directory.EnumerateFiles(current))
                    {
                        var entry = new FieldExportManifestFile
                        {
                            RelativePath = Path.GetRelativePath(root, path),
                            Extension = Path.GetExtension(path).ToLowerInvariant()
                        };
                        try
                        {
                            var info = new FileInfo(path);
                            entry.SizeBytes = info.Length;
                            entry.LastWriteTimeUtc = info.LastWriteTimeUtc;
                            entry.Category = ClassifyFile(path);
                            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                                1024 * 1024, FileOptions.SequentialScan);
                            entry.Sha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                        }
                        catch (Exception ex)
                        {
                            entry.Error = ex.GetType().Name + ": " + ex.Message;
                        }
                        manifest.Files.Add(entry);
                    }
                }
                catch (Exception ex)
                {
                    manifest.Errors.Add(current + " — " + ex.Message);
                }
            }
            manifest.Files.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.RelativePath, b.RelativePath));
            var firstPathByHash = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in manifest.Files.Where(f => !string.IsNullOrWhiteSpace(f.Sha256)))
            {
                if (firstPathByHash.TryGetValue(file.Sha256!, out string? firstPath))
                    file.DuplicateOf = firstPath;
                else
                    firstPathByHash[file.Sha256!] = file.RelativePath;
            }
            return manifest;
        }

        private static string ClassifyFile(string path)
        {
            string name = Path.GetFileName(path).ToLowerInvariant();
            string ext = Path.GetExtension(path);
            if (new[] { ".mp4", ".mov", ".avi", ".mkv", ".insv", ".360" }.Contains(ext, StringComparer.OrdinalIgnoreCase))
                return "Видео";
            if (new[] { ".jpg", ".jpeg", ".png", ".tif", ".tiff", ".heic", ".webp" }.Contains(ext, StringComparer.OrdinalIgnoreCase))
                return "Фотографии";
            if (name.Contains("posfile") || name.Contains("imagetask") || name.Contains("camera") ||
                name.Contains("trajectory") || name.Contains("event") || name.EndsWith(".mrk"))
                return "Координаты и ориентация камер";
            if (new[] { ".db", ".sqlite", ".sqlite3", ".dat", ".csv", ".txt", ".xml", ".json" }.Contains(ext, StringComparer.OrdinalIgnoreCase))
                return "Базы / проекты LandStar";
            if (new[] { ".hcn", ".obs", ".o", ".nav", ".25o", ".26o", ".rinex" }.Contains(ext, StringComparer.OrdinalIgnoreCase))
                return "GNSS / сырые наблюдения";
            return "Архивы и прочее";
        }

        private sealed class FieldExportManifest
        {
            public string SchemaVersion { get; set; } = "1.0";
            public string RootDirectory { get; set; } = string.Empty;
            public DateTime CreatedUtc { get; set; }
            public List<FieldExportManifestFile> Files { get; set; } = new();
            public List<string> Errors { get; set; } = new();
        }

        private sealed class FieldExportManifestFile
        {
            public string RelativePath { get; set; } = string.Empty;
            public string Extension { get; set; } = string.Empty;
            public string Category { get; set; } = string.Empty;
            public long SizeBytes { get; set; }
            public DateTime? LastWriteTimeUtc { get; set; }
            public string? Sha256 { get; set; }
            public string? DuplicateOf { get; set; }
            public string? Error { get; set; }
        }

        private static string BuildInventory(string root)
        {
            var files = new List<string>();
            var inaccessible = new List<string>();
            var pending = new Stack<string>();
            pending.Push(root);

            while (pending.Count > 0)
            {
                string current = pending.Pop();
                try
                {
                    foreach (string directory in Directory.EnumerateDirectories(current))
                    {
                        try
                        {
                            var attributes = File.GetAttributes(directory);
                            if ((attributes & FileAttributes.ReparsePoint) == 0)
                                pending.Push(directory);
                        }
                        catch (Exception ex) { inaccessible.Add(directory + " — " + ex.Message); }
                    }
                    foreach (string file in Directory.EnumerateFiles(current))
                        files.Add(file);
                }
                catch (Exception ex) { inaccessible.Add(current + " — " + ex.Message); }
            }

            var groups = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["Видео"] = new(),
                ["Фотографии"] = new(),
                ["Координаты и ориентация камер"] = new(),
                ["Базы / проекты LandStar"] = new(),
                ["GNSS / сырые наблюдения"] = new(),
                ["Архивы и прочее"] = new()
            };

            foreach (string file in files)
            {
                string name = Path.GetFileName(file);
                string ext = Path.GetExtension(file);
                string lower = name.ToLowerInvariant();
                string group;
                if (new[] { ".mp4", ".mov", ".avi", ".mkv", ".insv", ".360" }.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    group = "Видео";
                else if (new[] { ".jpg", ".jpeg", ".png", ".tif", ".tiff", ".heic", ".webp" }.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    group = "Фотографии";
                else if (lower.Contains("posfile") || lower.Contains("imagetask") || lower.Contains("camera") ||
                         lower.Contains("trajectory") || lower.Contains("event") || lower.EndsWith(".mrk"))
                    group = "Координаты и ориентация камер";
                else if (new[] { ".db", ".sqlite", ".sqlite3", ".dat", ".csv", ".txt", ".xml", ".json" }.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    group = "Базы / проекты LandStar";
                else if (new[] { ".hcn", ".obs", ".o", ".nav", ".25o", ".26o", ".rinex" }.Contains(ext, StringComparer.OrdinalIgnoreCase))
                    group = "GNSS / сырые наблюдения";
                else
                    group = "Архивы и прочее";
                groups[group].Add(file);
            }

            var sb = new StringBuilder();
            sb.AppendLine("КОРНЕВАЯ ПАПКА: " + root);
            sb.AppendLine("Всего файлов: " + files.Count);
            sb.AppendLine("Недоступных каталогов: " + inaccessible.Count);
            sb.AppendLine("Проверка только состава и имён; содержимое баз и файлов ещё не разбиралось.");
            sb.AppendLine();

            foreach (var group in groups)
            {
                sb.AppendLine($"[{group.Key}] — {group.Value.Count}");
                foreach (string file in group.Value.Take(250))
                    sb.AppendLine("  " + Path.GetRelativePath(root, file));
                if (group.Value.Count > 250)
                    sb.AppendLine($"  … ещё {group.Value.Count - 250} файлов");
                sb.AppendLine();
            }

            if (inaccessible.Count > 0)
            {
                sb.AppendLine("[НЕДОСТУПНЫЕ КАТАЛОГИ]");
                foreach (string item in inaccessible.Take(100))
                    sb.AppendLine("  " + item);
            }
            return sb.ToString();
        }
    }
}