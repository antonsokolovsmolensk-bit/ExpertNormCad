using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Core;

/// <summary>
/// Cross-checks a primary traffic gate against a paired control gate. Only the same
/// physical passage identity and normalized travel direction can confirm a passage.
/// A TrackId change can therefore be bridged when the per-gate detector has preserved
/// the same physical passage identity. Unmatched events remain review candidates.
/// </summary>
public sealed record TrafficGatePairSettings(string PrimaryGateId, string ControlGateId,
    double MinimumTravelSeconds = 0.20, double MaximumTravelSeconds = 60.0);

public sealed record TrafficGatePairResult(bool PairConfigured, bool Confirmed,
    string Status, string? MatchedGateId = null);

public sealed class TrafficPairedGateReconciler
{
    private readonly TrafficGatePairSettings _settings;
    private readonly Dictionary<string, List<PendingPassage>> _pending = new(StringComparer.Ordinal);
    private readonly HashSet<string> _confirmed = new(StringComparer.Ordinal);

    public TrafficPairedGateReconciler(TrafficGatePairSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (string.IsNullOrWhiteSpace(settings.PrimaryGateId) ||
            string.IsNullOrWhiteSpace(settings.ControlGateId) ||
            settings.PrimaryGateId == settings.ControlGateId)
            throw new ArgumentException("Основной и контрольный створы должны быть разными и иметь ID.", nameof(settings));
        if (!double.IsFinite(settings.MinimumTravelSeconds) || settings.MinimumTravelSeconds < 0 ||
            !double.IsFinite(settings.MaximumTravelSeconds) || settings.MaximumTravelSeconds <= settings.MinimumTravelSeconds)
            throw new ArgumentOutOfRangeException(nameof(settings), "Некорректный диапазон времени между створами.");
        _settings = settings;
    }

    public TrafficGatePairResult Observe(TrafficGateCrossingEvent crossing, string normalizedDirection)
    {
        ArgumentNullException.ThrowIfNull(crossing);
        if (crossing.GateId != _settings.PrimaryGateId && crossing.GateId != _settings.ControlGateId)
            return new TrafficGatePairResult(false, true, "PAIR_NOT_APPLICABLE");
        if (string.IsNullOrWhiteSpace(normalizedDirection))
            throw new ArgumentException("Нормализованное направление обязательно.", nameof(normalizedDirection));

        string passageIdentity = PassageIdentity(crossing);
        string key = passageIdentity + "|" + normalizedDirection;
        string ownEventKey = EventKey(crossing.GateId, passageIdentity, normalizedDirection);
        if (_confirmed.Contains(ownEventKey))
            return new TrafficGatePairResult(true, true, "PAIR_CONFIRMED");

        string partnerGate = crossing.GateId == _settings.PrimaryGateId
            ? _settings.ControlGateId : _settings.PrimaryGateId;
        if (_pending.TryGetValue(key, out var events))
        {
            PendingPassage? partner = events
                .Where(x => x.Event.GateId == partnerGate && !_confirmed.Contains(EventKey(x.Event.GateId, PassageIdentity(x.Event), x.Direction)))
                .Where(x => Math.Abs(crossing.TimestampSeconds - x.Event.TimestampSeconds) >= _settings.MinimumTravelSeconds &&
                            Math.Abs(crossing.TimestampSeconds - x.Event.TimestampSeconds) <= _settings.MaximumTravelSeconds)
                .OrderBy(x => Math.Abs(crossing.TimestampSeconds - x.Event.TimestampSeconds))
                .FirstOrDefault();
            if (partner != null)
            {
                _confirmed.Add(ownEventKey);
                _confirmed.Add(EventKey(partner.Event.GateId, PassageIdentity(partner.Event), partner.Direction));
                return new TrafficGatePairResult(true, true, "PAIR_CONFIRMED", partnerGate);
            }
        }
        else
        {
            events = new List<PendingPassage>();
            _pending[key] = events;
        }

        events.Add(new PendingPassage(crossing, normalizedDirection));
        return new TrafficGatePairResult(true, false, "WAITING_FOR_PAIRED_GATE");
    }

    public IReadOnlyList<TrafficGatePairResult> Complete()
    {
        var result = new List<TrafficGatePairResult>();
        foreach (var events in _pending.Values)
        foreach (var passage in events)
        {
            string eventKey = EventKey(passage.Event.GateId, PassageIdentity(passage.Event), passage.Direction);
            if (!_confirmed.Contains(eventKey))
                result.Add(new TrafficGatePairResult(true, false, "MISSING_PAIRED_GATE"));
        }
        return result;
    }

    public bool IsConfirmed(string gateId, string trackId, string normalizedDirection,
        string? physicalPassageId = null) =>
        _confirmed.Contains(EventKey(gateId,
            string.IsNullOrWhiteSpace(physicalPassageId) ? trackId : physicalPassageId,
            normalizedDirection));

    /// <summary>
    /// A paired control gate verifies the primary passage but is never a second
    /// countable vehicle event. Only the configured primary gate contributes to totals.
    /// </summary>
    public bool IsCountable(string gateId, string trackId, string normalizedDirection,
        string? physicalPassageId = null) =>
        string.Equals(gateId, _settings.PrimaryGateId, StringComparison.Ordinal) &&
        IsConfirmed(gateId, trackId, normalizedDirection, physicalPassageId);

    private static string PassageIdentity(TrafficGateCrossingEvent crossing) =>
        string.IsNullOrWhiteSpace(crossing.PhysicalPassageId) ? crossing.TrackId : crossing.PhysicalPassageId;

    private static string EventKey(string gateId, string passageIdentity, string direction) =>
        gateId + "|" + passageIdentity + "|" + direction;

    private sealed record PendingPassage(TrafficGateCrossingEvent Event, string Direction);
}
