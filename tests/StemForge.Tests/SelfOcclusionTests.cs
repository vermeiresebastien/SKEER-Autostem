using System;
using System.IO;
using System.Text.Json;
using StemForge.Core.Live;
using StemForge.Core.Live.Automation;
using StemForge.Core.Support;
using Xunit;

namespace StemForge.Tests;

/// <summary>
/// What the run may do when the window standing in front of Live's click target is its own.
///
/// The defect this closes is Run A on 2026-11-21: the clip point at 669,652 lay inside the Skeer
/// autoSTEM window, <see cref="GuardedInput"/> refused to click through it - correctly - and the job
/// reported that Live would not separate stems. Nothing here changes the guard. It decides whether the
/// obstruction belongs to this run, and if it does, where the run's window has to go to uncover the
/// point, and back to where it came from.
/// </summary>
public sealed class SelfOcclusionTests
{
    private const string OurTitle = "Skeer autoSTEM";

    // Live maximised on this desk, measured: (-8,-8,1936,1066).
    private static readonly WindowRect Live = new(-8, -8, 1936, 1066);

    // The window the batch leaves open over the session area, and the point that killed Run A.
    private static readonly WindowRect Ours = new(560, 300, 800, 600);
    private static readonly System.Drawing.Point RunA = new(669, 652);

    private static SelfOcclusion.Decision Decide(
        string reason, string covering, WindowRect ourRect) =>
        SelfOcclusion.Decide(reason, covering, OurTitle, Live, ourRect);

    [Fact]
    public void APointCoveredByOurOwnWindowIsOneWeAreAllowedToUncover()
    {
        var decision = Decide(GuardedInput.CoveredAtTheTargetPoint, OurTitle, Ours);

        Assert.Equal(SelfOcclusion.Outcome.Move, decision.Outcome);
        Assert.Contains("Skeer autoSTEM", decision.Reason);
    }

    [Fact]
    public void SomebodyElsesWindowIsNotOursToShoveAside()
    {
        var decision = Decide(GuardedInput.CoveredAtTheTargetPoint, "Untitled - Notepad", Ours);

        Assert.Equal(SelfOcclusion.Outcome.Stay, decision.Outcome);
        Assert.Contains("Notepad", decision.Reason);
        Assert.Contains("uncover nothing", decision.Reason);
    }

    [Fact]
    public void ARefusalThatIsNotAboutThePointIsLeftExactlyAsTheGuardWroteIt()
    {
        var decision = Decide(GuardedInput.ForegroundIsNotTheTarget, OurTitle, Ours);

        Assert.Equal(SelfOcclusion.Outcome.Stay, decision.Outcome);
        Assert.Contains(GuardedInput.ForegroundIsNotTheTarget, decision.Reason);
    }

    [Fact]
    public void AWindowThatCannotBeNamedIsNotAMoveWeCanJustify()
    {
        // WindowFromPoint over a shadow or a layered tooltip answers with no title. Moving a window
        // we cannot identify is a guess about somebody else's desktop.
        var decision = Decide(GuardedInput.CoveredAtTheTargetPoint, "", Ours);

        Assert.Equal(SelfOcclusion.Outcome.GiveUp, decision.Outcome);
        Assert.Contains("no title", decision.Reason);
    }

    [Fact]
    public void OurWindowReachingTheSameTitleFromFarAwayIsNotTheCover()
    {
        // The titles match but the rectangles do not meet: whatever is on that point is not this
        // window, and a move would be followed by the same refusal.
        var elsewhere = new WindowRect(4000, 4000, 800, 600);
        var decision = Decide(GuardedInput.CoveredAtTheTargetPoint, OurTitle, elsewhere);

        Assert.Equal(SelfOcclusion.Outcome.GiveUp, decision.Outcome);
        Assert.Contains("does not reach", decision.Reason);
    }

    [Fact]
    public void TheMoveIsTheSmallestSlideThatPutsThePointOutsideUs()
    {
        var moved = SelfOcclusion.ClearOf(Ours, RunA);

        // 110px right beats 249 up, 353 down and 692 left, and it is the only one of the four that
        // keeps the window where a person can still see it.
        Assert.Equal(new WindowRect(670, 300, 800, 600), moved);
        Assert.False(moved!.Contains(RunA.X, RunA.Y));
    }

