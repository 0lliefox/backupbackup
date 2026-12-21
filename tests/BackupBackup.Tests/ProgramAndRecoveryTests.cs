using BackupBackup.Core.Engine;
using BackupBackup.Core.Programs;
using BackupBackup.Core.Recovery;
using BackupBackup.Core.Security;
using BackupBackup.Core.Storage;

namespace BackupBackup.Tests;

public sealed class ProgramAndRecoveryTests : IDisposable
{
    private readonly TestFolders _folders = new();

    private string Profile => Path.Combine(_folders.Root, "pc");

    private string Recovered => Path.Combine(_folders.Root, "new pc", "Desktop", "Recovered files");

    public void Dispose() => _folders.Dispose();

    [Fact]
    public void Finds_program_files_but_never_passwords_or_sign_ins()
    {
        string[] wanted =
        [
            "AppData/Roaming/Adobe/Adobe Photoshop 2026/Adobe Photoshop 2026 Settings/Actions Palette.psp",
            "AppData/Roaming/Thunderbird/profiles.ini",
            "AppData/Roaming/Thunderbird/Profiles/abc.default/Mail/Local Folders/Inbox",
            "AppData/Roaming/Mozilla/Firefox/Profiles/xyz.default/bookmarkbackups/bookmarks.jsonlz4",
            "AppData/Local/Google/Chrome/User Data/Default/Bookmarks",
            "AppData/Local/Microsoft/Outlook/old.pst",
            "Art/My Catalogue/Photos.lrcat",
            "Art/My Catalogue/Backups/2026/Photos.zip",
        ];
        string[] unwanted =
        [
            "AppData/Roaming/Thunderbird/Profiles/abc.default/logins.json",
            "AppData/Roaming/Thunderbird/Profiles/abc.default/logins-backup.json",
            "AppData/Roaming/Thunderbird/Profiles/abc.default/key4.db",
            "AppData/Roaming/Thunderbird/Profiles/abc.default/cookies.sqlite",
            "AppData/Roaming/Mozilla/Firefox/Profiles/xyz.default/key4.db",
            "AppData/Roaming/Mozilla/Firefox/Profiles/xyz.default/logins.json",
            "AppData/Local/Google/Chrome/User Data/Local State",
            "AppData/Local/Google/Chrome/User Data/Default/Login Data",
            "AppData/Local/Google/Chrome/User Data/Default/Network/Cookies",
            "AppData/Local/Google/Chrome/User Data/Default/EncryptedBookmarks2",
            "AppData/Local/Microsoft/Outlook/live.ost",
            "Art/My Catalogue/holiday.jpg",
            "Art/My Catalogue/Photos Previews.lrdata/1.preview",
        ];
        foreach (var file in wanted.Concat(unwanted))
        {
            Touch(Path.Combine(Profile, file));
        }

        var found = ProgramCatalog.Find(Places, [_folders.Source]);
        new BackupEngine(_folders.Store, TestFolders.Options).Run(found.SelectMany(f => f.Sources).ToList());

        var saved = _folders.Store.ListFiles().Select(f => Path.GetFileName(f.FullPath)).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(wanted.Select(w => Path.GetFileName(w)).Order(StringComparer.Ordinal), saved);
        Assert.All(_folders.Store.ListFiles(), f => Assert.StartsWith("Program files and settings/", f.Key));
    }

    [Fact]
    public void Does_not_save_a_program_folder_twice_when_documents_covers_it()
    {
        Touch(Path.Combine(_folders.Source, "Outlook Files", "mail.pst"));

        Assert.Empty(ProgramCatalog.Find(Places, [_folders.Source]));
        Assert.Equal("outlook", Assert.Single(ProgramCatalog.Find(Places, [])).Program.Id);
    }

    [Fact]
    public void Program_ids_and_drive_folders_are_unique_and_every_program_has_instructions()
    {
        Assert.Equal(ProgramCatalog.All.Count, ProgramCatalog.All.Select(p => p.Id).Distinct().Count());
        Assert.Equal(ProgramCatalog.All.Count, ProgramCatalog.All.Select(p => p.Name).Distinct().Count());
        Assert.All(ProgramCatalog.All, p => Assert.False(string.IsNullOrWhiteSpace(p.HowToUse)));
    }

    [Fact]
    public void Refuses_folders_that_would_make_a_bad_backup()
    {
        var appData = Path.Combine(Profile, "AppData");
        var windows = Path.Combine(_folders.Root, "windows");
        var inside = Path.Combine(_folders.Source, "Inside");
        foreach (var folder in new[] { Path.Combine(appData, "Roaming"), Path.Combine(windows, "System32"), inside, Path.Combine(Profile, "Pictures") })
        {
            Directory.CreateDirectory(folder);
        }

        FolderProblem? Check(string folder) => FolderRules.Check(folder, _folders.Drive, [windows], appData, [_folders.Source]);

        Assert.Equal(FolderProblem.Missing, Check(Path.Combine(Profile, "nowhere")));
        Assert.Equal(FolderProblem.WholeDrive, Check(Path.GetPathRoot(_folders.Root)!));
        Assert.Equal(FolderProblem.OnBackupDrive, Check(_folders.Store.Folder));
        Assert.Equal(FolderProblem.BelongsToWindows, Check(Path.Combine(windows, "System32")));
        Assert.Equal(FolderProblem.ProgramData, Check(Path.Combine(appData, "Roaming")));
        Assert.Equal(FolderProblem.ProgramData, Check(Profile));
        Assert.Equal(FolderProblem.AlreadyIncluded, Check(inside));
        Assert.Null(Check(Path.Combine(Profile, "Pictures")));
    }

