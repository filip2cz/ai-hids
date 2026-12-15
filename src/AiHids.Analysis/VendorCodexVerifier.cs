using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiHids.Core;
using AiHids.Core.Snapshots;

namespace AiHids.Analysis;

public sealed class VendorManifest
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = 1;

    [JsonPropertyName("codex_version")]
    public string CodexVersion { get; set; } = AiHidsConstants.BundledCodexVersion;

    [JsonPropertyName("target")]
    public string Target { get; set; } = "x86_64-pc-windows-msvc";

    [JsonPropertyName("entrypoint")]
    public string Entrypoint { get; set; } = @"bin\codex.exe";

    [JsonPropertyName("files")]
    public Dictionary<string, string> Files { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record ProcessExecutionRequest(
    string FileName,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    string? StandardInputText,
    int TimeoutMilliseconds,
    int MaxOutputBytes = 4 * 1024 * 1024);

public sealed record ProcessExecutionResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut);

public interface IProcessRunner
{
    ProcessExecutionResult Run(ProcessExecutionRequest request);
}

public sealed class SystemProcessRunner : IProcessRunner
{
    public ProcessExecutionResult Run(ProcessExecutionRequest request)
    {
        var psi = new ProcessStartInfo
        {
            FileName = request.FileName,
            WorkingDirectory = request.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = request.StandardInputText is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        foreach (string arg in request.Arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = psi };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        int stdoutBytes = 0;
        int stderrBytes = 0;

        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            int len = Encoding.UTF8.GetByteCount(e.Data);
            if (stdoutBytes + len <= request.MaxOutputBytes)
            {
                stdout.AppendLine(e.Data);
                stdoutBytes += len;
            }
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            int len = Encoding.UTF8.GetByteCount(e.Data);
            if (stderrBytes + len <= request.MaxOutputBytes)
            {
                stderr.AppendLine(e.Data);
                stderrBytes += len;
            }
        };

        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start process '{request.FileName}'.");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        if (request.StandardInputText is not null)
        {
            using var writer = new StreamWriter(process.StandardInput.BaseStream, HashingHelper.Utf8NoBom, leaveOpen: false);
            writer.Write(request.StandardInputText);
            writer.Flush();
        }

        bool exited = process.WaitForExit(request.TimeoutMilliseconds);
        if (!exited)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Ignore kill errors if process exited concurrently.
            }

            return new ProcessExecutionResult(-1, stdout.ToString(), stderr.ToString(), TimedOut: true);
        }

        // Wait briefly for async output readers to flush remaining lines.
        process.WaitForExit();
        return new ProcessExecutionResult(process.ExitCode, stdout.ToString(), stderr.ToString(), TimedOut: false);
    }
}

public sealed record VendorVerificationResult(
    bool IsValid,
    string? CodexVersion,
    string? CodexExePath,
    IReadOnlyList<string> Errors);

public static class VendorCodexVerifier
{
    public static VendorVerificationResult VerifyVendorDirectory(AiHidsPaths paths)
    {
        var errors = new List<string>();
        if (!Directory.Exists(paths.VendorCodexDir))
        {
            return new VendorVerificationResult(false, null, null, [$"Bundled Codex directory not found: '{paths.VendorCodexDir}'."]);
        }

        if (!File.Exists(paths.VendorManifestPath))
        {
            return new VendorVerificationResult(false, null, null, [$"Bundled Codex manifest missing: '{paths.VendorManifestPath}'."]);
        }

        VendorManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<VendorManifest>(
                File.ReadAllText(paths.VendorManifestPath, HashingHelper.Utf8NoBom),
                AiHidsConstants.JsonOptions);
        }
        catch (Exception ex)
        {
            return new VendorVerificationResult(false, null, null, [$"Failed to parse vendor-manifest.json: {ex.Message}"]);
        }

        if (manifest is null)
        {
            return new VendorVerificationResult(false, null, null, ["vendor-manifest.json deserialized to null."]);
        }

