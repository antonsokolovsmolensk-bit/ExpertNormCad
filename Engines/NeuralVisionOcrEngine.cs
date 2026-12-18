using OpenCvSharp;
#if PADDLE_OCR
using Sdcb.PaddleInference;
using Sdcb.PaddleOCR;
using Sdcb.PaddleOCR.Models;
using Sdcb.PaddleOCR.Models.Local;
#endif
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Data.Pdf;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;
using Windows.Storage.Streams;

namespace ExpertNormCAD.Engines
{
    public static class NeuralVisionOcrEngine
    {
#if PADDLE_OCR
        private static bool _paddleInitFailed;
#endif

        private sealed record CachedOcrEntry(int MaxPages, string EngineName, string Text);

        // Кэш в памяти на текущий сеанс по ключу (имя файла без пути + размер в байтах)
        private static readonly ConcurrentDictionary<string, CachedOcrEntry> _memoryCache = new(StringComparer.OrdinalIgnoreCase);

        private static readonly string _diskCacheDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ExpertNormCAD",
            "OcrCache");

        static NeuralVisionOcrEngine()
        {
            // Ограничение потоков нативных библиотек: иначе PaddleOCR/MKL/OpenMP
            // занимают все ядра и ЦП уходит в 98% при разборе папки.
            Environment.SetEnvironmentVariable("OMP_NUM_THREADS", "4");
            Environment.SetEnvironmentVariable("MKL_NUM_THREADS", "4");
            Environment.SetEnvironmentVariable("OPENBLAS_NUM_THREADS", "4");
        }

#if PADDLE_OCR
        public static string ActiveEngineName { get; private set; } = "Нейросеть PaddleOCR (CyrillicV3) + OpenCV";
#else
        public static string ActiveEngineName { get; private set; } = "Windows.Media.Ocr (высокое разрешение 250 DPI)";
#endif

        /// <summary>
        /// Очищает сеансовый и дисковый кэш OCR (при необходимости принудительного перераспознавания).
        /// </summary>
        public static void ClearCache(bool includeDisk = false)
        {
            _memoryCache.Clear();
            if (includeDisk && Directory.Exists(_diskCacheDir))
            {
                try
                {
                    foreach (var f in Directory.GetFiles(_diskCacheDir, "*.ocr"))
                        File.Delete(f);
                }
                catch { }
            }
        }

        private static string BuildCacheKey(FileInfo fi)
        {
            return $"{fi.Name.ToLowerInvariant()}|{fi.Length}";
        }

        private static string GetDiskCacheFilePath(FileInfo fi, int maxPages)
        {
            string raw = $"{fi.Name.ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|p{maxPages}";
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
            string hex = Convert.ToHexString(hash)[..24];
            return Path.Combine(_diskCacheDir, $"{hex}.ocr");
        }

        private static bool TryGetCachedOcr(string pdfPath, int maxPages, out CachedOcrEntry? entry)
        {
            entry = null;
            try
            {
                var fi = new FileInfo(pdfPath);
                if (!fi.Exists) return false;

                string memKey = BuildCacheKey(fi);
                if (_memoryCache.TryGetValue(memKey, out var memEntry) && memEntry != null && memEntry.MaxPages >= maxPages)
                {
                    entry = memEntry;
                    return true;
                }

                string diskFile = GetDiskCacheFilePath(fi, maxPages);
                if (File.Exists(diskFile))
                {
                    string[] lines = File.ReadAllLines(diskFile, Encoding.UTF8);
                    if (lines.Length >= 2)
                    {
                        string engine = lines[0];
                        string text = string.Join(Environment.NewLine, lines.Skip(1));
                        var restored = new CachedOcrEntry(maxPages, engine, text);
                        _memoryCache[memKey] = restored;
                        entry = restored;
                        return true;
                    }
                }
            }
            catch
            {
                // Ошибка чтения кэша не должна блокировать распознавание
            }
            return false;
        }

