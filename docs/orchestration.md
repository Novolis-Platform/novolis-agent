# Novolis Agent Orchestrator

`Novolis.Agent.Orchestration` is the local control plane for delegating scoped implementation work to coding-agent providers. The first provider is Cursor's headless CLI; the provider boundary is `ICodingAgent`, so Codex can remain the administrative and verification layer.

The executable is `Novolis.Agent.Orchestrator`.

## Install and verify

The adapter expects the standalone Cursor Agent CLI command `agent` by default. On Windows, install the official CLI with:

```powershell
irm 'https://cursor.com/install?win32=true' | iex
```

If it is installed elsewhere, point the adapter at it:

```powershell
$env:NOVOLIS_CURSOR_AGENT = "C:\path\to\agent.exe"
dotnet run --project .\src\Novolis.Agent.Orchestrator -- doctor
```

Authenticate the CLI once before dispatching a task:

```powershell
agent login
```

The login flow opens Cursor's browser authentication and stores the CLI credentials locally. A configured `CURSOR_API_KEY` can be used instead for unattended environments.

The adapter invokes the agent with `--print --output-format stream-json`, captures stdout/stderr as structured progress, and never sends the prompt through a shell. Automatic approval is disabled unless a task explicitly sets `autoApprove`.

## Register the MCP server with Codex

From this repository:

```powershell
pwsh -File .\scripts\register-codex-orchestrator.ps1
codex mcp list
```

The registration launches the server with `dotnet run ... mcp`. The server is long-lived and stores its JSONL journal under the local application-data directory, not in the worktree.

## MCP tools

The server exposes these tools through `AgentMcpStdioTransport`:

| Tool | Purpose |
| --- | --- |
| `novolis-orchestrator_list_pending_tasks` | List queued and active runs |
| `novolis-orchestrator_dispatch_task` | Create an isolated worktree and start a provider |
| `novolis-orchestrator_get_agent_status` | Read one run or all runs |
| `novolis-orchestrator_inspect_changes` | Read Git status and diff statistics |
| `novolis-orchestrator_run_quality_gates` | Re-run the configured gates |
| `novolis-orchestrator_cancel_task` | Cancel a run while preserving its worktree |

`dispatch_task` accepts `qualityGatesJson` when deterministic verification is needed:

```json
[
  {
    "name": "tests",
    "command": "dotnet",
    "arguments": ["test", "Novolis.Agent.slnx", "--no-restore"]
  }
]
```

The orchestrator automatically creates a detached Git worktree, runs the agent there, runs each gate in order, and leaves the worktree available for review. A task can opt out with `useWorktree: false`, but that should be reserved for explicitly isolated repositories. When the source repository contains uncommitted work that the agent must see, set `includeDirtyChanges: true`; this overlays tracked changes and non-ignored untracked files into the isolated worktree without changing the source checkout.

## Direct CLI smoke run

```powershell
dotnet run --project .\src\Novolis.Agent.Orchestrator -- run `
  --repo "D:\novolis\novolis-agent" `
  --prompt "Inspect the repository and report one safe documentation improvement." `
  --worktree-root "D:\novolis\_scratch\orchestrator-worktrees" `
  --include-dirty `
  --gate 'tests|dotnet|test|Novolis.Agent.slnx|--no-restore'
```

The direct command waits for completion and prints queued and final JSON. MCP dispatch is the intended long-lived mode because it keeps the scheduler and run journal alive across multiple tasks.

## Design boundaries

- The orchestrator owns scheduling, worktree lifecycle, status, journal, cancellation, Git inspection, and quality gates.
- Providers own only their process invocation and provider-specific event parsing.
- Process arguments use `ProcessStartInfo.ArgumentList`; no shell interpolation is used.
- Worktrees are preserved by default. Cleanup is opt-in through `keepWorktree: false`.
- Cursor's subscription, API-key, and model economics remain external provider concerns; the adapter records exit status and output but does not assume billing semantics.
