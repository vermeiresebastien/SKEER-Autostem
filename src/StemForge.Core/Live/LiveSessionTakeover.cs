using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using StemForge.Core.Live.Automation;
using StemForge.Core.Logging;
using StemForge.Core.Models;
using StemForge.Core.Support;

namespace StemForge.Core.Live;

/// <summary>An Ableton Live instance that is running right now.</summary>
/// <param name="Ownership">
/// Who started it, which is what decides whether anything may be sent to it.
/// <see cref="LiveSessionKind"/> describes what is open in the window; this describes whose process
/// it is, and the two are not the same question - a user can open their own set in an instance we
/// launched, and a Live we have no provenance for is not ours however its title reads.
/// </param>
public sealed record RunningLiveSession(
    int ProcessId,
    string Title,
    LiveSessionKind Kind,
    LiveOwnership Ownership = LiveOwnership.Unknown)
{
    /// <summary>Whether this run may save, close or terminate that session. Only its own launch.</summary>
    public bool MayTakeOver => Ownership == LiveOwnership.ThisRun;

    /// <summary>How the session is described to the user before anything is closed.</summary>
    public string Description => string.IsNullOrWhiteSpace(Title)
        ? $"a Live window that is still opening (pid {ProcessId})"
        : $"\"{Title}\" (pid {ProcessId})";

    /// <summary>How the session is described when nothing was touched, which is the refusal case.</summary>
    public string LeftAloneDescription => $"{Description}, {Ownership}";
}

/// <summary>
/// The Live sessions that are open, plus the part of the process table that could not be ruled out.
///
/// The app used to get a list here and read an empty one as consent to launch. Complete is what
/// separates "this desk has no Live on it" from "this desk could not be read", and only the first
/// of those means anything to a caller about to start a second instance.
/// </summary>
public sealed record LiveSessionCensus(
    IReadOnlyList<RunningLiveSession> Sessions,
    IReadOnlyList<int> UnreadablePids,
    string? Error)
{
    public bool Complete => Error is null && UnreadablePids.Count == 0;

    /// <summary>
    /// What the census could not rule out, phrased for the refusal that has to name it. Null when
    /// there is no gap, which is the same condition Complete reports.
    /// </summary>
    public string? Gap => Error ?? (UnreadablePids.Count == 0
        ? null
        : string.Join(", ", UnreadablePids.Select(pid => "pid " + pid)) + " would not give up a name");
}

/// <summary>
/// Thrown when a Live session must not be taken over - either because its unsaved work could not be
/// saved, or because the session is not this run's to touch. The message is written for the user: it
/// names the session and says nothing was closed.
/// </summary>
/// <remarks>
/// <see cref="LiveSessionTakeover.CloseAllAsync"/> throws this instead of returning a count, so a
/// caller that is about to launch its own Live cannot ignore the refusal and start a second
/// instance on top of somebody's open set. <see cref="LiveAutomationRunner"/> catches it under its
/// own name (<see cref="StemForge.Core.Models.ErrorKind.LiveTakeoverRefused"/>) and pauses the batch
/// with the message shown, which is the behaviour a refusal needs; it is no longer swept into the
/// generic unexpected-failure path.
///
/// <see cref="Reason"/> is what keeps the four different "no" answers distinguishable all the way
/// into the queue file, the run log and the CLI line: the kind is one value because an old queue row
/// has to keep parsing, and the reason is what tells the operator which of the two sentences to act on.
/// </remarks>
public sealed class LiveTakeoverRefusedException : Exception
{
    public LiveTakeoverRefusedException(
        string sessionTitle,
        string message,
        TakeoverRefusalReason reason = TakeoverRefusalReason.UnsavedWork) : base(message)
    {
        SessionTitle = sessionTitle;
        Reason = reason;
    }

    /// <summary>The window title of the session that was left open.</summary>
    public string SessionTitle { get; }

    public TakeoverRefusalReason Reason { get; }

    /// <summary>The stable code for the queue, the log and the CLI: see <see cref="TakeoverRefusalReasons.Code"/>.</summary>
    public string ReasonCode => Reason.Code();
}

/// <summary>What a save attempt established about the session's set.</summary>
public enum SaveState
{
    /// <summary>Live's title carried no unsaved marker: there was nothing to write.</summary>
    NoUnsavedChanges,

    /// <summary>The set is on disk: either a confirmed Save As wrote our recovery file, or Live cleared its own marker.</summary>
    Saved,

    /// <summary>Unsaved changes exist and nothing proved they reached the disk.</summary>
    Failed,
}

/// <summary>
/// How an attempt to name Live's save dialog ended. One value per greppable log reason, so the
/// next real occurrence says which step failed instead of "the dialog could not be named".
/// </summary>
public enum SaveDialogOutcome
{
    /// <summary>The path was written and the dialog went away.</summary>
    Ok,

    /// <summary>No edit control the file name could be written into was found.</summary>
    NoEditControl,

    /// <summary>The field exists but refused the value, and typing it would need the user's screen.</summary>
    ValueNotSet,

    /// <summary>No usable confirm button (none matched, or the one that did was disabled) and the dialog refused a posted Enter.</summary>
    NoSaveButton,

    /// <summary>Enter was posted and the dialog ignored it.</summary>
    EnterIgnored,

    /// <summary>The confirm button was pressed but the dialog stayed up.</summary>
    DialogStillOpen,

    /// <summary>Ownership, process identity, or the dialog generation changed before input.</summary>
    BoundaryChanged,
}

/// <summary>One naming attempt: the outcome plus what the automation tree actually offered.</summary>
public readonly record struct SaveNamingAttempt(SaveDialogOutcome Outcome, string Evidence)
{
    /// <summary>The greppable reason code for this outcome, e.g. <c>value-not-set</c>.</summary>
    public string Reason => Outcome switch
    {
        SaveDialogOutcome.Ok => "ok",
        SaveDialogOutcome.NoEditControl => "no-edit-control",
        SaveDialogOutcome.ValueNotSet => "value-not-set",
        SaveDialogOutcome.NoSaveButton => "no-save-button",
        SaveDialogOutcome.EnterIgnored => "enter-ignored",
        SaveDialogOutcome.DialogStillOpen => "dialog-still-open",
        SaveDialogOutcome.BoundaryChanged => "boundary-changed",
        _ => "unknown",
    };
}

/// <summary>Whether a session may be closed, and whether it may be killed once it refuses to go.</summary>
public enum SessionClose
{
    /// <summary>The process was already gone.</summary>
    AlreadyGone,

    /// <summary>The session is gone and its work is safe.</summary>
    Closed,

    /// <summary>
    /// The session was left exactly as it was and the run stopped. Either it is not ours to touch -
    /// see <see cref="LiveOwnership"/> - or it holds unsaved work that could not be saved.
    /// </summary>
    Refused,
}

/// <summary>
/// How an attempt to take over one session ended.
/// </summary>
/// <param name="Reason">
/// Why, when the outcome is <see cref="SessionClose.Refused"/>: the ownership preflight and the
/// unsaved-work safeguard are different answers with different fixes, and a V4 leg must be able to
/// tell which one it got. Null when nothing was refused.
/// </param>
public sealed record SessionCloseResult(
    SessionClose Outcome,
    SaveState Save,
    string Title,
    string Message,
    TakeoverRefusalReason? Reason = null)
{
    public bool Closed => Outcome is SessionClose.Closed or SessionClose.AlreadyGone;
}

/// <summary>The bounded waits a takeover runs on.</summary>
public sealed record TakeoverTiming(
    TimeSpan WindowGrace,
    TimeSpan SaveDialogGrace,
    TimeSpan SaveCompleteGrace,
    TimeSpan CloseBudget,
    int MaxPrompts)
{
    public static TakeoverTiming Default { get; } = new(
        WindowGrace: TimeSpan.FromSeconds(5),
        SaveDialogGrace: TimeSpan.FromSeconds(3),
        SaveCompleteGrace: TimeSpan.FromSeconds(5),
        CloseBudget: TimeSpan.FromSeconds(25),
        MaxPrompts: 3);
}

