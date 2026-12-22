# LAN Monitor（局域网监控：Agent + 监控端）

> 当前版本：**v0.1.1** · 仓库：<https://github.com/delaolao/LanMonitor>

局域网终端行为采集与监控系统：

- **Agent（终端端）**：Windows 服务常驻，按计划采集并上报最近 24 小时的**只读元数据**（最近打开的文件、浏览器访问记录、前台应用使用时长），并按监控端请求回传受白名单约束的文件。
- **Server（监控端）**：Node.js 实现（零第三方依赖，跨 Windows / Linux / macOS），接收多终端上报、SQLite（Node 内置 `node:sqlite`）入库，提供管理 API、Web 看板和可选的原生 HTTPS，支持发起文件查看请求（meta/preview/download）并展示结果。

## 目录结构

```
src/LanMonitor.Agent/
├── Program.cs                    入口（--service / 控制台 / --collect-once / --report-once）
├── AgentOptions.cs               配置模型
├── ConfigLoader.cs               配置加载
├── AgentJsonContext.cs / Dtos.cs JSON 源生成上下文与 DTO（AOT 兼容）
├── AgentLog.cs                   轻量文件日志
├── PhaseMetrics.cs               阶段耗时 / CPU / IO / 内存指标
├── SecretProtector.cs            Token、微信主密钥的 DPAPI 保护
├── AgentRunner.cs                采集 / 上报 / 文件请求 / 前台采样循环编排
├── Storage/EventStore.cs         SQLite 本地缓冲（file_events / web_events / app_usage）
├── WeChat/                       微信 4.x SQLCipher 解密、增量采集与登录事件抓密钥
├── native/                       wx_key.dll、内网 CA 证书
├── Collectors/
│   ├── FileRecentCollector.cs    直接解析 Recent .lnk 二进制（无 COM 依赖），取最近打开的文件
│   ├── WebHistoryCollector.cs    Chrome / Edge / Brave / Firefox 历史库只读查询
│   └── AppUsageService.cs        前台窗口 5s 采样，按分钟汇总活跃秒数
├── Services/
│   ├── CollectionService.cs      定时采集周期 + 过期清理
│   ├── ReporterService.cs        定时/间隔上报（未上报增量、分批、失败保留）
│   ├── FileRequestWorker.cs      拉取文件请求 → 校验 → meta/preview/download
│   └── WindowsServiceHost.cs     最小 P/Invoke 服务宿主（不依赖 Hosting 框架）
└── Security/PathPolicy.cs        根目录白名单 + 敏感文件拦截 + 重解析点拒绝
server/                         监控端（Node.js，无第三方依赖，跨平台）
├── main.js                     入口 + Agent API + 管理 API + 静态看板
├── store.js                    SQLite 存储（node:sqlite；表结构与旧 .NET 版一致）
├── config.js                   配置加载（跨平台路径）
├── package.json                Node >= 22.5，无 dependencies
└── public/                     看板静态文件（index.html / app.js / style.css）
deploy/install.ps1 / uninstall.ps1  Agent 服务安装/卸载（Windows）
deploy/publish-agent.ps1            Agent 发布脚本（aot / fdd）
deploy/lanmonitor-server.service    监控端 systemd 单元样例（Linux）
tools/stub_server.py                仅用于 Agent 联调的桩服务端
agent.sample.json                   配置样例
server.sample.json                  监控端配置样例
design/lanmao/                      看板 UI 预览、图标源文件与导出资源
```

## 构建与体积

需要 .NET 10 SDK（Windows）。Agent 已固定 `RuntimeIdentifier=win-x64`，不会再打包其他平台的 SQLite 原生库。

**Agent 两种发布方式**（推荐使用脚本）：

```powershell
# 1) Native AOT：免安装 .NET 运行时，发布目录约 7.8 MB（exe 约 5.8 MB + e_sqlite3.dll 约 1.9 MB），另附安装脚本
deploy\publish-agent.ps1 -Mode aot

# 2) 框架依赖：最小约 2.5 MB，但目标机需已安装 .NET 10 运行时
deploy\publish-agent.ps1 -Mode fdd
```

- 发布脚本同时把可部署文件（exe、`e_sqlite3.dll`、`native\wx_key.dll`、`native\lanmonitor-ca.crt`、`install.ps1`、`uninstall.ps1`、`agent.sample.json`、`README.txt`）打包成 `publish-agent.zip`（约 3.9 MB），供监控端页面下载分发。重新发布前请先停止正在运行的 Agent（否则 `publish-agent\` 中的 exe 被占用）。
- 旧的 `bin\Release` 目录曾因未指定 RID 把各平台 SQLite 原生库（约 33 MB）全部拷贝，导致约 34.9 MB；现在 Release 构建输出约 2.5 MB。分发请使用 `publish-agent\`，不要直接分发 `bin\` 目录。
- Native AOT 发布时 NuGet 会提示 `Microsoft.DotNet.ILCompiler 10.0.11` 的安全通告；ILCompiler 只是编译期工具，不会进入最终 exe（SDK 默认锁定版本，显式覆盖会导致构建失败）。
- 监控端（Node.js）无需构建、无需 `npm install`，直接运行 `node server/main.js`（要求 Node.js >= 22.5，推荐 24 LTS，使用内置 `node:sqlite`）。

## 配置

配置查找顺序：环境变量 `LANMONITOR_CONFIG` → `%ProgramData%\wpscloudkit\agent.json` → 程序目录 `agent.json`。
配置节为 `Agent`，字段见 `AgentOptions.cs` / `agent.sample.json`。

- 上报时间：按 `ReportIntervalMinutes` 周期上报（默认 5 分钟）；`ReportTimes` 可额外指定每日固定时刻（`HH:mm`），两者取最近触发时刻。Agent（含服务）启动后约 8 秒会先采集并上报一次。
- 采集窗口与上报窗口均为 `CollectionWindowHours`（默认 24 小时）。
- 上报成功后记录标记 `reported=1`；失败时保留在本地，等下一周期重试（指数语义由调度周期保证，不做无限重试）。
- 本地缓冲保留 `RetentionHours`（默认 72 小时），超出即清理；文件和网页事件上报成功后立即删除本地明细（仅保留去重哈希与文件路径哈希），微信消息上报后不保留正文/会话/发送者信息；应用使用记录在上报超过 1 小时后清理，避免长期保留窗口标题。
- 配置在进程启动时读取一次，修改后需重启 Agent/服务生效。

## 调试运行

```powershell
$env:LANMONITOR_CONFIG = "D:\path\agent.json"

