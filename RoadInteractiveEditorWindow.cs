using ExpertNormCAD.Core;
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

namespace ExpertNormCAD
{
    public sealed class RoadInteractiveEditorWindow : Window
    {
        private readonly UnifiedProjectModel _project;
        private readonly Func<double, double, double> _terrainZ;
        private readonly double _roadWidth;
        private readonly Action<List<(double E, double N, double Z)>, List<double>> _onApply;

        private readonly List<(double E, double N)> _controlPts = new();
        private readonly List<double> _designControlZ = new();
        private readonly List<(double E, double N, double Z, double DesignZ, double Station)> _sampled = new();

        private readonly SKElement _planCanvas = new();
        private readonly SKElement _profCanvas = new();
        private readonly TextBlock _statsText = new();

        private int _dragPlanIdx = -1;
        private int _dragProfIdx = -1;
        private double _cutM3, _fillM3, _maxGrade;

        private double _planMidE, _planMidN, _planScale = 1.0;
        private float _planPanX, _planPanY;
        private bool _isPanningPlan;
        private Point _panStart;

        public RoadInteractiveEditorWindow(
            UnifiedProjectModel project,
            IReadOnlyList<(double E, double N, double Z)> initialPoints,
            IReadOnlyList<double> initialDesignZ,
            double roadWidth,
            Func<double, double, double> terrainZ,
            Action<List<(double E, double N, double Z)>, List<double>> onApply)
        {
            _project = project;
            _roadWidth = roadWidth;
            _terrainZ = terrainZ;
            _onApply = onApply;

            Title = "✏️ Интерактивный редактор трассы, профиля и проектируемого рельефа";
            Width = 1280;
            Height = 820;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Background = new SolidColorBrush(Color.FromRgb(15, 23, 42));

            // Берём опорные вершины трассы (шаг ~40–60 м), чтобы удобно двигать мышью
            int step = Math.Max(1, initialPoints.Count / 10);
            for (int i = 0; i < initialPoints.Count; i += step)
            {
                _controlPts.Add((initialPoints[i].E, initialPoints[i].N));
                _designControlZ.Add(i < initialDesignZ.Count ? initialDesignZ[i] : initialPoints[i].Z);
            }
            if (initialPoints.Count > 1 && (_controlPts.Count == 0 || _controlPts[^1] != (initialPoints[^1].E, initialPoints[^1].N)))
            {
                _controlPts.Add((initialPoints[^1].E, initialPoints[^1].N));
                _designControlZ.Add(initialDesignZ.Count == initialPoints.Count ? initialDesignZ[^1] : initialPoints[^1].Z);
            }

            BuildLayout();
            RecalculateProfile();
        }

