using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using AiHids.Core.Config;
using AiHids.Core.Models;
using AiHids.Core.Security;

namespace AiHids.Collectors;

public sealed class ScheduledTaskCollector
{
    public CaseSectionResult<ScheduledTaskRecord> Collect(
        AiHidsConfig config,
        FileMetadataInspector fileInspector,
        CancellationToken deadlineToken)
    {
        var sw = Stopwatch.StartNew();
        var result = new CaseSectionResult<ScheduledTaskRecord>();
        var records = new List<ScheduledTaskRecord>();
        bool anyPartial = false;

        try
        {
            Type? serviceType = Type.GetTypeFromProgID("Schedule.Service");
            if (serviceType is null)
            {
                result.Status = CollectionStatuses.Failed;
                result.Errors.Add("Schedule.Service COM ProgID is unavailable.");
                sw.Stop();
                result.DurationMs = sw.ElapsedMilliseconds;
                return result;
            }

            dynamic scheduler = Activator.CreateInstance(serviceType)!;
            try
            {
                scheduler.Connect();
                dynamic rootFolder = scheduler.GetFolder(@"\");
                TraverseFolder(rootFolder, config, fileInspector, deadlineToken, records, result.Errors, ref anyPartial, result);
            }
            finally
            {
                if (Marshal.IsComObject(scheduler))
                {
                    Marshal.FinalReleaseComObject(scheduler);
                }
            }

            if (result.DroppedRecords > 0 && records.Count >= config.MaxRecordsPerSection)
            {
                result.Errors.Add($"dropped_records_limit_max_{config.MaxRecordsPerSection}");
            }

            result.Records = records.OrderBy(r => r.TaskPath, StringComparer.OrdinalIgnoreCase).ToList();
            result.Status = records.Count == 0 && result.Errors.Count > 0
                ? CollectionStatuses.Failed
                : anyPartial || result.Errors.Count > 0
                    ? CollectionStatuses.Partial
                    : CollectionStatuses.Complete;
        }
        catch (Exception ex)
        {
            result.Status = records.Count > 0 ? CollectionStatuses.Partial : CollectionStatuses.Failed;
            result.Records = records;
            result.Errors.Add($"Task Scheduler enumeration failed: {ex.GetType().Name}: {ex.Message}");
        }

        sw.Stop();
        result.DurationMs = sw.ElapsedMilliseconds;
        return result;
    }

    private void TraverseFolder(
        dynamic folder,
        AiHidsConfig config,
        FileMetadataInspector fileInspector,
        CancellationToken deadlineToken,
        List<ScheduledTaskRecord> records,
        List<string> errors,
        ref bool anyPartial,
        CaseSectionResult<ScheduledTaskRecord> sectionResult)
    {
        dynamic? tasks = null;
        dynamic? subFolders = null;
        try
        {
            // flags = 1 includes hidden tasks.
            tasks = folder.GetTasks(1);
            foreach (dynamic task in tasks)
            {
                if (deadlineToken.IsCancellationRequested)
                {
                    sectionResult.DroppedRecords++;
                    if (!errors.Contains("scheduled_tasks_timeout"))
                    {
                        errors.Add("scheduled_tasks_timeout");
                    }
                    anyPartial = true;
                    ReleaseIfCom(task);
                    continue;
                }

                if (records.Count >= config.MaxRecordsPerSection)
                {
                    sectionResult.DroppedRecords++;
                    anyPartial = true;
                    ReleaseIfCom(task);
                    continue;
                }

                try
                {
                    ScheduledTaskRecord rec = ReadComTask(task, config, fileInspector, deadlineToken, ref anyPartial);
                    records.Add(rec);
                }
                catch (Exception ex)
                {
                    anyPartial = true;
                    string safePath = TryGetString(() => (string)task.Path) ?? "(unknown)";
                    errors.Add($"task_read_error '{safePath}': {ex.GetType().Name}: {ex.Message}");
                }
                finally
                {
                    ReleaseIfCom(task);
                }
            }

            subFolders = folder.GetFolders(0);
            foreach (dynamic sub in subFolders)
            {
                try
                {
                    TraverseFolder(sub, config, fileInspector, deadlineToken, records, errors, ref anyPartial, sectionResult);
                }
                finally
                {
                    ReleaseIfCom(sub);
                }
            }
        }
        catch (Exception ex)
        {
            anyPartial = true;
            string folderPath = TryGetString(() => (string)folder.Path) ?? "(unknown)";
            errors.Add($"task_folder_error '{folderPath}': {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            ReleaseIfCom(tasks);
            ReleaseIfCom(subFolders);
        }
    }

    private static ScheduledTaskRecord ReadComTask(
        dynamic task,
        AiHidsConfig config,
        FileMetadataInspector fileInspector,
        CancellationToken deadlineToken,
        ref bool anyPartial)
    {
        string taskPath = task.Path;
        string name = task.Name;
        bool? enabled = TryGetBool(() => (bool)task.Enabled);
        string state = MapTaskState(TryGetInt(() => (int)task.State));
        string? lastRun = FormatComDateUtc(TryGetDate(() => (DateTime)task.LastRunTime));
        string? nextRun = FormatComDateUtc(TryGetDate(() => (DateTime)task.NextRunTime));
        int? lastResult = TryGetIntNullable(() => (int)task.LastTaskResult);
        string? xmlText = TryGetString(() => (string)task.Xml);

        ScheduledTaskRecord parsed = ParseTaskXml(
            taskPath,
            name,
            enabled,
            state,
            lastRun,
            nextRun,
            lastResult,
            xmlText,
            config,
            fileInspector,
            deadlineToken,
            ref anyPartial);

        return parsed;
    }

    public static ScheduledTaskRecord ParseTaskXml(
        string taskPath,
        string name,
        bool? enabled,
        string? state,
        string? lastRunAtUtc,
        string? nextRunAtUtc,
        int? lastResult,
        string? xmlText,
        AiHidsConfig config,
        FileMetadataInspector? fileInspector = null,
        CancellationToken deadlineToken = default,
        bool? initialPartial = null)
    {
        bool dummy = initialPartial ?? false;
        return ParseTaskXml(taskPath, name, enabled, state, lastRunAtUtc, nextRunAtUtc, lastResult, xmlText, config, fileInspector, deadlineToken, ref dummy);
    }

    private static ScheduledTaskRecord ParseTaskXml(
        string taskPath,
        string name,
        bool? enabled,
        string? state,
        string? lastRunAtUtc,
        string? nextRunAtUtc,
        int? lastResult,
        string? xmlText,
        AiHidsConfig config,
        FileMetadataInspector? fileInspector,
        CancellationToken deadlineToken,
        ref bool anyPartial)
    {
        var redactedFields = new List<string>();
        bool recordPartial = false;

        string? principal = null;
        string? runLevel = null;
        string? author = null;
        string? description = null;
        var triggers = new List<TaskTriggerRecord>();
        var actions = new List<TaskActionRecord>();

        if (!string.IsNullOrWhiteSpace(xmlText))
        {
            XDocument xdoc = XDocument.Parse(xmlText);
            XElement? root = xdoc.Root;
            if (root is not null)
            {
                XNamespace ns = root.Name.Namespace;

                XElement? regInfo = root.Element(ns + "RegistrationInfo");
                if (regInfo is not null)
                {
                    author = NullIfEmpty(regInfo.Element(ns + "Author")?.Value);
                    description = NullIfEmpty(regInfo.Element(ns + "Description")?.Value);
                }

                // Never export passwords or credentials; only read UserId / GroupId and RunLevel.
                XElement? principalEl = root.Element(ns + "Principals")?.Element(ns + "Principal");
                if (principalEl is not null)
                {
                    string? rawPrincipal = NullIfEmpty(principalEl.Element(ns + "UserId")?.Value)
                        ?? NullIfEmpty(principalEl.Element(ns + "GroupId")?.Value);
                    if (rawPrincipal is not null)
                    {
                        RedactionResult pRed = Redactor.RedactUsername(rawPrincipal, config.RedactUsernames);
                        principal = pRed.Value;
                        if (pRed.WasRedacted)
                        {
                            redactedFields.Add("principal");
                        }
                    }

                    runLevel = NullIfEmpty(principalEl.Element(ns + "RunLevel")?.Value);
                }

                XElement? triggersEl = root.Element(ns + "Triggers");
                if (triggersEl is not null)
                {
                    foreach (XElement trg in triggersEl.Elements())
                    {
                        bool? trgEnabled = bool.TryParse(trg.Element(ns + "Enabled")?.Value, out bool te) ? te : null;
                        string? startBoundary = NullIfEmpty(trg.Element(ns + "StartBoundary")?.Value);
                        string? repetition = NullIfEmpty(trg.Element(ns + "Repetition")?.Element(ns + "Interval")?.Value);
                        string? details = NullIfEmpty(trg.Element(ns + "Delay")?.Value)
                            ?? NullIfEmpty(trg.Element(ns + "UserId")?.Value)
                            ?? NullIfEmpty(trg.Element(ns + "Subscription")?.Value);

                        if (details is not null)
                        {
                            RedactionResult detRed = Redactor.RedactCommandText(details, config.RedactUsernames);
                            details = detRed.Value;
                        }

                        triggers.Add(new TaskTriggerRecord
                        {
                            Type = trg.Name.LocalName,
                            Enabled = trgEnabled,
                            StartBoundary = startBoundary,
                            RepetitionInterval = repetition,
                            Details = details
                        });
                    }
                }

                XElement? actionsEl = root.Element(ns + "Actions");
                if (actionsEl is not null)
                {
                    foreach (XElement act in actionsEl.Elements())
                    {
                        string actType = act.Name.LocalName;
                        var actionRedacted = new List<string>();

                        if (string.Equals(actType, "Exec", StringComparison.OrdinalIgnoreCase))
                        {
                            string? rawCommand = NullIfEmpty(act.Element(ns + "Command")?.Value);
                            string? rawArgs = NullIfEmpty(act.Element(ns + "Arguments")?.Value);
                            string? rawWorkDir = NullIfEmpty(act.Element(ns + "WorkingDirectory")?.Value);

                            string? displayProgram = rawCommand;
                            if (config.RedactUsernames && displayProgram is not null)
                            {
                                RedactionResult prgRed = Redactor.RedactCommandText(displayProgram, redactUsernames: true);
                                if (prgRed.WasRedacted)
                                {
                                    displayProgram = prgRed.Value;
                                    actionRedacted.Add("program");
                                }
                            }

                            string? redactedArgs = null;
                            if (config.CollectCommandLine && rawArgs is not null)
                            {
                                RedactionResult argsRed = Redactor.RedactCommandText(rawArgs, config.RedactUsernames);
                                redactedArgs = argsRed.Value;
                                if (argsRed.WasRedacted)
                                {
                                    actionRedacted.Add("arguments");
                                }
                            }

                            string? displayWorkDir = rawWorkDir;
                            if (config.RedactUsernames && displayWorkDir is not null)
                            {
                                RedactionResult wdRed = Redactor.RedactCommandText(displayWorkDir, redactUsernames: true);
                                if (wdRed.WasRedacted)
                                {
                                    displayWorkDir = wdRed.Value;
                                    actionRedacted.Add("working_directory");
                                }
                            }

                            string? sha256 = null;
                            SignatureInfo? sig = null;
                            if (fileInspector is not null && rawCommand is not null)
                            {
                                FileInspectionResult insp = fileInspector.Inspect(rawCommand, deadlineToken);
                                sha256 = insp.Sha256;
                                sig = insp.Signature;
                                if (!string.IsNullOrEmpty(insp.SkipOrErrorReason))
                                {
                                    recordPartial = true;
                                }
                            }

                            actions.Add(new TaskActionRecord
                            {
                                Type = "Exec",
                                Program = displayProgram,
                                Arguments = redactedArgs,
                                WorkingDirectory = displayWorkDir,
                                ClassId = null,
                                Sha256 = sha256,
                                Signature = sig,
                                RedactedFields = actionRedacted
                            });
                        }
                        else if (string.Equals(actType, "ComHandler", StringComparison.OrdinalIgnoreCase))
                        {
                            string? classId = NullIfEmpty(act.Element(ns + "ClassId")?.Value);
                            string? data = NullIfEmpty(act.Element(ns + "Data")?.Value);
                            if (data is not null)
                            {
                                RedactionResult dataRed = Redactor.RedactCommandText(data, config.RedactUsernames);
                                data = dataRed.Value;
                                if (dataRed.WasRedacted)
                                {
                                    actionRedacted.Add("arguments");
                                }
                            }

                            actions.Add(new TaskActionRecord
                            {
                                Type = "ComHandler",
                                Program = null,
                                Arguments = config.CollectCommandLine ? data : null,
                                WorkingDirectory = null,
                                ClassId = classId,
                                Sha256 = null,
                                Signature = null,
                                RedactedFields = actionRedacted
                            });
                        }
                        else
                        {
                            actions.Add(new TaskActionRecord
                            {
                                Type = actType,
                                RedactedFields = actionRedacted
                            });
                        }
                    }
                }
            }
        }
        else
        {
            recordPartial = true;
        }

        if (recordPartial)
        {
            anyPartial = true;
        }

        return new ScheduledTaskRecord
        {
            TaskPath = taskPath,
            Name = name,
            Enabled = enabled,
            State = state,
            Principal = principal,
            RunLevel = runLevel,
            Triggers = triggers,
            Actions = actions,
            LastRunAtUtc = lastRunAtUtc,
            NextRunAtUtc = nextRunAtUtc,
            LastResult = lastResult,
            Author = author,
            Description = description,
            RedactedFields = redactedFields.Distinct(StringComparer.Ordinal).ToList(),
            CollectionStatus = recordPartial ? CollectionStatuses.Partial : CollectionStatuses.Complete
        };
    }

    private static string MapTaskState(int state) => state switch
    {
        1 => "Disabled",
        2 => "Queued",
        3 => "Ready",
        4 => "Running",
        _ => "Unknown"
    };

    private static string? FormatComDateUtc(DateTime? dt)
    {
        if (!dt.HasValue || dt.Value.Year <= 1900)
        {
            return null;
        }

        return dt.Value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ");
    }

    private static string? NullIfEmpty(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? TryGetString(Func<string> getter)
    {
        try { return getter(); } catch { return null; }
    }

    private static bool? TryGetBool(Func<bool> getter)
    {
        try { return getter(); } catch { return null; }
    }

    private static int TryGetInt(Func<int> getter)
    {
        try { return getter(); } catch { return 0; }
    }

    private static int? TryGetIntNullable(Func<int> getter)
    {
        try { return getter(); } catch { return null; }
    }

    private static DateTime? TryGetDate(Func<DateTime> getter)
    {
        try { return getter(); } catch { return null; }
    }

    private static void ReleaseIfCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            Marshal.ReleaseComObject(obj);
        }
    }
}
