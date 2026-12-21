using System.Media;

namespace BackupBackup.App.Windows;

/// <summary>Windows' own sounds, so they're familiar and follow the PC's volume and sound settings.</summary>
internal static class Sounds
{
    /// <summary>Something finished, and it's fine to come back to the PC.</summary>
    public static void Done() => SystemSounds.Asterisk.Play();

    /// <summary>Something needs the person's attention.</summary>
    public static void NeedsAttention() => SystemSounds.Exclamation.Play();
}
