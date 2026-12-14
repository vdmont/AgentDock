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

`src/AgentDock.Service/AgentDockTools.cs` 暴露：agentdock_register / list_agents / detach /
heartbeat / create_task / state / delegate / wait_task / report_progress / complete_task /
fail_task / request_input / send_message。描述文本里写死了接入规矩（图标必须真实）——改字段时同步改描述。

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
- 托盘弹窗：WinUIEx 把弹窗底边钉在托盘图标矩形上沿（与任务栏零距离）。修复分两层：
  FlyoutPresenter 背景改黑（WinUIEx 宿主窗体是浅色白底，透明会露白条）+
  TrayStatusControl 自绘系统同款卡片（强制 Dark 主题、AcrylicBackgroundFillColorDefaultBrush
  不透明底、SurfaceStroke 边框、8px 圆角）；定位用绝对法——枚举本进程
  Microsoft.UI.Content.PopupWindowSiteBridge 弹出窗口，GA_ROOT 顶层，
  窗口底边 = 任务栏上沿 - (gapDip - ShadowPadDip) × scale，其中 ShadowPadDip=31
  （XAML 弹窗底部自带 31 DIP 投影内边距：窗口矩形比可见卡片大一圈）。Opened 后
  200ms×15 tick 持续重申定位（对抗 XAML 回弹）。实测卡片可见底边→任务栏上沿
  ≈ 17 DIP（系统通知 16 DIP）；诊断日志在 ui.log（flyout nudge tick）。
- 开机自启动：打包用 MSIX StartupTask（设置 > 应用 > 启动 可见），RequestEnableAsync 会弹系统确认框。

## 7. Agent 邮箱（git 邮箱）

完整手册见 06-git-mailbox.md。要点：裸仓库 mailbox.git；收件箱分支 mail/<agentId>
（每邮件一个 commit）；已读游标 mail-cursor/<agentId>；服务单写者；MCP 三工具
agentdock_mail_send / mail_list / mail_ack；桥转发 bridge_mail_*（agentId 缺省 = 本桥第一个 Agent）；
测试在 tests/AgentDock.Tests/MailStoreTests.cs（5 个）。
