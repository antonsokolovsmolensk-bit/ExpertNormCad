using System;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// A georeferenced regular elevation grid. Values are metres in the same vertical datum.
    /// This is a neutral input adapter: a DEM/DSM file reader can populate it without tying
    /// classification to a particular map vendor or elevation service.
    /// </summary>
    public sealed class ElevationGrid
    {
        private readonly double[,] _values;

        public int Width => _values.GetLength(1);
        public int Height => _values.GetLength(0);
        public double OriginX { get; }
        public double OriginY { get; }
        public double PixelSizeX { get; }
        public double PixelSizeY { get; }
        public double NoDataValue { get; }

        public ElevationGrid(double[,] values, double originX, double originY,
            double pixelSizeX, double pixelSizeY, double noDataValue = double.NaN)
        {
            _values = values ?? throw new ArgumentNullException(nameof(values));
            if (_values.GetLength(0) < 2 || _values.GetLength(1) < 2)
                throw new ArgumentException("Elevation grid must be at least 2 x 2.", nameof(values));
            if (!double.IsFinite(originX) || !double.IsFinite(originY) ||
                !double.IsFinite(pixelSizeX) || !double.IsFinite(pixelSizeY) ||
                pixelSizeX == 0 || pixelSizeY == 0)
                throw new ArgumentOutOfRangeException(nameof(pixelSizeX), "Grid georeferencing must be finite and pixel sizes non-zero.");

            OriginX = originX;
            OriginY = originY;
            PixelSizeX = pixelSizeX;
            PixelSizeY = pixelSizeY;
            NoDataValue = noDataValue;
        }

        public bool TrySample(double x, double y, out double elevation)
        {
            elevation = double.NaN;
            if (!double.IsFinite(x) || !double.IsFinite(y)) return false;

            double px = (x - OriginX) / PixelSizeX;
            double py = (y - OriginY) / PixelSizeY;
            if (px < 0 || py < 0 || px > Width - 1 || py > Height - 1) return false;

            int x0 = Math.Min((int)Math.Floor(px), Width - 2);
            int y0 = Math.Min((int)Math.Floor(py), Height - 2);
            double fx = px - x0;
            double fy = py - y0;

            double a = _values[y0, x0];
            double b = _values[y0, x0 + 1];
            double c = _values[y0 + 1, x0];
            double d = _values[y0 + 1, x0 + 1];
            if (!IsValid(a) || !IsValid(b) || !IsValid(c) || !IsValid(d)) return false;

            double top = a + (b - a) * fx;
            double bottom = c + (d - c) * fx;
            elevation = top + (bottom - top) * fy;
            return double.IsFinite(elevation);
        }

        private bool IsValid(double value) =>
            double.IsFinite(value) && (double.IsNaN(NoDataValue) || value != NoDataValue);
    }

    public sealed record RelativeHeightSample(double GroundElevationMeters,
        double SurfaceElevationMeters, double HeightAboveGroundMeters);

    public static class ElevationSurfaceEngine
    {
        /// <summary>
        /// Computes object height as DSM - DTM at the same projected coordinate.
        /// Returns false outside either grid or when a NoData cell is encountered.
        /// </summary>
        public static bool TryGetHeightAboveGround(
            ElevationGrid? dsm,
            ElevationGrid? dtm,
            double x,
            double y,
            out RelativeHeightSample? sample)
        {
            sample = null;
            if (dsm == null || dtm == null) return false;
            if (!dsm.TrySample(x, y, out double surface)) return false;
            if (!dtm.TrySample(x, y, out double ground)) return false;

            double height = surface - ground;
            if (!double.IsFinite(height) || height < -2.0) return false;
            sample = new RelativeHeightSample(ground, surface, Math.Max(0, height));
            return true;
        }
    }
}
