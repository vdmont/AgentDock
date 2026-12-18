// 桥的端到端验收：像宿主一样用 stdio 挂载修好的桥，只调只读工具。
//
// 用法（仓库根目录）：node tests/e2e/bridge-acceptance.mjs
// 前提：本地服务在跑（默认 http://127.0.0.1:18765），令牌由桥自己从
// %LOCALAPPDATA%\AgentDock\service-token 读取，本脚本不接触也不打印令牌。
//
// 安全性：AGENTDOCK_DISABLE_REGISTRATION=1 时桥的 start() 直接返回——不注册、
// 不占回调端口，不会干扰宿主里已经在跑的桥实例；只调 bridge_status /
// bridge_pending_tasks / bridge_mail_list 三个只读工具。
//
// 验收点：tools/list 能列出 agentdock_* + bridge_*；bridge_* 工具不再返回
// 「HTTP 400 … Request id must not be null」（见 CURRENT_ISSUES.md 的留档）。

import { spawn } from "node:child_process";
import { createInterface } from "node:readline";
import { fileURLToPath } from "node:url";

const repo = fileURLToPath(new URL("../../", import.meta.url));
const agentId = process.env.AGENTDOCK_AGENT || "qoder-agentdock";
const child = spawn(process.execPath, [`${repo}/tools/bridge/server.mjs`], {
  cwd: `${repo}/tools/bridge`,
  env: { ...process.env, AGENTDOCK_DISABLE_REGISTRATION: "1", AGENTDOCK_AGENTS: agentId },
  stdio: ["pipe", "pipe", "pipe"],
});

const pending = new Map();
let idCounter = 0;
createInterface({ input: child.stdout }).on("line", (line) => {
  let message;
  try { message = JSON.parse(line); } catch { return; }
  const resolve = pending.get(message.id);
  if (resolve) { pending.delete(message.id); resolve(message); }
});

function request(method, params) {
  const id = ++idCounter;
  return new Promise((resolve) => {
    const timer = setTimeout(() => { pending.delete(id); resolve({ error: { code: -1, message: "TIMEOUT 30s" } }); }, 30_000);
    pending.set(id, (message) => { clearTimeout(timer); resolve(message); });
    child.stdin.write(`${JSON.stringify({ jsonrpc: "2.0", id, method, params })}\n`);
  });
}

const show = (response) => response.error
  ? `RPC ERROR ${response.error.code}: ${String(response.error.message).slice(0, 170)}`
  : (response.result?.isError
    ? `TOOL ERROR: ${String(response.result?.content?.[0]?.text || "").slice(0, 170)}`
    : `ok (${String(response.result?.content?.[0]?.text || "").length} chars)`);

let failures = 0;
const check = (label, response) => {
  const failed = Boolean(response.error) || Boolean(response.result?.isError);
  failures += failed ? 1 : 0;
  console.log(`${failed ? "FAIL" : "PASS"}  ${label} -> ${show(response)}`);
};

const init = await request("initialize", { protocolVersion: "2025-06-18", capabilities: {}, clientInfo: { name: "agentdock-e2e", version: "0" } });
console.log(`${init.error ? "FAIL" : "PASS"}  initialize -> ${init.error ? show(init) : `${init.result.serverInfo.name} ${init.result.serverInfo.version}`}`);
failures += init.error ? 1 : 0;
child.stdin.write(`${JSON.stringify({ jsonrpc: "2.0", method: "notifications/initialized" })}\n`);

const list = await request("tools/list", {});
const names = (list.result?.tools || []).map((tool) => tool.name);
const hasLocal = ["bridge_status", "bridge_pending_tasks", "bridge_mail_list"].every((name) => names.includes(name));
console.log(`${list.error || !hasLocal ? "FAIL" : "PASS"}  tools/list -> ${list.error ? show(list) : `${names.length} tools (bridge_* present: ${hasLocal})`}`);
failures += list.error || !hasLocal ? 1 : 0;

check("bridge_status", await request("tools/call", { name: "bridge_status", arguments: {} }));
check("bridge_pending_tasks", await request("tools/call", { name: "bridge_pending_tasks", arguments: {} }));
check("bridge_mail_list", await request("tools/call", { name: "bridge_mail_list", arguments: { agentId } }));

child.stdin.end();
setTimeout(() => child.kill(), 1500).unref();
console.log(failures === 0 ? "\nALL PASS" : `\n${failures} FAILED`);
process.exitCode = failures === 0 ? 0 : 1;
