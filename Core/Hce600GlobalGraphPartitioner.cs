using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ExpertNormCAD.Core;

/// <summary>
/// Deterministic graph-first Primary/Context partitioning. Protected event edges and
/// explicit protection groups are collapsed before partitioning and therefore cannot
/// be cut. Context copies only support registration; they never acquire surface ownership.
/// </summary>
public static class Hce600GlobalGraphPartitioner
{
    public sealed record GraphFrame(string FrameId, string ImageTaskId, int CaptureIndex,
        string? ProtectionGroupId = null);

    public sealed record GraphEdge(string FrameA, string FrameB, double Weight,
        string Channel, bool IsVerifiedGeometry, bool IsProtected = false);

    public sealed record Assignment(string FrameId, string BlockId, string Role,
        string Reason, string? AnchorFrameId, string? BoundaryEdgeKey);

    public sealed record Block(string BlockId, IReadOnlyList<string> Primary,
        IReadOnlyList<string> Context)
    {
        public int TotalFrames => Primary.Count + Context.Count;
    }

    public sealed record Plan(IReadOnlyList<Block> Blocks,
        IReadOnlyDictionary<string, string> PrimaryOwners,
        IReadOnlyList<Assignment> Assignments, double CutWeight,
        IReadOnlyList<string> Warnings);

    public sealed record GateFrame(string FrameId, string ImageTaskId, int CaptureIndex,
        double? Easting = null, double? Northing = null);

    public sealed record GateEdge(string FrameA, string FrameB,
        int InlierCount, int? ColmapConfig, double? BaselineM,
        double? TriangulationAngleDeg);

    public sealed record GateOptions(
        double MinIndependentFrameShare = 0.50,
        double MinConfig2VerifiedShare = 0.55,
        int MinInterpassConfig2Pairs = 50,
        double MinMainComponentShare = 0.98,
        double MinTriangulationAngleDegrees = 3.0,
        double MinInterpassBaselineMeters = 2.5,
        double MaxInterpassBaselineMeters = 15.0,
        double MinIndependentDirectionAngleDegrees = 5.0,
        double MinConnectivityTriangulationAngleDegrees = 0.0,
        int MinFundamentalInliersForConnectivity = 15);

    public static bool IsConnectivityEligibleEdge(GateEdge edge,
        double minConnectivityAngleDegrees = 1.0, int minFundamentalInliers = 25)
    {
        if (edge.InlierCount <= 0) return false;
        // Every geometrically verified calibrated config=2 edge contributes to
        // topology, including near-zero-parallax sequential frames. Its angle is
        // still evaluated separately by the strict >=3-degree scale/independence gate.
        if (edge.ColmapConfig == 2) return true;

        // COLMAP config=3 is uncalibrated Fundamental geometry. It can bridge
        // graph topology from 15 verified inliers, but never contributes to
        // calibrated scale / independent-direction support.
        return edge.ColmapConfig == 3 && edge.InlierCount >= minFundamentalInliers;
    }

    public sealed record IsolatedFrame(string FrameId, string Reason);

    public sealed record GateMetrics(
        bool Passed, int FrameCount, int CandidateCount, int VerifiedPairCount,
        int Config2PairCount, double Config2ShareOfAllCandidates,
        double Config2ShareOfVerifiedPairs, int Config2WithSufficientAngle,
        double SufficientAngleShareOfConfig2, int InterpassConfig2Pairs,
        int FramesWithTwoIndependentLinks, double IndependentFrameShare,
        int ConnectedComponents, int LargestComponentFrames,
        double LargestComponentShare, IReadOnlyList<IsolatedFrame> IsolatedFrames,
        IReadOnlyList<string> FailedRules, int ConnectivityPairCount,
        int FundamentalConnectivityPairCount);

    private sealed class SuperNode
    {
        public int Id { get; init; }
        public string SortKey { get; init; } = "";
        public List<string> FrameIds { get; init; } = new();
    }

