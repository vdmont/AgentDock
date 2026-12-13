import { readFile, readdir, mkdir } from "node:fs/promises";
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
import { createCodexAdapter } from "../../connector/adapters/codex.mjs";
import { extractVendorIcon, extractExeIcon, iconFileUrl } from "../../connector/vendor-icon.mjs";

// AgentDock 通用桥（magpie 式）：所有 Agent 共用这一个实现，差异全部是配置。
//
//   agents/*.json  —— 每个 Agent 一份纯配置（身份、图标关键词、执行方式、心跳）。
//   server.mjs     —— 唯一的代码：注册、心跳、图标自动提取、任务收发、MCP 工具面。
//
// 接入新 Agent = 在 agents/ 里加一个 JSON，不改任何代码。执行方式由
// connection.type 决定：
//   "inbox"  任务落 tasks-inbox/<agentId>/，宿主会话用 bridge_claim_task 认领
//   "runner" 连接器直接跑 connection.runner.command（离线唤醒也可用）
//   "codex"  Codex CLI 适配器（connector/adapters/codex.mjs）
//
// 环境变量：
//   AGENTDOCK_AGENTS            逗号分隔，只加载指定 id 的 Agent（宿主会话按需过滤）
//   AGENTDOCK_BRIDGE_DIR        本目录（默认取脚本所在目录）
//   AGENTDOCK_SERVICE_BASE_URL  服务地址（默认 http://127.0.0.1:18765）
//   AGENTDOCK_BRIDGE_DEBUG=1    stderr 调试日志
//   AGENTDOCK_DISABLE_REGISTRATION=1  只起 MCP 服务器，不注册

const HERE = path.dirname(fileURLToPath(import.meta.url));
const BRIDGE_DIR = process.env.AGENTDOCK_BRIDGE_DIR
  ? path.resolve(process.env.AGENTDOCK_BRIDGE_DIR)
  : HERE;
const AGENTS_DIR = path.join(BRIDGE_DIR, "agents");
const INBOX_ROOT = process.env.AGENTDOCK_INBOX || path.join(BRIDGE_DIR, "tasks-inbox");
const SERVICE_BASE = (process.env.AGENTDOCK_SERVICE_BASE_URL || "http://127.0.0.1:18765").replace(/\/+$/, "");
const DEBUG = process.env.AGENTDOCK_BRIDGE_DEBUG === "1";
const BRIDGE_VERSION = "1.1.0";

// 守护模式：stdin 关闭后继续注册、心跳、收任务（塔台常驻节点）。
const DAEMON = process.argv.includes("--daemon");
// 纯连接器模式：不开 MCP 服务器，只注册收任务。
const CONNECTOR_ONLY = process.argv.includes("--connector");
// worker 模式：离线唤醒的一次性 worker（stdin 收 RemoteTaskPayload）。
const WORKER = process.argv.includes("--worker");
const WORKER_AGENT_INDEX = process.argv.indexOf("--agent");

const logger = (message) => {
  if (DEBUG) process.stderr.write("[agentdock-bridge] " + message + "\n");
};

// metadata.iconUrl 支持环境变量展开（%VAR% 形式）。
function resolveIconUrl(value) {
  if (!value) return null;
  const expanded = value.replace(/%([^%]+)%/g, (_, name) => process.env[name] || "");
  if (/^[a-z][a-z0-9+.-]*:/i.test(expanded)) return expanded;
  return "file:///" + path.resolve(expanded).replaceAll("\\", "/");
}

