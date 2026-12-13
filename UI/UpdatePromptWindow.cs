using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace ExpertNormCAD
{
    public sealed class UpdatePromptWindow : Window
    {
        public bool InstallRequested { get; private set; }

        public UpdatePromptWindow(string version, string notes)
        {
            Title = "Новое обновление ExpertNormCAD";
            Width = 620;
            Height = 410;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = Brushes.Transparent;
            ShowInTaskbar = false;

            var border = new Border
            {
                CornerRadius = new CornerRadius(18),
                BorderBrush = new SolidColorBrush(Color.FromRgb(212, 175, 85)),
                BorderThickness = new Thickness(1.5),
                Background = new LinearGradientBrush(Color.FromRgb(14, 25, 43), Color.FromRgb(24, 42, 62), 90),
                Padding = new Thickness(22),
                Effect = new DropShadowEffect { BlurRadius = 24, ShadowDepth = 5, Opacity = .35 }
            };
            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            border.Child = root;
            Content = border;

            var body = new Grid();
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetRow(body, 0);
            root.Children.Add(body);

            var artwork = UpdateProgressWindow.BuildHolidayArtwork();
            Grid.SetColumn(artwork, 0);
            body.Children.Add(artwork);

            var text = new StackPanel { Margin = new Thickness(18, 12, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(text, 1);
            body.Children.Add(text);
            text.Children.Add(new TextBlock
            {
                Text = "Праздничное обновление!",
                Foreground = new SolidColorBrush(Color.FromRgb(241, 202, 111)),
                FontSize = 13,
                FontWeight = FontWeights.SemiBold
            });
            text.Children.Add(new TextBlock
            {
                Text = "Доступна новая версия",
                Foreground = Brushes.White,
                FontSize = 22,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 5, 0, 2)
            });
            text.Children.Add(new TextBlock
            {
                Text = "ExpertNormCAD " + version,
                Foreground = new SolidColorBrush(Color.FromRgb(147, 197, 253)),
                FontSize = 14,
                Margin = new Thickness(0, 0, 0, 14)
            });
            text.Children.Add(new TextBlock
            {
                Text = "Что нового:",
                Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 5)
            });
            var notesBox = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(55, 2, 6, 23)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10),
                MaxHeight = 115
            };
            notesBox.Child = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(notes) ? "Исправления и улучшения программы." : notes,
                    Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap
                }
            };
            text.Children.Add(notesBox);

            var footer = new DockPanel { Margin = new Thickness(0, 16, 0, 0), LastChildFill = false };
            Grid.SetRow(footer, 1);
            root.Children.Add(footer);
            var hint = new TextBlock
            {
                Text = "Установка пройдёт автоматически. Программа перезапустится.",
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center
            };
            DockPanel.SetDock(hint, Dock.Left);
            footer.Children.Add(hint);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            DockPanel.SetDock(buttons, Dock.Right);
            footer.Children.Add(buttons);
            var later = new Button
            {
                Content = "Позже",
                Padding = new Thickness(18, 9, 18, 9),
                Margin = new Thickness(0, 0, 8, 0),
                Background = new SolidColorBrush(Color.FromRgb(51, 65, 85)),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(71, 85, 105))
            };
            later.Click += (_, _) => { InstallRequested = false; DialogResult = false; };
            buttons.Children.Add(later);
            var install = new Button
            {
                Content = "⬇  Скачать и установить",
                Padding = new Thickness(18, 9, 18, 9),
                Background = new SolidColorBrush(Color.FromRgb(5, 150, 105)),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(52, 211, 153)),
                FontWeight = FontWeights.SemiBold
            };
            install.Click += (_, _) => { InstallRequested = true; DialogResult = true; };
            buttons.Children.Add(install);
        }
    }
}
