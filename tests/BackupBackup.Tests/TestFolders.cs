using BackupBackup.Core.Engine;
using BackupBackup.Core.Security;
using BackupBackup.Core.Storage;

namespace BackupBackup.Tests;

/// <summary>A stand-in PC folder and backup drive, removed afterwards.</summary>
public sealed class TestFolders : IDisposable
{
    public TestFolders(BackupLock? backupLock = null)
    {
        Root = Path.Combine(Path.GetTempPath(), "backup-backup-tests", Guid.NewGuid().ToString("N"));
        Source = Path.Combine(Root, "pc", "Documents");
        Drive = Path.Combine(Root, "drive");
        Directory.CreateDirectory(Source);
        Directory.CreateDirectory(Drive);
        Store = BackupStore.Create(Drive, Guid.NewGuid(), "TEST-PC", "Sam", backupLock);
    }

    public string Root { get; }

    public string Source { get; }

    public string Drive { get; }

    public BackupStore Store { get; }

    public IReadOnlyList<BackupSource> Sources => [new BackupSource("Documents", Source, KnownFolder: "Documents")];

    public static EngineOptions Options => new() { SpaceToLeaveFree = 0, RetryDelay = TimeSpan.Zero };

    public void Write(string name, string text, DateTime? modified = null)
    {
        var path = Path.Combine(Source, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, modified ?? new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    public string ReadSaved(string name) => File.ReadAllText(Path.Combine(Store.FilesFolder, "Documents", name));

    public BackupResult Run(EngineOptions? options = null, byte[]? dataKey = null, bool saveUnusualChanges = false, CancellationToken cancel = default) =>
        new BackupEngine(Store, options ?? Options, dataKey).Run(Sources, saveUnusualChanges: saveUnusualChanges, cancel: cancel);

    public void Dispose() => Directory.Delete(Root, recursive: true);
}
