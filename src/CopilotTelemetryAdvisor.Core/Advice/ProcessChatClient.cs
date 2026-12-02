using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using CopilotTelemetryAdvisor.Core.Options;
using Microsoft.Extensions.AI;

namespace CopilotTelemetryAdvisor.Core.Advice;

/// <summary>
/// Pluggable IChatClient adapter that invokes a local CLI tool (such as GitHub Copilot CLI)
/// by piping the composed prompt to standard input and returning standard output.
/// </summary>
public sealed class ProcessChatClient : IChatClient
{
    private readonly CopilotCliProviderOptions _options;
    private readonly ChatClientMetadata _metadata;

    public ProcessChatClient(CopilotCliProviderOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        if (string.IsNullOrWhiteSpace(_options.Executable))
            throw new ArgumentException("CopilotCli executable path/name cannot be empty.", nameof(options));

        _metadata = new ChatClientMetadata("CopilotCli", defaultModelId: _options.Executable);
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var promptText = ComposePrompt(messages);

        var psi = new ProcessStartInfo
        {
            FileName = _options.Executable,
            Arguments = _options.Arguments ?? string.Empty,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var process = new Process { StartInfo = psi };
        if (!process.Start())
            throw new InvalidOperationException($"Failed to start CLI process '{_options.Executable}'.");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(10, _options.TimeoutSeconds)));

        var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

        await process.StandardInput.WriteAsync(promptText.AsMemory(), timeoutCts.Token);
        process.StandardInput.Close();

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"CLI process '{_options.Executable}' exited with code {process.ExitCode}. Stderr: {stderr.Trim()}");
        }

        return new ChatResponse(new ChatMessage(ChatRole.Assistant, stdout.Trim()))
        {
            ModelId = _options.Executable
        };
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(messages, options, cancellationToken);
        yield return new ChatResponseUpdate(ChatRole.Assistant, response.Text);
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (serviceKey is null && serviceType == typeof(ChatClientMetadata))
            return _metadata;
        if (serviceKey is null && serviceType.IsInstanceOfType(this))
            return this;
        return null;
    }

    public void Dispose()
    {
        // Stateless per invocation
    }

    private static string ComposePrompt(IEnumerable<ChatMessage> messages)
    {
        var sb = new StringBuilder();
        foreach (var msg in messages)
        {
            if (string.IsNullOrWhiteSpace(msg.Text)) continue;
            sb.Append('[').Append(msg.Role.Value.ToUpperInvariant()).AppendLine("]");
            sb.AppendLine(msg.Text);
            sb.AppendLine();
        }
        return sb.ToString();
    }
}
