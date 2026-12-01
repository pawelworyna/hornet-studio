using System.CommandLine;
using System.Diagnostics;
using HornetStudio.Core.Domain.Enums;
using HornetStudio.Core.Domain.Models;
using HornetStudio.Core.Services;

namespace HornetStudio.Cli.Commands;

public static class ConnectionsCommand
{
    public static Command Build(CliRuntime runtime, GlobalCliOptions globals)
    {
        var command = new Command("connections", "Manage and test saved database connection profiles");
        command.Aliases.Add("conn");

        command.Subcommands.Add(BuildList(runtime, globals));
        command.Subcommands.Add(BuildInfo(runtime, globals));
        command.Subcommands.Add(BuildTest(runtime, globals));
        command.Subcommands.Add(BuildAdd(runtime, globals));
        command.Subcommands.Add(BuildRemove(runtime, globals));

        return command;
    }

    private static Command BuildList(CliRuntime runtime, GlobalCliOptions globals)
    {
        var cmd = new Command("list", "List all saved connection profiles (credentials are never printed)");
        cmd.Aliases.Add("ls");

        cmd.SetAction((parseResult, ct) => CliCommandExecutor.ExecuteAsync(
            "connections.list", parseResult, runtime, globals,
            async (scope, writer, format) =>
            {
                var items = await scope.Profiles.ListAsync(ct);

                var columns = new List<QueryResultColumn>
                {
                    new() { Name = "name", Type = "String", Ordinal = 0 },
                    new() { Name = "engine", Type = "String", Ordinal = 1 },
                    new() { Name = "target", Type = "String", Ordinal = 2 },
                    new() { Name = "database", Type = "String", Ordinal = 3 },
                    new() { Name = "readOnly", Type = "Boolean", Ordinal = 4 },
                    new() { Name = "pinned", Type = "Boolean", Ordinal = 5 },
                    new() { Name = "id", Type = "Guid", Ordinal = 6 }
                };

                var rows = items.Select(c =>
                {
                    var target = !string.IsNullOrWhiteSpace(c.DatabasePath)
                        ? c.DatabasePath
                        : (c.Port.HasValue ? $"{c.Host}:{c.Port}" : c.Host);

                    return new object?[]
                    {
                        c.Name,
                        c.ConnectionType.ToString(),
                        target,
                        c.DefaultDatabase,
                        c.ReadOnlyMode,
                        c.IsPinned,
                        c.Id
                    };
                }).ToList();

                var meta = new Dictionary<string, object?>
                {
                    ["count"] = rows.Count
                };

                writer.WriteTabular(format, "connections.list", columns, rows, meta);
            }));

        return cmd;
    }

    private static Command BuildInfo(CliRuntime runtime, GlobalCliOptions globals)
    {
        var nameArg = new Argument<string>("name-or-id") { Description = "Saved connection name or GUID" };
        var cmd = new Command("info", "Inspect details of a saved connection profile (secrets masked)");
        cmd.Arguments.Add(nameArg);

        cmd.SetAction((parseResult, ct) => CliCommandExecutor.ExecuteAsync(
            "connections.info", parseResult, runtime, globals,
            async (scope, writer, format) =>
            {
                var target = parseResult.GetRequiredValue(nameArg);
                var entity = await scope.Profiles.FindAsync(target, ct)
                    ?? throw new CliException(CliExitCodes.NotFound, "CONNECTION_NOT_FOUND",
                        $"Saved connection '{target}' was not found.");

                var info = new Dictionary<string, object?>
                {
                    ["id"] = entity.Id,
                    ["name"] = entity.Name,
                    ["engine"] = entity.ConnectionType.ToString(),
                    ["host"] = entity.Host,
                    ["port"] = entity.Port,
                    ["database"] = entity.DefaultDatabase,
                    ["databasePath"] = entity.DatabasePath,
                    ["username"] = entity.Username,
                    ["hasPassword"] = !string.IsNullOrEmpty(entity.EncryptedPassword),
                    ["useConnectionString"] = entity.UseConnectionString,
                    ["readOnlyMode"] = entity.ReadOnlyMode,
                    ["isPinned"] = entity.IsPinned,
                    ["createdAt"] = entity.CreatedAt,
                    ["updatedAt"] = entity.UpdatedAt
                };

                writer.WriteSuccess(format, "connections.info", info);
            }));

        return cmd;
    }

