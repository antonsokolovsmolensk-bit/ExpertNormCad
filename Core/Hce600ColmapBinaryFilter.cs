using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ExpertNormCAD.Core;

public sealed record Hce600ColmapBinaryFilterStats(
    ulong Cameras,
    ulong SourceImages,
    ulong RetainedImages,
    ulong ExcludedImages,
    ulong SourcePoints,
    ulong RetainedPoints,
    ulong RemovedPoints,
    ulong SourceTrackElements,
    ulong RetainedTrackElements,
    ulong ClearedImageObservations);

/// <summary>
/// Creates a disposable RTK-filtered COLMAP sparse model without invoking COLMAP
/// image_deleter. Camera records are copied byte-for-byte; image poses and pixel
/// observations are retained, and point tracks are pruned to the surviving images.
/// </summary>
public static class Hce600ColmapBinaryFilter
{
    private const ulong InvalidPoint3DId = ulong.MaxValue;
    private const ulong MaximumRecordCount = 100_000_000;
    private const int MaximumImageNameBytes = 1_048_576;

    private sealed record ImageInfo(int Id, int CameraId, string Name, ulong ObservationCount);

    private readonly record struct TrackElement(int ImageId, int Point2DIndex);

    public static Hce600ColmapBinaryFilterStats FilterModel(
        string sourceDirectory, string outputDirectory, string excludedImageNamesPath)
    {
        if (string.IsNullOrWhiteSpace(sourceDirectory)) throw new ArgumentException("Source model directory is required.", nameof(sourceDirectory));
        if (string.IsNullOrWhiteSpace(outputDirectory)) throw new ArgumentException("Output model directory is required.", nameof(outputDirectory));
        if (string.IsNullOrWhiteSpace(excludedImageNamesPath)) throw new ArgumentException("RTK exclusion list is required.", nameof(excludedImageNamesPath));

        string camerasPath = Path.Combine(sourceDirectory, "cameras.bin");
        string imagesPath = Path.Combine(sourceDirectory, "images.bin");
        string pointsPath = Path.Combine(sourceDirectory, "points3D.bin");
        if (!File.Exists(camerasPath) || !File.Exists(imagesPath) || !File.Exists(pointsPath))
            throw new FileNotFoundException("COLMAP sparse model must contain cameras.bin, images.bin and points3D.bin.");
        if (!File.Exists(excludedImageNamesPath))
            throw new FileNotFoundException("HCE600_RTK_EXCLUDE_IMAGE_NAMES.txt was not found.", excludedImageNamesPath);
        if (Directory.Exists(outputDirectory))
            throw new IOException("Refusing to overwrite an existing filtered COLMAP model: " + outputDirectory);

        var excludedNames = File.ReadAllLines(excludedImageNamesPath)
            .Select(x => x.Trim().TrimStart('\uFEFF'))
            .Where(x => x.Length > 0)
            .ToHashSet(StringComparer.Ordinal);
        if (excludedNames.Count == 0)
            throw new InvalidDataException("RTK exclusion list is empty; refusing to create an ambiguous filtered model.");

        var images = ReadImageIndex(imagesPath);
        var nameToId = images.Values.ToDictionary(x => x.Name, x => x.Id, StringComparer.Ordinal);
        string[] unknownNames = excludedNames.Where(x => !nameToId.ContainsKey(x)).ToArray();
        if (unknownNames.Length > 0)
            throw new InvalidDataException("RTK exclusion list contains image names absent from sparse_aligned_full_ransac: " +
                string.Join(", ", unknownNames.Take(8)) + (unknownNames.Length > 8 ? " ..." : string.Empty));

        var excludedIds = excludedNames.Select(x => nameToId[x]).ToHashSet();
        var retainedImageIds = images.Keys.Where(x => !excludedIds.Contains(x)).ToHashSet();
        if (retainedImageIds.Count == 0)
            throw new InvalidDataException("RTK filtering would remove every registered image.");

        var retainedPointIds = new HashSet<ulong>();
        ScanPointTracks(pointsPath, images, retainedImageIds, retainedPointIds,
            out ulong sourcePoints, out ulong sourceTrackElements, out ulong retainedTrackElements);

        Directory.CreateDirectory(outputDirectory);
        string outputCameras = Path.Combine(outputDirectory, "cameras.bin");
        string outputImages = Path.Combine(outputDirectory, "images.bin");
        string outputPoints = Path.Combine(outputDirectory, "points3D.bin");
        File.Copy(camerasPath, outputCameras, overwrite: false);
        ulong cameraCount = ReadCameraCount(outputCameras);

        WriteFilteredPoints(pointsPath, outputPoints, images, retainedImageIds,
            retainedPointIds, out ulong writtenPoints, out ulong writtenTrackElements);
        WriteFilteredImages(imagesPath, outputImages, images, retainedImageIds,
            retainedPointIds, out ulong writtenImages, out ulong clearedObservations);

        if (writtenImages != (ulong)retainedImageIds.Count ||
            writtenPoints != (ulong)retainedPointIds.Count ||
            writtenTrackElements != retainedTrackElements)
            throw new InvalidDataException("C# COLMAP binary filter output counts do not match its validated input pass.");

        return new Hce600ColmapBinaryFilterStats(
            cameraCount, (ulong)images.Count, writtenImages, (ulong)excludedIds.Count,
            sourcePoints, writtenPoints, sourcePoints - writtenPoints,
            sourceTrackElements, writtenTrackElements, clearedObservations);
    }

