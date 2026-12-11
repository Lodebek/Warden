# Rebuilds Warden, installs it to %LOCALAPPDATA%\Warden\app, and (re)starts it.
# Turns on "Start with Windows" the first time.
$ErrorActionPreference = 'Stop'
$app = Join-Path $env:LOCALAPPDATA 'Warden\app'
$exe = Join-Path $app 'Warden.exe'

$running = Get-Process Warden -ErrorAction SilentlyContinue
if ($running) {
    if (Test-Path $exe) { Start-Process $exe -ArgumentList '--exit' -Wait }
    $running | Wait-Process -Timeout 10 -ErrorAction SilentlyContinue
    Get-Process Warden -ErrorAction SilentlyContinue | Stop-Process -Force
}

dotnet publish "$PSScriptRoot\Warden.csproj" -c Release -o $app --nologo
if ($LASTEXITCODE) { throw 'dotnet publish failed' }

$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
if (-not (Get-ItemProperty $run -Name Warden -ErrorAction SilentlyContinue)) {
    Set-ItemProperty $run -Name Warden -Value "`"$exe`""
    'Enabled Start with Windows.'
}

Start-Process $exe
"Warden is running from $app"