    private static Command BuildTest(CliRuntime runtime, GlobalCliOptions globals)
    {
        var targetArg = new Argument<string?>("name-or-id")
        {
            Description = "Optional saved connection name or ID",
            Arity = ArgumentArity.ZeroOrOne,
            DefaultValueFactory = _ => null
        };
        var connOpts = new ConnectionOptionSet();

        var cmd = new Command("test", "Test connectivity to a saved profile or connection URL");
        cmd.Arguments.Add(targetArg);
        connOpts.AttachTo(cmd);

        cmd.SetAction((parseResult, ct) => CliCommandExecutor.ExecuteAsync(
            "connections.test", parseResult, runtime, globals,
            async (scope, writer, format) =>
            {
                var argTarget = parseResult.GetValue(targetArg);
                var optTarget = parseResult.GetValue(connOpts.Connection);
                var effectiveConn = !string.IsNullOrWhiteSpace(argTarget) ? argTarget : optTarget;

                var config = await runtime.ResolveConnectionConfigAsync(
                    scope,
                    effectiveConn,
                    parseResult.GetValue(connOpts.Url),
                    parseResult.GetValue(connOpts.ConnectionString),
                    parseResult.GetValue(connOpts.Type),
                    parseResult.GetValue(connOpts.Database),
                    parseResult.GetValue(connOpts.ReadOnly),
                    parseResult.GetValue(globals.MasterPassword),
                    parseResult.GetValue(globals.NonInteractive),
                    ct);

                var sw = Stopwatch.StartNew();
                await using var session = await scope.OpenSessionAsync(config, ct);
                var serverVersion = await session.Client.GetVersionAsync(ct);
                sw.Stop();

                var payload = new Dictionary<string, object?>
                {
                    ["name"] = config.Name,
                    ["engine"] = config.ConnectionType.ToString(),
                    ["connected"] = true,
                    ["serverVersion"] = serverVersion,
                    ["latencyMs"] = sw.ElapsedMilliseconds,
                    ["readOnlyMode"] = config.ReadOnlyMode
                };

                writer.WriteSuccess(format, "connections.test", payload);
            }));

        return cmd;
    }

    private static Command BuildAdd(CliRuntime runtime, GlobalCliOptions globals)
    {
        var nameOpt = new Option<string>("--name", "-n") { Description = "Unique profile name", Required = true };
        var typeOpt = new Option<string?>("--type") { Description = "Database engine type (PostgreSql, Sqlite, MySql, etc.)" };
        var urlOpt = new Option<string?>("--url", "-u") { Description = "Populate connection settings from a URL or file path" };
        var hostOpt = new Option<string?>("--host") { Description = "Server hostname or IP" };
        var portOpt = new Option<int?>("--port") { Description = "Server port" };
        var dbOpt = new Option<string?>("--database", "-d") { Description = "Default database name" };
        var userOpt = new Option<string?>("--user") { Description = "Username" };
        var passOpt = new Option<string?>("--password") { Description = "Password (encrypted in vault)" };
        var pathOpt = new Option<string?>("--path") { Description = "File path for file-based databases (SQLite, DuckDB, Firebird, Access)" };
        var sslOpt = new Option<bool>("--ssl") { Description = "Enable SSL/TLS" };
        var roOpt = new Option<bool>("--read-only") { Description = "Mark connection profile as read-only" };

        var cmd = new Command("add", "Create or update a saved connection profile");
        cmd.Options.Add(nameOpt);
        cmd.Options.Add(typeOpt);
        cmd.Options.Add(urlOpt);
        cmd.Options.Add(hostOpt);
        cmd.Options.Add(portOpt);
        cmd.Options.Add(dbOpt);
        cmd.Options.Add(userOpt);
        cmd.Options.Add(passOpt);
        cmd.Options.Add(pathOpt);
        cmd.Options.Add(sslOpt);
        cmd.Options.Add(roOpt);

        cmd.SetAction((parseResult, ct) => CliCommandExecutor.ExecuteAsync(
            "connections.add", parseResult, runtime, globals,
            async (scope, writer, format) =>
            {
                var name = parseResult.GetRequiredValue(nameOpt).Trim();
                var url = parseResult.GetValue(urlOpt);
                var typeStr = parseResult.GetValue(typeOpt);

                ConnectionType? explicitType = null;
                if (!string.IsNullOrWhiteSpace(typeStr))
                {
                    if (!Enum.TryParse<ConnectionType>(typeStr.Trim(), true, out var parsedType))
                    {
                        throw new CliException(CliExitCodes.UsageError, "INVALID_ENGINE_TYPE",
                            $"Unknown database engine type '{typeStr}'.");
                    }
                    explicitType = parsedType;
                }

                ConnectionConfig config;
                if (!string.IsNullOrWhiteSpace(url))
                {
                    try
                    {
                        config = ConnectionUrlParser.Parse(url, explicitType);
                    }
                    catch (ArgumentException ex)
                    {
                        throw new CliException(CliExitCodes.UsageError, "INVALID_URL", ex.Message);
                    }
                }
                else
                {
                    var resolvedType = explicitType
                        ?? (!string.IsNullOrWhiteSpace(parseResult.GetValue(pathOpt)) ? ConnectionType.Sqlite : ConnectionType.PostgreSql);
                    config = new ConnectionConfig { ConnectionType = resolvedType };
                }

                config.Name = name;
                if (parseResult.GetValue(hostOpt) is { } host && !string.IsNullOrWhiteSpace(host)) config.Host = host;
                if (parseResult.GetValue(portOpt) is { } port) config.Port = port;
                if (parseResult.GetValue(dbOpt) is { } db && !string.IsNullOrWhiteSpace(db)) config.DefaultDatabase = db;
                if (parseResult.GetValue(userOpt) is { } user && !string.IsNullOrWhiteSpace(user)) config.Username = user;
                if (parseResult.GetValue(passOpt) is { } pass && !string.IsNullOrEmpty(pass)) config.Password = pass;
                if (parseResult.GetValue(pathOpt) is { } path && !string.IsNullOrWhiteSpace(path)) config.DatabasePath = path;
                if (parseResult.GetValue(sslOpt)) config.Ssl.Enabled = true;
                if (parseResult.GetValue(roOpt)) config.ReadOnlyMode = true;

                if (!string.IsNullOrEmpty(config.Password) || !string.IsNullOrEmpty(config.ConnectionString))
                {
                    runtime.EnsureVaultUnlocked(
                        scope.Vault,
                        parseResult.GetValue(globals.MasterPassword),
                        parseResult.GetValue(globals.NonInteractive));
                }

                var saved = await scope.Profiles.SaveAsync(config, scope.Vault, ct);
                writer.WriteSuccess(format, "connections.add", new Dictionary<string, object?>
                {
                    ["id"] = saved.Id,
                    ["name"] = saved.Name,
                    ["engine"] = saved.ConnectionType.ToString(),
                    ["readOnlyMode"] = saved.ReadOnlyMode
                });
            }));

        return cmd;
    }

