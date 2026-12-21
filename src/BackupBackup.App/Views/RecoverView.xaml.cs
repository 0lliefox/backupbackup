using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BackupBackup.App.Windows;
using BackupBackup.Core;
using BackupBackup.Core.Recovery;
using BackupBackup.Core.Engine;
using BackupBackup.Core.Security;
using BackupBackup.Core.Storage;

namespace BackupBackup.App.Views;

/// <summary>One row in the list: a file, or a folder holding files.</summary>
internal sealed class RecoverRow(RecoverView owner, string name, string detail, string? folder, IReadOnlyList<StoredFile> files)
{
    public string Name { get; } = name;

    public string Detail { get; } = detail;

    public string? Folder { get; } = folder;

    public IReadOnlyList<StoredFile> Files { get; } = files;

    public string SpokenName => $"{Name}, {Detail}";

    public string OpenName => $"Open {Name}";

    public Visibility OpenVisibility => Folder is null ? Visibility.Collapsed : Visibility.Visible;

    public bool IsPicked
    {
        get => owner.IsPicked(Files);
        set => owner.Pick(Files, value);
    }
}

/// <summary>Browses or searches a backup and picks files to bring back.</summary>
internal sealed partial class RecoverView : UserControl, IDisposable
{
    private const int MostResults = 500;
    private readonly AppController _controller;
    private readonly Action _close;
    private readonly HashSet<string> _picked = new(StringComparer.OrdinalIgnoreCase);
    private BackupStore? _store;
    private byte[]? _key;
    private RecoveryService? _service;
    private List<StoredFile> _files = [];
    private List<StoredFile> _older = [];
    private HashSet<string> _olderPaths = [];
    private string _folder = "";
    private bool _disposed;

    public RecoverView(AppController controller, Action close)
    {
        _controller = controller;
        _close = close;
        InitializeComponent();
        Older.WhenToggled(_ => Refresh());
        controller.DrivesChanged += Choose;
        Choose();
    }

    public void Dispose()
    {
        _disposed = true;
        _controller.DrivesChanged -= Choose;
    }

    public bool IsPicked(IReadOnlyList<StoredFile> files) => files.Count > 0 && files.All(f => _picked.Contains(f.FullPath));

    public void Pick(IReadOnlyList<StoredFile> files, bool picked)
    {
        foreach (var file in files)
        {
            _ = picked ? _picked.Add(file.FullPath) : _picked.Remove(file.FullPath);
        }

        ShowCount();
    }

