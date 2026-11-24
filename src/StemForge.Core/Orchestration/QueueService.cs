using StemForge.Core.Media;
using StemForge.Core.Models;
using StemForge.Core.Queue;

namespace StemForge.Core.Orchestration;

/// <summary>
/// Owns the queue: adding files and folders, de-duplicating, removing, clearing and
/// retrying — and freezing the stem/mode/destination settings onto each job so the
/// runner never has to consult global state.
/// </summary>
public sealed class QueueService
{
    private readonly QueueStore _store;
    private readonly List<Job> _jobs = new();

    public QueueService(QueueStore store) => _store = store;

    public IReadOnlyList<Job> Jobs => _jobs;

    public string QueueFilePath => _store.FilePath;

    public void Load() => Replace(_store.Load());

    public void Save() => _store.Save(_jobs);

    private void Replace(IEnumerable<Job> jobs)
    {
        _jobs.Clear();
        _jobs.AddRange(jobs);
    }

    /// <summary>
    /// Adds files and folders. Folders contribute supported audio files only; the caller
    /// decides whether subfolders are included (recursive import is explicit in the UI).
    ///
    /// Every input ends up in exactly one of the three buckets. Before this, a path that named
    /// nothing was dropped without a word and the caller saw only a count, which is how
    /// <c>autostem run Missing.wav</c> could exit as though the missing file had been dealt with.
    /// </summary>
    public QueueAddition AddPaths(IEnumerable<string> paths, bool recursive, JobProfile profile, string destinationRoot)
    {
        var added = 0;
        var already = 0;
        var rejected = new List<RejectedInput>();

        foreach (var path in paths)
        {
            if (Directory.Exists(path))
            {
                var fromFolder = AddFolder(path, recursive, profile, destinationRoot);
                added += fromFolder.Added;
                already += fromFolder.AlreadyQueued;
                rejected.AddRange(fromFolder.Rejected);
            }
            else if (File.Exists(path))
            {
                switch (AddFile(path, profile, destinationRoot))
                {
                    case AddResult.Added: added++; break;
                    case AddResult.AlreadyQueued: already++; break;
                    case AddResult.Unreadable:
                        rejected.Add(new RejectedInput(path, "the file could not be read"));
                        break;
                }
            }
            else
            {
                rejected.Add(new RejectedInput(path,
                    "no such file or folder - check the path, or quote it if it contains spaces"));
            }
        }

        if (added > 0) Save();
        return new QueueAddition(added, already, rejected);
    }

    private QueueAddition AddFolder(string folder, bool recursive, JobProfile profile, string destinationRoot)
    {
        var option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        var added = 0;
        var already = 0;
        var rejected = new List<RejectedInput>();

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(folder, "*", option);
        }
        catch (Exception ex)
        {
            return new QueueAddition(0, 0, new[]
            {
                new RejectedInput(folder, $"the folder could not be listed ({ex.Message})")
            });
        }

        foreach (var file in files)
        {
            // Folder import is filtered to supported audio; unsupported files are ignored
            // rather than queued purely to fail.
            if (!AudioFileTypes.IsSupported(file)) continue;

            switch (AddFile(file, profile, destinationRoot))
            {
                case AddResult.Added: added++; break;
                case AddResult.AlreadyQueued: already++; break;
                case AddResult.Unreadable:
                    rejected.Add(new RejectedInput(file, "the file could not be read"));
                    break;
            }
        }

