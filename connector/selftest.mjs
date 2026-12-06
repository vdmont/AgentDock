import assert from "node:assert/strict";
import { execFile } from "node:child_process";
import { mkdtemp, mkdir, readFile, writeFile } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import { promisify } from "node:util";
import { AgentDockConnector, defaultTokenPath } from "./index.mjs";

const execFileAsync = promisify(execFile);
const serviceBaseUrl = process.env.AGENTDOCK_SERVICE_BASE_URL || "http://127.0.0.1:18765";
const token = (await readFile(defaultTokenPath(), "utf8")).trim();
const agentId = `connector-selftest-${process.pid}-${Date.now()}`;

async function api(method, pathname, body) {
  const response = await fetch(serviceBaseUrl + pathname, {
    method,
    headers: {
      "Content-Type": "application/json",
      "X-AgentDock-Token": token,
    },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  const text = await response.text();
  if (!response.ok) throw new Error(`${method} ${pathname} returned ${response.status}: ${text}`);
  return text ? JSON.parse(text) : {};
}

async function runGit(cwd, args) {
  await execFileAsync("git", args, { cwd, windowsHide: true });
}

const root = await mkdtemp(path.join(os.tmpdir(), "agentdock-connector-selftest-"));
const repositoryPath = path.join(root, "repo");
await mkdir(repositoryPath);
await writeFile(path.join(repositoryPath, "README.md"), "selftest\n");
await runGit(repositoryPath, ["init"]);
await runGit(repositoryPath, ["config", "user.email", "selftest@example.local"]);
await runGit(repositoryPath, ["config", "user.name", "AgentDock Connector Selftest"]);
await runGit(repositoryPath, ["add", "--all"]);
await runGit(repositoryPath, ["commit", "-m", "initial"]);

const connector = new AgentDockConnector({
  serviceBaseUrl,
  agent: {
    id: agentId,
    displayName: "Connector Selftest",
    kind: "test",
    avatarGlyph: "CS",
    accentHex: "#112233",
    capabilities: {
      canLead: true,
      canCode: true,
      canReview: true,
      canUseTools: true,
      supportsStreaming: true,
      supportsApproval: true,
    },
  },
  adapter: {
    async *execute(payload) {
      await writeFile(path.join(payload.workspacePath, "connector-output.txt"), payload.taskId);
      yield { type: "progress", text: "writing output" };
      yield { type: "completed", summary: "connector selftest completed" };
    },
  },
  launchSpec: {
    command: process.execPath,
    args: ["-e", "process.stdout.write('{}')"],
    mode: "stdin-json",
  },
  heartbeatSeconds: 5,
  executionTimeoutSeconds: 30,
});

try {
  const status = await connector.start();
  assert.equal(status.registered, true);
  assert.ok(status.callbackUrl);
  const mountedAgents = await api("GET", "/api/agents");
  assert.equal(
    mountedAgents.find((agent) => agent.id === agentId)?.canLaunchOffline,
    true,
    "launch spec must use the protocol 2 'launch' registration field",
  );

  const created = await api("POST", "/api/tasks", {
    leaderAgentId: agentId,
    prompt: "write a connector selftest output",
    repositoryPath,
  });
  const deadline = Date.now() + 30_000;
  let task;
  while (Date.now() < deadline) {
    task = await api("GET", `/api/tasks/${created.id}`);
    if (["Completed", "Failed", "Cancelled", "NoChanges", "InvalidCompletion"].includes(task.status)) break;
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
  assert.equal(task.status, "Completed", JSON.stringify(task));
  assert.equal(task.result, "connector selftest completed");

  await connector.stop();
  const agents = await api("GET", "/api/agents");
  const persisted = agents.find((agent) => agent.id === agentId);
  assert.ok(persisted);
  assert.equal(persisted.isAvailable, false);
  console.log("CONNECTOR_SELFTEST_OK");
} finally {
  await connector.stop();
  await api("POST", `/api/agents/${encodeURIComponent(agentId)}/unregister`, {}).catch(() => {});
}
