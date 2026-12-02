$setup = (Get-Item "out/installer/Remindly_$env:PACKAGE_VERSION.exe").FullName
$dir = "$env:RUNNER_TEMP\RemindlyInstalled"
$data = "$env:RUNNER_TEMP\installer-data"
# Isolate installer tests from live GitHub updates. Setup relaunches with the default
# data directory, so seed both disposable runner profiles before starting either copy.
foreach ($profile in @($data, (Join-Path $env:LOCALAPPDATA 'Remindly'))) {
  New-Item -ItemType Directory -Path $profile -Force | Out-Null
  '{"settings":{"updateAutoCheck":false}}' | Set-Content (Join-Path $profile 'remindly-data.json') -Encoding utf8
}
function Running { @(Get-Process -Name Remindly -ErrorAction SilentlyContinue).Count -gt 0 }
# Waits for THIS process only (Start-Process -Wait would also wait for the Remindly that Setup restarts).
function RunAndWait([string]$file, [string[]]$argv, [int]$seconds = 300) {
  $proc = Start-Process $file -ArgumentList $argv -WindowStyle Hidden -PassThru
  if (-not $proc.WaitForExit($seconds * 1000)) { $proc.Kill(); throw "$([IO.Path]::GetFileName($file)) timed out after $seconds s" }
  return $proc.ExitCode
}

