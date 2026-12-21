using BackupBackup.Core.Engine;
using BackupBackup.Core.Storage;

namespace BackupBackup.Tests;

public sealed class BackupEngineTests : IDisposable
{
    private static readonly DateTime Later = new(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly TestFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    [Fact]
    public void Saves_new_files_and_keeps_their_dates()
    {
        _folders.Write("letter.txt", "hello");
        _folders.Write("Trips/2025/plan.txt", "beach");

        var result = _folders.Run();

        Assert.True(result.EverythingSaved);
        Assert.Equal(2, result.FilesSaved);
        Assert.Equal("beach", _folders.ReadSaved("Trips/2025/plan.txt"));
        Assert.Equal(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), File.GetLastWriteTimeUtc(Path.Combine(_folders.Store.FilesFolder, "Documents", "letter.txt")));
    }

    [Fact]
    public void Copies_nothing_when_nothing_has_changed()
    {
        _folders.Write("letter.txt", "hello");
        _folders.Run();

        var result = _folders.Run(TestFolders.Options with { Checkpoint = _ => Assert.Fail("Nothing should be copied.") });

        Assert.Equal(0, result.FilesToSave);
        Assert.True(result.EverythingSaved);
    }

    [Fact]
    public void Replaces_a_changed_file_and_keeps_the_old_one()
    {
        _folders.Write("letter.txt", "first");
        _folders.Run();
        _folders.Write("letter.txt", "second", Later);

        var result = _folders.Run();

        Assert.Equal(1, result.FilesReplaced);
        Assert.Equal("second", _folders.ReadSaved("letter.txt"));
        Assert.Equal("first", File.ReadAllText(Assert.Single(_folders.Store.OlderVersionsOf("Documents/letter.txt"))));
    }

    [Fact]
    public void Keeps_only_the_newest_five_older_versions()
    {
        var now = new DateTime(2026, 3, 1, 12, 0, 0);
        for (var n = 0; n < 9; n++)
        {
            _folders.Write("letter.txt", $"version {n}", Later.AddDays(n));
            var time = now.AddDays(n);
            _folders.Run(TestFolders.Options with { Now = () => time });
        }

        var versions = _folders.Store.OlderVersionsOf("Documents/letter.txt").Select(File.ReadAllText);

        Assert.Equal(["version 7", "version 6", "version 5", "version 4", "version 3"], versions);
    }

    [Fact]
    public void Versions_saved_in_the_same_second_stay_apart_and_in_order()
    {
        var options = TestFolders.Options with { Now = () => new DateTime(2026, 3, 1, 12, 0, 0) };
        for (var n = 0; n < 4; n++)
        {
            _folders.Write("letter.txt", $"version {n}", Later.AddDays(n));
            _folders.Run(options);
        }

        Assert.Equal(["version 2", "version 1", "version 0"], _folders.Store.OlderVersionsOf("Documents/letter.txt").Select(File.ReadAllText));
    }

    [Theory]
    [InlineData("letter.docx")]
    [InlineData("no extension")]
    [InlineData("photo (1).tar.gz")]
    public void Older_version_names_lead_back_to_the_file(string name)
    {
        var at = new DateTime(2026, 3, 1, 14, 5, 9);

        Assert.Equal((name, at), PathNames.ReadVersionName(PathNames.VersionName(name, at)));
        Assert.Equal((name, at), PathNames.ReadVersionName(PathNames.VersionName(name, at, attempt: 2)));
        Assert.True(PathNames.IsVersionOf(PathNames.VersionName(name, at), name));
        Assert.Null(PathNames.ReadVersionName(name));
    }

    [Fact]
    public void Keeps_the_copy_of_a_file_deleted_from_the_pc()
    {
        _folders.Write("photo.jpg", "beach");
        _folders.Run();
        File.Delete(Path.Combine(_folders.Source, "photo.jpg"));

        var result = _folders.Run();

        Assert.True(result.EverythingSaved);
        Assert.Equal("beach", _folders.ReadSaved("photo.jpg"));
    }

