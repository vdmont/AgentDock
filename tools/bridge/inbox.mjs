import { readFile, readdir, writeFile } from "node:fs/promises";
import path from "node:path";

// inbox 型 Agent 的任务收件箱：<inboxDir>/<taskId>.json，由塔台回调落盘，宿主会话认领后回报。
// 纯文件操作，不依赖桥的其他部分，方便单测。

export async function scanInbox(inboxDir) {
  let names = [];
  try {
    names = await readdir(inboxDir);
  } catch {
    return [];
  }
  const items = [];
  for (const name of names) {
    if (!name.endsWith(".json")) continue;
    let record = null;
    try {
      record = JSON.parse(await readFile(path.join(inboxDir, name), "utf8"));
    } catch {
      continue;
    }
    if (!record || record.claimed) continue;
    items.push({
      taskId: record.taskId,
      agentId: record.agentId,
      role: record.role,
      workspacePath: record.workspacePath,
      repositoryPath: record.repositoryPath,
      prompt: record.prompt,
      receivedAt: record.receivedAt,
      claimed: false,
      source: "inbox",
    });
  }
  return items;
}

// 把 <taskId>.json 标成已认领并写回磁盘；这样桥重启后已认领的任务不会重新出现在待办里。
export async function claimInboxTask(inboxDir, taskId) {
  const file = path.join(inboxDir, taskId + ".json");
  let record = null;
  try {
    record = JSON.parse(await readFile(file, "utf8"));
  } catch {
    return false;
  }
  record.claimed = true;
  record.claimedAt = new Date().toISOString();
  try {
    await writeFile(file, JSON.stringify(record, null, 2), "utf8");
    return true;
  } catch {
    return false;
  }
}
