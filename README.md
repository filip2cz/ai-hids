# This is build in one prompt with AI. I believe it is unnecessarily complicated and I should use something easier, preferably one ps1 script.

# AI-HIDS

Read-only Windows 11 Host Intrusion Detection snapshot collector, integrity verifier, and local Codex CLI triage runner based on [DESIGN.md](DESIGN.md).

> **Scope:** Read-only monitoring and alerting. AI-HIDS never deletes files, terminates processes, stops services, or modifies registry persistence entries automatically. Analysis findings from OpenAI via `codex exec` are triage hypotheses for human verification, not automated verdicts.

## Architecture

- `src/AiHids.Core`: Configuration schema & validation, redaction rules (`Redactor`), canonical `case.md` + `manifest.json` serialization/validation, SHA-256 integrity checks, retention management, historical snapshot diff (`SnapshotDiffEngine`), safe local Markdown renderer (`ReportRenderer`), and `.md`/`.zip` exporter (`ReportExporter`).
- `src/AiHids.Collectors`: Read-only Windows 11 collectors (`Win32_Process`, `Win32_Service`, Task Scheduler COM API + XML parser, strict allowlist Registry API across 64-bit/32-bit views) and local SHA-256 + Authenticode (embedded & catalog) metadata verifier.
- `src/AiHids.Analysis`: Bundled Codex CLI (`vendor/codex`) SHA-256 verifier, CLI security flag verifier (`--sandbox read-only`, `--output-schema`, `--output-last-message`, `--skip-git-repo-check`), bounded multi-part payload splitter with audit copy (`payload-sent.txt`), `codex exec` runner, strict JSON schema validator + single repair attempt, and pending queue manager.
- `src/AiHids.Install`: Directory ACL manager (`SYSTEM`/Admins full, configured Codex user read-only on cases), Windows Task Scheduler COM installer/uninstaller (`\AI-HIDS\Collect`, `\AI-HIDS\Analyze`), health store, and installer/uninstaller orchestration.
- `src/AiHids.Cli` (`ai-hids.exe`): Headless CLI for `collect`, `analyze`, `analyze-pending`, `status`, `diff`, `export`, `consent`, `configure`, `install`, `uninstall`, and `verify-integrity`.
- `src/AiHids.Tray` (`ai-hids-tray.exe`): Windows system tray app, case/report dashboard, diff viewer, and Stage 3 OpenAI Upload Consent & Redaction Audit UI.
- `scripts/bundle-codex.ps1` & `scripts/build-release.ps1`: Builds self-contained `win-x64` binaries and bundles pinned Codex CLI (`0.177.4`) with `vendor-manifest.json` SHA-256 verification.

## Build & Self-Contained Release

Requires `.NET SDK` (`net11.0-windows`) on the build machine. End users on Windows 11 do not need `.NET` or `Codex CLI` pre-installed when using the published release bundle.

```powershell
# Run tests and publish self-contained win-x64 bundle + bundled Codex CLI into dist\AI-HIDS\
.\scripts\build-release.ps1
```

## Installation (Administrator)

```powershell
# From dist\AI-HIDS\
.\install-ai-hids.ps1
```

Or manually via `ai-hids.exe`:

```powershell
.\ai-hids.exe install --source-dir . --app-dir "$env:ProgramFiles\AI-HIDS" --data-dir "$env:ProgramData\AI-HIDS" --user "$env:USERDOMAIN\$env:USERNAME" --collector-account LocalService
```

To use `SYSTEM` for collection (explicit opt-in only): pass `--collector-account System`.

## CLI Commands & Exit Codes

- `ai-hids collect [--analyze-if-consented] [--json]`
- `ai-hids analyze <case-dir-or-id> [--compare-previous] [--dry-run] [--json]`
- `ai-hids analyze-pending [--max <n>] [--json]`
- `ai-hids status [--json]`
- `ai-hids diff <older-case> <newer-case> [--output <file>] [--json]`
- `ai-hids export <case-id-or-dir> --out <file.md|file.zip> [--include-case]`
- `ai-hids consent [--show-fields] [--grant-consent] [--revoke]`
- `ai-hids configure [--interval-minutes <n>] [--collect-command-line <bool>] ...`
- `ai-hids verify-integrity [<case-dir-or-id>]`
- `ai-hids uninstall [--purge-data]`

Exit codes: `0` success; `10` partial collection; `20` collection failed; `30` analysis/Codex CLI/API failed; `40` invalid configuration; `50` integrity check failed.
