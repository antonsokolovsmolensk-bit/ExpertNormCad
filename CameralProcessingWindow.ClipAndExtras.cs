using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;

namespace ExpertNormCAD
{
    public partial class CameralProcessingWindow
    {
        private CadPolylineEntity? _clipMaskPolygon;

        private bool ExecuteExtraToolClick(double wx, double wy, MouseButton button)
        {
            double tol = 10.0 / Math.Max(0.15, _zoom);

            // Завершение выборки произвольным контуром (SelPoly) по ПКМ
            if (button == MouseButton.Right && _activeToolId == "SelPoly" && _draftPts.Count >= 3)
            {
                var matched = _project.CadEntities
                    .Where(en => en.IsVisible && en.Points.Count > 0 && en.Points.Any(p => IsPointInPolygon(p, _draftPts)))
                    .ToList();

                SetSelectionBatch(matched, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
                _draftPts.Clear();
                CameralCanvas.InvalidateVisual();
                return true;
            }

            if (button != MouseButton.Left) return false;

            // 1. Обрезать объект площадным объектом (ClipByObj)
            if (_activeToolId == "ClipByObj")
            {
                var hit = FindEntityNearWorld(wx, wy, tol, out _, out _);
                if (hit == null) return false;

                if (_clipMaskPolygon == null)
                {
                    if (hit.Points.Count < 3)
                    {
                        TxtCameralStatus.Text = "Обрезка: сначала укажите замкнутый площадной объект (границу обрезки).";
                        return true;
                    }
                    _clipMaskPolygon = hit;
                    TxtCameralStatus.Text = "Граница обрезки выбрана. Теперь кликните по линии/объекту, который нужно обрезать по этой границе.";
                    return true;
                }
                else
                {
                    if (hit == _clipMaskPolygon) return true;

                    var clipped = ClipPolylineInsidePolygon(hit.Points, _clipMaskPolygon.Points);
                    if (clipped.Count >= 2)
                    {
                        hit.Points.Clear();
                        hit.Points.AddRange(clipped);
                        hit.IsUserEdited = true;
                        _sceneCacheDirty = true;
                        TxtCameralStatus.Text = "Объект обрезан по границе площадного объекта.";
                    }
                    else
                    {
                        TxtCameralStatus.Text = "Объект не пересекает границу или полностью вне её.";
                    }

                    _clipMaskPolygon = null;
                    CameralCanvas.InvalidateVisual();
                    return true;
                }
            }

            // 2. Выборка рамкой (SelRect — 2 клика углов рамки)
            if (_activeToolId == "SelRect")
            {
                _draftPts.Add((wx, wy));
                if (_draftPts.Count == 2)
                {
                    double x0 = Math.Min(_draftPts[0].X, _draftPts[1].X), x1 = Math.Max(_draftPts[0].X, _draftPts[1].X);
                    double y0 = Math.Min(_draftPts[0].Y, _draftPts[1].Y), y1 = Math.Max(_draftPts[0].Y, _draftPts[1].Y);

                    var matched = _project.CadEntities
                        .Where(en => en.IsVisible && en.Points.Any(p => p.X >= x0 && p.X <= x1 && p.Y >= y0 && p.Y <= y1))
                        .ToList();

                    SetSelectionBatch(matched, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
                    _draftPts.Clear();
                }
                CameralCanvas.InvalidateVisual();
                return true;
            }

            // 3. Выборка произвольным контуром (SelPoly — набор вершин ЛКМ, ПКМ завершить)
            if (_activeToolId == "SelPoly")
            {
                _draftPts.Add((wx, wy));
                CameralCanvas.InvalidateVisual();
                return true;
            }

            // 4. Выборка всего внутри указанного площадного объекта (SelByPoly)
            if (_activeToolId == "SelByPoly")
            {
                var poly = FindEntityNearWorld(wx, wy, tol, out _, out _);
                if (poly != null && poly.Points.Count >= 3)
                {
                    var matched = _project.CadEntities
                        .Where(en => en != poly && en.IsVisible && en.Points.Count > 0 && en.Points.All(p => IsPointInPolygon(p, poly.Points)))
                        .ToList();

                    SetSelectionBatch(matched, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
                }
                return true;
            }

            // 5. Поворот объекта на 15° вокруг кликнутой точки (RotateObj)
            if (_activeToolId == "RotateObj")
            {
                var ent = FindEntityNearWorld(wx, wy, tol, out _, out _);
                if (ent != null)
                {
                    var rot = CameralTopologyEngineV2.RotatePoints(
                        ent.Points.Select(p => new Point(p.X, p.Y)).ToList(), new Point(wx, wy), 15.0);

                    ent.Points.Clear();
                    ent.Points.AddRange(rot.Select(p => (p.X, p.Y)));
                    ent.IsUserEdited = true;
                    _sceneCacheDirty = true;

                    TxtCameralStatus.Text = "Объект повёрнут на 15° вокруг указанной точки.";
                    CameralCanvas.InvalidateVisual();
                    return true;
                }
            }

            // 6. Зеркальное отражение объекта (MirrorObj)
            if (_activeToolId == "MirrorObj")
            {
                var ent = FindEntityNearWorld(wx, wy, tol, out _, out _);
                if (ent != null && ent.Points.Count >= 2)
                {
                    var p0 = ent.Points[0];
                    var mir = CameralTopologyEngineV2.MirrorPoints(
                        ent.Points.Select(p => new Point(p.X, p.Y)).ToList(),
                        new Point(p0.X, p0.Y), new Point(p0.X, p0.Y + 10.0));

                    ent.Points.Clear();
                    mir.ForEach(p => ent.Points.Add((p.X, p.Y)));
                    ent.IsUserEdited = true;
                    _sceneCacheDirty = true;

                    TxtCameralStatus.Text = "Объект зеркально отражён.";
                    CameralCanvas.InvalidateVisual();
                    return true;
                }
            }

            // 7. Подпись объекта на карте (TextObj)
            if (_activeToolId == "TextObj")
            {
                var ent = FindEntityNearWorld(wx, wy, tol, out _, out _);
                string labelText = ent != null && !string.IsNullOrWhiteSpace(ent.BlockName)
                    ? ent.BlockName
                    : (_selectedObjItem?.Name ?? "Подпись");

                var lblEnt = new CadPolylineEntity
                {
                    LayerName = "Подписи_ГОСТ",
                    Material = "99100010",
                    BlockName = $"9={labelText}",
                    IsUserEdited = true
                };
                lblEnt.Points.Add((wx, wy));
                _project.CadEntities.Add(lblEnt);
                _sceneCacheDirty = true;

                TxtCameralStatus.Text = $"Добавлена подпись по ГОСТ: «{labelText}»";
                CameralCanvas.InvalidateVisual();
                return true;
            }

            return false;
        }

        private static bool IsPointInPolygon((double X, double Y) pt, IReadOnlyList<(double X, double Y)> poly)
        {
            bool inside = false;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            {
                if (((poly[i].Y > pt.Y) != (poly[j].Y > pt.Y)) &&
                    (pt.X < (poly[j].X - poly[i].X) * (pt.Y - poly[i].Y) / (poly[j].Y - poly[i].Y + 1e-12) + poly[i].X))
                    inside = !inside;
            }
            return inside;
        }

        private static List<(double X, double Y)> ClipPolylineInsidePolygon(
            IReadOnlyList<(double X, double Y)> line, IReadOnlyList<(double X, double Y)> poly)
        {
            var res = new List<(double X, double Y)>();

            for (int i = 0; i < line.Count; i++)
            {
                bool inA = IsPointInPolygon(line[i], poly);
                if (inA) res.Add(line[i]);

                if (i + 1 < line.Count)
                {
                    bool inB = IsPointInPolygon(line[i + 1], poly);
                    if (inA != inB)
                    {
                        for (int k = 0; k < poly.Count; k++)
                        {
                            var c = poly[k];
                            var d = poly[(k + 1) % poly.Count];
                            double d1x = line[i + 1].X - line[i].X, d1y = line[i + 1].Y - line[i].Y;
                            double d2x = d.X - c.X, d2y = d.Y - c.Y;
                            double den = d1x * d2y - d1y * d2x;
                            if (Math.Abs(den) < 1e-9) continue;

                            double t = ((c.X - line[i].X) * d2y - (c.Y - line[i].Y) * d2x) / den;
                            double u = ((c.X - line[i].X) * d1y - (c.Y - line[i].Y) * d1x) / den;
                            if (t >= 0 && t <= 1 && u >= 0 && u <= 1)
                            {
                                res.Add((line[i].X + t * d1x, line[i].Y + t * d1y));
                                break;
                            }
                        }
                    }
                }
            }
            return res;
        }
            /// <summary>F5 / Кнопка «Инфо» — Инспектор семантики ГИС и высот Z по вершинам выделенного объекта.</summary>
        public void OpenGisSemanticsInspectorF5(CadPolylineEntity? target)
        {
            if (target == null)
            {
                MessageBox.Show("Сначала выделите объект на карте для просмотра и редактирования семантики (F5).", "Инспектор семантики ГИС (F5)");
                return;
            }

            var dlg = new Window
            {
                Title = $"📋 Инспектор семантики ГИС (F5) — {target.LayerName}",
                Width = 540,
                Height = 470,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(15, 23, 42)),
                Foreground = System.Windows.Media.Brushes.White
            };

            var root = new System.Windows.Controls.DockPanel { Margin = new Thickness(14) };

            var form = new System.Windows.Controls.StackPanel();

            form.Children.Add(new System.Windows.Controls.TextBlock { Text = "Слой ГОСТ:", Foreground = System.Windows.Media.Brushes.LightSkyBlue, FontWeight = FontWeights.SemiBold });
            var txtLayer = new System.Windows.Controls.TextBox
            {
                Text = target.LayerName,
                Margin = new Thickness(0, 2, 0, 8),
                Padding = new Thickness(6, 4, 6, 4),
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 41, 59)),
                Foreground = System.Windows.Media.Brushes.White
            };
            form.Children.Add(txtLayer);

            form.Children.Add(new System.Windows.Controls.TextBlock { Text = "Код объекта (Material):", Foreground = System.Windows.Media.Brushes.LightSkyBlue, FontWeight = FontWeights.SemiBold });
            var txtCode = new System.Windows.Controls.TextBox
            {
                Text = target.Material,
                Margin = new Thickness(0, 2, 0, 8),
                Padding = new Thickness(6, 4, 6, 4),
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 41, 59)),
                Foreground = System.Windows.Media.Brushes.White
            };
            form.Children.Add(txtCode);

