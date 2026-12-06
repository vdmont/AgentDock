# Optional CLI adapter base

This project contains only the generic `CliAgentAdapterBase`. It is an optional helper for connectors that own a CLI execution path.

AgentDock.Service does not reference or register any adapter from this project. There are no built-in vendor Agents, private installation-path probes, demo adapters, or automatic `.mcp.json` mutation.

A connector that uses this base must:

- declare its own executable discovery rules;
- implement a real capability probe;
- emit an explicit non-empty `Completed` event;
- report failures honestly;
- clean up temporary workspace configuration in all exit paths.

The preferred integration is the generic callback protocol in `docs/AGENT_CONNECTOR_GUIDE.md`.
