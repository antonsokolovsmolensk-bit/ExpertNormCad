using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Persistent, provider-isolated XYZ tile store.
    /// Layout: SatelliteCache/{Provider}/Z{zoom}/{x}/{y}.png
    /// Region manifests are stored beside the level data.
    /// </summary>
    public sealed class SatelliteTileStore
    {
        private readonly string _root;

        public SatelliteTileStore(string root)
        {
            if (string.IsNullOrWhiteSpace(root)) throw new ArgumentException("Cache root is required.", nameof(root));
            _root = Path.GetFullPath(root);
            Directory.CreateDirectory(_root);
        }

        public string RootDirectory => _root;

        public string GetProviderDirectory(SatelliteProvider provider, string? cacheVariant = null) =>
            Path.Combine(_root, SafeSegment(provider.ToString() + (string.IsNullOrWhiteSpace(cacheVariant) ? string.Empty : "_" + cacheVariant)));

        public string GetZoomDirectory(SatelliteProvider provider, int zoom, string? cacheVariant = null)
        {
            ValidateZoom(zoom);
            return Path.Combine(GetProviderDirectory(provider, cacheVariant), $"Z{zoom}");
        }

        public string GetTilePath(SatelliteProvider provider, int zoom, int x, int y, string? cacheVariant = null)
        {
            ValidateZoom(zoom);
            int limit = 1 << zoom;
            if (x < 0 || y < 0 || x >= limit || y >= limit)
                throw new ArgumentOutOfRangeException(nameof(x), "Tile coordinates are outside the XYZ matrix.");
            return Path.Combine(GetZoomDirectory(provider, zoom, cacheVariant), x.ToString(), y.ToString() + ".png");
        }

        public string GetRegionDirectory(SatelliteProvider provider, int zoom, string? cacheVariant = null) =>
            Path.Combine(GetZoomDirectory(provider, zoom, cacheVariant), "Regions");

        public string GetRegionManifestPath(SatelliteProvider provider, int zoom, int x0, int y0, int x1, int y1, string? cacheVariant = null)
        {
            if (x0 > x1 || y0 > y1) throw new ArgumentException("Invalid tile range.");
            return Path.Combine(GetRegionDirectory(provider, zoom, cacheVariant), $"{x0}_{y0}_{x1}_{y1}.json");
        }

        public bool IsValidTile(SatelliteProvider provider, int zoom, int x, int y, string? cacheVariant = null)
        {
            string path = GetTilePath(provider, zoom, x, y, cacheVariant);
            if (!File.Exists(path) || new FileInfo(path).Length < 32) return false;
            try
            {
                using var stream = File.OpenRead(path);
                Span<byte> signature = stackalloc byte[8];
                if (stream.Read(signature) != 8) return false;
                return signature.SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
            }
            catch { return false; }
        }

        public async Task SaveTileAsync(SatelliteProvider provider, int zoom, int x, int y,
            byte[] pngBytes, CancellationToken cancellationToken = default, string? cacheVariant = null)
        {
            if (pngBytes == null || pngBytes.Length < 32) throw new ArgumentException("Tile data is empty.", nameof(pngBytes));
            if (pngBytes[0] != 137 || pngBytes[1] != 80 || pngBytes[2] != 78 || pngBytes[3] != 71 ||
                pngBytes[4] != 13 || pngBytes[5] != 10 || pngBytes[6] != 26 || pngBytes[7] != 10)
                throw new InvalidDataException("Tile data is not a PNG image.");

            string path = GetTilePath(provider, zoom, x, y, cacheVariant);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllBytesAsync(temp, pngBytes, cancellationToken).ConfigureAwait(false);
                File.Move(temp, path, true);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }

        public async Task WriteRegionManifestAsync<T>(SatelliteProvider provider, int zoom,
            int x0, int y0, int x1, int y1, T manifest, CancellationToken cancellationToken = default, string? cacheVariant = null)
        {
            string path = GetRegionManifestPath(provider, zoom, x0, y0, x1, y1, cacheVariant);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temp,
                    JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }),
                    cancellationToken).ConfigureAwait(false);
                File.Move(temp, path, true);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }

        public static string GetLegacyFlatTilePath(string providerDirectory, int zoom, int x, int y)
        {
            // Legacy flat names are inherently ambiguous at two-digit zooms.
            return zoom < 10
                ? Path.Combine(providerDirectory, $"{zoom}{x}{y}.png")
                : string.Empty;
        }

        private static string SafeSegment(string value)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) value = value.Replace(c, '_');
            return value;
        }

        private static void ValidateZoom(int zoom)
        {
            if (zoom < 0 || zoom > 23) throw new ArgumentOutOfRangeException(nameof(zoom), "Допустимый уровень: 0–23.");
        }
    }
}
