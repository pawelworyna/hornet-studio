namespace HornetStudio.Cli;

public enum OutputFormat
{
    Table,
    Json,
    JsonLines,
    Csv,
    Markdown
}

public static class OutputFormatParser
{
    public static OutputFormat Parse(string? formatOption, bool jsonFlag, string? envDefault)
    {
        if (jsonFlag)
            return OutputFormat.Json;

        var raw = !string.IsNullOrWhiteSpace(formatOption)
            ? formatOption
            : envDefault;

        if (string.IsNullOrWhiteSpace(raw))
            return OutputFormat.Table;

        return raw.Trim().ToLowerInvariant() switch
        {
            "table" or "tbl" => OutputFormat.Table,
            "json" => OutputFormat.Json,
            "jsonl" or "ndjson" or "jsonlines" => OutputFormat.JsonLines,
            "csv" => OutputFormat.Csv,
            "md" or "markdown" => OutputFormat.Markdown,
            _ => throw new CliException(
                CliExitCodes.UsageError,
                "INVALID_FORMAT",
                $"Unsupported output format '{raw}'.",
                "Use one of: table, json, jsonl, csv, markdown.")
        };
    }
}
