# SotF Mods Launcher

**A Minecraft-style launcher for Sons of the Forest.** Mods, modpacks, builds, servers and profiles all live in one
menu, which opens when you press **Play** in Steam, before the game appears.

- No separate mod manager, no copying files by hand.
- Every RedLoader mod keeps working: the launcher is built on [RedLoader](https://github.com/ToniMacaroni/RedLoader) 0.8.6.
- Your mods, settings and saves stay where they are.

[**⬇ Download the latest release**](https://github.com/ChoqueCastroLD/sotf-mods-launcher/releases/latest) ·
[Full feature list (and how each was tested)](FEATURES.md)

---

## Contents

- [What you get](#what-you-get)
- [Install](#install)
- [Coming from RedLoader or the Mods Manager](#coming-from-redloader-or-the-mods-manager)
- [Quick tour](#quick-tour)
- [Profiles](#profiles)
- [Servers and multiplayer](#servers-and-multiplayer)
- [For server owners and modpack makers](#for-server-owners-and-modpack-makers)
- [Updates and safety](#updates-and-safety)
- [Usage and crash reports](#usage-and-crash-reports)
- [FAQ and troubleshooting](#faq-and-troubleshooting)
- [Uninstall](#uninstall)
- [For developers](#for-developers)
- [Credits and license](#credits-and-license)

---

## What you get

| | |
|---|---|
| 🎮 **A title menu that looks like the game's** | CONTINUE, SINGLE PLAYER, MULTIPLAYER, OPTIONS, MODS, PROFILES, EXIT, drawn over the game's own title scene. |
| ⚡ **Instant CONTINUE** | While you browse the menu, your last save loads quietly in the background. When it is ready, CONTINUE starts in a fraction of a second. |
| 🧩 **Mods from sotf-mods.com** | Browse, install (dependencies included), update, turn on or off, change their settings. |
| 📦 **Modpacks and builds** | Install a modpack as its own profile in one click. Builds are installed with BuildShare. |
| 👤 **Profiles** | Separate mods, saves and settings per profile, like Minecraft installations. There is also a **Vanilla** profile with no mods at all. |
| 🌐 **Server browser** | Players' games and dedicated servers, with search, filters and favorites. Joining gets exactly the mods a server needs. |
| 📌 **One-click servers** | Pin a server to a profile and the title shows **PLAY ON <server>** first. |
| 🔄 **Self-updating and safe** | Updates download in the background and are checksum-verified. Your data is backed up first, and a bad update rolls itself back. |

---

## Install

You need Sons of the Forest on Steam, on Windows.

### With the installer (recommended)

1. Download **`SotF-Mods-Launcher-Setup.exe`** from the
   [latest release](https://github.com/ChoqueCastroLD/sotf-mods-launcher/releases/latest) and run it.
2. It finds the game by itself, on any drive and any Steam library (if not, press **Change** to choose its folder;
   it remembers it). It installs the **Visual C++ runtime** RedLoader needs when it is missing, then downloads the
   latest launcher (checksum verified) into the game folder. Optionally it excludes the game folder from Microsoft
   Defender, which makes the first start faster.
3. Press **Play**.

Run it again any time to repair or update the install. If you still use the old Mods Manager, its
**Install the launcher** button does the same.

### By hand

0. Install the [Visual C++ runtime (x64)](https://aka.ms/vs/17/release/vc_redist.x64.exe) if you don't have it.
1. Download `SotF-Mods-Launcher-<version>.zip` from the
   [latest release](https://github.com/ChoqueCastroLD/sotf-mods-launcher/releases/latest).
2. In Steam, right-click **Sons Of The Forest** › **Manage** › **Browse local files**.
   That opens the folder with `SonsOfTheForest.exe`.
3. Extract **everything** from the zip into that folder. If Windows asks, replace the existing files.
4. Press **Play** in Steam. The launcher opens.

> **The first start after installing takes a few minutes**, because RedLoader prepares the game once. Later starts
> are quick: the menu shows up in about a second.

The zip is RedLoader 0.8.6 with the launcher inside, so it works on a clean game and over an existing RedLoader
install.

---

## Coming from RedLoader or the Mods Manager

Nothing is moved or lost:

- Your current mods become the **Default** profile, exactly as they were. Mods you had disabled stay disabled.
- Your saves stay in Default, and the game's own save folder is used as before.
- A welcome card on the first start shows where everything went.
- The Mods Manager's other profiles become launcher profiles by themselves on the first start, with their mods.
  Profiles exported from it (`.sotfprofile`) can be imported in **PROFILES**.
- **Install with launcher** buttons on sotf-mods.com open the launcher on that mod, build or modpack, with its
  INSTALL button ready. Server links open that server with its JOIN button. If the game is not running, it starts.

Already on RedLoader 0.8.6? Replacing only `_Redloader/net6/RedLoader.dll` with the `RedLoader.dll` from the
release is enough. Keep a copy of the old file if you want to undo.

---

## Quick tour

### Title page
- **CONTINUE**: your last save in this profile. The panel at the bottom right shows the background preload (step,
  progress bar, "ready in N s"). Once it says ready, CONTINUE is instant.
- **SINGLE PLAYER / MULTIPLAYER**: load a save, start a new game, host, or open the server browser.
- **OPTIONS**: the game's settings (kept per profile). Most apply right away without a restart. The **LAUNCHER**
  tab has the launcher's own settings: background preload on or off, and a custom title logo and background.
- **MODS**: installed mods, browse, updates, builds and modpacks.
- **PROFILES**: switch, create, import, export and customize profiles.
- The **profile dropdown** at the top right switches profile from anywhere.

### Mods page
- **Installed**: switch mods on or off. **SETTINGS** opens a loaded mod's settings, the same ones it has in the
  game's pause menu.
- **Browse**: every mod on sotf-mods.com, newest first, with search. **INSTALL** also gets its dependencies.
- **Updates**: mods with a newer version. Updating keeps a mod on or off as it was.
- **Builds** and **Modpacks**: install with one click. A modpack becomes its own profile.

### When changes apply
The game runs hidden behind the menu. When you leave MODS or OPTIONS, or switch profile, after changing something
that needs it, the hidden game restarts by itself in about 5–9 seconds. A note says why ("Joyride turned off",
"switched to profile Vanilla"). You don't have to restart anything yourself.

### While you play
Quitting to the title from the game's pause menu brings the launcher back. **EXIT** closes everything at once.

---

## Profiles

A profile is a separate setup: its own mods (and mod versions), saves and game settings.

- **Default**: your normal mods.
- **Vanilla**: no mods load at all, the pure game.
- **Your own**: create as many as you like, for example "Hardcore", "Building" or "Friends' server".
- **Modpack and server profiles**: made for you when you install a modpack or join a modded server.

What you can do with them:

- **Export / Import** a profile as a `.sotfprofile` file to share a setup with friends.
- **Versions per profile**: if a server needs an older version of a mod, only that server's profile uses it. Your
  other profiles keep their versions, and switching back needs no download.
- **Saved games between profiles**: on a save's page you can
  - **MOVE** or **COPY** it to another profile;
  - **COPY TO HOST** to turn a single-player world into one you host for friends;
  - **COPY AS SINGLE PLAYER** to play a hosted world alone;
  - **DELETE** it, with **UNDO**: deleted saves are kept for 30 days.
- **Title menu** (PROFILES › TITLE MENU): hide CONTINUE, SINGLE PLAYER or MULTIPLAYER per profile. Presets:
  **Full menu**, **Single player only**, **Server only**.

---

## Servers and multiplayer

**MULTIPLAYER › JOIN A GAME** opens the server browser:

- **Tabs**: ALL, FEATURED, PLAYERS' GAMES, DEDICATED, FAVORITES, and DIRECT (join by `ip:port`).
- **Search** by server name or by player. **Filters**: language, game mode, friends only, not full.
- **FEATURED** servers come first, with a picture, title, description, players and the mods they use.
- **JOIN** installs exactly the mod versions the server runs into a profile for that server, then connects.
  **INSTALL MODPACK** gets the mods without joining.
- **♥ FAVORITE** keeps a server in FAVORITES, even while it is offline.
- **PIN TO PROFILE** puts **PLAY ON <server>** at the top of that profile's title page. Joining a server pins it to
  its own profile automatically.
- **Passwords** are asked once and remembered on this PC only (never exported). If one stops working, the launcher
  forgets it and asks again right on the title page.

If a join fails (wrong password, server full, other game version), you come back to the launcher with the reason.
The game's own server pages are never shown.

---

## For server owners and modpack makers

- **Get your server featured.** Install the **SotF Mods Launcher Server** mod on your dedicated server (find it on
  [sotf-mods.com](https://sotf-mods.com)). Your server then shows in every launcher's FEATURED tab with its
  picture, title, description and mod list, and players who join get the right mods automatically.
  Servers with `"LanOnly": true` in `dedicatedserver.cfg` are never listed.
- **One-button modpack for your community.** Make a profile with your mods, pin your server, choose the
  **Server only** title menu, and export it. Players import the file and see a single **PLAY ON <your server>**
  button.
- **Single-player modpack.** Choose the **Single player only** preset to hide MULTIPLAYER.

---

## Updates and safety

- **Check your download.** The official files are only the ones on this repository's
  [Releases](https://github.com/ChoqueCastroLD/sotf-mods-launcher/releases) page (sotf-mods.com's download button
  links there): `SotF-Mods-Launcher-Setup.exe`, `SotF-Mods-Launcher-<version>.zip` and `RedLoader.dll`. GitHub shows
  each file's SHA-256 next to it, and every release's notes list them too. In PowerShell,
  `Get-FileHash .\SotF-Mods-Launcher-Setup.exe` must print the same value. A file with another name or another hash
  is not from us: delete it.
- **Antivirus warnings.** The setup is not code-signed yet, it downloads the launcher and Microsoft's Visual C++
  runtime, and it can add the game folder to Microsoft Defender's exclusions, so a few heuristic scanners may flag it
  (seen: Bitdefender, and G Data, which includes Bitdefender's engine). The code is open source in this repository;
  if your file's SHA-256 matches the release's, it is ours.
- **The launcher updates itself.** A new release downloads in the background, is checked against GitHub's SHA-256
  checksum, and is used from the next start.
- **Before a new version first runs**, your profiles, favorites and launcher settings are backed up to
  `_Redloader/Profiles/Backups` (the last 5 are kept).
- **Automatic rollback.** If a new version fails to reach its menu twice, the previous one comes back by itself,
  and the failing version is not offered again.
- **Kept mod versions are copied in full first**, then moved into place, so a crash mid-copy never leaves a broken mod.

---

## Usage and crash reports

To fix what breaks and to see what is used, the launcher sends anonymous reports to sotf-mods.com. They are **on by
default**; turn them off in **OPTIONS › LAUNCHER › Send anonymous usage and crash reports** (anything waiting is then
deleted).

**What is sent**
- a random id made on your PC (it is not your Steam account, PC or name);
- the launcher and Windows versions and your language;
- which pages and buttons are used (only counts), and how long the menu and the game are used;
- your mods, their versions and whether they are on;
- short reasons when something fails (a join, an install, the launcher itself);
- after a crash or mod errors: a report with the errors and the end of the game's log.

The installer sends one anonymous request to sotf-mods.com after an install, so installs can be counted. It carries no id.

**What is never sent:** your Steam name or id, your Windows user or PC name, folder paths, IP or e-mail addresses
(they are removed from the logs first), profile, save or server names, and passwords.

**Error codes.** After a crash, the title shows a code such as `SML-7K3P-9QD2`. Click it to copy it, and give it when
you ask for help (Discord, a mod's page): it points at your report, so the mod's author can see what went wrong.

---

## FAQ and troubleshooting

**The first start takes very long.**
That is RedLoader preparing the game once, after installing it or after a game update. Let it finish.

**How do I play without mods?**
Switch to the **Vanilla** profile. No mod loads at all.

**Can I skip the launcher menu?**
Yes, any of these works:
- set `show_launcher = false` in `UserData/_Redloader.cfg`;
- add `--no-launcher` to the game's launch options in Steam;
- set the environment variable `REDLOADER_NO_LAUNCHER=1`.

Dedicated servers and `-batchmode` never show the menu.

**A mod I installed by hand doesn't show up.**
Put it in the `Mods` folder like with RedLoader. The launcher sees it on the next start.

**My friend hosts a dedicated server on the same network and I can't join it.**
Many routers don't let a PC reach its own public address from inside the network. Use **DIRECT** with the
server's local address (for example `192.168.1.20:8766`). A server on your own PC is found automatically.

**Where are things?**

| What | Where |
|---|---|
| Mods | `Mods` (switched-off mods go to `Mods-disabled`) |
| Profiles, kept mod versions, backups, deleted saves | `_Redloader/Profiles` |
| Logs | `_Redloader/Latest.log` (also **GAME LOG** and **ERRORS** on the title page after a problem) |

**Something went wrong.**
After a crash, the title page shows what happened, with buttons to open the errors and the game log. Please
[open an issue](https://github.com/ChoqueCastroLD/sotf-mods-launcher/issues) and attach `_Redloader/Latest.log`.

---

## Uninstall

- **Turn mods off completely:** delete `version.dll` and `doorstop_config.ini` from the game folder.
- **Remove everything:** also delete the `_Redloader` and `Mods` folders. This removes your profiles and their
  saves too, so back them up first if you want to keep them.

To get the plain RedLoader back instead, put the original RedLoader 0.8.6 `RedLoader.dll` into `_Redloader/net6`.

---

## For developers

```
dotnet build RedLoader/RedLoader.csproj -c Release
# optional: -p:DeployDir="<game>/_Redloader/net6" copies the dll there
```

- The output is `RedLoader/bin/Unity.IL2CPP/RedLoader.dll`.
- `package.ps1` builds the release files into `dist/`: the full zip with RedLoader 0.8.6, and the dll alone.
- Il2CppInterop is referenced as binaries from the RedLoader 0.8.6 release (`Libs/Il2CppInterop`), because the
  upstream submodule is not public.
- RedLoader's APIs are unchanged, so mods build against it exactly as before.

**How it works, in short**
- Doorstop starts RedLoader inside the game process before Unity creates its window.
- The launcher (`RedLoader/Launcher`) is a plain Win32 + GDI+ window, because the loader's CoreCLR has no WinForms.
- While the menu is up, the game starts hidden behind it. Your choice is carried out in the running game, which is
  how CONTINUE can be instant.
- Mods come from the [sotf-mods.com API](https://sotf-mods.com). Servers come from Steam and the sotf-mods.com
  server directory.
- No game art ships with the launcher. The title backdrop is rendered from the game's own title scene, and the
  logo comes from your Steam library cache.

---

## Credits and license

Built on [RedLoader](https://github.com/ToniMacaroni/RedLoader) by ToniMacaroni, which is based on BepInEx and
MelonLoader. Licensed under the LGPL-2.1, like RedLoader (see `LICENSE`). The original RedLoader README is in
`README.RedLoader.md`.

Sons of the Forest is a game by Endnight Games. This project is not affiliated with Endnight Games.
