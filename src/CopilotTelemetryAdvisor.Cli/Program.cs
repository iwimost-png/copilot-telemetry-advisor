using System.Text;
using CopilotTelemetryAdvisor.Cli;

Console.OutputEncoding = Encoding.UTF8;
return await CliRunner.RunAsync(args, Console.Out, Console.Error);
