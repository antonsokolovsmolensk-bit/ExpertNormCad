using ExpertNormCAD.Core;
using Microsoft.Win32;
using OpenCvSharp;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DocumentFormat.OpenXml;
using Color = System.Windows.Media.Color;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;

using Window = System.Windows.Window;

namespace ExpertNormCAD.Engines
{
    public sealed partial class WellRevisionInspectorWindow
    {
        /// <summary>Автоподхват труб из чертежа МСК-25 в радиусе 4.5 м от колодца.</summary>
        private void AutoDetectDrawingPipesAtWell()
        {
            _pipes.Clear();
            const double snapRadiusM = 4.5;

            foreach (var ent in _project.CadEntities)
            {
                if (!ent.IsEngineeringNetwork || ent.Points.Count < 2) continue;

                for (int i = 0; i < ent.Points.Count; i++)
                {
                    var pt = ent.Points[i];
                    double dx0 = pt.X - _wellE;
                    double dy0 = pt.Y - _wellN;
                    if (Math.Sqrt(dx0 * dx0 + dy0 * dy0) > snapRadiusM) continue;

                    // Азимут отходящего от колодца сегмента
                    (double X, double Y) other = (i < ent.Points.Count - 1) ? ent.Points[i + 1] : ent.Points[i - 1];
                    double az = (Math.Atan2(other.X - pt.X, other.Y - pt.Y) * 180.0 / Math.PI + 360.0) % 360.0;

                    _pipes.Add(new WellPipeBranch
                    {
                        NetworkType = string.IsNullOrWhiteSpace(ent.NetworkType) ? ent.LayerName : ent.NetworkType,
                        DiameterMm = ent.DiameterMm > 0 ? ent.DiameterMm : 150,
                        Material = string.IsNullOrWhiteSpace(ent.Material) ? "По проекту" : ent.Material,
                        AzimuthDeg = Math.Round(az, 0),
                        DepthFromLidM = ent.InvertDepthM > 0 ? ent.InvertDepthM : 1.80,
                        Status = "По чертежу (подтверждено)"
                    });
                    break;
                }
            }
        }

        private void SchemeCanvas_MouseDown(object sender, MouseButtonEventArgs e)
        {
            var pos = e.GetPosition(_schemeCanvas);
            double cx = _schemeCanvas.ActualWidth * 0.5;
            double cy = _schemeCanvas.ActualHeight * 0.5;
            double dx = pos.X - cx;
            double dy = cy - pos.Y; // ось Y вверх = Север (0°)
            _selectedAzimuthDeg = Math.Round((Math.Atan2(dx, dy) * 180.0 / Math.PI + 360.0) % 360.0, 0);
            _schemeCanvas.InvalidateVisual();
        }

