using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using OpenCvSharp;

namespace ExpertNormCAD.Core;

/// <summary>
/// Creates a top-down orthophoto by rasterizing the already georeferenced OpenMVS textured mesh.
/// Highest visible triangle wins per pixel. The output is in the supplied local E/N frame;
/// no CRS or vertical datum is invented.
/// </summary>
public static class Hce600OrthophotoEngine
{
    private sealed record Property(string Name, string Type, bool IsList = false,
        string CountType = "", string ItemType = "");
    private sealed record Element(string Name, int Count, List<Property> Properties);
    private sealed record PlyHeader(string Format, List<string> TextureFiles, List<Element> Elements);
    private sealed record Face(int[] Indices, double[] TexCoords, int TextureNumber);

    public sealed record OrthophotoResult(bool Success, string Message, string OutputPath,
        string WorldFilePath, string MetadataPath, int Width, int Height,
        double PixelSizeCoordinateUnits, long CoveredPixels)
    {
        public string TabPath { get; init; } = string.Empty;
    }

    private sealed class TextureImage : IDisposable
    {
        public int Width { get; }
        public int Height { get; }
        private readonly byte[] _bgr;

        public TextureImage(string path)
        {
            using var image = Cv2.ImRead(path, ImreadModes.Color);
            if (image.Empty()) throw new InvalidDataException("Не удалось прочитать texture image: " + path);
            Width = image.Cols;
            Height = image.Rows;
            _bgr = new byte[checked(Width * Height * 3)];
            for (int row = 0; row < Height; row++)
                Marshal.Copy(image.Ptr(row), _bgr, row * Width * 3, Width * 3);
        }

        public void Sample(double u, double v, out byte red, out byte green, out byte blue)
        {
            // OpenMVS PLY stores normalized face UVs with V flipped on export.
            double x = Math.Clamp(u, 0, 1) * (Width - 1);
            double y = Math.Clamp(1.0 - v, 0, 1) * (Height - 1);
            int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
            int x1 = Math.Min(Width - 1, x0 + 1), y1 = Math.Min(Height - 1, y0 + 1);
            double fx = x - x0, fy = y - y0;
            double b = Bilinear(Channel(0, x0, y0), Channel(0, x1, y0),
                Channel(0, x0, y1), Channel(0, x1, y1), fx, fy);
            double g = Bilinear(Channel(1, x0, y0), Channel(1, x1, y0),
                Channel(1, x0, y1), Channel(1, x1, y1), fx, fy);
            double r = Bilinear(Channel(2, x0, y0), Channel(2, x1, y0),
                Channel(2, x0, y1), Channel(2, x1, y1), fx, fy);
            blue = ToByte(b); green = ToByte(g); red = ToByte(r);
        }

        private byte Channel(int channel, int x, int y) => _bgr[(y * Width + x) * 3 + channel];
        private static double Bilinear(double a, double b, double c, double d, double x, double y) =>
            (a * (1 - x) + b * x) * (1 - y) + (c * (1 - x) + d * x) * y;
        private static byte ToByte(double value) => (byte)Math.Clamp((int)Math.Round(value), 0, 255);
        public void Dispose() { }
    }

