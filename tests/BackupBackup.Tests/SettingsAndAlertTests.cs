using System.Net;
using System.Reflection;
using BackupBackup.Core;
using BackupBackup.Core.Alerts;
using BackupBackup.Core.Engine;
using BackupBackup.Core.Programs;
using BackupBackup.Core.Settings;

namespace BackupBackup.Tests;

public sealed class SettingsAndAlertTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 6, 15, 12, 0, 0, DateTimeKind.Utc);
    private static readonly AppSettings SetUp = new() { SetUpUtc = Now.AddDays(-100), BackupId = Guid.NewGuid() };
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "backup-backup-tests", Guid.NewGuid().ToString("N"));

    public SettingsAndAlertTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public void Settings_survive_a_damaged_file()
    {
        var path = Path.Combine(_folder, "settings.json");
        new SettingsFile(path).Update(s => s with { DriveName = "First" });
        new SettingsFile(path).Update(s => s with { DriveName = "Second" });
        File.WriteAllText(path, "{ \"DriveName\": \"Sec");

        Assert.Equal("First", new SettingsFile(path).Current.DriveName);
    }

    [Fact]
    public void Settings_from_an_earlier_version_keep_the_defaults_for_anything_new()
    {
        var path = Path.Combine(_folder, "settings.json");
        File.WriteAllText(path, "{ \"DriveName\": \"T7\" }");

        Assert.True(new SettingsFile(path).Current.PlaySounds);
        new SettingsFile(path).Update(s => s with { PlaySounds = false });
        Assert.False(new SettingsFile(path).Current.PlaySounds);
    }

    [Fact]
    public void Drive_folder_names_never_clash()
    {
        ChosenFolder[] existing = [new("Photos", null, "/a"), new("Photos 2", null, "/b")];

        Assert.Equal("photos 3", AppSettings.UniqueDriveFolder("photos", existing));
        Assert.Equal("Program files and settings 2", AppSettings.UniqueDriveFolder("Program files and settings", existing));
    }

    [Theory]
    [InlineData(13, null, false, false)]
    [InlineData(14, null, false, true)]
    [InlineData(20, 2, false, false)]
    [InlineData(20, 3, false, true)]
    [InlineData(20, null, true, false)]
    public void Reminds_after_two_weeks_but_not_too_often(int daysSinceBackup, int? daysSinceReminder, bool connected, bool expected)
    {
        var settings = SetUp with { LastBackupUtc = Now.AddDays(-daysSinceBackup), LastReminderUtc = daysSinceReminder is { } d ? Now.AddDays(-d) : null };

        Assert.Equal(expected, Reminders.ShouldRemind(settings, connected, Now));
    }

    [Theory]
    [InlineData(7, 6, false)]
    [InlineData(7, 7, true)]
    [InlineData(14, 13, false)]
    [InlineData(30, 29, false)]
    [InlineData(30, 30, true)]
    [InlineData(0, 400, false)]
    public void Reminds_as_often_as_was_chosen(int days, int daysSinceBackup, bool expected)
    {
        var settings = SetUp with { ReminderDays = days, LastBackupUtc = Now.AddDays(-daysSinceBackup) };

        Assert.Equal(expected, Reminders.ShouldRemind(settings, false, Now));
        if (days == 0)
        {
            Assert.False(Reminders.ShouldAskAgain(settings, Now));
            Assert.True(Reminders.IsOverdue(settings, Now));
        }
    }

    [Fact]
    public void Reminders_get_further_apart_when_ignored()
    {
        var settings = SetUp with { ReminderDays = 7, LastBackupUtc = Now };
        var reminded = new List<int>();
        for (var day = 1; day <= 60; day++)
        {
            var today = Now.AddDays(day);
            if (Reminders.ShouldRemind(settings, false, today))
            {
                reminded.Add(day);
                settings = settings with { LastReminderUtc = today, RemindersSinceBackup = settings.RemindersSinceBackup + 1 };
            }
        }

        Assert.Equal([7, 10, 17, 31, 45, 59], reminded);
    }

    [Fact]
    public void Reminders_only_come_during_the_day()
    {
        Assert.False(Reminders.IsGoodTime(new DateTime(2026, 6, 1, 8, 59, 0)));
        Assert.True(Reminders.IsGoodTime(new DateTime(2026, 6, 1, 9, 0, 0)));
        Assert.False(Reminders.IsGoodTime(new DateTime(2026, 6, 1, 20, 0, 0)));
        Assert.Equal(["a week", "2 weeks", "4 weeks"], new[] { 7, 14, 30 }.Select(Wording.Weeks));
    }

    [Fact]
    public void Asks_once_a_day_when_the_drive_stays_plugged_in()
    {
        Assert.False(Reminders.ShouldAskAgain(SetUp with { LastBackupUtc = Now.AddHours(-3) }, Now));
        Assert.True(Reminders.ShouldAskAgain(SetUp with { LastBackupUtc = Now.AddHours(-24) }, Now));
        Assert.False(Reminders.ShouldAskAgain(SetUp with { LastBackupUtc = Now.AddDays(-5), LastAskedUtc = Now.AddHours(-1) }, Now));
    }

    [Fact]
    public void Overdue_alert_is_sent_once_a_month()
    {
        Assert.False(Reminders.ShouldAlertOverdue(SetUp with { LastBackupUtc = Now.AddDays(-29) }, Now));
        Assert.True(Reminders.ShouldAlertOverdue(SetUp with { LastBackupUtc = Now.AddDays(-30) }, Now));
        Assert.True(Reminders.ShouldAlertOverdue(SetUp, Now));
        Assert.False(Reminders.ShouldAlertOverdue(SetUp with { LastOverdueAlertUtc = Now.AddDays(-5) }, Now));
    }

    [Fact]
    public async Task Alerts_never_contain_file_names_or_error_text()
    {
        const string Secret = "divorce letter";
        var web = new FakeWeb();
        var sender = Sender(web);
        var result = new BackupResult(BackupOutcome.Finished, 3, 5, Problems: [new(ProblemKind.NoPermission, $@"C:\Users\Sam\{Secret}.docx", "Program")]);
        await sender.AddAsync(Alert.ForResult(result, Now)!);
        try
        {
            throw new IOException($@"Could not open C:\Users\Sam\{Secret}.docx");
        }
        catch (IOException e)
        {
            await sender.AddAsync(Alert.ForCrash(e, Now));
        }

        Assert.True(await sender.SendWaitingAsync());

        Assert.Equal(2, web.Bodies.Count);
        Assert.Contains("NoPermission: 1", web.Bodies[0]);
        Assert.Contains("IOException", web.Bodies[1]);
        foreach (var body in web.Bodies)
        {
            Assert.DoesNotContain(Secret, body);
            Assert.DoesNotContain("Sam", body);
            Assert.DoesNotContain(@"\", body);
        }

        // Nor could one be added by accident: "Code" is the only text, and only fixed codes go into it.
        Assert.Equal(["Code"], typeof(Alert).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.PropertyType == typeof(string)).Select(p => p.Name));
    }

    [Fact]
    public async Task Alerts_wait_while_offline_and_repeats_are_combined()
    {
        var web = new FakeWeb { Online = false };
        var sender = Sender(web);
        for (var n = 0; n < 3; n++)
        {
            await sender.AddAsync(Alert.ForOverdue(30, Now));
        }

        Assert.False(await sender.SendWaitingAsync());
        web.Online = true;
        Assert.True(await Sender(web).SendWaitingAsync());

        Assert.Contains("Happened 3 times", Assert.Single(web.Bodies));
        await sender.AddAsync(Alert.ForOverdue(30, Now));
        await sender.SendWaitingAsync();
        Assert.Single(web.Bodies);
    }

    [Fact]
    public async Task Nothing_is_sent_without_a_support_code()
    {
        var web = new FakeWeb();
        var sender = new AlertSender(Path.Combine(_folder, "none.json"), new HttpClient(web), () => null, "1", "11");
        await sender.AddAsync(Alert.ForTest(Now));
        await sender.SendWaitingAsync();

        Assert.Empty(web.Bodies);
        Assert.False(File.Exists(Path.Combine(_folder, "none.json")));
    }

    [Fact]
    public void Support_codes_must_be_hard_to_guess()
    {
        Assert.True(SupportCode.IsValid(SupportCode.Create()));
        Assert.NotEqual(SupportCode.Create(), SupportCode.Create());
        Assert.False(SupportCode.IsValid("backups"));
        Assert.False(SupportCode.IsValid("../../something/else/here"));
    }

    [Fact]
    public void Ordinary_hiccups_do_not_raise_an_alert()
    {
        Assert.Null(Alert.ForResult(new BackupResult(BackupOutcome.Finished, 5, 5), Now));
        Assert.Null(Alert.ForResult(new BackupResult(BackupOutcome.DriveUnplugged, 1, 5), Now));
        Assert.Null(Alert.ForResult(new BackupResult(BackupOutcome.Finished, 4, 5, Problems: [new(ProblemKind.ProgramOpen, "x", "Outlook")]), Now));
        Assert.NotNull(Alert.ForResult(new BackupResult(BackupOutcome.NotEnoughSpace), Now));
    }

    [Fact]
    public void Every_problem_has_its_own_wording()
    {
        var problems = Enum.GetValues<ProblemKind>().Select(k => Wording.ForProblem(k, "Outlook")).ToList();
        Assert.Equal(problems.Count, problems.Select(p => p.Title).Distinct().Count());
        Assert.All(problems, p => Assert.EndsWith(".", p.Detail));
        Assert.Equal(Enum.GetValues<FolderProblem>().Length, Enum.GetValues<FolderProblem>().Select(Wording.ForFolder).Distinct().Count());
        foreach (var outcome in Enum.GetValues<BackupOutcome>())
        {
            Assert.NotEqual(Wording.Unexpected, Wording.ForOutcome(new BackupResult(outcome)));
        }
    }

    [Theory]
    [InlineData(0, "0 bytes")]
    [InlineData(1536, "2 KB")]
    [InlineData(5_000_000_000, "4.7 GB")]
    [InlineData(200_000_000_000, "186 GB")]
    public void Sizes_are_easy_to_read(long bytes, string expected) => Assert.Equal(expected, Wording.Size(bytes));

    private AlertSender Sender(FakeWeb web) =>
        new(Path.Combine(_folder, "alerts.json"), new HttpClient(web), () => "backup-abcdefghijklmnop", "1.0.0", "10.0.26100", () => Now);

    private sealed class FakeWeb : HttpMessageHandler
    {
        public bool Online { get; set; } = true;

        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!Online)
            {
                throw new HttpRequestException("offline");
            }

            Assert.Equal("https://ntfy.sh/backup-abcdefghijklmnop", request.RequestUri!.ToString());
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