        private void BuildLayout()
        {
            var root = new DockPanel { Margin = new Thickness(10) };

            var topBar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            _statsText.Foreground = Brushes.White;
            _statsText.FontSize = 12.5;
            _statsText.VerticalAlignment = VerticalAlignment.Center;
            topBar.Children.Add(_statsText);

            var btnApply = new Button
            {
                Content = "✅ Применить в чертёж",
                Padding = new Thickness(14, 6, 14, 6),
                Background = new SolidColorBrush(Color.FromRgb(16, 185, 129)),
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            btnApply.Click += (_, _) =>
            {
                var outPts = _sampled.Select(s => (s.E, s.N, s.Z)).ToList();
                var outDz = _sampled.Select(s => s.DesignZ).ToList();
                _onApply(outPts, outDz);
                Close();
            };
            DockPanel.SetDock(btnApply, Dock.Right);
            topBar.Children.Add(btnApply);

            DockPanel.SetDock(topBar, Dock.Top);
            root.Children.Add(topBar);

            var help = new TextBlock
            {
                Text = "План трассы (верхнее окно):\n• Перетащите синий узел мышью — изменить положение угла поворота трассы в МСК-25.\n• Двойной клик по линии — добавить новую вершину поворота; правый клик по узлу — удалить вершину.\n• Колесо мыши — масштаб, зажатая кнопка — перемещение по плану.\n\nПродольный профиль (нижнее окно):\n• Перетащите жёлтую точку вверх или вниз — задать проектную отметку дороги и отрегулировать объёмы выемки (красная зона) и отсыпки грунта (зелёная зона).\n• Нажмите «✅ Применить в чертёж», чтобы обновить полотно, откосы, ливнёвку, освещение и смету.",
                Foreground = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8)
            };
            DockPanel.SetDock(help, Dock.Top);
            root.Children.Add(help);

            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.15, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.0, GridUnitType.Star) });

            _planCanvas.PaintSurface += PlanCanvas_PaintSurface;
            _planCanvas.MouseLeftButtonDown += PlanCanvas_MouseDown;
            _planCanvas.MouseMove += PlanCanvas_MouseMove;
            _planCanvas.MouseLeftButtonUp += PlanCanvas_MouseUp;
            _planCanvas.MouseRightButtonDown += PlanCanvas_RightDown;
            _planCanvas.MouseWheel += PlanCanvas_MouseWheel;
            Grid.SetRow(_planCanvas, 0);
            grid.Children.Add(_planCanvas);

            _profCanvas.PaintSurface += ProfCanvas_PaintSurface;
            _profCanvas.MouseLeftButtonDown += ProfCanvas_MouseDown;
            _profCanvas.MouseMove += ProfCanvas_MouseMove;
            _profCanvas.MouseLeftButtonUp += ProfCanvas_MouseUp;
            Grid.SetRow(_profCanvas, 2);
            grid.Children.Add(_profCanvas);

            root.Children.Add(grid);
            Content = root;
        }

        private void RecalculateProfile()
        {
            _sampled.Clear();
            if (_controlPts.Count < 2) return;

            double totalSt = 0;
            for (int i = 0; i < _controlPts.Count - 1; i++)
            {
                var a = _controlPts[i];
                var b = _controlPts[i + 1];
                double za = _designControlZ[i];
                double zb = _designControlZ[i + 1];
                double segLen = Math.Sqrt(Math.Pow(b.E - a.E, 2) + Math.Pow(b.N - a.N, 2));
                int steps = Math.Max(2, (int)Math.Ceiling(segLen / 10.0));
                for (int k = (i == 0 ? 0 : 1); k <= steps; k++)
                {
                    double t = (double)k / steps;
                    double e = a.E + (b.E - a.E) * t;
                    double n = a.N + (b.N - a.N) * t;
                    double st = totalSt + segLen * t;
                    double gz = _terrainZ(e, n);
                    double dz = za + (zb - za) * t;
                    _sampled.Add((e, n, gz, dz, st));
                }
                totalSt += segLen;
            }

            _cutM3 = 0; _fillM3 = 0; _maxGrade = 0;
            for (int i = 1; i < _sampled.Count; i++)
            {
                double ds = _sampled[i].Station - _sampled[i - 1].Station;
                if (ds < 0.2) continue;
                double grade = Math.Abs(_sampled[i].DesignZ - _sampled[i - 1].DesignZ) / ds * 1000.0;
                if (grade > _maxGrade) _maxGrade = grade;
                double avgDh = ((_sampled[i - 1].DesignZ - _sampled[i - 1].Z) + (_sampled[i].DesignZ - _sampled[i].Z)) * 0.5;
                if (avgDh >= 0) _fillM3 += avgDh * _roadWidth * ds;
                else _cutM3 += -avgDh * _roadWidth * ds;
            }

            _statsText.Text = $"Длина: {totalSt:N0} м  |  Макс. уклон: {_maxGrade:F1}‰  |  Выемка: {_cutM3:N0} м³  |  Отсыпка (насыпь): {_fillM3:N0} м³";
            _planCanvas.InvalidateVisual();
            _profCanvas.InvalidateVisual();
        }
        private SKPoint ToPlanScr(double e, double n, int w, int h) =>
            new((float)((e - _planMidE) * _planScale + w * 0.5 + _planPanX),
                (float)(h * 0.5 - (n - _planMidN) * _planScale + _planPanY));

        private void PlanCanvas_PaintSurface(object? sender, SKPaintSurfaceEventArgs e)
        {
            var canvas = e.Surface.Canvas;
            int w = e.Info.Width, h = e.Info.Height;
            canvas.Clear(new SKColor(11, 18, 32));
            if (_controlPts.Count < 2) return;

            if (_planMidE == 0 && _planMidN == 0)
            {
                double minE = _controlPts.Min(p => p.E), maxE = _controlPts.Max(p => p.E);
                double minN = _controlPts.Min(p => p.N), maxN = _controlPts.Max(p => p.N);
                _planMidE = (minE + maxE) * 0.5;
                _planMidN = (minN + maxN) * 0.5;
                _planScale = Math.Clamp(Math.Min((w - 100) / Math.Max(20, maxE - minE), (h - 100) / Math.Max(20, maxN - minN)), 0.1, 25);
            }

            using var bgPaint = new SKPaint { Color = new SKColor(100, 116, 139, 55), StrokeWidth = 1f, Style = SKPaintStyle.Stroke };
            foreach (var ent in _project.CadEntities)
            {
                if ((ent.LayerName != null && ent.LayerName.StartsWith("ПР_")) || ent.Points.Count < 2) continue;
                using var pth = new SKPath();
                for (int i = 0; i < ent.Points.Count; i++)
                {
                    var sp = ToPlanScr(ent.Points[i].X, ent.Points[i].Y, w, h);
                    if (i == 0) pth.MoveTo(sp); else pth.LineTo(sp);
                }
                canvas.DrawPath(pth, bgPaint);
            }

            using var roadPaint = new SKPaint { Color = new SKColor(71, 85, 105, 220), StrokeWidth = Math.Max(4f, (float)(_roadWidth * _planScale)), Style = SKPaintStyle.Stroke, IsAntialias = true };
            using var axisPaint = new SKPaint { Color = new SKColor(253, 224, 71), StrokeWidth = 2f, Style = SKPaintStyle.Stroke, PathEffect = SKPathEffect.CreateDash(new[] { 8f, 5f }, 0) };
            using var roadPath = new SKPath();
            for (int i = 0; i < _sampled.Count; i++)
            {
                var sp = ToPlanScr(_sampled[i].E, _sampled[i].N, w, h);
                if (i == 0) roadPath.MoveTo(sp); else roadPath.LineTo(sp);
            }
            canvas.DrawPath(roadPath, roadPaint);
            canvas.DrawPath(roadPath, axisPaint);

            using var font = new SKFont(SKTypeface.Default, 10f);
            using var lblPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
            double nextPk = 0;
            for (int i = 1; i < _sampled.Count; i++)
            {
                var p0 = ToPlanScr(_sampled[i - 1].E, _sampled[i - 1].N, w, h);
                var p1 = ToPlanScr(_sampled[i].E, _sampled[i].N, w, h);
                double dh = _sampled[i].DesignZ - _sampled[i].Z;
                if (Math.Abs(dh) > 0.25)
                {
                    float dx = p1.X - p0.X, dy = p1.Y - p0.Y, len = (float)Math.Sqrt(dx * dx + dy * dy);
                    if (len > 3f)
                    {
                        float nx = -dy / len, ny = dx / len;
                        float halfW = Math.Max(3f, (float)(_roadWidth * 0.5 * _planScale));
                        using var tickP = new SKPaint { Color = dh >= 0 ? new SKColor(52, 211, 153) : new SKColor(248, 113, 113), StrokeWidth = 1.4f };
                        canvas.DrawLine(p1.X + nx * halfW, p1.Y + ny * halfW, p1.X + nx * (halfW + 6f), p1.Y + ny * (halfW + 6f), tickP);
                        canvas.DrawLine(p1.X - nx * halfW, p1.Y - ny * halfW, p1.X - nx * (halfW + 6f), p1.Y - ny * (halfW + 6f), tickP);
                    }
                }
                if (_sampled[i].Station >= nextPk)
                {
                    nextPk += 50;
                    canvas.DrawText($"ПК{Math.Floor(_sampled[i].Station / 100):F0}+{_sampled[i].Station % 100:F0} (З:{_sampled[i].Z:F1} / Пр:{_sampled[i].DesignZ:F1})",
                        p1.X + 8, p1.Y - 4, SKTextAlign.Left, font, lblPaint);
                }
            }

            using var nodeFill = new SKPaint { Color = new SKColor(56, 189, 248), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var nodeRim = new SKPaint { Color = SKColors.White, StrokeWidth = 1.5f, Style = SKPaintStyle.Stroke };
            for (int i = 0; i < _controlPts.Count; i++)
            {
                var sp = ToPlanScr(_controlPts[i].E, _controlPts[i].N, w, h);
                canvas.DrawCircle(sp, 6.5f, nodeFill);
                canvas.DrawCircle(sp, 6.5f, nodeRim);
            }

            canvas.DrawText("ПЛАН ТРАССЫ: тяните синие узлы мышью | 2×клик по линии — добавить узел | ПКМ по узлу — удалить", 12, 18, SKTextAlign.Left, font, lblPaint);
        }

        private float _profLeft = 48f, _profRight, _profTop = 26f, _profBottom;
        private double _profTotalSt = 1.0, _profZMin, _profZMax;

        private void ProfCanvas_PaintSurface(object? sender, SKPaintSurfaceEventArgs e)
        {
            var canvas = e.Surface.Canvas;
            int w = e.Info.Width, h = e.Info.Height;
            canvas.Clear(new SKColor(16, 20, 27));
            if (_sampled.Count < 2) return;

            _profRight = w - 24f;
            _profBottom = h - 26f;
            _profTotalSt = Math.Max(1.0, _sampled[^1].Station);
            _profZMin = Math.Min(_sampled.Min(s => s.Z), _sampled.Min(s => s.DesignZ)) - 0.8;
            _profZMax = Math.Max(_sampled.Max(s => s.Z), _sampled.Max(s => s.DesignZ)) + 0.8;

            float PX(double st) => (float)(_profLeft + (_profRight - _profLeft) * (st / _profTotalSt));
            float PY(double z) => (float)(_profBottom - (_profBottom - _profTop) * ((z - _profZMin) / Math.Max(0.5, _profZMax - _profZMin)));

            using var cutFill = new SKPaint { Color = new SKColor(239, 68, 68, 95), Style = SKPaintStyle.Fill };
            using var fillFill = new SKPaint { Color = new SKColor(16, 185, 129, 95), Style = SKPaintStyle.Fill };
            for (int i = 1; i < _sampled.Count; i++)
            {
                using var q = new SKPath();
                q.MoveTo(PX(_sampled[i - 1].Station), PY(_sampled[i - 1].Z));
                q.LineTo(PX(_sampled[i].Station), PY(_sampled[i].Z));
                q.LineTo(PX(_sampled[i].Station), PY(_sampled[i].DesignZ));
                q.LineTo(PX(_sampled[i - 1].Station), PY(_sampled[i - 1].DesignZ));
                q.Close();
                bool isFill = (_sampled[i - 1].DesignZ + _sampled[i].DesignZ) >= (_sampled[i - 1].Z + _sampled[i].Z);
                canvas.DrawPath(q, isFill ? fillFill : cutFill);
            }

            using var gPath = new SKPath();
            using var dPath = new SKPath();
            for (int i = 0; i < _sampled.Count; i++)
            {
                float x = PX(_sampled[i].Station);
                if (i == 0) { gPath.MoveTo(x, PY(_sampled[i].Z)); dPath.MoveTo(x, PY(_sampled[i].DesignZ)); }
                else { gPath.LineTo(x, PY(_sampled[i].Z)); dPath.LineTo(x, PY(_sampled[i].DesignZ)); }
            }
            using var gPaint = new SKPaint { Color = new SKColor(74, 222, 128), StrokeWidth = 2f, Style = SKPaintStyle.Stroke, IsAntialias = true };
            using var dPaint = new SKPaint { Color = new SKColor(248, 113, 113), StrokeWidth = 2.6f, Style = SKPaintStyle.Stroke, IsAntialias = true };
            canvas.DrawPath(gPath, gPaint);
            canvas.DrawPath(dPath, dPaint);

            using var nodeFill = new SKPaint { Color = new SKColor(251, 191, 36), Style = SKPaintStyle.Fill, IsAntialias = true };
            double stAcc = 0;
            for (int i = 0; i < _controlPts.Count; i++)
            {
                if (i > 0) stAcc += Math.Sqrt(Math.Pow(_controlPts[i].E - _controlPts[i - 1].E, 2) + Math.Pow(_controlPts[i].N - _controlPts[i - 1].N, 2));
                canvas.DrawCircle(PX(stAcc), PY(_designControlZ[i]), 6.5f, nodeFill);
            }

            using var font = new SKFont(SKTypeface.Default, 10.5f);
            using var txt = new SKPaint { Color = SKColors.White, IsAntialias = true };
            canvas.DrawText("ПРОДОЛЬНЫЙ ПРОФИЛЬ И РЕЛЬЕФ: тяните жёлтые точки вверх/вниз для регулировки Выемки (красн.) и Отсыпки (зел.)", 12, 16, SKTextAlign.Left, font, txt);
        }

        private void PlanCanvas_MouseDown(object sender, MouseButtonEventArgs e)
        {
            var pos = e.GetPosition(_planCanvas);
            int w = (int)_planCanvas.ActualWidth, h = (int)_planCanvas.ActualHeight;
            for (int i = 0; i < _controlPts.Count; i++)
            {
                var sp = ToPlanScr(_controlPts[i].E, _controlPts[i].N, w, h);
                if (Math.Sqrt(Math.Pow(pos.X - sp.X, 2) + Math.Pow(pos.Y - sp.Y, 2)) <= 11)
                {
                    _dragPlanIdx = i;
                    _planCanvas.CaptureMouse();
                    return;
                }
            }
            if (e.ClickCount == 2 && _controlPts.Count >= 2)
            {
                double we = _planMidE + (pos.X - w * 0.5 - _planPanX) / _planScale;
                double wn = _planMidN - (pos.Y - h * 0.5 - _planPanY) / _planScale;
                _controlPts.Insert(_controlPts.Count - 1, (we, wn));
                _designControlZ.Insert(_designControlZ.Count - 1, _terrainZ(we, wn));
                RecalculateProfile();
                return;
            }
            _isPanningPlan = true;
            _panStart = pos;
            _planCanvas.CaptureMouse();
        }

        private void PlanCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            var pos = e.GetPosition(_planCanvas);
            if (_dragPlanIdx >= 0)
            {
                double we = _planMidE + (pos.X - _planCanvas.ActualWidth * 0.5 - _planPanX) / _planScale;
                double wn = _planMidN - (pos.Y - _planCanvas.ActualHeight * 0.5 - _planPanY) / _planScale;
                _controlPts[_dragPlanIdx] = (we, wn);
                RecalculateProfile();
            }
            else if (_isPanningPlan)
            {
                _planPanX += (float)(pos.X - _panStart.X);
                _planPanY += (float)(pos.Y - _panStart.Y);
                _panStart = pos;
                _planCanvas.InvalidateVisual();
            }
        }

        private void PlanCanvas_MouseUp(object sender, MouseButtonEventArgs e)
        {
            _dragPlanIdx = -1;
            _isPanningPlan = false;
            _planCanvas.ReleaseMouseCapture();
        }

        private void PlanCanvas_RightDown(object sender, MouseButtonEventArgs e)
        {
            if (_controlPts.Count <= 2) return;
            var pos = e.GetPosition(_planCanvas);
            int w = (int)_planCanvas.ActualWidth, h = (int)_planCanvas.ActualHeight;
            for (int i = 1; i < _controlPts.Count - 1; i++)
            {
                var sp = ToPlanScr(_controlPts[i].E, _controlPts[i].N, w, h);
                if (Math.Sqrt(Math.Pow(pos.X - sp.X, 2) + Math.Pow(pos.Y - sp.Y, 2)) <= 11)
                {
                    _controlPts.RemoveAt(i);
                    _designControlZ.RemoveAt(i);
                    RecalculateProfile();
                    return;
                }
            }
        }

        private void PlanCanvas_MouseWheel(object sender, MouseWheelEventArgs e)
        {
            _planScale = Math.Clamp(_planScale * (e.Delta > 0 ? 1.15 : 0.87), 0.05, 60);
            _planCanvas.InvalidateVisual();
        }

        private void ProfCanvas_MouseDown(object sender, MouseButtonEventArgs e)
        {
            var pos = e.GetPosition(_profCanvas);
            double stAcc = 0;
            for (int i = 0; i < _controlPts.Count; i++)
            {
                if (i > 0) stAcc += Math.Sqrt(Math.Pow(_controlPts[i].E - _controlPts[i - 1].E, 2) + Math.Pow(_controlPts[i].N - _controlPts[i - 1].N, 2));
                float px = (float)(_profLeft + (_profRight - _profLeft) * (stAcc / _profTotalSt));
                float py = (float)(_profBottom - (_profBottom - _profTop) * ((_designControlZ[i] - _profZMin) / Math.Max(0.5, _profZMax - _profZMin)));
                if (Math.Sqrt(Math.Pow(pos.X - px, 2) + Math.Pow(pos.Y - py, 2)) <= 12)
                {
                    _dragProfIdx = i;
                    _profCanvas.CaptureMouse();
                    return;
                }
            }
        }

        private void ProfCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            if (_dragProfIdx < 0) return;
            var pos = e.GetPosition(_profCanvas);
            double ratio = Math.Clamp((_profBottom - pos.Y) / Math.Max(10, _profBottom - _profTop), 0.0, 1.0);
            _designControlZ[_dragProfIdx] = _profZMin + ratio * (_profZMax - _profZMin);
            RecalculateProfile();
        }

        private void ProfCanvas_MouseUp(object sender, MouseButtonEventArgs e)
        {
            _dragProfIdx = -1;
            _profCanvas.ReleaseMouseCapture();
        }
    }
}

