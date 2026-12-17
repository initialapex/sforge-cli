# AGENTS.md

## Rules

| Rule | Enforced by | Evidence |
|------|-------------|----------|
| A key appears once in `.sforge.json`; a duplicate is an error that names the file and the key, never "the last one wins" | `AllowDuplicateProperties = false` in `SforgeConfig.Parse`; tests `config.duplicate-key` and `config.duplicate-key-file` (`SforgeConfigTests`) | 51d5b18: fails on the `.sforge.json` that `ReleaseNoPreTests.Settings` wrote before 710541d |
