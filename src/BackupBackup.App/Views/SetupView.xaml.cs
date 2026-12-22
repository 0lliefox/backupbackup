using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using BackupBackup.App.Windows;
using BackupBackup.Core;
using BackupBackup.Core.Engine;
using BackupBackup.Core.Programs;
using BackupBackup.Core.Recovery;
using BackupBackup.Core.Security;
using BackupBackup.Core.Settings;
using BackupBackup.Core.Storage;
using Microsoft.Win32;

namespace BackupBackup.App.Views;

/// <summary>First-time setup, one question per step. Nothing is written to the drive until the last step.</summary>
internal sealed partial class SetupView : UserControl, IDisposable
{
    private enum Page
    {
        Drive,
        Existing,
        AlreadyOnDrive,
        Folders,
        Programs,
        Password,
        RecoveryCode,
        Support,
        Summary,
    }

    private readonly AppController _controller;
    private readonly Action _done;
    private readonly Stack<Page> _earlier = new();
    private readonly FolderList _folders;
    private readonly SupportPanel _support;
    private Page _page;
    private BackupDrive? _drive;
    private BackupStore? _carryOnWith;
    private IReadOnlyList<FoundProgram> _found = [];
    private bool _usePassword;
    private (BackupLock Lock, byte[] DataKey, string RecoveryCode)? _lock;
    private byte[]? _key;
    private bool _enoughRoom;
    private bool _working;

    public SetupView(AppController controller, Action done)
    {
        _controller = controller;
        _done = done;
        InitializeComponent();
        _folders = new FolderList(controller, controller.Settings.Folders is { Count: > 0 } chosen ? chosen : FolderList.Usual(), warn: false);
        _support = new SupportPanel(controller);
        controller.DrivesChanged += OnDrivesChanged;
        Show(Page.Drive);
    }

    public void Dispose() => _controller.DrivesChanged -= OnDrivesChanged;

    private void OnDrivesChanged()
    {
        if (_drive is not null && _controller.AllDrives.All(d => d.Serial != _drive.Serial))
        {
            // The chosen drive went away, so go back to choosing one.
            _drive = null;
            _earlier.Clear();
            Show(Page.Drive);
        }
        else if (_page == Page.Drive)
        {
            ShowDrives();
        }
    }

    private void Show(Page page)
    {
        _page = page;
        Problem.Visibility = Visibility.Collapsed;
        Back.Visibility = _earlier.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Next.IsEnabled = true;
        Next.Content = "Next";
        Scroller.ScrollToTop();
        switch (page)
        {
            case Page.Drive:
                ShowDrives();
                break;
            case Page.Existing:
                ShowExisting();
                break;
            case Page.AlreadyOnDrive:
                ShowAlreadyOnDrive();
                break;
            case Page.Folders:
                Say("What would you like to back up?", "These folders usually hold everything that matters. Untick any you don't need.");
                _folders.BackupDrive = _drive?.Root;
                Step.Content = _folders;
                break;
            case Page.Programs:
                Say("Programs on this PC", "These keep some of your work and settings in places that are easy to miss.");
                var list = new ProgramList(_found, _controller.Settings);
                list.Changed += () => _controller.SaveSettings(list.ApplyTo);
                Step.Content = list;
                break;
            case Page.Password:
                ShowPassword();
                break;
            case Page.RecoveryCode:
                ShowRecoveryCode();
                break;
            case Page.Support:
                Say("Does someone help you with this PC?", "This step is optional.");
                Step.Content = _support;
                break;
            default:
                ShowSummaryAsync().Forget();
                break;
        }
    }

    private void Say(string title, string intro)
    {
        TitleText.Text = title;
        IntroText.Text = intro;
    }

    private void Warn(string text)
    {
        Problem.Text = text;
        Problem.Visibility = Visibility.Visible;
        Scroller.ScrollToTop();
    }

    private void ShowDrives()
    {
        var panel = new StackPanel();
        var drives = _controller.AllDrives;
        Next.IsEnabled = drives.Count > 0;
        if (drives.Count == 0)
        {
            Say("Plug in your backup drive", "Connect it to this PC with its cable. It will appear here after a few seconds.");
            Step.Content = panel;
            return;
        }

        Say("Which drive should hold your backup?", "Your backup goes in its own folder. Anything else on the drive is left alone.");
        _drive = drives.FirstOrDefault(d => d.Serial == _drive?.Serial) ?? drives[0];
        foreach (var drive in drives)
        {
            var detail = $"{Wording.Size(drive.Free)} free of {Wording.Size(drive.Size)}" + (drive.IsFitted ? ". This may be fitted inside the PC, so it wouldn't be safe if the PC was lost." : "");
            panel.Children.Add(Choice(drive.Name, detail, "drive", drive == _drive, () => _drive = drive));
        }

        Step.Content = panel;
    }

