# 03 · 协议与机制

## 1. 注册协议 3（connector → service）

`POST /api/agents`，载荷 `AgentRegistrationRequest`：

```json
{
  "agent": {
    "id": "dsh-agentdock", "displayName": "…", "kind": "…",
    "avatarGlyph": "DS", "accentHex": "#4D6BFE",
    "iconUrl": "file:///…png",
    "capabilities": { "canLead": true, "…": true }
  },
  "callbackUrl": "http://127.0.0.1:<port>/agentdock/tasks",
  "heartbeatSeconds": 15,
  "executionTimeoutSeconds": 1800,
  "launch": { "command": "node", "args": ["…server.mjs", "--worker", "--agent", "…"], "mode": "stdin-json" }
}
```

- 校验：`AgentRegistrationPolicy.Validate`（id 格式、callbackUrl 必须回环、iconUrl 必须 http/https/file、心跳 5–300、超时 30–86400）。
- 心跳：`POST /api/agents/{id}/heartbeat`；正常退出 `detach`（保留注册与挂载历史，显示离线可唤醒）；
  彻底删除用 `unregister`。
- 在线实例收到任务后按 RemoteTaskPayload 干活，用 progress/complete/fail 回调回报；
  complete 会被校验（非空总结 + 真实文件变更，allowNoChanges 显式声明只读任务）。

## 2. MCP 工具面（service 侧）

`src/AgentDock.Service/AgentDockTools.cs` 暴露 19 个工具：agentdock_register / list_agents /
detach / heartbeat / create_task / state / delegate / wait_task / report_progress /
complete_task / fail_task / request_input / send_message；邮箱 agentdock_mail_send /
mail_list / mail_ack / mail_wait；长轮询与回放 agentdock_tasks_wait / agentdock_call_log
（后三者机制见第 8 节）。描述文本里写死了接入规矩（图标必须真实）——改字段时同步改描述。

## 3. 通用桥（tools/bridge/server.mjs，magpie 式）

- 从 `agents/*.json` 加载全部 Agent（可用环境变量 `AGENTDOCK_AGENTS=id1,id2` 过滤）。
- 每个 spec 组装一个 AgentDockConnector：
  - 图标：metadata.iconUrl 显式覆盖（exe 会先提取图标资源）→ metadata.iconKeywords 定位安装软件自动提取 → 无则字母头像。
  - 适配器按 connection.type：inbox（manual-inbox，任务落 tasks-inbox/<id>/）/ runner（跑 command）/ codex（Codex CLI）。
  - 都带离线启动规格：`server.mjs --worker --agent <id>`。
- 启动后每个心跳周期用 MCP agentdock_register 重登记（自愈：launch 规格与回调地址始终指向活着的实例）。
- stdio MCP：`runStdioMcpServer` 把服务端 `agentdock_*` 工具**原样转发**，另加本地工具：
  bridge_status / bridge_pending_tasks / bridge_claim_task / bridge_progress / bridge_complete /
  bridge_fail（认领过的任务回报时自动路由 agentId）。
- 运行模式：默认 stdio（宿主挂载）；`--connector --daemon` 常驻塔台节点；`--worker --agent <id>` 离线唤醒。

## 4. 图标管线（connector/vendor-icon.mjs + vendor-icon.ps1）

- 搜索顺序：卸载表（HKLM/HKCU Uninstall 的 DisplayIcon）→ 开始菜单 .lnk 目标/IconLocation →
  安装目录 exe 名匹配。
- 提取：SHDefExtractIcon 按 256/96/64/48 依次尝试，最后 ExtractAssociatedIcon(32)。
  **nIconSize 编码是 MAKELONG(small, large)**：低位是大图边长、高位是 16——弄反会拿到 16px。
- 缓存 `%LOCALAPPDATA%/AgentDock/icons/<agentId>.png`，7 天复用；`force: true` 强刷。
- 宿主：pwsh.exe 优先，powershell.exe 回退（ENOENT 才回退；退出码非 0 = 没找到，不换宿主）。
- 已知局限：纯 CLI 的 exe（如 codex）没有图标资源，必然失败 → 回退字母头像。
- 铁律：只提取真实图标，不做任何手绘/生成。

## 5. DeepSeek Harness 接入（dsh/agentdock-mcp-bundle）

- 配置型 bundle：cordis.patch.yml 插入 `@deepseek-ai/dsh-mcp-client`（stdio，
  command node、cwd=tools/bridge、env AGENTDOCK_AGENTS=dsh-agentdock）。
