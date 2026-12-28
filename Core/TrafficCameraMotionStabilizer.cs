using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace ExpertNormCAD.Core;

/// <summary>
/// Estimates frame-to-frame camera motion from stationary background features.
/// Moving vehicle boxes are masked before feature detection; a robust similarity
/// transform is fitted with a deterministic RANSAC sample. The returned transform
/// maps coordinates from the previous frame into the current frame.
/// </summary>
public sealed class TrafficCameraMotionStabilizer : IDisposable
{
    private Mat? _previousGray;
    private Point2f[] _previousFeatures = Array.Empty<Point2f>();
    private bool _disposed;

    public TrafficCameraMotionEstimate Update(Mat frame, IReadOnlyCollection<TrafficBoundingBox>? movingObjects = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Empty()) throw new ArgumentException("Кадр для стабилизации пуст.", nameof(frame));

        using var gray = new Mat();
        if (frame.Channels() == 1) frame.CopyTo(gray);
        else if (frame.Channels() == 3) Cv2.CvtColor(frame, gray, ColorConversionCodes.BGR2GRAY);
        else if (frame.Channels() == 4) Cv2.CvtColor(frame, gray, ColorConversionCodes.BGRA2GRAY);
        else throw new ArgumentException("Неподдерживаемое число каналов кадра.", nameof(frame));

        using var mask = new Mat(gray.Size(), MatType.CV_8UC1, Scalar.White);
        if (movingObjects != null)
        {
            foreach (var box in movingObjects)
            {
                if (!double.IsFinite(box.Left) || !double.IsFinite(box.Top) ||
                    !double.IsFinite(box.Right) || !double.IsFinite(box.Bottom)) continue;
                double padX = Math.Max(8, box.Width * 0.18);
                double padY = Math.Max(8, box.Height * 0.18);
                int left = Math.Clamp((int)Math.Floor(box.Left - padX), 0, gray.Width - 1);
                int top = Math.Clamp((int)Math.Floor(box.Top - padY), 0, gray.Height - 1);
                int right = Math.Clamp((int)Math.Ceiling(box.Right + padX), 0, gray.Width - 1);
                int bottom = Math.Clamp((int)Math.Ceiling(box.Bottom + padY), 0, gray.Height - 1);
                if (right > left && bottom > top)
                    Cv2.Rectangle(mask, new Rect(left, top, right - left + 1, bottom - top + 1), Scalar.Black, -1);
            }
        }

        Point2f[] currentFeatures = Cv2.GoodFeaturesToTrack(gray, 600, 0.01, 8,
            mask, 3, false, 0.04);

        if (_previousGray == null || _previousGray.Size() != gray.Size() || _previousFeatures.Length < 12)
        {
            ReplacePrevious(gray, currentFeatures);
            return new TrafficCameraMotionEstimate(TrafficAffineTransform.Identity, false,
                currentFeatures.Length, 0, 0, 0, "INITIALIZED");
        }

        using var previousPoints = Mat.FromArray(_previousFeatures);
        using var nextPointsMat = new Mat();
        using var statusMat = new Mat();
        using var errorsMat = new Mat();
        Cv2.CalcOpticalFlowPyrLK(_previousGray, gray, previousPoints,
            nextPointsMat, statusMat, errorsMat, new Size(21, 21), 3,
            new TermCriteria(CriteriaTypes.Eps | CriteriaTypes.Count, 30, 0.01),
            OpticalFlowFlags.None, 0.0001);
        float[] nextPointValues = new float[_previousFeatures.Length * 2];
        byte[] status = new byte[_previousFeatures.Length];
        float[] errors = new float[_previousFeatures.Length];
        Marshal.Copy(nextPointsMat.Data, nextPointValues, 0, nextPointValues.Length);
        Marshal.Copy(statusMat.Data, status, 0, status.Length);
        Marshal.Copy(errorsMat.Data, errors, 0, errors.Length);
        var nextPoints = new Point2f[_previousFeatures.Length];
        for (int i = 0; i < nextPoints.Length; i++)
            nextPoints[i] = new Point2f(nextPointValues[i * 2], nextPointValues[i * 2 + 1]);

