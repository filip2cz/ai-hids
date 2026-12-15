using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using AiHids.Analysis;
using AiHids.Collectors;
using AiHids.Core;
using AiHids.Core.Config;
using AiHids.Core.Models;
using AiHids.Core.Security;
using AiHids.Core.Snapshots;

namespace AiHids.Tray;

public sealed class ConsentAuditForm : Form
{
    private readonly AiHidsPaths _paths;
    private AiHidsConfig _config;

    private readonly CheckBox _chkCollectCmdLine;
    private readonly CheckBox _chkRedactHost;
    private readonly CheckBox _chkRedactUsers;
    private readonly CheckBox _chkComparePrev;
    private readonly CheckBox _chkConsent;
    private readonly CheckBox _chkAnalysisEnabled;
    private readonly NumericUpDown _numInterval;
    private readonly NumericUpDown _numRetention;
    private readonly Label _lblLoginStatus;
    private readonly ListView _lvFields;
    private readonly TextBox _txtPayloadPreview;

    public ConsentAuditForm(AiHidsPaths paths)
    {
        _paths = paths;
        _config = ConfigStore.LoadOrCreateDefault(paths.ConfigFilePath, out _, createIfMissing: false);

        Text = "AI-HIDS — Souhlas s odesláním dat OpenAI & Audit redakce";
        Size = new Size(980, 760);
        MinimumSize = new Size(800, 620);
        StartPosition = FormStartPosition.CenterParent;

        var mainLayout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            Padding = new Padding(12)
        };
        mainLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        mainLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 38f));
        mainLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        mainLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 62f));
        mainLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        // 1. Clear disclosure banner
        var banner = new Label
        {
            AutoSize = true,
            MaximumSize = new Size(930, 0),
            Font = new Font(Font.FontFamily, 9.5f, FontStyle.Regular),
            Text =
                "DŮLEŽITÉ UPOZORNĚNÍ K PŘENOSU DAT:\n" +
                "• Obsah snímku `case.md` (po aplikaci redakce) je předáván lokálně spouštěným `codex exec` vzdálenému modelu OpenAI. Model není lokální/offline.\n" +
                "• AI-HIDS neprovozuje žádný vlastní backend ani nekopíruje/neukládá vaše přihlašovací tokeny OpenAI.\n" +
                "• Přesná kopie odesílaného textu se vždy ukládá lokálně do %LOCALAPPDATA%\\AI-HIDS\\analysis\\<case_id>\\payload-sent.txt."
        };
        mainLayout.Controls.Add(banner, 0, 0);

        // 2. Field disclosure table
        _lvFields = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            GridLines = true
        };
        _lvFields.Columns.Add("Sekce", 120);
        _lvFields.Columns.Add("Pole", 260);
        _lvFields.Columns.Add("Stav odeslání", 220);
        _lvFields.Columns.Add("Pravidlo redakce / omezení", 320);
        mainLayout.Controls.Add(_lvFields, 0, 1);

        // 3. Settings & Codex Auth panel
        var settingsBox = new GroupBox
        {
            Text = "Nastavení sběru, redakce a analýzy",
            Dock = DockStyle.Top,
            AutoSize = true,
            Padding = new Padding(10)
        };

        var settingsFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            WrapContents = true
        };

        _chkCollectCmdLine = new CheckBox { Text = "Sbírat command_line procesů (s redakcí hesel/tokenů)", AutoSize = true, Checked = _config.CollectCommandLine };
        _chkRedactHost = new CheckBox { Text = "Redigovat hostname ([REDACTED])", AutoSize = true, Checked = _config.RedactHostname };
        _chkRedactUsers = new CheckBox { Text = "Pseudonymizovat uživatele a cesty C:\\Users\\", AutoSize = true, Checked = _config.RedactUsernames };
        _chkComparePrev = new CheckBox { Text = "Přikládat diff proti předchozímu snímku", AutoSize = true, Checked = _config.Analysis.ComparePrevious };

        _chkCollectCmdLine.CheckedChanged += (_, _) => RefreshFieldsList();
        _chkRedactHost.CheckedChanged += (_, _) => RefreshFieldsList();
        _chkRedactUsers.CheckedChanged += (_, _) => RefreshFieldsList();

        var lblInt = new Label { Text = "Interval sběru (min):", AutoSize = true, Padding = new Padding(6, 6, 0, 0) };
        _numInterval = new NumericUpDown { Minimum = 15, Maximum = 1440, Value = Math.Clamp(_config.IntervalMinutes, 15, 1440), Width = 65 };

        var lblRet = new Label { Text = "Retence (dny):", AutoSize = true, Padding = new Padding(6, 6, 0, 0) };
        _numRetention = new NumericUpDown { Minimum = 1, Maximum = 365, Value = Math.Clamp(_config.RetentionDays, 1, 365), Width = 60 };

        settingsFlow.Controls.Add(_chkCollectCmdLine);
        settingsFlow.Controls.Add(_chkRedactHost);
        settingsFlow.Controls.Add(_chkRedactUsers);
        settingsFlow.Controls.Add(_chkComparePrev);
        settingsFlow.Controls.Add(lblInt);
        settingsFlow.Controls.Add(_numInterval);
        settingsFlow.Controls.Add(lblRet);
        settingsFlow.Controls.Add(_numRetention);

        var authPanel = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(0, 8, 0, 0) };
        _lblLoginStatus = new Label { AutoSize = true, Padding = new Padding(0, 6, 12, 0), Text = "Stav Codex CLI: zjišťuji..." };
        var btnCheckAuth = new Button { Text = "Ověřit stav Codex", AutoSize = true };
        btnCheckAuth.Click += (_, _) => RefreshCodexAuthStatus();

        var btnCodexLogin = new Button { Text = "Přihlásit Codex (OpenAI)", AutoSize = true };
        btnCodexLogin.Click += (_, _) => LaunchInteractiveCodexLogin();

        var btnPreviewPayload = new Button { Text = "Náhled odesílaného payloadu (Dry-Run)", AutoSize = true };
        btnPreviewPayload.Click += (_, _) => GeneratePayloadPreview();

        authPanel.Controls.Add(_lblLoginStatus);
        authPanel.Controls.Add(btnCheckAuth);
        authPanel.Controls.Add(btnCodexLogin);
        authPanel.Controls.Add(btnPreviewPayload);

        var settingsInner = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, RowCount = 2, ColumnCount = 1 };
        settingsInner.Controls.Add(settingsFlow, 0, 0);
        settingsInner.Controls.Add(authPanel, 0, 1);
        settingsBox.Controls.Add(settingsInner);
        mainLayout.Controls.Add(settingsBox, 0, 2);

        // 4. Payload Preview box
        var previewGroup = new GroupBox
        {
            Text = "Auditní náhled redigovaného payloadu odesílaného do OpenAI",
            Dock = DockStyle.Fill,
            Padding = new Padding(6)
        };
        _txtPayloadPreview = new TextBox
        {
            Dock = DockStyle.Fill,
            Multiline = true,
            ReadOnly = true,
            ScrollBars = ScrollBars.Both,
            WordWrap = false,
            Font = new Font("Consolas", 8.5f),
            Text = "Klikněte na 'Náhled odesílaného payloadu (Dry-Run)' pro vygenerování aktuálního snímku s aplikovanou redakcí."
        };
        previewGroup.Controls.Add(_txtPayloadPreview);
        mainLayout.Controls.Add(previewGroup, 0, 3);

        // 5. Consent checkboxes + Save/Cancel
        var bottomPanel = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2 };
        var consentPanel = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true };

        _chkConsent = new CheckBox
        {
            Text = "Rozumím, že obsah snímku case.md bude odeslán službám OpenAI přes lokální Codex CLI, a potvrzuji souhlas s odesíláním.",
            AutoSize = true,
            Checked = _config.Analysis.UploadConsent
        };
        _chkAnalysisEnabled = new CheckBox
        {
            Text = "Povolit automatickou analýzu po sběru (vyžaduje souhlas výše)",
            AutoSize = true,
            Checked = _config.Analysis.Enabled
        };
        _chkConsent.CheckedChanged += (_, _) =>
        {
            if (!_chkConsent.Checked) _chkAnalysisEnabled.Checked = false;
            _chkAnalysisEnabled.Enabled = _chkConsent.Checked;
        };
        _chkAnalysisEnabled.Enabled = _chkConsent.Checked;

        consentPanel.Controls.Add(_chkConsent);
        consentPanel.Controls.Add(_chkAnalysisEnabled);
        bottomPanel.Controls.Add(consentPanel, 0, 0);

        var buttonsPanel = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Anchor = AnchorStyles.Right };
        var btnCancel = new Button { Text = "Zrušit", Width = 95, Height = 30 };
        btnCancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };

        var btnSave = new Button { Text = "Uložit nastavení", Width = 130, Height = 30 };
        btnSave.Click += (_, _) => SaveConfigAndClose();

        buttonsPanel.Controls.Add(btnCancel);
        buttonsPanel.Controls.Add(btnSave);
        bottomPanel.Controls.Add(buttonsPanel, 1, 0);
        mainLayout.Controls.Add(bottomPanel, 0, 4);

        Controls.Add(mainLayout);
        RefreshFieldsList();
        RefreshCodexAuthStatus();
    }

    private AiHidsConfig BuildDraftConfig()
    {
        return new AiHidsConfig
        {
            SchemaVersion = _config.SchemaVersion,
            IntervalMinutes = (int)_numInterval.Value,
            CollectOnStartup = _config.CollectOnStartup,
            CollectCommandLine = _chkCollectCmdLine.Checked,
            CollectUserHives = _config.CollectUserHives,
            UserHiveSids = [.. _config.UserHiveSids],
            RegistryAllowlistVersion = _config.RegistryAllowlistVersion,
            ExtraRegistryAllowlist = [.. _config.ExtraRegistryAllowlist],
            HashFiles = _config.HashFiles,
            VerifySignatures = _config.VerifySignatures,
            AllowNetworkPaths = _config.AllowNetworkPaths,
            MaxHashFileMb = _config.MaxHashFileMb,
            PerFileHashTimeoutMs = _config.PerFileHashTimeoutMs,
            MaxCollectionMinutes = _config.MaxCollectionMinutes,
            MaxRecordsPerSection = _config.MaxRecordsPerSection,
            MaxCaseMb = _config.MaxCaseMb,
            RetentionDays = (int)_numRetention.Value,
            RedactHostname = _chkRedactHost.Checked,
            HostnameLabel = _config.HostnameLabel,
            RedactUsernames = _chkRedactUsers.Checked,
            Analysis = new AnalysisConfig
            {
                Enabled = _chkConsent.Checked && _chkAnalysisEnabled.Checked,
                Client = _config.Analysis.Client,
                UploadConsent = _chkConsent.Checked,
                UploadConsentAtUtc = _chkConsent.Checked
                    ? (_config.Analysis.UploadConsentAtUtc ?? DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"))
                    : null,
                UploadConsentBy = _chkConsent.Checked ? Environment.UserName : null,
                Sandbox = "read-only",
                Model = _config.Analysis.Model,
                TimeoutSeconds = _config.Analysis.TimeoutSeconds,
                MaxPayloadKb = _config.Analysis.MaxPayloadKb,
                ComparePrevious = _chkComparePrev.Checked,
                EphemeralSessions = _config.Analysis.EphemeralSessions,
                IntervalMinutes = _config.Analysis.IntervalMinutes
            }
        };
    }

    private void RefreshFieldsList()
    {
        AiHidsConfig draft = BuildDraftConfig();
        _lvFields.Items.Clear();
        foreach (FieldDisclosureItem item in Redactor.GetFieldDisclosureSummary(draft))
        {
            var lvi = new ListViewItem(item.Section);
            lvi.SubItems.Add(item.Field);
            lvi.SubItems.Add(item.TransmittedState);
            lvi.SubItems.Add(item.RedactionRule);
            _lvFields.Items.Add(lvi);
        }
    }

    private void RefreshCodexAuthStatus()
    {
        VendorVerificationResult vendor = VendorCodexVerifier.VerifyVendorDirectory(_paths);
        if (!vendor.IsValid || vendor.CodexExePath is null)
        {
            _lblLoginStatus.Text = $"Codex CLI nenalezen nebo neprošel integritou: {string.Join("; ", vendor.Errors)}";
            return;
        }

        (bool loggedIn, string msg) = VendorCodexVerifier.CheckLoginStatus(vendor.CodexExePath, new SystemProcessRunner(), Path.GetTempPath());
        _lblLoginStatus.Text = loggedIn
            ? $"Codex CLI v{vendor.CodexVersion}: Přihlášen ({msg})"
            : $"Codex CLI v{vendor.CodexVersion}: Nepřihlášen ({msg})";
    }

    private void LaunchInteractiveCodexLogin()
    {
        VendorVerificationResult vendor = VendorCodexVerifier.VerifyVendorDirectory(_paths);
        if (!vendor.IsValid || vendor.CodexExePath is null)
        {
            MessageBox.Show(this, "Přibalená distribuce Codex CLI není dostupná nebo neprošla kontrolou integrity.", "AI-HIDS", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        // Launch Codex's own interactive login command without touching credentials inside AI-HIDS.
        Process.Start(new ProcessStartInfo
        {
            FileName = vendor.CodexExePath,
            Arguments = "login",
            UseShellExecute = true
        });
    }

    private void GeneratePayloadPreview()
    {
        AiHidsConfig draft = BuildDraftConfig();
        _txtPayloadPreview.Text = "Sbírám ukázkový náhled snímku s aplikovanou redakcí...";
        Cursor = Cursors.WaitCursor;
        try
        {
            var orchestrator = new SystemCollectorOrchestrator();
            CaseDocument doc = orchestrator.Collect(draft, _paths);
            SerializedCaseBundle serialized = CaseMarkdownCodec.Serialize(doc);
            IReadOnlyList<PayloadPart> parts = PayloadSplitter.BuildPayloadParts(doc, serialized.CaseMarkdown, draft.Analysis.MaxPayloadKb);
            string preview = parts.Count == 1
                ? parts[0].Content
                : $"[Rozděleno do {parts.Count} částí; zobrazena část 1/{parts.Count}]\n\n" + parts[0].Content;
            _txtPayloadPreview.Text = preview.Replace("\r\n", "\n").Replace("\n", Environment.NewLine);
        }
        catch (Exception ex)
        {
            _txtPayloadPreview.Text = $"Chyba při generování náhledu: {ex.Message}";
        }
        finally
        {
            Cursor = Cursors.Default;
        }
    }

    private void SaveConfigAndClose()
    {
        AiHidsConfig draft = BuildDraftConfig();
        IReadOnlyList<string> errors = ConfigValidator.Validate(draft);
        if (errors.Count > 0)
        {
            MessageBox.Show(this, "Konfigurace není platná:\n" + string.Join("\n", errors), "AI-HIDS", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        try
        {
            ConfigStore.Save(_paths.ConfigFilePath, draft);
            DialogResult = DialogResult.OK;
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Nepodařilo se uložit konfiguraci (může vyžadovat oprávnění správce pro ACL v ProgramData):\n{ex.Message}", "AI-HIDS", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }
}
