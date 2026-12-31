using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace ExpertNormCAD.Core;

public static class Hce600PooledZoneSplitter
{
    public sealed record Result(string WorkingPath, string OverviewPath, long WorkingPoints, long OverviewPoints);
    public sealed record PrimaryOwnerCamera(string FrameId, string BlockId, double Easting,
        double Northing, double Height);

    private sealed class OwnershipNode
    {
        public PrimaryOwnerCamera Camera { get; }
        public OwnershipNode? Left { get; }
        public OwnershipNode? Right { get; }
        public int Axis { get; }
        public OwnershipNode(PrimaryOwnerCamera camera, OwnershipNode? left, OwnershipNode? right, int axis)
        { Camera = camera; Left = left; Right = right; Axis = axis; }
    }

    private sealed class Node
    {
        public Hce600CameraAccuracy Camera { get; }
        public Node? Left { get; }
        public Node? Right { get; }
        public int Axis { get; }
        public Node(Hce600CameraAccuracy camera, Node? left, Node? right, int axis)
        { Camera = camera; Left = left; Right = right; Axis = axis; }
    }

    /// <summary>
    /// Разделение по ближайшему зарегистрированному центру камеры.
    /// OpenMVS PLY не содержит точного идентификатора камеры-наблюдателя для каждой вершины;
    /// метод формирует пространственную оценку зон, а не пиксельную карту видимости.
    /// </summary>
    public static Result Split(string sourcePly, string workingPath, string overviewPath,
        IReadOnlyList<Hce600CameraAccuracy> cameras, CancellationToken token = default,
        double guardRadiusMeters = 10.0,
        IReadOnlyList<PrimaryOwnerCamera>? globalPrimaryOwners = null,
        string? currentBlockId = null,
        double groundCorridorRadiusMeters = 10.0)
    {
        if (!double.IsFinite(guardRadiusMeters) || guardRadiusMeters < 0)
            throw new ArgumentOutOfRangeException(nameof(guardRadiusMeters),
                "Защитный радиус должен быть конечным и неотрицательным.");
        if (!double.IsFinite(groundCorridorRadiusMeters) || groundCorridorRadiusMeters < 0)
            throw new ArgumentOutOfRangeException(nameof(groundCorridorRadiusMeters),
                "Радиус наземного RTK-коридора должен быть конечным и неотрицательным.");
        if (!File.Exists(sourcePly)) throw new FileNotFoundException("Геопривязанное облако не найдено.", sourcePly);
        if (cameras == null || cameras.Count == 0)
            throw new InvalidDataException("Нет индивидуальных оценок зарегистрированных камер; зональное разделение запрещено.");
        if (cameras.Any(c => !double.IsFinite(c.Easting) || !double.IsFinite(c.Northing)))
            throw new InvalidDataException("В отчёте камер есть некорректные координаты E/N.");
        OwnershipNode? ownerTree = null;
        if (globalPrimaryOwners is not null)
        {
            if (globalPrimaryOwners.Count == 0 || string.IsNullOrWhiteSpace(currentBlockId))
                throw new InvalidDataException("Global Primary surface ownership requires owner cameras and a current block ID.");
            if (globalPrimaryOwners.Any(x => !double.IsFinite(x.Easting) ||
                !double.IsFinite(x.Northing) || !double.IsFinite(x.Height) ||
                string.IsNullOrWhiteSpace(x.BlockId)))
                throw new InvalidDataException("Global Primary ownership contains invalid camera centres.");
            ownerTree = BuildOwners(globalPrimaryOwners.ToArray(), 0);
        }
        bool IsOwned(PlyPointCloudReader.Vertex vertex)
        {
            if (ownerTree is null) return true;
            var nearestOwner = NearestOwner(ownerTree, vertex.X, vertex.Y, vertex.Z, null, double.PositiveInfinity);
            return nearestOwner is not null &&
                nearestOwner.BlockId.Equals(currentBlockId, StringComparison.Ordinal);
        }

        var tree = Build(cameras.ToArray(), 0);
        var inaccurate = cameras.Where(c => !c.WithinEngineeringTolerance).ToArray();
        Node? inaccurateTree = inaccurate.Length == 0 ? null : Build(inaccurate, 0);
        int goodCount = cameras.Count(c => c.WithinEngineeringTolerance);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(workingPath))!);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(overviewPath))!);

        if (goodCount == 0)
        {
            TryDelete(workingPath);
            TryDelete(Path.ChangeExtension(workingPath, ".json"));
            long overviewCount = WriteSubset(sourcePly, overviewPath, IsOwned, token);
            return new Result(workingPath, overviewPath, 0, overviewCount);
        }
        string workingBody = workingPath + ".body.tmp";
        string overviewBody = overviewPath + ".body.tmp";
        long working = 0, overview = 0;
        try
        {
            using (var w = new StreamWriter(workingBody, false, new UTF8Encoding(false)))
            using (var o = new StreamWriter(overviewBody, false, new UTF8Encoding(false)))
            {
                PlyPointCloudReader.ReadVertices(sourcePly, vertex =>
                {
                    if (!double.IsFinite(vertex.X) || !double.IsFinite(vertex.Y) || !double.IsFinite(vertex.Z)) return;
                    if (!IsOwned(vertex)) return;
                    bool insideGuard = inaccurateTree != null && guardRadiusMeters > 0 &&
                        Nearest(inaccurateTree, vertex.X, vertex.Y, null, double.PositiveInfinity) is { } bad &&
                        Math.Pow(vertex.X - bad.Easting, 2) + Math.Pow(vertex.Y - bad.Northing, 2)
                            <= guardRadiusMeters * guardRadiusMeters;
                    var nearest = insideGuard ? null :
                        Nearest(tree, vertex.X, vertex.Y, null, double.PositiveInfinity);
                    double dx = nearest is null ? double.PositiveInfinity : vertex.X - nearest.Easting;
                    double dy = nearest is null ? double.PositiveInfinity : vertex.Y - nearest.Northing;
                    double dz = nearest is null ? double.PositiveInfinity : vertex.Z - nearest.Height;
                    double groundDistance = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                    bool insideGroundCorridor = nearest is not null &&
                        (groundCorridorRadiusMeters <= 0 || groundDistance <= groundCorridorRadiusMeters);
                    bool isWorking = !insideGuard && insideGroundCorridor &&
                        nearest?.WithinEngineeringTolerance == true;
                    WriteVertex(isWorking ? w : o, vertex);
                    if (isWorking) working++; else overview++;
                }, token);
            }
            Publish(workingBody, workingPath, working);
            Publish(overviewBody, overviewPath, overview);
            return new Result(workingPath, overviewPath, working, overview);
        }
        catch
        {
            TryDelete(workingBody); TryDelete(overviewBody);
            throw;
        }
    }

    private static long WriteSubset(string source, string destination,
        Func<PlyPointCloudReader.Vertex, bool> predicate, CancellationToken token)
    {
        string body = destination + ".body.tmp";
        long count = 0;
        try
        {
            using (var writer = new StreamWriter(body, false, new UTF8Encoding(false)))
                PlyPointCloudReader.ReadVertices(source, vertex =>
                {
                    if (!double.IsFinite(vertex.X) || !double.IsFinite(vertex.Y) || !double.IsFinite(vertex.Z) || !predicate(vertex)) return;
                    WriteVertex(writer, vertex); count++;
                }, token);
            Publish(body, destination, count);
            return count;
        }
        catch { TryDelete(body); throw; }
    }

    private static void WriteVertex(StreamWriter writer, PlyPointCloudReader.Vertex v)
    {
        writer.Write(v.X.ToString("R", CultureInfo.InvariantCulture)); writer.Write(' ');
        writer.Write(v.Y.ToString("R", CultureInfo.InvariantCulture)); writer.Write(' ');
        writer.Write(v.Z.ToString("R", CultureInfo.InvariantCulture)); writer.Write(' ');
        writer.Write(v.HasColor ? v.R : (byte)180); writer.Write(' ');
        writer.Write(v.HasColor ? v.G : (byte)180); writer.Write(' ');
        writer.WriteLine(v.HasColor ? v.B : (byte)180);
    }

    private static void Publish(string body, string destination, long count)
    {
        string temp = destination + ".tmp";
        using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            byte[] header = Encoding.ASCII.GetBytes("ply\nformat ascii 1.0\ncomment HCE600 camera-zone split; source E/N/H coordinates preserved\nelement vertex " +
                count.ToString(CultureInfo.InvariantCulture) + "\nproperty double x\nproperty double y\nproperty double z\nproperty uchar red\nproperty uchar green\nproperty uchar blue\nend_header\n");
            output.Write(header);
            using var input = new FileStream(body, FileMode.Open, FileAccess.Read, FileShare.Read);
            input.CopyTo(output);
        }
        File.Move(temp, destination, overwrite: true);
        TryDelete(body);
    }

    private static OwnershipNode BuildOwners(PrimaryOwnerCamera[] cameras, int depth)
    {
        int axis = depth % 3;
        var ordered = axis switch
        {
            0 => cameras.OrderBy(x => x.Easting).ThenBy(x => x.FrameId, StringComparer.Ordinal).ToArray(),
            1 => cameras.OrderBy(x => x.Northing).ThenBy(x => x.FrameId, StringComparer.Ordinal).ToArray(),
            _ => cameras.OrderBy(x => x.Height).ThenBy(x => x.FrameId, StringComparer.Ordinal).ToArray()
        };
        int mid = ordered.Length / 2;
        return new OwnershipNode(ordered[mid],
            mid == 0 ? null : BuildOwners(ordered[..mid], depth + 1),
            mid + 1 >= ordered.Length ? null : BuildOwners(ordered[(mid + 1)..], depth + 1), axis);
    }

    private static PrimaryOwnerCamera? NearestOwner(OwnershipNode? node,
        double x, double y, double z, PrimaryOwnerCamera? best, double bestDistance)
    {
        if (node is null) return best;
        double dx = x - node.Camera.Easting;
        double dy = y - node.Camera.Northing;
        double dz = z - node.Camera.Height;
        double distance = dx * dx + dy * dy + dz * dz;
        bool betterTie = Math.Abs(distance - bestDistance) <= 1e-12 && best is not null &&
            (StringComparer.Ordinal.Compare(node.Camera.BlockId, best.BlockId) < 0 ||
             (node.Camera.BlockId == best.BlockId &&
              StringComparer.Ordinal.Compare(node.Camera.FrameId, best.FrameId) < 0));
        if (distance < bestDistance || betterTie)
        {
            best = node.Camera;
            bestDistance = distance;
        }
        double delta = node.Axis == 0 ? dx : node.Axis == 1 ? dy : dz;
        OwnershipNode? near = delta <= 0 ? node.Left : node.Right;
        OwnershipNode? far = delta <= 0 ? node.Right : node.Left;
        best = NearestOwner(near, x, y, z, best, bestDistance);
        double currentBest = best is null ? double.PositiveInfinity :
            Math.Pow(x - best.Easting, 2) + Math.Pow(y - best.Northing, 2) +
            Math.Pow(z - best.Height, 2);
        if (delta * delta <= currentBest)
            best = NearestOwner(far, x, y, z, best, currentBest);
        return best;
    }

    private static Node Build(Hce600CameraAccuracy[] points, int depth)
    {
        int axis = depth & 1;
        var ordered = axis == 0
            ? points.OrderBy(p => p.Easting).ToArray()
            : points.OrderBy(p => p.Northing).ToArray();
        int mid = ordered.Length / 2;
        return new Node(ordered[mid],
            mid == 0 ? null : Build(ordered[..mid], depth + 1),
            mid + 1 >= ordered.Length ? null : Build(ordered[(mid + 1)..], depth + 1), axis);
    }

    private static Hce600CameraAccuracy? Nearest(Node? node, double x, double y,
        Hce600CameraAccuracy? best, double bestDistance)
    {
        if (node == null) return best;
        double dx = x - node.Camera.Easting, dy = y - node.Camera.Northing;
        double distance = dx * dx + dy * dy;
        if (distance < bestDistance) { best = node.Camera; bestDistance = distance; }
        double delta = node.Axis == 0 ? dx : dy;
        Node? near = delta <= 0 ? node.Left : node.Right;
        Node? far = delta <= 0 ? node.Right : node.Left;
        best = Nearest(near, x, y, best, bestDistance);
        double currentBest = best == null ? double.PositiveInfinity :
            Math.Pow(x - best.Easting, 2) + Math.Pow(y - best.Northing, 2);
        if (delta * delta <= currentBest) best = Nearest(far, x, y, best, currentBest);
        return best;
    }

    private static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }
}
