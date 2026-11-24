using System.Diagnostics;
using StemForge.Core.Live;
using StemForge.Core.Live.Automation;
using StemForge.Core.Logging;
using StemForge.Core.Support;
using Xunit;

namespace StemForge.Tests;

/// <summary>
/// The ownership preflight: the check that decides whether a takeover may touch an Ableton Live at
/// all, as opposed to how it touches one it is entitled to drive.
///
/// Before this existed, <see cref="LiveSessionTakeover.CloseAllAsync"/> swept the process table for
/// anything named <c>Ableton Live*</c> and the only barrier left in the path was the unsaved-work
/// policy - which a successful save removes. So a user's open set was closed as soon as it could be
/// written to the recovery folder, and the suite pinned exactly that: a session nobody had claimed
/// was expected to close. These cases hold the opposite, and they count the interactions, because
/// "refused" that still pressed Ctrl+S is the same defect with a different return value.
///
/// The reason codes are asserted here too. A refusal at the preflight and a refusal at the
/// unsaved-work safeguard are the two answers a live V4 leg has to tell apart, and one of them is
/// the result it is looking for.
/// </summary>
public sealed class LiveOwnershipGateTests
{
    private static TakeoverTiming Timing(int closeBudgetMs = 1200, int graceMs = 1500, int maxPrompts = 0) =>
        new(TimeSpan.FromMilliseconds(graceMs),
            TimeSpan.FromMilliseconds(graceMs),
            TimeSpan.FromMilliseconds(graceMs),
            TimeSpan.FromMilliseconds(closeBudgetMs),
            maxPrompts);

    /// <summary>A session plus the actions recorded against it. Titles here have to carry the unsaved
    /// marker the way Live writes it - before " - Ableton", not before the extension - because a
    /// title the reader calls clean is a session the run is entitled to close, and the case would
    /// then be proving nothing about the safeguard it names.</summary>
    private sealed class Harness : IDisposable
    {
        private readonly List<string> _lines = new();

        internal Harness(string title)
        {
            Workspace = new TempWorkspace();
            Session = new FakeLiveSession(title);
            Proc = Process.GetCurrentProcess();
            Log = new RunLog(Workspace.Path("ownership.log"));
            Log.EntryWritten += (_, entry) =>
            {
                lock (_lines) _lines.Add(entry.Message);
            };

            Activations = 0;
            Actions.Activate = _ =>
            {
                Activations++;
                return false;
            };
        }

        internal TempWorkspace Workspace { get; }

        internal FakeLiveSession Session { get; }

        internal FakeTakeoverActions Actions { get; } = new();

        internal RunLog Log { get; }

        internal Process Proc { get; }

        internal int Activations { get; private set; }

        internal string LogText
        {
            get
            {
                lock (_lines) return string.Join("\n", _lines);
            }
        }

        internal Task<SessionCloseResult> CloseAsync(
            LiveOwnership ownership, ITakeoverWindowObserver? windows = null) =>
            LiveSessionTakeover.CloseSessionAsync(
                Proc, ownership, Log, null, CancellationToken.None, Actions, Timing(), windows);

        /// <summary>
        /// Nothing at all may reach a session this run did not start. Asserted as one call because
        /// the four counters are one claim, and a test that checked them one at a time would stop at
        /// the first and never observe the others - the same reason the copy gate runs its absence
        /// checks before its presence checks.
        /// </summary>
        internal void AssertNothingWasTouched(string? extra = null)
        {
            var touched = $"saves={Actions.Saves} activations={Activations} closes={Actions.Closes} " +
                          $"terminations={Actions.Terminations} saveTarget={Actions.SaveTarget}";

            Assert.True(
                Actions.Saves == 0 && Activations == 0 && Actions.Closes == 0 &&
                Actions.Terminations == 0 && Actions.SaveTarget == IntPtr.Zero,
                $"the preflight let a takeover interact with a session it had just refused: {touched}" +
                (string.IsNullOrEmpty(extra) ? "" : $"\n{extra}") + $"\n--- log ---\n{LogText}");
        }

        public void Dispose()
        {
            Log.Dispose();
            Session.Dispose();
            Proc.Dispose();
            Workspace.Dispose();
        }
    }

