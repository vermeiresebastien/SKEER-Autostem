using StemForge.Core.Support;

namespace StemForge.Core.Live;

/// <summary>
/// Tunable geometry for the Live UI, so the automation can be adjusted without
/// recompiling when a Live window layout differs (display scaling, panel sizes).
///
/// All fractions are relative to the window rectangle - GetWindowRect, caption and borders
/// included - because that is the only rectangle available when Live's accessibility tree
/// is not answering. Anything the tree does report is clicked at its own rectangle instead.
/// </summary>
public sealed class LiveUiProfile
{

    /// <summary>
    /// Where the profile is kept. Computed rather than cached so a message that tells a person to
    /// open this file cannot name a folder from an earlier data root.
    /// </summary>
    public static string FilePath => Path.Combine(AppPaths.Root, "ui-profile.json");

    // --- Menu bar ---
    /// <summary>Fraction of window width where the "Create" menu title sits.</summary>
    public double CreateMenuXFraction { get; set; } = 0.052;

    /// <summary>
    /// Fraction of window height where the menu bar row sits.
    ///
    /// Measured from Live's own UI Automation tree, not from a screenshot: the maximised window
    /// rectangle is (-8,-8,1936,1066) and the menu entries are reported at y=23..46 - "Create"
    /// itself as (67,23,48,23), so its centre is y=34 and (34 - -8) / 1066 = 0.0394. The row is
    /// Live's fixed-height chrome, so the fraction only has to survive the window frame: 0.038
    /// aims at y=32 and 0.039 at y=33, both inside it. A value of 0.055 aims at y=50, which is
    /// the transport row underneath.
    /// </summary>
    public double MenuBarYFraction { get; set; } = 0.039;

    // --- Clip ---
    /// <summary>
    /// An override for where the clip click lands, as a fraction of the window height and width.
    ///
    /// Deliberately null rather than a number: a value in these properties is a claim that someone
    /// chose it, and until 2026-11-21 they were field initialisers the code invented. 0.62 down was
    /// measured three times on this desk as selecting nothing - the clip sits near 0.10 with the
    /// Browser panel open - and the run kept clicking it because "the profile says so" was never
    /// questioned. <see cref="StemForge.Core.Support.JsonStore"/> omits nulls when it writes, so
    /// finding this key in ui-profile.json means a person typed it, which is what makes it an
    /// override rather than a default. With neither key present the run uses Live's own reported
    /// rectangle, or stops and says it has no point it can justify.
    /// </summary>
    public double? ClipXFraction { get; set; }
    public double? ClipYFraction { get; set; }

    // --- Timing ---
    public int LiveStartupTimeoutSeconds { get; set; } = 180;
    public int SetLoadTimeoutSeconds { get; set; } = 180;
    public int DialogTimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// How long Live may be busy with its own background work - file analysis in particular,
    /// which on a large library runs into minutes - before the run stops waiting for it.
    /// </summary>
    public int SettleTimeoutSeconds { get; set; } = 900;

    /// <summary>Seconds a generated file's size must stay unchanged before it counts as finished.</summary>
    public double FileStabilitySeconds { get; set; } = 2.0;

    public bool CaptureDiagnosticScreenshots { get; set; } = true;

    /// <summary>
    /// Whether the batch may move its own window out of the way when that window is what stands
    /// between a click and Live.
    ///
    /// It is the whole of Run A on 2026-11-21: the clip point was inside the Skeer autoSTEM window,
    /// the guard refused to click through it - correctly - and the job died reporting that Live would
    /// not separate stems. The move is real and it is visible on screen: the window goes to the nearest
    /// edge that clears the point and comes back to exactly where it was, including when the stage
    /// throws. Turn this off to watch a supervised leg decide the same thing without touching the
    /// desktop, which is the point of making it a key rather than a constant.
    /// </summary>
    public bool MoveOurWindowForClicks { get; set; } = true;

    public static LiveUiProfile Load()
    {
        try
        {
            var profile = JsonStore.Load<LiveUiProfile>(FilePath);
            if (profile is not null) return profile;
        }
        catch
        {
            // fall back to defaults
        }

        var defaults = new LiveUiProfile();
        try
        {
            JsonStore.Save(FilePath, defaults);
        }
        catch
        {
            // read-only profile location is not fatal
        }
        return defaults;
    }
}
