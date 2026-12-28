using System.Globalization;
using BackupBackup.Core.Engine;
using BackupBackup.Core.Programs;
using BackupBackup.Core.Recovery;
using BackupBackup.Core.Settings;

namespace BackupBackup.Core;

/// <summary>What happened, and what to do about it.</summary>
public sealed record Message(string Title, string Detail);

/// <summary>
/// Every message about a problem lives here. Each one says what happened, whether files are safe,
/// and what to do next, without technical words.
/// </summary>
public static class Wording
{
    private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-GB");

    public static Message ForOutcome(BackupResult result) => result.Outcome switch
    {
        BackupOutcome.Finished when result.EverythingSaved && result.CheckFinished => new(
            "Everything is backed up and checked",
            $"{(result.FilesSaved == 0 ? "" : $"{Files(result.FilesSaved)} saved. ")}All {Files(result.Totals?.Files ?? result.FilesVerified)} in your backup{(result.Totals is { } t ? $" ({Size(t.Bytes)})" : "")} were read back from the drive, and none are damaged. Remove the drive safely before you unplug it."),
        BackupOutcome.Finished when result.EverythingSaved => new(
            "Everything is backed up",
            $"{Summary(result.Totals, result.FilesSaved)} Remove the drive safely before you unplug it."),
        BackupOutcome.Finished when result.Problems.Count == 0 => new(
            "Everything is backed up, but the drive needs watching",
            $"A regular check found {Files(result.FilesRepaired)} on the drive had been damaged, so {(result.FilesRepaired == 1 ? "it was" : "they were")} saved again from this PC. If this happens again, the drive may be wearing out."),
        BackupOutcome.Finished when result.Problems.Any(p => p.Kind == ProblemKind.Damaged) => new(
            "Some saved files are damaged",
            "A regular check found files on the drive that can no longer be read properly, and this PC doesn't have the same files to save again. The drive may be wearing out, so ask someone to look at it soon."),
        BackupOutcome.Finished when result.Problems.Any(p => p.Kind == ProblemKind.MissingFromDrive) => new(
            "Some files have gone from the drive",
            "A check found files that used to be in your backup but aren't on the drive any more, and this PC doesn't have them either. Everything else is backed up."),
        BackupOutcome.Finished when result.Problems.Any(p => p.Kind == ProblemKind.DiskFailing) => new(
            "This PC's disk may be failing",
            $"{Files(result.Problems.Count)} couldn't be saved. Your other files are safe on the drive. Ask someone to look at this PC soon, and use it as little as you can until then."),
        BackupOutcome.Finished => new(
            "Nearly everything is backed up",
            $"{Files(result.Problems.Count)} couldn't be saved this time. Your other files are safe on the drive."),
        BackupOutcome.Stopped => new(
            "Backup stopped",
            $"{SavedSoFar(result.FilesSaved)} Start again whenever you like and it will carry on from there."),
        BackupOutcome.DriveUnplugged => new(
            "The drive was unplugged",
            result.FilesSaved == 0
                ? "Your files are safe on this PC. Plug the drive back in to carry on."
                : $"{SavedSoFar(result.FilesSaved)} Plug the drive back in to carry on."),
        BackupOutcome.NotEnoughSpace => new(
            "The drive is too full",
            $"This backup needs {Size(result.BytesNeeded)} but only {Size(result.BytesFree)} is free. What's already on the drive is safe."),
        BackupOutcome.ManyFilesChanged => new(
            "A lot of files have changed",
            $"{Files(result.FilesReplaced)} {(result.FilesReplaced == 1 ? "is" : "are")} different from last time, which is unusual. If you've been changing lots of files, that's fine. If not, stop and ask someone to take a look first."),
        BackupOutcome.DriveBusy => new(
            "The drive is being used",
            "Another backup is using this drive, perhaps for someone else signed in to this PC. Wait for it to finish, then try again."),
        _ => Unexpected,
    };

    /// <summary>For example "Your backup holds all 12,345 files (48 GB) from your folders. Checked for damage on 3 December."</summary>
    public static string Summary(BackupTotals? totals, int? savedNow = null)
    {
        var saved = savedNow switch
        {
            null => "",
            0 => "Nothing had changed since last time. ",
            _ => $"{Files(savedNow.Value)} saved. ",
        };
        if (totals is null)
        {
            return saved.TrimEnd();
        }

        var all = totals.Files == 1 ? "the 1 file" : $"all {Files(totals.Files)}";
        var checkedLine = totals.LastCheckedUtc is { } at ? $" Last checked for damage on {at.ToLocalTime().ToString("d MMMM", English)}." : "";
        return $"{saved}Your backup holds {all} ({Size(totals.Bytes)}) from your folders.{checkedLine}";
    }

