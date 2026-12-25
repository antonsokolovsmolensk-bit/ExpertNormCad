using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Core;

/// <summary>
/// Bounded candidate generation for the global HCE600 observation graph.
/// Visual retrieval itself is supplied by a separate descriptor/retrieval stage;
/// this class consumes its candidate pairs without treating similarity as geometry.
/// </summary>
public static class Hce600GlobalGraphCandidateBuilder
{
    public sealed record Frame(
        string FrameId, string ImageTaskId, int CaptureIndex,
        double? Easting, double? Northing, double? Elevation,
        double? YawDeg, double? TrackAzimuthDeg);

    public sealed record VisualCandidate(string FrameA, string FrameB, double SimilarityScore,
        string? ProtectionGroupId = null, bool IsProtected = false);

    public sealed record TurningEvent(string EventId, IReadOnlyList<string> FrameIds,
        double AccumulatedYawDegrees, double MaxDisplacementMeters);

    public sealed record Options(
        int SequenceWindow = 8,
        double SpatialSearchRadiusMeters = 30.0,
        double ClosePlanRadiusMeters = 15.0,
        double PriorityHeightDifferenceMeters = 2.5,
        double MaxVisualHeightDifferenceMeters = 5.0,
        int MaxSpatialNeighborsPerFrame = 18,
        double CrossImageTaskSpatialExhaustiveRadiusMeters = 55.0);

    private sealed record SpatialPair(Frame A, Frame B, double Distance,
        double HeightDifference, double YawDifference);

