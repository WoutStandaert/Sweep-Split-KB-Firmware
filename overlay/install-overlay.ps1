# Builds the layer overlay, installs it to %LOCALAPPDATA%\Programs\SweepOverlay,
# makes it start with Windows and starts it. Run it again to update.
# Needs the .NET 10 SDK (winget install Microsoft.DotNet.SDK.10).
param([switch]$NoAutostart)
$ErrorActionPreference = 'Stop'

$dest = Join-Path $env:LOCALAPPDATA 'Programs\SweepOverlay'
$project = Join-Path $PSScriptRoot 'SweepOverlay\SweepOverlay.csproj'

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw '.NET SDK not found. Install it with: winget install Microsoft.DotNet.SDK.10'
}

# The running overlay locks its files.
Get-Process SweepOverlay -ErrorAction SilentlyContinue | Stop-Process -Force
# Stop the old Python overlay too, if it's running.
Get-CimInstance Win32_Process -Filter "Name='pythonw.exe' or Name='python.exe'" |
    Where-Object CommandLine -like '*layer_overlay*' |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force }
Start-Sleep -Milliseconds 300

dotnet publish $project -c Release -o $dest --nologo -v quiet
if ($LASTEXITCODE) { throw 'build failed' }

$exe = Join-Path $dest 'SweepOverlay.exe'
if (-not $NoAutostart) { Start-Process $exe -ArgumentList '--autostart', 'on' -Wait }
Start-Process $exe
Write-Host "Installed to $dest and started."
