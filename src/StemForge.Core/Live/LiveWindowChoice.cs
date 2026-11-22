using StemForge.Core.Live.Automation;

namespace StemForge.Core.Live;

/// <summary>
/// Which of Live's windows a run is allowed to build its automation on.
///
/// The old rule was "whichever titled window has the longest title", which is a guess about layout
/// rather than about ownership. On 2026-11-21 Live came back from a crash showing an untitled startup
/// window beside the working set, and a root chosen by length is a root chosen without saying why -
/// while the focus-recovery loop and the diagnostic screenshot were separately re-reading the window
/// list and picking by the same rule again. This type keeps the rule in one place and makes it name
/// what it refused, so a log line answers "which window did you drive" years later.
///
/// Ownership, not appearance: only a window that carries this run's working-set name is claimed as
/// the working set. A window that merely looks like the busiest one is used as the fallback it always
/// was, but the explanation says it was a fallback.
/// </summary>
public static class LiveWindowChoice
{
    public enum Verdict
    {
        /// <summary>A window named after this run's working set: the root the run wanted.</summary>
        Chosen,

        /// <summary>
        /// No window is named after the working set yet, so the root is the longest-titled one. That
        /// is the old rule, still available, but it is now a stated fallback rather than a silent one.
        /// </summary>
        WorkingSetNotShownYet,

        /// <summary>
        /// The only windows Live owns are untitled sets of its own. Nothing here is the working set,
        /// so nothing is handed back: a run that built its automation on one of these would be clicking
        /// into a session it never asked for.
        /// </summary>
        AmbiguousUntitled,

        /// <summary>Nothing visible yet. Wait, as a starting application has no window to choose.</summary>
        StillStarting,
    }

    /// <summary>
    /// The window to use (null means "not yet"), why, and what was seen but not taken.
    /// <paramref name="NotTaken"/> is not empty only when there was a real window to refuse, because a
    /// reader debugging a post-crash desktop needs the name of the window the run did not drive.
    /// </summary>
    public sealed record Outcome(
        TopLevelWindow? Window,
        Verdict Verdict,
        string Explanation,
        IReadOnlyList<TopLevelWindow> NotTaken);

    /// <summary>
    /// Picks the root. Deterministic: longest title first, then lowest window handle, so two rounds of
    /// the same list give the same answer and a changed answer means the list really changed.
    /// </summary>
    public static Outcome Pick(IEnumerable<TopLevelWindow> windows, bool launchedByUs)
    {
        var visible = windows
            .Where(w => w.Visible)
            .OrderByDescending(w => w.Title.Length)
            .ThenBy(w => (long)w.Handle)
            .ToArray();

        if (visible.Length == 0)
            return new Outcome(null, Verdict.StillStarting, "Live owns no visible window yet", Array.Empty<TopLevelWindow>());

        // One classification pass, because the answers are the decision and an explanation that
        // disagreed with the code that produced it would be worse than no explanation.
        var seen = visible
            .Where(w => !string.IsNullOrWhiteSpace(w.Title))
            .Select(w => (Window: w, Kind: LiveSessionClassifier.Classify(w.Title, launchedByUs)))
            .ToArray();

        if (seen.Length == 0)
            return new Outcome(null, Verdict.StillStarting,
                $"Live owns {visible.Length} window(s) and none of them is titled yet",
                Array.Empty<TopLevelWindow>());

        var mine = seen.Where(s => s.Kind == LiveSessionKind.OwnWorkingSet).ToArray();
        if (mine.Length > 0)
        {
            var chosen = mine[0].Window;

            // What a reader needs named is the window that looks drivable and was not: an untitled
            // set of ours, or a second set that also carries this run's marker.
            var refused = seen
                .Where(s => s.Window != chosen)
                .Where(s => s.Kind is LiveSessionKind.OwnOrphan or LiveSessionKind.OwnWorkingSet)
                .Select(s => s.Window)
                .ToArray();

            return new Outcome(chosen, Verdict.Chosen,
                $"'{chosen.Title}' is named after this run's working set" +
                (refused.Length > 0 ? $"; not taken: {Names(refused)}" : string.Empty),
                refused);
        }

        // A window whose title says "Untitled" and that this tool launched is an orphan of an earlier
        // run, not a session to drive: it has no clip in it, and building a root on it is how a batch
        // ends up clicking a Live that cannot answer.
        var orphans = seen.Where(s => s.Kind == LiveSessionKind.OwnOrphan).Select(s => s.Window).ToArray();
        var others = seen.Where(s => s.Kind != LiveSessionKind.OwnOrphan).Select(s => s.Window).ToArray();

        if (others.Length == 0)
            return new Outcome(null, Verdict.AmbiguousUntitled,
                $"Live only offered untitled set(s): {Names(orphans)}",
                orphans);

        var byLength = others[0];
        return new Outcome(byLength, Verdict.WorkingSetNotShownYet,
            $"chose '{byLength.Title}' by length; no window matched the working set name" +
            (orphans.Length > 0 ? $"; not taken: {Names(orphans)}" : string.Empty),
            orphans);
    }

    private static string Names(IReadOnlyList<TopLevelWindow> windows) =>
        string.Join(", ", windows.Select(w => $"'{w.Title}' #{(long)w.Handle:x}"));
}
