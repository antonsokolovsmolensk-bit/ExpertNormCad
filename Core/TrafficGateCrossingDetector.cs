using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Core;

/// <summary>
/// Counts one crossing per physical passage and gate. Short, unambiguous detector
/// TrackId changes are bridged by predicted box overlap; distinct simultaneous or
/// closely following vehicles keep independent passage identities.
/// </summary>
public sealed class TrafficGateCrossingDetector
{
    private const double IdentityContinuationWindowSeconds = 0.75;
    private const double MinimumContinuationIou = 0.55;
    private const double MinimumContinuationMargin = 0.15;
    private readonly Dictionary<string, TrackGateState> _states = new(StringComparer.Ordinal);
    private readonly HashSet<string> _counted = new(StringComparer.Ordinal);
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
    /// Moves remembered track positions, predicted velocities and boxes into the current
    /// frame coordinate system before testing this frame's vehicle observations.
    /// </summary>
    public void ApplyFrameTransform(TrafficProjectiveTransform transform)
    {
        if (transform == TrafficAffineTransform.Identity) return;
        foreach (string key in _states.Keys.ToArray())
        {
            var state = _states[key];
            var point = transform.Apply(state.X, state.Y);
            var velocityPoint = transform.Apply(state.X + state.VelocityX, state.Y + state.VelocityY);
            _states[key] = state with
            {
                X = point.X,
                Y = point.Y,
                Box = TransformBox(state.Box, transform),
                VelocityX = velocityPoint.X - point.X,
                VelocityY = velocityPoint.Y - point.Y
            };
        }
    }

    /// <summary>
    /// Re-seeds this gate after an interval in which camera motion was not trustworthy.
    /// No crossing is inferred across the blind interval. Existing physical identities
    /// are retained only for unique, high-confidence trajectory continuations.
    /// </summary>
    public void RebaseTracks(string gateId, TrafficGate gate,
        IReadOnlyList<TrafficTrackedObject> tracks, double timestampSeconds)
    {
        if (string.IsNullOrWhiteSpace(gateId)) throw new ArgumentException("Gate ID is required.", nameof(gateId));
        if (!gate.IsValid) throw new ArgumentException("Gate endpoints must be finite and distinct.", nameof(gate));
        ArgumentNullException.ThrowIfNull(tracks);
        if (!double.IsFinite(timestampSeconds) || timestampSeconds < 0)
            throw new ArgumentOutOfRangeException(nameof(timestampSeconds));

        string prefix = gateId + "|";
        var rebased = new Dictionary<string, TrackGateState>(StringComparer.Ordinal);
        foreach (var track in tracks)
        {
            if (track == null) continue;
            string key = prefix + track.TrackId;
            TrackGateState? previous = null;
            if (_states.Remove(key, out var sameTrack))
                previous = sameTrack;
            else
            {
                var continuation = FindContinuation(gateId, track, timestampSeconds);
                if (continuation.HasValue)
                {
                    _states.Remove(continuation.Value.Key);
                    previous = continuation.Value.Value;
                }
            }

            double x = track.Box.BottomCenterX;
            double y = track.Box.BottomCenterY;
            int side = StableSide(gate.SignedDistance(x, y));
            rebased[key] = previous.HasValue
                ? new TrackGateState(x, y, timestampSeconds, side, track.Box,
                    previous.Value.PhysicalId, 0, 0, track.ClassId, track.Label)
                : NewState(track, x, y, timestampSeconds, side);
        }

        // Drop stale observations from the blind interval, then install only the
        // tracks actually visible in this reacquisition frame.
        foreach (string key in _states.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
            _states.Remove(key);
        foreach (var item in rebased)
            _states[item.Key] = item.Value;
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
            var continuation = FindContinuation(gateId, track, timestampSeconds);
            if (!continuation.HasValue)
            {
                _states[key] = NewState(track, x, y, timestampSeconds, StableSide(signedDistance));
                return null;
            }
            // Move the recovered trajectory to the new tracker key. Keeping stale
            // aliases lets later TrackId switches claim the same physical passage twice.
            _states.Remove(continuation.Value.Key);
            previous = continuation.Value.Value;
        }

        int side = StableSide(signedDistance);
        if (side == 0)
        {
            _states[key] = AdvanceState(previous, track, x, y, timestampSeconds, previous.Side);
            return null;
        }

        if (previous.Side == 0)
        {
            _states[key] = AdvanceState(previous, track, x, y, timestampSeconds, side);
            return null;
        }

        if (side == previous.Side)
        {
            _states[key] = AdvanceState(previous, track, x, y, timestampSeconds, side);
            return null;
        }

        double elapsed = timestampSeconds - previous.TimestampSeconds;
        double dx = x - previous.X;
        double dy = y - previous.Y;
        double speed = elapsed > 0 ? Math.Sqrt(dx * dx + dy * dy) / elapsed : 0;
        bool intersects = gate.TryGetSegmentIntersectionParameter(previous.X, previous.Y, x, y, out double fraction);
        _states[key] = AdvanceState(previous, track, x, y, timestampSeconds, side);

        string physicalKey = gateId + "|" + previous.PhysicalId;
        if (!intersects || elapsed <= 0 || speed < _minimumSpeedPixelsPerSecond || _counted.Contains(physicalKey))
            return null;

        _counted.Add(physicalKey);
        double crossingX = previous.X + (x - previous.X) * fraction;
        double crossingY = previous.Y + (y - previous.Y) * fraction;
        double crossingTime = previous.TimestampSeconds + elapsed * fraction;
        return new TrafficGateCrossingEvent(
            gateId,
            track.TrackId,
            side > previous.Side ? TrafficCrossingDirection.Forward : TrafficCrossingDirection.Reverse,
            crossingTime,
            crossingX,
            crossingY,
            speed,
            track.ClassId,
            track.Label,
            track.Confidence,
            previous.PhysicalId);
    }

