# 连接器清单 JSON Schema

<cite>
**本文引用的文件**
- [connector-manifest.schema.json](file://docs/connector-manifest.schema.json)
- [agentdock.connector.json](file://docs/examples/agentdock.connector.json)
- [offline-launch.json](file://docs/examples/offline-launch.json)
- [mcp-config.json](file://docs/examples/mcp-config.json)
- [registration-request.json](file://docs/examples/registration-request.json)
- [AGENT_CONNECTOR_GUIDE.md](file://docs/AGENT_CONNECTOR_GUIDE.md)
- [AgentModels.cs](file://src/AgentDock.Core/AgentModels.cs)
- [RemoteAgentAdapter.cs](file://src/AgentDock.Core/RemoteAgentAdapter.cs)
- [AgentRegistry.cs](file://src/AgentDock.Service/AgentRegistry.cs)
</cite>

## 目录

1. [文档用途与阅读建议](#文档用途与阅读建议)
2. [Schema 整体结构](#schema-整体结构)
3. [顶层必填字段规则](#顶层必填字段规则)
4. [字段逐项参考](#字段逐项参考)
5. [可扩展字段语义](#可扩展字段语义)
6. [最小可用 Manifest 样本](#最小可用-manifest-样本)
7. [离线启动样本](#离线启动样本)
8. [MCP 配置样本](#mcp-配置样本)
9. [与现有示例文件的差异说明](#与现有示例文件的差异说明)
10. [schemaVersion 兼容性判断](#schemaversion-兼容性判断)
11. [与服务端解析和运行时组件的关系](#与服务端解析和运行时组件的关系)
12. [调试清单](#调试清单)
13. [演进建议](#演进建议)

### 文档用途与阅读建议

`docs/connector-manifest.schema.json` 是连接器清单的约束来源。它描述了 AgentDock 能够接受的连接器元数据形状，而不是描述注册请求、MCP 客户端配置或一次性离线启动对象的完整 API。

本文的目标：

- 逐项说明 schema 中的关键字段及其校验规则。
- 明确 `required`、可选字段、取值范围、正则表达式和默认值。
- 区分清单对象、服务端注册请求对象与离线启动对象。
- 给出可直接对照的最小样本。
- 解释 `metadata`、`capabilities`、`callback`、`launch.command` 等字段的扩展边界。
- 把 `schemaVersion` 与连接器实现、注册接口、适配器创建流程联系起来。

读者不需要逐行理解 JSON Schema 实现；只需记住：**清单必须通过 JSON Schema 校验，再通过注册接口的领域模型校验，最后才进入内存注册表和可调度生命周期。**

**章节来源**
- [connector-manifest.schema.json:1-9](file://docs/connector-manifest.schema.json#L1-L9)
- [AGENT_CONNECTOR_GUIDE.md:1-30](file://docs/AGENT_CONNECTOR_GUIDE.md#L1-L30)

### Schema 整体结构

当前 schema 使用 JSON Schema Draft 2020-12，并禁止未声明的顶层属性。因此，`schemaVersion`、`agent`、`capabilities`、`connection` 四个字段同时缺失时，校验会失败；而新增未知属性也会触发校验错误。

```mermaid
flowchart TD
    Start["收到清单 JSON"] --> TopLevel{"是否包含 schemaVersion、agent、capabilities、connection"}
    TopLevel -->|否| TopLevelError["报告缺失顶层必填字段"]
    TopLevel -->|是| TypeCheck{"是否只包含已声明的顶层属性"}
    TypeCheck -->|否| UnknownProperty["报告未允许的额外属性"]
    TypeCheck -->|是| AgentCheck{"agent 是否包含 id、displayName、kind、version"}
    AgentCheck -->|否| AgentRequired["报告 agent 内部必填字段缺失"]
    AgentCheck -->|是| ValidationPass["Schema 校验通过<br/>继续由服务端领域模型校验"]
    TopLevelError --> End(["失败"])
    UnknownProperty --> End
    AgentRequired --> End
    ValidationPass --> End
```

**图表来源**
- [connector-manifest.schema.json:1-9](file://docs/connector-manifest.schema.json#L1-L9)
- [connector-manifest.schema.json:20-131](file://docs/connector-manifest.schema.json#L20-L131)

#### 顶层属性约束

| 属性 | 类型 | 必填 | 额外行为 |
|---|---:|---:|---|
| `schemaVersion` | 数字常量 | 是 | 必须等于 `1` |
| `agent` | 对象 | 是 | 内部要求 `id`、`displayName`、`kind`、`version` |
| `capabilities` | 对象 | 是 | 禁止额外属性，布尔能力按默认值填充 |
| `connection` | 对象 | 是 | 必须匹配七种连接模式之一 |
| `callback` | 对象 | 否 | 提供时必须满足 URL 与超时范围 |
| `launch` | 对象 | 否 | 提供时必须满足命令数组与工作目录规则 |
| `execution` | 对象 | 否 | 禁止额外属性 |
| `runtime` | 对象 | 否 | 禁止额外属性 |
| `registration` | 对象 | 否 | 禁止额外属性 |
| `metadata` | 对象 | 否 | 允许任意附加属性 |

**章节来源**
- [connector-manifest.schema.json:1-9](file://docs/connector-manifest.schema.json#L1-L9)
- [connector-manifest.schema.json:20-131](file://docs/connector-manifest.schema.json#L20-L131)
- [connector-manifest.schema.json:201-224](file://docs/connector-manifest.schema.json#L201-L224)

### 字段逐项参考

#### schemaVersion

| 项目 | 值 |
|---|---|
| 类型 | 数值常量 |
| 必填 | 是 |
| 允许值 | `1` |
| 典型错误 | 如果值为其他整数或字符串，校验器不会把它当作 `const` 匹配，常见返回“应等于指定常量”的失败消息 |

`schemaVersion` 不是通用版本号语义中的兼容等级，而是当前清单格式的版本标记。若未来需要破坏性变更，应引入新的常量值，例如 `2`，并在服务端增加显式分支处理，而不是一次性修改 `const` 的合法值。

**章节来源**
- [connector-manifest.schema.json:10-13](file://docs/connector-manifest.schema.json#L10-L13)

#### agent

| 子字段 | 类型 | 必填 | 长度限制 | 校验规则 |
|---|---|---:|---|---|
| `id` | 字符串 | 是 | 2–64 | 必须以字母或数字开头，后续可使用字母、数字、点、下划线、连字符 |
| `displayName` | 字符串 | 是 | 1–80 | 不得为空字符串 |
| `kind` | 字符串 | 是 | 1–80 | 目前不做枚举校验，应由调用方根据实际 Agent 语义选择 |
| `version` | 字符串 | 是 | 1–40 | 不得为空字符串 |
| `description` | 字符串 | 否 | 最多 500 | 仅长度校验 |
| `homepage` | 字符串 | 否 | 最少 1 | 没有统一 URL 正则，建议由上层逻辑再校验 |
| `icon` | 字符串 | 否 | 最少 1 | 注释说明应为宿主真实图标或标准地址，但未在 schema 内执行该业务规则 |
| `iconKeywords` | 字符串数组 | 否 | 最少一项 | 每一项都是字符串 |

Agent 对象还开启了 `additionalProperties: false`，因此传入 `avatarGlyph`、`accentHex`、`iconUrl` 等用于 UI 注册请求的属性会在此处报错。这些字段属于注册请求载荷，不属于清单 schema。

典型 JSON Schema 错误通常表现为：

- `agent.id` 不匹配 `^[a-z0-9][a-z0-9._-]{1,63}$`。
- `agent.displayName`、`agent.kind` 或 `agent.version` 为空字符串。
- 列表长度超过最大长度。
- `agent` 中出现了未在清单 schema 中声明的属性。

注意 `id` 的正则最多匹配 64 个字符，而接入指南中的文本又把合法长度写为 2–64。当两个位置不一致时，应以清单 schema 的精确规则为准。

**章节来源**
- [connector-manifest.schema.json:14-42](file://docs/connector-manifest.schema.json#L14-L42)
- [AGENT_CONNECTOR_GUIDE.md:65-90](file://docs/AGENT_CONNECTOR_GUIDE.md#L65-L90)

#### capabilities

| 子字段 | 类型 | 必填 | 默认值 |
|---|---:|---:|---:|
| `canLead` | 布尔 | 否 | `true` |
| `canCode` | 布尔 | 否 | `true` |
| `canReview` | 布尔 | 否 | `true` |
| `canUseTools` | 布尔 | 否 | `true` |
| `supportsStreaming` | 布尔 | 否 | `true` |
| `supportsApproval` | 布尔 | 否 | `true` |

所有布尔能力共享同一组默认值。只声明部分能力不会导致校验失败。不过，清单本身禁止添加未列出的能力键名，因此不要随意写入自定义能力字段。

JSON Schema 的 `default` 通常是生成工具提示或补全时使用；真正使默认值生效的是下游模型构造代码。若框架只读取 manifest 但不应用 default，那么缺失能力字段仍可能以空值进入内存模型。编写连接器时应显式提供全部六项，避免隐藏的实现差异。

**章节来源**
- [connector-manifest.schema.json:43-53](file://docs/connector-manifest.schema.json#L43-L53)
- [AgentModels.cs:18-25](file://src/AgentDock.Core/AgentModels.cs#L18-L25)

#### callback

| 子字段 | 类型 | 必填 | 取值范围 | 默认值 |
|---|---|---:|---|---:|
| `url` | 字符串 | 是 | 最少 1 字符 | — |
| `heartbeatSeconds` | 整数 | 否 | 5–300 | `30` |
| `executionTimeoutSeconds` | 整数 | 否 | 30–86400 | `1800` |

`callback.url` 不是简单非空字符串；即使通过了 JSON Schema，仍必须由服务端或服务端注册策略判定是否为合法的本地 HTTP 回调地址。清单 schema 只做最外层保护。

当注册请求被服务端的 `AgentRegistrationPolicy.Validate` 处理时，还会对心跳间隔和执行超时的领域规则进行校验。典型错误信息可能包括：

- 心跳间隔小于 `5` 秒或大于 `300` 秒。
- 执行超时小于 `30` 秒或大于 `86400` 秒。
- `callbackUrl` 不是合法的本地回调地址。

`RemoteAgentAdapter` 会把 `executionTimeoutSeconds` 转换为执行截止时间，随后通过 hub 轮询任务完成结果。如果 Agent 回调始终不回报完成事件，适配器会在超时后改用历史 launch 规格执行一次性任务，前提是已经保存了 launch 规格。

```mermaid
flowchart TD
    Register["提交注册或心跳载荷"] --> PolicyValidate{"AgentRegistrationPolicy 校验"}
    PolicyValidate -->|心跳非法| PolicyError["报告心跳周期不合法"]
    PolicyValidate -->|执行超时非法| TimeoutError["报告执行超时不合法"]
    PolicyValidate -->|回调地址非法| CallbackError["报告回调地址不符合本地安全规则"]
    PolicyValidate -->|通过| Runtime["进入内存注册表并创建适配器"]
    Runtime --> AdapterTimeout["RemoteAgentAdapter 将秒数转为执行超时"]
    AdapterTimeout --> End(["进入调度生命周期"])
    PolicyError --> End
    TimeoutError --> End
    CallbackError --> End
```

**图表来源**
- [connector-manifest.schema.json:54-63](file://docs/connector-manifest.schema.json#L54-L63)
- [AgentRegistry.cs:113-142](file://src/AgentDock.Service/AgentRegistry.cs#L113-L142)
- [RemoteAgentAdapter.cs:28-48](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L28-L48)
- [RemoteAgentAdapter.cs:80-118](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L80-L118)

**章节来源**
- [connector-manifest.schema.json:54-63](file://docs/connector-manifest.schema.json#L54-L63)
- [AgentRegistry.cs:113-142](file://src/AgentDock.Service/AgentRegistry.cs#L113-L142)
- [RemoteAgentAdapter.cs:80-118](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L80-L118)

#### launch

| 子字段 | 类型 | 必填 | 额外约束 | 默认值 |
|---|---|---:|---|---|
| `command` | 字符串 | 是 | 最少 1 字符 | — |
| `args` | 字符串数组 | 否 | 每项至少 1 字符，最多 128 项 | — |
| `workingDirectory` | 字符串 | 否 | — | — |
| `mode` | 枚举 | 否 | 目前仅接受 `stdin-json` | `stdin-json` |

`launch` 表示一次无会话进程启动规格。它不保证工作目录一定存在，也不保证当前用户拥有执行权限；实际可用性由 `RemoteAgentAdapter` 和底层启动运行器负责。

关键风险点：

- 只有 `command` 是 schema 必填字段。
- `args` 不能包含空字符串数组成员。
- `args` 数量超过 128 时会直接报告数组超界错误。
- `mode` 目前是受控枚举。
- 工作目录不在 `command` 内部解析，因此必须单独声明 `workingDirectory`。

当远程回调不可达或超时，并且已保存 launch 规格时，`RemoteAgentAdapter` 会退回 `AgentLaunchRunner`，使用已持久化的 launch 规格执行一次性任务。若既没有回调，也没有 launch 规格，执行流程会直接失败。

```mermaid
sequenceDiagram
    participant Adapter as "RemoteAgentAdapter"
    participant Runtime as "AgentLaunchRunner"
    participant Process as "命令行进程"

    Adapter->>Adapter: 尝试发送回调请求
    Adapter->>Process: 回调请求不可用
    Adapter->>Adapter: 检查是否已有 LaunchSpec
    alt 已有 LaunchSpec
        Adapter->>Runtime: 传入 RemoteTaskPayload 和执行超时
        Runtime->>Process: 启动 command 并注入 workingDirectory
        Process-->>Runtime: stdin-json 事件流
        Runtime-->>Adapter: Started、Progress、Completed 或 Failed
    else 没有 LaunchSpec
        Adapter-->>Adapter: 报告离线且无法执行
    end
```

**图表来源**
- [connector-manifest.schema.json:64-76](file://docs/connector-manifest.schema.json#L64-L76)
- [RemoteAgentAdapter.cs:80-147](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L80-L147)

**章节来源**
- [connector-manifest.schema.json:64-76](file://docs/connector-manifest.schema.json#L64-L76)
- [RemoteAgentAdapter.cs:80-147](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L80-L147)

#### execution

| 子字段 | 类型 | 必填 | 取值范围 | 默认值 |
|---|---|---:|---|---:|
| `mode` | 枚举 | 否 | `remote-callback`、`mcp-client`、`cli`、`sdk`、`ui-automation` | — |
| `completion` | 枚举 | 否 | `explicit-callback`、`explicit-mcp`、`cli-event` | — |
| `allowNoChanges` | 布尔 | 否 | `false` | `false` |

`execution.mode` 与连接器的通信方式相关，但清单 schema 并未强制每个 `connection.type` 都必须匹配对应的 `execution.mode`。这个对齐关系应由具体连接实现负责。

`completion` 表示任务完成通知的来源策略。例如 MCP 场景通常由协议层汇报完成，而命令行离线 worker 则由事件输出驱动。

`allowNoChanges` 会影响任务载荷中的变更容忍策略，并在完成后被传回服务器侧执行结果记录。

由于该对象启用了 `additionalProperties: false`，任何拼写错误的 completion 模式都会变成未知属性错误，而不是静默忽略。

**章节来源**
- [connector-manifest.schema.json:77-85](file://docs/connector-manifest.schema.json#L77-L85)

#### connection

`connection` 使用 `oneOf` 选择以下七种结构之一：

| `type` | 必需属性 | 重要约束 |
|---|---|---|
| `mcp-http` | `endpoint` | 可选择 `auth` |
| `mcp-stdio` | `command` | 可选择 `args`、`env` |
| `http` | `baseUrl` | 可选择 `auth` |
| `websocket` | `endpoint` | 可选择 `auth` |
| `cli` | `command` | 可选择 `args`、`env` |
| `sdk` | `module`、`entrypoint` | — |
| `ui-automation` | `executablePath`、`windowTitle` | 可选择 `stability` |

每种模式的 `additionalProperties` 都是 `false`，因此不能混入属于其他模式的字段。

##### auth

| 属性 | 必填 | 类型 | 默认值 | 取值范围 |
|---|---:|---|---:|---|
| `type` | 是 | 字符串枚举 | — | `token-file`、`token-env`、`bearer-env`、`none` |
| `path` | 否 | 字符串 | — | 供 token-file 等文件型鉴权读取 |
| `envVar` | 否 | 字符串 | — | 供环境变量型鉴权读取 |
| `header` | 否 | 字符串 | `X-AgentDock-Token` | 头名称，不做 HTTP 头白名单校验 |

##### healthCheck

| 属性 | 必填 | 类型 | 默认值 | 取值范围 |
|---|---|---|---:|---|
| `type` | 是 | 字符串枚举 | — | `process`、`http`、`mcp`、`none` |
| `endpoint` | 否 | 字符串 | — | 最少 1 字符 |
| `intervalSeconds` | 否 | 整数 | `30` | 5–3600 |

**章节来源**
- [connector-manifest.schema.json:86-199](file://docs/connector-manifest.schema.json#L86-L199)
- [connector-manifest.schema.json:201-224](file://docs/connector-manifest.schema.json#L201-L224)

#### runtime

| 子字段 | 类型 | 必填 | 作用 |
|---|---|---:|---|
| `executablePath` | 字符串 | 否 | 宿主机程序或运行期可执行路径 |
| `workingDirectory` | 字符串 | 否 | 进程工作目录 |
| `dataDirectory` | 字符串 | 否 | 持久数据目录 |
| `logDirectory` | 字符串 | 否 | 日志目录 |
| `healthCheck` | 对象 | 否 | 通过进程、HTTP 或 MCP 探测健康状态 |

`runtime` 适合声明进程环境与守护过程相关的路径。它不应承载与远程任务派发到目标 Agent 无关的配置。示例文件中使用了环境变量展开形式，如 `%LOCALAPPDATA%`，但是否展开取决于上层装载逻辑，不能假设 schema 自身能安全解释操作系统变量。

**章节来源**
- [connector-manifest.schema.json:181-193](file://docs/connector-manifest.schema.json#L181-L193)
- [agentdock.connector.json:31-42](file://docs/examples/agentdock.connector.json#L31-L42)

#### registration

| 子字段 | 类型 | 必填 | 默认值 |
|---|---|---:|---:|
| `autoRegister` | 布尔 | 否 | `true` |
| `manifestPath` | 字符串 | 否 | — |

`registration` 是面向托管连接器自发现与自动注册的扩展空间，不应由普通静态 manifest 阅读器当作运行时指令使用。只有具备相应安装生命周期管理能力的宿主才应消费该字段。

**章节来源**
- [connector-manifest.schema.json:194-199](file://docs/connector-manifest.schema.json#L194-L199)

#### metadata

| 项目 | 含义 |
|---|---|
| 类型 | 对象 |
| 必填 | 否 |
| 额外属性 | 允许任意子键 |
| 框架消费方式 | 不应硬编码 |

`metadata` 是当前 schema 中唯一明确允许携带任意属性的区域。它的语义由发行方定义，不应假定框架将来会解析其中的某个键。

示例文件把 `transport` 和 `stability` 放入 `metadata`，这是合理做法：它们既不是当前 JSON Schema 顶层关键字，也不是核心 Agent 语义。如果将来需要把这些语义纳入校验，应该先评估是否需要新的 `schemaVersion`，而不是直接开始硬编码消费 `metadata`。

**章节来源**
- [connector-manifest.schema.json:200-202](file://docs/connector-manifest.schema.json#L200-L202)
- [agentdock.connector.json:47-52](file://docs/examples/agentdock.connector.json#L47-L52)

### 可扩展字段语义

清单的整体设计是严格前向隔离的。除 `metadata` 外，顶层、`agent`、`capabilities`、`callback`、`launch`、`execution`、`connection`、`runtime`、`registration` 都关闭了额外属性。这意味着：

1. 框架可以依赖已知字段进行安全校验。
2. 发布者不能在顶层自由加入新键。
3. 新的正式字段必须修改 schema。
4. 临时实验信息应尽量放在 `metadata`，并由发布者和消费者共同约定。
5. `metadata` 的扩展不是向后兼容契约，而是附加数据空间。

以下字段尤其需要注意扩展边界：

| 字段 | 当前语义 | 扩展建议 |
|---|---|---|
| `capabilities` | 有限布尔集合 | 新增能力应写入 schema，而非 `metadata.capabilities` |
| `callback` | 任务派发地址与超时 | 不应放入任意私有地址族 |
| `launch.command` | 单次进程入口 | 工作目录、认证、重试等应拆分为规范字段 |
| `timeout` | 清单 schema 中没有该顶层键 | 应使用 `callback.executionTimeoutSeconds` 或注册请求中的 `executionTimeoutSeconds` |
| `worktree` | 清单 schema 中没有该顶层键 | 任务上下文中的 Git worktree 由 Orchestrator 注入，不应由 manifest 锁定仓库 |
| `branchName` | 清单 schema 中没有该顶层键 | 属于任务上下文中的分支选择，不应固化到连接器清单 |
| `completionMode` | 清单 schema 中没有该顶层键 | 应映射到 `execution.completion` |
| `execution.shell` | 清单 schema 中没有该字段 | 如需 Shell 层封装，必须新增 schema 字段 |
| `runtime.env` | 清单 schema 中没有该字段 | env 存在于 `connection.mcp-stdio` 和 `connection.cli`，而不是 `runtime` |
| `registration.callbackUrl` | 注册请求键 | 不是清单字段 |
| `metadata` | 扩展区 | 可以放任何暂不被框架消费的附加数据 |

**章节来源**
- [connector-manifest.schema.json:1-202](file://docs/connector-manifest.schema.json#L1-L202)

### 最小可用 Manifest 样本

清单所需的最少结构必须包含四个顶层键：`schemaVersion`、`agent`、`capabilities`、`connection`。示例中的完整文件展示了 `callback`、`execution`、`runtime`、`registration`、`metadata` 的组合写法，但这些字段并非 JSON Schema 层面的必填项。

下表总结了“最小清单”与“示例清单”的差异：

| 字段 | 最小清单建议 | 示例文件是否提供 |
|---|---|---|
| `schemaVersion` | `1` | 是 |
| `agent` | 提供 `id`、`displayName`、`kind`、`version` | 是 |
| `capabilities` | 至少保留六项布尔能力 | 是 |
| `connection` | 任一 `oneOf` 类型，例如 `mcp-http` | 是 |
| `callback` | 仅在需要远端派发时提供 | 是 |
| `execution` | 仅在需要明确完成策略时提供 | 是 |
| `runtime` | 仅在需要声明宿主机运行环境时提供 | 是 |
| `registration` | 仅在托管连接器自动注册场景使用 | 是 |
| `metadata` | 可选附加空间 | 是 |

**章节来源**
- [connector-manifest.schema.json:1-9](file://docs/connector-manifest.schema.json#L1-L9)
- [agentdock.connector.json:1-55](file://docs/examples/agentdock.connector.json#L1-L55)

### 离线启动样本

`docs/examples/offline-launch.json` 并不是完整的连接器清单。它是一个偏任务侧的启动载荷，缺少 `schemaVersion` 和 `connection`。因此，如果把该文件当成清单交给当前 schema 校验，会立即失败。

| 特性 | 清单版本 | 离线启动载荷 |
|---|---|---|
| `schemaVersion` | 要求 `1` | 未提供 |
| `agent` | 只要求四项标识字段 | 提供较多 UI 字段，其中部分是清单 schema 不允许的 |
| `capabilities` | 位于清单的顶层 `capabilities` | 嵌套在 `agent.capabilities` |
| `callback` | 顶层对象，内含 URL 和超时 | 使用扁平的 `heartbeatSeconds`、`executionTimeoutSeconds` |
| `launch` | 顶层对象 | 顶层对象，语法接近 |
| `connection` | 必填 | 未提供 |

接入指南也指出，支持一次性执行的 Agent 可以只保存离线启动规格，而不提供 `callbackUrl`。但这个结论针对的是服务端注册请求对象，而不是清单 schema。清单仍然必须具备 `connection`。

因此，离线 launcher 的真实使用方式是：

1. 连接器通过清单完成注册。
2. `AgentRegistry.RegisterAsync` 或恢复逻辑把 launch 规格写入持久化结构。
3. `RemoteAgentAdapter` 在回调不可用且有历史 launch 规格时执行离线任务。
4. 编辑器或自动化脚本加载的文件只是启动参数快照，不是独立清单。

**章节来源**
- [offline-launch.json:1-25](file://docs/examples/offline-launch.json#L1-L25)
- [AGENT_CONNECTOR_GUIDE.md:114-165](file://docs/AGENT_CONNECTOR_GUIDE.md#L114-L165)
- [RemoteAgentAdapter.cs:80-147](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L80-L147)

### MCP 配置样本

`docs/examples/mcp-config.json` 是外部 MCP 客户端的配置，不是连接器清单。它描述如何连接到 MCP 服务器，不包含 `schemaVersion`、`agent`、`capabilities` 或清单中的 `connection` 结构。

对比清单的 `connection`：

| 维度 | 清单 | MCP 客户端配置 |
|---|---|---|
| 作用 | 声明本连接器如何被 AgentDock 调度或连接 | 声明本机 MCP 工具如何连接远程 MCP Server |
| 顶层结构 | `connection.type`、`endpoint` 等 | `mcpServers` 名称空间 |
| 鉴权 | 清单内部 `auth.type` 和可选头 | 配置中的 `headers` |
| 身份 | 清单声明 Agent 的 `id`、`displayName`、`capabilities` | 不声明 Agent |
| 生命周期 | 与注册表、心跳、退出码绑定 | 只负责工具调用的传输通道 |

不要把 `mcp-config.json` 复制为 `agentdock.connector.json`。两者虽然都可能指向同一个 MCP 地址，但语义层级不同：前者是调度身份和能力声明，后者是客户端传输装配。

**章节来源**
- [mcp-config.json:1-12](file://docs/examples/mcp-config.json#L1-L12)
- [connector-manifest.schema.json:86-131](file://docs/connector-manifest.schema.json#L86-L131)
- [AGENT_CONNECTOR_GUIDE.md:31-60](file://docs/AGENT_CONNECTOR_GUIDE.md#L31-L60)

### 与现有示例文件的差异说明

| 文件 | 定位 | 与清单 schema 的主要差异 |
|---|---|---|
| [agentdock.connector.json](file://docs/examples/agentdock.connector.json) | 完整清单样例 | 可通过 schema 校验 |
| [offline-launch.json](file://docs/examples/offline-launch.json) | 离线任务启动快照 | 缺少 `schemaVersion` 和 `connection`；`capabilities` 位置不对 |
| [mcp-config.json](file://docs/examples/mcp-config.json) | MCP 客户端连接装配 | 完全不同的文档根键 |
| [registration-request.json](file://docs/examples/registration-request.json) | 服务端注册请求载荷 | 包含 `avatarGlyph`、`accentHex`、`iconUrl` 等清单不允许的字段 |

特别注意清单与注册请求的区别：

- `registration-request.json` 不是清单。
- `registration-request.json` 里的 `capabilities` 位于 `agent.capabilities` 下。
- 清单的 `capabilities` 位于顶层。
- `registration-request.json` 的 `callbackUrl`、`heartbeatSeconds`、`executionTimeoutSeconds` 是扁平请求字段。
- 清单用 `callback.url`、`callback.heartbeatSeconds`、`callback.executionTimeoutSeconds` 组织回调。

**章节来源**
- [agentdock.connector.json:1-55](file://docs/examples/agentdock.connector.json#L1-L55)
- [offline-launch.json:1-25](file://docs/examples/offline-launch.json#L1-L25)
- [mcp-config.json:1-12](file://docs/examples/mcp-config.json#L1-L12)
- [registration-request.json:1-21](file://docs/examples/registration-request.json#L1-L21)

### schemaVersion 兼容性判断

`const: 1` 是最严格的版本信号。它意味着：

1. 任何不等于 `1` 的值都会被 JSON Schema 拒绝。
2. 旧版本 connector 可以直接因 `schemaVersion` 不被接受而被早期拒绝。
3. 新版本可以实现显式分支，例如 `schemaVersion == 1` 走当前逻辑，`schemaVersion >= 2` 走新逻辑。
4. 不建议把 `schemaVersion` 当作比较宽松的语义比较值，因为它当前是严格常量。

兼容建议如下：

- 新增非破坏字段时，应保持 `schemaVersion` 不变。
- 新增必填字段时，不应立即升级 `schemaVersion`，除非确认所有既有生产者都能更新。
- 删除或重命名已有字段时，应先发布新 `schemaVersion`，并为旧版本保留兼容层。
- 如果旧 `schemaVersion` 仍有活跃连接器，优先采用静默降级：忽略未知扩展，而不是抛出无法修复的解析异常。
- 永远不要静默地把新必填字段注入旧 manifest，否则会破坏已有部署。

**章节来源**
- [connector-manifest.schema.json:10-13](file://docs/connector-manifest.schema.json#L10-L13)

### 与服务端解析和运行时组件的关系

清单校验、注册和服务端适配之间有三道关键关卡。

第一道是 JSON Schema 校验。它保证 manifest 的形状、必填字段、枚举值和长度符合文档契约。

第二道是注册请求验证。`AgentRegistry.RegisterAsync` 先调用 `AgentRegistrationPolicy.Validate(request)`，再构造 `AgentInfo`、`AgentRegistration` 和适配器。此时会检查：

- Agent ID、displayName、kind、version 等业务字段。
- `callbackUrl` 是否是合法的本地回调地址。
- `heartbeatSeconds` 和 `executionTimeoutSeconds` 是否在领域范围内。
- 是否保存了 launch 规格，从而决定 `CanLaunchOffline`。

第三道是运行时选择。`RemoteAgentAdapter` 在每次执行时根据下列条件决策：

- 有可用的远程回调 URI 且适配器当前在线，则尝试派发任务。
- 回调成功则等待 `executionTimeoutSeconds` 内的明确完成事件。
- 回调超时且存在已保存 launch 规格时，退回到 `AgentLaunchRunner.RunAsync`。
- 回调失败且没有 launch 规格时直接失败。
- 没有回调也没有 launch 规格时报告无法离线执行。

```mermaid
flowchart TD
    Read["读取 connector-manifest.schema.json"] --> Schema{"JSON Schema 校验通过？"}
    Schema -->|否| ReportA["报告字段缺失、枚举错误或类型不符"]
    Schema -->|是| Registry["AgentRegistry.RegisterAsync"]
    Registry --> Policy{"领域策略校验通过？"}
    Policy -->|否| ReportB["报告回调、心跳或执行超时非法"]
    Policy -->|是| Store["写入内存注册表、Hub 和持久化存储"]
    Store --> Adapter["创建 RemoteAgentAdapter"]
    Adapter --> Execute{"执行时是否有可用回调？"}
    Execute -->|是| Callback["派发回调并等待完成"]
    Callback --> Success{"明确完成或超时？"}
    Success -->|明确完成| Done["结束"]
    Success -->|超时且存在 LaunchSpec| Offline["使用历史 LaunchSpec 执行"]
    Success -->|超时且无 LaunchSpec| FailA["报告回调不可用且无法离线"]
    Execute -->|否| HasLaunch{"是否存在 LaunchSpec？"}
    HasLaunch -->|是| Offline
    HasLaunch -->|否| FailB["报告无法离线执行"]
```

**图表来源**
- [AgentRegistry.cs:113-142](file://src/AgentDock.Service/AgentRegistry.cs#L113-L142)
- [AgentModels.cs:34-52](file://src/AgentDock.Core/AgentModels.cs#L34-L52)
- [RemoteAgentAdapter.cs:80-147](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L80-L147)

#### 字段到运行时对象的映射

| 清单字段 | 主要运行时影响 |
|---|---|
| `schemaVersion` | 版本契约；当前仅匹配 `1` |
| `agent` | 成为 `AgentInfo.Id`、`DisplayName`、`Kind`、`Capabilities` |
| `capabilities` | 影响 UI 能力和编排策略判断 |
| `callback.url` | 构造远程任务回调 URI |
| `callback.heartbeatSeconds` | 心跳与过期计算的基础单位 |
| `callback.executionTimeoutSeconds` | 转成 `ExecutionTimeoutSeconds` 并作为适配器执行截止期 |
| `connection` | 决定连接器使用哪种传输方式 |
| `launch.command` | 离线模式下进程命令入口 |
| `launch.workingDirectory` | 传给命令行启动环境的工作目录 |
| `metadata` | 保持扩展空间，不应参与核心控制流 |

**章节来源**
- [AgentRegistry.cs:113-142](file://src/AgentDock.Service/AgentRegistry.cs#L113-L142)
- [AgentModels.cs:34-52](file://src/AgentDock.Core/AgentModels.cs#L34-L52)
- [RemoteAgentAdapter.cs:80-147](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L80-L147)

### 调试清单

#### 字段拼写错误

清单开启了顶层和多个子对象的 `additionalProperties: false`，因此 `capabilties`、`executioin`、`workdirectory` 等错别字通常会立刻报出“意外属性”错误。

排查顺序：

1. 先用 JSON Schema 编辑器或离线验证器检查拼写。
2. 再核对 `agent`、`capabilities`、`callback`、`launch`、`connection` 的精确字段名。
3. 检查 `metadata` 中的自定义键是否与预期实现一致。
4. 不要把 `registration-request.json` 的扁平字段误复制到清单中。

#### 枚举非法值

常见的枚举错误来源：

- `schemaVersion` 写成 `"1"`。
- `connection.type` 写成 `streamable-http` 或其他名字。
- `execution.mode`、`execution.completion`、`auth.type`、`healthCheck.type`、`ui-automation.stability` 填入未列出值。

JSON Schema 会直接拒绝非法枚举。这类错误比运行时 HTTP 失败更容易定位，应优先消除。

#### callback 地址无法到达

症状可能是心跳丢失、任务派发失败，或出现超时后的离线回退消息。

排查顺序：

1. 检查 `callback.url` 是否包含合法协议、主机和端口。
2. 确认本机监听端口未被防火墙拦截。
3. 用 `curl` 或 HTTP 客户端测试 POST 是否返回成功状态码。
4. 确认服务端校验认为它是合法回调地址。
5. 如果注册请求来自手动 POST，检查是否使用 `callbackUrl`，而不是清单的 `callback.url`。
6. 检查心跳间隔是否小于 `5` 秒或大于 `300` 秒。
7. 检查执行超时是否小于 `30` 秒或大于 `86400` 秒。

#### schemaVersion 未被支持

当前实现是一个严格常量。如果未来服务端增加对 `2` 的支持，必须先维护显式版本分支；否则不应假装所有整数值都可比较。

调试要点：

- 确认 manifest 中的值是数字 `1`，而不是字符串。
- 不要在生产系统上静默降级未知版本号而不记录日志。
- 如果旧连接器不再维护，应在部署侧提前切换 `schemaVersion`，而不是在服务端隐式重写清单。

#### launch.command 缺少工作目录环境

离线执行失败的一个常见原因是命令依赖相对路径。`launch.workingDirectory` 不会被 JSON Schema 自动补全，也不会被假定为命令所在目录。

建议流程：

1. 检查 `launch.command` 是否存在且非空。
2. 检查 `launch.args` 中每项是否至少 1 字符。
3. 检查 `args` 是否超过 128 项。
4. 明确设置 `launch.workingDirectory`。
5. 确认当前用户对该目录具有读或执行权限。
6. 观察 `RemoteAgentAdapter` 是否正确从持久化 `Launch` 中恢复 launch 规格。
7. 如果远程回调可达但仍超时，确认目标连接器确实打印了标准完成事件。

**章节来源**
- [connector-manifest.schema.json:1-202](file://docs/connector-manifest.schema.json#L1-L202)
- [RemoteAgentAdapter.cs:80-147](file://src/AgentDock.Core/RemoteAgentAdapter.cs#L80-L147)
- [AgentRegistry.cs:113-142](file://src/AgentDock.Service/AgentRegistry.cs#L113-L142)

### 演进建议

未来若要增强清单，建议遵循以下顺序：

1. **补充文档**。先写出人类可读的字段语义，再修改 schema。
2. **新增可选字段**。只在打开 `additionalProperties` 的扩展空间中新增正式字段。
3. **增加必填字段前先评估影响**。
4. **升级到新的 `schemaVersion`**。如果变更破坏既有 manifest 的结构，不应静默接受旧值。
5. **在 AgentRegistry 和 RemoteAgentAdapter 中分别记录版本分支**。
6. **在示例中增加对应的新 manifest**。
7. **为缺失必填字段和类型不符生成清晰的错误提示**，避免返回“解析失败”这种模糊信息。
8. **保持 `metadata` 作为纯附加空间**。不要在核心控制流里硬编码读取未知元数据。

当前最重要的实践原则是：**清单只做最小必要约束，把不可靠的未来扩展放入 `metadata`，把稳定契约放到 schema 和正式领域模型中。**

**章节来源**
- [connector-manifest.schema.json:200-202](file://docs/connector-manifest.schema.json#L200-L202)
- [AgentRegistry.cs:113-142](file://src/AgentDock.Service/AgentRegistry.cs#L113-L142)