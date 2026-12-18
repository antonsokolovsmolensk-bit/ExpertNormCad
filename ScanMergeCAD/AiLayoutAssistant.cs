using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using OpenCvSharp;

namespace FrankenPlan
{
    public class AiFragmentHint
    {
        public int Index { get; set; }
        public int RotateClockwiseDeg { get; set; }
        public int NeighborIndex { get; set; }
        public string RelativePosition { get; set; } = "";
    }

    public class AiLayoutAssistant
    {
        private static readonly HttpClient _http;

        static AiLayoutAssistant()
        {
            // Игнорируем проверку сертификата Минцифры для работы с GigaChat API из РФ
            var handler = new HttpClientHandler
            {
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true
            };
            _http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
        }

        // Создаём единый нумерованный коллаж всех фрагментов для отправки в ИИ
        public byte[] BuildNumberedContactSheet(List<PlacedLayer> layers)
        {
            int count = layers.Count;
            int cols = (int)Math.Ceiling(Math.Sqrt(count));
            int rows = (int)Math.Ceiling((double)count / cols);
            int cellSize = 260;

            using var sheet = new Mat(rows * cellSize, cols * cellSize, MatType.CV_8UC3, new Scalar(240, 240, 240));

            for (int i = 0; i < count; i++)
            {
                int r = i / cols;
                int c = i % cols;
                var img = layers[i].Fragment.Image;

                double scale = Math.Min((double)(cellSize - 40) / img.Width, (double)(cellSize - 50) / img.Height);
                int newW = Math.Max(10, (int)(img.Width * scale));
                int newH = Math.Max(10, (int)(img.Height * scale));

                using var thumb = new Mat();
                Cv2.Resize(img, thumb, new Size(newW, newH), 0, 0, InterpolationFlags.Area);

                int x = c * cellSize + (cellSize - newW) / 2;
                int y = r * cellSize + 40 + (cellSize - 50 - newH) / 2;

                var roi = new Rect(x, y, newW, newH);
                thumb.CopyTo(new Mat(sheet, roi));
                Cv2.Rectangle(sheet, roi, new Scalar(0, 120, 255), 2);

                // Крупный номер листа в шапке ячейки
                Cv2.PutText(sheet, $"LIST #{layers[i].Fragment.Index}",
                    new Point(c * cellSize + 15, r * cellSize + 30),
                    HersheyFonts.HersheySimplex, 0.9, new Scalar(0, 0, 200), 2);
            }

            return sheet.ToBytes(".jpg", new ImageEncodingParam(ImwriteFlags.JpegQuality, 85));
        }

        public async Task<List<AiFragmentHint>> AnalyzeLayoutAsync(
            List<PlacedLayer> layers, bool useOllama, string gigaChatAuthKeyOrModel)
        {
            byte[] collageBytes = BuildNumberedContactSheet(layers);
            string base64Img = Convert.ToBase64String(collageBytes);

            string prompt =
                "Ты инженер-геодезист и проектировщик. На изображении показаны пронумерованные фрагменты (LIST #1, LIST #2...) одного инженерного чертежа или схемы. " +
                "Определи для каждого фрагмента: " +
                "1) RotateClockwiseDeg: на сколько градусов по часовой стрелке (0, 90, 180 или 270) нужно повернуть этот лист, чтобы текст, штамп и условные знаки читались нормально; " +
                "2) NeighborIndex: номер соседнего листа, с которым он стыкуется (или 0 для первого базового листа); " +
                "3) RelativePosition: с какой стороны от соседа он находится (TOP, BOTTOM, LEFT, RIGHT). " +
                "Верни ОТВЕТ ТОЛЬКО В ВИДЕ ЧИСТОГО JSON-МАССИВА без пояснений, формат: " +
                "[{\"Index\":1,\"RotateClockwiseDeg\":0,\"NeighborIndex\":0,\"RelativePosition\":\"BASE\"}]";

            string rawJson = useOllama
                ? await QueryOllamaAsync(base64Img, prompt, string.IsNullOrWhiteSpace(gigaChatAuthKeyOrModel) ? "qwen2.5vl" : gigaChatAuthKeyOrModel)
                : await QueryGigaChatAsync(collageBytes, prompt, gigaChatAuthKeyOrModel);

            return ParseAiResponse(rawJson);
        }
        private async Task<string> QueryOllamaAsync(string base64Image, string prompt, string modelName)
        {
            var payload = new
            {
                model = modelName,
                prompt = prompt,
                images = new[] { base64Image },
                stream = false
            };

            var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            var response = await _http.PostAsync("http://localhost:11434/api/generate", content);
            response.EnsureSuccessStatusCode();

            string body = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.GetProperty("response").GetString() ?? "[]";
        }

