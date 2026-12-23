<#
  Thin wrapper around the rimbridge CLI (src/RimTestBridge.Cli). The bridge speaks WebSocket only,
  so Invoke-RestMethod no longer works; this forwards every argument to rimbridge.exe, building it
  on first use.

  Examples:
    .\tools\rimbridge.ps1 health
    .\tools\rimbridge.ps1 commands pawn.
    .\tools\rimbridge.ps1 call spawn.thing '{"defName":"Steel","x":10,"z":10,"stackCount":50}'
    .\tools\rimbridge.ps1 stream logs watch --level Warning
    .\tools\rimbridge.ps1 launch --quicktest
    .\tools\rimbridge.ps1 tests run --category RimTestBridge.Self
#>
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root "src\RimTestBridge.Cli\RimTestBridge.Cli.csproj"
$exe = Join-Path $root "src\RimTestBridge.Cli\bin\Debug\rimbridge.exe"

if (-not (Test-Path $exe)) {
    Write-Host "Building rimbridge..." -ForegroundColor DarkGray
    dotnet build $project -v q -nologo | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Building $project failed." }
}

& $exe @args
exit $LASTEXITCODE
