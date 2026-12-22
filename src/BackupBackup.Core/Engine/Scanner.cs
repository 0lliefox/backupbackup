using System.IO.Enumeration;
using BackupBackup.Core.Storage;

namespace BackupBackup.Core.Engine;

/// <summary>Finds the files in the chosen folders.</summary>
public static class Scanner
{
    // Set by OneDrive and similar on files whose contents aren't on the PC yet.
    private const FileAttributes RecallOnOpen = (FileAttributes)0x40000;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x400000;

    // Includes this app's own shortcut, which every update rewrites.
    private static readonly string[] SkippedFiles = ["desktop.ini", "thumbs.db", ".ds_store", "~$*", "*.lrcat.lock", "Backup Backup.lnk"];

    // Lightroom rebuilds these by itself, and they can be larger than the photos.
    private static readonly string[] SkippedFolders =
        ["$RECYCLE.BIN", "System Volume Information", "* Previews.lrdata", "* Smart Previews.lrdata", "* Helper.lrdata"];

    public static (List<SourceFile> Files, List<FileProblem> Problems) Scan(IReadOnlyList<BackupSource> sources, CancellationToken cancel)
    {
        var files = new List<SourceFile>();
        var problems = new List<FileProblem>();
        var folderRoots = sources.Where(s => s.Kind == SourceKind.Folder).Select(s => PathNames.Normalise(s.Path)).ToHashSet(PathNames.Comparer);
        foreach (var source in sources)
        {
            var root = new DirectoryInfo(source.Path);
            if (root.Exists)
            {
                Walk(source, root, "", folderRoots, files, problems, cancel);
            }
            else if (source.Kind == SourceKind.Folder)
            {
                // Never treated as empty: a missing folder is something the person needs to know about.
                problems.Add(new FileProblem(ProblemKind.FolderMissing, source.Path));
            }
        }

        return (files, problems);
    }

    private static void Walk(
        BackupSource source, DirectoryInfo folder, string relative, HashSet<string> folderRoots,
        List<SourceFile> files, List<FileProblem> problems, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        List<FileSystemInfo> items;
        try
        {
            items = folder.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            problems.Add(new FileProblem(Describe(e), folder.FullName, source.Program));
            return;
        }

        foreach (var item in items)
        {
            var itemRelative = PathNames.Combine(relative, item.Name);
            try
            {
                // Links lead somewhere else and can go round in circles. OneDrive items aren't links.
                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint) && item.LinkTarget is not null)
                {
                    continue;
                }

                var isFolder = item is DirectoryInfo;
                if (Matches(isFolder ? SkippedFolders : SkippedFiles, item.Name) || source.Include?.Invoke(itemRelative, isFolder) == false)
                {
                    continue;
                }

                if (item is DirectoryInfo child)
                {
                    // A chosen folder inside another chosen folder is saved once, under its own name.
                    if (!folderRoots.Contains(PathNames.Normalise(child.FullName)))
                    {
                        Walk(source, child, itemRelative, folderRoots, files, problems, cancel);
                    }
                }
                else if (item is FileInfo file)
                {
                    files.Add(new SourceFile(PathNames.Combine(source.DriveFolder, itemRelative), file.FullName, file.Length, file.LastWriteTimeUtc, IsOnlineOnly(file), source.Program));
                }
            }
            catch (FileNotFoundException)
            {
                // Deleted while we were looking.
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                problems.Add(new FileProblem(Describe(e), item.FullName, source.Program));
            }
        }
    }

    private static ProblemKind Describe(Exception e) =>
        e is UnauthorizedAccessException ? ProblemKind.NoPermission : DiskTrouble.IsCause(e) ? ProblemKind.DiskFailing : ProblemKind.CouldNotRead;

    /// <summary>Kept in OneDrive or similar, with only its name on this PC. Opening it would download it.</summary>
    internal static bool IsOnlineOnly(FileInfo file) => (file.Attributes & (RecallOnOpen | RecallOnDataAccess)) != 0;

    internal static bool Matches(IEnumerable<string> patterns, string name) =>
        patterns.Any(p => FileSystemName.MatchesSimpleExpression(p, name, ignoreCase: true));
}
