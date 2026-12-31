using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace ExpertNormCAD.Core;

/// <summary>
/// Estimates frame-to-frame camera motion from stationary features in the lower
/// road-plane candidate region. Moving vehicle boxes are masked; a robust 3x3
/// homography is fitted with RANSAC and checked for inlier coverage and safe projection.
/// The returned transform maps coordinates from the previous frame into the current frame.
/// </summary>
public sealed class TrafficCameraMotionStabilizer : IDisposable
{
    private Mat? _previousGray;
    private Point2f[] _previousFeatures = Array.Empty<Point2f>();
    private bool _disposed;

    private const double RoadRegionTopFraction = 0.28;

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
        // Prefer stationary features in the lower road-plane candidate region. Features
        // above the horizon are deliberately excluded from the projective fit so that
        // nearby buildings/sky do not dominate the transform used by traffic gates.
        int roadTop = Math.Clamp((int)Math.Round(gray.Height * RoadRegionTopFraction), 0, gray.Height - 1);
        Cv2.Rectangle(mask, new Rect(0, 0, gray.Width, roadTop), Scalar.Black, -1);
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

        Point2f[] currentFeatures = Cv2.GoodFeaturesToTrack(gray, 900, 0.01, 7,
            mask, 3, false, 0.04);

        if (_previousGray == null || _previousGray.Size() != gray.Size() || _previousFeatures.Length < 16)
        {
            ReplacePrevious(gray, currentFeatures);
            return new TrafficCameraMotionEstimate(TrafficProjectiveTransform.Identity, false,
                currentFeatures.Length, 0, 0, 0, "INITIALIZED_ROAD_PLANE");
        }

        using var previousPoints = Mat.FromArray(_previousFeatures);
        using var nextPointsMat = new Mat();
        using var statusMat = new Mat();
        using var errorsMat = new Mat();
        Cv2.CalcOpticalFlowPyrLK(_previousGray, gray, previousPoints,
            nextPointsMat, statusMat, errorsMat, new Size(31, 31), 4,
            new TermCriteria(CriteriaTypes.Eps | CriteriaTypes.Count, 40, 0.01),
            OpticalFlowFlags.None, 0.0001);
        float[] nextPointValues = new float[_previousFeatures.Length * 2];
        byte[] status = new byte[_previousFeatures.Length];
        float[] errors = new float[_previousFeatures.Length];
        Marshal.Copy(nextPointsMat.Data, nextPointValues, 0, nextPointValues.Length);
        Marshal.Copy(statusMat.Data, status, 0, status.Length);
        Marshal.Copy(errorsMat.Data, errors, 0, errors.Length);
        var from = new List<Point2f>(nextPointValues.Length / 2);
        var to = new List<Point2f>(nextPointValues.Length / 2);
        for (int i = 0; i < _previousFeatures.Length; i++)
        {
            if (i >= status.Length || status[i] == 0 ||
                (i < errors.Length && (!float.IsFinite(errors[i]) || errors[i] > 45)))
                continue;
            Point2f b = new(nextPointValues[i * 2], nextPointValues[i * 2 + 1]);
            if (!float.IsFinite(b.X) || !float.IsFinite(b.Y) ||
                b.X < 0 || b.Y < roadTop || b.X >= gray.Width || b.Y >= gray.Height)
                continue;
            from.Add(_previousFeatures[i]);
            to.Add(b);
        }

