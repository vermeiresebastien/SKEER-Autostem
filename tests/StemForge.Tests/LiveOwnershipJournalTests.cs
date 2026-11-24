using System.Text.Json;
using StemForge.Core.Live;
using StemForge.Core.Models;
using StemForge.Core.Support;
using Xunit;

namespace StemForge.Tests;

/// <summary>
/// The provenance the ownership preflight is built on: one record per launch, naming the run that
/// launched it, the pid, the process start time and the executable.
///
/// What this replaced was a single mutable file. Its shape decided its two failures: a second launch
/// overwrote the first run's record, so the Live the first run had started became unattributable
/// while it was still running; and the record was cleared the moment a working set had loaded, so
/// the session this run was still driving answered "not ours". Both of those are asserted here as
/// properties of the journal, not as good manners - and the recycled-pid case is the one that has to
/// stay refused forever, because a pid is a number Windows hands out again.
/// </summary>
public sealed class LiveOwnershipJournalTests
{
    private const string LiveName = "Ableton Live 12 Suite";

    private static void WriteEntry(
        int pid, long startedUtcTicks, string exePath, string runId, string? dataRoot = null)
    {
        var record = new LiveRunRecord(
            runId, pid, startedUtcTicks, exePath, dataRoot ?? AppPaths.Root,
            DateTime.UtcNow.ToString("o"));

        Directory.CreateDirectory(AppPaths.LiveRunsFolder);
        File.WriteAllText(
            Path.Combine(AppPaths.LiveRunsFolder, $"{runId}-{pid}.json"), JsonSerializer.Serialize(record));
    }

    [Fact]
    public void ARecordNamesTheRunTheProcessAndTheExecutableThatWereLaunched()
    {
        using var workspace = new TempWorkspace();
        using var live = new FakeLiveProcess(LiveName);

        var record = LiveOwnershipJournal.Record(live.Process, live.ExePath);

        Assert.NotNull(record);
        Assert.Equal(LiveOwnershipJournal.CurrentRunId, record!.RunId);
        Assert.Equal(live.Pid, record.ProcessId);
        Assert.Equal(live.StartedUtcTicks, record.StartedUtcTicks);
        Assert.Equal(live.ExePath, record.ExePath);
        Assert.Equal(AppPaths.Root, record.DataRoot);
        Assert.Equal(LiveOwnership.ThisRun, LiveOwnershipJournal.Resolve(live.Pid));

        // Provenance lives in the isolated data root the run was given, never in the real one.
        Assert.StartsWith(workspace.Path(""), AppPaths.LiveRunsFolder);
    }

    [Fact]
    public void ANoRecordAtAllMeansTheLiveIsNotOursToTouch()
    {
        using var workspace = new TempWorkspace();
        using var live = new FakeLiveProcess(LiveName);

        Assert.Equal(LiveOwnership.UserOwned, LiveOwnershipJournal.Resolve(live.Pid));
        Assert.Equal(TakeoverRefusalReason.UnownedSession,
            LiveOwnershipJournal.Resolve(live.Pid).ForOwnership());
    }

    [Fact]
    public void AReusedPidNeverInheritsTheOwnershipOfTheProcessThatHeldItFirst()
    {
        using var workspace = new TempWorkspace();
        using var live = new FakeLiveProcess(LiveName);

        // Same pid, different process: the start time disagrees. This is the case that has to refuse
        // however the record is otherwise worded, because the number alone would say "ours".
        WriteEntry(live.Pid, live.StartedUtcTicks + 1, live.ExePath, LiveOwnershipJournal.CurrentRunId);

        Assert.Equal(LiveOwnership.Unknown, LiveOwnershipJournal.Resolve(live.Pid));
        Assert.Equal(TakeoverRefusalReason.InaccessibleIdentity,
            LiveOwnershipJournal.Resolve(live.Pid).ForOwnership());
    }

    [Fact]
    public void AProcessRunningSomethingOtherThanTheRecordedExecutableIsNotTheSessionWeLaunched()
    {
        using var workspace = new TempWorkspace();
        using var live = new FakeLiveProcess(LiveName);

        WriteEntry(live.Pid, live.StartedUtcTicks,
            @"C:\Program Files\Ableton\Live 12 Suite\Program\Ableton Live 12 Suite.exe",
            LiveOwnershipJournal.CurrentRunId);

        Assert.Equal(LiveOwnership.Unknown, LiveOwnershipJournal.Resolve(live.Pid));
    }

    [Fact]
    public void TwoRecordsClaimingOneProcessDecideNothing()
    {
        using var workspace = new TempWorkspace();
        using var live = new FakeLiveProcess(LiveName);

        WriteEntry(live.Pid, live.StartedUtcTicks, live.ExePath, "run-one");
        WriteEntry(live.Pid, live.StartedUtcTicks, live.ExePath, "run-two");

        Assert.Equal(LiveOwnership.Unknown, LiveOwnershipJournal.Resolve(live.Pid));
    }

