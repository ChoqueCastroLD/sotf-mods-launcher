# Features and how each was checked

The launcher replaces the separate mod manager. It is modelled on Minecraft launchers: mods, modpacks, builds and profiles all live in one menu, and the step from the launcher into the game is kept smooth. Every row was tested on the real game (Steam, Windows 11) on 1.4.1–1.7.3. Full pass of every page on 2026-12-24 (1.6.9 on the real game in quiet mode, 1.7.0 fixes on a second copy). Times are measured from the log, not estimated.

## Start and play

| Feature | Status | Measured |
|---|---|---|
| Menu opens before Unity; the game starts hidden behind it | ✅ | No black window, no taskbar entry, focus not taken |
| Preload (1.4.5): while the menu is up, the active profile's last save loads behind it; a PRELOADING PROFILE panel on the title page shows the step, "step n of 6", a bar and "ready in N s"; once in the world it is paused and CONTINUE says "ready, starts at once" | ✅ | Preload in the world 44–67 s after start; CONTINUE then took 0.2 s. CONTINUE pressed mid-preload: in the world 34.7 s later |
| Preload switch in OPTIONS › LAUNCHER (on by default) | ✅ | Off while preloaded: back to the title in 6 s; on again: the preload starts from the title |
| Another choice while the preload is in the world (other save, new game, join) | ✅ | Back to the title in 6 s, then the choice (tested with JOIN: server list). Still loading: the game restarts with the choice |
| Leaving Mods or Options during a preload does not restart the game (unless mods, profile or settings changed) | ✅ | Fixed in 1.4.5 |
| CONTINUE / load a save | ✅ | Loading screen as steps (start, world, island, set-up, mods, spawn): done ones ticked, the running one lit with its seconds, "step n of 6", time since play, steps left, a bar and "ready in N s", all learnt from the last loads; without preload in the world 37–47 s after PLAY with the Default profile (15 mods + Optifine) |
| Quit to the title from the game's pause menu brings the launcher back (1.4.4) | ✅ | Back 4.5 s after QUIT; a second CONTINUE from it loaded fine (37.3 s); with preload on it preloads again (paused in the world 44 s later) |
| Title page drawn like the game's Modern UI title: its own title scene as the backdrop (rendered by the game once per profile and kept), the logo at the top left, Roboto, EXIT | ✅ | |
| New game (single player and hosting) | ✅ | Launcher loading screen "New game · Normal"; in the world at 33.9 s (tested from the Vanilla profile) |
| Multiplayer: host | ✅ | |
| Multiplayer: join | ✅ | Tested on 1.4.3: back to the title and the game's server list in 14.5 s (two game copies running). Joined a second copy hosting on the same PC: in the world 50 s after connecting, 2 players, mods sent their data |
| EXIT | ✅ | Process ended at once, so Steam can start the game again right away |
| Faster world loads without the Optifine mod: vsync and the fps cap are off while loading, the game's pacing is restored after | ✅ | Vanilla new game: game scene at 30.1–30.5 s against 33.1–33.9 s on 1.4.2. With Optifine loaded it is left to Optifine |
| Launcher smoothness | ✅ | Median frame 4.2 ms, p95 7.6 ms |

## Start-up speed (1.7.1)

Measured on a second copy of the game on the same PC (window hidden, warm disk, 15 mods unless said). Every step's time is in the loader's log (`[boot]` lines).

