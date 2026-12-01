using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HornetStudio.Core.Domain.Models;

namespace HornetStudio.Cli.Output;

/// <summary>
/// Formats CLI responses cleanly, keeping stdout exclusively for structured output
/// and stderr exclusively for diagnostics and errors.
/// </summary>
public sealed class CliOutputWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private readonly CliRuntime _runtime;

    public CliOutputWriter(CliRuntime runtime)
    {
        _runtime = runtime;
    }

    public void WriteInfo(string message, bool quiet, OutputFormat format)
    {
        if (quiet || format is OutputFormat.Json or OutputFormat.JsonLines)
            return;

        _runtime.Error.WriteLine(message);
    }

    public void WriteRawText(string text)
    {
        _runtime.Out.WriteLine(text);
    }

    public void WriteSuccess(OutputFormat format, string command, object? data, Dictionary<string, object?>? meta = null)
    {
        if (format == OutputFormat.Json)
        {
            var envelope = new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["command"] = command,
                ["meta"] = meta,
                ["data"] = NormalizeValue(data)
            };
            _runtime.Out.WriteLine(JsonSerializer.Serialize(envelope, JsonOptions));
            return;
        }

        if (format == OutputFormat.JsonLines)
        {
            var envelope = new Dictionary<string, object?>
            {
                ["ok"] = true,
                ["command"] = command,
                ["meta"] = meta,
                ["data"] = NormalizeValue(data)
            };
            _runtime.Out.WriteLine(JsonSerializer.Serialize(envelope, CompactJsonOptions));
            return;
        }

        if (data is string str)
        {
            _runtime.Out.WriteLine(str);
            return;
        }

        if (data is IDictionary<string, object?> dict)
        {
            WriteKeyValues(format, dict);
            return;
        }

        if (data != null)
        {
            var json = JsonSerializer.SerializeToElement(data, JsonOptions);
            if (json.ValueKind == JsonValueKind.Object)
            {
                var flat = new Dictionary<string, object?>();
                foreach (var prop in json.EnumerateObject())
                {
                    flat[prop.Name] = prop.Value.ValueKind switch
                    {
                        JsonValueKind.String => prop.Value.GetString(),
                        JsonValueKind.Number => prop.Value.ToString(),
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.Null => null,
                        _ => prop.Value.GetRawText()
                    };
                }
                WriteKeyValues(format, flat);
                return;
            }
        }

        _runtime.Out.WriteLine("OK");
    }

    public void WriteTabular(
        OutputFormat format,
        string command,
        IReadOnlyList<QueryResultColumn> columns,
        IReadOnlyList<object?[]> rows,
        Dictionary<string, object?>? meta = null)
    {
        switch (format)
        {
            case OutputFormat.Json:
                WriteJsonTabular(command, columns, rows, meta);
                break;
            case OutputFormat.JsonLines:
                WriteJsonLinesTabular(columns, rows);
                break;
            case OutputFormat.Csv:
                WriteCsvTabular(columns, rows);
                break;
            case OutputFormat.Markdown:
                WriteMarkdownTabular(columns, rows);
                break;
            default:
                WriteAsciiTable(columns, rows, meta);
                break;
        }
    }

    public void WriteError(OutputFormat format, string command, CliException ex)
    {
        if (format is OutputFormat.Json or OutputFormat.JsonLines)
        {
            var payload = new Dictionary<string, object?>
            {
                ["ok"] = false,
                ["command"] = command,
                ["error"] = new Dictionary<string, object?>
                {
                    ["code"] = ex.ErrorCode,
                    ["message"] = ex.Message,
                    ["hint"] = ex.Hint
                }
            };
            _runtime.Error.WriteLine(JsonSerializer.Serialize(payload, format == OutputFormat.Json ? JsonOptions : CompactJsonOptions));
            return;
        }

        _runtime.Error.WriteLine($"Error [{ex.ErrorCode}]: {ex.Message}");
        if (!string.IsNullOrWhiteSpace(ex.Hint))
        {
            _runtime.Error.WriteLine($"Hint: {ex.Hint}");
        }
    }

    private void WriteKeyValues(OutputFormat format, IDictionary<string, object?> values)
    {
        var cols = new List<QueryResultColumn>
        {
            new() { Name = "Key", Type = "String", Ordinal = 0 },
            new() { Name = "Value", Type = "String", Ordinal = 1 }
        };
        var rows = values.Select(kv => new object?[] { kv.Key, kv.Value }).ToList();
        WriteTabular(format, "result", cols, rows);
    }

    private void WriteJsonTabular(
        string command,
        IReadOnlyList<QueryResultColumn> columns,
        IReadOnlyList<object?[]> rows,
        Dictionary<string, object?>? meta)
    {
        var rowObjects = new List<Dictionary<string, object?>>(rows.Count);
        foreach (var row in rows)
        {
            var dict = new Dictionary<string, object?>(columns.Count);
            for (int i = 0; i < columns.Count; i++)
            {
                var key = columns[i].Name;
                if (dict.ContainsKey(key))
                    key = $"{key}_{i}";
                dict[key] = i < row.Length ? NormalizeValue(row[i]) : null;
            }
            rowObjects.Add(dict);
        }

        var colDescriptors = columns.Select(c => new Dictionary<string, object?>
        {
            ["name"] = c.Name,
            ["type"] = c.Type
        }).ToList();

        var envelope = new Dictionary<string, object?>
        {
            ["ok"] = true,
            ["command"] = command,
            ["meta"] = meta,
            ["columns"] = colDescriptors,
            ["rows"] = rowObjects
        };

        _runtime.Out.WriteLine(JsonSerializer.Serialize(envelope, JsonOptions));
    }

    private void WriteJsonLinesTabular(IReadOnlyList<QueryResultColumn> columns, IReadOnlyList<object?[]> rows)
    {
        foreach (var row in rows)
        {
            var dict = new Dictionary<string, object?>(columns.Count);
            for (int i = 0; i < columns.Count; i++)
            {
                var key = columns[i].Name;
                if (dict.ContainsKey(key))
                    key = $"{key}_{i}";
                dict[key] = i < row.Length ? NormalizeValue(row[i]) : null;
            }
            _runtime.Out.WriteLine(JsonSerializer.Serialize(dict, CompactJsonOptions));
        }
    }

    private void WriteCsvTabular(IReadOnlyList<QueryResultColumn> columns, IReadOnlyList<object?[]> rows)
    {
        if (columns.Count > 0)
        {
            _runtime.Out.WriteLine(string.Join(",", columns.Select(c => EscapeCsv(c.Name))));
        }

        foreach (var row in rows)
        {
            var cells = new string[columns.Count];
            for (int i = 0; i < columns.Count; i++)
            {
                var val = i < row.Length ? row[i] : null;
                cells[i] = EscapeCsv(FormatScalar(val, nullPlaceholder: string.Empty));
            }
            _runtime.Out.WriteLine(string.Join(",", cells));
        }
    }

    private void WriteMarkdownTabular(IReadOnlyList<QueryResultColumn> columns, IReadOnlyList<object?[]> rows)
    {
        if (columns.Count == 0)
        {
            _runtime.Out.WriteLine("_No columns returned._");
            return;
        }

        _runtime.Out.WriteLine("| " + string.Join(" | ", columns.Select(c => EscapeMarkdown(c.Name))) + " |");
        _runtime.Out.WriteLine("| " + string.Join(" | ", columns.Select(_ => "---")) + " |");

        foreach (var row in rows)
        {
            var cells = new string[columns.Count];
            for (int i = 0; i < columns.Count; i++)
            {
                var val = i < row.Length ? row[i] : null;
                cells[i] = EscapeMarkdown(FormatScalar(val, "NULL"));
            }
            _runtime.Out.WriteLine("| " + string.Join(" | ", cells) + " |");
        }
    }

    private void WriteAsciiTable(
        IReadOnlyList<QueryResultColumn> columns,
        IReadOnlyList<object?[]> rows,
        Dictionary<string, object?>? meta)
    {
        if (columns.Count == 0)
        {
            if (meta != null && meta.TryGetValue("affectedRows", out var aff) && aff != null)
            {
                _runtime.Out.WriteLine($"OK ({aff} affected rows)");
            }
            else
            {
                _runtime.Out.WriteLine("(0 rows)");
            }
            return;
        }

        const int maxCellWidth = 120;
        var widths = new int[columns.Count];
        for (int i = 0; i < columns.Count; i++)
        {
            widths[i] = Math.Clamp(columns[i].Name.Length, 1, maxCellWidth);
        }

        var formattedRows = new List<string[]>(rows.Count);
        foreach (var row in rows)
        {
            var line = new string[columns.Count];
            for (int i = 0; i < columns.Count; i++)
            {
                var text = FormatScalar(i < row.Length ? row[i] : null, "NULL")
                    .Replace('\r', ' ')
                    .Replace('\n', ' ');

                if (text.Length > maxCellWidth)
                    text = text[..(maxCellWidth - 1)] + "…";

                line[i] = text;
                if (text.Length > widths[i])
                    widths[i] = text.Length;
            }
            formattedRows.Add(line);
        }

        var sb = new StringBuilder();
        for (int i = 0; i < columns.Count; i++)
        {
            if (i > 0) sb.Append(" | ");
            sb.Append(columns[i].Name.PadRight(widths[i]));
        }
        _runtime.Out.WriteLine(sb.ToString());

        sb.Clear();
        for (int i = 0; i < columns.Count; i++)
        {
            if (i > 0) sb.Append("-+-");
            sb.Append(new string('-', widths[i]));
        }
        _runtime.Out.WriteLine(sb.ToString());

        foreach (var row in formattedRows)
        {
            sb.Clear();
            for (int i = 0; i < columns.Count; i++)
            {
                if (i > 0) sb.Append(" | ");
                sb.Append(row[i].PadRight(widths[i]));
            }
            _runtime.Out.WriteLine(sb.ToString());
        }

        if (rows.Count == 0)
        {
            _runtime.Out.WriteLine("(0 rows)");
        }
    }

    private static object? NormalizeValue(object? val)
    {
        return val switch
        {
            null or DBNull => null,
            byte[] bytes => Convert.ToBase64String(bytes),
            DateTime dt => dt.ToString("O", CultureInfo.InvariantCulture),
            DateTimeOffset dto => dto.ToString("O", CultureInfo.InvariantCulture),
            BigInteger bi => bi.ToString(CultureInfo.InvariantCulture),
            _ => val
        };
    }

    private static string FormatScalar(object? val, string nullPlaceholder)
    {
        if (val is null or DBNull)
            return nullPlaceholder;

        return val switch
        {
            byte[] bytes => Convert.ToBase64String(bytes),
            DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            DateTimeOffset dto => dto.ToString("O", CultureInfo.InvariantCulture),
            IFormattable fmt => fmt.ToString(null, CultureInfo.InvariantCulture),
            _ => val.ToString() ?? string.Empty
        };
    }

    private static string EscapeCsv(string field)
    {
        if (field.Contains(',') || field.Contains('"') || field.Contains('\n') || field.Contains('\r'))
        {
            return "\"" + field.Replace("\"", "\"\"") + "\"";
        }
        return field;
    }

    private static string EscapeMarkdown(string field)
    {
        return field
            .Replace("|", "\\|")
            .Replace("\r", " ")
            .Replace("\n", " ");
    }
}
