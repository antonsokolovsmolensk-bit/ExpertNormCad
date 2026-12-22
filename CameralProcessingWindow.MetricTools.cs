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
        private string _geomInputShape = "ClickPoints"; // ClickPoints / Freehand / RectBox / CircleRad
        private bool _isFreehandDrawing;
        private CadPolylineEntity? _firstPickedEntity;
        private (double X, double Y)? _firstPickedPoint;
        private int _pickedVertexIndex = -1;

        public void SetGeometryInputShape(string shapeMode)
        {
            _geomInputShape = shapeMode;
            _draftPts.Clear();
            _isFreehandDrawing = false;
            if (_activeToolId == "Select")
                ActivateTool("NewObj");

            string shapeName = shapeMode switch
            {
                "Freehand" => "Карандаш (зажмите ЛКМ и ведите кривую)",
                "RectBox" => "Прямоугольник (1-й клик угол → 2-й клик противоположный угол)",
                "CircleRad" => "Окружность (1-й клик центр → 2-й клик радиус)",
                _ => "По точкам / методом тыка (ЛКМ вершины → ПКМ завершить)"
            };
            TxtCameralStatus.Text = $"Режим рисования [{_selectedObjItem.Code} · {_selectedObjItem.Name}]: {shapeName}";
            _floatingPalette?.HighlightInputShape(shapeMode);
            CameralCanvas?.InvalidateVisual();
        }

        private CadPolylineEntity? FindEntityNearWorld(double wx, double wy, double maxDistMeters, out int nearestVertexIdx, out (double X, double Y) nearestPt)
        {
            nearestVertexIdx = -1;
            nearestPt = (wx, wy);
            double bestDist = maxDistMeters;
            CadPolylineEntity? bestEnt = null;

            foreach (var en in _project.CadEntities)
            {
                if (!en.IsVisible || en.Points.Count == 0) continue;
                bool isAdminTablet = en.LayerName.StartsWith("[Планшет_Адм]", StringComparison.OrdinalIgnoreCase);

                // Координаты планшетов хранятся в исходной МСК Владивостока,
                // тогда как курсор и viewport камералки работают в МСК-25.
                // Hit-test обязан использовать ту же экранную систему, что и рендер.
                var p0 = en.Points[0];
                var displayP0 = GetDisplayCoordinates(en.LayerName, p0.X, p0.Y);
                if (en.Points.Count <= 4 &&
                    (Math.Abs(displayP0.X - wx) > 250 || Math.Abs(displayP0.Y - wy) > 250))
                    continue;

                for (int i = 0; i < en.Points.Count; i++)
                {
                    var raw = en.Points[i];
                    var display = GetDisplayCoordinates(en.LayerName, raw.X, raw.Y);
                    double dv = Math.Sqrt(Math.Pow(display.X - wx, 2) + Math.Pow(display.Y - wy, 2));
                    if (dv <= bestDist)
                    {
                        bestDist = dv;
                        bestEnt = en;
                        nearestVertexIdx = i;
                        // Out-позиция остаётся в исходных координатах, чтобы существующие
                        // инструменты редактирования не записывали МСК-25 поверх исходной МСК.
                        nearestPt = raw;
                    }

                    if (i + 1 < en.Points.Count)
                    {
                        var nextRaw = en.Points[i + 1];
                        var nextDisplay = GetDisplayCoordinates(en.LayerName, nextRaw.X, nextRaw.Y);
                        var pr = CameralTopologyEngineV2.ProjectPointOnSegment(
                            new Point(wx, wy),
                            new Point(display.X, display.Y),
                            new Point(nextDisplay.X, nextDisplay.Y));
                        double de = Math.Sqrt(Math.Pow(pr.X - wx, 2) + Math.Pow(pr.Y - wy, 2));
                        if (de < bestDist)
                        {
                            bestDist = de;
                            bestEnt = en;
                            nearestVertexIdx = -1;
                            double dx = nextDisplay.X - display.X;
                            double dy = nextDisplay.Y - display.Y;
                            double denom = dx * dx + dy * dy;
                            double t = denom > 1e-12
                                ? Math.Clamp(((pr.X - display.X) * dx + (pr.Y - display.Y) * dy) / denom, 0.0, 1.0)
                                : 0.0;
                            nearestPt = (
                                raw.X + (nextRaw.X - raw.X) * t,
                                raw.Y + (nextRaw.Y - raw.Y) * t);
                        }
                    }
                }
            }

            if (bestEnt == null && CameralClassifierEngineV2.Settings.ObjectPickMode != 0)
            {
                foreach (var en in _project.CadEntities)
                {
                    if (!en.IsVisible || en.Points.Count < 3) continue;
                    var obj = CameralClassifierEngineV2.FindByCode(en.Material);
                    bool isArea = (en.Points[0] == en.Points[^1]) ||
                                  obj?.GeomKind == ObjGeometryKind.Polygon ||
                                  obj?.GeomKind == ObjGeometryKind.Rect90;
                    if (!isArea) continue;

                    var polygon = en.Points
                        .Select(p => GetDisplayCoordinates(en.LayerName, p.X, p.Y))
                        .ToList();
                    if (IsPointInPolygon((wx, wy), polygon))
                        return en;
                }
            }

            return bestEnt;
        }

        private bool HandleMetricToolMouseDown(double wx, double wy, MouseButton button)
        {
            if (button == MouseButton.Left && _activeToolId == "NewObj" && _geomInputShape == "Freehand")
            {
                _draftPts.Clear();
                _draftPts.Add((wx, wy));
                _isFreehandDrawing = true;
                CameralCanvas.CaptureMouse();
                return true;
            }
            return false;
        }

        private bool HandleMetricToolMouseMove(double wx, double wy)
        {
            if (_isFreehandDrawing && _activeToolId == "NewObj" && _geomInputShape == "Freehand")
            {
                if (_draftPts.Count == 0 || Math.Sqrt(Math.Pow(_draftPts[^1].X - wx, 2) + Math.Pow(_draftPts[^1].Y - wy, 2)) >= 0.35 / Math.Max(0.2, _zoom))
                {
                    _draftPts.Add((wx, wy));
                    CameralCanvas.InvalidateVisual();
                }
                return true;
            }
            return false;
        }

        private bool HandleMetricToolMouseUp(double wx, double wy, MouseButton button)
        {
            // Завершение рисования карандашом при отпускании ЛКМ
            if (_isFreehandDrawing && button == MouseButton.Left)
            {
                _isFreehandDrawing = false;
                CameralCanvas.ReleaseMouseCapture();
                if (_draftPts.Count >= 2)
                    CommitObjItemEntity(_draftPts.ToList());
                _draftPts.Clear();
                CameralCanvas.InvalidateVisual();
                return true;
            }

            // Построение прямоугольника или окружности в режиме NewObj
            if (button == MouseButton.Left && _activeToolId == "NewObj")
            {
                if (_geomInputShape == "RectBox")
                {
                    _draftPts.Add((wx, wy));
                    if (_draftPts.Count == 2)
                    {
                        var p1 = _draftPts[0];
                        var p2 = _draftPts[1];
                        var box = new List<(double X, double Y)> { p1, (p2.X, p1.Y), p2, (p1.X, p2.Y), p1 };
                        CommitObjItemEntity(box);
                        _draftPts.Clear();
                    }
                    CameralCanvas.InvalidateVisual();
                    return true;
                }
                if (_geomInputShape == "CircleRad")
                {
                    _draftPts.Add((wx, wy));
                    if (_draftPts.Count == 2)
                    {
                        var c = _draftPts[0];
                        double r = Math.Max(0.1, Math.Sqrt(Math.Pow(wx - c.X, 2) + Math.Pow(wy - c.Y, 2)));
                        var circle = new List<(double X, double Y)>();
                        for (int i = 0; i <= 36; i++)
                        {
                            double a = i * 2.0 * Math.PI / 36.0;
                            circle.Add((c.X + r * Math.Cos(a), c.Y + r * Math.Sin(a)));
                        }
                        CommitObjItemEntity(circle);
                        _draftPts.Clear();
                    }
                    CameralCanvas.InvalidateVisual();
                    return true;
                }
            }
            return false;
        }

        private readonly HashSet<CadPolylineEntity> _selectedEntitiesSet = new();
        private bool _isHandPanMode;

        public IReadOnlyCollection<CadPolylineEntity> SelectedEntities => _selectedEntitiesSet;

        public void SetHandPanMode(bool enabled)
        {
            _isHandPanMode = enabled;
            TxtCameralStatus.Text = enabled
                ? "Режим «Лапка» (перетаскивание карты ЛКМ). Нажмите ↖ Выбор или Esc для возврата к выделению."
                : "Режим «Выбор»: клик ЛКМ выделяет и подсвечивает объект (колёсико мыши — сдвиг карты).";
        }

        public void SetSelectionBatch(IEnumerable<CadPolylineEntity> items, bool append = false)
        {
            _isSatelliteNoisePreviewSelection = false;
            if (!append) _selectedEntitiesSet.Clear();

            foreach (var it in items)
            {
                _selectedEntitiesSet.Add(it);
                _selectedEnt = it;
            }

            TxtCameralStatus.Text = $"В выборке объектов: {_selectedEntitiesSet.Count}";

            if (_selectedEnt != null && !string.IsNullOrWhiteSpace(_selectedEnt.Material))
                _floatingLegend?.SelectAndHighlightCode(_selectedEnt.Material);

            _floatingInspector?.InspectEntity(_selectedEnt);

            CameralCanvas?.InvalidateVisual();
        }

        public void ClearSelectionBatch()
        {
            _selectedEntitiesSet.Clear();
            _selectedEnt = null;
            _isSatelliteNoisePreviewSelection = false;
            TxtCameralStatus.Text = "Выборка очищена.";
            CameralCanvas?.InvalidateVisual();
        }

        public void ApplyBatchSemanticToSelection(string semCode, string semValue)
        {
            if (_selectedEntitiesSet.Count == 0)
            {
                TxtCameralStatus.Text = "Сначала выделите объекты на карте или через Фильтр ОТК.";
                return;
            }

            foreach (var ent in _selectedEntitiesSet)
            {
                var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                if (!string.IsNullOrWhiteSpace(ent.BlockName))
                {
                    foreach (var part in ent.BlockName.Split(';', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var kv = part.Split('=', 2);
                        if (kv.Length == 2) dict[kv[0].Trim()] = kv[1].Trim();
                    }
                }

                dict[semCode] = semValue;
                ent.BlockName = string.Join(";", dict.Select(kv => $"{kv.Key}={kv.Value}"));
                ent.IsUserEdited = true;
            }

            _floatingInspector?.InspectEntity(_selectedEnt);

            TxtCameralStatus.Text = $"Характеристика [{semCode} = {semValue}] присвоена объектам: {_selectedEntitiesSet.Count} шт.";
            CameralCanvas?.InvalidateVisual();
        }

        private void DrawSelectionHighlightSkia(SkiaSharp.SKCanvas canvas)
        {
            if (_selectedEntitiesSet.Count == 0 && _selectedEnt == null) return;

            var s = CameralClassifierEngineV2.Settings;
            var batchCol = SkiaSharp.SKColor.Parse(s.SelectionHighlightHex);
            var curCol = SkiaSharp.SKColor.Parse(s.CurrentItemHighlightHex);

            using var haloPaint = new SkiaSharp.SKPaint
            {
                Style = SkiaSharp.SKPaintStyle.Stroke,
                StrokeWidth = (float)s.SelectionHaloWidth,
                IsAntialias = true
            };
            using var vtxFill = new SkiaSharp.SKPaint { Style = SkiaSharp.SKPaintStyle.Fill, Color = curCol, IsAntialias = true };
            using var vtxStroke = new SkiaSharp.SKPaint { Style = SkiaSharp.SKPaintStyle.Stroke, Color = SkiaSharp.SKColors.Black, StrokeWidth = 1.2f };
            using var path = new SkiaSharp.SKPath();

            var toDraw = _selectedEntitiesSet.Count > 0
                ? _selectedEntitiesSet
                : new HashSet<CadPolylineEntity> { _selectedEnt! };

            foreach (var ent in toDraw)
            {
                if (ent == null || ent.Points.Count == 0) continue;

                bool isCurrent = ent == _selectedEnt;
                haloPaint.Color = _isSatelliteNoisePreviewSelection
                    ? new SkiaSharp.SKColor(239, 68, 68, 255)
                    : (isCurrent ? curCol : batchCol);
                haloPaint.StrokeWidth = isCurrent ? (float)s.SelectionHaloWidth + 1.0f : (float)s.SelectionHaloWidth;
                vtxFill.Color = _isSatelliteNoisePreviewSelection
                    ? new SkiaSharp.SKColor(239, 68, 68, 255)
                    : curCol;

                path.Rewind();
                for (int i = 0; i < ent.Points.Count; i++)
                {
                    var sp = WorldToScreen(ent.Points[i].X, ent.Points[i].Y);
                    if (i == 0) path.MoveTo(sp.SX, sp.SY);
                    else path.LineTo(sp.SX, sp.SY);
                }
                canvas.DrawPath(path, haloPaint);

                if (s.HighlightVerticesOnSelect)
                {
                    foreach (var pt in ent.Points)
                    {
                        var sp = WorldToScreen(pt.X, pt.Y);
                        canvas.DrawRect(sp.SX - 3.5f, sp.SY - 3.5f, 7f, 7f, vtxFill);
                        canvas.DrawRect(sp.SX - 3.5f, sp.SY - 3.5f, 7f, 7f, vtxStroke);
                    }
                }
            }
        }

        private List<TopologyIssueMark> _activeTopologyIssues = new();
        private string? _hoverObjectTooltip;
        private Point _lastScreenCursor;

        private void UpdateRealtimeTopologyAndTooltip(Point screenPos, double wx, double wy)
        {
            _lastScreenCursor = screenPos;
            double threshDeg = CameralClassifierEngineV2.Settings.SharpTurnAngleDeg;

            if (_activeToolId == "NewObj" && _draftPts.Count >= 2)
            {
                var preview = new List<(double X, double Y)>(_draftPts) { (wx, wy) };
                bool closed = _selectedObjItem.GeomKind == ObjGeometryKind.Polygon || _selectedObjItem.GeomKind == ObjGeometryKind.Rect90;

                _activeTopologyIssues = CameralRealtimeTopologyGuard.InspectDraftAndEntity(preview, closed, threshDeg);
                _hoverObjectTooltip = _activeTopologyIssues.Count > 0
                    ? $"⚠ {_activeTopologyIssues[0].Message} | {_selectedObjItem.Code} · {_selectedObjItem.Name}"
                    : $"{_selectedObjItem.Code} · {_selectedObjItem.Name} (точек: {_draftPts.Count})";
                return;
            }

            if (_activeToolId == "Select" && !_isPanning)
            {
                var hit = FindEntityNearWorld(wx, wy, 8.0 / Math.Max(0.15, _zoom), out _, out _);
                if (hit != null)
                {
                    var obj = CameralClassifierEngineV2.FindByCode(hit.Material);
                    string title = obj != null ? $"{obj.Code} · {obj.Name}" : $"{hit.Material} · {hit.LayerName}";
                    string sem = string.IsNullOrWhiteSpace(hit.BlockName) ? "" : $" [{hit.BlockName}]";
                    _hoverObjectTooltip = $"{title}{sem}";
                }
                else _hoverObjectTooltip = null;
            }
            else _hoverObjectTooltip = null;
        }

        private void DrawInteractiveMovePreviewSkia(SkiaSharp.SKCanvas canvas)
        {
            // Живой предпросмотр переноса объекта (MoveObj) за курсором мыши
            if (_activeToolId == "MoveObj" && _firstPickedEntity != null && _firstPickedPoint.HasValue)
            {
                double dx = _cursorWorld.X - _firstPickedPoint.Value.X;
                double dy = _cursorWorld.Y - _firstPickedPoint.Value.Y;

                using var movePaint = new SkiaSharp.SKPaint
                {
                    Style = SkiaSharp.SKPaintStyle.Stroke,
                    Color = SkiaSharp.SKColors.Lime,
                    StrokeWidth = 2.2f,
                    IsAntialias = true,
                    PathEffect = SkiaSharp.SKPathEffect.CreateDash(new[] { 8f, 4f }, 0f)
                };

                using var path = new SkiaSharp.SKPath();
                for (int i = 0; i < _firstPickedEntity.Points.Count; i++)
                {
                    var sp = WorldToScreen(_firstPickedEntity.Points[i].X + dx, _firstPickedEntity.Points[i].Y + dy);
                    if (i == 0) path.MoveTo(sp.SX, sp.SY);
                    else path.LineTo(sp.SX, sp.SY);
                }
                canvas.DrawPath(path, movePaint);
            }
        }

        /// <summary>Клик по маркеру съёмки (точка трека / панорама) открывает фото/панораму в первую очередь.</summary>
        private bool TryOpenCameralMediaAt(double wx, double wy)
        {
            double tol = 8.0 / Math.Max(0.15, _zoom);

            // 1. Панорамы GoPro / Insta360
            var pano = GroundMediaEngine.Panoramas
                .Where(p => Math.Abs(p.MskE - wx) <= tol * 2 && Math.Abs(p.MskN - wy) <= tol * 2)
                .OrderBy(p => (p.MskE - wx) * (p.MskE - wx) + (p.MskN - wy) * (p.MskN - wy))
                .FirstOrDefault();

            if (pano != null)
            {
                TxtCameralStatus.Text = $"Панорама 360°: {pano.FilePath}";
                GroundMediaEngine.OpenViewerWindow(this, _project, pano, () =>
                {
                    _sceneCacheDirty = true;
                    CameralCanvas?.InvalidateVisual();
                });
                return true;
            }

            // 2. Точки съёмки (трек GoPro / БПЛА)
            var pt = CameralVisionEngine.SurveyPoints
                .Where(p => Math.Abs(p.X - wx) <= tol && Math.Abs(p.Y - wy) <= tol)
                .OrderBy(p => (p.X - wx) * (p.X - wx) + (p.Y - wy) * (p.Y - wy))
                .FirstOrDefault();

            if (pt != null)
            {
                TxtCameralStatus.Text = string.IsNullOrWhiteSpace(pt.RawCode)
                    ? "Точка съёмки: фото открыто в просмотрщике."
                    : $"Точка съёмки [{pt.RawCode}]: фото открыто в просмотрщике.";
                return true;
            }

            return false;
        }

        private bool TryDrawGostStyledEntity(SkiaSharp.SKCanvas canvas, CadPolylineEntity ent, SkiaSharp.SKPath sharedPath)
        {
            var obj = CameralClassifierEngineV2.FindByCode(ent.Material);
            if (obj == null) return false;

            return CameralGostSymbolsRenderer.RenderEntity(
                canvas, ent, obj, CameralClassifierEngineV2.Settings, _zoom, WorldToScreen, sharedPath);
        }

        private void RecodeEntityOrSelection(CadPolylineEntity? clickedEntity)
        {
            if (_selectedObjItem == null) return;

            var targets = _selectedEntitiesSet.Count > 0
                ? _selectedEntitiesSet.ToList()
                : (clickedEntity != null ? new List<CadPolylineEntity> { clickedEntity } : new List<CadPolylineEntity>());

            if (targets.Count == 0)
            {
                TxtCameralStatus.Text = "Кликните по объекту на карте или выделите группу для перекодирования.";
                return;
            }

            foreach (var ent in targets)
            {
                ent.Material = _selectedObjItem.Code;
                ent.LayerName = _isProjectDesignActive ? $"{_selectedObjItem.LayerName}_Проект" : _selectedObjItem.LayerName;
                ent.IsUserEdited = true;
            }

            CameralClassifierEngineV2.MarkUsed(_selectedObjItem);
            _floatingLegend?.RefreshHotWorkset();
            _floatingLegend?.SelectAndHighlightCode(_selectedObjItem.Code);

            _sceneCacheDirty = true;
            CameralCanvas?.InvalidateVisual();
            TxtCameralStatus.Text = $"Перекодировано объектов ({targets.Count} шт.) в [{_selectedObjItem.Code}] «{_selectedObjItem.Name}»";
        }

        private bool ExecuteMetricEditClick(double wx, double wy, MouseButton button)
        {
            _sceneCacheDirty = true;
            double tol = 10.0 / Math.Max(0.15, _zoom);

            if (button == MouseButton.Right)
            {
                if (_activeToolId == "SegRedraw" && _firstPickedEntity != null && _firstPickedPoint.HasValue && _draftPts.Count >= 1)
                {
                    var hitEnd = FindEntityNearWorld(wx, wy, tol * 1.5, out _, out var endPt);
                    var finalPt = hitEnd == _firstPickedEntity ? endPt : (X: wx, Y: wy);
                    _draftPts.Add(finalPt);

                    var src = _firstPickedEntity.Points.Select(p => new Point(p.X, p.Y)).ToList();
                    var seg = _draftPts.Select(p => new Point(p.X, p.Y)).ToList();
                    bool closed = src.Count >= 3 && CameralTopologyEngineV2.Distance(src[0], src[^1]) < 1e-3;
                    var updated = CameralTopologyEngineV2.RedrawSegmentBetween(src, new Point(_firstPickedPoint.Value.X, _firstPickedPoint.Value.Y), new Point(finalPt.X, finalPt.Y), seg, closed);

                    _firstPickedEntity.Points.Clear();
                    _firstPickedEntity.Points.AddRange(updated.Select(p => (p.X, p.Y)));
                    _firstPickedEntity.IsUserEdited = true;
                    _firstPickedEntity = null; _firstPickedPoint = null; _draftPts.Clear();
                    TxtCameralStatus.Text = "Участок (-mov) перерисован.";
                    CameralCanvas.InvalidateVisual();
                    return true;
                }
                if (_activeToolId == "AddLineEnd" && _firstPickedEntity != null && _draftPts.Count >= 2)
                {
                    _firstPickedEntity.Points.Clear();
                    _firstPickedEntity.Points.AddRange(_draftPts);
                    _firstPickedEntity.IsUserEdited = true;
                    _firstPickedEntity = null; _draftPts.Clear();
                    TxtCameralStatus.Text = "Линия (+add) достроена с конца.";
                    CameralCanvas.InvalidateVisual();
                    return true;
                }
                return false;
            }

            if (button != MouseButton.Left) return false;

            if (_activeToolId == "SegRedraw" && _firstPickedEntity != null)
            {
                _draftPts.Add((wx, wy));
                CameralCanvas.InvalidateVisual();
                return true;
            }
            if (_activeToolId == "AddLineEnd" && _firstPickedEntity != null)
            {
                _draftPts.Add((wx, wy));
                CameralCanvas.InvalidateVisual();
                return true;
            }

            if (_activeToolId == "DotMove" && _firstPickedEntity != null && _pickedVertexIndex >= 0)
            {
                _firstPickedEntity.Points[_pickedVertexIndex] = (wx, wy);
                _firstPickedEntity.IsUserEdited = true;
                _firstPickedEntity = null; _pickedVertexIndex = -1;
                TxtCameralStatus.Text = "Узел (.mov) перенесён.";
                CameralCanvas.InvalidateVisual();
                return true;
            }
            if (_activeToolId == "MoveObj" && _firstPickedEntity != null && _firstPickedPoint.HasValue)
            {
                double dx = wx - _firstPickedPoint.Value.X, dy = wy - _firstPickedPoint.Value.Y;
                for (int i = 0; i < _firstPickedEntity.Points.Count; i++)
                    _firstPickedEntity.Points[i] = (_firstPickedEntity.Points[i].X + dx, _firstPickedEntity.Points[i].Y + dy);
                _firstPickedEntity.IsUserEdited = true;
                _firstPickedEntity = null; _firstPickedPoint = null;
                TxtCameralStatus.Text = "Объект перенесён целиком.";
                CameralCanvas.InvalidateVisual();
                return true;
            }

            var ent = FindEntityNearWorld(wx, wy, tol, out int vIdx, out var snapPt);
            if (ent == null) return false;

            switch (_activeToolId)
            {
                case "CodeObj":
                    RecodeEntityOrSelection(ent);
                    break;
                case "DotMove":
                    if (vIdx >= 0) { _firstPickedEntity = ent; _pickedVertexIndex = vIdx; TxtCameralStatus.Text = "Укажите новое положение узла (.mov)..."; }
                    break;
                case "MoveObj":
                    _firstPickedEntity = ent; _firstPickedPoint = (wx, wy);
                    TxtCameralStatus.Text = "Укажите целевую точку переноса объекта...";
                    break;
                case "SegRedraw":
                    _firstPickedEntity = ent; _firstPickedPoint = snapPt; _draftPts.Clear(); _draftPts.Add(snapPt);
                    TxtCameralStatus.Text = "Кликайте новую трассу участка ЛКМ, затем ПКМ по линии для завершения (-mov).";
                    break;
                case "AddLineEnd":
                    _firstPickedEntity = ent;
                    _draftPts.Clear();
                    var ptsCopy = ent.Points.ToList();
                    if (ptsCopy.Count >= 2 &&
                        Math.Sqrt(Math.Pow(ptsCopy[0].X - wx, 2) + Math.Pow(ptsCopy[0].Y - wy, 2)) <
                        Math.Sqrt(Math.Pow(ptsCopy[^1].X - wx, 2) + Math.Pow(ptsCopy[^1].Y - wy, 2)))
                        ptsCopy.Reverse();
                    _draftPts.AddRange(ptsCopy);
                    TxtCameralStatus.Text = "Кликайте продолжение линии ЛКМ, ПКМ — завершить (+add).";
                    break;
                case "ScissorsDiv":
                    if (_firstPickedEntity != ent)
                    {
                        _firstPickedEntity = ent; _firstPickedPoint = snapPt;
                        TxtCameralStatus.Text = "Ножницы: кликните 2-ю точку на этой линии для вырезки участка.";
                        var parts1 = CameralTopologyEngineV2.SplitOrCutByScissors(ent.Points.Select(p => new Point(p.X, p.Y)).ToList(), new Point(snapPt.X, snapPt.Y));
                        if (parts1.Part1.Count >= 2 && parts1.Part2.Count >= 2)
                        {
                            ent.Points.Clear(); ent.Points.AddRange(parts1.Part1.Select(p => (p.X, p.Y)));
                            var clone = new CadPolylineEntity { LayerName = ent.LayerName, Material = ent.Material, IsUserEdited = true };
                            clone.Points.AddRange(parts1.Part2.Select(p => (p.X, p.Y)));
                            _project.CadEntities.Add(clone);
                            _firstPickedEntity = null;
                            TxtCameralStatus.Text = "Линия разрезана ножницами (-div) на 2 части.";
                        }
                    }
                    break;
                case "JoinSegs":
                    if (_firstPickedEntity == null || _firstPickedEntity == ent)
                    {
                        _firstPickedEntity = ent;
                        TxtCameralStatus.Text = "Сшить (join): укажите вторую линию для соединения.";
                    }
                    else
                    {
                        var joined = CameralTopologyEngineV2.JoinTwoLines(
                            _firstPickedEntity.Points.Select(p => new Point(p.X, p.Y)).ToList(),
                            ent.Points.Select(p => new Point(p.X, p.Y)).ToList());
                        _firstPickedEntity.Points.Clear();
                        _firstPickedEntity.Points.AddRange(joined.Select(p => (p.X, p.Y)));
                        _project.CadEntities.Remove(ent);
                        _firstPickedEntity = null;
                        TxtCameralStatus.Text = "Отрезки соединены в единый объект (join).";
                    }
                    break;
                case "DelVertex":
                    if (vIdx >= 0 && ent.Points.Count > 2) { ent.Points.RemoveAt(vIdx); TxtCameralStatus.Text = "Вершина удалена (-del)."; }
                    break;
                case "FlatSmooth":
                case "SplineCurve":
                    var sm = CameralTopologyEngineV2.SmoothChaikin(ent.Points.Select(p => new Point(p.X, p.Y)).ToList(), ent.Points.Count >= 3 && ent.Points[0] == ent.Points[^1], 2);
                    ent.Points.Clear(); ent.Points.AddRange(sm.Select(p => (p.X, p.Y)));
                    TxtCameralStatus.Text = "Метрика сглажена (flat).";
                    break;
                case "FilterCls":
                    var flt = CameralTopologyEngineV2.FilterDouglasPeucker(ent.Points.Select(p => new Point(p.X, p.Y)).ToList(), 0.25);
                    ent.Points.Clear(); ent.Points.AddRange(flt.Select(p => (p.X, p.Y)));
                    TxtCameralStatus.Text = $"Метрика отфильтрована (.cls), вершин: {ent.Points.Count}.";
                    break;
                case "CenterLine":
                    if (_firstPickedEntity == null || _firstPickedEntity == ent)
                    {
                        _firstPickedEntity = ent;
                        TxtCameralStatus.Text = "Осевая (+line): укажите вторую границу.";
                    }
                    else
                    {
                        var cl = CameralTopologyEngineV2.BuildCenterLine(
                            _firstPickedEntity.Points.Select(p => new Point(p.X, p.Y)).ToList(),
                            ent.Points.Select(p => new Point(p.X, p.Y)).ToList());
                        CommitObjItemEntity(cl.Select(p => (p.X, p.Y)).ToList());
                        _firstPickedEntity = null;
                    }
                    break;
                case "LockMetric":
                    if (ent.Points.Count >= 3 && ent.Points[0] != ent.Points[^1]) { ent.Points.Add(ent.Points[0]); TxtCameralStatus.Text = "Контур замкнут (lock)."; }
                    break;
                case "SwapMetric":
                    ent.Points.Reverse(); TxtCameralStatus.Text = "Направление метрики развёрнуто (swap).";
                    break;
                case "OrthoRect":
                    var r90 = CameralTopologyEngineV2.OrthogonalizeRect90(ent.Points.Select(p => new Point(p.X, p.Y)).ToList());
                    ent.Points.Clear(); ent.Points.AddRange(r90.Select(p => (p.X, p.Y)));
                    TxtCameralStatus.Text = "Углы выпрямлены под 90° (-rect).";
                    break;
                case "CopyObj":
                    var dup = new CadPolylineEntity { LayerName = ent.LayerName, Material = ent.Material, IsUserEdited = true };
                    dup.Points.AddRange(ent.Points.Select(p => (p.X + 2.0, p.Y + 2.0)));
                    _project.CadEntities.Add(dup);
                    TxtCameralStatus.Text = "Создана копия объекта (copy).";
                    break;
                case "CalcMetric":
                    bool isClosed = ent.Points.Count >= 3 && ent.Points[0] == ent.Points[^1];
                    var m = CameralTopologyEngineV2.CalcMetrics(ent.Points.Select(p => new Point(p.X, p.Y)).ToList(), isClosed);
                    TxtCameralStatus.Text = $"Расчёт: Длина = {m.LengthMeters:F2} м | Площадь = {m.AreaSqMeters:F2} кв.м | Вершин: {ent.Points.Count}";
                    break;
                default:
                    return false;
            }

            CameralCanvas.InvalidateVisual();
            return true;
        }
    }
}