/// <summary>
/// The process-level actions a takeover performs. Every one of them either sends input or has a
/// visible effect, which is why they are a seam: the rules above them can then be exercised
/// against a window that is not somebody's Live, without a real click, keystroke or kill.
/// </summary>
public interface ITakeoverActions
{
    /// <summary>Brings the session to the foreground, which is what a Ctrl+S needs.</summary>
    bool TryActivateMain(IntPtr main);

    /// <summary>
    /// Asks <paramref name="main"/> - and only that window - to save, and reports whether the
    /// keystroke went out. A refusal is an answer, not a crash: it means the session was not in a
    /// state where a save could be trusted to land, which is exactly what the unsaved-work policy
    /// needs to know before it lets anything close.
    /// </summary>
    InjectionResult RequestSave(IntPtr main);

    /// <summary>Asks the window to close the way its title-bar X would.</summary>
    void RequestClose(IntPtr main);

    /// <summary>Re-reads PID, UTC start ticks and executable path before classifying the process.</summary>
    TakeoverProcessStatus GetStatus(TakeoverProcessIdentity identity);

    /// <summary>Re-resolves launch provenance rather than trusting the caller's earlier answer.</summary>
    LiveOwnership OwnershipOf(int processId);

    /// <summary>Terminates only the same owned process identity, rechecked on one held handle.</summary>
    bool TryTerminate(TakeoverProcessIdentity identity);
}

/// <summary>The real actions: the ones that touch Live, the desktop and the process table.</summary>
public sealed class LiveTakeoverActions : ITakeoverActions
{
    public static LiveTakeoverActions Instance { get; } = new();

    public bool TryActivateMain(IntPtr main) => WindowControl.TryActivate(main);

    /// <summary>
    /// Ctrl+S, aimed at the session that was just brought forward and guarded on the way out.
    ///
    /// It cannot be posted: a posted key message carries no modifier state, and the window
    /// procedure that decides whether to save reads the real Ctrl key. So this is the one place a
    /// takeover still injects - which is why it asks the guard who is actually in front rather than
    /// trusting the activation a few milliseconds earlier. A keystroke meant for a save dialog is not
    /// a keystroke to send blind: it lands wherever the user is typing.
    /// </summary>
    public InjectionResult RequestSave(IntPtr main) =>
        GuardedInput.PressChord(main, InputSimulator.VkControl, InputSimulator.VkS, "asked Live to save");

    public void RequestClose(IntPtr main) => CloseRequest.CloseWindow(main);

