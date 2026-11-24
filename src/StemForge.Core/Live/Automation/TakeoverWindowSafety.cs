using StemForge.Core.Live;

namespace StemForge.Core.Live.Automation;

public sealed record TakeoverProcessIdentity(int ProcessId, long StartedUtcTicks, string ExePath);

public enum TakeoverProcessStatus
{
    AliveAndExpected,
    Exited,
    IdentityMismatch,
}

public sealed record WindowInstance(
    IntPtr Handle,
    int ProcessId,
    long ProcessStartTicks,
    string ClassName,
    long Generation);

public sealed record DialogControlEvidence(
    string ControlType,
    string Name,
    string AutomationId,
    bool? IsEnabled,
    bool? SupportsValuePattern,
    bool? SupportsInvokePattern,
    bool? IsReadOnly);

public sealed record UiaDialogEvidence(
    bool RootAvailable,
    bool TreeReadable,
    bool Truncated,
    int ElementCount,
    bool? IsModal,
    string ControlType,
    string AutomationId,
    IReadOnlyList<DialogControlEvidence> Controls);

public sealed record WindowObservation(
    WindowInstance Instance,
    string? Title,
    bool? Visible,
    bool? Enabled,
    IntPtr? Owner,
    int? OwnerProcessId,
    bool? IsTopLevel,
    int? Style,
    int? ExStyle,
    bool? IsForeground,
    UiaDialogEvidence Uia,
    string? ReadError);

public sealed record WindowCensus(
    TakeoverProcessIdentity ExpectedIdentity,
    bool Complete,
    IReadOnlyList<WindowObservation> Windows,
    string? Error);

public enum DialogVerdict
{
    NonBlocking,
    FileDialog,
    MessageDialog,
    Unresolved,
    Ambiguous,
}

public enum WindowSafetyVerdict
{
    Clear,
    UnresolvedDialog,
    AmbiguousDialog,
}

public sealed record DialogClassification(WindowInstance Window, DialogVerdict Verdict);

public sealed record WindowSafetyAssessment(
    WindowSafetyVerdict Verdict,
    WindowInstance? Main,
    IReadOnlyList<DialogClassification> Dialogs);

public interface ITakeoverWindowObserver
{
    WindowCensus Observe(TakeoverProcessIdentity expected);
}

public static class TakeoverWindowSafety
{
    private static readonly string[] MessageButtons =
    {
        "Don't Save", "Don’t Save", "Dont Save", "Do Not Save", "Close without saving", "No",
        "Save", "OK", "Open",
    };

    public static WindowInstance? PickMain(WindowCensus census)
    {
        if (!census.Complete || !MatchesExpected(census))
            return null;

        var candidates = census.Windows
            .Where(w => MatchesExpected(w.Instance, census.ExpectedIdentity))
            .Where(w => w.Visible == true && w.IsTopLevel == true && !string.IsNullOrWhiteSpace(w.Title))
            .Where(w => string.IsNullOrEmpty(w.ReadError))
            .Select(w => w.Instance)
            .ToList();

        if (candidates.Count == 0)
            return null;

        var longest = candidates.Max(w => census.Windows.Single(o => o.Instance == w).Title!.Length);
        var winners = candidates
            .Where(w => census.Windows.Single(o => o.Instance == w).Title!.Length == longest)
            .Distinct()
            .ToList();

        return winners.Count == 1 ? winners[0] : null;
    }

    public static WindowSafetyAssessment Assess(
        WindowCensus census,
        WindowInstance? main,
        IReadOnlySet<WindowInstance> baseline)
    {
        if (!census.Complete || !MatchesExpected(census) || main is null ||
            !IsExpectedWindow(census, main))
        {
            return new WindowSafetyAssessment(WindowSafetyVerdict.AmbiguousDialog, main, Array.Empty<DialogClassification>());
        }

        var owned = census.Windows
            .Where(w => MatchesExpected(w.Instance, census.ExpectedIdentity))
            .ToList();

        if (owned.Select(w => w.Instance.Handle).Distinct().Count() != owned.Count)
            return new WindowSafetyAssessment(WindowSafetyVerdict.AmbiguousDialog, main, Array.Empty<DialogClassification>());

        var mainObservation = owned.Single(w => w.Instance == main);
        var classifications = new List<DialogClassification>();

        foreach (var observation in owned)
        {
            var verdict = observation.Instance == main
                ? ClassifyMain(observation)
                : ClassifyOther(observation, main, mainObservation);

            classifications.Add(new DialogClassification(observation.Instance, verdict));
            if (!string.IsNullOrEmpty(observation.ReadError) ||
                observation.Visible is null || observation.IsTopLevel is null)
            {
                classifications[^1] = new DialogClassification(observation.Instance, DialogVerdict.Ambiguous);
            }
        }

        if (mainObservation.Enabled != true &&
            !classifications.Any(d => d.Window != main &&
                d.Verdict is DialogVerdict.FileDialog or DialogVerdict.MessageDialog or DialogVerdict.Unresolved))
        {
            var mainIndex = classifications.FindIndex(d => d.Window == main);
            classifications[mainIndex] = new DialogClassification(main, DialogVerdict.Ambiguous);
        }

        var verdictForCensus = classifications.Any(d => d.Verdict == DialogVerdict.Ambiguous)
            ? WindowSafetyVerdict.AmbiguousDialog
            : classifications.Any(d => d.Verdict is DialogVerdict.FileDialog or DialogVerdict.MessageDialog or DialogVerdict.Unresolved)
                ? WindowSafetyVerdict.UnresolvedDialog
                : WindowSafetyVerdict.Clear;

        return new WindowSafetyAssessment(verdictForCensus, main, classifications);
    }

