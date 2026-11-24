using System.Diagnostics;
using static StemForge.Core.Live.Automation.NativeMethods;

namespace StemForge.Core.Live.Automation;

public sealed record TopLevelWindow(IntPtr Handle, string Title, string ClassName, bool Visible)
{
    public override string ToString() => $"{Handle:X} '{Title}' [{ClassName}] visible={Visible}";
}

/// <summary>Enumerates the top-level windows a Live process owns (main window plus any dialogs).</summary>
public static class LiveProcessWindows
{
    public static IReadOnlyList<TopLevelWindow> ForProcess(int processId)
    {
        var result = new List<TopLevelWindow>();

        EnumWindows((hWnd, _) =>
        {
            GetWindowThreadProcessId(hWnd, out var pid);
            if (pid == (uint)processId)
            {
                result.Add(new TopLevelWindow(
                    hWnd,
                    GetTitle(hWnd),
                    GetClassName(hWnd),
                    IsWindowVisible(hWnd)));
            }
            return true;
        }, IntPtr.Zero);

        return result;
    }

    public static bool TryForProcess(
        int processId,
        out IReadOnlyList<TopLevelWindow> windows,
        out string? error)
    {
        var result = new List<TopLevelWindow>();
        string? failure = null;

        var completed = EnumWindows((hWnd, _) =>
        {
            if (!TryReadForProcess(hWnd, processId, out var window, out var readError))
            {
                failure = readError;
                return false;
            }

            if (window is not null) result.Add(window);
            return true;
        }, IntPtr.Zero);

        if (!completed)
        {
            windows = Array.Empty<TopLevelWindow>();
            error = failure ?? "EnumWindows did not complete";
            return false;
        }

        windows = result;
        error = null;
        return true;
    }

    private static bool TryReadForProcess(
        IntPtr handle,
        int processId,
        out TopLevelWindow? window,
        out string? error)
    {
        window = null;
        error = null;

        if (!IsWindow(handle))
        {
            error = $"window {handle:X} vanished before it could be read";
            return false;
        }

        GetWindowThreadProcessId(handle, out var pidBefore);
        if (pidBefore != (uint)processId) return true;

        var title = GetTitle(handle);
        var className = GetClassName(handle);
        var visible = IsWindowVisible(handle);

        if (!IsWindow(handle))
        {
            error = $"window {handle:X} vanished during the read";
            return false;
        }

        GetWindowThreadProcessId(handle, out var pidAfter);
        if (pidAfter != pidBefore)
        {
            error = $"window {handle:X} changed process during the read";
            return false;
        }

        if (string.IsNullOrEmpty(className))
        {
            error = $"window {handle:X} did not expose a class name";
            return false;
        }

        window = new TopLevelWindow(handle, title, className, visible);
        return true;
    }

    public static TopLevelWindow? MainWindow(int processId)
    {
        var windows = ForProcess(processId);
        return windows
            .Where(w => w.Visible && !string.IsNullOrWhiteSpace(w.Title))
            .OrderByDescending(w => w.Title.Length)
            .FirstOrDefault();
    }

    /// <summary>Visible top-level windows other than the given one (candidate dialogs).</summary>
    public static IReadOnlyList<TopLevelWindow> OtherVisibleWindows(int processId, IntPtr except)
    {
        return ForProcess(processId)
            .Where(w => w.Visible && w.Handle != except && !string.IsNullOrWhiteSpace(w.Title))
            .ToList();
    }

    public static bool IsAlive(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Names every Ableton Live process the machine is running, and says whether the process table
    /// could be read at all.
    ///
    /// This used to return a list and swallow both ways it could fail, so a failed look came back
    /// exactly like a desk with no Live on it - and "no Live on it" is the answer that authorises
    /// launching a second instance over somebody's unsaved set. The failure is returned as data now,
    /// because a count of zero cannot carry it.
    /// </summary>
    public static LiveProcessCensus Census()
    {
        Process[] snapshot;

        try
        {
            snapshot = Process.GetProcesses();
        }
        catch (Exception ex)
        {
            return LiveProcessCensus.Failed(ex.GetType().Name + ": " + ex.Message);
        }

        var sessions = new List<Process>();
        var unreadable = new List<int>();

        foreach (var process in snapshot)
        {
            string name;

            try
            {
                name = process.ProcessName;
            }
            catch (Exception)
            {
                // A process that has already gone is not a Live that was missed. One that is still
                // running and will not give up its name is, and it is kept as a gap: refusing to
                // name a window is a way for an instance to hide, and the census cannot tell that
                // apart from a handle that went stale a microsecond earlier.
                if (HasExited(process)) process.Dispose();
                else unreadable.Add(process.Id);
                continue;
            }

            if (name.StartsWith("Ableton Live", StringComparison.OrdinalIgnoreCase)) sessions.Add(process);
            else process.Dispose();
        }

        return new LiveProcessCensus(sessions, unreadable, null);
    }

    /// <summary>
    /// Whether a process is provably gone. Unknown counts as still running, so the doubt becomes a
    /// gap in the census rather than an absence.
    /// </summary>
    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch
        {
            return false;
        }
    }
}
