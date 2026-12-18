[CmdletBinding()]
param(
    [ValidateSet('aot', 'fdd')]
    [string]$Mode = 'aot',
    [string]$Output = (Join-Path $PSScriptRoot '..\publish-agent'),
    [switch]$NoZip,
    [string]$ProductName = 'wpscloudkit',
    [string]$CompanyName = 'wpscloudkit',
    [string]$ExeDescription = 'wpscloudkit'
)

$ErrorActionPreference = 'Stop'
$proj = Join-Path $PSScriptRoot '..\src\LanMonitor.Agent\LanMonitor.Agent.csproj'
$Output = [System.IO.Path]::GetFullPath($Output)

foreach ($oldExe in @('LanMonitor.Agent.exe', 'wpscloudkit.exe')) {
    $p = Join-Path $Output $oldExe
    if (Test-Path -LiteralPath $p) {
        Remove-Item -LiteralPath $p -Force -ErrorAction SilentlyContinue
    }
}

$metaArgs = @(
    "-p:Product=$ProductName",
    "-p:Company=$CompanyName",
    "-p:AssemblyTitle=$ExeDescription",
    "-p:Description=$ExeDescription"
)

if ($Mode -eq 'aot') {
    dotnet publish $proj -c Release -r win-x64 `
        -p:PublishAot=true `
        -p:OptimizationPreference=Size `
        -p:StripSymbols=true `
        -p:DebugType=None `
        @metaArgs `
        -o $Output --nologo
} else {
    dotnet publish $proj -c Release -r win-x64 --self-contained false @metaArgs -o $Output --nologo
}

if ($LASTEXITCODE -ne 0) {
    throw "publish 失败（退出码 $LASTEXITCODE）"
}

Get-ChildItem $Output -Filter *.pdb -ErrorAction SilentlyContinue | Remove-Item -Force

# 附带部署脚本与说明，方便下载后直接安装
foreach ($name in @('install.ps1', 'uninstall.ps1', 'install.cmd', 'uninstall.cmd')) {
    Copy-Item (Join-Path $PSScriptRoot $name) (Join-Path $Output $name) -Force
}
$sample = Join-Path $PSScriptRoot '..\agent.sample.json'
if (Test-Path -LiteralPath $sample) {
    Copy-Item -LiteralPath $sample (Join-Path $Output 'agent.sample.json') -Force
}
$readme = Join-Path $PSScriptRoot 'DEPLOY-AGENT.txt'
if (Test-Path -LiteralPath $readme) {
    Copy-Item -LiteralPath $readme (Join-Path $Output 'README.txt') -Force
}

$files = Get-ChildItem $Output -Recurse -File
"published to $Output : {0:N2} MB, {1} files" -f (($files | Measure-Object Length -Sum).Sum / 1MB), $files.Count

if (-not $NoZip) {
    $zipPath = "$Output.zip"
    if (Test-Path -LiteralPath $zipPath) {
        Remove-Item -LiteralPath $zipPath -Force
    }
    Compress-Archive -Path (Join-Path $Output '*') -DestinationPath $zipPath -Force
    "package: $zipPath ({0:N2} MB)" -f ((Get-Item -LiteralPath $zipPath).Length / 1MB)
}
