using System.Windows.Threading;
using BackupBackup.App.Windows;
using BackupBackup.Core;
using BackupBackup.Core.Alerts;
using BackupBackup.Core.Engine;
using BackupBackup.Core.Programs;
using BackupBackup.Core.Recovery;
using BackupBackup.Core.Security;
using BackupBackup.Core.Settings;
using BackupBackup.Core.Storage;

namespace BackupBackup.App;

/// <summary>What the main window looks like. The colour says how things stand, and the words always say the same.</summary>
internal enum Look
{
    Calm,
    Ready,
    Saving,
    Done,
    Attention,
}

internal sealed record HomeButton(string Text, Action Click);

internal sealed record HomeState(Look Look, string Title, string Detail, HomeButton? Primary = null, HomeButton? Secondary = null)
{
    public double? Fraction { get; init; }

    /// <summary>Only says how long it's been, so it can be brought up to date at any time.</summary>
    public bool IsWaitingForDrive { get; init; }

    public IReadOnlyList<FileProblem> Problems { get; init; } = [];
}

/// <summary>A question that has to be answered before carrying on. The first button is the safe choice.</summary>
internal sealed record Question(string Title, string Detail, string Safe, string? Other = null, bool AskForPassword = false);

internal enum TrayLook
{
    AllGood,
    Busy,
    NeedsYou,
}

internal sealed record TrayStatus(TrayLook Look, string Text);

internal enum Activity
{
    None,
    Saving,
    Recovering,
}

/// <summary>Runs the app: watches for the drive, does the backups and decides what the main window says. Lives on the UI thread.</summary>
internal sealed class AppController
{
    private static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan LookForDrivesEvery = TimeSpan.FromSeconds(10);
    private readonly SettingsFile _settings = new(AppPaths.Settings);
    private readonly AlertSender _alerts;
    private readonly DispatcherTimer _drivesTimer;
    private readonly DispatcherTimer _checkTimer;
    private readonly DispatcherTimer _progressTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private BackupDrive? _drive;
    private CancellationTokenSource? _stop;
    private CancellationTokenSource? _checking;
    private CancellationTokenSource? _lookingForNewFiles;
    private LatestProgress? _progress;
    private Func<Task>? _whenDriveReturns;
    private Guid _waitingFor;
    private bool _looking;
    private bool _lookAgain;
    private bool _removed;
    private bool _askingToStop;
    private volatile bool _fullSpeed;
    private BusyPrograms? _busyPrograms;
    private string? _askedAboutSerial;
    private DateTime _lastUpdateCheck = DateTime.MinValue;

    public AppController()
    {
        _alerts = new AlertSender(AppPaths.Alerts, new HttpClient { Timeout = TimeSpan.FromSeconds(20) }, () => SupportCodeText, Updater.Version, Environment.OSVersion.Version.ToString());
        _drivesTimer = new DispatcherTimer(LookForDrivesEvery, DispatcherPriority.Background, (_, _) => LookForDrives(), Dispatcher.CurrentDispatcher);
        _checkTimer = new DispatcherTimer(CheckEvery, DispatcherPriority.Background, (_, _) => RegularCheck(starting: false), Dispatcher.CurrentDispatcher);
        _progressTimer.Tick += (_, _) => ShowProgress();
        State = NoDriveState();
    }

    public event Action? StateChanged;

    public event Action? DrivesChanged;

    /// <summary>The person needs to see the window.</summary>
    public event Action? Attention;

    /// <summary>The person has finished with the window for now.</summary>
    public event Action? HideRequested;

    /// <summary>A quiet notice in the corner of the screen.</summary>
    public event Action<string, string>? Notice;

    public Func<Question, Task<string?>> Ask { get; set; } = _ => Task.FromResult<string?>(null);

    /// <summary>The question about stopping no longer makes sense, because the work has finished.</summary>
    public event Action? StopQuestionOutdated;

    public Action OpenSettings { get; set; } = () => { };

    public Action ShowRecovery { get; set; } = () => { };

    public Func<bool> IsWindowOpen { get; set; } = () => true;

    public Updater Updater { get; } = new();

    /// <summary>Whether this person's backup uses a password, even when its drive isn't plugged in.</summary>
    public bool UsesPassword => Settings.Lock is not null || Settings.ProtectedKey is not null;

    /// <summary>
    /// Moves the backup to another drive. The old drive is left exactly as it is. A password-protected backup keeps
    /// the same password and recovery code. Returns false if it couldn't, for example because the password wasn't given.
    /// </summary>
    public async Task<bool> SwitchDriveAsync(BackupDrive drive)
    {
        if (Activity != Activity.None)
        {
            return false;
        }

        var mine = drive.Backups.FirstOrDefault(b => b.Info.OwnerId == Settings.OwnerId);
        var key = Computer.Unprotect(Settings.ProtectedKey);
        BackupStore store;
        if (mine is not null)
        {
            // This drive already has a backup of this PC, for example one used before. Carry on with it.
            // It only needs asking for its password if it was locked with a different one.
            if (mine.Info.Lock is { } existing && (key is null || !IsSameLock(existing, Settings.Lock)))
            {
                key = await AskForKeyAsync(existing);
                if (key is null)
                {
                    return false;
                }
            }

            store = mine;
        }
        else
        {
            if (UsesPassword && (Settings.Lock is null || key is null))
            {
                Show(new HomeState(Look.Attention, "The password is needed", "Plug in your current backup drive too, so the new drive can use the same password."));
                return false;
            }

            store = await Task.Run(() => BackupStore.Create(drive.Root, Settings.OwnerId, Environment.MachineName, Environment.UserName, Settings.Lock));
        }

        Log.Write($"Backup moved to {drive.Name}");
        FinishSetup(drive, store, store.IsLocked ? key : null);
        return true;
    }

