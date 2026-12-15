namespace AiHids.Collectors;

public static class CommandLineParser
{
    private static readonly string[] ExecutableExtensions =
        [".exe", ".dll", ".sys", ".com", ".bat", ".cmd", ".ps1", ".vbs", ".js", ".msc", ".scr"];

    public static (string? ExecutablePath, string? Arguments) SplitExecutableAndArguments(string? commandText)
    {
        if (string.IsNullOrWhiteSpace(commandText))
        {
            return (null, null);
        }

        string trimmed = commandText.Trim();
        if (trimmed.StartsWith('"'))
        {
            int closing = trimmed.IndexOf('"', 1);
            if (closing > 1)
            {
                string exe = trimmed[1..closing].Trim();
                string args = closing + 1 < trimmed.Length ? trimmed[(closing + 1)..].Trim() : string.Empty;
                return (exe, string.IsNullOrEmpty(args) ? null : args);
            }
        }

        // Unquoted: try matching known executable extensions first, handling spaces in paths cleanly.
        int searchStart = 0;
        while (searchStart < trimmed.Length)
        {
            int spaceIdx = trimmed.IndexOf(' ', searchStart);
            string candidate = spaceIdx < 0 ? trimmed : trimmed[..spaceIdx];
            string lower = candidate.ToLowerInvariant();

            if (ExecutableExtensions.Any(ext => lower.EndsWith(ext, StringComparison.Ordinal)))
            {
                string? resolved = ResolveIfLocalCandidate(candidate);
                if (resolved is not null || spaceIdx < 0)
                {
                    string args = spaceIdx >= 0 && spaceIdx + 1 < trimmed.Length
                        ? trimmed[(spaceIdx + 1)..].Trim()
                        : string.Empty;
                    return (candidate, string.IsNullOrEmpty(args) ? null : args);
                }
            }

            if (spaceIdx < 0)
            {
                break;
            }
            searchStart = spaceIdx + 1;
        }

        // Fallback: first whitespace token.
        int firstSpace = trimmed.IndexOf(' ');
        if (firstSpace < 0)
        {
            return (trimmed, null);
        }

        string first = trimmed[..firstSpace];
        string rest = trimmed[(firstSpace + 1)..].Trim();
        return (first, string.IsNullOrEmpty(rest) ? null : rest);
    }

    public static string? NormalizeWindowsPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return null;
        }

        string path = rawPath.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (path.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            path = path[4..];
        }
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal) &&
                 path.Length > 6 &&
                 char.IsLetter(path[4]) &&
                 path[5] == ':')
        {
            path = path[4..];
        }

        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (path.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
        {
            path = Path.Combine(windowsDir, path[@"\SystemRoot\".Length..]);
        }
        else if (path.StartsWith(@"SystemRoot\", StringComparison.OrdinalIgnoreCase))
        {
            path = Path.Combine(windowsDir, path[@"SystemRoot\".Length..]);
        }
        else if (path.StartsWith(@"system32\", StringComparison.OrdinalIgnoreCase))
        {
            path = Path.Combine(windowsDir, path);
        }
        else if (path.StartsWith(@"SysWOW64\", StringComparison.OrdinalIgnoreCase))
        {
            path = Path.Combine(windowsDir, path);
        }

        path = Environment.ExpandEnvironmentVariables(path);

        // Reject device/pipe paths before Path.GetFullPath touches them.
        if (path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            path.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
        {
            return path;
        }

        // If bare filename like "svchost.exe", check System32 / Windows directory.
        if (!Path.IsPathRooted(path) && !path.Contains('\\') && !path.Contains('/'))
        {
            string sys32Candidate = Path.Combine(Environment.SystemDirectory, path);
            if (File.Exists(sys32Candidate))
            {
                return sys32Candidate;
            }

            string winCandidate = Path.Combine(windowsDir, path);
            if (File.Exists(winCandidate))
            {
                return winCandidate;
            }
        }

        return path;
    }

    private static string? ResolveIfLocalCandidate(string candidate)
    {
        string? normalized = NormalizeWindowsPath(candidate);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        if (normalized.StartsWith(@"\\", StringComparison.Ordinal) || normalized.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            return File.Exists(normalized) ? normalized : null;
        }
        catch
        {
            return null;
        }
    }
}
