namespace Sforge.Core.Setup;

/// <summary>
/// The command line tool of a hosting platform (gh for github, glab for gitlab) and the texts that say how to install
/// it or log in with it; doctor's host-login check and the issue commands give the same advice.
/// </summary>
public sealed record HostTool(string Name, string Product, string WingetId)
{
    public static readonly HostTool GitHub = new("gh", "GitHub CLI", "GitHub.cli");

    public static readonly HostTool GitLab = new("glab", "GitLab CLI", "GLab.GLab");

    /// <summary>The tool of <paramref name="platform"/> (github or gitlab); null for any other platform.</summary>
    public static HostTool? For(string platform) => platform switch
    {
        "github" => GitHub,
        "gitlab" => GitLab,
        _ => null,
    };

    public string NotInstalled => $"{Name} is not installed or not on PATH.";

    public string InstallCommand => $"winget install --id {WingetId} -e";

    public string NotLoggedIn(string host) => $"{Name} is not logged in to {host}.";

    public string LoginCommand(string host) => $"{Name} auth login --hostname {host}";
}
