# AgentDock

AgentDock 是一个 Windows 11 本地多 Agent 调度中枢。它提供统一的 Agent 注册、心跳、任务委派、工作区隔离、结果汇总和实时状态界面。

AgentDock **不内置或探测任何具体 Agent 的私有安装路径，也不代替连接器执行厂商 CLI**。每个 Agent 由自己的连接器负责执行；AgentDock 只消费通用的自描述信息和回调协议。

## 核心能力

- 通用 Agent 自注册、心跳、注销和 SQLite 持久化
- 持久挂载历史：连接器退出只标记离线，不删除注册；支持通过已保存启动规格离线唤醒
- 任意 Agent 可在不同任务中动态担任主 Agent 或子 Agent
- 本机回环回调任务派发，支持进度、完成和失败回报
- MCP、HTTP API 和 SignalR 三种接入方式
- 每个任务独立 Git worktree，子任务结果递归合并
- 明确完成判定：非空总结 + 真实文件变更；只读任务需显式允许无变更
- WinUI 3 可滚动 Agent 列表与 SVG 状态角标；已注册 Agent 自动显示注册图标
- Windows 托盘紧凑状态弹窗
- MSIX 安装包：双击桌面图标打开主窗口，托盘弹窗自动启动；一键启动与开机自启动在设置中调整

## 解决方案结构

- `src/AgentDock.Core`：领域模型、注册协议、远程适配器、任务编排、worktree 管理
- `src/AgentDock.Service`：ASP.NET Core 本地服务、SignalR、MCP、SQLite、注册表
- `src/AgentDock.App`：WinUI 3 托盘与可视化界面
- `src/AgentDock.Adapters`：可选的通用 CLI 适配器基类，不包含内置厂商 Agent
- `connector`：通用 Node.js 连接器运行时、MCP 桥接与 Agent 薄适配器
- `tests/AgentDock.Tests`：单元测试与协议测试

## 安装与使用（MSIX）

