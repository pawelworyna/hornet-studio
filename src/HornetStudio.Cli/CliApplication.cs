using System.CommandLine;
using HornetStudio.Cli.Commands;
using HornetStudio.Cli.Output;

namespace HornetStudio.Cli;

/// <summary>
/// Entry builder and execution pipeline for HornetStudio CLI (<c>hornet</c>).
/// </summary>
public static class CliApplication
{
    public static RootCommand BuildRootCommand(CliRuntime runtime, GlobalCliOptions globals)
    {
        var root = new RootCommand("HornetStudio CLI (hornet) — multi-engine database & BaaS workbench for humans and AI agents");
        globals.RegisterOn(root);

        root.Subcommands.Add(ConnectionsCommand.Build(runtime, globals));
        root.Subcommands.Add(QueryCommand.Build(runtime, globals));
        root.Subcommands.Add(SchemaCommand.Build(runtime, globals));
        root.Subcommands.Add(ExportCommand.Build(runtime, globals));
        root.Subcommands.Add(ImportCommand.Build(runtime, globals));
        root.Subcommands.Add(BackupRestoreCommands.BuildBackup(runtime, globals));
        root.Subcommands.Add(BackupRestoreCommands.BuildRestore(runtime, globals));
        root.Subcommands.Add(OpenCommand.Build(runtime, globals));
        root.Subcommands.Add(VersionCommand.Build(runtime, globals));

        return root;
    }

    public static async Task<int> RunAsync(string[] args, CliRuntime? runtime = null, CancellationToken ct = default)
    {
        runtime ??= CliRuntime.CreateDefault();
        var globals = new GlobalCliOptions();
        var root = BuildRootCommand(runtime, globals);

        var parseResult = root.Parse(args);
        if (parseResult.Errors.Count > 0)
        {
            OutputFormat errFormat;
            try
            {
                errFormat = globals.GetOutputFormat(parseResult, runtime);
            }
            catch
            {
                errFormat = args.Contains("--json", StringComparer.OrdinalIgnoreCase)
                    ? OutputFormat.Json
                    : OutputFormat.Table;
            }

            var writer = new CliOutputWriter(runtime);
            var joined = string.Join("; ", parseResult.Errors.Select(e => e.Message));
            writer.WriteError(errFormat, "cli.parse", new CliException(
                CliExitCodes.UsageError,
                "USAGE_ERROR",
                joined,
                "Run with --help to inspect command usage."));
            return CliExitCodes.UsageError;
        }

        var invocationConfig = new InvocationConfiguration
        {
            Output = runtime.Out,
            Error = runtime.Error
        };

        return await parseResult.InvokeAsync(invocationConfig, ct);
    }
}
