param([ValidateSet('Start', 'Stop', 'Run')][string]$Mode = 'Start')

# Starts, supervises and stops the filter (r36_live).
#   Start : launch a hidden copy of this script in Run mode and return.
#   Run   : keep the filter running until asked to stop. If the headset is unplugged the filter
#           exits; this waits for the headset to come back and starts it again.
#   Stop  : ask the running copy to stop.
# State for the app lives in r36-filter-state: "ready" while the filter is running, "waiting" while
# the headset is missing, "stop" to request a stop.

$ErrorActionPreference = 'Stop'
$stateDir = Join-Path $PSScriptRoot 'r36-filter-state'
$null = New-Item -ItemType Directory -Path $stateDir -Force
$ready = Join-Path $stateDir 'ready'
$waiting = Join-Path $stateDir 'waiting'
$stop = Join-Path $stateDir 'stop'
$settings = Join-Path $PSScriptRoot 'audio_settings.ps1'

# The active audio endpoints, read from the registry (the same data the Sound control panel shows;
# asking the PnP service instead takes seconds per device).
function Get-Endpoints {
    $root = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio'
    foreach ($flow in 0, 1) {
        foreach ($key in Get-ChildItem -LiteralPath (Join-Path $root @('Render', 'Capture')[$flow]) -ErrorAction SilentlyContinue) {
            if ($key.GetValue('DeviceState') -ne 1) { continue }          # 1 = active (present and enabled)
            $properties = $key.OpenSubKey('Properties')
            if (!$properties) { continue }
            [pscustomobject]@{
                Id       = "{0.0.$flow.00000000}.$($key.PSChildName.ToUpper())"
                Flow     = $flow
                Name     = [string]$properties.GetValue('{a45c254e-df1c-4efd-8020-67d146a850e0},2')   # "Mikrofon"
                Driver   = [string]$properties.GetValue('{b3f8fa53-0004-438e-9003-51a46e139bfc},6')   # "USB Audio Device"
                Hardware = [string]$properties.GetValue('{b3f8fa53-0004-438e-9003-51a46e139bfc},2')   # "{1}.USB\VID_...&PID_..."
            }
        }
    }
}

# Fills $headphone, $headsetMic (the R36's two ends) and $cableIn, $windowsInput (the virtual cable).
function Find-Devices {
    $endpoints = @(Get-Endpoints)
    # The R36 Drop's USB dongle is a C-Media chip with this hardware id. Other hardware revisions
    # may differ, so fall back to the generic name Windows gives such chips.
    $headset = @($endpoints | Where-Object { $_.Hardware -match 'VID_0D8C&PID_0012' })
    if (!$headset) { $headset = @($endpoints | Where-Object { $_.Driver -like '*USB Audio Device*' }) }
    $script:headphone = ($headset | Where-Object Flow -eq 0 | Select-Object -First 1).Id
    $script:headsetMic = ($headset | Where-Object Flow -eq 1 | Select-Object -First 1).Id
    # The cleaned microphone goes out through the virtual cable that install_cable.ps1 named
    # "R36 Filtreli Mikrofon". The filter plays into the other end of that same cable.
    $cableMic = $endpoints | Where-Object { $_.Flow -eq 1 -and $_.Name -like 'R36 Filtreli Mikrofon*' -and $_.Driver -like 'VB-Audio*' } |
        Select-Object -First 1
    $script:windowsInput = $cableMic.Id
    $script:cableIn = if ($cableMic) {
        ($endpoints | Where-Object { $_.Flow -eq 0 -and $_.Driver -eq $cableMic.Driver -and $_.Name -notmatch '16\s*ch' } |
            Select-Object -First 1).Id
    }
}

function Restore-Microphone {
    # When the filter is off, Windows should not keep pointing at the (now silent) virtual microphone.
    if (!$windowsInput -or !$headsetMic) { return }
    $routes = & $settings -Action Read
    if ($routes -imatch [regex]::Escape($windowsInput)) {
        & $settings -Action Select -Microphone $headsetMic | Out-Null
    }
}

function Write-Log([string]$Text) {
    Add-Content -LiteralPath (Join-Path $stateDir 'control.log') -Value "$([DateTime]::Now.ToString('yyyy-MM-dd HH:mm:ss')) $Text"
}

Find-Devices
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
    Remove-Item -LiteralPath $ready, $waiting, $stop -Force -ErrorAction SilentlyContinue
    if (!$cableIn -or !$windowsInput) { throw 'The "R36 Filtreli Mikrofon" virtual microphone is not installed.' }
    $failures = 0
    while (!(Test-Path -LiteralPath $stop)) {
        Find-Devices
        if (!$headphone -or !$headsetMic -or !$cableIn -or !$windowsInput) {
            # Unplugged (or the cable went away): wait for it to come back.
            if (!(Test-Path -LiteralPath $waiting)) { Set-Content -LiteralPath $waiting -Value 'waiting'; Write-Log 'Waiting for the headset.' }
            Start-Sleep -Seconds 2
            continue
        }
        Remove-Item -LiteralPath $waiting -Force -ErrorAction SilentlyContinue
        Restore-Microphone
        # The packaged filter needs no Python; the script form is for development.
        $filterArguments = @('--usb-out', $headphone, '--usb-mic', $headsetMic, '--cable-in', $cableIn,
                             '--ready-file', ('"{0}"' -f $ready), '--stop-file', ('"{0}"' -f $stop))
        $packaged = Join-Path $PSScriptRoot 'r36_live\r36_live.exe'
        if (Test-Path -LiteralPath $packaged) {
            $program = $packaged
        } else {
            $program = (Get-Command python.exe).Source
            $filterArguments = @('-u', ('"{0}"' -f (Join-Path $PSScriptRoot '..\filter\r36_live.py'))) + $filterArguments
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
        if (Test-Path -LiteralPath $ready) {
            $failures = 0
            & $settings -Action Select -Microphone $windowsInput | Out-Null
            $worker.WaitForExit()
        } elseif (!$worker.HasExited) {
            $worker.Kill()       # hung while opening the audio devices
        }
        Remove-Item -LiteralPath $ready -Force -ErrorAction SilentlyContinue
        if (Test-Path -LiteralPath $stop) { break }
        # The filter ended by itself: the headset was unplugged, or the audio devices changed.
        Restore-Microphone
        $failures++
        Write-Log "The filter stopped (attempt $failures); starting it again."
        # ponytail: gives up after 5 failed starts in a row so a broken audio setup cannot loop
        # forever; a successful start resets the count.
        if ($failures -ge 5) { throw 'The filter could not be started.' }
        Start-Sleep -Seconds 2
    }
} catch {
    Write-Log "$_"
} finally {
    if ($ownsLock) {
        if ($worker -and !$worker.HasExited) {
            Set-Content -LiteralPath $stop -Value 'stop'
            if (!$worker.WaitForExit(5000)) { $worker.Kill() }
        }
        Find-Devices
        Restore-Microphone
        Remove-Item -LiteralPath $ready, $waiting -Force -ErrorAction SilentlyContinue
        $mutex.ReleaseMutex()
    }
    $mutex.Dispose()
}
