import { readFile, readdir, writeFile, mkdir, copyFile } from "node:fs/promises";
import { existsSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import {
  AgentDockConnector,
  runStdioMcpServer,
  runWorker,
  textResult,
} from "../../connector/index.mjs";
import { createManualInboxAdapter } from "../../connector/adapters/manual-inbox.mjs";

// DeepSeek Harness 的 AgentDock 连接器。
//
// 与 tools/mcode-agentdock-bridge 同一套协议 3 模式：
//   1. stdio MCP 服务器：DSH 通过配置型 MCP bundle 把它挂进会话，
//      会话内出现 mcp__agentdock__* 工具（agentdock_* 原样转发自 AgentDock 服务，
//      外加 dsh_* 待办认领工具）。
//   2. 连接器部分：向 AgentDock 注册 "DeepSeek Harness" Agent，心跳保活，
//      本机回环回调接收塔台派发的任务，落盘到 tasks-inbox 等待会话认领。
//   3. --worker 模式：离线唤醒的一次性 worker，把派发载荷写进收件箱。
//
// 环境变量：
//   AGENTDOCK_MANIFEST            清单路径（默认同目录 agentdock.connector.json）
//   AGENTDOCK_INBOX               收件箱目录（默认同目录 tasks-inbox）
//   AGENTDOCK_SERVICE_BASE_URL    服务地址（默认 http://127.0.0.1:18765）
//   AGENTDOCK_BRIDGE_DEBUG=1      输出调试日志到 stderr
//   AGENTDOCK_DISABLE_REGISTRATION=1   只起 MCP 服务器，不注册

const HERE = path.dirname(fileURLToPath(import.meta.url));
const SERVER_PATH = fileURLToPath(import.meta.url);
const manifestArgIndex = process.argv.indexOf("--manifest");
const MANIFEST_PATH =
  (manifestArgIndex >= 0 && process.argv[manifestArgIndex + 1]) ||
  process.env.AGENTDOCK_MANIFEST ||
  path.join(HERE, "agentdock.connector.json");
const INBOX_DIR = process.env.AGENTDOCK_INBOX || path.join(HERE, "tasks-inbox");
const SERVICE_BASE = (process.env.AGENTDOCK_SERVICE_BASE_URL || "http://127.0.0.1:18765").replace(/\/+$/, "");
const DEBUG = process.env.AGENTDOCK_BRIDGE_DEBUG === "1";
const BRIDGE_VERSION = "1.0.0";

// 守护模式：stdin 关闭后继续注册、心跳、收任务（适合常驻塔台节点）。
const DAEMON = process.argv.includes("--daemon");
// 纯连接器模式：不开 MCP 服务器，只注册收任务。
const CONNECTOR_ONLY = process.argv.includes("--connector");

const logger = (message) => {
  if (DEBUG) process.stderr.write("[agentdock-dsh] " + message + "\n");
};

const manifest = JSON.parse(await readFile(MANIFEST_PATH, "utf8"));
const metadata = manifest.metadata || {};
const callback = manifest.callback || {};

// 把仓库内置的 DSH 图标铺到 %LOCALAPPDATA%\AgentDock\icons\，
// metadata.iconUrl 指向那里；已存在则不覆盖（允许用户换自己的图标）。
async function ensureBundledIcon() {
  const source = path.join(HERE, "dsh-icon.png");
  if (!existsSync(source)) return;
  const base = process.env.LOCALAPPDATA;
  if (!base) return;
  try {
    const targetDir = path.join(base, "AgentDock", "icons");
    await mkdir(targetDir, { recursive: true });
    const target = path.join(targetDir, "dsh.png");
    if (!existsSync(target)) {
      await copyFile(source, target);
      logger("installed bundled icon -> " + target);
    }
  } catch (error) {
    logger("icon install skipped: " + error.message);
  }
}
await ensureBundledIcon();

// metadata.iconUrl 支持环境变量展开（如 %LOCALAPPDATA%\AgentDock\icons\dsh.png）。
function resolveIconUrl(value) {
  if (!value) return null;
  const expanded = value.replace(/%([^%]+)%/g, (_, name) => process.env[name] || "");
  if (/^[a-z][a-z0-9+.-]*:/i.test(expanded)) return expanded;
  return "file:///" + path.resolve(expanded).replaceAll("\\", "/");
}

function callbackPathOf(url) {
  try {
    return new URL(url || "http://127.0.0.1/agentdock/tasks").pathname || "/agentdock/tasks";
  } catch {
    return "/agentdock/tasks";
  }
}

// callbackPort：数字表示固定端口；"ephemeral" 或缺省表示由系统分配临时端口。
function fixedCallbackPort() {
  const value = metadata.callbackPort;
  const port = Number(value);
  return Number.isInteger(port) && port > 0 && port < 65536 ? port : null;
}

const defaultCapabilities = {
  canLead: true,
  canCode: true,
  canReview: true,
  canUseTools: true,
  supportsStreaming: true,
  supportsApproval: true,
};

function specFromManifest() {
  const port = fixedCallbackPort();
  return {
    ...manifest.agent,
    avatarGlyph: metadata.avatarGlyph || "DS",
    accentHex: metadata.accentHex || "#4D6BFE",
    iconUrl: resolveIconUrl(metadata.iconUrl),
    capabilities: manifest.capabilities || defaultCapabilities,
    callbackUrl: port ? "http://127.0.0.1:" + port + callbackPathOf(callback.url) : null,
    callbackPath: callbackPathOf(callback.url),
  };
}

// 回调收到的任务落盘成 <taskId>.json；会话用 dsh_agentdock_* 工具认领并回报。
async function scanInbox() {
  let names = [];
  try {
    names = await readdir(INBOX_DIR);
  } catch {
    return [];
  }
  const items = [];
  for (const name of names) {
    if (!name.endsWith(".json")) continue;
    let record = null;
    try {
      record = JSON.parse(await readFile(path.join(INBOX_DIR, name), "utf8"));
    } catch {
      continue;
    }
    if (!record || record.claimed) continue;
    items.push({
      taskId: record.taskId,
      agentId: record.agentId,
      role: record.role,
      workspacePath: record.workspacePath,
      repositoryPath: record.repositoryPath,
      prompt: record.prompt,
      progressUrl: record.progressUrl,
      completeUrl: record.completeUrl,
      failureUrl: record.failureUrl,
      receivedAt: record.receivedAt,
      claimed: false,
      source: "inbox",
    });
  }
  return items;
}

async function claimInboxTask(taskId) {
  const file = path.join(INBOX_DIR, taskId + ".json");
  let record = null;
  try {
    record = JSON.parse(await readFile(file, "utf8"));
  } catch {
    return false;
  }
  record.claimed = true;
  record.claimedAt = new Date().toISOString();
  await writeFile(file, JSON.stringify(record, null, 2), "utf8");
  return true;
}

function createConnector(spec, { registrationEnabled = true } = {}) {
  return new AgentDockConnector({
    tokenPath: process.env.AGENTDOCK_TOKEN_PATH,
    serviceBaseUrl: SERVICE_BASE,
    agent: {
      id: spec.id,
      displayName: spec.displayName || spec.id,
      kind: spec.kind || "harness",
      avatarGlyph: spec.avatarGlyph || "DS",
      accentHex: spec.accentHex || "#4D6BFE",
      iconUrl: spec.iconUrl || null,
      capabilities: spec.capabilities,
    },
    adapter: createManualInboxAdapter({ inboxDir: INBOX_DIR, logger }),
    callbackPath: spec.callbackPath,
    callbackUrl: spec.callbackUrl,
    heartbeatSeconds: callback.heartbeatSeconds || 15,
    executionTimeoutSeconds: callback.executionTimeoutSeconds || 1800,
    launchSpec: {
      command: process.execPath,
      args: [SERVER_PATH, "--worker", "--manifest", MANIFEST_PATH],
      mode: "stdin-json",
    },
    registrationEnabled,
    version: BRIDGE_VERSION,
    logger,
  });
}

async function agentViews(connector) {
  try {
    const token = await connector._readToken();
    const response = await fetch(SERVICE_BASE + "/api/agents", {
      headers: { "X-AgentDock-Token": token },
    });
    if (!response.ok) return [];
    return await response.json();
  } catch (error) {
    logger("agent view failed: " + error.message);
    return [];
  }
}

// 每个维护周期用 MCP agentdock_register 重登记一次，保证服务端保存
// launch 启动规格且回调地址指向活着的实例（与 mcode 桥相同的自愈策略）。
async function ensureLaunchRegistration(connector) {
  const status = connector.status();
  if (!status.callbackUrl) return "not-applicable";
  const launch = status.launchSpec;
  await connector.callMcp(
    "tools/call",
    {
      name: "agentdock_register",
      arguments: {
        agentId: status.agentId,
        displayName: connector.agent.displayName,
        kind: connector.agent.kind,
        avatarGlyph: connector.agent.avatarGlyph,
        accentHex: connector.agent.accentHex,
        iconUrl: connector.agent.iconUrl || null,
        callbackUrl: status.callbackUrl,
        canLead: connector.agent.capabilities.canLead,
        canCode: connector.agent.capabilities.canCode,
        canReview: connector.agent.capabilities.canReview,
        canUseTools: connector.agent.capabilities.canUseTools,
        supportsStreaming: connector.agent.capabilities.supportsStreaming,
        supportsApproval: connector.agent.capabilities.supportsApproval,
        heartbeatSeconds: status.heartbeatSeconds,
        executionTimeoutSeconds: status.executionTimeoutSeconds,
        launchCommand: launch ? launch.command : null,
        launchArgsJson: launch ? JSON.stringify(launch.args || []) : null,
        launchWorkingDirectory: launch && launch.workingDirectory ? launch.workingDirectory : "",
        launchMode: launch && launch.mode ? launch.mode : "stdin-json",
      },
    },
    1,
  );
  logger("re-registered " + status.agentId + " via MCP");
  return "re-registered";
}

const workerAgentIndex = process.argv.indexOf("--agent");
if (process.argv.includes("--worker")) {
  const spec = specFromManifest();
  await runWorker({ connector: createConnector(spec, { registrationEnabled: false }) });
} else {
  const connector = createConnector(specFromManifest(), {
    registrationEnabled: process.env.AGENTDOCK_DISABLE_REGISTRATION !== "1",
  });
  let maintainer = null;

  const composite = {
    logger,
    executionTimeoutSeconds: connector.executionTimeoutSeconds,
    adapter: connector.adapter,
    _readToken: () => connector._readToken(),
    callMcp: (...args) => connector.callMcp(...args),
    start: async () => {
      const started = await connector.start();
      await ensureLaunchRegistration(connector).catch((error) => {
        logger("launch registration failed: " + error.message);
      });
      if (!maintainer) {
        maintainer = setInterval(() => {
          ensureLaunchRegistration(connector).catch((error) => {
            logger("launch self-heal failed: " + error.message);
          });
        }, (callback.heartbeatSeconds || 15) * 1000);
        maintainer.unref?.();
      }
      return started;
    },
    stop: async () => {
      if (DAEMON) {
        logger("stdin closed; daemon mode keeps the connector registered and heartbeating");
        return;
      }
      if (maintainer) {
        clearInterval(maintainer);
        maintainer = null;
      }
      await connector.stop();
    },
    status: () => ({
      server: "dsh-agentdock-bridge",
      version: BRIDGE_VERSION,
      manifestPath: MANIFEST_PATH,
      inboxDir: INBOX_DIR,
      connector: connector.status(),
    }),
    pendingTaskDetails: async () => {
      const merged = new Map();
      for (const item of connector.pendingTaskDetails()) merged.set(item.taskId, item);
      for (const item of await scanInbox()) {
        if (!merged.has(item.taskId)) merged.set(item.taskId, item);
      }
      return [...merged.values()];
    },
    claimTask: async (taskId) => {
      const inMemory = connector.claimTask(taskId);
      const onDisk = await claimInboxTask(taskId).catch(() => false);
      return inMemory || onDisk;
    },
  };

  const localTools = [
    {
      name: "dsh_agentdock_status",
      description:
        "查看 DeepSeek Harness 连接器的注册、心跳、回调、启动规格与待办任务状态（含服务端视角）。",
      inputSchema: { type: "object", properties: {} },
      handler: async () => {
        const views = await agentViews(connector);
        return textResult({
          ...composite.status(),
          pendingTasks: await composite.pendingTaskDetails(),
          serviceView: views
            .filter((agent) => agent.id === connector.agent.id)
            .map((agent) => ({
              id: agent.id,
              isAvailable: agent.isAvailable,
              canLaunchOffline: agent.canLaunchOffline,
              lastSeenAt: agent.lastSeenAt,
            })),
        });
      },
    },
    {
      name: "dsh_agentdock_pending_tasks",
      description: "列出塔台派发给 DeepSeek Harness、等待本会话认领的任务。",
      inputSchema: { type: "object", properties: {} },
      handler: async () => textResult(await composite.pendingTaskDetails()),
    },
    {
      name: "dsh_agentdock_claim_task",
      description:
        "认领一个待办任务，返回完整任务载荷（提示词、工作区、进度/完成/失败回报地址）。认领只锁定任务，不回报结果。",
      inputSchema: {
        type: "object",
        properties: { taskId: { type: "string" } },
        required: ["taskId"],
      },
      handler: async (args) => {
        const claimed = await composite.claimTask(args.taskId);
        if (!claimed) {
          return textResult("No pending task: " + args.taskId, true);
        }
        const details = await composite.pendingTaskDetails();
        const claimedItem = details.find((item) => item.taskId === args.taskId) || null;
        if (claimedItem) claimedItem.claimed = true;
        return textResult(claimedItem ?? { taskId: args.taskId, claimed: true });
      },
    },
    {
      name: "dsh_agentdock_progress",
      description: "向塔台回报任务进展（会出现在活动流中）。",
      inputSchema: {
        type: "object",
        properties: {
          taskId: { type: "string" },
          text: { type: "string", description: "进展说明" },
        },
        required: ["taskId", "text"],
      },
      handler: async (args) => {
        const response = await composite.callMcp(
          "tools/call",
          {
            name: "agentdock_report_progress",
            arguments: { agentId: connector.agent.id, taskId: args.taskId, text: args.text },
          },
          null,
          15_000,
        );
        return response ?? textResult({ ok: true });
      },
    },
    {
      name: "dsh_agentdock_complete",
      description:
        "提交任务最终总结；AgentDock 会验证非空总结与真实文件变更后完成任务并进入合并流程。",
      inputSchema: {
        type: "object",
        properties: {
          taskId: { type: "string" },
          summary: { type: "string", description: "非空的最终总结，说明做了什么、改了哪些文件、验证结果" },
        },
        required: ["taskId", "summary"],
      },
      handler: async (args) => {
        const response = await composite.callMcp(
          "tools/call",
          {
            name: "agentdock_complete_task",
            arguments: { agentId: connector.agent.id, taskId: args.taskId, summary: args.summary },
          },
          null,
          30_000,
        );
        return response ?? textResult({ ok: true });
      },
    },
    {
      name: "dsh_agentdock_fail",
      description: "明确报告任务失败及原因。",
      inputSchema: {
        type: "object",
        properties: {
          taskId: { type: "string" },
          error: { type: "string" },
        },
        required: ["taskId", "error"],
      },
      handler: async (args) => {
        const response = await composite.callMcp(
          "tools/call",
          {
            name: "agentdock_fail_task",
            arguments: { agentId: connector.agent.id, taskId: args.taskId, error: args.error },
          },
          null,
          15_000,
        );
        return response ?? textResult({ ok: true });
      },
    },
  ];

  if (DAEMON || CONNECTOR_ONLY) {
    // 守护/纯连接器模式没有宿主会话驱动 stdio，主动启动。
    composite.start().catch((error) => {
      logger("connector start failed: " + error.message);
    });
  }

  await runStdioMcpServer({
    connector: composite,
    serverName: "dsh-agentdock-bridge",
    serverVersion: BRIDGE_VERSION,
    instructions:
      "DeepSeek Harness 与本机 AgentDock 塔台的桥接。agentdock_* 工具原样转发自 AgentDock 服务" +
      "（list_agents / create_task / delegate / state / wait_task / report_progress / complete_task / fail_task 等），" +
      "dsh_agentdock_* 工具用于认领塔台派给本会话的任务并回报进展与结果。" +
      "服务令牌由本地文件读取，不进配置、不进对话。",
    localTools,
  });
}
