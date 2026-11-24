using System.Diagnostics;
using StemForge.Core.Live;
using StemForge.Core.Live.Automation;
using StemForge.Core.Logging;
using StemForge.Core.Support;
using Xunit;

namespace StemForge.Tests;

public sealed class LiveTakeoverTerminationSafetyTests
{
    private static TakeoverTiming Timing(int closeBudgetMs = 700, int graceMs = 400, int maxPrompts = 3) =>
        new(TimeSpan.FromMilliseconds(graceMs),
            TimeSpan.FromMilliseconds(400),
            TimeSpan.FromMilliseconds(400),
            TimeSpan.FromMilliseconds(closeBudgetMs),
            MaxPrompts: maxPrompts);

    [Fact]
    public async Task ACaptionlessOwnedModalBlocksEvenWithoutATitle()
    {
        using var harness = new Harness("TakeoverFixture Clean - Ableton Live 12 Suite");
        FakeMessageBox? prompt = null;

        harness.Actions.OnClose = () =>
            prompt = harness.Session.RaiseMessageBox(actsOnDiscardKey: false, title: string.Empty);

        var result = await harness.CloseAsync(Timing());

        Assert.Equal(SessionClose.Refused, result.Outcome);
        Assert.Equal(SaveState.NoUnsavedChanges, result.Save);
        Assert.Equal(1, harness.Actions.Closes);
        Assert.Equal(0, harness.Actions.Terminations);
        Assert.True(WindowControl.IsVisible(prompt!.Handle), "the unresolved prompt must remain open");
        Assert.False(prompt.EscapeReceived, "an unrecognized prompt must not be dismissed with Escape");
    }

    [Fact]
    public async Task ASavedSessionWithALateCaptionlessDialogIsRefusedAndNeverTerminated()
    {
        using var harness = new Harness("TakeoverFixture Saved* - Ableton Live 12 Suite");
        FakeMessageBox? prompt = null;

        harness.Actions.OnSave = () =>
            harness.Session.SetTitle("TakeoverFixture Saved - Ableton Live 12 Suite");
        harness.Actions.OnClose = () =>
            prompt = harness.Session.RaiseMessageBox(actsOnDiscardKey: false, title: string.Empty);

        var result = await harness.CloseAsync(Timing());

        Assert.Equal(SessionClose.Refused, result.Outcome);
        Assert.Equal(SaveState.Saved, result.Save);
        Assert.Equal(0, harness.Actions.Terminations);
        Assert.True(WindowControl.IsVisible(prompt!.Handle));
    }

    /// <summary>
    /// The census a healthy owned session shows: one visible, enabled, titled main window and no
    /// dialog. The handle is the fake session's real window, because the takeover re-reads the
    /// unsaved marker from the window itself and a made-up handle would read back blank.
    /// </summary>
    private static WindowCensus CleanCensus(Harness harness, long mainGeneration = 1)
    {
        var identity = ScriptedWindows.Identity(harness.Proc);
        var main = ScriptedWindows.MainInstance(identity, harness.Session.MainHandle, mainGeneration);
        return ScriptedWindows.Census(identity, true, null,
            ScriptedWindows.MainWindow(main, "TakeoverFixture Clean - Ableton Live 12 Suite"));
    }

    [Fact]
    public async Task AReusedMainHandleCannotReceiveCloseOrTermination()
    {
        using var harness = new Harness("TakeoverFixture Clean - Ableton Live 12 Suite");
        var windows = new ScriptedTakeoverWindowObserver(CleanCensus(harness, mainGeneration: 1))
        {
            Fallback = CleanCensus(harness, mainGeneration: 2),
        };

        var result = await harness.CloseAsync(Timing(), LiveOwnership.ThisRun, windows);

        Assert.Equal(SessionClose.Refused, result.Outcome);
        Assert.Equal(TakeoverRefusalReason.InaccessibleIdentity, result.Reason);
        Assert.Equal(0, harness.Actions.Saves);
        Assert.Equal(0, harness.Actions.Closes);
        Assert.Equal(0, harness.Actions.TerminationAttempts);
        Assert.Equal(0, harness.Actions.Terminations);
        Assert.True(WindowControl.IsVisible(harness.Session.MainHandle), "the session must be left open");
    }

