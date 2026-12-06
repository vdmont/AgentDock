#!/usr/bin/env node

import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import path from "node:path";
import readline from "node:readline";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const serverPath = path.join(here, "server.mjs");
const child = spawn(process.execPath, [serverPath], {
  stdio: ["pipe", "pipe", "pipe"],
  env: {
    ...process.env,
    AGENTDOCK_MCP_DEBUG: "1",
    AGENTDOCK_DISABLE_REGISTRATION: "1",
  },
});

const pending = new Map();
let nextId = 1;
let stderr = "";

const lines = readline.createInterface({
  input: child.stdout,
  crlfDelay: Infinity,
});

lines.on("line", (line) => {
  if (!line.trim()) {
    return;
  }
  const message = JSON.parse(line);
  const entry = pending.get(message.id);
  if (!entry) {
    return;
  }
  pending.delete(message.id);
  if (message.error) {
    entry.reject(new Error(message.error.message));
  } else {
    entry.resolve(message.result);
  }
});

child.stderr.on("data", (chunk) => {
  stderr += chunk.toString();
});

function request(method, params = {}) {
  const id = nextId++;
  return new Promise((resolve, reject) => {
    pending.set(id, { resolve, reject });
    child.stdin.write(`${JSON.stringify({ jsonrpc: "2.0", id, method, params })}\n`);
  });
}

function notify(method, params = {}) {
  child.stdin.write(`${JSON.stringify({ jsonrpc: "2.0", method, params })}\n`);
}

function textContent(result) {
  return (result?.content || [])
    .filter((item) => item.type === "text")
    .map((item) => item.text)
    .join("\n");
}

try {
  const initialized = await request("initialize", {
    protocolVersion: "2025-06-18",
    capabilities: {},
    clientInfo: { name: "agentdock-stdio-test", version: "1.0.0" },
  });
  assert.equal(initialized.serverInfo.name, "agentdock-local");
  notify("notifications/initialized");

  const tools = await request("tools/list");
  const names = new Set(tools.tools.map((tool) => tool.name));
  for (const required of [
    "agentdock_register",
    "agentdock_heartbeat",
    "agentdock_list_agents",
    "agentdock_create_task",
    "agentdock_state",
    "agentdock_delegate",
    "agentdock_wait_task",
    "agentdock_report_progress",
    "agentdock_complete_task",
    "agentdock_fail_task",
    "agentdock_request_input",
    "agentdock_send_message",
    "agentdock_connector_status",
  ]) {
    assert.ok(names.has(required), `Missing tool: ${required}`);
  }

  const statusResult = await request("tools/call", {
    name: "agentdock_connector_status",
    arguments: {},
  });
  const status = JSON.parse(textContent(statusResult));
  assert.equal(status.registrationEnabled, false);
  assert.equal(status.version, "2.0.0");

  const agentsResult = await request("tools/call", {
    name: "agentdock_list_agents",
    arguments: {},
  });
  const agents = JSON.parse(textContent(agentsResult));
  assert.ok(Array.isArray(agents));

  const marker = `bridge-${Date.now()}`;
  const message = await request("tools/call", {
    name: "agentdock_send_message",
    arguments: {
      fromAgentId: "codex-mcp-test",
      toAgentId: "user",
      content: `protocol-2 message ${marker}`,
    },
  });
  assert.match(textContent(message), new RegExp(marker));

  console.log(
    `PASS: protocol 2 MCP proxy exposed ${names.size} tools; message test ${marker}.`,
  );
} catch (error) {
  console.error(stderr.trim());
  console.error(`FAIL: ${error.stack || error.message}`);
  process.exitCode = 1;
} finally {
  child.stdin.end();
  child.kill();
}
