## 总体思路

AgentDock 的运行时配置没有集中式单例，而是按“进程 + 语言平台”分别由 .NET 的 `Microsoft.Extensions.Configuration` / `System.Text.Json` 与 Node.js 运行时的环境变量、构造参数和 JSON 文件共同承载。核心约定是：**服务端的令牌通过 `AGENTDOCK_TOKEN` 环境变量跨进程传递**，客户端连接器通过读取该令牌路径与服务端 HTTP API 通信。

## 关键文件与位置

- **AppSettings.cs** (`src/AgentDock.App/AppSettings.cs`) — WinUI 3 前端的应用级设置；持久化到 `%LOCALAPPDATA%\AgentDock\settings.json`。
- **appsettings.json** / **appsettings.Development.json** (`src/AgentDock.Service/appsettings.json`) — ASP.NET Core 的基础配置（仅 Logging、AllowedHosts），其余值由构建时注入的环境变量或命令行参数覆盖。
- **Program.cs** (`src/AgentDock.Service/Program.cs`) — 服务端配置入口，读取 `AgentDock:Port`、`AgentDock:WorktreesPath`，并把生成的 token 写入 `Environment.SetEnvironmentVariable("AGENTDOCK_TOKEN", ...)` 供子进程读取。
- **index.mjs** (`connector/index.mjs`) — Node.js 侧连接器实现，提供 `defaultTokenPath()` 读取 `%LOCALAPPDATA%\AgentDock\service-token`，以及 `AgentDockConnector` 构造函数中可覆盖的服务地址、心跳、执行超时等。
- **docs/connector-manifest.schema.json** 及 `docs/examples/*.json` — connector manifest JSON Schema 与示例，用于注册 Agent 适配器清单。
- **launchSettings.json** (`src/AgentDock.App/Properties/launchSettings.json`, `src/AgentDock.Service/Properties/launchSettings.json`) — Visual Studio 开发期启动变量。

## 配置层次与加载顺序

### 1) 应用设置 (`AppSettings`) —— 用户可调开关

`AppSettings.Load()` 从固定路径读取 JSON，缺失则返回默认实例；异常时静默回退为默认值，保证 UI 能正常启动。字段全部使用 `[JsonPropertyName]` 映射：

| 属性 | 键名 | 默认值 | 用途 |
|---|---|---|---|
| `LaunchMainWindow` | `launchMainWindow` | `true` | 双击图标时是否打开主窗口 |
| `LaunchMainWindowOnAutostart` | `launchMainWindowOnAutustart` | `false` | 开机自启时是否打开主窗口 |
| `RunLocalService` | `runLocalService` | `true` | 启动时自动拉起本地 Service |
| `DesktopShortcut` | `desktopShortcut` | `true` | 维护桌面快捷方式 |
| `Autostart` | `autostart` | `false` | 开机自启 (StartupTask) |

保存使用 `SaveLock` 锁串行写盘，写入失败也不阻断主流程。

### 2) ASP.NET Core 配置 (`builder.Configuration`)

`Program.cs` 通过 `builder.Configuration.GetValue(...)` 读取顶层 Key，并直接通过索引器读 `AgentDock:WorktreesPath`。这意味着 Service 层的关键配置以 `AgentDock:` 命名空间形式注入（端口、worktree 目录），典型来源是部署脚本与环境变量，而不是写在 `appsettings.json` 里——后者只保留日志级别和 AllowedHosts 这两个不常改的值。

同时通过 `builder.WebHost.UseUrls($"http://127.0.0.1:{port}")` 把端口绑定在仅本地回环地址，避免暴露到外网。

### 3) 安全令牌 —— 环境变量传递

Service 启动后调用 `Environment.SetEnvironmentVariable("AGENTDOCK_TOKEN", security.Token)`，让所有子进程（包括 Node connector）都可以读到同一个 secret。Node 侧通过 `defaultTokenPath()` 默认指向 `%LOCALAPPDATA%\AgentDock\service-token` 文件，并用 `security.IsAuthorized(context)` + 请求头 `X-AgentDock-Token` 做校验——两者必须一致。校验函数 `timingSafeEqual` 用于防止时序攻击。

