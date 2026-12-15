# AGENTS.md — AI-HIDS Technical Reference for Coding Agents

This file documents the **AI-HIDS** repository architecture, invariants, security boundaries, build/test commands, and module-by-module code map so AI agents can navigate and modify the codebase accurately.

Original product & security specification: `DESIGN.md` (Czech).

---

## 1. Purpose & Hard Invariants (Never Violate)

AI-HIDS is a **read-only** Windows 11 Host Intrusion Detection snapshot collector and AI triage runner.

1. **Read-only host monitoring only:** Collectors must NEVER terminate processes, stop/alter services, delete files outside retention/staging scopes, or modify registry keys, scheduled tasks, or system state.
2. **Never collect forbidden telemetry:** Never collect process environment variables, process memory, open handles, network connections, raw file contents, `SAM`/`SECURITY`/`Lsa` registry hives, cryptographic private keys, or scheduled task passwords.
3. **Never silently mask partial or failed collection:** Unreadable values must remain `null` (never fabricated defaults). Partial/failed records or sections must set `collection_status` to `"partial"` or `"failed"` and list reasons in `errors`.
4. **No direct OpenAI HTTP calls or backend server:** AI analysis MUST go exclusively through the app-local bundled Codex CLI (`vendor/codex/bin/codex.exe exec`). AI-HIDS never runs a listening server and never reads, copies, logs, or stores user OpenAI credentials (`%USERPROFILE%\.codex`).
5. **Strict consent & sandbox gates:**
   - Never run automated analysis when `analysis.upload_consent` is `false`.
   - Never allow any sandbox mode other than `"read-only"` (`ConfigValidator` and `CodexRunner` enforce this).
   - Always verify `codex.exe exec --help` advertises `--sandbox`, `read-only`, `--output-schema`, `--output-last-message`, and `--skip-git-repo-check` before executing `codex exec`. If missing, refuse to run rather than weakening permissions.
6. **Untrusted input & XSS-safe output:** Host strings (process names, command lines, service descriptions, task XML, registry values) are untrusted observational data. `ReportRenderer.SanitizeUntrustedProse` must neutralize HTML tags and clickable Markdown links/images when generating `analysis.md` from validated JSON.
7. **Operational logs must stay secret-free:** `OperationalLogger` must never record raw command lines, tokens, or full registry values.

---

## 2. Environment, Toolchain & Build Commands

- **Target platform:** Windows 11 (`net11.0-windows`, x64).
- **SDK:** `.NET 11 SDK` (`11.0.101`, installed via `scoop install dotnet-sdk`).
  - If `dotnet` is not on the current shell's `PATH`, prepend `C:\Users\admin\scoop\apps\dotnet-sdk\current`.
- **Solution file:** `AI-HIDS.slnx` (XML solution format) + shared MSBuild settings in `Directory.Build.props`.
- **Shell compatibility note:** Scripts in `scripts/` MUST remain compatible with **Windows PowerShell 5.1** (do not use `.NET Core`-only APIs like `[System.IO.Path]::GetRelativePath` or `&&` / `||` in PS 5.1 scripts).
- **Bundled runtime dependency:** `codex-cli` pinned to `0.177.4` (`x86_64-pc-windows-msvc` native Windows distribution; no Node.js/npm required).

### Common Commands

```powershell
# Build entire solution
dotnet build AI-HIDS.slnx -c Debug

# Run all xUnit unit & integration tests (includes live Windows collector smoke tests)
dotnet test AI-HIDS.slnx -c Release

# Build self-contained win-x64 bundle + bundle pinned Codex CLI into dist\AI-HIDS\
powershell -ExecutionPolicy Bypass -File .\scripts\build-release.ps1

# Stage Codex CLI only into vendor\codex\
powershell -ExecutionPolicy Bypass -File .\scripts\bundle-codex.ps1
```

**Gitignore note:** `bin/`, `obj/`, `dist/`, `vendor/`, `*.log`, and `*.zip` are excluded in `.gitignore`. Never commit bundled `vendor/codex/` binaries (~490 MB).

