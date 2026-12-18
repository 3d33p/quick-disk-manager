# Quick Disk Manager

A fast, portable alternative to Windows **Disk Management** (`diskmgmt.msc`).

[![Latest release](https://img.shields.io/github/v/release/3d33p/quick-disk-manager)](https://github.com/3d33p/quick-disk-manager/releases/latest)
[![Build](https://github.com/3d33p/quick-disk-manager/actions/workflows/build.yml/badge.svg)](https://github.com/3d33p/quick-disk-manager/actions/workflows/build.yml)
[![License: GPL v3](https://img.shields.io/badge/license-GPLv3-blue.svg)](LICENSE)

## Why

On some PCs Disk Management sits on **"Connecting to Virtual Disk Service..."** for a minute or more every
time it opens. Quick Disk Manager doesn't use that service. It talks to the Windows Storage Management API
instead (the same backend as the PowerShell `Get-Disk` / `Get-Partition` / `Format-Volume` cmdlets),
so it opens in a couple of seconds.

## Features

- **Disk overview**: model, bus (NVMe, SATA, USB...), partition style, size, unallocated space, health and role
- **Visual disk map** like Disk Management's, with a used-space bar on every volume
- **Queued changes**: every action is previewed first and only runs when you click **Apply**.
  Changed partitions are outlined on the map, and you can **Undo last** or **Discard all** at any time
- **Partition tools**: change or remove drive letters, rename, format (NTFS, exFAT, FAT32, ReFS),
  shrink or extend with a live preview of the space left, create and delete partitions,
  initialize new disks (GPT or MBR), take disks offline or online
- **Clean disk**: remove every partition in one step (also clears dynamic disks and leftovers from other
  operating systems), then optionally initialize it again as GPT or MBR
- **Convert MBR ↔ GPT** on empty disks, and **Eject** for USB drives and memory cards
- **Check & optimize**: a read-only error scan (like `chkdsk /scan`), and TRIM for SSDs or defragmentation for
  hard disks, running in the background
- **Details & health**: model, serial number, firmware, sector size and disk ID, plus the drive's own health
  counters (temperature, wear, power-on hours, read/write errors)
- **Stays up to date**: the list refreshes by itself when you plug in, remove or mount a drive, and a small link
  in the header tells you when a newer version is released
- **Light and dark mode** that follow your Windows setting, title bar included
- **Safety rails**: boot and EFI partitions can't be formatted or deleted, destructive changes are shown in red
  and confirmed before they run, dynamic disks and storage-pool disks are read-only, and partitions Windows
  can't read (Linux, LVM...) are clearly marked
- **Portable**: one small `.exe`, nothing to install. Works on Windows 10 and 11 using the built-in .NET Framework 4.8

## Download

Grab `QuickDiskManager.exe` from the [latest release](https://github.com/3d33p/quick-disk-manager/releases/latest)
and run it from anywhere. It asks for administrator rights once when it starts, which Windows requires
for disk changes and health data.

> The exe isn't code-signed, so Windows SmartScreen may show **"Windows protected your PC"** the first time.
> Click **More info → Run anyway**. You can check the download against the `.sha256` file published with each release:
> `Get-FileHash .\QuickDiskManager.exe -Algorithm SHA256`

## How to use

1. Pick a disk at the top. Its partitions appear on the map and in the list below.
2. Select a partition (or unallocated space) and choose an action: **Change letter**, **Format**, **New partition**...
3. Each action is added to **Pending changes** on the right and shown in the preview. Nothing has changed yet.
4. Click **Apply changes**, check the list and confirm.
   The changes run in order and the disk list refreshes when they're done.

Good to know:

- **Take offline / Bring online** happens immediately instead of being queued.
- If a change fails, the ones after it are skipped and you're told exactly what was and wasn't done.
- Partitions can only grow into unallocated space directly after them, same as Disk Management.
- Right-click a partition (in the list or on the map) or a disk for its actions.
- Double-click a partition to open it in File Explorer; double-click a disk for its details.
- Because it runs as administrator, Windows doesn't pass key presses to hotkeys of normal apps
  (Print Screen tools, Discord keybinds...) while Quick Disk Manager is the active window.

Keyboard shortcuts:

| Key | Action |
|---|---|
| Enter | Open the partition in File Explorer |
| F2 | Rename |
| Del | Delete partition |
| Ctrl+N | New partition |
| Ctrl+I | Disk details & health |
| Ctrl+Z | Undo last change |
| Ctrl+S or Ctrl+Enter | Apply changes |
| F5 | Refresh |
- Formatting and deleting erase data. Keep backups.

## Privacy

The only network request is one call to the GitHub API at startup to check for a newer release
(`api.github.com/repos/3d33p/quick-disk-manager/releases/latest`). Nothing about your disks is sent anywhere.

## Building

Requires the .NET SDK (6 or newer) on Windows:

```
dotnet build src/QuickDiskManager/QuickDiskManager.csproj -c Release
```

The exe is written to `src/QuickDiskManager/bin/Release/net48/QuickDiskManager.exe`.

## Contributing

- `main` is stable and always matches the latest release.
- `dev` is where work happens. Every push to `dev` builds a test exe (Actions tab → the run → Artifacts).
- Pull requests go to `dev`. When `dev` is ready, it's merged into `main` and tagged.

Bug reports and ideas are welcome in [Issues](https://github.com/3d33p/quick-disk-manager/issues).

## Releasing

Push a version tag on `main` and GitHub Actions builds the exe and publishes the release:

```
git tag v1.1.0
git push origin v1.1.0
```

Tags with a suffix such as `v1.1.0-beta` are published as pre-releases.

## License

Quick Disk Manager is free software, released under the [GNU General Public License v3.0](LICENSE).
You can use, study, share and modify it; if you distribute a modified version, it must stay under the GPL
with its source code available.
