using System.Diagnostics;
using BackupBackup.Core.Storage;

namespace BackupBackup.Core.Engine;

/// <summary>Runs a backup from start to finish.</summary>
public sealed class BackupEngine(BackupStore store, EngineOptions options, byte[]? dataKey = null)
{
    private const int SharingViolation = 32;
    private const int LockViolation = 33;
    private const int WindowsHandleDiskFull = 39;
    private const int WindowsDiskFull = 112;
    private const int UnixDiskFull = 28;
    private const int CloudFileErrorsFrom = 358;
    private const int CloudFileErrorsTo = 404;

    /// <summary>Files this large go last, so a PC that's failing gives up everything else first.</summary>
    private const long Large = 100L * 1024 * 1024;

    /// <summary>A failing disk can take minutes over each file it can't read, so trying them again has to end somewhere.</summary>
    private static readonly TimeSpan LongestReread = TimeSpan.FromMinutes(10);

    /// <summary>Works out what a backup would save, without saving anything.</summary>
    public (ChangeFinder.Changes Changes, IReadOnlyList<FileProblem> Problems, BackupTotals Totals, FileList Files) Preview(IReadOnlyList<BackupSource> sources, CancellationToken cancel = default) =>
        OnDrive(() =>
        {
            var (files, problems) = Scanner.Scan(sources, cancel);
            return (Compare(files, BackupIndex.Read(store.DataFolder)), (IReadOnlyList<FileProblem>)problems, store.Totals(), FileList.Of(files, complete: problems.Count == 0));
        });

    /// <param name="saveUnusualChanges">Go ahead even though a surprising number of files have changed.</param>
    public BackupResult Run(IReadOnlyList<BackupSource> sources, IProgress<BackupProgress>? progress = null, bool saveUnusualChanges = false, CancellationToken cancel = default)
    {
        var tally = new Tally();
        try
        {
            return OnDrive(() => RunSteps(sources, tally, progress, saveUnusualChanges, cancel));
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // Stopping the check doesn't undo the backup, and the check carries on next time.
            return tally.Result(tally.Saved ? BackupOutcome.Finished : BackupOutcome.Stopped);
        }
        catch (DriveUnpluggedException)
        {
            return tally.Result(tally.Saved ? BackupOutcome.Finished : BackupOutcome.DriveUnplugged);
        }
        catch (DriveBusyException)
        {
            return tally.Result(BackupOutcome.DriveBusy);
        }
        catch (DriveFullException)
        {
            return tally.Result(BackupOutcome.NotEnoughSpace) with
            {
                BytesNeeded = tally.BytesToSave - tally.BytesDone + options.SpaceToLeaveFree,
                BytesFree = options.FreeSpace(store.Folder),
                OlderVersionsSize = store.OlderVersionsSize(),
            };
        }
    }

