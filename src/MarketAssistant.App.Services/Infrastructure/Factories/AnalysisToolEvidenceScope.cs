using System.Collections.Concurrent;
using MarketAssistant.Agents.MarketAnalysis.Models;

namespace MarketAssistant.Infrastructure.Factories;

internal sealed class AnalysisToolEvidenceScope : IDisposable
{
    private static readonly AsyncLocal<AnalysisToolEvidenceScope?> Current = new();
    private readonly AnalysisToolEvidenceScope? _previous = Current.Value;
    private readonly ConcurrentDictionary<(string Tool, string? Source), AnalysisToolEvidence> _tools = new();

    public AnalysisToolEvidenceScope() => Current.Value = this;

    public static void Record(string tool, string? source, bool succeeded)
    {
        if (Current.Value is not { } scope)
            return;

        var now = DateTime.UtcNow;
        var completed = succeeded ? 1 : 0;
        var failed = succeeded ? 0 : 1;
        scope._tools.AddOrUpdate((tool, source), new AnalysisToolEvidence(tool, source, now, completed, failed),
            (_, previous) => previous with
            {
                LastCompletedAtUtc = now > previous.LastCompletedAtUtc ? now : previous.LastCompletedAtUtc,
                CompletedCount = previous.CompletedCount + completed,
                FailedCount = previous.FailedCount + failed
            });
    }

    public AnalysisToolEvidence[] Snapshot() => [.. _tools.Values.OrderByDescending(tool => tool.LastCompletedAtUtc)];

    public void Dispose() => Current.Value = _previous;
}
