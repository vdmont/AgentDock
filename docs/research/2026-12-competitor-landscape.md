# AgentDock 竞品调研与方向决策（2026-12-18 ~ 12-19）

> **口径**：star、贡献者、建仓时间均为 2026-12-18 用 GitHub API 实测，只代表热度，不等于采用量。
> 标「一手」的是直接读了官方仓库 / 官方文档 / README；标「二手」的来自子代理报告并抽查过证据；
> 标「未核实」的是没来得及验证的。**方向以第 8 节「业主决策」为准。**

## 1. 一页结论

1. AgentDock 的主线——薄总线、完成判定、每任务 worktree 自动合并、git 审计邮箱——在同类里没有第二个；
   「让主 Agent 自己拆活、工具不替它决策」被 orca、Orchestrator.inc、myco 等头部项目用行动验证。
2. 最大的结构性差距是**驱动通道**：同类没有一个只靠「Agent 自愿调 MCP 工具」，它们靠 ACP、PTY 终端、厂商 SDK。
3. ACP（Agent Client Protocol）已是「客户端 ↔ Agent」的事实标准；AgentDock 接的四个 Agent 官方都提供 ACP 服务端。
4. 「桌面原生可见性 + 审批卡片」已是标配（Coucou、t3code、orca 等），不是差异化。
5. 赛道极新极挤：头部几乎全是 2026 年出现的，日增数百 star；但多数从一两个人的项目起步。

## 2. 范围与方法

- GitHub 搜索 34 组查询 → 1162 个去重仓库 → 按关键词筛出 263 个相关项 → 深读约 40 个。
- 量化指标：star、fork、贡献者、发布节奏、建仓天数（折算日增 star）。
- 一手核实：ACP 官方仓库、Qoder / DeepSeek Harness / MiniMax Code 官方文档、STORM 论文摘要、各家 README。
- 本机实测：桥验收、ACP 冒烟（DeepSeek Harness）、ZCode 接入自检，见第 10 节与 `docs/wiki/04-history.md`。

## 3. 赛道地图

### 3.1 头部项目

| 项目 | star | 建仓 | 仓库天数 | 日增 | 贡献者 | 许可证 |
| --- | --- | --- | --- | --- | --- | --- |
| stablyai/orca | 约 19.4 万 | 2026-03 | 276 | 约 700 | 1100+ | MIT |
| paperclipai/paperclip | 约 12.3 万 | 2026-03 | 291 | 约 420 | 364 | MIT |
| pingdotgg/t3code | 约 10.5 万 | 2026-02 | 313 | 约 330 | 1767 | MIT |
| multica-ai/multica | 约 6.1 万 | 2026-01 | 339 | 约 180 | 476 | 源码可见（非 OSI） |
| herdrdev/herdr | 约 5.6 万 | 2026-03 | 266 | 约 210 | 91 | Apache-2.0 |
| yetone/magpie | 约 5.0 万 | 2026-09 | 86 | 约 580 | 232 | MIT |
| openbot-hub/openbot | 约 1.8 万 | 2026-08 | 128 | 约 140 | 9 | PolyForm Noncommercial |
| OrchestratorInc/agent-orchestrator | 约 1.6 万 | 2026-02 | 308 | 约 50 | 157 | Apache-2.0 |
| NanmiCoder/cc-haha | 约 1.6 万 | 2026-03 | 262 | 约 60 | 52 | 自定义 |
| mdiri-ai/SoduWork | 约 1.0 万 | 2026-10 | 50 | 约 210 | 80 | MIT |
| Louis-CFM/coucou | 约 0.8 万 | 2026-09 | 82 | 约 94 | 76 | MIT |
| open-multi-agent/open-multi-agent | 约 0.7 万 | 2026-03 | 262 | 约 27 | 75 | MIT |
| AgentDock | 0 | 2026-12 | 12 | 0 | 1 | 当时无 |

### 3.2 按形态分类

