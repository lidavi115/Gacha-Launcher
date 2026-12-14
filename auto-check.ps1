#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Position=0)][ValidateSet('Watch','Wait','Stop','Once','Worker')]
    [string]$Action = 'Once',
    [ValidateRange(1,120)][int]$Minutes = 30,
    [switch]$Live
)
$ErrorActionPreference = 'Stop'
if ([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run automatic checks as a standard user.' }
$dir = Join-Path $PSScriptRoot '.build\automatic'
[void][IO.Directory]::CreateDirectory($dir)
$report = Join-Path $dir 'latest.json'
$signal = Join-Path $dir 'stop'
$lease = Join-Path $dir 'worker.lock'
$env:DOTNET_CLI_HOME = Join-Path $PSScriptRoot '.build'
$env:NUGET_PACKAGES = Join-Path $env:DOTNET_CLI_HOME 'packages'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$sdk = Join-Path $env:LOCALAPPDATA 'Temp\GachaBuildSDK10\dotnet.exe'
if (!(Test-Path -LiteralPath $sdk)) { $sdk = (Get-Command dotnet.exe).Source }

function Get-SourceDigest {
    $files = foreach ($part in 'src','checks','test-session') {
        Get-ChildItem (Join-Path $PSScriptRoot $part) -File -Recurse |
            Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' -and $_.Name -notlike '*_wpftmp*' }
    }
    $text = foreach ($file in ($files | Sort-Object FullName)) {
        $file.FullName + '=' + (Get-FileHash -LiteralPath $file.FullName).Hash
    }
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes(($text -join "`n"))))
}

function Test-WorkerRunning {
    try { $s = [IO.File]::Open($lease,'OpenOrCreate','ReadWrite','None'); $s.Dispose(); return $false }
    catch [IO.IOException] { return $true }
}
function Write-Result {
    $result.updated = [DateTimeOffset]::Now.ToString('o')
    [IO.File]::WriteAllText("$report.tmp",($result | ConvertTo-Json -Depth 5))
    [IO.File]::Move("$report.tmp",$report,$true)
}
function Invoke-Stage([string]$Name,[string]$File,[string[]]$Arguments,[int]$Seconds,[int]$Expected=0) {
    $result.stage = $Name
    Write-Result
    $info = [Diagnostics.ProcessStartInfo]::new($File)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.WorkingDirectory = $PSScriptRoot
    $info.RedirectStandardOutput = $info.RedirectStandardError = $true
    foreach ($arg in $Arguments) { $info.ArgumentList.Add($arg) }
    $p = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $p.StandardOutput.ReadToEndAsync()
        $stderr = $p.StandardError.ReadToEndAsync()
        if (!$p.WaitForExit($Seconds*1000)) {
            # Only the disposable test/build process. Never kill a process tree.
            if (!$p.HasExited) { $p.Kill() }
            throw "$Name timed out after $Seconds seconds."
        }
        $output = $stdout.WaitAsync([TimeSpan]::FromSeconds(10)).GetAwaiter().GetResult() +
                  $stderr.WaitAsync([TimeSpan]::FromSeconds(10)).GetAwaiter().GetResult()
        [IO.File]::AppendAllText($result.log,"[$Name] exit $($p.ExitCode)`n$output`n")
        if ($p.ExitCode -ne $Expected) { throw "$Name failed with exit code $($p.ExitCode)." }
        if ($Name -in 'Desktop','MixedDpi','Lifecycle') {
            if (!$output.Contains("Loaded SHA256 $($result.assembly)") -or !$output.Contains('Finished, failures = 0')) {
                throw "$Name did not verify the current assembly and finish."
            }
            if ($output -match '(?m)^BLOCKED ') {
                if ($Name -eq 'MixedDpi' -and !$result.retried) {
                    $result.retried = $true
                    Invoke-Stage $Name $File $Arguments $Seconds $Expected
                    return
                }
                throw "$Name blocked by another window after retry. See log."
            }
            $result.assertions += [regex]::Matches($output,'(?m)^PASS ').Count
        }
        $result.passed += $Name
    } finally { $p.Dispose() }
}