---

## 3. Solution Layout & Dependency Graph

```text
AI-HIDS.slnx
├── Directory.Build.props              # TargetFramework=net11.0-windows, Nullable=enable, Version=1.0.0
├── src/
│   ├── AiHids.Core                    # Zero external NuGet dependencies; models, config, redaction, snapshot IO, diff, reports
│   ├── AiHids.Collectors              # Depends on: AiHids.Core + System.Management (10.0.0)
│   ├── AiHids.Analysis                # Depends on: AiHids.Core
│   ├── AiHids.Install                 # Depends on: AiHids.Core, AiHids.Analysis
│   ├── AiHids.Cli   (ai-hids.exe)     # Depends on: Core, Collectors, Analysis, Install
│   └── AiHids.Tray  (ai-hids-tray.exe)# WinForms; depends on: Core, Collectors, Analysis, Install
├── tests/
│   └── AiHids.Tests                   # xUnit (2.9.3); depends on Core, Collectors, Analysis, Install, Cli
└── scripts/
    ├── bundle-codex.ps1               # Copies pinned Codex CLI 0.177.4 and writes vendor-manifest.json SHA-256 map
    └── build-release.ps1              # Runs tests, publishes self-contained win-x64 CLI + Tray, runs bundle-codex.ps1
```

---

## 4. Runtime Paths & Security / ACL Separation

Default paths resolved by `AiHidsPaths.Resolve` (`src/AiHids.Core/Constants.cs`), overridable via CLI flags (`--app-dir`, `--data-dir`, `--analysis-dir`) or environment variables (`AI_HIDS_APP_DIR`, `AI_HIDS_DATA_DIR`, `AI_HIDS_ANALYSIS_DIR`):

