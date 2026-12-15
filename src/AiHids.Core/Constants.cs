using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiHids.Core;

public static class AiHidsConstants
{
    public const string AppName = "AI-HIDS";
    public const string CollectorVersion = "1.0.0";
    public const string CaseFormat = "ai-hids-case";
    public const int CaseSchemaVersion = 1;
    public const int ConfigSchemaVersion = 1;
    public const int AnalysisSchemaVersion = 1;
    public const int ManifestSchemaVersion = 1;
    public const int RedactionRulesVersion = 1;
    public const int RegistryAllowlistVersion = 1;
    public const string BundledCodexVersion = "0.177.4";
    public const string TaskFolderName = @"\AI-HIDS";
    public const string CollectTaskPath = @"\AI-HIDS\Collect";
    public const string AnalyzeTaskPath = @"\AI-HIDS\Analyze";

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}

public static class ExitCodes
{
    public const int Success = 0;
    public const int PartialCollection = 10;
    public const int CollectionFailed = 20;
    public const int AnalysisFailed = 30;
    public const int InvalidConfig = 40;
    public const int IntegrityFailed = 50;
}

public sealed record AiHidsPaths(
    string AppDir,
    string DataDir,
    string AnalysisDir)
{
    public string VendorCodexDir => Path.Combine(AppDir, "vendor", "codex");
    public string VendorManifestPath => Path.Combine(VendorCodexDir, "vendor-manifest.json");
    public string CodexExecutablePath => Path.Combine(VendorCodexDir, "bin", "codex.exe");

    public string ConfigDir => Path.Combine(DataDir, "config");
    public string ConfigFilePath => Path.Combine(ConfigDir, "config.json");
    public string CasesDir => Path.Combine(DataDir, "cases");
    public string StateDir => Path.Combine(DataDir, "state");
    public string HostIdentityPath => Path.Combine(StateDir, "host-identity.json");
    public string HealthFilePath => Path.Combine(StateDir, "health.json");
    public string LogsDir => Path.Combine(DataDir, "logs");

    public string GetCaseAnalysisDir(string caseId) => Path.Combine(AnalysisDir, caseId);

    public static AiHidsPaths Resolve(string? appDirOverride = null, string? dataDirOverride = null, string? analysisDirOverride = null)
    {
        string defaultAppDir = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AI_HIDS_APP_DIR"))
            ? Environment.GetEnvironmentVariable("AI_HIDS_APP_DIR")!
            : ResolveDefaultAppDir();

        string defaultDataDir = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AI_HIDS_DATA_DIR"))
            ? Environment.GetEnvironmentVariable("AI_HIDS_DATA_DIR")!
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AiHidsConstants.AppName);

        string defaultAnalysisDir = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AI_HIDS_ANALYSIS_DIR"))
            ? Environment.GetEnvironmentVariable("AI_HIDS_ANALYSIS_DIR")!
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AiHidsConstants.AppName, "analysis");

        return new AiHidsPaths(
            Path.GetFullPath(appDirOverride ?? defaultAppDir),
            Path.GetFullPath(dataDirOverride ?? defaultDataDir),
            Path.GetFullPath(analysisDirOverride ?? defaultAnalysisDir));
    }

    private static string ResolveDefaultAppDir()
    {
        string programFilesDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            AiHidsConstants.AppName);

        // If running from an installed or portable bundle that already contains vendor/codex, prefer BaseContext.
        string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Directory.Exists(Path.Combine(baseDir, "vendor", "codex")))
        {
            return baseDir;
        }

        if (Directory.Exists(programFilesDir))
        {
            return programFilesDir;
        }

        return baseDir;
    }
}
