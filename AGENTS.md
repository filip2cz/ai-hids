# AGENTS.md

Guidance and technical reference for AI agents working in the `ai-hids` repository.

## Project Overview

`ai-hids` is a Windows Host-based Intrusion Detection System (HIDS) data-collection toolkit designed to export rich host state snapshots into `output/` for downstream AI analysis.

- **Target platform**: Windows (compatible with Windows PowerShell 5.1 Desktop Edition and PowerShell 7+).
- **Privilege model**: All collector scripts assume execution with **Administrator** privileges. They deliberately avoid UAC elevation prompts and permission fallbacks for restricted system areas, while guarding optional/missing registry subkeys cleanly so non-elevated test runs still complete without crashing.
- **Output location**: `.gitignore` excludes `/output/*`. Every collector writes timestamped files into `<repo-root>\output\` (resolved via `$PSScriptRoot`, never relying on the current working directory because elevated shells often start in `C:\Windows\System32`).

## Mandatory Workflow After Every Change

Whenever you modify code or add/remove features in this project, you **must**:

1. **Test the modified script AND all scripts that interact with it** (or share output/conventions with it). Verify that execution exits with code `0`, output files are valid UTF-8 JSON/JSONL, arrays and enums serialize as expected, and no strict-mode errors occur. Clean up temporary test artifacts inside `output/` afterward unless asked to keep them.
2. **Update `AGENTS.md`** so that file paths, parameters, function/class names, schemas, and interaction notes stay accurate and reflect the current state of the repository.

## Repository Layout

| File | Purpose |
| :--- | :--- |
| [README.md](README.md) | High-level project description (`ai-hids` goal). |
| [.gitignore](.gitignore) | Ignores `/output/*` exported snapshots. |
| [Export-Services.ps1](Export-Services.ps1) | Exports all Windows services, kernel/FS drivers, and registry-only service templates to JSON. |
| [Export-ScheduledTasks.ps1](Export-ScheduledTasks.ps1) | Exports all Windows Task Scheduler tasks, triggers (including WNF XML details), running instances, and `TaskCache` metadata to JSON. |
| [Export-Registry.ps1](Export-Registry.ps1) | Streams the entire 64-bit Windows Registry (`HKLM`, `HKCU`, `HKU`, `HKCR`, `HKCC`) to JSON Lines (`.jsonl`). |
| [AGENTS.md](AGENTS.md) | This developer/agent reference. |

## Shared Conventions & PowerShell 5.1 Engineering Rules

All PowerShell scripts in this repository follow these conventions:

- **Strict mode**: Always start scripts with `Set-StrictMode -Version Latest` and `$ErrorActionPreference = 'Stop'`.
- **`-OutputDir` parameter**: Every exporter exposes `[CmdletBinding()] param([string]$OutputDir)` and resolves default `output` from `$PSScriptRoot` (with fallback to `(Get-Location).Path` if `$PSScriptRoot` is empty), creating the directory if absent.
- **UTF-8 without BOM**: Write output using `[System.Text.UTF8Encoding]::new($false)` (`[System.IO.File]::WriteAllText` or `[System.IO.StreamWriter]`) so Python, `jq`, AI tooling, and PowerShell (`-Encoding UTF8`) all read non-ASCII characters (e.g., localized Czech descriptions) cleanly.
- **Avoid PowerShell 5.1 array-unwrapping traps**:
  - Returning `@(...)` or `[byte[]]` from a function unwraps 1-element arrays to scalars and `[byte[]]` to `[object[]]`. Always wrap array properties at the assignment site inside `[PSCustomObject]@{ ... }` (e.g., `@(if (...) { ... })`) and cast `[byte[]]$rawBytes` inside consumers (`Get-ServiceSddl`, `ConvertFrom-SddlBytes`).
  - Evaluating `if ($cond) { @() }` produces `AutomationNull`, which `ConvertTo-Json` serializes as `{}` instead of `[]`. Wrap with `@(if (...) { ... })` so empty collections always serialize as `[]`.
- **Avoid `OrderedDictionary` integer-key indexing**: In `[ordered]@{ 1 = 'Label' }`, indexing with an `[int]` selects by positional index rather than key. Use standard `[hashtable]` or an array of hashtables (`$script:RegTypeFlags`).
- **Enum & CIM serialization**: `ConvertTo-Json` serializes .NET enums as integers (`3`) rather than names (`"Ready"`). Convert enums explicitly with `.ToString()`. On ScheduledTasks CIM objects, `CimInstanceProperties` stores raw integers while PowerShell ETS (`$obj.PSObject.Properties[$name].Value`) provides typed enum names—except for newer unmapped values (e.g., `Compatibility = 6`) where ETS returns `$null`, so preserve the raw CIM value as fallback.
- **Explicit `-Depth` on `ConvertTo-Json`**: PS 5.1 defaults to `-Depth 2`. Use `-Depth 5` (`Export-Services.ps1`) and `-Depth 10` (`Export-ScheduledTasks.ps1`).
- **Idempotent `Add-Type`**: Check `if (-not ([System.Management.Automation.PSTypeName]'...').Type)` before calling `Add-Type` so scripts can be invoked multiple times within the same PowerShell session.

---

## Script Details

### 1. `Export-Services.ps1`

Exports `output\services_<yyyyMMdd_HHmmss>.json`.

- **Data sources**:
  - `Get-CimInstance -ClassName Win32_BaseService`: enumerates both `Win32_Service` and `Win32_SystemDriver`.
  - `Get-CimInstance -ClassName Win32_DependentService`: builds forward (`DependsOn`) and reverse (`DependentServices`) dependency maps.
  - `HKLM:\SYSTEM\CurrentControlSet\Services`: reads `Type`, `Start`, `DelayedAutostart`, `ErrorControl`, `ImagePath`, `ObjectName`, `DisplayName`, `Description`, `Group`, `DependOnService`, `DependOnGroup`, `RequiredPrivileges`, `ServiceSidType`, `LaunchProtected`, `FailureCommand`, `Parameters\ServiceDll`, and binary `Security\Security`.
  - Registry entries having `Type` or `ImagePath` that are absent from `Win32_BaseService` (e.g., per-user service templates or SCM access-restricted entries when non-elevated) are still included; non-service provider/perf keys without `Type` or `ImagePath` are skipped.
- **Key helpers**:
  - `Convert-RegServiceType`: decodes registry `Type` bitmasks (`$script:RegTypeFlags`), also used as fallback when WMI reports `ServiceType = 'Unknown'` (e.g., per-user service instances).
  - `Get-OptionalProperty`: Safe StrictMode property access.
  - `Get-ServiceSddl`: converts registry `Security\Security` bytes to SDDL via `System.Security.AccessControl.RawSecurityDescriptor`.
  - `Get-DependencyMaps`, `Get-RegistryServiceMap`, `Get-ServiceCategory`, `New-ServiceRecord`.
  - `Resolve-ServiceDll`: reads `Parameters\ServiceDll` and falls back to the base template key (`<BaseName>` for `<BaseName>_<LUID>` per-user instances).
- **Output JSON shape**:
  ```json
  {
    "ExportedAt": "ISO-8601",
    "ComputerName": "HOSTNAME",
    "TotalCount": 702,
    "Services": [
      {
        "Name": "...",
        "DisplayName": "...",
        "Category": "Service | Driver | UserServiceTemplate | RegistryEntry",
        "ServiceType": "...",
        "State": "...",
        "Started": true,
        "Status": "...",
        "StartMode": "...",
        "DelayedAutoStart": false,
        "ProcessId": 0,
        "PathName": "...",
        "RegistryImagePath": "...",
        "ServiceDll": "...",
        "StartName": "...",
        "Description": "...",
        "LoadOrderGroup": "...",
        "ErrorControl": "...",
        "ExitCode": 0,
        "ServiceSpecificExitCode": 0,
        "DesktopInteract": false,
        "AcceptStop": true,
        "AcceptPause": false,
        "DependsOn": ["..."],
        "DependOnGroup": ["..."],
        "DependentServices": ["..."],
        "RequiredPrivileges": ["..."],
        "ServiceSidType": 1,
        "LaunchProtected": null,
        "FailureCommand": null,
        "SecuritySddl": "...",
        "InWmi": true,
        "InRegistry": true
      }
    ]
  }
  ```

### 2. `Export-ScheduledTasks.ps1`

Exports `output\tasks_<yyyyMMdd_HHmmss>.json`.

- **Data sources**:
  - `Get-ScheduledTask` + `Get-ScheduledTaskInfo`: definitions, resolved localized `Author`/`Description`/`Source`, `Principal`, `Settings`, `Actions`, `Triggers`, `SecurityDescriptor`, and run history (`LastRunTime`, `LastTaskResult`, `NextRunTime`, `NumberOfMissedRuns`).
  - COM `Schedule.Service` (`GetFolder('\')` recursive + `GetRunningTasks(1)`): fetches raw task XML (to extract `WnfStateChangeTrigger` fields `StateName` and `Data` that CIM `MSFT_TaskTrigger` omits) and active execution instances (`EnginePID`, `CurrentAction`, `InstanceGuid`).
  - Registry `HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Schedule\TaskCache\Tree` & `Tasks`: collects `Id`, `Index`, `SD` (converted to SDDL), `Author`, `SecurityDescriptor`, and catches any registry-only / GhostTask entries missing from `Get-ScheduledTask` (`InTaskScheduler = $false`, `InRegistry = $true`). Catches `SecurityException` gracefully if executed without Administrator rights.
- **Key helpers**:
  - `Get-OptionalProperty`, `ConvertFrom-SddlBytes`.
  - `ConvertFrom-CimInstance`: recursively converts CIM instances (`Principal`, `Settings`, `Actions`, `Triggers`, nested `IdleSettings`, `Repetition`) while resolving ETS enum names.
  - `Get-ComTaskData`, `Get-XmlTriggerNodes`, `Get-TaskRegistryCache`.
  - `Convert-TaskActions`, `Convert-TaskTriggers`: enriches `MSFT_TaskSessionStateChangeTrigger` with `StateChangeName` (`$script:SessionStateChangeMap`) and XML trigger metadata (`TriggerKind`, `StateName`, `Data`).
  - `Format-TaskDateTime`: formats dates as ISO-8601 and filters out Task Scheduler's `<= 1999` never-run sentinel (`1999-11-30`) via `-FilterNeverRunSentinel`.
  - `New-ScheduledTaskRecord`: includes both `LastTaskResult` (`uint32`) and `LastTaskResultHex` (`0x{0:X8}`).
- **Output JSON shape**:
  ```json
  {
    "ExportedAt": "ISO-8601",
    "ComputerName": "HOSTNAME",
    "TotalCount": 184,
    "Tasks": [
      {
        "URI": "\\...",
        "TaskPath": "\\...",
        "TaskName": "...",
        "State": "Ready | Disabled | Running",
        "Enabled": true,
        "Author": "...",
        "Description": "...",
        "Documentation": null,
        "Source": "...",
        "Version": "...",
        "Date": null,
        "SecurityDescriptor": "...",
        "Principal": { "CimType": "MSFT_TaskPrincipal2", "...": "..." },
        "Settings": { "CimType": "MSFT_TaskSettings3", "...": "..." },
        "Triggers": [ { "CimType": "...", "TriggerKind": "...", "...": "..." } ],
        "Actions": [ { "CimType": "...", "...": "..." } ],
        "LastRunTime": null,
        "LastTaskResult": 267011,
        "LastTaskResultHex": "0x00041303",
        "NextRunTime": null,
        "NumberOfMissedRuns": 0,
        "RunningInstances": [ { "EnginePID": 0, "CurrentAction": "...", "InstanceGuid": "..." } ],
        "RegistryTaskId": null,
        "RegistryIndex": null,
        "RegistryHasSd": null,
        "InTaskScheduler": true,
        "InRegistry": false
      }
    ]
  }
  ```

### 3. `Export-Registry.ps1`

Exports `output\registry_<yyyyMMdd_HHmmss>.jsonl` (JSON Lines, one object per line).

- **Architecture**:
  - Uses inline C# (`AiHids.FastRegistryExporter` in `Add-Type`) instead of a PowerShell pipeline loop because the full registry contains ~590k+ keys (~155+ MB JSONL) and pure PowerShell `ConvertTo-Json` / `JavaScriptSerializer` is orders of magnitude slower and hits PSObject/memory issues.
  - Traverses all 5 root hives (`HKLM`, `HKCU`, `HKU`, `HKCR`, `HKCC`) in native 64-bit view (`RegistryView.Registry64`) using an explicit iterative `Stack<KeyNode>` with `MaxRegistryDepth = 512` (preventing stack overflow or cyclic symlink loops) and streams directly to `StreamWriter`.
  - Reads values with `RegistryValueOptions.DoNotExpandEnvironmentNames` so `ExpandString` preserves raw `%VAR%` tokens.
  - Serializes `Binary` / `byte[]` as Base64 strings, `MultiString` as string arrays, `DWord` as `uint`, `QWord` as `ulong` (with type guards falling back safely if malformed), and `null` for `REG_FULL_RESOURCE_DESCRIPTOR` / `Unknown` values that `.NET` marshals as `null`.
  - Records inaccessible keys/subkeys explicitly with `"AccessDenied": true` and `"Values": []`.
- **Output JSONL line schema**:
  ```json
  {"Hive":"HKLM","Path":"HKEY_LOCAL_MACHINE\\SOFTWARE\\...","Values":[{"Name":"...","Type":"String|ExpandString|Binary|DWord|QWord|MultiString|None|Unknown","Data":"..."}]}
  {"Hive":"HKLM","Path":"HKEY_LOCAL_MACHINE\\SECURITY","AccessDenied":true,"Values":[]}
  ```

---

## Interactions & Verification Commands

Currently the three collectors are independent producers targeting the shared `output/` folder and sharing identical CLI (`-OutputDir`), UTF-8 no-BOM encoding, and JSON/JSONL conventions. If future scripts (such as a unified orchestrator, diffing tool, or Python/AI analyzer) consume `output/` or call these collectors, any change to one script's parameters, filename pattern, or JSON schema requires testing **both** the collector and every downstream/orchestrating script.

Run these checks after modifying scripts (cleaning up `.\output` afterward if running locally for verification):

```powershell
# 1. Test Export-Services.ps1
.\Export-Services.ps1
$svcFile = Get-ChildItem .\output\services_*.json | Sort-Object LastWriteTime -Descending | Select-Object -First 1
$svcJson = Get-Content -LiteralPath $svcFile.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
$svcJson.TotalCount

# 2. Test Export-ScheduledTasks.ps1
.\Export-ScheduledTasks.ps1
$taskFile = Get-ChildItem .\output\tasks_*.json | Sort-Object LastWriteTime -Descending | Select-Object -First 1
$taskJson = Get-Content -LiteralPath $taskFile.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
$taskJson.TotalCount

# 3. Test Export-Registry.ps1 and validate every JSONL line
.\Export-Registry.ps1
$regFile = Get-ChildItem .\output\registry_*.jsonl | Sort-Object LastWriteTime -Descending | Select-Object -First 1
Add-Type -AssemblyName System.Web.Extensions
$ser = [System.Web.Script.Serialization.JavaScriptSerializer]::new()
$ser.MaxJsonLength = [int]::MaxValue
$sr = [System.IO.StreamReader]::new($regFile.FullName, [System.Text.UTF8Encoding]::new($false))
try { while ($null -ne ($line = $sr.ReadLine())) { $null = $ser.DeserializeObject($line) } } finally { $sr.Dispose() }
```
