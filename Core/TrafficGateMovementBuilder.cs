using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Core;

/// <summary>Defines which crossing direction means entering the intersection at a gate.</summary>
public sealed record TrafficGateMovementGate(string GateId, string Name, string EntryDirection);

/// <summary>A single gate crossing emitted by the video tracker.</summary>
public sealed record TrafficGatePassage(string TrackId, string GateId, string Direction,
    double TimestampSeconds, string VehicleCategory);

/// <summary>One deduplicated trip through the intersection, paired by TrackId.</summary>
public sealed record TrafficGateMovement(string TrackId, string FromGateId, string FromName,
    string ToGateId, string ToName, double EntrySeconds, double ExitSeconds, string VehicleCategory)
{
    public double TravelSeconds => Math.Max(0, ExitSeconds - EntrySeconds);
}

/// <summary>
/// Pairs the first configured entry with the first later exit at another gate for each TrackId.
/// Each TrackId contributes at most one intersection movement, regardless of the number of
/// individual gate-crossing events. Per-gate counts remain available independently.
/// </summary>
public static class TrafficGateMovementBuilder
{
    public static IReadOnlyList<TrafficGateMovement> Build(
        IEnumerable<TrafficGatePassage> passages,
        IEnumerable<TrafficGateMovementGate> gates)
    {
        ArgumentNullException.ThrowIfNull(passages);
        ArgumentNullException.ThrowIfNull(gates);
        var gateMap = gates.Where(g => g is not null && !string.IsNullOrWhiteSpace(g.GateId))
            .GroupBy(g => g.GateId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);

        foreach (var gate in gateMap.Values)
            if (gate.EntryDirection is not ("FORWARD" or "REVERSE"))
                throw new ArgumentException($"Gate {gate.GateId} must define FORWARD or REVERSE as its entry direction.", nameof(gates));

        var result = new List<TrafficGateMovement>();
        foreach (var trackGroup in passages
            .Where(p => p is not null && !string.IsNullOrWhiteSpace(p.TrackId) &&
                        !string.IsNullOrWhiteSpace(p.GateId) &&
                        double.IsFinite(p.TimestampSeconds) && p.TimestampSeconds >= 0 &&
                        gateMap.ContainsKey(p.GateId))
            .GroupBy(p => p.TrackId, StringComparer.Ordinal))
        {
            var ordered = trackGroup.OrderBy(p => p.TimestampSeconds).ToArray();
            TrafficGatePassage? entry = null;
            TrafficGatePassage? exit = null;
            foreach (var candidateEntry in ordered.Where(p =>
                string.Equals(p.Direction, gateMap[p.GateId].EntryDirection, StringComparison.OrdinalIgnoreCase)))
            {
                var candidateExit = ordered.FirstOrDefault(p =>
                    p.TimestampSeconds > candidateEntry.TimestampSeconds &&
                    !string.Equals(p.GateId, candidateEntry.GateId, StringComparison.Ordinal) &&
                    !string.Equals(p.Direction, gateMap[p.GateId].EntryDirection, StringComparison.OrdinalIgnoreCase));
                if (candidateExit is null) continue;
                entry = candidateEntry;
                exit = candidateExit;
                break;
            }
            if (entry is null || exit is null) continue;

            var from = gateMap[entry.GateId];
            var to = gateMap[exit.GateId];
            result.Add(new TrafficGateMovement(trackGroup.Key, entry.GateId, from.Name,
                exit.GateId, to.Name, entry.TimestampSeconds, exit.TimestampSeconds,
                string.IsNullOrWhiteSpace(exit.VehicleCategory) ? entry.VehicleCategory : exit.VehicleCategory));
        }

        return result.OrderBy(x => x.EntrySeconds).ThenBy(x => x.TrackId, StringComparer.Ordinal).ToArray();
    }
}
