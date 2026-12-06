// demo-coordination.mjs
// 协议 2 多 Agent 协同端到端：
//   连接器（server.mjs --connector）注册主 Agent 与审查 Agent（同一个回环端口，按路径区分）
//   -> AgentDock 派发根任务 -> 主 Agent 写文件并委派子任务 -> 审查 Agent 写审查报告
//   -> 子任务完成并合并 -> 根任务完成并合并回主仓库
//
// 注意：协议 2 的 HTTP 层用 JsonStringEnumConverter，status 是字符串（"Completed"），
// 而 MCP tools/call 的结果仍是 PascalCase 字段名。
import { spawn } from "node:child_process";
import { existsSync } from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { callMcp, loadToken } from "./e2e-lib.mjs";

const HERE = path.dirname(fileURLToPath(import.meta.url));
const REPO = path.join(HERE, "sandbox-repo");
const SERVICE_BASE = (process.env.AGENTDOCK_BASE_URL || "http://127.0.0.1:18765").replace(/\/+$/, "");
const PRIMARY = "mcode-e2e";
const REVIEWER = "mcode-e2e-reviewer";
const INBOX = path.join(os.homedir(), "AppData", "Local", "AgentDock", "e2e-inbox");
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

const token = await loadToken();

// 1) 启动连接器（占用 127.0.0.1:18800 作为任务回调地址）
const connector = spawn(process.execPath, [path.join(HERE, "server.mjs"), "--connector"], {
  stdio: ["pipe", "pipe", "pipe"],
  env: Object.assign({}, process.env, {
    AGENTDOCK_MANIFEST: path.join(HERE, "e2e.connector.json"),
    AGENTDOCK_INBOX: INBOX,
  }),
});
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

let agents = [];
for (let attempt = 0; attempt < 60; attempt += 1) {
  agents = (await httpGet("/api/agents", token)) || [];
  if (agents.some((a) => a.id === PRIMARY) && agents.some((a) => a.id === REVIEWER)) {
    break;
  }
  await sleep(500);
}
check(
  "connector registered both agents",
  agents.some((a) => a.id === PRIMARY) && agents.some((a) => a.id === REVIEWER),
  JSON.stringify(agents.map((a) => a.id)) + " " + connectorErr.slice(-300),
);

// 2) 建根任务
const created = await callMcp(token, "tools/call", {
  name: "agentdock_create_task",
  arguments: {
    leaderAgentId: PRIMARY,
    prompt: "在当前工作区生成 e2e-output.txt，并委派一个审查子任务给审查 Agent。",
    repositoryPath: REPO,
    title: "协议 2 多 Agent 协同端到端",
  },
});
const createdText = created && created.content && created.content[0] ? created.content[0].text : "";
const taskIdMatch = /"Id"\s*:\s*"([0-9a-f]{32})"/.exec(createdText) || /"id"\s*:\s*"([0-9a-f]{32})"/.exec(createdText);
const rootTaskId = taskIdMatch ? taskIdMatch[1] : null;
check("root task created", Boolean(rootTaskId), createdText.slice(0, 300));

// 3) 等根任务到达终态
let root = null;
if (rootTaskId) {
  for (let attempt = 0; attempt < 120; attempt += 1) {
    root = await httpGet("/api/tasks/" + rootTaskId, token);
    if (root && TERMINAL.includes(root.status)) {
      break;
    }
    await sleep(500);
  }
}
check("root task reached a terminal state", Boolean(root) && TERMINAL.includes(root.status), "status=" + (root && root.status));
if (root) {
  check("root task status is Completed", root.status === "Completed", "status=" + root.status + " error=" + root.error);
  check("root task has a non-empty summary", Boolean(root.result && root.result.trim()), "result=" + root.result);
  check("root task recorded a merge summary", Boolean(root.mergeSummary), "merge=" + root.mergeSummary);
}

// 4) 子任务与父子关系
const state = await httpGet("/api/state", token);
const children = state ? state.tasks.filter((t) => t.parentTaskId === rootTaskId) : [];
check("one child task was delegated", children.length === 1, "children=" + children.length);
if (children.length === 1) {
  check("child task completed", children[0].status === "Completed", "status=" + children[0].status);
  check("child task has a summary", Boolean(children[0].result && children[0].result.trim()), children[0].result);
}

// 5) 文件真的合并回主仓库
check("e2e-output.txt merged into the repository", existsSync(path.join(REPO, "e2e-output.txt")));
check("e2e-review.md merged into the repository", existsSync(path.join(REPO, "e2e-review.md")));

// 6) 总线上的委派消息
const delegation = state ? state.messages.filter((m) => m.fromAgentId === PRIMARY && m.toAgentId === REVIEWER) : [];
check("delegation message is on the bus", delegation.length >= 1, "messages=" + delegation.length);

await cleanup();
console.log("");
console.log("DEMO " + (failed === 0 ? "PASS" : "FAIL") + " :: " + passed + " passed, " + failed + " failed");
if (failed > 0) {
  process.exit(1);
}
