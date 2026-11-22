using System;
using System.Linq;
using StemForge.Core.Live;
using StemForge.Core.Live.Automation;
using Xunit;

namespace StemForge.Tests;

/// <summary>
/// Which of Live's windows a run is allowed to drive.
///
/// The defect this closes is the 2026-11-21 post-crash desktop: Live came back owning an untitled set
/// beside the working set, and the rule in force - "longest titled window wins" - could not tell the
/// two apart, said nothing about the choice, and left the following stages blaming a missing clip for
/// a click aimed at the wrong session. These are the four answers the run can now give, and the
/// sentence each one writes to the log.
/// </summary>
public sealed class LiveWindowChoiceTests
{
    private const string WorkingSetTitle = "autoSTEM 2026-11-21 14-30-05 - Ableton Live 12 Suite";
    private const string LongerForeignTitle = "Mastering Chain Take 4 Final 2026.alsdir - Ableton Live 12 Suite";
    private const string UntitledOrphan = "Untitled 1 - Ableton Live 12 Suite";
    private const string BareAppTitle = "Ableton Live 12 Suite";

    private static TopLevelWindow Win(long handle, string title, bool visible = true) =>
        new(new IntPtr(handle), title, "AbletonViewClass", visible);

    [Fact]
    public void TheWorkingSetWinsEvenAgainstAForeignWindowWithALongerTitle()
    {
        var pick = LiveWindowChoice.Pick(
            new[] { Win(0x1000, LongerForeignTitle), Win(0x2000, WorkingSetTitle) }, launchedByUs: true);

        Assert.Equal(LiveWindowChoice.Verdict.Chosen, pick.Verdict);
        Assert.Equal(new IntPtr(0x2000), pick.Window!.Handle);
        Assert.Contains("named after this run's working set", pick.Explanation);
    }

    [Fact]
    public void OnlyUntitledWindowsAreNotARoot()
    {
        var pick = LiveWindowChoice.Pick(new[] { Win(0x3000, UntitledOrphan) }, launchedByUs: true);

        Assert.Equal(LiveWindowChoice.Verdict.AmbiguousUntitled, pick.Verdict);
        Assert.Null(pick.Window);
    }

    [Fact]
    public void TheWindowWeRefusedIsNamedInTheSentence()
    {
        var pick = LiveWindowChoice.Pick(new[] { Win(0x30a4, UntitledOrphan) }, launchedByUs: true);

        // A reader debugging the run needs the title and the handle of what Live was showing, because
        // "no window" is indistinguishable from "Live never started" without it.
        Assert.Contains("Untitled 1", pick.Explanation);
        Assert.Contains("30a4", pick.Explanation);
        Assert.Equal(new[] { UntitledOrphan }, pick.NotTaken.Select(w => w.Title));
    }

    [Fact]
    public void AWorkingSetChosenBesideAnOrphanStillReportsWhatWasLeftAlone()
    {
        var pick = LiveWindowChoice.Pick(
            new[] { Win(0x4000, UntitledOrphan), Win(0x5000, WorkingSetTitle) }, launchedByUs: true);

        Assert.Equal(LiveWindowChoice.Verdict.Chosen, pick.Verdict);
        Assert.Contains("not taken", pick.Explanation);
        Assert.Contains("Untitled 1", pick.Explanation);
        Assert.Single(pick.NotTaken);
    }

    [Fact]
    public void NoTitledWindowIsStillStartingNotARefusal()
    {
        // Live's own startup windows carry no title, and this is the state the run must wait out
        // rather than fail on: it is normal, and it ends by itself.
        var pick = LiveWindowChoice.Pick(
            new[] { Win(0x6000, string.Empty), Win(0x6001, "   ") }, launchedByUs: true);

        Assert.Equal(LiveWindowChoice.Verdict.StillStarting, pick.Verdict);
        Assert.Null(pick.Window);
        Assert.Contains("none of them is titled yet", pick.Explanation);
    }

    [Fact]
    public void AnInvisibleWorkingSetIsNotAWindowToDrive()
    {
        var pick = LiveWindowChoice.Pick(
            new[] { Win(0x7000, WorkingSetTitle, visible: false), Win(0x7001, BareAppTitle) },
            launchedByUs: true);

        Assert.Equal(LiveWindowChoice.Verdict.WorkingSetNotShownYet, pick.Verdict);
        Assert.Equal(new IntPtr(0x7001), pick.Window!.Handle);
    }

    [Fact]
    public void WithNoWindowAtAllThereIsNothingToExplainBeyondWaiting()
    {
        var pick = LiveWindowChoice.Pick(Array.Empty<TopLevelWindow>(), launchedByUs: true);

        Assert.Equal(LiveWindowChoice.Verdict.StillStarting, pick.Verdict);
        Assert.Null(pick.Window);
        Assert.Empty(pick.NotTaken);
    }

