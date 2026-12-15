# Spotify Radio: one-command install (CLAUDE.md, steps c and e).
#   version check -> build both (0 warnings) -> release has no selftest code -> offline checks (test + release sources)
#   -> known-FAIL gate -> Mods holds only Spotify Radio -> copy to Mods\SpotifyRadio.dll -> hash check -> VerboseLog on
#   -> "INSTALLED vX.Y.Z"
# Two builds (row 61): the RELEASE build (bin\Release, what players download: no selftest code) and the TEST build
# (bin\Test, the same mod plus every in-game SELFTEST: what our test runs use).
# Usage (from the repo root):
#   scripts\install                  build, check, install the test build
#   scripts\install -DryRun          build + check both builds only; the game folder is not touched
#   scripts\install -DevRun          install the test build even while known in-game FAILs are open (the test must prove them)
#   scripts\install -Release         install the RELEASE build: the quick in-game check of the file players get, before publishing
#   scripts\install -CheckLog        read the game's Latest.log from that test and close every known FAIL it shows as PASS
#   scripts\install -CheckLog -Log <file>   the same with an older log (MelonLoader\Logs\<date>.log)
#   scripts\install -AcceptKnownFail "key"   the USER OKs shipping one known FAIL ("all" = every open one)
#   scripts\install -MoveOtherMods   move other mods' DLLs from Mods to Mods_disabled instead of stopping
# GATE (STANDARDS 2): a known in-game FAIL (checks\known-fails.json) blocks a normal install until a test run
# shows it PASS, or the user OKs shipping it.
# Stops at the first failure and says why. Never closes the game: the DLL is locked while it runs.
param([switch]$DryRun, [switch]$DevRun, [switch]$Release, [switch]$CheckLog, [string]$Log = "", [string]$AcceptKnownFail = "", [switch]$MoveOtherMods)
$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
Set-Location $repo
$proj = Join-Path $repo "Star Trucker\Star Trucker.csproj"
$dlls = @{ Release = Join-Path $repo "Star Trucker\bin\Release\net6.0\SpotifyRadio.dll"; Test = Join-Path $repo "Star Trucker\bin\Test\net6.0\SpotifyRadio.dll" }

function Stop-Install($why) { Write-Host "NOT INSTALLED: $why" -ForegroundColor Red; exit 1 }
if ($Release -and $DevRun) { Stop-Install "-Release and -DevRun don't go together: -DevRun installs the test build, -Release the release build" }

# Game folder from LocalPaths.props (not in git)
$propsPath = Join-Path $repo "Star Trucker\LocalPaths.props"
if (-not (Test-Path $propsPath)) { Stop-Install "Star Trucker\LocalPaths.props not found (it holds your GamePath)" }
$game = ([xml](Get-Content $propsPath)).Project.PropertyGroup.GamePath
if (-not $game -or -not (Test-Path $game)) { Stop-Install "game folder not found (LocalPaths.props GamePath)" }
$mods = Join-Path $game "Mods"
$disabled = Join-Path $game "Mods_disabled"
$cfgPath = Join-Path $game "UserData\MelonPreferences.cfg"

# ---- version: one number everywhere ----
$ver = (Select-String -Path "Star Trucker\SpotifyRadioMod.cs" -Pattern 'const string Version = "([^"]+)"').Matches[0].Groups[1].Value
$projVer = (Select-String -Path $proj -Pattern '<Version>([^<]+)</Version>').Matches[0].Groups[1].Value
$logVer = (Select-String -Path "CHANGELOG.md" -Pattern '^## +\[?v?([0-9][^ \]]*)' | Select-Object -First 1).Matches[0].Groups[1].Value
if (-not $ver) { Stop-Install "version not found in Star Trucker\SpotifyRadioMod.cs" }
if ($projVer -ne $ver -or $logVer -ne $ver) { Stop-Install "version mismatch: SpotifyRadioMod.cs $ver, csproj $projVer, CHANGELOG top $logVer" }

# ---- known in-game FAILs (STANDARDS 2) ----
$failsPath = Join-Path $repo "checks\known-fails.json"
function Read-KnownFails { if (Test-Path $failsPath) { return (Get-Content $failsPath -Raw -Encoding UTF8 | ConvertFrom-Json) } else { return $null } }
function Save-KnownFails($doc) { [IO.File]::WriteAllText($failsPath, (($doc | ConvertTo-Json -Depth 6) + "`n"), (New-Object Text.UTF8Encoding($false))) }
function Get-OpenFails($doc) { if ($doc) { return @($doc.fails | Where-Object { $_.status -eq "open" }) } else { return @() } }

