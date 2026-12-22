using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using BackupBackup.App.Windows;
using BackupBackup.Core;
using BackupBackup.Core.Engine;
using BackupBackup.Core.Settings;

namespace BackupBackup.App.Views;

/// <summary>Everything that can be changed after setup. Each change is saved as it's made.</summary>
internal sealed partial class SettingsView : UserControl, IDisposable
{
    private readonly AppController _controller;
    private readonly Action _done;
    private readonly FolderList _folders;
    private bool _putting;

    public SettingsView(AppController controller, Action done, Action changeDrive, Action<BackupDrive> compare)
    {
        _controller = controller;
        _done = done;
        ChangeDrive = changeDrive;
        Compare = compare;
        InitializeComponent();
        _folders = new FolderList(controller, controller.Settings.Folders, warn: true);
        _folders.Changed += () =>
        {
            _controller.SaveSettings(s => s with { Folders = _folders.Folders });
            ShowPrograms();
        };
        Folders.Content = _folders;
        Support.Content = new SupportPanel(controller);
        PlaySounds.IsChecked = controller.Settings.PlaySounds;
        PlaySounds.WhenToggled(on => controller.SaveSettings(s => s with { PlaySounds = on }));
        StartWithWindows.IsChecked = controller.Settings.StartWithWindows;
        StartWithWindows.WhenToggled(on =>
        {
            if (!_putting)
            {
                SetStartWithWindowsAsync(on).Forget();
            }
        });
        ShowReminders();
        VersionText.Text = $"This is version {Updater.Version}. Updates are checked for and installed by themselves.";
        if (controller.Updater.ReadyVersion is { } ready)
        {
            ShowReady(ready);
        }

        controller.DrivesChanged += ShowDrive;
        ShowDrive();
        ShowPrograms();
    }

    private Action ChangeDrive { get; }

    private Action<BackupDrive> Compare { get; }

    public void Dispose() => _controller.DrivesChanged -= ShowDrive;

    private void ShowReminders()
    {
        ReminderChoices.Children.Clear();
        foreach (var days in Reminders.Choices)
        {
            var text = days switch
            {
                7 => "After a week",
                14 => "After 2 weeks",
                30 => "After a month",
                _ => "Never",
            };
            var choice = new RadioButton { Content = text, GroupName = "reminders", IsChecked = _controller.Settings.ReminderDays == days, Margin = new Thickness(0, 0, 10, 10) };
            AutomationProperties.SetName(choice, $"Remind me: {text}");
            choice.Checked += (_, _) => SetRemindersAsync(days).Forget();
            ReminderChoices.Children.Add(choice);
        }
    }

    private async Task SetRemindersAsync(int days)
    {
        const string TurnOff = "Turn them off";
        if (days == 0 && await _controller.Ask(new Question("Turn reminders off?",
            "You'd need to remember to back up by yourself. Backup Backup will still notice when you plug in the drive.", "Keep reminders", TurnOff)) != TurnOff)
        {
            ShowReminders();
            return;
        }

        _controller.SaveSettings(s => s with { ReminderDays = days, RemindersSinceBackup = 0 });
    }

    private async void ShowPrograms()
    {
        var found = await ProgramList.FindAsync(_folders.Folders);
        var list = new ProgramList(found, _controller.Settings);
        list.Changed += () => _controller.SaveSettings(list.ApplyTo);
        Programs.Content = list;
    }

    private async void ShowDrive()
    {
        var settings = _controller.Settings;
        var last = settings.LastBackupUtc is { } when ? $"Last backed up {Wording.When(when, DateTime.UtcNow)}." : "It hasn't been backed up to yet.";
        var store = _controller.Drive is null ? null : _controller.FindStore(settings.BackupId ?? Guid.Empty);
        DriveText.Text = store is null
            ? $"Your backup is on {settings.DriveName ?? "your backup drive"}, which isn't plugged in. {last}"
            : $"Your backup is on {_controller.Drive!.Name}, with {Wording.Size(_controller.Drive.Free)} free. {last}";

        var intro = "Once a month, the app reads your whole backup to make sure the drive is still healthy, and saves again anything that's been damaged.";
        if (store is null)
        {
            CheckText.Text = intro;
            return;
        }

        try
        {
            var checkedAt = await Task.Run(() => CheckProgress.LastCheckedUtc(store));
            CheckText.Text = checkedAt is null
                ? $"{intro} The first check will be after {store.Info.CreatedUtc.AddDays(30).ToLocalTime():d MMMM}."
                : $"{intro} It was last checked {Wording.When(checkedAt.Value, DateTime.UtcNow)}.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            CheckText.Text = intro;
        }
    }

    private async Task SetStartWithWindowsAsync(bool on)
    {
        if (!on)
        {
            Put(true);
            const string TurnOff = "Turn it off";
            if (await _controller.Ask(new Question("Stop starting with Windows?",
                "Backup Backup won't notice your backup drive, or remind you to back up, unless you open it yourself first.", "Keep it on", TurnOff)) != TurnOff)
            {
                return;
            }

            Put(false);
        }

        _controller.SaveSettings(s => s with { StartWithWindows = on });
        Computer.StartWithWindows(on);
    }

    private void Put(bool ticked)
    {
        _putting = true;
        StartWithWindows.IsChecked = ticked;
        _putting = false;
    }

    private async void OnCheckUpdates(object sender, RoutedEventArgs e)
    {
        CheckUpdates.IsEnabled = false;
        VersionText.Text = "Checking for updates…";
        var found = await _controller.Updater.PrepareAsync();
        CheckUpdates.IsEnabled = true;
        if (found && _controller.Updater.ReadyVersion is { } ready)
        {
            ShowReady(ready);
        }
        else
        {
            VersionText.Text = _controller.Updater.IsInstalled
                ? $"You have the newest version, {Updater.Version}."
                : $"Version {Updater.Version}. Updates couldn't be checked. Make sure the internet is working, then try again.";
        }
    }

    private void ShowReady(string version)
    {
        VersionText.Text = $"Version {version} is ready. It installs by itself next time this window is closed, or you can install it now.";
        InstallUpdate.Visibility = Visibility.Visible;
    }

    private void OnInstallUpdate(object sender, RoutedEventArgs e)
    {
        if (_controller.Activity == Activity.None)
        {
            _controller.Updater.InstallAndRestart();
        }
    }

    private async void OnReport(object sender, RoutedEventArgs e) => await _controller.SaveProblemReportAsync();

    private void OnChangeDrive(object sender, RoutedEventArgs e) => ChangeDrive();

    private async void OnCompare(object sender, RoutedEventArgs e)
    {
        if (_controller.Drive is { } drive)
        {
            Compare(drive);
            return;
        }

        await _controller.Ask(new Question("Plug in your backup drive first", "The app needs to look at the files on the drive.", "OK"));
    }

    private async void OnCheckNow(object sender, RoutedEventArgs e)
    {
        if (_controller.Drive is null)
        {
            await _controller.Ask(new Question("Plug in your backup drive first", "The check reads the files on the drive, so it needs to be plugged in.", "OK"));
            return;
        }

        _done();
        await _controller.CheckNowAsync();
    }

    private void OnDone(object sender, RoutedEventArgs e)
    {
        _done();
        _controller.CheckAgain();
    }
}
