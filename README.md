# Quick Disk Manager

A fast, portable alternative to Windows **Disk Management** (`diskmgmt.msc`).

Disk Management waits on the Virtual Disk Service, which on some PCs takes a minute or more to start.
Quick Disk Manager uses the Windows Storage Management API instead (the same backend as the
PowerShell `Get-Disk` / `Get-Partition` / `Format-Volume` cmdlets), so it opens in a couple of seconds.

## Features

- Disk list with bus type, partition style, size, unallocated space, health and role
- Visual disk map, like Disk Management's, with a used-space bar per volume
- **Queued changes**: every action is previewed first and only runs when you click **Apply**,
  with **Undo last** and **Discard all**
- Change or remove drive letters, rename, format (NTFS, exFAT, FAT32, ReFS),
  shrink or extend, create and delete partitions, initialize new disks (GPT/MBR), take disks offline/online
- Light and dark mode that follow the Windows setting, including the title bar
- Safety rails: boot and EFI partitions can't be formatted or deleted, deleting needs a typed confirmation,
  dynamic disks and storage-pool disks are shown read-only, and partitions Windows can't read
  (Linux, LVM...) are clearly marked
- One small portable `.exe`, no install. Runs on Windows 10 and 11 (uses the built-in .NET Framework 4.8)

## Download

Get `QuickDiskManager.exe` from the [Releases](../../releases) page and run it.
It asks for administrator rights, which Windows requires for any disk change.

> Windows SmartScreen may warn about an unsigned app the first time. Click **More info → Run anyway**,
> or check the file against the `.sha256` published with the release.

## Notes

- Taking a disk offline or online happens immediately; everything else is queued.
- Operations run in the order listed. If one fails, the ones after it are skipped and nothing else is changed.
- Resizing can only grow a partition into unallocated space directly after it, same as Disk Management.
- Always keep backups before formatting, deleting or resizing partitions.

## Building

Requires the .NET SDK (6 or newer) on Windows:

```
dotnet build src/QuickDiskManager/QuickDiskManager.csproj -c Release
```

The exe is written to `src/QuickDiskManager/bin/Release/net48/QuickDiskManager.exe`.

## Branches

- `main` is stable: it always matches the latest release.
- `dev` is where work happens. Every push to `dev` builds a test exe (Actions tab → the run → Artifacts).
- When `dev` is ready, merge it into `main` and tag the release.

## Releasing

Push a version tag on `main` and GitHub Actions builds the exe and attaches it to a new release:

```
git tag v1.0.0
git push origin v1.0.0
```

Tags with a suffix such as `v1.1.0-beta` are published as pre-releases.
Every push to `main` or `dev` and every pull request also builds the exe as a downloadable workflow artifact.
