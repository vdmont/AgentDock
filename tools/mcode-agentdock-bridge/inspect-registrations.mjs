import { DatabaseSync } from "node:sqlite";
import path from "node:path";
import os from "node:os";

const dbPath = path.join(os.homedir(), "AppData", "Local", "AgentDock", "agentdock.db");
const db = new DatabaseSync(dbPath, { readOnly: true });
const rows = db.prepare("SELECT type, created_at, payload FROM events ORDER BY created_at DESC LIMIT 12").all();
for (const row of rows) {
  let payload = row.payload;
  if (payload.length > 400) payload = payload.slice(0, 400) + "...";
  console.log(row.created_at + " | " + row.type + " | " + payload);
}
