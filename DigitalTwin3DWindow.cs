using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using SkiaSharp.Views.WPF;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace ExpertNormCAD
{
    public enum SceneSeasonMode
    {
        SummerLowWater,
        FloodRuvv1,
        WinterIceDrift,
        LiveLoadNk100
    }

    public sealed class DigitalTwin3DWindow : Window
    {
        private readonly UnifiedProjectModel _project;
        private readonly List<SoilProfileLayer> _soils;
        private readonly List<UnifiedStructureElement> _elements;
        private readonly SKElement _canvas;
        private readonly DispatcherTimer _animTimer;
        private readonly TextBlock _txtTelemetry;
        private readonly CheckBox _chkRiprap;
        private readonly CheckBox _chkSeismic;

        private SceneSeasonMode _mode = SceneSeasonMode.FloodRuvv1;
        private double _yawDeg = 38.0;
        private double _pitchDeg = 24.0;
        private double _zoom = 1.0;
        private Point _lastMouse;
        private bool _isDragging;

        private double _waterPhase;
        private double _truckPosRatio;

        private readonly double _bridgeLenM;
        private readonly double _bridgeWidthM;
        private readonly double _riverWidthM = 6.5;
        private int _physicsTick;
        private readonly double _deckZ;
        private readonly double _bedZ;
        private readonly double _ruvv1Z;
        private readonly double _lowWaterZ;
        private readonly double _flow1Percent;

        private double _actualPeakK;
        private double _actualScourM;
        private string _physicsSummary = string.Empty;
        private readonly Dictionary<string, double> _elementKMap = new(StringComparer.OrdinalIgnoreCase);

        public DigitalTwin3DWindow(UnifiedProjectModel project)
        {
            _project = project;
            _soils = ProjectVolumeDataExtractor.ExtractSoilProfileFromProject(_project);
            _elements = ProjectVolumeDataExtractor.ExtractStructuresFromProject(_project);

            var (_, netStructures) = EngineeringNetworksAuditEngine.RunFullNetworksAndRoadAudit(_project);
            foreach (var ns in netStructures)
            {
                if (!_elements.Any(e => e.Code.Equals(ns.Code, StringComparison.OrdinalIgnoreCase)))
                    _elements.Add(ns);
            }

            var (autoRuvv, autoQ, _) = ProjectVolumeDataExtractor.ExtractHydrologyFromProject(_project);
            _ruvv1Z = autoRuvv ?? 22.84;
            _flow1Percent = autoQ ?? 120.0;
            _bedZ = 19.88;
            _lowWaterZ = _bedZ + 1.15;
            _deckZ = _ruvv1Z + 1.76;
            _bridgeWidthM = 23.15;

            var piers = _elements.Where(e => e.Kind == StructureElementType.BoredPilePier).ToList();
            _bridgeLenM = piers.Count >= 2 ? 30.0 : 24.0;

            Title = $"🌐 3D-Цифровой двойник объекта: Мост, Геология, Гидрология, Сети и Нагрузки — {_project.ProjectName}";
            Width = 1340;
            Height = 820;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = new SolidColorBrush(Color.FromRgb(11, 16, 26));
            Foreground = Brushes.White;

            var root = new DockPanel();

            var topPanel = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(18, 26, 40)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(12, 8, 12, 8)
            };

            var wrap = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };

            void AddModeBtn(string caption, SceneSeasonMode m, Color bg)
            {
                var b = new Button
                {
                    Content = caption,
                    Padding = new Thickness(11, 5, 11, 5),
                    Margin = new Thickness(0, 0, 6, 0),
                    Background = new SolidColorBrush(bg),
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.SemiBold,
                    Cursor = Cursors.Hand
                };
                b.Click += (_, _) =>
                {
                    _mode = m;
                    RecalculateTwinPhysics();
                    _canvas?.InvalidateVisual();
                };
                wrap.Children.Add(b);
            }

            AddModeBtn("☀️ Лето (Межень)", SceneSeasonMode.SummerLowWater, Color.FromRgb(5, 150, 105));
            AddModeBtn("🌊 Паводок РУВВ 1%", SceneSeasonMode.FloodRuvv1, Color.FromRgb(2, 132, 199));
            AddModeBtn("❄️ Зима / Ледоход", SceneSeasonMode.WinterIceDrift, Color.FromRgb(79, 70, 229));
            AddModeBtn("🚛 Проезд НК-100 / А14", SceneSeasonMode.LiveLoadNk100, Color.FromRgb(217, 119, 6));

            _chkRiprap = new CheckBox
            {
                Content = "Каменная наброска русла (t=1.2м)",
                IsChecked = true,
                Foreground = Brushes.LightGreen,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(10, 0, 10, 0)
            };
            _chkRiprap.Checked += (_, _) => { RecalculateTwinPhysics(); _canvas?.InvalidateVisual(); };
            _chkRiprap.Unchecked += (_, _) => { RecalculateTwinPhysics(); _canvas?.InvalidateVisual(); };
            wrap.Children.Add(_chkRiprap);

            _chkSeismic = new CheckBox
            {
                Content = $"Сейсмика {_project.SeismicIntensityPoints} б.",
                IsChecked = false,
                Foreground = Brushes.Salmon,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            _chkSeismic.Checked += (_, _) => { RecalculateTwinPhysics(); _canvas?.InvalidateVisual(); };
            _chkSeismic.Unchecked += (_, _) => { RecalculateTwinPhysics(); _canvas?.InvalidateVisual(); };
            wrap.Children.Add(_chkSeismic);

            topPanel.Child = wrap;
            DockPanel.SetDock(topPanel, Dock.Top);
            root.Children.Add(topPanel);

            var botPanel = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(18, 26, 40)),
                Padding = new Thickness(12, 6, 12, 6)
            };
            _txtTelemetry = new TextBlock
            {
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                Foreground = Brushes.LightCyan,
                Text = "Инициализация расчётной 3D-модели..."
            };
            botPanel.Child = _txtTelemetry;
            DockPanel.SetDock(botPanel, Dock.Bottom);
            root.Children.Add(botPanel);

            _canvas = new SKElement();
            _canvas.PaintSurface += Canvas_PaintSurface;
            _canvas.MouseLeftButtonDown += (_, e) =>
            {
                _isDragging = true;
                _lastMouse = e.GetPosition(_canvas);
                _canvas.CaptureMouse();
            };
            _canvas.MouseLeftButtonUp += (_, _) =>
            {
                _isDragging = false;
                _canvas.ReleaseMouseCapture();
            };
            _canvas.MouseMove += (_, e) =>
            {
                if (!_isDragging) return;
                var pos = e.GetPosition(_canvas);
                _yawDeg += (pos.X - _lastMouse.X) * 0.45;
                _pitchDeg = Math.Clamp(_pitchDeg + (pos.Y - _lastMouse.Y) * 0.35, 5.0, 82.0);
                _lastMouse = pos;
                _canvas.InvalidateVisual();
            };
            _canvas.MouseWheel += (_, e) =>
            {
                _zoom = Math.Clamp(_zoom * (e.Delta > 0 ? 1.12 : 0.88), 0.35, 3.5);
                _canvas.InvalidateVisual();
            };

            root.Children.Add(_canvas);
            Content = root;

            RecalculateTwinPhysics();

            _animTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            _animTimer.Tick += (_, _) =>
            {
                _waterPhase += 0.14;
                if (_mode == SceneSeasonMode.LiveLoadNk100)
                {
                    _truckPosRatio += 0.008;
                    if (_truckPosRatio > 1.0) _truckPosRatio = 0.0;
                    if (++_physicsTick % 12 == 0)
                        RecalculateTwinPhysics();
                }
                _canvas.InvalidateVisual();
            };
            Loaded += (_, _) => _animTimer.Start();
            Closed += (_, _) => _animTimer.Stop();
        }

        private void RecalculateTwinPhysics()
        {
            bool hasRiprap = _chkRiprap.IsChecked == true;
            double waterZ = _mode switch
            {
                SceneSeasonMode.SummerLowWater => _lowWaterZ,
                SceneSeasonMode.FloodRuvv1 => _ruvv1Z,
                SceneSeasonMode.WinterIceDrift => _lowWaterZ + 0.35,
                _ => _lowWaterZ + 0.45
            };
            double qFlow = _mode == SceneSeasonMode.FloodRuvv1 ? _flow1Percent : _flow1Percent * 0.38;

            var hydro = BridgeCalcEngine.CheckHydrologyAndPierLoads(
                waterZ, _bedZ, qFlow, _riverWidthM, 0.005, _deckZ - 0.8,
                pierWidthM: 0.8,
                iceThicknessM: _mode == SceneSeasonMode.WinterIceDrift ? 0.65 : 0.0,
                isChannelReinforcedWithRiprap: hasRiprap);
            _actualScourM = hydro.TotalScourM;
            _elementKMap.Clear();

            if (_soils.Count > 0 && _elements.Count > 0)
            {
                double nkInfluence = _mode == SceneSeasonMode.LiveLoadNk100
                    ? Math.Max(0.0, Math.Sin(_truckPosRatio * 2.0 * Math.PI))
                    : 0.0;
                double kSeis = _project.SeismicIntensityPoints >= 8 ? 0.15 : (_project.SeismicIntensityPoints == 7 ? 0.10 : 0.05);

                var simElements = _elements.Select(e => new UnifiedStructureElement
                {
                    IsIncluded = e.IsIncluded,
                    Code = e.Code,
                    Name = e.Name,
                    BoreholeId = e.BoreholeId,
                    Kind = e.Kind,
                    WidthM = e.WidthM,
                    LengthM = e.LengthM,
                    HeightM = e.HeightM,
                    BaseDepthM = e.BaseDepthM,
                    WallOrSlabThickM = e.WallOrSlabThickM,
                    RockEmbedmentM = e.RockEmbedmentM,
                    IsFixedHead = e.IsFixedHead,
                    VerticalLoad_Ton = e.VerticalLoad_Ton + (e.Kind == StructureElementType.BoredPilePier ? 42.0 * nkInfluence : 0.0),
                    Moment_TonM = e.Moment_TonM + (e.Kind == StructureElementType.BoredPilePier ? 11.5 * nkInfluence : 0.0),
                    HorizontalLoad_Ton = e.HorizontalLoad_Ton + (_chkSeismic.IsChecked == true ? e.VerticalLoad_Ton * kSeis : 0.0),
                    SurfaceLiveLoad_TPerM2 = _mode == SceneSeasonMode.LiveLoadNk100 ? 5.8 : e.SurfaceLiveLoad_TPerM2,
                    ConcreteClass = e.ConcreteClass,
                    ConcreteRb_Kpa = e.ConcreteRb_Kpa,
                    ConcreteEb_TPerM2 = e.ConcreteEb_TPerM2,
                    TotalRebarArea_Cm2 = e.TotalRebarArea_Cm2,
                    RebarArea_Cm2PerM = e.RebarArea_Cm2PerM
                }).ToList();

                foreach (var pier in simElements.Where(e => e.Kind == StructureElementType.BoredPilePier))
                    BridgeCalcEngine.ApplyHydrologyToPierElement(pier, hydro);

                try
                {
                    var summary = UnifiedSoilStructureEngine.CalculateAll(_soils, simElements);
                    _actualPeakK = summary.Rows.Count > 0 ? summary.Rows.Max(r => r.UtilizationK) : 0.0;
                    foreach (var grp in summary.Rows.GroupBy(r => r.ElementCode))
                        _elementKMap[grp.Key] = grp.Max(x => x.UtilizationK);
                    _physicsSummary = summary.Warnings.Count > 0
                        ? "⚠ " + summary.Warnings[0]
                        : $"СП 24/63/35/22: K_исп,max = {_actualPeakK:F3}";
                }
                catch (Exception ex)
                {
                    _actualPeakK = 0.0;
                    _physicsSummary = $"Требуются данные ИГЭ: {ex.Message}";
                }
            }
            else
            {
                _actualPeakK = 0.0;
                _physicsSummary = "Загрузите тома ИГИ и РО5/РО3 для расчёта K_исп";
            }
        }

        private static SKColor GetColorByK(double k, SKColor fallback)
        {
            if (k <= 0.001) return fallback;
            if (k > 1.0) return new SKColor(239, 68, 68);
            if (k >= 0.85) return new SKColor(249, 115, 22);
            return new SKColor(34, 197, 94);
        }

        private void Canvas_PaintSurface(object? sender, SKPaintSurfaceEventArgs e)
        {
            var c = e.Surface.Canvas;
            int w = e.Info.Width, h = e.Info.Height;
            c.Clear(new SKColor(11, 16, 26));

            double yaw = _yawDeg * Math.PI / 180.0;
            double pitch = _pitchDeg * Math.PI / 180.0;
            float scale = (float)(Math.Min(w, h) * 0.0155 * _zoom);

            SKPoint Iso(double x, double y, double z)
            {
                double dz = z - 20.0;
                double rx = x * Math.Cos(yaw) - y * Math.Sin(yaw);
                double ry = x * Math.Sin(yaw) + y * Math.Cos(yaw);
                float sx = (float)(w * 0.5 + rx * scale);
                float sy = (float)(h * 0.56 - (ry * Math.Sin(pitch) + dz * Math.Cos(pitch)) * scale);
                return new SKPoint(sx, sy);
            }

            void DrawQuad(SKPoint p1, SKPoint p2, SKPoint p3, SKPoint p4, SKColor fillCol, SKColor strokeCol, float strokeW = 1.0f)
            {
                using var path = new SKPath();
                path.MoveTo(p1);
                path.LineTo(p2);
                path.LineTo(p3);
                path.LineTo(p4);
                path.Close();
                using var fill = new SKPaint { Color = fillCol, Style = SKPaintStyle.Fill, IsAntialias = true };
                using var stroke = new SKPaint { Color = strokeCol, Style = SKPaintStyle.Stroke, StrokeWidth = strokeW, IsAntialias = true };
                c.DrawPath(path, fill);
                c.DrawPath(path, stroke);
            }

            double halfL = _bridgeLenM * 0.5;
            double halfW = _bridgeWidthM * 0.5;
            double boxX = halfL + 18.0;
            double boxY = halfW + 15.0;

            var layers = _soils.Count > 0
                ? _soils.GroupBy(s => s.IgeCode).Select(g => g.First()).OrderBy(s => s.TopDepthM).ToList()
                : new List<SoilProfileLayer>();

            SKColor[] soilPalette =
            {
                new(146, 114, 78, 85),
                new(113, 86, 62, 95),
                new(82, 82, 91, 110),
                new(63, 63, 70, 120)
            };

            for (int i = 0; i < layers.Count; i++)
            {
                var sl = layers[i];
                if (sl.BottomDepthM <= sl.TopDepthM) continue;
                double zTop = _bedZ - sl.TopDepthM;
                double zBot = _bedZ - sl.BottomDepthM;
                var col = soilPalette[i % soilPalette.Length];
                DrawQuad(Iso(-boxX, -boxY, zTop), Iso(boxX, -boxY, zTop), Iso(boxX, -boxY, zBot), Iso(-boxX, -boxY, zBot), col, new SKColor(148, 163, 184, 65));
                DrawQuad(Iso(boxX, -boxY, zTop), Iso(boxX, boxY, zTop), Iso(boxX, boxY, zBot), Iso(boxX, -boxY, zBot), col, new SKColor(148, 163, 184, 65));
            }

            double kChan = _elementKMap.TryGetValue("ТС-1", out double kvTs) ? kvTs : 0.0;
            var chanCol = GetColorByK(kChan, new SKColor(234, 88, 12, 180));
            double chanZTop = _deckZ - 2.0;
            double chanZBot = _deckZ - 4.0;
            DrawQuad(Iso(halfL + 3.0, -boxY, chanZTop), Iso(halfL + 10.7, -boxY, chanZTop),
                     Iso(halfL + 10.7, -boxY, chanZBot), Iso(halfL + 3.0, -boxY, chanZBot),
                     chanCol.WithAlpha(185), SKColors.Orange, 1.5f);

            double kKrb = _elementKMap.TryGetValue("НВК-КРБ", out double kvKrb) ? kvKrb : 0.0;
            var krbCol = GetColorByK(kKrb, new SKColor(6, 182, 212, 180));
            DrawQuad(Iso(-halfL - 9.0, -boxY, _deckZ - 1.4), Iso(-halfL - 4.2, -boxY, _deckZ - 1.4),
                     Iso(-halfL - 4.2, -boxY, _deckZ - 3.2), Iso(-halfL - 9.0, -boxY, _deckZ - 3.2),
                     krbCol.WithAlpha(185), SKColors.Cyan, 1.5f);

            double kFt = _elementKMap.TryGetValue("НВК-ФТ1", out double kvFt) ? kvFt : 0.0;
            using var pipePaint = new SKPaint { Color = GetColorByK(kFt, SKColors.DeepSkyBlue), StrokeWidth = 4.0f, IsAntialias = true };
            c.DrawLine(Iso(-halfL - 12.0, -boxY, _deckZ - 2.1), Iso(-halfL - 12.0, boxY, _deckZ - 2.1), pipePaint);

            using var stormPaint = new SKPaint { Color = new SKColor(56, 189, 248), StrokeWidth = 3.5f, IsAntialias = true };
            c.DrawLine(Iso(halfL + 2.0, -boxY, _deckZ - 1.5), Iso(halfL + 0.5, -halfW + 1.0, _bedZ + 0.65), stormPaint);

            if (_chkRiprap.IsChecked == true)
            {
                DrawQuad(Iso(-16.57, -halfW - 2, _bedZ + 0.15), Iso(16.57, -halfW - 2, _bedZ + 0.15),
                         Iso(16.57, halfW + 2, _bedZ + 0.15), Iso(-16.57, halfW + 2, _bedZ + 0.15),
                         new SKColor(100, 116, 139, 195), new SKColor(203, 213, 225, 170), 1.4f);
            }

            double[] pierXs = { -halfL, halfL };
            var pier1Col = GetColorByK(_elementKMap.TryGetValue("ОП-1", out double k1) ? k1 : _actualPeakK, new SKColor(34, 197, 94));
            var pier2Col = GetColorByK(_elementKMap.TryGetValue("ОП-2", out double k2) ? k2 : _actualPeakK, new SKColor(34, 197, 94));

            for (int pIdx = 0; pIdx < pierXs.Length; pIdx++)
            {
                double px = pierXs[pIdx];
                var curPileCol = pIdx == 0 ? pier1Col : pier2Col;
                for (int k = -2; k <= 1; k++)
                {
                    double py = k * (halfW * 0.45) + 1.5;
                    var pTop = Iso(px, py, _bedZ + 1.2);
                    var pBot = Iso(px, py, _bedZ - 11.5);
                    using var pilePaint = new SKPaint { Color = curPileCol, StrokeWidth = 4.8f, IsAntialias = true };
                    c.DrawLine(pTop, pBot, pilePaint);
                }

                DrawQuad(Iso(px - 1.0, -halfW, _bedZ + 1.0), Iso(px + 1.0, -halfW, _bedZ + 1.0),
                         Iso(px + 1.0, -halfW, _deckZ - 0.8), Iso(px - 1.0, -halfW, _deckZ - 0.8),
                         new SKColor(148, 163, 184, 230), new SKColor(226, 232, 240));
                DrawQuad(Iso(px - 1.0, -halfW, _deckZ - 0.8), Iso(px + 1.0, -halfW, _deckZ - 0.8),
                         Iso(px + 1.0, halfW, _deckZ - 0.8), Iso(px - 1.0, halfW, _deckZ - 0.8),
                         new SKColor(148, 163, 184, 230), new SKColor(226, 232, 240));
            }

            double waterZ = _mode switch
            {
                SceneSeasonMode.SummerLowWater => _lowWaterZ,
                SceneSeasonMode.FloodRuvv1 => _ruvv1Z,
                SceneSeasonMode.WinterIceDrift => _lowWaterZ + 0.35,
                _ => _lowWaterZ + 0.45
            };

            SKColor waterCol = _mode == SceneSeasonMode.WinterIceDrift
                ? new SKColor(186, 230, 253, 175)
                : (_mode == SceneSeasonMode.FloodRuvv1
                    ? new SKColor(14, 116, 144, 155)
                    : new SKColor(14, 165, 233, 125));

            DrawQuad(Iso(-boxX, -boxY, waterZ), Iso(boxX, -boxY, waterZ),
                     Iso(boxX, boxY, waterZ), Iso(-boxX, boxY, waterZ),
                     waterCol, new SKColor(125, 211, 252, 200), 1.5f);

            for (int wLine = -3; wLine <= 3; wLine++)
            {
                double wy = wLine * 5.0;
                double shiftX = ((_waterPhase * (_mode == SceneSeasonMode.FloodRuvv1 ? 2.4 : 1.0)) % 14.0) - 7.0;
                if (_mode == SceneSeasonMode.WinterIceDrift)
                {
                    DrawQuad(Iso(shiftX - 2.0, wy - 1.2, waterZ + 0.08), Iso(shiftX + 2.0, wy - 1.2, waterZ + 0.08),
                             Iso(shiftX + 2.0, wy + 1.2, waterZ + 0.08), Iso(shiftX - 2.0, wy + 1.2, waterZ + 0.08),
                             new SKColor(240, 249, 255, 220), SKColors.White);
                }
                else
                {
                    using var wavePaint = new SKPaint { Color = new SKColor(186, 230, 253, 180), StrokeWidth = 1.6f, IsAntialias = true };
                    c.DrawLine(Iso(shiftX - 4.0, wy, waterZ + 0.05), Iso(shiftX + 4.0, wy, waterZ + 0.05), wavePaint);
                }
            }

            DrawQuad(Iso(-boxX, -halfW, _deckZ), Iso(-halfL, -halfW, _deckZ),
                     Iso(-halfL, halfW, _deckZ), Iso(-boxX, halfW, _deckZ),
                     new SKColor(51, 65, 85, 235), new SKColor(148, 163, 184));
            DrawQuad(Iso(halfL, -halfW, _deckZ), Iso(boxX, -halfW, _deckZ),
                     Iso(boxX, halfW, _deckZ), Iso(halfL, halfW, _deckZ),
                     new SKColor(51, 65, 85, 235), new SKColor(148, 163, 184));

            double midSag = _mode == SceneSeasonMode.LiveLoadNk100 ? 0.14 * Math.Sin(_truckPosRatio * Math.PI) : 0.02;
            DrawQuad(Iso(-halfL, -halfW, _deckZ), Iso(0, -halfW, _deckZ - midSag),
                     Iso(0, halfW, _deckZ - midSag), Iso(-halfL, halfW, _deckZ),
                     new SKColor(71, 85, 105, 240), new SKColor(56, 189, 248), 1.8f);
            DrawQuad(Iso(0, -halfW, _deckZ - midSag), Iso(halfL, -halfW, _deckZ),
                     Iso(halfL, halfW, _deckZ), Iso(0, halfW, _deckZ - midSag),
                     new SKColor(71, 85, 105, 240), new SKColor(56, 189, 248), 1.8f);

            using var dashPaint = new SKPaint
            {
                Color = new SKColor(250, 204, 21),
                StrokeWidth = 2.0f,
                PathEffect = SKPathEffect.CreateDash(new float[] { 10, 8 }, 0),
                IsAntialias = true
            };
            c.DrawLine(Iso(-boxX, 0, _deckZ + 0.05), Iso(boxX, 0, _deckZ + 0.05), dashPaint);

            if (_mode == SceneSeasonMode.LiveLoadNk100)
            {
                double truckX = -boxX + _truckPosRatio * (2.0 * boxX);
                double truckZ = _deckZ + 0.1;
                DrawQuad(Iso(truckX - 3.5, -2.2, truckZ), Iso(truckX + 3.5, -2.2, truckZ),
                         Iso(truckX + 3.5, -2.2, truckZ + 2.4), Iso(truckX - 3.5, -2.2, truckZ + 2.4),
                         new SKColor(234, 88, 12, 240), SKColors.Yellow, 1.5f);
                DrawQuad(Iso(truckX - 3.5, -2.2, truckZ + 2.4), Iso(truckX + 3.5, -2.2, truckZ + 2.4),
                         Iso(truckX + 3.5, 2.2, truckZ + 2.4), Iso(truckX - 3.5, 2.2, truckZ + 2.4),
                         new SKColor(249, 115, 22, 240), SKColors.Yellow, 1.5f);
            }

            // Оси координат: компактный триплет в левом нижнем углу.
            {
                float ox = 72, oy = h - 66, len = 46f;
                SKPoint AxisDir(double ax, double ay, double az)
                {
                    var p0 = Iso(0, 0, 0);
                    var p1 = Iso(ax, ay, az);
                    float dx = p1.X - p0.X, dy = p1.Y - p0.Y;
                    float n = (float)Math.Sqrt(dx * dx + dy * dy);
                    if (n < 0.001f) n = 1f;
                    return new SKPoint(dx / n * len, dy / n * len);
                }

                void Axis(SKPoint d, SKColor col, string label)
                {
                    using var ap = new SKPaint { Color = col, StrokeWidth = 2.2f, IsAntialias = true, StrokeCap = SKStrokeCap.Round };
                    c.DrawLine(ox, oy, ox + d.X, oy + d.Y, ap);
                    using var lp = new SKPaint { Color = col, IsAntialias = true };
                    using var lf = new SKFont(SKTypeface.Default, 11f);
                    c.DrawText(label, ox + d.X * 1.16f - 3, oy + d.Y * 1.16f + 4, SKTextAlign.Left, lf, lp);
                }

                Axis(AxisDir(1, 0, 0), new SKColor(239, 68, 68), "X");
                Axis(AxisDir(0, 1, 0), new SKColor(34, 197, 94), "Y");
                Axis(AxisDir(0, 0, 1), new SKColor(59, 130, 246), "Z");
            }

            // Легенда коэффициента использования K_исп.
            {
                float lx = w - 214, ly = 48, lw = 14, lh = 132;
                for (int i = 0; i < 60; i++)
                {
                    double k = (1.0 - i / 59.0) * 1.1;
                    var col = k > 1.0 ? new SKColor(239, 68, 68)
                        : (k > 0.85 ? new SKColor(249, 115, 22) : new SKColor(34, 197, 94));
                    using var seg = new SKPaint { Color = col, Style = SKPaintStyle.Fill, IsAntialias = false };
                    c.DrawRect(lx, ly + i * lh / 60f, lw, lh / 60f + 1f, seg);
                }
                using var frame = new SKPaint
                {
                    Color = new SKColor(148, 163, 184, 200),
                    StrokeWidth = 1f,
                    Style = SKPaintStyle.Stroke,
                    IsAntialias = true
                };
                c.DrawRect(lx, ly, lw, lh, frame);
                using var lf2 = new SKFont(SKTypeface.Default, 10.5f);
                using var lp2 = new SKPaint { Color = SKColors.White, IsAntialias = true };
                using var lpDim = new SKPaint { Color = new SKColor(148, 163, 184), IsAntialias = true };
                c.DrawText("K_исп (СП 24/63/35)", lx - 42, ly - 8, SKTextAlign.Left, lf2, lp2);
                c.DrawText("1.00", lx + lw + 6, ly + 9, SKTextAlign.Left, lf2, lp2);
                c.DrawText("0.85", lx + lw + 6, ly + lh * 0.16f, SKTextAlign.Left, lf2, lpDim);
                c.DrawText("0", lx + lw + 6, ly + lh, SKTextAlign.Left, lf2, lpDim);
                c.DrawText("зелёный — запас", lx - 42, ly + lh + 16, SKTextAlign.Left, lf2, lpDim);
                c.DrawText("оранжевый — грань", lx - 42, ly + lh + 30, SKTextAlign.Left, lf2, lpDim);
                c.DrawText("красный — превышение", lx - 42, ly + lh + 44, SKTextAlign.Left, lf2, lpDim);
            }

            using var font = new SKFont(SKTypeface.Default, 11.5f);
            using var whiteTxt = new SKPaint { Color = SKColors.White, IsAntialias = true };
            c.DrawText("Слои 3D-сцены: БНС моста | Ж/б канал теплосети ТС-1 | Короб 3×Ø1220 | Футляры Ø530 | Выпуск ливневки DN400",
                14, 20, SKTextAlign.Left, font, whiteTxt);

            double clearance = (_deckZ - 0.8) - waterZ;
            string seasonTitle = _mode switch
            {
                SceneSeasonMode.SummerLowWater => "ЛЕТО (Межень)",
                SceneSeasonMode.FloodRuvv1 => "ПАВОДОК РУВВ 1%",
                SceneSeasonMode.WinterIceDrift => "ЗИМА / ЛЕДОХОД",
                _ => "НАГРУЗКА НК-100 / А14"
            };
            _txtTelemetry.Text = $"Режим: {seasonTitle} | Вода: {waterZ:F2} м | Габарит: {clearance:F2} м | " +
                                 $"Размыв: {_actualScourM:F2} м | {_physicsSummary}";
        }
    }
}
