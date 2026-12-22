# native/wx_key.dll

`wx_key.dll` 用于在用户已明确授权的本机微信上安装登录事件 Hook，捕获 Windows 微信 4.x 的 SQLCipher 主密钥。

- 来源：Murmur 项目 `cli/native/wx_key.dll`（<https://github.com/sgaofen/murmur>）
- 上游思路与实现参考：`ycccccccy/wx_key`（MIT，<https://github.com/ycccccccy/wx_key>）
- 自行验证：在 WeChat 4.2.1.53 上 `InitializeHook(mainPid)` 成功，状态显示检测到版本 4.2.1.53 并安装 Hook 成功；需要微信重新登录才会产生密钥事件。

该 DLL 会向 `Weixin.exe` 进程注入 Hook，仅在 Agent 配置
`EnableWeChatCollector=true` 且 `EnableWeChatKeyCapture=true` 时使用。
抓到的密钥只保存在本机 Agent 数据目录的 `wechat-master.key` 中，不上传服务端。
