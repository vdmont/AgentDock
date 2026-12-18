import assert from "node:assert/strict";
import { mkdtemp, mkdir, readFile, readdir, rm, writeFile } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import {
  buildEntry, classifyEntry, exitCode, loadRecipes, parseArgs, renderJson, run, writeWithBackup,
} from "../../tools/bridge/install.mjs";

// 在临时目录里搭一个假的「用户目录 + 仓库」：home 下放各宿主的配置，bridgeDir 下放 agents/*.json。
// 测试不碰真实的宿主配置。
async function withFixture(fn) {
  const root = await mkdtemp(path.join(os.tmpdir(), "agentdock-install-test-"));
  const home = path.join(root, "home");
  const bridgeDir = path.join(root, "repo", "tools", "bridge");
  const node = path.join(root, "node", "node.exe");
  await mkdir(path.join(bridgeDir, "agents"), { recursive: true });
  const file = (relative) => path.join(home, relative);
  const agent = (id, host) => writeFile(path.join(bridgeDir, "agents", `${id}.json`), JSON.stringify({
    schemaVersion: 1, agent: { id, displayName: id }, connection: { type: "inbox" }, host,
  }));
  const write = async (relative, content) => {
    await mkdir(path.dirname(file(relative)), { recursive: true });
    await writeFile(file(relative), content, "utf8");
  };
  const read = (relative) => readFile(file(relative), "utf8");
  const go = (options = {}) => run({ bridgeDir, home, node, ...options });
  try {
    await fn({ home, bridgeDir, node, file, agent, write, read, go });
  } finally {
    await rm(root, { recursive: true, force: true });
  }
}

const slash = (value) => value.replaceAll("\\", "/");
const back = (value) => (process.platform === "win32" ? slash(value).replaceAll("/", "\\") : slash(value));

const QODER = { app: "Qoder CN", detect: ["${HOME}/.qoder-cn"], mcp: { format: "mcpServers", path: "${HOME}/.qoder-cn/settings.json" } };
const ZCODE = { app: "ZCode", detect: ["${HOME}/.zcode/cli"], mcp: { format: "zcode", path: "${HOME}/.zcode/cli/config.json" } };
const CODEX = { app: "Codex", detect: ["${HOME}/.codex"], mcp: { format: "codex-toml", path: "${HOME}/.codex/config.toml" } };
const DSH = {
  app: "DeepSeek Harness", detect: ["${HOME}/.dsh/profiles"],
  mcp: { format: "dsh-bundle", package: "@local/agentdock-mcp" },
};

test("run：本机没有的宿主跳过，不创建任何文件", async () => {
  await withFixture(async ({ agent, go, file }) => {
    await agent("qoder-agentdock", QODER);
    const [result] = await go();
    assert.equal(result.status, "missing-host");
    assert.equal(result.action, "none");
    await assert.rejects(readFile(file(".qoder-cn/settings.json")));
  });
});

test("run：mcpServers 宿主——预览不写；写入带过滤的条目并留备份；再跑一次判定已挂", async () => {
  await withFixture(async ({ agent, go, write, read, bridgeDir, node }) => {
    await agent("qoder-agentdock", QODER);
    const original = JSON.stringify({ mcpServers: { other: { command: "x" } } }, null, 2);
    await write(".qoder-cn/settings.json", original);

    const [preview] = await go();
    assert.equal(preview.status, "add");
    assert.equal(preview.action, "write");
    assert.equal(preview.applied, false);
    assert.equal(await read(".qoder-cn/settings.json"), original);

    const [applied] = await go({ apply: true });
    assert.equal(applied.applied, true);
    assert.ok(applied.backup.includes("agentdock-bak-"));
    assert.equal(await readFile(applied.backup, "utf8"), original);

    const data = JSON.parse(await read(".qoder-cn/settings.json"));
    assert.deepEqual(Object.keys(data.mcpServers).sort(), ["agentdock", "other"]);
    const entry = data.mcpServers.agentdock;
    assert.equal(entry.type, "stdio");
    assert.equal(entry.command, slash(node));
    assert.equal(entry.args[0], `${slash(path.resolve(bridgeDir))}/server.mjs`);
    assert.equal(entry.cwd, slash(path.resolve(bridgeDir)));
    assert.equal(entry.env.AGENTDOCK_AGENTS, "qoder-agentdock");

    const [again] = await go();
    assert.equal(again.status, "ok");
    assert.equal(again.action, "none");
  });
});

