using ExpertNormCAD.Core;
using Microsoft.Win32;
using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ExpertNormCAD;

/// <summary>Explicit plan-only pooled replan dialog; no reconstruction is started here.</summary>
public sealed class Hce600PooledReplanWindow : Window
{
    private readonly TextBox _source = new() { MinWidth = 540, Height = 28, Margin = new Thickness(0, 4, 0, 8) };
    private readonly TextBox _output = new() { MinWidth = 540, Height = 28, Margin = new Thickness(0, 4, 0, 8) };
    private readonly CheckBox _smartFilter = new() { Content = "Умная фильтрация дублей и завала вешки перед расчётом", Margin = new Thickness(0, 8, 0, 6), IsChecked = true };
    private readonly TextBox _duplicateStep = new() { Width = 70, Height = 26, Text = "0.45", Margin = new Thickness(6, 0, 18, 0) };
    private readonly TextBox _duplicateYaw = new() { Width = 70, Height = 26, Text = "10", Margin = new Thickness(6, 0, 18, 0) };
    private readonly TextBox _maxTilt = new() { Width = 70, Height = 26, Text = "25", Margin = new Thickness(6, 0, 0, 0) };
    private readonly TextBlock _status = new() { Text = "Выберите папку исходных снимков и папку для новой сетки блоков.",
        TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSteelBlue, Margin = new Thickness(0, 8, 0, 8) };
    private readonly Button _run = new() { Content = "Пересобрать сетку блоков", Padding = new Thickness(12, 7, 12, 7),
        Background = new SolidColorBrush(Color.FromRgb(124, 45, 18)), Foreground = Brushes.White };
    private CancellationTokenSource? _cancellation;
    public bool IsReplanning => _cancellation != null;

