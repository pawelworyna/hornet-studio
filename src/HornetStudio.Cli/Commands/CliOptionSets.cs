using System.CommandLine;
using HornetStudio.Cli.Output;
using HornetStudio.Core.Domain.Models;

namespace HornetStudio.Cli.Commands;

public sealed class GlobalCliOptions
{
    public Option<string?> Format { get; } = new("--format", "-f")
    {
        Description = "Output format: table, json, jsonl, csv, markdown",
        Recursive = true
    };

    public Option<bool> Json { get; } = new("--json")
    {
        Description = "Shorthand for --format json (machine-readable output envelope)",
        Recursive = true
    };

    public Option<string?> DataDir { get; } = new("--data-dir")
    {
        Description = "Override HornetStudio profile storage directory",
        Recursive = true
    };

    public Option<string?> MasterPassword { get; } = new("--master-password")
    {
        Description = "Master password to unlock encrypted credential vault (prefer HORNET_MASTER_PASSWORD env var)",
        Recursive = true
    };

    public Option<bool> NonInteractive { get; } = new("--non-interactive")
    {
        Description = "Never block waiting for interactive terminal prompts (recommended for CI & AI agents)",
        Recursive = true
    };

    public Option<bool> NoColor { get; } = new("--no-color")
    {
        Description = "Disable ANSI color codes in output",
        Recursive = true
    };

    public Option<bool> Quiet { get; } = new("--quiet", "-q")
    {
        Description = "Suppress informational messages on stderr",
        Recursive = true
    };

    public Option<bool> Verbose { get; } = new("--verbose", "-v")
    {
        Description = "Include detailed diagnostics on stderr",
        Recursive = true
    };

    public GlobalCliOptions()
    {
        Format.AcceptOnlyFromAmong("table", "tbl", "json", "jsonl", "ndjson", "csv", "md", "markdown");
    }

    public void RegisterOn(RootCommand root)
    {
        root.Options.Add(Format);
        root.Options.Add(Json);
        root.Options.Add(DataDir);
        root.Options.Add(MasterPassword);
        root.Options.Add(NonInteractive);
        root.Options.Add(NoColor);
        root.Options.Add(Quiet);
        root.Options.Add(Verbose);
    }

    public OutputFormat GetOutputFormat(ParseResult parseResult, CliRuntime runtime) =>
        OutputFormatParser.Parse(
            parseResult.GetValue(Format),
            parseResult.GetValue(Json),
            runtime.GetEnvironmentVariable("HORNET_OUTPUT_FORMAT"));
}

public sealed class ConnectionOptionSet
{
    public Option<string?> Connection { get; } = new("--connection", "-c")
    {
        Description = "Saved connection profile name or ID (or set HORNET_CONNECTION)"
    };

    public Option<string?> Url { get; } = new("--url", "-u")
    {
        Description = "Database URI or file path (e.g. postgres://user:pass@host/db, sqlite:///app.db)"
    };

    public Option<string?> ConnectionString { get; } = new("--connection-string")
    {
        Description = "Raw driver connection string (requires --type)"
    };

    public Option<string?> Type { get; } = new("--type")
    {
        Description = "Explicit database engine type (PostgreSql, Sqlite, MySql, Firebird, etc.)"
    };

    public Option<string?> Database { get; } = new("--database", "-d")
    {
        Description = "Override default database/catalog name"
    };

    public Option<bool> ReadOnly { get; } = new("--read-only")
    {
        Description = "Enforce strict read-only guardrails (blocks writes, DDL, and mutating commands)"
    };

    public void AttachTo(Command command)
    {
        command.Options.Add(Connection);
        command.Options.Add(Url);
        command.Options.Add(ConnectionString);
        command.Options.Add(Type);
        command.Options.Add(Database);
        command.Options.Add(ReadOnly);
    }

    public Task<ConnectionConfig> ResolveAsync(
        ParseResult parseResult,
        CliRuntime runtime,
        GlobalCliOptions globals,
        CliServiceScope scope,
        CancellationToken ct)
    {
        return runtime.ResolveConnectionConfigAsync(
            scope,
            parseResult.GetValue(Connection),
            parseResult.GetValue(Url),
            parseResult.GetValue(ConnectionString),
            parseResult.GetValue(Type),
            parseResult.GetValue(Database),
            parseResult.GetValue(ReadOnly),
            parseResult.GetValue(globals.MasterPassword),
            parseResult.GetValue(globals.NonInteractive),
            ct);
    }
}

public static class CliCommandExecutor
{
    public static async Task<int> ExecuteAsync(
        string commandName,
        ParseResult parseResult,
        CliRuntime runtime,
        GlobalCliOptions globals,
        Func<CliServiceScope, CliOutputWriter, OutputFormat, Task> action)
    {
        var writer = new CliOutputWriter(runtime);
        OutputFormat format = OutputFormat.Table;
        var verbose = false;

        try
        {
            format = globals.GetOutputFormat(parseResult, runtime);
            verbose = parseResult.GetValue(globals.Verbose);
            var dataDir = parseResult.GetValue(globals.DataDir);

            using var scope = runtime.CreateScope(dataDir);
            await action(scope, writer, format);
            return CliExitCodes.Success;
        }
        catch (CliException ex)
        {
            writer.WriteError(format, commandName, ex);
            return ex.ExitCode;
        }
        catch (OperationCanceledException)
        {
            writer.WriteError(format, commandName, new CliException(
                CliExitCodes.GeneralError,
                "OPERATION_CANCELLED",
                "Operation was cancelled or exceeded timeout."));
            return CliExitCodes.GeneralError;
        }
        catch (FileNotFoundException ex)
        {
            writer.WriteError(format, commandName, new CliException(
                CliExitCodes.NotFound,
                "FILE_NOT_FOUND",
                ex.Message));
            return CliExitCodes.NotFound;
        }
        catch (Exception ex)
        {
            var exitCode = IsConnectionException(ex) ? CliExitCodes.ConnectionError : CliExitCodes.GeneralError;
            var code = exitCode == CliExitCodes.ConnectionError ? "CONNECTION_ERROR" : "COMMAND_FAILED";
            var msg = verbose ? ex.ToString() : ex.Message;

            writer.WriteError(format, commandName, new CliException(exitCode, code, msg));
            return exitCode;
        }
    }

    private static bool IsConnectionException(Exception ex)
    {
        var typeName = ex.GetType().Name;
        var msg = ex.Message;
        return typeName.Contains("Socket", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Ssh", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Auth", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("password authentication", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("Access denied", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("Connection refused", StringComparison.OrdinalIgnoreCase)
            || msg.Contains("Unable to connect", StringComparison.OrdinalIgnoreCase);
    }
}
