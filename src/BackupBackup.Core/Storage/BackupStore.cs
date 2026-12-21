using System.Text.Json;
using BackupBackup.Core.Engine;
using BackupBackup.Core.Security;

namespace BackupBackup.Core.Storage;

/// <summary>Identifies one person's backup on a drive.</summary>
public sealed record StoreInfo(int Format, Guid Id, Guid OwnerId, string ComputerName, string UserName, DateTime CreatedUtc, BackupLock? Lock);

/// <summary>Records where a folder on the drive came from, so it can be put back.</summary>
/// <param name="InProfile">The path within the person's own folder, or null if it was somewhere else.</param>
public sealed record SavedSource(string DriveFolder, string OriginalPath, SourceKind Kind, string? KnownFolder, string? InProfile, string? Program);

public sealed record StoredFile(string Key, string FullPath, long StoredSize, DateTime ModifiedUtc);

/// <summary>One person's backup on a drive: where things are kept and how they are named.</summary>
public sealed class BackupStore
{
    public const string TopFolderName = "Backup Backup";
    public const int CurrentFormat = 1;

    private BackupStore(string folder, StoreInfo info)
    {
        Folder = folder;
        Info = info;
    }

    public string Folder { get; }

    public StoreInfo Info { get; }

    public bool IsLocked => Info.Lock is not null;

    public string FilesFolder => Path.Combine(Folder, "Files");

    public string OlderVersionsFolder => Path.Combine(Folder, "Older versions");

    public string DataFolder => Path.Combine(Folder, ".data");

    public string IncomingFolder => Path.Combine(DataFolder, "incoming");

    private string InfoPath => Path.Combine(DataFolder, "backup.json");

    private string SourcesPath => Path.Combine(DataFolder, "sources.json");

    public static BackupStore Create(string driveRoot, Guid ownerId, string computerName, string userName, BackupLock? backupLock = null)
    {
        var top = Path.Combine(driveRoot, TopFolderName);
        var name = PathNames.SafeFolderName($"{computerName} ({userName})");
        var folder = Path.Combine(top, name);
        for (var n = 2; Directory.Exists(folder) || File.Exists(folder); n++)
        {
            folder = Path.Combine(top, $"{name} {n}");
        }

        var store = new BackupStore(folder, new StoreInfo(CurrentFormat, Guid.NewGuid(), ownerId, computerName, userName, DateTime.UtcNow, backupLock));
        Directory.CreateDirectory(store.FilesFolder);
        Directory.CreateDirectory(store.IncomingFolder);
        Hide(store.DataFolder);
        AtomicFile.Write(store.InfoPath, JsonSerializer.Serialize(store.Info, CoreJson.Readable));
        return store;
    }

