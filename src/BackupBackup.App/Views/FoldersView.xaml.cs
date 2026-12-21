using System.Windows;
using System.Windows.Controls;
using BackupBackup.App.Windows;

namespace BackupBackup.App.Views;

/// <summary>Changes what's backed up after setup. Every change is saved as it's made.</summary>
internal sealed partial class FoldersView : UserControl
{
    private readonly AppController _controller;
    private readonly Action _done;
    private readonly FolderList _folders;

    public FoldersView(AppController controller, Action done)
    {
        _controller = controller;
        _done = done;
        InitializeComponent();
        _folders = new FolderList(controller, controller.Settings.Folders, warn: true);
        _folders.Changed += () =>
        {
            _controller.SaveSettings(s => s with { Folders = _folders.Folders });
            ShowPrograms();
        };
        Folders.Content = _folders;
        PlaySounds.IsChecked = controller.Settings.PlaySounds;
        PlaySounds.WhenToggled(on => controller.SaveSettings(s => s with { PlaySounds = on }));
        Support.Content = new SupportPanel(controller);
        About.Text = $"Backup Backup {Updater.Version}";
        ShowPrograms();
    }

    private async void ShowPrograms()
    {
        var found = await ProgramList.FindAsync(_folders.Folders);
        var list = new ProgramList(found, _controller.Settings);
        list.Changed += () => _controller.SaveSettings(list.ApplyTo);
        Programs.Content = list;
        ProgramsHeading.Visibility = found.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnDone(object sender, RoutedEventArgs e)
    {
        _done();
        _controller.CheckAgain();
    }
}
