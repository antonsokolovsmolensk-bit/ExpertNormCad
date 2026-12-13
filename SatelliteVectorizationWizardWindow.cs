using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ExpertNormCAD
{
    public sealed class SatelliteVectorizationWizardWindow : Window
    {
        private readonly TextBlock _status;

        public event Action<int>? ActionRequested;

        public SatelliteVectorizationWizardWindow()
        {
            Title = "Помощник — спутниковая 2D-векторизация";
            Width = 760;
            Height = 820;
            MinWidth = 640;
            MinHeight = 620;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new SolidColorBrush(Color.FromRgb(15, 23, 42));
            Foreground = Brushes.White;
            FontFamily = new FontFamily("Segoe UI");

            var root = new DockPanel { Margin = new Thickness(14) };
            var header = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            header.Children.Add(new TextBlock
            {
                Text = "Спутниковая векторизация — понятный порядок работы",
                FontSize = 21,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                TextWrapping = TextWrapping.Wrap
            });
            header.Children.Add(new TextBlock
            {
                Text = "Идите сверху вниз. Каждый этап создаёт временные результаты, пока вы их не проверили и не подтвердили.",
                FontSize = 13,
                Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 5, 0, 0)
            });
            header.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(71, 85, 105)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 10, 0, 0),
                Child = new TextBlock
                {
                    Text = "ПОДГОТОВКА  →  Ⅰ ПЕРВЫЙ ПРОХОД  →  МАСКА ШУМА  →  Ⅱ ВТОРОЙ ПРОХОД  →  Ⅲ РУЧНАЯ ПРОВЕРКА  →  Ⅳ ЗЕЛЕНЬ",
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(186, 230, 253)),
                    TextWrapping = TextWrapping.Wrap
                }
            });
            header.Children.Add(new TextBlock
            {
                Text = "Все команды находятся во вкладке «6. Спутник 2D» окна «Камеральная обработка».",
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.FromRgb(134, 239, 172)),
                Margin = new Thickness(0, 6, 0, 0),
                TextWrapping = TextWrapping.Wrap
            });
            DockPanel.SetDock(header, Dock.Top);
            root.Children.Add(header);

            var footer = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
            _status = new TextBlock
            {
                Text = "Состояние: ожидает запуска.",
                Foreground = new SolidColorBrush(Color.FromRgb(147, 197, 253)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8)
            };
            footer.Children.Add(_status);
            var footerButtons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
            footerButtons.Children.Add(MakeButton("↶ Отменить последнее действие (Ctrl+Z)", 10, false));
            footerButtons.Children.Add(MakeButton("Esc — выключить текущий инструмент", 11, false));
            var close = new Button
            {
                Content = "Закрыть помощник",
                Padding = new Thickness(12, 7, 12, 7),
                Margin = new Thickness(6, 2, 0, 2),
                Background = new SolidColorBrush(Color.FromRgb(51, 65, 85)),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(100, 116, 139))
            };
            close.Click += (_, _) => Close();
            footerButtons.Children.Add(close);
            footer.Children.Add(footerButtons);
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);

            var scroll = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            var cards = new StackPanel();
            cards.Children.Add(MakeCard(
                "ПОДГОТОВКА — исходный снимок",
                "Сначала задайте границу проекта и скачайте нужный уровень (например, Z21). Важно: если область очень большая (сотни тайлов), текущая общая мозаика может быть уменьшена, если превысит 64 млн пикселей или 16384 px по стороне — источник останется Z21, но часть детализации потеряется. Область примерно из 920 тайлов 256×256 px обычно укладывается в этот предел. Это будет явно показано в сообщении результата. Перед векторизацией осмотрите подложку. Чёрные полосы и пустые швы не являются объектами; их нужно диагностировать в сборке мозаики.",
                ("Скачать область", 0, false)));
            cards.Children.Add(MakeCard(
                "ЭТАП 1 — первичные контуры",
                "Программа делит цвета спутникового растра на группы и обводит связанные области. Это черновые контуры-кандидаты, а не готовые здания, дороги или зелёные зоны. Проверьте, где алгоритм принял тень, чёрный шов или текстуру за отдельный объект.",
                ("Запустить первый проход", 1, true)));
            cards.Children.Add(MakeCard(
                "ПОДГОТОВКА ЭТАПА 2 — отметить явный шум",
                "На карте выделите только ложные контуры первого прохода, которые точно не являются реальными объектами. Нажмите «Исключить шум»: программа пометит их как маску, чтобы не строить по этим участкам новые кандидаты. Это не удаляет чёрные полосы из исходного изображения. Ошибочно помеченные контуры можно вернуть.",
                ("Исключить выделенные шумовые контуры", 2, false),
                ("Вернуть все пометки шума", 3, false)));
            cards.Children.Add(MakeCard(
                "ЭТАП 2 — повторный проход",
                "Программа заново анализирует тот же спутниковый растр, но пропускает области, которые вы отметили на предыдущем шаге. Получившиеся линии и полигоны пока являются сырыми кандидатами. Большое число кандидатов не означает такое же число реальных объектов.",
                ("Запустить второй проход", 4, true)));
            cards.Children.Add(MakeCard(
                "ЭТАП 3 — ручная проверка и доводка",
                "«Очередь 2D» открывает список кандидатов второго прохода. Выберите один элемент и перейдите к нему на карте. «Узлы» — передвинуть вершины существующего контура; «Обрезать» — убрать крайний сегмент; «Дорисовать 2D» — создать отдельный контур: ЛКМ ставит вершины, ПКМ завершает и автоматически замыкает контур при трёх и более вершинах; Esc отменяет незавершённое рисование. После проверки нажмите «Подтвердить 2D».",
                ("Открыть очередь проверки", 5, true),
                ("Включить ручной 2D-контур", 6, false),
                ("Подтвердить выделенные 2D-контуры", 7, false)));
            cards.Children.Add(MakeCard(
                "ЭТАП 4 — кандидаты растительности",
                "После проверки и подтверждения геометрии этапов 2/3 программа повторно смотрит на оставшиеся участки первого прохода и ищет цветовой признак зелени. Это простая спектральная эвристика, а не обученное распознавание деревьев и газонов. Просмотрите кандидатов и подтвердите только реальные зелёные зоны.",
                ("Найти кандидатов растительности", 8, true),
                ("Подтвердить выделенные зелёные зоны", 9, false)));
            cards.Children.Add(MakeCard(
                "ОТМЕНА И ОТДЕЛЬНЫЙ ИНСТРУМЕНТ",
                "Ctrl+Z или кнопка отмены возвращает предыдущее состояние проекта. Esc выключает активный инструмент и очищает незавершённый контур. «Фото-3D: участок» — отдельный инструмент фотограмметрии: он обводит область, чтобы подобрать снимки для 3D-модели. Он не является пятым этапом 2D-векторизации.",
                ("Отменить последнее действие", 10, false),
                ("Выключить активный инструмент", 11, false)));
            scroll.Content = cards;
            root.Children.Add(scroll);
            Content = root;
        }

        public void SetStatus(string? text)
        {
            _status.Text = string.IsNullOrWhiteSpace(text) ? "Состояние: ожидает действия." : "Состояние: " + text;
        }

        private Border MakeCard(string title, string description, params (string Label, int Action, bool Primary)[] actions)
        {
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 14,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(125, 211, 252)),
                TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(new TextBlock
            {
                Text = description,
                FontSize = 12.5,
                Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 8)
            });
            var buttons = new WrapPanel();
            foreach (var action in actions)
                buttons.Children.Add(MakeButton(action.Label, action.Action, action.Primary));
            panel.Children.Add(buttons);
            return new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(71, 85, 105)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12),
                Margin = new Thickness(0, 0, 0, 9),
                Child = panel
            };
        }

        private Button MakeButton(string label, int action, bool primary)
        {
            var button = new Button
            {
                Content = label,
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 7, 6),
                Background = new SolidColorBrush(primary
                    ? Color.FromRgb(3, 105, 161)
                    : Color.FromRgb(51, 65, 85)),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
                FontWeight = primary ? FontWeights.SemiBold : FontWeights.Normal,
                Cursor = System.Windows.Input.Cursors.Hand
            };
            button.Click += (_, _) => ActionRequested?.Invoke(action);
            return button;
        }
    }
}
