using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AiHids.Core.Config;

namespace AiHids.Core.Security;

public sealed record RedactionResult(string? Value, bool WasRedacted);

public sealed record FieldDisclosureItem(
    string Section,
    string Field,
    string TransmittedState,
    string RedactionRule);

public static partial class Redactor
{
    public const string RedactedMarker = "[REDACTED]";

    public static RedactionResult RedactCommandText(string? input, bool redactUsernames)
    {
        if (input is null)
        {
            return new RedactionResult(null, false);
        }

        string current = input;
        bool changed = false;

        current = ApplyRegex(current, CliFlagSecretRegex(), m => $"{m.Groups[1].Value}{m.Groups[2].Value}{RedactedMarker}", ref changed);
        current = ApplyRegex(current, EnvVarSecretRegex(), m => $"{m.Groups[1].Value}={RedactedMarker}", ref changed);
        current = ApplyRegex(current, AuthHeaderRegex(), m => $"{m.Groups[1].Value}{m.Groups[2].Value} {RedactedMarker}", ref changed);
        current = ApplyRegex(current, UrlCredentialsRegex(), m => $"{m.Groups[1].Value}{RedactedMarker}:{RedactedMarker}@", ref changed);
        current = ApplyRegex(current, ConnectionStringSecretRegex(), m => $"{m.Groups[1].Value}={RedactedMarker}", ref changed);
        current = ApplyRegex(current, KnownTokenPrefixRegex(), _ => RedactedMarker, ref changed);
        current = ApplyRegex(current, JwtRegex(), _ => RedactedMarker, ref changed);

        if (redactUsernames)
        {
            current = ApplyRegex(current, WindowsUserProfilePathRegex(), m => $"{m.Groups[1].Value}{RedactedMarker}{m.Groups[3].Value}", ref changed);
        }

        return new RedactionResult(current, changed);
    }

    public static RedactionResult RedactRegistryValue(string? input, bool redactUsernames, int maxChars = 4096, bool applyCommandRules = true)
    {
        if (input is null)
        {
            return new RedactionResult(null, false);
        }

        string value = input;
        bool changed = false;

        if (applyCommandRules)
        {
            RedactionResult cmdRes = RedactCommandText(value, redactUsernames);
            value = cmdRes.Value ?? string.Empty;
            changed = cmdRes.WasRedacted;
        }
        else if (redactUsernames)
        {
            value = ApplyRegex(value, WindowsUserProfilePathRegex(), m => $"{m.Groups[1].Value}{RedactedMarker}{m.Groups[3].Value}", ref changed);
        }

        if (value.Length > maxChars)
        {
            value = value[..maxChars];
        }

        return new RedactionResult(value, changed);
    }

