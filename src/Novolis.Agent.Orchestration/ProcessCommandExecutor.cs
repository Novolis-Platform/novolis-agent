using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Novolis.Agent.Orchestration;

/// <summary>Runs a process without a shell and exposes stdout, stderr, and the final exit code as events.</summary>
public sealed class ProcessCommandExecutor : ICommandExecutor
{
    public async IAsyncEnumerable<CommandOutput> ExecuteAsync(
        CommandSpec command,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var startInfo = new ProcessStartInfo
        {
            FileName = command.FileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        if (!string.IsNullOrWhiteSpace(command.WorkingDirectory))
            startInfo.WorkingDirectory = command.WorkingDirectory;

        foreach (var argument in command.Arguments)
            startInfo.ArgumentList.Add(argument);

        foreach (var pair in command.Environment)
            startInfo.Environment[pair.Key] = pair.Value;

        using var process = new Process { StartInfo = startInfo };
        Exception? startException = null;
        var started = false;
        try
        {
            started = process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            startException = ex;
        }

        if (!started)
        {
            yield return new CommandOutput
            {
                Kind = CommandOutputKind.Failed,
                Text = startException?.Message ?? $"Could not start '{command.FileName}'.",
            };
            yield return new CommandOutput { Kind = CommandOutputKind.Exited, ExitCode = 127 };
            yield break;
        }

        var channel = Channel.CreateUnbounded<CommandOutput>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
        using var processCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pump = PumpAsync(process, channel.Writer, processCts.Token);

        try
        {
            await foreach (var output in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                yield return output;

            await pump.ConfigureAwait(false);
        }
        finally
        {
            if (!process.HasExited)
            {
                processCts.Cancel();
                TryKill(process);
            }

            try
            {
                await pump.ConfigureAwait(false);
            }
            catch
            {
                // The consumer already received the process failure, if any.
            }
        }
    }

    private static async Task PumpAsync(
        Process process,
        ChannelWriter<CommandOutput> writer,
        CancellationToken cancellationToken)
    {
        try
        {
            var stdout = PumpStreamAsync(process.StandardOutput, CommandOutputKind.StandardOutput, writer, cancellationToken);
            var stderr = PumpStreamAsync(process.StandardError, CommandOutputKind.StandardError, writer, cancellationToken);
            await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(cancellationToken)).ConfigureAwait(false);
            await writer.WriteAsync(
                    new CommandOutput { Kind = CommandOutputKind.Exited, ExitCode = process.ExitCode },
                    CancellationToken.None)
                .ConfigureAwait(false);
            writer.TryComplete();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            writer.TryComplete();
        }
        catch (Exception ex)
        {
            writer.TryComplete(ex);
        }
    }

    private static async Task PumpStreamAsync(
        TextReader reader,
        CommandOutputKind kind,
        ChannelWriter<CommandOutput> writer,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
                return;

            await writer.WriteAsync(new CommandOutput { Kind = kind, Text = line }, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // The process may have exited between HasExited and Kill.
        }
    }
}