    private static Dictionary<int, ImageInfo> ReadImageIndex(string path)
    {
        var images = new Dictionary<int, ImageInfo>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        using var reader = new BinaryReader(File.OpenRead(path), Encoding.UTF8, leaveOpen: false);
        ulong count = ReadCount(reader, "image");
        for (ulong i = 0; i < count; i++)
        {
            int id = reader.ReadInt32();
            _ = reader.ReadDouble(); _ = reader.ReadDouble(); _ = reader.ReadDouble(); _ = reader.ReadDouble();
            _ = reader.ReadDouble(); _ = reader.ReadDouble(); _ = reader.ReadDouble();
            int cameraId = reader.ReadInt32();
            string name = ReadNullTerminatedUtf8(reader);
            ulong observations = ReadCount(reader, "image 2D observation");
            Skip(reader, observations, 24, "images.bin observations");
            if (!images.TryAdd(id, new ImageInfo(id, cameraId, name, observations)))
                throw new InvalidDataException("COLMAP images.bin contains duplicate image_id " + id.ToString(CultureInfo.InvariantCulture));
            if (!names.Add(name))
                throw new InvalidDataException("COLMAP images.bin contains duplicate image name: " + name);
        }
        EnsureEnd(reader, "images.bin");
        return images;
    }

    private static void ScanPointTracks(
        string path, IReadOnlyDictionary<int, ImageInfo> images, HashSet<int> retainedImageIds,
        HashSet<ulong> retainedPointIds, out ulong sourcePoints,
        out ulong sourceTrackElements, out ulong retainedTrackElements)
    {
        sourceTrackElements = 0;
        retainedTrackElements = 0;
        using var reader = new BinaryReader(File.OpenRead(path), Encoding.UTF8, leaveOpen: false);
        sourcePoints = ReadCount(reader, "3D point");
        for (ulong i = 0; i < sourcePoints; i++)
        {
            ulong pointId = reader.ReadUInt64();
            _ = reader.ReadDouble(); _ = reader.ReadDouble(); _ = reader.ReadDouble();
            _ = reader.ReadByte(); _ = reader.ReadByte(); _ = reader.ReadByte();
            _ = reader.ReadDouble();
            ulong trackLength = ReadCount(reader, "3D point track");
            sourceTrackElements = checked(sourceTrackElements + trackLength);
            ulong kept = 0;
            var uniqueTrackElements = new HashSet<(int ImageId, int Point2DIndex)>();
            for (ulong j = 0; j < trackLength; j++)
            {
                int imageId = reader.ReadInt32();
                int point2DIndex = reader.ReadInt32();
                if (!images.TryGetValue(imageId, out var image))
                    throw new InvalidDataException($"points3D.bin point {pointId} references missing image_id {imageId}.");
                if (point2DIndex < 0 || (ulong)point2DIndex >= image.ObservationCount)
                    throw new InvalidDataException($"points3D.bin point {pointId} has out-of-range point2D_idx {point2DIndex} for image {imageId}.");
                if (retainedImageIds.Contains(imageId))
                {
                    if (!uniqueTrackElements.Add((imageId, point2DIndex)))
                        throw new InvalidDataException($"points3D.bin point {pointId} contains a duplicate track element.");
                    kept++;
                }
            }
            if (kept >= 2)
            {
                if (!retainedPointIds.Add(pointId))
                    throw new InvalidDataException("COLMAP points3D.bin contains duplicate point3D_id " + pointId.ToString(CultureInfo.InvariantCulture));
                retainedTrackElements = checked(retainedTrackElements + kept);
            }
        }
        EnsureEnd(reader, "points3D.bin");
    }

