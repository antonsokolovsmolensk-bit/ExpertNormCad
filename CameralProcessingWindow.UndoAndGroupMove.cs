using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ExpertNormCAD
{
    public partial class CameralProcessingWindow
    {
        private sealed class CameralActionSnapshot
        {
            public string Description = string.Empty;
            public List<CadPolylineEntity> Entities = new();
            public List<(string FilePath, double MskX, double MskY, double HeadingDeg)> MediaCoords = new();
            public (double ShiftE, double ShiftN) GpsOffset;
        }

        private readonly Stack<CameralActionSnapshot> _cameralUndoStack = new();
        private readonly Stack<CameralActionSnapshot> _cameralRedoStack = new();

        private enum GroupSnapStage { Off, PickAnchorPhoto, PickTargetMapPoint }
        private GroupSnapStage _groupSnapStage = GroupSnapStage.Off;
        private List<FieldMediaItem> _groupMoveItems = new();
        private (double X, double Y) _groupSnapAnchorWorld;

        private void InitCameralUndoAndGroupMoveTools()
        {
            InjectVisibleUndoRedoButtonsOnTopBar();

            if (BtnCamClearTracks?.Parent is Panel panel &&
                !panel.Children.OfType<Button>().Any(b => b.Name == "BtnCamGroupMove2Pts"))
            {
                var btnGroup2Pts = new Button
                {
                    Name = "BtnCamGroupMove2Pts",
                    Content = "🧲 Перенос группы (2 точки)",
                    Background = new SolidColorBrush(Color.FromRgb(124, 58, 237)),
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.SemiBold,
                    Padding = new Thickness(8, 4, 8, 4),
                    Margin = new Thickness(0, 0, 4, 0),
                    ToolTip = "Посадка группы снимков по 2 точкам (как привязка спутника): 1-й клик — опорный снимок, 2-й клик — место на чертеже"
                };
                btnGroup2Pts.Click += BtnCamGroupMoveToPoint_Click;

                int idx = panel.Children.IndexOf(BtnCamClearTracks);
                panel.Children.Insert(Math.Max(0, idx), btnGroup2Pts);
            }
        }

        private void BtnMediaMoveDropdown_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.ContextMenu != null)
            {
                btn.ContextMenu.PlacementTarget = btn;
                btn.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
                btn.ContextMenu.IsOpen = true;
            }
        }

        private void InjectVisibleUndoRedoButtonsOnTopBar()
        {
            if (TopToolsPanel is Panel topPanel &&
                !topPanel.Children.OfType<Button>().Any(b => b.Name == "BtnCamTopUndo"))
            {
                var btnUndo = new Button
                {
                    Name = "BtnCamTopUndo",
                    Content = "↶ Отменить",
                    Background = new SolidColorBrush(Color.FromRgb(51, 65, 85)),
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.SemiBold,
                    Padding = new Thickness(8, 4, 8, 4),
                    Margin = new Thickness(0, 0, 4, 0),
                    ToolTip = "Отменить последнее действие: рисование, удаление или перенос группы снимков (Ctrl+Z)"
                };
                btnUndo.Click += (_, _) => PerformCameralUndo();

                var btnRedo = new Button
                {
                    Name = "BtnCamTopRedo",
                    Content = "↷ Вернуть",
                    Background = new SolidColorBrush(Color.FromRgb(51, 65, 85)),
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.SemiBold,
                    Padding = new Thickness(8, 4, 8, 4),
                    Margin = new Thickness(0, 0, 8, 0),
                    ToolTip = "Повторить отменённое действие (Ctrl+Y)"
                };
                btnRedo.Click += (_, _) => PerformCameralRedo();

                int insertIdx = topPanel.Children.IndexOf(BtnNewCameralMap);
                topPanel.Children.Insert(Math.Max(0, insertIdx), btnRedo);
                topPanel.Children.Insert(Math.Max(0, insertIdx), btnUndo);
            }
        }

        public void PushCameralUndoState(string description)
        {
            var snap = CaptureCurrentCameralSnapshot(description);
            _cameralUndoStack.Push(snap);
            if (_cameralUndoStack.Count > 45)
            {
                var trimmed = _cameralUndoStack.Take(40).Reverse().ToList();
                _cameralUndoStack.Clear();
                foreach (var item in trimmed) _cameralUndoStack.Push(item);
            }
            _cameralRedoStack.Clear();
        }

        private CameralActionSnapshot CaptureCurrentCameralSnapshot(string description)
        {
            var snap = new CameralActionSnapshot
            {
                Description = description,
                GpsOffset = FieldMediaEngine.GpsOffsetMsk25
            };

            foreach (var ent in _project.CadEntities)
            {
                var copy = new CadPolylineEntity
                {
                    LayerName = ent.LayerName,
                    Material = ent.Material,
                    NetworkType = ent.NetworkType,
                    BlockName = ent.BlockName,
                    FieldSemantics = ent.FieldSemantics,
                    SourceFileName = ent.SourceFileName,
                    WorkStatus = ent.WorkStatus,
                    IsEngineeringNetwork = ent.IsEngineeringNetwork,
                    IsUserEdited = ent.IsUserEdited,
                    IsVisible = ent.IsVisible
                };
                copy.Points.AddRange(ent.Points);
                copy.PointZ.AddRange(ent.PointZ);
                snap.Entities.Add(copy);
            }

            foreach (var m in FieldMediaEngine.LoadedMedia)
                snap.MediaCoords.Add((m.FilePath, m.MskX, m.MskY, m.HeadingDeg));

            return snap;
        }

        private void RestoreCameralSnapshot(CameralActionSnapshot snap)
        {
            _project.CadEntities.Clear();
            foreach (var ent in snap.Entities)
            {
                var copy = new CadPolylineEntity
                {
                    LayerName = ent.LayerName,
                    Material = ent.Material,
                    NetworkType = ent.NetworkType,
                    BlockName = ent.BlockName,
                    FieldSemantics = ent.FieldSemantics,
                    SourceFileName = ent.SourceFileName,
                    WorkStatus = ent.WorkStatus,
                    IsEngineeringNetwork = ent.IsEngineeringNetwork,
                    IsUserEdited = ent.IsUserEdited,
                    IsVisible = ent.IsVisible
                };
                copy.Points.AddRange(ent.Points);
                copy.PointZ.AddRange(ent.PointZ);
                _project.CadEntities.Add(copy);
            }

            FieldMediaEngine.GpsOffsetMsk25 = snap.GpsOffset;
            var (se, sn) = snap.GpsOffset;
            var coordMap = snap.MediaCoords
                .GroupBy(x => x.FilePath, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            foreach (var m in FieldMediaEngine.LoadedMedia)
            {
                if (coordMap.TryGetValue(m.FilePath, out var saved))
                {
                    m.MskX = saved.MskX;
                    m.MskY = saved.MskY;
                    m.HeadingDeg = saved.HeadingDeg;
                }
            }

            // Возвращаем координаты и на диск: EXIF в .jpg + кэш track_snapped_coords.json
            var restored = FieldMediaEngine.LoadedMedia.Where(m => coordMap.ContainsKey(m.FilePath)).ToList();
            if (restored.Count > 0)
                _ = System.Threading.Tasks.Task.Run(() => SaveBatchCoordinatesToDisk(restored));

            foreach (var p in GroundMediaEngine.Panoramas)
            {
                if (coordMap.TryGetValue(p.FilePath, out var saved))
                {
                    p.MskE = saved.MskX + se;
                    p.MskN = saved.MskY + sn;
                    p.PoseHeadingDeg = saved.HeadingDeg;
                }
            }

            SetSelectionBatch(Array.Empty<CadPolylineEntity>(), false);
            _project.RebuildLayerStatesFromEntities();

            _selectedEnt = null;
            _cameralSelectedEntity = null;
            _sceneCacheImage?.Dispose();
            _sceneCacheImage = null;
            _sceneCacheDirty = true;
            CameralCanvas?.InvalidateVisual();
            _onProjectUpdated?.Invoke();
        }

        public void PerformCameralUndo()
        {
            if (_cameralUndoStack.Count == 0)
            {
                SetProminentTrackHint("Нет действий для отмены (Ctrl+Z).", false);
                return;
            }

            var prev = _cameralUndoStack.Pop();
            _cameralRedoStack.Push(CaptureCurrentCameralSnapshot(prev.Description));
            RestoreCameralSnapshot(prev);
            SyncCamSatelliteStageVisibilityControls();
            SetProminentTrackHint($"↶ Отменено: {prev.Description} (в истории осталось: {_cameralUndoStack.Count})", false);
        }

        public void PerformCameralRedo()
        {
            if (_cameralRedoStack.Count == 0)
            {
                SetProminentTrackHint("Нет действий для повтора (Ctrl+Y).", false);
                return;
            }

            var next = _cameralRedoStack.Pop();
            _cameralUndoStack.Push(CaptureCurrentCameralSnapshot(next.Description));
            RestoreCameralSnapshot(next);
            SyncCamSatelliteStageVisibilityControls();
            SetProminentTrackHint($"↷ Возвращено: {next.Description}", false);
        }

        private bool HandleSmartEscapeInCameral()
        {
            bool hadGroupMove = _groupSnapStage != GroupSnapStage.Off;
            bool hadDraft = _draftPts.Count > 0 || _draftPoints.Count > 0;
            bool hadActiveTool = _activeTool != CameralTool.None ||
                                 (_activeToolId != "Select" && !string.IsNullOrEmpty(_activeToolId)) ||
                                 _isPointSignMode || _isRadiusDotMode || _isRadiusDeleteMode;

            if (hadGroupMove || hadDraft || hadActiveTool)
            {
                // One Escape cancels the whole unfinished operation, not just its last vertex.
                _groupSnapStage = GroupSnapStage.Off;
                _groupMoveItems.Clear();
                _draftPts.Clear();
                _draftPoints.Clear();
                _activeTopologyIssues.Clear();

                // Reset both legacy and V2 tool state and synchronize the visible buttons.
                ClearAllModes();
                _activeTool = CameralTool.None;
                _activeToolId = "Select";
                UpdateLegacyToolButtonStates();

                SetProminentTrackHint(
                    hadGroupMove ? "Перенос группы отменён. Возвращён курсор выбора." :
                    hadDraft ? "Черновик отменён целиком. Возвращён курсор выбора." :
                    "Инструмент выключен. Возвращён курсор выбора.", false);
                _sceneCacheDirty = true;
                CameralCanvas.InvalidateVisual();
                return true;
            }

            if (_cameralSelectedEntity != null || _selectedEnt != null)
            {
                _cameralSelectedEntity = null;
                _selectedEnt = null;
                CameralCanvas.InvalidateVisual();
                return true;
            }

            return false;
        }

        private void BtnCamGroupMoveToPoint_Click(object sender, RoutedEventArgs e)
        {
            if (_groupSnapStage != GroupSnapStage.Off)
            {
                _groupSnapStage = GroupSnapStage.Off;
                _groupMoveItems.Clear();
                SetProminentTrackHint("Перенос группы снимков отменён.", false);
                CameralCanvas.InvalidateVisual();
                return;
            }

            var groups = FieldMediaEngine.LoadedMedia
                .Where(m => File.Exists(m.FilePath))
                .GroupBy(m => Path.GetDirectoryName(m.FilePath) ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .Select(g => new
                {
                    Folder = g.Key,
                    Title = Path.GetFileName(g.Key),
                    Items = g.OrderBy(x => x.CapturedAt).ToList()
                })
                .OrderByDescending(x => x.Items.Count)
                .ToList();

            if (groups.Count == 0)
            {
                MessageBox.Show("Нет загруженных снимков для переноса.", "Перенос группы (2 точки)");
                return;
            }

            var dlg = new Window
            {
                Title = "🧲 Перенос группы снимков по 2 точкам (как привязка спутника)",
                Width = 600,
                Height = 360,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new SolidColorBrush(Color.FromRgb(22, 26, 34)),
                Foreground = Brushes.White
            };

            var root = new DockPanel { Margin = new Thickness(14) };

            var desc = new TextBlock
            {
                Text = "Пошаговая посадка группы снимков (как привязка спутника):\n" +
                       "• Выберите ниже нужную группу (папку) снимков или панорам 360°.\n" +
                       "• Шаг 1 на карте: кликните ЛКМ по опорному снимку/маркеру группы (откуда берём).\n" +
                       "• Шаг 2 на карте: кликните ЛКМ в нужное место на чертеже (куда сажаем).\n" +
                       "Вся группа сдвинется точно на этот вектор, сохранив взаимное расположение (откат: «↶ Отменить» / Ctrl+Z).",
                Foreground = Brushes.LightCyan,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8)
            };
            DockPanel.SetDock(desc, Dock.Top);
            root.Children.Add(desc);

            var list = new ListBox
            {
                Background = new SolidColorBrush(Color.FromRgb(30, 36, 48)),
                Foreground = Brushes.White
            };
            foreach (var g in groups)
                list.Items.Add(new ListBoxItem { Content = $"📁 {g.Title} ({g.Items.Count} кадров) — {g.Folder}", Tag = g.Items });
            list.SelectedIndex = 0;

            var btnStart = new Button
            {
                Content = "1) Указать опорный снимок на карте →",
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(0, 8, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                Background = Brushes.SeaGreen,
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold
            };
            btnStart.Click += (_, _) =>
            {
                if (list.SelectedItem is ListBoxItem li && li.Tag is List<FieldMediaItem> items)
                {
                    _groupMoveItems = items;
                    dlg.DialogResult = true;
                }
            };
            DockPanel.SetDock(btnStart, Dock.Bottom);
            root.Children.Add(btnStart);
            root.Children.Add(list);
            dlg.Content = root;

            if (dlg.ShowDialog() != true || _groupMoveItems.Count == 0) return;

            _groupSnapStage = GroupSnapStage.PickAnchorPhoto;
            SetProminentTrackHint(
                $"ШАГ 1 из 2 ({_groupMoveItems.Count} снимков): кликните ЛКМ по опорному маркеру снимка/панорамы на карте (откуда берём) | [Esc] — отмена",
                true);
            CameralCanvas.InvalidateVisual();
        }

        private bool HandleGroupMoveToPointClick(double wx, double wy, MouseButton button)
        {
            if (_groupSnapStage == GroupSnapStage.Off || button != MouseButton.Left) return false;

            var (se, sn) = FieldMediaEngine.GpsOffsetMsk25;

            if (_groupSnapStage == GroupSnapStage.PickAnchorPhoto)
            {
                // Ближайший маркер из выбранной группы в радиусе 25 пикселей (иначе берём точку клика)
                FieldMediaItem? nearest = null;
                double bestDist = 25.0 / Math.Max(0.15, _zoom);
                foreach (var item in _groupMoveItems)
                {
                    double adx = (item.MskX + se) - wx, ady = (item.MskY + sn) - wy;
                    double d = Math.Sqrt(adx * adx + ady * ady);
                    if (d < bestDist) { bestDist = d; nearest = item; }
                }

                _groupSnapAnchorWorld = nearest != null
                    ? (nearest.MskX + se, nearest.MskY + sn)
                    : (wx, wy);

                _groupSnapStage = GroupSnapStage.PickTargetMapPoint;
                SetProminentTrackHint(
                    $"ШАГ 2 из 2: опорный снимок зафиксирован (E={_groupSnapAnchorWorld.X:F1}; N={_groupSnapAnchorWorld.Y:F1}). Теперь кликните ЛКМ на чертеже, куда его посадить | [Esc] — отмена",
                    true);
                CameralCanvas.InvalidateVisual();
                return true;
            }

            if (_groupSnapStage == GroupSnapStage.PickTargetMapPoint)
            {
                double dx = wx - _groupSnapAnchorWorld.X;
                double dy = wy - _groupSnapAnchorWorld.Y;

                PushCameralUndoState($"Перенос группы ({_groupMoveItems.Count} снимков) на ΔE={dx:F1} м, ΔN={dy:F1} м");

                foreach (var item in _groupMoveItems)
                {
                    item.MskX += dx;
                    item.MskY += dy;

                    var pano = GroundMediaEngine.Panoramas.FirstOrDefault(p =>
                        string.Equals(p.FilePath, item.FilePath, StringComparison.OrdinalIgnoreCase));
                    if (pano != null) { pano.MskE += dx; pano.MskN += dy; }
                }

                int moved = _groupMoveItems.Count;

                var batchToSave = _groupMoveItems.ToList();
                _ = System.Threading.Tasks.Task.Run(() => SaveBatchCoordinatesToDisk(batchToSave));

                _groupSnapStage = GroupSnapStage.Off;
                _groupMoveItems.Clear();

                _sceneCacheDirty = true;
                CameralCanvas.InvalidateVisual();
                _onProjectUpdated?.Invoke();
                SetProminentTrackHint(
                    $"Готово! Группа из {moved} снимков посажена на место (сдвиг ΔE={dx:F2} м, ΔN={dy:F2} м). Ошиблись? Нажмите «↶ Отменить» (Ctrl+Z).",
                    false);
                return true;
            }

            return false;
        }

        /// <summary>Визуальная линия и якорь переноса группы по 2 точкам. Вызовите в конце CameralCanvas_PaintSurface.</summary>
        private void DrawGroupMove2PtsOverlay(SKCanvas canvas)
        {
            if (_groupSnapStage != GroupSnapStage.PickTargetMapPoint) return;

            var s1 = WorldToScreen(_groupSnapAnchorWorld.X, _groupSnapAnchorWorld.Y);
            var s2 = WorldToScreen(_cursorWorld.X, _cursorWorld.Y);

            using var linePaint = new SKPaint
            {
                Color = SKColors.DeepSkyBlue,
                StrokeWidth = 2.4f,
                Style = SKPaintStyle.Stroke,
                IsAntialias = true,
                PathEffect = SKPathEffect.CreateDash(new[] { 8f, 4f }, 0f)
            };
            using var anchorPaint = new SKPaint { Color = SKColors.Gold, Style = SKPaintStyle.Fill, IsAntialias = true };

            canvas.DrawLine(s1.SX, s1.SY, s2.SX, s2.SY, linePaint);
            canvas.DrawCircle(s1.SX, s1.SY, 7f, anchorPaint);
            canvas.DrawCircle(s2.SX, s2.SY, 6f, linePaint);
        }
    }
}
