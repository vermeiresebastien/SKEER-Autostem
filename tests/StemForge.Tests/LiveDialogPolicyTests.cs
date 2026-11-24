using StemForge.Core.Live;
using StemForge.Core.Live.Automation;
using Xunit;

namespace StemForge.Tests;

public sealed class LiveDialogPolicyTests
{
    private static readonly TakeoverProcessIdentity Identity = new(1234, 987654321, @"C:\Live\Live.exe");
    private static readonly WindowInstance Main = new(new IntPtr(0x100), 1234, 987654321, "Ableton Live Window Class", 1);
    private static readonly WindowInstance Other = new(new IntPtr(0x200), 1234, 987654321, "Ableton Live Window Class", 1);

    [Fact]
    public void ACaptionlessOwnedModalBlocksEvenWithoutATitle()
    {
        var census = Census(
            Observation(Other with { ClassName = "#32770", Generation = 2 }, "",
                UiaModal(true, Control("Button", "Don't Save", "discard", true))));

        var assessment = TakeoverWindowSafety.Assess(census, Main, new HashSet<WindowInstance> { Main });

        Assert.Equal(WindowSafetyVerdict.UnresolvedDialog, assessment.Verdict);
        Assert.Equal(DialogVerdict.MessageDialog,
            assessment.Dialogs.Single(d => d.Window.Handle == Other.Handle).Verdict);
    }

    [Fact]
    public void ATitledWindowIsNotClassifiedByTitleAlone()
    {
        var census = Census(
            Observation(Other with { Generation = 2 }, "Save set?", UiaModal(null)));

        Assert.Equal(WindowSafetyVerdict.AmbiguousDialog,
            TakeoverWindowSafety.Assess(census, Main, new HashSet<WindowInstance> { Main }).Verdict);
    }

    [Fact]
    public void ACaptionlessWindowFromAnotherProcessIsNotAttributedToThisSession()
    {
        var foreign = Other with { ProcessId = 9999, ProcessStartTicks = 111, Generation = 2 };
        var census = Census(
            Observation(Main, "My Set - Ableton Live 12 Suite", UiaModal(null)),
            Observation(foreign, "", UiaModal(true)));

        Assert.Equal(WindowSafetyVerdict.Clear,
            TakeoverWindowSafety.Assess(census, Main, new HashSet<WindowInstance> { Main }).Verdict);
    }

    [Fact]
    public void MultipleWindowsAreClassifiedTogetherRatherThanFirstMatchWins()
    {
        var second = Other with { Handle = new IntPtr(0x300), Generation = 2 };
        var census = Census(
            Observation(Other, "Browser", UiaModal(false), owner: new IntPtr(0x900)),
            Observation(second, "", UiaModal(null)));

        var assessment = TakeoverWindowSafety.Assess(census, Main, new HashSet<WindowInstance> { Main });

        Assert.Equal(WindowSafetyVerdict.AmbiguousDialog, assessment.Verdict);
        Assert.Equal(DialogVerdict.Ambiguous, assessment.Dialogs.Single(d => d.Window == second).Verdict);
    }

    [Fact]
    public void AnUnreadableOrTruncatedUiaTreeIsAmbiguousRatherThanSafe()
    {
        var unreadable = UiaModal(null) with { TreeReadable = false };
        var truncated = UiaModal(false) with { Truncated = true };

        Assert.Equal(WindowSafetyVerdict.AmbiguousDialog,
            TakeoverWindowSafety.Assess(Census(Observation(Other, "", unreadable)), Main,
                new HashSet<WindowInstance> { Main }).Verdict);
        Assert.Equal(WindowSafetyVerdict.AmbiguousDialog,
            TakeoverWindowSafety.Assess(Census(Observation(Other, "", truncated)), Main,
                new HashSet<WindowInstance> { Main }).Verdict);
    }

    [Fact]
    public void ADialogThatDisappearsBeforeACompleteStableCensusNoLongerBlocks()
    {
        var before = Census(
            Observation(Main, "My Set - Ableton Live 12 Suite", UiaModal(null)),
            Observation(Other, "", UiaModal(true)));
        var after = Census(Observation(Main, "My Set - Ableton Live 12 Suite", UiaModal(null)));

        Assert.False(TakeoverWindowSafety.SameSafetyFacts(before, after));
        Assert.Equal(WindowSafetyVerdict.Clear,
            TakeoverWindowSafety.Assess(after, Main, new HashSet<WindowInstance> { Main, Other }).Verdict);
    }

