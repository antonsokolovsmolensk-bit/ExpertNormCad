using ExpertNormCAD.Core;
using Microsoft.Win32;
using System;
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
    private readonly ListBox _blocks = new() { MinHeight = 180, MaxHeight = 320, SelectionMode = SelectionMode.Extended,
        Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)), Foreground = Brushes.White };
    private readonly TextBlock _status = new() { Text = "Выберите папку HCE600_Stitch_Current и выполните проверку блоков.",
        TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSteelBlue, Margin = new Thickness(0, 8, 0, 8) };
    private readonly Button _inspect = new() { Content = "Проверить NEEDS_REVIEW", Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _force = new() { Content = "Архивировать и пересчитать выбранный блок", Padding = new Thickness(12, 7, 12, 7),
        Background = new SolidColorBrush(Color.FromRgb(127, 29, 29)), Foreground = Brushes.White, IsEnabled = false };
    private Hce600ResumeArtifactRecovery.InspectionResult? _inspection;
    private Hce600QueueState? _queue;
    private string _outputRoot = string.Empty;
    private readonly Dictionary<string, Hce600QueueBlockState> _reviewBlocks = new(StringComparer.Ordinal);

    public Hce600ForceRebuildWindow()
    {
        Title = "HCE600 — безопасный Force-rebuild NEEDS_REVIEW";
        Width = 820; Height = 590; MinWidth = 700; MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(15, 23, 42)); Foreground = Brushes.White;
        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = "Папка HCE600_Stitch_Current / папка результатов", FontWeight = FontWeights.SemiBold });
        var row = new DockPanel();
        var browse = new Button { Content = "Обзор…", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(8, 4, 0, 8),
            ToolTip = "Выбрать существующую папку HCE600_Stitch_Current или папку результатов." };
        browse.Click += (_, _) =>
        {
            var dialog = new OpenFolderDialog { Title = "Выберите HCE600_Stitch_Current или папку результатов", Multiselect = false };
            if (dialog.ShowDialog(this) == true) { _root.Text = dialog.FolderName; ResetInspection(); }
        };
        DockPanel.SetDock(browse, Dock.Right); row.Children.Add(browse); row.Children.Add(_root);
        root.Children.Add(row);
        root.Children.Add(new TextBlock { Text = "Блоки, классифицированные Resume Guard как NEEDS_REVIEW (можно выбрать несколько; пересчёт выполняется последовательно):",
            FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 4) });
        root.Children.Add(_blocks);
        root.Children.Add(new TextBlock { Text = "Порядок операции: versioned backup → manifest SHA-256 → проверка архива → сохранение прежнего workspace → изолированный Spatial/Sequence/pose-priors pipeline → OpenMVS CPU Level 1 → QA.",
            TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray, Margin = new Thickness(0, 8, 0, 4) });
        root.Children.Add(_status);
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        _inspect.Click += async (_, _) => await InspectAsync();
        _force.Click += async (_, _) => await ForceAsync();
        actions.Children.Add(_inspect); actions.Children.Add(_force); root.Children.Add(actions);
        Content = root;
        _blocks.SelectionChanged += (_, _) => _force.IsEnabled = _blocks.SelectedItems.Count > 0;
    }

    private void ResetInspection()
    {
        _inspection = null; _queue = null; _reviewBlocks.Clear(); _blocks.Items.Clear(); _force.IsEnabled = false;
    }

    private async Task InspectAsync()
    {
        ResetInspection();
        if (string.IsNullOrWhiteSpace(_root.Text) || !Directory.Exists(_root.Text))
        {
            MessageBox.Show(this, "Выберите существующую папку HCE600_Stitch_Current или результатов.",
                "Force-rebuild", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _inspect.IsEnabled = false;
        try
        {
            _outputRoot = await Task.Run(() => Hce600ResumeArtifactRecovery.ResolveStitchOutputRoot(_root.Text.Trim()));
            string graphRoot = Path.Combine(_outputRoot, "_IMAGE_TASK_GRAPH");
            _inspection = await Task.Run(() => Hce600ResumeArtifactRecovery.Inspect(graphRoot,
                message => Dispatcher.Invoke(() => _status.Text = message)));
            _queue = Hce600ResumeArtifactRecovery.CreateFreshBlockQueue(_inspection, 475, 119);
            foreach (var block in _queue.Blocks)
            {
                block.Selected = false;
                var guard = Hce600SelectedBlockRunner.EvaluateResumeGuard(_outputRoot, block);
                if (!string.Equals(guard.Status, "NeedsReview", StringComparison.Ordinal)) continue;
                _reviewBlocks.Add(block.Key, block);
                _blocks.Items.Add(block.Key + "  |  " + block.ImagePaths.Count + " кадров  |  " + guard.Message);
            }
            _status.Text = $"Проверка завершена. Найдено NEEDS_REVIEW: {_reviewBlocks.Count}. Исходные task DB, posFile_NE.txt и старые очереди открывались только для чтения.";
            if (_reviewBlocks.Count == 0) _status.Text += " Пересчёт не требуется или нет блоков, безопасно допущенных к Force-rebuild.";
        }
        catch (Exception ex)
        {
            _status.Text = "Проверка остановлена без изменений: " + ex.Message;
            MessageBox.Show(this, ex.Message, "Проверка HCE600", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { _inspect.IsEnabled = true; }
    }

    private async Task ForceAsync()
    {
        if (_inspection == null || _queue == null || _blocks.SelectedItems.Count == 0) return;
        string[] keys = _blocks.SelectedItems.Cast<string>()
            .Select(text => text.Split(new[] { "  |  " }, StringSplitOptions.None)[0])
            .Where(_reviewBlocks.ContainsKey).Distinct(StringComparer.Ordinal).ToArray();
        if (keys.Length == 0) return;
        if (MessageBox.Show(this,
            "Подтвердите Force-rebuild для " + keys.Length + " блок(а/ов): " + string.Join(", ", keys) +
            ". Каждый блок обрабатывается отдельно: внешний versioned backup → SHA-256 verification → новый изолированный run root. Исходные workspace и legacy queues остаются без изменений. Продолжить?",
            "Подтверждение Force-rebuild", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

        _force.IsEnabled = false; _inspect.IsEnabled = false;
        var outcomes = new List<string>();
        try
        {
            foreach (string key in keys)
            {
                foreach (var item in _queue.Blocks) item.Selected = false;
                _reviewBlocks[key].Selected = true;
                _status.Text = "Force-rebuild " + key + "…";
                var progress = new Progress<string>(message => _status.Text = key + " — " + message);
                try
                {
                    var result = await Hce600SelectedBlockRunner.ForceRebuildNeedsReviewAsync(
                        _inspection, _queue, key, _outputRoot, Math.Clamp(Environment.ProcessorCount, 1, 8),
                        CancellationToken.None, progress);
                    outcomes.Add(key + ": " + result.RoutedLayer + " — " + result.Workspace);
                    _blocks.Items.Remove(_blocks.Items.Cast<string>().FirstOrDefault(x =>
                        x.StartsWith(key + "  |  ", StringComparison.Ordinal)));
                    _reviewBlocks.Remove(key);
                }
                catch (Exception ex)
                {
                    outcomes.Add(key + ": ERROR — " + ex.Message);
                }
            }
            _status.Text = "Force-rebuild завершён.\n" + string.Join("\n", outcomes) +
                "\nИсходные workspace и legacy queues сохранены без изменений.";
            MessageBox.Show(this, _status.Text, "Force-rebuild: результаты", MessageBoxButton.OK,
                outcomes.Any(x => x.Contains(": ERROR", StringComparison.Ordinal))
                    ? MessageBoxImage.Warning : MessageBoxImage.Information);
        }
        finally
        {
            _inspect.IsEnabled = true;
            _force.IsEnabled = _blocks.SelectedItems.Count > 0;
        }
    }
}}
