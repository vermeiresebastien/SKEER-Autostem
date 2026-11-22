using System.Diagnostics;
using System.Globalization;
using StemForge.Core.Models;

namespace StemForge.Core.Live;

/// <summary>
/// What it means when Live is gone.
///
/// Until now every one of these threw the same sentence, "Ableton Live exited unexpectedly", and
/// that sentence is a guess: it does not say which stage lost Live, whether Live faulted or quit,
/// or whether there is any evidence for either. The guess was publicly wrong once - a run whose
/// Live had genuinely faulted was described as having "exited cleanly" because no Application Error
/// event was found, while the crash dump for that exact pid was sitting in %LOCALAPPDATA%\CrashDumps.
///
/// So the kind is decided by evidence, in this order: a dump written for this pid outranks an exit
/// code, an exit code outranks its absence, and the stage says what was lost. Each part is reported
/// as what it is - a code that could not be read is said to be unavailable, not assumed to be zero.
/// </summary>
public static class LiveDeaths
{
    /// <summary>Where the run was when Live stopped being available.</summary>
    public enum Stage
    {
        /// <summary>Launching: Live had not shown a window yet.</summary>
        Startup,

        /// <summary>Live was open and the working set was loading.</summary>
        SetLoad,

        /// <summary>The separation had been pressed and the stems were being written.</summary>
        Rendering,
    }

    public enum Kind
    {
        /// <summary>Live died before it ever showed a window - this is a startup failure, not a crash of a session.</summary>
        StartupDied,

        /// <summary>Live faulted while the working set was loading.</summary>
        CrashedDuringSetup,

        /// <summary>Live faulted after the separation started, so some stems may already be on disk.</summary>
        DiedMidRender,

        /// <summary>Nothing marks this as a fault: Live closed the way a quit closes.</summary>
        ExitedCleanly,
    }

    /// <summary>
    /// The dump that Windows wrote when the process faulted, or null when there is none.
    /// <paramref name="FileName"/> is as Windows names it, extension included.
    /// </summary>
    public sealed record CrashDump(string FileName, long Bytes, DateTime WrittenUtc);

    /// <summary>
    /// A dump is only evidence about the process it names, so the pid is part of the file name and a
    /// dump older than this Live's own start cannot belong to it.
    /// </summary>
    public static Kind Classify(Stage stage, int? exitCode, bool dumpFound)
    {
        if (dumpFound)
            return Faulted(stage);

        // A zero code with no dump behind it is a quit. Anything else - a nonzero code, or no code
        // at all because the handle was already gone - is reported as a fault for that stage, since
        // a batch that loses Live mid-render is a fault from the batch's point of view whatever the
        // machine wrote down.
        if (exitCode == 0) return Kind.ExitedCleanly;

        return Faulted(stage);
    }

    private static Kind Faulted(Stage stage) => stage switch
    {
        Stage.Startup => Kind.StartupDied,
        Stage.SetLoad => Kind.CrashedDuringSetup,
        _ => Kind.DiedMidRender,
    };

    /// <summary>
    /// The whole report on one line: the stage, whether it faulted or quit, the exit code if there
    /// is one, and the dump if there is one. A person reading it knows what was lost and what to
    /// look at next without opening Event Viewer.
    /// </summary>
    public static string Describe(Kind kind, Stage stage, int? exitCode, CrashDump? dump)
    {
        var where = stage switch
        {
            Stage.Startup => "before it showed a window",
            Stage.SetLoad => "while the working set was loading",
            _ => "mid-separation",
        };

        var code = exitCode is null
            ? "exit code unavailable"
            : $"exit code {Hex(exitCode.Value)}";

        var witness = dump is null
            ? $"no crash dump for this pid in {LiveCrashWitness.FolderName}"
            : $"crash dump {dump.FileName} ({dump.Bytes.ToString("N0", CultureInfo.InvariantCulture)} bytes, {dump.WrittenUtc:yyyy-MM-dd HH:mm:ss} UTC)";

        return kind switch
        {
            Kind.ExitedCleanly =>
                $"Ableton Live quit itself ({code}, {witness}) {where}. Nothing faulted.",
            Kind.StartupDied =>
                $"Ableton Live died {where} ({code}, {witness}). Check that the version on this desk can start.",
            Kind.CrashedDuringSetup =>
                $"Ableton Live crashed {where} ({code}, {witness}).",
            _ =>
                $"Ableton Live crashed {where} ({code}, {witness}). Stems already on disk were left where they are.",
        };
    }