    [Fact]
    public void AWrittenRecordStillInUseIsKeptEvenWhenTheJournalHasTwoRunsInIt()
    {
        using var workspace = new TempWorkspace();
        using var ours = new FakeLiveProcess(LiveName);
        using var theirs = new FakeLiveProcess(LiveName);

        // Two simultaneous agent runs: this one records its own Live, the other run recorded its own.
        LiveOwnershipJournal.Record(ours.Process, ours.ExePath);
        WriteEntry(theirs.Pid, theirs.StartedUtcTicks, theirs.ExePath, "another-run");

        Assert.True(LiveOwnershipJournal.Resolve(ours.Pid) == LiveOwnership.ThisRun,
            $"ours (pid {ours.Pid}, start {ours.StartedUtcTicks}, exe {ours.ExePath}) answered " +
            $"{LiveOwnershipJournal.Resolve(ours.Pid)}" +
            $"\n--- journal ({AppPaths.LiveRunsFolder}) ---\n{JournalDump()}");

        Assert.Equal(LiveOwnership.ThisAppEarlier, LiveOwnershipJournal.Resolve(theirs.Pid));

        // And neither record was written over: two launches, two files. The single-file model could
        // only ever hold one of them, which is how a concurrent run lost its own Live.
        Assert.Equal(2, Directory.GetFiles(AppPaths.LiveRunsFolder, "*.json").Length);
    }

    /// <summary>Every record file as the journal sees it, plus what the live process says back.</summary>
    private static string JournalDump()
    {
        var (records, unreadable) = LiveOwnershipJournal.Entries();
        var lines = records.Select(r =>
        {
            string proc;
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById(r.ProcessId);
                proc = $"alive, start {p.StartTime.ToUniversalTime().Ticks}, exe {p.MainModule?.FileName ?? "<none>"}";
            }
            catch (Exception ex)
            {
                proc = $"not readable: {ex.GetType().Name}: {ex.Message}";
            }

            return $"  {r.RunId}-{r.ProcessId}.json: run={r.RunId} pid={r.ProcessId} " +
                   $"ticks={r.StartedUtcTicks} exe={r.ExePath} root={r.DataRoot} -> {proc}";
        });

