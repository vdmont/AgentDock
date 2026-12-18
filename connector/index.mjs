import { timingSafeEqual } from "node:crypto";
import { readFile, stat } from "node:fs/promises";
import { createServer } from "node:http";
import os from "node:os";
import path from "node:path";
import readline from "node:readline";

const MAX_CALLBACK_BODY_BYTES = 2 * 1024 * 1024;
const DEFAULT_TIMEOUT_MS = 30_000;
const WAIT_TASK_TIMEOUT_MS = 650_000;
let internalRequestId = 0;

function compactError(error) {
  return error instanceof Error ? error.message : String(error);
}

function secureEquals(expected, actual) {
  if (!expected || !actual) return false;
  const a = Buffer.from(expected, "utf8");
  const b = Buffer.from(actual, "utf8");
  return a.length === b.length && timingSafeEqual(a, b);
}

export function isLoopbackUrl(value, allowedProtocols = ["http:", "https:"]) {
  try {
    const url = new URL(value);
    return allowedProtocols.includes(url.protocol)
      && ["127.0.0.1", "::1", "localhost"].includes(url.hostname)
      && url.username === ""
      && url.password === "";
  } catch {
    return false;
  }
}

export function defaultTokenPath() {
  return path.join(
    process.env.LOCALAPPDATA || path.join(os.homedir(), "AppData", "Local"),
    "AgentDock",
    "service-token",
  );
}

export function parseSseMessages(body) {
  const messages = [];
  let dataLines = [];
  const flush = () => {
    if (dataLines.length === 0) return;
    const data = dataLines.join("\n");
    dataLines = [];
    messages.push(JSON.parse(data));
  };
  for (const line of body.split(/\r?\n/)) {
    if (line === "") {
      flush();
    } else if (line.startsWith("data:")) {
      dataLines.push(line.slice(5).trimStart());
    }
  }
  flush();
  return messages;
}

async function postJson(url, token, payload, timeoutMs = DEFAULT_TIMEOUT_MS) {
  const response = await fetch(url, {
    method: "POST",
    headers: {
      "Content-Type": "application/json",
      "X-AgentDock-Token": token,
    },
    body: JSON.stringify(payload),
    signal: AbortSignal.timeout(timeoutMs),
  });
  const text = await response.text();
  if (!response.ok) {
    throw new Error(`AgentDock returned HTTP ${response.status}: ${text.slice(0, 500)}`);
  }
  return text ? JSON.parse(text) : {};
}

async function getJson(url, token, timeoutMs = DEFAULT_TIMEOUT_MS) {
  const response = await fetch(url, {
    headers: { "X-AgentDock-Token": token },
    signal: AbortSignal.timeout(timeoutMs),
  });
  const text = await response.text();
  if (!response.ok) {
    throw new Error(`AgentDock returned HTTP ${response.status}: ${text.slice(0, 500)}`);
  }
  return text ? JSON.parse(text) : {};
}

async function readRequestBody(request) {
  const chunks = [];
  let size = 0;
  for await (const chunk of request) {
    size += chunk.length;
    if (size > MAX_CALLBACK_BODY_BYTES) {
      throw new Error("Callback payload is too large.");
    }
    chunks.push(chunk);
  }
  return Buffer.concat(chunks).toString("utf8");
}

function respond(response, statusCode, payload) {
  response.writeHead(statusCode, { "Content-Type": "application/json" });
  response.end(JSON.stringify(payload));
}

export class AgentDockConnector {
  constructor({
    tokenPath = defaultTokenPath(),
    serviceBaseUrl = "http://127.0.0.1:18765",
    agent,
    adapter,
    callbackPath = "/agentdock/tasks",
    callbackUrl = null,
    heartbeatSeconds = 30,
    executionTimeoutSeconds = 1800,
    launchSpec = null,
    registrationEnabled = true,
    version = "0.1.0",
    logger = () => {},
  }) {
    if (!agent?.id) throw new Error("Agent id is required.");
    if (!adapter?.execute) throw new Error("Agent adapter must implement execute().");
    this.tokenPath = tokenPath;
    this.serviceBaseUrl = serviceBaseUrl.replace(/\/+$/, "");
    this.agent = agent;
    this.adapter = adapter;
    this.callbackPath = callbackPath;
    this.callbackUrl = callbackUrl;
    this.heartbeatSeconds = Math.min(300, Math.max(5, heartbeatSeconds));
    this.executionTimeoutSeconds = Math.min(86400, Math.max(30, executionTimeoutSeconds));
    this.launchSpec = launchSpec;
    this.registrationEnabled = registrationEnabled;
    this.version = version;
    this.logger = logger;

    this._token = null;
    this._tokenMtime = 0;
    this._server = null;
    this._startPromise = null;
    this._stopPromise = null;
    this._maintenanceTimer = null;
    this._maintenanceActive = false;
    this._stopping = false;
    this._registered = false;
    this._lastHeartbeatAt = null;
    this._lastError = null;
    this._tasks = new Map();
  }

