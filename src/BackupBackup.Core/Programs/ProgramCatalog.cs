using BackupBackup.Core.Engine;
using BackupBackup.Core.Storage;

namespace BackupBackup.Core.Programs;

public enum Place
{
    AppData,
    LocalAppData,
    ProgramData,
    Profile,
    Documents,
}

/// <summary>One place a program keeps files worth saving.</summary>
/// <param name="Path">Relative to <paramref name="In"/>. A '*' matches any part of one folder name.</param>
/// <param name="Only">If given, only these file names directly inside the folder are saved.</param>
/// <param name="Skip">Folder or file names to leave out.</param>
public sealed record ProgramFolder(string Label, Place In, string Path, string[]? Only = null, string[]? Skip = null);

/// <summary>A program the app knows how to back up. Supporting another one means adding an entry to the list.</summary>
public sealed record KnownProgram(string Id, string Name, string What, ProgramFolder[] Folders, string HowToUse)
{
    /// <summary>Whether it's ticked when first found.</summary>
    public bool OnByDefault { get; init; } = true;

    public ProgramFileRule? CloseFirst { get; init; }

    /// <summary>Files to look for anywhere in the person's own folder, because they can be kept anywhere.</summary>
    public string? LookFor { get; init; }
}

public sealed record FoundProgram(KnownProgram Program, IReadOnlyList<BackupSource> Sources);

/// <summary>Knows where common programs keep things that are hard to replace.</summary>
public static class ProgramCatalog
{
    public const string DriveFolder = "Program files and settings";

    private const int SearchDepth = 5;

    /// <summary>Saved passwords, sign-ins and private keys. These are never copied, whatever program they belong to.</summary>
    private static readonly string[] Secrets =
    [
        "Login Data*", "Cookies*", "Local State", "Web Data*", "Encrypted*Bookmarks*",
        "logins*.json", "key?.db", "cookies.sqlite*", "signons*", "*.pfx", "*.p12", "*.ost",
    ];

    private static readonly string[] Bookmarks = ["Bookmarks", "AccountBookmarks"];

    private const string SameVersion = "These suit the version of the program they came from. Install the program and sign in first, then close it before copying anything back.";

