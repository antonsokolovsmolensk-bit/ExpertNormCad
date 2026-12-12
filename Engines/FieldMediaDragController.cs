using ExpertNormCAD.Core;
using System;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    public enum MediaMoveToolMode
    {
        Off,
        MoveSinglePoint,
        MoveEntireBatch
    }

    public enum MediaDragTargetKind
    {
        None,
        WellVideo,
        Panorama360,
        FieldMediaItem,
        EntireMediaBatch
    }

    /// <summary>
    /// Перенос съёмок только левой кнопкой мыши: перетаскивание или посадка по 2 кликам.
    /// </summary>
    public static class FieldMediaDragController
    {
        public static MediaMoveToolMode ToolMode { get; set; } = MediaMoveToolMode.Off;
        public static MediaDragTargetKind ActiveKind { get; private set; } = MediaDragTargetKind.None;

        private static FieldMediaItem? _targetWell;
        private static GroundPanoramaFrame? _targetPano;
        private static FieldMediaItem? _targetMedia;

        private static bool _isMouseHeld;
        private static bool _waitingSecondClick;
        private static double _anchorWorldE;
        private static double _anchorWorldN;
        private static double _lastMoveWorldE;
        private static double _lastMoveWorldN;

        public static bool IsActiveTool => ToolMode != MediaMoveToolMode.Off;
        public static bool IsDragging => _isMouseHeld && ActiveKind != MediaDragTargetKind.None;
        public static bool IsBatchHighlightActive =>
            ToolMode == MediaMoveToolMode.MoveEntireBatch || ActiveKind == MediaDragTargetKind.EntireMediaBatch;

        public static void SetToolMode(MediaMoveToolMode mode)
        {
            ToolMode = mode;
            ResetState();
        }

        public static void ResetState()
        {
            ActiveKind = MediaDragTargetKind.None;
            _targetWell = null;
            _targetPano = null;
            _targetMedia = null;
            _isMouseHeld = false;
            _waitingSecondClick = false;
        }

        public static bool HandleLeftMouseDown(
            float sx, float sy,
            double worldE, double worldN,
            Func<double, double, (float SX, float SY)> worldToScreen,
            UnifiedProjectModel project,
            out string statusHint)
        {
            statusHint = string.Empty;
            if (ToolMode == MediaMoveToolMode.Off) return false;

            // 2-й клик ЛКМ — посадка на целевую точку
            if (_waitingSecondClick && ActiveKind != MediaDragTargetKind.None)
            {
                double dE = worldE - _anchorWorldE;
                double dN = worldN - _anchorWorldN;
                ApplyDeltaToTarget(dE, dN, project);
                statusHint = BuildDoneMessage();
                ResetState();
                return true;
            }

            if (!TryPickTarget(sx, sy, worldToScreen))
            {
                statusHint = "Кликните левой кнопкой мыши по маркеру видео колодца или точке съёмки.";
                return true;
            }

            _anchorWorldE = worldE;
            _anchorWorldN = worldN;
            _lastMoveWorldE = worldE;
            _lastMoveWorldN = worldN;
            _isMouseHeld = true;
            _waitingSecondClick = false;

            statusHint = ActiveKind == MediaDragTargetKind.EntireMediaBatch
                ? "🧲 Весь массив съёмок захвачен: перетащите мышью или кликните ЛКМ в целевую точку на чертеже..."
                : "🧲 Точка захвачена: перетащите на люк чертежа или кликните ЛКМ в нужное место...";
            return true;
        }

        public static bool HandleLeftMouseMove(double worldE, double worldN, UnifiedProjectModel project)
        {
            if (!_isMouseHeld || ActiveKind == MediaDragTargetKind.None) return false;

            double dE = worldE - _lastMoveWorldE;
            double dN = worldN - _lastMoveWorldN;
            _lastMoveWorldE = worldE;
            _lastMoveWorldN = worldN;

            ApplyDeltaToTarget(dE, dN, project);
            return true;
        }

        public static bool HandleLeftMouseUp(double worldE, double worldN, out string statusHint)
        {
            statusHint = string.Empty;
            if (!_isMouseHeld || ActiveKind == MediaDragTargetKind.None) return false;

            _isMouseHeld = false;
            double totalMoved = Math.Sqrt(Math.Pow(worldE - _anchorWorldE, 2) + Math.Pow(worldN - _anchorWorldN, 2));

            if (totalMoved < 0.3)
            {
                _waitingSecondClick = true;
                statusHint = ActiveKind == MediaDragTargetKind.EntireMediaBatch
                    ? "1-я точка на съёмке выбрана. Теперь кликните ЛКМ по этой же точке на чертеже..."
                    : "Маркер выбран. Теперь кликните ЛКМ по условному знаку колодца/точки на чертеже...";
                return true;
            }

            statusHint = BuildDoneMessage();
            ResetState();
            return true;
        }

        private static bool TryPickTarget(
            float sx, float sy,
            Func<double, double, (float SX, float SY)> worldToScreen)
        {
            var (se, sn) = FieldMediaEngine.GpsOffsetMsk25;

            if (ToolMode == MediaMoveToolMode.MoveEntireBatch)
            {
                bool hitAny =
                    FieldMediaEngine.LoadedWellVideos.Any(w =>
                    {
                        var s = worldToScreen(w.MskX + se, w.MskY + sn);
                        return Math.Sqrt(Math.Pow(sx - s.SX, 2) + Math.Pow(sy - s.SY, 2)) <= 13.0;
                    }) ||
                    GroundMediaEngine.Panoramas.Any(p =>
                    {
                        var s = worldToScreen(p.MskE, p.MskN);
                        return Math.Sqrt(Math.Pow(sx - s.SX, 2) + Math.Pow(sy - s.SY, 2)) <= 13.0;
                    }) ||
                    FieldMediaEngine.LoadedMedia.Any(m =>
                    {
                        var s = worldToScreen(m.MskX + se, m.MskY + sn);
                        return Math.Sqrt(Math.Pow(sx - s.SX, 2) + Math.Pow(sy - s.SY, 2)) <= 12.0;
                    });

                if (!hitAny) return false;
                ActiveKind = MediaDragTargetKind.EntireMediaBatch;
                return true;
            }

            foreach (var wv in FieldMediaEngine.LoadedWellVideos)
            {
                var sp = worldToScreen(wv.MskX + se, wv.MskY + sn);
                if (Math.Sqrt(Math.Pow(sx - sp.SX, 2) + Math.Pow(sy - sp.SY, 2)) <= 13.0)
                {
                    ActiveKind = MediaDragTargetKind.WellVideo;
                    _targetWell = wv;
                    return true;
                }
            }

            foreach (var p in GroundMediaEngine.Panoramas)
            {
                var sp = worldToScreen(p.MskE, p.MskN);
                if (Math.Sqrt(Math.Pow(sx - sp.SX, 2) + Math.Pow(sy - sp.SY, 2)) <= 13.0)
                {
                    ActiveKind = MediaDragTargetKind.Panorama360;
                    _targetPano = p;
                    return true;
                }
            }

            foreach (var m in FieldMediaEngine.LoadedMedia)
            {
                var sp = worldToScreen(m.MskX + se, m.MskY + sn);
                if (Math.Sqrt(Math.Pow(sx - sp.SX, 2) + Math.Pow(sy - sp.SY, 2)) <= 12.0)
                {
                    ActiveKind = MediaDragTargetKind.FieldMediaItem;
                    _targetMedia = m;
                    return true;
                }
            }

            return false;
        }

        private static void ApplyDeltaToTarget(double dE, double dN, UnifiedProjectModel project)
        {
            switch (ActiveKind)
            {
                case MediaDragTargetKind.WellVideo when _targetWell != null:
                    _targetWell.MskX += dE;
                    _targetWell.MskY += dN;
                    break;
                case MediaDragTargetKind.Panorama360 when _targetPano != null:
                    _targetPano.MskE += dE;
                    _targetPano.MskN += dN;
                    GroundMediaEngine.RefreshMsk25AndStationing(project);
                    break;
                case MediaDragTargetKind.FieldMediaItem when _targetMedia != null:
                    _targetMedia.MskX += dE;
                    _targetMedia.MskY += dN;
                    break;
                case MediaDragTargetKind.EntireMediaBatch:
                    FieldMediaEngine.ApplyLocalObjectMediaShift(dE, dN, project);
                    break;
            }
        }

        private static string BuildDoneMessage() => ActiveKind switch
        {
            MediaDragTargetKind.WellVideo when _targetWell != null =>
                $"✅ Видео колодца «{_targetWell.FileName}» пересажено на люк.",
            MediaDragTargetKind.Panorama360 when _targetPano != null =>
                $"✅ Панорама «{_targetPano.FileName}» перемещена по месту.",
            MediaDragTargetKind.FieldMediaItem when _targetMedia != null =>
                $"✅ Снимок «{_targetMedia.FileName}» перемещён по месту.",
            MediaDragTargetKind.EntireMediaBatch =>
                $"✅ Весь массив съёмок подтянут по месту (ΔE={FieldMediaEngine.GpsOffsetMsk25.ShiftE:F2} м, ΔN={FieldMediaEngine.GpsOffsetMsk25.ShiftN:F2} м).",
            _ => string.Empty
        };
    }
}
