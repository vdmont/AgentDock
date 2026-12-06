// selftest-runner.mjs —— 自检 runner：在工作区写一个文件并给出总结
import { writeFile } from "node:fs/promises";
import path from "node:path";

const workspace = process.env.AGENTDOCK_WORKSPACE || process.cwd();
await writeFile(
  path.join(workspace, "selftest-offline.txt"),
  "offline wake-up ok: " + (process.env.AGENTDOCK_TASK_ID || "") + String.fromCharCode(10),
  "utf8",
);
process.stdout.write(
  "离线唤醒成功：已写入 selftest-offline.txt（任务 " + (process.env.AGENTDOCK_TASK_ID || "?") + "）" + String.fromCharCode(10),
);
