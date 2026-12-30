using System.Diagnostics;
using System.Text;
using FluentAssertions;
using InControl.Core.Connectivity;
using InControl.Core.Plugins;
using InControl.Core.Security;
using Xunit;

namespace InControl.Core.Tests.Plugins;

/// <summary>
/// Security regression tests covering operator PluginPermissionPolicy enforcement in
/// PluginHost and PluginSandbox, symlink / NTFS junction canonicalization in PathBoundary,
/// and bounded streaming file I/O limits.
/// </summary>
public sealed class PluginPolicyAndSymlinkSecurityTests : IDisposable
{
    private readonly string _root;
    private readonly string _storage;
    private readonly string _allowed;
    private readonly string _outside;
    private readonly string _policyPath;
    private readonly ConnectivityManager _connectivity;
    private readonly InMemoryPluginAuditLog _audit = new();
    private readonly PluginPermissionPolicy _policy;

    public PluginPolicyAndSymlinkSecurityTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "plugin-sec-" + Guid.NewGuid().ToString("N"));
        _storage = Path.Combine(_root, "storage");
        _allowed = Path.Combine(_root, "allowed");
        _outside = Path.Combine(_root, "outside");
        _policyPath = Path.Combine(_root, "policy.json");

        Directory.CreateDirectory(_allowed);
        Directory.CreateDirectory(_outside);

        _connectivity = new ConnectivityManager(new StubGateway(), Path.Combine(_root, "connectivity.json"));
        _connectivity.SetMode(ConnectivityMode.Connected);
        _policy = new PluginPermissionPolicy(_policyPath);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            TryDeleteDirectoryWithLinks(_root);
        }
    }

    private static PluginManifest Manifest(string id, params PluginPermission[] permissions) => new()
    {
        Id = id,
        Version = "1.0.0",
        Name = "Security Test Plugin",
        Author = "Tests",
        Description = "Security test plugin",
        RiskLevel = PluginRiskLevel.Network,
        Permissions = permissions
    };

    private static PluginPermission Perm(PermissionType type, PermissionAccess access, string? scope = null) =>
        new() { Type = type, Access = access, Scope = scope };

    #region PluginHost operator policy enforcement

    [Fact]
    public async Task PluginHost_LoadPluginAsync_RejectsBlockedPluginAndAudits()
    {
        const string pluginId = "com.test.blocked-load";
        _policy.SetTrustLevel(pluginId, PluginTrustLevel.Blocked);

        var sandbox = new PluginSandbox(_connectivity, _storage, _audit, _policy);
        using var host = new PluginHost(sandbox, _audit, _policy);
        var instance = new RecordingPluginInstance();

        var result = await host.LoadPluginAsync(Manifest(pluginId), instance);

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("blocked");
        host.LoadedPlugins.Should().BeEmpty();
        instance.Initialized.Should().BeFalse();
        _audit.GetEntriesByType(PluginAuditEventType.Error)
            .Should().ContainSingle(e => e.PluginId == pluginId && e.ActionId == "Load blocked");
    }

    [Fact]
    public async Task PluginHost_ExecuteAsync_RejectsPluginBlockedAfterLoadAndAudits()
    {
        const string pluginId = "com.test.blocked-exec";
        _policy.SetTrustLevel(pluginId, PluginTrustLevel.Trusted);

        var sandbox = new PluginSandbox(_connectivity, _storage, _audit, _policy);
        using var host = new PluginHost(sandbox, _audit);
        var instance = new RecordingPluginInstance();

        (await host.LoadPluginAsync(Manifest(pluginId), instance)).Success.Should().BeTrue();

        // Operator blocks the plugin after it is already loaded.
        _policy.SetTrustLevel(pluginId, PluginTrustLevel.Blocked);

        var result = await host.ExecuteAsync(pluginId, "do-work", new Dictionary<string, object?>());

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("blocked");
        instance.Executions.Should().Be(0);
        _audit.GetEntriesByType(PluginAuditEventType.Error)
            .Should().ContainSingle(e => e.PluginId == pluginId && e.ActionId == "do-work");
    }

    #endregion

    #region PluginPermissionPolicy Trusted and Deny-first precedence

    [Fact]
    public void CheckPermission_TrustedPluginAllowsUnlessExplicitDenyOrConsentOverrides()
    {
        const string pluginId = "com.test.trusted-override";
        _policy.SetTrustLevel(pluginId, PluginTrustLevel.Trusted);

        // Trusted plugin allows permissions with no explicit rule.
        _policy.CheckPermission(pluginId, PermissionType.File, PermissionAccess.Read, Path.Combine(_allowed, "a.txt"))
            .IsAllowed.Should().BeTrue();

        // Explicit Deny rule overrides Trusted trust level.
        var secretSubdir = Path.Combine(_allowed, "secrets");
        _policy.AddPermissionRule(pluginId,
            new PermissionRule(PermissionType.File, PermissionAccess.Read, secretSubdir, PermissionDecision.Deny));

        var denied = _policy.CheckPermission(pluginId, PermissionType.File, PermissionAccess.Read, Path.Combine(secretSubdir, "key.txt"));
        denied.IsAllowed.Should().BeFalse();
        denied.DenialReason.Should().Contain("denied");

        // Deny also overrides an overlapping broader Allow rule.
        _policy.AddPermissionRule(pluginId,
            new PermissionRule(PermissionType.File, PermissionAccess.Read, _allowed, PermissionDecision.Allow));
        _policy.CheckPermission(pluginId, PermissionType.File, PermissionAccess.Read, Path.Combine(secretSubdir, "key.txt"))
            .IsAllowed.Should().BeFalse();
        _policy.CheckPermission(pluginId, PermissionType.File, PermissionAccess.Read, Path.Combine(_allowed, "public.txt"))
            .IsAllowed.Should().BeTrue();

        // AskAlways requires consent even on a Trusted plugin.
        _policy.AddPermissionRule(pluginId,
            new PermissionRule(PermissionType.Network, PermissionAccess.Write, "https://api.example.com", PermissionDecision.AskAlways));
        var consent = _policy.CheckPermission(pluginId, PermissionType.Network, PermissionAccess.Write, "https://api.example.com/v1");
        consent.IsAllowed.Should().BeFalse();
        consent.RequiresOperatorConsent.Should().BeTrue();

        // Unknown enum decision falls back cleanly to NotConfigured.
        _policy.AddPermissionRule(pluginId,
            new PermissionRule(PermissionType.Memory, PermissionAccess.Read, null, (PermissionDecision)99));
        var unknownDecision = _policy.CheckPermission(pluginId, PermissionType.Memory, PermissionAccess.Read);
        unknownDecision.IsAllowed.Should().BeFalse();
        unknownDecision.RequiresOperatorConsent.Should().BeFalse();
    }

    #endregion

    #region PluginSandbox strict fail-closed policy enforcement

    [Fact]
    public async Task Sandbox_DefaultOmittedPolicy_FailsClosedAcrossAllCapabilities()
    {
        var file = Path.Combine(_allowed, "note.txt");
        await File.WriteAllTextAsync(file, "secret");

        var sandbox = new PluginSandbox(_connectivity, _storage, _audit);
        using var context = sandbox.CreateContext(Manifest(
            "com.test.failclosed",
            Perm(PermissionType.File, PermissionAccess.Read, _allowed),
            Perm(PermissionType.File, PermissionAccess.Write, _allowed),
            Perm(PermissionType.Network, PermissionAccess.Read, "https://api.example.com"),
            Perm(PermissionType.Memory, PermissionAccess.Read),
            Perm(PermissionType.Memory, PermissionAccess.Write)));

        context.HasPermission(PermissionType.File, PermissionAccess.Read, file).Should().BeFalse();
        context.HasPermission(PermissionType.Network, PermissionAccess.Read, "https://api.example.com/data").Should().BeFalse();
        context.HasPermission(PermissionType.Memory, PermissionAccess.Read).Should().BeFalse();

        context.Files.IsPathPermitted(file, PermissionAccess.Read).Should().BeFalse();
        (await context.Files.ReadAsync(file)).Success.Should().BeFalse();
        (await context.Files.WriteAsync(Path.Combine(_allowed, "out.txt"), "data")).Success.Should().BeFalse();
        (await context.Files.ListAsync(_allowed)).Success.Should().BeFalse();

        context.Network.IsEndpointPermitted("https://api.example.com/data").Should().BeFalse();
        (await context.Network.RequestAsync("https://api.example.com/data", "GET", null, "fetch")).Success.Should().BeFalse();

        (await context.Memory.StoreAsync("k", "v")).Should().BeFalse();
        (await context.Memory.RetrieveAsync("k")).Should().BeNull();
        (await context.Memory.SearchAsync("v")).Should().BeEmpty();

        _audit.GetStatistics().DeniedResourceAccesses.Should().BeGreaterThanOrEqualTo(7);

        // Mutating an in-memory default policy never writes to disk and updates in-memory state cleanly.
        var inMemoryPolicy = new PluginPermissionPolicy();
        inMemoryPolicy.SetTrustLevel("com.test.mem", PluginTrustLevel.Trusted);
        inMemoryPolicy.CheckPermission("com.test.mem", PermissionType.Memory, PermissionAccess.Read).IsAllowed.Should().BeTrue();
    }

    [Theory]
    [InlineData(PermissionDecision.Deny)]
    [InlineData(PermissionDecision.AskOnce)]
    [InlineData(PermissionDecision.AskAlways)]
    public async Task Sandbox_DeniedOrConsentRequiredRule_BlocksManifestDeclaredCapabilities(PermissionDecision decision)
    {
        const string pluginId = "com.test.rule-enforced";
        var file = Path.Combine(_allowed, "data.txt");
        await File.WriteAllTextAsync(file, "hello");

        _policy.AddPermissionRule(pluginId, new PermissionRule(PermissionType.File, PermissionAccess.Read, _allowed, decision));
        _policy.AddPermissionRule(pluginId, new PermissionRule(PermissionType.File, PermissionAccess.Write, _allowed, decision));
        _policy.AddPermissionRule(pluginId, new PermissionRule(PermissionType.Network, PermissionAccess.Read, "https://api.example.com", decision));
        _policy.AddPermissionRule(pluginId, new PermissionRule(PermissionType.Memory, PermissionAccess.Read, null, decision));
        _policy.AddPermissionRule(pluginId, new PermissionRule(PermissionType.Memory, PermissionAccess.Write, null, decision));

        var sandbox = new PluginSandbox(_connectivity, _storage, _audit, _policy);
        using var context = sandbox.CreateContext(Manifest(
            pluginId,
            Perm(PermissionType.File, PermissionAccess.Read, _allowed),
            Perm(PermissionType.File, PermissionAccess.Write, _allowed),
            Perm(PermissionType.Network, PermissionAccess.Read, "https://api.example.com"),
            Perm(PermissionType.Memory, PermissionAccess.Read),
            Perm(PermissionType.Memory, PermissionAccess.Write)));

        context.HasPermission(PermissionType.File, PermissionAccess.Read, file).Should().BeFalse();
        (await context.Files.ReadAsync(file)).Success.Should().BeFalse();
        (await context.Files.WriteAsync(file, "overwrite")).Success.Should().BeFalse();
        (await context.Files.ListAsync(_allowed)).Success.Should().BeFalse();
        (await context.Network.RequestAsync("https://api.example.com/v1", "GET", null, "test")).Success.Should().BeFalse();
        (await context.Memory.StoreAsync("k", "v")).Should().BeFalse();
        (await context.Memory.RetrieveAsync("k")).Should().BeNull();
        (await File.ReadAllTextAsync(file)).Should().Be("hello");
    }

    [Fact]
    public async Task Sandbox_ExplicitAllowRule_GrantsOnlyMatchingCapability()
    {
        const string pluginId = "com.test.explicit-allow";
        var file = Path.Combine(_allowed, "ok.txt");
        await File.WriteAllTextAsync(file, "allowed-content");

        _policy.AddPermissionRule(pluginId, new PermissionRule(PermissionType.File, PermissionAccess.Read, _allowed, PermissionDecision.Allow));

        var sandbox = new PluginSandbox(_connectivity, _storage, _audit, _policy);
        using var context = sandbox.CreateContext(Manifest(
            pluginId,
            Perm(PermissionType.File, PermissionAccess.Read, _allowed),
            Perm(PermissionType.File, PermissionAccess.Write, _allowed)));

        var read = await context.Files.ReadAsync(file);
        read.Success.Should().BeTrue();
        read.Content.Should().Be("allowed-content");

        // Write was declared in manifest but not allowed by policy -> denied.
        var write = await context.Files.WriteAsync(file, "mutated");
        write.Success.Should().BeFalse();
        (await File.ReadAllTextAsync(file)).Should().Be("allowed-content");
    }

    [Fact]
    public async Task Sandbox_WithNullAuditLog_ExercisesAllFileAndNetworkPathsCleanly()
    {
        const string trustedId = "com.test.null-audit-trusted";
        const string deniedId = "com.test.null-audit-denied";
        _policy.SetTrustLevel(trustedId, PluginTrustLevel.Trusted);
        _policy.AddPermissionRule(deniedId, new PermissionRule(PermissionType.File, PermissionAccess.Read, _allowed, PermissionDecision.Deny));
        _policy.AddPermissionRule(deniedId, new PermissionRule(PermissionType.File, PermissionAccess.Write, _allowed, PermissionDecision.Deny));
        _policy.AddPermissionRule(deniedId, new PermissionRule(PermissionType.Network, PermissionAccess.Read, "https://api.example.com", PermissionDecision.AskAlways));

        var limits = new PluginFileLimits(MaxReadBytes: 8, MaxWriteBytes: 8);
        var sandbox = new PluginSandbox(_connectivity, _storage, auditLog: null, permissionPolicy: _policy, fileLimits: limits);

        var okFile = Path.Combine(_allowed, "ok.txt");
        var bigFile = Path.Combine(_allowed, "big.txt");
        await File.WriteAllTextAsync(okFile, "1234", new UTF8Encoding(false));
        await File.WriteAllTextAsync(bigFile, "123456789", new UTF8Encoding(false));

        // 1. Trusted plugin with null audit log: success, escaping, oversized, missing/IO error, and drive-root scope.
        using var trustedCtx = sandbox.CreateContext(Manifest(
            trustedId,
            Perm(PermissionType.File, PermissionAccess.Read, _allowed),
            Perm(PermissionType.File, PermissionAccess.Write, _allowed),
            Perm(PermissionType.Network, PermissionAccess.Read, "https://api.example.com")));

        (await trustedCtx.Files.ReadAsync(okFile)).Success.Should().BeTrue();
        (await trustedCtx.Files.ReadAsync(bigFile)).Success.Should().BeFalse();
        (await trustedCtx.Files.ReadAsync(Path.Combine(_allowed, "does-not-exist.txt"))).Success.Should().BeFalse();
        (await trustedCtx.Files.ReadAsync(Path.Combine(_outside, "escape.txt"))).Success.Should().BeFalse();
        (await trustedCtx.Files.ReadAsync("bad\0path")).Success.Should().BeFalse();

        (await trustedCtx.Files.WriteAsync(Path.Combine(_allowed, "small.txt"), "ok")).Success.Should().BeTrue();
        (await trustedCtx.Files.WriteAsync(Path.Combine(_allowed, "too-big.txt"), "123456789")).Success.Should().BeFalse();
        (await trustedCtx.Files.WriteAsync(Path.Combine(_allowed, "no-such-dir", "fail.txt"), "ok")).Success.Should().BeFalse();
        (await trustedCtx.Files.WriteAsync(Path.Combine(_outside, "escape.txt"), "ok")).Success.Should().BeFalse();
        (await trustedCtx.Files.WriteAsync("bad\0path", "ok")).Success.Should().BeFalse();

        (await trustedCtx.Files.ListAsync(_allowed)).Success.Should().BeTrue();
        (await trustedCtx.Files.ListAsync(Path.Combine(_allowed, "no-such-dir"))).Success.Should().BeFalse();
        (await trustedCtx.Files.ListAsync(_outside)).Success.Should().BeFalse();
        (await trustedCtx.Files.ListAsync("bad\0path")).Success.Should().BeFalse();

        (await trustedCtx.Network.RequestAsync("https://api.example.com/v1", "GET", null, "fetch")).Success.Should().BeTrue();

        // 2. Denied/consent plugin with null audit log.
        using var deniedCtx = sandbox.CreateContext(Manifest(
            deniedId,
            Perm(PermissionType.File, PermissionAccess.Read, _allowed),
            Perm(PermissionType.File, PermissionAccess.Write, _allowed),
            Perm(PermissionType.Network, PermissionAccess.Read, "https://api.example.com")));

        (await deniedCtx.Files.ReadAsync(okFile)).Success.Should().BeFalse();
        (await deniedCtx.Files.WriteAsync(okFile, "no")).Success.Should().BeFalse();
        (await deniedCtx.Files.ListAsync(_allowed)).Success.Should().BeFalse();
        (await deniedCtx.Network.RequestAsync("https://api.example.com/v1", "GET", null, "fetch")).Success.Should().BeFalse();

        // 3. Drive-root scope exercises root path trimming and trailing-separator preservation.
        var driveRoot = Path.GetPathRoot(_allowed)!;
        using var rootScopeCtx = sandbox.CreateContext(Manifest(
            trustedId,
            Perm(PermissionType.File, PermissionAccess.Read, driveRoot)));
        rootScopeCtx.Files.IsPathPermitted(okFile, PermissionAccess.Read).Should().BeTrue();
    }

    #endregion

    #region Bounded file I/O limits

    [Fact]
    public void Sandbox_InvalidFileLimits_ThrowArgumentOutOfRange()
    {
        var badRead = () => new PluginSandbox(_connectivity, _storage, fileLimits: new PluginFileLimits(MaxReadBytes: 0));
        var badWrite = () => new PluginSandbox(_connectivity, _storage, fileLimits: new PluginFileLimits(MaxWriteBytes: -1));

        badRead.Should().Throw<ArgumentOutOfRangeException>();
        badWrite.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task Files_ReadAsync_EnforcesConfiguredMaxReadBytesAndAuditsViolation()
    {
        const string pluginId = "com.test.read-cap";
        _policy.SetTrustLevel(pluginId, PluginTrustLevel.Trusted);
        var limits = new PluginFileLimits(MaxReadBytes: 16, MaxWriteBytes: 16);
        var sandbox = new PluginSandbox(_connectivity, _storage, _audit, _policy, limits);
        using var context = sandbox.CreateContext(Manifest(pluginId, Perm(PermissionType.File, PermissionAccess.Read, _allowed)));

        var exactFile = Path.Combine(_allowed, "exact.txt");
        var tooLargeFile = Path.Combine(_allowed, "large.txt");
        await File.WriteAllTextAsync(exactFile, new string('a', 16), new UTF8Encoding(false));
        await File.WriteAllTextAsync(tooLargeFile, new string('b', 17), new UTF8Encoding(false));

        var ok = await context.Files.ReadAsync(exactFile);
        ok.Success.Should().BeTrue();
        ok.Content.Should().HaveLength(16);

        var rejected = await context.Files.ReadAsync(tooLargeFile);
        rejected.Success.Should().BeFalse();
        rejected.Error.Should().Contain("maximum allowed read size");
        _audit.GetRecentEntries()
            .Should().Contain(e => e.ResourceType == ResourceAccessType.FileRead && e.Success == false && e.Details!.Contains("maximum allowed read size"));
    }

    [Fact]
    public async Task Files_WriteAsync_EnforcesUtf8ByteLimitBeforeWritingAndAuditsViolation()
    {
        const string pluginId = "com.test.write-cap";
        _policy.SetTrustLevel(pluginId, PluginTrustLevel.Trusted);
        var limits = new PluginFileLimits(MaxReadBytes: 1024, MaxWriteBytes: 10);
        var sandbox = new PluginSandbox(_connectivity, _storage, _audit, _policy, limits);
        using var context = sandbox.CreateContext(Manifest(pluginId, Perm(PermissionType.File, PermissionAccess.Write, _allowed)));

        var target = Path.Combine(_allowed, "bounded.txt");

        // 4 four-byte emoji characters = 16 UTF-8 bytes > 10-byte cap even though string.Length == 8.
        var multiByte = "🚀🚀🚀🚀";
        var rejected = await context.Files.WriteAsync(target, multiByte);

        rejected.Success.Should().BeFalse();
        rejected.Error.Should().Contain("maximum allowed write size");
        File.Exists(target).Should().BeFalse("oversized write must be rejected before creating or overwriting target");
        _audit.GetRecentEntries()
            .Should().Contain(e => e.ResourceType == ResourceAccessType.FileWrite && e.Success == false && e.Details!.Contains("maximum allowed write size"));

        var accepted = await context.Files.WriteAsync(target, "0123456789");
        accepted.Success.Should().BeTrue();
        (await File.ReadAllTextAsync(target)).Should().Be("0123456789");
    }

    #endregion

    #region Symlink and NTFS junction escape prevention

    [Fact]
    public async Task Files_EscapingDirectoryLinkOrJunction_BlocksReadWriteAndList()
    {
        const string pluginId = "com.test.junction-escape";
        _policy.SetTrustLevel(pluginId, PluginTrustLevel.Trusted);

        var outsideSecret = Path.Combine(_outside, "secret.txt");
        await File.WriteAllTextAsync(outsideSecret, "top-secret");

        var linkDir = Path.Combine(_allowed, "escape-link");
        CreateDirectoryLinkOrJunction(linkDir, _outside);

        var sandbox = new PluginSandbox(_connectivity, _storage, _audit, _policy);
        using var context = sandbox.CreateContext(Manifest(
            pluginId,
            Perm(PermissionType.File, PermissionAccess.Read, _allowed),
            Perm(PermissionType.File, PermissionAccess.Write, _allowed)));

        var escapedExisting = Path.Combine(linkDir, "secret.txt");
        var escapedNewFile = Path.Combine(linkDir, "nested", "new-payload.txt");

        PathBoundary.IsInside(linkDir, _allowed).Should().BeFalse();
        PathBoundary.IsInside(escapedExisting, _allowed).Should().BeFalse();
        PathBoundary.IsInside(escapedNewFile, _allowed).Should().BeFalse();

        context.Files.IsPathPermitted(escapedExisting, PermissionAccess.Read).Should().BeFalse();
        context.Files.IsPathPermitted(escapedNewFile, PermissionAccess.Write).Should().BeFalse();

        (await context.Files.ReadAsync(escapedExisting)).Success.Should().BeFalse();
        (await context.Files.ListAsync(linkDir)).Success.Should().BeFalse();
        (await context.Files.WriteAsync(Path.Combine(linkDir, "pwn.txt"), "bad")).Success.Should().BeFalse();
        File.Exists(Path.Combine(_outside, "pwn.txt")).Should().BeFalse();
    }

    [Fact]
    public async Task Files_InternalDirectoryLinkOrJunction_InsideRootIsAllowed()
    {
        const string pluginId = "com.test.junction-inside";
        _policy.SetTrustLevel(pluginId, PluginTrustLevel.Trusted);

        var innerSub = Path.Combine(_allowed, "real-sub");
        Directory.CreateDirectory(innerSub);
        var innerFile = Path.Combine(innerSub, "ok.txt");
        await File.WriteAllTextAsync(innerFile, "inside-ok");

        var internalLink = Path.Combine(_allowed, "alias-sub");
        CreateDirectoryLinkOrJunction(internalLink, innerSub);

        var sandbox = new PluginSandbox(_connectivity, _storage, _audit, _policy);
        using var context = sandbox.CreateContext(Manifest(
            pluginId,
            Perm(PermissionType.File, PermissionAccess.Read, _allowed),
            Perm(PermissionType.File, PermissionAccess.Write, _allowed)));

        PathBoundary.IsInside(Path.Combine(internalLink, "ok.txt"), _allowed).Should().BeTrue();
        var read = await context.Files.ReadAsync(Path.Combine(internalLink, "ok.txt"));
        read.Success.Should().BeTrue();
        read.Content.Should().Be("inside-ok");

        var writeTarget = Path.Combine(internalLink, "fresh.txt");
        (await context.Files.WriteAsync(writeTarget, "written")).Success.Should().BeTrue();
        (await File.ReadAllTextAsync(Path.Combine(innerSub, "fresh.txt"))).Should().Be("written");
    }

    [Fact]
    public async Task Files_FileSymlinkAndBrokenSymlink_AreRejectedWhenEscapingOrDangling()
    {
        const string pluginId = "com.test.file-symlink";
        _policy.SetTrustLevel(pluginId, PluginTrustLevel.Trusted);

        var outsideSecret = Path.Combine(_outside, "secret.txt");
        await File.WriteAllTextAsync(outsideSecret, "secret-value");

        var escapingFileLink = Path.Combine(_allowed, "escape.txt");
        var brokenLink = Path.Combine(_allowed, "broken.txt");

        if (!TryCreateFileSymbolicLink(escapingFileLink, outsideSecret)
            || !TryCreateFileSymbolicLink(brokenLink, Path.Combine(_allowed, "does-not-exist.txt")))
        {
            // Non-elevated Windows without Developer Mode cannot create file symlinks;
            // directory junction escape is already verified unconditionally above.
            return;
        }

        var sandbox = new PluginSandbox(_connectivity, _storage, _audit, _policy);
        using var context = sandbox.CreateContext(Manifest(
            pluginId,
            Perm(PermissionType.File, PermissionAccess.Read, _allowed),
            Perm(PermissionType.File, PermissionAccess.Write, _allowed)));

        PathBoundary.IsInside(escapingFileLink, _allowed).Should().BeFalse();
        PathBoundary.IsInside(brokenLink, _allowed).Should().BeFalse();

        (await context.Files.ReadAsync(escapingFileLink)).Success.Should().BeFalse();
        (await context.Files.WriteAsync(escapingFileLink, "tamper")).Success.Should().BeFalse();
        (await context.Files.ReadAsync(brokenLink)).Success.Should().BeFalse();
        (await File.ReadAllTextAsync(outsideSecret)).Should().Be("secret-value");
    }

    [Fact]
    public void PathBoundary_BrokenDirectoryLinkAndLinkLoop_FailClosedOnAllPlatforms()
    {
        // Null byte fails canonical resolution cleanly.
        PathBoundary.IsInside("safe\0escape", _allowed).Should().BeFalse();

        // Broken directory junction / symlink (target removed after creation) fails closed without admin rights.
        var disappearingTarget = Path.Combine(_allowed, "will-be-deleted");
        Directory.CreateDirectory(disappearingTarget);
        var brokenDirLink = Path.Combine(_allowed, "dangling-dir");
        CreateDirectoryLinkOrJunction(brokenDirLink, disappearingTarget);
        Directory.Delete(disappearingTarget);

        PathBoundary.IsInside(brokenDirLink, _allowed).Should().BeFalse();
        PathBoundary.IsInside(Path.Combine(brokenDirLink, "child.txt"), _allowed).Should().BeFalse();

        // Direct mutual directory link cycle triggers OS link-loop resolution failure (IOException -> fail closed).
        var cycle1 = Path.Combine(_allowed, "cycle1");
        var cycle2 = Path.Combine(_allowed, "cycle2");
        CreateDirectoryLinkOrJunction(cycle1, cycle2);
        CreateDirectoryLinkOrJunction(cycle2, cycle1);

        PathBoundary.IsInside(cycle1, _allowed).Should().BeFalse();
        PathBoundary.IsInside(Path.Combine(cycle1, "child.txt"), _allowed).Should().BeFalse();

        // Deep chain of directory links exceeding MaxLinkResolutions (32) also fails closed.
        var dirA = Path.Combine(_allowed, "loopA");
        var dirB = Path.Combine(_allowed, "loopB");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        CreateDirectoryLinkOrJunction(Path.Combine(dirA, "toB"), dirB);
        CreateDirectoryLinkOrJunction(Path.Combine(dirB, "toA"), dirA);

        var deepChain = dirA;
        for (var i = 0; i < 20; i++)
        {
            deepChain = Path.Combine(deepChain, "toB", "toA");
        }

        PathBoundary.IsInside(Path.Combine(deepChain, "file.txt"), _allowed).Should().BeFalse();
    }

    private static void CreateDirectoryLinkOrJunction(string linkPath, string targetPath)
    {
        if (OperatingSystem.IsWindows())
        {
            // NTFS directory junctions do not require Administrator or Developer Mode privileges.
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("mklink");
            psi.ArgumentList.Add("/J");
            psi.ArgumentList.Add(linkPath);
            psi.ArgumentList.Add(targetPath);

            using var proc = Process.Start(psi)!;
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(10_000).Should().BeTrue();
            proc.ExitCode.Should().Be(0, stderr);
        }
        else
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
        }
    }

    private static bool TryCreateFileSymbolicLink(string linkPath, string targetPath)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    private static void TryDeleteDirectoryWithLinks(string path)
    {
        try
        {
            RemoveReparsePointsRecursively(path);
            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private static void RemoveReparsePointsRecursively(string current)
    {
        foreach (var entry in Directory.GetFileSystemEntries(current))
        {
            var attrs = File.GetAttributes(entry);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                if ((attrs & FileAttributes.Directory) != 0)
                    Directory.Delete(entry, recursive: false);
                else
                    File.Delete(entry);
            }
            else if ((attrs & FileAttributes.Directory) != 0)
            {
                RemoveReparsePointsRecursively(entry);
            }
        }
    }

    #endregion

    private sealed class RecordingPluginInstance : IPluginInstance
    {
        public bool Initialized { get; private set; }
        public int Executions { get; private set; }

        public Task InitializeAsync(IPluginContext context, CancellationToken ct = default)
        {
            Initialized = true;
            return Task.CompletedTask;
        }

        public Task<PluginActionResult> ExecuteAsync(
            string actionId,
            IReadOnlyDictionary<string, object?> parameters,
            IPluginContext context,
            CancellationToken ct = default)
        {
            Executions++;
            return Task.FromResult(PluginActionResult.Succeeded("ok"));
        }

        public IReadOnlyList<PluginCapability> GetCapabilities() => [];
    }

    private sealed class StubGateway : INetworkGateway
    {
        public Task<NetworkResponse> SendAsync(NetworkRequest request, CancellationToken ct = default) =>
            Task.FromResult(new NetworkResponse(true, 200, "{}", null, TimeSpan.FromMilliseconds(1)));
    }
}
