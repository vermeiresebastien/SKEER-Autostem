using System.Drawing;

namespace StemForge.Core.Live.Automation;

/// <summary>
/// What to do when the point the run must click is covered by Skeer autoSTEM's own window.
///
/// This is the shape Run A took on 2026-11-21: the clip point came out inside Live's rectangle,
/// <see cref="GuardedInput.Click"/> refused because the topmost window at that point was ours, and the
/// batch ended with "Live refuses the command" about a desktop whose only fault was window placement.
/// The guard was right - the click really would have landed on us - so the fix is not to loosen it.
/// The fix is to ask whether the obstruction is something this run is allowed to move, and if so to
/// move it, retry once, and put it back.
///
/// Nothing here touches Win32. The decision is made from titles and rectangles so it can be tested
/// against a desktop the test run is not sitting on.
/// </summary>
public static class SelfOcclusion
{
    public enum Outcome
    {
        /// <summary>Not our obstruction to clear. Keep the refusal exactly as the guard wrote it.</summary>
        Stay,

        /// <summary>Our window is the cover, it reaches Live's rectangle, and moving it is allowed.</summary>
        Move,

        /// <summary>
        /// Moving would not help, and the reason says which. Distinct from <see cref="Stay"/> because
        /// Stay means "never was ours to fix" while this means "was ours, and still cannot be fixed".
        /// </summary>
        GiveUp,
    }

    /// <summary>The verdict plus the sentence the log gets. Never a silent decision.</summary>
    public sealed record Decision(Outcome Outcome, string Reason);

    /// <summary>
    /// Decides from what the guard already reported.
    ///
    /// <paramref name="coveringTitle"/> is the title of the window the hit test found at the click
    /// point, <paramref name="ourTitle"/> the title of the window this run would move. Comparing the
    /// two is the cheap test; the caller that can ask a process id should also do that, because a
    /// title match is only evidence, not proof.
    /// </summary>
    public static Decision Decide(
        string? refusalReason,
        string coveringTitle,
        string ourTitle,
        WindowRect targetRect,
        WindowRect ourRect)
    {
        if (refusalReason != GuardedInput.CoveredAtTheTargetPoint)
            return new Decision(Outcome.Stay,
                $"the click was refused for '{refusalReason}', not because the point is covered");

        if (string.IsNullOrWhiteSpace(coveringTitle))
            return new Decision(Outcome.GiveUp,
                "the window on top of that point has no title, so the run cannot tell whether it is ours to move");

        if (!string.Equals(coveringTitle, ourTitle, StringComparison.OrdinalIgnoreCase))
            return new Decision(Outcome.Stay,
                $"'{coveringTitle}' covers the point, not our own window - moving ours would uncover nothing");

        if (!ourRect.IntersectsWith(targetRect))
            return new Decision(Outcome.GiveUp,
                $"'{ourTitle}' is named as the cover but does not reach Live's rectangle, so the point is " +
                "covered by something a move cannot clear");

        return new Decision(Outcome.Move,
            $"'{ourTitle}' is the window sitting on Live's click target");
    }

    /// <summary>
    /// Where our window has to go so that <paramref name="at"/> is outside it, moving it as little as
    /// possible: the cheapest of four straight slides, one per edge.
    /// </summary>
    /// <returns>The rectangle to place the window at, or null when it already misses the point.</returns>
    public static WindowRect? ClearOf(WindowRect ours, Point at)
    {
        if (!ours.Contains(at.X, at.Y)) return null;

        var candidates = new[]
        {
            // The point just outside each edge, which is the least motion that uncovers it.
            new WindowRect(at.X + 1, ours.Y, ours.Width, ours.Height),
            new WindowRect(at.X - ours.Width - 1, ours.Y, ours.Width, ours.Height),
            new WindowRect(ours.X, at.Y + 1, ours.Width, ours.Height),
            new WindowRect(ours.X, at.Y - ours.Height - 1, ours.Width, ours.Height),
        };

        return candidates
            .OrderBy(c => Distance(ours, c))
            .First();
    }

    /// <summary>
    /// The move and the thing that undoes it, decided before anything is touched.
    ///
    /// <see cref="Saved"/> is the rectangle the window was in when the plan was made, kept so the
    /// restore can put it back where it found it rather than somewhere re-derived from a desktop that
    /// has moved on since - the same rule the batch's screen yield follows.
    /// </summary>
    public sealed record Plan(IntPtr Window, WindowRect Saved, WindowRect MovedTo);

    /// <summary>
    /// A plan for moving <paramref name="window"/> off <paramref name="at"/>, or null when the window
    /// is not over that point and a move would therefore uncover nothing.
    /// </summary>
    public static Plan? MakePlan(IntPtr window, WindowRect ours, Point at)
    {
        var moved = ClearOf(ours, at);
        return moved is null ? null : new Plan(window, ours, moved);
    }

    private static int Distance(WindowRect from, WindowRect to) =>
        Math.Abs(to.X - from.X) + Math.Abs(to.Y - from.Y);
}
