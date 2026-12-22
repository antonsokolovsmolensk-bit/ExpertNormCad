using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Core;

/// <summary>
/// CPU ByteTrack-style two-stage association: high-confidence detections first,
/// low-confidence detections second for existing tracks only. Uses predicted boxes,
/// IoU assignment and a bounded lost-track lifetime.
/// </summary>
public sealed class TrafficByteTrack
{
    private readonly List<TrackState> _tracks = new();
    private readonly double _highThreshold;
    private readonly double _lowThreshold;
    private readonly double _newTrackThreshold;
    private readonly double _matchIouThreshold;
    private readonly int _maxLostFrames;
    private long _nextId;

    public TrafficByteTrack(
        double highThreshold = 0.50,
        double lowThreshold = 0.10,
        double newTrackThreshold = 0.60,
        double matchIouThreshold = 0.30,
        int maxLostFrames = 30)
    {
        if (!(lowThreshold >= 0 && lowThreshold < highThreshold && highThreshold <= 1))
            throw new ArgumentOutOfRangeException(nameof(highThreshold));
        if (newTrackThreshold < highThreshold || newTrackThreshold > 1)
            throw new ArgumentOutOfRangeException(nameof(newTrackThreshold));
        if (matchIouThreshold <= 0 || matchIouThreshold > 1)
            throw new ArgumentOutOfRangeException(nameof(matchIouThreshold));
        if (maxLostFrames < 1 || maxLostFrames > 10000)
            throw new ArgumentOutOfRangeException(nameof(maxLostFrames));

        _highThreshold = highThreshold;
        _lowThreshold = lowThreshold;
        _newTrackThreshold = newTrackThreshold;
        _matchIouThreshold = matchIouThreshold;
        _maxLostFrames = maxLostFrames;
    }

    public IReadOnlyList<TrafficTrackedObject> Update(IReadOnlyList<TrafficDetection> detections)
    {
        ArgumentNullException.ThrowIfNull(detections);
        foreach (var track in _tracks)
        {
            track.Predicted = track.Box.Offset(track.VelocityX, track.VelocityY);
            track.LostFrames++;
        }

        var high = detections.Where(d => d.IsValid && d.Confidence >= _highThreshold).ToList();
        var low = detections.Where(d => d.IsValid && d.Confidence >= _lowThreshold && d.Confidence < _highThreshold).ToList();

        var matchedTracks = new HashSet<TrackState>();
        var matchedHigh = new HashSet<int>();
        Associate(_tracks.Where(t => t.LostFrames <= _maxLostFrames).ToList(), high, matchedTracks, matchedHigh);

        var unmatchedTracks = _tracks
            .Where(t => !matchedTracks.Contains(t) && t.LostFrames <= _maxLostFrames)
            .ToList();
        var matchedLow = new HashSet<int>();
        Associate(unmatchedTracks, low, matchedTracks, matchedLow);

        for (int i = 0; i < high.Count; i++)
        {
            if (matchedHigh.Contains(i) || high[i].Confidence < _newTrackThreshold) continue;
            var detection = high[i];
            _tracks.Add(new TrackState
            {
                Id = (++_nextId).ToString(System.Globalization.CultureInfo.InvariantCulture),
                Box = detection.Box,
                Predicted = detection.Box,
                Confidence = detection.Confidence,
                ClassId = detection.ClassId,
                Label = detection.Label,
                LostFrames = 0,
                Age = 1
            });
        }

        _tracks.RemoveAll(t => t.LostFrames > _maxLostFrames);
        return _tracks.Where(t => t.LostFrames == 0)
            .Select(t => new TrafficTrackedObject(t.Id, t.Box, t.Confidence, t.ClassId, t.Label, t.Age))
            .ToArray();
    }

    private void Associate(
        IReadOnlyList<TrackState> candidates,
        IReadOnlyList<TrafficDetection> detections,
        HashSet<TrackState> matchedTracks,
        HashSet<int> matchedDetectionIndices)
    {
        if (candidates.Count == 0 || detections.Count == 0) return;

        var pairs = new List<(double Iou, TrackState Track, int DetectionIndex)>();
        for (int ti = 0; ti < candidates.Count; ti++)
        {
            for (int di = 0; di < detections.Count; di++)
            {
                double iou = candidates[ti].Predicted.IntersectionOverUnion(detections[di].Box);
                if (iou >= _matchIouThreshold)
                    pairs.Add((iou, candidates[ti], di));
            }
        }

        foreach (var pair in pairs.OrderByDescending(p => p.Iou))
        {
            if (matchedTracks.Contains(pair.Track) || matchedDetectionIndices.Contains(pair.DetectionIndex))
                continue;

            var track = pair.Track;
            var detection = detections[pair.DetectionIndex];
            double oldCx = track.Box.CenterX;
            double oldCy = track.Box.CenterY;
            double newCx = detection.Box.CenterX;
            double newCy = detection.Box.CenterY;
            track.VelocityX = track.VelocityX * 0.65 + (newCx - oldCx) * 0.35;
            track.VelocityY = track.VelocityY * 0.65 + (newCy - oldCy) * 0.35;
            track.Box = detection.Box;
            track.Predicted = detection.Box;
            track.Confidence = detection.Confidence;
            track.ClassId = detection.ClassId;
            track.Label = detection.Label;
            track.LostFrames = 0;
            track.Age++;
            matchedTracks.Add(track);
            matchedDetectionIndices.Add(pair.DetectionIndex);
        }
    }

    private sealed class TrackState
    {
        public string Id { get; set; } = string.Empty;
        public TrafficBoundingBox Box { get; set; }
        public TrafficBoundingBox Predicted { get; set; }
        public double VelocityX { get; set; }
        public double VelocityY { get; set; }
        public double Confidence { get; set; }
        public int ClassId { get; set; }
        public string Label { get; set; } = string.Empty;
        public int LostFrames { get; set; }
        public int Age { get; set; }
    }
}

public readonly record struct TrafficBoundingBox(double Left, double Top, double Right, double Bottom)
{
    public double Width => Math.Max(0, Right - Left);
    public double Height => Math.Max(0, Bottom - Top);
    public double CenterX => (Left + Right) * 0.5;
    public double CenterY => (Top + Bottom) * 0.5;
    public double BottomCenterX => CenterX;
    public double BottomCenterY => Bottom;
    public bool IsValid => double.IsFinite(Left) && double.IsFinite(Top) &&
        double.IsFinite(Right) && double.IsFinite(Bottom) && Width > 0 && Height > 0;

    public TrafficBoundingBox Offset(double x, double y) => new(Left + x, Top + y, Right + x, Bottom + y);

    public double IntersectionOverUnion(TrafficBoundingBox other)
    {
        double w = Math.Max(0, Math.Min(Right, other.Right) - Math.Max(Left, other.Left));
        double h = Math.Max(0, Math.Min(Bottom, other.Bottom) - Math.Max(Top, other.Top));
        double intersection = w * h;
        double union = Width * Height + other.Width * other.Height - intersection;
        return union <= 0 ? 0 : intersection / union;
    }
}

public sealed record TrafficDetection(TrafficBoundingBox Box, double Confidence, int ClassId, string Label)
{
    public bool IsValid => Box.IsValid && double.IsFinite(Confidence) && Confidence >= 0 && Confidence <= 1;
}

public sealed record TrafficTrackedObject(
    string TrackId, TrafficBoundingBox Box, double Confidence, int ClassId, string Label, int Age);
