using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using ExpertNormCAD.Engines;

namespace ExpertNormCAD
{
    public partial class CameralLegendWindow : Window
    {
        public event Action<ObjClassifierItem, bool>? SymbolChosen;

        private string _scaleTag = "Scale500";
        private string? _sectionFilter = null;
        private string? _subGroupFilter = null;
        private string _selectedCode = "41100010";
        public bool IsProjectDesignMode => TglProjectDesign?.IsChecked == true;

        public CameralLegendWindow()
        {
            InitializeComponent();
            RebuildGrid();
        }

        public void SelectAndHighlightCode(string code)
        {
            if (string.IsNullOrWhiteSpace(code)) return;
            var item = CameralClassifierEngineV2.FindByCode(code);
            if (item == null) return;
            _selectedCode = item.Code;
            _sectionFilter = item.Section;
            if (TxtSearch != null) TxtSearch.Text = "";
            TxtSelectedInfo.Text = $"На карте: {item.Code} · {item.Name} → [{item.LayerName}]";
            RebuildGrid();
        }

        public void RefreshHotWorkset()
        {
            if (SpHotWorksetRow == null) return;
            SpHotWorksetRow.Children.Clear();
            foreach (var hot in CameralClassifierEngineV2.GetHotWorkset(_scaleTag, 18))
                SpHotWorksetRow.Children.Add(BuildSymbolSquare(hot));
        }

        public void NavigateToSection(string section, string? subGroup = null)
        {
            if (string.IsNullOrWhiteSpace(section)) return;
            var items = CameralClassifierEngineV2.QueryScale(_scaleTag).ToList();
            if (!items.Any(x => string.Equals(x.Section, section, StringComparison.OrdinalIgnoreCase))) return;

            _sectionFilter = section;
            _subGroupFilter = !string.IsNullOrWhiteSpace(subGroup) &&
                items.Any(x => string.Equals(x.Section, section, StringComparison.OrdinalIgnoreCase) &&
                               string.Equals(x.SubGroup, subGroup, StringComparison.OrdinalIgnoreCase))
                ? subGroup
                : null;

            if (TxtSearch != null) TxtSearch.Text = "";
            RebuildGrid();
        }

        private void RebuildGrid()
        {
            if (WpLegendGrid == null) return;
            WpLegendGrid.Children.Clear();
            string query = TxtSearch?.Text?.Trim() ?? "";
            var items = CameralClassifierEngineV2.QueryScale(_scaleTag, query).ToList();

            bool atRoot = string.IsNullOrEmpty(_sectionFilter) && string.IsNullOrEmpty(query);
            BtnBack.IsEnabled = !atRoot;

            if (!string.IsNullOrEmpty(query))
            {
                TxtSectionHeader.Text = $"ПОИСК: {query}";
                foreach (var item in items) WpLegendGrid.Children.Add(BuildSymbolSquare(item));
                RefreshHotWorkset();
                return;
            }

            // Уровень 1: Все разделы ГОСТ
            if (string.IsNullOrEmpty(_sectionFilter))
            {
                TxtSectionHeader.Text = $"РАЗДЕЛЫ КАРТЫ ({_scaleTag.Replace("Scale", "1:")})";
                foreach (var sec in items.Select(x => x.Section).Distinct())
                    WpLegendGrid.Children.Add(BuildSectionIconSquare(sec));
                RefreshHotWorkset();
                return;
            }

            var sectionItems = items.Where(x => x.Section == _sectionFilter).ToList();
            var subGroups = sectionItems.Select(x => x.SubGroup).Where(sg => !string.IsNullOrWhiteSpace(sg)).Distinct().ToList();

            // Уровень 2: Подгруппы внутри выбранного раздела
            if (string.IsNullOrEmpty(_subGroupFilter) && subGroups.Count > 1)
            {
                TxtSectionHeader.Text = _sectionFilter.ToUpperInvariant();
                foreach (var sg in subGroups)
                    WpLegendGrid.Children.Add(BuildSubGroupSquare(sg));
                RefreshHotWorkset();
                return;
            }

            // Уровень 3: Условные знаки выбранной подгруппы
            string activeSub = _subGroupFilter ?? subGroups.FirstOrDefault() ?? "";
            TxtSectionHeader.Text = string.IsNullOrEmpty(activeSub)
                ? _sectionFilter.ToUpperInvariant()
                : $"{_sectionFilter} → {activeSub}";

            var leafItems = string.IsNullOrEmpty(activeSub) ? sectionItems : sectionItems.Where(x => x.SubGroup == activeSub);
            foreach (var item in leafItems)
                WpLegendGrid.Children.Add(BuildSymbolSquare(item));

            RefreshHotWorkset();
        }

