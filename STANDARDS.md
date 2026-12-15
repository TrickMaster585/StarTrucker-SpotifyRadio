# Spotify Radio: standards (the review pass checks every diff against this)

Add a line whenever a retro finds a new one (with its tracker row).

1. No false passes. Selftests and checks judge what the player actually
   HEARS or SEES: audio samples on the game's speaker, the text on the
   stereo display, what the Settings menu shows. Never only our own
   variables or a "buffering" flag. A false PASS is worse than a FAIL.
   (rows 40, 41)
2. A known FAIL blocks the install. A FAIL from the last in-game test
   (checks\known-fails.json) blocks scripts\install until a test run
   shows it PASS, or the user OKs shipping it. (rows 41, 43)
3. Vanilla first: copy how the game does it. Before designing anything,
   find what the game already does (its HiFi, RadioPlayer, mixer groups,
   settings rows, display, sounds) and go through the same path, so our
   station behaves like the game's own stations everywhere. (rows 39, 43)
4. Every word on screen is useful to a new player: the station name and
   genre, the stereo display, the Settings row and its choices. A word a
   new player wouldn't understand or act on gets reworded or removed;
   every display line fits the display (15 characters, or scrolls).
   (rows 29, 36, 37)
5. One name per thing. The station, the display, the Settings row and
   the log all name the music app the player picked ("Brave", not
   "Spotify"), and the same thing has the same name everywhere.
   (rows 35-38)
6. Not invasive. Only the app the player picked is captured, ducked or
   controlled; listing apps only reads names. Its Volume Mixer level is
   ALWAYS put back (station off, app switch, game loses focus, quit,
   crash). No networking, no login, no admin rights, no changes to the
   app's own settings; the only thing saved is the app name in the cfg.
   (rows 30, 31)
7. Performance: no stutters. Nothing of ours blocks the game's main
   thread (Windows audio / media calls run on our own threads or are
   cached); nothing allocated every frame; no main-thread job over 1 ms.
   Scans that cost more (process lists, registry) run only when a menu
   opens or on a timer, never every frame. (rows 35, 42)
8. Debug output only with VerboseLog on; the normal log stays short and
   readable. (1.0.x)
9. Test-only code (selftests and what only they use) is compiled only into
   the test build (`#if SELFTESTS`); the release build players download
   holds none of it, and scripts\install checks that. (rows 59, 61)
