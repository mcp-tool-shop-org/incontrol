using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using InControl.Core.Storage;

namespace InControl.Core.Plugins;

/// <summary>
/// Plugin package format (.icplugin) for distribution.
/// Structure:
///   manifest.json   - Plugin manifest
///   plugin.dll      - Main assembly (optional, for compiled plugins)
///   assets/         - Static assets (icons, templates, etc.)
///   README.md       - Documentation (optional)
///   LICENSE         - License file (required)
///   SIGNATURE       - Package signature (optional, for trusted sources)
/// </summary>
public sealed class PluginPackage
{
    /// <summary>
    /// File extension for plugin packages.
    /// </summary>
    public const string Extension = ".icplugin";

    /// <summary>
    /// Shared JSON options for manifest serialization.
    /// </summary>
    internal static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// Maximum package size (50 MB).
    /// </summary>
    public const long MaxPackageSize = 50 * 1024 * 1024;

    /// <summary>
    /// Maximum allowed uncompressed size for manifest.json (1 MB).
    /// </summary>
    public const long MaxManifestBytes = 1024 * 1024;

    /// <summary>
    /// Maximum allowed uncompressed size for SIGNATURE (64 KB).
    /// </summary>
    public const long MaxSignatureBytes = 64 * 1024;

    /// <summary>
    /// Required files in a valid package.
    /// </summary>
    private static readonly string[] RequiredFiles = ["manifest.json", "LICENSE"];

    /// <summary>
    /// Forbidden file patterns (security).
    /// </summary>
    private static readonly string[] ForbiddenPatterns = [
        "*.exe", "*.bat", "*.cmd", "*.ps1", "*.vbs", "*.js",
        "*.msi", "*.msp", "*.com", "*.scr", "*.pif"
    ];

    public PluginManifest Manifest { get; }
    public string PackagePath { get; }
    public long PackageSize { get; }
    public string PackageHash { get; }
    public bool HasSignature { get; }
    public IReadOnlyList<string> Contents { get; }

    private PluginPackage(
        PluginManifest manifest,
        string packagePath,
        long packageSize,
        string packageHash,
        bool hasSignature,
        IReadOnlyList<string> contents)
    {
        Manifest = manifest;
        PackagePath = packagePath;
        PackageSize = packageSize;
        PackageHash = packageHash;
        HasSignature = hasSignature;
        Contents = contents;
    }

    /// <summary>
    /// Opens and validates a plugin package.
    /// Without trusted public keys, <see cref="HasSignature"/> is always false.
    /// </summary>
    public static Task<PluginPackageResult> OpenAsync(string packagePath, CancellationToken ct = default) =>
        OpenAsync(packagePath, trustedPublicKeys: null, ct);