    public static OrthophotoResult BuildFromTexturedMeshPly(string georeferencedMeshPly,
        string outputTifPath, double requestedPixelSizeCoordinateUnits = 0.5,
        int maximumDimension = 4000, Action<string>? progress = null)
    {
        if (!File.Exists(georeferencedMeshPly))
            throw new FileNotFoundException("Georeferenced textured mesh PLY не найден.", georeferencedMeshPly);
        if (!double.IsFinite(requestedPixelSizeCoordinateUnits) || requestedPixelSizeCoordinateUnits <= 0)
            throw new ArgumentOutOfRangeException(nameof(requestedPixelSizeCoordinateUnits));
        if (maximumDimension < 128 || maximumDimension > 12000)
            throw new ArgumentOutOfRangeException(nameof(maximumDimension));

        PlyHeader header;
        float[] xs, ys, zs;
        byte[]? reds, greens, blues;
        using (var stream = new FileStream(georeferencedMeshPly, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.SequentialScan))
        {
            header = ReadHeader(stream);
            if (header.Format is not ("ascii" or "binary_little_endian"))
                throw new InvalidDataException("Orthophoto поддерживает только ASCII/binary_little_endian PLY.");
            Element vertex = header.Elements.FirstOrDefault(e => e.Name == "vertex")
                ?? throw new InvalidDataException("В textured PLY отсутствует vertex element.");
            Element face = header.Elements.FirstOrDefault(e => e.Name == "face")
                ?? throw new InvalidDataException("В textured PLY отсутствует face element.");
            if (!face.Properties.Any(p => p.IsList && (p.Name == "vertex_indices" || p.Name == "vertex_index")))
                throw new InvalidDataException("В textured PLY отсутствуют индексы граней.");
            ReadVertices(stream, header, vertex, out xs, out ys, out zs, out reds, out greens, out blues);
        }

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        for (int i = 0; i < xs.Length; i++)
        {
            if (!float.IsFinite(xs[i]) || !float.IsFinite(ys[i]) || !float.IsFinite(zs[i])) continue;
            minX = Math.Min(minX, xs[i]); maxX = Math.Max(maxX, xs[i]);
            minY = Math.Min(minY, ys[i]); maxY = Math.Max(maxY, ys[i]);
        }
        if (!(maxX > minX) || !(maxY > minY))
            throw new InvalidDataException("Геопривязанный mesh не имеет двумерной площади E/N.");

        string directory = Path.GetDirectoryName(Path.GetFullPath(georeferencedMeshPly))!;
        var textures = new List<TextureImage>();
        var textureIndices = new Dictionary<int, int>();
        try
        {
            for (int i = 0; i < header.TextureFiles.Count; i++)
            {
                string texturePath = Path.Combine(directory, header.TextureFiles[i]);
                if (!File.Exists(texturePath)) continue;
                textureIndices[i] = textures.Count;
                textures.Add(new TextureImage(texturePath));
            }

            Element faceElement = header.Elements.First(e => e.Name == "face");
            bool hasUv = faceElement.Properties.Any(p => p.IsList && p.Name == "texcoord");
            bool hasVertexColor = reds != null && greens != null && blues != null;
            if (textures.Count == 0 && !hasVertexColor)
                throw new InvalidDataException("В textured PLY нет доступных TextureFile и vertex RGB; ортопроекция невозможна.");
            if (textures.Count > 0 && !hasUv && !hasVertexColor)
                throw new InvalidDataException("TextureFile есть, но face texcoord отсутствуют.");

            double spanX = maxX - minX, spanY = maxY - minY;
            double pixelSize = Math.Max(requestedPixelSizeCoordinateUnits,
                Math.Max(spanX, spanY) / maximumDimension);
            int width = Math.Max(1, checked((int)Math.Ceiling(spanX / pixelSize)));
            int height = Math.Max(1, checked((int)Math.Ceiling(spanY / pixelSize)));
            while ((long)width * height > 16_000_000L)
            {
                pixelSize *= 1.05;
                width = Math.Max(1, checked((int)Math.Ceiling(spanX / pixelSize)));
                height = Math.Max(1, checked((int)Math.Ceiling(spanY / pixelSize)));
            }

            progress?.Invoke($"Ортофото: top-down rasterization textured mesh {width}×{height}...");
            var zBuffer = new double[checked(width * height)];
            Array.Fill(zBuffer, double.NegativeInfinity);
            var pixels = new byte[checked(width * height * 4)];
            long coveredPixels = 0;

            using (var stream = new FileStream(georeferencedMeshPly, FileMode.Open, FileAccess.Read, FileShare.Read,
                1024 * 1024, FileOptions.SequentialScan))
            {
                PlyHeader secondHeader = ReadHeader(stream);
                Element vertex = secondHeader.Elements.First(e => e.Name == "vertex");
                Element faces = secondHeader.Elements.First(e => e.Name == "face");
                if (secondHeader.Format == "binary_little_endian")
                {
                    SkipVertices(stream, secondHeader, vertex);
                    using var reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);
                    for (int faceIndex = 0; faceIndex < faces.Count; faceIndex++)
                    {
                        Face face = ReadFaceBinary(reader, faces);
                        coveredPixels += RasterizeFace(face, xs, ys, zs, reds, greens, blues,
                            textures, textureIndices, minX, maxY, pixelSize, width, height, zBuffer, pixels);
                    }
                }
                else
                {
                    using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024 * 1024, leaveOpen: true);
                    for (int vertexIndex = 0; vertexIndex < vertex.Count; vertexIndex++)
                        if (reader.ReadLine() == null) throw new EndOfStreamException("ASCII PLY vertex data truncated.");
                    for (int faceIndex = 0; faceIndex < faces.Count; faceIndex++)
                    {
                        Face face = ReadFaceAscii(reader, faces);
                        coveredPixels += RasterizeFace(face, xs, ys, zs, reds, greens, blues,
                            textures, textureIndices, minX, maxY, pixelSize, width, height, zBuffer, pixels);
                    }
                }
            }

