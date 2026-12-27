using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Core;

/// <summary>
/// Counts one directional crossing per stable TrackId and gate. Uses bottom-centre
/// positions, signed distance hysteresis and finite-segment intersection to reduce
/// duplicate counts from detector jitter.
/// </summary>
public sealed class TrafficGateCrossingDetector
{
    private readonly Dictionary<string, TrackGateState> _states = new(StringComparer.Ordinal);
    private readonly HashSet<string> _counted = new(StringComparer.Ordinal);
    private readonly Dictionary<string, RecentCrossing> _recentCrossings = new(StringComparer.Ordinal);
    private const double DuplicateRefractorySeconds = 0.35;
    private readonly double _hysteresisPixels;
    private readonly double _minimumSpeedPixelsPerSecond;

    public TrafficGateCrossingDetector(
        double hysteresisPixels = 3.0,
        double minimumSpeedPixelsPerSecond = 2.0)
    {
        if (!double.IsFinite(hysteresisPixels) || hysteresisPixels < 0)
            throw new ArgumentOutOfRangeException(nameof(hysteresisPixels));
        if (!double.IsFinite(minimumSpeedPixelsPerSecond) || minimumSpeedPixelsPerSecond < 0)
            throw new ArgumentOutOfRangeException(nameof(minimumSpeedPixelsPerSecond));
        _hysteresisPixels = hysteresisPixels;
        _minimumSpeedPixelsPerSecond = minimumSpeedPixelsPerSecond;
    }

    /// <summary>
    /// Moves remembered track positions and recent crossing coordinates into the current
    /// frame coordinate system before testing this frame's vehicle observations.
    /// </summary>
    public void ApplyFrameTransform(TrafficAffineTransform transform)
    {
        if (transform == TrafficAffineTransform.Identity) return;
        foreach (string key in _states.Keys.ToArray())
        {
            var state = _states[key];
            var point = transform.Apply(state.X, state.Y);
            _states[key] = state with { X = point.X, Y = point.Y };
        }
        foreach (string key in _recentCrossings.Keys.ToArray())
        {
            var recent = _recentCrossings[key];
            var point = transform.Apply(recent.X, recent.Y);
            _recentCrossings[key] = recent with { X = point.X, Y = point.Y };
        }
    }

    public TrafficGateCrossingEvent? Observe(
        string gateId,
        TrafficGate gate,
        TrafficTrackedObject track,
        double timestampSeconds)
    {
        if (string.IsNullOrWhiteSpace(gateId)) throw new ArgumentException("Gate ID is required.", nameof(gateId));
        if (!gate.IsValid) throw new ArgumentException("Gate endpoints must be finite and distinct.", nameof(gate));
        ArgumentNullException.ThrowIfNull(track);
        if (!double.IsFinite(timestampSeconds) || timestampSeconds < 0)
            throw new ArgumentOutOfRangeException(nameof(timestampSeconds));

        string key = gateId + "|" + track.TrackId;
        double x = track.Box.BottomCenterX;
        double y = track.Box.BottomCenterY;
        double signedDistance = gate.SignedDistance(x, y);

        if (!_states.TryGetValue(key, out var previous))
        {
            _states[key] = new TrackGateState(x, y, timestampSeconds, StableSide(signedDistance));
            return null;
        }

        int side = StableSide(signedDistance);
        if (side == 0) return null;

        if (previous.Side == 0)
        {
            _states[key] = new TrackGateState(x, y, timestampSeconds, side);
            return null;
        }

        if (side == previous.Side)
        {
            _states[key] = new TrackGateState(x, y, timestampSeconds, side);
            return null;
        }

        double elapsed = timestampSeconds - previous.TimestampSeconds;
        double dx = x - previous.X;
        double dy = y - previous.Y;
        double speed = elapsed > 0 ? Math.Sqrt(dx * dx + dy * dy) / elapsed : 0;
        bool intersects = gate.TryGetSegmentIntersectionParameter(previous.X, previous.Y, x, y, out double fraction);
        _states[key] = new TrackGateState(x, y, timestampSeconds, side);

        if (!intersects || elapsed <= 0 || speed < _minimumSpeedPixelsPerSecond || _counted.Contains(key))
            return null;

        _counted.Add(key);
        double crossingX = previous.X + (x - previous.X) * fraction;
        double crossingY = previous.Y + (y - previous.Y) * fraction;
        double crossingTime = previous.TimestampSeconds + elapsed * fraction;
        string directionKey = gateId + "|" + (previous.Side < side ? "FORWARD" : "REVERSE");
        if (_recentCrossings.TryGetValue(directionKey, out var recent) &&
            crossingTime >= recent.TimestampSeconds &&
            crossingTime - recent.TimestampSeconds < DuplicateRefractorySeconds)
        {
            double separation = Math.Sqrt(Math.Pow(crossingX - recent.X, 2) + Math.Pow(crossingY - recent.Y, 2));
            double duplicateRadius = Math.Max(12.0, Math.Min(recent.BoxWidth, track.Box.Width) * 0.35);
            if (separation <= duplicateRadius)
                return null;
        }
        _recentCrossings[directionKey] = new RecentCrossing(crossingTime, crossingX, crossingY, track.Box.Width);
        return new TrafficGateCrossingEvent(
            gateId,
            track.TrackId,
            previous.Side < side ? TrafficCrossingDirection.Forward : TrafficCrossingDirection.Reverse,
            crossingTime,
            crossingX,
            crossingY,
            speed,
            track.ClassId,
            track.Label,
            track.Confidence);
    }