| 类型 | 代表 | 怎么驱动 Agent | 最值得看的一点 |
| --- | --- | --- | --- |
| Agent IDE | orca、t3code、emdash | PTY 终端 + ACP + 厂商 SDK | 手机上批权限；额度追踪、撞限自动续跑 |
| 项目级编排 | Orchestrator.inc、openbot、paseo、myco | ACP、Codex app-server、Claude Agent SDK | 和我们一样「主 Agent 自己拆、每个工人一个 worktree」 |
| 团队看板 | multica、paperclip、SoduWork | 守护进程 + 运行时 | SoduWork：一个 Agent 干活、另一个按验收标准复审，人签字才算完 |
| 终端复用 | herdr、claude-squad、AWS CAO | tmux / PTY | herdr：窗格标「工作中 / 卡住 / 空闲」，Agent 之间能互发提示、能等到对方真卡住 |
| 常驻可见性 | Coucou、CodexBar、Agent Standup | hooks、读本地会话文件 | Coucou 在屏幕顶边直接批 Claude Code 权限 |
| 模型 / 额度网关 | magpie、cc-switch | 卡在模型 API 流量上 | 额度池化、用完自动切换、成本统计、隐私脱敏 |
| 运行时 / 协议库 | OMA、ruflo、Google AX | 自带 agent loop | OMA：持久化审批 + 离线回放（任务 DAG、逐任务证据） |

已停更或明显减速的：vibe-kanban（README 顶部写明 sunsetting）、opcode（最后发布 2025-08）、
openai/symphony（最后提交 2026-09，低调度预览）。star 高不等于还活着。

## 4. 驱动通道对照

| 通道 | 谁在用 | 塔台能做什么 | AgentDock 现状 |
| --- | --- | --- | --- |
| ACP（塔台当客户端） | 桌面工作台类 10 个里 7 个；官方列表 50 多个 Agent | 开一轮、看过程、批权限、取消、看用量 | 未实现，仅有冒烟脚本 |
| PTY / tmux | herdr、claude-squad、CAO、Paradev | 通用兜底：能打字就能驱动 | 无 |
| 厂商 SDK / app-server | paseo、openbot、t3code | 最深的结构化控制 | 仅 Codex exec 适配器 |
| MCP（Agent 当客户端） | AgentDock；orca 的编排 CLI 同理 | 只能等 Agent 自愿调用 | 现状 |
| hooks / 读会话文件 | Coucou、Agent Standup、orca | 被动观察，零配合 | 业主决定不做 |

## 5. 一手核实的关键事实

### 5.1 ACP

- 来源：<https://github.com/agentclientprotocol/agent-client-protocol>（Zed 与 JetBrains 共推）。
- 2026-11-20 发布 v2 Preview：提示不独占一轮、后台任务清单、子 Agent 作为子会话（`subagent_update` + `session_message`）、
  `tool_call/cancel`、elicitation、会话用量、重连回放；远程传输尚未进 Preview。
- 官方 Agent 列表 50 多个：Claude Agent SDK、Codex（`codex-acp` 适配器）、Gemini CLI、Copilot CLI、Cursor、Kiro、
  Qoder CLI、OpenCode、OpenHands 等。
- v2 明文规定 request id 必须是非 null 的字符串或数字——与 2026-12-19 修掉的桥 P0 是同一条规矩。
- 实现者分两派：DSH 是 v1（更新用 `sessionUpdate` 判别），要两种形状都兼容。

### 5.2 AgentDock 所接四个 Agent 的入口

| Agent | ACP 入口 | 本机是否有命令行 |
| --- | --- | --- |
| Codex | 官方 `codex-acp` 适配器 | 没有 |
| Qoder | `qoder --acp`（stdio） | 没有：Qoder CN 这个 IDE 不捆绑 Qoder CLI |
| DeepSeek Harness | `dsh --profile acp`；另有 `dsh headless`、SDK | 有：安装目录 `resources\runtime\cli\bin\dsh.cmd` |
| MiniMax Code | `mcode acp`；另有 `mcode exec` 无头模式 | 没有：桌面版里的 `mcode-tools/cli.mjs` 是连接器工具，不是 Agent |

