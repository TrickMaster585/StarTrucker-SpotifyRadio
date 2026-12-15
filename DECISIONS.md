# Spotify Radio: decisions (read before every build)

One line per DECIDED row on the tracker (tab "Spotify Radio v1"): the
rule, then its row. Built Dec 13 2026 from rows 30, 31, 33, 34, 39, 43.
When a later row replaces an earlier one, only the current rule is
listed, with "(replaces N)". Add a line every time the user decides
something.

## 1.1.0
- Focus hand-back: when the game window loses focus (alt-tab, minimised, not the active window; exclusive full screen AND windowed / borderless), the mod lets go: the app's Volume Mixer level goes back to normal and it plays on the PC speakers, with no radio feed meanwhile (no double audio). Focus back = the radio takes over again (duck on). Every music app, not just Spotify; volume still restored on quit / crash. (30, 38)
- Any media app shows in the in-game 'Radio Music App' list: the known apps PLUS any other app playing sound right now or shown in Windows' media controls, by its own name; picking it works like a known app (capture, song name if reported, play / pause / skip, duck + restore, focus hand-back). Not listed: the game itself, Windows system sounds, voice / chat apps unless they have a media session. (31)
- Not invasive: listing only reads app NAMES; nothing is captured, ducked or controlled until the player picks that one app; no networking, no login, no admin rights, no installs, no changes to the app's settings; only the app name is saved (CaptureApp); the app's Volume Mixer level is always put back (station off, app switch, focus loss, quit, crash). (31)
- Our station sounds exactly like the game's own radio as you move: quieter in the airlock, quieter again outside, muffled in the suit, by going through the game's own path. (39)
- Our station follows the game's own Settings > Audio > Custom Radio Filter row, live: Off = full sound like the built-in stations (their speaker settings, put back on release); On = the game's old-radio sound, like its own custom stations. Default = follow the game; RadioFilter in the cfg stays only as a hidden override (Game / On / Off). Our 'Radio Music App' row is its own row below the game's Custom Radio Filter row. (48, 52)
- Our station is matched to the game's built-in station loudness (-12 LUFS, measured from the game's own songs) by an automatic level match + limiter; LevelMatch=false turns it off. The level check passes only within 1 dB of the built-in station. (user, Dec 14, 58)
- Radio off = Pause, radio on / picking the station = Play, as in 1.0 (PlayWhenTunedIn: Play if not playing): radio on and picking the station always play. Picking the station again while it is on = its ReselectStationInList action (default Next) AND Play, unless that action is Pause or PlayPause (then only that). Every play / pause the mod sends is an explicit Play or Pause (never the app's toggle), sent only when the app reads otherwise, checked after a short settle and retried once (the old app's Pause at an app switch too; at quit one Pause, so quitting isn't held up); a song change (Changing) is read again, not taken for paused; once the app reads as wanted, a flip is corrected only when it is the mod's own opposite command landing late: a pause / play the player makes is left alone. The SELFTEST does 3+ quick off / ons in a row and checks the music plays after each. (user, Dec 15, 69; replaces 57: the "you paused it yourself, stays paused within 10 s" rule is dropped, it misfired after a lost Play)

## Versions
- 1.1.0 = any music app (rows 23, 30, 31) + the fixes from the Dec 13 test. No stereo knobs / keys in 1.1: they stay the game's own. (33)
- Version 2 (2.0.0) = everything from 1.0.x and 1.1.x, plus the Silver Bell Aux-Link module and working VOLUME + TUNING knobs and PLAY / STOP keys. (33)
- No 1.2.0 back-port of knobs / keys (row 25 dropped). (34; replaces 25)
- In version 2 the stereo's own knobs and keys work for everyone, free; the Aux-Link module ($400 in the cab customization) only adds its own extras (back / play-pause / skip in one spot, its display, lights, look). Nobody has to buy the module to use the radio properly. (34)

## How we build
- Spotify Radio follows the same build loop as More Upgrades: CLAUDE.md, STANDARDS.md, DECISIONS.md, scripts\install (build, checks, copy to Mods, hash check); sub-agents per group, checks after each group, a fresh review pass, build report with merge danger, test list + report in the tracker. (43)
