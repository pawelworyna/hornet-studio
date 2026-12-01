using System.CommandLine;
using System.Diagnostics;

namespace HornetStudio.Cli.Commands;

public static class OpenCommand
{
    public static Command Build(CliRuntime runtime, GlobalCliOptions globals)
    {
        var targetArg = new Argument<string?>("target")
        {
            Description = "Optional saved connection name or local database file path (.db, .sqlite, .duckdb, .fdb)",
            Arity = ArgumentArity.ZeroOrOne,
            DefaultValueFactory = _ => null
        };

        var cmd = new Command("open", "Launch the HornetStudio Desktop GUI, optionally opening a connection or database file");
        cmd.Arguments.Add(targetArg);

        cmd.SetAction((parseResult, ct) => CliCommandExecutor.ExecuteAsync(
            "open", parseResult, runtime, globals,
            async (_, writer, format) =>
            {
                var target = parseResult.GetValue(targetArg);
                var exePath = LocateDesktopExecutable()
                    ?? throw new CliException(
                        CliExitCodes.NotFound,
                        "DESKTOP_BINARY_NOT_FOUND",
                        "Could not locate HornetStudio.Desktop executable next to hornet CLI.",
                        "Ensure HornetStudio.Desktop is installed alongside the CLI binary.");

                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    UseShellExecute = false
                };

                if (!string.IsNullOrWhiteSpace(target))
                {
                    if (File.Exists(target))
                    {
                        psi.ArgumentList.Add("--file");
                        psi.ArgumentList.Add(Path.GetFullPath(target));
                    }
                    else
                    {
                        psi.ArgumentList.Add("--connect");
                        psi.ArgumentList.Add(target);
                    }
                }

                var proc = Process.Start(psi);
                await Task.CompletedTask;

                writer.WriteSuccess(format, "open", new Dictionary<string, object?>
                {
                    ["executable"] = exePath,
                    ["target"] = target,
                    ["launched"] = proc != null,
                    ["pid"] = proc?.Id
                });
            }));

        return cmd;
    }

    private static string? LocateDesktopExecutable()
    {
        var baseDir = AppContext.BaseDirectory;
        var binaryName = OperatingSystem.IsWindows() ? "HornetStudio.Desktop.exe" : "HornetStudio.Desktop";

        var candidates = new[]
        {
            Path.Combine(baseDir, binaryName),
            Path.Combine(baseDir, "..", binaryName),
            Path.Combine(baseDir, "..", "lib", "hornetstudio", binaryName),
            "/usr/lib/hornetstudio/HornetStudio.Desktop",
            "/Applications/HornetStudio.app/Contents/MacOS/HornetStudio.Desktop"
        };

        foreach (var candidate in candidates)
        {
            var full = Path.GetFullPath(candidate);
            if (File.Exists(full))
                return full;
        }

        return null;
    }
}
