# AGENTS.md — 接手本仓库的 Agent 先读这里

AgentDock：Windows 11 本地多 Agent 调度中枢（塔台）。WinUI 3 UI + ASP.NET Core 服务
（127.0.0.1:18765）+ Node 连接器运行时 + 通用桥。

## 必读

完整知识库在 [docs/wiki/README.md](docs/wiki/README.md)：
- `00-overview.md` 总览与设计原则
- `01-directory-map.md` 每个文件是干什么的
- `02-build-and-release.md` 构建/测试/打包/发布命令（含本机沙箱纪律）
- `03-protocols.md` 注册协议 3 / 通用桥 / 图标管线 / DSH 接入
- `04-history.md` 时间线与决策记录（做完事要回来追加）
- `05-environment-notes.md` 本机既成事实与沙箱坑（**踩坑先查这里**）

## 快速命令

- 构建：`dotnet build AgentDock.slnx -c Debug -nr:false -m:1 -p:UseSharedCompilation=false`
- 测试（沙箱里 dotnet test 不可用）：`dotnet run --project tests/AgentDock.Tests.Runner -c Debug`（33 个全过，退出码=失败数）
- 打包发布：`pwsh -File scripts/release-msix.ps1`（详见 wiki/02 第 3 节）
- UI 验证：`winapp ui inspect/invoke/screenshot -a AgentDock.App`

## 铁律

1. 图标只用宿主软件的真实图标（vendor-icon 自动提取），禁止手绘/生成。
2. 塔台不探测 Agent 私有路径；接入新 Agent = 在 tools/bridge/agents/ 加一份 JSON。
3. tools/ 下不堆实验脚本与协议笔记——实验产物放 tests/ 或删除。
4. 令牌不进配置、不进对话、不进仓库。
5. 里程碑完成 → 更新 docs/wiki/04-history.md；改协议/结构 → 同步 01/03 两篇。
6. **随时提交**：每完成一个原子改动（一个功能点/一次修复/一篇文档）立即
   `git commit` 并 `git push`（push 失败加 `-c http.version=HTTP/1.1` 重试）；
   不要攒大改动最后一次性提交。临时调试文件（*.log、wa-*.txt 等）不进仓库。
7. **产物不进仓库根目录**：构建/测试/验证的日志与临时产物一律写 `artifacts/`
   或工作区外的临时目录，绝不在仓库根目录生成 `*.log` / `*.txt` / `*.b64`。

## 环境注意

在 DeepSeek Harness 沙箱里：dotnet 命令要提权；原生输出用 `cmd /c "… > 文件"` 落盘；
PowerShell 脚本默认 pwsh 7；测试 TEMP 指工作区。细节见 wiki/05。