    public static IReadOnlyList<KnownProgram> All { get; } =
    [
        new("lightroom", "Adobe Lightroom", "Your photo edits, albums and presets",
            [
                new("Develop presets", Place.AppData, "Adobe/CameraRaw/Settings"),
                new("Lightroom settings", Place.AppData, "Adobe/Lightroom", Skip: ["*Cache*"]),
            ],
            "Install Lightroom Classic and sign in. To open your catalogue, copy its whole folder to Pictures, then double-click the file ending in .lrcat.")
        {
            CloseFirst = new("Adobe Lightroom", ["Lightroom"], ["*.lrcat", "*.lrcat-*"], Anywhere: true),
            LookFor = "*.lrcat",
        },
        new("photoshop", "Adobe Photoshop", "Your presets, actions and preferences",
            [
                new("Settings", Place.AppData, "Adobe/Adobe Photoshop 2*/Adobe Photoshop * Settings"),
                new("Presets", Place.AppData, "Adobe/Adobe Photoshop 2*/Presets"),
            ], SameVersion) { CloseFirst = new("Adobe Photoshop", ["Photoshop"], []) },
        new("elements", "Adobe Photoshop Elements", "Your photo tags and albums",
            [
                new("Catalogues", Place.ProgramData, "Adobe/Elements Organizer/Catalogs"),
                new("Catalogues for this person", Place.AppData, "Adobe/Elements Organizer/Catalogs"),
            ],
            "Install Photoshop Elements first. In the Organizer, choose File, then Manage Catalogs, and open the catalogue from this folder.")
            { CloseFirst = new("Adobe Photoshop Elements", ["PhotoshopElementsOrganizer", "PhotoshopElementsEditor"], []) },
        new("illustrator", "Adobe Illustrator", "Your preferences, swatches and workspaces",
            [new("Settings", Place.AppData, "Adobe/Adobe Illustrator * Settings", Skip: ["*Cache*"])], SameVersion)
            { CloseFirst = new("Adobe Illustrator", ["Illustrator"], []) },
        new("indesign", "Adobe InDesign", "Your presets and workspaces",
            [new("Settings", Place.AppData, "Adobe/InDesign", Skip: ["*Cache*"])], SameVersion)
            { CloseFirst = new("Adobe InDesign", ["InDesign"], []) },
        new("premiere", "Adobe Premiere Pro", "Your shortcuts, workspaces and preferences",
            [new("Profiles", Place.Documents, "Adobe/Premiere Pro/*/Profile-*")], SameVersion)
            { CloseFirst = new("Adobe Premiere Pro", ["Adobe Premiere Pro"], []) },
        new("acrobat", "Adobe Acrobat", "Your custom stamps",
            [new("Stamps", Place.AppData, "Adobe/Acrobat/*/Stamps")], SameVersion)
            { CloseFirst = new("Adobe Acrobat", ["Acrobat", "AcroRd32"], []) },
        new("outlook", "Outlook", "Email kept on this PC, and your signatures",
            [
                new("Email", Place.LocalAppData, "Microsoft/Outlook", Only: ["*.pst"]),
                new("Email in Documents", Place.Documents, "Outlook Files", Only: ["*.pst"]),
                new("Signatures", Place.AppData, "Microsoft/Signatures"),
            ],
            "Set up your email account in Outlook first. Then choose File, Open & Export, Open Outlook Data File, and pick the file ending in .pst.")
            { CloseFirst = new("Outlook", ["OUTLOOK"], ["*.pst"], Anywhere: true) },
        new("office", "Microsoft Office", "Your templates and custom dictionaries",
            [
                new("Templates", Place.AppData, "Microsoft/Templates"),
                new("Dictionaries", Place.AppData, "Microsoft/UProof"),
                new("Newer dictionaries", Place.AppData, "Microsoft/Office/16.0/*/Proofing"),
            ],
            "Close Word, then copy the templates into the folder Word uses for templates. Word shows it under File, Options, Advanced, File Locations.")
            { CloseFirst = new("Word", ["WINWORD"], ["*.dotm"]) },
        new("thunderbird", "Thunderbird", "Your email and address book, without saved passwords",
            [new("Profile", Place.AppData, "Thunderbird", Skip: ["cache2", "startupCache", "Crash Reports", "Pending Pings"])],
            "Install Thunderbird, open it once and close it. Then copy this folder's contents into Thunderbird's own folder. It will ask for your email password.")
            { CloseFirst = new("Thunderbird", ["thunderbird"], []) },
        new("chrome", "Google Chrome", "Your bookmarks",
            [new("Bookmarks", Place.LocalAppData, "Google/Chrome/User Data/*", Only: Bookmarks)],
            "If you sign in to Chrome, your bookmarks usually come back by themselves. If not, ask someone who knows the PC to help with these files."),
        new("edge", "Microsoft Edge", "Your favourites",
            [new("Favourites", Place.LocalAppData, "Microsoft/Edge/User Data/*", Only: Bookmarks)],
            "If you sign in to Edge, your favourites usually come back by themselves. If not, ask someone who knows the PC to help with these files."),
        new("firefox", "Firefox", "Your bookmarks",
            [new("Bookmarks", Place.AppData, "Mozilla/Firefox/Profiles/*/bookmarkbackups")],
            "In Firefox, open Manage Bookmarks, choose Import and Backup, then Restore, and pick the newest file. This replaces the bookmarks already there."),
        new("stickynotes", "Sticky Notes", "Your notes",
            [new("Notes", Place.LocalAppData, "Packages/Microsoft.MicrosoftStickyNotes_8wekyb3d8bbwe/LocalState")],
            "Signing in to Sticky Notes with your Microsoft account is the most reliable way to get notes back. These files are a spare copy.")
            { CloseFirst = new("Sticky Notes", ["Microsoft.Notes"], []) },
        new("fonts", "Fonts", "Fonts you installed yourself",
            [new("Fonts", Place.LocalAppData, "Microsoft/Windows/Fonts")],
            "Select the fonts, right-click them and choose Install."),
        new("savedgames", "Saved games", "Progress in games that save here",
            [new("Saved Games", Place.Profile, "Saved Games")],
            "Install the game first, then copy its folder back into Saved Games."),
        new("iphone", "iPhone backups", "Backups of a phone or tablet made on this PC",
            [
                new("Backups", Place.Profile, "Apple/MobileSync/Backup"),
                new("Backups from iTunes", Place.AppData, "Apple Computer/MobileSync/Backup"),
            ],
            "Install Apple Devices or iTunes, then copy these folders back into its backup folder before connecting the phone.")
        {
            OnByDefault = false,
            CloseFirst = new("Apple Devices", ["iTunes", "AppleDevices"], []),
        },
    ];