# 1. Fresh per-user install
$code = RunAndWait $setup @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/CURRENTUSER', '/NORESTART', "/DIR=$dir", '/TASKS=', "/LOG=$env:RUNNER_TEMP\setup1.log")
if ($code -ne 0) { Get-Content "$env:RUNNER_TEMP\setup1.log" -Tail 60; throw "install failed ($code)" }
if (-not (Test-Path "$dir\Remindly.exe")) { throw "Remindly.exe not installed" }
$marker = (Get-ItemProperty 'HKCU:\Software\Remindly').InstallDir
if ($marker.TrimEnd('\') -ne $dir.TrimEnd('\')) { throw "InstallDir marker '$marker' <> '$dir'" }
Write-Host "installed to $dir"

# 2. Start it (hidden in the tray) and run Setup again: it must detect the running copy,
#    close it, update in the background and start it again.
Start-Process "$dir\Remindly.exe" -ArgumentList @('--tray', '--data-dir', $data) -WindowStyle Hidden | Out-Null
$t = 0; while (-not (Running) -and $t -lt 60) { Start-Sleep 1; $t++ }
if (-not (Running)) { throw "installed Remindly did not start" }
Start-Sleep 5
$before = (Get-Process -Name Remindly | Select-Object -First 1).Id
$code = RunAndWait $setup @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/CURRENTUSER', '/NORESTART', "/DIR=$dir", '/TASKS=', '/REMINDLYUPDATE=1', '/RELAUNCH=tray', "/LOG=$env:RUNNER_TEMP\setup2.log")
Get-Content "$env:RUNNER_TEMP\setup2.log" | Select-String -Pattern 'Remindly' | ForEach-Object { $_.Line }
if ($code -ne 0) { throw "update-while-running failed ($code)" }
if (-not (Select-String -Path "$env:RUNNER_TEMP\setup2.log" -Pattern 'previous Remindly is running' -Quiet)) { throw "Setup did not detect the running copy" }
$t = 0; while (-not (Running) -and $t -lt 60) { Start-Sleep 1; $t++ }
if (-not (Running)) { throw "Setup did not restart Remindly after the update" }
$after = (Get-Process -Name Remindly | Select-Object -First 1).Id
if ($after -eq $before) { throw "Remindly was not restarted (same process $before)" }
Write-Host "update while running: closed pid $before, restarted as pid $after"

# 2b. Profiles (one window per Google ID): a second profile is its own process, the same profile started twice is
#     not, and Setup closes every open profile and reopens the same set.
$base = Join-Path $env:LOCALAPPDATA 'Remindly'
function Count { @(Get-Process -Name Remindly -ErrorAction SilentlyContinue).Count }
function WaitCount([int]$n, [int]$seconds = 90) { $t = 0; while ((Count) -ne $n -and $t -lt $seconds) { Start-Sleep 1; $t++ }; return (Count) -eq $n }
function LogHits([string]$log, [string]$pattern) { if (Test-Path $log) { @(Select-String -Path $log -Pattern $pattern -SimpleMatch).Count } else { 0 } }
'{"version":1,"profiles":[{"id":"default","name":"Personal"},{"id":"work","name":"Work"}]}' | Set-Content (Join-Path $base 'profiles.json') -Encoding utf8
New-Item -ItemType Directory -Path "$base\profiles\work" -Force | Out-Null
'{"settings":{"updateAutoCheck":false}}' | Set-Content "$base\profiles\work\remindly-data.json" -Encoding utf8
if ((Count) -ne 1) { throw "expected the first profile to be running alone, found $(Count) processes" }
Start-Process "$dir\Remindly.exe" -ArgumentList @('--profile', 'work', '--tray') -WindowStyle Hidden | Out-Null
if (-not (WaitCount 2)) { throw "starting the Work profile did not give a second Remindly process (found $(Count))" }
Start-Sleep 5
if (-not (Test-Path "$base\profiles\work\remindly.log")) { throw "the Work profile did not write its own log in its own folder" }
if ((LogHits "$base\profiles\work\remindly.log" 'profile=work') -lt 1) { throw "the Work profile's start-up line does not name the profile" }
# The same profile again: it brings the running window forward and ends; no third process.
$code = RunAndWait "$dir\Remindly.exe" @('--profile', 'work', '--tray') 120
if ($code -ne 0) { throw "second start of the Work profile ended with $code" }
Start-Sleep 3
if ((Count) -ne 2) { throw "starting the Work profile twice changed the process count to $(Count)" }
Write-Host "profiles: Personal and Work run as two processes; a second start of Work does not add one"

$oldIds = @(Get-Process -Name Remindly | ForEach-Object { $_.Id })
$reopenedBefore = LogHits "$base\remindly.log" 'Reopened after the update:'
$code = RunAndWait $setup @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/CURRENTUSER', '/NORESTART', "/DIR=$dir", '/TASKS=', '/REMINDLYUPDATE=1', '/RELAUNCH=tray', "/LOG=$env:RUNNER_TEMP\setup3.log")
if ($code -ne 0) { Get-Content "$env:RUNNER_TEMP\setup3.log" -Tail 60; throw "update with two profiles open failed ($code)" }
if (-not (WaitCount 2 120)) { Get-Content "$base\remindly.log" -Tail 40; throw "after the update $(Count) Remindly processes run; both profiles should be back" }
Start-Sleep 5
$newIds = @(Get-Process -Name Remindly | ForEach-Object { $_.Id })
foreach ($id in $newIds) { if ($oldIds -contains $id) { throw "process $id survived the update" } }
if ((LogHits "$base\remindly.log" 'Reopened after the update:') -le $reopenedBefore) { Get-Content "$base\remindly.log" -Tail 40; throw "the first start after the update did not reopen the noted profiles" }
$line = (Select-String -Path "$base\remindly.log" -Pattern 'Reopened after the update:' -SimpleMatch | Select-Object -Last 1).Line
if ($line -notmatch 'default' -or $line -notmatch 'work') { throw "not both profiles were reopened: $line" }
if ((LogHits "$base\profiles\work\remindly.log" 'Exit: asked to exit') -lt 1) { throw "the Work profile was not asked to save and close by Setup" }
Write-Host "profiles: Setup closed both profiles and reopened the same set — $line"
$workExits = LogHits "$base\profiles\work\remindly.log" 'Exit: asked to exit'

# 3. Uninstall (closes the running copy first)
$unins = Get-ChildItem $dir -Filter 'unins*.exe' | Select-Object -First 1
# The uninstaller copies itself to %TEMP% and returns at once; wait until the files are gone.
$code = RunAndWait $unins.FullName @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART')
$t = 0; while ((Test-Path "$dir\Remindly.exe") -and $t -lt 60) { Start-Sleep 1; $t++ }
Start-Sleep 3
if (Test-Path "$dir\Remindly.exe") { throw "uninstall left Remindly.exe behind" }
if (Running) { throw "uninstall left Remindly running" }
# Both profiles must have been asked to save and close (not ended by force).
if ((LogHits "$base\profiles\work\remindly.log" 'Exit: asked to exit') -le $workExits) { throw "uninstall did not ask the Work profile to save and close" }
Write-Host "uninstall OK"
