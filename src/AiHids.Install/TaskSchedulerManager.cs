using System.Runtime.InteropServices;
using AiHids.Core;
using AiHids.Core.Config;

namespace AiHids.Install;

public sealed record ScheduledTaskStatusSummary(
    string TaskPath,
    bool Exists,
    bool? Enabled,
    string? State,
    string? Principal,
    string? LastRunTimeUtc,
    string? NextRunTimeUtc,
    int? LastTaskResult);

public static class TaskSchedulerManager
{
    private const int TaskCreateOrUpdate = 6;
    private const int TaskLogonServiceAccount = 5;
    private const int TaskLogonInteractiveToken = 3;
    private const int TaskRunLevelLua = 0;
    private const int TaskRunLevelHighest = 1;
    private const int TaskTriggerTime = 1;
    private const int TaskTriggerBoot = 8;
    private const int TaskTriggerLogon = 9;
    private const int TaskActionExec = 0;
    private const int TaskInstancesIgnoreNew = 2;

    public static void RegisterTasks(
        AiHidsPaths paths,
        AiHidsConfig config,
        string collectorExePath,
        string collectorAccount,
        string codexUserAccount,
        bool allowOnBatteries = false)
    {
        Type? serviceType = Type.GetTypeFromProgID("Schedule.Service");
        if (serviceType is null)
        {
            throw new InvalidOperationException("Schedule.Service COM API is unavailable.");
        }

        dynamic scheduler = Activator.CreateInstance(serviceType)!;
        try
        {
            scheduler.Connect();
            dynamic root = scheduler.GetFolder(@"\");
            dynamic aiHidsFolder = GetOrCreateFolder(root, "AI-HIDS");

            RegisterCollectTask(scheduler, aiHidsFolder, collectorExePath, paths, config, collectorAccount, allowOnBatteries);
            RegisterAnalyzeTask(scheduler, aiHidsFolder, collectorExePath, paths, config, codexUserAccount, allowOnBatteries);
        }
        finally
        {
            if (Marshal.IsComObject(scheduler))
            {
                Marshal.FinalReleaseComObject(scheduler);
            }
        }
    }

    public static void UnregisterTasks()
    {
        Type? serviceType = Type.GetTypeFromProgID("Schedule.Service");
        if (serviceType is null) return;

        dynamic scheduler = Activator.CreateInstance(serviceType)!;
        try
        {
            scheduler.Connect();
            dynamic? folder = null;
            try
            {
                folder = scheduler.GetFolder(AiHidsConstants.TaskFolderName);
            }
            catch
            {
                return;
            }

            TryDeleteTask(folder, "Collect");
            TryDeleteTask(folder, "Analyze");

            try
            {
                dynamic root = scheduler.GetFolder(@"\");
                root.DeleteFolder("AI-HIDS", 0);
            }
            catch
            {
                // Ignore if folder contains unrelated custom tasks or already deleted.
            }
        }
        finally
        {
            if (Marshal.IsComObject(scheduler))
            {
                Marshal.FinalReleaseComObject(scheduler);
            }
        }
    }

    public static IReadOnlyList<ScheduledTaskStatusSummary> GetTaskStatuses()
    {
        var results = new List<ScheduledTaskStatusSummary>();
        Type? serviceType = Type.GetTypeFromProgID("Schedule.Service");
        if (serviceType is null)
        {
            return [
                new(AiHidsConstants.CollectTaskPath, false, null, null, null, null, null, null),
                new(AiHidsConstants.AnalyzeTaskPath, false, null, null, null, null, null, null)
            ];
        }

        dynamic scheduler = Activator.CreateInstance(serviceType)!;
        try
        {
            scheduler.Connect();
            results.Add(ReadTaskStatus(scheduler, AiHidsConstants.CollectTaskPath));
            results.Add(ReadTaskStatus(scheduler, AiHidsConstants.AnalyzeTaskPath));
        }
        finally
        {
            if (Marshal.IsComObject(scheduler))
            {
                Marshal.FinalReleaseComObject(scheduler);
            }
        }

        return results;
    }

    private static void RegisterCollectTask(
        dynamic scheduler,
        dynamic folder,
        string exePath,
        AiHidsPaths paths,
        AiHidsConfig config,
        string collectorAccount,
        bool allowOnBatteries)
    {
        dynamic taskDef = scheduler.NewTask(0);
        taskDef.RegistrationInfo.Description = "AI-HIDS periodic read-only system snapshot collector (processes, services, scheduled tasks, allowlisted registry).";
        taskDef.RegistrationInfo.Author = "AI-HIDS";

        bool isSystem = collectorAccount.Equals("System", StringComparison.OrdinalIgnoreCase) ||
                        collectorAccount.Equals("LocalSystem", StringComparison.OrdinalIgnoreCase) ||
                        collectorAccount.Equals(@"NT AUTHORITY\SYSTEM", StringComparison.OrdinalIgnoreCase);

        string serviceUser = isSystem ? @"NT AUTHORITY\SYSTEM" : @"NT AUTHORITY\LOCAL SERVICE";
        taskDef.Principal.UserId = serviceUser;
        taskDef.Principal.LogonType = TaskLogonServiceAccount;
        taskDef.Principal.RunLevel = isSystem ? TaskRunLevelHighest : TaskRunLevelLua;

        taskDef.Settings.Enabled = true;
        taskDef.Settings.Hidden = false;
        taskDef.Settings.AllowDemandStart = true;
        taskDef.Settings.StartWhenAvailable = true;
        taskDef.Settings.MultipleInstances = TaskInstancesIgnoreNew;
        taskDef.Settings.ExecutionTimeLimit = $"PT{config.MaxCollectionMinutes + 5}M";
        taskDef.Settings.RestartCount = 2;
        taskDef.Settings.RestartInterval = "PT2M";
        taskDef.Settings.DisallowStartIfOnBatteries = !allowOnBatteries;
        taskDef.Settings.StopIfGoingOnBatteries = false;

        // Periodic interval trigger
        dynamic timeTrigger = taskDef.Triggers.Create(TaskTriggerTime);
        timeTrigger.StartBoundary = DateTime.UtcNow.AddMinutes(1).ToString("yyyy-MM-ddTHH:mm:ssZ");
        timeTrigger.Repetition.Interval = $"PT{config.IntervalMinutes}M";
        timeTrigger.Enabled = true;

        // Startup trigger with randomized delay
        if (config.CollectOnStartup)
        {
            dynamic bootTrigger = taskDef.Triggers.Create(TaskTriggerBoot);
            bootTrigger.Delay = "PT2M";
            bootTrigger.Enabled = true;
        }

        dynamic action = taskDef.Actions.Create(TaskActionExec);
        action.Path = exePath;
        action.Arguments = $"collect --app-dir \"{paths.AppDir}\" --data-dir \"{paths.DataDir}\"";
        action.WorkingDirectory = paths.AppDir;

        folder.RegisterTaskDefinition("Collect", taskDef, TaskCreateOrUpdate, serviceUser, null, TaskLogonServiceAccount);
    }

    private static void RegisterAnalyzeTask(
        dynamic scheduler,
        dynamic folder,
        string exePath,
        AiHidsPaths paths,
        AiHidsConfig config,
        string codexUserAccount,
        bool allowOnBatteries)
    {
        dynamic taskDef = scheduler.NewTask(0);
        taskDef.RegistrationInfo.Description = "AI-HIDS pending case analyzer via app-local Codex CLI under the configured user's OpenAI profile.";
        taskDef.RegistrationInfo.Author = "AI-HIDS";

        taskDef.Principal.UserId = codexUserAccount;
        taskDef.Principal.LogonType = TaskLogonInteractiveToken;
        taskDef.Principal.RunLevel = TaskRunLevelLua;

        taskDef.Settings.Enabled = true;
        taskDef.Settings.Hidden = false;
        taskDef.Settings.AllowDemandStart = true;
        taskDef.Settings.StartWhenAvailable = true;
        taskDef.Settings.MultipleInstances = TaskInstancesIgnoreNew;
        taskDef.Settings.ExecutionTimeLimit = "PT30M";
        taskDef.Settings.DisallowStartIfOnBatteries = !allowOnBatteries;
        taskDef.Settings.StopIfGoingOnBatteries = false;

        // Logon trigger + short interval repetition checking pending queue
        dynamic logonTrigger = taskDef.Triggers.Create(TaskTriggerLogon);
        logonTrigger.UserId = codexUserAccount;
        logonTrigger.Delay = "PT1M";
        logonTrigger.Repetition.Interval = $"PT{config.Analysis.IntervalMinutes}M";
        logonTrigger.Enabled = true;

        dynamic periodicTrigger = taskDef.Triggers.Create(TaskTriggerTime);
        periodicTrigger.StartBoundary = DateTime.UtcNow.AddMinutes(2).ToString("yyyy-MM-ddTHH:mm:ssZ");
        periodicTrigger.Repetition.Interval = $"PT{config.Analysis.IntervalMinutes}M";
        periodicTrigger.Enabled = true;

        dynamic action = taskDef.Actions.Create(TaskActionExec);
        action.Path = exePath;
        action.Arguments = $"analyze-pending --app-dir \"{paths.AppDir}\" --data-dir \"{paths.DataDir}\" --analysis-dir \"{paths.AnalysisDir}\"";
        action.WorkingDirectory = paths.AppDir;

        folder.RegisterTaskDefinition("Analyze", taskDef, TaskCreateOrUpdate, codexUserAccount, null, TaskLogonInteractiveToken);
    }

    private static dynamic GetOrCreateFolder(dynamic root, string name)
    {
        try
        {
            return root.GetFolder(name);
        }
        catch
        {
            return root.CreateFolder(name);
        }
    }

    private static void TryDeleteTask(dynamic folder, string name)
    {
        try
        {
            folder.DeleteTask(name, 0);
        }
        catch
        {
            // Ignore missing task.
        }
    }

    private static ScheduledTaskStatusSummary ReadTaskStatus(dynamic scheduler, string fullTaskPath)
    {
        try
        {
            int lastSlash = fullTaskPath.LastIndexOf('\\');
            string folderPath = lastSlash <= 0 ? @"\" : fullTaskPath[..lastSlash];
            string taskName = fullTaskPath[(lastSlash + 1)..];
            dynamic folder = scheduler.GetFolder(folderPath);
            dynamic task = folder.GetTask(taskName);

            bool enabled = task.Enabled;
            int stateInt = task.State;
            string state = stateInt switch
            {
                1 => "Disabled",
                2 => "Queued",
                3 => "Ready",
                4 => "Running",
                _ => "Unknown"
            };

            string? principal = null;
            try { principal = task.Definition.Principal.UserId; } catch { }

            string? lastRun = null;
            try
            {
                DateTime dt = task.LastRunTime;
                if (dt.Year > 1900) lastRun = dt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ");
            }
            catch { }

            string? nextRun = null;
            try
            {
                DateTime dt = task.NextRunTime;
                if (dt.Year > 1900) nextRun = dt.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ");
            }
            catch { }

            int? lastRes = null;
            try { lastRes = (int)task.LastTaskResult; } catch { }

            return new ScheduledTaskStatusSummary(fullTaskPath, true, enabled, state, principal, lastRun, nextRun, lastRes);
        }
        catch
        {
            return new ScheduledTaskStatusSummary(fullTaskPath, false, null, null, null, null, null, null);
        }
    }
}