        if (!string.Equals(manifest.CodexVersion, AiHidsConstants.BundledCodexVersion, StringComparison.Ordinal))
        {
            errors.Add($"Bundled Codex version '{manifest.CodexVersion}' does not match pinned version '{AiHidsConstants.BundledCodexVersion}'.");
        }

        string entrypointPath = Path.GetFullPath(Path.Combine(paths.VendorCodexDir, manifest.Entrypoint));
        string vendorRoot = Path.GetFullPath(paths.VendorCodexDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!entrypointPath.StartsWith(vendorRoot, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("Invalid Codex entrypoint path outside vendor directory.");
        }
        else if (!File.Exists(entrypointPath))
        {
            errors.Add($"Codex executable missing: '{entrypointPath}'.");
        }

        if (manifest.Files.Count == 0)
        {
            errors.Add("vendor-manifest.json contains no file hashes.");
        }

        foreach ((string relPath, string expectedSha) in manifest.Files)
        {
            string fullPath = Path.GetFullPath(Path.Combine(paths.VendorCodexDir, relPath));
            if (!fullPath.StartsWith(vendorRoot, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"Manifest entry escapes vendor directory: '{relPath}'.");
                continue;
            }

            if (!File.Exists(fullPath))
            {
                errors.Add($"Missing bundled Codex component: '{relPath}'.");
                continue;
            }

            string actualSha = HashingHelper.Sha256HexFile(fullPath);
            if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add($"Hash mismatch for bundled Codex component '{relPath}'.");
            }
        }

        return new VendorVerificationResult(
            errors.Count == 0,
            manifest.CodexVersion,
            entrypointPath,
            errors);
    }

    public static (bool Supported, string? VersionOutput, string? Error) VerifyCliSecurityFlags(
        string codexExePath,
        IProcessRunner processRunner,
        string workingDirectory)
    {
        ProcessExecutionResult helpRes = processRunner.Run(new ProcessExecutionRequest(
            codexExePath,
            ["exec", "--help"],
            workingDirectory,
            StandardInputText: null,
            TimeoutMilliseconds: 15000));

        if (helpRes.TimedOut || helpRes.ExitCode != 0)
        {
            return (false, null, $"codex exec --help failed (exit {helpRes.ExitCode}, timedOut={helpRes.TimedOut}).");
        }

        string helpText = helpRes.StandardOutput + "\n" + helpRes.StandardError;
        string[] requiredTokens =
        [
            "--sandbox",
            "read-only",
            "--output-schema",
            "--output-last-message",
            "--skip-git-repo-check"
        ];

        foreach (string token in requiredTokens)
        {
            if (!helpText.Contains(token, StringComparison.Ordinal))
            {
                return (false, null, $"Codex CLI does not advertise required security flag/value '{token}'. Refusing execution.");
            }
        }

        ProcessExecutionResult verRes = processRunner.Run(new ProcessExecutionRequest(
            codexExePath,
            ["--version"],
            workingDirectory,
            StandardInputText: null,
            TimeoutMilliseconds: 10000));

        string verText = verRes.ExitCode == 0 ? verRes.StandardOutput.Trim() : AiHidsConstants.BundledCodexVersion;
        return (true, verText, null);
    }

    public static (bool IsLoggedIn, string StatusMessage) CheckLoginStatus(
        string codexExePath,
        IProcessRunner processRunner,
        string workingDirectory)
    {
        try
        {
            ProcessExecutionResult res = processRunner.Run(new ProcessExecutionRequest(
                codexExePath,
                ["login", "status"],
                workingDirectory,
                StandardInputText: null,
                TimeoutMilliseconds: 10000));

            string msg = (res.StandardOutput + " " + res.StandardError).Trim();
            if (res.ExitCode == 0 && !msg.Contains("Not logged in", StringComparison.OrdinalIgnoreCase))
            {
                return (true, string.IsNullOrWhiteSpace(msg) ? "Logged in" : msg);
            }

            return (false, string.IsNullOrWhiteSpace(msg) ? "Not logged in" : msg);
        }
        catch (Exception ex)
        {
            return (false, $"Failed to check Codex login status: {ex.Message}");
        }
    }
}
