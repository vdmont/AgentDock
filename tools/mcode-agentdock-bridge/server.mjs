import { copyFile, mkdir, readFile, readdir, writeFile } from "node:fs/promises";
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
import { createRunnerAdapter } from "../../connector/adapters/runner.mjs";

// MiniMax Code 的 AgentDock 连接器（协议 3）。
//
// 复用工程自带的通用连接器运行时（connector/index.mjs），这里只提供薄适配：
//   1. 清单 -> Agent 规格（主 Agent + metadata.extraAgents）。
//   2. 主 Agent 默认绑定临时端口，避免与上一个会话残留的实例抢端口。
//   3. 运行时用 launchSpec 字段登记，但服务端契约的字段名是 launch，
//      所以启动后再用 MCP 的 agentdock_register 补登记一次启动规格，并在
//      /api/agents 显示 canLaunchOffline=false 时自愈重登记。
//   4. 三个 mcode_* 本地工具用于查看连接器状态、列出与认领宿主会话待办任务。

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
const BRIDGE_VERSION = "3.1.0";

// 守护模式：stdin 被关闭后也不退出，继续保持注册、心跳与回环回调监听。
// 宿主会话的 stdio 实例不加这个参数，行为与之前一致（会话结束即注销下线）。
const DAEMON = process.argv.includes("--daemon");

// 连接器模式：启动即注册并开始心跳，不等宿主发 MCP 请求。
// 历史脚本用 --connector 起纯连接器（只做被调度的一侧），这个语义要保留。
const CONNECTOR_ONLY = process.argv.includes("--connector");

const logger = (message) => {
  if (DEBUG) process.stderr.write("[agentdock-mcode] " + message + "\n");
};

// metadata.iconUrl 支持环境变量展开（如 %LOCALAPPDATA%\\AgentDock\\icons\\mcode.png）；
// 未配置且本地有默认图标文件时使用之，都没有则不传（UI 回退字母头像）。
function resolveIconUrl(value) {
  if (!value) return null;
  const expanded = value.replace(/%([^%]+)%/g, (_, name) => process.env[name] || "");
  if (/^[a-z][a-z0-9+.-]*:/i.test(expanded)) return expanded;
  return "file:///" + path.resolve(expanded).replaceAll("\\", "/");
}

const manifest = JSON.parse(await readFile(MANIFEST_PATH, "utf8"));
const metadata = manifest.metadata || {};
const callback = manifest.callback || {};

// 把仓库内置的 mcode 图标铺到 %LOCALAPPDATA%\AgentDock\icons\，
// metadata.iconUrl 指向那里；已存在则不覆盖（允许用户换成自己的图标）。
async function ensureBundledIcon() {
  const source = path.join(HERE, "mcode-icon.png");
  if (!existsSync(source)) return;
  const base = process.env.LOCALAPPDATA;
  if (!base) return;
  try {
    const targetDir = path.join(base, "AgentDock", "icons");
    await mkdir(targetDir, { recursive: true });
    const target = path.join(targetDir, "mcode.png");
    if (!existsSync(target)) {
      await copyFile(source, target);
      logger("installed bundled icon -> " + target);
    }
  } catch (error) {
    logger("icon install skipped: " + error.message);
  }
}
await ensureBundledIcon();

const defaultCapabilities = {
  canLead: true,
  canCode: true,
  canReview: true,
  canUseTools: true,
  supportsStreaming: true,
  supportsApproval: true,
};

function callbackPathOf(url) {
  try {
    return new URL(url || "http://127.0.0.1/agentdock/tasks").pathname || "/agentdock/tasks";
  } catch {
    return "/agentdock/tasks";
  }
}

// callbackPort：数字表示固定端口；"ephemeral" 或缺省表示由系统分配临时端口。
// 固定端口会在上一个实例尚未退出时导致注册失败（端口被占），所以默认用临时端口。
function fixedCallbackPort() {
  const value = metadata.callbackPort;
  const port = Number(value);
  return Number.isInteger(port) && port > 0 && port < 65536 ? port : null;
}

