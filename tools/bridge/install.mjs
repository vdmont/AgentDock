import { copyFile, mkdir, readdir, readFile, rename, stat, writeFile } from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";

// AgentDock 宿主安装器：把通用桥（server.mjs）写进本机各 Agent 宿主的 MCP 配置。
//
//   宿主的「配置文件在哪、是什么格式」写在 agents/*.json 的 host 段——纯配置，无代码。
//   默认只预览；加 --apply 才写，写之前先把原文件备份成 <文件>.agentdock-bak-<时间>。
//   只动名为 agentdock 的那一项，文件里其余内容原样保留。
//
// 用法：
//   node tools/bridge/install.mjs                      预览全部宿主
//   node tools/bridge/install.mjs --apply              写入
//   node tools/bridge/install.mjs --apply --remove     卸载（删掉 agentdock 这一项）
//   node tools/bridge/install.mjs --agent <id>[,<id>]  只处理这些 Agent 对应的宿主
//   node tools/bridge/install.mjs --json               机器可读输出
//
// 退出码：0 = 无事可做或全部成功；2 = 预览发现有待写入；1 = 有失败。

const HERE = path.dirname(fileURLToPath(import.meta.url));
export const SERVER_NAME = "agentdock";

// JSON 类宿主：服务器条目所在的键路径。其余格式各走各的 planXxx。
const JSON_KEYS = { mcpServers: ["mcpServers"], zcode: ["mcp", "servers"] };

const toSlashes = (value) => (process.platform === "win32" ? value.replaceAll("\\", "/") : value);
const isObject = (value) => value !== null && typeof value === "object" && !Array.isArray(value);
const show = (value) => (value === undefined ? "缺失" : JSON.stringify(value));

function samePath(left, right) {
  if (typeof left !== "string" || typeof right !== "string") return false;
  const a = path.resolve(left);
  const b = path.resolve(right);
  return process.platform === "win32" ? a.toLowerCase() === b.toLowerCase() : a === b;
}

function sameCommand(left, right) {
  if (typeof left !== "string") return false;
  // 宿主配置里常写裸的 "node"（靠 PATH 找），视为与 node 的绝对路径等价。
  if (/^node(\.exe)?$/i.test(left)) return /^node(\.exe)?$/i.test(path.basename(right));
  return samePath(left, right);
}

function expand(template, ctx) {
  return path.normalize(template.replace(/\$\{(HOME|bridge|node)\}/g, (_, key) => ctx[key]));
}

// 比较现有条目和要写的条目在「我们管的字段」上是否一致；
// 条目里的其他字段（description / timeout 等）不比、不动。
export function classifyEntry(existing, wanted) {
  if (!isObject(existing)) return { status: "add", reasons: [] };
  const reasons = [];
  if (!sameCommand(existing.command, wanted.command)) {
    reasons.push(`command 现为 ${show(existing.command)}，应为 ${wanted.command}`);
  }
  const args = Array.isArray(existing.args) ? existing.args : [];
  if (args.length !== 1 || !samePath(args[0], wanted.args[0])) {
    reasons.push(`args 现为 ${show(existing.args)}，应为 [${wanted.args[0]}]`);
  }
  if (existing.cwd !== undefined && !samePath(existing.cwd, wanted.cwd)) {
    reasons.push(`cwd 现为 ${show(existing.cwd)}，应为 ${wanted.cwd}`);
  }
  const filter = isObject(existing.env) ? existing.env.AGENTDOCK_AGENTS : undefined;
  if (filter !== wanted.env.AGENTDOCK_AGENTS) {
    reasons.push(filter === undefined
      ? "缺少 env.AGENTDOCK_AGENTS（不设过滤会把 agents/ 下全部 Agent 都注册成在线）"
      : `env.AGENTDOCK_AGENTS 现为 ${show(filter)}，应为 ${wanted.env.AGENTDOCK_AGENTS}`);
  }
  return { status: reasons.length ? "update" : "ok", reasons };
}

