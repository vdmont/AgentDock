# AgentDock docs/wiki（人工维护部分）

这里只放**生成器产不出、也不该产**的人工事实：设计原则、可执行命令、时间线与决策、
本机环境坑、git 邮箱手册。

**代码结构 / 协议 / 模块职责请查 Repo Wiki 与知识卡片**（Qoder 生成，随仓库提交）：
`.qoder/repowiki/zh/content/`（Wiki 页面）与 `.qoder/repowiki/knowledge/zh/`（知识卡片）。
那两处是生成物，禁止手改——改内容在 Qoder 知识中心改，再重新导出。

## 阅读顺序

1. `00-overview.md` —— 项目是什么、当前架构、核心设计原则
2. `02-build-and-release.md` —— 构建/测试/打包/发布/验证的**可直接执行**命令
3. `04-history.md` —— 时间线：我们做过哪些事、为什么这么决策、未决事项
4. `05-environment-notes.md` —— 本机既成事实 + DSH 沙箱的坑（**必读**，能省一小时）
5. `06-git-mailbox.md` —— git 手册（到操作说明级别）+ Agent 邮箱（MailStore）设计与手工操作

## 已停止维护（仅作存档）

- `01-directory-map.md` —— 目录/文件地图，**已被 Repo Wiki 取代**
- `03-protocols.md` —— 协议与机制，**已被 Repo Wiki 取代**

这两篇不再随代码更新；与代码冲突时以代码和 Repo Wiki 为准。

## 维护规则（对每个接手的 Agent 生效）

- 每完成一个有意义的里程碑，在 `04-history.md` 追加一行（日期 + commit + 一句话）。
- 发现新的环境坑，追加到 `05-environment-notes.md`，不要让下一个 Agent 重踩。
- 改了代码结构或协议：**不再回写 01/03**，在 Qoder 里更新 Repo Wiki / 知识卡片并重新导出、
  提交 `.qoder/repowiki/`。
- 文档用中文；命令与代码标识符保持原样。
