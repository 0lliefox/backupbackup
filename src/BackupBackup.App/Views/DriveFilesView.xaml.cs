using System.Windows;
using System.Windows.Controls;
using BackupBackup.App.Windows;

namespace BackupBackup.App.Views;

/// <summary>Compares other files on the backup drive, such as copies made by hand, with this PC.</summary>
internal sealed partial class DriveFilesView : UserControl, IDisposable
{
    private readonly AppController _controller;
    private readonly Action _back;
    private readonly CancellationTokenSource _leaving = new();
    private DriveFilesPanel? _panel;

    public DriveFilesView(AppController controller, BackupDrive drive, Action back)
    {
        _controller = controller;
        _back = back;
        InitializeComponent();
        LookAsync(drive).Forget();
    }

    public void Dispose() => _leaving.Cancel();

    private async Task LookAsync(BackupDrive drive)
    {
        Say("Looking at your drive", $"Comparing the files on {drive.Name} with this PC. This can take a few minutes if there are a lot.");
        try
        {
            var scan = await _controller.CompareDriveAsync(drive, _controller.Settings.Folders, _leaving.Token);
            if (scan is null)
            {
                Say("The drive couldn't be read", "Make sure it's plugged in, then go back and try again.");
                return;
            }

            if (scan.IsEmpty)
            {
                Say("Nothing else is on your drive", "It only holds your backup.");
                return;
            }

            Say("Other files on your drive", "These aren't part of your backup, and they're left exactly where they are. Here's how they compare with this PC.");
            _panel = new DriveFilesPanel(scan);
            _panel.Copying += busy => Add.IsEnabled = Back.IsEnabled = !busy;
            Found.Content = _panel;
            Add.Visibility = _panel.HasSuggestions ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
            // Left the page before it finished.
        }
        catch (Exception e)
        {
            Log.Write("Couldn't compare the drive", e);
            Say("The drive couldn't be compared", "Nothing on it has been changed. Go back and try again.");
        }
    }

    private void Say(string title, string text)
    {
        TitleText.Text = title;
        Intro.Text = text;
    }

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        var folders = new FolderList(_controller, _controller.Settings.Folders, warn: false);
        foreach (var path in _panel!.Ticked)
        {
            folders.TryAdd(path);
        }

        _controller.SaveSettings(s => s with { Folders = folders.Folders });
        _back();
    }

    private void OnBack(object sender, RoutedEventArgs e) => _back();
}
