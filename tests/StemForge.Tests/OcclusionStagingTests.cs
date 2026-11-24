using System.Drawing;
using StemForge.Core.Live.Automation;
using StemForge.Core.Models;
using Xunit;

#if STEMFORGE_TEST_HOOKS
/// <summary>
/// The staging hook, run against a desktop this file made.
///
/// The hook exists because the state it produces - this run's own window standing on Live's click
/// target - otherwise arrives only when a person happens to focus the app during the seconds the clip
/// search takes. That made a validation leg a race, and a leg that races is a leg that reports its own
/// timing rather than the product's. Everything below is therefore driven by an <c>armed</c> parameter
/// and a fake surface: no environment variable is set by a test, no window is raised, and no clock is
/// trusted.
///
/// The last three cases before the final two are the reason the hook is worth having at all. They run
/// staging and the recovery through one recorded desktop, so the order - raise our window, then ask the
/// guard, then move, then click, then put it back - is asserted rather than inferred from a log line
/// that happened to be in the right place. The final two ask what a fake desktop cannot: where in the
/// real runner the hook is called at all, and what that runner aims a coordinate click from once the
/// guard has refused.
/// </summary>
public sealed class OcclusionStagingTests
{
    private static readonly WindowRect Live = new(-8, -8, 1936, 1066);
    private static readonly WindowRect Ours = new(420, 240, 700, 520);
    private static readonly Point At = new(669, 652);

    private const string OurTitle = "Skeer autoSTEM";
    private static readonly IntPtr OursHandle = new(0x1234);

    /// <summary>
    /// One desktop for both halves of the leg: what the staging hook may read and raise, and what the
    /// recovery may measure, move and click. Every step is recorded, so an order claim is a list
    /// comparison and not a reading of prose.
    /// </summary>
    private sealed class FakeDesktop : OcclusionStaging.ISurface, OcclusionRecovery.ISurface
    {
        public List<string> Steps { get; } = new();
        public List<WindowRect> Placements { get; } = new();

        /// <summary>Set this to another process id to make the window somebody else's.</summary>
        public uint OwnerPid = (uint)Environment.ProcessId;

        public IntPtr OwnMainWindow
        {
            get
            {
                Steps.Add("own-window");
                return Handle;
            }
        }

        public IntPtr Handle = OursHandle;
        public bool RaiseSucceeds = true;

        public uint ProcessIdOf(IntPtr window)
        {
            Steps.Add("process-id");
            return OwnerPid;
        }

        public WindowRect? RectOf(IntPtr window)
        {
            Steps.Add("measure");
            return Ours;
        }

        public string TitleOf(IntPtr window)
        {
            Steps.Add("title");
            return OurTitle;
        }

        public bool Raise(IntPtr window)
        {
            Steps.Add("raise");
            return RaiseSucceeds;
        }

        public IntPtr WindowCovering(Point at)
        {
            Steps.Add("hit-test");
            return Handle;
        }

        public bool TryMove(IntPtr window, WindowRect to, out WindowRect whereItLanded)
        {
            Steps.Add($"move {to.X},{to.Y}");
            Placements.Add(to);
            whereItLanded = to;
            return true;
        }

        public void FocusTarget() => Steps.Add("focus");

        public InjectionResult RetryClick()
        {
            Steps.Add("click");
            return new InjectionResult(
                InjectionOutcome.Injected, "injected", "selected the clip slot after moving our window");
        }

        public InjectionResult? ControlledFailureAfterMove()
        {
            if (ControlledFailure is null) return null;
            Steps.Add("controlled-failure");
            return ControlledFailure;
        }

        public InjectionResult? ControlledFailure;
    }

    private static OcclusionStaging.Decision Stage(FakeDesktop desktop, bool armed = true) =>
        OcclusionStaging.Stage(desktop, armed);

    [Fact]
    public void AnUnarmedLegRaisesNothingAndSaysNothing()
    {
        var desktop = new FakeDesktop();

        var decision = Stage(desktop, armed: false);

        Assert.Equal(OcclusionStaging.Outcome.NotArmed, decision.Result);
        Assert.Equal(string.Empty, decision.Sentence);
        Assert.Empty(desktop.Steps);
    }