    private KeyValuePair<string, TrackGateState>? FindContinuation(
        string gateId, TrafficTrackedObject track, double timestampSeconds)
    {
        string prefix = gateId + "|";
        var candidates = _states
            .Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(pair => new { Key = pair.Key, State = pair.Value })
            .Where(item => item.State.ClassId == track.ClassId &&
                timestampSeconds > item.State.TimestampSeconds &&
                timestampSeconds - item.State.TimestampSeconds <= IdentityContinuationWindowSeconds)
            .Select(item =>
            {
                var state = item.State;
                double elapsed = timestampSeconds - state.TimestampSeconds;
                var predicted = state.Box.Offset(state.VelocityX * elapsed, state.VelocityY * elapsed);
                double widthRatio = Math.Min(predicted.Width, track.Box.Width) / Math.Max(1.0, Math.Max(predicted.Width, track.Box.Width));
                double heightRatio = Math.Min(predicted.Height, track.Box.Height) / Math.Max(1.0, Math.Max(predicted.Height, track.Box.Height));
                double distance = Math.Sqrt(
                    Math.Pow(predicted.BottomCenterX - track.Box.BottomCenterX, 2) +
                    Math.Pow(predicted.BottomCenterY - track.Box.BottomCenterY, 2));
                return new { item.Key, State = state, Iou = predicted.IntersectionOverUnion(track.Box),
                    WidthRatio = widthRatio, HeightRatio = heightRatio, Distance = distance };
            })
            .Where(x => x.WidthRatio >= 0.65 && x.HeightRatio >= 0.65 &&
                x.Iou >= MinimumContinuationIou &&
                x.Distance <= Math.Max(12.0, Math.Min(track.Box.Width, track.Box.Height) * 0.45))
            .OrderByDescending(x => x.Iou)
            .ToArray();

        if (candidates.Length == 0) return null;
        if (candidates.Length > 1 &&
            candidates[0].Iou - candidates[1].Iou < MinimumContinuationMargin)
            return null;
        return new KeyValuePair<string, TrackGateState>(candidates[0].Key, candidates[0].State);
    }

    private static TrackGateState NewState(
        TrafficTrackedObject track, double x, double y, double timestampSeconds, int side) =>
        new(x, y, timestampSeconds, side, track.Box, track.TrackId, 0, 0, track.ClassId, track.Label);

    private static TrackGateState AdvanceState(
        TrackGateState previous, TrafficTrackedObject track,
        double x, double y, double timestampSeconds, int side)
    {
        double elapsed = timestampSeconds - previous.TimestampSeconds;
        double vx = elapsed > 1e-6 ? (x - previous.X) / elapsed : previous.VelocityX;
        double vy = elapsed > 1e-6 ? (y - previous.Y) / elapsed : previous.VelocityY;
        return new TrackGateState(x, y, timestampSeconds, side, track.Box,
            previous.PhysicalId, vx, vy, track.ClassId, track.Label);
    }

    private static TrafficBoundingBox TransformBox(TrafficBoundingBox box, TrafficProjectiveTransform transform)
    {
        var points = new[]
        {
            transform.Apply(box.Left, box.Top), transform.Apply(box.Right, box.Top),
            transform.Apply(box.Left, box.Bottom), transform.Apply(box.Right, box.Bottom)
        };
        return new TrafficBoundingBox(points.Min(p => p.X), points.Min(p => p.Y),
            points.Max(p => p.X), points.Max(p => p.Y));
    }

    private int StableSide(double distance)
    {
        if (distance > _hysteresisPixels) return 1;
        if (distance < -_hysteresisPixels) return -1;
        return 0;
    }

    private readonly record struct TrackGateState(
        double X, double Y, double TimestampSeconds, int Side,
        TrafficBoundingBox Box, string PhysicalId, double VelocityX, double VelocityY,
        int ClassId, string Label);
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
    double Confidence,
    string? PhysicalPassageId = null);
