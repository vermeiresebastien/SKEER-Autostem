using System;
using System.IO;
using StemForge.Core.Live.Automation;
using Xunit;

namespace StemForge.Tests;

/// <summary>
/// A clip miss has to say which of five things happened.
///
/// Run A on 2026-11-21 printed "the clip slot for 'clip' was not found through UI Automation" four
/// times with nothing after it. That line is printed whether Live's tree could not be read at all,
/// whether the read stopped at the scan's own cap, and whether the session genuinely had no such
/// slot - and those three need three different actions. The opener is quoted verbatim from the
/// shipped wording so a reader searching an old log for the phrase still lands here.
///
/// The fifth cause, a slot that was resolved and then went stale, deliberately does not open with
/// that phrase: nothing was searched, so nothing can be reported about the search.
/// </summary>
public class ClipSlotLookupTests
{
    private const string Title = "autoSTEM Working Set - Ableton Live 12 Suite";
    private const string Opener = "the clip slot for 'clip' was not found through UI Automation";

    private static LiveUi.ClipLookup Lookup(
        LiveUi.ClipOutcome outcome,
        int read = 0,
        int total = 0,
        params string[] neighbours) => new()
        {
            Outcome = outcome,
            ElementCount = read,
            TotalCount = total,
            RootTitle = Title,
            RootHandle = new IntPtr(0x1234),
            NeighbourNames = neighbours,
        };

    [Theory]
    [InlineData(LiveUi.ClipOutcome.RootMissing, "root-missing")]
    [InlineData(LiveUi.ClipOutcome.TreeUnreadable, "tree-unreadable")]
    [InlineData(LiveUi.ClipOutcome.TreeTruncated, "tree-truncated")]
    [InlineData(LiveUi.ClipOutcome.Absent, "absent")]
    public void EveryMissNamesItsOwnCause(LiveUi.ClipOutcome outcome, string token)
    {
        var line = LiveUi.DescribeClipMiss(Lookup(outcome, 4000, 6211), "clip");

        Assert.StartsWith(Opener, line);
        Assert.Contains($"outcome={token}", line);
    }

    /// <summary>
    /// The whole point of the split: unreadable and absent used to be the same sentence, and only
    /// one of them means "Live's tree is not answering" rather than "the clip is not in the session".
    /// </summary>
    [Fact]
    public void AnUnreadableTreeIsNotReportedAsAnEmptySession()
    {
        var unreadable = LiveUi.DescribeClipMiss(Lookup(LiveUi.ClipOutcome.TreeUnreadable), "clip");
        var absent = LiveUi.DescribeClipMiss(Lookup(LiveUi.ClipOutcome.Absent, 2871, 2871), "clip");

        Assert.Contains("could not be read at all", unreadable);
        Assert.DoesNotContain("elements read", unreadable);
        Assert.Contains("2871 elements read", absent);
        Assert.DoesNotContain("could not be read at all", absent);
        Assert.NotEqual(unreadable, absent);
    }

    [Fact]
    public void ATruncatedReadSaysHowMuchWasSkipped()
    {
        var line = LiveUi.DescribeClipMiss(Lookup(LiveUi.ClipOutcome.TreeTruncated, 4000, 6211), "clip");

        Assert.Contains("4000 of 6211 elements read", line);
    }

    [Fact]
    public void TheWindowTheSearchUsedIsNamed()
    {
        foreach (var outcome in new[]
                 {
                     LiveUi.ClipOutcome.TreeUnreadable,
                     LiveUi.ClipOutcome.TreeTruncated,
                     LiveUi.ClipOutcome.Absent,
                 })
        {
            var line = LiveUi.DescribeClipMiss(Lookup(outcome, 120, 120), "clip");

            Assert.Contains(Title, line);
            Assert.Contains("0x1234", line);
        }
    }

    /// <summary>
    /// The neighbour list is the part that made the old line actionable when it was non-empty, and it
    /// keeps its exact wording. An empty one now says so instead of printing nothing.
    /// </summary>
    [Fact]
    public void WhatLiveDoesNameIsStillQuoted()
    {
        var line = LiveUi.DescribeClipMiss(
            Lookup(LiveUi.ClipOutcome.Absent, 120, 120, "clip, stopped", "clip2, stopped, in track 1-Audio, scene 1"),
            "clip");

        Assert.Contains("; what Live does name after it: [clip, stopped, clip2, stopped, in track 1-Audio, scene 1]", line);
    }

