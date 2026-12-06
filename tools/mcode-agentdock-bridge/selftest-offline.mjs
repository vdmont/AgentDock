// selftest-offline.mjs —— 协议 3「离线启动规格」端到端自检
//
// 覆盖协议 3 新增的离线唤醒链路：
//   1. 用 selftest.connector.json 起一个 runner 型 Agent（注册时带 launch 启动规格）；
//   2. 把它 detach 成离线（保留挂载历史）并停掉本地连接器进程；
//   3. 以它为主 Agent 建一个任务 —— 协议 3 允许「离线但有启动规格」的 Agent 接任务；
//   4. 服务端用保存下来的启动规格拉起一次性 worker，跑完 runner 后把产物合并回仓库。
import { spawn } from "node:child_process";
import { existsSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { callMcp, loadToken } from "./e2e-lib.mjs";

const HERE = path.dirname(fileURLToPath(import.meta.url));
const SERVICE_BASE = (process.env.AGENTDOCK_BASE_URL || "http://127.0.0.1:18765").replace(/\/+$/, "");
const REPO = path.join(HERE, "sandbox-repo");
const MANIFEST = path.join(HERE, "selftest.connector.json");
const TEST_AGENT = "mcode-selftest-agent";
const TERMINAL = ["Completed", "Failed", "Cancelled", "NoChanges", "InvalidCompletion"];
const HEX = "0123456789abcdef";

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

function isTaskId(text) {
  return text.length === 32 && text.split("").every((ch) => HEX.includes(ch));
}

// 从文本里取 32 位任务 ID：先按 JSON 解析，再退回文本扫描（兼容 PascalCase 与 camelCase）
function extractTaskId(text) {
  try {
    const parsed = JSON.parse(text);
    const candidate = parsed && (parsed.id || parsed.Id || (parsed.task && (parsed.task.id || parsed.task.Id)));
    if (typeof candidate === "string" && isTaskId(candidate)) {
      return candidate;
    }
  } catch {
    // 继续用文本扫描
  }
  const markers = ['"id": "', '"Id": "', '"id":"', '"Id":"'];
  for (const marker of markers) {
    const index = text.indexOf(marker);
    if (index < 0) continue;
    const chunk = text.slice(index + marker.length, index + marker.length + 32);
    if (isTaskId(chunk)) {
      return chunk;
    }
  }
  return null;
}

async function httpGet(apiPath, token) {
  const response = await fetch(SERVICE_BASE + apiPath, { headers: { "X-AgentDock-Token": token } });
  if (!response.ok) return null;
  return response.json();
}

async function httpPost(apiPath, token, body) {
  const response = await fetch(SERVICE_BASE + apiPath, {
    method: "POST",
    headers: { "Content-Type": "application/json", "X-AgentDock-Token": token },
    body: JSON.stringify(body || {}),
  });
  const text = await response.text();
  if (!response.ok) {
    throw new Error("HTTP " + apiPath + " -> " + response.status + " " + text.slice(0, 300));
  }
  return text ? JSON.parse(text) : {};
}

const token = await loadToken();

// 0) 上一轮可能残留同名注册，先清掉
await httpPost("/api/agents/" + TEST_AGENT + "/unregister", token).catch(() => {});

// 1) 起 runner 型连接器
const connector = spawn(process.execPath, [path.join(HERE, "server.mjs"), "--manifest", MANIFEST, "--connector"], {
  stdio: ["pipe", "pipe", "pipe"],
  env: Object.assign({}, process.env, { AGENTDOCK_BRIDGE_DEBUG: "1" }),
});
let connectorLog = "";
connector.stderr.on("data", (chunk) => {
  connectorLog += chunk.toString();
});

let agent = null;
for (let attempt = 0; attempt < 60; attempt += 1) {
  const agents = (await httpGet("/api/agents", token)) || [];
  agent = agents.find((item) => item.id === TEST_AGENT) || null;
  if (agent && agent.canLaunchOffline) break;
  await sleep(500);
}
check(
  "runner agent registered with a launch spec",
  Boolean(agent && agent.canLaunchOffline),
  JSON.stringify(agent) + " " + connectorLog.slice(-400),
);

// 2) 变成离线：先显式 detach（Windows 上 kill 不会走优雅退出），再停掉本地进程
if (agent) {
  await httpPost("/api/agents/" + TEST_AGENT + "/detach", token);
  connector.stdin.end();
  await sleep(500);
  try {
    connector.kill();
  } catch {
    // ignore
  }
  await sleep(800);
}

const offline = ((await httpGet("/api/agents", token)) || []).find((item) => item.id === TEST_AGENT) || null;
check("agent is offline after detach", Boolean(offline) && offline.isAvailable === false, JSON.stringify(offline));
check("launch spec survived the detach", Boolean(offline) && offline.canLaunchOffline === true, JSON.stringify(offline));

// 3) 离线 Agent 接任务
const created = await callMcp(token, "tools/call", {
  name: "agentdock_create_task",
  arguments: {
    leaderAgentId: TEST_AGENT,
    prompt: "在当前工作区生成 selftest-offline.txt，验证离线启动规格能唤醒一次性 worker。",
    repositoryPath: REPO,
    title: "协议 3 离线唤醒自检",
  },
});
const createdText = created && created.content && created.content[0] ? created.content[0].text : "";
const taskId = extractTaskId(createdText);
check("offline agent accepted a new task", Boolean(taskId), createdText.slice(0, 400));

// 4) 等终态
let task = null;
if (taskId) {
  for (let attempt = 0; attempt < 240; attempt += 1) {
    task = await httpGet("/api/tasks/" + taskId, token);
    if (task && TERMINAL.includes(task.status)) break;
    await sleep(500);
  }
}
check(
  "task reached a terminal state",
  Boolean(task) && TERMINAL.includes(task.status),
  "status=" + (task && task.status) + " error=" + (task && task.error),
);
if (task) {
  check("task status is Completed", task.status === "Completed", "status=" + task.status + " error=" + task.error);
  check("task has a non-empty summary", Boolean(task.result && task.result.trim()), "result=" + task.result);
  const raw = task.rawOutput || task.RawOutput || "";
  check("offline launch-spec path was used", raw.includes("历史挂载启动规格"), raw.slice(0, 800));
  check("worker executed the runner adapter", raw.includes("离线唤醒成功"), raw.slice(0, 800));
}

// 5) 产物真的合并回仓库
check("selftest-offline.txt merged into the repository", existsSync(path.join(REPO, "selftest-offline.txt")));

// 6) 清理：注销测试 Agent（连带清掉启动规格）
await httpPost("/api/agents/" + TEST_AGENT + "/unregister", token).catch(() => {});
const stillThere = ((await httpGet("/api/agents", token)) || []).some((item) => item.id === TEST_AGENT);
check("test agent unregistered", !stillThere);

console.log("");
console.log("SELFTEST-OFFLINE " + (failed === 0 ? "PASS" : "FAIL") + " :: " + passed + " passed, " + failed + " failed");
if (failed > 0) {
  process.exit(1);
}
