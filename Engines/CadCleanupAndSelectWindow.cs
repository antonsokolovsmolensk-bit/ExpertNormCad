using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Окно умного отбора похожих объектов и чистки CAD-мусора:
    /// микро-штрихи, дубликаты линий, вырожденные объекты, служебные слои (рамки, штампы, Defpoints).
    /// Найденное подсвечивается на схеме до подтверждения удаления.
    /// </summary>
    public sealed class CadCleanupAndSelectWindow : Window
    {
        private readonly UnifiedProjectModel _project;
        private readonly CadPolylineEntity? _sample;
        private readonly Action<List<CadPolylineEntity>> _onPreviewHighlight;
        private readonly Action<List<CadPolylineEntity>, string> _onDeleteConfirmed;

        private readonly TextBlock _txtStats;
        private readonly CheckBox _chkSameLayer;
        private readonly CheckBox _chkSameType;
        private readonly CheckBox _chkSameVertexCount;
        private readonly CheckBox _chkByMaxLength;
        private readonly TextBox _tbMaxLen;
        private readonly CheckBox _chkOnlyNonNetworks;
        private Button? _btnDelete;

        private List<CadPolylineEntity> _currentMatch = new();
        private string _currentTitle = "Отбор объектов";

        public CadCleanupAndSelectWindow(
            UnifiedProjectModel project,
            CadPolylineEntity? sampleEntity,
            Action<List<CadPolylineEntity>> onPreviewHighlight,
            Action<List<CadPolylineEntity>, string> onDeleteConfirmed)
        {
            _project = project;
            _sample = sampleEntity;
            _onPreviewHighlight = onPreviewHighlight;
            _onDeleteConfirmed = onDeleteConfirmed;

            Title = "🧲 Умный отбор похожих объектов и чистка CAD-мусора";
            Width = 580;
            Height = 520;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new SolidColorBrush(Color.FromRgb(20, 24, 32));
            Foreground = Brushes.White;

            var root = new StackPanel { Margin = new Thickness(16) };

            string sampleInfo = _sample != null
                ? $"Образец: слой «{_sample.LayerName}» | тип: {_sample.NetworkType} | вершин: {_sample.Points.Count} | длина: {CalcLength(_sample):F2} м"
                : "Образец не выбран — доступны режимы автоматического поиска CAD-мусора.";

            root.Children.Add(new TextBlock
            {
                Text = sampleInfo,
                Foreground = Brushes.LightSkyBlue,
                TextWrapping = TextWrapping.Wrap,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 10)
            });

            // 1. Отбор похожих на кликнутый элемент (даже если всё свалено в слой 0)
            root.Children.Add(new TextBlock
            {
                Text = "1. ОТОБРАТЬ ПОХОЖИЕ НА ВЫБРАННЫЙ ЭЛЕМЕНТ:",
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.Gold,
                Margin = new Thickness(0, 0, 0, 4)
            });

            _chkSameLayer = new CheckBox { Content = "В том же слое", IsChecked = false, Foreground = Brushes.White, Margin = new Thickness(0, 2, 0, 2), IsEnabled = _sample != null };
            _chkSameType = new CheckBox { Content = "Тот же тип графики / сети", IsChecked = _sample != null, Foreground = Brushes.White, Margin = new Thickness(0, 2, 0, 2), IsEnabled = _sample != null };
            _chkSameVertexCount = new CheckBox { Content = "Такое же число вершин", IsChecked = _sample != null && _sample.Points.Count <= 6, Foreground = Brushes.White, Margin = new Thickness(0, 2, 0, 2), IsEnabled = _sample != null };
            _chkOnlyNonNetworks = new CheckBox { Content = "Защитить инженерные сети (не трогать трубы и кабели)", IsChecked = true, Foreground = Brushes.LightGreen, Margin = new Thickness(0, 2, 0, 4) };

            var lenRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 6) };
            _chkByMaxLength = new CheckBox
            {
                Content = "Длина объекта не более, м:",
                IsChecked = _sample != null && CalcLength(_sample) < 3.0,
                Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            double defaultMaxLen = _sample != null ? Math.Round(Math.Max(0.5, CalcLength(_sample) * 1.25), 2) : 1.0;
            _tbMaxLen = new TextBox { Text = defaultMaxLen.ToString("F2", CultureInfo.InvariantCulture), Width = 75 };
            lenRow.Children.Add(_chkByMaxLength);
            lenRow.Children.Add(_tbMaxLen);

            root.Children.Add(_chkSameLayer);
            root.Children.Add(_chkSameType);
            root.Children.Add(_chkSameVertexCount);
            root.Children.Add(lenRow);
            root.Children.Add(_chkOnlyNonNetworks);

            var btnFindSimilar = new Button
            {
                Content = "🔎 Найти и подсветить на схеме",
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(0, 2, 0, 12),
                Background = Brushes.RoyalBlue,
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            btnFindSimilar.Click += (_, _) => RunSimilarSearch();
            root.Children.Add(btnFindSimilar);

            // 2. Типовой CAD-мусор
            root.Children.Add(new TextBlock
            {
                Text = "2. БЫСТРЫЙ ПОИСК ТИПОВОГО МУСОРА ПО ВСЕМУ ЧЕРТЕЖУ:",
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.Gold,
                Margin = new Thickness(0, 0, 0, 6)
            });

            var presets = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
            Button MakePresetBtn(string title, Action onClick)
            {
                var b = new Button
                {
                    Content = title,
                    Padding = new Thickness(8, 4, 8, 4),
                    Margin = new Thickness(0, 0, 6, 6),
                    Background = new SolidColorBrush(Color.FromRgb(45, 55, 72)),
                    Foreground = Brushes.White
                };
                b.Click += (_, _) => onClick();
                return b;
            }

            presets.Children.Add(MakePresetBtn("Микро-штрихи (< 0.8 м)", () => FindMicroStrokes(0.8)));
            presets.Children.Add(MakePresetBtn("Дубликаты линий (Overkill)", FindDuplicateSegments));
            presets.Children.Add(MakePresetBtn("Нулевые / пустые объекты", FindZeroLengthEntities));
            presets.Children.Add(MakePresetBtn("Рамки, штампы, сетки, Defpoints", FindDraftingGarbageLayers));
            root.Children.Add(presets);

            _txtStats = new TextBlock
            {
                Text = "Нажмите кнопку поиска выше — программа подсветит найденные объекты на плане и покажет их количество.",
                Foreground = Brushes.LightCyan,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 12)
            };
            root.Children.Add(_txtStats);

            var bottomRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };

            var btnDelete = new Button
            {
                Content = "🗑 Удалить найденное (откат по Ctrl+Z)",
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(0, 0, 8, 0),
                Background = Brushes.Crimson,
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold
            };
            btnDelete.Click += (_, _) =>
            {
                if (_currentMatch.Count == 0)
                {
                    MessageBox.Show("Список найденных объектов пуст.", "Очистка схемы");
                    return;
                }

                _onDeleteConfirmed(_currentMatch, _currentTitle);
                Close();
            };

            var btnClose = new Button
            {
                Content = "Оставить выделенным и закрыть",
                Padding = new Thickness(10, 6, 10, 6),
                Background = Brushes.DimGray,
                Foreground = Brushes.White
            };
            btnClose.Click += (_, _) => Close();

            bottomRow.Children.Add(btnDelete);
            bottomRow.Children.Add(btnClose);
            _btnDelete = btnDelete;
            root.Children.Add(bottomRow);

            Content = root;

            if (_sample != null) RunSimilarSearch();
        }

        private void RunSimilarSearch()
        {
            double.TryParse(_tbMaxLen.Text.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double maxLen);
            if (maxLen <= 0) maxLen = 1.0;

            var matched = _project.CadEntities.Where(en =>
            {
                if (_chkOnlyNonNetworks.IsChecked == true && en.IsEngineeringNetwork) return false;
                if (_sample != null && _chkSameLayer.IsChecked == true && en.LayerName != _sample.LayerName) return false;
                if (_sample != null && _chkSameType.IsChecked == true && en.NetworkType != _sample.NetworkType) return false;
                if (_sample != null && _chkSameVertexCount.IsChecked == true && en.Points.Count != _sample.Points.Count) return false;
                if (_chkByMaxLength.IsChecked == true && CalcLength(en) > maxLen) return false;
                return true;
            }).ToList();

            ApplyMatch(matched, "Отбор похожих объектов");
        }

        private void FindMicroStrokes(double maxLenM)
        {
            var matched = _project.CadEntities
                .Where(en => !en.IsEngineeringNetwork && en.Points.Count >= 2 && CalcLength(en) <= maxLenM)
                .ToList();

            ApplyMatch(matched, $"Микро-штрихи (< {maxLenM:F1} м)");
        }

        private void FindDuplicateSegments()
        {
            var seen = new HashSet<string>();
            var dupes = new List<CadPolylineEntity>();

            foreach (var en in _project.CadEntities)
            {
                if (en.Points.Count < 2) continue;

                var p0 = en.Points[0];
                var p1 = en.Points[^1];
                string k1 = $"{en.Points.Count}:{p0.X:F2},{p0.Y:F2}->{p1.X:F2},{p1.Y:F2}";
                string k2 = $"{en.Points.Count}:{p1.X:F2},{p1.Y:F2}->{p0.X:F2},{p0.Y:F2}";

                if (!seen.Add(k1))
                    dupes.Add(en);
                else
                    seen.Add(k2);
            }

            ApplyMatch(dupes, "Дубликаты линий (Overkill)");
        }

        private void FindZeroLengthEntities()
        {
            var matched = _project.CadEntities
                .Where(en => !en.IsEngineeringNetwork && en.Points.Count >= 2 && CalcLength(en) < 0.02)
                .ToList();

            ApplyMatch(matched, "Нулевые / вырожденные объекты");
        }

        private void FindDraftingGarbageLayers()
        {
            var matched = _project.CadEntities
                .Where(en =>
                {
                    if (en.IsEngineeringNetwork) return false;

                    string l = (en.LayerName ?? string.Empty).ToLowerInvariant();
                    return l.Contains("defpoints") || l.Contains("viewport") || l.Contains("рамк") ||
                           l.Contains("штамп") || l.Contains("сетк") || l.Contains("оформл");
                })
                .ToList();

            ApplyMatch(matched, "Служебные слои (рамки, штампы, сетки)");
        }

        private void ApplyMatch(List<CadPolylineEntity> matched, string title)
        {
            _currentMatch = matched;
            _currentTitle = title;

            int layersCount = matched.Select(x => x.LayerName).Distinct().Count();
            double totalLen = matched.Sum(CalcLength);

            _txtStats.Text = $"✅ Найдено: {matched.Count:N0} объектов в {layersCount} слоях (суммарная длина {totalLen:N1} м). Они подсвечены голубым на схеме.";
            _onPreviewHighlight(matched);

            if (matched.Count > 0 && _btnDelete != null)
                UiSpotlightHighlighter.Highlight(_btnDelete, null, null);
        }

        private static double CalcLength(CadPolylineEntity en)
        {
            double len = 0;
            for (int i = 1; i < en.Points.Count; i++)
            {
                double dx = en.Points[i].X - en.Points[i - 1].X;
                double dy = en.Points[i].Y - en.Points[i - 1].Y;
                len += Math.Sqrt(dx * dx + dy * dy);
            }
            return len;
        }
    }
}