    [Fact]
    public void Reports_a_missing_folder_and_leaves_its_backup_alone()
    {
        _folders.Write("letter.txt", "hello");
        _folders.Run();
        Directory.Move(_folders.Source, _folders.Source + " moved");

        var result = _folders.Run();

        Assert.Equal(ProblemKind.FolderMissing, Assert.Single(result.Problems).Kind);
        Assert.Equal("hello", _folders.ReadSaved("letter.txt"));
    }

    [Fact]
    public void Saves_again_when_the_copy_was_removed_from_the_drive()
    {
        _folders.Write("letter.txt", "hello");
        _folders.Run();
        File.Delete(Path.Combine(_folders.Store.FilesFolder, "Documents", "letter.txt"));

        Assert.Equal(1, _folders.Run().FilesSaved);
        Assert.Equal("hello", _folders.ReadSaved("letter.txt"));
    }

    [Fact]
    public void Recognises_saved_files_when_the_index_is_lost()
    {
        _folders.Write("a.txt", "a");
        _folders.Write("b.txt", "b");
        _folders.Run();
        foreach (var file in Directory.EnumerateFiles(_folders.Store.DataFolder).Where(f => Path.GetFileName(f).StartsWith("index") || f.EndsWith("journal.log")))
        {
            File.WriteAllText(file, "damaged {{{");
        }

        var result = _folders.Run();

        Assert.True(result.EverythingSaved);
        Assert.Equal(0, result.FilesSaved);
        Assert.Equal(0, _folders.Run().FilesToSave);
    }