if ($CheckLog) {
    $doc = Read-KnownFails; if (-not $doc) { Stop-Install "checks\known-fails.json not found" }
    # -Log <file>: an older log of the test run (e.g. MelonLoader\Logs\<date>.log after another game run replaced Latest.log)
    $log = if ($Log) { $Log } else { Join-Path $game "MelonLoader\Latest.log" }
    if (-not (Test-Path $log)) { Stop-Install "log not found: $log" }
    $lines = Get-Content $log -Encoding UTF8
    if (-not ($lines | Select-String -SimpleMatch "Spotify Radio $ver ready" -Quiet)) { Stop-Install "Latest.log is not from Spotify Radio v$ver (run the game once with this build first)" }
    # The release build has no selftests: its log has nothing to read (row 61). The test build says ", test build" in its ready line.
    $ready = $lines | Select-String -SimpleMatch "Spotify Radio $ver ready" | Select-Object -Last 1
    if (-not $ready.Line.Contains(", test build")) {
        Write-Host "This log is from the RELEASE build (no selftest code): there are no selftest lines to read. checks\known-fails.json not changed." -ForegroundColor Yellow
        Write-Host "   For a retest of known FAILs: scripts\install -DevRun (the test build), play, quit, then scripts\install -CheckLog."
        exit 0
    }
    $installed = Join-Path $mods "SpotifyRadio.dll"
    if (Test-Path $installed) {
        $h = (Get-FileHash $installed).Hash.ToLower()
        $stamp = $lines | Select-String -Pattern "Spotify Radio $([regex]::Escape($ver)) ready.*build ([0-9a-f]{8,})" | Select-Object -Last 1
        if ($stamp -and -not $h.StartsWith($stamp.Matches[0].Groups[1].Value)) { Stop-Install "Latest.log is from another $ver build (build $($stamp.Matches[0].Groups[1].Value), installed $($h.Substring(0,12)))" }
        if ((Get-Item $log).LastWriteTime -lt (Get-Item $installed).LastWriteTime) { Stop-Install "Latest.log is older than the installed DLL: play a test run with this build first" }
    } else {
        # Not installed now (taken out for another mod's test): say which build the log is from, so the user can see it.
        $stamp = $lines | Select-String -Pattern "Spotify Radio $([regex]::Escape($ver)) ready.*build ([0-9a-f]{8,})" | Select-Object -Last 1
        Write-Host "   Mods\SpotifyRadio.dll not installed: the log is from build $(if ($stamp) { $stamp.Matches[0].Groups[1].Value } else { '(no build stamp)' })"
    }
    $when = (Get-Item $log).LastWriteTime.ToString("yyyy-MM-dd HH:mm")
    $results = @{}
    # ANY FAIL for a key in the run wins over its PASS lines (a PASS later in the run never hides a FAIL)
    foreach ($m in ($lines | Select-String -Pattern 'SELFTEST (PASS|FAIL) ([A-Za-z0-9_.-]+)')) {
        $k = $m.Matches[0].Groups[2].Value
        if ($results[$k] -ne "FAIL") { $results[$k] = $m.Matches[0].Groups[1].Value }
    }
    foreach ($f in $doc.fails) {
        if (-not $results.ContainsKey($f.key)) { if ($f.status -eq "open") { Write-Host "   NOT TRIED   $($f.key)" -ForegroundColor Yellow }; continue }
        if ($results[$f.key] -eq "FAIL") { $f.status = "open"; $f.proof = "still FAIL in the v$ver test run ($when)"; Write-Host "   STILL FAIL  $($f.key)" -ForegroundColor Red }
        else { if ($f.status -eq "open") { $f.status = "passed"; $f.proof = "PASS in the v$ver test run ($when)" }; Write-Host "   PASS        $($f.key)" -ForegroundColor Green }
    }
    foreach ($k in $results.Keys) {
        if ($results[$k] -eq "FAIL" -and -not ($doc.fails | Where-Object { $_.key -eq $k })) {
            $doc.fails += [pscustomobject]@{ key = $k; rows = ""; from = "v$ver test run ($when)"; status = "open"; proof = "" }
            Write-Host "   NEW FAIL    $k" -ForegroundColor Red
        }
    }
    Save-KnownFails $doc
    Write-Host "known FAILs still open: $(@(Get-OpenFails $doc).Count)   (checks\known-fails.json updated)"
    exit 0
}
if ($AcceptKnownFail) {
    $doc = Read-KnownFails; if (-not $doc) { Stop-Install "checks\known-fails.json not found" }
    $hit = @($doc.fails | Where-Object { $_.status -eq "open" -and ($AcceptKnownFail -eq "all" -or $_.key -eq $AcceptKnownFail) })
    if ($hit.Count -eq 0) { Stop-Install "no open known FAIL named '$AcceptKnownFail'" }
    foreach ($f in $hit) { $f.status = "accepted"; $f.proof = "user OK to ship, $(Get-Date -Format 'yyyy-MM-dd HH:mm')"; Write-Host "   accepted: $($f.key)" }
    Save-KnownFails $doc
}

