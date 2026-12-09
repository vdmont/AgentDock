import path from "node:path";
import { fileURLToPath } from "node:url";
import {
  AgentDockConnector,
  runStdioMcpServer,
  runWorker,
} from "../../connector/index.mjs";
import { createCodexAdapter } from "../../connector/adapters/codex.mjs";

const HERE = path.dirname(fileURLToPath(import.meta.url));
const DEBUG = process.env.AGENTDOCK_MCP_DEBUG === "1";
const logger = (message) => {
  if (DEBUG) process.stderr.write(`[agentdock-codex] ${message}\n`);
};

const connector = new AgentDockConnector({
  tokenPath: process.env.AGENTDOCK_TOKEN_PATH,
  serviceBaseUrl: process.env.AGENTDOCK_SERVICE_BASE_URL || "http://127.0.0.1:18765",
  agent: {
    id: process.env.AGENTDOCK_AGENT_ID || "codex",
    displayName: process.env.AGENTDOCK_AGENT_NAME || "Codex Local Connector",
    kind: process.env.AGENTDOCK_AGENT_KIND || "codex-cli-connector",
    avatarGlyph: process.env.AGENTDOCK_AGENT_AVATAR || "CX",
    accentHex: process.env.AGENTDOCK_AGENT_ACCENT || "#10A37F",
    iconUrl: process.env.AGENTDOCK_AGENT_ICON
      || new URL("codex-icon.png", `file://${HERE.replaceAll("\\", "/")}/`).toString(),
    capabilities: {
      canLead: true,
      canCode: true,
      canReview: true,
      canUseTools: true,
      supportsStreaming: true,
      supportsApproval: true,
    },
  },
  adapter: createCodexAdapter({ logger }),
  callbackUrl: process.env.AGENTDOCK_CALLBACK_URL || null,
  heartbeatSeconds: Number(process.env.AGENTDOCK_HEARTBEAT_SECONDS || 15),
  executionTimeoutSeconds: Number(process.env.AGENTDOCK_EXECUTION_TIMEOUT_SECONDS || 1800),
  launchSpec: {
    command: process.execPath,
    args: [fileURLToPath(import.meta.url), "--worker"],
    mode: "stdin-json",
  },
  registrationEnabled: process.env.AGENTDOCK_DISABLE_REGISTRATION !== "1",
  version: "2.0.0",
  logger,
});

if (process.argv.includes("--worker")) {
  await runWorker({ connector });
} else {
  await runStdioMcpServer({
    connector,
    serverName: "agentdock-local",
    serverVersion: "2.0.0",
    instructions:
      "Use these tools to inspect and coordinate local AgentDock agents. " +
      "The connector registers a loopback callback, sends heartbeats, and can execute " +
      "AgentDock-dispatched Codex tasks online or from its persisted offline launch spec.",
  });
}