test("run：已有条目缺过滤 → 需更新；写入时保留其他服务器与条目里的附加字段", async () => {
  await withFixture(async ({ agent, go, write, read }) => {
    await agent("qoder-agentdock", QODER);
    await write(".qoder-cn/settings.json", JSON.stringify({
      mcpServers: {
        other: { command: "x" },
        agentdock: { type: "stdio", command: "node", args: ["C:/old/server.mjs"], description: "塔台", timeout: 120000 },
      },
    }, null, 2));

    const [preview] = await go();
    assert.equal(preview.status, "update");
    assert.ok(preview.reasons.some((reason) => reason.includes("AGENTDOCK_AGENTS")));
    assert.ok(preview.reasons.some((reason) => reason.includes("args")));
    assert.ok(!preview.reasons.some((reason) => reason.includes("command")), "裸 node 不该被算成差异");

    const [applied] = await go({ apply: true });
    assert.equal(applied.status, "update");
    const data = JSON.parse(await read(".qoder-cn/settings.json"));
    assert.equal(data.mcpServers.agentdock.description, "塔台");
    assert.equal(data.mcpServers.agentdock.timeout, 120000);
    assert.equal(data.mcpServers.agentdock.env.AGENTDOCK_AGENTS, "qoder-agentdock");
    assert.equal(data.mcpServers.other.command, "x");
  });
});

test("run：原来的 agentdock 条目是 http 直连 → 整个换成桥，不带残留的 url / headers", async () => {
  await withFixture(async ({ agent, go, write, read }) => {
    await agent("qoder-agentdock", QODER);
    await write(".qoder-cn/settings.json", JSON.stringify({
      mcpServers: { agentdock: { type: "streamable-http", url: "http://127.0.0.1:18765/mcp", headers: { "X-AgentDock-Token": "t" } } },
    }));
    const [applied] = await go({ apply: true });
    assert.equal(applied.status, "update");
    const entry = JSON.parse(await read(".qoder-cn/settings.json")).mcpServers.agentdock;
    assert.equal(entry.type, "stdio");
    assert.equal(entry.url, undefined);
    assert.equal(entry.headers, undefined);
    assert.equal(entry.env.AGENTDOCK_AGENTS, "qoder-agentdock");
  });
});

test("classifyEntry：裸 node 与路径分隔符不影响比较；缺过滤或过滤不同才算差异", async () => {
  await withFixture(async ({ bridgeDir, node }) => {
    const wanted = buildEntry("demo", { HOME: "", bridge: slash(bridgeDir), node: slash(node) });
    assert.equal(classifyEntry({
      type: "stdio", command: "node", args: [back(`${slash(bridgeDir)}/server.mjs`)], env: { AGENTDOCK_AGENTS: "demo" },
    }, wanted).status, "ok");
    assert.equal(classifyEntry({ command: "node", args: wanted.args }, wanted).status, "update");
    assert.equal(classifyEntry({ command: "node", args: wanted.args, env: { AGENTDOCK_AGENTS: "someone-else" } }, wanted).status, "update");
    assert.equal(classifyEntry("not-an-object", wanted).status, "add");
    assert.equal(classifyEntry(undefined, wanted).status, "add");
  });
});

test("run：zcode 宿主写进 mcp.servers，保留 mcp 下的其他键与文件里的其他顶层键", async () => {
  await withFixture(async ({ agent, go, write, read }) => {
    await agent("zcode-agentdock", ZCODE);
    await write(".zcode/cli/config.json", JSON.stringify({ plugins: {}, mcp: { hooks: { enabled: true } } }, null, 2));
    const [applied] = await go({ apply: true });
    assert.equal(applied.status, "add");
    assert.equal(applied.key, "mcp.servers.agentdock");
    const data = JSON.parse(await read(".zcode/cli/config.json"));
    assert.deepEqual(data.plugins, {});
    assert.deepEqual(data.mcp.hooks, { enabled: true });
    assert.equal(data.mcp.servers.agentdock.env.AGENTDOCK_AGENTS, "zcode-agentdock");
  });
});

