using System.Diagnostics;
using StemForge.Core.Live.Automation;
using Xunit;

namespace StemForge.Tests;

public sealed class LiveTakeoverWindowObserverTests
{
    [Fact]
    public void OtherVisibleWindowsRetainsItsTitledContractForRunnerCallers()
    {
        using var session = new FakeLiveSession("Observer Fixture - Ableton Live 12 Suite");
        var prompt = session.RaiseMessageBox(actsOnDiscardKey: false, title: string.Empty);

        var windows = LiveProcessWindows.OtherVisibleWindows(Environment.ProcessId, session.MainHandle);

        Assert.Equal(string.Empty, prompt.Text);
        Assert.DoesNotContain(windows, w => w.Handle == prompt.Handle);
    }

    [Fact]
    public void TakeoverCensusIncludesCaptionlessWindows()
    {
        using var session = new FakeLiveSession("Observer Fixture - Ableton Live 12 Suite");
        using var process = Process.GetCurrentProcess();
        var observer = new LiveTakeoverWindowObserver();
        var identity = Identity(process);
        _ = observer.Observe(identity);
        var prompt = session.RaiseMessageBox(actsOnDiscardKey: false, title: string.Empty);

        var census = observer.Observe(identity);
        var observation = Assert.Single(census.Windows, w => w.Instance.Handle == prompt.Handle);

        Assert.True(census.Complete, census.Error);
        Assert.Equal(string.Empty, observation.Title);
        Assert.Equal(true, observation.Visible);
        Assert.Equal(identity.ProcessId, observation.Instance.ProcessId);
        Assert.Equal(identity.StartedUtcTicks, observation.Instance.ProcessStartTicks);
        Assert.True(observation.Instance.Generation > 0);
    }

    [Fact]
    public void AnObserverRefusesAChangedProcessIdentity()
    {
        using var process = Process.GetCurrentProcess();
        var identity = Identity(process);
        var observer = new LiveTakeoverWindowObserver();

        var census = observer.Observe(identity with { StartedUtcTicks = identity.StartedUtcTicks + 1 });

        Assert.False(census.Complete);
        Assert.Contains("identity", census.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(census.Windows);
    }

    [Fact]
    public void ACensusIdentifiesTheOwnedMainAndCaptionlessPromptSeparately()
    {
        using var session = new FakeLiveSession("Observer Fixture - Ableton Live 12 Suite");
        using var process = Process.GetCurrentProcess();
        var observer = new LiveTakeoverWindowObserver();
        var identity = Identity(process);
        _ = observer.Observe(identity);
        var prompt = session.RaiseMessageBox(actsOnDiscardKey: false, title: string.Empty);

        var census = observer.Observe(identity);
        var main = TakeoverWindowSafety.PickMain(census);
        var assessment = TakeoverWindowSafety.Assess(census, main,
            census.Windows.Where(w => w.Instance.Handle != prompt.Handle).Select(w => w.Instance).ToHashSet());

        Assert.NotNull(main);
        Assert.Equal(session.MainHandle, main!.Handle);
        Assert.Equal(WindowSafetyVerdict.UnresolvedDialog, assessment.Verdict);
    }

    [Fact]
    public void AReadableSaveDialogIsClassifiedAsFileDialog()
    {
        using var session = new FakeLiveSession("Observer Fixture - Ableton Live 12 Suite");
        using var process = Process.GetCurrentProcess();
        var observer = new LiveTakeoverWindowObserver();
        var identity = Identity(process);
        _ = observer.Observe(identity);
        var dialog = session.RaiseDialog(() => new FakeSaveDialog(FakeSaveDialog.Confirm.WritesTheFile));

        var census = observer.Observe(identity);
        var main = TakeoverWindowSafety.PickMain(census);
        var assessment = TakeoverWindowSafety.Assess(census, main,
            census.Windows.Where(w => w.Instance.Handle != dialog.Handle).Select(w => w.Instance).ToHashSet());
        var classification = assessment.Dialogs.SingleOrDefault(d => d.Window.Handle == dialog.Handle);
        var observation = census.Windows.SingleOrDefault(w => w.Instance.Handle == dialog.Handle);
        var controls = observation is null
            ? "<no observation>"
            : string.Join("\n", observation.Uia.Controls.Select(c =>
                $"type={c.ControlType} name=\"{c.Name}\" id=\"{c.AutomationId}\" enabled={c.IsEnabled} " +
                $"value={c.SupportsValuePattern} invoke={c.SupportsInvokePattern} readOnly={c.IsReadOnly}"));

        Assert.True(classification?.Verdict == DialogVerdict.FileDialog,
            $"expected FileDialog, got {classification?.Verdict}; census={assessment.Verdict}; " +
            $"error={observation?.ReadError}; root={observation?.Uia.RootAvailable}; " +
            $"readable={observation?.Uia.TreeReadable}; truncated={observation?.Uia.Truncated}; " +
            $"modal={observation?.Uia.IsModal}; owner={observation?.Owner:X}; main={main?.Handle:X}\n{controls}");
    }

    private static TakeoverProcessIdentity Identity(Process process) =>
        new(process.Id, process.StartTime.ToUniversalTime().Ticks, process.MainModule!.FileName);
}
