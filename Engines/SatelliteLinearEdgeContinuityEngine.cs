using ExpertNormCAD.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ExpertNormCAD.Engines
{
    /// <summary>
    /// Builds reversible, geometry-only proposals for short gaps between compatible
    /// satellite edge segments. It never classifies a line as a road/curb and never
    /// replaces or deletes the source Hough segments.
    /// </summary>
    public static class SatelliteLinearEdgeContinuityEngine
    {
        public sealed record Result(
            int Proposals,
            int SegmentsInProposals,
            int AmbiguousEndpoints,
            double MaximumGapMeters,
            double MaximumTangentAngleDegrees,
            string Summary);

        private sealed record Segment(int Index, CadPolylineEntity Entity,
            (double X, double Y) A, (double X, double Y) B);

        private sealed record Endpoint(int SegmentIndex, int EndIndex,
            (double X, double Y) Position, (double X, double Y) Inward);

        private sealed record Candidate(int OtherEndpoint, double GapMeters, double TangentDeltaDegrees);

        private sealed record Link(int OtherSegment, int OtherEnd,
            double GapMeters, double TangentDeltaDegrees);

        public static Result AddReviewProposals(
            UnifiedProjectModel project,
            int stageId = 2,
            double maximumGapMeters = 1.5,
            double maximumTangentAngleDegrees = 18.0,
            double minimumGapMeters = 0.05)
        {
            string proposalBlock = "VISION_LINEAR_EDGE_CHAIN_STAGE_" + stageId;
            int removed = project.CadEntities.RemoveAll(e =>
                string.Equals(e.Material, "RASTER_EDGE_CHAIN_PROPOSAL", StringComparison.Ordinal) &&
                string.Equals(e.BlockName, proposalBlock, StringComparison.Ordinal));

            string sourceBlock = "VISION_LINEAR_EDGE_STAGE_" + stageId;
            var rawSegments = project.CadEntities
                .Where(e => string.Equals(e.Material, "RASTER_RAW_LINE", StringComparison.Ordinal) &&
                            string.Equals(e.BlockName, sourceBlock, StringComparison.Ordinal) &&
                            e.Points.Count == 2 &&
                            Distance(e.Points[0], e.Points[1]) > 0.01)
                .ToList();
            var segments = rawSegments
                .Select((e, i) => new Segment(i, e, e.Points[0], e.Points[1]))
                .ToList();

            if (segments.Count < 2)
            {
                if (removed > 0) project.RebuildLayerStatesFromEntities();
                return new Result(0, 0, 0, maximumGapMeters, maximumTangentAngleDegrees,
                    "Стыковка: недостаточно линейных сегментов для проверки.");
            }

            var endpoints = new List<Endpoint>(segments.Count * 2);
            foreach (var segment in segments)
            {
                endpoints.Add(new Endpoint(segment.Index, 0, segment.A, Normalize(Subtract(segment.B, segment.A))));
                endpoints.Add(new Endpoint(segment.Index, 1, segment.B, Normalize(Subtract(segment.A, segment.B))));
            }

            // Spatial buckets keep endpoint matching close to O(n), even with thousands of Hough segments.
            double cellSize = Math.Max(0.1, maximumGapMeters);
            var buckets = new Dictionary<(long X, long Y), List<int>>();
            for (int i = 0; i < endpoints.Count; i++)
            {
                var cell = Cell(endpoints[i].Position, cellSize);
                if (!buckets.TryGetValue(cell, out var bucket))
                    buckets[cell] = bucket = new List<int>();
                bucket.Add(i);
            }

            double tangentCos = Math.Cos(maximumTangentAngleDegrees * Math.PI / 180.0);
            double facingCos = Math.Cos(Math.Min(60.0, maximumTangentAngleDegrees * 2.0) * Math.PI / 180.0);
            var candidates = new List<Candidate>[endpoints.Count];
            int ambiguous = 0;

            for (int i = 0; i < endpoints.Count; i++)
            {
                candidates[i] = new List<Candidate>();
                var current = endpoints[i];
                var cell = Cell(current.Position, cellSize);

                for (long dx = -1; dx <= 1; dx++)
                for (long dy = -1; dy <= 1; dy++)
                {
                    if (!buckets.TryGetValue((cell.X + dx, cell.Y + dy), out var bucket)) continue;
                    foreach (int j in bucket)
                    {
                        if (j == i) continue;
                        var other = endpoints[j];
                        if (other.SegmentIndex == current.SegmentIndex) continue;

                        var gapVector = Subtract(other.Position, current.Position);
                        double gap = Length(gapVector);
                        if (gap < minimumGapMeters || gap > maximumGapMeters) continue;

                        double tangentDot = Dot(current.Inward, other.Inward);
                        double tangentDelta = Math.Acos(Math.Clamp(-tangentDot, -1.0, 1.0)) * 180.0 / Math.PI;
                        if (tangentDelta > maximumTangentAngleDegrees) continue;

                        var gapDirection = Scale(gapVector, 1.0 / gap);
                        double leavesCurrent = Dot(Scale(current.Inward, -1.0), gapDirection);
                        double entersOther = Dot(other.Inward, gapDirection);
                        if (leavesCurrent < facingCos || entersOther < facingCos) continue;

                        candidates[i].Add(new Candidate(j, gap, tangentDelta));
                    }
                }

                if (candidates[i].Count > 1) ambiguous++;
            }

            // Only mutually unique endpoint matches are eligible. Branches/intersections
            // with more than one plausible continuation remain unjoined for operator review.
            var links = new Dictionary<(int Segment, int End), Link>();
            for (int i = 0; i < endpoints.Count; i++)
            {
                if (candidates[i].Count != 1) continue;
                Candidate candidate = candidates[i][0];
                int j = candidate.OtherEndpoint;
                if (j <= i || candidates[j].Count != 1 || candidates[j][0].OtherEndpoint != i) continue;

                Endpoint a = endpoints[i];
                Endpoint b = endpoints[j];
                links[(a.SegmentIndex, a.EndIndex)] =
                    new Link(b.SegmentIndex, b.EndIndex, candidate.GapMeters, candidate.TangentDeltaDegrees);
                links[(b.SegmentIndex, b.EndIndex)] =
                    new Link(a.SegmentIndex, a.EndIndex, candidate.GapMeters, candidate.TangentDeltaDegrees);
            }

            var degree = new int[segments.Count];
            for (int i = 0; i < segments.Count; i++)
                degree[i] = (links.ContainsKey((i, 0)) ? 1 : 0) + (links.ContainsKey((i, 1)) ? 1 : 0);

            var visited = new HashSet<int>();
            int proposals = 0;
            int segmentsInProposals = 0;

            // Start only at open ends. Closed loops and ambiguous junctions are deliberately
            // left as raw evidence until a separate topology-aware review stage exists.
            for (int start = 0; start < segments.Count; start++)
            {
                if (degree[start] != 1 || visited.Contains(start)) continue;

                int entryEnd = links.ContainsKey((start, 0)) ? 1 : 0;
                var chain = new List<(int Segment, int EntryEnd, int ExitEnd)>();
                int currentSegment = start;
                int currentEntry = entryEnd;

                while (true)
                {
                    if (!visited.Add(currentSegment)) break;
                    int exit = 1 - currentEntry;
                    chain.Add((currentSegment, currentEntry, exit));

                    if (!links.TryGetValue((currentSegment, exit), out var link)) break;
                    currentSegment = link.OtherSegment;
                    currentEntry = link.OtherEnd;
                }

                if (chain.Count < 2) continue;

                var points = new List<(double X, double Y)>(chain.Count * 2);
                double totalGap = 0;
                double maxTurn = 0;
                for (int i = 0; i < chain.Count; i++)
                {
                    var item = chain[i];
                    Segment segment = segments[item.Segment];
                    points.Add(item.EntryEnd == 0 ? segment.A : segment.B);
                    points.Add(item.ExitEnd == 0 ? segment.A : segment.B);

                    if (i == 0) continue;
                    var previous = chain[i - 1];
                    Link connection = links[(previous.Segment, previous.ExitEnd)];
                    totalGap += connection.GapMeters;
                    maxTurn = Math.Max(maxTurn, connection.TangentDeltaDegrees);
                }

                var proposal = new CadPolylineEntity
                {
                    LayerName = "VISION_LINEAR_EDGE_CHAIN_REVIEW",
                    NetworkType = "Предложенная непрерывная линейная граница — проверить",
                    Material = "RASTER_EDGE_CHAIN_PROPOSAL",
                    BlockName = proposalBlock,
                    FieldSemantics = string.Format(CultureInfo.InvariantCulture,
                        "RASTER|LINEAR_EDGE_CONTINUITY|STAGE={0}|SOURCE_SEGMENTS={1}|GAPS_TOTAL_M={2:F2}|MAX_TANGENT_DELTA_DEG={3:F1}|MAX_GAP_M={4:F2}|CLASS=UNASSIGNED|REVIEW_REQUIRED=1|AUTO_ACCEPT=0",
                        stageId, chain.Count, totalGap, maxTurn, maximumGapMeters),
                    WorkStatus = EngineeringWorkStatus.Existing,
                    IsVisible = true
                };

                foreach (var point in points)
                {
                    proposal.Points.Add(point);
                    proposal.PointZ.Add(0.0);
                }

                if (proposal.Points.Count >= 3)
                {
                    project.CadEntities.Add(proposal);
                    proposals++;
                    segmentsInProposals += chain.Count;
                }
            }

            if (removed > 0 || proposals > 0) project.RebuildLayerStatesFromEntities();
            string summary = string.Format(CultureInfo.InvariantCulture,
                "Стыковка линейных границ: предложено цепочек {0}, исходных сегментов в цепочках {1}, неоднозначных концов {2}; предел разрыва {3:F2} м, угол касательных {4:F1}°. Все цепочки требуют ручной проверки.",
                proposals, segmentsInProposals, ambiguous, maximumGapMeters, maximumTangentAngleDegrees);
            return new Result(proposals, segmentsInProposals, ambiguous,
                maximumGapMeters, maximumTangentAngleDegrees, summary);
        }

        private static (long X, long Y) Cell((double X, double Y) point, double size) =>
            ((long)Math.Floor(point.X / size), (long)Math.Floor(point.Y / size));

        private static (double X, double Y) Subtract((double X, double Y) a, (double X, double Y) b) =>
            (a.X - b.X, a.Y - b.Y);

        private static (double X, double Y) Scale((double X, double Y) value, double factor) =>
            (value.X * factor, value.Y * factor);

        private static (double X, double Y) Normalize((double X, double Y) value)
        {
            double length = Length(value);
            return length <= 1e-9 ? (0, 0) : Scale(value, 1.0 / length);
        }

        private static double Dot((double X, double Y) a, (double X, double Y) b) =>
            a.X * b.X + a.Y * b.Y;

        private static double Length((double X, double Y) value) =>
            Math.Sqrt(value.X * value.X + value.Y * value.Y);

        private static double Distance((double X, double Y) a, (double X, double Y) b) =>
            Length(Subtract(a, b));
    }
}