// 要写进宿主配置的桥条目：过滤变量自动带上，宿主会话只会看到自己这一个 Agent。
export function buildEntry(agentId, ctx) {
  return {
    type: "stdio",
    command: ctx.node,
    args: [`${ctx.bridge}/server.mjs`],
    cwd: ctx.bridge,
    env: { AGENTDOCK_AGENTS: agentId },
  };
}

export async function loadRecipes(bridgeDir, ctx) {
  const agentsDir = path.join(bridgeDir, "agents");
  const names = (await readdir(agentsDir)).filter((name) => name.endsWith(".json")).sort();
  const recipes = [];
  for (const name of names) {
    const manifest = JSON.parse(await readFile(path.join(agentsDir, name), "utf8"));
    const mcp = manifest.host?.mcp;
    if (!mcp?.format) continue;
    if (!PLANNERS[mcp.format]) throw new Error(`${name}: 未知的 host.mcp.format "${mcp.format}"`);
    if (JSON_KEYS[mcp.format] && !mcp.path) throw new Error(`${name}: host.mcp 缺少 path`);
    const agentId = manifest.agent?.id;
    if (!agentId) throw new Error(`${name} 有 host 段但缺少 agent.id`);
    recipes.push({
      agentId,
      app: manifest.host.app || manifest.agent.displayName || agentId,
      detect: (manifest.host.detect || []).map((item) => expand(item, ctx)),
      mcp,
      file: mcp.path ? expand(mcp.path, ctx) : null,
    });
  }
  return recipes;
}

async function readTextOrNull(file) {
  try {
    return await readFile(file, "utf8");
  } catch (error) {
    if (error.code === "ENOENT") return null;
    throw error;
  }
}

async function exists(target) {
  try {
    await stat(target);
    return true;
  } catch {
    return false;
  }
}

