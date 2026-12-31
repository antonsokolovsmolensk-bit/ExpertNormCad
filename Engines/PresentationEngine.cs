using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Presentation;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;

namespace ExpertNormCAD.Engines
{
    /// <summary>Слайд презентации: заголовок, текст или изображение.</summary>
    public sealed class PresentationSlide
    {
        public string Title { get; set; } = string.Empty;
        public string[] Bullets { get; set; } = Array.Empty<string>();
        public string? ImagePath { get; set; }
        public string Caption { get; set; } = string.Empty;
    }

    /// <summary>
    /// Автоматическая презентация объекта в PowerPoint (.pptx): титул по ТЗ, снимки 2D/3D,
    /// таблица сметы, направления и ответственные. Собирается без Word/Office.
    /// </summary>
    public static class PresentationEngine
    {
        private static readonly string[] DefaultBullets =
        {
            "Материалы подготовлены автоматически из проекта ExpertNormCAD",
            "Координатная основа: МСК-25 (PRIN-VLVS), Владивосток",
            "Источники: топосъёмка, ортофотоплан, отчёт ИГИ"
        };

        public static (bool Ok, string Message) Build(string outputPath, string projectTitle,
            IReadOnlyList<PresentationSlide> slides)
        {
            try
            {
                using var doc = PresentationDocument.Create(outputPath, PresentationDocumentType.Presentation);
                var presentationPart = doc.AddPresentationPart();
                presentationPart.Presentation = new P.Presentation();

                // Минимальный мастер и раскладка
                var slideMasterPart = presentationPart.AddNewPart<SlideMasterPart>();
                slideMasterPart.SlideMaster = new P.SlideMaster(
                    new P.CommonSlideData(
                        new P.ShapeTree(
                            new P.NonVisualGroupShapeProperties(
                                new P.NonVisualDrawingProperties { Id = 1, Name = "Root" },
                                new P.NonVisualGroupShapeDrawingProperties(),
                                new ApplicationNonVisualDrawingProperties()),
                            new P.GroupShapeProperties(new A.TransformGroup()))
                        { }),
                    new P.ColorMap
                    {
                        Background1 = A.ColorSchemeIndexValues.Light1,
                        Text1 = A.ColorSchemeIndexValues.Dark1,
                        Background2 = A.ColorSchemeIndexValues.Light2,
                        Text2 = A.ColorSchemeIndexValues.Dark2,
                        Accent1 = A.ColorSchemeIndexValues.Accent1,
                        Accent2 = A.ColorSchemeIndexValues.Accent2,
                        Accent3 = A.ColorSchemeIndexValues.Accent3,
                        Accent4 = A.ColorSchemeIndexValues.Accent4,
                        Accent5 = A.ColorSchemeIndexValues.Accent5,
                        Accent6 = A.ColorSchemeIndexValues.Accent6,
                        Hyperlink = A.ColorSchemeIndexValues.Hyperlink,
                        FollowedHyperlink = A.ColorSchemeIndexValues.FollowedHyperlink
                    });

                var slideLayoutPart = slideMasterPart.AddNewPart<SlideLayoutPart>();
                slideLayoutPart.SlideLayout = new P.SlideLayout(
                    new P.CommonSlideData(
                        new P.ShapeTree(
                            new P.NonVisualGroupShapeProperties(
                                new P.NonVisualDrawingProperties { Id = 1, Name = "Root" },
                                new P.NonVisualGroupShapeDrawingProperties(),
                                new ApplicationNonVisualDrawingProperties()),
                            new P.GroupShapeProperties(new A.TransformGroup()))
                        { }),
                    new P.ColorMapOverride(new A.MasterColorMapping()))
                {
                    Type = SlideLayoutValues.Blank
                };

                slideMasterPart.SlideMaster.Append(new P.SlideLayoutIdList(
                    new P.SlideLayoutId { Id = 2147483649, RelationshipId = slideMasterPart.GetIdOfPart(slideLayoutPart) }));

                slideMasterPart.SlideMaster.Save();
                slideLayoutPart.SlideLayout.Save();

                int slideId = 256;
                var idList = new P.SlideIdList();

                foreach (var slide in slides)
                {
                    var slidePart = presentationPart.AddNewPart<SlidePart>();
                    slidePart.Slide = BuildSlide(slide, slidePart);
                    slidePart.Slide.Save();

                    idList.Append(new P.SlideId { Id = (uint)slideId++, RelationshipId = presentationPart.GetIdOfPart(slidePart) });
                }

                // Порядок строго по схеме OOXML: sldMasterIdLst → sldIdLst → sldSz → notesSz
                presentationPart.Presentation.Append(new P.SlideMasterIdList(
                    new P.SlideMasterId { Id = 2147483648, RelationshipId = presentationPart.GetIdOfPart(slideMasterPart) }));
                presentationPart.Presentation.Append(idList);
                presentationPart.Presentation.Append(new P.SlideSize { Cx = 12192000, Cy = 6858000, Type = SlideSizeValues.Screen16x9 });
                presentationPart.Presentation.Append(new P.NotesSize { Cx = 6858000, Cy = 9144000 });
                presentationPart.Presentation.Save();

                return (true, $"Презентация сохранена: {outputPath} ({slides.Count} слайдов)");
            }
            catch (Exception ex)
            {
                return (false, "Ошибка сборки презентации: " + ex.Message);
            }
        }

