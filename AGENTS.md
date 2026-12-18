# AGENTS.md — 接手本仓库的 Agent 先读这里

AgentDock：Windows 11 本地多 Agent 调度中枢（塔台）。WinUI 3 UI + ASP.NET Core 服务
（127.0.0.1:18765）+ Node 连接器运行时 + 通用桥。

## 知识在哪里

**代码结构 / 协议 / 模块职责 → 查 Repo Wiki 与知识卡片**（Qoder 生成，已随仓库提交）

- `.qoder/repowiki/zh/content/` —— Repo Wiki 页面：项目概览与术语、技术栈与总体架构、
  数据模型与持久化、API 与通信协议、任务编排与适配器抽象、工作区隔离与完成策略、
  Agent 注册心跳与邮箱、Node 连接器与桥、WinUI 客户端、部署打包与安全、测试与故障诊断。
- `.qoder/repowiki/knowledge/zh/` —— 知识卡片：按模块树组织，每个模块一个目录，
  内含 `_module.yaml` + `概述.md` / `架构设计.md` / `编码规范.md` / `技术栈.md` /
  `特殊配置与命令.md`；根目录另有仓库级卡（构建系统、配置系统、依赖管理、错误处理、
  前端样式、日志系统）。先看 `_index.yaml` 或目录名定位模块。
- 用法：**按需检索，不要通读**（约 1.5 MB）。

**人工维护的事实 → 读 docs/wiki/**

- `00-overview.md` 总览与设计原则
- `02-build-and-release.md` 构建/测试/打包/发布命令（含本机沙箱纪律）
- `04-history.md` 时间线与决策记录（做完事要回来追加）
- `05-environment-notes.md` 本机既成事实与沙箱坑（**踩坑先查这里**）
- `06-git-mailbox.md` git 手册 + Agent 邮箱（MailStore）设计与手工操作
- `01-directory-map.md` / `03-protocols.md` **已被 Repo Wiki 取代，停止维护**，仅作存档

**竞品与方向 → 读 docs/research/**

- `docs/research/2026-12-competitor-landscape.md` —— GitHub 同类项目对比、ACP / STORM 等核实记录、
  业主已定的方向（定位、ACP、许可证、跨平台）与修订后的路线。改方向前先读它的第 8 节。

## Repo Wiki 怎么改（重要）

`.qoder/repowiki/` 下除 `wiki_plan.yaml` 外**全是生成物，禁止手改**——重新生成或导出会整份覆盖。

- 改内容 → 在 Qoder 知识中心改（UI 或 repowiki 的 edit/write 工具），再重新导出到
  `.qoder/repowiki/` 并提交。
- 改生成方向 → 编辑 `.qoder/repowiki/wiki_plan.yaml`（下一次生成开始时读取，进行中的
  生成不受影响）。
- 生成物会滞后于代码；**与代码冲突时以代码为准**，别把它当权威。

## 快速命令

- 构建：`dotnet build AgentDock.slnx -c Debug -nr:false -m:1 -p:UseSharedCompilation=false`
- 测试（沙箱里 dotnet test 不可用）：`dotnet run --project tests/AgentDock.Tests.Runner -c Debug`（40 个全过，退出码=失败数）
- JS 测试（桥与连接器）：`node --test tests/js/`（25 个全过，退出码=失败数）
- 挂宿主：`node tools/bridge/install.mjs` 预览、加 `--apply` 写入（把桥写进各宿主的 MCP 配置，见 tools/bridge/README.md）
- 打包发布：`pwsh -File scripts/release-msix.ps1`（详见 wiki/02 第 3 节）
- UI 验证：`winapp ui inspect/invoke/screenshot -a AgentDock.App`

## 铁律

1. 图标只用宿主软件的真实图标（vendor-icon 自动提取），禁止手绘/生成。
2. 塔台不探测 Agent 私有路径；接入新 Agent = 在 tools/bridge/agents/ 加一份 JSON。
3. tools/ 下不堆实验脚本与协议笔记——实验产物放 tests/ 或删除。
4. 令牌不进配置、不进对话、不进仓库。
5. 里程碑完成 → 更新 docs/wiki/04-history.md。改协议/结构**不再回写 01/03**
   （已由 Repo Wiki 取代），改为在 Qoder 里更新 Repo Wiki / 知识卡片并重新导出。
6. `.qoder/repowiki/` 下的生成物不手改；导出后立即提交，别让仓库里的快照过期。
7. **随时提交**：每完成一个原子改动（一个功能点/一次修复/一篇文档）立即
   `git commit` 并 `git push`（push 失败加 `-c http.version=HTTP/1.1` 重试）；
   不要攒大改动最后一次性提交。临时调试文件（*.log、wa-*.txt 等）不进仓库。
8. **产物不进仓库根目录**：构建/测试/验证的日志与临时产物一律写 `artifacts/`
   或工作区外的临时目录，绝不在仓库根目录生成 `*.log` / `*.txt` / `*.b64`。

## 环境注意

在 DeepSeek Harness 沙箱里：dotnet 命令要提权；原生输出用 `cmd /c "… > 文件"` 落盘；
PowerShell 脚本默认 pwsh 7；测试 TEMP 指工作区。细节见 wiki/05。