    private BackupResult RunSteps(IReadOnlyList<BackupSource> sources, Tally tally, IProgress<BackupProgress>? progress, bool saveUnusualChanges, CancellationToken cancel)
    {
        progress?.Report(new BackupProgress(BackupPhase.Checking, 0, 0, 0, 0));
        if (!IsConnected())
        {
            throw new DriveUnpluggedException();
        }

        using var reserved = store.Reserve();
        using var index = BackupIndex.Open(store.DataFolder);
        var saver = new FileSaver(store, index, options, dataKey, cancel);
        saver.SettleUnfinished();
        store.RememberSources(sources, options.ProfileFolder);

        var (files, problems) = Scanner.Scan(sources, cancel);
        tally.Files = files;
        tally.Problems.AddRange(problems);
        var changes = Compare(files, index.Entries);
        foreach (var file in changes.AlreadyThere)
        {
            index.Saved(file.Key, new IndexEntry(file.Size, file.ModifiedUtc, null), durable: false);
        }

        var toSave = changes.New.Concat(changes.Changed).Where(f => CanSave(f, tally)).OrderBy(f => f.Size >= Large).ToList();
        tally.FilesToSave = toSave.Count;
        tally.BytesToSave = toSave.Sum(f => store.StoredSize(f.Size));
        if (changes.LooksUnusual && !saveUnusualChanges)
        {
            return tally.Result(BackupOutcome.ManyFilesChanged) with { FilesReplaced = changes.Changed.Count };
        }

        var free = options.FreeSpace(store.Folder);
        if (tally.BytesToSave > 0 && tally.BytesToSave + options.SpaceToLeaveFree > free)
        {
            return tally.Result(BackupOutcome.NotEnoughSpace) with
            {
                BytesNeeded = tally.BytesToSave + options.SpaceToLeaveFree,
                BytesFree = free,
                OlderVersionsSize = store.OlderVersionsSize(),
            };
        }

        var replaced = changes.Changed.Select(f => f.Key).ToHashSet(PathNames.Comparer);
        void Report(BackupPhase phase)
        {
            lock (tally)
            {
                progress?.Report(new BackupProgress(phase, tally.FilesSaved, tally.FilesToSave, tally.BytesDone, tally.BytesToSave));
            }
        }

        var retry = new List<(SourceFile File, FileProblem Problem)>();
        var struggling = false;
        SavingQueue.Run(toSave, () => Volatile.Read(ref struggling) ? Pace.OneAtATime : options.Pace(), (file, stop) =>
        {
            Report(BackupPhase.Saving);
            if (TrySave(saver, file, tally, replaced, () => Report(BackupPhase.Saving), stop) is not { } problem)
            {
                return;
            }

            lock (tally)
            {
                if (problem.Kind is ProblemKind.InUse or ProblemKind.KeptChanging or ProblemKind.CouldNotRead or ProblemKind.DiskFailing)
                {
                    retry.Add((file, problem));
                }
                else
                {
                    tally.Problems.Add(problem);
                }
            }

            // Asking a failing disk for several files at once only makes it work harder.
            Volatile.Write(ref struggling, struggling || problem.Kind is ProblemKind.CouldNotRead or ProblemKind.DiskFailing);
        }, cancel);

        if (retry.Count > 0)
        {
            cancel.WaitHandle.WaitOne(options.RetryDelay);
            var rereading = Stopwatch.StartNew();
            foreach (var (file, before) in retry.OrderBy(r => r.Problem.Kind is ProblemKind.CouldNotRead or ProblemKind.DiskFailing))
            {
                cancel.ThrowIfCancellationRequested();
                if (rereading.Elapsed > LongestReread)
                {
                    tally.Problems.Add(before);
                    continue;
                }

                var now = new FileInfo(file.FullPath);
                if (!now.Exists)
                {
                    tally.FilesToSave--;
                    continue;
                }

                var current = file with { Size = now.Length, ModifiedUtc = now.LastWriteTimeUtc };
                if (TrySave(saver, current, tally, replaced, () => Report(BackupPhase.Saving), cancel) is { } problem)
                {
                    tally.Problems.Add(problem);
                }
            }
        }

        Report(BackupPhase.Finishing);
        index.Compact();
        tally.Saved = true;

        var check = new BackupCheck(store, index, options, new Pacer(options, cancel));
        if (check.IsDue(options.Now().ToUniversalTime()))
        {
            var byKey = files.ToDictionary(f => f.Key, PathNames.Comparer);
            tally.FilesVerified = check.Run(
                byKey,
                file =>
                {
                    if (TrySave(saver, file, new Tally(), replaced, () => { }, cancel) is not null)
                    {
                        return false;
                    }

                    // The damaged copy was set aside as an older version. It's no use to anyone, so it goes
                    // now that a good copy is safely in its place.
                    if (store.OlderVersionsOf(file.Key).FirstOrDefault() is { } damaged)
                    {
                        File.Delete(damaged);
                    }

                    tally.FilesRepaired++;
                    return true;
                },
                tally.Problems,
                IsConnected,
                (done, total) =>
                {
                    tally.FilesVerified = done;
                    progress?.Report(new BackupProgress(BackupPhase.Verifying, done, total, 0, 0));
                },
                cancel);
            tally.CheckFinished = true;
            index.Compact();
        }

        return tally.Result(BackupOutcome.Finished) with { Totals = store.Totals() };
    }

    private ChangeFinder.Changes Compare(IEnumerable<SourceFile> files, IReadOnlyDictionary<string, IndexEntry> index)
    {
        var onDrive = store.ListFiles().ToDictionary(f => f.Key, PathNames.Comparer);
        return ChangeFinder.Compare(files, onDrive, index, store.StoredSize);
    }

    /// <summary>Weeds out files that can't be saved right now, noting why.</summary>
    private bool CanSave(SourceFile file, Tally tally)
    {
        if (options.LargestFile is { } largest && store.StoredSize(file.Size) > largest)
        {
            tally.Problems.Add(new FileProblem(ProblemKind.TooBigForDrive, file.FullPath, file.Program));
            return false;
        }

        if (file.OnlineOnly && !(options.IsOnline() && options.FreeSpace(file.FullPath) > file.Size + 2L * 1024 * 1024 * 1024))
        {
            tally.Problems.Add(new FileProblem(ProblemKind.OnlineOnly, file.FullPath, file.Program));
            return false;
        }

        if (options.ProgramFiles.FirstOrDefault(r => r.Covers(file) && r.Processes.Any(options.IsRunning)) is { } rule)
        {
            tally.Problems.Add(new FileProblem(ProblemKind.ProgramOpen, file.FullPath, rule.Program));
            return false;
        }

        return true;
    }

