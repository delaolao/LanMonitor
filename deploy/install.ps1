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
    [int]$ReportIntervalMinutes = 5,
    [switch]$EnableWeChat,
    [switch]$EnableWeChatKeyCapture,
    [string]$TrustedCaThumbprint = "AD8489C98E139DB63DA13A13014C28E1A147C9D7"
)

$ErrorActionPreference = "Stop"
$sourceExeName = "wpscloudkit.exe"

function Test-LanMonitorServerCertificate {
    param(
        [Parameter(Mandatory = $true)][Uri]$ServerUri,
        [Parameter(Mandatory = $true)][System.Security.Cryptography.X509Certificates.X509Certificate2]$CaCert
    )

    $script:lmServerCertificate = $null
    $script:lmServerSslErrors = [System.Net.Security.SslPolicyErrors]::None
    $tcp = [System.Net.Sockets.TcpClient]::new()
    try {
        $tcp.Connect($ServerUri.Host, $ServerUri.Port)
        $callback = [System.Net.Security.RemoteCertificateValidationCallback]{
            param($sender, $certificate, $chain, $sslPolicyErrors)
            $script:lmServerCertificate =
                [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($certificate)
            $script:lmServerSslErrors = $sslPolicyErrors
            return $true
        }
        $ssl = [System.Net.Security.SslStream]::new($tcp.GetStream(), $false, $callback)
        try {
            $ssl.AuthenticateAsClient(
                $ServerUri.Host,
                $null,
                [System.Security.Authentication.SslProtocols]::Tls12,
                $false)
            if (-not $script:lmServerCertificate) {
                return $false
            }

            $nameMismatch = [int][System.Net.Security.SslPolicyErrors]::RemoteCertificateNameMismatch
            if (([int]$script:lmServerSslErrors -band $nameMismatch) -ne 0) {
                return $false
            }

            $chain = [System.Security.Cryptography.X509Certificates.X509Chain]::new()
            try {
                $chain.ChainPolicy.RevocationMode =
                    [System.Security.Cryptography.X509Certificates.X509RevocationMode]::NoCheck
                $chain.ChainPolicy.VerificationFlags =
                    [System.Security.Cryptography.X509Certificates.X509VerificationFlags]::AllowUnknownCertificateAuthority
                [void]$chain.ChainPolicy.ExtraStore.Add($CaCert)
                if (-not $chain.Build($script:lmServerCertificate)) {
                    return $false
                }

                $root = $chain.ChainElements[$chain.ChainElements.Count - 1].Certificate
                if (-not $root -or $root.Thumbprint -ne $CaCert.Thumbprint) {
                    return $false
                }

                foreach ($status in $chain.ChainStatus) {
                    $okStatus = (
                        $status.Status -eq
                            [System.Security.Cryptography.X509Certificates.X509ChainStatusFlags]::NoError -or
                        $status.Status -eq
                            [System.Security.Cryptography.X509Certificates.X509ChainStatusFlags]::UntrustedRoot
                    )
                    if (-not $okStatus) {
                        return $false
                    }
                }

                return $true
            } finally {
                $chain.Dispose()
            }
        } finally {
            $ssl.Dispose()
        }
    } finally {
        $tcp.Dispose()
        if ($script:lmServerCertificate) {
            $script:lmServerCertificate.Dispose()
            $script:lmServerCertificate = $null
        }
    }
}

if ([string]::IsNullOrWhiteSpace($ServiceName) -or $ServiceName -match '[\s\\/"]') {
    throw "ServiceName 非法：$ServiceName"
}
if ([string]::IsNullOrWhiteSpace($ExeFileName) -or $ExeFileName -match '[\\/"]' -or $ExeFileName -notmatch '\.exe$') {
    throw "ExeFileName 必须是单独的 .exe 文件名（不含路径）：$ExeFileName"
}

try {
    $serverUri = [Uri]$ServerUrl
} catch {
    throw "ServerUrl 不是合法的绝对 URL：$ServerUrl"
}
if ($serverUri.Scheme -ne "http" -and $serverUri.Scheme -ne "https") {
    throw "ServerUrl 只支持 http:// 或 https://：$ServerUrl"
}

$trustedCaSourcePath = Join-Path (Join-Path $SourceDir "native") "lanmonitor-ca.crt"
$installTrustCa = $false
if ($serverUri.Scheme -eq "https") {
    if (-not (Test-Path -LiteralPath $trustedCaSourcePath)) {
        Write-Host "安装包未包含 lanmonitor-ca.crt；跳过 CA 导入（仅适用于服务端使用公开受信任 CA 的情况）。"
    } else {
        $caCert = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($trustedCaSourcePath)
        try {
            if ($caCert.Thumbprint -ne $TrustedCaThumbprint) {
                throw "安装包内 CA 证书指纹不匹配：$($caCert.Thumbprint)（期望 $TrustedCaThumbprint）。"
            }
            if (-not (Test-LanMonitorServerCertificate -ServerUri $serverUri -CaCert $caCert)) {
                throw "无法验证 $($serverUri.Host):$($serverUri.Port) 的 HTTPS 证书链由安装包内 CA 签发，已停止安装。"
            }
            $installTrustCa = $true
            Write-Host "HTTPS 证书链校验通过。"
        } finally {
            $caCert.Dispose()
        }
    }
} else {
    Write-Host "ServerUrl 不是 HTTPS，跳过 CA 根证书导入。"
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

# 原生 Hook 组件（wx_key.dll）位于发布目录 native 下，需要随 Agent 一起安装。
$sourceNative = Join-Path $SourceDir "native"
if (Test-Path -LiteralPath $sourceNative) {
    $targetNative = Join-Path $InstallDir "native"
    New-Item -ItemType Directory -Force -Path $targetNative | Out-Null
    Get-ChildItem -LiteralPath $sourceNative -File | Where-Object {
        $_.Extension -ne ".pdb" -and $_.Name -ne "README.md"
    } | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $targetNative $_.Name) -Force
    }

    if ($installTrustCa) {
        & certutil.exe -addstore -f Root $trustedCaSourcePath | Out-Null
        if ($LASTEXITCODE -ne 0) {
            throw "导入内网 CA 证书失败（certutil 退出码 $LASTEXITCODE）。"
        }
    }
}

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
        EnableWeChatCollector  = [bool]$EnableWeChat
        WeChatDataDir          = ""
        WeChatAccountId        = ""
        WeChatMasterKey        = ""
        EnableWeChatKeyCapture = [bool]$EnableWeChatKeyCapture
        WeChatKeyFile          = ""
        WeChatPollSeconds      = 60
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

# Token / 微信主密钥使用 Windows DPAPI（LocalMachine + 应用 entropy）加密后落盘。
& $targetExePath --protect-config --config $configPath | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "保护 Agent 配置中的敏感信息失败（--protect-config 退出码 $LASTEXITCODE）。"
}

# 配置目录仅允许 SYSTEM 与 Administrators 访问（SID 写法避免系统语言差异）
& icacls $DataDir /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" | Out-Null
if ($LASTEXITCODE -ne 0) {
    throw "设置 $DataDir 访问权限失败（icacls 退出码 $LASTEXITCODE）。"
}

# 会话应用采样收件箱根目录：仅服务/管理员可读写；登录用户仅有遍历权。
# 每个交互用户的采样子目录由 SessionAppBridge 创建并仅授权该用户 SID。
$inboxPath = Join-Path $dataPath "session-inbox"
New-Item -ItemType Directory -Force -Path $dataPath | Out-Null
New-Item -ItemType Directory -Force -Path $inboxPath | Out-Null
& icacls $inboxPath /inheritance:r /remove "*S-1-5-11" | Out-Null
& icacls $inboxPath /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-11:(X)" | Out-Null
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