    private void ShowExisting()
    {
        Say("This drive already has a backup", "What would you like to do?");
        var panel = new StackPanel();
        var mine = _drive!.Backups.FirstOrDefault(IsFromHere);
        _carryOnWith = mine;
        _recoverFirst = false;
        if (mine is not null)
        {
            panel.Children.Add(Choice("Carry on with it", $"Keep adding to the backup of {mine.Info.ComputerName}.", "existing", true, () => (_carryOnWith, _recoverFirst) = (mine, false)));
        }

        panel.Children.Add(Choice("Get my files back first", "Choose this if this is a new or repaired PC. Your files go back in their usual folders.", "existing", mine is null, () => (_carryOnWith, _recoverFirst) = (null, true)));
        panel.Children.Add(Choice("Start a new backup", "The one already there is left as it is.", "existing", false, () => (_carryOnWith, _recoverFirst) = (null, false)));
        _recoverFirst = mine is null;
        Step.Content = panel;
    }

    private bool _recoverFirst;
    private DriveScan? _scan;
    private List<(DriveFolder Folder, CheckBox Box)> _suggested = [];

    /// <summary>Looks at files already on the drive before the first backup. Skips the page if there are none.</summary>
    private async Task<Page> LookAtDriveAsync()
    {
        var drive = _drive!;
        Say("Looking at your drive", $"Checking what's already on {drive.Name}. This can take a minute if it holds a lot.");
        Step.Content = null;
        Next.IsEnabled = false;
        var places = new List<string> { Computer.ProfileFolder };
        places.AddRange(DriveInfo.GetDrives()
            .Where(d => d.DriveType == DriveType.Fixed && d.IsReady && !d.Name.Equals(drive.Root, StringComparison.OrdinalIgnoreCase)
                && !d.Name.Equals(Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase))
            .Select(d => d.Name));
        var chosen = _folders.Folders.Select(Computer.PathOf).ToList();
        try
        {
            _scan = await Task.Run(() => DriveContents.Scan(drive.Root, places, chosen, CancellationToken.None));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write("Couldn't look at the drive", e);
            _scan = null;
        }
        finally
        {
            Next.IsEnabled = true;
        }

        return _scan is { IsEmpty: false } ? Page.AlreadyOnDrive : Page.Folders;
    }

    private void ShowAlreadyOnDrive()
    {
        var scan = _scan!;
        Say("Your drive already has some files", "They'll be left exactly where they are. Here's how they compare with this PC.");
        var panel = new StackPanel();
        var covered = scan.Folders.Where(f => f.Covered).ToList();
        if (covered.Count > 0)
        {
            panel.Children.Add(Heading("Already included"));
            panel.Children.Add(Paragraph(string.Join("\n", covered.Select(f => $"\"{f.Name}\": {f.OnPc:N0} of its files are in {Path.GetFileName(f.PcFolder!.TrimEnd('\\'))} on this PC, which will be backed up."))));
        }

        _suggested = [];
        if (scan.Suggestions.Count > 0)
        {
            panel.Children.Add(Heading("Worth adding"));
            foreach (var folder in scan.Suggestions)
            {
                var words = new StackPanel();
                words.Children.Add(new TextBlock { Text = $"Also back up {folder.PcFolder}", FontSize = 17, TextWrapping = TextWrapping.Wrap });
                words.Children.Add(new TextBlock { Text = $"Your drive's \"{folder.Name}\" folder has copies of {Wording.Files(folder.OnPc)} from here.", FontSize = 16, TextWrapping = TextWrapping.Wrap });
                var box = new CheckBox { Content = words, IsChecked = true, Margin = new Thickness(0, 4, 0, 4) };
                AutomationProperties.SetName(box, $"Also back up {folder.PcFolder}");
                _suggested.Add((folder, box));
                panel.Children.Add(box);
            }
        }

        if (scan.OnlyOnDrive.Count > 0)
        {
            var example = scan.OnlyOnDrive.GroupBy(f => Path.GetDirectoryName(f.RelativePath) ?? "").OrderByDescending(g => g.Count()).First().Key;
            panel.Children.Add(Heading("Only on the drive"));
            panel.Children.Add(Paragraph($"{Wording.Files(scan.OnlyOnDrive.Count)} ({Wording.Size(scan.OnlyOnDriveBytes)}) {(scan.OnlyOnDrive.Count == 1 ? "isn't" : "aren't")} on this PC, for example in \"{example.Replace('\\', '>').Replace(">", " > ")}\". {(scan.OnlyOnDrive.Count == 1 ? "It" : "They")} may have been deleted from here."));
            var result = Paragraph("");
            result.Visibility = Visibility.Collapsed;
            var copy = Button("Copy them to this PC", () => CopyBackAsync(scan, result).Forget(), 0);
            copy.HorizontalAlignment = HorizontalAlignment.Left;
            copy.Margin = new Thickness(0, 12, 0, 0);
            panel.Children.Add(copy);
            panel.Children.Add(result);
        }

        if (scan.Incomplete)
        {
            panel.Children.Add(Paragraph("There were too many files to look at them all, so this is only part of the picture."));
        }

        Step.Content = panel;
    }

