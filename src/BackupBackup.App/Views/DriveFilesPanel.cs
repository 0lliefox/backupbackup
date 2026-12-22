using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using BackupBackup.App.Windows;
using BackupBackup.Core;
using BackupBackup.Core.Recovery;

namespace BackupBackup.App.Views;

/// <summary>How the files already on a drive compare with this PC, used at setup and later from Settings.</summary>
internal sealed class DriveFilesPanel : StackPanel
{
    private const int MostSuggested = 8;
    private const long SpareRoom = 500L * 1024 * 1024;

    private readonly List<(string Path, CheckBox Box)> _suggested = [];

    public DriveFilesPanel(DriveScan scan)
    {
        var covered = scan.PcFolders.Where(f => f.Covered).ToList();
        if (covered.Count > 0)
        {
            AddHeading("Already being backed up");
            foreach (var folder in covered)
            {
                AddParagraph(Wording.ForDriveCopies(folder));
            }
        }

        if (scan.Suggestions.Count > 0)
        {
            AddHeading("Worth adding");
            foreach (var folder in scan.Suggestions.Take(MostSuggested))
            {
                var words = new StackPanel();
                words.Children.Add(new TextBlock { Text = $"Also back up {folder.Path}", FontSize = 17, TextWrapping = TextWrapping.Wrap });
                words.Children.Add(new TextBlock { Text = Wording.ForDriveCopies(folder), FontSize = 16, TextWrapping = TextWrapping.Wrap });
                var box = new CheckBox { Content = words, IsChecked = true, Margin = new Thickness(0, 4, 0, 4) };
                AutomationProperties.SetName(box, $"Also back up {folder.Path}");
                _suggested.Add((folder.Path, box));
                Children.Add(box);
            }
        }

        if (scan.NewerOnDrive.Count > 0)
        {
            AddHeading("Newer on the drive");
            AddParagraph(Wording.ForNewerOnDrive(scan.NewerOnDrive));
        }

        if (scan.OnlyOnDrive.Count > 0)
        {
            AddHeading("Only on the drive");
            AddParagraph(Wording.ForOnlyOnDrive(scan.OnlyOnDrive));
        }

        if (scan.WorthCopying.Count > 0)
        {
            AddCopying(scan.WorthCopying);
        }

        if (scan.Incomplete)
        {
            AddParagraph("There was too much to check every file, so some that are on this PC may be listed as missing.");
        }
    }

    /// <summary>Raised with true when copying starts and false when it ends.</summary>
    public event Action<bool>? Copying;

    public bool HasSuggestions => _suggested.Count > 0;

    public IEnumerable<string> Ticked => _suggested.Where(s => s.Box.IsChecked == true).Select(s => s.Path);

    private void AddCopying(IReadOnlyList<DriveFile> files)
    {
        var button = new Button
        {
            Content = files.Count == 1 ? "Copy it to this PC" : $"Copy these {Wording.Files(files.Count)} to this PC",
            Style = (Style)FindResource("OtherButton"),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 14, 0, 0),
        };
        Children.Add(button);
        var result = AddParagraph($"Copies go in a \"{DriveContents.BroughtBackFolder}\" folder on your Desktop. Nothing on this PC is replaced.");
        AutomationProperties.SetLiveSetting(result, AutomationLiveSetting.Polite);
        button.Click += (_, _) => CopyAsync(files, button, result).Forget();
    }

    private async Task CopyAsync(IReadOnlyList<DriveFile> files, Button button, TextBlock result)
    {
        button.IsEnabled = false;
        Copying?.Invoke(true);
        try
        {
            var destination = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), DriveContents.BroughtBackFolder);
            var bytes = files.Sum(f => f.Size);
            if (new DriveInfo(Path.GetPathRoot(destination)!).AvailableFreeSpace < bytes + SpareRoom)
            {
                result.Text = $"There isn't enough room on this PC for {Wording.Size(bytes)}. They're still safe on the drive.";
                return;
            }

            result.Text = "Copying. Keep the drive plugged in.";
            var (copied, problems) = await Task.Run(() => DriveContents.CopyToPc(files, destination, CancellationToken.None));
            result.Text = problems.Count == 0
                ? $"Copied to the \"{DriveContents.BroughtBackFolder}\" folder on your Desktop. They'll be backed up too if you keep Desktop ticked."
                : $"{Wording.Files(copied)} copied to the \"{DriveContents.BroughtBackFolder}\" folder on your Desktop, but {Wording.Files(problems.Count)} couldn't be. They're still on the drive.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Write("Couldn't copy from the drive", e);
            result.Text = "They couldn't be copied. They're still on the drive.";
        }
        finally
        {
            button.IsEnabled = true;
            Copying?.Invoke(false);
        }
    }

    private void AddHeading(string text) => Children.Add(new TextBlock { Text = text, Style = (Style)FindResource("Heading"), Margin = new Thickness(0, 24, 0, 0) });

    private TextBlock AddParagraph(string text)
    {
        var paragraph = new TextBlock { Text = text, Style = (Style)FindResource("Body"), Margin = new Thickness(0, 8, 0, 0) };
        Children.Add(paragraph);
        return paragraph;
    }
}
