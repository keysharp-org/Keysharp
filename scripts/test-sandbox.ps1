param(
    [string]$Filter,
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [ValidateRange(1, 4)]
    [int]$Workers = 1,
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($Filter)) {
    throw 'Specify a safe test filter with -Filter. See Keysharp.Tests/TESTING.md.'
}

if (-not $IsWindows -and $PSVersionTable.PSEdition -eq 'Core') {
    throw 'This script requires Windows and subst.exe.'
}

if (-not ('Keysharp.TestWorker' -as [type])) {
    Add-Type -Path (Join-Path $PSScriptRoot 'TestWorker.cs')
}
$workerShell = Join-Path $PSHOME $(if ($PSVersionTable.PSEdition -eq 'Core') { 'pwsh.exe' } else { 'powershell.exe' })

$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
$usedLetters = @([IO.Directory]::GetLogicalDrives() | ForEach-Object { $_.Substring(0, 1) })
$usedLetters += @(Get-PSDrive -PSProvider FileSystem | Where-Object { $_.Name.Length -eq 1 } | ForEach-Object Name)
$drive = $null
$mapped = $false
$locationPushed = $false
$workersStopped = $true
$testExitCode = 1
$runTempRoot = $null
$processes = New-Object 'System.Collections.Generic.List[object]'
$testIds = New-Object 'System.Collections.Generic.HashSet[string]'
$resultTotal = 0

function Start-TestWorker([string]$Name, [string]$Scope) {
    $directory = Join-Path $runRoot $Name
    $working = Join-Path $runTempRoot $Name
    [void][IO.Directory]::CreateDirectory($directory)
    [void][IO.Directory]::CreateDirectory($working)
    $arguments = @('test', $testProject, '-c', $Configuration, '--nologo', '--no-build', '--no-restore',
        '--filter', $Scope, '--results-directory', $directory, '--logger', 'trx;LogFileName=tests.trx',
        '--', "NUnit.WorkDirectory=$working")
    $start = New-Object Diagnostics.ProcessStartInfo
    $start.FileName = $dotnet
    # ProcessStartInfo.Arguments uses Windows quoting; no shell interprets the filter.
    $start.Arguments = ($arguments | ForEach-Object {
        '"' + ($_ -replace '(\\*)"', '$1$1\"' -replace '(\\+)$', '$1$1') + '"'
    }) -join ' '
    $start.WorkingDirectory = $working
    $start.EnvironmentVariables['KEYSHARP_TEST_WORKING_DIRECTORY'] = $working
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $owner = [Keysharp.TestWorker]::new($start, $workerShell)
    $process = $owner.Process
    $worker = [pscustomobject]@{
        Name = $Name; Directory = $directory; Process = $process; Owner = $owner
        Output = $null; Error = $null
    }
    $processes.Add($worker)
    $worker.Output = $process.StandardOutput.ReadToEndAsync()
    $worker.Error = $process.StandardError.ReadToEndAsync()
    return $worker
}

function Complete-TestWorker($Worker) {
    while (-not $Worker.Process.WaitForExit(200)) { }
    $Worker.Owner.Stop()
    $readers = [System.Threading.Tasks.Task[]]@($Worker.Output, $Worker.Error)
    if (-not [System.Threading.Tasks.Task]::WaitAll($readers, 10000)) {
        throw "$($Worker.Name) exited but its output streams stayed open."
    }
    foreach ($stream in @(@('stdout', $Worker.Output.Result), @('stderr', $Worker.Error.Result))) {
        [IO.File]::WriteAllText((Join-Path $Worker.Directory ($stream[0] + '.log')), $stream[1])
        if ($stream[1]) { Write-Output $stream[1] }
    }
    if ($Worker.Process.ExitCode -ne 0) { $script:testExitCode = 1 }
    $trx = Join-Path $Worker.Directory 'tests.trx'
    if (-not (Test-Path -LiteralPath $trx)) { throw "$($Worker.Name) produced no test results at $trx." }
    [xml]$result = Get-Content -LiteralPath $trx -Raw
    $script:resultTotal += [int]$result.TestRun.ResultSummary.Counters.total
    foreach ($test in @($result.TestRun.Results.UnitTestResult)) {
        if ($test -and -not $testIds.Add([string]$test.testId)) {
            throw "A test ran in more than one shard: $($test.testName)."
        }
    }
}