    private async Task CopyBackAsync(DriveScan scan, TextBlock result)
    {
        var destination = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), DriveContents.BroughtBackFolder);
        result.Visibility = Visibility.Visible;
        if (new DriveInfo(Path.GetPathRoot(destination)!).AvailableFreeSpace < scan.OnlyOnDriveBytes + 500L * 1024 * 1024)
        {
            result.Text = $"There isn't enough room on this PC for {Wording.Size(scan.OnlyOnDriveBytes)}. They're still safe on the drive.";
            return;
        }

        Next.IsEnabled = false;
        result.Text = "Copying. Keep the drive plugged in.";
        var (copied, problems) = await Task.Run(() => DriveContents.CopyToPc(scan.OnlyOnDrive, destination, CancellationToken.None));
        Next.IsEnabled = true;
        result.Text = problems.Count == 0
            ? $"Copied to the \"{DriveContents.BroughtBackFolder}\" folder on your Desktop. They'll be backed up too if you keep Desktop ticked."
            : $"{Wording.Files(copied)} copied to the \"{DriveContents.BroughtBackFolder}\" folder on your Desktop, but {Wording.Files(problems.Count)} couldn't be. They're still on the drive.";
    }

    private TextBlock Heading(string text) => new() { Text = text, Style = (Style)FindResource("Heading"), Margin = new Thickness(0, 18, 0, 4) };

    private static bool IsFromHere(BackupStore store) =>
        store.Info.ComputerName.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) && store.Info.UserName.Equals(Environment.UserName, StringComparison.OrdinalIgnoreCase);

    private void ShowPassword()
    {
        Say("Protect your backup with a password?", "Without one, anyone who finds the drive can open your files. With one, the files can only be opened using this app and the password.");
        var fields = new StackPanel { Margin = new Thickness(0, 8, 0, 0), Visibility = _usePassword ? Visibility.Visible : Visibility.Collapsed };
        _password = new PasswordBox();
        _again = new PasswordBox();
        AutomationProperties.SetName(_password, "Password");
        AutomationProperties.SetName(_again, "Password again");
        var warning = Paragraph("If you lose both the password and the recovery code on the next page, nobody can open the backup. File names can still be seen.");
        warning.Margin = new Thickness(0, 0, 0, 4);
        fields.Children.Add(warning);
        fields.Children.Add(Label("Password"));
        fields.Children.Add(_password);
        fields.Children.Add(Label("Password again"));
        fields.Children.Add(_again);

        void Pick(bool use)
        {
            _usePassword = use;
            fields.Visibility = use ? Visibility.Visible : Visibility.Collapsed;
        }

        var panel = new StackPanel();
        panel.Children.Add(Choice("No password", "The simplest choice. Keep the drive somewhere safe.", "password", !_usePassword, () => Pick(false)));
        panel.Children.Add(Choice("Use a password", "Choose this if the drive could be lost or seen by other people.", "password", _usePassword, () => Pick(true)));
        panel.Children.Add(fields);
        Step.Content = panel;
    }

    private PasswordBox _password = new();
    private PasswordBox _again = new();
    private CheckBox _kept = new();

    private void ShowRecoveryCode()
    {
        Say("Keep this recovery code safe", "If you forget the password, this is the only other way to open your backup. Don't keep it with the drive.");
        var panel = new StackPanel();
        var code = new TextBox { Text = _lock!.Value.RecoveryCode, IsReadOnly = true, FontSize = 22, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(code, "Recovery code");
        panel.Children.Add(code);
        var buttons = new WrapPanel { Margin = new Thickness(0, 14, 0, 14) };
        buttons.Children.Add(Button("Print it", PrintCode, 12));
        buttons.Children.Add(Button("Save it as a file", SaveCode, 0));
        panel.Children.Add(buttons);
        _kept = new CheckBox { Content = "I've printed, saved or written down the code" };
        panel.Children.Add(_kept);
        Step.Content = panel;
    }

    private async Task ShowSummaryAsync()
    {
        Say("Ready to start", "Working out how much room your files need.");
        Next.Content = "Start my first backup";
        Next.IsEnabled = false;
        Step.Content = null;
        _enoughRoom = false;
        var drive = _drive!;
        _controller.SaveSettings(s => s with { Folders = _folders.Folders });
        var settings = _controller.Settings;
        var store = _carryOnWith;
        long needed;
        int count;
        try
        {
            (needed, count) = await Task.Run(() =>
            {
                var sources = Computer.SourcesFor(settings);
                if (store is not null)
                {
                    var changes = new BackupEngine(store, Computer.EngineOptionsFor(drive)).Preview(sources).Changes;
                    return (changes.New.Concat(changes.Changed).Sum(f => f.Size), changes.Total);
                }

                var files = Scanner.Scan(sources, CancellationToken.None).Files;
                return (files.Sum(f => f.Size), files.Count);
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log.Write("Couldn't work out the size", e);
            Warn("Your files couldn't be checked. Make sure the drive is plugged in, then go back and try again.");
            return;
        }

        if (_page != Page.Summary)
        {
            return;
        }

        _enoughRoom = needed + 200L * 1024 * 1024 < drive.Free;
        if (_enoughRoom)
        {
            IntroText.Text = $"{Wording.Files(count)} will be saved to {drive.Name}. They need {Wording.Size(needed)}, and {Wording.Size(drive.Free)} is free.\n\nThe first backup can take a while. After that, only new and changed files are copied.";
            Step.Content = Paragraph("Windows can also remember your settings, wallpaper and Wi-Fi passwords. To turn that on, open the Start menu and search for Windows Backup.");
            Next.IsEnabled = true;
            Next.Focus();
        }
        else
        {
            IntroText.Text = $"Your files need {Wording.Size(needed)}, but only {Wording.Size(drive.Free)} is free on {drive.Name}.";
            Warn("There isn't enough room. Go back and untick the biggest folders, such as Videos, or use a bigger drive.");
        }
    }

    private async void OnNext(object sender, RoutedEventArgs e)
    {
        if (_working)
        {
            return;
        }

        _working = true;
        try
        {
            Problem.Visibility = Visibility.Collapsed;
            if (await NextPageAsync() is { } next)
            {
                _earlier.Push(_page);
                Show(next);
            }
        }
        catch (Exception error)
        {
            Log.Write("Setup", error);
            Warn("That didn't work. Make sure the drive is plugged in, then try again.");
        }
        finally
        {
            _working = false;
        }
    }

    /// <summary>Checks this step's answer. Returns the next step, or null to stay here.</summary>
    private async Task<Page?> NextPageAsync()
    {
        switch (_page)
        {
            case Page.Drive:
                _carryOnWith = null;
                return _drive is null ? null : _drive.Backups.Count > 0 ? Page.Existing : await LookAtDriveAsync();

            case Page.AlreadyOnDrive:
                foreach (var (folder, box) in _suggested.Where(s => s.Box.IsChecked == true))
                {
                    _folders.TryAdd(folder.PcFolder!);
                }

                return Page.Folders;

            case Page.Existing when _recoverFirst:
                _controller.ShowRecovery();
                return null;

            case Page.Existing:
                if (_carryOnWith?.Info.Lock is { } existing)
                {
                    _key = await _controller.AskForKeyAsync(existing);
                    return _key is null ? null : Page.Folders;
                }

                return _carryOnWith is null ? await LookAtDriveAsync() : Page.Folders;

            case Page.Folders:
                _found = await ProgramList.FindAsync(_folders.Folders);
                return _found.Count > 0 ? Page.Programs : AfterPrograms();

            case Page.Programs:
                return AfterPrograms();

            case Page.Password when _usePassword:
                if (_password.Password.Length < 8)
                {
                    Warn("Use at least 8 characters. Three or four words together is easy to remember.");
                    return null;
                }

                if (_password.Password != _again.Password)
                {
                    Warn("The two passwords aren't the same. Type them again.");
                    return null;
                }

                var password = _password.Password;
                _lock = await Task.Run(() => BackupLock.Create(password));
                return Page.RecoveryCode;

            case Page.Password:
                _lock = null;
                return Page.Support;

            case Page.RecoveryCode:
                if (_kept.IsChecked != true)
                {
                    Warn("Print, save or write down the code first, then tick the box to say you have.");
                    return null;
                }

                return Page.Support;

            case Page.Support:
                return _support.TrySave() ? Page.Summary : null;

            default:
                Finish();
                return null;
        }
    }

    /// <summary>A backup that's being carried on with keeps whatever password it already has.</summary>
    private Page AfterPrograms() => _carryOnWith is null ? Page.Password : Page.Support;

    private void Finish()
    {
        if (!_enoughRoom || _drive is not { } drive)
        {
            return;
        }

        var store = _carryOnWith ?? BackupStore.Create(drive.Root, _controller.Settings.OwnerId, Environment.MachineName, Environment.UserName, _lock?.Lock);
        _controller.FinishSetup(drive, store, _carryOnWith is null ? _lock?.DataKey : _key);
        _done();
    }

    private void OnBack(object sender, RoutedEventArgs e)
    {
        if (!_working && _earlier.TryPop(out var page))
        {
            Show(page);
        }
    }

    private string CodeText => $"Recovery code for a Backup Backup drive\n\n{_lock!.Value.RecoveryCode}\n\nThis opens the backup if the password is forgotten. Keep it somewhere safe, away from the drive.\nMade on {DateTime.Now:d MMMM yyyy}";

    private void PrintCode()
    {
        var dialog = new PrintDialog();
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            var document = new FlowDocument(new Paragraph(new Run(CodeText)) { FontSize = 20 }) { PagePadding = new Thickness(90), ColumnWidth = double.PositiveInfinity };
            dialog.PrintDocument(((IDocumentPaginatorSource)document).DocumentPaginator, "Backup Backup recovery code");
        }
        catch (Exception e) when (e is System.Printing.PrintSystemException or InvalidOperationException)
        {
            Log.Write("Printing", e);
            Warn("It couldn't be printed. Check the printer, or save it as a file instead.");
        }
    }

    private void SaveCode()
    {
        var dialog = new SaveFileDialog { FileName = "Backup recovery code.txt", Filter = "Text file|*.txt", InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments) };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        if (_drive is not null && PathNames.IsSameOrInside(dialog.FileName, _drive.Root))
        {
            Warn("Save it somewhere other than the backup drive. If the drive was lost, the code would go with it.");
            return;
        }

        try
        {
            File.WriteAllText(dialog.FileName, CodeText);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Warn("It couldn't be saved there. Choose another folder.");
        }
    }

    private RadioButton Choice(string title, string detail, string group, bool picked, Action pick)
    {
        var words = new StackPanel();
        words.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap });
        words.Children.Add(new TextBlock { Text = detail, FontSize = 16, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0) });
        var button = new RadioButton { Content = words, GroupName = group, IsChecked = picked, MinWidth = 480 };
        AutomationProperties.SetName(button, $"{title}. {detail}");
        button.Checked += (_, _) => pick();
        return button;
    }

    private Button Button(string text, Action click, double after)
    {
        var button = new Button { Content = text, Style = (Style)FindResource("OtherButton"), Margin = new Thickness(0, 0, after, 0) };
        button.Click += (_, _) => click();
        return button;
    }

    private static TextBlock Label(string text) => new() { Text = text, FontSize = 16, Margin = new Thickness(0, 10, 0, 6) };

    private TextBlock Paragraph(string text) => new() { Text = text, Style = (Style)FindResource("Body"), Margin = new Thickness(0, 16, 0, 0) };
}
