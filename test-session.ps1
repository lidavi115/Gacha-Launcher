[CmdletBinding()]
param(
    [Parameter(Position=0)]
    [ValidateSet('Start','Status','Inspect','Dock','Embed','Stop')]
    [string] $Action = 'Status',
    [ValidateRange(1,60)]
    [int] $Minutes = 30,
    [switch] $Live,
    [switch] $Manual
)

$ErrorActionPreference = 'Stop'
$build = Join-Path $PSScriptRoot '.build'
$state = Join-Path $build 'test-session.id'
$codes = @{ Status = 0; Inspect = 1; Dock = 2; Embed = 3; Stop = 4 }

function Invoke-GachaCheck {
    param([guid] $Id, [byte] $Code, [int] $ConnectTimeout = 1500)
    $name = 'GachaLauncher.Tests.' + $Id.ToString('N')
    $pipe = [IO.Pipes.NamedPipeClientStream]::new(
        '.', $name, [IO.Pipes.PipeAccessRights]::ReadWrite,
        [IO.Pipes.PipeOptions]::Asynchronous, [Security.Principal.TokenImpersonationLevel]::Anonymous,
        [IO.HandleInheritability]::None)
    try {
        $pipe.Connect($ConnectTimeout)
        $pipe.WriteByte($Code)
        $reader = [IO.StreamReader]::new($pipe, [Text.Encoding]::UTF8, $false, 1024, $true)
        try {
            $lines = [Collections.Generic.List[string]]::new()
            for ($n = 0; $n -le 32; $n++) {
                $next = $reader.ReadLineAsync()
                if (-not $next.Wait(90000)) { throw 'The session did not respond within 90 seconds.' }
                $line = $next.GetAwaiter().GetResult()
                if ($null -eq $line) { throw 'Test session disconnected.' }
                if ($line -eq '.') {
                    $pipe.WriteByte(0)
                    return $lines.ToArray()
                }
                $lines.Add($line)
            }
            throw 'Unexpected test response.'
        } finally { $reader.Dispose() }
    } finally { $pipe.Dispose() }
}

if ($Action -eq 'Stop') { & "$PSScriptRoot\auto-check.ps1" Stop }
$id = [guid]::Empty
if (Test-Path -LiteralPath $state -PathType Leaf) {
    [void][guid]::TryParseExact([IO.File]::ReadAllText($state).Trim(), 'N', [ref]$id)
}
if ($Action -ne 'Start') {
    if ($Action -eq 'Stop' -and $id -eq [guid]::Empty) { return }
    if ($id -eq [guid]::Empty) { throw 'No session was started in this workspace.' }
    try { Invoke-GachaCheck $id $codes[$Action] }
    catch [TimeoutException] {
        if ($Action -in 'Status','Stop') { 'No responsive test session.'; return }
        throw 'Session busy, expired or closed. Continue with standard checks.'
    }
    return
}

try {
if ($id -ne [guid]::Empty) {
    try { Invoke-GachaCheck $id $codes.Status 500; return }
    catch [TimeoutException] { }
}
if (Get-Process -Name GachaTestSession -ErrorAction SilentlyContinue) {
    throw 'Another test session is busy or belongs to a different workspace. No elevation requested.'
}

# Build at standard privileges. The elevated process never calls the SDK or
# accepts code, paths, scripts or executable names from session clients.
$sdk = Join-Path $env:LOCALAPPDATA 'Temp\GachaBuildSDK10\dotnet.exe'
if (-not (Test-Path -LiteralPath $sdk)) { $sdk = (Get-Command dotnet.exe).Source }
$env:DOTNET_CLI_HOME = $build
$env:NUGET_PACKAGES = Join-Path $build 'packages'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$publish = Join-Path $build 'session-runner'
$project = Join-Path $PSScriptRoot 'test-session\GachaTestSession.csproj'
& $sdk publish $project -c Release -o $publish -p:UseSharedCompilation=false -p:NuGetAudit=false --source $env:NUGET_PACKAGES
if ($LASTEXITCODE -ne 0) { throw 'Test runner build failed. No elevation requested.' }
$exe = Join-Path $publish 'GachaTestSession.exe'
$id = [guid]::NewGuid()
$key = $id.ToString('N')
$lock = [IO.File]::Open($exe, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
try {
    $hash = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
    Write-Output "Session build SHA-256 $hash"
    $runner = Start-Process -FilePath $exe -Verb RunAs -WindowStyle Hidden -WorkingDirectory $publish -ArgumentList "$key $Minutes" -PassThru
    [IO.File]::WriteAllText($state, $key)
    try { Invoke-GachaCheck $id $codes.Status 8000 }
    catch {
        if ($runner.HasExited) { throw "Test session exited with code $($runner.ExitCode)." }
        throw
    }
} finally { $lock.Dispose() }
} finally {
    if (-not $Manual) {
        & "$PSScriptRoot\auto-check.ps1" Watch -Minutes $Minutes -Live:$Live
    }
}
