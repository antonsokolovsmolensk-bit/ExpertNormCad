using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ExpertNormCAD.Engines;

namespace ExpertNormCAD
{
    /// <summary>Редактор явных нормативных и внешних кодовых соответствий. Внутренние коды не меняет.</summary>
    public sealed class NormativeMappingWindow : Window
    {
        private readonly ComboBox _objects = new();
        private readonly TextBox _symbol = new();
        private readonly TextBox _reference = new();
        private readonly TextBox _scale = new();
        private readonly TextBox _dxfLayer = new();
        private readonly TextBox _mapInfoLayer = new();
        private readonly TextBox _codeSystem = new();
        private readonly TextBox _externalCode = new();
        private readonly CheckBox _confirmed = new();
        private readonly TextBlock _status = new();

        public NormativeMappingWindow(Window owner)
        {
            Owner = owner;
            Title = "Нормативные соответствия цифровой карты";
            Width = 760;
            Height = 720;
            MinWidth = 640;
            MinHeight = 600;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;

            var root = new DockPanel { Margin = new Thickness(16) };
            Content = root;

            var footer = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 12, 0, 0)
            };
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);

            var save = new Button { Content = "Сохранить соответствия", Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(0, 0, 8, 0), MinWidth = 190 };
            save.Click += (_, _) => SaveMappings();
            footer.Children.Add(save);
            var close = new Button { Content = "Закрыть", Padding = new Thickness(16, 8, 16, 8), MinWidth = 100 };
            close.Click += (_, _) => Close();
            footer.Children.Add(close);

            var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            root.Children.Add(scroll);
            var panel = new StackPanel();
            scroll.Content = panel;

            panel.Children.Add(new TextBlock
            {
                Text = "Внутренний код ExpertNormCAD остаётся неизменным. Здесь задаются точные соответствия для нормативного каталога, DXF и MapInfo. Не подтверждайте знак, пока не сверили его с первоисточником и нужным масштабом.",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 14)
            });

            _objects.ItemsSource = CameralClassifierEngineV2.Catalog
                .OrderBy(x => x.Section).ThenBy(x => x.Name).ToList();
            _objects.DisplayMemberPath = "DisplayLabel";
            _objects.MinHeight = 32;
            _objects.SelectionChanged += (_, _) => LoadSelected();
            AddRow(panel, "Объект каталога ExpertNormCAD", _objects);

            AddRow(panel, "Номер условного знака в нормативном источнике", _symbol);
            AddRow(panel, "Нормативный источник и точная ссылка (ГОСТ/каталог, пункт, таблица/рисунок)", _reference);
            AddRow(panel, "Масштаб/диапазон применимости (например, Scale500)", _scale);
            AddRow(panel, "Имя слоя DXF/AutoCAD (пусто — использовать слой каталога)", _dxfLayer);
            AddRow(panel, "Имя слоя/таблицы MapInfo (пусто — использовать слой каталога)", _mapInfoLayer);

            panel.Children.Add(new Separator { Margin = new Thickness(0, 10, 0, 10) });
            panel.Children.Add(new TextBlock { Text = "Внешний код из другой программы", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
            AddRow(panel, "Система кодирования (например, MapInfo: имя классификатора заказчика)", _codeSystem);
            AddRow(panel, "Внешний код объекта", _externalCode);

            _confirmed.Content = new TextBlock { Text = "Я сверил номер, содержание знака, источник и масштаб по первоисточнику; разрешаю статус Verified.", TextWrapping = TextWrapping.Wrap };
            _confirmed.Margin = new Thickness(0, 10, 0, 12);
            panel.Children.Add(_confirmed);

            _status.TextWrapping = TextWrapping.Wrap;
            _status.Margin = new Thickness(0, 8, 0, 8);
            panel.Children.Add(_status);

            if (_objects.Items.Count > 0) _objects.SelectedIndex = 0;
        }

        private static void AddRow(Panel panel, string title, Control control)
        {
            var row = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
            row.Children.Add(new TextBlock { Text = title, Margin = new Thickness(0, 0, 0, 4), TextWrapping = TextWrapping.Wrap });
            control.MinHeight = Math.Max(control.MinHeight, 30);
            row.Children.Add(control);
            panel.Children.Add(row);
        }

        private void LoadSelected()
        {
            if (_objects.SelectedItem is not ObjClassifierItem item) return;
            _symbol.Text = item.NormativeSymbolNumber;
            _reference.Text = item.NormativeReference;
            _scale.Text = item.NormativeScaleTag;
            _dxfLayer.Text = item.DxfLayerName;
            _mapInfoLayer.Text = item.MapInfoLayerName;
            var mapping = item.ExternalCodeMappings.FirstOrDefault();
            _codeSystem.Text = mapping.Key ?? "";
            _externalCode.Text = mapping.Value ?? "";
            _confirmed.IsChecked = string.Equals(item.NormativeStatus, "Verified", StringComparison.OrdinalIgnoreCase);
            _status.Text = $"Внутренний код: {item.Code}. Статус нормативного соответствия: {item.NormativeStatus}. Источник каталога: {item.CatalogOrigin}";
        }

        private void SaveMappings()
        {
            if (_objects.SelectedItem is not ObjClassifierItem item) return;
            string result = CameralClassifierEngineV2.SetNormativeMapping(
                item.Code, _symbol.Text, _reference.Text, _scale.Text, _confirmed.IsChecked == true);
            result += Environment.NewLine + CameralClassifierEngineV2.SetExportLayerNames(item.Code, _dxfLayer.Text, _mapInfoLayer.Text);

            if (!string.IsNullOrWhiteSpace(_codeSystem.Text) && !string.IsNullOrWhiteSpace(_externalCode.Text))
                result += Environment.NewLine + CameralClassifierEngineV2.SetExternalCodeMapping(item.Code, _codeSystem.Text, _externalCode.Text);
            else if (!string.IsNullOrWhiteSpace(_codeSystem.Text))
                result += Environment.NewLine + CameralClassifierEngineV2.RemoveExternalCodeMapping(item.Code, _codeSystem.Text);

            _status.Text = result;
            LoadSelected();
            MessageBox.Show(result, "Сопоставление каталога", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
}
