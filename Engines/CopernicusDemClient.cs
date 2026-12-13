using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ExpertNormCAD.Engines
{
    public enum CopernicusDemInstance
    {
        Glo90,
        Glo30
    }

    /// <summary>
    /// Geographic request area in WGS84 longitude/latitude degrees.
    /// The downloaded raster is an external DSM reference, not survey DTM.
    /// </summary>
    public sealed record CopernicusDemRequest(
        double MinLongitude,
        double MinLatitude,
        double MaxLongitude,
        double MaxLatitude,
        int Width,
        int Height,
        CopernicusDemInstance Instance = CopernicusDemInstance.Glo90)
    {
        public void Validate()
        {
            if (!double.IsFinite(MinLongitude) || !double.IsFinite(MaxLongitude) ||
                !double.IsFinite(MinLatitude) || !double.IsFinite(MaxLatitude) ||
                MinLongitude < -180 || MaxLongitude > 180 ||
                MinLatitude < -90 || MaxLatitude > 90 ||
                MaxLongitude <= MinLongitude || MaxLatitude <= MinLatitude)
                throw new ArgumentOutOfRangeException(nameof(MinLongitude),
                    "Задайте корректную область WGS84: долгота −180…180°, широта −90…90°.");

            if (Width < 2 || Height < 2 || Width > 4096 || Height > 4096 ||
                (long)Width * Height > 8_000_000)
                throw new ArgumentOutOfRangeException(nameof(Width),
                    "Размер выгрузки должен быть от 2×2 до 4096×4096 и не более 8 млн ячеек.");
        }
    }

    public sealed record CopernicusDemDownloadResult(
        string GeoTiffPath,
        string MetadataPath,
        int Width,
        int Height,
        double MinLongitude,
        double MinLatitude,
        double MaxLongitude,
        double MaxLatitude,
        string DemInstance,
        string VerticalDatum,
        DateTimeOffset DownloadedAtUtc);

    /// <summary>
    /// Downloads a float32 Copernicus DEM GeoTIFF using the official CDSE Sentinel Hub
    /// Process API. Credentials are supplied by the caller and are never persisted here.
    /// The returned data is deliberately kept separate from field observations and DTM.
    /// </summary>
    public sealed class CopernicusDemClient
    {
        private const string TokenEndpoint =
            "https://identity.dataspace.copernicus.eu/auth/realms/CDSE/protocol/openid-connect/token";
        private const string ProcessEndpoint = "https://sh.dataspace.copernicus.eu/process/v1";
        private const long MaximumResponseBytes = 250L * 1024 * 1024;

        private static readonly HttpClient SharedHttpClient = new()
        {
            Timeout = TimeSpan.FromMinutes(3)
        };

        private readonly HttpClient _http;
        private string? _accessToken;
        private DateTimeOffset _tokenExpiresAtUtc;

        public CopernicusDemClient(HttpClient? httpClient = null)
        {
            _http = httpClient ?? SharedHttpClient;
        }

        public async Task<CopernicusDemDownloadResult> DownloadGeoTiffAsync(
            string clientId,
            string clientSecret,
            CopernicusDemRequest request,
            string outputGeoTiffPath,
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(clientId))
                throw new ArgumentException("Не задан Copernicus OAuth Client ID.", nameof(clientId));
            if (string.IsNullOrWhiteSpace(clientSecret))
                throw new ArgumentException("Не задан Copernicus OAuth Client Secret.", nameof(clientSecret));
            if (string.IsNullOrWhiteSpace(outputGeoTiffPath))
                throw new ArgumentException("Не задан путь сохранения GeoTIFF.", nameof(outputGeoTiffPath));

            request.Validate();
            string fullPath = Path.GetFullPath(outputGeoTiffPath);
            string? directory = Path.GetDirectoryName(fullPath);
            if (string.IsNullOrWhiteSpace(directory))
                throw new InvalidOperationException("Не удалось определить папку сохранения GeoTIFF.");
            Directory.CreateDirectory(directory);

            progress?.Report("Copernicus: получение OAuth2-токена…");
            string token = await GetAccessTokenAsync(clientId, clientSecret, cancellationToken)
                .ConfigureAwait(false);

            progress?.Report("Copernicus: запрос высотной сетки…");
            byte[] geotiff = await RequestDemAsync(token, request, cancellationToken)
                .ConfigureAwait(false);
            ValidateTiff(geotiff);

            string tempPath = fullPath + ".download";
            string metadataPath = Path.ChangeExtension(fullPath, ".copernicus.json");
            try
            {
                await File.WriteAllBytesAsync(tempPath, geotiff, cancellationToken).ConfigureAwait(false);
                if (File.Exists(fullPath)) File.Delete(fullPath);
                File.Move(tempPath, fullPath);

                var result = new CopernicusDemDownloadResult(
                    fullPath, metadataPath, request.Width, request.Height,
                    request.MinLongitude, request.MinLatitude,
                    request.MaxLongitude, request.MaxLatitude,
                    request.Instance == CopernicusDemInstance.Glo30 ? "COPERNICUS_30" : "COPERNICUS_90",
                    "EGM2008 orthometric heights (egm=false)",
                    DateTimeOffset.UtcNow);

                var metadata = new
                {
                    provider = "Copernicus Data Space Ecosystem / Sentinel Hub Process API",
                    product = "Copernicus DEM",
                    demInstance = result.DemInstance,
                    dataType = "DSM (surface model; may include buildings and vegetation)",
                    verticalDatum = result.VerticalDatum,
                    crs = "OGC:CRS84 (WGS84 longitude/latitude)",
                    bbox = new[] { request.MinLongitude, request.MinLatitude, request.MaxLongitude, request.MaxLatitude },
                    width = request.Width,
                    height = request.Height,
                    downloadedAtUtc = result.DownloadedAtUtc,
                    geotiff = Path.GetFileName(fullPath)
                };
                await File.WriteAllTextAsync(metadataPath,
                    JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true }),
                    Encoding.UTF8, cancellationToken).ConfigureAwait(false);

                progress?.Report($"Copernicus: GeoTIFF сохранён ({request.Width}×{request.Height}); исходные полевые точки не изменялись.");
                return result;
            }
            catch
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
                throw;
            }
        }

        private async Task<string> GetAccessTokenAsync(
            string clientId, string clientSecret, CancellationToken cancellationToken)
        {
            if (!string.IsNullOrWhiteSpace(_accessToken) &&
                DateTimeOffset.UtcNow < _tokenExpiresAtUtc.AddMinutes(-2))
                return _accessToken;

            using var form = new FormUrlEncodedContent(new[]
            {
                new KeyValuePairPair("grant_type", "client_credentials"),
                new KeyValuePairPair("client_id", clientId),
                new KeyValuePairPair("client_secret", clientSecret)
            }.ToPairs());

            using var response = await _http.PostAsync(TokenEndpoint, form, cancellationToken)
                .ConfigureAwait(false);
            string body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException(
                    $"Copernicus OAuth2: HTTP {(int)response.StatusCode}. Проверьте Client ID/Secret и активность OAuth-клиента. Подробности: {Trim(body)}",
                    null, response.StatusCode);

            using var json = JsonDocument.Parse(body);
            if (!json.RootElement.TryGetProperty("access_token", out var tokenElement))
                throw new InvalidDataException("Copernicus не вернул access_token.");
            string token = tokenElement.GetString() ?? string.Empty;
            if (token.Length == 0) throw new InvalidDataException("Copernicus вернул пустой access_token.");

            int expiresIn = json.RootElement.TryGetProperty("expires_in", out var exp) && exp.TryGetInt32(out int seconds)
                ? Math.Clamp(seconds, 60, 86400) : 300;
            _accessToken = token;
            _tokenExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(expiresIn);
            return token;
        }

        private async Task<byte[]> RequestDemAsync(
            string token, CopernicusDemRequest request, CancellationToken cancellationToken)
        {
            string instance = request.Instance == CopernicusDemInstance.Glo30
                ? "COPERNICUS_30" : "COPERNICUS_90";
            const string evalscript = @"//VERSION=3
function setup() {
  return {
    input: [""DEM"", ""dataMask""],
    output: { bands: 1, sampleType: SampleType.FLOAT32 }
  };
}
function evaluatePixel(sample) {
  return [sample.dataMask === 1 ? sample.DEM : -9999];
}";
            var payload = new
            {
                input = new
                {
                    bounds = new
                    {
                        properties = new { crs = "http://www.opengis.net/def/crs/OGC/1.3/CRS84" },
                        bbox = new[] { request.MinLongitude, request.MinLatitude, request.MaxLongitude, request.MaxLatitude }
                    },
                    data = new[]
                    {
                        new
                        {
                            type = "dem",
                            dataFilter = new { demInstance = instance },
                            processing = new
                            {
                                egm = false,
                                upsampling = "BILINEAR",
                                downsampling = "BILINEAR"
                            }
                        }
                    }
                },
                output = new
                {
                    width = request.Width,
                    height = request.Height,
                    responses = new[]
                    {
                        new { identifier = "default", format = new { type = "image/tiff" } }
                    }
                },
                evalscript
            };

            using var message = new HttpRequestMessage(HttpMethod.Post, ProcessEndpoint);
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            message.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("image/tiff"));
            message.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                string error = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                string hint = response.StatusCode == HttpStatusCode.Forbidden &&
                              request.Instance == CopernicusDemInstance.Glo30
                    ? " Доступ к GLO-30 может требовать регистрации Copernicus Contributing Missions; попробуйте GLO-90 или проверьте права учётной записи."
                    : string.Empty;
                throw new HttpRequestException(
                    $"Copernicus Process API: HTTP {(int)response.StatusCode}.{hint} {Trim(error)}",
                    null, response.StatusCode);
            }

            if (response.Content.Headers.ContentLength is long length && length > MaximumResponseBytes)
                throw new InvalidDataException("Copernicus GeoTIFF превышает лимит 250 МБ.");

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var output = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (output.Length + read > MaximumResponseBytes)
                    throw new InvalidDataException("Copernicus GeoTIFF превысил лимит 250 МБ.");
                output.Write(buffer, 0, read);
            }
            return output.ToArray();
        }

        private static void ValidateTiff(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 8)
                throw new InvalidDataException("Copernicus вернул пустой или слишком короткий TIFF.");
            bool littleEndian = bytes[0] == (byte)'I' && bytes[1] == (byte)'I' &&
                                bytes[2] == 42 && bytes[3] == 0;
            bool bigEndian = bytes[0] == (byte)'M' && bytes[1] == (byte)'M' &&
                             bytes[2] == 0 && bytes[3] == 42;
            if (!littleEndian && !bigEndian)
                throw new InvalidDataException("Ответ Copernicus не является классическим TIFF. Файл не сохранён как DEM.");
        }

        private static string Trim(string value) =>
            string.IsNullOrWhiteSpace(value) ? string.Empty :
            value.Length <= 1200 ? value : value[..1200];

        private readonly record struct KeyValuePairPair(string Key, string Value);

        private static class PairExtensions
        {
            public static KeyValuePair<string, string>[] ToPairs(this KeyValuePairPair[] pairs)
            {
                var result = new KeyValuePair<string, string>[pairs.Length];
                for (int i = 0; i < pairs.Length; i++)
                    result[i] = new KeyValuePair<string, string>(pairs[i].Key, pairs[i].Value);
                return result;
            }
        }
    }
}