ZCode 桌面版没有命令行，也没有 ACP 入口。

### 5.3 STORM

- arXiv 2605.20563《Multi-agent Collaboration with State Management》（2026-05-19 提交）。
- 做法：多个 Agent 共享同一个工作区，由 STORM 管理器在**写入时**检测并解决冲突，替代 worktree 隔离。
- 增益分基准：Commit0-Lite 上比 worktree 基线高 18.7，PaperBench 上只高 1.4；摘要页没有给出代码。
- 要在 AgentDock 里用，必须能拦到 Agent 的文件写操作——只有 ACP 把文件 / 终端能力交给客户端执行时才做得到。
  结论：先立接口、不实现，等有可参考的实现再说。

### 5.4 magpie

- AgentDock 通用桥当初的参考对象。现在是**模型 / 订阅网关**（本地 127.0.0.1:3425）：
  把各家套餐池化、额度用完自动切换、统计 token 与成本、隐私脱敏、插件中间件，支持 100 多个 Agent。
- README 里已经没有「本地 git 仓库 + issue 邮箱」通信层——`docs/wiki/04-history.md` 里那条否决理由针对的东西已不存在。
- 可借鉴的不是通信，而是位置：卡在模型 API 流量上，就能看到每个 Agent 的用量、成本、上下文占用。

### 5.5 其他值得记的

- **orca**（二手，源码级）：四层通道并行——PTY、厂商 SDK（Claude Agent SDK / Codex app-server）、ACP（按 Agent 分方言，含 dsh）、
  hooks + OSC 7501 终端状态协议；SQLite 邮箱带消费者代际栅栏与幂等回执；额度追踪 15 家供应商、80% 告警、撞限自动续跑；
  `worker_done` 必须带结果与任务 / 派发双 ID，防陈旧重试；每个工作日发一版。编排同样是「Agent 自愿调 CLI」。
- **t3code**：口号是「在桌上开线程，在手机上批下一步」；明说不转卖 token，只驱动你已登录的 Agent；「让 Claude 把任务交给 Codex」。
- **herdr**：单个 Rust 二进制的终端复用器，无 Electron；每个窗格标 working / blocked / idle；Agent 可通过 CLI 与 socket API 互相发提示、
  等到另一个 Agent 真卡住。
- **Coucou**：Mac 刘海 / Windows、Linux 屏幕顶边 / 手机；在刘海里直接批 Claude Code 权限（Allow / Deny / Always）和 AskUserQuestion。
- **Gas Town**（现并入 Gas City）：邮箱 + 交接 + git worktree 持久化，与我们最像；多了 Bors 式二分合并队列带验证门禁、
  防限流的并发调度器、可恢复的工作账本（Beads）。
- **OMA**：运行时库。持久化审批（重启后从已审内容继续）、计划回放、离线 Run Viewer（任务 DAG + 逐任务证据）、出口策略。
- **Foremerge**：Agent 开工前声明「要改哪些文件」，写入前比对意图、只告警不加锁（其自述基准：冲突合并 72 次败 68 → 2）。
- **Orchestrator.inc**：主 Agent 规划、每个工人一个 worktree；看板泳道含「需要你」；CI 失败、评审意见、合并冲突会路由回
  拥有该分支的工人，直到 PR 被批准。
- **SoduWork**：一个 harness 干活、另一个按验收标准复审；请求在提请求的人签字时才算结束；有角色、用量、成本与审计日志。
- **Agent Standup**：直接读 Claude Code / Codex / Mistral Vibe / Antigravity 的本地会话文件（零 token、零配合），
  画出子 Agent 层级树、卡住状态（命令超 1 分钟变黄、静默 3 分钟打盹）、每个 Agent 的 token 用量，可回放。
- **许可证情况**：cc-connect 无许可证且靠 API 中转商赞助；openbot 中途从 Apache-2.0 改成 PolyForm Noncommercial。

