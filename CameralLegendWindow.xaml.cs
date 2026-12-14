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
            var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            content.Children.Add(GostLegendIconBuilder.BuildIcon(_sectionFilter ?? string.Empty, subGroupName));
            content.Children.Add(new TextBlock
            {
                Text = subGroupName,
                FontSize = 9,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.WhiteSmoke,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(3, 0, 0, 0),
                MaxWidth = 92,
                MaxHeight = 24
            });
            var btn = new Button
            {
                Width = 92,
                Height = 29,
                Margin = new Thickness(1.5),
                Padding = new Thickness(2, 1, 2, 1),
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#17243A")),
                BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#3B82F6")),
                BorderThickness = new Thickness(1),
                ToolTip = $"Подраздел: {subGroupName}\nНажмите, чтобы открыть условные знаки этой группы",
                Content = content
            };
            btn.Click += (_, _) => { _subGroupFilter = subGroupName; RebuildGrid(); };
            return btn;
        }

        private UIElement BuildSectionIconSquare(string sectionName)
        {
            string displayName = GetSectionDisplayName(sectionName);
            var content = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var sectionIcon = GostLegendIconBuilder.BuildIcon(sectionName);\n            sectionIcon.Width = 24;\n            sectionIcon.Height = 24;\n            content.Children.Add(sectionIcon);
            content.Children.Add(new TextBlock
            {
                Text = displayName,
                FontSize = 7.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(3, 0, 0, 0),
                MaxWidth = 62,
                MaxHeight = 24
            });
            var btn = new Button
            {
                Width = 92,
                Height = 29,
                Margin = new Thickness(1.5),
                Padding = new Thickness(2, 1, 2, 1),
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#17243A")),
                BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#2563EB")),
                BorderThickness = new Thickness(1),
                ToolTip = $"{displayName}\nВнутренний раздел каталога: {sectionName}\nНажмите, чтобы открыть подразделы и условные знаки",
                Content = content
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
            string targetLayer = IsProjectDesignMode ? $"{item.LayerName}_Проект" : item.LayerName;
            string normativeNumber = string.IsNullOrWhiteSpace(item.NormativeSymbolNumber) ? "не подтверждён" : item.NormativeSymbolNumber;

            var content = new Grid { Margin = new Thickness(4, 3, 4, 3) };
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = compact ? new GridLength(34) : new GridLength(42) });
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var iconStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
            iconStack.Children.Add(pic);
            if (!compact)
                iconStack.Children.Add(new TextBlock
                {
                    Text = item.GeomBadge,
                    FontSize = 8,
                    Foreground = Brushes.LightSkyBlue,
                    HorizontalAlignment = HorizontalAlignment.Center
                });
            Grid.SetColumn(iconStack, 0);
            content.Children.Add(iconStack);

            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(7, 0, 0, 0) };
            labels.Children.Add(new TextBlock
            {
                Text = $"Код ENC: {item.Code}",
                FontSize = compact ? 8.5 : 10,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            labels.Children.Add(new TextBlock
            {
                Text = item.Name,
                FontSize = compact ? 8 : 9.5,
                Foreground = Brushes.WhiteSmoke,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxHeight = compact ? 24 : 38
            });
            if (!compact)
            {
                labels.Children.Add(new TextBlock
                {
                    Text = $"Слой: {targetLayer}",
                    FontSize = 8,
                    Foreground = Brushes.LightSteelBlue,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                labels.Children.Add(new TextBlock
                {
                    Text = $"Нормативный №: {normativeNumber}",
                    FontSize = 8,
                    Foreground = Brushes.LightGreen,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
            }
            Grid.SetColumn(labels, 1);
            content.Children.Add(labels);

            var btn = new Button
            {
                Width = compact ? 158 : 218,
                Height = compact ? 58 : 118,
                Margin = new Thickness(3),
                Padding = new Thickness(2),
                Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(active ? "#1D4ED8" : "#1E293B")),
                BorderBrush = active ? Brushes.DeepSkyBlue : new SolidColorBrush((Color)ColorConverter.ConvertFromString("#475569")),
                BorderThickness = new Thickness(active ? 2 : 1),
                ToolTip = $"{item.Code} · {item.Name} ({item.GeomBadge})\nСлой: {targetLayer}\nНормативный номер: {normativeNumber}\nИсточник: {item.CatalogOrigin}\nРежим: {(IsProjectDesignMode ? "ПРОЕКТНОЕ РЕШЕНИЕ" : "Существующая топографическая ситуация")}",
                Content = content
            };
            btn.Click += (_, _) =>
            {
                _selectedCode = item.Code;
                CameralClassifierEngineV2.MarkUsed(item);
                TxtSelectedInfo.Text = $"Код ENC {item.Code} · {item.Name} → слой [{targetLayer}] · нормативный № {normativeNumber}";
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
