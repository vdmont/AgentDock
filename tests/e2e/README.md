# tests/e2e — 手工验证脚本（不是单元测试）

这里放需要**真实运行的服务/桌面**才能跑的端到端验证脚本，不会被 `dotnet build`/CI 自动执行。

- 单元测试请跑 `dotnet run --project tests/AgentDock.Tests.Runner -c Debug`（退出码 = 失败数）。
  沙箱里 `dotnet test` 不可用，只能走这个 Runner。
- `e2e-wake.ps1`：阻塞唤醒验证（`/api/mail/wait`、`/api/tasks/wait` 长轮询 + MCP 调用链回放）。
  跑之前要先起服务，并在塔台注册 `e2e-a`、`e2e-b` 两个 Agent；脚本读 `%LOCALAPPDATA%\AgentDock\service-token`。
- `measure-gap.py` / `measure-gap2.py`：托盘弹窗间隙像素测量，输入两张截图（Win+Shift+S 或 winapp ui screenshot），
  输出任务栏上沿、面板底边、间隙高度。需要 `pip install pillow`；`measure-gap2.py` 用边缘检测，v2 更稳。
- `out/` 是脚本的临时产物目录，已 gitignore。
