using System.Drawing;
using StemForge.Core.Live.Automation;
using StemForge.Core.Models;
using Xunit;

namespace StemForge.Tests;

/// <summary>
/// The recovery sequence, run against a desktop this file made rather than the one Ableton Live is
/// sitting on.
///
/// What is under test is the order, because the order was the finding: a run that presses first and
/// reads the refusal afterwards has already clicked into its own window before uncovering it is
/// considered. <see cref="GuardedInput.RefusalReason"/> answers that question with nothing sent, so
/// every case here starts from a refusal the guard wrote without a press, and none of these surfaces
/// can send anything even by accident - the only door to <see cref="InputSimulator"/> stays shut
/// because no test in this file touches it.
///
/// The two claims this exists to prove are the positive one - a covered point that is ours to clear
/// does reach the move, the retry and the restore - and the failure one: whatever happens after the
/// window has moved, including an exception out of the click itself, the rectangle recorded before
/// the move is put back.
///
/// What is NOT proved here is what Live does once its own window is uncovered. That needs the real
/// session and is still owed.
/// </summary>
public sealed class OcclusionRecoveryTests
{
    // The geometry Run A actually had, in the same proportions SelfOcclusionTests measures: Live
    // maximised, our window parked over the session area, and the clip point inside both.
    private static readonly WindowRect Live = new(-8, -8, 1936, 1066);
    private static readonly WindowRect Ours = new(420, 240, 700, 520);
    private static readonly Point At = new(669, 652);

    private const string OurTitle = "Skeer autoSTEM";

    private sealed class FakeSurface : OcclusionRecovery.ISurface
    {
        /// <summary>The steps taken, in the order they were asked for.</summary>
        public List<string> Steps { get; } = new();

        public IntPtr Covering = new(0x1234);
        public WindowRect? Rect = Ours;
        public uint Pid = 4242;
        public string CoveringTitle = OurTitle;
        public bool MoveSucceeds = true;
        public InjectionResult? ClickOutcome;
        public Exception? ThrowOnFocus;
        public Exception? ThrowOnClick;

        /// <summary>
        /// Set to arm the leg's own stop; left null it behaves as a production build does, where the
        /// hook is not compiled in at all.
        /// </summary>
        public InjectionResult? ControlledFailure;

        /// <summary>Every placement the window was asked for, in order, so a restore can be told from a move.</summary>
        public List<WindowRect> Placements { get; } = new();

        public IntPtr WindowCovering(Point at)
        {
            Steps.Add("hit-test");
            return Covering;
        }

        public WindowRect? RectOf(IntPtr window)
        {
            Steps.Add("measure");
            return Rect;
        }

        public uint ProcessIdOf(IntPtr window)
        {
            Steps.Add("process-id");
            return Pid;
        }

        public string TitleOf(IntPtr window)
        {
            Steps.Add("title");
            return CoveringTitle;
        }

        public bool TryMove(IntPtr window, WindowRect to, out WindowRect whereItLanded)
        {
            Steps.Add($"move {to.X},{to.Y}");
            Placements.Add(to);

            whereItLanded = MoveSucceeds ? to : Ours;
            return MoveSucceeds;
        }

        public void FocusTarget()
        {
            Steps.Add("focus");
            if (ThrowOnFocus is not null) throw ThrowOnFocus;
        }

        public InjectionResult RetryClick()
        {
            Steps.Add("click");
            if (ThrowOnClick is not null) throw ThrowOnClick;
            return ClickOutcome ??
                   new InjectionResult(InjectionOutcome.Injected, "injected", "selected the clip slot after moving our window");
        }

        public InjectionResult? ControlledFailureAfterMove()
        {
            // Disarmed this records nothing, which is how the unarmed path stays identical to the
            // thirteen cases that already assert their step lists in full.
            if (ControlledFailure is null) return null;

            Steps.Add("controlled-failure");
            return ControlledFailure;
        }
    }

