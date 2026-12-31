using System;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;

namespace ExpertNormCAD.Core;

/// <summary>
/// Applies a world-coordinate Sim(3) directly to a COLMAP binary sparse model.
/// Image 2D observations and point tracks are copied byte-for-byte; no TXT
/// serialization or external COLMAP model_converter process is involved.
/// </summary>
public static class Hce600ColmapBinarySim3
{
    private const ulong MaximumRecordCount = 100_000_000;
    private const int MaximumImageNameBytes = 1_048_576;

    public static (ulong Cameras, ulong Images, ulong Points3D, ulong Observations, ulong TrackElements)
        TransformModel(string sourceDirectory, string outputDirectory, Hce600Sim3Fit fit)
    {
        ArgumentNullException.ThrowIfNull(fit);
        string cameras = Path.Combine(sourceDirectory, "cameras.bin");
        string images = Path.Combine(sourceDirectory, "images.bin");
        string points = Path.Combine(sourceDirectory, "points3D.bin");
        if (!File.Exists(cameras) || !File.Exists(images) || !File.Exists(points))
            throw new FileNotFoundException("COLMAP binary model must contain cameras.bin, images.bin and points3D.bin.");

        if (Directory.Exists(outputDirectory))
            throw new IOException("Refusing to overwrite an existing COLMAP binary model: " + outputDirectory);
        Directory.CreateDirectory(outputDirectory);

        string outputCameras = Path.Combine(outputDirectory, "cameras.bin");
        string outputImages = Path.Combine(outputDirectory, "images.bin");
        string outputPoints = Path.Combine(outputDirectory, "points3D.bin");
        File.Copy(cameras, outputCameras, overwrite: false);

        ulong imageCount;
        ulong observationCount;
        TransformImages(images, outputImages, fit, out imageCount, out observationCount);
        ulong pointCount;
        ulong trackCount;
        TransformPoints(points, outputPoints, fit, out pointCount, out trackCount);

        ulong cameraCount;
        using (var reader = new BinaryReader(File.OpenRead(outputCameras)))
        {
            cameraCount = ReadCount(reader, "camera");
            if (cameraCount == 0)
                throw new InvalidDataException("COLMAP cameras.bin contains no camera records.");
        }

        return (cameraCount, imageCount, pointCount, observationCount, trackCount);
    }

    private static void TransformImages(string input, string output, Hce600Sim3Fit fit,
        out ulong imageCount, out ulong observationCount)
    {
        DQuaternion qRotation = MatrixToQuaternion(fit.Rotation);
        DQuaternion qInverse = qRotation.Conjugate();
        observationCount = 0;
        using var reader = new BinaryReader(File.OpenRead(input), Encoding.UTF8, leaveOpen: false);
        using var writer = new BinaryWriter(File.Create(output), Encoding.UTF8, leaveOpen: false);
        imageCount = ReadCount(reader, "image");
        writer.Write(imageCount);

        for (ulong i = 0; i < imageCount; i++)
        {
            int imageId = reader.ReadInt32();
            double qw = reader.ReadDouble();
            double qx = reader.ReadDouble();
            double qy = reader.ReadDouble();
            double qz = reader.ReadDouble();
            double tx = reader.ReadDouble();
            double ty = reader.ReadDouble();
            double tz = reader.ReadDouble();
            int cameraId = reader.ReadInt32();
            string name = ReadNullTerminatedUtf8(reader);

            DQuaternion q = new DQuaternion(qx, qy, qz, qw).Normalized();
            D3 center = -Rotate(q.Conjugate(), new D3(tx, ty, tz));
            D3 movedCenter = Apply(fit, center);
            DQuaternion movedQ = (q * qInverse).Normalized();
            D3 movedTranslation = -Rotate(movedQ, movedCenter);

            writer.Write(imageId);
            writer.Write(movedQ.W);
            writer.Write(movedQ.X);
            writer.Write(movedQ.Y);
            writer.Write(movedQ.Z);
            writer.Write(movedTranslation.X);
            writer.Write(movedTranslation.Y);
            writer.Write(movedTranslation.Z);
            writer.Write(cameraId);
            WriteNullTerminatedUtf8(writer, name);

            ulong observations = ReadCount(reader, "image 2D observation");
            observationCount = checked(observationCount + observations);
            writer.Write(observations);
            for (ulong j = 0; j < observations; j++)
            {
                // Keep pixel coordinates and point3D associations exactly as stored.
                writer.Write(reader.ReadDouble());
                writer.Write(reader.ReadDouble());
                writer.Write(reader.ReadUInt64());
            }
        }

        EnsureEnd(reader, "images.bin");
    }

    private static void TransformPoints(string input, string output, Hce600Sim3Fit fit,
        out ulong pointCount, out ulong trackCount)
    {
        trackCount = 0;
        using var reader = new BinaryReader(File.OpenRead(input), Encoding.UTF8, leaveOpen: false);
        using var writer = new BinaryWriter(File.Create(output), Encoding.UTF8, leaveOpen: false);
        pointCount = ReadCount(reader, "3D point");
        writer.Write(pointCount);

        for (ulong i = 0; i < pointCount; i++)
        {
            ulong pointId = reader.ReadUInt64();
            D3 moved = Apply(fit, new D3(reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble()));
            writer.Write(pointId);
            writer.Write(moved.X);
            writer.Write(moved.Y);
            writer.Write(moved.Z);

            // RGB and reprojection error are not coordinate-frame dependent.
            writer.Write(reader.ReadByte());
            writer.Write(reader.ReadByte());
            writer.Write(reader.ReadByte());
            writer.Write(reader.ReadDouble());

            ulong trackLength = ReadCount(reader, "3D point track");
            trackCount = checked(trackCount + trackLength);
            writer.Write(trackLength);
            for (ulong j = 0; j < trackLength; j++)
            {
                writer.Write(reader.ReadInt32()); // image_id
                writer.Write(reader.ReadInt32()); // point2D_idx
            }
        }

        EnsureEnd(reader, "points3D.bin");
    }