        private async Task<string> QueryGigaChatAsync(byte[] imageBytes, string prompt, string authKey)
        {
            if (string.IsNullOrWhiteSpace(authKey))
                throw new InvalidOperationException("Введите ключ авторизации GigaChat API или переключитесь на локальный Ollama.");

            // 1. Получаем временный токен доступа Sber OAuth
            using var authReq = new HttpRequestMessage(HttpMethod.Post, "https://sberbank.ru");
            authReq.Headers.Authorization = new AuthenticationHeaderValue("Basic", authKey.Trim());
            authReq.Headers.Add("RqUID", Guid.NewGuid().ToString());
            authReq.Content = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("scope", "GIGACHAT_API_PERS") });

            var authResp = await _http.SendAsync(authReq);
            authResp.EnsureSuccessStatusCode();
            using var authDoc = JsonDocument.Parse(await authResp.Content.ReadAsStringAsync());
            string token = authDoc.RootElement.GetProperty("access_token").GetString()!;

            // 2. Загружаем коллаж в хранилище файлов GigaChat
            using var uploadReq = new HttpRequestMessage(HttpMethod.Post, "https://sberbank.ru");
            uploadReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var form = new MultipartFormDataContent();
            var fileContent = new ByteArrayContent(imageBytes);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
            form.Add(fileContent, "file", "collage.jpg");
            form.Add(new StringContent("general"), "purpose");
            uploadReq.Content = form;

            var uploadResp = await _http.SendAsync(uploadReq);
            uploadResp.EnsureSuccessStatusCode();
            using var uploadDoc = JsonDocument.Parse(await uploadResp.Content.ReadAsStringAsync());
            string fileId = uploadDoc.RootElement.GetProperty("id").GetString()!;

            // 3. Отправляем запрос на анализ чертежа в модель GigaChat-Pro
            var chatPayload = new
            {
                model = "GigaChat-Pro",
                messages = new[]
                {
                    new
                    {
                        role = "user",
                        content = prompt,
                        attachments = new[] { fileId }
                    }
                },
                temperature = 0.1
            };

            using var chatReq = new HttpRequestMessage(HttpMethod.Post, "https://sberbank.ru");
            chatReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            chatReq.Content = new StringContent(JsonSerializer.Serialize(chatPayload), Encoding.UTF8, "application/json");

            var chatResp = await _http.SendAsync(chatReq);
            chatResp.EnsureSuccessStatusCode();
            using var chatDoc = JsonDocument.Parse(await chatResp.Content.ReadAsStringAsync());
            return chatDoc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "[]";
        }

        private static List<AiFragmentHint> ParseAiResponse(string rawText)
        {
            int start = rawText.IndexOf('[');
            int end = rawText.LastIndexOf(']');
            if (start < 0 || end <= start)
                return new List<AiFragmentHint>();

            string jsonSlice = rawText.Substring(start, end - start + 1);
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            return JsonSerializer.Deserialize<List<AiFragmentHint>>(jsonSlice, options) ?? new List<AiFragmentHint>();
        }
    }
}