        private static void SaveCachedOcr(string pdfPath, int maxPages, string engineName, string text)
        {
            try
            {
                var fi = new FileInfo(pdfPath);
                if (!fi.Exists) return;

                string memKey = BuildCacheKey(fi);
                var entry = new CachedOcrEntry(maxPages, engineName, text);
                _memoryCache.AddOrUpdate(
                    memKey,
                    entry,
                    (_, existing) => existing.MaxPages >= maxPages ? existing : entry);

                Directory.CreateDirectory(_diskCacheDir);
                string diskFile = GetDiskCacheFilePath(fi, maxPages);
                File.WriteAllText(diskFile, engineName + Environment.NewLine + text, new UTF8Encoding(true));
            }
            catch
            {
                // Игнорируем ошибки записи на диск (например, при нехватке прав)
            }
        }

#if PADDLE_OCR
        /// <summary>
        /// Создаёт нативный предиктор PaddleOCR на один PDF. Кэш предиктора не держим специально:
        /// MKLDNN выделяет гигабайты C++ памяти, и освободить их можно только Dispose().
        /// Инициализация занимает ~0,4 с — на фоне минут распознавания это несущественно.
        /// </summary>
        private static PaddleOcrAll? CreatePaddleOrNull()
        {
            if (_paddleInitFailed) return null;
            try
            {
                FullOcrModel model = LocalFullModels.CyrillicV3;
                return new PaddleOcrAll(model, PaddleDevice.Mkldnn(cpuMathThreadCount: 4))
                {
                    AllowRotateDetection = false,
                    Enable180Classification = false
                };
            }
            catch (Exception ex)
            {
                _paddleInitFailed = true;
                SessionBlackBoxLogger.LogWarning("Машинное зрение", $"Инициализация PaddleOCR не удалась, переход на Windows OCR: {ex.Message}");
                return null;
            }
        }

#endif

        public static string ExtractTextWithVision(string pdfPath, int maxPages, CancellationToken ct)
        {
            if (TryGetCachedOcr(pdfPath, maxPages, out var cached) && cached != null)
            {
                ActiveEngineName = cached.EngineName;
                SessionBlackBoxLogger.Log("Машинное зрение", $"Кэш OCR (дубль/повтор): {Path.GetFileName(pdfPath)} ({cached.Text.Length} симв.)");
                return cached.Text;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            SessionBlackBoxLogger.Log("Машинное зрение", $"Запуск распознавания PDF: {Path.GetFileName(pdfPath)} (до {maxPages} стр.)");

#if PADDLE_OCR
            using var paddle = CreatePaddleOrNull();
            if (paddle != null)
            {
                try
                {
                    ActiveEngineName = "Нейросеть PaddleOCR (CyrillicV3) + OpenCV";
                    // Тяжёлый цикл — в фоновом потоке пула, без UI SynchronizationContext.
                    string text = Task.Run(() => ExtractWithPaddleAndOpenCv(paddle, pdfPath, maxPages, ct))
                        .GetAwaiter().GetResult();
                    sw.Stop();
                    SessionBlackBoxLogger.LogStep("Машинное зрение", $"PaddleOCR завершил {Path.GetFileName(pdfPath)}: {text.Length} симв.", sw.Elapsed.TotalMilliseconds);
                    SaveCachedOcr(pdfPath, maxPages, ActiveEngineName, text);
                    return text;
                }
                catch (Exception ex)
                {
                    _paddleInitFailed = true;
                    SessionBlackBoxLogger.LogWarning("Машинное зрение", $"Сбой PaddleOCR на {Path.GetFileName(pdfPath)}, переключаюсь на Windows OCR: {ex.Message}");
                }
            }

#endif

            ActiveEngineName = "Windows.Media.Ocr (высокое разрешение 250 DPI)";
            string winText = Task.Run(() => ExtractHighDpiWindowsOcr(pdfPath, maxPages, ct))
                .GetAwaiter().GetResult();
            sw.Stop();
            SessionBlackBoxLogger.LogStep("Машинное зрение", $"Windows OCR завершил {Path.GetFileName(pdfPath)}: {winText.Length} симв.", sw.Elapsed.TotalMilliseconds);
            SaveCachedOcr(pdfPath, maxPages, ActiveEngineName, winText);
            return winText;
        }

        private static readonly Lazy<OcrEngine?> _winOcrEngine = new(() =>
        {
            try
            {
                var ruLang = new Language("ru-RU");
                if (OcrEngine.IsLanguageSupported(ruLang))
                    return OcrEngine.TryCreateFromLanguage(ruLang);
                return OcrEngine.TryCreateFromUserProfileLanguages();
            }
            catch
            {
                return null;
            }
        });

        /// <summary>
        /// Второй контрольный движок (встроенный Windows OCR с автоопределением угла поворота).
        /// Вызывается, если PaddleOCR на повёрнутом листе/штампе выдал много кракозябр.
        /// </summary>
        private static string TryRecognizeWithWindowsOcr(byte[] pngBytes)
        {
            var engine = _winOcrEngine.Value;
            if (engine == null || pngBytes == null || pngBytes.Length == 0)
                return string.Empty;

            try
            {
                using var ms = new MemoryStream(pngBytes);
                var ras = ms.AsRandomAccessStream();
                var decoder = BitmapDecoder.CreateAsync(ras).AsTask().GetAwaiter().GetResult();
                using var softBmp = decoder.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied).AsTask().GetAwaiter().GetResult();

                var result = engine.RecognizeAsync(softBmp).AsTask().GetAwaiter().GetResult();
                if (result == null || result.Lines == null || result.Lines.Count == 0)
                    return string.Empty;

                var sb = new StringBuilder();
                foreach (var line in result.Lines)
                {
                    if (!string.IsNullOrWhiteSpace(line.Text))
                        sb.AppendLine(line.Text.Trim());
                }
                return sb.ToString();
            }
            catch
            {
                return string.Empty;
            }
        }