    private static ulong ReadCount(BinaryReader reader, string recordName)
    {
        ulong count = reader.ReadUInt64();
        if (count > MaximumRecordCount)
            throw new InvalidDataException($"COLMAP {recordName} count is unreasonable: {count.ToString(CultureInfo.InvariantCulture)}.");
        return count;
    }

    private static string ReadNullTerminatedUtf8(BinaryReader reader)
    {
        using var bytes = new MemoryStream();
        while (true)
        {
            byte value = reader.ReadByte();
            if (value == 0) break;
            if (bytes.Length >= MaximumImageNameBytes)
                throw new InvalidDataException("COLMAP image name exceeds the safety limit.");
            bytes.WriteByte(value);
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static void WriteNullTerminatedUtf8(BinaryWriter writer, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length > MaximumImageNameBytes)
            throw new InvalidDataException("COLMAP image name exceeds the safety limit.");
        writer.Write(bytes);
        writer.Write((byte)0);
    }

    private static void EnsureEnd(BinaryReader reader, string fileName)
    {
        if (reader.BaseStream.Position != reader.BaseStream.Length)
            throw new InvalidDataException($"COLMAP {fileName} contains unexpected trailing data.");
    }

    private static D3 Apply(Hce600Sim3Fit fit, D3 point)
    {
        double[,] r = fit.Rotation;
        return new D3(
            fit.Scale * (r[0, 0] * point.X + r[0, 1] * point.Y + r[0, 2] * point.Z) + fit.Tx,
            fit.Scale * (r[1, 0] * point.X + r[1, 1] * point.Y + r[1, 2] * point.Z) + fit.Ty,
            fit.Scale * (r[2, 0] * point.X + r[2, 1] * point.Y + r[2, 2] * point.Z) + fit.Tz);
    }

    private static D3 Rotate(DQuaternion q, D3 value)
    {
        double x = q.X, y = q.Y, z = q.Z, w = q.W;
        double xx = 1 - 2 * (y * y + z * z), xy = 2 * (x * y - z * w), xz = 2 * (x * z + y * w);
        double yx = 2 * (x * y + z * w), yy = 1 - 2 * (x * x + z * z), yz = 2 * (y * z - x * w);
        double zx = 2 * (x * z - y * w), zy = 2 * (y * z + x * w), zz = 1 - 2 * (x * x + y * y);
        return new D3(xx * value.X + xy * value.Y + xz * value.Z,
            yx * value.X + yy * value.Y + yz * value.Z,
            zx * value.X + zy * value.Y + zz * value.Z);
    }

    private static DQuaternion MatrixToQuaternion(double[,] m)
    {
        double trace = m[0, 0] + m[1, 1] + m[2, 2], w, x, y, z;
        if (trace > 0)
        {
            double s = Math.Sqrt(trace + 1) * 2;
            w = .25 * s; x = (m[2, 1] - m[1, 2]) / s; y = (m[0, 2] - m[2, 0]) / s; z = (m[1, 0] - m[0, 1]) / s;
        }
        else if (m[0, 0] > m[1, 1] && m[0, 0] > m[2, 2])
        {
            double s = Math.Sqrt(1 + m[0, 0] - m[1, 1] - m[2, 2]) * 2;
            w = (m[2, 1] - m[1, 2]) / s; x = .25 * s; y = (m[0, 1] + m[1, 0]) / s; z = (m[0, 2] + m[2, 0]) / s;
        }
        else if (m[1, 1] > m[2, 2])
        {
            double s = Math.Sqrt(1 + m[1, 1] - m[0, 0] - m[2, 2]) * 2;
            w = (m[0, 2] - m[2, 0]) / s; x = (m[0, 1] + m[1, 0]) / s; y = .25 * s; z = (m[1, 2] + m[2, 1]) / s;
        }
        else
        {
            double s = Math.Sqrt(1 + m[2, 2] - m[0, 0] - m[1, 1]) * 2;
            w = (m[1, 0] - m[0, 1]) / s; x = (m[0, 2] + m[2, 0]) / s; y = (m[1, 2] + m[2, 1]) / s; z = .25 * s;
        }
        return new DQuaternion(x, y, z, w).Normalized();
    }

    private readonly record struct D3(double X, double Y, double Z)
    {
        public static D3 operator -(D3 value) => new(-value.X, -value.Y, -value.Z);
    }

    private readonly record struct DQuaternion(double X, double Y, double Z, double W)
    {
        public DQuaternion Conjugate() => new(-X, -Y, -Z, W);
        public DQuaternion Normalized()
        {
            double n = Math.Sqrt(X * X + Y * Y + Z * Z + W * W);
            if (!double.IsFinite(n) || n < 1e-15) throw new InvalidDataException("COLMAP image quaternion is degenerate.");
            return new DQuaternion(X / n, Y / n, Z / n, W / n);
        }
        public static DQuaternion operator *(DQuaternion a, DQuaternion b) => new(
            a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
            a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
            a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
            a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);
    }
}
