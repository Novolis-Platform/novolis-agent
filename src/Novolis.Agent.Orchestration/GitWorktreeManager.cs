using System.Text;

namespace Novolis.Agent.Orchestration;

public sealed class GitWorktreeManager : IWorktreeManager
{
    private readonly ICommandExecutor _executor;

    public GitWorktreeManager(ICommandExecutor executor)
    {
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
    }

    public async Task<WorktreeHandle> CreateAsync(
        AgentTask task,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(task);
        var repositoryPath = Path.GetFullPath(task.RepositoryPath);
        if (!Directory.Exists(repositoryPath))
            throw new DirectoryNotFoundException($"Repository directory '{repositoryPath}' does not exist.");

        if (!task.UseWorktree)
        {
            return new WorktreeHandle
            {
                RepositoryPath = repositoryPath,
                Path = repositoryPath,
                IsManaged = false,
                Keep = true,
            };
        }

        var root = Path.GetFullPath(
            task.WorktreeRoot
            ?? Path.Combine(Path.GetTempPath(), "novolis-orchestrator", Sanitize(task.Id)));
        Directory.CreateDirectory(root);
        var worktreePath = Path.Combine(root, Guid.NewGuid().ToString("N"));

        var output = await RunGitAsync(
                repositoryPath,
                ["worktree", "add", "--detach", worktreePath, "HEAD"],
                cancellationToken)
            .ConfigureAwait(false);
        if (output.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Could not create a worktree for '{task.Id}'.{Environment.NewLine}{output.Text}");
        }

        var handle = new WorktreeHandle
        {
            RepositoryPath = repositoryPath,
            Path = worktreePath,
            IsManaged = true,
            Keep = task.KeepWorktree,
        };

        try
        {
            if (task.IncludeDirtyChanges)
                await OverlayDirtyChangesAsync(repositoryPath, worktreePath, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await RemoveAsync(handle, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        return handle;
    }

    public async Task RemoveAsync(WorktreeHandle worktree, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(worktree);
        if (!worktree.IsManaged)
            return;

        var fullPath = Path.GetFullPath(worktree.Path);
        var output = await RunGitAsync(
                worktree.RepositoryPath,
                ["worktree", "remove", "--force", fullPath],
                cancellationToken)
            .ConfigureAwait(false);
        if (output.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Could not remove worktree '{fullPath}'.{Environment.NewLine}{output.Text}");
        }
    }

    private async Task<GitCommandOutput> RunGitAsync(
        string repositoryPath,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        var exitCode = 127;
        await foreach (var item in _executor.ExecuteAsync(
                           new CommandSpec
                           {
                               FileName = "git",
                               Arguments = ["-C", repositoryPath, .. arguments],
                               WorkingDirectory = repositoryPath,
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

    private async Task OverlayDirtyChangesAsync(
        string repositoryPath,
        string worktreePath,
        CancellationToken cancellationToken)
    {
        var patchPath = Path.Combine(
            Path.GetTempPath(),
            $"novolis-orchestrator-{Guid.NewGuid():N}.patch");

        try
        {
            var diff = await RunGitAsync(
                    repositoryPath,
                    ["diff", "--binary", "HEAD", $"--output={patchPath}"],
                    cancellationToken)
                .ConfigureAwait(false);
            if (diff.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"Could not capture dirty tracked changes from '{repositoryPath}'.{Environment.NewLine}{diff.Text}");
            }

            if (File.Exists(patchPath) && new FileInfo(patchPath).Length > 0)
            {
                var apply = await RunGitAsync(
                        worktreePath,
                        ["apply", "--binary", patchPath],
                        cancellationToken)
                    .ConfigureAwait(false);
                if (apply.ExitCode != 0)
                {
                    throw new InvalidOperationException(
                        $"Could not apply dirty tracked changes to '{worktreePath}'.{Environment.NewLine}{apply.Text}");
                }
            }

            var untracked = await RunGitAsync(
                    repositoryPath,
                    ["ls-files", "--others", "--exclude-standard", "--full-name"],
                    cancellationToken)
                .ConfigureAwait(false);
            if (untracked.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"Could not enumerate non-ignored untracked files in '{repositoryPath}'.{Environment.NewLine}{untracked.Text}");
            }

            foreach (var relativePath in untracked.Text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                CopyUntrackedFile(repositoryPath, worktreePath, relativePath.Trim());
        }
        finally
        {
            try
            {
                if (File.Exists(patchPath))
                    File.Delete(patchPath);
            }
            catch
            {
                // A temporary patch is best-effort cleanup and must not hide the original failure.
            }
        }
    }

    private static void CopyUntrackedFile(
        string repositoryPath,
        string worktreePath,
        string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            return;

        var sourcePath = ResolveWithinRoot(repositoryPath, relativePath);
        var targetPath = ResolveWithinRoot(worktreePath, relativePath);
        if (!File.Exists(sourcePath))
            return;

        var parent = Path.GetDirectoryName(targetPath);
        if (parent is not null)
            Directory.CreateDirectory(parent);
        File.Copy(sourcePath, targetPath, overwrite: true);
    }

    private static string ResolveWithinRoot(string root, string relativePath)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                       + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(Path.Combine(root, relativePath));
        if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Git returned a path outside repository root: '{relativePath}'.");
        return fullPath;
    }

    private static string Sanitize(string value)
    {
        var chars = value.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '-').ToArray();
        var result = new string(chars).Trim('-');
        return string.IsNullOrWhiteSpace(result) ? "task" : result;
    }

    private sealed record GitCommandOutput(int ExitCode, string Text);
}