    [Theory]
    [InlineData(LiveOwnership.UserOwned, "unowned-session")]
    [InlineData(LiveOwnership.ThisAppEarlier, "owned-by-another-run")]
    [InlineData(LiveOwnership.AnotherAgent, "owned-by-another-run")]
    [InlineData(LiveOwnership.Unknown, "inaccessible-identity")]
    public async Task ASessionThisRunDidNotStartIsRefusedBeforeAnythingIsTouched(
        LiveOwnership ownership, string expectedCode)
    {
        var before = InputSimulator.InjectionAttempts;

        // A title with the unsaved marker and a name that looks like a saved set: both are the kinds
        // of session the old sweep used to close, and neither is allowed to change the answer here.
        using var harness = new Harness($"TakeoverOwnership {ownership}* - Ableton Live 12 Suite");

        var result = await harness.CloseAsync(ownership);

        Assert.Equal(SessionClose.Refused, result.Outcome);
        Assert.Equal(expectedCode, result.Reason!.Value.Code());
        Assert.Contains("left open untouched", result.Message);
        Assert.Contains(expectedCode, harness.LogText);
        Assert.Contains("before any interaction", harness.LogText);
        harness.AssertNothingWasTouched();
        Assert.Equal(before, InputSimulator.InjectionAttempts);
    }

    [Theory]
    [InlineData("TakeoverOwnership dirty* - Ableton Live 12 Suite")]
    [InlineData("Untitled* - Ableton Live 12 Suite")]
    [InlineData("My Song.als - Ableton Live 12 Suite")]
    [InlineData("My Song.als* - Ableton Live 12 Suite")]
    public async Task EveryKindOfForeignSetGetsTheSameRefusalRegardlessOfItsTitle(string title)
    {
        using var harness = new Harness(title);

        var result = await harness.CloseAsync(LiveOwnership.UserOwned);

        Assert.Equal(SessionClose.Refused, result.Outcome);
        Assert.Equal(TakeoverRefusalReason.UnownedSession, result.Reason);
        harness.AssertNothingWasTouched();
    }

    /// <summary>
    /// The control leg. A refusal for everything would redden every case above as loudly as a gate
    /// that lets everything through, so one case has to show the gate letting its own session past.
    /// What it proves is that the close was reached, not that a save was performed: this session's
    /// title carries no unsaved marker, so the run correctly asks it for nothing - and the saved
    /// path through the same gate is the first case of <see cref="LiveTakeoverCloseTests"/>.
    /// </summary>
    [Fact]
    public async Task ThisRunsOwnSessionIsStillClosedByTheRunThatStartedIt()
    {
        using var harness = new Harness("TakeoverOwnership Mine.als - Ableton Live 12 Suite");
        harness.Actions.OnClose = () =>
        {
            harness.Session.CloseMain();
            harness.Actions.Alive = false;
        };

        var result = await harness.CloseAsync(LiveOwnership.ThisRun);

        Assert.Equal(SessionClose.Closed, result.Outcome);
        Assert.Equal(0, harness.Actions.Saves);
        Assert.Equal(1, harness.Actions.Closes);
        Assert.Equal(0, harness.Actions.Terminations);
        Assert.Null(result.Reason);
        Assert.Contains("closing Live session", harness.LogText);
    }

