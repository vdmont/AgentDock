// 收件箱型 Agent 的端到端回路（需本地服务在跑，手动运行，不进测试运行器）：
//   建任务 → 落收件箱 → 认领 → 回报进展 → 回报完成 → 校验状态；邮件：发 → 读 → 确认 → 未读清零。
//
// 用法（仓库根目录）：
//   AGENTDOCK_AGENT=<agentId> node tests/e2e/inbox-roundtrip.mjs
// 前提：该 Agent 已有桥在塔台注册并心跳（宿主会话里挂着桥，或
//   `AGENTDOCK_AGENTS=<agentId> node tools/bridge/server.mjs --daemon`）。
// 本脚本自己起的桥不注册（AGENTDOCK_DISABLE_REGISTRATION=1），只代表宿主会话去收件箱取活并回报。
//
// 会在塔台留下一条真实任务（summaryOnly，不合并）和一封自检邮件（git 邮箱，永久留痕）。
// 任务的仓库是临时建的空仓库，跑完即删；任务的 worktree 也一并清掉，不碰任何真实工程。

import { execFile, spawn } from "node:child_process";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import { createInterface } from "node:readline";
import { fileURLToPath } from "node:url";
import { promisify } from "node:util";

const execFileAsync = promisify(execFile);
const run = (command, args, cwd) => execFileAsync(command, args, { cwd, windowsHide: true });

const agentId = process.env.AGENTDOCK_AGENT || "zcode-agentdock";
const repo = fileURLToPath(new URL("../../", import.meta.url));
const scratch = await mkdtemp(path.join(os.tmpdir(), "agentdock-inbox-roundtrip-"));
const inboxFile = path.join(repo, "tools", "bridge", "tasks-inbox", agentId);

const instance = spawn(process.execPath, [`${repo}/tools/bridge/server.mjs`], {
  cwd: `${repo}/tools/bridge`,
  env: { ...process.env, AGENTDOCK_DISABLE_REGISTRATION: "1", AGENTDOCK_AGENTS: agentId },
  stdio: ["pipe", "pipe", "pipe"],
});

let stderr = "";
instance.stderr.on("data", (chunk) => { stderr = (stderr + chunk).slice(-400); });

let idCounter = 0;
const pending = new Map();
createInterface({ input: instance.stdout }).on("line", (line) => {
  let message;
  try { message = JSON.parse(line); } catch { return; }
  const resolve = pending.get(message.id);
  if (resolve) { pending.delete(message.id); resolve(message); }
});
const send = (message) => instance.stdin.write(`${JSON.stringify(message)}\n`);
const request = (method, params, timeoutMs = 40_000) => {
  const id = ++idCounter;
  return new Promise((resolve) => {
    const timer = setTimeout(() => { pending.delete(id); resolve({ timeout: true }); }, timeoutMs);
    pending.set(id, (message) => { clearTimeout(timer); resolve(message); });
    send({ jsonrpc: "2.0", id, method, params });
  });
};
// 取工具返回值：优先 structuredContent，否则把文本当 JSON 解析，解析不了就原样返回。
const call = async (name, args, timeoutMs) => {
  const response = await request("tools/call", { name, arguments: args }, timeoutMs);
  if (response.timeout) throw new Error(`${name} TIMEOUT`);
  if (response.error) throw new Error(`${name} RPC error ${response.error.code}: ${response.error.message}`);
  const text = (response.result?.content || []).map((item) => item.text || "").join("\n");
  if (response.result?.isError) throw new Error(`${name} TOOL error: ${text}`);
  if (response.result?.structuredContent !== undefined) return response.result.structuredContent;
  try { return JSON.parse(text); } catch { return text; }
};

let failures = 0;
const check = (label, ok, detail = "") => {
  failures += ok ? 0 : 1;
  console.log(`${ok ? "PASS" : "FAIL"}  ${label}${detail ? ` (${detail})` : ""}`);
};

