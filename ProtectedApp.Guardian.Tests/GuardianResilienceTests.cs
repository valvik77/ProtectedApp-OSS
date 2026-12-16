using ProtectedApp.Service;
using System.Security.Principal;
using Xunit;

namespace ProtectedApp.Guardian.Tests;

public sealed class GuardianResilienceTests
{
    private const string TestSigner = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    [Theory]
    [InlineData(1, 15)]
    [InlineData(2, 30)]
    [InlineData(4, 60)]
    [InlineData(60, 60)]
    public void AutomaticCloseWarning_OnlyUsesTheFinalPartOfTheInterval(int configuredMinutes,
        int expectedWarningSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedWarningSeconds),
            GuardianEnforcer.GetAutomaticCloseWarningLead(TimeSpan.FromMinutes(configuredMinutes)));
    }

    [Fact]
    public void CloseInterval_UsesTheRuleWhenTheNoticeRequestedNoExtension()
    {
        // A client built before the selector existed sends no minutes at all.
        Assert.Equal(TimeSpan.FromMinutes(30), GuardianEnforcer.ResolveCloseInterval(30, null));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(15)]
    [InlineData(60)]
    [InlineData(GuardianEnforcer.MaximumCloseMinutes)]
    public void CloseInterval_HonoursAOneOffExtension(int requestedMinutes)
    {
        Assert.Equal(TimeSpan.FromMinutes(requestedMinutes),
            GuardianEnforcer.ResolveCloseInterval(30, requestedMinutes));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void CloseInterval_RejectsAnExtensionThatWouldNeverClose(int requestedMinutes)
    {
        // Zero or negative minutes would place the deadline in the past or make
        // the session permanent; clamp to the shortest interval the policy allows.
        Assert.Equal(TimeSpan.FromMinutes(1), GuardianEnforcer.ResolveCloseInterval(30, requestedMinutes));
    }

    [Theory]
    [InlineData(GuardianEnforcer.MaximumCloseMinutes + 1)]
    [InlineData(int.MaxValue)]
    public void CloseInterval_CapsAnExtensionAtThePolicyLimit(int requestedMinutes)
    {
        Assert.Equal(TimeSpan.FromMinutes(GuardianEnforcer.MaximumCloseMinutes),
            GuardianEnforcer.ResolveCloseInterval(30, requestedMinutes));
    }

    [Fact]
    public void AutomaticCloseWarning_IgnoresThePointerMoveNeededToDismissIt()
    {
        var warning = new DateTimeOffset(2026, 9, 16, 12, 0, 0, TimeSpan.Zero);

        Assert.True(GuardianEnforcer.ShouldIgnoreActivityAfterWarning(warning, warning.AddSeconds(5)));
        Assert.False(GuardianEnforcer.ShouldIgnoreActivityAfterWarning(warning, warning.AddSeconds(6)));
        Assert.False(GuardianEnforcer.ShouldIgnoreActivityAfterWarning(null, warning.AddSeconds(1)));
    }

    [Fact]
    public void AutomaticCloseRestartShield_OnlyCoversTheImmediateHelperRestart()
    {
        var closedAt = new DateTimeOffset(2026, 9, 16, 12, 0, 0, TimeSpan.Zero);

        Assert.True(GuardianEnforcer.IsWithinAutomaticCloseRestartShield(closedAt, closedAt.AddSeconds(5)));
        Assert.False(GuardianEnforcer.IsWithinAutomaticCloseRestartShield(closedAt, closedAt.AddSeconds(6)));
    }

    [Fact]
    public void TamperAuditTrail_DetectsDeletedOrAlteredHistory()
    {
        var root = Path.Combine(Path.GetTempPath(), "ProtectedApp", Guid.NewGuid().ToString("N"));
        var previousOverride = Environment.GetEnvironmentVariable("PROTECTEDAPP_GUARDIAN_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("PROTECTEDAPP_GUARDIAN_DATA_DIR", root);
            TamperState.SignalTamper("Prueba de auditoría");
            Assert.True(File.Exists(Path.Combine(root, "Policy", "guardian-tamper-audit.key")));
            Assert.True(File.Exists(Path.Combine(root, "guardian-tamper-audit.json")));
            Assert.True(TamperState.IsAuditTrailValid());

            File.WriteAllText(Path.Combine(root, "guardian-tamper-audit.json"), "[]");
            Assert.False(TamperState.IsAuditTrailValid());
        }
        finally
        {
            Environment.SetEnvironmentVariable("PROTECTEDAPP_GUARDIAN_DATA_DIR", previousOverride);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void IntegrityBaseline_RestoresMissingGateFromVerifiedRecoveryCopy()
    {
        var root = Path.Combine(Path.GetTempPath(), "ProtectedApp", Guid.NewGuid().ToString("N"));
        var guardian = Path.Combine(root, "Service", "ProtectedApp.Guardian.exe");
        var gate = Path.Combine(root, "ProtectedApp.Gate.exe");
        var manifest = Path.Combine(root, "guardian-integrity.json");
        var recovery = Path.Combine(root, "Recovery");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(guardian)!);
            File.WriteAllText(guardian, "guardian-original");
            File.WriteAllText(gate, "gate-original");

            var baseline = GuardianIntegrity.InitializeBaseline(guardian, gate, manifest, recovery,
                signerReader: _ => TestSigner, expectedSignerReader: () => TestSigner);
            Assert.False(baseline.Detected);
            File.Delete(gate);

            var restored = GuardianIntegrity.VerifyAndRepair(guardian, gate, manifest, recovery,
                signerReader: _ => TestSigner, expectedSignerReader: () => TestSigner);
            Assert.True(restored.Detected);
            Assert.True(restored.Repaired, restored.Detail);
            Assert.Equal("gate-original", File.ReadAllText(gate));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void IntegrityBaseline_DoesNotRestoreFromModifiedRecoveryCopy()
    {
        var root = Path.Combine(Path.GetTempPath(), "ProtectedApp", Guid.NewGuid().ToString("N"));
        var guardian = Path.Combine(root, "Service", "ProtectedApp.Guardian.exe");
        var gate = Path.Combine(root, "ProtectedApp.Gate.exe");
        var manifest = Path.Combine(root, "guardian-integrity.json");
        var recovery = Path.Combine(root, "Recovery");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(guardian)!);
            File.WriteAllText(guardian, "guardian-original");
            File.WriteAllText(gate, "gate-original");
            _ = GuardianIntegrity.InitializeBaseline(guardian, gate, manifest, recovery,
                signerReader: _ => TestSigner, expectedSignerReader: () => TestSigner);
            File.WriteAllText(gate, "gate-modified");
            File.WriteAllText(Path.Combine(recovery, "ProtectedApp.Gate.exe"), "recovery-modified");

            var result = GuardianIntegrity.VerifyAndRepair(guardian, gate, manifest, recovery,
                signerReader: _ => TestSigner, expectedSignerReader: () => TestSigner);
            Assert.True(result.Detected);
            Assert.False(result.Repaired);
            Assert.Equal("gate-modified", File.ReadAllText(gate));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void IntegrityBaseline_IsNeverCreatedByAnOrdinaryVerification()
    {
        var root = Path.Combine(Path.GetTempPath(), "ProtectedApp", Guid.NewGuid().ToString("N"));
        var guardian = Path.Combine(root, "Service", "ProtectedApp.Guardian.exe");
        var gate = Path.Combine(root, "ProtectedApp.Gate.exe");
        var manifest = Path.Combine(root, "guardian-integrity.json");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(guardian)!);
            File.WriteAllText(guardian, "modified-guardian");
            File.WriteAllText(gate, "modified-gate");
            var result = GuardianIntegrity.VerifyAndRepair(guardian, gate, manifest, Path.Combine(root, "Recovery"));
            Assert.True(result.Detected);
            Assert.False(File.Exists(manifest));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void UnsignedDevelopmentIdentity_IsTheSignerOfAnExecutableWithoutASignature()
    {
        var exe = FindBuiltGuardianExecutable();
        Assert.False(string.IsNullOrWhiteSpace(exe));
        Assert.Equal(GuardianIntegrity.UnsignedDevelopmentIdentity, GuardianIntegrity.GetSignerThumbprint(exe!));

        var root = Path.Combine(Path.GetTempPath(), "ProtectedApp.UnsignedIdentity.Tests", Guid.NewGuid().ToString("N"));
        var guardian = Path.Combine(root, "ProtectedApp.Guardian.exe");
        var gate = Path.Combine(root, "ProtectedApp.Gate.exe");
        Directory.CreateDirectory(root);
        try
        {
            File.Copy(exe!, guardian);
            File.Copy(exe!, gate);
            var baseline = GuardianIntegrity.InitializeBaseline(guardian, gate,
                Path.Combine(root, "guardian-integrity.json"), Path.Combine(root, "Recovery"),
                expectedSignerReader: () => GuardianIntegrity.UnsignedDevelopmentIdentity);
            Assert.False(baseline.Detected, baseline.Detail);
            var verified = GuardianIntegrity.VerifyAndRepair(guardian, gate,
                Path.Combine(root, "guardian-integrity.json"), Path.Combine(root, "Recovery"),
                expectedSignerReader: () => GuardianIntegrity.UnsignedDevelopmentIdentity);
            Assert.False(verified.Detected, verified.Detail);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static string? FindBuiltGuardianExecutable()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ProtectedApp.Service", "ProtectedApp.Service.csproj")))
            {
                foreach (var configuration in new[] { "Release", "Debug" })
                {
                    var exe = Path.Combine(dir.FullName, "ProtectedApp.Service", "bin", "x64", configuration,
                        "net10.0-windows", "win-x64", "ProtectedApp.Guardian.exe");
                    if (File.Exists(exe)) return exe;
                }
            }
            dir = dir.Parent;
        }
        return null;
    }

    [Fact]
    public void AuthenticodeBinding_RejectsAFileThatWasNeverSigned()
    {
        var path = Path.Combine(Path.GetTempPath(), "ProtectedApp.Authenticode.Tests", Guid.NewGuid().ToString("N") + ".exe");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            File.WriteAllText(path, "not a signed image");
            Assert.False(GuardianIntegrity.AuthenticodeBindsToFile(path));
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void IntegrityBaseline_RejectsMissingSignerIdentity()
    {
        var root = Path.Combine(Path.GetTempPath(), "ProtectedApp", Guid.NewGuid().ToString("N"));
        var guardian = Path.Combine(root, "Service", "ProtectedApp.Guardian.exe");
        var gate = Path.Combine(root, "ProtectedApp.Gate.exe");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(guardian)!);
            File.WriteAllText(guardian, "guardian-original");
            File.WriteAllText(gate, "gate-original");

            var result = GuardianIntegrity.InitializeBaseline(guardian, gate,
                Path.Combine(root, "guardian-integrity.json"), Path.Combine(root, "Recovery"),
                signerReader: _ => TestSigner, expectedSignerReader: () => null);

            Assert.True(result.Detected);
            Assert.False(result.Repaired);
            Assert.False(File.Exists(Path.Combine(root, "guardian-integrity.json")));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void ExpectedServiceCommandLine_UsesQuotedGuardianAndApplicationPaths()
    {
        var commandLine = ServiceConfiguration.BuildExpectedBinaryPath(
            @"C:\ProgramData\ProtectedApp\Service\ProtectedApp.Guardian.exe",
            @"C:\Program Files\ProtectedApp\ProtectedApp.exe");

        Assert.Equal(
            "\"C:\\ProgramData\\ProtectedApp\\Service\\ProtectedApp.Guardian.exe\" --app \"C:\\Program Files\\ProtectedApp\\ProtectedApp.exe\"",
            commandLine);
    }

    [Fact]
    public void ExpectedServiceRecoveryPlan_RestartsImmediatelyAndWithBackoff()
    {
        Assert.Equal(new uint[] { 0, 1_000, 5_000 },
            ServiceConfiguration.ExpectedRecoveryDelaysMilliseconds);
    }

    [Fact]
    public void HealthWatchArguments_KeepTheApplicationPathAsOneArgument()
    {
        var arguments = GuardianSystemDiagnostics.BuildHealthWatchArguments(
            @"C:\Program Files\ProtectedApp\ProtectedApp.exe");

        Assert.Equal("--health-watch --app \"C:\\Program Files\\ProtectedApp\\ProtectedApp.exe\"", arguments);
    }

    [SystemIntegrationFact]
    [Trait("Category", "SystemIntegration")]
    public void InstalledGuardianSupervisor_IsHealthy_WhenExplicitlyRequestedAndElevated()
    {
        var guardianPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "ProtectedApp", "Service", "ProtectedApp.Guardian.exe");
        var appPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "ProtectedApp", "ProtectedApp.exe");
        var diagnostic = GuardianSystemDiagnostics.CheckHealthTask(guardianPath, appPath);
        if (!diagnostic.Healthy)
        {
            Assert.True(GuardianSystemDiagnostics.TryRepairHealthTask(guardianPath, appPath, out var repairDetail),
                $"La reparación de la tarea SYSTEM falló: {repairDetail}");
            diagnostic = GuardianSystemDiagnostics.CheckHealthTask(guardianPath, appPath);
        }
        Assert.True(diagnostic.Healthy, diagnostic.Detail);
        Assert.True(File.Exists(guardianPath), $"No se encuentra {guardianPath}");
        Assert.True(File.Exists(appPath), $"No se encuentra {appPath}");
        Assert.True(ServiceConfiguration.IsExpectedConfiguration(guardianPath, appPath),
            "El servicio Guardian no conserva su inicio, comando o recuperación esperados.");
    }
}
