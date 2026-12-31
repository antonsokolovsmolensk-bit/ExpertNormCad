using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Core;

/// <summary>
/// Calibrated multi-image ray intersection for HCE600 quick point measurements.
/// COLMAP qvec/tvec are world-to-camera; image coordinates use the COLMAP
/// camera convention (+X right, +Y down, +Z forward).
/// This class does not assign a CRS or vertical datum to its output.
/// </summary>
public static class Hce600StereoIntersection
{
    public const string AlgorithmVersion = "hce600-multiray-ls-v1";

    public static bool TryCreateColmapRay(
        string imageName, double pixelX, double pixelY,
        double qw, double qx, double qy, double qz,
        double tx, double ty, double tz,
        double fx, double fy, double cx, double cy,
        double k1, double k2, double p1, double p2,
        out Hce600RayObservation ray, out string error)
    {
        ray = default!;
        error = string.Empty;
        double[] values = { pixelX, pixelY, qw, qx, qy, qz, tx, ty, tz, fx, fy, cx, cy, k1, k2, p1, p2 };
        if (values.Any(v => !double.IsFinite(v)) || fx <= 0 || fy <= 0)
        {
            error = "Координаты пикселя, поза или калибровка содержат недопустимые значения.";
            return false;
        }

        double qNorm = Math.Sqrt(qw * qw + qx * qx + qy * qy + qz * qz);
        if (qNorm < 1e-12)
        {
            error = "COLMAP quaternion имеет нулевую норму.";
            return false;
        }
        qw /= qNorm; qx /= qNorm; qy /= qNorm; qz /= qNorm;

        double xd = (pixelX - cx) / fx;
        double yd = (pixelY - cy) / fy;
        if (!TryUndistortOpenCv(xd, yd, k1, k2, p1, p2, out double x, out double y))
        {
            error = "Не удалось обратить дисторсию OPENCV для выбранного пикселя.";
            return false;
        }

        RotationFromQuaternion(qw, qx, qy, qz, out double[,] r);
        // COLMAP stores world-to-camera: Xc = R * Xw + t.
        // Therefore Cw = -R^T*t and d_world = R^T*[x,y,1].
        Vec3 center = new(
            -(r[0,0] * tx + r[1,0] * ty + r[2,0] * tz),
            -(r[0,1] * tx + r[1,1] * ty + r[2,1] * tz),
            -(r[0,2] * tx + r[1,2] * ty + r[2,2] * tz));
        Vec3 direction = Normalize(new Vec3(
            r[0,0] * x + r[1,0] * y + r[2,0],
            r[0,1] * x + r[1,1] * y + r[2,1],
            r[0,2] * x + r[1,2] * y + r[2,2]));
        if (direction.Length < 0.999)
        {
            error = "Направление луча не удалось нормализовать.";
            return false;
        }
        ray = new Hce600RayObservation(imageName ?? string.Empty, center, direction);
        return true;
    }

    /// <summary>
    /// Applies a calibrated antenna-to-camera lever arm. rotationBodyToWorld is
    /// row-major 3x3 and must map the lever-arm's declared body frame to the
    /// same world frame as antennaPosition. No default offset is ever assumed.
    /// </summary>
    public static bool TryApplyLeverArm(
        Vec3 antennaPosition, Vec3 leverArmBody,
        IReadOnlyList<double> rotationBodyToWorld,
        out Vec3 cameraPosition, out string error,
        double orthogonalityTolerance = 1e-3)
    {
        cameraPosition = antennaPosition;
        error = string.Empty;
        if (rotationBodyToWorld is null || rotationBodyToWorld.Count != 9 ||
            !Finite(antennaPosition) || !Finite(leverArmBody) ||
            rotationBodyToWorld.Any(v => !double.IsFinite(v)))
        {
            error = "Параметры lever-arm или матрица ориентации неполны/некорректны.";
            return false;
        }

        double[,] r = new double[3,3];
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                r[i,j] = rotationBodyToWorld[i * 3 + j];

        // Verify R^T R ~= I and det(R) ~= +1; reject axis/sign conventions
        // that have not been resolved instead of silently applying them.
        double maxError = 0;
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
            {
                double dot = 0;
                for (int k = 0; k < 3; k++) dot += r[k,i] * r[k,j];
                maxError = Math.Max(maxError, Math.Abs(dot - (i == j ? 1 : 0)));
            }
        double det =
            r[0,0] * (r[1,1] * r[2,2] - r[1,2] * r[2,1]) -
            r[0,1] * (r[1,0] * r[2,2] - r[1,2] * r[2,0]) +
            r[0,2] * (r[1,0] * r[2,1] - r[1,1] * r[2,0]);
        if (maxError > orthogonalityTolerance || Math.Abs(det - 1) > orthogonalityTolerance)
        {
            error = $"Матрица ориентации не является проверенной правой ортонормированной матрицей (orthogonality={maxError:G4}, det={det:G6}).";
            return false;
        }

        Vec3 rotated = new(
            r[0,0] * leverArmBody.X + r[0,1] * leverArmBody.Y + r[0,2] * leverArmBody.Z,
            r[1,0] * leverArmBody.X + r[1,1] * leverArmBody.Y + r[1,2] * leverArmBody.Z,
            r[2,0] * leverArmBody.X + r[2,1] * leverArmBody.Y + r[2,2] * leverArmBody.Z);
        cameraPosition = antennaPosition + rotated;
        return true;
    }

