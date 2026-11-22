using System;
using System.IO;
using System.Linq;
using StemForge.Core.Live;
using StemForge.Core.Models;
using Xunit;

namespace StemForge.Tests;

/// <summary>
/// What the product says when Live is gone.
///
/// The rule the whole classifier exists for: a crash dump written for this pid is evidence that
/// Live faulted, and it outranks an exit code that looks tidy. On 2026-11-21 a Live that had really
/// faulted was described as having exited cleanly, because the Application Error event was missing -
/// while the dump for that exact pid, 9,700,398 bytes, was on disk the whole time.
/// </summary>
public sealed class LiveDeathsTests
{
    private const string Exe = "Ableton Live 12 Suite.exe";
    private const int Pid = 15476;

    private static readonly DateTime Launched = new(2026, 11, 21, 17, 14, 0, DateTimeKind.Utc);

    [Fact]
    public void ADumpForThisPidIsACrashEvenWhenTheExitCodeIsZero()
    {
        Assert.Equal(LiveDeaths.Kind.CrashedDuringSetup, LiveDeaths.Classify(LiveDeaths.Stage.SetLoad, 0, dumpFound: true));
        Assert.Equal(LiveDeaths.Kind.DiedMidRender, LiveDeaths.Classify(LiveDeaths.Stage.Rendering, 0, dumpFound: true));
        Assert.Equal(LiveDeaths.Kind.StartupDied, LiveDeaths.Classify(LiveDeaths.Stage.Startup, 0, dumpFound: true));
    }

    [Fact]
    public void AZeroExitCodeWithNoDumpBehindItIsAQuitAndSaysSo()
    {
        Assert.Equal(LiveDeaths.Kind.ExitedCleanly, LiveDeaths.Classify(LiveDeaths.Stage.Rendering, 0, dumpFound: false));
    }

    /// <summary>
    /// The absence of a code is not evidence of a clean close. Saying "exited cleanly" here would be
    /// the mistake this classifier replaced.
    /// </summary>
    [Fact]
    public void AnUnreadableExitCodeIsNeverReportedAsClean()
    {
        Assert.Equal(LiveDeaths.Kind.DiedMidRender, LiveDeaths.Classify(LiveDeaths.Stage.Rendering, null, dumpFound: false));
        Assert.DoesNotContain("quit", LiveDeaths.Describe(
            LiveDeaths.Kind.DiedMidRender, LiveDeaths.Stage.Rendering, null, dump: null));
    }

    [Fact]
    public void AFaultedCodeWithoutADumpIsStillTheStagesFault()
    {
        Assert.Equal(LiveDeaths.Kind.DiedMidRender, LiveDeaths.Classify(LiveDeaths.Stage.Rendering, -1073741819, dumpFound: false));
        Assert.Equal(LiveDeaths.Kind.CrashedDuringSetup, LiveDeaths.Classify(LiveDeaths.Stage.SetLoad, 1, dumpFound: false));
    }

    [Fact]
    public void ADeathBeforeTheFirstWindowIsAStartupFailureAndAnyLaterOneIsACrash()
    {
        Assert.Equal(ErrorKind.LiveStartupFailed,
            LiveDeaths.Judge(LiveDeaths.Stage.Startup, -1073741819, dump: null).Error);
        Assert.Equal(ErrorKind.LiveCrashed,
            LiveDeaths.Judge(LiveDeaths.Stage.SetLoad, -1073741819, dump: null).Error);
        Assert.Equal(ErrorKind.LiveCrashed,
            LiveDeaths.Judge(LiveDeaths.Stage.Rendering, -1073741819, dump: null).Error);
    }

    [Fact]
    public void TheExitCodeIsGivenInHexAndInDecimal()
    {
        var sentence = LiveDeaths.Describe(
            LiveDeaths.Kind.DiedMidRender, LiveDeaths.Stage.Rendering, -1073741819, dump: null);

        Assert.Contains("0xC0000005", sentence);
        Assert.Contains("(-1073741819)", sentence);
    }

    [Fact]
    public void ACodeThatCouldNotBeReadIsNamedAsUnavailableRatherThanAssumed()
    {
        Assert.Contains("exit code unavailable",
            LiveDeaths.Describe(LiveDeaths.Kind.StartupDied, LiveDeaths.Stage.Startup, null, dump: null));
    }

    /// <summary>
    /// The falsifier for the published claim: the real 2026-11-21 death, reported from the evidence
    /// that actually exists on disk. It must name the dump and must not say nothing faulted.
    /// </summary>
    [Fact]
    public void TheMeasuredDeathIsReportedAsACrashThatNamesTheDump()
    {
        var dump = new LiveDeaths.CrashDump(
            $"Ableton Live 12 Suite.exe.{Pid}.dmp", 9_700_398, new DateTime(2026, 11, 21, 17, 14, 33, DateTimeKind.Utc));

        var verdict = LiveDeaths.Judge(LiveDeaths.Stage.Rendering, exitCode: 0, dump);

        Assert.Equal(LiveDeaths.Kind.DiedMidRender, verdict.Kind);
        Assert.Contains("crashed mid-separation", verdict.Sentence);
        Assert.Contains("9,700,398 bytes", verdict.Sentence);
        Assert.DoesNotContain("Nothing faulted", verdict.Sentence);
    }

