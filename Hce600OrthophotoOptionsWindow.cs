using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ExpertNormCAD;

public sealed class Hce600OrthophotoOptionsWindow : Window
{
    public const string TexturedMeshMode = "textured-mesh";
    public const string ColoredPointCloudMode = "colored-point-cloud";
    private readonly ComboBox _sourceMode;
    private readonly TextBox _pixelSize;
    public string SourceMode => _sourceMode.SelectedValue as string ?? ColoredPointCloudMode;
    public double PixelSize { get; private set; } = 0.02;

    public Hce600OrthophotoOptionsWindow()
    {
        Title = "Параметры ортофотоплана HCE600";
        Width = 560; Height = 330; MinWidth = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Background = new SolidColorBrush(Color.FromRgb(11, 18, 32));
        Foreground = Brushes.White;
        var root = new StackPanel { Margin = new Thickness(22) };
        root.Children.Add(new TextBlock
        {
            Text = "ПОСТРОЕНИЕ ОРТОФОТОПЛАНА", FontSize = 19, FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(103, 232, 249)), Margin = new Thickness(0, 0, 0, 16)
        });
        root.Children.Add(new TextBlock { Text = "Источник изображения", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 5) });
        _sourceMode = new ComboBox { Height = 34, Margin = new Thickness(0, 0, 0, 14), SelectedValuePath = "Tag" };
        _sourceMode.Items.Add(new ComboBoxItem { Content = "Текстурированная PLY-модель (грани + текстуры)", Tag = TexturedMeshMode });
        _sourceMode.Items.Add(new ComboBoxItem { Content = "Плотное цветное облако PLY (scene_dense_geo / единая сцена)", Tag = ColoredPointCloudMode });
        _sourceMode.SelectedIndex = 1;
        root.Children.Add(_sourceMode);
        root.Children.Add(new TextBlock { Text = "Размер пикселя / GSD (метры на пиксель)", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 5) });
        _pixelSize = new TextBox
        {
            Text = "0.02", Height = 34, Padding = new Thickness(8, 5, 8, 5), FontSize = 15,
            ToolTip = "Например, 0,02 м/пиксель — 2 см на пиксель. При превышении безопасного размера растра фактический GSD будет автоматически увеличен."
        };
        root.Children.Add(_pixelSize);
        root.Children.Add(new TextBlock
        {
            Text = "Координаты E/N переносятся без пересчёта. TIFF, TFW и TAB сохраняются отдельно от рабочих очередей HCE600.",
            TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            Margin = new Thickness(0, 12, 0, 14)
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "Отмена", Padding = new Thickness(18, 8, 18, 8), Margin = new Thickness(0, 0, 8, 0) };
        cancel.Click += (_, _) => DialogResult = false;
        var build = new Button { Content = "Выбрать источник…", Padding = new Thickness(18, 8, 18, 8),
            Background = new SolidColorBrush(Color.FromRgb(14, 116, 144)), Foreground = Brushes.White, FontWeight = FontWeights.Bold };
        build.Click += (_, _) =>
        {
            string value = _pixelSize.Text.Trim().Replace(',', '.');
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double pixel) ||
                !double.IsFinite(pixel) || pixel <= 0 || pixel > 1000)
            {
                MessageBox.Show(this, "Введите положительный размер пикселя в метрах, например 0,02.",
                    "Параметры ортофотоплана", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            PixelSize = pixel;
            DialogResult = true;
        };
        buttons.Children.Add(cancel); buttons.Children.Add(build); root.Children.Add(buttons);
        Content = root;
    }

    protected override void OnInitialized(EventArgs e)
    {
        base.OnInitialized(e);
        if (_sourceMode.SelectedItem is ComboBoxItem item) _sourceMode.SelectedValue = item.Tag;
    }
}