    /// <summary>
    /// The whole positive path, and the order it has to happen in: the window is identified before it
    /// is owned up to, ownership is proved before anything is raised, and the rectangle that goes into
    /// the log is read after the raise rather than assumed from what the leg hoped for.
    /// </summary>
    [Fact]
    public void TheHookReadsItsOwnWindowProvesOwnershipAndThenRaisesIt()
    {
        var desktop = new FakeDesktop();

        var decision = Stage(desktop);

        Assert.Equal(OcclusionStaging.Outcome.Staged, decision.Result);
        Assert.Equal(["own-window", "process-id", "raise", "measure", "title"], desktop.Steps);
    }

    [Fact]
    public void TheStagedSentenceNamesTheWindowAndWhereItNowIs()
    {
        var decision = Stage(new FakeDesktop());

        Assert.Contains("staging hook:", decision.Sentence);
        Assert.Contains($"'{OurTitle}'", decision.Sentence);
        Assert.Contains("420,240 700x520", decision.Sentence);
        Assert.Contains($"(pid {Environment.ProcessId})", decision.Sentence);
    }

    /// <summary>
    /// A console host owns no main window, which is the honest reason a headless leg cannot show this
    /// recovery: there is nothing here to put over the target. The leg is invalid, not failed, and the
    /// verdict says so before any activation is asked for.
    /// </summary>
    [Fact]
    public void AProcessOwningNoWindowStagesNothingAndIsToldItIsValidNoLeg()
    {
        var desktop = new FakeDesktop { Handle = IntPtr.Zero };

        var decision = Stage(desktop);

        Assert.Equal(OcclusionStaging.Outcome.NoWindowOfOurOwn, decision.Result);
        Assert.Equal(["own-window"], desktop.Steps);
        Assert.DoesNotContain("raise", desktop.Steps);
    }

    /// <summary>
    /// The ownership test is what keeps a hook that stages a window from becoming a hook that shoves
    /// some other application's window around. Delete it and this case goes red on the "raise" step,
    /// not on the verdict alone.
    /// </summary>
    [Fact]
    public void AWindowBelongingToAnotherProcessIsNeverRaised()
    {
        var desktop = new FakeDesktop { OwnerPid = 999999u };

        var decision = Stage(desktop);

        Assert.Equal(OcclusionStaging.Outcome.WindowIsNotOurs, decision.Result);
        Assert.DoesNotContain("raise", desktop.Steps);
        Assert.Contains("nothing was raised", decision.Sentence);
    }

    /// <summary>
    /// Windows can decline the foreground, and a declined raise is not a covered point. The sentence
    /// says the point is not known to be covered rather than claiming the staging happened.
    /// </summary>
    [Fact]
    public void ARefusedActivationReportsThatTheCoverIsUnproven()
    {
        var desktop = new FakeDesktop { RaiseSucceeds = false };

        var decision = Stage(desktop);

        Assert.Equal(OcclusionStaging.Outcome.ActivationRefused, decision.Result);
        Assert.DoesNotContain("measure", desktop.Steps);
        Assert.Contains("did not", decision.Sentence);
    }

    /// <summary>
    /// Staging and the guard, in one recorded desktop, in the order the runner asks for them: the
    /// window is raised first, and only then is the point hit-tested. This is the claim the timing
    /// method could never make - that the cover existed before the refusal, not after it - and a
    /// staging call moved anywhere below the hit-test fails it.
    /// </summary>
    [Fact]
    public void StagingPrecedesTheOcclusionDecision()
    {
        var desktop = new FakeDesktop();

        Stage(desktop);
        var refused = GuardedInput.Refused(GuardedInput.CoveredAtTheTargetPoint, new IntPtr(0x9999), At);
        var result = OcclusionRecovery.TryClick(
            desktop, At, refused, Live, OurTitle, Environment.ProcessId, true,
            _ => { }, _ => { });

        Assert.Equal(
            ["own-window", "process-id", "raise", "measure", "title",
             "hit-test", "measure", "process-id", "title", "move 420,131", "focus", "click", "move 420,240"],
            desktop.Steps);
        Assert.True(result.Injected);
        Assert.Equal(Ours, desktop.Placements[^1]);
    }

