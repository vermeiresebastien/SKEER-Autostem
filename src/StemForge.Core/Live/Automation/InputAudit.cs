namespace StemForge.Core.Live.Automation;

/// <summary>
/// Counts the injections this separation was not allowed to send, by reason code and by what was
/// in the way. Four refusals used to print four lines that each read like the whole story; what a
/// person deciding whether to move a window or restart Live needs first is that they were the same
/// refusal, four times, against the same window.
/// </summary>
public sealed class InputAudit
{
    private readonly record struct Entry(string Reason, string Detail);

    private readonly List<Entry> _refusals = new();

    public int RefusedCount => _refusals.Count;

    public void Record(InjectionResult result)
    {
        if (result.Injected) return;
        _refusals.Add(new Entry(result.Reason, result.Detail));
    }

    /// <summary>
    /// For the paths that decline before reaching <see cref="GuardedInput"/> - a UIA element whose
    /// click was refused, a point with no rectangle - which still need counting. A refusal that is
    /// only in a Warn line is a refusal that never appears in the summary.
    /// </summary>
    public void Record(string reason, string detail) => _refusals.Add(new Entry(reason, detail));

    /// <summary>Resets between separations; a runner that serves a queue must not mix two jobs' refusals.</summary>
    public void Reset() => _refusals.Clear();

    /// <summary>
    /// One clause per distinct refusal, most frequent first. Null when nothing was refused, so a
    /// clean job's log gains no line.
    /// </summary>
    public string? Summary()
    {
        if (_refusals.Count == 0) return null;

        var parts = _refusals
            .GroupBy(e => (e.Reason, e.Detail))
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key.Reason, StringComparer.Ordinal)
            .Select(g => $"{g.Key.Reason} x{g.Count()} - {g.Key.Detail}");

        return $"input refused {RefusedCount} time(s) this separation: {string.Join("; ", parts)}";
    }
}
