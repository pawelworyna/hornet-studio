using System.CommandLine;
using HornetStudio.Core.Common;
using HornetStudio.Core.Domain.Enums;

namespace HornetStudio.Cli.Commands;

public static class VersionCommand
{
    public static Command Build(CliRuntime runtime, GlobalCliOptions globals)
    {
        var cmd = new Command("version", "Show HornetStudio CLI version, runtime info, and supported database engines");

        cmd.SetAction((parseResult, _) => CliCommandExecutor.ExecuteAsync(
            "version", parseResult, runtime, globals,
            (_, writer, format) =>
            {
                var engines = Enum.GetNames<ConnectionType>()
                    .Where(n => n != nameof(ConnectionType.Other))
                    .OrderBy(n => n)
                    .ToArray();

                if (format is OutputFormat.Json or OutputFormat.JsonLines)
                {
                    writer.WriteSuccess(format, "version", new Dictionary<string, object?>
                    {
                        ["version"] = AppVersion.SemVer,
                        ["fullVersion"] = AppVersion.FullVersion,
                        ["commitHash"] = AppVersion.CommitHash,
                        ["runtime"] = Environment.Version.ToString(),
                        ["os"] = Environment.OSVersion.ToString(),
                        ["supportedEngines"] = engines
                    });
                }
                else
                {
                    writer.WriteRawText($"HornetStudio CLI {AppVersion.DisplayVersion} (.NET {Environment.Version})");
                    writer.WriteRawText($"Supported engines ({engines.Length}): {string.Join(", ", engines)}");
                }

                return Task.CompletedTask;
            }));

        return cmd;
    }
}
