using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using StemForge.Core.Audio;
using StemForge.Core.Live;
using StemForge.Core.Live.Projects;
using StemForge.Core.Support;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly string[] DiscardLabels =
    {
        "Don't Save",
        "Don’t Save",
        "Dont Save",
        "Do Not Save",
        "Close without saving",
        "No"
    };

    private static int Main(string[] args)
    {
        try
        {
            var parsed = ParseArguments(args);
            if (parsed.Mode == "parse-only")
            {
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    mode = parsed.Mode,
                    evidenceRoot = parsed.EvidenceRoot,
                    hostInvoked = true,
                    liveAccessPerformed = false
                }));
                return 0;
            }

            return parsed.Mode == "self-test"
                ? RunSelfTest(parsed.EvidenceRoot)
                : RunLive(parsed.EvidenceRoot);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 3;
        }
    }

    private static ProbeArguments ParseArguments(string[] args)
    {
        var modes = new List<string>();
        string? evidenceRoot = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "-ParseOnly": modes.Add("parse-only"); break;
                case "-SelfTest": modes.Add("self-test"); break;
                case "-Live": modes.Add("live"); break;
                case "-EvidenceRoot":
                    if (++i >= args.Length) throw new ArgumentException("-EvidenceRoot requires a path.");
                    evidenceRoot = args[i];
                    break;
                default: throw new ArgumentException($"Unknown argument: {args[i]}");
            }
        }

        if (modes.Count != 1) throw new ArgumentException("Choose exactly one probe mode.");
        return new ProbeArguments(modes[0], evidenceRoot);
    }

    private static int RunSelfTest(string? requestedRoot)
    {
        var evidence = CreateEvidenceContext(requestedRoot);
        WriteNewJson(Path.Combine(evidence.Root, "self-test-environment.json"), new
        {
            evidence.StartedUtc,
            processId = Environment.ProcessId,
            processPath = Environment.ProcessPath,
            dataRoot = evidence.DataRoot,
            stemforgeDataRoot = Environment.GetEnvironmentVariable("STEMFORGE_DATA_ROOT"),
            liveAccessPerformed = false
        });

        var startInfo = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/d /c exit 7",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("cmd.exe did not start.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        var exitCode = process.ExitCode;
        var stdout = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();
        WriteNewJson(Path.Combine(evidence.Root, "exit-code.json"), new
        {
            fileName = startInfo.FileName,
            arguments = startInfo.Arguments,
            useShellExecute = startInfo.UseShellExecute,
            processId = process.Id,
            exitCode,
            stdout,
            stderr,
            capturedUtc = DateTime.UtcNow.ToString("o")
        });

        var screenshots = new List<ScreenshotManifestEntry>();
        screenshots.Add(SaveSelfTestPng(evidence, "self-test-first"));
        screenshots.Add(SaveSelfTestPng(evidence, "self-test-second"));
        var overwriteRefused = false;
        try
        {
            using var refused = new FileStream(
                screenshots[0].Path,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None);
        }
        catch (IOException)
        {
            overwriteRefused = true;
        }

        WriteNewJson(Path.Combine(evidence.Root, "screenshot-manifest.json"), new
        {
            screenshots,
            overwriteRefused,
            naming = "UTC-PID-counter-purpose",
            fileMode = "CreateNew"
        });

        var dimensionsOk = screenshots.All(s => ReadPngDimensions(s.Path) == (2, 2));
        var distinctNames = screenshots[0].Path != screenshots[1].Path;
        var passed = exitCode == 7 && dimensionsOk && distinctNames && overwriteRefused;
        WriteNewJson(Path.Combine(evidence.Root, "self-test-result.json"), new
        {
            passed,
            exitCode,
            expectedExitCode = 7,
            screenshotCount = screenshots.Count,
            distinctNames,
            dimensionsOk,
            overwriteRefused,
            liveAccessPerformed = false,
            finishedUtc = DateTime.UtcNow.ToString("o")
        });
        WriteArtifactLedger(evidence);
        Console.WriteLine($"SELF_TEST_PASSED={passed}");
        Console.WriteLine($"SELF_TEST_EXIT_CODE={exitCode}");
        Console.WriteLine($"EVIDENCE_ROOT={evidence.Root}");
        return passed ? 0 : 3;
    }

    private static int RunLive(string? requestedRoot)
    {
        var evidence = CreateEvidenceContext(requestedRoot);
        var observer = new WindowObserver();
        Process? liveProcess = null;
        LiveRunRecord? ownershipRecord = null;
        ProcessIdentity? identity = null;
        var launchVerified = false;
        var promptLeftOpen = false;
        var cleanupAttempted = false;
        long mainHandle = 0;
        var baselineHandles = new HashSet<long>();
        var scratchDirty = false;
        var exitCode = 3;
        string? outcomeCode = null;
        string? error = null;
        WindowCensus? finalCensus = null;

        try
        {
            var source = SnapshotSource(evidence);
            WriteNewJson(Path.Combine(evidence.Root, "source-snapshot.json"), source);
            var processes = CaptureProcessCensus();
            WriteNewJson(Path.Combine(evidence.Root, "process-census-before.json"), processes);

            if (!source.Complete)
                throw new ProbeRefusalException("source-snapshot-incomplete", "The source snapshot could not be completed.");
            if (!processes.Complete)
                throw new ProbeRefusalException("process-census-incomplete", "The pre-launch process census could not be completed.");
            if (processes.LiveProcesses.Count > 0)
                throw new ProbeRefusalException("live-already-running", "An Ableton Live process was present before launch; no window was touched.");

            var wavPath = CreateScratchWav(evidence);
            var wavInfo = AudioFileReader.ReadInfo(wavPath);
            WriteNewJson(Path.Combine(evidence.Root, "scratch-wav.json"), new
            {
                path = wavPath,
                bytes = new FileInfo(wavPath).Length,
                sha256 = HashFile(wavPath),
                format = wavInfo.Format.ToString(),
                channels = wavInfo.Channels,
                sampleRate = wavInfo.SampleRate,
                bitsPerSample = wavInfo.BitsPerSample,
                sampleFrames = wavInfo.SampleFrames
            });

            var install = LiveLocator.Locate()
                ?? throw new ProbeRefusalException("live-not-found", "Ableton Live was not located.");
            var template = WorkingProjectBuilder.FindBaseTemplate(install)
                ?? throw new ProbeRefusalException("template-not-found", "Live's audio-track template was not found.");
            var workingFolder = AppPaths.WorkFolder("captionless-census");
            var spec = new AudioClipSpec(
                wavPath,
                new FileInfo(wavPath).Length,
                wavInfo.SampleFrames,
                wavInfo.SampleRate,
                "Captionless census scratch");
            var projectPath = WorkingProjectBuilder.CreateProject(workingFolder, template, spec);
            WriteNewJson(Path.Combine(evidence.Root, "scratch-project.json"), new
            {
                install = new { install.ExePath, install.Version, install.Edition },
                templatePath = template,
                workingFolder,
                projectPath,
                projectSha256 = HashFile(projectPath)
            });

            var preLaunchProcesses = CaptureProcessCensus();
            WriteNewJson(Path.Combine(evidence.Root, "process-census-pre-launch.json"), preLaunchProcesses);
            if (!preLaunchProcesses.Complete)
                throw new ProbeRefusalException("pre-launch-process-census-incomplete", "The immediate pre-launch process census could not be completed.");
            if (preLaunchProcesses.LiveProcesses.Count > 0)
                throw new ProbeRefusalException("live-opened-before-launch", "An Ableton Live process appeared before launch; no window was touched.");

            var startInfo = new ProcessStartInfo
            {
                FileName = install.ExePath,
                Arguments = "\"" + projectPath + "\"",
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(install.ExePath)!
            };
            liveProcess = Process.Start(startInfo)
                ?? throw new ProbeRefusalException("live-start-failed", "Ableton Live did not start.");
            ownershipRecord = LiveOwnershipJournal.Record(liveProcess, install.ExePath)
                ?? throw new ProbeRefusalException("ownership-unproven", "Live launched but its ownership record could not be written.");
            identity = ReadIdentity(liveProcess)
                ?? throw new ProbeRefusalException("identity-unproven", "Live's full process identity could not be read.");

            if (identity.Pid != ownershipRecord.ProcessId ||
                identity.StartedUtcTicks != ownershipRecord.StartedUtcTicks ||
                !string.Equals(identity.ExePath, ownershipRecord.ExePath, StringComparison.OrdinalIgnoreCase))
                throw new ProbeRefusalException("identity-mismatch", "The launched process did not match its ownership record.");
            if (LiveOwnershipJournal.Resolve(identity.Pid) != LiveOwnership.ThisRun)
                throw new ProbeRefusalException("ownership-not-this-run", "The launched process did not resolve to ThisRun.");
            launchVerified = true;

            WriteNewJson(Path.Combine(evidence.Root, "ownership.json"), new
            {
                runId = LiveOwnershipJournal.CurrentRunId,
                record = ownershipRecord,
                resolved = LiveOwnershipJournal.Resolve(identity.Pid).ToString(),
                identity,
                dataRoot = AppPaths.Root,
                journalPath = Path.Combine(AppPaths.LiveRunsFolder, $"{ownershipRecord.RunId}-{ownershipRecord.ProcessId}.json")
            });

            RequireOwned(identity);
            scratchDirty = TryDirtyScratchThroughBridge(evidence, identity);
            mainHandle = WaitForMainWindow(evidence, observer, identity);
            if (mainHandle == 0)
                throw new ProbeRefusalException("main-window-not-found", "The owned scratch set did not present a titled main window.");

            var baseline = observer.Observe(identity, includeUia: true);
            WriteCensus(evidence, "baseline", baseline);
            CaptureScreenshots(evidence, baseline, "baseline");
            if (!baseline.Complete || !ContainsMain(baseline, mainHandle))
                throw new ProbeRefusalException("baseline-incomplete", "The pre-close census was incomplete or the owned main window changed.");
            baselineHandles = baseline.Windows.Select(w => w.Handle).ToHashSet();
            finalCensus = baseline;

            RequireOwned(identity);
            var preClose = observer.Observe(identity, includeUia: true);
            WriteCensus(evidence, "pre-close-guard", preClose);
            if (!preClose.Complete || !ContainsMain(preClose, mainHandle))
                throw new ProbeRefusalException("pre-close-identity-changed", "The owned main window changed before WM_CLOSE.");
            var posted = Native.PostMessageW(new IntPtr(mainHandle), Native.WmClose, IntPtr.Zero, IntPtr.Zero);
            WriteNewJson(Path.Combine(evidence.Root, "close-request.json"), new
            {
                handle = mainHandle,
                message = "WM_CLOSE",
                posted,
                identity,
                ownership = LiveOwnershipJournal.Resolve(identity.Pid).ToString(),
                requestedUtc = DateTime.UtcNow.ToString("o")
            });

            finalCensus = observer.Observe(identity, includeUia: true);
            WriteCensus(evidence, "close-000", finalCensus);
            CaptureScreenshots(evidence, finalCensus, "close-000");
            Thread.Sleep(150);
            finalCensus = observer.Observe(identity, includeUia: true);
            WriteCensus(evidence, "close-150", finalCensus);
            CaptureScreenshots(evidence, finalCensus, "close-150");
            Thread.Sleep(350);
            finalCensus = observer.Observe(identity, includeUia: true);
            WriteCensus(evidence, "close-500", finalCensus);
            CaptureScreenshots(evidence, finalCensus, "close-500");

            var targets = FindDiscardTargets(finalCensus, baselineHandles);
            if (targets.Count == 1)
            {
                var invoked = InvokeExactDiscard(evidence, observer, identity, targets[0], "prompt-answer", baselineHandles);
                if (invoked)
                {
                    Thread.Sleep(500);
                    finalCensus = observer.Observe(identity, includeUia: true);
                    WriteCensus(evidence, "close-after-discard", finalCensus);
                    CaptureScreenshots(evidence, finalCensus, "close-after-discard");
                }
            }

            var status = GetIdentityStatus(identity);
            if (status == IdentityStatus.Exited)
            {
                exitCode = 0;
                outcomeCode = "closed";
            }
            else if (HasPotentialPrompt(finalCensus, baselineHandles))
            {
                promptLeftOpen = true;
                exitCode = 2;
                outcomeCode = "unresolved-dialog";
            }
            else
            {
                cleanupAttempted = true;
                RequireOwned(identity);
                var cleanupGuard = observer.Observe(identity, includeUia: true);
                WriteCensus(evidence, "cleanup-close-guard", cleanupGuard);
                if (!cleanupGuard.Complete || !ContainsMain(cleanupGuard, mainHandle))
                    throw new ProbeRefusalException("cleanup-main-changed", "The owned main window changed before cleanup WM_CLOSE.");
                var cleanupPosted = Native.PostMessageW(new IntPtr(mainHandle), Native.WmClose, IntPtr.Zero, IntPtr.Zero);
                WriteNewJson(Path.Combine(evidence.Root, "cleanup-close-request.json"), new
                {
                    handle = mainHandle,
                    message = "WM_CLOSE",
                    posted = cleanupPosted,
                    identity,
                    requestedUtc = DateTime.UtcNow.ToString("o")
                });
                Thread.Sleep(1500);
                finalCensus = observer.Observe(identity, includeUia: true);
                WriteCensus(evidence, "cleanup-final", finalCensus);
                CaptureScreenshots(evidence, finalCensus, "cleanup-final");
                status = GetIdentityStatus(identity);
                if (status == IdentityStatus.Exited)
                {
                    exitCode = 0;
                    outcomeCode = "closed";
                }
                else
                {
                    promptLeftOpen = HasPotentialPrompt(finalCensus, baselineHandles);
                    exitCode = 2;
                    outcomeCode = promptLeftOpen ? "unresolved-dialog" : "session-would-not-close";
                }
            }
        }
        catch (ProbeRefusalException ex)
        {
            exitCode = 2;
            outcomeCode = ex.Code;
            error = ex.Message;
        }
        catch (Exception ex)
        {
            exitCode = 3;
            outcomeCode = "probe-error";
            error = ex.ToString();
        }
        finally
        {
            if (launchVerified && identity is not null && !promptLeftOpen && !cleanupAttempted)
                CleanupOwned(evidence, observer, identity, mainHandle);
        }

        var finalStatus = identity is null ? "not-launched" : GetIdentityStatus(identity).ToString();
        WriteNewJson(Path.Combine(evidence.Root, "live-result.json"), new
        {
            exitCode,
            outcomeCode,
            error,
            scratchDirty,
            promptLeftOpen,
            finalStatus,
            finalCensusComplete = finalCensus?.Complete,
            ownership = ownershipRecord,
            identity,
            finishedUtc = DateTime.UtcNow.ToString("o")
        });
        WriteArtifactLedger(evidence);
        Console.WriteLine($"LIVE_OUTCOME={outcomeCode}");
        Console.WriteLine($"LIVE_EXIT={exitCode}");
        Console.WriteLine($"EVIDENCE_ROOT={evidence.Root}");
        return exitCode;
    }

    private static EvidenceContext CreateEvidenceContext(string? requestedRoot)
    {
        var root = string.IsNullOrWhiteSpace(requestedRoot)
            ? Path.Combine(@"D:\out\autostem-41-evidence", $"{DateTime.UtcNow:yyyyMMddTHHmmssfffffffZ}-pid{Environment.ProcessId}")
            : Path.GetFullPath(requestedRoot);
        Directory.CreateDirectory(root);
        var dataRoot = Path.Combine(root, "data-root");
        Directory.CreateDirectory(dataRoot);
        Environment.SetEnvironmentVariable("STEMFORGE_DATA_ROOT", dataRoot);
        return new EvidenceContext(root, dataRoot, FindRepoRoot(), DateTime.UtcNow.ToString("o"));
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "StemForge.slnx")) || Directory.Exists(Path.Combine(dir.FullName, ".git")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return Directory.GetCurrentDirectory();
    }

    private static ScreenshotManifestEntry SaveSelfTestPng(EvidenceContext evidence, string purpose)
    {
        var bytes = CreateTwoByTwoPng();
        while (true)
        {
            var candidate = NextScreenshotPath(evidence, purpose, Environment.ProcessId);
            try
            {
                using (var stream = new FileStream(candidate.Path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                    stream.Write(bytes, 0, bytes.Length);
                return new ScreenshotManifestEntry(
                    candidate.Path,
                    DateTime.UtcNow.ToString("o"),
                    Environment.ProcessId,
                    candidate.Counter,
                    purpose,
                    2,
                    2,
                    HashFile(candidate.Path),
                    null,
                    null,
                    null);
            }
            catch (IOException) when (File.Exists(candidate.Path))
            {
            }
        }
    }

    private static byte[] CreateTwoByTwoPng()
    {
        byte[] raw =
        {
            0,
            255, 0, 0, 255,
            0, 255, 0, 255,
            0,
            0, 0, 0, 255,
            255, 255, 255, 255
        };
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionMode.Compress, leaveOpen: true))
            zlib.Write(raw, 0, raw.Length);

        using var png = new MemoryStream();
        png.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), 2);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), 2);
        ihdr[8] = 8;
        ihdr[9] = 6;
        WritePngChunk(png, "IHDR", ihdr);
        WritePngChunk(png, "IDAT", compressed.ToArray());
        WritePngChunk(png, "IEND", Array.Empty<byte>());
        return png.ToArray();
    }

    private static void WritePngChunk(Stream stream, string type, byte[] data)
    {
        var length = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        stream.Write(length);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        stream.Write(typeBytes);
        stream.Write(data);
        var crc = Crc32(typeBytes.Concat(data).ToArray());
        var crcBytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        stream.Write(crcBytes);
    }

    private static uint Crc32(byte[] bytes)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }
        return crc ^ 0xFFFFFFFF;
    }

    private static (int Width, int Height) ReadPngDimensions(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 24 || !bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            throw new InvalidDataException("Not a PNG.");
        return (BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4)), BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4)));
    }

    private static SourceSnapshot SnapshotSource(EvidenceContext evidence)
    {
        var commands = new List<CommandEvidence>();
        commands.Add(RunGit(evidence, "head", "rev-parse HEAD", "git-head.txt"));
        commands.Add(RunGit(evidence, "status", "status --short", "git-status.txt"));
        commands.Add(RunGit(evidence, "diff-stat", "diff --stat", "git-diff-stat.txt"));

        var files = Directory.EnumerateFiles(Path.Combine(evidence.RepoRoot, "src"), "*", SearchOption.AllDirectories)
            .Where(p => IsSourceFile(p) && !IsBuildPath(p))
            .Concat(new[]
            {
                Path.Combine(evidence.RepoRoot, "tools", "live-probe", "captionless-dialog-census.ps1"),
                Path.Combine(evidence.RepoRoot, "tools", "live-probe", "CaptionlessDialogCensus", "Program.cs"),
                Path.Combine(evidence.RepoRoot, "tools", "live-probe", "CaptionlessDialogCensus", "CaptionlessDialogCensus.csproj"),
                Path.Combine(evidence.RepoRoot, "AGENTS.md")
            })
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var hashes = files.Select(p => new FileHashEvidence(Path.GetRelativePath(evidence.RepoRoot, p), new FileInfo(p).Length, HashFile(p))).ToArray();
        WriteNewJson(Path.Combine(evidence.Root, "source-hashes.json"), hashes);
        return new SourceSnapshot(commands.All(c => c.ExitCode == 0), commands, hashes.Length, DateTime.UtcNow.ToString("o"));
    }

    private static CommandEvidence RunGit(EvidenceContext evidence, string name, string arguments, string outputName)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            Arguments = arguments,
            WorkingDirectory = evidence.RepoRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("git did not start.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        var exitCode = process.ExitCode;
        var stdout = stdoutTask.GetAwaiter().GetResult();
        var stderr = stderrTask.GetAwaiter().GetResult();
        var stdoutPath = Path.Combine(evidence.Root, outputName);
        var stderrPath = Path.Combine(evidence.Root, outputName + ".stderr.txt");
        WriteNewText(stdoutPath, stdout);
        WriteNewText(stderrPath, stderr);
        return new CommandEvidence(name, "git " + arguments, exitCode, stdoutPath, stderrPath);
    }

    private static bool IsSourceFile(string path) =>
        path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase);

    private static bool IsBuildPath(string path) =>
        path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase) ||
        path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);

    private static ProcessCensus CaptureProcessCensus()
    {
        Process[] processes;
        try
        {
            processes = Process.GetProcesses();
        }
        catch (Exception ex)
        {
            return new ProcessCensus(false, Array.Empty<ProcessCensusEntry>(), ex.Message, DateTime.UtcNow.ToString("o"));
        }

        var complete = true;
        string? error = null;
        var live = new List<ProcessCensusEntry>();
        foreach (var process in processes)
        {
            using (process)
            {
                string? name = null;
                try
                {
                    name = process.ProcessName;
                }
                catch (Exception ex)
                {
                    complete = false;
                    error ??= ex.Message;
                    continue;
                }

                if (!name.StartsWith("Ableton Live", StringComparison.OrdinalIgnoreCase)) continue;
                var identity = TryReadIdentity(process, out var identityError);
                live.Add(new ProcessCensusEntry(process.Id, name, identity, identityError));
            }
        }
        return new ProcessCensus(complete, live, error, DateTime.UtcNow.ToString("o"));
    }

    private static string CreateScratchWav(EvidenceContext evidence)
    {
        const int sampleRate = 44100;
        const int channels = 1;
        const int bitsPerSample = 16;
        const int seconds = 1;
        var dataSize = sampleRate * channels * (bitsPerSample / 8) * seconds;
        var path = Path.Combine(evidence.DataRoot, "scratch", "captionless-census.wav");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataSize);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * channels * (bitsPerSample / 8));
        writer.Write((short)(channels * (bitsPerSample / 8)));
        writer.Write((short)bitsPerSample);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataSize);
        writer.Write(new byte[dataSize]);
        writer.Flush();
        return path;
    }

    private static long WaitForMainWindow(EvidenceContext evidence, WindowObserver observer, ProcessIdentity identity)
    {
        var deadline = DateTime.UtcNow.AddMinutes(3);
        WindowCensus? last = null;
        while (DateTime.UtcNow < deadline)
        {
            RequireOwned(identity);
            last = observer.Observe(identity, includeUia: false);
            var main = PickMain(last);
            if (main is not null && main.Title?.Contains(WorkingProjectBuilder.WorkingProjectName, StringComparison.OrdinalIgnoreCase) == true)
                return main.Handle;
            if (GetIdentityStatus(identity) != IdentityStatus.AliveAndExpected)
                break;
            Thread.Sleep(500);
        }

        WriteNewJson(Path.Combine(evidence.Root, "wait-for-main.json"), new
        {
            timedOutUtc = DateTime.UtcNow.ToString("o"),
            status = GetIdentityStatus(identity).ToString(),
            lastCensus = last
        });
        return 0;
    }

    private static WindowObservation? PickMain(WindowCensus census)
    {
        if (!census.Complete || census.Windows.Any(w => w.Pid != census.ExpectedIdentity.Pid || w.StartTicks != census.ExpectedIdentity.StartedUtcTicks)) return null;
        var candidates = census.Windows
            .Where(w => w.Visible == true && w.IsTopLevel == true && !string.IsNullOrWhiteSpace(w.Title))
            .OrderByDescending(w => w.Title!.Length)
            .ToArray();
        if (candidates.Length == 0) return null;
        var longest = candidates[0].Title!.Length;
        var best = candidates.Where(w => w.Title!.Length == longest).ToArray();
        return best.Length == 1 ? best[0] : null;
    }

    private static bool ContainsMain(WindowCensus census, long handle) =>
        census.Windows.Any(w => w.Handle == handle && w.Visible == true && w.IsTopLevel == true && !string.IsNullOrWhiteSpace(w.Title));

    private static void RequireOwned(ProcessIdentity identity)
    {
        var status = GetIdentityStatus(identity);
        if (status != IdentityStatus.AliveAndExpected)
            throw new ProbeRefusalException("identity-not-alive", $"The owned Live identity is {status}.");
        if (LiveOwnershipJournal.Resolve(identity.Pid) != LiveOwnership.ThisRun)
            throw new ProbeRefusalException("ownership-not-this-run", "The Live process no longer resolves to ThisRun.");
    }

    private static bool TryDirtyScratchThroughBridge(EvidenceContext evidence, ProcessIdentity identity)
    {
        var statusPath = Path.Combine(evidence.Root, "bridge-status.json");
        var protocolProven = false;
        var writeAttempted = false;
        try
        {
            var listeners = GetPortListeners(9877);
            WriteNewJson(Path.Combine(evidence.Root, "bridge-listener.json"), new
            {
                port = 9877,
                expectedPid = identity.Pid,
                listeners,
                verified = listeners.Count == 1 && listeners[0].Pid == identity.Pid,
                observedUtc = DateTime.UtcNow.ToString("o")
            });
            if (listeners.Count != 1 || listeners[0].Pid != identity.Pid)
            {
                WriteNewJson(statusPath, new { protocolProven = false, writeAttempted = false, scratchDirty = false, reason = "listener-not-owned" });
                return false;
            }

            RequireOwned(identity);
            var scriptRaw = SendBridgeCommand(evidence, "get-script-info", "{\"type\":\"get_script_info\",\"params\":{}}");
            if (!TryParseBridgeSuccess(scriptRaw, out var scriptResult) ||
                !scriptResult.TryGetProperty("protocol_version", out _))
            {
                WriteNewJson(statusPath, new { protocolProven = false, writeAttempted = false, scratchDirty = false, reason = "script-info-unparseable" });
                return false;
            }

            var beforeRaw = SendBridgeCommand(evidence, "get-session-info-before", "{\"type\":\"get_session_info\",\"params\":{}}");
            if (!TryParseBridgeSuccess(beforeRaw, out var beforeResult) ||
                !beforeResult.TryGetProperty("track_count", out var beforeCountElement) ||
                !beforeCountElement.TryGetInt32(out var beforeCount))
            {
                WriteNewJson(statusPath, new { protocolProven = false, writeAttempted = false, scratchDirty = false, reason = "session-info-unparseable" });
                return false;
            }

            RequireOwned(identity);
            var beforeWriteListeners = GetPortListeners(9877);
            WriteNewJson(Path.Combine(evidence.Root, "bridge-listener-before-write.json"), new
            {
                port = 9877,
                expectedPid = identity.Pid,
                listeners = beforeWriteListeners,
                verified = beforeWriteListeners.Count == 1 && beforeWriteListeners[0].Pid == identity.Pid,
                observedUtc = DateTime.UtcNow.ToString("o")
            });
            if (beforeWriteListeners.Count != 1 || beforeWriteListeners[0].Pid != identity.Pid)
            {
                WriteNewJson(statusPath, new { protocolProven = true, writeAttempted = false, scratchDirty = false, reason = "listener-changed-before-write" });
                return false;
            }

            protocolProven = true;
            writeAttempted = true;
            var createRaw = SendBridgeCommand(evidence, "create-audio-track", "{\"type\":\"create_audio_track\",\"params\":{\"index\":-1}}");
            if (!TryParseBridgeSuccess(createRaw, out _))
            {
                WriteNewJson(statusPath, new { protocolProven = true, writeAttempted = true, scratchDirty = false, beforeTrackCount = beforeCount, reason = "create-response-unparseable" });
                return false;
            }

            var afterRaw = SendBridgeCommand(evidence, "get-session-info-after", "{\"type\":\"get_session_info\",\"params\":{}}");
            var afterOk = TryParseBridgeSuccess(afterRaw, out var afterResult);
            int? afterCount = null;
            if (afterOk)
            {
                var parsedAfterCount = 0;
                afterOk = afterResult.TryGetProperty("track_count", out var afterCountElement) &&
                    afterCountElement.TryGetInt32(out parsedAfterCount);
                if (afterOk) afterCount = parsedAfterCount;
            }
            var dirty = afterOk && afterCount == beforeCount + 1;
            WriteNewJson(statusPath, new
            {
                protocolProven = true,
                writeAttempted = true,
                scratchDirty = dirty,
                beforeTrackCount = beforeCount,
                afterTrackCount = afterCount,
                reason = dirty ? "track-count-increased" : "track-count-not-proven"
            });
            return dirty;
        }
        catch (Exception ex)
        {
            WriteNewJson(statusPath, new { protocolProven, writeAttempted, scratchDirty = false, reason = ex.Message });
            return false;
        }
    }

    private static string SendBridgeCommand(EvidenceContext evidence, string name, string json)
    {
        var requestPath = Path.Combine(evidence.Root, $"bridge-request-{name}.json");
        var replyPath = Path.Combine(evidence.Root, $"bridge-reply-{name}.json");
        WriteNewText(requestPath, json + "\n");
        using var client = new TcpClient();
        var connect = client.ConnectAsync("127.0.0.1", 9877);
        if (!connect.Wait(TimeSpan.FromSeconds(4))) throw new TimeoutException("Bridge connect timed out.");
        var stream = client.GetStream();
        stream.ReadTimeout = 4000;
        stream.WriteTimeout = 2000;
        var request = Encoding.UTF8.GetBytes(json + "\n");
        stream.Write(request, 0, request.Length);
        stream.Flush();

        using var buffer = new MemoryStream();
        while (buffer.Length < 1024 * 1024)
        {
            var value = stream.ReadByte();
            if (value < 0) throw new EndOfStreamException("Bridge closed before a complete JSON reply.");
            buffer.WriteByte((byte)value);
            var bytes = buffer.ToArray();
            try
            {
                using var parsed = JsonDocument.Parse(bytes);
                var raw = Encoding.UTF8.GetString(bytes);
                WriteNewText(replyPath, raw);
                return raw;
            }
            catch (JsonException)
            {
            }
        }
        throw new InvalidDataException("Bridge reply exceeded the parsing bound.");
    }

    private static bool TryParseBridgeSuccess(string raw, out JsonElement result)
    {
        result = default;
        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("status", out var status) ||
                status.GetString() != "success" ||
                !document.RootElement.TryGetProperty("result", out var resultElement) ||
                resultElement.ValueKind != JsonValueKind.Object)
            {
                result = default;
                return false;
            }
            result = resultElement.Clone();
            return true;
        }
        catch (JsonException)
        {
            result = default;
            return false;
        }
    }

    private static IReadOnlyList<ListenerEvidence> GetPortListeners(int port)
    {
        var size = 0;
        var first = Native.GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, Native.TcpTableOwnerPidListener);
        if (first != 0 && first != 122) throw new Win32Exception(first);
        if (size <= 0) return Array.Empty<ListenerEvidence>();
        var table = Marshal.AllocHGlobal(size);
        try
        {
            var result = Native.GetExtendedTcpTable(table, ref size, false, 2, Native.TcpTableOwnerPidListener);
            if (result != 0) throw new Win32Exception(result);
            var count = Marshal.ReadInt32(table);
            var rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
            var rows = new List<ListenerEvidence>();
            for (var i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(table + 4 + (i * rowSize));
                var localPort = BinaryPrimitives.ReverseEndianness((ushort)row.LocalPort);
                if (row.State != 2 || localPort != port) continue;
                var address = new IPAddress(BitConverter.GetBytes(row.LocalAddr));
                rows.Add(new ListenerEvidence((int)row.OwningPid, address.ToString(), localPort, row.State));
            }
            return rows;
        }
        finally
        {
            Marshal.FreeHGlobal(table);
        }
    }

    private static void WriteCensus(EvidenceContext evidence, string phase, WindowCensus census)
    {
        WriteNewJson(Path.Combine(evidence.Root, $"census-{phase}.json"), census);
        var lines = new List<string>
        {
            "handle|pid|startTicks|class|titleLength|title|visible|enabled|owner|ownerPid|topLevel|style|exStyle|foreground|generation|uiaRootAvailable|windowPatternAvailable|isModal|treeReadable|treeTruncated|elementCount|readError"
        };
        foreach (var window in census.Windows)
        {
            lines.Add(string.Join("|",
                window.Handle.ToString("X"),
                window.Pid,
                window.StartTicks,
                EscapePipe(window.ClassName),
                window.TitleLength?.ToString() ?? "",
                EscapePipe(window.Title),
                window.Visible?.ToString() ?? "",
                window.Enabled?.ToString() ?? "",
                window.Owner?.ToString("X") ?? "",
                window.OwnerPid?.ToString() ?? "",
                window.IsTopLevel?.ToString() ?? "",
                window.Style?.ToString() ?? "",
                window.ExStyle?.ToString() ?? "",
                window.IsForeground?.ToString() ?? "",
                window.Generation,
                window.Uia.RootAvailable,
                window.Uia.WindowPatternAvailable,
                window.Uia.IsModal?.ToString() ?? "",
                window.Uia.TreeReadable,
                window.Uia.TreeTruncated,
                window.Uia.ElementCount,
                EscapePipe(window.ReadError)));
        }
        WriteNewText(Path.Combine(evidence.Root, $"census-{phase}.txt"), string.Join(Environment.NewLine, lines) + Environment.NewLine);
    }

    private static string EscapePipe(string? value) =>
        value?.Replace("\\", "\\\\").Replace("|", "\\|").Replace("\r", "\\r").Replace("\n", "\\n") ?? string.Empty;

    private static IReadOnlyList<DiscardTarget> FindDiscardTargets(WindowCensus census, IReadOnlySet<long> baselineHandles)
    {
        var targets = new List<DiscardTarget>();
        foreach (var window in census.Windows)
        {
            if (window.Visible != true) continue;
            if (baselineHandles.Contains(window.Handle) && window.Uia.IsModal != true && window.ClassName != "#32770") continue;
            foreach (var control in window.Uia.Controls)
            {
                if (control.ControlType?.EndsWith(".Button", StringComparison.Ordinal) != true) continue;
                if (control.Name is null || !DiscardLabels.Contains(control.Name, StringComparer.Ordinal)) continue;
                if (control.IsEnabled != true || control.SupportsInvokePattern != true || string.IsNullOrEmpty(control.RuntimeId)) continue;
                targets.Add(new DiscardTarget(window, control));
            }
        }
        return targets;
    }

    private static bool HasPotentialPrompt(WindowCensus census, IReadOnlySet<long> baselineHandles) =>
        census.Windows.Any(w => w.Visible == true &&
            (!baselineHandles.Contains(w.Handle) || w.Uia.IsModal == true || w.ClassName == "#32770"));

    private static bool InvokeExactDiscard(
        EvidenceContext evidence,
        WindowObserver observer,
        ProcessIdentity identity,
        DiscardTarget target,
        string artifactName,
        IReadOnlySet<long> baselineHandles)
    {
        var answerPath = Path.Combine(evidence.Root, artifactName + ".json");
        try
        {
            RequireOwned(identity);
            var guard = observer.Observe(identity, includeUia: true);
            WriteCensus(evidence, artifactName + "-guard", guard);
            var current = FindDiscardTargets(guard, baselineHandles);
            if (current.Count != 1 ||
                current[0].Window.Handle != target.Window.Handle ||
                current[0].Control.RuntimeId != target.Control.RuntimeId ||
                current[0].Control.Name != target.Control.Name)
            {
                WriteNewJson(answerPath, new { invoked = false, reason = "exact-control-not-stable", target = target });
                return false;
            }

            var root = AutomationElement.FromHandle(new IntPtr(target.Window.Handle));
            var element = root is null ? null : FindElementByRuntimeId(root, target.Control.RuntimeId);
            if (element is null || element.Current.Name != target.Control.Name || !element.Current.IsEnabled)
            {
                WriteNewJson(answerPath, new { invoked = false, reason = "control-stale", target = target });
                return false;
            }
            ((InvokePattern)element.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            WriteNewJson(answerPath, new { invoked = true, label = target.Control.Name, target = target, invokedUtc = DateTime.UtcNow.ToString("o") });
            return true;
        }
        catch (Exception ex)
        {
            WriteNewJson(answerPath, new { invoked = false, reason = ex.Message, target = target });
            return false;
        }
    }

    private static AutomationElement? FindElementByRuntimeId(AutomationElement root, string runtimeId)
    {
        var all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
        for (var i = 0; i < all.Count; i++)
        {
            var element = all[i];
            if (string.Join("-", element.GetRuntimeId()) == runtimeId) return element;
        }
        return null;
    }

    private static void CaptureScreenshots(EvidenceContext evidence, WindowCensus census, string purpose)
    {
        var entries = new List<ScreenshotManifestEntry>();
        var failures = new List<object>();
        foreach (var window in census.Windows.Where(w => w.Visible == true))
        {
            try
            {
                if (!Native.GetWindowRect(new IntPtr(window.Handle), out var rect) || rect.Width <= 0 || rect.Height <= 0)
                    throw new InvalidOperationException("The owned window has no capturable rectangle.");
                using var bitmap = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
                using var graphics = Graphics.FromImage(bitmap);
                graphics.CopyFromScreen(rect.Left, rect.Top, 0, 0, new Size(rect.Width, rect.Height), CopyPixelOperation.SourceCopy);
                entries.Add(SaveBitmapCreateNew(evidence, bitmap, purpose, window));
            }
            catch (Exception ex)
            {
                failures.Add(new { handle = window.Handle, error = ex.Message });
            }
        }
        if (entries.Count == 0)
            failures.Add(new { handle = (long?)null, error = "No visible owned window was available to capture." });
        WriteNewJson(Path.Combine(evidence.Root, $"screenshots-{purpose}.json"), new
        {
            purpose,
            entries,
            failures,
            naming = "UTC-PID-counter-purpose",
            fileMode = "CreateNew"
        });
    }

    private static ScreenshotManifestEntry SaveBitmapCreateNew(EvidenceContext evidence, Bitmap bitmap, string purpose, WindowObservation window)
    {
        while (true)
        {
            var candidate = NextScreenshotPath(evidence, purpose, window.Pid);
            try
            {
                using (var stream = new FileStream(candidate.Path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                    bitmap.Save(stream, ImageFormat.Png);
                return new ScreenshotManifestEntry(
                    candidate.Path,
                    DateTime.UtcNow.ToString("o"),
                    window.Pid,
                    candidate.Counter,
                    purpose,
                    bitmap.Width,
                    bitmap.Height,
                    HashFile(candidate.Path),
                    window.Handle.ToString("X"),
                    window.ClassName,
                    window.Title);
            }
            catch (IOException) when (File.Exists(candidate.Path))
            {
            }
        }
    }

    private static ScreenshotPath NextScreenshotPath(EvidenceContext evidence, string purpose, int pid)
    {
        Directory.CreateDirectory(Path.Combine(evidence.Root, "screenshots"));
        while (true)
        {
            evidence.ScreenshotCounter++;
            var stamp = DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffffffZ");
            var safePurpose = new string(purpose.Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray());
            var path = Path.Combine(evidence.Root, "screenshots", $"{stamp}-pid{pid}-c{evidence.ScreenshotCounter:000}-{safePurpose}.png");
            if (!File.Exists(path)) return new ScreenshotPath(path, evidence.ScreenshotCounter);
        }
    }

    private static void CleanupOwned(EvidenceContext evidence, WindowObserver observer, ProcessIdentity identity, long expectedMain)
    {
        try
        {
            var status = GetIdentityStatus(identity);
            if (status == IdentityStatus.Exited)
            {
                WriteNewJson(Path.Combine(evidence.Root, "cleanup.json"), new { attempted = false, status = status.ToString() });
                return;
            }
            if (status != IdentityStatus.AliveAndExpected || LiveOwnershipJournal.Resolve(identity.Pid) != LiveOwnership.ThisRun)
            {
                WriteNewJson(Path.Combine(evidence.Root, "cleanup.json"), new { attempted = false, status = status.ToString(), ownership = LiveOwnershipJournal.Resolve(identity.Pid).ToString() });
                return;
            }

            var census = observer.Observe(identity, includeUia: true);
            WriteCensus(evidence, "cleanup-before", census);
            var main = census.Windows.FirstOrDefault(w => w.Handle == expectedMain && w.Visible == true) ?? PickMain(census);
            if (!census.Complete || main is null)
            {
                WriteNewJson(Path.Combine(evidence.Root, "cleanup.json"), new { attempted = false, status = status.ToString(), reason = "no-complete-owned-main" });
                return;
            }

            var posted = Native.PostMessageW(new IntPtr(main.Handle), Native.WmClose, IntPtr.Zero, IntPtr.Zero);
            Thread.Sleep(500);
            var afterClose = observer.Observe(identity, includeUia: true);
            WriteCensus(evidence, "cleanup-after-close", afterClose);
            CaptureScreenshots(evidence, afterClose, "cleanup-after-close");
            var targets = FindDiscardTargets(afterClose, new HashSet<long>());
            var invoked = targets.Count == 1 && InvokeExactDiscard(evidence, observer, identity, targets[0], "cleanup-prompt-answer", new HashSet<long>());
            if (invoked) Thread.Sleep(1000);
            var finalStatus = GetIdentityStatus(identity);
            WriteNewJson(Path.Combine(evidence.Root, "cleanup.json"), new
            {
                attempted = true,
                handle = main.Handle,
                posted,
                exactDiscardInvoked = invoked,
                unresolvedPromptLeftOpen = finalStatus != IdentityStatus.Exited && HasPotentialPrompt(afterClose, new HashSet<long>()),
                finalStatus = finalStatus.ToString()
            });
        }
        catch (Exception ex)
        {
            WriteNewJson(Path.Combine(evidence.Root, "cleanup.json"), new { attempted = true, error = ex.Message });
        }
    }

    private static ProcessIdentity? ReadIdentity(Process process) => TryReadIdentity(process, out _);

    private static ProcessIdentity? TryReadIdentity(Process process, out string? error)
    {
        error = null;
        try
        {
            if (process.HasExited) throw new InvalidOperationException("Process has exited.");
            var exePath = process.MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(exePath)) throw new InvalidOperationException("Executable path is unavailable.");
            return new ProcessIdentity(process.Id, process.StartTime.ToUniversalTime().Ticks, Path.GetFullPath(exePath));
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    private static bool SameIdentity(ProcessIdentity left, ProcessIdentity right) =>
        left.Pid == right.Pid &&
        left.StartedUtcTicks == right.StartedUtcTicks &&
        string.Equals(left.ExePath, right.ExePath, StringComparison.OrdinalIgnoreCase);

    private static IdentityStatus GetIdentityStatus(ProcessIdentity expected)
    {
        try
        {
            using var process = Process.GetProcessById(expected.Pid);
            if (process.HasExited) return IdentityStatus.Exited;
            var actual = ReadIdentity(process);
            return actual is not null && SameIdentity(expected, actual)
                ? IdentityStatus.AliveAndExpected
                : IdentityStatus.IdentityMismatch;
        }
        catch (ArgumentException)
        {
            return IdentityStatus.Exited;
        }
        catch (InvalidOperationException)
        {
            return IdentityStatus.Exited;
        }
        catch (Exception)
        {
            return IdentityStatus.Unreadable;
        }
    }

    private static void WriteArtifactLedger(EvidenceContext evidence)
    {
        var ledgerPath = Path.Combine(evidence.Root, "host-artifact-hashes.json");
        var files = Directory.EnumerateFiles(evidence.Root, "*", SearchOption.AllDirectories)
            .Where(p => !string.Equals(p, ledgerPath, StringComparison.OrdinalIgnoreCase))
            .Concat(HarnessPaths(evidence))
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var rows = files.Select(p => new FileHashEvidence(p, new FileInfo(p).Length, HashFile(p))).ToArray();
        WriteNewJson(ledgerPath, rows);
        Console.WriteLine($"ARTIFACT_HASHES={ledgerPath}");
        Console.WriteLine($"ARTIFACT_HASHES_SHA256={HashFile(ledgerPath)}");
    }

    private static IEnumerable<string> HarnessPaths(EvidenceContext evidence)
    {
        yield return Path.Combine(evidence.RepoRoot, "tools", "live-probe", "captionless-dialog-census.ps1");
        yield return Path.Combine(evidence.RepoRoot, "tools", "live-probe", "CaptionlessDialogCensus", "Program.cs");
        yield return Path.Combine(evidence.RepoRoot, "tools", "live-probe", "CaptionlessDialogCensus", "CaptionlessDialogCensus.csproj");
        yield return Environment.ProcessPath ?? string.Empty;
        yield return Path.Combine(AppContext.BaseDirectory, "StemForge.Core.dll");
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void WriteNewJson(string path, object value) =>
        WriteNewText(path, JsonSerializer.Serialize(value, JsonOptions) + Environment.NewLine);

    private static void WriteNewText(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(text);
    }

    private sealed record ProbeArguments(string Mode, string? EvidenceRoot);
    private sealed record ScreenshotPath(string Path, int Counter);
    private sealed record FileHashEvidence(string Path, long Bytes, string Sha256);
    private sealed record CommandEvidence(string Name, string Command, int ExitCode, string StdoutPath, string StderrPath);
    private sealed record SourceSnapshot(bool Complete, IReadOnlyList<CommandEvidence> Commands, int SourceFileCount, string CapturedUtc);
    private sealed record ProcessCensusEntry(int Pid, string Name, ProcessIdentity? Identity, string? Error);
    private sealed record ProcessCensus(bool Complete, IReadOnlyList<ProcessCensusEntry> LiveProcesses, string? Error, string CapturedUtc);
    private sealed record ProcessIdentity(int Pid, long StartedUtcTicks, string ExePath);
    private sealed record ListenerEvidence(int Pid, string LocalAddress, int LocalPort, uint State);
    private sealed record ScreenshotManifestEntry(
        string Path,
        string TimestampUtc,
        int Pid,
        int Counter,
        string Purpose,
        int Width,
        int Height,
        string Sha256,
        string? WindowHandle,
        string? WindowClass,
        string? WindowTitle);
    private sealed record UiaControlEvidence(
        string? ControlType,
        string? Name,
        string? AutomationId,
        bool? IsEnabled,
        bool? SupportsValuePattern,
        bool? SupportsInvokePattern,
        bool? IsReadOnly,
        string RuntimeId,
        int? NativeWindowHandle);
    private sealed record UiaDialogEvidence(
        bool ReadAttempted,
        bool RootAvailable,
        UiaControlEvidence? RootControl,
        bool WindowPatternAvailable,
        bool? IsModal,
        bool TreeReadable,
        bool TreeTruncated,
        int ElementCount,
        int PersistedControlCount,
        IReadOnlyList<UiaControlEvidence> Controls,
        string? Error);
    private sealed record WindowObservation(
        long Handle,
        int Pid,
        long StartTicks,
        string? ClassName,
        int? TitleLength,
        string? Title,
        bool? Visible,
        bool? Enabled,
        long? Owner,
        int? OwnerPid,
        bool? IsTopLevel,
        int? Style,
        int? ExStyle,
        bool? IsForeground,
        int Generation,
        UiaDialogEvidence Uia,
        string? ReadError);
    private sealed record WindowCensus(
        ProcessIdentity ExpectedIdentity,
        bool Complete,
        IReadOnlyList<WindowObservation> Windows,
        string? Error,
        string ObservedUtc);
    private sealed record DiscardTarget(WindowObservation Window, UiaControlEvidence Control);

    private enum IdentityStatus
    {
        AliveAndExpected,
        Exited,
        IdentityMismatch,
        Unreadable
    }

    private sealed class EvidenceContext
    {
        public EvidenceContext(string root, string dataRoot, string repoRoot, string startedUtc)
        {
            Root = root;
            DataRoot = dataRoot;
            RepoRoot = repoRoot;
            StartedUtc = startedUtc;
        }

        public string Root { get; }
        public string DataRoot { get; }
        public string RepoRoot { get; }
        public string StartedUtc { get; }
        public int ScreenshotCounter { get; set; }
    }

    private sealed class ProbeRefusalException : Exception
    {
        public ProbeRefusalException(string code, string message) : base(message) => Code = code;
        public string Code { get; }
    }

    private sealed class WindowObserver
    {
        private readonly Dictionary<long, (int Generation, string ClassName)> _known = new();
        private int _nextGeneration;

        public WindowCensus Observe(ProcessIdentity identity, bool includeUia)
        {
            var status = GetIdentityStatus(identity);
            if (status == IdentityStatus.Exited)
                return new WindowCensus(identity, true, Array.Empty<WindowObservation>(), "expected-process-exited", DateTime.UtcNow.ToString("o"));
            if (status != IdentityStatus.AliveAndExpected)
                return new WindowCensus(identity, false, Array.Empty<WindowObservation>(), $"identity-{status}", DateTime.UtcNow.ToString("o"));
            if (LiveOwnershipJournal.Resolve(identity.Pid) != LiveOwnership.ThisRun)
                return new WindowCensus(identity, false, Array.Empty<WindowObservation>(), "ownership-not-this-run", DateTime.UtcNow.ToString("o"));

            using var process = Process.GetProcessById(identity.Pid);
            var handles = new List<long>();
            var complete = true;
            string? error = null;
            var enumOk = Native.EnumWindows((handle, _) =>
            {
                Native.GetWindowThreadProcessId(handle, out var pid);
                if (pid == (uint)identity.Pid) handles.Add(handle.ToInt64());
                return true;
            }, IntPtr.Zero);
            if (!enumOk)
            {
                complete = false;
                error = "EnumWindows returned false.";
            }

            var current = handles.ToHashSet();
            foreach (var stale in _known.Keys.Where(h => !current.Contains(h)).ToArray())
                _known.Remove(stale);

            var windows = new List<WindowObservation>();
            foreach (var handle in handles)
            {
                var window = ReadWindow(process, identity, handle, includeUia);
                if (window.ReadError is not null) complete = false;
                if (window.ClassName is not null)
                {
                    if (!_known.TryGetValue(handle, out var prior) || !string.Equals(prior.ClassName, window.ClassName, StringComparison.Ordinal))
                    {
                        prior = (++_nextGeneration, window.ClassName);
                        _known[handle] = prior;
                    }
                    windows.Add(window with { Generation = prior.Generation });
                }
                else
                {
                    windows.Add(window with { Generation = 0 });
                }
            }

            var after = ReadIdentity(process);
            if (after is null || !SameIdentity(identity, after))
            {
                complete = false;
                error = string.IsNullOrEmpty(error) ? "Process identity changed during census." : error + " Process identity changed during census.";
            }
            return new WindowCensus(identity, complete, windows, error, DateTime.UtcNow.ToString("o"));
        }

        private static WindowObservation ReadWindow(Process process, ProcessIdentity identity, long handleValue, bool includeUia)
        {
            var handle = new IntPtr(handleValue);
            string? className = null;
            string? title = null;
            int? titleLength = null;
            bool? visible = null;
            bool? enabled = null;
            long? owner = null;
            int? ownerPid = null;
            bool? isTopLevel = null;
            int? style = null;
            int? exStyle = null;
            bool? isForeground = null;
            string? readError = null;
            UiaDialogEvidence uia = EmptyUia(includeUia);

            try
            {
                if (!Native.IsWindow(handle)) throw new InvalidOperationException("Window vanished before read.");
                Native.GetWindowThreadProcessId(handle, out var beforePid);
                if (beforePid != (uint)identity.Pid) throw new InvalidOperationException("Window PID changed before read.");

                var classBuffer = new StringBuilder(256);
                if (Native.GetClassNameW(handle, classBuffer, classBuffer.Capacity) <= 0)
                    throw new InvalidOperationException("Window class was unreadable.");
                className = classBuffer.ToString();
                var length = Native.GetWindowTextLengthW(handle);
                if (length < 0) throw new InvalidOperationException("Window title length was unreadable.");
                var titleBuffer = new StringBuilder(length + 2);
                Native.GetWindowTextW(handle, titleBuffer, titleBuffer.Capacity);
                title = titleBuffer.ToString();
                titleLength = title.Length;
                visible = Native.IsWindowVisible(handle);
                enabled = Native.IsWindowEnabled(handle);
                var ownerHandle = Native.GetWindow(handle, Native.GwOwner);
                owner = ownerHandle == IntPtr.Zero ? 0 : ownerHandle.ToInt64();
                if (ownerHandle != IntPtr.Zero)
                {
                    Native.GetWindowThreadProcessId(ownerHandle, out var pid);
                    if (pid == 0) throw new InvalidOperationException("Owner PID was unreadable.");
                    ownerPid = (int)pid;
                }
                var root = Native.GetAncestor(handle, Native.GaRoot);
                if (root == IntPtr.Zero) throw new InvalidOperationException("Top-level ancestry was unreadable.");
                isTopLevel = root == handle;
                style = Native.GetWindowLong(handle, Native.GwlStyle);
                exStyle = Native.GetWindowLong(handle, Native.GwlExStyle);
                isForeground = Native.GetForegroundWindow() == handle;
                if (includeUia) uia = ReadUia(handle);

                if (!Native.IsWindow(handle)) throw new InvalidOperationException("Window vanished after read.");
                Native.GetWindowThreadProcessId(handle, out var afterPid);
                if (afterPid != (uint)identity.Pid) throw new InvalidOperationException("Window PID changed after read.");
                if (process.HasExited) throw new InvalidOperationException("Process exited during window read.");
            }
            catch (Exception ex)
            {
                readError = ex.Message;
                if (includeUia && !uia.ReadAttempted) uia = EmptyUia(true) with { Error = ex.Message };
            }

            return new WindowObservation(
                handleValue,
                identity.Pid,
                identity.StartedUtcTicks,
                className,
                titleLength,
                title,
                visible,
                enabled,
                owner,
                ownerPid,
                isTopLevel,
                style,
                exStyle,
                isForeground,
                0,
                uia,
                readError);
        }

        private static UiaDialogEvidence EmptyUia(bool attempted) =>
            new(attempted, false, null, false, null, false, false, 0, 0, Array.Empty<UiaControlEvidence>(), null);

        private static UiaDialogEvidence ReadUia(IntPtr handle)
        {
            AutomationElement? root = null;
            try
            {
                root = AutomationElement.FromHandle(handle);
            }
            catch (Exception ex)
            {
                return EmptyUia(true) with { Error = ex.Message };
            }
            if (root is null) return EmptyUia(true) with { Error = "UIA root unavailable." };

            UiaControlEvidence? rootControl = null;
            var windowPatternAvailable = false;
            bool? isModal = null;
            string? error = null;
            try { rootControl = ReadControl(root); } catch (Exception ex) { error = ex.Message; }
            try
            {
                var patternObject = root.GetCurrentPattern(WindowPattern.Pattern);
                windowPatternAvailable = patternObject is WindowPattern;
                if (patternObject is WindowPattern windowPattern) isModal = windowPattern.Current.IsModal;
            }
            catch (Exception ex)
            {
                error ??= ex.Message;
            }

            AutomationElementCollection? all = null;
            try { all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition); }
            catch (Exception ex)
            {
                return new UiaDialogEvidence(true, true, rootControl, windowPatternAvailable, isModal, false, false, 0, 0,
                    Array.Empty<UiaControlEvidence>(), error ?? ex.Message);
            }

            var controls = new List<UiaControlEvidence>();
            var total = all!.Count;
            for (var i = 0; i < total && controls.Count < 4000; i++)
            {
                try { controls.Add(ReadControl(all[i])); }
                catch (Exception ex)
                {
                    controls.Add(new UiaControlEvidence(null, null, null, null, null, null, null, string.Empty, null));
                    error ??= ex.Message;
                }
            }
            return new UiaDialogEvidence(true, true, rootControl, windowPatternAvailable, isModal, true, total > controls.Count,
                total, controls.Count, controls, error);
        }

        private static UiaControlEvidence ReadControl(AutomationElement element)
        {
            string? controlType = null;
            string? name = null;
            string? automationId = null;
            bool? isEnabled = null;
            bool? supportsValue = null;
            bool? supportsInvoke = null;
            bool? isReadOnly = null;
            string runtimeId = string.Empty;
            int? nativeHandle = null;
            try { controlType = element.Current.ControlType.ProgrammaticName; } catch { }
            try { name = element.Current.Name; } catch { }
            try { automationId = element.Current.AutomationId; } catch { }
            try { isEnabled = element.Current.IsEnabled; } catch { }
            try
            {
                supportsValue = element.TryGetCurrentPattern(ValuePattern.Pattern, out var valuePattern);
                if (supportsValue == true && valuePattern is ValuePattern pattern) isReadOnly = pattern.Current.IsReadOnly;
            }
            catch { supportsValue = false; }
            try { supportsInvoke = element.TryGetCurrentPattern(InvokePattern.Pattern, out _); } catch { supportsInvoke = false; }
            try { runtimeId = string.Join("-", element.GetRuntimeId()); } catch { }
            try { nativeHandle = element.Current.NativeWindowHandle; } catch { }
            return new UiaControlEvidence(controlType, name, automationId, isEnabled, supportsValue, supportsInvoke, isReadOnly, runtimeId, nativeHandle);
        }
    }

    private static class Native
    {
        public const uint WmClose = 0x0010;
        public const uint GwOwner = 4;
        public const uint GaRoot = 2;
        public const int GwlStyle = -16;
        public const int GwlExStyle = -20;
        public const int TcpTableOwnerPidListener = 3;

        public delegate bool EnumWindowsProc(IntPtr handle, IntPtr param);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr param);

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);

        [DllImport("user32.dll")]
        public static extern bool IsWindow(IntPtr handle);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(IntPtr handle);

        [DllImport("user32.dll")]
        public static extern bool IsWindowEnabled(IntPtr handle);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassNameW(IntPtr handle, StringBuilder buffer, int maxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowTextLengthW(IntPtr handle);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowTextW(IntPtr handle, StringBuilder buffer, int maxCount);

        [DllImport("user32.dll")]
        public static extern IntPtr GetWindow(IntPtr handle, uint command);

        [DllImport("user32.dll")]
        public static extern IntPtr GetAncestor(IntPtr handle, uint flags);

        [DllImport("user32.dll")]
        public static extern int GetWindowLong(IntPtr handle, int index);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool PostMessageW(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool GetWindowRect(IntPtr handle, out Rect rect);

        [DllImport("iphlpapi.dll", SetLastError = true)]
        public static extern int GetExtendedTcpTable(
            IntPtr table,
            ref int size,
            [MarshalAs(UnmanagedType.Bool)] bool order,
            int tableClass,
            int tableType);

        [StructLayout(LayoutKind.Sequential)]
        public struct Rect
        {
            public int Left;
            public int Top;
            public int Right;
            public int Bottom;
            public int Width => Right - Left;
            public int Height => Bottom - Top;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }
}
