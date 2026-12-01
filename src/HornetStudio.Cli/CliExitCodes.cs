namespace HornetStudio.Cli;

/// <summary>
/// Semantic process exit codes for HornetStudio CLI and AI-agent automation.
/// </summary>
public static class CliExitCodes
{
    public const int Success = 0;
    public const int GeneralError = 1;
    public const int UsageError = 2;
    public const int ConnectionError = 3;
    public const int NotFound = 4;
    public const int PermissionDenied = 5;
}
