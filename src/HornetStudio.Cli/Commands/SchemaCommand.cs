using System.CommandLine;
using System.Text;
using System.Text.RegularExpressions;
using HornetStudio.Core.Domain.Models;

namespace HornetStudio.Cli.Commands;

public static class SchemaCommand
{
    public static Command Build(CliRuntime runtime, GlobalCliOptions globals)
    {
        var command = new Command("schema", "Inspect database objects, columns, keys, indexes, and DDL");
        command.Aliases.Add("sc");

        command.Subcommands.Add(BuildDatabases(runtime, globals));
        command.Subcommands.Add(BuildSchemas(runtime, globals));
        command.Subcommands.Add(BuildTables(runtime, globals));
        command.Subcommands.Add(BuildViews(runtime, globals));
        command.Subcommands.Add(BuildColumns(runtime, globals));
        command.Subcommands.Add(BuildIndexes(runtime, globals));
        command.Subcommands.Add(BuildKeys(runtime, globals));
        command.Subcommands.Add(BuildDdl(runtime, globals));
        command.Subcommands.Add(BuildDescribe(runtime, globals));

        return command;
    }

    private static Command BuildDatabases(CliRuntime runtime, GlobalCliOptions globals)
    {
        var connOpts = new ConnectionOptionSet();
        var cmd = new Command("databases", "List databases / catalogs on the target server");
        connOpts.AttachTo(cmd);

        cmd.SetAction((parseResult, ct) => CliCommandExecutor.ExecuteAsync(
            "schema.databases", parseResult, runtime, globals,
            async (scope, writer, format) =>
            {
                var config = await connOpts.ResolveAsync(parseResult, runtime, globals, scope, ct);
                await using var session = await scope.OpenSessionAsync(config, ct);
                var dbs = await session.Client.ListDatabasesAsync(ct);

                var cols = new List<QueryResultColumn> { new() { Name = "database", Type = "String", Ordinal = 0 } };
                var rows = dbs.Select(d => new object?[] { d }).ToList();
                writer.WriteTabular(format, "schema.databases", cols, rows,
                    new Dictionary<string, object?> { ["count"] = rows.Count });
            }));

        return cmd;
    }

    private static Command BuildSchemas(CliRuntime runtime, GlobalCliOptions globals)
    {
        var connOpts = new ConnectionOptionSet();
        var cmd = new Command("schemas", "List schemas / namespaces in the current database");
        connOpts.AttachTo(cmd);

        cmd.SetAction((parseResult, ct) => CliCommandExecutor.ExecuteAsync(
            "schema.schemas", parseResult, runtime, globals,
            async (scope, writer, format) =>
            {
                var config = await connOpts.ResolveAsync(parseResult, runtime, globals, scope, ct);
                await using var session = await scope.OpenSessionAsync(config, ct);
                var schemas = await session.Client.ListSchemasAsync(ct);

                var cols = new List<QueryResultColumn> { new() { Name = "schema", Type = "String", Ordinal = 0 } };
                var rows = schemas.Select(s => new object?[] { s }).ToList();
                writer.WriteTabular(format, "schema.schemas", cols, rows,
                    new Dictionary<string, object?> { ["count"] = rows.Count });
            }));

        return cmd;
    }

    private static Command BuildTables(CliRuntime runtime, GlobalCliOptions globals)
    {
        var connOpts = new ConnectionOptionSet();
        var schemaOpt = new Option<string?>("--schema") { Description = "Filter by schema name" };
        var filterOpt = new Option<string?>("--filter") { Description = "Filter table names by substring or wildcard (*)" };

        var cmd = new Command("tables", "List tables in the database");
        connOpts.AttachTo(cmd);
        cmd.Options.Add(schemaOpt);
        cmd.Options.Add(filterOpt);

        cmd.SetAction((parseResult, ct) => CliCommandExecutor.ExecuteAsync(
            "schema.tables", parseResult, runtime, globals,
            async (scope, writer, format) =>
            {
                var config = await connOpts.ResolveAsync(parseResult, runtime, globals, scope, ct);
                await using var session = await scope.OpenSessionAsync(config, ct);
                var tables = await session.Client.ListTablesAsync(parseResult.GetValue(schemaOpt), ct);

                var filter = parseResult.GetValue(filterOpt);
                if (!string.IsNullOrWhiteSpace(filter))
                {
                    var pattern = filter.Contains('*')
                        ? "^" + Regex.Escape(filter).Replace("\\*", ".*") + "$"
                        : Regex.Escape(filter);
                    var rx = new Regex(pattern, RegexOptions.IgnoreCase);
                    tables = tables.Where(t => rx.IsMatch(t.Name)).ToList();
                }

                var cols = new List<QueryResultColumn>
                {
                    new() { Name = "name", Type = "String", Ordinal = 0 },
                    new() { Name = "schema", Type = "String", Ordinal = 1 },
                    new() { Name = "entityType", Type = "String", Ordinal = 2 }
                };
                var rows = tables.Select(t => new object?[] { t.Name, t.Schema, t.EntityType }).ToList();
                writer.WriteTabular(format, "schema.tables", cols, rows,
                    new Dictionary<string, object?> { ["count"] = rows.Count });
            }));

        return cmd;
    }

