using System.Diagnostics;
using System.ComponentModel;
using System.Windows.Automation;
using static StemForge.Core.Live.Automation.NativeMethods;

namespace StemForge.Core.Live.Automation;

public sealed class LiveTakeoverWindowObserver : ITakeoverWindowObserver
{
    private readonly Dictionary<IntPtr, WindowGenerationFact> _known = new();

    public WindowCensus Observe(TakeoverProcessIdentity expected)
    {
        try
        {
            using var process = Process.GetProcessById(expected.ProcessId);
            if (!MatchesIdentity(process, expected, out var identityError))
                return Incomplete(expected, identityError);

            if (!LiveProcessWindows.TryForProcess(expected.ProcessId, out var windows, out var enumerationError))
                return Incomplete(expected, enumerationError ?? "window enumeration failed");

            var observations = new List<WindowObservation>(windows.Count);
            foreach (var window in windows)
            {
                if (!TryObserve(window, process, expected, out var observation, out var readError))
                    return Incomplete(expected, readError);
                observations.Add(observation!);
            }

            if (!MatchesIdentity(process, expected, out identityError))
                return Incomplete(expected, identityError);

            var currentHandles = windows.Select(w => w.Handle).ToHashSet();
            foreach (var vanished in _known.Keys.Where(h => !currentHandles.Contains(h)).ToArray())
                _known.Remove(vanished);

            foreach (var observation in observations)
            {
                var instance = observation.Instance;
                _known[instance.Handle] = new WindowGenerationFact(
                    instance.ProcessId,
                    instance.ProcessStartTicks,
                    instance.ClassName,
                    instance.Generation);
            }

            return new WindowCensus(expected, true, observations, null);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return Incomplete(expected, $"process/window identity could not be read: {ex.Message}");
        }
    }

    private bool TryObserve(
        TopLevelWindow window,
        Process process,
        TakeoverProcessIdentity expected,
        out WindowObservation? observation,
        out string? error)
    {
        observation = null;
        error = null;
        var handle = window.Handle;

        if (!IsWindow(handle))
        {
            error = $"window {handle:X} vanished before observation";
            return false;
        }

        GetWindowThreadProcessId(handle, out var pidBefore);
        if (pidBefore != expected.ProcessId)
        {
            error = $"window {handle:X} changed process before observation";
            return false;
        }

        if (!TryGetClassName(handle, out var className))
        {
            error = $"window {handle:X} did not expose a class name";
            return false;
        }

        var title = GetTitle(handle);
        var visible = IsWindowVisible(handle);
        var enabled = IsWindowEnabled(handle);
        var owner = GetWindow(handle, GwOwner);
        int? ownerPid = null;
        if (owner != IntPtr.Zero)
        {
            GetWindowThreadProcessId(owner, out var rawOwnerPid);
            if (rawOwnerPid == 0)
            {
                error = $"window {handle:X} owner {owner:X} did not expose a process";
                return false;
            }
            ownerPid = (int)rawOwnerPid;
        }

        var root = GetAncestor(handle, GaRoot);
        var topLevel = root == handle;
        var style = GetWindowLong(handle, GwlStyle);
        var exStyle = GetWindowLong(handle, GwlExStyle);
        var foregroundRoot = GetAncestor(GetForegroundWindow(), GaRoot);
        var foreground = foregroundRoot == handle;
        var uia = ReadUia(handle);

        if (!IsWindow(handle))
        {
            error = $"window {handle:X} vanished during observation";
            return false;
        }

        GetWindowThreadProcessId(handle, out var pidAfter);
        if (pidAfter != pidBefore)
        {
            error = $"window {handle:X} changed process during observation";
            return false;
        }

        if (!MatchesIdentity(process, expected, out error))
            return false;

        var generation = 1L;
        if (_known.TryGetValue(handle, out var previous) &&
            previous.ProcessId == pidBefore && previous.ProcessStartTicks == expected.StartedUtcTicks &&
            string.Equals(previous.ClassName, className, StringComparison.Ordinal))
        {
            generation = previous.Generation;
        }
        else if (previous is not null)
        {
            generation = previous.Generation + 1;
        }

        var instance = new WindowInstance(handle, (int)pidBefore, expected.StartedUtcTicks, className, generation);
        observation = new WindowObservation(
            instance,
            title,
            visible,
            enabled,
            owner,
            ownerPid,
            topLevel,
            style,
            exStyle,
            foreground,
            uia.Evidence,
            uia.Error);
        return true;
    }

