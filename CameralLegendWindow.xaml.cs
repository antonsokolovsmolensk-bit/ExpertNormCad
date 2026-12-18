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
                SpHotWorksetRow.Children.Add(BuildSymbolSquare(hot, compact: true));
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
                TxtSectionHeader.Text = $"КАТЕГОРИИ ЦИФРОВОЙ КАРТЫ  ·  {_scaleTag.Replace("Scale", "1:")}";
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
                TxtSectionHeader.Text = GetSectionDisplayName(_sectionFilter).ToUpperInvariant();
                foreach (var sg in subGroups)
                    WpLegendGrid.Children.Add(BuildSubGroupSquare(sg));
                RefreshHotWorkset();
                return;
            }

            // Уровень 3: Условные знаки выбранной подгруппы
            string activeSub = _subGroupFilter ?? subGroups.FirstOrDefault() ?? "";
            TxtSectionHeader.Text = string.IsNullOrEmpty(activeSub)
                ? GetSectionDisplayName(_sectionFilter).ToUpperInvariant()
                : $"{GetSectionDisplayName(_sectionFilter)}  /  {activeSub}";

            var leafItems = string.IsNullOrEmpty(activeSub) ? sectionItems : sectionItems.Where(x => x.SubGroup == activeSub);
            foreach (var item in leafItems)
                WpLegendGrid.Children.Add(BuildSymbolSquare(item));

            RefreshHotWorkset();
        }

        private static string GetSectionDisplayName(string section) => section switch
        {
            "1. Опорные пункты" => "Геодезическая основа и реперы",
            "2. Рельеф" => "Рельеф и высотные отметки",
            "3. Гидрография" => "Вода и гидрография",
            "4. Населённые пункты" => "Городская территория и застройка",
            "5. Промышленность и соцобъекты" => "Инженерные сети и городские объекты",
            "6. Дорожная сеть" => "Дорожная сеть и транспорт",
            "7. Растительный покров и грунты" => "Растительность и типы грунта",
            "8. Границы и ограждения" => "Границы и ограждения",
            "9. Подписи" => "Подписи и характеристики",
            "10. Объекты" => "Прочие объекты",
            _ => section
        };

        private UIElement BuildSubGroupSquare(string subGroupName)
        {
            var icon = GostLegendIconBuilder.BuildIcon(_sectionFilter ?? string.Empty, subGroupName);
            icon.Width = 30;
            icon.Height = 30;

            var btn = new Button
            {
                Width = 52,
                Height = 46,
                Margin = new Thickness(1),
                Padding = new Thickness(1),
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#17243A")),
                BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#3B82F6")),
                BorderThickness = new Thickness(1),
                ToolTip = $"Подраздел: {subGroupName}\nНажмите, чтобы открыть условные знаки этой группы",
                Content = icon
            };
            btn.Click += (_, _) => { _subGroupFilter = subGroupName; RebuildGrid(); };
            return btn;
        }

        private UIElement BuildSectionIconSquare(string sectionName)
        {
            string displayName = GetSectionDisplayName(sectionName);
            var sectionIcon = GostLegendIconBuilder.BuildIcon(sectionName);
            sectionIcon.Width = 34;
            sectionIcon.Height = 34;

            var btn = new Button
            {
                Width = 52,
                Height = 46,
                Margin = new Thickness(1),
                Padding = new Thickness(1),
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#17243A")),
                BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2563EB")),
                BorderThickness = new Thickness(1),
                ToolTip = $"{displayName}\nРаздел: {sectionName}\nНажмите, чтобы открыть подразделы и условные знаки",
                Content = sectionIcon
            };
            btn.Click += (_, _) => { _sectionFilter = sectionName; _subGroupFilter = null; RebuildGrid(); };
            return btn;
        }

        private UIElement BuildSymbolSquare(ObjClassifierItem item, bool compact = false)
        {
            bool active = string.Equals(_selectedCode, item.Code, StringComparison.OrdinalIgnoreCase);
            var stroke = new SolidColorBrush((Color)ColorConverter.ConvertFromString(IsProjectDesignMode ? "#F43F5E" : item.HexColor));
            var fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(IsProjectDesignMode ? "#33F43F5E" : item.FillHex));
            var pic = GostMiniIconBuilder.BuildIcon(item, stroke, fill);
            pic.Width = 34;
            pic.Height = 34;
            string targetLayer = IsProjectDesignMode ? $"{item.LayerName}_Проект" : item.LayerName;
            string normativeNumber = string.IsNullOrWhiteSpace(item.NormativeSymbolNumber) ? "не подтверждён" : item.NormativeSymbolNumber;

            var btn = new Button
            {
                Width = 52,
                Height = 46,
                Margin = new Thickness(1),
                Padding = new Thickness(1),
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(active ? "#1D4ED8" : "#1E293B")),
                BorderBrush = active ? Brushes.DeepSkyBlue : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#475569")),
                BorderThickness = new Thickness(active ? 2 : 1),
                ToolTip = $"{item.Code} · {item.Name} ({item.GeomBadge})\nСлой: {targetLayer}\nНормативный номер: {normativeNumber}\nИсточник: {item.CatalogOrigin}\nРежим: {(IsProjectDesignMode ? "ПРОЕКТНОЕ РЕШЕНИЕ" : "Существующая топографическая ситуация")}",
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