    private static Command BuildViews(CliRuntime runtime, GlobalCliOptions globals)
    {
        var connOpts = new ConnectionOptionSet();
        var schemaOpt = new Option<string?>("--schema") { Description = "Filter by schema name" };

        var cmd = new Command("views", "List views in the database");
        connOpts.AttachTo(cmd);
        cmd.Options.Add(schemaOpt);

        cmd.SetAction((parseResult, ct) => CliCommandExecutor.ExecuteAsync(
            "schema.views", parseResult, runtime, globals,
            async (scope, writer, format) =>
            {
                var config = await connOpts.ResolveAsync(parseResult, runtime, globals, scope, ct);
                await using var session = await scope.OpenSessionAsync(config, ct);
                var views = await session.Client.ListViewsAsync(parseResult.GetValue(schemaOpt), ct);

                var cols = new List<QueryResultColumn>
                {
                    new() { Name = "name", Type = "String", Ordinal = 0 },
                    new() { Name = "schema", Type = "String", Ordinal = 1 },
                    new() { Name = "entityType", Type = "String", Ordinal = 2 }
                };
                var rows = views.Select(v => new object?[] { v.Name, v.Schema, v.EntityType }).ToList();
                writer.WriteTabular(format, "schema.views", cols, rows,
                    new Dictionary<string, object?> { ["count"] = rows.Count });
            }));

        return cmd;
    }

    private static Command BuildColumns(CliRuntime runtime, GlobalCliOptions globals)
    {
        var tableArg = new Argument<string>("table") { Description = "Table or view name" };
        var schemaOpt = new Option<string?>("--schema") { Description = "Optional schema name" };
        var connOpts = new ConnectionOptionSet();

        var cmd = new Command("columns", "List columns and data types for a table");
        cmd.Aliases.Add("cols");
        cmd.Arguments.Add(tableArg);
        cmd.Options.Add(schemaOpt);
        connOpts.AttachTo(cmd);

        cmd.SetAction((parseResult, ct) => CliCommandExecutor.ExecuteAsync(
            "schema.columns", parseResult, runtime, globals,
            async (scope, writer, format) =>
            {
                var table = parseResult.GetRequiredValue(tableArg);
                var schema = parseResult.GetValue(schemaOpt);
                var config = await connOpts.ResolveAsync(parseResult, runtime, globals, scope, ct);

                await using var session = await scope.OpenSessionAsync(config, ct);
                var columns = await session.Client.ListTableColumnsAsync(table, schema, ct);

                var cols = new List<QueryResultColumn>
                {
                    new() { Name = "column", Type = "String", Ordinal = 0 },
                    new() { Name = "dataType", Type = "String", Ordinal = 1 },
                    new() { Name = "nullable", Type = "Boolean", Ordinal = 2 },
                    new() { Name = "primaryKey", Type = "Boolean", Ordinal = 3 },
                    new() { Name = "autoIncrement", Type = "Boolean", Ordinal = 4 },
                    new() { Name = "defaultValue", Type = "String", Ordinal = 5 }
                };

                var rows = columns.Select(c => new object?[]
                {
                    c.ColumnName, c.DataType, c.Nullable, c.IsPrimaryKey, c.IsAutoIncrement, c.DefaultValue
                }).ToList();

                writer.WriteTabular(format, "schema.columns", cols, rows,
                    new Dictionary<string, object?> { ["table"] = table, ["schema"] = schema, ["count"] = rows.Count });
            }));

        return cmd;
    }

