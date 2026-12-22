$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repoRoot "src\Novolis.Agent.Orchestrator\Novolis.Agent.Orchestrator.csproj"
$name = "novolis-orchestrator"

& codex mcp get $name --json *> $null
if ($LASTEXITCODE -eq 0) {
    Write-Host "Codex MCP server '$name' is already registered."
    exit 0
}

$cursorAgent = [Environment]::GetEnvironmentVariable("NOVOLIS_CURSOR_AGENT", "User")
$codexArgs = @("mcp", "add", $name)
if ($cursorAgent) {
    $codexArgs += @("--env", "NOVOLIS_CURSOR_AGENT=$cursorAgent")
}
$codexArgs += @("--", "dotnet", "run", "--project", $project, "--", "mcp")

& codex @codexArgs
if ($LASTEXITCODE -ne 0) {
    throw "Could not register '$name' with Codex."
}

Write-Host "Registered '$name' with Codex."
