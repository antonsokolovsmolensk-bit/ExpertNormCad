using System;
using System.Collections.Generic;
using System.Linq;

namespace ExpertNormCAD.Core;

/// <summary>
/// Conservative resolver for independently measured ImageTask-to-ImageTask links.
/// It does not invent transforms or treat GNSS proximity/identity as visual proof.
/// Callers must populate evidence from an actual cross-task geometric verification.
/// </summary>
public static class Hce600TaskLinkGraph
{
    public sealed record EdgeEvidence(
        string TaskA, string TaskB, int CandidateMatches, int VerifiedInliers,
        double InlierRatio, double MedianGeometricResidualPx,
        bool GeometricConsistencyVerified, bool GnssTemporallyCompatible,
        bool SharedBuildingEvidence, string EvidenceSource);

    public sealed record EdgeDecision(EdgeEvidence Evidence, bool Accepted, string Reason);
    public sealed record Component(int Index, IReadOnlyList<string> Tasks);
    public sealed record Result(IReadOnlyList<EdgeDecision> Edges,
        IReadOnlyList<Component> Components, IReadOnlyList<string> IsolatedTasks);

    public static Result Resolve(IEnumerable<string> taskNames, IEnumerable<EdgeEvidence> evidence,
        int minimumInliers = 30, double minimumInlierRatio = 0.25,
        double maximumMedianReprojectionErrorPx = 2.0)
    {
        if (taskNames == null) throw new ArgumentNullException(nameof(taskNames));
        if (evidence == null) throw new ArgumentNullException(nameof(evidence));
        if (minimumInliers < 1 || minimumInlierRatio <= 0 || minimumInlierRatio > 1 ||
            maximumMedianReprojectionErrorPx <= 0) throw new ArgumentOutOfRangeException(nameof(minimumInliers));

        var tasks = taskNames.Where(x => !string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
        var known = new HashSet<string>(tasks, StringComparer.OrdinalIgnoreCase);
        var decisions = new List<EdgeDecision>();
        foreach (var edge in evidence)
        {
            string reason;
            bool accepted = false;
            if (string.IsNullOrWhiteSpace(edge.TaskA) || string.IsNullOrWhiteSpace(edge.TaskB) ||
                edge.TaskA.Equals(edge.TaskB, StringComparison.OrdinalIgnoreCase))
                reason = "Некорректная пара задач.";
            else if (!known.Contains(edge.TaskA) || !known.Contains(edge.TaskB))
                reason = "Ребро ссылается на задачу вне текущего инвентаря.";
            else if (!edge.GeometricConsistencyVerified)
                reason = edge.GnssTemporallyCompatible
                    ? "GNSS/время дают только кандидатную связь; геометрическая проверка не подтверждена."
                    : "Геометрическая согласованность не подтверждена.";
            else if (edge.VerifiedInliers < minimumInliers)
                reason = $"Недостаточно проверенных inliers: {edge.VerifiedInliers} < {minimumInliers}.";
            else if (!double.IsFinite(edge.InlierRatio) || edge.InlierRatio < minimumInlierRatio)
                reason = $"Недостаточная доля inliers: {edge.InlierRatio:R}.";
            else if (!double.IsFinite(edge.MedianGeometricResidualPx) ||
                     edge.MedianReprojectionErrorPx > maximumMedianReprojectionErrorPx)
                reason = $"Слишком большая медианный геометрический остаток (Sampson): {edge.MedianReprojectionErrorPx:R} px.";
            else
            {
                accepted = true;
                reason = edge.SharedBuildingEvidence
                    ? "Принято: проверенная геометрия и визуальная связь; есть свидетельство общего здания/фасада."
                    : "Принято: проверенная межзадачная геометрия и достаточные визуальные inliers.";
            }
            decisions.Add(new EdgeDecision(edge, accepted, reason));
        }

        var parent = tasks.ToDictionary(x => x, x => x, StringComparer.OrdinalIgnoreCase);
        string Find(string x)
        {
            string p = parent[x];
            if (!p.Equals(x, StringComparison.OrdinalIgnoreCase)) parent[x] = Find(p);
            return parent[x];
        }
        foreach (var d in decisions.Where(x => x.Accepted))
        {
            string a = Find(d.Evidence.TaskA), b = Find(d.Evidence.TaskB);
            if (!a.Equals(b, StringComparison.OrdinalIgnoreCase)) parent[b] = a;
        }
        var groups = tasks.GroupBy(Find, StringComparer.OrdinalIgnoreCase)
            .Select(g => (IReadOnlyList<string>)g.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray())
            .OrderBy(g => g[0], StringComparer.OrdinalIgnoreCase).ToArray();
        var connected = groups.Where(g => g.Count > 1).Select((g, i) => new Component(i + 1, g)).ToArray();
        var isolated = groups.Where(g => g.Count == 1).Select(g => g[0]).ToArray();
        return new Result(decisions, connected, isolated);
    }
}
