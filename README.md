# SotF Mods Launcher

A fork of [RedLoader](https://github.com/ToniMacaroni/RedLoader) (the Sons of the Forest mod loader) that adds a
**title menu that feels like the game's own**, shown before the game starts:

- **PLAY**: loads your mods exactly like RedLoader does. The same screen turns into the loading screen,
  then the game takes over.
- **PLAY VANILLA**: the loader steps aside before loading anything, so the game runs completely unmodded.
- **MODS**: turn mods on or off. Disabled mods move to `Mods-disabled` next to `Mods`.
- **QUIT**

It is a drop-in replacement for RedLoader 0.8.6: the same files, the same `Mods` folder and the same SDK, so every
RedLoader mod keeps working. It is still started by Doorstop, so pressing **Play in Steam** opens the launcher.

> Only `RedLoader.dll` changes. Once installed, the launcher keeps itself up to date from this repository's releases.

## Install

1. Download `SotF-Mods-Launcher-<version>.zip` from the [latest release](https://github.com/ChoqueCastroLD/sotf-mods-launcher/releases/latest).
2. In Steam: Sons Of The Forest › Manage › Browse local files, and extract everything in the zip into that folder
   (next to `SonsOfTheForest.exe`). It is RedLoader 0.8.6 with the launcher in it, so it also works over an
   existing RedLoader install: mods, settings and saves stay.
3. Start the game from Steam. The very first start with RedLoader takes a few minutes while it prepares the game.

Already on RedLoader 0.8.6? Replacing `_Redloader/net6/RedLoader.dll` with the `RedLoader.dll` from the release is
enough (keep a backup to undo).

The launcher updates itself: a newer release is downloaded in the background, checked against the release's
SHA-256 checksum, and used from the next start. The previous version is kept until that start works.

To uninstall, delete `version.dll` and `doorstop_config.ini` from the game folder (or `_Redloader` and `Mods` too).

To skip the menu, use any of these:
- set `show_launcher = false` in `UserData/_Redloader.cfg`
- start the game with `--no-launcher`
- set the environment variable `REDLOADER_NO_LAUNCHER=1`

Dedicated servers and `-batchmode` never show the menu.

## Build

```
dotnet build RedLoader/RedLoader.csproj -c Release
# optional: -p:DeployDir="<game>/_Redloader/net6" copies the dll there
```

The output is `RedLoader/bin/Unity.IL2CPP/RedLoader.dll`. `package.ps1` builds it and makes the release files in
`dist/` (the full zip with RedLoader 0.8.6, and the dll alone). Il2CppInterop is referenced as binaries from the
RedLoader 0.8.6 release (`Libs/Il2CppInterop`), because the upstream submodule is not public.

## How it works

- Doorstop calls RedLoader inside the game process before Unity creates its window.
- `Preloader.Run` shows `Launcher/LauncherWindow.cs` and blocks until the player chooses. The window uses plain
  Win32 and GDI+, because the loader's CoreCLR has no WinForms.
- **PLAY** keeps the window as the loading screen. RedLoader's status splash is redirected to it, and it closes on
  `OnApplicationLateStart`.
- **PLAY VANILLA** returns from `Preloader.Run` before Il2CppInterop, Harmony or any mod is touched.
- The background art and logo come from the player's own Steam library cache, so none of the game's art ships
  with the launcher.

## Credits and license

Built on [RedLoader](https://github.com/ToniMacaroni/RedLoader) by ToniMacaroni, which is based on
BepInEx and MelonLoader. Licensed under the LGPL-2.1, like RedLoader (see `LICENSE`). The original README is
in `README.RedLoader.md`.