## 6. 对早期假设的修正

1. 当时的 P0–P3 路线图已过时：阻塞唤醒、call_log、拓扑页、completionMode、outputs / selfCheck 均已提交。
2. 「桌面原生可见性 + 审批卡片，没有桌面产品完整做」不成立，是标配。
3. 「阻塞唤醒」只在 Agent 正在跑一轮时管用；空闲的交互式会话没有人去调长轮询。
4. STORM 有出处，但增益分基准、无代码；先立接口。
5. magpie 那条否决理由针对的东西已不存在。
6. 「薄总线」被头部项目验证。

## 7. AgentDock 的优势与不足

### 7.1 优势

| 优势 | 谁最接近 |
| --- | --- |
| 每任务 worktree + 完成判定 + 通过后自动合并（别家停在开 PR 等人合） | 无 |
| git 邮箱：提交级审计、游标已读、回复链、离线可读 | orca 用 SQLite 邮箱，投递语义更强、审计性弱 |
| 完成判定可插拔 + outputs / selfCheck / call_log | SoduWork 的「人签字才算完」、OMA 的回放 |
| Windows 原生观感（WinUI 3、对齐系统快速设置的托盘弹窗、真实厂商图标） | 同类清一色 Electron / Tauri / 终端 |
| 默认安全（只绑回环、令牌鉴权、回调地址白名单） | 据其文档 orca 默认聊天权限是 Full access |
| 接入新 Agent 只加一份 JSON | magpie 的「每个 Agent 一个文件」 |

### 7.2 不足（按严重度）

1. 驱动通道单一：开不了一轮、看不到工具调用、批不了、取消不了、量不了 token。
2. 主界面没有任务列表；Agent 不回报就什么都看不到。
3. 失败不留痕：工具调用失败不记录；当前跑着的服务是开发实例，日志没落盘。
4. 子任务失败与合并冲突只进「user」活动流，不交回主 Agent。
5. 没有额度和成本可见性，没有防限流的派发控制。
6. 验收闭环弱：自动合并默认不带测试门禁；`canReview` 没有对应流程。
7. 可靠性：任务队列不跨服务重启恢复；持久化写失败只写日志。
8. 「在线」语义失真：一个桥实例会把全部已加载的 Agent 都注册成在线。
9. 性能：界面进程空闲工作集约 263MB（实测一次）；每次状态更新整表重建列表；每投一封邮件起 6 个 git 进程；所有合并共用一把全局锁。
10. 工程与分发：没有 CI；只有中文文档；自签证书 MSIX。
11. 只有 Windows，没有远程与手机。

## 8. 业主决策（2026-12-19）

| 事项 | 决定 | 依据 |
| --- | --- | --- |
| 定位 | 通用、平权的 Agent 总线 + 「需要你」的面板；不做 IDE；不做额度池 | 业主原话「把地球上任何 Agent 都调用起来」「今天你调它，明天它调你」「想做的肯定不是一个 IDE」 |
| 人看什么 | 塔台状态、各 Agent 的权限请求、报错；Agent 之间的聊天内容不需要看 | 业主原话 |
| 驱动通道 | 走 ACP；不读 Agent 的本地会话文件 | 业主原话「就走 ACP 吧」 |
| 接入方式 | 仍然一份 JSON；JSON 里可以声明多个通道 | 业主认可 |
| 顺序 | 先做宿主安装器，再做 ACP 适配 | 业主认可 |
| 许可证 | Apache-2.0 + 名称与图标归作者 | 业主同意 |
| 贡献者协议 | 暂不加，出现第一个外部贡献或确定要做闭源商用版时再加 | 待业主看完解释后确认 |
| 跨平台 | 先网页，后原生托盘 | 业主同意 |
| STORM | 只立接口，不实现 | 论文无代码、增益分基准 |

「只做卡片，不做对话」是我对「人看什么」那条的归纳：AgentDock 不承载人与 Agent 的对话，
只承载需要人拍板的时刻——要权限、有问题、出错了——答完即走。

