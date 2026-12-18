## 1. 使用的系统与方法

AgentDock 是一个 .NET 11（WinUI 3 + ASP.NET Core WebApplication）混合 C# 项目，并附带 Node.js ESM `connector` 运行时。错误处理采用**语言内置机制 + `Microsoft.Extensions.Logging`** 的组合，没有统一的自定义异常类型库、全局异常处理中间件或结构化错误码框架。

- **.NET 侧**：使用 `System.InvalidOperationException`、`KeyNotFoundException`、`FileNotFoundException`、`ProcessException` 等标准异常；通过注入的 `ILogger<T>` 记录错误信息；HTTP 端点用局部 `try/catch` 把异常改写为 JSON 响应体中的 `{ error }` 字段。
- **Node 侧**：使用 `throw new Error(...)`；对外暴露一个 `compactError(error)` 辅助函数把对象级 `Error` 压缩成 message 字符串。

## 2. 关键文件与位置

| 文件 | 职责 |
|---|---|
| `src/AgentDock.Service/Program.cs` | Service 入口；注册 `SimpleConsole` 日志；定义单实例 `Mutex`；挂载安全校验中间件及全部 REST/MCp/SSE 端点；每个写操作的 `try/catch` 统一返回 `BadRequest` / `NotFound` 带 `{error}`。
| `src/AgentDock.Core/AgentOrchestrator.cs` | 编排层核心；参数校验失败时抛 `InvalidOperationException`（如“完成总结不能为空”“父任务不存在”）；任务执行失败时 `_logger.LogError(ex, ...)` 记录。 |
| `src/AgentDock.Service/MailStore.cs` | 邮箱投递逻辑；大量 `try/catch { }` 吞掉写盘失败，对 `git` 调用失败抛出 `InvalidOperationException`（含 `exit code` 与 stderr）。 |
| `src/AgentDock.Service/AgentRegistryMonitor.cs` | `OperationCanceledException` + `stoppingToken.IsCancellationRequested` 守卫优雅取消，其它异常 `_logger.LogError`。 |
| `src/AgentDock.Adapters/CliAgentAdapterBase.cs` | CLI Agent 进程启动；`Process.Start` 结果为空时抛 `InvalidOperationException`；捕获 `OperationCanceledException` 走取消分支。 |
| `src/AgentDock.App/AgentDockLog.cs` | UI 侧日志写入，`catch` 块完全静默，保证日志失败不干扰 UI。 |
| `src/AgentDock.Service/HubBroadcaster.cs` | SignalR 广播循环；`catch (Exception ex)` + `catch (OperationCanceledException) when (...)` 分别处理异常与取消。 |
| `connector/index.mjs` | Node 连接器；`compactError` 规范化错误，`postJson`/`getJson` 在 `!response.ok` 时抛 `Error('AgentDock returned HTTP ...')`；SSE 请求体大小超限直接 throw。 |
| `tests/AgentDock.Tests/*` | 单元测试用 `Assert.Throws<InvalidOperationException>(...)` 断言各种参数校验失败场景。 |

## 3. 架构与约定

### 3.1 异常选型以标准类型为默认
代码中**没有自定义 Exception 派生类**。所有业务语义错误（参数为空、状态非法、找不到 Agent/Task、工作区创建失败）统一抛 `System.InvalidOperationException`（部分键查找失败用 `KeyNotFoundException`）。这使测试层可以直接断言 `InvalidOperationException`。

### 3.2 日志是主“错误传播”通道
各层通过构造函数注入 `ILogger<T>`：
- `AgentOrchestrator` → `_logger.LogError(ex, "Agent {AgentId} 执行任务 {TaskId} 失败。", taskId)`
- `AgentRegistryMonitor` → `_logger.LogError(ex, "Agent 注册表监控失败。")`
- `MailStore`、`HubBroadcaster` 同理。
UI 侧 `AgentDockLog.Write` 绕过 DI，向 `%LOCALAPPDATA%\AgentDock\ui.log` 追加文本；内部 `catch` 静默，确保日志失败不会崩溃 UI。