            form.Children.Add(new System.Windows.Controls.TextBlock { Text = "Семантика объекта (FieldSemantics: 9=Название; 401=Высота; КАБЕЛЕЙ=4; ОВТ/ОНТ):", Foreground = System.Windows.Media.Brushes.LightSkyBlue, FontWeight = FontWeights.SemiBold });
            string initSem = !string.IsNullOrWhiteSpace(target.FieldSemantics)
                ? target.FieldSemantics
                : (target.BlockName == "AUTO_VISION" ? "" : target.BlockName);
            var txtSem = new System.Windows.Controls.TextBox
            {
                Text = initSem,
                Margin = new Thickness(0, 2, 0, 8),
                Padding = new Thickness(6, 4, 6, 4),
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 41, 59)),
                Foreground = System.Windows.Media.Brushes.White
            };
            form.Children.Add(txtSem);

            // Перепад высот начала и конца (Z_нач -> Z_кон с автоинтерполяцией)
            double zStart = target.PointZ.Count > 0 ? target.PointZ[0] : 0.0;
            double zEnd = target.PointZ.Count > 0 ? target.PointZ[^1] : 0.0;

            var zPanel = new System.Windows.Controls.WrapPanel { Margin = new Thickness(0, 2, 0, 8) };
            zPanel.Children.Add(new System.Windows.Controls.TextBlock { Text = "Z нач (м): ", VerticalAlignment = VerticalAlignment.Center });
            var txtZStart = new System.Windows.Controls.TextBox
            {
                Text = zStart.ToString("F3", System.Globalization.CultureInfo.InvariantCulture),
                Width = 90,
                Margin = new Thickness(0, 0, 12, 0),
                Padding = new Thickness(4, 3, 4, 3),
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 41, 59)),
                Foreground = System.Windows.Media.Brushes.White
            };
            zPanel.Children.Add(txtZStart);
            zPanel.Children.Add(new System.Windows.Controls.TextBlock { Text = "Z кон (м): ", VerticalAlignment = VerticalAlignment.Center });
            var txtZEnd = new System.Windows.Controls.TextBox
            {
                Text = zEnd.ToString("F3", System.Globalization.CultureInfo.InvariantCulture),
                Width = 90,
                Padding = new Thickness(4, 3, 4, 3),
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 41, 59)),
                Foreground = System.Windows.Media.Brushes.White
            };
            zPanel.Children.Add(txtZEnd);
            form.Children.Add(zPanel);

            System.Windows.Controls.DockPanel.SetDock(form, System.Windows.Controls.Dock.Top);
            root.Children.Add(form);

            // Таблица вершин (№ | E | N | Z)
            var lstVerts = new System.Windows.Controls.ListBox
            {
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 41, 59)),
                Foreground = System.Windows.Media.Brushes.LightCyan
            };
            for (int i = 0; i < target.Points.Count; i++)
            {
                double vz = i < target.PointZ.Count ? target.PointZ[i] : 0.0;
                lstVerts.Items.Add($"Узел {i + 1}: E={target.Points[i].X:F2}; N={target.Points[i].Y:F2} | Z={vz:F3} м");
            }

            var btnApply = new System.Windows.Controls.Button
            {
                Content = "💾 Сохранить семантику и высоты Z",
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(0, 10, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                Background = System.Windows.Media.Brushes.SeaGreen,
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.Bold
            };
            btnApply.Click += (_, _) =>
            {
                PushCameralUndoState("Правка семантики и высот объекта (F5)");
                target.LayerName = txtLayer.Text.Trim();
                target.Material = txtCode.Text.Trim();
                target.FieldSemantics = txtSem.Text.Trim();
                target.IsUserEdited = true;

                if (double.TryParse(txtZStart.Text.Replace(',', '.'), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double zs) &&
                    double.TryParse(txtZEnd.Text.Replace(',', '.'), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double ze) &&
                    target.Points.Count >= 2)
                {
                    while (target.PointZ.Count < target.Points.Count) target.PointZ.Add(0.0);

                    for (int i = 0; i < target.Points.Count; i++)
                    {
                        double t = (double)i / (target.Points.Count - 1);
                        target.PointZ[i] = Math.Round(zs + (ze - zs) * t, 3);
                    }
                }

                _sceneCacheDirty = true;
                CameralCanvas.InvalidateVisual();
                _onProjectUpdated?.Invoke();
                dlg.Close();
            };

            System.Windows.Controls.DockPanel.SetDock(btnApply, System.Windows.Controls.Dock.Bottom);
            root.Children.Add(btnApply);
            root.Children.Add(lstVerts);
            dlg.Content = root;
            dlg.ShowDialog();
        }

        public enum CameralPickMode
        {
            EdgeOnly = 0,
            InsidePolygonOnly = 1,
            CombinedEdgeAndInterior = 2
        }

        private System.Windows.Media.Color _selectionHaloColor = System.Windows.Media.Color.FromRgb(250, 204, 21); // Золотой
        private float _selectionHaloWidth = 5.0f;
        private CameralPickMode _cameralPickMode = CameralPickMode.CombinedEdgeAndInterior;

        /// <summary>F8 — Окно настроек «Опции»: цвет/толщина ореола выделения и режим захвата объектов.</summary>
        public void OpenCameralOptionsDialogF8()
        {
            var dlg = new Window
            {
                Title = "⚙ Опции редактора цифровой карты (F8)",
                Width = 480,
                Height = 360,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(15, 23, 42)),
                Foreground = System.Windows.Media.Brushes.White
            };

            var root = new System.Windows.Controls.DockPanel { Margin = new Thickness(16) };
            var stack = new System.Windows.Controls.StackPanel();

            // 1. Цвет ореола подсветки
            stack.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = "Цвет ореола подсветки выделенных объектов:",
                Foreground = System.Windows.Media.Brushes.LightSkyBlue,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4)
            });

            var cmbColor = new System.Windows.Controls.ComboBox
            {
                Margin = new Thickness(0, 0, 0, 12),
                Padding = new Thickness(6, 4, 6, 4),
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 41, 59)),
                Foreground = System.Windows.Media.Brushes.White
            };
            cmbColor.Items.Add(new System.Windows.Controls.ComboBoxItem { Content = "🟡 Золотой (по умолчанию)", Tag = System.Windows.Media.Color.FromRgb(250, 204, 21) });
            cmbColor.Items.Add(new System.Windows.Controls.ComboBoxItem { Content = "🔵 Бирюзовый (Cyan)", Tag = System.Windows.Media.Color.FromRgb(56, 189, 248) });
            cmbColor.Items.Add(new System.Windows.Controls.ComboBoxItem { Content = "🟢 Ярко-зелёный (Lime)", Tag = System.Windows.Media.Color.FromRgb(74, 222, 128) });
            cmbColor.Items.Add(new System.Windows.Controls.ComboBoxItem { Content = "🟣 Малиновый (Magenta)", Tag = System.Windows.Media.Color.FromRgb(244, 114, 182) });
            cmbColor.Items.Add(new System.Windows.Controls.ComboBoxItem { Content = "🟠 Оранжевый (Amber)", Tag = System.Windows.Media.Color.FromRgb(251, 146, 60) });
            cmbColor.SelectedIndex = 0;

            for (int i = 0; i < cmbColor.Items.Count; i++)
            {
                if (cmbColor.Items[i] is System.Windows.Controls.ComboBoxItem ci &&
                    ci.Tag is System.Windows.Media.Color col && col == _selectionHaloColor)
                {
                    cmbColor.SelectedIndex = i;
                    break;
                }
            }
            stack.Children.Add(cmbColor);

            // 2. Толщина ореола подсветки
            stack.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = "Толщина ореола подсветки (пиксели):",
                Foreground = System.Windows.Media.Brushes.LightSkyBlue,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4)
            });

            var sliderWidth = new System.Windows.Controls.Slider
            {
                Minimum = 2.0,
                Maximum = 12.0,
                Value = _selectionHaloWidth,
                TickFrequency = 1.0,
                IsSnapToTickEnabled = true,
                Margin = new Thickness(0, 0, 0, 12)
            };
            stack.Children.Add(sliderWidth);

            // 3. Способ захвата / активации объектов кликом мыши
            stack.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = "Способ активации / захвата объекта на карте:",
                Foreground = System.Windows.Media.Brushes.LightSkyBlue,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4)
            });

            var cmbPick = new System.Windows.Controls.ComboBox
            {
                Margin = new Thickness(0, 0, 0, 12),
                Padding = new Thickness(6, 4, 6, 4),
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(30, 41, 59)),
                Foreground = System.Windows.Media.Brushes.White
            };
            cmbPick.Items.Add(new System.Windows.Controls.ComboBoxItem { Content = "🎯 Комбинированный (по краю линии + внутри площади)", Tag = CameralPickMode.CombinedEdgeAndInterior });
            cmbPick.Items.Add(new System.Windows.Controls.ComboBoxItem { Content = "📏 Только по краю / контуру линии", Tag = CameralPickMode.EdgeOnly });
            cmbPick.Items.Add(new System.Windows.Controls.ComboBoxItem { Content = "⬛ Только внутри площади полигона", Tag = CameralPickMode.InsidePolygonOnly });
            cmbPick.SelectedIndex = _cameralPickMode switch
            {
                CameralPickMode.EdgeOnly => 1,
                CameralPickMode.InsidePolygonOnly => 2,
                _ => 0
            };
            stack.Children.Add(cmbPick);

            System.Windows.Controls.DockPanel.SetDock(stack, System.Windows.Controls.Dock.Top);
            root.Children.Add(stack);

            var btnSave = new System.Windows.Controls.Button
            {
                Content = "✔ Применить настройки (F8)",
                Padding = new Thickness(14, 6, 14, 6),
                HorizontalAlignment = HorizontalAlignment.Right,
                Background = System.Windows.Media.Brushes.SeaGreen,
                Foreground = System.Windows.Media.Brushes.White,
                FontWeight = FontWeights.Bold
            };
            btnSave.Click += (_, _) =>
            {
                if (cmbColor.SelectedItem is System.Windows.Controls.ComboBoxItem ci && ci.Tag is System.Windows.Media.Color c)
                    _selectionHaloColor = c;

                _selectionHaloWidth = (float)sliderWidth.Value;

                if (cmbPick.SelectedItem is System.Windows.Controls.ComboBoxItem pi && pi.Tag is CameralPickMode pm)
                    _cameralPickMode = pm;

                CameralCanvas?.InvalidateVisual();
                TxtCameralStatus.Text = $"Опции F8 применены: ореол {_selectionHaloWidth:F0} px, режим захвата: {_cameralPickMode}.";
                dlg.Close();
            };

            System.Windows.Controls.DockPanel.SetDock(btnSave, System.Windows.Controls.Dock.Bottom);
            root.Children.Add(btnSave);
            dlg.Content = root;
            dlg.ShowDialog();
        }

}
}