    /// <summary>
    /// Case B's sequence, proved the same way: with the profile refusing to move, the staged cover
    /// makes the guard's verdict real but nothing is placed and nothing is clicked, and the window stays
    /// exactly where staging left it.
    /// </summary>
    [Fact]
    public void MovementTurnedOffKeepsTheCoverAndSendsNothing()
    {
        var desktop = new FakeDesktop();

        Stage(desktop);
        var refused = GuardedInput.Refused(GuardedInput.CoveredAtTheTargetPoint, new IntPtr(0x9999), At);
        var result = OcclusionRecovery.TryClick(
            desktop, At, refused, Live, OurTitle, Environment.ProcessId, false,
            _ => { }, _ => { });

        Assert.False(result.Injected);
        Assert.Equal(GuardedInput.CoveredAtTheTargetPoint, result.Reason);
        Assert.Equal(ErrorKind.LiveLostFocus, result.Kind);
        Assert.Empty(desktop.Placements);
        Assert.DoesNotContain("click", desktop.Steps);
        Assert.Equal(
            ["own-window", "process-id", "raise", "measure", "title",
             "hit-test", "measure", "process-id", "title"],
            desktop.Steps);
    }

    /// <summary>
    /// Case C's sequence: the armed stop is reached only after the staged window has genuinely moved,
    /// and the restoration still runs, so the last placement is the rectangle staging was logged at
    /// rather than the one the stop left behind.
    /// </summary>
    [Fact]
    public void TheArmedStopFollowsTheMoveAndTheWindowStillGoesBack()
    {
        var desktop = new FakeDesktop
        {
            ControlledFailure = new InjectionResult(
                InjectionOutcome.Refused, GuardedInput.ControlledTestFailure, "the leg asked for a stop"),
        };

        Stage(desktop);
        var refused = GuardedInput.Refused(GuardedInput.CoveredAtTheTargetPoint, new IntPtr(0x9999), At);
        var result = OcclusionRecovery.TryClick(
            desktop, At, refused, Live, OurTitle, Environment.ProcessId, true,
            _ => { }, _ => { });

        Assert.Equal(
            ["own-window", "process-id", "raise", "measure", "title",
             "hit-test", "measure", "process-id", "title", "move 420,131", "controlled-failure", "move 420,240"],
            desktop.Steps);
        Assert.False(result.Injected);
        Assert.Equal(ErrorKind.ControlledTestFailure, result.Kind);
        Assert.Equal(2, desktop.Placements.Count);
        Assert.Equal(new WindowRect(420, 131, 700, 520), desktop.Placements[0]);
        Assert.Equal(Ours, desktop.Placements[1]);
    }

    /// <summary>
    /// Where the runner asks the hook, read out of the runner itself.
    ///
    /// The nine cases above can prove that staging followed by a guard is the right sequence, but they
    /// cannot say anything about the one call site that decides whether a leg ever reaches the guard.
    /// That call site sits inside a private method which needs a running Live, so the only honest way to
    /// hold it to its order is to read it: the slot must already be resolved when the window is raised,
    /// and the guard must be asked after. A leg measured against Live 12.3.2 showed what happens when it
    /// is not - raising our window collapses Live's session subtree, the search finds no slot, and the
    /// refusal check is never reached, so the leg proves nothing about recovery.
    ///
    /// Move the staging call above the clip search, below the guard, or out of the method, and this
    /// fails; so does renaming the anchor lines, which is the point rather than an accident.
    /// </summary>
    [Fact]
    public void TheRunnerAsksForStagingBetweenTheClipSearchAndTheOcclusionGuard()
    {
        var source = RunnerSource();
        var selectClip = SelectClipBody(source);

        var search = selectClip.IndexOf("LiveUi.FindClipSlot", StringComparison.Ordinal);
        var stage = selectClip.IndexOf("OcclusionStaging.Stage", StringComparison.Ordinal);
        var guard = selectClip.IndexOf("LiveUi.ClickRefusalReason", StringComparison.Ordinal);

        Assert.True(search >= 0, "the clip search is gone from SelectClip");
        Assert.True(stage >= 0, "SelectClip no longer asks the staging hook at all");
        Assert.True(guard >= 0, "SelectClip no longer asks the occlusion guard at all");
        Assert.True(search < stage, "staging happens before the slot is found, so the search runs " +
            "against a desktop this leg just covered and resolves nothing");
        Assert.True(stage < guard, "the guard is asked before the window is staged, so a leg that " +
            "expects a covered target is measuring an uncovered desktop");
        Assert.Equal(1, source.Split(["OcclusionStaging.Stage"], StringSplitOptions.None).Length - 1);
    }