    private static (FakeSurface Surface, List<string> Notes) Run(
        FakeSurface surface,
        bool movementAllowed = true,
        int ownProcessId = 4242,
        WindowRect? targetRect = null)
    {
        var notes = new List<string>();
        var refused = GuardedInput.Refused(GuardedInput.CoveredAtTheTargetPoint, new IntPtr(0x9999), At);

        var result = OcclusionRecovery.TryClick(
            surface, At, refused, targetRect ?? Live, OurTitle, ownProcessId, movementAllowed,
            info => notes.Add("info: " + info),
            warn => notes.Add("warn: " + warn));

        return (surface, notes);
    }

    /// <summary>
    /// The positive path: our window covers the point, the move is allowed, so the window is moved,
    /// Live is focused again, the click is asked of the guard once more, and the window goes back.
    /// Nothing about this leg was previously reachable by a test, which is how it stayed unproven.
    /// </summary>
    [Fact]
    public void APointCoveredByOurOwnWindowMovesFocusesClicksAndRestores()
    {
        var (surface, notes) = Run(new FakeSurface());

        Assert.Equal(
            ["hit-test", "measure", "process-id", "title", "move 420,131", "focus", "click", "move 420,240"],
            surface.Steps);

        Assert.Single(notes, n => n.Contains("moved the Skeer autoSTEM window off Live's click target"));
    }

    /// <summary>
    /// The order is the fix. The desktop is read before anything is moved, and the move is asked for
    /// before the click is: a sequence that pressed first would put this run's window between Live and
    /// the pointer and only then discover it had.
    /// </summary>
    [Fact]
    public void TheClickIsAskedForLastAndTheHitTestFirst()
    {
        var (surface, _) = Run(new FakeSurface());

        Assert.Equal("hit-test", surface.Steps[0]);
        Assert.True(surface.Steps.IndexOf("click") > surface.Steps.IndexOf("move 420,131"),
            $"the retry was asked for before the window moved: {string.Join(" -> ", surface.Steps)}");
    }

    /// <summary>
    /// The restore is the rectangle recorded before the move, and it happens when the click itself
    /// throws. Without this the failure would leave our window parked at a screen edge with nobody to
    /// put it back, and the batch's diagnostic would be about a desktop the operator did not arrange.
    /// </summary>
    [Fact]
    public void AFailingClickStillPutsTheWindowBackWhereItWasFound()
    {
        var surface = new FakeSurface { ThrowOnClick = new InvalidOperationException("Live died mid-stage") };

        Assert.Throws<InvalidOperationException>(() =>
        {
            var notes = new List<string>();
            OcclusionRecovery.TryClick(
                surface, At,
                GuardedInput.Refused(GuardedInput.CoveredAtTheTargetPoint, new IntPtr(0x9999), At),
                Live, OurTitle, 4242, true,
                info => notes.Add(info), warn => notes.Add(warn));
        });

        Assert.Equal(new WindowRect(420, 240, 700, 520), surface.Placements[^1]);
    }

    /// <summary>Same, when the thing that fails is the focus call rather than the click.</summary>
    [Fact]
    public void AFailingFocusStillPutsTheWindowBackWhereItWasFound()
    {
        var surface = new FakeSurface { ThrowOnFocus = new TimeoutException("Live would not come forward") };

        Assert.Throws<TimeoutException>(() =>
        {
            var notes = new List<string>();
            OcclusionRecovery.TryClick(
                surface, At,
                GuardedInput.Refused(GuardedInput.CoveredAtTheTargetPoint, new IntPtr(0x9999), At),
                Live, OurTitle, 4242, true,
                info => notes.Add(info), warn => notes.Add(warn));
        });

        Assert.DoesNotContain("click", surface.Steps);
        Assert.Equal(new WindowRect(420, 240, 700, 520), surface.Placements[^1]);
    }

    /// <summary>
    /// Movement off in <c>ui-profile.json</c> is a supervised leg: nothing moves and nothing is
    /// clicked, and the refusal the run already holds is the answer it reports.
    /// </summary>
    [Fact]
    public void MovementTurnedOffRefusesWithoutMovingOrClicking()
    {
        var (surface, notes) = Run(new FakeSurface(), movementAllowed: false);

        Assert.DoesNotContain(surface.Steps, s => s.StartsWith("move", StringComparison.Ordinal));
        Assert.DoesNotContain("click", surface.Steps);
        Assert.Empty(surface.Placements);
        Assert.Contains(notes, n => n.Contains("MoveOurWindowForClicks is off"));
    }