1. **Application root (`AppDir`):** `%ProgramFiles%\AI-HIDS\` (or `AppContext.BaseDirectory` if `vendor\codex` exists alongside the running binary).
   - Contains `ai-hids.exe`, `ai-hids-tray.exe`, .NET self-contained runtime files, and `vendor\codex\`.
   - `vendor\codex\vendor-manifest.json` stores pinned `codex_version` (`"0.177.4"`) and SHA-256 hashes of all bundled Codex files.
2. **Immutable collector data (`DataDir`):** `%ProgramData%\AI-HIDS\`
   - `config\config.json` — ACL-protected config (`SYSTEM` + `Administrators` FullControl; collector & Codex user ReadOnly).
   - `cases\<yyyy-MM-ddTHH-mm-ssZ>_<16hex>\` — contains `case.md` and `manifest.json`. Created by collector; **Codex user has ReadAndExecute only** (`AclManager`).
   - `state\host-identity.json` — locally generated pseudonym `host_id` (`hids-<32hex>`).
   - `state\health.json` — latest collection status/metrics (`HealthStore`).
   - `logs\ai-hids-YYYYMMDD.log` — operational metadata logs only.
3. **User analysis output (`AnalysisDir`):** `%LOCALAPPDATA%\AI-HIDS\analysis\<case_id>\`
   - Writable by the configured interactive Windows user running `CodexRunner` (`AclManager` grants FullControl to `codexUserAccount`, `SYSTEM`, `Administrators`):
     - `payload-sent.txt` (or `payload-sent-part-X-of-Y.txt`) & `payload-audit.json` — exact redacted payload(s) transmitted to Codex CLI.
     - `analysis.json` — schema-validated JSON output from `codex exec`.
     - `analysis.md` — locally rendered sanitized Markdown from `analysis.json`.
     - `analysis-status.json` — queue/run state (`analysis_pending`, `completed`, `analysis_failed`, `skipped_no_consent`).
     - `diff.json` / `diff.md` — optional diff against the previous case when `compare_previous` is enabled.

---

## 5. Detailed Module & File Guide

### 5.1 `src/AiHids.Core`
- **`Constants.cs`**
  - `AiHidsConstants`: schema versions (`CaseSchemaVersion = 1`, `ConfigSchemaVersion = 1`, `AnalysisSchemaVersion = 1`, `ManifestSchemaVersion = 1`, `RedactionRulesVersion = 1`, `RegistryAllowlistVersion = 1`), `BundledCodexVersion = "0.177.4"`, Task Scheduler paths (`\AI-HIDS\Collect`, `\AI-HIDS\Analyze`), shared `JsonSerializerOptions`.
  - `ExitCodes`: `Success = 0`, `PartialCollection = 10`, `CollectionFailed = 20`, `AnalysisFailed = 30`, `InvalidConfig = 40`, `IntegrityFailed = 50`.
  - `AiHidsPaths`: path resolution and directory helpers.
- **`Config/AiHidsConfig.cs`, `ConfigValidator.cs`, `ConfigStore.cs`**
  - Validates numeric ranges (`interval_minutes` 15–1440, `max_hash_file_mb` 1–2048, `per_file_hash_timeout_ms` 100–30000, `max_collection_minutes` 1–60, `max_records_per_section` 50–50000, `max_case_mb` 1–500, `retention_days` 1–365, `analysis.timeout_seconds` 30–1800, `analysis.max_payload_kb` 64–4096, `analysis.interval_minutes` 1–1440).
  - Enforces `analysis.client == "codex-cli"`, `analysis.sandbox == "read-only"`, and rejects `analysis.enabled == true` when `analysis.upload_consent == false`.
  - Validates `extra_registry_allowlist` rules against `BlockedRegistryPrefixes` (`SAM`, `SECURITY`, `Lsa`, `Cryptography`, `SystemCertificates`, `Policies`, etc.) and `..` traversal.
  - `ConfigStore.Save` writes atomically via temp file + `File.Move(..., overwrite: true)`.
- **`Models/CaseModels.cs` & `Models/AnalysisModels.cs`**
  - Exact JSON DTOs (`snake_case` via `[JsonPropertyName]`): `ProcessRecord`, `ServiceRecord`, `ScheduledTaskRecord` (`TaskTriggerRecord`, `TaskActionRecord`), `RegistryPersistenceRecord`, `CollectionMetadata`, `CaseDocument`, `ManifestDocument`, `AnalysisReport`, `AnalysisFinding`, `EvidenceItem`, `AnalysisStatusRecord`, `CollectorHealthRecord`.
  - `CollectionStatuses.Combine` aggregates section statuses into `"complete"`, `"partial"`, or `"failed"`.
- **`Security/Redactor.cs`**
  - Regex-based secret redaction (`[REDACTED]`) for CLI flags (`--token`, `--password`, `-apikey`, etc.), env-style assignments, `Authorization: Bearer/Basic`, URL userinfo, connection strings, `sk-`/`ghp_`/`AKIA` tokens, and JWTs.
  - Optional username pseudonymization (`USER_<8-char-sha256>` preserving `NT AUTHORITY\SYSTEM`, `LOCAL SERVICE`, `NETWORK SERVICE`) and `C:\Users\<name>\` path masking.
  - `GetFieldDisclosureSummary(AiHidsConfig)` supplies structured field/redaction disclosures for CLI `consent` and WinForms `ConsentAuditForm`. **Keep this synchronized whenever collected fields change.**
- **`Snapshots/HashingHelper.cs`, `CaseMarkdownCodec.cs`, `CasePackageValidator.cs`, `CasePackageStore.cs`**
  - `CaseMarkdownCodec.Serialize`: generates canonical LF-normalized `case.md` (YAML frontmatter + untrusted-data warning + 5 sections: `processes`, `services`, `scheduled_tasks`, `registry_persistence`, `collection`) and `ManifestDocument` with SHA-256 of `case.md` AND SHA-256 of each section's exact JSON block.
  - `CasePackageValidator.ValidateCaseDirectory`: rejects symlinks/reparse points, enforces `max_case_mb`, verifies `case.md` SHA-256 & byte size, verifies frontmatter consistency with `manifest.json`, parses all 5 sections, validates JSON shape and `record_count`, and verifies every section's SHA-256.
  - `CasePackageStore.WriteAtomicCasePackage`: writes to `.staging_<guid>`, runs `CasePackageValidator`, then atomically renames to `<timestamp>_<case_id>`.
  - `CasePackageStore.ApplyRetention`: safely deletes ONLY direct non-reparse-point subdirectories inside `casesDir` whose names strictly match `^\d{4}-\d{2}-\d{2}T\d{2}-\d{2}-\d{2}Z_[a-f0-9]{8,32}$` and whose embedded UTC timestamp is older than `retention_days`.
- **`Diff/SnapshotDiffEngine.cs`**
  - Compares two `CaseDocument`s across processes (grouped by normalized `name | image_path | command_line` to avoid PID churn), services, scheduled tasks, and registry persistence entries; renders `SnapshotDiffReport` and Markdown.
- **`Reports/ReportRenderer.cs` & `ReportExporter.cs`**
  - `ReportRenderer.RenderAnalysisMarkdown`: converts validated `AnalysisReport` into Markdown; `SanitizeUntrustedProse` escapes `&`, `<`, `>` and neutralizes Markdown links/images (including nested parentheses like `javascript:alert(1)`) and bare URLs.
  - `ReportExporter.ExportCaseBundle`: exports combined `.md` or `.zip` archive (`analysis.md`, `analysis.json`, `analysis-status.json`, optional `diff.*`, optional `case.md`/`manifest.json`).

### 5.2 `src/AiHids.Collectors`
- **`CommandLineParser.cs`**
  - Splits quoted/unquoted Windows command lines into `(ExecutablePath, Arguments)` without executing anything.
  - `NormalizeWindowsPath` converts `\??\`, `\\?\C:\`, `\SystemRoot\`, relative `system32\`/`SysWOW64\`, expands env vars, and resolves bare system filenames like `svchost.exe`.
- **`FileMetadataInspector.cs`**
  - Caches inspection results per normalized full path within a run.
  - `IsSafePathToInspect` blocks device/pipe paths (`\\.\`, `\Device\`, `\\?\PIPE\`) and UNC/mapped network drives when `allow_network_paths == false`; skips `Offline`, `Device`, and cloud placeholder (`0x00400000 | 0x00040000`) files.
  - Computes SHA-256 incrementally with per-file timeout (`per_file_hash_timeout_ms`), file size limit (`max_hash_file_mb`), and overall collection deadline (`CancellationToken`).
  - `AuthenticodeVerifier`: checks embedded Authenticode via `wintrust.dll!WinVerifyTrust` (`WTD_REVOCATION_CHECK_NONE | WTD_CACHE_ONLY_URL_RETRIEVAL` so offline runs never hang) and falls back to Windows catalog verification (`CryptCATAdminAcquireContext2` -> `CryptCATAdminCalcHashFromFileHandle2` -> `CryptCATAdminEnumCatalogFromHash` -> `WinVerifyTrust` on the `.cat` file), returning `"valid"`, `"valid_catalog"`, `"unsigned"`, or error status.
- **`ProcessCollector.cs`**
  - Queries CIM/WMI `Win32_Process`. Uses Win32 `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` + `OpenProcessToken` + `GetTokenInformation(TokenUser)` with SID translation cache for fast owner lookup (falls back cleanly to `null` + `partial` on protected processes).
- **`ServiceCollector.cs`**
  - Queries CIM/WMI `Win32_Service` and supplements each service with read-only `HKLM\SYSTEM\CurrentControlSet\Services\<Name>` (`DelayedAutoStart`, `Parameters\ServiceDll`), redacts `path_name`, and inspects `executable_path`.
- **`ScheduledTaskCollector.cs`**
  - Enumerates all tasks (including hidden via `folder.GetTasks(1)`) recursively using `Schedule.Service` COM API.
  - `ParseTaskXml` extracts registration info, principal (`UserId`/`GroupId`, `RunLevel` — never passwords), triggers, and `Exec`/`ComHandler` actions, redacting arguments and inspecting `Exec` binaries.
- **`RegistryPersistenceCollector.cs`**
  - Directly reads via `RegistryKey.OpenBaseKey` ONLY the explicit allowlist:
    1. `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run` & `RunOnce` (`Registry64` & `Registry32`)
    2. `HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Run` & `RunOnce` (plus `HKU\<SID>\...` when `collect_user_hives` and `user_hive_sids` are set)
    3. `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon` (only `Shell`, `Userinit`, `Notify`; 64-bit & 32-bit)
    4. `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options` (only subkeys containing `Debugger`; 64-bit & 32-bit)
    5. `HKLM\SYSTEM\CurrentControlSet\Services` (only `Start`, `Type`, `ErrorControl`, `ImagePath`, `ObjectName`, `Parameters\ServiceDll`)
    6. Validated `config.ExtraRegistryAllowlist`
  - `REG_BINARY` values emit only `binary_length`, `binary_sha256`, and `"<binary length=... sha256=...>"` (never raw bytes). Strings truncate at 4096 chars (`truncated: true`).
- **`SystemCollectorOrchestrator.cs`**
  - Coordinates all 4 collectors under a `max_collection_minutes` `CancellationTokenSource`, resolves `Win32_OperatingSystem` metadata and process elevation (`system`, `local_service`, `admin`, `non_admin`), and builds `CaseDocument`.

### 5.3 `src/AiHids.Analysis`
- **`VendorCodexVerifier.cs`**
  - Verifies `vendor-manifest.json` version (`0.177.4`) and SHA-256 of every bundled file in `vendor\codex\`.
  - Runs `codex.exe exec --help` via `IProcessRunner` (`SystemProcessRunner` uses `ProcessStartInfo` with `UseShellExecute = false`, `ArgumentList`, no shell) to confirm `--sandbox`, `read-only`, `--output-schema`, `--output-last-message`, and `--skip-git-repo-check` exist.
  - Checks `codex.exe login status` without reading `~/.codex` files directly.
- **`PayloadSplitter.cs`**
  - Keeps single payload as-is if within `max_payload_kb`. Otherwise splits records cleanly into N bounded parts (`Part 1 of N`, ..., `Part N of N`) with `case_id` and `collection` metadata on every part (no silent truncation).
- **`AnalysisSchema.cs`**
  - Defines `AnalysisSchema.JsonSchemaText` (strict OpenAI structured output schema: `additionalProperties: false`, all properties required) and `AnalysisReportValidator.Validate` (verifies exact root keys, `schema_version == 1`, `case_id` match, enum bounds, `confidence` in `[0, 1]`). **Keep `JsonSchemaText`, `AnalysisReport`, and `AnalysisReportValidator` strictly in sync.**
- **`CodexPromptBuilder.cs`**
  - Builds the untrusted-data-delimited prompt, repair prompt, and `MergePartReports` (aggregates multi-part findings deterministically).
- **`CodexRunner.cs`**
  - Full analysis pipeline: validate case package (exit `50`) -> check `upload_consent`/`enabled` -> optional diff (`compare_previous`) -> split & save audit payload (`payload-sent*.txt`, `payload-audit.json`) -> verify vendor Codex integrity (exit `50`) -> create isolated `%TEMP%\ai-hids-codex-<guid>` containing only `analysis-schema.json` -> verify CLI flags -> check login status (`analysis_pending`, exit `30`) -> run `codex exec --sandbox read-only --skip-git-repo-check --ephemeral --color never --output-schema ... --output-last-message ... -C <temp> -` via stdin -> validate JSON (allow 1 repair attempt; exit `30` on failure, never fabricate report) -> write `analysis.json`, `analysis.md`, `analysis-status.json` -> delete temp workspace in `finally`.
- **`AnalysisQueueManager.cs`**
  - Compares stored cases in `DataDir\cases` against `AnalysisDir\<case_id>\analysis-status.json` and runs pending items sequentially (stopping cleanly if offline/unauthenticated or consent missing).

### 5.4 `src/AiHids.Install`
- **`AclManager.cs`:** Sets protected ACLs (`SetAccessRuleProtection(true, false)`) on `DataDir`, `AnalysisDir`, and `AppDir`. Notably, `CasesDir` grants `FullControl` to `SYSTEM`, `Administrators`, and the collector identity, and `ReadAndExecute` only to `codexUserAccount`.
- **`TaskSchedulerManager.cs`:** Uses `Schedule.Service` COM API to register/remove/query `\AI-HIDS\Collect` (`NT AUTHORITY\LOCAL SERVICE` by default, or `NT AUTHORITY\SYSTEM` only when explicitly passed; forbids concurrent instances via `MultipleInstances = 2`) and `\AI-HIDS\Analyze` (`TASK_LOGON_INTERACTIVE_TOKEN` under configured user).
- **`InstallerService.cs`:** Deploys binaries + `vendor\codex`, verifies vendor hashes, writes default config, applies ACLs, registers tasks, and uninstalls cleanly without touching `%USERPROFILE%\.codex` or files outside AI-HIDS roots.

### 5.5 `src/AiHids.Cli` & `src/AiHids.Tray`
- **`CliRunner.cs` (`ai-hids.exe`):** Parses commands (`collect`, `analyze`, `analyze-pending`, `status`, `diff`, `export`, `consent`, `configure`, `install`, `uninstall`, `verify-integrity`) and returns documented exit codes (`0, 10, 20, 30, 40, 50`). Supports `--json` on operational commands.
- **`AiHids.Tray` (`ai-hids-tray.exe`):** WinForms app with `NotifyIcon` (`TrayApplicationContext`), case/report viewer (`DashboardForm`, `TextPreviewForm`), and Stage 3 OpenAI disclosure & redaction preview UI (`ConsentAuditForm`). Note: UI labels and dialogs are in Czech.

---

## 6. Test Suite (`tests/AiHids.Tests`)

- `ConfigValidatorTests.cs`: Bounds, consent gate, read-only sandbox enforcement, forbidden registry allowlist blocking.
- `RedactorTests.cs`: Secret patterns, user path masking, service account preservation, hostname redaction.
- `SnapshotAndIntegrityTests.cs`: Atomic write/validate roundtrip, SHA-256 tamper detection, safe retention cleanup.
- `CollectorsTests.cs`: Command-line splitting/path normalization, device/UNC blocking, Task XML parsing + secret redaction, live Windows collection + `collect_command_line: false` check.
- `CodexRunnerTests.cs`: `MockProcessRunner` verifying consent refusal, pending queue when logged out, refusal if `--sandbox read-only` is missing, happy path + sanitized Markdown + audit payload, single JSON repair retry, and multi-part splitting.
- `ReportAndDiffTests.cs`: `SnapshotDiffEngine`, HTML/XSS/link neutralization in `ReportRenderer`, end-to-end `CliRunner` (`configure` -> `collect` -> `verify-integrity` -> `export`).

---

## 7. Checklist When Modifying Code

1. **Adding/changing a collected field:** Update `CaseModels.cs`, `CaseMarkdownCodec` / `CasePackageValidator` if structural, `Redactor.GetFieldDisclosureSummary`, and `CollectorsTests`.
2. **Changing the Codex output JSON format:** Update `AnalysisModels.cs`, `AnalysisSchema.JsonSchemaText`, `AnalysisReportValidator`, `ReportRenderer`, and `CodexRunnerTests`.
3. **Modifying `scripts/*.ps1`:** Test directly under `powershell.exe` (Windows PowerShell 5.1) — avoid PowerShell 7 syntax or `.NET Core`-only static methods.
4. **Before finishing:** Run `dotnet test AI-HIDS.slnx -c Release` and, if packaging changed, `powershell -ExecutionPolicy Bypass -File .\scripts\build-release.ps1` followed by `.\dist\AI-HIDS\ai-hids.exe verify-integrity`.