    [Fact]
    public void WhenNoDumpExistsTheReportSaysSoAndWhereItLooked()
    {
        var sentence = LiveDeaths.Describe(
            LiveDeaths.Kind.ExitedCleanly, LiveDeaths.Stage.Rendering, 0, dump: null);

        Assert.Contains("no crash dump for this pid", sentence);
        Assert.Contains("%LOCALAPPDATA%\\CrashDumps", sentence);
    }

    public sealed class Witness : IDisposable
    {
        private readonly string _folder = Path.Combine(
            Path.GetTempPath(), "StemForge.Tests.Witness", Guid.NewGuid().ToString("N"));

        public string Folder => _folder;

        public string Write(string fileName, long bytes, DateTime writtenUtc)
        {
            Directory.CreateDirectory(_folder);
            var path = Path.Combine(_folder, fileName);
            using (var fs = File.Create(path))
            {
                fs.SetLength(Math.Max(bytes, 1));
            }

            File.SetLastWriteTimeUtc(path, writtenUtc);
            return path;
        }

        public void Dispose()
        {
            try { if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true); }
            catch { /* best effort */ }
        }
    }

    [Fact]
    public void TheDumpForThisPidIsFound()
    {
        using var w = new Witness();
        w.Write($"{Exe}.{Pid}.dmp", 4096, Launched.AddMinutes(1));

        var dump = LiveCrashWitness.Find(w.Folder, Exe, Pid, Launched);

        Assert.NotNull(dump);
        Assert.Equal($"{Exe}.{Pid}.dmp", dump!.FileName);
        Assert.True(dump.Bytes > 0);
    }

    /// <summary>
    /// A witness has to be this process's. Matching on a prefix alone would hand pid 154 the dump of
    /// pid 15476, and an attributed crash that belongs to someone else is worse than no witness.
    /// </summary>
    [Fact]
    public void AnotherPidsDumpIsNotThisProcessesWitness()
    {
        using var w = new Witness();
        w.Write($"{Exe}.15476.dmp", 4096, Launched.AddMinutes(1));

        Assert.Null(LiveCrashWitness.Find(w.Folder, Exe, 154, Launched));
        Assert.Null(LiveCrashWitness.Find(w.Folder, Exe, 5476, Launched));
    }

    [Fact]
    public void ARepeatFaultFromTheSamePidCounts()
    {
        using var w = new Witness();
        w.Write($"{Exe}.{Pid}.1.dmp", 2048, Launched.AddMinutes(2));

        Assert.NotNull(LiveCrashWitness.Find(w.Folder, Exe, Pid, Launched));
    }

    /// <summary>A dump older than this Live's own start cannot be about it.</summary>
    [Fact]
    public void ADumpFromBeforeThisLaunchIsNotTheWitness()
    {
        using var w = new Witness();
        w.Write($"{Exe}.{Pid}.dmp", 4096, Launched.AddHours(-3));

        Assert.Null(LiveCrashWitness.Find(w.Folder, Exe, Pid, Launched));
    }

    [Fact]
    public void TheNewestFaultIsTheOneReported()
    {
        using var w = new Witness();
        w.Write($"{Exe}.{Pid}.dmp", 1024, Launched.AddMinutes(1));
        w.Write($"{Exe}.{Pid}.1.dmp", 2048, Launched.AddMinutes(5));

        var dump = LiveCrashWitness.Find(w.Folder, Exe, Pid, Launched);
        Assert.Equal($"{Exe}.{Pid}.1.dmp", dump!.FileName);
    }

    [Fact]
    public void WithNoStartRecordedTheAgeCannotBeJudgedButTheDumpStillCounts()
    {
        using var w = new Witness();
        w.Write($"{Exe}.{Pid}.dmp", 1024, Launched.AddHours(-3));

        Assert.NotNull(LiveCrashWitness.Find(w.Folder, Exe, Pid, startedUtc: null));
    }

    [Fact]
    public void AMissingOrUnreadableFolderIsReportedAsNoDumpNotAsAnError()
    {
        var missing = Path.Combine(Path.GetTempPath(), "StemForge.Tests.Witness", Guid.NewGuid().ToString("N"), "CrashDumps");
        Assert.Null(LiveCrashWitness.Find(missing, Exe, Pid, Launched));

        using var w = new Witness();
        Directory.CreateDirectory(w.Folder);
        Assert.Null(LiveCrashWitness.Find(w.Folder, Exe, Pid, Launched));
    }

    [Fact]
    public void OnlyDumpFilesAreConsidered()
    {
        using var w = new Witness();
        w.Write($"{Exe}.{Pid}.txt", 1024, Launched.AddMinutes(1));

        Assert.Null(LiveCrashWitness.Find(w.Folder, Exe, Pid, Launched));
    }
}
