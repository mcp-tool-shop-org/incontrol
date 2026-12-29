using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using InControl.Core.Plugins;
using Xunit;

namespace InControl.Core.Tests.Plugins;

/// <summary>
/// Tests for plugin packaging and installation.
/// </summary>
public class PluginPackageTests : IDisposable
{
    private readonly string _testDir;
    private readonly string _pluginsDir;

    public PluginPackageTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"PluginPackageTests_{Guid.NewGuid():N}");
        _pluginsDir = Path.Combine(_testDir, "plugins");
        Directory.CreateDirectory(_testDir);
        Directory.CreateDirectory(_pluginsDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testDir))
            {
                Directory.Delete(_testDir, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    #region Package Opening Tests

    [Fact]
    public async Task OpenAsync_ValidPackage_Succeeds()
    {
        var packagePath = await CreateTestPackageAsync("test-plugin", "1.0.0");

        var result = await PluginPackage.OpenAsync(packagePath);

        Assert.True(result.Success);
        Assert.NotNull(result.Package);
        Assert.Equal("test-plugin", result.Package.Manifest.Id);
        Assert.Equal("1.0.0", result.Package.Manifest.Version);
        Assert.NotEmpty(result.Package.PackageHash);
    }

    [Fact]
    public async Task OpenAsync_MissingFile_Fails()
    {
        var result = await PluginPackage.OpenAsync("/nonexistent/package.icplugin");

        Assert.False(result.Success);
        Assert.Contains("not found", result.Error);
    }

    [Fact]
    public async Task OpenAsync_WrongExtension_Fails()
    {
        var wrongPath = Path.Combine(_testDir, "test.zip");
        File.WriteAllText(wrongPath, "test");

        var result = await PluginPackage.OpenAsync(wrongPath);

        Assert.False(result.Success);
        Assert.Contains("extension", result.Error);
    }

    [Fact]
    public async Task OpenAsync_MissingManifest_Fails()
    {
        var packagePath = Path.Combine(_testDir, "no-manifest.icplugin");
        using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
        {
            var licenseEntry = archive.CreateEntry("LICENSE");
            using var writer = new StreamWriter(licenseEntry.Open());
            writer.Write("MIT License");
        }

        var result = await PluginPackage.OpenAsync(packagePath);

        Assert.False(result.Success);
        Assert.Contains("manifest", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAsync_MissingLicense_Fails()
    {
        var packagePath = Path.Combine(_testDir, "no-license.icplugin");
        using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
        {
            var manifestEntry = archive.CreateEntry("manifest.json");
            using var writer = new StreamWriter(manifestEntry.Open());
            writer.Write(CreateManifestJson("test", "1.0.0"));
        }

        var result = await PluginPackage.OpenAsync(packagePath);

        Assert.False(result.Success);
        Assert.Contains("LICENSE", result.Error);
    }

    [Fact]
    public async Task OpenAsync_ForbiddenFileType_Fails()
    {
        var packagePath = Path.Combine(_testDir, "dangerous.icplugin");
        using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
        {
            AddManifestAndLicense(archive, "test", "1.0.0");

            // Add forbidden file
            var exeEntry = archive.CreateEntry("malware.exe");
            using var writer = new StreamWriter(exeEntry.Open());
            writer.Write("bad stuff");
        }

        var result = await PluginPackage.OpenAsync(packagePath);

        Assert.False(result.Success);
        Assert.Contains("Forbidden", result.Error);
    }

    [Fact]
    public async Task OpenAsync_InvalidManifest_Fails()
    {
        var packagePath = Path.Combine(_testDir, "bad-manifest.icplugin");
        using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
        {
            var manifestEntry = archive.CreateEntry("manifest.json");
            using (var writer = new StreamWriter(manifestEntry.Open()))
            {
                // Invalid: id is empty string
                writer.Write("{ \"id\": \"\", \"name\": \"Bad\", \"version\": \"1.0.0\", \"author\": \"Test\", \"description\": \"Test\", \"riskLevel\": \"ReadOnly\" }");
            }

            var licenseEntry = archive.CreateEntry("LICENSE");
            using (var licenseWriter = new StreamWriter(licenseEntry.Open()))
            {
                licenseWriter.Write("MIT License");
            }
        }

        var result = await PluginPackage.OpenAsync(packagePath);

        Assert.False(result.Success);
        // Fails on either parse failure or validation
        Assert.NotNull(result.Error);
        Assert.True(result.Error.Contains("manifest", StringComparison.OrdinalIgnoreCase) ||
                    result.Error.Contains("parse", StringComparison.OrdinalIgnoreCase) ||
                    result.Error.Contains("Invalid", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task OpenAsync_CorruptedArchive_Fails()
    {
        var packagePath = Path.Combine(_testDir, "corrupt.icplugin");
        await File.WriteAllTextAsync(packagePath, "not a zip file");

        var result = await PluginPackage.OpenAsync(packagePath);

        Assert.False(result.Success);
        Assert.Contains("Invalid", result.Error);
    }

    [Fact]
    public async Task OpenAsync_WithUnsignedSignatureFile_ReturnsHasSignatureFalse()
    {
        var packagePath = Path.Combine(_testDir, "fake-signed.icplugin");
        using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
        {
            AddManifestAndLicense(archive, "signed-plugin", "1.0.0");

            var signatureEntry = archive.CreateEntry("SIGNATURE");
            using var writer = new StreamWriter(signatureEntry.Open());
            writer.Write("signature-data");
        }

        var result = await PluginPackage.OpenAsync(packagePath);

        Assert.True(result.Success);
        Assert.False(result.Package!.HasSignature);
    }

    [Fact]
    public async Task OpenAsync_WithValidEcdsaSignatureAndTrustedKey_ReturnsHasSignatureTrue()
    {
        var packagePath = await CreateTestPackageAsync("ecdsa-signed", "1.0.0");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await PluginPackage.SignPackageAsync(packagePath, key);
        var publicKeyPem = key.ExportSubjectPublicKeyInfoPem();

        var trustedResult = await PluginPackage.OpenAsync(packagePath, [publicKeyPem]);
        Assert.True(trustedResult.Success);
        Assert.True(trustedResult.Package!.HasSignature);

        // Without trusted keys, HasSignature must be false.
        var noKeyResult = await PluginPackage.OpenAsync(packagePath);
        Assert.True(noKeyResult.Success);
        Assert.False(noKeyResult.Package!.HasSignature);

        // With an untrusted key, HasSignature must be false.
        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var untrustedResult = await PluginPackage.OpenAsync(packagePath, [otherKey.ExportSubjectPublicKeyInfoPem()]);
        Assert.True(untrustedResult.Success);
        Assert.False(untrustedResult.Package!.HasSignature);

        // Tampering with an archive entry after signing invalidates the signature.
        using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Update))
        {
            var tampered = archive.CreateEntry("README.md");
            using var writer = new StreamWriter(tampered.Open());
            await writer.WriteAsync("tampered content");
        }

        var tamperedResult = await PluginPackage.OpenAsync(packagePath, [publicKeyPem]);
        Assert.True(tamperedResult.Success);
        Assert.False(tamperedResult.Package!.HasSignature);
    }

    [Fact]
    public async Task OpenAsync_WithValidRsaSignatureAndTrustedKey_ReturnsHasSignatureTrue()
    {
        var packagePath = await CreateTestPackageAsync("rsa-signed", "1.0.0");
        using var rsa = RSA.Create(2048);
        await PluginPackage.SignPackageAsync(packagePath, rsa);

        var result = await PluginPackage.OpenAsync(packagePath, [rsa.ExportSubjectPublicKeyInfoPem()]);

        Assert.True(result.Success);
        Assert.True(result.Package!.HasSignature);
    }

    [Fact]
    public async Task OpenAsync_OversizedManifest_FailsBoundedRead()
    {
        var packagePath = Path.Combine(_testDir, "huge-manifest.icplugin");
        using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
        {
            var manifestEntry = archive.CreateEntry("manifest.json", CompressionLevel.Optimal);
            using (var writer = new StreamWriter(manifestEntry.Open()))
            {
                await writer.WriteAsync("{\"id\":\"big\",\"padding\":\"");
                await writer.WriteAsync(new string('a', (int)PluginPackage.MaxManifestBytes + 4096));
                await writer.WriteAsync("\"}");
            }

            var licenseEntry = archive.CreateEntry("LICENSE");
            using var licenseWriter = new StreamWriter(licenseEntry.Open());
            await licenseWriter.WriteAsync("MIT");
        }

        var result = await PluginPackage.OpenAsync(packagePath);

        Assert.False(result.Success);
        Assert.Contains("uncompressed size", result.Error, StringComparison.OrdinalIgnoreCase);
    }

    #endregion

    #region Package Creation Tests

    [Fact]
    public async Task CreateAsync_ValidSource_Succeeds()
    {
        var sourceDir = await CreateSourceDirectoryAsync("create-test", "2.0.0");
        var outputPath = Path.Combine(_testDir, "output.icplugin");

        var result = await PluginPackage.CreateAsync(sourceDir, outputPath);

        Assert.True(result.Success);
        Assert.NotNull(result.Package);
        Assert.True(File.Exists(outputPath));
        Assert.Equal("create-test", result.Package.Manifest.Id);
    }

    [Fact]
    public async Task CreateAsync_MissingSource_Fails()
    {
        var result = await PluginPackage.CreateAsync("/nonexistent", "output.icplugin");

        Assert.False(result.Success);
        Assert.NotNull(result.Error);
        // Directory does not exist, so we get the "not found" or "must contain" error
    }

    [Fact]
    public async Task CreateAsync_MissingManifest_Fails()
    {
        var sourceDir = Path.Combine(_testDir, "no-manifest-source");
        Directory.CreateDirectory(sourceDir);
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "LICENSE"), "MIT");

        var result = await PluginPackage.CreateAsync(sourceDir, "output.icplugin");

        Assert.False(result.Success);
        Assert.Contains("manifest", result.Error);
    }

    [Fact]
    public async Task CreateAsync_MissingLicense_Fails()
    {
        var sourceDir = Path.Combine(_testDir, "no-license-source");
        Directory.CreateDirectory(sourceDir);
        await File.WriteAllTextAsync(
            Path.Combine(sourceDir, "manifest.json"),
            CreateManifestJson("test", "1.0.0"));

        var result = await PluginPackage.CreateAsync(sourceDir, "output.icplugin");

        Assert.False(result.Success);
        Assert.Contains("LICENSE", result.Error);
    }

    [Fact]
    public async Task CreateAsync_ForbiddenFile_Fails()
    {
        var sourceDir = await CreateSourceDirectoryAsync("forbidden-test", "1.0.0");
        await File.WriteAllTextAsync(Path.Combine(sourceDir, "script.bat"), "echo bad");

        var result = await PluginPackage.CreateAsync(sourceDir, "output.icplugin");

        Assert.False(result.Success);
        Assert.Contains("Forbidden", result.Error);
    }

    [Fact]
    public async Task CreateAsync_AddsExtensionIfMissing()
    {
        var sourceDir = await CreateSourceDirectoryAsync("ext-test", "1.0.0");
        var outputPath = Path.Combine(_testDir, "no-ext");

        var result = await PluginPackage.CreateAsync(sourceDir, outputPath);

        Assert.True(result.Success);
        Assert.True(File.Exists(outputPath + PluginPackage.Extension));
    }

    #endregion

    #region Installation Tests

    [Fact]
    public async Task ExtractToAsync_InstallsPlugin()
    {
        var packagePath = await CreateTestPackageAsync("install-test", "1.0.0");
        var packageResult = await PluginPackage.OpenAsync(packagePath);
        Assert.True(packageResult.Success);

        var result = await packageResult.Package!.ExtractToAsync(_pluginsDir);

        Assert.True(result.Success);
        Assert.False(result.WasAlreadyInstalled);
        Assert.Equal("install-test", result.PluginId);
        Assert.NotNull(result.InstallPath);
        Assert.True(Directory.Exists(result.InstallPath));
        Assert.True(File.Exists(Path.Combine(result.InstallPath, "manifest.json")));
    }

    [Fact]
    public async Task ExtractToAsync_SameVersion_ReportsAlreadyInstalled()
    {
        var packagePath = await CreateTestPackageAsync("already-test", "1.0.0");
        var packageResult = await PluginPackage.OpenAsync(packagePath);

        // Install first time
        var result1 = await packageResult.Package!.ExtractToAsync(_pluginsDir);
        Assert.True(result1.Success);
        Assert.False(result1.WasAlreadyInstalled);

        // Install again
        var result2 = await packageResult.Package!.ExtractToAsync(_pluginsDir);
        Assert.True(result2.Success);
        Assert.True(result2.WasAlreadyInstalled);
    }

    [Fact]
    public async Task ExtractToAsync_NewerVersion_Upgrades()
    {
        // Install v1.0.0
        var package1Path = await CreateTestPackageAsync("upgrade-test", "1.0.0");
        var package1Result = await PluginPackage.OpenAsync(package1Path);
        await package1Result.Package!.ExtractToAsync(_pluginsDir);

        // Install v2.0.0
        var package2Path = await CreateTestPackageAsync("upgrade-test", "2.0.0");
        var package2Result = await PluginPackage.OpenAsync(package2Path);
        var result = await package2Result.Package!.ExtractToAsync(_pluginsDir);

        Assert.True(result.Success);
        Assert.False(result.WasAlreadyInstalled);
        Assert.Equal("2.0.0", result.Version);
    }

    [Fact]
    public async Task ExtractToAsync_WhenPackageModifiedAfterOpen_FailsAndPreservesExistingInstall()
    {
        // Install v1.0.0 first.
        var v1Path = await CreateTestPackageAsync("toctou-test", "1.0.0");
        var v1Open = await PluginPackage.OpenAsync(v1Path);
        var v1Install = await v1Open.Package!.ExtractToAsync(_pluginsDir);
        Assert.True(v1Install.Success);

        // Open v2.0.0, then tamper with the archive file before extracting.
        var v2Path = await CreateTestPackageAsync("toctou-test", "2.0.0");
        var v2Open = await PluginPackage.OpenAsync(v2Path);
        Assert.True(v2Open.Success);

        using (var archive = ZipFile.Open(v2Path, ZipArchiveMode.Update))
        {
            var extra = archive.CreateEntry("injected.txt");
            using var writer = new StreamWriter(extra.Open());
            await writer.WriteAsync("surprise");
        }

        var upgradeResult = await v2Open.Package!.ExtractToAsync(_pluginsDir);

        Assert.False(upgradeResult.Success);
        Assert.Contains("integrity", upgradeResult.Error, StringComparison.OrdinalIgnoreCase);

        // Existing v1.0.0 installation must remain untouched.
        var installedManifest = await File.ReadAllTextAsync(Path.Combine(v1Install.InstallPath!, "manifest.json"));
        Assert.Contains("\"1.0.0\"", installedManifest);
    }

    [Fact]
    public async Task ExtractToAsync_ZipSlipEntry_FailsAndPreservesExistingInstall()
    {
        var v1Path = await CreateTestPackageAsync("slip-test", "1.0.0");
        var v1Open = await PluginPackage.OpenAsync(v1Path);
        var v1Install = await v1Open.Package!.ExtractToAsync(_pluginsDir);
        Assert.True(v1Install.Success);

        var maliciousPath = Path.Combine(_testDir, "slip-test-2.0.0.icplugin");
        using (var archive = ZipFile.Open(maliciousPath, ZipArchiveMode.Create))
        {
            AddManifestAndLicense(archive, "slip-test", "2.0.0");
            var evil = archive.CreateEntry("../escaped.txt");
            using var writer = new StreamWriter(evil.Open());
            await writer.WriteAsync("escaped");
        }

        var openResult = await PluginPackage.OpenAsync(maliciousPath);
        Assert.True(openResult.Success);

        var extractResult = await openResult.Package!.ExtractToAsync(_pluginsDir);

        Assert.False(extractResult.Success);
        Assert.False(File.Exists(Path.Combine(_pluginsDir, "escaped.txt")));
        var installedManifest = await File.ReadAllTextAsync(Path.Combine(v1Install.InstallPath!, "manifest.json"));
        Assert.Contains("\"1.0.0\"", installedManifest);
    }

    [Fact]
    public async Task SignPackageAsync_WithRsaAndResign_VerifiesWithTrustedKeyAndSkipsBlankKeys()
    {
        var packagePath = await CreateTestPackageAsync("rsa-signed", "1.0.0");
        using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Update))
        {
            archive.CreateEntry("assets/");
        }

        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var publicPem = rsa.ExportSubjectPublicKeyInfoPem();

        // Sign twice to exercise replacing an existing SIGNATURE entry.
        await PluginPackage.SignPackageAsync(packagePath, rsa);
        await PluginPackage.SignPackageAsync(packagePath, rsa);

        var verified = await PluginPackage.OpenAsync(packagePath, ["   ", "not-a-valid-pem", publicPem]);
        Assert.True(verified.Success);
        Assert.True(verified.Package!.HasSignature);

        var emptyKeys = await PluginPackage.OpenAsync(packagePath, []);
        Assert.True(emptyKeys.Success);
        Assert.False(emptyKeys.Package!.HasSignature);
    }

    [Theory]
    [InlineData("not valid json")]
    [InlineData("{\"version\":2,\"algorithm\":\"ECDSA-SHA256\",\"signature\":\"AAAA\"}")]
    [InlineData("{\"version\":1,\"algorithm\":\"ECDSA-SHA256\",\"signature\":\"not!!base64\"}")]
    [InlineData("{\"version\":1,\"algorithm\":\"UNKNOWN-ALG\",\"signature\":\"AAAA\"}")]
    public async Task OpenAsync_MalformedOrUnsupportedSignatureEnvelope_ReportsUnsigned(string signaturePayload)
    {
        var packagePath = await CreateTestPackageAsync("bad-sig", "1.0.0");
        using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Update))
        {
            var sig = archive.CreateEntry("SIGNATURE");
            using var writer = new StreamWriter(sig.Open());
            await writer.WriteAsync(signaturePayload);
        }

        using var ecdsa = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var result = await PluginPackage.OpenAsync(packagePath, [ecdsa.ExportSubjectPublicKeyInfoPem()]);

        Assert.True(result.Success);
        Assert.False(result.Package!.HasSignature);
    }

    [Fact]
    public async Task OpenAsync_OversizedSignatureEntry_ReportsUnsigned()
    {
        var packagePath = await CreateTestPackageAsync("huge-sig", "1.0.0");
        using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Update))
        {
            var sig = archive.CreateEntry("SIGNATURE");
            using var writer = new StreamWriter(sig.Open());
            await writer.WriteAsync(new string('A', (int)PluginPackage.MaxSignatureBytes + 256));
        }

        using var ecdsa = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        var result = await PluginPackage.OpenAsync(packagePath, [ecdsa.ExportSubjectPublicKeyInfoPem()]);

        Assert.True(result.Success);
        Assert.False(result.Package!.HasSignature);
    }

    [Fact]
    public async Task ExtractToAsync_WhenPackageDeletedAfterOpen_FailsGracefully()
    {
        var packagePath = await CreateTestPackageAsync("deleted-after-open", "1.0.0");
        var openResult = await PluginPackage.OpenAsync(packagePath);
        Assert.True(openResult.Success);

        File.Delete(packagePath);

        var extractResult = await openResult.Package!.ExtractToAsync(_pluginsDir);
        Assert.False(extractResult.Success);
        Assert.Contains("not found", extractResult.Error, StringComparison.OrdinalIgnoreCase);
    }

    #endregion

    #region PluginInstaller Tests

    [Fact]
    public async Task Installer_InstallAsync_RegistersPlugin()
    {
        var installer = new PluginInstaller(_pluginsDir);
        var packagePath = await CreateTestPackageAsync("installer-test", "1.0.0");
        var packageResult = await PluginPackage.OpenAsync(packagePath);

        var result = await installer.InstallAsync(packageResult.Package!);

        Assert.True(result.Success);
        Assert.True(installer.IsInstalled("installer-test"));
        Assert.NotNull(installer.GetInstalled("installer-test"));
    }

    [Fact]
    public async Task Installer_UninstallAsync_RemovesPlugin()
    {
        var installer = new PluginInstaller(_pluginsDir);
        var packagePath = await CreateTestPackageAsync("uninstall-test", "1.0.0");
        var packageResult = await PluginPackage.OpenAsync(packagePath);
        await installer.InstallAsync(packageResult.Package!);

        var success = await installer.UninstallAsync("uninstall-test");

        Assert.True(success);
        Assert.False(installer.IsInstalled("uninstall-test"));
    }

    [Fact]
    public async Task Installer_LoadManifestAsync_ReturnsManifest()
    {
        var installer = new PluginInstaller(_pluginsDir);
        var packagePath = await CreateTestPackageAsync("manifest-test", "1.5.0");
        var packageResult = await PluginPackage.OpenAsync(packagePath);
        await installer.InstallAsync(packageResult.Package!);

        var manifest = await installer.LoadManifestAsync("manifest-test");

        Assert.NotNull(manifest);
        Assert.Equal("manifest-test", manifest.Id);
        Assert.Equal("1.5.0", manifest.Version);
    }

    [Fact]
    public async Task Installer_PersistsRegistry()
    {
        // Install with first installer instance
        var installer1 = new PluginInstaller(_pluginsDir);
        var packagePath = await CreateTestPackageAsync("persist-test", "1.0.0");
        var packageResult = await PluginPackage.OpenAsync(packagePath);
        await installer1.InstallAsync(packageResult.Package!);

        // Create new installer instance - should load from registry
        var installer2 = new PluginInstaller(_pluginsDir);

        Assert.True(installer2.IsInstalled("persist-test"));
        var info = installer2.GetInstalled("persist-test");
        Assert.NotNull(info);
        Assert.Equal("1.0.0", info.Version);
    }

    [Fact]
    public void Installer_InstalledPlugins_ReturnsAll()
    {
        var installer = new PluginInstaller(_pluginsDir);

        var plugins = installer.InstalledPlugins;

        Assert.NotNull(plugins);
        // Initially empty
        Assert.Empty(plugins);
    }

    #endregion

    #region Helper Methods

    private async Task<string> CreateTestPackageAsync(string pluginId, string version)
    {
        var packagePath = Path.Combine(_testDir, $"{pluginId}-{version}.icplugin");

        using (var archive = ZipFile.Open(packagePath, ZipArchiveMode.Create))
        {
            AddManifestAndLicense(archive, pluginId, version);

            // Add a README
            var readmeEntry = archive.CreateEntry("README.md");
            using var readmeWriter = new StreamWriter(readmeEntry.Open());
            await readmeWriter.WriteAsync($"# {pluginId}\n\nVersion {version}");
        }

        return packagePath;
    }

    private async Task<string> CreateSourceDirectoryAsync(string pluginId, string version)
    {
        var sourceDir = Path.Combine(_testDir, $"source-{pluginId}");
        Directory.CreateDirectory(sourceDir);

        await File.WriteAllTextAsync(
            Path.Combine(sourceDir, "manifest.json"),
            CreateManifestJson(pluginId, version));

        await File.WriteAllTextAsync(
            Path.Combine(sourceDir, "LICENSE"),
            "MIT License\n\nCopyright (c) 2025 Test");

        await File.WriteAllTextAsync(
            Path.Combine(sourceDir, "README.md"),
            $"# {pluginId}\n\nTest plugin.");

        return sourceDir;
    }

    private void AddManifestAndLicense(ZipArchive archive, string pluginId, string version)
    {
        var manifestEntry = archive.CreateEntry("manifest.json");
        using (var writer = new StreamWriter(manifestEntry.Open()))
        {
            writer.Write(CreateManifestJson(pluginId, version));
        }

        var licenseEntry = archive.CreateEntry("LICENSE");
        using (var licenseWriter = new StreamWriter(licenseEntry.Open()))
        {
            licenseWriter.Write("MIT License\n\nCopyright (c) 2025 Test");
        }
    }

    private string CreateManifestJson(string pluginId, string version)
    {
        var manifest = new PluginManifest
        {
            Id = pluginId,
            Name = $"Test Plugin {pluginId}",
            Version = version,
            Author = "Test Author",
            Description = "A test plugin for unit tests",
            RiskLevel = PluginRiskLevel.ReadOnly,
            Permissions = [],
            Capabilities = []
        };

        return JsonSerializer.Serialize(manifest, new JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
        });
    }

    #endregion
}
