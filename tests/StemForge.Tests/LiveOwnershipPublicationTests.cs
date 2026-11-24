using System.Text.Json;
using StemForge.Core.Live;
using StemForge.Core.Support;
using Xunit;

namespace StemForge.Tests;

/// <summary>
/// Where a provenance record's bytes land, and what an interrupted publication leaves behind.
///
/// Every ownership decision a cleanup makes is read out of this journal, so a publication that
/// damages the record already on disk is worse than one that never happened: <see
/// cref="LiveOwnershipJournal.Entries"/> counts a file that will not parse, <see
/// cref="LiveOwnershipJournal.Resolve"/> then answers <see cref="LiveOwnership.Unknown"/> for the
/// whole machine, and the Live this run started becomes a session nothing may touch for a reason no
/// operator can act on. The cases drive a real launched process and check what survived on disk,
/// because the claim under test is about a file rather than about a return value.
/// </summary>
public sealed class LiveOwnershipPublicationTests
{
    private const string LiveName = "Ableton Live 12 Suite";

    /// <summary>What a process killed between a truncate and a close leaves behind: a prefix, not JSON.</summary>
    private const string TornBytes = "{\"RunId\":\"";

    private static string EntryFor(int pid) =>
        Path.Combine(AppPaths.LiveRunsFolder, $"{LiveOwnershipJournal.CurrentRunId}-{pid}.json");

    [Fact]
    public void APublicationInterruptedMidWriteLeavesThePublishedProvenanceIntact()
    {
        using var workspace = new TempWorkspace();
        using var live = new FakeLiveProcess(LiveName);

        LiveOwnershipJournal.Record(live.Process, live.ExePath);
        var published = File.ReadAllText(EntryFor(live.Pid));

        // The interruption writes a torn record at whichever path this run was about to write at,
        // then dies there. The single variable is that path: written at the journal name, the
        // provenance already published is destroyed; written at a staged name, it cannot be reached.
        var refusal = Record.Exception(() => LiveOwnershipJournal.Record(
            live.Process, live.ExePath,
            path =>
            {
                File.WriteAllText(path, TornBytes);
                throw new IOException("the run died between the truncate and the close");
            }));

        Assert.NotNull(refusal);
        Assert.Contains("could not record that it started Ableton Live", refusal!.Message);
        Assert.Equal(published, File.ReadAllText(EntryFor(live.Pid)));
        Assert.Equal(LiveOwnership.ThisRun, LiveOwnershipJournal.Resolve(live.Pid));
    }

    [Fact]
    public void ATornStagedFileSittingBesideTheJournalIsNotReadAsAnEntry()
    {
        using var workspace = new TempWorkspace();
        using var live = new FakeLiveProcess(LiveName);

        LiveOwnershipJournal.Record(live.Process, live.ExePath);

        // A crash between staging and publishing leaves the staged file where the next run will find
        // it. It must be ignored rather than counted, because one stale prefix would otherwise refuse
        // every session on the machine forever. This one is green before staging exists and stays as
        // the rule that makes staging safe to add; the red above is the one that proves the ordering.
        File.WriteAllText(EntryFor(live.Pid) + ".tmp", TornBytes);

        var (records, unreadable) = LiveOwnershipJournal.Entries();
        Assert.Equal(0, unreadable);
        Assert.Single(records);
        Assert.Equal(LiveOwnership.ThisRun, LiveOwnershipJournal.Resolve(live.Pid));
    }

    [Fact]
    public void ASuccessfulPublicationLeavesOneEntryAndNoStagedFile()
    {
        using var workspace = new TempWorkspace();
        using var live = new FakeLiveProcess(LiveName);

        LiveOwnershipJournal.Record(live.Process, live.ExePath);
        LiveOwnershipJournal.Record(live.Process, live.ExePath);

        Assert.Single(Directory.GetFiles(AppPaths.LiveRunsFolder));
        Assert.Empty(Directory.GetFiles(AppPaths.LiveRunsFolder, "*.tmp"));
    }

    [Fact]
    public void APublicationWritesTheRecordTheJournalReadsBack()
    {
        using var workspace = new TempWorkspace();
        using var live = new FakeLiveProcess(LiveName);

        var record = LiveOwnershipJournal.Record(live.Process, live.ExePath);

        // The staged bytes have to become the same record: a move that published something else would
        // keep this suite green while ownership decided against the wrong process.
        var onDisk = JsonSerializer.Deserialize<LiveRunRecord>(File.ReadAllText(EntryFor(live.Pid)));
        Assert.Equal(record, onDisk);
        Assert.Equal(live.Pid, onDisk!.ProcessId);
        Assert.Equal(live.ExePath, onDisk.ExePath);
    }
}
