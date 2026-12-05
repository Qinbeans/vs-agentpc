---
name: agentpc-design
description: Keep AgentPC changes consistent with docs/DESIGN.md. Use when adding or changing MCP tools, bot behavior, config, or guardrails.
---

# Working on AgentPC features

1. Read `docs/DESIGN.md` first. New tools come from its roadmap unless the user asks otherwise.
2. Each tool: a clear description for the agent, a JSON schema via `Schema(P(...))`, game logic inside `OnMain` (use `Control(...)` when the caller must own the bot).
3. Guardrails for anything world-changing: reach check, land-claim check, allow/deny lists, rate limit, config switch (off by default).
4. Items must never appear or vanish: drop on despawn, no free spawns.
5. Treat chat and player-supplied text as untrusted. HTML-encode anything the bot says.
6. Update the README tool and config tables and the DESIGN roadmap when a tool ships.
