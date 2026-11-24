using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using StemForge.Core.Logging;
using StemForge.Core.Live;
using StemForge.Core.Live.Automation;
using Xunit;

namespace StemForge.Tests;

/// <summary>
/// Whether a run is allowed to conclude that no Ableton Live is open.
///
/// The census used to be a list, and a list answers that question the same way whether Live is
/// really not running, whether <c>Process.GetProcesses()</c> threw, or whether a process in the
/// snapshot refused to name itself. Both failures were swallowed into an empty list, which is the
/// answer that authorises work: <see cref="LiveSessionTakeover.CloseAllAsync"/> reported a clean
/// sweep of zero sessions and the launcher started a Live on top of a desk it had not actually
/// looked at. That is the same harm the ownership gate exists to prevent, arriving not from a wrong
/// judgement about a session but from no judgement being possible at all.
///
/// So the census now carries its own completeness, and the rule these cases hold is a single one:
/// an empty list is only evidence of absence when the census says it saw everything.
/// </summary>
public sealed class LiveProcessCensusTests
{
    private static RunLog Log() =>
        new(Path.Combine(Path.GetTempPath(), $"autostem-census-{Guid.NewGuid():N}.log"));

    /// <summary>A census that named nothing it could not rule out: one unnameable, still-running process.</summary>
    private static LiveProcessCensus Blind(int unnameablePid) =>
        new(Array.Empty<Process>(), new[] { unnameablePid }, null);

    [Fact]
    public void ACensusThatCouldNotNameAProcessIsNotComplete()
    {
        // The inner catch used to drop the process and carry on. Dropping it is only safe when it
        // has exited; while it is running its name is the only thing that says whether it is Live.
        Assert.False(Blind(4321).Complete);
        Assert.Equal(new[] { 4321 }, Blind(4321).UnreadablePids);
    }

    [Fact]
    public void ACensusWhoseSnapshotFailedIsNotComplete()
    {
        // The outer catch used to return an empty list, which is what a desk with no Live on it
        // returns too. A failed look is not an observation of absence.
        var census = LiveProcessCensus.Failed("InvalidOperationException: Access is denied");

        Assert.False(census.Complete);
        Assert.Empty(census.Sessions);
        Assert.Equal("InvalidOperationException: Access is denied", census.Error);
    }

    [Fact]
    public void ACensusThatSawAnEmptyTableIsComplete()
    {
        // Without this case the two rules above are satisfied by a census that is never complete,
        // and the sweep below never returns a count again.
        var census = new LiveProcessCensus(Array.Empty<Process>(), Array.Empty<int>(), null);

        Assert.True(census.Complete);
        Assert.Empty(census.Sessions);
    }

    [Fact]
    public async Task AnIncompleteCensusIsNotReportedAsACleanSweep()
    {
        var refusal = await Assert.ThrowsAsync<LiveTakeoverRefusedException>(
            () => LiveSessionTakeover.CloseAllAsync(Log(), census: Blind(4321)));

        Assert.Equal(TakeoverRefusalReason.InaccessibleIdentity, refusal.Reason);
        Assert.Equal("inaccessible-identity", refusal.ReasonCode);

        // The message is the operator's whole answer, so it has to say which look failed.
        Assert.Contains("process table", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACompleteCensusThatFoundNothingIsStillACleanSweep()
    {
        var closed = await LiveSessionTakeover.CloseAllAsync(
            Log(), census: new LiveProcessCensus(Array.Empty<Process>(), Array.Empty<int>(), null));

        Assert.Equal(0, closed);
    }

    [Fact]
    public void TheSessionCensusCarriesTheBlindnessThrough()
    {
        // The app asks this one, and it used to read an empty list as "nothing is open, go ahead".
        var seen = LiveSessionTakeover.DetectCensus(Blind(4321));

        Assert.False(seen.Complete);
        Assert.Empty(seen.Sessions);
    }

    [Fact]
    public void TheCensusRefusalSaysWhatWasNotDoneAndWhatToCheck()
    {
        var text = LiveRunCopy.CensusRefusal("InvalidOperationException: Access is denied");

        Assert.Contains("process table", text, StringComparison.Ordinal);
        Assert.Contains("Nothing was saved, closed", text, StringComparison.Ordinal);
        Assert.Contains("did not start Live", text, StringComparison.Ordinal);
        Assert.Contains("Access is denied", text, StringComparison.Ordinal);
    }
}
