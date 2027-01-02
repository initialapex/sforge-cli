using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Sforge.Core;
using Sforge.Core.Guard;
using Sforge.Core.Hooks;
using Sforge.Core.Lessons;
using Sforge.Core.Lint;
using Sforge.Core.Locking;
using Sforge.Core.Meeting;
using Sforge.Core.Setup;
using Sforge.Core.Tasks;
using Sforge.Core.Verify;

namespace Sforge.Cli;

public static class Program
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    public static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            return Run(args, StandardInput(Console.OpenStandardInput()), Console.Out, Console.Error, Environment.CurrentDirectory);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"sforge: {ex.Message}");
            return ExitCodes.Error;
        }
    }

    /// <summary>
    /// Standard input as UTF-8 whatever the console code page is, with the leading byte order marks dropped
    /// (a UTF-16 mark is still honored). Console.In would decode with the console input code page and keep
    /// U+FEFF in the text.
    /// </summary>
    public static TextReader StandardInput(Stream stream) =>
        new LeadingMarksSkipped(new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true));

    /// <summary>
    /// Drops every U+FEFF at the start: PowerShell 5.1 with a UTF-8 $OutputEncoding pipes EF BB BF twice, and
    /// StreamReader consumes only the first. Skipped on the first read, so a command that never reads standard
    /// input never waits on it.
    /// </summary>
    private sealed class LeadingMarksSkipped(TextReader inner) : TextReader
    {
        private bool _skipped;

        private TextReader Inner
        {
            get
            {
                if (!_skipped)
                {
                    _skipped = true;
                    while (inner.Peek() == '\uFEFF')
                    {
                        inner.Read();
                    }
                }

                return inner;
            }
        }

        public override int Peek() => Inner.Peek();

        public override int Read() => Inner.Read();

        public override int Read(char[] buffer, int index, int count) => Inner.Read(buffer, index, count);

        public override string? ReadLine() => Inner.ReadLine();

        public override string ReadToEnd() => Inner.ReadToEnd();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    /// <summary>Runs one command; separated from <see cref="Main"/> so tests can call it.</summary>
    public static int Run(string[] args, TextReader stdin, TextWriter stdout, TextWriter stderr, string cwd) =>
        Run(args, stdin, stdout, stderr, cwd, new ProcessRunner());

    /// <summary>
    /// Runs one command with <paramref name="tracker"/> as the runner of gh and glab for the issue tracker (issue,
    /// start --issue, close); tests pass a fake.
    /// </summary>
    public static int Run(string[] args, TextReader stdin, TextWriter stdout, TextWriter stderr, string cwd, IProcessRunner tracker)
    {
        var parsed = Arguments.Parse(args);
        var command = parsed.Positional.FirstOrDefault();

        // A help request never runs the command: --help or -h anywhere, or "help <command>".
        var helpFor = command == "help" ? parsed.Positional.ElementAtOrDefault(1)
            : parsed.Flag("help") || parsed.Positional.Contains("-h") ? command
            : null;
        if (helpFor is not null and not ("help" or "-h"))
        {
            if (CommandHelp(helpFor) is not { } help)
            {
                return UsageError(stderr, $"Unknown command '{helpFor}'.");
            }

            stdout.WriteLine(help);
            return ExitCodes.Ok;
        }

        switch (command)
        {
            case null or "help" or "-h":
                stdout.WriteLine(Usage);
                return command is null && !parsed.Flag("help") ? ExitCodes.Usage : ExitCodes.Ok;
            case "version" when parsed.Positional.ElementAtOrDefault(1) == "check":
                return Write(Sforge.Core.Versioning.VersionCheck.Run(cwd, parsed.Option("scripts"), parsed.Option("package-scripts")), parsed, stdout, stderr);
            case "--version" or "version":
                stdout.WriteLine(Version);
                return ExitCodes.Ok;
            case "setup":
                return Write(SetupService.Run(new SetupOptions(
                    parsed.Option("repo") ?? cwd,
                    SforgeExecutable,
                    parsed.Flag("replace-hooks-path"))), parsed, stdout, stderr);
            case "doctor":
            {
                var outcome = Sforge.Core.Doctor.DoctorService.Run(new Sforge.Core.Doctor.DoctorOptions(
                    Path.GetFullPath(parsed.Option("repo") ?? cwd, cwd), SforgeExecutable, new ProcessRunner()));
                if (parsed.Flag("json"))
                {
                    return Write(outcome, parsed, stdout, stderr);
                }

                // The list is the answer, also when an item is not ok.
                stdout.WriteLine(outcome.Message);
                return outcome.ExitCode;
            }
            case "start":
                return Write(TaskService.Start(new StartOptions(
                    cwd,
                    parsed.Option("type") ?? string.Empty,
                    parsed.Option("name") ?? string.Empty,
                    parsed.Option("title"),
                    parsed.Option("version"),
                    DateTimeOffset.Now,
                    WorkshopCommands.PluginRoot(parsed.Option("plugin")),
                    parsed.Option("at"),
                    parsed.Option("issue"),
                    tracker)), parsed, stdout, stderr);
            case "progress":
                return parsed.Positional.ElementAtOrDefault(1) switch
                {
                    "init" => Write(WorkshopCommands.InitProgress(cwd, parsed.Option("plugin")), parsed, stdout, stderr),
                    "show" => Write(WorkshopCommands.ShowProgress(cwd), parsed, stdout, stderr),
                    "set" when parsed.Positional.Count >= 4 => Write(
                        WorkshopCommands.SetProgress(cwd, parsed.Positional[2], parsed.Positional[3], parsed.Option("note")),
                        parsed, stdout, stderr),
                    "add" when parsed.Positional.Count >= 3 => Write(
                        WorkshopCommands.AddProgress(cwd, parsed.Positional[2], parsed.Option("after")), parsed, stdout, stderr),
                    _ => UsageError(stderr, ProgressUsage),
                };
            case "list":
                return Write(TaskService.List(cwd, new ClaudeSessions(
                    new ProcessRunner(),
                    Environment.GetEnvironmentVariable(ClaudeSessions.ConfigVariable),
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))), parsed, stdout, stderr);
            case "abandon":
                return parsed.Positional.Count < 2
                    ? UsageError(stderr, "abandon needs the task id: sforge abandon <id> [--reason \"...\"] [--yes]")
                    : Write(TaskService.Abandon(cwd, parsed.Positional[1], parsed.Flag("yes"), parsed.Option("reason")), parsed, stdout, stderr);
            case "close":
                return parsed.Positional.Count < 2
                    ? UsageError(stderr, "close needs the task id: sforge close <id> [--discard-uncommitted]")
                    : Write(TaskService.Close(cwd, parsed.Positional[1], tracker: tracker,
                        discardUncommitted: parsed.Flag("discard-uncommitted")), parsed, stdout, stderr);
            case "issue":
                return RunIssue(parsed, cwd, tracker, stdout, stderr);
            case "archive":
                return parsed.Positional.ElementAtOrDefault(1) switch
                {
                    "list" => Write(Sforge.Core.Archive.ArchiveCommands.List(cwd), parsed, stdout, stderr),
                    "show" when parsed.Positional.Count >= 3 => Write(
                        Sforge.Core.Archive.ArchiveCommands.Show(cwd, parsed.Positional[2]), parsed, stdout, stderr),
                    _ => UsageError(stderr, "Usage: sforge archive list | show <id>"),
                };
            case "state":
                return RunState(parsed, cwd, stdout, stderr);
            case "phase":
                return parsed.Positional.ElementAtOrDefault(1) == "set" && parsed.Positional.Count >= 3
                    ? Write(WorkshopCommands.SetPhase(cwd, parsed.Positional[2]), parsed, stdout, stderr)
                    : UsageError(stderr,
                        $"Usage: sforge phase set <{string.Join("|", Phases.All)}> (a study: <{string.Join("|", Phases.Study)}>)");
            case "check":
                return parsed.Positional.ElementAtOrDefault(1) switch
                {
                    "spec" => Write(WorkshopCommands.CheckSpec(cwd), parsed, stdout, stderr),
                    "report" => Write(WorkshopCommands.CheckReport(cwd), parsed, stdout, stderr),
                    "pr" => Write(PrCommands.Check(cwd), parsed, stdout, stderr),
                    "automation-id" => Write(Sforge.Core.Checks.AutomationIdCheck.Run(cwd, parsed.Option("base"), parsed.Flag("all")), parsed, stdout, stderr),
                    _ => UsageError(stderr, "Usage: sforge check spec | report | pr | automation-id [--base <ref>] [--all]"),
                };
            case "lint":
                return parsed.Positional.ElementAtOrDefault(1) == "playbooks"
                    ? Write(PlaybookLint.Run(parsed.Option("plugin") ?? cwd), parsed, stdout, stderr)
                    : UsageError(stderr, "Usage: sforge lint playbooks [--plugin <plugin folder>]");
            case "target":
                return Write(TargetCommand.Run(cwd), parsed, stdout, stderr);
            case "lock":
                return parsed.Positional.ElementAtOrDefault(1) switch
                {
                    "check" => Write(LockCommands.Check(cwd,
                        parsed.Flag("staged") ? LockCheckMode.Staged : parsed.Flag("head") ? LockCheckMode.Head : LockCheckMode.WorkingTree,
                        parsed.Option("base"), parsed.Option("message-file")), parsed, stdout, stderr),
                    "list" => Write(LockCommands.List(cwd, parsed.Option("base")), parsed, stdout, stderr),
                    _ => UsageError(stderr, "Usage: sforge lock check [--staged|--head] [--base <ref>] [--message-file <file>] | lock list"),
                };
            case "verify":
                return parsed.Positional.ElementAtOrDefault(1) switch
                {
                    "record" when parsed.Positional.Count >= 4 => Write(VerifyResults.Record(cwd, parsed.Positional[2], parsed.Positional[3],
                        parsed.Option("by"), parsed.Option("evidence"), parsed.Option("note"), DateTimeOffset.Now,
                        inspectedCommit: parsed.Option("commit") ?? (parsed.Flag("commit") ? string.Empty : null)), parsed, stdout, stderr),
                    "carry" when parsed.Positional.Count >= 3 => Write(VerifyResults.Carry(cwd, parsed.Positional[2],
                        parsed.Option("from"), parsed.Option("reason"),
                        parsed.Option("by") ?? (parsed.Flag("by") ? string.Empty : null), DateTimeOffset.Now,
                        inspectedCommit: parsed.Option("commit") ?? (parsed.Flag("commit") ? string.Empty : null)), parsed, stdout, stderr),
                    "list" => Write(VerifyList.Run(cwd), parsed, stdout, stderr),
                    _ => UsageError(stderr,
                        "Usage: sforge verify record <case id> <PASS|PASS+NOTES|FAIL|INCONCLUSIVE> [--evidence <path>] [--note \"...\"] [--by developer|verifier|session] [--commit <sha>]\n" +
                        "       sforge verify carry <case id> --from <full sha> --reason \"...\" [--by developer|verifier|session] [--commit <sha>]\n" +
                        "       sforge verify list"),
                };
            case "req":
                return parsed.Positional.ElementAtOrDefault(1) == "show"
                    ? Write(ReqShow.Run(cwd), parsed, stdout, stderr)
                    : UsageError(stderr, "Usage: sforge req show");
            case "lessons":
                return RunLessons(parsed, cwd, stdout, stderr);
            case "pr":
                return parsed.Positional.ElementAtOrDefault(1) switch
                {
                    "body" => Write(PrCommands.Body(cwd), parsed, stdout, stderr),
                    "submodules" => Write(Submodules.Run(cwd), parsed, stdout, stderr),
                    _ => UsageError(stderr, "Usage: sforge pr body | submodules"),
                };
            case "serial":
                return RunSerial(parsed, stdout, stderr);
            case "ui":
                return RunUi(parsed, cwd, stdout, stderr);
            case "release":
                return parsed.Positional.ElementAtOrDefault(1) switch
                {
                    "plan" => Write(Sforge.Core.Release.ReleasePlan.Run(cwd, parsed.Option("pre"), DateOnly.FromDateTime(DateTime.Today)), parsed, stdout, stderr),
                    "start" => Write(Sforge.Core.Release.ReleaseService.Start(cwd, parsed.Option("version"), DateTimeOffset.Now), parsed, stdout, stderr),
                    "tag" when parsed.Positional.Count >= 3 => Write(Sforge.Core.Release.ReleaseService.Tag(cwd, parsed.Positional[2], DateOnly.FromDateTime(DateTime.Today)), parsed, stdout, stderr),
                    "finish" => Write(Sforge.Core.Release.ReleaseService.Finish(cwd, parsed.Flag("yes")), parsed, stdout, stderr),
                    "package" => Write(Sforge.Core.Release.ReleaseService.Package(cwd, parsed.Option("version")), parsed, stdout, stderr),
                    _ => UsageError(stderr, "Usage: sforge release plan [--pre alpha|beta|rc] | start --version X.Y.Z | tag alpha|beta|rc | package [--version X.Y.Z] | finish [--yes]"),
                };
            case "guard":
                return RunGuard(parsed, cwd, stdout, stderr);
            case "hook":
                return RunHook(parsed, stdin, stdout, stderr, cwd);
            case "thread":
                return RunThread(parsed, stdin, cwd, stdout, stderr);
            case "review":
                return parsed.Positional.ElementAtOrDefault(1) == "reply" && parsed.Positional.Count >= 4
                    ? Write(ReviewReplies.Reply(cwd, parsed.Positional[2],
                        parsed.Positional[3] == "-" ? stdin.ReadToEnd() : parsed.Positional[3]), parsed, stdout, stderr)
                    : UsageError(stderr, ReviewUsage);
            case "role":
                return parsed.Positional.ElementAtOrDefault(1) == "list"
                    ? Write(RoleCommands.List(cwd), parsed, stdout, stderr)
                    : UsageError(stderr, "Usage: sforge role list");
            case "meet":
                return RunMeet(parsed, cwd, stdout, stderr);
            default:
                return UsageError(stderr, $"Unknown command '{command}'.");
        }
    }

    private static int RunState(Arguments parsed, string cwd, TextWriter stdout, TextWriter stderr)
    {
        if (parsed.Positional.Count < 3 || parsed.Positional[1] != "set"
            || !SessionStates.TryParseState(parsed.Positional[2], out var state))
        {
            return UsageError(stderr, "Usage: sforge state set <idle|running|waiting>");
        }

        ClaudeHooks.SetState(cwd, state, Participants.Process, DateTimeOffset.Now);
        return Write(Outcome.Ok($"State: {SessionStates.ToKey(state)}."), parsed, stdout, stderr);
    }

    private const string IssueUsage =
        "Usage: sforge issue list [--assignee @me] [--label <label>]... [--milestone <title>] [--search \"<text>\"] [--limit 100]\n" +
        "       sforge issue show <number>\n" +
        "       sforge issue create --title \"<text>\" [--body \"<text>\" | --body-file <file>]";

    /// <summary><c>sforge issue list | show | create</c>: the tracker's issues through gh or glab (cli-interface).</summary>
    private static int RunIssue(Arguments parsed, string cwd, IProcessRunner tracker, TextWriter stdout, TextWriter stderr)
    {
        var p = parsed.Positional;
        switch (p.ElementAtOrDefault(1))
        {
            case "list":
            {
                var limit = Sforge.Core.Issues.IssueListOptions.DefaultLimit;
                if (parsed.Option("limit") is { } text
                    && (!int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out limit) || limit <= 0))
                {
                    return UsageError(stderr, "--limit takes a positive number of issues, for example --limit 50");
                }

                var options = new Sforge.Core.Issues.IssueListOptions(
                    parsed.Option("assignee"), parsed.Options("label"), parsed.Option("milestone"), parsed.Option("search"), limit);
                return Write(Sforge.Core.Issues.IssueCommands.List(cwd, options, tracker), parsed, stdout, stderr);
            }
            case "show" when p.Count >= 3:
                return Write(Sforge.Core.Issues.IssueCommands.Show(cwd, p[2], tracker), parsed, stdout, stderr);
            case "create" when parsed.Option("title") is { } title && !(parsed.Option("body") is not null && parsed.Option("body-file") is not null):
                return Write(Sforge.Core.Issues.IssueCommands.Create(cwd, title, parsed.Option("body"), parsed.Option("body-file"), tracker),
                    parsed, stdout, stderr);
            default:
                return UsageError(stderr, IssueUsage);
        }
    }

    private const string ProgressUsage =
        "Usage: sforge progress init | show | set <step id> <done|doing|todo|na> [--note \"...\"] | add \"<text>\" [--after <step id>]";

    private const string ReviewUsage = "Usage: sforge review reply <comment id> \"<text>\" | -";

    private const string ThreadUsage =
        "Usage: sforge thread open --topic \"<topic>\" [--slug <name>] [--with <role,role>] [--yes]\n" +
        "       sforge thread invite <thread> <role> [--yes]\n" +
        "       sforge thread post <thread> --to <participant,...|all> [--kind <kind>] [--reply-to <id>] [--refs <a,b>]\n" +
        "                          [--relayed-from developer] (--body \"<text>\" | --body-file <file> | --body -)\n" +
        "       sforge thread read <thread> [--new] | close <thread> --outcome \"<decision>\" | list";

    /// <summary><c>sforge thread open | invite | post | read | close | list</c> (one-meeting-room).</summary>
    private static int RunThread(Arguments parsed, TextReader stdin, string cwd, TextWriter stdout, TextWriter stderr)
    {
        var p = parsed.Positional;
        var env = Participants.Process;
        var now = DateTimeOffset.Now;
        var id = p.ElementAtOrDefault(2);
        Outcome? outcome = p.ElementAtOrDefault(1) switch
        {
            "open" => ThreadCommands.Open(cwd,
                new ThreadOpenInput(parsed.Option("topic"), parsed.Option("slug"), SplitList(parsed.Option("with")), parsed.Flag("yes")),
                env, now),
            "invite" when id is not null && p.Count >= 4 => ThreadCommands.Invite(cwd, id, p[3], parsed.Flag("yes"), env),
            "post" when id is not null => ThreadCommands.Post(cwd, id,
                new PostInput(SplitList(parsed.Option("to")), parsed.Option("kind") ?? MessageKinds.Message, parsed.Option("reply-to"),
                    SplitList(parsed.Option("refs")), parsed.Option("relayed-from"), BodyOf(parsed, stdin, cwd, p)),
                env, now),
            "read" when id is not null => ThreadCommands.Read(cwd, id, parsed.Flag("new"), env),
            "close" when id is not null => ThreadCommands.Close(cwd, id, parsed.Option("outcome") ?? string.Empty, env, now),
            "list" => ThreadCommands.List(cwd),
            _ => null,
        };
        return outcome is null ? UsageError(stderr, ThreadUsage) : Write(outcome, parsed, stdout, stderr);
    }

    /// <summary>The message text: --body, --body-file, --body - (standard input), or the words after the thread id.</summary>
    private static string BodyOf(Arguments parsed, TextReader stdin, string cwd, IReadOnlyList<string> positional)
    {
        if (parsed.Option("body-file") is { } file)
        {
            return File.ReadAllText(Path.GetFullPath(file, cwd));
        }

        return parsed.Option("body") switch
        {
            "-" => stdin.ReadToEnd(),
            { } body => body,
            null => string.Join(" ", positional.Skip(3)),
        };
    }

    private static List<string> SplitList(string? value) =>
        value is null ? [] : value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    /// <summary><c>sforge meet run &lt;thread&gt;</c> (meet-run): deliver messages to roles until a stop point.</summary>
    private static int RunMeet(Arguments parsed, string cwd, TextWriter stdout, TextWriter stderr)
    {
        var p = parsed.Positional;
        if (p.ElementAtOrDefault(1) != "run" || p.Count < 3
            || !int.TryParse(parsed.Option("turn-timeout") ?? "30", out var minutes) || minutes <= 0)
        {
            return UsageError(stderr,
                "Usage: sforge meet run <thread> [--backend background|headless] [--turn-timeout <minutes, 30>]\n" +
                "                       [--max-cost <USD>] [--plugin-dir <folder>]");
        }

        decimal? maxCost = null;
        if (parsed.Option("max-cost") is { } text)
        {
            if (!decimal.TryParse(text, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var max))
            {
                return UsageError(stderr, "--max-cost takes US dollars, for example --max-cost 1.50");
            }

            maxCost = max;
        }

        var (backendName, backendError) = MeetBackends.Choose(parsed.Option("backend"), maxCost);
        if (backendName is null)
        {
            return UsageError(stderr, backendError!);
        }

        var pluginDir = parsed.Option("plugin-dir") is { } folder ? Path.GetFullPath(folder, cwd) : null;
        var runner = new ProcessRunner();
        IRoleBackend backend = backendName == HeadlessBackend.Key
            ? new HeadlessBackend(runner, SforgeExecutable ?? "sforge", pluginDir)
            : new BackgroundBackend(runner, () => DateTimeOffset.Now, Thread.Sleep, pluginDir);
        return Write(MeetRunner.Run(cwd, p[2], backend, new MeetOptions(TimeSpan.FromMinutes(minutes), maxCost, SforgeExecutable), Participants.Process),
            parsed, stdout, stderr);
    }

    /// <summary><c>sforge ui ...</c> (T4-4): drive a WPF app by AutomationId.</summary>
    private static int RunUi(Arguments parsed, string cwd, TextWriter stdout, TextWriter stderr)
    {
        // Hidden: sforge ui launch starts this one itself (BannerProcess).
        if (parsed.Positional.ElementAtOrDefault(1) == "banner"
            && int.TryParse(parsed.Option("pid"), out var app) && parsed.Option("text") is { } text)
        {
            return Sforge.Ui.BannerWindow.Run(app, text, stdout);
        }

        // The session file lives in the workshop's untracked .sforge folder, or next to the temp files elsewhere.
        var session = parsed.Option("session")
            ?? (Sforge.Core.Repo.RepoLocation.Find(cwd) is { } location
                ? Path.Combine(location.WorktreeTop, Workshop.LocalFolderName, "ui-session.json")
                : Path.Combine(Path.GetTempPath(), "sforge-ui-session.json"));
        var p = parsed.Positional;
        var seconds = TimeSpan.FromSeconds(double.Parse(parsed.Option("timeout") ?? "10", System.Globalization.CultureInfo.InvariantCulture));
        var outcome = p.ElementAtOrDefault(1) switch
        {
            "launch" when p.Count >= 3 => LaunchUi(parsed, session, cwd, seconds),
            "doctor" => Sforge.Ui.UiTool.Doctor(session),
            "tree" => Sforge.Ui.UiTool.Tree(session, parsed.Option("id"), int.Parse(parsed.Option("depth") ?? "6", System.Globalization.CultureInfo.InvariantCulture)),
            "click" when p.Count >= 3 => Sforge.Ui.UiTool.Click(session, p[2]),
            "type" when p.Count >= 4 => Sforge.Ui.UiTool.Type(session, p[2], p[3]),
            "select" when p.Count >= 4 => Sforge.Ui.UiTool.Select(session, p[2], p[3]),
            "read" when p.Count >= 3 => Sforge.Ui.UiTool.Read(session, p[2]),
            "wait" when p.Count >= 3 && parsed.Option("match") is { } match => Sforge.Ui.UiTool.Wait(session, p[2], match, seconds),
            "screenshot" when p.Count >= 3 => Sforge.Ui.UiTool.Screenshot(session, Path.GetFullPath(p[2], cwd), parsed.Option("id")),
            "close" => Sforge.Ui.UiTool.Close(session),
            _ => null,
        };
        return outcome is null
            ? UsageError(stderr,
                "Usage: sforge ui launch <exe> [--args \"...\"] [--cwd <folder>] [--timeout 10] [--no-banner]\n" +
                "       sforge ui doctor | tree [--id <AutomationId>] [--depth 6] | close\n" +
                "       sforge ui click <id> | type <id> <text> | select <id> <item> | read <id>\n" +
                "       sforge ui wait <id> --match \"<regex>\" [--timeout 10] | screenshot <file.png> [--id <id>]\n" +
                "       Common: [--session <file>]")
            : Write(outcome, parsed, stdout, stderr);
    }

    private static Outcome LaunchUi(Arguments parsed, string session, string cwd, TimeSpan timeout)
    {
        Sforge.Ui.StandardHandles.KeepFromChildren();
        return Sforge.Ui.UiTool.Launch(session, Path.GetFullPath(parsed.Positional[2], cwd), parsed.Option("args"), parsed.Option("cwd"), timeout,
            parsed.Flag("no-banner") ? null : ShowBanner);

        Sforge.Ui.BannerStatus ShowBanner(int app) => SforgeExecutable is { } sforge
            ? Sforge.Ui.BannerProcess.Show(sforge, app, Sforge.Ui.BannerText.ForFolder(cwd))
            : Sforge.Ui.BannerStatus.Failed("only sforge.exe can show it.");
    }

    /// <summary><c>sforge serial list | expect | log | doctor</c> (T4-5).</summary>
    private static int RunSerial(Arguments parsed, TextWriter stdout, TextWriter stderr)
    {
        var action = parsed.Positional.ElementAtOrDefault(1);
        if (action == "list")
        {
            return Write(Sforge.Core.Serial.SerialTool.List(), parsed, stdout, stderr);
        }

        var port = parsed.Option("port");
        if (port is null || action is not ("expect" or "log" or "doctor"))
        {
            return UsageError(stderr,
                "Usage: sforge serial list\n" +
                "       sforge serial expect --port COM3 [--send \"<command>\"] --expect \"<regex>\" [--timeout 5] [--log <file>]\n" +
                "       sforge serial log --port COM3 --duration 30 [--log <file>]\n" +
                "       sforge serial doctor --port COM3 [--version X.Y.Z] [--command version]\n" +
                "       Common: [--baud 115200] [--newline crlf|lf|cr]");
        }

        var newline = parsed.Option("newline") switch { "lf" => "\n", "cr" => "\r", _ => "\r\n" };
        var options = new Sforge.Core.Serial.SerialOptions(
            port,
            int.Parse(parsed.Option("baud") ?? "115200", System.Globalization.CultureInfo.InvariantCulture),
            newline,
            TimeSpan.FromSeconds(double.Parse(parsed.Option("timeout") ?? "5", System.Globalization.CultureInfo.InvariantCulture)),
            parsed.Option("log"));
        using var link = Sforge.Core.Serial.SerialTool.Open(options);
        var outcome = action switch
        {
            "expect" when parsed.Option("expect") is { } pattern =>
                Sforge.Core.Serial.SerialTool.Expect(link, options, parsed.Option("send"), pattern),
            "expect" => Outcome.Error("expect needs --expect \"<regex>\"."),
            "log" => Sforge.Core.Serial.SerialTool.Record(link, options,
                TimeSpan.FromSeconds(double.Parse(parsed.Option("duration") ?? "10", System.Globalization.CultureInfo.InvariantCulture))),
            _ => Sforge.Core.Serial.SerialTool.Doctor(link, options, parsed.Option("command") ?? "version", parsed.Option("version")),
        };
        return Write(outcome, parsed, stdout, stderr);
    }

    /// <summary><c>sforge guard --command "..."</c>: classifies a command, for skills and tests.</summary>
    private static int RunGuard(Arguments parsed, string cwd, TextWriter stdout, TextWriter stderr)
    {
        var command = parsed.Option("command");
        if (command is null)
        {
            return UsageError(stderr, "Usage: sforge guard --command \"<command line>\" [--cwd <folder>]");
        }

        var findings = GuardRules.Classify(command, Path.GetFullPath(parsed.Option("cwd") ?? cwd, cwd), ClaudeHooks.ContextFor);
        var outcome = findings.Count == 0
            ? Outcome.Ok("allow: the command may run without asking.", new { decision = "allow", findings })
            : Outcome.NeedsConfirmation(
                "ask: " + string.Join(" ", findings.Select(f => $"[{f.Rule}] {f.Reason}")),
                new { decision = "ask", findings });
        return Write(outcome, parsed, stdout, stderr);
    }

    /// <summary><c>sforge lessons add | list | export</c> (T6).</summary>
    private static int RunLessons(Arguments parsed, string cwd, TextWriter stdout, TextWriter stderr)
    {
        var root = LessonStore.DefaultRoot();
        switch (parsed.Positional.ElementAtOrDefault(1))
        {
            case "add":
                return Write(LessonCommands.Add(cwd, root,
                    new LessonInput(parsed.Option("kind"), parsed.Option("scope"), parsed.Option("what"), parsed.Option("where"), parsed.Option("fix")),
                    DateTimeOffset.Now), parsed, stdout, stderr);
            case "list":
                return Write(LessonCommands.List(cwd, root, parsed.Option("task")), parsed, stdout, stderr);
            case "export" when parsed.Option("to") is { } folder:
                return Write(LessonCommands.Export(root, Path.GetFullPath(folder, cwd), parsed.Flag("dry-run"), DateTimeOffset.Now),
                    parsed, stdout, stderr);
            default:
                return UsageError(stderr,
                    LessonCommands.AddUsage + "\n" +
                    "       sforge lessons list [--task <id>]\n" +
                    "       sforge lessons export --to <folder> [--dry-run]");
        }
    }

    /// <summary>
    /// Hook entry points: <c>hook claude pre-tool-use | pre-edit | post-edit | session-start | state &lt;state&gt;</c>
    /// and <c>hook git commit-msg &lt;file&gt;</c>.
    /// </summary>
    private static int RunHook(Arguments parsed, TextReader stdin, TextWriter stdout, TextWriter stderr, string cwd)
    {
        var kind = parsed.Positional.ElementAtOrDefault(1);
        var name = parsed.Positional.ElementAtOrDefault(2);
        switch (kind, name)
        {
            case ("claude", "pre-tool-use"):
            {
                var output = ClaudeHooks.PreToolUse(stdin.ReadToEnd());
                if (output is not null)
                {
                    stdout.WriteLine(output);
                }

                return ExitCodes.Ok;
            }
            case ("claude", "pre-edit"):
            {
                var input = stdin.ReadToEnd();
                var output = RoleAccessCheck.PreEdit(input, Participants.Process) ?? LockCommands.PreEdit(input);
                if (output is not null)
                {
                    stdout.WriteLine(output);
                }

                return ExitCodes.Ok;
            }
            case ("claude", "post-edit"):
            {
                var output = Sforge.Core.Checks.AutomationIdCheck.AfterEdit(stdin.ReadToEnd());
                if (output is not null)
                {
                    stdout.WriteLine(output);
                }

                return ExitCodes.Ok;
            }
            case ("claude", "session-start"):
            {
                var input = stdin.ReadToEnd();
                using var process = Process.GetCurrentProcess();
                ClaudeHooks.RecordSessionStart(input, Participants.Process, process.StartTime);
                var output = SessionContext.Build(ClaudeHooks.CwdOf(input), SforgeExecutable);
                if (output is not null)
                {
                    stdout.WriteLine(output);
                }

                return ExitCodes.Ok;
            }
            case ("claude", "state"):
            {
                var input = stdin.ReadToEnd();
                if (SessionStates.TryParseState(parsed.Positional.ElementAtOrDefault(3), out var state))
                {
                    ClaudeHooks.RecordState(input, state, Participants.Process, DateTimeOffset.Now);
                }

                return ExitCodes.Ok;
            }
            case ("git", "commit-msg"):
            {
                var file = parsed.Positional.ElementAtOrDefault(3);
                if (file is null)
                {
                    return UsageError(stderr, "Usage: sforge hook git commit-msg <message file>");
                }

                var outcome = GitHooks.CommitMsg(cwd, file);
                if (outcome.ExitCode != ExitCodes.Ok)
                {
                    return outcome.ExitCode;
                }

                // Git layer of the test lock (P-04): staged changes to locked items need an unlock trailer.
                var messageFile = Path.GetFullPath(file, cwd);
                var locked = LockCommands.Check(cwd, LockCheckMode.Staged, null, messageFile);
                if (locked.ExitCode != ExitCodes.Ok)
                {
                    stderr.WriteLine("sforge: " + locked.Message);
                    return locked.ExitCode;
                }

                // An accepted unlock is a lesson: a locked test had to change (T6-5).
                if (File.Exists(messageFile))
                {
                    LessonCommands.RecordUnlocks(cwd, File.ReadAllText(messageFile), DateTimeOffset.Now);
                }

                return locked.ExitCode;
            }
            default:
                return UsageError(stderr, $"Unknown hook '{kind} {name}'.");
        }
    }

    private static int Write(Outcome outcome, Arguments parsed, TextWriter stdout, TextWriter stderr)
    {
        if (parsed.Flag("json"))
        {
            var payload = new { exitCode = outcome.ExitCode, message = outcome.Message, data = outcome.Data };
            stdout.WriteLine(JsonSerializer.Serialize(payload, JsonOptions));
        }
        else if (outcome.ExitCode is ExitCodes.Error or ExitCodes.Stale)
        {
            stderr.WriteLine(outcome.Message);
        }
        else
        {
            stdout.WriteLine(outcome.Message);
        }

        return outcome.ExitCode;
    }

    private static int UsageError(TextWriter stderr, string message)
    {
        stderr.WriteLine(message);
        stderr.WriteLine("Run 'sforge help' for the commands.");
        return ExitCodes.Usage;
    }

    /// <summary>
    /// This process's executable when it is sforge itself; null when the CLI runs inside another host
    /// (tests), so a foreign executable is never recorded for the git hooks.
    /// </summary>
    private static string? SforgeExecutable =>
        Environment.ProcessPath is { } path
        && string.Equals(Path.GetFileNameWithoutExtension(path), "sforge", StringComparison.OrdinalIgnoreCase)
            ? path
            : null;

    /// <summary>
    /// The lines of <see cref="Usage"/> that describe one command: each line whose first word is the command,
    /// with its continuation lines. Null when the usage has no such command.
    /// </summary>
    public static string? CommandHelp(string command)
    {
        var lines = Usage.Replace("\r\n", "\n").Split('\n');
        var help = new List<string>();
        var inCommand = false;
        foreach (var line in lines)
        {
            // A command line is indented by two spaces; a continuation line by more.
            var isCommandLine = line.StartsWith("  ", StringComparison.Ordinal) && line.Length > 2 && line[2] != ' ';
            if (isCommandLine)
            {
                var firstWord = line.Trim().Split(' ', 2)[0];
                inCommand = string.Equals(firstWord, command, StringComparison.Ordinal);
            }
            else if (!line.StartsWith("   ", StringComparison.Ordinal))
            {
                inCommand = false;
            }

            if (inCommand)
            {
                help.Add(line);
            }
        }

        return help.Count == 0 ? null : string.Join(Environment.NewLine, help);
    }

    public static string Version =>
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            .Split('+')[0] ?? "0.0.0";

    private const string Usage =
        """
        sforge - the software forge command line

        Commands:
          setup [--repo <folder>] [--replace-hooks-path]   Deploy sforge into a repository
          doctor [--repo <folder>]                         Check this machine and this repository before agents start
          start --type <type> --name <name> [--title <text>] [--version X.Y.Z] [--at <ref>] [--issue <number>]
                                                           Start a task: branch, worktree, req file
                                                           (--at: a study only, the branch or commit to start at;
                                                           --issue: link the tracker's issue, whose title is the default)
          list                                             List unfinished workshops
          abandon <id> [--reason "..."] [--yes]            Delete a task that will not be merged (archived with a reason)
          close <id> [--discard-uncommitted]               Archive a merged task (a study: one with no own commits
                                                           and a close summary in its report), then clean it up;
                                                           closes the issue that start --issue linked
                                                           (uncommitted files refuse it with exit 3 and are listed;
                                                           --discard-uncommitted deletes them, as a study always does)
          archive list | show <id>                         The archived tasks, newest closed first, or one with its req file
                                                           and verification results
          issue list [--assignee @me] [--label <label>]... [--search "<text>"] [--limit 100] ...
                                                           The open issues of the tracker that "platform" in .sforge.json
                                                           names, through gh or glab (run 'sforge issue' for every filter)
          issue show <number>                              One issue with its body and state
          issue create --title "<text>" [--body "<text>" | --body-file <file>]
                                                           Create an issue on the tracker
          state set <idle|running|waiting>                 Set the agent state of this session in this workshop
          phase set <phase>                                Set the phase in the req file of this workshop
          check spec                                       Run the spec gate on this workshop's req file
          check report                                     Check a study's Progress and .sforge/report.html before its report
          req show                                         This workshop's req file: Goal, Decisions, Design, Acceptance, Open, Progress
          check automation-id [--base <ref>] [--all]      WPF controls need an AutomationId (changed lines only)
          lint playbooks [--plugin <folder>]               Check the forge playbooks of the sforge plugin
          target                                           Check, run, and commit the target tests (starts the lock)
          lock check [--staged|--head] [--base <ref>] [--message-file <file>] | lock list
                                                           Compare locked tests with the target commit
          verify record <case> <result> [--evidence <path>] [--note "..."] [--by developer|verifier|session] [--commit <sha>]
                                                           Record a verification result for HEAD (--by: who verified; session by default;
                                                           --commit: the full sha that was inspected, refused when HEAD is another commit)
          verify carry <case> --from <full sha> --reason "..." [--by developer|verifier|session] [--commit <sha>]
                                                           Let the newest pass of an unaffected agent or manual case cover HEAD
                                                           (--from: the commit where it was verified; --by: who carries it over;
                                                           --commit: as above)
          verify list                                      Every acceptance case with its newest result and whether it covers HEAD
          lessons add --kind <slug> --scope <project|sforge> --what "..." [--where "..."] [--fix "..."]
                                                           Record a correction (kept on this machine only)
          lessons list [--task <id>]                       This repository's corrections by kind; repeated kinds marked
          lessons export --to <folder> [--dry-run]         Write the lessons about sforge itself, without project details
          review reply <comment id> "<text>" | -           Answer a sent comment of the app's spec review
                                                           (- reads the text from standard input)
          check pr                                         Check that the PR may open
          pr body                                          Draft the PR description into .sforge/pr-body.md
          pr submodules                                    List the changed submodules and their target branches
          ui launch | doctor | tree | click | type | select | read | wait | screenshot | close
                                                           Drive a WPF app by AutomationId (run 'sforge ui' for options)
          serial list | expect | log | doctor --port <COMn> ...
                                                           Talk to a device over a serial port (run 'sforge serial' for options)
          release plan [--pre alpha|beta|rc] | start --version X.Y.Z | tag alpha|beta|rc | package [--version X.Y.Z] | finish [--yes]
                                                           Plan the version, start the release branch, tag a pre-release, package, finish
                                                           (finish merges into main, tags, packages a clean checkout of the tag,
                                                           merges main back into develop, pushes all at once, and cleans up; the
                                                           zips stay in .sforge/packages/vX.Y.Z and are listed with their SHA256.
                                                           When it stops before the push, fix the cause and run it again.
                                                           package on the release branch is an optional trial, not to be published)
                                                           "preReleases": false in .sforge.json refuses alpha, beta, rc,
                                                           and pre-release versions
          version check [--scripts <folder>] [--package-scripts <folder>]
                                                           Toolchains, version source, copied generator and package scripts
          guard --command "<command>" [--cwd <folder>]     Check whether a command needs confirmation
          thread open --topic "<topic>" [--slug <name>] [--with <role,...>] [--yes] | invite <thread> <role> [--yes]
                 | post <thread> --to <participant,...|all> [--kind <kind>] [--reply-to <id>] [--refs <a,b>] --body "..."
                 | read <thread> [--new] | close <thread> --outcome "..." | list
                                                           The workshop's meeting room (run 'sforge thread' for options)
          role list                                        The roles: built-in ones merged with roles.definitions
          meet run <thread> [--backend background|headless] [--turn-timeout 30] [--max-cost <USD>] [--plugin-dir <folder>]
                                                           Wake the roles a thread's messages name until a stop point
          progress init | show | set <step id> <done|doing|todo|na> [--note "..."] | add "<text>" [--after <step id>]
                                                           The playbook checklist in this workshop's Progress
          hook claude pre-tool-use | claude pre-edit | claude post-edit | claude session-start | claude state <state>
               | git commit-msg <file>                     Hook entry points
          --version                                        Print the version

        Add --json to get machine-readable output.
        Types: feat, fix, refactor, perf, docs, hotfix, chore, study.
        Exit codes: 0 ok, 1 error, 3 needs the developer's confirmation, 64 usage error.
        """;
}
