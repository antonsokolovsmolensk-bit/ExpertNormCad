using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ExpertNormCAD.Core;

namespace ExpertNormCAD
{
    public partial class CameralSelectionWindow : Window
    {
        public event Action<int>? NavigateStepRequested;
        public event Action? ClearRequested;
        public event Action<string, string>? BatchSemanticRequested;
        public event Action<string>? BatchGeometryOpRequested;
        public event Action? OpenFilterRequested;

        public CameralSelectionWindow()
        {
            InitializeComponent();
        }

        public void UpdateCount(int total, int currentOneBased)
        {
            if (TxtSelCounter != null)
                TxtSelCounter.Text = $"Выбрано объектов: {total} (Текущий: {currentOneBased})";
        }

        private void PrevObj_Click(object sender, RoutedEventArgs e) => NavigateStepRequested?.Invoke(-1);
        private void NextObj_Click(object sender, RoutedEventArgs e) => NavigateStepRequested?.Invoke(1);
        private void ClearSel_Click(object sender, RoutedEventArgs e) => ClearRequested?.Invoke();

        private void ApplyBatchSemantic_Click(object sender, RoutedEventArgs e)
        {
            string code = (CmbBatchSemCode.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "9";
            string val = TbBatchSemValue.Text.Trim();
            if (!string.IsNullOrEmpty(val))
                BatchSemanticRequested?.Invoke(code, val);
        }

        private void BatchRecode_Click(object sender, RoutedEventArgs e) => BatchGeometryOpRequested?.Invoke("Recode");
        private void BatchSmooth_Click(object sender, RoutedEventArgs e) => BatchGeometryOpRequested?.Invoke("Smooth");
        private void BatchFilter_Click(object sender, RoutedEventArgs e) => BatchGeometryOpRequested?.Invoke("Filter");
        private void BatchSwap_Click(object sender, RoutedEventArgs e) => BatchGeometryOpRequested?.Invoke("Swap");
        private void BatchDelete_Click(object sender, RoutedEventArgs e) => BatchGeometryOpRequested?.Invoke("Delete");
        private void OpenFilter_Click(object sender, RoutedEventArgs e) => OpenFilterRequested?.Invoke();
    }
}