- 会话内工具名 `mcp__agentdock__agentdock_*` 与 `mcp__agentdock__bridge_*`。
- 就地改过 bundle 文件后，用 `plugin_manager` `set_plugin`（entryId `include:agentdock-mcp`，
  enabled true）重载；变更是否生效以 `application: applied` 为准。
- stdio 子进程的环境会被脱敏（KEY/PASSWORD/SECRET/TOKEN 与 DSH_* 被剔除）——所以桥自己读 token 文件。
- 塔台派任务给 dsh-agentdock：在线时走回环回调落 `tools/bridge/tasks-inbox/dsh-agentdock/`，
  会话 `bridge_pending_tasks` → `bridge_claim_task` → 干活 → `bridge_progress/complete/fail`。

## 6. MSIX 相关机制

- 打包：构建期 PRI（AgentDock.App.pri）必须作为包根的 resources.pri（winapp --skip-pri），
  否则 XAML 解析崩溃（0xc000027b，XamlParseException）。
- StartupTask（uap5）+ AppExecutionAlias（AgentDock.exe）+ runFullTrust 均在清单中。
- 实测 MSIX 运行时 %LOCALAPPDATA% 写入没有发生虚拟化（App 与 Service 共用真实目录），
  但不要依赖这个观察，代码一律走 Environment.GetFolderPath。
- 托盘弹窗：**自建悬浮窗口**（`src/AgentDock.App/TrayFlyoutWindow.cs`），宿主 `Window` +
  `TrayStatusControl` 各一份、常驻复用；不再走 WinUIEx `args.Flyout`。
  - 为什么弃用 Flyout：Flyout 把弹出窗口的底边钉死在锚定元素（托盘图标）上沿，且弹出窗口
    自带约 31 DIP 的底部投影内边距——"贴死任务栏"和"露出宿主底色黑块"这两个问题怎么打补丁
    都会反复出现；"打开后再枚举顶层窗口挪位置"的补丁会被 XAML 回弹击穿。
  - 定位（`SetWindowPos` 绝对定位 + `HWND_TOPMOST`，系统弹层永远压在别的窗口上面）：底边 =
    任务栏上沿（`FindWindow("Shell_TrayWnd")`）− 12 DIP（实测系统快速设置面板底边→任务栏上沿
    18 物理像素 @150% DPI），
    水平居中于托盘图标（用光标 X 近似），再按显示器工作区四周留 8 DIP 夹取。
    位置与尺寸都按 **DWM 可见矩形**（`DWMWA_EXTENDED_FRAME_BOUNDS`）算，不是窗口矩形。
  - 外观（对齐系统弹层）：保留窗口的**标准框架**，圆角（`DWMWA_WINDOW_CORNER_PREFERENCE`）、
    投影、描边（`DWMWA_BORDER_COLOR`，按主题取 #3B3B3B / #D2D2D2）都由 DWM 画；标题栏在
    WndProc 里用 `WM_NCCALCSIZE` 返回 0 抹掉，样式再摘掉 `WS_CAPTION|WS_SYSMENU|最小化|最大化框`
    （留着它们 DWM 会在右上角画系统按钮）；`WM_NCHITTEST` 恒返回 `HTCLIENT`、
    `WM_SYSCOMMAND` 挡掉 `SC_SIZE|SC_MOVE|SC_MAXIMIZE`，于是窗口拖不动也拉不动。
    材质挂 `DesktopAcrylicBackdrop`（跟随系统主题），卡片填满窗口、不画底色。
  - 踩过的坑：`OverlappedPresenter.SetBorderAndTitleBar(false,false)` 会摘掉 `WS_THICKFRAME`，
    圆角和投影一起没了；手动把样式补回去也会被演示器在展示/缩放时再摘掉（实测 1 秒内必被还原）。
    `SetWindowRgn` 裁圆角则会吃掉 DWM 投影，并把圆角裁成锯齿。
  - 动画：弹出 170ms（ease-out cubic，从任务栏方向上滑 16 DIP + 淡入），收起 90ms（ease-in）。
  - 关闭：不装全局钩子、也不用失焦事件（点托盘后焦点回到任务栏，失焦会立刻关掉刚弹出的
    窗口，表现为"点了弹不出来"）。改为 `DispatcherQueueTimer`（40ms）轮询 `GetAsyncKeyState`：
    Esc（读"上次查询以来按下过"的低位——窗口没拿到焦点、点按够快时最高位会漏）或左键按下
    且光标在可见矩形外 → 关闭；关闭后 700ms 内抑制同一次点击重新打开。
    `AppWindow.Closing` 拦下改成 `Hide()`。
  - 去抖：一次物理点击会触发多次 `TrayIconSelected`，450ms 时间窗内只认第一次；弹窗开着时
    再点托盘图标 = 关闭。
  - 尺寸：宽固定 360 DIP，高度按内容的**期望高度**（`Measure` + 无限高 → `DesiredSize.Height`）
    自适应（夹在 120–560 DIP）；不能用 `ActualHeight`（卡片被窗口拉伸，恒等于窗口高度，
    窗口永远不会跟着内容长高）。内容行数变化时由 `TrayStatusControl.ContentChanged` 触发重算。
