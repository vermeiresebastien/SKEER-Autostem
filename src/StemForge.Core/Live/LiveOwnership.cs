using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using StemForge.Core.Models;
using StemForge.Core.Support;

namespace StemForge.Core.Live;

/// <summary>
/// Who is entitled to drive a running Ableton Live, decided from what this machine wrote when that
/// process was started - never from the process name and never from the window title.
///
/// The name is the whole point: every Live on the machine matches <c>Ableton Live*</c>, so a sweep
/// that ends in a save keystroke and a close request treats "is running" as "is ours". Only
/// <see cref="ThisRun"/> may be taken over. Everything else refuses, including the cases where the
/// answer could not be worked out - refusing on missing provenance costs a run, assuming on missing
/// provenance costs somebody a set.
/// </summary>
public enum LiveOwnership
{
    /// <summary>Started by this run, and still provably the same process.</summary>
    ThisRun,

    /// <summary>Started by an earlier run of this product against the same data root, still running.</summary>
    ThisAppEarlier,

    /// <summary>Started by this product under a different data root: another agent's run.</summary>
    AnotherAgent,

    /// <summary>No provenance names it. The user's Live, or a stranger's - not ours to touch.</summary>
    UserOwned,

    /// <summary>
    /// Provenance exists but cannot be trusted: the pid is claimed but the start time disagrees (a
    /// recycled pid), the executable is not the one that was launched, the process identity cannot be
    /// read, more than one record claims the pid, or a record will not parse. Decides nothing; refuses.
    /// </summary>
    Unknown,
}

/// <summary>
/// Why a takeover stopped. <see cref="ErrorKind.LiveTakeoverRefused"/> stays the single kind a queue
/// knows, because an old queue row has to keep parsing; the reason is what stops four different
/// "no" answers from collapsing into one line nobody can act on.
/// </summary>
public enum TakeoverRefusalReason
{
    /// <summary>The session is not ours, and no keystroke was sent to it.</summary>
    UnownedSession,

    /// <summary>
    /// A run of this product owns it - a different run, or a different agent's root. Closed only by
    /// whoever opened it.
    /// </summary>
    OwnedByAnotherRun,

    /// <summary>
    /// The session is ours to take over, and its unsaved work could not be put on disk. This is the
    /// only refusal a live V4 leg counts as its own result.
    /// </summary>
    UnsavedWork,

    /// <summary>Process identity is missing, stale, duplicated or unreadable.</summary>
    InaccessibleIdentity,

    /// <summary>
    /// The session is ours, its work is safe, and it still would not go: neither the close request
    /// nor the bounded terminate ended it. Named separately because the operator's fix is a process
    /// that has to be dealt with by hand, not a set that has to be saved.
    /// </summary>
    SessionWouldNotClose,

    UnresolvedDialog,

    AmbiguousDialog,
}

public static class TakeoverRefusalReasons
{
    /// <summary>
    /// The stable code written to the queue, the log and the CLI line: lower-case hyphenated, because
    /// it is meant to be grepped out of a run log by whoever is debugging the leg.
    /// </summary>
    public static string Code(this TakeoverRefusalReason reason) => reason switch
    {
        TakeoverRefusalReason.UnownedSession => "unowned-session",
        TakeoverRefusalReason.OwnedByAnotherRun => "owned-by-another-run",
        TakeoverRefusalReason.UnsavedWork => "unsaved-work",
        TakeoverRefusalReason.InaccessibleIdentity => "inaccessible-identity",
        TakeoverRefusalReason.SessionWouldNotClose => "session-would-not-close",
        TakeoverRefusalReason.UnresolvedDialog => "unresolved-dialog",
        TakeoverRefusalReason.AmbiguousDialog => "ambiguous-dialog",
        _ => "unknown-refusal",
    };

    public static string Guidance(this TakeoverRefusalReason reason) => reason switch
    {
        TakeoverRefusalReason.UnownedSession =>
            "Close Ableton Live yourself, then start the run again.",
        TakeoverRefusalReason.OwnedByAnotherRun =>
            "Another autoSTEM run or agent owns that Live; let it finish or close it.",
        TakeoverRefusalReason.UnsavedWork =>
            "Save the set in Live, then start the run again.",
        TakeoverRefusalReason.InaccessibleIdentity =>
            "Restart Live so its provenance is recorded by the run that drives it.",
        TakeoverRefusalReason.SessionWouldNotClose =>
            "Close that Live manually, then start the run again.",
        TakeoverRefusalReason.UnresolvedDialog =>
            "Answer or close the unresolved Live dialog, then start the run again.",
        TakeoverRefusalReason.AmbiguousDialog =>
            "Inspect the open Live dialogs, then start the run again.",
        _ => "Start the run again.",
    };

