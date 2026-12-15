using System.Security.AccessControl;
using System.Security.Principal;

namespace AiHids.Install;

public static class AclManager
{
    public static void ApplyDataDirectoryAcls(
        string dataDir,
        string analysisDir,
        string codexUserAccount,
        string collectorAccount)
    {
        SecurityIdentifier systemSid = new(WellKnownSidType.LocalSystemSid, null);
        SecurityIdentifier adminsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);
        IdentityReference codexUserSid = ResolveAccountSid(codexUserAccount);
        IdentityReference collectorSid = ResolveAccountSid(collectorAccount);

        string configDir = Path.Combine(dataDir, "config");
        string casesDir = Path.Combine(dataDir, "cases");
        string stateDir = Path.Combine(dataDir, "state");
        string logsDir = Path.Combine(dataDir, "logs");

        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(configDir);
        Directory.CreateDirectory(casesDir);
        Directory.CreateDirectory(stateDir);
        Directory.CreateDirectory(logsDir);
        Directory.CreateDirectory(analysisDir);

        // Root DataDir: SYSTEM + Admins Full, Collector + CodexUser Traverse/Read.
        SetProtectedDirectoryAcl(dataDir, [
            Rule(systemSid, FileSystemRights.FullControl),
            Rule(adminsSid, FileSystemRights.FullControl),
            Rule(collectorSid, FileSystemRights.ReadAndExecute),
            Rule(codexUserSid, FileSystemRights.ReadAndExecute)
        ]);

        // ConfigDir: SYSTEM + Admins Full; Collector & CodexUser ReadOnly.
        SetProtectedDirectoryAcl(configDir, [
            Rule(systemSid, FileSystemRights.FullControl),
            Rule(adminsSid, FileSystemRights.FullControl),
            Rule(collectorSid, FileSystemRights.ReadAndExecute),
            Rule(codexUserSid, FileSystemRights.ReadAndExecute)
        ]);

        // CasesDir: immutable for Codex user (ReadOnly!). Collector + SYSTEM + Admins FullControl.
        SetProtectedDirectoryAcl(casesDir, [
            Rule(systemSid, FileSystemRights.FullControl),
            Rule(adminsSid, FileSystemRights.FullControl),
            Rule(collectorSid, FileSystemRights.FullControl),
            Rule(codexUserSid, FileSystemRights.ReadAndExecute)
        ]);

        // StateDir: Collector writes health/host_id; CodexUser reads status/health.
        SetProtectedDirectoryAcl(stateDir, [
            Rule(systemSid, FileSystemRights.FullControl),
            Rule(adminsSid, FileSystemRights.FullControl),
            Rule(collectorSid, FileSystemRights.FullControl),
            Rule(codexUserSid, FileSystemRights.ReadAndExecute)
        ]);

        // LogsDir: Collector + SYSTEM + Admins write; CodexUser ReadOnly.
        SetProtectedDirectoryAcl(logsDir, [
            Rule(systemSid, FileSystemRights.FullControl),
            Rule(adminsSid, FileSystemRights.FullControl),
            Rule(collectorSid, FileSystemRights.FullControl),
            Rule(codexUserSid, FileSystemRights.ReadAndExecute)
        ]);

        // AnalysisDir (%LOCALAPPDATA%\AI-HIDS\analysis): CodexUser + SYSTEM + Admins FullControl.
        SetProtectedDirectoryAcl(analysisDir, [
            Rule(systemSid, FileSystemRights.FullControl),
            Rule(adminsSid, FileSystemRights.FullControl),
            Rule(codexUserSid, FileSystemRights.FullControl)
        ]);
    }

    public static void ApplyAppDirectoryAcls(string appDir, string codexUserAccount, string collectorAccount)
    {
        if (!Directory.Exists(appDir)) return;

        SecurityIdentifier systemSid = new(WellKnownSidType.LocalSystemSid, null);
        SecurityIdentifier adminsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);
        IdentityReference codexUserSid = ResolveAccountSid(codexUserAccount);
        IdentityReference collectorSid = ResolveAccountSid(collectorAccount);

        SetProtectedDirectoryAcl(appDir, [
            Rule(systemSid, FileSystemRights.FullControl),
            Rule(adminsSid, FileSystemRights.FullControl),
            Rule(collectorSid, FileSystemRights.ReadAndExecute),
            Rule(codexUserSid, FileSystemRights.ReadAndExecute)
        ]);
    }

    private static FileSystemAccessRule Rule(IdentityReference identity, FileSystemRights rights) =>
        new(identity, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow);

    private static void SetProtectedDirectoryAcl(string path, IEnumerable<FileSystemAccessRule> rules)
    {
        var dirInfo = new DirectoryInfo(path);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (FileSystemAccessRule r in rules)
        {
            security.AddAccessRule(r);
        }

        dirInfo.SetAccessControl(security);
    }

    public static IdentityReference ResolveAccountSid(string account)
    {
        string normalized = account.Trim();
        if (normalized.Equals("LocalService", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals(@"NT AUTHORITY\LOCAL SERVICE", StringComparison.OrdinalIgnoreCase))
        {
            return new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
        }

        if (normalized.Equals("System", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals("LocalSystem", StringComparison.OrdinalIgnoreCase) ||
            normalized.Equals(@"NT AUTHORITY\SYSTEM", StringComparison.OrdinalIgnoreCase))
        {
            return new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        }

        var ntAccount = new NTAccount(normalized);
        return ntAccount.Translate(typeof(SecurityIdentifier));
    }
}
