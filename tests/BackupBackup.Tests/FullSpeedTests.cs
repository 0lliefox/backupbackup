using BackupBackup.Core;
using BackupBackup.Core.Engine;
using BackupBackup.Core.Security;

namespace BackupBackup.Tests;

public sealed class FullSpeedTests : IDisposable
{
    private const int BadChecksum = unchecked((int)0x80070017);
    private static readonly DateTime Later = new(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly EngineOptions Fast = TestFolders.Options with { Pace = () => new Pace(4, long.MaxValue) };
    private readonly TestFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    [Fact]
    public void Saves_new_and_changed_files_four_at_a_time()
    {
        WriteAll("old", count: 30);
        _folders.Run();
        WriteAll("new", count: 60, Later);
        var most = 0;

        var result = _folders.Run(Fast with { Checkpoint = Counting(n => most = Math.Max(most, n)) }, saveUnusualChanges: true);

        Assert.True(result.EverythingSaved);
        Assert.Equal((60, 30), (result.FilesSaved, result.FilesReplaced));
        Assert.Equal(4, most);
        for (var n = 0; n < 60; n++)
        {
            Assert.Equal($"new {n}", _folders.ReadSaved($"{n}.txt"));
            Assert.Equal(n < 30 ? [$"old {n}"] : [], _folders.Store.OlderVersionsOf($"Documents/{n}.txt").Select(File.ReadAllText));
        }

        Assert.Equal(0, _folders.Run().FilesToSave);
    }

    [Fact]
    public void Can_change_pace_part_way_through()
    {
        WriteAll("new", count: 40);
        var saved = 0;
        var mostAfter = 0;
        var counting = Counting(n => mostAfter = saved > 24 ? Math.Max(mostAfter, n) : 0);

        var result = _folders.Run(Fast with
        {
            Pace = () => Volatile.Read(ref saved) < 20 ? new Pace(4, long.MaxValue) : Pace.OneAtATime,
            Checkpoint = step =>
            {
                counting(step);
                if (step == "noted")
                {
                    Interlocked.Increment(ref saved);
                }
            },
        });

        Assert.Equal(40, result.FilesSaved);
        Assert.Equal(1, mostAfter);
    }

    [Fact]
    public void Files_that_are_large_together_wait_their_turn()
    {
        WriteAll(new string('x', 600), count: 10);
        var most = 0;

        _folders.Run(Fast with { Pace = () => new Pace(4, 1000), Checkpoint = Counting(n => most = Math.Max(most, n)) });

        Assert.Equal(1, most);
        Assert.Equal(10, _folders.Store.ListFiles().Count());
    }

    [Fact]
    public void A_password_protected_backup_can_be_read_back_afterwards()
    {
        var (backupLock, key, _) = BackupLock.Create("correct horse", iterations: 1000);
        using var folders = new TestFolders(backupLock);
        for (var n = 0; n < 40; n++)
        {
            folders.Write($"{n}.txt", $"secret {n}");
        }

        Assert.True(folders.Run(Fast, key).EverythingSaved);
        foreach (var file in folders.Store.ListFiles())
        {
            using var stored = File.OpenRead(file.FullPath);
            using var reader = new StreamReader(EncryptedFile.CreateReader(stored, key));
            Assert.Equal($"secret {Path.GetFileNameWithoutExtension(file.Key)}", reader.ReadToEnd());
        }
    }

    [Theory]
    [InlineData("copied")]
    [InlineData("recorded")]
    [InlineData("old copy set aside")]
    public void One_file_failing_leaves_the_others_being_copied_alone(string step)
    {
        WriteAll("old", count: 12);
        _folders.Run();
        WriteAll("new", count: 12, Later);
        var failures = 1;

        // The others are held part way through until the failure has been dealt with.
        var failed = new ManualResetEventSlim();
        var result = _folders.Run(Fast with
        {
            Checkpoint = s =>
            {
                if (s == step && Interlocked.Decrement(ref failures) == 0)
                {
                    new Timer(_ => failed.Set()).Change(300, Timeout.Infinite);
                    throw new IOException("A one-off fault.");
                }

                if (s == "part copied" && step == "copied" && failures == 0)
                {
                    failed.Wait(5000);
                }
            },
        });

        Assert.Equal((BackupOutcome.Finished, 11), (result.Outcome, result.FilesSaved));
        Assert.Equal(ProblemKind.CouldNotSave, Assert.Single(result.Problems).Kind);
        Assert.Single(Enumerable.Range(0, 12), n => _folders.ReadSaved($"{n}.txt") == $"old {n}");
        Assert.True(_folders.Run(Fast).EverythingSaved);
        Assert.All(Enumerable.Range(0, 12), n => Assert.Equal($"new {n}", _folders.ReadSaved($"{n}.txt")));
        Assert.Empty(Directory.EnumerateFiles(_folders.Store.IncomingFolder));
    }

    [Theory]
    [InlineData("part copied")]
    [InlineData("checked")]
    [InlineData("old copy set aside")]
    public void Unplugging_with_several_part_way_is_reported_once_and_loses_nothing(string step)
    {
        WriteAll("old", count: 20);
        _folders.Run();
        WriteAll("new", count: 20, Later);
        var connected = true;
        var passes = 6;

        var result = _folders.Run(Fast with
        {
            IsDriveConnected = () => connected,
            Checkpoint = s =>
            {
                if (!connected || (s == step && Interlocked.Decrement(ref passes) < 0))
                {
                    connected = false;
                    throw new IOException("The device is not ready.");
                }
            },
        });

        Assert.Equal(BackupOutcome.DriveUnplugged, result.Outcome);
        Assert.Empty(result.Problems);

        // One may have been moved into place just as the drive went, without being counted.
        Assert.InRange(result.FilesSaved, 1, 19);
        Assert.True(_folders.Run(Fast).EverythingSaved);
        Assert.All(Enumerable.Range(0, 20), n => Assert.Equal($"new {n}", _folders.ReadSaved($"{n}.txt")));
        Assert.All(Enumerable.Range(0, 20), n => Assert.Equal($"old {n}", File.ReadAllText(Assert.Single(_folders.Store.OlderVersionsOf($"Documents/{n}.txt")))));
    }

    [Fact]
    public void Stopping_with_several_part_way_keeps_what_was_saved()
    {
        WriteAll("new", count: 40);
        using var stop = new CancellationTokenSource();
        var saved = 0;

        var result = _folders.Run(Fast with
        {
            Checkpoint = s =>
            {
                if (s == "noted" && Interlocked.Increment(ref saved) == 10)
                {
                    stop.Cancel();
                }
            },
        }, cancel: stop.Token);

        Assert.Equal(BackupOutcome.Stopped, result.Outcome);
        Assert.InRange(result.FilesSaved, 10, 13);
        Assert.Equal(result.FilesSaved, _folders.Store.ListFiles().Count());
        Assert.Empty(Directory.EnumerateFiles(_folders.Store.IncomingFolder));
        Assert.Equal(40 - result.FilesSaved, _folders.Run(Fast).FilesSaved);
    }

    [Fact]
    public void A_full_drive_is_reported_once()
    {
        WriteAll("new", count: 20);
        var passes = 5;

        var result = _folders.Run(Fast with
        {
            Checkpoint = s =>
            {
                if (s == "part copied" && Interlocked.Decrement(ref passes) < 0)
                {
                    throw new DriveFullException();
                }
            },
        });

        Assert.Equal(BackupOutcome.NotEnoughSpace, result.Outcome);
        Assert.Equal(result.FilesSaved, _folders.Store.ListFiles().Count());
        Assert.Equal(20 - result.FilesSaved, _folders.Run(Fast).FilesSaved);
    }

    [Fact]
    public void Folders_and_files_that_swapped_places_are_all_kept()
    {
        _folders.Write("notes", "a file");
        _folders.Run();
        File.Delete(Path.Combine(_folders.Source, "notes"));
        for (var n = 0; n < 12; n++)
        {
            _folders.Write($"notes/{n}.txt", $"{n}");
        }

        Assert.True(_folders.Run(Fast).EverythingSaved);
        Assert.All(Enumerable.Range(0, 12), n => Assert.Equal($"{n}", _folders.ReadSaved($"notes/{n}.txt")));
        Assert.Equal("a file", File.ReadAllText(Assert.Single(_folders.Store.OlderVersionsOf("Documents/notes"))));
    }

    [Fact]
    public void A_file_the_disk_cannot_read_goes_last_and_slows_the_rest_to_one_at_a_time()
    {
        WriteAll("new", count: 30);
        var most = 0;
        var saved = 0;
        var reads = 0;
        var counting = Counting(n => most = saved > 6 ? Math.Max(most, n) : 0);

        var result = _folders.Run(Fast with
        {
            Checkpoint = s =>
            {
                counting(s);
                if (s == "noted")
                {
                    Interlocked.Increment(ref saved);
                }

                // The first read, and every read once the others are done.
                if (s == "reading" && (Interlocked.Increment(ref reads) == 1 || saved == 29))
                {
                    counting("copied");
                    throw new IOException("Data error (cyclic redundancy check).", BadChecksum);
                }
            },
        });

        Assert.Equal((BackupOutcome.Finished, 29), (result.Outcome, result.FilesSaved));
        Assert.Equal(ProblemKind.DiskFailing, Assert.Single(result.Problems).Kind);
        Assert.Equal("This PC's disk may be failing", Wording.ForOutcome(result).Title);
        Assert.Equal(1, most);
    }

    [Fact]
    public void A_file_that_can_be_read_the_second_time_is_saved()
    {
        WriteAll("new", count: 5);
        var reads = 0;

        var result = _folders.Run(TestFolders.Options with
        {
            Checkpoint = s =>
            {
                if (s == "reading" && ++reads == 1)
                {
                    throw new IOException("Data error (cyclic redundancy check).", BadChecksum);
                }
            },
        });

        Assert.True(result.EverythingSaved);
        Assert.Equal(5, result.FilesSaved);
    }

    [Fact]
    public void Very_large_files_go_last()
    {
        using (var large = File.Create(Path.Combine(_folders.Source, "a film.mp4")))
        {
            large.SetLength(100 * 1024 * 1024);
        }

        WriteAll("small", count: 3);
        var savedBefore = -1;
        var parts = 0;

        // Only the large file has more than one part, so a second part belongs to it.
        _folders.Run(TestFolders.Options with
        {
            Checkpoint = step =>
            {
                parts = step switch { "created" => 0, "part copied" => parts + 1, _ => parts };
                savedBefore = parts == 2 && savedBefore < 0 ? _folders.Store.ListFiles().Count() : savedBefore;
            },
        });

        Assert.Equal(3, savedBefore);
    }

    [Fact]
    public void Time_left_allows_for_small_files_being_slower_for_their_size()
    {
        // 100 small files a second, then large ones at 100 MB a second.
        var meter = new SpeedMeter();
        for (var second = 0; second <= 20; second++)
        {
            meter.Add(TimeSpan.FromSeconds(second), second * 100, second * 100 * 10_000L);
        }

        Assert.Equal(100, meter.FilesPerSecond, 1.0);
        var left = meter.TimeLeft(files: 10, bytes: 10_000L * 1024 * 1024)!.Value;
        Assert.InRange(left.TotalMinutes, 1, 6);

        for (var second = 21; second <= 60; second++)
        {
            meter.Add(TimeSpan.FromSeconds(second), 2000, (2000 * 10_000L) + ((second - 20) * 100L * 1024 * 1024));
        }

        Assert.InRange(meter.TimeLeft(0, 6000L * 1024 * 1024)!.Value.TotalSeconds, 50, 70);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(50)]
    [InlineData(600)]
    public void Soon_knows_how_long_is_left_however_slow_the_pc_is(int filesPerSecond)
    {
        var meter = new SpeedMeter();
        for (var second = 0; second <= 10; second++)
        {
            meter.Add(TimeSpan.FromSeconds(second), second * filesPerSecond, second * filesPerSecond * 20_000L);
        }

        var files = filesPerSecond * 300;
        Assert.InRange(meter.TimeLeft(files, files * 20_000L)!.Value.TotalSeconds, 240, 360);
    }

    [Fact]
    public void Notices_when_nothing_has_moved_for_a_while()
    {
        var meter = new SpeedMeter();
        Assert.Null(meter.TimeLeft(1, 1));
        for (var second = 0; second <= 40; second++)
        {
            meter.Add(TimeSpan.FromSeconds(second), Math.Min(second, 10), 0);
            Assert.Equal(second >= 30, meter.IsStuck);
        }

        meter.Add(TimeSpan.FromSeconds(41), 11, 0);
        Assert.False(meter.IsStuck);
    }

    [Fact]
    public void Full_speed_is_gentler_on_a_spinning_or_unknown_disk()
    {
        Assert.Equal(4, Pace.AtFullSpeed(spinning: false).FilesAtOnce);
        Assert.Equal(2, Pace.AtFullSpeed(spinning: true).FilesAtOnce);
        Assert.Equal(Pace.AtFullSpeed(spinning: true), Pace.AtFullSpeed(spinning: null));
    }

    [Fact]
    public void Says_the_speed_in_plain_words()
    {
        Assert.Null(Wording.Speed(0, 0));
        Assert.Equal("48 MB a second", Wording.Speed(48 * 1024 * 1024, 0.2));
        Assert.Equal("48 MB and 770 files a second", Wording.Speed(48 * 1024 * 1024, 770.4));
    }

    private void WriteAll(string text, int count, DateTime? modified = null)
    {
        for (var n = 0; n < count; n++)
        {
            _folders.Write($"{n}.txt", $"{text} {n}", modified);
        }
    }

    /// <summary>Reports how many files are being copied at once. Each copy is held up briefly, so they overlap.</summary>
    private static Action<string> Counting(Action<int> report)
    {
        var gate = new object();
        var now = 0;
        return step =>
        {
            if (step == "created")
            {
                lock (gate)
                {
                    report(++now);
                }

                Thread.Sleep(15);
            }
            else if (step == "copied")
            {
                lock (gate)
                {
                    now--;
                }
            }
        };
    }
}