    private static bool IsSameLock(BackupBackup.Core.Security.BackupLock a, BackupBackup.Core.Security.BackupLock? b) =>
        b is not null && a.Password.Salt.AsSpan().SequenceEqual(b.Password.Salt);

    public HomeState State { get; private set; }

    public Activity Activity { get; private set; }

    public IReadOnlyList<BackupDrive> AllDrives { get; private set; } = [];

    public AppSettings Settings => _settings.Current;

    public BackupDrive? Drive => _drive;

    public string? SupportCodeText => Computer.Unprotect(Settings.ProtectedSupportCode) is { } code ? System.Text.Encoding.UTF8.GetString(code) : null;

    public void Start()
    {
        LookForDrives();
        _drivesTimer.Start();
        _checkTimer.Start();
        RegularCheck(starting: true);
    }

    public void SaveSettings(Func<AppSettings, AppSettings> change) => _settings.Update(change);

    /// <summary>Finishes setup and starts the first backup.</summary>
    public void FinishSetup(BackupDrive drive, BackupStore store, byte[]? key)
    {
        _settings.Update(s => s with
        {
            BackupId = store.Info.Id,
            DriveName = drive.Name,
            DriveSerial = drive.Serial,
            ProtectedKey = key is null ? null : Computer.Protect(key),
            Lock = store.Info.Lock,
            SetUpUtc = s.SetUpUtc ?? DateTime.UtcNow,
            LastBackupUtc = null,
            RemindersSinceBackup = 0,
            BackupRunning = false,
        });
        _drive = drive with { Backups = BackupStore.FindAll(drive.Root) };
        BackUpAsync().Forget();
    }

    /// <summary>Works out again what needs saving, for example after the folders were changed.</summary>
    public void CheckAgain()
    {
        if (Activity != Activity.None)
        {
            return;
        }

        if (_drive is null)
        {
            Show(NoDriveState());
        }
        else
        {
            CheckDriveAsync().Forget();
        }
    }

    public async Task<bool> SendTestAlertAsync()
    {
        await _alerts.AddAsync(Alert.ForTest(DateTime.UtcNow));
        return await _alerts.SendWaitingAsync();
    }

    public async Task SaveProblemReportAsync()
    {
        var path = await Task.Run(ProblemReport.Save);
        await Ask(path is null
            ? new Question("Couldn't save the report", "There may not be enough room on this PC.", "OK")
            : new Question("Report saved to your Desktop", $"It's called \"{Path.GetFileName(path)}\". Send it to whoever helps you with this PC. It includes the names of files that had problems.", "OK"));
    }

    /// <summary>Tells the person about an unexpected error on screen, and reports it.</summary>
    public async Task ShowUnexpectedErrorAsync(Exception e)
    {
        PlaySound(Look.Attention);
        await ReportAsync(AlertKind.Crash, e);
        await Ask(new Question(Wording.Unexpected.Title, "Your files are safe. If it happens again, restart the PC.", "OK"));
    }

    public async Task ReportAsync(AlertKind kind, Exception e)
    {
        Log.Write(kind.ToString(), e);
        await _alerts.AddAsync(Alert.ForError(kind, e, DateTime.UtcNow));
        await _alerts.SendWaitingAsync();
    }

    public void Stop() => _stop?.Cancel();

