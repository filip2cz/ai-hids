using System.Diagnostics;
using System.Text.Json;
using AiHids.Core;
using AiHids.Core.Config;
using AiHids.Core.Diff;
using AiHids.Core.Models;
using AiHids.Core.Reports;
using AiHids.Core.Security;
using AiHids.Core.Snapshots;

namespace AiHids.Analysis;

public sealed record AnalysisExecutionResult(
    int ExitCode,
    string State,
    string? Message,
    string? CaseId,
    string? AnalysisOutputDir,
    AnalysisReport? Report);

public sealed class CodexRunner
{
    private readonly IProcessRunner _processRunner;
    private readonly OperationalLogger _logger;

    public CodexRunner(IProcessRunner processRunner, OperationalLogger logger)
    {
        _processRunner = processRunner;
        _logger = logger;
    }

    public AnalysisExecutionResult AnalyzeCase(
        string caseDirPath,
        AiHidsConfig config,
        AiHidsPaths paths,
        bool comparePreviousOverride = false,
        string? previousCaseDirOverride = null,
        bool dryRunPayloadOnly = false,
        bool allowWithoutEnabledFlag = false)
    {
        var sw = Stopwatch.StartNew();

        // 1. Validate case directory integrity (manifest + SHA-256 of case.md & every section + size limit).
        CaseValidationResult validation = CasePackageValidator.ValidateCaseDirectory(caseDirPath, config.MaxCaseMb);
        if (!validation.IsValid || validation.Document is null || validation.CaseMarkdownText is null)
        {
            string errMsg = $"Case package integrity validation failed: {string.Join("; ", validation.Errors)}";
            _logger.Error("CodexRunner", errMsg);
            return new AnalysisExecutionResult(ExitCodes.IntegrityFailed, "integrity_failed", errMsg, validation.Manifest?.CaseId, null, null);
        }

        CaseDocument doc = validation.Document;
        string caseAnalysisDir = paths.GetCaseAnalysisDir(doc.CaseId);
        Directory.CreateDirectory(caseAnalysisDir);

        // 2. Enforce explicit consent gate unless previewing dry-run payload locally.
        if (!dryRunPayloadOnly)
        {
            if (!config.Analysis.UploadConsent || (!config.Analysis.Enabled && !allowWithoutEnabledFlag))
            {
                string reason = !config.Analysis.UploadConsent
                    ? "OpenAI upload consent (analysis.upload_consent) has not been granted."
                    : "Automatic analysis is disabled (analysis.enabled=false).";
                SaveStatus(caseAnalysisDir, doc, "skipped_no_consent", 0, reason, null, config.Analysis.Model, 0, sw.ElapsedMilliseconds, null);
                return new AnalysisExecutionResult(ExitCodes.AnalysisFailed, "skipped_no_consent", reason, doc.CaseId, caseAnalysisDir, null);
            }
        }

        // 3. Optional comparison with previous validated snapshot.
        string? diffMarkdown = null;
        if (config.Analysis.ComparePrevious || comparePreviousOverride)
        {
            (string? diffMd, SnapshotDiffReport? diffObj) = TryBuildPreviousDiff(caseDirPath, doc, paths.CasesDir, config.MaxCaseMb, previousCaseDirOverride);
            diffMarkdown = diffMd;
            if (diffObj is not null && diffMd is not null)
            {
                File.WriteAllText(Path.Combine(caseAnalysisDir, "diff.json"), JsonSerializer.Serialize(diffObj, AiHidsConstants.JsonOptions) + Environment.NewLine, HashingHelper.Utf8NoBom);
                File.WriteAllText(Path.Combine(caseAnalysisDir, "diff.md"), diffMd, HashingHelper.Utf8NoBom);
            }
        }

        // 4. Split into bounded parts (never silent truncation) and store exact audit copy of sent payload(s).
        IReadOnlyList<PayloadPart> parts = PayloadSplitter.BuildPayloadParts(doc, validation.CaseMarkdownText, config.Analysis.MaxPayloadKb, diffMarkdown);
        SavePayloadAuditCopy(caseAnalysisDir, parts);

        if (dryRunPayloadOnly)
        {
            return new AnalysisExecutionResult(ExitCodes.Success, "dry_run_ready", $"Saved {parts.Count} payload preview part(s) to '{caseAnalysisDir}'.", doc.CaseId, caseAnalysisDir, null);
        }

        // 5. Verify bundled Codex CLI integrity (SHA-256 and pinned version).
        VendorVerificationResult vendorCheck = VendorCodexVerifier.VerifyVendorDirectory(paths);
        if (!vendorCheck.IsValid || vendorCheck.CodexExePath is null)
        {
            string vendorErr = $"Bundled Codex CLI verification failed: {string.Join("; ", vendorCheck.Errors)}";
            _logger.Error("CodexRunner", vendorErr);
            SaveStatus(caseAnalysisDir, doc, "analysis_failed", 1, vendorErr, vendorCheck.CodexVersion, config.Analysis.Model, parts.Count, sw.ElapsedMilliseconds, null);
            return new AnalysisExecutionResult(ExitCodes.IntegrityFailed, "analysis_failed", vendorErr, doc.CaseId, caseAnalysisDir, null);
        }

        // 6. Create isolated temporary workspace containing ONLY schema/input (never raw cases or user files).
        string isolatedWorkDir = Path.Combine(Path.GetTempPath(), $"ai-hids-codex-{Guid.NewGuid():N}");
        Directory.CreateDirectory(isolatedWorkDir);

        try
        {
            (bool flagsSupported, string? detectedVersion, string? flagErr) = VendorCodexVerifier.VerifyCliSecurityFlags(
                vendorCheck.CodexExePath, _processRunner, isolatedWorkDir);

            if (!flagsSupported)
            {
                string err = flagErr ?? "Codex CLI security flag verification failed.";
                _logger.Error("CodexRunner", err);
                SaveStatus(caseAnalysisDir, doc, "analysis_failed", 1, err, detectedVersion ?? vendorCheck.CodexVersion, config.Analysis.Model, parts.Count, sw.ElapsedMilliseconds, null);
                return new AnalysisExecutionResult(ExitCodes.AnalysisFailed, "analysis_failed", err, doc.CaseId, caseAnalysisDir, null);
            }

            (bool isLoggedIn, string loginMsg) = VendorCodexVerifier.CheckLoginStatus(
                vendorCheck.CodexExePath, _processRunner, isolatedWorkDir);

            if (!isLoggedIn)
            {
                string pendingMsg = $"Codex CLI is not authenticated ({loginMsg}). Case remains queued as analysis_pending.";
                _logger.Warn("CodexRunner", $"Case {doc.CaseId}: {pendingMsg}");
                SaveStatus(caseAnalysisDir, doc, "analysis_pending", 0, pendingMsg, detectedVersion ?? vendorCheck.CodexVersion, config.Analysis.Model, parts.Count, sw.ElapsedMilliseconds, null);
                return new AnalysisExecutionResult(ExitCodes.AnalysisFailed, "analysis_pending", pendingMsg, doc.CaseId, caseAnalysisDir, null);
            }

            string schemaPath = Path.Combine(isolatedWorkDir, "analysis-schema.json");
            File.WriteAllText(schemaPath, AnalysisSchema.JsonSchemaText, HashingHelper.Utf8NoBom);

            var partReports = new List<AnalysisReport>(parts.Count);
            int attempts = 0;

            foreach (PayloadPart part in parts)
            {
                attempts++;
                string outputPath = Path.Combine(isolatedWorkDir, $"last-message-part-{part.PartNumber}.json");
                string prompt = CodexPromptBuilder.BuildAnalysisPrompt(part, doc.CaseId);

                (bool ok, AnalysisReport? report, string? rawOutput, IReadOnlyList<string> errors) = RunSingleCodexAttempt(
                    vendorCheck.CodexExePath,
                    isolatedWorkDir,
                    schemaPath,
                    outputPath,
                    prompt,
                    doc.CaseId,
                    config);

                if (!ok)
                {
                    // Allow at most 1 repair attempt with the exact same read-only sandbox & schema constraints.
                    attempts++;
                    string repairOutputPath = Path.Combine(isolatedWorkDir, $"last-message-repair-{part.PartNumber}.json");
                    string repairPrompt = CodexPromptBuilder.BuildRepairPrompt(part, doc.CaseId, rawOutput ?? string.Empty, errors);

                    (ok, report, _, IReadOnlyList<string> repairErrors) = RunSingleCodexAttempt(
                        vendorCheck.CodexExePath,
                        isolatedWorkDir,
                        schemaPath,
                        repairOutputPath,
                        repairPrompt,
                        doc.CaseId,
                        config);

                    if (!ok)
                    {
                        string failReason = $"Analysis failed on part {part.PartNumber}/{part.TotalParts}: {string.Join("; ", repairErrors)}";
                        _logger.Error("CodexRunner", $"Case {doc.CaseId}: {failReason}");
                        SaveStatus(caseAnalysisDir, doc, "analysis_failed", attempts, failReason, detectedVersion ?? vendorCheck.CodexVersion, config.Analysis.Model, parts.Count, sw.ElapsedMilliseconds, null);
                        return new AnalysisExecutionResult(ExitCodes.AnalysisFailed, "analysis_failed", failReason, doc.CaseId, caseAnalysisDir, null);
                    }
                }

                partReports.Add(report!);
            }

            AnalysisReport finalReport = CodexPromptBuilder.MergePartReports(doc.CaseId, partReports);
            sw.Stop();

            var statusRecord = new AnalysisStatusRecord
            {
                CaseId = doc.CaseId,
                CaseDirName = doc.CaseDirName,
                State = "completed",
                UpdatedAtUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                AttemptCount = attempts,
                LastError = null,
                CodexVersion = detectedVersion ?? vendorCheck.CodexVersion,
                Model = config.Analysis.Model,
                PartCount = parts.Count,
                DurationMs = sw.ElapsedMilliseconds,
                OverallAssessment = finalReport.OverallAssessment,
                FindingsCount = finalReport.Findings.Count
            };

            string analysisJson = JsonSerializer.Serialize(finalReport, AiHidsConstants.JsonOptions) + Environment.NewLine;
            string analysisMd = ReportRenderer.RenderAnalysisMarkdown(finalReport, statusRecord);

            WriteAtomicText(Path.Combine(caseAnalysisDir, "analysis.json"), analysisJson);
            WriteAtomicText(Path.Combine(caseAnalysisDir, "analysis.md"), analysisMd);
            WriteAtomicText(Path.Combine(caseAnalysisDir, "analysis-status.json"), JsonSerializer.Serialize(statusRecord, AiHidsConstants.JsonOptions) + Environment.NewLine);

            _logger.Info("CodexRunner", $"Case {doc.CaseId} analyzed successfully: assessment={finalReport.OverallAssessment}, findings={finalReport.Findings.Count}, parts={parts.Count}, duration_ms={sw.ElapsedMilliseconds}");
            return new AnalysisExecutionResult(ExitCodes.Success, "completed", "Analysis completed.", doc.CaseId, caseAnalysisDir, finalReport);
        }
        finally
        {
            try
            {
                if (Directory.Exists(isolatedWorkDir))
                {
                    Directory.Delete(isolatedWorkDir, recursive: true);
                }
            }
            catch
            {
                // Ignore temp cleanup failures.
            }
        }
    }

