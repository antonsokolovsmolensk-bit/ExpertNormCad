using System;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Адаптеры дополнительных XYZ-источников. Существующие сетевые схемы
    /// GeoAndRasterEngine не переписываются: адаптер только формирует URL тайла.
    /// </summary>
    public static class SatelliteProviderAdapters
    {
        public static string? TryBuildTileUrl(
            SatelliteProvider provider, int z, int x, int y,
            string? customTemplate, string? apiKey,
            string? planetaryComputerTemplate)
        {
            string quadKey = TileXYToQuadKey(x, y, z);
            string key = Uri.EscapeDataString(apiKey ?? string.Empty);
            string? template = provider switch
            {
                SatelliteProvider.MapTilerSatellite =>
                    "https://api.maptiler.com/tiles/satellite-v2/{z}/{x}/{y}.jpg?key={key}",
                SatelliteProvider.PlanetaryComputer => planetaryComputerTemplate,
                SatelliteProvider.CustomXYZ => customTemplate,
                _ => null
            };

            if (string.IsNullOrWhiteSpace(template)) return null;
            return template.Trim()
                .Replace("{z}", z.ToString(), StringComparison.OrdinalIgnoreCase)
                .Replace("{x}", x.ToString(), StringComparison.OrdinalIgnoreCase)
                .Replace("{y}", y.ToString(), StringComparison.OrdinalIgnoreCase)
                .Replace("{quadkey}", quadKey, StringComparison.OrdinalIgnoreCase)
                .Replace("{key}", key, StringComparison.OrdinalIgnoreCase);
        }

        private static string TileXYToQuadKey(int tileX, int tileY, int levelOfDetail)
        {
            var quadKey = new char[levelOfDetail];
            for (int i = levelOfDetail; i > 0; i--)
            {
                char digit = '0';
                int mask = 1 << (i - 1);
                if ((tileX & mask) != 0) digit++;
                if ((tileY & mask) != 0) digit = (char)(digit + 2);
                quadKey[levelOfDetail - i] = digit;
            }
            return new string(quadKey);
        }
    }
}
