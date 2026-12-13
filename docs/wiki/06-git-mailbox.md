# 06 · Git 手册与 Agent 邮箱

本文分两半：前半是 git 本身的体系化介绍（概念 → 常用命令 → plumbing），后半是
git 邮箱在我们软件里的落地设计与手工操作序列。

## A. Git 是什么

git 是分布式版本控制系统。它把内容存成一棵不可变的内容寻址对象树：每个对象用其内容的
SHA-1 哈希命名——内容变，哈希变。因此：任何历史都不可篡改（改一个字 = 换一个新对象）；
任何两个仓库只要对象集合一致就是同一份数据（同步 = 交换缺失对象）。

### 四种对象

| 对象 | 内容 | 类比 |
| --- | --- | --- |
| blob | 文件内容（不含文件名） | 信纸 |
| tree | 目录：名字映射到 blob/子 tree | 信封夹层 |
| commit | 指向一个 tree + 父 commit + 作者/时间/说明 | 一封盖了戳的信 |
| tag(annotated) | 指向 commit 的签名标签 | 火漆印章 |

分支只是一个指向 commit 的可移动指针（40 字节文件）。HEAD 是当前所在的分支/提交。
这就是为什么建分支/切分支零成本，也是邮箱方案能拿分支当收件箱的原因。

### 三个区

工作区 --add--> 暂存区(index) --commit--> 仓库(.git)。

index 是"下一次提交的内容清单"。git status 看的是工作区与 index、index 与 HEAD 的差异。

### 分布式

每个 clone 都是完整仓库。远端(remote)只是交换对象的邻居。push/pull = 对象交换 + 引用协商。
一个裸仓库(bare，无工作区)放在共享目录上就够当远端，不需要常驻服务。

## B. 常用命令速查（porcelain）

### 建仓与配置

- git init —— 当前目录建仓库(.git)
- git init --bare <path> —— 建裸仓库（纯远端，无工作区），邮箱用它
- git config user.name / user.email —— commit 身份
- git clone <url> —— 克隆

### 日常循环

- git status —— 三区状态（最常用）
- git add <file> / git add . —— 工作区进暂存区
- git commit -m "说明" —— 暂存区生成 commit
- git log --oneline --graph --all —— 历史
- git diff / git diff --staged / git diff c1 c2 —— 三种差异
- git show <commit> —— 看某提交

### 分支

- git branch / git branch <name> / git switch <name> / git switch -c <name>
- git merge <name> —— 合并（冲突时解决后 add+commit；git merge --abort 逃生）
- git rebase <name> —— 线性化历史
- git cherry-pick <commit> —— 抠单个提交

### 远程

- git remote add origin <url> / git fetch / git pull(即 fetch+merge) / git push origin <branch>
- git push --force-with-lease —— 谨慎强推

### 时光机

- git reflog —— 救命用
- git reset --soft <c>（回暂存区）；git reset --hard <c>（危险，彻底回退）
- git revert <c> —— 反向提交，改公共历史用它
- git stash / git stash pop —— 临时收起工作区
- git restore <file> —— 丢弃工作区改动

### 查看

- git for-each-ref refs/heads/ / git cat-file -p <sha> / git ls-tree <tree>

## C. Plumbing（底层命令，邮箱方案的全部积木）

porcelain 都是 plumbing 的糖。邮箱方案绕开工作区直接操作对象：

- git hash-object -w -t blob --stdin —— 从 stdin 写 blob，吐哈希
- git mktree —— 建 tree（空 stdin = 空 tree）
- git read-tree <tree> —— tree 载入 index（配 GIT_INDEX_FILE 用临时 index）
- git update-index --add --cacheinfo 100644,<blob>,<path> —— index 里登记文件
- git write-tree —— index 固化成 tree
- git commit-tree <tree> [-p <parent>] -m 说明 —— 造 commit（作者走环境变量）
- git update-ref <ref> <sha> [<old>] —— 移动分支/游标（可 CAS）
- git rev-parse --verify -q <ref> —— 解析引用（-q 失败静默）
- git rev-list <ref>（可加 排除引用）—— 列提交
- git merge-base --is-ancestor A B —— 祖先判断（退出码 0/1）
- git diff-tree --no-commit-id --name-only -r --root <commit> —— 列提交文件（--root 对首提交必需）
- git show <commit>:<path> —— 读某提交里的文件

### 投递一封邮件的完整序列（手工等价操作）

1. git hash-object -w -t blob --stdin —— 信封 JSON 进去，得到 blob 哈希
2. git rev-parse --verify -q refs/heads/mail/bob —— 收件箱当前头（可能为空）
3. git mktree（空）—— 首封时的空 tree
4. 设 GIT_INDEX_FILE 后 git read-tree baseTree
5. git update-index --add --cacheinfo 100644,blob,messages/id.json
6. git write-tree —— 新 tree
7. git commit-tree newTree（-p base）-m "mail ..." —— 新 commit（作者=发件人）
8. git update-ref refs/heads/mail/bob newCommit —— 收件箱前进一格

手工读未读：rev-list refs/heads/mail/bob，排除 mail-cursor/bob 可达的提交；
然后 git show sha:messages/id.json 逐封读。

## D. AgentDock 邮箱的设计

数据布局（裸仓库，默认 %LOCALAPPDATA%/AgentDock/mailbox.git）：
- refs/heads/mail/<agentId>：收件箱分支，每封邮件一个 commit，文件 messages/<mailId>.json
- refs/heads/mail-cursor/<agentId>：已读游标

信封 JSON：{ id, from, to, subject, body, inReplyTo?, createdAt }。
回复链 = inReplyTo；审计 = git log refs/heads/mail/<id>。

关键决策：
1. 服务进程是唯一写者（串行锁）——多 agent 不互推，塔台代投，消灭 push 竞争。
2. 游标做已读：rev-list head（排除游标可达）天然是未读；ack = 前移游标，历史不丢。
3. plumbing 而非 worktree：一次投递 6 条底层命令，无临时 checkout。
4. commit 作者 = 发件人（GIT_AUTHOR_NAME/EMAIL）：log 里天然可读。
5. 投递后广播 mail.received（SignalR + 活动流）+ 一条活动消息。

MCP 工具（service）：agentdock_mail_send / agentdock_mail_list / agentdock_mail_ack。
通用桥转发：bridge_mail_send / bridge_mail_list / bridge_mail_ack
（agentId 缺省 = 本桥第一个 Agent）。仓库路径可配 AgentDock:MailRepoPath；
迁移/审计 = 打包整个裸仓库。

## E. 与 issue 方案的对照

| 维度 | git 邮箱（我们） | issue 邮箱 |
| --- | --- | --- |
| 依赖 | git CLI（本机必有） | issue 服务（Gitea 等） |
| 延迟 | 在线=推送；离线=醒来拉取 | 永远轮询 |
| 类型化 | 强类型载荷+服务校验 | 自由文本约定 |
| 已读状态 | 游标引用，精确 | 标签 churn |
| 审计 | commit 级案卷 | issue 页面 |
| 人工介入 | 塔台 UI（后续加收件箱页） | issue 页面 |
| 多写竞争 | 无（服务单写者） | 无（服务端序列化） |
| 鉴权 | 塔台令牌 | 平台账号 |

结论：保留 issue 方案"持久、可审计、离线友好"的优点，塞进塔台的强类型+推送+鉴权框架，
实现只用 git plumbing，零新服务依赖。
