# lethaldupe

[![CI](https://github.com/joshuaallgaier2-cmd/lethaldupe/actions/workflows/ci.yml/badge.svg)](https://github.com/joshuaallgaier2-cmd/lethaldupe/actions/workflows/ci.yml)
[![Release](https://github.com/joshuaallgaier2-cmd/lethaldupe/actions/workflows/release.yml/badge.svg)](https://github.com/joshuaallgaier2-cmd/lethaldupe/actions/workflows/release.yml)
[![GitHub Release](https://img.shields.io/github/v/release/joshuaallgaier2-cmd/lethaldupe)](https://github.com/joshuaallgaier2-cmd/lethaldupe/releases)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/joshuaallgaier2-cmd/lethaldupe/blob/main/LICENSE)

lethaldupe is a cross-platform disk clone and imaging app for Windows, macOS, and Linux. The main window lists physical disks as horizontal partition maps (label, mount, filesystem, size, used space). From a disk you can clone it onto another disk, save an image, or restore an image, with a progress bar, speed, elapsed and remaining time, and a log.

It is a destructive tool. The destination disk is erased. Read this page before you point it at a drive.

Repository: https://github.com/joshuaallgaier2-cmd/lethaldupe

## Download

Published builds are attached to [GitHub Releases](https://github.com/joshuaallgaier2-cmd/lethaldupe/releases) when a `v*` tag is pushed. Download the latest build from that page. Each release has:

| File | Platform |
| --- | --- |
| `lethaldupe-<version>-win-x64.zip` | Windows 10/11, 64-bit. Contains `lethaldupe.exe`. |
| `lethaldupe-<version>-linux-x64.tar.gz` | Linux x64. Contains the `lethaldupe` binary. |
| `lethaldupe-<version>-osx-x64.tar.gz` and `.dmg` | macOS Intel. The archive and disk image contain `lethaldupe.app`. |
| `lethaldupe-<version>-osx-arm64.tar.gz` and `.dmg` | macOS Apple silicon. |
| `SHA256SUMS` | Checksums for the files above. |

Linux is a self-contained `.tar.gz`, not an AppImage. An AppImage would need extra native bundling around Avalonia and is not produced.

The binaries are self-contained. You do not install a separate .NET runtime.

## Run it

lethaldupe needs administrator rights. Without them it can often list disks, but it cannot open them for a clone.

- **Windows.** The executable requests elevation (UAC) through its application manifest. Approve the prompt. If you start it from a shell, use an elevated terminal.
- **Linux.** `sudo ./lethaldupe` or the in-app button, which tries `pkexec`. The system disk is detected from `/`, `/boot`, `/boot/efi`, and `/usr`, including device-mapper/LVM slaves.
- **macOS.** Open the app with administrator privileges, for example `sudo lethaldupe.app/Contents/MacOS/lethaldupe`. macOS disks are read with `diskutil` and opened at `/dev/rdiskN`.

Add `--sample` to open three in-memory disks and practice the wizard. Nothing in that mode opens a real device.

```bash
lethaldupe --sample
lethaldupe --self-test
lethaldupe --version
```

`--self-test` clones a synthetic NTFS volume in memory, checks that free clusters are not copied, checks that a refused clone does not write, and round-trips an image. It does not touch real disks.

Logs from a real operation are written under the user data directory (`%LOCALAPPDATA%\lethaldupe\logs` on Windows, `~/.local/share/lethaldupe/logs` on Linux and macOS).

## What a clone does

1. You pick a source disk and a destination disk.
2. You choose partitions. By default every partition is selected, including EFI and recovery, so a boot disk can stay bootable.
3. **Smart copy** (default) reads the NTFS `$Bitmap` and copies allocated clusters only. FAT, exFAT, ext4, APFS, and anything else are copied sector by sector. If the NTFS structures cannot be read, that partition falls back to a full copy and the log says so.
4. **Whole-disk copy** is offered only when the destination is exactly the same size. It copies every sector, including the partition table.
5. **Expand the last partition** grows the last selected partition up to the usable end of a larger destination. lethaldupe does not shrink a filesystem. If the destination cannot hold the selected partitions at their current sizes, the clone is refused.
6. For a partition clone, a new GPT or MBR is written on the destination. Partition contents are copied to the new offsets. When an NTFS volume grows and its existing bitmap already covers the new cluster count, the boot sector's total sector count is updated. Otherwise the partition entry is larger and the log tells you the filesystem still reports the old size.
7. **Verify** reads the destination back and compares it with the source.
8. You must check the erase box and type the destination id (`PhysicalDrive1`, `/dev/sdb`, `disk2`, …) before anything is written.

On Windows, a live NTFS volume is read through a Volume Shadow Copy when WMI can create one. If that fails, the read is live and you have to acknowledge that. Linux and macOS have no equivalent in this build; a live system clone is crash-consistent only, and the wizard says so.

Images use a `.ldimg` file: a 64-byte header (`LDUPEIMG`), partition records, an extent table, then the payload. Restore writes a new partition table and the stored extents. Free clusters omitted by a smart image are not wiped on the destination.

## Safety checks

These are enforced in the engine, not only in the window:

- Source and destination must be different disks.
- The destination must not be the running system or boot disk, and it must not host `/`, `/boot`, `/boot/efi`, `/usr`, `/System`, or the Windows system drive.
- Sector sizes must match (512, 1024, 2048, or 4096).
- The destination must be large enough for the selected partition data. There is no silent shrink.
- The typed confirmation must match the destination id, and the erase acknowledgement must be set.
- A live source requires an extra acknowledgement.
- Immediately before the first write, the destination is read again. If the model, serial, or size changed, the operation stops.
- Volumes on the destination are dismounted (Windows lock/dismount, `umount` on Linux, `diskutil unmountDisk` on macOS) before the write. If that fails, nothing is copied.

A cancelled or failed copy leaves the destination incomplete. Treat that disk as erased.

## Build

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```bash
dotnet test lethaldupe.slnx -c Release
dotnet run --project src/LethalDupe.App -- --sample
```

Publish a self-contained single file:

```bash
dotnet publish src/LethalDupe.App/LethalDupe.App.csproj \
  -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableWindowsTargeting=true \
  -o dist/win-x64
```

Use `linux-x64`, `osx-x64`, or `osx-arm64` the same way. `EnableWindowsTargeting` lets a Linux or macOS SDK produce the Windows executable. Pushing a tag such as `v1.0.0` runs `.github/workflows/release.yml`, which builds all four runtime identifiers and attaches the archives to a GitHub Release. `.github/workflows/ci.yml` builds and tests on Ubuntu, Windows, and macOS, and runs the Linux binary's `--self-test`.

## Layout

- `src/LethalDupe.Core` — models, partition layout math, GPT/MBR writers, NTFS smart copy, image format, clone engine. No OS calls.
- `src/LethalDupe.Platform` — Windows (`\\.\PhysicalDriveN` and IOCTLs), Linux (`lsblk`, sysfs, `/dev/sdX`, `/dev/nvme*`), macOS (`diskutil`, `/dev/rdiskN`).
- `src/LethalDupe.App` — Avalonia UI.
- `tests/LethalDupe.Tests` — unit tests that do not need real disks.

## Limitations

These were not exercised on physical hardware in CI. The automated tests use in-memory disks and captured `lsblk`, `diskutil`, and Windows IOCTL layouts.

- Smart copy is NTFS only. A volume whose `$MFT` / `$Bitmap` cannot be parsed is copied raw.
- Expanding a partition does not relocate the NTFS bitmap. If the bitmap is too small for the new size, the filesystem is not resized.
- Filesystems are not shrunk. A 1 TB partition does not clone onto a 200 GB disk just because most of it is empty.
- BitLocker and other full-disk encryption are not unlocked. A locked volume is copied as the ciphertext that is on the disk, which is what you want for a sector clone, and it will not boot until it is unlocked the usual way.
- Dynamic disks, Storage Spaces, RAID, and LVM logical volumes are not managed specially. The physical disk underneath can be cloned. System-disk detection follows Linux device-mapper slaves; other stacked layouts can be missed, which is why the typed confirmation and the second look at the destination exist.
- APFS is copied as a partition, not as files. macOS partition offsets come from `diskutil info` (`Partition Offset`). If a future diskutil build stops printing that line, offsets fall back to packing partitions in order and the clone would be wrong.
- Windows sector size comes from `IOCTL_DISK_GET_DRIVE_GEOMETRY`. If that call fails, 512 bytes is assumed.
- Volume Shadow Copy is best-effort PowerShell/WMI. It is per volume, not a full-disk snapshot. Linux and macOS do not take a snapshot.
- Free space on the destination is not wiped. A smart copy leaves whatever was previously in unallocated clusters.
- Same-size whole-disk copy does not move a GPT backup header onto a larger disk. Use partition copy and expand for that.
- The macOS `.dmg` is a disk image of a minimal `.app` bundle, not a signed or notarized app. Gatekeeper will warn.
- There is no file-level restore, incremental image, or rescue media builder.

## License

MIT. See [LICENSE](LICENSE).
