# 00 · 总览

## 这是什么

AgentDock 是 Windows 11 本地多 Agent 调度中枢（"塔台"）：统一 Agent 注册、心跳、任务委派、
Git worktree 隔离、结果合并，并提供 WinUI 3 监控界面与托盘弹窗。它不内置也不探测任何
具体 Agent 的私有安装路径；每个 Agent 由自己的连接器自描述注册（协议 3），塔台只消费
通用契约。

产品形态：MSIX 安装包（自包含），桌面图标 → 主窗口 + 托盘常驻；一键启动、开机自启动、
桌面快捷方式都在应用内"设置"页管理，不再是脚本。

## 运行时拓扑

- AgentDock.Service：ASP.NET Core，127.0.0.1:18765，仅回环+令牌鉴权。
  提供 HTTP API、SignalR hub（/hubs/agentdock）、MCP（/mcp）、SQLite 持久化。
- AgentDock.App：WinUI 3 塔台 UI + 托盘。启动时自动拉起 Service；关主窗口只隐藏到托盘。
- connector/：Node 通用连接器运行时。协议 3（注册/心跳/回环回调/结果回报）+ vendor-icon 图标自动提取。
- tools/bridge：通用桥（magpie 式）。唯一实现 server.mjs + agents/*.json 纯配置；
  stdio MCP 供各宿主挂载。
- dsh/agentdock-mcp-bundle：DeepSeek Harness 的配置型 MCP bundle。

## 核心设计原则（改代码前先背下来）

1. 塔台不探测 Agent 的私有路径——找图标、找安装位置由连接器侧做
   （connector/vendor-icon.mjs：卸载表/开始菜单定位 exe，SHDefExtractIcon 提取 256px）。
2. 通用桥 magpie 式：所有 Agent 共用一个桥实现（tools/bridge/server.mjs），
   接入新 Agent = 在 tools/bridge/agents/ 加一份 JSON，不写代码。
3. 图标只用宿主软件的真实图标，禁止手绘/生成；提取失败回退字母头像。
4. 完成判定有强制力：非空总结 + 真实文件变更才允许完成任务；然后自动合并 worktree。
5. 令牌不进配置、不进对话：连接器从 %LOCALAPPDATA%\AgentDock\service-token 自读。
6. 服务只绑回环 127.0.0.1:18765。

## 当前版本状态

- 仓库 tag：v1.0.0（首版 MSIX）、v1.0.1（塔台化界面 + 图标管线）
- 本机已安装 MSIX：AgentDock 1.0.1.0（PFN AgentDock_2wsrf541w2b20，签名证书 CN=AgentDock）
- GitHub：https://github.com/vdmont/AgentDock（releases 含 msix + cer + SHA256SUMS）
- 数据目录（实测 MSIX 运行不发生 AppData 虚拟化）：
  %LOCALAPPDATA%\AgentDock\（service-token、agentdock.db、worktrees、icons、ui.log/service.log、settings.json）
