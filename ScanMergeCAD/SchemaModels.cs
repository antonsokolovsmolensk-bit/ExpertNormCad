using FrankenPlan;
using OpenCvSharp;
using PDFtoImage;
using SkiaSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FrankenPlan
{
    public class SheetFormatInfo
    {
        public string Name { get; set; } = "";
        public double WidthMm { get; set; }
        public double HeightMm { get; set; }

        public override string ToString() => Name;

        public static List<SheetFormatInfo> GetStandardFormats() => new()
        {
            new SheetFormatInfo { Name = "Авто (по факту сшивки)", WidthMm = 0, HeightMm = 0 },
            new SheetFormatInfo { Name = "А4 (210 × 297 мм)", WidthMm = 210, HeightMm = 297 },
            new SheetFormatInfo { Name = "А4×3 (297 × 630 мм) — длинный ГОСТ", WidthMm = 630, HeightMm = 297 },
new SheetFormatInfo { Name = "А4×4 (297 × 841 мм) — длинный ГОСТ", WidthMm = 841, HeightMm = 297 },
new SheetFormatInfo { Name = "А4×5 (297 × 1051 мм) — длинный ГОСТ", WidthMm = 1051, HeightMm = 297 },
new SheetFormatInfo { Name = "А4×6 (297 × 1261 мм) — длинный ГОСТ", WidthMm = 1261, HeightMm = 297 },
new SheetFormatInfo { Name = "А3×3 (420 × 891 мм) — длинный ГОСТ", WidthMm = 891, HeightMm = 420 },
new SheetFormatInfo { Name = "А3×4 (420 × 1189 мм) — длинный ГОСТ", WidthMm = 1189, HeightMm = 420 },

            new SheetFormatInfo { Name = "А3 (297 × 420 мм)", WidthMm = 297, HeightMm = 420 },
            new SheetFormatInfo { Name = "А2 (420 × 594 мм)", WidthMm = 420, HeightMm = 594 },
            new SheetFormatInfo { Name = "А1 (594 × 841 мм)", WidthMm = 594, HeightMm = 841 },
            new SheetFormatInfo { Name = "А0 (841 × 1189 мм)", WidthMm = 841, HeightMm = 1189 },
            new SheetFormatInfo { Name = "А0×2 (1189 × 1682 мм)", WidthMm = 1189, HeightMm = 1682 }
            };
   

    public (int WidthPx, int HeightPx) GetPixelSize(int dpi, bool isLandscape)
        {
            double wMm = isLandscape ? Math.Max(WidthMm, HeightMm) : Math.Min(WidthMm, HeightMm);
            double hMm = isLandscape ? Math.Min(WidthMm, HeightMm) : Math.Max(WidthMm, HeightMm);
            int wPx = (int)Math.Round((wMm / 25.4) * dpi);
            int hPx = (int)Math.Round((hMm / 25.4) * dpi);
            return (wPx, hPx);
        }

    };
    }

    public class SchemaFragment : IDisposable
    {
        public int Index { get; set; }
        public string SourceName { get; set; } = "";
        public Mat Image { get; set; } = new();

        public void Dispose()
        {
            Image?.Dispose();
        }
    }

    public class StitchResult
    {
        public bool Success { get; set; }
        public string Message { get; set; } = "";
        public Mat StitchedImage { get; set; } = new();
        public List<int> FailedFragmentIndices { get; set; } = new();
        public List<double> LayerOffsetsX { get; set; } = new();
        public List<double> LayerOffsetsY { get; set; } = new();
        public List<double> LayerAnglesDeg { get; set; } = new();
    }


    public class PlacedLayer
    {
        public SchemaFragment Fragment { get; set; } = null!;
        public bool IsPlaced { get; set; }
        public double OffsetX { get; set; }
        public double OffsetY { get; set; }
        public double AngleDeg { get; set; }

        public PlacedLayer CloneState() => new()
        {
            Fragment = this.Fragment,
            IsPlaced = this.IsPlaced,
            OffsetX = this.OffsetX,
            OffsetY = this.OffsetY,
            AngleDeg = this.AngleDeg
        };
    }

    public class StitchHistorySnapshot
    {
        public string Description { get; set; } = "";
        public List<PlacedLayer> Layers { get; set; } = new();
    }

    public static class DocumentLoader
    {
        public static List<SchemaFragment> LoadAll(IEnumerable<string> paths, int dpi = 200)
        {
            var result = new List<SchemaFragment>();
            foreach (var path in paths)
            {
                if (!File.Exists(path)) continue;
                string ext = Path.GetExtension(path).ToLowerInvariant();
                string name = Path.GetFileName(path);

                if (ext == ".pdf")
                {
                    byte[] pdfBytes = File.ReadAllBytes(path);
                    int pageCount = Conversion.GetPageCount(pdfBytes);
                    var options = new RenderOptions(Dpi: dpi);

                    for (int p = 0; p < pageCount; p++)
                    {
                        using SKBitmap skBmp = Conversion.ToImage(pdfBytes, page: p, options: options);
                        using SKData encoded = skBmp.Encode(SKEncodedImageFormat.Png, 100);
                        Mat mat = Cv2.ImDecode(encoded.ToArray(), ImreadModes.Color);
                        result.Add(new SchemaFragment
                        {
                            SourceName = $"{name} [стр.{p + 1}]",
                            Image = mat
                        });
                    }
                }
                else
                {
                    Mat mat = Cv2.ImRead(path, ImreadModes.Color);
                    if (!mat.Empty())
                    {
                        result.Add(new SchemaFragment
                        {
                            SourceName = name,
                            Image = mat
                        });
                    }
                }
            }
            return result;
        }
    }

    public static class PdfExporter
    {
    public static void SaveMatAsPdf(
Mat bgrMat, string outputPdfPath,
SheetFormatInfo? format, int dpi)

    {
        bool isLand = bgrMat.Width >= bgrMat.Height;
            double wMm, hMm;

            if (format != null && format.WidthMm > 0 && format.HeightMm > 0)
            {
                wMm = isLand ? Math.Max(format.WidthMm, format.HeightMm)
                             : Math.Min(format.WidthMm, format.HeightMm);
                hMm = isLand ? Math.Min(format.WidthMm, format.HeightMm)
                             : Math.Max(format.WidthMm, format.HeightMm);
            }
            else
            {
                wMm = (bgrMat.Width / (double)dpi) * 25.4;
                hMm = (bgrMat.Height / (double)dpi) * 25.4;
            }

            float ptW = (float)(wMm * 72.0 / 25.4);
            float ptH = (float)(hMm * 72.0 / 25.4);

            var meta = new SKDocumentPdfMetadata
            {
                Title = Path.GetFileNameWithoutExtension(outputPdfPath),
                Author = "Anton Sokolov (Gorynych)",
                Creator = "ScanMerge CAD v1.0",
                Producer = "ScanMerge CAD PDF Engine",
                Creation = DateTime.Now,
                Modified = DateTime.Now,
                EncodingQuality = 100,
                RasterDpi = Math.Max(dpi, 300)
            };

            byte[] pngBytes = bgrMat.ToBytes(".png");
            using var encodedData = SKData.CreateCopy(pngBytes);
            using var img = SKImage.FromEncodedData(encodedData);

            using var fs = File.OpenWrite(outputPdfPath);
            using var doc = SKDocument.CreatePdf(fs, meta);
            using var canvas = doc.BeginPage(ptW, ptH);

            var rect = new SKRect(0, 0, ptW, ptH);
            canvas.DrawImage(img, rect);

            doc.EndPage();
            doc.Close();
        }
    }