        private void SchemeCanvas_PaintSurface(object? sender, SKPaintSurfaceEventArgs e)
        {
            var canvas = e.Surface.Canvas;
            int w = e.Info.Width, h = e.Info.Height;
            canvas.Clear(new SKColor(14, 18, 26));

            float cx = w * 0.5f, cy = h * 0.5f;
            float r = Math.Min(w, h) * 0.30f;

            using var shaftFill = new SKPaint { Color = new SKColor(30, 41, 59), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var shaftRim = new SKPaint { Color = new SKColor(148, 163, 184), StrokeWidth = 3.0f, Style = SKPaintStyle.Stroke, IsAntialias = true };
            using var font = new SKFont(SKTypeface.Default, 11f);
            using var txt = new SKPaint { Color = SKColors.White, IsAntialias = true };

            canvas.DrawCircle(cx, cy, r, shaftFill);
            canvas.DrawCircle(cx, cy, r, shaftRim);
            canvas.DrawText("С (0°)", cx - 16, cy - r - 10, SKTextAlign.Left, font, txt);
            canvas.DrawText("Ю (180°)", cx - 22, cy + r + 18, SKTextAlign.Left, font, txt);
            canvas.DrawText("З", cx - r - 18, cy + 4, SKTextAlign.Left, font, txt);
            canvas.DrawText("В", cx + r + 8, cy + 4, SKTextAlign.Left, font, txt);

            // Указатель выбранного угла для новой врезки
            double selRad = _selectedAzimuthDeg * Math.PI / 180.0;
            using var aimPaint = new SKPaint
            {
                Color = new SKColor(250, 204, 21, 180),
                StrokeWidth = 1.5f,
                PathEffect = SKPathEffect.CreateDash(new[] { 5f, 4f }, 0f)
            };
            canvas.DrawLine(cx, cy,
                cx + (float)(Math.Sin(selRad) * (r + 28)),
                cy - (float)(Math.Cos(selRad) * (r + 28)), aimPaint);

            // Трубы по направлениям
            foreach (var p in _pipes)
            {
                double rad = p.AzimuthDeg * Math.PI / 180.0;
                float x1 = cx + (float)(Math.Sin(rad) * (r * 0.72));
                float y1 = cy - (float)(Math.Cos(rad) * (r * 0.72));
                float x2 = cx + (float)(Math.Sin(rad) * (r + 42));
                float y2 = cy - (float)(Math.Cos(rad) * (r + 42));

                using var pipePaint = new SKPaint
                {
                    Color = p.IsUnaccountedNew ? new SKColor(249, 115, 22) : new SKColor(56, 189, 248),
                    StrokeWidth = Math.Clamp((float)(p.DiameterMm / 40.0), 3.0f, 10.0f),
                    IsAntialias = true
                };
                canvas.DrawLine(x1, y1, x2, y2, pipePaint);
                canvas.DrawText($"{p.NetworkType.Split(' ').First()} Ø{p.DiameterMm:F0} ({p.AzimuthDeg:F0}°)",
                    x2 + 4, y2, SKTextAlign.Left, font, txt);
            }
        }

        private void ShowAddUnaccountedPipeDialog()
        {
            var dlg = new Window
            {
                Title = $"➕ Добавить неучтённую трубу / связь (азимут {_selectedAzimuthDeg:F0}°)",
                Width = 380,
                Height = 300,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                Background = new SolidColorBrush(Color.FromRgb(24, 28, 36)),
                Foreground = Brushes.White
            };

            var sp = new StackPanel { Margin = new Thickness(14) };
            var cmbType = new ComboBox { Margin = new Thickness(0, 2, 0, 6) };
            foreach (var t in new[]
            {
                "Связь / ВОЛС (неучтённая)", "Электрокабель (ЭС)", "Водопровод (В1)",
                "Канализация (К1)", "Ливневка / дренаж (К2)", "Теплосеть (ТС)"
            }) cmbType.Items.Add(t);
            cmbType.SelectedIndex = 0;

            var tbDiam = new TextBox { Text = "110", Margin = new Thickness(0, 2, 0, 6) };
            var tbAz = new TextBox { Text = _selectedAzimuthDeg.ToString("F0", CultureInfo.InvariantCulture), Margin = new Thickness(0, 2, 0, 6) };
            var tbDepth = new TextBox { Text = "1.45", Margin = new Thickness(0, 2, 0, 10) };

            sp.Children.Add(new TextBlock { Text = "Тип неучтённой коммуникации:" });
            sp.Children.Add(cmbType);
            sp.Children.Add(new TextBlock { Text = "Диаметр, мм:" });
            sp.Children.Add(tbDiam);
            sp.Children.Add(new TextBlock { Text = "Азимут (0°=С, 90°=В, 180°=Ю, 270°=З):" });
            sp.Children.Add(tbAz);
            sp.Children.Add(new TextBlock { Text = "Глубина от крышки люка, м:" });
            sp.Children.Add(tbDepth);

            var btnOk = new Button
            {
                Content = "Добавить в паспорт и схему",
                Padding = new Thickness(10, 5, 10, 5),
                Background = Brushes.DarkOrange,
                Foreground = Brushes.White,
                FontWeight = FontWeights.Bold
            };
            btnOk.Click += (_, _) =>
            {
                double.TryParse(tbDiam.Text.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double d);
                double.TryParse(tbAz.Text.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double az);
                double.TryParse(tbDepth.Text.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out double h);

                if (d < 15 || d > 3500)
                {
                    MessageBox.Show("Укажите реальный диаметр трубы/кабеля в миллиметрах (от 15 до 3500 мм).", "Проверка данных");
                    return;
                }

                if (h < 0.1 || h > 25.0)
                {
                    var ans = MessageBox.Show(
                        $"Указана нестандартная глубина от крышки люка: {h:F2} м (обычно от 0,3 до 25 м).\n" +
                        $"Возможно, пропущена запятая (например, {h / 100.0:F2} м)?\n\n" +
                        $"Нажмите «Да», чтобы оставить {h:F2} м, или «Нет», чтобы исправить.",
                        "Проверка глубины колодца", MessageBoxButton.YesNo, MessageBoxImage.Warning);

                    if (ans != MessageBoxResult.Yes) return;
                }

                _pipes.Add(new WellPipeBranch
                {
                    NetworkType = cmbType.SelectedItem?.ToString() ?? "Связь / ВОЛС",
                    DiameterMm = d > 0 ? d : 110,
                    AzimuthDeg = ((az % 360) + 360) % 360,
                    DepthFromLidM = h > 0 ? h : 1.45,
                    Status = "НЕ УЧТЕНО НА ПЛАНЕ (факт ревизии)",
                    IsUnaccountedNew = true
                });

                _schemeCanvas.InvalidateVisual();
                dlg.DialogResult = true;
            };
            sp.Children.Add(btnOk);
            dlg.Content = sp;
            dlg.ShowDialog();
        }

        private void CaptureAndEnhanceCurrentVideoFrame()
        {
            if (!File.Exists(_wellVideo.FilePath)) return;

            double sec = _player.Position.TotalSeconds;
            string outDir = Path.Combine(FieldMediaEngine.GetUnifiedDatabaseRoot(), "WellRevisionSnaps", SafeName(_txtWellName.Text));
            Directory.CreateDirectory(outDir);

            using var cap = new VideoCapture(_wellVideo.FilePath);
            if (!cap.IsOpened()) return;

            cap.Set(VideoCaptureProperties.PosMsec, sec * 1000.0);
            using var raw = new Mat();
            if (!cap.Read(raw) || raw.Empty()) return;

            using var finalMat = _chkAutoEnhance.IsChecked == true
                ? WellVideoAutoEnhancer.EnhanceDarkShaftFrame(raw)
                : raw.Clone();

            string path = Path.Combine(outDir, $"Snap_{DateTime.Now:HHmmss_fff}.jpg");
            Cv2.ImWrite(path, finalMat);

            var item = new ExtractedWellFrame
            {
                TimeSec = sec,
                ImagePath = path,
                Caption = $"Кадр ({TimeSpan.FromSeconds(sec):mm\\:ss}) — {_txtCondition.Text}"
            };

            _frames.Add(item);
            _lstSnaps.SelectedItem = item;
        }

        private async Task RunAutoExtractBestFramesAsync()
        {
            string outDir = Path.Combine(FieldMediaEngine.GetUnifiedDatabaseRoot(), "WellRevisionSnaps", SafeName(_txtWellName.Text));
            bool enhance = _chkAutoEnhance.IsChecked == true;

            var best = await Task.Run(() => WellVideoAutoEnhancer.ExtractBestFrames(_wellVideo.FilePath, outDir, 6, enhance));

            _frames.Clear();
            foreach (var f in best) _frames.Add(f);
            if (_frames.Count > 0) _lstSnaps.SelectedIndex = 0;
        }

        private void SaveWellRevisionToProject()
        {
            // Неучтённые трубы/кабели — лучом 15 м по заданному азимуту
            foreach (var p in _pipes.Where(x => x.IsUnaccountedNew))
            {
                double rad = p.AzimuthDeg * Math.PI / 180.0;
                double endE = _wellE + Math.Sin(rad) * 15.0;
                double endN = _wellN + Math.Cos(rad) * 15.0;

                var ent = new CadPolylineEntity
                {
                    LayerName = "ОБСЛ_Колодцы_Уточнение",
                    NetworkType = p.NetworkType,
                    DiameterMm = p.DiameterMm,
                    InvertDepthM = p.DepthFromLidM,
                    WorkStatus = EngineeringWorkStatus.Existing,
                    IsEngineeringNetwork = true,
                    IsUserEdited = true
                };
                ent.Points.Add((_wellE, _wellN));
                ent.Points.Add((endE, endN));
                _project.CadEntities.Add(ent);
            }

            _project.RebuildLayerStatesFromEntities();
            _onSaved?.Invoke();

            MessageBox.Show(
                $"Паспорт колодца «{_txtWellName.Text}» сохранён. Неучтённые ветки ({_pipes.Count(x => x.IsUnaccountedNew)} шт.) " +
                "нанесены на план в слой ОБСЛ_Колодцы_Уточнение.",
                "Ревизия колодца");
        }

        private void ExportAndPrintWellPassport()
        {
            var dlg = new SaveFileDialog
            {
                Title = "Сохранить Паспорт ревизии колодца (.docx)",
                Filter = "Документ Word (.docx)|*.docx",
                FileName = $"Паспорт_колодца_{SafeName(_txtWellName.Text)}_{DateTime.Now:yyyyMMdd}.docx"
            };
            if (dlg.ShowDialog() != true) return;

            using var doc = WordprocessingDocument.Create(dlg.FileName, WordprocessingDocumentType.Document);
            var mainPart = doc.AddMainDocumentPart();
            mainPart.Document = new Document(new Body());
            var body = mainPart.Document.Body!;

            void AddLine(string text, bool bold = false)
            {
                var run = new Run(new Text(text));
                if (bold) run.RunProperties = new RunProperties(new Bold());
                body.AppendChild(new Paragraph(run));
            }

            AddLine($"ПАСПОРТ РЕВИЗИИ СМОТРОВОГО КОЛОДЦА № {_txtWellName.Text}", bold: true);
            AddLine($"Дата обследования: {DateTime.Now:dd.MM.yyyy HH:mm} | Координаты МСК-25: E={_wellE:F2}; N={_wellN:F2} | Отметка крышки: {_txtLidZ.Text} м");
            AddLine($"Состояние конструкций: {_txtCondition.Text}");
            AddLine($"Видеофайл ревизии: {_wellVideo.FileName}");
            AddLine(" ");
            AddLine("ФАКТИЧЕСКИЕ КОММУНИКАЦИИ И ВРЕЗКИ В КОЛОДЦЕ:", bold: true);

            int idx = 1;
            foreach (var p in _pipes)
                AddLine($"{idx++}. {p.NetworkType} | Ø{p.DiameterMm:F0} мм | Азимут {p.AzimuthDeg:F0}° | Глубина {p.DepthFromLidM:F2} м | {p.Status}");

            if (_frames.Count > 0)
            {
                AddLine(" ");
                AddLine("ФОТОФИКСАЦИЯ РЕВИЗИИ КОЛОДЦА:", bold: true);

                uint imgId = 1;
                foreach (var f in _frames)
                {
                    AddLine($"• {f.Caption}");
                    if (File.Exists(f.ImagePath))
                        AppendImageToWord(mainPart, body, f.ImagePath, imgId++);
                }
            }

            mainPart.Document.Save();

            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dlg.FileName) { UseShellExecute = true });
            }
            catch { }
        }


        /// <summary>Вставляет изображение в тело .docx (ширина ~14 см).</summary>
        private static void AppendImageToWord(MainDocumentPart mainPart, Body body, string imagePath, uint docPrId)
        {
            try
            {
                var imgPart = mainPart.AddImagePart(ImagePartType.Jpeg);
                using (var fs = File.OpenRead(imagePath))
                    imgPart.FeedData(fs);

                string relId = mainPart.GetIdOfPart(imgPart);
                long cx = 5040000L;
                long cy = 3780000L;

                var element = new DocumentFormat.OpenXml.Wordprocessing.Drawing(
                    new DocumentFormat.OpenXml.Drawing.Wordprocessing.Inline(
                        new DocumentFormat.OpenXml.Drawing.Wordprocessing.Extent { Cx = cx, Cy = cy },
                        new DocumentFormat.OpenXml.Drawing.Wordprocessing.EffectExtent { LeftEdge = 0L, TopEdge = 0L, RightEdge = 0L, BottomEdge = 0L },
                        new DocumentFormat.OpenXml.Drawing.Wordprocessing.DocProperties { Id = docPrId, Name = $"WellPhoto_{docPrId}" },
                        new DocumentFormat.OpenXml.Drawing.Wordprocessing.NonVisualGraphicFrameDrawingProperties(
                            new DocumentFormat.OpenXml.Drawing.GraphicFrameLocks { NoChangeAspect = true }),
                        new DocumentFormat.OpenXml.Drawing.Graphic(
                            new DocumentFormat.OpenXml.Drawing.GraphicData(
                                new DocumentFormat.OpenXml.Drawing.Pictures.Picture(
                                    new DocumentFormat.OpenXml.Drawing.Pictures.NonVisualPictureProperties(
                                        new DocumentFormat.OpenXml.Drawing.Pictures.NonVisualDrawingProperties { Id = docPrId, Name = Path.GetFileName(imagePath) },
                                        new DocumentFormat.OpenXml.Drawing.Pictures.NonVisualPictureDrawingProperties()),
                                    new DocumentFormat.OpenXml.Drawing.Pictures.BlipFill(
                                        new DocumentFormat.OpenXml.Drawing.Blip { Embed = relId },
                                        new DocumentFormat.OpenXml.Drawing.Stretch(new DocumentFormat.OpenXml.Drawing.FillRectangle())),
                                    new DocumentFormat.OpenXml.Drawing.Pictures.ShapeProperties(
                                        new DocumentFormat.OpenXml.Drawing.Transform2D(
                                            new DocumentFormat.OpenXml.Drawing.Offset { X = 0L, Y = 0L },
                                            new DocumentFormat.OpenXml.Drawing.Extents { Cx = cx, Cy = cy }),
                                        new DocumentFormat.OpenXml.Drawing.PresetGeometry(
                                            new DocumentFormat.OpenXml.Drawing.AdjustValueList())
                                        { Preset = DocumentFormat.OpenXml.Drawing.ShapeTypeValues.Rectangle }))
                            ) { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" })
                    ) { DistanceFromTop = 0U, DistanceFromBottom = 0U, DistanceFromLeft = 0U, DistanceFromRight = 0U });

                body.AppendChild(new Paragraph(new Run(element)));
            }
            catch { }
        }

        private static string SafeName(string s)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            return string.IsNullOrWhiteSpace(s) ? "Well" : s;
        }
    }
}
