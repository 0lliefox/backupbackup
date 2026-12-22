using BackupBackup.Core.Engine;
using BackupBackup.Core.Programs;
using BackupBackup.Core.Storage;

namespace BackupBackup.Core.Recovery;

/// <summary>A folder on this PC that the drive already has copies of files from.</summary>
/// <param name="Covered">Whether it's already being backed up.</param>
public sealed record PcFolder(string Path, bool Covered, int Same, int NewerOnPc, int NewerOnDrive)
{
    public int Files => Same + NewerOnPc + NewerOnDrive;
}

/// <param name="OnlineOnly">Kept in OneDrive, so opening it would download it.</param>
public sealed record DriveFile(string Path, string RelativePath, long Size, DateTime ModifiedUtc, bool OnlineOnly = false);

/// <param name="Files">How many files are on the drive.</param>
/// <param name="Incomplete">There were too many files, or too little time, to look at them all properly.</param>
public sealed record DriveScan(int Files, IReadOnlyList<PcFolder> PcFolders, IReadOnlyList<DriveFile> NewerOnDrive, IReadOnlyList<DriveFile> OnlyOnDrive, bool Incomplete)
{
    private const int FewestFiles = 5;

    public bool IsEmpty => Files == 0;

    /// <summary>What the PC doesn't have, or only has an older version of.</summary>
    public IReadOnlyList<DriveFile> WorthCopying { get; } = [.. NewerOnDrive, .. OnlyOnDrive];

    /// <summary>
    /// Folders worth backing up, because the drive has copies of them but they aren't chosen. One file that has been
    /// edited since is enough, as the drive's copy is out of date.
    /// </summary>
    public IReadOnlyList<PcFolder> Suggestions { get; } = PcFolders.Where(f => !f.Covered && (f.Files >= FewestFiles || f.NewerOnPc > 0)).ToList();
}

/// <summary>
/// Looks at files already on a drive, for example copies made by hand, and compares them with this PC. Nothing on
/// the drive is changed. How files are paired is explained in <see cref="DriveMatcher"/>.
/// </summary>
public static class DriveContents
{
    public const string BroughtBackFolder = "From your backup drive";

    private static readonly TimeSpan TimeForReading = TimeSpan.FromSeconds(45);

    private static readonly string[] Ignored = ["Backup Backup", "System Volume Information", "$RECYCLE.BIN", "FOUND.*", ".Trashes", ".Spotlight-V100", ".fseventsd", "Windows", "Program Files*", "ProgramData", "AppData"];

    /// <summary>Old copies of Windows are deleted without asking, so nothing should count as being on this PC because of one.</summary>
    private static readonly string[] IgnoredOnPc = [.. Ignored, "Windows.old*", "$*"];

    public static DriveScan Scan(string driveRoot, IReadOnlyList<string> pcPlaces, IReadOnlyList<string> chosenFolders, CancellationToken cancel, int mostFiles = 300_000, TimeSpan? timeForReading = null)
    {
        var onDrive = new List<DriveFile>();
        var incomplete = !Collect(driveRoot, driveRoot, onDrive, mostFiles, [], Ignored, cancel);
        if (onDrive.Count == 0)
        {
            return new DriveScan(0, [], [], [], incomplete);
        }

        var chosen = chosenFolders.Select(PathNames.Normalise).ToList();
        var places = pcPlaces.Where(Directory.Exists).Select(PathNames.Normalise).ToList();
        places = places.Concat(chosen.Where(c => Directory.Exists(c) && !IsInAny(c, places))).Distinct(PathNames.Comparer).ToList();
        var onPc = new List<DriveFile>();
        foreach (var place in places)
        {
            var found = new List<DriveFile>();
            incomplete |= !Collect(place, place, found, mostFiles, places.Where(p => p != place).Append(PathNames.Normalise(driveRoot)).ToList(), IgnoredOnPc, cancel);
            onPc.AddRange(found);
        }

        var matcher = new DriveMatcher(onPc, path => IsInAny(path, chosen), timeForReading ?? TimeForReading, cancel);
        var pairs = matcher.Pair(onDrive);

        // Several old copies of a file on the drive count once, and the best of them decides how it compares.
        var matched = pairs.Values.GroupBy(p => p.Pc.Path, PathNames.Comparer)
            .ToDictionary(g => g.Key, g => g.Any(p => p.Match == Match.NewerOnDrive) ? Match.NewerOnDrive : g.Any(p => p.Match == Match.Same) ? Match.Same : Match.NewerOnPc, PathNames.Comparer);
        var folders = new List<PcFolder>();
        foreach (var group in matched.Keys.Where(f => IsInAny(f, chosen)).GroupBy(f => chosen.Where(c => PathNames.IsSameOrInside(f, c)).MaxBy(c => c.Length)!, PathNames.Comparer))
        {
            folders.Add(Count(group.Key, true, group, matched));
        }

        foreach (var place in places)
        {
            var files = matched.Keys.Where(f => !IsInAny(f, chosen) && places.Where(p => PathNames.IsSameOrInside(f, p)).MaxBy(p => p.Length) == place).ToList();
            Divide(place, files, places, chosen, isPlace: true, (folder, inside) => folders.Add(Count(folder, false, inside, matched)));
        }

        return new DriveScan(
            onDrive.Count,
            folders.OrderByDescending(f => f.Files).ToList(),
            onDrive.Where(f => pairs.TryGetValue(f, out var pair) && pair.Match == Match.NewerOnDrive).ToList(),
            onDrive.Where(f => !pairs.ContainsKey(f)).ToList(),
            incomplete || matcher.RanOutOfTime);
    }

