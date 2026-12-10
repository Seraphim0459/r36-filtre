param([ValidateSet('Start', 'Stop', 'Run')][string]$Mode = 'Start')

$ErrorActionPreference = 'Stop'
$stateDir = Join-Path $PSScriptRoot 'r36-filter-state'
$null = New-Item -ItemType Directory -Path $stateDir -Force
$ready = Join-Path $stateDir 'ready'
$stop = Join-Path $stateDir 'stop'
$settings = Join-Path $PSScriptRoot 'audio_settings.ps1'
# Endpoint ids differ per machine and change when the USB plug moves, so look everything up by name.
# ponytail: matches any "USB Audio Device"; match on VID_0D8C if a second generic USB sound card shows up.
$endpoints = @(Get-PnpDevice -Class AudioEndpoint -Status OK -ErrorAction SilentlyContinue)
function Find-Endpoint([string]$Name, [int]$Flow) {
    $found = $endpoints | Where-Object { $_.FriendlyName -like $Name -and $_.InstanceId -like "*{0.0.$Flow.*" } |
        Select-Object -First 1
    if ($found) { $found.InstanceId -replace '^SWD\\MMDEVAPI\\', '' }
}
$headsetMic = Find-Endpoint '*USB Audio Device*' 1
$headphone = Find-Endpoint '*USB Audio Device*' 0
# The cleaned microphone goes out through the virtual cable that install_cable.ps1 named
# "R36 Filtreli Mikrofon". The filter plays into the other end of that same cable.
$cableMic = $endpoints | Where-Object { $_.FriendlyName -like 'R36 Filtreli Mikrofon*' -and $_.InstanceId -like '*{0.0.1.*' } |
    Select-Object -First 1
$windowsInput = $cableIn = $null
if ($cableMic -and $cableMic.FriendlyName -match '\(((\d+- )?VB-Audio[^)]*)\)\s*$') {
    $windowsInput = $cableMic.InstanceId -replace '^SWD\\MMDEVAPI\\', ''
    $driver = "*($($Matches[1]))"
    $cableIn = $endpoints | Where-Object {
        $_.FriendlyName -like $driver -and $_.FriendlyName -notmatch '16\s*ch' -and $_.InstanceId -like '*{0.0.0.*'
    } | Select-Object -First 1 | ForEach-Object { $_.InstanceId -replace '^SWD\\MMDEVAPI\\', '' }
}

function Restore-Microphone {
    # When the filter is off, Windows should not keep pointing at the (now silent) virtual microphone.
    if (!$windowsInput -or !$headsetMic) { return }
    $routes = & $settings -Action Read
    if ($routes -imatch [regex]::Escape($windowsInput)) {
        & $settings -Action Select -Microphone $headsetMic | Out-Null
    }
}

if ($Mode -eq 'Stop') {
    Set-Content -LiteralPath $stop -Value 'stop'
    Restore-Microphone
    return
}
if ($Mode -eq 'Start') {
    Start-Process -FilePath (Get-Process -Id $PID).Path -WindowStyle Hidden -ArgumentList @(
        '-NoProfile', '-ExecutionPolicy', 'RemoteSigned', '-File', ('"{0}"' -f $PSCommandPath), '-Mode', 'Run'
    )
    return
}

$mutex = [Threading.Mutex]::new($false, 'Local\R36MicrophoneFilter')
$ownsLock = $false
$worker = $null
try {
    try { $ownsLock = $mutex.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $ownsLock = $true }
    if (!$ownsLock) { return }
    Remove-Item -LiteralPath $ready,$stop -Force -ErrorAction SilentlyContinue
    Restore-Microphone
    $routes = & $settings -Action Read
    if (!$headphone -or !$headsetMic) { throw 'The R36 USB plug was not found.' }
    if (!$cableIn -or !$windowsInput) { throw 'The "R36 Filtreli Mikrofon" virtual microphone is not installed.' }
    if (($routes -join ' ') -inotmatch [regex]::Escape($headphone)) {
        throw 'The R36 is not the Windows playback device.'
    }
    # The packaged filter needs no Python; the script form is for development.
    $filterArguments = @('--usb-out', $headphone, '--usb-mic', $headsetMic, '--cable-in', $cableIn,
                         '--ready-file', ('"{0}"' -f $ready), '--stop-file', ('"{0}"' -f $stop))
    $packaged = Join-Path $PSScriptRoot 'r36_live\r36_live.exe'
    if (Test-Path -LiteralPath $packaged) {
        $program = $packaged
    } else {
        $program = (Get-Command python.exe).Source
        $filterArguments = @('-u', ('"{0}"' -f (Join-Path $PSScriptRoot 'r36_live.py'))) + $filterArguments
    }
    $workerArguments = @{
        FilePath = $program
        WindowStyle = 'Hidden'
        PassThru = $true
        RedirectStandardOutput = (Join-Path $stateDir 'filter.log')
        RedirectStandardError = (Join-Path $stateDir 'errors.log')
        ArgumentList = $filterArguments
    }
    $worker = Start-Process @workerArguments
    $deadline = [DateTime]::UtcNow.AddSeconds(45)
    while (!(Test-Path -LiteralPath $ready) -and !$worker.HasExited -and [DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 250
    }
    if (!(Test-Path -LiteralPath $ready) -or $worker.HasExited -or (Test-Path -LiteralPath $stop)) {
        throw 'R36 filter was unable to start or was stopped.'
    }
    & $settings -Action Select -Microphone $windowsInput | Out-Null
    $worker.WaitForExit()
} catch {
    Add-Content -LiteralPath (Join-Path $stateDir 'control.log') -Value "$([DateTime]::Now) $_"
} finally {
    if ($ownsLock) {
        if ($worker -and !$worker.HasExited) {
            Set-Content -LiteralPath $stop -Value 'stop'
            if (!$worker.WaitForExit(5000)) { $worker.Kill() }
        }
        Restore-Microphone
        Remove-Item -LiteralPath $ready -Force -ErrorAction SilentlyContinue
        $mutex.ReleaseMutex()
    }
    $mutex.Dispose()
}
