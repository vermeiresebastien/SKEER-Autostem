using System.Runtime.InteropServices;
using System.Windows.Forms;
using StemForge.Core.Live;
using StemForge.Core.Live.Automation;

namespace StemForge.Tests;

/// <summary>
/// Windows that belong to the test process and stand in for Ableton's own: a main window with
/// whatever title a case needs, and a dialog shaped like Live's Save As.
///
/// Everything here is parked off the visible desktop and never activated. The point is that a
/// rule about somebody's unsaved set can be exercised without their Live, their screen or their
/// pointer - the suite asserting its own promises instead of taking them on trust.
/// </summary>
internal static class FakeWindows
{
    internal const int WmKeyDown = 0x0100;
    internal const int VkReturn = 0x0D;
    internal const int VkEscape = 0x1B;

    [DllImport("user32.dll")]
    internal static extern bool EnableWindow(IntPtr hWnd, bool enable);
}

/// <summary>
/// A dialog with the shape that matters: a labelled file-name field, an optional confirm button,
/// and its own answer to Enter. It records what it was asked to save, so a test can tell "named
/// and confirmed" from "dismissed".
/// </summary>
internal sealed class FakeSaveDialog : Form
{
    internal enum Confirm
    {
        /// <summary>The button writes the typed path, the way Live writes the set.</summary>
        WritesTheFile,

        /// <summary>The button is offered and enabled, and pressing it does nothing.</summary>
        Inert,

        /// <summary>The button is offered and disabled, so no pattern can press it.</summary>
        Disabled,

        /// <summary>No button the takeover would recognise.</summary>
        None,
    }

    private readonly TextBox? _name;
    private readonly Confirm _confirm;
    private readonly bool _enterConfirms;

    internal FakeSaveDialog(Confirm confirm, bool hasEdit = true, bool readOnlyField = false, bool enterConfirms = false)
    {
        _confirm = confirm;
        _enterConfirms = enterConfirms;

        Text = "Save Live Set As";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.Manual;
        Location = new System.Drawing.Point(-32000, -32000);
        ClientSize = new System.Drawing.Size(420, 140);
        ShowInTaskbar = false;

        if (hasEdit)
        {
            Controls.Add(new Label { Text = "File name:", Location = new System.Drawing.Point(12, 16), AutoSize = true });
            _name = new TextBox { Location = new System.Drawing.Point(12, 40), Width = 390, ReadOnly = readOnlyField };
            Controls.Add(_name);
        }

        if (confirm != Confirm.None)
        {
            var save = new Button
            {
                Text = "Save",
                Location = new System.Drawing.Point(240, 92),
                Width = 80,
                Enabled = confirm != Confirm.Disabled,
            };

            if (confirm == Confirm.WritesTheFile) save.Click += (_, _) => ConfirmAndClose();
            Controls.Add(save);
        }

        var cancel = new Button { Text = "Cancel", Location = new System.Drawing.Point(326, 92), Width = 80 };
        cancel.Click += (_, _) => { CancelPressed = true; Close(); };
        Controls.Add(cancel);
    }

    internal string? WrittenPath { get; private set; }

    /// <summary>
    /// The write exception, if ConfirmAndClose's write threw. Recorded rather than swallowed: a
    /// red takeover poll can only say "no file appeared", and the next flake has to name its own
    /// cause - the cold-start failure of 2026-11-19 was undiagnosable precisely because this was
    /// a silent catch.
    /// </summary>
    internal string? WriteError { get; private set; }

    internal bool CancelPressed { get; private set; }

    internal bool EscapePressed { get; private set; }

    protected override bool ShowWithoutActivation => true;

    private void ConfirmAndClose()
    {
        if (_name is null)
        {
            Close();
            return;
        }

        WrittenPath = _name.Text;
        try
        {
            File.WriteAllText(WrittenPath, "a fake .als written by the test dialog");
            WriteError = null;
        }
        catch (Exception ex)
        {
            WriteError = ex.ToString();
        }

        Close();
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == FakeWindows.WmKeyDown)
        {
            var key = message.WParam.ToInt32();

            if (key == FakeWindows.VkEscape) EscapePressed = true;

            // A posted Enter is what a dialog without a recognised button has to answer. This
            // dialog's answer is the case's choice: confirm, or ignore it and stay up.
            if (key == FakeWindows.VkReturn)
            {
                if (_enterConfirms) ConfirmAndClose();
                return;
            }
        }