    public static bool SameSafetyFacts(WindowCensus left, WindowCensus right)
    {
        if (left.Complete != right.Complete || left.ExpectedIdentity != right.ExpectedIdentity ||
            left.Error != right.Error || left.Windows.Count != right.Windows.Count)
        {
            return false;
        }

        var leftWindows = left.Windows.OrderBy(w => w.Instance.Handle).ToList();
        var rightWindows = right.Windows.OrderBy(w => w.Instance.Handle).ToList();

        for (var i = 0; i < leftWindows.Count; i++)
        {
            var a = leftWindows[i];
            var b = rightWindows[i];

            if (a.Instance != b.Instance || a.Title != b.Title || a.Visible != b.Visible ||
                a.Enabled != b.Enabled || a.Owner != b.Owner || a.OwnerProcessId != b.OwnerProcessId ||
                a.IsTopLevel != b.IsTopLevel || a.Style != b.Style || a.ExStyle != b.ExStyle ||
                a.IsForeground != b.IsForeground || a.ReadError != b.ReadError ||
                !SameUia(a.Uia, b.Uia))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsExpectedWindow(WindowCensus census, WindowInstance expected) =>
        census.Complete && MatchesExpected(census) &&
        MatchesExpected(expected, census.ExpectedIdentity) &&
        census.Windows.Count(w => w.Instance == expected) == 1;

    private static DialogVerdict ClassifyMain(WindowObservation observation)
    {
        if (!UiaReadable(observation.Uia) || observation.Uia.IsModal == true)
        {
            return DialogVerdict.Ambiguous;
        }

        return DialogVerdict.NonBlocking;
    }

    private static DialogVerdict ClassifyOther(
        WindowObservation observation,
        WindowInstance main,
        WindowObservation mainObservation)
    {
        if (observation.Visible == false)
            return DialogVerdict.NonBlocking;
        if (observation.Visible != true || observation.IsTopLevel != true ||
            !UiaReadable(observation.Uia))
        {
            return DialogVerdict.Ambiguous;
        }

        var nativeModal = observation.Instance.ClassName == "#32770" ||
                          (observation.Owner == main.Handle && mainObservation.Enabled == false);
        var uiaModal = observation.Uia.IsModal;

        if (nativeModal && uiaModal == false)
            return DialogVerdict.Ambiguous;

        if (!nativeModal && uiaModal != true)
        {
            var positivelyNonModal = uiaModal == false ||
                                     (observation.Owner is not null && observation.Owner != main.Handle &&
                                      mainObservation.Enabled == true);
            return positivelyNonModal ? DialogVerdict.NonBlocking : DialogVerdict.Ambiguous;
        }

        var hasFileEdit = observation.Uia.Controls.Any(c =>
            c.ControlType == "Edit" && c.SupportsValuePattern == true &&
            (c.AutomationId is "1148" or "FileName" ||
             c.Name is "File name:" or "File name" or "Save in:"));
        var hasConfirm = observation.Uia.Controls.Any(c =>
            c.ControlType == "Button" && c.IsEnabled == true && c.SupportsInvokePattern == true &&
            c.Name is "Save" or "OK" or "Open");
        var hasMessageButton = observation.Uia.Controls.Any(c =>
            c.ControlType == "Button" && c.IsEnabled == true && c.SupportsInvokePattern == true &&
            MessageButtons.Contains(c.Name, StringComparer.Ordinal));

        if (hasFileEdit && hasConfirm)
            return DialogVerdict.FileDialog;
        if (hasMessageButton && !hasFileEdit)
            return DialogVerdict.MessageDialog;

        return DialogVerdict.Unresolved;
    }

    private static bool UiaReadable(UiaDialogEvidence uia) =>
        uia.RootAvailable && uia.TreeReadable && !uia.Truncated;

    private static bool MatchesExpected(WindowCensus census) =>
        census.ExpectedIdentity.ProcessId > 0 && census.ExpectedIdentity.StartedUtcTicks > 0 &&
        !string.IsNullOrWhiteSpace(census.ExpectedIdentity.ExePath);

    private static bool MatchesExpected(WindowInstance window, TakeoverProcessIdentity expected) =>
        window.ProcessId == expected.ProcessId && window.ProcessStartTicks == expected.StartedUtcTicks &&
        window.Handle != IntPtr.Zero;

    private static bool SameUia(UiaDialogEvidence left, UiaDialogEvidence right) =>
        left.RootAvailable == right.RootAvailable &&
        left.TreeReadable == right.TreeReadable &&
        left.Truncated == right.Truncated &&
        left.ElementCount == right.ElementCount &&
        left.IsModal == right.IsModal &&
        left.ControlType == right.ControlType &&
        left.AutomationId == right.AutomationId &&
        left.Controls.SequenceEqual(right.Controls);
}

public static class TakeoverTerminationPolicy
{
    public static TakeoverRefusalReason? RefusalFor(
        SaveState save,
        WindowSafetyVerdict windows) =>
        !UnsavedWorkPolicy.MayTerminate(save)
            ? TakeoverRefusalReason.UnsavedWork
            : windows switch
            {
                WindowSafetyVerdict.Clear => null,
                WindowSafetyVerdict.UnresolvedDialog => TakeoverRefusalReason.UnresolvedDialog,
                _ => TakeoverRefusalReason.AmbiguousDialog,
            };
}