AgentDock 以 MSIX 软件包发布。从 [GitHub Releases](https://github.com/vdmont/AgentDock/releases) 下载 `AgentDock.msix` 与对应的 `AgentDock.cer`：

```powershell
# 首次安装前，信任发布证书（本地计算机 > 受信任的人）
certutil -addstore -f "TRUSTEDPEOPLE" AgentDock.cer

# 安装
Add-AppxPackage .\AgentDock.msix
```

也可以直接双击 `.msix` 按向导安装。安装完成后：

- 桌面出现 **AgentDock** 图标，双击即打开主窗口；
- 右下角托盘弹窗随之启动，左键托盘图标可随时查看紧凑状态；
- 本地服务（只监听 `http://127.0.0.1:18765`）随应用自动拉起，无需任何脚本。

### 主界面设置

打开主窗口 → 右上角 **设置**：

| 选项 | 说明 |
| --- | --- |
| 启动时自动拉起本地服务 | 即“一键启动”；关闭后 AgentDock 只作为界面运行 |
| 启动 AgentDock 时打开主窗口 | 关闭后双击图标只驻留托盘 |
| 开机自启动 | 打包后走 MSIX StartupTask，也可在 系统 设置 > 应用 > 启动 中开关 |
| 开机自启动时打开主窗口 | 默认关闭：开机后只驻留托盘 |
| 桌面快捷方式 | 创建 / 移除桌面图标 |

这些选项取代了旧版 `AgentDock.cmd`、`Install-Startup.cmd` 等脚本；脚本仅保留给开发模式使用。

### 开发模式

```powershell
dotnet run --project src/AgentDock.Service/AgentDock.Service.csproj
dotnet run --project src/AgentDock.App/AgentDock.App.csproj -- --show
```

## 托盘与主界面

- 默认启动后隐藏到 Windows 通知区域。
- 左键托盘图标弹出紧凑状态列表。
- 右键菜单提供“打开 AgentDock”“刷新状态”“退出”。
- 关闭主窗口只会隐藏到托盘。
- 主界面使用可滚动列表，可容纳大量 Agent。
- 任务表单中的“允许无文件变更”用于分析、审查或只读任务。

## 任务表单怎么用

主界面底部是任务创建区域，从左到右、从上到下含义如下：

1. **选择主 Agent**
   - 下拉框只显示具备 `canLead` 能力的 Agent。
   - 在线 Agent 直接接收任务；显示“离线 · 可唤醒”的 Agent 会使用上次保存的启动规格执行一次性任务。
2. **Git 仓库路径**
   - 填写本地 Git 仓库的绝对路径，例如 `D:\Code\MyProject`。
   - 仓库必须已经存在至少一次提交；主工作区应保持干净，否则自动合并会停止。
3. **任务描述**
   - 用自然语言写清目标、涉及的文件、期望的测试和验收标准。
   - 主 Agent 可以自行调用 `agentdock_delegate` 把子任务派给其他 Agent。
4. **允许无文件变更**
   - 默认不勾选，适用于写代码、生成脚本、修复问题等必须产生真实变更的任务。
   - 只有代码审查、架构分析、只读调研等任务才勾选；完成后仍必须提交非空总结。
5. **开始任务**
   - AgentDock 会创建独立 Git worktree，并把任务派给选定的主 Agent。
   - 左侧列表显示 Agent 状态，右侧活动流显示进度和消息。
   - 有真实变更且主工作区干净时会自动合并；遇到冲突会停止并记录错误。

示例：

```text
主 Agent：Codex Local Connector
仓库：D:\Code\MyProject
任务：为项目增加一个排序算法比较脚本，运行测试并在总结中列出结果。
允许无文件变更：不勾选
```

## 文档

- **Repo Wiki 与知识卡片**（Agent 接手必读，Qoder 生成）：`.qoder/repowiki/zh/content/`（Wiki 页面）与 `.qoder/repowiki/knowledge/zh/`（知识卡片）——代码结构、协议、模块职责按需检索；生成物请在 Qoder 知识中心修改后重新导出。
- **人工维护文档**：[docs/wiki/README.md](docs/wiki/README.md)——设计原则、构建发布命令、时间线、本机环境坑。
- **竞品调研与方向决策**：[docs/research/2026-12-competitor-landscape.md](docs/research/2026-12-competitor-landscape.md)——GitHub 同类项目对比、ACP 等一手核实、已定方向与路线。
- Agent 接入指南：[docs/AGENT_CONNECTOR_GUIDE.md](docs/AGENT_CONNECTOR_GUIDE.md)
- 通用桥与宿主安装器：[tools/bridge/README.md](tools/bridge/README.md)——`node tools/bridge/install.mjs` 一条命令查看（`--apply` 写入）本机各 Agent 宿主是否已挂上塔台。

完整协议见：

- [Agent 接入指南](docs/AGENT_CONNECTOR_GUIDE.md)
- [通用 Connector 运行时](connector/README.md)
- [连接器清单 Schema](docs/connector-manifest.schema.json)
- [MCP 配置示例](docs/examples/mcp-config.json)
- [注册请求示例](docs/examples/registration-request.json)
- [离线启动规格示例](docs/examples/offline-launch.json)
- [远程任务载荷示例](docs/examples/remote-task.json)
- [连接器清单示例](docs/examples/agentdock.connector.json)

最小接入流程：

1. Agent 读取接入指南。
2. 连接器声明 Agent ID、能力、回调地址或离线启动规格和心跳间隔。
3. （可选）声明 `iconUrl`，AgentDock 主界面与托盘弹窗自动显示 Agent 图标。
4. 调用 `POST /api/agents` 或 MCP `agentdock_register` 注册。
5. 定期调用心跳接口保持在线；正常退出调用 `detach` 保留挂载历史。
6. 在线时接收 AgentDock 派发的任务；离线时可由 AgentDock 使用已保存启动规格执行一次性任务。
7. 调用进度、完成或失败接口回报真实结果。

## 完成判定

AgentDock 不会把“进程退出码 0”或“Git 合并成功”直接当作任务成功：

- 没有非空明确总结：`InvalidCompletion`
- 有总结但没有文件变更，且未允许只读任务：`NoChanges`
- 有真实变更：进入合并流程
- 分析或审查任务：创建任务时显式设置 `allowNoChanges=true`

最终 Agent 总结会保留在 `result`，合并信息单独保存在 `mergeSummary`。

## 数据位置

本地令牌：

```text
%LOCALAPPDATA%\AgentDock\service-token
```

SQLite 数据库：

```text
%LOCALAPPDATA%\AgentDock\agentdock.db
```

任务 worktree：

```text
%LOCALAPPDATA%\AgentDock\worktrees\<task-id>
```

Agent 图标缓存：

```text
%LOCALAPPDATA%\AgentDock\icons
```

打包（MSIX）运行时，以上路径由 Windows 重定向到包私有数据目录：

```text
%LOCALAPPDATA%\Packages\AgentDock_<发布者哈希>\LocalCache\Local\AgentDock
```

## 安全说明

- 服务只绑定回环地址 `127.0.0.1`。
- API、SignalR 和 MCP 端点都要求本地令牌。
- Agent 回调地址只允许本机 HTTP/HTTPS 回环地址。
- Agent 在独立 Git worktree 中执行。
- 自动合并前会检查目标工作区是否干净。
- 令牌不写仓库、不打印日志、不发远程。
- 连接器不得读取其他 Agent 的认证文件、Cookie 或会话数据库。

## 已知限制

- AgentDock 不负责目标 Agent 的模型调用、CLI 参数或私有 API 兼容性。
- GUI 自动化连接器需要连接器自行实现并标记为实验性。
- 自动合并遇到冲突时会停止并记录错误，需要人工处理。
- 当前任务队列和 Agent 执行进程不跨 AgentDock 服务重启自动恢复；Agent 注册记录、回调地址和离线启动规格会持久化。
- 离线 Agent 必须保存启动规格才能被直接唤醒；只有 GUI 且无自动执行接口的 Agent 仍需打开一次连接器。

## 许可证

Apache-2.0，全文见 [LICENSE](LICENSE)，补充声明见 [NOTICE](NOTICE)。AgentDock 的名称与图标归项目作者所有，不随代码一同授权；欢迎 fork，请使用你自己的名称与品牌。