    private static (UiaDialogEvidence Evidence, string? Error) ReadUia(IntPtr handle)
    {
        var root = LiveUi.FromHandle(handle);
        if (root is null)
            return (new UiaDialogEvidence(false, false, false, 0, null, string.Empty, string.Empty,
                Array.Empty<DialogControlEvidence>()), "UIA root was unavailable");

        bool? modal = null;
        string? error = null;
        string controlType = string.Empty;
        string automationId = string.Empty;
        var controls = new List<DialogControlEvidence>();

        try
        {
            controlType = ControlName(root.Current.ControlType);
            automationId = root.Current.AutomationId ?? string.Empty;
            if (root.TryGetCurrentPattern(WindowPattern.Pattern, out var pattern) &&
                pattern is WindowPattern window)
            {
                modal = window.Current.IsModal;
            }
        }
        catch
        {
            error = "UIA window metadata could not be read";
        }

        var scan = LiveUi.Scan(root);
        if (scan.Read.Unreadable)
            error ??= "UIA tree could not be read";

        foreach (var element in scan.Elements)
        {
            try
            {
                var type = element.Current.ControlType;
                if (type != ControlType.Button && type != ControlType.MenuItem && type != ControlType.Edit)
                    continue;

                var supportsValue = element.TryGetCurrentPattern(ValuePattern.Pattern, out var valuePattern);
                var supportsInvoke = element.TryGetCurrentPattern(InvokePattern.Pattern, out _);
                bool? readOnly = null;
                if (supportsValue && valuePattern is ValuePattern value)
                    readOnly = value.Current.IsReadOnly;

                controls.Add(new DialogControlEvidence(
                    ControlName(type),
                    element.Current.Name ?? string.Empty,
                    element.Current.AutomationId ?? string.Empty,
                    element.Current.IsEnabled,
                    supportsValue,
                    supportsInvoke,
                    readOnly));
            }
            catch
            {
                error = "a UIA control changed or could not be read";
            }
        }

        return (new UiaDialogEvidence(
            true,
            error is null && !scan.Read.Unreadable,
            scan.Read.Truncated,
            scan.Read.TotalCount,
            modal,
            controlType,
            automationId,
            controls), error);
    }

    private static string ControlName(ControlType type)
    {
        if (type == ControlType.Button) return "Button";
        if (type == ControlType.MenuItem) return "MenuItem";
        if (type == ControlType.Edit) return "Edit";
        return type.ProgrammaticName;
    }

    private static bool MatchesIdentity(Process process, TakeoverProcessIdentity expected, out string? error)
    {
        error = null;
        try
        {
            if (process.HasExited)
            {
                error = "process exited before its identity could be verified";
                return false;
            }

            var start = process.StartTime.ToUniversalTime().Ticks;
            var path = process.MainModule?.FileName ?? string.Empty;
            if (start != expected.StartedUtcTicks ||
                !string.Equals(path, expected.ExePath, StringComparison.OrdinalIgnoreCase))
            {
                error = "process identity did not match PID/start/exe";
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            error = $"process identity could not be read: {ex.Message}";
            return false;
        }
    }

    private static WindowCensus Incomplete(TakeoverProcessIdentity expected, string? error) =>
        new(expected, false, Array.Empty<WindowObservation>(), error ?? "window census incomplete");

    private sealed record WindowGenerationFact(int ProcessId, long ProcessStartTicks, string ClassName, long Generation);
}