if (-not $DryRun -and (Get-Process -Name "Star Trucker" -ErrorAction SilentlyContinue)) {
    Stop-Install "the game is running (Mods\SpotifyRadio.dll is locked). Shut the game, then run this again."
}

# ---- 1. build both: clean compile, 0 warnings (never let msbuild copy into the game: this script does it) ----
function Build-Mod($config) {
    Write-Host "== build v$ver ($config)"
    $out = dotnet build $proj -c $config -p:CopyToGame=false --no-incremental -nologo 2>&1
    $code = $LASTEXITCODE
    $errs = @($out | Select-String -Pattern ": error " | ForEach-Object { $_.Line.Trim() } | Select-Object -Unique)
    $warns = @($out | Select-String -Pattern ": warning " | ForEach-Object { $_.Line.Trim() } | Select-Object -Unique)
    $errs + $warns | Select-Object -First 20 | ForEach-Object { Write-Host "   $_" }
    if ($code -ne 0) { Stop-Install "$config build failed" }
    if ($warns.Count -gt 0) { Stop-Install "$config build has $($warns.Count) warning(s); fix them first" }
    $file = $dlls[$config]
    if (-not (Test-Path $file)) { Stop-Install "build output missing: $file" }
    $fileVer = (Get-Item $file).VersionInfo.FileVersion
    if (-not $fileVer.StartsWith($ver)) { Stop-Install "$config DLL says $fileVer, expected $ver" }
    Write-Host "   0 warnings, 0 errors, DLL $fileVer"
}
Build-Mod "Release"
Build-Mod "Test"

