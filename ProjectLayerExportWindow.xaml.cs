using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using Microsoft.Win32;
using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;

namespace ExpertNormCAD
{
    public partial class ProjectLayerExportWindow : Window
    {
        private readonly UnifiedProjectModel _project;
        private readonly ObservableCollection<LayerChoice> _layers = new();

        public ProjectLayerExportWindow(UnifiedProjectModel project)
        {
            InitializeComponent();
            _project = project ?? throw new ArgumentNullException(nameof(project));
            var states = project.LayerStates.ToDictionary(x => x.LayerName, x => x.IsVisible, StringComparer.OrdinalIgnoreCase);
            var names = project.CadEntities.Select(x => string.IsNullOrWhiteSpace(x.LayerName) ? "0" : x.LayerName)
                .Concat(project.TextLabels.Select(x => string.IsNullOrWhiteSpace(x.LayerName) ? "0" : x.LayerName))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase);
            foreach (string name in names)
            {
                int geometry = project.CadEntities.Count(x => string.Equals(string.IsNullOrWhiteSpace(x.LayerName) ? "0" : x.LayerName, name, StringComparison.OrdinalIgnoreCase));
                int labels = project.TextLabels.Count(x => string.Equals(string.IsNullOrWhiteSpace(x.LayerName) ? "0" : x.LayerName, name, StringComparison.OrdinalIgnoreCase));
                bool visible = states.TryGetValue(name, out bool stateVisible) ? stateVisible : true;
                _layers.Add(new LayerChoice { LayerName = name, IsSelected = visible, GeometryCount = geometry, LabelCount = labels });
            }
            LayersList.ItemsSource = _layers;
            UpdateSummary();
        }

        private void UpdateSummary() => TxtLayerSummary.Text = $"Слоёв выбрано: {_layers.Count(x => x.IsSelected)} из {_layers.Count}";
        private void LayerCheckBox_Click(object sender, RoutedEventArgs e) => UpdateSummary();
        private void SelectAll_Click(object sender, RoutedEventArgs e) { foreach (var layer in _layers) layer.IsSelected = true; UpdateSummary(); }
        private void SelectVisible_Click(object sender, RoutedEventArgs e)
        {
            var states = _project.LayerStates.ToDictionary(x => x.LayerName, x => x.IsVisible, StringComparer.OrdinalIgnoreCase);
            foreach (var layer in _layers) layer.IsSelected = states.TryGetValue(layer.LayerName, out bool visible) && visible;
            UpdateSummary();
        }
        private void ClearAll_Click(object sender, RoutedEventArgs e) { foreach (var layer in _layers) layer.IsSelected = false; UpdateSummary(); }

        private void Export_Click(object sender, RoutedEventArgs e)
        {
            var selected = _layers.Where(x => x.IsSelected).Select(x => x.LayerName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (selected.Count == 0)
            {
                MessageBox.Show(this, "Отметьте хотя бы один слой.", "Экспорт DXF", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var dlg = new SaveFileDialog { Title = "Сохранить выбранные слои проекта", Filter = "AutoCAD DXF (*.dxf)|*.dxf", FileName = "Проект_выбранные_слои.dxf" };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                var result = ProjectLayerExportEngine.ExportSelectedLayers(_project, dlg.FileName, selected,
                    ChkIncludeHidden.IsChecked == true, ChkIncludeLabels.IsChecked == true);
                TxtStatus.Text = $"Экспортировано объектов: {result.GeometryCount}; подписей: {result.LabelCount}.";
                MessageBox.Show(this, $"{TxtStatus.Text}\nФайл: {dlg.FileName}", "Экспорт завершён", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                TxtStatus.Text = "Ошибка экспорта: " + ex.Message;
                MessageBox.Show(this, ex.Message, "Ошибка экспорта DXF", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private sealed class LayerChoice
        {
            public string LayerName { get; set; } = string.Empty;
            public bool IsSelected { get; set; }
            public int GeometryCount { get; set; }
            public int LabelCount { get; set; }
            public string CountText => $"{GeometryCount} объектов · {LabelCount} подписей";
        }
    }
}