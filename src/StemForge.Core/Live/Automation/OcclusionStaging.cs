using System.Drawing;

namespace StemForge.Core.Live.Automation;

#if STEMFORGE_TEST_HOOKS
/// <summary>
/// The staging hook a validation leg uses to put this run's own window over Live's click target at
/// the exact moment the occlusion guard is about to be asked.
///
/// The behaviour under test is real - a covered point is refused, and the recovery uncovers it - but
/// the state that produces it is not something a batch is allowed to cause on purpose. It used to be
/// reached by a person clicking the app window during the seconds the clip search takes, which makes
/// a leg a race against its own timing. This class turns that into one deterministic call: the leg
/// arms it, the run raises its own window, and the guard is asked afterwards rather than hoped for.
///
/// Three things keep it a hook rather than a feature. It is compiled in only under
/// <c>STEMFORGE_TEST_HOOKS</c>, so a release binary holds none of this file - not the code, not the
/// name of the variable, not the value it looks for. It reads one environment value that no file a
/// person edits can carry, so no setting in <c>settings.json</c> or <c>ui-profile.json</c> can arm it
/// and nothing an operator forgets to unset can stage a window mid-batch. And it will only ever place
/// the window that this process can prove is its own: the ownership test runs before the activation
/// request, so a hook that was aimed at somebody else's window stages nothing at all.
/// </summary>
public static class OcclusionStaging
{
    /// <summary>The environment key the leg sets. It is not a setting, and is not read anywhere else.</summary>
    public const string ActivationVariable = "STEMFORGE_OCCLUSION_STAGING";

    /// <summary>The only value that arms it, named for what it does rather than for the leg that needs it.</summary>
    public const string InFrontValue = "our-window-in-front";

    /// <summary>How the staging ended, one value per way it can fail to have happened.</summary>
    public enum Outcome
    {
        /// <summary>The leg did not arm the hook. The normal answer for every run ever started by a person.</summary>
        NotArmed,

        /// <summary>Our window is in front, and the guard will be asked against a desktop that is really covered.</summary>
        Staged,

        /// <summary>
        /// This process owns no main window, which is what a console host reports. The leg is not the
        /// leg it was written as: there is no window here to stage, so the recovery cannot be reached.
        /// </summary>
        NoWindowOfOurOwn,

        /// <summary>
        /// The window this process names as its own belongs to another process. Nothing was raised;
        /// staging another application's window would be the desktop manipulation the hook exists to avoid.
        /// </summary>
        WindowIsNotOurs,

        /// <summary>Windows declined the foreground, so the point may or may not be covered and the leg cannot be trusted.</summary>
        ActivationRefused,
    }

    /// <summary>The verdict and the sentence the run logs for it - empty when nothing was armed.</summary>
    public readonly record struct Decision(Outcome Result, string Sentence);

    /// <summary>The desktop the hook reads and, if every check holds, the one window it may raise.</summary>
    public interface ISurface
    {
        /// <summary>The main window of the process running this code, or <see cref="IntPtr.Zero"/>.</summary>
        IntPtr OwnMainWindow { get; }

        /// <summary>The process that owns that window - the check, not the title.</summary>
        uint ProcessIdOf(IntPtr window);

        /// <summary>Its rectangle, for the sentence that says where the window ended up.</summary>
        WindowRect? RectOf(IntPtr window);

        /// <summary>Its title, so the log names the window it placed rather than a handle.</summary>
        string TitleOf(IntPtr window);

        /// <summary>Brings that window frontmost. False when it did not become the foreground window.</summary>
        bool Raise(IntPtr window);
    }

    /// <summary>The one read of the environment, kept apart so the decision below stays testable.</summary>
    public static bool Armed() =>
        Environment.GetEnvironmentVariable(ActivationVariable) == InFrontValue;

    /// <summary>
    /// Places this run's own window over the target, or says precisely why it did not.
    ///
    /// <paramref name="armed"/> is a parameter rather than a call to <see cref="Armed"/> so a test can
    /// drive both branches without editing the environment of the process running it; the caller in
    /// the runner passes exactly what that read returns.
    /// </summary>
    public static Decision Stage(ISurface surface, bool armed)
    {
        if (!armed) return new Decision(Outcome.NotArmed, string.Empty);

        var ours = surface.OwnMainWindow;
        if (ours == IntPtr.Zero)
            return new Decision(Outcome.NoWindowOfOurOwn,
                "the leg armed the staging hook, but this process owns no main window - a console " +
                "host has nothing to put in front, so the covered point this leg is about cannot occur");

        var owner = surface.ProcessIdOf(ours);
        if (owner != (uint)Environment.ProcessId)
            return new Decision(Outcome.WindowIsNotOurs,
                $"the window this process names as its own (#{ours}) belongs to process {owner}, " +
                $"not to {Environment.ProcessId}; nothing was raised");

        if (!surface.Raise(ours))
            return new Decision(Outcome.ActivationRefused,
                $"'{surface.TitleOf(ours)}' was asked to come forward and did not, so the click point " +
                "is not known to be covered");

        var rect = surface.RectOf(ours);
        return new Decision(Outcome.Staged,
            $"staging hook: '{surface.TitleOf(ours)}' (pid {Environment.ProcessId}) is now in front at " +
            $"{rect?.X},{rect?.Y} {rect?.Width}x{rect?.Height} - the occlusion guard is asked against this");
    }
}
#endif