    private sealed class UnionFind
    {
        private readonly Dictionary<string, string> _parent = new(StringComparer.Ordinal);
        public void Add(string value) => _parent.TryAdd(value, value);
        public string Find(string value)
        {
            string p = _parent[value];
            if (!string.Equals(p, value, StringComparison.Ordinal))
                _parent[value] = Find(p);
            return _parent[value];
        }
        public void Union(string a, string b)
        {
            Add(a); Add(b);
            string ra = Find(a), rb = Find(b);
            if (!string.Equals(ra, rb, StringComparison.Ordinal))
            {
                if (string.CompareOrdinal(ra, rb) <= 0) _parent[rb] = ra;
                else _parent[ra] = rb;
            }
        }
    }

    public static Plan Build(IEnumerable<GraphFrame> sourceFrames,
        IEnumerable<GraphEdge> sourceEdges, int maxTotalFrames = 475,
        CancellationToken cancellationToken = default, Action<string>? progress = null,
        int maxDegreeOfParallelism = 1)
    {
        if (sourceFrames is null) throw new ArgumentNullException(nameof(sourceFrames));
        if (sourceEdges is null) throw new ArgumentNullException(nameof(sourceEdges));
        if (maxTotalFrames < 2) throw new ArgumentOutOfRangeException(nameof(maxTotalFrames));

        GraphFrame[] frames = sourceFrames.ToArray();
        if (frames.Length == 0) throw new ArgumentException("Global graph has no frames.", nameof(sourceFrames));
        if (frames.Any(x => string.IsNullOrWhiteSpace(x.FrameId) || string.IsNullOrWhiteSpace(x.ImageTaskId)))
            throw new ArgumentException("Every graph frame requires a frame ID and ImageTask ID.");
        if (frames.Select(x => x.FrameId).Distinct(StringComparer.Ordinal).Count() != frames.Length)
            throw new ArgumentException("Global graph contains duplicate frame IDs.");

        var frameById = frames.ToDictionary(x => x.FrameId, StringComparer.Ordinal);
        GraphEdge[] edges = sourceEdges.ToArray();
        GraphEdge[] geometryEdges = edges.Where(x => x.IsVerifiedGeometry).ToArray();
        // All verified topology-eligible edges are retained here. The previous
        // per-endpoint top-K=64 truncation could disconnect long linear ImageTask
        // sequences even though COLMAP had verified their geometry.
        GraphEdge[] topologyEdges = geometryEdges;
        progress?.Invoke($"Partition: all verified topology edges retained ({topologyEdges.Length:N0}).");
        foreach (GraphEdge edge in edges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!frameById.ContainsKey(edge.FrameA) || !frameById.ContainsKey(edge.FrameB) ||
                string.Equals(edge.FrameA, edge.FrameB, StringComparison.Ordinal))
                throw new ArgumentException("Graph edge references an unknown or identical frame.");
            if (!double.IsFinite(edge.Weight) || edge.Weight < 0)
                throw new ArgumentException("Graph edge weight must be finite and non-negative.");
        }

