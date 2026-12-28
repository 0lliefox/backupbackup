using System.Text.Json;
using BackupBackup.Core.Engine;
using BackupBackup.Core.Programs;
using BackupBackup.Core.Storage;

namespace BackupBackup.Core.Settings;

/// <param name="KnownFolder">For example "Pictures". The real location is looked up each time, because OneDrive can move it.</param>
/// <param name="Path">Used when it isn't a known folder.</param>
public sealed record ChosenFolder(string DriveFolder, string? KnownFolder, string? Path);

public sealed record AppSettings
{
    public int Format { get; init; } = 1;

    /// <summary>Tells this person's backups apart from anyone else's on the same drive.</summary>
    public Guid OwnerId { get; init; } = Guid.NewGuid();

    public DateTime? SetUpUtc { get; init; }

    public Guid? BackupId { get; init; }

    public string? DriveName { get; init; }

    public string? DriveSerial { get; init; }

    public IReadOnlyList<ChosenFolder> Folders { get; init; } = [];

    /// <summary>Programs that were unticked. Anything else that is on by default is included as soon as it's found.</summary>
    public IReadOnlyList<string> ProgramsOff { get; init; } = [];

    /// <summary>Programs that are off by default and were ticked.</summary>
    public IReadOnlyList<string> ProgramsOn { get; init; } = [];

    public bool PlaySounds { get; init; } = true;

    public bool StartWithWindows { get; init; } = true;

    /// <summary>The icon has been moved out of the hidden icons once. After that it's left wherever the person puts it.</summary>
    public bool TrayIconShown { get; init; }

    /// <summary>The locked copies of the backup's key, kept so a new drive can use the same password and recovery code.</summary>
    public BackupBackup.Core.Security.BackupLock? Lock { get; init; }

    public DateTime? LastBackupUtc { get; init; }

    /// <summary>Set while a backup runs. Still set at startup means the last one was cut short.</summary>
    public bool BackupRunning { get; init; }

    public DateTime? LastAskedUtc { get; init; }

    public DateTime? LastReminderUtc { get; init; }

    /// <summary>How many days without a backup before a reminder. Zero means never.</summary>
    public int ReminderDays { get; init; } = 14;

    public int RemindersSinceBackup { get; init; }

    /// <summary>What was new when the app last looked, or null if it hasn't. Only means anything if that was after the last backup.</summary>
    public NewFiles? NewFiles { get; init; }

    /// <summary>Folders the app has already suggested after a backup, so each is only mentioned once.</summary>
    public IReadOnlyList<string> MentionedFolders { get; init; } = [];

    public DateTime? LastOverdueAlertUtc { get; init; }

    /// <summary>Encrypted by Windows for this person on this PC.</summary>
    public string? ProtectedSupportCode { get; init; }

    /// <summary>The key for a password-protected backup, encrypted by Windows for this person on this PC.</summary>
    public string? ProtectedKey { get; init; }

    public bool IsSetUp => BackupId is not null && SetUpUtc is not null;

    public bool Includes(KnownProgram program) =>
        program.OnByDefault ? !ProgramsOff.Contains(program.Id) : ProgramsOn.Contains(program.Id);

    public static string UniqueDriveFolder(string name, IEnumerable<ChosenFolder> existing)
    {
        var taken = existing.Select(f => f.DriveFolder).Append(ProgramCatalog.DriveFolder).ToHashSet(PathNames.Comparer);
        var safe = PathNames.SafeFolderName(name);
        var unique = safe;
        for (var n = 2; taken.Contains(unique); n++)
        {
            unique = $"{safe} {n}";
        }

        return unique;
    }
}

public sealed class SettingsFile(string path)
{
    private readonly Lock _lock = new();
    private AppSettings? _current;

    public AppSettings Current
    {
        get
        {
            lock (_lock)
            {
                return _current ??= AtomicFile.Read(path, text => JsonSerializer.Deserialize<AppSettings>(text, CoreJson.Readable)) ?? new AppSettings();
            }
        }
    }

    public AppSettings Update(Func<AppSettings, AppSettings> change)
    {
        lock (_lock)
        {
            var next = change(Current);
            AtomicFile.Write(path, JsonSerializer.Serialize(next, CoreJson.Readable));
            return _current = next;
        }
    }
}

/// <summary>Decides when to ask or remind. Each rule is about not nagging.</summary>
public static class Reminders
{
    /// <summary>The choices offered, in days. Zero means never.</summary>
    public static readonly IReadOnlyList<int> Choices = [7, 14, 30, 0];

    public static readonly TimeSpan OverdueAfter = TimeSpan.FromDays(30);

    /// <summary>This many new photos, documents and so on are worth a reminder before the usual time.</summary>
    public const int ManyNewFiles = 50;

    /// <summary>How long to trust that nothing had changed.</summary>
    private static readonly TimeSpan NothingNewLasts = TimeSpan.FromDays(3);

    private static readonly TimeSpan LookEvery = TimeSpan.FromHours(20);

    /// <summary>How long to hold off looking for new files until the PC isn't being used.</summary>
    private static readonly TimeSpan LongestWaitToLook = TimeSpan.FromDays(2);

