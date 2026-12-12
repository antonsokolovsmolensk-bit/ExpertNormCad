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

        private string _scaleTag = "Scale10000";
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
                TxtSectionHeader.Text = $"РАЗДЕЛЫ ГОСТ ({_scaleTag.Replace("Scale", "1:")})";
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
            string shortTag = subGroupName.Length <= 8 ? subGroupName : subGroupName.Substring(0, 7) + "…";

            var btn = new Button
            {
                Width = 54,
                Height = 34,
                Margin = new Thickness(1.5),
                Padding = new Thickness(3, 1, 3, 1),
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1E293B")),
                BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#38BDF8")),
                ToolTip = $"Подгруппа ГОСТ: {subGroupName}\nНажмите, чтобы открыть знаки этой группы",
                Content = new TextBlock
                {
                    Text = shortTag,
                    FontSize = 9.5,
                    Foreground = Brushes.WhiteSmoke,
                    TextWrapping = TextWrapping.Wrap,
                    TextAlignment = TextAlignment.Center
                }
            };
            btn.Click += (_, _) => { _subGroupFilter = subGroupName; RebuildGrid(); };
            return btn;
        }

        private UIElement BuildSectionIconSquare(string sectionName)
        {
            string icon = sectionName.Split('.')[0].Trim() switch
            {
                "1" => "△",
                "2" => "≈",
                "3" => "〰",
                "4" => "⌂",
                "5" => "🏭",
                "6" => "🛣",
                "7" => "🌲",
                "8" => "⌗",
                "9" => "Аа",
                "10" => "◈",
                _ => "◈"
            };;

            var btn = new Button
            {
                Width = 34,
                Height = 34,
                Margin = new Thickness(1.5),
                Padding = new Thickness(0),
                Content = new TextBlock { Text = icon, FontSize = 15, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center },
                ToolTip = $"{sectionName}\nНажмите, чтобы открыть условные знаки раздела"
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

            string targetLayer = IsProjectDesignMode ? $"{item.LayerName}_Проект" : item.LayerName;
            var btn = new Button
            {
                Width = 34,
                Height = 34,
                Margin = new Thickness(1.5),
                Padding = new Thickness(1),
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(active ? "#1D4ED8" : "#1E293B")),
                BorderBrush = active ? Brushes.DeepSkyBlue : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#475569")),
                BorderThickness = new Thickness(active ? 1.8 : 1),
                ToolTip = $"{item.Code} · {item.Name} ({item.GeomBadge})\nСлой: {targetLayer}\nРежим: {(IsProjectDesignMode ? "ПРОЕКТНОЕ РЕШЕНИЕ" : "Существующая съёмка ГОСТ")}",
                Content = pic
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