    public static IReadOnlyList<ProgramFileRule> CloseFirstRules { get; } = All.Select(p => p.CloseFirst).OfType<ProgramFileRule>().ToList();

    /// <summary>Lists the programs that have something to save and isn't already covered by a chosen folder.</summary>
    public static IReadOnlyList<FoundProgram> Find(Func<Place, string?> places, IReadOnlyList<string> chosenFolders)
    {
        var found = new List<FoundProgram>();
        foreach (var program in All)
        {
            var sources = program.Folders.SelectMany(f => Expand(program, f, places)).Concat(LookFor(program, places, chosenFolders))
                .Where(s => !chosenFolders.Any(c => PathNames.IsSameOrInside(s.Path, c)))
                .Where(HasFiles)
                .DistinctBy(s => PathNames.Normalise(s.Path), PathNames.Comparer)
                .ToList();
            if (sources.Count > 0)
            {
                found.Add(new FoundProgram(program, sources));
            }
        }

        return found;
    }

    private static IEnumerable<BackupSource> Expand(KnownProgram program, ProgramFolder folder, Func<Place, string?> places)
    {
        if (places(folder.In) is not { Length: > 0 } start)
        {
            yield break;
        }

        var matches = new List<(string Path, string Suffix)> { (start, "") };
        foreach (var part in folder.Path.Split('/'))
        {
            matches = !part.Contains('*')
                ? matches.Select(m => (Path.Combine(m.Path, part), m.Suffix)).Where(m => Directory.Exists(m.Item1)).ToList()
                : matches.SelectMany(m => SafeFolders(m.Path).Where(d => Scanner.Matches([part], Path.GetFileName(d)))
                    .Select(d => (d, PathNames.Combine(m.Suffix, Path.GetFileName(d))))).ToList();
        }

        var skip = Secrets.Concat(folder.Skip ?? []).ToArray();
        foreach (var (path, suffix) in matches)
        {
            yield return Source(program, PathNames.Combine(folder.Label, suffix), path, (relative, isFolder) =>
            {
                var name = relative[(relative.LastIndexOf('/') + 1)..];
                return !Scanner.Matches(skip, name) && (folder.Only is null || (!isFolder && Scanner.Matches(folder.Only, name)));
            });
        }
    }

    private static IEnumerable<BackupSource> LookFor(KnownProgram program, Func<Place, string?> places, IReadOnlyList<string> chosenFolders)
    {
        if (program.LookFor is not { } pattern || places(Place.Profile) is not { Length: > 0 } profile)
        {
            return [];
        }

        var avoid = chosenFolders.Append(Path.Combine(profile, "AppData")).ToList();
        return Search(profile, SearchDepth).Select((folder, n) => Source(program, $"Catalogue {n + 1}", folder, (relative, isFolder) =>
        {
            var top = relative.Split('/')[0];
            return Scanner.Matches([pattern, pattern + "-*"], top) || top.Equals("Backups", PathNames.Comparison);
        }));

        IEnumerable<string> Search(string folder, int depth)
        {
            if (avoid.Any(a => PathNames.IsSameOrInside(folder, a)))
            {
                yield break;
            }

            if (SafeFiles(folder).Any(f => Scanner.Matches([pattern], Path.GetFileName(f))))
            {
                yield return folder;
            }

            foreach (var inner in depth == 0 ? [] : SafeFolders(folder).SelectMany(f => Search(f, depth - 1)))
            {
                yield return inner;
            }
        }
    }

    private static BackupSource Source(KnownProgram program, string label, string path, Func<string, bool, bool> include) =>
        new($"{DriveFolder}/{program.Name}/{label}", path, SourceKind.Program, Include: include, Program: program.CloseFirst?.Program ?? program.Name);

    private static bool HasFiles(BackupSource source) => Scanner.Scan([source], CancellationToken.None).Files.Count > 0;

    private static IEnumerable<string> SafeFolders(string path) => Safe(() => new DirectoryInfo(path).EnumerateDirectories().Where(d => d.LinkTarget is null).Select(d => d.FullName).ToList());

    private static IEnumerable<string> SafeFiles(string path) => Safe(() => Directory.EnumerateFiles(path).ToList());

    private static List<string> Safe(Func<List<string>> list)
    {
        try
        {
            return list();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
