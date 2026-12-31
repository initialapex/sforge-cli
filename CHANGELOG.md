# Changelog

## v0.9.0 (2026-12-31)

### Features

- `meet`: add four review roles for the spec phase, and collect the answer of every asked role in one `meet run` (#44)
- `verify carry`: carry an unaffected agent or manual result over to a later commit (#43)

### Fixes

- `doctor`: check the folder that Claude Code runs the plugin from (#42)
- `release finish`: package a clean checkout of the tag, merge main back into develop so that develop contains the tag, and push all at once; the zips and their SHA256 are listed after the finish, no longer in the confirmation (#45)

## v0.8.0 (2026-12-29)

### Features

- `ui launch`: show a test banner while sforge ui drives an app, unless `--no-banner` turns it off (#41)

## v0.7.0 (2026-12-29)

### Features

- `verify record --commit`: refuse a result when HEAD is not the inspected commit (#37)

### Fixes

- refuse to close a workshop with uncommitted files, unless `--discard-uncommitted` says to delete them (#38)
- keep a working session running when it compacts (#39)
- keep the lead's role when a subagent compacts (#40)

## v0.6.1 (2026-12-20)

### Fixes

- judge a push by the repository it acts on (#36)

## v0.6.0 (2026-12-19)

### Features

- list, show and create tracker issues, and start a task from one (#35)

### Fixes

- run the hook end-to-end test under dotnet test -c Release (#32)

## v0.5.0 (2026-12-18)

### Features

- keep only the first sentence of each playbook step (#27)
- inject a developer-language rule from .sforge.json (#29)
- add sforge review reply (#30)

### Fixes

- keep hand-filled sections and list only first-parent commits (#28)
- walk only the task branch's first-parent line (#31)

## v0.4.0 (2026-12-18)

### Features

- archive list and show commands for archived tasks (#26)

## v0.3.0 (2026-12-17)

### Features

- sforge doctor: the setup check for the app and the terminal (#16)
- req show, verify list, and the source field for the app (#15)
- show the state of each session of a workshop (#17)
- block the root PR until changed submodule pointers are on their target branch (#19)
- fetch a missing submodule commit and give up on a hanging fetch (#20)
- refuse pre-releases when .sforge.json sets preReleases false (#21)
- support the workspace type study (#23)

### Fixes

- show the real state of each session (#18)
- finish a partial close on a re-run (#24)
- finish a partial abandon on a re-run (#25)

### Other changes

- reject duplicate keys in .sforge.json (#22)

## v0.2.0 (2026-12-09)

### Features

- Meeting room: `sforge thread` (open, invite, post, read, close, list), `sforge role list`, and `sforge meet run`, which wakes one role session at a time until the lead, the developer, a decision request, a limit, or a failed turn stops it (#9)
- Archive a task with its req file and meeting records at close, at abandon with `--reason`, and at release finish, in `.sforge/archive/` of the main checkout or under `archiveRoot` (#14)

### Fixes

- Start role sessions without the lead's Claude Code session variables (#10)
- Keep the lessons store under `%USERPROFILE%\.sforge` so the desktop app and a terminal share it (#11)
- Give roles the absolute sforge command, and fail a turn that never read its messages (#12)
- `release plan` and `release start` find the last release tagged on the main branch (#13)
- `close`, `abandon`, and `release finish` stop the task's background role sessions before removing its worktree, which Windows refused while a role session ran in it; a folder that still cannot be removed keeps the branch and names the commands that finish the cleanup
- `meet run --max-cost` runs the roles headless, because background sessions report no cost and the limit never held; an unknown cost stays empty in the meeting record

## v0.1.0 (2026-12-08)

### Features

- sforge CLI core (M0-M5)
- detect self-hosted GitLab from glab logins
- commit the shared files in a chore/sforge-setup workshop
- require an AutomationId on operable WPF controls
- send, expect, record, and check the firmware version
- drive WPF apps by AutomationId with FlaUI
- start, pre-release tags, and the class A finish
- version check, ss-build pre-release tags, setup proposal (#2)
- record corrections and export the lessons about sforge (#4)
- package checks and the release package command (#6)

### Fixes

- verify recorder, help text, version check, and test scope of the lock (#5)
- help never runs a command; one lesson per agreed unlock (#7)
- PR titles in the changelog, the worktree's settings, no template as package script (#8)

### Other changes

- initialize repository
- set up sforge (#1)
- take the CLI version from git tags (#3)
