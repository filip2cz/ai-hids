using AiHids.Core.Config;
using AiHids.Core.Security;
using Xunit;

namespace AiHids.Tests;

public class RedactorTests
{
    [Fact]
    public void RedactCommandText_RedactsCommonSecretsAndHeaders()
    {
        string raw = "tool.exe --token secret123 --password \"P@ssw0rd!\" -apikey=abc999 Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjMifQ.sig1234567890 https://alice:hunter2@api.example.com/v1 sk-proj-1234567890abcdef1234";
        RedactionResult res = Redactor.RedactCommandText(raw, redactUsernames: false);

        Assert.True(res.WasRedacted);
        Assert.DoesNotContain("secret123", res.Value);
        Assert.DoesNotContain("P@ssw0rd!", res.Value);
        Assert.DoesNotContain("abc999", res.Value);
        Assert.DoesNotContain("eyJhbGciOi", res.Value);
        Assert.DoesNotContain("hunter2", res.Value);
        Assert.DoesNotContain("sk-proj-1234567890abcdef1234", res.Value);
        Assert.Contains("[REDACTED]", res.Value);
    }

    [Fact]
    public void RedactCommandText_RedactsUserProfilePathsWhenConfigured()
    {
        string raw = @"C:\Users\filip\AppData\Local\Temp\payload.exe --arg 1";
        RedactionResult res = Redactor.RedactCommandText(raw, redactUsernames: true);

        Assert.True(res.WasRedacted);
        Assert.DoesNotContain("filip", res.Value);
        Assert.Contains(@"C:\Users\[REDACTED]\AppData\Local\Temp\payload.exe", res.Value);
    }

    [Fact]
    public void RedactUsername_PreservesBuiltInServiceAccountsAndPseudonymizesUsers()
    {
        RedactionResult sys = Redactor.RedactUsername(@"NT AUTHORITY\LOCAL SERVICE", redactUsernames: true);
        Assert.False(sys.WasRedacted);
        Assert.Equal(@"NT AUTHORITY\LOCAL SERVICE", sys.Value);

        RedactionResult usr = Redactor.RedactUsername(@"CORP\filip", redactUsernames: true);
        Assert.True(usr.WasRedacted);
        Assert.StartsWith("USER_", usr.Value);
        Assert.DoesNotContain("filip", usr.Value);
    }

    [Fact]
    public void ResolveHostname_RespectsRedactionSetting()
    {
        var cfgRedacted = new AiHidsConfig { RedactHostname = true };
        Assert.Equal("[REDACTED]", Redactor.ResolveHostname(cfgRedacted));

        var cfgAlias = new AiHidsConfig { RedactHostname = true, HostnameLabel = "ws-finance-01" };
        Assert.Equal("ws-finance-01", Redactor.ResolveHostname(cfgAlias));
    }
}
