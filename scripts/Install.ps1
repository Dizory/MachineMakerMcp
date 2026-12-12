#requires -Version 7.3
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$target = Join-Path $env:LOCALAPPDATA 'MachineMakerMcp/launcher'
Push-Location "$PSScriptRoot/.."
try {
    dotnet restore src/Launcher --locked-mode
    dotnet publish src/Launcher -c Release --no-restore -o $target
    dotnet "$target/Launcher.dll" --update-only
    Write-Output "Launcher: $target/Launcher.dll"
} finally {
    Pop-Location
}
