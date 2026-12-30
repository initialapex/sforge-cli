# sforge-cli

Source of `sforge.exe`, the command line of the [sforge](../sforge) Claude Code plugin.
The skills, hooks, and git hooks of sforge call it for every step that must run the same way each time.

## Build and test

```powershell
dotnet test Sforge.slnx
```

The version comes from the git tags: `tools/GitVersion.targets`, imported by each project in `src/`, runs
`tools/Update-GitVersion.ps1` before the compiler. A build of the tag `v1.2.0` is `1.2.0`, a later commit
`1.2.0-3-g1a2b3c4`, and a clone without tags `0.1.0-unknown`. Do not set `<Version>` in a project file; a
new project in `src/` needs the same import. The build machine needs git and Windows PowerShell.

## Publish into the plugin

```powershell
.\scripts\Publish-ToPlugin.ps1 -PluginRoot ..\sforge
```

This builds a self-contained `sforge.exe` for Windows x64 (.NET 10) and copies it to `<plugin>\tools\`.
For a release, run it on the tagged commit: the executable reports the tag's version, which the plugin's
`tools/sforge-cli.json` pins.

## Commands

Run `sforge help`; `sforge <command> --help` (or `-h`, or `sforge help <command>`) shows one command and never
runs it. Add `--json` for machine-readable output.
Exit codes: `0` ok, `1` error, `3` needs the developer's confirmation, `64` usage error.

### Session states in `sforge list --json`

Each entry of `data.workshops` merges its sessions into one `state` (`waiting` if any session waits, else
`running` if any runs, else `idle`) and `stateUpdatedAt`, the newest time of all sessions, which can come from
another session than the state. `sessions` gives each session on its own, newest first:

```json
"state": "waiting",
"stateUpdatedAt": "2026-12-14T13:30:00+08:00",
"sessions": [
  { "id": "0b6f2c1e-5d1a-4c7e-9f33-2a8d1e4b7c90", "role": "lead", "state": "idle", "updatedAt": "2026-12-14T13:30:00+08:00" },
  { "id": "7e91d4a3-88b2-4f06-a1c5-6d3f0e2b9a14", "role": "ui-ux", "state": "waiting", "updatedAt": "2026-12-14T13:25:00+08:00" }
]
```

`id` is the Claude Code session id, so a reader can leave out the sessions it started itself. A workshop without
sessions has an empty array; an older CLI has no `sessions` field.

The hooks write the states and their times to files, but no hook runs when a turn is interrupted or claude is killed.
So when a file says `running` or `waiting`, `sforge list` asks `claude agents --json` once and shows what claude says
about that session id; the times stay those of the hooks. A session that claude does not list is `idle` when
`CLAUDE_CONFIG_DIR` (default `~/.claude`) holds its transcript; otherwise it may belong to another config folder. Then,
and when claude gives no usable answer within 3 seconds, the state in the file is shown.

### Carrying a result over: `sforge verify carry`

A result covers only the commit it names, so a new commit outdates it. `sforge verify carry <case> --from <full sha>
--reason "..."` lets the newest pass of an `agent` or `manual` case cover HEAD without a new check. The CLI does not
analyze the diff: whoever carries the case has checked that the changes from `--from` to HEAD do not affect it, and
says why in the reason. When that is unclear, verify the case again.

It exits `1` and writes nothing when the case is `auto` (or has no level), the newest result is not `PASS` or
`PASS+NOTES` or already covers HEAD, a `manual` case was not passed by the developer, or `--from` is not the commit of
the real check or not an ancestor of HEAD. `--from` stays the commit of the real check when the result was carried
before: after a carry from A to B, the carry to C takes `--from A`, and its reason covers all changes from A to C.

Each result in `.sforge/verify.json`, and `latest` in `sforge verify list --json`, has the field `carried`: null for a
check at `commit`, else where the result comes from:

```json
"result": "PASS",
"commit": "<full sha of HEAD at the carry>",
"by": "developer",
"carried": {
  "verifiedCommit": "<full sha of the real check>",
  "verifiedAt": "2026-12-06T09:30:00+08:00",
  "by": "verifier",
  "reason": "The diff only touches the export"
}
```

`commit` is the commit that the result covers and `recordedAt` the time of the carry; `result`, `by`, `evidence`, and
`note` are those of the real check, and `carried.by` is who carried it over. Files of an older CLI have no `carried`
field. `sforge verify list`, `sforge check pr` (also in `data.carried`), and `sforge pr body` name each carried case
with its verified commit and reason.

### Submodules in `sforge check pr` and `sforge pr submodules`

A root PR may open only when every submodule pointer the task changed (between the merge base with the base branch
and HEAD) points at a commit on that submodule's target branch; `sforge check pr` lists one problem per submodule
that does not. Only direct submodules are checked, not nested ones.

The target branch is `baseBranch` of the submodule's `.sforge.json` at the pointed commit (`develop` when the file
leaves it out, as in any sforge repository); without that file, the default branch of the submodule's remote
(`<remote>/HEAD`), then `main`, then `master`. The check fetches the target branch first, so a merge on the server
counts, and fetches the remote when the checkout lacks the pointed commit; a commit the remote lacks too is reported
with the instruction to push it, and a failed fetch as a failed fetch. A fetch gives up after 60 seconds; then, as offline, what is already fetched decides.
A submodule on GitHub under a GitLab root, or the other way round, is reported as not supported.

`sforge pr submodules --json` lists the changed submodules in `data.submodules`, each with `path`, `commit`, `url`,
`platform`, `target`, `targetSource` (`.sforge.json`, `remote default`, or `fallback`), `onTarget`, and `problem`
(null when none). The forge pr phase reads it to open the submodule PRs and to point the root at the merged commits.

### Finishing a release: `sforge release finish`

Without `--yes` it lists the steps and changes nothing. With `--yes` it finishes a release or a hotfix in this order:

1. Merge the branch into `main` (`--no-ff`).
2. Tag `vX.Y.Z` on `main`.
3. Package a clean checkout of the tag, submodules included, with `packageCommand` or the tracked
   `New-ReleasePackage.ps1`. A project with neither has no package, and the other steps run as usual.
4. Merge `main` into `develop` (`--no-ff`), so a version read from the tags is right on `develop` too.
5. Push `main`, `develop`, and the tag at once (`--atomic`): all of them or none.
6. Remove the workshop and its branch.

The zips stay in `.sforge/packages/vX.Y.Z/` of the main checkout; the output, and `data.packages` with `--json`, list
each with its path and SHA256. `sforge release package` on the release branch is an optional trial: its zips are made
before the tag exists, so do not publish them.

When a step before the push fails, nothing is pushed and the workshop stays. Fix the cause, commit a fix of the release
itself on its branch, and run `sforge release finish` again. It keeps the merges already done and a tag that contains
the newest commit of the branch; otherwise it moves the local tag to the new merge. A pushed tag is never moved: when
the move is needed but the remote has the tag or cannot be asked, finish refuses before any merge. After a rejected push, merge the newer
remote commits into the local branch and run it again.

### Final versions only: `"preReleases": false`

A repository whose `.sforge.json` sets `"preReleases": false` releases only final versions `X.Y.Z`. Then
`sforge release tag alpha|beta|rc`, `release plan --pre ...`, `release start --version X.Y.Z-<suffix>`, and
`release package` with a pre-release version exit `1`, name the setting, and tag or package nothing; release with
`sforge release start --version X.Y.Z` instead. `release plan` without `--pre` still recommends the next version.
Without the key, pre-releases work as before. The sforge plugin sets it: a pre-release tag leaves
`.claude-plugin/plugin.json` unchanged, so Claude Code would keep the installed plugin at the old version.

### The test banner of `sforge ui launch`

From a successful `sforge ui launch <exe>` until the app ends, by `sforge ui close` or a crash, a translucent red frame
and a text on the primary monitor ask not to use the mouse or keyboard. Clicks go through it, and it is not in
screenshots, which needs Windows 10 version 2004 or later. The text is Chinese when `"developerLanguage"` names
Chinese, else English. `--no-banner` launches without it, for example to try the app by hand.

`data.banner` of `launch --json` has `state` (`shown`, `off` with `--no-banner`, or `failed`), `processId`, and `error`
(null when they do not apply). A banner that fails does not fail the launch: the message carries a warning.

The app and the banner do not inherit the standard input and output of `launch`, so a caller that captures the output
gets it at once, and the app's own console output is not in it.

### The developer's language: `"developerLanguage"`

A repository whose `.sforge.json` sets `"developerLanguage"`, for example `"zh-TW"`, gets one more core rule from the
SessionStart hook (`sforge hook claude session-start`), on every start, resume, clear, and compaction: replies, questions
(AskUserQuestion questions and options included), reports, and the prose of Goal, Decisions, and Acceptance in the req
file are in that language; ids, field names, AutomationIds, and code names stay English; code, comments, commits, PRs,
and the feature map follow the repository's rules. The value goes into the rule as written, so any name works; a BCP 47
tag such as `zh-TW` or `ja` is the shortest. Without the key, or with a blank value, there is no rule. A `.sforge.json`
that cannot be read keeps the core rules and adds a line with the error instead (and leaves out the unfinished
workshops of the main checkout). `sforge setup` does not write the key. `languages` is a different setting: the
programming languages of the repository.
