using ExpertNormCAD.Core;
using Microsoft.Win32;
using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ExpertNormCAD;

/// <summary>
/// Explicit NEEDS_REVIEW force-rebuild UI. Inspection is read-only; each explicitly selected
/// block is archived and SHA-256 verified before its isolated reconstruction starts.
/// </summary>
public sealed class Hce600ForceRebuildWindow : Window
{
    private readonly TextBox _root = new() { MinWidth = 520, Height = 28, Margin = new Thickness(0, 4, 0, 8) };
    private readonly ComboBox _captureProfile = new() { MinWidth = 260, Height = 28, Margin = new Thickness(0, 4, 0, 4) };
    private readonly CheckBox _smartFrameFiltering = new() { Content = "Строгая фильтрация кадров (дубли <0,45 м, наклон >25°, GNSS, blur/экспозиция)",
        Foreground = Brushes.Khaki, Margin = new Thickness(0, 6, 0, 6),
        ToolTip = "По умолчанию выключено: сохраняются все пригодные кадры ImageTask. Включайте только для ручного строгого отсева." };
    private readonly TextBlock _captureProfileHint = new() { Foreground = Brushes.LightSteelBlue, Margin = new Thickness(8, 4, 0, 4), VerticalAlignment = VerticalAlignment.Center };
    private readonly ListBox _blocks = new() { MinHeight = 180, MaxHeight = 320, SelectionMode = SelectionMode.Extended,
        Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)), Foreground = Brushes.White };
    private readonly Hce600StageProgressPanel _stages = new();
    private readonly TextBlock _status = new() { Text = "Выберите папку с результатами фотограмметрии и проверьте проблемные блоки.",
        TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSteelBlue, Margin = new Thickness(0, 8, 0, 8) };
    private readonly Button _inspect = new() { Content = "Проверить проблемные блоки", Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _force = new() { Content = "Сохранить в архив и пересчитать выбранные", Padding = new Thickness(12, 7, 12, 7),
        Background = new SolidColorBrush(Color.FromRgb(127, 29, 29)), Foreground = Brushes.White, IsEnabled = false };
    private readonly Button _stop = new() { Content = "Остановить после текущего блока", Padding = new Thickness(12, 7, 12, 7),
        IsEnabled = false, ToolTip = "Завершить текущий блок и не начинать следующий." };
    private volatile bool _stopAfterCurrentBlock;
    private bool _isReconstructionRunning;
    private bool _closeWhenIdle;
    private bool _allowClose;

    public bool IsReconstructionRunning => _isReconstructionRunning;

    public void RequestStopAfterCurrentBlock()
    {
        if (!_isReconstructionRunning) return;
        _closeWhenIdle = true;
        _stopAfterCurrentBlock = true;
        _stop.IsEnabled = false;
        SetStatusOnUi("Остановка запрошена. После завершения текущего блока окно закроется; остальные выбранные блоки запускаться не будут.");
    }
    private Hce600ResumeArtifactRecovery.InspectionResult? _inspection;
    private Hce600QueueState? _queue;
    private string _outputRoot = string.Empty;
    private readonly Dictionary<string, Hce600QueueBlockState> _reviewBlocks = new(StringComparer.Ordinal);
    private bool _pooledMode;
    private string _pooledSourceRoot = string.Empty;
    private readonly HashSet<string> _pooledReviewKeys = new(StringComparer.Ordinal);

    public Hce600ForceRebuildWindow()
    {
        Title = "Пересчёт проблемных блоков";
        Width = 900; Height = 760; MinWidth = 760; MinHeight = 620;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)); Foreground = Brushes.White;
        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = "Папка с результатами фотограмметрии", FontWeight = FontWeights.SemiBold });
        var row = new DockPanel();
        var browse = new Button { Content = "Обзор…", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(8, 4, 0, 8),
            ToolTip = "Выбрать папку с результатами фотограмметрии." };
        browse.Click += (_, _) =>
        {
            var dialog = new OpenFolderDialog { Title = "Выберите папку с результатами фотограмметрии", Multiselect = false };
            if (dialog.ShowDialog(this) == true) { _root.Text = dialog.FolderName; ResetInspection(); UpdateCaptureProfileUi(dialog.FolderName); }
        };
        DockPanel.SetDock(browse, Dock.Right); row.Children.Add(browse); row.Children.Add(_root);
        root.Children.Add(row);
        _captureProfile.ItemsSource = new[] { "Автоопределение", "Наземная съёмка HCE600", "БПЛА (DJI / Geoscan)" };
        string savedProfile = AppSettingsManager.Current.Hce600CaptureProfile ?? "Auto";
        _captureProfile.SelectedIndex = savedProfile.Equals("UavDrone", StringComparison.OrdinalIgnoreCase) ? 2 :
            savedProfile.Equals("GroundHce600", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        _captureProfile.SelectionChanged += (_, _) =>
        {
            AppSettingsManager.Current.Hce600CaptureProfile = _captureProfile.SelectedIndex == 2 ? "UavDrone" :
                _captureProfile.SelectedIndex == 1 ? "GroundHce600" : "Auto";
            AppSettingsManager.Save();
        };
        var profileRow = new DockPanel { LastChildFill = true };
        profileRow.Children.Add(new TextBlock { Text = "Режим съёмки:", FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 10, 4) });
        DockPanel.SetDock(_captureProfile, Dock.Left);
        profileRow.Children.Add(_captureProfile);
        profileRow.Children.Add(_captureProfileHint);
        root.Children.Add(profileRow);
        _smartFrameFiltering.IsChecked = AppSettingsManager.Current.Hce600SmartFrameFilteringEnabled;
        _smartFrameFiltering.Checked += (_, _) => SaveSmartFrameFilteringSetting();
        _smartFrameFiltering.Unchecked += (_, _) => SaveSmartFrameFilteringSetting();
        root.Children.Add(_smartFrameFiltering);
        root.Children.Add(new TextBlock { Text = "Проблемные блоки (можно выбрать несколько; пересчёт выполняется по очереди):",
            FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 4) });
        root.Children.Add(_blocks);
        root.Children.Add(new TextBlock { Text = "Сначала прежние облака выбранных блоков сохраняются в резервную копию и проверяются. Затем блоки пересчитываются ускоренным способом; исходные материалы остаются нетронутыми.",
            TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray, Margin = new Thickness(0, 8, 0, 4) });
        root.Children.Add(_status);
        root.Children.Add(_stages);
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        _inspect.Click += async (_, _) => await InspectAsync();
        _force.Click += async (_, _) => await ForceAsync();
        _stop.Click += (_, _) =>
        {
            _stopAfterCurrentBlock = true;
            _stop.IsEnabled = false;
            SetStatusOnUi("Остановка запрошена. Текущий блок будет завершён; следующий блок запускаться не будет.");
        };
        actions.Children.Add(_inspect); actions.Children.Add(_force); actions.Children.Add(_stop); root.Children.Add(actions);
        Content = root;
        Closing += OnWindowClosing;
        _blocks.SelectionChanged += (_, _) => _force.IsEnabled = _blocks.SelectedItems.Count > 0;
        _inspect.ToolTip = "Найти блоки, требующие пересчёта, не изменяя прежние результаты.";
        _force.ToolTip = "Сначала сохранить прежние облака в архив и проверить копии, затем выполнить новый пересчёт.";
    }

    private void SaveSmartFrameFilteringSetting()
    {
        AppSettingsManager.Current.Hce600SmartFrameFilteringEnabled = _smartFrameFiltering.IsChecked == true;
        AppSettingsManager.Current.Hce600SmartFrameFilteringConfigured = true;
        AppSettingsManager.Save();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose || !_isReconstructionRunning) return;
        e.Cancel = true;
        var answer = MessageBox.Show(this,
            "Сейчас выполняется пересчёт выбранных блоков.\n\n" +
            "ДА — безопасно остановить очередь после текущего блока и закрыть окно после завершения.\n" +
            "НЕТ — оставить расчёт и окно открытыми.",
            "Пересчёт проблемных блоков", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer == MessageBoxResult.Yes)
            RequestStopAfterCurrentBlock();
    }

    private void FinishReconstruction()
    {
        _stages.Complete();
        _isReconstructionRunning = false;
        _stop.IsEnabled = false;
        if (_closeWhenIdle)
        {
            _allowClose = true;
            Close();
        }
    }

    private void UpdateCaptureProfileUi(string sourceRoot)
    {
        if (Hce600CaptureProfileResolver.IsGroundHce600Source(sourceRoot))
        {
            _captureProfile.SelectedIndex = 1;
            _captureProfile.IsEnabled = false;
            _captureProfileHint.Text = "Обнаружены ImageTask / posFile_NE.txt — принудительно выбран GroundHce600.";
            AppSettingsManager.Current.Hce600CaptureProfile = "GroundHce600";
            AppSettingsManager.Save();
        }
        else
        {
            _captureProfile.IsEnabled = true;
            _captureProfileHint.Text = _captureProfile.SelectedIndex == 0
                ? "Автоопределение: БПЛА (нет признаков ImageTask / posFile_NE.txt)."
                : "Профиль применяется к новому запуску; HCE600-маркеры имеют приоритет.";
        }
    }

    private Hce600CaptureProfile GetCaptureProfile()
    {
        string source = !string.IsNullOrWhiteSpace(_pooledSourceRoot) ? _pooledSourceRoot : _root.Text.Trim();
        var requested = _captureProfile.SelectedIndex == 1 ? Hce600CaptureProfile.GroundHce600 : Hce600CaptureProfile.UavDrone;
        return Hce600CaptureProfileResolver.Resolve(source, requested);
    }

    private void ResetInspection()
    {
        _inspection = null; _queue = null; _reviewBlocks.Clear(); _pooledReviewKeys.Clear();
        _pooledMode = false; _pooledSourceRoot = string.Empty; _outputRoot = string.Empty;
        _blocks.Items.Clear(); _force.IsEnabled = false;
    }

    private void InvokeOnUi(Action action)
    {
        if (Dispatcher.CheckAccess()) action();
        else Dispatcher.Invoke(action);
    }

    /// <summary>
    /// Resolves only an existing pooled manifest and its matching source ImageTask tree.
    /// Supports the pooled folder, its *_ExpertNormCAD_Results parent, and the object root.
    /// </summary>
    private static (string SourceRoot, string OutputRoot)? ResolvePooledPaths(string selectedPath)
    {
        string selected = Path.GetFullPath(selectedPath.Trim());
        string name = Path.GetFileName(selected.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var candidates = new List<string> { selected, Path.Combine(selected, "HCE600_Stitch_Pooled") };
        if (name.EndsWith("_ExpertNormCAD_Results", StringComparison.OrdinalIgnoreCase))
            candidates.Add(Path.Combine(selected, "HCE600_Stitch_Pooled"));
        DirectoryInfo? parent = Directory.GetParent(selected);
        if (parent != null)
        {
            candidates.Add(Path.Combine(parent.FullName, name + "_ExpertNormCAD_Results", "HCE600_Stitch_Pooled"));
            if (name.EndsWith("_ExpertNormCAD_Results", StringComparison.OrdinalIgnoreCase))
            {
                string objectName = name[..^"_ExpertNormCAD_Results".Length];
                candidates.Add(Path.Combine(parent.FullName, objectName + "_ExpertNormCAD_Results", "HCE600_Stitch_Pooled"));
            }
        }

        foreach (string candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string output = Path.GetFullPath(candidate);
            if (!Directory.Exists(output) || !File.Exists(Hce600PooledManifestStore.GetPath(output)))
                continue;

            string outputParentName = Path.GetFileName(Directory.GetParent(output)?.FullName ?? string.Empty);
            string source = string.Empty;
            if (outputParentName.EndsWith("_ExpertNormCAD_Results", StringComparison.OrdinalIgnoreCase))
            {
                string objectName = outputParentName[..^"_ExpertNormCAD_Results".Length];
                source = Path.Combine(Directory.GetParent(output)!.Parent?.FullName ?? string.Empty, objectName);
            }
            if (string.IsNullOrWhiteSpace(source) || !Directory.Exists(source) ||
                !Directory.EnumerateFiles(source, "posFile_NE.txt", SearchOption.AllDirectories).Any())
            {
                if (Directory.Exists(selected) &&
                    Directory.EnumerateFiles(selected, "posFile_NE.txt", SearchOption.AllDirectories).Any())
                    source = selected;
            }
            if (!string.IsNullOrWhiteSpace(source) && Directory.Exists(source) &&
                Directory.EnumerateFiles(source, "posFile_NE.txt", SearchOption.AllDirectories).Any())
                return (Path.GetFullPath(source), output);
        }
        return null;
    }

    private async Task InspectAsync()
    {
        ResetInspection();
        // Read WPF state only on the owning dispatcher; workers receive plain immutable paths.
        string selectedRoot = Dispatcher.Invoke(() => _root.Text.Trim());
        if (string.IsNullOrWhiteSpace(selectedRoot) || !Directory.Exists(selectedRoot))
        {
            Dispatcher.Invoke(() => MessageBox.Show(this, "Выберите существующую папку с результатами фотограмметрии.",
                "Проверка проблемных блоков", MessageBoxButton.OK, MessageBoxImage.Warning));
            return;
        }
        Dispatcher.Invoke(() => { _inspect.IsEnabled = false; _force.IsEnabled = false; });
        try
        {
            var pooledPaths = await Task.Run(() => ResolvePooledPaths(selectedRoot));
            if (pooledPaths.HasValue)
            {
                var pooled = pooledPaths.Value;
                var pooledInspection = await Task.Run(() =>
                    Hce600PooledResumeInspection.Inspect(pooled.OutputRoot, SetStatusOnUi));
                var review = pooledInspection.Queue.Blocks
                    .Where(block => string.Equals(block.ResumeGuardLabel, "[ДОПРИВЯЗКА]", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                _outputRoot = pooled.OutputRoot;
                _pooledSourceRoot = pooled.SourceRoot;
                UpdateCaptureProfileUi(pooled.SourceRoot);
                _pooledMode = true;
                Dispatcher.Invoke(() =>
                {
                    _inspection = null;
                    _queue = pooledInspection.Queue;
                    _reviewBlocks.Clear();
                    _pooledReviewKeys.Clear();
                    _blocks.Items.Clear();
                    foreach (var block in review)
                    {
                        _pooledReviewKeys.Add(block.Key);
                        _blocks.Items.Add(block.Key + "  |  POOLED  |  " +
                            (block.Error ?? block.ResumeGuardReason ?? "[ДОПРИВЯЗКА]"));
                    }
                    _status.Text = $"Pooled-проверка завершена. Всего блоков: {pooledInspection.Queue.Blocks.Count}; " +
                        $"проблемных NEEDS_REVIEW / ДОПРИВЯЗКА: {_pooledReviewKeys.Count}. " +
                        $"COLMAP: {pooledInspection.ColmapReady}; OpenMVS: {pooledInspection.OpenMvsReady}; " +
                        $"dense: {pooledInspection.DenseReady}; геопривязка QA: {pooledInspection.GeoreferenceReady}. " +
                        "Манифест и прежние результаты не изменялись.";
                });
                return;
            }

            UpdateCaptureProfileUi(selectedRoot);
            string outputRoot = await Task.Run(() => Hce600ResumeArtifactRecovery.ResolveStitchOutputRoot(selectedRoot));
            string graphRoot = Path.Combine(outputRoot, "_IMAGE_TASK_GRAPH");
            var inspection = await Task.Run(() => Hce600ResumeArtifactRecovery.Inspect(graphRoot, SetStatusOnUi));
            var scan = await Task.Run(() =>
            {
                var queue = Hce600ResumeArtifactRecovery.CreateFreshBlockQueue(inspection, 475, 119);
                var blocks = new Dictionary<string, Hce600QueueBlockState>(StringComparer.Ordinal);
                var labels = new List<string>();
                foreach (var block in queue.Blocks)
                {
                    block.Selected = false;
                    var guard = Hce600SelectedBlockRunner.EvaluateResumeGuard(outputRoot, block);
                    if (!string.Equals(guard.Status, "NeedsReview", StringComparison.Ordinal)) continue;
                    blocks.Add(block.Key, block);
                    labels.Add(block.Key + "  |  " + block.ImagePaths.Count + " кадров  |  Требует проверки");
                }
                return (Queue: queue, Blocks: blocks, Labels: labels);
            });
            _outputRoot = outputRoot;
            Dispatcher.Invoke(() =>
            {
                _inspection = inspection;
                _queue = scan.Queue;
                _reviewBlocks.Clear();
                foreach (var pair in scan.Blocks) _reviewBlocks.Add(pair.Key, pair.Value);
                _blocks.Items.Clear();
                foreach (string label in scan.Labels) _blocks.Items.Add(label);
                _status.Text = $"Проверка завершена. Найдено проблемных блоков: {_reviewBlocks.Count}. Прежние очереди и результаты не изменялись.";
                if (_reviewBlocks.Count == 0) _status.Text += " Проблемные блоки, допущенные к пересчёту, не найдены.";
            });
        }
        catch (Exception ex)
        {
            Dispatcher.Invoke(() =>
            {
                _status.Text = "Проверка остановлена без изменений: " + ex.Message;
                MessageBox.Show(this, ex.Message, "Проверка фотограмметрии", MessageBoxButton.OK, MessageBoxImage.Error);
            });
        }
        finally
        {
            Dispatcher.Invoke(() =>
            {
                _inspect.IsEnabled = true;
                _force.IsEnabled = _blocks.Items.Count > 0;
            });
        }
    }

    private void SetStatusOnUi(string message) => InvokeOnUi(() =>
    {
        _stages.Report(message);
        if (!message.StartsWith("[РЕСУРСЫ]", StringComparison.OrdinalIgnoreCase))
            _status.Text = message;
    });

    private async Task ForceAsync()
    {
        if (_pooledMode)
        {
            string[] pooledKeys = Dispatcher.Invoke(() => _blocks.SelectedItems.Cast<string>()
                .Select(text => text.Split(new[] { "  |  " }, StringSplitOptions.None)[0])
                .Where(_pooledReviewKeys.Contains).Distinct(StringComparer.Ordinal).ToArray());
            if (pooledKeys.Length == 0) return;
            if (Dispatcher.Invoke(() => MessageBox.Show(this,
                "Выбранные pooled-блоки будут полностью пересчитаны. Существующие рабочие каталоги сначала копируются в ZIP-архив с SHA-256-проверкой; исходные папки не перемещаются и не удаляются. Новый расчёт использует Spatial + Sequence, исходные E/N/H pose priors и OpenMVS Level 1. Продолжить?",
                "Подтверждение pooled force-rebuild", MessageBoxButton.YesNo, MessageBoxImage.Warning)) != MessageBoxResult.Yes) return;

            _stopAfterCurrentBlock = false;
            _closeWhenIdle = false;
            _isReconstructionRunning = true;
            Dispatcher.Invoke(() => { _force.IsEnabled = false; _inspect.IsEnabled = false; _stop.IsEnabled = true; });
            try
            {
                var progress = new Progress<string>(SetStatusOnUi);
                Hce600CaptureProfile selectedCaptureProfile = GetCaptureProfile();
                string report = await Task.Run(async () => await Hce600BlockStitchEngine.RunPooledAsync(
                    _pooledSourceRoot, _outputRoot, matcherOverlap: 8, maxFeatures: 6000,
                    threads: Math.Clamp(Environment.ProcessorCount, 1, 8), token: CancellationToken.None,
                    progress: progress, stopAfterCurrentBlock: () => _stopAfterCurrentBlock,
                    resumeOnly: true, denseResolutionLevel: 1,
                    selectedBlockKeys: pooledKeys, forceRebuildSelected: true,
                    stageChanged: stage => Dispatcher.Invoke(() => _stages.SetActiveStage(stage)),
                    stageSkipped: stage => Dispatcher.Invoke(() => _stages.SkipStage(stage)),
                    captureProfile: selectedCaptureProfile).ConfigureAwait(false)).ConfigureAwait(true);
                Dispatcher.Invoke(() =>
                {
                    _status.Text = report;
                    if (!_closeWhenIdle)
                        MessageBox.Show(this, report, "Результаты pooled-пересчёта",
                            MessageBoxButton.OK, MessageBoxImage.Information);
                });
                if (!_closeWhenIdle)
                    await InspectAsync();
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() =>
                {
                    _status.Text = "Pooled-пересчёт остановлен: " + ex.Message;
                    MessageBox.Show(this, ex.Message, "Ошибка pooled-пересчёта",
                        MessageBoxButton.OK, MessageBoxImage.Error);
                });
            }
            finally
            {
                Dispatcher.Invoke(() =>
                {
                    _inspect.IsEnabled = true;
                    _force.IsEnabled = _blocks.SelectedItems.Count > 0;
                    FinishReconstruction();
                });
            }
            return;
        }

        var selection = Dispatcher.Invoke(() =>
        {
            if (_inspection == null || _queue == null || _blocks.SelectedItems.Count == 0)
                return (Inspection: (Hce600ResumeArtifactRecovery.InspectionResult?)null,
                    Queue: (Hce600QueueState?)null, Keys: Array.Empty<string>(), Output: string.Empty);
            string[] keys = _blocks.SelectedItems.Cast<string>()
                .Select(text => text.Split(new[] { "  |  " }, StringSplitOptions.None)[0])
                .Where(_reviewBlocks.ContainsKey).Distinct(StringComparer.Ordinal).ToArray();
            return (Inspection: _inspection, Queue: _queue, Keys: keys, Output: _outputRoot);
        });
        if (selection.Inspection == null || selection.Queue == null || selection.Keys.Length == 0) return;
        if (Dispatcher.Invoke(() => MessageBox.Show(this,
            "Сначала прежние облака выбранных блоков будут сохранены в резервные копии и проверены. Затем начнётся новый пересчёт. Прежние результаты и очереди не удаляются. Продолжить?",
            "Подтверждение пересчёта", MessageBoxButton.YesNo, MessageBoxImage.Warning)) != MessageBoxResult.Yes) return;

        _stopAfterCurrentBlock = false;
        _closeWhenIdle = false;
        _isReconstructionRunning = true;
        Dispatcher.Invoke(() => { _force.IsEnabled = false; _inspect.IsEnabled = false; _stop.IsEnabled = true; });
        var outcomes = new List<string>();
        try
        {
            foreach (string key in selection.Keys)
            {
                Hce600QueueBlockState block = Dispatcher.Invoke(() =>
                {
                    foreach (var item in selection.Queue.Blocks) item.Selected = false;
                    _reviewBlocks[key].Selected = true;
                    _status.Text = "Пересчитывается блок " + key + "…";
                    return _reviewBlocks[key];
                });
                var progress = new Progress<string>(message => SetStatusOnUi(key + " — " + message));
                try
                {
                    Hce600CaptureProfile selectedCaptureProfile = GetCaptureProfile();
                    var result = await Task.Run(async () => await Hce600SelectedBlockRunner.ForceRebuildNeedsReviewAsync(
                        selection.Inspection, selection.Queue, key, selection.Output,
                        Math.Clamp(Environment.ProcessorCount, 1, 8), CancellationToken.None, progress,
                        stage => Dispatcher.Invoke(() => _stages.SetActiveStage(stage)),
                        stage => Dispatcher.Invoke(() => _stages.SkipStage(stage)),
                        selectedCaptureProfile).ConfigureAwait(false)).ConfigureAwait(true);
                    outcomes.Add(key + ": " + (result.RoutedLayer == "WORKING" ? "прошёл проверку" :
                        result.RoutedLayer == "OVERVIEW" ? "сохранён для просмотра" : "требует дополнительной проверки"));
                    Dispatcher.Invoke(() =>
                    {
                        string? item = _blocks.Items.Cast<string>().FirstOrDefault(value =>
                            value.StartsWith(key + "  |  ", StringComparison.Ordinal));
                        if (item != null) _blocks.Items.Remove(item);
                        _reviewBlocks.Remove(key);
                    });
                }
                catch (Exception ex)
                {
                    outcomes.Add(key + ": не удалось пересчитать; " + ex.Message);
                }
                if (_stopAfterCurrentBlock)
                {
                    outcomes.Add("Остановка запрошена: следующие блоки не запускались.");
                    break;
                }
            }
            string summary = "Пересчёт завершён.\n" + string.Join("\n", outcomes) +
                "\nПрежние результаты и очереди сохранены.";
            Dispatcher.Invoke(() =>
            {
                _status.Text = summary;
                if (!_closeWhenIdle)
                    MessageBox.Show(this, summary, "Результаты пересчёта", MessageBoxButton.OK,
                        outcomes.Any(value => value.Contains("не удалось пересчитать", StringComparison.Ordinal))
                            ? MessageBoxImage.Warning : MessageBoxImage.Information);
            });
        }
        finally
        {
            Dispatcher.Invoke(() =>
            {
                _inspect.IsEnabled = true;
                _force.IsEnabled = _blocks.SelectedItems.Count > 0;
                FinishReconstruction();
            });
        }
    }
}