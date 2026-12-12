using ExpertNormCAD.Core;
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
        private bool _isQuickEditMode;
        private CadPolylineEntity? _quickEditEntity;
        private int _draggingVertexIndex = -1;

        private void InitQuickGeometryEditTool()
        {
            if (TopToolsPanel is Panel topPanel &&
                !topPanel.Children.OfType<Button>().Any(b => b.Name == "BtnCamQuickEdit"))
            {
                var btnEdit = new Button
                {
                    Name = "BtnCamQuickEdit",
                    Content = "🛠 Правка узлов / Разрыв",
                    Background = new SolidColorBrush(Color.FromRgb(217, 119, 6)),
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.Bold,
                    Padding = new Thickness(6, 2, 6, 2),
                    FontSize = 11,
                    Margin = new Thickness(0, 0, 4, 0),
                    ToolTip = "Быстрая доводка построенных линий: тянуть узлы (ЛКМ), добавить узел на грани, разорвать ошибочный перескок (Shift+ЛКМ), замкнуть контур (ПКМ)"
                };
                btnEdit.Click += BtnCamQuickEdit_Click;

                int idx = topPanel.Children.IndexOf(BtnNewCameralMap);
                topPanel.Children.Insert(Math.Max(0, idx), btnEdit);
            }
        }

        private void BtnCamQuickEdit_Click(object sender, RoutedEventArgs e)
        {
            _isQuickEditMode = !_isQuickEditMode;
            _draggingVertexIndex = -1;
            _quickEditEntity = _cameralSelectedEntity ?? _selectedEnt;

            if (_isQuickEditMode)
            {
                SetProminentTrackHint(
                    "РЕЖИМ ПРАВКИ УЗЛОВ: [ЛКМ по узлу] — перетянуть (с привязкой к пикетам) | [ЛКМ по середине ребра] — добавить угол | [Shift+ЛКМ по ребру] — РАЗОРВАТЬ линию | [ПКМ] — меню (Замкнуть / Удалить узел / Развернуть откос)",
                    true);
            }
            else
            {
                SetProminentTrackHint("Режим правки узлов выключен.", false);
            }

            CameralCanvas?.InvalidateVisual();
        }

        private bool HandleQuickEditMouseDown(double wx, double wy, MouseButton button)
        {
            if (!_isQuickEditMode) return false;

            double tol = 10.0 / Math.Max(0.15, _zoom);

            // Если объект ещё не выбран — выбираем по клику
            if (_quickEditEntity == null || !_project.CadEntities.Contains(_quickEditEntity))
            {
                _quickEditEntity = FindEntityNearWorld(wx, wy, tol, out _, out _);
                _cameralSelectedEntity = _quickEditEntity;
                CameralCanvas.InvalidateVisual();
                if (_quickEditEntity == null) return true;
            }

            // 1. Shift + ЛКМ -> разорвать линию (удалить ошибочный сегмент)
            if (button == MouseButton.Left && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
            {
                int segIdx = FindNearestSegmentIndex(_quickEditEntity, wx, wy, tol);
                if (segIdx >= 0)
                {
                    PushCameralUndoState("Разрыв линии в указанном сегменте");
                    BreakEntityAtSegment(_quickEditEntity, segIdx);
                    _sceneCacheDirty = true;
                    CameralCanvas.InvalidateVisual();
                    _onProjectUpdated?.Invoke();
                    SetProminentTrackHint("✂ Линия разорвана в указанном месте (откат: Ctrl+Z).", false);
                    return true;
                }
            }

            // 2. ЛКМ -> захват узла или вставка нового узла на ребре
            if (button == MouseButton.Left)
            {
                int vIdx = FindNearestVertexIndex(_quickEditEntity, wx, wy, tol);
                if (vIdx >= 0)
                {
                    PushCameralUndoState("Перемещение узла объекта");
                    _draggingVertexIndex = vIdx;
                    CameralCanvas.CaptureMouse();
                    return true;
                }

                int segIdx = FindNearestSegmentIndex(_quickEditEntity, wx, wy, tol);
                if (segIdx >= 0)
                {
                    PushCameralUndoState("Добавление и смещение нового угла");
                    double zInterp = (segIdx < _quickEditEntity.PointZ.Count && segIdx + 1 < _quickEditEntity.PointZ.Count)
                        ? (_quickEditEntity.PointZ[segIdx] + _quickEditEntity.PointZ[segIdx + 1]) * 0.5
                        : 0.0;

                    _quickEditEntity.Points.Insert(segIdx + 1, (wx, wy));
                    if (_quickEditEntity.PointZ.Count >= segIdx + 1)
                        _quickEditEntity.PointZ.Insert(segIdx + 1, zInterp);

                    _draggingVertexIndex = segIdx + 1;
                    _quickEditEntity.IsUserEdited = true;
                    CameralCanvas.CaptureMouse();
                    CameralCanvas.InvalidateVisual();
                    return true;
                }

                var other = FindEntityNearWorld(wx, wy, tol, out _, out _);
                if (other != null)
                {
                    _quickEditEntity = other;
                    _cameralSelectedEntity = other;
                    CameralCanvas.InvalidateVisual();
                    return true;
                }
            }

            // 3. ПКМ -> контекстное меню быстрых действий
            if (button == MouseButton.Right && _quickEditEntity != null)
            {
                int vIdx = FindNearestVertexIndex(_quickEditEntity, wx, wy, tol * 1.3);
                int segIdx = FindNearestSegmentIndex(_quickEditEntity, wx, wy, tol * 1.3);

                var menu = new ContextMenu();

                var miClose = new MenuItem { Header = "🔄 Замкнуть контур (соединить конец с началом)" };
                miClose.Click += (_, _) =>
                {
                    if (_quickEditEntity.Points.Count >= 3)
                    {
                        PushCameralUndoState("Замыкание контура");
                        _quickEditEntity.Points.Add(_quickEditEntity.Points[0]);
                        if (_quickEditEntity.PointZ.Count > 0) _quickEditEntity.PointZ.Add(_quickEditEntity.PointZ[0]);
                        _quickEditEntity.IsUserEdited = true;
                        _sceneCacheDirty = true;
                        CameralCanvas.InvalidateVisual();
                        _onProjectUpdated?.Invoke();
                    }
                };
                menu.Items.Add(miClose);

                if (segIdx >= 0)
                {
                    var miBreak = new MenuItem { Header = "✂ Разорвать линию здесь (удалить этот отрезок)" };
                    miBreak.Click += (_, _) =>
                    {
                        PushCameralUndoState("Разрыв линии");
                        BreakEntityAtSegment(_quickEditEntity, segIdx);
                        _sceneCacheDirty = true;
                        CameralCanvas.InvalidateVisual();
                        _onProjectUpdated?.Invoke();
                    };
                    menu.Items.Add(miBreak);
                }

                if (vIdx >= 0 && _quickEditEntity.Points.Count > 2)
                {
                    var miDelV = new MenuItem { Header = $"🗑 Удалить этот узел (№{vIdx + 1})" };
                    miDelV.Click += (_, _) =>
                    {
                        PushCameralUndoState("Удаление узла");
                        _draggingVertexIndex = -1;
                        CameralCanvas.ReleaseMouseCapture();
                        _quickEditEntity.Points.RemoveAt(vIdx);
                        if (vIdx < _quickEditEntity.PointZ.Count) _quickEditEntity.PointZ.RemoveAt(vIdx);
                        _quickEditEntity.IsUserEdited = true;
                        _sceneCacheDirty = true;
                        CameralCanvas.InvalidateVisual();
                        _onProjectUpdated?.Invoke();
                    };
                    menu.Items.Add(miDelV);
                }

                var miRev = new MenuItem { Header = "⇄ Развернуть направление (штрихи откоса в другую сторону)" };
                miRev.Click += (_, _) =>
                {
                    PushCameralUndoState("Разворот направления линии");
                    _quickEditEntity.Points.Reverse();
                    if (_quickEditEntity.PointZ.Count == _quickEditEntity.Points.Count)
                        _quickEditEntity.PointZ.Reverse();
                    _quickEditEntity.IsUserEdited = true;
                    _sceneCacheDirty = true;
                    CameralCanvas.InvalidateVisual();
                    _onProjectUpdated?.Invoke();
                };
                menu.Items.Add(miRev);

                menu.IsOpen = true;
                return true;
            }

            return false;
        }

        private bool HandleQuickEditMouseMove(double wx, double wy)
        {
            if (!_isQuickEditMode || _draggingVertexIndex < 0 || _quickEditEntity == null) return false;

            if (!_project.CadEntities.Contains(_quickEditEntity) ||
                _draggingVertexIndex >= _quickEditEntity.Points.Count)
            {
                _draggingVertexIndex = -1;
                CameralCanvas.ReleaseMouseCapture();
                return false;
            }

            // Магнитная привязка к ближайшему полевому пикету в радиусе 8 пикселей
            double snapTol = 8.0 / Math.Max(0.15, _zoom);
            double targetX = wx, targetY = wy;
            double? snapZ = null;

            foreach (var pt in Engines.CameralVisionEngine.SurveyPoints)
            {
                double d = Math.Sqrt((pt.X - wx) * (pt.X - wx) + (pt.Y - wy) * (pt.Y - wy));
                if (d < snapTol)
                {
                    snapTol = d;
                    targetX = pt.X;
                    targetY = pt.Y;
                    snapZ = pt.Z;
                }
            }

            // Если полигон замкнут и двигаем первый/последний узел — двигаем оба синхронно
            bool wasClosed = _quickEditEntity.Points.Count >= 4 &&
                Math.Abs(_quickEditEntity.Points[0].X - _quickEditEntity.Points[^1].X) < 1e-4 &&
                Math.Abs(_quickEditEntity.Points[0].Y - _quickEditEntity.Points[^1].Y) < 1e-4;

            _quickEditEntity.Points[_draggingVertexIndex] = (targetX, targetY);
            if (snapZ.HasValue && _draggingVertexIndex < _quickEditEntity.PointZ.Count && Math.Abs(snapZ.Value) > 0.05)
                _quickEditEntity.PointZ[_draggingVertexIndex] = snapZ.Value;

            if (wasClosed && (_draggingVertexIndex == 0 || _draggingVertexIndex == _quickEditEntity.Points.Count - 1))
            {
                int mirrorIdx = _draggingVertexIndex == 0 ? _quickEditEntity.Points.Count - 1 : 0;
                _quickEditEntity.Points[mirrorIdx] = (targetX, targetY);
                if (snapZ.HasValue && mirrorIdx < _quickEditEntity.PointZ.Count && Math.Abs(snapZ.Value) > 0.05)
                    _quickEditEntity.PointZ[mirrorIdx] = snapZ.Value;
            }

            _quickEditEntity.IsUserEdited = true;
            _sceneCacheDirty = true;
            CameralCanvas.InvalidateVisual();
            return true;
        }

        private bool HandleQuickEditMouseUp(MouseButton button)
        {
            if (!_isQuickEditMode || _draggingVertexIndex < 0 || button != MouseButton.Left) return false;

            _draggingVertexIndex = -1;
            CameralCanvas.ReleaseMouseCapture();
            _onProjectUpdated?.Invoke();
            return true;
        }

        private void BreakEntityAtSegment(CadPolylineEntity ent, int segIdx)
        {
            // Удаляем отрезок [segIdx -> segIdx+1]:
            // крайний — укорачиваем линию; в середине — делим на два независимых объекта
            if (segIdx == 0)
            {
                ent.Points.RemoveAt(0);
                if (ent.PointZ.Count > 0) ent.PointZ.RemoveAt(0);
            }
            else if (segIdx == ent.Points.Count - 2)
            {
                ent.Points.RemoveAt(ent.Points.Count - 1);
                if (ent.PointZ.Count > 0) ent.PointZ.RemoveAt(ent.PointZ.Count - 1);
            }
            else
            {
                var rightPts = ent.Points.Skip(segIdx + 1).ToList();
                var rightZ = ent.PointZ.Count > segIdx + 1 ? ent.PointZ.Skip(segIdx + 1).ToList() : new List<double>();

                ent.Points.RemoveRange(segIdx + 1, ent.Points.Count - (segIdx + 1));
                if (ent.PointZ.Count > segIdx + 1)
                    ent.PointZ.RemoveRange(segIdx + 1, ent.PointZ.Count - (segIdx + 1));

                if (rightPts.Count >= 2)
                {
                    var secondPart = new CadPolylineEntity
                    {
                        LayerName = ent.LayerName,
                        NetworkType = ent.NetworkType,
                        Material = ent.Material,
                        BlockName = ent.BlockName,
                        FieldSemantics = ent.FieldSemantics,
                        WorkStatus = ent.WorkStatus,
                        IsEngineeringNetwork = ent.IsEngineeringNetwork,
                        IsUserEdited = true
                    };
                    secondPart.Points.AddRange(rightPts);
                    secondPart.PointZ.AddRange(rightZ);
                    _project.CadEntities.Add(secondPart);
                }
            }

            ent.IsUserEdited = true;
        }

        private int FindNearestVertexIndex(CadPolylineEntity ent, double wx, double wy, double tol)
        {
            int best = -1;
            double bestD = tol;

            for (int i = 0; i < ent.Points.Count; i++)
            {
                double d = Math.Sqrt(Math.Pow(ent.Points[i].X - wx, 2) + Math.Pow(ent.Points[i].Y - wy, 2));
                if (d < bestD) { bestD = d; best = i; }
            }

            return best;
        }

        private int FindNearestSegmentIndex(CadPolylineEntity ent, double wx, double wy, double tol)
        {
            int best = -1;
            double bestD = tol;

            for (int i = 0; i + 1 < ent.Points.Count; i++)
            {
                var a = ent.Points[i];
                var b = ent.Points[i + 1];
                double dx = b.X - a.X, dy = b.Y - a.Y;
                double l2 = dx * dx + dy * dy;
                if (l2 < 1e-6) continue;

                double t = Math.Clamp(((wx - a.X) * dx + (wy - a.Y) * dy) / l2, 0.0, 1.0);
                double d = Math.Sqrt(Math.Pow(wx - (a.X + t * dx), 2) + Math.Pow(wy - (a.Y + t * dy), 2));
                if (d < bestD) { bestD = d; best = i; }
            }

            return best;
        }

        /// <summary>Отрисовка «ручек» узлов (синие квадраты) и середин граней (зелёные круги) в режиме правки.</summary>
        private void DrawQuickEditGripsOverlay(SKCanvas canvas)
        {
            if (!_isQuickEditMode || _quickEditEntity == null) return;

            using var vFill = new SKPaint { Color = new SKColor(56, 189, 248, 240), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var vStroke = new SKPaint { Color = SKColors.White, StrokeWidth = 1.5f, Style = SKPaintStyle.Stroke, IsAntialias = true };
            using var midFill = new SKPaint { Color = new SKColor(52, 211, 153, 220), Style = SKPaintStyle.Fill, IsAntialias = true };

            for (int i = 0; i + 1 < _quickEditEntity.Points.Count; i++)
            {
                double mx = (_quickEditEntity.Points[i].X + _quickEditEntity.Points[i + 1].X) * 0.5;
                double my = (_quickEditEntity.Points[i].Y + _quickEditEntity.Points[i + 1].Y) * 0.5;
                var sm = WorldToScreen(mx, my);
                canvas.DrawCircle(sm.SX, sm.SY, 4.0f, midFill);
            }

            foreach (var pt in _quickEditEntity.Points)
            {
                var s = WorldToScreen(pt.X, pt.Y);
                var rect = new SKRect(s.SX - 5, s.SY - 5, s.SX + 5, s.SY + 5);
                canvas.DrawRect(rect, vFill);
                canvas.DrawRect(rect, vStroke);
            }
        }
    }
}