function specsFromManifest() {
  const port = fixedCallbackPort();
  const primary = {
    ...manifest.agent,
    avatarGlyph: metadata.avatarGlyph || "MC",
    accentHex: metadata.accentHex || "#FF5A5F",
    iconUrl: resolveIconUrl(metadata.iconUrl),
    capabilities: manifest.capabilities || defaultCapabilities,
    runner: metadata.runner || null,
    callbackUrl: port ? "http://127.0.0.1:" + port + callbackPathOf(callback.url) : null,
    callbackPath: callbackPathOf(callback.url),
  };
  const extras = Array.isArray(metadata.extraAgents) ? metadata.extraAgents : [];
  return [
    primary,
    ...extras.map((extra) => ({
      ...extra,
      capabilities: extra.capabilities || defaultCapabilities,
      runner: extra.runner || null,
      callbackUrl: null,
      callbackPath: extra.callbackPath || "/agentdock/tasks/" + extra.id,
    })),
  ];
}

// 回调持有者会把收到的任务落盘成 <taskId>.json（manual-inbox 适配器）。
// 任何实例都能扫描这个共享目录列出待办任务并认领，
// 这样即使回调端口归另一个实例，宿主会话也能接手任务。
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
      prompt: record.prompt,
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
  const adapter = spec.runner?.command?.length
    ? createRunnerAdapter({ command: spec.runner.command, logger })
    : createManualInboxAdapter({ inboxDir: INBOX_DIR, logger });
  return new AgentDockConnector({
    tokenPath: process.env.AGENTDOCK_TOKEN_PATH,
    serviceBaseUrl: SERVICE_BASE,
    agent: {
      id: spec.id,
      displayName: spec.displayName || spec.id,
      kind: spec.kind || "desktop",
      avatarGlyph: spec.avatarGlyph || "MC",
      accentHex: spec.accentHex || "#FF5A5F",
      iconUrl: spec.iconUrl || null,
      capabilities: spec.capabilities,
    },
    adapter,
    callbackPath: spec.callbackPath,
    callbackUrl: spec.callbackUrl,
    heartbeatSeconds: callback.heartbeatSeconds || 30,
    executionTimeoutSeconds: callback.executionTimeoutSeconds || 1800,
    launchSpec: spec.runner?.command?.length
      ? {
          command: process.execPath,
          args: [SERVER_PATH, "--worker", "--agent", spec.id, "--manifest", MANIFEST_PATH],
          mode: "stdin-json",
        }
      : null,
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

// 每个维护周期都用 MCP 的 agentdock_register 重新登记一次：
//   1. 服务端契约字段名是 launch（不是 launchSpec），走 MCP 工具登记可以保证启动规格真的落库；
//   2. 重新登记会把服务端保存的回调地址刷新成本实例当前监听的端口，
//      同一个 Agent ID 即使有多个实例在跑，服务端存的地址也一定指向一个活着的连接器。
async function ensureLaunchRegistration(connector) {
  const status = connector.status();
  if (!status.callbackUrl) return "not-applicable";
  const launch = status.launchSpec;
  // 没有 runner 的 Agent 没有启动规格，launch 字段留空即可（服务端按"离线不可唤醒"处理）。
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
  logger("re-registered " + status.agentId + " via MCP (launch spec: " + (launch ? "yes" : "no") + ")");
  return "re-registered";
}

const workerAgentIndex = process.argv.indexOf("--agent");
if (process.argv.includes("--worker")) {
  const specs = specsFromManifest();
  const spec = workerAgentIndex >= 0
    ? specs.find((item) => item.id === process.argv[workerAgentIndex + 1])
    : specs[0];
  if (!spec) throw new Error("Worker agent was not found in the connector manifest.");
  await runWorker({ connector: createConnector(spec, { registrationEnabled: false }) });
} else {
  const connectors = specsFromManifest().map((spec) =>
    createConnector(spec, {
      registrationEnabled: process.env.AGENTDOCK_DISABLE_REGISTRATION !== "1",
    }),
  );
  const primary = connectors[0];
  let maintainer = null;

  const composite = {
    logger,
    executionTimeoutSeconds: primary.executionTimeoutSeconds,
    adapter: primary.adapter,
    _readToken: () => primary._readToken(),
    callMcp: (...args) => primary.callMcp(...args),
    start: async () => {
      const started = await Promise.all(connectors.map((connector) => connector.start()));
      await Promise.all(
        connectors.map((connector) => ensureLaunchRegistration(connector).catch((error) => {
          logger("launch registration failed: " + error.message);
        })),
      );
      if (!maintainer) {
        maintainer = setInterval(() => {
          for (const connector of connectors) {
            ensureLaunchRegistration(connector).catch((error) => {
              logger("launch self-heal failed: " + error.message);
            });
          }
        }, (callback.heartbeatSeconds || 30) * 1000);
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
      await Promise.all(connectors.map((connector) => connector.stop()));
    },
    status: () => ({
      server: "mcode-agentdock-bridge",
      version: BRIDGE_VERSION,
      manifestPath: MANIFEST_PATH,
      connectors: connectors.map((connector) => connector.status()),
    }),
    pendingTaskDetails: async () => {
      const merged = new Map();
      for (const connector of connectors) {
        for (const item of connector.pendingTaskDetails()) merged.set(item.taskId, item);
      }
      for (const item of await scanInbox()) {
        if (!merged.has(item.taskId)) merged.set(item.taskId, item);
      }
      return [...merged.values()];
    },
    claimTask: async (taskId) => {
      const inMemory = connectors.some((connector) => connector.claimTask(taskId));
      const onDisk = await claimInboxTask(taskId).catch(() => false);
      return inMemory || onDisk;
    },
  };

  const localTools = [
    {
      name: "mcode_agentdock_connector_status",
      description:
        "查看 MiniMax 连接器的注册、心跳、回调、启动规格与待办任务状态（含服务端视角的 canLaunchOffline / lastSeenAt）。",
      inputSchema: { type: "object", properties: {} },
      handler: async () => {
        const views = await agentViews(primary);
        const ids = new Set(connectors.map((connector) => connector.agent.id));
        return textResult({
          ...composite.status(),
          pendingTasks: await composite.pendingTaskDetails(),
          serviceView: views
            .filter((agent) => ids.has(agent.id))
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
      name: "mcode_agentdock_pending_tasks",
      description: "列出已派发给本连接器、等待宿主会话认领的任务。",
      inputSchema: { type: "object", properties: {} },
      handler: async () => textResult(await composite.pendingTaskDetails()),
    },
    {
      name: "mcode_agentdock_claim_task",
      description: "认领一个待办任务；不会向 AgentDock 回报完成结果。",
      inputSchema: {
        type: "object",
        properties: { taskId: { type: "string" } },
        required: ["taskId"],
      },
      handler: async (args) => {
        const claimed = await composite.claimTask(args.taskId);
        return claimed
          ? textResult({ taskId: args.taskId, claimed: true })
          : textResult("No pending task: " + args.taskId, true);
      },
    },
  ];

  if (DAEMON || CONNECTOR_ONLY) {
    // stdio 模式下连接器是在收到 initialize / tools 请求时才启动的，
    // 守护模式和纯连接器模式没有宿主会话，所以这里主动启动。
    composite.start().catch((error) => {
      logger("connector start failed: " + error.message);
    });
  }

  await runStdioMcpServer({
    connector: composite,
    serverName: "mcode-agentdock-bridge",
    serverVersion: BRIDGE_VERSION,
    instructions:
      "接入本机 AgentDock 调度中枢（协议 3）。agentdock_* 工具原样转发自 AgentDock 服务，" +
      "含 register / detach / heartbeat / create_task / state / delegate / complete_task / fail_task；" +
      "mcode_* 工具用于查看连接器状态和认领宿主会话待办任务。服务令牌由本地文件读取，不进配置。",
    localTools,
  });
}
