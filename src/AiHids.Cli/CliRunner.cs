using System.Text.Json;
using AiHids.Analysis;
using AiHids.Collectors;
using AiHids.Core;
using AiHids.Core.Config;
using AiHids.Core.Diff;
using AiHids.Core.Models;
using AiHids.Core.Reports;
using AiHids.Core.Security;
using AiHids.Core.Snapshots;
using AiHids.Install;

namespace AiHids.Cli;

public static class CliRunner
{
    public static int Run(string[] args, TextWriter stdout, TextWriter stderr, IProcessRunner? processRunnerOverride = null)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage(stdout);
            return ExitCodes.Success;
        }

        string command = args[0].Trim().ToLowerInvariant();
        string[] rest = args[1..];
        ParsedArgs parsed = ParseArgs(rest);

        AiHidsPaths paths = AiHidsPaths.Resolve(
            parsed.Get("app-dir"),
            parsed.Get("data-dir"),
            parsed.Get("analysis-dir"));

        string configPath = parsed.Get("config") ?? paths.ConfigFilePath;
        bool jsonOutput = parsed.HasFlag("json");
        IProcessRunner processRunner = processRunnerOverride ?? new SystemProcessRunner();
        var logger = new OperationalLogger(paths.LogsDir);

        try
        {
            return command switch
            {
                "collect" => HandleCollect(parsed, paths, configPath, jsonOutput, processRunner, logger, stdout, stderr),
                "analyze" => HandleAnalyze(parsed, paths, configPath, jsonOutput, processRunner, logger, stdout, stderr),
                "analyze-pending" => HandleAnalyzePending(parsed, paths, configPath, jsonOutput, processRunner, logger, stdout, stderr),
                "status" => HandleStatus(paths, configPath, jsonOutput, processRunner, stdout),
                "diff" => HandleDiff(parsed, paths, configPath, jsonOutput, stdout, stderr),
                "export" => HandleExport(parsed, paths, stdout, stderr),
                "consent" => HandleConsent(parsed, paths, configPath, stdout, stderr),
                "configure" => HandleConfigure(parsed, paths, configPath, stdout, stderr),
                "install" => HandleInstall(parsed, paths, stdout, stderr),
                "uninstall" => HandleUninstall(parsed, paths, stdout, stderr),
                "verify-integrity" => HandleVerifyIntegrity(parsed, paths, configPath, stdout, stderr),
                _ => UnknownCommand(command, stdout, stderr)
            };
        }
        catch (Exception ex)
        {
            logger.Error("CLI", $"Unhandled exception in '{command}': {ex.GetType().Name}: {ex.Message}");
            stderr.WriteLine($"Error: {ex.Message}");
            return command == "collect" ? ExitCodes.CollectionFailed : ExitCodes.AnalysisFailed;
        }
    }

    private static int HandleCollect(
        ParsedArgs parsed,
        AiHidsPaths paths,
        string configPath,
        bool jsonOutput,
        IProcessRunner processRunner,
        OperationalLogger logger,
        TextWriter stdout,
        TextWriter stderr)
    {
        AiHidsConfig config = ConfigStore.LoadOrCreateDefault(configPath, out IReadOnlyList<string> cfgErrors, createIfMissing: true);
        if (cfgErrors.Count > 0)
        {
            stderr.WriteLine("Configuration invalid:");
            foreach (string err in cfgErrors) stderr.WriteLine($"  - {err}");
            return ExitCodes.InvalidConfig;
        }

        var orchestrator = new SystemCollectorOrchestrator();
        CaseDocument doc = orchestrator.Collect(config, paths);

        int exitCode = doc.CollectionStatus switch
        {
            CollectionStatuses.Complete => ExitCodes.Success,
            CollectionStatuses.Partial => ExitCodes.PartialCollection,
            _ => ExitCodes.CollectionFailed
        };

        string? writtenCaseDir = null;
        int deletedByRetention = 0;

        try
        {
            writtenCaseDir = CasePackageStore.WriteAtomicCasePackage(paths.CasesDir, doc, config.MaxCaseMb);

            // Retention cleanup runs only on successful (complete or partial) snapshot persistence.
            if (exitCode is ExitCodes.Success or ExitCodes.PartialCollection)
            {
                deletedByRetention = CasePackageStore.ApplyRetention(paths.CasesDir, config.RetentionDays);
            }
        }
        catch (Exception ex)
        {
            exitCode = ExitCodes.CollectionFailed;
            logger.Error("Collect", $"Failed to persist case {doc.CaseId}: {ex.Message}");
            HealthStore.Save(paths.HealthFilePath, new CollectorHealthRecord
            {
                LastCollectionAtUtc = doc.CollectedAtUtc,
                LastCaseId = doc.CaseId,
                LastStatus = CollectionStatuses.Failed,
                LastExitCode = exitCode,
                LastDurationMs = doc.Collection.DurationMs,
                LastError = ex.Message
            });

            stderr.WriteLine($"Collection failed writing case package: {ex.Message}");
            return exitCode;
        }

        int totalCases = CasePackageStore.ListCases(paths.CasesDir).Count;
        CollectorHealthRecord prevHealth = HealthStore.Load(paths.HealthFilePath);
        HealthStore.Save(paths.HealthFilePath, new CollectorHealthRecord
        {
            LastCollectionAtUtc = doc.CollectedAtUtc,
            LastSuccessAtUtc = exitCode is ExitCodes.Success or ExitCodes.PartialCollection ? doc.CollectedAtUtc : prevHealth.LastSuccessAtUtc,
            LastCaseId = doc.CaseId,
            LastCaseDir = writtenCaseDir,
            LastStatus = doc.CollectionStatus,
            LastExitCode = exitCode,
            LastDurationMs = doc.Collection.DurationMs,
            RetainedCasesCount = totalCases,
            RetentionDeletedCount = deletedByRetention,
            LastError = doc.Collection.Errors.FirstOrDefault()
        });

        logger.Info("Collect", $"case={doc.CaseId} status={doc.CollectionStatus} processes={doc.Processes.Records.Count} services={doc.Services.Records.Count} tasks={doc.ScheduledTasks.Records.Count} registry={doc.RegistryPersistence.Records.Count} retention_deleted={deletedByRetention} duration_ms={doc.Collection.DurationMs}");

        AnalysisExecutionResult? analysisResult = null;
        if (parsed.HasFlag("analyze-if-consented") && config.Analysis.Enabled && config.Analysis.UploadConsent)
        {
            var runner = new CodexRunner(processRunner, logger);
            analysisResult = runner.AnalyzeCase(writtenCaseDir, config, paths);
        }

        if (jsonOutput)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                case_id = doc.CaseId,
                case_dir = writtenCaseDir,
                collection_status = doc.CollectionStatus,
                exit_code = exitCode,
                counts = new
                {
                    processes = doc.Processes.Records.Count,
                    services = doc.Services.Records.Count,
                    scheduled_tasks = doc.ScheduledTasks.Records.Count,
                    registry_persistence = doc.RegistryPersistence.Records.Count
                },
                retention_deleted = deletedByRetention,
                analysis = analysisResult
            }, AiHidsConstants.JsonOptions));
        }
        else
        {
            stdout.WriteLine($"Case ID:       {doc.CaseId}");
            stdout.WriteLine($"Status:        {doc.CollectionStatus} (exit {exitCode})");
            stdout.WriteLine($"Directory:     {writtenCaseDir}");
            stdout.WriteLine($"Counts:        processes={doc.Processes.Records.Count}, services={doc.Services.Records.Count}, tasks={doc.ScheduledTasks.Records.Count}, registry={doc.RegistryPersistence.Records.Count}");
            stdout.WriteLine($"Retention:     deleted {deletedByRetention} expired case(s); {totalCases} total retained");
            if (doc.Collection.Errors.Count > 0)
            {
                stdout.WriteLine($"Module notes:  {doc.Collection.Errors.Count} error/warning(s) recorded in case.md");
            }
            if (analysisResult is not null)
            {
                stdout.WriteLine($"Analysis:      {analysisResult.State} ({analysisResult.Message})");
            }
        }

        return exitCode;
    }

    private static int HandleAnalyze(
        ParsedArgs parsed,
        AiHidsPaths paths,
        string configPath,
        bool jsonOutput,
        IProcessRunner processRunner,
        OperationalLogger logger,
        TextWriter stdout,
        TextWriter stderr)
    {
        if (parsed.Positionals.Count < 1)
        {
            stderr.WriteLine("Usage: ai-hids analyze <case-dir> [options]");
            return ExitCodes.InvalidConfig;
        }

        AiHidsConfig config = ConfigStore.LoadOrCreateDefault(configPath, out IReadOnlyList<string> cfgErrors, createIfMissing: false);
        if (cfgErrors.Count > 0)
        {
            stderr.WriteLine("Configuration invalid:");
            foreach (string err in cfgErrors) stderr.WriteLine($"  - {err}");
            return ExitCodes.InvalidConfig;
        }

        string targetCase = ResolveCasePath(parsed.Positionals[0], paths.CasesDir);
        bool dryRun = parsed.HasFlag("dry-run");
        bool comparePrev = parsed.HasFlag("compare-previous");
        string? prevCase = parsed.Get("previous-case");

        var runner = new CodexRunner(processRunner, logger);
        AnalysisExecutionResult res = runner.AnalyzeCase(
            targetCase,
            config,
            paths,
            comparePreviousOverride: comparePrev,
            previousCaseDirOverride: prevCase,
            dryRunPayloadOnly: dryRun,
            allowWithoutEnabledFlag: true);

        if (jsonOutput)
        {
            stdout.WriteLine(JsonSerializer.Serialize(res, AiHidsConstants.JsonOptions));
        }
        else
        {
            stdout.WriteLine($"Case ID:       {res.CaseId ?? "(unknown)"}");
            stdout.WriteLine($"State:         {res.State}");
            stdout.WriteLine($"Output Dir:    {res.AnalysisOutputDir ?? "(none)"}");
            stdout.WriteLine($"Message:       {res.Message}");
            if (res.Report is not null)
            {
                stdout.WriteLine($"Assessment:    {res.Report.OverallAssessment}");
                stdout.WriteLine($"Findings:      {res.Report.Findings.Count}");
            }
        }

        return res.ExitCode;
    }

    private static int HandleAnalyzePending(
        ParsedArgs parsed,
        AiHidsPaths paths,
        string configPath,
        bool jsonOutput,
        IProcessRunner processRunner,
        OperationalLogger logger,
        TextWriter stdout,
        TextWriter stderr)
    {
        AiHidsConfig config = ConfigStore.LoadOrCreateDefault(configPath, out IReadOnlyList<string> cfgErrors, createIfMissing: false);
        if (cfgErrors.Count > 0)
        {
            stderr.WriteLine("Configuration invalid:");
            foreach (string err in cfgErrors) stderr.WriteLine($"  - {err}");
            return ExitCodes.InvalidConfig;
        }

        if (!config.Analysis.Enabled || !config.Analysis.UploadConsent)
        {
            string msg = "Automatic analysis is not enabled or upload_consent is false. Skipping pending queue.";
            if (jsonOutput)
            {
                stdout.WriteLine(JsonSerializer.Serialize(new { skipped = true, reason = msg }, AiHidsConstants.JsonOptions));
            }
            else
            {
                stdout.WriteLine(msg);
            }
            return ExitCodes.Success;
        }

        int maxCases = int.TryParse(parsed.Get("max"), out int m) && m > 0 ? m : 5;
        PendingAnalysisRunSummary summary = AnalysisQueueManager.ProcessPending(config, paths, processRunner, logger, maxCases);

        if (jsonOutput)
        {
            stdout.WriteLine(JsonSerializer.Serialize(summary, AiHidsConstants.JsonOptions));
        }
        else
        {
            stdout.WriteLine($"Processed:     {summary.Processed}");
            stdout.WriteLine($"Succeeded:     {summary.Succeeded}");
            stdout.WriteLine($"Pending/Fail:  {summary.FailedOrPending}");
            foreach (AnalysisExecutionResult r in summary.Results)
            {
                stdout.WriteLine($"  - {r.CaseId}: {r.State} ({r.Message})");
            }
        }

        return summary.ExitCode;
    }

    private static int HandleStatus(
        AiHidsPaths paths,
        string configPath,
        bool jsonOutput,
        IProcessRunner processRunner,
        TextWriter stdout)
    {
        AiHidsConfig config = ConfigStore.LoadOrCreateDefault(configPath, out IReadOnlyList<string> cfgErrors, createIfMissing: false);
        CollectorHealthRecord health = HealthStore.Load(paths.HealthFilePath);
        IReadOnlyList<QueueItemSummary> queue = AnalysisQueueManager.GetQueueSnapshot(paths);
        VendorVerificationResult vendor = VendorCodexVerifier.VerifyVendorDirectory(paths);

        (bool isLoggedIn, string loginStatus) = vendor.IsValid && vendor.CodexExePath is not null
            ? VendorCodexVerifier.CheckLoginStatus(vendor.CodexExePath, processRunner, Path.GetTempPath())
            : (false, "Bundled Codex CLI not verified");

        IReadOnlyList<ScheduledTaskStatusSummary> tasks = TaskSchedulerManager.GetTaskStatuses();

        if (jsonOutput)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                paths,
                config_valid = cfgErrors.Count == 0,
                config_errors = cfgErrors,
                config,
                health,
                vendor = new { vendor.IsValid, vendor.CodexVersion, vendor.Errors },
                codex_auth = new { logged_in = isLoggedIn, status = loginStatus },
                scheduled_tasks = tasks,
                cases_total = queue.Count,
                cases_completed = queue.Count(q => q.AnalysisState == "completed"),
                cases_pending = queue.Count(q => q.AnalysisState != "completed")
            }, AiHidsConstants.JsonOptions));
        }
        else
        {
            stdout.WriteLine("=== AI-HIDS Status ===");
            stdout.WriteLine($"AppDir:         {paths.AppDir}");
            stdout.WriteLine($"DataDir:        {paths.DataDir}");
            stdout.WriteLine($"AnalysisDir:    {paths.AnalysisDir}");
            stdout.WriteLine($"Config valid:   {cfgErrors.Count == 0}");
            stdout.WriteLine($"Last collect:   {health.LastCollectionAtUtc ?? "never"} (status={health.LastStatus ?? "none"}, exit={health.LastExitCode?.ToString() ?? "-"})");
            stdout.WriteLine($"Last case:      {health.LastCaseId ?? "-"}");
            stdout.WriteLine($"Cases stored:   {queue.Count} (analyzed={queue.Count(q => q.AnalysisState == "completed")}, pending/other={queue.Count(q => q.AnalysisState != "completed")})");
            stdout.WriteLine($"Bundled Codex:  {(vendor.IsValid ? $"OK v{vendor.CodexVersion}" : "INVALID (" + string.Join("; ", vendor.Errors) + ")")}");
            stdout.WriteLine($"Codex Login:    {(isLoggedIn ? "Logged in" : "Not logged in")} ({loginStatus})");
            stdout.WriteLine($"Analysis mode:  enabled={config.Analysis.Enabled}, upload_consent={config.Analysis.UploadConsent}, sandbox={config.Analysis.Sandbox}");
            foreach (ScheduledTaskStatusSummary t in tasks)
            {
                stdout.WriteLine($"Task {t.TaskPath}: {(t.Exists ? $"exists enabled={t.Enabled} state={t.State} principal={t.Principal}" : "not registered")}");
            }
        }

        return cfgErrors.Count == 0 ? ExitCodes.Success : ExitCodes.InvalidConfig;
    }

    private static int HandleDiff(
        ParsedArgs parsed,
        AiHidsPaths paths,
        string configPath,
        bool jsonOutput,
        TextWriter stdout,
        TextWriter stderr)
    {
        if (parsed.Positionals.Count < 2)
        {
            stderr.WriteLine("Usage: ai-hids diff <older-case-dir> <newer-case-dir> [--output <path>] [--json]");
            return ExitCodes.InvalidConfig;
        }

        AiHidsConfig config = ConfigStore.LoadOrCreateDefault(configPath, out _, createIfMissing: false);
        int maxMb = int.TryParse(parsed.Get("max-case-mb"), out int m) && m > 0 ? m : config.MaxCaseMb;

        string olderDir = ResolveCasePath(parsed.Positionals[0], paths.CasesDir);
        string newerDir = ResolveCasePath(parsed.Positionals[1], paths.CasesDir);

        CaseValidationResult olderVal = CasePackageValidator.ValidateCaseDirectory(olderDir, maxMb);
        CaseValidationResult newerVal = CasePackageValidator.ValidateCaseDirectory(newerDir, maxMb);

        if (!olderVal.IsValid || olderVal.Document is null)
        {
            stderr.WriteLine($"Older case validation failed: {string.Join("; ", olderVal.Errors)}");
            return ExitCodes.IntegrityFailed;
        }

        if (!newerVal.IsValid || newerVal.Document is null)
        {
            stderr.WriteLine($"Newer case validation failed: {string.Join("; ", newerVal.Errors)}");
            return ExitCodes.IntegrityFailed;
        }

        SnapshotDiffReport diff = SnapshotDiffEngine.Compare(olderVal.Document, newerVal.Document);
        string? outputFile = parsed.Get("output");
        if (!string.IsNullOrWhiteSpace(outputFile))
        {
            string content = jsonOutput
                ? JsonSerializer.Serialize(diff, AiHidsConstants.JsonOptions) + Environment.NewLine
                : SnapshotDiffEngine.RenderMarkdown(diff);
            File.WriteAllText(outputFile, content, HashingHelper.Utf8NoBom);
        }

        if (jsonOutput)
        {
            stdout.WriteLine(JsonSerializer.Serialize(diff, AiHidsConstants.JsonOptions));
        }
        else
        {
            stdout.WriteLine(SnapshotDiffEngine.RenderMarkdown(diff));
        }

        return ExitCodes.Success;
    }

    private static int HandleExport(ParsedArgs parsed, AiHidsPaths paths, TextWriter stdout, TextWriter stderr)
    {
        if (parsed.Positionals.Count < 1)
        {
            stderr.WriteLine("Usage: ai-hids export <case-id-or-dir> --out <path.md|path.zip> [--include-case]");
            return ExitCodes.InvalidConfig;
        }

        string? outPath = parsed.Get("out");
        if (string.IsNullOrWhiteSpace(outPath))
        {
            stderr.WriteLine("--out <path> is required.");
            return ExitCodes.InvalidConfig;
        }

        string target = parsed.Positionals[0];
        string caseDir = ResolveCasePath(target, paths.CasesDir);
        string caseId = target;
        if (Directory.Exists(caseDir))
        {
            CaseValidationResult val = CasePackageValidator.ValidateCaseDirectory(caseDir, 500);
            if (val.Manifest is not null && !string.IsNullOrWhiteSpace(val.Manifest.CaseId))
            {
                caseId = val.Manifest.CaseId;
            }
        }

        string analysisDir = paths.GetCaseAnalysisDir(caseId);
        bool includeCase = parsed.HasFlag("include-case");
        bool includeAnalysis = !parsed.HasFlag("no-analysis");
        bool includeDiff = !parsed.HasFlag("no-diff");

        string exported = ReportExporter.ExportCaseBundle(outPath, caseDir, analysisDir, includeCase, includeAnalysis, includeDiff);
        stdout.WriteLine($"Exported report to: {exported}");
        return ExitCodes.Success;
    }

    private static int HandleConsent(
        ParsedArgs parsed,
        AiHidsPaths paths,
        string configPath,
        TextWriter stdout,
        TextWriter stderr)
    {
        AiHidsConfig config = ConfigStore.LoadOrCreateDefault(configPath, out IReadOnlyList<string> errors, createIfMissing: true);
        if (errors.Count > 0)
        {
            stderr.WriteLine("Configuration invalid: " + string.Join("; ", errors));
            return ExitCodes.InvalidConfig;
        }

        if (parsed.HasFlag("show-fields") || (!parsed.HasFlag("grant-consent") && !parsed.HasFlag("revoke")))
        {
            stdout.WriteLine("=== AI-HIDS Informace o odesílání dat do OpenAI (Codex CLI) ===");
            stdout.WriteLine("Obsah snímku (case.md) je předáván lokálně spouštěným `codex exec` vzdálenému modelu OpenAI.");
            stdout.WriteLine("AI-HIDS neprovozuje žádný vlastní server ani nesbírá tokeny přihlášení OpenAI.");
            stdout.WriteLine($"Aktuální stav: upload_consent={config.Analysis.UploadConsent}, analysis.enabled={config.Analysis.Enabled}");
            stdout.WriteLine();
            foreach (FieldDisclosureItem item in Redactor.GetFieldDisclosureSummary(config))
            {
                stdout.WriteLine($"- [{item.Section}] {item.Field}: {item.TransmittedState} | {item.RedactionRule}");
            }
            stdout.WriteLine();
        }

        if (parsed.HasFlag("grant-consent"))
        {
            config.Analysis.UploadConsent = true;
            config.Analysis.UploadConsentAtUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
            config.Analysis.UploadConsentBy = Environment.UserName;
            bool enableAnalysis = !parsed.TryGetBool("enable-analysis", out bool en) || en;
            config.Analysis.Enabled = enableAnalysis;
            ConfigStore.Save(configPath, config);
            stdout.WriteLine($"Consent granted (upload_consent=true, analysis.enabled={config.Analysis.Enabled}).");
        }
        else if (parsed.HasFlag("revoke"))
        {
            config.Analysis.UploadConsent = false;
            config.Analysis.Enabled = false;
            ConfigStore.Save(configPath, config);
            stdout.WriteLine("Consent revoked (upload_consent=false, analysis.enabled=false).");
        }

        return ExitCodes.Success;
    }

    private static int HandleConfigure(
        ParsedArgs parsed,
        AiHidsPaths paths,
        string configPath,
        TextWriter stdout,
        TextWriter stderr)
    {
        AiHidsConfig config = ConfigStore.LoadOrCreateDefault(configPath, out _, createIfMissing: true);

        if (int.TryParse(parsed.Get("interval-minutes"), out int interval)) config.IntervalMinutes = interval;
        if (parsed.TryGetBool("collect-on-startup", out bool startup)) config.CollectOnStartup = startup;
        if (parsed.TryGetBool("collect-command-line", out bool cmdLine)) config.CollectCommandLine = cmdLine;
        if (parsed.TryGetBool("collect-user-hives", out bool userHives)) config.CollectUserHives = userHives;
        if (parsed.TryGetBool("hash-files", out bool hashFiles)) config.HashFiles = hashFiles;
        if (parsed.TryGetBool("verify-signatures", out bool verifySig)) config.VerifySignatures = verifySig;
        if (int.TryParse(parsed.Get("retention-days"), out int retDays)) config.RetentionDays = retDays;
        if (int.TryParse(parsed.Get("max-case-mb"), out int maxCaseMb)) config.MaxCaseMb = maxCaseMb;
        if (int.TryParse(parsed.Get("max-collection-minutes"), out int maxColMin)) config.MaxCollectionMinutes = maxColMin;
        if (parsed.TryGetBool("redact-hostname", out bool redactHost)) config.RedactHostname = redactHost;
        if (parsed.Get("hostname-label") is string hostLabel) config.HostnameLabel = hostLabel;
        if (parsed.TryGetBool("redact-usernames", out bool redactUser)) config.RedactUsernames = redactUser;
        if (parsed.TryGetBool("compare-previous", out bool cmpPrev)) config.Analysis.ComparePrevious = cmpPrev;
        if (parsed.Get("model") is string model) config.Analysis.Model = string.IsNullOrWhiteSpace(model) ? null : model;
        if (int.TryParse(parsed.Get("max-payload-kb"), out int maxPayloadKb)) config.Analysis.MaxPayloadKb = maxPayloadKb;
        if (parsed.TryGetBool("analysis-enabled", out bool anEnabled)) config.Analysis.Enabled = anEnabled;

        IReadOnlyList<string> errors = ConfigValidator.Validate(config);
        if (errors.Count > 0)
        {
            stderr.WriteLine("Invalid configuration:");
            foreach (string err in errors) stderr.WriteLine($"  - {err}");
            return ExitCodes.InvalidConfig;
        }

        ConfigStore.Save(configPath, config);
        stdout.WriteLine($"Configuration saved and validated at '{configPath}'.");
        return ExitCodes.Success;
    }

    private static int HandleInstall(ParsedArgs parsed, AiHidsPaths paths, TextWriter stdout, TextWriter stderr)
    {
        string codexUser = parsed.Get("user") ?? InstallerService.GetCurrentUserAccountName();
        string collectorAccount = parsed.Get("collector-account") ?? "LocalService";
        string? codexSource = parsed.Get("codex-source");
        string? binSource = parsed.Get("source-dir");

        InstallResult res = InstallerService.Install(new InstallOptions(
            paths,
            binSource,
            codexSource,
            codexUser,
            collectorAccount,
            RegisterScheduledTasks: !parsed.HasFlag("no-tasks"),
            EnableTrayAutostart: parsed.HasFlag("enable-tray-autostart"),
            AllowOnBatteries: parsed.HasFlag("allow-batteries")));

        foreach (string line in res.Details)
        {
            stdout.WriteLine($"  - {line}");
        }

        if (!res.Success)
        {
            stderr.WriteLine(res.Message);
        }
        else
        {
            stdout.WriteLine(res.Message);
        }

        return res.ExitCode;
    }

    private static int HandleUninstall(ParsedArgs parsed, AiHidsPaths paths, TextWriter stdout, TextWriter stderr)
    {
        bool purgeData = parsed.HasFlag("purge-data");
        InstallResult res = InstallerService.Uninstall(paths, purgeData);
        foreach (string line in res.Details)
        {
            stdout.WriteLine($"  - {line}");
        }
        stdout.WriteLine(res.Message);
        return res.ExitCode;
    }

    private static int HandleVerifyIntegrity(ParsedArgs parsed, AiHidsPaths paths, string configPath, TextWriter stdout, TextWriter stderr)
    {
        if (parsed.Positionals.Count > 0)
        {
            AiHidsConfig config = ConfigStore.LoadOrCreateDefault(configPath, out _, createIfMissing: false);
            string caseDir = ResolveCasePath(parsed.Positionals[0], paths.CasesDir);
            CaseValidationResult val = CasePackageValidator.ValidateCaseDirectory(caseDir, config.MaxCaseMb);
            if (!val.IsValid)
            {
                stderr.WriteLine("Case integrity FAILED:");
                foreach (string e in val.Errors) stderr.WriteLine($"  - {e}");
                return ExitCodes.IntegrityFailed;
            }
            stdout.WriteLine($"Case '{val.Manifest?.CaseId}' integrity OK (SHA-256 verified for case.md and all sections).");
            return ExitCodes.Success;
        }

        VendorVerificationResult vendor = VendorCodexVerifier.VerifyVendorDirectory(paths);
        if (!vendor.IsValid)
        {
            stderr.WriteLine("Bundled Codex CLI integrity FAILED:");
            foreach (string e in vendor.Errors) stderr.WriteLine($"  - {e}");
            return ExitCodes.IntegrityFailed;
        }

        stdout.WriteLine($"Bundled Codex CLI v{vendor.CodexVersion} integrity OK.");
        return ExitCodes.Success;
    }

    private static string ResolveCasePath(string input, string casesRootDir)
    {
        if (Directory.Exists(input))
        {
            return Path.GetFullPath(input);
        }

        string directChild = Path.Combine(casesRootDir, input);
        if (Directory.Exists(directChild))
        {
            return directChild;
        }

        IReadOnlyList<StoredCaseSummary> cases = CasePackageStore.ListCases(casesRootDir);
        StoredCaseSummary? match = cases.FirstOrDefault(c =>
            string.Equals(c.CaseId, input, StringComparison.OrdinalIgnoreCase) ||
            c.CaseDirName.EndsWith("_" + input, StringComparison.OrdinalIgnoreCase));

        return match?.CaseDirPath ?? Path.GetFullPath(input);
    }

    private static int UnknownCommand(string cmd, TextWriter stdout, TextWriter stderr)
    {
        stderr.WriteLine($"Unknown command '{cmd}'.");
        PrintUsage(stdout);
        return ExitCodes.InvalidConfig;
    }

    private static void PrintUsage(TextWriter stdout)
    {
        stdout.WriteLine("""
AI-HIDS - Read-only Windows 11 Host Intrusion Detection Snapshot & Codex CLI Triage

Commands:
  ai-hids collect [--analyze-if-consented] [--json]
  ai-hids analyze <case-dir-or-id> [--compare-previous] [--dry-run] [--json]
  ai-hids analyze-pending [--max <n>] [--json]
  ai-hids status [--json]
  ai-hids diff <older-case> <newer-case> [--output <file>] [--json]
  ai-hids export <case-id-or-dir> --out <file.md|file.zip> [--include-case]
  ai-hids consent [--show-fields] [--grant-consent] [--revoke]
  ai-hids configure [--interval-minutes <n>] [--collect-command-line <bool>] ...
  ai-hids install [--codex-source <dir>] [--user <DOMAIN\User>] [--collector-account <LocalService|System>]
  ai-hids uninstall [--purge-data]
  ai-hids verify-integrity [<case-dir-or-id>]

Exit codes:
  0   Success (complete)
  10  Partial collection
  20  Collection failed
  30  Analysis / Codex CLI / API failed
  40  Invalid configuration
  50  Package / binary integrity check failed
""");
    }

    private sealed class ParsedArgs
    {
        public List<string> Positionals { get; } = [];
        public Dictionary<string, string> Options { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Flags { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string? Get(string key) => Options.TryGetValue(key, out string? v) ? v : null;
        public bool HasFlag(string key) => Flags.Contains(key) || Options.ContainsKey(key);

        public bool TryGetBool(string key, out bool value)
        {
            if (Options.TryGetValue(key, out string? raw) && bool.TryParse(raw, out bool b))
            {
                value = b;
                return true;
            }
            value = false;
            return false;
        }
    }

    private static ParsedArgs ParseArgs(string[] args)
    {
        var parsed = new ParsedArgs();
        for (int i = 0; i < args.Length; i++)
        {
            string token = args[i];
            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                string name = token[2..];
                int eq = name.IndexOf('=');
                if (eq > 0)
                {
                    parsed.Options[name[..eq]] = name[(eq + 1)..];
                }
                else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    // Boolean flags like --json or --dry-run take no value unless followed by true/false.
                    if (name is "json" or "dry-run" or "compare-previous" or "analyze-if-consented" or "include-case"
                        or "no-analysis" or "no-diff" or "show-fields" or "grant-consent" or "revoke"
                        or "no-tasks" or "enable-tray-autostart" or "allow-batteries" or "purge-data")
                    {
                        parsed.Flags.Add(name);
                    }
                    else
                    {
                        parsed.Options[name] = args[++i];
                    }
                }
                else
                {
                    parsed.Flags.Add(name);
                }
            }
            else
            {
                parsed.Positionals.Add(token);
            }
        }
        return parsed;
    }
}
