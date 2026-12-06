import { spawn } from "node:child_process";
import { existsSync } from "node:fs";
import os from "node:os";
import path from "node:path";
import readline from "node:readline";

const MAX_CAPTURED_OUTPUT = 256 * 1024;

function appendLimited(current, text) {
  const next = current + text;
  return next.length <= MAX_CAPTURED_OUTPUT ? next : next.slice(-MAX_CAPTURED_OUTPUT);
}

function tomlString(value) {
  return JSON.stringify(value);
}

export function createCodexAdapter({
  executable = process.env.CODEX_EXECUTABLE
    || process.env.CODEX_APP_RUNTIME_CLI_PATH
    || "codex",
  logger = () => {},
} = {}) {
  return {
    id: "codex",
    async *execute(payload, { signal, token, logger: runtimeLogger = logger }) {
      yield { type: "progress", text: "Codex CLI task accepted; starting the agent in the assigned worktree." };

      const taskPrompt = `${payload.prompt}

Connector execution contract:
- Work only inside this task workspace: ${payload.workspacePath}
- Do not modify the main repository or any other AgentDock worktree.
- Do not call agentdock_complete_task or agentdock_fail_task. The connector reports the terminal result.
- You may use agentdock_report_progress, agentdock_request_input, agentdock_delegate, agentdock_wait_task, and agentdock_send_message.
- End with a concise, verifiable summary of what you did or found.`;

      const approvalPolicy = process.env.AGENTDOCK_CODEX_APPROVAL_POLICY || "on-request";
      const configs = [
        `approval_policy=${tomlString(approvalPolicy)}`,
        "mcp_servers.agentdock.enabled=false",
        `mcp_servers.agentdock_direct.url=${tomlString(payload.mcpEndpoint)}`,
        "mcp_servers.agentdock_direct.bearer_token_env_var=\"AGENTDOCK_TOKEN\"",
        "mcp_servers.agentdock_direct.enabled=true",
        "mcp_servers.agentdock_direct.default_tools_approval_mode=\"approve\"",
      ];
      const args = [
        "exec",
        "--ephemeral",
        "--json",
        "-s",
        "workspace-write",
        "--cd",
        payload.workspacePath,
      ];
      for (const config of configs) args.push("-c", config);
      args.push(taskPrompt);

      const childEnvironment = { ...process.env, AGENTDOCK_TOKEN: token };
      const fallbackCodexHome = path.join(process.env.USERPROFILE || os.homedir(), ".codex");
      if (!childEnvironment.CODEX_HOME || /CodexSandboxOffline/i.test(childEnvironment.CODEX_HOME)) {
        if (existsSync(fallbackCodexHome)) childEnvironment.CODEX_HOME = fallbackCodexHome;
      }

      const child = spawn(executable, args, {
        cwd: payload.workspacePath,
        env: childEnvironment,
        stdio: ["ignore", "pipe", "pipe"],
        windowsHide: true,
      });
      const abort = () => {
        if (!child.killed) child.kill();
      };
      signal?.addEventListener("abort", abort, { once: true });

      let stderr = "";
      let finalMessage = "";
      const stdoutLines = readline.createInterface({ input: child.stdout, crlfDelay: Infinity });
      stdoutLines.on("line", (line) => {
        try {
          const event = JSON.parse(line);
          if (
            event.type === "item.completed"
            && event.item?.type === "agent_message"
            && typeof event.item.text === "string"
            && event.item.text.trim()
          ) {
            finalMessage = event.item.text.trim();
          } else if (event.type === "item.completed" && event.item?.type === "command_execution") {
            const output = event.item.aggregated_output || event.item.command || "";
            if (String(output).trim()) {
              runtimeLogger(`Codex command: ${String(output).slice(0, 500)}`);
            }
          }
        } catch {
          // Non-JSON output is retained by the connector runtime as diagnostic context.
        }
      });
      child.stderr.on("data", (chunk) => {
        stderr = appendLimited(stderr, chunk.toString());
      });

      const closed = await new Promise((resolve) => {
        child.once("error", (error) => resolve({ code: -1, error }));
        child.once("close", (code, signal) => resolve({ code, signal }));
      });
      signal?.removeEventListener("abort", abort);

      if (signal?.aborted) {
        yield { type: "failed", error: `Codex CLI task exceeded the ${payload.executionTimeoutSeconds || "configured"}s timeout or was cancelled.` };
        return;
      }
      if (closed.error || closed.code !== 0) {
        const detail = stderr.trim() || `Codex CLI exited with code ${closed.code}${closed.signal ? ` (${closed.signal})` : ""}.`;
        yield { type: "failed", error: detail };
        return;
      }
      if (!finalMessage) {
        yield { type: "failed", error: "Codex CLI exited successfully but produced no final summary." };
        return;
      }
      yield { type: "completed", summary: finalMessage };
    },
  };
}
