using System.Diagnostics;

namespace BackupBackup.Tests;

/// <summary>Kills a real process at every step of saving a file, then checks what's left on the drive.</summary>
public sealed class CrashTests : IDisposable
{
    private static readonly DateTime Later = new(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly TestFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    public static TheoryData<string, int, int> Steps()
    {
        var data = new TheoryData<string, int, int>();
        foreach (var step in new[] { "created", "part copied", "copied", "checked", "recorded", "old copy set aside", "placed", "noted" })
        {
            data.Add(step, 0, 1);
            data.Add(step, 1, 1);
            data.Add(step, 1, 4);
            data.Add(step, 3, 4);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Steps))]
    public void A_good_copy_survives_a_crash_and_the_next_backup_finishes(string step, int passes, int atOnce)
    {
        string[] names = ["a.txt", "b.txt", "c.txt", "d.txt", "e.txt"];
        foreach (var name in names)
        {
            _folders.Write(name, "old " + name);
        }

        Assert.True(_folders.Run().EverythingSaved);
        foreach (var name in names)
        {
            _folders.Write(name, "new " + name, Later);
        }

        Crash(step, passes, atOnce);

        // Straight after the crash, every file still has a complete copy somewhere on the drive.
        foreach (var name in names)
        {
            var copies = Directory.EnumerateFiles(_folders.Store.Folder, "*", SearchOption.AllDirectories)
                .Where(f => !f.Contains(".data"))
                .Select(File.ReadAllText).ToList();
            Assert.True(copies.Contains("old " + name) || copies.Contains("new " + name), $"No good copy of {name}");
        }

        Assert.True(_folders.Run().EverythingSaved);
        foreach (var name in names)
        {
            Assert.Equal("new " + name, _folders.ReadSaved(name));
            Assert.Equal("old " + name, File.ReadAllText(Assert.Single(_folders.Store.OlderVersionsOf("Documents/" + name))));
        }

        Assert.Empty(Directory.EnumerateFiles(_folders.Store.IncomingFolder));
        Assert.Equal(0, _folders.Run().FilesToSave);
    }

    [Theory]
    [InlineData("part copied")]
    [InlineData("checked")]
    [InlineData("placed")]
    public void A_crash_in_the_first_backup_never_leaves_part_of_a_file(string step)
    {
        _folders.Write("a.txt", "a");
        _folders.Write("b.txt", "b");

        Crash(step, 1, atOnce: 1);

        Assert.All(_folders.Store.ListFiles(), f => Assert.Equal(Path.GetFileNameWithoutExtension(f.FullPath), File.ReadAllText(f.FullPath)));
        Assert.True(_folders.Run().EverythingSaved);
        Assert.Equal("b", _folders.ReadSaved("b.txt"));
    }

    private void Crash(string step, int passes, int atOnce)
    {
        var host = Path.Combine(AppContext.BaseDirectory, "BackupBackup.CrashHost.dll");
        using var process = Process.Start(new ProcessStartInfo("dotnet", [host, _folders.Source, _folders.Store.Folder, step, passes.ToString(), atOnce.ToString()])
        {
            RedirectStandardError = true,
        })!;
        Assert.True(process.WaitForExit(30_000), "The crash host didn't stop.");
        Assert.NotEqual(0, process.ExitCode);
        Assert.DoesNotContain("Unhandled exception", process.StandardError.ReadToEnd());
    }
}