    private static void WriteFilteredPoints(
        string input, string output, IReadOnlyDictionary<int, ImageInfo> images,
        HashSet<int> retainedImageIds, HashSet<ulong> retainedPointIds,
        out ulong writtenPoints, out ulong writtenTrackElements)
    {
        writtenPoints = 0;
        writtenTrackElements = 0;
        using var reader = new BinaryReader(File.OpenRead(input), Encoding.UTF8, leaveOpen: false);
        using var stream = File.Create(output);
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        ulong sourceCount = ReadCount(reader, "3D point");
        writer.Write((ulong)0);
        for (ulong i = 0; i < sourceCount; i++)
        {
            ulong pointId = reader.ReadUInt64();
            double x = reader.ReadDouble(), y = reader.ReadDouble(), z = reader.ReadDouble();
            byte red = reader.ReadByte(), green = reader.ReadByte(), blue = reader.ReadByte();
            double error = reader.ReadDouble();
            ulong trackLength = ReadCount(reader, "3D point track");
            var kept = new List<TrackElement>();
            for (ulong j = 0; j < trackLength; j++)
            {
                int imageId = reader.ReadInt32();
                int point2DIndex = reader.ReadInt32();
                if (retainedImageIds.Contains(imageId))
                    kept.Add(new TrackElement(imageId, point2DIndex));
            }
            if (kept.Count < 2)
                continue;
            if (!retainedPointIds.Contains(pointId))
                throw new InvalidDataException("A point passed the track filter but was absent from the validated point-ID set.");
            writer.Write(pointId);
            writer.Write(x); writer.Write(y); writer.Write(z);
            writer.Write(red); writer.Write(green); writer.Write(blue);
            writer.Write(error);
            writer.Write((ulong)kept.Count);
            foreach (var item in kept)
            {
                writer.Write(item.ImageId);
                writer.Write(item.Point2DIndex);
            }
            writtenPoints++;
            writtenTrackElements = checked(writtenTrackElements + (ulong)kept.Count);
        }
        EnsureEnd(reader, "points3D.bin");
        writer.Flush();
        stream.Position = 0;
        writer.Write(writtenPoints);
    }