# ---- 1b. the release build holds no selftest code; the test build holds the selftests (row 61) ----
# Every log string of the mod is in the DLL as UTF-16, every type / member name as ASCII: neither may say "selftest" in release.
function Find-Text([byte[]]$bytes, [string]$text) {
    $ascii = [Text.Encoding]::ASCII.GetString($bytes); $utf16 = [Text.Encoding]::Unicode.GetString($bytes)
    $utf16odd = if ($bytes.Length -gt 1) { [Text.Encoding]::Unicode.GetString($bytes, 1, $bytes.Length - 1) } else { "" }
    $cmp = [StringComparison]::OrdinalIgnoreCase
    return $ascii.IndexOf($text, $cmp) -ge 0 -or $utf16.IndexOf($text, $cmp) -ge 0 -or $utf16odd.IndexOf($text, $cmp) -ge 0
}
$releaseBytes = [IO.File]::ReadAllBytes($dlls.Release)
if (Find-Text $releaseBytes "selftest") { Stop-Install "the release build contains selftest code (the text 'selftest' is in bin\Release\net6.0\SpotifyRadio.dll): put it under #if SELFTESTS" }
# The test-only types by name too, the list read from the sources (never kept by hand): every type declared inside an
# "#if SELFTESTS" region (whole files included) of the mod, named with its enclosing types (Outer/Inner, found by indentation).
# The release DLL's own type list (read from its metadata by tools\OfflineChecks --types) must hold none of them, by exact name.
function Get-TestOnlyTypes {
    $names = New-Object System.Collections.Generic.SortedSet[string]
    $decl = '^(\s*)(?:\[[^\]]*\]\s*)*(?:(?:public|internal|private|protected|static|sealed|abstract|partial|readonly|unsafe|file|ref|new)\s+)*(?:class|struct|interface|enum|record(?:\s+struct|\s+class)?)\s+([A-Za-z_][A-Za-z0-9_]*)'
    $files = Get-ChildItem -Path (Join-Path $repo "Star Trucker") -Recurse -Filter *.cs | Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' }
    foreach ($f in $files) {
        $stack = New-Object System.Collections.Generic.List[object]   # one entry per open #if: @(isSelftestCondition, inTrueBranch)
        $types = New-Object System.Collections.Generic.List[object]   # enclosing type declarations: @(indent, qualified name)
        foreach ($line in [IO.File]::ReadAllLines($f.FullName)) {
            if ($line -match '^\s*#\s*if\s+(.+)$') { $c = $Matches[1].Trim(); $stack.Add(@(($c -match '^\(?\s*SELFTESTS\s*\)?$'), $true)); continue }
            if ($line -match '^\s*#\s*elif\b') { if ($stack.Count) { $stack[$stack.Count - 1] = @($false, $true) }; continue }
            if ($line -match '^\s*#\s*else\b') { if ($stack.Count) { $e = $stack[$stack.Count - 1]; $stack[$stack.Count - 1] = @($e[0], -not $e[1]) }; continue }
            if ($line -match '^\s*#\s*endif\b') { if ($stack.Count) { $stack.RemoveAt($stack.Count - 1) }; continue }
            if ($line -notmatch $decl) { continue }
            $indent = $Matches[1].Length; $name = $Matches[2]
            while ($types.Count -and $types[$types.Count - 1][0] -ge $indent) { $types.RemoveAt($types.Count - 1) }
            $full = if ($types.Count) { $types[$types.Count - 1][1] + "/" + $name } else { $name }
            $types.Add(@($indent, $full))
            $testOnly = $false; foreach ($e in $stack) { if ($e[0] -and $e[1]) { $testOnly = $true } }
            if ($testOnly) { [void]$names.Add($full) }
        }
    }
    return @($names)
}
$testTypes = @(Get-TestOnlyTypes)
foreach ($must in "SelfTest", "StationLevel", "FilterCheck", "BackOnCheck/Shown") {   # the scan itself works: types known to be test-only are found
    if ($testTypes -notcontains $must) { Stop-Install "the test-only type scan did not find '$must' in an #if SELFTESTS region: the scan in scripts\install.ps1 is broken" }
}
$releaseTypes = @(dotnet run --project tools\OfflineChecks\OfflineChecks.csproj -c Release -v q -- --types $dlls.Release)
if ($LASTEXITCODE -ne 0 -or $releaseTypes -notcontains "SpotifyRadioMod") { Stop-Install "could not list the release build's types (tools\OfflineChecks --types $($dlls.Release))" }
$leaks = @($testTypes | Where-Object { $releaseTypes -contains $_ })
if ($leaks.Count -gt 0) { Stop-Install "the release build contains test-only type(s) $($leaks -join ', ') (declared under #if SELFTESTS; found in bin\Release\net6.0\SpotifyRadio.dll): put them and their uses under #if SELFTESTS" }
Write-Host "   $($testTypes.Count) test-only types (read from the #if SELFTESTS regions) all absent from the release build's $($releaseTypes.Count) types"
if (-not (Find-Text ([IO.File]::ReadAllBytes($dlls.Test)) "SELFTEST PASS ")) { Stop-Install "the test build has no selftests (no 'SELFTEST PASS' in bin\Test\net6.0\SpotifyRadio.dll)" }
Write-Host "   release build: no selftest code; test build: selftests in"

# ---- 2. offline checks (read-only: no Volume Mixer change, no media command) ----
# Test: every check, the selftest code included. Release: the mod's sources compiled as the release build does, and their checks.
foreach ($config in "Test", "Release") {
    Write-Host "== offline checks ($config)"
    dotnet run --project tools\OfflineChecks\OfflineChecks.csproj -c $config -nologo -v q
    if ($LASTEXITCODE -ne 0) { Stop-Install "offline checks ($config) failed (see above)" }
}