| Change | Status | Measured |
|---|---|---|
| Start to the title with 15 mods | ✅ | 11.0–11.9 s → 8.7–9.2 s (the game without the loader: 7.5–7.9 s) |
| The loader's steps before Unity: GameAssembly is hashed only when its size or date changed (kept stamp), no patcher scan when there are no patchers | ✅ | 1.0–1.9 s → 0.5 s |
| The places of the 7 hooks into the game's code are found once and kept (_RedLoader/cache/il2cpp-hooks.txt, tied to GameAssembly's size and date and the interop version) | ✅ | 1.5 s → 0.35 s, the same 7 hooks |
| Mods' Harmony patches: each delegate type is made once in memory (it built an assembly per patch), methods are found by token from a table (it was a scan per look-up) | ✅ | 1.04 s → 0.20–0.25 s; the same 49 native methods, 90 patches, none failed |
| Hook filter: of the ~30 million calls the loader's type hooks get per start and load, only those about the loader's own types reach managed code; the rest go straight on (each cost ~23 ns, about 0.7 s in all) | ✅ | |
| Frames nobody sees are not drawn: behind the menu or the launcher's loading screen Unity draws one frame in 30 (everything else, loading too, still runs every frame); the hidden title starts without its 30 fps cap; a preloaded world waiting for PLAY runs at 10 fps and is drawn every few seconds (with the game's vsync on it ran at 16–22 fps: fixed in 1.7.2). Since 1.7.3 frames are never skipped (it froze the game in fullscreen) and the rest is done only until the game's window is first shown: see "Fullscreen freeze (1.7.3)" | ✅ | Preload into the world 62.1–66.3 s (mean 64.3) against 63.1–68.7 s (mean 66.7). After CONTINUE, quit to the title and another choice from a paused preload the game's own pacing was back each time |
| Code compiled ahead (the runtime's multicore JIT): a start records which methods get compiled from the mods being loaded to the title, and during the first world load; the next start compiles them on a spare core before Unity's main thread needs them. One pair of profiles per set of mods in _RedLoader/cache/jit (unused ones go after 30 days); a profile stays open until its point is reached (the runtime would close it after 12 s, and stop handing out what it compiled ahead) | ✅ | Compiling on the main thread, recording start against the next ones: title 441 → 27–42 ms, world set-up 1112 → 48–191 ms, reaching the player 418 → 27–67 ms, the reflection-probe scene 290 → 4–7 ms (about 2 s less per start and load on a busy PC); 86–91 % of the methods compiled ahead were used, none failed. Wall-clock gains could not be pinned down: another copy of the game was running on the test PC |
| Each speed-up can be turned off with an environment variable set to 1: REDLOADER_NO_HOOKFILTER, REDLOADER_NO_HOOKCACHE, REDLOADER_NO_TOKENCACHE, REDLOADER_NO_DELEGATECACHE, REDLOADER_NO_HIDDENPACING, REDLOADER_NO_JITPROFILE | ✅ | All off: the same patches as on (the 2 extra are the speed-ups' own) |
| Dedicated server (the same dll) | ✅ | Loaded with the test server's mods, no new errors; mods running 1.1 s sooner (3.0 against 4.1 s after the log's first line); the world load is the server's own (55–58 s either way) |

## Start-up speed (1.7.2)

Measured on the same second copy (window hidden, 15 mods). Another session's game and server were running on the test PC, so the same world load took 55–119 s: world load times could not be compared, only what the log counts.

| Change | Status | Measured |
|---|---|---|
| NVIDIA cards: the DLSS start (before the first frame) read the driver's settings database four times on the main thread, 0.3–1.5 s each. Now it is read once on a background thread from the loader's start, and those reads get that copy until the first scene; a session that changes settings gets its own real read first and sharing stops. After the first scene the sessions NGX keeps get their own read in the background and NVIDIA's calls go straight to the driver | ❌ off since 1.7.4 | Unity's own start (to the first scene) 3.45–4.65 s against 4.91–10.74 s, four alternating runs each (best against best 1.5 s less, middle runs about 2 s); the background read took 0.3–1.4 s and the main thread waited 1–6 ms for it; quit clean, no errors; a second DLSS start after the hand-over worked (test program) |
| FMOD sound banks: the game loads its 85 banks one at a time before its first frame, each a 30–60 ms wait for FMOD's own threads (about 4 s). They are queued together and waited for once | ✅ | 85 banks in 0.42–0.61 s; first scene to the title scene 7.4 → 4.6 s; no FMOD errors at the start or after a world load |
| The game's frame limiter keeps the launcher's values itself: its own "unlimited" switch during loads and the hidden title start-up (the title's own 60 fps override reads "unlimited" meanwhile), its own lock for a preloaded world's 10 fps. It put its cap back every frame before and logged each time, against the launcher (or Optifine) | ✅ | "Fps Limiter set to" entries per start and world load: 41,325 (78,182 with Optifine on a fast run) → 5 (6 with Optifine); Player.log for a start and load 7.0–13.0 MB → 1.0 MB |
| A preloaded world waiting for PLAY holds 10 fps: the game's vsync is off meanwhile (with vsync on, Unity ignores the cap) | ✅ | Paused: 10 fps cap, vsync 0, one frame drawn in 60, time stopped. After CONTINUE: the game's own vsync 2 and 30 fps cap, every frame drawn, time running |
| A load is unlocked from the moment the launcher opens the save (the game's own load-menu call, where Optifine starts too), not from the loading scene 0.6–0.9 s later; if no load follows within 15 s the game's pacing comes back. Since 1.7.3 only for a preload behind the menu (the game's window never shown) | ✅ | Unlocked 0.6 s before the loading scene |
| Off with an environment variable set to 1: REDLOADER_NO_FMODBATCH (the NVIDIA settings share only comes on with REDLOADER_NVSHARE=1, for tests); REDLOADER_NVTIMES=1 logs each NVIDIA settings call | ✅ | |
| Dedicated server (the same dll) | ✅ | Both start-up changes are off there (no DLSS, no sound); the test server loaded with its 11 mods, no warnings or errors |

## Fullscreen freeze (1.7.3)

Most crash reports from 1.7.1 and 1.7.2 ended the same way: the game set its resolution in fullscreen, Unity logged "PresentFrame() was called without calling WaitForLastPresentationAndGetTimestamp() first", "Switching to resolution … failed" and "DX11 could not switch resolution", and the game froze for good (it had to be closed; one player started it 15 times in 30 minutes). 66 of 82 reports on 1.7.1 and 15 of 17 on 1.7.2 against none of 52 on 1.6.7–1.7.0; crash reports per session 0.11–0.14 before, 0.31 on 1.7.1, 0.44 on 1.7.2. It came on joining a server, loading a save and quitting to the title.

| Change | Status | Measured |
|---|---|---|
| Frames are never skipped any more (1.7.1 drew one frame in 30 behind the menu and the loading screen: after that Unity could not switch the game's resolution, which the game does as each menu scene starts). The title's uncapped start-up and the 10 fps pause of a preloaded world stay, only until the game's window is first shown; from then on the launcher never changes the game's frame pacing, and loads after PLAY are unlocked from the loading scene as up to 1.7.1. REDLOADER_SKIPFRAMES=1 brings the skipping back, for tests | ✅ | Second copy, game in fullscreen: CONTINUE, then quit to the title with the menu back over the game. With frame skipping it froze in 7 of 8 runs (1.7.2, and 1.7.3 builds that still skipped before the first PLAY); without it in none of 5 (1.7.0, 1.7.3 with REDLOADER_NO_HIDDENPACING, the final 1.7.3 twice, the game without the launcher) |

## Starts on every card again (1.7.4)

From 1.7.2 the game ended by itself about ten seconds after it started on GeForce cards without DLSS (GTX 9xx–16xx, MX): the launcher's menu came up and then everything closed, at every start, so those players could not play at all (one PC started it 35 times in three hours). Their game logs all stop at the very first "Unloading 6 Unused Serialized files", before the title, with any number of mods (0 to 34) and no crash report of Unity's; 1.7.0 and 1.7.1 started fine on the same cards. 17 of the 18 PCs where it happened had a GTX or MX card; the one thing 1.7.2 changed only on NVIDIA cards was the shared read of the driver's settings (above).

| Change | Status | Measured |
|---|---|---|
| The NVIDIA settings share is off for everyone (back to the driver's own reads, as up to 1.7.1). DLSS cards start about as fast as before 1.7.2; nothing else changes | ✅ | Of 1.7.3's crash reports, 18 of 24 PCs picked at random stopped there; none of 18 on 1.6.9 |
| A read-only SonsGameSettings.cfg (some players lock it so nothing changes it) or mod settings file no longer stops a profile's snapshot halfway: the copy kept in the profile is left writable, the game's own file keeps its flag | ✅ | Before: "profile snapshot failed: Access to the path … is denied" at every PLAY, and the profile's mods on/off were not kept |
| A helper that does not compile (Wine/Proton's compiler) says why in the log | ✅ | |
| The launcher's own update is looked for the moment the menu opens, on a thread of its own: it no longer waits for the mod list, and a slow or blocked GitHub no longer holds the mod list up | ✅ | A test release was found, downloaded and checked 1.3 s after the start, before the game's first scene (it waited for the mod list before) |

## Small fixes from the error reports (1.7.5)

What was still the launcher's own fault in the error reports of 2026-12-23 to 12-29 (1.7.4: no more deaths at the title; the deaths at the end of a world load were there on 1.6.9 too and come from the game).

| Change | Status | Measured |
|---|---|---|
| Wine/Proton (Linux, Steam Deck): the restart and link helpers were handed the framework folder's System.dll, System.Core.dll, … by full path, and Wine's folder has none of them: Mono's compiler failed with "Metadata file … could not be found" at every start and restart (5 installs). A reference that is not in that folder is now named alone, so Mono takes its own. On Windows the compiler gets the same arguments as before | ✅ on Windows | Both helpers compiled from an empty cache. Not tested on Wine |
| A hidden SonsGameSettings.cfg or mod settings file no longer stops a profile's snapshot: Windows refuses to copy over a hidden file as it does over a read-only one ("Access to the path … is denied", 1 install) | ✅ | Copy over a hidden file: refused before, done after |
| A copy of the game started with --launcher-quiet or SOTFML_NO_LINKS=1 (a test copy) leaves sotfmm:// links to the player's own game: they opened the test copy's launcher until the main game's next start | ✅ | Quiet start and SOTFML_NO_LINKS=1 start: the link still pointed at the main game's helper; a normal start still takes the links |

## Servers (1.5.1)

The game's own server pages are never shown: the launcher lists, filters and joins, and a failed join comes back to it with the game's reason.

| Feature | Status | Measured |
|---|---|---|
| Tabs ALL / FEATURED / PLAYERS' GAMES / DEDICATED / FAVORITES; DIRECT by ip:port; REFRESH | ✅ | 385 servers listed (Steam lobbies and dedicated) |
| Search by name (also the title, MOTD and tags of featured servers) or by player (featured servers' players, Steam's player list of dedicated servers, friends in lobbies) | ✅ | |
| Filters: language (declared by the server, else guessed from its name), mode, friends only, not full | ✅ | |
| FEATURED servers: the ones running the SotF Mods Launcher Server mod, read from sotf-mods.com, first in the list with picture, rich title and MOTD with effects (gradient, rainbow, wave, pulse, shake, glow, typewriter, Minecraft & codes), description, players, required and optional mods | ✅ | A test dedicated server with the mod appeared 6 s after its first heartbeat; picture and effects checked with a local sample list |
| JOIN gets the exact versions the server runs into a profile of its own; INSTALL MODPACK gets all of them, optional ones too, without joining; a version sotf-mods.com cannot give is pointed out | ✅ | 9 mods to get shown for the test server |
| Favorites (♥), kept between starts; a favorite dedicated server that is offline stays in FAVORITES and JOIN looks for it by address | ✅ | Favorite kept after a restart |
| Password servers ask for it; a full or other-version server says so | ✅ | |

## Mods

| Feature | Status | Measured |
|---|---|---|
| Installed: switch on/off, per profile | ✅ | |
| Mod settings (1.4.5): SETTINGS on a loaded mod's page opens its settings (the ones it registers for the game's pause-menu Mod settings, with descriptions, ranges and defaults) | ✅ | Captives: 4 settings shown; HUNGER off and on was written to Captives.cfg within a frame, or once a scene load finished |
| Browse: Latest first by default, pages of 20 (« ‹ PREV · PAGE n OF m · NEXT › ») | ✅ | 12 pages; page 2 shown after NEXT |
| Scroll bars can be dragged or clicked, not only scrolled with the wheel | ✅ | Dragged to the end of a page |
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
| Title menu per profile (1.6.0, PROFILES › TITLE MENU): CONTINUE, SINGLE PLAYER and MULTIPLAYER can each be hidden; presets Full menu, Single player only (a single-player modpack), Server only | ✅ Hiding MULTIPLAYER took it off the title; Server only left PLAY ON, OPTIONS, MODS, PROFILES, EXIT |
| Pinned server (1.6.0): PIN TO PROFILE on a server puts PLAY ON <server> first on that profile's title; a server's own profile (from JOIN) pins it by itself; a password typed once is remembered on this PC (never exported); an offline dedicated server is looked up by address | ✅ PLAY ON WILD ISLE PVE shown with its players; UNPIN SERVER brought the full menu back |
| Exported profiles carry the title menu and the pinned server (not the password); import applies them | ✅ |
| Joining a pinned server (1.6.1): PLAY ON with a wrong password comes back to the title with the PASSWORD field open (the wrong one is forgotten in every profile); the right one goes straight in. A password typed in one profile is used by the others for the same server | ✅ On a test dedicated server: wrong password → title with PASSWORD, right one typed → in the world 43 s after the click |
| A server's profile is found again by the server, not only by its name (1.6.1): a long or renamed server name no longer makes a second "Server x 2" profile | ✅ "[TEST] LauncherServer e2e - ignore" joined three times: one profile |
| A server hosted on the same PC (1.6.1): most routers do not answer a PC's own public address from inside, so the launcher also asks this PC's own addresses and joins there when the Steam id matches | ✅ Found in about 8 s; another PC on the same network is not looked for |
| A join after a failed one (1.6.1): the game's server page left open by the failure is used again or closed, so the next try works | ✅ Before: "The game's server list did not open"; after: wrong password then right password joined |
| Featured servers without a picture show their initials on a colour of their own (1.6.1) | ✅ |
| Saved games counted the same everywhere (1.6.1): the welcome card and the profile list count the save folders | ✅ 10 and 10 |
| Versions per profile (1.6.0): joining a server that runs another version of a mod no longer changes it for the other profiles. The version replaced is kept in _Redloader/Profiles/ModVersions and the other profiles stay on it; switching profile puts each one's versions back (no download) | ✅ Server modpack with Drones 1.1.2, Wingsuit 1.1.4, Cryptids 1.1.8, Garden Beds 2.1.5 installed; back on Default: 1.1.3, 1.1.5, 1.1.9, 2.1.6 again, every file in Mods identical to before |
| Saved games between profiles (1.6.0, on a save's page): MOVE TO PROFILE, COPY TO PROFILE, COPY TO HOST (single player → multiplayer) and COPY AS SINGLE PLAYER, DELETE (asks twice) with UNDO DELETE; deleted saves are kept 30 days in _Redloader/Profiles/DeletedSaves | ✅ Copy to host was byte-identical to the original; delete, undo and move to Vanilla checked on disk |
| First start: a welcome card says where the player's RedLoader mods and saves went (profile Default, nothing moved) and where things are | ✅ |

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
| Game options applied live (1.5.0): the menu sets them in the running game the way its own options menu does, so the preloaded save is kept | ✅ Big Head Mode, Music volume 0.5 and FOV 14 read back from the game's memory, no restart |
| Only what cannot be applied live restarts: resolution and window mode always; Quality preset, Ambient occlusion and Water displacement only when a save is already loaded (nothing in the game listens for them) | ✅ AO changed with the save preloaded: restart, then preloaded again |
| Restarts say why: "APPLYING CHANGES" note with the reasons ("Joyride turned off", "switched to profile Vanilla", "Ambient Occlusion changed"), then "CHANGES APPLIED" once back on the title | ✅ |
| A mod switched off and back on before leaving the page: no restart | ✅ |
| Custom title logo and background (1.5.0, OPTIONS › LAUNCHER): any PNG/JPG/BMP/GIF, copied into the launcher's cache; GAME'S goes back | ✅ Both shown on the title at start; GAME'S removed each and the game's logo and title scene came back |
| Window layout adapts to the screen: checked at 1280x720, 1366x768, 1920x1080, 1920x822 (21:9), 1920x1200, 1680x1050, 1280x1024, 1024x768, 800x600 | ✅ Title, Options and Mods readable at each; the details pane narrows on 4:3 and 5:4 |
| Self-update from GitHub releases, checked against the release's SHA-256 (1.5.0) | ✅ A wrong checksum was refused and nothing swapped; the right one replaced 1.5.0 with 1.5.1, which ran on the next start, and the old dll was then removed |
| Update safety (1.6.0): profiles, favorites and launcher settings are backed up before a new version first runs (last 5 kept in _Redloader/Profiles/Backups); a new version that does not reach its menu twice is replaced by the previous one at the next start and that version is not offered again | ✅ 1.6.0 made to fail twice: the third start put 1.5.1 back (footer 1.5.1), 1.6.0 kept as .bad and skipped |
| Release zip: RedLoader 0.8.6 with the launcher in it, extracted into the game folder | ✅ Built by package.ps1 |
| Installer, SotF-Mods-Launcher-Setup.exe (1.6.2): finds the game on any drive and Steam library (or a chosen folder, remembered), installs the Visual C++ runtime when missing, downloads the latest release zip (sha256 from GitHub) into the game folder, optional Defender exclusion, then Play. Built with Windows' own csc (59 KB) | ✅ Fresh folder: 1.6.1 downloaded, checksum ok, RedLoader.dll identical to the release; run again over it (update): done screen with Play; started without arguments it took the remembered folder, and with none saved it found the Steam install |
| Server links (1.6.4): sotfmm://server/{id} (a server of sotf-mods.com's directory) opens SERVERS › FEATURED with that server selected and its JOIN button; joining stays the player's choice. A server not online gives a red note | ✅ Mock directory: link to Kaltes Tal selected it with JOIN (grey note "press JOIN to play on it"); unknown id: "That server is not online right now."; mod links still open Browse |
| From the first day of reports (1.6.6): turning a mod on turns on the libraries it needs; reports name the mods the errors point at (from the stack traces, and mods the loader refused), carry the profile the game ran with, keep version numbers (they were read as IP addresses) and no longer count "could not find saveable" (a mod that is off) as an error; the build no longer carries the build machine's folder names | ✅ Report from a crafted error log: suspects Captives, StackMod, CustomStacksMain; profile of the session; "Version=0.8.6.0" kept, a real IP removed. Symbols checked: no local path. Turning libraries on with a mod: not tested in the menu |
| Libraries looked after when the menu opens (1.6.7): a library that is installed but off, and referenced by the dll of a mod that is on, is turned on (the site does not always list what a mod needs); libraries a mod needs by the site's list and that are not installed are installed. A save the game cannot read gives a clear message; a start that Windows blocked (Smart App Control, 0x800711C7) says so on the title | ✅ Two inert test dlls (one on, referencing one that was off): the library was turned on at the menu, logged and told. Installing missing libraries, the save message and the blocked-start note: not tested |
| From the reports of the first two days (1.6.8): mods Windows blocks (Smart App Control) are named on the title and turned off (an antivirus exclusion does not help); only the signed-in Steam account's saves are listed, and a save the game has no data for is tried again after its save folders are set up, then read from its own file; a quit is no longer reported as a crash when the game ends before the loader's last object closes; leaving a join is not an error; pages of sotf-mods.com and downloads are asked again after a dropped connection, with a longer wait; a server or mod gone from the site says so | ✅ Blocked: a test dll named in a crafted log was turned off and named on the title; a save still loads through the preload. Not tested: the other-account filter (one account here), the save fallbacks, the quit, retries |
| Reports of the first week (1.6.9): saves are listed from the folder the game reads (Saves/<account> or, with Steam not connected, Saves/NoSteamUser: the saves that "could not be read" were the other folder's); host-only mods (the site's multiplayer role, e.g. MPAC, the server listing) are never got to join a server or with a modpack; the helpers compile with references named from the framework folder (they failed on some Windows installs); the servers page says nothing when Steam is not connected; profiles.json is written again when another program holds it; a damaged catalog cache is made again | ✅ The game's save folder is read and used; host-only mods recognised (MPAC, LauncherServer and others); both helpers compile with the new flags. Not tested: a Steam-less game's list, the join plan with a host-only mod |
| "Install with launcher" links of sotf-mods.com (1.6.2): sotfmm://mod, build and modpack/{user}/{slug} open that page of MODS with its INSTALL button (nothing installs by itself). A small helper, compiled on the PC by Windows' own .NET Framework compiler, is registered for sotfmm:// (current user, no admin); it starts the game through Steam if it is not running, and a menu that is up takes the link at once (file watcher, no polling) | ✅ Brown Bears link: MODS › BROWSE with Brown Bears and INSTALL in under a second; modpack link: MODPACKS with INSTALL AS NEW PROFILE; unknown mod: "not on sotf-mods.com" |
| Mods Manager profiles come along (1.6.2): on the first start, the profiles the old Mods Manager kept in .sotfmm-profiles become launcher profiles with their mods on; their mod files go to Mods-disabled (a mod already installed is used as it is); nothing is switched | ✅ A "Coop" Manager profile with 2 mods: profile Coop, its new mod in Mods-disabled, the duplicate left in place |
| Anonymous usage and crash reports (1.6.2, on by default, OPTIONS › LAUNCHER to turn off): a random install id, versions, language, pages and buttons used (counts), menu and play time, mods with versions, short error reasons; after a crash or mod errors a report with a code (SML-XXXX-XXXX) shown on the title, carrying the errors and the end of the game's log with names, folders, Steam ids, IPs and e-mails removed. Queued on disk, sent from a background thread when the menu opens and closes | ✅ Against a local test server: start, menu and report events and the crash report received; no user, PC, Steam name or id in them. sotf-mods.com does not take them yet (they wait, capped at 300 events and 5 reports). 1.6.5: sent to sotf-mods.com (live 2026-12-16) in batches under its limits (120 KB, 900 events), reports cut to fit 740 KB, refused ones (400/413/422) dropped, 429/offline kept. Local test: 300 queued events → 2 batches (120 KB + 17 KB), crash report 688 KB; the launcher's own payloads got 204 from the live site |

| Full pass on 2026-12-24 (1.6.9): title, single player, load, host a saved game, host a new game (modes), servers (all tabs, search, language, mode, not full, favorite, pin, DIRECT), profiles (new, rename, delete, title menu presets, pinned server), options (all 6 tabs), a mod's settings, mods (installed, browse with search, sort and pages, updates, builds, modpacks), sotfmm://server link, quick profile switch, welcome card | ✅ | CONTINUE into the preloaded save 0.2 s; quit to the title: launcher back in 6–7 s, preloading again; new game: title again 5.8 s, game on 35.4 s; Vanilla switch 19 s (0 mods), back to Default 12 s; browse install + remove, update (Gone Fishing 2.5.5 → 2.5.6), build install with BuildShare + remove, modpack as a profile (9 mods, the host-only one left out) and its profile deleted with the 7 mods it brought; copy to host (byte-identical), delete, undo, move to profile; DIRECT found a LAN dedicated server (75 ms) and JOIN connected (the server sent its world, Garden Beds got the host's beds); leaving the server brought the launcher back; EXIT ended the game at once. The saved game used was unchanged afterwards (same checksum) |
| Fixes from that pass (1.7.0): saves are titled "Day 7 · Normal" with the date under them (the game names every save "Normal 2 Days 12:23:58" once and never again, so all rows read the same); NEW PROFILE and RENAME: the first key replaces the suggested name (it was added to it: "Profile 3LT Test"); a modpack that updates a mod you have no longer changes it for your other profiles (they keep their version, the pack's profile gets the new one); done/info lines are grey, errors red; "profile deleted" shows on the Profiles page; mod messages fade after 30 s instead of staying on the Mods page | ✅ | Second copy: rows "Day 7 · Normal / 10 Dec 2026, 2:37 PM · 13 days ago"; new profile typed "LT" → LT; modpack with Captives 1.7.3 → 1.7.4 and Water Wells 2.1.2 → 2.1.3: Default pinned to 1.7.3 / 2.1.2, switching back put them in place, no restart needed |

## Limits

- The world load itself is mostly the game's own: of a 37 s CONTINUE, about 25 s is Unity loading the world scene, 6.5 s the game setting it up, 1.8 s mods starting and 2.7 s until the player spawns. Load pacing (vsync, fps cap, priority, upload buffers, GC) is already lifted by the launcher or Optifine; the rest cannot be shortened from a mod.
- Code compiled ahead helps from the second start with the same mods; the first start (and the first after a mod or game update) only records. It is not used on dedicated servers.
- Screens bigger than 1920x1080 were not tried on a real monitor; the layout scales with the window height.
- The Windows picture box of the custom logo/background was not opened in the tests (the pictures were put in place directly); it is the same box as profile import.
- The zip was not tried on a game that never had RedLoader.
- Connecting goes through the game's own code (its page is opened behind the launcher). Joining a real featured server over the internet was not tried: the only one was the test server.
- In the quiet test mode (game window never shown) a join to the LAN dedicated server connected and received the world, but the player was not yet marked in the world after 3 minutes; with a shown window it was in the world 43 s after the click on 1.6.1.
- Export and import of profiles and the custom title pictures open a Windows file box: not re-tested on 1.6.9/1.7.0 (it would show on the screen of the person using the PC).
- Revision 2 of the sotf-mods.com server API (pictures, titles, MOTDs, languages, player names) was checked on 2026-12-15 with a test dedicated server: picture and icon uploaded once, title effects and the picture shown in the launcher, then the server was removed.
- A rollback to a version older than 1.6.0 keeps the saves and mods, but that older version does not know title menus, pinned servers or versions per profile; they are in the backup in _Redloader/Profiles/Backups.
- A dedicated server hosted on another PC of the same network is reached only through its public address; if the router does not loop back, join it with DIRECT and its local address.
- Kept mod versions take disk space (a copy per version); versions no profile uses are removed at start.
