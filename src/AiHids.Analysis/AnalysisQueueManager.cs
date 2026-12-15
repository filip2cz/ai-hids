using System.Text.Json;
using AiHids.Core;
using AiHids.Core.Config;
using AiHids.Core.Models;
using AiHids.Core.Security;
using AiHids.Core.Snapshots;

namespace AiHids.Analysis;

public sealed record QueueItemSummary(
    StoredCaseSummary Case,
    string AnalysisState,
    string? OverallAssessment,
    int FindingsCount,
    string? LastError,
    string? UpdatedAtUtc);

public sealed record PendingAnalysisRunSummary(
    int Processed,
    int Succeeded,
    int FailedOrPending,
    int ExitCode,
    IReadOnlyList<AnalysisExecutionResult> Results);

public static class AnalysisQueueManager
{
    public static IReadOnlyList<QueueItemSummary> GetQueueSnapshot(AiHidsPaths paths)
    {
        IReadOnlyList<StoredCaseSummary> cases = CasePackageStore.ListCases(paths.CasesDir);
        var items = new List<QueueItemSummary>(cases.Count);

        foreach (StoredCaseSummary c in cases)
        {
            string analysisDir = paths.GetCaseAnalysisDir(c.CaseId);
            string analysisJson = Path.Combine(analysisDir, "analysis.json");
            string statusJson = Path.Combine(analysisDir, "analysis-status.json");

            AnalysisStatusRecord? status = null;
            if (File.Exists(statusJson))
            {
                try
                {
                    status = JsonSerializer.Deserialize<AnalysisStatusRecord>(
                        File.ReadAllText(statusJson, HashingHelper.Utf8NoBom),
                        AiHidsConstants.JsonOptions);
                }
                catch
                {
                    // Treat malformed status as unknown.
                }
            }

            if (File.Exists(analysisJson) && status?.State == "completed")
            {
                items.Add(new QueueItemSummary(
                    c,
                    "completed",
                    status.OverallAssessment,
                    status.FindingsCount,
                    null,
                    status.UpdatedAtUtc));
            }
            else if (status is not null)
            {
                items.Add(new QueueItemSummary(
                    c,
                    status.State,
                    status.OverallAssessment,
                    status.FindingsCount,
                    status.LastError,
                    status.UpdatedAtUtc));
            }
            else
            {
                items.Add(new QueueItemSummary(c, "analysis_pending", null, 0, null, null));
            }
        }

        return items;
    }

    public static PendingAnalysisRunSummary ProcessPending(
        AiHidsConfig config,
        AiHidsPaths paths,
        IProcessRunner processRunner,
        OperationalLogger logger,
        int maxCasesPerRun = 5)
    {
        IReadOnlyList<QueueItemSummary> snapshot = GetQueueSnapshot(paths);
        List<QueueItemSummary> pending = snapshot
            .Where(q => q.AnalysisState is not "completed")
            .OrderBy(q => q.Case.CollectedAtUtc, StringComparer.Ordinal)
            .Take(maxCasesPerRun)
            .ToList();

        if (pending.Count == 0)
        {
            return new PendingAnalysisRunSummary(0, 0, 0, ExitCodes.Success, []);
        }

        var runner = new CodexRunner(processRunner, logger);
        var results = new List<AnalysisExecutionResult>();
        int succeeded = 0;
        int failedOrPending = 0;

        foreach (QueueItemSummary item in pending)
        {
            AnalysisExecutionResult res = runner.AnalyzeCase(
                item.Case.CaseDirPath,
                config,
                paths);

            results.Add(res);
            if (res.ExitCode == ExitCodes.Success)
            {
                succeeded++;
            }
            else
            {
                failedOrPending++;
                // If Codex is offline/not logged in or consent isn't granted, stop looping the rest of the queue.
                if (res.State is "analysis_pending" or "skipped_no_consent" or "integrity_failed")
                {
                    break;
                }
            }
        }

        int finalExit = failedOrPending > 0 ? ExitCodes.AnalysisFailed : ExitCodes.Success;
        if (results.Any(r => r.ExitCode == ExitCodes.IntegrityFailed))
        {
            finalExit = ExitCodes.IntegrityFailed;
        }

        return new PendingAnalysisRunSummary(results.Count, succeeded, failedOrPending, finalExit, results);
    }
}
