using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using ExpertNormCAD.Core;
using OpenCvSharp;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    public sealed class VideoNoteEntry
    {
        public int Index { get; set; }
        public string VideoFileName { get; set; } = string.Empty;
        public string VideoFilePath { get; set; } = string.Empty;
        public TimeSpan VideoTimecode { get; set; }
        public DateTime CapturedAtLocal { get; set; }
        public double MskE { get; set; }
        public double MskN { get; set; }
        public double HeadingDeg { get; set; }
        public string NoteText { get; set; } = string.Empty;
        public string FrameImagePath { get; set; } = string.Empty;
        public string MiniMapImagePath { get; set; } = string.Empty;
    }

    /// <summary>
    /// Заметки и стоп-кадры при просмотре видео с привязкой к МСК-25
    /// и выгрузка в ведомость обследования (.docx) с фото и схемой расположения.
    /// </summary>
    public static class VideoReportExporter
    {
        public static List<VideoNoteEntry> SessionNotes { get; } = new();

        public static VideoNoteEntry? CaptureNoteFromVideo(
            string videoPath,
            TimeSpan position,
            DateTime baseCapturedLocal,
            double fallbackMskE,
            double fallbackMskN,
            double fallbackHeadingDeg,
            string noteText,
            UnifiedProjectModel project)
        {
            if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
                return null;

            string outDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "ExpertNormCAD_ВидеоОтчёты",
                $"Session_{DateTime.Now:yyyyMMdd}");
            Directory.CreateDirectory(outDir);

            int nextNum = SessionNotes.Count + 1;
            string stamp = DateTime.Now.ToString("HHmmss");
            string framePath = Path.Combine(outDir, $"VideoNote_{nextNum:D2}_{stamp}.jpg");
            string mapPath = Path.Combine(outDir, $"VideoMap_{nextNum:D2}_{stamp}.png");

            // 1. Захват кадра на текущей секунде
            using (var cap = new VideoCapture(videoPath))
            {
                if (!cap.IsOpened()) return null;

                cap.Set(VideoCaptureProperties.PosMsec, position.TotalMilliseconds);
                using var mat = new Mat();
                if (!cap.Read(mat) || mat.Empty()) return null;

                Cv2.ImWrite(framePath, mat, new ImageEncodingParam(ImwriteFlags.JpegQuality, 92));
            }

            // 2. Уточняем координаты МСК-25 по GPS-треку этого видео
            double mskE = fallbackMskE;
            double mskN = fallbackMskN;
            double heading = fallbackHeadingDeg;

            var track = GroundMediaEngine.Tracks.FirstOrDefault(t =>
                string.Equals(t.SourceFileName, Path.GetFileName(videoPath), StringComparison.OrdinalIgnoreCase));

            if (track != null && track.Samples.Count > 0)
            {
                DateTime targetUtc = (baseCapturedLocal > DateTime.MinValue ? baseCapturedLocal.ToUniversalTime() : DateTime.UtcNow)
                    .Add(position);

                var bestPt = track.Samples
                    .OrderBy(p => Math.Abs((p.TimestampUtc - targetUtc).TotalSeconds))
                    .First();

                if (Math.Abs(bestPt.MskE) > 1000 && Math.Abs(bestPt.MskN) > 1000)
                {
                    mskE = bestPt.MskE;
                    mskN = bestPt.MskN;
                }
            }

            // 3. Мини-схема расположения точки
            RenderLocationMiniMap(mapPath, mskE, mskN, nextNum, project);

            var entry = new VideoNoteEntry
            {
                Index = nextNum,
                VideoFileName = Path.GetFileName(videoPath),
                VideoFilePath = videoPath,
                VideoTimecode = position,
                CapturedAtLocal = baseCapturedLocal > DateTime.MinValue ? baseCapturedLocal.Add(position) : DateTime.Now,
                MskE = mskE,
                MskN = mskN,
                HeadingDeg = heading,
                NoteText = string.IsNullOrWhiteSpace(noteText) ? "Фиксация участка при видеообследовании" : noteText.Trim(),
                FrameImagePath = framePath,
                MiniMapImagePath = mapPath
            };

            SessionNotes.Add(entry);

            // Отметка на основном чертеже
            project.TextLabels.Add(new CadTextLabel
            {
                Text = $"[Видео №{nextNum}] {entry.NoteText}",
                X = mskE,
                Y = mskN,
                Height = 1.4,
                LayerName = "ВИДЕО_ЗАМЕТКИ",
                IsVisible = true
            });

            return entry;
        }

        private static void RenderLocationMiniMap(string pngPath, double centerE, double centerN, int num, UnifiedProjectModel project)
        {
            const int w = 520, h = 380;
            const double halfSpanM = 45.0;

            using var bmp = new SKBitmap(w, h);
            using var canvas = new SKCanvas(bmp);
            canvas.Clear(new SKColor(18, 24, 38));

            (float SX, float SY) ToScr(double e, double n) =>
                ((float)((e - (centerE - halfSpanM)) / (halfSpanM * 2.0) * w),
                 (float)(h - (n - (centerN - halfSpanM)) / (halfSpanM * 2.0) * h));

            // Сетка каждые 20 м
            using var gridPaint = new SKPaint { Color = new SKColor(45, 58, 82), StrokeWidth = 1f };
            for (double g = Math.Floor((centerE - halfSpanM) / 20.0) * 20.0; g <= centerE + halfSpanM; g += 20.0)
            {
                var p1 = ToScr(g, centerN - halfSpanM);
                var p2 = ToScr(g, centerN + halfSpanM);
                canvas.DrawLine(p1.SX, p1.SY, p2.SX, p2.SY, gridPaint);
            }
            for (double g = Math.Floor((centerN - halfSpanM) / 20.0) * 20.0; g <= centerN + halfSpanM; g += 20.0)
            {
                var p1 = ToScr(centerE - halfSpanM, g);
                var p2 = ToScr(centerE + halfSpanM, g);
                canvas.DrawLine(p1.SX, p1.SY, p2.SX, p2.SY, gridPaint);
            }

            // Линии чертежа в окрестности точки
            using var cadPaint = new SKPaint { Color = new SKColor(148, 163, 184), StrokeWidth = 1.3f, Style = SKPaintStyle.Stroke, IsAntialias = true };
            foreach (var ent in project.CadEntities)
            {
                if (!ent.IsVisible || ent.Points.Count < 2) continue;
                if (ent.Points.All(pt => Math.Abs(pt.X - centerE) > halfSpanM * 1.4 || Math.Abs(pt.Y - centerN) > halfSpanM * 1.4))
                    continue;

                using var path = new SKPath();
                var p0 = ToScr(ent.Points[0].X, ent.Points[0].Y);
                path.MoveTo(p0.SX, p0.SY);

                for (int i = 1; i < ent.Points.Count; i++)
                {
                    var pi = ToScr(ent.Points[i].X, ent.Points[i].Y);
                    path.LineTo(pi.SX, pi.SY);
                }

                canvas.DrawPath(path, cadPaint);
            }

            // Маркер точки съёмки
            var cScr = ToScr(centerE, centerN);
            using var halo = new SKPaint { Color = new SKColor(239, 68, 68, 90), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var dot = new SKPaint { Color = new SKColor(220, 38, 38), Style = SKPaintStyle.Fill, IsAntialias = true };
            using var ring = new SKPaint { Color = SKColors.White, StrokeWidth = 2f, Style = SKPaintStyle.Stroke, IsAntialias = true };
            canvas.DrawCircle(cScr.SX, cScr.SY, 16f, halo);
            canvas.DrawCircle(cScr.SX, cScr.SY, 8f, dot);
            canvas.DrawCircle(cScr.SX, cScr.SY, 8f, ring);

            using var font = new SKFont(SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold), 12f);
            using var txtPaint = new SKPaint { Color = SKColors.White, IsAntialias = true };
            canvas.DrawText($"Точка №{num} | E={centerE:F2}; N={centerN:F2}", 10f, h - 10f, SKTextAlign.Left, font, txtPaint);

            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 90);
            using var fs = File.OpenWrite(pngPath);
            data.SaveTo(fs);
        }

        public static string? ExportNotesToWordDocx(string projectTitle)
        {
            if (SessionNotes.Count == 0) return null;

            string outDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "ExpertNormCAD_ВидеоОтчёты");
            Directory.CreateDirectory(outDir);

            string docxPath = Path.Combine(outDir, $"Ведомость_видеофиксации_{DateTime.Now:yyyyMMdd_HHmmss}.docx");

            using (var doc = WordprocessingDocument.Create(docxPath, WordprocessingDocumentType.Document))
            {
                var mainPart = doc.AddMainDocumentPart();
                mainPart.Document = new Document();
                var body = mainPart.Document.AppendChild(new Body());

                void AddPara(string text, bool bold = false, string fontSizeHalfPt = "22")
                {
                    var rPr = new RunProperties(new FontSize { Val = fontSizeHalfPt });
                    if (bold) rPr.Append(new Bold());
                    body.AppendChild(new Paragraph(new Run(rPr, new Text(text) { Space = SpaceProcessingModeValues.Preserve })));
                }

                AddPara("ВЕДОМОСТЬ ВИДЕОФИКСАЦИИ И ПОЛЕВОГО ОБСЛЕДОВАНИЯ", bold: true, fontSizeHalfPt: "28");
                AddPara($"Объект: {projectTitle}", bold: true, fontSizeHalfPt: "22");
                AddPara($"Дата формирования отчёта: {DateTime.Now:dd.MM.yyyy HH:mm} | Система координат: МСК-25 (1 зона)", fontSizeHalfPt: "20");
                AddPara(" ");

                uint picId = 1;
                foreach (var n in SessionNotes)
                {
                    AddPara($"№ {n.Index}. {n.NoteText}", bold: true, fontSizeHalfPt: "24");
                    AddPara($"Видеофайл: {n.VideoFileName} | Таймкод: {n.VideoTimecode:hh\\:mm\\:ss} | Дата съёмки: {n.CapturedAtLocal:dd.MM.yyyy HH:mm}");
                    AddPara($"Координаты МСК-25: E = {n.MskE:F2} м; N = {n.MskN:F2} м", bold: true);

                    if (File.Exists(n.FrameImagePath))
                        AppendPicture(mainPart, body, n.FrameImagePath, picId++, 4680000L, 2880000L);

                    if (File.Exists(n.MiniMapImagePath))
                        AppendPicture(mainPart, body, n.MiniMapImagePath, picId++, 3900000L, 2850000L);

                    AddPara(" ");
                }

                mainPart.Document.Save();
            }

            try { Process.Start(new ProcessStartInfo(docxPath) { UseShellExecute = true }); } catch { }
            return docxPath;
        }

        private static void AppendPicture(MainDocumentPart mainPart, Body body, string imgPath, uint id, long cx, long cy)
        {
            var partType = imgPath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? ImagePartType.Png : ImagePartType.Jpeg;
            var imgPart = mainPart.AddImagePart(partType);

            using (var fs = File.OpenRead(imgPath))
                imgPart.FeedData(fs);

            string relId = mainPart.GetIdOfPart(imgPart);

            var drawing = new Drawing(
                new DocumentFormat.OpenXml.Drawing.Wordprocessing.Inline(
                    new DocumentFormat.OpenXml.Drawing.Wordprocessing.Extent { Cx = cx, Cy = cy },
                    new DocumentFormat.OpenXml.Drawing.Wordprocessing.EffectExtent(),
                    new DocumentFormat.OpenXml.Drawing.Wordprocessing.DocProperties { Id = id, Name = $"Pic_{id}" },
                    new DocumentFormat.OpenXml.Drawing.Wordprocessing.NonVisualGraphicFrameDrawingProperties(
                        new DocumentFormat.OpenXml.Drawing.GraphicFrameLocks { NoChangeAspect = true }),
                    new DocumentFormat.OpenXml.Drawing.Graphic(
                        new DocumentFormat.OpenXml.Drawing.GraphicData(
                            new DocumentFormat.OpenXml.Drawing.Pictures.Picture(
                                new DocumentFormat.OpenXml.Drawing.Pictures.NonVisualPictureProperties(
                                    new DocumentFormat.OpenXml.Drawing.Pictures.NonVisualDrawingProperties { Id = id, Name = Path.GetFileName(imgPath) },
                                    new DocumentFormat.OpenXml.Drawing.Pictures.NonVisualPictureDrawingProperties()),
                                new DocumentFormat.OpenXml.Drawing.Pictures.BlipFill(
                                    new DocumentFormat.OpenXml.Drawing.Blip { Embed = relId },
                                    new DocumentFormat.OpenXml.Drawing.Stretch(new DocumentFormat.OpenXml.Drawing.FillRectangle())),
                                new DocumentFormat.OpenXml.Drawing.Pictures.ShapeProperties(
                                    new DocumentFormat.OpenXml.Drawing.Transform2D(
                                        new DocumentFormat.OpenXml.Drawing.Offset(),
                                        new DocumentFormat.OpenXml.Drawing.Extents { Cx = cx, Cy = cy }),
                                    new DocumentFormat.OpenXml.Drawing.PresetGeometry(
                                        new DocumentFormat.OpenXml.Drawing.AdjustValueList())
                                    { Preset = DocumentFormat.OpenXml.Drawing.ShapeTypeValues.Rectangle }))
                        ) { Uri = "http://schemas.openxmlformats.org/drawingml/2006/picture" })
                ));

            body.AppendChild(new Paragraph(new Run(drawing)));
        }
    }
}