    public static RedactionResult RedactUsername(string? username, bool redactUsernames)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return new RedactionResult(username, false);
        }

        if (!redactUsernames)
        {
            return new RedactionResult(username, false);
        }

        // Keep standard built-in service accounts legible because they are non-identifying and critical for HIDS triage.
        string upper = username.Trim().ToUpperInvariant();
        if (upper is "NT AUTHORITY\\SYSTEM" or "NT AUTHORITY\\LOCAL SERVICE" or "NT AUTHORITY\\NETWORK SERVICE" or "LOCALSYSTEM" or "LOCALSERVICE" or "NETWORKSERVICE")
        {
            return new RedactionResult(username, false);
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(upper));
        string shortHash = Convert.ToHexString(hash)[..8].ToLowerInvariant();
        return new RedactionResult($"USER_{shortHash}", true);
    }

    public static string ResolveHostname(AiHidsConfig config)
    {
        if (!config.RedactHostname)
        {
            return string.IsNullOrWhiteSpace(config.HostnameLabel)
                ? Environment.MachineName
                : config.HostnameLabel.Trim();
        }

        return string.IsNullOrWhiteSpace(config.HostnameLabel)
            ? RedactedMarker
            : config.HostnameLabel.Trim();
    }

    public static IReadOnlyList<FieldDisclosureItem> GetFieldDisclosureSummary(AiHidsConfig config)
    {
        return
        [
            new("Metadata", "host_id", "Lokálně generovaný pseudonym (UUID/hash)", "Nikdy neodhaluje skutečné jméno stroje"),
            new("Metadata", "hostname", config.RedactHostname ? RedactedMarker : "Skutečný název stanice / alias", config.RedactHostname ? "Nahrazeno [REDACTED]" : "Odesílá se dle konfigurace"),
            new("Procesy", "pid, parent_pid, name, image_path, session_id, started_at_utc", "Odesílá se", config.RedactUsernames ? "Cesty pod C:\\Users\\ jsou redigovány" : "Cesty se odesílají v plném znění"),
            new("Procesy", "command_line", config.CollectCommandLine ? "Odesílá se s redakcí" : "Vypnuto (null)", "Vzory --token, --password, -apikey, Authorization, JWT, URL hesla -> [REDACTED]"),
            new("Procesy", "user", config.RedactUsernames ? "Pseudonym USER_<hash> (mimo systémové účty)" : "Název účtu", config.RedactUsernames ? "Pseudonymizace SHA-256" : "Volitelně pseudonymizovatelné"),
            new("Procesy", "sha256, signature", config.HashFiles ? "Hash a stav Authenticode podpisu" : "Vypnuto (null)", "Pouze metadata lokálních souborů, nikoliv obsah souborů"),
            new("Služby", "name, display_name, state, start_mode, start_name, path_name, sha256, signature", "Odesílá se s redakcí", "Argumenty v path_name procházejí stejnou redakcí jako command_line"),
            new("Plánované úlohy", "task_path, name, enabled, state, principal, run_level, triggers, actions", "Odesílá se s redakcí", "Argumenty akcí jsou redigovány; hesla úloh se nikdy neexportují"),
            new("Registr", "Allowlist klíče (Run, RunOnce, Winlogon Shell/Userinit/Notify, IFEO Debugger, Services)", "Odesílá se s redakcí a limity", "Binární hodnoty jen jako délka + SHA-256; nikdy SAM/SECURITY/privátní klíče"),
            new("Vyloučeno", "Proměnné prostředí, paměť procesů, síťová spojení, obsah souborů, klíče Codexu", "Nikdy se nesbírá", "Technicky mimo rozsah sběrných modulů")
        ];
    }

    private static string ApplyRegex(string input, Regex regex, MatchEvaluator evaluator, ref bool changed)
    {
        bool localChanged = false;
        string output = regex.Replace(input, m =>
        {
            localChanged = true;
            return evaluator(m);
        });
        if (localChanged)
        {
            changed = true;
        }
        return output;
    }

    [GeneratedRegex(@"(?i)((?:--|-|\/)(?:token|password|passwd|pwd|secret|api[-_]?key|apikey|access[-_]?token|auth[-_]?token|bearer|client[-_]?secret|key))(\s*[=:]\s*|\s+)(""[^""]*""|'[^']*'|[^\s,;]+)", RegexOptions.CultureInvariant)]
    private static partial Regex CliFlagSecretRegex();

    [GeneratedRegex(@"(?i)\b([A-Z0-9_]*(?:API_KEY|SECRET|TOKEN|PASSWORD|PASSWD|ACCESS_KEY|PRIVATE_KEY)[A-Z0-9_]*)=(""[^""]*""|'[^']*'|[^\s;]+)", RegexOptions.CultureInvariant)]
    private static partial Regex EnvVarSecretRegex();

    [GeneratedRegex(@"(?i)\b(Authorization\s*[:=]\s*)(Bearer|Basic|Token|ApiKey)\s+[^\s""',;]+", RegexOptions.CultureInvariant)]
    private static partial Regex AuthHeaderRegex();

    [GeneratedRegex(@"(?i)(https?:\/\/)([^:\s\/@]+):([^@\s\/]+)@", RegexOptions.CultureInvariant)]
    private static partial Regex UrlCredentialsRegex();

    [GeneratedRegex(@"(?i)\b(Password|Pwd|SharedAccessKey|AccountKey|SecretKey)\s*=\s*[^;\s""']+", RegexOptions.CultureInvariant)]
    private static partial Regex ConnectionStringSecretRegex();

    [GeneratedRegex(@"\b(?:sk-(?:proj-|svcacct-)?[A-Za-z0-9_-]{16,}|ghp_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AKIA[0-9A-Z]{16})\b", RegexOptions.CultureInvariant)]
    private static partial Regex KnownTokenPrefixRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex JwtRegex();

    [GeneratedRegex(@"(?i)([A-Z]:\\Users\\)([^\\/:*?""<>|\r\n]+)(\\?)", RegexOptions.CultureInvariant)]
    private static partial Regex WindowsUserProfilePathRegex();
}