try {
    foreach ($code in 90..68) {
        $letter = [string][char]$code

        if ($usedLetters -contains $letter) {
            continue
        }

        $candidate = "${letter}:"
        & subst.exe $candidate $repoRoot

        if ($LASTEXITCODE -eq 0) {
            $drive = $candidate
            $mapped = $true
            break
        }

        if ([IO.Directory]::GetLogicalDrives() -notcontains "${candidate}\") {
            throw "Could not map $candidate to $repoRoot."
        }
    }

    if (-not $mapped) {
        throw 'No free drive letter is available for the sandbox test run.'
    }

    $driveRoot = "${drive}\"
    Push-Location -LiteralPath $driveRoot
    $locationPushed = $true

    $testProject = Join-Path $driveRoot 'Keysharp.Tests\Keysharp.Tests.csproj'
    if (-not $NoBuild) {
        & dotnet build $testProject -c $Configuration --nologo -p:UseSharedCompilation=false
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    $dotnet = (Get-Command dotnet -CommandType Application).Source
    $runId = [Guid]::NewGuid().ToString('N')
    $runRoot = Join-Path $driveRoot ('Keysharp.Tests\TestResults\sharded-' + $runId)
    $workerTempBase = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    $runTempRoot = Join-Path $workerTempBase ('keysharp-tests-sharded-' + $runId)
    $scopes = [ordered]@{}
    if ($Workers -eq 1) {
        $scopes['session'] = $Filter
    }
    else {
        # Approximate costs balance isolated fixtures; all session-dependent fixtures share one serial lane.
        $fixtures = [ordered]@{
            DaemonCompilationTests = 235; ScriptingComponentTests = 140; CompiledUnitLinkTests = 115
            RuntimeImportHostTests = 85; RuntimeImportLifecycleTests = 75; PackageDirectiveTests = 60
            CSharpProjectExportTests = 55; CompiledUnitGraphTests = 30
            OperatorTests = 25; MathTests = 20; StringTests = 20; UnitStoreTests = 20
            UnitMergeTests = 12; CanonicalUnitTests = 10; AssignTests = 10; CollectionsTests = 10
            UnitRuntimeGraphTests = 7; TypeTests = 5; CompiledModuleInterfaceTests = 4; JsonTests = 2
            CompiledArtifactReaderTests = 1; CompiledArtifactReaderWrapperTests = 1
            ProjectCompilationCacheTests = 60; LaunchRecordTests = 25
            ProgramTransportTests = 34; ParserTests = 18
        }
        $safeWorkers = $Workers - 1
        $buckets = @(1..$safeWorkers | ForEach-Object {
            [pscustomobject]@{ Cost = 0; Terms = New-Object 'System.Collections.Generic.List[string]' }
        })
        $exclusive = New-Object 'System.Collections.Generic.List[string]'
        foreach ($fixture in ($fixtures.GetEnumerator() | Sort-Object Value -Descending)) {
            $bucket = $buckets | Sort-Object Cost | Select-Object -First 1
            $prefix = 'FullyQualifiedName~Keysharp.Tests.' + $fixture.Key + '.'
            $bucket.Terms.Add($prefix)
            $bucket.Cost += $fixture.Value
            $exclusive.Add('FullyQualifiedName!~Keysharp.Tests.' + $fixture.Key + '.')
        }
        for ($index = 0; $index -lt $safeWorkers; $index++) {
            $scopes['worker-' + ($index + 1)] = "($Filter)&(" + ($buckets[$index].Terms -join '|') + ')'
        }
        $scopes['session'] = "($Filter)&(" + ($exclusive -join '&') + ')'
    }
    $testExitCode = 0
    Write-Output "Running $Workers test workers; session-dependent tests share one serialized lane."
    $running = @(foreach ($entry in $scopes.GetEnumerator()) { Start-TestWorker $entry.Key $entry.Value })
    foreach ($worker in $running) { Complete-TestWorker $worker }
    $resultsPath = Join-Path $repoRoot ('Keysharp.Tests\TestResults\' + (Split-Path -Leaf $runRoot))
    Write-Output "Completed $resultTotal tests without duplicate cases. Results: $resultsPath"
}
finally {
    try {
        foreach ($worker in $processes) {
            try {
                $worker.Owner.Dispose()
            }
            catch {
                $workersStopped = $false
                $script:testExitCode = 1
                [Console]::Error.WriteLine($_.Exception.Message)
            }
        }
        if ($locationPushed) {
            Pop-Location
        }
        if ($workersStopped -and $runTempRoot -and (Test-Path -LiteralPath $runTempRoot)) {
            $resolvedTemp = [IO.Path]::GetFullPath($runTempRoot)
            if (-not [string]::Equals([IO.Path]::GetDirectoryName($resolvedTemp).TrimEnd('\'), $workerTempBase.TrimEnd('\'), [StringComparison]::OrdinalIgnoreCase) -or
                [IO.Path]::GetFileName($resolvedTemp) -notmatch '^keysharp-tests-sharded-[0-9a-f]{32}$') {
                throw "Refusing to remove an unexpected worker directory: $resolvedTemp"
            }
            Remove-Item -LiteralPath $resolvedTemp -Recurse -Force
        }
    }
    finally {
        if ($mapped) {
            if (-not $workersStopped) { throw "Kept $drive mapped because an owned test worker could not be stopped." }
            & subst.exe $drive /D

            if ($LASTEXITCODE -ne 0) {
                throw "Could not remove temporary drive $drive. Remove it with 'subst $drive /D'."
            }
        }
    }
}

exit $testExitCode
