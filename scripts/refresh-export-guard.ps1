<#
.SYNOPSIS
Replaces the checked-in transpiled project that CSharpProjectExportTests.EarlierExportBuildsAndRuns builds and runs.

.DESCRIPTION
The test proves that a project an earlier release transpiled still builds and runs against the current runtime, as
docs/reference.md promises within a minor version. Run this script on Windows at each release, with that release's
build, and commit the result: the next releases of the minor are then tested against it. Before 0.1.0, when a project
runs only on the build that transpiled it, also run it after any change to generated code or to the compiled-program
format.

The project's KeysharpDir default names the transpiling machine's runtime folder; it is replaced by a placeholder, as the
test always sets KeysharpDir. The record that guards a re-export is left out.

.PARAMETER Keysharp
The Keysharp launcher to transpile with. Defaults to the Debug build of this checkout.
#>
param(
	[string]$Keysharp = (Join-Path $PSScriptRoot '..\bin\Debug\net10.0-windows\Keysharp.exe')
)

$ErrorActionPreference = 'Stop'
$Keysharp = [IO.Path]::GetFullPath($Keysharp)
$guard = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\Keysharp.Tests\Code\export-guard'))
$project = Join-Path $guard 'project'
$staging = Join-Path $guard ('project-' + [guid]::NewGuid().ToString('N'))
foreach ($target in $project, $staging) {
	if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($target)) -ne $guard) { throw 'Export target must be directly inside the guard fixture.' }
}

if (-not (Test-Path -LiteralPath $Keysharp)) { throw "Keysharp was not found at $Keysharp. Build it first or pass -Keysharp." }

try {
	$start = [Diagnostics.ProcessStartInfo]::new($Keysharp)
	foreach ($argument in '--errorstdout', '--transpile', '--dest', $staging, (Join-Path $guard 'main.ahk')) { $start.ArgumentList.Add($argument) }
	$start.RedirectStandardInput = $true
	$start.RedirectStandardOutput = $true
	$start.RedirectStandardError = $true
	$start.CreateNoWindow = $true
	$start.Environment['KEYSHARP_DAEMON'] = '0'
	$process = [Diagnostics.Process]::Start($start)
	$process.StandardInput.Close()
	$output = $process.StandardOutput.ReadToEndAsync()
	$errors = $process.StandardError.ReadToEndAsync()
	if (-not $process.WaitForExit(300000)) {
		$process.Kill($true)
		throw 'Transpiling did not finish within five minutes.'
	}
	if ($process.ExitCode -ne 0) { throw "Transpiling failed: $($output.Result)$($errors.Result)" }

	$projectFile = Get-ChildItem -LiteralPath $staging -Filter '*.csproj' | Select-Object -First 1
	$xml = [xml](Get-Content -LiteralPath $projectFile.FullName -Raw)
	$default = $xml.Project.PropertyGroup.KeysharpDir | Where-Object { $_.Condition -like "*== ''*" } | Select-Object -First 1
	if ($null -eq $default) { throw 'The project has no default KeysharpDir to replace.' }
	$text = (Get-Content -LiteralPath $projectFile.FullName -Raw).Replace(">$($default.InnerText)<", '>KeysharpDir-is-set-by-the-test\<')
	[IO.File]::WriteAllText($projectFile.FullName, $text, [Text.UTF8Encoding]::new($false))
	Remove-Item -LiteralPath (Join-Path $staging '.keysharp-export.json') -ErrorAction SilentlyContinue

	if (Test-Path -LiteralPath $project) { Remove-Item -LiteralPath $project -Recurse -Force }
	Move-Item -LiteralPath $staging -Destination $project
	Write-Host "Refreshed $project with $Keysharp."
}
finally {
	if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
}