test("run：Codex 的 TOML——缺表则追加；表已在且过滤一致判定已挂；过滤不一致交回手动；卸载删掉两段", async () => {
  await withFixture(async ({ agent, go, write, read }) => {
    await agent("codex", CODEX);
    await write(".codex/config.toml", 'model = "gpt-5"\n');

    assert.equal((await go())[0].status, "add");
    const [applied] = await go({ apply: true });
    assert.equal(applied.status, "add");
    const text = await read(".codex/config.toml");
    assert.ok(text.startsWith('model = "gpt-5"\n'));
    assert.match(text, /^\[mcp_servers\.agentdock\]/m);
    assert.match(text, /^\[mcp_servers\.agentdock\.env\]/m);
    assert.match(text, /AGENTDOCK_AGENTS = "codex"/);
    assert.equal((await go())[0].status, "ok");

    const stale = '[mcp_servers.agentdock]\ncommand = "node"\n\n[mcp_servers.other]\ncommand = "y"\n';
    await write(".codex/config.toml", stale);
    const [manual] = await go({ apply: true });
    assert.equal(manual.status, "manual");
    assert.equal(manual.applied, false);
    assert.equal(await read(".codex/config.toml"), stale);

    // 文件里用内联表 / 点号键定义过服务器：再追加一张表会重复定义，必须交回手动。
    for (const inline of [
      'mcp_servers = { agentdock = { command = "node" } }\n',
      'mcp_servers.agentdock = { command = "node" }\n',
      '[mcp_servers]\nagentdock = { command = "node" }\n',
    ]) {
      await write(".codex/config.toml", inline);
      const [manualInline] = await go({ apply: true });
      assert.equal(manualInline.status, "manual");
      assert.equal(await read(".codex/config.toml"), inline);
    }

    const full = 'model = "gpt-5"\n\n' + text.slice('model = "gpt-5"\n'.length) + '\n[mcp_servers.other]\ncommand = "y"\n';
    await write(".codex/config.toml", full);
    const [removed] = await go({ apply: true, remove: true });
    assert.equal(removed.status, "remove");
    assert.equal(removed.applied, true);
    const after = await read(".codex/config.toml");
    assert.ok(!after.includes("mcp_servers.agentdock"));
    assert.match(after, /^\[mcp_servers\.other\]/m);
    assert.ok(after.startsWith('model = "gpt-5"\n'));
    assert.equal((await go({ remove: true }))[0].status, "ok");
  });
});

test("run --remove：只删 agentdock 一项；本来没有就无事可做", async () => {
  await withFixture(async ({ agent, go, write, read }) => {
    await agent("qoder-agentdock", QODER);
    await write(".qoder-cn/settings.json", JSON.stringify({ mcpServers: { other: { command: "x" } } }));
    assert.equal((await go({ apply: true, remove: true }))[0].status, "ok");

    await go({ apply: true });
    const [removed] = await go({ apply: true, remove: true });
    assert.equal(removed.status, "remove");
    const data = JSON.parse(await read(".qoder-cn/settings.json"));
    assert.deepEqual(data, { mcpServers: { other: { command: "x" } } });
  });
});

test("run：配置不是合法 JSON → 出错，文件原样，apply 也不写", async () => {
  await withFixture(async ({ agent, go, write, read }) => {
    await agent("qoder-agentdock", QODER);
    const broken = '{"mcpServers": {';
    await write(".qoder-cn/settings.json", broken);
    const [result] = await go({ apply: true });
    assert.equal(result.status, "error");
    assert.equal(result.applied, false);
    assert.equal(await read(".qoder-cn/settings.json"), broken);
    assert.equal(exitCode([result], { apply: true }), 1);
  });
});

test("renderJson：保留缩进、换行符、结尾换行与 BOM；新文件两格缩进", () => {
  assert.equal(renderJson('{\n    "a": 1\n}', { a: 2 }), '{\n    "a": 2\n}');
  assert.equal(renderJson('{\r\n  "a": 1\r\n}', { a: 2 }), '{\r\n  "a": 2\r\n}');
  assert.equal(renderJson('{\n  "a": 1\n}', { a: 2 }), '{\n  "a": 2\n}');
  assert.equal(renderJson('\ufeff{\n  "a": 1\n}', { a: 2 }), '\ufeff{\n  "a": 2\n}');
  assert.equal(renderJson(null, { a: 2 }), '{\n  "a": 2\n}\n');
});

