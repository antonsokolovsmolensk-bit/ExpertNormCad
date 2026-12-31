using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ExpertNormCAD.Engines
{
    public sealed record PlanetaryScene(string Id, DateTime? Acquired, double? CloudCover);
    public sealed record PlanetaryMosaicResult(string TileTemplate, int MatchingScenes, IReadOnlyList<PlanetaryScene> Scenes);

    /// <summary>
    /// Автоматический поиск Sentinel-2 L2A по bbox и периоду, затем регистрация мозаики
    /// в Planetary Computer Data API и получение XYZ-шаблона из TileJSON.
    /// </summary>
    public static class PlanetaryComputerSearchEngine
    {
        private const string StacEndpoint = "https://planetarycomputer.microsoft.com/api/stac/v1";
        private const string MosaicEndpoint = "https://planetarycomputer.microsoft.com/api/data/v1/mosaic/register";
        private static readonly HttpClient Http = CreateClient();

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("ExpertNormCAD/1.0 (Sentinel-2 STAC client)");
            client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            return client;
        }

        public static async Task<PlanetaryMosaicResult> SearchAndRegisterAsync(
            double west, double south, double east, double north,
            DateTime fromDate, DateTime toDate, double maxCloudCover,
            CancellationToken cancellationToken = default)
        {
            if (!(west < east && south < north) ||
                west < -180 || east > 180 || south < -85.0511 || north > 85.0511)
                throw new ArgumentException("Границы области некорректны или выходят за допустимые координаты WGS-84.");
            if (fromDate.Date > toDate.Date)
                throw new ArgumentException("Начальная дата позже конечной.");
            if (maxCloudCover < 0 || maxCloudCover > 100)
                throw new ArgumentOutOfRangeException(nameof(maxCloudCover), "Облачность должна быть от 0 до 100%.");

            var payload = new
            {
                collections = new[] { "sentinel-2-l2a" },
                bbox = new[] { west, south, east, north },
                datetime = fromDate.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T00:00:00Z/" +
                           toDate.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "T23:59:59Z",
                limit = 100,
                query = new Dictionary<string, object>
                {
                    ["eo:cloud_cover"] = new Dictionary<string, double> { ["lt"] = maxCloudCover + 0.0001 }
                },
                sortby = new[] { new { field = "properties.datetime", direction = "desc" } }
            };

            using var searchResponse = await Http.PostAsync(
                StacEndpoint + "/search",
                new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
                cancellationToken);
            var searchBody = await searchResponse.Content.ReadAsStringAsync(cancellationToken);
            if (!searchResponse.IsSuccessStatusCode)
                throw new InvalidOperationException($"STAC поиск завершился ошибкой {(int)searchResponse.StatusCode}: {Trim(searchBody)}");

            using var searchJson = JsonDocument.Parse(searchBody);
            var features = searchJson.RootElement.TryGetProperty("features", out var f) && f.ValueKind == JsonValueKind.Array
                ? f : default;
            var scenes = new List<PlanetaryScene>();
            if (features.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in features.EnumerateArray())
                {
                    string id = item.TryGetProperty("id", out var idNode) ? idNode.GetString() ?? "без ID" : "без ID";
                    DateTime? acquired = null;
                    double? cloud = null;
                    if (item.TryGetProperty("properties", out var props))
                    {
                        if (props.TryGetProperty("datetime", out var dt) && DateTime.TryParse(dt.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                            acquired = parsed.ToLocalTime();
                        if (props.TryGetProperty("eo:cloud_cover", out var cc) && cc.TryGetDouble(out var value))
                            cloud = value;
                    }
                    scenes.Add(new PlanetaryScene(id, acquired, cloud));
                }
            }

            if (scenes.Count == 0)
                throw new InvalidOperationException("Для выбранной области и периода снимки Sentinel-2 L2A не найдены. Увеличьте период или допустимую облачность.");

            using var mosaicResponse = await Http.PostAsync(
                MosaicEndpoint,
                new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
                cancellationToken);
            var mosaicBody = await mosaicResponse.Content.ReadAsStringAsync(cancellationToken);
            if (!mosaicResponse.IsSuccessStatusCode)
                throw new InvalidOperationException($"Регистрация мозаики завершилась ошибкой {(int)mosaicResponse.StatusCode}: {Trim(mosaicBody)}");

            using var mosaicJson = JsonDocument.Parse(mosaicBody);
            string? tileJsonUrl = null;
            if (mosaicJson.RootElement.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Array)
            {
                foreach (var link in links.EnumerateArray())
                {
                    string rel = link.TryGetProperty("rel", out var relNode) ? relNode.GetString() ?? "" : "";
                    string href = link.TryGetProperty("href", out var hrefNode) ? hrefNode.GetString() ?? "" : "";
                    if (rel.Equals("tilejson", StringComparison.OrdinalIgnoreCase) ||
                        href.Contains("tilejson.json", StringComparison.OrdinalIgnoreCase))
                    {
                        tileJsonUrl = href;
                        break;
                    }
                }
            }
            if (string.IsNullOrWhiteSpace(tileJsonUrl))
                throw new InvalidOperationException("Planetary Computer зарегистрировал мозаику, но не вернул ссылку TileJSON.");

            using var tileJsonResponse = await Http.GetAsync(tileJsonUrl, cancellationToken);
            tileJsonResponse.EnsureSuccessStatusCode();
            using var tileJson = JsonDocument.Parse(await tileJsonResponse.Content.ReadAsStringAsync(cancellationToken));
            if (!tileJson.RootElement.TryGetProperty("tiles", out var tiles) ||
                tiles.ValueKind != JsonValueKind.Array || tiles.GetArrayLength() == 0)
                throw new InvalidOperationException("В TileJSON отсутствует список XYZ-тайлов.");

            string template = tiles[0].GetString() ?? "";
            if (!(template.Contains("{z}") && template.Contains("{x}") && template.Contains("{y}")))
                throw new InvalidOperationException("Planetary Computer вернул тайловый URL без стандартных {z}/{x}/{y}.");
            return new PlanetaryMosaicResult(template, scenes.Count, scenes);
        }

        private static string Trim(string value) =>
            string.IsNullOrWhiteSpace(value) ? "ответ пуст" : value.Length > 700 ? value[..700] + "…" : value;
    }
}
