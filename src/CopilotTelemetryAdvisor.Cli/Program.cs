using System.Text;
using CopilotTelemetryAdvisor.Cli;

try
{
    Console.OutputEncoding = Encoding.UTF8;
}
catch (IOException)
{
    // Ignore when stdout is redirected without an attached console handle
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    if (!cts.IsCancellationRequested)
    {
        e.Cancel = true;
        cts.Cancel();
    }
};

return await CliRunner.RunAsync(args, Console.Out, Console.Error, cancellationToken: cts.Token);