        base.WndProc(ref message);
    }
}

/// <summary>
/// A message box shaped like Live's save question: labelled buttons and no edit field - the
/// absence of an edit is exactly the signal
/// <see cref="LiveSessionTakeover.IsFileSaveDialog"/> uses to tell a save dialog from a prompt.
/// <paramref name="actsOnDiscardKey"/> decides whether the posted accelerator is honoured, and
/// <see cref="DiscardKeyReceived"/> says whether it was: a prompt that acts on the key models a
/// question the run answered, one that does not models a question nothing could answer, which is
/// what a budget exhaustion looks like from the dialog's side. <paramref name="labels"/> are the
/// buttons offered; a prompt that offers none of the discard labels is one the run cannot answer
/// at all, and nothing is posted, clicked or activated for it.
/// </summary>
internal sealed class FakeMessageBox : Form
{
    internal const int VkD = 0x44;

    private readonly bool _actsOnDiscardKey;

    internal FakeMessageBox(
        bool actsOnDiscardKey, string title = "Save set?", string[]? labels = null)
    {
        _actsOnDiscardKey = actsOnDiscardKey;

        Text = title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.Manual;
        Location = new System.Drawing.Point(-32000, -32000);
        ClientSize = new System.Drawing.Size(300, 110);
        ShowInTaskbar = false;

        var offered = labels ?? new[] { "Don't Save", "Cancel" };
        for (var i = 0; i < offered.Length; i++)
            Controls.Add(new Button
            {
                Text = offered[i],
                Location = new System.Drawing.Point(20 + i * 140, 62),
                Width = 120
            });
    }

    internal bool DiscardKeyReceived { get; private set; }

    internal bool EscapeReceived { get; private set; }

    protected override bool ShowWithoutActivation => true;

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == FakeWindows.WmKeyDown)
        {
            var key = message.WParam.ToInt32();

            if (key == FakeWindows.VkEscape) EscapeReceived = true;

            // The accelerator the takeover posts for "Don't Save" is its first letter, per
            // DialogKey.ForLabel. Honoured or not, it is recorded: a test that asserts the
            // prompt went unanswered has to be able to see the key that arrived.
            if (key == VkD && _actsOnDiscardKey)
            {
                DiscardKeyReceived = true;
                Close();
            }
        }

        base.WndProc(ref message);
    }
}

/// <summary>Runs one window on its own STA thread with a message pump, for as long as it is up.</summary>
internal sealed class FakeFormHost : IDisposable
{
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new(false);
    private Form? _form;
    private IntPtr _handle;

    internal FakeFormHost(Func<Form> create)
    {
        _thread = new Thread(() =>
        {
            try
            {
                _form = create();
                _form.Show();

                // Captured once, while the window exists: reading Form.Handle after the form is
                // disposed throws, and cleanup has to be able to ask whether the window is gone.
                _handle = _form.Handle;
                _ready.Set();
                Application.Run(_form);
            }
            catch (Exception ex)
            {
                Failure = ex;
                _ready.Set();
            }
        })
        {
            IsBackground = true,
        };

        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();

        if (!_ready.Wait(TimeSpan.FromSeconds(10)))
            throw new TimeoutException("the fake window never appeared");
        if (Failure is not null)
            throw new InvalidOperationException("the fake window failed to start", Failure);
    }

    internal Exception? Failure { get; private set; }

    internal Form Form => _form ?? throw new InvalidOperationException("the window was never created");

    internal IntPtr Handle => _handle;

    internal TopLevelWindow Window => new(Handle, Form.Text, "FakeWindow", true);

    /// <summary>Runs an action on the window's own thread, so WinForms state is never touched across threads.</summary>
    internal void OnUi(Action<Form> action)
    {
        var form = Form;
        if (form.IsDisposed) return;
        if (form.InvokeRequired) form.Invoke(() => action(form));
        else action(form);
    }

