using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ExpertNormCAD
{
    /// <summary>Лёгкое встроенное окно курса; не загружает проектные данные и растры.</summary>
    public sealed class TrainingGuideWindow : Window
    {
        private readonly ListBox _topics;
        private readonly TextBlock _title;
        private readonly TextBlock _body;
        private readonly WrapPanel _diagram;

        public TrainingGuideWindow(string? topicHint = null)
        {
            Title = "🎓 Полный справочник и курс ExpertNormCAD";
            Width = 1180; Height = 800; MinWidth = 900; MinHeight = 620;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new SolidColorBrush(Color.FromRgb(11, 18, 32));
            Foreground = Brushes.White;

            var root = new Grid { Margin = new Thickness(16) };
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(310) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new DockPanel { Margin = new Thickness(0, 0, 14, 0) };
            var intro = new TextBlock { Text = "КРАТКИЙ КУРС\nВыберите тему слева. Здесь — назначение инструмента, порядок действий и контроль результата.", TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)), Margin = new Thickness(2, 0, 2, 12) };
            DockPanel.SetDock(intro, Dock.Top); left.Children.Add(intro);
            _topics = new ListBox { ItemsSource = ExpertNormCAD.Engines.HelpContent.Training, DisplayMemberPath = "Title", Background = new SolidColorBrush(Color.FromRgb(22, 32, 49)), Foreground = Brushes.White, BorderBrush = new SolidColorBrush(Color.FromRgb(51, 65, 85)), FontSize = 12.5, Padding = new Thickness(5) };
            _topics.SelectionChanged += (_, _) => ShowSelectedTopic(); left.Children.Add(_topics);
            Grid.SetColumn(left, 0); root.Children.Add(left);

            var content = new DockPanel { Margin = new Thickness(4, 0, 0, 0) };
            var footer = new TextBlock { Text = "Подсказки у кнопок показывают краткое назначение; значок ⓘ открывает тематическую инструкцию. Этот справочник описывает всю программу, а не только последние добавленные инструменты.", TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(125, 211, 252)), Margin = new Thickness(0, 12, 0, 0) };
            DockPanel.SetDock(footer, Dock.Bottom); content.Children.Add(footer);
            var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var stack = new StackPanel();
            _title = new TextBlock { FontSize = 24, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(103, 232, 249)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) };
            stack.Children.Add(_title);
            _diagram = new WrapPanel { Margin = new Thickness(0, 0, 0, 18) }; stack.Children.Add(_diagram);
            _body = new TextBlock { FontSize = 14, TextWrapping = TextWrapping.Wrap, LineHeight = 22, Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)) }; stack.Children.Add(_body);
            scroll.Content = stack; content.Children.Add(scroll); Grid.SetColumn(content, 1); root.Children.Add(content);

            var close = new Button { Content = "✕", Width = 30, Height = 30, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top, Background = new SolidColorBrush(Color.FromRgb(51, 65, 85)), Foreground = Brushes.White, BorderThickness = new Thickness(0), ToolTip = "Закрыть курс" };
            close.Click += (_, _) => Close(); Grid.SetColumn(close, 2); root.Children.Add(close);
            Content = root;

            var sections = ExpertNormCAD.Engines.HelpContent.Training;
            var selected = string.IsNullOrWhiteSpace(topicHint) ? sections.FirstOrDefault() : sections.FirstOrDefault(s => s.Title.Contains(topicHint, StringComparison.OrdinalIgnoreCase));
            _topics.SelectedItem = selected ?? sections.FirstOrDefault();
        }

        private void ShowSelectedTopic()
        {
            if (_topics.SelectedItem is not ExpertNormCAD.Engines.LibrarySection section) return;
            _title.Text = section.Title; _body.Text = section.Text; _diagram.Children.Clear();
            string[] steps = DiagramSteps(section.Title);
            for (int i = 0; i < steps.Length; i++)
            {
                _diagram.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(30, 58, 95)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
                    BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 0, 7, 7),
                    Child = new TextBlock { Text = steps[i], Foreground = Brushes.White, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, MaxWidth = 150, TextAlignment = TextAlignment.Center }
                });
                if (i < steps.Length - 1) _diagram.Children.Add(new TextBlock { Text = "➜", FontSize = 20, Foreground = new SolidColorBrush(Color.FromRgb(103, 232, 249)), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 7, 7) });
            }
        }

        private static string[] DiagramSteps(string title)
        {
            if (title.Contains("DTM") || title.Contains("ЦММ")) return new[] { "XYZ: измеренные точки", "Ground / AboveGround", "TIN Делоне", "DTM + DSM → 3D" };
            if (title.Contains("TIN")) return new[] { "Вершины XYZ", "Триангуляция", "Проверка рёбер", "Поверхность" };
            if (title.Contains("Спутник") || title.Contains("геометрия")) return new[] { "Скачать тайлы", "Сегментация", "Очередь кандидатов", "Проверка и подтверждение" };
            if (title.Contains("Очередь")) return new[] { "Кандидаты", "Выбор и увеличение", "Правка узлов", "Подтверждение" };
            if (title.Contains("2D")) return new[] { "План и точки", "Сверка высот", "DTM / DSM", "Общий 3D-контроль" };
            if (title.Contains("Память")) return new[] { "Оценить объём", "Ограничить область", "Обработать безопасно", "Проверить результат" };
            return new[] { "Исходные данные", "Проверка", "Построение", "Контроль результата" };
        }
    }
}