    private static Command BuildIndexes(CliRuntime runtime, GlobalCliOptions globals)
    {
        var tableArg = new Argument<string>("table") { Description = "Table name" };
        var schemaOpt = new Option<string?>("--schema") { Description = "Optional schema name" };
        var connOpts = new ConnectionOptionSet();

        var cmd = new Command("indexes", "List indexes defined on a table");
        cmd.Arguments.Add(tableArg);
        cmd.Options.Add(schemaOpt);
        connOpts.AttachTo(cmd);

        cmd.SetAction((parseResult, ct) => CliCommandExecutor.ExecuteAsync(
            "schema.indexes", parseResult, runtime, globals,
            async (scope, writer, format) =>
            {
                var table = parseResult.GetRequiredValue(tableArg);
                var schema = parseResult.GetValue(schemaOpt);
                var config = await connOpts.ResolveAsync(parseResult, runtime, globals, scope, ct);

                await using var session = await scope.OpenSessionAsync(config, ct);
                var indexes = await session.Client.ListTableIndexesAsync(table, schema, ct);

                var cols = new List<QueryResultColumn>
                {
                    new() { Name = "name", Type = "String", Ordinal = 0 },
                    new() { Name = "unique", Type = "Boolean", Ordinal = 1 },
                    new() { Name = "primaryKey", Type = "Boolean", Ordinal = 2 },
                    new() { Name = "columns", Type = "String", Ordinal = 3 },
                    new() { Name = "indexType", Type = "String", Ordinal = 4 }
                };

                var rows = indexes.Select(i => new object?[]
                {
                    i.Name, i.IsUnique, i.IsPrimaryKey, string.Join(", ", i.Columns), i.IndexType
                }).ToList();

                writer.WriteTabular(format, "schema.indexes", cols, rows,
                    new Dictionary<string, object?> { ["table"] = table, ["count"] = rows.Count });
            }));

        return cmd;
    }

    private static Command BuildKeys(CliRuntime runtime, GlobalCliOptions globals)
    {
        var tableArg = new Argument<string>("table") { Description = "Table name" };
        var schemaOpt = new Option<string?>("--schema") { Description = "Optional schema name" };
        var connOpts = new ConnectionOptionSet();

        var cmd = new Command("keys", "List foreign keys on a table");
        cmd.Arguments.Add(tableArg);
        cmd.Options.Add(schemaOpt);
        connOpts.AttachTo(cmd);

        cmd.SetAction((parseResult, ct) => CliCommandExecutor.ExecuteAsync(
            "schema.keys", parseResult, runtime, globals,
            async (scope, writer, format) =>
            {
                var table = parseResult.GetRequiredValue(tableArg);
                var schema = parseResult.GetValue(schemaOpt);
                var config = await connOpts.ResolveAsync(parseResult, runtime, globals, scope, ct);

                await using var session = await scope.OpenSessionAsync(config, ct);
                var keys = await session.Client.GetTableKeysAsync(table, schema, ct);

                var cols = new List<QueryResultColumn>
                {
                    new() { Name = "constraint", Type = "String", Ordinal = 0 },
                    new() { Name = "column", Type = "String", Ordinal = 1 },
                    new() { Name = "referencedTable", Type = "String", Ordinal = 2 },
                    new() { Name = "referencedColumn", Type = "String", Ordinal = 3 },
                    new() { Name = "onDelete", Type = "String", Ordinal = 4 },
                    new() { Name = "onUpdate", Type = "String", Ordinal = 5 }
                };

                var rows = keys.Select(k => new object?[]
                {
                    k.ConstraintName, k.ColumnName, k.ReferencedTable, k.ReferencedColumn, k.OnDelete, k.OnUpdate
                }).ToList();

                writer.WriteTabular(format, "schema.keys", cols, rows,
                    new Dictionary<string, object?> { ["table"] = table, ["count"] = rows.Count });
            }));

        return cmd;
    }

    private static Command BuildDdl(CliRuntime runtime, GlobalCliOptions globals)
    {
        var tableArg = new Argument<string>("table") { Description = "Table name" };
        var schemaOpt = new Option<string?>("--schema") { Description = "Optional schema name" };
        var connOpts = new ConnectionOptionSet();

        var cmd = new Command("ddl", "Generate CREATE TABLE DDL script for a table");
        cmd.Arguments.Add(tableArg);
        cmd.Options.Add(schemaOpt);
        connOpts.AttachTo(cmd);

        cmd.SetAction((parseResult, ct) => CliCommandExecutor.ExecuteAsync(
            "schema.ddl", parseResult, runtime, globals,
            async (scope, writer, format) =>
            {
                var table = parseResult.GetRequiredValue(tableArg);
                var schema = parseResult.GetValue(schemaOpt);
                var config = await connOpts.ResolveAsync(parseResult, runtime, globals, scope, ct);

                await using var session = await scope.OpenSessionAsync(config, ct);
                var ddl = await session.Client.GenerateCreateTableSqlAsync(table, schema, ct);

                if (format is OutputFormat.Json or OutputFormat.JsonLines)
                {
                    writer.WriteSuccess(format, "schema.ddl", new Dictionary<string, object?>
                    {
                        ["table"] = table,
                        ["schema"] = schema,
                        ["ddl"] = ddl
                    });
                }
                else
                {
                    writer.WriteRawText(ddl);
                }
            }));

        return cmd;
    }

