using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;
using Microsoft.Win32;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ExpertNormCAD
{
    public partial class CameralProcessingWindow
    {
        private CameralMapScale _currentScale = CameralMapScale.Scale500;
        private CameralObjItem _activeObjItem = CameralClassifierEngine.AllItems[0];
        private readonly List<TopologyIssueItem> _topologyIssues = new();
        private readonly List<(double X, double Y)> _commonNodesOverlay = new();
        private bool _isRadiusDeleteMode;
        private bool _isRadiusDotMode;
        private bool _isPointSignMode;
        private bool _isPolygonMode;

        private void BtnNewCameralMap_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Window
            {
                Title = "🆕 Создание новой карты (МСК-25 / МСК Владивосток)",
                Width = 540,
                Height = 480,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new SolidColorBrush(Color.FromRgb(22, 26, 34)),
                Foreground = Brushes.White
            };

            var sp = new StackPanel { Margin = new Thickness(16) };

            sp.Children.Add(new TextBlock { Text = "1. Файл и папка сохранения новой карты:", Foreground = Brushes.LightSkyBlue, FontWeight = FontWeights.Bold });

            var pathRow = new DockPanel { Margin = new Thickness(0, 4, 0, 10) };
            var tbPath = new TextBox
            {
                Text = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "Новая_карта_МСК25.dxf"),
                Background = new SolidColorBrush(Color.FromRgb(30, 36, 48)),
                Foreground = Brushes.White,
                Padding = new Thickness(6, 4, 6, 4)
            };

            var btnBrowse = new Button { Content = "Обзор...", Width = 85, Margin = new Thickness(6, 0, 0, 0), Background = Brushes.DimGray, Foreground = Brushes.White };
            btnBrowse.Click += (_, _) =>
            {
                var sfd = new SaveFileDialog
                {
                    Filter = "Чертёж DXF (*.dxf)|*.dxf|MapInfo MIF (*.mif)|*.mif",
                    FileName = System.IO.Path.GetFileName(tbPath.Text)
                };
                if (sfd.ShowDialog() == true) tbPath.Text = sfd.FileName;
            };

            DockPanel.SetDock(btnBrowse, Dock.Right);
            pathRow.Children.Add(btnBrowse);
            pathRow.Children.Add(tbPath);
            sp.Children.Add(pathRow);

            sp.Children.Add(new TextBlock { Text = "2. Система координат и масштаб разграфки:", Foreground = Brushes.LightSkyBlue, FontWeight = FontWeights.Bold });

            var cmbCrs = new ComboBox { Margin = new Thickness(0, 4, 0, 8) };
            cmbCrs.Items.Add(new ComboBoxItem { Content = "МСК-25 (1 зона, Приморский край — PRIN-VLVS)", Tag = "MSK25_1", IsSelected = true });
            cmbCrs.Items.Add(new ComboBoxItem { Content = "МСК Владивосток (местная система города)", Tag = "MSK_VLAD" });
            sp.Children.Add(cmbCrs);

            var gridParams = new Grid { Margin = new Thickness(0, 2, 0, 10) };
            gridParams.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            gridParams.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            gridParams.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            gridParams.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            gridParams.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var tbNomen = new TextBox { Text = "K-52-036-Б-г-4", Background = new SolidColorBrush(Color.FromRgb(30, 36, 48)), Foreground = Brushes.White, Padding = new Thickness(4), Margin = new Thickness(0, 2, 8, 6) };

            var cmbScale = new ComboBox { Margin = new Thickness(0, 2, 0, 6) };
            cmbScale.Items.Add(new ComboBoxItem { Content = "1:500 (лист 250×250 м, сетка 50 м)", Tag = "500", IsSelected = true });
            cmbScale.Items.Add(new ComboBoxItem { Content = "1:1000 (лист 500×500 м, сетка 100 м)", Tag = "1000" });
            cmbScale.Items.Add(new ComboBoxItem { Content = "1:2000 (лист 1000×1000 м, сетка 200 м)", Tag = "2000" });
            cmbScale.Items.Add(new ComboBoxItem { Content = "1:50000 (лист 10×10 км, сетка 1000 м)", Tag = "50000" });

            var startWgs = GeoAndRasterEngine.Wgs84ToMsk25(43.1155, 131.8855);
            double defE = Math.Abs(_cursorWorld.X) > 1000 ? _cursorWorld.X : startWgs.CadX;
            double defN = Math.Abs(_cursorWorld.Y) > 1000 ? _cursorWorld.Y : startWgs.CadY;

            var tbEast = new TextBox { Text = defE.ToString("F2", System.Globalization.CultureInfo.InvariantCulture), Background = new SolidColorBrush(Color.FromRgb(30, 36, 48)), Foreground = Brushes.White, Padding = new Thickness(4), Margin = new Thickness(0, 2, 8, 6) };
            var tbNorth = new TextBox { Text = defN.ToString("F2", System.Globalization.CultureInfo.InvariantCulture), Background = new SolidColorBrush(Color.FromRgb(30, 36, 48)), Foreground = Brushes.White, Padding = new Thickness(4), Margin = new Thickness(0, 2, 0, 6) };

            AddGridField(gridParams, 0, 0, "Номенклатура листа:", tbNomen);
            AddGridField(gridParams, 0, 1, "Масштаб планшета:", cmbScale);
            AddGridField(gridParams, 1, 0, "ЮЗ угол / центр E (м):", tbEast);
            AddGridField(gridParams, 1, 1, "ЮЗ угол / центр N (м):", tbNorth);
            sp.Children.Add(gridParams);

            var chkSat = new CheckBox { Content = "Включить спутниковую подложку для обводки", IsChecked = true, Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 6) };
            var chkGrid = new CheckBox { Content = "Построить номенклатурную рамку и сетку крестов", IsChecked = true, Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 12) };
            sp.Children.Add(chkSat);
            sp.Children.Add(chkGrid);

            var btnCreate = new Button
            {
                Content = "▶ Создать чистую карту и перейти к листу",
                Background = Brushes.SeaGreen,
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold,
                Padding = new Thickness(12, 7, 12, 7)
            };
            btnCreate.Click += (_, _) => dlg.DialogResult = true;
            sp.Children.Add(btnCreate);
            dlg.Content = sp;

            if (dlg.ShowDialog() != true) return;

            double.TryParse(tbEast.Text.Replace(',', '.'), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double baseE);
            double.TryParse(tbNorth.Text.Replace(',', '.'), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double baseN);

            string scaleTag = (cmbScale.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "500";
            string crsTag = (cmbCrs.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "MSK25_1";

            if (crsTag == "MSK_VLAD")
            {
                baseE += 14.20;
                baseN -= 8.65;
            }

            (double sizeM, double stepM) = scaleTag switch
            {
                "1000" => (500.0, 100.0),
                "2000" => (1000.0, 200.0),
                "50000" => (10000.0, 1000.0),
                _ => (250.0, 50.0)
            };

            _project.CadEntities.Clear();
            _selectedEnt = null;

            if (chkGrid.IsChecked == true)
            {
                var innerFrame = new CadPolylineEntity
                {
                    LayerName = "Рамка_Номенклатурная",
                    Material = "98800010",
                    IsUserEdited = true
                };
                innerFrame.Points.Add((baseE, baseN));
                innerFrame.Points.Add((baseE + sizeM, baseN));
                innerFrame.Points.Add((baseE + sizeM, baseN + sizeM));
                innerFrame.Points.Add((baseE, baseN + sizeM));
                innerFrame.Points.Add((baseE, baseN));

                double pad = stepM * 0.12;
                var outerFrame = new CadPolylineEntity
                {
                    LayerName = "Рамка_Оформление",
                    Material = "98800011",
                    IsUserEdited = true
                };
                outerFrame.Points.Add((baseE - pad, baseN - pad));
                outerFrame.Points.Add((baseE + sizeM + pad, baseN - pad));
                outerFrame.Points.Add((baseE + sizeM + pad, baseN + sizeM + pad));
                outerFrame.Points.Add((baseE - pad, baseN + sizeM + pad));
                outerFrame.Points.Add((baseE - pad, baseN - pad));

                _project.CadEntities.Add(innerFrame);
                _project.CadEntities.Add(outerFrame);

                double arm = stepM * 0.04;
                for (double gx = baseE + stepM; gx < baseE + sizeM - 0.1; gx += stepM)
                {
                    for (double gy = baseN + stepM; gy < baseN + sizeM - 0.1; gy += stepM)
                    {
                        var crossH = new CadPolylineEntity { LayerName = "Сетка_Кресты", Material = "98800011", IsUserEdited = true };
                        crossH.Points.Add((gx - arm, gy));
                        crossH.Points.Add((gx + arm, gy));

                        var crossV = new CadPolylineEntity { LayerName = "Сетка_Кресты", Material = "98800011", IsUserEdited = true };
                        crossV.Points.Add((gx, gy - arm));
                        crossV.Points.Add((gx, gy + arm));

                        _project.CadEntities.Add(crossH);
                        _project.CadEntities.Add(crossV);
                    }
                }
            }

            if (chkSat.IsChecked == true)
                GeoAndRasterEngine.IsSatelliteEnabled = true;

            _project.RebuildLayerStatesFromEntities();
            FitToScreen();
            _onProjectUpdated?.Invoke();

            TxtCameralStatus.Text = $"Создана новая карта [{tbNomen.Text.Trim()}] ({crsTag}, М 1:{scaleTag}) → {tbPath.Text}";
        }

        private static void AddGridField(Grid grid, int row, int col, string label, UIElement input)
        {
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = label, Foreground = Brushes.Silver, FontSize = 11 });
            panel.Children.Add(input);

            Grid.SetRow(panel, row);
            Grid.SetColumn(panel, col);
            grid.Children.Add(panel);
        }

        private void InitClassifierAndTools()
        {
            RebuildObjTree();
            SelectObjItem(CameralClassifierEngine.ResolveByCode("61220000", CameralMapScale.Scale500));

            if (TxtCursorRadius != null)
                TxtCursorRadius.Text = CameralClassifierEngine.Settings.CursorRadiusMeters.ToString("F1");
        }

        private void ScaleTab_Changed(object sender, RoutedEventArgs e)
        {
            if (sender is not RadioButton rb || rb.Tag is not string tag) return;

            _currentScale = Enum.TryParse<CameralMapScale>(tag, out var sc) ? sc : CameralMapScale.Common;
            RebuildObjTree();
        }

        private void TxtObjSearch_TextChanged(object sender, TextChangedEventArgs e) => RebuildObjTree();

        private void RebuildObjTree()
        {
            if (TreeObjClassifier == null) return;

            TreeObjClassifier.Items.Clear();
            var roots = CameralClassifierEngine.BuildTree(_currentScale, TxtObjSearch?.Text);

            foreach (var grp in roots)
            {
                var rootTv = new TreeViewItem
                {
                    Header = grp.Title,
                    IsExpanded = true,
                    Foreground = new SolidColorBrush(Color.FromRgb(147, 197, 253)),
                    FontWeight = FontWeights.SemiBold
                };

                foreach (var sub in grp.SubGroups)
                {
                    var subTv = new TreeViewItem
                    {
                        Header = sub.Title,
                        IsExpanded = true,
                        Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225))
                    };

                    foreach (var item in sub.Items)
                        subTv.Items.Add(CreateObjLeafNode(item));

                    rootTv.Items.Add(subTv);
                }

                foreach (var item in grp.Items)
                    rootTv.Items.Add(CreateObjLeafNode(item));

                TreeObjClassifier.Items.Add(rootTv);
            }
        }

        private static TreeViewItem CreateObjLeafNode(CameralObjItem item) => new()
        {
            Header = item.DisplayLabel,
            Tag = item,
            Foreground = new SolidColorBrush(Color.FromRgb(item.Color.Red, item.Color.Green, item.Color.Blue))
        };

        private void TreeObjClassifier_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
        {
            if (e.NewValue is TreeViewItem tvi && tvi.Tag is CameralObjItem item)
                SelectObjItem(item);
        }

        private void BtnHotObjItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is CameralObjItem item)
                SelectObjItem(item);
        }

        private void SelectObjItem(CameralObjItem item)
        {
            _activeObjItem = item;

            _activePreset = new CameralCodePreset
            {
                Code = item.Code,
                Title = item.Title,
                LayerName = item.LayerName,
                NetworkType = item.NetworkType,
                IsEngineeringNetwork = item.IsEngineeringNetwork,
                IsClosedPolygon = item.Localization == CameralLocalization.Polygon,
                PreviewColor = item.Color
            };

            CameralClassifierEngine.RegisterHotItem(item);
            RefreshHotPalette();

            if (TxtCameralStatus != null)
                TxtCameralStatus.Text = $"OBJ [{item.Code}] {item.Title} ({item.LocTag}) → слой «{item.LayerName}»";
        }

        private void RefreshHotPalette()
        {
            if (IcHotObjPalette == null) return;

            IcHotObjPalette.ItemsSource = null;
            IcHotObjPalette.ItemsSource = CameralClassifierEngine.HotPalette.ToList();
        }

        private void ClearAllModes()
        {
            // Синхронно сбрасываем оба поколения инструментов.
            // Иначе новый NewObj может остаться активным после переключения старой панели.
            ActivateTool("Select");
            _activeTool = CameralTool.None;
            _isRadiusDeleteMode = false;
            _isRadiusDotMode = false;
            _isPointSignMode = false;
            _isPolygonMode = false;
            _draftPts.Clear();
            UpdateLegacyToolButtonStates();
        }

        private void UpdateLegacyToolButtonStates()
        {
            var idle = new SolidColorBrush(Color.FromRgb(51, 65, 85));
            var active = new SolidColorBrush(Color.FromRgb(37, 99, 235));

            if (BtnToolSelect != null)
                BtnToolSelect.Background = _activeToolId == "Select" && _activeTool == CameralTool.None &&
                    !_isPointSignMode && !_isRadiusDotMode && !_isRadiusDeleteMode ? active : idle;
            if (BtnToolPolyline != null)
                BtnToolPolyline.Background = _activeTool == CameralTool.Polyline && !_isPolygonMode ? active : idle;
            if (BtnToolStraightLine != null)
                BtnToolStraightLine.Background = _activeTool == CameralTool.StraightLine ? active : idle;
            if (BtnToolPolygon != null)
                BtnToolPolygon.Background = _activeTool == CameralTool.Polyline && _isPolygonMode ? active : idle;
            if (BtnToolRect90 != null)
                BtnToolRect90.Background = _activeTool == CameralTool.Rect90 ? active : idle;
            if (BtnToolPoint != null)
                BtnToolPoint.Background = _isPointSignMode ? active : idle;
            if (BtnToolSnap != null)
                BtnToolSnap.Background = _activeTool == CameralTool.SnapGap ? active : idle;
            if (BtnPtsDelRadius != null)
                BtnPtsDelRadius.Background = _isRadiusDeleteMode ? active : idle;
            if (BtnPtsDotRadius != null)
                BtnPtsDotRadius.Background = _isRadiusDotMode ? active : idle;
        }

        private void BtnToolSelect_Click(object sender, RoutedEventArgs e)
        {
            ClearAllModes();
            ActivateTool("Select");
            UpdateLegacyToolButtonStates();
            TxtCameralStatus.Text = "Режим выбора: щелчок по объекту показывает его сведения; рисование выключено.";
            CameralCanvas.InvalidateVisual();
        }

        private void BtnToolPolygon_Click(object sender, RoutedEventArgs e)
        {
            ClearAllModes();
            ActivateTool("Select");
            _activeTool = CameralTool.Polyline;
            _isPolygonMode = true;
            UpdateLegacyToolButtonStates();
            TxtCameralStatus.Text = $"Полигон [{_activeObjItem.Code}]: кликайте вершины, ПКМ — замкнуть контур.";
        }

        private void BtnToolPoint_Click(object sender, RoutedEventArgs e)
        {
            ClearAllModes();
            _isPointSignMode = true;
            UpdateLegacyToolButtonStates();
            TxtCameralStatus.Text = $"Точечный знак [{_activeObjItem.Code}]: кликните место установки на плане.";
        }

        private void BtnToolReverse_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedEnt == null)
            {
                TxtCameralStatus.Text = "Сначала выберите линию на холсте.";
                return;
            }

            CameralTopologyEngine.ReverseDirection(_selectedEnt);
            CameralCanvas.InvalidateVisual();
            TxtCameralStatus.Text = "Направление бровки / горизонтали развёрнуто.";
        }

        private void BtnToolRecode_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedEnt == null)
            {
                TxtCameralStatus.Text = "Сначала выберите объект для перекодировки.";
                return;
            }

            _selectedEnt.Material = _activeObjItem.Code;
            _selectedEnt.LayerName = _activeObjItem.LayerName;
            _selectedEnt.NetworkType = _activeObjItem.NetworkType;
            _selectedEnt.IsEngineeringNetwork = _activeObjItem.IsEngineeringNetwork;
            _selectedEnt.IsUserEdited = true;

            CameralCanvas.InvalidateVisual();
            TxtCameralStatus.Text = $"Объект перекодирован в [{_activeObjItem.Code}] «{_activeObjItem.LayerName}».";
        }

        private void BtnPtsDelRadius_Click(object sender, RoutedEventArgs e)
        {
            ClearAllModes();
            _isRadiusDeleteMode = true;
            UpdateLegacyToolButtonStates();
            TxtCameralStatus.Text = "Режим .del: кликните по участку, чтобы удалить вершины внутри круга курсора.";
            CameralCanvas.InvalidateVisual();
        }

        private void BtnPtsDotRadius_Click(object sender, RoutedEventArgs e)
        {
            ClearAllModes();
            _isRadiusDotMode = true;
            UpdateLegacyToolButtonStates();
            TxtCameralStatus.Text = "Режим .dot: кликните по узлу, чтобы стянуть близкие вершины в радиусе.";
            CameralCanvas.InvalidateVisual();
        }

        private void BtnPtsCommonJoin_Click(object sender, RoutedEventArgs e)
        {
            int count = CameralTopologyEngine.InsertCommonNodesAtIntersections(
                _project, CameralClassifierEngine.Settings.TopologyToleranceMeters);

            CameralCanvas.InvalidateVisual();
            TxtCameralStatus.Text = $"Общая точка (+join): создано {count} узлов на пересечениях.";
        }

        private void BtnPtsDeformSegment_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedEnt == null || _selectedEnt.Points.Count < 4)
            {
                TxtCameralStatus.Text = "Выберите линию (минимум 4 вершины) для деформации среднего участка.";
                return;
            }

            int mid = _selectedEnt.Points.Count / 2;
            CameralTopologyEngine.DeformSegmentBetweenAnchors(
                _selectedEnt, 0, _selectedEnt.Points.Count - 1, mid, _cursorWorld);

            CameralCanvas.InvalidateVisual();
            TxtCameralStatus.Text = "Участок метрики перестроен между граничными узлами (-mov).";
        }

        private void BtnPtsCleanLoops_Click(object sender, RoutedEventArgs e)
        {
            int n = CameralTopologyEngine.CleanDuplicateVerticesAndLoops(_project);
            CameralCanvas.InvalidateVisual();
            TxtCameralStatus.Text = $"Очистка геометрии: удалено {n} дублей и петель.";
        }

        private void BtnRadiusDown_Click(object sender, RoutedEventArgs e)
        {
            CameralClassifierEngine.Settings.CursorRadiusMeters =
                Math.Max(0.5, CameralClassifierEngine.Settings.CursorRadiusMeters - 0.5);

            if (TxtCursorRadius != null)
                TxtCursorRadius.Text = CameralClassifierEngine.Settings.CursorRadiusMeters.ToString("F1");

            CameralCanvas.InvalidateVisual();
        }

        private void BtnRadiusUp_Click(object sender, RoutedEventArgs e)
        {
            CameralClassifierEngine.Settings.CursorRadiusMeters =
                Math.Min(50.0, CameralClassifierEngine.Settings.CursorRadiusMeters + 0.5);

            if (TxtCursorRadius != null)
                TxtCursorRadius.Text = CameralClassifierEngine.Settings.CursorRadiusMeters.ToString("F1");

            CameralCanvas.InvalidateVisual();
        }

        private void BtnCreatePoles_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedEnt == null)
            {
                TxtCameralStatus.Text = "Выберите ось ЛЭП/связи для расстановки опор.";
                return;
            }

            int poles = CameralTopologyEngine.GeneratePolesAlongLine(_project, _selectedEnt);
            CameralCanvas.InvalidateVisual();
            TxtCameralStatus.Text = $"Создано опор ЛЭП по углам и шагу: {poles} шт.";
        }

        private void BtnCreateCulverts_Click(object sender, RoutedEventArgs e)
        {
            int cnt = CameralTopologyEngine.CreateCulvertsAtRoadWaterIntersections(_project);
            CameralCanvas.InvalidateVisual();
            TxtCameralStatus.Text = $"На пересечениях дорог и водотоков создано труб/мостов: {cnt} шт.";
        }

        private void BtnRunPairAudit_Click(object sender, RoutedEventArgs e)
        {
            var (issues, common) = CameralTopologyEngine.RunPairTopologyAudit(
                _project, CameralClassifierEngine.Settings.TopologyToleranceMeters);

            _topologyIssues.Clear();
            _topologyIssues.AddRange(issues);

            _commonNodesOverlay.Clear();
            _commonNodesOverlay.AddRange(common);

            if (LstTopologyIssues != null)
            {
                LstTopologyIssues.ItemsSource = null;
                LstTopologyIssues.ItemsSource = _topologyIssues
                    .Select(i => $"{i.Category}: {i.Description}")
                    .ToList();
            }

            CameralCanvas.InvalidateVisual();
            TxtCameralStatus.Text = $"Парный контроль: общих узлов {common.Count}, замечаний {issues.Count}.";
        }

        private void BtnClearAuditMarkers_Click(object sender, RoutedEventArgs e)
        {
            _topologyIssues.Clear();
            _commonNodesOverlay.Clear();

            if (LstTopologyIssues != null) LstTopologyIssues.ItemsSource = null;

            CameralCanvas.InvalidateVisual();
        }

        private void LstTopologyIssues_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            int idx = LstTopologyIssues.SelectedIndex;
            if (idx < 0 || idx >= _topologyIssues.Count) return;

            var it = _topologyIssues[idx];
            _panX = (float)(CameralCanvas.ActualWidth * 0.5 - it.X * _zoom);
            _panY = (float)(CameralCanvas.ActualHeight * 0.5 + it.Y * _zoom);

            CameralCanvas.InvalidateVisual();
        }

        private void BtnApplyAttribute_Click(object sender, RoutedEventArgs e)
        {
            if (_selectedEnt == null) return;

            string val = TxtEntityAttribute?.Text?.Trim() ?? string.Empty;
            CameralClassifierEngine.Settings.LastAttributeText = val;

            _selectedEnt.Material = string.IsNullOrEmpty(val) ? _activeObjItem.Code : $"{_activeObjItem.Code}|{val}";
            _selectedEnt.IsUserEdited = true;

            TxtCameralStatus.Text = $"Семантика сохранена: {_selectedEnt.Material}";
        }

        private void BtnExportMifMid_Click(object sender, RoutedEventArgs e)
        {
            var sfd = new SaveFileDialog { Filter = "MapInfo MIF/MID (*.mif)|*.mif", FileName = "Export_MSK25_GOST.mif" };
            if (sfd.ShowDialog() != true) return;

            CameralTopologyEngine.ExportToMapInfoMifMid(_project, sfd.FileName);
            TxtCameralStatus.Text = $"Экспорт в MapInfo выполнен: {sfd.FileName}";
        }

        private void BtnEditorSettingsF8_Click(object sender, RoutedEventArgs e)
        {
            var s = CameralClassifierEngine.Settings;

            var dlg = new Window
            {
                Title = "Настройки редактора (F8)",
                Width = 440,
                Height = 380,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new SolidColorBrush(Color.FromRgb(22, 26, 34)),
                Foreground = Brushes.White
            };

            var sp = new StackPanel { Margin = new Thickness(16) };

            CheckBox Chk(string text, bool val)
            {
                var cb = new CheckBox { Content = text, IsChecked = val, Foreground = Brushes.White, Margin = new Thickness(0, 4, 0, 4) };
                sp.Children.Add(cb);
                return cb;
            }

            var chkSnap = Chk("Общая точка (автоснэппинг при рисовании)", s.AutoSnapCommonPoint);
            var chkClipObj = Chk("Обрезать другими объектами", s.ClipByOtherObjects);
            var chkClipFrame = Chk("Клипировать по рамке листа", s.ClipBySheetFrame);
            var chkPrompt = Chk("Предлагать атрибуты после создания", s.PromptAttributesOnCreate);
            var chkRepeat = Chk("Повторять последние атрибуты", s.RepeatLastAttributes);
            var chkCombo = Chk("Автораскрытие комбинаций кодов", s.AutoExpandCombinations);

            var btnOk = new Button
            {
                Content = "Сохранить настройки",
                Background = Brushes.SeaGreen,
                Foreground = Brushes.White,
                Padding = new Thickness(12, 6, 12, 6),
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 10, 0, 0)
            };

            btnOk.Click += (_, _) =>
            {
                s.AutoSnapCommonPoint = chkSnap.IsChecked == true;
                s.ClipByOtherObjects = chkClipObj.IsChecked == true;
                s.ClipBySheetFrame = chkClipFrame.IsChecked == true;
                s.PromptAttributesOnCreate = chkPrompt.IsChecked == true;
                s.RepeatLastAttributes = chkRepeat.IsChecked == true;
                s.AutoExpandCombinations = chkCombo.IsChecked == true;
                dlg.DialogResult = true;
            };

            sp.Children.Add(btnOk);
            dlg.Content = sp;

            if (dlg.ShowDialog() == true)
                TxtCameralStatus.Text = "Настройки редактора (F8) обновлены.";
        }

        private void DrawCameralToolsOverlay(SKCanvas canvas)
        {
            if (_isRadiusDeleteMode || _isRadiusDotMode)
            {
                var c = WorldToScreen(_cursorWorld.X, _cursorWorld.Y);
                float rPx = (float)(CameralClassifierEngine.Settings.CursorRadiusMeters * _zoom);

                using var p = new SKPaint
                {
                    Color = _isRadiusDeleteMode ? new SKColor(239, 68, 68, 210) : new SKColor(56, 189, 248, 210),
                    StrokeWidth = 1.8f,
                    Style = SKPaintStyle.Stroke
                };

                canvas.DrawCircle(c.SX, c.SY, Math.Max(6f, rPx), p);
            }

            if (_commonNodesOverlay.Count > 0)
            {
                using var okPaint = new SKPaint { Color = new SKColor(34, 197, 94, 230), Style = SKPaintStyle.Fill };

                foreach (var n in _commonNodesOverlay)
                {
                    var s = WorldToScreen(n.X, n.Y);
                    canvas.DrawCircle(s.SX, s.SY, 4.5f, okPaint);
                }
            }

            if (_topologyIssues.Count > 0)
            {
                using var errPaint = new SKPaint { Color = new SKColor(239, 68, 68, 240), StrokeWidth = 2.2f, Style = SKPaintStyle.Stroke };

                foreach (var iss in _topologyIssues)
                {
                    var s = WorldToScreen(iss.X, iss.Y);
                    canvas.DrawCircle(s.SX, s.SY, 7.5f, errPaint);
                }
            }
        }
    }
}