    public void Dispose()
    {
        try
        {
            if (_thread.IsAlive) Form.BeginInvoke(new Action(() => Form.Close()));
        }
        catch
        {
            // The loop already ended; there is nothing left to close.
        }

        _thread.Join(TimeSpan.FromSeconds(5));
    }
}

/// <summary>
/// A stand-in for one running Live: a titled main window plus the dialogs it raises, all in this
/// process. The takeover only ever reads windows and asks for actions, so it cannot tell the
/// difference - which is exactly what makes the refusal path testable.
/// </summary>
internal sealed class FakeLiveSession : IDisposable
{
    private readonly FakeFormHost _host;
    private readonly List<Form> _dialogs = new();
    private bool _closeRequested;

    internal FakeLiveSession(string title)
    {
        _host = new FakeFormHost(() => new MainWindow { Text = title });
    }

    internal IntPtr MainHandle => _host.Handle;

    internal Form Main => _host.Form;

    /// <summary>
    /// Shows a dialog and, like a modal, makes the main window look blocked while it is up. The
    /// dialog is constructed on its own UI thread - a WinForms control belongs to the thread that
    /// creates its handle, and building it here only to show it there is the kind of cross-thread
    /// accident this fixture must not have.
    /// </summary>
    internal FakeSaveDialog RaiseDialog(Func<FakeSaveDialog> create, bool blockOwner = true)
    {
        FakeSaveDialog? dialog = null;

        _host.OnUi(main =>
        {
            if (blockOwner) FakeWindows.EnableWindow(main.Handle, false);
            dialog = create();
            _dialogs.Add(dialog);
            dialog.Show(main);
        });

        return dialog ?? throw new InvalidOperationException("the dialog was never created");
    }

    /// <summary>
    /// The message-box twin of <see cref="RaiseDialog"/>: same modal behaviour, but the dialog
    /// has no edit field, so the takeover reads it as a prompt and not as a save dialog.
    /// </summary>
    internal FakeMessageBox RaiseMessageBox(
        bool actsOnDiscardKey, bool blockOwner = true, string title = "Save set?",
        string[]? labels = null)
    {
        FakeMessageBox? dialog = null;

        _host.OnUi(main =>
        {
            if (blockOwner) FakeWindows.EnableWindow(main.Handle, false);
            dialog = new FakeMessageBox(actsOnDiscardKey, title, labels);
            _dialogs.Add(dialog);
            dialog.Show(main);
        });

        return dialog ?? throw new InvalidOperationException("the dialog was never created");
    }

    internal void SetTitle(string title) => _host.OnUi(main => main.Text = title);

    internal void CloseMain() => _host.OnUi(main =>
    {
        if (_closeRequested) return;
        _closeRequested = true;
        FakeWindows.EnableWindow(main.Handle, true);
        main.Close();
    });

    public void Dispose()
    {
        try
        {
            _host.OnUi(main =>
            {
                FakeWindows.EnableWindow(main.Handle, true);
                foreach (var dialog in _dialogs)
                    if (!dialog.IsDisposed) dialog.Close();
            });
        }
        catch
        {
            // The pump is gone; the windows go with the process.
        }

        _host.Dispose();

        // Windows belong to the process being reused by the next case: leave no visible, titled
        // window behind for its own window search to mistake for the session it just made.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (DateTime.UtcNow < deadline && WindowControl.IsVisible(MainHandle))
            Thread.Sleep(20);
    }

    private sealed class MainWindow : Form
    {
        internal MainWindow()
        {
            FormBorderStyle = FormBorderStyle.FixedSingle;
            StartPosition = FormStartPosition.Manual;
            Location = new System.Drawing.Point(-32000, -32000);
            ClientSize = new System.Drawing.Size(600, 400);
            ShowInTaskbar = false;
        }

        protected override bool ShowWithoutActivation => true;
    }
}

/// <summary>
/// The takeover's process-level actions, recorded instead of performed. Nothing here sends input,
/// moves a pointer or ends a process: <see cref="Alive"/> is the fake session going away.
/// </summary>
internal sealed class FakeTakeoverActions : ITakeoverActions
{
    private volatile bool _alive = true;