        return $"unreadable={unreadable}, current run={LiveOwnershipJournal.CurrentRunId}\n" +
               string.Join("\n", lines);
    }

    [Fact]
    public void ARecordFromADifferentDataRootIsAnotherAgentsLive()
    {
        using var workspace = new TempWorkspace();
        using var live = new FakeLiveProcess(LiveName);

        WriteEntry(live.Pid, live.StartedUtcTicks, live.ExePath, "other-root-run",
            dataRoot: @"D:\AnotherAgent\SkeerData");

        Assert.Equal(LiveOwnership.AnotherAgent, LiveOwnershipJournal.Resolve(live.Pid));
        Assert.Equal(TakeoverRefusalReason.OwnedByAnotherRun,
            LiveOwnershipJournal.Resolve(live.Pid).ForOwnership());
    }

    [Fact]
    public void ARecordThatWillNotParseCountsAsProvenanceWeCannotRead()
    {
        using var workspace = new TempWorkspace();
        using var live = new FakeLiveProcess(LiveName);

        LiveOwnershipJournal.Record(live.Process, live.ExePath);
        File.WriteAllText(Path.Combine(AppPaths.LiveRunsFolder, "broken.json"), "{ this is not json");

        var (records, unreadable) = LiveOwnershipJournal.Entries();
        Assert.Single(records);
        Assert.Equal(1, unreadable);
        Assert.Equal(LiveOwnership.Unknown, LiveOwnershipJournal.Resolve(live.Pid));
    }

    [Fact]
    public void ARecordForAProcessThatHasExitedIsNoLongerLive()
    {
        using var workspace = new TempWorkspace();
        using var live = new FakeLiveProcess(LiveName);

        LiveOwnershipJournal.Record(live.Process, live.ExePath);
        Assert.Equal(LiveOwnership.ThisRun, LiveOwnershipJournal.Resolve(live.Pid));

        live.Kill();

        Assert.Equal(LiveOwnership.Unknown, LiveOwnershipJournal.Resolve(live.Pid));
    }

    /// <summary>
    /// The clearing rule. Attribution is dropped when the process it names is gone, not when the set
    /// has loaded: a run that crashes mid-job leaves a Live open, and the record is what lets the
    /// next run say whose it was instead of closing it blind.
    /// </summary>
    [Fact]
    public void PruningDropsExitedProcessesAndKeepsTheOnesStillRunning()
    {
        using var workspace = new TempWorkspace();
        using var ours = new FakeLiveProcess(LiveName);
        using var gone = new FakeLiveProcess(LiveName);

        LiveOwnershipJournal.Record(ours.Process, ours.ExePath);
        LiveOwnershipJournal.Record(gone.Process, gone.ExePath);
        WriteEntry(99, 1, @"C:\Program Files\Ableton\Live.exe", "another-run");

        Directory.CreateDirectory(AppPaths.Root);
        File.WriteAllText(AppPaths.LegacyLiveLaunchRecordFile, "{\"ProcessId\":1}");
        gone.Kill();

        LiveOwnershipJournal.Prune();

        var files = Directory.GetFiles(AppPaths.LiveRunsFolder, "*.json");
        Assert.Contains(files, f => Path.GetFileName(f).StartsWith(LiveOwnershipJournal.CurrentRunId)
                                    && Path.GetFileName(f).EndsWith($"-{ours.Pid}.json"));
        Assert.DoesNotContain(files, f => Path.GetFileName(f).EndsWith($"-{gone.Pid}.json"));

        // Another run's entry is not ours to delete, and the retired single-file record is gone.
        Assert.Contains(files, f => Path.GetFileName(f).StartsWith("another-run"));
        Assert.False(File.Exists(AppPaths.LegacyLiveLaunchRecordFile));
    }

    [Fact]
    public void RetiringTakesAwayOnlyThisRunsEntries()
    {
        using var workspace = new TempWorkspace();
        using var live = new FakeLiveProcess(LiveName);

        LiveOwnershipJournal.Record(live.Process, live.ExePath);
        WriteEntry(live.Pid, live.StartedUtcTicks, live.ExePath, "another-run");

        LiveOwnershipJournal.Retire();

        // This run stopped claiming it. The other run's record is still there, and still says whose
        // Live this is - so the answer moves from "ours" to "theirs", never to "nobody's".
        Assert.Equal(LiveOwnership.ThisAppEarlier, LiveOwnershipJournal.Resolve(live.Pid));
    }

    [Fact]
    public void TheCurrentRunIdIsStableForTheProcessAndUniqueEnoughToNameAFile()
    {
        Assert.Equal(LiveOwnershipJournal.CurrentRunId, LiveOwnershipJournal.CurrentRunId);
        Assert.Equal(32, LiveOwnershipJournal.CurrentRunId.Length);
        Assert.DoesNotContain('-', LiveOwnershipJournal.CurrentRunId);
    }

    /// <summary>
    /// A launch that cannot be recorded has to stop the run, because "I started it" is the only
    /// thing that makes a Live safe to drive - and after a silent failure the run keeps typing into
    /// a session its own model has just decided belongs to somebody else.
    ///
    /// What was measured before this test existed: <c>Record</c> returned null, the runner dropped
    /// the value, the Live stayed drivable for the whole job, the run's own cleanup then refused to
    /// close it, and the operator was told this run had not started it. A record the journal cannot
    /// publish is not a launch that happened quietly; it is a launch nobody can account for, and the
    /// batch has to pause because the next job would leak a second one.
    /// </summary>
    [Fact]
    public void AFailedProvenanceWriteStopsTheRunInsteadOfLeavingItToDriveWhatItCannotName()
    {
        using var workspace = new TempWorkspace();
        Directory.CreateDirectory(AppPaths.Root);

        // The way a locked or replaced data-root subtree actually presents: the path the entries
        // live under exists as something that is not a directory, so nothing can be created in it.
        File.WriteAllText(AppPaths.LiveRunsFolder, "this is where the journal should be");

        using var live = new FakeLiveProcess(LiveName);

        var failure = Assert.ThrowsAny<Exception>(
            () => LiveOwnershipJournal.Record(live.Process, live.ExePath));

        // Internal to Core, so it is named rather than typed: making it public to suit the test
        // would widen the shipping API for a failure nothing outside the engine is allowed to see.
        Assert.Equal("LiveAutomationException", failure.GetType().Name);
        Assert.Equal(
            ErrorKind.LiveStartupFailed,
            // The kind is not decoration - it is what decides whether the batch pauses, so the
            // test pins it through the property rather than trusting a substring of the sentence.
            (ErrorKind)failure.GetType().GetProperty("Kind")!.GetValue(failure)!);
        Assert.Contains("record", failure.Message, StringComparison.OrdinalIgnoreCase);

        // Nothing was published, and the process this run launched is not attributable to it.
        Assert.Empty(LiveOwnershipJournal.Entries().Records);
        Assert.NotEqual(LiveOwnership.ThisRun, LiveOwnershipJournal.Resolve(live.Pid));
    }
}