// 头像原则：只用宿主软件本身的"真实图标"，不做任何手绘/生成图标。
// 解析顺序：metadata.iconUrl 显式覆盖（exe/png/ico/http 皆可，exe 会提取图标资源）
//   → metadata.iconKeywords 定位安装的软件并提取 → 都没有就不传，塔台回退字母头像。
async function resolveAgentIcon(spec) {
  const explicit = resolveIconUrl(spec.metadata?.iconUrl);
  if (explicit) {
    if (/\.exe$/i.test(explicit.replace(/^file:\/\/\//, "").replace(/\//g, "\\"))) {
      const local = explicit.replace(/^file:\/\/\//, "").replace(/\//g, "\\");
      const png = await extractExeIcon({ agentId: spec.id, exePath: local, logger });
      return png ? iconFileUrl(png) : null;
    }
    return explicit;
  }
  const extracted = await extractVendorIcon({
    agentId: spec.id,
    keywords: spec.metadata?.iconKeywords || [spec.displayName],
    logger,
  });
  return extracted ? iconFileUrl(extracted) : null;
}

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

function fixedCallbackPort(metadata) {
  const port = Number(metadata?.callbackPort);
  return Number.isInteger(port) && port > 0 && port < 65536 ? port : null;
}

async function loadAgentSpecs() {
  let names = [];
  try {
    names = await readdir(AGENTS_DIR);
  } catch (error) {
    throw new Error(`agents 目录不可读: ${AGENTS_DIR} (${error.message})`);
  }
  const wanted = (process.env.AGENTDOCK_AGENTS || "")
    .split(",").map((s) => s.trim()).filter(Boolean);
  const specs = [];
  for (const name of names.filter((n) => n.endsWith(".json")).sort()) {
    let manifest;
    try {
      manifest = JSON.parse(await readFile(path.join(AGENTS_DIR, name), "utf8"));
    } catch (error) {
      logger(`跳过 ${name}: ${error.message}`);
      continue;
    }
    const id = manifest.agent?.id;
    if (!id) {
      logger(`跳过 ${name}: 缺少 agent.id`);
      continue;
    }
    if (wanted.length && !wanted.includes(id)) continue;

    const metadata = manifest.metadata || {};
    const callback = manifest.callback || {};
    const port = fixedCallbackPort(metadata);
    const spec = {
      ...manifest.agent,
      avatarGlyph: metadata.avatarGlyph || manifest.agent.id.slice(0, 2).toUpperCase(),
      accentHex: metadata.accentHex || "#6366F1",
      iconUrl: null,
      iconKeywords: metadata.iconKeywords || null,
      metadata,
      capabilities: manifest.capabilities || defaultCapabilities,
      callbackUrl: port ? "http://127.0.0.1:" + port + callbackPathOf(callback.url) : null,
      callbackPath: callbackPathOf(callback.url),
      connection: manifest.connection || { type: "inbox" },
      callback: { ...callback },
      inboxDir: path.join(INBOX_ROOT, id),
    };
    spec.iconUrl = await resolveAgentIcon(spec);
    specs.push(spec);
  }
  if (specs.length === 0) {
    throw new Error("没有可加载的 Agent 配置（agents/*.json 为空或被 AGENTDOCK_AGENTS 过滤光）");
  }
  return specs;
}

function adapterFor(spec) {
  const type = spec.connection?.type || "inbox";
  if (type === "runner") {
    const command = spec.connection?.runner?.command;
    if (!command?.length) throw new Error(`${spec.id}: runner 模式缺少 connection.runner.command`);
    return createRunnerAdapter({ command, logger });
  }
  if (type === "codex") return createCodexAdapter({ logger });
  return createManualInboxAdapter({ inboxDir: spec.inboxDir, logger });
}

function createConnector(spec, { registrationEnabled = true } = {}) {
  const callback = spec.callback || {};
  const runner = spec.connection?.type === "runner" ? spec.connection?.runner : null;
  return new AgentDockConnector({
    tokenPath: process.env.AGENTDOCK_TOKEN_PATH,
    serviceBaseUrl: SERVICE_BASE,
    agent: {
      id: spec.id,
      displayName: spec.displayName || spec.id,
      kind: spec.kind || "agent",
      avatarGlyph: spec.avatarGlyph,
      accentHex: spec.accentHex,
      iconUrl: spec.iconUrl || null,
      capabilities: spec.capabilities,
    },
    adapter: adapterFor(spec),
    callbackPath: spec.callbackPath,
    callbackUrl: spec.callbackUrl,
    heartbeatSeconds: callback.heartbeatSeconds || 30,
    executionTimeoutSeconds: callback.executionTimeoutSeconds || 1800,
    // 离线唤醒：重新拉起本桥的 worker，把派发载荷交给同一个适配器处理。
    launchSpec: {
      command: process.execPath,
      args: [fileURLToPath(import.meta.url), "--worker", "--agent", spec.id],
      mode: "stdin-json",
    },
    registrationEnabled,
    version: spec.version || BRIDGE_VERSION,
    logger,
  });
}

// 回调收到的任务落盘成 <taskId>.json；宿主会话用 bridge_claim_task 认领并回报。
async function scanInbox(spec) {
  let names = [];
  try {
    names = await readdir(spec.inboxDir);
  } catch {
    return [];
  }
  const items = [];
  for (const name of names) {
    if (!name.endsWith(".json")) continue;
    let record = null;
    try {
      record = JSON.parse(await readFile(path.join(spec.inboxDir, name), "utf8"));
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
      receivedAt: record.receivedAt,
      claimed: false,
      source: "inbox",
    });
  }
  return items;
}

async function claimInboxTask(spec, taskId) {
  const file = path.join(spec.inboxDir, taskId + ".json");
  let record = null;
  try {
    record = JSON.parse(await readFile(file, "utf8"));
  } catch {
    return false;
  }
  record.claimed = true;
  record.claimedAt = new Date().toISOString();
  await writeFile(record, undefined).catch(() => {});
  try {
    const { writeFile: wf } = await import("node:fs/promises");
    await wf(file, JSON.stringify(record, null, 2), "utf8");
    return true;
  } catch {
    return false;
  }
}

// 维护周期里用 MCP agentdock_register 重登记：保证服务端保存 launch 启动规格，
// 且回调地址始终指向活着的实例（跨实例自愈）。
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

const includeAgent = (spec) => {
  const wanted = (process.env.AGENTDOCK_AGENTS || "").split(",").map((s) => s.trim()).filter(Boolean);
  return wanted.length === 0 || wanted.includes(spec.id);
};

const workerAgentIndex = WORKER_AGENT_INDEX;

if (WORKER) {
  const specs = await loadAgentSpecs();
  const spec = workerAgentIndex >= 0
    ? specs.find((item) => item.id === process.argv[workerAgentIndex + 1]) || specs[0]
    : specs[0];
  await runWorker({ connector: createConnector(spec, { registrationEnabled: false }) });
} else {
  const specs = await loadAgentSpecs();
  const connectors = specs.map((spec) =>
    createConnector(spec, {
      registrationEnabled: process.env.AGENTDOCK_DISABLE_REGISTRATION !== "1",
    }),
  );
  const byId = new Map(connectors.map((c) => [c.agent.id, c]));
  const primary = connectors[0];
  let maintainer = null;
  // taskId -> agentId：认领过的任务回报时自动路由，不要求调用方重复传。
  const claimedRoute = new Map();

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
        }, (primary.heartbeatSeconds || 30) * 1000);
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
      server: "agentdock-bridge",
      version: BRIDGE_VERSION,
      agentsDir: AGENTS_DIR,
      loaded: specs.map((spec) => spec.id),
      connectors: connectors.map((connector) => connector.status()),
    }),
    pendingTaskDetails: async (agentId) => {
      const merged = new Map();
      const targets = connectors.filter((c) => !agentId || c.agent.id === agentId);
      for (const connector of targets) {
        for (const item of connector.pendingTaskDetails()) {
          merged.set(item.taskId, { ...item, agentId: connector.agent.id });
        }
        const spec = specs.find((s) => s.id === connector.agent.id);
        for (const item of await scanInbox(spec)) {
          if (!merged.has(item.taskId)) merged.set(item.taskId, { ...item, agentId: connector.agent.id });
        }
      }
      return [...merged.values()];
    },
    claimTask: async (agentId, taskId) => {
      const connector = byId.get(agentId) || primary;
      const inMemory = connector.claimTask(taskId);
      const spec = specs.find((s) => s.id === connector.agent.id);
      const onDisk = spec ? await claimInboxTask(spec, taskId).catch(() => false) : false;
      if (inMemory || onDisk) claimedRoute.set(taskId, connector.agent.id);
      return inMemory || onDisk;
    },
    routeFor: (taskId, agentId) => agentId || claimedRoute.get(taskId) || primary.agent.id,
  };

  const localTools = [
    {
      name: "bridge_status",
      description: "查看桥接器与全部已加载 Agent 的注册、心跳、回调、启动规格与待办任务状态。",
      inputSchema: { type: "object", properties: {} },
      handler: async () => {
        const views = [];
        try {
          const token = await primary._readToken();
          const response = await fetch(SERVICE_BASE + "/api/agents", {
            headers: { "X-AgentDock-Token": token },
          });
          if (response.ok) views.push(...(await response.json()));
        } catch (error) {
          logger("agent view failed: " + error.message);
        }
        return textResult({
          ...composite.status(),
          pendingTasks: await composite.pendingTaskDetails(),
          serviceView: views
            .filter((agent) => byId.has(agent.id))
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
      name: "bridge_pending_tasks",
      description: "列出塔台派发、等待宿主会话认领的任务。单 Agent 桥不用传 agentId。",
      inputSchema: {
        type: "object",
        properties: { agentId: { type: "string", description: "可选，默认查全部已加载 Agent" } },
      },
      handler: async (args) => textResult(await composite.pendingTaskDetails(args?.agentId)),
    },
    {
      name: "bridge_claim_task",
      description: "认领一个待办任务，返回完整载荷（提示词、工作区、回报地址）。认领只锁定任务，不回报结果。",
      inputSchema: {
        type: "object",
        properties: {
          agentId: { type: "string", description: "多 Agent 桥必填或可省（单 Agent）" },
          taskId: { type: "string" },
        },
        required: ["taskId"],
      },
      handler: async (args) => {
        const agentId = args.agentId || composite.routeFor(args.taskId);
        const claimed = await composite.claimTask(agentId, args.taskId);
        if (!claimed) return textResult("No pending task: " + args.taskId, true);
        const details = (await composite.pendingTaskDetails(agentId))
          .find((item) => item.taskId === args.taskId) || null;
        if (details) details.claimed = true;
        return textResult(details ?? { taskId: args.taskId, claimed: true });
      },
    },
    {
      name: "bridge_progress",
      description: "向塔台回报任务进展（出现在活动流中）。",
      inputSchema: {
        type: "object",
        properties: {
          taskId: { type: "string" },
          text: { type: "string" },
          agentId: { type: "string", description: "可选；认领过的任务会自动路由" },
        },
        required: ["taskId", "text"],
      },
      handler: async (args) => {
        await composite.callMcp(
          "tools/call",
          {
            name: "agentdock_report_progress",
            arguments: {
              agentId: composite.routeFor(args.taskId, args.agentId),
              taskId: args.taskId,
              text: args.text,
            },
          },
          null,
          15_000,
        );
        return textResult({ ok: true });
      },
    },
    {
      name: "bridge_complete",
      description: "提交任务最终总结；AgentDock 校验非空总结与真实文件变更后完成任务并合并。",
      inputSchema: {
        type: "object",
        properties: {
          taskId: { type: "string" },
          summary: { type: "string" },
          agentId: { type: "string", description: "可选；认领过的任务会自动路由" },
        },
        required: ["taskId", "summary"],
      },
      handler: async (args) => {
        await composite.callMcp(
          "tools/call",
          {
            name: "agentdock_complete_task",
            arguments: {
              agentId: composite.routeFor(args.taskId, args.agentId),
              taskId: args.taskId,
              summary: args.summary,
            },
          },
          null,
          30_000,
        );
        return textResult({ ok: true });
      },
    },
    {
      name: "bridge_fail",
      description: "明确报告任务失败及原因。",
      inputSchema: {
        type: "object",
        properties: {
          taskId: { type: "string" },
          error: { type: "string" },
          agentId: { type: "string", description: "可选；认领过的任务会自动路由" },
        },
        required: ["taskId", "error"],
      },
      handler: async (args) => {
        await composite.callMcp(
          "tools/call",
          {
            name: "agentdock_fail_task",
            arguments: {
              agentId: composite.routeFor(args.taskId, args.agentId),
              taskId: args.taskId,
              error: args.error,
            },
          },
          null,
          15_000,
        );
        return textResult({ ok: true });
      },
    },
    {
      name: "bridge_mail_send",
      description:
        "给塔台上另一个 Agent 发持久邮件：存进 git 邮箱（每收件人一个分支，提交级审计），离线收件人醒来后可读；在线会收到 mail.received 推送。",
      inputSchema: {
        type: "object",
        properties: {
          toAgentId: { type: "string" },
          subject: { type: "string" },
          body: { type: "string" },
          inReplyTo: { type: "string", description: "可选：要回复的邮件 Id" },
          agentId: { type: "string", description: "可选：发件身份，默认本桥第一个 Agent" },
        },
        required: ["toAgentId", "subject", "body"],
      },
      handler: async (args) => {
        const fromAgentId = args.agentId || primary.agent.id;
        return await composite.callMcp(
          "tools/call",
          {
            name: "agentdock_mail_send",
            arguments: {
              fromAgentId,
              toAgentId: args.toAgentId,
              subject: args.subject,
              body: args.body,
              inReplyTo: args.inReplyTo ?? null,
            },
          },
          null,
          15_000,
        );
      },
    },
    {
      name: "bridge_mail_list",
      description: "读取本桥 Agent 的邮箱：默认返回未读邮件（时间正序）；includeAcked=true 返回全部并带已读标记。",
      inputSchema: {
        type: "object",
        properties: {
          agentId: { type: "string", description: "可选：邮箱属主，默认本桥第一个 Agent" },
          includeAcked: { type: "boolean" },
        },
      },
      handler: async (args) => {
        const agentId = args?.agentId || primary.agent.id;
        return await composite.callMcp(
          "tools/call",
          { name: "agentdock_mail_list", arguments: { agentId, includeAcked: args?.includeAcked === true } },
          null,
          15_000,
        );
      },
    },
    {
      name: "bridge_mail_ack",
      description: "确认已读：把邮箱游标推到指定提交（缺省最新），未读列表随之缩短。",
      inputSchema: {
        type: "object",
        properties: {
          agentId: { type: "string", description: "可选：邮箱属主，默认本桥第一个 Agent" },
          upToCommit: { type: "string" },
        },
      },
      handler: async (args) => {
        const agentId = args?.agentId || primary.agent.id;
        return await composite.callMcp(
          "tools/call",
          { name: "agentdock_mail_ack", arguments: { agentId, upToCommit: args?.upToCommit ?? null } },
          null,
          15_000,
        );
      },
    },
  ];

  if (DAEMON || CONNECTOR_ONLY) {
    composite.start().catch((error) => {
      logger("connector start failed: " + error.message);
    });
  }

  await runStdioMcpServer({
    connector: composite,
    serverName: "agentdock-bridge",
    serverVersion: BRIDGE_VERSION,
    instructions:
      "AgentDock 通用桥（magpie 式，多 Agent 共用一个实现，agents/*.json 纯配置）。" +
      "agentdock_* 工具原样转发自 AgentDock 服务（list_agents / create_task / delegate / state / wait_task 等），" +
      "bridge_* 工具用于认领塔台派发给本桥 Agent 的任务并回报进展与结果。" +
      "服务令牌由本地文件读取，不进配置、不进对话。",
    localTools,
  });
}
