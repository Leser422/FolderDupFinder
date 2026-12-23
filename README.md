# FolderDupFinder

[![Release](https://img.shields.io/github/v/release/Leser422/FolderDupFinder)](https://github.com/Leser422/FolderDupFinder/releases/latest)
[![License](https://img.shields.io/github/license/Leser422/FolderDupFinder)](LICENSE)
![Platform](https://img.shields.io/badge/platform-Windows-0078D4)

**English** | [简体中文](README.zh-CN.md)

FolderDupFinder is a portable Windows utility that finds duplicate files between two folders by comparing their content, regardless of file name or location.

![FolderDupFinder screenshot](docs/screenshot.png)

## Features

- Content-based matching with SHA-256
- Overview of files only in A, only in B, and in both
- Bulk selection: keep one folder's copies, or the shortest name, oldest or newest file in each group
- Send duplicates to the Recycle Bin, or move them elsewhere with the folder structure preserved
- Empty folder cleanup
- Duplicate search within a single folder
- Disk access tuned for SSDs and hard drives
- CSV export
- English and Chinese interface

## Installation

Download `FolderDupFinder.exe` from the [latest release](https://github.com/Leser422/FolderDupFinder/releases/latest) and run it. No installation is required.

**Requirements:** Windows 10 or 11, .NET Framework 4.8

## Usage

1. Choose folder A and folder B, or drag both into the window. Leave B empty to search a single folder.
2. Click **Compare**.
3. Check the files to remove. The buttons above the list check files in bulk.
4. Click **Delete checked files…** or **Move…**, then confirm.

The button in the upper-right corner switches the interface language.

## How it works

Files are grouped by size first, and files with a unique size are never read. Larger candidates are then compared by samples, which rules out most mismatches early. The remaining files are read in full and matched by SHA-256 hash.

## Safety

- At least one file in each group is always kept.
- Files that changed after the comparison are skipped.
- Files are deleted to the Recycle Bin. Where there is none, permanent deletion requires separate confirmation.
- Hard links are not reported as duplicates. Symbolic links and junctions are not followed.

## Building

```
build.cmd
```

The script uses the C# compiler included with .NET Framework. Visual Studio is not required.

## Credits

- Idea and feature design: [Leser422](https://github.com/Leser422)
- Code: Claude Opus 5.6

## License

[MIT](LICENSE)
