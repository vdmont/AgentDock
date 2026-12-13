# AgentDock Connector Core

`connector/` 是 AgentDock 的通用连接器运行时。它把每个 Agent 桥接都要重复实现的协议逻辑集中在一个地方：

- 本地令牌读取与认证；
- stdio MCP ↔ AgentDock HTTP MCP 转发；
- Agent 注册、心跳、离线保留；
- 本机回环任务回调；
- 回调载荷校验、去重、超时与取消；
- 进度、完成、失败回报；
- 一次性 `stdin-json` worker 模式；
- 通用连接器状态工具。

具体 Agent 只需要实现一个薄适配器：

```js
export const adapter = {
  async *execute(payload, { signal, token }) {
    yield { type: "progress", text: "starting" };
    // 调用目标 Agent，并修改 payload.workspacePath
    yield { type: "completed", summary: "done" };
  },
};
```

## 目录

- `index.mjs`：通用连接器、MCP 桥接和 worker 运行时。
- `adapters/codex.mjs`：Codex CLI 适配器。
- `adapters/manual-inbox.mjs`：桌面 Agent 人工会话待办适配器。
- `adapters/runner.mjs`：通用命令 runner 适配器。
- `selftest.mjs`：真实 AgentDock 服务端到端自检。

## 使用方式

```js
import { AgentDockConnector, runStdioMcpServer } from "./index.mjs";
import { createCodexAdapter } from "./adapters/codex.mjs";

const connector = new AgentDockConnector({
  agent: {
    id: "my-agent",
    displayName: "My Agent",
    kind: "cli",
    avatarGlyph: "MA",
    accentHex: "#6366F1",
    // 可选：图标地址（http/https/file 绝对地址）。
    // 规则：必须是宿主软件本身的"真实图标"——从安装的 exe 提取
    // （connector/vendor-icon.mjs：卸载表/开始菜单定位 exe → SHDefExtractIcon 取 256px）
    // 或官方资源；禁止手绘或生成图标；未提供时回退字母头像。
    iconUrl: "file:///C:/Program Files/MyAgent/myagent.exe",
    capabilities: {
      canLead: true,
      canCode: true,
      canReview: true,
      canUseTools: true,
      supportsStreaming: true,
      supportsApproval: true,
    },
  },
  adapter: createCodexAdapter(),
  launchSpec: {
    command: process.execPath,
    args: ["./worker.mjs"],
    mode: "stdin-json",
  },
});

await runStdioMcpServer({ connector });
```

## 退出行为

连接器正常退出时调用 `detach`，不会删除注册记录。AgentDock 会保留：

- 最近回调地址；
- 心跳与最后挂载时间；
- 离线启动规格；
- Agent 能力和身份。

只有用户显式调用 `unregister` 才会删除记录。

## Worker 协议

AgentDock 离线唤醒时启动 `launchSpec.command`，通过 stdin 发送 `RemoteTaskPayload`。worker 逐行输出：

```json
{"type":"progress","text":"正在执行"}
{"type":"completed","summary":"完成总结"}
```

或：

```json
{"type":"failed","error":"失败原因"}
```

退出码 0 但没有非空 `completed` 事件仍视为失败。
