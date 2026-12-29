namespace Sforge.Core;

/// <summary>Exit codes shared by every sforge command.</summary>
public static class ExitCodes
{
    public const int Ok = 0;
    public const int Error = 1;

    /// <summary>The action needs the developer's confirmation first; nothing was changed.</summary>
    public const int NeedsConfirmation = 3;

    /// <summary>The request was made for an older state than the current one; nothing was changed.</summary>
    public const int Stale = 4;

    public const int Usage = 64;
}

/// <summary>Result of a command: an exit code, a message for people, and data for skills and the app.</summary>
public sealed record Outcome(int ExitCode, string Message, object? Data = null)
{
    public static Outcome Ok(string message, object? data = null) => new(ExitCodes.Ok, message, data);

    public static Outcome Error(string message, object? data = null) => new(ExitCodes.Error, message, data);

    public static Outcome NeedsConfirmation(string message, object? data = null) =>
        new(ExitCodes.NeedsConfirmation, message, data);

    public static Outcome Stale(string message, object? data = null) => new(ExitCodes.Stale, message, data);
}