    public static Hce600StereoResult Intersect(
        IReadOnlyList<Hce600RayObservation> observations,
        double minimumIntersectionAngleDegrees = 1.0)
    {
        if (observations is null || observations.Count < 2)
            return Hce600StereoResult.Fail("Для стереозасечки нужны минимум два наблюдения.");

        var rays = observations.Where(o => Finite(o.Origin) && Finite(o.Direction) &&
            o.Direction.Length > 0.999 && o.Direction.Length < 1.001).ToList();
        if (rays.Count != observations.Count)
            return Hce600StereoResult.Fail("Одно или несколько наблюдений содержат некорректный луч.");

        double minAngle = 180;
        for (int i = 0; i < rays.Count; i++)
            for (int j = i + 1; j < rays.Count; j++)
            {
                double dot = Math.Clamp(Math.Abs(Dot(rays[i].Direction, rays[j].Direction)), 0, 1);
                double angle = Math.Acos(dot) * 180.0 / Math.PI;
                // The acute line angle is the useful conditioning measure.
                minAngle = Math.Min(minAngle, angle);
            }
        if (minAngle < minimumIntersectionAngleDegrees)
            return Hce600StereoResult.Fail($"Слабая геометрия пересечения: минимальный угол {minAngle:F3}°, требуется не менее {minimumIntersectionAngleDegrees:F3}°.");

        // Minimize sum ||(I - d*d^T)(X-C)||^2 for all observed rays.
        double[,] a = new double[3,3];
        double[] b = new double[3];
        foreach (var ray in rays)
        {
            double[] d = { ray.Direction.X, ray.Direction.Y, ray.Direction.Z };
            double[] c = { ray.Origin.X, ray.Origin.Y, ray.Origin.Z };
            for (int row = 0; row < 3; row++)
            {
                for (int col = 0; col < 3; col++)
                    a[row,col] += (row == col ? 1 : 0) - d[row] * d[col];
                double projected = 0;
                for (int col = 0; col < 3; col++)
                    projected += ((row == col ? 1 : 0) - d[row] * d[col]) * c[col];
                b[row] += projected;
            }
        }
        if (!TrySolve3x3(a, b, out Vec3 point, out double conditionRatio))
            return Hce600StereoResult.Fail("Геометрия лучей вырождена: координаты точки не определяются устойчиво.");

        var residuals = rays.Select(ray => DistanceToRayLine(point, ray)).ToArray();
        double rms = Math.Sqrt(residuals.Average(v => v * v));
        double max = residuals.Max();
        bool inFront = rays.All(ray => Dot(point - ray.Origin, ray.Direction) > 0);
        if (!inFront)
            return Hce600StereoResult.Fail("Решение находится позади хотя бы одной камеры; соответствия кадров или позы требуют проверки.");

        return new Hce600StereoResult(true, point, rms, max, minAngle, conditionRatio,
            rays.Count, AlgorithmVersion, "Стереозасечка рассчитана; проверьте невязки и точность исходных поз.");
    }

    private static bool TryUndistortOpenCv(double xd, double yd, double k1, double k2,
        double p1, double p2, out double x, out double y)
    {
        x = xd; y = yd;
        for (int i = 0; i < 20; i++)
        {
            double r2 = x * x + y * y;
            double radial = 1 + k1 * r2 + k2 * r2 * r2;
            if (!double.IsFinite(radial) || Math.Abs(radial) < 1e-10) return false;
            double dx = 2 * p1 * x * y + p2 * (r2 + 2 * x * x);
            double dy = p1 * (r2 + 2 * y * y) + 2 * p2 * x * y;
            double nextX = (xd - dx) / radial;
            double nextY = (yd - dy) / radial;
            if (!double.IsFinite(nextX) || !double.IsFinite(nextY)) return false;
            double delta = Math.Sqrt((nextX - x) * (nextX - x) + (nextY - y) * (nextY - y));
            x = nextX; y = nextY;
            if (delta < 1e-12) return true;
        }
        return Math.Abs(x - xd) + Math.Abs(y - yd) < 1e-7;
    }

