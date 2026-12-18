# SQLite 事件存储与调用日志

<cite>
**本文档引用的文件**   
- [EventStore.cs](file://src/AgentDock.Service/EventStore.cs)
- [MailStore.cs](file://src/AgentDock.Service/MailStore.cs)
- [AgentRegistry.cs](file://src/AgentDock.Service/AgentRegistry.cs)
- [MailStoreTests.cs](file://tests/AgentDock.Tests/MailStoreTests.cs)
- [WaitAndCallLogTests.cs](file://tests/AgentDock.Tests/WaitAndCallLogTests.cs)
- [RegistrationTests.cs](file://tests/AgentDock.Tests/RegistrationTests.cs)
- [history.md](file://docs/wiki/04-history.md)
- [README.md](file://data/README.md)
</cite>

## 目录
1. [设计目标与范围](#设计目标与范围)
2. [持久化布局](#持久化布局)
3. [数据表设计](#数据表设计)
4. [初始化顺序](#初始化顺序)
5. [EventStore 与记录封装](#eventstore-与记录封装)
6. [AgentRegistry 写锁与安全边界](#agentregistry-写锁与安全边界)
7. [邮件仓库语义](#邮件仓库语义)
8. [写入时序与幂等性](#写入时序与幂等性)
9. [保留策略、截断风险与排查用途](#保留策略截断风险与排查用途)
10. [向后兼容升级路径](#向后兼容升级路径)
11. [常见问题处理](#常见问题处理)
12. [总结](#总结)

## 设计目标与范围

SQLite 层负责三类运行时状态：

| 用途 | 位置 | 所有权模型 |
|---|---|---|
| Agent 注册和心跳状态 | `agent_registrations` | `AgentRegistry` 通过 `EventStore` 串行写入 |
| 进程事件与任务信号 | `events` | `EventStore.SaveAsync` 追加，不限制唯一键 |
| 可回放调用链 | `call_log` | 由上层派生后统一写入，用于审计回放而非诊断流水 |

默认数据库文件位于 `%LOCALAPPDATA%\AgentDock\agentdock.db`；可以通过配置项 `AgentDock:DataPath` 指定完整数据库路径。邮箱仓库不是 SQL 表，而是服务数据目录下的裸 Git 仓库 `mailbox.git`，由 `MailStore` 维护。旧版本二进制会沿用既有文件，因此任何列或仓库结构的变更都必须按向后兼容方式演进。

**本节来源**
- [EventStore.cs:9-20](file://src/AgentDock.Service/EventStore.cs#L9-L20)
- [MailStore.cs:37-59](file://src/AgentDock.Service/MailStore.cs#L37-L59)
- [README.md:1-11](file://data/README.md#L1-L11)

## 持久化布局

```mermaid
flowchart TD
    Data["%LOCALAPPDATA\\AgentDock"] --> Db["agentdock.db"]
    Data --> MailBox["mailbox.git"]
    Data --> Temp["tmp 临时索引目录"]
    Db --> Events["events 表"]
    Db --> Reg["agent_registrations 表"]
    Db --> Log["call_log 表"]
    MailBox --> Head["refs/heads/mail/<agentId>"]
    MailBox --> Cursor["refs/heads/mail-cursor/<agentId>"]
```

该布局的关键约束是：`AgentDock:DataPath` 代表数据库文件路径，而不是纯数据目录。测试代码特意把它指向一个随机根目录下的 `agentdock.db`，让邮件仓库落在隔离子目录中，避免多个测试互相污染同一个 `mailbox.git`。

**图表来源**
- [EventStore.cs:11-20](file://src/AgentDock.Service/EventStore.cs#L11-L20)
- [MailStore.cs:41-55](file://src/AgentDock.Service/MailStore.cs#L41-L55)
- [MailStoreTests.cs:18-31](file://tests/AgentDock.Tests/MailStoreTests.cs#L18-L31)

**本节来源**
- [EventStore.cs:11-20](file://src/AgentDock.Service/EventStore.cs#L11-L20)
- [MailStore.cs:41-55](file://src/AgentDock.Service/MailStore.cs#L41-L55)
- [MailStoreTests.cs:1-31](file://tests/AgentDock.Tests/MailStoreTests.cs#L1-L31)
- [history.md:154-168](file://docs/wiki/04-history.md#L154-L168)

## 数据表设计

### agent_registrations

| 列名 | SQL 类型 | 允许为空 | 唯一性 | 含义 |
|---|---|---:|---:|---|
| `agent_id` | TEXT | 否 | PRIMARY KEY | Agent 标识，作为更新主键 |
| `manifest_json` | TEXT | 否 | — | Agent 元数据的 JSON 快照 |
| `callback_url` | TEXT | 否 | — | 回调地址，空值时写入空字符串 |
| `heartbeat_seconds` | INTEGER | 否 | — | Agent 报告的心跳间隔秒数 |
| `execution_timeout_seconds` | INTEGER | 否 | — | 单次执行超时秒数 |
| `last_heartbeat` | TEXT | 否 | — | ISO 8601 UTC 时间戳 |
| `is_available` | INTEGER | 否 | — | 布尔标志：1 表示可用 |
| `launch_spec_json` | TEXT | 是 | — | 离线启动规格，可为 NULL |
| `last_mount_at` | TEXT | 是 | — | 最近挂载时间，可为 NULL |

该表没有显式外键约束。`agent_id` 是唯一行标识；`SaveAgentRegistrationAsync` 使用 `ON CONFLICT(agent_id)` 实现“存在则全量覆盖”。新增两列通过 `EnsureColumn` 的 PRAGMA 探测再 `ALTER TABLE ADD COLUMN` 完成，因此旧库不会因缺少列而失败。

注意：`is_available` 为 INTEGER，读取时判断非零为真；`payload` 与 `duration_ms` 等其他整数字段也遵循类似模式。

**本节来源**
- [EventStore.cs:83-106](file://src/AgentDock.Service/EventStore.cs#L83-L106)
- [EventStore.cs:108-128](file://src/AgentDock.Service/EventStore.cs#L108-L128)
- [EventStore.cs:205-226](file://src/AgentDock.Service/EventStore.cs#L205-L226)

### events

| 列名 | SQL 类型 | 允许为空 | 唯一性 | 含义 |
|---|---|---:|---|---|
| `id` | TEXT | 否 | PRIMARY KEY | GUID 小写 N 格式主键 |
| `type` | TEXT | 否 | — | Hub 事件类型 |
| `payload` | TEXT | 否 | — | JSON 载荷 |
| `created_at` | TEXT | 否 | — | ISO 8601 UTC 时间戳 |

没有唯一业务索引；只建了 `ix_events_created_at`。当前 `SaveAsync` 每次新建连接并插入一行，也没有事务包装同一批事件。因此它适合轻量事件流，但不保证批量写入原子性。

**本节来源**
- [EventStore.cs:22-39](file://src/AgentDock.Service/EventStore.cs#L22-L39)
- [EventStore.cs:185-195](file://src/AgentDock.Service/EventStore.cs#L185-L195)

### call_log

| 列名 | SQL 类型 | 允许为空 | 唯一性 | 含义 |
|---|---|---:|---|---|
| `id` | TEXT | 否 | PRIMARY KEY | 调用条目标识 |
| `ts` | TEXT | 否 | — | 时间戳，按此倒序查询 |
| `kind` | TEXT | 否 | — | 事件类别，例如 `mail.send` |
| `from_agent` | TEXT | 否 | — | 源 Agent |
| `to_agent` | TEXT | 否 | — | 目标 Agent |
| `ref_id` | TEXT | 是 | — | 引用 ID，如邮件标识 |
| `summary_in` | TEXT | 是 | — | 摘要输入，长度被压缩 |
| `summary_out` | TEXT | 是 | — | 摘要输出，长度被压缩 |
| `duration_ms` | INTEGER | 是 | — | 耗时毫秒 |

查询索引包含 `ix_call_log_ts` 和 `ix_call_log_agent(from_agent, to_agent)`。`AppendCallLogAsync` 不接受重复去重策略，但调用者（邮件发送路径）每次传入新 `Guid`，因此实际重复来自上层调用，而不是写入方法内部幂等。

**本节来源**
- [EventStore.cs:142-160](file://src/AgentDock.Service/EventStore.cs#L142-L160)
- [EventStore.cs:162-204](file://src/AgentDock.Service/EventStore.cs#L162-L204)
- [EventStore.cs:200-207](file://src/AgentDock.Service/EventStore.cs#L200-L207)

## 初始化顺序

```mermaid
sequenceDiagram
    participant Host as "服务宿主"
    participant Store as "EventStore"
    participant Registry as "AgentRegistry"
    participant Hub as "AgentHub"

    Host->>Store: "构造 EventStore"
    Store->>Store: "解析 AgentDock:DataPath"
    Store->>Store: "Initialize()"
    Store->>Store: "CREATE IF NOT EXISTS 三张表"
    Store->>Store: "检测 launch_spec_json 和 last_mount_at"
    Store-->>Host: "连接字符串准备完成"
    Host->>Registry: "InitializeAsync()"
    Registry->>Registry: "等待 _writeLock"
    Registry->>Store: "LoadAgentRegistrationsAsync()"
    Store-->>Registry: "历史注册行"
    Registry->>Registry: "还原内存寄存器"
    Registry->>Hub: "以 available=false 恢复 Agent"
    Registry-->>Host: "_initialized = true"
```

初始化分为两步：`EventStore` 构造时创建表和补齐列；`AgentRegistry.InitializeAsync` 先获取串行写锁，再加载注册表并重建内存状态。双重 `if (_initialized)` 检查确保高并发初始化只会真正执行一次。

**图表来源**
- [EventStore.cs:11-20](file://src/AgentDock.Service/EventStore.cs#L11-L20)
- [EventStore.cs:185-226](file://src/AgentDock.Service/EventStore.cs#L185-L226)
- [AgentRegistry.cs:38-76](file://src/AgentDock.Service/AgentRegistry.cs#L38-L76)

**本节来源**
- [EventStore.cs:185-226](file://src/AgentDock.Service/EventStore.cs#L185-L226)
- [AgentRegistry.cs:38-76](file://src/AgentDock.Service/AgentRegistry.cs#L38-L76)

## EventStore 与记录封装

`EventStore` 把所有数据库写入封装为独立方法：

| 方法 | 写入对象 | 主要特性 |
|---|---|---|
| `SaveAgentRegistrationAsync` | 注册行 | 主键冲突时全量覆盖 |
| `LoadAgentRegistrationsAsync` | 注册表 | JSON 反序列化为 `AgentInfo` 及可选启动规格 |
| `DeleteAgentRegistrationAsync` | 注册行 | 按 `agent_id` 精确删除 |
| `SaveAsync` | `events` | 生成新 `id` 并序列化负载 |
| `AppendCallLogAsync` | `call_log` | 调用方提供 `id` 和时间戳 |
| `QueryCallLogAsync` | `call_log` | 支持 `kind`、Agent 双向过滤、`LIMIT` |

所有写入方法都使用 `await using` 打开并释放连接。`append` 系列方法不是共享事务：每条 SQL 语句是一个独立隐式事务。这样避免了长事务持有的锁，但也意味着跨表多语句不具备原子性。

```mermaid
classDiagram
    class EventStore {
        -string _connectionString
        +SaveAsync(hubEvent, cancellationToken)
        +SaveAgentRegistrationAsync(registration, cancellationToken)
        +LoadAgentRegistrationsAsync(cancellationToken)
        +DeleteAgentRegistrationAsync(agentId, cancellationToken)
        +AppendCallLogAsync(entry, cancellationToken)
        +QueryCallLogAsync(kind, agent, limit, cancellationToken)
        -Initialize()
        -EnsureColumn(connection, tableName, columnName, columnType)
    }

    class MailStore {
        -string _repoPath
        -string _tempDir
        -SemaphoreSlim Gate
        -EventStore? _callLog
        +SendAsync(...)
        +ListAsync(...)
        +AckAsync(...)
        +WaitForMailAsync(...)
    }

    class AgentRegistry {
        -ConcurrentDictionary _entries
        -SemaphoreSlim _writeLock
        -EventStore _store
        +RegisterAsync(...)
        +HeartbeatAsync(...)
        +DetachAsync(...)
        +UnregisterAsync(...)
        +ExpireStaleAgentsAsync(...)
    }

    MailStore --> EventStore : "可选写入调用链"
    AgentRegistry --> EventStore : "注册持久化"
```

**图表来源**
- [EventStore.cs:9-20](file://src/AgentDock.Service/EventStore.cs#L9-L20)
- [EventStore.cs:22-204](file://src/AgentDock.Service/EventStore.cs#L22-L204)
- [EventStore.cs:228-234](file://src/AgentDock.Service/EventStore.cs#L228-L234)
- [MailStore.cs:31-63](file://src/AgentDock.Service/MailStore.cs#L31-L63)
- [AgentRegistry.cs:8-20](file://src/AgentDock.Service/AgentRegistry.cs#L8-L20)

为避免外部代码绕过写锁直接操作数据库，对外访问点必须遵守以下规则：

1. 所有注册修改只能通过 `AgentRegistry.RegisterAsync`、`HeartbeatAsync`、`DetachAsync`、`UnregisterAsync`。
2. 读注册表通过 `LoadAgentRegistrationsAsync`，返回不可变快照后再进入写锁构建内存条目。
3. 外部组件不应直接构造 `SqliteConnection` 或拼接相同 SQL。
4. 如果确实需要新增写入入口，应在 `EventStore` 中增加方法，并在调用处继续使用现有同步边界。

**本节来源**
- [EventStore.cs:22-204](file://src/AgentDock.Service/EventStore.cs#L22-L204)
- [MailStore.cs:65-66](file://src/AgentDock.Service/MailStore.cs#L65-L66)
- [AgentRegistry.cs:78-171](file://src/AgentDock.Service/AgentRegistry.cs#L78-L171)

## AgentRegistry 写锁与安全边界

`AgentRegistry` 用 `SemaphoreSlim(_writeLock)` 保护三件彼此有关的事：

1. 内存字典 `_entries`。
2. `AgentOrchestrator` 中的适配器注册状态。
3. `Hub` 的 Agent 可用性广播。
4. `EventStore` 中的 `agent_registrations` 行。

每个公开写入方法都遵循“先获取锁、修改本地状态、再持久化”的顺序。`ExpireStaleAgentsAsync` 同样持有写锁遍历可用 Agent，并把超时 Agent 标记为不可用。

```mermaid
flowchart TD
    Start["开始 ExpireStaleAgentsAsync"] --> Acquire["获取 _writeLock"]
    Acquire --> Now["取当前 UTC 时间"]
    Now --> Iterate{"遍历内存条目"}
    Iterate --> Available{"IsAvailable 为真？"}
    Available -->|否| Next["跳过并继续"]
    Available -->|是| Stale{"最后一次心跳 <=<br/>max(30, 心跳间隔 × 3)？"}
    Stale -->|否| Next
    Stale -->|是| Update["将 IsAvailable 置为 false"]
    Update --> Adapter["通知适配器离线"]
    Adapter --> Hub["广播 available=false"]
    Hub --> Persist["保存注册行"]
    Persist --> Next
    Next --> More{"还有条目？"}
    More -->|是| Iterate
    More -->|否| Release["释放写锁"]
```

**图表来源**
- [AgentRegistry.cs:180-208](file://src/AgentDock.Service/AgentRegistry.cs#L180-L208)

### 为什么必须串行保护注册行

Agent 状态同时存在于内存字典、外部适配器和数据库中。如果没有串行写锁，可能出现：

| 并发场景 | 风险 |
|---|---|
| 注册与心跳交替到达 | 内存中的可用性与数据库不一致 |
| 过期扫描与手动下线 | 一条记录被同时写入两次，可能覆盖最新最后心跳 |
| 初始化加载与后续注册 | 冷启动恢复后仍读到中间态 |
| 卸载与重新注册 | `_entries.TryRemove` 与实际持久行失去同步 |

因此，“内存 → 持久化”是一条有序更新链；只有在写入结束后才能认为新的 Agent 生命周期状态对磁盘可靠。

### 安全边界

扫描时的安全决策基于 Agent 自身上报的 `heartbeat_seconds` 与服务器记录的 `last_heartbeat`：

- 不可用 Agent 不会被判定为过期。
- 超过 `max(30 秒, heartbeatSeconds × 3)` 才标记离线。
- 即使扫描过程中发生异常，`finally` 也会释放写锁。
- 扫描结果是内存迭代后的结果；若线程正在注册某个 Agent，该 Agent 已被加锁保护，不会在循环中被并发移除。

需要注意的是，当前实现只在遍历到的 `IsAvailable` 为真的 Agent 上写入数据库。因此，如果一个 Agent 既不在内存中也没有被其他线程更新，其磁盘行的 `last_heartbeat` 可能不再反映真实离线时刻，仅保留为历史注册记录。这种“保留挂载历史而不删除行”的行为符合日志需求，但监控逻辑应把“长期无心跳”视为离线，而非误判为存活。

**本节来源**
- [AgentRegistry.cs:8-20](file://src/AgentDock.Service/AgentRegistry.cs#L8-L20)
- [AgentRegistry.cs:78-105](file://src/AgentDock.Service/AgentRegistry.cs#L78-L105)
- [AgentRegistry.cs:107-141](file://src/AgentDock.Service/AgentRegistry.cs#L107-L141)
- [AgentRegistry.cs:143-171](file://src/AgentDock.Service/AgentRegistry.cs#L143-L171)
- [AgentRegistry.cs:180-208](file://src/AgentDock.Service/AgentRegistry.cs#L180-L208)
- [RegistrationTests.cs:24-59](file://tests/AgentDock.Tests/RegistrationTests.cs#L24-L59)

## 邮件仓库语义

`MailStore` 不使用 SQL 存储邮件，而是在数据目录下维护裸 Git 仓库：

| 分支 | 内容 | 作用 |
|---|---|---|
| `refs/heads/mail/<agentId>` | 每个 commit 对应一封邮件 | 收件箱，追加式提交 |
| `refs/heads/mail-cursor/<agentId>` | 最后确认的 commit | 已读游标 |
| `messages/<mailId>.json` | `MailEnvelope` JSON blob | 邮件载荷 |

仓库是裸仓，工作区不存在，所有操作通过 `git plumbing` 命令完成。写入路径经过静态 `Gate` 信号量，保证同一进程内只有一个 git 分支处于写阶段，从而避免多 goroutine 式的 index 竞争。仓库本身没有远程推送环节，服务是唯一写者，因而可以安全更新本地 branch ref。

```mermaid
stateDiagram-v2
    [*] --> EnsureRepo
    EnsureRepo --> HashObject : "写出邮件 blob"
    HashObject --> ReadTree : "复制基准树或新建空树"
    ReadTree --> UpdateIndex : "添加 messages/<mailId>.json"
    UpdateIndex --> WriteTree : "生成 tree"
    WriteTree --> CommitTree : "构造邮件 commit"
    CommitTree --> UpdateRef : "更新收件箱分支引用"
    UpdateRef --> Broadcast : "广播 mail.received"
    Broadcast --> CallLog : "可选记录调用链"
    CallLog --> Done(["完成"])
```

**图表来源**
- [MailStore.cs:70-157](file://src/AgentDock.Service/MailStore.cs#L70-L157)

### send / list / ack 的语义

| 操作 | 输入 | 返回值 | 幂等性 |
|---|---|---|---|
| `SendAsync` | 发件人、收件人、主题、正文、可选回复头 | 带 commit 的 `MailMessage` | 同一参数组合未做幂等校验，每调用创建新 commit |
| `ListAsync` | Agent 标识、是否包含已确认消息 | 邮件列表 | 读取操作，天然幂等 |
| `AckAsync` | Agent 标识、可选 `upToCommit` | 新游标和剩余未读数 | 校验 `upToCommit` 必须是该邮箱祖先提交 |
| `WaitForMailAsync` | Agent 标识、超时 | 未读邮件集合 | 已存在未读时立即返回 |

`AckAsync` 通过 `merge-base --is-ancestor` 确保游标不会回退到任意不相交的提交之后。如果传入的是无效 commit，方法抛出异常而不是悄悄推进。

`SendAsync` 的可靠性由三个机制共同保障：

1. 主题不能为空；Agent 标识经过正则校验。
2. 整个流程受 `Gate` 串行化，禁止两个分支写交错。
3. 临时 `read-tree` index 文件放在 `tmp` 目录，并在 `finally` 中删除。

`tmp` 目录位于服务数据目录，而不是系统临时目录，因为受限环境可能无法写入系统 TEMP。若 git 不可用，`GitAsync` 会抛错；若单个 git 子命令失败且不允许忽略错误，投递也会整体失败，不会出现 commit 成功而分支指针未更新的情况。

值得注意的是，`send` 成功后还会尝试写入 `call_log`。这一步单独放在 `try/catch` 中，因此调用链写入失败不会回滚邮件提交。这是有意设计的降级：邮件仍是主记录，调用链属于辅助审计数据。

**本节来源**
- [MailStore.cs:1-35](file://src/AgentDock.Service/MailStore.cs#L1-L35)
- [MailStore.cs:70-157](file://src/AgentDock.Service/MailStore.cs#L70-L157)
- [MailStore.cs:203-262](file://src/AgentDock.Service/MailStore.cs#L203-L262)
- [MailStore.cs:264-369](file://src/AgentDock.Service/MailStore.cs#L264-L369)
- [MailStoreTests.cs:33-102](file://tests/AgentDock.Tests/MailStoreTests.cs#L33-L102)

## 写入时序与幂等性

```mermaid
sequenceDiagram
    participant Sender as "调用方"
    participant Mail as "MailStore"
    participant Git as "git 仓库"
    participant Hub as "AgentHub"
    participant Log as "EventStore.call_log"

    Sender->>Mail: "SendAsync(from, to, subject, body)"
    Mail->>Mail: "校验 Agent 标识和主题"
    Mail->>Mail: "等待 Gate"
    Mail->>Git: "hash-object 写出信封 blob"
    Mail->>Git: "read-tree / update-index / write-tree"
    Mail->>Git: "commit-tree"
    Mail->>Git: "update-ref 更新收件箱分支"
    Mail->>Hub: "广播 mail.received"
    Mail->>Hub: "发送系统活动消息"
    Mail->>Log: "AppendCallLogAsync"
    Log-->>Mail: "成功或异常"
    Mail-->>Sender: "返回 MailMessage"
```

**图表来源**
- [MailStore.cs:70-157](file://src/AgentDock.Service/MailStore.cs#L70-L157)

### 事件与调用日志的差异

| 维度 | `events` | `call_log` |
|---|---|---|
| 主要用途 | Hub 事件流、阻塞唤醒基础 | 审计与调用链回放 |
| 写入时机 | 通用事件保存接口 | 由上层派生，例如邮件发送 |
| 唯一键 | `id` 主键，调用方生成 | `id` 主键，调用方生成 |
| 典型过滤 | 按 `created_at` 排序 | 按 `ts` 倒序并按 `kind`、Agent 筛选 |
| 是否需要强幂等 | 当前未强制去重 | 当前未强制去重，应由调用方保证 |
| 查询规模 | 通常较短时间窗口 | 长期累积，需控制 LIMIT |

`wait` 相关能力并不直接依赖 `events` 表结构，而是围绕 Hub 的事件谓词派发；`MailStore.WaitForMailAsync` 先注册等待者，再立即扫描未读，从而减少丢唤醒的风险。

**本节来源**
- [EventStore.cs:22-39](file://src/AgentDock.Service/EventStore.cs#L22-L39)
- [EventStore.cs:142-204](file://src/AgentDock.Service/EventStore.cs#L142-L204)
- [MailStore.cs:200-234](file://src/AgentDock.Service/MailStore.cs#L200-L234)
- [WaitAndCallLogTests.cs:57-130](file://tests/AgentDock.Tests/WaitAndCallLogTests.cs#L57-L130)

## 保留策略、截断风险与排查用途

### events

- 没有删除接口，也不会自动清理。
- `created_at` 有索引，可用于按时间定位事件。
- 风险：随时间增长，`payload` 可能持续增长；当前没有保留窗口。
- 排查建议：优先根据 `type` 和时间段检索，不要全表扫描。

### call_log

- 主要用于审计回放，说明调用方向、目的、耗时、摘要和关联标识。
- 查询默认 `LIMIT 50`，可按 `kind` 和参与 Agent 缩小范围。
- `summary_in`、`summary_out`、`duration_ms` 可以为空，不适合假设这些字段一定存在。
- 风险：表只增不减。生产环境中应制定定期归档或截断策略，但不得影响仍在运行的回放会话。
- 正确用途：回答“某次任务从哪个 Agent 发起、经过哪些调用、耗时多少、摘要是什么”。
- 不当用途：代替普通诊断日志。普通日志应当走结构化日志框架，而不是把全部细节塞进 `call_log`。

### agent_registrations

- 注销后保留最后一行；`DetachAsync` 明确说明“挂载历史已保留”。
- 只有 `UnregisterAsync` 会从表中删除。
- 风险：孤立 Agent 行可能长期存在，但其 `IsAvailable` 会保持为假。
- 排查建议：区分“历史注册”和“活跃注册”；只看 `IsAvailable = 1` 的行才能推断当前存活。

### mailbox.git

- 每个 Agent 都有独立收件箱分支，天然隔离。
- 已通过确认的消息会留在仓库中，只是通过游标过滤。
- 导出只需打包 `_repoPath`，因为仓库自带对象数据库。
- 风险提示：邮件载荷随提交递增，长期运行后体积会增长；归档前应评估保留范围和迁移成本。

**本节来源**
- [EventStore.cs:142-204](file://src/AgentDock.Service/EventStore.cs#L142-L204)
- [MailStore.cs:252-261](file://src/AgentDock.Service/MailStore.cs#L252-L261)
- [MailStore.cs:203-234](file://src/AgentDock.Service/MailStore.cs#L203-L234)
- [AgentRegistry.cs:143-160](file://src/AgentDock.Service/AgentRegistry.cs#L143-L160)
- [history.md:139-152](file://docs/wiki/04-history.md#L139-L152)

## 向后兼容升级路径

### 原则

1. 始终使用 `CREATE TABLE IF NOT EXISTS`。
2. 新增可空列通过 `ALTER TABLE ADD COLUMN`，并使用 `EnsureColumn` 这类检测逻辑。
3. 读取新列时先判断 null，再以旧行为默认值。
4. 不要删除已有列。要“废弃”列时，改为忽略旧字段值并停止写入，同时保留至少一个服务周期的共存读取。
5. 不要改变 `agent_id`、`id`、`ts`、`created_at` 的主键语义或数据类型。
6. 新增表必须在构造期完成初始化，否则首次写入会报“表不存在”。
7. 新索引不影响旧二进制，可以按需创建。
8. 邮箱仓库扩容必须能识别既有分支和游标，而不能要求清空 `objects`。

### 示例：新增列

推荐做法与 `launch_spec_json`、`last_mount_at` 一致：

- 初始 `CREATE TABLE` 保持兼容列集合。
- 初始化结尾调用 `EnsureColumn(tableName, newColumnName, "TEXT")`。
- 写入侧使用 `DBNull.Value` 和空字符串兜底。
- 读取侧用 `IsDBNull` 或 null 合并运算符给旧数据默认值。
- 重启旧服务时，旧服务不会写入新列；新版本启动后可补齐列，旧版本再次启动仍可读取其余列。

### 示例：新增表

新增表必须放在 `Initialize()` 的 `CREATE TABLE IF NOT EXISTS` 块中。若表名与初始化顺序有关，应先创建被引用表，再创建引用表。虽然当前三张表之间没有 SQLite 外键，但若未来引入关系，应优先定义主表，然后定义从表。

### 示例：修改列或类型

SQLite 不支持原地修改列类型。若必须调整类型，应选择迁移表：

1. 以新名称创建目标表。
2. 从旧表选择性迁移。
3. 重命名旧表为新名，把新表改名回原表名。
4. 在下一轮发布中再删除迁移中间表。
5. 迁移过程应保持幂等，避免重复升级损坏数据。

### 示例：缺失表的应急恢复

若 `events` 或 `call_log` 丢失，服务可在下次 `EventStore` 初始化时重建表；丢失的数据无法恢复。`agent_registrations` 若在重启后缺失行，`InitializeAsync` 只会得到空列表，不会再凭空恢复 Agent。此时应参考邮件仓库、上游日志和备份数据库恢复。

**本节来源**
- [EventStore.cs:185-226](file://src/AgentDock.Service/EventStore.cs#L185-L226)
- [MailStore.cs:51-55](file://src/AgentDock.Service/MailStore.cs#L51-L55)
- [history.md:154-168](file://docs/wiki/04-history.md#L154-L168)

## 常见问题处理

### 事务写入失败

**现象：** `AppendCallLogAsync`、`SaveAgentRegistrationAsync`、`SaveAsync` 或 git 子命令抛出异常。

**原因：** 单条语句级隐式事务在 SQLite、文件系统、磁盘 I/O、权限或 `git` 进程失败时会中止。邮件写入路径还涉及多个 git plumbing 步骤，前一步成功并不代表最终分支引用更新。

**处理：**

1. 确认 `AgentDock:DataPath` 所在目录可写。
2. 检查 `%LOCALAPPDATA%\AgentDock` 是否受沙箱或用户权限限制。
3. 若错误信息含 `git` 失败，确认已安装 git 并可执行。
4. 若仅调用链写入失败，邮件可能已成功；查看日志中的 “写入调用链记录失败”，再决定是否需要重试。
5. 不要在 UI 或外层捕获错误后静默吞掉错误；至少记录 Agent 标识、事件类型和操作名。
6. 对于关键注册状态，应加入重试上限和退避；当前每个写入方法是单次调用，不提供内置重试。

**本节来源**
- [EventStore.cs:22-39](file://src/AgentDock.Service/EventStore.cs#L22-L39)
- [EventStore.cs:142-160](file://src/AgentDock.Service/EventStore.cs#L142-L160)
- [MailStore.cs:65-66](file://src/AgentDock.Service/MailStore.cs#L65-L66)
- [MailStore.cs:123-146](file://src/AgentDock.Service/MailStore.cs#L123-L146)
- [MailStore.cs:289-369](file://src/AgentDock.Service/MailStore.cs#L289-L369)

### 重复 taskId 或重复 id

**现象：** 多次写入产生多条 `id` 相同的记录，或者调用端期望幂等却得到重复条目。

**现状：** `events.id` 和 `call_log.id` 都是 TEXT 主键，但当前写入方法没有生成前的去重查询，也没有使用 UPSERT 语义。`agent_registrations.agent_id` 使用 `ON CONFLICT`，所以同一 Agent 的注册是幂等覆盖。

**处理：**

1. 对于邮件类调用，确保上层生成稳定幂等 key；`MailStore.SendAsync` 目前每次都会生成新 `mailId`。
2. 对于 task 或自定义事件，应在调用方缓存已处理 id，或使用具有幂等语义的写入封装。
3. 如果需要严格唯一，应在 `EventStore` 的新写入方法中加入冲突检测和明确的失败策略，而不是简单覆盖。
4. 回查时应以 `id` 或业务 key 为准，不要用行号或 `LIMIT` 替代确定性查询。

**本节来源**
- [EventStore.cs:22-39](file://src/AgentDock.Service/EventStore.cs#L22-L39)
- [EventStore.cs:83-106](file://src/AgentDock.Service/EventStore.cs#L83-L106)
- [EventStore.cs:142-160](file://src/AgentDock.Service/EventStore.cs#L142-L160)

### 事件丢失

**现象：** 订阅者收不到事件，或重启后等待任务未响应。

**原因：** `WaitForMailAsync` 采用“注册等待者 → 扫描未读 → 若仍有未读则立即返回”的结构，以降低竞态窗口；但 `SaveAsync` 与 Hub 派发之间没有分布式一致性保证。进程崩溃、`CancellationToken` 取消、超时和 Hub 未找到等待者都可能表现为“事件丢失”。

**处理：**

1. 先检查是否已经收到过未读消息；已有未读时等待接口应立即返回。
2. 检查等待超时是否过短。测试用例使用数百毫秒到几秒的时间，生产应根据网络延迟适当放大。
3. 如果希望持久可追溯，应以 `events` 或 `call_log` 的结果作为仲裁数据，而不是完全信任实时事件。
4. 排查 Hub 分发条件是否与负载类型匹配，特别是谓词中的 Agent 标识大小写。
5. 不要依赖 `events` 表承担强一致任务队列职责；它是事件流，不是可靠任务队列。

**本节来源**
- [MailStore.cs:200-234](file://src/AgentDock.Service/MailStore.cs#L200-L234)
- [EventStore.cs:22-39](file://src/AgentDock.Service/EventStore.cs#L22-L39)
- [WaitAndCallLogTests.cs:57-105](file://tests/AgentDock.Tests/WaitAndCallLogTests.cs#L57-L105)

### 长时间无心跳下线

**现象：** Agent 在线一段时间后被标记为不可用，或长时间处于离线状态。

**触发条件：** `ExpireStaleAgentsAsync` 比较 `now - LastHeartbeat` 与 `max(30, HeartbeatSeconds × 3)`。若 Agent 超过该阈值仍没有心跳，会被设为不可用，适配器通知离线，注册行落盘，但注册历史不被删除。

**排查：**

1. 查看 `last_heartbeat` 与 `heartbeat_seconds`。
2. 确认 `ExpireStaleAgentsAsync` 是否被调度器周期调用。
3. 检查 Agent 是否仍在正常调用心跳接口。
4. 若 `IsAvailable` 为假且 `last_heartbeat` 陈旧，应视为历史 Agent，不应继续派发新任务。
5. 如需彻底清理，使用卸载接口；下线接口只保留历史挂载记录。
6. 由于写锁串行了心跳、下线和过期扫描，正常情况下不会出现“同 Agent 的两条写操作交错导致时间戳后退”的问题。

**本节来源**
- [AgentRegistry.cs:107-141](file://src/AgentDock.Service/AgentRegistry.cs#L107-L141)
- [AgentRegistry.cs:143-171](file://src/AgentDock.Service/AgentRegistry.cs#L143-L171)
- [AgentRegistry.cs:180-208](file://src/AgentDock.Service/AgentRegistry.cs#L180-L208)

### 邮件游标未推进

**现象：** 已读邮件继续出现在未读列表，或 `AckAsync` 报错。

**可能原因：**

| 原因 | 表现 | 处理方法 |
|---|---|---|
| `upToCommit` 不是该邮箱祖先提交 | 抛出非法参数异常 | 从 `refs/heads/mail/<agentId>` 选择有效 commit 或留空 |
| 收件箱分支不存在 | 返回空游标和剩余数量 0 | 这是空邮箱的正常情况 |
| 确认后未重新列出 | 界面仍显示旧结果 | 重新调用 `ListAsync` 或 `WaitForMailAsync` |
| 仓库损坏 | git 命令退出码非 0 | 检查 `mailbox.git` 是否存在 `objects` |
| 只读磁盘 | git 引用更新失败 | 检查数据目录权限 |

游标本身是 `refs/heads/mail-cursor/<agentId>`，`AckAsync` 用原子 `update-ref` 更新它，并由 `Gate` 串行保护。只要该方法成功返回，`ListAsync` 就会基于新游标计算未读。

**本节来源**
- [MailStore.cs:236-262](file://src/AgentDock.Service/MailStore.cs#L236-L262)
- [MailStore.cs:264-287](file://src/AgentDock.Service/MailStore.cs#L264-L287)
- [MailStoreTests.cs:60-76](file://tests/AgentDock.Tests/MailStoreTests.cs#L60-L76)

### data 目录权限问题

**现象：** 初始化目录失败、git index 锁定失败、邮件投递失败、`git init --bare` 报错。

**原因：** `EventStore` 会创建 `DataPath` 所在的目录，`MailStore` 会创建 `tmp` 目录，两者默认都在 `%LOCALAPPDATA%\AgentDock`。沙箱、服务账户或容器用户若无写权限，git 无法创建 `.idx.lock` 或 `mailbox.git`。

**处理：**

1. 确保 `%LOCALAPPDATA%\AgentDock` 对当前进程用户可读、可写、可执行。
2. 不要将整个目录放入只读镜像；邮箱仓库必须是可写存储。
3. 如果使用了自定义 `AgentDock:DataPath`，请确保其父目录存在且当前用户可以创建数据库文件和 `tmp` 目录。
4. 排查 git 相关错误时，先看 stderr 中的 exit code 和 git 命令参数。
5. 若临时目录残留，可以在服务关闭后清理 `tmp` 子目录；`MailStore` 已在 finally 中删除索引文件。

**本节来源**
- [EventStore.cs:11-20](file://src/AgentDock.Service/EventStore.cs#L11-L20)
- [MailStore.cs:41-55](file://src/AgentDock.Service/MailStore.cs#L41-L55)
- [MailStore.cs:138-146](file://src/AgentDock.Service/MailStore.cs#L138-L146)
- [MailStore.cs:289-369](file://src/AgentDock.Service/MailStore.cs#L289-L369)
- [README.md:1-11](file://data/README.md#L1-L11)

## 总结

SQLite 层的核心价值在于把三类不同生命周期的状态收敛成一致的写入口：

- `agent_registrations` 由 `AgentRegistry` 串行写锁保护，避免内存、Hub 和磁盘出现注册态分裂。
- `events` 是轻量事件追加通道，适合作为唤醒基础，但不能充当强一致队列。
- `call_log` 面向调用链审计和任务回放，应该受限于 `LIMIT` 和定期归档，不应当作普通诊断日志。
- 邮件仓库采用裸 Git + per-agent 分支 + cursor 的布局，使送件、读取、确认具有清晰的提交级审计轨迹。

为保证旧版本二进制能够继续启动，所有扩展都应遵循“新列可空、旧列不改、新表存在即创建、游标可渐进推进、错误可降级”的原则。排障时应首先区分：当前 Agent 是否还在线、事件是否被及时监听、调用链是否完整、邮件游标是否正确推进，以及数据目录是否具有可写权限。