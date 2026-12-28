<img src="src/BackupBackup.App/Assets/logo.svg" width="80" alt="">

# Backup Backup

Back up your important folders to an external drive. Plug it in, press one button, and unplug it when the window turns green.

![Ready, saving, unplugged too soon, and finished](docs/screens.png)

## Install

1. Download `BackupBackup-win-Setup.exe` from the [latest release](https://github.com/0lliefox/backupbackup/releases/latest).
2. Open it. If Windows says it protected your PC, choose **More info**, then **Run anyway**. The app isn't signed yet.
3. Plug in your drive and follow the steps.

Needs 64-bit Windows 10 or 11. The app updates itself.

## What it does

- Copies only new and changed files, and keeps the last five versions of each.
- Never deletes a backed-up file because you deleted the original.
- Carries on where it left off after a crash or an unplugged drive.
- Eases off while you're using the PC, with a full speed button for when you'd rather it finished sooner.
- Includes files that programs hide away, such as Lightroom catalogues, Outlook email and browser bookmarks. Never saved passwords.
- Gets back one file, or everything on a new PC, without replacing what's there.
- Reads the whole backup back once a month, and saves again anything the drive has damaged.
- Moves to a new or bigger drive from Settings, keeping the same password.
- Points out folders with your files in that aren't being backed up, including ones the drive already has copies of.
- Shows how things stand with an icon by the clock, and reminds you as often as you choose: sooner after lots of new photos or documents, later if nothing has changed.

Your files are kept as ordinary files in a `Backup Backup` folder on the drive. You can add a password, which encrypts their contents but not their names.

It can also send [ntfy](https://ntfy.sh) alerts to a helper's phone, set up by scanning a QR code, when a backup fails or is a month overdue. This is off by default, and alerts never include file names.

## Development

Needs the [.NET 10 SDK](https://dotnet.microsoft.com/download). It builds on Windows, macOS and Linux, and runs on Windows.

```bash
dotnet build
dotnet test
```

To release, tag a commit on `main`. GitHub Actions tests it, builds the installer and publishes it.

```bash
git tag v1.2.3 && git push origin v1.2.3
```

## Licence

[MIT](LICENSE). Uses the [Figtree](https://github.com/erikdkennedy/figtree) typeface, under the [SIL Open Font License](src/BackupBackup.App/Assets/Fonts/OFL.txt). Other parts are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
