import { mkdir, readFile, writeFile } from "node:fs/promises";
import path from "node:path";

export function createManualInboxAdapter({ inboxDir, logger = () => {} } = {}) {
  if (!inboxDir) throw new Error("inboxDir is required for the manual inbox adapter.");
  const fileFor = (taskId) => path.join(inboxDir, `${taskId}.json`);

  return {
    id: "manual-inbox",
    async *execute(payload) {
      await mkdir(inboxDir, { recursive: true });
      const record = {
        ...payload,
        receivedAt: new Date().toISOString(),
        claimed: false,
      };
      await writeFile(fileFor(payload.taskId), JSON.stringify(record, null, 2), "utf8");
      logger(`Parked task ${payload.taskId} in ${inboxDir}`);
      yield {
        type: "progress",
        text: "连接器已接收任务，等待宿主会话认领并执行后回报结果。",
      };
    },
    async claimTask(taskId) {
      const file = fileFor(taskId);
      const record = JSON.parse(await readFile(file, "utf8"));
      record.claimed = true;
      record.claimedAt = new Date().toISOString();
      await writeFile(file, JSON.stringify(record, null, 2), "utf8");
    },
  };
}
