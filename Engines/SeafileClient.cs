using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace ExpertNormCAD.Engines
{
    /// <summary>Библиотека (репозиторий) на сервере Seafile.</summary>
    public sealed class SeafileRepo
    {
        [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
        [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
        [JsonPropertyName("type")] public string Type { get; set; } = string.Empty;
        [JsonPropertyName("mtime")] public long MTime { get; set; }
        public DateTime Modified => DateTimeOffset.FromUnixTimeSeconds(MTime).LocalDateTime;
    }

    /// <summary>Элемент каталога на сервере: папка или файл.</summary>
    public sealed class SeafileEntry
    {
        [JsonPropertyName("type")] public string Type { get; set; } = string.Empty;
        [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
        [JsonPropertyName("size")] public long Size { get; set; }
        [JsonPropertyName("mtime")] public long MTime { get; set; }
        [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;

        public bool IsDirectory => string.Equals(Type, "dir", StringComparison.OrdinalIgnoreCase);
        public DateTime Modified => DateTimeOffset.FromUnixTimeSeconds(MTime).LocalDateTime;
    }

    /// <summary>Результат входа: либо токен, либо запрос одноразового кода из Google Authenticator.</summary>
    public sealed class SeafileLoginResult
    {
        public bool Success { get; init; }
        public bool TwoFactorRequired { get; init; }
        public string? Token { get; init; }
        public string Message { get; init; } = string.Empty;
    }

    /// <summary>
    /// Клиент Seafile REST API (api2). Сервер доступен только через VPN Pritunl,
    /// вход может требовать одноразовый код (2FA) из Google Authenticator.
    /// </summary>
    public static class SeafileClient
    {
        private static readonly HttpClient Http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(40)
        };

        private static string NormalizeBase(string baseUrl)
        {
            string b = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
            if (b.Length == 0) return string.Empty;
            if (!b.StartsWith("http", StringComparison.OrdinalIgnoreCase)) b = "https://" + b;
            return b;
        }

        /// <summary>
        /// Вход по логину и паролю. Если сервер просит второй фактор — вернёт TwoFactorRequired,
        /// и тот же вызов нужно повторить с кодом из приложения-аутентификатора.
        /// </summary>
        public static async Task<SeafileLoginResult> LoginAsync(
            string baseUrl, string login, string password, string? otpCode = null, CancellationToken ct = default)
        {
            string root = NormalizeBase(baseUrl);
            if (root.Length == 0) return new SeafileLoginResult { Message = "Не указан адрес сервера." };

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, root + "/api2/auth-token/");
                var form = new Dictionary<string, string>
                {
                    ["username"] = login ?? string.Empty,
                    ["password"] = password ?? string.Empty
                };
                req.Content = new FormUrlEncodedContent(form);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

                if (!string.IsNullOrWhiteSpace(otpCode))
                    req.Headers.TryAddWithoutValidation("X-SEAFILE-OTP", otpCode.Trim());

                using var resp = await Http.SendAsync(req, ct);
                string body = await resp.Content.ReadAsStringAsync(ct);

                if (!resp.IsSuccessStatusCode)
                {
                    // Seafile отвечает 400 и текстом «Unable to login with provided credentials»,
                    // когда логин или пароль неверные. Показываем это по-русски, а не как «HTTP 400».
                    string friendly = DescribeLoginError(body, (int)resp.StatusCode);
                    return new SeafileLoginResult { Message = friendly };
                }

                if (body.Contains("\"nonce\"", StringComparison.OrdinalIgnoreCase))
                    return new SeafileLoginResult { TwoFactorRequired = true, Message = "Требуется код из Google Authenticator." };

                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("token", out var tokenEl))
                    return new SeafileLoginResult { Success = true, Token = tokenEl.GetString(), Message = "Вход выполнен." };

                return new SeafileLoginResult { Message = "Сервер не вернул токен: " + Trim(body) };
            }
            catch (Exception ex)
            {
                return new SeafileLoginResult { Message = "Нет связи с сервером: " + ex.Message };
            }
        }

        private static HttpRequestMessage AuthRequest(HttpMethod method, string url, string token)
        {
            var req = new HttpRequestMessage(method, url);
            req.Headers.TryAddWithoutValidation("Authorization", "Token " + token);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return req;
        }

        /// <summary>Список библиотек, доступных пользователю.</summary>
        public static async Task<(bool Ok, string Message, List<SeafileRepo> Repos)> GetReposAsync(
            string baseUrl, string token, CancellationToken ct = default)
        {
            try
            {
                using var req = AuthRequest(HttpMethod.Get, NormalizeBase(baseUrl) + "/api2/repos/", token);
                using var resp = await Http.SendAsync(req, ct);
                string body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                    return (false, $"HTTP {(int)resp.StatusCode}: {Trim(body)}", new List<SeafileRepo>());

                var repos = JsonSerializer.Deserialize<List<SeafileRepo>>(body) ?? new List<SeafileRepo>();
                return (true, $"Библиотек: {repos.Count}", repos);
            }
            catch (Exception ex)
            {
                return (false, "Ошибка: " + ex.Message, new List<SeafileRepo>());
            }
        }

        /// <summary>Содержимое папки внутри библиотеки.</summary>
        public static async Task<(bool Ok, string Message, List<SeafileEntry> Entries)> ListDirAsync(
            string baseUrl, string token, string repoId, string path = "/", CancellationToken ct = default)
        {
            try
            {
                string url = NormalizeBase(baseUrl) + $"/api2/repos/{repoId}/dir/?p={Uri.EscapeDataString(path)}";
                using var req = AuthRequest(HttpMethod.Get, url, token);
                using var resp = await Http.SendAsync(req, ct);
                string body = await resp.Content.ReadAsStringAsync(ct);
                if (!resp.IsSuccessStatusCode)
                    return (false, $"HTTP {(int)resp.StatusCode}: {Trim(body)}", new List<SeafileEntry>());

                var entries = JsonSerializer.Deserialize<List<SeafileEntry>>(body) ?? new List<SeafileEntry>();
                return (true, $"Элементов: {entries.Count}", entries);
            }
            catch (Exception ex)
            {
                return (false, "Ошибка: " + ex.Message, new List<SeafileEntry>());
            }
        }

        /// <summary>Скачивание файла по пути внутри библиотеки.</summary>
        public static async Task<(bool Ok, string Message, byte[]? Data)> DownloadFileAsync(
            string baseUrl, string token, string repoId, string filePath, CancellationToken ct = default)
        {
            try
            {
                string url = NormalizeBase(baseUrl) + $"/api2/repos/{repoId}/file/?p={Uri.EscapeDataString(filePath)}&reuse=1";
                using var req = AuthRequest(HttpMethod.Get, url, token);
                using var resp = await Http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                    return (false, $"HTTP {(int)resp.StatusCode}", null);

                byte[] data = await resp.Content.ReadAsByteArrayAsync(ct);
                return (true, $"Получено {data.Length:N0} байт", data);
            }
            catch (Exception ex)
            {
                return (false, "Ошибка: " + ex.Message, null);
            }
        }

        private static string DescribeLoginError(string body, int status)
        {
            string b = body ?? string.Empty;

            if (b.Contains("Unable to login with provided credentials", StringComparison.OrdinalIgnoreCase))
                return "Неверный логин или пароль.\n\n" +
                       "Если Seafile настроен на вход по e-mail — укажите полный адрес почты, " +
                       "а не короткое имя. Проверьте также раскладку и Caps Lock.";

            if (b.Contains("Invalid otp", StringComparison.OrdinalIgnoreCase) ||
                b.Contains("two-factor", StringComparison.OrdinalIgnoreCase))
                return "Неверный или просроченный код из Google Authenticator. Введите код заново.";

            if (b.Contains("nonce", StringComparison.OrdinalIgnoreCase))
                return "Сервер требует код двухфакторной аутентификации.";

            if (status == 401) return "Доступ запрещён (401): неверные учётные данные.";
            if (status == 403) return "Доступ запрещён (403): нет прав на этот ресурс или не поднят VPN.";
            if (status == 404) return "Адрес не найден (404): проверьте адрес сервера в настройках.";
            if (status >= 500) return $"Ошибка сервера ({status}). Попробуйте позже.";

            return $"Сервер вернул {status}: {Trim(b)}";
        }

        private static string Trim(string s) => s.Length <= 200 ? s : s[..200] + "…";
    }
}
