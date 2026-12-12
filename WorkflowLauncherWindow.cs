using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ExpertNormCAD
{
    public sealed class WorkflowLauncherWindow : Window
    {
        public string? SelectedModuleTag { get; private set; }

        public WorkflowLauncherWindow()
        {
            Title = "🧭 Навигатор работ ExpertNormCAD v2.0";
            Width = 650;
            Height = 520;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ResizeMode = ResizeMode.NoResize;
            Background = new SolidColorBrush(Color.FromRgb(15, 23, 42));
            Foreground = Brushes.White;

            var root = new StackPanel { Margin = new Thickness(18) };

            root.Children.Add(new TextBlock
            {
                Text = "С какого направления начнём работу?",
                FontSize = 19,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromRgb(103, 232, 249)),
                Margin = new Thickness(0, 0, 0, 4)
            });

            root.Children.Add(new TextBlock
            {
                Text = "Выберите задачу — программа переключит вкладку и подсветит нужные кнопки:",
                FontSize = 12.5,
                Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                Margin = new Thickness(0, 0, 0, 12)
            });

            AddCard(root, "Audit",
                "1. 📄 Аудит ПД/РД и проверка инженерных сетей",
                "Загрузка папки объекта, проверка шифров, устаревших СНиП/СП, смет и пересечек сетей",
                Color.FromRgb(37, 99, 235));

            AddCard(root, "Roads",
                "2. 🌉 Дороги, Мосты и Гидрология (СП 34 / СП 35)",
                "Трассировка, поперечники, расчёт моста, РУВВ, размыв русла и водопропускные трубы",
                Color.FromRgb(14, 165, 233));

            AddCard(root, "Concrete",
                "3. 🧱 ЖБК, Грунт (ИГЭ) и Встроенный 3D-МКЭ / ЛИРА-САПР",
                "Единый расчёт БНС и фундаментов по скважинам ИГИ, 19 расчётов ЖБК (СП 63) и экспорт в ЛИРА",
                Color.FromRgb(124, 58, 237));

            AddCard(root, "Pir",
                "4. 🧾 Объект по ТЗ, Смета ПИР и Задачи отделам",
                "Разбор ТЗ (.docx/.pdf), расчёт сметы ПИР, скважины ИГИ и отправка заданий в MAX/WhatsApp",
                Color.FromRgb(5, 150, 105));

            AddCard(root, "Cameral",
                "5. 📷 Камеральная обработка (GoPro / БПЛА / Ортофото)",
                "Загрузка съёмки, привязка треков GoPro и полётов БПЛА в МСК-25, сшивка фото-3D",
                Color.FromRgb(217, 119, 6));

            AddCard(root, "Admin",
                "6. 🏢 Реестр объектов, Планшеты и Сервер",
                "Открыть реестр объектов, подгрузить дежурные планшеты Администрации или папку с сервера",
                Color.FromRgb(71, 85, 105));

            Content = root;
        }

        private void AddCard(Panel parent, string tag, string title, string desc, Color borderCol)
        {
            var btn = new Button
            {
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 0, 0, 8),
                Padding = new Thickness(12, 8, 12, 8),
                Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
                BorderBrush = new SolidColorBrush(borderCol),
                BorderThickness = new Thickness(3, 1, 1, 1),
                Foreground = Brushes.White,
                Cursor = System.Windows.Input.Cursors.Hand
            };

            var sp = new StackPanel();
            sp.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.Bold, FontSize = 13.5, Foreground = Brushes.White });
            sp.Children.Add(new TextBlock { Text = desc, FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)), Margin = new Thickness(0, 2, 0, 0) });
            btn.Content = sp;

            btn.Click += (_, _) =>
            {
                SelectedModuleTag = tag;
                DialogResult = true;
            };

            parent.Children.Add(btn);
        }
    }
}
