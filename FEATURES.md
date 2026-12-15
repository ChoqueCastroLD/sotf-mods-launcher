# Features and how each was checked

The launcher replaces the separate mod manager. It is modelled on Minecraft launchers: mods, modpacks, builds and profiles all live in one menu, and the step from the launcher into the game is kept smooth. Every row was tested on the real game (Steam, Windows 11) on 1.4.1–1.4.3. Times are measured from the log, not estimated.

## Start and play

| Feature | Status | Measured |
|---|---|---|
| Menu opens before Unity; the game starts hidden behind it | ✅ | No black window, no taskbar entry, focus not taken |
| CONTINUE save preloaded behind the menu and frozen (time scale 0, sound paused) | ✅ | In the world at 49–62 s after the process starts |
| CONTINUE once the preload is ready | ✅ | Instant: the frozen game just goes on |
| CONTINUE pressed early | ✅ | Launcher loading screen with a progress bar and "ready in N s"; the game stays hidden until the world is ready |
| Another save while the preload is in the world | ✅ | Back to the title in 5.4 s, in the world at 43.9 s; the loading screen is drawn correctly (clip fix in 1.4.1) |
| New game (single player and hosting) | ✅ | Launcher loading screen "New game · Normal"; in the world at 33.9 s (tested from the Vanilla profile) |
| Multiplayer: host | ✅ | |
| Multiplayer: join | ✅ | From the frozen preload: back to the title and the game's server list in 14.5 s (two game copies running). Joined a second copy hosting on the same PC: in the world 50 s after connecting, 2 players, mods sent their data |
| QUIT | ✅ | Process ended at once, so Steam can start the game again right away |
| Faster world loads without the Optifine mod: vsync and the fps cap are off while loading, the game's pacing is restored after | ✅ | Vanilla new game: game scene at 30.1–30.5 s against 33.1–33.9 s on 1.4.2. With Optifine loaded it is left to Optifine |
| Launcher smoothness | ✅ | Median frame 4.2 ms, p95 7.6 ms |

## Mods

| Feature | Status | Measured |
|---|---|---|
| Installed: switch on/off, per profile | ✅ | |
| Browse sotf-mods and install (dependencies included) | ✅ | ItemCarryAmount installed and loaded after the apply restart (8.3 s) |
| Updates tab | ✅ | An older mod showed up as 1.0.0 → 1.1.0; UPDATE installed 1.1.0 and the mod stayed off |
| Remove a mod (asks twice) | ✅ | |
| Builds: install | ✅ | MountianHouse installed with BuildShare; REMOVE took the build file too |
| Modpacks: install as a new profile | ✅ | The pack's 4 mods plus the 2 installed in that profile loaded, nothing else |
| Deleting a modpack profile removes the mods it brought, unless another profile uses them | ✅ | The 4 pack mods were removed; mods installed separately stayed |
| Switching a mod on/off keeps its whole folder together | ✅ | Fixed in 1.4.2: a folder a closing game had made again is merged into |

## Profiles

| Feature | Status |
|---|---|
| Dropdown: switch, favourites and the last 3 used | ✅ |
| VANILLA profile (no mods): switch in 5.9 s, 0 plugins load | ✅ |
| Export / import (.sotfprofile, same format as the Mods Manager) | ✅ |
| Delete | ✅ |
| Each profile has its own saves, mods and settings | ✅ |

## Applying changes

| Feature | Status | Measured |
|---|---|---|
| Leaving Mods or Options, or switching profile, restarts the hidden game in the background | ✅ | 5.4–9.4 s; the menu comes back on the same page |
| Restart splash shows the menu frame, so the swap is not seen | ✅ | |
| Restart helper started outside Steam's job | ✅ | No AppError_16 |

## Other

| Feature | Status |
|---|---|
| Options page (game settings, kept per profile) | ✅ |
| Self-update from GitHub releases (1.4.0 replaced itself with 1.4.1 on start; the next start ran 1.4.1) | ✅ |

## Limits

- The world load itself (about 45–55 s) is the game's own loading. The launcher hides it behind the menu, using the preload, and does not shorten it.
- Connecting itself goes through the game's own server list. It was tested against a second game copy on the same PC, not over the internet.
- Picking another choice while the CONTINUE preload is still loading (not yet in the world) restarts the game through Steam, because a half-loaded world cannot be left. Once it is in the world, the switch is a quick return to the title.
