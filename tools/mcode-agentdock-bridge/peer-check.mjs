// peer-check.mjs
// 协议 2 总线互通检查：注册一个对端 Agent，双向发消息，并在 agentdock_state 中确认落库。
import { readFile } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import { openBridge } from "./bridge-client.mjs";

const SERVICE_BASE = (process.env.AGENTDOCK_BASE_URL || "http://127.0.0.1:18765").replace(/\/+$/, "");
const TOKEN_PATH = path.join(process.env.LOCALAPPDATA || path.join(os.homedir(), "AppData", "Local"), "AgentDock", "service-token");
const SELF_ID = "mcode-agentdock";
const token = (await readFile(TOKEN_PATH, "utf8")).trim();

const bridge = openBridge();
await bridge.initialize();

const peerId = "mcode-peer-" + Date.now();
const registered = await bridge.call("tools/call", {
  name: "agentdock_register",
  arguments: {
    agentId: peerId,
    displayName: "Peer Check",
    kind: "desktop",
    avatarGlyph: "PC",
    accentHex: "#6366F1",
    callbackUrl: "http://127.0.0.1:19998/agentdock/tasks",
    heartbeatSeconds: 30,
    executionTimeoutSeconds: 600,
  },
});
console.log((registered.isError ? "FAIL" : "PASS") + "  peer registration");

const outbound = await bridge.call("tools/call", {
  name: "agentdock_send_message",
  arguments: { fromAgentId: SELF_ID, toAgentId: peerId, content: "peer-check outbound " + peerId },
});
console.log((outbound.isError ? "FAIL" : "PASS") + "  outbound message");

const inbound = await bridge.call("tools/call", {
  name: "agentdock_send_message",
  arguments: { fromAgentId: peerId, toAgentId: SELF_ID, content: "peer-check inbound " + peerId },
});
console.log((inbound.isError ? "FAIL" : "PASS") + "  inbound message");

const state = await bridge.call("tools/call", { name: "agentdock_state", arguments: {} });
const text = state.content && state.content[0] ? state.content[0].text : "";
const hasOut = text.includes("peer-check outbound " + peerId);
const hasIn = text.includes("peer-check inbound " + peerId);
console.log((hasOut ? "PASS" : "FAIL") + "  outbound message is in the state snapshot");
console.log((hasIn ? "PASS" : "FAIL") + "  inbound message is in the state snapshot");

const response = await fetch(SERVICE_BASE + "/api/agents/" + peerId + "/unregister", {
  method: "POST",
  headers: { "X-AgentDock-Token": token },
});
console.log((response.ok ? "PASS" : "FAIL") + "  peer unregistered");

bridge.close();