    /// <summary>
    /// The line the queue row shows for a takeover refusal, looked up from the code the queue stored.
    ///
    /// The sentences live here rather than in the view model for the reason
    /// <see cref="LiveRunCopy"/> gives: copy inside a WPF class is data nothing but a human can read,
    /// and "which of these four no answers did I get" is precisely the claim that has to stay true.
    /// The lookup goes through <see cref="Code"/> rather than a second list of strings, so a code and
    /// a sentence cannot drift apart.
    /// </summary>
    public static string RowSentenceForCode(string? code)
    {
        foreach (var reason in Enum.GetValues<TakeoverRefusalReason>())
            if (string.Equals(reason.Code(), code, StringComparison.Ordinal))
                return reason.RowSentence();

        // A code from a build this one does not know, or no code at all. The row still must not
        // invent a reason it was not given.
        return "Live was left as it is: your open sessions were not touched.";
    }

    private static string RowSentence(this TakeoverRefusalReason reason) => reason switch
    {
        TakeoverRefusalReason.UnownedSession =>
            "Ableton Live is open and this run did not start it. Nothing was touched; close it to run.",
        TakeoverRefusalReason.OwnedByAnotherRun =>
            "Another autoSTEM run owns that Ableton Live. Nothing was touched; let it finish.",
        TakeoverRefusalReason.UnsavedWork =>
            "Live has unsaved work that could not be saved. Nothing was closed; save the set to run.",
        TakeoverRefusalReason.InaccessibleIdentity =>
            "The Ableton Live that is open cannot be attributed to a run. Nothing was touched.",
        TakeoverRefusalReason.SessionWouldNotClose =>
            "Live would not close and was not forced. Nothing else was touched.",
        TakeoverRefusalReason.UnresolvedDialog =>
            "Live has an unresolved dialog and was not terminated. Nothing else was touched.",
        TakeoverRefusalReason.AmbiguousDialog =>
            "Live's dialog state could not be read safely and it was not terminated. Nothing else was touched.",
        _ => "Live was left as it is: your open sessions were not touched.",
    };

    /// <summary>Why a session with this ownership may not be touched.</summary>
    public static TakeoverRefusalReason ForOwnership(this LiveOwnership ownership) => ownership switch
    {
        LiveOwnership.UserOwned => TakeoverRefusalReason.UnownedSession,
        LiveOwnership.ThisAppEarlier => TakeoverRefusalReason.OwnedByAnotherRun,
        LiveOwnership.AnotherAgent => TakeoverRefusalReason.OwnedByAnotherRun,
        LiveOwnership.Unknown => TakeoverRefusalReason.InaccessibleIdentity,
        _ => TakeoverRefusalReason.UnsavedWork,
    };

    /// <summary>What the operator is told, per reason, with the reason kept.</summary>
    public static string RefusalFor(this LiveOwnership ownership, string description) => ownership switch
    {
        LiveOwnership.UserOwned =>
            $"{description} was left open untouched: this run did not start it, so it is not ours to save or close.",
        LiveOwnership.ThisAppEarlier =>
            $"{description} was left open untouched: an earlier autoSTEM run started it and that run owns it.",
        LiveOwnership.AnotherAgent =>
            $"{description} was left open untouched: another agent's autoSTEM run started it and owns it.",
        LiveOwnership.Unknown =>
            $"{description} was left open untouched: the provenance of that process cannot be trusted, so it cannot be treated as ours.",
        _ => $"{description} was left open untouched.",
    };
}

/// <summary>
/// One launch, written by the run that performed it.
///
/// The run id says who may retire it, the start time says which process it was - pids are recycled -
/// and the executable path says the process still is that binary. The data root says which install
/// of this product wrote it, which is what tells a second agent's Live from our own earlier one.
/// </summary>
public sealed record LiveRunRecord(
    string RunId,
    int ProcessId,
    long StartedUtcTicks,
    string ExePath,
    string DataRoot,
    string WrittenUtc);

