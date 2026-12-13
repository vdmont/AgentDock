# AgentDock Repo Wiki

面向"新接手的 Agent"的知识库：读完这一组文档，你应当知道这个项目做了什么、每个文件干什么、
这台机器上有哪些既成事实与坑、以及如何构建/验证/发布。

## 阅读顺序

1. `00-overview.md` —— 项目是什么、当前架构、核心设计原则
2. `01-directory-map.md` —— 每个目录/文件干什么（找文件先看这里）
3. `02-build-and-release.md` —— 构建/测试/打包/发布/验证的**可直接执行**命令
4. `03-protocols.md` —— 注册协议 3、通用桥、图标管线、DSH 接入
5. `04-history.md` —— 时间线：我们做过哪些事、为什么这么决策、未决事项
6. `05-environment-notes.md` —— 本机既成事实 + DSH 沙箱的坑（**必读**，能省一小时）
7. `06-git-mailbox.md` —— git 手册（到操作说明级别）+ Agent 邮箱（MailStore）设计与手工操作

## 维护规则（对每个接手的 Agent 生效）

- 改了代码结构或协议，**必须**同步 `01-directory-map.md` 与 `03-protocols.md`。
- 每完成一个有意义的里程碑，在 `04-history.md` 追加一行（日期 + commit + 一句话）。
- 发现新的环境坑，追加到 `05-environment-notes.md`，不要让下一个 Agent 重踩。
- 文档用中文；命令与代码标识符保持原样。
