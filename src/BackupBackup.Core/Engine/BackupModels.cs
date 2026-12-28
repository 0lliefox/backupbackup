namespace BackupBackup.Core.Engine;

public enum SourceKind
{
    /// <summary>An ordinary folder, put back where it came from when recovering everything.</summary>
    Folder,

    /// <summary>Files belonging to a program, handed back in "Recovered files" with instructions.</summary>
    Program,
}

/// <summary>Something to back up: a folder on the PC and its place on the drive.</summary>
/// <param name="DriveFolder">Where it goes under "Files", using '/' between folders.</param>
/// <param name="KnownFolder">For example "Documents", so it can be found again on another PC.</param>
/// <param name="Include">Given a path relative to the folder, says whether to go into a folder or save a file.</param>
public sealed record BackupSource(
    string DriveFolder,
    string Path,
    SourceKind Kind = SourceKind.Folder,
    string? KnownFolder = null,
    Func<string, bool, bool>? Include = null,
    string? Program = null);

/// <summary>Files that can only be copied safely while a program is closed.</summary>
/// <param name="Names">File or folder names, with wildcards. Empty means everything belonging to the program.</param>
/// <param name="Anywhere">Applies in every folder, not only in the program's own.</param>
public sealed record ProgramFileRule(string Program, string[] Processes, string[] Names, bool Anywhere = false)
{
    public bool Covers(SourceFile file) =>
        (Anywhere || file.Program == Program)
        && (Names.Length == 0 || file.Key.Split('/').Any(part => Scanner.Matches(Names, part)));
}

public sealed record SourceFile(string Key, string FullPath, long Size, DateTime ModifiedUtc, bool OnlineOnly, string? Program);

public enum ProblemKind
{
    FolderMissing,
    ProgramOpen,
    InUse,
    KeptChanging,
    OnlineOnly,
    NoPermission,
    TooBigForDrive,
    CouldNotRead,
    CouldNotSave,
    Damaged,
    MissingFromDrive,

    /// <summary>The PC's own disk failed to read it, which usually means the disk is wearing out.</summary>
    DiskFailing,
}

/// <summary>One file or folder that wasn't saved. The path is shown on screen but never leaves the PC.</summary>
public sealed record FileProblem(ProblemKind Kind, string Path, string? Program = null);

public enum BackupPhase
{
    Checking,
    Saving,
    Finishing,

    /// <summary>Reading saved files back to make sure the drive still holds them correctly.</summary>
    Verifying,
}

/// <summary>How much the backup holds: the newest copy of each file, not older versions.</summary>
/// <param name="LastCheckedUtc">When every file was last read back and checked, or null if that hasn't happened yet.</param>
public sealed record BackupTotals(int Files, long Bytes, DateTime? LastCheckedUtc);

public sealed record BackupProgress(BackupPhase Phase, int FilesDone, int FilesTotal, long BytesDone, long BytesTotal)
{
    /// <summary>Counts files and their sizes equally, so it keeps moving through many small files as well as a few large ones.</summary>
    public double Fraction
    {
        get
        {
            var files = FilesTotal == 0 ? 1 : (double)FilesDone / FilesTotal;
            return Math.Clamp(BytesTotal == 0 ? files : (files + ((double)BytesDone / BytesTotal)) / 2, 0, 1);
        }
    }
}

public enum BackupOutcome
{
    Finished,
    Stopped,
    DriveUnplugged,
    NotEnoughSpace,
    ManyFilesChanged,
    DriveBusy,
}

public sealed record BackupResult(
    BackupOutcome Outcome,
    int FilesSaved = 0,
    int FilesToSave = 0,
    long BytesNeeded = 0,
    long BytesFree = 0,
    long OlderVersionsSize = 0,
    int FilesReplaced = 0,
    IReadOnlyList<FileProblem>? Problems = null,
    int FilesVerified = 0,
    int FilesRepaired = 0,
    BackupTotals? Totals = null,
    bool CheckFinished = false)
{
    public IReadOnlyList<FileProblem> Problems { get; init; } = Problems ?? [];

    /// <summary>What the chosen folders held, once a backup has finished. Null if it didn't.</summary>
    public FileList? Files { get; init; }

    public bool EverythingSaved => Outcome == BackupOutcome.Finished && Problems.Count == 0 && FilesRepaired == 0;
}

/// <summary>Everything the engine needs to know about the computer. Tests replace these with stand-ins.</summary>
public sealed record EngineOptions
{
    public Func<string, long> FreeSpace { get; init; } = path => new DriveInfo(System.IO.Path.GetFullPath(path)).AvailableFreeSpace;

    /// <summary>Replaces the usual check that the drive is still there.</summary>
    public Func<bool>? IsDriveConnected { get; init; }

    /// <summary>The largest file the drive can hold, or null if there's no practical limit.</summary>
    public long? LargestFile { get; init; }

    public Func<string, bool> IsRunning { get; init; } = _ => false;

    public Func<bool> IsOnline { get; init; } = () => true;

    /// <summary>Whether someone is using the PC right now. If so, the backup takes short rests to keep out of their way.</summary>
    public Func<bool> IsInUse { get; init; } = () => false;

    /// <summary>How many files to save at once. Asked before each file, so it can change part way through.</summary>
    public Func<Pace> Pace { get; init; } = () => Engine.Pace.OneAtATime;

    public IReadOnlyList<ProgramFileRule> ProgramFiles { get; init; } = [];

    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(3);

    public int VersionsToKeep { get; init; } = 5;

    /// <summary>How often every saved file is read back and checked. Zero turns the check off.</summary>
    public TimeSpan CheckEvery { get; init; } = TimeSpan.FromDays(30);

    /// <summary>Checks every saved file now, whether or not a check is due.</summary>
    public bool CheckNow { get; init; }

    public long SpaceToLeaveFree { get; init; } = 200L * 1024 * 1024;

    public Func<DateTime> Now { get; init; } = () => DateTime.Now;

    /// <summary>The person's own folder, for example "C:\Users\Sam", so folders inside it can be matched up on another PC.</summary>
    public string? ProfileFolder { get; init; }

    /// <summary>Called between the steps of saving a file, so tests can stop the program at each one.</summary>
    public Action<string>? Checkpoint { get; init; }
}

/// <summary>The backup drive stopped responding, which nearly always means it was unplugged.</summary>
public sealed class DriveUnpluggedException(Exception? inner = null) : IOException("The backup drive is no longer connected.", inner);

/// <summary>The backup drive filled up part way through.</summary>
public sealed class DriveFullException(Exception? inner = null) : IOException("The backup drive is full.", inner);

/// <summary>Another copy of the program is using the drive.</summary>
public sealed class DriveBusyException(Exception? inner = null) : IOException("The backup drive is being used by another backup.", inner);