    [Fact]
    public async Task AProcessThatExitsDuringEnumerationIsReportedGoneWithoutTermination()
    {
        using var harness = new Harness("TakeoverFixture Clean - Ableton Live 12 Suite");
        var clear = CleanCensus(harness);

        // Five censuses cover every boundary the takeover runs before it asks the window to close.
        // Anything observed after the process is gone comes from this torn one, which is what an
        // enumeration interrupted by an exit looks like.
        var windows = new ScriptedTakeoverWindowObserver(clear, clear, clear, clear, clear)
        {
            Fallback = ScriptedWindows.Census(
                ScriptedWindows.Identity(harness.Proc), false,
                "the window enumeration was interrupted by the process going away",
                Array.Empty<WindowObservation>()),
        };

        harness.Actions.OnClose = () =>
        {
            harness.Session.CloseMain();
            harness.Actions.Alive = false;
        };

        var result = await harness.CloseAsync(Timing(), LiveOwnership.ThisRun, windows);

        Assert.Equal(SessionClose.Closed, result.Outcome);
        Assert.Equal("closed", result.Message);
        Assert.Equal(1, harness.Actions.Closes);
        Assert.Equal(0, harness.Actions.TerminationAttempts);
        Assert.Equal(0, harness.Actions.Terminations);
        // The torn census is never consumed: every boundary re-reads the process identity before it
        // asks the observer anything, so an exit that raced the enumeration is reported as gone
        // instead of being enumerated into a kill permit.
        Assert.Equal(5, windows.Calls);
    }

    [Fact]
    public async Task AnUnknownOwnershipSessionIsRefusedBeforeObservationOrInput()
    {
        using var harness = new Harness("TakeoverFixture Dirty* - Ableton Live 12 Suite");

        var result = await harness.CloseAsync(Timing(), LiveOwnership.Unknown);

        Assert.Equal(SessionClose.Refused, result.Outcome);
        Assert.Equal(TakeoverRefusalReason.InaccessibleIdentity, result.Reason);
        Assert.Contains("cannot be trusted", result.Message);
        Assert.Equal(0, harness.Activations);
        Assert.Equal(0, harness.Actions.Saves);
        Assert.Equal(0, harness.Actions.Closes);
        Assert.Equal(0, harness.Actions.TerminationAttempts);
        Assert.Equal(0, harness.Actions.Terminations);
    }

    [Fact]
    public async Task AnUnknownOwnershipSessionDoesNotEvenAskTheWindowObserver()
    {
        using var harness = new Harness("TakeoverFixture Clean - Ableton Live 12 Suite");
        var windows = new ScriptedTakeoverWindowObserver(CleanCensus(harness))
        {
            Fallback = CleanCensus(harness),
        };

        var result = await harness.CloseAsync(Timing(), LiveOwnership.Unknown, windows);

        Assert.Equal(SessionClose.Refused, result.Outcome);
        Assert.Equal(0, windows.Calls);
        Assert.Equal(0, harness.Actions.Terminations);
    }

    /// <summary>
    /// The clear case, named because every refusal rule in this file is only believable if a census
    /// that says "nothing is blocking it" still gets the session closed. Live that ignores its close
    /// request is what the bounded terminate exists for; the unsafe path is the one where a kill is
    /// authorised by an unclear census.
    /// </summary>
    [Fact]
    public async Task ACleanSessionWithNoBlockingWindowsStillTerminates()
    {
        using var harness = new Harness("TakeoverFixture Clean - Ableton Live 12 Suite");
        var windows = new ScriptedTakeoverWindowObserver(CleanCensus(harness))
        {
            Fallback = CleanCensus(harness),
        };

        var result = await harness.CloseAsync(Timing(closeBudgetMs: 1200), LiveOwnership.ThisRun, windows);

        Assert.Equal(SessionClose.Closed, result.Outcome);
        Assert.Equal(SaveState.NoUnsavedChanges, result.Save);
        Assert.Equal("terminated", result.Message);
        Assert.Equal(1, harness.Actions.Closes);
        Assert.Equal(1, harness.Actions.Terminations);
    }

    /// <summary>
    /// A prompt that is still standing once the prompt budget is exhausted has to be the refusal.
    /// Falling through that branch would reach the policy code that terminates a session with a
    /// live dialog in front of it - the one case where the save was proven, the ownership was
    /// proven, and the kill would still be wrong, because a discard nobody pressed is not an answer.
    ///
    /// The prompt offers "OK" and "Cancel". "OK" is on the authorised message-button list, so the
    /// census recognises a real prompt and the loop does spend its one allowed answer - but "OK" is
    /// not a discard label, so answering stops before anything is posted, clicked or activated.
    /// That keeps the row deterministic and off the operator's screen: a prompt that merely ignored
    /// a posted accelerator would have escalated to a real foreground attempt and a real click.
    /// </summary>
    [Fact]
    public async Task APersistentPromptAfterMaxPromptsRefusesInsteadOfFallingThrough()
    {
        var before = InputSimulator.InjectionAttempts;
        using var harness = new Harness("TakeoverFixture Clean - Ableton Live 12 Suite");
        FakeMessageBox? prompt = null;

        harness.Actions.OnClose = () => prompt = harness.Session.RaiseMessageBox(
            actsOnDiscardKey: false, labels: new[] { "OK", "Cancel" });

        var result = await harness.CloseAsync(Timing(closeBudgetMs: 6000, maxPrompts: 1));

        Assert.Equal(SessionClose.Refused, result.Outcome);
        Assert.Equal(TakeoverRefusalReason.UnresolvedDialog, result.Reason);
        Assert.Equal(SaveState.NoUnsavedChanges, result.Save);
        Assert.Contains("1-prompt budget", result.Message);
        Assert.Equal(1, harness.Actions.Closes);
        Assert.Equal(0, harness.Actions.TerminationAttempts);
        Assert.Equal(0, harness.Actions.Terminations);

        Assert.NotNull(prompt);
        Assert.True(WindowControl.IsVisible(prompt!.Handle), "the unanswered prompt must be left for the user");
        Assert.False(prompt!.DiscardKeyReceived, "no discard answer may be claimed against a prompt that offers none");
        Assert.Equal(before, InputSimulator.InjectionAttempts);
    }

