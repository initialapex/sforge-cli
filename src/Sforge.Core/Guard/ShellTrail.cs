namespace Sforge.Core.Guard;

/// <summary>
/// Follows a command line from folder to folder. Whether a command before <c>&amp;&amp;</c> succeeds or a branch runs
/// cannot be read from the text, so a command can have more than one possible folder.
/// </summary>
public sealed class ShellTrail(ShellFolder start)
{
    /// <summary>An open group or block: what its and-or list kept, and the folders that are possible after it.</summary>
    private sealed record Frame(bool IsGroup, IReadOnlyList<ShellFolder> KeptPassed, IReadOnlyList<ShellFolder> KeptFailed)
    {
        public required IReadOnlyList<ShellFolder> After { get; set; }
    }

    private readonly Stack<Frame> _open = new();

    /// <summary>Where the current step runs; empty when it runs only after a <c>cd</c> to an existing folder fails.</summary>
    private IReadOnlyList<ShellFolder> _here = [start];

    /// <summary>The folders after the and-or list so far, when it succeeded and when it failed.</summary>
    private IReadOnlyList<ShellFolder> _passed = [start];
    private IReadOnlyList<ShellFolder> _failed = [];

    /// <summary>The part of those folders in which the list skips the current step.</summary>
    private IReadOnlyList<ShellFolder> _keptPassed = [];
    private IReadOnlyList<ShellFolder> _keptFailed = [];

    private IReadOnlyList<ShellFolder> _lastKnown = [start];
    private StepJoin _join = StepJoin.Sequence;

    /// <summary>Takes the next step of the line; returns the folders it may run in, never none.</summary>
    public IReadOnlyList<ShellFolder> Follow(CommandStep step)
    {
        var piped = _join == StepJoin.Pipe || step.Join == StepJoin.Pipe;
        Enter(_join);
        _join = step.Join;
        if (_here.Count > 0)
        {
            _lastKnown = _here;
        }

        var folders = _lastKnown;
        switch (step.Kind)
        {
            case StepKind.GroupStart or StepKind.BlockStart:
                _open.Push(new Frame(step.Kind == StepKind.GroupStart, _keptPassed, _keptFailed) { After = _here });
                (_passed, _failed) = (_here, []);
                break;
            case StepKind.GroupEnd:
                // A brace in a group that never closed, such as one in a pattern, ends with the group.
                while (_open.TryPop(out var frame))
                {
                    if (frame.IsGroup)
                    {
                        Close(frame);
                        break;
                    }
                }

                break;
            case StepKind.BlockEnd when _open.TryPeek(out var top) && !top.IsGroup:
                Close(_open.Pop());
                break;
            case StepKind.Command when step.Words.Count > 0:
                Run(CommandLine.ProgramName(step.Words[0]), step.Words.Skip(1).ToList(), piped);
                break;
            default:
                Finish(_here, _here);
                break;
        }

        return folders;
    }

    private void Enter(StepJoin join)
    {
        switch (join)
        {
            case StepJoin.Sequence:
                (_here, _keptPassed, _keptFailed) = (Both(_passed, _failed), [], []);
                break;
            case StepJoin.And:
                (_here, _keptPassed, _keptFailed) = (_passed, [], _failed);
                break;
            case StepJoin.Or:
                (_here, _keptPassed, _keptFailed) = (_failed, _passed, []);
                break;
        }
    }

    private void Run(string program, IReadOnlyList<string> args, bool piped)
    {
        Func<ShellFolder, ShellFolder>? move = program switch
        {
            "cd" or "chdir" or "set-location" or "sl" => f => f.ChangeTo(args),
            "pushd" or "push-location" => f => f.ChangeTo(args) with { Pushed = f },
            "popd" or "pop-location" => f => f.Pushed ?? ShellFolder.Unknown,
            _ => null,
        };
        if (move is null)
        {
            Finish(_here, _here);
            return;
        }

        IReadOnlyList<ShellFolder> moved = [.. _here.Select(move).Distinct()];
        if (piped && program is not ("set-location" or "sl" or "push-location" or "pop-location"))
        {
            // bash runs each part of a pipeline in a shell of its own, PowerShell does not, and both know this name.
            moved = Both(_here, moved);
            Finish(moved, moved);
            return;
        }

        // A folder that exists is entered, so only a cd that stayed where it was can have failed.
        Finish(moved, [.. moved.Intersect(_here)]);
    }

    private void Close(Frame frame)
    {
        (_keptPassed, _keptFailed) = (frame.KeptPassed, frame.KeptFailed);
        Finish(frame.After, frame.After);
    }

    private void Finish(IReadOnlyList<ShellFolder> passed, IReadOnlyList<ShellFolder> failed)
    {
        (_passed, _failed, _here) = (Both(_keptPassed, passed), Both(_keptFailed, failed), Both(passed, failed));
        if (_open.TryPeek(out var frame) && !frame.IsGroup)
        {
            frame.After = Both(frame.After, _here);
        }
    }

    private static IReadOnlyList<ShellFolder> Both(IReadOnlyList<ShellFolder> one, IReadOnlyList<ShellFolder> other) =>
        [.. one.Union(other)];
}