    [Fact]
    public void APreexistingCaptionlessWindowNeedsPositiveNonmodalEvidence()
    {
        var ambiguous = Census(Observation(Other, "", UiaModal(null)));
        var clear = Census(Observation(Other, "", UiaModal(false), owner: new IntPtr(0x900)));

        Assert.Equal(WindowSafetyVerdict.AmbiguousDialog,
            TakeoverWindowSafety.Assess(ambiguous, Main, new HashSet<WindowInstance> { Main, Other }).Verdict);
        Assert.Equal(WindowSafetyVerdict.Clear,
            TakeoverWindowSafety.Assess(clear, Main, new HashSet<WindowInstance> { Main, Other }).Verdict);
    }

    [Fact]
    public void ACustomAbletonClassIsModalOnlyFromOwnerEnabledOrUiaEvidence()
    {
        var disabledOwner = Census(Observation(Other, "Panel", UiaModal(null), owner: Main.Handle),
            Observation(Main, "My Set - Ableton Live 12 Suite", UiaModal(null), enabled: false));
        var enabledOwner = Census(Observation(Other, "Panel", UiaModal(null), owner: new IntPtr(0x900)),
            Observation(Main, "My Set - Ableton Live 12 Suite", UiaModal(null), enabled: true));

        Assert.Equal(WindowSafetyVerdict.UnresolvedDialog,
            TakeoverWindowSafety.Assess(disabledOwner, Main, new HashSet<WindowInstance> { Main }).Verdict);
        Assert.Equal(WindowSafetyVerdict.Clear,
            TakeoverWindowSafety.Assess(enabledOwner, Main, new HashSet<WindowInstance> { Main }).Verdict);
    }

    [Fact]
    public void AnIncompleteEnumerationNeverClearsTermination()
    {
        var census = WindowCensus(Identity, complete: false);

        Assert.Null(TakeoverWindowSafety.PickMain(census));
        Assert.Equal(WindowSafetyVerdict.AmbiguousDialog,
            TakeoverWindowSafety.Assess(census, Main, new HashSet<WindowInstance> { Main }).Verdict);
    }

    [Fact]
    public void AChangedCensusIsNotAStableTerminationPermit()
    {
        var left = Census(Observation(Other, "Panel", UiaModal(false), owner: new IntPtr(0x900)));
        var right = Census(Observation(Other with { Generation = 3 }, "Panel", UiaModal(false),
            owner: new IntPtr(0x900)));

        Assert.False(TakeoverWindowSafety.SameSafetyFacts(left, right));
    }

    [Fact]
    public void ASavedSessionWithAnUnresolvedDialogKeepsSavedAndRefuses()
    {
        var assessment = TakeoverWindowSafety.Assess(
            Census(Observation(Other, "", UiaModal(true))), Main, new HashSet<WindowInstance> { Main });

        Assert.Equal(WindowSafetyVerdict.UnresolvedDialog, assessment.Verdict);
        Assert.Equal(TakeoverRefusalReason.UnresolvedDialog,
            TakeoverTerminationPolicy.RefusalFor(SaveState.Saved, assessment.Verdict));
    }

    [Fact]
    public void ASaveRefusalWithAnUnresolvedDialogRemainsFailedAndIsNotTerminated()
    {
        Assert.Equal(TakeoverRefusalReason.UnsavedWork,
            TakeoverTerminationPolicy.RefusalFor(SaveState.Failed, WindowSafetyVerdict.UnresolvedDialog));
    }

    [Fact]
    public void TheUnresolvedDialogReasonSurvivesWithSaveStateSaved() =>
        Assert.Equal(TakeoverRefusalReason.UnresolvedDialog,
            TakeoverTerminationPolicy.RefusalFor(SaveState.Saved, WindowSafetyVerdict.UnresolvedDialog));

    [Fact]
    public void TheAmbiguousDialogReasonSurvivesWithSaveStateSaved() =>
        Assert.Equal(TakeoverRefusalReason.AmbiguousDialog,
            TakeoverTerminationPolicy.RefusalFor(SaveState.Saved, WindowSafetyVerdict.AmbiguousDialog));

