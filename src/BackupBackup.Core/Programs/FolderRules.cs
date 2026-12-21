using BackupBackup.Core.Storage;

namespace BackupBackup.Core.Programs;

public enum FolderProblem
{
    Missing,
    WholeDrive,
    OnBackupDrive,
    BelongsToWindows,
    ProgramData,
    AlreadyIncluded,
}

/// <summary>Stops folders being chosen that would make a bad backup.</summary>
public static class FolderRules
{
    /// <param name="windowsFolders">Folders such as "C:\Windows" and "C:\Program Files".</param>
    /// <param name="appDataFolder">Holds sign-ins and working files that shouldn't be copied wholesale.</param>
    public static FolderProblem? Check(string folder, string? backupDrive, IEnumerable<string> windowsFolders, string? appDataFolder, IEnumerable<string> alreadyChosen)
    {
        if (!Directory.Exists(folder))
        {
            return FolderProblem.Missing;
        }

        if (backupDrive is not null && PathNames.IsSameOrInside(folder, backupDrive))
        {
            return FolderProblem.OnBackupDrive;
        }

        if (Path.GetPathRoot(Path.GetFullPath(folder)) is { } root && PathNames.IsSameOrInside(root, folder))
        {
            return FolderProblem.WholeDrive;
        }

        if (windowsFolders.Any(w => PathNames.IsSameOrInside(folder, w)))
        {
            return FolderProblem.BelongsToWindows;
        }

        // Covers AppData itself and anything around it, such as the whole user folder.
        if (appDataFolder is not null && (PathNames.IsSameOrInside(folder, appDataFolder) || PathNames.IsSameOrInside(appDataFolder, folder)))
        {
            return FolderProblem.ProgramData;
        }

        return alreadyChosen.Any(c => PathNames.IsSameOrInside(folder, c)) ? FolderProblem.AlreadyIncluded : null;
    }
}