    private static Command BuildRemove(CliRuntime runtime, GlobalCliOptions globals)
    {
        var targetArg = new Argument<string>("name-or-id") { Description = "Saved connection name or ID to remove" };
        var yesOpt = new Option<bool>("--yes", "-y") { Description = "Confirm deletion without interactive prompt" };

        var cmd = new Command("remove", "Remove a saved connection profile");
        cmd.Aliases.Add("rm");
        cmd.Aliases.Add("delete");
        cmd.Arguments.Add(targetArg);
        cmd.Options.Add(yesOpt);

        cmd.SetAction((parseResult, ct) => CliCommandExecutor.ExecuteAsync(
            "connections.remove", parseResult, runtime, globals,
            async (scope, writer, format) =>
            {
                var target = parseResult.GetRequiredValue(targetArg);
                var yes = parseResult.GetValue(yesOpt);
                var nonInteractive = parseResult.GetValue(globals.NonInteractive);

                if (!yes && (nonInteractive || runtime.IsInputRedirected))
                {
                    throw new CliException(
                        CliExitCodes.PermissionDenied,
                        "CONFIRMATION_REQUIRED",
                        $"Removing saved connection '{target}' requires --yes in non-interactive mode.",
                        "Pass --yes to confirm deletion.");
                }

                if (!yes)
                {
                    runtime.Error.Write($"Remove connection profile '{target}'? [y/N]: ");
                    var ans = await runtime.In.ReadLineAsync(ct);
                    if (!string.Equals(ans?.Trim(), "y", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(ans?.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new CliException(CliExitCodes.GeneralError, "CANCELLED", "Operation cancelled by user.");
                    }
                }

                var deleted = await scope.Profiles.DeleteAsync(target, ct);
                if (!deleted)
                {
                    throw new CliException(CliExitCodes.NotFound, "CONNECTION_NOT_FOUND",
                        $"Saved connection '{target}' was not found.");
                }

                writer.WriteSuccess(format, "connections.remove", new Dictionary<string, object?>
                {
                    ["removed"] = target,
                    ["deleted"] = true
                });
            }));

        return cmd;
    }
}
