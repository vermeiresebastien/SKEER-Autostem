namespace StemForge.Core.Support;

/// <summary>Well-known locations for the app's own state, logs and working areas.</summary>
public static class AppPaths
{
    /// <summary>
    /// Data root. Defaults to %LOCALAPPDATA%\SkeerAutoSTEM and can be redirected with the
    /// STEMFORGE_DATA_ROOT environment variable, which keeps tests (and portable runs)
    /// away from the real application data.
    /// </summary>
    public static string Root
    {
        get
        {
            var overridden = Environment.GetEnvironmentVariable("STEMFORGE_DATA_ROOT");
            if (!string.IsNullOrWhiteSpace(overridden) && Path.IsPathRooted(overridden))
                return overridden;

            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SkeerAutoSTEM");
        }
    }

    public static string SettingsFile => Path.Combine(Root, "settings.json");
    public static string QueueFile => Path.Combine(Root, "queue.json");
    public static string LogsFolder => Path.Combine(Root, "logs");
    public static string StagingRoot => Path.Combine(Root, "staging");

    /// <summary>Where per-job Live working projects live.</summary>
    public static string WorkRoot => Path.Combine(Root, "work");

    public static string WorkFolder(string jobId) => Path.Combine(WorkRoot, jobId);

    /// <summary>
    /// Where a Live session that was still open when a run started gets its unsaved work written
    /// to, under a name that cannot collide with a real project.
    /// </summary>
    public static string RecoveryRoot => Path.Combine(Root, "recovered");

    /// <summary>
    /// Per-run provenance for every Live this machine started: one file per launch, named by the run
    /// that wrote it, so a second launch cannot overwrite the first run's claim on a running Live.
    /// </summary>
    public static string LiveRunsFolder => Path.Combine(Root, "live-runs");

    /// <summary>
    /// The single mutable attribution file an older build wrote. Nothing reads it any more -
    /// <see cref="Live.LiveOwnershipJournal.Prune"/> deletes it so a stale claim cannot sit beside the
    /// journal and be mistaken for provenance by whoever next inspects the folder.
    /// </summary>
    public static string LegacyLiveLaunchRecordFile => Path.Combine(Root, "live-launched.json");

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(LogsFolder);
    }
}
