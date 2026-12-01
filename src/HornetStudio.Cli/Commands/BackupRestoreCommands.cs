using System.CommandLine;
using HornetStudio.Core.Services;

namespace HornetStudio.Cli.Commands;

public static class BackupRestoreCommands
{
    public static Command BuildBackup(CliRuntime runtime, GlobalCliOptions globals)
    {
        var connOpts = new ConnectionOptionSet();
        var outputOpt = new Option<string>("--output", "-o") { Description = "Destination backup file (.sql or .db)", Required = true };
        var modeOpt = new Option<string>("--mode")
        {
            Description = "Backup mode: structure-and-data, structure-only, data-only",
            DefaultValueFactory = _ => "structure-and-data"
        };
        var binaryOpt = new Option<bool>("--binary") { Description = "Perform live SQLite binary database clone" };
        var tablesOpt = new Option<string?>("--tables") { Description = "Comma-separated list of table names to include" };
        var noDropOpt = new Option<bool>("--no-drop") { Description = "Omit DROP TABLE statements" };
        var noViewsOpt = new Option<bool>("--no-views") { Description = "Omit views from backup" };
        var noIndexesOpt = new Option<bool>("--no-indexes") { Description = "Omit indexes from backup" };

        modeOpt.AcceptOnlyFromAmong("structure-and-data", "structure-only", "data-only");

        var cmd = new Command("backup", "Create a SQL dump or binary clone backup of a database");
        connOpts.AttachTo(cmd);
        cmd.Options.Add(outputOpt);
        cmd.Options.Add(modeOpt);
        cmd.Options.Add(binaryOpt);
        cmd.Options.Add(tablesOpt);
        cmd.Options.Add(noDropOpt);
        cmd.Options.Add(noViewsOpt);
        cmd.Options.Add(noIndexesOpt);

        cmd.SetAction((parseResult, ct) => CliCommandExecutor.ExecuteAsync(
            "backup", parseResult, runtime, globals,
            async (scope, writer, format) =>
            {
                var outputPath = Path.GetFullPath(parseResult.GetRequiredValue(outputOpt));
                var modeRaw = parseResult.GetRequiredValue(modeOpt);
                var binary = parseResult.GetValue(binaryOpt);
                var tablesRaw = parseResult.GetValue(tablesOpt);
                var quiet = parseResult.GetValue(globals.Quiet);

                var parent = Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);

                var config = await connOpts.ResolveAsync(parseResult, runtime, globals, scope, ct);

                var options = new DatabaseExportOptions
                {
                    Mode = modeRaw switch
                    {
                        "structure-only" => DatabaseExportMode.StructureOnly,
                        "data-only" => DatabaseExportMode.DataOnly,
                        _ => DatabaseExportMode.StructureAndData
                    },
                    Format = (binary || outputPath.EndsWith(".db", StringComparison.OrdinalIgnoreCase))
                        ? DatabaseExportFormat.BinaryDb
                        : DatabaseExportFormat.SqlDump,
                    IncludeDropStatements = !parseResult.GetValue(noDropOpt),
                    IncludeViews = !parseResult.GetValue(noViewsOpt),
                    IncludeIndexes = !parseResult.GetValue(noIndexesOpt),
                    SelectedTables = string.IsNullOrWhiteSpace(tablesRaw)
                        ? null
                        : tablesRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
                    Progress = new Progress<string>(msg => writer.WriteInfo(msg, quiet, format))
                };

                await using var session = await scope.OpenSessionAsync(config, ct);
                await scope.BackupRestore.ExportDatabaseAsync(session.Client, outputPath, options, ct);

                var info = new FileInfo(outputPath);
                writer.WriteSuccess(format, "backup", new Dictionary<string, object?>
                {
                    ["outputPath"] = outputPath,
                    ["format"] = options.Format.ToString(),
                    ["mode"] = options.Mode.ToString(),
                    ["bytes"] = info.Exists ? info.Length : 0
                });
            }));

        return cmd;
    }

    public static Command BuildRestore(CliRuntime runtime, GlobalCliOptions globals)
    {
        var connOpts = new ConnectionOptionSet();
        var inputOpt = new Option<string>("--input", "-i") { Description = "Source SQL dump or SQLite binary backup file", Required = true };
        var yesOpt = new Option<bool>("--yes", "-y") { Description = "Confirm destructive restore without interactive prompt" };

        var cmd = new Command("restore", "Restore a database from a SQL dump or binary backup file");
        connOpts.AttachTo(cmd);
        cmd.Options.Add(inputOpt);
        cmd.Options.Add(yesOpt);

        cmd.SetAction((parseResult, ct) => CliCommandExecutor.ExecuteAsync(
            "restore", parseResult, runtime, globals,
            async (scope, writer, format) =>
            {
                var inputPath = parseResult.GetRequiredValue(inputOpt);
                var yes = parseResult.GetValue(yesOpt);
                var nonInteractive = parseResult.GetValue(globals.NonInteractive);

                if (!File.Exists(inputPath))
                {
                    throw new CliException(CliExitCodes.NotFound, "FILE_NOT_FOUND", $"Backup file not found: '{inputPath}'.");
                }

                var config = await connOpts.ResolveAsync(parseResult, runtime, globals, scope, ct);
                if (config.ReadOnlyMode)
                {
                    throw new CliException(CliExitCodes.PermissionDenied, "READ_ONLY_VIOLATION",
                        "Restore is blocked in read-only mode.");
                }

                if (!yes && (nonInteractive || runtime.IsInputRedirected))
                {
                    throw new CliException(
                        CliExitCodes.PermissionDenied,
                        "CONFIRMATION_REQUIRED",
                        "Restoring a database may overwrite existing data and requires --yes in non-interactive mode.",
                        "Pass --yes to confirm restore.");
                }

                if (!yes)
                {
                    runtime.Error.Write($"Restore '{inputPath}' into '{config.Name}'? This may overwrite data. [y/N]: ");
                    var ans = await runtime.In.ReadLineAsync(ct);
                    if (!string.Equals(ans?.Trim(), "y", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(ans?.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new CliException(CliExitCodes.GeneralError, "CANCELLED", "Restore cancelled by user.");
                    }
                }

                await using var session = await scope.OpenSessionAsync(config, ct);
                await scope.BackupRestore.RestoreAsync(session.Client, inputPath, ct);

                writer.WriteSuccess(format, "restore", new Dictionary<string, object?>
                {
                    ["inputPath"] = Path.GetFullPath(inputPath),
                    ["target"] = config.Name,
                    ["restored"] = true
                });
            }));

        return cmd;
    }
}