    private (bool Success, AnalysisReport? Report, string? RawOutput, IReadOnlyList<string> Errors) RunSingleCodexAttempt(
        string codexExePath,
        string isolatedWorkDir,
        string schemaPath,
        string outputPath,
        string promptStdin,
        string expectedCaseId,
        AiHidsConfig config)
    {
        var args = new List<string>
        {
            "exec",
            "--sandbox", "read-only",
            "--skip-git-repo-check",
            "--color", "never",
            "--output-schema", schemaPath,
            "--output-last-message", outputPath,
            "-C", isolatedWorkDir
        };

        if (config.Analysis.EphemeralSessions)
        {
            args.Add("--ephemeral");
        }

        if (!string.IsNullOrWhiteSpace(config.Analysis.Model))
        {
            args.Add("--model");
            args.Add(config.Analysis.Model);
        }

        args.Add("-");

        ProcessExecutionResult execRes = _processRunner.Run(new ProcessExecutionRequest(
            codexExePath,
            args,
            isolatedWorkDir,
            promptStdin,
            config.Analysis.TimeoutSeconds * 1000));

        if (execRes.TimedOut)
        {
            return (false, null, null, [$"codex exec timed out after {config.Analysis.TimeoutSeconds}s."]);
        }

        if (execRes.ExitCode != 0)
        {
            string stderrSnippet = string.IsNullOrWhiteSpace(execRes.StandardError)
                ? execRes.StandardOutput
                : execRes.StandardError;
            if (stderrSnippet.Length > 500) stderrSnippet = stderrSnippet[..500];
            return (false, null, null, [$"codex exec exited with code {execRes.ExitCode}: {stderrSnippet.Trim()}"]);
        }

        if (!File.Exists(outputPath))
        {
            return (false, null, null, ["codex exec succeeded but did not write --output-last-message file."]);
        }

        string rawJson = File.ReadAllText(outputPath, HashingHelper.Utf8NoBom);
        AnalysisValidationResult validated = AnalysisReportValidator.Validate(rawJson, expectedCaseId);
        return validated.IsValid
            ? (true, validated.Report, rawJson, [])
            : (false, null, rawJson, validated.Errors);
    }

