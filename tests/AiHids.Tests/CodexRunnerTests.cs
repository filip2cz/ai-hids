using System.Text.Json;
using AiHids.Analysis;
using AiHids.Core;
using AiHids.Core.Config;
using AiHids.Core.Models;
using AiHids.Core.Security;
using AiHids.Core.Snapshots;
using Xunit;

namespace AiHids.Tests;

public class CodexRunnerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly AiHidsPaths _paths;

    public CodexRunnerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"ai-hids-codex-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _paths = AiHidsPaths.Resolve(
            appDirOverride: Path.Combine(_tempDir, "app"),
            dataDirOverride: Path.Combine(_tempDir, "data"),
            analysisDirOverride: Path.Combine(_tempDir, "analysis"));

        SetupValidMockVendor(_paths);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private static void SetupValidMockVendor(AiHidsPaths paths)
    {
        string binDir = Path.Combine(paths.VendorCodexDir, "bin");
        Directory.CreateDirectory(binDir);
        string exePath = Path.Combine(binDir, "codex.exe");
        byte[] dummyBytes = "MOCK_CODEX_BINARY"u8.ToArray();
        File.WriteAllBytes(exePath, dummyBytes);

        var manifest = new VendorManifest
        {
            SchemaVersion = 1,
            CodexVersion = AiHidsConstants.BundledCodexVersion,
            Target = "x86_64-pc-windows-msvc",
            Entrypoint = @"bin\codex.exe",
            Files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [@"bin\codex.exe"] = HashingHelper.Sha256Hex(dummyBytes)
            }
        };

        File.WriteAllText(
            paths.VendorManifestPath,
            JsonSerializer.Serialize(manifest, AiHidsConstants.JsonOptions),
            HashingHelper.Utf8NoBom);
    }

    private string CreateValidStoredCase(string caseId = "abcd1234ef567890")
    {
        CaseDocument doc = SnapshotAndIntegrityTests.CreateSampleCase(caseId, $"2026-12-14T10-30-00Z_{caseId}", "2026-12-14T10:30:00Z");
        return CasePackageStore.WriteAtomicCasePackage(_paths.CasesDir, doc, 10);
    }

    [Fact]
    public void AnalyzeCase_RefusesWithoutUploadConsent()
    {
        string caseDir = CreateValidStoredCase();
        var cfg = new AiHidsConfig();
        cfg.Analysis.UploadConsent = false;
        cfg.Analysis.Enabled = false;

        var runner = new CodexRunner(new MockProcessRunner(), new OperationalLogger(_paths.LogsDir));
        AnalysisExecutionResult res = runner.AnalyzeCase(caseDir, cfg, _paths);

        Assert.Equal(ExitCodes.AnalysisFailed, res.ExitCode);
        Assert.Equal("skipped_no_consent", res.State);
    }

    [Fact]
    public void AnalyzeCase_MarksPendingWhenNotLoggedIn()
    {
        string caseDir = CreateValidStoredCase();
        var cfg = new AiHidsConfig();
        cfg.Analysis.UploadConsent = true;
        cfg.Analysis.Enabled = true;

        var mock = new MockProcessRunner { LoggedIn = false };
        var runner = new CodexRunner(mock, new OperationalLogger(_paths.LogsDir));
        AnalysisExecutionResult res = runner.AnalyzeCase(caseDir, cfg, _paths);

        Assert.Equal(ExitCodes.AnalysisFailed, res.ExitCode);
        Assert.Equal("analysis_pending", res.State);
        Assert.False(mock.ExecCalled);
    }

    [Fact]
    public void AnalyzeCase_RefusesIfSandboxReadOnlyFlagMissingInHelp()
    {
        string caseDir = CreateValidStoredCase();
        var cfg = new AiHidsConfig();
        cfg.Analysis.UploadConsent = true;
        cfg.Analysis.Enabled = true;

        var mock = new MockProcessRunner { AdvertiseSandboxReadOnly = false };
        var runner = new CodexRunner(mock, new OperationalLogger(_paths.LogsDir));
        AnalysisExecutionResult res = runner.AnalyzeCase(caseDir, cfg, _paths);

        Assert.Equal(ExitCodes.AnalysisFailed, res.ExitCode);
        Assert.Equal("analysis_failed", res.State);
        Assert.False(mock.ExecCalled);
    }

    [Fact]
    public void AnalyzeCase_SucceedsAndWritesAuditPayloadAndSanitizedMarkdown()
    {
        string caseDir = CreateValidStoredCase("cafe1234babe5678");
        var cfg = new AiHidsConfig();
        cfg.Analysis.UploadConsent = true;
        cfg.Analysis.Enabled = true;

        var mock = new MockProcessRunner
        {
            LoggedIn = true,
            ResponsesQueue = new Queue<string>(
            [
                """
                {
                  "schema_version": 1,
                  "case_id": "cafe1234babe5678",
                  "overall_assessment": "suspicious",
                  "summary": "Nalezen podezřelý skript <script>alert(1)</script> s odkazem [klikni](https://evil.invalid).",
                  "findings": [
                    {
                      "id": "F-001",
                      "severity": "medium",
                      "confidence": 0.72,
                      "category": "process",
                      "evidence": [{"section": "processes", "record_id": "1234", "field": "name", "value": "example.exe"}],
                      "reasoning": "Testovací nález",
                      "benign_explanation": "Může být legitimní nástroj",
                      "human_verification": ["Ověřit podpis a umístění"],
                      "missing_data": []
                    }
                  ],
                  "coverage_gaps": [],
                  "limitations": ["Analýza je pouze triage."]
                }
                """
            ])
        };

        var runner = new CodexRunner(mock, new OperationalLogger(_paths.LogsDir));
        AnalysisExecutionResult res = runner.AnalyzeCase(caseDir, cfg, _paths);

        Assert.Equal(ExitCodes.Success, res.ExitCode);
        Assert.Equal("completed", res.State);
        Assert.True(mock.ExecCalled);
        Assert.Contains("--sandbox", mock.LastExecArgs);
        Assert.Contains("read-only", mock.LastExecArgs);
        Assert.Contains("--skip-git-repo-check", mock.LastExecArgs);
        Assert.Contains("--output-schema", mock.LastExecArgs);
        Assert.Contains("--output-last-message", mock.LastExecArgs);

        string analysisDir = _paths.GetCaseAnalysisDir("cafe1234babe5678");
        Assert.True(File.Exists(Path.Combine(analysisDir, "payload-sent.txt")));
        Assert.True(File.Exists(Path.Combine(analysisDir, "analysis.json")));
        Assert.True(File.Exists(Path.Combine(analysisDir, "analysis.md")));
        Assert.True(File.Exists(Path.Combine(analysisDir, "analysis-status.json")));

        string renderedMd = File.ReadAllText(Path.Combine(analysisDir, "analysis.md"));
        Assert.DoesNotContain("<script>", renderedMd);
        Assert.DoesNotContain("[klikni](https://evil.invalid)", renderedMd);
        Assert.Contains("&lt;script&gt;", renderedMd);
    }

    [Fact]
    public void AnalyzeCase_RetriesOnceOnInvalidJson_ThenSucceeds()
    {
        string caseDir = CreateValidStoredCase("deadbeef00112233");
        var cfg = new AiHidsConfig();
        cfg.Analysis.UploadConsent = true;
        cfg.Analysis.Enabled = true;

        var mock = new MockProcessRunner
        {
            LoggedIn = true,
            ResponsesQueue = new Queue<string>(
            [
                "{ \"schema_version\": 1, \"case_id\": \"wrong_id\" }",
                """
                {
                  "schema_version": 1,
                  "case_id": "deadbeef00112233",
                  "overall_assessment": "no_obvious_indicators",
                  "summary": "Po opravě validní výstup.",
                  "findings": [],
                  "coverage_gaps": [],
                  "limitations": []
                }
                """
            ])
        };

        var runner = new CodexRunner(mock, new OperationalLogger(_paths.LogsDir));
        AnalysisExecutionResult res = runner.AnalyzeCase(caseDir, cfg, _paths);

        Assert.Equal(ExitCodes.Success, res.ExitCode);
        Assert.Equal(2, mock.ExecCount);
    }

    [Fact]
    public void PayloadSplitter_SplitsLargeCaseWithoutSilentTruncation()
    {
        CaseDocument doc = SnapshotAndIntegrityTests.CreateSampleCase("split1234567890ab", "2026-12-14T10-30-00Z_split1234567890ab", "2026-12-14T10:30:00Z");
        for (int i = 0; i < 120; i++)
        {
            doc.Processes.Records.Add(new ProcessRecord
            {
                Pid = 2000 + i,
                Name = $"worker_{i}.exe",
                ImagePath = $@"C:\Program Files\Worker\worker_{i}.exe",
                CommandLine = new string('x', 300)
            });
        }

        SerializedCaseBundle serialized = CaseMarkdownCodec.Serialize(doc);
        IReadOnlyList<PayloadPart> parts = PayloadSplitter.BuildPayloadParts(doc, serialized.CaseMarkdown, maxPayloadKb: 24);

        Assert.True(parts.Count > 1);
        Assert.All(parts, p =>
        {
            Assert.Contains("split1234567890ab", p.Content);
            Assert.Contains($"part_number: {p.PartNumber}", p.Content);
            Assert.Contains($"total_parts: {parts.Count}", p.Content);
        });
    }

    private sealed class MockProcessRunner : IProcessRunner
    {
        public bool LoggedIn { get; set; } = true;
        public bool AdvertiseSandboxReadOnly { get; set; } = true;
        public bool ExecCalled { get; private set; }
        public int ExecCount { get; private set; }
        public IReadOnlyList<string> LastExecArgs { get; private set; } = [];
        public Queue<string> ResponsesQueue { get; set; } = new();

        public ProcessExecutionResult Run(ProcessExecutionRequest request)
        {
            if (request.Arguments.Count >= 2 && request.Arguments[0] == "exec" && request.Arguments[1] == "--help")
            {
                string help = AdvertiseSandboxReadOnly
                    ? "Usage: codex exec\n--sandbox read-only\n--output-schema\n--output-last-message\n--skip-git-repo-check"
                    : "Usage: codex exec\n--output-schema\n--output-last-message";
                return new ProcessExecutionResult(0, help, string.Empty, false);
            }

            if (request.Arguments.Count >= 1 && request.Arguments[0] == "--version")
            {
                return new ProcessExecutionResult(0, $"codex-cli {AiHidsConstants.BundledCodexVersion}", string.Empty, false);
            }

            if (request.Arguments.Count >= 2 && request.Arguments[0] == "login" && request.Arguments[1] == "status")
            {
                return LoggedIn
                    ? new ProcessExecutionResult(0, "Logged in using ChatGPT", string.Empty, false)
                    : new ProcessExecutionResult(1, string.Empty, "Not logged in", false);
            }

            if (request.Arguments.Count >= 1 && request.Arguments[0] == "exec")
            {
                ExecCalled = true;
                ExecCount++;
                LastExecArgs = request.Arguments;

                int outIdx = -1;
                for (int i = 0; i < request.Arguments.Count - 1; i++)
                {
                    if (request.Arguments[i] == "--output-last-message")
                    {
                        outIdx = i + 1;
                        break;
                    }
                }

                if (outIdx > 0 && ResponsesQueue.Count > 0)
                {
                    File.WriteAllText(request.Arguments[outIdx], ResponsesQueue.Dequeue(), HashingHelper.Utf8NoBom);
                }

                return new ProcessExecutionResult(0, string.Empty, string.Empty, false);
            }

            return new ProcessExecutionResult(1, string.Empty, "Unexpected command", false);
        }
    }
}
