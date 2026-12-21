using System.Runtime.InteropServices;

namespace BackupBackup.App.Windows;

/// <summary>Sorts names the way File Explorer does, so "Letter 2" comes before "Letter 10".</summary>
internal sealed class ExplorerOrder : IComparer<string>
{
    public static ExplorerOrder Instance { get; } = new();

    public int Compare(string? x, string? y) => StrCmpLogicalW(x ?? "", y ?? "");

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int StrCmpLogicalW(string x, string y);
}
