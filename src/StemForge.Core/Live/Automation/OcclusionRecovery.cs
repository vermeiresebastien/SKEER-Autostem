using System.Drawing;

namespace StemForge.Core.Live.Automation;

/// <summary>
/// The sequence that runs when the point the batch has to click is covered by this run's own window:
/// decide, move, click once more, put the window back.
///
/// It is a class rather than inline code in the runner for one reason: the order is the finding.
/// A run that presses first and reads the refusal afterwards has already clicked into its own window
/// before the recovery was considered, and that order cannot be shown by a test that is not allowed
/// to press. The decision and the two physical steps therefore arrive through
/// <see cref="ISurface"/>, so a test can record what was asked of the desktop and a real run performs
/// it. The live half of that - what Ableton actually does once its own window is uncovered - is still
/// owed a supervised session; what is proved here is that the move path is reachable, and that a
/// stage which fails after the move leaves the window where it found it.
///
/// Nothing in this file decides whether a covered point is ours to clear. That stays in
/// <see cref="SelfOcclusion"/>, and the guard that refuses the click stays in
/// <see cref="GuardedInput"/>.
/// </summary>
public static class OcclusionRecovery
{
    /// <summary>
    /// The desktop the recovery is allowed to read, and the three things it is allowed to do to it.
    /// A real implementation goes to Win32; a recorded one answers the same questions from a list.
    /// </summary>
    public interface ISurface
    {
        /// <summary>The top-level window that is topmost at <paramref name="at"/>, or <see cref="IntPtr.Zero"/>.</summary>
        IntPtr WindowCovering(Point at);

        /// <summary>That window's rectangle, or null when it cannot be measured.</summary>
        WindowRect? RectOf(IntPtr window);

        /// <summary>The process that owns that window.</summary>
        uint ProcessIdOf(IntPtr window);

        /// <summary>Its title, which is the second opinion on the process id.</summary>
        string TitleOf(IntPtr window);

        /// <summary>
        /// Places <paramref name="window"/> at <paramref name="to"/> without activating it and without
        /// changing the z-order. False when it did not end up where it was asked to.
        /// </summary>
        bool TryMove(IntPtr window, WindowRect to, out WindowRect whereItLanded);

        /// <summary>
        /// Brings the target back to the front. Moving our window aside does not hand the foreground
        /// over, and the guard asks for the foreground as well as for the point.
        /// </summary>
        void FocusTarget();

        /// <summary>
        /// The click, asked of the guard again after the move. Whether it goes out is the guard's
        /// decision, not this sequence's: a move that did not clear the point is refused a second time.
        /// </summary>
        InjectionResult RetryClick();

        /// <summary>
        /// A validation leg's own stop, asked after the window has moved and before anything else on
        /// the stage is pressed. <c>null</c> - the answer every production build gives, because the
        /// code that reads the setting is not in it - and the stage goes on to focus and click.
        /// </summary>
        InjectionResult? ControlledFailureAfterMove();
    }

    /// <summary>
    /// Runs the recovery for a point the caller has already been refused, by verdict rather than by
    /// attempt.
    ///
    /// <paramref name="refused"/> is what <see cref="GuardedInput.RefusalReason"/> said, turned into a
    /// record by <see cref="GuardedInput.Refused"/> - nothing was pressed to obtain it, which is the
    /// whole point of the ordering.
    /// </summary>
    /// <param name="surface">The desktop this recovery reads and moves.</param>
    /// <param name="at">The click point the guard said was covered.</param>
    /// <param name="refused">The refusal read before anything was sent.</param>
    /// <param name="targetRect">The target window's rectangle, as the caller measured it.</param>
    /// <param name="ourTitle">The title of the window this run would move.</param>
    /// <param name="ownProcessId">This process's id, which is the proof the cover is ours.</param>
    /// <param name="movementAllowed"><c>false</c> for a supervised leg: refuse, and let a person move the window.</param>
    /// <param name="info">Where a decision that changed nothing is written.</param>
    /// <param name="warn">Where a decision that touched the desktop, or failed to put it back, is written.</param>
    /// <returns>
    /// The retry, when the window moved and the guard was asked again; otherwise
    /// <paramref name="refused"/> unchanged, which is the same record the caller already holds.
    /// </returns>
    public static InjectionResult TryClick(
        ISurface surface,
        Point at,
        InjectionResult refused,
        WindowRect targetRect,
        string ourTitle,
        int ownProcessId,
        bool movementAllowed,
        Action<string> info,
        Action<string> warn)
    {
        var covering = surface.WindowCovering(at);
        if (covering == IntPtr.Zero) return refused;

        var ourRect = surface.RectOf(covering);
        if (ourRect is null)
        {
            info("the window on top of that point could not be measured; still refusing");
            return refused;
        }

        var coveringPid = surface.ProcessIdOf(covering);
        var coveringTitle = surface.TitleOf(covering);

        var decision = SelfOcclusion.Decide(
            refused.Reason, coveringTitle, ourTitle, targetRect, ourRect);

        if (!movementAllowed)
        {
            info($"would move our own window off the clip point, but MoveOurWindowForClicks is " +
                 $"off in ui-profile.json; refusing as the guard said ({decision.Reason})");
            return refused;
        }

        if (decision.Outcome != SelfOcclusion.Outcome.Move)
        {
            info($"not moving any window: {decision.Reason}");
            return refused;
        }

        // The process id is the proof; the title test above is the second opinion. Both have to agree
        // that the window on top of Live is the one this process is asking to move.
        if (coveringPid != (uint)ownProcessId)
        {
            info($"'{coveringTitle}' has our window's title but belongs to another process; " +
                 "not moving it");
            return refused;
        }

        var plan = SelfOcclusion.MakePlan(covering, ourRect, at);
        if (plan is null)
        {
            info("our window does not reach the click point after all; still refusing");
            return refused;
        }

        if (!surface.TryMove(covering, plan.MovedTo, out var landed))
        {
            warn($"move did not clear the point; still refusing (asked for " +
                 $"{plan.MovedTo.X},{plan.MovedTo.Y}, the window is at {landed.X},{landed.Y})");
            surface.TryMove(covering, plan.Saved, out _);
            return refused;
        }

        info($"moved the Skeer autoSTEM window off Live's click target (restored after the " +
             $"stage): to {plan.MovedTo.X},{plan.MovedTo.Y} to clear the click at {at.X},{at.Y}");

        try
        {
            // The window is where the plan put it, and nothing has been pressed since. A test build
            // may stop the stage right here so the restoration below is watched rather than trusted;
            // every other build gets null from this call and the stage continues.
            var injected = surface.ControlledFailureAfterMove();
            if (injected is { } stop)
            {
                warn($"the leg asked the stage to stop after the move: {stop.Sentence}");
                return stop;
            }

            surface.FocusTarget();

            var retry = surface.RetryClick();

            if (!retry.Injected)
                warn($"move did not clear the point; still refusing - it {retry.Sentence}");

            return retry;
        }
        finally
        {
            if (!surface.TryMove(covering, plan.Saved, out _))
                warn($"the Skeer autoSTEM window could not be put back at " +
                     $"{plan.Saved.X},{plan.Saved.Y} - it is where the click left it");
        }
    }
}