        public sealed class OcrAuditStats
        {
            public int TotalPagesScanned;
            public int DecryptedTokensCount;
            public int StampStripsReadCount;
            public int RotatedPagesRecoveredCount;
            public int UnreadableLinesDroppedCount;
            public readonly List<string> LowReadabilityPages = new();
        }

        private static readonly System.Threading.AsyncLocal<OcrAuditStats?> _currentFileOcrStats = new();

        public static OcrAuditStats BeginFileOcrStats()
        {
            var stats = new OcrAuditStats();
            _currentFileOcrStats.Value = stats;
            return stats;
        }

        public static OcrAuditStats? EndFileOcrStats()
        {
            var s = _currentFileOcrStats.Value;
            _currentFileOcrStats.Value = null;
            return s;
        }

        private static readonly Regex RxKnownLatinTerms = new(
            @"^(?:PDF|DWG|DXF|XML|OCR|CAD|BIM|SCAD|GEO5|MIDAS|A14|HK-80|НК-80|pH|CO|NO2|SO2|GPS|WGS|МСК)$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Dictionary<char, char> _latinToCyrillicLookalikes = new()
        {
            ['A'] = 'А', ['a'] = 'а', ['B'] = 'В', ['C'] = 'С', ['c'] = 'с',
            ['E'] = 'Е', ['e'] = 'е', ['H'] = 'Н', ['K'] = 'К', ['k'] = 'к',
            ['M'] = 'М', ['O'] = 'О', ['o'] = 'о', ['P'] = 'Р', ['p'] = 'р',
            ['T'] = 'Т', ['X'] = 'Х', ['x'] = 'х', ['y'] = 'у', ['u'] = 'и',
            ['n'] = 'п', ['m'] = 'т', ['b'] = 'ь'
        };

        /// <summary>
        /// Дешифрует смешанные латино-кириллические токены (оптические двойники шрифта ISOCPEUR)
        /// и очищает только полностью невосстановимый графический шум рамки.
        /// </summary>
        public static string DecryptAndCleanOcrLine(string line, OcrAuditStats? stats = null)
        {
            if (string.IsNullOrWhiteSpace(line)) return string.Empty;

            var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var restoredWords = new List<string>(words.Length);

            foreach (var w in words)
            {
                if (RxKnownLatinTerms.IsMatch(w))
                {
                    restoredWords.Add(w);
                    continue;
                }

                bool hasCyr = w.Any(c => (c >= 'А' && c <= 'я') || c == 'Ё' || c == 'ё');
                bool hasLat = w.Any(c => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'));

                if (hasCyr && hasLat)
                {
                    var sb = new StringBuilder(w.Length);
                    foreach (char ch in w)
                        sb.Append(_latinToCyrillicLookalikes.TryGetValue(ch, out char cyr) ? cyr : ch);
                    restoredWords.Add(sb.ToString());
                    if (stats != null) stats.DecryptedTokensCount++;
                }
                else
                {
                    restoredWords.Add(w);
                }
            }

            string result = string.Join(" ", restoredWords);
            if (PreExpertiseFullAuditExtension.IsNoisyOcrArtifact(result, 0.45))
            {
                if (stats != null) stats.UnreadableLinesDroppedCount++;
                return string.Empty;
            }

            return result;
        }


        /// <summary>
        /// Поворачивает изображение страницы (90° или 270°) для дешифровки повёрнутых листов и боковых штампов ГОСТ.
        /// </summary>
        private static byte[] RotatePngBytes(byte[] pngBytes, OpenCvSharp.RotateFlags rotateFlag)
        {
            using var src = OpenCvSharp.Cv2.ImDecode(pngBytes, OpenCvSharp.ImreadModes.Color);
            if (src.Empty()) return Array.Empty<byte>();
            using var dst = new OpenCvSharp.Mat();
            OpenCvSharp.Cv2.Rotate(src, dst, rotateFlag);
            return dst.ToBytes(".png");
        }

        /// <summary>
        /// Вырезает левый боковой штамп ГОСТ (10% ширины листа) и поворачивает на 90° по часовой,
        /// чтобы прочитать Инв. №, подписи и даты из рамки.
        /// </summary>
        private static byte[] ExtractAndRotateLeftStampPng(byte[] pngBytes)
        {
            using var src = OpenCvSharp.Cv2.ImDecode(pngBytes, OpenCvSharp.ImreadModes.Color);
            if (src.Empty() || src.Width < 200 || src.Height < 200) return Array.Empty<byte>();

            int stripWidth = Math.Max(80, (int)(src.Width * 0.10));
            var roi = new OpenCvSharp.Rect(0, 0, stripWidth, src.Height);
            using var cropped = new OpenCvSharp.Mat(src, roi);
            using var rotated = new OpenCvSharp.Mat();
            OpenCvSharp.Cv2.Rotate(cropped, rotated, OpenCvSharp.RotateFlags.Rotate90Clockwise);
            return rotated.ToBytes(".png");
        }

        /// <summary>Очищает текст построчно с дешифровкой оптических двойников; возвращает долю читаемых строк.</summary>
        private static string SanitizeWithDecrypt(string rawText, out double cleanLineRatio)
        {
            cleanLineRatio = 0.0;
            if (string.IsNullOrWhiteSpace(rawText)) return string.Empty;

            var lines = rawText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return string.Empty;

            var goodLines = new List<string>(lines.Length);
            foreach (var rawLine in lines)
            {
                string cleaned = DecryptAndCleanOcrLine(rawLine.Trim());
                if (!string.IsNullOrWhiteSpace(cleaned))
                    goodLines.Add(cleaned);
            }

            cleanLineRatio = (double)goodLines.Count / lines.Length;
            return string.Join(Environment.NewLine, goodLines);
        }

        /// <summary>
        /// Сравнивает PaddleOCR с системным Windows OCR: при низком качестве проверяет поворот 0°/90°/270°
        /// и дополнительно дочитывает левый боковой штамп ГОСТ.
        /// </summary>
        public static string ChooseBestCleanOcrText(string rawPaddleText, byte[]? pagePngBytes = null, int pageNumber = 1, string? sourceFileName = null)
        {
            var stats = _currentFileOcrStats.Value;
            if (stats != null) stats.TotalPagesScanned++;

            string cleanPaddle = SanitizeOcrText(rawPaddleText, out double paddleQuality, stats);
            string bestText = cleanPaddle;
            double bestQuality = paddleQuality;

            // 1. Резервный движок — только если лист явно зашумлён (< 0.45) или почти пуст (< 80 симв.)
            if ((bestQuality < 0.45 || bestText.Length < 80) && pagePngBytes != null && pagePngBytes.Length > 0)
            {
                string rawWin = TryRecognizeWithWindowsOcr(pagePngBytes);
                if (!string.IsNullOrWhiteSpace(rawWin))
                {
                    string cleanWin = SanitizeOcrText(rawWin, out double winQuality, null);
                    if (cleanWin.Length > bestText.Length * 1.15 && winQuality >= bestQuality)
                    {
                        bestText = cleanWin;
                        bestQuality = winQuality;
                    }
                }

                // 2. Страница всё ещё не читается — вероятно, скан боком: проверяем 90° и 270°
                if (bestQuality < 0.40 && bestText.Length < 120)
                {
                    foreach (var rot in new[] { OpenCvSharp.RotateFlags.Rotate90Clockwise, OpenCvSharp.RotateFlags.Rotate90Counterclockwise })
                    {
                        byte[] rotBytes = RotatePngBytes(pagePngBytes, rot);
                        if (rotBytes.Length == 0) continue;

                        string rotRaw = TryRecognizeWithWindowsOcr(rotBytes);
                        string rotClean = SanitizeOcrText(rotRaw, out double rotQ, null);
                        if (rotClean.Length > bestText.Length * 1.25 && rotQ >= 0.45)
                        {
                            bestText = rotClean;
                            bestQuality = rotQ;
                            if (stats != null) stats.RotatedPagesRecoveredCount++;
                            break;
                        }
                    }
                }
            }

            // 3. Боковой штамп ГОСТ — только на первых двух страницах тома
            if (pageNumber <= 2 && pagePngBytes != null && pagePngBytes.Length > 0)
            {
                byte[] stampBytes = ExtractAndRotateLeftStampPng(pagePngBytes);
                if (stampBytes.Length > 0)
                {
                    string stampRaw = TryRecognizeWithWindowsOcr(stampBytes);
                    string stampClean = SanitizeOcrText(stampRaw, out _, null);
                    if (!string.IsNullOrWhiteSpace(stampClean) && stampClean.Length >= 8)
                    {
                        bestText = bestText + Environment.NewLine + "[Боковой штамп ГОСТ]: " + stampClean;
                        if (stats != null) stats.StampStripsReadCount++;
                    }
                }
            }

            if (stats != null && (bestQuality < 0.45 || bestText.Length < 40))
            {
                stats.LowReadabilityPages.Add($"{sourceFileName ?? "PDF"} стр. {pageNumber} (читаемость {bestQuality:P0})");
            }

            return bestText;
        }


        /// <summary>
        /// Удаляет из распознанного текста строки-кракозябры (боковые вертикальные рамки,
        /// смешанную кириллицу/латиницу, бессмысленные наборы согласных).
        /// </summary>
        public static string SanitizeOcrText(string rawText, out double cleanLineRatio, OcrAuditStats? stats = null)
        {
            cleanLineRatio = 0.0;
            if (string.IsNullOrWhiteSpace(rawText)) return string.Empty;

            var lines = rawText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return string.Empty;

            var goodLines = new List<string>(lines.Length);
            foreach (var rawLine in lines)
            {
                string line = rawLine.Trim();
                if (line.Length < 2) continue;

                string decrypted = DecryptAndCleanOcrLine(line, stats);
                if (!string.IsNullOrEmpty(decrypted))
                    goodLines.Add(decrypted);
            }

            cleanLineRatio = (double)goodLines.Count / lines.Length;
            return string.Join(Environment.NewLine, goodLines);
        }


        private const string OcrPageCacheVersion = "page-v1";

        /// <summary>Путь к кэшу одной страницы: (файл + размер + дата + номер страницы + версия).</summary>
        private static string GetPageCachePath(string pdfPath, int pageIndex)
        {
            try
            {
                var fi = new FileInfo(pdfPath);
                string raw = $"{pdfPath.ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{pageIndex}|{OcrPageCacheVersion}";
                byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "ExpertNormCAD", "PageOcrCache_v1");
                Directory.CreateDirectory(dir);
                return Path.Combine(dir, Convert.ToHexString(hash)[..24] + ".txt.gz");
            }
            catch
            {
                return string.Empty;
            }
        }

#if PADDLE_OCR
        private static string ExtractWithPaddleAndOpenCv(PaddleOcrAll paddle, string pdfPath, int maxPages, CancellationToken ct)
        {
            var sb = new StringBuilder();
            var file = StorageFile.GetFileFromPathAsync(Path.GetFullPath(pdfPath)).AsTask().GetAwaiter().GetResult();
            var pdfDoc = PdfDocument.LoadFromFileAsync(file).AsTask().GetAwaiter().GetResult();
            uint count = Math.Min(pdfDoc.PageCount, (uint)maxPages);

            for (uint i = 0; i < count; i++)
            {
                ct.ThrowIfCancellationRequested();
                using var page = pdfDoc.GetPage(i);
                using var stream = new InMemoryRandomAccessStream();
                // Длинная сторона не больше 960 px: PaddleOCR всё равно ужимает вход,
                // а лишние пиксели только жгут время. Коэффициент общий, чтобы не рвать пропорции.
                double longSide = Math.Max(page.Size.Width, page.Size.Height);
                double renderScale = Math.Min(1.25, 960.0 / Math.Max(1.0, longSide));
                var opts = new PdfPageRenderOptions
                {
                    DestinationWidth = (uint)Math.Max(1, Math.Round(page.Size.Width * renderScale)),
                    DestinationHeight = (uint)Math.Max(1, Math.Round(page.Size.Height * renderScale))
                };
                page.RenderToStreamAsync(stream, opts).AsTask().GetAwaiter().GetResult();

                byte[] pngBytes = new byte[stream.Size];
                using (var reader = new DataReader(stream.GetInputStreamAt(0)))
                {
                    reader.LoadAsync((uint)stream.Size).AsTask().GetAwaiter().GetResult();
                    reader.ReadBytes(pngBytes);
                }

                // Постраничный кэш: при смене лимитов, тега политики или повторном аудите
                // заново распознаются только новые страницы.
                string pageCachePath = GetPageCachePath(pdfPath, (int)i + 1);
                if (!string.IsNullOrEmpty(pageCachePath) && File.Exists(pageCachePath))
                {
                    try
                    {
                        string cachedPage;
                        using (var cfs = File.OpenRead(pageCachePath))
                        using (var cgz = new System.IO.Compression.GZipStream(cfs, System.IO.Compression.CompressionMode.Decompress))
                        using (var csr = new StreamReader(cgz, Encoding.UTF8))
                            cachedPage = csr.ReadToEnd();
                        if (!string.IsNullOrWhiteSpace(cachedPage))
                        {
                            sb.AppendLine($"--- Страница {i + 1} (PaddleOCR/WindowsOCR) ---");
                            sb.AppendLine(cachedPage);
                            continue;
                        }
                    }
                    catch { }
                }

                using var rawMat = Cv2.ImDecode(pngBytes, ImreadModes.Color);
                if (rawMat.Empty()) continue;

                using var gray = new Mat();
                Cv2.CvtColor(rawMat, gray, ColorConversionCodes.BGR2GRAY);
                using var clahe = Cv2.CreateCLAHE(clipLimit: 2.0, tileGridSize: new Size(8, 8));
                using var enhancedGray = new Mat();
                clahe.Apply(gray, enhancedGray);
                using var bgrReady = new Mat();
                Cv2.CvtColor(enhancedGray, bgrReady, ColorConversionCodes.GRAY2BGR);

                // Лок больше не нужен: у каждого вызова свой экземпляр PaddleOcrAll,
                // поэтому распознавание разных PDF может идти параллельно.
                PaddleOcrResult result = paddle.Run(bgrReady);

                List<string> orderedLines;
                try
                {
                    orderedLines = result.Regions
                        .OrderBy(r => Math.Round(r.Rect.Center.Y / 14.0))
                        .ThenBy(r => r.Rect.Center.X)
                        .Select(r => r.Text)
                        .Where(t => !string.IsNullOrWhiteSpace(t))
                        .ToList();
                }
                finally
                {
                    (result as IDisposable)?.Dispose();
                }

                if (orderedLines.Count > 0)
                {
                    // Санитарная очистка + при низком качестве выбор второго движка (Windows OCR)
                    string pageText = string.Join(" ", orderedLines);
                    string cleanPage = ChooseBestCleanOcrText(pageText, pngBytes, (int)i + 1, Path.GetFileName(pdfPath));
                    if (!string.IsNullOrWhiteSpace(cleanPage))
                    {
                        sb.AppendLine($"--- Страница {i + 1} (PaddleOCR/WindowsOCR) ---");
                        sb.AppendLine(cleanPage);

                        if (!string.IsNullOrEmpty(pageCachePath))
                        {
                            try
                            {
                                using var wfs = File.Create(pageCachePath);
                                using var wgz = new System.IO.Compression.GZipStream(wfs, System.IO.Compression.CompressionLevel.Fastest);
                                using var wsw = new StreamWriter(wgz, Encoding.UTF8);
                                wsw.Write(cleanPage);
                            }
                            catch { }
                        }
                    }
                }

                if ((i + 1) % 10 == 0)
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                }
            }

            return sb.ToString();
        }

#endif

