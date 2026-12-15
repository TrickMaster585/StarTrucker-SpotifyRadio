![Spotify Radio & More: your music through your truck's radio. Spotify, YouTube, your own player, any app.](Star%20Trucker/Images/spotify-radio-and-more-header.jpg)

# Spotify Radio & More

A [MelonLoader](https://github.com/LavaGang/MelonLoader) mod for **Star Trucker**. Your music through your truck's radio.

**Nexus Mods page:** https://www.nexusmods.com/startrucker/mods/23 · **Current version:** 1.1.0 ([changelog](CHANGELOG.md)) · **Download:** [Releases](https://github.com/TrickMaster585/StarTrucker-SpotifyRadio/releases/latest)

Got tired of the radio stations that are available and wanted to listen to my own music in game, so I made this mod. As of 1.1 it's not just Spotify anymore: YouTube in your browser, your own music player, pretty much any app that plays music works.

It adds a music station to the truck's stereo. Pick it and whatever your music app is playing comes out of the truck radio just like any other station, with the same cab sound. Walk into the airlock or put the suit on and it gets quieter and muffled, just like the normal radio. The song and artist show up on the stereo's display and update when the song changes.

You only hear it once, too. Your music app goes quiet on your PC while you're on the station, and your volume comes back when you switch off it. Alt-tab out of the game and the music moves back to your PC speakers, then back to the radio when you come back.

It's now as loud as the built-in stations (Gold Rock and the rest), and it follows the game's own Custom Radio Filter setting: off sounds full like the built-in stations, on gives you the old-radio sound.

Works with free Spotify or Premium. No logins, no API keys, nothing to set up on the app side.

Here it is in action:

[![Spotify Radio in Star Trucker, video on YouTube](https://img.youtube.com/vi/3kdEQIpo-ls/hqdefault.jpg)](https://www.youtube.com/watch?v=3kdEQIpo-ls)

| The station on the stereo | Song and artist scroll across the display | | The station in the game's station list |
|---|---|---|---|
| ![The truck's stereo showing SPOTIFY on its display](Star%20Trucker/Images/2380050_6.jpg) | ![Stereo display showing the artist name](Star%20Trucker/Images/2380050_7.jpg) | ![Stereo display showing the song title](Star%20Trucker/Images/2380050_8.jpg) | ![Radio station list with the station at the bottom](Star%20Trucker/Images/2380050_9.jpg) |

## What you need

- Star Trucker on Steam
- [MelonLoader](https://github.com/LavaGang/MelonLoader/releases) (latest stable, 0.7.x). Nothing else.
- Windows 11 (haven't tested Windows 10 yet)
- A music app, open and playing (Spotify, a browser, YouTube Music, your own player...)

## How to install

1. Install MelonLoader on Star Trucker. Point it at `Star Trucker.exe` (right-click the game in Steam > Manage > Browse local files). Launch the game once, then close it.
2. Download the zip from [Nexus Mods](https://www.nexusmods.com/startrucker/mods/23) or this repo's [Releases](https://github.com/TrickMaster585/StarTrucker-SpotifyRadio/releases/latest). Install it with Vortex, or just extract it into your Star Trucker game folder so `SpotifyRadio.dll` lands in the `Mods` folder:
   ```
   Star Trucker\Mods\SpotifyRadio.dll
   ```
3. Open your music app and play something.
4. In game, go to **Settings > Audio > Radio Music App** and pick your app (Spotify is already picked if that's what you use).
5. Get in your truck, open the station list on the stereo and pick the station at the bottom. It's named after your app.

To uninstall, remove it in Vortex or delete `SpotifyRadio.dll` from `Mods`.

Updating from 1.0.x: just replace `SpotifyRadio.dll` in `Mods`, your settings are kept. If you're coming from 1.0.0, the two old DLLs in `UserLibs` (`WinRT.Runtime.dll` and `Microsoft.Windows.SDK.NET.dll`) aren't needed anymore and can be deleted, unless another mod uses them.

## Which apps work

Pick it in game: **Settings > Audio > Radio Music App** (right under Custom Radio Filter). It lists Spotify, the apps you have open or installed, and anything else that's playing sound. You can switch apps even while the station is playing.

**Tip:** open your music app before you go into the settings. The list is filled when you open the Audio page, so an app you start while you're on it shows up next time you open the page.

- Spotify (desktop app)
- Browsers: Chrome, Edge, Firefox, Brave, Opera, Vivaldi. Heads up, it plays every tab in that browser, including web apps like the YouTube app.
- YouTube Music, Apple Music, iTunes, TIDAL, Deezer, Amazon Music, Qobuz, Plexamp
- Your own music: Media Player (Windows 11), foobar2000, MusicBee, AIMP, MediaMonkey, Winamp, VLC
- Anything else: play something in it, then pick it in the list

## How it works in game

- Pick the station in the list and it plays
- Pick it again while it's playing and it skips the song (if it was paused, it plays again too)
- Turn the radio off or switch stations and it pauses
- Turn the radio back on and it plays again
- Pause the game and it pauses; unpause and it picks back up
- For going back a song or anything else, just use your music app or your media keys like normal

## Settings

The music app and the radio filter are set right in the game now:

| Spotify | Brave | Media Player |
|---|---|---|
| ![Settings > Audio with Radio Music App set to Spotify, right under Custom Radio Filter](Star%20Trucker/Images/settings-radio-music-app-spotify.jpg) | ![Settings > Audio with Radio Music App set to Brave](Star%20Trucker/Images/settings-radio-music-app-brave.jpg) | ![Settings > Audio with Radio Music App set to Media Player](Star%20Trucker/Images/settings-radio-music-app-media-player.jpg) |

If you want to change anything else, it's all in `UserData\MelonPreferences.cfg` in your game folder (it shows up after you launch once with the mod).

- `StationName`: what the station is called in the list, if you want it called something else
- `PauseOnGamePause`: pause the music when you pause the game, on or off
- `LevelMatch`: keeps it as loud as the built-in stations. Turn it off if you'd rather use your app's own volume
- `Gain`: extra volume on top. `1.0` is already as loud as the built-in stations, so if you raised this in 1.0, set it back to `1.0`
- `PlaybackMode`: if the music ever stutters, set this to `Filter`
- `VerboseLog`: turn this on if you're sending me a bug report, so the log has more detail

<details>
<summary>All settings</summary>

Section `[SpotifyRadio]`; each setting has a comment in the file.

| Setting | Default | What it does |
|---|---|---|
| `CaptureApp` | `"Spotify"` | The music app played through the radio. Easiest to pick in game (Radio Music App) |
| `StationName` | `"Spotify"` | Name in the station list. Left on `"Spotify"`, the station takes the music app's name |
| `StationGenre` | `"Live from Spotify"` | Genre in the station list. Left on the default, it follows the app (`Live from Brave`) |
| `LcdStationLabel` | `""` | Station name on the stereo's display. Empty = the station name |
| `PauseOnGamePause` | `true` | The pause menu pauses the music and resumes it when you return |
| `LevelMatch` | `true` | `true` = as loud as the built-in stations (each song brought to the game's radio loudness, -12 LUFS, measured from the game's own songs, with a gentle limiter; very dynamic songs stay a little quieter rather than being squashed). `false` = the music app's own level (often quieter) |
| `Gain` | `1.0` | Extra volume on top: `1.0` = as loud as the built-in stations, `0.5` = about 6 dB quieter (at most `8`). With `LevelMatch = false`, `1.0` = the music app's own level |
| `PlaybackMode` | `"Stream"` | Try `"Filter"` if the music stutters |
| `DuckSpotifyOnPC` | `true` | Turn the music app down in the Windows Volume Mixer while the station plays (no double audio); put back afterwards |
| `VerboseLog` | `false` | Detailed log for bug reports |

`RadioFilter` is a hidden override (not shown in mod managers). Leave it on `"Game"`: the in-game Custom Radio Filter row decides. `"On"` / `"Off"` force the old-radio sound / the built-in stations' sound, whatever that row says. If you set it to `On` or `Off` in 1.0, set it back to `"Game"`.

The other settings in the file (play / pause behaviour, display timings, audio buffer sizes) are for fine-tuning; their comments say what they do.

</details>

## Known issues

- Your app's slider in the Windows Volume Mixer drops to almost zero while the station plays. That's on purpose so you don't hear it twice, and it goes back after
- Browsers play every tab through the radio, not just one, so mute or close the tabs you don't want
- The radio is a split second behind the app
- On Spotify Free, the ads play through the radio too
- Haven't tested on Windows 10 yet

<details>
<summary>Troubleshooting</summary>

- **No sound on the station:** check that the music is playing and that Settings > Audio > Radio Music App shows the app that plays it.
- **The station sounds like an old radio, or not:** that's the game's Custom Radio Filter row (Settings > Audio). If the row changes nothing, `RadioFilter` in the settings file is set to `On` or `Off`: set it to `"Game"`.
- **Too loud or too quiet:** change `Gain` (or the game's own volume settings).
- **The music stutters:** set `PlaybackMode = "Filter"`.
- **No song name on the display, or play / pause does nothing:** the app doesn't report to Windows' media controls (VLC 3, for example). The sound still works.
- **"NO SKIP IN THIS APP" on the display:** the app ignored the skip, or has no next-song button for Windows' media controls.
- **Bug report:** set `VerboseLog = true`, play until the problem happens, quit, and send `MelonLoader\Latest.log`.

</details>

## How it was made

I built this with help from AI (Claude), but the idea and design are mine, and I tested it in game over several rounds before releasing it. The source code is right here, so you can see exactly what it does.

What it does: it reads the names of your apps to fill the list, listens only to the app you picked (nothing else on your PC), plays it through the truck stereo, and turns that app's volume down while you're on the station so you don't hear it twice. Your volume goes back when you switch off it.

What it doesn't do: no logins, no connecting to the internet, and it doesn't collect anything.

<details>
<summary>Privacy details</summary>

- **No internet or network connections.** The mod has no networking code. The station's placeholder address (`http://127.0.0.1:1/...`) points at your own PC and is never opened: the mod blocks the game's stream player from playing it.
- **No login.** It never talks to Spotify's servers or your account.
- **No data collected or sent.** It only:
  - reads the names of the apps playing sound or showing in Windows' media controls, only to fill the Radio Music App list;
  - captures the music app's sound (the app picked in Settings > Audio, saved as `CaptureApp`) with Windows per-app audio capture, on your PC;
  - reads the song title/artist from Windows' media controls (the same info the Windows volume pop-up shows) and sends play/pause/next to the app through them;
  - turns that app's slider in the Windows Volume Mixer down and back up;
  - saves your settings in `MelonPreferences.cfg`, and the app's volume and program name in `UserData\SpotifyRadio.restore-volume.txt` while the station plays, so the volume can be restored after a crash.
- Logs go to MelonLoader's local log file only.

The game's own internet radio stations still stream as normal; that's the game, not this mod.

</details>

## Planned update: Version 2

Next up is the **Silver Bell Aux-Link**, a little add-on unit that bolts under the stereo with its own display and back, play/pause and skip buttons you can press right in the cab. The stereo's own VOLUME and TUNING knobs and PLAY / STOP keys will work too. On top of that, add-ons you buy in the cab upgrades: a Silver Bell sound system (better roof speakers and subwoofers you can actually feel) and a suit radio so your music follows you outside the truck. It's planned, not out yet.

## Changelog

- **1.1.0**: works with any music app, not just Spotify (browsers, YouTube Music, Apple Music, your own player, anything playing sound). New Radio Music App setting in Settings > Audio. Follows the game's Custom Radio Filter. As loud as the built-in stations. Alt-tab puts the music back on your PC speakers. Fixed: the game's own stations going silent after this one, radio off and on leaving the music paused, a small stutter when the station starts, the stereo's power lights staying off.
- **1.0.1**: much smaller download (about 46 KB instead of 6.7 MB, no extra DLLs; song names and play/pause/skip now use Windows directly).
- **1.0.0**: first release

Full details: [CHANGELOG.md](CHANGELOG.md).

Let me know if you run into anything.

## For developers

### Building from source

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
3. `dotnet build -c Release` in `Star Trucker/`. The DLL is copied to the game's `Mods` folder (add `-p:CopyToGame=false` to only build it). `-c Test` builds the test build instead (with the in-game self-checks that write `SELFTEST` lines to the log when `VerboseLog = true`; not for players).

### How it works (short)

- `Audio/`: per-process loopback capture through WASAPI (`ActivateAudioInterfaceAsync` with process-loopback parameters), a jitter buffer and resampler, the loudness match and limiter, and the Volume Mixer ducking.
- `Game/`: Harmony patches that add the station, play the captured audio through the HiFi's own AudioSource, write the song to the HiFi display, add the Radio Music App row, and keep the game's station selection and pause behaviour correct.
- `Media/`: Windows media controls (song info, play/pause/next), called directly through Windows' own `combase.dll`, so no extra DLLs are needed.

## Legal

Not affiliated with, endorsed by or sponsored by Spotify AB, Monster And Monster or the makers of any other app named here. Spotify is a trademark of Spotify AB; other names belong to their owners. No game files are included in this repository.

Licensed under the [MIT License](LICENSE).