    /// <summary>
    /// Opens and validates a plugin package, verifying any <c>SIGNATURE</c> entry
    /// cryptographically against <paramref name="trustedPublicKeys"/> (PEM-encoded ECDSA or RSA public keys).
    /// </summary>
    public static async Task<PluginPackageResult> OpenAsync(
        string packagePath,
        IEnumerable<string>? trustedPublicKeys,
        CancellationToken ct = default)
    {
        if (!File.Exists(packagePath))
        {
            return PluginPackageResult.Failed($"Package not found: {packagePath}");
        }

        if (!packagePath.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
        {
            return PluginPackageResult.Failed($"Invalid package extension. Expected: {Extension}");
        }

        var fileInfo = new FileInfo(packagePath);
        if (fileInfo.Length > MaxPackageSize)
        {
            return PluginPackageResult.Failed($"Package exceeds maximum size of {MaxPackageSize / 1024 / 1024} MB");
        }

        try
        {
            // Compute package hash
            var hash = await ComputeHashAsync(packagePath, ct);

            using var archive = ZipFile.OpenRead(packagePath);

            if (archive.Entries.Count > SafeZipOptions.PluginDefault.MaxEntryCount)
            {
                return PluginPackageResult.Failed(
                    $"Package exceeds maximum allowed entry count ({SafeZipOptions.PluginDefault.MaxEntryCount})");
            }

            // Get contents list
            var contents = archive.Entries.Select(e => e.FullName).ToList();

            // Check for required files
            foreach (var required in RequiredFiles)
            {
                if (!contents.Any(c => c.Equals(required, StringComparison.OrdinalIgnoreCase)))
                {
                    return PluginPackageResult.Failed($"Missing required file: {required}");
                }
            }

            // Check for forbidden files
            foreach (var entry in contents)
            {
                foreach (var pattern in ForbiddenPatterns)
                {
                    if (MatchesPattern(entry, pattern))
                    {
                        return PluginPackageResult.Failed($"Forbidden file type: {entry}");
                    }
                }
            }

            // Read and validate manifest through bounded streaming reader
            var manifestEntry = archive.Entries.FirstOrDefault(
                e => e.FullName.Equals("manifest.json", StringComparison.OrdinalIgnoreCase));
            if (manifestEntry == null)
            {
                return PluginPackageResult.Failed("Missing manifest.json");
            }

            PluginManifest manifest;
            {
                var json = await SafeZipExtractor.ReadEntryTextBoundedAsync(
                    manifestEntry,
                    MaxManifestBytes,
                    ct: ct).ConfigureAwait(false);
                var parsed = JsonSerializer.Deserialize<PluginManifest>(json, ManifestJsonOptions);

                if (parsed == null)
                {
                    return PluginPackageResult.Failed("Failed to parse manifest.json");
                }

                manifest = parsed;
            }

            // Validate manifest
            var validator = new ManifestValidator();
            var validation = validator.Validate(manifest);
            if (!validation.IsValid)
            {
                return PluginPackageResult.Failed($"Invalid manifest: {string.Join(", ", validation.Errors)}");
            }

            // Verify cryptographic signature if present and trusted public keys are supplied
            var hasSignature = await VerifySignatureAsync(archive, trustedPublicKeys, ct).ConfigureAwait(false);

            var package = new PluginPackage(
                manifest,
                packagePath,
                fileInfo.Length,
                hash,
                hasSignature,
                contents);

            return PluginPackageResult.Succeeded(package);
        }
        catch (InvalidDataException ex)
        {
            return PluginPackageResult.Failed($"Invalid or corrupted package archive: {ex.Message}");
        }
        catch (Exception ex)
        {
            return PluginPackageResult.Failed($"Failed to open package: {ex.Message}");
        }
    }

    /// <summary>
    /// Signs an existing <c>.icplugin</c> package archive using an ECDSA private key and embeds
    /// the cryptographic signature in the archive's <c>SIGNATURE</c> entry.
    /// </summary>
    public static async Task SignPackageAsync(string packagePath, ECDsa privateKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePath);
        ArgumentNullException.ThrowIfNull(privateKey);

        using var archive = ZipFile.Open(packagePath, ZipArchiveMode.Update);
        var digest = await ComputeCanonicalContentDigestAsync(archive, ct).ConfigureAwait(false);
        var signatureBytes = privateKey.SignData(digest, HashAlgorithmName.SHA256);
        WriteSignatureEntry(archive, "ECDSA-SHA256", signatureBytes);
    }

    /// <summary>
    /// Signs an existing <c>.icplugin</c> package archive using an RSA private key (PSS + SHA-256)
    /// and embeds the cryptographic signature in the archive's <c>SIGNATURE</c> entry.
    /// </summary>
    public static async Task SignPackageAsync(string packagePath, RSA privateKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePath);
        ArgumentNullException.ThrowIfNull(privateKey);

        using var archive = ZipFile.Open(packagePath, ZipArchiveMode.Update);
        var digest = await ComputeCanonicalContentDigestAsync(archive, ct).ConfigureAwait(false);
        var signatureBytes = privateKey.SignData(digest, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        WriteSignatureEntry(archive, "RSA-PSS-SHA256", signatureBytes);
    }