    private int StableSide(double distance)
    {
        if (distance > _hysteresisPixels) return 1;
        if (distance < -_hysteresisPixels) return -1;
        return 0;
    }

    private readonly record struct TrackGateState(double X, double Y, double TimestampSeconds, int Side);
    private readonly record struct RecentCrossing(double TimestampSeconds, double X, double Y, double BoxWidth);
}

public readonly record struct TrafficGate(double X1, double Y1, double X2, double Y2)
{
    public bool IsValid => double.IsFinite(X1) && double.IsFinite(Y1) &&
        double.IsFinite(X2) && double.IsFinite(Y2) &&
        Math.Abs(X2 - X1) + Math.Abs(Y2 - Y1) > 1e-9;

    public double SignedDistance(double x, double y)
    {
        double dx = X2 - X1;
        double dy = Y2 - Y1;
        return (dx * (y - Y1) - dy * (x - X1)) / Math.Sqrt(dx * dx + dy * dy);
    }

    public bool SegmentIntersects(double ax, double ay, double bx, double by) =>
        TryGetSegmentIntersectionParameter(ax, ay, bx, by, out _);

    public bool TryGetSegmentIntersectionParameter(
        double ax, double ay, double bx, double by, out double trajectoryFraction)
    {
        trajectoryFraction = 0;
        double rx = bx - ax, ry = by - ay;
        double sx = X2 - X1, sy = Y2 - Y1;
        double denominator = Cross(rx, ry, sx, sy);
        if (Math.Abs(denominator) < 1e-9) return false;
        double qpx = X1 - ax, qpy = Y1 - ay;
        double t = Cross(qpx, qpy, sx, sy) / denominator;
        double u = Cross(qpx, qpy, rx, ry) / denominator;
        bool intersects = t >= 0 && t <= 1 && u >= 0 && u <= 1;
        if (intersects) trajectoryFraction = t;
        return intersects;
    }

    private static double Cross(double ax, double ay, double bx, double by) => ax * by - ay * bx;
}

public enum TrafficCrossingDirection { Forward, Reverse }

public sealed record TrafficGateCrossingEvent(
    string GateId,
    string TrackId,
    TrafficCrossingDirection Direction,
    double TimestampSeconds,
    double ImageX,
    double ImageY,
    double SpeedPixelsPerSecond,
    int ClassId,
    string VehicleLabel,
    double Confidence);
