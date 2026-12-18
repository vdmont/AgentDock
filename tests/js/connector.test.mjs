import assert from "node:assert/strict";
import { mkdtemp, rm, writeFile } from "node:fs/promises";
import { createServer } from "node:http";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { AgentDockConnector } from "../../connector/index.mjs";

// 假的 AgentDock /mcp：把 request id 原样回显，并记下收到的每个 id。
async function startFakeMcp() {
  const seenIds = [];
  const server = createServer(async (request, response) => {
    let raw = "";
    for await (const chunk of request) raw += chunk;
    const body = JSON.parse(raw);
    seenIds.push(body.id);
    const reply = (payload) => JSON.stringify({ jsonrpc: "2.0", id: body.id, ...payload });
    if (body.id === "sse") {
      response.writeHead(200, { "Content-Type": "text/event-stream" });
      response.end(`event: message\ndata: ${reply({ result: { echoedId: body.id } })}\n\n`);
      return;
    }
    response.writeHead(200, { "Content-Type": "application/json" });
    response.end(reply(
      body.params?.fail
        ? { error: { code: -32600, message: "Bad Request" } }
        : { result: { echoedId: body.id } },
    ));
  });
  await new Promise((resolve) => server.listen(0, "127.0.0.1", resolve));
  return {
    seenIds,
    serviceBaseUrl: `http://127.0.0.1:${server.address().port}`,
    close: () => new Promise((resolve) => server.close(resolve)),
  };
}

async function withConnector(fn) {
  const fake = await startFakeMcp();
  const dir = await mkdtemp(path.join(os.tmpdir(), "agentdock-connector-test-"));
  const tokenPath = path.join(dir, "service-token");
  await writeFile(tokenPath, "unit-test-token\n", "utf8");
  const connector = new AgentDockConnector({
    tokenPath,
    serviceBaseUrl: fake.serviceBaseUrl,
    registrationEnabled: false,
    agent: { id: "unit-test-agent", displayName: "Unit Test" },
    adapter: { execute: async function* () {} },
  });
  try {
    await fn({ connector, fake });
  } finally {
    await fake.close();
    await rm(dir, { recursive: true, force: true });
  }
}

test("callMcp：requestId 为 null 或 undefined 时兜底生成非 null 的字符串 id", async () => {
  await withConnector(async ({ connector, fake }) => {
    for (const requestId of [null, undefined]) {
      const result = await connector.callMcp("tools/list", {}, requestId);
      assert.equal(typeof result.echoedId, "string");
      assert.match(result.echoedId, /^bridge-\d+$/);
    }
    assert.equal(fake.seenIds.length, 2);
    assert.ok(fake.seenIds.every((id) => id !== null && id !== undefined));
    assert.notEqual(fake.seenIds[0], fake.seenIds[1]);
  });
});

test("callMcp：保留调用方给出的 request id（字符串与数字）", async () => {
  await withConnector(async ({ connector }) => {
    assert.equal((await connector.callMcp("tools/list", {}, "host-7")).echoedId, "host-7");
    assert.equal((await connector.callMcp("tools/list", {}, 42)).echoedId, 42);
  });
});

test("callMcp：SSE 响应里按 id 取回对应的结果", async () => {
  await withConnector(async ({ connector }) => {
    assert.equal((await connector.callMcp("tools/list", {}, "sse")).echoedId, "sse");
  });
});

test("callMcp：服务端返回 JSON-RPC error 时抛出其 message", async () => {
  await withConnector(async ({ connector }) => {
    await assert.rejects(
      connector.callMcp("tools/list", { fail: true }, "host-8"),
      /Bad Request/,
    );
  });
});
