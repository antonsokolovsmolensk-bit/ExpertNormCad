using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace ExpertNormCAD.Core;

/// <summary>Exports pooled overview clouds as a separate non-engineering DXF or MapInfo layer.</summary>
public static class Hce600PooledOverviewExporter
{
    public const string LayerName = Hce600PooledOverviewLayer.LayerName;
    private static string F(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    public static string ExportDxf(string overviewPly, string targetDxf, string blockKey, string coordinateStatus)
    {
        Validate(overviewPly, targetDxf, blockKey, coordinateStatus);
        string full = Path.GetFullPath(targetDxf);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        string temp = full + ".tmp";
        long count = 0;
        using (var writer = new StreamWriter(temp, false, new UTF8Encoding(false)))
        {
            writer.WriteLine("0\nSECTION\n2\nHEADER\n9\n$ACADVER\n1\nAC1015\n0\nENDSEC");
            writer.WriteLine("0\nSECTION\n2\nTABLES\n0\nTABLE\n2\nLAYER\n70\n1");
            writer.WriteLine("0\nLAYER\n2\n" + LayerName + "\n70\n0\n62\n8\n6\nCONTINUOUS");
            writer.WriteLine("0\nENDTAB\n0\nENDSEC\n0\nSECTION\n2\nENTITIES");
            PlyPointCloudReader.ReadVertices(overviewPly, vertex =>
            {
                if (!double.IsFinite(vertex.X) || !double.IsFinite(vertex.Y) || !double.IsFinite(vertex.Z)) return;
                writer.WriteLine("0\nPOINT\n8\n" + LayerName +
                    "\n10\n" + F(vertex.X) + "\n20\n" + F(vertex.Y) + "\n30\n" + F(vertex.Z));
                count++;
            });
            writer.WriteLine("0\nENDSEC\n0\nEOF");
        }
        if (count == 0) { File.Delete(temp); throw new InvalidDataException("Overview PLY contains no finite points."); }
        File.Move(temp, full, true);
        WriteMetadata(full + ".json", full, overviewPly, blockKey, coordinateStatus, count, "DXF");
        return full;
    }

    public static (string MifPath, string MidPath) ExportMapInfo(string overviewPly, string targetMif,
        string blockKey, string coordinateStatus, string coordSys = "NonEarth Units \"m\"")
    {
        Validate(overviewPly, targetMif, blockKey, coordinateStatus);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string mif = Path.ChangeExtension(Path.GetFullPath(targetMif), ".mif");
        string mid = Path.ChangeExtension(Path.GetFullPath(targetMif), ".mid");
        Directory.CreateDirectory(Path.GetDirectoryName(mif)!);
        string mifTemp = mif + ".tmp", midTemp = mid + ".tmp";
        long count = 0;
        using (var geometry = new StreamWriter(mifTemp, false, Encoding.GetEncoding(1251)))
        using (var data = new StreamWriter(midTemp, false, Encoding.GetEncoding(1251)))
        {
            geometry.WriteLine("Version 300");
            geometry.WriteLine("Charset \"WindowsCyrillic\"");
            geometry.WriteLine("Delimiter \",\"");
            geometry.WriteLine("CoordSys " + (string.IsNullOrWhiteSpace(coordSys) ? "NonEarth Units \"m\"" : coordSys));
            geometry.WriteLine("Columns 4");
            geometry.WriteLine("  BLOCK_KEY Char(254)");
            geometry.WriteLine("  COORD_STATUS Char(64)");
            geometry.WriteLine("  ELEVATION Float");
            geometry.WriteLine("  DTM_ELIGIBLE Char(5)");
            geometry.WriteLine("Data");
            PlyPointCloudReader.ReadVertices(overviewPly, vertex =>
            {
                if (!double.IsFinite(vertex.X) || !double.IsFinite(vertex.Y) || !double.IsFinite(vertex.Z)) return;
                geometry.WriteLine("Point " + F(vertex.X) + " " + F(vertex.Y));
                data.WriteLine(Quote(blockKey) + "," + Quote(coordinateStatus) + "," + F(vertex.Z) + ",\"NO\"");
                count++;
            });
        }
        if (count == 0) { File.Delete(mifTemp); File.Delete(midTemp); throw new InvalidDataException("Overview PLY contains no finite points."); }
        File.Move(mifTemp, mif, true);
        File.Move(midTemp, mid, true);
        WriteMetadata(mif + ".json", mif, overviewPly, blockKey, coordinateStatus, count, "MapInfo MIF/MID");
        return (mif, mid);
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";

    private static void Validate(string ply, string target, string blockKey, string coordinateStatus)
    {
        if (string.IsNullOrWhiteSpace(ply) || !File.Exists(ply)) throw new FileNotFoundException("Overview PLY not found.", ply);
        if (string.IsNullOrWhiteSpace(target)) throw new ArgumentException("Export target is required.", nameof(target));
        if (string.IsNullOrWhiteSpace(blockKey)) throw new ArgumentException("Block key is required.", nameof(blockKey));
        if (string.IsNullOrWhiteSpace(coordinateStatus)) throw new ArgumentException("Coordinate status is required.", nameof(coordinateStatus));
    }

    private static void WriteMetadata(string path, string export, string source, string blockKey,
        string coordinateStatus, long points, string format)
    {
        var metadata = new
        {
            schemaVersion = 1,
            layerName = LayerName,
            blockKey,
            format,
            exportPath = export,
            sourcePly = Path.GetFullPath(source),
            coordinateStatus,
            pointCount = points,
            engineeringDtmEligible = false,
            note = "Overview-only export. Must not be imported into engineering DTM/DSM or ground classification.",
            createdUtc = DateTime.UtcNow
        };
        File.WriteAllText(path, JsonSerializer.Serialize(metadata, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
    }
}
