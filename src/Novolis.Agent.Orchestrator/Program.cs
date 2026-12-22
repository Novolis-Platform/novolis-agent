using System.Text.Json;
using Novolis.Agent.Orchestration;
using Novolis.Agent.Surface;

namespace Novolis.Agent.Orchestrator;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var registry = new AgentRegistry();
        registry.Register(new CursorCodingAgent(
            new ProcessCommandExecutor(),
            new CursorCodingAgentOptions
            {
                Executable = Environment.GetEnvironmentVariable("NOVOLIS_CURSOR_AGENT") ?? "agent",
            }));

        await using var orchestrator = new AgentOrchestrator(registry);
        var host = new OrchestratorAgentHost(orchestrator);
        var command = args.FirstOrDefault()?.ToLowerInvariant() ?? "help";

        return command switch
        {
            "mcp" => await RunMcpAsync(host),
            "run" => await RunTaskAsync(orchestrator, args.Skip(1).ToArray()),
            "doctor" => await RunDoctorAsync(),
            "help" or "--help" or "-h" => PrintHelp(),
            _ => PrintHelp($"Unknown command '{command}'."),
        };
    }

    private static async Task<int> RunMcpAsync(OrchestratorAgentHost host)
    {
        await using var mcp = new AgentMcpStdioTransport(host, host.Definition);
        await mcp.RunUntilEofAsync().ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> RunTaskAsync(
        AgentOrchestrator orchestrator,
        IReadOnlyList<string> args)
    {
        var repository = Option(args, "--repo")
                         ?? throw new ArgumentException("run requires --repo <path>.");
        var prompt = Option(args, "--prompt")
                     ?? throw new ArgumentException("run requires --prompt <text>.");
        var task = new AgentTask
        {
            Id = Option(args, "--id") ?? $"cursor-cli-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}",
            Prompt = prompt,
            RepositoryPath = repository,
            Model = Option(args, "--model"),
            WorktreeRoot = Option(args, "--worktree-root"),
            UseWorktree = !HasFlag(args, "--no-worktree"),
            IncludeDirtyChanges = HasFlag(args, "--include-dirty"),
            KeepWorktree = !HasFlag(args, "--remove-worktree"),
            AutoApprove = HasFlag(args, "--auto-approve"),
            Timeout = TimeSpan.FromSeconds(ParseInt(Option(args, "--timeout-seconds"), 1800)),
            QualityGates = ParseGates(args),
        };

        var queued = orchestrator.Dispatch(task);
        PrintJson(queued);
        var completed = await orchestrator.WaitAsync(task.Id).ConfigureAwait(false);
        PrintJson(completed);
        return completed.Status == AgentRunStatus.Succeeded ? 0 : 1;
    }

    private static async Task<int> RunDoctorAsync()
    {
        var executable = Environment.GetEnvironmentVariable("NOVOLIS_CURSOR_AGENT") ?? "agent";
        var prefix = Environment.GetEnvironmentVariable("NOVOLIS_CURSOR_AGENT_PREFIX")
            ?.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            ?? [];
        var output = new List<string>();
        var exitCode = 127;
        await foreach (var item in new ProcessCommandExecutor().ExecuteAsync(new CommandSpec
                           {
                               FileName = executable,
                               Arguments = [.. prefix, "--version"],
                           }))
        {
            if (!string.IsNullOrWhiteSpace(item.Text))
                output.Add(item.Text);
            if (item.Kind == CommandOutputKind.Exited)
                exitCode = item.ExitCode ?? 127;
        }

        PrintJson(new
        {
            cursorAgentExecutable = executable,
            available = exitCode == 0,
            exitCode,
            output,
            hint = exitCode == 0
                ? "Cursor Agent CLI is available."
                : "Install Cursor Agent CLI or set NOVOLIS_CURSOR_AGENT to its executable.",
        });
        return exitCode == 0 ? 0 : 1;
    }

    private static IReadOnlyList<QualityGate> ParseGates(IReadOnlyList<string> args)
    {
        var gates = new List<QualityGate>();
        for (var index = 0; index < args.Count; index++)
        {
            if (!string.Equals(args[index], "--gate", StringComparison.OrdinalIgnoreCase))
                continue;
            if (index + 1 >= args.Count)
                throw new ArgumentException("--gate requires name|command|argument... .");

            var parts = args[++index].Split('|', StringSplitOptions.None);
            if (parts.Length < 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
                throw new ArgumentException("A gate must use name|command|argument... .");
            gates.Add(new QualityGate
            {
                Name = parts[0],
                Command = parts[1],
                Arguments = parts.Skip(2).ToArray(),
            });
        }

        return gates;
    }

    private static string? Option(IReadOnlyList<string> args, string name)
    {
        for (var index = 0; index < args.Count - 1; index++)
        {
            if (string.Equals(args[index], name, StringComparison.OrdinalIgnoreCase))
                return args[index + 1];
        }

        return null;
    }

    private static bool HasFlag(IReadOnlyList<string> args, string name) =>
        args.Any(arg => string.Equals(arg, name, StringComparison.OrdinalIgnoreCase));

    private static int ParseInt(string? value, int fallback) =>
        value is not null && int.TryParse(value, out var parsed) && parsed > 0 ? parsed : fallback;

    private static int PrintHelp(string? error = null)
    {
        if (error is not null)
            Console.Error.WriteLine(error);
        Console.WriteLine("Novolis Agent Orchestrator");
        Console.WriteLine();
        Console.WriteLine("  mcp");
        Console.WriteLine("    Run the MCP stdio server for Codex or Cursor.");
        Console.WriteLine("  run --repo <path> --prompt <text> [options]");
        Console.WriteLine("    Run Cursor in a worktree and wait for verification.");
        Console.WriteLine("  doctor");
        Console.WriteLine("    Check whether the configured Cursor Agent CLI is available.");
        Console.WriteLine();
        Console.WriteLine("run options: --id, --model, --worktree-root, --no-worktree, --include-dirty, --remove-worktree, --auto-approve,");
        Console.WriteLine("             --timeout-seconds, --gate name|command|argument...");
        return error is null ? 0 : 2;
    }

    private static void PrintJson<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value, new JsonSerializerOptions
    {
        WriteIndented = true,
    }));
}
