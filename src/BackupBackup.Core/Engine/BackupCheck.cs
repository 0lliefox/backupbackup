using System.Text.Json;
using BackupBackup.Core.Storage;

namespace BackupBackup.Core.Engine;

/// <summary>How far the regular check of a backup has got. Kept on the drive with the backup.</summary>
/// <param name="Cursor">The last file checked in the current round, or null at the start of a round.</param>
/// <param name="Finished">Whether a round has ever been finished. Missing from versions before 1.2, which only wrote the file once they had.</param>
public sealed record CheckProgress(DateTime LastRoundUtc, string? Cursor, bool? Finished = null)
{
    /// <summary>When the last full check of a backup finished.</summary>
    public static DateTime LastFinishedUtc(BackupStore store) => new BackupCheck(store, null!, new EngineOptions()).Load().LastRoundUtc;

    /// <summary>When every file was last checked, or null if the first check hasn't happened yet.</summary>
    public static DateTime? LastCheckedUtc(BackupStore store)
    {
        var progress = new BackupCheck(store, null!, new EngineOptions()).Load();
        var finished = progress.Finished ?? progress.LastRoundUtc - store.Info.CreatedUtc > TimeSpan.FromMinutes(1);
        return finished ? progress.LastRoundUtc : null;
    }
}

/// <summary>
/// Reads saved files back and compares them with the checksum taken when they were saved, so a failing drive
/// is noticed before the files are needed. A round can be stopped at any point and carries on next time.
/// </summary>
internal sealed class BackupCheck(BackupStore store, BackupIndex index, EngineOptions options, Pacer? pacer = null)
{
    private string ProgressPath => Path.Combine(store.DataFolder, "check.json");

    public CheckProgress Load() =>
        AtomicFile.Read(ProgressPath, text => JsonSerializer.Deserialize<CheckProgress>(text, CoreJson.Compact))
        ?? new CheckProgress(store.Info.CreatedUtc, null);

    /// <summary>A round is due once enough time has passed since the last one finished, or one was left part way.</summary>
    public bool IsDue(DateTime nowUtc) =>
        options.CheckNow || (options.CheckEvery > TimeSpan.Zero && (Load() is var p && (p.Cursor is not null || nowUtc - p.LastRoundUtc >= options.CheckEvery)));

    /// <summary>
    /// Checks files in a fixed order, starting after the last one checked, or from the beginning if asked to check now.
    /// Damaged copies are saved again if the PC still has the same file; otherwise they're reported, as are missing ones.
    /// </summary>
    /// <param name="sources">The files on the PC right now, by key.</param>
    /// <param name="repair">Saves one file again. Returns false if it couldn't.</param>
    /// <param name="problems">Added to as problems are found, so none are lost if the check is stopped.</param>
    public int Run(
        IReadOnlyDictionary<string, SourceFile> sources, Func<SourceFile, bool> repair, List<FileProblem> problems,
        Func<bool> isConnected, Action<int, int> progress, CancellationToken cancel)
    {
        // Files the index doesn't know about, for example after it was lost, are checked from now on too.
        foreach (var file in store.ListFiles().Where(f => !index.Entries.ContainsKey(f.Key)).ToList())
        {
            index.Saved(file.Key, new IndexEntry(store.IsLocked ? Security.EncryptedFile.PlainSize(file.StoredSize) : file.StoredSize, file.ModifiedUtc, null), durable: false);
        }

        var progressNow = options.CheckNow ? Load() with { Cursor = null } : Load();
        var todo = index.Entries.Keys.Order(StringComparer.Ordinal)
            .Where(k => progressNow.Cursor is null || string.CompareOrdinal(k, progressNow.Cursor) > 0)
            .ToList();
        var done = 0;
        try
        {
            foreach (var key in todo)
            {
                cancel.ThrowIfCancellationRequested();
                progress(done, todo.Count);
                CheckOne(key, sources, repair, problems, isConnected, cancel);
                progressNow = progressNow with { Cursor = key };
                if (++done % 200 == 0)
                {
                    Save(progressNow);
                }
            }

            Save(new CheckProgress(options.Now().ToUniversalTime(), null, Finished: true));
        }
        finally
        {
            if (progressNow.Cursor is not null && done < todo.Count)
            {
                TrySave(progressNow);
            }
        }

        return done;
    }

    private void CheckOne(
        string key, IReadOnlyDictionary<string, SourceFile> sources, Func<SourceFile, bool> repair, List<FileProblem> problems,
        Func<bool> isConnected, CancellationToken cancel)
    {
        var path = store.PathFor(key);
        var entry = index.Entries[key];
        if (!File.Exists(path))
        {
            // Everything looks missing when the drive has gone, so make sure of that first.
            if (!isConnected())
            {
                throw new DriveUnpluggedException();
            }

            // Anything still on the PC was saved again before the check, so this is gone from both. Said once.
            problems.Add(new FileProblem(ProblemKind.MissingFromDrive, path));
            index.Forget(key);
            return;
        }

        string? actual;
        try
        {
            actual = StoredHash.Compute(path, cancel, pacer is null ? null : pacer.Rest);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException && isConnected())
        {
            // A failing drive often can't read a file at all, which is the very thing this looks for.
            actual = null;
        }

        if (actual is not null && entry.StoredHash is null)
        {
            // There's no checksum yet, so this becomes the one to compare with.
            index.Saved(key, entry with { StoredHash = actual }, durable: false);
        }
        else if (actual is null || actual != entry.StoredHash)
        {
            var same = sources.TryGetValue(key, out var file) && file.Size == entry.Size && (file.ModifiedUtc - entry.ModifiedUtc).Duration() <= ChangeFinder.TimeTolerance;
            if (!same || !repair(file!))
            {
                problems.Add(new FileProblem(ProblemKind.Damaged, path));
            }
        }
    }

    private void Save(CheckProgress progress) => AtomicFile.Write(ProgressPath, JsonSerializer.Serialize(progress, CoreJson.Compact));

    private void TrySave(CheckProgress progress)
    {
        try
        {
            Save(progress);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The drive went. The round starts again from the last saved point.
        }
    }
}