    [Fact]
    public void Says_how_much_room_is_needed_before_copying_anything()
    {
        _folders.Write("big.bin", new string('x', 5000));

        var result = _folders.Run(TestFolders.Options with { FreeSpace = _ => 1000 });

        Assert.Equal(BackupOutcome.NotEnoughSpace, result.Outcome);
        Assert.Equal(5000, result.BytesNeeded);
        Assert.Equal(1000, result.BytesFree);
        Assert.Empty(Directory.EnumerateFiles(_folders.Store.FilesFolder, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void Clearing_older_versions_never_touches_the_newest_copy()
    {
        _folders.Write("letter.txt", "first");
        _folders.Run();
        _folders.Write("letter.txt", "second", Later);
        _folders.Run();

        _folders.Store.ClearOlderVersions();

        Assert.Equal(0, _folders.Store.OlderVersionsSize());
        Assert.Equal("second", _folders.ReadSaved("letter.txt"));
    }

    [Fact]
    public void Asks_before_saving_when_most_files_changed_at_once()
    {
        for (var n = 0; n < 60; n++)
        {
            _folders.Write($"{n}.txt", "good");
        }

        _folders.Run();
        for (var n = 0; n < 60; n++)
        {
            _folders.Write($"{n}.txt", "scrambled", Later);
        }

        var asked = _folders.Run();
        Assert.Equal(BackupOutcome.ManyFilesChanged, asked.Outcome);
        Assert.Equal(60, asked.FilesReplaced);
        Assert.Equal("good", _folders.ReadSaved("1.txt"));

        Assert.True(_folders.Run(saveUnusualChanges: true).EverythingSaved);
        Assert.Equal("scrambled", _folders.ReadSaved("1.txt"));
    }

    [Fact]
    public void Reports_files_too_big_for_the_drive_and_saves_the_rest()
    {
        _folders.Write("film.mp4", new string('x', 5000));
        _folders.Write("letter.txt", "hello");

        var result = _folders.Run(TestFolders.Options with { LargestFile = 4000 });

        Assert.Equal(ProblemKind.TooBigForDrive, Assert.Single(result.Problems).Kind);
        Assert.Equal("hello", _folders.ReadSaved("letter.txt"));
    }

    [Fact]
    public void Leaves_a_program_file_until_the_program_is_closed()
    {
        _folders.Write("Photos.lrcat", "edits");
        _folders.Write("letter.txt", "hello");
        var open = true;
        var options = TestFolders.Options with
        {
            IsRunning = name => open && name == "Lightroom",
            ProgramFiles = [new ProgramFileRule("Adobe Lightroom", ["Lightroom"], ["*.lrcat"], Anywhere: true)],
        };

        var problem = Assert.Single(_folders.Run(options).Problems);
        Assert.Equal((ProblemKind.ProgramOpen, "Adobe Lightroom"), (problem.Kind, problem.Program));

        open = false;
        Assert.True(_folders.Run(options).EverythingSaved);
        Assert.Equal("edits", _folders.ReadSaved("Photos.lrcat"));
    }

    [Fact]
    public void Reports_a_file_that_keeps_changing_and_keeps_the_last_good_copy()
    {
        _folders.Write("log.txt", "good");
        _folders.Run();
        _folders.Write("log.txt", "changed", Later);
        var tick = 0;

        var result = _folders.Run(TestFolders.Options with
        {
            Checkpoint = step =>
            {
                if (step == "part copied")
                {
                    File.AppendAllText(Path.Combine(_folders.Source, "log.txt"), $"{tick++}");
                }
            },
        });

        Assert.Equal(ProblemKind.KeptChanging, Assert.Single(result.Problems).Kind);
        Assert.Equal("good", _folders.ReadSaved("log.txt"));
    }

    [Fact]
    public void Stopping_keeps_what_was_saved_and_carries_on_next_time()
    {
        for (var n = 0; n < 10; n++)
        {
            _folders.Write($"{n}.txt", $"{n}");
        }

        using var cancel = new CancellationTokenSource();
        var saved = 0;
        var result = _folders.Run(TestFolders.Options with
        {
            Checkpoint = step =>
            {
                if (step == "noted" && ++saved == 4)
                {
                    cancel.Cancel();
                }
            },
        }, cancel: cancel.Token);

        Assert.Equal(BackupOutcome.Stopped, result.Outcome);
        Assert.Equal(4, result.FilesSaved);
        Assert.Equal(6, _folders.Run().FilesSaved);
    }

    [Theory]
    [InlineData("part copied")]
    [InlineData("checked")]
    [InlineData("old copy set aside")]
    public void Unplugging_is_reported_and_nothing_is_lost(string step)
    {
        _folders.Write("letter.txt", "first");
        _folders.Run();
        _folders.Write("letter.txt", "second", Later);
        var away = _folders.Drive + " unplugged";
        var connected = true;

        var result = _folders.Run(TestFolders.Options with
        {
            IsDriveConnected = () => connected,
            Checkpoint = s =>
            {
                if (s == step)
                {
                    connected = false;

                    // Windows won't move a folder that's in use, so there the files stay put.
                    if (!OperatingSystem.IsWindows())
                    {
                        Directory.Move(_folders.Drive, away);
                    }

                    throw new IOException("The device is not ready.");
                }
            },
        });
        Assert.Equal(BackupOutcome.DriveUnplugged, result.Outcome);

        if (Directory.Exists(away))
        {
            Directory.Move(away, _folders.Drive);
        }

        Assert.True(_folders.Run().EverythingSaved);
        Assert.Equal("second", _folders.ReadSaved("letter.txt"));
        Assert.Equal("first", File.ReadAllText(Assert.Single(_folders.Store.OlderVersionsOf("Documents/letter.txt"))));
    }

    [Theory]
    [InlineData("copied")]
    [InlineData("recorded")]
    [InlineData("old copy set aside")]
    public void One_file_failing_does_not_stop_the_rest_or_lose_its_old_copy(string step)
    {
        _folders.Write("a.txt", "old a");
        _folders.Write("b.txt", "old b");
        _folders.Run();
        _folders.Write("a.txt", "new a", Later);
        _folders.Write("b.txt", "new b", Later);
        var failures = 1;

        var result = _folders.Run(TestFolders.Options with
        {
            Checkpoint = s =>
            {
                if (s == step && failures-- > 0)
                {
                    throw new IOException("A one-off fault.");
                }
            },
        });

        Assert.Equal((BackupOutcome.Finished, 1), (result.Outcome, result.FilesSaved));
        Assert.Equal(ProblemKind.CouldNotSave, Assert.Single(result.Problems).Kind);
        Assert.Single(new[] { _folders.ReadSaved("a.txt"), _folders.ReadSaved("b.txt") }, text => text.StartsWith("old"));
        Assert.True(_folders.Run().EverythingSaved);
        Assert.Equal(("new a", "new b"), (_folders.ReadSaved("a.txt"), _folders.ReadSaved("b.txt")));
    }

    [Fact]
    public void Only_one_backup_can_use_the_drive_at_a_time()
    {
        _folders.Write("letter.txt", "hello");
        using (_folders.Store.Reserve())
        {
            Assert.Equal(BackupOutcome.DriveBusy, _folders.Run().Outcome);
        }

        Assert.True(_folders.Run().EverythingSaved);
    }

    [Fact]
    public void A_file_that_becomes_a_folder_keeps_the_old_file()
    {
        _folders.Write("notes", "a file");
        _folders.Run();
        File.Delete(Path.Combine(_folders.Source, "notes"));
        _folders.Write("notes/today.txt", "in a folder");

        Assert.True(_folders.Run().EverythingSaved);
        Assert.Equal("in a folder", _folders.ReadSaved("notes/today.txt"));
        Assert.Equal("a file", File.ReadAllText(Assert.Single(_folders.Store.OlderVersionsOf("Documents/notes"))));

        Directory.Delete(Path.Combine(_folders.Source, "notes"), true);
        _folders.Write("notes", "a file again", Later);
        Assert.True(_folders.Run().EverythingSaved);
        Assert.Equal("a file again", _folders.ReadSaved("notes"));
        Assert.Single(Directory.EnumerateFiles(_folders.Store.OlderVersionsFolder, "today.txt", SearchOption.AllDirectories));
    }

    [Fact]
    public void Leaves_out_files_that_windows_and_this_app_make_for_themselves()
    {
        foreach (var name in new[] { "desktop.ini", "Thumbs.db", "~$letter.docx", "Backup Backup.lnk", "letter.docx" })
        {
            _folders.Write(name, name);
        }

        _folders.Run();

        Assert.Equal("Documents/letter.docx", Assert.Single(_folders.Store.ListFiles()).Key);
    }

    [Fact]
    public void Does_not_follow_links_round_in_circles()
    {
        _folders.Write("letter.txt", "hello");
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_folders.Source, "loop"), _folders.Source);
        }
        catch (IOException) when (OperatingSystem.IsWindows())
        {
            return; // Needs developer mode or administrator rights.
        }

        Assert.Equal(1, _folders.Run().FilesSaved);
    }

    [Fact]
    public void A_chosen_folder_inside_another_is_saved_once()
    {
        _folders.Write("letter.txt", "hello");
        _folders.Write("Photos/beach.jpg", "beach");
        var sources = _folders.Sources.Append(new BackupSource("Photos", Path.Combine(_folders.Source, "Photos"))).ToList();

        new BackupEngine(_folders.Store, TestFolders.Options).Run(sources);

        Assert.Equal(["Documents/letter.txt", "Photos/beach.jpg"], _folders.Store.ListFiles().Select(f => f.Key).Order());
    }

    [Fact]
    public void Backups_from_computers_with_the_same_name_stay_apart()
    {
        var owner = Guid.NewGuid();
        var second = BackupStore.Create(_folders.Drive, owner, "TEST-PC", "Sam");

        Assert.NotEqual(_folders.Store.Folder, second.Folder);
        Assert.Equal(2, BackupStore.FindAll(_folders.Drive).Count);
        Assert.Equal(second.Folder, BackupStore.FindAll(_folders.Drive).Single(s => s.Info.OwnerId == owner).Folder);
    }
}
