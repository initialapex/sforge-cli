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