    public TakeoverProcessStatus GetStatus(TakeoverProcessIdentity identity)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(identity.ProcessId);
        }
        catch (ArgumentException)
        {
            return TakeoverProcessStatus.Exited;
        }

        using (process)
        {
            try
            {
                if (process.HasExited) return TakeoverProcessStatus.Exited;
                return ReadIdentity(process) == identity
                    ? TakeoverProcessStatus.AliveAndExpected
                    : TakeoverProcessStatus.IdentityMismatch;
            }
            catch (InvalidOperationException)
            {
                return TakeoverProcessStatus.Exited;
            }
            catch
            {
                return TakeoverProcessStatus.IdentityMismatch;
            }
        }
    }

    public LiveOwnership OwnershipOf(int processId) => LiveOwnershipJournal.Resolve(processId);

    public bool TryTerminate(TakeoverProcessIdentity identity)
    {
        try
        {
            using var process = Process.GetProcessById(identity.ProcessId);
            if (process.HasExited || ReadIdentity(process) != identity) return false;
            if (OwnershipOf(identity.ProcessId) != LiveOwnership.ThisRun) return false;
            if (ReadIdentity(process) != identity) return false;

            process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static TakeoverProcessIdentity? ReadIdentity(Process process)
    {
        try
        {
            if (process.HasExited) return null;
            var path = process.MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(path)) return null;
            return new TakeoverProcessIdentity(
                process.Id, process.StartTime.ToUniversalTime().Ticks, path);
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// The rule that keeps a takeover from costing somebody their afternoon: a session with unsaved
/// work is only ever closed once that work is on disk, and only such a session may be killed.
///
/// It lives in one place, with one name, because the alternative - the rule being implied by the
/// order of two statements in a sixty-line method - is how a later change quietly turns "save
/// first" back into "close anyway".
/// </summary>
public static class UnsavedWorkPolicy
{
    /// <summary>The name that appears in every log line this policy decides.</summary>
    public const string Name = "unsaved-work-policy";

    /// <summary>
    /// A close request may only be sent when the set is saved or had no unsaved changes. A failed
    /// save is not retried away: the session stays open so the work is still there.
    /// </summary>
    public static bool MayClose(SaveState save) => save != SaveState.Failed;

    /// <summary>
    /// The bounded kill survives only for a session that is provably saved or has no unsaved
    /// changes. Killing a Live that is holding unsaved work is data loss with a stack trace.
    /// </summary>
    public static bool MayTerminate(SaveState save) =>
        save is SaveState.Saved or SaveState.NoUnsavedChanges;

    /// <summary>What the user is told when a session was left open, and what to do next.</summary>
    public static string Refusal(string sessionDescription, string reason) =>
        $"Live session {sessionDescription} has unsaved changes that could not be saved ({reason}). " +
        "The run stopped and nothing was closed in that session; save it in Live, then start the run again.";

    /// <summary>The one line that justifies a kill, naming the policy that allowed it.</summary>
    public static string TerminateJustification(int processId, SaveState save) =>
        $"Live (pid {processId}) did not close on its own; terminating it under {Name}, which allows " +
        "a bounded kill only for a set that is provably saved or has no unsaved changes " +
        $"({Describe(save)})";

    /// <summary>The reason no kill is allowed, in the same words the log uses.</summary>
    public static string TerminateRefusal(int processId) =>
        $"Live (pid {processId}) did not close on its own and will not be terminated: {Name} never " +
        "kills a session holding unsaved work";

    public static string Describe(SaveState save) => save switch
    {
        SaveState.Saved => "saved",
        SaveState.NoUnsavedChanges => "no unsaved changes",
        _ => "save failed",
    };
}

/// <summary>
/// Saves and closes the Ableton Live sessions this run started, and refuses over every other one.
///
/// Live is single-instance and there is no documented way to hand a set to one that is already
/// running, so a run has to own the process outright. Ownership is therefore decided before any
/// interaction: a Live this run cannot prove it launched is left alone and the run stops, which
/// replaces the older contract of "a run takes over Live" that any running process was assumed to
/// consent to. Saving first still matters - but a successful save was never what made it somebody
/// else's session, and it is not what makes it ours now.
///
/// Six rules keep this from becoming the thing that hangs or the thing that loses work:
///   * ownership is resolved from the launch provenance, not from the process name or the window
///     title, and gates everything else (<see cref="LiveOwnership"/>);
///   * unsaved work is never discarded - a set that cannot be named and saved leaves the session
///     open and stops the run (<see cref="UnsavedWorkPolicy"/>);
///   * a file dialog is a save opportunity, never an obstacle: it is named and confirmed, and it
///     is not charged to the prompt budget that message boxes are;
///   * every wait is bounded, and the last resort is a process kill - but only for a session whose
///     set is provably saved or had nothing unsaved;
///   * a button is only pressed when its label matches exactly, because a substring match on
///     "No" also matches "Monitor" and the wrong click here is worse than no click;
///   * nothing is ever overwritten: an unsaved set goes to the recovery folder under a name
///     that did not exist a moment earlier.
/// </summary>
public static class LiveSessionTakeover
{
    private const string NativeDialogClass = "#32770";

    /// <summary>Labels that abandon unsaved changes, matched exactly.</summary>
    private static readonly string[] DiscardLabels =
    {
        "Don't Save", "Don’t Save", "Dont Save", "Do Not Save", "Close without saving", "No",
    };

    /// <summary>Labels that confirm a file dialog, matched exactly.</summary>
    private static readonly string[] ConfirmLabels =
    {
        "Save", "OK", "Open",
    };

    private static readonly TimeSpan ConfirmGrace = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Who is running right now, and whether that question was answerable. The census is a parameter
    /// for the same reason the close path takes its actions: a run that could not read the process
    /// table has to be testable without waiting for the machine to fail.
    /// </summary>
    public static LiveSessionCensus DetectCensus(LiveProcessCensus? census = null)
    {
        var seen = census ?? LiveProcessWindows.Census();
        var sessions = new List<RunningLiveSession>();

        foreach (var proc in seen.Sessions)
        {
            using (proc)
            {
                var ownership = LiveOwnershipJournal.Resolve(proc.Id);
                var title = WindowControl.GetMainWindowTitle(proc);
                var kind = LiveSessionClassifier.Classify(
                    title, ownership is LiveOwnership.ThisRun or LiveOwnership.ThisAppEarlier);
                sessions.Add(new RunningLiveSession(proc.Id, title, kind, ownership));
            }
        }

        return new LiveSessionCensus(sessions, seen.UnreadablePids, seen.Error);
    }

    /// <summary>
    /// Takes down the Live sessions this run started, and refuses over every other Live it finds.
    /// Returns how many are gone.
    ///
    /// Every running process is asked who owns it before anything is done to it, so a sweep of the
    /// process table is a census rather than an authorisation. A session that cannot be reached is
    /// logged and skipped, because the caller is about to launch its own Live and a stale instance is
    /// a visible problem, not a silent one. A session that must not be touched is different: it is
    /// not skipped, because the caller must not go on to launch a second Live on top of it, so this
    /// ends with <see cref="LiveTakeoverRefusedException"/> and the run stops with an actionable
    /// message naming the reason.
    /// </summary>
    public static async Task<int> CloseAllAsync(RunLog log, Job? job = null,
        CancellationToken ct = default, LiveProcessCensus? census = null)
    {
        var running = census ?? LiveProcessWindows.Census();

        // The census is what makes a sweep safe, and a sweep that never looked is not a clean one.
        // Returning 0 here would tell the caller that nothing is open - which is the answer it acts
        // on by launching its own Live - so the run stops here instead, before any window, keystroke
        // or handle on this desk is touched.
        if (!running.Complete)
        {
            throw new LiveTakeoverRefusedException(
                "(no session read)",
                LiveRunCopy.CensusRefusal(running.Gap),
                TakeoverRefusalReason.InaccessibleIdentity);
        }

        if (running.Sessions.Count == 0) return 0;

        var closed = 0;
        var refused = new List<SessionCloseResult>();

        foreach (var proc in running.Sessions)
        {
            using (proc)
            {
                try
                {
                    var result = await CloseSessionAsync(
                        proc, LiveOwnershipJournal.Resolve(proc.Id), log, job, ct).ConfigureAwait(false);

                    if (result.Outcome == SessionClose.Closed) closed++;
                    else if (result.Outcome == SessionClose.Refused) refused.Add(result);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    log.Warn($"could not take over Live (pid {proc.Id}): {ex.Message}", job);
                }
            }
        }

        if (refused.Count > 0)
        {
            // The provenance entries are kept: they still attribute the processes that are running.
            var first = refused[0];
            throw new LiveTakeoverRefusedException(
                first.Title, first.Message, first.Reason ?? TakeoverRefusalReason.UnsavedWork);
        }

        LiveOwnershipJournal.Prune();
        log.Info($"took over {closed} of {running.Sessions.Count} Ableton Live session(s)", job);
        return closed;
    }

    /// <summary>
    /// Saves and closes one Live session that the caller already knows about. Used when the
    /// runner is putting its own working session away, which raises the same prompts as taking
    /// somebody else's over. A refusal is logged and reported as "not closed"; this never throws,
    /// because it is called from a finally block that must not replace the run's own failure.
    /// </summary>
    public static async Task<bool> CloseAsync(Process proc, RunLog log, Job? job = null, CancellationToken ct = default)
    {
        var result = await CloseSessionAsync(
            proc, LiveOwnershipJournal.Resolve(proc.Id), log, job, ct).ConfigureAwait(false);

        if (result.Outcome == SessionClose.Refused) log.Error(result.Message, job);
        return result.Closed;
    }

    /// <summary>
    /// Take over one session this run has proven it started: save if there is anything to save, close
    /// it, answer what it puts up on the way out, and terminate only what the policy allows. The
    /// outcome says which of those happened, so the caller never has to infer it from a boolean.
    ///
    /// Ownership is the first thing decided and the only thing that decides whether anything else
    /// happens. A session that is not <see cref="LiveOwnership.ThisRun"/> returns before its window is
    /// waited for, so no activation, keystroke, close request or kill can reach a Live this run did
    /// not start - and a successful save is never what authorises the close.
    /// </summary>
    private sealed record SaveAttempt(
        SaveState State,
        string Why,
        TakeoverRefusalReason? Reason = null,
        bool Exited = false);

    private sealed record BoundaryReading(
        TakeoverProcessStatus Status,
        LiveOwnership Ownership,
        WindowCensus? Census,
        WindowInstance? Main,
        TakeoverRefusalReason? Refusal,
        string? Detail);

    private sealed record PromptWaitResult(
        bool Exited,
        SaveState Save,
        TakeoverRefusalReason? Reason,
        string? Detail);

    public static async Task<SessionCloseResult> CloseSessionAsync(
        Process proc,
        LiveOwnership ownership,
        RunLog log,
        Job? job,
        CancellationToken ct,
        ITakeoverActions? actions = null,
        TakeoverTiming? timing = null,
        ITakeoverWindowObserver? windows = null)
    {
        actions ??= LiveTakeoverActions.Instance;
        timing ??= TakeoverTiming.Default;
        windows ??= new LiveTakeoverWindowObserver();

        var title = WindowControl.GetMainWindowTitle(proc);
        var kind = LiveSessionClassifier.Classify(
            title, ownership is LiveOwnership.ThisRun or LiveOwnership.ThisAppEarlier);
        var session = new RunningLiveSession(proc.Id, title, kind, ownership);

        if (ownership != LiveOwnership.ThisRun)
        {
            var reason = ownership.ForOwnership();
            var leftAlone = new SessionCloseResult(
                SessionClose.Refused,
                SaveState.NoUnsavedChanges,
                title,
                $"{ownership.RefusalFor(session.Description)} {reason.Guidance()}",
                reason);

            log.Error($"takeover refused [{reason.Code()}] before any interaction: {leftAlone.Message}", job);
            return leftAlone;
        }

        if (actions.OwnershipOf(proc.Id) != LiveOwnership.ThisRun)
            return RefuseOwnershipChanged(actions.OwnershipOf(proc.Id), title, log, job);

        var identity = CaptureIdentity(proc);
        if (identity is null)
            return Refuse(title, SaveState.Failed, TakeoverRefusalReason.InaccessibleIdentity,
                "the process identity could not be read", log, job);

        var status = actions.GetStatus(identity);
        if (status == TakeoverProcessStatus.Exited)
            return new SessionCloseResult(SessionClose.AlreadyGone, SaveState.NoUnsavedChanges, title,
                "the process had already exited");
        if (status != TakeoverProcessStatus.AliveAndExpected)
            return Refuse(title, SaveState.Failed, TakeoverRefusalReason.InaccessibleIdentity,
                "the process identity did not match PID/start/executable", log, job);

        log.Info($"closing Live session: {session.Description}", job);

        var reading = await WaitForMainAsync(identity, actions, windows, timing, ct).ConfigureAwait(false);
        if (reading.Status == TakeoverProcessStatus.Exited)
            return new SessionCloseResult(SessionClose.AlreadyGone, SaveState.NoUnsavedChanges, title,
                "the process exited before its main window could be observed");
        if (reading.Refusal is { } waitingRefusal)
            return Refuse(title, SaveState.Failed, waitingRefusal, reading.Detail ?? "no safe main window", log, job);

        var main = reading.Main!;
        var liveTitle = WindowControl.GetTitle(main.Handle);
        if (!string.IsNullOrWhiteSpace(liveTitle) && !string.Equals(liveTitle, title, StringComparison.Ordinal))
        {
            title = liveTitle;
            kind = LiveSessionClassifier.Classify(title, true);
            session = new RunningLiveSession(proc.Id, title, kind, LiveOwnership.ThisRun);
            log.Info($"Live session title read from its window: {session.Description}", job);
        }

        var saveAttempt = await SaveOpenSetAsync(
            proc, identity, main, log, job, actions, windows, timing, ct).ConfigureAwait(false);
        if (saveAttempt.Exited)
            return new SessionCloseResult(SessionClose.Closed, saveAttempt.State, title,
                saveAttempt.State == SaveState.Saved
                    ? "closed"
                    : "the process exited while its save state was being established");
        if (saveAttempt.Reason is { } saveRefusal)
            return Refuse(title, saveAttempt.State, saveRefusal, saveAttempt.Why, log, job);

        var save = saveAttempt.State;
        var why = saveAttempt.Why;

        if (!UnsavedWorkPolicy.MayClose(save))
            return Refuse(title, save, TakeoverRefusalReason.UnsavedWork, why, log, job);

        var baselineGuard = ReadBoundary(identity, main, actions, windows, requireMain: true);
        if (baselineGuard.Status == TakeoverProcessStatus.Exited)
            return new SessionCloseResult(SessionClose.Closed, save, title, "closed");
        if (baselineGuard.Refusal is { } baselineRefusal)
            return Refuse(title, save, baselineRefusal, baselineGuard.Detail ?? "unsafe close boundary", log, job);

        var baselineReading = await StableBoundaryAsync(identity, main, actions, windows, ct).ConfigureAwait(false);
        if (baselineReading.Status == TakeoverProcessStatus.Exited)
            return new SessionCloseResult(SessionClose.Closed, save, title, "closed");
        if (baselineReading.Refusal is { } stableBaselineRefusal)
            return Refuse(title, save, stableBaselineRefusal, baselineReading.Detail ?? "unsafe close boundary", log, job);

        var baseline = baselineReading.Census!;
        var baselineAssessment = TakeoverWindowSafety.Assess(
            baseline, main, baseline.Windows.Select(w => w.Instance).ToHashSet());
        if (baselineAssessment.Verdict != WindowSafetyVerdict.Clear)
            return RefuseWindow(title, save, baselineAssessment.Verdict, baseline.Error, log, job);

        var closeGuard = ReadBoundary(identity, main, actions, windows, requireMain: true);
        if (closeGuard.Status == TakeoverProcessStatus.Exited)
            return new SessionCloseResult(SessionClose.Closed, save, title, "closed");
        if (closeGuard.Refusal is { } closeRefusal)
            return Refuse(title, save, closeRefusal, closeGuard.Detail ?? "unsafe close boundary", log, job);

        actions.RequestClose(main.Handle);

        var wait = await AnswerPromptsAsync(
            proc, identity, main, title, log, job, save, baseline.Windows.Select(w => w.Instance).ToHashSet(),
            actions, windows, timing, ct).ConfigureAwait(false);

        if (wait.Exited)
            return new SessionCloseResult(SessionClose.Closed, wait.Save, title, "closed");
        if (wait.Reason is { } waitingReason)
            return Refuse(title, wait.Save, waitingReason, wait.Detail ?? "the close was refused", log, job);

        var finalGuard = ReadBoundary(identity, main, actions, windows, requireMain: true);
        if (finalGuard.Status == TakeoverProcessStatus.Exited)
            return new SessionCloseResult(SessionClose.Closed, wait.Save, title, "closed");
        if (finalGuard.Refusal is { } finalRefusal)
            return Refuse(title, wait.Save, finalRefusal, finalGuard.Detail ?? "unsafe termination boundary", log, job);

        var finalReading = await StableBoundaryAsync(identity, main, actions, windows, ct).ConfigureAwait(false);
        if (finalReading.Status == TakeoverProcessStatus.Exited)
            return new SessionCloseResult(SessionClose.Closed, wait.Save, title, "closed");
        if (finalReading.Refusal is { } stableFinalRefusal)
            return Refuse(title, wait.Save, stableFinalRefusal,
                finalReading.Detail ?? "unsafe termination boundary", log, job);

        var finalCensus = finalReading.Census!;
        var finalAssessment = TakeoverWindowSafety.Assess(
            finalCensus, main, finalCensus.Windows.Select(w => w.Instance).ToHashSet());
        var policyRefusal = TakeoverTerminationPolicy.RefusalFor(wait.Save, finalAssessment.Verdict);
        if (policyRefusal is { } policyReason)
            return Refuse(title, wait.Save, policyReason,
                finalCensus.Error ?? "the final window census is not a clear termination permit", log, job);

        var terminationGuard = ReadBoundary(identity, main, actions, windows, requireMain: true);
        if (terminationGuard.Status == TakeoverProcessStatus.Exited)
            return new SessionCloseResult(SessionClose.Closed, wait.Save, title, "closed");
        if (terminationGuard.Refusal is { } terminationRefusal)
            return Refuse(title, wait.Save, terminationRefusal,
                terminationGuard.Detail ?? "unsafe termination boundary", log, job);

        log.Warn(UnsavedWorkPolicy.TerminateJustification(proc.Id, wait.Save), job);
        actions.TryTerminate(identity);

        var after = actions.GetStatus(identity);
        if (after == TakeoverProcessStatus.Exited)
            return new SessionCloseResult(SessionClose.Closed, wait.Save, title, "terminated");
        if (after != TakeoverProcessStatus.AliveAndExpected)
            return Refuse(title, wait.Save, TakeoverRefusalReason.InaccessibleIdentity,
                "the process identity changed at termination", log, job);

        var finalOwnership = actions.OwnershipOf(proc.Id);
        if (finalOwnership != LiveOwnership.ThisRun)
            return RefuseOwnershipChanged(finalOwnership, title, log, job, wait.Save);

        return Refuse(title, wait.Save, TakeoverRefusalReason.SessionWouldNotClose,
            "the process did not close and could not be terminated", log, job);
    }

    private static TakeoverProcessIdentity? CaptureIdentity(Process process)
    {
        try
        {
            if (process.HasExited) return null;
            var path = process.MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(path)) return null;
            return new TakeoverProcessIdentity(
                process.Id, process.StartTime.ToUniversalTime().Ticks, path);
        }
        catch
        {
            return null;
        }
    }

    private static BoundaryReading ReadBoundary(
        TakeoverProcessIdentity identity,
        WindowInstance? expectedMain,
        ITakeoverActions actions,
        ITakeoverWindowObserver windows,
        bool requireMain)
    {
        var ownership = actions.OwnershipOf(identity.ProcessId);
        if (ownership != LiveOwnership.ThisRun)
            return new BoundaryReading(TakeoverProcessStatus.AliveAndExpected, ownership, null, expectedMain,
                ownership.ForOwnership(), "ownership changed before interaction");

        var status = actions.GetStatus(identity);
        if (status != TakeoverProcessStatus.AliveAndExpected)
            return new BoundaryReading(status, ownership, null, expectedMain,
                status == TakeoverProcessStatus.IdentityMismatch
                    ? TakeoverRefusalReason.InaccessibleIdentity
                    : null,
                status == TakeoverProcessStatus.IdentityMismatch
                    ? "process identity did not match PID/start/executable"
                    : null);

        var census = windows.Observe(identity);
        if (!census.Complete)
            return new BoundaryReading(status, ownership, census, expectedMain,
                TakeoverRefusalReason.AmbiguousDialog, census.Error ?? "window enumeration was incomplete");

        if (expectedMain is not null && !TakeoverWindowSafety.IsExpectedWindow(census, expectedMain))
            return new BoundaryReading(status, ownership, census, null,
                TakeoverRefusalReason.InaccessibleIdentity, "the expected main window identity or generation changed");

        var main = expectedMain ?? TakeoverWindowSafety.PickMain(census);
        if (requireMain && main is null)
            return new BoundaryReading(status, ownership, census, null,
                TakeoverRefusalReason.AmbiguousDialog, "no unambiguous main window was observed");

        return new BoundaryReading(status, ownership, census, main, null, null);
    }

    private static async Task<BoundaryReading> WaitForMainAsync(
        TakeoverProcessIdentity identity,
        ITakeoverActions actions,
        ITakeoverWindowObserver windows,
        TakeoverTiming timing,
        CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timing.WindowGrace;
        WindowCensus? last = null;

        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var reading = ReadBoundary(identity, null, actions, windows, requireMain: false);
            last = reading.Census ?? last;
            if (reading.Status != TakeoverProcessStatus.AliveAndExpected || reading.Refusal is not null ||
                reading.Main is not null)
                return reading;
            await Task.Delay(250, ct).ConfigureAwait(false);
        }

        return new BoundaryReading(TakeoverProcessStatus.AliveAndExpected, LiveOwnership.ThisRun,
            last, null, TakeoverRefusalReason.AmbiguousDialog,
            "no unambiguous main window appeared during the window grace period");
    }

    private static async Task<BoundaryReading> StableBoundaryAsync(
        TakeoverProcessIdentity identity,
        WindowInstance main,
        ITakeoverActions actions,
        ITakeoverWindowObserver windows,
        CancellationToken ct)
    {
        var ownership = actions.OwnershipOf(identity.ProcessId);
        if (ownership != LiveOwnership.ThisRun)
            return new BoundaryReading(TakeoverProcessStatus.AliveAndExpected, ownership, null, main,
                ownership.ForOwnership(), "ownership changed before window observation");

        var status = actions.GetStatus(identity);
        if (status != TakeoverProcessStatus.AliveAndExpected)
            return new BoundaryReading(status, ownership, null, main,
                status == TakeoverProcessStatus.IdentityMismatch
                    ? TakeoverRefusalReason.InaccessibleIdentity
                    : null,
                status == TakeoverProcessStatus.IdentityMismatch
                    ? "process identity did not match PID/start/executable"
                    : null);

        var first = windows.Observe(identity);
        await Task.Delay(TimeSpan.FromMilliseconds(150), ct).ConfigureAwait(false);

        ownership = actions.OwnershipOf(identity.ProcessId);
        if (ownership != LiveOwnership.ThisRun)
            return new BoundaryReading(TakeoverProcessStatus.AliveAndExpected, ownership, first, main,
                ownership.ForOwnership(), "ownership changed during window stabilization");

        status = actions.GetStatus(identity);
        if (status != TakeoverProcessStatus.AliveAndExpected)
            return new BoundaryReading(status, ownership, first, main,
                status == TakeoverProcessStatus.IdentityMismatch
                    ? TakeoverRefusalReason.InaccessibleIdentity
                    : null,
                status == TakeoverProcessStatus.IdentityMismatch
                    ? "process identity changed during window stabilization"
                    : null);

        var second = windows.Observe(identity);
        if (!second.Complete)
            return new BoundaryReading(status, ownership, second, main,
                TakeoverRefusalReason.AmbiguousDialog, second.Error ?? "window enumeration was incomplete");
        if (!TakeoverWindowSafety.IsExpectedWindow(second, main))
            return new BoundaryReading(status, ownership, second, null,
                TakeoverRefusalReason.InaccessibleIdentity, "the main window identity or generation changed");
        if (!TakeoverWindowSafety.SameSafetyFacts(first, second))
            return new BoundaryReading(status, ownership, second, main,
                TakeoverRefusalReason.AmbiguousDialog, "window census changed during stabilization");

        return new BoundaryReading(status, ownership, second, main, null, null);
    }

    private static SessionCloseResult RefuseOwnershipChanged(
        LiveOwnership ownership, string title, RunLog log, Job? job,
        SaveState save = SaveState.NoUnsavedChanges)
    {
        var reason = ownership.ForOwnership();
        var message = $"{ownership.RefusalFor(title)} {reason.Guidance()}";
        log.Error($"takeover refused [{reason.Code()}]: {message}", job);
        return new SessionCloseResult(SessionClose.Refused, save, title, message, reason);
    }

    private static SessionCloseResult Refuse(
        string title,
        SaveState save,
        TakeoverRefusalReason reason,
        string detail,
        RunLog log,
        Job? job)
    {
        var message = reason == TakeoverRefusalReason.UnsavedWork
            ? UnsavedWorkPolicy.Refusal(title, detail)
            : $"Live session {title}: nothing was closed; the session was left open and not terminated: " +
              $"{detail}. {reason.Guidance()}";
        log.Error($"takeover refused [{reason.Code()}]: {message}", job);
        return new SessionCloseResult(SessionClose.Refused, save, title, message, reason);
    }

    private static SessionCloseResult RefuseWindow(
        string title,
        SaveState save,
        WindowSafetyVerdict verdict,
        string? detail,
        RunLog log,
        Job? job) =>
        Refuse(title, save,
            verdict == WindowSafetyVerdict.Clear
                ? TakeoverRefusalReason.AmbiguousDialog
                : verdict == WindowSafetyVerdict.UnresolvedDialog
                    ? TakeoverRefusalReason.UnresolvedDialog
                    : TakeoverRefusalReason.AmbiguousDialog,
            detail ?? "an unresolved or ambiguous dialog prevents termination", log, job);

    // ------------------------------------------------------------------
    // Saving: proving the work is on disk before anything closes
    // ------------------------------------------------------------------

    /// <summary>
    /// Saves the open set and says what was proven. Ctrl+S into the focused session: a named set
    /// is written where it lives and no dialog appears; a set that was never saved opens the file
    /// dialog, which gets a recovery name rather than a default one, because the default is
    /// "Untitled.als" in whoever's documents folder and, worse, may overwrite the last such set.
    ///
    /// The proof matters more than the attempt. A dialog counts as saved only when the recovery
    /// file is actually on disk - a dialog that was answered by cancelling it, or that the user
    /// closed, looks exactly like a successful save from the outside. A set with no dialog counts
    /// as saved only when Live cleared its own unsaved marker.
    /// </summary>
    private static async Task<SaveAttempt> SaveOpenSetAsync(
        Process proc,
        TakeoverProcessIdentity identity,
        WindowInstance main,
        RunLog log,
        Job? job,
        ITakeoverActions actions,
        ITakeoverWindowObserver windows,
        TakeoverTiming timing,
        CancellationToken ct)
    {
        var title = WindowControl.GetTitle(main.Handle);

        if (!HasUnsavedChanges(title))
            return new SaveAttempt(SaveState.NoUnsavedChanges, "Live's title carried no unsaved marker");

        var beforeActivation = ReadBoundary(identity, main, actions, windows, requireMain: true);
        if (beforeActivation.Status == TakeoverProcessStatus.Exited)
            return new SaveAttempt(SaveState.Failed, "the process exited before save", Exited: true);
        if (beforeActivation.Refusal is { } activationRefusal)
            return new SaveAttempt(SaveState.Failed, beforeActivation.Detail ?? "unsafe save boundary", activationRefusal);

        var activationCensus = beforeActivation.Census!;
        var initialAssessment = TakeoverWindowSafety.Assess(
            activationCensus, main, activationCensus.Windows.Select(w => w.Instance).ToHashSet());
        if (initialAssessment.Verdict != WindowSafetyVerdict.Clear)
            return new SaveAttempt(SaveState.Failed, "a dialog already blocks the save request",
                DialogReason(initialAssessment.Verdict));

        if (!actions.TryActivateMain(main.Handle))
            return new SaveAttempt(SaveState.Failed,
                "the session would not take the foreground, so a save could not be asked for");

        var beforeSave = ReadBoundary(identity, main, actions, windows, requireMain: true);
        if (beforeSave.Status == TakeoverProcessStatus.Exited)
            return new SaveAttempt(SaveState.Failed, "the process exited before save", Exited: true);
        if (beforeSave.Refusal is { } saveRefusal)
            return new SaveAttempt(SaveState.Failed, beforeSave.Detail ?? "unsafe save boundary", saveRefusal);

        try
        {
            var save = actions.RequestSave(main.Handle);
            if (!save.Injected)
                return new SaveAttempt(SaveState.Failed,
                    $"the save keystroke was refused ({save.Reason}): {save.Detail}");
        }
        catch (Exception ex)
        {
            return new SaveAttempt(SaveState.Failed, $"the save keystroke was refused: {ex.Message}");
        }

        var baseline = beforeSave.Census!.Windows.Select(w => w.Instance).ToHashSet();
        var deadline = DateTime.UtcNow + timing.SaveDialogGrace;

        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var reading = ReadBoundary(identity, main, actions, windows, requireMain: true);
            if (reading.Status == TakeoverProcessStatus.Exited)
                return new SaveAttempt(SaveState.Failed, "the process exited during save", Exited: true);
            if (reading.Refusal is { } pollingRefusal)
                return new SaveAttempt(SaveState.Failed, reading.Detail ?? "unsafe save boundary", pollingRefusal);

            var assessment = TakeoverWindowSafety.Assess(reading.Census!, main, baseline);
            if (assessment.Verdict == WindowSafetyVerdict.AmbiguousDialog)
                return new SaveAttempt(SaveState.Failed, "the save dialog state is ambiguous",
                    TakeoverRefusalReason.AmbiguousDialog);

            var dialog = assessment.Dialogs.FirstOrDefault(d =>
                d.Verdict is DialogVerdict.FileDialog or DialogVerdict.MessageDialog or DialogVerdict.Unresolved);
            if (dialog is not null)
            {
                if (dialog.Verdict != DialogVerdict.FileDialog)
                    return new SaveAttempt(SaveState.Failed, "Ctrl+S raised a dialog that is not a file save dialog",
                        DialogReason(assessment.Verdict));

                var path = RecoveryPath(title, AppPaths.RecoveryRoot, DateTimeOffset.Now);
                var pollingCensus = reading.Census!;
                var dialogObservation = pollingCensus.Windows.Single(w => w.Instance == dialog.Window);
                var nativeDialog = new TopLevelWindow(
                    dialog.Window.Handle, dialogObservation.Title ?? string.Empty,
                    dialog.Window.ClassName, dialogObservation.Visible == true);
                BoundaryReading? denied = null;
                var attempt = TryNameFileDialog(
                    nativeDialog,
                    path,
                    confirmGrace: null,
                    mayInteract: () =>
                    {
                        var current = ReadInteractionBoundary(identity, main, dialog.Window, actions, windows);
                        if (current.Status != TakeoverProcessStatus.AliveAndExpected || current.Refusal is not null)
                        {
                            denied = current;
                            return false;
                        }
                        return true;
                    });

                log.Info($"save dialog of Live (pid {proc.Id}): reason={attempt.Reason} path=\"{path}\" " +
                         $"found={attempt.Evidence}", job);

                if (attempt.Outcome == SaveDialogOutcome.BoundaryChanged)
                {
                    if (denied?.Status == TakeoverProcessStatus.Exited)
                        return new SaveAttempt(SaveState.Failed, "the process exited while naming the save dialog", Exited: true);
                    return new SaveAttempt(SaveState.Failed, denied?.Detail ?? "the save dialog boundary changed",
                        denied?.Refusal ?? TakeoverRefusalReason.AmbiguousDialog);
                }
                if (attempt.Outcome != SaveDialogOutcome.Ok)
                    return new SaveAttempt(SaveState.Failed,
                        $"the save dialog could not be named (reason={attempt.Reason})");

                if (!await WaitForFileAsync(path, timing.SaveCompleteGrace, ct).ConfigureAwait(false))
                    return new SaveAttempt(SaveState.Failed,
                        $"the save dialog was answered but no file appeared at \"{path}\"");

                var afterFile = ReadBoundary(identity, main, actions, windows, requireMain: true);
                if (afterFile.Status == TakeoverProcessStatus.Exited)
                    return new SaveAttempt(SaveState.Saved,
                        "the recovery file was written and the process exited before the post-save census", Exited: true);
                if (afterFile.Refusal is { } afterFileRefusal)
                    return new SaveAttempt(SaveState.Failed, afterFile.Detail ?? "unsafe save boundary", afterFileRefusal);

                log.Info($"wrote the unsaved set to {path}", job);
                return new SaveAttempt(SaveState.Saved, $"saved to \"{path}\"");
            }

            if (!HasUnsavedChanges(WindowControl.GetTitle(main.Handle)))
            {
                log.Info($"Live (pid {proc.Id}) saved \"{WindowControl.GetTitle(main.Handle)}\" in place", job);
                return new SaveAttempt(SaveState.Saved, "saved in place");
            }

            await Task.Delay(150, ct).ConfigureAwait(false);
        }

        return new SaveAttempt(SaveState.Failed,
            "Ctrl+S raised no dialog and Live still marks the set unsaved");
    }

    private static BoundaryReading ReadInteractionBoundary(
        TakeoverProcessIdentity identity,
        WindowInstance main,
        WindowInstance target,
        ITakeoverActions actions,
        ITakeoverWindowObserver windows)
    {
        var reading = ReadBoundary(identity, main, actions, windows, requireMain: true);
        if (reading.Status != TakeoverProcessStatus.AliveAndExpected || reading.Refusal is not null)
            return reading;
        if (!TakeoverWindowSafety.IsExpectedWindow(reading.Census!, target))
            return reading with
            {
                Main = null,
                Refusal = TakeoverRefusalReason.InaccessibleIdentity,
                Detail = "the dialog window identity or generation changed before input",
            };
        return reading;
    }

    private static TakeoverRefusalReason DialogReason(WindowSafetyVerdict verdict) =>
        verdict == WindowSafetyVerdict.UnresolvedDialog
            ? TakeoverRefusalReason.UnresolvedDialog
            : TakeoverRefusalReason.AmbiguousDialog;

    private static async Task<bool> WaitForFileAsync(string path, TimeSpan budget, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + budget;

        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path)) return true;
            await Task.Delay(150, ct).ConfigureAwait(false);
        }

        return File.Exists(path);
    }

    /// <summary>
    /// Writes the recovery path into a file dialog and confirms it. Both steps have to work, and
    /// the dialog has to actually go away, or nothing is claimed - and the dialog is never
    /// dismissed with a cancel label, because cancelling it drops the changes it was asking about.
    ///
    /// Neither step needs the screen: the value goes in through ValuePattern, and the confirmation
    /// is a pattern Invoke or a posted key. A dialog that refuses the value is refused in turn -
    /// typing it would mean the user's own window has to receive keystrokes.
    /// </summary>
    public static SaveNamingAttempt TryNameFileDialog(TopLevelWindow dialog, string path, TimeSpan? confirmGrace = null) =>
        TryNameFileDialog(dialog, path, confirmGrace, null);

    private static SaveNamingAttempt TryNameFileDialog(
        TopLevelWindow dialog,
        string path,
        TimeSpan? confirmGrace,
        Func<bool>? mayInteract)
    {
        var root = LiveUi.FromHandle(dialog.Handle);
        if (root is null)
            return new SaveNamingAttempt(SaveDialogOutcome.NoEditControl, "no automation root");

        var edit = LiveUi.FindFileNameEdit(root);
        var buttons = CollectButtons(root);
        var evidence = $"edit={(edit is null ? "<none>" : "\"" + LiveUi.Name(edit) + "\"")} " +
                       $"buttons=[{string.Join("|", buttons.Select(b => b.Name))}]";

        if (edit is null) return new SaveNamingAttempt(SaveDialogOutcome.NoEditControl, evidence);
        if (mayInteract?.Invoke() == false)
            return new SaveNamingAttempt(SaveDialogOutcome.BoundaryChanged, evidence);

        if (!LiveUi.TrySetValueWithoutTyping(edit, path))
            return new SaveNamingAttempt(SaveDialogOutcome.ValueNotSet, evidence);

        var grace = confirmGrace ?? ConfirmGrace;
        var confirm = Pick(buttons, ConfirmLabels);

        // Only an enabled button is a button. A disabled one answers an Invoke pattern without
        // complaining and without doing anything, which would be recorded as "pressed it and the
        // dialog stayed" when nothing was actually pressable.
        DialogButton? pressable = null;
        if (confirm is { } candidate && LiveUi.IsEnabled(candidate.Element)) pressable = candidate;

        // A pattern Invoke is the dialog's own Save button; it is preferred because the button is
        // named and a named button cannot be the wrong one.
        if (mayInteract?.Invoke() == false)
            return new SaveNamingAttempt(SaveDialogOutcome.BoundaryChanged, evidence);
        var invoked = pressable is { } pressed && LiveUi.TryInvokePattern(pressed.Element);
        if (invoked && WaitForDialogClosed(dialog, grace))
            return new SaveNamingAttempt(SaveDialogOutcome.Ok, evidence);

        // Enter is the dialog's own default action, posted into its queue. The window is not
        // activated and nothing is clicked: a save must not need the user's screen.
        if (mayInteract?.Invoke() == false)
            return new SaveNamingAttempt(SaveDialogOutcome.BoundaryChanged, evidence);
        var posted = InputSimulator.PostKey(dialog.Handle, InputSimulator.VkReturn);
        if (posted && WaitForDialogClosed(dialog, grace))
            return new SaveNamingAttempt(SaveDialogOutcome.Ok, evidence);

        // "The button is there but will not take a press" is a different fault from "the dialog
        // has no button we recognise and ignores Enter", and the difference is what the next log
        // line has to say.
        if (invoked) return new SaveNamingAttempt(SaveDialogOutcome.DialogStillOpen, evidence);
        if (confirm is not null) return new SaveNamingAttempt(SaveDialogOutcome.NoSaveButton, evidence);
        if (posted) return new SaveNamingAttempt(SaveDialogOutcome.EnterIgnored, evidence);
        return new SaveNamingAttempt(SaveDialogOutcome.NoSaveButton, evidence);
    }

    /// <summary>
    /// Watches the owned session out the door. Every poll uses a stable, complete census; only
    /// exact file/message dialog classifications may receive input, and unresolved or ambiguous
    /// state refuses immediately. A save is not a prompt and never spends the message budget.
    /// </summary>
    private static async Task<PromptWaitResult> AnswerPromptsAsync(
        Process proc,
        TakeoverProcessIdentity identity,
        WindowInstance main,
        string sessionTitle,
        RunLog log,
        Job? job,
        SaveState save,
        IReadOnlySet<WindowInstance> baseline,
        ITakeoverActions actions,
        ITakeoverWindowObserver windows,
        TakeoverTiming timing,
        CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timing.CloseBudget;
        var answered = 0;

        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var reading = await StableBoundaryAsync(identity, main, actions, windows, ct).ConfigureAwait(false);
            if (reading.Status == TakeoverProcessStatus.Exited)
                return new PromptWaitResult(true, save, null, null);
            if (reading.Refusal is { } pollingRefusal)
                return new PromptWaitResult(false, save, pollingRefusal, reading.Detail);

            var assessment = TakeoverWindowSafety.Assess(reading.Census!, main, baseline);
            if (assessment.Verdict == WindowSafetyVerdict.AmbiguousDialog)
                return new PromptWaitResult(false, save, TakeoverRefusalReason.AmbiguousDialog,
                    "the close-dialog census is ambiguous");

            var actionable = assessment.Dialogs.Where(d =>
                d.Verdict is DialogVerdict.FileDialog or DialogVerdict.MessageDialog).ToList();
            if (actionable.Count == 0)
            {
                if (assessment.Verdict != WindowSafetyVerdict.Clear)
                    return new PromptWaitResult(false, save, TakeoverRefusalReason.UnresolvedDialog,
                        "the close-dialog census contains an unresolved window");
            }
            else
            {
                var dialog = actionable[0];
                var observation = reading.Census!.Windows.Single(w => w.Instance == dialog.Window);
                var native = new TopLevelWindow(
                    dialog.Window.Handle, observation.Title ?? string.Empty,
                    dialog.Window.ClassName, observation.Visible == true);

                if (dialog.Verdict == DialogVerdict.FileDialog)
                {
                    var title = WindowControl.GetTitle(main.Handle);
                    if (string.IsNullOrWhiteSpace(title)) title = sessionTitle;

                    var path = RecoveryPath(title, AppPaths.RecoveryRoot, DateTimeOffset.Now);
                    BoundaryReading? denied = null;
                    var attempt = TryNameFileDialog(native, path, confirmGrace: null, mayInteract: () =>
                    {
                        var current = ReadInteractionBoundary(identity, main, dialog.Window, actions, windows);
                        if (current.Status != TakeoverProcessStatus.AliveAndExpected || current.Refusal is not null)
                        {
                            denied = current;
                            return false;
                        }
                        return true;
                    });

                    log.Info($"save dialog while closing Live (pid {proc.Id}): reason={attempt.Reason} " +
                             $"path=\"{path}\" found={attempt.Evidence}", job);

                    if (attempt.Outcome == SaveDialogOutcome.BoundaryChanged)
                    {
                        if (denied?.Status == TakeoverProcessStatus.Exited)
                            return new PromptWaitResult(true, save, null, null);
                        return new PromptWaitResult(false, save,
                            denied?.Refusal ?? TakeoverRefusalReason.AmbiguousDialog, denied?.Detail);
                    }
                    if (attempt.Outcome != SaveDialogOutcome.Ok)
                        return new PromptWaitResult(false, SaveState.Failed, TakeoverRefusalReason.UnsavedWork,
                            $"a save dialog appeared while closing and could not be named (reason={attempt.Reason})");

                    if (!await WaitForFileAsync(path, timing.SaveCompleteGrace, ct).ConfigureAwait(false))
                        return new PromptWaitResult(false, SaveState.Failed, TakeoverRefusalReason.UnsavedWork,
                            $"the save dialog that appeared while closing was answered but no file appeared at \"{path}\"");

                    save = SaveState.Saved;
                    log.Info($"Live (pid {proc.Id}) asked to save on the way out; wrote {path} instead of " +
                             $"answering it, which is a save and not a prompt ({timing.MaxPrompts}-prompt budget untouched)", job);
                }
                else
                {
                    if (HasUnsavedChanges(WindowControl.GetTitle(main.Handle)))
                        return new PromptWaitResult(false, SaveState.Failed, TakeoverRefusalReason.UnsavedWork,
                            "the set went unsaved while the close was running, so the prompt was not answered with a discard");

                    if (answered >= timing.MaxPrompts)
                        return new PromptWaitResult(false, save, TakeoverRefusalReason.UnresolvedDialog,
                            $"the close prompt remained after the {timing.MaxPrompts}-prompt budget was exhausted");

                    answered++;
                    BoundaryReading? denied = null;
                    var answer = Press(native, DiscardLabels, () =>
                    {
                        var current = ReadInteractionBoundary(identity, main, dialog.Window, actions, windows);
                        if (current.Status != TakeoverProcessStatus.AliveAndExpected || current.Refusal is not null)
                        {
                            denied = current;
                            return false;
                        }
                        return true;
                    });

                    if (denied is not null)
                    {
                        if (denied.Status == TakeoverProcessStatus.Exited)
                            return new PromptWaitResult(true, save, null, null);
                        return new PromptWaitResult(false, save,
                            denied.Refusal ?? TakeoverRefusalReason.AmbiguousDialog, denied.Detail);
                    }

                    log.Warn($"Live (pid {proc.Id}) put up '{native.Title}' while closing; " +
                             $"answered with {(answer is null ? "nothing" : $"\"{answer}\"")} " +
                             $"({answered} of {timing.MaxPrompts})", job);
                }
            }

            await Task.Delay(300, ct).ConfigureAwait(false);
        }

        var status = actions.GetStatus(identity);
        if (status == TakeoverProcessStatus.Exited) return new PromptWaitResult(true, save, null, null);
        if (status != TakeoverProcessStatus.AliveAndExpected)
            return new PromptWaitResult(false, save, TakeoverRefusalReason.InaccessibleIdentity,
                "process identity changed at the end of the close budget");
        var ownership = actions.OwnershipOf(proc.Id);
        return ownership == LiveOwnership.ThisRun
            ? new PromptWaitResult(false, save, null, null)
            : new PromptWaitResult(false, save, ownership.ForOwnership(), "ownership changed at the end of the close budget");
    }

    // ------------------------------------------------------------------
    // Dialogs: which window is which
    // ------------------------------------------------------------------

    /// <summary>
    /// Whether a Live window is asking something, i.e. whether the session is blocked by it. Two
    /// signals, either sufficient: a native dialog class (Live's own prompts and file dialogs are
    /// common dialogs), or a main window that Windows has disabled because a modal is up. A window
    /// that is neither is one of Live's own panels, and answering it would press a key in a window
    /// nobody asked about.
    ///
    /// "Disabled" is read straight from the window, not through the automation tree: this is
    /// polled a few times a second for the whole close budget, and a UIA call per poll costs more
    /// than the answer is worth. A window that cannot be read counts as blocked, because guessing
    /// "not modal" is what lets a prompt go unanswered until the process is killed.
    /// </summary>
    public static bool BlocksSession(IntPtr main, TopLevelWindow window)
    {
        if (string.Equals(window.ClassName, NativeDialogClass, StringComparison.OrdinalIgnoreCase)) return true;
        if (main == IntPtr.Zero) return true;

        try
        {
            return !IsWindowEnabled(main);
        }
        catch
        {
            return true;
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowEnabled(IntPtr hWnd);

    /// <summary>
    /// Whether a window is a file dialog rather than a message box: it offers a field a file name
    /// can be written into. This is the distinction that decides "name and confirm" from "answer".
    /// </summary>
    public static bool IsFileSaveDialog(TopLevelWindow window)
    {
        var root = LiveUi.FromHandle(window.Handle);
        return root is not null && LiveUi.FindAnyEdit(root) is not null;
    }

    /// <summary>Whether the window is still on screen. A closed dialog stops being visible.</summary>
    private static bool WaitForDialogClosed(TopLevelWindow dialog, TimeSpan grace)
    {
        var deadline = DateTime.UtcNow + grace;

        while (DateTime.UtcNow < deadline)
        {
            if (!WindowControl.IsVisible(dialog.Handle)) return true;
            Thread.Sleep(150);
        }

        return !WindowControl.IsVisible(dialog.Handle);
    }

    /// <summary>
    /// Answers a classified message dialog with an exact discard label: first its posted
    /// accelerator, then a guarded click on that same button. There is no Escape fallback.
    /// </summary>
    private static string? Press(TopLevelWindow dialog, string[] labels, Func<bool>? mayInteract)
    {
        var root = LiveUi.FromHandle(dialog.Handle);
        IReadOnlyList<DialogButton> buttons =
            root is null ? Array.Empty<DialogButton>() : CollectButtons(root);

        if (Pick(buttons, labels) is not { } target) return null;

        if (mayInteract?.Invoke() != false &&
            DialogKey.ForLabel(target.Name, buttons.Select(b => b.Name)) is { } key &&
            InputSimulator.PostKey(dialog.Handle, key) &&
            WaitForDialogClosed(dialog, TimeSpan.FromSeconds(2))) return target.Name;

        if (mayInteract?.Invoke() == false) return null;

        if (WindowControl.TryActivateAndReport(dialog.Handle, attempts: 2).TargetIsForeground &&
            LiveUi.TryClick(target.Element) &&
            WaitForDialogClosed(dialog, TimeSpan.FromSeconds(2))) return target.Name;

        return null;
    }

    /// <summary>
    /// Interactive elements whose name is exactly one of the wanted labels, in the order the
    /// caller prefers them. Deliberately not a substring search: dialog button labels are short
    /// and "No" is a substring of "Monitor", "Analog" and "Not now".
    ///
    /// The preference order is the caller's, not the tree's. A Live message box exposes its own
    /// title-bar "Close" before the "No" that answers the question, so walking the tree and
    /// taking the first match would press the window's close box and leave the question asked.
    /// </summary>
    public static AutomationElement? FindButton(AutomationElement root, string[] labels) =>
        Pick(CollectButtons(root), labels)?.Element;

    /// <summary>Every button and menu item the dialog names, in tree order.</summary>
    public static IReadOnlyList<DialogButton> CollectButtons(AutomationElement root)
    {
        var candidates = new List<DialogButton>();

        foreach (var element in LiveUi.Descendants(root))
        {
            try
            {
                var type = element.Current.ControlType;
                if (type != ControlType.Button && type != ControlType.MenuItem) continue;

                var name = LiveUi.Name(element).Trim();
                if (name.Length > 0) candidates.Add(new DialogButton(name, element));
            }
            catch
            {
                // An element that cannot be read is not a button worth pressing.
            }
        }

        return candidates;
    }

    /// <summary>The wanted button, in the caller's preference order, or null when none is offered.</summary>
    public static DialogButton? Pick(IReadOnlyList<DialogButton> buttons, string[] labels)
    {
        foreach (var label in labels)
            foreach (var button in buttons)
                if (string.Equals(label, button.Name, StringComparison.OrdinalIgnoreCase))
                    return button;

        return null;
    }

    // ------------------------------------------------------------------
    // Unsaved state
    // ------------------------------------------------------------------

    /// <summary>
    /// Whether a Live window title says the set has changes that are not on disk. Live marks them
    /// with a trailing asterisk after the set name - "Untitled*", "My Song*" - so the marker is
    /// read before the " - Ableton" suffix, not at the end of the whole title.
    ///
    /// A title that cannot be read (blank, or blanked while Live renders) counts as unsaved: the
    /// point of the marker is to prove the work is safe, and "we could not tell" is not proof.
    /// </summary>
    public static bool HasUnsavedChanges(string? windowTitle)
    {
        if (string.IsNullOrWhiteSpace(windowTitle)) return true;

        var name = windowTitle.Trim();
        var separator = name.IndexOf(" - Ableton", StringComparison.OrdinalIgnoreCase);
        if (separator > 0) name = name[..separator];

        return name.TrimEnd().EndsWith('*');
    }

    // ------------------------------------------------------------------
    // Recovery naming
    // ------------------------------------------------------------------

    /// <summary>
    /// A file name for a set that has never been saved: what the window said it was, stamped with
    /// the time, in the recovery folder. The stamp is what makes a takeover safe to repeat, so the
    /// project part is the one that gets shortened, never the part that keeps names apart.
    /// </summary>
    public static string RecoveryName(string windowTitle, DateTimeOffset now)
    {
        const int stemBudget = 40;
        var stem = ProjectNameFromTitle(windowTitle);

        if (stem.Length > stemBudget) stem = stem[..stemBudget].TrimEnd('-', '.', ' ');
        if (stem.Length == 0) stem = "Live Set";

        return $"{stem}-{now:yyyyMMdd-HHmmss}";
    }

    /// <summary>
    /// Full path for a recovery save. The suffix keeps climbing while the name is taken, so a
    /// takeover cannot replace a file it did not create.
    /// </summary>
    public static string RecoveryPath(string windowTitle, string folder, DateTimeOffset now)
    {
        try
        {
            Directory.CreateDirectory(folder);
        }
        catch
        {
            // A dialog pointed at a folder that cannot be created will be reported by the caller.
        }

        var baseName = RecoveryName(windowTitle, now);
        var candidate = baseName;
        var suffix = 2;

        while (File.Exists(Path.Combine(folder, candidate + ".als")) ||
               Directory.Exists(Path.Combine(folder, candidate + ".als")) ||
               Directory.Exists(Path.Combine(folder, candidate)))
        {
            candidate = $"{baseName}-{suffix++}";
        }

        return Path.Combine(folder, candidate + ".als");
    }

    /// <summary>
    /// The project part of a Live window title: "My Song.als - Ableton Live 12 Suite" is
    /// "My Song", "Untitled*" is "Untitled". The asterisk is Live's dirty marker, not a character
    /// that belongs in a file name.
    /// </summary>
    public static string ProjectNameFromTitle(string windowTitle)
    {
        if (string.IsNullOrWhiteSpace(windowTitle)) return "Live Set";

        var name = windowTitle.Trim();

        var separator = name.IndexOf(" - Ableton", StringComparison.OrdinalIgnoreCase);
        if (separator > 0) name = name[..separator];

        name = name.TrimEnd('*', ' ');

        var extension = Math.Max(name.LastIndexOf('.'), name.LastIndexOf(".als", StringComparison.OrdinalIgnoreCase));
        if (extension > 0) name = name[..extension];

        var cleaned = new string(name
            .Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? ' ' : ch)
            .ToArray());

        while (cleaned.Contains("  ")) cleaned = cleaned.Replace("  ", " ");
        cleaned = cleaned.Trim(' ', '.', '-');

        return cleaned.Length == 0 ? "Live Set" : cleaned;
    }
}
