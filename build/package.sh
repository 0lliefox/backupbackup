#!/usr/bin/env bash
# Turns a published build into an installer and update files.
# Usage: build/package.sh <version> <published folder> <output folder> [extra vpk options]
set -euo pipefail

version=$1
published=$2
output=$3
shift 3

command=(dotnet vpk)
if [[ "${OSTYPE:-}" != msys* && "${OSTYPE:-}" != cygwin* ]]; then
  # Packages for Windows can be made on other systems too.
  command+=("[win]")
fi

"${command[@]}" pack \
  --packId BackupBackup \
  --packTitle "Backup Backup" \
  --packAuthors 0lliefox \
  --packVersion "$version" \
  --packDir "$published" \
  --mainExe BackupBackup.exe \
  --icon src/BackupBackup.App/Assets/app.ico \
  --outputDir "$output" \
  "$@"