    public static Message Unexpected { get; } = new(
        "Something went wrong",
        "The backup had to stop. Files already on the drive are safe, and nothing on this PC was changed. Try again, and restart the PC if it happens twice.");

    public static Message ForProblem(ProblemKind kind, string? program = null) => kind switch
    {
        ProblemKind.FolderMissing => new("A folder can't be found", "It may have been moved or renamed. What was saved before is still on the drive. Open Settings to choose it again."),
        ProblemKind.ProgramOpen => new($"{program ?? "A program"} is open", $"Close {program ?? "the program"}, then try again to save these files."),
        ProblemKind.InUse => new("In use by another program", "Close any programs using these files, then try again."),
        ProblemKind.KeptChanging => new("Still being changed", "Something was writing to these files. Close it, then try again."),
        ProblemKind.OnlineOnly => new("Only stored online", "These files are in OneDrive but not on this PC. Check the internet is working, then try again."),
        ProblemKind.NoPermission => new("Windows wouldn't allow it", "Windows blocked access to these. Ask someone who knows this PC to check them."),
        ProblemKind.TooBigForDrive => new("Too big for this drive", "The way this drive is set up, it can't hold files over 4 GB. Ask someone to help change that. The drive would need to be emptied first."),
        ProblemKind.CouldNotRead => new("Couldn't be read", "These files may be damaged. Try opening one to check it."),
        ProblemKind.DiskFailing => new("This PC couldn't read these", "The disk inside this PC may be wearing out. Try again, because it sometimes works another time. If these files matter, ask someone about recovering them."),
        ProblemKind.CouldNotSave => new("Couldn't be saved", "Try again. If it keeps happening, the drive may need checking."),
        ProblemKind.Damaged => new("May be damaged", "The copy on the drive isn't the same as when it was saved. Open the file to check it, and look for an older version if it's wrong."),
        ProblemKind.MissingFromDrive => new("No longer on the drive", "Someone may have deleted or moved these on the drive. If you didn't expect this, ask someone to take a look."),
        _ => new("Not saved", "Try again."),
    };

    public static string ForFolder(FolderProblem problem) => problem switch
    {
        FolderProblem.Missing => "That folder can't be found. Choose another one.",
        FolderProblem.WholeDrive => "That's a whole drive, which includes Windows and programs. Choose the folder your files are in.",
        FolderProblem.OnBackupDrive => "That folder is on your backup drive. Choose one on this PC.",
        FolderProblem.BelongsToWindows => "That folder belongs to Windows. Choose one with your own files in it.",
        FolderProblem.ProgramData => "That folder holds programs' working files as well as yours. Choose a folder inside it, such as Documents or Pictures.",
        _ => "That folder is already being backed up.",
    };

    /// <summary>For example "a week" or "3 weeks".</summary>
    public static string Weeks(int days) => days < 14 ? "a week" : $"{days / 7} weeks";

    /// <summary>What to say when it's time to back up, or null if it isn't yet.</summary>
    public static Message? ForReminder(AppSettings settings, DateTime nowUtc)
    {
        if (settings.LastBackupUtc is not { } last)
        {
            return null;
        }

        var found = Reminders.FoundSinceBackup(settings);
        if (Reminders.IsOverdue(settings, nowUtc))
        {
            return new($"It's been {Weeks((nowUtc - last).Days)} since your last backup",
                found is { Personal: > 0 } ? $"{NewSince(found)} since then. Plug in your backup drive to save {(found.Personal == 1 ? "it" : "them")}."
                : Reminders.IsNothingNew(settings, nowUtc) ? "Nothing seems to have changed since then, but plug in your backup drive to make sure."
                : "Plug in your backup drive to save anything new.");
        }

        return found is not null && Reminders.HasManyNewFiles(settings, nowUtc)
            ? new("You have new files to back up", $"{NewSince(found)} since your last backup {When(last, nowUtc)}. Plug in your backup drive to save them.")
            : null;
    }

