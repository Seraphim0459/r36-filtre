# Removes the VB-CABLE driver that install_cable.ps1 installed. Run by the uninstaller as administrator,
# only when r36-filter-state\cable-by-r36 exists (a cable the user already had is left alone).
$ErrorActionPreference = 'Continue'
$log = Join-Path $PSScriptRoot 'r36-filter-state\remove_cable.log'
Start-Transcript -LiteralPath $log -Force | Out-Null
$drivers = Get-CimInstance Win32_PnPSignedDriver | Where-Object { $_.DeviceName -eq 'VB-Audio Virtual Cable' }
foreach ($d in $drivers) {
    pnputil /remove-device $d.DeviceID /subtree
    if ($d.InfName -like 'oem*.inf') { pnputil /delete-driver $d.InfName /uninstall /force }
}
Remove-Item -LiteralPath "$env:ProgramFiles\VB\CABLE" -Recurse -Force -ErrorAction SilentlyContinue
if (!(Get-ChildItem -LiteralPath "$env:ProgramFiles\VB" -ErrorAction SilentlyContinue)) {
    Remove-Item -LiteralPath "$env:ProgramFiles\VB" -Force -ErrorAction SilentlyContinue
}
Stop-Transcript | Out-Null
