$ErrorActionPreference = 'Stop'
if (-not $IsWindows -and $PSVersionTable.PSEdition -eq 'Core') {
    throw 'This check requires Windows.'
}
Add-Type -Path (Join-Path $PSScriptRoot 'TestWorker.cs')
$shell = Join-Path $PSHOME 'powershell.exe'
if (-not (Test-Path -LiteralPath $shell)) { $shell = Join-Path $PSHOME 'pwsh.exe' }

function New-ProbeStart([string]$Command) {
    $start = New-Object Diagnostics.ProcessStartInfo
    $start.FileName = $shell
    $start.Arguments = '-NoProfile -NonInteractive -EncodedCommand ' + [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($Command))
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    return $start
}

function Read-ProbeLine($Process, [string]$Name) {
    $line = $Process.StandardOutput.ReadLineAsync()
    if (-not $line.Wait(15000)) { throw "$Name did not report readiness (exited: $($Process.HasExited))." }
    return $line.Result
}

$outsider = $null
$worker = $null
$child = $null
try {
    $sleeper = "[Console]::WriteLine('ready'); Start-Sleep -Seconds 60"
    $outsider = [Diagnostics.Process]::Start((New-ProbeStart $sleeper))
    if ((Read-ProbeLine $outsider 'The unrelated probe') -ne 'ready') { throw 'The unrelated probe did not start.' }

    $parent = New-ProbeStart @'
$ErrorActionPreference = 'Stop'
$start = New-Object Diagnostics.ProcessStartInfo
$start.FileName = $env:KEYSHARP_TEST_JOB_SHELL
$start.Arguments = '-NoProfile -NonInteractive -EncodedCommand ' + $env:KEYSHARP_TEST_JOB_SLEEPER
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardOutput = $true
$start.RedirectStandardError = $true
$child = [Diagnostics.Process]::Start($start)
$ready = $child.StandardOutput.ReadLineAsync()
if (-not $ready.Wait(15000) -or $ready.Result -ne 'ready') { throw 'The worker child did not report readiness.' }
[Console]::WriteLine($child.Id)
'@
    $parent.EnvironmentVariables['KEYSHARP_TEST_JOB_SHELL'] = $shell
    $parent.EnvironmentVariables['KEYSHARP_TEST_JOB_SLEEPER'] = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($sleeper))
    $worker = New-Object Keysharp.TestWorker($parent, $shell)
    $errors = $worker.Process.StandardError.ReadToEndAsync()
    $childId = 0
    if (-not [int]::TryParse((Read-ProbeLine $worker.Process 'The worker'), [ref]$childId) -or $childId -le 0) {
        throw 'The worker did not report a child process ID.'
    }
    $child = [Diagnostics.Process]::GetProcessById($childId)
    [void]$child.Handle
    if (-not $worker.Process.WaitForExit(15000)) { throw 'The worker parent did not exit.' }
    if ($worker.Process.ExitCode -ne 0) { throw ('The worker parent failed: ' + $errors.Result) }
    if ($child.HasExited) { throw 'The child must survive its parent before job cleanup.' }

    $worker.Stop()
    if (-not $child.WaitForExit(5000)) { throw 'Job cleanup left the orphaned child running.' }
    if ($outsider.HasExited) { throw 'Job cleanup stopped an unrelated process.' }
    Write-Output 'PASS: job cleanup stopped the orphaned child and preserved the unrelated process.'
}
finally {
    try { if ($worker) { $worker.Dispose() } }
    finally {
        foreach ($process in @($child, $outsider)) {
            if ($process) {
                try {
                    if (-not $process.HasExited) {
                        $process.Kill()
                        if (-not $process.WaitForExit(5000)) { throw 'A probe process did not stop.' }
                    }
                }
                finally { $process.Dispose() }
            }
        }
    }
}
