#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [string]$ServiceName = "wpscloudkit",
    [string]$InstallDir = "$env:ProgramFiles\wpscloudkit",
    [string]$DataDir = "$env:ProgramData\wpscloudkit",
    [switch]$Purge
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($InstallDir) -or [string]::IsNullOrWhiteSpace($DataDir)) {
    throw "安装目录与数据目录不能为空。"
}

$svc = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($svc) {
    if ($svc.Status -ne "Stopped") {
        Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
        Start-Sleep -Seconds 2
    }
    & sc.exe delete $ServiceName | Out-Null
    Start-Sleep -Seconds 2
} else {
    Write-Host "服务不存在: $ServiceName"
}

if (Test-Path -LiteralPath $InstallDir) {
    Remove-Item -LiteralPath $InstallDir -Recurse -Force
}

if ($Purge -and (Test-Path -LiteralPath $DataDir)) {
    Remove-Item -LiteralPath $DataDir -Recurse -Force
} elseif (Test-Path -LiteralPath $DataDir) {
    Write-Host "已保留数据目录: $DataDir（加 -Purge 可一并删除）"
}