        var from = new List<Point2f>(nextPoints.Length);
        var to = new List<Point2f>(nextPoints.Length);
        for (int i = 0; i < nextPoints.Length; i++)
        {
            if (i >= status.Length || status[i] == 0 ||
                (i < errors.Length && (!float.IsFinite(errors[i]) || errors[i] > 45)))
                continue;
            Point2f a = _previousFeatures[i], b = nextPoints[i];
            if (!float.IsFinite(b.X) || !float.IsFinite(b.Y) ||
                b.X < 0 || b.Y < 0 || b.X >= gray.Width || b.Y >= gray.Height)
                continue;
            from.Add(a);
            to.Add(b);
        }

        var estimate = EstimateSimilarity(from, to, gray.Width, gray.Height);
        // Keep the last trusted background keyframe when tracking is lost or the
        // apparent motion is outside the safe envelope. Replacing it with an
        // unverified frame makes a temporary pan permanent and prevents reacquisition
        // when the camera returns to the original view.
        if (estimate.Applied)
            ReplacePrevious(gray, currentFeatures);
        return estimate;
    }

    private static TrafficCameraMotionEstimate EstimateSimilarity(
        IReadOnlyList<Point2f> from, IReadOnlyList<Point2f> to, int width, int height)
    {
        int count = Math.Min(from.Count, to.Count);
        if (count < 12)
            return new TrafficCameraMotionEstimate(TrafficAffineTransform.Identity, false, count, 0, 0, 0, "NOT_ENOUGH_BACKGROUND_FEATURES");

        double bestA = 1, bestB = 0, bestTx = 0, bestTy = 0;
        int bestInliers = 0;
        var inlierIndices = new List<int>();
        int samples = Math.Min(160, count * (count - 1) / 2);
        for (int sample = 0; sample < samples; sample++)
        {
            int i = (sample * 37 + 3) % count;
            int j = (sample * 97 + 17) % count;
            if (i == j) j = (j + 1) % count;
            double dx = from[j].X - from[i].X;
            double dy = from[j].Y - from[i].Y;
            double denominator = dx * dx + dy * dy;
            if (denominator < 25) continue;
            double ux = to[j].X - to[i].X;
            double uy = to[j].Y - to[i].Y;
            double a = (dx * ux + dy * uy) / denominator;
            double b = (dx * uy - dy * ux) / denominator;
            double tx = to[i].X - (a * from[i].X - b * from[i].Y);
            double ty = to[i].Y - (b * from[i].X + a * from[i].Y);
            var candidate = new List<int>();
            for (int k = 0; k < count; k++)
            {
                double px = a * from[k].X - b * from[k].Y + tx;
                double py = b * from[k].X + a * from[k].Y + ty;
                double residual = Math.Sqrt(Math.Pow(px - to[k].X, 2) + Math.Pow(py - to[k].Y, 2));
                if (residual <= 3.5) candidate.Add(k);
            }
            if (candidate.Count > bestInliers)
            {
                bestInliers = candidate.Count;
                bestA = a; bestB = b; bestTx = tx; bestTy = ty;
                inlierIndices = candidate;
            }
        }

        if (bestInliers < 12 || bestInliers / (double)count < 0.45 ||
            !TryFitSimilarity(from, to, inlierIndices, out bestA, out bestB, out bestTx, out bestTy))
            return new TrafficCameraMotionEstimate(TrafficAffineTransform.Identity, false, count,
                bestInliers, 0, 0, "BACKGROUND_MOTION_NOT_CONFIDENT");

        double scale = Math.Sqrt(bestA * bestA + bestB * bestB);
        double rotation = Math.Atan2(bestB, bestA) * 180.0 / Math.PI;
        double translation = Math.Sqrt(bestTx * bestTx + bestTy * bestTy);
        if (!double.IsFinite(scale) || scale < 0.88 || scale > 1.12 ||
            Math.Abs(rotation) > 12 || translation > Math.Max(width, height) * 0.12)
            return new TrafficCameraMotionEstimate(TrafficAffineTransform.Identity, false, count,
                bestInliers, translation, rotation, "CAMERA_MOTION_OUTSIDE_SAFE_LIMITS");

        var transform = new TrafficAffineTransform(bestA, -bestB, bestTx, bestB, bestA, bestTy);
        return new TrafficCameraMotionEstimate(transform, true, count, bestInliers,
            translation, rotation, "BACKGROUND_TRACKED");
    }

    private static bool TryFitSimilarity(IReadOnlyList<Point2f> from, IReadOnlyList<Point2f> to,
        IReadOnlyList<int> indices, out double a, out double b, out double tx, out double ty)
    {
        a = 1; b = tx = ty = 0;
        if (indices.Count < 6) return false;
        double[,] normal = new double[4, 4];
        double[] rhs = new double[4];
        foreach (int i in indices)
        {
            double x = from[i].X, y = from[i].Y, u = to[i].X, v = to[i].Y;
            Accumulate(new[] { x, -y, 1.0, 0.0 }, u);
            Accumulate(new[] { y, x, 0.0, 1.0 }, v);
        }
        var solution = Solve(normal, rhs);
        if (solution == null) return false;
        a = solution[0]; b = solution[1]; tx = solution[2]; ty = solution[3];
        return double.IsFinite(a) && double.IsFinite(b) && double.IsFinite(tx) && double.IsFinite(ty);

        void Accumulate(double[] row, double value)
        {
            for (int r = 0; r < 4; r++)
            {
                rhs[r] += row[r] * value;
                for (int c = 0; c < 4; c++) normal[r, c] += row[r] * row[c];
            }
        }
    }

    private static double[]? Solve(double[,] matrix, double[] vector)
    {
        int n = vector.Length;
        var a = (double[,])matrix.Clone();
        var b = (double[])vector.Clone();
        for (int col = 0; col < n; col++)
        {
            int pivot = col;
            for (int row = col + 1; row < n; row++)
                if (Math.Abs(a[row, col]) > Math.Abs(a[pivot, col])) pivot = row;
            if (Math.Abs(a[pivot, col]) < 1e-10) return null;
            if (pivot != col)
            {
                for (int c = col; c < n; c++) (a[col, c], a[pivot, c]) = (a[pivot, c], a[col, c]);
                (b[col], b[pivot]) = (b[pivot], b[col]);
            }
            double divisor = a[col, col];
            for (int c = col; c < n; c++) a[col, c] /= divisor;
            b[col] /= divisor;
            for (int row = 0; row < n; row++)
            {
                if (row == col) continue;
                double factor = a[row, col];
                for (int c = col; c < n; c++) a[row, c] -= factor * a[col, c];
                b[row] -= factor * b[col];
            }
        }
        return b;
    }

    private void ReplacePrevious(Mat gray, Point2f[] features)
    {
        _previousGray?.Dispose();
        _previousGray = gray.Clone();
        _previousFeatures = features;
    }

    public void Reset()
    {
        _previousGray?.Dispose();
        _previousGray = null;
        _previousFeatures = Array.Empty<Point2f>();
    }

    public void Dispose()
    {
        if (_disposed) return;
        Reset();
        _disposed = true;
    }
}

public readonly record struct TrafficAffineTransform(double M00, double M01, double M02,
    double M10, double M11, double M12)
{
    public static TrafficAffineTransform Identity => new(1, 0, 0, 0, 1, 0);

    public (double X, double Y) Apply(double x, double y) =>
        (M00 * x + M01 * y + M02, M10 * x + M11 * y + M12);

    public TrafficGate Apply(TrafficGate gate)
    {
        var a = Apply(gate.X1, gate.Y1);
        var b = Apply(gate.X2, gate.Y2);
        return new TrafficGate(a.X, a.Y, b.X, b.Y);
    }
}

public sealed record TrafficCameraMotionEstimate(TrafficAffineTransform Transform,
    bool Applied, int TrackedFeatures, int InlierFeatures, double TranslationPixels,
    double RotationDegrees, string Status);
