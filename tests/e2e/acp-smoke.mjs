// 最小 ACP（Agent Client Protocol）客户端：initialize → session/new →（可选切模型）→ session/prompt。
//
// 用法：
//   node tests/e2e/acp-smoke.mjs "<启动命令行>" ["提示词"] '["<模型路由>","<模型名>"]'
// 例（DeepSeek Harness 自带的命令行；路径按本机安装位置改）：
//   node tests/e2e/acp-smoke.mjs "\"%LOCALAPPDATA%\Programs\DeepSeek Harness\resources\runtime\cli\bin\dsh.cmd\" --profile acp" \
//        "Reply with exactly the single word PONG. Do not use any tools." '["deepseek-account","deepseek-flash"]'
// 第三个参数可省略；省略时用 Agent 给新会话的默认模型（DSH 的默认路由要 API key，
// 切到 deepseek-account 才走登录账号，见 docs/wiki/04-history.md 2026-12-19 的实测记录）。
//
// 做什么：在一个空的临时目录里起 ACP 服务端，建会话，可选地把模型切到指定路由
// （session/set_config_option），发一轮提示词，然后统计 session/update。
//
// 不做什么：不实现任何客户端能力（文件、终端、权限）——Agent 发来的权限请求一律取消，
// 其余 Agent → 客户端的请求一律回 -32601。所以要测工具调用，得先把客户端能力补上。
// 不读、不打印任何凭据；模型走 Agent 自己的登录路由或启动环境里已有的配置。
//
// 兼容 v1（更新用 sessionUpdate 判别）与 v2（用 type 判别）两种消息形状。

import { spawn } from "node:child_process";
import { mkdtempSync, rmSync } from "node:fs";
import os from "node:os";
import path from "node:path";
import { createInterface } from "node:readline";

const commandLine = process.argv[2];
if (!commandLine) {
  console.error('用法：node tests/e2e/acp-smoke.mjs "<启动命令行>" ["提示词"] \'["路由","模型"]\'');
  process.exit(2);
}
const promptText = process.argv[3] || "Reply with exactly the single word PONG. Do not use any tools.";
const modelValue = process.argv[4] || "";

const cwd = mkdtempSync(path.join(os.tmpdir(), "agentdock-acp-smoke-"));
const startedAt = Date.now();
const elapsed = () => `${Date.now() - startedAt}ms`;
const child = spawn(commandLine, { cwd, shell: true, env: process.env, stdio: ["pipe", "pipe", "pipe"], windowsHide: true });

let stderr = "";
child.stderr.on("data", (chunk) => { stderr = (stderr + chunk).slice(-500); });

let idCounter = 0;
const pending = new Map();
const agentRequests = [];
const updateOrder = [];
let replyText = "";
let thoughtChars = 0;
let firstUpdateAt = null;

const send = (message) => child.stdin.write(`${JSON.stringify(message)}\n`);
const request = (method, params, timeoutMs) => {
  const id = ++idCounter;
  return new Promise((resolve) => {
    const timer = setTimeout(() => { pending.delete(id); resolve({ timeout: true }); }, timeoutMs);
    pending.set(id, (message) => { clearTimeout(timer); resolve(message); });
    send({ jsonrpc: "2.0", id, method, params });
  });
};

createInterface({ input: child.stdout }).on("line", (line) => {
  let message;
  try { message = JSON.parse(line); } catch { return; }
  if (message.method && message.id !== undefined) {
    agentRequests.push(`${message.method}@${elapsed()}`);
    if (message.method === "session/request_permission") {
      send({ jsonrpc: "2.0", id: message.id, result: { outcome: { outcome: "cancelled" } } });
    } else {
      send({ jsonrpc: "2.0", id: message.id, error: { code: -32601, message: `client does not implement ${message.method}` } });
    }
    return;
  }
  if (message.method === "session/update") {
    const update = message.params?.update || {};
    const kind = update.sessionUpdate || update.type || "(unknown)";
    firstUpdateAt ??= elapsed();
    updateOrder.push(update.content?.type ? `${kind}:${update.content.type}` : kind);
    if (kind === "agent_message_chunk" && update.content?.type === "text") replyText += update.content.text || "";
    if (kind === "agent_thought_chunk") thoughtChars += (update.content?.text || "").length;
    return;
  }
  const resolve = pending.get(message.id);
  if (resolve) { pending.delete(message.id); resolve(message); }
});

const finish = (note, exitCode) => {
  console.log(`RESULT: ${note}`);
  console.log(`  updates: ${updateOrder.join(" → ") || "(none)"}`);
  console.log(`  agent→client requests: ${agentRequests.join(" | ") || "(none)"}`);
  console.log(`  first update at ${firstUpdateAt ?? "-"}, total ${elapsed()}`);
  console.log(`  reply: ${JSON.stringify(replyText.trim().slice(0, 120))} | thought chars: ${thoughtChars}`);
  if (stderr.trim()) console.log(`  stderr tail: ${JSON.stringify(stderr.trim().slice(-300))}`);
  child.stdin.end();
  setTimeout(() => child.kill(), 1500).unref();
  try { rmSync(cwd, { recursive: true, force: true }); } catch { /* 临时目录清不掉就算了 */ }
  process.exitCode = exitCode;
};

const initialized = await request("initialize", {
  protocolVersion: 1,
  clientCapabilities: { fs: { readTextFile: false, writeTextFile: false }, terminal: false },
}, 90_000);
if (initialized.timeout || initialized.error) {
  finish(`initialize FAILED ${JSON.stringify(initialized).slice(0, 400)}`, 1);
} else {
  const capabilities = initialized.result.agentCapabilities || {};
  console.log(`initialize ok at ${elapsed()}: protocolVersion=${initialized.result.protocolVersion} caps={${Object.keys(capabilities).join(",")}}`);

  const created = await request("session/new", { cwd, mcpServers: [] }, 60_000);
  if (created.timeout || created.error) {
    finish(`session/new FAILED ${JSON.stringify(created).slice(0, 400)}`, 1);
  } else {
    const { sessionId } = created.result;
    console.log(`session/new ok at ${elapsed()}: configOptions=${(created.result.configOptions || []).map((option) => option.id).join(",") || "(none)"}`);

    if (modelValue) {
      const switched = await request("session/set_config_option", { sessionId, configId: "model", value: modelValue }, 30_000);
      console.log(`session/set_config_option(model=${modelValue}) -> ${switched.timeout ? "TIMEOUT" : switched.error ? `ERROR ${JSON.stringify(switched.error).slice(0, 220)}` : "ok"}`);
    }

    const prompted = await request("session/prompt", { sessionId, prompt: [{ type: "text", text: promptText }] }, 180_000);
    if (prompted.timeout) finish("session/prompt TIMEOUT (180s)", 1);
    else if (prompted.error) finish(`session/prompt ERROR ${JSON.stringify(prompted.error).slice(0, 400)}`, 1);
    else finish(`session/prompt ok stopReason=${prompted.result.stopReason}`, 0);
  }
}
