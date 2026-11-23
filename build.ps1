param(
    [switch]$NoZip,
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$project = Join-Path $root "src\Lumen\Lumen.csproj"
$tests = Join-Path $root "tests\Lumen.Tests\Lumen.Tests.csproj"
$out = Join-Path $root "dist\Lumen"
$staging = Join-Path $root "dist\.staging"

# Select-Xml keeps working when more PropertyGroups are added to the project.
$versionNode = Select-Xml -Path $project -XPath "//Version" | Select-Object -First 1
$version = if ($versionNode) { $versionNode.Node.InnerText.Trim() } else { "" }
if ([string]::IsNullOrWhiteSpace($version)) {
    throw "无法从 Lumen.csproj 读取版本号"
}

$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet) {
    $candidate = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
    if (Test-Path $candidate) { $dotnet = $candidate }
}
if (-not $dotnet) {
    throw "未找到 dotnet，请先安装 .NET 10 SDK"
}

if (-not $SkipTests) {
    Write-Host "Running tests..."
    & $dotnet run --project $tests -c Release
    if ($LASTEXITCODE -ne 0) { throw "测试未通过，已停止发布" }
}

# Publish into a staging directory first: a failed publish must not destroy the
# previously built package.
if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
New-Item -ItemType Directory -Path $staging -Force | Out-Null

& $dotnet publish $project -c Release -r win-x64 --self-contained true -o $staging
if ($LASTEXITCODE -ne 0) {
    Remove-Item $staging -Recurse -Force -ErrorAction SilentlyContinue
    throw "publish 失败，已保留旧的 dist\Lumen"
}

Remove-Item (Join-Path $staging "Lumen.pdb") -Force -ErrorAction SilentlyContinue
New-Item -ItemType File -Path (Join-Path $staging "portable.flag") -Force | Out-Null
Copy-Item (Join-Path $root "README.md") (Join-Path $staging "README.md") -Force
if (Test-Path (Join-Path $root "LICENSE")) {
    Copy-Item (Join-Path $root "LICENSE") (Join-Path $staging "LICENSE") -Force
}
if (Test-Path (Join-Path $root "screenshot.png")) {
    Copy-Item (Join-Path $root "screenshot.png") (Join-Path $staging "screenshot.png") -Force
}

if (Test-Path $out) { Remove-Item $out -Recurse -Force }
Move-Item $staging $out

if (-not $NoZip) {
    $zip = Join-Path $root "dist\Lumen-$version-win-x64.zip"
    if (Test-Path $zip) { Remove-Item $zip -Force }
    Compress-Archive -Path (Join-Path $out "*") -DestinationPath $zip -CompressionLevel Optimal

    $zipName = Split-Path -Leaf $zip
    $zipHash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    $nl = "`r`n"
    [System.IO.File]::WriteAllText(
        "$zip.sha256",
        ("{0}  {1}{2}" -f $zipHash, $zipName, $nl),
        [System.Text.Encoding]::ASCII)

    $sums = @()
    $shot = Join-Path $root "screenshot.png"
    if (Test-Path $shot) {
        $shotHash = (Get-FileHash $shot -Algorithm SHA256).Hash.ToLowerInvariant()
        $sums += "{0}  screenshot.png" -f $shotHash
    }
    $sums += "{0}  {1}" -f $zipHash, $zipName
    [System.IO.File]::WriteAllText(
        (Join-Path $root "dist\SHA256SUMS.txt"),
        (($sums -join $nl) + $nl),
        [System.Text.Encoding]::ASCII)

    Write-Host "Package: $zip"
    Write-Host "SHA256:  $zipHash"
}

Write-Host "Built: $out"
