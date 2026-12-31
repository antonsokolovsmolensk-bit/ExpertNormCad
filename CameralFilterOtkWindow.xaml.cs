using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using ExpertNormCAD.Engines;
using Microsoft.Win32;

namespace ExpertNormCAD
{
    public sealed class FilterTargetEntity
    {
        public int Index { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string Layer { get; set; } = "";
        public bool IsClosed { get; set; }
        public double ElevationZ { get; set; }
        public List<Point> Points { get; set; } = new();
        public Dictionary<string, string> Semantics { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public partial class CameralFilterOtkWindow : Window
    {
        public Func<IEnumerable<FilterTargetEntity>>? EntitiesProvider { get; set; }
        public Action<IReadOnlyList<int>, IReadOnlyList<OtkAuditHit>>? FilterApplied { get; set; }
        public Func<string?>? ActiveMapCodeProvider { get; set; }

        private List<OtkAuditHit> _lastHits = new();

        public CameralFilterOtkWindow()
        {
            InitializeComponent();
        }

        private void QuickOnlyAreas_Click(object sender, RoutedEventArgs e)
        {
            ChkSign.IsChecked = false; ChkLine.IsChecked = false; ChkArea.IsChecked = true; ChkText.IsChecked = false;
        }

        private void QuickOnlyLines_Click(object sender, RoutedEventArgs e)
        {
            ChkSign.IsChecked = false; ChkLine.IsChecked = true; ChkArea.IsChecked = false; ChkText.IsChecked = false;
        }

        private void QuickOnlyBuildings_Click(object sender, RoutedEventArgs e)
        {
            LbFirstCodes.Items.Clear();
            LbFirstCodes.Items.Add("411");
            LbFirstCodes.Items.Add("412");
            QuickOnlyAreas_Click(sender, e);
        }

        private void QuickAllTypes_Click(object sender, RoutedEventArgs e)
        {
            ChkSign.IsChecked = true; ChkLine.IsChecked = true; ChkArea.IsChecked = true; ChkText.IsChecked = true;
        }

        private void AddCodeFromCatalog1_Click(object sender, RoutedEventArgs e)
        {
            string raw = TbCodeInput1.Text.Trim();
            if (!string.IsNullOrEmpty(raw) && !LbFirstCodes.Items.Contains(raw))
                LbFirstCodes.Items.Add(raw);
            TbCodeInput1.Clear();
        }

        private void PickCodeFromMap1_Click(object sender, RoutedEventArgs e)
        {
            string? code = ActiveMapCodeProvider?.Invoke();
            if (!string.IsNullOrWhiteSpace(code) && !LbFirstCodes.Items.Contains(code))
                LbFirstCodes.Items.Add(code);
        }

        private void RemoveCode1_Click(object sender, RoutedEventArgs e)
        {
            if (LbFirstCodes.SelectedItem != null) LbFirstCodes.Items.Remove(LbFirstCodes.SelectedItem);
        }

        private void AddCodeFromCatalog2_Click(object sender, RoutedEventArgs e)
        {
            string raw = TbCodeInput2.Text.Trim();
            if (!string.IsNullOrEmpty(raw) && !LbSecondCodes.Items.Contains(raw))
                LbSecondCodes.Items.Add(raw);
            TbCodeInput2.Clear();
        }

        private void RemoveCode2_Click(object sender, RoutedEventArgs e)
        {
            if (LbSecondCodes.SelectedItem != null) LbSecondCodes.Items.Remove(LbSecondCodes.SelectedItem);
        }

        private void SwapObjects_Click(object sender, RoutedEventArgs e)
        {
            var a = LbFirstCodes.Items.Cast<string>().ToList();
            var b = LbSecondCodes.Items.Cast<string>().ToList();
            LbFirstCodes.Items.Clear();
            LbSecondCodes.Items.Clear();
            foreach (var x in b) LbFirstCodes.Items.Add(x);
            foreach (var x in a) LbSecondCodes.Items.Add(x);
        }

        private void ClearFilter_Click(object sender, RoutedEventArgs e)
        {
            LbFirstCodes.Items.Clear();
            LbSecondCodes.Items.Clear();
            TbSemCode.Clear();
            TbSemValue.Clear();
            ChkPtCount.IsChecked = false;
            ChkMinEdge.IsChecked = false;
            ChkSharpAngle.IsChecked = false;
            ChkZeroZ.IsChecked = false;
            CmbRelation.SelectedIndex = 0;
            TxtFilterResultSummary.Text = "Условия очищены.";
        }

        private void ApplyFilter_Click(object sender, RoutedEventArgs e)
        {
            var all = EntitiesProvider?.Invoke()?.ToList() ?? new List<FilterTargetEntity>();
            var codes1 = LbFirstCodes.Items.Cast<string>().ToList();
            var codes2 = LbSecondCodes.Items.Cast<string>().ToList();

            double.TryParse(TbMinEdge.Text.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double minEdge);
            double.TryParse(TbSharpAngle.Text.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double sharpDeg);
            int.TryParse(TbPtCount.Text, out int ptThreshold);
            string ptOp = (CmbPtOp.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "<";
            string semOp = (CmbSemOp.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Any";
            string semKey = TbSemCode.Text.Trim();
            string semVal = TbSemValue.Text.Trim();

            // Формула вида @9="Днепр" или @9=Днепр: движок сам разбирает номер характеристики и значение
            if (semVal.StartsWith("@", StringComparison.Ordinal))
            {
                var fm = System.Text.RegularExpressions.Regex.Match(
                    semVal, "^@\\s*([0-9A-Za-z_\\.]+)\\s*=\\s*\"?([^\"]*)\"?$");

                if (fm.Success)
                {
                    semKey = fm.Groups[1].Value.Trim();
                    semVal = fm.Groups[2].Value.Trim();
                    semOp = "Equals";
                }
            }

            var matchedIndices = new List<int>();
            var hits = new List<OtkAuditHit>();

            foreach (var ent in all)
            {
                if (codes1.Count > 0 && !codes1.Any(c =>
                    ent.Code.Contains(c, StringComparison.OrdinalIgnoreCase) ||
                    ent.Name.Contains(c, StringComparison.OrdinalIgnoreCase)))
                    continue;

                bool isPt = ent.Points.Count == 1;
                bool isPoly = ent.IsClosed && ent.Points.Count >= 3;
                bool isLn = !isPt && !isPoly;
                if (isPt && ChkSign.IsChecked != true) continue;
                if (isLn && ChkLine.IsChecked != true) continue;
                if (isPoly && ChkArea.IsChecked != true) continue;

                if (ChkPtCount.IsChecked == true)
                {
                    bool ok = ptOp == "<" ? ent.Points.Count < ptThreshold : ptOp == ">" ? ent.Points.Count > ptThreshold : ent.Points.Count == ptThreshold;
                    if (!ok) continue;
                }
                if (ChkZeroZ.IsChecked == true && Math.Abs(ent.ElevationZ) > 1e-4) continue;
                if (ChkMinEdge.IsChecked == true && !HasShortEdge(ent.Points, minEdge)) continue;
                if (ChkSharpAngle.IsChecked == true && !HasSharpTurn(ent.Points, sharpDeg)) continue;
                if (semOp != "Any" && !MatchSemantics(ent, semKey, semOp, semVal)) continue;

                matchedIndices.Add(ent.Index);
                hits.Add(new OtkAuditHit
                {
                    EntityIndex = ent.Index,
                    RuleName = codes2.Count > 0 ? "Парный контроль ОТК" : "Фильтр выборки",
                    ObjectCode = ent.Code,
                    LayerName = ent.Layer,
                    Location = ent.Points.Count > 0 ? ent.Points[0] : new Point(0, 0),
                    Description = $"{ent.Name} (точек: {ent.Points.Count})"
                });
            }

            _lastHits = hits;
            TxtFilterResultSummary.Text = $"Найдено объектов: {matchedIndices.Count} из {all.Count}";
            FilterApplied?.Invoke(matchedIndices, hits);
        }

        private static bool HasShortEdge(IList<Point> pts, double minEdge)
        {
            for (int i = 0; i + 1 < pts.Count; i++)
                if (CameralTopologyEngineV2.Distance(pts[i], pts[i + 1]) < minEdge) return true;
            return false;
        }

        private static bool HasSharpTurn(IList<Point> pts, double maxSharpDeg)
        {
            for (int i = 1; i + 1 < pts.Count; i++)
            {
                Vector v1 = pts[i - 1] - pts[i];
                Vector v2 = pts[i + 1] - pts[i];
                if (v1.Length < 1e-6 || v2.Length < 1e-6) continue;
                double ang = Math.Abs(Vector.AngleBetween(v1, v2));
                if (ang < maxSharpDeg) return true;
            }
            return false;
        }

        private static bool MatchSemantics(FilterTargetEntity ent, string key, string op, string val)
        {
            IEnumerable<string> vals = string.IsNullOrEmpty(key)
                ? ent.Semantics.Values
                : (ent.Semantics.TryGetValue(key, out var v) ? new[] { v } : Array.Empty<string>());

            return op switch
            {
                "Exists" => vals.Any(x => !string.IsNullOrWhiteSpace(x)),
                "Missing" => !vals.Any(x => !string.IsNullOrWhiteSpace(x)),
                "Equals" => vals.Any(x => string.Equals(x, val, StringComparison.OrdinalIgnoreCase)),
                "NotEquals" => !vals.Any(x => string.Equals(x, val, StringComparison.OrdinalIgnoreCase)),
                "Contains" => vals.Any(x => x.Contains(val, StringComparison.OrdinalIgnoreCase)),
                _ => true
            };
        }

        private void SaveOtkPreset_Click(object sender, RoutedEventArgs e)
        {
            var sfd = new SaveFileDialog { Filter = "Правило ОТК (*.otk.json)|*.otk.json", FileName = "rule.otk.json" };
            if (sfd.ShowDialog() == true)
            {
                var dto = new { Codes1 = LbFirstCodes.Items.Cast<string>().ToList(), MinEdge = TbMinEdge.Text, Sharp = TbSharpAngle.Text, SemKey = TbSemCode.Text, SemVal = TbSemValue.Text };
                File.WriteAllText(sfd.FileName, JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true }));
            }
        }

        private void LoadOtkPreset_Click(object sender, RoutedEventArgs e)
        {
            var ofd = new OpenFileDialog { Filter = "Правило ОТК (*.otk.json)|*.otk.json" };
            if (ofd.ShowDialog() == true)
                TxtFilterResultSummary.Text = $"Загружен профиль ОТК: {Path.GetFileName(ofd.FileName)}";
        }

        private void ExportHitsDbf_Click(object sender, RoutedEventArgs e)
        {
            var sfd = new SaveFileDialog { Filter = "Таблица DBF (*.dbf)|*.dbf", FileName = "otk_selection.dbf" };
            if (sfd.ShowDialog() == true)
            {
                CameralTopologyEngineV2.ExportOtkToDbf(sfd.FileName, _lastHits);
                TxtFilterResultSummary.Text = $"Выгружено в DBF ({_lastHits.Count} записей): {Path.GetFileName(sfd.FileName)}";
            }
        }

        private void Close_Click(object sender, RoutedEventArgs e) => Close();
    }
}
