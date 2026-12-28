using BackupBackup.Core;
using BackupBackup.Core.Engine;
using BackupBackup.Core.Settings;

namespace BackupBackup.Tests;

public sealed class ReminderTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);
    private static readonly AppSettings SetUp = new() { SetUpUtc = Now.AddDays(-100), BackupId = Guid.NewGuid() };
    private readonly TestFolders _folders = new();

    private string ListPath => Path.Combine(_folders.Root, "app", "last backup.json");

    public void Dispose() => _folders.Dispose();

    private static AppSettings BackedUp(int daysAgo, int reminderDays = 14, NewFiles? found = null) =>
        SetUp with { ReminderDays = reminderDays, LastBackupUtc = Now.AddDays(-daysAgo), NewFiles = found };

    private static NewFiles Found(int photos = 0, int documents = 0, int others = 0, bool certain = true, int daysAgo = 0) =>
        new(Now.AddDays(-daysAgo), photos, 0, 0, documents, others, certain);

    private NewFiles Look(FileList before)
    {
        var (files, problems) = Scanner.Scan(_folders.Sources, default);
        return before.Compare(files, problems.Count == 0, Now);
    }

    [Fact]
    public void Nothing_is_new_straight_after_a_backup()
    {
        _folders.Write("Trips/beach.jpg", "sand");
        _folders.Write("letter.docx", "hello");

        var found = Look(_folders.Run().Files!);

        Assert.Equal(new NewFiles(Now, 0, 0, 0, 0, 0, Certain: true), found);
    }

    [Fact]
    public void Counts_new_and_changed_files_by_kind()
    {
        _folders.Write("letter.docx", "hello");
        _folders.Write("same.pdf", "same");
        var before = _folders.Run().Files!;
        _folders.Write("letter.docx", "hello again");
        _folders.Write("a.JPG", "a");
        _folders.Write("Trips/b.heic", "b");
        _folders.Write("clip.mp4", "c");
        _folders.Write("song.mp3", "d");
        _folders.Write("settings.dat", "e");

        Assert.Equal(new NewFiles(Now, Photos: 2, Videos: 1, Recordings: 1, Documents: 1, Others: 1, Certain: true), Look(before));
    }

    [Fact]
    public void Notices_a_change_that_keeps_the_same_size()
    {
        _folders.Write("letter.txt", "one");
        var before = _folders.Run().Files!;
        _folders.Write("letter.txt", "two", new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(1, Look(before).Documents);
    }

    [Fact]
    public void Leaves_out_programs_own_files_and_files_kept_online()
    {
        var before = FileList.Of([], complete: true);
        SourceFile[] files =
        [
            new("Program files and settings/Outlook/mail.pst", "x", 1, Now, false, "Outlook"),
            new("Pictures/cloud.jpg", "x", 1, Now, OnlineOnly: true, null),
            new("Pictures/here.jpg", "x", 1, Now, false, null),
        ];

        Assert.Equal(new NewFiles(Now, 1, 0, 0, 0, Others: 1, Certain: true), before.Compare(files, true, Now));
    }

    [Fact]
    public void Is_never_sure_after_a_backup_that_missed_something()
    {
        _folders.Write("big.mp4", "too big for this drive");
        var result = _folders.Run(TestFolders.Options with { LargestFile = 5 });

        var found = Look(result.Files!);

        Assert.Single(result.Problems);
        Assert.Equal(0, found.Personal);
        Assert.False(found.Certain);
    }

    [Fact]
    public void Is_never_sure_when_a_folder_is_missing()
    {
        _folders.Write("letter.txt", "hello");
        var before = _folders.Run().Files!;
        Directory.Move(_folders.Source, _folders.Source + " moved");

        var found = Look(before);

        Assert.Equal(0, found.Personal);
        Assert.False(found.Certain);
        Assert.True(Reminders.IsOverdue(BackedUp(14, found: found), Now));
    }

    [Fact]
    public void An_unfinished_backup_keeps_the_earlier_list()
    {
        _folders.Write("letter.txt", "hello");

        Assert.Null(_folders.Run(cancel: new CancellationToken(canceled: true)).Files);
        Assert.Null(_folders.Run(TestFolders.Options with { FreeSpace = _ => 0, SpaceToLeaveFree = 1 }).Files);
    }

    [Fact]
    public void The_list_is_kept_without_names_and_only_for_its_own_backup()
    {
        _folders.Write("divorce letter.docx", "hello");
        var id = Guid.NewGuid();
        _folders.Run().Files!.Write(ListPath, id);

        Assert.DoesNotContain("divorce", File.ReadAllText(ListPath), StringComparison.OrdinalIgnoreCase);
        Assert.True(Look(FileList.Read(ListPath, id)!) is { Personal: 0, Certain: true });
        Assert.Null(FileList.Read(ListPath, Guid.NewGuid()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{\"BackupId\":\"00000000-0000-0000-0000-000000000000\",\"Files\":\"not base")]
    [InlineData("{\"BackupId\":\"00000000-0000-0000-0000-000000000000\",\"Complete\":true,\"Files\":\"%%%\"}")]
    public void A_missing_or_damaged_list_counts_as_no_list(string text)
    {
        Assert.Null(FileList.Read(ListPath, Guid.Empty));
        Directory.CreateDirectory(Path.GetDirectoryName(ListPath)!);
        File.WriteAllText(ListPath, text);

        Assert.Null(FileList.Read(ListPath, Guid.Empty));
    }

    [Theory]
    [InlineData(14, 2, 500, false)]
    [InlineData(14, 3, 49, false)]
    [InlineData(14, 3, 50, true)]
    [InlineData(7, 3, 50, true)]
    [InlineData(30, 6, 500, false)]
    [InlineData(30, 7, 50, true)]
    [InlineData(0, 20, 500, false)]
    public void Reminds_early_when_there_is_a_lot_to_lose(int reminderDays, int daysSinceBackup, int photos, bool expected) =>
        Assert.Equal(expected, Reminders.ShouldRemind(BackedUp(daysSinceBackup, reminderDays, Found(photos)), false, Now));

    [Fact]
    public void Files_a_program_might_have_made_never_bring_a_reminder_forward()
    {
        Assert.False(Reminders.ShouldRemind(BackedUp(5, found: Found(others: 5000)), false, Now));
        Assert.True(Reminders.ShouldRemind(BackedUp(14, found: Found(others: 1)), false, Now));
    }

    [Theory]
    [InlineData(7, 29, false)]
    [InlineData(14, 14, false)]
    [InlineData(14, 29, false)]
    [InlineData(14, 30, true)]
    [InlineData(30, 30, true)]
    public void Waits_a_month_when_nothing_has_changed(int reminderDays, int daysSinceBackup, bool expected)
    {
        var settings = BackedUp(daysSinceBackup, reminderDays, Found());

        Assert.Equal(expected, Reminders.ShouldRemind(settings, false, Now));
        Assert.Equal(expected, Reminders.IsOverdue(settings, Now));
    }

    [Fact]
    public void Goes_by_time_alone_when_it_cannot_tell()
    {
        Assert.True(Reminders.IsOverdue(BackedUp(14), Now));
        Assert.True(Reminders.IsOverdue(BackedUp(14, found: Found(certain: false)), Now));
        Assert.True(Reminders.IsOverdue(BackedUp(14, found: Found(daysAgo: 3)), Now));
        Assert.True(Reminders.IsOverdue(BackedUp(14, found: Found(daysAgo: 20)), Now));
        Assert.True(Reminders.IsOverdue(SetUp with { NewFiles = Found() }, Now));
        Assert.False(Reminders.HasManyNewFiles(BackedUp(5, found: Found(500, daysAgo: 6)), Now));
    }

    [Theory]
    [InlineData(500, new[] { 3, 14, 21, 35, 49 })]
    [InlineData(10, new[] { 14, 17, 24, 38, 52 })]
    [InlineData(0, new[] { 30, 33, 40, 54 })]
    public void Only_one_reminder_comes_early(int photos, int[] expected)
    {
        var settings = SetUp with { LastBackupUtc = Now };
        var reminded = new List<int>();
        for (var day = 1; day <= 60; day++)
        {
            var today = Now.AddDays(day);
            if (Reminders.ShouldLook(settings, false, today))
            {
                settings = settings with { NewFiles = Found(photos, daysAgo: -day) };
            }

            if (Reminders.ShouldRemind(settings, false, today))
            {
                reminded.Add(day);
                settings = settings with { LastReminderUtc = today, RemindersSinceBackup = settings.RemindersSinceBackup + 1 };
            }
        }

        Assert.Equal(expected, reminded);
    }

    [Fact]
    public void Looks_once_a_day_and_only_when_it_matters()
    {
        Assert.False(Reminders.ShouldLook(BackedUp(2), false, Now));
        Assert.True(Reminders.ShouldLook(BackedUp(3), false, Now));
        Assert.False(Reminders.ShouldLook(BackedUp(3), driveConnected: true, Now));
        Assert.False(Reminders.ShouldLook(BackedUp(50, reminderDays: 0), false, Now));
        Assert.False(Reminders.ShouldLook(SetUp, false, Now));
        Assert.False(Reminders.ShouldLook(BackedUp(5, found: Found()), false, Now.AddHours(19)));
        Assert.True(Reminders.ShouldLook(BackedUp(5, found: Found()), false, Now.AddHours(20)));
        Assert.True(Reminders.ShouldLook(BackedUp(5, found: Found(daysAgo: 6)), false, Now));
        Assert.False(Reminders.ShouldLook(BackedUp(5) with { RemindersSinceBackup = 1, LastReminderUtc = Now.AddDays(-1) }, false, Now));
    }

    [Fact]
    public void Waits_for_a_quiet_moment_but_not_for_ever()
    {
        Assert.True(Reminders.CanWaitToLook(BackedUp(3), Now));
        Assert.False(Reminders.CanWaitToLook(BackedUp(5), Now));
        Assert.True(Reminders.CanWaitToLook(BackedUp(20, found: Found(daysAgo: 1)), Now));
        Assert.False(Reminders.CanWaitToLook(BackedUp(20, found: Found(daysAgo: 2)), Now));
    }

    [Fact]
    public void Says_what_is_at_risk()
    {
        Assert.Null(Wording.ForReminder(SetUp, Now));
        Assert.Null(Wording.ForReminder(BackedUp(5, found: Found(10)), Now));
        Assert.Equal(
            new Message("You have new files to back up", "84 photos and 12 documents are new or have changed since your last backup on Friday. Plug in your backup drive to save them."),
            Wording.ForReminder(BackedUp(3, found: Found(84, 12, 7)), Now));
        Assert.Equal(
            new Message("It's been 2 weeks since your last backup", "1 photo is new or has changed since then. Plug in your backup drive to save it."),
            Wording.ForReminder(BackedUp(14, found: Found(1)), Now));
        Assert.Equal("Plug in your backup drive to save anything new.", Wording.ForReminder(BackedUp(14), Now)!.Detail);
        Assert.Equal("Nothing seems to have changed since then, but plug in your backup drive to make sure.", Wording.ForReminder(BackedUp(30, found: Found()), Now)!.Detail);
        Assert.StartsWith("1,200 photos, 1 video, 2 recordings and 3 documents are", Wording.ForReminder(BackedUp(14, found: new NewFiles(Now, 1200, 1, 2, 3, 0, true)), Now)!.Detail);
    }

    [Fact]
    public void Settings_remember_what_was_found()
    {
        var path = Path.Combine(_folders.Root, "settings.json");
        new SettingsFile(path).Update(s => s with { NewFiles = Found(3, 4, 5) });

        Assert.Equal(Found(3, 4, 5), new SettingsFile(path).Current.NewFiles);
    }
}
