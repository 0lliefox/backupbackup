using System.Text;
using BackupBackup.Core;
using BackupBackup.Core.Recovery;

namespace BackupBackup.Tests;

/// <summary>Drives filled by hand over the years, where neither the folders nor the names can be relied on.</summary>
public sealed class DriveMatchingTests : IDisposable
{
    private static readonly DateTime Today = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "backup-backup-tests", Guid.NewGuid().ToString("N"));

    private string Drive => Path.Combine(_root, "drive");

    private string Pc => Path.Combine(_root, "pc");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    /// <summary>The same text always gives the same contents, so two files can be copies of each other or not.</summary>
    private void Write(string path, string contents, int daysOld, int size = 0)
    {
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var bytes = Encoding.UTF8.GetBytes(contents);
        if (size > 0)
        {
            var filled = new byte[size];
            for (var i = 0; i < size; i++)
            {
                filled[i] = bytes[i % bytes.Length];
            }

            bytes = filled;
        }

        File.WriteAllBytes(full, bytes);
        File.SetLastWriteTimeUtc(full, Today.AddDays(-daysOld));
    }

    private DriveScan Scan(params string[] chosen) =>
        DriveContents.Scan(Drive, [Pc], chosen.Select(c => Path.Combine(Pc, c)).ToList(), CancellationToken.None);

    private static IEnumerable<string> Names(IEnumerable<DriveFile> files) => files.Select(f => Path.GetFileName(f.Path)).Order();

    [Fact]
    public void Newer_versions_on_the_pc_are_recognised_in_a_folder_with_a_different_name()
    {
        for (var n = 0; n < 20; n++)
        {
            Write($"drive/misc from laptop/Doc {n}.docx", $"first {n}", 200);
            Write($"pc/Documents/House/Doc {n}.docx", n < 12 ? $"first {n}, then edited" : $"first {n}", n < 12 ? 5 : 200);
        }

        var scan = Scan("Documents");

        var documents = Assert.Single(scan.PcFolders);
        Assert.Equal((Path.Combine(Pc, "Documents"), true, 8, 12, 0), (documents.Path, documents.Covered, documents.Same, documents.NewerOnPc, documents.NewerOnDrive));
        Assert.Empty(scan.OnlyOnDrive);
        Assert.Empty(scan.Suggestions);
    }

    [Fact]
    public void A_folder_is_suggested_even_when_every_file_in_it_has_been_edited()
    {
        for (var n = 0; n < 10; n++)
        {
            Write($"drive/zz old/Plan {n}.docx", $"plan {n}", 200);
            Write($"pc/Work/Plan {n}.docx", $"plan {n} with changes", 5);
        }

        var scan = Scan("Documents");

        var work = Assert.Single(scan.Suggestions);
        Assert.Equal((Path.Combine(Pc, "Work"), 10), (work.Path, work.NewerOnPc));
        Assert.Empty(scan.OnlyOnDrive);
    }

    [Fact]
    public void One_edited_file_is_enough_to_suggest_its_folder()
    {
        Write("drive/Allotment rota.xlsx", "spring", 300);
        Write("pc/Allotment/Allotment rota.xlsx", "spring and summer", 3);

        Assert.Equal(Path.Combine(Pc, "Allotment"), Assert.Single(Scan("Documents").Suggestions).Path);
    }

    [Fact]
    public void Everything_in_one_heap_is_matched_to_several_folders_and_never_the_whole_user_folder()
    {
        for (var n = 0; n < 10; n++)
        {
            Write($"drive/Stuff/house {n}.docx", $"house {n}", 200);
            Write($"pc/Documents/house {n}.docx", $"house {n}", 200);
            Write($"drive/Stuff/work {n}.docx", $"work {n}", 200);
            Write($"pc/Work/work {n}.docx", $"work {n}", 200);
            Write($"drive/Stuff/recipe {n}.docx", $"recipe {n}", 200);
            Write($"pc/Kitchen/Recipes/recipe {n}.docx", $"recipe {n}", 200);
        }

        var scan = Scan("Documents");

        Assert.Equal([Path.Combine(Pc, "Kitchen", "Recipes"), Path.Combine(Pc, "Work")], scan.Suggestions.Select(s => s.Path).Order());
        Assert.Equal(10, scan.PcFolders.Single(f => f.Covered).Same);
    }

    [Fact]
    public void Folders_beside_a_chosen_one_are_suggested_separately()
    {
        for (var n = 0; n < 6; n++)
        {
            Write($"drive/a/tax {n}.pdf", $"tax {n}", 90);
            Write($"pc/OneDrive/Tax/tax {n}.pdf", $"tax {n}", 90);
            Write($"drive/a/choir {n}.pdf", $"choir {n}", 90);
            Write($"pc/OneDrive/Choir/choir {n}.pdf", $"choir {n}", 90);
        }

        Directory.CreateDirectory(Path.Combine(Pc, "OneDrive", "Documents"));

        Assert.Equal([Path.Combine(Pc, "OneDrive", "Choir"), Path.Combine(Pc, "OneDrive", "Tax")], Scan("OneDrive/Documents").Suggestions.Select(s => s.Path).Order());
    }

    [Fact]
    public void Renamed_and_moved_files_are_found_by_what_is_in_them()
    {
        for (var n = 0; n < 10; n++)
        {
            Write($"drive/phone/IMG_{n:0000}.jpg", $"photo {n}", 400, 90_000);
            Write($"pc/Pictures/Cornwall/Beach {n}.jpg", $"photo {n}", 30, 90_000);
        }

        // The same size as a photo that is on the PC, but a different picture.
        Write("drive/phone/IMG_0099.jpg", "photo X", 400, 90_000);

        var scan = Scan("Pictures");

        Assert.Equal(10, Assert.Single(scan.PcFolders).Same);
        Assert.Equal(["IMG_0099.jpg"], Names(scan.OnlyOnDrive));
    }

    [Fact]
    public void Many_renamed_photos_of_exactly_the_same_size_are_all_found()
    {
        for (var n = 0; n < 60; n++)
        {
            Write($"drive/raw/DSC_{n:0000}.nef", $"raw {n:00}", 400, 3000);
            Write($"pc/Pictures/Raw/Garden {59 - n}.nef", $"raw {n:00}", 30, 3000);
        }

        var scan = Scan("Pictures");

        Assert.Equal(60, Assert.Single(scan.PcFolders).Same);
        Assert.Empty(scan.OnlyOnDrive);
    }

    [Fact]
    public void Running_out_of_time_is_admitted()
    {
        Write("drive/phone/IMG_0001.jpg", "photo", 400);
        Write("pc/Pictures/Beach.jpg", "photo", 30);

        Assert.True(DriveContents.Scan(Drive, [Pc], [], CancellationToken.None, timeForReading: TimeSpan.Zero).Incomplete);
        Assert.False(Scan("Pictures").Incomplete);
    }

    [Fact]
    public void Camera_names_alone_never_count_as_the_same_photo()
    {
        for (var n = 0; n < 30; n++)
        {
            Write($"drive/Camera/IMG_{n:0000}.jpg", $"wedding {n}", 900);
            Write($"pc/Pictures/Garden/IMG_{n:0000}.jpg", $"garden photo {n}", 10);
        }

        var scan = Scan("Pictures");

        Assert.Equal(30, scan.OnlyOnDrive.Count);
        Assert.Empty(scan.PcFolders);
    }

    [Fact]
    public void An_edited_photo_is_recognised_when_its_neighbours_match()
    {
        for (var n = 0; n < 10; n++)
        {
            Write($"drive/Camera/IMG_{n:0000}.jpg", $"garden {n}", 900);
            Write($"pc/Pictures/Garden/IMG_{n:0000}.jpg", n == 4 ? "garden 4, cropped" : $"garden {n}", n == 4 ? 10 : 900);
        }

        var pictures = Assert.Single(Scan("Pictures").PcFolders);
        Assert.Equal((9, 1), (pictures.Same, pictures.NewerOnPc));
    }

    [Fact]
    public void Common_names_in_unrelated_places_are_not_treated_as_versions()
    {
        Write("drive/a/Letter.docx", "to the bank", 900);
        Write("pc/Documents/Letter.docx", "to the council about the bins", 10);
        Write("drive/a/Document1.docx", "x", 900);
        Write("pc/Documents/Document1.docx", "something else", 10);

        // A clear name, but in two places on the PC, so there's no telling which one it belongs to.
        Write("drive/a/Garden party.docx", "2019", 900);
        Write("pc/Documents/2024/Garden party.docx", "for 2024", 500);
        Write("pc/Documents/2025/Garden party.docx", "for 2025, in July", 100);

        Assert.Equal(["Document1.docx", "Garden party.docx", "Letter.docx"], Names(Scan("Documents").OnlyOnDrive));
    }

    [Fact]
    public void A_newer_copy_on_the_drive_is_never_called_old()
    {
        Write("drive/Budget 2026.xlsx", "January to June", 10);
        Write("pc/Documents/Budget 2026.xlsx", "January", 100);

        var scan = Scan("Documents");

        Assert.Equal(["Budget 2026.xlsx"], Names(scan.NewerOnDrive));
        Assert.Equal(["Budget 2026.xlsx"], Names(scan.WorthCopying));
        Assert.Equal(1, Assert.Single(scan.PcFolders).NewerOnDrive);
    }

    [Fact]
    public void An_edit_that_leaves_the_size_alone_is_still_noticed()
    {
        Write("drive/x/Household budget.xls", "A", 200, 4096);
        Write("pc/Documents/Household budget.xls", "B", 2, 4096);

        var documents = Assert.Single(Scan("Documents").PcFolders);
        Assert.Equal((0, 1), (documents.Same, documents.NewerOnPc));
    }

    [Fact]
    public void Copies_that_lost_their_dates_still_match()
    {
        for (var n = 0; n < 5; n++)
        {
            Write($"drive/x/minutes {n}.docx", $"minutes {n}", 1);
            Write($"pc/Documents/minutes {n}.docx", $"minutes {n}", 700);
        }

        var scan = Scan("Documents");

        Assert.Equal(5, Assert.Single(scan.PcFolders).Same);
        Assert.Empty(scan.NewerOnDrive);
    }

    [Fact]
    public void Copies_in_two_places_on_the_pc_prefer_the_one_being_backed_up()
    {
        for (var n = 0; n < 10; n++)
        {
            Write($"drive/q/R{n} survey.pdf", $"survey {n}", 200);
            Write($"pc/Archive/R{n} survey.pdf", $"survey {n}", 200);
            Write($"pc/Documents/Reports/R{n} survey.pdf", $"survey {n}", 200);
        }

        var scan = Scan("Documents");

        Assert.Empty(scan.Suggestions);
        Assert.Equal(10, Assert.Single(scan.PcFolders).Same);
    }

    [Fact]
    public void Several_old_copies_of_one_file_count_once()
    {
        Write("drive/2019/Family tree.docx", "Gran", 2000);
        Write("drive/2021/Family tree.docx", "Gran and Grandad", 1500);
        Write("drive/latest/Family tree.docx", "Gran, Grandad and Jo", 50);
        Write("pc/Genealogy/Family tree.docx", "Gran, Grandad and Jo", 50);

        var scan = Scan("Documents");

        Assert.Equal((1, 0, 0), (scan.PcFolders[0].Same, scan.PcFolders[0].NewerOnPc, scan.PcFolders[0].NewerOnDrive));
        Assert.Empty(scan.OnlyOnDrive);
    }

    [Fact]
    public void Places_that_hold_other_places_are_only_looked_at_once()
    {
        for (var n = 0; n < 6; n++)
        {
            Write($"drive/x/ledger {n}.xlsx", $"ledger {n}", 90);
            Write($"pc/Users/Sam/Accounts/ledger {n}.xlsx", $"ledger {n}", 90);
            Write($"drive/y/rota {n}.xlsx", $"rota {n}", 90);
            Write($"pc/Rotas/rota {n}.xlsx", $"rota {n}", 90);
        }

        var scan = DriveContents.Scan(Drive, [Path.Combine(Pc, "Users", "Sam"), Pc], [], CancellationToken.None);

        Assert.Equal([Path.Combine(Pc, "Rotas"), Path.Combine(Pc, "Users", "Sam", "Accounts")], scan.Suggestions.Select(s => s.Path).Order());
        Assert.All(scan.Suggestions, s => Assert.Equal(6, s.Same));
    }

    [Fact]
    public void Folders_that_belong_to_programs_are_not_suggested()
    {
        for (var n = 0; n < 6; n++)
        {
            Write($"drive/x/snippet {n}.txt", $"snippet {n}", 90);
            Write($"pc/.editor/snippets/snippet {n}.txt", $"snippet {n}", 90);
        }

        Assert.Empty(Scan("Documents").Suggestions);
    }

    [Fact]
    public void Nothing_on_the_drive_or_the_pc_is_changed()
    {
        Write("drive/x/Will.docx", "old will", 900);
        Write("pc/Documents/Will.docx", "newer will", 9);
        var before = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Order().Select(f => (f, File.GetLastWriteTimeUtc(f), File.ReadAllText(f))).ToList();

        Scan("Documents");

        Assert.Equal(before, Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Order().Select(f => (f, File.GetLastWriteTimeUtc(f), File.ReadAllText(f))).ToList());
    }

    [Fact]
    public void A_copy_in_an_old_version_of_windows_does_not_count_as_being_on_the_pc()
    {
        Write("drive/x/Will.docx", "my will", 900);
        Write("pc/Windows.old/Users/Sam/Documents/Will.docx", "my will", 900);

        Assert.Equal(["Will.docx"], Names(Scan("Documents").OnlyOnDrive));
    }

    [Fact]
    public void A_chosen_folder_away_from_the_usual_places_is_looked_at_too()
    {
        Write("drive/x/Choir list.docx", "altos", 90);
        Write("elsewhere/Choir/Choir list.docx", "altos and tenors", 3);

        var choir = Assert.Single(DriveContents.Scan(Drive, [Pc], [Path.Combine(_root, "elsewhere", "Choir")], CancellationToken.None).PcFolders);

        Assert.Equal((true, 1), (choir.Covered, choir.NewerOnPc));
    }

    [Fact]
    public void The_comparison_is_put_in_plain_words()
    {
        Assert.Equal("The drive has copies of 20 files from Documents. 12 of them have a newer version on this PC, which your backup includes.", Wording.ForDriveCopies(new PcFolder(Path.Combine(Pc, "Documents"), true, 8, 12, 0)));
        Assert.Equal("The drive has a copy of 1 file from Work. It has a newer version on this PC.", Wording.ForDriveCopies(new PcFolder(Path.Combine(Pc, "Work"), false, 0, 1, 0)));
        Assert.Equal("The drive has copies of 5 files from Work.", Wording.ForDriveCopies(new PcFolder(Path.Combine(Pc, "Work"), false, 5, 0, 0)));

        var file = new DriveFile("/d/a/b/Will.docx", "a/b/Will.docx", 2048, Today);
        Assert.Equal("The drive has a newer version of \"Will.docx\" than this PC.", Wording.ForNewerOnDrive([file]));
        Assert.Equal("\"Will.docx\" (2 KB) wasn't found on this PC. It may have been deleted from here.", Wording.ForOnlyOnDrive([file]));
        Assert.Equal("2 files (4 KB) weren't found on this PC, for example in \"a > b\". They may have been deleted from here.", Wording.ForOnlyOnDrive([file, file]));
    }
}
