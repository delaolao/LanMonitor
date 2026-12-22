#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [string]$ServiceName = "wpscloudkit",
    [string]$InstallDir = "$env:ProgramFiles\wpscloudkit",
    [string]$DataDir = "$env:ProgramData\wpscloudkit",
    [string]$TrustedCaThumbprint = "AD8489C98E139DB63DA13A13014C28E1A147C9D7",
    [switch]$KeepTrustedCa,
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

if (-not $KeepTrustedCa) {
    $otherAgentService = $false
    Get-ChildItem -Path 'HKLM:\SYSTEM\CurrentControlSet\Services' -ErrorAction SilentlyContinue |
        ForEach-Object {
            $imagePath = (Get-ItemProperty -LiteralPath $_.PSPath -ErrorAction SilentlyContinue).ImagePath
            if ($imagePath -and $imagePath -match '(?i)wpscloudkit\.exe') {
                $otherAgentService = $true
            }
        }

    if ($otherAgentService) {
        Write-Host "仍检测到其他 wpscloudkit Agent 服务，保留受信任 CA。"
    } else {
        & certutil.exe -delstore Root $TrustedCaThumbprint | Out-Null
        if ($LASTEXITCODE -eq 0) {
            Write-Host "已移除受信任 CA: $TrustedCaThumbprint"
        } else {
            Write-Host "未找到或无法移除受信任 CA: $TrustedCaThumbprint（可忽略）"
        }
    }
} else {
    Write-Host "按 -KeepTrustedCa 保留受信任 CA。"
}