    private static Command BuildDescribe(CliRuntime runtime, GlobalCliOptions globals)
    {
        var tableArg = new Argument<string>("table") { Description = "Table name to inspect completely" };
        var schemaOpt = new Option<string?>("--schema") { Description = "Optional schema name" };
        var connOpts = new ConnectionOptionSet();

        var cmd = new Command("describe", "Fetch columns, primary/foreign keys, indexes, triggers, and DDL in one call");
        cmd.Aliases.Add("desc");
        cmd.Arguments.Add(tableArg);
        cmd.Options.Add(schemaOpt);
        connOpts.AttachTo(cmd);

        cmd.SetAction((parseResult, ct) => CliCommandExecutor.ExecuteAsync(
            "schema.describe", parseResult, runtime, globals,
            async (scope, writer, format) =>
            {
                var table = parseResult.GetRequiredValue(tableArg);
                var schema = parseResult.GetValue(schemaOpt);
                var config = await connOpts.ResolveAsync(parseResult, runtime, globals, scope, ct);

                await using var session = await scope.OpenSessionAsync(config, ct);
                var columns = await session.Client.ListTableColumnsAsync(table, schema, ct);
                var indexes = await session.Client.ListTableIndexesAsync(table, schema, ct);
                var keys = await session.Client.GetTableKeysAsync(table, schema, ct);
                var triggers = await session.Client.ListTableTriggersAsync(table, schema, ct);
                var ddl = await session.Client.GenerateCreateTableSqlAsync(table, schema, ct);

                if (format is OutputFormat.Json or OutputFormat.JsonLines)
                {
                    writer.WriteSuccess(format, "schema.describe", new Dictionary<string, object?>
                    {
                        ["table"] = table,
                        ["schema"] = schema,
                        ["engine"] = config.ConnectionType.ToString(),
                        ["primaryKeys"] = columns.Where(c => c.IsPrimaryKey).Select(c => c.ColumnName).ToList(),
                        ["columns"] = columns,
                        ["indexes"] = indexes,
                        ["foreignKeys"] = keys,
                        ["triggers"] = triggers,
                        ["ddl"] = ddl
                    });
                    return;
                }

                var sb = new StringBuilder();
                sb.AppendLine($"Table: {(string.IsNullOrEmpty(schema) ? table : $"{schema}.{table}")} ({config.ConnectionType})");
                sb.AppendLine();
                sb.AppendLine($"Columns ({columns.Count}):");
                foreach (var c in columns)
                {
                    var flags = new List<string>();
                    if (c.IsPrimaryKey) flags.Add("PK");
                    if (c.IsAutoIncrement) flags.Add("AUTO");
                    if (!c.Nullable) flags.Add("NOT NULL");
                    if (!string.IsNullOrEmpty(c.DefaultValue)) flags.Add($"DEFAULT {c.DefaultValue}");
                    var flagStr = flags.Count > 0 ? $" [{string.Join(", ", flags)}]" : string.Empty;
                    sb.AppendLine($"  - {c.ColumnName}: {c.DataType}{flagStr}");
                }

                if (keys.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine($"Foreign Keys ({keys.Count}):");
                    foreach (var k in keys)
                    {
                        sb.AppendLine($"  - {k.ColumnName} -> {k.ReferencedTable}.{k.ReferencedColumn} ({k.ConstraintName})");
                    }
                }

                if (indexes.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine($"Indexes ({indexes.Count}):");
                    foreach (var idx in indexes)
                    {
                        sb.AppendLine($"  - {idx.Name} ({string.Join(", ", idx.Columns)}) unique={idx.IsUnique}");
                    }
                }

                if (triggers.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine($"Triggers ({triggers.Count}):");
                    foreach (var trg in triggers)
                    {
                        sb.AppendLine($"  - {trg.Name}: {trg.Timing} {trg.Event}");
                    }
                }

                if (!string.IsNullOrWhiteSpace(ddl))
                {
                    sb.AppendLine();
                    sb.AppendLine("DDL:");
                    sb.AppendLine(ddl);
                }

                writer.WriteRawText(sb.ToString().TrimEnd());
            }));

        return cmd;
    }
}