test("run：DSH 走 bundle——profile 已链接判定已挂；有 profile 没链接交回手动；没有 profile 视为未安装", async () => {
  await withFixture(async ({ agent, go, write }) => {
    await agent("dsh-agentdock", DSH);
    assert.equal((await go())[0].status, "missing-host");

    await write(".dsh/profiles/web/package.json", JSON.stringify({ name: "dsh-profile-web", dependencies: {} }));
    const [manual] = await go({ apply: true });
    assert.equal(manual.status, "manual");
    assert.equal(manual.applied, false);

    await write(".dsh/profiles/desktop/package.json", JSON.stringify({
      name: "dsh-profile-desktop",
      dependencies: { "@local/agentdock-mcp": "link:C:/repo/dsh/agentdock-mcp-bundle" },
      dsh: { profile: { bundles: ["@deepseek-ai/dsh-base", "@local/agentdock-mcp"] } },
    }));
    const [ok] = await go();
    assert.equal(ok.status, "ok");
    assert.equal(ok.key, "profile desktop → @local/agentdock-mcp");
  });
});

test("loadRecipes：没有 host 段的 Agent 不参与；未知 format 报出是哪个文件", async () => {
  await withFixture(async ({ agent, bridgeDir, home, node }) => {
    await agent("plain-agent", {});
    await agent("qoder-agentdock", QODER);
    const recipes = await loadRecipes(bridgeDir, { HOME: home, bridge: slash(bridgeDir), node });
    assert.deepEqual(recipes.map((recipe) => recipe.agentId), ["qoder-agentdock"]);
    assert.equal(recipes[0].file, path.join(home, ".qoder-cn", "settings.json"));

    await agent("weird-agent", { mcp: { format: "carrier-pigeon", path: "${HOME}/x" } });
    await assert.rejects(loadRecipes(bridgeDir, { HOME: home, bridge: slash(bridgeDir), node }), /weird-agent\.json: 未知的 host\.mcp\.format/);
  });
});

test("run：--agent 只处理指定的 Agent；写完的目录里不留临时文件", async () => {
  await withFixture(async ({ agent, go, write, read, file }) => {
    await agent("qoder-agentdock", QODER);
    await agent("zcode-agentdock", ZCODE);
    await write(".qoder-cn/settings.json", "{}");
    await write(".zcode/cli/config.json", "{}");
    const results = await go({ apply: true, only: ["zcode-agentdock"] });
    assert.deepEqual(results.map((item) => item.agentId), ["zcode-agentdock"]);
    assert.equal(JSON.parse(await read(".zcode/cli/config.json")).mcp.servers.agentdock.env.AGENTDOCK_AGENTS, "zcode-agentdock");
    assert.equal(await read(".qoder-cn/settings.json"), "{}");
    assert.deepEqual((await readdir(path.dirname(file(".zcode/cli/config.json")))).filter((name) => name.includes("agentdock-tmp")), []);
  });
});

test("writeWithBackup：预览之后文件被改过 → 放弃，不覆盖", async () => {
  await withFixture(async ({ write, read, file }) => {
    await write(".host/config.json", "changed-after-preview");
    await assert.rejects(writeWithBackup(file(".host/config.json"), { original: "before", nextText: "after" }), /被改动/);
    assert.equal(await read(".host/config.json"), "changed-after-preview");
  });
});

test("parseArgs / exitCode", () => {
  assert.deepEqual(parseArgs(["--apply", "--agent", "a, b"]), { apply: true, remove: false, json: false, help: false, only: ["a", "b"] });
  assert.deepEqual(parseArgs([]), { apply: false, remove: false, json: false, help: false, only: [] });
  assert.throws(() => parseArgs(["--agent"]), /Agent id/);
  assert.throws(() => parseArgs(["--nope"]), /未知参数/);

  const item = (status, action) => ({ status, action });
  assert.equal(exitCode([item("ok", "none")], { apply: false }), 0);
  assert.equal(exitCode([item("ok", "none"), item("add", "write")], { apply: false }), 2);
  assert.equal(exitCode([item("add", "write")], { apply: true }), 0);
  assert.equal(exitCode([item("error", "none")], { apply: false }), 1);
  assert.equal(exitCode([item("manual", "manual")], { apply: true }), 0);
});