    /// <summary>
    /// The distinction a live V4 leg is built on, in one test: a refusal raised by the ownership
    /// preflight and a refusal raised by the unsaved-work safeguard must not be interchangeable. The
    /// first means the leg never got to its subject; the second is the result.
    /// </summary>
    [Fact]
    public async Task AnOwnedSessionHoldingUnsavedWorkRefusesForADifferentReasonThanAnUnownedOne()
    {
        SessionCloseResult unownedResult;
        using (var unowned = new Harness("TakeoverOwnership V4* - Ableton Live 12 Suite"))
        {
            unownedResult = await unowned.CloseAsync(LiveOwnership.UserOwned);
            Assert.Equal(SessionClose.Refused, unownedResult.Outcome);
            Assert.Equal(TakeoverRefusalReason.UnownedSession, unownedResult.Reason);
            unowned.AssertNothingWasTouched();
        }

        using var owned = new Harness("TakeoverOwnership V4* - Ableton Live 12 Suite");
        var windows = new RecordingTakeoverWindowObserver();

        // Activation is claimed, exactly as the close-path suite claims it, so the flow reaches the
        // one call a takeover really injects. The verdict back is not invented: it is what the real
        // guard says about this fake window, on this desktop, at this moment - the session never
        // takes the foreground, so the keystroke meant for an unsaved set is refused and the work
        // stays unsaved. That is the situation a live V4 leg produces on purpose.
        owned.Actions.Activate = _ => true;
        var verdict = GuardedInput.PressChord(
            owned.Session.MainHandle, InputSimulator.VkControl, InputSimulator.VkS, "asked Live to save");
        Assert.False(verdict.Injected, "the fake session somehow took the foreground during the suite");
        owned.Actions.SaveVerdict = verdict;

        var ownedResult = await owned.CloseAsync(LiveOwnership.ThisRun, windows);

        Assert.Equal(SessionClose.Refused, unownedResult.Outcome);
        Assert.Equal(TakeoverRefusalReason.UnownedSession, unownedResult.Reason);

        Assert.True(ownedResult.Outcome == SessionClose.Refused,
            $"expected Refused, got {ownedResult.Outcome} (save={ownedResult.Save}): {ownedResult.Message}" +
            $"\ncloses={owned.Actions.Closes} terminations={owned.Actions.Terminations} saves={owned.Actions.Saves}" +
            $"\n--- log ---\n{owned.LogText}");
        Assert.True(ownedResult.Reason == TakeoverRefusalReason.UnsavedWork,
            $"expected UnsavedWork, got {ownedResult.Reason}: {ownedResult.Message}\n--- log ---\n{owned.LogText}" +
            $"\n--- census ---\n{windows.Describe()}");
        Assert.Equal(TakeoverRefusalReason.UnsavedWork, ownedResult.Reason);
        Assert.Equal(SaveState.Failed, ownedResult.Save);
        Assert.Equal(1, owned.Actions.Saves);
        Assert.Equal(0, owned.Actions.Terminations);
        Assert.True(WindowControl.IsVisible(owned.Session.MainHandle),
            $"the session must be left open: {ownedResult.Message}\n--- log ---\n{owned.LogText}");

        // Two different codes for two different refusals, and neither wording swallowed the other.
        Assert.NotEqual(unownedResult.Reason!.Value.Code(), ownedResult.Reason!.Value.Code());
        Assert.DoesNotContain("unsaved-work", unownedResult.Message);
        Assert.Contains("unsaved changes", ownedResult.Message);
    }

    /// <summary>
    /// A refusal is an answer, not a state that corrodes the session. After the run stopped at the
    /// preflight, the same session presented as this run's is taken over normally - save asked, set
    /// written, window closed - so the leg that refused can be re-run once the desktop has been
    /// sorted out, without a restart of anything.
    /// </summary>
    [Fact]
    public async Task ARefusedSessionIsTakeableOnceItsOwnershipIsThisRuns()
    {
        using (var harness = new Harness("TakeoverOwnership Recovered* - Ableton Live 12 Suite"))
        {
            var refused = await harness.CloseAsync(LiveOwnership.UserOwned);
            Assert.Equal(SessionClose.Refused, refused.Outcome);
            harness.AssertNothingWasTouched();
        }

        // The same kind of session, now provably ours: the takeover runs the whole path it withheld.
        using var second = new Harness("TakeoverOwnership Recovered* - Ableton Live 12 Suite");
        second.Actions.Activate = _ => true;
        FakeSaveDialog? dialog = null;
        second.Actions.OnSave = () =>
        {
            dialog = second.Session.RaiseDialog(() => new FakeSaveDialog(FakeSaveDialog.Confirm.WritesTheFile));
            dialog.FormClosed += (_, _) =>
            {
                second.Session.CloseMain();
                second.Actions.Alive = false;
            };
        };

        var closed = await second.CloseAsync(LiveOwnership.ThisRun);

        Assert.True(closed.Outcome == SessionClose.Closed,
            $"expected Closed, got {closed.Outcome} (save={closed.Save}, reason={closed.Reason}): " +
            $"{closed.Message}\n--- log ---\n{second.LogText}");
        Assert.Equal(SessionClose.Closed, closed.Outcome);
        Assert.Equal(SaveState.Saved, closed.Save);
        Assert.Equal(1, second.Actions.Saves);
        Assert.NotNull(dialog);
        Assert.True(File.Exists(dialog!.WrittenPath),
            $"the recovery file the save dialog named is not on disk: {dialog.WrittenPath} " +
            $"(write error: {dialog.WriteError ?? "<none recorded>"})");
    }

