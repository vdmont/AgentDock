# 当前问题（待认领）

> 供接手干活的 Agent 直接认领。修完请在本文件勾掉并提交；细节同时记在 `docs/wiki/04-history.md`。

（暂无待认领问题。）

## 已修（留档）

- [x] **P0 · 通用桥 `bridge_*` 工具全部 400：JSON-RPC request id 写死为 `null`** —— 2026-12-19 修

  - **现象**：`bridge_progress` / `bridge_complete` / `bridge_fail` / `bridge_mail_send` /
    `bridge_mail_list` / `bridge_mail_ack` 任一个都返回 `HTTP 400 … Request id must not be null`；
    转发的 `agentdock_*` 工具正常。认领任务后无法回报进展、完成、失败。
  - **根因**：`tools/bridge/server.mjs` 六处本地工具调服务端 MCP 时把 requestId 传成 `null`，
    MCP 规范要求 request id 是非 null 的字符串或数字。
  - **修法**（两层都做）：桥内改用 `nextRequestId()`；`connector/index.mjs` 的 `callMcp`
    对 `null` / `undefined` 兜底生成 id，覆盖所有调用方。
  - **顺带修掉**：`claimInboxTask` 在动态 import 之前调用了未导入的 `writeFile`，必抛
    ReferenceError 且被调用方吞掉——收件箱任务的 `claimed` 标记从未写回磁盘。
    `scanInbox` / `claimInboxTask` 已抽到 `tools/bridge/inbox.mjs`。
  - **验证**：`node --test tests/js/`（10 个全过）；对运行中的真实服务只读调用
    `agentdock_mail_list`，`id: null` 复现 400 / -32600，生成 id 返回 200。