    [Fact]
    public void NothingMatchingAtAllIsSaidOutLoud()
    {
        var line = LiveUi.DescribeClipMiss(Lookup(LiveUi.ClipOutcome.Absent, 120, 120), "clip");

        Assert.Contains("nothing in the tree contains 'clip' either", line);
        Assert.DoesNotContain("what Live does name after it", line);
    }

    [Fact]
    public void ASlotThatAppearedLateIsNotCalledMissing()
    {
        var line = LiveUi.DescribeClipMiss(Lookup(LiveUi.ClipOutcome.Found, 120, 120), "clip");

        Assert.Contains("found-on-reread", line);
        Assert.DoesNotContain("outcome=absent", line);
    }

    /// <summary>
    /// The fifth cause is the one that cannot borrow the others' sentence. Case A on 2026-11-22
    /// reached <see cref="LiveUi.LookupFromElement"/> with a slot in hand, so no second walk ran -
    /// and printing "N elements read, none named like a slot" or the neighbour list there would
    /// report a search this path does not perform. A cached element that now carries another clip's
    /// label, or reports no rectangle at all, is said to be stale, and nothing more is claimed.
    /// </summary>
    [Fact]
    public void AStaleSlotIsNotReportedAsAWalkThatFoundNothing()
    {
        var stale = LiveUi.DescribeClipMiss(Lookup(LiveUi.ClipOutcome.SlotStale, 120, 120), "clip");
        var absent = LiveUi.DescribeClipMiss(Lookup(LiveUi.ClipOutcome.Absent, 120, 120), "clip");

        Assert.Contains("outcome=slot-stale", stale);
        Assert.DoesNotContain("was not found through UI Automation", stale);
        Assert.DoesNotContain("elements read", stale);
        Assert.DoesNotContain("nothing in the tree contains", stale);
        Assert.Contains(Title, stale);
        Assert.Contains("0x1234", stale);
        Assert.NotEqual(absent, stale);
    }

    /// <summary>
    /// The wording above is only half the promise: what keeps it true is that the lookup with a slot
    /// in hand never claims a cause that needs a walk. This is the assertion that breaks if either
    /// staleness arm is put back to <c>Absent</c> or <c>TreeUnreadable</c>, which is what the first
    /// version of the fix did - and case A then logged "81 elements read" about a tree it had not read.
    /// </summary>
    [Fact]
    public void TheElementInHandNeverBorrowsACauseThatNeedsAWalk()
    {
        var start = UiSource().IndexOf("ClipLookup LookupFromElement(", StringComparison.Ordinal);
        Assert.True(start >= 0, "LookupFromElement is not in LiveUi any more");
        var next = UiSource().IndexOf("\n    /// <summary>", start + 1, StringComparison.Ordinal);
        var body = next < 0 ? UiSource()[start..] : UiSource()[start..next];

        Assert.Equal(2, CountOf(body, "ClipOutcome.SlotStale"));
        Assert.DoesNotContain("ClipOutcome.Absent", body);
        Assert.DoesNotContain("ClipOutcome.TreeUnreadable", body);
    }

    private static int CountOf(string text, string needle)
    {
        var n = 0;
        for (var i = text.IndexOf(needle, StringComparison.Ordinal); i >= 0;
                 i = text.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
            n++;
        return n;
    }

    private static string UiSource()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null &&
               !File.Exists(Path.Combine(dir.FullName, "src", "StemForge.Core", "Live", "Automation", "LiveUi.cs")))
            dir = dir.Parent;

        var path = Path.Combine(dir?.FullName ?? throw new FileNotFoundException(
            "no source tree above " + AppContext.BaseDirectory),
            "src", "StemForge.Core", "Live", "Automation", "LiveUi.cs");
        Assert.True(File.Exists(path), "the cause claim needs " + path);
        return File.ReadAllText(path);
    }

    /// <summary>
    /// The only lookup that can be exercised without a desktop: a null handle is answered by the
    /// wrapper itself, so nothing here touches UI Automation or clicks anything.
    /// </summary>
    [Fact]
    public void AWindowWithNoAutomationRootIsNotReportedAsAnEmptySession()
    {
        var lookup = LiveUi.LookupClipSlot(IntPtr.Zero, "clip");

        Assert.Equal(LiveUi.ClipOutcome.RootMissing, lookup.Outcome);
        Assert.Null(lookup.Slot);
        Assert.Contains("root-missing", LiveUi.DescribeClipMiss(lookup, "clip"));
    }
}
