using System.CommandLine;

namespace HornetStudio.Cli.Commands;

public static class ImportCommand
{
    public static Command Build(CliRuntime runtime, GlobalCliOptions globals)
    {
        var connOpts = new ConnectionOptionSet();
        var tableOpt = new Option<string>("--table", "-t") { Description = "Target table name", Required = true };
        var schemaOpt = new Option<string?>("--schema") { Description = "Optional target schema name" };
        var inputOpt = new Option<string>("--input", "-i") { Description = "Input CSV or JSON file path", Required = true };
        var fromOpt = new Option<string?>("--from") { Description = "Input format: csv or json (inferred from extension if omitted)" };
        var delimiterOpt = new Option<char>("--delimiter")
        {
            Description = "CSV column delimiter",
            DefaultValueFactory = _ => ','
        };
        var noHeaderOpt = new Option<bool>("--no-header")
        {
            Description = "Treat first CSV row as data rather than column names"
        };

        fromOpt.AcceptOnlyFromAmong("csv", "json");

        var cmd = new Command("import", "Import CSV or JSON records into a target table");
        connOpts.AttachTo(cmd);
        cmd.Options.Add(tableOpt);
        cmd.Options.Add(schemaOpt);
        cmd.Options.Add(inputOpt);
        cmd.Options.Add(fromOpt);
        cmd.Options.Add(delimiterOpt);
        cmd.Options.Add(noHeaderOpt);

        cmd.SetAction((parseResult, ct) => CliCommandExecutor.ExecuteAsync(
            "import", parseResult, runtime, globals,
            async (scope, writer, format) =>
            {
                var table = parseResult.GetRequiredValue(tableOpt);
                var schema = parseResult.GetValue(schemaOpt);
                var inputPath = parseResult.GetRequiredValue(inputOpt);
                var fromRaw = parseResult.GetValue(fromOpt);
                var delimiter = parseResult.GetValue(delimiterOpt);
                var hasHeader = !parseResult.GetValue(noHeaderOpt);

                if (!File.Exists(inputPath))
                {
                    throw new CliException(CliExitCodes.NotFound, "FILE_NOT_FOUND", $"Input file not found: '{inputPath}'.");
                }

                var config = await connOpts.ResolveAsync(parseResult, runtime, globals, scope, ct);
                if (config.ReadOnlyMode)
                {
                    throw new CliException(CliExitCodes.PermissionDenied, "READ_ONLY_VIOLATION",
                        "Import is blocked in read-only mode.",
                        "Remove --read-only or switch to a writable connection profile.");
                }

                var ext = Path.GetExtension(inputPath).ToLowerInvariant();
                var sourceType = !string.IsNullOrWhiteSpace(fromRaw)
                    ? fromRaw.Trim().ToLowerInvariant()
                    : (ext == ".json" ? "json" : "csv");

                await using var session = await scope.OpenSessionAsync(config, ct);

                int imported = sourceType == "json"
                    ? await scope.ExportImport.ImportJsonAsync(session.Client, table, schema, inputPath, ct)
                    : await scope.ExportImport.ImportCsvAsync(session.Client, table, schema, inputPath, delimiter, hasHeader, ct);

                writer.WriteSuccess(format, "import", new Dictionary<string, object?>
                {
                    ["table"] = table,
                    ["schema"] = schema,
                    ["inputPath"] = Path.GetFullPath(inputPath),
                    ["format"] = sourceType,
                    ["importedRows"] = imported
                });
            }));

        return cmd;
    }
}