    /// <summary>
    /// Extracts the package to a directory safely via a staging directory after re-verifying
    /// the archive's SHA-256 hash. Any existing installation is left untouched on failure.
    /// </summary>
    public async Task<PluginInstallResult> ExtractToAsync(string targetDirectory, CancellationToken ct = default)
    {
        string? stagingDirectory = null;
        string? backupDirectory = null;
        var movedExistingToBackup = false;

        try
        {
            if (string.IsNullOrWhiteSpace(Manifest.Id)
                || Manifest.Id.Contains("..")
                || Manifest.Id.Contains('/')
                || Manifest.Id.Contains('\\'))
            {
                return PluginInstallResult.Failed(Manifest.Id, "Invalid plugin identifier for extraction path.");
            }

            // Recompute and verify package hash immediately before extraction to guard against TOCTOU.
            if (!File.Exists(PackagePath))
            {
                return PluginInstallResult.Failed(Manifest.Id, $"Package not found: {PackagePath}");
            }

            var currentHash = await ComputeHashAsync(PackagePath, ct).ConfigureAwait(false);
            if (!string.Equals(currentHash, PackageHash, StringComparison.OrdinalIgnoreCase))
            {
                return PluginInstallResult.Failed(
                    Manifest.Id,
                    "Package integrity check failed: archive digest changed since it was opened.");
            }

            var fullTargetRoot = Path.GetFullPath(targetDirectory);
            var pluginDirectory = Path.GetFullPath(Path.Combine(fullTargetRoot, Manifest.Id));
            var targetRootWithSep = fullTargetRoot.EndsWith(Path.DirectorySeparatorChar)
                ? fullTargetRoot
                : fullTargetRoot + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            if (!pluginDirectory.StartsWith(targetRootWithSep, comparison))
            {
                return PluginInstallResult.Failed(Manifest.Id, "Plugin target path escapes plugins directory.");
            }

            // Check if already installed
            if (Directory.Exists(pluginDirectory))
            {
                var existingManifestPath = Path.Combine(pluginDirectory, "manifest.json");
                if (File.Exists(existingManifestPath))
                {
                    var existingJson = await File.ReadAllTextAsync(existingManifestPath, ct).ConfigureAwait(false);
                    var existing = JsonSerializer.Deserialize<PluginManifest>(existingJson, ManifestJsonOptions);

                    if (existing != null && existing.Version == Manifest.Version)
                    {
                        return PluginInstallResult.AlreadyInstalled(Manifest.Id, Manifest.Version);
                    }
                }
            }

            Directory.CreateDirectory(fullTargetRoot);

            // Extract into an isolated staging directory first so any zip-slip, zip-bomb,
            // or corruption failure leaves any existing installed plugin untouched.
            stagingDirectory = Path.Combine(fullTargetRoot, $".{Manifest.Id}.staging-{Guid.NewGuid():N}");
            await SafeZipExtractor.ExtractToDirectoryAsync(
                PackagePath,
                stagingDirectory,
                SafeZipOptions.PluginDefault,
                ct).ConfigureAwait(false);

            // Swap staging into the final plugin directory only after extraction succeeds.
            if (Directory.Exists(pluginDirectory))
            {
                backupDirectory = Path.Combine(fullTargetRoot, $".{Manifest.Id}.backup-{Guid.NewGuid():N}");
                Directory.Move(pluginDirectory, backupDirectory);
                movedExistingToBackup = true;
            }

            Directory.Move(stagingDirectory, pluginDirectory);
            stagingDirectory = null;

            if (movedExistingToBackup && backupDirectory != null && Directory.Exists(backupDirectory))
            {
                try
                {
                    Directory.Delete(backupDirectory, recursive: true);
                }
                catch
                {
                    // Best-effort cleanup of previous version backup after successful swap.
                }
            }

            return PluginInstallResult.Succeeded(Manifest.Id, Manifest.Version, pluginDirectory);
        }
        catch (Exception ex)
        {
            if (movedExistingToBackup && backupDirectory != null && Directory.Exists(backupDirectory))
            {
                var pluginDirectory = Path.GetFullPath(Path.Combine(targetDirectory, Manifest.Id));
                if (!Directory.Exists(pluginDirectory))
                {
                    try
                    {
                        Directory.Move(backupDirectory, pluginDirectory);
                    }
                    catch
                    {
                        // Leave backup in place if restore fails.
                    }
                }
            }

            return PluginInstallResult.Failed(Manifest.Id, $"Extraction failed: {ex.Message}");
        }
        finally
        {
            if (stagingDirectory != null && Directory.Exists(stagingDirectory))
            {
                try
                {
                    Directory.Delete(stagingDirectory, recursive: true);
                }
                catch
                {
                    // Best-effort staging cleanup.
                }
            }
        }
    }

