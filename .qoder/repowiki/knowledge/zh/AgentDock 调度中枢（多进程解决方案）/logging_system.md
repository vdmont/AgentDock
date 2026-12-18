## 1. 使用的框架与工具

AgentDock 的日志体系是**两层结构**：

- **服务端（AgentDock.Service，WinUI App 内部托管的 ASP.NET Core / .NET WebAssembly 宿主）**：使用 **Microsoft.Extensions.Logging** 抽象（`ILogger<T>`），通过 `appsettings.json` 注入 `Logging.LogLevel` 配置，由 .NET 内置控制台/调试/事件输出 sink 消费。
- **桌面客户端（AgentDock.App，WinUI 3）**：不使用 `ILogger`，而是自实现一个极轻量的单例写入器 `AgentDockLog`，直接以 append 方式向 `%LOCALAPPDATA%\AgentDock\ui.log` 写文本行；异常被静默吞掉。该日志在打包时随 MSIX 重定向到包私有数据目录。

连接器运行时 `connector/adapters/*.mjs` 使用 Node 标准 `console`（未采用结构化日志）。测试项目用 xunit 自带的 `Assert.*` 配合日志上下文验证行为（如 `WaitAndCallLogTests.cs`、`MailStoreTests.cs`、`CompletionModeTests.cs`）。

## 2. 关键文件

| 文件 | 作用 |
| --- | --- |
| `src/AgentDock.Service/appsettings.json` | 全局 LogLevel 默认值：`Default = Information`，`Microsoft.AspNetCore = Warning` |
| `src/AgentDock.Service/appsettings.Development.json` | Development 配置，与服务端相同 |
| `src/AgentDock.App/AgentDockLog.cs` | UI 侧轻量日志写入器，目标 `%LOCALAPPDATA%\AgentDock\ui.log` |
| `src/AgentDock.Service/AgentRegistryMonitor.cs` | 注入 `ILogger<AgentRegistryMonitor>`，记录监控失败（Error） |
| `src/AgentDock.Service/HubBroadcaster.cs` | 注入 `ILogger<HubBroadcaster>`，记录链式写入/广播失败的 Warning |
| `src/AgentDock.Service/AgentRegistry.cs` | 注入 `ILogger<AgentRegistry>`，记录离线/心跳超时信息（Information） |
| `src/AgentDock.Service/MailStore.cs` | 注入 `ILogger<MailStore>`，记录投递、仓库初始化与提交读取失败 |
| `src/AgentDock.Core/AgentOrchestrator.cs` | 核心层亦接收并透传 `ILogger`（供 Service 层注入） |
| `src/AgentDock.App/TracePage.xaml.cs` | 页面加载失败时回写到 `ui.log`（作为 `AgentDockLog.Write` 的使用示例） |

## 3. 架构与约定

### 服务端的 DI + ILogger
服务类全部以构造函数注入 `ILogger<TClassType>`，由 `Program.cs` 提供的 `IServiceCollection.AddLogging()` + `Configuration` 装配（`.csproj` 引用了 `Microsoft.Extensions.Logging*` 包）。这是标准 ASP.NET Core 日志管线：配置 → LoggerFactory → 各 sink。

### LogLevel 策略
- 业务运行状态（注册、离线、心跳、邮件投递、仓库初始化）→ `Information`
- 可预期且非致命的 I/O 失败（链式持久化失败、事件广播失败、邮箱提交读取失败）→ `Warning`
- 底层故障（监控初始化失败等）→ `Error`（带 Exception 消息参数，即 `LogError(ex, "...")` 形式）
- HTTP 中间件自身输出被抑制至 `Warning`（`"Microsoft.AspNetCore": "Warning"`）

注意没有对 `Debug`/`Trace` 做区分使用，也没有按模块前缀或命名空间覆盖 LogLevel——所有类别统一走 `Default`。

### 结构化字段
部分调用使用 `ILogger` 的**消息模板参数**而非字符串插值，例如：
- `_logger.LogInformation("Agent {AgentId} 已离线，挂载历史已保留。", agentId);`
- `_logger.LogWarning(ex, "写入调用链记录失败（{EventType}）。", hubEvent.Type);`
- `_logger.LogInformation("邮件 {MailId} 已投递给 {To}（commit {Commit}）。", mailId, toAgentId, commit);`
这使得 `{AgentId}`、`{EventType}`、`{MailId}` 等键会成为结构化属性（取决于具体 sink 是否解析模板）。其余日志则使用 `$"..."` 字符串插值（属于纯文本），两者混用是本项目的现状。

### UI 层日志约定
`AgentDockLog.Write(message)` 是一个线程安全的 `AppendAllText`：加锁、创建目录、`DateTimeOffset.Now:O` 时间戳 + 消息 + 换行，失败时完全静默。它被用于 TracePage 等非关键路径的错误回写，不产生任何输出目标之外的副作用。

### 无集中 Logger 门面
项目中不存在统一的 `Logger`/`Log` 静态门面类（除 `AgentDockLog` 外），调用点直接向自己的类注入 `ILogger<T>`，因此每条日志天然带上 `T` 作为 logger name。

## 4. 约定与约束

- **服务端日志级别以 `appsettings.json` 为准**：`Default` 为 `Information`，`Microsoft.AspNetCore` 为 `Warning`；`appsettings.Development.json` 保持同等设置。（依据：`src/AgentDock.Service/appsettings.json`、`appsettings.Development.json`）
- **服务类通过构造函数注入 `ILogger<T>`**，不在类内新建 `LoggerFactory`；日志实例由 DI 提供。（依据：`AgentRegistry.cs`、`AgentRegistryMonitor.cs`、`HubBroadcaster.cs`、`MailStore.cs`）
- **`Information` 表示业务正常进程事件，`Warning` 表示可恢复 I/O 问题，`Error` 表示不可恢复的底层异常**。（依据：各服务类的实际调用分布）
- **需要结构化字段的日志使用 `{Param}` 模板参数形式**，而非拼接字符串；纯文本场景使用 `$""` 插值。（依据：`AgentRegistry.cs`、`HubBroadcaster.cs`、`MailStore.cs` 中并列存在的两种写法）
- **UI 层不允许抛错到系统日志**：`AgentDockLog.Write` 捕获所有异常并丢弃，保证界面不会因为写日志而崩溃。（依据：`AgentDockLog.cs` 的 try/catch 空实现）
- **Connector 适配器（Node/ESM）** 未接入 `.NET` 日志管道，仅用 `console` 输出，不在 AgentDock 的统一日志体系之内。（依据：`connector/adapters/codex.mjs` 等文件）

本仓库未引入 Serilog、NLog、OpenTelemetry 等第三方日志框架，也不存在单独的 `log/` 目录或日志轮转配置。