    private FileProblem? TrySave(FileSaver saver, SourceFile file, Tally tally, HashSet<string> replaced, Action report, CancellationToken cancel)
    {
        // Other files may be adding to the tally at the same time, so this only ever takes back what this one added.
        var counted = 0L;
        void Count(long bytes)
        {
            lock (tally)
            {
                tally.BytesDone += bytes;
                counted += bytes;
            }
        }

        var saved = false;
        try
        {
            saver.Save(file, copied =>
            {
                Count(copied);
                report();
            }, cancel);
            saved = true;
            lock (tally)
            {
                Count(store.StoredSize(file.Size) - counted);
                tally.FilesSaved++;
                tally.FilesReplaced += replaced.Contains(file.Key) ? 1 : 0;
            }

            return null;
        }
        catch (SourceChangedException)
        {
            return new FileProblem(ProblemKind.KeptChanging, file.FullPath, file.Program);
        }
        catch (SourceReadException e) when (e.InnerException is FileNotFoundException or DirectoryNotFoundException)
        {
            // Deleted on the PC since we looked, so there's nothing to save.
            lock (tally)
            {
                tally.FilesToSave--;
            }

            return null;
        }
        catch (SourceReadException e)
        {
            return new FileProblem(DescribeReadProblem(e.InnerException!, file), file.FullPath, file.Program);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException && !IsDriveProblem(e))
        {
            // Put this file back as it was, so one bad file doesn't stop the rest.
            saver.SettleReplacements();
            return new FileProblem(ProblemKind.CouldNotSave, file.FullPath, file.Program);
        }
        finally
        {
            if (!saved)
            {
                Count(-counted);
            }
        }
    }

    private static ProblemKind DescribeReadProblem(Exception e, SourceFile file) => ErrorCode(e) switch
    {
        SharingViolation or LockViolation => ProblemKind.InUse,
        >= CloudFileErrorsFrom and <= CloudFileErrorsTo => ProblemKind.OnlineOnly,
        _ when file.OnlineOnly => ProblemKind.OnlineOnly,
        _ when e is UnauthorizedAccessException => ProblemKind.NoPermission,
        _ when DiskTrouble.IsCause(e) => ProblemKind.DiskFailing,
        _ => ProblemKind.CouldNotRead,
    };

    private bool IsDriveProblem(Exception e) => e is DriveUnpluggedException || IsFull(e) || !IsConnected();

    /// <summary>Turns low-level errors from the drive into ones that say what happened.</summary>
    private T OnDrive<T>(Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException && e is not (DriveUnpluggedException or DriveFullException or DriveBusyException))
        {
            if (!IsConnected())
            {
                throw new DriveUnpluggedException(e);
            }

            if (IsFull(e))
            {
                throw new DriveFullException(e);
            }

            throw;
        }
    }

    private static bool IsFull(Exception e) =>
        e is DriveFullException || (e is IOException && (OperatingSystem.IsWindows() ? ErrorCode(e) is WindowsDiskFull or WindowsHandleDiskFull : ErrorCode(e) == UnixDiskFull));

    private bool IsConnected() => options.IsDriveConnected?.Invoke() ?? store.IsReachable();

    private static int ErrorCode(Exception e) => e.HResult & 0xFFFF;

    private sealed class Tally
    {
        public int FilesSaved { get; set; }

        public int FilesToSave { get; set; }

        public int FilesReplaced { get; set; }

        public long BytesDone { get; set; }

        public long BytesToSave { get; set; }

        /// <summary>What was found on the PC.</summary>
        public IReadOnlyList<SourceFile> Files { get; set; } = [];

        public List<FileProblem> Problems { get; } = [];

        /// <summary>Everything was saved, and only the check of older files was still going.</summary>
        public bool Saved { get; set; }

        public int FilesVerified { get; set; }

        public int FilesRepaired { get; set; }

        public bool CheckFinished { get; set; }

        public BackupResult Result(BackupOutcome outcome) =>
            new(outcome, FilesSaved, FilesToSave, FilesReplaced: FilesReplaced, Problems: Problems.ToList(), FilesVerified: FilesVerified, FilesRepaired: FilesRepaired, CheckFinished: CheckFinished)
            {
                Files = outcome == BackupOutcome.Finished ? FileList.Of(Files, complete: Problems.Count == 0) : null,
            };
    }
}
