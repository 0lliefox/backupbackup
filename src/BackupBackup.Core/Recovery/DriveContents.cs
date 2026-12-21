using BackupBackup.Core.Engine;
using BackupBackup.Core.Storage;

namespace BackupBackup.Core.Recovery;

/// <summary>A folder found on the drive, and where its files seem to be on this PC.</summary>
/// <param name="PcFolder">The folder on this PC that most of its files are in, if any.</param>
/// <param name="Covered">Whether that folder is already being backed up.</param>
public sealed record DriveFolder(string Name, int Files, long Bytes, int OnPc, string? PcFolder, bool Covered);

public sealed record DriveFile(string Path, string RelativePath, long Size, DateTime ModifiedUtc);

/// <param name="Incomplete">There were too many files to look at them all.</param>
public sealed record DriveScan(IReadOnlyList<DriveFolder> Folders, IReadOnlyList<DriveFile> OnlyOnDrive, bool Incomplete)
{
    public bool IsEmpty => Folders.Count == 0;

    public long OnlyOnDriveBytes => OnlyOnDrive.Sum(f => f.Size);

    /// <summary>Folders on this PC that look worth backing up, because the drive has copies of them but they aren't chosen.</summary>
    public IReadOnlyList<DriveFolder> Suggestions => Folders.Where(f => !f.Covered && f.PcFolder is not null && f.OnPc >= Math.Max(5, f.Files / 4)).ToList();
}

/// <summary>
/// Looks at files already on a drive before its first backup, for example copies made by hand, and compares them
/// with this PC. Files are matched by name and size, so this is a guide rather than a guarantee. Nothing on the
/// drive is changed.
/// </summary>
public static class DriveContents
{
    public const string BroughtBackFolder = "From your backup drive";

    private static readonly string[] Ignored = ["Backup Backup", "System Volume Information", "$RECYCLE.BIN", "FOUND.*", ".Trashes", ".Spotlight-V100", ".fseventsd", "Windows", "Program Files*", "ProgramData", "AppData"];

    public static DriveScan Scan(string driveRoot, IReadOnlyList<string> pcPlaces, IReadOnlyList<string> chosenFolders, CancellationToken cancel, int mostFiles = 300_000)
    {
        var onDrive = new List<DriveFile>();
        var incomplete = !Collect(driveRoot, driveRoot, onDrive, mostFiles, cancel);
        if (onDrive.Count == 0)
        {
            return new DriveScan([], [], incomplete);
        }

        // Every file on the PC by name and size, remembering where the first one was found.
        var onPc = new Dictionary<(string, long), string>();
        foreach (var place in pcPlaces.Where(Directory.Exists))
        {
            var found = new List<DriveFile>();
            incomplete |= !Collect(place, place, found, mostFiles, cancel);
            foreach (var file in found)
            {
                onPc.TryAdd((Path.GetFileName(file.Path).ToUpperInvariant(), file.Size), file.Path);
            }
        }

        var folders = new List<DriveFolder>();
        var onlyOnDrive = new List<DriveFile>();
        foreach (var group in onDrive.GroupBy(f => TopFolder(f.RelativePath), PathNames.Comparer))
        {
            var votes = new Dictionary<string, int>(PathNames.Comparer);
            var matched = 0;
            foreach (var file in group)
            {
                if (onPc.TryGetValue((Path.GetFileName(file.Path).ToUpperInvariant(), file.Size), out var pcPath))
                {
                    matched++;
                    if (RootFor(file.RelativePath, group.Key, pcPath) is { } root)
                    {
                        votes[root] = votes.GetValueOrDefault(root) + 1;
                    }
                }
                else
                {
                    onlyOnDrive.Add(file);
                }
            }

            var best = votes.OrderByDescending(v => v.Value).Select(v => v.Key).FirstOrDefault();
            var covered = best is not null && chosenFolders.Any(c => PathNames.IsSameOrInside(best, c));
            folders.Add(new DriveFolder(group.Key.Length == 0 ? "Files at the top of the drive" : group.Key, group.Count(), group.Sum(f => f.Size), matched, best, covered));
        }

        return new DriveScan(folders.OrderByDescending(f => f.Files).ToList(), onlyOnDrive, incomplete);
    }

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

    /// <summary>Works out which PC folder corresponds to the drive folder, by lining up the ends of the two paths.</summary>
    private static string? RootFor(string driveRelative, string driveTop, string pcPath)
    {
        var below = driveTop.Length == 0 ? driveRelative : driveRelative[(driveTop.Length + 1)..];
        var depth = below.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Length;
        var root = pcPath;
        for (var i = 0; i < depth; i++)
        {
            root = Path.GetDirectoryName(root);
            if (root is null)
            {
                return null;
            }
        }

        return root;
    }

    /// <summary>Lists files, skipping system folders and links. Returns false if it had to stop at the limit.</summary>
    private static bool Collect(string root, string folder, List<DriveFile> into, int mostFiles, CancellationToken cancel)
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
                if (Scanner.Matches(Ignored, child.Name) || (child.Attributes.HasFlag(FileAttributes.Hidden) && child.Attributes.HasFlag(FileAttributes.System)))
                {
                    continue;
                }

                if (!Collect(root, child.FullName, into, mostFiles, cancel))
                {
                    return false;
                }
            }
            else if (item is FileInfo file && !Scanner.Matches(["desktop.ini", "thumbs.db", ".ds_store", "._*"], file.Name))
            {
                into.Add(new DriveFile(file.FullName, Path.GetRelativePath(root, file.FullName), file.Length, file.LastWriteTimeUtc));
            }
        }

        return true;
    }
}
