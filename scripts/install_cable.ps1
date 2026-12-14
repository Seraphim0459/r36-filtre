# Makes sure a virtual microphone called "R36 Filtreli Mikrofon" exists, and reports the result in
# r36-filter-state\cable.txt as "ok", "missing" or "error: ...". The app reads that file.
#   -Check : only look, change nothing.
# Without -Check: if no VB-Audio virtual cable is present, download VB-CABLE from its official site
# and run its own setup (VB-Audio's licence does not allow shipping the driver inside our installer,
# but lets users install it from vb-audio.com). Then rename the cable's microphone end.
param([switch]$Check)

$ErrorActionPreference = 'Stop'
$name = 'R36 Filtreli Mikrofon'
$download = 'https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack46.zip'
$stateDir = Join-Path $PSScriptRoot 'r36-filter-state'
$null = New-Item -ItemType Directory -Path $stateDir -Force
$state = Join-Path $stateDir 'cable.txt'

function Find-Microphone([string]$Pattern) {
    Get-PnpDevice -Class AudioEndpoint -Status OK -ErrorAction SilentlyContinue |
        Where-Object { $_.FriendlyName -match $Pattern -and $_.InstanceId -like '*{0.0.1.*' } | Select-Object -First 1
}
function Wait-Microphone([string]$Pattern, [int]$Seconds) {
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    do {
        $found = Find-Microphone $Pattern
        if ($found) { return $found }
        Start-Sleep -Seconds 1
    } while ([DateTime]::UtcNow -lt $deadline)
}

try {
    # Windows numbers a device that is installed a second time: "CABLE Output (2- VB-Audio Virtual Cable)".
    $named = "^$([regex]::Escape($name)) \((\d+- )?VB-Audio"
    if (Find-Microphone $named) { Set-Content -LiteralPath $state -Value 'ok'; return }
    if ($Check) { Set-Content -LiteralPath $state -Value 'missing'; return }

    # A cable that still has its factory name is free to take; one the user renamed is left alone.
    $factory = '^(CABLE Output|Hi-Fi Cable Output) \((\d+- )?VB-Audio'
    $cable = Find-Microphone $factory
    if (!$cable) {
        $folder = Join-Path $env:TEMP 'r36-vbcable'
        Remove-Item -LiteralPath $folder -Recurse -Force -ErrorAction SilentlyContinue
        $null = New-Item -ItemType Directory -Path $folder
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        $zip = Join-Path $folder 'vbcable.zip'
        (New-Object Net.WebClient).DownloadFile($download, $zip)
        Expand-Archive -LiteralPath $zip -DestinationPath $folder
        # VB-Audio's own setup window: it asks for administrator rights and has an "Install Driver" button.
        # Do not wait for that window to be closed: it stays open with a "please reboot" message. Watch
        # for the new microphone instead, and carry on the moment Windows shows it.
        $vbSetup = Start-Process -FilePath (Join-Path $folder 'VBCABLE_Setup_x64.exe') -Verb RunAs -PassThru
        $deadline = [DateTime]::UtcNow.AddMinutes(10)
        $closedAt = $null
        while (!($cable = Find-Microphone $factory) -and [DateTime]::UtcNow -lt $deadline) {
            Start-Sleep -Seconds 1
            $closed = $true
            try { $closed = $vbSetup.HasExited } catch { $closed = $false }  # an elevated process may not be readable
            if ($closed -and !$closedAt) { $closedAt = [DateTime]::UtcNow }
            if ($closedAt -and ([DateTime]::UtcNow - $closedAt).TotalSeconds -gt 30) { break }  # closed without installing
        }
        if (!$cable) { throw 'Sanal kablo görünmedi. Bilgisayarı yeniden başlatıp Kurulum''a tekrar bas.' }
        # We installed it, so our uninstaller removes it again (remove_cable.ps1). A cable the user had before stays.
        Set-Content -LiteralPath (Join-Path $stateDir 'cable-by-r36') -Value 'VB-CABLE'
    }

    $endpoint = $cable.InstanceId -replace '^SWD\\MMDEVAPI\\', ''
    $packaged = Join-Path $PSScriptRoot 'r36_live\r36_live.exe'
    if (Test-Path -LiteralPath $packaged) { & $packaged --rename $endpoint $name }
    else { & python.exe (Join-Path $PSScriptRoot 'r36_live.py') --rename $endpoint $name }
    if (!(Wait-Microphone $named 15)) { throw 'Mikrofonun adı değiştirilemedi.' }
    Set-Content -LiteralPath $state -Value 'ok'
} catch {
    Set-Content -LiteralPath $state -Value "error: $($_.Exception.Message)" -Encoding utf8
}
