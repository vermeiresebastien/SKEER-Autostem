using StemForge.Core.Models;
using StemForge.Core.Orchestration;
using StemForge.Core.Queue;
using Xunit;

namespace StemForge.Tests;

public sealed class QueueServiceTests
{
    [Fact]
    public void AddingTheSameFileTwiceOnlyQueuesItOnce()
    {
        using var workspace = new TempWorkspace();
        var service = new QueueService(new QueueStore(workspace.Path("queue.json")));
        var file = workspace.CreateWav("track.wav");
        var destination = workspace.NewFolder("out");

        var first = service.AddPaths(new[] { file }, recursive: false, JobProfile.Default, destination);
        Assert.Equal(1, first.Added);
        Assert.Empty(first.Rejected);
        Assert.Equal(0, service.AddPaths(new[] { file }, recursive: false, JobProfile.Default, destination).Added);
        Assert.Single(service.Jobs);
    }

    /// <summary>
    /// A path that names nothing used to be dropped without a word, so <c>autostem run Missing.wav</c>
    /// looked like work that had been dealt with. It now comes back as a rejection carrying a
    /// sentence, and the call reports that it took nothing.
    /// </summary>
    [Fact]
    public void APathThatNamesNothingIsRejectedWithASentence()
    {
        using var workspace = new TempWorkspace();
        var service = new QueueService(new QueueStore(workspace.Path("queue.json")));
        var missing = workspace.Path("nope.wav");

        var addition = service.AddPaths(new[] { missing }, recursive: false, JobProfile.Default, workspace.NewFolder("out"));

        Assert.Equal(0, addition.Added);
        Assert.Equal(0, addition.AlreadyQueued);
        var rejection = Assert.Single(addition.Rejected);
        Assert.Equal(missing, rejection.Path);
        Assert.Contains("no such file or folder", rejection.Reason);
        Assert.True(addition.NothingToDo);
        Assert.False(addition.TookAnyInput);
        Assert.Empty(service.Jobs);
    }

    /// <summary>A rejected input is never counted as a job, even beside one that was taken.</summary>
    [Fact]
    public void ARejectedInputIsNotCountedAsQueuedWork()
    {
        using var workspace = new TempWorkspace();
        var service = new QueueService(new QueueStore(workspace.Path("queue.json")));
        var good = workspace.CreateWav("track.wav");
        var missing = workspace.Path("nope.wav");

        var addition = service.AddPaths(new[] { good, missing }, recursive: false, JobProfile.Default, workspace.NewFolder("out"));

        Assert.Equal(1, addition.Added);
        var rejection = Assert.Single(addition.Rejected);
        Assert.Equal(missing, rejection.Path);
        Assert.Single(service.Jobs);
        Assert.True(addition.TookAnyInput);
        Assert.False(addition.NothingToDo);
    }

    /// <summary>Everything refused means nothing to run; a caller must not proceed as if it had work.</summary>
    [Fact]
    public void ACallThatTakesNothingButRejectsSomethingSaysSo()
    {
        using var workspace = new TempWorkspace();
        var service = new QueueService(new QueueStore(workspace.Path("queue.json")));

        var addition = service.AddPaths(
            new[] { workspace.Path("a.wav"), workspace.Path("b.wav") },
            recursive: false, JobProfile.Default, workspace.NewFolder("out"));

        Assert.True(addition.NothingToDo);
        Assert.Equal(2, addition.Rejected.Count);
    }

    [Fact]
    public void FolderImportIsTopLevelOnlyUnlessRecursionIsRequested()
    {
        using var workspace = new TempWorkspace();
        var service = new QueueService(new QueueStore(workspace.Path("queue.json")));
        var folder = workspace.NewFolder("music");
        var nested = Path.Combine(folder, "nested");
        Directory.CreateDirectory(nested);

        workspace.CreateWav(Path.Combine("music", "a.wav"));
        workspace.CreateWav(Path.Combine("music", "nested", "b.wav"));
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "ignored");

        var destination = workspace.NewFolder("out");

        Assert.Equal(1, service.AddPaths(new[] { folder }, recursive: false, JobProfile.Default, destination).Added);

