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
    /// Разделение по ближайшей камере с защитным буфером вокруг неточных камер.
    /// OpenMVS PLY не содержит точного идентификатора камеры-наблюдателя для каждой вершины;
    /// метод формирует пространственную оценку зон, а не пиксельную карту видимости.
    /// </summary>
    public static Result Split(string sourcePly, string workingPath, string overviewPath,
        IReadOnlyList<Hce600CameraAccuracy> cameras, CancellationToken token = default,
        double guardRadiusMeters = 10.0)
    {
        if (!double.IsFinite(guardRadiusMeters) || guardRadiusMeters < 0)
            throw new ArgumentOutOfRangeException(nameof(guardRadiusMeters),
                "Защитный радиус должен быть конечным и неотрицательным.");
        if (!File.Exists(sourcePly)) throw new FileNotFoundException("Геопривязанное облако не найдено.", sourcePly);
        if (cameras == null || cameras.Count == 0)
            throw new InvalidDataException("Нет индивидуальных оценок зарегистрированных камер; зональное разделение запрещено.");
        if (cameras.Any(c => !double.IsFinite(c.Easting) || !double.IsFinite(c.Northing)))
            throw new InvalidDataException("В отчёте камер есть некорректные координаты E/N.");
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
            long overviewCount = WriteSubset(sourcePly, overviewPath, _ => true, token);
            return new Result(workingPath, overviewPath, 0, overviewCount);
        }
        if (goodCount == cameras.Count)
        {
            TryDelete(overviewPath);
            TryDelete(Path.ChangeExtension(overviewPath, ".json"));
            long workingCount = WriteSubset(sourcePly, workingPath, _ => true, token);
            return new Result(workingPath, overviewPath, workingCount, 0);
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
                    bool insideGuard = inaccurateTree != null && guardRadiusMeters > 0 &&
                        Nearest(inaccurateTree, vertex.X, vertex.Y, null, double.PositiveInfinity) is { } bad &&
                        Math.Pow(vertex.X - bad.Easting, 2) + Math.Pow(vertex.Y - bad.Northing, 2)
                            <= guardRadiusMeters * guardRadiusMeters;
                    var nearest = insideGuard ? null :
                        Nearest(tree, vertex.X, vertex.Y, null, double.PositiveInfinity);
                    bool isWorking = !insideGuard && nearest?.WithinEngineeringTolerance == true;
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
