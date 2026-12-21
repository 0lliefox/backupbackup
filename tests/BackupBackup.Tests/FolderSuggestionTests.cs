using BackupBackup.Core.Programs;

namespace BackupBackup.Tests;

public sealed class FolderSuggestionTests : IDisposable
{
    private readonly string _profile = Path.Combine(Path.GetTempPath(), "backup-backup-tests", Guid.NewGuid().ToString("N"));

    public FolderSuggestionTests() => Directory.CreateDirectory(_profile);

    public void Dispose() => Directory.Delete(_profile, true);

    private string In(string path) => Path.Combine(_profile, path);

    private void Fill(string folder, string extension, int count)
    {
        Directory.CreateDirectory(In(folder));
        for (var n = 0; n < count; n++)
        {
            File.WriteAllBytes(In(Path.Combine(folder, $"{n}{extension}")), new byte[10]);
        }
    }

    private List<string> Find(params string[] chosen) =>
        FolderSuggestions.Find([_profile], chosen.Select(In).ToList()).Select(f => Path.GetRelativePath(_profile, f.Path).Replace('\\', '/')).ToList();

    [Fact]
    public void Suggests_folders_with_personal_files_most_first()
    {
        Fill("Documents", ".docx", 20);
        Fill("Recipes", ".docx", 6);
        Fill("Scans/2024", ".pdf", 9);

        Assert.Equal(["Scans", "Recipes"], Find("Documents"));
        Assert.Equal(["Scans"], Find("Documents", "Recipes"));
    }

    [Fact]
    public void Leaves_out_program_folders_and_nearly_empty_ones()
    {
        Fill("AppData/Local/Thing", ".jpg", 50);
        Fill(".cache", ".png", 50);
        Fill("SteamLibrary/Game", ".wav", 50);
        Fill("Few", ".docx", 4);
        Fill("Tool", ".dll", 200);
        Fill("Tool", ".txt", 10);

        Assert.Empty(Find());
    }

    [Fact]
    public void Looks_beside_a_chosen_folder_that_is_inside_another()
    {
        Fill("OneDrive/Documents", ".docx", 10);
        Fill("OneDrive/Family", ".jpg", 10);

        Assert.Equal(["OneDrive/Family"], Find("OneDrive/Documents"));
    }
}
