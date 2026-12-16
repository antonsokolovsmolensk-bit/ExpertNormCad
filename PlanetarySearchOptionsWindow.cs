using System;
using System.Windows;
using System.Windows.Controls;

namespace ExpertNormCAD
{
    public sealed class PlanetarySearchOptionsWindow : Window
    {
        private readonly DatePicker _from = new() { SelectedDate = DateTime.Today.AddYears(-1), Margin = new Thickness(0, 3, 0, 10) };
        private readonly DatePicker _to = new() { SelectedDate = DateTime.Today, Margin = new Thickness(0, 3, 0, 10) };
        private readonly TextBox _cloud = new() { Text = "20", Margin = new Thickness(0, 3, 0, 12), Width = 100 };
        public DateTime FromDate => _from.SelectedDate ?? DateTime.Today.AddYears(-1);
        public DateTime ToDate => _to.SelectedDate ?? DateTime.Today;
        public double MaxCloudCover => double.TryParse(_cloud.Text.Replace(',', '.'), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 20;

        public PlanetarySearchOptionsWindow()
        {
            Title = "Поиск снимков Sentinel-2";
            Width = 390; Height = 330; WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ResizeMode = ResizeMode.NoResize; Background = System.Windows.Media.Brushes.White;
            var panel = new StackPanel { Margin = new Thickness(18) };
            panel.Children.Add(new TextBlock { Text = "Период съёмки", FontWeight = FontWeights.Bold });
            panel.Children.Add(new TextBlock { Text = "С даты:" }); panel.Children.Add(_from);
            panel.Children.Add(new TextBlock { Text = "По дату:" }); panel.Children.Add(_to);
            panel.Children.Add(new TextBlock { Text = "Максимальная облачность, %:" }); panel.Children.Add(_cloud);
            panel.Children.Add(new TextBlock { Text = "Поиск выполняется по границам выбранного проекта.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 12) });
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var ok = new Button { Content = "Найти и подключить", Padding = new Thickness(12, 6, 12, 6), IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
            ok.Click += (_, _) => { if (FromDate > ToDate || MaxCloudCover < 0 || MaxCloudCover > 100) { MessageBox.Show(this, "Проверьте даты и облачность (0–100%)."); return; } DialogResult = true; };
            var cancel = new Button { Content = "Отмена", Padding = new Thickness(12, 6, 12, 6), IsCancel = true };
            buttons.Children.Add(ok); buttons.Children.Add(cancel); panel.Children.Add(buttons); Content = panel;
        }
    }
}