    /// <summary>What the run should do with a death: which kind it was, what to say, and which error to raise.</summary>
    public sealed record Verdict(Kind Kind, string Sentence, ErrorKind Error);

    /// <summary>
    /// The whole decision, given only what could be read from the machine. Keeping it separate from
    /// the reading is what lets the table below be tested without a Live process.
    /// </summary>
    public static Verdict Judge(Stage stage, int? exitCode, CrashDump? dump)
    {
        var kind = Classify(stage, exitCode, dump is not null);
        return new Verdict(
            kind,
            Describe(kind, stage, exitCode, dump),
            // A death before the first window is a startup failure, and the two members already in
            // JobStatus.ErrorKind cover both halves; no new member is needed to say which stage.
            stage == Stage.Startup ? ErrorKind.LiveStartupFailed : ErrorKind.LiveCrashed);
    }

    /// <summary>An NTSTATUS-shaped code reads better in hex; the decimal is kept because that is what a search expects.</summary>
    public static string Hex(int code) =>
        $"0x{unchecked((uint)code).ToString("X8", CultureInfo.InvariantCulture)} ({code})";

    /// <summary>
    /// The exit code if it can still be read. The handle may already be closed by the time the
    /// watchdog notices, and a watchdog that throws while reporting a death is worse than one that
    /// reports the death without a code.
    /// </summary>
    public static int? TryReadExitCode(Process process)
    {
        try
        {
            return process.HasExited ? process.ExitCode : null;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// Windows writes a user-mode crash dump per faulting process, and it does so whether or not the
/// Application Error event (id 1000) is reported. On this desk a Live fault produced a 9.7 MB dump
/// and no event at all, which is why the dump - not the event log - is the witness this product cites.
/// </summary>
public static class LiveCrashWitness
{
    /// <summary>How the folder is named in a report, so the sentence never carries a user profile path.</summary>
    public const string FolderName = @"%LOCALAPPDATA%\CrashDumps";

    /// <summary>The machine folder Windows uses. Read-only; nothing here writes into it.</summary>
    public static string RealFolder =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CrashDumps");

    /// <summary>
    /// The dump Windows wrote for <paramref name="processId"/>, or null when there is none.
    ///
    /// <paramref name="startedUtc"/> is this Live's own start; a dump older than it belongs to an
    /// earlier process that happened to reuse the name, so it is not evidence about this death.
    /// A null <paramref name="startedUtc"/> means the start could not be read, and then the newest
    /// match is reported as found but the caller is told nothing about its age.
    /// </summary>
    public static LiveDeaths.CrashDump? Find(
        string folder,
        string exeFileName,
        int processId,
        DateTime? startedUtc)
    {
        // Windows names these "<exe>.<pid>.dmp", adding a number before the extension when the same
        // pid faults twice. The pid is taken apart rather than prefix-matched: a substring test for
        // 154 would also claim the dump of 15476, and an attributed witness has to be this process's.
        var stem = $"{exeFileName}.";

        try
        {
            if (!Directory.Exists(folder)) return null;

            LiveDeaths.CrashDump? newest = null;
            foreach (var path in Directory.EnumerateFiles(folder, "*.dmp"))
            {
                var name = Path.GetFileName(path);
                if (!name.StartsWith(stem, StringComparison.OrdinalIgnoreCase)) continue;
                if (!int.TryParse(name[stem.Length..].Split('.')[0], out var dumpedPid) ||
                    dumpedPid != processId) continue;

                var info = new FileInfo(path);
                if (startedUtc is { } start && info.LastWriteTimeUtc < start) continue;
                if (newest is null || info.LastWriteTimeUtc > newest.WrittenUtc)
                    newest = new LiveDeaths.CrashDump(name, info.Length, info.LastWriteTimeUtc);
            }

            return newest;
        }
        catch
        {
            // A witness this product cannot read is not a witness. The death is still reported,
            // and the report says no dump was found rather than pretending the folder was empty.
            return null;
        }
    }

    /// <summary>Find, but against the machine's own CrashDumps folder with the exe path broken apart.</summary>
    public static LiveDeaths.CrashDump? FindFor(string exePath, int processId, DateTime? startedUtc)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return null;
        return Find(RealFolder, Path.GetFileName(exePath), processId, startedUtc);
    }
}
