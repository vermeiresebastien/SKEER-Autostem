using System;
using StemForge.Core.Live.Automation;
using Xunit;

namespace StemForge.Tests;

/// <summary>
/// Four refusals are one fact, not four.
///
/// The 15:48 run on 2026-11-21 printed the same covered-point refusal against the same window four
/// times across the retry loop and then threw. Each line read like the whole story and none of them
/// said they were the same story, which is the part that decides whether to move a window or restart
/// Live. The audit is only a count; it decides nothing and sends no input.
/// </summary>
public class InputAuditTests
{
    private static InjectionResult Refused(string reason, string detail) =>
        new(InjectionOutcome.Refused, reason, detail);

    private static InjectionResult Injected(string purpose) =>
        new(InjectionOutcome.Injected, "injected", purpose);

    [Fact]
    public void AJobThatWasNeverRefusedSaysNothing()
    {
        var audit = new InputAudit();

        audit.Record(Injected("selected the clip slot at 669,652"));

        Assert.Equal(0, audit.RefusedCount);
        Assert.Null(audit.Summary());
    }

    [Fact]
    public void TheSameRefusalRepeatedBecomesOneClauseWithItsTally()
    {
        var audit = new InputAudit();
        var detail = "the point 669,652 belongs to 'Skeer autoSTEM'";

        for (var i = 0; i < 4; i++)
        {
            audit.Record(Refused(GuardedInput.CoveredAtTheTargetPoint, detail));
        }

        Assert.Equal(4, audit.RefusedCount);
        var summary = audit.Summary()!;
        Assert.Contains("input refused 4 time(s) this separation", summary);
        Assert.Contains("covered-at-the-target-point x4", summary);
        Assert.Single(SummaryClauses(summary));
    }

    [Fact]
    public void DifferentRefusalsKeepTheirOwnClausesAndTheReasonCodesAreGreppable()
    {
        var audit = new InputAudit();
        audit.Record(Refused(GuardedInput.CoveredAtTheTargetPoint, "the point 1,2 belongs to 'X'"));
        audit.Record(Refused(GuardedInput.DesktopNotInteractive, "the desktop was locked"));
        audit.Record(Refused(GuardedInput.CoveredAtTheTargetPoint, "the point 1,2 belongs to 'X'"));

        var summary = audit.Summary()!;

        Assert.Contains("covered-at-the-target-point x2", summary);
        Assert.Contains("desktop-not-interactive x1", summary);
        Assert.Equal(2, SummaryClauses(summary).Length);
    }

    /// <summary>Most frequent first, so the thing to act on is the left-hand end of the line.</summary>
    [Fact]
    public void TheDominantRefusalComesFirst()
    {
        var audit = new InputAudit();
        audit.Record(Refused(GuardedInput.TargetWindowGone, "Live's window is gone"));
        audit.Record(Refused(GuardedInput.CoveredAtTheTargetPoint, "the point 1,2 belongs to 'X'"));
        audit.Record(Refused(GuardedInput.CoveredAtTheTargetPoint, "the point 1,2 belongs to 'X'"));

        var summary = audit.Summary()!;

        Assert.True(summary.IndexOf("covered-at-the-target-point", StringComparison.Ordinal)
                   < summary.IndexOf("target-window-gone", StringComparison.Ordinal));
    }

    /// <summary>
    /// A refusal that never reached GuardedInput - a UIA element whose click was declined - still has
    /// to be counted, or the summary quietly understates the job.
    /// </summary>
    [Fact]
    public void ARefusalFromOutsideTheInputDoorIsStillCounted()
    {
        var audit = new InputAudit();
        audit.Record("element-click-refused", "'clip, stopped, in track 1-Audio, scene 1' was found and not clickable");

        var summary = audit.Summary()!;

        Assert.Equal(1, audit.RefusedCount);
        Assert.Contains("element-click-refused x1", summary);
    }

    [Fact]
    public void ARunnerThatServesAQueueDoesNotMixTwoJobsCounts()
    {
        var audit = new InputAudit();
        audit.Record(Refused(GuardedInput.CoveredAtTheTargetPoint, "the point 1,2 belongs to 'X'"));
        audit.Reset();
        audit.Record(Refused(GuardedInput.DesktopNotInteractive, "the desktop was locked"));

        Assert.Equal(1, audit.RefusedCount);
        Assert.DoesNotContain("covered-at-the-target-point", audit.Summary());
    }

    private static string[] SummaryClauses(string summary) =>
        summary.Split("this separation: ")[1].Split("; ", StringSplitOptions.RemoveEmptyEntries);
}