    /// <summary>Stops safely and waits for the current file to be put away. Used when Windows is shutting down.</summary>
    public void StopAndWait(TimeSpan limit)
    {
        Stop();
        var until = DateTime.UtcNow + limit;
        while (Activity != Activity.None && DateTime.UtcNow < until)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            Thread.Sleep(20);
        }
    }

    /// <summary>Looks at which drives are connected. Windows tells us when one arrives, and a timer covers for any it misses.</summary>
    public async void LookForDrives()
    {
        if (_looking)
        {
            _lookAgain = true;
            return;
        }

        _looking = true;
        try
        {
            do
            {
                _lookAgain = false;
                var drives = await Task.Run(Drives.List);
                var changed = !drives.Select(d => (d.Root, d.Serial, d.Backups.Count)).SequenceEqual(AllDrives.Select(d => (d.Root, d.Serial, d.Backups.Count)));
                AllDrives = drives;
                if (changed)
                {
                    DrivesChanged?.Invoke();
                }

                await FollowDriveAsync();
            }
            while (_lookAgain);
        }
        catch (Exception e)
        {
            Log.Write("Couldn't look for drives", e);
        }
        finally
        {
            _looking = false;
        }
    }

    /// <summary>Backs up, then reads every saved file back to check it, whether or not a check is due.</summary>
    public Task CheckNowAsync() => BackUpAsync(checkNow: true);

    public async Task BackUpAsync(bool saveUnusualChanges = false, bool checkNow = false)
    {
        if (Activity != Activity.None || _drive is not { } drive || FindStore(drive) is not { } store)
        {
            return;
        }

        if (!await TryUnlockAsync(store))
        {
            return;
        }

        var key = Computer.Unprotect(Settings.ProtectedKey);
        Begin(Activity.Saving, new HomeState(Look.Saving, "Saving your files", "Getting ready. Keep the drive plugged in.", Secondary: StopButton) { Fraction = 0 });
        _settings.Update(s => s with { BackupRunning = true });
        BackupResult result;
        try
        {
            var stop = _stop!.Token;
            var progress = _progress!;
            result = await Task.Run(() =>
            {
                var sources = Computer.SourcesFor(Settings);
                var fullSpeed = new Lazy<Pace>(() => Computer.FullSpeedFor(sources));
                var options = Computer.EngineOptionsFor(drive) with
                {
                    CheckNow = checkNow,
                    IsInUse = () => !_fullSpeed && Computer.IsInUse(),
                    Pace = () => _fullSpeed ? fullSpeed.Value : Pace.OneAtATime,
                };
                var finished = new BackupEngine(store, options, store.IsLocked ? key : null).Run(sources, progress, saveUnusualChanges, stop);
                RememberFiles(finished.Files, store.Info.Id);
                return finished;
            });
        }
        catch (Exception e)
        {
            End();
            _fullSpeed = false;
            ShowOutcome(new HomeState(Look.Attention, Wording.Unexpected.Title, Wording.Unexpected.Detail, new HomeButton("Try again", () => BackUpAsync().Forget())));
            await ReportAsync(AlertKind.BackupFailed, e);
            return;
        }

        End();
        Log.Write($"Backup {result.Outcome}: saved {result.FilesSaved} of {result.FilesToSave}, {result.Problems.Count} problems");
        foreach (var problem in result.Problems.Take(500))
        {
            Log.Write($"  {problem.Kind}: {problem.Path}");
        }

        var now = DateTime.UtcNow;
        _settings.Update(s => s with
        {
            BackupRunning = result.Outcome is BackupOutcome.Stopped or BackupOutcome.DriveUnplugged,
            LastBackupUtc = result.Outcome == BackupOutcome.Finished ? now : s.LastBackupUtc,
            RemindersSinceBackup = result.Outcome == BackupOutcome.Finished ? 0 : s.RemindersSinceBackup,
        });

        // Still wanted if the drive was only unplugged, since the same backup is about to carry on.
        _fullSpeed &= result.Outcome == BackupOutcome.DriveUnplugged;
        ShowResult(result);
        var shown = State;
        if (Alert.ForResult(result, now) is { } alert)
        {
            await _alerts.AddAsync(alert);
            await _alerts.SendWaitingAsync();
        }

        if (result.EverythingSaved)
        {
            await MentionOtherFoldersAsync(shown);
        }
    }

    /// <summary>
    /// Points out folders that hold someone's own files but aren't being backed up. It adds a line to the finished
    /// screen rather than asking a question, and never mentions the same folder twice.
    /// </summary>
    private async Task MentionOtherFoldersAsync(HomeState finished)
    {
        try
        {
            var chosen = Settings.Folders.Select(Computer.PathOf).ToList();
            var places = PersonalPlaces(_drive?.Root);
            var found = await Task.Run(() => FolderSuggestions.Find(places, chosen));
            var fresh = found.Where(f => !Settings.MentionedFolders.Contains(f.Path, StringComparer.OrdinalIgnoreCase)).ToList();
            if (fresh.Count == 0 || !ReferenceEquals(State, finished))
            {
                return;
            }

            NoteMentioned(fresh);
            var names = string.Join(" and ", fresh.Take(2).Select(f => $"\"{Path.GetFileName(f.Path)}\""));
            Show(finished with
            {
                Detail = finished.Detail + "\n\n" + (fresh.Count == 1
                    ? $"Another folder has files of yours in it but isn't being backed up: {names}."
                    : $"{fresh.Count} other folders have files of yours in them but aren't being backed up, including {names}."),
                Secondary = new HomeButton("See other folders", () => OpenSettings()),
            });
        }
        catch (Exception e)
        {
            // Only a suggestion, so never worth interrupting for.
            Log.Write("Couldn't look for other folders", e);
        }
    }

    /// <summary>Where people keep their own files: their user folder, and the top of any drive fitted in the PC.</summary>
    public IReadOnlyList<string> PersonalPlaces(string? backupDrive) =>
    [
        Computer.ProfileFolder,
        Path.GetPathRoot(Environment.SystemDirectory)!,
        .. AllDrives.Where(d => d.IsFitted && d.Backups.Count == 0 && !d.Root.Equals(backupDrive, StringComparison.OrdinalIgnoreCase)).Select(d => d.Root),
    ];

    /// <summary>Compares the files on a drive, other than backups, with this PC. Returns null if the drive can't be read.</summary>
    public async Task<DriveScan?> CompareDriveAsync(BackupDrive drive, IReadOnlyList<ChosenFolder> folders, CancellationToken cancel)
    {
        var places = PersonalPlaces(drive.Root);
        var chosen = folders.Select(Computer.PathOf).ToList();
        try
        {
            var scan = await Task.Run(() => DriveContents.Scan(drive.Root, places, chosen, cancel), cancel);
            return Directory.Exists(drive.Root) ? scan : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write("Couldn't look at the drive", e);
            return null;
        }
    }

    public void NoteMentioned(IEnumerable<SuggestedFolder> folders)
    {
        var fresh = folders.Select(f => f.Path).Except(Settings.MentionedFolders, StringComparer.OrdinalIgnoreCase).ToList();
        if (fresh.Count > 0)
        {
            _settings.Update(s => s with { MentionedFolders = [.. s.MentionedFolders, .. fresh] });
        }
    }

    /// <summary>Copies files from a backup to this PC. If the drive is unplugged, carries on when it comes back.</summary>
    public async Task RecoverAsync(Guid backupId, byte[]? key, IReadOnlyList<StoredFile>? picked, Action? finished = null)
    {
        if (Activity != Activity.None || FindStore(backupId) is not { } store)
        {
            return;
        }

        // Kept relative to the backup, because the drive's letter can change when it's plugged back in.
        picked = picked?.Select(f => Path.IsPathRooted(f.FullPath) ? f with { FullPath = Path.GetRelativePath(store.Folder, f.FullPath) } : f).ToList();
        Begin(Activity.Recovering, new HomeState(Look.Saving, "Getting your files back", "Getting ready. Keep the drive plugged in.", Secondary: StopButton) { Fraction = 0 });
        RecoveryResult result;
        try
        {
            var stop = _stop!.Token;
            var progress = _progress!;
            result = await Task.Run(() =>
            {
                var service = new RecoveryService(store, new EngineOptions(), key);
                var items = picked is null
                    ? service.PlanEverything(Computer.FindUsualFolder, Computer.ProfileFolder, AppPaths.RecoveredFiles)
                    : RecoveryService.PlanPicked(picked.Select(f => f with { FullPath = Path.Combine(store.Folder, f.FullPath) }), AppPaths.RecoveredFiles);
                return service.Recover(items, AppPaths.RecoveredFiles, progress, stop);
            });
        }
        catch (Exception e)
        {
            End();
            ShowOutcome(new HomeState(Look.Attention, "Something went wrong", "Not all of your files could be brought back. Your backup is still safe on the drive. Try again.",
                new HomeButton("Try again", () => RecoverAsync(backupId, key, picked, finished).Forget()), new HomeButton("Close", CheckAgain)));
            await ReportAsync(AlertKind.RecoveryFailed, e);
            return;
        }

        End();
        Log.Write($"Recovery {result.Outcome}: {result.Recovered} recovered, {result.AlreadyThere} already there, {result.Problems.Count} problems");
        ShowRecovered(result, backupId, picked is null, () => RecoverAsync(backupId, key, picked, finished), finished ?? CheckAgain);
    }

    public BackupStore? FindStore(Guid id) => AllDrives.SelectMany(d => d.Backups).FirstOrDefault(b => b.Info.Id == id);

    public async Task RemoveDriveAsync()
    {
        if (_drive is not { } drive || Activity != Activity.None)
        {
            return;
        }

        _checking?.Cancel();
        if (await Task.Run(() => Drives.TryRemove(drive.Root)))
        {
            _removed = true;
            Show(new HomeState(Look.Done, "You can unplug the drive now", "Keep it somewhere safe, away from this PC."));
            LookForDrives();
        }
        else
        {
            Show(new HomeState(Look.Attention, "The drive is still being used", "Close any windows showing files on the drive, wait a minute, then try again. If it still won't work, shut down the PC before you unplug it.",
                new HomeButton("Try again", () => RemoveDriveAsync().Forget())));
        }
    }

    private HomeButton StopButton => new("Stop safely", () => ConfirmStopAsync().Forget());

    /// <summary>For a first backup, when getting it finished matters more than using the PC meanwhile.</summary>
    private HomeButton SpeedButton => new(_fullSpeed ? "Go easier on the PC" : "Full speed", () =>
    {
        _fullSpeed = !_fullSpeed;
        Log.Write(_fullSpeed ? "Full speed chosen" : "Full speed turned off");
        ShowProgress();
    });

    private HomeButton RemoveButton => new("Safely remove drive", () => RemoveDriveAsync().Forget());

    private HomeButton BackUpButton(string text = "Back up now") => new(text, () => BackUpAsync().Forget());

    public async Task<bool> ConfirmStopAsync()
    {
        var recovering = Activity == Activity.Recovering;
        _askingToStop = true;
        PlaySound(Look.Attention);
        var answer = await Ask(new Question(
            recovering ? "Still getting your files back" : "Still saving your files",
            recovering
                ? "If you stop now, the files brought back so far will stay on this PC, and you can carry on later."
                : "If you stop now, the files saved so far will be safe, but the rest won't be backed up until next time.",
            "Keep going", "Stop safely"));
        _askingToStop = false;
        if (answer == "Stop safely")
        {
            Stop();
            return true;
        }

        return false;
    }

    private async Task FollowDriveAsync()
    {
        if (_whenDriveReturns is { } carryOn && Activity == Activity.None && AllDrives.Any(d => d.Backups.Any(b => b.Info.Id == _waitingFor)))
        {
            _whenDriveReturns = null;
            _drive = AllDrives.FirstOrDefault(d => d.Backups.Any(b => b.Info.Id == Settings.BackupId)) ?? _drive;
            Attention?.Invoke();
            await carryOn();
            return;
        }

        if (!Settings.IsSetUp)
        {
            return;
        }

        var match = AllDrives.FirstOrDefault(d => d.Backups.Any(b => b.Info.Id == Settings.BackupId));
        if (match is null)
        {
            var was = _drive;
            _drive = null;
            _checking?.Cancel();
            if (was is not null && Activity == Activity.None && _whenDriveReturns is null && !_removed)
            {
                Show(NoDriveState());
            }

            _removed = false;
            return;
        }

        if (match.Serial != Settings.DriveSerial)
        {
            // The right backup on a different drive: a copy, or the drive was set up again.
            if (_askedAboutSerial != match.Serial)
            {
                _askedAboutSerial = match.Serial;
                Attention?.Invoke();
                Show(new HomeState(Look.Attention, "Is this your backup drive?", $"\"{match.Name}\" holds your backup, but it isn't the drive you used last time. If you copied your backup to a new drive, that's fine.",
                    new HomeButton("Use this drive", () =>
                    {
                        _settings.Update(s => s with { DriveSerial = match.Serial, DriveName = match.Name });
                        LookForDrives();
                    }),
                    new HomeButton("Not now", () => Show(NoDriveState()))));
            }

            return;
        }

        var arrived = _drive is null;
        _drive = match;
        _lookingForNewFiles?.Cancel();
        if (Settings.Lock is null && FindStore(match)?.Info.Lock is { } found)
        {
            _settings.Update(st => st with { Lock = found });
        }

        _removed = false;
        if (arrived && Activity == Activity.None)
        {
            Attention?.Invoke();
            await CheckDriveAsync();
        }
    }

    private void WaitForDrive(Guid backupId, Func<Task> carryOn)
    {
        _waitingFor = backupId;
        _whenDriveReturns = carryOn;
        LookForDrives();
    }

    /// <summary>Says what's new since last time, and offers to save it.</summary>
    private async Task CheckDriveAsync()
    {
        if (_drive is not { } drive || FindStore(drive) is not { } store)
        {
            return;
        }

        _checking?.Cancel();
        var checking = _checking = new CancellationTokenSource();
        _settings.Update(s => s with { LastAskedUtc = DateTime.UtcNow });
        var interrupted = Settings.BackupRunning;
        Show(new HomeState(Look.Ready, "Your backup drive is connected", "Checking what has changed since last time.", BackUpButton(interrupted ? "Carry on" : "Back up now"), NotNow));
        try
        {
            var (changes, problems, totals, files) = await Task.Run(() =>
                new BackupEngine(store, Computer.EngineOptionsFor(drive)).Preview(Computer.SourcesFor(Settings), checking.Token));
            if (checking.IsCancellationRequested || Activity != Activity.None)
            {
                return;
            }

            if (changes.Total == 0 && problems.Count == 0)
            {
                Task.Run(() => RememberFiles(files, store.Info.Id)).Forget();
                _settings.Update(s => s with { LastBackupUtc = DateTime.UtcNow, BackupRunning = false, RemindersSinceBackup = 0 });
                Show(new HomeState(Look.Done, "Everything is already backed up", $"Nothing has changed since last time. {Wording.Summary(totals)} Remove the drive safely before you unplug it.", RemoveButton));
                return;
            }

            var are = changes.Total == 1 ? "is" : "are";
            var detail = interrupted ? $"Your last backup didn't finish, but nothing was lost. {Wording.Files(changes.Total)} {are} left to save."
                : changes.Total == 0 ? "No files have changed, but some folders couldn't be checked."
                : Settings.LastBackupUtc is { } last ? $"{Wording.Files(changes.Total)} {are} new or {(changes.Total == 1 ? "has" : "have")} changed since your last backup {Wording.When(last, DateTime.UtcNow)}."
                : $"{Wording.Files(changes.Total)} {are} ready to be saved.";
            Show(State with { Detail = detail });
        }
        catch (OperationCanceledException)
        {
            // The drive went, or a backup started.
        }
        catch (Exception e)
        {
            // Not worth stopping for: the backup itself will say what's wrong.
            Log.Write("Couldn't check for changes", e);
            if (Activity == Activity.None && !checking.IsCancellationRequested)
            {
                Show(State with { Detail = "Back up now to save anything that has changed." });
            }
        }
    }

    private HomeButton NotNow => new("Not now", () =>
    {
        _checking?.Cancel();
        Show(new HomeState(Look.Calm, "Not backed up yet", "You can start whenever you like while the drive is plugged in.", BackUpButton()));
        HideRequested?.Invoke();
    });

    private void ShowResult(BackupResult result)
    {
        var words = Wording.ForOutcome(result);
        var state = result.Outcome switch
        {
            BackupOutcome.Finished when result.EverythingSaved => new HomeState(Look.Done, words.Title, words.Detail, RemoveButton),
            BackupOutcome.Finished when result.Problems.Count == 0 => new HomeState(Look.Attention, words.Title, words.Detail, RemoveButton),
            BackupOutcome.Finished => new HomeState(Look.Attention, words.Title, words.Detail, BackUpButton("Try again"), RemoveButton),
            BackupOutcome.Stopped => new HomeState(Look.Calm, words.Title, words.Detail, BackUpButton("Carry on"), RemoveButton),
            BackupOutcome.DriveUnplugged => new HomeState(Look.Attention, words.Title, words.Detail, Secondary: new HomeButton("Finish later", () =>
            {
                _whenDriveReturns = null;
                Show(NoDriveState());
            })),
            BackupOutcome.NotEnoughSpace => new HomeState(Look.Attention, words.Title,
                words.Detail + (result.OlderVersionsSize > 0 ? $" Older versions of your files take up {Wording.Size(result.OlderVersionsSize)} and can be cleared." : " You could back up fewer folders, or use a bigger drive."),
                result.OlderVersionsSize > 0 ? new HomeButton("Clear older versions", () => ClearOlderVersionsAsync(result.OlderVersionsSize).Forget()) : BackUpButton("Try again"),
                new HomeButton("Back up less", () => OpenSettings())),
            BackupOutcome.ManyFilesChanged => new HomeState(Look.Attention, words.Title, words.Detail,
                new HomeButton("Don't save yet", () => Show(new HomeState(Look.Calm, "Nothing was saved", "Your earlier backup is untouched. Ask someone to look at your files before backing up again.", BackUpButton()))),
                new HomeButton("Save them anyway", () => BackUpAsync(saveUnusualChanges: true).Forget())),
            _ => new HomeState(Look.Attention, words.Title, words.Detail, BackUpButton("Try again")),
        };
        ShowOutcome(state with { Problems = result.Problems });
        if (result.Outcome == BackupOutcome.DriveUnplugged)
        {
            WaitForDrive(Settings.BackupId!.Value, () => BackUpAsync());
        }
    }

    private void ShowRecovered(RecoveryResult result, Guid backupId, bool everything, Func<Task> again, Action finished)
    {
        var where = everything ? "Your files are back in their usual folders." : "They're in the \"Recovered files\" folder on your Desktop.";
        var kept = result.KeptBoth > 0 ? $" {Wording.Files(result.KeptBoth)} on this PC {(result.KeptBoth == 1 ? "was" : "were")} different, so both were kept." : "";
        var done = new HomeButton("Finish", finished);
        var open = new HomeButton("Show me the files", () => OpenFolder(AppPaths.RecoveredFiles));
        ShowOutcome(result.Outcome switch
        {
            BackupOutcome.Finished when result.Problems.Count == 0 && result.Recovered == 0 => new HomeState(Look.Done, "Your files are already here", "Everything you picked is already on this PC.", done),
            BackupOutcome.Finished when result.Problems.Count == 0 => new HomeState(Look.Done, $"{Wording.Files(result.Recovered)} brought back", where + kept,
                done, Directory.Exists(AppPaths.RecoveredFiles) ? open : null),
            BackupOutcome.Finished => new HomeState(Look.Attention, "Most of your files are back", $"{Wording.Files(result.Problems.Count)} had a problem. {where}{kept}", done, new HomeButton("Try again", () => again().Forget())),
            BackupOutcome.NotEnoughSpace => new HomeState(Look.Attention, "This PC is too full", $"Your files need {Wording.Size(result.BytesNeeded)} but only {Wording.Size(result.BytesFree)} is free on this PC. Nothing was changed.", done, new HomeButton("Try again", () => again().Forget())),
            BackupOutcome.DriveUnplugged => new HomeState(Look.Attention, "The drive was unplugged", $"{Wording.Files(result.Recovered)} brought back so far. Plug the drive back in to carry on.", Secondary: new HomeButton("Finish later", () =>
            {
                _whenDriveReturns = null;
                finished();
            })),
            _ => new HomeState(Look.Calm, "Stopped", $"{Wording.Files(result.Recovered)} brought back so far. Your backup is unchanged.", new HomeButton("Carry on", () => again().Forget()), done),
        } with { Problems = result.Problems });
        if (result.Outcome == BackupOutcome.DriveUnplugged)
        {
            WaitForDrive(backupId, again);
        }
    }

    public static void OpenFolder(string folder)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            Log.Write("Couldn't open a folder", e);
        }
    }

    private async Task ClearOlderVersionsAsync(long size)
    {
        var answer = await Ask(new Question("Clear older versions?", $"This frees {Wording.Size(size)}. The newest copy of every file stays on the drive, but you won't be able to go back to how files used to be. This can't be undone.", "Keep them", "Clear older versions"));
        if (answer != "Clear older versions" || _drive is not { } drive || FindStore(drive) is not { } store)
        {
            return;
        }

        Begin(Activity.Saving, new HomeState(Look.Saving, "Making room", "Clearing older versions. Keep the drive plugged in.") { Fraction = 0 });
        try
        {
            await Task.Run(() =>
            {
                using var reserved = store.Reserve();
                store.ClearOlderVersions();
            });
        }
        catch (Exception e)
        {
            End();
            ShowOutcome(new HomeState(Look.Attention, "Couldn't make room", "The older versions couldn't be cleared. Your newest copies are safe. Check the drive is plugged in, then try again.", BackUpButton("Try again")));
            await ReportAsync(AlertKind.BackupFailed, e);
            return;
        }

        End();
        await BackUpAsync();
    }

    /// <summary>Asks for the password if this PC doesn't have it, for example after signing in to Windows was reset.</summary>
    private async Task<bool> TryUnlockAsync(BackupStore store)
    {
        if (store.Info.Lock is not { } backupLock || Computer.Unprotect(Settings.ProtectedKey) is not null)
        {
            return true;
        }

        var key = await AskForKeyAsync(backupLock);
        if (key is not null)
        {
            _settings.Update(s => s with { ProtectedKey = Computer.Protect(key) });
        }

        return key is not null;
    }

    public async Task<byte[]?> AskForKeyAsync(BackupLock backupLock)
    {
        var detail = "Enter the password you chose for this backup, or the recovery code you were given.";
        while (await Ask(new Question("This backup has a password", detail, "Cancel", "Unlock", AskForPassword: true)) is { } typed && typed != "Cancel")
        {
            if (await Task.Run(() => backupLock.TryOpen(typed)) is { } key)
            {
                return key;
            }

            detail = "That isn't the right password or recovery code. Check it and try again.";
        }

        return null;
    }

    private BackupStore? FindStore(BackupDrive drive) => drive.Backups.FirstOrDefault(b => b.Info.Id == Settings.BackupId);

    private HomeState NoDriveState() => DescribeNoDrive() with { IsWaitingForDrive = true };

    private HomeState DescribeNoDrive()
    {
        if (Settings.LastBackupUtc is not { } last)
        {
            return new HomeState(Look.Calm, "Ready for your first backup", "Plug in your backup drive to begin.");
        }

        return Wording.ForReminder(Settings, DateTime.UtcNow) is { } reminder
            ? new HomeState(Look.Attention, reminder.Title, reminder.Detail)
            : new HomeState(Look.Calm, $"Last backed up {Wording.When(last, DateTime.UtcNow)}", "Plug in your backup drive whenever you want to back up again.");
    }

    private void Show(HomeState state)
    {
        State = state;
        StateChanged?.Invoke();
        StatusChanged?.Invoke(Status);
    }

    /// <summary>Changes to what the icon by the clock should show.</summary>
    public event Action<TrayStatus>? StatusChanged;

    /// <summary>A quick answer to "is my backup all right?", for the icon by the clock.</summary>
    public TrayStatus Status
    {
        get
        {
            var now = DateTime.UtcNow;
            if (Activity == Activity.Saving)
            {
                return new TrayStatus(TrayLook.Busy, "Backup Backup is saving your files");
            }

            if (Activity == Activity.Recovering)
            {
                return new TrayStatus(TrayLook.Busy, "Backup Backup is getting your files back");
            }

            if (!Settings.IsSetUp)
            {
                return new TrayStatus(TrayLook.NeedsYou, "Backup Backup isn't set up yet");
            }

            if (Settings.LastBackupUtc is not { } last)
            {
                return new TrayStatus(TrayLook.NeedsYou, "Backup Backup: not backed up yet");
            }

            if (Reminders.IsOverdue(Settings, now))
            {
                return new TrayStatus(TrayLook.NeedsYou, $"Backup Backup: last backed up {Wording.When(last, now)}. Plug in your drive to back up.");
            }

            if (_drive is null && Reminders.HasManyNewFiles(Settings, now))
            {
                return new TrayStatus(TrayLook.NeedsYou, "Backup Backup: you have new files to back up. Plug in your drive to save them.");
            }

            return State.Look == Look.Attention
                ? new TrayStatus(TrayLook.NeedsYou, $"Backup Backup: {State.Title}")
                : new TrayStatus(TrayLook.AllGood, $"Backup Backup: last backed up {Wording.When(last, now)}");
        }
    }

    /// <summary>Shows how a backup or recovery ended, with a sound in case the person has walked away.</summary>
    private void ShowOutcome(HomeState state)
    {
        Show(state);
        Attention?.Invoke();
        PlaySound(state.Look);
    }

    private void PlaySound(Look look)
    {
        if (!Settings.PlaySounds)
        {
            return;
        }

        if (look == Look.Done)
        {
            Sounds.Done();
        }
        else if (look == Look.Attention)
        {
            Sounds.NeedsAttention();
        }
    }

    private void Begin(Activity activity, HomeState state)
    {
        _checking?.Cancel();
        _lookingForNewFiles?.Cancel();
        _whenDriveReturns = null;
        Activity = activity;
        _stop = new CancellationTokenSource();
        _progress = new LatestProgress();
        Computer.StayAwake(true);
        _busyPrograms = activity == Activity.Saving ? new BusyPrograms() : null;
        Show(state);
        _progressTimer.Start();
    }

    private void End()
    {
        _progressTimer.Stop();
        Computer.StayAwake(false);
        _busyPrograms?.Dispose();
        _busyPrograms = null;
        Activity = Activity.None;
        _stop?.Dispose();
        _stop = null;
        if (_askingToStop)
        {
            StopQuestionOutdated?.Invoke();
        }
    }

    private void ShowProgress()
    {
        if (_progress is not { Latest: { } latest } progress || Activity == Activity.None)
        {
            return;
        }

        if (_stop?.IsCancellationRequested == true)
        {
            Show(State with { Title = "Stopping safely", Detail = "Finishing the current file.", Primary = null, Secondary = null });
        }
        else if (latest.Phase == BackupPhase.Verifying)
        {
            // Everything is already saved by now, so stopping here loses nothing.
            Show(State with
            {
                Title = "Checking your backup",
                Detail = $"Your files are saved. Now making sure the drive can still read them, which happens once a month. {latest.FilesDone:N0} of {Wording.Files(latest.FilesTotal)} checked.",
                Fraction = latest.FilesTotal == 0 ? 1 : (double)latest.FilesDone / latest.FilesTotal,
                Primary = null,
                Secondary = new HomeButton("Stop checking", Stop),
            });
        }
        else if (latest.Phase == BackupPhase.Checking)
        {
            Show(State with { Detail = "Checking what needs copying. Keep the drive plugged in." });
        }
        else if (latest.Phase == BackupPhase.Finishing || latest.FilesTotal == 0)
        {
            Show(State with { Detail = "Nearly done. Keep the drive plugged in.", Fraction = 1, Primary = null });
        }
        else
        {
            var left = progress.TimeLeft is { } time ? $" {Wording.TimeLeft(time)}." : "";
            Show(State with
            {
                Detail = $"{latest.FilesDone:N0} of {Wording.Files(latest.FilesTotal)}.{left} Keep the drive plugged in.\n\n{SavingNote(progress)}".TrimEnd(),
                Fraction = latest.Fraction,
                Primary = Activity == Activity.Saving ? SpeedButton : null,
            });
        }
    }

    /// <summary>How fast it's going, and anything worth knowing about why.</summary>
    private string SavingNote(LatestProgress progress)
    {
        if (progress.IsStuck)
        {
            return "One file is taking a long time. It's still working, so leave it running.";
        }

        var speed = progress.Speed is { } now ? $"Saving {now}. " : "";
        return Activity != Activity.Saving ? speed
            : _busyPrograms?.Busiest is { } program ? $"{speed}{program} is keeping this PC busy. Closing it would speed this up."
            : speed + (_fullSpeed ? "This PC may be slow until it's finished." : "");
    }

    /// <summary>Reminders, alerts and updates. Runs every few minutes and is careful to do nothing during a backup.</summary>
    private async void RegularCheck(bool starting)
    {
        try
        {
            RemindAsync(starting).Forget();
            var now = DateTime.UtcNow;
            if (Reminders.ShouldAlertOverdue(Settings, now))
            {
                _settings.Update(s => s with { LastOverdueAlertUtc = now });
                await _alerts.AddAsync(Alert.ForOverdue((now - (Settings.LastBackupUtc ?? Settings.SetUpUtc!.Value)).Days, now));
            }

            await _alerts.SendWaitingAsync();
            StatusChanged?.Invoke(Status);
            if (now - _lastUpdateCheck > TimeSpan.FromHours(20))
            {
                _lastUpdateCheck = now;
                await Updater.PrepareAsync();
            }

            if (Updater.IsReady && Activity == Activity.None && !IsWindowOpen() && _whenDriveReturns is null)
            {
                Updater.InstallAndRestart("--background", "--updated");
            }
        }
        catch (Exception e)
        {
            Log.Write("A regular check failed", e);
        }
    }

    private async Task RemindAsync(bool starting)
    {
        // The PC is busy while it starts, even if nobody has touched it yet.
        if (_lookingForNewFiles is not null || !await LookForNewFilesAsync(isBusy: starting || Computer.IsInUse()))
        {
            return;
        }

        var now = DateTime.UtcNow;
        if (Activity != Activity.None || !Reminders.IsGoodTime(DateTime.Now))
        {
            return;
        }

        if (_drive is not null && !IsWindowOpen() && Reminders.ShouldAskAgain(Settings, now))
        {
            await AskAboutChangesAsync();
        }
        else if (Reminders.ShouldRemind(Settings, _drive is not null, now))
        {
            _settings.Update(s => s with { LastReminderUtc = now, RemindersSinceBackup = s.RemindersSinceBackup + 1 });
            Show(NoDriveState());
            Log.Write($"Reminded: {State.Title}");
            Notice?.Invoke(State.Title, State.Detail);
        }
    }

    /// <summary>
    /// While the drive is away, looks at what has changed on this PC, if that's due. Returns false if the answer
    /// isn't known yet, so any reminder should wait for it.
    /// </summary>
    private async Task<bool> LookForNewFilesAsync(bool isBusy)
    {
        var settings = Settings;
        if (Activity != Activity.None || !Reminders.ShouldLook(settings, _drive is not null, DateTime.UtcNow))
        {
            return true;
        }

        if (isBusy && Reminders.CanWaitToLook(settings, DateTime.UtcNow))
        {
            return false;
        }

        using var looking = _lookingForNewFiles = new CancellationTokenSource();
        try
        {
            var stop = looking.Token;
            var found = await Computer.RunQuietly(() => FindNewFiles(settings, stop));
            if (stop.IsCancellationRequested || Settings.LastBackupUtc != settings.LastBackupUtc)
            {
                return false;
            }

            _settings.Update(s => s with { NewFiles = found });
            if (State.IsWaitingForDrive)
            {
                Show(NoDriveState());
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            _lookingForNewFiles = null;
        }
    }

    private static NewFiles FindNewFiles(AppSettings settings, CancellationToken stop)
    {
        var now = DateTime.UtcNow;
        try
        {
            if (FileList.Read(AppPaths.FileList, settings.BackupId!.Value) is not { } before)
            {
                Log.Write("Can't tell what's new, because there's no list from the last backup");
                return NewFiles.Unknown(now);
            }

            var took = System.Diagnostics.Stopwatch.StartNew();
            var (files, problems) = Scanner.Scan(Computer.FoldersFor(settings), stop);
            var found = before.Compare(files, couldCheckAll: problems.Count == 0, now);
            Log.Write($"Looked for new files in {took.Elapsed.TotalSeconds:0.0}s: {found.Personal} personal and {found.Others} other of {files.Count}, {problems.Count} problems, {(found.Certain ? "certain" : "not certain")}");
            return found;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write("Couldn't look for new files", e);
            return NewFiles.Unknown(now);
        }
    }

    /// <summary>Keeps a list of what has been backed up, to notice what's new later. Going without only means reminding by time alone.</summary>
    private static void RememberFiles(FileList? files, Guid backupId)
    {
        try
        {
            files?.Write(AppPaths.FileList, backupId);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write("Couldn't keep a list of the files", e);
        }
    }

    /// <summary>The drive has been left plugged in: only interrupt if something has changed.</summary>
    private async Task AskAboutChangesAsync()
    {
        await CheckDriveAsync();
        if (State.Look == Look.Ready)
        {
            Attention?.Invoke();
        }
    }

    /// <summary>Keeps the newest progress for the window to read, so a fast backup doesn't flood it.</summary>
    private sealed class LatestProgress : IProgress<BackupProgress>
    {
        private readonly SpeedMeter _meter = new();
        private long _savingSince;

        public BackupProgress? Latest { get; private set; }

        /// <summary>An estimate once there's enough to go on.</summary>
        public TimeSpan? TimeLeft => Measure() is { } p ? _meter.TimeLeft(p.FilesTotal - p.FilesDone, p.BytesTotal - p.BytesDone) : null;

        public string? Speed => Measure() is null ? null : Wording.Speed(_meter.BytesPerSecond, _meter.FilesPerSecond);

        public bool IsStuck => Measure() is not null && _meter.IsStuck;

        public void Report(BackupProgress value)
        {
            if (value.Phase == BackupPhase.Saving && Latest?.Phase != BackupPhase.Saving)
            {
                _savingSince = Environment.TickCount64;
            }

            Latest = value;
        }

        /// <summary>Only called by the window, which looks often enough to notice when nothing is moving.</summary>
        private BackupProgress? Measure()
        {
            if (Latest is not { Phase: BackupPhase.Saving } latest)
            {
                return null;
            }

            _meter.Add(TimeSpan.FromMilliseconds(Environment.TickCount64 - _savingSince), latest.FilesDone, latest.BytesDone);
            return latest;
        }
    }
}
