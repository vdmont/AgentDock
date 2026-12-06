// selftest.mjs
// 协议 2 自检：桥接工具面、AgentDock 连通性、注册/心跳/注销闭环、清单合规、令牌不落盘。
import { spawn } from "node:child_process";
import { readFile } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { openBridge } from "./bridge-client.mjs";

const HERE = path.dirname(fileURLToPath(import.meta.url));
const SERVICE_BASE = (process.env.AGENTDOCK_BASE_URL || "http://127.0.0.1:18765").replace(/\/+$/, "");
const TOKEN_PATH = path.join(process.env.LOCALAPPDATA || path.join(os.homedir(), "AppData", "Local"), "AgentDock", "service-token");

const EXPECTED_NATIVE = [
  "agentdock_list_agents",
  "agentdock_register",
  "agentdock_heartbeat",
  "agentdock_detach",
  "agentdock_create_task",
  "agentdock_state",
  "agentdock_delegate",
  "agentdock_wait_task",
  "agentdock_report_progress",
  "agentdock_complete_task",
  "agentdock_fail_task",
  "agentdock_request_input",
  "agentdock_send_message",
];

let passed = 0;
let failed = 0;
const failures = [];

function check(name, ok, detail) {
  if (ok) {
    passed += 1;
    console.log("PASS  " + name);
  } else {
    failed += 1;
    failures.push(name + (detail ? " :: " + detail : ""));
    console.log("FAIL  " + name + (detail ? " :: " + detail : ""));
  }
}

async function runNode(script, args) {
  return new Promise((resolve) => {
    const child = spawn(process.execPath, [script, ...(args || [])], { stdio: ["ignore", "pipe", "pipe"] });
    let stdout = "";
    let stderr = "";
    child.stdout.on("data", (chunk) => {
      stdout += chunk.toString();
    });
    child.stderr.on("data", (chunk) => {
      stderr += chunk.toString();
    });
    child.on("close", (code) => resolve({ code, stdout, stderr }));
  });
}

const token = (await readFile(TOKEN_PATH, "utf8")).trim();

async function http(method, apiPath, body) {
  const response = await fetch(SERVICE_BASE + apiPath, {
    method,
    headers: { "Content-Type": "application/json", "X-AgentDock-Token": token },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const raw = await response.text();
  let parsed = null;
  if (raw) {
    try {
      parsed = JSON.parse(raw);
    } catch {
      parsed = raw;
    }
  }
  return { status: response.status, body: parsed };
}

// 1. 服务健康
const health = await http("GET", "/health");
check("service /health returns ok", health.status === 200 && health.body && health.body.status === "ok", JSON.stringify(health.body));

// 2-4. 工具面
const bridge = openBridge();
await bridge.initialize();
const listed = await bridge.call("tools/list");
const names = listed.tools.map((tool) => tool.name);
const counts = new Map();
for (const name of names) {
  counts.set(name, (counts.get(name) || 0) + 1);
}
const duplicates = [...counts.entries()].filter(([, count]) => count > 1).map(([name]) => name);
check("no duplicate tool names", duplicates.length === 0, "duplicates: " + duplicates.join(", "));

const missing = EXPECTED_NATIVE.filter((name) => !names.includes(name));
check("all 13 native protocol-2 tools are exposed", missing.length === 0, "missing: " + missing.join(", "));

const foreign = names.filter((name) => !name.startsWith("agentdock_") && !name.startsWith("mcode_"));
check("no unexpected tool names", foreign.length === 0, "foreign: " + foreign.join(", "));

const local = names.filter((name) => name.startsWith("mcode_"));
check("bridge-local tools are namespaced with mcode_ prefix", local.length > 0, "local: " + local.join(", "));

// 5-7. 注册 / 心跳 / 注销闭环
const testAgentId = "mcode-selftest-" + Date.now();
const registered = await bridge.call("tools/call", {
  name: "agentdock_register",
  arguments: {
    agentId: testAgentId,
    displayName: "Bridge Selftest",
    kind: "desktop",
    avatarGlyph: "MC",
    accentHex: "#FF5A5F",
    callbackUrl: "http://127.0.0.1:19999/agentdock/tasks",
    heartbeatSeconds: 30,
    executionTimeoutSeconds: 600,
  },
});
check(
  "agentdock_register succeeds",
  !registered.isError,
  registered.content && registered.content[0] ? registered.content[0].text : JSON.stringify(registered),
);

const agentsAfterRegister = await http("GET", "/api/agents");
const found = Array.isArray(agentsAfterRegister.body)
  ? agentsAfterRegister.body.some((agent) => agent.id === testAgentId)
  : false;
check("registered agent appears in /api/agents", found);

const heartbeat = await bridge.call("tools/call", {
  name: "agentdock_heartbeat",
  arguments: { agentId: testAgentId },
});
check("agentdock_heartbeat succeeds", !heartbeat.isError);

const unregister = await http("POST", "/api/agents/" + testAgentId + "/unregister", {});
check("unregister returns ok", unregister.status === 200);

const agentsAfterUnregister = await http("GET", "/api/agents");
const gone = Array.isArray(agentsAfterUnregister.body)
  ? !agentsAfterUnregister.body.some((agent) => agent.id === testAgentId)
  : false;
check("unregistered agent is removed", gone);

// 8. 原生工具可用
const listAgents = await bridge.call("tools/call", { name: "agentdock_list_agents", arguments: {} });
check("agentdock_list_agents succeeds", !listAgents.isError);
const state = await bridge.call("tools/call", { name: "agentdock_state", arguments: {} });
const stateText = state.content && state.content[0] ? state.content[0].text : "";
check("agentdock_state returns a snapshot with tasks and messages", stateText.includes("tasks") && stateText.includes("messages"));

// 9. 清单合规
const manifestCheck = await runNode(path.join(HERE, "validate-manifest.mjs"));
check("connector manifest passes schema + registration policy", manifestCheck.code === 0, manifestCheck.stdout + manifestCheck.stderr);

// 10. 令牌不落盘
const mcpConfig = await readFile(path.join(os.homedir(), ".minimax", "mcp.json"), "utf8").catch(() => "");
check("token is not stored in ~/.minimax/mcp.json", !mcpConfig.includes(token));

const manifestText = await readFile(path.join(HERE, "agentdock.connector.json"), "utf8");
check("token is not stored in the connector manifest", !manifestText.includes(token));

bridge.close();

console.log("");
console.log("SELFTEST " + (failed === 0 ? "PASS" : "FAIL") + " :: " + passed + " passed, " + failed + " failed");
if (failed > 0) {
  for (const message of failures) {
    console.log("  - " + message);
  }
  process.exit(1);
}
