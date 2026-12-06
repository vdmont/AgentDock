// handoff-check.mjs
// 验证主机会话交接路径：
//   AgentDock 派任务 -> 连接器收单并写入 tasks-inbox -> 宿主会话认领
//   -> 调用 agentdock_complete_task 回报 -> 任务完成
// 用独立清单（handoff.connector.json / mcode-handoff-agent）和独立 inbox，
// 不碰生产注册 mcode-agentdock，脚本结束即关闭。
//
// 注意：协议 2 的 MCP 工具结果序列化为 camelCase（协议 1 是 PascalCase），
// 所以这里的大小写正则都带 i 标志。
import { spawn } from "node:child_process";
import { existsSync, readFileSync, readdirSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { callMcp, loadToken } from "./e2e-lib.mjs";

const HERE = path.dirname(fileURLToPath(import.meta.url));
const REPO = path.join(HERE, "sandbox-repo");
const INBOX = path.join(HERE, "tasks-inbox-handoff");
const SERVICE_BASE = (process.env.AGENTDOCK_BASE_URL || "http://127.0.0.1:18765").replace(/\/+$/, "");
const AGENT_ID = "mcode-handoff-agent";
const TERMINAL = ["Completed", "Failed", "Cancelled", "NoChanges", "InvalidCompletion"];

let passed = 0;
let failed = 0;

function check(name, ok, detail) {
  if (ok) {
    passed += 1;
    console.log("PASS  " + name);
  } else {
    failed += 1;
    console.log("FAIL  " + name + (detail ? " :: " + detail : ""));
  }
}

function sleep(ms) {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

async function httpGet(apiPath, token) {
  const response = await fetch(SERVICE_BASE + apiPath, { headers: { "X-AgentDock-Token": token } });
  if (!response.ok) {
    return null;
  }
  return response.json();
}

async function httpPost(apiPath, body) {
  const response = await fetch(SERVICE_BASE + apiPath, {
    method: "POST",
    headers: { "Content-Type": "application/json", "X-AgentDock-Token": token },
    body: JSON.stringify(body || {}),
  });
  const text = await response.text();
  if (!response.ok) {
    throw new Error("HTTP " + apiPath + " -> " + response.status + " " + text.slice(0, 200));
  }
  return text ? JSON.parse(text) : {};
}

function textOf(result) {
  if (result && Array.isArray(result.content) && result.content[0]) {
    return result.content[0].text;
  }
  if (typeof result === "string") {
    return result;
  }
  return "";
}

const token = await loadToken();

const connector = spawn(
  process.execPath,
  [path.join(HERE, "server.mjs"), "--connector", "--manifest", path.join(HERE, "handoff.connector.json")],
  {
    stdio: ["pipe", "pipe", "pipe"],
    env: Object.assign({}, process.env, { AGENTDOCK_INBOX: INBOX }),
  },
);
let connectorErr = "";
connector.stderr.on("data", (chunk) => {
  connectorErr += chunk.toString();
});

async function cleanup() {
  connector.stdin.end();
  await sleep(800);
  try {
    connector.kill();
  } catch {
    // ignore
  }
}

// 1) 连接器用真实清单注册 mcode-agentdock
let agents = [];
for (let attempt = 0; attempt < 60; attempt += 1) {
  agents = (await httpGet("/api/agents", token)) || [];
  if (agents.some((a) => a.id === AGENT_ID)) {
    break;
  }
  await sleep(500);
}
check(
  "dedicated handoff agent registered",
  agents.some((a) => a.id === AGENT_ID),
  JSON.stringify(agents.map((a) => a.id)) + " " + connectorErr.slice(-300),
);

// 2) 派一个只读任务给它
const createdText = textOf(
  await callMcp(token, "tools/call", {
    name: "agentdock_create_task",
    arguments: {
      leaderAgentId: AGENT_ID,
      prompt: "只读确认：收到任务后不要修改任何文件，直接回报总结。",
      repositoryPath: REPO,
      title: "宿主会话交接验证",
      allowNoChanges: true,
    },
  }),
);
const idMatch = /"id"\s*:\s*"([0-9a-f]{32})"/i.exec(createdText);
const taskId = idMatch ? idMatch[1] : null;
check("task dispatched to the handoff agent", Boolean(taskId), createdText.slice(0, 200));

// 3) 任务应落到 tasks-inbox
let inboxFile = null;
for (let attempt = 0; attempt < 40; attempt += 1) {
  if (taskId && existsSync(INBOX) && readdirSync(INBOX).some((name) => name.startsWith(taskId))) {
    inboxFile = path.join(INBOX, taskId + ".json");
    break;
  }
  await sleep(500);
}
check("task landed in the connector inbox", Boolean(inboxFile) && existsSync(inboxFile), INBOX);
let record = null;
if (inboxFile && existsSync(inboxFile)) {
  record = JSON.parse(readFileSync(inboxFile, "utf8"));
  check("inbox record carries the worktree path", Boolean(record && record.workspacePath && record.workspacePath.includes("worktrees")), JSON.stringify(record));
  check("inbox record carries the completion callback", Boolean(record && record.completeUrl), JSON.stringify(record));
}

// 4) 任务此刻仍未完成（连接器只收单，不自认完成）
const midway = await httpGet("/api/tasks/" + taskId, token);
check(
  "task is still running before the host reports",
  Boolean(midway) && !TERMINAL.includes(midway.status),
  "status=" + (midway && midway.status),
);

// 5) 宿主会话认领并回报
const completeText = textOf(
  await callMcp(token, "tools/call", {
    name: "agentdock_complete_task",
    arguments: {
      agentId: AGENT_ID,
      taskId,
      summary: "宿主会话已接收任务并确认工作区，本次为只读任务，未修改任何文件。",
    },
  }),
);
check("agentdock_complete_task accepted", completeText.includes(taskId), completeText.slice(0, 200));

// 6) 任务走到终态
let final = null;
for (let attempt = 0; attempt < 40; attempt += 1) {
  final = await httpGet("/api/tasks/" + taskId, token);
  if (final && TERMINAL.includes(final.status)) {
    break;
  }
  await sleep(500);
}
check("task reached Completed", Boolean(final) && final.status === "Completed", "status=" + (final && final.status) + " error=" + (final && final.error));
check("task kept the host summary", Boolean(final && final.result && final.result.includes("宿主会话")), JSON.stringify(final && final.result));

await cleanup();

// 7) 协议 3：连接器退出走 detach（离线但保留挂载历史），不是注销
let after = [];
for (let attempt = 0; attempt < 20; attempt += 1) {
  after = (await httpGet("/api/agents", token)) || [];
  const entry = after.find((a) => a.id === AGENT_ID);
  if (entry && entry.isAvailable === false) {
    break;
  }
  await sleep(500);
}
const detached = after.find((a) => a.id === AGENT_ID);
check(
  "connector detached on shutdown and history is kept",
  Boolean(detached) && detached.isAvailable === false,
  JSON.stringify(detached),
);

// 8) 测试自己收尾：显式注销，别把历史留在注册表里
await httpPost("/api/agents/" + AGENT_ID + "/unregister").catch(() => {});
const cleaned = (await httpGet("/api/agents", token)) || [];
check(
  "handoff agent unregistered after the test",
  !cleaned.some((a) => a.id === AGENT_ID),
  JSON.stringify(cleaned.map((a) => a.id)),
);

console.log("");
console.log("HANDOFF " + (failed === 0 ? "PASS" : "FAIL") + " :: " + passed + " passed, " + failed + " failed");
if (failed > 0) {
  process.exit(1);
}
