<img src="src/BackupBackup.App/Assets/logo.svg" width="96" alt="">

# Backup Backup

A Windows app that keeps a copy of your important folders on an external drive. Plug the drive in, press one button, and unplug it when the window turns green.

## Download

Get `BackupBackup-win-Setup.exe` from the [latest release](https://github.com/0lliefox/backup-backup/releases/latest) and open it. It installs for you only and doesn't need an administrator.

The app isn't signed yet, so Windows may show "Windows protected your PC". Choose **More info**, then **Run anyway**. PCs with Smart App Control turned on may block it completely.

It needs 64-bit Windows 11. It may also run on Windows 10, but that hasn't been tested.

## What it does

- Copies only new and changed files.
- Keeps the last five versions of a file when it changes.
- Never deletes a backed-up file because it was deleted from the PC.
- Carries on where it left off if the drive is unplugged, the PC is turned off, or the app crashes.
- Finds files that some programs keep out of sight, such as Lightroom catalogues, Outlook email and browser bookmarks. It never copies saved passwords or sign-ins.
- Gets back single files, or everything at once on a new PC, without replacing anything already there.
- Can protect the backup with a password.
- Updates itself from this repository.

## Where your files go

```
Backup Backup\
  MY-PC (Sam)\
    Files\            the newest copy of everything
    Older versions\   earlier versions, with the date they were replaced
```

Without a password these are ordinary files that open on any computer, with or without this app. With a password, each file's contents are encrypted and need the app to open. File names can still be seen.

## Messages to a helper

Someone who looks after the PC can be told when a backup fails, or when there hasn't been one for 30 days. This uses [ntfy](https://ntfy.sh) and is off unless a support code is entered.

Anyone who knows the code can read the messages, so they only contain the kind of problem, where in the app it happened, how many files were affected, and version numbers. They never contain file names, folder names or user names.

## Building it

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download). The app only runs on Windows, but it builds on macOS and Linux too, and so do most of the tests.

```bash
dotnet build
dotnet test
```

| Folder | What's in it |
|---|---|
| `src/BackupBackup.Core` | The backup engine, recovery, encryption and wording. No Windows code. |
| `src/BackupBackup.App` | The screens, drive detection and updates. |
| `tests` | Tests, including ones that kill the app at each step of saving a file. |

To support another program, add an entry to [`ProgramCatalog.cs`](src/BackupBackup.Core/Programs/ProgramCatalog.cs).

## Releasing

Every push is built and tested. To release, tag a commit on `main`:

```bash
git tag v1.2.3
git push origin v1.2.3
```

GitHub Actions tests it, builds the installer and publishes the release. Installed copies check once a day and update themselves when they aren't busy. To undo a bad release, publish a higher version.

To sign releases, add a [signing option](https://docs.velopack.io/packaging/signing) to `build/package.sh`.

## Licence

[MIT](LICENSE). The [Figtree](https://github.com/erikdkennedy/figtree) typeface is under the [SIL Open Font License](src/BackupBackup.App/Assets/Fonts/OFL.txt).
