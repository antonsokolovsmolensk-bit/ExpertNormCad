using System.Collections.Generic;

namespace ExpertNormCAD.Shared
{
    /// <summary>Передача открытого проекта ExpertNormCAD в отдельный процесс ScanMergeCAD.</summary>
    public sealed class ScanMergeJobManifest
    {
        public int SchemaVersion { get; set; } = 1;
        public string ProjectName { get; set; } = string.Empty;
        public string CadFile { get; set; } = string.Empty;
        public double WorldMinX { get; set; }
        public double WorldMinY { get; set; }
        public double WorldMaxX { get; set; }
        public double WorldMaxY { get; set; }
        public List<ScanMergeBoundaryPoint> Boundary { get; set; } = new();
        public ScanMergeSatellitePackage? Satellite { get; set; }
    }

    public sealed class ScanMergeBoundaryPoint
    {
        public double X { get; set; }
        public double Y { get; set; }
    }

    public sealed class ScanMergeSatellitePackage
    {
        public string Provider { get; set; } = string.Empty;
        public int Zoom { get; set; }
        public string SourceDescription { get; set; } = string.Empty;
        public List<ScanMergeSatelliteTile> Tiles { get; set; } = new();
    }

    public sealed class ScanMergeSatelliteTile
    {
        public string RelativePath { get; set; } = string.Empty;
        public double MinX { get; set; }
        public double MinY { get; set; }
        public double MaxX { get; set; }
        public double MaxY { get; set; }
    }
}
