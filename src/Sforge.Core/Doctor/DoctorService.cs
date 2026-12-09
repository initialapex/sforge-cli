using Sforge.Core.Meeting;

namespace Sforge.Core.Doctor;

/// <summary>How to fix an item: the app runs <see cref="Commands"/> itself (kind app) or the developer does (kind terminal).</summary>
public sealed record DoctorFix(string Kind, string? Action, string Label, IReadOnlyList<string> Commands, string? Cwd, string? Confirm);

/// <summary>One check of <c>sforge doctor</c>. <see cref="Facts"/> carry the values the app builds its own text from.</summary>
public sealed record DoctorItem(
    string Id,
    string Group,
    string Status,
    string Title,
    string Detail,
    string Why,
    IReadOnlyList<string> WaitsFor,
    IReadOnlyDictionary<string, string> Facts,
    DoctorFix? Fix);

public sealed record DoctorSummary(int Ok, int Need, int Block, int Wait);

public sealed record DoctorReport(IReadOnlyDictionary<string, string> Minimums, IReadOnlyList<DoctorItem> Items, DoctorSummary Summary);

/// <summary>
/// Options of <c>sforge doctor</c>: the folder to check, this process's sforge.exe when it is one, and the runner of the
/// outside programs (claude, gh, glab, git --version), which tests replace.
/// </summary>
public sealed record DoctorOptions(string Directory, string? SforgeExecutable, IProcessRunner Runner);

/// <summary><c>sforge doctor</c>: what the app and the developer need before an agent starts (APP-18, APP-23).</summary>
public static class DoctorService
{
    public const string Machine = "machine";
    public const string Repo = "repo";

    public const string Ok = "ok";
    public const string Need = "need";
    public const string Block = "block";
    public const string Wait = "wait";

    /// <summary>The oldest Claude Code the app works with; minimum versions live only here.</summary>
    public const string MinimumClaudeVersion = "2.1.280";

    public static DoctorReport Check(DoctorOptions options) => throw new NotImplementedException();

    public static Outcome Run(DoctorOptions options) => throw new NotImplementedException();
}
