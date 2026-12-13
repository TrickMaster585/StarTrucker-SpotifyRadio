# Spotify Radio: one-command install (CLAUDE.md, steps c and e).
#   version check -> build (0 warnings) -> offline checks -> known-FAIL gate -> Mods holds only Spotify Radio
#   -> copy to Mods\SpotifyRadio.dll -> hash check -> VerboseLog on -> "INSTALLED vX.Y.Z"
# Usage (from the repo root):
#   scripts\install                  build, check, install
#   scripts\install -DryRun          build + check only; the game folder is not touched
#   scripts\install -DevRun          install a TEST build even while known in-game FAILs are open (the test must prove them)
#   scripts\install -CheckLog        read the game's Latest.log from that test and close every known FAIL it shows as PASS
#   scripts\install -AcceptKnownFail "key"   the USER OKs shipping one known FAIL ("all" = every open one)
#   scripts\install -MoveOtherMods   move other mods' DLLs from Mods to Mods_disabled instead of stopping
# GATE (STANDARDS 2): a known in-game FAIL (checks\known-fails.json) blocks a normal install until a test run
# shows it PASS, or the user OKs shipping it.
# Stops at the first failure and says why. Never closes the game: the DLL is locked while it runs.
param([switch]$DryRun, [switch]$DevRun, [switch]$CheckLog, [string]$AcceptKnownFail = "", [switch]$MoveOtherMods)
$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
Set-Location $repo
$proj = Join-Path $repo "Star Trucker\Star Trucker.csproj"
$dll = Join-Path $repo "Star Trucker\bin\Release\net6.0\SpotifyRadio.dll"

function Stop-Install($why) { Write-Host "NOT INSTALLED: $why" -ForegroundColor Red; exit 1 }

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
    $log = Join-Path $game "MelonLoader\Latest.log"
    if (-not (Test-Path $log)) { Stop-Install "no Latest.log in the game's MelonLoader folder" }
    $lines = Get-Content $log -Encoding UTF8
    if (-not ($lines | Select-String -SimpleMatch "Spotify Radio $ver ready" -Quiet)) { Stop-Install "Latest.log is not from Spotify Radio v$ver (run the game once with this build first)" }
    $installed = Join-Path $mods "SpotifyRadio.dll"
    if (Test-Path $installed) {
        $h = (Get-FileHash $installed).Hash.ToLower()
        $stamp = $lines | Select-String -Pattern "Spotify Radio $([regex]::Escape($ver)) ready.*build ([0-9a-f]{8,})" | Select-Object -Last 1
        if ($stamp -and -not $h.StartsWith($stamp.Matches[0].Groups[1].Value)) { Stop-Install "Latest.log is from another $ver build (build $($stamp.Matches[0].Groups[1].Value), installed $($h.Substring(0,12)))" }
        if ((Get-Item $log).LastWriteTime -lt (Get-Item $installed).LastWriteTime) { Stop-Install "Latest.log is older than the installed DLL: play a test run with this build first" }
    }
    $when = (Get-Item $log).LastWriteTime.ToString("yyyy-MM-dd HH:mm")
    $results = @{}
    foreach ($m in ($lines | Select-String -Pattern 'SELFTEST (PASS|FAIL) ([A-Za-z0-9_.-]+)')) { $results[$m.Matches[0].Groups[2].Value] = $m.Matches[0].Groups[1].Value } # last line per key wins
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
    Write-Host "known FAILs still open: $((Get-OpenFails $doc).Count)   (checks\known-fails.json updated)"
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

# ---- 1. build: clean compile, 0 warnings (never let msbuild copy into the game: this script does it) ----
Write-Host "== build v$ver"
$out = dotnet build $proj -c Release -p:CopyToGame=false --no-incremental -nologo 2>&1
$code = $LASTEXITCODE
$errs = @($out | Select-String -Pattern ": error " | ForEach-Object { $_.Line.Trim() } | Select-Object -Unique)
$warns = @($out | Select-String -Pattern ": warning " | ForEach-Object { $_.Line.Trim() } | Select-Object -Unique)
$errs + $warns | Select-Object -First 20 | ForEach-Object { Write-Host "   $_" }
if ($code -ne 0) { Stop-Install "build failed" }
if ($warns.Count -gt 0) { Stop-Install "build has $($warns.Count) warning(s); fix them first" }
if (-not (Test-Path $dll)) { Stop-Install "build output missing: $dll" }
$fileVer = (Get-Item $dll).VersionInfo.FileVersion
if (-not $fileVer.StartsWith($ver)) { Stop-Install "built DLL says $fileVer, expected $ver" }
Write-Host "   0 warnings, 0 errors, DLL $fileVer"

# ---- 2. offline checks (read-only: no Volume Mixer change, no media command) ----
Write-Host "== offline checks"
dotnet run --project tools\OfflineChecks\OfflineChecks.csproj -c Release -nologo -v q
if ($LASTEXITCODE -ne 0) { Stop-Install "offline checks failed (see above)" }

$openFails = Get-OpenFails (Read-KnownFails)
$hash = (Get-FileHash $dll).Hash.ToLower()
if ($DryRun) {
    Write-Host "DRY RUN OK v$ver (built + checked; game folder not touched)  sha256 $hash" -ForegroundColor Yellow
    if ($openFails.Count -gt 0) { Write-Host "   note: $($openFails.Count) known in-game FAIL(s) still open: a normal install is blocked until a test run passes them (STANDARDS 2)" -ForegroundColor Yellow }
    exit 0
}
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
Write-Host "   Mods\SpotifyRadio.dll  sha256 $hash"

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
if ($DevRun) { Write-Host "TEST RUN INSTALLED v$ver ($branch $commit$dirty): $($openFails.Count) known FAIL(s) to prove; afterwards: scripts\install -CheckLog" -ForegroundColor Yellow }
else { Write-Host "INSTALLED v$ver ($branch $commit$dirty)" -ForegroundColor Green }