    [Theory]
    [InlineData(TakeoverRefusalReason.UnownedSession, "unowned-session")]
    [InlineData(TakeoverRefusalReason.OwnedByAnotherRun, "owned-by-another-run")]
    [InlineData(TakeoverRefusalReason.UnsavedWork, "unsaved-work")]
    [InlineData(TakeoverRefusalReason.InaccessibleIdentity, "inaccessible-identity")]
    [InlineData(TakeoverRefusalReason.SessionWouldNotClose, "session-would-not-close")]
    [InlineData(TakeoverRefusalReason.UnresolvedDialog, "unresolved-dialog")]
    [InlineData(TakeoverRefusalReason.AmbiguousDialog, "ambiguous-dialog")]
    public void EveryRefusalReasonHasItsOwnStableCode(TakeoverRefusalReason reason, string code)
    {
        Assert.Equal(code, reason.Code());
        Assert.NotEmpty(reason.Guidance());
    }

    [Fact]
    public void TheCodesAreAllDistinctAndNoneOfThemIsTheGenericOne()
    {
        var codes = Enum.GetValues<TakeoverRefusalReason>().Select(r => r.Code()).ToList();

        Assert.Equal(codes.Count, codes.Distinct().Count());
        Assert.DoesNotContain("unknown-refusal", codes);
    }

    /// <summary>
    /// The operator-facing half of the distinction. The sentences are Core data precisely so this can
    /// be asserted instead of promised: five codes that all printed the same line would leave four
    /// different fixes to be guessed from a log.
    /// </summary>
    [Theory]
    [InlineData("unowned-session")]
    [InlineData("owned-by-another-run")]
    [InlineData("unsaved-work")]
    [InlineData("inaccessible-identity")]
    [InlineData("session-would-not-close")]
    [InlineData("unresolved-dialog")]
    [InlineData("ambiguous-dialog")]
    public void EachRefusalCodeShowsTheOperatorItsOwnSentence(string code)
    {
        var sentence = TakeoverRefusalReasons.RowSentenceForCode(code);

        Assert.False(string.IsNullOrWhiteSpace(sentence), $"no row sentence at all for {code}");

        // Every one of them says the session was left alone, which is the promise §7 is about.
        Assert.Contains("Nothing", sentence, StringComparison.Ordinal);

        var sentences = Enum.GetValues<TakeoverRefusalReason>().Select(r => r.Code())
            .Select(TakeoverRefusalReasons.RowSentenceForCode).ToList();

        Assert.True(sentences.Distinct().Count() == sentences.Count,
            $"only {sentences.Distinct().Count()} of {sentences.Count} refusal codes read as their own line: " +
            string.Join(" | ", sentences));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a-code-from-a-newer-build")]
    public void ARefusalWithoutAKnownCodeGetsTheGenericSentenceAndNotSomeoneElses(string? code)
    {
        Assert.Equal(
            "Live was left as it is: your open sessions were not touched.",
            TakeoverRefusalReasons.RowSentenceForCode(code));
    }

    [Fact]
    public void TheRefusalExceptionCarriesItsReasonIntoTheExitCodePath()
    {
        var ex = new LiveTakeoverRefusedException(
            "My Song.als - Ableton Live 12 Suite", "left open untouched", TakeoverRefusalReason.UnownedSession);

        Assert.Equal(TakeoverRefusalReason.UnownedSession, ex.Reason);
        Assert.Equal("unowned-session", ex.ReasonCode);

        // The old two-argument form still means the safeguard it used to mean, so nothing that threw
        // it before this change silently changes classification.
        Assert.Equal(TakeoverRefusalReason.UnsavedWork,
            new LiveTakeoverRefusedException("t", "m").Reason);
    }

    [Fact]
    public void EachOwnershipThatIsNotOursMapsToExactlyOneRefusalReason()
    {
        Assert.Equal(TakeoverRefusalReason.UnownedSession, LiveOwnership.UserOwned.ForOwnership());
        Assert.Equal(TakeoverRefusalReason.OwnedByAnotherRun, LiveOwnership.ThisAppEarlier.ForOwnership());
        Assert.Equal(TakeoverRefusalReason.OwnedByAnotherRun, LiveOwnership.AnotherAgent.ForOwnership());
        Assert.Equal(TakeoverRefusalReason.InaccessibleIdentity, LiveOwnership.Unknown.ForOwnership());

        // ThisRun is not a refusal at the preflight: it is the answer that lets the run go on and
        // find out, on its own session, whether the work can be saved.
        Assert.NotEqual(TakeoverRefusalReason.UnownedSession, LiveOwnership.ThisRun.ForOwnership());
    }
}
