using StemForge.Core.Live;
using Xunit;

namespace StemForge.Tests;

/// <summary>
/// The preflight that decides whether an already-running Ableton Live may be closed. Getting it
/// wrong in one direction stalls every batch; getting it wrong in the other destroys the user's
/// unsaved work, so both directions are pinned down here.
/// </summary>
public sealed class LiveSessionGateTests
{
    [Theory]
    [InlineData("", true)]
    [InlineData("", false)]
    [InlineData("   ", true)]
    public void AWindowTitleThatHasNotArrivedYetMeansLiveIsStillStarting(string title, bool launchedByUs)
    {
        Assert.Equal(LiveSessionKind.Starting, LiveSessionClassifier.Classify(title, launchedByUs));
    }

    [Theory]
    [InlineData("autoSTEM Working Set.als - Ableton Live 12 Suite", true)]
    [InlineData("autoSTEM Working Set.als - Ableton Live 12 Suite", false)]
    [InlineData("AUTOSTEM WORKING SET - Ableton Live 12 Suite", false)]
    public void OurOwnWorkingSetIsRecognisedWhoeverAppearsToHaveOpenedIt(string title, bool launchedByUs)
    {
        Assert.Equal(LiveSessionKind.OwnWorkingSet, LiveSessionClassifier.Classify(title, launchedByUs));
    }

    [Theory]
    [InlineData("Untitled - Ableton Live 12 Suite")]
    [InlineData("Untitled* - Ableton Live 12 Suite")]
    public void AnEmptySessionIsOursOnlyWhenWeAreTheOnesWhoLaunchedIt(string title)
    {
        Assert.Equal(LiveSessionKind.OwnOrphan, LiveSessionClassifier.Classify(title, launchedByUs: true));
        Assert.Equal(LiveSessionKind.Foreign, LiveSessionClassifier.Classify(title, launchedByUs: false));
    }

    [Fact]
    public void ANamedProjectStaysForeignEvenInALiveWeLaunched()
    {
        // A user can open their own set in the instance we started. Ownership of the process is
        // not ownership of the work in it.
        Assert.Equal(LiveSessionKind.Foreign, LiveSessionClassifier.Classify("My Song.als - Ableton Live 12 Suite", launchedByUs: true));

        // Foreign is a description of what is open in the window. Whether anything may be done to
        // the window at all is the ownership question, and LiveOwnershipGateTests holds that answer.
        // The provenance the answer is built on - per-launch records, a recycled pid, another run's
        // entry, a corrupt one - is LiveOwnershipJournalTests.
    }
}