    [Fact]
    public void Recovering_keeps_both_when_the_pc_has_a_different_file()
    {
        _folders.Write("letter.txt", "from the backup");
        _folders.Write("same.txt", "same");
        _folders.Run();
        _folders.Write("letter.txt", "newer on the pc", DateTime.UtcNow);

        var service = new RecoveryService(_folders.Store, TestFolders.Options);
        var result = service.Recover(PlanEverything(service, _folders.Source), Recovered);

        Assert.Equal((BackupOutcome.Finished, 1, 1, 1), (result.Outcome, result.Recovered, result.AlreadyThere, result.KeptBoth));
        Assert.Equal("newer on the pc", File.ReadAllText(Path.Combine(_folders.Source, "letter.txt")));
        Assert.Equal("from the backup", File.ReadAllText(Path.Combine(_folders.Source, "letter (recovered).txt")));

        // A second go finds everything in place and adds nothing.
        Assert.Equal(2, service.Recover(PlanEverything(service, _folders.Source), Recovered).AlreadyThere);
        Assert.Equal(3, Directory.GetFiles(_folders.Source).Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Recovers_everything_onto_a_new_pc(bool withPassword)
    {
        var (backupLock, key, _) = BackupLock.Create("secret", iterations: 1000);
        using var folders = new TestFolders(withPassword ? backupLock : null);
        var profile = Path.Combine(folders.Root, "pc");
        folders.Write("Trips/plan.txt", "beach");
        Touch(Path.Combine(profile, "Recipes", "soup.txt"));
        Touch(Path.Combine(profile, "AppData/Roaming/Microsoft/Signatures/me.htm"));
        var programs = ProgramCatalog.Find(p => p == Place.AppData ? Path.Combine(profile, "AppData/Roaming") : null, []);
        var sources = folders.Sources.Append(new BackupSource("Recipes", Path.Combine(profile, "Recipes"))).Concat(programs.SelectMany(p => p.Sources)).ToList();
        var dataKey = withPassword ? key : null;
        Assert.True(new BackupEngine(folders.Store, TestFolders.Options with { ProfileFolder = profile }, dataKey).Run(sources).EverythingSaved);

        var newProfile = Path.Combine(folders.Root, "new pc");
        var recovered = Path.Combine(newProfile, "Desktop", "Recovered files");
        var store = BackupStore.TryOpen(folders.Store.Folder)!;
        var service = new RecoveryService(store, TestFolders.Options, dataKey);
        var result = service.Recover(service.PlanEverything(name => Path.Combine(newProfile, "OneDrive", name), newProfile, recovered), recovered);

        Assert.Equal((BackupOutcome.Finished, 3), (result.Outcome, result.Recovered));
        Assert.Empty(result.Problems);
        Assert.Equal("beach", File.ReadAllText(Path.Combine(newProfile, "OneDrive/Documents/Trips/plan.txt")));
        Assert.Equal("soup.txt", File.ReadAllText(Path.Combine(newProfile, "Recipes/soup.txt")));
        Assert.Equal("me.htm", File.ReadAllText(Path.Combine(recovered, "Program files and settings/Outlook/Signatures/me.htm")));
        Assert.True(File.Exists(Path.Combine(recovered, "Program files and settings/Outlook/What to do with these files.txt")));
        Assert.Empty(Directory.EnumerateFiles(newProfile, "*.recovering", SearchOption.AllDirectories));
    }

    [Fact]
    public void Says_so_when_a_file_was_damaged_on_the_drive()
    {
        _folders.Write("photo.jpg", "beach");
        _folders.Run();
        var stored = _folders.Store.PathFor("Documents/photo.jpg");
        File.WriteAllText(stored, "bXach");

        var service = new RecoveryService(_folders.Store, TestFolders.Options);
        var result = service.Recover(RecoveryService.PlanPicked(_folders.Store.ListFiles(), Recovered), Recovered);

        Assert.Equal(ProblemKind.Damaged, Assert.Single(result.Problems).Kind);
    }

    [Fact]
    public void Checks_there_is_room_before_recovering()
    {
        _folders.Write("big.bin", new string('x', 5000));
        _folders.Run();

        var service = new RecoveryService(_folders.Store, TestFolders.Options with { FreeSpace = _ => 100 });
        var result = service.Recover(RecoveryService.PlanPicked(_folders.Store.ListFiles(), Recovered), Recovered);

        Assert.Equal(BackupOutcome.NotEnoughSpace, result.Outcome);
        Assert.False(Directory.Exists(Recovered));
    }

    private IReadOnlyList<RecoveryItem> PlanEverything(RecoveryService service, string documents) =>
        service.PlanEverything(name => name == "Documents" ? documents : null, Profile, Recovered);

    private string? Places(Place place) => place switch
    {
        Place.AppData => Path.Combine(Profile, "AppData", "Roaming"),
        Place.LocalAppData => Path.Combine(Profile, "AppData", "Local"),
        Place.Profile => Profile,
        Place.Documents => _folders.Source,
        _ => null,
    };

    private static void Touch(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, Path.GetFileName(path));
    }
}
