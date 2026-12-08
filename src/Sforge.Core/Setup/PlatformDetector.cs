using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Sforge.Core.Setup;

/// <summary>
/// Detects the hosting platform of a repository from its remote URL: github.com is GitHub; a host whose
/// name contains "gitlab", or that glab is logged in to (self-hosted GitLab), is GitLab; anything else
/// is unknown and the developer decides.
/// </summary>
public static partial class PlatformDetector
{
    [GeneratedRegex(@"Logged in to (\S+)")]
    private static partial Regex GlabLoggedIn();

    [GeneratedRegex(@"^(?:[a-z+]+://)?(?:[^@/]+@)?([^/:]+)", RegexOptions.IgnoreCase)]
    private static partial Regex UrlHost();

    /// <summary>The host of a remote URL: https://host/x, ssh://git@host:22/x, or git@host:x.</summary>
    public static string? HostOf(string? remoteUrl)
    {
        if (string.IsNullOrWhiteSpace(remoteUrl))
        {
            return null;
        }

        var match = UrlHost().Match(remoteUrl.Trim());
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
    }

    /// <summary>Hosts in the output of <c>glab auth status</c>.</summary>
    public static IReadOnlyList<string> GlabHosts(string? glabStatusOutput) =>
        GlabLoggedIn().Matches(glabStatusOutput ?? string.Empty)
            .Select(m => m.Groups[1].Value.Trim().TrimEnd('.').ToLowerInvariant())
            .Distinct()
            .ToList();

    /// <summary>Returns github, gitlab, none (no remote), or unknown.</summary>
    public static string Detect(string? remoteUrl, Func<string?> glabStatus)
    {
        var host = HostOf(remoteUrl);
        if (host is null)
        {
            return "none";
        }

        if (host == "github.com" || host.EndsWith(".github.com", StringComparison.Ordinal))
        {
            return "github";
        }

        if (host.Contains("gitlab", StringComparison.Ordinal))
        {
            return "gitlab";
        }

        return GlabHosts(glabStatus()).Contains(host) ? "gitlab" : "unknown";
    }

    /// <summary>
    /// Runs <c>glab auth status</c> with glab from PATH, else with the glab.exe next to sforge.exe (the offline
    /// package bundles it there); null when neither answers. <paramref name="start"/> runs one program and returns
    /// its output, or null when it cannot be started.
    /// </summary>
    public static string? RunGlabStatus(string? sforgeExecutable, Func<string, string?> start) =>
        throw new NotImplementedException();

    /// <summary>Runs <c>glab auth status</c>; null when glab is not installed.</summary>
    public static string? RunGlabStatus()
    {
        try
        {
            var info = new ProcessStartInfo("glab", "auth status")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(info);
            if (process is null)
            {
                return null;
            }

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15000))
            {
                process.Kill(entireProcessTree: true);
                return null;
            }

            // glab prints the status to stderr.
            return stdout.Result + "\n" + stderr.Result;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }
}
