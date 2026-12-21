using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using BackupBackup.App.Windows;
using BackupBackup.Core;

namespace BackupBackup.App.Views;

/// <summary>Moves the backup to a new or bigger drive. The old drive is left untouched.</summary>
internal sealed partial class ChangeDriveView : UserControl, IDisposable
{
    private readonly AppController _controller;
    private readonly Action _back;
    private readonly Action _done;
    private BackupDrive? _picked;

    public ChangeDriveView(AppController controller, Action back, Action done)
    {
        _controller = controller;
        _back = back;
        _done = done;
        InitializeComponent();
        controller.DrivesChanged += ShowDrives;
        ShowDrives();
    }

    public void Dispose() => _controller.DrivesChanged -= ShowDrives;

    private void ShowDrives()
    {
        var current = _controller.Settings.DriveName ?? "your current drive";
        var drives = _controller.AllDrives.Where(d => d.Serial != _controller.Settings.DriveSerial).ToList();
        Choices.Children.Clear();
        Use.IsEnabled = drives.Count > 0;
        if (drives.Count == 0)
        {
            Intro.Text = $"Plug in the new drive. It will appear here after a few seconds.\n\nYour backup on {current} stays there, so you can keep it somewhere safe as a spare.";
            return;
        }

        Intro.Text = $"Everything will be copied to the drive you choose, which can take a while the first time. Your backup on {current} is left as it is.";
        if (_controller.UsesPassword)
        {
            Intro.Text += " The new drive will use the same password and recovery code.";
        }

        _picked = drives.FirstOrDefault(d => d.Serial == _picked?.Serial) ?? drives[0];
        foreach (var drive in drives)
        {
            var mine = drive.Backups.Any(b => b.Info.OwnerId == _controller.Settings.OwnerId);
            var detail = mine
                ? $"It already has a backup of this PC, which will be brought up to date. {Wording.Size(drive.Free)} free."
                : $"{Wording.Size(drive.Free)} free of {Wording.Size(drive.Size)}.";
            Choices.Children.Add(Choice(drive.Name, detail, drive == _picked, () => _picked = drive));
        }
    }

    private async void OnUse(object sender, RoutedEventArgs e)
    {
        if (_picked is not { } drive)
        {
            return;
        }

        Use.IsEnabled = false;
        var answer = await _controller.Ask(new Question($"Back up to {drive.Name} from now on?",
            "Your files will be saved to it each time you back up. Older versions stay on your old drive.", "Not now", "Use this drive"));
        if (answer == "Use this drive" && await _controller.SwitchDriveAsync(drive))
        {
            _done();
            return;
        }

        Use.IsEnabled = true;
    }

    private void OnBack(object sender, RoutedEventArgs e) => _back();

    private static RadioButton Choice(string title, string detail, bool picked, Action pick)
    {
        var words = new StackPanel();
        words.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap });
        words.Children.Add(new TextBlock { Text = detail, FontSize = 16, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
        var button = new RadioButton { Content = words, GroupName = "drive", IsChecked = picked, MinWidth = 480 };
        AutomationProperties.SetName(button, $"{title}. {detail}");
        button.Checked += (_, _) => pick();
        return button;
    }
}
