import { spawn } from "node:child_process";

function appendLimited(current, text, limit = 256 * 1024) {
  const next = current + text;
  return next.length <= limit ? next : next.slice(-limit);
}

export function createRunnerAdapter({ command, timeoutMs = 30 * 60 * 1000, logger = () => {} } = {}) {
  if (!Array.isArray(command) || command.length === 0) {
    throw new Error("Runner adapter requires a command array.");
  }
  return {
    id: "runner",
    async *execute(payload, { signal }) {
      yield { type: "progress", text: `正在通过 runner 执行任务：${command[0]}` };
      const env = {
        ...process.env,
        AGENTDOCK_AGENT_ID: payload.agentId,
        AGENTDOCK_TASK_ID: payload.taskId,
        AGENTDOCK_ROLE: payload.role || "Worker",
        AGENTDOCK_LEADER_ID: payload.leaderAgentId || "",
        AGENTDOCK_PARENT_TASK_ID: payload.parentTaskId || "",
        AGENTDOCK_PROMPT: payload.prompt || "",
        AGENTDOCK_WORKSPACE: payload.workspacePath || "",
        AGENTDOCK_REPOSITORY: payload.repositoryPath || "",
        AGENTDOCK_BRANCH: payload.branchName || "",
        AGENTDOCK_MCP_ENDPOINT: payload.mcpEndpoint || "",
        AGENTDOCK_SERVICE_BASE: payload.serviceBaseUrl || "",
      };
      const child = spawn(command[0], command.slice(1), {
        cwd: payload.workspacePath,
        env,
        stdio: ["ignore", "pipe", "pipe"],
        windowsHide: true,
      });
      const abort = () => {
        if (!child.killed) child.kill();
      };
      signal?.addEventListener("abort", abort, { once: true });
      const timer = setTimeout(abort, timeoutMs);
      timer.unref?.();

      let stdout = "";
      let stderr = "";
      child.stdout.on("data", (chunk) => {
        stdout = appendLimited(stdout, chunk.toString());
      });
      child.stderr.on("data", (chunk) => {
        stderr = appendLimited(stderr, chunk.toString());
      });
      const closed = await new Promise((resolve) => {
        child.once("error", (error) => resolve({ code: -1, error }));
        child.once("close", (code, closeSignal) => resolve({ code, signal: closeSignal }));
      });
      clearTimeout(timer);
      signal?.removeEventListener("abort", abort);

      if (signal?.aborted) {
        yield { type: "failed", error: "Runner 执行超时或被取消。" };
        return;
      }
      if (closed.error || closed.code !== 0) {
        yield { type: "failed", error: stderr.trim() || `Runner 退出码 ${closed.code}。` };
        return;
      }
      const summary = stdout
        .split(/\r?\n/)
        .map((line) => line.trim())
        .filter(Boolean)
        .at(-1);
      if (!summary) {
        yield { type: "failed", error: "Runner 没有输出非空的完成总结。" };
        return;
      }
      logger(`Runner completed ${payload.taskId}`);
      yield { type: "completed", summary: summary.slice(0, 4000) };
    },
  };
}
