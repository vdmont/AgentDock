// 只读查看塔台现状：谁在线、有没有积压任务、数据目录能不能写。
//
// 用法（仓库根目录）：node tests/e2e/tower-state.mjs
// 只发 GET 请求，不写任何数据；令牌从 %LOCALAPPDATA%\AgentDock\service-token 读取，
// 不打印。只输出摘要（Agent、任务状态计数），不输出任务正文或邮件内容。

import { readFile } from "node:fs/promises";
import { defaultTokenPath } from "../../connector/index.mjs";

const base = process.env.AGENTDOCK_SERVICE_BASE_URL || "http://127.0.0.1:18765";
const token = (await readFile(defaultTokenPath(), "utf8")).trim();

const get = async (pathname) => {
  const response = await fetch(base + pathname, { headers: { "X-AgentDock-Token": token } });
  return { status: response.status, body: response.ok ? await response.json() : null };
};

console.log("health:", await fetch(`${base}/health`).then((response) => response.text()));

const agents = await get("/api/agents");
console.log(`agents (HTTP ${agents.status}):`);
for (const agent of agents.body || []) {
  console.log(`  ${agent.isAvailable ? "ONLINE " : "offline"}  wake=${agent.canLaunchOffline ? "y" : "n"}  ${agent.id}  (${agent.displayName}, kind=${agent.kind})`);
}

const state = await get("/api/state");
if (state.body) {
  const byStatus = {};
  for (const task of state.body.tasks || []) byStatus[task.status] = (byStatus[task.status] || 0) + 1;
  console.log("tasks by status:", JSON.stringify(byStatus), "| total", (state.body.tasks || []).length);
  console.log("messages in hub:", (state.body.messages || []).length);
}
