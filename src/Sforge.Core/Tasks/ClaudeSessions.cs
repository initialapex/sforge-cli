using Sforge.Core.Meeting;

namespace Sforge.Core.Tasks;

/// <summary>
/// What claude itself says about its sessions (<c>claude agents --json</c>). The session files keep <c>running</c> or
/// <c>waiting</c> when no hook wrote the end of a turn: an interrupt, a killed claude, a session that left the folder.
/// </summary>
/// <param name="runner">Starts claude.</param>
/// <param name="configFolder">The value of <c>CLAUDE_CONFIG_DIR</c>, or null for claude's default folder.</param>
/// <param name="homeFolder">The user's home folder, which holds the default config folder.</param>
public sealed class ClaudeSessions(IProcessRunner runner, string? configFolder, string homeFolder)
{
    /// <summary>The workshops with the real state of each session; the files stay as they are.</summary>
    public IReadOnlyList<WorkshopInfo> WithRealStates(IReadOnlyList<WorkshopInfo> workshops) =>
        throw new NotImplementedException($"{runner} {configFolder} {homeFolder}");
}