        var estimate = EstimateRoadPlaneHomography(from, to, gray.Width, gray.Height, roadTop);
        // Advance the trusted road-plane keyframe only after a validated transform.
        // On failure the previous anchor remains available for a later reacquisition.
        if (estimate.Applied)
            ReplacePrevious(gray, currentFeatures);
        return estimate;
    }

    private static TrafficCameraMotionEstimate EstimateRoadPlaneHomography(
        IReadOnlyList<Point2f> from, IReadOnlyList<Point2f> to,
        int width, int height, int roadTop)
    {
        int count = Math.Min(from.Count, to.Count);
        if (count < 16)
            return new TrafficCameraMotionEstimate(TrafficProjectiveTransform.Identity, false,
                count, 0, 0, 0, "NOT_ENOUGH_ROAD_PLANE_FEATURES");

        using var source = Mat.FromArray(from.ToArray());
        using var destination = Mat.FromArray(to.ToArray());
        using var homography = Cv2.FindHomography(source, destination, HomographyMethods.Ransac, 3.0);
        if (homography.Empty() || homography.Rows != 3 || homography.Cols != 3)
            return new TrafficCameraMotionEstimate(TrafficProjectiveTransform.Identity, false,
                count, 0, 0, 0, "ROAD_PLANE_HOMOGRAPHY_NOT_FOUND");

        var transform = new TrafficProjectiveTransform(
            homography.At<double>(0, 0), homography.At<double>(0, 1), homography.At<double>(0, 2),
            homography.At<double>(1, 0), homography.At<double>(1, 1), homography.At<double>(1, 2),
            homography.At<double>(2, 0), homography.At<double>(2, 1), homography.At<double>(2, 2));
        if (!transform.IsFinite)
            return new TrafficCameraMotionEstimate(TrafficProjectiveTransform.Identity, false,
                count, 0, 0, 0, "ROAD_PLANE_HOMOGRAPHY_NON_FINITE");

        int inliers = 0;
        var coveredCells = new HashSet<int>();
        for (int i = 0; i < count; i++)
        {
            var projected = transform.Apply(from[i].X, from[i].Y);
            double error = Math.Sqrt(Math.Pow(projected.X - to[i].X, 2) + Math.Pow(projected.Y - to[i].Y, 2));
            if (!double.IsFinite(error) || error > 3.5) continue;
            inliers++;
            int column = Math.Clamp((int)(from[i].X / Math.Max(1.0, width) * 3), 0, 2);
            int row = Math.Clamp((int)((from[i].Y - roadTop) / Math.Max(1.0, height - roadTop) * 2), 0, 1);
            coveredCells.Add(row * 3 + column);
        }

        if (inliers < 16 || inliers / (double)count < 0.50 || coveredCells.Count < 3)
            return new TrafficCameraMotionEstimate(TrafficProjectiveTransform.Identity, false,
                count, inliers, 0, 0, "ROAD_PLANE_INLIERS_NOT_DISTRIBUTED");

        // A valid plane transform must map the observed road ROI continuously: no
        // horizon singularity through the ROI, no reflection, and no explosive scale.
        var roiSource = new[]
        {
            (X: 0.0, Y: (double)roadTop), (X: (double)(width - 1), Y: roadTop),
            (X: (double)(width - 1), Y: height - 1), (X: 0.0, Y: height - 1)
        };
        double[] denominators = roiSource.Select(p =>
            transform.M20 * p.X + transform.M21 * p.Y + transform.M22).ToArray();
        if (denominators.Any(d => !double.IsFinite(d) || Math.Abs(d) < 1e-6) ||
            denominators.Any(d => Math.Sign(d) != Math.Sign(denominators[0])))
            return new TrafficCameraMotionEstimate(TrafficProjectiveTransform.Identity, false,
                count, inliers, 0, 0, "ROAD_PLANE_HORIZON_CROSSES_ROI");

        var roi = roiSource.Select(p => transform.Apply(p.X, p.Y)).ToArray();
        if (roi.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y) ||
                         p.X < -width * 0.75 || p.X > width * 1.75 ||
                         p.Y < -height * 0.75 || p.Y > height * 1.75))
            return new TrafficCameraMotionEstimate(TrafficProjectiveTransform.Identity, false,
                count, inliers, 0, 0, "ROAD_PLANE_PROJECTION_OUT_OF_RANGE");

        double area = 0;
        for (int i = 0; i < roi.Length; i++)
            area += roi[i].X * roi[(i + 1) % roi.Length].Y - roi[(i + 1) % roi.Length].X * roi[i].Y;
        if (!double.IsFinite(area) || area < width * (height - roadTop) * 0.12)
            return new TrafficCameraMotionEstimate(TrafficProjectiveTransform.Identity, false,
                count, inliers, 0, 0, "ROAD_PLANE_PROJECTION_DEGENERATE");

        var centerBefore = transform.Apply(width * 0.5, (roadTop + height) * 0.5);
        var centerAfter = transform.Apply(width * 0.5 + 1, (roadTop + height) * 0.5);
        double rotation = Math.Atan2(centerAfter.Y - centerBefore.Y,
            centerAfter.X - centerBefore.X) * 180.0 / Math.PI;
        double translation = Math.Sqrt(Math.Pow(centerBefore.X - width * 0.5, 2) +
            Math.Pow(centerBefore.Y - (roadTop + height) * 0.5, 2));
        return new TrafficCameraMotionEstimate(transform, true, count, inliers,
            translation, rotation, "ROAD_PLANE_HOMOGRAPHY_TRACKED");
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

public readonly record struct TrafficProjectiveTransform(
    double M00, double M01, double M02,
    double M10, double M11, double M12,
    double M20, double M21, double M22)
{
    public static TrafficProjectiveTransform Identity => new(1, 0, 0, 0, 1, 0, 0, 0, 1);
    public bool IsFinite => double.IsFinite(M00) && double.IsFinite(M01) && double.IsFinite(M02) &&
        double.IsFinite(M10) && double.IsFinite(M11) && double.IsFinite(M12) &&
        double.IsFinite(M20) && double.IsFinite(M21) && double.IsFinite(M22);

    public (double X, double Y) Apply(double x, double y)
    {
        double denominator = M20 * x + M21 * y + M22;
        if (!double.IsFinite(denominator) || Math.Abs(denominator) < 1e-9)
            return (double.NaN, double.NaN);
        return ((M00 * x + M01 * y + M02) / denominator,
            (M10 * x + M11 * y + M12) / denominator);
    }

    public TrafficGate Apply(TrafficGate gate)
    {
        var a = Apply(gate.X1, gate.Y1);
        var b = Apply(gate.X2, gate.Y2);
        return new TrafficGate(a.X, a.Y, b.X, b.Y);
    }

    public static implicit operator TrafficProjectiveTransform(TrafficAffineTransform value) =>
        new(value.M00, value.M01, value.M02, value.M10, value.M11, value.M12, 0, 0, 1);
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

public sealed record TrafficCameraMotionEstimate(TrafficProjectiveTransform Transform,
    bool Applied, int TrackedFeatures, int InlierFeatures, double TranslationPixels,
    double RotationDegrees, string Status);