function Invoke-Revision([string]$Digest) {
    $result = [ordered]@{source=$Digest; state='running'; stage='Build'; passed=@(); assertions=0
        log=(Join-Path $dir ("run-" + [DateTime]::Now.ToString('yyyyMMdd-HHmmss-fff') + '.log'))
        live='not requested'; assembly=''; updated=''; error=''; retried=$false}
    try {
        $out = Join-Path $dir 'bin'
        $flags = @('-c','Release','--no-incremental','-p:UseSharedCompilation=false','-p:NuGetAudit=false','--source',$env:NUGET_PACKAGES)
        Invoke-Stage Build $sdk (@('build','checks\LauncherChecks.csproj','-o',$out) + $flags) 120
        $result.assembly = (Get-FileHash -LiteralPath "$out\GachaLauncher.dll").Hash
        Invoke-Stage RunnerBuild $sdk (@('build','test-session\GachaTestSession.csproj','-o',"$dir\runner") + $flags) 120
        $errors = @()
        try { Invoke-Stage FreshApp "$out\GachaLauncher.exe" @('--desktop-smoke') 20 42 } catch { $errors += $_.Exception.Message }
        try { Invoke-Stage Lifecycle "$out\LauncherChecks.exe" @('--lifecycle') 85 } catch { $errors += $_.Exception.Message }
        try { Invoke-Stage Desktop "$out\LauncherChecks.exe" @() 100 } catch { $errors += $_.Exception.Message }
        try { Invoke-Stage MixedDpi "$out\LauncherChecks.exe" @('--mixed') 100 } catch { $errors += $_.Exception.Message }
        if ($errors) { throw ($errors -join ' ') }
        if ($Live -and $Digest -eq (Get-SourceDigest)) {
            # The live adapter is the frozen, approved version. Its results
            # never contribute to the current assembly's test count.
            $result.live = 'approved snapshot only'
            foreach ($mode in 'Inspect','Dock','Embed') {
                try {
                    $lines = & "$PSScriptRoot\test-session.ps1" $mode
                    [IO.File]::AppendAllText($result.log,"[snapshot $mode]`n$($lines -join "`n")`n")
                    if ($lines -match 'skipped|failed|=False') { $result.live = 'skipped or failed, see log'; break }
                } catch { $result.live = 'unavailable'; break }
            }
        }
        $result.state = 'passed'
    } catch {
        $result.state = 'failed'
        $result.error = $_.Exception.Message
        [IO.File]::AppendAllText($result.log,"$($result.error)`n")
    }
    if ($Digest -ne (Get-SourceDigest)) { $result.state = 'superseded' }
    Write-Result
    return $result
}

if ($Action -eq 'Watch') {
    if (Test-WorkerRunning) { 'Watcher already active.'; return }
    if (Test-Path $report) { [IO.File]::Move($report,"$report.previous",$true) }
    $options = "-NoProfile -File `"$PSCommandPath`" Worker -Minutes $Minutes"
    if ($Live) { $options += ' -Live' }
    $proc = Start-Process -FilePath "$PSHOME\pwsh.exe" -WindowStyle Hidden -ArgumentList $options -PassThru -RedirectStandardError "$dir\worker.err"
    for ($i=0; $i -lt 100; $i++) {
        if ($proc.HasExited) { throw "Watcher exited. See $dir\worker.err" }
        if (Test-WorkerRunning) { "Watching for changes (PID $($proc.Id))."; return }
        Start-Sleep -Milliseconds 100
    }
    throw 'Watcher did not start.'
}
if ($Action -eq 'Stop') {
    if (Test-WorkerRunning) { [IO.File]::WriteAllText($signal,'stop') }
    return
}
if ($Action -eq 'Once' -and (Test-WorkerRunning)) { $Action = 'Wait' }
if ($Action -eq 'Wait') {
    $deadline = [DateTime]::UtcNow.AddMinutes(9)
    do {
        if (Test-Path -LiteralPath $report) {
            $last = Get-Content -LiteralPath $report -Raw | ConvertFrom-Json
            if ($last.source -eq (Get-SourceDigest) -and $last.state -in 'passed','failed') {
                $last
                if ($last.state -ne 'passed') { throw $last.error }
                return
            }
        }
        if (!(Test-WorkerRunning)) { throw 'No watcher for this revision. Run auto-check.ps1 Once.' }
        Start-Sleep -Seconds 1
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'Timed out waiting for the current revision.'
}
$lock = [IO.File]::Open($lease,'OpenOrCreate','ReadWrite','None')
try {
    if ($Action -eq 'Once') {
        $run = Invoke-Revision (Get-SourceDigest)
        $run
        if ($run.state -ne 'passed') { throw "Check $($run.state). $($run.error)" }
        return
    }
    $start = [DateTime]::UtcNow
    $previous = ''
    $pending = $null
    while ([DateTime]::UtcNow -lt $start.AddMinutes($Minutes)) {
        if ((Test-Path $signal) -and (Get-Item $signal).LastWriteTimeUtc -ge $start) { break }
        Start-Sleep -Seconds 1
        try { $now = Get-SourceDigest } catch [IO.IOException] { continue }
        if ($previous -ne $now) {
            $previous = $now
            $pending = [DateTime]::UtcNow.AddSeconds(3)
        }
        if ($pending -and [DateTime]::UtcNow -ge $pending) {
            $run = Invoke-Revision $previous
            $pending = $null
            if ($run.state -eq 'superseded') { $previous = '' }
        }
    }
} finally { $lock.Dispose() }
