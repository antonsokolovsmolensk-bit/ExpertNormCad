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

        int trackCount = candidates.Count;
        int detectionCount = detections.Count;
        int size = trackCount + detectionCount;
        if (size == 0) return;

        // Dummy rows/columns allow unmatched tracks and detections. A valid IoU
        // match is cheaper than leaving both sides unmatched; sub-threshold
        // assignments are forbidden rather than greedily consuming a candidate.
        const double forbidden = 1_000_000;
        const double unmatchedPenalty = 0.5;
        var ious = new double[trackCount, detectionCount];
        var costs = new double[size, size];

        for (int row = 0; row < size; row++)
        {
            for (int col = 0; col < size; col++)
            {
                if (row < trackCount && col < detectionCount)
                {
                    double iou = candidates[row].Predicted.IntersectionOverUnion(detections[col].Box);
                    ious[row, col] = iou;
                    costs[row, col] = iou >= _matchIouThreshold ? 1.0 - iou : forbidden;
                }
                else if (row < trackCount || col < detectionCount)
                {
                    costs[row, col] = unmatchedPenalty;
                }
                else
                {
                    costs[row, col] = 0;
                }
            }
        }

        int[] assignment = HungarianMinimumCost(costs);
        for (int row = 0; row < trackCount; row++)
        {
            int col = assignment[row];
            if (col < 0 || col >= detectionCount || ious[row, col] < _matchIouThreshold)
                continue;

            var track = candidates[row];
            if (matchedTracks.Contains(track) || matchedDetectionIndices.Contains(col))
                continue;

            var detection = detections[col];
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
            matchedDetectionIndices.Add(col);
        }
    }

    private static int[] HungarianMinimumCost(double[,] costs)
    {
        int n = costs.GetLength(0);
        if (n != costs.GetLength(1))
            throw new ArgumentException("Hungarian assignment requires a square cost matrix.", nameof(costs));

        var u = new double[n + 1];
        var v = new double[n + 1];
        var p = new int[n + 1];
        var way = new int[n + 1];

        for (int i = 1; i <= n; i++)
        {
            p[0] = i;
            int j0 = 0;
            var minv = Enumerable.Repeat(double.PositiveInfinity, n + 1).ToArray();
            var used = new bool[n + 1];
            do
            {
                used[j0] = true;
                int i0 = p[j0];
                double delta = double.PositiveInfinity;
                int j1 = 0;
                for (int j = 1; j <= n; j++)
                {
                    if (used[j]) continue;
                    double current = costs[i0 - 1, j - 1] - u[i0] - v[j];
                    if (current < minv[j])
                    {
                        minv[j] = current;
                        way[j] = j0;
                    }
                    if (minv[j] < delta)
                    {
                        delta = minv[j];
                        j1 = j;
                    }
                }

                for (int j = 0; j <= n; j++)
                {
                    if (used[j])
                    {
                        u[p[j]] += delta;
                        v[j] -= delta;
                    }
                    else
                    {
                        minv[j] -= delta;
                    }
                }
                j0 = j1;
            }
            while (p[j0] != 0);

            do
            {
                int j1 = way[j0];
                p[j0] = p[j1];
                j0 = j1;
            }
            while (j0 != 0);
        }

        var result = Enumerable.Repeat(-1, n).ToArray();
        for (int j = 1; j <= n; j++)
            if (p[j] > 0) result[p[j] - 1] = j - 1;
        return result;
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
