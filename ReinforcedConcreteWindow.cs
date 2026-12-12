using ExpertNormCAD.Core;
using ExpertNormCAD.Engines;
using Microsoft.Win32;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using SkiaSharp.Views.WPF;
using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ExpertNormCAD
{
    public sealed class ReinforcedConcreteWindow : Window
    {
        private readonly UnifiedProjectModel _project;
        private readonly ListBox _lstCalcTypes;
        private readonly SKElement _sketchCanvas;
        private readonly TextBox _txtFormulas;
        private readonly TextBlock _txtStatusBanner;

        private readonly TextBox _tbMark;
        private readonly ComboBox _cmbConcrete;
        private readonly ComboBox _cmbRebar;
        private readonly ComboBox _cmbStirrup;
        private readonly TextBox _tbWidthB;
        private readonly TextBox _tbHeightH;
        private readonly TextBox _tbBf;
        private readonly TextBox _tbHf;
        private readonly TextBox _tbCoverA;
        private readonly TextBox _tbLengthL0;
        private readonly TextBox _tbAs;
        private readonly TextBox _tbAsPrime;
        private readonly TextBox _tbRebarDiam;
        private readonly TextBox _tbStirrupDiam;
        private readonly TextBox _tbStirrupStep;
        private readonly TextBox _tbMomentM;
        private readonly TextBox _tbAxialN;
        private readonly TextBox _tbShearQ;
        private readonly TextBox _tbPrestress;
        private readonly TextBox _tbLimitCrack;

        private RcCalcInput _currentInput = new();
        private RcCalcResult? _lastResult;

        public ReinforcedConcreteWindow(UnifiedProjectModel project)
        {
            _project = project;
            Title = $"🧱 Конструктивные расчёты ЖБК (СП 63.13330.2018) — {_project.ProjectName}";
            Width = 1280;
            Height = 780;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = new SolidColorBrush(Color.FromRgb(20, 24, 31));
            Foreground = Brushes.White;

            var root = new Grid { Margin = new Thickness(12) };
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(340) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var leftDock = new DockPanel();
            var leftTitle = new TextBlock
            {
                Text = "19 ВИДОВ РАСЧЁТА ПО СП 63.13330",
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.LightSkyBlue,
                Margin = new Thickness(0, 0, 0, 8)
            };
            DockPanel.SetDock(leftTitle, Dock.Top);
            leftDock.Children.Add(leftTitle);

            _lstCalcTypes = new ListBox
            {
                ItemsSource = ReinforcedConcreteCalcEngine.AllDescriptors,
                DisplayMemberPath = "DisplayTitle",
                Background = new SolidColorBrush(Color.FromRgb(28, 34, 46)),
                Foreground = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(55, 65, 81)),
                FontSize = 12.5,
                Padding = new Thickness(4)
            };
            _lstCalcTypes.SelectionChanged += (_, _) => OnCalcTypeChanged();
            leftDock.Children.Add(_lstCalcTypes);

            Grid.SetColumn(leftDock, 0);
            root.Children.Add(leftDock);

            var rightGrid = new Grid();
            rightGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            rightGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.15, GridUnitType.Star) });
            rightGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            rightGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.0, GridUnitType.Star) });
            rightGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var headerBar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            _txtStatusBanner = new TextBlock
            {
                Text = "Выберите вид расчёта слева и нажмите «Рассчитать»",
                FontSize = 14,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.LightGreen,
                VerticalAlignment = VerticalAlignment.Center
            };

            var btnCalc = MakeButton("🧮 Рассчитать", Brushes.SeaGreen);
            btnCalc.Click += (_, _) => RunCalculation();

            var btnDocx = MakeButton("📄 Записка Word (.docx)", Brushes.RoyalBlue);
            btnDocx.Click += (_, _) => ExportWordReport();

            var btnBtns = new StackPanel { Orientation = Orientation.Horizontal };
            btnBtns.Children.Add(btnCalc);
            btnBtns.Children.Add(btnDocx);
            DockPanel.SetDock(btnBtns, Dock.Right);

            headerBar.Children.Add(btnBtns);
            headerBar.Children.Add(_txtStatusBanner);
            Grid.SetRow(headerBar, 0);
            rightGrid.Children.Add(headerBar);

            var midSplit = new Grid();
            midSplit.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.35, GridUnitType.Star) });
            midSplit.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            midSplit.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.85, GridUnitType.Star) });

            var scrollParams = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            var paramsWrap = new WrapPanel();

            _tbMark = AddField(paramsWrap, "Марка элемента:", "БМ-1 / БНС-1", 150);
            _cmbConcrete = AddCombo(paramsWrap, "Бетон:", new[] { "В15", "В20", "В25", "В30", "В35", "В40", "В45", "В50" }, "В25", 80);
            _cmbRebar = AddCombo(paramsWrap, "Арматура:", new[] { "А240", "А400", "А500", "В500", "А600", "А800", "К1400" }, "А500", 85);
            _cmbStirrup = AddCombo(paramsWrap, "Хомуты:", new[] { "А240", "А400", "А500", "В500" }, "А240", 80);

            _tbWidthB = AddField(paramsWrap, "Ширина b / D, мм:", "300", 85);
            _tbHeightH = AddField(paramsWrap, "Высота h / d_вн, мм:", "600", 85);
            _tbBf = AddField(paramsWrap, "Полка тавра b'f, мм:", "800", 85);
            _tbHf = AddField(paramsWrap, "Толщина полки h'f, мм:", "120", 85);
            _tbCoverA = AddField(paramsWrap, "Защит. слой a, мм:", "40", 75);
            _tbLengthL0 = AddField(paramsWrap, "Расч. длина l0, мм:", "4500", 85);

            _tbAs = AddField(paramsWrap, "Площадь As, см²:", "12.56", 85);
            _tbAsPrime = AddField(paramsWrap, "Площадь A's, см²:", "4.02", 85);
            _tbRebarDiam = AddField(paramsWrap, "Ø стержней, мм:", "20", 75);
            _tbStirrupDiam = AddField(paramsWrap, "Ø хомутов, мм:", "8", 75);
            _tbStirrupStep = AddField(paramsWrap, "Шаг хомутов sw, мм:", "150", 80);

            _tbMomentM = AddField(paramsWrap, "Момент M, кН·м:", "185", 85);
            _tbAxialN = AddField(paramsWrap, "Сила N (+сж/-раст), кН:", "450", 90);
            _tbShearQ = AddField(paramsWrap, "Попереч. сила Q, кН:", "140", 85);
            _tbPrestress = AddField(paramsWrap, "Преднапр. σ_sp, МПа:", "650", 85);
            _tbLimitCrack = AddField(paramsWrap, "Допуск a_crc, мм:", "0.30", 80);

            scrollParams.Content = paramsWrap;
            Grid.SetColumn(scrollParams, 0);
            midSplit.Children.Add(scrollParams);

            var sketchBorder = new Border
            {
                BorderBrush = new SolidColorBrush(Color.FromRgb(55, 65, 81)),
                BorderThickness = new Thickness(1),
                Background = new SolidColorBrush(Color.FromRgb(15, 19, 26))
            };
            _sketchCanvas = new SKElement();
            _sketchCanvas.PaintSurface += SketchCanvas_PaintSurface;
            sketchBorder.Child = _sketchCanvas;
            Grid.SetColumn(sketchBorder, 2);
            midSplit.Children.Add(sketchBorder);

            Grid.SetRow(midSplit, 1);
            rightGrid.Children.Add(midSplit);

            var fTitle = new TextBlock
            {
                Text = "ПОШАГОВЫЙ ВЫВОД ПРОМЕЖУТОЧНЫХ ФОРМУЛ И ПРОВЕРОК ПО СП 63.13330.2018",
                Foreground = Brushes.Gold,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 8, 0, 4)
            };
            Grid.SetRow(fTitle, 2);
            rightGrid.Children.Add(fTitle);

            _txtFormulas = new TextBox
            {
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12.5,
                Background = new SolidColorBrush(Color.FromRgb(15, 19, 26)),
                Foreground = Brushes.LightCyan,
                Padding = new Thickness(10),
                BorderBrush = new SolidColorBrush(Color.FromRgb(55, 65, 81))
            };
            Grid.SetRow(_txtFormulas, 3);
            rightGrid.Children.Add(_txtFormulas);

            Grid.SetColumn(rightGrid, 2);
            root.Children.Add(rightGrid);

            Content = root;
            _lstCalcTypes.SelectedIndex = 5;
        }

        private void OnCalcTypeChanged()
        {
            if (_lstCalcTypes.SelectedItem is not RcCalcDescriptor desc) return;
            if (desc.Type is RcCalcType.EccentricCompressionCircle or RcCalcType.CrackWidthNormalCircle)
            {
                if (ParseDouble(_tbWidthB.Text, 300) < 500)
                {
                    _tbWidthB.Text = "800";
                    _tbAs.Text = "60.8";
                    _tbMomentM.Text = "365";
                    _tbAxialN.Text = "1540";
                }
            }
            else if (desc.Type == RcCalcType.EccentricCompressionRing)
            {
                _tbWidthB.Text = "800";
                _tbHeightH.Text = "500";
            }
            RunCalculation();
        }

        private RcCalcInput ReadInputFromUi()
        {
            var desc = (_lstCalcTypes.SelectedItem as RcCalcDescriptor) ?? ReinforcedConcreteCalcEngine.AllDescriptors[5];
            return new RcCalcInput
            {
                CalcType = desc.Type,
                ElementMark = _tbMark.Text.Trim(),
                ConcreteClass = _cmbConcrete.SelectedItem?.ToString() ?? "В25",
                RebarClass = _cmbRebar.SelectedItem?.ToString() ?? "А500",
                StirrupClass = _cmbStirrup.SelectedItem?.ToString() ?? "А240",
                WidthB_Mm = ParseDouble(_tbWidthB.Text, 300),
                HeightH_Mm = ParseDouble(_tbHeightH.Text, 600),
                FlangeWidthBf_Mm = ParseDouble(_tbBf.Text, 800),
                FlangeThickHf_Mm = ParseDouble(_tbHf.Text, 120),
                CoverA_Mm = ParseDouble(_tbCoverA.Text, 40),
                CoverAPrime_Mm = ParseDouble(_tbCoverA.Text, 40),
                CalcLengthL0_Mm = ParseDouble(_tbLengthL0.Text, 4500),
                As_Cm2 = ParseDouble(_tbAs.Text, 12.56),
                AsPrime_Cm2 = ParseDouble(_tbAsPrime.Text, 4.02),
                RebarDiam_Mm = ParseDouble(_tbRebarDiam.Text, 20),
                StirrupDiam_Mm = ParseDouble(_tbStirrupDiam.Text, 8),
                StirrupStep_Mm = ParseDouble(_tbStirrupStep.Text, 150),
                MomentM_KnM = ParseDouble(_tbMomentM.Text, 185),
                AxialForceN_Kn = ParseDouble(_tbAxialN.Text, 450),
                ShearForceQ_Kn = ParseDouble(_tbShearQ.Text, 140),
                PrestressSigmaSp_MPa = ParseDouble(_tbPrestress.Text, 650),
                LimitCrackWidth_Mm = ParseDouble(_tbLimitCrack.Text, 0.30)
            };
        }

        private void RunCalculation()
        {
            _currentInput = ReadInputFromUi();
            _lastResult = ReinforcedConcreteCalcEngine.Calculate(_currentInput);
            _txtStatusBanner.Text = _lastResult.Status;
            _txtStatusBanner.Foreground = _lastResult.UtilizationK > 1.0
                ? Brushes.Salmon
                : (_lastResult.UtilizationK >= 0.85 ? Brushes.Orange : Brushes.LightGreen);

            var lines = _lastResult.FormulaSteps.ToList();
            if (_lastResult.Warnings.Count > 0)
            {
                lines.Add(string.Empty);
                lines.Add("⚠️ ПРЕДУПРЕЖДЕНИЯ:");
                foreach (var w in _lastResult.Warnings) lines.Add("  • " + w);
            }
            lines.Add(string.Empty);
            lines.Add($"ИТОГ: {_lastResult.Status} | Действующее: {_lastResult.ActingValue} {_lastResult.Unit}, Предельное: {_lastResult.LimitValue} {_lastResult.Unit}");
            _txtFormulas.Text = string.Join(Environment.NewLine, lines);
            _sketchCanvas.InvalidateVisual();
        }

        private void ExportWordReport()
        {
            if (_lastResult == null) RunCalculation();
            if (_lastResult == null) return;
            var dlg = new SaveFileDialog
            {
                Title = "Сохранить расчётную записку ЖБК (.docx)",
                Filter = "Документ Word (*.docx)|*.docx",
                FileName = $"Расчет_ЖБК_{_currentInput.ElementMark.Replace('/', '_')}_{DateTime.Now:yyyyMMdd}.docx"
            };
            if (dlg.ShowDialog() != true) return;
            ReinforcedConcreteCalcEngine.ExportToWordDocx(dlg.FileName, _project.ProjectName, _currentInput, _lastResult);
            Process.Start(new ProcessStartInfo(dlg.FileName) { UseShellExecute = true });
        }

        private void SketchCanvas_PaintSurface(object? sender, SKPaintSurfaceEventArgs e)
        {
            var canvas = e.Surface.Canvas;
            int w = e.Info.Width, h = e.Info.Height;
            canvas.Clear(new SKColor(15, 19, 26));
            float cx = w * 0.5f;
            float cy = h * 0.52f;

            using var concreteFill = new SKPaint { Color = new SKColor(51, 65, 85), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var compZoneFill = new SKPaint { Color = new SKColor(59, 130, 246, 110), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var outlinePaint = new SKPaint { Color = new SKColor(148, 163, 184), StrokeWidth = 2.0f, Style = SKPaintStyle.Stroke, IsAntialias = true };
            using var rebarTens = new SKPaint { Color = new SKColor(239, 68, 68), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var rebarComp = new SKPaint { Color = new SKColor(52, 211, 153), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var dimPaint = new SKPaint { Color = new SKColor(250, 204, 21), StrokeWidth = 1.2f, IsAntialias = true };
            using var font = new SKFont(SKTypeface.Default, 11f);

            canvas.DrawText($"Эскиз сечения: {_currentInput.ConcreteClass} / {_currentInput.RebarClass}", 12, 20, SKTextAlign.Left, font, dimPaint);
            var type = _currentInput.CalcType;

            if (type is RcCalcType.EccentricCompressionCircle or RcCalcType.CrackWidthNormalCircle)
            {
                float rPx = Math.Min(w, h) * 0.30f;
                canvas.DrawCircle(cx, cy, rPx, concreteFill);
                canvas.DrawCircle(cx, cy, rPx, outlinePaint);
                float rRebar = rPx * 0.82f;
                const int bars = 12;
                for (int i = 0; i < bars; i++)
                {
                    double ang = i * 2.0 * Math.PI / bars;
                    float bx = cx + (float)(rRebar * Math.Cos(ang));
                    float by = cy + (float)(rRebar * Math.Sin(ang));
                    canvas.DrawCircle(bx, by, 4.5f, by > cy ? rebarTens : rebarComp);
                }
                canvas.DrawText($"D = {_currentInput.WidthB_Mm:F0} мм | As = {_currentInput.As_Cm2:F1} см²", cx, h - 14, SKTextAlign.Center, font, dimPaint);
            }
            else if (type == RcCalcType.EccentricCompressionRing)
            {
                float rOutPx = Math.Min(w, h) * 0.31f;
                float ratio = (float)Math.Clamp(_currentInput.HeightH_Mm / Math.Max(100, _currentInput.WidthB_Mm), 0.3, 0.85);
                float rInPx = rOutPx * ratio;
                using var ringPath = new SKPath { FillType = SKPathFillType.EvenOdd };
                ringPath.AddCircle(cx, cy, rOutPx);
                ringPath.AddCircle(cx, cy, rInPx);
                canvas.DrawPath(ringPath, concreteFill);
                canvas.DrawCircle(cx, cy, rOutPx, outlinePaint);
                canvas.DrawCircle(cx, cy, rInPx, outlinePaint);
                float rMid = (rOutPx + rInPx) * 0.5f;
                for (int i = 0; i < 12; i++)
                {
                    double ang = i * 2.0 * Math.PI / 12;
                    canvas.DrawCircle(cx + (float)(rMid * Math.Cos(ang)), cy + (float)(rMid * Math.Sin(ang)), 4f, rebarTens);
                }
                canvas.DrawText($"D = {_currentInput.WidthB_Mm:F0} мм, d_вн = {_currentInput.HeightH_Mm:F0} мм", cx, h - 14, SKTextAlign.Center, font, dimPaint);
            }
            else if (type == RcCalcType.BendingTee)
            {
                float scale = Math.Min((w * 0.65f) / (float)Math.Max(200, _currentInput.FlangeWidthBf_Mm),
                                       (h * 0.65f) / (float)Math.Max(200, _currentInput.HeightH_Mm));
                float bfPx = (float)_currentInput.FlangeWidthBf_Mm * scale;
                float hfPx = (float)_currentInput.FlangeThickHf_Mm * scale;
                float bPx = (float)_currentInput.WidthB_Mm * scale;
                float hPx = (float)_currentInput.HeightH_Mm * scale;
                float topY = cy - hPx * 0.5f;
                using var teePath = new SKPath();
                teePath.MoveTo(cx - bfPx * 0.5f, topY);
                teePath.LineTo(cx + bfPx * 0.5f, topY);
                teePath.LineTo(cx + bfPx * 0.5f, topY + hfPx);
                teePath.LineTo(cx + bPx * 0.5f, topY + hfPx);
                teePath.LineTo(cx + bPx * 0.5f, topY + hPx);
                teePath.LineTo(cx - bPx * 0.5f, topY + hPx);
                teePath.LineTo(cx - bPx * 0.5f, topY + hfPx);
                teePath.LineTo(cx - bfPx * 0.5f, topY + hfPx);
                teePath.Close();
                canvas.DrawPath(teePath, concreteFill);
                canvas.DrawPath(teePath, outlinePaint);
                float botY = topY + hPx - 12f;
                canvas.DrawCircle(cx - bPx * 0.3f, botY, 4.5f, rebarTens);
                canvas.DrawCircle(cx + bPx * 0.3f, botY, 4.5f, rebarTens);
                canvas.DrawText($"b'f={_currentInput.FlangeWidthBf_Mm:F0}, b={_currentInput.WidthB_Mm:F0}, h={_currentInput.HeightH_Mm:F0} мм", cx, h - 14, SKTextAlign.Center, font, dimPaint);
            }
            else
            {
                float scale = Math.Min((w * 0.55f) / (float)Math.Max(150, _currentInput.WidthB_Mm),
                                       (h * 0.65f) / (float)Math.Max(150, _currentInput.HeightH_Mm));
                float bPx = Math.Max(40f, (float)_currentInput.WidthB_Mm * scale);
                float hPx = Math.Max(60f, (float)_currentInput.HeightH_Mm * scale);
                float left = cx - bPx * 0.5f;
                float top = cy - hPx * 0.5f;
                var rect = new SKRect(left, top, left + bPx, top + hPx);
                canvas.DrawRect(rect, concreteFill);
                canvas.DrawRect(new SKRect(left, top, left + bPx, top + hPx * 0.25f), compZoneFill);
                canvas.DrawRect(rect, outlinePaint);
                canvas.DrawCircle(left + 12f, top + hPx - 12f, 4.5f, rebarTens);
                canvas.DrawCircle(left + bPx - 12f, top + hPx - 12f, 4.5f, rebarTens);
                if (_currentInput.AsPrime_Cm2 > 0.1)
                {
                    canvas.DrawCircle(left + 12f, top + 12f, 4f, rebarComp);
                    canvas.DrawCircle(left + bPx - 12f, top + 12f, 4f, rebarComp);
                }
                canvas.DrawText($"b × h = {_currentInput.WidthB_Mm:F0} × {_currentInput.HeightH_Mm:F0} мм", cx, h - 14, SKTextAlign.Center, font, dimPaint);
            }
        }

        private static TextBox AddField(Panel parent, string label, string defVal, double width)
        {
            var sp = new StackPanel { Margin = new Thickness(0, 0, 10, 8) };
            sp.Children.Add(new TextBlock { Text = label, Foreground = Brushes.LightSkyBlue, FontSize = 11 });
            var tb = new TextBox
            {
                Text = defVal,
                Width = width,
                Padding = new Thickness(5, 3, 5, 3),
                Background = new SolidColorBrush(Color.FromRgb(30, 36, 48)),
                Foreground = Brushes.White
            };
            sp.Children.Add(tb);
            parent.Children.Add(sp);
            return tb;
        }

        private static ComboBox AddCombo(Panel parent, string label, string[] items, string selected, double width)
        {
            var sp = new StackPanel { Margin = new Thickness(0, 0, 10, 8) };
            sp.Children.Add(new TextBlock { Text = label, Foreground = Brushes.LightSkyBlue, FontSize = 11 });
            var cmb = new ComboBox { Width = width, ItemsSource = items, SelectedItem = selected };
            sp.Children.Add(cmb);
            parent.Children.Add(sp);
            return cmb;
        }

        private static Button MakeButton(string text, Brush bg) => new()
        {
            Content = text,
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 0, 8, 0),
            Background = bg,
            Foreground = Brushes.White,
            FontWeight = FontWeights.SemiBold
        };

        private static double ParseDouble(string raw, double fallback)
        {
            return double.TryParse((raw ?? string.Empty).Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double v)
                ? v
                : fallback;
        }
    }
}
