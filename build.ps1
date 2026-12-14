# Builds dist\R36 Filtre Kurulum.exe from source.
# Needs: Inno Setup 6 (winget install JRSoftware.InnoSetup).
# The C# compiler used for the app ships with Windows (.NET Framework 4).
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$pkg = Join-Path $root 'build\pkg'
Remove-Item -LiteralPath (Join-Path $root 'build') -Recurse -Force -ErrorAction SilentlyContinue
$null = New-Item -ItemType Directory -Path "$pkg\outputs"
$exe = "$pkg\outputs\R36 Filtre.exe"

& "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /optimize+ /codepage:65001 `
    "/win32icon:$root\src\r36.ico" /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Management.dll `
    /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll "/out:$exe" "$root\src\*.cs"
if ($LASTEXITCODE) { throw 'App build failed.' }
& $exe --selftest | Write-Host        # the filter's self-check (the pipe makes PowerShell wait for it)
if ($LASTEXITCODE) { throw 'Filter self-check failed.' }

$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (!$iscc) { throw 'Inno Setup 6 was not found.' }
& $iscc /Q "$root\setup.iss"
if ($LASTEXITCODE) { throw 'Setup build failed.' }
Get-Item "$root\dist\R36 Filtre Kurulum.exe" | Select-Object Name, @{n='MB';e={[math]::Round($_.Length/1MB,1)}}