        private static string ExtractHighDpiWindowsOcr(string pdfPath, int maxPages, CancellationToken ct)
        {
            var sb = new StringBuilder();
            try
            {
                var ocrEngine = OcrEngine.TryCreateFromLanguage(new Language("ru"))
                                ?? OcrEngine.TryCreateFromUserProfileLanguages();
                if (ocrEngine == null) return string.Empty;

                var file = StorageFile.GetFileFromPathAsync(Path.GetFullPath(pdfPath)).AsTask().GetAwaiter().GetResult();
                var pdfDoc = PdfDocument.LoadFromFileAsync(file).AsTask().GetAwaiter().GetResult();
                uint count = Math.Min(pdfDoc.PageCount, (uint)maxPages);

                for (uint i = 0; i < count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    using var page = pdfDoc.GetPage(i);
                    using var stream = new InMemoryRandomAccessStream();

                    var opts = new PdfPageRenderOptions
                    {
                        DestinationWidth = (uint)Math.Min(3200, page.Size.Width * 2.4),
                        DestinationHeight = (uint)Math.Min(4500, page.Size.Height * 2.4)
                    };
                    page.RenderToStreamAsync(stream, opts).AsTask().GetAwaiter().GetResult();

                    var decoder = BitmapDecoder.CreateAsync(stream).AsTask().GetAwaiter().GetResult();
                    var softBmp = decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied)
                        .AsTask().GetAwaiter().GetResult();

                    var ocrResult = ocrEngine.RecognizeAsync(softBmp).AsTask().GetAwaiter().GetResult();
                    if (!string.IsNullOrWhiteSpace(ocrResult.Text))
                    {
                        sb.AppendLine($"--- Страница {i + 1} ---");
                        sb.AppendLine(ocrResult.Text);
                    }
                    softBmp?.Dispose();
                }
            }
            catch (Exception ex)
            {
                SessionBlackBoxLogger.LogWarning("Машинное зрение", $"Ошибка OCR для {Path.GetFileName(pdfPath)}: {ex.Message}");
            }
            return sb.ToString();
        }
    }
}
