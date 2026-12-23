using ExpertNormCAD.Core;
using Microsoft.Win32;
using System;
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
    private readonly TextBlock _status = new() { Text = "Выберите исходную папку HCE600 и каталог результатов.",
        TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightSteelBlue, Margin = new Thickness(0, 8, 0, 8) };
    private readonly Button _run = new() { Content = "Пересобрать сетку блоков", Padding = new Thickness(12, 7, 12, 7),
        Background = new SolidColorBrush(Color.FromRgb(124, 45, 18)), Foreground = Brushes.White };
    private CancellationTokenSource? _cancellation;

    public Hce600PooledReplanWindow()
    {
        Title = "Replan pooled blocks — явная пересборка плана";
        Width = 760; Height = 310; MinWidth = 680; MinHeight = 280;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(15, 23, 42));
        Foreground = Brushes.White;
        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = "Исходная папка HCE600 / ImageTask", FontWeight = FontWeights.SemiBold });
        root.Children.Add(BuildFolderRow(_source, "Выбрать исходную папку"));
        root.Children.Add(new TextBlock { Text = "Каталог результатов pooled", FontWeight = FontWeights.SemiBold });
        root.Children.Add(BuildFolderRow(_output, "Выбрать каталог результатов"));
        root.Children.Add(new TextBlock { Text = "Операция только пересобирает сетку блоков и сохраняет отчёт. COLMAP/OpenMVS не запускаются; старые block workspaces не удаляются.", TextWrapping = TextWrapping.Wrap, Foreground = Brushes.LightGray, Margin = new Thickness(0, 4, 0, 6) });
        root.Children.Add(_status);
        _run.Click += async (_, _) => await RunReplanAsync();
        root.Children.Add(_run);
        Content = root;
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

    private async Task RunReplanAsync()
    {
        if (string.IsNullOrWhiteSpace(_source.Text) || !System.IO.Directory.Exists(_source.Text) ||
            string.IsNullOrWhiteSpace(_output.Text))
        {
            MessageBox.Show(this, "Укажите существующую исходную папку HCE600 и каталог результатов.",
                "Replan pooled blocks", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (MessageBox.Show(this,
            "Подтвердите явную пересборку pooled-плана в указанном отдельном каталоге. Предыдущий pooled v2 manifest будет скопирован в versioned history с SHA-256. HCE600_Stitch_Current, HCE600_Stitch_Pooled, legacy queue-state.json и существующие block workspaces не изменяются. Продолжить?",
            "Подтверждение Replan", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        _run.IsEnabled = false;
        _cancellation = new CancellationTokenSource();
        try
        {
            var progress = new Progress<string>(message => _status.Text = message);
            string report = await Hce600BlockStitchEngine.ReplanPooledBlocksAsync(
                _source.Text.Trim(), _output.Text.Trim(), _cancellation.Token, progress);
            _status.Text = "Replan завершён. Отчёт: " + report;
            MessageBox.Show(this, "Новая сетка pooled-блоков сохранена. Отчёт:\n" + report,
                "Replan завершён", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            _status.Text = "Replan отменён. Исходные block workspaces сохранены.";
        }
        catch (Exception ex)
        {
            _status.Text = "Replan не выполнен: " + ex.Message;
            MessageBox.Show(this, ex.Message, "Ошибка Replan", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _cancellation.Dispose();
            _cancellation = null;
            _run.IsEnabled = true;
        }
    }
}
