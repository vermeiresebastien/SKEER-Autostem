namespace StemForge.Core.Live.Automation;

/// <summary>
/// A rectangle Live reported for something, kept as numbers and a name so it survives Live closing.
///
/// This is what a coordinate clip click is justified by: not a fraction the code invented, but the
/// box Live itself drew around the slot it named after this clip.
/// </summary>
public sealed record ClipGeometry(string Name, string Identity, int Left, int Top, int Width, int Height)
{
    public int CenterX => Left + Width / 2;
    public int CenterY => Top + Height / 2;

    public override string ToString() =>
        $"'{Name}' (#{Identity}) at {Left},{Top},{Width},{Height}";
}

/// <summary>
/// Where a clip click may be aimed, in the order the product is allowed to justify it.
///
/// The 2026-11-21 run clicked at window-relative 0.35,0.62 because those numbers are field
/// initialisers in <see cref="LiveUiProfile"/>, not because anyone chose them; the clip in that run's
/// screenshot sits near 0.10 down with Live's Browser panel open, and the point it did click was
/// covered by our own window. A fraction that came from a default is not a fraction that was set, so
/// the defaults are gone. What is left is Live's own rectangle, or both fractions from
/// ui-profile.json, or no click at all.
/// </summary>
public static class ClipPoint
{
    /// <summary>
    /// A reported rectangle as whole-pixel screen numbers, or null when Live gave no area. UIA answers
    /// with an empty rectangle for anything it cannot lay out, and a click at its centre would then land
    /// at 0,0 - the top-left of the primary monitor - which is a point, just not one with any claim to it.
    ///
    /// The numbers arrive as the doubles UIA reports rather than a <c>Rect</c>, so this stays testable
    /// without pulling WPF's value type into a test.
    /// </summary>
    public static ClipGeometry? From(string name, string identity, double left, double top, double width, double height) =>
        double.IsFinite(left) && double.IsFinite(top) && width > 0 && height > 0 &&
        double.IsFinite(width) && double.IsFinite(height)
            ? new ClipGeometry(name, identity, (int)left, (int)top, (int)width, (int)height)
            : null;

    /// <summary>The log line naming Live's own rectangle as the source of the point.</summary>
    public static string DerivedFromLive(ClipGeometry geometry, string clipName) =>
        $"clip point derived from the slot Live reported for '{clipName}': {geometry}";

    /// <summary>
    /// The log line naming a fraction. Only ever reached for fractions that are actually in
    /// ui-profile.json, so the sentence can say they were set without guessing.
    /// </summary>
    public static string FromOperatorFraction(double xFraction, double yFraction, System.Drawing.Point at) =>
        $"clip point taken from the fractions set in ui-profile.json: ClipXFraction {xFraction}, " +
        $"ClipYFraction {yFraction}, giving screen point {at.X},{at.Y}";

    /// <summary>
    /// What is missing from a half-set override. One fraction without the other is not a point, and
    /// the reader needs to be told which key to add rather than to guess which one they forgot.
    /// </summary>
    public static string FractionGap(double? xFraction, double? yFraction) => (xFraction, yFraction) switch
    {
        (null, null) => $"neither ClipXFraction nor ClipYFraction is set in {LiveUiProfile.FilePath}",
        (null, _) => $"ClipXFraction is missing from {LiveUiProfile.FilePath} although ClipYFraction is set",
        (_, null) => $"ClipYFraction is missing from {LiveUiProfile.FilePath} although ClipXFraction is set",
        _ => "both fractions are set",
    };

    /// <summary>
    /// The refusal, carrying the cause line that was already logged. There is no retry against a
    /// point nothing in the product can account for; the run stops and says what to do instead. The
    /// profile is named by its full path because a person has to open it from here.
    /// </summary>
    public static string NoJustifiablePoint(string clipName, double? xFraction, double? yFraction, string cause) =>
        $"Skeer autoSTEM will not click to select '{clipName}': {cause}; {FractionGap(xFraction, yFraction)}. " +
        "Select the clip in Live and resume the batch, or set both fractions in that file yourself.";

    /// <summary>Which of the two allowed sources a click point came from - or that neither did.</summary>
    public enum Source
    {
        /// <summary>A rectangle Live itself reported for the slot naming this clip.</summary>
        LiveGeometry,

        /// <summary>Both fractions, as written in ui-profile.json.</summary>
        OperatorFraction,

        /// <summary>Nothing can account for a point, so no click is sent.</summary>
        Refuse,
    }

    /// <summary>
    /// Where to click and why. <paramref name="Explanation"/> is the sentence the run logs before the
    /// click and quotes if the click is refused afterwards, so the answer to "what did it click" is
    /// never reconstructed from a coordinate after the fact.
    /// </summary>
    public sealed record Decision(Source Kind, System.Drawing.Point? At, string Explanation);

    /// <summary>
    /// The whole fallback order, decided from what is known: the point Live reported if there is one,
    /// else the operator's fractions if both are set, else no click.
    /// </summary>
    public static Decision Decide(
        ClipGeometry? reported, double? xFraction, double? yFraction, WindowRect window, string clipName)
    {
        if (reported is not null)
            return new Decision(Source.LiveGeometry,
                new System.Drawing.Point(reported.CenterX, reported.CenterY),
                DerivedFromLive(reported, clipName));

        if (xFraction is { } fx && yFraction is { } fy)
        {
            var (x, y) = window.FractionPoint(fx, fy);
            var at = new System.Drawing.Point(x, y);
            return new Decision(Source.OperatorFraction, at, FromOperatorFraction(fx, fy, at));
        }

        return new Decision(Source.Refuse, null, FractionGap(xFraction, yFraction));
    }
}
