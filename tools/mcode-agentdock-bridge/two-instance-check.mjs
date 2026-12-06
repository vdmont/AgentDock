// two-instance-check.mjs
//
// 验证同一个 Agent ID 同时有两个连接器实例在跑时的两条性质：
//   1. 每 30 秒的重新登记（刷新服务端保存的回调地址）不会打断在途任务；
//   2. 其中一个实例退出后，另一个实例会在下一个周期把注册重新拉起来（自愈）。
//
// 场景：守护实例（--daemon）常驻，本脚本再起一个 --connector 实例，
// 两者用同一份生产清单、同一个 Agent ID、同一个 inbox 目录。
import { spawn } from "node:child_process";
import { existsSync, readdirSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { callMcp, loadToken } from "./e2e-lib.mjs";

const HERE = path.dirname(fileURLToPath(import.meta.url));
const SERVICE_BASE = (process.env.AGENTDOCK_BASE_URL || "http://127.0.0.1:18765").replace(/\/+$/, "");
const REPO = path.join(HERE, "sandbox-repo");
const INBOX = path.join(HERE, "tasks-inbox");
const AGENT_ID = "mcode-agentdock";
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

function isTaskId(text) {
  return text.length === 32 && text.split("").every((ch) => "0123456789abcdef".includes(ch));
}

function extractTaskId(text) {
  try {
    const parsed = JSON.parse(text);
    const candidate = parsed && (parsed.id || parsed.Id);
    if (typeof candidate === "string" && isTaskId(candidate)) return candidate;
  } catch {
    // 继续用文本扫描
  }
  for (const marker of ['"id": "', '"Id": "']) {
    const index = text.indexOf(marker);
    if (index < 0) continue;
    const chunk = text.slice(index + marker.length, index + marker.length + 32);
    if (isTaskId(chunk)) return chunk;
  }
  return null;
}

async function httpGet(apiPath, token) {
  const response = await fetch(SERVICE_BASE + apiPath, { headers: { "X-AgentDock-Token": token } });
  if (!response.ok) return null;
  return response.json();
}

const token = await loadToken();

// 1) 起第二个实例（同一个 Agent ID）
const extra = spawn(process.execPath, [path.join(HERE, "server.mjs"), "--connector"], {
  stdio: ["pipe", "pipe", "pipe"],
  env: Object.assign({}, process.env, { AGENTDOCK_INBOX: INBOX }),
});
let extraLog = "";
extra.stderr.on("data", (chunk) => {
  extraLog += chunk.toString();
});

let agent = null;
for (let attempt = 0; attempt < 40; attempt += 1) {
  const agents = (await httpGet("/api/agents", token)) || [];
  agent = agents.find((item) => item.id === AGENT_ID) || null;
  if (agent && agent.isAvailable) break;
  await sleep(500);
}
check("agent is online with two instances running", Boolean(agent && agent.isAvailable), JSON.stringify(agent) + " " + extraLog.slice(-300));

// 2) 派一个只读任务：会被两个实例中的任意一个收进共享 inbox
const created = await callMcp(token, "tools/call", {
  name: "agentdock_create_task",
  arguments: {
    leaderAgentId: AGENT_ID,
    prompt: "只读确认：收到任务后不要修改文件，等宿主会话回报。",
    repositoryPath: REPO,
    title: "双实例在途任务验证",
    allowNoChanges: true,
  },
});
const createdText = created && created.content && created.content[0] ? created.content[0].text : "";
const taskId = extractTaskId(createdText);
check("task created for the shared agent id", Boolean(taskId), createdText.slice(0, 300));

let parked = false;
for (let attempt = 0; attempt < 40; attempt += 1) {
  if (taskId && existsSync(INBOX) && readdirSync(INBOX).some((name) => name.startsWith(taskId))) {
    parked = true;
    break;
  }
  await sleep(500);
}
check("one of the instances parked the task in the shared inbox", parked, INBOX);

// 3) 在途等待一个重新登记周期（30s），验证换适配器不会打断任务
await sleep(35000);
const midway = await httpGet("/api/tasks/" + taskId, token);
check(
  "task survived a re-registration tick",
  Boolean(midway) && !TERMINAL.includes(midway.status),
  "status=" + (midway && midway.status) + " error=" + (midway && midway.error),
);

const completed = await callMcp(token, "tools/call", {
  name: "agentdock_complete_task",
  arguments: {
    agentId: AGENT_ID,
    taskId,
    summary: "双实例场景下由宿主会话回报完成：任务在重新登记周期之后依然可以正常收尾。",
  },
});
check(
  "host completion accepted after the tick",
  Boolean(completed && completed.content && completed.content[0] && completed.content[0].text.includes(taskId)),
  JSON.stringify(completed).slice(0, 300),
);

let final = null;
for (let attempt = 0; attempt < 40; attempt += 1) {
  final = await httpGet("/api/tasks/" + taskId, token);
  if (final && TERMINAL.includes(final.status)) break;
  await sleep(500);
}
check("task reached Completed", Boolean(final) && final.status === "Completed", "status=" + (final && final.status) + " error=" + (final && final.error));

// 4) 停掉第二个实例，守护实例应在下一个周期把注册拉回来
extra.stdin.end();
await sleep(800);
try {
  extra.kill();
} catch {
  // ignore
}
await sleep(35000);
const survivor = ((await httpGet("/api/agents", token)) || []).find((item) => item.id === AGENT_ID) || null;
check(
  "surviving instance re-registered the agent",
  Boolean(survivor && survivor.isAvailable),
  JSON.stringify(survivor),
);

console.log("");
console.log("TWO-INSTANCE " + (failed === 0 ? "PASS" : "FAIL") + " :: " + passed + " passed, " + failed + " failed");
if (failed > 0) {
  process.exit(1);
}