### 3.3 HTTP 层：无全局 ExceptionHandler，按端点局部 try/catch
`Program.cs` 中没有 `builder.UseExceptionHandler(...)` 或 `app.UseStatusCodePages(...)`。每个可能抛异常的端点自行 catch：
- `/api/agents`、`/api/tasks` → `Results.BadRequest(new { error = ex.Message })`
- `/api/agents/{id}/heartbeat`、`/detach`、`/unregister` → `KeyNotFoundException` 分支返回 `Results.NotFound(new { error = ex.Message })`
- `/health`、`/api/state`、`/api/agents`、`/api/tasks/{id}`、进度/完成/失败回传等**不回写 `error` 字段**的错误未覆盖——会落到默认的 ASP.NET Core unhandled exception pipeline。
安全中间件在非回环 IP 上直接设置 `401` + `{ error: "Unauthorized" }`，属于显式的认证失败路径。

### 3.4 资源清理与取消
- 取消用 `CancellationToken` 贯穿（`WaitForTaskAsync`、`WaitForMailAsync`、`HubBroadcaster` 广播循环），并通过 `OperationCanceledException` 特判分支退出。
- `WorkspaceManager` / `AgentLaunchRunner` / `MailStore` 中 `Process.Start` 返回 null 即立即 `throw`，避免后续空引用。Git 命令封装则捕获 `process.ExitCode` 拼出 `InvalidOperationException` 消息。
- `HubBroadcaster` 循环同时 `catch (OperationCanceledException)` with guard 和通用 `catch (Exception ex)`。

### 3.5 Node connector 的错误模型
`postJson` / `getJson` 对非 2xx 响应直接 `throw new Error(...)`，caller 负责再上层收敛；SSE 解析器只在 `JSON.parse` 失败处有隐式抛错，没有在外部包一层 try/catch；`compactError(error)` 是把任意错误序列化进 payload 的约定入口。Body 大小超过 `MAX_CALLBACK_BODY_BYTES` 直接抛 `Error("Callback payload is too large.")`。

### 3.6 错误在 UI / 前端的表现
`MainPage.xaml.cs`、`SettingsPage.xaml.cs`、`TrayFlyoutWindow.cs` 等 WinUI 页面各自 try/catch 显示消息框或通过 `AgentDockLog` 落盘；Service 侧 `AgentDockTools` 同样用 `try/catch` 包裹 shell 调用。没有中央的异常对话框组件。

## 4. 观察到的约定与约束

1. **不要为新增错误专门新建 `class XxxException`**——现有模式是直接使用 `InvalidOperationException` 并附含上下文的消息（例如 `"无法启动 {Info.DisplayName}"`、`"upTo 不是该邮箱的祖先提交。"`）。
2. **需要跨 HTTP 边界携带错误时，返回 `{ error }` 的 JSON 体**（`Program.cs` 中 `BadRequest(new { error = ex.Message })` 与 `NotFound(new { error = ex.Message })` 是唯一两种写法）。客户端应检查 HTTP status 后再读取 `error` 字段。
3. **长生命周期后台循环（广播、注册表监控、邮箱监听）必须区分取消与异常**——统一采用 `catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)` 配合 `catch (Exception ex) { _logger.LogError(...) }` 模式。
4. **I/O 不可恢复性用静默 catch 降级**——`MailStore` 里 `File.Delete(indexPath)`、`IndexWriter.AddDocument` 等的 `catch { }` 保证磁盘损坏不阻断任务流；`AgentDockLog` 同理。这是一种有意设计的降级策略，而非遗漏。
5. **CLI/进程调用失败一律 `throw new InvalidOperationException(...)`**——`CliAgentAdapterBase`、`MailStore`、`AgentLaunchRunner` 都遵循同一句式：`??? ?? throw new InvalidOperationException($"...git 不可用：请确认本机已安装 git。")`。
6. **Node 侧对外暴露的错误统一走 `compactError`**——`connector/index.mjs` 中的工具方法把 `Error` 对象的 `.message` 作为错误摘要返回给上游，供上层聚合。