let taskId = null;
let workspacePath = null;
try {
  // 1. 临时仓库：至少一次提交，塔台才能建 worktree。
  await run("git", ["init", "-q"], scratch);
  await writeFile(path.join(scratch, "README.md"), "# inbox roundtrip\n", "utf8");
  await run("git", ["add", "-A"], scratch);
  await run("git", ["-c", "user.name=selfcheck", "-c", "user.email=selfcheck@localhost", "commit", "-q", "-m", "init"], scratch);

  const init = await request("initialize", { protocolVersion: "2025-06-18", capabilities: {}, clientInfo: { name: "inbox-roundtrip", version: "0" } });
  check("桥 initialize", !init.error && !init.timeout);
  send({ jsonrpc: "2.0", method: "notifications/initialized" });

  // 2. 建任务（自己当主 Agent；summaryOnly，自检不改文件）。
  const task = await call("agentdock_create_task", {
    leaderAgentId: agentId,
    prompt: "接入自检：认领后直接用一句话总结完成，不要修改任何文件。",
    repositoryPath: scratch,
    title: `${agentId} 接入自检`,
    allowNoChanges: true,
    completionMode: "summaryOnly",
  });
  taskId = task.id;
  workspacePath = task.workspacePath || null;
  check("agentdock_create_task", Boolean(taskId), `id=${String(taskId).slice(0, 8)} status=${task.status}`);

  // 3. 等任务落进收件箱（塔台 POST 给已注册的桥 → 桥写盘）。
  let listed = null;
  for (let attempt = 0; attempt < 40 && !listed; attempt++) {
    const pendingTasks = await call("bridge_pending_tasks", {});
    listed = (Array.isArray(pendingTasks) ? pendingTasks : []).find((item) => item.taskId === taskId) || null;
    if (!listed) await new Promise((resolve) => setTimeout(resolve, 500));
  }
  check("bridge_pending_tasks 列出该任务", Boolean(listed), listed ? `source=${listed.source} claimed=${listed.claimed}` : "20s 内没等到");

  // 4. 认领（标记要写回磁盘）。
  const claimed = await call("bridge_claim_task", { taskId });
  check("bridge_claim_task", claimed && claimed.claimed === true);
  const record = JSON.parse(await readFile(path.join(inboxFile, `${taskId}.json`), "utf8"));
  check("认领标记已写回磁盘", record.claimed === true && typeof record.claimedAt === "string");

  // 5. 回报进展与完成。
  await call("bridge_progress", { taskId, text: `${agentId} 已认领任务，自检进行中。` });
  check("bridge_progress", true);
  await call("bridge_complete", { taskId, summary: `${agentId} 接入自检完成：建任务、认领、进展、完成、邮件收发全部走通。` });
  check("bridge_complete", true);

  // 6. 校验任务状态。
  const waited = await call("agentdock_wait_task", { taskId, timeoutSeconds: 5 }, 30_000);
  const status = waited?.status ?? waited?.Status;
  check("任务状态为 Completed", status === "Completed", `status=${status}`);

  // 7. 邮件：发 → 读 → 确认 → 未读清零。
  await call("bridge_mail_send", { toAgentId: agentId, subject: "AgentDock 接入自检", body: `${agentId} 收件箱回路自检，可忽略。` });
  const unread = await call("bridge_mail_list", { agentId });
  check("bridge_mail_list 读到自检邮件", Array.isArray(unread?.messages) && unread.messages.some((mail) => mail.subject === "AgentDock 接入自检"), `unread=${unread?.count}`);
  await call("bridge_mail_ack", { agentId });
  const after = await call("bridge_mail_list", { agentId });
  check("bridge_mail_ack 后未读清零", after?.count === 0, `unread=${after?.count}`);
} catch (error) {
  failures += 1;
  console.log(`FAIL  ${error.message}`);
} finally {
  instance.stdin.end();
  setTimeout(() => instance.kill(), 1500).unref();
  // 清理：只删本次自检产生的 worktree 与临时仓库。
  try {
    if (workspacePath && path.basename(workspacePath) === String(taskId)) await run("git", ["-C", scratch, "worktree", "remove", "--force", workspacePath]);
  } catch { /* worktree 已不存在就算了 */ }
  try { await rm(scratch, { recursive: true, force: true }); } catch { /* 临时目录清不掉就算了 */ }
}
if (stderr.trim()) console.log(`bridge stderr: ${JSON.stringify(stderr.trim())}`);
console.log(failures === 0 ? "\nALL PASS" : `\n${failures} FAILED`);
process.exitCode = failures === 0 ? 0 : 1;
