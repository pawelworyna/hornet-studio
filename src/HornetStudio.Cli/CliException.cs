namespace HornetStudio.Cli;

public sealed class CliException : Exception
{
    public int ExitCode { get; }
    public string ErrorCode { get; }
    public string? Hint { get; }

    public CliException(int exitCode, string errorCode, string message, string? hint = null, Exception? innerException = null)
        : base(message, innerException)
    {
        ExitCode = exitCode;
        ErrorCode = errorCode;
        Hint = hint;
    }
}
