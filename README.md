# sforge-cli

Source of `sforge.exe`, the command line of the [sforge](../sforge) Claude Code plugin.
The skills, hooks, and git hooks of sforge call it for every step that must run the same way each time.

## Build and test

```powershell
dotnet test Sforge.slnx
```

## Publish into the plugin

```powershell
.\scripts\Publish-ToPlugin.ps1 -PluginRoot ..\sforge
```

This builds a self-contained `sforge.exe` for Windows x64 (.NET 10) and copies it to `<plugin>\tools\`.

## Commands

Run `sforge help`. Add `--json` for machine-readable output.
Exit codes: `0` ok, `1` error, `3` needs the developer's confirmation, `64` usage error.