- 开机自启动：打包用 MSIX StartupTask（设置 > 应用 > 启动 可见），RequestEnableAsync 会弹系统确认框。

## 7. Agent 邮箱（git 邮箱）

完整手册见 06-git-mailbox.md。要点：裸仓库 mailbox.git；收件箱分支 mail/<agentId>
（每邮件一个 commit）；已读游标 mail-cursor/<agentId>；服务单写者；MCP 三工具
agentdock_mail_send / mail_list / mail_ack；桥转发 bridge_mail_*（agentId 缺省 = 本桥第一个 Agent）；
测试在 tests/AgentDock.Tests/MailStoreTests.cs（5 个）。阻塞版 agentdock_mail_wait 见第 8 节。

## 8. 阻塞唤醒与调用链回放

**动机**：收件箱型 Agent 只能轮询——每轮空拉都白烧一次上下文（token + 延迟），而绝大多数
轮询本来就无新邮件/新任务。改成服务端挂着等事件，醒来即有货。

**长轮询端点**（`Program.cs`，`timeout` 缺省 25 秒、`Math.Clamp` 到 1–55）：

- `GET /api/mail/wait?agent=<id>&timeout=<1-55秒>`：有未读邮件立即返回未读列表，否则在服务端挂起到超时（返回空列表）。
- `GET /api/tasks/wait?agent=<id>&timeout=<1-55秒>`：塔台把任务派给该 Agent（`task.created`）时立即返回；
  无论是否被唤醒，都一并返回该 Agent 当前 Queued/Running/WaitingForInput/WaitingForApproval 的任务与 `signaled` 标记。

**机制**：`AgentHub.WaitForEventAsync(kind, match, timeout, ct)`——注册等待者 → 等事件或超时
（超时返回 null，取消时自动注销等待者）；`Publish` 时按 kind + 谓词派发唤醒。调用方拿到等待
任务后**立刻再查一次现状**（`WaitForMailAsync` 查未读、`/api/tasks/wait` 查现有任务），避免
丢唤醒窗口——顺序必须是「先注册、后查现状」，反过来会漏掉恰好落在缝隙里的事件。
事件载荷是强类型 record：`MailReceived`（`AgentModels.cs`），不是匿名对象——派生记录靠类型匹配。

**MCP 工具**（service 侧，`AgentDockTools.cs`）：

- `agentdock_mail_wait`（阻塞收邮件，`timeoutSeconds` 缺省 20）
- `agentdock_tasks_wait`（阻塞等任务）
- `agentdock_call_log`（查询回放，可按 `kind` / `agentId` 过滤，limit 1–200）

`kind` 取值：`task.submit` / `task.delegate` / `task.complete` / `task.fail` / `task.cancel` /
`task.nochanges` / `task.invalid` / `mail.send`。

**调用链回放**：SQLite 表 `call_log(id, ts, kind, from_agent, to_agent, ref_id, summary_in,
summary_out, duration_ms)`，索引 `ix_call_log_ts` / `ix_call_log_agent`。记录**由 HubBroadcaster
从事件流派生**，不在编排器里埋点：`EventStore` 在 Service 层、`AgentOrchestrator` 在 Core 层，
反向引用会破坏分层方向。派生规则：`task.created` → submit/delegate（有 ParentTaskId 即 delegate）
+ summary_in；`task.updated` 且 CompletedAt 非空 → complete/fail/cancel/nochanges/invalid +
summary_out + duration_ms；`mail.received` → mail.send。摘要统一走 `Digest` 截断 160 字符，超长补 `…`。

**注意事项**：`AgentDock:DataPath` 配置的是**数据库文件路径**（例如 `…/agentdock.db`），
`mailbox.git` 落在它的父目录。测试里必须按这个语义配置（指向 `<临时目录>/agentdock.db`），
否则多个测试会共享同一个 `mailbox.git` 互相污染。
