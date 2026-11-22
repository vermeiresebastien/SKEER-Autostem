using System;
using System.IO;
using System.Text.Json;
using StemForge.Core.Live;
using StemForge.Core.Live.Automation;
using StemForge.Core.Support;
using Xunit;

namespace StemForge.Tests;

/// <summary>
/// Where a clip click is allowed to land, and what has to be true for the run to send one.
///
/// The defect this closes: the fallback point came from field initialisers in
/// <see cref="LiveUiProfile"/>, so a run clicked at 0.35,0.62 on a machine where the clip sits near
/// 0.10 and reported that the clip was missing. Every point below either came from a rectangle Live
/// reported for this clip's own slot, or from a fraction someone wrote into ui-profile.json.
/// </summary>
public sealed class ClipPointDerivationTests
{
    private const string Clip = "Track.wav";

    // 0.62 of a 1080-high window is the point that was covered by our own window on 2026-11-21.
    private static readonly WindowRect Desk = new(-8, -8, 1936, 1066);

    private static ClipGeometry Reported =>
        ClipPoint.From("Track.wav, stopped, in track 1-Audio, scene 1", "3-1187", 260, 100, 180, 22)!;

    [Fact]
    public void ALiveReportedRectangleWinsOverAnyFraction()
    {
        var decision = ClipPoint.Decide(Reported, 0.35, 0.62, Desk, Clip);

        Assert.Equal(ClipPoint.Source.LiveGeometry, decision.Kind);
        Assert.Equal(new System.Drawing.Point(350, 111), decision.At!.Value);
        Assert.Contains("clip point derived from", decision.Explanation);
        Assert.Contains("in track 1-Audio", decision.Explanation);
    }

    [Fact]
    public void LiveReportingNoAreaIsNotAPointAtTheTopLeftOfTheMonitor()
    {
        Assert.Null(ClipPoint.From("whatever", "3-1", 0, 0, 0, 0));
        Assert.Null(ClipPoint.From("whatever", "3-1", 0, 0, -1, 12));
        Assert.Null(ClipPoint.From("whatever", "3-1", 0, 0, double.PositiveInfinity, double.PositiveInfinity));
    }

    [Fact]
    public void AnEmptyRectangleIsRejectedRatherThanTruncatedToZero()
    {
        // Rect.Empty arrives as infinities; a cast to int would be an arbitrary number, not a miss.
        Assert.Null(ClipPoint.From("x", "1", double.NaN, double.NaN, 0, 0));
    }

    [Fact]
    public void BothFractionsAreNeededBeforeAFractionIsAPoint()
    {
        Assert.Equal(ClipPoint.Source.Refuse, ClipPoint.Decide(null, 0.35, null, Desk, Clip).Kind);
        Assert.Equal(ClipPoint.Source.Refuse, ClipPoint.Decide(null, null, 0.62, Desk, Clip).Kind);
        Assert.Equal(ClipPoint.Source.OperatorFraction, ClipPoint.Decide(null, 0.35, 0.62, Desk, Clip).Kind);
    }

    /// <summary>
    /// The heart of the change: with nothing reported and nothing written down, the answer is no
    /// click. Before this, the same situation produced a click at 0.35,0.62.
    /// </summary>
    [Fact]
    public void NothingSetMeansNoClickRatherThanTheOldDefaultPoint()
    {
        var decision = ClipPoint.Decide(null, null, null, Desk, Clip);

        Assert.Equal(ClipPoint.Source.Refuse, decision.Kind);
        Assert.Null(decision.At);

        var wouldHaveBeen = Desk.FractionPoint(0.35, 0.62);
        Assert.DoesNotContain($"{wouldHaveBeen.Left},{wouldHaveBeen.Top}", decision.Explanation);
    }

    [Theory]
    [InlineData(null, null, "neither ClipXFraction nor ClipYFraction is set")]
    [InlineData(null, 0.62, "ClipXFraction is missing")]
    [InlineData(0.35, null, "ClipYFraction is missing")]
    public void TheRefusalNamesTheKeyThatIsAbsent(double? x, double? y, string expected)
    {
        Assert.Contains(expected, ClipPoint.FractionGap(x, y));
    }

