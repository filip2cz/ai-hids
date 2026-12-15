using AiHids.Core.Config;
using Xunit;

namespace AiHids.Tests;

public class ConfigValidatorTests
{
    [Fact]
    public void DefaultConfig_IsValid()
    {
        var cfg = new AiHidsConfig();
        IReadOnlyList<string> errors = ConfigValidator.Validate(cfg);
        Assert.Empty(errors);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(2000)]
    public void IntervalMinutes_OutOfBounds_FailsValidation(int interval)
    {
        var cfg = new AiHidsConfig { IntervalMinutes = interval };
        IReadOnlyList<string> errors = ConfigValidator.Validate(cfg);
        Assert.Contains(errors, e => e.Contains("interval_minutes"));
    }

    [Fact]
    public void AnalysisEnabledWithoutConsent_FailsValidation()
    {
        var cfg = new AiHidsConfig();
        cfg.Analysis.Enabled = true;
        cfg.Analysis.UploadConsent = false;

        IReadOnlyList<string> errors = ConfigValidator.Validate(cfg);
        Assert.Contains(errors, e => e.Contains("upload_consent"));
    }

    [Theory]
    [InlineData("workspace-write")]
    [InlineData("danger-full-access")]
    [InlineData("none")]
    public void NonReadOnlySandbox_FailsValidation(string sandbox)
    {
        var cfg = new AiHidsConfig();
        cfg.Analysis.Sandbox = sandbox;

        IReadOnlyList<string> errors = ConfigValidator.Validate(cfg);
        Assert.Contains(errors, e => e.Contains("sandbox"));
    }

    [Theory]
    [InlineData("SAM")]
    [InlineData(@"SECURITY\Policy")]
    [InlineData(@"SYSTEM\CurrentControlSet\Control\Lsa")]
    [InlineData(@"SOFTWARE\Microsoft\Cryptography\OID")]
    [InlineData(@"SOFTWARE\..\SAM")]
    public void DangerousExtraRegistryAllowlist_FailsValidation(string keyPath)
    {
        var cfg = new AiHidsConfig();
        cfg.ExtraRegistryAllowlist.Add(new RegistryAllowlistRule
        {
            Hive = "HKLM",
            KeyPath = keyPath
        });

        IReadOnlyList<string> errors = ConfigValidator.Validate(cfg);
        Assert.NotEmpty(errors);
    }

    [Fact]
    public void SafeExtraRegistryAllowlist_PassesValidation()
    {
        var cfg = new AiHidsConfig();
        cfg.ExtraRegistryAllowlist.Add(new RegistryAllowlistRule
        {
            Hive = "HKLM",
            KeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run"
        });

        IReadOnlyList<string> errors = ConfigValidator.Validate(cfg);
        Assert.Empty(errors);
    }
}
