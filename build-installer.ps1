param([string]$Compiler)
$ErrorActionPreference = 'Stop'
& "$PSScriptRoot\build.ps1"
if (-not $Compiler) {
    $candidates = @(
        "$PSScriptRoot\.build\tools\inno\ISCC.exe",
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
    )
    $Compiler = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}
if (-not $Compiler) { throw 'Install Inno Setup 6 or pass -Compiler with the full path to ISCC.exe.' }
& $Compiler "$PSScriptRoot\installer\GachaLauncher.iss"
if ($LASTEXITCODE -ne 0) { throw 'Installer compilation failed.' }
$installer = Join-Path $PSScriptRoot 'dist\Gacha-Launcher-1.0.0-Setup.exe'
Get-FileHash -Algorithm SHA256 -LiteralPath $installer |
    ForEach-Object { "$($_.Hash)  $([IO.Path]::GetFileName($_.Path))" } |
    Set-Content -LiteralPath "$installer.sha256" -Encoding ascii