  status() {
    return {
      server: "agentdock-connector",
      version: this.version,
      agentId: this.agent.id,
      registrationEnabled: this.registrationEnabled,
      registered: this._registered,
      callbackUrl: this._callbackUrl,
      heartbeatSeconds: this.heartbeatSeconds,
      executionTimeoutSeconds: this.executionTimeoutSeconds,
      launchSpec: this.launchSpec,
      lastHeartbeatAt: this._lastHeartbeatAt,
      lastError: this._lastError,
      activeTaskIds: [...this._tasks.values()].filter((task) => task.status !== "pending").map((task) => task.taskId),
      pendingTasks: this.pendingTasks(),
    };
  }

  pendingTasks() {
    return [...this._tasks.values()]
      .filter((task) => task.status === "pending")
      .map((task) => ({
        taskId: task.taskId,
        agentId: task.payload.agentId,
        role: task.payload.role,
        workspacePath: task.payload.workspacePath,
        claimed: task.claimed,
      }));
  }

  pendingTaskDetails() {
    return [...this._tasks.values()]
      .filter((task) => task.status === "pending")
      .map((task) => ({ ...task.payload, claimed: task.claimed }));
  }

  claimTask(taskId) {
    const task = this._tasks.get(taskId);
    if (!task || task.status !== "pending") return false;
    task.claimed = true;
    if (typeof this.adapter.claimTask === "function") {
      Promise.resolve(this.adapter.claimTask(taskId, task.payload)).catch((error) => {
        this.logger(`claimTask failed: ${compactError(error)}`);
      });
    }
    return true;
  }

  async start() {
    if (!this.registrationEnabled) return this.status();
    if (this._startPromise) return this._startPromise;
    this._startPromise = this._start();
    try {
      return await this._startPromise;
    } catch (error) {
      this._lastError = compactError(error);
      this.logger(`Connector start deferred: ${this._lastError}`);
      this._scheduleMaintenance();
      return this.status();
    }
  }

  async _start() {
    this._stopping = false;
    this._token = await this._readToken();
    await new Promise((resolve, reject) => {
      this._server = createServer((request, response) => {
        this._handleCallback(request, response).catch((error) => {
          this._lastError = compactError(error);
          this.logger(`Callback error: ${this._lastError}`);
          try {
            respond(response, 500, { error: this._lastError });
          } catch {
            // ignore
          }
        });
      });
      this._server.once("error", reject);
      const port = this.callbackUrl ? Number(new URL(this.callbackUrl).port || 80) : 0;
      this._server.listen(port, "127.0.0.1", () => {
        this._server.off("error", reject);
        resolve();
      });
    });

    const address = this._server.address();
    this._callbackUrl = `http://127.0.0.1:${address.port}${this.callbackPath}`;
    await this._registerOrHeartbeat();
    this._scheduleMaintenance();
    return this.status();
  }

  async stop() {
    if (this._stopPromise) return this._stopPromise;
    this._stopPromise = this._stop();
    return this._stopPromise;
  }

  async _stop() {
    this._stopping = true;
    if (this._maintenanceTimer) {
      clearInterval(this._maintenanceTimer);
      this._maintenanceTimer = null;
    }
    while (this._maintenanceActive) {
      await new Promise((resolve) => setTimeout(resolve, 25));
    }
    for (const task of this._tasks.values()) {
      task.controller?.abort();
    }
    if (this._registered && this._token) {
      try {
        await this._serviceHttp("POST", `/api/agents/${encodeURIComponent(this.agent.id)}/detach`, {});
      } catch (error) {
        this.logger(`detach failed: ${compactError(error)}`);
      }
    }
    this._registered = false;
    if (this._server) {
      await new Promise((resolve) => this._server.close(() => resolve()));
      this._server = null;
    }
  }

  async _readToken() {
    const info = await stat(this.tokenPath).catch(() => null);
    const stamp = info?.mtimeMs ?? 0;
    if (this._token && stamp === this._tokenMtime) return this._token;
    const token = (await readFile(this.tokenPath, "utf8")).trim();
    if (!token) throw new Error("AgentDock service token is empty.");
    this._token = token;
    this._tokenMtime = stamp;
    return token;
  }

