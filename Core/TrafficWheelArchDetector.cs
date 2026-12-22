using System;
using System.Collections.Generic;
using System.Linq;
using OpenCvSharp;

namespace ExpertNormCAD.Core;

public sealed record TrafficWheelArchResult(
    int EstimatedAxleCount, double Confidence, bool WheelsOccluded, int CandidateArcs, string ReviewReason);

/// <summary>Heuristic wheel/arch search in the lower edge of a truck/bus bounding box.</summary>
public static class TrafficWheelArchDetector
{
    public static TrafficWheelArchResult Detect(Mat frame, TrafficBoundingBox box)
    {
        if (frame is null || frame.Empty() || !box.IsValid)
            return new TrafficWheelArchResult(0, 0, true, 0, "INVALID_FRAME_OR_BOX");
        int left = Math.Clamp((int)Math.Floor(box.Left), 0, frame.Width - 1);
        int right = Math.Clamp((int)Math.Ceiling(box.Right), 0, frame.Width);
        int top = Math.Clamp((int)Math.Floor(box.Top), 0, frame.Height - 1);
        int bottom = Math.Clamp((int)Math.Ceiling(box.Bottom), 0, frame.Height);
        bool clipped = box.Left < 0 || box.Top < 0 || box.Right > frame.Width || box.Bottom > frame.Height;
        int width = right - left, height = bottom - top;
        if (width < 48 || height < 36)
            return new TrafficWheelArchResult(0, 0.15, true, 0, "BBOX_TOO_SMALL");

        int roiOffset = (int)Math.Round(height * 0.42);
        int roiHeight = bottom - (top + roiOffset);
        if (roiHeight < 18)
            return new TrafficWheelArchResult(0, 0.15, true, 0, "WHEEL_ROI_TOO_SMALL");

        using var gray = new Mat();
        using (var crop = new Mat(frame, new Rect(left, top, width, height)))
        {
            if (frame.Channels() == 1) crop.CopyTo(gray);
            else if (frame.Channels() == 4) Cv2.CvtColor(crop, gray, ColorConversionCodes.BGRA2GRAY);
            else Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
        }
        using var lower = new Mat(gray, new Rect(0, roiOffset, width, roiHeight)).Clone();
        using var blurred = new Mat();
        Cv2.GaussianBlur(lower, blurred, new Size(5, 5), 1.2);
        int minRadius = Math.Max(4, (int)Math.Round(height * 0.075));
        int maxRadius = Math.Max(minRadius + 1, (int)Math.Round(height * 0.28));
        CircleSegment[] circles = Cv2.HoughCircles(blurred, HoughModes.Gradient, 1.2,
            Math.Max(12, width * 0.07), 100, 22, minRadius, maxRadius);

        var candidates = circles
            .Where(c => c.Center.Y >= roiHeight * 0.20 && c.Center.Y <= roiHeight * 1.05 &&
                        c.Center.Y + c.Radius >= roiHeight * 0.55 &&
                        Math.Abs(roiHeight - (c.Center.Y + c.Radius)) <= c.Radius * 1.65)
            .OrderBy(c => c.Center.X).ToArray();
        if (candidates.Length == 0)
            return new TrafficWheelArchResult(0, 0.20, true, 0, "NO_CLEAR_WHEEL_ARCS");

        var centers = new List<(double X, double Radius)>();
        foreach (var circle in candidates)
        {
            if (centers.Count == 0 || Math.Abs(circle.Center.X - centers[^1].X) >
                Math.Max(8, Math.Min(circle.Radius, centers[^1].Radius) * 1.25))
                centers.Add((circle.Center.X, circle.Radius));
            else
                centers[^1] = ((centers[^1].X + circle.Center.X) * 0.5,
                    Math.Max(centers[^1].Radius, circle.Radius));
        }

        bool edgeClipped = centers.Any(c => c.X < c.Radius * 0.75 || width - c.X < c.Radius * 0.75);
        int wheelCount = centers.Count;
        double contrast = EstimateDarkRingContrast(blurred, centers);
        double confidence = Math.Clamp(0.52 + Math.Min(5, wheelCount) * 0.065 + contrast * 0.18, 0, 0.96);
        bool occluded = clipped || edgeClipped || wheelCount < 2;
        int estimated = wheelCount >= 5 ? 5 : wheelCount >= 2 ? wheelCount : 0;
        string reason = clipped ? "VEHICLE_BBOX_CLIPPED" :
            edgeClipped ? "WHEEL_NEAR_BBOX_EDGE" :
            wheelCount < 2 ? "INSUFFICIENT_WHEEL_ARCS" :
            confidence < 0.75 ? "LOW_ARCH_CONTRAST" : string.Empty;
        return new TrafficWheelArchResult(estimated, confidence, occluded, wheelCount, reason);
    }

    private static double EstimateDarkRingContrast(Mat image, IReadOnlyList<(double X, double Radius)> centers)
    {
        if (centers.Count == 0) return 0;
        double sum = 0;
        foreach (var center in centers)
        {
            int x = Math.Clamp((int)Math.Round(center.X), 0, image.Width - 1);
            int y = Math.Clamp((int)Math.Round(image.Height * 0.70), 0, image.Height - 1);
            int inner = image.At<byte>(y, x);
            int ringX = Math.Clamp((int)Math.Round(center.X + center.Radius * 1.15), 0, image.Width - 1);
            int ring = image.At<byte>(y, ringX);
            sum += Math.Clamp((ring - inner) / 80.0, 0, 1);
        }
        return sum / centers.Count;
    }
}
