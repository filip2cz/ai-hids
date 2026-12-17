# ai-hids
HIDS security tool with ai detection

## Why?
AI is bad in lot of things, but it is really good in analysis of extensive data, for example system logs, which is exactly what is going on here.

## One-time run on Windows

To run a collection and analysis once, open PowerShell as Administrator and run the main script:

```powershell
& "C:\ai-hids\Invoke-HidsCollectionAndAnalysis.ps1"
```

Replace `C:\ai-hids` with the folder where you cloned the repository. The script collects the snapshots and starts Codex analysis.

## Manual install

The scheduled task collects host snapshots, including the complete Windows System event log for the previous seven days, and submits them to the Codex CLI for analysis. Set it up under an Administrator account that can access the system data and has Codex installed and authenticated.

1. Copy or clone this repository to a permanent local folder, for example `C:\ai-hids`. Do not run it from a temporary folder or removable drive.
2. Install the `codex` CLI and sign in as the same Windows account that will run the task. Confirm that this account can run `codex` from PowerShell. A task running while the user is logged off uses that account's profile and credentials.
3. Open **Task Scheduler** (`taskschd.msc`) and select **Create Task…** (not **Create Basic Task…**).
4. On **General**:
   - Enter a name such as `ai-hids collection and analysis`.
   - Choose an Administrator account under **When running the task, use the following user account**.
   - Select **Run whether user is logged on or not** and **Run with highest privileges**.
5. On **Triggers**, select **New…**, choose when and how often the collection should run, and ensure **Enabled** is selected.
6. On **Actions**, select **New…** and configure:
   - **Action:** Start a program
   - **Program/script:** `powershell.exe`
   - **Add arguments:** `-NoProfile -ExecutionPolicy Bypass -File "C:\ai-hids\Invoke-HidsCollectionAndAnalysis.ps1"`
   - **Start in (optional):** leave blank. The script resolves all paths from its own location.
7. Adjust **Conditions** and **Settings** for your environment, then save the task. Windows may ask for the selected account's password.
8. Right-click the task and choose **Run** to perform an initial collection. Check **Last Run Result** in Task Scheduler and review the generated files in `C:\ai-hids\output`.

Each run clears the contents of `output` before creating fresh service, scheduled task, registry, process, and System event log snapshots, then starts Codex analysis. The event log export includes each event's complete XML and any available rendered message. Copy any reports you need to keep elsewhere before the next run. The task requires network access for Codex analysis; if it fails, check the task's **History** and **Last Run Result**, and verify Codex is available and authenticated for the task's account.
