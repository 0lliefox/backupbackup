using System.Diagnostics;
using BackupBackup.Core.Engine;
using BackupBackup.Core.Storage;

// Runs a real backup and kills its own process at a chosen step, as a crash or power cut would.
// Arguments: source folder, backup folder on the drive, step name, how many times to pass the step first.
var store = BackupStore.TryOpen(args[1])!;
var passes = int.Parse(args[3]);
var options = new EngineOptions
{
    SpaceToLeaveFree = 0,
    Checkpoint = step =>
    {
        if (step == args[2] && passes-- == 0)
        {
            Process.GetCurrentProcess().Kill();
            Thread.Sleep(Timeout.Infinite);
        }
    },
};
new BackupEngine(store, options).Run([new BackupSource("Documents", args[0])]);
