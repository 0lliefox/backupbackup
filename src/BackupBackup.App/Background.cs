namespace BackupBackup.App;

internal static class Background
{
    /// <summary>
    /// Lets work carry on without waiting for it. Unlike discarding the task, an error still reaches
    /// the app's error handler, so it's shown and reported rather than lost.
    /// </summary>
    public static async void Forget(this Task task) => await task;

    /// <summary>
    /// Runs something whenever a box is ticked or unticked. The Click event isn't enough,
    /// because it doesn't happen when a screen reader changes the box.
    /// </summary>
    public static void WhenToggled(this System.Windows.Controls.Primitives.ToggleButton box, Action<bool> action)
    {
        box.Checked += (_, _) => action(true);
        box.Unchecked += (_, _) => action(false);
    }
}
