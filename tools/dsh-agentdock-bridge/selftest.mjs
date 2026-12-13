// DSH 桥接器 stdio 冒烟测试：spawn server.mjs，跑 MCP 握手与 tools/list，
// 验证 AgentDock 注册与图标，然后优雅退出（触发 detach）。
import { spawn } from "node:child_process";
import path from "node:path";
import { fileURLToPath } from "node:url";

const HERE = path.dirname(fileURLToPath(import.meta.url));
const SERVER = path.join(HERE, "server.mjs");

const child = spawn(process.execPath, [SERVER], { stdio: ["pipe", "pipe", "pipe"] });
child.stderr.on("data", (d) => process.stderr.write("[bridge] " + d.toString()));

let buffer = "";
const pending = new Map();
child.stdout.on("data", (chunk) => {
  buffer += chunk.toString("utf8");
  let index;
  while ((index = buffer.indexOf("\n")) >= 0) {
    const line = buffer.slice(0, index).trim();
    buffer = buffer.slice(index + 1);
    if (!line) continue;
    try {
      const message = JSON.parse(line);
      const resolve = pending.get(message.id);
      if (resolve) {
        pending.delete(message.id);
        resolve(message);
      }
    } catch (error) {
      console.error("bad json:", error.message, line.slice(0, 120));
    }
  }
});

let nextId = 1;
function rpc(method, params, timeoutMs = 30_000) {
  const id = nextId++;
  return new Promise((resolve, reject) => {
    const timer = setTimeout(() => {
      pending.delete(id);
      reject(new Error("timeout waiting for " + method));
    }, timeoutMs);
    pending.set(id, (message) => {
      clearTimeout(timer);
      if (message.error) reject(new Error(method + " -> " + JSON.stringify(message.error)));
      else resolve(message.result);
    });
    child.stdin.write(JSON.stringify({ jsonrpc: "2.0", id, method, params }) + "\n");
  });
}

const results = {};
try {
  const init = await rpc("initialize", {
    protocolVersion: "2025-06-18",
    capabilities: {},
    clientInfo: { name: "agentdock-smoke", version: "0.0.1" },
  });
  results.serverInfo = init.serverInfo;
  child.stdin.write(JSON.stringify({ jsonrpc: "2.0", method: "notifications/initialized" }) + "\n");

  // 等连接器注册进服务
  await new Promise((r) => setTimeout(r, 4000));

  const tools = await rpc("tools/list", {});
  const names = tools.tools.map((t) => t.name);
  results.toolCount = names.length;
  results.dshTools = names.filter((n) => n.startsWith("dsh_agentdock"));
  results.forwardedSample = names.filter((n) => n.startsWith("agentdock_")).slice(0, 8);

  // 调用本地状态工具，确认注册与回调
  const status = await rpc("tools/call", { name: "dsh_agentdock_status", arguments: {} }, 20_000);
  const statusText = status.content?.[0]?.text || "";
  const statusJson = JSON.parse(statusText);
  results.connector = {
    agentId: statusJson.connector?.agentId ?? statusJson.server,
    registered: statusJson.connector?.registered,
    callbackUrl: statusJson.connector?.callbackUrl,
    serviceView: statusJson.serviceView,
  };
} catch (error) {
  results.error = error.message;
}

console.log(JSON.stringify(results, null, 2));
child.stdin.end();
await new Promise((r) => setTimeout(r, 2500));
if (!child.killed) child.kill();
process.exit(0);