    internal bool Alive
    {
        get => _alive;
        set => _alive = value;
    }

    internal Func<IntPtr, bool> Activate { get; set; } = _ => true;

    internal Action? OnSave { get; set; }

    /// <summary>
    /// What the fake says about the save keystroke. A refusal is a normal answer, so the rules above
    /// it have to be exercised against one without anybody's desktop being touched.
    /// </summary>
    internal InjectionResult SaveVerdict { get; set; } =
        new(InjectionOutcome.Injected, "injected", "the save keystroke was asked for");

    /// <summary>Which window the save was aimed at - the session's own, or nothing.</summary>
    internal IntPtr SaveTarget { get; private set; }

    internal Action? OnClose { get; set; }

    internal int Saves { get; private set; }

    internal int Closes { get; private set; }

    internal int Terminations { get; private set; }

    internal int TerminationAttempts { get; private set; }

    internal LiveOwnership Ownership { get; set; } = LiveOwnership.ThisRun;

    internal TakeoverProcessStatus Status { get; set; } = TakeoverProcessStatus.AliveAndExpected;

    internal bool IdentityValid { get; set; } = true;

    public bool TryActivateMain(IntPtr main) => Activate(main);

    public InjectionResult RequestSave(IntPtr main)
    {
        Saves++;
        SaveTarget = main;
        OnSave?.Invoke();
        return SaveVerdict;
    }

    public void RequestClose(IntPtr main)
    {
        Closes++;
        OnClose?.Invoke();
    }

    public TakeoverProcessStatus GetStatus(TakeoverProcessIdentity identity) =>
        !Alive ? TakeoverProcessStatus.Exited
        : IdentityValid ? Status
        : TakeoverProcessStatus.IdentityMismatch;

    public LiveOwnership OwnershipOf(int processId) => Ownership;

    public bool TryTerminate(TakeoverProcessIdentity identity)
    {
        TerminationAttempts++;
        if (GetStatus(identity) != TakeoverProcessStatus.AliveAndExpected ||
            OwnershipOf(identity.ProcessId) != LiveOwnership.ThisRun)
            return false;

        Terminations++;
        Alive = false;
        Status = TakeoverProcessStatus.Exited;
        return true;
    }
}

internal sealed class RecordingTakeoverWindowObserver : ITakeoverWindowObserver
{
    private readonly ITakeoverWindowObserver _inner;

    internal RecordingTakeoverWindowObserver(ITakeoverWindowObserver? inner = null) =>
        _inner = inner ?? new LiveTakeoverWindowObserver();

    internal List<WindowCensus> Censuses { get; } = new();

    public WindowCensus Observe(TakeoverProcessIdentity expected)
    {
        var census = _inner.Observe(expected);
        Censuses.Add(census);
        return census;
    }

    internal string Describe() => string.Join("\n\n", Censuses.Select((census, index) =>
        $"census {index + 1}: complete={census.Complete} error={census.Error ?? "<none>"}\n" +
        string.Join("\n", census.Windows.Select(w =>
            $"handle={w.Instance.Handle:X} pid={w.Instance.ProcessId} class={w.Instance.ClassName} " +
            $"generation={w.Instance.Generation} title=\"{w.Title}\" visible={w.Visible} enabled={w.Enabled} " +
            $"owner={w.Owner:X} topLevel={w.IsTopLevel} readError={w.ReadError ?? "<none>"} " +
            $"uiaRoot={w.Uia.RootAvailable} readable={w.Uia.TreeReadable} truncated={w.Uia.Truncated} " +
            $"modal={w.Uia.IsModal}"))));
}

/// <summary>
/// A real, running process whose executable name is what the ownership code makes of it - a Live
/// this machine can legitimately say it launched, with a pid, a start time and an executable path
/// that all exist at once. That is the only way a provenance record can be tested against a process
/// rather than against a number someone made up.
///
/// Long enough to outlive the assertions, killed on dispose.
/// </summary>
internal sealed class FakeLiveProcess : IDisposable
{
    private readonly string _folder;

