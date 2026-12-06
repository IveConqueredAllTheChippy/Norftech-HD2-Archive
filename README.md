# BuildArchiver

Keeps every build of a Steam game in one deduplicating archive, so that any old
version can be read or restored later. It signs in with **your own Steam account**
and downloads straight from Steam's content servers, fetching **only the pieces the
archive does not have yet**.

Defaults are set up for Helldivers 2 (app 553850, data depots 553853 and 553854),
but app, depots and branches can be changed.

> You need to own the game. BuildArchiver uses the same Steam requests as Steam's own
> download tools; it does not bypass anything and works only for content your account
> is entitled to. Keep your archive to yourself: game data and Steam manifests are not
> yours to share.

## Why

The usual way to archive many builds is to download each one with DepotDownloader into
a working folder and copy the new pieces out. DepotDownloader rewrites every changed
file in full, so in games with large bundle files each patch rewrites most of the
install, and archiving a long history takes days. BuildArchiver skips the working folder:
it reads each build's manifest, looks up which chunks the archive lacks, and downloads
just those into the archive. One sign-in covers the whole run.

## What you need

- Windows 10 or 11 (64-bit). The command-line version also runs on Linux and macOS.
- A Steam account that owns the game. Steam Guard is supported (app code, e-mail code or
  approval in the mobile app).
- Disk space for the archive. For Helldivers 2, from launch to late 2026, it is about
  225 GB on disk.
- A list of past builds. Steam only reveals the build that is live *now*, not the history.
  The history comes from [TimediversV2](https://github.com/leem919/timedivers-manager-v2)
  by leem919, which records past builds from SteamDB into `manifests\<appid>.json`.
  BuildArchiver reads that file. Keep TimediversV2 around for refreshing the list when you
  missed patches.

## Using the window (BuildArchiver.exe)

1. **Archive folder**: an empty folder for a new archive, or an existing archive to extend.
2. **Build list to import**: the first time, pick TimediversV2's `manifests\553850.json`.
   The archive keeps its own copy (`builds.json`), so later runs do not need it.
3. **Steam account** and **Password**. The password is only needed the first time. After a
   successful sign-in, Windows keeps an encrypted sign-in token for your Windows user
   (`%LocalAppData%\BuildArchiver`). The password itself is never stored.
4. **Show builds** lists every build and whether it is archived.
5. **Check for new builds** signs in and adds the build that is live on Steam now, if it
   is new. Patch titles are looked up in the game's Steam news when one fits.
6. **Archive missing builds** checks for new builds, then archives every build the archive
   does not have, oldest first. **Stop** at any time; what is stored is kept, and the next
   start continues where it stopped.
7. **Self-test**, for an existing archive: downloads the newest archived build's manifests
   and 50 random chunks into a temporary folder and checks they are identical to the
   archive. Nothing in the archive changes.

## Command line (BuildArchiver.Cli.exe)

    BuildArchiver.Cli builds   --store D:\archive --import C:\...\manifests\553850.json
    BuildArchiver.Cli selftest --store D:\archive --user STEAMNAME
    BuildArchiver.Cli check    --store D:\archive --user STEAMNAME
    BuildArchiver.Cli archive  --store D:\archive --user STEAMNAME [--max-downloads 16] [--stop-after N]
    BuildArchiver.Cli verify   --store D:\archive [--build 2024-02-08] [--deep]

Run `BuildArchiver.Cli help` for all options.

## Archive layout

    builds.json                          the build list (TimediversV2 format)
    chunks/<sha[:2]>/<sha>.z | .raw      every distinct chunk once; zlib, or raw when that is not smaller
    manifests/<depot>_<manifest>.manifest   Steam manifests with file names decrypted
    index/<date>[_<hh-mm-ss>]_<branch>.json.gz   one index per build
    state.json, plan.json, walk.log      progress and log

Chunks are named by the SHA-1 of their uncompressed contents, which is checked when they
are stored. Each index is a JSON object with `date`, `branch`, `title`, `pairs` (depot and
manifest ids) and `files`. Each file has `name`, `size`, `flags`, `sha` (SHA-1 of the whole
file) and `chunks`, a list of `[chunk sha, offset, length]` in file order. Only files under
`data/` are archived. A build is restored by concatenating its chunks in order.

Which builds are archived: every main-branch build, except that where the `prod_slim`
branch has a build on the same date, that one is taken instead. The two pre-launch builds
(2024-02-06 and 2024-02-07) are left out because Steam refuses them.

## Building from source

Needs the .NET 8 SDK.

    dotnet test
    dotnet publish src/BuildArchiver.Gui -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
    dotnet publish src/BuildArchiver.Cli -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true

Two tests compare against a real archive and only run when `BA_FIXTURES` points to a
folder with copies of such an archive's `manifests/`, `index/`, `plan.json` and the
TimediversV2 list. Never commit those files.

## Credits

- Made by [IveConqueredAllTheChippy](https://github.com/IveConqueredAllTheChippy).
- [SteamKit2](https://github.com/SteamRE/SteamKit) (SteamRE) does all the talking to Steam.
- [DepotDownloader](https://github.com/SteamRE/DepotDownloader) (SteamRE) showed the way;
  no code is taken from it.
- [TimediversV2](https://github.com/leem919/timedivers-manager-v2) (leem919) provides the
  history of builds. If you use its SteamDB features, mind SteamDB's rules on automated access.

## Licence

Copyright (C) 2026 IveConqueredAllTheChippy

BuildArchiver is free software: you can redistribute it and/or modify it under the
terms of the GNU General Public License as published by the Free Software Foundation,
either version 3 of the License, or (at your option) any later version. In short: if
you share a changed version, or a program built on this code, you have to share its
source under the same licence. See LICENSE for the full text and
THIRD-PARTY-NOTICES.md for the libraries it uses.

Not affiliated with Valve, SteamDB or the game's developers.
