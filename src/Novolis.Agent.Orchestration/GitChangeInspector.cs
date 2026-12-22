using System.Text;

namespace Novolis.Agent.Orchestration;

public sealed class GitChangeInspector : IGitChangeInspector
{
    private readonly ICommandExecutor _executor;

    public GitChangeInspector(ICommandExecutor executor)
    {
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
    }

    public async Task<GitChangeSet> InspectAsync(
        string worktreePath,
        CancellationToken cancellationToken = default)
    {
        var path = Path.GetFullPath(worktreePath);
        var status = await RunGitAsync(path, ["status", "--short", "--branch"], cancellationToken).ConfigureAwait(false);
        var diffStat = await RunGitAsync(path, ["diff", "--stat"], cancellationToken).ConfigureAwait(false);
        if (status.ExitCode != 0)
            throw new InvalidOperationException($"Could not inspect '{path}'.{Environment.NewLine}{status.Text}");

        var statusLines = status.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var branch = statusLines.FirstOrDefault()?.Trim() ?? "";
        var files = statusLines
            .Skip(1)
            .Select(ParseStatusPath)
            .Where(file => !string.IsNullOrWhiteSpace(file))
            .ToArray();

        return new GitChangeSet
        {
            WorktreePath = path,
            Branch = branch,
            Status = status.Text.Trim(),
            DiffStat = diffStat.Text.Trim(),
            Files = files,
        };
    }

    private async Task<GitCommandOutput> RunGitAsync(
        string worktreePath,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        var exitCode = 127;
        await foreach (var item in _executor.ExecuteAsync(
                           new CommandSpec
                           {
                               FileName = "git",
                               Arguments = ["-C", worktreePath, .. arguments],
                               WorkingDirectory = worktreePath,
                           },
                           cancellationToken)
                           .ConfigureAwait(false))
        {
            if (item.Text is not null)
                text.AppendLine(item.Text);
            if (item.Kind == CommandOutputKind.Exited)
                exitCode = item.ExitCode ?? 127;
        }

        return new GitCommandOutput(exitCode, text.ToString());
    }

    private static string ParseStatusPath(string line)
    {
        if (line.Length < 4)
            return line.Trim();

        var path = line[3..].Trim();
        var renameSeparator = path.IndexOf(" -> ", StringComparison.Ordinal);
        return renameSeparator >= 0 ? path[(renameSeparator + 4)..].Trim() : path;
    }

    private sealed record GitCommandOutput(int ExitCode, string Text);
}