    /// <summary>When the drive is left plugged in: once a day at most, and not twice in one evening around midnight.</summary>
    public static bool ShouldAskAgain(AppSettings settings, DateTime nowUtc)
    {
        var last = Latest(settings.LastAskedUtc, settings.LastBackupUtc);
        return settings.ReminderDays > 0
            && (last is null || (nowUtc - last.Value >= TimeSpan.FromHours(12) && nowUtc.ToLocalTime().Date > last.Value.ToLocalTime().Date));
    }

    /// <summary>How long without a backup counts as too long. With reminders off, only the icon by the clock says so.</summary>
    public static TimeSpan OverdueFor(AppSettings settings) => TimeSpan.FromDays(settings.ReminderDays > 0 ? settings.ReminderDays : 30);

    /// <summary>If nothing has changed there's nothing to lose yet, so that waits for a month, in case something was missed.</summary>
    public static bool IsOverdue(AppSettings settings, DateTime nowUtc) =>
        settings.IsSetUp && SinceBackup(settings, nowUtc) is var since && since >= OverdueFor(settings)
        && (since >= OverdueAfter || !IsNothingNew(settings, nowUtc));

    /// <summary>Whether so much is new that it's worth backing up before the usual time.</summary>
    public static bool HasManyNewFiles(AppSettings settings, DateTime nowUtc) =>
        settings.IsSetUp && settings.ReminderDays > 0 && SinceBackup(settings, nowUtc) >= SoonestFor(settings)
        && FoundSinceBackup(settings) is { Personal: >= ManyNewFiles };

    /// <summary>What has been found since the last backup, or null if the app hasn't looked since then.</summary>
    public static NewFiles? FoundSinceBackup(AppSettings settings) =>
        settings.NewFiles is { } found && settings.LastBackupUtc is { } last && found.LookedUtc > last ? found : null;

    public static bool IsNothingNew(AppSettings settings, DateTime nowUtc) =>
        FoundSinceBackup(settings) is { Certain: true, Personal: 0, Others: 0 } found && nowUtc - found.LookedUtc < NothingNewLasts;

    /// <summary>Whether to look for new files: about once a day, and only when the answer could change what happens next.</summary>
    public static bool ShouldLook(AppSettings settings, bool driveConnected, DateTime nowUtc) =>
        !driveConnected && LookFrom(settings) is { } from && nowUtc >= from
        && (FoundSinceBackup(settings) is not { } found || nowUtc - found.LookedUtc >= LookEvery);

    /// <summary>Whether looking can wait for a moment when nobody is using the PC. It can't wait for ever, because some PCs are only on while they're used.</summary>
    public static bool CanWaitToLook(AppSettings settings, DateTime nowUtc) =>
        nowUtc - Latest(LookFrom(settings), FoundSinceBackup(settings)?.LookedUtc) < LongestWaitToLook;

    /// <summary>
    /// Reminders get further apart the longer they're ignored: after 3 days, then a week, then every 2 weeks.
    /// There's only one early reminder about new files. After that it's back to the usual time.
    /// </summary>
    public static bool ShouldRemind(AppSettings settings, bool driveConnected, DateTime nowUtc) =>
        settings.ReminderDays > 0 && !driveConnected
        && (IsOverdue(settings, nowUtc) || (settings.RemindersSinceBackup == 0 && HasManyNewFiles(settings, nowUtc)))
        && (settings.LastReminderUtc is null || nowUtc - settings.LastReminderUtc.Value >= GapFor(settings));

    /// <summary>Nothing interrupts anyone early in the morning or late in the evening.</summary>
    public static bool IsGoodTime(DateTime local) => local.Hour is >= 9 and < 20;

    public static bool ShouldAlertOverdue(AppSettings settings, DateTime nowUtc) =>
        settings.IsSetUp
        && nowUtc - (settings.LastBackupUtc ?? settings.SetUpUtc!.Value) >= OverdueAfter
        && (settings.LastOverdueAlertUtc is null || nowUtc - settings.LastOverdueAlertUtc.Value >= OverdueAfter);

    private static TimeSpan GapFor(AppSettings settings) => settings.RemindersSinceBackup switch
    {
        <= 1 => TimeSpan.FromDays(3),
        2 => TimeSpan.FromDays(7),
        _ => TimeSpan.FromDays(14),
    };

    /// <summary>The soonest an early reminder can come: 3 days, or a week for someone who chose to be reminded monthly.</summary>
    private static TimeSpan SoonestFor(AppSettings settings) => TimeSpan.FromDays(Math.Max(3, settings.ReminderDays / 4));

    /// <summary>When the next reminder could come, which is the first time it's worth looking. Null if there won't be one.</summary>
    private static DateTime? LookFrom(AppSettings settings) =>
        settings.IsSetUp && settings.ReminderDays > 0 && settings.LastBackupUtc is { } last
            ? Latest(last + (settings.RemindersSinceBackup == 0 ? SoonestFor(settings) : OverdueFor(settings)), settings.LastReminderUtc + GapFor(settings))
            : null;

    private static TimeSpan SinceBackup(AppSettings settings, DateTime nowUtc) => nowUtc - (settings.LastBackupUtc ?? settings.SetUpUtc!.Value);

    private static DateTime? Latest(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a > b ? a : b;
}
