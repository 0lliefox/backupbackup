using System.Text;
using BackupBackup.Core;
using BackupBackup.Core.Engine;
using BackupBackup.Core.Security;

namespace BackupBackup.Tests;

public sealed class BackupCheckTests : IDisposable
{
    private readonly TestFolders _folders = new();
    private DateTime _now = DateTime.Now;

    public void Dispose() => _folders.Dispose();

    private EngineOptions Options => TestFolders.Options with { Now = () => _now };

    private void MonthPasses() => _now = _now.AddDays(31);

    private void Damage(string name)
    {
        var path = _folders.Store.PathFor("Documents/" + name);
        var bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 0xFF;
        var time = File.GetLastWriteTimeUtc(path);
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, time);
    }

    private BackupResult RunAt(DateTime utcNow, byte[]? key = null, CancellationToken cancel = default) =>
        new BackupEngine(_folders.Store, Options with { Now = () => utcNow.ToLocalTime() }, key).Run(_folders.Sources, cancel: cancel);

    [Fact]
    public void Nothing_is_checked_until_a_month_has_passed()
    {
        _folders.Write("letter.txt", "hello");
        _folders.Run(Options);
        Damage("letter.txt");

        var result = RunAt(DateTime.UtcNow.AddDays(10));

        Assert.Equal(0, result.FilesVerified);
        Assert.True(result.EverythingSaved);
    }

    [Fact]
    public void A_damaged_copy_is_saved_again_from_the_pc_and_said_so()
    {
        _folders.Write("letter.txt", "hello");
        _folders.Write("photo.jpg", "beach");
        _folders.Run(Options);
        Damage("photo.jpg");

        var result = RunAt(DateTime.UtcNow.AddDays(31));

        Assert.Equal((BackupOutcome.Finished, 2, 1), (result.Outcome, result.FilesVerified, result.FilesRepaired));
        Assert.Empty(result.Problems);
        Assert.False(result.EverythingSaved);
        Assert.Equal("beach", _folders.ReadSaved("photo.jpg"));
        Assert.Empty(_folders.Store.OlderVersionsOf("Documents/photo.jpg"));
        Assert.Contains("saved again", Wording.ForOutcome(result).Detail);
        Assert.Equal(0, RunAt(DateTime.UtcNow.AddDays(32)).FilesVerified);
    }

    [Fact]
    public void A_damaged_copy_the_pc_no_longer_has_is_reported_and_kept()
    {
        _folders.Write("photo.jpg", "beach");
        _folders.Run(Options);
        File.Delete(Path.Combine(_folders.Source, "photo.jpg"));
        Damage("photo.jpg");

        var result = RunAt(DateTime.UtcNow.AddDays(31));

        Assert.Equal(ProblemKind.Damaged, Assert.Single(result.Problems).Kind);
        Assert.True(File.Exists(_folders.Store.PathFor("Documents/photo.jpg")));
        Assert.Equal("Some saved files are damaged", Wording.ForOutcome(result).Title);
    }

    [Fact]
    public void Repairing_keeps_the_genuine_older_versions()
    {
        _folders.Write("photo.jpg", "first");
        _folders.Run(Options);
        _folders.Write("photo.jpg", "second", new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));
        _folders.Run(Options);
        Damage("photo.jpg");

        Assert.Equal(1, RunAt(DateTime.UtcNow.AddDays(31)).FilesRepaired);

        Assert.Equal("second", _folders.ReadSaved("photo.jpg"));
        Assert.Equal("first", File.ReadAllText(Assert.Single(_folders.Store.OlderVersionsOf("Documents/photo.jpg"))));
    }

    [Fact]
    public void A_damaged_copy_of_a_file_since_changed_is_not_mistaken_for_it()
    {
        _folders.Write("letter.txt", "first");
        _folders.Run(Options);
        Damage("letter.txt");
        _folders.Write("letter.txt", "second", new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));

        var result = RunAt(DateTime.UtcNow.AddDays(31));

        // The changed file is saved as normal, and the check then finds nothing wrong with the new copy.
        Assert.Equal((1, 0), (result.FilesReplaced, result.FilesRepaired));
        Assert.Equal("second", _folders.ReadSaved("letter.txt"));
    }

    [Fact]
    public void Stopping_the_check_keeps_the_backup_and_carries_on_next_time()
    {
        for (var n = 0; n < 500; n++)
        {
            _folders.Write($"{n:000}.txt", $"{n}");
        }

        _folders.Run(Options);
        using var cancel = new CancellationTokenSource();
        var seen = 0;
        var options = Options with
        {
            Now = () => DateTime.Now.AddDays(31),
        };
        var progress = new Progress(p =>
        {
            if (p.Phase == BackupPhase.Verifying && ++seen == 300)
            {
                cancel.Cancel();
            }
        });

        var first = new BackupEngine(_folders.Store, options).Run(_folders.Sources, progress, cancel: cancel.Token);
        var second = new BackupEngine(_folders.Store, options).Run(_folders.Sources);

        Assert.Equal(BackupOutcome.Finished, first.Outcome);
        Assert.InRange(first.FilesVerified, 250, 300);
        Assert.InRange(first.FilesVerified + second.FilesVerified, 500, 501);
    }

    [Fact]
    public void Password_protected_backups_are_checked_too()
    {
        var (backupLock, key, _) = BackupLock.Create("secret", iterations: 1000);
        using var folders = new TestFolders(backupLock);
        folders.Write("letter.txt", "private");
        new BackupEngine(folders.Store, Options, key).Run(folders.Sources);
        var path = folders.Store.PathFor("Documents/letter.txt");
        var bytes = File.ReadAllBytes(path);
        bytes[25] ^= 1;
        File.WriteAllBytes(path, bytes);

        var result = new BackupEngine(folders.Store, Options with { Now = () => DateTime.Now.AddDays(31) }, key).Run(folders.Sources);

        Assert.Equal(1, result.FilesRepaired);
        using var reader = EncryptedFile.CreateReader(new MemoryStream(File.ReadAllBytes(path)), key);
        Assert.Equal("private", new StreamReader(reader, Encoding.UTF8).ReadToEnd());
    }

    private sealed class Progress(Action<BackupProgress> report) : IProgress<BackupProgress>
    {
        public void Report(BackupProgress value) => report(value);
    }
}
