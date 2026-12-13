@echo off
rem Codex config.toml 的兼容入口：等价于 node tools/bridge/server.mjs + AGENTDOCK_AGENTS=codex
setlocal
set AGENTDOCK_AGENTS=codex
node "%~dp0server.mjs" %*
