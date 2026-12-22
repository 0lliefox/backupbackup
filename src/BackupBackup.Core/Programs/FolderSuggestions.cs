using BackupBackup.Core.Engine;
using BackupBackup.Core.Storage;

namespace BackupBackup.Core.Programs;

/// <summary>A folder that looks like it holds someone's own files but isn't being backed up.</summary>
public sealed record SuggestedFolder(string Path, int Files, long Bytes);

/// <summary>
/// Looks for documents, photos and recordings outside the chosen folders. It only looks in places people put
/// things themselves, and ignores folders that mostly hold a program's files.
/// </summary>
public static class FolderSuggestions
{
    private const int FewestFiles = 5;
    private const int MostFilesToCount = 20_000;
    private const int MostDepth = 8;

    private static readonly HashSet<string> Personal = new(StringComparer.OrdinalIgnoreCase)
    {
        ".doc", ".docx", ".odt", ".rtf", ".pages", ".pdf", ".txt", ".xls", ".xlsx", ".ods", ".csv", ".ppt", ".pptx", ".pub",
        ".jpg", ".jpeg", ".png", ".heic", ".tif", ".tiff", ".raw", ".cr2", ".cr3", ".nef", ".arw", ".dng", ".psd", ".ai", ".indd",
        ".mp4", ".mov", ".avi", ".m4v", ".mts", ".mp3", ".m4a", ".wav", ".flac", ".pst", ".ged",
    };

    private static readonly string[] NotPersonal =
    [
        ".*", "$*", "AppData", "Application Data", "Local Settings", "Windows*", "Program Files*", "ProgramData", "Users", "PerfLogs", "Recovery",
        "System Volume Information", "MSOCache", "Intel", "AMD", "NVIDIA*", "Drivers", "Steam*", "Epic Games", "XboxGames", "Games", "Saved Games",
        "Contacts", "Favorites", "Links", "Searches", "3D Objects", "node_modules", "MicrosoftEdgeBackups", BackupStore.TopFolderName,
    ];

    /// <param name="places">Folders to look inside, such as the person's own folder. They aren't suggested themselves.</param>
    public static IReadOnlyList<SuggestedFolder> Find(IEnumerable<string> places, IReadOnlyList<string> chosenFolders, CancellationToken cancel = default)
    {
        var found = new List<SuggestedFolder>();
        foreach (var place in places)
        {
            LookInside(place, chosenFolders, found, depth: 0, cancel);
        }

        return found.DistinctBy(f => PathNames.Normalise(f.Path), PathNames.Comparer).OrderByDescending(f => f.Files).ToList();
    }

    /// <summary>Whether a file is a kind people make or keep themselves, going by the end of its name.</summary>
    internal static bool IsPersonal(string file) => Personal.Contains(Path.GetExtension(file));

    /// <summary>Whether a folder's name suggests it's someone's own, rather than Windows' or a program's.</summary>
    internal static bool IsPersonalFolder(string name) => !Scanner.Matches(NotPersonal, name);

    private static void LookInside(string place, IReadOnlyList<string> chosen, List<SuggestedFolder> found, int depth, CancellationToken cancel)
    {
        foreach (var folder in Items(place).OfType<DirectoryInfo>())
        {
            cancel.ThrowIfCancellationRequested();
            if (IsSkipped(folder) || chosen.Any(c => PathNames.IsSameOrInside(folder.FullName, c)))
            {
                continue;
            }

            if (chosen.Any(c => PathNames.IsSameOrInside(c, folder.FullName)))
            {
                // Part of this is chosen already, as with OneDrive holding Documents, so look at the rest of it.
                if (depth < 2)
                {
                    LookInside(folder.FullName, chosen, found, depth + 1, cancel);
                }

                continue;
            }

            var count = new Counter();
            Count(folder, count, 0, cancel);
            if (count.Personal >= FewestFiles && count.Personal * 5 >= count.All)
            {
                found.Add(new SuggestedFolder(folder.FullName, count.Personal, count.Bytes));
            }
        }
    }

    private static void Count(DirectoryInfo folder, Counter count, int depth, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        foreach (var item in Items(folder.FullName))
        {
            if (count.All >= MostFilesToCount)
            {
                return;
            }

            if (item is FileInfo file)
            {
                count.All++;
                if (IsPersonal(file.Name))
                {
                    count.Personal++;
                    count.Bytes += file.Length;
                }
            }
            else if (item is DirectoryInfo inner && depth < MostDepth && !IsSkipped(inner))
            {
                Count(inner, count, depth + 1, cancel);
            }
        }
    }

    private static bool IsSkipped(DirectoryInfo folder) =>
        !IsPersonalFolder(folder.Name)
        || folder.Attributes.HasFlag(FileAttributes.System)
        || folder.Attributes.HasFlag(FileAttributes.Hidden)
        || (folder.Attributes.HasFlag(FileAttributes.ReparsePoint) && folder.LinkTarget is not null);

    private static List<FileSystemInfo> Items(string folder)
    {
        try
        {
            return new DirectoryInfo(folder).EnumerateFileSystemInfos().ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private sealed class Counter
    {
        public int All { get; set; }

        public int Personal { get; set; }

        public long Bytes { get; set; }
    }
}
