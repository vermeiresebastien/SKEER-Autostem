using System.Diagnostics;

namespace StemForge.Core.Live.Automation;

/// <summary>
/// What the process table said about Ableton Live, and whether it was able to say anything at all.
///
/// A plain list cannot carry that second question. <c>Count == 0</c> reads the same whether Live is
/// genuinely not running, whether the snapshot call failed, or whether one process refused to name
/// itself - and every caller of the census treats zero as "no Live on this desk", which is the
/// answer that authorises launching a second instance over somebody's unsaved set. So the failure
/// is data here, not a log line: <see cref="Complete"/> is what a caller has to establish before it
/// may conclude anything from an empty <see cref="Sessions"/>.
/// </summary>
/// <param name="Sessions">
/// The Live processes the table named. Each one is owned by the caller and must be disposed.
/// </param>
/// <param name="UnreadablePids">
/// Processes that were in the snapshot but would not give up a name, and were still running when
/// asked. A process that has already exited is dropped rather than listed here: its
/// <see cref="Process"/> handle is stale, and naming it was never going to work.
/// </param>
/// <param name="Error">
/// The reason the snapshot itself failed, when it did. Nothing was ruled out in that case, so an
/// empty list carries no information.
/// </param>
public sealed record LiveProcessCensus(
    IReadOnlyList<Process> Sessions,
    IReadOnlyList<int> UnreadablePids,
    string? Error)
{
    /// <summary>
    /// Whether the census saw the whole process table. False means no conclusion about what is open
    /// can be drawn from it - including the conclusion that nothing is.
    /// </summary>
    public bool Complete => Error is null && UnreadablePids.Count == 0;

    /// <summary>A census for a process table that could not be read at all.</summary>
    public static LiveProcessCensus Failed(string error) =>
        new(Array.Empty<Process>(), Array.Empty<int>(), error);

    /// <summary>
    /// What the census could not rule out, phrased for the refusal that has to name it. Null when
    /// there is no gap, which is the same condition Complete reports.
    /// </summary>
    public string? Gap => Error ?? (UnreadablePids.Count == 0
        ? null
        : string.Join(", ", UnreadablePids.Select(pid => "pid " + pid)) + " would not give up a name");
}
