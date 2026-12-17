# 01 · 目录与文件地图

改任何文件前先在这里查它是什么；改完结构必须回写本文件。

## 仓库根

| 路径 | 说明 |
| --- | --- |
| `AgentDock.slnx` | 解决方案（Core/Service/App/Adapters + Tests） |
| `AgentDock.cmd` / `Install-Startup.cmd` / `Uninstall-Startup.cmd` | **遗留脚本**，仅开发模式用；正式功能已在应用设置页实现 |
| `README.md` | 面向用户的功能与安装说明 |
| `AGENTS.md` | Agent 接手仓库时先读的入口（指向本 wiki） |
| `.gitignore` | 含 artifacts/、*.log、service-token 等 |

## src/AgentDock.Core（领域模型，无平台依赖）

| 文件 | 内容 |
| --- | --- |
| `AgentModels.cs` | AgentInfo（含 IconUrl）、AgentState、AgentMessage、AgentRuntimeEvent 等 |
| `AgentRegistration.cs` | 协议 3 注册载荷 + `AgentRegistrationPolicy.Validate`（id 格式、回环回调、心跳区间、iconUrl scheme 校验） |
| `AgentLaunchSpec` | 离线唤醒的启动规格（stdin-json worker） |
| `DockTask.cs` / `AgentHub.cs` / `AgentOrchestrator.cs` | 任务树、内存态、编排（提交/委派/完成校验/合并触发） |
| `WorkspaceManager.cs` | worktree 创建、变更检测、合并（NO_CHANGES/冲突处理） |
| `RemoteAgentAdapter.cs` | 远程回调型 Agent 的执行适配 |

## src/AgentDock.Service（ASP.NET Core 塔台服务）

| 文件 | 内容 |
| --- | --- |
| `Program.cs` | 端口（AgentDock:Port，默认 18765）、UseUrls 回环、/health、两个长轮询端点 `GET /api/mail/wait` 与 `GET /api/tasks/wait`、worktree 根目录可配置（AgentDock:WorktreesPath）、MCP 与 SignalR 挂载 |
| `AgentDockTools.cs` | **MCP 工具面**（agentdock_register/list_agents/detach/heartbeat/create_task/state/delegate/wait_task/report_progress/complete_task/fail_task/request_input/send_message；邮箱 agentdock_mail_send / mail_list / mail_ack / **mail_wait**；长轮询与回放 **agentdock_tasks_wait** / **agentdock_call_log**）。iconUrl 的参数描述里写了"必须上交真实图标"的接入规矩 |
| `AgentRegistry.cs` / `AgentRegistryMonitor.cs` | 注册持久化、心跳监控、离线判定 |
| `EventStore.cs` | SQLite 持久化（AgentDock:DataPath 是**数据库文件路径**，默认 %LOCALAPPDATA%\AgentDock\agentdock.db）；表含 events / agent_registrations / **call_log**（调用链回放，`AppendCallLogAsync` / `QueryCallLogAsync`） |
| `HubBroadcaster.cs` | SignalR 广播（AgentInfo/State/Message）；并把事件流派生为 **call_log** 调用链记录（task.* / mail.received，摘要截断 160 字符） |
| `LocalSecurity.cs` | service-token 生成与鉴权中间件 |
| `MailStore.cs` | Agent 邮箱：裸 git 仓库（mail/<agentId> 收件箱分支 + mail-cursor 已读游标），git plumbing 投递/读未读/确认；投递后广播 mail.received。`WaitForMailAsync` = 阻塞唤醒（长轮询）：先注册等待者再查未读，已有邮件立即返回，否则挂起到超时。`AgentDock:MailRepoPath` 可指定裸仓库路径（默认 DataPath 父目录下的 mailbox.git） |

## src/AgentDock.App（WinUI 3 塔台 UI，net11.0-windows10.0.26100.0）

| 文件 | 内容 |
| --- | --- |
| `App.xaml.cs` | 启动流程：单实例互斥、设置加载、拉起服务、激活策略（正常启动开窗/自启动静默）、第二实例唤起、桌面快捷方式首启创建 |
| `MainWindow.xaml(.cs)` | 主窗口 + WinUIEx 托盘（TrayIconSelected 弹出 TrayStatusControl）；图标用绝对路径（打包后 cwd 是 system32） |
| `MainPage.xaml(.cs)` | 监控塔台视图：Agent 列表 + 活动流（无任务表单）；头像优先显示注册图标 |
| `SettingsPage.xaml(.cs)` | 设置中心：一键启动/开机自启动(StartupTask)/启动行为/桌面快捷方式/数据目录 |
| `TrayStatusControl.xaml(.cs)` | 托盘弹窗内容控件（跟随系统主题；宽度 360 DIP 与圆角由 TrayFlyoutWindow 决定，高度随内容自适应，行数变化时抛 ContentChanged） |
| `TrayFlyoutWindow.cs` | **托盘弹窗宿主**：自建悬浮窗口，取代 WinUIEx Flyout；保留标准框架让 DWM 画圆角/投影/描边，标题栏用 WM_NCCALCSIZE 抹掉；SetWindowPos 绝对定位（底边 = 任务栏上沿 − 16 DIP）、轮询 Esc/点击窗口外关闭、450ms 去抖（见 03 第 6 节） |
| `AppSettings.cs` | 设置持久化（%LOCALAPPDATA%\AgentDock\settings.json） |
| `ShortcutManager.cs` | 桌面/启动文件夹快捷方式（打包走别名或 shell:AppsFolder AUMID） |
| `AutostartManager.cs` | 开机自启动：打包用 MSIX StartupTask（TaskId=AgentDockAutostart），未打包回退启动文件夹 |
| `LocalServiceLauncher.cs` | 拉起 AgentDock.Service（优先自包含 exe，回退 dotnet dll） |
| `AgentDockClient.cs` | SignalR + HTTP 客户端（token 自读） |
| `AgentIconCache.cs` | http 图标下载缓存到 icons 目录；file 直读 |
| `AgentDockLog.cs` | ui.log 写入（定位启动崩溃用） |
| `Package.appxmanifest` | MSIX 清单：Identity AgentDock/CN=AgentDock、StartupTask、ExecutionAlias AgentDock.exe |
| `Assets/` | AppIcon.ico（PIL 生成）+ AppIcon.svg（手绘源）+ winapp 生成的清单图标资产 + 状态角标 SVG |

