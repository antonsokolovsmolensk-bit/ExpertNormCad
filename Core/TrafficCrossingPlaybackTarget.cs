using System;

namespace ExpertNormCAD.Core;

/// <summary>
/// Immutable link between a counted crossing and the source-video frame/vehicle box
/// used to review it without disturbing the independent analysis stream.
/// </summary>
public sealed record TrafficCrossingPlaybackTarget
{
    private TrafficCrossingPlaybackTarget(long frameIndex, double timestampSeconds, TrafficBoundingBox vehicleBox)
    {
        FrameIndex = frameIndex;
        TimestampSeconds = timestampSeconds;
        VehicleBox = vehicleBox;
    }

    public long FrameIndex { get; }
    public double TimestampSeconds { get; }
    public TrafficBoundingBox VehicleBox { get; }
    public string IntervalDisplay => FormatInterval(TimestampSeconds);

    public static TrafficCrossingPlaybackTarget Create(
        long frameIndex, double timestampSeconds, TrafficBoundingBox vehicleBox)
    {
        if (frameIndex < 0) throw new ArgumentOutOfRangeException(nameof(frameIndex));
        if (!double.IsFinite(timestampSeconds) || timestampSeconds < 0)
            throw new ArgumentOutOfRangeException(nameof(timestampSeconds));
        if (!vehicleBox.IsValid) throw new ArgumentException("Vehicle box must be valid.", nameof(vehicleBox));
        return new TrafficCrossingPlaybackTarget(frameIndex, timestampSeconds, vehicleBox);
    }

    public static string FormatInterval(double timestampSeconds, int intervalSeconds = 900)
    {
        if (!double.IsFinite(timestampSeconds) || timestampSeconds < 0)
            throw new ArgumentOutOfRangeException(nameof(timestampSeconds));
        if (intervalSeconds <= 0) throw new ArgumentOutOfRangeException(nameof(intervalSeconds));
        long startSeconds = (long)Math.Floor(timestampSeconds / intervalSeconds) * intervalSeconds;
        long endSeconds = startSeconds + intervalSeconds;
        return $"{TimeSpan.FromSeconds(startSeconds):hh\\:mm}–{TimeSpan.FromSeconds(endSeconds):hh\\:mm}";
    }
}