    private static void SavePayloadAuditCopy(string caseAnalysisDir, IReadOnlyList<PayloadPart> parts)
    {
        if (parts.Count == 1)
        {
            WriteAtomicText(Path.Combine(caseAnalysisDir, "payload-sent.txt"), parts[0].Content);
        }
        else
        {
            foreach (PayloadPart p in parts)
            {
                WriteAtomicText(Path.Combine(caseAnalysisDir, $"payload-sent-part-{p.PartNumber}-of-{p.TotalParts}.txt"), p.Content);
            }
        }

        var auditMeta = parts.Select(p => new
        {
            part_number = p.PartNumber,
            total_parts = p.TotalParts,
            byte_count = p.ByteCount,
            sha256 = HashingHelper.Sha256Hex(p.Content)
        }).ToList();

        WriteAtomicText(
            Path.Combine(caseAnalysisDir, "payload-audit.json"),
            JsonSerializer.Serialize(auditMeta, AiHidsConstants.JsonOptions) + Environment.NewLine);
    }

    private static (string? DiffMarkdown, SnapshotDiffReport? DiffReport) TryBuildPreviousDiff(
        string currentCaseDir,
        CaseDocument currentDoc,
        string casesRootDir,
        int maxCaseMb,
        string? explicitPreviousDir)
    {
        string? prevDir = explicitPreviousDir;
        if (string.IsNullOrWhiteSpace(prevDir))
        {
            string currentFull = Path.GetFullPath(currentCaseDir).TrimEnd(Path.DirectorySeparatorChar);
            IReadOnlyList<StoredCaseSummary> all = CasePackageStore.ListCases(casesRootDir);
            prevDir = all
                .Where(c => !string.Equals(Path.GetFullPath(c.CaseDirPath).TrimEnd(Path.DirectorySeparatorChar), currentFull, StringComparison.OrdinalIgnoreCase))
                .Where(c => string.Compare(c.CollectedAtUtc, currentDoc.CollectedAtUtc, StringComparison.Ordinal) < 0)
                .Select(c => c.CaseDirPath)
                .FirstOrDefault();
        }

        if (string.IsNullOrWhiteSpace(prevDir))
        {
            return (null, null);
        }

        CaseValidationResult prevValidation = CasePackageValidator.ValidateCaseDirectory(prevDir, maxCaseMb);
        if (!prevValidation.IsValid || prevValidation.Document is null)
        {
            return (null, null);
        }

        SnapshotDiffReport diff = SnapshotDiffEngine.Compare(prevValidation.Document, currentDoc);
        string md = SnapshotDiffEngine.RenderMarkdown(diff);
        return (md, diff);
    }

    private static void SaveStatus(
        string caseAnalysisDir,
        CaseDocument doc,
        string state,
        int attempts,
        string? error,
        string? codexVersion,
        string? model,
        int partCount,
        long durationMs,
        AnalysisReport? report)
    {
        var status = new AnalysisStatusRecord
        {
            CaseId = doc.CaseId,
            CaseDirName = doc.CaseDirName,
            State = state,
            UpdatedAtUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            AttemptCount = attempts,
            LastError = error,
            CodexVersion = codexVersion,
            Model = model,
            PartCount = partCount,
            DurationMs = durationMs,
            OverallAssessment = report?.OverallAssessment,
            FindingsCount = report?.Findings.Count ?? 0
        };

        WriteAtomicText(
            Path.Combine(caseAnalysisDir, "analysis-status.json"),
            JsonSerializer.Serialize(status, AiHidsConstants.JsonOptions) + Environment.NewLine);
    }

    private static void WriteAtomicText(string targetPath, string content)
    {
        string tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        File.WriteAllText(tempPath, content, HashingHelper.Utf8NoBom);
        File.Move(tempPath, targetPath, overwrite: true);
    }
}
