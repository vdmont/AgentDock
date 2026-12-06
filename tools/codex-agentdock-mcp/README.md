# Codex AgentDock connector

This is a thin Codex CLI adapter over the shared runtime in [`connector/`](../../connector/README.md). It is not added to `PATH`.

## Architecture

```text
Codex MCP client
  -> stdio bridge -> AgentDock /mcp

AgentDock
  -> loopback callback -> this connector -> codex exec
  <- progress / complete / failure
```

The shared connector runtime implements the protocol. This directory only provides the Codex adapter:

- stdio MCP forwarding and tool discovery;
- schedulable Agent registration with a dynamically assigned loopback callback;
- heartbeat maintenance and persistent mount history;
- task execution through `codex exec` inside the assigned Git worktree;
- explicit progress, completion, and failure callbacks;
- an offline `stdin-json` launch spec for one-shot tasks without a new interactive chat.

Normal exit calls `detach`, not `unregister`, so the mount remains available for the next task.

## Security

- The token is read from `%LOCALAPPDATA%\AgentDock\service-token`.
- The token is never written to the manifest, Codex config, or logs.
- Callback requests require `X-AgentDock-Token`.
- Callback and service URLs must be local loopback URLs.
- Child Codex processes run in the assigned worktree with `workspace-write`.
- The default approval policy is `on-request`; unattended bypass must be explicitly enabled with `AGENTDOCK_CODEX_APPROVAL_POLICY`.
- The trusted local AgentDock MCP server is approved explicitly; other approval-dependent operations are not bypassed.

## Tests

With AgentDock.Service running, the proxy contract test is:

```powershell
node .\tools\codex-agentdock-mcp\test-stdio.mjs
node .\connector\selftest.mjs
```

The full protocol 2 callback test should run in the same Windows user context
as AgentDock.Service because it creates a temporary Git repository and launches
a nested Codex execution:

```powershell
node .\tools\codex-agentdock-mcp\test-e2e.mjs
```

The E2E test verifies registration, callback authentication, MCP task creation,
AgentDock task dispatch, `codex exec`, explicit completion, and task messages.

## Codex registration

The connector is registered globally as `agentdock`:

```powershell
codex mcp add agentdock -- ".\tools\codex-agentdock-mcp\agentdock-mcp.cmd"
```

Open a new Codex chat after changing the connector so the new process and tools
are loaded.

## Local tools

The connector forwards the full AgentDock MCP tool list, including:

- `agentdock_register`
- `agentdock_heartbeat`
- `agentdock_detach`
- `agentdock_list_agents`
- `agentdock_create_task`
- `agentdock_state`
- `agentdock_delegate`
- `agentdock_wait_task`
- `agentdock_report_progress`
- `agentdock_complete_task`
- `agentdock_fail_task`
- `agentdock_request_input`
- `agentdock_send_message`

It adds `agentdock_connector_status` for registration, callback, heartbeat, and
active-task diagnostics.