    private static bool TrySolve3x3(double[,] source, double[] rhs, out Vec3 solution, out double conditionRatio)
    {
        solution = default;
        double[,] m = new double[3,4];
        double maxPivot = 0, minPivot = double.PositiveInfinity;
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 3; j++) m[i,j] = source[i,j];
            m[i,3] = rhs[i];
        }
        for (int col = 0; col < 3; col++)
        {
            int pivot = col;
            for (int row = col + 1; row < 3; row++)
                if (Math.Abs(m[row,col]) > Math.Abs(m[pivot,col])) pivot = row;
            double value = Math.Abs(m[pivot,col]);
            if (value < 1e-12) { conditionRatio = 0; return false; }
            maxPivot = Math.Max(maxPivot, value);
            minPivot = Math.Min(minPivot, value);
            if (pivot != col)
                for (int j = col; j < 4; j++) (m[col,j], m[pivot,j]) = (m[pivot,j], m[col,j]);
            double divisor = m[col,col];
            for (int j = col; j < 4; j++) m[col,j] /= divisor;
            for (int row = 0; row < 3; row++)
            {
                if (row == col) continue;
                double factor = m[row,col];
                for (int j = col; j < 4; j++) m[row,j] -= factor * m[col,j];
            }
        }
        conditionRatio = minPivot / maxPivot;
        solution = new Vec3(m[0,3], m[1,3], m[2,3]);
        return Finite(solution);
    }

    private static double DistanceToRayLine(Vec3 point, Hce600RayObservation ray)
    {
        Vec3 delta = point - ray.Origin;
        Vec3 perpendicular = delta - ray.Direction * Dot(delta, ray.Direction);
        return perpendicular.Length;
    }

    private static void RotationFromQuaternion(double w, double x, double y, double z, out double[,] r)
    {
        r = new double[,]
        {
            { 1-2*y*y-2*z*z, 2*x*y-2*z*w, 2*x*z+2*y*w },
            { 2*x*y+2*z*w, 1-2*x*x-2*z*z, 2*y*z-2*x*w },
            { 2*x*z-2*y*w, 2*y*z+2*x*w, 1-2*x*x-2*y*y }
        };
    }

    private static Vec3 Normalize(Vec3 v) => v.Length < 1e-15 ? default : v / v.Length;
    private static double Dot(Vec3 a, Vec3 b) => a.X*b.X + a.Y*b.Y + a.Z*b.Z;
    private static bool Finite(Vec3 v) => double.IsFinite(v.X) && double.IsFinite(v.Y) && double.IsFinite(v.Z);

    public readonly record struct Vec3(double X, double Y, double Z)
    {
        public double Length => Math.Sqrt(X*X + Y*Y + Z*Z);
        public static Vec3 operator +(Vec3 a, Vec3 b) => new(a.X+b.X, a.Y+b.Y, a.Z+b.Z);
        public static Vec3 operator -(Vec3 a, Vec3 b) => new(a.X-b.X, a.Y-b.Y, a.Z-b.Z);
        public static Vec3 operator *(Vec3 a, double s) => new(a.X*s, a.Y*s, a.Z*s);
        public static Vec3 operator /(Vec3 a, double s) => new(a.X/s, a.Y/s, a.Z/s);
    }
}

public sealed record Hce600RayObservation(
    string ImageName,
    Hce600StereoIntersection.Vec3 Origin,
    Hce600StereoIntersection.Vec3 Direction);

public sealed record Hce600StereoResult(
    bool Success,
    Hce600StereoIntersection.Vec3 Point,
    double RmsRayResidual,
    double MaximumRayResidual,
    double MinimumIntersectionAngleDegrees,
    double ConditionRatio,
    int ObservationCount,
    string Algorithm,
    string Message)
{
    public static Hce600StereoResult Fail(string message) =>
        new(false, default, double.NaN, double.NaN, double.NaN, 0, 0,
            Hce600StereoIntersection.AlgorithmVersion, message);
}