# 跑一次采集（文件 + 网页），打印缓冲统计
dotnet run --project src/LanMonitor.Agent -- --collect-once

# 把窗口中未上报记录发一次
dotnet run --project src/LanMonitor.Agent -- --report-once

# 完整运行（控制台模式，模拟服务内的工作循环）
dotnet run --project src/LanMonitor.Agent
```

`--collect-once` 不启动前台应用采样服务；`AppUsageService` 只在完整运行/服务模式下采样。

Release 版 Agent 为 WinExe（不显示控制台窗口）；调试请使用默认的 Debug 构建（`dotnet run`，Exe + 控制台输出），或查看数据目录下的 `logs\agent-yyyyMMdd.log`。

## 服务安装

先发布到目录，再以管理员身份执行：

```powershell
deploy\publish-agent.ps1 -Mode aot
deploy\install.ps1 -SourceDir "publish-agent" -ServerUrl "https://192.168.1.10:9527" -Token "YOUR_TOKEN" -AgentId "PC-001"
```

脚本会：只复制运行时文件（exe、`e_sqlite3.dll`、`native\wx_key.dll` 等，不再把安装脚本/README/样例复制进 Program Files）→ 对 HTTPS 安装校验证书链/CA 指纹后导入随包内网 CA → 生成 `C:\ProgramData\wpscloudkit\agent.json` → 收紧配置目录权限（仅 SYSTEM/Administrators）→ 注册并启动服务（自动启动、失败自动重启）。升级时旧版本遗留在安装目录的脚本/说明文件也会被自动清理。默认 exe/服务名均为 `wpscloudkit`，发布产物为 `wpscloudkit.exe`（产品元数据也已改为 `wpscloudkit`）。

**可选的命名/路径参数**（白标用途，不是隐身手段；管理员始终能在服务/进程列表看到，不要伪装成 Windows 系统组件）：

- `-ServiceName`（默认 `wpscloudkit`）、`-DisplayName`、`-ServiceDescription`
- `-ExeFileName`（默认 `wpscloudkit.exe`，决定任务管理器“详细信息”页的映像名；“进程”页友好名称由 exe 元数据决定，发布时用 `-ExeDescription/-ProductName` 修改）
- `-InstallDir`、`-DataDir`（自定义数据目录时服务会以 `--config` 指向 `$DataDir\agent.json`）
- 可执行文件属性的产品名/公司/描述由发布时决定：`deploy\publish-agent.ps1 -ProductName "..." -CompanyName "..." -ExeDescription "..."`（默认值保持原样）
- 卸载时若改过服务名/目录，需带相同参数：`deploy\uninstall.ps1 -ServiceName "..." -InstallDir "..." -DataDir "..."`
- 真正的配置是数据目录下的 `agent.json`（只有 SYSTEM/Administrators 可读；其中的 `Token` 与 `WeChatMasterKey` 使用 Windows DPAPI 加密保存，安装脚本会调用 `--protect-config` 自动处理）；安装目录现在只剩运行时二进制。DPAPI 使用 LocalMachine 范围 + 应用 entropy，主要防明文落盘/离线复制，不能阻止本机管理员提权解密。

如果运行 `.\install.ps1` 时提示“脚本未签名、禁止运行”（PowerShell 执行策略拦截），在同一个管理员窗口先执行 `Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass`，或使用包内的 `install.cmd`（内部已加 `-ExecutionPolicy Bypass`）。注意必须以管理员身份运行。

卸载：`deploy\uninstall.ps1`（加 `-Purge` 同时删除数据目录；默认在没有其他 `wpscloudkit.exe` 服务时移除随包内网 CA，`-KeepTrustedCa` 可保留）。

### Token 与 AgentId

- **Token（令牌）**：不是系统生成或签到下发的，由管理员自己设定，只是监控端和终端两边必须一致的一串密钥。
  - `SharedAgentToken` 非空时：所有终端用同一个令牌，`agent_id` 任意（首次上报自动登记）。
  - 要按终端分配令牌：把 `SharedAgentToken` 留空，在监控端 `server.json` 配置
    `"AgentTokens": { "PC-001": "令牌1", "PC-002": "令牌2" }`，终端 `-AgentId` 必须与键名完全一致（区分大小写），`-Token` 填对应值。
  - 部署面板的“选择令牌”下拉按配置的令牌条目生成：共享令牌算一项，`AgentTokens` 每个终端各一项；只有一个条目时自动填入并隐藏下拉；选择“按终端：X”会同时填入该终端的令牌和 AgentId。
  - 令牌没有格式校验，但建议 32 位以上随机字符串，只用字母、数字、`-`、`_`（它放在 HTTP `Authorization: Bearer ...` 头里）。
    生成示例：
    ```powershell
    $bytes = New-Object byte[] 32
    [System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    [Convert]::ToBase64String($bytes).Replace('+','-').Replace('/','_').TrimEnd('=')
    ```
  - 令牌在监控端 `server.json` 中仍为明文；Agent 端 `agent.json` 的 `Token` 由 DPAPI 加密保存。未匹配时上报返回 401，Agent 日志会显示 `report rejected: status=401`。
  - **不用人脑记令牌**：登录监控端后，“部署 Agent（Windows）”面板会列出当前配置的令牌（共享令牌 / 按终端令牌；默认隐藏可点“显示”），并自动填入当前访问地址、生成可复制的安装命令，还能下载一键部署脚本。
- **AgentId**：终端标识，安装脚本省略 `-AgentId` 时默认取本机计算机名（`$env:COMPUTERNAME`，如 `DESKTOP-63C72T3`）；
  Agent 配置里 `AgentId` 留空时同样回退到计算机名（`Environment.MachineName`）。
  `PC-001` 只是示例，不是固定格式；同一监控端下必须唯一，建议只使用字母、数字、`-`、`_`、`.`（如 `PC-001`、`LAB-A01`）。
  监控端按 `agentId` 区分终端、保存上报和文件请求；修改 AgentId 会变成一个新终端，旧数据仍留在原 ID 下。
  首次上报时凭有效令牌自动登记，无需在监控端预先添加终端。

## 监控端（Server，Node.js）

### 环境要求

- Node.js >= 22.5（内置 `node:sqlite`；推荐 24 LTS 及以上）。
- 无第三方 npm 依赖，不需要 `npm install`；跨 Windows / Linux / macOS。
- 数据库 schema 与旧 .NET 版监控端完全一致，旧的 `monitor.db` 可直接复用。

### 配置与运行

配置查找顺序：环境变量 `LANMONITOR_SERVER_CONFIG` → Windows 为 `%ProgramData%\LanMonitorServer\server.json`，Linux 为 `/etc/lanmonitor/server.json` → `server/` 目录下的 `server.json`（字段见 `server.sample.json`）。

```powershell
# Windows PowerShell
Copy-Item server.sample.json server.json
# 修改 ListenUrl / AdminPassword / SharedAgentToken（或 AgentTokens）等
$env:LANMONITOR_SERVER_CONFIG = "D:\path\server.json"
node server/main.js
```

```bash
# Linux
cp server.sample.json /etc/lanmonitor/server.json
LANMONITOR_SERVER_CONFIG=/etc/lanmonitor/server.json node /opt/lanmonitor/server/main.js
```

启动后访问 `http://<监控端IP>:9527/` 或 `https://<监控端IP>:9527/`，用 `AdminUser` / `AdminPassword` 登录看板。

- 登录后左侧 **账户设置** 可修改管理员账号/密码：修改结果保存在数据库 `server_meta` 表（密码为 scrypt 加盐哈希），并清除所有登录会话，需要用新账号密码重新登录；数据库中有自定义记录时优先于 `server.json` 的默认 `AdminUser`/`AdminPassword`。
- 忘记自定义账号密码时，可删除数据库中的 `admin_credential` 记录后重启服务，回退到 `server.json` 中的账号密码：`node -e "const {DatabaseSync}=require('node:sqlite'); const db=new DatabaseSync('数据库路径'); db.exec(\"DELETE FROM server_meta WHERE key='admin_credential'\"); db.close();"`
- `ListenUrl` 默认 `http://0.0.0.0:9527`；启用 TLS 时设为 `https://0.0.0.0:9527`。
- `TlsCert` / `TlsKey`：可选。两者都配置时服务端使用原生 Node HTTPS（TLS 1.2+），相对路径相对**配置文件所在目录**解析；证书必须包含客户端访问地址的 SAN（例如 `IP:172.17.4.225`）。`TlsCaCert` 可指定供部署脚本下发的 CA 证书；`install.ps1` 只在 HTTPS 安装时核对 CA 指纹并验证服务端证书链，然后才导入 Windows 受信任根证书存储。
- `DatabasePath` 留空时按平台取默认值：Windows `%ProgramData%\LanMonitorServer\monitor.db`、Linux `/var/lib/lanmonitor/monitor.db`、macOS `/usr/local/var/lanmonitor/monitor.db`；首次启动自动建表。写相对路径时相对**配置文件所在目录**解析，不依赖进程工作目录。
- `AgentPackagePath`：Agent 下载包（zip）的路径，可留空；相对路径相对**配置文件所在目录**解析。留空时依次查找：`DatabasePath` 同目录下的 `agent-package.zip` → `server/agent-package.zip` → `server/../publish-agent.zip`。文件不存在时页面不显示下载链接，下载接口返回 404。
- 配置只在进程启动时读取一次，修改后需重启进程。
- `SharedAgentToken` 非空时，任意 `agent_id` 凭该令牌上报并自动登记为终端；`AgentTokens` 可按终端分配独立令牌。两者至少配置一个。
- 管理接口使用登录后下发的 HttpOnly 会话 Cookie；HTTPS 下自动带 `Secure`；未登录访问 `/api/admin/*` 返回 401。
- 生产环境请使用 HTTPS。除内置 `TlsCert`/`TlsKey` 外，也可以置于 Nginx/Caddy 反向代理之后；不要把 Token、浏览记录、文件内容或微信文本长期暴露在明文 HTTP 上。

### 内网 HTTPS（自建 CA + IP SAN）

没有域名时，推荐给服务器签发带 IP SAN 的证书，客户端信任自建 CA：

1. 生成一个内网 CA（建议 CA 私钥离线保存）和服务器证书，SAN 写 `IP:<监控端IP>`；CA 证书可长期使用，服务器证书按需续签。
2. 把服务器证书和私钥放到监控端受保护目录，设置 `TlsCert`、`TlsKey`，并把 `ListenUrl` 改为 `https://0.0.0.0:9527`，重启监控端服务。`ListenUrl` 的协议必须与证书配置一致：配置了证书但使用 `http://` 会直接拒绝启动。
3. 在 Agent 终端和管理浏览器电脑上，把 **CA 根证书**导入 `LocalMachine\Trusted Root Certification Authorities`，不要关闭 Agent 的 TLS 证书校验。
4. Agent 安装包内的 `native\lanmonitor-ca.crt` 会由安装脚本自动导入；`TlsCaCert` 配置后，网页生成的一键部署脚本也会内嵌 CA 并在下载安装包前自动导入。已有 Agent 需要手工导入 CA 并把 `ServerUrl` 改为 `https://...`。

`install.ps1` 只在 `ServerUrl` 为 HTTPS 时导入 CA：先核对 CA 指纹并验证服务端证书链，再写入根证书库；HTTP 安装不会改动系统信任库。卸载脚本在没有其他 `wpscloudkit.exe` 服务时会移除该受信任 CA，可用 `-KeepTrustedCa` 保留。

如果重新生成 CA，需要同步更新 `deploy/install.ps1` 与 `deploy/uninstall.ps1` 的 `-TrustedCaThumbprint` 默认值（或在安装/卸载时显式传入新指纹），否则安装会拒绝信任新 CA。

注意：证书 SAN 必须与访问 IP 一致；如果监控端 IP 变化，需要重签证书或把新 IP 加进 SAN。HSTS 对 IP 字面量的浏览器效果有限，但 TLS 本身仍然生效。

### 跨平台部署

**推荐目录约定（Linux FHS）**

| 用途 | 路径 | 权限/属主 | 说明 |
| --- | --- | --- | --- |
| 程序代码（只读） | `/opt/lanmonitor/server/` | root:root，755 | 拷贝 `server/` 目录，无需 node_modules |
| 配置文件 | `/etc/lanmonitor/server.json` | root:lanmonitor，640 | 含管理员密码、终端令牌，禁止其他用户读取 |
| 数据目录 | `/var/lib/lanmonitor/` | lanmonitor:lanmonitor，750 | 放 `monitor.db`（+ WAL/SHM）；可顺带放 `agent-package.zip` |
| 运行日志 | systemd journal | — | 进程 stdout/stderr，由 `journalctl -u lanmonitor-server` 查看 |
| Agent 安装包 | `/var/lib/lanmonitor/agent-package.zip`（或 `AgentPackagePath` 指定） | 服务可读 | 也可放 `/opt/lanmonitor/server/agent-package.zip` |

**Linux（systemd，推荐）**：直接拷贝 `server/` 目录即可（无 node_modules）。

```bash
sudo useradd --system --home /var/lib/lanmonitor --shell /usr/sbin/nologin lanmonitor
sudo mkdir -p /opt/lanmonitor/server /etc/lanmonitor /var/lib/lanmonitor
sudo cp -r server/. /opt/lanmonitor/server/
sudo cp publish-agent.zip /var/lib/lanmonitor/agent-package.zip
sudo cp server.sample.json /etc/lanmonitor/server.json
# 编辑 /etc/lanmonitor/server.json：AdminPassword、SharedAgentToken/AgentTokens；
# 建议显式写绝对路径：
#   "DatabasePath": "/var/lib/lanmonitor/monitor.db"
#   "AgentPackagePath": "/var/lib/lanmonitor/agent-package.zip"
sudo chown -R root:root /opt/lanmonitor/server
sudo chown -R root:lanmonitor /etc/lanmonitor
sudo chown -R lanmonitor:lanmonitor /var/lib/lanmonitor
sudo chmod 640 /etc/lanmonitor/server.json
sudo chmod 750 /var/lib/lanmonitor
sudo cp deploy/lanmonitor-server.service /etc/systemd/system/
sudo systemctl daemon-reload && sudo systemctl enable --now lanmonitor-server
# 日志：journalctl -u lanmonitor-server -f；访问 https://<服务器IP>:9527/（启用 TLS 时）
```

systemd 单元样例使用 `/usr/bin/node`（Node.js ≥ 22.5，推荐 24 LTS，建议用发行版/官方源安装），若 `which node` 路径不同请修改 `ExecStart`。单元已设置 `ProtectSystem=strict`、`PrivateTmp`、`ReadWritePaths=/var/lib/lanmonitor`，除数据目录外程序与配置目录均只读。

如果对外只开放 443/80：把 `ListenUrl` 设为 `http://127.0.0.1:9527`，用 Nginx/Caddy 反向代理并转发 `Host`（或 `X-Forwarded-Host`/`X-Forwarded-Proto`），防火墙只放行 443/80。

**macOS**：默认配置查找 `/usr/local/etc/lanmonitor/server.json`，数据库默认 `/usr/local/var/lanmonitor/monitor.db`；也可用 `LANMONITOR_SERVER_CONFIG` 指定配置路径，配合 launchd 托管。程序放只读目录（如 `/usr/local/opt/lanmonitor/server`），配置与数据目录按上面的属主/权限原则设置即可。

**Windows Server**：可直接 `node server\main.js` 前台运行，或用 NSSM / WinSW / 任务计划程序托管为开机自启服务，并设置环境变量 `LANMONITOR_SERVER_CONFIG` 指向配置文件。

**备份**：停止服务后拷贝 `/var/lib/lanmonitor/monitor.db`（连同 `-wal`/`-shm`），或在线执行 `sqlite3 /var/lib/lanmonitor/monitor.db ".backup '/var/lib/lanmonitor/backup-YYYYMMDD.db'"`；同时备份 `/etc/lanmonitor/server.json`。

### Agent 分发（免登录下载）

- `GET /api/public/agent-package`：返回 `{ available, filename, size }`，页面据此决定是否显示下载链接。
- `GET /api/public/agent-download`：直接下载 `LanMonitor-Agent.zip`（公开接口，不需要登录或 Cookie）。
- 部署时把 `publish-agent.zip` 放到 `server/agent-package.zip`，或在 `server.json` 中用 `AgentPackagePath` 指定 zip 路径，重启监控端即可。
- zip 内已包含 `install.ps1` / `uninstall.ps1` / `README.txt`，终端解压后以管理员身份运行安装脚本即可部署。
- 登录页和登录后的页头都会显示“下载 Agent”链接。
- 登录后的“部署 Agent”面板可查看令牌、编辑 AgentId/允许目录、复制安装命令，或下载 `deploy-<AgentId>.ps1` 一键部署脚本（在终端以管理员身份运行后，会自动下载 Agent 包、解压并调用 `install.ps1`）。部署脚本内含令牌，请按敏感文件保管。

### 看板能力

- 概览：分“运行概况”和“采集记录”两组。“运行概况”展示终端数（含近 10 分钟活跃终端数）、上报批次数、待处理请求数；“采集记录”展示文件、网页、应用记录数，以及独立的**微信聊天**卡片（消息总数、会话数、覆盖终端数）。
- 终端列表：最近上报时间、最近活动、文件/网页/应用/微信消息数、待处理请求数（微信列同时显示该终端的会话数）；带“活跃/离线”状态，可勾选“仅显示活跃终端（10 分钟内）”（选择记在浏览器本地），并支持删除某个终端及其全部历史数据。每个终端可在终端 ID 下方“添加/编辑备注”（仅显示用，不改 AgentId，也会显示在终端详情标题中）。旧测试终端不会自动消失，需手动删除或过滤。
- 终端详情：文件访问 / 网页浏览 / 应用使用三个分页，支持搜索（路径、URL、标题等）；另有“终端设置”页签用于远程调整文件请求白名单。
- 终端详情：**微信聊天**（实验性）分页：读取本机 WeChat 4.x 本地数据库中的文本消息，支持按会话筛选、关键词搜索；默认关闭，需在 Agent 配置 `EnableWeChatCollector=true` 并提供 `WeChatMasterKey`，或开启 `EnableWeChatKeyCapture=true` 由登录事件 Hook 捕获主密钥；支持可选 `WeChatDataDir`/`WeChatAccountId`。只采集文本消息（`local_type=1`），不采集图片/语音/文件内容。
- 文件请求：新建 `meta` / `preview` / `download` 请求，查看状态（pending/done/failed）、失败原因、内容大小；对已完成请求可在线预览文本或下载（下载文件名为原文件名，不再使用 `file-<id>`）；每行提供“删除”按钮，可清除请求记录及已保存内容。
- 立即采集上报：终端详情头部有“立即采集上报”按钮，向 Agent 下发 `collect_now` 指令；Agent 在下一次轮询（默认 5~10 秒）立即执行一次采集并上报，无需等周期。
- Agent 分发：登录页与页头提供“下载 Agent”链接（无需登录），下载包含安装脚本的部署压缩包。
- 部署 Agent 面板（登录后）：显示/复制当前令牌（共享令牌或按终端令牌）、自动填充监控端地址、编辑 AgentId 与 AllowedRoots、一键复制安装命令、下载一键部署脚本。
- 侧边栏底部提供 GitHub 仓库入口，新标签页打开项目主页。
- 每 15 秒自动刷新。

### 远程终端设置（AllowedRoots 等）

管理员登录后进入某个终端详情 → “终端设置”页签，可远程修改（不需要到终端上改配置）：

- `AllowedRoots`：允许读取的根目录，每行一个绝对路径；不同终端可分别设置（例如某台有 `D:\Docs`，另一台有 `E:\Work`）。
- `RequirePathInHistory`：是否要求请求路径出现在近期文件访问历史中。
- `HistoryLookbackDays`：历史回溯天数（1~365）。

工作方式与注意事项：

- 保存后服务端写入 `agent_settings` 表并递增版本（记录 `updatedBy` / `updatedAt`）；Agent 在文件请求轮询时携带已应用版本 `cfgv=N`，服务端在响应里附带 `settings`；版本更新的设置会被 Agent 应用，**无需重启 Agent**。
- Agent 会把远程设置落到数据目录 `remote-settings.json`，服务重启后仍沿用（优先于本地 `agent.json` 的对应项）；未下发远程设置时继续用本地配置。
- 终端设置页显示“终端已应用版本”，等于当前版本即已生效，否则等待 Agent 下一次轮询（间隔由 Agent 的 `PollIntervalSeconds` 决定，约 5~10 秒）。
- Agent 在启动以及应用远程设置后，会通过 `POST /api/v1/agent/state` 上报当前生效配置（`allowedRoots` / `requirePathInHistory` / `historyLookbackDays`）。未下发远程设置时，终端设置表单会自动载入这份当前生效配置（例如本地默认的 `C:\Users`），追加 `D:\Docs` 时记得同时保留需要的目录——保存会整体覆盖 `AllowedRoots`。
- 下发通道就是文件请求轮询，所以 Agent 端 `FileRequests.Enabled` 需为 `true`；旧版 Agent 二进制不识别 `settings` 字段，需更新 Agent 后才能远程下发。
- 修改白名单不会自动重试以前失败的请求，需要重新创建文件请求。
- 接口：`GET/PUT /api/admin/agents/{id}/settings`（PUT body：`{ "allowedRoots": ["..."], "requirePathInHistory": true, "historyLookbackDays": 7 }`），仅登录管理员可访问。

### 端到端流程

1. 启动监控端，终端 Agent 配置 `ServerUrl`、`Token`、`AgentId`（并设置文件请求的 `AllowedRoots`）。
2. Agent 定期采集文件/网页/应用使用（前台采样），按 `ReportTimes` / `ReportIntervalMinutes` 上报；监控端按 `batch_id` 幂等入库。
3. 看板出现终端及数据；管理员在终端详情 → 新建请求，填写绝对路径与模式。
4. Agent 拉取 pending 请求 → 按白名单/敏感拦截/历史路径校验 → 只读回传分块与结果。
5. 监控端校验分块完整性、SHA-256 后保存内容（meta 只有元数据），状态变为 done；失败则记录错误码（如 `path_outside_allowed_roots`、`path_blocked`、`not_found`）。
6. 看板查看状态、预览或下载内容。

### 管理 API 一览

- `POST /api/admin/login`、`POST /api/admin/logout`、`GET /api/admin/me`、`PUT /api/admin/credentials`（修改管理员账号/密码，body `{ currentPassword, username?, newPassword?, confirmPassword? }`）
- `GET /api/admin/deploy-info`（登录后；返回当前访问地址推断、已配置的令牌、安装包信息、可选的内网 CA 证书内容；响应 `Cache-Control: no-store`）
- `GET /api/admin/overview`
- `GET /api/admin/agents`（可选 `?active_minutes=10` 仅返回最近有活动的终端，返回含 `alias`）、`DELETE /api/admin/agents/{id}`（删除终端及其历史事件/请求/设置）、`PUT /api/admin/agents/{id}/alias`（设置/清除显示备注，body `{ "alias": "..." }`）
- `GET /api/admin/agents/{id}/settings`、`PUT /api/admin/agents/{id}/settings`（远程下发白名单等设置并递增版本）
- `POST /api/admin/agents/{id}/sync`（下发 `collect_now` 指令，Agent 下次轮询时立即采集并上报）
- `GET /api/admin/events?agent_id=&type=files|web|apps&q=&limit=&offset=`
- `POST /api/admin/requests`（body: `{agentId, path, mode}`）
- `GET /api/admin/requests?agent_id=&status=&limit=`
- `GET /api/admin/requests/{id}`、`GET /api/admin/requests/{id}/content[?download=1]`
- `DELETE /api/admin/requests/{id}`（删除文件请求记录及已保存内容）

## 与监控端的接口契约

所有请求带 `Authorization: Bearer <Token>` 与 `X-Agent-Id` 头；`<base>` 为 `ServerUrl`。

### 1. 上报

`POST <base>/api/v1/report`

```json
{
  "agent_id": "PC-001",
  "batch_id": "uuid",
  "window_start": "2026-12-16T10:00:00.0000000Z",
  "window_end": "2026-12-17T10:00:00.0000000Z",
  "files": [
    { "ts": "...", "path": "D:\\docs\\a.docx", "action": "open", "app": "", "source": "recent_lnk" }
  ],
  "web": [
    { "ts": "...", "url": "https://example.com/x", "title": "...", "browser": "Edge", "profile": "Default" }
  ],
  "apps": [
    { "ts": "...", "process": "chrome.exe", "title": "...", "active_seconds": 60 }
  ]
}
```

服务端返回 2xx 即视为成功，Agent 才把该批记录标记为已上报。

### 2. 拉取文件请求

`GET <base>/api/v1/requests?agent_id=PC-001&status=pending[&cfgv=3]`

```json
{
  "requests": [
    { "id": "req-1", "path": "D:\\docs\\a.docx", "mode": "download" }
  ],
  "settings": {
    "version": 3,
    "allowedRoots": ["D:\\Docs"],
    "requirePathInHistory": false,
    "historyLookbackDays": 7
  },
  "commands": [
    { "id": 5, "type": "collect_now" }
  ]
}
```

`mode` 取值：`meta`（元数据）、`preview`（前 `MaxPreviewBytes` 字节）、`download`（分块整文件）。
`settings` 为 `null` 表示该终端未下发远程设置。`cfgv` 是 Agent 当前已应用版本（可选，用于服务端记录确认状态）。
`commands` 为待执行的一次性指令（`type=collect_now` 表示立即采集并上报）；服务端返回后即标记为已下发。

文件内容下载（`download=1`）返回的 `Content-Disposition` 使用原文件名（`filename="..."` + RFC 5987 `filename*=UTF-8''...`）。

### 3. 分块回传

`POST <base>/api/v1/file-chunk?request_id=req-1&seq=0&total=1[&partial=true]`

请求体为原始二进制（`application/octet-stream`）。`preview` 固定 `seq=0&total=1`，内容被截断时额外带 `partial=true`。

### 4. 结果回执

`POST <base>/api/v1/requests/{id}/result`

成功示例：`{"status":"done","mode":"download","size":12345,"sha256":"<hex>"}`；失败：`{"status":"failed","error":"path_outside_allowed_roots"}`。

错误码：`unsupported_mode`、`path_not_absolute`、`bad_path`、`no_allowed_roots`、`path_outside_allowed_roots`、`path_blocked`、`is_directory`、`not_found`、`reparse_point_blocked`、`path_not_in_history`、`file_too_large`、`file_changed_during_read`、`upload_failed`、`internal_error: ...`。

### 5. 上报当前生效配置

`POST <base>/api/v1/agent/state`

```json
{
  "allowedRoots": ["C:\\Users", "D:\\Docs"],
  "requirePathInHistory": true,
  "historyLookbackDays": 7
}
```

Agent 启动时及应用远程设置后调用；服务端存入 `agent_state` 表，供“终端设置”页面显示 Agent 当前生效配置（未下发远程设置时作为表单初值）。需要带常规的 Agent 鉴权头。

## 安全约束（默认生效）

- 只读采集：文件采集只解析 `.lnk` 与查询浏览器历史库副本，不读取文件内容；文件回传只在请求时发生。
- 路径白名单：`FileRequests.AllowedRoots` 为空时全部拒绝；仅允许绝对路径且必须落在根目录内。
- 内置敏感拦截表：密钥/凭据类扩展名（`*.kdbx`、`*.pem`、`*.key`、`*.pfx` 等）、`AppData\...\Credentials`、`.ssh`、浏览器 `Login Data`/`Cookies`/`Web Data`、Firefox `logins.json`/`key4.db` 等；可通过 `BlockedPatterns` 叠加而非取消。
- 重解析点（符号链接/联接）直接拒绝；目录直接拒绝。
- `RequirePathInHistory=true` 时，仅允许读取最近 `HistoryLookbackDays` 天内出现在文件事件里的路径。
- 文件回传只读（`FileAccess.Read`，共享读+删除），不写、不删、不执行。
- 服务端数据通道使用配置的 `Token` 鉴权，生产环境应使用 HTTPS。
- 超出上报窗口（默认 24h）仍未上报的记录不会补发，会保留到 `RetentionHours` 后被清理。

## Agent 运行形态与隐蔽性

已落实（常规采集不依赖注入、加壳或安全软件绕过；微信主密钥捕获是唯一可选的注入能力）：

- **无界面**：Release 为 WinExe，不显示控制台窗口、无托盘图标、无弹窗、无桌面快捷方式。
- **服务化**：以 `--service` 走 Windows 服务控制流程（默认服务名 `wpscloudkit`，LocalSystem 账户，开机自启、失败自动重启）；服务不监听任何入站端口，仅主动出站到监控端。
- **低占用**：Native AOT 原生可执行文件，无 .NET 运行时依赖、无常驻诊断端口；采集每 15 分钟一次、前台采样每 5 秒一次、无界面无动画。
- **数据与配置隔离**：配置/数据/日志位于 `%ProgramData%\wpscloudkit`，目录权限仅 SYSTEM 与 Administrators；程序位于 `Program Files`，普通用户无法替换或删除。
- **防普通用户操作**：Windows 服务默认只允许管理员和 SYSTEM 停止/配置，普通用户无法通过任务管理器或 `sc stop` 停掉它。
- **建议**：给 exe 做代码签名（减少安全软件误报），并在部署前按单位制度向使用者明示。

明确不做：隐藏进程/驱动、rootkit、AV/EDR 绕过、自保护驱动。微信主密钥捕获按用户明确选择实现：仅在 `EnableWeChatCollector=true` 且 `EnableWeChatKeyCapture=true` 时，通过随包提供的 `wx_key.dll` 向 `Weixin.exe` 安装登录事件 Hook，捕获的密钥只保存在本机数据目录；其余采集仍不注入任何进程。

## 本地联调（桩服务端）

`tools/stub_server.py` 是一个仅用于联调的本地桩：接收上报、返回待处理的文件请求、保存分块与结果。

```powershell
$env:STUB_ROOT = "D:\path\stub-data"     # 桩数据目录，需含 requests.json（可为空数组）
$env:STUB_TOKEN = "test-token"
$env:STUB_PORT = "18080"
python -u tools\stub_server.py
```

`requests.json` 示例：

```json
[
  { "id": "req-1", "path": "D:\\docs\\a.docx", "mode": "download" }
]
```

Agent 将数据写到 `%STUB_ROOT%\reports`、`chunks\<request_id>\<seq>.bin`、`results\<request_id>.json`。

## 已知限制 / 下一步

- 仅支持 Windows（net10.0-windows）。
- 最近文件仅覆盖 Recent 快捷方式；Office MRU / Jump List / ETW 文件事件可作为后续增强。
- 读取浏览器历史时若数据库被独占锁定，会退回临时副本（可能缺失尚未落盘的最新记录）。
- 服务以 LocalSystem 运行时，Recent / 浏览器历史会枚举本机全部用户配置目录（含各本地用户）；前台“应用使用”由服务在每个活动交互会话中启动采样助手（`--app-sampler`）采集：助手每 5 秒采样、按分钟把结果写入该用户专用的 `session-inbox\user-<SID>`，服务约每 10 秒导入本地数据库，通常 1 分钟内出现在看板。`session-inbox` 根目录仅 SYSTEM/Administrators 可读写、登录用户只有遍历权；用户子目录只允许该用户 SID 和 SYSTEM/Administrators 访问。锁屏/无人登录时没有前台窗口，自然无记录。若“应用使用”始终为空，请确认：已用新版 `install.ps1` 重装、终端有交互登录会话、日志里没有 `WTSQueryUserToken` / `CreateProcessAsUser` 报错。
- 日志会自动把配置中的服务端地址、Token、微信主密钥替换为 `<redacted>`；日志仍保存在受 ACL 保护的数据目录中。
- 微信聊天采集（实验性）：WeChat 4.x 本地数据库为 SQLCipher 4 加密；Agent 只读复制数据库后解密，并合并同目录 `-wal` 中的已提交页。**Windows 微信 4.0.3.36+ 的数据库密钥不再长期保留在内存中**，因此除手动提供 `WeChatMasterKey` 外，还支持在明确授权后开启 `EnableWeChatKeyCapture=true`：Agent 通过 `wx_key.dll` 向正在运行的 `Weixin.exe` 安装登录事件 Hook，提示用户退出并重新登录，捕获的 64 个十六进制字符主密钥保存在数据目录的 `wechat-master.key`（DPAPI 加密）。该注入能力默认关闭；版本升级、切换账号或重新登录后密钥可能变化，失效时需重新捕获。只采集文本消息（`local_type=1`），不采集图片、语音、文件或朋友圈内容；上报成功后本地不保留微信消息正文和会话/发送者信息，只保留不可逆哈希用于去重；服务端新增 `wechat_messages` 表与“微信聊天”页签。
- 实机工作集随采集/GC 周期波动：主服务观察到约 36–67 MB，会话采样助手约 14 MB（Native AOT + SQLite）；阶段耗时/IO/内存见日志中的 `perf phase=...`。进一步降低周期峰值和常驻内存列为后续优化项。
- Agent 日志会输出 `perf phase=...` 阶段指标（耗时、CPU、读写字节、内存与分配量）。浏览器历史库按文件指纹跳过未变化的数据库，Recent 快捷方式按文件大小/修改时间水位线处理；微信按 DB/WAL 指纹跳过未变化数据库，并按 `Msg_*` 表的 `local_id` 水位线增量解析，WAL 使用逐帧流式读取。会话采样助手绑定到 kill-on-close Job Object，服务退出或会话失活时会终止。
- 本地去重数据治理：`file_history` 按 `max(RetentionHours, HistoryLookbackDays + 24h)` 保留，覆盖文件请求回溯窗口；`file_seen`/`web_seen` 按至少 48 小时或两倍采集窗口清理；`wechat_seen` 保留 180 天；`wechat_cursors` 按消息库/表保存增量水位线和数据库代际，数据库轮转时会显式重建水位线。
- Agent 配置在启动时读取一次，暂不支持热重载；修改配置后需重启服务。
- 隐藏了控制台（WinExe）后，`--collect-once` 的 stdout 仅在被重定向时可见；日常排查看 `logs\agent-yyyyMMdd.log`。
- 监控端为单进程同步 SQLite（`node:sqlite`），适合中小规模局域网；多实例/大规模部署需自行改用外部数据库。
- 监控端未随附 Windows 服务化脚本（提供 Linux systemd 单元样例）；Windows 下可用 NSSM / WinSW / 任务计划程序托管。
- 看板列表固定显示最新 100 条（服务端支持 limit/offset），尚无分页控件与时间筛选控件。
- 管理端操作审计仅记录请求发起人（`requested_by`），尚未单独保存登录/下载审计日志。
- Agent 的本地 SQLite 仍按操作打开短连接，尚未改为单写队列、长连接和预处理语句复用；多次连接会有额外开销。
- 微信消息库/WAL 变化时仍会完整解密主库并生成临时明文库；目前优化集中在文件指纹、`Msg_*` 游标和密码学对象复用，尚未实现 WAL 页级增量解密。
- 当前 HTTPS 通过系统根证书库信任随包内网 CA（安装器校验证书链和指纹，卸载时清理）；Agent 连接层只信任随包 CA 的独立信任存储尚未实现。
- 示例配置默认 HTTP + Bearer Token；生产环境应启用 HTTPS（原生 TLS 或反向代理），不要把令牌和采集内容长期暴露在明文网络中。