  async _serviceHttp(method, apiPath, body, timeoutMs = DEFAULT_TIMEOUT_MS) {
    const token = await this._readToken();
    const response = await fetch(this.serviceBaseUrl + apiPath, {
      method,
      headers: {
        "Content-Type": "application/json",
        "X-AgentDock-Token": token,
      },
      body: body === undefined ? undefined : JSON.stringify(body),
      signal: AbortSignal.timeout(timeoutMs),
    });
    const text = await response.text();
    if (!response.ok) {
      throw new Error(`AgentDock HTTP ${method} ${apiPath} returned ${response.status}: ${text.slice(0, 500)}`);
    }
    return text ? JSON.parse(text) : {};
  }

  async callMcp(method, params, requestId, timeoutMs = DEFAULT_TIMEOUT_MS) {
    // MCP 规定 request id 必须是非 null 的字符串或数字（null 会被服务端以 -32600 拒收）；
    // 桥内部发起的调用没有宿主 request id，这里兜底生成一个。
    const id = requestId ?? `bridge-${++internalRequestId}`;
    const token = await this._readToken();
    const response = await fetch(`${this.serviceBaseUrl}/mcp`, {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        Accept: "application/json, text/event-stream",
        "X-AgentDock-Token": token,
      },
      body: JSON.stringify({ jsonrpc: "2.0", id, method, params }),
      signal: AbortSignal.timeout(timeoutMs),
    });
    const text = await response.text();
    if (!response.ok) {
      throw new Error(`AgentDock MCP returned HTTP ${response.status}: ${text.slice(0, 500)}`);
    }
    const contentType = response.headers.get("content-type") || "";
    const messages = contentType.includes("text/event-stream")
      ? parseSseMessages(text)
      : [JSON.parse(text)];
    const remote = messages.find((message) => message.id === id)
      || messages.find((message) => message.id == null || message.result || message.error);
    if (!remote) throw new Error("AgentDock MCP returned no response payload.");
    if (remote.error) throw new Error(remote.error.message || "AgentDock MCP call failed.");
    return remote.result ?? null;
  }

  async _registerOrHeartbeat() {
    if (!this._registered) {
      await this._register();
      return;
    }
    try {
      await this._heartbeat();
    } catch (error) {
      this._registered = false;
      this._lastError = compactError(error);
      await this._register();
    }
  }

  async _register() {
    const registered = await this._serviceHttp("POST", "/api/agents", {
      agent: this.agent,
      callbackUrl: this._callbackUrl,
      heartbeatSeconds: this.heartbeatSeconds,
      executionTimeoutSeconds: this.executionTimeoutSeconds,
      launch: this.launchSpec,
    });
    this._registered = true;
    this._lastHeartbeatAt = new Date().toISOString();
    this._lastError = null;
    this.logger(`Registered ${registered.id || this.agent.id} -> ${this._callbackUrl}`);
  }

  async _heartbeat() {
    await this._serviceHttp(
      "POST",
      `/api/agents/${encodeURIComponent(this.agent.id)}/heartbeat`,
      {},
      10_000,
    );
    this._registered = true;
    this._lastHeartbeatAt = new Date().toISOString();
    this._lastError = null;
  }

  _scheduleMaintenance() {
    if (this._maintenanceTimer || !this.registrationEnabled) return;
    this._maintenanceTimer = setInterval(() => {
      void this._maintain();
    }, this.heartbeatSeconds * 1000);
    this._maintenanceTimer.unref?.();
  }

  async _maintain() {
    if (this._stopping || this._maintenanceActive || !this._token || !this._callbackUrl) return;
    this._maintenanceActive = true;
    try {
      await this._registerOrHeartbeat();
    } catch (error) {
      this._registered = false;
      this._lastError = compactError(error);
      this.logger(`Registration or heartbeat failed: ${this._lastError}`);
    } finally {
      this._maintenanceActive = false;
    }
  }

  async _handleCallback(request, response) {
    if (request.method !== "POST" || request.url !== this.callbackPath) {
      respond(response, 404, { error: "Not found" });
      return;
    }

    const suppliedToken = request.headers["x-agentdock-token"] || "";
    const authorization = request.headers.authorization || "";
    const bearer = authorization.toLowerCase().startsWith("bearer ")
      ? authorization.slice(7).trim()
      : "";
    if (!secureEquals(this._token || "", suppliedToken || bearer)) {
      respond(response, 401, { error: "Unauthorized" });
      return;
    }

    let payload;
    try {
      payload = JSON.parse(await readRequestBody(request));
    } catch (error) {
      respond(response, 400, { error: compactError(error) });
      return;
    }

    const validationError = this._validatePayload(payload);
    if (validationError) {
      respond(response, 400, { error: validationError });
      return;
    }

    if (this._tasks.has(payload.taskId)) {
      respond(response, 202, { accepted: true, duplicate: true });
      return;
    }

    const task = {
      taskId: payload.taskId,
      payload,
      status: "accepted",
      claimed: false,
      startedAt: new Date().toISOString(),
      controller: new AbortController(),
    };
    this._tasks.set(payload.taskId, task);
    task.timeout = setTimeout(() => {
      task.timedOut = true;
      task.controller.abort();
    }, this.executionTimeoutSeconds * 1000);
    task.timeout.unref?.();
    respond(response, 202, { accepted: true, duplicate: false });
    void this._executeTask(task);
  }

  _validatePayload(payload) {
    const requiredStrings = [
      "taskId",
      "agentId",
      "prompt",
      "repositoryPath",
      "workspacePath",
      "branchName",
      "serviceBaseUrl",
      "mcpEndpoint",
      "progressUrl",
      "completeUrl",
      "failureUrl",
    ];
    if (!payload || typeof payload !== "object") return "Task payload must be an object.";
    for (const field of requiredStrings) {
      if (typeof payload[field] !== "string" || payload[field].trim() === "") {
        return `Task payload field is missing: ${field}`;
      }
    }
    if (payload.agentId !== this.agent.id) {
      return "Task payload agentId does not match this connector.";
    }
    for (const field of [
      "serviceBaseUrl",
      "mcpEndpoint",
      "progressUrl",
      "completeUrl",
      "failureUrl",
    ]) {
      if (!isLoopbackUrl(payload[field])) return `Task payload field is not a loopback URL: ${field}`;
    }
    return null;
  }

  async _executeTask(task) {
    task.status = "running";
    try {
      let terminal = false;
      for await (const event of this.adapter.execute(task.payload, {
        signal: task.controller.signal,
        logger: this.logger,
        token: this._token,
      })) {
        const type = String(event.type || event.status || "").toLowerCase();
        if (type === "progress") {
          await this._postProgress(task.payload, event.text || event.message || "执行中");
        } else if (type === "completed") {
          await this._postComplete(task.payload, event.summary || event.text || event.message);
          task.status = "completed";
          terminal = true;
          break;
        } else if (type === "failed" || type === "error") {
          await this._postFailure(task.payload, event.error || event.message || event.text || "任务失败。");
          task.status = "failed";
          terminal = true;
          break;
        } else if (type === "question" || type === "approval") {
          await this._postProgress(task.payload, event.text || event.message || "需要用户处理。");
        }
      }
      if (!terminal) {
        task.status = "pending";
        this.logger(`Task ${task.taskId} is waiting for host-session completion.`);
      }
    } catch (error) {
      task.status = task.timedOut ? "failed" : task.controller.signal.aborted ? "cancelled" : "failed";
      this._lastError = compactError(error);
      this.logger(`Task ${task.taskId} failed: ${this._lastError}`);
      if (task.timedOut) {
        await this._postFailure(task.payload, `Task exceeded the ${this.executionTimeoutSeconds}s execution timeout.`).catch(() => {});
      } else if (!task.controller.signal.aborted) {
        await this._postFailure(task.payload, this._lastError).catch(() => {});
      }
    } finally {
      if (task.timeout) clearTimeout(task.timeout);
      task.controller = null;
      if (this._tasks.size > 200) {
        const oldest = this._tasks.keys().next().value;
        this._tasks.delete(oldest);
      }
    }
  }

  async _postProgress(payload, text) {
    try {
      await this._serviceHttp("POST", new URL(payload.progressUrl).pathname, {
        agentId: this.agent.id,
        text,
      }, 10_000);
    } catch (error) {
      this.logger(`Progress report failed: ${compactError(error)}`);
    }
  }

  async _postComplete(payload, summary) {
    if (!summary || !String(summary).trim()) throw new Error("Completion summary is empty.");
    await this._serviceHttp("POST", new URL(payload.completeUrl).pathname, {
      agentId: this.agent.id,
      summary: String(summary).trim(),
    });
  }

  async _postFailure(payload, error) {
    try {
      await this._serviceHttp("POST", new URL(payload.failureUrl).pathname, {
        agentId: this.agent.id,
        error: String(error || "任务失败。").trim(),
      });
    } catch (reportError) {
      this.logger(`Failure report failed: ${compactError(reportError)}`);
    }
  }
}