## connector/（Node 通用连接器运行时，ESM）

| 文件 | 内容 |
| --- | --- |
| `index.mjs` | AgentDockConnector 类（注册/心跳/detach/回环回调服务/MCP 转发）+ `runStdioMcpServer`（**自动转发服务端 agentdock_\* 工具**，localTools 合并）+ `runWorker`（stdin-json 一次性 worker） |
| `adapters/codex.mjs` | Codex CLI 适配器（codex exec 执行任务） |
| `adapters/manual-inbox.mjs` | 收件箱适配器：任务落 `<dir>/<taskId>.json` 等宿主认领 |
| `adapters/runner.mjs` | 通用命令 runner 适配器 |
| `vendor-icon.mjs` / `vendor-icon.ps1` | 真实图标提取：卸载表/开始菜单/安装目录定位 exe，SHDefExtractIcon 取 256px（注意 nIconSize=MAKELONG(small,large)），缓存 7 天；pwsh 优先、powershell 回退；支持 -ExePath 直取 |
| `selftest.mjs` | 连接器运行时端到端自检（真实服务） |

## tools/（Agent 接入物，magpie 式统一桥）

| 路径 | 说明 |
| --- | --- |
| `bridge/server.mjs` | **唯一桥实现**：agents/*.json 纯配置加载、图标解析、connector 组装、stdio MCP（agentdock_\* 转发 + bridge_\* 本地工具）、daemon/worker 模式 |
| `bridge/agents/codex.json` | Codex：connection.type=codex，iconKeywords=[Codex,ChatGPT,OpenAI] |
| `bridge/agents/minimax-code.json` | MiniMax Code：inbox，iconKeywords=[MiniMax] |
| `bridge/agents/deepseek-harness.json` | DeepSeek Harness：inbox，iconKeywords=[DeepSeek Harness] |
| `bridge/launch-codex.cmd` | Codex config.toml 兼容入口（设 AGENTDOCK_AGENTS=codex） |
| `bridge/README.md` | 配置契约表 + 宿主接入矩阵 |

## dsh/agentdock-mcp-bundle/（DeepSeek Harness 配置型 MCP bundle）

`package.json` + `cordis.patch.yml`（插入 @deepseek-ai/dsh-mcp-client：stdio、cwd=tools/bridge、
env AGENTDOCK_AGENTS=dsh-agentdock）+ icon.svg + docs/。已安装进 DSH profile `desktop`
（entryId `include:agentdock-mcp`，serverName `agentdock`，工具名 `mcp__agentdock__*`）。

## scripts/

| 文件 | 说明 |
| --- | --- |
| `release-msix.ps1` | 发布：publish App(自包含)+Service(自包含) → 组装布局（构建期 PRI 改名 resources.pri）→ winapp package 签名 → artifacts\AgentDock.msix/.cer |
| `make-icons.py` | PIL 生成应用图标（AppIcon.ico 多尺寸 + AppIcon.svg 母版） |
| `start-agentdock.ps1` / `install-startup.ps1` / `uninstall-startup.ps1` | 开发模式遗留 |

## tests/

两个项目：`AgentDock.Tests`（xUnit 测试）+ `AgentDock.Tests.Runner`（**反射测试宿主**：反射加载
测试程序集、按顺序跑全部 `[Fact]`，并把 TEMP 自愈到工作区）。

**33 个测试**：注册策略、EventStore 持久化、worktree 合并、远程适配器、挂载历史（22）、
git 邮箱 MailStoreTests（5）、阻塞唤醒与调用链回放 WaitAndCallLogTests（6）。
**运行方法见 02-build-and-release.md（退出码 = 失败数，沙箱里 dotnet test 不可用）**。

## docs/

`AGENT_CONNECTOR_GUIDE.md`（协议 3 模型面文档，含图标规矩）、`connector-manifest.schema.json`、
`examples/`、`wiki/`（本知识库）。

## 忽略/生成

`artifacts/`（发布与验证产物）、`**/bin|obj`、`*.log`、`tasks-inbox/`、`tools/**/sandbox-repo/` 等。
