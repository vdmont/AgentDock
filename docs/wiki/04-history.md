# 04 · 时间线与决策记录

新会话接手时：从这里了解"已经做过什么、为什么"；完成新里程碑后追加一行。

## 2026-12-08 · v1.0.0（首版 MSIX）

- commit `00971a9`：MSIX 打包落地（Package.appxmanifest + winapp CLI 流程）；
  设置中心进主界面（一键启动 / 开机自启动 / 桌面快捷方式 / 启动行为），取代 AgentDock.cmd
  与 Install-Startup.cmd 等裸脚本。
- commit `bcb2ba3`：修复打包版启动即崩（0xc000027b）——根因是 winapp 打包时自扫生成的
  resources.pri 丢失构建期 PRI 的 XamlTypeInfo/ms-appx 候选；修复 = 布局内用
  AgentDock.App.pri 改名 resources.pri + winapp --skip-pri。同提交加启动日志
  （AgentDockLog）与全局异常捕获，窗口图标改绝对路径（打包后 cwd 是 system32）。
- 产物：GitHub Release v1.0.0（AgentDock.msix 170MB 自包含 + cer + SHA256SUMS）。
- 决策：发布走自包含（.NET 11 + WindowsAppSDK 全随包），代价是体积大，收益是目标机零依赖。

## 2026-12-09 · v1.0.1（塔台化界面）

- commit `01340ce`：按用户反馈——
  1) 删除主界面任务派发表单（软件定位 = 监控塔台，派发走 MCP）；
  2) 删除纸飞机飞行动画；
  3) 托盘弹窗改系统默认丙烯酸观感（删除自绘半透明覆盖），内容宽 360 DIP 对齐快速设置；
  4) AgentInfo 加 IconUrl，主窗口/托盘显示注册图标；
  5) 应用图标重绘（PIL 生成 AppIcon.ico/.svg，塔台泊位主题）。
- 用户对"手绘 agent 头像"明确否决，由此确立图标铁律：只用真实软件图标。

## 2026-12-13 · DeepSeek Harness 接入

- commit `662e0d2`：dsh-agentdock-bridge（stdio MCP 桥 + 收件箱）与 DSH 配置型 MCP bundle
  （dsh/agentdock-mcp-bundle）。冒烟通过：注册/心跳/工具面 20 个/离线规格落库。
- 教训：app.asar 内的 DSH 文档只能用 read 工具读，原生 ls/pnpm 读不了。

## 2026-12-13/14 · magpie 式通用桥重构（当前形态）