export function textResult(text, isError = false) {
  const result = {
    content: [{ type: "text", text: typeof text === "string" ? text : JSON.stringify(text, null, 2) }],
  };
  if (isError) result.isError = true;
  return result;
}

export async function runStdioMcpServer({
  connector,
  serverName = "agentdock-connector",
  serverVersion = "0.1.0",
  instructions = "Generic AgentDock connector.",
  localTools = [],
}) {
  const statusTool = {
    name: "agentdock_connector_status",
    description: "Read connector registration, callback, heartbeat, launch spec, and task state.",
    inputSchema: { type: "object", properties: {} },
  };
  const tools = [statusTool, ...localTools.filter((tool) => tool.name !== statusTool.name)];
  const start = () => connector.start().catch((error) => connector.logger(`Connector startup failed: ${compactError(error)}`));

  async function handleRequest(request) {
    const { method, params } = request;
    if (method === "initialize") {
      void start();
      const requested = params?.protocolVersion;
      return {
        protocolVersion: typeof requested === "string" && requested ? requested : "2025-06-18",
        capabilities: { tools: { listChanged: false } },
        serverInfo: { name: serverName, version: serverVersion },
        instructions,
      };
    }
    if (method === "ping") return {};
    if (method === "tools/list") {
      await start();
      const remote = await connector.callMcp("tools/list", {}, request.id);
      const remoteTools = Array.isArray(remote?.tools) ? remote.tools : [];
      const localNames = new Set(tools.map((tool) => tool.name));
      return {
        ...remote,
        tools: [...remoteTools.filter((tool) => !localNames.has(tool.name)), ...tools],
      };
    }
    if (method === "tools/call") {
      const name = params?.name;
      const args = params?.arguments || {};
      if (name === statusTool.name) {
        await start();
        return textResult(connector.status());
      }
      const local = tools.find((tool) => tool.name === name);
      if (local) {
        await start();
        return local.handler ? await local.handler(args, connector) : textResult({ ok: true });
      }
      const timeoutMs = name === "agentdock_wait_task" ? WAIT_TASK_TIMEOUT_MS : DEFAULT_TIMEOUT_MS;
      return await connector.callMcp("tools/call", { name, arguments: args }, request.id, timeoutMs);
    }
    throw new Error(`Method not found: ${method}`);
  }

  const input = readline.createInterface({ input: process.stdin, crlfDelay: Infinity, terminal: false });
  input.on("line", async (line) => {
    if (!line.trim()) return;
    let request;
    try {
      request = JSON.parse(line);
    } catch {
      writeMessage({ jsonrpc: "2.0", id: null, error: { code: -32700, message: "Parse error" } });
      return;
    }
    if (typeof request.method === "string" && request.method.startsWith("notifications/")) {
      if (request.method === "notifications/initialized") void start();
      return;
    }
    if (request.id === undefined) return;
    try {
      const result = await handleRequest(request);
      writeMessage({ jsonrpc: "2.0", id: request.id, result });
    } catch (error) {
      connector.logger(`${request.method} failed: ${compactError(error)}`);
      writeMessage({
        jsonrpc: "2.0",
        id: request.id,
        error: { code: -32000, message: compactError(error) },
      });
    }
  });

  input.on("close", () => {
    void connector.stop();
  });
  for (const signal of ["SIGINT", "SIGTERM"]) {
    process.on(signal, () => {
      void connector.stop().finally(() => process.exit(0));
    });
  }
  process.stdout.on("error", (error) => {
    if (error.code === "EPIPE") process.exit(0);
  });
}

export async function runWorker({ connector }) {
  let raw = "";
  for await (const chunk of process.stdin) raw += chunk.toString("utf8");
  const payload = JSON.parse(raw);
  const token = await connector._readToken();
  try {
    for await (const event of connector.adapter.execute(payload, {
      signal: AbortSignal.timeout(connector.executionTimeoutSeconds * 1000),
      logger: connector.logger,
      token,
    })) {
      process.stdout.write(`${JSON.stringify(event)}\n`);
    }
  } catch (error) {
    process.stdout.write(`${JSON.stringify({ type: "failed", error: compactError(error) })}\n`);
    process.exitCode = 1;
  }
}

function writeMessage(message) {
  process.stdout.write(`${JSON.stringify(message)}\n`);
}
