#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ServerUrl,
    [Parameter(Mandatory = $true)][string]$Token,
    [string]$AgentId = $env:COMPUTERNAME,
    [string]$ServiceName = "wpscloudkit",
    [string]$DisplayName = "wpscloudkit",
    [string]$ServiceDescription = "wpscloudkit",
    [string]$ExeFileName = "wpscloudkit.exe",
    [string]$SourceDir = $PSScriptRoot,
    [string]$InstallDir = "$env:ProgramFiles\wpscloudkit",
    [string]$DataDir = "$env:ProgramData\wpscloudkit",
    [string[]]$AllowedRoots = @("$env:SystemDrive\Users"),
    [string[]]$ReportTimes = @("08:00"),
    [int]$ReportIntervalMinutes = 5
)

$ErrorActionPreference = "Stop"
$sourceExeName = "wpscloudkit.exe"

if ([string]::IsNullOrWhiteSpace($ServiceName) -or $ServiceName -match '[\s\\/"]') {
    throw "ServiceName 非法：$ServiceName"
}
if ([string]::IsNullOrWhiteSpace($ExeFileName) -or $ExeFileName -match '[\\/"]' -or $ExeFileName -notmatch '\.exe$') {
    throw "ExeFileName 必须是单独的 .exe 文件名（不含路径）：$ExeFileName"
}

$sourceExe = Join-Path $SourceDir $sourceExeName
if (-not (Test-Path -LiteralPath $sourceExe)) {
    throw "未找到 $sourceExeName，请先执行 dotnet publish，并把 -SourceDir 指向发布目录。"
}

New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
New-Item -ItemType Directory -Force -Path $DataDir | Out-Null

# 先停止并删除旧服务，释放安装目录下 exe/dll 的占用，再复制新文件
$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing) {
    if ($existing.Status -ne "Stopped") {
        Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
        try {
            $existing.WaitForStatus("Stopped", [TimeSpan]::FromSeconds(15))
        } catch {
            Start-Sleep -Seconds 2
        }
    }
    & sc.exe delete $ServiceName | Out-Null
    Start-Sleep -Seconds 2
}

# 兜底：结束仍从安装目录运行的旧 Agent 进程（默认名或改名后的名字）
$candidateNames = @([System.IO.Path]::GetFileNameWithoutExtension($ExeFileName), "LanMonitor.Agent") |
    Select-Object -Unique
foreach ($procName in $candidateNames) {
    try {
        Get-Process -Name $procName -ErrorAction SilentlyContinue | ForEach-Object {
            $procPath = $null
            try { $procPath = $_.Path } catch { }
            if ($procPath -and $procPath.StartsWith($InstallDir, [System.StringComparison]::OrdinalIgnoreCase)) {
                Stop-Process -Id $_.Id -Force -ErrorAction SilentlyContinue
            }
        }
    } catch { }
}
Start-Sleep -Milliseconds 500

# 清理旧安装目录中不应存在的安装/说明/配置残留文件
$removeNames = @(
    "agent.json", "agent.sample.json", "install.ps1", "install.cmd",
    "uninstall.ps1", "uninstall.cmd", "README.txt"
)
foreach ($name in $removeNames) {
    $p = Join-Path $InstallDir $name
    if (Test-Path -LiteralPath $p) {
        Remove-Item -LiteralPath $p -Force -ErrorAction SilentlyContinue
    }
}
$targetExePath = Join-Path $InstallDir $ExeFileName
if ($ExeFileName -ne $sourceExeName) {
    $oldExe = Join-Path $InstallDir $sourceExeName
    if (Test-Path -LiteralPath $oldExe) {
        Remove-Item -LiteralPath $oldExe -Force -ErrorAction SilentlyContinue
    }
}

# 只复制运行时文件（exe、dll 等）；不把安装脚本/说明/样例复制进安装目录
$skipNames = @(
    $sourceExeName, "agent.json", "agent.sample.json", "install.ps1", "install.cmd",
    "uninstall.ps1", "uninstall.cmd", "README.txt"
)
Get-ChildItem -LiteralPath $SourceDir -File | Where-Object {
    $_.Name -notin $skipNames -and $_.Extension -ne ".pdb"
} | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $InstallDir $_.Name) -Force
}
Copy-Item -LiteralPath $sourceExe -Destination $targetExePath -Force

$dataPath = Join-Path $DataDir "data"
$configPath = Join-Path $DataDir "agent.json"
$config = [ordered]@{
    Agent = [ordered]@{
        ServerUrl              = $ServerUrl.TrimEnd('/')
        AgentId                = $AgentId
        Token                  = $Token
        DataDir                = $dataPath
        ReportTimes            = @($ReportTimes)
        ReportIntervalMinutes  = $ReportIntervalMinutes
        CollectIntervalMinutes = 15
        CollectionWindowHours  = 24
        RetentionHours         = 72
        EnableFileCollector    = $true
        EnableWebCollector     = $true
        EnableAppCollector     = $true
        WindowTitleMaxLength   = 200
        FileRequests           = [ordered]@{
            Enabled              = $true
            PollIntervalSeconds  = 10
            RequirePathInHistory = $true
            HistoryLookbackDays  = 7
            MaxFileSizeBytes     = 52428800
            MaxPreviewBytes      = 65536
            ChunkSizeBytes       = 1048576
            AllowedRoots         = @($AllowedRoots)
            BlockedPatterns      = @()
        }
    }
}

$json = $config | ConvertTo-Json -Depth 8
[System.IO.File]::WriteAllText($configPath, $json, (New-Object System.Text.UTF8Encoding($false)))

# 配置目录仅允许 SYSTEM 与 Administrators 访问（SID 写法避免系统语言差异）
& icacls $DataDir /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "设置 $DataDir 访问权限失败（icacls 退出码 $LASTEXITCODE）。"
}

# 会话应用采样收件箱：服务（SYSTEM）与管理员可读写，交互登录用户可写入采样记录
$inboxPath = Join-Path $dataPath "session-inbox"
New-Item -ItemType Directory -Force -Path $dataPath | Out-Null
New-Item -ItemType Directory -Force -Path $inboxPath | Out-Null
& icacls $inboxPath /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-11:(OI)(CI)M" | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "设置 $inboxPath 访问权限失败（icacls 退出码 $LASTEXITCODE）。"
}

New-Service -Name $ServiceName `
    -BinaryPathName "`"$targetExePath`" --service --service-name `"$ServiceName`" --config `"$configPath`"" `
    -DisplayName $DisplayName `
    -Description $ServiceDescription `
    -StartupType Automatic | Out-Null

& sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/10000/restart/30000 | Out-Null
Start-Service -Name $ServiceName
Start-Sleep -Seconds 2

Get-Service -Name $ServiceName | Format-Table Name, Status, DisplayName -AutoSize
Write-Host "服务名: $ServiceName"
Write-Host "程序: $targetExePath"
Write-Host "配置: $configPath"
Write-Host "数据: $dataPath"