    public static IReadOnlyList<Hce600GlobalGraphStore.CandidateEdgeRecord> Build(
        IEnumerable<Frame> sourceFrames,
        IEnumerable<VisualCandidate>? visualCandidates = null,
        IEnumerable<TurningEvent>? turningEvents = null,
        Options? options = null,
        string algorithmVersion = "global-graph-candidate-v1")
    {
        if (sourceFrames is null) throw new ArgumentNullException(nameof(sourceFrames));
        if (string.IsNullOrWhiteSpace(algorithmVersion))
            throw new ArgumentException("Candidate algorithm version is required.", nameof(algorithmVersion));
        Options o = options ?? new Options();
        if (o.SequenceWindow < 1 || o.SpatialSearchRadiusMeters <= 0 ||
            o.ClosePlanRadiusMeters <= 0 || o.ClosePlanRadiusMeters > o.SpatialSearchRadiusMeters ||
            o.PriorityHeightDifferenceMeters <= 0 ||
            o.MaxVisualHeightDifferenceMeters < o.PriorityHeightDifferenceMeters ||
            o.MaxSpatialNeighborsPerFrame < 1 ||
            !double.IsFinite(o.CrossImageTaskSpatialExhaustiveRadiusMeters) ||
            o.CrossImageTaskSpatialExhaustiveRadiusMeters < 45.0 ||
            o.CrossImageTaskSpatialExhaustiveRadiusMeters > 60.0)
            throw new ArgumentOutOfRangeException(nameof(options));

        Frame[] frames = sourceFrames.ToArray();
        if (frames.Select(x => x.FrameId).Distinct(StringComparer.Ordinal).Count() != frames.Length)
            throw new ArgumentException("Duplicate frame IDs in global candidate input.");
        var byId = frames.ToDictionary(x => x.FrameId, StringComparer.Ordinal);
        VisualCandidate[] visuals = (visualCandidates ?? Array.Empty<VisualCandidate>()).ToArray();
        TurningEvent[] turns = (turningEvents ?? Array.Empty<TurningEvent>()).ToArray();
        var visual = new Dictionary<string, VisualCandidate>(StringComparer.Ordinal);
        foreach (VisualCandidate item in visuals)
        {
            if (!byId.ContainsKey(item.FrameA) || !byId.ContainsKey(item.FrameB) ||
                item.FrameA == item.FrameB || !double.IsFinite(item.SimilarityScore))
                continue;
            string key = PairKey(item.FrameA, item.FrameB);
            if (!visual.TryGetValue(key, out VisualCandidate? old) ||
                item.SimilarityScore > old.SimilarityScore)
                visual[key] = item;
        }

        var result = new Dictionary<string, Hce600GlobalGraphStore.CandidateEdgeRecord>(StringComparer.Ordinal);
        void Add(Frame a, Frame b, string channel, double? distance = null,
            double? height = null, double? retrievalScore = null, double? candidateScore = null,
            string? protectionGroupId = null, bool isProtected = false)
        {
            if (a.FrameId == b.FrameId) return;
            string first = string.CompareOrdinal(a.FrameId, b.FrameId) <= 0 ? a.FrameId : b.FrameId;
            string second = first == a.FrameId ? b.FrameId : a.FrameId;
            double? yaw = CircularDifference(a.YawDeg, b.YawDeg);
            double? track = CircularDifference(a.TrackAzimuthDeg, b.TrackAzimuthDeg);
            string key = first + "|" + second + "|" + channel;
            result.TryAdd(key, new Hce600GlobalGraphStore.CandidateEdgeRecord(
                first, second, channel, algorithmVersion,
                distance.HasValue && double.IsFinite(distance.Value) ? distance : null,
                height.HasValue && double.IsFinite(height.Value) ? height : null,
                yaw, track, retrievalScore, candidateScore, protectionGroupId, isProtected,
                "GENERATED", null));
        }

        // Capture-order pairs are strictly local to one ImageTask.
        foreach (var task in frames.GroupBy(x => x.ImageTaskId, StringComparer.OrdinalIgnoreCase))
        {
            Frame[] ordered = task.OrderBy(x => x.CaptureIndex).ToArray();
            for (int i = 0; i < ordered.Length; i++)
            for (int j = i + 1; j < ordered.Length && j <= i + o.SequenceWindow; j++)
                Add(ordered[i], ordered[j], "SEQUENTIAL",
                    PositionDistance(ordered[i], ordered[j]), HeightDifference(ordered[i], ordered[j]));
        }

        // Exhaustive cross-ImageTask spatial coverage is a separate candidate channel.
        // It uses plan-view E/N only: elevation, yaw, visual score and degree caps must
        // never veto a nearby cross-pass pair (bridges/portals may be vertically offset).
        // A spatial proposal is still only a candidate; COLMAP must verify its geometry.
        double exhaustiveCellSize = o.CrossImageTaskSpatialExhaustiveRadiusMeters;
        var exhaustiveGrid = new Dictionary<(long E, long N), List<Frame>>();
        foreach (Frame current in frames.OrderBy(x => x.FrameId, StringComparer.Ordinal))
        {
            if (!ValidPosition(current)) continue;
            long ce = checked((long)Math.Floor(current.Easting!.Value / exhaustiveCellSize));
            long cn = checked((long)Math.Floor(current.Northing!.Value / exhaustiveCellSize));
            for (long de = -1; de <= 1; de++)
            for (long dn = -1; dn <= 1; dn++)
            {
                if (!exhaustiveGrid.TryGetValue((ce + de, cn + dn), out List<Frame>? bucket)) continue;
                foreach (Frame prior in bucket)
                {
                    if (string.Equals(prior.ImageTaskId, current.ImageTaskId,
                        StringComparison.OrdinalIgnoreCase)) continue;
                    double planDistance = PositionDistance(prior, current);
                    if (planDistance > exhaustiveCellSize) continue;
                    Add(prior, current, "CROSS_IMAGE_TASK_SPATIAL_EXHAUSTIVE",
                        planDistance, HeightDifference(prior, current));
                }
            }
            var cell = (ce, cn);
            if (!exhaustiveGrid.TryGetValue(cell, out List<Frame>? currentBucket))
                exhaustiveGrid[cell] = currentBucket = new List<Frame>();
            currentBucket.Add(current);
        }

        // Spatial candidates are built through a grid and a symmetric degree cap.
        var grid = new Dictionary<(int E, int N), List<Frame>>();
        var spatial = new List<SpatialPair>();
        foreach (Frame current in frames)
        {
            if (!ValidPosition(current)) continue;
            int ce = (int)Math.Floor(current.Easting!.Value / o.SpatialSearchRadiusMeters);
            int cn = (int)Math.Floor(current.Northing!.Value / o.SpatialSearchRadiusMeters);
            for (int de = -1; de <= 1; de++)
            for (int dn = -1; dn <= 1; dn++)
            {
                if (!grid.TryGetValue((ce + de, cn + dn), out List<Frame>? bucket)) continue;
                foreach (Frame prior in bucket)
                {
                    double distance = PositionDistance(prior, current);
                    if (distance > o.SpatialSearchRadiusMeters) continue;
                    double height = HeightDifference(prior, current);
                    if (!double.IsFinite(height) || height > o.MaxVisualHeightDifferenceMeters) continue;
                    string pair = PairKey(prior.FrameId, current.FrameId);
                    bool heightNeedsVisual = height > o.PriorityHeightDifferenceMeters;
                    if (heightNeedsVisual && !visual.ContainsKey(pair)) continue;
                    spatial.Add(new SpatialPair(prior, current, distance, height,
                        CircularDifference(prior.YawDeg, current.YawDeg) ?? 0));
                }
            }

            var cell = (ce, cn);
            if (!grid.TryGetValue(cell, out List<Frame>? currentBucket))
                grid[cell] = currentBucket = new List<Frame>();
            currentBucket.Add(current);
        }

        var degree = frames.ToDictionary(x => x.FrameId, _ => 0, StringComparer.Ordinal);
        foreach (SpatialPair pair in spatial
            .OrderBy(x => x.Distance)
            .ThenBy(x => x.HeightDifference)
            .ThenBy(x => x.YawDifference)
            .ThenBy(x => x.A.FrameId, StringComparer.Ordinal)
            .ThenBy(x => x.B.FrameId, StringComparer.Ordinal))
        {
            if (degree[pair.A.FrameId] >= o.MaxSpatialNeighborsPerFrame ||
                degree[pair.B.FrameId] >= o.MaxSpatialNeighborsPerFrame) continue;
            degree[pair.A.FrameId]++;
            degree[pair.B.FrameId]++;
            VisualCandidate? retrieval = visual.TryGetValue(
                PairKey(pair.A.FrameId, pair.B.FrameId), out VisualCandidate? found) ? found : null;
            double? retrievalScore = retrieval?.SimilarityScore;
            double spatialPriority = pair.Distance <= o.ClosePlanRadiusMeters &&
                pair.HeightDifference <= o.PriorityHeightDifferenceMeters ? 2.0 : 1.0;
            Add(pair.A, pair.B, "SPATIAL", pair.Distance, pair.HeightDifference,
                retrievalScore, spatialPriority, retrieval?.ProtectionGroupId, retrieval?.IsProtected ?? false);

            bool returnLoop = string.Equals(pair.A.ImageTaskId, pair.B.ImageTaskId, StringComparison.OrdinalIgnoreCase) &&
                Math.Abs((long)pair.A.CaptureIndex - pair.B.CaptureIndex) > 20;
            if (returnLoop)
                Add(pair.A, pair.B, "RETURN_LOOP", pair.Distance, pair.HeightDifference,
                    retrievalScore, spatialPriority, retrieval?.ProtectionGroupId, retrieval?.IsProtected ?? false);
        }

        // A detected in-place rotation is represented by anchor-to-observation edges.
        // Geometry verification decides which views actually overlap.
        foreach (TurningEvent turn in turns)
        {
            Frame[] eventFrames = turn.FrameIds.Where(byId.ContainsKey)
                .Select(id => byId[id]).ToArray();
            if (eventFrames.Length < 2) continue;
            Frame anchor = eventFrames[0];
            foreach (Frame observation in eventFrames.Skip(1))
                Add(anchor, observation, "TURNING",
                    PositionDistance(anchor, observation), HeightDifference(anchor, observation),
                    null, null, turn.EventId, true);
        }

        // Retrieval may return remote pairs; a retrieval score only prioritizes verification.
        foreach (VisualCandidate item in visuals)
        {
            if (!byId.TryGetValue(item.FrameA, out Frame? a) ||
                !byId.TryGetValue(item.FrameB, out Frame? b) ||
                !double.IsFinite(item.SimilarityScore)) continue;
            Add(a, b, "VISUAL_RETRIEVAL", PositionDistance(a, b),
                HeightDifference(a, b), item.SimilarityScore, item.SimilarityScore,
                item.ProtectionGroupId, item.IsProtected);
        }

        return result.Values.OrderBy(x => x.Channel, StringComparer.Ordinal)
            .ThenBy(x => x.FrameIdA, StringComparer.Ordinal)
            .ThenBy(x => x.FrameIdB, StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Detects a stationary turning event by accumulating normalized per-frame yaw
    /// increments. End-point yaw equality does not cancel a full 360-degree sweep.
    /// Thresholds are explicit inputs and must be calibrated on representative field data.
    /// </summary>
    public static IReadOnlyList<TurningEvent> DetectInPlaceTurningEvents(
        IEnumerable<Frame> sourceFrames, double maxDisplacementMeters,
        double minimumAccumulatedYawDegrees, int maxEventFrames = 48)
    {
        if (sourceFrames is null) throw new ArgumentNullException(nameof(sourceFrames));
        if (!double.IsFinite(maxDisplacementMeters) || maxDisplacementMeters <= 0 ||
            !double.IsFinite(minimumAccumulatedYawDegrees) || minimumAccumulatedYawDegrees <= 0 ||
            maxEventFrames < 3)
            throw new ArgumentOutOfRangeException(nameof(maxDisplacementMeters));

        var events = new List<TurningEvent>();
        foreach (var task in sourceFrames.GroupBy(x => x.ImageTaskId, StringComparer.OrdinalIgnoreCase))
        {
            Frame[] ordered = task.OrderBy(x => x.CaptureIndex).ToArray();
            int start = 0;
            while (start < ordered.Length - 2)
            {
                if (!ValidPosition(ordered[start])) { start++; continue; }
                double accumulated = 0;
                double maxDistance = 0;
                var ids = new List<string> { ordered[start].FrameId };
                bool found = false;
                int endLimit = Math.Min(ordered.Length - 1, start + maxEventFrames - 1);
                for (int j = start + 1; j <= endLimit; j++)
                {
                    if (!ValidPosition(ordered[j])) break;
                    double displacement = PositionDistance(ordered[start], ordered[j]);
                    if (displacement > maxDisplacementMeters) break;
                    maxDistance = Math.Max(maxDistance, displacement);
                    if (ordered[j - 1].YawDeg.HasValue && ordered[j].YawDeg.HasValue)
                        accumulated += SignedAngleDelta(ordered[j].YawDeg!.Value - ordered[j - 1].YawDeg!.Value);
                    ids.Add(ordered[j].FrameId);
                    if (ids.Count >= 3 && Math.Abs(accumulated) >= minimumAccumulatedYawDegrees)
                    {
                        string eventId = "TURN-" + task.Key + "-" + ordered[start].CaptureIndex + "-" + ordered[j].CaptureIndex;
                        events.Add(new TurningEvent(eventId, ids.ToArray(), accumulated, maxDistance));
                        start = j + 1;
                        found = true;
                        break;
                    }
                }
                if (!found) start++;
            }
        }
        return events;
    }

    private static bool ValidPosition(Frame x) =>
        x.Easting.HasValue && x.Northing.HasValue &&
        double.IsFinite(x.Easting.Value) && double.IsFinite(x.Northing.Value);

    private static double PositionDistance(Frame a, Frame b)
    {
        if (!ValidPosition(a) || !ValidPosition(b)) return double.PositiveInfinity;
        double de = a.Easting!.Value - b.Easting!.Value;
        double dn = a.Northing!.Value - b.Northing!.Value;
        return Math.Sqrt(de * de + dn * dn);
    }

    private static double HeightDifference(Frame a, Frame b) =>
        a.Elevation.HasValue && b.Elevation.HasValue &&
        double.IsFinite(a.Elevation.Value) && double.IsFinite(b.Elevation.Value)
            ? Math.Abs(a.Elevation.Value - b.Elevation.Value) : double.PositiveInfinity;

    private static double? CircularDifference(double? a, double? b)
    {
        if (!a.HasValue || !b.HasValue ||
            !double.IsFinite(a.Value) || !double.IsFinite(b.Value)) return null;
        return Math.Abs(SignedAngleDelta(a.Value - b.Value));
    }

    private static double SignedAngleDelta(double delta)
    {
        double normalized = (delta % 360.0 + 360.0) % 360.0;
        return normalized > 180.0 ? normalized - 360.0 : normalized;
    }

    private static string PairKey(string a, string b) =>
        string.CompareOrdinal(a, b) <= 0 ? a + "|" + b : b + "|" + a;
}