    private static void WriteFilteredImages(
        string input, string output, IReadOnlyDictionary<int, ImageInfo> imageIndex,
        HashSet<int> retainedImageIds, HashSet<ulong> retainedPointIds,
        out ulong writtenImages, out ulong clearedObservations)
    {
        writtenImages = 0;
        clearedObservations = 0;
        using var reader = new BinaryReader(File.OpenRead(input), Encoding.UTF8, leaveOpen: false);
        using var writer = new BinaryWriter(File.Create(output), Encoding.UTF8, leaveOpen: false);
        ulong sourceCount = ReadCount(reader, "image");
        writer.Write((ulong)retainedImageIds.Count);
        for (ulong i = 0; i < sourceCount; i++)
        {
            int id = reader.ReadInt32();
            double qw = reader.ReadDouble(), qx = reader.ReadDouble(), qy = reader.ReadDouble(), qz = reader.ReadDouble();
            double tx = reader.ReadDouble(), ty = reader.ReadDouble(), tz = reader.ReadDouble();
            int cameraId = reader.ReadInt32();
            string name = ReadNullTerminatedUtf8(reader);
            ulong observations = ReadCount(reader, "image 2D observation");
            bool keep = retainedImageIds.Contains(id);
            if (keep)
            {
                if (!imageIndex.TryGetValue(id, out var indexed) || indexed.Name != name || indexed.CameraId != cameraId)
                    throw new InvalidDataException("images.bin changed between binary filter passes.");
                writer.Write(id);
                writer.Write(qw); writer.Write(qx); writer.Write(qy); writer.Write(qz);
                writer.Write(tx); writer.Write(ty); writer.Write(tz);
                writer.Write(cameraId);
                WriteNullTerminatedUtf8(writer, name);
                writer.Write(observations);
            }
            for (ulong j = 0; j < observations; j++)
            {
                double x = reader.ReadDouble(), y = reader.ReadDouble();
                ulong pointId = reader.ReadUInt64();
                if (!keep) continue;
                if (pointId != InvalidPoint3DId && !retainedPointIds.Contains(pointId))
                {
                    pointId = InvalidPoint3DId;
                    clearedObservations++;
                }
                writer.Write(x); writer.Write(y); writer.Write(pointId);
            }
            if (keep) writtenImages++;
        }
        EnsureEnd(reader, "images.bin");
    }

    private static ulong ReadCameraCount(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path));
        ulong count = ReadCount(reader, "camera");
        if (count == 0) throw new InvalidDataException("COLMAP cameras.bin contains no camera records.");
        return count;
    }

    private static ulong ReadCount(BinaryReader reader, string name)
    {
        ulong count = reader.ReadUInt64();
        if (count > MaximumRecordCount)
            throw new InvalidDataException($"COLMAP {name} count is unreasonable: {count.ToString(CultureInfo.InvariantCulture)}.");
        return count;
    }

    private static void Skip(BinaryReader reader, ulong count, int bytesPerItem, string label)
    {
        long bytes = checked((long)count * bytesPerItem);
        long target = checked(reader.BaseStream.Position + bytes);
        if (target > reader.BaseStream.Length)
            throw new EndOfStreamException("Unexpected end of " + label + ".");
        reader.BaseStream.Position = target;
    }

    private static string ReadNullTerminatedUtf8(BinaryReader reader)
    {
        using var bytes = new MemoryStream();
        while (true)
        {
            byte value = reader.ReadByte();
            if (value == 0) return Encoding.UTF8.GetString(bytes.ToArray());
            if (bytes.Length >= MaximumImageNameBytes)
                throw new InvalidDataException("COLMAP image name exceeds the safety limit.");
            bytes.WriteByte(value);
        }
    }

    private static void WriteNullTerminatedUtf8(BinaryWriter writer, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length > MaximumImageNameBytes)
            throw new InvalidDataException("COLMAP image name exceeds the safety limit.");
        writer.Write(bytes);
        writer.Write((byte)0);
    }

    private static void EnsureEnd(BinaryReader reader, string name)
    {
        if (reader.BaseStream.Position != reader.BaseStream.Length)
            throw new InvalidDataException($"COLMAP {name} contains unexpected trailing data.");
    }
}
