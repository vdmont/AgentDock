// e2e-runner.mjs —— 协议 2 主 Agent 的执行器
// 在任务 worktree 中产生真实文件变更，向审查 Agent 委派子任务，等待子任务完成后给出总结。
import { writeFile } from "node:fs/promises";
import path from "node:path";
import { callMcp, loadToken } from "./e2e-lib.mjs";

const agentId = process.env.AGENTDOCK_AGENT_ID;
const taskId = process.env.AGENTDOCK_TASK_ID;
const workspace = process.env.AGENTDOCK_WORKSPACE;
const reviewerId = process.env.AGENTDOCK_REVIEWER_ID || "mcode-e2e-reviewer";

const token = await loadToken();

// MCP tools/call 的结果在 content[0].text 里：字符串工具直接给文本，对象工具给 JSON 文本。
// 协议 2 的 MCP 结果是 camelCase，但两种都兼容一下更稳。
function textOf(result) {
  if (result && Array.isArray(result.content) && result.content[0]) {
    return result.content[0].text;
  }
  if (typeof result === "string") {
    return result;
  }
  return "";
}

function parseMaybeJson(text) {
  try {
    return JSON.parse(text);
  } catch {
    return null;
  }
}

function pick(object, ...names) {
  for (const name of names) {
    if (object && object[name] !== undefined && object[name] !== null) {
      return object[name];
    }
  }
  return undefined;
}

// 1) 在 worktree 中写入真实变更（AgentDock 只在有真实变更时才算完成）
await writeFile(
  path.join(workspace, "e2e-output.txt"),
  "e2e output written by " + agentId + " for task " + taskId + String.fromCharCode(10),
  "utf8",
);

// 2) 委派子任务给审查 Agent
const delegatedText = textOf(
  await callMcp(token, "tools/call", {
    name: "agentdock_delegate",
    arguments: {
      fromAgentId: agentId,
      parentTaskId: taskId,
      toAgentId: reviewerId,
      prompt: "在当前工作区写一份简短的审查报告 e2e-review.md，说明主 Agent 产出的 e2e-output.txt 是否存在。",
      title: "E2E 审查子任务",
    },
  }),
);
const subtaskId = delegatedText.trim();
process.stderr.write("delegated subtask: " + subtaskId + String.fromCharCode(10));

// 3) 等待子任务结束
const waitedText = textOf(
  await callMcp(
    token,
    "tools/call",
    {
      name: "agentdock_wait_task",
      arguments: { taskId: subtaskId, timeoutSeconds: 180 },
    },
    200000,
  ),
);
const waited = parseMaybeJson(waitedText) || {};
const status = pick(waited, "Status", "status") || "unknown";
const reviewResult = pick(waited, "Result", "result") || "no result";

// 4) 总结（连接器取 stdout 最后一行作为完成总结）
process.stdout.write(
  "任务 " + taskId + " 完成：已写入 e2e-output.txt；委派子任务 " + subtaskId + " 状态 " + status + "；子任务总结：" + reviewResult + String.fromCharCode(10),
);
