using System;
using System.Windows;
using System.Windows.Controls;

namespace ExpertNormCAD
{
    public partial class CameralPrintSheetWindow : Window
    {
        public event Action<int, string, string, bool, bool>? PrintRequested;
        public event Action<string>? ExportCadRequested;
        public event Action<int, string>? PreviewFrameRequested;

        public CameralPrintSheetWindow()
        {
            InitializeComponent();
        }

        private int GetScale() => int.TryParse((CmbPrintScale.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int s) ? s : 500;
        private string GetPaper() => (CmbPaperSize.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "A3";
        private string GetScope() => (CmbLayerScope.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "All";

        private void PrintOrPdf_Click(object sender, RoutedEventArgs e)
        {
            PrintRequested?.Invoke(GetScale(), GetPaper(), GetScope(), ChkDrawGrid.IsChecked == true, ChkDrawFrame.IsChecked == true);
        }

        private void ExportCad_Click(object sender, RoutedEventArgs e)
        {
            ExportCadRequested?.Invoke(GetScope());
        }

        private void ToggleSheetFrameOnMap_Click(object sender, RoutedEventArgs e)
        {
            PreviewFrameRequested?.Invoke(GetScale(), GetPaper());
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();
    }
}
