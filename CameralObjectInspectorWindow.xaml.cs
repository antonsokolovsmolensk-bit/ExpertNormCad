using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;

namespace ExpertNormCAD
{
    public sealed class SemanticRowItem
    {
        public string SemCode { get; set; } = "";
        public string SemName { get; set; } = "";
        public string SemValue { get; set; } = "";
    }

    public partial class CameralObjectInspectorWindow : Window
    {
        public Action<CadPolylineEntity, string>? CreateMapLabelRequested;
        public Action? EntityUpdated;

        private CadPolylineEntity? _entity;
        public ObservableCollection<SemanticRowItem> Rows { get; } = new();

        public CameralObjectInspectorWindow()
        {
            InitializeComponent();
            DgSemantics.ItemsSource = Rows;
        }

        public void InspectEntity(CadPolylineEntity? ent)
        {
            _entity = ent;
            Rows.Clear();
            if (ent == null)
            {
                TxtObjHeader.Text = "Объект не выбран (кликните по объекту на карте)";
                TxtObjMetrics.Text = "Метрика: —";
                return;
            }

            var obj = CameralClassifierEngineV2.FindByCode(ent.Material);
            TxtObjHeader.Text = obj != null
                ? $"[{obj.Code}] {obj.Name} → слой [{obj.LayerName}]"
                : $"Код: {ent.Material} → слой [{ent.LayerName}]";

            bool closed = ent.Points.Count >= 3 && ent.Points[0] == ent.Points[^1];
            var m = CameralTopologyEngineV2.CalcMetrics(ent.Points.Select(p => new Point(p.X, p.Y)).ToList(), closed);
            TxtObjMetrics.Text = $"Точек: {ent.Points.Count} | Длина: {m.LengthMeters:F2} м | Площадь: {m.AreaSqMeters:F2} кв.м";

            string raw = ent.BlockName ?? "";
            foreach (var part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=', 2);
                if (kv.Length == 2)
                    Rows.Add(new SemanticRowItem { SemCode = kv[0].Trim(), SemName = ResolveSemTitle(kv[0].Trim()), SemValue = kv[1].Trim() });
            }

            if (Rows.Count == 0 && obj != null && !string.IsNullOrWhiteSpace(obj.DefaultSemantics))
            {
                foreach (var part in obj.DefaultSemantics.Split(';', StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = part.Split('=', 2);
                    Rows.Add(new SemanticRowItem { SemCode = kv[0].Trim(), SemName = kv[0].Trim(), SemValue = kv.Length > 1 ? kv[1].Trim() : "" });
                }
            }
        }

        private static string ResolveSemTitle(string code) => code switch
        {
            "9" => "Собственное название",
            "401" or "4" or "Z" => "Абсолютная высота (Z)",
            "1" => "Материал",
            "2" => "Диаметр / Этажность",
            "3" => "Назначение / Давление",
            _ => code
        };

        private void AddSemanticRow_Click(object sender, RoutedEventArgs e)
        {
            if (CmbPresetSem.SelectedItem is ComboBoxItem ci && ci.Tag is string tag)
            {
                var parts = tag.Split('|');
                Rows.Add(new SemanticRowItem
                {
                    SemCode = parts[0],
                    SemName = parts.Length > 1 ? parts[1] : parts[0],
                    SemValue = TbNewSemVal.Text.Trim()
                });
                TbNewSemVal.Clear();
            }
        }

        private void RemoveSemanticRow_Click(object sender, RoutedEventArgs e)
        {
            if (DgSemantics.SelectedItem is SemanticRowItem row)
                Rows.Remove(row);
        }

        private void SaveSemantics_Click(object sender, RoutedEventArgs e)
        {
            if (_entity == null) return;
            _entity.BlockName = string.Join(";", Rows.Select(r => $"{r.SemCode}={r.SemValue}"));
            _entity.IsUserEdited = true;
            EntityUpdated?.Invoke();
        }

        private void SignSelectedSemantic_Click(object sender, RoutedEventArgs e)
        {
            if (_entity == null) return;
            SaveSemantics_Click(sender, e);

            var row = DgSemantics.SelectedItem as SemanticRowItem ?? Rows.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r.SemValue));
            if (row != null && !string.IsNullOrWhiteSpace(row.SemValue))
                CreateMapLabelRequested?.Invoke(_entity, row.SemValue);
        }
    }
}