/// <summary>
/// Per-run provenance for every Ableton Live this machine started, one file per launch under
/// <see cref="AppPaths.LiveRunsFolder"/>.
///
/// The model this replaces was a single mutable file, and it lost provenance in two ways that both
/// ended with a keystroke in somebody else's window: a second launch overwrote the first run's
/// record, so the first Live became unattributable while it was still running; and the record was
/// cleared as soon as a working set had loaded, so the session this run was still driving answered
/// "not ours" to every later question about it. One file named by the launching run and its pid
/// cannot do either, and a run only ever deletes its own entries.
/// </summary>
public static class LiveOwnershipJournal
{
    /// <summary>Identity of this process, fixed at first use and shared by every entry it writes.</summary>
    public static string CurrentRunId { get; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// Whether a running process is a Live this product can attribute. The name check is not how
    /// ownership is decided - it is how a record that describes something that is no longer the
    /// process it claims stops describing anything.
    /// </summary>
    public static bool LooksLikeLive(Process process)
    {
        try
        {
            return process.ProcessName.StartsWith("Ableton Live", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Record that <see cref="CurrentRunId"/> started <paramref name="process"/>.
    ///
    /// A launch whose provenance could not be published stops the run, because provenance is the
    /// only thing that makes a Live safe to drive. Returning null here and letting the run continue
    /// was the old contract, and what it actually produced was a run typing into a session its own
    /// model had just called somebody else's, a cleanup that then refused to close the Live this run
    /// had started, and an operator told that this run had not started it - a claim about an absence
    /// the failed write itself caused. Refusing at the launch costs one job; assuming one leaks an
    /// unattributable Live per job, and no later run can account for any of them.
    ///
    /// The bytes are staged at <c>{entry}.tmp</c> and moved onto the journal name rather than
    /// written at it: an interrupted write at the final name destroys the provenance already
    /// published there, and one unreadable record makes every Live on the machine
    /// unattributable. A staged file sits outside the reader's glob, so the worst an
    /// interrupted publication can leave is a stale file the next publication overwrites.
    /// LiveOwnershipPublicationTests interrupts publication to prove which path was aimed at.
    ///
    /// <param name="publicationPoint">Called with the path these bytes are about to be written at, before any of
    /// them is written; throwing from it aborts publication the way a process killed at
    /// that instant would. The shipped callers pass nothing.</param>
    ///
    /// <exception cref="LiveAutomationException">
    /// The entry could not be written, so the process this run launched is not attributable to it.
    /// Raised as <see cref="ErrorKind.LiveStartupFailed"/> - the launch happened but is unusable, and
    /// the batch pauses on it because the next job hits the same unwriteable journal.
    /// </exception>
    /// </summary>
    public static LiveRunRecord Record(Process process, string exePath, Action<string>? publicationPoint = null)
    {
        LiveRunRecord record;
        try
        {
            record = new LiveRunRecord(
                CurrentRunId,
                process.Id,
                process.StartTime.ToUniversalTime().Ticks,
                exePath,
                AppPaths.Root,
                DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        }
        catch (Exception ex)
        {
            // An identity this run cannot read is an identity it cannot publish, and the start time
            // is the field that makes a recycled pid fail instead of inheriting a claim.
            throw CannotAttribute(process, ex, "the identity of the process it launched could not be read");
        }

        try
        {
            Directory.CreateDirectory(AppPaths.LiveRunsFolder);
            var entry = PathFor(record);
            var staged = entry + ".tmp";
            publicationPoint?.Invoke(staged);
            File.WriteAllText(staged, JsonSerializer.Serialize(record));
            File.Move(staged, entry, overwrite: true);
            return record;
        }
        catch (Exception ex)
        {
            throw CannotAttribute(
                process, ex, $"the provenance folder {AppPaths.LiveRunsFolder} did not accept the write");
        }
    }

    private static LiveAutomationException CannotAttribute(Process process, Exception cause, string what) =>
        new(ErrorKind.LiveStartupFailed,
            $"autoSTEM could not record that it started Ableton Live (pid {process.Id}), so it cannot " +
            $"treat that session as its own and will not touch it: {what} " +
            $"({cause.GetType().Name}: {cause.Message}).");

    private static string PathFor(LiveRunRecord record) =>
        Path.Combine(AppPaths.LiveRunsFolder, $"{record.RunId}-{record.ProcessId}.json");

    /// <summary>
    /// Drop every entry this run wrote, with no check that the processes they name have stopped.
    /// That is what makes it unsafe as cleanup: an entry deleted here while its Live is still
    /// running leaves that session unattributable, and <see cref="Resolve"/> then answers
    /// `UserOwned` for a process this run did start. <see cref="Prune"/> is the form a caller
    /// wants, because it deletes only entries whose process is gone. No product path calls this;
    /// it stays for a caller that is finished with provenance it has already retired by other means.
    /// </summary>
    public static void Retire() => Retire(CurrentRunId);

    public static void Retire(string runId)
    {
        try
        {
            foreach (var file in Directory.GetFiles(AppPaths.LiveRunsFolder, $"{runId}-*.json"))
                File.Delete(file);
        }
        catch
        {
            // An entry whose process has exited never matches a running pid. Leaving it is inert.
        }
    }

    /// <summary>
    /// Delete this run's entries for processes that are no longer running, and the single-file
    /// record an older build wrote. Only ever touches this run's own files and the retired path:
    /// a concurrent run's live entry describes a running process and is left alone.
    /// </summary>
    public static void Prune()
    {
        var (records, _) = Entries();

        foreach (var record in records)
        {
            if (record.RunId != CurrentRunId) continue;
            if (IsLive(record)) continue;

            try
            {
                File.Delete(PathFor(record));
            }
            catch
            {
                // Best effort; an inert entry still resolves the same way.
            }
        }

        try
        {
            if (File.Exists(AppPaths.LegacyLiveLaunchRecordFile))
                File.Delete(AppPaths.LegacyLiveLaunchRecordFile);
        }
        catch
        {
            // Nobody reads it any more. Failing to delete it cannot fail a run.
        }
    }

    /// <summary>Every entry, with the ones that will not parse counted rather than dropped.</summary>
    public static (IReadOnlyList<LiveRunRecord> Records, int Unreadable) Entries()
    {
        var all = new List<LiveRunRecord>();
        var unreadable = 0;

        try
        {
            if (!Directory.Exists(AppPaths.LiveRunsFolder)) return (all, 0);

            foreach (var file in Directory.GetFiles(AppPaths.LiveRunsFolder, "*.json"))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<LiveRunRecord>(File.ReadAllText(file));
                    if (parsed is null || string.IsNullOrEmpty(parsed.RunId) || parsed.ProcessId <= 0) unreadable++;
                    else all.Add(parsed);
                }
                catch
                {
                    unreadable++;
                }
            }
        }
        catch
        {
            // The folder could not be listed. That is not "no provenance", it is provenance we
            // cannot read, and the difference decides whether a Live may be touched.
            unreadable++;
        }

        return (all, unreadable);
    }

    /// <summary>
    /// Whether the record still describes the running process it names: same pid, same start time,
    /// same executable, still a Live. This is the check a recycled pid has to pass.
    /// </summary>
    public static bool IsLive(LiveRunRecord record)
    {
        try
        {
            using var process = Process.GetProcessById(record.ProcessId);
            if (process.HasExited) return false;
            if (!LooksLikeLive(process)) return false;
            if (process.StartTime.ToUniversalTime().Ticks != record.StartedUtcTicks) return false;
            return SameExecutable(process, record.ExePath);
        }
        catch
        {
            return false;
        }
    }

    private static bool SameExecutable(Process process, string recordedPath)
    {
        if (string.IsNullOrWhiteSpace(recordedPath)) return false;

        string actual;
        try
        {
            actual = process.MainModule?.FileName ?? string.Empty;
        }
        catch
        {
            // Identity we cannot read is identity we cannot confirm. §3: refusing is the answer.
            return false;
        }

        if (string.IsNullOrWhiteSpace(actual)) return false;

        return string.Equals(
            Path.GetFullPath(actual).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(recordedPath).TrimEnd(Path.DirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Who owns the running process <paramref name="processId"/>. Pid alone is never enough, and
    /// anything that is not a single, matching, readable record naming this product's own launch
    /// resolves to a refusal.
    /// </summary>
    public static LiveOwnership Resolve(int processId)
    {
        var (records, unreadable) = Entries();
        if (unreadable > 0) return LiveOwnership.Unknown;

        var claims = records.Where(r => r.ProcessId == processId).ToList();

        // No record names this pid. It may still be the process we started if the write failed, which
        // is provenance we do not have - so it is the same answer as any other unowned Live.
        if (claims.Count == 0)
        {
            try
            {
                using var proc = Process.GetProcessById(processId);
                return proc.HasExited ? LiveOwnership.Unknown : LiveOwnership.UserOwned;
            }
            catch
            {
                return LiveOwnership.Unknown;
            }
        }

        if (claims.Count > 1) return LiveOwnership.Unknown;

        var claim = claims[0];
        if (!IsLive(claim)) return LiveOwnership.Unknown;

        if (claim.RunId == CurrentRunId) return LiveOwnership.ThisRun;
        if (string.Equals(claim.DataRoot, AppPaths.Root, StringComparison.OrdinalIgnoreCase))
            return LiveOwnership.ThisAppEarlier;
        return LiveOwnership.AnotherAgent;
    }
}