    /// <summary>
    /// Creates a plugin package from a directory.
    /// </summary>
    public static async Task<PluginPackageResult> CreateAsync(
        string sourceDirectory,
        string outputPath,
        CancellationToken ct = default)
    {
        // Validate source directory
        if (!Directory.Exists(sourceDirectory))
        {
            return PluginPackageResult.Failed($"Source directory not found: {sourceDirectory}");
        }

        var manifestPath = Path.Combine(sourceDirectory, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            return PluginPackageResult.Failed("Source directory must contain manifest.json");
        }

        var licensePath = Path.Combine(sourceDirectory, "LICENSE");
        if (!File.Exists(licensePath))
        {
            return PluginPackageResult.Failed("Source directory must contain LICENSE file");
        }

        try
        {
            // Read and validate manifest
            var json = await File.ReadAllTextAsync(manifestPath, ct);
            var manifest = JsonSerializer.Deserialize<PluginManifest>(json, ManifestJsonOptions);

            if (manifest == null)
            {
                return PluginPackageResult.Failed("Failed to parse manifest.json");
            }

            var validator = new ManifestValidator();
            var validation = validator.Validate(manifest);
            if (!validation.IsValid)
            {
                return PluginPackageResult.Failed($"Invalid manifest: {string.Join(", ", validation.Errors)}");
            }

            // Check for forbidden files
            var files = Directory.GetFiles(sourceDirectory, "*", SearchOption.AllDirectories);
            foreach (var file in files)
            {
                var relativePath = Path.GetRelativePath(sourceDirectory, file);
                foreach (var pattern in ForbiddenPatterns)
                {
                    if (MatchesPattern(relativePath, pattern))
                    {
                        return PluginPackageResult.Failed($"Forbidden file type: {relativePath}");
                    }
                }
            }

            // Ensure output has correct extension
            if (!outputPath.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
            {
                outputPath = $"{outputPath}{Extension}";
            }

            // Delete existing file
            if (File.Exists(outputPath))
            {
                File.Delete(outputPath);
            }

            // Create package
            ZipFile.CreateFromDirectory(sourceDirectory, outputPath, CompressionLevel.Optimal, includeBaseDirectory: false);

            // Open and return the created package
            return await OpenAsync(outputPath, ct);
        }
        catch (Exception ex)
        {
            return PluginPackageResult.Failed($"Failed to create package: {ex.Message}");
        }
    }

    private static async Task<bool> VerifySignatureAsync(
        ZipArchive archive,
        IEnumerable<string>? trustedPublicKeys,
        CancellationToken ct)
    {
        var signatureEntry = archive.Entries.FirstOrDefault(
            e => e.FullName.Equals("SIGNATURE", StringComparison.OrdinalIgnoreCase));
        if (signatureEntry is null || trustedPublicKeys is null)
        {
            return false;
        }

        var keys = trustedPublicKeys as IReadOnlyCollection<string> ?? trustedPublicKeys.ToList();
        if (keys.Count == 0)
        {
            return false;
        }

        string rawSignature;
        try
        {
            rawSignature = await SafeZipExtractor.ReadEntryTextBoundedAsync(
                signatureEntry,
                MaxSignatureBytes,
                ct: ct).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            return false;
        }

        PluginSignatureEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<PluginSignatureEnvelope>(rawSignature, ManifestJsonOptions);
        }
        catch (JsonException)
        {
            return false;
        }

        if (envelope is null
            || envelope.Version != 1
            || string.IsNullOrWhiteSpace(envelope.Algorithm)
            || string.IsNullOrWhiteSpace(envelope.Signature))
        {
            return false;
        }

        byte[] signatureBytes;
        try
        {
            signatureBytes = Convert.FromBase64String(envelope.Signature);
        }
        catch (FormatException)
        {
            return false;
        }

        var digest = await ComputeCanonicalContentDigestAsync(archive, ct).ConfigureAwait(false);

        foreach (var publicKeyPem in keys)
        {
            if (string.IsNullOrWhiteSpace(publicKeyPem))
            {
                continue;
            }

            if (VerifyDigestWithKey(digest, signatureBytes, envelope.Algorithm, publicKeyPem))
            {
                return true;
            }
        }

        return false;
    }