    /// <summary>Goes straight in when there's one backup, and asks which when there are more.</summary>
    private void Choose()
    {
        if (_store is not null && _controller.FindStore(_store.Info.Id)?.Folder == _store.Folder)
        {
            return;
        }

        _store = null;
        _picked.Clear();
        Backups.Children.Clear();
        Browser.Visibility = Recover.Visibility = Everything.Visibility = Visibility.Collapsed;
        var stores = _controller.AllDrives.SelectMany(d => d.Backups).ToList();
        if (stores.Count == 0)
        {
            Intro.Text = "Plug in your backup drive. Your files will appear here after a few seconds.";
        }
        else if (stores.Count == 1)
        {
            OpenAsync(stores[0]).Forget();
        }
        else
        {
            Intro.Text = "There's more than one backup here. Which one would you like to look in?";
            foreach (var store in stores)
            {
                var button = new Button { Style = (Style)FindResource("OtherButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 10), Content = $"{store.Info.ComputerName}, {store.Info.UserName}, started {store.Info.CreatedUtc.ToLocalTime():d MMMM yyyy}" };
                button.Click += (_, _) => OpenAsync(store).Forget();
                Backups.Children.Add(button);
            }
        }
    }

    private async Task OpenAsync(BackupStore store)
    {
        _key = null;
        if (store.Info.Lock is { } backupLock)
        {
            _key = store.Info.Id == _controller.Settings.BackupId ? Computer.Unprotect(_controller.Settings.ProtectedKey) : null;
            _key ??= await _controller.AskForKeyAsync(backupLock);
            if (_key is null)
            {
                Intro.Text = "This backup needs its password before you can see what's in it.";
                return;
            }
        }

        Intro.Text = "Reading your backup.";
        try
        {
            var (files, older) = await Task.Run(() => (store.ListFiles().ToList(), store.ListOlderVersions().ToList()));
            if (_disposed)
            {
                return;
            }

            (_files, _older) = (files, older);
            _olderPaths = older.Select(f => f.FullPath).ToHashSet();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write("Couldn't read the backup", e);
            Intro.Text = "The backup couldn't be read. Unplug the drive, plug it back in, and try again.";
            return;
        }

        _store = store;
        _service = new RecoveryService(store, new EngineOptions(), _key);
        Backups.Children.Clear();
        Intro.Text = "Tick what you need. Copies go in a \"Recovered files\" folder on your Desktop, so nothing on this PC is replaced.";
        Browser.Visibility = Recover.Visibility = Everything.Visibility = Visibility.Visible;
        ShowFolder("");
        ShowCount();
    }

    private void ShowFolder(string folder)
    {
        _folder = folder;
        Where.Text = folder.Length == 0 ? "Everything in your backup" : folder.Replace("/", " > ");
        Up.Visibility = folder.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var prefix = folder.Length == 0 ? "" : folder + "/";
        var folders = new SortedDictionary<string, List<StoredFile>>(ExplorerOrder.Instance);
        var rows = new List<RecoverRow>();
        foreach (var file in Listed().Where(f => f.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
        {
            var rest = file.Key[prefix.Length..];
            var slash = rest.IndexOf('/');
            if (slash < 0)
            {
                rows.Add(FileRow(file, rest));
            }
            else if (folders.TryGetValue(rest[..slash], out var inside))
            {
                inside.Add(file);
            }
            else
            {
                folders[rest[..slash]] = [file];
            }
        }

        Files.ItemsSource = folders.Select(f => new RecoverRow(this, f.Key, $"Folder with {Wording.Files(f.Value.Count)}", prefix + f.Key, f.Value))
            .Concat(Sorted(rows)).ToList();
        if (Files.Items.Count > 0)
        {
            Files.ScrollIntoView(Files.Items[0]);
        }
    }

    private void ShowSearch(string text)
    {
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var matches = Listed().Where(f =>
        {
            var name = f.Key[(f.Key.LastIndexOf('/') + 1)..];
            if (_olderPaths.Contains(f.FullPath) && PathNames.ReadVersionName(name) is var (original, _))
            {
                name = original;
            }

            return words.All(w => name.Contains(w, StringComparison.CurrentCultureIgnoreCase));
        }).Take(MostResults + 1).ToList();
        Up.Visibility = Visibility.Collapsed;
        Where.Text = matches.Count switch
        {
            0 => "No files with that name",
            > MostResults => $"The first {MostResults} matches. Type more of the name to narrow it down",
            _ => $"{Wording.Files(matches.Count)} found",
        };
        Files.ItemsSource = Sorted(matches.Take(MostResults).Select(f => FileRow(f, f.Key[(f.Key.LastIndexOf('/') + 1)..], showFolder: true)));
    }

    private IEnumerable<StoredFile> Listed() => Older.IsChecked == true ? _files.Concat(_older) : _files;

    private RecoverRow FileRow(StoredFile file, string name, bool showFolder = false)
    {
        var size = Wording.Size(_service!.PlainSize(file));
        var detail = $"{file.ModifiedUtc.ToLocalTime():d MMMM yyyy}, {size}";
        if (_olderPaths.Contains(file.FullPath) && PathNames.ReadVersionName(name) is var (original, replaced))
        {
            name = original;
            detail = $"Older version, replaced on {replaced:d MMMM yyyy} at {replaced:HH:mm}, {size}";
        }

        var slash = file.Key.LastIndexOf('/');
        return new RecoverRow(this, name, showFolder && slash > 0 ? $"{detail}, in {file.Key[..slash].Replace("/", " > ")}" : detail, null, [file]);
    }

    /// <summary>Puts each file's older versions straight after it, newest first.</summary>
    private List<RecoverRow> Sorted(IEnumerable<RecoverRow> rows) =>
        rows.OrderBy(r => r.Name, ExplorerOrder.Instance)
            .ThenBy(r => _olderPaths.Contains(r.Files[0].FullPath))
            .ThenByDescending(r => r.Files[0].Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private void Refresh()
    {
        if (Search.Text.Trim() is { Length: > 0 } text)
        {
            ShowSearch(text);
        }
        else
        {
            ShowFolder(_folder);
        }
    }

    private void ShowCount()
    {
        Recover.IsEnabled = _picked.Count > 0;
        Recover.Content = _picked.Count == 0 ? "Get files back" : $"Get {Wording.Files(_picked.Count)} back";
    }

    private void OnSearch(object sender, TextChangedEventArgs e) => Refresh();

    private void OnUp(object sender, RoutedEventArgs e) => ShowFolder(_folder.LastIndexOf('/') is var slash and >= 0 ? _folder[..slash] : "");

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is RecoverRow { Folder: { } folder })
        {
            Search.Clear();
            ShowFolder(folder);
        }
    }

    private void OnListKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Back && Up.IsVisible)
        {
            OnUp(sender, e);
        }
    }

    private void OnRecover(object sender, RoutedEventArgs e)
    {
        if (_store is { } store && _picked.Count > 0)
        {
            var files = _files.Concat(_older).Where(f => _picked.Contains(f.FullPath)).ToList();
            _controller.RecoverAsync(store.Info.Id, _key, files, Finished).Forget();
        }
    }

    private async void OnEverything(object sender, RoutedEventArgs e)
    {
        if (_store is not { } store)
        {
            return;
        }

        var key = _key;
        var answer = await _controller.Ask(new Question("Recover everything?",
            $"This puts {Wording.Files(_files.Count)} back in the folders they came from. It's meant for a new or repaired PC. If a file here is different from the one in the backup, you'll have both.",
            "Not now", "Recover everything"));
        if (answer == "Recover everything")
        {
            _controller.RecoverAsync(store.Info.Id, key, null, Finished).Forget();
        }
    }

    private void Finished()
    {
        _close();
        _controller.CheckAgain();
    }

    private void OnClose(object sender, RoutedEventArgs e) => _close();
}