    /// <summary>Lists the backups on a drive. Folders that aren't backups are ignored.</summary>
    public static IReadOnlyList<BackupStore> FindAll(string driveRoot)
    {
        var top = Path.Combine(driveRoot, TopFolderName);
        try
        {
            return Directory.Exists(top)
                ? Directory.EnumerateDirectories(top).Select(TryOpen).OfType<BackupStore>().OrderBy(s => s.Folder, PathNames.Comparer).ToList()
                : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public static BackupStore? TryOpen(string folder)
    {
        try
        {
            var path = Path.Combine(folder, ".data", "backup.json");
            var info = AtomicFile.Read(path, text => JsonSerializer.Deserialize<StoreInfo>(text, CoreJson.Readable));
            return info is { Format: >= 1 } ? new BackupStore(folder, info) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public bool IsReachable()
    {
        try
        {
            return File.Exists(InfoPath) || File.Exists(InfoPath + ".old");
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Holds the drive for this program. Windows lets go of it by itself if the program crashes.</summary>
    public IDisposable Reserve()
    {
        try
        {
            return new FileStream(Path.Combine(Path.GetDirectoryName(Folder)!, ".in-use"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException e) when (IsReachable())
        {
            throw new DriveBusyException(e);
        }
        catch (IOException e)
        {
            throw new DriveUnpluggedException(e);
        }
    }

    public string PathFor(string key) => PathNames.ToFullPath(FilesFolder, StoredName(key));

    public string StoredName(string key) => IsLocked ? key + EncryptedFile.Extension : key;

    public long StoredSize(long plainSize) => IsLocked ? EncryptedFile.StoredSize(plainSize) : plainSize;

    public IEnumerable<StoredFile> ListFiles() => List(FilesFolder);

    public IEnumerable<StoredFile> ListOlderVersions() => List(OlderVersionsFolder);

    /// <summary>Older versions of one file, newest first.</summary>
    public IReadOnlyList<string> OlderVersionsOf(string key)
    {
        var full = PathNames.ToFullPath(OlderVersionsFolder, StoredName(key));
        var folder = Path.GetDirectoryName(full)!;
        var name = Path.GetFileName(full);
        return !Directory.Exists(folder)
            ? []
            : Directory.EnumerateFiles(folder)
                .Where(f => PathNames.IsVersionOf(Path.GetFileName(f), name))
                .OrderByDescending(f => PathNames.VersionOrder(Path.GetFileName(f), name), StringComparer.Ordinal)
                .ToList();
    }

    /// <summary>Counts the newest copy of each file. Sizes are of the files themselves, without the password protection.</summary>
    public BackupTotals Totals()
    {
        int files = 0;
        long bytes = 0;
        foreach (var file in ListFiles())
        {
            files++;
            bytes += IsLocked ? EncryptedFile.PlainSize(file.StoredSize) : file.StoredSize;
        }

        return new BackupTotals(files, bytes, CheckProgress.LastCheckedUtc(this));
    }

    public long OlderVersionsSize() => ListOlderVersions().Sum(f => f.StoredSize);

    /// <summary>Removes every older version. The newest copies in "Files" are never touched.</summary>
    public void ClearOlderVersions()
    {
        if (Directory.Exists(OlderVersionsFolder))
        {
            Directory.Delete(OlderVersionsFolder, recursive: true);
        }
    }

    public IReadOnlyList<SavedSource> ReadSources() =>
        AtomicFile.Read(SourcesPath, text => JsonSerializer.Deserialize<List<SavedSource>>(text, CoreJson.Readable)) ?? [];

    /// <summary>Adds to the record rather than replacing it, because removed folders stay on the drive.</summary>
    public void RememberSources(IEnumerable<BackupSource> sources, string? profileFolder)
    {
        var known = ReadSources().ToDictionary(s => s.DriveFolder, PathNames.Comparer);
        var changed = false;
        foreach (var source in sources)
        {
            var inProfile = profileFolder is not null && PathNames.IsSameOrInside(source.Path, profileFolder)
                ? PathNames.ToKey(Path.GetRelativePath(profileFolder, source.Path))
                : null;
            var saved = new SavedSource(source.DriveFolder, source.Path, source.Kind, source.KnownFolder, inProfile, source.Program);
            changed |= !known.TryGetValue(saved.DriveFolder, out var before) || before != saved;
            known[saved.DriveFolder] = saved;
        }

        if (changed)
        {
            AtomicFile.Write(SourcesPath, JsonSerializer.Serialize(known.Values.OrderBy(s => s.DriveFolder, PathNames.Comparer), CoreJson.Readable));
        }
    }

    private IEnumerable<StoredFile> List(string folder)
    {
        if (!Directory.Exists(folder))
        {
            yield break;
        }

        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", options))
        {
            var key = PathNames.ToKey(Path.GetRelativePath(folder, file.FullName));
            if (IsLocked)
            {
                if (!key.EndsWith(EncryptedFile.Extension, PathNames.Comparison))
                {
                    continue;
                }

                key = key[..^EncryptedFile.Extension.Length];
            }

            yield return new StoredFile(key, file.FullName, file.Length, file.LastWriteTimeUtc);
        }
    }

    private static void Hide(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            File.SetAttributes(folder, File.GetAttributes(folder) | FileAttributes.Hidden);
        }
    }
}
