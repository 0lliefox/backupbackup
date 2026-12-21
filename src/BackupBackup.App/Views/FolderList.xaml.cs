using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using BackupBackup.App.Windows;
using BackupBackup.Core;
using BackupBackup.Core.Programs;
using BackupBackup.Core.Settings;
using Microsoft.Win32;

namespace BackupBackup.App.Views;

/// <summary>The folders being backed up, with warnings before anything is taken off the list. Used at setup and later.</summary>
internal sealed partial class FolderList : UserControl
{
    private readonly AppController _controller;
    private readonly bool _warn;
    private List<ChosenFolder> _folders;
    private bool _putting;
    private int _looks;

    /// <param name="warn">Whether to confirm removals. Not needed during setup, when nothing has been saved yet.</param>
    public FolderList(AppController controller, IEnumerable<ChosenFolder> folders, bool warn)
    {
        _controller = controller;
        _warn = warn;
        _folders = folders.ToList();
        InitializeComponent();
        ShowRows();
        Loaded += (_, _) => ShowSuggestionsAsync().Forget();
        Changed += () => ShowSuggestionsAsync().Forget();
    }

    public event Action? Changed;

    public IReadOnlyList<ChosenFolder> Folders => _folders;

    public string? BackupDrive { get; set; }

    public static IReadOnlyList<ChosenFolder> Usual() =>
        Computer.UsualFolders.Keys.Where(n => Directory.Exists(Computer.FindUsualFolder(n))).Select(n => new ChosenFolder(n, n, null)).ToList();

    private void ShowRows()
    {
        Rows.Children.Clear();
        var usual = Usual();
        foreach (var folder in usual.Concat(_folders.Where(f => !usual.Any(u => u.KnownFolder == f.KnownFolder && f.KnownFolder is not null))))
        {
            var path = Computer.PathOf(folder);
            var words = new StackPanel();
            words.Children.Add(new TextBlock { Text = folder.KnownFolder ?? Path.GetFileName(path.TrimEnd('\\')), FontSize = 17 });
            if (folder.KnownFolder is null)
            {
                words.Children.Add(new TextBlock { Text = path, FontSize = 16, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = (System.Windows.Media.Brush)FindResource("BlueDark") });
            }

            var box = new CheckBox { Content = words, IsChecked = _folders.Any(f => IsSame(f, folder)), Margin = new Thickness(0, 2, 0, 2) };
            AutomationProperties.SetName(box, folder.KnownFolder ?? path);
            box.WhenToggled(ticked =>
            {
                if (!_putting)
                {
                    ToggleAsync(folder, box, ticked).Forget();
                }
            });
            Rows.Children.Add(box);
        }
    }

    private static bool IsSame(ChosenFolder a, ChosenFolder b) => a.KnownFolder is null ? b.KnownFolder is null && a.Path == b.Path : a.KnownFolder == b.KnownFolder;

    /// <summary>Sets a tick without treating it as something the person did.</summary>
    private void Put(CheckBox box, bool ticked)
    {
        _putting = true;
        box.IsChecked = ticked;
        _putting = false;
    }

    private async Task ToggleAsync(ChosenFolder folder, CheckBox box, bool ticked)
    {
        Problem.Visibility = Visibility.Collapsed;
        if (ticked)
        {
            _folders.Add(folder with { DriveFolder = _folders.Any(f => f.DriveFolder.Equals(folder.DriveFolder, StringComparison.OrdinalIgnoreCase)) ? AppSettings.UniqueDriveFolder(folder.DriveFolder, _folders) : folder.DriveFolder });
            Changed?.Invoke();
            return;
        }

        if (_folders.Count == 1)
        {
            Put(box, true);
            ShowProblem("Keep at least one folder ticked, or nothing will be backed up.");
            return;
        }

        if (_warn)
        {
            var name = folder.KnownFolder ?? Path.GetFileName(Computer.PathOf(folder).TrimEnd('\\'));
            Put(box, true);
            var stop = $"Stop backing up {name}";
            if (await _controller.Ask(new Question($"Stop backing up {name}?", $"New and changed files in {name} won't be saved any more. Copies already on the drive will stay there.", "Keep backing it up", stop)) != stop)
            {
                return;
            }

            Put(box, false);
        }

        _folders = _folders.Where(f => !IsSame(f, folder)).ToList();
        if (folder.KnownFolder is null)
        {
            ShowRows();
        }

        Changed?.Invoke();
    }

    /// <summary>Lists other folders that hold someone's own files. Looking can take a moment, so it happens out of the way.</summary>
    private async Task ShowSuggestionsAsync()
    {
        const int MostShown = 6;
        var look = ++_looks;
        var chosen = _folders.Select(Computer.PathOf).ToList();
        var places = _controller.PersonalPlaces(BackupDrive ?? _controller.Drive?.Root);
        var found = await Task.Run(() => FolderSuggestions.Find(places, chosen));
        if (look != _looks || !IsLoaded)
        {
            return;
        }

        Suggestions.Children.Clear();
        SuggestionArea.Visibility = found.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        foreach (var folder in found.Take(MostShown))
        {
            var words = new StackPanel();
            words.Children.Add(new TextBlock { Text = Path.GetFileName(folder.Path), FontSize = 17 });
            words.Children.Add(new TextBlock { Text = $"{Wording.Files(folder.Files)}, {Wording.Size(folder.Bytes)}, in {folder.Path}", FontSize = 16, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = (System.Windows.Media.Brush)FindResource("BlueDark") });
            var box = new CheckBox { Content = words, Margin = new Thickness(0, 2, 0, 2) };
            AutomationProperties.SetName(box, $"Also back up {folder.Path}");
            box.WhenToggled(ticked =>
            {
                if (ticked && !TryAdd(folder.Path))
                {
                    ShowProblem("That folder can't be added. Choose a folder inside it instead.");
                }
            });
            Suggestions.Children.Add(box);
        }

        _controller.NoteMentioned(found);
    }

    /// <summary>Adds a folder suggested by the app. Returns false if it's already included or can't be used.</summary>
    public bool TryAdd(string path)
    {
        var drive = BackupDrive ?? _controller.Drive?.Root;
        if (FolderRules.Check(path, drive, Computer.WindowsFolders, Computer.AppDataFolder, _folders.Select(Computer.PathOf)) is not null)
        {
            return false;
        }

        _folders.Add(new ChosenFolder(AppSettings.UniqueDriveFolder(Path.GetFileName(path.TrimEnd('\\')), _folders), null, path));
        ShowRows();
        Changed?.Invoke();
        return true;
    }

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        Problem.Visibility = Visibility.Collapsed;
        var picker = new OpenFolderDialog { Title = "Choose a folder to back up", InitialDirectory = Computer.ProfileFolder };
        if (picker.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        var drive = BackupDrive ?? _controller.Drive?.Root;
        if (FolderRules.Check(picker.FolderName, drive, Computer.WindowsFolders, Computer.AppDataFolder, _folders.Select(Computer.PathOf)) is { } problem)
        {
            ShowProblem(Wording.ForFolder(problem));
            return;
        }

        _folders.Add(new ChosenFolder(AppSettings.UniqueDriveFolder(Path.GetFileName(picker.FolderName), _folders), null, picker.FolderName));
        ShowRows();
        Changed?.Invoke();
    }

    private void ShowProblem(string text)
    {
        Problem.Text = text;
        Problem.Visibility = Visibility.Visible;
        Problem.BringIntoView();
    }
}