    [Fact]
    public void TheFractionFallbackReportsThePointItCalculatedAndWhoSetIt()
    {
        var decision = ClipPoint.Decide(null, 0.35, 0.10, Desk, Clip);
        var at = decision.At!.Value;

        Assert.Equal(Desk.X + (int)(Desk.Width * 0.35), at.X);
        Assert.Equal(Desk.Y + (int)(Desk.Height * 0.10), at.Y);
        Assert.Contains("set in ui-profile.json", decision.Explanation);
        Assert.Contains($"{at.X},{at.Y}", decision.Explanation);
    }

    [Fact]
    public void TheRefusalCarriesTheCauseLineSoOneLogReadSaysEverything()
    {
        var cause = "the clip slot for 'Track.wav' was not found through UI Automation (outcome=tree-unreadable)";
        var text = ClipPoint.NoJustifiablePoint(Clip, null, null, cause);

        Assert.Contains("will not click", text);
        Assert.Contains("outcome=tree-unreadable", text);
        Assert.Contains("ui-profile.json", text);
        Assert.Contains("Select the clip in Live", text);
    }

    /// <summary>
    /// The claim the whole slice rests on: a shipped profile does not contain the clip fractions, so
    /// finding them in the file means a person typed them. <see cref="JsonStore"/> omits nulls, which
    /// is what makes "the key is there" and "you chose it" the same statement.
    /// </summary>
    [Fact]
    public void AProfileWrittenWithDefaultsCarriesNoClipFractionsAtAll()
    {
        using var workspace = new TempWorkspace();

        LiveUiProfile.Load();
        var json = File.ReadAllText(LiveUiProfile.FilePath);

        Assert.DoesNotContain("ClipXFraction", json);
        Assert.DoesNotContain("ClipYFraction", json);
        Assert.DoesNotContain("0.62", json);

        var profile = LiveUiProfile.Load();
        Assert.Null(profile.ClipXFraction);
        Assert.Null(profile.ClipYFraction);
    }

    [Fact]
    public void FractionsSomeoneDidWriteSurviveTheRoundTrip()
    {
        using var workspace = new TempWorkspace();
        var profile = new LiveUiProfile { ClipXFraction = 0.31, ClipYFraction = 0.10 };
        JsonStore.Save(LiveUiProfile.FilePath, profile);

        var reloaded = LiveUiProfile.Load();

        Assert.Equal(0.31, reloaded.ClipXFraction);
        Assert.Equal(0.10, reloaded.ClipYFraction);
        Assert.Equal(ClipPoint.Source.OperatorFraction,
            ClipPoint.Decide(null, reloaded.ClipXFraction, reloaded.ClipYFraction, Desk, Clip).Kind);
    }

    /// <summary>
    /// A profile written by an older build of this app does carry 0.35 and 0.62 - the values the code
    /// invented, not the operator. Loading one still honours them: they are in the file the operator
    /// can open, and deleting a value they can see is not this run's to do.
    /// </summary>
    [Fact]
    public void AnOldProfileThatStillCarriesTheInventedFractionsIsHonouredRatherThanSecondGuessed()
    {
        using var workspace = new TempWorkspace();
        Directory.CreateDirectory(Path.GetDirectoryName(LiveUiProfile.FilePath)!);
        File.WriteAllText(LiveUiProfile.FilePath,
            JsonSerializer.Serialize(new { ClipXFraction = 0.35, ClipYFraction = 0.62 }));

        var profile = LiveUiProfile.Load();

        Assert.Equal(0.35, profile.ClipXFraction);
        Assert.Equal(0.62, profile.ClipYFraction);
    }

    [Fact]
    public void TheGeometryKeepsLivesOwnNumbersForTheLog()
    {
        Assert.Equal(260, Reported.Left);
        Assert.Equal(180, Reported.Width);
        Assert.Contains("'Track.wav, stopped, in track 1-Audio, scene 1'", Reported.ToString());
        Assert.Contains("at 260,100,180,22", Reported.ToString());
    }
}