    public Hce600PooledReplanWindow()
    {
        Title = "Пересборка сетки блоков";
        Width = 780; Height = 440; MinWidth = 700; MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(15, 23, 42));
        Foreground = Brushes.White;
        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = "Папка исходных снимков", FontWeight = FontWeights.SemiBold });
        root.Children.Add(BuildFolderRow(_source, "Выбрать папку исходных снимков"));
        root.Children.Add(new TextBlock { Text = "Папка для новой сетки блоков", FontWeight = FontWeights.SemiBold });
        root.Children.Add(BuildFolderRow(_output, "Выбрать папку для новой сетки"));
        var saved = AppSettingsManager.Current;
        _smartFilter.IsChecked = saved.Hce600SmartFrameFilteringEnabled;
        _duplicateStep.Text = saved.Hce600DuplicateStepMeters.ToString(CultureInfo.InvariantCulture);
        _duplicateYaw.Text = saved.Hce600DuplicateYawDegrees.ToString(CultureInfo.InvariantCulture);
        _maxTilt.Text = saved.Hce600MaxPoleTiltDegrees.ToString(CultureInfo.InvariantCulture);
        root.Children.Add(new TextBlock { Text = "ПРЕДВАРИТЕЛЬНАЯ ФИЛЬТРАЦИЯ HCE600", FontWeight = FontWeights.SemiBold, Foreground = Brushes.LightSkyBlue, Margin = new Thickness(0, 8, 0, 2) });
        root.Children.Add(_smartFilter);
        var thresholds = new WrapPanel { Margin = new Thickness(0, 2, 0, 6) };
        thresholds.Children.Add(new TextBlock { Text = "Шаг дубля (м):", VerticalAlignment = VerticalAlignment.Center });
        thresholds.Children.Add(_duplicateStep);
        thresholds.Children.Add(new TextBlock { Text = "Поворот (°):", VerticalAlignment = VerticalAlignment.Center });
        thresholds.Children.Add(_duplicateYaw);
        thresholds.Children.Add(new TextBlock { Text = "Наклон вешки (°):", VerticalAlignment = VerticalAlignment.Center });
        thresholds.Children.Add(_maxTilt);
        root.Children.Add(thresholds);
        root.Children.Add(new TextBlock { Text = "Фильтр проверяет стояночные дубли, наклон, GNSS и резкость/экспозицию. Исходные файлы не удаляются; параметры сохраняются в настройках HCE600.", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray, Margin = new Thickness(0, 4, 0, 6) });
        root.Children.Add(new TextBlock { Text = "Заново разбить объект на крупные блоки по новым правилам. Прежние очереди и результаты не удаляются.", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray, Margin = new Thickness(0, 4, 0, 6) });
        root.Children.Add(_status);
        _run.Click += async (_, _) => await RunReplanAsync();
        _run.ToolTip = "Заново разбить объект на крупные блоки по новым правилам. Прежние очереди и результаты не удаляются.";
        root.Children.Add(_run);
        Content = root;
        Closing += (_, e) =>
        {
            if (_cancellation == null) return;
            e.Cancel = true;
            MessageBox.Show(this,
                "Пересборка сетки ещё выполняется. Окно останется открытым до завершения операции; можно свободно переключаться на другие окна ExpertNormCAD.",
                "Пересборка сетки блоков", MessageBoxButton.OK, MessageBoxImage.Information);
        };
    }

    private UIElement BuildFolderRow(TextBox target, string title)
    {
        var row = new DockPanel();
        var browse = new Button { Content = "Обзор…", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(8, 4, 0, 8),
            ToolTip = title };
        browse.Click += (_, _) =>
        {
            var dialog = new OpenFolderDialog { Title = title, Multiselect = false };
            if (dialog.ShowDialog(this) == true) target.Text = dialog.FolderName;
        };
        DockPanel.SetDock(browse, Dock.Right);
        row.Children.Add(browse);
        row.Children.Add(target);
        return row;
    }

    private void SetStatusOnUi(string message)
    {
        if (Dispatcher.CheckAccess()) _status.Text = message;
        else Dispatcher.Invoke(() => _status.Text = message);
    }

    private async Task RunReplanAsync()
    {
        if (string.IsNullOrWhiteSpace(_source.Text) || !System.IO.Directory.Exists(_source.Text) ||
            string.IsNullOrWhiteSpace(_output.Text))
        {
            MessageBox.Show(this, "Укажите существующую папку исходных снимков и папку для новой сетки.",
                "Пересборка сетки блоков", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!double.TryParse(_duplicateStep.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double duplicateStep) ||
            !double.TryParse(_duplicateYaw.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double duplicateYaw) ||
            !double.TryParse(_maxTilt.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double maxTilt))
        {
            MessageBox.Show(this, "Пороги фильтра должны быть числами (десятичный разделитель — точка).", "Параметры фильтра", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try { new Hce600SmartFrameFilter.Options(_smartFilter.IsChecked == true, duplicateStep, duplicateYaw, maxTilt).Validate(); }
        catch (ArgumentOutOfRangeException ex)
        {
            MessageBox.Show(this, ex.Message, "Параметры фильтра", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (MessageBox.Show(this,
            "Подтвердите пересборку сетки блоков. Прежние очереди и результаты останутся на месте; новая сетка будет записана в выбранную отдельную папку. Продолжить?",
            "Подтверждение пересборки", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        string sourcePath = _source.Text.Trim();
        string outputPath = _output.Text.Trim();
        AppSettingsManager.Current.Hce600SmartFrameFilteringEnabled = _smartFilter.IsChecked == true;
        AppSettingsManager.Current.Hce600DuplicateStepMeters = duplicateStep;
        AppSettingsManager.Current.Hce600DuplicateYawDegrees = duplicateYaw;
        AppSettingsManager.Current.Hce600MaxPoleTiltDegrees = maxTilt;
        AppSettingsManager.Save();
        _run.IsEnabled = false;
        _cancellation = new CancellationTokenSource();
        try
        {
            var progress = new Progress<string>(message => SetStatusOnUi(message));
            string report = await Hce600BlockStitchEngine.ReplanPooledBlocksAsync(
                sourcePath, outputPath, _cancellation.Token, progress);
            _status.Text = "Новая сетка блоков построена. Отчёт сохранён: " + report;
            MessageBox.Show(this, "Новая сетка блоков сохранена. Отчёт:\n" + report,
                "Пересборка завершена", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException) { _status.Text = "Пересборка отменена. Прежние очереди и результаты сохранены."; }
        catch (Exception ex)
        {
            _status.Text = "Не удалось пересобрать сетку: " + ex.Message;
            MessageBox.Show(this, ex.Message, "Ошибка пересборки", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _cancellation.Dispose();
            _cancellation = null;
            _run.IsEnabled = true;
        }
    }
}