### 4) Node 连接器构造参数 —— 连接点配置

`AgentDockConnector` 构造函数接受大量可选参数，作为连接器层面的“运行时配置”，覆盖默认行为：

| 参数 | 默认值 | 说明 |
|---|---|---|
| `tokenPath` | `%LOCALAPPDATA%\AgentDock\service-token` | 服务端 token 文件路径 |
| `serviceBaseUrl` | `http://127.0.0.1:18765` | 服务端根地址，末尾 `/` 会被清理 |
| `callbackPath` | `/agentdock/tasks` | 回调路径 |
| `heartbeatSeconds` | `30` | 心跳间隔，限 [5, 300] |
| `executionTimeoutSeconds` | `1800` | 执行超时，限 [30, 86400] |
| `launchSpec` | `null` | 任务 launch 规约 |
| `registrationEnabled` | `true` | 是否自动注册 |
| `version` | `"0.1.0"` | 连接器版本上报 |

连接器内部对 `serviceBaseUrl` 做正则替换去除尾部 `/`，对 `heartbeatSeconds` / `executionTimeoutSeconds` 做 clamp 限制，属于内置的边界约束。

### 5) Agent 清单 —— JSON schema 验证

`connector/adapters/codex.mjs`、`adapters/manual-inbox.mjs`、`adapters/runner.mjs` 各自导入一个同名的 agent JSON 配置文件（如 `codex.json`），定义 `agent.id`、`name`、`version` 等字段。`docs/connector-manifest.schema.json` 给出完整 Schema，`tests/e2e` 与 `tools/bridge/agents/*.json` 用真实样例来验证格式正确性。

### 6) WebAPI 契约即“接口配置”

`Program.cs` 中声明的所有路由（`/health`、`/api/mail/wait`、`/api/tasks/{taskId}/complete`、`/hubs/agentdock`、`/mcp`）构成了连接器必须遵循的通信协议，是连接器端“远端配置”的实际来源；URL 格式与超时（默认 30s，wait 类端点最大 55s）被硬编码在代码中，而非外部配置项。

## 约定与约束（descriptive + verified）

- **应用级设置统一落在 `%LOCALAPPDATA%\AgentDock\settings.json`**，由 `AppSettings` 负责读写；MSIX 打包下该路径被系统重定向到包私有数据目录，因此 App 与 Service 能读到同一份内容。这条由代码注释与 `Path.Combine(Environment.SpecialFolder.LocalApplicationData, "AgentDock", "settings.json")` 实现。
- **所有 `AgentDock:` 前缀的配置来自 IConfiguration 源**（环境变量、命令行、launchSettings），未显式赋值时走 ASP.NET Core 默认：端口 `18765`、工作区目录为 `%LOCALAPPDATA%\AgentDock\worktrees`。
- **token 以环境变量 `AGENTDOCK_TOKEN` 注入，HTTP 头 `X-AgentDock-Token` 传输**，两边缺一不可；服务端使用 `timingSafeEqual` 比较，禁止明文泄露。
- **Connector 的 `tokenPath` 默认指向 `%LOCALAPPDATA%\AgentDock\service-token`**，该位置由 `defaultTokenPath()` 在 Windows 上通过 `process.env.LOCALAPPDATA` 计算得到。
- **连接器构造函数参数存在范围上限/下限**：`heartbeatSeconds ∈ [5,300]`、`executionTimeoutSeconds ∈ [30,86400]`，超出会被钳制。
- **`AppSettings.Load` 对所有异常吞掉并退回默认实例**——加载失败不会导致进程崩溃，但也不会提示错误。
- **`AppSettings.Save` 使用静态 `SaveLock` 保证线程安全写入**，且目录不存在时会先创建。
- **`AllowedHosts: "*"`** 表示 ASP.NET Core 默认不接受外部主机头过滤（仅本地 IP 绑定限制了暴露面）。
- **Connector Manifest JSON 需符合 `docs/connector-manifest.schema.json`**，示例见 `docs/examples/`（`agentdock.connector.json`、`mcp-config.json` 等）。