$openFails = @(Get-OpenFails (Read-KnownFails))
$hashes = @{}
foreach ($config in "Release", "Test") { $hashes[$config] = (Get-FileHash $dlls[$config]).Hash.ToLower() }
function Show-Builds {
    foreach ($config in "Release", "Test") {
        Write-Host ("   {0,-7} build  {1,9:N0} bytes  sha256 {2}" -f $config.ToLower(), (Get-Item $dlls[$config]).Length, $hashes[$config])
    }
}
if ($DryRun) {
    Show-Builds
    Write-Host "DRY RUN OK v$ver (both builds built + checked; game folder not touched)" -ForegroundColor Yellow
    if ($openFails.Count -gt 0) { Write-Host "   note: $($openFails.Count) known in-game FAIL(s) still open: a normal install is blocked until a test run passes them (STANDARDS 2)" -ForegroundColor Yellow }
    exit 0
}
$build = if ($Release) { "Release" } else { "Test" }
$dll = $dlls[$build]
$hash = $hashes[$build]
if ($openFails.Count -gt 0 -and -not $DevRun) {
    Write-Host "Known in-game FAILs not yet proven fixed (STANDARDS 2):" -ForegroundColor Red
    foreach ($f in $openFails) { Write-Host "   - $($f.key)   (rows $($f.rows))" }
    Stop-Install "$($openFails.Count) known FAIL(s) open. Install a test run (scripts\install -DevRun), play the test, quit, then scripts\install -CheckLog. Or the user OKs one: -AcceptKnownFail `"key`"."
}

# ---- 3. Mods holds only Spotify Radio ----
$others = @(Get-ChildItem $mods -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -ne "SpotifyRadio.dll" })
if ($others.Count -gt 0) {
    if (-not $MoveOtherMods) { Stop-Install "Mods holds other files: $($others.Name -join ', '). Move them to Mods_disabled, or run with -MoveOtherMods." }
    New-Item -ItemType Directory -Force $disabled | Out-Null
    foreach ($o in $others) {
        $dest = Join-Path $disabled $o.Name
        if (Test-Path $dest) { Rename-Item $dest ("{0}.bak-{1}" -f $o.Name, (Get-Date -Format "yyyyMMdd-HHmmss")) }
        Move-Item $o.FullName $dest
        Write-Host "   moved to Mods_disabled: $($o.Name)"
    }
}

# ---- 4. copy + hash check ----
$target = Join-Path $mods "SpotifyRadio.dll"
Copy-Item $dll $target -Force
$h2 = (Get-FileHash $target).Hash.ToLower()
if ($h2 -ne $hash) { Stop-Install "hash mismatch after copy: $target" }
Write-Host "   Mods\SpotifyRadio.dll = the $($build.ToLower()) build, sha256 $hash"

# ---- 5. VerboseLog stays on (backup before the first change) ----
if (Test-Path $cfgPath) {
    $text = [IO.File]::ReadAllText($cfgPath)
    $nl = if ($text.Contains("`r`n")) { "`r`n" } else { "`n" }
    $lines = $text -split "`r?`n", -1
    $inSection = $false; $at = -1
    for ($i = 0; $i -lt $lines.Count; $i++) {
        if ($lines[$i] -match '^\[') { $inSection = ($lines[$i].Trim() -eq '[SpotifyRadio]'); continue }
        if ($inSection -and $lines[$i] -match '^VerboseLog\s*=') { $at = $i; break }
    }
    if ($at -lt 0) { Write-Host "   note: no VerboseLog line under [SpotifyRadio] yet (the game writes it on first start)" -ForegroundColor Yellow }
    elseif ($lines[$at] -match '=\s*false\s*$') {
        Copy-Item $cfgPath ("$cfgPath.bak-before-verbose-{0}" -f (Get-Date -Format "yyyyMMdd-HHmmss"))
        $lines[$at] = "VerboseLog = true"
        [IO.File]::WriteAllText($cfgPath, ($lines -join $nl), (New-Object Text.UTF8Encoding($false)))
        Write-Host "   VerboseLog = true under [SpotifyRadio] (cfg backed up first)"
    }
    else { Write-Host "   VerboseLog already on" }
}

$branch = (git rev-parse --abbrev-ref HEAD 2>$null); $commit = (git rev-parse --short HEAD 2>$null)
$dirty = if (git status --porcelain 2>$null) { " + uncommitted changes" } else { "" }
if ($DevRun) { Write-Host "TEST RUN INSTALLED v$ver, test build ($branch $commit$dirty): $($openFails.Count) known FAIL(s) to prove; afterwards: scripts\install -CheckLog" -ForegroundColor Yellow }
elseif ($Release) { Write-Host "INSTALLED v$ver, RELEASE build ($branch $commit$dirty): the file players get, no selftests. Quick in-game check before publishing." -ForegroundColor Green }
else { Write-Host "INSTALLED v$ver, test build ($branch $commit$dirty)" -ForegroundColor Green }