    private static PcFolder Count(string folder, bool covered, IEnumerable<string> files, Dictionary<string, Match> matched)
    {
        var counts = files.CountBy(f => matched[f]).ToDictionary();
        return new PcFolder(folder, covered, counts.GetValueOrDefault(Match.Same), counts.GetValueOrDefault(Match.NewerOnPc), counts.GetValueOrDefault(Match.NewerOnDrive));
    }

    /// <summary>
    /// Finds the folders these files are in, as few as possible without including a whole user folder or drive, or
    /// anything already chosen. Files loose in one of those places can't be suggested without the rest of it.
    /// </summary>
    private static void Divide(string folder, List<string> files, List<string> places, List<string> chosen, bool isPlace, Action<string, List<string>> found)
    {
        var inside = files.GroupBy(f => FirstFolder(folder, f), PathNames.Comparer).ToList();
        var loose = inside.Any(g => g.Key.Length == 0);
        var holdsOthers = isPlace || chosen.Concat(places).Any(c => PathNames.IsSameOrInside(c, folder));
        if (!holdsOthers && (loose || inside.Count != 1))
        {
            found(folder, files);
            return;
        }

        foreach (var group in inside.Where(g => g.Key.Length > 0 && FolderSuggestions.IsPersonalFolder(g.Key)))
        {
            Divide(Path.Combine(folder, group.Key), group.ToList(), places, chosen, isPlace: false, found);
        }
    }

    private static string FirstFolder(string folder, string file) => TopFolder(Path.GetRelativePath(folder, file));

    private static bool IsInAny(string path, List<string> folders) => folders.Any(f => PathNames.IsSameOrInside(path, f));

    /// <summary>
    /// Copies files to this PC without replacing anything. A file that's already there with the same size and date
    /// is skipped; a different one is kept and the copy gets a new name.
    /// </summary>
    public static (int Copied, List<FileProblem> Problems) CopyToPc(IEnumerable<DriveFile> files, string destination, CancellationToken cancel)
    {
        var copied = 0;
        var problems = new List<FileProblem>();
        foreach (var file in files)
        {
            cancel.ThrowIfCancellationRequested();
            var target = PathNames.ToFullPath(destination, PathNames.ToKey(file.RelativePath));
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var folder = Path.GetDirectoryName(target)!;
                var name = target;
                for (var n = 1; File.Exists(name); n++)
                {
                    var existing = new FileInfo(name);
                    if (existing.Length == file.Size && (existing.LastWriteTimeUtc - file.ModifiedUtc).Duration() <= ChangeFinder.TimeTolerance)
                    {
                        name = null;
                        break;
                    }

                    name = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(target)} ({n + 1}){Path.GetExtension(target)}");
                }

                if (name is null)
                {
                    continue;
                }

                var partial = name + ".copying";
                try
                {
                    using (var input = File.OpenRead(file.Path))
                    using (var output = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        input.CopyTo(output);
                        output.Flush(flushToDisk: true);
                    }

                    File.SetLastWriteTimeUtc(partial, file.ModifiedUtc);
                    File.Move(partial, name);
                }
                catch
                {
                    File.Delete(partial);
                    throw;
                }

                copied++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                problems.Add(new FileProblem(e is UnauthorizedAccessException ? ProblemKind.NoPermission : ProblemKind.CouldNotSave, file.Path));
            }
        }

        return (copied, problems);
    }

    private static string TopFolder(string relative)
    {
        var slash = relative.IndexOfAny(['/', '\\']);
        return slash < 0 ? "" : relative[..slash];
    }

    /// <summary>Lists files, skipping system folders and links. Returns false if it had to stop at the limit.</summary>
    /// <param name="elsewhere">Places looked at separately. They're skipped, and so is a folder that holds one, such as "C:\Users".</param>
    private static bool Collect(string root, string folder, List<DriveFile> into, int mostFiles, List<string> elsewhere, string[] ignored, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        List<FileSystemInfo> items;
        try
        {
            items = new DirectoryInfo(folder).EnumerateFileSystemInfos().ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return true;
        }

        foreach (var item in items)
        {
            if (into.Count >= mostFiles)
            {
                return false;
            }

            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint) && item.LinkTarget is not null)
            {
                continue;
            }

            if (item is DirectoryInfo child)
            {
                if (Scanner.Matches(ignored, child.Name) || (child.Attributes.HasFlag(FileAttributes.Hidden) && child.Attributes.HasFlag(FileAttributes.System))
                    || elsewhere.Any(e => PathNames.IsSameOrInside(e, child.FullName)))
                {
                    continue;
                }

                if (!Collect(root, child.FullName, into, mostFiles, elsewhere, ignored, cancel))
                {
                    return false;
                }
            }
            else if (item is FileInfo file && !Scanner.Matches(["desktop.ini", "thumbs.db", ".ds_store", "._*"], file.Name))
            {
                into.Add(new DriveFile(file.FullName, Path.GetRelativePath(root, file.FullName), file.Length, file.LastWriteTimeUtc, Scanner.IsOnlineOnly(file)));
            }
        }

        return true;
    }
}