            if (coveredPixels == 0)
                throw new InvalidDataException("Не удалось растеризовать ни одного видимого пикселя из textured mesh.");

            string output = Path.GetFullPath(outputTifPath);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            using (var image = new Mat(height, width, MatType.CV_8UC4, Scalar.All(0)))
            {
                Marshal.Copy(pixels, 0, image.Data, pixels.Length);
                if (!Cv2.ImWrite(output, image))
                    throw new IOException("OpenCV не смог записать TIFF orthophoto.");
            }

            string worldFile = Path.ChangeExtension(output, ".tfw");
            WriteWorldFile(worldFile, pixelSize, minX, maxY);
            string metadata = output + ".json";
            File.WriteAllText(metadata, JsonSerializer.Serialize(new
            {
                algorithm = "hce600-openmvs-textured-mesh-topdown-orthophoto-v1",
                product = "ORTHOPHOTO",
                sourceMesh = Path.GetFullPath(georeferencedMeshPly),
                textureFiles = header.TextureFiles,
                width, height, pixelSizeCoordinateUnits = pixelSize,
                xMinimum = minX, yMaximum = maxY,
                coveredPixels,
                projection = "Top-down textured mesh rasterization; highest Z triangle wins per pixel.",
                coordinateReference = "Local E/N only: МСК-25, Зона 1. Source E/N/H values are copied unchanged; MapInfo TAB declares CoordSys NonEarth Units \"m\". No WGS-84 conversion, EPSG/CRS reprojection, axis swap or vertical-datum transformation is performed.",
                limitations = "Only visible top-facing mesh coverage is represented; vertical facades are not a plan-view orthophoto. Mesh texture quality and gaps are inherited."
            }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

            string tabPath = WriteMapInfoTab(output, width, height, pixelSize, minX, maxY);
            return new OrthophotoResult(true,
                $"Ортофото из textured mesh готово: {width}×{height}; покрыто пикселей {coveredPixels:N0}.",
                output, worldFile, metadata, width, height, pixelSize, coveredPixels) { TabPath = tabPath };
        }
        finally
        {
            foreach (TextureImage texture in textures) texture.Dispose();
        }
    }


