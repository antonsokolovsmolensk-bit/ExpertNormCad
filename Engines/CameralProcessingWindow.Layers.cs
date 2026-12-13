using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Input;

namespace ExpertNormCAD
{
    public partial class CameralProcessingWindow
    {
        // Фильтры отображения слоёв в окне камеральной обработки
        public bool ShowTabletsLayer { get; set; } = true;
        public bool ShowDroneLayer { get; set; } = true;
        public bool ShowGoProLayer { get; set; } = true;
        public bool ShowWellsLayer { get; set; } = true;
        public bool ShowStitchedOrthoLayer { get; set; } = true;

        private CadPolylineEntity? _cameralSelectedEntity;

        /// <summary>
        /// Единое камеральное пространство: сшитый план GoPro/БПЛА, планшеты М 1:500, чертёж
        /// и масштабно-адаптивные маркеры съёмок (50 м → 0 м при приближении).
        /// </summary>
        private void DrawCameralInteractiveScene(
            SKCanvas canvas, int w, int h, double zoomPxPerM,
            double visMinX, double visMinY, double visMaxX, double visMaxY,
            Func<double, double, (float SX, float SY)> worldToScreen)
        {
            // 1. Сшитые фотоподложки (общий снимок GoPro и ортофото БПЛА)
            if (ShowStitchedOrthoLayer)
            {
                foreach (var ortho in _project.Orthophotos.Where(o => o.IsVisible))
                {
                    var bmp = GeoAndRasterEngine.GetOrDecodeBitmap(ortho.FilePath, out _);
                    if (bmp == null) continue;

                    var tl = worldToScreen(ortho.TopLeftX, ortho.TopLeftY);
                    var br = worldToScreen(
                        ortho.TopLeftX + bmp.Width * Math.Abs(ortho.PixelSizeX),
                        ortho.TopLeftY - bmp.Height * Math.Abs(ortho.PixelSizeY));
                    canvas.DrawBitmap(bmp, new SKRect(tl.SX, tl.SY, br.SX, br.SY));
                }
            }

            // 2. Векторный чертёж и дежурные планшеты М 1:500
            using var cadPaint = new SKPaint { Color = new SKColor(148, 163, 184, 185), StrokeWidth = 1.2f, Style = SKPaintStyle.Stroke, IsAntialias = true };
            using var tabPaint = new SKPaint { Color = new SKColor(251, 191, 36, 170), StrokeWidth = 1.1f, Style = SKPaintStyle.Stroke, PathEffect = SKPathEffect.CreateDash(new[] { 6f, 4f }, 0f) };
            using var selPaint = new SKPaint { Color = SKColors.White, StrokeWidth = 3.2f, Style = SKPaintStyle.Stroke, IsAntialias = true };
            using var path = new SKPath();

            foreach (var ent in _project.CadEntities)
            {
                if (ent.Points.Count < 2) continue;

                if (!ent.IsVisible) continue;

                bool isTab = ent.LayerName.StartsWith("[Планшет_Адм]");
                if (isTab && !ShowTabletsLayer) continue;

                path.Reset();
                for (int i = 0; i < ent.Points.Count; i++)
                {
                    var s = worldToScreen(ent.Points[i].X, ent.Points[i].Y);
                    if (i == 0) path.MoveTo(s.SX, s.SY);
                    else path.LineTo(s.SX, s.SY);
                }

                canvas.DrawPath(path, ent == _cameralSelectedEntity ? selPaint : (isTab ? tabPaint : cadPaint));
            }

            // 3. Адаптивные точки полётов БПЛА и GoPro (50 м на общем плане → 100% при зуме)
            // Учитываем фильтр папок из главной панели: снятая галочка должна
            // скрывать и маркеры кадров в камеральном окне, а не только влиять на поиск.
            var enabledMedia = FieldMediaEngine.LoadedMedia
                .Where(m => FieldMediaEngine.IsMediaFolderEnabled(m.FilePath))
                .ToList();
            var visibleMedia = FieldMediaScaleFilter.FilterMediaByScale(
                enabledMedia, zoomPxPerM, visMinX, visMinY, visMaxX, visMaxY);

            var (se, sn) = FieldMediaEngine.GpsOffsetMsk25;
            using var dronePaint = new SKPaint { Color = new SKColor(56, 189, 248, 225), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var gpPaint = new SKPaint { Color = new SKColor(245, 158, 11, 235), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var sameDayHalo = new SKPaint { Color = new SKColor(250, 204, 21, 210), StrokeWidth = 1.6f, Style = SKPaintStyle.Stroke, IsAntialias = true };
            using var activeWhiteRing = new SKPaint { Color = SKColors.White, StrokeWidth = 2.0f, Style = SKPaintStyle.Stroke, IsAntialias = true };
            using var activeRedFill = new SKPaint { Color = new SKColor(239, 68, 68, 255), Style = SKPaintStyle.Fill, IsAntialias = true };

            foreach (var m in visibleMedia)
            {
                bool isDrone = string.Equals(m.MediaType, "БПЛА", StringComparison.OrdinalIgnoreCase);
                if (isDrone && !ShowDroneLayer) continue;
                if (!isDrone && !ShowGoProLayer) continue;

                var s = worldToScreen(m.MskX + se, m.MskY + sn);
                float mr = isDrone ? 4.4f : 3.8f;

                bool isSameDay = FieldMediaEngine.ActiveSelectedSurveyDate.HasValue &&
                                 m.CapturedAt > DateTime.MinValue &&
                                 m.CapturedAt.ToLocalTime().Date == FieldMediaEngine.ActiveSelectedSurveyDate.Value;

                bool isActiveShot = !string.IsNullOrEmpty(FieldMediaEngine.ActiveSelectedMediaPath) &&
                                    string.Equals(m.FilePath, FieldMediaEngine.ActiveSelectedMediaPath, StringComparison.OrdinalIgnoreCase);

                if (isSameDay && !isActiveShot)
                    canvas.DrawCircle(s.SX, s.SY, mr + 2.5f, sameDayHalo);

                canvas.DrawCircle(s.SX, s.SY, mr, isDrone ? dronePaint : gpPaint);

                if (isActiveShot)
                {
                    canvas.DrawCircle(s.SX, s.SY, mr + 5.0f, activeWhiteRing);
                    canvas.DrawCircle(s.SX, s.SY, mr + 3.0f, activeRedFill);
                }
            }

            // 4. Панорамы 360° и сшитые полосы объектов
            if (ShowGoProLayer)
            {
                GroundMediaEngine.DrawGroundMediaOverlay(
                    canvas, is3D: false, sampleGroundZ: (_, _) => 0.0, baseElevationZ: 0.0,
                    worldToScreen: (wx, wy, _) => worldToScreen(wx, wy));
            }

            // 5. Коричневые маркеры ревизии колодцев
            if (ShowWellsLayer && FieldMediaEngine.LoadedWellVideos.Count > 0)
            {
                using var wellFill = new SKPaint { Color = new SKColor(146, 64, 14, 245), Style = SKPaintStyle.Fill, IsAntialias = true };
                using var wellRing = new SKPaint { Color = new SKColor(253, 224, 71, 230), StrokeWidth = 1.5f, Style = SKPaintStyle.Stroke, IsAntialias = true };

                foreach (var wv in FieldMediaEngine.LoadedWellVideos)
                {
                    double wx = wv.MskX + se, wy = wv.MskY + sn;
                    if (wx < visMinX || wx > visMaxX || wy < visMinY || wy > visMaxY) continue;

                    var s = worldToScreen(wx, wy);

                    bool isActiveWell = !string.IsNullOrEmpty(FieldMediaEngine.ActiveSelectedMediaPath) &&
                                        string.Equals(wv.FilePath, FieldMediaEngine.ActiveSelectedMediaPath, StringComparison.OrdinalIgnoreCase);

                    FieldMediaEngine.DrawWellVideoMarker(canvas, s.SX, s.SY, wv.FileName, isActiveWell, zoomPxPerM);
                }
            }
        }

        /// <summary>
        /// Единый обработчик клика: ревизия колодца, панорама 360°/видео, кадр БПЛА или выделение линии схемы.
        /// </summary>
        private bool HandleCameralCanvasClick(
            float sx, float sy,
            Func<double, double, (float SX, float SY)> worldToScreen,
            Func<double, double, double> sampleGroundZ)
        {
            var (se, sn) = FieldMediaEngine.GpsOffsetMsk25;

            // 1. Коричневый маркер колодца → паспорт ревизии колодца
            if (ShowWellsLayer)
            {
                foreach (var wv in FieldMediaEngine.LoadedWellVideos)
                {
                    var sp = worldToScreen(wv.MskX + se, wv.MskY + sn);
                    double dx = sx - sp.SX, dy = sy - sp.SY;
                    if (Math.Sqrt(dx * dx + dy * dy) <= 11.0)
                    {
                        double zLid = sampleGroundZ(wv.MskX + se, wv.MskY + sn);
                        var inspector = new WellRevisionInspectorWindow(_project, wv, zLid, () =>
                        {
                            CameralCanvas.InvalidateVisual();
                            _onProjectUpdated?.Invoke();
                        })
                        { Owner = this };
                        inspector.Show();
                        return true;
                    }
                }
            }

            // 2. Панорама 360° или сшитый объект → просмотрщик 360° / видеоплеер
            if (ShowGoProLayer)
            {
                var hitPano = GroundMediaEngine.HitTestPanoramaAtScreen(
                    sx, sy, is3D: false, sampleGroundZ: (_, _) => 0.0, baseElevationZ: 0.0,
                    worldToScreen: (wx, wy, _) => worldToScreen(wx, wy));

                if (hitPano != null)
                {
                    GroundMediaEngine.OpenViewerWindow(this, _project, hitPano, () =>
                    {
                        CameralCanvas.InvalidateVisual();
                        _onProjectUpdated?.Invoke();
                    });
                    return true;
                }
            }

            // 3. Кадры GoPro и полёты БПЛА
            foreach (var m in FieldMediaEngine.LoadedMedia)
            {
                if (!FieldMediaEngine.IsMediaFolderEnabled(m.FilePath)) continue;
                bool isDrone = string.Equals(m.MediaType, "БПЛА", StringComparison.OrdinalIgnoreCase);
                if ((isDrone && !ShowDroneLayer) || (!isDrone && !ShowGoProLayer)) continue;

                var sp = worldToScreen(m.MskX + se, m.MskY + sn);
                double dx = sx - sp.SX, dy = sy - sp.SY;
                if (Math.Sqrt(dx * dx + dy * dy) <= 9.5)
                {
                    FieldMediaEngine.SetActiveMediaSelection(m.FilePath, m.CapturedAt);
                    TxtCameralStatus.Text = $"Открыт снимок ({m.MediaType}): {m.FileName}";

                    var framesBatch = FieldMediaEngine.LoadedMedia
                        .Where(x => File.Exists(x.FilePath))
                        .OrderBy(x => x.CapturedAt)
                        .Select(x => new GroundPanoramaFrame
                        {
                            FilePath = x.FilePath,
                            FileName = x.FileName,
                            CapturedAtUtc = x.CapturedAt,
                            MskE = x.MskX + FieldMediaEngine.GpsOffsetMsk25.ShiftE,
                            MskN = x.MskY + FieldMediaEngine.GpsOffsetMsk25.ShiftN,
                            PoseHeadingDeg = x.HeadingDeg,
                            IsEquirectangular360 = false,
                            CameraModel = x.MediaType == "БПЛА" ? "БПЛА / Дрон" : "Полевая фотофиксация"
                        })
                        .ToList();

                    var startFrameCam = framesBatch.FirstOrDefault(f =>
                        string.Equals(f.FilePath, m.FilePath, StringComparison.OrdinalIgnoreCase));

                    if (framesBatch.Count > 0)
                    {
                        GroundMediaEngine.OpenViewerWindow(this, _project, framesBatch, startFrameCam, () =>
                            Dispatcher.BeginInvoke(() => CameralCanvas.InvalidateVisual()));
                    }

                    return true;
                }
            }

            // 4. Выделение линии схемы или планшета
            CadPolylineEntity? closest = null;
            double bestD = 12.0;
            var hiddenLayers = new HashSet<string>(
                _project.LayerStates.Where(layer => !layer.IsVisible).Select(layer => layer.LayerName),
                StringComparer.OrdinalIgnoreCase);
            foreach (var ent in _project.CadEntities)
            {
                if (ent.Points.Count < 2 || !ent.IsVisible || hiddenLayers.Contains(ent.LayerName)) continue;
                if (ent.LayerName.StartsWith("[Планшет_Адм]") && !ShowTabletsLayer) continue;

                for (int i = 1; i < ent.Points.Count; i++)
                {
                    var a = worldToScreen(ent.Points[i - 1].X, ent.Points[i - 1].Y);
                    var b = worldToScreen(ent.Points[i].X, ent.Points[i].Y);
                    double d = DistanceToSegScreen(sx, sy, a.SX, a.SY, b.SX, b.SY);
                    if (d < bestD) { bestD = d; closest = ent; }
                }
            }

            _cameralSelectedEntity = closest;
            if (_cameralSelectedEntity != null)
            {
                TxtCameralStatus.Text = $"Выбрано: {_cameralSelectedEntity.NetworkType} | слой «{_cameralSelectedEntity.LayerName}» (Delete — удалить со схемы)";
                CameralCanvas.InvalidateVisual();
                return true;
            }

            return false;
        }

        private void DeleteSelectedInCameral()
        {
            PushCameralUndoState("Удаление объекта");
            if (_cameralSelectedEntity == null) return;

            _project.CadEntities.Remove(_cameralSelectedEntity);
            _cameralSelectedEntity = null;
            _project.RebuildLayerStatesFromEntities();
            CameralCanvas.InvalidateVisual();
            _onProjectUpdated?.Invoke();
            TxtCameralStatus.Text = "Выбранный элемент удалён со схемы проекта.";
        }

        private static double DistanceToSegScreen(double px, double py, double x1, double y1, double x2, double y2)
        {
            double dx = x2 - x1, dy = y2 - y1, len2 = dx * dx + dy * dy;
            if (len2 < 1e-6)
            {
                double ex = px - x1, ey = py - y1;
                return Math.Sqrt(ex * ex + ey * ey);
            }

            double t = Math.Clamp(((px - x1) * dx + (py - y1) * dy) / len2, 0.0, 1.0);
            double rx = px - (x1 + t * dx), ry = py - (y1 + t * dy);
            return Math.Sqrt(rx * rx + ry * ry);
        }
    }
}
