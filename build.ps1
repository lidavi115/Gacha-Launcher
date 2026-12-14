param([switch]$Check)

$ErrorActionPreference = 'Stop'
$privateSdk = Join-Path $env:LOCALAPPDATA 'Temp\GachaBuildSDK10\dotnet.exe'
$dotnet = if (Test-Path -LiteralPath $privateSdk) { $privateSdk } else { (Get-Command dotnet.exe).Source }
$env:DOTNET_CLI_HOME = Join-Path $PSScriptRoot '.build'
$env:NUGET_PACKAGES = Join-Path $PSScriptRoot '.build\packages'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
if ($Check) {
    & "$PSScriptRoot\auto-check.ps1" Once
} else {
    $version = ([xml](Get-Content -Raw "$PSScriptRoot\src\GachaLauncher.csproj")).Project.PropertyGroup.Version
    & $dotnet publish "$PSScriptRoot\src\GachaLauncher.csproj" -c Release -r win-x64 --self-contained true -p:UseSharedCompilation=false -o "$PSScriptRoot\dist\Gacha Launcher $version"
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
}
