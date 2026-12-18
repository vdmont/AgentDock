import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";

// server.mjs 一加载就启动 stdio MCP 服务器，没法 import 进来测；
// 这里静态检查它的源码，防止回归到「request id 传 null」。

// 从 openParenIndex（指向 "("）起按顶层逗号切分实参，跟踪括号嵌套与字符串。
function splitArguments(source, openParenIndex) {
  const args = [];
  let current = "";
  let depth = 1;
  let quote = null;
  for (let i = openParenIndex + 1; i < source.length; i++) {
    const ch = source[i];
    if (quote) {
      current += ch;
      if (ch === "\\") {
        current += source[i + 1];
        i++;
      } else if (ch === quote) {
        quote = null;
      }
      continue;
    }
    if (ch === '"' || ch === "'" || ch === "`") {
      quote = ch;
    } else if (ch === "(" || ch === "{" || ch === "[") {
      depth++;
    } else if (ch === ")" || ch === "}" || ch === "]") {
      depth--;
      if (depth === 0) {
        args.push(current.trim());
        return args;
      }
    }
    if (ch === "," && depth === 1) {
      args.push(current.trim());
      current = "";
      continue;
    }
    current += ch;
  }
  throw new Error("callMcp( … ) 括号不成对");
}

export function toolsCallRequestIds(source) {
  const thirdArgs = [];
  for (const match of source.matchAll(/\.callMcp\(/g)) {
    const args = splitArguments(source, match.index + match[0].length - 1);
    if (args[0] === '"tools/call"') thirdArgs.push(args[2]);
  }
  return thirdArgs;
}

const source = await readFile(new URL("../../tools/bridge/server.mjs", import.meta.url), "utf8");

test("桥内每个 callMcp(\"tools/call\") 的第三个参数（request id）都存在且不是 null", () => {
  const thirdArgs = toolsCallRequestIds(source);
  assert.equal(thirdArgs.length, 7, "桥内应有 7 处 callMcp(\"tools/call\")");
  assert.ok(thirdArgs.every((arg) => arg && arg !== "null" && arg !== "undefined"), thirdArgs.join(" | "));
});

test("守护检查本身能识别出「request id 传 null」的写法", () => {
  const buggy = [
    'composite.callMcp("tools/call", { name: "x", arguments: { a: 1 } }, null, 15_000);',
    'composite.callMcp(\n  "tools/call",\n  { name: "x", arguments: { a: f(a, b) } },\n  null,\n  15_000,\n);',
  ].join("\n");
  assert.deepEqual(toolsCallRequestIds(buggy), ["null", "null"]);
});