    /// <summary>Streams a georeferenced RGB PLY twice and rasterizes the highest Z point per pixel.</summary>
    public static OrthophotoResult BuildFromColoredPointCloudPly(string georeferencedPointCloudPly,
        string outputTifPath, double requestedPixelSizeCoordinateUnits = 0.02,
        int maximumDimension = 12000, Action<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(georeferencedPointCloudPly))
            throw new FileNotFoundException("Геопривязанное цветное облако PLY не найдено.", georeferencedPointCloudPly);
        if (!double.IsFinite(requestedPixelSizeCoordinateUnits) || requestedPixelSizeCoordinateUnits <= 0)
            throw new ArgumentOutOfRangeException(nameof(requestedPixelSizeCoordinateUnits));
        if (maximumDimension < 128 || maximumDimension > 12000)
            throw new ArgumentOutOfRangeException(nameof(maximumDimension));
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        long scanned = 0;
        PlyPointCloudReader.ReadVertices(georeferencedPointCloudPly, vertex =>
        {
            if (!vertex.HasColor)
                throw new InvalidDataException("Для построения цветного ортофотоплана PLY должен содержать RGB-поля red/green/blue.");
            minX = Math.Min(minX, vertex.X); maxX = Math.Max(maxX, vertex.X);
            minY = Math.Min(minY, vertex.Y); maxY = Math.Max(maxY, vertex.Y);
            scanned++;
        }, cancellationToken);
        if (scanned == 0 || !(maxX > minX) || !(maxY > minY))
            throw new InvalidDataException("Цветное облако PLY не содержит достаточной площади E/N для ортофотоплана.");
        double spanX = maxX - minX, spanY = maxY - minY;
        double pixelSize = Math.Max(requestedPixelSizeCoordinateUnits, Math.Max(spanX, spanY) / maximumDimension);
        int width = Math.Max(1, checked((int)Math.Ceiling(spanX / pixelSize)));
        int height = Math.Max(1, checked((int)Math.Ceiling(spanY / pixelSize)));
        while ((long)width * height > 16_000_000L)
        {
            pixelSize *= 1.05;
            width = Math.Max(1, checked((int)Math.Ceiling(spanX / pixelSize)));
            height = Math.Max(1, checked((int)Math.Ceiling(spanY / pixelSize)));
        }
        progress?.Invoke($"Ортофото: растеризация {scanned:N0} RGB-точек в сетку {width}×{height}...");
        int pixelCount = checked(width * height);
        var zBuffer = new double[pixelCount];
        Array.Fill(zBuffer, double.NegativeInfinity);
        var pixels = new byte[checked(pixelCount * 4)];
        long accepted = 0;
        PlyPointCloudReader.ReadVertices(georeferencedPointCloudPly, vertex =>
        {
            if ((accepted & 0x3FFFF) == 0) cancellationToken.ThrowIfCancellationRequested();
            int col = Math.Clamp((int)Math.Floor((vertex.X - minX) / pixelSize), 0, width - 1);
            int row = Math.Clamp((int)Math.Floor((maxY - vertex.Y) / pixelSize), 0, height - 1);
            int index = row * width + col;
            if (vertex.Z > zBuffer[index])
            {
                zBuffer[index] = vertex.Z;
                int offset = index * 4;
                pixels[offset] = vertex.B; pixels[offset + 1] = vertex.G;
                pixels[offset + 2] = vertex.R; pixels[offset + 3] = 255;
            }
            accepted++;
        }, cancellationToken);
        long coveredPixels = zBuffer.LongCount(double.IsFinite);
        if (coveredPixels == 0) throw new InvalidDataException("Не удалось растеризовать ни одной точки цветного облака.");

