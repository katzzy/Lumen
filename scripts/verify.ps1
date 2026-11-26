#requires -Version 7.2
[CmdletBinding()]
param(
    [string]$BaselineZip,
    [string]$ReleaseDirectory = (Join-Path $PSScriptRoot '..' 'artifacts' 'release'),
    [ValidateRange(1,100)][int]$WarmSamples = 20,
    [ValidateRange(0,32)][int]$FirstPathSamples = 6,
    [switch]$KeepExtracted
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$release = (Resolve-Path -LiteralPath $ReleaseDirectory).Path
$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
$bench = Join-Path $root 'tests/Lumen.Bench/bin/Release/net10.0-windows/Lumen.Bench.exe'
if (!(Test-Path -LiteralPath $bench)) {
    & dotnet build (Join-Path $root 'tests/Lumen.Bench') -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Benchmark harness build failed.' }
}
$out = Join-Path $root 'artifacts' ('verify-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
New-Item -Type Directory -Path $out | Out-Null

function Extract-Package([string]$package, [string]$name) {
    $path = Join-Path $out $name
    Expand-Archive -LiteralPath $package -DestinationPath $path
    Join-Path $path 'Lumen.exe'
}

function Invoke-Gui([string]$executable, [string]$mode, [string]$destination) {
    $info = [Diagnostics.ProcessStartInfo]::new($executable)
    $info.ArgumentList.Add($mode)
    $info.ArgumentList.Add($destination)
    $process = [Diagnostics.Process]::Start($info)
    try {
        if (!$process.WaitForExit(60000)) {
            $process.Kill()
            throw "$mode timed out"
        }
        if ($process.ExitCode -ne 0) {
            $failure = Join-Path $destination 'failure.txt'
            if (Test-Path -LiteralPath $failure) { Get-Content -LiteralPath $failure | Out-Host }
            throw "$mode exited with $($process.ExitCode)"
        }
    }
    finally { $process.Dispose() }
}

function Measure-Package([string]$archive, [string]$prefix, [string]$exe) {
    $fresh = for ($i=1; $i -le $FirstPathSamples; $i++) {
        if ($FirstPathSamples -gt 0) { Extract-Package $archive "$prefix-fresh-$i" }
    }
    & $bench $exe (Join-Path $out "$prefix-startup.json") $WarmSamples @fresh
    if ($LASTEXITCODE -ne 0) { throw "$prefix startup test failed" }
}

$lightArchive = Join-Path $release "Lumen-$version-win-x64-light.zip"
$portableArchive = Join-Path $release "Lumen-$version-win-x64-portable.zip"
$light = Extract-Package $lightArchive 'light'
$portable = Extract-Package $portableArchive 'portable'
if ($BaselineZip) {
    $BaselineZip = (Resolve-Path -LiteralPath $BaselineZip).Path
    $baseline = Extract-Package $BaselineZip 'baseline'
    Measure-Package $BaselineZip 'baseline' $baseline
}
Measure-Package $portableArchive 'portable' $portable
Measure-Package $lightArchive 'light' $light
Invoke-Gui $light '--smoke' (Join-Path $out 'light-smoke')
Invoke-Gui $portable '--smoke' (Join-Path $out 'portable-smoke')
Invoke-Gui $portable '--benchmark' (Join-Path $out 'portable-internal')
& $bench $portable demo Demo Counters (Join-Path $out 'portable-demo.json')
if ($LASTEXITCODE -ne 0) { throw 'Portable demo test failed' }
if ($BaselineZip) {
    $oldDemo = [string]::Concat([char]0x6253,[char]0x5F00,[char]0x6F14,[char]0x793A,[char]0x4F1A,[char]0x8BDD)
    & $bench $baseline demo $oldDemo ThroughputText (Join-Path $out 'baseline-demo.json')
    if ($LASTEXITCODE -ne 0) { throw 'Baseline demo test failed' }
}
[PSCustomObject]@{
    Time = (Get-Date -Format o)
    OS = [Environment]::OSVersion.VersionString
    Processor = $env:PROCESSOR_IDENTIFIER
    LogicalCPUs = [Environment]::ProcessorCount
    RuntimeDetails = (& dotnet --info | Out-String)
    FirstPathSamples = $FirstPathSamples
    WarmSamples = $WarmSamples
    BaselineZip = $BaselineZip
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $out 'environment.json') -Encoding utf8
if (!$KeepExtracted) {
    $verifiedOutput = (Resolve-Path -LiteralPath $out).ProviderPath
    foreach ($directory in Get-ChildItem -LiteralPath $verifiedOutput -Directory) {
        if ($directory.Name -notmatch '^(baseline|light|portable)(-fresh-\d+)?$' -or
            $directory.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { continue }
        $resolved = (Resolve-Path -LiteralPath $directory.FullName).ProviderPath
        if ((Split-Path -Parent $resolved) -eq $verifiedOutput) {
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    }
}
Write-Host $out
