import { readFile } from "node:fs/promises";
import os from "node:os";
import path from "node:path";

export function tokenPath() {
  return (
    process.env.AGENTDOCK_TOKEN_PATH ||
    path.join(process.env.LOCALAPPDATA || path.join(os.homedir(), "AppData", "Local"), "AgentDock", "service-token")
  );
}

export async function loadToken() {
  const raw = await readFile(tokenPath(), "utf8");
  return raw.trim();
}

export function parseSse(body) {
  const messages = [];
  let data = [];
  const flush = () => {
    if (data.length === 0) {
      return;
    }
    const text = data.join(String.fromCharCode(10));
    data = [];
    try {
      messages.push(JSON.parse(text));
    } catch {
      // ignore
    }
  };
  for (const line of body.split(/\r?\n/)) {
    if (line === "") {
      flush();
      continue;
    }
    if (line.startsWith("data:")) {
      data.push(line.slice(5).trimStart());
    }
  }
  flush();
  return messages;
}

export async function callMcp(token, method, params, timeoutMs) {
  const response = await fetch(process.env.AGENTDOCK_MCP_ENDPOINT || "http://127.0.0.1:18765/mcp", {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      Accept: "application/json, text/event-stream",
      "X-AgentDock-Token": token,
    },
    body: JSON.stringify({ jsonrpc: "2.0", id: 1, method, params }),
    signal: AbortSignal.timeout(timeoutMs || 60000),
  });
  const body = await response.text();
  const contentType = response.headers.get("content-type") || "";
  const messages = contentType.includes("text/event-stream") ? parseSse(body) : [JSON.parse(body)];
  const remote = messages.find((message) => message.id === 1) || messages[0];
  if (!remote) {
    throw new Error("no MCP response");
  }
  if (remote.error) {
    throw new Error("MCP error: " + (remote.error.message || "unknown"));
  }
  return remote.result;
}
