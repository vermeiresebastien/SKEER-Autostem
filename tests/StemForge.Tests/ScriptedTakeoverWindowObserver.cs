using System.Diagnostics;
using StemForge.Core.Live;
using StemForge.Core.Live.Automation;

namespace StemForge.Tests;

internal sealed class ScriptedTakeoverWindowObserver : ITakeoverWindowObserver
{
    private readonly Queue<WindowCensus> _censuses = new();

    internal ScriptedTakeoverWindowObserver(params WindowCensus[] censuses)
    {
        foreach (var census in censuses) _censuses.Enqueue(census);
    }

    internal int Calls { get; private set; }

    internal WindowCensus? Fallback { get; set; }

    public WindowCensus Observe(TakeoverProcessIdentity expected)
    {
        Calls++;
        if (_censuses.Count > 0) return _censuses.Dequeue();
        if (Fallback is { } fallback) return fallback;
        throw new InvalidOperationException(
            $"the scripted window observer ran out of censuses after {Calls} calls");
    }
}

internal static class ScriptedWindows
{
    internal static TakeoverProcessIdentity Identity(Process process) =>
        new(process.Id, process.StartTime.ToUniversalTime().Ticks, process.MainModule!.FileName!);

    internal static WindowInstance MainInstance(
        TakeoverProcessIdentity identity,
        IntPtr handle,
        long generation = 1,
        string className = "Ableton Live Window Class") =>
        new(handle, identity.ProcessId, identity.StartedUtcTicks, className, generation);

    internal static WindowInstance Child(
        TakeoverProcessIdentity identity,
        IntPtr handle,
        long generation = 1,
        string className = "Ableton Live Window Class") =>
        new(handle, identity.ProcessId, identity.StartedUtcTicks, className, generation);

    internal static UiaDialogEvidence Uia(
        bool? modal = false,
        bool readable = true,
        bool truncated = false,
        IEnumerable<DialogControlEvidence>? controls = null) =>
        new(true, readable, truncated, controls?.Count() ?? 0, modal, "Window", "",
            controls?.ToList() ?? new List<DialogControlEvidence>());

    internal static WindowObservation MainWindow(
        WindowInstance instance,
        string title = "TakeoverFixture Clean - Ableton Live 12 Suite",
        bool visible = true,
        bool enabled = true,
        UiaDialogEvidence? uia = null,
        string? readError = null) =>
        new(instance, title, visible, enabled, IntPtr.Zero, null, true, 0, 0, false,
            uia ?? Uia(false), readError);

    internal static WindowObservation Modal(
        WindowInstance instance,
        IntPtr main,
        string title = "",
        bool? modal = true,
        UiaDialogEvidence? uia = null) =>
        new(instance, title, true, false, main, instance.ProcessId, true, 0, 0, false,
            uia ?? Uia(modal), null);

    internal static WindowObservation NonModal(
        WindowInstance instance,
        IntPtr main,
        string title = "",
        UiaDialogEvidence? uia = null) =>
        new(instance, title, true, true, IntPtr.Zero, null, true, 0, 0, false,
            uia ?? Uia(false), null);

    internal static WindowCensus Census(
        TakeoverProcessIdentity identity,
        bool complete = true,
        string? error = null,
        params WindowObservation[] windows) =>
        new(identity, complete, windows, error);
}
