using ExpertNormCAD.Engines;
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace ExpertNormCAD
{
    /// <summary>
    /// Небольшое окно прогресса обновления. Не блокирует главный поток и показывает
    /// фактический прогресс загрузки, когда сервер сообщает размер файла.
    /// </summary>
    public sealed class UpdateProgressWindow : Window
    {
        private readonly TextBlock _stage;
        private readonly TextBlock _details;
        private readonly ProgressBar _progress;
        private readonly TextBlock _percent;

        public UpdateProgressWindow(string version)
        {
            Title = "Обновление ExpertNormCAD";
            Width = 590;
            Height = 330;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;

            var outer = new Border
            {
                CornerRadius = new CornerRadius(18),
                BorderBrush = new SolidColorBrush(Color.FromRgb(212, 175, 85)),
                BorderThickness = new Thickness(1.5),
                Background = new LinearGradientBrush(Color.FromRgb(14, 25, 43), Color.FromRgb(24, 42, 62), 90),
                Padding = new Thickness(22)
            };
            var root = new Grid();
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            outer.Child = root;
            Content = outer;

            var artwork = BuildHolidayArtwork();
            Grid.SetColumn(artwork, 0);
            root.Children.Add(artwork);

            var content = new StackPanel { Margin = new Thickness(18, 8, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(content, 1);
            root.Children.Add(content);

            content.Children.Add(new TextBlock
            {
                Text = "Обновление ExpertNormCAD",
                Foreground = Brushes.White,
                FontSize = 21,
                FontWeight = FontWeights.SemiBold
            });
            content.Children.Add(new TextBlock
            {
                Text = "Версия " + version,
                Foreground = new SolidColorBrush(Color.FromRgb(241, 202, 111)),
                FontSize = 13,
                Margin = new Thickness(0, 5, 0, 18)
            });

            _stage = new TextBlock
            {
                Text = "Подготавливаем обновление…",
                Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                FontSize = 14,
                TextWrapping = TextWrapping.Wrap,
                MinHeight = 38
            };
            content.Children.Add(_stage);

            _progress = new ProgressBar
            {
                Height = 10,
                Minimum = 0,
                Maximum = 100,
                IsIndeterminate = true,
                Margin = new Thickness(0, 13, 0, 7),
                Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153)),
                Background = new SolidColorBrush(Color.FromRgb(51, 65, 85))
            };
            content.Children.Add(_progress);

            _details = new TextBlock
            {
                Text = "Связываемся с сервером обновлений",
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                FontSize = 11
            };
            content.Children.Add(_details);

            _percent = new TextBlock
            {
                Text = "Пожалуйста, подождите",
                Foreground = new SolidColorBrush(Color.FromRgb(241, 202, 111)),
                FontSize = 12,
                Margin = new Thickness(0, 15, 0, 0)
            };
            content.Children.Add(_percent);
        }

        public void SetProgress(UpdateProgress update)
        {
            _stage.Text = update.Stage;
            if (update.TotalBytes is > 0)
            {
                double percent = Math.Clamp(update.BytesReceived * 100.0 / update.TotalBytes.Value, 0, 100);
                _progress.IsIndeterminate = false;
                _progress.Value = percent;
                _percent.Text = percent.ToString("0") + "%";
                _details.Text = FormatBytes(update.BytesReceived) + " из " + FormatBytes(update.TotalBytes.Value);
            }
            else
            {
                _progress.IsIndeterminate = true;
                _percent.Text = "Выполняется…";
                _details.Text = update.BytesReceived > 0 ? FormatBytes(update.BytesReceived) + " получено" : "Пожалуйста, подождите";
            }
        }

        private static string FormatBytes(long bytes)
        {
            return bytes >= 1024L * 1024L
                ? (bytes / 1024d / 1024d).ToString("0.0") + " МБ"
                : (bytes / 1024d).ToString("0") + " КБ";
        }

        internal static FrameworkElement BuildHolidayArtwork()
        {
            var canvas = new Canvas { Width = 170, Height = 220, VerticalAlignment = VerticalAlignment.Center };
            var halo = new Ellipse
            {
                Width = 148, Height = 148, Fill = new SolidColorBrush(Color.FromArgb(25, 255, 255, 255)),
                Stroke = new SolidColorBrush(Color.FromArgb(35, 255, 255, 255)), StrokeThickness = 1
            };
            AddAt(canvas, halo, 11, 30);

            var tree = new Canvas { Width = 120, Height = 166, RenderTransformOrigin = new Point(.5, .5) };
            tree.RenderTransform = new RotateTransform(0);
            AddAt(canvas, tree, 25, 39);

            tree.Children.Add(new Polygon
            {
                Points = new PointCollection
                {
                    new Point(60, 3), new Point(19, 61), new Point(43, 55), new Point(8, 111),
                    new Point(45, 99), new Point(0, 151), new Point(120, 151), new Point(75, 99),
                    new Point(112, 111), new Point(77, 55), new Point(101, 61)
                },
                Fill = new LinearGradientBrush(Color.FromRgb(34, 197, 94), Color.FromRgb(5, 110, 75), 90),
                Stroke = new SolidColorBrush(Color.FromRgb(167, 243, 208)), StrokeThickness = 1.2
            });

            var trunk = new Rectangle
            {
                Width = 18, Height = 22, Fill = new SolidColorBrush(Color.FromRgb(139, 90, 43)),
                RadiusX = 3, RadiusY = 3
            };
            AddAt(tree, trunk, 51, 143);
            AddBauble(tree, 43, 55, "#F87171");
            AddBauble(tree, 76, 78, "#FBBF24");
            AddBauble(tree, 35, 103, "#60A5FA");
            AddBauble(tree, 83, 119, "#F472B6");
            AddBauble(tree, 59, 88, "#FDE68A");

            var star = new TextBlock { Text = "★", FontSize = 27, Foreground = new SolidColorBrush(Color.FromRgb(253, 224, 71)) };
            AddAt(tree, star, 48, -20);

            if (tree.RenderTransform is RotateTransform spin)
            {
                spin.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, new Duration(TimeSpan.FromSeconds(16)))
                {
                    RepeatBehavior = RepeatBehavior.Forever
                });
            }

            var santaOrbit = new Canvas { Width = 170, Height = 170, RenderTransformOrigin = new Point(.5, .5) };
            santaOrbit.RenderTransform = new RotateTransform(0);
            var santa = new TextBlock { Text = "🎅", FontSize = 27 };
            AddAt(santaOrbit, santa, 69, -1);
            canvas.Children.Add(santaOrbit);
            if (santaOrbit.RenderTransform is RotateTransform orbit)
            {
                orbit.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, new Duration(TimeSpan.FromSeconds(8)))
                {
                    RepeatBehavior = RepeatBehavior.Forever
                });
            }

            var greeting = new TextBlock
            {
                Text = "Счастливых обновлений!",
                Foreground = new SolidColorBrush(Color.FromRgb(241, 202, 111)),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Width = 170,
                TextAlignment = TextAlignment.Center
            };
            AddAt(canvas, greeting, 0, 204);
            return canvas;
        }

        private static void AddBauble(Canvas tree, double x, double y, string color)
        {
            var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(color)!;
            var bauble = new Ellipse
            {
                Width = 9, Height = 9, Fill = brush,
                Stroke = new SolidColorBrush(Color.FromArgb(170, 255, 255, 255)), StrokeThickness = 1
            };
            AddAt(tree, bauble, x, y);
        }

        private static void AddAt(Canvas canvas, UIElement element, double left, double top)
        {
            Canvas.SetLeft(element, left);
            Canvas.SetTop(element, top);
            canvas.Children.Add(element);
        }
    }
}
