# Changelog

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
