using System.CommandLine;
using HornetStudio.Core.Domain.Models;
using HornetStudio.Core.Services;
using HornetStudio.Core.Storage.Entities;

namespace HornetStudio.Cli.Commands;

public static class QueryCommand
{
    public static Command Build(CliRuntime runtime, GlobalCliOptions globals)
    {
        var connOpts = new ConnectionOptionSet();
        var sqlOpt = new Option<string?>("--sql", "-s") { Description = "SQL / MQL / command text to execute" };
        var fileOpt = new Option<string?>("--file") { Description = "Path to a .sql script file to execute" };
        var explainOpt = new Option<bool>("--explain") { Description = "Return the query execution plan instead of data rows" };
        var analyzeOpt = new Option<bool>("--analyze") { Description = "Run EXPLAIN ANALYZE where supported by the engine" };
        var maxRowsOpt = new Option<int>("--max-rows")
        {
            Description = "Maximum rows to return (0 = unlimited; protects AI agent context windows)",
            DefaultValueFactory = _ => 1000
        };
        var timeoutOpt = new Option<int>("--timeout")
        {
            Description = "Query timeout in seconds",
            DefaultValueFactory = _ => 120
        };
        var saveHistoryOpt = new Option<bool>("--save-history")
        {
            Description = "Persist executed query in HornetStudio query history"
        };

        var cmd = new Command("query", "Execute SQL or NoSQL queries from --sql, --file, or piped stdin");
        cmd.Aliases.Add("q");
        connOpts.AttachTo(cmd);
        cmd.Options.Add(sqlOpt);
        cmd.Options.Add(fileOpt);
        cmd.Options.Add(explainOpt);
        cmd.Options.Add(analyzeOpt);
        cmd.Options.Add(maxRowsOpt);
        cmd.Options.Add(timeoutOpt);
        cmd.Options.Add(saveHistoryOpt);

        cmd.SetAction((parseResult, ct) => CliCommandExecutor.ExecuteAsync(
            "query", parseResult, runtime, globals,
            async (scope, writer, format) =>
            {
                var sqlInline = parseResult.GetValue(sqlOpt);
                var sqlFile = parseResult.GetValue(fileOpt);
                var explain = parseResult.GetValue(explainOpt);
                var analyze = parseResult.GetValue(analyzeOpt);
                var maxRows = parseResult.GetValue(maxRowsOpt);
                var timeoutSeconds = parseResult.GetValue(timeoutOpt);
                var saveHistory = parseResult.GetValue(saveHistoryOpt);

                if (maxRows < 0)
                {
                    throw new CliException(CliExitCodes.UsageError, "INVALID_MAX_ROWS", "--max-rows cannot be negative.");
                }
                if (timeoutSeconds <= 0)
                {
                    throw new CliException(CliExitCodes.UsageError, "INVALID_TIMEOUT", "--timeout must be greater than 0 seconds.");
                }

                string sql;
                if (!string.IsNullOrWhiteSpace(sqlInline))
                {
                    sql = sqlInline;
                }
                else if (!string.IsNullOrWhiteSpace(sqlFile))
                {
                    if (!File.Exists(sqlFile))
                    {
                        throw new CliException(CliExitCodes.NotFound, "FILE_NOT_FOUND", $"SQL file not found: '{sqlFile}'.");
                    }
                    sql = await File.ReadAllTextAsync(sqlFile, ct);
                }
                else if (runtime.IsInputRedirected)
                {
                    sql = await runtime.In.ReadToEndAsync(ct);
                }
                else
                {
                    throw new CliException(
                        CliExitCodes.UsageError,
                        "SQL_REQUIRED",
                        "No query provided.",
                        "Pass --sql \"SELECT ...\", --file script.sql, or pipe SQL into stdin.");
                }

                if (string.IsNullOrWhiteSpace(sql))
                {
                    throw new CliException(CliExitCodes.UsageError, "EMPTY_SQL", "Provided SQL query is empty.");
                }

                var config = await connOpts.ResolveAsync(parseResult, runtime, globals, scope, ct);

                if (config.ReadOnlyMode)
                {
                    var guard = ReadOnlySqlGuard.Validate(sql, config.ConnectionType);
                    if (!guard.IsAllowed)
                    {
                        throw new CliException(
                            CliExitCodes.PermissionDenied,
                            "READ_ONLY_VIOLATION",
                            guard.Reason ?? "Mutating statement blocked in read-only mode.",
                            "Remove --read-only or connect using a writable profile.");
                    }
                }

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

                await using var session = await scope.OpenSessionAsync(config, timeoutCts.Token);

                var result = (explain || analyze)
                    ? await session.Client.ExplainQueryAsync(sql, analyze, timeoutCts.Token)
                    : await session.Client.ExecuteQueryAsync(sql, timeoutCts.Token);

                if (saveHistory)
                {
                    scope.DbContext.QueryHistory.Add(new QueryHistoryEntity
                    {
                        QueryText = sql,
                        ConnectionName = config.Name,
                        DatabaseName = config.DefaultDatabase,
                        DurationMs = (long)result.Duration.TotalMilliseconds,
                        AffectedRows = result.AffectedRows,
                        Status = result.IsSuccess ? "Completed" : "Error",
                        ErrorMessage = result.ErrorMessage,
                        ExecutedAt = DateTime.UtcNow
                    });
                    await scope.DbContext.SaveChangesAsync(ct);
                }

                if (!result.IsSuccess)
                {
                    throw new CliException(
                        CliExitCodes.GeneralError,
                        "QUERY_ERROR",
                        result.ErrorMessage ?? "Query execution failed.");
                }

                var totalReturned = result.Rows.Count;
                var truncated = maxRows > 0 && totalReturned > maxRows;
                var rowsToEmit = truncated ? result.Rows.Take(maxRows).ToList() : result.Rows;

                var meta = new Dictionary<string, object?>
                {
                    ["connection"] = config.Name,
                    ["engine"] = config.ConnectionType.ToString(),
                    ["durationMs"] = (long)result.Duration.TotalMilliseconds,
                    ["rowCount"] = rowsToEmit.Count,
                    ["affectedRows"] = result.AffectedRows,
                    ["truncated"] = truncated
                };

                if (truncated)
                {
                    meta["totalReturnedBeforeCap"] = totalReturned;
                    writer.WriteInfo(
                        $"Notice: output capped at --max-rows={maxRows} ({totalReturned} rows returned by query).",
                        parseResult.GetValue(globals.Quiet),
                        format);
                }

                writer.WriteTabular(format, explain || analyze ? "query.explain" : "query", result.Columns, rowsToEmit, meta);
            }));

        return cmd;
    }
}
