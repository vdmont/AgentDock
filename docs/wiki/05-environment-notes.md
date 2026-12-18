# 05 · 本机环境与沙箱坑（必读）

## 本机既成事实（截至 2026-12-14）

- 仓库：`C:/Users/Vale_de_Mont/Workspace/OpenSourceDev/AgentDock`（从 Documents\AgentDock 迁来，远端 github.com/vdmont/AgentDock，分支 master）。
- 工具链：.NET SDK 11.0.100、node v26、python 3.13（Pillow 可用）、winapp CLI 0.8.0、gh 2.106（已登录 vdmont）、git（身份已配 vdmont）。
- AgentDock MSIX 1.0.1.0 已安装（PFN AgentDock_2wsrf541w2b20），托盘常驻，服务 127.0.0.1:18765。
- 签名证书 CN=AgentDock 已装进受信任的人（有效期至 2027-12-08）；pfx 在 artifacts/（gitignored）。
- DSH profile：desktop（`C:/Users/Vale_de_Mont/.dsh/profiles/desktop`）。bundle `@local/agentdock-mcp`
  已安装（entryId `include:agentdock-mcp`），本会话的 MCP 服务器 agentdock 即由它拉起。
- 塔台当前注册：codex（离线，宿主配置未迁移）、mcode-agentdock（离线，同）、
  dsh-agentdock（在线，本会话桥）。
- 塔台图标缓存：`%LOCALAPPDATA%/AgentDock/icons/`（dsh-agentdock.png、mcode-agentdock.png 均 256px 真实提取）。

## DSH 沙箱坑（每条都真实踩过）

1. **命名管道**：dotnet/MSBuild/Roslyn、以及"PowerShell 捕获原生程序输出"都会因命名管道
   EPERM 失败。对策：
   - dotnet 命令加 `-nr:false -m:1 -p:UseSharedCompilation=false` 并请求 danger-full-access；
   - 原生程序输出一律 `cmd /c "命令 > 文件 2>&1"` 落盘再读。
2. **testhost 写 %TEMP% 被拒**（7/22 假失败）：测试必须把 TEMP/TMP 指到工作区
   `artifacts/test-temp`（命令见 02）。
3. **PowerShell 5.1 + 无 BOM 中文脚本 = 解析炸**（乱码字节破坏语法）。对策：目标 pwsh 7
   就没问题；确需兼容 5.1 时写 BOM（教训出现在 release-msix.ps1 与 vendor-icon.ps1）。
   用户明确要求：**写脚本默认直接用 pwsh**。
4. **app.asar 里的 DSH 安装文档**只能用 read 工具读；ls/cat/pnpm/glob 对它无效。
5. **bundle 就地改文件后**：install_bundle 会报 already-installed；正确姿势是
   `plugin_manager set_plugin`（entryId include:agentdock-mcp，enabled true）重载，
   以返回的 `application: applied` 为准；重载成功时系统提示会刷新 MCP 服务器说明。
6. **杀掉 MCP stdio 子进程** = 断连；DSH 的 mcp-client 会按重连策略重拉配置——
   这是"让桥用新代码重新注册"的快速手段（先确认 bundle 配置已指向新路径）。
7. **长命令的自动审查可能超时**（reviewer TIMEOUT/ABORTED，命令根本没执行）：
   拆小命令或直接重试一次。
8. **模型读不了图**（GLM-5.3-Flash 无图像输入）：需要"看"截图时，派子 Agent 用
   Pillow 像素统计 + 放大 OCR 取证（本仓库已实践，能可靠判断头像/表单/文本）。
9. **pwd 与会话工作目录可能不一致**：以 `Get-Location`/系统提示为准，别从 checkout 路径推断。

## 数据与日志位置

- 塔台数据：`%LOCALAPPDATA%/AgentDock/`（agentdock.db、service-token、worktrees/、icons/、
  ui.log、service.log、settings.json）。MSIX 运行实测未发生 AppData 虚拟化。
- 应用 UI 日志：ui.log（AgentDockLog 写入，启动崩溃先看它）。
- 桥收件箱：`tools/bridge/tasks-inbox/<agentId>/`（gitignored）。
- DSH bundle 安装位置：profile node_modules 以链接方式指向仓库内目录（就地改动可用
  set_plugin 重载生效）。

## 对话迁移检查单（新 Agent 上电十件事）

1. 读 AGENTS.md；代码结构/协议查 `.qoder/repowiki/`（Wiki + 知识卡片），人工事实读 docs/wiki/ 00、02、04、05、06。
2. `git log --oneline -8` 与 `git tag` 对照 04-history。
3. `GET http://127.0.0.1:18765/health` 确认塔台在跑（没跑就启动 MSIX 或 dotnet run Service）。
4. `Get-AppxPackage -Name AgentDock` 确认本机版本。
5. 读 `%LOCALAPPDATA%/AgentDock/service-token` 之前先确认用途（不要打印进对话）。
6. `GET /api/agents` 看塔台现状（谁在线/图标是否齐全）。
7. 检查 DSH bundle 是否指向 tools/bridge（本会话 MCP 说明文本应为"通用桥 magpie 式"）。
8. 有未迁移的宿主（codex/minimax）→ 提醒用户或代为迁移。
9. 跑一遍测试（TEMP 指工作区）确认基线 40/40。
10. 有新进展 → 更新 04-history。
