# Agent 注册、心跳与邮箱系统

<cite>
**本文引用的文件**
- [AgentRegistry.cs](file://src/AgentDock.Service/AgentRegistry.cs)
- [EventStore.cs](file://src/AgentDock.Service/EventStore.cs)
- [MailStore.cs](file://src/AgentDock.Service/MailStore.cs)
- [AgentRegistration.cs](file://src/AgentDock.Core/AgentRegistration.cs)
- [AgentHub.cs](file://src/AgentDock.Core/AgentHub.cs)
- [AgentOrchestrator.cs](file://src/AgentDock.Core/AgentOrchestrator.cs)
- [registration-request.json](file://docs/examples/registration-request.json)
- [MailStoreTests.cs](file://tests/AgentDock.Tests/MailStoreTests.cs)
- [RegistrationTests.cs](file://tests/AgentDock.Tests/RegistrationTests.cs)
</cite>

## 目录

1. 引言
2. 项目结构
3. 核心组件
4. 架构总览
5. 详细组件分析
6. 依赖关系分析
7. 性能考虑
8. 故障排查
9. 结论
10. 附录

## 引言

本文说明 AgentDock 服务中 Agent 生命周期和邮件子系统的全流程。重点包括：

- Agent 注册、续行心跳、离线 Detach、注销、初始化恢复的行为差异。
- 连续约三个心跳周期未收到心跳后，过期清理如何标记离线。
- `lastMountAt`、`canLead`、`iconUrl`、`capabilities`、`callbackUrl`、`launch` 等元数据的保存规则。
- SQLite `agent_registrations` 写入流程、线程安全写锁以及服务重启后的可见状态。
- 裸仓库邮箱的 `mail/<agentId>`、游标、读取、追加、确认和阻塞等待语义。
- 典型调用流程和常见问题的处理方法。

这些内容面向希望理解 AgentDock 注册表、心跳机制、SQLite 持久化以及邮件传输机制的工程师和集成方。

## 项目结构

注册和邮箱相关代码主要分布在服务层、核心模型层及测试用例中：

- 服务层负责注册表调度、SQLite 持久化和 git 邮箱操作。
- 核心层提供 Agent 元数据、注册请求、消息总线和工作区编排契约。
- 测试用例覆盖注册恢复、邮箱排序、确认游标隔离等关键路径。

```mermaid
graph TB
    Client["客户端或连接器"] --> Registry["AgentRegistry<br/>内存注册表"]
    Registry --> Orchestrator["AgentOrchestrator<br/>适配器与任务编排"]
    Registry --> Hub["AgentHub<br/>内存视图、状态与事件"]
    Registry --> Store["EventStore<br/>SQLite agent_registrations"]
    Service["HTTP 控制器"] --> Registry
    Service --> MailStore["MailStore<br/>git 邮箱"]
    MailStore --> Hub
    MailStore --> Git["git 裸仓库<br/>refs/heads/mail/*"]
```

[本图为概念性结构示意，不直接映射到单一实现细节，因此不附加图表来源]

## 核心组件

### Agent 注册表

`AgentRegistry` 是服务端 Agent 生命周期的协调者：

| 方法 | 主要职责 | 对内存的影响 | 对外部视图的影响 | 对磁盘的影响 |
|---|---|---|---|---|
| `InitializeAsync` | 启动时恢复 SQLite 中的历史挂载记录，所有记录以不可用状态进入运行时。 | 构建注册条目和 Adapter 并放入字典。 | 将每个 Agent 注册为离线。 | 只读恢复。 |
| `RegisterAsync` | 校验请求后建立在线 Agent，设置首次心跳时间和离线启动标志。 | 插入或替换条目。 | 注册 Adapter 并把 Agent 置为可用。 | 保存完整注册记录。 |
| `HeartbeatAsync` | 更新最后心跳、最后挂载时间，并刷新可用状态。 | 替换包含最新时间戳的注册对象。 | 刷新 Adapter 可用性、Hub 状态。 | 覆盖同 Agent 的持久行。 |
| `RefreshAvailabilityAsync` | 通过调用各 Adapter 的实际探测接口，同步最终可用性到 Hub。 | 不改注册对象。 | 按 Adapter 探测结果刷新 Hub 视图。 | 不写入磁盘。 |
| `DetachAsync` | 把 Agent 标记为离线，保留 Adapter、注册记录和邮件历史。 | 把可用字段改为假。 | 刷新 Adapter 可用性和 Hub 状态为离线。 | 保存离线快照。 |
| `UnregisterAsync` | 完全移除 Agent。 | 从内存字典删除。 | 注销 Adapter、删除 Hub 视图。 | 删除 SQLite 行。 |
| `ExpireStaleAgentsAsync` | 扫描长时间无心跳的在线 Agent 并置为离线。 | 改写可用字段。 | 通知 Hub 变为离线。 | 保存离线快照。 |

`InitializeAsync` 使用双重检查锁定保证多异步入口不会重复加载注册数据；它会把每个恢复的 Agent 初始化为不可用状态，直到后续心跳或任务唤醒重新上线。

### 注册与心跳策略

注册前由 `AgentRegistrationPolicy.Validate` 完成参数校验。请求校验后，`RegisterAsync` 会设置：

- `IsAvailable = true`
- `CanLaunchOffline = request.Launch is not null`
- `LastSeenAt` 为当前 UTC 时间
- 心跳时间来自 `request.HeartbeatSeconds`
- 回调地址来自 `request.CallbackUrl`
- 启动规格来自 `request.Launch`

`AgentRegistrationRequest` 默认心跳周期为 30 秒，执行超时默认为 1800 秒；`registration-request.json` 示例还演示了 `iconUrl`、`capabilities.canLead`、`callbackUrl` 等字段的含义。

### SQLite 持久化

`EventStore.SaveAgentRegistrationAsync` 使用 SQL 主键冲突时的 `ON CONFLICT(agent_id)` 更新模式。这意味着同一 Agent ID 的二次注册、心跳和离线都会覆盖已有行，而不会创建重复行。

需要特别注意的是，该实现并未在数据库层做重试失败处理；若 SQLite 连接或命令抛出异常，上层调用会继续向上抛错。调用方应自行决定重入还是放弃，避免静默忽略导致“内存显示在线但磁盘已损坏”的状态不一致。

### 邮箱子系统

`MailStore` 把每个 Agent 的收件箱放在 `mail.git` 裸仓库的一个分支上：

- 收件箱分支：`refs/heads/mail/<agentId>`
- 每封邮件一个提交
- 邮件文件路径：`messages/<mailId>.json`
- 已读游标：`refs/heads/mail-cursor/<agentId>`
- 读写由静态信号量串行化，服务是唯一写者

`SendAsync` 会创建信封 blob、构建索引、生成 tree、创建提交并更新收件人分支，然后广播 `mail.received` 事件。`ListAsync` 会区分是否包含已读消息；`AckAsync` 只能推进到该邮箱分支上的祖先提交；`WaitForMailAsync` 先查未读，再等待事件或超时。

**本节来源**
- [AgentRegistry.cs:1-221](file://src/AgentDock.Service/AgentRegistry.cs#L1-L221)
- [AgentRegistration.cs:1-126](file://src/AgentDock.Core/AgentRegistration.cs#L1-L126)
- [EventStore.cs:1-234](file://src/AgentDock.Service/EventStore.cs#L1-L234)
- [MailStore.cs:1-369](file://src/AgentDock.Service/MailStore.cs#L1-L369)
- [registration-request.json:1-21](file://docs/examples/registration-request.json#L1-L21)
- [RegistrationTests.cs:1-94](file://tests/AgentDock.Tests/RegistrationTests.cs#L1-L94)
- [MailStoreTests.cs:1-102](file://tests/AgentDock.Tests/MailStoreTests.cs#L1-L102)

## 架构总览

下图展示注册、心跳、离线、注销和邮箱的事件流。

```mermaid
sequenceDiagram
    participant Client as "客户端"
    participant Controller as "服务控制器"
    participant Registry as "AgentRegistry"
    participant Orchestrator as "AgentOrchestrator"
    participant Hub as "AgentHub"
    participant Store as "EventStore"
    participant MailStore as "MailStore"
    participant Git as "git 裸仓库"

    Client->>Controller: "POST 注册"
    Controller->>Registry: "RegisterAsync"
    Registry->>Orchestrator: "RegisterAdapter"
    Registry->>Hub: "RegisterAgent 可用"
    Registry->>Store: "SaveAgentRegistrationAsync"
    Store-->>Registry: "完成"
    Registry-->>Client: "AgentInfo"

    Client->>Controller: "发送心跳"
    Controller->>Registry: "HeartbeatAsync"
    Registry->>Hub: "刷新可用状态"
    Registry->>Store: "覆盖 last_heartbeat"

    Note over Registry,Store: "过期任务扫描 LastHeartbeat 是否超过约三倍心跳周期"

    Client->>Controller: "接收邮件"
    Controller->>MailStore: "WaitForMailAsync"
    MailStore->>Git: "rev-list 未读提交"
    Git-->>MailStore: "提交列表"
    MailStore-->>Controller: "邮件或等待事件"
```

**图表来源**
- [AgentRegistry.cs:35-160](file://src/AgentDock.Service/AgentRegistry.cs#L35-L160)
- [EventStore.cs:32-95](file://src/AgentDock.Service/EventStore.cs#L32-L95)
- [MailStore.cs:70-150](file://src/AgentDock.Service/MailStore.cs#L70-L150)
- [MailStore.cs:205-225](file://src/AgentDock.Service/MailStore.cs#L205-L225)

## 详细组件分析

### Agent 生命周期状态机

Agent 的核心生命周期在内存注册表、Hub 状态、Adapter 和 SQLite 之间保持同步。

```mermaid
stateDiagram-v2
    [*] --> 未注册
    未注册 --> 在线 : "RegisterAsync"
    在线 --> 在线 : "HeartbeatAsync"
    在线 --> 离线 : "心跳超过约三倍 HeartbeatSeconds"
    在线 --> 离线 : "DetachAsync"
    在线 --> 未注册 : "UnregisterAsync"
    离线 --> 在线 : "HeartbeatAsync"
    离线 --> 未注册 : "UnregisterAsync"
```

[本图为概念生命周期图，不直接绑定某一段源码，因此不附加图表来源]

#### RegisterAsync 行为

1. 校验请求。
2. 创建带可用、最近见访时间和启动规格的 `AgentRegistration`。
3. 获取写锁。
4. 写入 `_entries`。
5. 通过 `_orchestrator.RegisterAdapter` 关联适配器。
6. 通过 `_hub.RegisterAgent` 通知前端或下游。
7. 调用 `SaveAgentRegistrationAsync` 写入 SQLite。

如果 `request.Launch` 为空且没有合法回环 `callbackUrl`，注册会在参数校验阶段失败。

#### Upsert 语义

注册表的“Upsert”不是单独 API，而是两种路径叠加产生：

- `RegisterAsync` 在同一个 Agent ID 下再次被调用时，会直接写入内存、Adapter、Hub 并覆盖 SQLite 记录。
- `EventStore.SaveAgentRegistrationAsync` 使用 `ON CONFLICT(agent_id) DO UPDATE`，使心跳、离线和重新在线也表现为原子更新。

因此，“Upsert”的正确理解是：**内存由 Agent ID 作为唯一键，SQLite 由 `agent_id` 主键保护**。

#### RefreshAvailabilityAsync 行为差异

`RefreshAvailabilityAsync` 只是读取各个 Adapter 的可达性，然后把结果推给 `AgentHub`。它：

- 不会修改 Agent 注册记录的 `LastHeartbeat`。
- 不会写 SQLite。
- 不能替代心跳；心跳才是声明 Agent 仍然活跃的主要机制。

#### SetAvailability 行为差异

`SetAvailability` 同时改变 Hub 中的可用标志和 Agent 状态；`DetachAsync` 则在此基础上进一步更新注册对象并落盘。换句话说：

- `Hub.SetAvailability` 更偏向即时进程内状态同步。
- `AgentRegistry.DetachAsync` 是跨内存、Hub、Adapter 和 SQLite 的一致性操作。

#### UnregisterAsync 与 DetachAsync 的差异

| 维度 | DetachAsync | UnregisterAsync |
|---|---|---|
| 内存记录 | 保留 Agent 条目 | 从并发字典删除 |
| Adapter | 保留并切换不可用 | 调用 orchestrator 注销 |
| Hub 视图 | 改为离线 | 移除 Agent |
| SQLite | 保存离线快照 | 删除行 |
| 历史邮件 | 不受影响 | 邮箱数据仍可能保留 |
| 重新上线 | 可以通过心跳重新激活 | 必须重新注册 |

测试明确验证：重新初始化后，上次离线的 Agent 会显示为离线，心跳才会变为在线，注销后会清空 Hub 和持久记录。

#### InitializeAsync 启动恢复

`InitializeAsync` 的关键点是：

- 幂等：已有 `_initialized` 标志会直接返回。
- 互斥：在写锁内再次判断初始化标志。
- 离线恢复：恢复的所有 Agent 都以 `isAvailable: false` 进入运行时。
- 适配器恢复：把每个注册的 Agent 创建为 Adapter 并交给 Orchestrator。
- 视图恢复：Hub 同样只看到离线 Agent。
- 日志提示：输出恢复数量和具有离线启动规格的 Agent 数量。

**本节来源**
- [AgentRegistry.cs:35-190](file://src/AgentDock.Service/AgentRegistry.cs#L35-L190)
- [EventStore.cs:32-125](file://src/AgentDock.Service/EventStore.cs#L32-L125)
- [AgentHub.cs:62-140](file://src/AgentDock.Core/AgentHub.cs#L62-L140)
- [RegistrationTests.cs:15-65](file://tests/AgentDock.Tests/RegistrationTests.cs#L15-L65)

### 过期清理机制

`ExpireStaleAgentsAsync` 的行为要点如下：

1. 等待全局写锁。
2. 遍历内存中的所有注册条目。
3. 跳过已经是离线的 Agent。
4. 计算容忍窗口：心跳秒数至少取 30 秒，再乘以 3。
5. 若 `LastHeartbeat` 仍在窗口内，继续下一个 Agent。
6. 否则把 `IsAvailable` 改为假，并更新 Hub 和持久存储。

这意味着，如果一个 Agent 的心跳周期是 30 秒，约 90 秒未收到心跳就会被视为过期。若心跳周期是较短的值，下限会被强制抬升到 30 秒；若心跳周期很大，上限也可能达到数百秒。

```mermaid
flowchart TD
    Start["开始扫描"] --> Lock["等待写锁"]
    Lock --> Iterate{"仍有注册条目？"}
    Iterate -->|否| Release["释放锁"]
    Iterate -->|是| Next["取出一个 Agent"]
    Next --> Available{"当前在线？"}
    Available -->|否| Iterate
    Available -->|是| Deadline["计算 LastHeartbeat + 三倍心跳"]
    Deadline --> Stale{"已过期？"}
    Stale -->|否| Iterate
    Stale -->|是| Offline["标记离线"]
    Offline --> UpdateHub["通知 Hub"]
    UpdateHub --> Persist["保存离线快照"]
    Persist --> Iterate
    Release --> End["结束"]
```

**图表来源**
- [AgentRegistry.cs:163-200](file://src/AgentDock.Service/AgentRegistry.cs#L163-L200)

**本节来源**
- [AgentRegistry.cs:163-210](file://src/AgentDock.Service/AgentRegistry.cs#L163-L210)

### 元数据持久化规则

| 字段 | 数据来源 | 是否持久化 | 说明 |
|---|---|---:|---|
| `id` | 请求 | 是 | 主键，也是内存和 SQLite 的唯一索引。 |
| `displayName`、`kind`、`avatarGlyph`、`accentHex` | 请求 | 间接 | 序列进 `manifest_json`。 |
| `iconUrl` | 请求 | 间接 | 随 `AgentInfo` 一并序列化存储。 |
| `capabilities` | 请求 | 间接 | 随 `AgentInfo` 一并序列化存储。 |
| `canLead` | 请求能力 | 间接 | 由 `AgentCapabilities` 携带，参与任务委派决策。 |
| `callbackUrl` | 请求 | 是 | 单独列，空值写入空字符串。 |
| `heartbeatSeconds` | 请求 | 是 | 默认 30，范围 5–300。 |
| `executionTimeoutSeconds` | 请求 | 是 | 默认 1800，范围 30–86400。 |
| `lastHeartbeat` | 注册或心跳 | 是 | 心跳会刷新它。 |
| `isAvailable` | 注册、心跳、Detached、过期 | 是 | 0 表示离线。 |
| `launch` | 请求 | 条件性 | 为空时存 NULL；非空时序列成 JSON。 |
| `lastMountAt` | 注册或心跳 | 条件性 | 首次注册和每次心跳都可能设置时间戳。 |

`AgentLaunchSpec` 用于离线启动规范，包含命令、参数、工作目录和模式。请求校验要求命令非空、参数不超过 128 项、参数总数不超过 16384 字符、模式目前仅支持 `stdin-json`。

`AgentRegistrationRequest` 的必填约束还包括：Agent ID 必须符合小写字母、数字、点、下划线和连字符的长度范围；显示名、类型、头像标识有长度限制；强调色必须是六位十六进制；图标只能是 HTTP、HTTPS 或 file 绝对地址。

**本节来源**
- [AgentRegistration.cs:3-45](file://src/AgentDock.Core/AgentRegistration.cs#L3-L45)
- [AgentRegistration.cs:47-126](file://src/AgentDock.Core/AgentRegistration.cs#L47-L126)
- [EventStore.cs:32-95](file://src/AgentDock.Service/EventStore.cs#L32-L95)
- [registration-request.json:1-21](file://docs/examples/registration-request.json#L1-L21)

### SQLite agent_registrations 写入流程

`EventStore` 维护以下表和关键字段：

| 表 | 主要用途 |
|---|---|
| `events` | Hub 事件回放日志 |
| `agent_registrations` | Agent 注册、心跳、离线和归档信息 |
| `call_log` | 任务与邮件调用的链路记录 |

`agent_registrations` 的主键是 `agent_id`。保存时使用带参数化的 INSERT，并通过冲突更新覆盖 manifest、回调地址、心跳间隔、执行超时、最后心跳、可用状态、启动规格和最后挂载时间。

线程安全方面需要注意两点：

- 外层业务写入由 `AgentRegistry` 的 `SemaphoreSlim` 串行化。
- `EventStore` 本身在每个方法内部独立打开并关闭连接，但没有在类级别加锁。
- 如果外部绕过 `AgentRegistry` 直接调用 `EventStore`，就可能破坏 Agent 状态一致性。

此外，`SaveAgentRegistrationAsync` 没有显式重试逻辑；若 SQLite 写入失败，异常会向上传播。生产调用方应在事务或重试框架内决定是否重试，并对网络中断、数据库占用和权限问题分别设计恢复策略。

**本节来源**
- [EventStore.cs:32-125](file://src/AgentDock.Service/EventStore.cs#L32-L125)
- [EventStore.cs:126-234](file://src/AgentDock.Service/EventStore.cs#L126-L234)

### 邮箱文件系统布局与调用语义

邮箱使用 git plumbing 操作，而不是托管 git 库的工作树。每封邮件是一个提交，邮件内容是 JSON 信封。

#### 文件与引用规则

- 收件箱分支：`refs/heads/mail/<agentId>`
- 邮箱游标分支：`refs/heads/mail-cursor/<agentId>`
- 邮件文件名：`messages/<mailId>.json`
- 数据路径来自 `AgentDock:DataPath`；裸仓库路径默认落在其父目录下的 `mailbox.git`
- 临时 index 文件位于数据目录的 `tmp` 子目录

#### ReadEntriesAsync 等价查询

仓库中没有 `ReadEntriesAsync` 函数，最接近的等价接口是 `ListAsync`：

1. 解析收件箱分支头。
2. 解析或比较游标分支。
3. 使用 `git rev-list` 获得提交哈希。
4. 按时间正序读取每个提交的信封。
5. 可选返回已读邮件，或只返回游标之后的未读邮件。

#### AppendEntriesAsync 等价写入

写入对应 `SendAsync`：

1. 标准化发件人和收件人 Agent ID。
2. 确保裸仓库存在。
3. 序列化信封并写入 blob。
4. 基于上一封邮件的 tree 构造新 tree。
5. 创建提交，并带上发件作者信息。
6. 更新收件人 `mail/<agentId>` 引用。
7. 广播 `mail.received` 事件。
8. 尝试写入调用链日志，失败不中断投递。

#### AcknowledgeIdsAsync 等价确认

确认对应 `AckAsync`：

1. 检查收件箱是否存在。
2. 把待确认提交校验为该邮箱分支的祖先提交。
3. 把 `mail-cursor/<agentId>` 推到指定提交。
4. 返回新游标和剩余未读数。

`AckAsync` 不允许把游标推到非祖先提交，从而防止越权跳到未来提交。

#### GET /api/mail/wait 的阻塞唤醒语义

仓库中没有名为 `GET /api/mail/wait` 的 URL，但其语义由 `MailStore.WaitForMailAsync` 表达。它的唤醒规则是：

1. 先在 Hub 上登记 `mail.received` 事件等待者。
2. 立即列出未读邮件。
3. 若已有未读邮件，直接返回，不再等待。
4. 若无邮件，则等待事件或超时。
5. 事件到达后再重新列出邮件。

这样可以避免“先发事件、后查收件箱”的竞态窗口中漏掉消息。超时后返回空列表，调用方可以轮询或指数退避。

```mermaid
sequenceDiagram
    participant Caller as "调用方"
    participant Mail as "MailStore"
    participant Hub as "AgentHub"
    participant Git as "git 裸仓库"

    Caller->>Mail: "WaitForMailAsync(timeout)"
    Mail->>Hub: "登记 mail.received 等待者"
    Mail->>Git: "列出未读提交"
    Git-->>Mail: "提交集合"
    alt 存在未读邮件
        Mail-->>Caller: "返回未读邮件"
    else 没有未读邮件
        Mail->>Hub: "等待事件或超时"
        Hub-->>Mail: "事件或取消"
        Mail->>Git: "再次列出邮件"
        Mail-->>Caller: "返回未读邮件或空列表"
    end
```

**图表来源**
- [MailStore.cs:205-225](file://src/AgentDock.Service/MailStore.cs#L205-L225)
- [AgentHub.cs:34-61](file://src/AgentDock.Core/AgentHub.cs#L34-L61)
- [MailStore.cs:70-150](file://src/AgentDock.Service/MailStore.cs#L70-L150)

**本节来源**
- [MailStore.cs:1-369](file://src/AgentDock.Service/MailStore.cs#L1-L369)
- [MailStoreTests.cs:24-102](file://tests/AgentDock.Tests/MailStoreTests.cs#L24-L102)

### 注册、心跳、离线与注销示例

以下示例描述调用顺序和数据变化，而不复制具体代码内容。

#### 首次注册

1. 客户端提交注册请求，包含 Agent ID、显示名、能力、图标、回调地址和心跳间隔。
2. 服务进行参数校验。
3. 注册成功后，Agent 显示为在线。
4. Hub 出现注册事件。
5. SQLite 出现一行记录。

#### 心跳续命

1. 客户端按 `heartbeatSeconds` 周期发送心跳。
2. `LastHeartbeat` 和 `LastMountAt` 更新。
3. 内存、Hub 和 SQLite 状态保持一致。
4. 过期计时器重新开始计算。

#### 主动离线

1. 客户端调用 Detach。
2. Agent 在内存和 Hub 中标记为离线。
3. SQLite 保存 `isAvailable=false`。
4. Adapter 仍保留。
5. 历史邮件和历史 launch 都不删除。

#### 离线后重新上线

1. 服务端重启，`InitializeAsync` 把该 Agent 恢复为离线。
2. 客户端重新发送心跳。
3. Agent 回到在线状态。

#### 归档注销

1. 调用 `UnregisterAsync`。
2. 内存记录消失。
3. Adapter 注销。
4. Hub 视图移除。
5. SQLite 行删除。
6. 邮箱目录仍可能保留历史邮件，因为注销不负责清除邮件分支。

#### 邮件收发

1. 发件方调用 `SendAsync`。
2. 邮件成为收件方的未读提交。
3. 收件方调用 `WaitForMailAsync` 等待或未读查询后立即取得。
4. 收件方调用 `AckAsync` 推进游标。
5. 再次查询时该邮件不再计入未读，除非开启包含已读。

**本节来源**
- [AgentRegistry.cs:35-190](file://src/AgentDock.Service/AgentRegistry.cs#L35-L190)
- [MailStore.cs:70-150](file://src/AgentDock.Service/MailStore.cs#L70-L150)
- [MailStore.cs:205-260](file://src/AgentDock.Service/MailStore.cs#L205-L260)
- [MailStoreTests.cs:24-102](file://tests/AgentDock.Tests/MailStoreTests.cs#L24-L102)
- [RegistrationTests.cs:15-65](file://tests/AgentDock.Tests/RegistrationTests.cs#L15-L65)

## 依赖关系分析

```mermaid
graph LR
    CoreModel["AgentRegistration<br/>AgentInfo<br/>AgentLaunchSpec"] --> Registry["AgentRegistry"]
    Registry --> Orchestrator["AgentOrchestrator"]
    Registry --> Hub["AgentHub"]
    Registry --> Store["EventStore"]
    Store --> Sqlite["SQLite agent_registrations"]
    MailStore["MailStore"] --> Hub
    MailStore --> Git["git 裸仓库"]
    HttpApi["HTTP API"] --> Registry
    HttpApi --> MailStore
```

**图表来源**
- [AgentRegistry.cs:1-34](file://src/AgentDock.Service/AgentRegistry.cs#L1-L34)
- [EventStore.cs:1-31](file://src/AgentDock.Service/EventStore.cs#L1-L31)
- [MailStore.cs:1-69](file://src/AgentDock.Service/MailStore.cs#L1-L69)
- [AgentOrchestrator.cs:1-30](file://src/AgentDock.Core/AgentOrchestrator.cs#L1-L30)
- [AgentHub.cs:1-33](file://src/AgentDock.Core/AgentHub.cs#L1-L33)

### 组件耦合与风险提示

- `AgentRegistry` 同时持有 Adapter 管理器、Hub 和 EventStore，耦合较高但职责集中。
- `MailStore` 依赖 `AgentHub` 广播邮件事件，但不直接修改 Agent 注册状态。
- `EventStore` 不应被绕过注册表直接使用，否则会破坏线程安全前提。
- `RefreshAvailabilityAsync` 只影响 Hub，不能替代心跳落盘。
- `ExpireStaleAgentsAsync` 只标记离线，不删除注册记录。
- `MailStore.AckAsync` 和 `ListAsync` 都受静态信号量保护，适合单写者场景；多进程共享同一 git 仓库时需要外部协调 push。

**本节来源**
- [AgentRegistry.cs:1-221](file://src/AgentDock.Service/AgentRegistry.cs#L1-L221)
- [MailStore.cs:1-369](file://src/AgentDock.Service/MailStore.cs#L1-L369)
- [EventStore.cs:1-234](file://src/AgentDock.Service/EventStore.cs#L1-L234)

## 性能考虑

- 注册、心跳、离线和注销都在 `AgentRegistry` 的写锁内完成。高频心跳会增加 SQLite 写入压力，应根据业务调整 `heartbeatSeconds`。
- SQLite 保存记录每次都打开连接、执行参数化命令并关闭连接，延迟主要来自主从锁和数据库 I/O。
- `ExpireStaleAgentsAsync` 会扫描全部内存 Agent，Agent 数量较多时应周期性调度而非每次请求执行。
- 邮箱读取会对每个提交执行 git plumbing 调用；大批量历史邮件应考虑分页或缩小回读范围。
- `MailStore.SendAsync` 中的调用链日志写入失败只会打警告，不影响邮件投递；这是有意设计，可提升邮件投递容错性。
- Hub 使用通道推送事件和内存消息队列，大规模高吞吐场景下应注意消息积压和旧消息丢弃阈值。

[本节为一般性指导，不直接分析具体源码行，因此不附加来源]

## 故障排查

### Token 缺失

Token 缺失通常发生在 HTTP 授权路径中。排查步骤：

1. 检查服务端配置的 token 文件路径和数据目录。
2. 确认本地安全模块能否找到 token。
3. 查看注册控制器是否正确拦截未认证请求。
4. 若单元测试未配置 token 路径，请模拟 `LocalSecurity` 与 `TestHostEnvironment`。

**本节来源**
- [RegistrationTests.cs:15-65](file://tests/AgentDock.Tests/RegistrationTests.cs#L15-L65)

### 注册冲突

注册冲突有两种情况：

- Agent ID 已存在：`RegisterAsync` 会覆盖内存记录、Hub 视图和 SQLite 行。
- SQLite 主键冲突：`ON CONFLICT(agent_id) DO UPDATE` 会按最新心跳覆盖所有列。

建议客户端优先使用统一的 Agent ID 管理策略，避免动态拼接 ID 引发误覆盖。

**本节来源**
- [EventStore.cs:32-95](file://src/AgentDock.Service/EventStore.cs#L32-L95)
- [AgentRegistry.cs:60-120](file://src/AgentDock.Service/AgentRegistry.cs#L60-L120)

### 过期 Agent 长时间不回归

若 Agent 离线后没有心跳，`InitializeAsync` 会只把它恢复为离线状态。恢复后必须重新调用心跳才会变回在线。请检查：

- 心跳循环是否因崩溃或重启停止。
- 过期阈值是否比实际心跳频率小很多。
- 是否有后台任务误调用 `DetachAsync`。

**本节来源**
- [AgentRegistry.cs:35-75](file://src/AgentDock.Service/AgentRegistry.cs#L35-L75)
- [AgentRegistry.cs:163-200](file://src/AgentDock.Service/AgentRegistry.cs#L163-L200)
- [RegistrationTests.cs:40-65](file://tests/AgentDock.Tests/RegistrationTests.cs#L40-L65)

### 邮箱文件损坏

若某个提交的信封无法解析，`ReadMailCommitAsync` 会记录警告并返回空消息，从而跳过该提交。排查要点：

- 检查 `mailbox.git` 是否为裸仓库目录。
- 确认 `refs/heads/mail/<agentId>` 可读。
- 检查 `tmp` 目录是否有残留 git index 文件。
- 对比 `read-tree`、`update-index`、`write-tree`、`commit-tree` 的输出。
- 不要把普通 git 工作区误当作邮箱裸仓库使用。

**本节来源**
- [MailStore.cs:240-275](file://src/AgentDock.Service/MailStore.cs#L240-L275)
- [MailStore.cs:315-369](file://src/AgentDock.Service/MailStore.cs#L315-L369)

### 未关闭 mailbox 导致的资源竞争

`MailStore.SendAsync` 在 finally 中删除临时 index 文件，并使用信号量保证单写者。常见问题包括：

- 手动退出进程时留下临时 index。
- 多个进程同时写入同一裸仓库。
- `AckAsync` 被非祖先提交卡住。
- `WaitForMailAsync` 因令牌泄漏而无法超时。

解决方式：

- 始终通过 `MailStore` 的公开 API 访问邮箱。
- 不手动执行 `push` 修改邮箱分支。
- 为 `WaitForMailAsync` 设置合理超时。
- 在进程退出前确保邮箱分支未被人以外力移动。

**本节来源**
- [MailStore.cs:70-150](file://src/AgentDock.Service/MailStore.cs#L70-L150)
- [MailStore.cs:226-260](file://src/AgentDock.Service/MailStore.cs#L226-L260)

### SQLite 写入失败或服务重启后状态不同

若保存注册记录时抛出异常，内存可能已经更新但数据库未持久化。服务重启后会出现不一致。建议：

- 在更高一层使用重试与事务边界。
- 对死锁、磁盘满、权限错误分类处理。
- 启动后用 `LoadAgentRegistrationsAsync` 重建内存状态。
- 对 `IsAvailable` 为真的长期 Agent，额外核对心跳。

**本节来源**
- [EventStore.cs:32-125](file://src/AgentDock.Service/EventStore.cs#L32-L125)
- [AgentRegistry.cs:35-75](file://src/AgentDock.Service/AgentRegistry.cs#L35-L75)

## 结论

AgentDock 的 Agent 生命周期和邮箱子系统都围绕统一键值一致性与低层操作系统原语构建：

- Agent 注册、心跳、离线和注销由 `AgentRegistry` 统一管理。
- `Upsert` 由内存字典主键和 SQLite 冲突更新共同实现。
- 过期判定基于约三倍心跳周期，下线仅保留历史。
- 注销会同时移除内存、适配器、Hub 视图和 SQLite 记录。
- 邮箱采用裸仓库加分支隔离，游标提供消费进度。
- 阻塞等待通过 Hub 事件和超时双重保障，避免丢失唤醒。
- 可靠性关键在于正确调用、合理超时、心跳持续和数据库异常分层处理。

## 附录

### 推荐调用模板

| 场景 | 推荐调用顺序 |
|---|---|
| 注册并上线 | 注册 → 立即心跳 → 后续周期心跳 |
| 计划退出 | 心跳停止 → Detach → 可选 Unregister |
| 完全归档 | 注销 → 清理任务上下文 → 保留或迁移邮箱仓库 |
| 收信 | 未读查询 → 按需 `WaitForMailAsync` → `AckAsync` → 业务处理 |
| 发信 | 校验收件人 → `SendAsync` → 可选调用链日志 |
| 重启恢复 | `InitializeAsync` → 等待心跳 → 重新上线 |

[本表为流程归纳，不直接分析特定源码行，因此不附加来源]