## 9. 路线（修订）

| 阶段 | 内容 | 说明 |
| --- | --- | --- |
| 0 稳定 | 桥 P0（已完成）、LICENSE、英文 README、CI、提交待提交的 repowiki 导出 | 让人能用、能找到 |
| 0.5 安装器 | 一条命令检测本机宿主并写好 MCP 配置（带 `AGENTDOCK_AGENTS` 过滤）；另给 Agent 一句自挂指引 | 消除「每个宿主挂一次」和「漏设过滤」。已做：`tools/bridge/install.mjs`（2026-12-19） |
| 1 可见可答 | 失败与冲突交回主 Agent；「需要你」卡片（批准 / 提问 / 失败）；主界面加任务与工程视图；增量列表；数据异常提示；按仓库加锁；失败调用留痕 | 只靠现有协议 |
| 2 ACP 通道 | 连接器加 ACP 客户端，默认模型与推理强度写在 Agent JSON 里、开会话时自动设 | 真唤醒；拓扑页变实时；审批卡片接权限请求 |
| 3 额度限流 | 会话用量显示、并发上限、撞限冷却 | |
| 4 验收闭环 | 合并前跑测试；失败带着上下文重新委派 | |
| 5 通用化 | 命令行通道（任何「给任务、出结果」的程序）；结果三条路：文字摘要回调用方、结构化数据存文件回引用、数据流只给引用；远程 Agent | |
| 6 跨平台 | 服务直接提供网页界面；之后原生托盘 | |

## 10. 本机实测摘要（2026-12-19）

- 桥修复在真实链路上验收通过；ZCode 接入并跑通收件箱回路（建任务 → 认领 → 进展 → 完成 → 邮件收发）。
- ACP 冒烟（DeepSeek Harness）：握手 1.5s、建会话 2.9s、一轮 5.0s `end_turn`；更新为
  思考片段 → 回复片段 → 用量上报。
- 坑：ACP profile 不继承桌面会话的模型配置，新会话默认路由要 API key；
  用 `session/set_config_option` 切到登录账号路由后正常。会话还暴露推理强度选项。
- 细节见 `docs/wiki/04-history.md` 同日条目；脚本在 `tests/e2e/`。

## 11. 待定

- `docs/wiki/` 的去留：业主认为全部过时；核对后只有 01、03 是明确停维的存档，04 / 05 / README 昨天刚更新，
  00 / 02 / 06 是 Repo Wiki 不覆盖的操作事实。待业主确认。
- 贡献者协议是否现在加（见第 8 节）。
- 各 Agent 的 ACP 会话暴露哪些模型路由：只验证了 DeepSeek Harness。
- Mac / Linux 托盘与通知的具体实现：目前只有平台常识，未核实。

## 附：主要来源

- ACP：<https://github.com/agentclientprotocol/agent-client-protocol>
- Qoder CLI ACP：<https://docs.qoder.com/cli/acp>
- DeepSeek Harness CLI：<https://github.com/deepseek-ai/deepseek-harness/blob/master/docs/cli-help.md>
- MiniMax Code ACP：<https://agent.minimax.io/docs/cli/integrations.md>
- STORM：<https://arxiv.org/abs/2605.20563>
- 项目仓库：<https://github.com/stablyai/orca>、<https://github.com/pingdotgg/t3code>、<https://github.com/herdrdev/herdr>、
  <https://github.com/multica-ai/multica>、<https://github.com/yetone/magpie>、<https://github.com/Louis-CFM/coucou>、
  <https://github.com/Atoll92/agent-standup>、<https://github.com/gastownhall/gastown>、
  <https://github.com/open-multi-agent/open-multi-agent>、<https://github.com/OrchestratorInc/agent-orchestrator>、
  <https://github.com/mdiri-ai/SoduWork>、<https://github.com/naw103/foremerge>、<https://github.com/openbot-hub/openbot>、
  <https://github.com/paperclipai/paperclip>