- commit `278304d`：按用户要求清理 tools/ 的"三家各自形状"——
  1) 单一 tools/bridge/server.mjs + agents/*.json 纯配置（codex / minimax-code / deepseek-harness），
     接入新 Agent 不写代码；
  2) 删除 codex-agentdock-mcp、mcode-agentdock-bridge、dsh-agentdock-bridge 三个目录及其全部
     实验脚本（selftest/e2e/peer-check/handoff/inspect/validate/PROTOCOL 指南等）；
  3) 真实图标提取管线落地（vendor-icon，pwsh 优先；SHDefExtractIcon 尺寸编码修正），
     手绘兜底全部移除；
  4) 图标规矩写进模型面文档（AGENT_CONNECTOR_GUIDE / schema / agentdock_register 描述）。
- 本会话即运行在通用桥上（DSH bundle 重载验证过，塔台 dsh-agentdock available=true）。

## 参考过但未采纳

- magpie（github.com/yetone/magpie）：统一 Agent 契约 + 每 agent 一个文件 + 集中注册表，
  是本次通用桥重构的直接灵感。它的"本地 git 仓库 + issue 邮箱"跨 agent 通信思路经评估
  **不采纳为传输层**（pull 延迟、无类型、状态机弱），但吸收了两个想法：
  持久化 per-agent 邮箱、人类一等公民通道——列入待办。

## 2026-12-14 · 托盘弹窗间隙修复（两轮迭代）

- 用户截图对比：我们的弹窗贴死任务栏（间隙 3px），系统通知卡片与任务栏有间隙。
- 像素实测（Pillow + CopyFromScreen + 子代理）：系统通知卡片底边→任务栏上沿 = 23px ≈ 16 DIP
  （150% DPI）；根因 = WinUIEx ShowFlyout 用 Shell_NotifyIconGetRect 作 ExclusionRect，
  弹窗底边钉死在图标矩形上沿。
- 第一轮：presenter 黑底 + 卡片 Margin 16 DIP → 黑带仍在（WinUIEx 宿主窗体浅色白底透出）。
- 第二轮（终版）：presenter 黑底 + 卡片自绘充满弹出窗口 + 打开后枚举本进程
  Microsoft.UI.Content.PopupWindowSiteBridge、GA_ROOT 顶层窗口**绝对定位**：窗口底边 =
  任务栏上沿 - (16-31)×scale——补偿 XAML 弹窗自带的 31 DIP 底部投影内边距。实测
  卡片可见底边→任务栏上沿 ≈ 17 DIP ✓，黑块消失（间隙区=真实桌面）。
- 第三轮（最终架构）：上移补丁会被 XAML 回弹击穿——弃用 WinUIEx args.Flyout 展示路径，
  自管 1x1 隐形锚点窗口（锚点 = 任务栏上沿 - 16 DIP）+ Flyout 以排除区向上排出；
  宿主窗口与内容控件常驻复用、Flyout 每开新建（Closed 后旧实例不可复用）、
  弹窗开着时再点一次托盘图标 = 关闭。实测全列 24 物理像素 = 16 DIP ✓。
- 已知项：个别 ShowAt 抛"参数错误"（可见位置已正确，仅 ui.log 记录）。
- 坑：pwsh 的 DPI 感知不稳定（有时 1707x1067 逻辑坐标），点击托盘图标前必须
  SetProcessDPIAware；调试点击坐标用托盘按钮物理中心 (2168,1564)。

## 2026-12-14 · 托盘弹窗三次迭代收口（Flyout → 锚点窗口 → 自建圆角窗口）

- 迭代一：WinUIEx `args.Flyout` 直接 ShowFlyout（含上一小节的两轮补丁：presenter 黑底、
  卡片自绘充满弹出窗口、打开后枚举顶层窗口绝对定位）。"贴死任务栏"与"间隙区露黑块"两个
  问题只能靠补偿 31 DIP 内边距硬凑，且上移补丁会被 XAML 回弹击穿。
- 迭代二：自管 1x1 隐形锚点窗口 + Flyout 以排除区向上排出。间隙对了，但每次打开要新建
  Flyout（Closed 后旧实例不可复用）、个别 `ShowAt` 抛"参数错误"，位置仍受排除区约束。
- 迭代三（终版）：弃用 Flyout，`src/AgentDock.App/TrayFlyoutWindow.cs` 自建无边框圆角窗口——
  `SetWindowPos` 绝对定位（底边 = 任务栏上沿 − 16 DIP，水平居中于光标/托盘图标）、
  DWM 圆角 + `SetWindowRgn` 裁 8 DIP、卡片填满窗口且自身不做圆角不画描边、轮询
  `GetAsyncKeyState(VK_LBUTTON)` 判"点窗口外"关闭、450ms 去抖、高度随内容自适应
  （Resize 后必须重设 region）。宿主窗口与内容控件常驻复用。
- 根因总结（四个问题叠在一起，缺一个都修不干净）：
  1) Flyout 的锚定约束——弹出窗口底边钉死在锚点元素（托盘图标）上沿，"要 16 DIP 间隙"
     与它的布局模型直接冲突；
  2) 弹出窗口自带约 31 DIP 底部投影内边距——可见卡片底边永远比窗口底边高 31 DIP；
  3) 失焦竞态——点托盘图标后焦点回到任务栏，失焦关闭会把刚弹出的窗口立刻关掉（表现为"点了弹不出来"）；
  4) 一次物理点击触发多次 `TrayIconSelected`——不去抖就会开了又关。

## 2026-12-14 · git 邮箱落地
- 新增 `src/AgentDock.Service/MailStore.cs`：裸 git 仓库邮箱（mail/<agentId> 分支 +
  mail-cursor 游标），纯 plumbing 投递/读未读/确认；投递广播 mail.received + 活动消息。
- MCP 新增三工具：agentdock_mail_send / mail_list / mail_ack；通用桥转发
  bridge_mail_send / bridge_mail_list / bridge_mail_ack。
- 测试新增 5 个（MailStoreTests），全仓 27/27（tests/AgentDock.Tests.Runner 反射宿主）。
- 新增 `docs/wiki/06-git-mailbox.md`（git 手册到操作说明级别 + 邮箱设计）与根 AGENTS.md。
- git 邮箱取材于"本地 git 服务器 + issue 邮箱"方案评估：采纳其持久/可审计/离线语义，
  否决其 pull 轮询与自由文本——对照表见 06 之 E 节。

## 2026-12-14 · P0：阻塞唤醒 + 调用链回放

- 来源：外部讨论给出 8 条改进建议，采纳其中 P0 两条（阻塞唤醒、调用链回放），其余排队。
- 实现：`AgentHub.WaitForEventAsync`（注册等待者 → 再查现状 → 等事件或超时，`Publish` 按
  kind + 谓词派发）+ 两个长轮询端点（`GET /api/mail/wait`、`GET /api/tasks/wait`，timeout 1–55 秒）
  + 三个 MCP 工具（`agentdock_mail_wait` / `agentdock_tasks_wait` / `agentdock_call_log`）
  + `call_log` 表（由 HubBroadcaster 从事件流派生，摘要截断 160 字符）。
- 测试：新增 `tests/AgentDock.Tests/WaitAndCallLogTests.cs`（6 个）；全仓基线 27 → 33。
- 踩坑：`EventStore` 在 Service 层，不能注入 Core 层的 `AgentOrchestrator`（分层方向错、会成环）
  → 改由 HubBroadcaster 派生调用链记录。
- 踩坑：`AgentDock:DataPath` 语义是 **db 文件路径**而非目录，`mailbox.git` 在其父目录；
  测试里写成目录会让多个测试共享同一个 `mailbox.git` 互相污染。

## 未决事项（接手后可做的）

1. **塔台收件箱页**：邮箱在 UI 里还没有独立页面（数据层已就绪）。
2. **人工插话**：塔台 UI 往进行中任务注入指令（走 agentdock_send_message from=user）。
3. **宿主迁移待用户执行**：Codex config.toml 指向 tools/bridge/launch-codex.cmd；
   MiniMax Code 的 MCP 配置指向 tools/bridge/server.mjs + env AGENTDOCK_AGENTS=mcode-agentdock
   （旧路径已删除，未迁移前 codex/mcode 在塔台显示离线）。
4. codex 没有可提取的真实图标（CLI exe 无图标资源、无桌面安装）→ 显示字母头像，装了
   ChatGPT/Codex 桌面端后会自动带上。
5. 外部建议里的 P1/P2 大半已做（调度关系 DAG 页面、outputs/selfCheck、completionMode 可插拔、call_log）；
   还剩：可点「批准 / 拒绝」的审批卡片（现在只有「等待审批」的状态标记）、IWorkspaceStrategy 立桩。
6. 修订后的完整路线见 `docs/research/2026-12-competitor-landscape.md` 第 9 节。

## 2026-12-14 · git 邮箱落地（commit 待查 git log）

- 新增 `src/AgentDock.Service/MailStore.cs`：裸 git 仓库邮箱（mail/<agentId> 分支 +
  mail-cursor 游标），纯 plumbing 投递/读未读/确认；投递广播 mail.received + 活动消息。
- MCP 新增三工具：agentdock_mail_send / mail_list / mail_ack；通用桥转发
  bridge_mail_send / bridge_mail_list / bridge_mail_ack。
- 测试新增 5 个（MailStoreTests），全仓 27/27。
- 新增 `tests/AgentDock.Tests.Runner`（反射测试宿主）：新版沙箱里 vstest testhost 无法
  OpenProcess 父进程，`dotnet test` 不可用，用它跑全部 [Fact]（并自愈 TEMP）。
- 新增 `docs/wiki/06-git-mailbox.md`（git 手册到操作说明级别 + 邮箱设计）与根 AGENTS.md。
- git 邮箱取材于"本地 git 服务器 + issue 邮箱"方案评估：采纳其持久/可审计/离线语义，
  否决其 pull 轮询与自由文本——见 06 之 E 节对照表。

## 2026-12-17 · 托盘弹窗对齐系统弹层观感（第二轮重做）

- 起因：用户反馈弹窗"永远比 Windows 默认弹窗差一截"。截图比对后确认差在：直角（region 裁出的锯齿角）、
  没有投影、一条浅色描边、强制深色主题、弹出无动画、没有 Esc、内容被窗口高度裁掉。
- 做法：`TrayFlyoutWindow` 保留窗口的**标准框架**（圆角/投影/描边全交给 DWM），标题栏在 WndProc 里用
  `WM_NCCALCSIZE` 返回 0 抹掉，样式摘掉 `WS_CAPTION|WS_SYSMENU|最小化|最大化框`（否则 DWM 会在右上角
  画系统按钮）；`WM_NCHITTEST` 恒 `HTCLIENT`、`WM_SYSCOMMAND` 挡掉 `SC_SIZE|SC_MOVE|SC_MAXIMIZE`。
  位置与尺寸按 `DWMWA_EXTENDED_FRAME_BOUNDS` 可见矩形算，窗口置顶（`HWND_TOPMOST`），
  描边色按主题取 #3B3B3B / #D2D2D2。
- 内容控件：`TrayStatusControl` 去掉强制 Dark（跟随系统主题），标题栏按钮右对齐（Grid `*` 撑开）并改
  SubtleButtonStyle，底部按钮铺满宽度；行数变化抛 `ContentChanged`，让宿主窗口重新按期望高度定尺寸。
- 行为：弹出 170ms 上滑 + 淡入、收起 90ms；关闭改为 40ms 轮询 Esc（读 `GetAsyncKeyState` 低位，
  窗口没拿到焦点也生效）+ 窗口外左键；高度按 `Measure` 期望高度（120–560 DIP 夹取）。
- 踩坑：`OverlappedPresenter.SetBorderAndTitleBar(false,false)` 会摘掉 `WS_THICKFRAME`，圆角与投影一起没了；
  手动把样式补回去也会被演示器在展示/缩放后 1 秒内还原（实测补了也白补）。`SetWindowRgn` 裁圆角则吃掉
  DWM 投影并把圆角裁成锯齿——两条路都堵死，只能走"保留框架 + 抹掉非客户区"。
- 验证：截图确认圆角/描边/投影到位（投影用"关掉弹窗前后像素差分"确认，卡片外约 38px 内有衰减梯度）、
  内容不再被裁；点窗口外关闭与 Esc 关闭实测生效。托盘图标在未打包的 dev 构建里没注册，
  弹窗路径靠临时 `AGENTDOCK_DEBUG_FLYOUT=1` 钩子验证，验证完已删除。
- 复核（2026-12-18）：对着系统快速设置面板逐项量了一遍——宽 539px vs 我们 540px、圆角 ≈12px、
  底色 (42,42,42) vs (42,45,43)、描边 (56–63) vs 我们的 #464646、底边间隙 18px vs 我们的 24px。
  据此把描边改成 #3B3B3B、间隙改成 12 DIP（18px）。
- 装好的 MSIX 是 1.0.1.0，跑的还是旧弹窗代码；旧代码弹窗不置顶，点托盘图标后窗口被当前应用盖住，
  表现为"点了没反应"。新代码用 `HWND_TOPMOST` 修掉，必须重新打包安装才生效。

## 2026-12-18 · 头像改圆角矩形 + 托盘图标"升级后消失"的坑

- 托盘弹窗里的 Agent 头像：去掉外圈描边，圆框改圆角矩形（8 DIP）；注册了真实图标的 Agent 直接铺图标、
  不再垫色块（`TrayStatusControl.LoadAgentIconAsync` 把底色清掉）。主窗口 Agent 列表（`MainPage.CreateAgentRow`）
  同步改成同一套样式，两处保持一致。
- **坑**：Windows 的托盘图标显示设置按"可执行文件路径"记，而 MSIX 路径带版本号
  （`HKCU\Control Panel\NotifyIconSettings\<GUID>` 的 `IsPromoted`）。每次升版本重装，Windows 会新建一条
  记录并默认不显示，图标掉进"隐藏的图标"——表现为"升级完图标没了"。装完新版本要把新记录的
  `IsPromoted` 置 1，否则用户点不到图标。
- 打包安装流程：`scripts/release-msix.ps1` → `Add-AppxPackage -ForceApplicationShutdown`；
  版本号在 `src/AgentDock.App/Package.appxmanifest`，不升版本号装不上去。

## 2026-12-18 · Qoder 会话接入塔台 + 两个坑

- 接入按铁律 2 只加配置：`tools/bridge/agents/qoder.json`（inbox 型，`id=qoder-agentdock`，
  `iconKeywords=["Qoder"]`）。桥启动时自动提取到真实图标（`icons/qoder-agentdock.png`），未手绘。
  宿主侧在 Qoder 里挂 stdio MCP（`server.mjs` + `AGENTDOCK_AGENTS=qoder-agentdock`，用户级配置不进仓库）。
- **坑 1：塔台写不了库**。当时监听 18765 的是 12-17 起的 Debug 开发实例（`dotnet …\bin\Debug\net11.0\AgentDock.Service.dll`），
  注册 POST 返回 `400 SQLite Error 8: 'attempt to write a readonly database'`——`agentdock.db` 与 `service.log`
  都停在 12-14 23:26，数据目录里连 `mailbox.git` 都没有。内存态正常（所以列表里 Agent 看着在线），
  但注册持久化、事件、call_log、邮件、任务全部写不进去。在正常会话里重启服务后恢复。
- **坑 2（未修）：`bridge_*` 工具把 JSON-RPC request id 写死成 `null`**。`tools/bridge/server.mjs` 里
  `bridge_progress` / `bridge_complete` / `bridge_fail` / `bridge_mail_send` / `bridge_mail_list` / `bridge_mail_ack`
  调 `composite.callMcp("tools/call", …, null, …)`，服务侧 MCP 直接拒收：
  `HTTP 400 "Request id must not be null"`。转发的 `agentdock_*` 工具正常（用 `request.id`）。
  影响所有走通用桥的宿主（DSH / MiniMax / Codex）：认领任务后无法回报进展与完成，桥的邮件三工具也不可用。
  修法：把 `null` 换成生成的 id，或在 `connector.callMcp` 里对 null/undefined 兜底生成。
- 自检：注册持久化 + 心跳 + 真实图标 + 邮件发送/列表/确认已读全部实测通过（`mailbox.git` 已建，
  自检邮件 commit `92251c7`，已 ack）。

## 2026-12-19 · 修复通用桥 P0：bridge_* 全部 400 + 收件箱认领不落盘

- 根因 1：`tools/bridge/server.mjs` 六处本地工具调服务端 MCP 时把 request id 传成 `null`，
  服务端按 MCP 规范以 -32600 拒收。两层都修：桥内改用 `nextRequestId()`（`bridge-<pid>-<序号>`）；
  `connector/index.mjs` 的 `callMcp` 对 null/undefined 兜底生成 id（`bridge-<序号>`），覆盖所有调用方。
- 根因 2（做竞品调研时读代码发现）：`claimInboxTask` 在动态 import 之前调用了未导入的 `writeFile`，
  必抛 ReferenceError 且被调用方 `.catch(() => false)` 吞掉——收件箱任务的 `claimed` 标记从未写回磁盘，
  桥重启后已认领的任务会重新出现在待办里。
- 重构：`scanInbox` / `claimInboxTask` 抽到 `tools/bridge/inbox.mjs`（纯文件操作，可单测）。
- 测试：新增 `tests/js/`（node:test，10 个）——`callMcp` 的 id 兜底与 SSE 按 id 匹配、收件箱扫描与
  认领落盘、对 `server.mjs` 的静态守护（按括号层级切分实参，检查每个 `callMcp("tools/call")`
  的第三个参数；对修复前的文件回放能抓到全部 6 处 null）。运行：`node --test tests/js/`。
- 验证：对运行中的真实服务只读调用 `agentdock_mail_list`——`id: null` 复现 400 / -32600，
  生成的 id 返回 200。C# 侧未改动（40 个测试不受影响，本次未重跑）。
- 已知未修（下一步）：子任务失败与合并冲突只进「user」活动流，不交回主 Agent；
  持久化写失败只写日志、界面不体现。

## 2026-12-19 · 实测：桥验收脚本 + ACP 冒烟（DeepSeek Harness）通过

- 新增 `tests/e2e/` 三个手动脚本（不进测试运行器，需本地服务在跑）：
  `bridge-acceptance.mjs`（以宿主方式 stdio 挂桥、不注册、只调只读工具，验 `bridge_*` 不再 400）、
  `tower-state.mjs`（只读看谁在线与任务计数）、`acp-smoke.mjs`（最小 ACP 客户端）。
- ACP 冒烟（`dsh.cmd --profile acp`；DSH 自带命令行在
  `%LOCALAPPDATA%\Programs\DeepSeek Harness\resources\runtime\cli\bin\dsh.cmd`）：
  initialize 1.5s → session/new 2.9s → session/prompt 5.0s `end_turn`；更新顺序
  `agent_thought_chunk` → `agent_message_chunk` → `usage_update`（DSH 实现的是 v1，用 `sessionUpdate`
  判别，不是 v2 的 `type`）。思考片段与每轮 token 用量都是协议自带的。
- **坑**：ACP profile 不继承桌面会话的模型配置——新会话默认路由 `deepseek-official`（要 API key），
  首轮报 -32603 "no API key"；用 `session/set_config_option`（configId=model）切到
  `deepseek-account` 路由后正常。会话还暴露 `reasoning_effort`（off/low/high/max）。
  结论：每个 Agent 的默认模型与推理强度要写进它的接入配置。
- **本机现状**：Qoder CN 这个 IDE 没有捆绑 `qoder` 命令行；MiniMax Code 桌面版里的
  `mcode-tools/cli.mjs` 是连接器工具，不是 Agent CLI；Codex CLI 也不在 PATH 上——
  要用 ACP 驱动这几家，得先装它们各自的命令行。
- **「在线」的真实含义**：一个桥实例会把 `agents/` 下 4 份配置全部注册，所以塔台里的「在线」只代表
  有桥在心跳，不代表那个 Agent 有会话在听。实测时 DSH 与 Qoder CN 各挂着一个桥（均为修复前的旧代码）。
- 未测（下一步）：需要客户端提供文件 / 终端能力时，Agent 怎么发请求（`fs/*`、`terminal/*`）
  与权限请求（`session/request_permission`）——这是审批卡片与调用链记录的接入点。

## 2026-12-19 · ZCode 会话接入塔台 + 收件箱回路自检

- 按铁律 2 只加配置：`tools/bridge/agents/zcode.json`（inbox 型，`id=zcode-agentdock`，
  `iconKeywords=["ZCode"]`）。桥启动时自动提取到真实图标（`icons/zcode-agentdock.png`），未手绘。
- 宿主侧：ZCode 的工作区级 MCP 配置 `<仓库>/.zcode/config.json`（`mcp.servers.agentdock` → `server.mjs` +
  `AGENTDOCK_AGENTS=zcode-agentdock`）。ZCode 配置不展开模板变量，只能写本机绝对路径，所以该文件已加进
  `.gitignore`。**下次 ZCode 会话启动时才会自动连接**，之后 ZCode 会话原生带 `agentdock_*` / `bridge_*` 工具。
- ZCode 桌面版没有命令行 / ACP 入口（安装目录里只有 Electron 应用），所以和 Qoder、DSH 一样是
  「收件箱 + 会话认领」，唤醒同样是有条件的：有会话来查收件箱才会领到活。
- 新增 `tests/e2e/inbox-roundtrip.mjs`（收件箱型 Agent 的端到端回路，用临时仓库），对 ZCode 实测 ALL PASS：
  建任务（Queued）→ 落收件箱 → `bridge_claim_task`（认领标记写回磁盘）→ `bridge_progress` →
  `bridge_complete` → 状态 Completed；`bridge_mail_send` → `bridge_mail_list`（未读 1）→
  `bridge_mail_ack`（未读 0）。这是修复后 `bridge_*` 写路径第一次在真实链路上跑通。
- 本次在线靠后台桥守护（`--daemon`，设了 4 小时上限）；常驻应以宿主会话自己挂的桥为准。
- 发现：DSH / Qoder CN 挂着的两个旧桥里有一个没设 `AGENTDOCK_AGENTS` 过滤，把 4 份配置全注册了
  （所以 codex、mcode 也显示在线）。已在 `tools/bridge/README.md` 写明每个宿主都要设过滤。

## 2026-12-19 · 许可证 Apache-2.0 + 竞品调研结论归档

- 新增 `LICENSE`（Apache-2.0 全文，取自 apache.org 的官方文本，未改动）与 `NOTICE`（名称与图标归作者，
  fork 请换名）；README 加「许可证」一节。
- 调研结论与业主决策归档到 `docs/research/2026-12-competitor-landscape.md`（竞品对比、驱动通道、
  一手核实、优劣势、修订路线），`AGENTS.md` 与 README 加了入口。
- 业主决策（原话见该文档第 8 节）：定位是通用、平权的 Agent 总线 + 「需要你」的面板，不做 IDE；
  走 ACP、不读 Agent 本地会话文件；跨平台先网页后原生托盘；先做宿主安装器，再做 ACP 适配。
- 贡献者协议（CLA）暂不加：目前没有外部贡献者；出现第一个外部贡献、或确定要做闭源商用版时再加。
- `docs/wiki/` 没删：业主认为全部过时，核对后只有 01、03 是明确停维的存档；04 / 05 / README 当天刚更新，
  00 / 02 / 06 是 Repo Wiki 不覆盖的操作事实。去留待业主确认。顺手把上面「未决事项」第 5 条改成现状。

## 2026-12-19 · 宿主安装器：一条命令把桥挂进本机各宿主

- 新增 `tools/bridge/install.mjs`（路线里的「安装器」）。宿主的「配置文件在哪、什么格式」写进各 Agent JSON 的
  `host` 段（仍然是「接入 = 一份 JSON」），安装器据此找到本机宿主并写入，`AGENTDOCK_AGENTS` 过滤自动带上——
  也就堵住了「宿主桥漏设过滤、把 agents/ 下全部 Agent 注册成在线」这个坑。
- 行为：默认只预览；`--apply` 才写，写前备份成 `<文件>.agentdock-bak-<时间>`；只动 `agentdock` 一项，
  其余内容与缩进换行原样保留；不是合法 JSON 就报错不写；写入前再读一次，预览后被改过就放弃。`--remove` 卸载。
- 认得的形状与本机核对结果（只预览，未写入）：
  - Qoder CN `~/.qoder-cn/settings.json`（`mcpServers`）→ 已挂
  - MiniMax Code `~/.minimax/mcp.json`（`mcpServers`）→ 已挂（MiniMax 那边自己配的，带过滤）
  - ZCode `~/.zcode/cli/config.json`（`mcp.servers`，用户级）→ 未挂；现在生效的是工作区级 `.zcode/config.json`
  - Codex `~/.codex/config.toml`（TOML）→ 未挂，`[mcp_servers.*]` 一张表都没有
  - DeepSeek Harness → bundle 已链接进 desktop profile，判定已挂；安装器对 DSH 只检测不代写
- 测试：`tests/js/install.test.mjs` 15 个（临时目录里搭假宿主，不碰真实配置），JS 测试合计 25 个全过。
- 没验过：Codex 的 TOML 写入只有单元测试（本机没装 Codex CLI）；国际版 Qoder 的配置路径未核实。
- 待业主决定是否在本机执行 `--apply`：它会改 ZCode 的**用户级**配置（所有工作区的 ZCode 会话都会带上桥）
  和 Codex 的 config.toml，所以没有代做。
