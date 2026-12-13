import { spawn } from "node:child_process";
import { mkdir, stat } from "node:fs/promises";
import { existsSync } from "node:fs";
import path from "node:path";
import os from "node:os";
import { fileURLToPath } from "node:url";

// 从本机已安装软件自动提取真实应用图标，作为 Agent 在塔台里的头像。
//
// 用法：
//   import { extractVendorIcon, extractExeIcon, iconFileUrl, agentIconsDirectory } from "../connector/vendor-icon.mjs";
//   const png = await extractVendorIcon({ agentId: "codex", keywords: ["Codex"] });
//   // png 为本地 PNG 绝对路径，或 null（提取失败，调用方回退字母头像）
//
// 提取结果缓存在 %LOCALAPPDATA%\AgentDock\icons\<agentId>.png，7 天内直接复用；
// 软件升级换图标后最多延迟 7 天刷新，也可以传 force: true 强制重提取。
// 原则：只用目标软件自身的真实图标资源，不做任何生成/手绘图标。

const HERE = path.dirname(fileURLToPath(import.meta.url));

export function agentIconsDirectory() {
  const base = process.env.LOCALAPPDATA || path.join(os.homedir(), "AppData", "Local");
  return path.join(base, "AgentDock", "icons");
}

export function iconFileUrl(localPath) {
  return "file:///" + path.resolve(localPath).replaceAll("\\", "/");
}

const CACHE_DAYS = 7;

export async function extractVendorIcon({ agentId, keywords, force = false, logger = () => {} }) {
  if (!agentId || !/^[a-z0-9._-]+$/i.test(agentId)) {
    throw new Error("extractVendorIcon: agentId is required.");
  }
  const keyword = (Array.isArray(keywords) ? keywords : [keywords])
    .filter(Boolean)
    .join("|");
  if (!keyword) return null;

  const dir = agentIconsDirectory();
  await mkdir(dir, { recursive: true });
  const outPng = path.join(dir, `${agentId}.png`);

  if (!force && existsSync(outPng)) {
    try {
      const info = await stat(outPng);
      if (Date.now() - info.mtimeMs < CACHE_DAYS * 24 * 3600 * 1000) {
        return outPng;
      }
    } catch { }
  }

  const result = await runPowerShellExtract(keyword, outPng);
  if (result.ok && existsSync(outPng)) {
    logger(`vendor icon extracted for ${agentId}: ${result.source ?? outPng}`);
    return outPng;
  }
  logger(`vendor icon extraction failed for ${agentId}: ${result.error ?? "not found"}`);
  return null;
}

// 已知主程序 exe（模型/连接器直接给出路径）时，提取它的图标资源。
// 返回 PNG 本地路径或 null。
export async function extractExeIcon({ agentId, exePath, iconIndex = 0, force = false, logger = () => {} }) {
  if (!agentId || !exePath) return null;
  const clean = exePath.trim().replaceAll('"', "");
  if (!/\.exe$/i.test(clean) || !existsSync(clean)) return null;
  const dir = agentIconsDirectory();
  await mkdir(dir, { recursive: true });
  const outPng = path.join(dir, `${agentId}.png`);
  if (!force && existsSync(outPng)) {
    try {
      const info = await stat(outPng);
      if (Date.now() - info.mtimeMs < CACHE_DAYS * 24 * 3600 * 1000) {
        return outPng;
      }
    } catch { }
  }
  const result = await runPowerShellExtract(agentId, outPng, iconIndex, clean);
  if (result.ok && existsSync(outPng)) {
    logger(`exe icon extracted for ${agentId}: ${clean}`);
    return outPng;
  }
  logger(`exe icon extraction failed for ${agentId}: ${result.error ?? "no icon resource"}`);
  return null;
}

function runPowerShellExtract(keyword, outPng, iconIndex = 0, exePath = "") {
  const script = path.join(HERE, "vendor-icon.ps1");
  const baseArgs = [
    "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
    "-File", script, "-Keyword", keyword, "-OutPng", outPng,
    "-IconIndex", String(iconIndex),
  ];
  if (exePath) {
    baseArgs.push("-ExePath", exePath);
  }
  // 首选 pwsh（PowerShell 7，UTF-8 友好）；没有 pwsh 的机器回退 Windows PowerShell。
  const shells = ["pwsh.exe", "powershell.exe"];
  return new Promise((resolve) => {
    const attempt = (index) => {
      if (index >= shells.length) {
        resolve({ ok: false, error: "no PowerShell host available" });
        return;
      }
      const child = spawn(shells[index], baseArgs, { windowsHide: true });
      let stdout = "";
      let stderr = "";
      const timer = setTimeout(() => {
        child.kill();
        resolve({ ok: false, error: "timeout" });
      }, 30_000);
      child.stdout.on("data", (d) => { stdout += d.toString(); });
      child.stderr.on("data", (d) => { stderr += d.toString(); });
      child.on("error", (error) => {
        clearTimeout(timer);
        if (error.code === "ENOENT") {
          attempt(index + 1);
        } else {
          resolve({ ok: false, error: error.message });
        }
      });
      child.on("close", (code) => {
        clearTimeout(timer);
        if (code === 0) {
          resolve({ ok: true, source: stdout.trim() });
        } else {
          // 脚本自身退出码非 0 = 没找到候选图标，不需要换宿主重试。
          resolve({ ok: false, error: stderr.trim().slice(0, 300) || `exit ${code}` });
        }
      });
    };
    attempt(0);
  });
}