        var union = new UnionFind();
        foreach (GraphFrame frame in frames) { cancellationToken.ThrowIfCancellationRequested(); union.Add(frame.FrameId); }
        foreach (var group in frames.Where(x => !string.IsNullOrWhiteSpace(x.ProtectionGroupId))
                     .GroupBy(x => x.ProtectionGroupId!, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string first = group.First().FrameId;
            foreach (GraphFrame frame in group.Skip(1)) { cancellationToken.ThrowIfCancellationRequested(); union.Union(first, frame.FrameId); }
        }
        foreach (GraphEdge edge in geometryEdges.Where(x => x.IsProtected))
        { cancellationToken.ThrowIfCancellationRequested(); union.Union(edge.FrameA, edge.FrameB); }

        var superNodes = frames.GroupBy(x => union.Find(x.FrameId), StringComparer.Ordinal)
            .Select(g => new
            {
                SortKey = g.Select(x => x.FrameId).OrderBy(x => x, StringComparer.Ordinal).First(),
                FrameIds = g.Select(x => x.FrameId).OrderBy(x => x, StringComparer.Ordinal).ToList()
            })
            .OrderBy(x => x.SortKey, StringComparer.Ordinal)
            .Select((g, i) => new SuperNode { Id = i, SortKey = g.SortKey, FrameIds = g.FrameIds })
            .ToList();

        foreach (SuperNode group in superNodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (group.FrameIds.Count > maxTotalFrames)
                throw new InvalidOperationException(
                    $"Protected observation group has {group.FrameIds.Count} frames, exceeding block budget {maxTotalFrames}: {group.SortKey}");
        }

        var superByFrame = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (SuperNode group in superNodes)
            foreach (string frameId in group.FrameIds) { cancellationToken.ThrowIfCancellationRequested(); superByFrame[frameId] = group.Id; }

        var adjacency = superNodes.ToDictionary(x => x.Id, _ => new Dictionary<int, double>());
        foreach (GraphEdge edge in topologyEdges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int a = superByFrame[edge.FrameA], b = superByFrame[edge.FrameB];
            if (a == b || edge.Weight <= 0) continue;
            adjacency[a][b] = adjacency[a].GetValueOrDefault(b) + edge.Weight;
            adjacency[b][a] = adjacency[b].GetValueOrDefault(a) + edge.Weight;
        }

        var remaining = new HashSet<int>(superNodes.Select(x => x.Id));
        var clusters = new List<List<int>>();
        while (remaining.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Invoke($"Partition: remaining supernodes={remaining.Count:N0}.");
            int seed = remaining
                .OrderByDescending(id => adjacency[id].Where(x => remaining.Contains(x.Key)).Sum(x => x.Value))
                .ThenBy(id => superNodes[id].SortKey, StringComparer.Ordinal)
                .First();
            var cluster = new List<int> { seed };
            int size = superNodes[seed].FrameIds.Count;
            remaining.Remove(seed);

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var frontier = cluster.SelectMany(id => adjacency[id])
                    .Where(x => remaining.Contains(x.Key))
                    .GroupBy(x => x.Key)
                    .Select(g => new { Id = g.Key, Weight = g.Sum(x => x.Value) })
                    .Where(x => size + superNodes[x.Id].FrameIds.Count <= maxTotalFrames)
                    .OrderByDescending(x => x.Weight)
                    .ThenBy(x => superNodes[x.Id].SortKey, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (frontier is null) break;
                cluster.Add(frontier.Id);
                size += superNodes[frontier.Id].FrameIds.Count;
                remaining.Remove(frontier.Id);
            }
            clusters.Add(cluster);
        }

        var owner = new Dictionary<string, string>(StringComparer.Ordinal);
        var primary = new List<HashSet<string>>();
        var context = new List<HashSet<string>>();
        for (int i = 0; i < clusters.Count; i++)
        {
            string blockId = "HCE600-GRAPH-" + (i + 1).ToString("D4", System.Globalization.CultureInfo.InvariantCulture);
            var ids = clusters[i].SelectMany(id => superNodes[id].FrameIds)
                .OrderBy(id => frameById[id].ImageTaskId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(id => frameById[id].CaptureIndex)
                .ThenBy(id => id, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
            primary.Add(ids);
            context.Add(new HashSet<string>(StringComparer.Ordinal));
            foreach (string frameId in ids)
                if (!owner.TryAdd(frameId, blockId))
                    throw new InvalidOperationException("A frame received more than one Primary owner: " + frameId);
        }

        var blockIndex = Enumerable.Range(0, clusters.Count).ToDictionary(
            i => "HCE600-GRAPH-" + (i + 1).ToString("D4", System.Globalization.CultureInfo.InvariantCulture), i => i,
            StringComparer.Ordinal);
        var warnings = new List<string>();
        var allBoundaryEdges = geometryEdges.Where(e => owner[e.FrameA] != owner[e.FrameB] && e.Weight > 0).ToArray();
        var boundaryEdges = SelectTopKEdgesPerEndpoint(allBoundaryEdges, 24, cancellationToken)
            .OrderByDescending(e => e.IsProtected).ThenByDescending(e => e.Weight)
            .ThenBy(e => e.FrameA, StringComparer.Ordinal).ThenBy(e => e.FrameB, StringComparer.Ordinal).ToArray();
        progress?.Invoke($"Partition: boundary edges bounded to {boundaryEdges.Length:N0}/{allBoundaryEdges.Length:N0}; top-K=24.");
        var supportByBlockFrame = new Dictionary<(int Block, string Frame), GraphEdge>();
        foreach (GraphEdge edge in boundaryEdges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int aBlock = blockIndex[owner[edge.FrameA]];
            int bBlock = blockIndex[owner[edge.FrameB]];
            supportByBlockFrame.TryAdd((aBlock, edge.FrameB), edge);
            supportByBlockFrame.TryAdd((bBlock, edge.FrameA), edge);
            string edgeKey = EdgeKey(edge.FrameA, edge.FrameB);
            bool addedA = AddContext(aBlock, edge.FrameB);
            bool addedB = AddContext(bBlock, edge.FrameA);
            if (!addedA || !addedB)
                warnings.Add($"Boundary edge {edgeKey} could not be mirrored in both blocks within the {maxTotalFrames}-frame budget.");
        }

        var blocks = new List<Block>();
        var assignments = new List<Assignment>();
        for (int i = 0; i < primary.Count; i++)
        {
            string blockId = "HCE600-GRAPH-" + (i + 1).ToString("D4", System.Globalization.CultureInfo.InvariantCulture);
            string[] p = primary[i].OrderBy(id => frameById[id].ImageTaskId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(id => frameById[id].CaptureIndex).ThenBy(id => id, StringComparer.Ordinal).ToArray();
            string[] c = context[i].OrderBy(id => id, StringComparer.Ordinal).ToArray();
            if (p.Length + c.Length > maxTotalFrames)
                throw new InvalidOperationException("Primary + Context exceeds the hard block budget.");
            blocks.Add(new Block(blockId, p, c));
            foreach (string id in p) assignments.Add(new Assignment(id, blockId, "PRIMARY", "GRAPH_CLUSTER", null, null));
            foreach (string id in c)
            {
                cancellationToken.ThrowIfCancellationRequested();
                supportByBlockFrame.TryGetValue((i, id), out GraphEdge? support);
                string anchor = support is null ? string.Empty :
                    (owner[support.FrameA] == blockId ? support.FrameA : support.FrameB);
                assignments.Add(new Assignment(id, blockId, "CONTEXT",
                    support?.IsProtected == true ? "PROTECTED_EVENT_BOUNDARY" : "GRAPH_BOUNDARY_LINK",
                    string.IsNullOrEmpty(anchor) ? null : anchor,
                    support is null ? null : EdgeKey(support.FrameA, support.FrameB)));
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        double cutWeight = geometryEdges.Where(e => owner[e.FrameA] != owner[e.FrameB]).Sum(e => e.Weight);
        progress?.Invoke($"Partition: finished blocks={blocks.Count:N0}; assignments={assignments.Count:N0}.");
        return new Plan(blocks, owner, assignments, cutWeight, warnings);

        bool AddContext(int block, string frameId)
        {
            if (primary[block].Contains(frameId) || context[block].Contains(frameId)) return true;
            if (primary[block].Count + context[block].Count >= maxTotalFrames) return false;
            context[block].Add(frameId);
            return true;
        }
    }

    public static GateMetrics EvaluateGate(IEnumerable<GateFrame> sourceFrames,
        IEnumerable<GateEdge> sourceEdges, int candidateCount, GateOptions? options = null,
        CancellationToken cancellationToken = default, Action<string>? progress = null,
        int maxDegreeOfParallelism = 1)
    {
        if (sourceFrames is null) throw new ArgumentNullException(nameof(sourceFrames));
        if (sourceEdges is null) throw new ArgumentNullException(nameof(sourceEdges));
        if (candidateCount < 0) throw new ArgumentOutOfRangeException(nameof(candidateCount));
        GateOptions o = options ?? new GateOptions();
        GateFrame[] frames = sourceFrames.ToArray();
        GateEdge[] allEdges = sourceEdges.ToArray();
        var frameById = frames.ToDictionary(x => x.FrameId, StringComparer.Ordinal);
        GateEdge[] verified = allEdges.Where(x => x.InlierCount > 0).ToArray();
        GateEdge[] config2 = verified.Where(x => x.ColmapConfig == 2).ToArray();
        GateEdge[] config3Fundamental = verified.Where(x => x.ColmapConfig == 3 &&
            x.InlierCount >= o.MinFundamentalInliersForConnectivity).ToArray();
        GateEdge[] connectivityEdges = verified.Where(x =>
            IsConnectivityEligibleEdge(x, o.MinConnectivityTriangulationAngleDegrees,
                o.MinFundamentalInliersForConnectivity)).ToArray();
        GateEdge[] sufficientAngle = config2.Where(x =>
            x.TriangulationAngleDeg.HasValue && double.IsFinite(x.TriangulationAngleDeg.Value) &&
            x.TriangulationAngleDeg.Value >= o.MinTriangulationAngleDegrees).ToArray();

        var independentDegree = frames.ToDictionary(x => x.FrameId, _ => 0, StringComparer.Ordinal);
        var graphDegree = frames.ToDictionary(x => x.FrameId, _ => 0, StringComparer.Ordinal);
        var verifiedLinkedFrames = new HashSet<string>(StringComparer.Ordinal);
        foreach (GateEdge edge in verified)
        {
            cancellationToken.ThrowIfCancellationRequested();
            verifiedLinkedFrames.Add(edge.FrameA);
            verifiedLinkedFrames.Add(edge.FrameB);
        }
        int interpassPairs = 0;
        var union = new UnionFind();
        foreach (GateFrame frame in frames) { cancellationToken.ThrowIfCancellationRequested(); union.Add(frame.FrameId); }

        // Topology accepts every verified config=2 edge and config=3 Fundamental
        // at >=15 inliers, without an angle cutoff. The >=3 degree calibrated
        // subset below remains strict quality evidence for independent directions
        // and inter-pass scale support.
        int scannedConnectivity = 0;
        foreach (GateEdge edge in connectivityEdges)
        {
            if ((++scannedConnectivity & 2047) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (!frameById.ContainsKey(edge.FrameA) || !frameById.ContainsKey(edge.FrameB)) continue;
            graphDegree[edge.FrameA]++;
            graphDegree[edge.FrameB]++;
            union.Union(edge.FrameA, edge.FrameB);
        }
        var bearingsByFrame = frames.ToDictionary(x => x.FrameId, _ => new List<(double Bearing, int Strength)>());
        progress?.Invoke($"Gate: frames={frames.Length:N0}; config2={config2.Length:N0}; angle-qualified={sufficientAngle.Length:N0}; evaluating independent bearings.");
        long lastAngleHeartbeat = DateTime.UtcNow.Ticks;
        int scannedAngleEdges = 0;
        foreach (GateEdge edge in sufficientAngle)
        {
            if ((++scannedAngleEdges & 4095) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long now = DateTime.UtcNow.Ticks, previous = Interlocked.Read(ref lastAngleHeartbeat);
                if (now - previous >= TimeSpan.FromSeconds(5).Ticks &&
                    Interlocked.CompareExchange(ref lastAngleHeartbeat, now, previous) == previous)
                    progress?.Invoke($"Gate: angle-qualified edge scan {scannedAngleEdges:N0}/{sufficientAngle.Length:N0}.");
            }
            if (!frameById.TryGetValue(edge.FrameA, out GateFrame? a) ||
                !frameById.TryGetValue(edge.FrameB, out GateFrame? b)) continue;

            // ImageTask/CaptureIndex are provenance only. Independent support is
            // determined exclusively from plan-view baseline direction diversity.
            if (TryPlanBearing(a, b, out double bearingA))
                bearingsByFrame[edge.FrameA].Add((bearingA, edge.InlierCount));
            if (TryPlanBearing(b, a, out double bearingB))
                bearingsByFrame[edge.FrameB].Add((bearingB, edge.InlierCount));

            bool interpassBaseline = edge.BaselineM.HasValue && double.IsFinite(edge.BaselineM.Value) &&
                edge.BaselineM.Value >= o.MinInterpassBaselineMeters &&
                edge.BaselineM.Value <= o.MaxInterpassBaselineMeters;
            if (interpassBaseline) interpassPairs++;
        }

        double minDirectionAngle = Math.Clamp(o.MinIndependentDirectionAngleDegrees, 0.0, 90.0);
        int completedBearingFrames = 0;
        long lastHeartbeatTicks = DateTime.UtcNow.Ticks;
        Parallel.ForEach(bearingsByFrame,
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = Math.Max(1, maxDegreeOfParallelism) },
            item =>
            {
                var bearings = item.Value.OrderByDescending(x => x.Strength).Take(64).Select(x => x.Bearing).ToArray();
                bool hasIndependentPair = false;
                for (int i = 0; i < bearings.Length && !hasIndependentPair; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    for (int j = i + 1; j < bearings.Length; j++)
                        if (UndirectedAngleDifference(bearings[i], bearings[j]) >= minDirectionAngle)
                        { hasIndependentPair = true; break; }
                }
                independentDegree[item.Key] = hasIndependentPair ? 2 : Math.Min(1, bearings.Length);
                int done = Interlocked.Increment(ref completedBearingFrames);
                long now = DateTime.UtcNow.Ticks, previous = Interlocked.Read(ref lastHeartbeatTicks);
                if (now - previous >= TimeSpan.FromSeconds(5).Ticks &&
                    Interlocked.CompareExchange(ref lastHeartbeatTicks, now, previous) == previous)
                    progress?.Invoke($"Gate: independent directions {done:N0}/{bearingsByFrame.Count:N0}; per-frame top-K=64.");
            });
        progress?.Invoke($"Gate: independent directions complete for {completedBearingFrames:N0} frames.");

        int framesWithTwo = independentDegree.Count(x => x.Value >= 2);
        double independentShare = frames.Length == 0 ? 0 : framesWithTwo / (double)frames.Length;
        double config2AllCandidates = candidateCount == 0 ? 0 : config2.Length / (double)candidateCount;
        double config2VerifiedShare = verified.Length == 0 ? 0 : config2.Length / (double)verified.Length;
        double angleShare = config2.Length == 0 ? 0 : sufficientAngle.Length / (double)config2.Length;

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Invoke("Gate: connected components and isolated frames.");
        var componentGroups = frames.GroupBy(x => union.Find(x.FrameId)).ToArray();
        var mainComponent = componentGroups.OrderByDescending(x => x.Count())
            .ThenBy(x => x.Key, StringComparer.Ordinal).FirstOrDefault();
        string? mainComponentRoot = mainComponent?.Key;
        int largest = mainComponent?.Count() ?? 0;
        double largestShare = frames.Length == 0 ? 0 : largest / (double)frames.Length;

        // Report every frame outside the dominant component, not only degree-zero
        // vertices. A small disconnected component can contain internally linked frames.
        var isolated = new List<IsolatedFrame>();
        foreach (GateFrame frame in frames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (mainComponentRoot is not null &&
                string.Equals(union.Find(frame.FrameId), mainComponentRoot, StringComparison.Ordinal))
                continue;
            string reason = graphDegree[frame.FrameId] == 0
                ? (verifiedLinkedFrames.Contains(frame.FrameId)
                    ? "NO_CONNECTIVITY_ELIGIBLE_LINK" : "NO_VERIFIED_INLIER_LINK")
                : "OUTSIDE_MAIN_COMPONENT";
            isolated.Add(new IsolatedFrame(frame.FrameId, reason));
        }

        var failures = new List<string>();
        if (independentShare < o.MinIndependentFrameShare)
            failures.Add($"INDEPENDENT_FRAME_SHARE<{o.MinIndependentFrameShare:P0}");
        if (config2VerifiedShare < o.MinConfig2VerifiedShare)
            failures.Add($"CONFIG2_VERIFIED_SHARE<{o.MinConfig2VerifiedShare:P0}");
        if (interpassPairs < o.MinInterpassConfig2Pairs)
            failures.Add($"INTERPASS_CONFIG2_PAIRS<{o.MinInterpassConfig2Pairs}");
        if (largestShare < o.MinMainComponentShare)
            failures.Add($"MAIN_COMPONENT_SHARE<{o.MinMainComponentShare:P0}");

        return new GateMetrics(failures.Count == 0, frames.Length, candidateCount,
            verified.Length, config2.Length, config2AllCandidates, config2VerifiedShare,
            sufficientAngle.Length, angleShare, interpassPairs, framesWithTwo,
            independentShare, componentGroups.Length, largest, largestShare,
            isolated, failures, connectivityEdges.Length, config3Fundamental.Length);
    }

    private static GraphEdge[] SelectTopKEdgesPerEndpoint(IEnumerable<GraphEdge> source, int topK, CancellationToken token)
    {
        GraphEdge[] edges = source.ToArray();
        var selected = new HashSet<GraphEdge>();
        foreach (var group in edges.SelectMany(e => new[] { (Frame: e.FrameA, Edge: e), (Frame: e.FrameB, Edge: e) })
                     .GroupBy(x => x.Frame, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            foreach (var item in group.OrderByDescending(x => x.Edge.IsProtected).ThenByDescending(x => x.Edge.Weight)
                         .ThenBy(x => x.Edge.FrameA, StringComparer.Ordinal).ThenBy(x => x.Edge.FrameB, StringComparer.Ordinal).Take(topK))
                selected.Add(item.Edge);
        }
        foreach (GraphEdge edge in edges.Where(x => x.IsProtected)) selected.Add(edge);
        return selected.ToArray();
    }

    private static bool TryPlanBearing(GateFrame from, GateFrame to, out double bearingDegrees)
    {
        bearingDegrees = 0;
        if (!from.Easting.HasValue || !from.Northing.HasValue ||
            !to.Easting.HasValue || !to.Northing.HasValue ||
            !double.IsFinite(from.Easting.Value) || !double.IsFinite(from.Northing.Value) ||
            !double.IsFinite(to.Easting.Value) || !double.IsFinite(to.Northing.Value))
            return false;
        double de = to.Easting.Value - from.Easting.Value;
        double dn = to.Northing.Value - from.Northing.Value;
        double lengthSquared = de * de + dn * dn;
        if (!double.IsFinite(lengthSquared) || lengthSquared < 1e-8) return false;
        bearingDegrees = Math.Atan2(de, dn) * 180.0 / Math.PI;
        if (bearingDegrees < 0) bearingDegrees += 360.0;
        return double.IsFinite(bearingDegrees);
    }

    private static double UndirectedAngleDifference(double a, double b)
    {
        double difference = Math.Abs(a - b) % 180.0;
        return Math.Min(difference, 180.0 - difference);
    }

    private static string EdgeKey(string a, string b) =>
        string.CompareOrdinal(a, b) <= 0 ? a + "|" + b : b + "|" + a;
}
