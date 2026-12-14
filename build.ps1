# Builds dist\R36 Filtre Kurulum.exe from source.
# Needs: Python 3.12 with numpy and PyInstaller, and Inno Setup 6 (winget install JRSoftware.InnoSetup).
# The C# compiler used for the window ships with Windows (.NET Framework 4).
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$pkg = Join-Path $root 'build\pkg'
Remove-Item -LiteralPath (Join-Path $root 'build') -Recurse -Force -ErrorAction SilentlyContinue
$null = New-Item -ItemType Directory -Path "$pkg\outputs", "$pkg\work"

python "$root\filter\r36_aec.py"                      # the filter's self-check
if ($LASTEXITCODE) { throw 'Filter self-check failed.' }

$ErrorActionPreference = 'Continue'                  # PyInstaller logs to stderr
python -m PyInstaller --log-level ERROR --noconfirm --onedir --console --name r36_live --exclude-module scipy `
    --distpath "$pkg\work" --workpath "$root\build\pyi" --specpath "$root\build\pyi" "$root\filter\r36_live.py"
$ErrorActionPreference = 'Stop'
if (!(Test-Path "$pkg\work\r36_live\r36_live.exe")) { throw 'PyInstaller build failed.' }

& "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /optimize+ /codepage:65001 "/win32icon:$root\src\r36.ico" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll "/out:$pkg\outputs\R36 Filtre.exe" "$root\src\R36Filtre.cs"
if ($LASTEXITCODE) { throw 'App build failed.' }
Copy-Item "$root\scripts\*.ps1" "$pkg\work"

$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (!$iscc) { throw 'Inno Setup 6 was not found.' }
& $iscc /Q "$root\setup.iss"
if ($LASTEXITCODE) { throw 'Setup build failed.' }
Get-Item "$root\dist\R36 Filtre Kurulum.exe" | Select-Object Name, @{n='MB';e={[math]::Round($_.Length/1MB,1)}}