    /// <summary>
    /// Where the runner gets the rectangle for a coordinate click, read out of the runner itself.
    ///
    /// Case A measured this: with our window in front, a fresh walk of Live's tree comes back with 73
    /// elements instead of 588 and no clip slot in any of them, so a run that re-walked to aim its
    /// fallback click reported "no justifiable point" and never got as far as the occlusion guard that
    /// would have uncovered the target. The walk therefore has to stay conditional on there being no
    /// element, and the element has to be the thing the click is aimed from.
    ///
    /// Make the second walk unconditional again and this fails on the guard clause - not on the
    /// verdict - which is the difference between a leg that tests the recovery and a leg that tests
    /// whether Live's tree survived being covered.
    /// </summary>
    [Fact]
    public void TheCoordinateClickIsAimedFromTheSlotAlreadyResolvedNotFromAFreshWalk()
    {
        var body = SelectClipBody(RunnerSource());

        var walk = body.IndexOf("LiveUi.LookupClipSlot", StringComparison.Ordinal);
        var aimed = body.IndexOf("LiveUi.LookupFromElement", StringComparison.Ordinal);

        Assert.True(walk >= 0, "SelectClip no longer looks the slot up at all, so the miss has no cause to report");
        Assert.True(aimed >= 0, "SelectClip aims the coordinate click from a fresh walk of a tree that " +
            "is covered by our own window, which is the state case A measured as unreadable");

        var assign = body.LastIndexOf("var lookup = ", walk, StringComparison.Ordinal);
        Assert.True(assign >= 0, "the lookup in SelectClip is no longer assigned from a single expression");

        var condition = body[(assign + "var lookup = ".Length)..walk];
        Assert.True(condition.Contains("clip is null", StringComparison.Ordinal),
            "the tree walk is asked for even when the slot is already in hand, so a leg whose target " +
            "is covered reads a pruned tree, finds no geometry and never reaches the guard");
        Assert.True(walk < aimed, "the element is aimed from before the walk is asked for, which " +
            "cannot be how one conditional produces both answers");
    }

    /// <summary>The runner's text, found by walking up from the test assembly to the source tree.</summary>
    private static string RunnerSource()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null &&
               !File.Exists(Path.Combine(dir.FullName, "src", "StemForge.Core", "Live", "LiveAutomationRunner.cs")))
            dir = dir.Parent;

        var path = Path.Combine(dir?.FullName ?? throw new FileNotFoundException(
            "no source tree above " + AppContext.BaseDirectory),
            "src", "StemForge.Core", "Live", "LiveAutomationRunner.cs");
        Assert.True(File.Exists(path), "the order claim needs " + path);
        return File.ReadAllText(path);
    }

    /// <summary>Just the body of <c>SelectClip</c>, so the ordering cannot be satisfied from another method.</summary>
    private static string SelectClipBody(string source)
    {
        var start = source.IndexOf("IntPtr SelectClip(", StringComparison.Ordinal);
        Assert.True(start >= 0, "SelectClip is not in the runner any more");
        var next = source.IndexOf("\n    private ", start + 1, StringComparison.Ordinal);
        var body = next < 0 ? source[start..] : source[start..next];
        Assert.True(body.Contains("ClickRefusalReason", StringComparison.Ordinal),
            "SelectClip was cut short before the guard, so the method shape changed");
        return body;
    }
}
#endif