// 保留原文件的缩进、换行符、结尾换行与 BOM；新文件用两格缩进。
export function renderJson(original, data) {
  const bom = original?.charCodeAt(0) === 0xfeff ? "\ufeff" : "";
  const text = original ? original.replace(/^\ufeff/, "") : "";
  const indent = /^\{\r?\n([ \t]+)\S/.exec(text)?.[1] ?? "  ";
  const newline = text.includes("\r\n") ? "\r\n" : "\n";
  const body = JSON.stringify(data, null, indent).split("\n").join(newline);
  const trailing = original === null || text.endsWith("\n") ? newline : "";
  return bom + body + trailing;
}

function nest(keys, leaf) {
  const value = {};
  if (keys.length) value[keys[0]] = nest(keys.slice(1), leaf);
  else Object.assign(value, leaf);
  return value;
}

async function planJson(recipe, ctx, { remove }) {
  const keys = JSON_KEYS[recipe.mcp.format];
  const name = recipe.mcp.server || SERVER_NAME;
  const key = `${keys.join(".")}.${name}`;
  const original = await readTextOrNull(recipe.file);
  if (original === null) {
    if (remove) return { status: "ok", action: "none", key, original };
    const entry = buildEntry(recipe.agentId, ctx);
    return { status: "add", action: "write", key, original, entry, nextText: renderJson(null, nest(keys, { [name]: entry })) };
  }

  const data = JSON.parse(original.replace(/^\ufeff/, ""));
  if (!isObject(data)) throw new Error("配置文件顶层不是 JSON 对象，未改动");
  let bucket = data;
  for (const part of keys) {
    if (bucket[part] === undefined) bucket[part] = {};
    if (!isObject(bucket[part])) throw new Error(`${part} 不是对象，未改动`);
    bucket = bucket[part];
  }
  if (remove) {
    if (bucket[name] === undefined) return { status: "ok", action: "none", key, original };
    delete bucket[name];
    return { status: "remove", action: "write", key, original, nextText: renderJson(original, data) };
  }

  const wanted = buildEntry(recipe.agentId, ctx);
  const { status, reasons } = classifyEntry(bucket[name], wanted);
  if (status === "ok") return { status, action: "none", key, original, reasons };
  // 更新时保留条目里我们不管理的字段；但原来是另一种传输（如 http）时整个换掉，免得混进 url / headers。
  const previous = bucket[name];
  const mergeable = isObject(previous) && (previous.type === undefined || previous.type === "stdio") && previous.url === undefined;
  const entry = status === "update" && mergeable ? { ...previous, ...wanted } : wanted;
  bucket[name] = entry;
  return { status, action: "write", key, original, entry, reasons, nextText: renderJson(original, data) };
}

function tomlLiteral(value) {
  if (/['\r\n]/.test(value)) throw new Error(`含单引号或换行，写不成 TOML 字面量字符串：${value}`);
  return `'${value}'`;
}

function codexBlock(entry, name) {
  return [
    `[mcp_servers.${name}]`,
    `command = ${tomlLiteral(entry.command)}`,
    `args = [${tomlLiteral(entry.args[0])}]`,
    "",
    `[mcp_servers.${name}.env]`,
    `AGENTDOCK_AGENTS = ${JSON.stringify(entry.env.AGENTDOCK_AGENTS)}`,
    "",
  ].join("\n");
}

const codexHeader = (name) => new RegExp(
  `^\\s*\\[\\s*mcp_servers\\.(?:"${name}"|'${name}'|${name})\\s*\\]\\s*(#.*)?$`, "m",
);
// 以 [mcp_servers.<name> 或 [mcp_servers."<name>" / '<name>' 开头的表头（含子表）。
const codexFamily = (name) => new RegExp(
  `^\\s*\\[\\s*mcp_servers\\.(?:"${name}"|'${name}'|${name})[.\\"']\\s*`, "",
);

// 取出 [mcp_servers.<name>] 这一段（到下一张不属于它的表为止）。
function codexSection(text, name) {
  const lines = text.split(/\r?\n/);
  const start = lines.findIndex((line) => codexHeader(name).test(line));
  if (start < 0) return null;
  let end = start + 1;
  while (end < lines.length && !/^\s*\[/.test(lines[end])) end++;
  // 紧随其后的子表（如 .env）也算这一段。
  while (end < lines.length && codexFamily(name).test(lines[end])) {
    end++;
    while (end < lines.length && !/^\s*\[/.test(lines[end])) end++;
  }
  return { start, end, body: lines.slice(start, end).join("\n") };
}

async function planCodexToml(recipe, ctx, { remove }) {
  const name = recipe.mcp.server || SERVER_NAME;
  const key = `[mcp_servers.${name}]`;
  const original = await readTextOrNull(recipe.file);
  const entry = buildEntry(recipe.agentId, ctx);
  if (remove) {
    if (original === null) return { status: "ok", action: "none", key, original };
    const section = codexSection(original, name);
    if (!section) return { status: "ok", action: "none", key, original };
    const lines = original.split(/\r?\n/);
    lines.splice(section.start, section.end - section.start);
    while (section.start > 0 && section.start < lines.length && lines[section.start].trim() === "" && lines[section.start - 1].trim() === "") {
      lines.splice(section.start, 1);
    }
    return { status: "remove", action: "write", key, original, nextText: lines.join(original.includes("\r\n") ? "\r\n" : "\n") };
  }

  const section = original === null ? null : codexSection(original, name);
  if (section) {
    // 已有这张表就不代改：TOML 不做解析，只核对过滤变量。
    const ok = new RegExp(`AGENTDOCK_AGENTS\\s*=\\s*["']${recipe.agentId}["']`).test(section.body);
    return ok
      ? { status: "ok", action: "none", key, original }
      : {
        status: "manual", action: "manual", key, original,
        reasons: [`${key} 已存在但没看到 AGENTDOCK_AGENTS = "${recipe.agentId}"，请手动核对`],
      };
  }
  // 没有这张表，但文件里用别的写法提到过 mcp_servers（内联表 / 点号键 / 空的 [mcp_servers]）：
  // 再追加一张表可能重复定义，交给人工。
  const quoted = `(?:"${name}"|'${name}'|${name})`;
  const otherForm = [
    new RegExp(`^\\s*mcp_servers\\s*=`, "m"),
    new RegExp(`^\\s*mcp_servers\\.${quoted}\\s*=`, "m"),
    new RegExp(`^\\s*\\[\\s*mcp_servers\\s*\\]`, "m"),
  ].some((pattern) => pattern.test(original ?? ""));
  if (otherForm) {
    return {
      status: "manual", action: "manual", key, original,
      reasons: [`文件里已用别的写法定义过 mcp_servers，安装器不追加 ${key}，请手动添加`],
    };
  }
  const crlf = original?.includes("\r\n");
  const head = original === null || original === "" ? "" : (original.endsWith("\n") ? original : original + "\n") + "\n";
  const block = crlf ? codexBlock(entry, name).split("\n").join("\r\n") : codexBlock(entry, name);
  // 预览只报实际写进 TOML 的字段（没有 type / cwd）。
  const written = { command: entry.command, args: entry.args, env: entry.env };
  return { status: "add", action: "write", key, original, entry: written, nextText: head + block };
}

// DeepSeek Harness 不写配置文件：bundle 链接进 profile（~/.dsh/profiles/<name>/package.json）。
// 安装器只检测，不代写。
async function planDshBundle(recipe, ctx, { remove }) {
  const pkg = recipe.mcp.package;
  if (remove) {
    return { status: "manual", action: "manual", key: pkg, note: "DSH 走 bundle 机制，卸载请在 DSH 里停用该 bundle" };
  }
  const profilesDir = expand(recipe.mcp.profiles || "${HOME}/.dsh/profiles", ctx);
  const names = (await readdir(profilesDir).catch(() => []));
  const linked = [];
  for (const name of names) {
    const text = await readTextOrNull(path.join(profilesDir, name, "package.json"));
    if (text === null) continue;
    let data;
    try {
      data = JSON.parse(text);
    } catch {
      continue;
    }
    const bundles = data?.dsh?.profile?.bundles;
    if (data?.dependencies?.[pkg] !== undefined && (!Array.isArray(bundles) || bundles.includes(pkg))) {
      linked.push(name);
    }
  }
  if (linked.length) return { status: "ok", action: "none", key: `profile ${linked.join(", ")} → ${pkg}` };
  if (!names.length) return { status: "missing-host", action: "none", key: pkg };
  return {
    status: "manual", action: "manual", key: pkg,
    note: "DSH 走 bundle 机制，安装器不代写：按 dsh/agentdock-mcp-bundle/docs/DETAIL.md 在 DSH 里安装一次",
  };
}

const PLANNERS = {
  mcpServers: planJson,
  zcode: planJson,
  "codex-toml": planCodexToml,
  "dsh-bundle": planDshBundle,
};

// 写入前再读一次：预览之后文件若被宿主改过，就放弃，不覆盖。
export async function writeWithBackup(file, { original, nextText }) {
  if ((await readTextOrNull(file)) !== original) {
    throw new Error("文件在预览之后被改动，已放弃写入，请重跑");
  }
  let backup = null;
  if (original !== null) {
    backup = `${file}.agentdock-bak-${new Date().toISOString().replace(/[-:]/g, "").replace("T", "-").slice(0, 15)}`;
    await copyFile(file, backup);
  }
  await mkdir(path.dirname(file), { recursive: true });
  const tmp = `${file}.agentdock-tmp`;
  await writeFile(tmp, nextText, "utf8");
  await rename(tmp, file);
  return backup;
}

export async function run({
  bridgeDir = HERE, apply = false, remove = false, only = [], home = os.homedir(), node = process.execPath,
} = {}) {
  const ctx = { HOME: home, bridge: toSlashes(path.resolve(bridgeDir)), node: toSlashes(node) };
  const recipes = (await loadRecipes(path.resolve(bridgeDir), ctx))
    .filter((recipe) => !only.length || only.includes(recipe.agentId));
  const results = [];
  for (const recipe of recipes) {
    const result = {
      agentId: recipe.agentId, app: recipe.app, file: recipe.file, status: "error", action: "none",
      applied: false, key: null, reasons: [], note: null, entry: null, backup: null, error: null,
    };
    try {
      const detected = (await Promise.all([...recipe.detect, recipe.file].filter(Boolean).map(exists))).some(Boolean);
      if (!detected) {
        result.status = "missing-host";
        result.note = "本机未发现这个宿主，跳过";
      } else {
        const plan = await PLANNERS[recipe.mcp.format](recipe, ctx, { remove });
        result.status = plan.status;
        result.action = plan.action;
        result.key = plan.key;
        result.reasons = plan.reasons || [];
        result.note = plan.note || null;
        result.entry = plan.entry || null;
        if (apply && plan.action === "write") {
          result.backup = await writeWithBackup(recipe.file, plan);
          result.applied = true;
        }
      }
    } catch (error) {
      result.error = error.message;
    }
    results.push(result);
  }
  return results;
}

export function parseArgs(argv) {
  const options = { apply: false, remove: false, json: false, help: false, only: [] };
  for (let index = 0; index < argv.length; index++) {
    const arg = argv[index];
    if (arg === "--apply") options.apply = true;
    else if (arg === "--remove") options.remove = true;
    else if (arg === "--json") options.json = true;
    else if (arg === "--help" || arg === "-h") options.help = true;
    else if (arg === "--agent" || arg === "--agents") {
      const value = argv[++index];
      if (value === undefined || value.startsWith("--")) throw new Error(`${arg} 后面要跟 Agent id（逗号分隔）`);
      options.only.push(...value.split(",").map((item) => item.trim()).filter(Boolean));
    } else throw new Error(`未知参数：${arg}`);
  }
  return options;
}

// 1 = 有失败；2 = 预览模式下还有待写入；0 = 其余。
export function exitCode(results, { apply }) {
  if (results.some((item) => item.status === "error")) return 1;
  if (!apply && results.some((item) => item.action === "write")) return 2;
  return 0;
}

const LABEL = {
  "missing-host": "未安装，跳过", ok: "已挂", add: "未挂（将写入）", update: "需更新",
  remove: "将卸载", manual: "需手动处理", error: "出错，未改动",
};

export function formatReport(results, { apply, remove }) {
  const lines = [];
  for (const item of results) {
    let label = LABEL[item.status];
    if (item.status === "remove" && item.applied) label = "已卸载";
    else if (item.status === "ok" && remove) label = "未挂，无需卸载";
    else if (item.applied) label = item.status === "add" ? "已挂（刚写入）" : "已更新（刚写入）";
    lines.push(`${item.app} · ${item.agentId} → ${label}`);
    if (item.file || item.key) lines.push(`  ${item.file ?? ""}${item.file && item.key ? "  " : ""}${item.key ?? ""}`);
    for (const reason of item.reasons) lines.push(`  - ${reason}`);
    if (item.entry) lines.push(`  ${JSON.stringify(item.entry)}`);
    if (item.note) lines.push(`  ${item.note}`);
    if (item.error) lines.push(`  ${item.error}`);
    if (item.backup) lines.push(`  备份：${item.backup}`);
  }
  const written = results.filter((item) => item.applied).length;
  const pending = results.filter((item) => item.action === "write").length;
  const summary = apply
    ? `${written} 个已写入；宿主重启（或重连 MCP）后生效`
    : pending ? `${pending} 个待写入。加 --apply 写入（原文件先备份）` : "没有需要改动的";
  return { lines, summary };
}

async function main() {
  const options = parseArgs(process.argv.slice(2));
  if (options.help) {
    process.stdout.write(`AgentDock 宿主安装器\n\n  node tools/bridge/install.mjs                      预览全部宿主\n  node tools/bridge/install.mjs --apply              写入\n  node tools/bridge/install.mjs --apply --remove     卸载\n  node tools/bridge/install.mjs --agent <id>[,<id>]  只处理这些 Agent\n  node tools/bridge/install.mjs --json               机器可读输出\n`);
    return 0;
  }
  const results = await run(options);
  if (options.json) {
    process.stdout.write(JSON.stringify(results, null, 2) + "\n");
  } else {
    const { lines, summary } = formatReport(results, options);
    process.stdout.write(`${lines.join("\n")}\n\n${summary}\n`);
  }
  return exitCode(results, options);
}

if (process.argv[1] && path.resolve(process.argv[1]).toLowerCase() === fileURLToPath(import.meta.url).toLowerCase()) {
  main().then(
    (code) => { process.exitCode = code; },
    (error) => { process.stderr.write(`安装器出错：${error.message}\n`); process.exitCode = 1; },
  );
}
