# Features and how each was checked

The launcher replaces the separate mod manager. It is modelled on Minecraft launchers: mods, modpacks, builds and profiles all live in one menu, and the step from the launcher into the game is kept smooth. Every row was tested on the real game (Steam, Windows 11) on 1.4.1–1.4.4. Times are measured from the log, not estimated.

## Start and play

| Feature | Status | Measured |
|---|---|---|
| Menu opens before Unity; the game starts hidden behind it | ✅ | No black window, no taskbar entry, focus not taken |
| Nothing loads until a choice is made (no save preloaded behind the menu, since 1.4.4); the title music is held while the menu is up | ✅ | |
| CONTINUE / load a save | ✅ | Launcher loading screen with a progress bar and "ready in N s", learnt from the last loads; in the world 37–47 s after PLAY with the Default profile (15 mods + Optifine) |
| Quit to the title from the game's pause menu brings the launcher back (1.4.4) | ✅ | Back 4.5 s after QUIT; a second CONTINUE from it loaded fine (37.3 s) |
| Title page drawn like the game's Modern UI title: its own title scene as the backdrop (rendered by the game once per profile and kept), the logo at the top left, Roboto, EXIT | ✅ | |
| New game (single player and hosting) | ✅ | Launcher loading screen "New game · Normal"; in the world at 33.9 s (tested from the Vanilla profile) |
| Multiplayer: host | ✅ | |
| Multiplayer: join | ✅ | Tested on 1.4.3: back to the title and the game's server list in 14.5 s (two game copies running). Joined a second copy hosting on the same PC: in the world 50 s after connecting, 2 players, mods sent their data |
| EXIT | ✅ | Process ended at once, so Steam can start the game again right away |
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

- The world load itself is mostly the game's own: of a 37 s CONTINUE, about 25 s is Unity loading the world scene, 6.5 s the game setting it up, 1.8 s mods starting and 2.7 s until the player spawns. Load pacing (vsync, fps cap, priority, upload buffers, GC) is already lifted by the launcher or Optifine; the rest cannot be shortened from a mod.
- Connecting itself goes through the game's own server list. It was tested against a second game copy on the same PC, not over the internet.