        var recursive = new QueueService(new QueueStore(workspace.Path("queue2.json")));
        Assert.Equal(2, recursive.AddPaths(new[] { folder }, recursive: true, JobProfile.Default, destination).Added);
    }

    [Fact]
    public void UnsupportedFilesAreNotQueuedByFolderImport()
    {
        using var workspace = new TempWorkspace();
        var service = new QueueService(new QueueStore(workspace.Path("queue.json")));
        var folder = workspace.NewFolder("music");
        File.WriteAllText(Path.Combine(folder, "readme.txt"), "not audio");

        var addition = service.AddPaths(new[] { folder }, recursive: true, JobProfile.Default, workspace.NewFolder("out"));

        Assert.Equal(0, addition.Added);
        // A folder that holds no audio was read successfully - it is not a refusal, and a caller
        // must not be told to go check the path.
        Assert.Empty(addition.Rejected);
        Assert.False(addition.NothingToDo);
    }

    [Fact]
    public void ClearCompletedKeepsUnfinishedWork()
    {
        using var workspace = new TempWorkspace();
        var store = new QueueStore(workspace.Path("queue.json"));
        var service = new QueueService(store);
        var destination = workspace.NewFolder("out");

        service.AddPaths(new[] { workspace.CreateWav("a.wav"), workspace.CreateWav("b.wav") }, false, JobProfile.Default, destination);
        service.Jobs[0].Status = JobStatus.Completed;
        service.Jobs[1].Status = JobStatus.Failed;

        Assert.Equal(1, service.ClearCompleted());
        Assert.Single(service.Jobs);
        Assert.Equal(JobStatus.Failed, service.Jobs[0].Status);
    }

    [Fact]
    public void RetryFailedReturnsJobsToTheQueue()
    {
        using var workspace = new TempWorkspace();
        var service = new QueueService(new QueueStore(workspace.Path("queue.json")));
        var destination = workspace.NewFolder("out");

        service.AddPaths(new[] { workspace.CreateWav("a.wav") }, false, JobProfile.Default, destination);
        service.Jobs[0].Fail(ErrorKind.LiveCrashed, "boom");

        Assert.Equal(1, service.RetryFailed());
        Assert.Equal(JobStatus.Pending, service.Jobs[0].Status);
        Assert.Null(service.Jobs[0].Error);
    }

    [Fact]
    public void FreezingSettingsReKeysJobsAndMergesDuplicates()
    {
        using var workspace = new TempWorkspace();
        var service = new QueueService(new QueueStore(workspace.Path("queue.json")));
        var destination = workspace.NewFolder("out");
        var file = workspace.CreateWav("track.wav");

        service.AddPaths(new[] { file }, false, new JobProfile(Stems.All, ProcessingMode.HighSpeed), destination);
        service.AddPaths(new[] { file }, false, new JobProfile(Stems.Drums, ProcessingMode.HighQuality), destination);
        Assert.Equal(2, service.Jobs.Count);

        // Pressing Run with one uniform profile collapses them into a single job.
        service.FreezeSettings(new JobProfile(Stems.All, ProcessingMode.HighSpeed), destination);

        Assert.Single(service.Jobs);
        Assert.Equal(Stems.All, service.Jobs[0].Stems);
        Assert.Equal(ProcessingMode.HighSpeed, service.Jobs[0].Mode);
    }

    /// <summary>
    /// The null half of <see cref="QueueService.FreezeSettings"/>: Run freezes the switches, and a job
    /// that was queued with a folder of its own - which is exactly what
    /// <c>autostem enqueue --dest DIR</c> produces, since that command no longer writes the app's
    /// default - keeps that folder. Before this, pressing Run relocated somebody's prepared batch to
    /// whatever the window happened to show, and the stems went somewhere nobody chose for them.
    /// </summary>
    [Fact]
    public void FreezingSettingsWithoutADestinationLeavesEachJobWhereItWasQueued()
    {
        using var workspace = new TempWorkspace();
        var service = new QueueService(new QueueStore(workspace.Path("queue.json")));
        var queuedTo = workspace.NewFolder("queued-to");
        var file = workspace.CreateWav("track.wav");

        service.AddPaths(new[] { file }, false, new JobProfile(Stems.Drums, ProcessingMode.HighQuality), queuedTo);

        service.FreezeSettings(new JobProfile(Stems.All, ProcessingMode.HighSpeed), destinationRoot: null);

        Assert.Equal(Stems.All, service.Jobs[0].Stems);
        Assert.Equal(ProcessingMode.HighSpeed, service.Jobs[0].Mode);
        Assert.Equal(queuedTo, service.Jobs[0].DestinationRoot);
    }

    /// <summary>
    /// ... and the explicit half, which is what the operator gets after saying "move them all here".
    /// Two jobs that then share a source, switches and destination are the same job, and one is dropped
    /// rather than writing the same stems to the same folder twice.
    /// </summary>
    [Fact]
    public void FreezingSettingsOntoAnExplicitDestinationRelocatesEveryUnfinishedJob()
    {
        using var workspace = new TempWorkspace();
        var service = new QueueService(new QueueStore(workspace.Path("queue.json")));
        var file = workspace.CreateWav("track.wav");
        var first = workspace.NewFolder("out-a");
        var second = workspace.NewFolder("out-b");
        var movedTo = workspace.NewFolder("out-c");

        service.AddPaths(new[] { file }, false, new JobProfile(Stems.All, ProcessingMode.HighSpeed), first);
        service.AddPaths(new[] { file }, false, new JobProfile(Stems.All, ProcessingMode.HighSpeed), second);
        Assert.Equal(2, service.Jobs.Count);

        service.FreezeSettings(new JobProfile(Stems.Vocals, ProcessingMode.HighQuality), movedTo);

        Assert.Single(service.Jobs);
        Assert.Equal(movedTo, service.Jobs[0].DestinationRoot);
        Assert.Equal(Stems.Vocals, service.Jobs[0].Stems);
    }

    /// <summary>
    /// The destination is part of a job's identity, so a switches-only freeze keeps a batch that spans
    /// two folders a two-folder batch. Nothing here is collapsed, because nothing became the same job.
    /// </summary>
    [Fact]
    public void FreezingSettingsWithoutADestinationKeepsTwoFoldersTwoJobs()
    {
        using var workspace = new TempWorkspace();
        var service = new QueueService(new QueueStore(workspace.Path("queue.json")));
        var file = workspace.CreateWav("track.wav");
        var first = workspace.NewFolder("out-a");
        var second = workspace.NewFolder("out-b");

        service.AddPaths(new[] { file }, false, new JobProfile(Stems.All, ProcessingMode.HighSpeed), first);
        service.AddPaths(new[] { file }, false, new JobProfile(Stems.All, ProcessingMode.HighSpeed), second);

        service.FreezeSettings(new JobProfile(Stems.Vocals, ProcessingMode.HighQuality), destinationRoot: null);

        Assert.Equal(2, service.Jobs.Count);
        Assert.Equal(new[] { first, second }, service.Jobs.Select(j => j.DestinationRoot));
    }

    [Fact]
    public void FreezingSettingsLeavesFinishedJobsAlone()
    {
        using var workspace = new TempWorkspace();
        var service = new QueueService(new QueueStore(workspace.Path("queue.json")));
        var destination = workspace.NewFolder("out");

        service.AddPaths(new[] { workspace.CreateWav("done.wav") }, false, new JobProfile(Stems.Drums, ProcessingMode.HighQuality), destination);
        var completed = service.Jobs[0];
        completed.Status = JobStatus.Completed;
        var idBefore = completed.Id;

        service.AddPaths(new[] { workspace.CreateWav("todo.wav") }, false, new JobProfile(Stems.Drums, ProcessingMode.HighQuality), destination);
        service.FreezeSettings(new JobProfile(Stems.All, ProcessingMode.HighSpeed), destination);

        var stillDone = service.Jobs.Single(j => j.Id == idBefore);
        Assert.Equal(Stems.Drums, stillDone.Stems);
        Assert.Equal(ProcessingMode.HighQuality, stillDone.Mode);
    }
}