    private static bool VerifyDigestWithKey(
        byte[] digest,
        byte[] signatureBytes,
        string algorithm,
        string publicKeyPem)
    {
        try
        {
            if (algorithm.Equals("ECDSA-SHA256", StringComparison.OrdinalIgnoreCase))
            {
                using var ecdsa = ECDsa.Create();
                ecdsa.ImportFromPem(publicKeyPem);
                return ecdsa.VerifyData(digest, signatureBytes, HashAlgorithmName.SHA256);
            }

            if (algorithm.Equals("RSA-PSS-SHA256", StringComparison.OrdinalIgnoreCase))
            {
                using var rsa = RSA.Create();
                rsa.ImportFromPem(publicKeyPem);
                return rsa.VerifyData(digest, signatureBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
            }

            return false;
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    private static void WriteSignatureEntry(ZipArchive archive, string algorithm, byte[] signatureBytes)
    {
        var existing = archive.Entries.FirstOrDefault(
            e => e.FullName.Equals("SIGNATURE", StringComparison.OrdinalIgnoreCase));
        existing?.Delete();

        var envelope = new PluginSignatureEnvelope(1, algorithm, Convert.ToBase64String(signatureBytes));
        var json = JsonSerializer.Serialize(envelope, ManifestJsonOptions);

        var entry = archive.CreateEntry("SIGNATURE", CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.Write(json);
    }

    private static async Task<byte[]> ComputeCanonicalContentDigestAsync(ZipArchive archive, CancellationToken ct)
    {
        var opts = SafeZipOptions.PluginDefault;
        var entries = archive.Entries
            .Where(e => !e.FullName.Equals("SIGNATURE", StringComparison.OrdinalIgnoreCase))
            .Where(e => !(string.IsNullOrEmpty(e.Name) && (e.FullName.EndsWith('/') || e.FullName.EndsWith('\\'))))
            .OrderBy(e => e.FullName.Replace('\\', '/'), StringComparer.Ordinal)
            .ToList();

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long totalBytes = 0;
        var lengthPrefix = new byte[8];
        var buffer = new byte[81920];

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();

            var normalizedName = entry.FullName.Replace('\\', '/');
            var nameBytes = Encoding.UTF8.GetBytes(normalizedName);
            hasher.AppendData(nameBytes);
            hasher.AppendData([0]);

            long entryBytes = 0;
            await using var stream = entry.Open();
            using var entryHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int read;
            while ((read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                entryBytes += read;
                if (entryBytes > opts.MaxEntryBytes)
                {
                    throw new InvalidDataException(
                        $"Archive entry '{entry.FullName}' exceeds maximum allowed uncompressed size of {opts.MaxEntryBytes} bytes.");
                }

                totalBytes += read;
                if (totalBytes > opts.MaxTotalBytes)
                {
                    throw new InvalidDataException(
                        $"Archive exceeds maximum allowed total uncompressed size of {opts.MaxTotalBytes} bytes.");
                }

                entryHash.AppendData(buffer, 0, read);
            }

            BinaryPrimitives.WriteInt64LittleEndian(lengthPrefix, entryBytes);
            hasher.AppendData(lengthPrefix);
            hasher.AppendData(entryHash.GetCurrentHash());
        }

        return hasher.GetCurrentHash();
    }

    private sealed record PluginSignatureEnvelope(int Version, string Algorithm, string Signature);

    private static async Task<string> ComputeHashAsync(string filePath, CancellationToken ct)
    {
        using var sha256 = SHA256.Create();
        using var stream = File.OpenRead(filePath);
        var hashBytes = await sha256.ComputeHashAsync(stream, ct);
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    private static bool MatchesPattern(string fileName, string pattern)
    {
        if (pattern.StartsWith("*."))
        {
            var extension = pattern[1..]; // Remove the *
            return fileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase);
        }
        return fileName.Equals(pattern, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Result of opening a plugin package.
/// </summary>
public sealed record PluginPackageResult(
    bool Success,
    PluginPackage? Package,
    string? Error
)
{
    public static PluginPackageResult Succeeded(PluginPackage package) =>
        new(true, package, null);

    public static PluginPackageResult Failed(string error) =>
        new(false, null, error);
}

/// <summary>
/// Result of installing a plugin.
/// </summary>
public sealed record PluginInstallResult(
    string PluginId,
    bool Success,
    bool WasAlreadyInstalled,
    string? Version,
    string? InstallPath,
    string? Error
)
{
    public static PluginInstallResult Succeeded(string pluginId, string version, string installPath) =>
        new(pluginId, true, false, version, installPath, null);

    public static PluginInstallResult AlreadyInstalled(string pluginId, string version) =>
        new(pluginId, true, true, version, null, null);

    public static PluginInstallResult Failed(string pluginId, string error) =>
        new(pluginId, false, false, null, null, error);
}

/// <summary>
/// Information about an installed plugin.
/// </summary>
public sealed record InstalledPluginInfo(
    string PluginId,
    string Version,
    string InstallPath,
    DateTimeOffset InstalledAt,
    string? PackageHash
);

/// <summary>
/// Manages plugin installation and registry.
/// </summary>
public sealed class PluginInstaller
{
    private readonly string _pluginsDirectory;
    private readonly string _registryPath;
    private readonly Dictionary<string, InstalledPluginInfo> _installedPlugins = new();
    private readonly object _lock = new();

    public PluginInstaller(string pluginsDirectory)
    {
        _pluginsDirectory = pluginsDirectory;
        _registryPath = Path.Combine(pluginsDirectory, "registry.json");

        Directory.CreateDirectory(pluginsDirectory);
        LoadRegistry();
    }

    /// <summary>
    /// Gets all installed plugins.
    /// </summary>
    public IReadOnlyList<InstalledPluginInfo> InstalledPlugins
    {
        get
        {
            lock (_lock)
            {
                return _installedPlugins.Values.ToList();
            }
        }
    }

    /// <summary>
    /// Checks if a plugin is installed.
    /// </summary>
    public bool IsInstalled(string pluginId)
    {
        lock (_lock)
        {
            return _installedPlugins.ContainsKey(pluginId);
        }
    }

    /// <summary>
    /// Gets installed plugin info.
    /// </summary>
    public InstalledPluginInfo? GetInstalled(string pluginId)
    {
        lock (_lock)
        {
            return _installedPlugins.TryGetValue(pluginId, out var info) ? info : null;
        }
    }

    /// <summary>
    /// Installs a plugin from a package.
    /// </summary>
    public async Task<PluginInstallResult> InstallAsync(PluginPackage package, CancellationToken ct = default)
    {
        var result = await package.ExtractToAsync(_pluginsDirectory, ct);

        if (result.Success && !result.WasAlreadyInstalled)
        {
            var info = new InstalledPluginInfo(
                package.Manifest.Id,
                package.Manifest.Version,
                result.InstallPath!,
                DateTimeOffset.UtcNow,
                package.PackageHash);

            lock (_lock)
            {
                _installedPlugins[package.Manifest.Id] = info;
            }

            await SaveRegistryAsync(ct);
        }

        return result;
    }

    /// <summary>
    /// Uninstalls a plugin.
    /// </summary>
    public async Task<bool> UninstallAsync(string pluginId, CancellationToken ct = default)
    {
        InstalledPluginInfo? info;
        lock (_lock)
        {
            if (!_installedPlugins.TryGetValue(pluginId, out info))
            {
                return false;
            }

            _installedPlugins.Remove(pluginId);
        }

        try
        {
            if (Directory.Exists(info.InstallPath))
            {
                Directory.Delete(info.InstallPath, recursive: true);
            }

            await SaveRegistryAsync(ct);
            return true;
        }
        catch
        {
            // Restore registry entry on failure
            lock (_lock)
            {
                _installedPlugins[pluginId] = info;
            }
            return false;
        }
    }

    /// <summary>
    /// Loads the manifest for an installed plugin.
    /// </summary>
    public async Task<PluginManifest?> LoadManifestAsync(string pluginId, CancellationToken ct = default)
    {
        InstalledPluginInfo? info;
        lock (_lock)
        {
            if (!_installedPlugins.TryGetValue(pluginId, out info))
            {
                return null;
            }
        }

        var manifestPath = Path.Combine(info.InstallPath, "manifest.json");
        if (!File.Exists(manifestPath))
        {
            return null;
        }

        var json = await File.ReadAllTextAsync(manifestPath, ct);
        return JsonSerializer.Deserialize<PluginManifest>(json, PluginPackage.ManifestJsonOptions);
    }

    private void LoadRegistry()
    {
        if (!File.Exists(_registryPath))
        {
            return;
        }

        try
        {
            var json = File.ReadAllText(_registryPath);
            var entries = JsonSerializer.Deserialize<List<InstalledPluginInfo>>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            if (entries != null)
            {
                lock (_lock)
                {
                    foreach (var entry in entries)
                    {
                        // Verify installation still exists
                        if (Directory.Exists(entry.InstallPath))
                        {
                            _installedPlugins[entry.PluginId] = entry;
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore corrupt registry - will rebuild
        }
    }

    private async Task SaveRegistryAsync(CancellationToken ct)
    {
        List<InstalledPluginInfo> entries;
        lock (_lock)
        {
            entries = _installedPlugins.Values.ToList();
        }

        var json = JsonSerializer.Serialize(entries, new JsonSerializerOptions
        {
            WriteIndented = true
        });

        await File.WriteAllTextAsync(_registryPath, json, ct);
    }
}