    internal FakeLiveProcess(string name = "Ableton Live 12 Suite")
    {
        _folder = Path.Combine(Path.GetTempPath(), $"StemForge.Tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_folder);
        var exe = Path.Combine(_folder, $"{name}.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), exe);

        Process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "-n 60 127.0.0.1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;

        // Provenance is checked against the module path and the start time, so the fixture has to
        // have read both before a case can claim anything about them. Immediately after a start the
        // image is not always mapped yet and the read comes back empty - or, measured on this machine
        // under suite load, comes back as "C:\WINDOWS\SYSTEM32\ntdll.dll", because the module snapshot
        // is incomplete and .NET caches whatever it got first on this Process object. So the wait is
        // for the executable that was actually launched, not for any path, and every retry refreshes
        // the cache: otherwise the fixture hands the wrong path to the journal and the ownership
        // verdict becomes a statement about the machine rather than about the rule under test.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            string? path;
            try
            {
                Process.Refresh();
                path = Process.MainModule?.FileName;
                StartedUtcTicks = Process.StartTime.ToUniversalTime().Ticks;
            }
            catch (Exception ex)
            {
                path = null;
                Failure = ex;
            }

            if (!string.IsNullOrEmpty(path) &&
                string.Equals(Path.GetFullPath(path), Path.GetFullPath(exe), StringComparison.OrdinalIgnoreCase))
            {
                ExePath = path;
                break;
            }

            if (DateTime.UtcNow >= deadline)
                throw new InvalidOperationException(
                    $"the fake Live (pid {Process.Id}) never described itself as the launched " +
                    $"\"{exe}\" (last read \"{path ?? "nothing"}\", " +
                    $"{Failure?.GetType().Name ?? "it reported nothing"})", Failure);

            Thread.Sleep(20);
        }

        // The journal does not reuse this Process object: it looks the pid up again and compares what
        // that fresh read says against the record. So the precondition every case rests on is that a
        // by-pid read agrees with the launch - proved here, so a machine that cannot describe its own
        // child fails as a fixture problem rather than being reported as an ownership verdict.
        while (true)
        {
            string freshPath;
            long freshTicks;
            try
            {
                using var byPid = System.Diagnostics.Process.GetProcessById(Process.Id);
                freshPath = byPid.MainModule?.FileName ?? string.Empty;
                freshTicks = byPid.StartTime.ToUniversalTime().Ticks;
            }
            catch (Exception ex)
            {
                freshPath = string.Empty;
                freshTicks = 0;
                Failure = ex;
            }

            var agrees =
                !string.IsNullOrEmpty(freshPath) &&
                string.Equals(Path.GetFullPath(freshPath), Path.GetFullPath(ExePath),
                    StringComparison.OrdinalIgnoreCase) &&
                freshTicks == StartedUtcTicks;

            if (agrees) break;

            if (DateTime.UtcNow >= deadline)
                throw new InvalidOperationException(
                    $"pid {Process.Id} re-read as \"{freshPath}\" at {freshTicks}, but the launch said " +
                    $"\"{ExePath}\" at {StartedUtcTicks} ({Failure?.GetType().Name ?? "it reported nothing"}) - " +
                    "the journal would answer \"identity I cannot read\" for this fixture, not for the rule",
                    Failure);

            Thread.Sleep(20);
        }
    }

    internal System.Diagnostics.Process Process { get; }

    /// <summary>The path a record has to name for this process to be provably the one launched.</summary>
    internal string ExePath { get; private set; }

    /// <summary>The last read that failed while waiting for the process to become describable.</summary>
    internal Exception? Failure { get; private set; }

    internal int Pid => Process.Id;

    internal long StartedUtcTicks { get; private set; }

    internal void Kill()
    {
        Process.Kill(entireProcessTree: true);
        Process.WaitForExit(5000);
    }

    public void Dispose()
    {
        try
        {
            if (!Process.HasExited) Process.Kill(entireProcessTree: true);
            Process.Dispose();
        }
        catch
        {
            // The test already made its point; cleanup is best effort.
        }

        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch
        {
            // ditto
        }
    }
}