    [Fact]
    public void AWindowThatDoesNotReachThePointNeedsNoMoveAtAll()
    {
        Assert.Null(SelfOcclusion.ClearOf(new WindowRect(0, 0, 100, 100), new System.Drawing.Point(500, 500)));
    }

    [Fact]
    public void EveryEdgeSlideUncoversThePointAndKeepsTheSize()
    {
        // Whatever the geometry, the answer must be a rectangle of the same size that misses the
        // point - a resized window is a different window from the one the operator arranged.
        var cases = new[]
        {
            new System.Drawing.Point(561, 301),   // inside the top-left corner
            new System.Drawing.Point(1358, 898),  // inside the bottom-right corner
            new System.Drawing.Point(1000, 600),  // dead centre
        };

        foreach (var at in cases)
        {
            var moved = SelfOcclusion.ClearOf(Ours, at)!;

            Assert.Equal(Ours.Width, moved.Width);
            Assert.Equal(Ours.Height, moved.Height);
            Assert.False(moved.Contains(at.X, at.Y), $"the point {at.X},{at.Y} is still covered");
        }
    }

    /// <summary>
    /// The restore is planned before the move happens, and what it restores to is the rectangle that
    /// was read then - not a position worked out again afterwards. Asserted as a recorded value rather
    /// than as screen state, which is the rule this suite holds itself to everywhere else.
    /// </summary>
    [Fact]
    public void ThePlanRemembersWhereTheWindowWasBeforeItWasTouched()
    {
        var plan = SelfOcclusion.MakePlan(new IntPtr(0x1234), Ours, RunA);

        Assert.NotNull(plan);
        Assert.Equal(new IntPtr(0x1234), plan!.Window);
        Assert.Equal(Ours, plan.Saved);
        Assert.NotEqual(plan.Saved, plan.MovedTo);
        Assert.False(plan.MovedTo.Contains(RunA.X, RunA.Y));
    }

    [Fact]
    public void ThereIsNoPlanWhenNothingHasToMove()
    {
        Assert.Null(SelfOcclusion.MakePlan(new IntPtr(0x1234), new WindowRect(0, 0, 50, 50), RunA));
    }

    [Fact]
    public void RectanglesThatOnlyTouchTheirEdgesDoNotOverlap()
    {
        var left = new WindowRect(0, 0, 100, 100);
        var right = new WindowRect(100, 0, 100, 100);

        Assert.False(left.IntersectsWith(right));
        Assert.False(right.IntersectsWith(left));
        Assert.True(left.IntersectsWith(new WindowRect(99, 99, 10, 10)));
    }

    [Fact]
    public void TheRightAndBottomEdgesAreOutsideTheirOwnWindow()
    {
        var rect = new WindowRect(10, 10, 100, 100);

        Assert.True(rect.Contains(10, 10));
        Assert.True(rect.Contains(109, 109));
        Assert.False(rect.Contains(110, 10));
        Assert.False(rect.Contains(10, 110));
    }

    [Fact]
    public void MovingOursAsideIsOnUntilSomebodyTurnsItOff()
    {
        using var workspace = new TempWorkspace();
        Directory.CreateDirectory(Path.GetDirectoryName(LiveUiProfile.FilePath)!);

        // Default on: an unattended batch has nobody to move a window for it. The key is written
        // either way, because unlike the clip fractions this is a switch with a real value at
        // default, and a supervised leg flips it to false to watch the decision without the dodge.
        LiveUiProfile.Load();
        var json = File.ReadAllText(LiveUiProfile.FilePath);
        using var parsed = JsonDocument.Parse(json);

        Assert.True(parsed.RootElement.GetProperty("MoveOurWindowForClicks").GetBoolean());
        Assert.True(new LiveUiProfile().MoveOurWindowForClicks);
    }

    [Fact]
    public void ASupervisedLegCanTurnTheMoveOffAndTheFileKeepsItOff()
    {
        using var workspace = new TempWorkspace();
        Directory.CreateDirectory(Path.GetDirectoryName(LiveUiProfile.FilePath)!);

        JsonStore.Save(LiveUiProfile.FilePath, new LiveUiProfile { MoveOurWindowForClicks = false });

        Assert.False(LiveUiProfile.Load().MoveOurWindowForClicks);
    }
}
