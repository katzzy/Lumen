#requires -Version 7.2
[CmdletBinding()]
param(
    [switch]$SkipTests,
    [switch]$ReadyToRun,
    [switch]$Offline,
    [switch]$Installer,
    [string]$InnoCompiler
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$dist = Join-Path $root 'artifacts'
$variant = if ($ReadyToRun) { 'r2r' } else { 'release' }
$release = Join-Path $dist $variant
$staging = Join-Path $dist ('stage-' + [guid]::NewGuid().ToString('N'))
$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version

if ($Installer) {
    if (!$InnoCompiler) {
        $InnoCompiler = @(
            (Get-Command ISCC.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source)
            (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 7\ISCC.exe')
            (Join-Path $env:ProgramFiles 'Inno Setup 7\ISCC.exe')
            (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 7\ISCC.exe')
            (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe')
            (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
            (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
        ) | Where-Object { $_ -and (Test-Path -LiteralPath $_ -PathType Leaf) } | Select-Object -First 1
    }
    if (!$InnoCompiler -or !(Test-Path -LiteralPath $InnoCompiler -PathType Leaf)) {
        throw 'Install Inno Setup 6.3 or newer, or pass -InnoCompiler with the path to ISCC.exe.'
    }
    $InnoCompiler = (Resolve-Path -LiteralPath $InnoCompiler).Path
}

function Invoke-Dotnet {
    $restoreOptions = @()
    if ($Offline) { $restoreOptions += '-p:NuGetAudit=false' }
    & dotnet @args @restoreOptions
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($args[0]) failed ($LASTEXITCODE)" }
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
New-Item -Type Directory -Path $release,$staging -Force | Out-Null
function Copy-RuntimeNotices([string]$publish, [string]$project) {
    $assetsFile = Join-Path (Split-Path -Parent $project) 'obj/project.assets.json'
    $folders = (Get-Content -LiteralPath $assetsFile -Raw | ConvertFrom-Json).packageFolders.PSObject.Properties.Name
    $frameworks = (Get-Content -LiteralPath (Join-Path $publish 'Lumen.runtimeconfig.json') -Raw | ConvertFrom-Json).runtimeOptions.includedFrameworks
    $files = @{
        'Microsoft.NETCore.App' = @('LICENSE.TXT','THIRD-PARTY-NOTICES.TXT')
        'Microsoft.WindowsDesktop.App' = @('LICENSE')
    }
    $destination = Join-Path $publish 'notices'
    New-Item -Type Directory -Force -Path $destination | Out-Null
    foreach ($framework in $frameworks) {
        $filesToCopy = $files[$framework.name]
        if (!$filesToCopy) { continue }
        $pack = $framework.name.ToLowerInvariant() + '.runtime.win-x64'
        foreach ($file in $filesToCopy) {
            $source = $folders | ForEach-Object { Join-Path $_ $pack $framework.version $file } |
                Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
            if (!$source) { throw "The runtime notice $pack/$($framework.version)/$file is missing." }
            Copy-Item -LiteralPath $source -Destination (Join-Path $destination "$($framework.name)-$file")
        }
    }
}
function Copy-SshNotices([string]$publish, [string]$project) {
    $assetsFile = Join-Path (Split-Path -Parent $project) 'obj/project.assets.json'
    $assets = Get-Content -LiteralPath $assetsFile -Raw | ConvertFrom-Json
    $destination = Join-Path $publish 'notices'
    New-Item -Type Directory -Force -Path $destination | Out-Null
    Copy-Item -LiteralPath (Join-Path $root 'third-party/SSH.NET-LICENSE') -Destination $destination
    $packageIds = @('bouncycastle.cryptography','microsoft.extensions.logging.abstractions','microsoft.extensions.dependencyinjection.abstractions')
    foreach ($id in $packageIds) {
        $entry = $assets.libraries.PSObject.Properties | Where-Object Name -like "$id/*" | Select-Object -First 1
        if (!$entry) { throw "Notice sources for $id are missing." }
        $pack = $assets.packageFolders.PSObject.Properties.Name | ForEach-Object { Join-Path $_ $entry.Value.path } |
            Where-Object { Test-Path -LiteralPath $_ -PathType Container } | Select-Object -First 1
        if (!$pack) { throw "Package contents for $id are missing." }
        $licenses = Get-ChildItem -LiteralPath $pack -File | Where-Object Name -match '^(LICENSE|THIRD-PARTY-NOTICES)'
        if (!$licenses) { throw "Package notices for $id are missing." }
        foreach ($license in $licenses) {
            Copy-Item -LiteralPath $license.FullName -Destination (Join-Path $destination "$id-$($license.Name)")
        }
    }
}
try {
    Invoke-Dotnet build (Join-Path $root 'Lumen.slnx') --configuration Release
    if (!$SkipTests) {
        $test = Join-Path $root 'tests/Lumen.Tests/bin/Release/net10.0-windows/Lumen.Tests.dll'
        & dotnet $test | Tee-Object -FilePath (Join-Path $release 'tests.log') | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Automated checks failed ($LASTEXITCODE)" }
    }
    $project = Join-Path $root 'src/Lumen/Lumen.csproj'
    $r2r = $ReadyToRun.ToString().ToLowerInvariant()
    $manifest = foreach ($kind in @('light','portable')) {
        $selfContained = ($kind -eq 'portable').ToString().ToLowerInvariant()
        $publish = Join-Path $staging $kind
        $archiveName = "Lumen-$version-win-x64-$kind.zip"
        $archive = Join-Path $staging $archiveName
        $options = @('--configuration','Release','--runtime','win-x64','--self-contained',$selfContained,
            '--output',$publish,'-p:PublishTrimmed=false',"-p:PublishReadyToRun=$r2r",'-p:DebugType=None','-p:DebugSymbols=false','-p:SatelliteResourceLanguages=zh-Hans')
        Invoke-Dotnet publish $project @options | Out-Host
        if ($kind -eq 'portable') {
            New-Item -Type File -Path (Join-Path $publish 'portable.flag') | Out-Null
            Copy-RuntimeNotices $publish $project
        }
        Copy-SshNotices $publish $project
        $documents = 'README.md', 'README.zh-CN.md', 'LICENSE' | ForEach-Object { Join-Path $root $_ }
        Copy-Item -LiteralPath $documents -Destination $publish
        [IO.Compression.ZipFile]::CreateFromDirectory($publish,$archive,[IO.Compression.CompressionLevel]::SmallestSize,$false)
        $bytes = (Get-ChildItem -LiteralPath $publish -File -Recurse | Measure-Object Length -Sum).Sum
        [PSCustomObject]@{
            Archive = $archiveName
            PackageBytes = (Get-Item -LiteralPath $archive).Length
            InstalledBytes = $bytes
            SHA256 = (Get-FileHash -LiteralPath $archive).Hash.ToLowerInvariant()
            ReadyToRun = $ReadyToRun.IsPresent
        }
    }
    if ($Installer) {
        $payload = Join-Path $staging 'portable'
        $baseName = "Lumen-$version-win-x64-setup"
        $setup = Join-Path $staging "$baseName.exe"
        $script = Join-Path $root 'installer/lumen.iss'
        & $InnoCompiler /Qp "/DLumenVersion=$version" "/DPayloadDir=$payload" "/O$staging" "/F$baseName" $script | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed ($LASTEXITCODE)." }
        $manifest += [PSCustomObject]@{
            Archive = "$baseName.exe"
            PackageBytes = (Get-Item -LiteralPath $setup).Length
            InstalledBytes = ($manifest | Where-Object Archive -like '*-portable.zip').InstalledBytes
            SHA256 = (Get-FileHash -LiteralPath $setup).Hash.ToLowerInvariant()
            ReadyToRun = $ReadyToRun.IsPresent
        }
    }
    foreach ($entry in $manifest) {
        Move-Item -LiteralPath (Join-Path $staging $entry.Archive) -Destination (Join-Path $release $entry.Archive) -Force
    }
    $manifest | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $release 'packages.json') -Encoding utf8
    $manifest | ForEach-Object { "$($_.SHA256)  $($_.Archive)" } |
        Set-Content -LiteralPath (Join-Path $release 'SHA256SUMS.txt') -Encoding ascii
    $manifest | Format-Table -AutoSize
}
finally {
    $resolved = (Resolve-Path -LiteralPath $staging).ProviderPath
    $expectedParent = (Resolve-Path -LiteralPath $dist).ProviderPath
    if ((Split-Path -Parent $resolved) -eq $expectedParent -and (Split-Path -Leaf $resolved) -like 'stage-*') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
