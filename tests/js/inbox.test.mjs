import assert from "node:assert/strict";
import { mkdtemp, mkdir, readFile, rm, writeFile } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { claimInboxTask, scanInbox } from "../../tools/bridge/inbox.mjs";

async function withInbox(fn) {
  const dir = await mkdtemp(path.join(os.tmpdir(), "agentdock-inbox-test-"));
  const inboxDir = path.join(dir, "tasks-inbox", "demo-agent");
  await mkdir(inboxDir, { recursive: true });
  try {
    await fn({ inboxDir });
  } finally {
    await rm(dir, { recursive: true, force: true });
  }
}

function taskFile(inboxDir, taskId) {
  return path.join(inboxDir, `${taskId}.json`);
}

test("scanInbox：目录不存在或没有任务时返回空列表", async () => {
  assert.deepEqual(await scanInbox(path.join(os.tmpdir(), "agentdock-inbox-missing")), []);
  await withInbox(async ({ inboxDir }) => {
    assert.deepEqual(await scanInbox(inboxDir), []);
  });
});

test("scanInbox：列出未认领的任务，跳过已认领的和坏文件", async () => {
  await withInbox(async ({ inboxDir }) => {
    await writeFile(taskFile(inboxDir, "t1"), JSON.stringify({ taskId: "t1", agentId: "demo-agent", prompt: "做点事" }));
    await writeFile(taskFile(inboxDir, "t2"), JSON.stringify({ taskId: "t2", agentId: "demo-agent", claimed: true }));
    await writeFile(taskFile(inboxDir, "t3"), "{ not json");
    await writeFile(path.join(inboxDir, "notes.txt"), "忽略非 json");
    const items = await scanInbox(inboxDir);
    assert.deepEqual(items.map((item) => [item.taskId, item.agentId, item.claimed, item.source]), [["t1", "demo-agent", false, "inbox"]]);
  });
});

test("认领任务后标记写回磁盘，并不再出现在待办里", async () => {
  await withInbox(async ({ inboxDir }) => {
    await writeFile(taskFile(inboxDir, "t1"), JSON.stringify({ taskId: "t1", agentId: "demo-agent", prompt: "做点事" }));
    assert.equal(await claimInboxTask(inboxDir, "t1"), true);
    const saved = JSON.parse(await readFile(taskFile(inboxDir, "t1"), "utf8"));
    assert.equal(saved.claimed, true);
    assert.equal(saved.taskId, "t1");
    assert.equal(typeof saved.claimedAt, "string");
    assert.deepEqual(await scanInbox(inboxDir), []);
  });
});

test("认领不存在的任务返回 false", async () => {
  await withInbox(async ({ inboxDir }) => {
    assert.equal(await claimInboxTask(inboxDir, "missing"), false);
  });
});