        private UIElement BuildSubGroupSquare(string subGroupName)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            content.Children.Add(GostLegendIconBuilder.BuildIcon(_sectionFilter ?? string.Empty, subGroupName));
            content.Children.Add(new TextBlock
            {
                Text = subGroupName,
                FontSize = 10,
                Foreground = Brushes.WhiteSmoke,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(5, 0, 0, 0),
                MaxWidth = 100
            });
            var btn = new Button
            {
                Width = 150,
                Height = 58,
                Margin = new Thickness(3),
                Padding = new Thickness(5, 3, 5, 3),
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#17243A")),
                BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#3B82F6")),
                BorderThickness = new Thickness(1),
                ToolTip = $"Подгруппа: {subGroupName}\nНажмите, чтобы открыть условные знаки этой группы",
                Content = content
            };
            btn.Click += (_, _) => { _subGroupFilter = subGroupName; RebuildGrid(); };
            return btn;
        }

        private UIElement BuildSectionIconSquare(string sectionName)
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            content.Children.Add(GostLegendIconBuilder.BuildIcon(sectionName));
            content.Children.Add(new TextBlock
            {
                Text = sectionName,
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(7, 0, 0, 0),
                MaxWidth = 145
            });
            var btn = new Button
            {
                Width = 205,
                Height = 62,
                Margin = new Thickness(4),
                Padding = new Thickness(7, 4, 7, 4),
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#17243A")),
                BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2563EB")),
                BorderThickness = new Thickness(1),
                ToolTip = $"{sectionName}\nНажмите, чтобы открыть подразделы и условные знаки",
                Content = content
            };
            btn.Click += (_, _) => { _sectionFilter = sectionName; _subGroupFilter = null; RebuildGrid(); };
            return btn;
        }

        private UIElement BuildSymbolSquare(ObjClassifierItem item)
        {
            bool active = string.Equals(_selectedCode, item.Code, StringComparison.OrdinalIgnoreCase);
            var stroke = new SolidColorBrush((Color)ColorConverter.ConvertFromString(IsProjectDesignMode ? "#F43F5E" : item.HexColor));
            var fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(IsProjectDesignMode ? "#33F43F5E" : item.FillHex));

            var pic = GostMiniIconBuilder.BuildIcon(item, stroke, fill);
            var content = new StackPanel { Orientation = Orientation.Vertical, HorizontalAlignment = HorizontalAlignment.Center };
            content.Children.Add(pic);
            content.Children.Add(new TextBlock
            {
                Text = item.Code,
                FontSize = 7.5,
                Foreground = Brushes.WhiteSmoke,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, -1, 0, 0)
            });

            string targetLayer = IsProjectDesignMode ? $"{item.LayerName}_Проект" : item.LayerName;
            string normativeNumber = string.IsNullOrWhiteSpace(item.NormativeSymbolNumber) ? "не подтверждён" : item.NormativeSymbolNumber;
            var btn = new Button
            {
                Width = 52,
                Height = 54,
                Margin = new Thickness(2),
                Padding = new Thickness(1),
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(active ? "#1D4ED8" : "#1E293B")),
                BorderBrush = active ? Brushes.DeepSkyBlue : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#475569")),
                BorderThickness = new Thickness(active ? 1.8 : 1),
                ToolTip = $"{item.Code} · {item.Name} ({item.GeomBadge})\nСлой: {targetLayer}\nНормативный номер: {normativeNumber}\nИсточник: {item.CatalogOrigin}\nРежим: {(IsProjectDesignMode ? "ПРОЕКТНОЕ РЕШЕНИЕ" : "Существующая топографическая ситуация")}",
                Content = content
            };
            btn.Click += (_, _) =>
            {
                _selectedCode = item.Code;
                CameralClassifierEngineV2.MarkUsed(item);
                TxtSelectedInfo.Text = $"{item.Code} · {item.Name} → [{targetLayer}]";
                RebuildGrid();
                SymbolChosen?.Invoke(item, IsProjectDesignMode);
            };
            return btn;
        }

        private void TglProjectDesign_Changed(object sender, RoutedEventArgs e)
        {
            if (TglProjectDesign != null)
                TglProjectDesign.Content = IsProjectDesignMode ? "📐 Проект (СП)" : "📐 Сущ. съёмка";
            RebuildGrid();
        }

        private void CmbScale_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbScale?.SelectedItem is ComboBoxItem ci && ci.Tag is string tag) { _scaleTag = tag; _sectionFilter = null; _subGroupFilter = null; RebuildGrid(); }
        }

        private void BtnBack_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(TxtSearch?.Text)) { TxtSearch.Text = ""; return; }
            if (!string.IsNullOrEmpty(_subGroupFilter)) { _subGroupFilter = null; RebuildGrid(); return; }
            _sectionFilter = null;
            RebuildGrid();
        }
        private void TxtSearch_TextChanged(object sender, TextChangedEventArgs e) => RebuildGrid();
    }
}