    [Fact]
    public void PickMainRequiresACompleteMatchingUnambiguousCensus()
    {
        var census = Census(
            Observation(Main, "My Set - Ableton Live 12 Suite", UiaModal(null)),
            Observation(Other, "Other - Ableton Live 12 Suite", UiaModal(null)));

        Assert.Equal(Main, TakeoverWindowSafety.PickMain(census));
        Assert.Null(TakeoverWindowSafety.PickMain(census with { ExpectedIdentity = Identity with { StartedUtcTicks = 1 } }));
        Assert.Null(TakeoverWindowSafety.PickMain(census with { Complete = false }));
    }

    /// Two visible titled windows of the same process can tie for the longest title - two sets, or a
    /// set and a welcome screen worded the same length. There is no fact that picks one, so guessing
    /// the first one would hand close, Enter and termination to whichever window enumeration happened
    /// to visit first.
    [Fact]
    public void TwoEqualLengthMainTitlesTieAndPickNothing()
    {
        var twin = Other with { Handle = new IntPtr(0x400), Generation = 2 };
        var census = Census(
            Observation(Main, "Set One - Ableton Live 12 Suite", UiaModal(null)),
            Observation(twin, "Set Two - Ableton Live 12 Suite", UiaModal(null)));
        var longer = Census(
            Observation(Main, "Set One - Ableton Live 12 Suite", UiaModal(null)),
            Observation(twin, "Set Twox - Ableton Live 12 Suite", UiaModal(null)));

        Assert.Null(TakeoverWindowSafety.PickMain(census));
        Assert.Equal(twin, TakeoverWindowSafety.PickMain(longer));
    }

    [Fact]
    public void SameSafetyFactsComparesControlsByValue()
    {
        var left = Census(Observation(Other, "", UiaModal(true,
            Control("Button", "Don't Save", "discard", true))));
        var equal = Census(Observation(Other, "", UiaModal(true,
            Control("Button", "Don't Save", "discard", true))));
        var changed = Census(Observation(Other, "", UiaModal(true,
            Control("Button", "Save", "save", true))));

        Assert.True(TakeoverWindowSafety.SameSafetyFacts(left, equal));
        Assert.False(TakeoverWindowSafety.SameSafetyFacts(left, changed));
    }

    [Fact]
    public void IsExpectedWindowChecksIdentityClassAndGeneration()
    {
        var census = Census(Observation(Other, "", UiaModal(false)));

        Assert.True(TakeoverWindowSafety.IsExpectedWindow(census, Other));
        Assert.False(TakeoverWindowSafety.IsExpectedWindow(census, Other with { Generation = 2 }));
        Assert.False(TakeoverWindowSafety.IsExpectedWindow(census, Other with { ClassName = "#32770" }));
    }

    private static WindowObservation Observation(
        WindowInstance window,
        string title,
        UiaDialogEvidence uia,
        bool? enabled = true,
        IntPtr? owner = null,
        bool visible = true,
        string? readError = null) =>
        new(window, title, visible, enabled, owner, owner is null ? null : 1234,
            true, 0, 0, false, uia, readError);

    private static UiaDialogEvidence UiaModal(
        bool? modal,
        params DialogControlEvidence[] controls) =>
        new(true, true, false, controls.Length, modal, "Window", "root", controls);

    private static DialogControlEvidence Control(
        string type, string name, string id, bool enabled,
        bool value = false, bool invoke = true, bool readOnly = false) =>
        new(type, name, id, enabled, value ? true : null, invoke ? true : null, readOnly ? true : null);

    private static WindowCensus Census(params WindowObservation[] windows)
    {
        var observed = windows.Any(w => w.Instance == Main)
            ? windows
            : new[] { Observation(Main, "My Set - Ableton Live 12 Suite", UiaModal(null)) }.Concat(windows);
        return new WindowCensus(Identity, true, observed.ToArray(), null);
    }

    private static WindowCensus WindowCensus(
        TakeoverProcessIdentity identity, bool complete, params WindowObservation[] windows) =>
        new(identity, complete, windows, complete ? null : "enumeration failed");
}
