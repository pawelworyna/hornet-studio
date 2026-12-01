using System.CommandLine;
using HornetStudio.Core.Services;

namespace HornetStudio.Cli.Commands;

public static class ExportCommand
{
    public static Command Build(CliRuntime runtime, GlobalCliOptions globals)
    {
        var connOpts = new ConnectionOptionSet();
        var tableOpt = new Option<string?>("--table", "-t") { Description = "Table name to export" };
        var schemaOpt = new Option<string?>("--schema") { Description = "Optional schema name for --table" };
        var whereOpt = new Option<string?>("--where") { Description = "Optional WHERE clause filter when exporting --table" };
        var sqlOpt = new Option<string?>("--sql", "-s") { Description = "Custom SQL query to export" };
        var fileOpt = new Option<string?>("--file") { Description = "Path to SQL file to export" };
        var toOpt = new Option<string?>("--to") { Description = "Export format: csv, json, jsonl, sql, xlsx" };
        var outputOpt = new Option<string>("--output", "-o") { Description = "Output file path (or '-' for stdout)", Required = true };

        toOpt.AcceptOnlyFromAmong("csv", "json", "jsonl", "sql", "xlsx");

        var cmd = new Command("export", "Export a table or query result to CSV, JSON, JSONL, SQL, or XLSX");
        connOpts.AttachTo(cmd);
        cmd.Options.Add(tableOpt);
        cmd.Options.Add(schemaOpt);
        cmd.Options.Add(whereOpt);
        cmd.Options.Add(sqlOpt);
        cmd.Options.Add(fileOpt);
        cmd.Options.Add(toOpt);
        cmd.Options.Add(outputOpt);

        cmd.SetAction((parseResult, ct) => CliCommandExecutor.ExecuteAsync(
            "export", parseResult, runtime, globals,
            async (scope, writer, format) =>
            {
                var table = parseResult.GetValue(tableOpt);
                var schema = parseResult.GetValue(schemaOpt);
                var where = parseResult.GetValue(whereOpt);
                var sqlInline = parseResult.GetValue(sqlOpt);
                var sqlFile = parseResult.GetValue(fileOpt);
                var toRaw = parseResult.GetValue(toOpt);
                var outputPath = parseResult.GetRequiredValue(outputOpt);

                var hasTable = !string.IsNullOrWhiteSpace(table);
                var hasQuery = !string.IsNullOrWhiteSpace(sqlInline) || !string.IsNullOrWhiteSpace(sqlFile);

                if (hasTable == hasQuery)
                {
                    throw new CliException(CliExitCodes.UsageError, "EXPORT_SOURCE_INVALID",
                        "Specify either --table or --sql / --file (mutually exclusive).");
                }

                var exportFormat = ResolveExportFormat(toRaw, outputPath);
                var writeToStdout = outputPath == "-";

                if (writeToStdout && exportFormat == ExportFormat.Xlsx)
                {
                    throw new CliException(CliExitCodes.UsageError, "BINARY_STDOUT_UNSUPPORTED",
                        "XLSX format is binary and cannot be written to stdout. Specify a file path with --output.");
                }

                string? sql = null;
                if (!hasTable)
                {
                    if (!string.IsNullOrWhiteSpace(sqlInline))
                    {
                        sql = sqlInline;
                    }
                    else
                    {
                        if (!File.Exists(sqlFile!))
                            throw new CliException(CliExitCodes.NotFound, "FILE_NOT_FOUND", $"SQL file not found: '{sqlFile}'.");
                        sql = await File.ReadAllTextAsync(sqlFile!, ct);
                    }
                }

                var config = await connOpts.ResolveAsync(parseResult, runtime, globals, scope, ct);
                if (sql != null && config.ReadOnlyMode)
                {
                    var guard = ReadOnlySqlGuard.Validate(sql, config.ConnectionType);
                    if (!guard.IsAllowed)
                    {
                        throw new CliException(CliExitCodes.PermissionDenied, "READ_ONLY_VIOLATION",
                            guard.Reason ?? "Mutating statement blocked in read-only mode.");
                    }
                }

                await using var session = await scope.OpenSessionAsync(config, ct);

                if (writeToStdout)
                {
                    var tempPath = Path.Combine(Path.GetTempPath(), $"hornet_export_{Guid.NewGuid():N}.tmp");
                    try
                    {
                        if (hasTable)
                        {
                            await scope.ExportImport.ExportTableAsync(session.Client, table!, schema, exportFormat, tempPath, null, where, ct);
                        }
                        else
                        {
                            await scope.ExportImport.ExportAsync(session.Client, sql!, exportFormat, tempPath, null, ct);
                        }

                        var text = await File.ReadAllTextAsync(tempPath, ct);
                        runtime.Out.Write(text);
                        return;
                    }
                    finally
                    {
                        if (File.Exists(tempPath)) File.Delete(tempPath);
                    }
                }

                var fullOut = Path.GetFullPath(outputPath);
                var parentDir = Path.GetDirectoryName(fullOut);
                if (!string.IsNullOrEmpty(parentDir))
                    Directory.CreateDirectory(parentDir);

                if (hasTable)
                {
                    await scope.ExportImport.ExportTableAsync(session.Client, table!, schema, exportFormat, fullOut, null, where, ct);
                }
                else
                {
                    await scope.ExportImport.ExportAsync(session.Client, sql!, exportFormat, fullOut, null, ct);
                }

                var fileInfo = new FileInfo(fullOut);
                writer.WriteSuccess(format, "export", new Dictionary<string, object?>
                {
                    ["outputPath"] = fullOut,
                    ["format"] = exportFormat.ToString(),
                    ["bytes"] = fileInfo.Exists ? fileInfo.Length : 0,
                    ["table"] = table
                });
            }));

        return cmd;
    }

    private static ExportFormat ResolveExportFormat(string? toRaw, string outputPath)
    {
        if (!string.IsNullOrWhiteSpace(toRaw))
        {
            return toRaw.Trim().ToLowerInvariant() switch
            {
                "csv" => ExportFormat.Csv,
                "json" => ExportFormat.Json,
                "jsonl" => ExportFormat.JsonLines,
                "sql" => ExportFormat.Sql,
                "xlsx" => ExportFormat.Xlsx,
                _ => throw new CliException(CliExitCodes.UsageError, "INVALID_EXPORT_FORMAT", $"Unsupported format '{toRaw}'.")
            };
        }

        if (outputPath == "-")
            return ExportFormat.Csv;

        return Path.GetExtension(outputPath).ToLowerInvariant() switch
        {
            ".json" => ExportFormat.Json,
            ".jsonl" or ".ndjson" => ExportFormat.JsonLines,
            ".sql" => ExportFormat.Sql,
            ".xlsx" => ExportFormat.Xlsx,
            _ => ExportFormat.Csv
        };
    }
}
