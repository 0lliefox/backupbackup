namespace BackupBackup.Core.Engine;

/// <summary>How many files to save at once. Most of the time spent on a small file is waiting for the drive, so waits can overlap.</summary>
/// <param name="BytesAtOnce">A file that would take the total past this waits its turn.</param>
public readonly record struct Pace(int FilesAtOnce, long BytesAtOnce)
{
    private const long MB = 1024 * 1024;

    public static Pace OneAtATime { get; } = new(1, 0);

    /// <param name="spinning">Whether any of the disks being read has to move to each file, or null if Windows doesn't know.</param>
    public static Pace AtFullSpeed(bool? spinning, int processors) =>
        spinning == false ? new Pace(Math.Clamp(processors, 2, 4), 16 * MB)

            // Only files read in one go share the disk. It would lose more time moving between larger ones.
            : new Pace(2, 2 * MB);
}
