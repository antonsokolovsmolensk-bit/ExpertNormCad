using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Data.Pdf;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;
using Windows.Storage.Streams;

namespace ExpertNormCAD.Engines
{
    public static class WindowsPdfOcrEngine
    {
        private static readonly string CacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ExpertNormCAD", "OcrCache");

        public static string ExtractTextFromScannedPdf(string pdfPath, int maxPages, CancellationToken ct)
        {
            if (!File.Exists(pdfPath)) return string.Empty;
            try
            {
                Directory.CreateDirectory(CacheDir);
                var fi = new FileInfo(pdfPath);
                string keyRaw = $"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{maxPages}";
                string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyRaw)))[..16];
                string cacheFile = Path.Combine(CacheDir, $"{hash}.txt");

                if (File.Exists(cacheFile))
                    return File.ReadAllText(cacheFile, Encoding.UTF8);

                string text = Task.Run(() => RunOcrAsync(pdfPath, maxPages, ct), ct).GetAwaiter().GetResult();
                if (!string.IsNullOrWhiteSpace(text))
                    File.WriteAllText(cacheFile, text, Encoding.UTF8);

                return text;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static async Task<string> RunOcrAsync(string pdfPath, int maxPages, CancellationToken ct)
        {
            var lang = new Language("ru-RU");
            var ocrEngine = OcrEngine.TryCreateFromLanguage(lang) ?? OcrEngine.TryCreateFromUserProfileLanguages();
            if (ocrEngine == null) return string.Empty;

            var file = await StorageFile.GetFileFromPathAsync(pdfPath);
            var pdfDoc = await PdfDocument.LoadFromFileAsync(file);
            uint pagesToRead = Math.Min(pdfDoc.PageCount, (uint)Math.Max(1, maxPages));

            var sb = new StringBuilder();
            for (uint p = 0; p < pagesToRead; p++)
            {
                ct.ThrowIfCancellationRequested();
                using var page = pdfDoc.GetPage(p);
                using var stream = new InMemoryRandomAccessStream();

                var renderOptions = new PdfPageRenderOptions
                {
                    DestinationWidth = (uint)Math.Min(1350, Math.Max(900, page.Size.Width * 1.5))
                };

                await page.RenderToStreamAsync(stream, renderOptions);
                stream.Seek(0);

                var decoder = await BitmapDecoder.CreateAsync(stream);
                using var softwareBitmap = await decoder.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);

                var ocrResult = await ocrEngine.RecognizeAsync(softwareBitmap);
                if (!string.IsNullOrWhiteSpace(ocrResult.Text))
                {
                    sb.AppendLine($" [Стр.{p + 1} OCR] {ocrResult.Text}");
                }
            }

            return sb.ToString();
        }
    }
}
