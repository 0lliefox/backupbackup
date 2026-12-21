using System.Text.Json;
using BackupBackup.Core.Storage;

namespace BackupBackup.Core.Engine;

/// <summary>How far the regular check of a backup has got. Kept on the drive with the backup.</summary>
/// <param name="Cursor">The last file checked in the current round, or null at the start of a round.</param>
public sealed record CheckProgress(DateTime LastRoundUtc, string? Cursor)
{
    /// <summary>When the last full check of a backup finished.</summary>
    public static DateTime LastFinishedUtc(BackupStore store) => new BackupCheck(store, null!, new EngineOptions()).Load().LastRoundUtc;
}

/// <summary>
/// Reads saved files back and compares them with the checksum taken when they were saved, so a failing drive
/// is noticed before the files are needed. A round can be stopped at any point and carries on next time.
/// </summary>
internal sealed class BackupCheck(BackupStore store, BackupIndex index, EngineOptions options)
{
    private string ProgressPath => Path.Combine(store.DataFolder, "check.json");

    public CheckProgress Load() =>
        AtomicFile.Read(ProgressPath, text => JsonSerializer.Deserialize<CheckProgress>(text, CoreJson.Compact))
        ?? new CheckProgress(store.Info.CreatedUtc, null);

    /// <summary>A round is due once enough time has passed since the last one finished, or one was left part way.</summary>
    public bool IsDue(DateTime nowUtc) =>
        options.CheckEvery > TimeSpan.Zero && (Load() is var p && (p.Cursor is not null || nowUtc - p.LastRoundUtc >= options.CheckEvery));

    /// <summary>
    /// Checks files in a fixed order, starting after the last one checked.
    /// Damaged copies are saved again if the PC still has the same file; otherwise they're reported.
    /// </summary>
    /// <param name="sources">The files on the PC right now, by key.</param>
    /// <param name="repair">Saves one file again. Returns false if it couldn't.</param>
    public (int Checked, int Repaired, List<FileProblem> Problems) Run(
        IReadOnlyDictionary<string, SourceFile> sources, Func<SourceFile, bool> repair, Action<int, int> progress, CancellationToken cancel)
    {
        var progressNow = Load();
        var keys = index.Entries.Keys.Order(StringComparer.Ordinal).ToList();
        var start = progressNow.Cursor is null ? 0 : keys.FindIndex(k => string.CompareOrdinal(k, progressNow.Cursor) > 0);
        var problems = new List<FileProblem>();
        int checkedCount = 0, repaired = 0;
        var todo = start < 0 ? [] : keys.Skip(start).ToList();
        try
        {
            foreach (var key in todo)
            {
                cancel.ThrowIfCancellationRequested();
                progress(checkedCount, todo.Count);
                var path = store.PathFor(key);
                if (File.Exists(path) && index.Entries.TryGetValue(key, out var entry))
                {
                    var actual = StoredHash.Compute(path, cancel);
                    if (entry.StoredHash is null)
                    {
                        // Recognised after a crash, so there's no checksum yet. This becomes the one to compare with.
                        index.Saved(key, entry with { StoredHash = actual }, durable: false);
                    }
                    else if (actual != entry.StoredHash)
                    {
                        if (sources.TryGetValue(key, out var file) && file.Size == entry.Size && (file.ModifiedUtc - entry.ModifiedUtc).Duration() <= ChangeFinder.TimeTolerance && repair(file))
                        {
                            repaired++;
                        }
                        else
                        {
                            problems.Add(new FileProblem(ProblemKind.Damaged, path));
                        }
                    }
                }

                checkedCount++;
                if (checkedCount % 200 == 0)
                {
                    Save(progressNow with { Cursor = key });
                }

                progressNow = progressNow with { Cursor = key };
            }

            Save(new CheckProgress(options.Now().ToUniversalTime(), null));
        }
        finally
        {
            if (progressNow.Cursor is not null && checkedCount < todo.Count)
            {
                TrySave(progressNow);
            }
        }

        return (checkedCount, repaired, problems);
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
