// e2e-reviewer-runner.mjs —— 协议 2 审查 Agent 的执行器
import { readFile, writeFile } from "node:fs/promises";
import path from "node:path";

const agentId = process.env.AGENTDOCK_AGENT_ID;
const taskId = process.env.AGENTDOCK_TASK_ID;
const workspace = process.env.AGENTDOCK_WORKSPACE;

let mainOutput = "missing";
try {
  await readFile(path.join(workspace, "e2e-output.txt"), "utf8");
  mainOutput = "present";
} catch {
  mainOutput = "missing";
}

await writeFile(
  path.join(workspace, "e2e-review.md"),
  "# 审查报告" + String.fromCharCode(10) + String.fromCharCode(10) + "- 主 Agent 产出 e2e-output.txt：" + mainOutput + String.fromCharCode(10) + "- 子任务 ID：" + taskId + String.fromCharCode(10),
  "utf8",
);

process.stdout.write("审查完成：e2e-output.txt " + mainOutput + "，已生成 e2e-review.md" + String.fromCharCode(10));
