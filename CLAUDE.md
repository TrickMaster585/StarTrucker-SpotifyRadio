# Spotify Radio: how we build (CLAUDE.md)

The user does two things: says which tracker rows to build, and tests in
game. Everything below is Claude Code's job, every build, without asking.
(Same loop as More Upgrades; tracker "Spotify Radio v1" row 43.)

## The plan

- Tracker "Star Trucker Mods" (Claude Sheet), tab "Spotify Radio v1"
  (1.x, station only) and tab "Spotify Radio v2" (2.x, Aux-Link module):
  A Task / B Status / C Details. Status: Done / In progress / Future.
  Never move, renumber or delete rows; append below the last row (re-read
  the next free row first: the tracker is edited live, and a write can be
  refused with "base is not the revision": re-read, then write again).
- Nothing is DECIDED until the user says so. Decided rules: DECISIONS.md.
  Standards the review checks against: STANDARDS.md.
- Code: 1.x lives in this worktree (E:\Projects\Star Trucker\SpotifyRadio-1.1,
  branch v1.1). Version 2 lives on its own branch: never touch it from here.

## The loop, every build

a. Read the rows you were given, DECISIONS.md and STANDARDS.md. If
   ANYTHING is unclear, ask the user before coding: short questions, one
   at a time. Before designing a feature, check how the vanilla game
   already does it (research/ dumps, xrefs, the game's own log lines) and
   copy that (STANDARDS 3).
b. Split the work into small groups. Give each group to its own sub-agent
   (Sonnet for plain work, Opus for hard debugging or game research), so
   no session gets long and sloppy. Groups that touch the same files run
   one after another; independent groups may run side by side in git
   worktrees. One commit per group, unless the user said not to commit:
   then groups run one after another in this worktree and the diff is the
   record.
c. After each group: `scripts\install -DryRun` (builds both builds with 0
   warnings: the release build players download, with no test code, and
   the test build with every SELFTEST; version check, offline checks; the
   game folder is not touched). A group is done only when that passes.
d. REVIEW PASS: a fresh sub-agent that did NOT write the code.
   - Spec review: for every tracker row in the build, did we build exactly
     what it says? Anything over scope, under scope or missing?
   - Standards review: the whole diff against STANDARDS.md.
   - Words review: every word the player sees (station list name + genre,
     stereo display, Settings row + choices, README / Nexus text) and every
     log line the user reads: useful to a new player, one name per thing.
   Fix what it finds, then review again until it comes back clean.
e. Build report (below), then `scripts\install` so the user can test.
   A known in-game FAIL from the last test (checks\known-fails.json)
   blocks a normal install until a test run shows it PASS
   (`scripts\install -DevRun`, play, quit, then `scripts\install -CheckLog`)
   or the user OKs shipping it (`-AcceptKnownFail "key"`). `scripts\install`
   and `-DevRun` install the test build. Before publishing, the release
   build gets a quick in-game check (`scripts\install -Release`): it is not
   the exact file tested.
f. Write the build report AND the in-game test list into the tracker
   (new rows below the last row of the tab), never only in the terminal.
   Then tell the user it's ready.

## Build report

For each change:
- what changed (tracker row);
- proof it works: an offline check, or log lines / a SELFTEST line that
  reads what the PLAYER hears or sees (STANDARDS 1);
- one-way or two-way door;
- blast radius: small / big;
- merge danger: which files it touches that version 2 (or main) also
  changes, and how hard that merge will be (low / medium / high).
Plus: the installed DLL's sha256, the offline-check result, and anything
left open.

One-way doors wait for the user's yes BEFORE you build them: renaming or
removing a MelonPreferences key, changing the restore-volume file format,
anything that could leave the user's Windows audio changed, publishing
(GitHub / Nexus), deleting tracker rows.

## In-game test list

Short numbered steps in the order to do them in game. Each step says what
the user should SEE / HEAR (PASS) and, where it helps, the log line that
proves it. It goes into the tracker as its own row ("vX.Y.Z in-game test
checklist"), status Future, BEFORE you say the build is ready. Keep the
older lists; never edit them.

## Selftests (in game)

With VerboseLog on, the mod writes `SELFTEST PASS <key>: ...` or
`SELFTEST FAIL <key>: ...` to MelonLoader\Latest.log. `scripts\install
-CheckLog` reads them and updates checks\known-fails.json. A selftest
judges what the player hears or sees (audio samples on the game's
speaker, the text on the stereo display), never only our own variables.

## Effort

Sub-agent effort = what the task needs. MEDIUM by default. HIGH only for
hard work: debugging a repeat FAIL, reading unknown game code, the review
pass, and save / money / one-way-door changes. NEVER low. List the effort
used for each helper in the build report. (More Upgrades row 513)

## After the user's test

A retro row on the tracker. Every repeat bug becomes a check (an offline
check or an in-game SELFTEST), not a note to remember; every new in-game
FAIL goes into checks\known-fails.json. A new standard goes into
STANDARDS.md; a new decision into DECISIONS.md.

## Machine and safety

- Build with `-p:CopyToGame=false` (or just use scripts\install): a plain
  build copies into the game's Mods folder.
- The game locks Mods\SpotifyRadio.dll while it runs: never close the
  game; install when it is shut.
- Mods holds only Spotify Radio for our tests; other mods wait in
  Mods_disabled. VerboseLog stays on during testing.
- Never commit, push, tag or publish unless the user asks for that step.
- Never touch the More Upgrades repo, the Performance mod or the v2 branch
  from here.
