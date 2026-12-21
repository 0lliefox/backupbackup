using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using BackupBackup.App.Windows;
using BackupBackup.Core;
using BackupBackup.Core.Engine;
using BackupBackup.Core.Programs;
using BackupBackup.Core.Settings;

namespace BackupBackup.App.Views;

/// <summary>The programs found on this PC, each with a tick and a plain description of what would be saved.</summary>
internal sealed class ProgramList : StackPanel
{
    private readonly HashSet<string> _off;
    private readonly HashSet<string> _on;

    public ProgramList(IReadOnlyList<FoundProgram> found, AppSettings settings)
    {
        _off = [.. settings.ProgramsOff];
        _on = [.. settings.ProgramsOn];
        foreach (var program in found)
        {
            var words = new StackPanel { Margin = new Thickness(0, 4, 0, 4) };
            words.Children.Add(new TextBlock { Text = program.Program.Name, FontSize = 17 });
            var what = new TextBlock { Text = program.Program.What, FontSize = 16, TextWrapping = TextWrapping.Wrap };
            words.Children.Add(what);
            var box = new CheckBox { Content = words, IsChecked = settings.Includes(program.Program), Margin = new Thickness(0, 2, 0, 2) };
            AutomationProperties.SetName(box, $"{program.Program.Name}. {program.Program.What}");
            box.Click += (_, _) => Toggle(program.Program, box.IsChecked == true);
            Children.Add(box);
            if (!program.Program.OnByDefault)
            {
                ShowSizeAsync(program, what).Forget();
            }
        }
    }

    public event Action? Changed;

    public AppSettings ApplyTo(AppSettings settings) => settings with { ProgramsOff = _off.ToList(), ProgramsOn = _on.ToList() };

    /// <summary>Looks for programs away from the UI, because it reads folders.</summary>
    public static Task<IReadOnlyList<FoundProgram>> FindAsync(IReadOnlyList<ChosenFolder> folders)
    {
        var paths = folders.Select(Computer.PathOf).ToList();
        return Task.Run(() => ProgramCatalog.Find(Computer.FindPlace, paths));
    }

    private static async Task ShowSizeAsync(FoundProgram program, TextBlock what)
    {
        var size = await Task.Run(() => Scanner.Scan(program.Sources, CancellationToken.None).Files.Sum(f => f.Size));
        what.Text = $"{program.Program.What}. Uses {Wording.Size(size)}, so tick this only if there's room.";
    }

    private void Toggle(KnownProgram program, bool ticked)
    {
        if (program.OnByDefault)
        {
            _ = ticked ? _off.Remove(program.Id) : _off.Add(program.Id);
        }
        else
        {
            _ = ticked ? _on.Add(program.Id) : _on.Remove(program.Id);
        }

        Changed?.Invoke();
    }
}
