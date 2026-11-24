# Skeer autoSTEM — setup guide

This guide covers launching the app, pointing it at Ableton Live, choosing an output
folder, running the first batch, and leaving a batch running overnight.

---

## 1. Launch the app

The published build is a single self-contained executable:

```
artifacts/SkeerAutoSTEM\SkeerAutoSTEM.exe
```

Double-click it (or make a desktop shortcut to it). No installer and no .NET runtime are
required — everything autostem needs is inside that one file. The first launch takes a
few seconds while Windows unpacks it.

To build it yourself: `./build.ps1`, or

```powershell
dotnet publish src/StemForge.App/StemForge.App.csproj -c Release -r win-x64 `
  --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

The app stores its own state in `%LOCALAPPDATA%\SkeerAutoSTEM`: `settings.json` (your
preferences), `queue.json` (the queue), `work\` (per-job working projects), `logs\` (run
logs and diagnostic screenshots). Deleting that folder resets the app to first-launch
defaults; it never touches your audio or your Live sets.

---

## 2. Locate Ableton Live

autostem finds Live automatically on first launch — it looks at the registry, the
standard Ableton folders (including the hidden `.Live 12 Suite_updated` style folders an
update creates) and any running Live process. Of what it finds it prefers an ordinary
install folder, and takes the **newest** build within that; an update-staging folder is
tried only when there is nothing else, because launching it starts a fresh Core Library
import that leaves Live's main window disabled for as long as that takes. The **Ableton
Live** panel in the app shows what it settled on, for example:

```
Ableton Live: Ableton Live 12.3.2 Suite (C:\ProgramData\Ableton\Live 12 Suite\Program\Ableton Live 12 Suite.exe)
```

If your Live updates have left both `Live 12 Suite` and `.Live 12 Suite_updated` under
`C:\ProgramData\Ableton`, the dotless one is the install you actually run.

The path you pick is remembered exactly as you picked it — if you point at the staging
folder yourself, that is what gets launched, import and all.

If detection fails, or picks a build you do not want:

- **Locate Live** retries detection.
- **Browse…** lets you point at the executable yourself
  (`…\Program\Ableton Live 12 Suite.exe`).

The verified path is remembered. Stem separation needs **Live 12.3 Suite or newer**; the app tells
you if the build you selected is too old, or names an edition that does not have the separator
(Standard, Intro, Lite). That edition check can only refuse what it can identify, and identification
is by the name the install carries rather than by a licence check - on the installs this desk has,
Ableton's own version info reports no edition at all (read 2026-11-16), so the folder and file names
are the signal. An install moved into a folder that does not name its edition is therefore neither
confirmed nor refused: the run starts and Live's own Create menu decides. Live itself is a separate
prerequisite — autostem does not install or modify it.

---

## 3. Choose an output folder

Set **Output folder** once; it is remembered. Everything a batch produces is written there
under one folder per track. Use **Open** to look at it, or **Change…** to move it.

A hidden `.autostem-staging` folder inside the output folder is used while a track is
being verified and published. It is cleaned up automatically, and files only appear in the
final per-track folder once they have been verified.

---

## 4. Run your first batch

1. **Add files**, **Add folder** or drag files/folders onto the window.
   - **Add folder** opens a small menu: *Add folder…* picks the folder, and *Include
     subfolders* controls recursion. Recursion is off by default so a folder never imports
     more than you expect, and the option sits with the action it belongs to.
   - Supported inputs: WAV, AIFF/AIF, MP3, M4A/MP4, FLAC, OGG. Anything else is rejected
     with the reason shown in the row.
2. Choose **Stems**: `All` (all four, the first-launch default), `Drums only`, or `Custom`.
   Custom reveals the individual Vocals / Drums / Bass / Others checkboxes. At least one
   stem is required.
3. Choose **Processing**:
   - **High Speed** (default) — separates the selected stems in a single pass.
   - **High Quality** — separate passes for vocals, drums and bass. Excluding *Others*
     shortens High Quality because the remaining-pass is no longer needed.
   Switching to **Custom** with only some stems ticked shortens High Quality further.
4. Press **Run** — it sits at the right of the command bar and is enabled only once the
   batch can actually start.

If Run is greyed out, the command bar says why, in plain language: *Add a supported file
and choose an output folder.*, *Choose an output folder.*, *No files are ready. Retry the
failed tracks, or add new files.*, *Ableton Live was not found. Open Diagnostics to locate
it.* and so on. The counts beside it come from the queue itself, so two failed rows read
"2 failed · 0 ready" even before any run has happened.

On the first run, Skeer autoSTEM shows the conditions a run needs (a run only touches a Live it
started and closes that Live between tracks, each track takes the screen for a few seconds and hands
it back before the
render, do not click inside the Live window during those seconds, Windows is asked to stay
awake, Live must stay on the monitor it launched on). Accept it and the batch starts. You can
prepare a whole queue with Live closed; Live is only started when you press Run.

While a batch runs the command bar shows the current file, the stage, and progress. A
per-track percentage only appears when the engine gives a reliable one; until then the
indicator is indeterminate on purpose. It is hidden entirely when nothing is running.

When the batch finishes you get a summary. Per-track results are in each row's details
panel (`•••`): **Open results** appears only for completed, verified output, and **Open
partial** only when a failed attempt kept stems that individually passed verification.

---

## 5. Leaving a batch running overnight

Skeer autoSTEM is built for unattended batches:

- **The queue is on disk.** Every job and every state transition is written immediately, so
  a crash, a reboot, or Windows Update closing everything does not lose the batch. Start
  the app again and press Run; finished tracks whose verified outputs are still on disk are
  skipped, and the track that was interrupted becomes retryable.
- **Windows is kept awake.** For the duration of a run Skeer autoSTEM asks Windows not to sleep.
  The request is released when the run ends. Windows lock, screen saver and security
  settings are left entirely under your control — the app never changes them.
- **One track at a time.** Live is started on a purpose-built working project containing
  only that track, so a stale file from an earlier track cannot be mistaken for a new
  result.
- **It stops safely.** Input is stopped and the batch paused when the run is *about to press
  something* and the desktop is locked, or Live has lost the foreground and cannot take it back
  after several attempts, or Live exits, or a dialog appears that is not one of the expected ones
  - each with its reason in the log. A render already in flight is not stopped by any of that: it
  needs no input, so locking the screen or using another window while Live works leaves the track
  running, and the lock or the stolen focus is noticed before the next track's clicks instead. The
  queue is preserved. Fix the condition and press Run to resume.
- **Failure isolation.** A file-specific failure (unsupported or corrupt file, missing
  source, a stem Live did not produce) is logged and skipped so the rest of the batch
  continues. Anything that leaves Live or the destination in an unknown state pauses the
  whole batch instead, because blind recovery is worse than stopping.

Conditions the automation depends on:

| Condition | Why |
| --- | --- |
| Desktop **unlocked** while a track is being set up | Synthetic input needs an interactive desktop, so a locked desktop is detected and the batch pauses rather than typing into the lock screen. A render already running is unaffected: lock it if you like, and press Run again after unlocking. |
| A Live this run started gets saved and closed; a Live it did not, is left alone | A run only touches a Live it launched itself, and that is proved from a record the run wrote at launch - the pid, the process start time, the executable and which data root started it - not from the process name or the window title. The app lists the sessions that are open and asks **once, before the run starts**; if none of them is this run's, the dialog says so and the answer cannot change it: pressing Run does not save, close, raise or type into somebody else's Live. The run stops instead, and the log names the session it stopped on and why (`unowned-session`, `owned-by-another-run`, `unsaved-work`, `inaccessible-identity`, `session-would-not-close`). Close Live yourself and start again is the fix for the first two. The headless companion asks nothing at all and logs what it closed, which is why the same rule has to be code rather than a dialog. For a session this run *does* own, anything still open is saved first - an unsaved set lands in `…\SkeerAutoSTEM\recovered\` under a stamped name; save your own work up front if you would rather pick the name. A run that puts away its own Live never discards an open set: if a session has unsaved changes that cannot be named and written to the recovery folder, the run stops before closing anything, names the session it left open, and only a session proven saved - or one with no unsaved changes - is ever closed or terminated. |
| Live not busy with file analysis | Live accepts the Separate Stems command and drops it while scanning its library. The run presses Live's own analysis-pause control when that scan is in progress, and waits for the status line to go quiet, which on a large library can take minutes. The wait is bounded and the run then continues anyway - what decides whether the command can be taken is Live greying it out or not. |
| Do not use mouse/keyboard over **Live** while it is being **set up** | The few seconds that select the clip, open the Create menu and tick the dialog's boxes are real input, and taking focus away from Live stops it safely but interrupts the track. **The render itself needs no input**: the moment `Separate` is pressed the screen goes back to whatever window had it, and you can work normally - including over Live - until the next track. |
| The app window may move sideways while a clip is being clicked | If the Skeer autoSTEM window is the thing covering the point Live said its clip occupies, the run slides it clear of that point - the cheapest of four edge moves, keeping its size - clicks, and puts it back where it was before the next stage. You will see this happen; it is the alternative the app chose over reporting a clip as missing. Turn it off with `"MoveOurWindowForClicks": false` in `…\SkeerAutoSTEM\ui-profile.json` and the run refuses that click and says so instead. It never moves a window that merely shares our title but belongs to another process. |
| **Live launched on the monitor it starts on** | The window is maximised and coordinates are window-relative, so it survives moving/resizing, but it must stay on that display. |
| Display scaling | Handled: the app is per-monitor DPI aware. |

The run log (`…\SkeerAutoSTEM\logs\run-<timestamp>.log`, also reachable from **Diagnostics**)
records timestamps, job stages, results and failure reasons. Its first line states the clocks once —
`run log opened at 2026-11-21 17:14:33 local (= 2026-11-21 16:14:33 UTC), UTC+01:00` — because the
**file names are local time** and the **lines inside are UTC**: a file called `run-20261121-171433`
opens with a `16:14:33` stamp, and that difference used to be invisible. Read a line in UTC, compare
it with the taskbar only after applying the offset in the header.

Diagnostic screenshots from a failure land in `logs\screenshots\`. A screenshot is only kept if it can
be opened: the app reads back the PNG header and, when it does not match, deletes the file and logs
why (`the window has no rectangle`, `the bytes written were not a PNG`, …) instead of leaving a
witness nobody can open beside a log line that cites it.

---

## 6. Diagnostics and testing without Ableton Live

The **Diagnostics** link in the command bar opens the paths and advanced options: the
detected Live build and its executable path, the run-log path, the per-job working folder,
the application-data folder, the supported input types, and the two advanced switches.

Tick **Use simulated engine (no Ableton Live)** there to exercise the queue, resume,
verification and publishing logic without Live. The header chip changes to
**Simulated engine** and the app never claims otherwise. **Results from the simulated
engine are not Ableton stems** — it exists for testing only.

---

## 7. What a run writes, and what it cleans up

Everything below is stated from the code that writes it (`OutputPublisher`, `BatchRunner`,
`QueueService`/`JsonStore`, `RunLog`, `AppPaths`), not from what a folder is expected to hold.
`R` is `%LOCALAPPDATA%\SkeerAutoSTEM`, redirected by `STEMFORGE_DATA_ROOT` except for
`startup.log`, which begins before that setting can be read.

**Deleted as the run goes.** The staging folder for a job,
`<output>\.autostem-staging\<job-id>`, is removed when publishing succeeds and by a `Cleanup`
call on every path that gives up — copy failure, verification failure, name resolution failure.
The verification-while-publishing variant, `<job-id>-partial`, is pre-cleaned if it is left over
from an earlier attempt and removed in a `finally`, so it goes whether the partial survived or not.
Both `Cleanup` calls swallow their own errors: a staging folder that Windows will not delete is
left there, and the next attempt for that job deletes it before starting again.
`.stemforge-write-test.tmp` — the one-byte probe written into the output folder to prove it is
writable before any stem is — is written and deleted in the same block, so it only stays behind if
the delete itself fails, which is also the case that reports `Output folder is not writable`.
`R\live-runs\<run-id>-<pid>.json` — the provenance record of each Live a run launched, which is what
tells a later run whose session it is — is written at launch and deleted once the process it names is
gone; a run only ever deletes its own entries, and the first prune also deletes the single
`live-launched.json` an older build overwrote each launch. Each record is staged at
`<run-id>-<pid>.json.tmp` and renamed onto the name above, so an interrupted launch can leave one
`.tmp` in that folder: nothing reads it, and the next publication for that launch overwrites it.

**Written and deliberately kept.** The per-track output folder and its `autostem.manifest.json`,
plus any `(partial)`, `(partial 2)`, … result folder the uniquifier had to use. `R\recovered\` holds
the Live sets a takeover saved for you — that is work, not litter. `R\settings.json`,
`R\ui-profile.json` and `R\queue.json` are the product's own state.

**Written, and nothing deletes it.** `R\work\<job-id>` — the throwaway Live project a track is
separated inside — is wiped and rebuilt at the *start* of the job that uses it, so a finished batch
leaves the last job's project on disk; the folder before it was cleared by the next job's start, not
by the run ending. Run logs, `R\logs\run-<stamp>-<guid>.log` (the name is truncated to 30
characters, so the GUID you see is partial), are never rotated or trimmed — a folder of logs grows
one file per launch. So does the screenshot set in `R\logs\screenshots\`, which is named
`<stamp>-<reason>.png` for the reasons `unexpected`, `takeover-refused`, `unexpected-dialog`,
`create-menu`, `separation-stalled`, `separation-silent` and whatever error kind the failure
carried; only a screenshot that could not be read back as a PNG is deleted. A `queue.json` that
would not parse is moved to `queue.json.corrupt-<utc seconds>` and left there for inspection rather
than discarded, and every JSON write passes through a temporary `.<name>.<guid>.tmp` beside the real
file, which is only left behind if that write threw. `R\staging` is declared in `AppPaths` and is
not used by anything.