    [Fact]
    public async Task AMainlessSessionWithAModalIsNotTerminated()
    {
        using var harness = new Harness("TakeoverFixture Clean - Ableton Live 12 Suite");
        var identity = ScriptedWindows.Identity(harness.Proc);
        var main = ScriptedWindows.MainInstance(identity, harness.Session.MainHandle);
        var modal = ScriptedWindows.Child(identity, new IntPtr(main.Handle.ToInt64() + 4), className: "#32770");

        // The window is on screen but names itself nothing, so there is no unambiguous main to act
        // on - while a modal of ours is up. Choosing a window to terminate from that is a guess.
        var census = ScriptedWindows.Census(identity, true, null,
            ScriptedWindows.MainWindow(main, title: string.Empty),
            ScriptedWindows.Modal(modal, main.Handle));
        var windows = new ScriptedTakeoverWindowObserver(census) { Fallback = census };

        var result = await harness.CloseAsync(Timing(), LiveOwnership.ThisRun, windows);

        Assert.Equal(SessionClose.Refused, result.Outcome);
        Assert.Equal(TakeoverRefusalReason.AmbiguousDialog, result.Reason);
        Assert.Equal(0, harness.Activations);
        Assert.Equal(0, harness.Actions.Saves);
        Assert.Equal(0, harness.Actions.Closes);
        Assert.Equal(0, harness.Actions.TerminationAttempts);
        Assert.Equal(0, harness.Actions.Terminations);
    }

    [Fact]
    public async Task AReusedPidFailsThePreterminationIdentityCheck()
    {
        using var harness = new Harness("TakeoverFixture Clean - Ableton Live 12 Suite");
        var windows = new ScriptedTakeoverWindowObserver(CleanCensus(harness))
        {
            Fallback = CleanCensus(harness),
        };

        // The pid is re-used between the close request and the termination permit: the held identity
        // is the only thing standing between this run and somebody else's process.
        harness.Actions.OnClose = () => harness.Actions.IdentityValid = false;

        var result = await harness.CloseAsync(Timing(), LiveOwnership.ThisRun, windows);

        Assert.Equal(SessionClose.Refused, result.Outcome);
        Assert.Equal(TakeoverRefusalReason.InaccessibleIdentity, result.Reason);
        Assert.Equal(1, harness.Actions.Closes);
        Assert.Equal(0, harness.Actions.TerminationAttempts);
        Assert.Equal(0, harness.Actions.Terminations);
        Assert.True(WindowControl.IsVisible(harness.Session.MainHandle), "the session must be left open");
    }

    private sealed class Harness : IDisposable
    {
        private readonly List<string> _lines = new();

        internal Harness(string title)
        {
            Workspace = new TempWorkspace();
            Session = new FakeLiveSession(title);
            Proc = Process.GetCurrentProcess();
            Log = new RunLog(Workspace.Path("termination-safety.log"));
            Actions.Activate = _ =>
            {
                Activations++;
                return true;
            };
            Log.EntryWritten += (_, entry) =>
            {
                lock (_lines) _lines.Add(entry.Message);
            };
        }

        internal TempWorkspace Workspace { get; }
        internal FakeLiveSession Session { get; }
        internal FakeTakeoverActions Actions { get; } = new();
        internal RunLog Log { get; }
        internal Process Proc { get; }
        internal int Activations { get; private set; }

        internal Task<SessionCloseResult> CloseAsync(
            TakeoverTiming timing,
            LiveOwnership ownership = LiveOwnership.ThisRun,
            ITakeoverWindowObserver? windows = null) =>
            LiveSessionTakeover.CloseSessionAsync(
                Proc, ownership, Log, null, CancellationToken.None, Actions, timing, windows);

        public void Dispose()
        {
            Log.Dispose();
            Session.Dispose();
            Proc.Dispose();
            Workspace.Dispose();
        }
    }
}