    [Fact]
    public void AnotherApplicationsWindowIsNeverShovedAside()
    {
        var (surface, notes) = Run(new FakeSurface { CoveringTitle = "Notepad" });

        Assert.DoesNotContain(surface.Steps, s => s.StartsWith("move", StringComparison.Ordinal));
        Assert.DoesNotContain("click", surface.Steps);
        Assert.Contains(notes, n => n.Contains("not moving any window"));
    }

    /// <summary>
    /// The title is evidence and the process id is proof. A window borrowed from another process -
    /// same title, different owner - is not ours to move, and the pid test is what catches it.
    /// </summary>
    [Fact]
    public void AWindowThatCarriesOurTitleButBelongsToSomeoneElseIsNotMoved()
    {
        var (surface, notes) = Run(new FakeSurface { Pid = 9999 });

        Assert.DoesNotContain(surface.Steps, s => s.StartsWith("move", StringComparison.Ordinal));
        Assert.DoesNotContain("click", surface.Steps);
        Assert.Contains(notes, n => n.Contains("belongs to another process"));
    }

    [Fact]
    public void AWindowThatCannotBeMeasuredEndsTheRecoveryWhereItStarted()
    {
        var (surface, notes) = Run(new FakeSurface { Rect = null });

        Assert.Empty(surface.Placements);
        Assert.DoesNotContain("click", surface.Steps);
        Assert.Contains(notes, n => n.Contains("could not be measured"));
    }

    [Fact]
    public void APointNobodyOwnsEndsTheRecoveryBeforeItIsPlanned()
    {
        var (surface, _) = Run(new FakeSurface { Covering = IntPtr.Zero });

        Assert.Equal(["hit-test"], surface.Steps);
        Assert.Empty(surface.Placements);
    }

    /// <summary>
    /// A move the desktop refused is reported as the refusal it is, and the window is put back by the
    /// same plan that moved it - not left at the edge it was asked to go to.
    /// </summary>
    [Fact]
    public void AMoveThatDidNotLandRestoresAndNeverClicks()
    {
        var (surface, notes) = Run(new FakeSurface { MoveSucceeds = false });

        Assert.DoesNotContain("click", surface.Steps);
        Assert.DoesNotContain("focus", surface.Steps);
        Assert.Equal(2, surface.Placements.Count);
        Assert.Equal(new WindowRect(420, 240, 700, 520), surface.Placements[1]);
        Assert.Contains(notes, n => n.StartsWith("warn: move did not clear the point", StringComparison.Ordinal));
    }

    /// <summary>
    /// A move that uncovered the point is not yet a click: the guard re-reads the desktop and can
    /// refuse a second time, and that refusal - not the successful move - is what the caller reports.
    /// </summary>
    [Fact]
    public void ASecondRefusalAfterTheMoveIsReportedAndTheWindowStillGoesBack()
    {
        var surface = new FakeSurface
        {
            ClickOutcome = new InjectionResult(
                InjectionOutcome.Refused, GuardedInput.ForegroundIsNotTheTarget, "something else came forward"),
        };

        var (ran, notes) = Run(surface);

        Assert.Equal(new WindowRect(420, 240, 700, 520), ran.Placements[^1]);
        Assert.Contains(notes, n => n.StartsWith("warn: move did not clear the point; still refusing - it refused", StringComparison.Ordinal));
    }

    /// <summary>
    /// The recovery is only ever entered for a covered point. A caller that brought a different
    /// verdict here is told, in the log, that the verdict was not about occlusion - and nothing moves.
    /// </summary>
    [Fact]
    public void ARefusalThatWasNeverAboutThePointMovesNothing()
    {
        var notes = new List<string>();
        var surface = new FakeSurface();

        var result = OcclusionRecovery.TryClick(
            surface, At,
            GuardedInput.Refused(GuardedInput.DesktopNotInteractive, new IntPtr(0x9999), At),
            Live, OurTitle, 4242, true,
            info => notes.Add("info: " + info), warn => notes.Add("warn: " + warn));

        Assert.False(result.Injected);
        Assert.Equal(GuardedInput.DesktopNotInteractive, result.Reason);
        Assert.DoesNotContain(surface.Steps, s => s.StartsWith("move", StringComparison.Ordinal));
        Assert.Contains(notes, n => n.Contains("not moving any window"));
    }

