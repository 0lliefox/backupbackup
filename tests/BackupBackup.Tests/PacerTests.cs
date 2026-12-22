using System.Diagnostics;
using BackupBackup.Core.Engine;

namespace BackupBackup.Tests;

public sealed class PacerTests : IDisposable
{
    private readonly TestFolders _folders = new();

    public void Dispose() => _folders.Dispose();

    [Fact]
    public void Rests_only_while_someone_is_using_the_pc()
    {
        _folders.Write("a.txt", "some words");
        long working = 0;
        var gaps = new List<TimeSpan>();
        var options = TestFolders.Options with
        {
            Checkpoint = step =>
            {
                if (step == "part copied")
                {
                    Thread.Sleep(400);
                    working = Stopwatch.GetTimestamp();
                }
                else if (step == "copied")
                {
                    gaps.Add(Stopwatch.GetElapsedTime(working));
                }
            },
        };

        _folders.Run(options with { IsInUse = () => true });
        _folders.Write("a.txt", "other words", new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));
        _folders.Run(options with { IsInUse = () => false });

        Assert.Equal(2, gaps.Count);
        Assert.True(gaps[0] >= TimeSpan.FromMilliseconds(180), $"Only rested for {gaps[0]}.");
        Assert.True(gaps[1] < gaps[0], $"Took {gaps[1]} with nobody there.");
    }

    [Fact]
    public void Stopping_during_a_rest_leaves_nothing_half_saved()
    {
        _folders.Write("a.txt", "some words");
        using var stop = new CancellationTokenSource();
        var options = TestFolders.Options with
        {
            Checkpoint = _ => Thread.Sleep(30),
            IsInUse = () =>
            {
                stop.Cancel();
                return true;
            },
        };

        Assert.Equal(BackupOutcome.Stopped, _folders.Run(options, cancel: stop.Token).Outcome);
        Assert.Empty(_folders.Store.ListFiles());
        Assert.Equal(BackupOutcome.Finished, _folders.Run().Outcome);
        Assert.Equal("some words", _folders.ReadSaved("a.txt"));
    }

    [Fact]
    public void Copying_reading_back_and_the_monthly_check_all_rest()
    {
        _folders.Write("a.txt", "some words");
        var asked = new List<string>();
        var step = "";
        var options = TestFolders.Options with
        {
            IsInUse = () =>
            {
                asked.Add(step);
                return true;
            },
            Checkpoint = now =>
            {
                step = now;
                Thread.Sleep(30);
            },
        };

        Assert.Equal(BackupOutcome.Finished, _folders.Run(options).Outcome);
        Assert.Contains("part copied", asked);
        Assert.Contains("copied", asked);
        Assert.Equal("some words", _folders.ReadSaved("a.txt"));

        asked.Clear();
        var result = _folders.Run(options with
        {
            CheckNow = true,
            Now = () =>
            {
                Thread.Sleep(30);
                return DateTime.Now;
            },
        });
        Assert.True(result.CheckFinished);
        Assert.NotEmpty(asked);
    }
}
