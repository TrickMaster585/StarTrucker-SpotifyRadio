# Spotify Radio (Star Trucker mod)

![The truck's stereo showing SPOTIFY on its display](Star%20Trucker/Images/2380050_6.jpg)

**Watch it in action:**

[![Spotify Radio in Star Trucker, video on YouTube](https://img.youtube.com/vi/3kdEQIpo-ls/hqdefault.jpg)](https://www.youtube.com/watch?v=3kdEQIpo-ls)

A [MelonLoader](https://github.com/LavaGang/MelonLoader) mod for **Star Trucker** that adds a "Spotify" station to the truck's HiFi. Pick it and whatever the Spotify desktop app is playing comes out of the truck's radio, as if it were a real station.

**Nexus Mods page:** https://www.nexusmods.com/startrucker/mods/23

**Current version:** 1.0.1 ([changelog](CHANGELOG.md))

**Supports Spotify only for now** (the Spotify desktop app, Free or Premium).

- Plays from the stereo in the cab, with the game's radio filter and in-cab sound, and follows the game's volume settings.
- Song and artist scroll across the stereo's display.
- No double audio: while the station is on, Spotify is turned down in the Windows Volume Mixer, and your volume is put back when you switch station or quit (even after a crash, on the next launch).
- No Spotify login, no virtual audio cable, no extra software. Works with Spotify Free and Premium.

## Screenshots

| Song and artist scroll across the stereo | | "Spotify" in the game's station list |
|---|---|---|
| ![Stereo display showing the artist name](Star%20Trucker/Images/2380050_7.jpg) | ![Stereo display showing the song title](Star%20Trucker/Images/2380050_8.jpg) | ![Radio station list with the Spotify station at the bottom](Star%20Trucker/Images/2380050_9.jpg) |

## Requirements

- Star Trucker (Steam, PC)
- MelonLoader stable 0.7.x (tested with 0.7.3)
- Windows 11
- Spotify desktop app, open and signed in

## Install

1. Install MelonLoader on Star Trucker, start the game once, then close it.
2. Download the release zip from [Nexus Mods](https://www.nexusmods.com/startrucker/mods/23) or this repo's [Releases](https://github.com/TrickMaster585/StarTrucker-SpotifyRadio/releases).
3. Copy its `Mods` folder into the game folder (Steam: right-click Star Trucker > Manage > Browse local files). You should end up with:
   ```
   Star Trucker\Mods\SpotifyRadio.dll
   ```
4. Start Spotify, then the game.

Vortex works too: install the zip like any other mod (MelonLoader first).

**Updating from 1.0.0:** replace `Mods\SpotifyRadio.dll`. 1.0.0 also put `WinRT.Runtime.dll` and `Microsoft.Windows.SDK.NET.dll` in `UserLibs`; 1.0.1 doesn't need them, so delete them unless another mod uses them.

**Uninstall:** delete `Mods\SpotifyRadio.dll`.

## Controls

| In game | Spotify |
|---|---|
| Pick "Spotify" in the HiFi's station list | play |
| Pick it again | next song |
| Radio off, or another station | pause |
| Pause menu | pause, then resume when you return (only if it was playing) |
| Game volume settings | volume |

Previous song: use Spotify itself or your keyboard's media keys.

## Settings

`Star Trucker\UserData\MelonPreferences.cfg`, section `[SpotifyRadio]` (created on first launch):

| Setting | Default | What it does |
|---|---|---|
| `StationName` | `"Spotify"` | Name in the station list |
| `CaptureApp` | `"Spotify"` | Which app is played through the radio. Leave on `"Spotify"`; other apps are untested. |
| `PauseOnGamePause` | `true` | Pause menu pauses the music |
| `PlaybackMode` | `"Stream"` | Try `"Filter"` if the music stutters |
| `VerboseLog` | `false` | Detailed log for bug reports |

## Privacy: what the mod does and doesn't do

- **No internet or network connections.** The mod has no networking code. The station's placeholder address (`http://127.0.0.1:1/...`) points at your own PC and is never opened: the mod blocks the game's stream player from playing it.
- **No login.** It never talks to Spotify's servers or your account.
- **No data collected or sent.** It only:
  - captures Spotify's sound (the app set in `CaptureApp`) with Windows per-app audio capture, on your PC;
  - reads the song title/artist from Windows' media controls (the same info the Windows volume pop-up shows) and sends play/pause/next to the app through them;
  - turns that app's slider in the Windows Volume Mixer down and back up;
  - saves your settings in `MelonPreferences.cfg`, and one number (the app's volume) in `UserData\SpotifyRadio.restore-volume.txt` while the station plays, so it can be restored after a crash.
- Logs go to MelonLoader's local log file only.

The game's own internet radio stations still stream as normal; that's the game, not this mod.

## Building from source

The project references MelonLoader and the game's generated Il2Cpp assemblies, which are **not** in this repo. You need the game with MelonLoader installed and run once.

1. Install the .NET SDK (6 or newer).
2. If your game isn't in the default Steam folder, create `Star Trucker/LocalPaths.props`:
   ```xml
   <Project>
     <PropertyGroup>
       <GamePath>D:\Your\Path\Star Trucker</GamePath>
     </PropertyGroup>
   </Project>
   ```
3. `dotnet build -c Release` in `Star Trucker/`. The DLL is copied to the game's `Mods` folder.

## How it works (short)

- `Audio/`: per-process loopback capture through WASAPI (`ActivateAudioInterfaceAsync` with process-loopback parameters), a jitter buffer and resampler, and the Volume Mixer ducking.
- `Game/`: Harmony patches that add the station, play the captured audio through the HiFi's own AudioSource, write the song to the HiFi display, and keep the game's station selection and pause behaviour correct.
- `Media/`: Windows media controls (song info, play/pause/next), called directly through Windows' own `combase.dll`, so no extra DLLs are needed.

## How it was made

My design, built with help from AI (Claude), and tested in game over several rounds.

Built in about 4 hours, from first idea to release.

## Legal

Fan-made mod, not affiliated with, endorsed by or sponsored by Spotify AB or Monster And Monster. Spotify is a trademark of Spotify AB. No game files are included in this repository.

Licensed under the [MIT License](LICENSE).
