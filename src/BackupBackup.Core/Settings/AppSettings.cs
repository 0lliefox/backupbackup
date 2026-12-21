using System.Text.Json;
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

    /// <summary>The locked copies of the backup's key, kept so a new drive can use the same password and recovery code.</summary>
    public BackupBackup.Core.Security.BackupLock? Lock { get; init; }

    public DateTime? LastBackupUtc { get; init; }

    /// <summary>Set while a backup runs. Still set at startup means the last one was cut short.</summary>
    public bool BackupRunning { get; init; }

    public DateTime? LastAskedUtc { get; init; }

    public DateTime? LastReminderUtc { get; init; }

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
    public static readonly TimeSpan RemindAfter = TimeSpan.FromDays(14);
    public static readonly TimeSpan RemindEvery = TimeSpan.FromDays(3);
    public static readonly TimeSpan OverdueAfter = TimeSpan.FromDays(30);

    /// <summary>When the drive is left plugged in: once a day at most, and not twice in one evening around midnight.</summary>
    public static bool ShouldAskAgain(AppSettings settings, DateTime nowUtc)
    {
        var last = Latest(settings.LastAskedUtc, settings.LastBackupUtc);
        return last is null || (nowUtc - last.Value >= TimeSpan.FromHours(12) && nowUtc.ToLocalTime().Date > last.Value.ToLocalTime().Date);
    }

    public static bool ShouldRemind(AppSettings settings, bool driveConnected, DateTime nowUtc) =>
        settings.IsSetUp && !driveConnected
        && nowUtc - (settings.LastBackupUtc ?? settings.SetUpUtc!.Value) >= RemindAfter
        && (settings.LastReminderUtc is null || nowUtc - settings.LastReminderUtc.Value >= RemindEvery);

    public static bool ShouldAlertOverdue(AppSettings settings, DateTime nowUtc) =>
        settings.IsSetUp
        && nowUtc - (settings.LastBackupUtc ?? settings.SetUpUtc!.Value) >= OverdueAfter
        && (settings.LastOverdueAlertUtc is null || nowUtc - settings.LastOverdueAlertUtc.Value >= OverdueAfter);

    private static DateTime? Latest(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a > b ? a : b;
}