    [Fact]
    public void TheFallbackIsStatedAsAFallbackInExactlyThoseWords()
    {
        // A working set that is still loading has no marker in its title yet, so the old rule still
        // has to start the run - but the log must not be able to read as "this is the working set".
        var pick = LiveWindowChoice.Pick(new[] { Win(0x8000, BareAppTitle) }, launchedByUs: true);

        Assert.Equal(LiveWindowChoice.Verdict.WorkingSetNotShownYet, pick.Verdict);
        Assert.Equal($"chose '{BareAppTitle}' by length; no window matched the working set name",
            pick.Explanation);
    }

    [Fact]
    public void TwoCandidatesOfTheSameLengthGiveTheSameRootEveryTime()
    {
        var forward = new[] { Win(0x9001, "Session A - Ableton Live"), Win(0x9000, "Session B - Ableton Live") };
        var reverse = new[] { forward[1], forward[0] };

        var a = LiveWindowChoice.Pick(forward, launchedByUs: false);
        var b = LiveWindowChoice.Pick(reverse, launchedByUs: false);

        // Enumeration order from EnumWindows is not ours to control, so the tie-break is the handle.
        Assert.Equal(a.Window!.Handle, b.Window!.Handle);
        Assert.Equal(new IntPtr(0x9000), a.Window.Handle);
    }

    [Fact]
    public void AnUntitledSetWeDidNotLaunchIsSomebodyElsesSessionNotAnOrphan()
    {
        // launchedByUs is what separates an orphan of our own earlier launch from the user's unsaved
        // arranging. Only the first may be driven; the second is named as the fallback it is.
        var pick = LiveWindowChoice.Pick(new[] { Win(0xA000, UntitledOrphan) }, launchedByUs: false);

        Assert.Equal(LiveWindowChoice.Verdict.WorkingSetNotShownYet, pick.Verdict);
        Assert.Contains("by length", pick.Explanation);
        Assert.Empty(pick.NotTaken);
    }

    [Fact]
    public void ASecondWindowCarryingTheSameMarkerIsNamedNotSilentlyIgnored()
    {
        // Two sets both carrying the marker is a real ambiguity, and equal-length titles are decided
        // by the handle so that the answer does not depend on what EnumWindows happened to return.
        var first = Win(0xB001, "autoSTEM set one - Ableton Live");
        var second = Win(0xB002, "autoSTEM set two - Ableton Live");

        var pick = LiveWindowChoice.Pick(new[] { second, first }, launchedByUs: true);

        Assert.Equal(LiveWindowChoice.Verdict.Chosen, pick.Verdict);
        Assert.Equal(first.Handle, pick.Window!.Handle);
        Assert.Contains("autoSTEM set two", pick.Explanation);
    }

    [Fact]
    public void TheMarkerIsMatchedTheWayTheClassifierMatchesIt()
    {
        // The title Live writes for a set keeps the file name's case; the marker test is the
        // classifier's, and this rule has one owner rather than one per call site.
        var pick = LiveWindowChoice.Pick(
            new[] { Win(0xC000, "AUTOSTEM 2026-11-21 - Ableton Live 12 Suite") }, launchedByUs: true);

        Assert.Equal(LiveWindowChoice.Verdict.Chosen, pick.Verdict);
    }

    [Fact]
    public void AForeignSessionIsNotOfferedAsOneThatWasRefused()
    {
        // NotTaken is about the windows a person would otherwise assume were the candidates: Live's
        // own untitled sets. The user's sessions are the takeover layer's business, and listing them
        // here would imply the run had a choice about them.
        var pick = LiveWindowChoice.Pick(
            new[] { Win(0xD000, LongerForeignTitle), Win(0xD001, WorkingSetTitle) }, launchedByUs: true);

        Assert.Empty(pick.NotTaken);
    }

    [Fact]
    public void ThePostCrashDesktopResolvesToTheWorkingSetAndSaysSo()
    {
        // The actual 2026-11-21 shape: the recovery prompt answered, Live showing both an untitled
        // set and the set the run launched it with.
        var pick = LiveWindowChoice.Pick(
            new[]
            {
                Win(0xE000, "Live unexpectedly quit", visible: true),
                Win(0xE001, UntitledOrphan),
                Win(0xE002, WorkingSetTitle),
            },
            launchedByUs: true);

        Assert.Equal(LiveWindowChoice.Verdict.Chosen, pick.Verdict);
        Assert.Equal(new IntPtr(0xE002), pick.Window!.Handle);
        Assert.Contains("not taken: 'Untitled 1 - Ableton Live 12 Suite'", pick.Explanation);
    }
}