    /// <summary>For example "84 photos and 1 document are new or have changed". Only mentions files people make themselves.</summary>
    private static string NewSince(NewFiles found)
    {
        var parts = new (int Count, string Name)[] { (found.Photos, "photo"), (found.Videos, "video"), (found.Recordings, "recording"), (found.Documents, "document") }
            .Where(k => k.Count > 0).Select(k => $"{k.Count.ToString("N0", English)} {k.Name}{(k.Count == 1 ? "" : "s")}").ToList();
        var all = parts.Count == 1 ? parts[0] : $"{string.Join(", ", parts.SkipLast(1))} and {parts[^1]}";
        return found.Personal == 1 ? $"{all} is new or has changed" : $"{all} are new or have changed";
    }

    private static string SavedSoFar(int count) => count switch
    {
        0 => "No files had been copied yet.",
        1 => "The file saved so far is safe.",
        _ => $"The {Files(count)} saved so far are safe.",
    };

    /// <summary>How a drive's copies of files from one PC folder compare with the folder now.</summary>
    public static string ForDriveCopies(PcFolder folder)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder.Path));
        var copies = folder.Files == 1 ? "a copy of 1 file" : $"copies of {Files(folder.Files)}";
        if (folder.NewerOnPc == 0)
        {
            return $"The drive has {copies} from {name}.";
        }

        var newer = folder.Files == 1 ? "It has" : folder.NewerOnPc == folder.Files ? "They all have" : $"{folder.NewerOnPc.ToString("N0", English)} of them {(folder.NewerOnPc == 1 ? "has" : "have")}";
        return $"The drive has {copies} from {name}. {newer} a newer version on this PC{(folder.Covered ? ", which your backup includes" : "")}.";
    }

    public static string ForNewerOnDrive(IReadOnlyList<DriveFile> files) => files.Count == 1
        ? $"The drive has a newer version of \"{Path.GetFileName(files[0].Path)}\" than this PC."
        : $"The drive has newer versions of {Files(files.Count)} than this PC, such as {string.Join(" and ", files.Take(2).Select(f => $"\"{Path.GetFileName(f.Path)}\""))}.";

    public static string ForOnlyOnDrive(IReadOnlyList<DriveFile> files)
    {
        var fullest = files.GroupBy(f => Path.GetDirectoryName(f.RelativePath) ?? "").MaxBy(g => g.Count())!.Key;
        var where = fullest.Length == 0 ? "" : $", for example in \"{string.Join(" > ", fullest.Split('/', '\\'))}\"";
        return files.Count == 1
            ? $"\"{Path.GetFileName(files[0].Path)}\" ({Size(files[0].Size)}) wasn't found on this PC. It may have been deleted from here."
            : $"{Files(files.Count)} ({Size(files.Sum(f => f.Size))}) weren't found on this PC{where}. They may have been deleted from here.";
    }

    public static string Files(int count) => count == 1 ? "1 file" : $"{count.ToString("N0", English)} files";

    public static string Size(long bytes)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        double value = Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1000 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value.ToString(unit < 3 || value >= 100 ? "0" : "0.#", English)} {units[unit]}";
    }

    /// <summary>For example "48 MB and 770 files a second", or null when there's nothing to say.</summary>
    public static string? Speed(double bytesPerSecond, double filesPerSecond) => (bytesPerSecond, filesPerSecond) switch
    {
        ( < 1, _) => null,
        (_, < 2) => $"{Size((long)bytesPerSecond)} a second",
        _ => $"{Size((long)bytesPerSecond)} and {Files((int)filesPerSecond)} a second",
    };

    public static string TimeLeft(TimeSpan time) => time.TotalMinutes switch
    {
        < 1 => "Less than a minute left",
        < 1.5 => "About a minute left",
        < 55 => $"About {Math.Round(time.TotalMinutes)} minutes left",
        < 90 => "About an hour left",
        _ => $"About {Math.Round(time.TotalHours)} hours left",
    };

    /// <summary>For example "today at 14:05", "yesterday", "on Tuesday" or "on 3 March".</summary>
    public static string When(DateTime utc, DateTime nowUtc)
    {
        var local = utc.ToLocalTime();
        var days = (nowUtc.ToLocalTime().Date - local.Date).Days;
        return days switch
        {
            <= 0 => $"today at {local.ToString("HH:mm", English)}",
            1 => "yesterday",
            < 7 => $"on {local.ToString("dddd", English)}",
            _ => $"on {local.ToString(local.Year == nowUtc.ToLocalTime().Year ? "d MMMM" : "d MMMM yyyy", English)}",
        };
    }
}
