using System;
using SkiaSharp;
namespace ExpertNormCAD.Engines
{
    /// <summary>Единая дискретная цветовая шкала высот для 2D и 3D.</summary>
    public static class HypsometricColorEngine
    {
        private static readonly SKColor[] Topographic = { new(36,82,150), new(67,145,190), new(105,181,154), new(170,190,105), new(218,190,105), new(190,132,82), new(238,232,210) };
        private static readonly SKColor[] Blue = { new(13,54,112), new(25,105,170), new(57,169,205), new(145,214,220), new(220,241,238) };
        private static readonly SKColor[] Neutral = { new(65,75,88), new(105,125,137), new(151,166,157), new(194,190,151), new(225,213,184) };
        public static int GetBandIndex(double z, double minZ, double maxZ, double interval)
        {
            if (!double.IsFinite(z) || !double.IsFinite(minZ) || !double.IsFinite(maxZ)) return 0;
            interval = double.IsFinite(interval) ? Math.Clamp(interval, 0.05, 1000.0) : 0.5;
            int firstBand = (int)Math.Floor(minZ / interval);
            int lastBand = (int)Math.Floor(maxZ / interval);
            int bands = Math.Max(1, lastBand - firstBand + 1);
            return Math.Clamp((int)Math.Floor(z / interval) - firstBand, 0, bands - 1);
        }
        public static SKColor GetBandColor(int band, double minZ, double maxZ, double interval, string? palette = null, byte alpha = 175)
        {
            interval = Math.Clamp(double.IsFinite(interval) ? interval : 0.5, 0.05, 1000.0);
            int firstBand = (int)Math.Floor(minZ / interval);
            int lastBand = (int)Math.Floor(maxZ / interval);
            int bands = Math.Max(1, lastBand - firstBand + 1);
            double t = (Math.Clamp(band, 0, bands - 1) + 0.5) / bands;
            SKColor[] stops = palette switch { "Blue" => Blue, "Neutral" => Neutral, _ => Topographic };
            double scaled = t * (stops.Length - 1);
            int i = Math.Min(stops.Length - 2, (int)Math.Floor(scaled));
            double f = Math.Clamp(scaled - i, 0, 1);
            byte L(byte a, byte b) => (byte)Math.Clamp((int)Math.Round(a + (b - a) * f), 0, 255);
            return new SKColor(L(stops[i].Red, stops[i+1].Red), L(stops[i].Green, stops[i+1].Green), L(stops[i].Blue, stops[i+1].Blue), alpha);
        }
    }
}