    /// <summary>
    /// The click point the recovery aims at is the same point the guard was asked about, and the move
    /// is planned from it: a recovery that moved the window clear of some other coordinate would
    /// uncover nothing and still refuse.
    /// </summary>
    [Fact]
    public void TheWindowMovesToTheSmallestSlideThatClearsThePointItWasRefusedOn()
    {
        var (surface, _) = Run(new FakeSurface());

        var moved = surface.Placements[0];
        Assert.Equal(Ours.Width, moved.Width);
        Assert.Equal(Ours.Height, moved.Height);
        Assert.False(
            new Rectangle(moved.X, moved.Y, moved.Width, moved.Height).Contains(At.X, At.Y),
            $"the plan leaves the click point inside our own window: {moved}");
    }

    /// <summary>
    /// The hook a validation leg arms, and the exact point it fires at.
    ///
    /// The window has genuinely moved by then - that is the step before this one, and the placement
    /// before it is the physical proof - and the stage stops before the retry is ever asked for, so
    /// nothing is focused and nothing is clicked. What makes it a test of the restoration rather than
    /// a test of the stop is that the stop goes through the same <c>finally</c> an exception would:
    /// the last placement is the rectangle the recovery found, not the one it parked.
    ///
    /// The verdict is named rather than generic on purpose. <see cref="ErrorKind.ControlledTestFailure"/>
    /// is what a queue row, a log line, a screenshot file name and an exit status all end up carrying,
    /// so a leg that stopped itself can never be read as a run that lost Live.
    /// </summary>
    [Fact]
    public void AnArmedLegStopsAfterTheMoveAndTheWindowIsStillRestored()
    {
        var notes = new List<string>();
        var surface = new FakeSurface
        {
            ControlledFailure = new InjectionResult(
                InjectionOutcome.Refused, GuardedInput.ControlledTestFailure, "the leg asked for a stop"),
        };

        var result = OcclusionRecovery.TryClick(
            surface, At,
            GuardedInput.Refused(GuardedInput.CoveredAtTheTargetPoint, new IntPtr(0x9999), At),
            Live, OurTitle, 4242, true,
            info => notes.Add("info: " + info), warn => notes.Add("warn: " + warn));

        Assert.Equal(
            ["hit-test", "measure", "process-id", "title", "move 420,131", "controlled-failure", "move 420,240"],
            surface.Steps);
        Assert.DoesNotContain("focus", surface.Steps);
        Assert.DoesNotContain("click", surface.Steps);

        Assert.False(result.Injected);
        Assert.Equal(GuardedInput.ControlledTestFailure, result.Reason);
        Assert.Equal(ErrorKind.ControlledTestFailure, result.Kind);

        // Two placements, and the second one is the rectangle found before any of this: the move was
        // undone by the restoration path, not by a step the leg took on the way out.
        Assert.Equal(2, surface.Placements.Count);
        Assert.Equal(new WindowRect(420, 131, 700, 520), surface.Placements[0]);
        Assert.Equal(Ours, surface.Placements[1]);
        Assert.Contains(notes, n => n.StartsWith("warn: the leg asked the stage to stop after the move", StringComparison.Ordinal));
    }

    /// <summary>
    /// Arming the hook does not make it fire before the move. With movement refused the recovery ends
    /// at the guard's verdict, so the step that a leg would have stopped on is never asked - which is
    /// the same shape a production build gives for every verdict that is not a move.
    /// </summary>
    [Fact]
    public void ARefusedMovementNeverReachesTheArmedHook()
    {
        var surface = new FakeSurface
        {
            ControlledFailure = new InjectionResult(
                InjectionOutcome.Refused, GuardedInput.ControlledTestFailure, "the leg asked for a stop"),
        };

        var (ran, _) = Run(surface, movementAllowed: false);

        Assert.DoesNotContain("controlled-failure", ran.Steps);
        Assert.DoesNotContain(ran.Steps, s => s.StartsWith("move", StringComparison.Ordinal));
        Assert.Empty(ran.Placements);
    }
}