        private static P.Slide BuildSlide(PresentationSlide src, SlidePart slidePart)
        {
            var tree = new P.ShapeTree(
                new P.NonVisualGroupShapeProperties(
                    new P.NonVisualDrawingProperties { Id = 1, Name = "Root" },
                    new P.NonVisualGroupShapeDrawingProperties(),
                    new ApplicationNonVisualDrawingProperties()),
                new P.GroupShapeProperties(new A.TransformGroup()));

            uint id = 2;

            // Заголовок
            if (!string.IsNullOrWhiteSpace(src.Title))
            {
                tree.Append(TextShape(id++, new[] { src.Title }, 60, 40, 11600000, 900000, 3200, true));
            }

            // Текст: каждый пункт отдельным абзацем — так корректно отображает PowerPoint
            if (src.Bullets.Length > 0)
            {
                var lines = src.Bullets.Select(b => "• " + b).ToArray();
                tree.Append(TextShape(id++, lines, 60, 1300000, 11600000, 4200000, 1600, false));
            }

            // Снимок плана или 3D-вида
            if (!string.IsNullOrWhiteSpace(src.ImagePath) && File.Exists(src.ImagePath))
            {
                try
                {
                    var imagePart = slidePart.AddImagePart(ImagePartType.Png);
                    using (var fs = File.OpenRead(src.ImagePath)) imagePart.FeedData(fs);

                    long maxW = 8600000, maxH = 4800000;
                    long w = maxW, h = maxH;
                    try
                    {
                        using var bmp = SkiaSharp.SKBitmap.Decode(src.ImagePath);
                        if (bmp != null && bmp.Width > 0 && bmp.Height > 0)
                        {
                            double ratio = (double)bmp.Width / bmp.Height;
                            if (ratio >= (double)maxW / maxH) h = (long)(maxW / ratio);
                            else w = (long)(maxH * ratio);
                        }
                    }
                    catch { }

                    tree.Append(PictureShape(id++, slidePart.GetIdOfPart(imagePart), w, h,
                        9600000 - w, 1300000, "Снимок объекта"));
                }
                catch
                {
                    // картинку вставить не удалось — слайд останется с текстом
                }
            }

            return new P.Slide(
                new P.CommonSlideData(tree),
                new P.ColorMapOverride(new A.MasterColorMapping()));
        }

        private static P.Picture PictureShape(uint id, string relationshipId, long cx, long cy, long x, long y, string name)
        {
            return new P.Picture(
                new P.NonVisualPictureProperties(
                    new P.NonVisualDrawingProperties { Id = id, Name = name + id },
                    new P.NonVisualPictureDrawingProperties(new A.PictureLocks { NoChangeAspect = true }),
                    new ApplicationNonVisualDrawingProperties()),
                new P.BlipFill(
                    new A.Blip { Embed = relationshipId },
                    new A.Stretch(new A.FillRectangle())),
                new P.ShapeProperties(
                    new A.Transform2D(
                        new A.Offset { X = x, Y = y },
                        new A.Extents { Cx = cx, Cy = cy }),
                    new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle }));
        }

