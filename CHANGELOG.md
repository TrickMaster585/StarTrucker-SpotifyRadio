# Changelog

## 1.1.0
Any music app through the truck's radio, picked in game. Spotify users: nothing to set up; replace the DLL.

### New
- Any music app plays through the radio, not just Spotify: browsers (Chrome, Edge, Firefox, Brave, Opera, Vivaldi; every tab and web app, e.g. the YouTube web app), music apps (YouTube Music, Apple Music, iTunes, TIDAL, Deezer, Amazon Music, Qobuz, Plexamp), your own music player (Media Player (Windows 11), foobar2000, MusicBee, AIMP, MediaMonkey, Winamp, VLC), or any other app that plays sound.
- New in-game setting: Settings > Audio > Radio Music App, right below the game's Custom Radio Filter row. It lists the music apps open or installed on your PC, plus any other app playing sound or shown in Windows' media controls. Listing only reads app names: nothing is captured or turned down until you pick that one app. The choice applies after a second on one app (arrowing past an app doesn't switch to it), also while the station plays, and is saved. No more editing the settings file.
- The station takes the app's name ("Brave", "Live from Brave") unless you named it yourself.
- Browsers: song info and play / pause / skip follow the tab that is playing.
- The station follows the game's Custom Radio Filter (Settings > Audio): Off = full sound, like the built-in stations (e.g. Gold Rock); On = the game's old-radio sound, like its own custom stations. A change applies at once, also while the station plays. Still quieter in the airlock and outside, and muffled in the suit, like the game's own radio.
- As loud as the built-in stations: each song is brought to the game's own radio loudness (-12 LUFS, measured from the game's own songs), slowly so it keeps its quiet and loud parts, with a gentle limiter so loud peaks never crackle. Very dynamic songs stay a little quieter rather than being squashed. Before, it played at the music app's own level, about 5 dB quieter than Gold Rock. New setting `LevelMatch` (`false` = the app's own level, as before).
- Alt-tab / minimise: the music plays on your PC speakers again (Volume Mixer level put back); back in the game, it plays on the radio only. Works in full screen and windowed. A pause menu that opens because you alt-tabbed leaves the music playing.
- Apps that can't skip: the display says "NO SKIP IN THIS APP" instead of nothing happening.

### Changed
- `Gain` 1.0 now means as loud as the built-in stations (with `LevelMatch = false`: the app's own level, as before). If you had raised Gain to make the station louder, set it back to 1.0: the station now matches the built-in stations by itself.
- `RadioFilter` is now hidden in mod managers: the in-game Custom Radio Filter row decides. If you set it to `On` or `Off` before, it still forces the sound; set it back to `Game`.
- `DuckLevel` is capped at 0.001 (-60 dB).
- The log names the app you picked instead of always "Spotify".

### Fixed
- After the mod's station had been on, the game's own stations could stay silent. They now start normally.
- Turning the radio off and straight back on could leave the music paused (the display said "PAUSED"), and several quick offs and ons flipped it between playing and paused. The music now comes back every time. Radio on, or picking the station, always plays, as in 1.0. Picking the station again while it is on now also plays (and still skips to the next song), unless you set `ReselectStationInList` to `Pause` or `PlayPause`. A pause or play you make yourself in the app right after is left as you set it.
- A small stutter right after the station started. It now starts with about half a second of music ready, and keeps what it learned between station changes.
- The stereo's power lights could stay off while the station played (when it started right as the radio switched on).
- The station's genre and display label could read differently depending on which version made your settings file. The default now follows the app ("Live from Brave"); your own wording is kept.
- Safer volume restore: if putting the app's Volume Mixer level back fails (or the app had no sound yet after a crash), the mod keeps trying while the game runs instead of giving up, and never takes a turned-down level as your normal one.

## 1.0.1
Fixes only, no new features.
- Much smaller download: about 46 KB instead of 6.7 MB. No extra DLLs any more: song names and play/pause/skip now use Windows directly.
- README now says the mod supports Spotify only for now (CaptureApp: leave on "Spotify"; other apps are untested).
- The station's genre in the station list is "Live from Spotify" again by default.
- Upgrading from 1.0.0: replace `Mods\SpotifyRadio.dll`. The two old DLLs in `UserLibs` (`WinRT.Runtime.dll`, `Microsoft.Windows.SDK.NET.dll`) aren't needed any more and can be deleted, unless another mod uses them.

## 1.0.0
First release.
- "Spotify" station on the truck's HiFi: plays the Spotify desktop app through the in-cab radio (radio filter, cab position, game volume).
- Song and artist on the stereo's display.
- Spotify is turned down in the Windows Volume Mixer while the station plays (no double audio) and restored afterwards, also after a crash.
- Pick Spotify = play, pick again = skip, radio off / other station = pause, pause menu = pause and resume.
- Settings: StationName, CaptureApp, PauseOnGamePause, PlaybackMode, VerboseLog.
