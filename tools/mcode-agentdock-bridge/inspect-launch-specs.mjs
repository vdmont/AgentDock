import { DatabaseSync } from "node:sqlite";
import os from "node:os";
import path from "node:path";

const dbPath = path.join(os.homedir(), "AppData", "Local", "AgentDock", "agentdock.db");
const db = new DatabaseSync(dbPath, { readOnly: true });
const schema = db.prepare("SELECT sql FROM sqlite_master WHERE type = 'table' AND name = 'agent_registrations'").all();
console.log(schema.map((row) => row.sql).join("\n"));
const columns = db.prepare("PRAGMA table_info(agent_registrations)").all();
console.log("columns: " + columns.map((row) => row.name).join(", "));
const rows = db.prepare("SELECT * FROM agent_registrations").all();
for (const row of rows) {
  console.log("---- " + row.agent_id + " avail=" + row.is_available + " lastSeen=" + row.last_heartbeat);
  console.log("  callback=" + row.callback_url);
  console.log("  launch  =" + (row.launch_spec_json || "(none)"));
}