        // Fill only isolated one-pixel holes with at least five covered neighbours.
        byte[] filledPixels = (byte[])pixels.Clone();
        long filledCount = 0;
        for (int row = 1; row < height - 1; row++)
        {
            if ((row & 127) == 0) cancellationToken.ThrowIfCancellationRequested();
            for (int col = 1; col < width - 1; col++)
            {
                int index = row * width + col;
                if (double.IsFinite(zBuffer[index])) continue;
                int neighbours = 0, bestIndex = -1;
                double bestZ = double.NegativeInfinity;
                for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    if (dx == 0 && dy == 0) continue;
                    int candidate = (row + dy) * width + col + dx;
                    if (!double.IsFinite(zBuffer[candidate])) continue;
                    neighbours++;
                    if (zBuffer[candidate] > bestZ) { bestZ = zBuffer[candidate]; bestIndex = candidate; }
                }
                if (neighbours < 5 || bestIndex < 0) continue;
                Array.Copy(pixels, bestIndex * 4, filledPixels, index * 4, 4);
                filledCount++;
            }
        }
        pixels = filledPixels;
        coveredPixels += filledCount;

        string output = Path.GetFullPath(outputTifPath);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        string temporary = output + ".tmp.tif";
        try
        {
            using var image = new Mat(height, width, MatType.CV_8UC4, Scalar.All(0));
            Marshal.Copy(pixels, 0, image.Data, pixels.Length);
            if (!Cv2.ImWrite(temporary, image))
                throw new IOException("OpenCV не смог записать TIFF из цветного облака.");
            File.Move(temporary, output, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }

        string worldFile = Path.ChangeExtension(output, ".tfw");
        WriteWorldFile(worldFile, pixelSize, minX, maxY);
        string tabPath = WriteMapInfoTab(output, width, height, pixelSize, minX, maxY);
        string metadata = output + ".json";
        File.WriteAllText(metadata, JsonSerializer.Serialize(new
        {
            algorithm = "hce600-rgb-pointcloud-topdown-max-z-v1",
            product = "ORTHOPHOTO",
            sourcePointCloud = Path.GetFullPath(georeferencedPointCloudPly),
            inputVertices = scanned,
            width, height, pixelSizeCoordinateUnits = pixelSize, requestedPixelSizeCoordinateUnits,
            xMinimum = minX, yMaximum = maxY, coveredPixels, filledSinglePixelGaps = filledCount,
            projection = "Top-down RGB point rasterization; highest Z point wins per pixel.",
            coordinateReference = "Local E/N only: МСК-25, Зона 1. Source E/N/H values are copied unchanged; MapInfo TAB declares CoordSys NonEarth Units \"m\". No WGS-84 conversion, EPSG/CRS reprojection, axis swap or vertical-datum transformation is performed.",
            limitations = "Point-cloud orthoprojection, not mesh texture reconstruction. Only isolated one-pixel gaps with at least five valid neighbours are filled."
        }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        progress?.Invoke($"Ортофото готово: {width}×{height}; заполнено мелких пустот {filledCount:N0}.");
        return new OrthophotoResult(true,
            $"Ортофото из цветного облака готово: {width}×{height}; покрыто пикселей {coveredPixels:N0}.",
            output, worldFile, metadata, width, height, pixelSize, coveredPixels) { TabPath = tabPath };
    }

    private static void WriteWorldFile(string worldFile, double pixelSize, double minX, double maxY)
    {
        File.WriteAllLines(worldFile, new[]
        {
            pixelSize.ToString("R", CultureInfo.InvariantCulture), "0", "0",
            (-pixelSize).ToString("R", CultureInfo.InvariantCulture),
            (minX + pixelSize / 2).ToString("R", CultureInfo.InvariantCulture),
            (maxY - pixelSize / 2).ToString("R", CultureInfo.InvariantCulture)
        });
    }

    private static string WriteMapInfoTab(string tifPath, int width, int height,
        double pixelSize, double minX, double maxY)
    {
        string tabPath = Path.ChangeExtension(tifPath, ".tab");
        double left = minX + pixelSize / 2, top = maxY - pixelSize / 2;
        double right = left + (width - 1) * pixelSize;
        double bottom = top - (height - 1) * pixelSize;
        string imageName = Path.GetFileName(tifPath).Replace("\"", "");
        string tab = "!table\n!version 300\n!charset WindowsLatin1\n! Coordinate reference: MSK-25 Zone 1; local E/N values copied unchanged.\n\nDefinition Table\n" +
            "  File \"" + imageName + "\"\n  Type \"RASTER\"\n" +
            $"  (1, 1) ({left.ToString("R", CultureInfo.InvariantCulture)}, {top.ToString("R", CultureInfo.InvariantCulture)}) Label \"Top Left\",\n" +
            $"  ({width}, 1) ({right.ToString("R", CultureInfo.InvariantCulture)}, {top.ToString("R", CultureInfo.InvariantCulture)}) Label \"Top Right\",\n" +
            $"  ({width}, {height}) ({right.ToString("R", CultureInfo.InvariantCulture)}, {bottom.ToString("R", CultureInfo.InvariantCulture)}) Label \"Bottom Right\",\n" +
            $"  (1, {height}) ({left.ToString("R", CultureInfo.InvariantCulture)}, {bottom.ToString("R", CultureInfo.InvariantCulture)}) Label \"Bottom Left\"\n" +
            "  CoordSys NonEarth Units \"m\"\n";
        File.WriteAllText(tabPath, tab, new UTF8Encoding(false));
        return tabPath;
    }

    private static long RasterizeFace(Face face, float[] xs, float[] ys, float[] zs,
        byte[]? reds, byte[]? greens, byte[]? blues, List<TextureImage> textures,
        Dictionary<int, int> textureIndices, double minX, double maxY, double pixelSize,
        int width, int height, double[] zBuffer, byte[] pixels)
    {
        if (face.Indices.Length != 3) return 0;
        int i0 = face.Indices[0], i1 = face.Indices[1], i2 = face.Indices[2];
        if ((uint)i0 >= (uint)xs.Length || (uint)i1 >= (uint)xs.Length || (uint)i2 >= (uint)xs.Length)
            return 0;
        double x0 = (xs[i0] - minX) / pixelSize, y0 = (maxY - ys[i0]) / pixelSize;
        double x1 = (xs[i1] - minX) / pixelSize, y1 = (maxY - ys[i1]) / pixelSize;
        double x2 = (xs[i2] - minX) / pixelSize, y2 = (maxY - ys[i2]) / pixelSize;
        double area = (y1 - y2) * (x0 - x2) + (x2 - x1) * (y0 - y2);
        if (Math.Abs(area) < 1e-12) return 0;

        int minCol = Math.Max(0, (int)Math.Floor(Math.Min(x0, Math.Min(x1, x2))));
        int maxCol = Math.Min(width - 1, (int)Math.Ceiling(Math.Max(x0, Math.Max(x1, x2))));
        int minRow = Math.Max(0, (int)Math.Floor(Math.Min(y0, Math.Min(y1, y2))));
        int maxRow = Math.Min(height - 1, (int)Math.Ceiling(Math.Max(y0, Math.Max(y1, y2))));
        if (minCol > maxCol || minRow > maxRow) return 0;

        TextureImage? texture = null;
        if (face.TexCoords.Length >= 6 && textureIndices.TryGetValue(face.TextureNumber, out int textureIndex))
            texture = textures[textureIndex];
        bool useVertexColor = texture == null && reds != null && greens != null && blues != null;
        if (texture == null && !useVertexColor) return 0;

        long filled = 0;
        for (int row = minRow; row <= maxRow; row++)
        for (int col = minCol; col <= maxCol; col++)
        {
            double px = col + 0.5, py = row + 0.5;
            double w0 = ((y1 - y2) * (px - x2) + (x2 - x1) * (py - y2)) / area;
            double w1 = ((y2 - y0) * (px - x2) + (x0 - x2) * (py - y2)) / area;
            double w2 = 1.0 - w0 - w1;
            if (w0 < -1e-8 || w1 < -1e-8 || w2 < -1e-8) continue;
            int pixelIndex = row * width + col;
            double z = w0 * zs[i0] + w1 * zs[i1] + w2 * zs[i2];
            if (z <= zBuffer[pixelIndex]) continue;

            byte red, green, blue;
            if (texture != null)
            {
                double u = w0 * face.TexCoords[0] + w1 * face.TexCoords[2] + w2 * face.TexCoords[4];
                double v = w0 * face.TexCoords[1] + w1 * face.TexCoords[3] + w2 * face.TexCoords[5];
                texture.Sample(u, v, out red, out green, out blue);
            }
            else
            {
                red = ToByte(w0 * reds![i0] + w1 * reds[i1] + w2 * reds[i2]);
                green = ToByte(w0 * greens![i0] + w1 * greens[i1] + w2 * greens[i2]);
                blue = ToByte(w0 * blues![i0] + w1 * blues[i1] + w2 * blues[i2]);
            }
            bool firstCoverage = double.IsNegativeInfinity(zBuffer[pixelIndex]);
            int offset = pixelIndex * 4;
            pixels[offset] = blue; pixels[offset + 1] = green;
            pixels[offset + 2] = red; pixels[offset + 3] = 255;
            zBuffer[pixelIndex] = z;
            if (firstCoverage) filled++;
        }
        return filled;
    }

    private static PlyHeader ReadHeader(Stream stream)
    {
        using var buffer = new MemoryStream();
        while (true)
        {
            int value = stream.ReadByte();
            if (value < 0) throw new InvalidDataException("PLY header truncated.");
            buffer.WriteByte((byte)value);
            if (buffer.Length > 1024 * 1024) throw new InvalidDataException("PLY header exceeds 1 MiB.");
            if (value == 10)
            {
                string text = Encoding.ASCII.GetString(buffer.ToArray());
                string last = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
                if (last.TrimEnd('\r') == "end_header") break;
            }
        }

        string[] lines = Encoding.ASCII.GetString(buffer.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => x.TrimEnd('\r')).ToArray();
        string format = "";
        var textures = new List<string>();
        var elements = new List<Element>();
        Element? current = null;
        foreach (string line in lines)
        {
            string[] p = line.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length == 0) continue;
            if (p[0] == "format" && p.Length >= 2) format = p[1];
            else if (p[0] == "comment" && line.StartsWith("comment TextureFile ", StringComparison.Ordinal))
                textures.Add(line.Substring("comment TextureFile ".Length).Trim());
            else if (p[0] == "element" && p.Length >= 3)
            {
                if (!int.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int count))
                    throw new InvalidDataException("Invalid PLY element count.");
                current = new Element(p[1], count, new List<Property>());
                elements.Add(current);
            }
            else if (p[0] == "property" && current != null)
            {
                if (p.Length >= 5 && p[1] == "list")
                    current.Properties.Add(new Property(p[4], p[3], true, p[2], p[3]));
                else if (p.Length == 3)
                    current.Properties.Add(new Property(p[2], p[1]));
            }
        }
        if (string.IsNullOrWhiteSpace(format) || elements.Count == 0)
            throw new InvalidDataException("Invalid PLY header.");
        return new PlyHeader(format, textures, elements);
    }

    private static void ReadVertices(Stream stream, PlyHeader header, Element vertex,
        out float[] xs, out float[] ys, out float[] zs, out byte[]? reds, out byte[]? greens, out byte[]? blues)
    {
        int xIndex = vertex.Properties.FindIndex(p => p.Name == "x");
        int yIndex = vertex.Properties.FindIndex(p => p.Name == "y");
        int zIndex = vertex.Properties.FindIndex(p => p.Name == "z");
        int rIndex = vertex.Properties.FindIndex(p => p.Name == "red");
        int gIndex = vertex.Properties.FindIndex(p => p.Name == "green");
        int bIndex = vertex.Properties.FindIndex(p => p.Name == "blue");
        if (xIndex < 0 || yIndex < 0 || zIndex < 0) throw new InvalidDataException("PLY XYZ properties missing.");
        xs = new float[vertex.Count]; ys = new float[vertex.Count]; zs = new float[vertex.Count];
        reds = rIndex >= 0 && gIndex >= 0 && bIndex >= 0 ? new byte[vertex.Count] : null;
        greens = reds == null ? null : new byte[vertex.Count];
        blues = reds == null ? null : new byte[vertex.Count];

        if (header.Format == "binary_little_endian")
        {
            using var reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);
            for (int i = 0; i < vertex.Count; i++)
            for (int p = 0; p < vertex.Properties.Count; p++)
            {
                Property property = vertex.Properties[p];
                if (property.IsList) throw new InvalidDataException("List property in PLY vertex element is unsupported.");
                double value = ReadScalar(reader, property.Type);
                AssignVertexValue(i, p, value, xIndex, yIndex, zIndex, rIndex, gIndex, bIndex,
                    xs, ys, zs, reds, greens, blues);
            }
        }
        else
        {
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024 * 1024, leaveOpen: true);
            for (int i = 0; i < vertex.Count; i++)
            {
                string? line = reader.ReadLine();
                if (line == null) throw new EndOfStreamException("ASCII PLY vertex data truncated.");
                string[] tokens = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length < vertex.Properties.Count) throw new InvalidDataException("Invalid ASCII PLY vertex row.");
                for (int p = 0; p < vertex.Properties.Count; p++)
                {
                    double value = double.Parse(tokens[p], NumberStyles.Float, CultureInfo.InvariantCulture);
                    AssignVertexValue(i, p, value, xIndex, yIndex, zIndex, rIndex, gIndex, bIndex,
                        xs, ys, zs, reds, greens, blues);
                }
            }
        }
    }

    private static void AssignVertexValue(int i, int propertyIndex, double value,
        int xIndex, int yIndex, int zIndex, int rIndex, int gIndex, int bIndex,
        float[] xs, float[] ys, float[] zs, byte[]? reds, byte[]? greens, byte[]? blues)
    {
        if (propertyIndex == xIndex) xs[i] = (float)value;
        else if (propertyIndex == yIndex) ys[i] = (float)value;
        else if (propertyIndex == zIndex) zs[i] = (float)value;
        else if (propertyIndex == rIndex && reds != null) reds[i] = ToByte(value);
        else if (propertyIndex == gIndex && greens != null) greens[i] = ToByte(value);
        else if (propertyIndex == bIndex && blues != null) blues[i] = ToByte(value);
    }

    private static void SkipVertices(Stream stream, PlyHeader header, Element vertex)
    {
        if (header.Format == "binary_little_endian")
        {
            using var reader = new BinaryReader(stream, Encoding.ASCII, leaveOpen: true);
            for (int i = 0; i < vertex.Count; i++)
                foreach (Property property in vertex.Properties)
                {
                    if (property.IsList) throw new InvalidDataException("List property in vertex element unsupported.");
                    _ = ReadScalar(reader, property.Type);
                }
        }
        else
        {
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024 * 1024, leaveOpen: true);
            for (int i = 0; i < vertex.Count; i++)
                if (reader.ReadLine() == null) throw new EndOfStreamException("ASCII PLY vertex data truncated.");
        }
    }

    private static Face ReadFaceBinary(BinaryReader reader, Element faceElement)
    {
        int[] indices = Array.Empty<int>();
        double[] tex = Array.Empty<double>();
        int texNumber = 0;
        foreach (Property property in faceElement.Properties)
        {
            if (property.IsList)
            {
                int count = checked((int)ReadInteger(reader, property.CountType));
                if (property.Name == "vertex_indices" || property.Name == "vertex_index")
                {
                    indices = new int[count];
                    for (int i = 0; i < count; i++) indices[i] = checked((int)ReadInteger(reader, property.ItemType));
                }
                else if (property.Name == "texcoord")
                {
                    tex = new double[count];
                    for (int i = 0; i < count; i++) tex[i] = ReadScalar(reader, property.ItemType);
                }
                else for (int i = 0; i < count; i++) _ = ReadScalar(reader, property.ItemType);
            }
            else
            {
                double value = ReadScalar(reader, property.Type);
                if (property.Name == "texnumber") texNumber = checked((int)value);
            }
        }
        return new Face(indices, tex, texNumber);
    }

    private static Face ReadFaceAscii(StreamReader reader, Element faceElement)
    {
        string? line = reader.ReadLine();
        if (line == null) throw new EndOfStreamException("ASCII PLY face data truncated.");
        string[] tokens = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        int cursor = 0, texNumber = 0;
        int[] indices = Array.Empty<int>();
        double[] tex = Array.Empty<double>();
        foreach (Property property in faceElement.Properties)
        {
            if (property.IsList)
            {
                int count = int.Parse(tokens[cursor++], CultureInfo.InvariantCulture);
                if (property.Name == "vertex_indices" || property.Name == "vertex_index")
                {
                    indices = new int[count];
                    for (int i = 0; i < count; i++) indices[i] = int.Parse(tokens[cursor++], CultureInfo.InvariantCulture);
                }
                else if (property.Name == "texcoord")
                {
                    tex = new double[count];
                    for (int i = 0; i < count; i++) tex[i] = double.Parse(tokens[cursor++], NumberStyles.Float, CultureInfo.InvariantCulture);
                }
                else cursor += count;
            }
            else
            {
                double value = double.Parse(tokens[cursor++], NumberStyles.Float, CultureInfo.InvariantCulture);
                if (property.Name == "texnumber") texNumber = checked((int)value);
            }
        }
        return new Face(indices, tex, texNumber);
    }

    private static long ReadInteger(BinaryReader reader, string type) => type switch
    {
        "char" or "int8" => reader.ReadSByte(),
        "uchar" or "uint8" => reader.ReadByte(),
        "short" or "int16" => reader.ReadInt16(),
        "ushort" or "uint16" => reader.ReadUInt16(),
        "int" or "int32" => reader.ReadInt32(),
        "uint" or "uint32" => reader.ReadUInt32(),
        _ => throw new InvalidDataException("Unsupported PLY list count/index type: " + type)
    };

    private static double ReadScalar(BinaryReader reader, string type) => type switch
    {
        "char" or "int8" => reader.ReadSByte(),
        "uchar" or "uint8" => reader.ReadByte(),
        "short" or "int16" => reader.ReadInt16(),
        "ushort" or "uint16" => reader.ReadUInt16(),
        "int" or "int32" => reader.ReadInt32(),
        "uint" or "uint32" => reader.ReadUInt32(),
        "float" or "float32" => reader.ReadSingle(),
        "double" or "float64" => reader.ReadDouble(),
        _ => throw new InvalidDataException("Unsupported PLY scalar type: " + type)
    };

    private static byte ToByte(double value) => (byte)Math.Clamp((int)Math.Round(value), 0, 255);
}