        private static P.Shape TextShape(uint id, string[] lines, long x, long y, long cx, long cy, int fontSizePt, bool bold)
        {
            var textBody = new P.TextBody(
                new A.BodyProperties { Wrap = A.TextWrappingValues.Square },
                new A.ListStyle());

            foreach (var line in lines)
            {
                var paragraph = new A.Paragraph(
                    new A.Run(
                        new A.RunProperties(new A.SolidFill(new A.RgbColorModelHex { Val = "1F2937" }))
                        { FontSize = fontSizePt * 100, Bold = bold, Language = "ru-RU" },
                        new A.Text(line)),
                    new A.EndParagraphRunProperties { Language = "ru-RU" });
                textBody.Append(paragraph);
            }

            return new P.Shape(
                new P.NonVisualShapeProperties(
                    new P.NonVisualDrawingProperties { Id = id, Name = "TextBox" + id },
                    new P.NonVisualShapeDrawingProperties(new A.ShapeLocks { NoGrouping = true }),
                    new ApplicationNonVisualDrawingProperties()),
                new P.ShapeProperties(
                    new A.Transform2D(
                        new A.Offset { X = x, Y = y },
                        new A.Extents { Cx = cx, Cy = cy }),
                    new A.PresetGeometry(new A.AdjustValueList()) { Preset = A.ShapeTypeValues.Rectangle },
                    new A.NoFill()),
                textBody);
        }

        /// <summary>Собрать набор слайдов по проекту: титул, параметры ТЗ, смета, направления.</summary>
        public static List<PresentationSlide> BuildForProject(
            string objectName, ObjectSpec spec, PitEstimate estimate,
            List<PitLineItem> estimateLines, List<TzTaskRow> tasks,
            string? mapImage, string? view3DImage)
        {
            var slides = new List<PresentationSlide>
            {
                new()
                {
                    Title = string.IsNullOrWhiteSpace(objectName) ? "Проект объекта" : objectName,
                    Bullets = new[]
                    {
                        $"Вид объекта: {spec.ObjectKind}",
                        spec.HasLength ? $"Протяжённость: {spec.LengthMeters:N0} м" : "Протяжённость: уточняется",
                        spec.RoadCategory.Length > 0 ? $"Категория: {spec.RoadCategory}" : "Категория: по проекту",
                        spec.District.Length > 0 ? $"Район: {spec.District}" : "Владивосток, Приморский край"
                    }
                },
                new()
                {
                    Title = "Что предлагаем",
                    Bullets = new[]
                    {
                        "Проектная документация по ПП РФ № 87 с расчётами и обоснованиями",
                        "Инженерные изыскания: геодезия, геология, гидрометеорология, экология",
                        "Переустройство сетей с согласованием балансодержателей",
                        "Комплект для Госэкспертизы: пояснительные записки, ведомости, сметы"
                    }
                }
            };

            if (mapImage != null && File.Exists(mapImage))
                slides.Add(new PresentationSlide { Title = "Ситуационный план", ImagePath = mapImage });

            if (view3DImage != null && File.Exists(view3DImage))
                slides.Add(new PresentationSlide { Title = "3D-модель объекта", ImagePath = view3DImage });

            if (estimate != null)
            {
                slides.Add(new PresentationSlide
                {
                    Title = "Предварительная смета ПИР",
                    Bullets = new[]
                    {
                        $"Итого: {estimate.Total:N0} ₽ ({estimate.TotalThousand:N1} тыс. ₽)",
                        $"Изыскания: геодезия {estimate.GeodesyCost:N0} ₽, бурение {estimate.DrillingCost:N0} ₽",
                        $"Проектные работы: {estimate.DesignCost:N0} ₽",
                        $"Согласования: {estimate.ApprovalsCost:N0} ₽"
                    }
                });
            }

            if (estimateLines.Count > 0)
            {
                slides.Add(new PresentationSlide
                {
                    Title = "Состав затрат",
                    Bullets = estimateLines.Where(l => l.Enabled && l.Amount > 0)
                        .OrderByDescending(l => l.Amount).Take(9)
                        .Select(l => $"{l.Name} — {l.Amount:N0} ₽").ToArray()
                });
            }

            if (tasks.Count > 0)
            {
                slides.Add(new PresentationSlide
                {
                    Title = "Направления и ответственные",
                    Bullets = tasks.GroupBy(t => t.Direction)
                        .Select(g => $"{g.Key}: {g.First().Responsible} ({g.First().Organization})").Take(8).ToArray()
                });

                slides.Add(new PresentationSlide
                {
                    Title = "Сроки",
                    Bullets = new[]
                    {
                        $"Задач в плане: {tasks.Count}",
                        $"Максимальный срок: {tasks.Max(t => t.DueDays)} дней",
                        $"Организаций задействовано: {tasks.Select(t => t.Organization).Distinct().Count()}"
                    }
                });
            }

            slides.Add(new PresentationSlide { Title = "Спасибо за внимание", Bullets = DefaultBullets });
            return slides;
        }
    }
}
