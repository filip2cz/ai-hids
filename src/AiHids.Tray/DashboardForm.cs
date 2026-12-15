using System.Drawing;
using System.Windows.Forms;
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

namespace AiHids.Tray;

public sealed class DashboardForm : Form
{
    private readonly AiHidsPaths _paths;
    private readonly Action<string, ToolTipIcon>? _notifyBalloon;

    private readonly Label _lblHealth;
    private readonly Label _lblAnalysisStatus;
    private readonly ListView _lvCases;
    private readonly Button _btnCollect;
    private readonly Button _btnAnalyzePending;
    private readonly Button _btnViewReport;
    private readonly Button _btnViewPayload;
    private readonly Button _btnDiff;
    private readonly Button _btnExport;
    private readonly Button _btnConsent;
    private readonly Button _btnRefresh;

    private bool _busy;

    public DashboardForm(AiHidsPaths paths, Action<string, ToolTipIcon>? notifyBalloon = null)
    {
        _paths = paths;
        _notifyBalloon = notifyBalloon;

        Text = "AI-HIDS — Přehled monitoringu Windows 11";
        Size = new Size(980, 640);
        MinimumSize = new Size(760, 480);
        StartPosition = FormStartPosition.CenterScreen;

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            Padding = new Padding(12)
        };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // Status summary box
        var statusGroup = new GroupBox
        {
            Text = "Aktuální stav",
            Dock = DockStyle.Top,
            AutoSize = true,
            Padding = new Padding(10)
        };
        var statusLayout = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 1, RowCount = 2 };
        _lblHealth = new Label { AutoSize = true, Font = new Font(Font.FontFamily, 9.5f, FontStyle.Bold), Text = "Načítám..." };
        _lblAnalysisStatus = new Label { AutoSize = true, Padding = new Padding(0, 4, 0, 0), Text = "" };
        statusLayout.Controls.Add(_lblHealth, 0, 0);
        statusLayout.Controls.Add(_lblAnalysisStatus, 0, 1);
        statusGroup.Controls.Add(statusLayout);
        layout.Controls.Add(statusGroup, 0, 0);

        // Cases table
        _lvCases = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            GridLines = true,
            MultiSelect = false
        };
        _lvCases.Columns.Add("Case ID", 150);
        _lvCases.Columns.Add("Čas sběru (UTC)", 170);
        _lvCases.Columns.Add("Stav sběru", 100);
        _lvCases.Columns.Add("Stav analýzy", 130);
        _lvCases.Columns.Add("Hodnocení", 160);
        _lvCases.Columns.Add("Nálezy", 70);
        _lvCases.Columns.Add("Poznámka / Chyba", 240);
        _lvCases.DoubleClick += (_, _) => OpenSelectedReport();
        layout.Controls.Add(_lvCases, 0, 1);

        // Action buttons
        var btnFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true,
            Padding = new Padding(0, 8, 0, 0)
        };

        _btnCollect = new Button { Text = "Spustit sběr nyní", AutoSize = true, Height = 30 };
        _btnCollect.Click += async (_, _) => await RunCollectAsync();

        _btnAnalyzePending = new Button { Text = "Analyzovat frontu", AutoSize = true, Height = 30 };
        _btnAnalyzePending.Click += async (_, _) => await RunAnalyzePendingAsync();

        _btnViewReport = new Button { Text = "Otevřít report", AutoSize = true, Height = 30 };
        _btnViewReport.Click += (_, _) => OpenSelectedReport();

        _btnViewPayload = new Button { Text = "Audit odeslaného payloadu", AutoSize = true, Height = 30 };
        _btnViewPayload.Click += (_, _) => OpenSelectedPayloadAudit();

        _btnDiff = new Button { Text = "Porovnat s předchozím (Diff)", AutoSize = true, Height = 30 };
        _btnDiff.Click += (_, _) => OpenSelectedDiff();

        _btnExport = new Button { Text = "Exportovat...", AutoSize = true, Height = 30 };
        _btnExport.Click += (_, _) => ExportSelected();

        _btnConsent = new Button { Text = "Souhlas s OpenAI & Redakce...", AutoSize = true, Height = 30 };
        _btnConsent.Click += (_, _) => OpenConsentDialog();

        _btnRefresh = new Button { Text = "Obnovit", AutoSize = true, Height = 30 };
        _btnRefresh.Click += (_, _) => RefreshView();

        btnFlow.Controls.AddRange([_btnCollect, _btnAnalyzePending, _btnViewReport, _btnViewPayload, _btnDiff, _btnExport, _btnConsent, _btnRefresh]);
        layout.Controls.Add(btnFlow, 0, 2);

        Controls.Add(layout);
        RefreshView();
    }

    public void RefreshView()
    {
        AiHidsConfig config = ConfigStore.LoadOrCreateDefault(_paths.ConfigFilePath, out IReadOnlyList<string> cfgErrors, createIfMissing: false);
        CollectorHealthRecord health = HealthStore.Load(_paths.HealthFilePath);
        IReadOnlyList<QueueItemSummary> queue = AnalysisQueueManager.GetQueueSnapshot(_paths);
        VendorVerificationResult vendor = VendorCodexVerifier.VerifyVendorDirectory(_paths);

        _lblHealth.Text =
            $"Poslední sběr: {health.LastCollectionAtUtc ?? "nikdy"} | Stav: {health.LastStatus ?? "žádný"} | Uloženo případů: {queue.Count}";

        string consentText = config.Analysis.UploadConsent
            ? (config.Analysis.Enabled ? "Povolena (souhlas udělen)" : "Souhlas udělen, auto-analýza vypnuta")
            : "Zakázána (čeká na souhlas s odesíláním do OpenAI)";

        string vendorText = vendor.IsValid
            ? $"Codex CLI v{vendor.CodexVersion} (integrita OK)"
            : $"Codex CLI problém ({string.Join("; ", vendor.Errors)})";

        _lblAnalysisStatus.Text =
            $"Analýza: {consentText} | {vendorText} | Konfigurace: {(cfgErrors.Count == 0 ? "OK" : "Neplatná")}";

        _lvCases.Items.Clear();
        foreach (QueueItemSummary item in queue)
        {
            var lvi = new ListViewItem(item.Case.CaseId) { Tag = item };
            lvi.SubItems.Add(item.Case.CollectedAtUtc);
            lvi.SubItems.Add(item.Case.CollectionStatus);
            lvi.SubItems.Add(item.AnalysisState);
            lvi.SubItems.Add(item.OverallAssessment ?? "-");
            lvi.SubItems.Add(item.FindingsCount.ToString());
            lvi.SubItems.Add(item.LastError ?? string.Empty);
            _lvCases.Items.Add(lvi);
        }

        if (_lvCases.Items.Count > 0)
        {
            _lvCases.Items[0].Selected = true;
        }
    }

    public async Task RunCollectAsync()
    {
        if (_busy) return;
        SetBusy(true);
        try
        {
            (int exitCode, string msg) = await Task.Run(() =>
            {
                AiHidsConfig config = ConfigStore.LoadOrCreateDefault(_paths.ConfigFilePath, out IReadOnlyList<string> cfgErrors, createIfMissing: true);
                if (cfgErrors.Count > 0)
                {
                    return (ExitCodes.InvalidConfig, "Konfigurace není platná.");
                }

                var logger = new OperationalLogger(_paths.LogsDir);
                var orchestrator = new SystemCollectorOrchestrator();
                CaseDocument doc = orchestrator.Collect(config, _paths);
                string dir = CasePackageStore.WriteAtomicCasePackage(_paths.CasesDir, doc, config.MaxCaseMb);
                int deleted = CasePackageStore.ApplyRetention(_paths.CasesDir, config.RetentionDays);
                int code = doc.CollectionStatus == CollectionStatuses.Complete ? ExitCodes.Success : ExitCodes.PartialCollection;

                HealthStore.Save(_paths.HealthFilePath, new CollectorHealthRecord
                {
                    LastCollectionAtUtc = doc.CollectedAtUtc,
                    LastSuccessAtUtc = doc.CollectedAtUtc,
                    LastCaseId = doc.CaseId,
                    LastCaseDir = dir,
                    LastStatus = doc.CollectionStatus,
                    LastExitCode = code,
                    LastDurationMs = doc.Collection.DurationMs,
                    RetainedCasesCount = CasePackageStore.ListCases(_paths.CasesDir).Count,
                    RetentionDeletedCount = deleted,
                    LastError = doc.Collection.Errors.FirstOrDefault()
                });

                logger.Info("TrayCollect", $"case={doc.CaseId} status={doc.CollectionStatus}");
                return (code, $"Sběr dokončen ({doc.CollectionStatus}): {doc.CaseId}");
            });

            RefreshView();
            _notifyBalloon?.Invoke(msg, exitCode == ExitCodes.Success ? ToolTipIcon.Info : ToolTipIcon.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Sběr selhal: {ex.Message}", "AI-HIDS", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    public async Task RunAnalyzePendingAsync()
    {
        if (_busy) return;
        SetBusy(true);
        try
        {
            PendingAnalysisRunSummary summary = await Task.Run(() =>
            {
                AiHidsConfig config = ConfigStore.LoadOrCreateDefault(_paths.ConfigFilePath, out _, createIfMissing: false);
                var logger = new OperationalLogger(_paths.LogsDir);
                return AnalysisQueueManager.ProcessPending(config, _paths, new SystemProcessRunner(), logger);
            });

            RefreshView();
            string msg = summary.Processed == 0
                ? "Ve frontě nejsou žádné čekající snímky nebo není povolen souhlas."
                : $"Analyzováno: {summary.Succeeded}/{summary.Processed} (čeká/chyba: {summary.FailedOrPending}).";
            _notifyBalloon?.Invoke(msg, summary.FailedOrPending == 0 ? ToolTipIcon.Info : ToolTipIcon.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Analýza selhala: {ex.Message}", "AI-HIDS", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    public void OpenLatestReport()
    {
        IReadOnlyList<QueueItemSummary> queue = AnalysisQueueManager.GetQueueSnapshot(_paths);
        QueueItemSummary? latestCompleted = queue.FirstOrDefault(q => q.AnalysisState == "completed") ?? queue.FirstOrDefault();
        if (latestCompleted is null)
        {
            MessageBox.Show(this, "Zatím neexistuje žádný uložený snímek ani report.", "AI-HIDS", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        OpenReportForItem(latestCompleted);
    }

    private void OpenSelectedReport()
    {
        QueueItemSummary? item = GetSelectedItem();
        if (item is null)
        {
            MessageBox.Show(this, "Vyberte nejprve případ ze seznamu.", "AI-HIDS", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        OpenReportForItem(item);
    }

    private void OpenReportForItem(QueueItemSummary item)
    {
        string analysisMd = Path.Combine(_paths.GetCaseAnalysisDir(item.Case.CaseId), "analysis.md");
        if (File.Exists(analysisMd))
        {
            string content = File.ReadAllText(analysisMd, HashingHelper.Utf8NoBom);
            using var dlg = new TextPreviewForm($"AI-HIDS Report — {item.Case.CaseId}", content, $"analysis-{item.Case.CaseId}.md");
            dlg.ShowDialog(this);
            return;
        }

        string caseMd = Path.Combine(item.Case.CaseDirPath, "case.md");
        if (File.Exists(caseMd))
        {
            string content = File.ReadAllText(caseMd, HashingHelper.Utf8NoBom);
            using var dlg = new TextPreviewForm($"AI-HIDS Snímek (bez AI reportu) — {item.Case.CaseId}", content, $"case-{item.Case.CaseId}.md");
            dlg.ShowDialog(this);
        }
    }

    private void OpenSelectedPayloadAudit()
    {
        QueueItemSummary? item = GetSelectedItem();
        if (item is null)
        {
            MessageBox.Show(this, "Vyberte případ ze seznamu.", "AI-HIDS", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string analysisDir = _paths.GetCaseAnalysisDir(item.Case.CaseId);
        string singlePayload = Path.Combine(analysisDir, "payload-sent.txt");
        if (File.Exists(singlePayload))
        {
            using var dlg = new TextPreviewForm($"Audit odeslaného payloadu — {item.Case.CaseId}", File.ReadAllText(singlePayload, HashingHelper.Utf8NoBom));
            dlg.ShowDialog(this);
            return;
        }

        string? firstPart = Directory.Exists(analysisDir)
            ? Directory.EnumerateFiles(analysisDir, "payload-sent-part-*.txt").OrderBy(f => f).FirstOrDefault()
            : null;
        if (firstPart is not null)
        {
            using var dlg = new TextPreviewForm($"Audit odeslaného payloadu — {Path.GetFileName(firstPart)}", File.ReadAllText(firstPart, HashingHelper.Utf8NoBom));
            dlg.ShowDialog(this);
            return;
        }

        MessageBox.Show(this, "Pro tento případ zatím nebyl vygenerován žádný audit odeslaného payloadu.", "AI-HIDS", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    public void OpenLatestDiff()
    {
        IReadOnlyList<StoredCaseSummary> cases = CasePackageStore.ListCases(_paths.CasesDir);
        if (cases.Count < 2)
        {
            MessageBox.Show(this, "Pro porovnání jsou potřeba alespoň dva snímky.", "AI-HIDS", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        ShowDiffBetween(cases[1].CaseDirPath, cases[0].CaseDirPath);
    }

    private void OpenSelectedDiff()
    {
        if (_lvCases.SelectedIndices.Count == 0)
        {
            OpenLatestDiff();
            return;
        }

        int idx = _lvCases.SelectedIndices[0];
        if (idx + 1 >= _lvCases.Items.Count)
        {
            MessageBox.Show(this, "Vybraný snímek je nejstarší — neexistuje předchozí snímek k porovnání.", "AI-HIDS", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        var newer = (QueueItemSummary)_lvCases.Items[idx].Tag!;
        var older = (QueueItemSummary)_lvCases.Items[idx + 1].Tag!;
        ShowDiffBetween(older.Case.CaseDirPath, newer.Case.CaseDirPath);
    }

    private void ShowDiffBetween(string olderDir, string newerDir)
    {
        AiHidsConfig config = ConfigStore.LoadOrCreateDefault(_paths.ConfigFilePath, out _, createIfMissing: false);
        CaseValidationResult olderVal = CasePackageValidator.ValidateCaseDirectory(olderDir, config.MaxCaseMb);
        CaseValidationResult newerVal = CasePackageValidator.ValidateCaseDirectory(newerDir, config.MaxCaseMb);
        if (!olderVal.IsValid || olderVal.Document is null || !newerVal.IsValid || newerVal.Document is null)
        {
            MessageBox.Show(this, "Jeden ze snímků neprošel kontrolou integrity.", "AI-HIDS", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        SnapshotDiffReport diff = SnapshotDiffEngine.Compare(olderVal.Document, newerVal.Document);
        string md = SnapshotDiffEngine.RenderMarkdown(diff);
        using var dlg = new TextPreviewForm($"Porovnání snímků: {diff.OlderCaseId} -> {diff.NewerCaseId}", md, $"diff-{diff.OlderCaseId}-{diff.NewerCaseId}.md");
        dlg.ShowDialog(this);
    }

    private void ExportSelected()
    {
        QueueItemSummary? item = GetSelectedItem() ?? (_lvCases.Items.Count > 0 ? (QueueItemSummary?)_lvCases.Items[0].Tag : null);
        if (item is null)
        {
            MessageBox.Show(this, "Neexistuje žádný případ pro export.", "AI-HIDS", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        using var sfd = new SaveFileDialog
        {
            FileName = $"ai-hids-report-{item.Case.CaseId}.zip",
            Filter = "ZIP balíček (*.zip)|*.zip|Markdown report (*.md)|*.md"
        };

        if (sfd.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        string exported = ReportExporter.ExportCaseBundle(
            sfd.FileName,
            item.Case.CaseDirPath,
            _paths.GetCaseAnalysisDir(item.Case.CaseId),
            includeCase: true,
            includeAnalysis: true,
            includeDiff: true);

        MessageBox.Show(this, $"Report byl exportován do:\n{exported}", "AI-HIDS", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    public void OpenConsentDialog()
    {
        using var dlg = new ConsentAuditForm(_paths);
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            RefreshView();
        }
    }

    private QueueItemSummary? GetSelectedItem()
        => _lvCases.SelectedItems.Count > 0 ? _lvCases.SelectedItems[0].Tag as QueueItemSummary : null;

    private void SetBusy(bool busy)
    {
        _busy = busy;
        _btnCollect.Enabled = !busy;
        _btnAnalyzePending.Enabled = !busy;
        Cursor = busy ? Cursors.WaitCursor : Cursors.Default;
    }
}
