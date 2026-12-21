using BackupBackup.Core.Storage;

namespace BackupBackup.Core.Engine;

/// <summary>Decides which files are new, changed or already saved.</summary>
public static class ChangeFinder
{
    /// <summary>Drives formatted as FAT only record times to the nearest two seconds.</summary>
    public static readonly TimeSpan TimeTolerance = TimeSpan.FromSeconds(2);

    public sealed record Changes(
        IReadOnlyList<SourceFile> New,
        IReadOnlyList<SourceFile> Changed,
        IReadOnlyList<SourceFile> AlreadyThere,
        int Unchanged)
    {
        public int Total => New.Count + Changed.Count;

        /// <summary>
        /// A sign that something rewrote the files in bulk, such as ransomware. Saving them all could
        /// push out the good older versions, so the person is asked first.
        /// </summary>
        public bool LooksUnusual => Changed.Count >= 50 && Changed.Count >= 0.4 * (Changed.Count + Unchanged);
    }

    public static Changes Compare(IEnumerable<SourceFile> files, IReadOnlyDictionary<string, StoredFile> onDrive, IReadOnlyDictionary<string, IndexEntry> index, Func<long, long> storedSize)
    {
        var added = new List<SourceFile>();
        var changed = new List<SourceFile>();
        var alreadyThere = new List<SourceFile>();
        var unchanged = 0;
        foreach (var file in files)
        {
            if (!onDrive.TryGetValue(file.Key, out var stored))
            {
                added.Add(file);
            }
            else if (stored.StoredSize != storedSize(file.Size))
            {
                changed.Add(file);
            }
            else if (index.TryGetValue(file.Key, out var entry) && entry.Size == file.Size && IsSame(entry.ModifiedUtc, file.ModifiedUtc))
            {
                unchanged++;
            }
            else if (IsSame(stored.ModifiedUtc, file.ModifiedUtc))
            {
                // On the drive but not in the index: saved just before a crash, or the index was lost.
                alreadyThere.Add(file);
                unchanged++;
            }
            else
            {
                changed.Add(file);
            }
        }

        return new Changes(added, changed, alreadyThere, unchanged);
    }

    private static bool IsSame(DateTime a, DateTime b) => (a - b).Duration() <= TimeTolerance;
}
