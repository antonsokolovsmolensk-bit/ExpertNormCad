using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ExpertNormCAD
{
    public partial class CameralProcessingWindow
    {
        private void InitZInterpolationTool()
        {
            if (TopToolsPanel is Panel topPanel &&
                !topPanel.Children.OfType<Button>().Any(b => b.Name == "BtnCamInterpolateZ"))
            {
                var btnZ = new Button
                {
                    Name = "BtnCamInterpolateZ",
                    Content = "📐 Высоты Z",
                    Background = new SolidColorBrush(Color.FromRgb(13, 148, 136)),
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.SemiBold,
                    Padding = new Thickness(6, 2, 6, 2),
                    FontSize = 11,
                    Margin = new Thickness(0, 0, 4, 0),
                    ToolTip = "Автоматически прописать и проинтерполировать высоты Z в вершинах уже нарисованных объектов (бордюров, дорог, сетей) по пикетам и подписям отметок"
                };
                btnZ.Click += BtnCamInterpolateZ_Click;

                int idx = topPanel.Children.IndexOf(BtnNewCameralMap);
                topPanel.Children.Insert(Math.Max(0, idx), btnZ);
            }
        }

        private void BtnCamInterpolateZ_Click(object sender, RoutedEventArgs e)
        {
            var selectedTargets = new List<CadPolylineEntity>();
            if (_cameralSelectedEntity != null) selectedTargets.Add(_cameralSelectedEntity);
            if (_selectedEnt != null && !selectedTargets.Contains(_selectedEnt)) selectedTargets.Add(_selectedEnt);

            bool onlySelected = false;
            if (selectedTargets.Count > 0)
            {
                var ask = MessageBox.Show(
                    $"Выделен объект: «{selectedTargets[0].LayerName}» ({selectedTargets[0].Points.Count} вершин).\n\n" +
                    "• Нажмите «Да» — проинтерполировать высоты Z ТОЛЬКО для выделенного объекта.\n" +
                    "• Нажмите «Нет» — проинтерполировать высоты Z для ВСЕХ видимых объектов на карте.",
                    "📐 Интерполяция высот Z по объектам",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Question);

                if (ask == MessageBoxResult.Cancel) return;
                onlySelected = (ask == MessageBoxResult.Yes);
            }

            // 1. Все источники высотных отметок на чертеже (пикеты POINT с Z + числовые подписи TEXT)
            var zSources = new List<(double X, double Y, double Z)>();

            foreach (var ent in _project.CadEntities)
            {
                if (!ent.IsVisible) continue;
                for (int i = 0; i < ent.Points.Count && i < ent.PointZ.Count; i++)
                {
                    double z = ent.PointZ[i];
                    if (Math.Abs(z) >= 0.05 && Math.Abs(z) < 2000.0 && double.IsFinite(z))
                        zSources.Add((ent.Points[i].X, ent.Points[i].Y, z));
                }
            }

            foreach (var lbl in _project.TextLabels)
            {
                if (!lbl.IsVisible || string.IsNullOrWhiteSpace(lbl.Text)) continue;
                string clean = lbl.Text.Trim().Replace(',', '.').TrimEnd('м', 'm', 'M', ' ');
                if (double.TryParse(clean, NumberStyles.Any, CultureInfo.InvariantCulture, out double tz) &&
                    Math.Abs(tz) >= 0.05 && Math.Abs(tz) < 2000.0 && double.IsFinite(tz))
                {
                    zSources.Add((lbl.X, lbl.Y, tz));
                }
            }

            if (zSources.Count == 0)
            {
                MessageBox.Show(
                    "На чертеже не найдено высотных пикетов (POINT с Z) или подписей отметок (TEXT) для интерполяции.",
                    "Интерполяция высот Z");
                return;
            }

            PushCameralUndoState("Интерполяция высот Z по объектам");

            var targets = onlySelected
                ? selectedTargets
                : _project.CadEntities.Where(en => en.IsVisible && en.Points.Count >= 1 &&
                                                   !(en.LayerName ?? "").StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase)).ToList();

            int updatedEntities = 0;
            int updatedVertices = 0;

            foreach (var ent in targets)
            {
                // Выравниваем длину списка отметок под количество вершин
                while (ent.PointZ.Count < ent.Points.Count)
                    ent.PointZ.Add(0.0);

                bool entityChanged = false;

                // Шаг А: IDW-интерполяция по ближайшим высотным источникам (пикеты и подписи отметок)
                for (int i = 0; i < ent.Points.Count; i++)
                {
                    if (Math.Abs(ent.PointZ[i]) >= 0.05 && double.IsFinite(ent.PointZ[i]))
                        continue;

                    double wx = ent.Points[i].X, wy = ent.Points[i].Y;
                    double bestExactDist = 0.25;
                    double? exactZ = null;

                    double sumW = 0.0, sumWZ = 0.0;
                    int nearCount = 0;

                    for (int s = 0; s < zSources.Count; s++)
                    {
                        var src = zSources[s];
                        double dx = src.X - wx, dy = src.Y - wy;
                        if (Math.Abs(dx) > 25.0 || Math.Abs(dy) > 25.0) continue;

                        double d = Math.Sqrt(dx * dx + dy * dy);
                        if (d < bestExactDist) { bestExactDist = d; exactZ = src.Z; }

                        double w = 1.0 / (d * d + 0.04);
                        sumW += w;
                        sumWZ += w * src.Z;
                        nearCount++;
                    }

                    if (exactZ.HasValue)
                    {
                        ent.PointZ[i] = exactZ.Value;
                        updatedVertices++;
                        entityChanged = true;
                    }
                    else if (nearCount > 0 && sumW > 0)
                    {
                        ent.PointZ[i] = Math.Round(sumWZ / sumW, 3);
                        updatedVertices++;
                        entityChanged = true;
                    }
                }

                // Шаг Б: линейное сглаживание уклона между опорными отметками
                if (ent.Points.Count >= 3)
                {
                    var known = new List<int>();
                    for (int i = 0; i < ent.Points.Count; i++)
                        if (Math.Abs(ent.PointZ[i]) >= 0.05) known.Add(i);

                    if (known.Count >= 2 && known.Count < ent.Points.Count)
                    {
                        for (int k = 0; k + 1 < known.Count; k++)
                        {
                            int a = known[k], b = known[k + 1];
                            if (b - a <= 1) continue;

                            double zA = ent.PointZ[a], zB = ent.PointZ[b];
                            for (int m = a + 1; m < b; m++)
                            {
                                double t = (double)(m - a) / (b - a);
                                ent.PointZ[m] = Math.Round(zA + (zB - zA) * t, 3);
                                updatedVertices++;
                                entityChanged = true;
                            }
                        }
                    }
                }

                if (entityChanged)
                {
                    ent.IsUserEdited = true;
                    updatedEntities++;
                }
            }

            _sceneCacheDirty = true;
            CameralCanvas?.InvalidateVisual();
            _onProjectUpdated?.Invoke();

            string msg = $"Интерполяция высот Z завершена: обновлено объектов — {updatedEntities}, вершин — {updatedVertices} (опорных отметок использовано: {zSources.Count}).";
            SetProminentTrackHint(msg, false);
            MessageBox.Show(msg + "\n\nЕсли нужно вернуть исходные высоты — нажмите «↶ Отменить» (Ctrl+Z).", "📐 Высоты Z прописаны");
        }
    }
}