        return new QueueAddition(added, already, rejected);
    }

    private AddResult AddFile(string path, JobProfile profile, string destinationRoot)
    {
        SourceIdentity identity;
        try
        {
            identity = SourceIdentity.Capture(path);
        }
        catch
        {
            return AddResult.Unreadable;
        }

        var id = JobId.Create(identity, profile, destinationRoot);
        if (_jobs.Any(j => j.Id == id)) return AddResult.AlreadyQueued;

        _jobs.Add(new Job
        {
            Id = id,
            SourcePath = identity.Path,
            SourceSizeBytes = identity.SizeBytes,
            SourceLastWriteUtcTicks = identity.LastWriteUtcTicks,
            SourceQuickHash = identity.QuickHash,
            Stems = profile.Stems,
            Mode = profile.Mode,
            DestinationRoot = destinationRoot,
            Status = JobStatus.Pending,
            Stage = JobStage.Queued,
        });

        return AddResult.Added;
    }

    public bool Remove(string jobId)
    {
        var job = _jobs.FirstOrDefault(j => j.Id == jobId);
        if (job is null) return false;

        _jobs.Remove(job);
        Save();
        return true;
    }

    /// <summary>Removes every finished job from the queue (files on disk are untouched).</summary>
    public int ClearCompleted()
    {
        var removed = _jobs.RemoveAll(j => j.Status is JobStatus.Completed or JobStatus.Skipped);
        if (removed > 0) Save();
        return removed;
    }

    /// <summary>Puts failed jobs back in the queue without changing their recorded settings.</summary>
    public int RetryFailed()
    {
        var changed = 0;
        foreach (var job in _jobs.Where(j => j.Status == JobStatus.Failed))
        {
            job.Reset();
            changed++;
        }

        if (changed > 0) Save();
        return changed;
    }

    /// <summary>
    /// Applies the current stem selection and processing mode to every job that has not finished yet,
    /// and re-keys their ids so the new settings are part of their identity. Called when Run is pressed.
    ///
    /// <paramref name="destinationRoot"/> is the folder those jobs are being moved to, or
    /// <c>null</c> to leave each job where it was queued. The null half is not a convenience: a batch
    /// prepared with <c>autostem enqueue --dest DIR</c> carries a destination on every job, and this
    /// window pressing Run is not what was asked. Relocating it anyway would write the stems somewhere
    /// the operator already chose not to write them, so the choice is put in front of a person instead
    /// (<see cref="Job.DestinationRoot"/>).
    /// </summary>
    public void FreezeSettings(JobProfile profile, string? destinationRoot)
    {
        var keep = new List<Job>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var job in _jobs)
        {
            if (job.Status is JobStatus.Completed or JobStatus.Skipped)
            {
                keep.Add(job);
                seen.Add(job.Id);
                continue;
            }

            job.Stems = profile.Stems;
            job.Mode = profile.Mode;
            if (destinationRoot is not null) job.DestinationRoot = destinationRoot;
            job.Id = JobId.Create(job.Source, job.Profile, job.DestinationRoot);
            job.Touch();

            if (!seen.Add(job.Id)) continue;    // an identical job already exists
            keep.Add(job);
        }

        Replace(keep);
        Save();
    }

    /// <summary>Jobs that still need processing, in queue order.</summary>
    public IReadOnlyList<Job> Runnable() => _jobs
        .Where(j => j.Status is JobStatus.Pending or JobStatus.Running or JobStatus.Failed)
        .ToList();

    public Job? Find(string jobId) => _jobs.FirstOrDefault(j => j.Id == jobId);
}

/// <summary>An input the queue would not take, and the reason a person can act on.</summary>
public readonly record struct RejectedInput(string Path, string Reason)
{
    public override string ToString() => $"{Path} - {Reason}";
}

/// <summary>
/// What one <see cref="QueueService.AddPaths"/> call did with every input it was handed.
///
/// The three buckets are exhaustive on purpose: an input that became no job and was not already a
/// job is a rejection, and a rejection carries its sentence. Before this record existed callers saw
/// only an integer, so a path that named nothing looked exactly like a path that was already queued.
/// </summary>
public sealed record QueueAddition(int Added, int AlreadyQueued, IReadOnlyList<RejectedInput> Rejected)
{
    /// <summary>At least one input is now a job, or already was one.</summary>
    public bool TookAnyInput => Added + AlreadyQueued > 0;

    /// <summary>Nothing to run and something refused: the caller must not go on as if it had work.</summary>
    public bool NothingToDo => !TookAnyInput && Rejected.Count > 0;
}

/// <summary>The verdict on one file offered to the queue.</summary>
public enum AddResult
{
    /// <summary>A new job was created.</summary>
    Added,

    /// <summary>The same source, profile and destination is already queued.</summary>
    AlreadyQueued,

    /// <summary>The file is there but its identity could not be read, so no job was made.</summary>
    Unreadable,
}
