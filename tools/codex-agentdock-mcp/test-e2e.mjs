#!/usr/bin/env node

import assert from "node:assert/strict";
import { execFile, spawn } from "node:child_process";
import { mkdtemp, readFile, writeFile } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import readline from "node:readline";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const agentId = `codex-e2e-${process.pid}-${Date.now()}`;
const tokenPath = path.join(
  process.env.LOCALAPPDATA || path.join(os.homedir(), "AppData", "Local"),
  "AgentDock",
  "service-token",
);
const serviceUrl = "http://127.0.0.1:18765";
const token = (await readFile(tokenPath, "utf8")).trim();
const authHeaders = {
  "Content-Type": "application/json",
  "X-AgentDock-Token": token,
};

function runGit(args) {
  return new Promise((resolve, reject) => {
    execFile("git", args, { windowsHide: true }, (error, stdout, stderr) => {
      if (error) {
        reject(new Error(`${error.message}\n${stdout}\n${stderr}`.trim()));
      } else {
        resolve(stdout);
      }
    });
  });
}

async function createFixtureRepository() {
  const root = await mkdtemp(path.join(os.tmpdir(), "agentdock-protocol-2-"));
  await writeFile(
    path.join(root, "README.md"),
    "# Protocol 2 fixture\n\nThis file is read by an AgentDock-dispatched Codex task.\n",
    "utf8",
  );
  await runGit(["-C", root, "init"]);
  await runGit(["-C", root, "add", "README.md"]);
  await runGit([
    "-C",
    root,
    "-c",
    "user.name=AgentDock Test",
    "-c",
    "user.email=agentdock-test@local",
    "commit",
    "-m",
    "Initialize protocol 2 fixture",
  ]);
  return root;
}

const repositoryPath =
  process.env.AGENTDOCK_TEST_REPOSITORY || (await createFixtureRepository());

const child = spawn(process.execPath, [path.join(here, "server.mjs")], {
  stdio: ["pipe", "pipe", "pipe"],
  env: {
    ...process.env,
    AGENTDOCK_AGENT_ID: agentId,
    AGENTDOCK_AGENT_NAME: "Codex Protocol 2 E2E",
  },
});
const pending = new Map();
let nextId = 1;
let stderr = "";
let registered = false;

readline
  .createInterface({ input: child.stdout, crlfDelay: Infinity })
  .on("line", (line) => {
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

function callTool(name, arguments_) {
  return request("tools/call", { name, arguments: arguments_ });
}

function textContent(result) {
  return (result?.content || [])
    .filter((item) => item.type === "text")
    .map((item) => item.text)
    .join("\n");
}

async function waitForRegistration() {
  for (let attempt = 0; attempt < 40; attempt += 1) {
    const status = JSON.parse(
      textContent(
        await callTool("agentdock_connector_status", {}),
      ),
    );
    if (status.registered && status.callbackUrl) {
      return status;
    }
    await new Promise((resolve) => setTimeout(resolve, 250));
  }
  throw new Error(`Connector did not register: ${stderr.trim()}`);
}

try {
  await request("initialize", {
    protocolVersion: "2025-06-18",
    capabilities: {},
    clientInfo: { name: "agentdock-protocol-2-e2e", version: "1.0.0" },
  });
  child.stdin.write(
    `${JSON.stringify({ jsonrpc: "2.0", method: "notifications/initialized", params: {} })}\n`,
  );

  const status = await waitForRegistration();
  registered = true;

  const unauthorized = await fetch(status.callbackUrl, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: "{}",
  });
  assert.equal(unauthorized.status, 401);

  const agentsResult = await callTool("agentdock_list_agents", {});
  const agents = JSON.parse(textContent(agentsResult));
  assert.ok(agents.some((agent) => agent.id === agentId));

  const createdResult = await callTool("agentdock_create_task", {
    leaderAgentId: agentId,
    prompt:
      "Read README.md. Do not modify any files. Reply with exactly: " +
      "AgentDock protocol 2 callback execution verified.",
    repositoryPath,
    title: "Protocol 2 callback E2E",
    allowNoChanges: true,
  });
  const created = JSON.parse(textContent(createdResult));

  const waitedResult = await callTool("agentdock_wait_task", {
    taskId: created.id,
    timeoutSeconds: 240,
  });
  const task = JSON.parse(textContent(waitedResult));
  assert.equal(task.status, "Completed");
  assert.match(task.result, /protocol 2 callback execution verified/i);

  const stateResponse = await fetch(`${serviceUrl}/api/state`, {
    headers: { "X-AgentDock-Token": token },
  });
  assert.equal(stateResponse.status, 200);
  const state = await stateResponse.json();
  const taskMessages = state.messages.filter(
    (message) => message.taskId === created.id,
  );
  assert.ok(taskMessages.length >= 2);

  console.log(
    JSON.stringify(
      {
        status: "PASS",
        agentId,
        callbackUrl: status.callbackUrl,
        taskId: created.id,
        taskStatus: task.status,
        messageCount: taskMessages.length,
        repositoryPath,
      },
      null,
      2,
    ),
  );
} catch (error) {
  console.error(stderr.trim());
  console.error(`FAIL: ${error.stack || error.message}`);
  process.exitCode = 1;
} finally {
  if (registered) {
    await fetch(
      `${serviceUrl}/api/agents/${encodeURIComponent(agentId)}/unregister`,
      {
        method: "POST",
        headers: authHeaders,
        body: "{}",
      },
    ).catch(() => {});
  }
  child.stdin.end();
  child.kill();
}
