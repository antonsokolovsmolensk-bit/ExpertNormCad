using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace ExpertNormCAD
{
    public partial class CameralProcessingWindow
    {
        private bool _isBrushStitchMode;
        private bool _isPencilDrawingActive;
        private readonly List<(double X, double Y)> _guideTrajectoryWorld = new();
        private (double X, double Y)? _pencilCursorWorld;

        private bool _isVisionBoxSelectMode;
        private bool _isPixelMapSelectMode;
        private bool _isCityStructureSelectMode;
        private (double X, double Y)? _visionBoxCorner1;
        private (double MinE, double MinN, double MaxE, double MaxN)? _lastVisionBoxBounds;
        private SKBitmap? _lastVisionRaster;
        private bool _visionCleanupHooked;
        private int _pencilStepFilter = 1; // 1 = Бордюры, 2 = Дороги/Плитка, 3 = Дома/Гаражи, 4 = Заборы/Сети
        private Button? _btnPencilStepMode;

        private void InitBrushStitchTool()
        {
            // Инструменты карандаша и космооцифровки размещаем в отдельной строке,
            // а не в служебном ряду «Новая карта / Экспорт / Передать в окно 1».
            if (TopToolsPanel == null) return;

            Panel topPanel = TopToolsPanel;
            if (!_visionCleanupHooked)
            {
                Closed += (_, _) =>
                {
                    _lastVisionRaster?.Dispose();
                    _lastVisionRaster = null;
                };
                _visionCleanupHooked = true;
            }
            int insertPos = 0;

            if (!topPanel.Children.OfType<Button>().Any(b => b.Name == "BtnCamBrushStitch"))
            {
                var btnBrush = new Button
                {
                    Name = "BtnCamBrushStitch",
                    Content = "✏ Карандаш",
                    Background = new SolidColorBrush(Color.FromRgb(16, 185, 129)),
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.Bold,
                    Padding = new Thickness(8, 4, 8, 4),
                    Margin = new Thickness(0, 0, 2, 0),
                    ToolTip = "1 клик ЛКМ — вести линию строго по ходу руки → ПКМ — построить линию и сразу выключить карандаш"
                };
                btnBrush.Click += BtnCamBrushStitch_Click;
                topPanel.Children.Insert(insertPos++, btnBrush);

                _btnPencilStepMode = new Button
                {
                    Name = "BtnCamPencilStep",
                    Content = "Шаг 1: Бордюры ▾",
                    Background = new SolidColorBrush(Color.FromRgb(5, 150, 105)),
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.SemiBold,
                    Padding = new Thickness(6, 4, 6, 4),
                    Margin = new Thickness(0, 0, 4, 0),
                    ToolTip = "Переключение слоя для карандаша: 1. Бордюры → 2. Дороги/Тротуары → 3. Дома/Павильоны → 4. Заборы/Сети"
                };
                _btnPencilStepMode.Click += (_, _) =>
                {
                    _pencilStepFilter = _pencilStepFilter >= 4 ? 1 : _pencilStepFilter + 1;
                    _btnPencilStepMode.Content = _pencilStepFilter switch
                    {
                        1 => "Шаг 1: Бордюры ▾",
                        2 => "Шаг 2: Дороги ▾",
                        3 => "Шаг 3: Дома ▾",
                        _ => "Шаг 4: Заборы/Сети ▾"
                    };
                };
                topPanel.Children.Insert(insertPos++, _btnPencilStepMode);
            }

            if (!topPanel.Children.OfType<Button>().Any(b => b.Name == "BtnCamPixelMap"))
            {
                var btnPixelMap = new Button
                {
                    Name = "BtnCamPixelMap",
                    Content = "◎ Скачать Z23: пиксели",
                    Background = new SolidColorBrush(Color.FromRgb(30, 104, 128)),
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.Bold,
                    Padding = new Thickness(6, 4, 6, 4),
                    Margin = new Thickness(0, 0, 4, 0),
                    ToolTip = "Выделить участок, скачать независимую мозаику максимального разрешения (Z23 с проверкой родительских тайлов) и показать пиксельную карту доминирующих цветов. Без векторизации."
                };
                btnPixelMap.Click += BtnCamPixelMap_Click;
                topPanel.Children.Insert(insertPos++, btnPixelMap);
            }

            if (!topPanel.Children.OfType<Button>().Any(b => b.Name == "BtnCamCityPixelAssembly"))
            {
                var btnCity = new Button
                {
                    Name = "BtnCamCityPixelAssembly",
                    Content = "🏙 Автосборка города",
                    Background = new SolidColorBrush(Color.FromRgb(124, 75, 35)),
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.Bold,
                    Padding = new Thickness(6, 4, 6, 4),
                    Margin = new Thickness(0, 0, 4, 0),
                    ToolTip = "Отдельный инструмент: скачать Z23-мозаику выбранного участка, сопоставить пиксели со съёмочными точками и собрать линии бордюров, дорог, зданий и кандидаты тротуаров. Исходные точки не меняются."
                };
                btnCity.Click += BtnCamCityPixelAssembly_Click;
                topPanel.Children.Insert(insertPos++, btnCity);
            }

            if (!topPanel.Children.OfType<Button>().Any(b => b.Name == "BtnCamVisionUnderlay"))
            {
                var btnVision = new Button
                {
                    Name = "BtnCamVisionUnderlay",
                    Content = "① Цветовые группы: зелень",
                    Background = new SolidColorBrush(Color.FromRgb(14, 116, 144)),
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.SemiBold,
                    Padding = new Thickness(6, 4, 6, 4),
                    Margin = new Thickness(0, 0, 3, 0),
                    ToolTip = "Первый цветовой проход: зелёная группа сегментируется на отдельные цветовые кластеры/слои. Затем выполните остаточные цвета; сравнивайте слои отдельно."
                };
                btnVision.Click += BtnCamVisionUnderlay_Click;
                topPanel.Children.Insert(insertPos++, btnVision);

                var btnResidual = new Button
                {
                    Name = "BtnCamVisionResidual",
                    Content = "② Остаточные цвета",
                    Background = new SolidColorBrush(Color.FromRgb(91, 65, 145)),
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.SemiBold,
                    Padding = new Thickness(6, 4, 6, 4),
                    Margin = new Thickness(0, 0, 3, 0),
                    ToolTip = "Второй цветовой проход по тому же фрагменту: зелёная группа исключается, каждый оставшийся цветовой кластер сохраняется в собственном слое. Первый проход не затрагивается."
                };
                btnResidual.Click += BtnCamVisionResidual_Click;
                topPanel.Children.Insert(insertPos++, btnResidual);

                var btnAcceptVision = new Button
                {
                    Name = "BtnCamAcceptVision",
                    Content = "✔ Принять",
                    Background = new SolidColorBrush(Color.FromRgb(21, 128, 61)),
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.SemiBold,
                    Padding = new Thickness(5, 4, 5, 4),
                    Margin = new Thickness(0, 0, 3, 0)
                };
                btnAcceptVision.Click += BtnCamAcceptVision_Click;
                topPanel.Children.Insert(insertPos++, btnAcceptVision);

                var btnClearVision = new Button
                {
                    Name = "BtnCamClearVision",
                    Content = "✖ Убрать",
                    Background = new SolidColorBrush(Color.FromRgb(153, 27, 27)),
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.SemiBold,
                    Padding = new Thickness(5, 4, 5, 4),
                    Margin = new Thickness(0, 0, 4, 0)
                };
                btnClearVision.Click += BtnCamClearVision_Click;
                topPanel.Children.Insert(insertPos++, btnClearVision);

                var btnPlay = new Button
                {
                    Name = "BtnCamVisionPlay",
                    Content = "🔗 Привязать геометрию к точкам",
                    Background = new SolidColorBrush(Color.FromRgb(22, 101, 52)),
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.Bold,
                    Padding = new Thickness(6, 4, 6, 4),
                    Margin = new Thickness(0, 0, 4, 0),
                    ToolTip = "Отдельный геометрический этап: использовать координаты съёмочных точек для привязки контуров. Классификаторы здесь не назначаются."
                };
                btnPlay.Click += BtnCamVisionPlay_Click;
                topPanel.Children.Insert(insertPos++, btnPlay);

                var btnClassify = new Button
                {
                    Name = "BtnCamVisionClassify",
                    Content = "🏷 Классифицировать по точкам",
                    Background = new SolidColorBrush(Color.FromRgb(109, 72, 160)),
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.Bold,
                    Padding = new Thickness(6, 4, 6, 4),
                    Margin = new Thickness(0, 0, 4, 0),
                    ToolTip = "Отдельный этап: передать полигонам классификаторы из ближайших съёмочных точек OTXF. При конфликте кодов полигон останется неклассифицированным."
                };
                btnClassify.Click += BtnCamVisionClassify_Click;
                topPanel.Children.Insert(insertPos++, btnClassify);
            }

            // Быстрое управление видимостью результатов двух проходов прямо здесь.
            if (!topPanel.Children.OfType<Button>().Any(b => b.Name == "BtnToggleVisionStage1"))
            {
                var btnStage1 = new Button
                {
                    Name = "BtnToggleVisionStage1",
                    Content = "👁 Проход 1",
                    Background = new SolidColorBrush(Color.FromRgb(51, 65, 85)),
                    Foreground = Brushes.White,
                    Padding = new Thickness(5, 4, 5, 4),
                    Margin = new Thickness(0, 0, 3, 0),
                    ToolTip = "Показать/скрыть все слои первого прохода: растительность и её цветовые кластеры."
                };
                btnStage1.Click += (_, _) => ToggleVisionStageVisibility(1);
                topPanel.Children.Insert(insertPos++, btnStage1);

                var btnStage2 = new Button
                {
                    Name = "BtnToggleVisionStage2",
                    Content = "👁 Проход 2",
                    Background = new SolidColorBrush(Color.FromRgb(51, 65, 85)),
                    Foreground = Brushes.White,
                    Padding = new Thickness(5, 4, 5, 4),
                    Margin = new Thickness(0, 0, 4, 0),
                    ToolTip = "Показать/скрыть все слои второго прохода: остаточные цвета и их цветовые кластеры."
                };
                btnStage2.Click += (_, _) => ToggleVisionStageVisibility(2);
                topPanel.Children.Insert(insertPos++, btnStage2);
            }

            // Постоянная краткая инструкция рядом с инструментами: не прячем порядок
            // работы только в ToolTip, чтобы оператор видел следующий шаг без догадок.
            if (!topPanel.Children.OfType<TextBlock>().Any(t => t.Name == "TxtVisionWorkflowHelp"))
            {
                var help = new TextBlock
                {
                    Name = "TxtVisionWorkflowHelp",
                    Text = "Порядок: рамка участка → ① Зелень → ② Остаточные цвета → сравнить/включить нужные слои в главной карте (панель «Слои» слева) → ✔ Принять → 🔗 Привязать геометрию к точкам → 🏷 Классификация. Каждый проход запускается один раз на выбранную рамку; повторный запуск добавляет новые кандидаты.",
                    Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                    FontSize = 10,
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 720,
                    Margin = new Thickness(4, 3, 4, 3),
                    ToolTip = "Цветовые кластеры — только источники геометрических кандидатов, а не классы объектов. Привязка и классификация — отдельные этапы."
                };
                topPanel.Children.Add(help);
            }
        }

        private void BtnCamBrushStitch_Click(object sender, RoutedEventArgs e)
        {
            _isVisionBoxSelectMode = false;
            _visionBoxCorner1 = null;
            _isBrushStitchMode = !_isBrushStitchMode;
            _isPencilDrawingActive = false;
            _guideTrajectoryWorld.Clear();
            _pencilCursorWorld = null;

            if (_isBrushStitchMode)
            {
                if (CameralVisionEngine.SurveyPoints.Count == 0)
                    CameralVisionEngine.ExtractPointsFromProject(_project);

                SetProminentTrackHint(
                    $"КАРАНДАШ ({_btnPencilStepMode?.Content}): кликните [ЛКМ] 1 раз и ведите линию (зум колёсиком, сдвиг стрелками/Пробел+ЛКМ) → [ПКМ] построить и выключить карандаш.",
                    true);
            }
            else
            {
                SetProminentTrackHint("Карандаш выключен.", false);
            }

            CameralCanvas?.InvalidateVisual();
        }
        private bool HandleBrushStitchMouseDown(double wx, double wy, MouseButton button)
        {
            if (_isVisionBoxSelectMode)
            {
                if (button == MouseButton.Right)
                {
                    _isVisionBoxSelectMode = false;
                    _isPixelMapSelectMode = false;
                    _isCityStructureSelectMode = false;
                    _visionBoxCorner1 = null;
                    SetProminentTrackHint("Выбор рамки отменён.", false);
                    CameralCanvas?.InvalidateVisual();
                    return true;
                }

                if (button == MouseButton.Left)
                {
                    if (!_visionBoxCorner1.HasValue)
                    {
                        _visionBoxCorner1 = (wx, wy);
                        _pencilCursorWorld = (wx, wy);
                        SetProminentTrackHint("РАМКА КОСМОСА: ведите мышь и кликните [ЛКМ] второй угол прямоугольника.", true);
                        CameralCanvas?.InvalidateVisual();
                        return true;
                    }

                    var c1 = _visionBoxCorner1.Value;
                    var c2 = (X: wx, Y: wy);
                    _visionBoxCorner1 = null;
                    _isVisionBoxSelectMode = false;
                    _pencilCursorWorld = null;

                    double minE = Math.Min(c1.X, c2.X), maxE = Math.Max(c1.X, c2.X);
                    double minN = Math.Min(c1.Y, c2.Y), maxN = Math.Max(c1.Y, c2.Y);

                    if ((maxE - minE) < 1.5 || (maxN - minN) < 1.5)
                    {
                        _isPixelMapSelectMode = false;
                        _isCityStructureSelectMode = false;
                        SetProminentTrackHint("Рамка слишком маленькая — выделите участок побольше.", false);
                        CameralCanvas?.InvalidateVisual();
                        return true;
                    }

                    _lastVisionBoxBounds = (minE, minN, maxE, maxN);

                    if (_isCityStructureSelectMode)
                    {
                        _isCityStructureSelectMode = false;
                        _ = RunCityStructurePixelAssemblyAsync(minE, minN, maxE, maxN);
                        return true;
                    }

                    if (_isPixelMapSelectMode)
                    {
                        _isPixelMapSelectMode = false;
                        _ = RunSatellitePixelMapAsync(minE, minN, maxE, maxN);
                        return true;
                    }

                    if (CameralVisionEngine.SurveyPoints.Count == 0)
                        CameralVisionEngine.ExtractPointsFromProject(_project);

                    // Один и тот же снимок используется обоими проходами: второй этап не
                    // получает изменившийся после подгрузки тайлов фон и ту же рамку.
                    SKBitmap? fallbackClean = CaptureCleanUnderlayWithoutVectors(minE, minN, maxE, maxN);
                    _lastVisionRaster?.Dispose();
                    _lastVisionRaster = fallbackClean?.Copy();

                    PushCameralUndoState("Векторизация — этап 1: растительность");
                    var res = UnderlayVisionGuideEngine.ExtractRoofsFromSatelliteZoom(
                        minE, minN, maxE, maxN,
                        _project,
                        CameralVisionEngine.SurveyPoints,
                        (eCoord, nCoord) => GeoAndRasterEngine.Msk25ToWgs84(eCoord, nCoord),
                        fallbackClean,
                        stage: UnderlayVisionGuideEngine.VectorizationStage.Vegetation);

                    fallbackClean?.Dispose();
                    _sceneCacheDirty = true;
                    CameralCanvas?.InvalidateVisual();
                    SetProminentTrackHint($"👁 {res.Summary} Нажмите [✔ Принять] или [✖ Убрать].", false);
                    return true;
                }
            }

            if (!_isBrushStitchMode) return false;

            if (button == MouseButton.Middle || (button == MouseButton.Left && Keyboard.IsKeyDown(Key.Space)))
                return false;

            if (button == MouseButton.Left)
            {
                if (!_isPencilDrawingActive)
                {
                    _isPencilDrawingActive = true;
                    _guideTrajectoryWorld.Clear();
                    _guideTrajectoryWorld.Add((wx, wy));
                }
                else
                {
                    var last = _guideTrajectoryWorld[^1];
                    if (Math.Sqrt((wx - last.X) * (wx - last.X) + (wy - last.Y) * (wy - last.Y)) > 0.25)
                        _guideTrajectoryWorld.Add((wx, wy));
                }

                _pencilCursorWorld = (wx, wy);
                CameralCanvas?.InvalidateVisual();
                return true;
            }

            if (button == MouseButton.Right)
            {
                bool wasDrawing = _isPencilDrawingActive;
                _isPencilDrawingActive = false;
                _isBrushStitchMode = false;
                _pencilCursorWorld = null;

                if (wasDrawing)
                    FinalizeGuideTrajectoryObject();
                else
                {
                    _guideTrajectoryWorld.Clear();
                    SetProminentTrackHint("Карандаш выключен.", false);
                    CameralCanvas?.InvalidateVisual();
                }
                return true;
            }

            return false;
        }

        private bool HandleBrushStitchMouseMove(double wx, double wy)
        {
            if (_isVisionBoxSelectMode && _visionBoxCorner1.HasValue)
            {
                _pencilCursorWorld = (wx, wy);
                CameralCanvas?.InvalidateVisual();
                return true;
            }

            if (!_isBrushStitchMode || !_isPencilDrawingActive) return false;
            if (_isPanning || Mouse.MiddleButton == MouseButtonState.Pressed || Keyboard.IsKeyDown(Key.Space))
                return false;

            _pencilCursorWorld = (wx, wy);
            if (_guideTrajectoryWorld.Count > 0)
            {
                var last = _guideTrajectoryWorld[^1];
                if (Math.Sqrt((wx - last.X) * (wx - last.X) + (wy - last.Y) * (wy - last.Y)) >= 1.0)
                    _guideTrajectoryWorld.Add((wx, wy));
            }

            CameralCanvas?.InvalidateVisual();
            return true;
        }

        private bool HandleBrushStitchMouseUp(MouseButton button) => false;

        private bool HandleBrushStitchKeyDown(Key key)
        {
            if (!_isBrushStitchMode && !_isVisionBoxSelectMode) return false;

            if (key == Key.Back && _isPencilDrawingActive && _guideTrajectoryWorld.Count > 0)
            {
                _guideTrajectoryWorld.RemoveAt(_guideTrajectoryWorld.Count - 1);
                if (_guideTrajectoryWorld.Count == 0) _isPencilDrawingActive = false;
                CameralCanvas?.InvalidateVisual();
                return true;
            }

            if (key == Key.Enter && _isPencilDrawingActive)
            {
                _isPencilDrawingActive = false;
                _isBrushStitchMode = false;
                _pencilCursorWorld = null;
                FinalizeGuideTrajectoryObject();
                return true;
            }

            return false;
        }

        private void FinalizeGuideTrajectoryObject()
        {
            var guide = _guideTrajectoryWorld.ToList();
            _guideTrajectoryWorld.Clear();
            CameralCanvas?.InvalidateVisual();

            if (guide.Count < 2)
            {
                SetProminentTrackHint("Эскизная траектория слишком короткая. Карандаш выключен.", false);
                return;
            }

            var guide2D = guide.Select(p => new Point2D(p.X, p.Y)).ToList();

            // Жёсткий фильтр по выбранному шагу (1. Бордюры -> 2. Дороги -> 3. Дома -> 4. Заборы/Сети),
            // чтобы пикеты тротуара и соседних слоёв не прилипали к бордюру
            bool MatchesStepFilter(FieldCodeInterpretation info) => _pencilStepFilter switch
            {
                1 => info.NormalizedCode == "БР",
                2 => info.Behavior == FieldFeatureBehavior.CoverageSurface || info.NormalizedCode is "ДОР_МАГ" or "ДОР_КВ" or "ДОР_ГР" or "ПЛИТА",
                3 => info.Behavior == FieldFeatureBehavior.ClosedPolygonFeature || info.NormalizedCode is "ДОМ" or "ГАРАЖ" or "ПАВИЛЬОН" or "ТП",
                _ => info.NormalizedCode is "ЗАБ" or "ВОРОТА" or "МЕТ_ОТБ" or "ПЛАСТ_ОТБ" or "БЕТ_БЛОК" or "ПОД_СТ" or "31200010" or "ПОДОШ" or "ЛЕСТН" || info.IsEngineeringNetwork
            };

            var layerSurveyPts = CameralVisionEngine.SurveyPoints
                .Select(pt => (Pt: pt, Info: FieldCodeDictionaryEngine.ClassifyCode(pt.RawCode)))
                .Where(x => MatchesStepFilter(x.Info))
                .ToList();

            if (layerSurveyPts.Count < 2)
            {
                SetProminentTrackHint($"Нет пикетов для выбранного слоя («{_btnPencilStepMode?.Content}»). Карандаш выключен.", false);
                return;
            }

            // Если в одном шаге несколько подтипов (например, ЗАБ и ПОД_СТ) — берём преобладающий вдоль эскиза руки
            var dominantInfo = layerSurveyPts
                .Where(x => SmartGeometryEngine.DistanceToPolyline(new Point2D(x.Pt.X, x.Pt.Y), guide2D) <= 5.0)
                .GroupBy(x => x.Info.NormalizedCode)
                .OrderByDescending(g => g.Count())
                .FirstOrDefault()?.First().Info
                ?? layerSurveyPts[0].Info;

            var targetSurvey = layerSurveyPts
                .Where(x => x.Info.NormalizedCode == dominantInfo.NormalizedCode)
                .Select(x => x.Pt)
                .ToList();

            var target2D = targetSurvey.Select(p => new Point2D(p.X, p.Y)).ToList();
            bool needCornerArc = _pencilStepFilter is 1 or 2; // Дуга на перекрёстках для бордюров и дорог

            var cleanCoords = SmartGeometryEngine.BuildCleanLineFromRoughHandSketch(
                guide2D, target2D, corridorRadiusM: 4.8, smoothCornerArc: needCornerArc);

            // Предел длины ребра по базе правил М 1:500 (бордюр 8 м, забор 6 м, прочее 15 м)
            double maxEdge = DigitalMapRules.MaxEdgeForCode(dominantInfo.NormalizedCode);
            cleanCoords = SmartGeometryEngine.BanSpikesKeepArc(cleanCoords, 75.0, 2.5, maxEdgeM: maxEdge);

            if (cleanCoords.Count < 2)
            {
                SetProminentTrackHint($"Вдоль эскиза найдено недостаточно точек «{dominantInfo.LayerName}». Карандаш выключен.", false);
                return;
            }

            PushCameralUndoState($"Карандаш (по эскизу): {dominantInfo.LayerName}");

            var ent = new CadPolylineEntity
            {
                LayerName = dominantInfo.LayerName,
                NetworkType = dominantInfo.NetworkType,
                Material = dominantInfo.NormalizedCode,
                BlockName = "USER_STITCHED",
                FieldSemantics = dominantInfo.ExtractedSemantics,
                WorkStatus = EngineeringWorkStatus.Existing,
                IsEngineeringNetwork = dominantInfo.IsEngineeringNetwork,
                IsUserEdited = true
            };

            foreach (var p in cleanCoords)
            {
                var nearZ = targetSurvey
                    .OrderBy(sp => (sp.X - p.X) * (sp.X - p.X) + (sp.Y - p.Y) * (sp.Y - p.Y))
                    .First().Z;

                ent.Points.Add((p.X, p.Y));
                ent.PointZ.Add(nearZ);
            }

            _project.CadEntities.Add(ent);
            _project.RebuildLayerStatesFromEntities();
            _sceneCacheDirty = true;
            _onProjectUpdated?.Invoke();
            CameralCanvas?.InvalidateVisual();

            SetProminentTrackHint($"✔ Построено по эскизу руки: «{dominantInfo.LayerName}» ({ent.Points.Count} вершин). Карандаш выключен.", false);
        }

        private void ToggleVisionStageVisibility(int stage)
        {
            string prefix = $"{UnderlayVisionGuideEngine.GuideLayerName}_STAGE_{stage}";
            var layers = _project.LayerStates
                .Where(l => l.LayerName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (layers.Count == 0)
            {
                SetProminentTrackHint($"Для прохода {stage} пока нет созданных слоёв.", false);
                return;
            }

            bool makeVisible = layers.Any(l => l.IsVisible) == false;
            foreach (var layer in layers) layer.IsVisible = makeVisible;

            _sceneCacheDirty = true;
            CameralCanvas?.InvalidateVisual();
            _onProjectUpdated?.Invoke();
            SetProminentTrackHint(
                $"Проход {stage}: {(makeVisible ? "показаны" : "скрыты")} все слои ({layers.Count}). " +
                "Отдельные кластеры можно включать/выключать в панели «Слои» главной карты.",
                false);
        }

        private void BtnCamPixelMap_Click(object sender, RoutedEventArgs e)
        {
            _isBrushStitchMode = false;
            _isPencilDrawingActive = false;
            _isPixelMapSelectMode = !_isPixelMapSelectMode;
            _isVisionBoxSelectMode = _isPixelMapSelectMode;
            _visionBoxCorner1 = null;
            _pencilCursorWorld = null;
            SetProminentTrackHint(_isPixelMapSelectMode
                ? "ПИКСЕЛЬНЫЙ АНАЛИЗ: выделите участок двумя кликами. Будут скачаны спутниковые тайлы до Z23 независимо от масштаба окна; затем откроется карта цветовых точек."
                : "Выбор участка для пиксельного анализа отменён.", _isPixelMapSelectMode);
            CameralCanvas?.InvalidateVisual();
        }

        private void BtnCamCityPixelAssembly_Click(object sender, RoutedEventArgs e)
        {
            _isBrushStitchMode = false;
            _isPencilDrawingActive = false;
            _isPixelMapSelectMode = false;
            _isCityStructureSelectMode = !_isCityStructureSelectMode;
            _isVisionBoxSelectMode = _isCityStructureSelectMode;
            _visionBoxCorner1 = null;
            _pencilCursorWorld = null;
            SetProminentTrackHint(_isCityStructureSelectMode
                ? "ГОРОДСКАЯ АВТОСБОРКА: выделите участок двумя кликами. Скачается независимая мозаика до Z23; пиксели будут проверены по вашим съёмочным точкам. Результат создаётся отдельными кандидатами."
                : "Выбор участка городской автосборки отменён.", _isCityStructureSelectMode);
            CameralCanvas?.InvalidateVisual();
        }

        private async Task RunCityStructurePixelAssemblyAsync(double minE, double minN, double maxE, double maxN)
        {
            try
            {
                if (CameralVisionEngine.SurveyPoints.Count == 0)
                    CameralVisionEngine.ExtractPointsFromProject(_project);
                var points = CameralVisionEngine.SurveyPoints
                    .Where(p => p.X >= minE && p.X <= maxE && p.Y >= minN && p.Y <= maxN)
                    .ToList();
                if (points.Count < 2)
                    throw new InvalidOperationException("В выделенной рамке найдено меньше двух съёмочных точек. Проверьте импорт DXF/OTXF и коды точек.");

                SetProminentTrackHint($"Найдено съёмочных точек: {points.Count}. Скачиваю спутниковую мозаику до Z23...", true);
                var mosaic = await SatellitePixelEvidenceEngine.DownloadMaximumResolutionMosaicAsync(
                    minE, minN, maxE, maxN, requestedZoom: 23);
                if (mosaic == null)
                    throw new InvalidOperationException("Не удалось получить мозаику для выбранной рамки.");

                using (mosaic.Bitmap)
                {
                    PushCameralUndoState("Городская автосборка по пикселям и съёмочным точкам");
                    var report = await Task.Run(() => CityStructurePixelAssemblyEngine.Build(
                        _project, points, mosaic.Bitmap,
                        mosaic.MinE, mosaic.MinN, mosaic.MaxE, mosaic.MaxN,
                        maxLinkMeters: 18.0));
                    _sceneCacheDirty = true;
                    CameralCanvas?.InvalidateVisual();
                    _onProjectUpdated?.Invoke();
                    SetProminentTrackHint(
                        $"✔ {report.Summary} Запрошен Z{mosaic.RequestedZoom}, фактически использованы тайлы до Z{mosaic.LowestUsedZoom}; пропусков {mosaic.MissingTiles}. Все результаты — отдельные кандидаты для проверки.",
                        false);
                }
            }
            catch (Exception ex)
            {
                SetProminentTrackHint($"Городская автосборка не выполнена: {ex.Message}", false);
            }
        }

        private async Task RunSatellitePixelMapAsync(double minE, double minN, double maxE, double maxN)
        {
            SetProminentTrackHint("Скачиваю тайлы максимального разрешения для выделенного участка. Масштаб окна не используется...", true);
            try
            {
                var mosaic = await SatellitePixelEvidenceEngine.DownloadMaximumResolutionMosaicAsync(
                    minE, minN, maxE, maxN, requestedZoom: 23);
                if (mosaic == null)
                    throw new InvalidOperationException("Не удалось определить тайловую область. Проверьте рамку и систему координат.");

                using (mosaic.Bitmap)
                {
                    SetProminentTrackHint($"Мозаика получена: {mosaic.LoadedTiles} тайлов, пропусков {mosaic.MissingTiles}. Строю пиксельные цветовые группы...", true);
                    var pointMap = await Task.Run(() =>
                        SatellitePixelEvidenceEngine.BuildDominantColorPointMap(mosaic.Bitmap, paletteSize: 8, contrast: 1.12, saturation: 0.88));
                    using (pointMap.Bitmap)
                    {
                        double pixelE = (mosaic.MaxE - mosaic.MinE) / pointMap.Bitmap.Width;
                        double pixelN = (mosaic.MaxN - mosaic.MinN) / pointMap.Bitmap.Height;
                        string summary =
                            $"Источник: {GeoAndRasterEngine.CurrentProvider}. Запрошен Z{mosaic.RequestedZoom}, фактически использованы тайлы до Z{mosaic.LowestUsedZoom}. " +
                            $"Пиксельная мозаика: {pointMap.Bitmap.Width} × {pointMap.Bitmap.Height}; палитра 8 цветов, контраст ×1,12, насыщенность ×0,88; шаг ≈ {pixelE:F3} × {pixelN:F3} м/пикс.; " +
                            $"загружено {mosaic.LoadedTiles}, отсутствует {mosaic.MissingTiles}. " +
                            $"Область МСК-25: E {mosaic.MinE:F2}–{mosaic.MaxE:F2}, N {mosaic.MinN:F2}–{mosaic.MaxN:F2}.";
                        var window = new SatellitePixelMapWindow(mosaic.Bitmap, pointMap.Bitmap, summary, pointMap.Groups)
                        {
                            Owner = this
                        };
                        window.ShowDialog();
                    }
                }
                SetProminentTrackHint("Пиксельная карта построена. Исходные тайлы и пиксельные группы не превращались в CAD-объекты.", false);
            }
            catch (Exception ex)
            {
                SetProminentTrackHint($"Пиксельный анализ не выполнен: {ex.Message}", false);
            }
        }

        private void BtnCamVisionUnderlay_Click(object sender, RoutedEventArgs e)
        {
            _isBrushStitchMode = false;
            _isPencilDrawingActive = false;
            _isPixelMapSelectMode = false;
            _isVisionBoxSelectMode = !_isVisionBoxSelectMode;
            _visionBoxCorner1 = null;
            _pencilCursorWorld = null;

            SetProminentTrackHint(_isVisionBoxSelectMode
                ? "РАМКА КОСМОСА — максимальная доступная детализация (до Z23): кликните [ЛКМ] 1-й угол → [ЛКМ] 2-й угол | [ПКМ / Esc] отмена"
                : "Выбор рамки космоса отменён.", _isVisionBoxSelectMode);

            CameralCanvas?.InvalidateVisual();
        }

        private void BtnCamVisionResidual_Click(object sender, RoutedEventArgs e)
        {
            if (!_lastVisionBoxBounds.HasValue)
            {
                SetProminentTrackHint("Сначала выполните этап 1: выберите рамку и получите цветовые слои растительности.", false);
                return;
            }

            var bounds = _lastVisionBoxBounds.Value;
            if (CameralVisionEngine.SurveyPoints.Count == 0)
                CameralVisionEngine.ExtractPointsFromProject(_project);

            // Используем неизменённый снимок первого прохода. Если он недоступен,
            // повторно захватываем ту же рамку из текущей чистой подложки.
            SKBitmap? residualSource = _lastVisionRaster?.Copy()
                ?? CaptureCleanUnderlayWithoutVectors(bounds.MinE, bounds.MinN, bounds.MaxE, bounds.MaxN);
            if (residualSource == null)
            {
                SetProminentTrackHint("Не удалось восстановить исходный снимок первого этапа. Повторите этап 1.", false);
                return;
            }

            PushCameralUndoState("Векторизация — этап 2: остаточные цвета");
            var res = UnderlayVisionGuideEngine.ExtractRoofsFromSatelliteZoom(
                bounds.MinE, bounds.MinN, bounds.MaxE, bounds.MaxN,
                _project,
                CameralVisionEngine.SurveyPoints,
                (eCoord, nCoord) => GeoAndRasterEngine.Msk25ToWgs84(eCoord, nCoord),
                residualSource,
                stage: UnderlayVisionGuideEngine.VectorizationStage.ResidualColors);

            residualSource.Dispose();
            _sceneCacheDirty = true;
            CameralCanvas?.InvalidateVisual();
            _onProjectUpdated?.Invoke();
            SetProminentTrackHint($"② {res.Summary} Первый этап сохранён отдельным слоем.", false);
        }

        private void BtnCamVisionPlay_Click(object sender, RoutedEventArgs e)
        {
            if (CameralVisionEngine.SurveyPoints.Count == 0)
                CameralVisionEngine.ExtractPointsFromProject(_project);

            PushCameralUndoState("Привязка геометрии к съёмочным точкам");
            int made = UnderlayVisionGuideEngine.ApplyRasterContoursToSurveyPoints(_project, CameralVisionEngine.SurveyPoints);

            _sceneCacheDirty = true;
            CameralCanvas?.InvalidateVisual();
            _onProjectUpdated?.Invoke();

            SetProminentTrackHint(made > 0
                ? $"✔ Геометрия привязана: создано полигонов {made}. Классификаторы пока не назначены. Следующий отдельный этап — [🏷 Классифицировать по точкам]."
                : "Нечего привязывать: сначала выполните векторизацию и нажмите [✔ Принять].",
                false);
        }

        private void BtnCamVisionClassify_Click(object sender, RoutedEventArgs e)
        {
            if (CameralVisionEngine.SurveyPoints.Count == 0)
                CameralVisionEngine.ExtractPointsFromProject(_project);

            PushCameralUndoState("Классификация полигонов по съёмочным точкам");
            int classified = UnderlayVisionGuideEngine.ClassifyRasterGeometryFromSurveyPoints(
                _project, CameralVisionEngine.SurveyPoints);

            _sceneCacheDirty = true;
            CameralCanvas?.InvalidateVisual();
            _onProjectUpdated?.Invoke();

            SetProminentTrackHint(classified > 0
                ? $"✔ Классификаторы переданы полигонам: {classified}. Геометрия не изменялась."
                : "Нет однозначных классификаторов рядом с ожидающими полигонами. Проверьте точки или оставьте геометрию без класса.",
                false);
        }

        private void BtnCamAcceptVision_Click(object sender, RoutedEventArgs e)
        {
            PushCameralUndoState("Принятие контуров космоса");
            int count = UnderlayVisionGuideEngine.AcceptAllGuides(_project, CameralVisionEngine.SurveyPoints);
            _sceneCacheDirty = true;
            CameralCanvas?.InvalidateVisual();
            _onProjectUpdated?.Invoke();
            SetProminentTrackHint($"✔ Принято предварительных контуров: {count}. Для следующего этапа нажмите [🔗 Привязать геометрию к точкам].", false);
        }

        private void BtnCamClearVision_Click(object sender, RoutedEventArgs e)
        {
            int removed = UnderlayVisionGuideEngine.ClearGuides(_project);
            _lastVisionRaster?.Dispose();
            _lastVisionRaster = null;
            _lastVisionBoxBounds = null;
            _sceneCacheDirty = true;
            CameralCanvas?.InvalidateVisual();
            SetProminentTrackHint($"✖ Временные контуры и маркеры '?' удалены ({removed} шт.).", false);
        }

        private SKBitmap? CaptureCleanUnderlayWithoutVectors(double minE, double minN, double maxE, double maxN)
        {
            if (CameralCanvas == null || CameralCanvas.ActualWidth < 32 || CameralCanvas.ActualHeight < 32)
                return null;

            // Захватываем только реально отображаемые растровые слои, не скриншот всей сцены:
            // спутниковую подложку текущего провайдера, включённую текстуру и видимые ортофото.
            // CAD-объекты, пикеты, подписи, маркеры и интерактивные оверлеи сюда не попадают.
            var dpi = VisualTreeHelper.GetDpi(CameralCanvas);
            int fullW = Math.Max(1, (int)Math.Ceiling(CameralCanvas.ActualWidth * dpi.DpiScaleX));
            int fullH = Math.Max(1, (int)Math.Ceiling(CameralCanvas.ActualHeight * dpi.DpiScaleY));

            var screenA = WorldToScreen(minE, maxN);
            var screenB = WorldToScreen(maxE, minN);

            int left = Math.Clamp((int)Math.Floor(Math.Min(screenA.SX, screenB.SX)), 0, fullW);
            int top = Math.Clamp((int)Math.Floor(Math.Min(screenA.SY, screenB.SY)), 0, fullH);
            int right = Math.Clamp((int)Math.Ceiling(Math.Max(screenA.SX, screenB.SX)), 0, fullW);
            int bottom = Math.Clamp((int)Math.Ceiling(Math.Max(screenA.SY, screenB.SY)), 0, fullH);
            int cropW = right - left;
            int cropH = bottom - top;

            if (cropW < 24 || cropH < 24)
                return null;

            using var fullSurface = SKSurface.Create(new SKImageInfo(fullW, fullH));
            if (fullSurface == null) return null;

            var canvas = fullSurface.Canvas;
            canvas.Clear(new SKColor(14, 17, 23));

            // 1. Спутник — ровно тот источник/провайдер, который сейчас включён в карте.
            DrawCameralSatelliteTiles(canvas, fullW, fullH);

            // 2. Та же высокодетальная текстура, которая отображается поверх спутника.
            if (ChkShowPhotoMesh?.IsChecked == true && PhotogrammetryEngine.HighResTerrainTexture != null)
            {
                var bounds = PhotogrammetryEngine.TerrainTextureBounds;
                var tl = WorldToScreen(bounds.MinE, bounds.MaxN);
                var br = WorldToScreen(bounds.MaxE, bounds.MinN);
                canvas.DrawBitmap(PhotogrammetryEngine.HighResTerrainTexture,
                    new SKRect(tl.SX, tl.SY, br.SX, br.SY));
            }

            // 3. Геопривязанные ортофотопланы — в том же порядке и с теми же границами,
            // что и в основном рендере камерального окна.
            foreach (var ortho in _project.Orthophotos.Where(o => o.IsVisible))
            {
                var bitmap = GeoAndRasterEngine.GetOrDecodeBitmap(ortho.FilePath, out _);
                if (bitmap == null) continue;

                var tl = WorldToScreen(ortho.TopLeftX, ortho.TopLeftY);
                var br = WorldToScreen(
                    ortho.TopLeftX + bitmap.Width * Math.Abs(ortho.PixelSizeX),
                    ortho.TopLeftY - bitmap.Height * Math.Abs(ortho.PixelSizeY));

                canvas.DrawBitmap(bitmap, new SKRect(tl.SX, tl.SY, br.SX, br.SY));
            }

            using var fullImage = fullSurface.Snapshot();
            using var cropSurface = SKSurface.Create(new SKImageInfo(cropW, cropH));
            if (cropSurface == null) return null;

            cropSurface.Canvas.Clear(SKColors.Transparent);
            cropSurface.Canvas.DrawImage(fullImage, -left, -top);

            using var cropImage = cropSurface.Snapshot();
            using var encoded = cropImage.Encode(SKEncodedImageFormat.Png, 100);
            return encoded == null ? null : SKBitmap.Decode(encoded.ToArray());
        }

                private void DrawBrushStitchLassoOverlay(SKCanvas canvas)
        {
            // 1. Видимая рамка выделения космоса (при выборе 2-го угла)
            if (_isVisionBoxSelectMode && _visionBoxCorner1.HasValue)
            {
                var cur = _pencilCursorWorld ?? (_cursorWorld.X, _cursorWorld.Y);
                var pA = WorldToScreen(_visionBoxCorner1.Value.X, _visionBoxCorner1.Value.Y);
                var pB = WorldToScreen(cur.X, cur.Y);

                float left = Math.Min(pA.SX, pB.SX), top = Math.Min(pA.SY, pB.SY);
                float width = Math.Abs(pB.SX - pA.SX), height = Math.Abs(pB.SY - pA.SY);

                using var fillPaint = new SKPaint { Color = new SKColor(14, 165, 233, 45), Style = SKPaintStyle.Fill };
                using var borderPaint = new SKPaint
                {
                    Color = new SKColor(14, 165, 233, 240),
                    StrokeWidth = 2.5f,
                    Style = SKPaintStyle.Stroke,
                    PathEffect = SKPathEffect.CreateDash(new[] { 8f, 4f }, 0f),
                    IsAntialias = true
                };

                canvas.DrawRect(left, top, width, height, fillPaint);
                canvas.DrawRect(left, top, width, height, borderPaint);
            }

            // 2. Оранжевые маркеры '?' в местах, где контур ушёл под деревья или требует проверки
            foreach (var q in _project.CadEntities.Where(e => e.IsVisible && e.Material == "NEEDS_REVIEW_Q" && e.Points.Count > 0))
            {
                var sq = WorldToScreen(q.Points[0].X, q.Points[0].Y);
                using var bg = new SKPaint { Color = new SKColor(245, 158, 11, 230), Style = SKPaintStyle.Fill, IsAntialias = true };
                using var ring = new SKPaint { Color = SKColors.White, StrokeWidth = 2f, Style = SKPaintStyle.Stroke, IsAntialias = true };
                using var txt = new SKPaint { Color = SKColors.Black, IsAntialias = true };
                using var qFont = new SKFont(SKTypeface.Default, 15f) { Embolden = true };

                canvas.DrawCircle(sq.SX, sq.SY, 11f, bg);
                canvas.DrawCircle(sq.SX, sq.SY, 11f, ring);
                canvas.DrawText("?", sq.SX - 4.5f, sq.SY + 5.5f, SKTextAlign.Left, qFont, txt);
            }

            // 3. Временная линия карандаша (пока не нажата ПКМ)
            if (!_isBrushStitchMode || !_isPencilDrawingActive || _guideTrajectoryWorld.Count == 0) return;

            using var path = new SKPath();
            var s0 = WorldToScreen(_guideTrajectoryWorld[0].X, _guideTrajectoryWorld[0].Y);
            path.MoveTo(s0.SX, s0.SY);

            for (int i = 1; i < _guideTrajectoryWorld.Count; i++)
            {
                var si = WorldToScreen(_guideTrajectoryWorld[i].X, _guideTrajectoryWorld[i].Y);
                path.LineTo(si.SX, si.SY);
            }

            if (_pencilCursorWorld.HasValue)
            {
                var sc = WorldToScreen(_pencilCursorWorld.Value.X, _pencilCursorWorld.Value.Y);
                path.LineTo(sc.SX, sc.SY);
            }

            using var guidePaint = new SKPaint
            {
                Color = new SKColor(52, 211, 153, 235),
                StrokeWidth = 2.5f,
                Style = SKPaintStyle.Stroke,
                PathEffect = SKPathEffect.CreateDash(new[] { 8f, 5f }, 0f),
                IsAntialias = true
            };
            canvas.DrawPath(path, guidePaint);
        }
        private static List<FieldSurveyPoint> BuildPerimeterRingInsideLasso(List<FieldSurveyPoint> pts)
        {
            var start = pts.OrderBy(p => p.Y).ThenBy(p => p.X).First();
            var hull = new List<FieldSurveyPoint> { start };
            var visited = new HashSet<FieldSurveyPoint> { start };
            var cur = start;
            double prevAngle = Math.PI;

            for (int step = 0; step < pts.Count * 2; step++)
            {
                var nearest = pts
                    .Where(p => p != cur && (!visited.Contains(p) || (p == start && hull.Count >= 3)))
                    .OrderBy(p => Math.Sqrt((p.X - cur.X) * (p.X - cur.X) + (p.Y - cur.Y) * (p.Y - cur.Y)))
                    .Take(6)
                    .ToList();

                if (nearest.Count == 0) break;

                FieldSurveyPoint? bestNext = null;
                double bestTurn = double.MaxValue;

                foreach (var cand in nearest)
                {
                    double ang = Math.Atan2(cand.Y - cur.Y, cand.X - cur.X);
                    double backAng = (prevAngle + Math.PI) % (2.0 * Math.PI);
                    double turn = (backAng - ang + 4.0 * Math.PI) % (2.0 * Math.PI);
                    if (turn < 1e-4) turn = 2.0 * Math.PI;
                    if (turn < bestTurn) { bestTurn = turn; bestNext = cand; }
                }

                if (bestNext == null || bestNext == start) break;

                prevAngle = Math.Atan2(bestNext.Y - cur.Y, bestNext.X - cur.X);
                cur = bestNext;
                hull.Add(cur);
                visited.Add(cur);
            }

            return hull;
        }
    }
}
