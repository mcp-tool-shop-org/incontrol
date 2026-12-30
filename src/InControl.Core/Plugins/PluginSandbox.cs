using System.Text;
using InControl.Core.Connectivity;
using InControl.Core.Security;

namespace InControl.Core.Plugins;

/// <summary>
/// Creates isolated execution contexts for plugins.
/// </summary>
public interface IPluginSandbox
{
    /// <summary>
    /// Creates a sandboxed context for a plugin based on its manifest.
    /// </summary>
    IPluginContext CreateContext(PluginManifest manifest);
}

/// <summary>
/// Sandboxed execution context for a plugin.
/// All resource access is mediated through this context.
/// </summary>
public interface IPluginContext : IDisposable
{
    /// <summary>
    /// The plugin's manifest.
    /// </summary>
    PluginManifest Manifest { get; }

    /// <summary>
    /// Mediated file access.
    /// </summary>
    IPluginFileAccess Files { get; }

    /// <summary>
    /// Mediated network access.
    /// </summary>
    IPluginNetworkAccess Network { get; }

    /// <summary>
    /// Mediated memory access.
    /// </summary>
    IPluginMemoryAccess Memory { get; }

    /// <summary>
    /// Plugin-specific storage.
    /// </summary>
    IPluginStorage Storage { get; }

    /// <summary>
    /// Checks if a permission is granted.
    /// </summary>
    bool HasPermission(PermissionType type, PermissionAccess access, string? scope = null);
}

/// <summary>
/// Mediated file access for plugins.
/// All operations are scoped to declared permissions.
/// </summary>
public interface IPluginFileAccess
{
    /// <summary>
    /// Reads a file if permitted.
    /// </summary>
    Task<PluginFileResult> ReadAsync(string path, CancellationToken ct = default);

    /// <summary>
    /// Writes to a file if permitted.
    /// </summary>
    Task<PluginFileResult> WriteAsync(string path, string content, CancellationToken ct = default);

    /// <summary>
    /// Lists files in a directory if permitted.
    /// </summary>
    Task<PluginFileListResult> ListAsync(string path, CancellationToken ct = default);

    /// <summary>
    /// Checks if a path is accessible.
    /// </summary>
    bool IsPathPermitted(string path, PermissionAccess access);
}

/// <summary>
/// Mediated network access for plugins.
/// All requests go through ConnectivityManager.
/// </summary>
public interface IPluginNetworkAccess
{
    /// <summary>
    /// Whether network access is currently available.
    /// </summary>
    bool IsAvailable { get; }

    /// <summary>
    /// Makes an HTTP request if permitted.
    /// </summary>
    Task<PluginNetworkResult> RequestAsync(
        string endpoint,
        string method,
        string? body,
        string intent,
        CancellationToken ct = default);

    /// <summary>
    /// Checks if an endpoint is permitted.
    /// </summary>
    bool IsEndpointPermitted(string endpoint);
}

/// <summary>
/// Mediated memory access for plugins.
/// </summary>
public interface IPluginMemoryAccess
{
    /// <summary>
    /// Stores a memory item.
    /// </summary>
    Task<bool> StoreAsync(string key, string content, CancellationToken ct = default);

    /// <summary>
    /// Retrieves a memory item.
    /// </summary>
    Task<string?> RetrieveAsync(string key, CancellationToken ct = default);

    /// <summary>
    /// Searches memory.
    /// </summary>
    Task<IReadOnlyList<string>> SearchAsync(string query, int limit = 10, CancellationToken ct = default);
}

/// <summary>
/// Isolated storage for plugin data.
/// </summary>
public interface IPluginStorage
{
    /// <summary>
    /// Stores data in plugin-specific storage.
    /// </summary>
    Task SetAsync(string key, string value, CancellationToken ct = default);

    /// <summary>
    /// Retrieves data from plugin-specific storage.
    /// </summary>
    Task<string?> GetAsync(string key, CancellationToken ct = default);

    /// <summary>
    /// Removes data from plugin-specific storage.
    /// </summary>
    Task<bool> RemoveAsync(string key, CancellationToken ct = default);

    /// <summary>
    /// Lists all keys in plugin-specific storage.
    /// </summary>
    Task<IReadOnlyList<string>> ListKeysAsync(CancellationToken ct = default);

    /// <summary>
    /// Clears all plugin-specific storage.
    /// </summary>
    Task ClearAsync(CancellationToken ct = default);
}

/// <summary>
/// Plugin instance interface - what plugins implement.
/// </summary>
public interface IPluginInstance
{
    /// <summary>
    /// Initializes the plugin with its sandboxed context.
    /// </summary>
    Task InitializeAsync(IPluginContext context, CancellationToken ct = default);

    /// <summary>
    /// Executes an action within the plugin.
    /// </summary>
    Task<PluginActionResult> ExecuteAsync(
        string actionId,
        IReadOnlyDictionary<string, object?> parameters,
        IPluginContext context,
        CancellationToken ct = default);

    /// <summary>
    /// Gets the capabilities (tools) this plugin provides.
    /// </summary>
    IReadOnlyList<PluginCapability> GetCapabilities();
}

/// <summary>
/// Result of a plugin action.
/// </summary>
public sealed record PluginActionResult(
    bool Success,
    object? Output,
    string? Error
)
{
    public static PluginActionResult Succeeded(object? output) =>
        new(true, output, null);

    public static PluginActionResult Failed(string error) =>
        new(false, null, error);
}

/// <summary>
/// Result of a plugin file operation.
/// </summary>
public sealed record PluginFileResult(
    bool Success,
    string? Content,
    string? Error
)
{
    public static PluginFileResult Succeeded(string? content) =>
        new(true, content, null);

    public static PluginFileResult Failed(string error) =>
        new(false, null, error);
}

/// <summary>
/// Result of a plugin file list operation.
/// </summary>
public sealed record PluginFileListResult(
    bool Success,
    IReadOnlyList<string> Files,
    string? Error
)
{
    public static PluginFileListResult Succeeded(IReadOnlyList<string> files) =>
        new(true, files, null);

    public static PluginFileListResult Failed(string error) =>
        new(false, [], error);
}

/// <summary>
/// Result of a plugin network operation.
/// </summary>
public sealed record PluginNetworkResult(
    bool Success,
    int StatusCode,
    string? Data,
    string? Error
)
{
    public static PluginNetworkResult Succeeded(int statusCode, string? data) =>
        new(true, statusCode, data, null);

    public static PluginNetworkResult Failed(string error) =>
        new(false, 0, null, error);
}

/// <summary>
/// Configurable byte limits enforced on plugin file read and write operations.
/// </summary>
public sealed record PluginFileLimits(
    long MaxReadBytes = PluginFileLimits.DefaultMaxReadBytes,
    long MaxWriteBytes = PluginFileLimits.DefaultMaxWriteBytes)
{
    public const long DefaultMaxReadBytes = 10L * 1024 * 1024;
    public const long DefaultMaxWriteBytes = 10L * 1024 * 1024;

    public static PluginFileLimits Default { get; } = new();
}

/// <summary>
/// Default sandbox implementation.
/// Enforces both manifest declarations and operator <see cref="PluginPermissionPolicy"/> decisions,
/// failing closed whenever no explicit allow rule or trusted policy is configured.
/// </summary>
public sealed class PluginSandbox : IPluginSandbox
{
    private readonly ConnectivityManager _connectivity;
    private readonly string _storageBasePath;
    private readonly IPluginAuditLog? _auditLog;
    private readonly PluginPermissionPolicy _permissionPolicy;
    private readonly PluginFileLimits _fileLimits;

    internal PluginPermissionPolicy PermissionPolicy => _permissionPolicy;

    public PluginSandbox(
        ConnectivityManager connectivity,
        string storageBasePath,
        IPluginAuditLog? auditLog = null,
        PluginPermissionPolicy? permissionPolicy = null,
        PluginFileLimits? fileLimits = null)
    {
        _connectivity = connectivity;
        _storageBasePath = storageBasePath;
        _auditLog = auditLog;
        _permissionPolicy = permissionPolicy ?? new PluginPermissionPolicy();
        _fileLimits = ValidateLimits(fileLimits ?? PluginFileLimits.Default);

        // Ensure storage directory exists
        Directory.CreateDirectory(storageBasePath);
    }

    public IPluginContext CreateContext(PluginManifest manifest)
    {
        return new PluginContext(manifest, _connectivity, _storageBasePath, _permissionPolicy, _fileLimits, _auditLog);
    }

    private static PluginFileLimits ValidateLimits(PluginFileLimits limits)
    {
        if (limits.MaxReadBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(limits), "MaxReadBytes must be positive.");
        if (limits.MaxWriteBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(limits), "MaxWriteBytes must be positive.");
        return limits;
    }
}

/// <summary>
/// Default plugin context implementation.
/// </summary>
internal sealed class PluginContext : IPluginContext
{
    private readonly ConnectivityManager _connectivity;
    private readonly string _storageBasePath;
    private readonly PluginPermissionPolicy _permissionPolicy;
    private readonly IPluginAuditLog? _auditLog;
    private bool _disposed;

    public PluginManifest Manifest { get; }
    public IPluginFileAccess Files { get; }
    public IPluginNetworkAccess Network { get; }
    public IPluginMemoryAccess Memory { get; }
    public IPluginStorage Storage { get; }

    public PluginContext(
        PluginManifest manifest,
        ConnectivityManager connectivity,
        string storageBasePath,
        PluginPermissionPolicy permissionPolicy,
        PluginFileLimits fileLimits,
        IPluginAuditLog? auditLog = null)
    {
        Manifest = manifest;
        _connectivity = connectivity;
        _storageBasePath = storageBasePath;
        _permissionPolicy = permissionPolicy;
        _auditLog = auditLog;

        // Create mediated access objects with policy enforcement and audit logging
        Files = new PluginFileAccessImpl(manifest, permissionPolicy, fileLimits, auditLog);
        Network = new PluginNetworkAccessImpl(manifest, connectivity, permissionPolicy, auditLog);
        Memory = new PluginMemoryAccessImpl(manifest, permissionPolicy, auditLog);
        Storage = new PluginStorageImpl(manifest, storageBasePath, auditLog);
    }

    public bool HasPermission(PermissionType type, PermissionAccess access, string? scope = null)
    {
        var manifestDeclares = Manifest.Permissions.Any(p =>
            p.Type == type &&
            p.Access == access &&
            (scope == null || p.Scope == null || ScopeCovers(type, scope, p.Scope)));

        if (!manifestDeclares)
            return false;

        var policyResult = _permissionPolicy.CheckPermission(Manifest.Id, type, access, scope);
        return policyResult.IsAllowed;
    }

    private static bool ScopeCovers(PermissionType type, string requested, string permitted)
    {
        if (string.IsNullOrEmpty(permitted))
            return false;

        if (type == PermissionType.Network)
            return EndpointPattern.Covers(permitted, requested);

        return PathBoundary.IsInside(requested, permitted);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (Storage is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}

/// <summary>
/// File access implementation that enforces manifest permissions, operator policy,
/// canonical symlink/junction containment, and bounded file I/O limits.
/// </summary>
internal sealed class PluginFileAccessImpl : IPluginFileAccess
{
    private const int CopyBufferSize = 81920;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly PluginManifest _manifest;
    private readonly PluginPermissionPolicy _permissionPolicy;
    private readonly PluginFileLimits _fileLimits;
    private readonly IPluginAuditLog? _auditLog;

    public PluginFileAccessImpl(
        PluginManifest manifest,
        PluginPermissionPolicy permissionPolicy,
        PluginFileLimits fileLimits,
        IPluginAuditLog? auditLog = null)
    {
        _manifest = manifest;
        _permissionPolicy = permissionPolicy;
        _fileLimits = fileLimits;
        _auditLog = auditLog;
    }

    public bool IsPathPermitted(string path, PermissionAccess access) =>
        TryResolveDeclaredScope(path, access, out var canonicalTarget, out var canonicalRoot, out _)
        && IsContainedWithinRoot(canonicalTarget, canonicalRoot)
        && _permissionPolicy.CheckPermission(_manifest.Id, PermissionType.File, access, canonicalTarget).IsAllowed;

    public async Task<PluginFileResult> ReadAsync(string path, CancellationToken ct = default)
    {
        if (!TryResolveDeclaredScope(path, PermissionAccess.Read, out var canonicalTarget, out var canonicalRoot, out var scopeError))
        {
            _auditLog?.LogResourceAccess(_manifest.Id, ResourceAccessType.FileRead, path, false, scopeError);
            return PluginFileResult.Failed($"No read permission for path: {path} ({scopeError})");
        }

        // Direct canonical containment barrier right before file sink.
        var fullTarget = Path.GetFullPath(canonicalTarget);
        var fullRoot = Path.GetFullPath(canonicalRoot);
        var trimmedRoot = TrimPathRoot(fullRoot);
        var rootWithSep = EnsureTrailingSeparator(trimmedRoot);
        if (!string.Equals(TrimPathRoot(fullTarget), trimmedRoot, StringComparison.OrdinalIgnoreCase)
            && !fullTarget.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            _auditLog?.LogResourceAccess(_manifest.Id, ResourceAccessType.FileRead, path, false, "Path escapes permitted root");
            return PluginFileResult.Failed($"No read permission for path: {path}");
        }

        var policyResult = _permissionPolicy.CheckPermission(_manifest.Id, PermissionType.File, PermissionAccess.Read, fullTarget);
        if (!policyResult.IsAllowed)
        {
            var reason = FormatPolicyDenial(policyResult);
            _auditLog?.LogResourceAccess(_manifest.Id, ResourceAccessType.FileRead, path, false, reason);
            return PluginFileResult.Failed($"No read permission for path: {path} ({reason})");
        }

        try
        {
            await using var stream = new FileStream(
                fullTarget,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                CopyBufferSize,
                FileOptions.Asynchronous);

            using var bufferStream = new MemoryStream();
            var chunk = new byte[Math.Min(CopyBufferSize, (int)Math.Min(_fileLimits.MaxReadBytes + 1, int.MaxValue))];
            long totalRead = 0;
            int read;

            while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
            {
                totalRead += read;
                if (totalRead > _fileLimits.MaxReadBytes)
                {
                    var limitMsg = $"File read exceeds maximum allowed read size of {_fileLimits.MaxReadBytes} bytes";
                    _auditLog?.LogResourceAccess(_manifest.Id, ResourceAccessType.FileRead, path, false, limitMsg);
                    return PluginFileResult.Failed(limitMsg);
                }

                bufferStream.Write(chunk, 0, read);
            }

            bufferStream.Position = 0;
            using var reader = new StreamReader(bufferStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var content = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            _auditLog?.LogResourceAccess(_manifest.Id, ResourceAccessType.FileRead, path, true);
            return PluginFileResult.Succeeded(content);
        }
        catch (Exception ex)
        {
            _auditLog?.LogResourceAccess(_manifest.Id, ResourceAccessType.FileRead, path, false, ex.Message);
            return PluginFileResult.Failed(ex.Message);
        }
    }

    public async Task<PluginFileResult> WriteAsync(string path, string content, CancellationToken ct = default)
    {
        if (!TryResolveDeclaredScope(path, PermissionAccess.Write, out var canonicalTarget, out var canonicalRoot, out var scopeError))
        {
            _auditLog?.LogResourceAccess(_manifest.Id, ResourceAccessType.FileWrite, path, false, scopeError);
            return PluginFileResult.Failed($"No write permission for path: {path} ({scopeError})");
        }

        // Direct canonical containment barrier right before file sink.
        var fullTarget = Path.GetFullPath(canonicalTarget);
        var fullRoot = Path.GetFullPath(canonicalRoot);
        var trimmedRoot = TrimPathRoot(fullRoot);
        var rootWithSep = EnsureTrailingSeparator(trimmedRoot);
        if (!string.Equals(TrimPathRoot(fullTarget), trimmedRoot, StringComparison.OrdinalIgnoreCase)
            && !fullTarget.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            _auditLog?.LogResourceAccess(_manifest.Id, ResourceAccessType.FileWrite, path, false, "Path escapes permitted root");
            return PluginFileResult.Failed($"No write permission for path: {path}");
        }

        var policyResult = _permissionPolicy.CheckPermission(_manifest.Id, PermissionType.File, PermissionAccess.Write, fullTarget);
        if (!policyResult.IsAllowed)
        {
            var reason = FormatPolicyDenial(policyResult);
            _auditLog?.LogResourceAccess(_manifest.Id, ResourceAccessType.FileWrite, path, false, reason);
            return PluginFileResult.Failed($"No write permission for path: {path} ({reason})");
        }

        var byteCount = Utf8NoBom.GetByteCount(content);
        if (byteCount > _fileLimits.MaxWriteBytes)
        {
            var limitMsg = $"Write payload ({byteCount} bytes) exceeds maximum allowed write size of {_fileLimits.MaxWriteBytes} bytes";
            _auditLog?.LogResourceAccess(_manifest.Id, ResourceAccessType.FileWrite, path, false, limitMsg);
            return PluginFileResult.Failed(limitMsg);
        }

        try
        {
            await using var stream = new FileStream(
                fullTarget,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                CopyBufferSize,
                FileOptions.Asynchronous);

            var payload = Utf8NoBom.GetBytes(content);
            await stream.WriteAsync(payload, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            _auditLog?.LogResourceAccess(_manifest.Id, ResourceAccessType.FileWrite, path, true);
            return PluginFileResult.Succeeded(null);
        }
        catch (Exception ex)
        {
            _auditLog?.LogResourceAccess(_manifest.Id, ResourceAccessType.FileWrite, path, false, ex.Message);
            return PluginFileResult.Failed(ex.Message);
        }
    }

    public async Task<PluginFileListResult> ListAsync(string path, CancellationToken ct = default)
    {
        if (!TryResolveDeclaredScope(path, PermissionAccess.Read, out var canonicalTarget, out var canonicalRoot, out var scopeError))
        {
            _auditLog?.LogResourceAccess(_manifest.Id, ResourceAccessType.FileList, path, false, scopeError);
            return PluginFileListResult.Failed($"No read permission for path: {path} ({scopeError})");
        }

        // Direct canonical containment barrier right before directory enumeration.
        var fullTarget = Path.GetFullPath(canonicalTarget);
        var fullRoot = Path.GetFullPath(canonicalRoot);
        var trimmedRoot = TrimPathRoot(fullRoot);
        var rootWithSep = EnsureTrailingSeparator(trimmedRoot);
        if (!string.Equals(TrimPathRoot(fullTarget), trimmedRoot, StringComparison.OrdinalIgnoreCase)
            && !fullTarget.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            _auditLog?.LogResourceAccess(_manifest.Id, ResourceAccessType.FileList, path, false, "Path escapes permitted root");
            return PluginFileListResult.Failed($"No read permission for path: {path}");
        }

        var policyResult = _permissionPolicy.CheckPermission(_manifest.Id, PermissionType.File, PermissionAccess.Read, fullTarget);
        if (!policyResult.IsAllowed)
        {
            var reason = FormatPolicyDenial(policyResult);
            _auditLog?.LogResourceAccess(_manifest.Id, ResourceAccessType.FileList, path, false, reason);
            return PluginFileListResult.Failed($"No read permission for path: {path} ({reason})");
        }

        try
        {
            await Task.CompletedTask; // No async file listing in .NET
            var files = Directory.GetFiles(fullTarget).ToList();
            _auditLog?.LogResourceAccess(_manifest.Id, ResourceAccessType.FileList, path, true);
            return PluginFileListResult.Succeeded(files);
        }
        catch (Exception ex)
        {
            _auditLog?.LogResourceAccess(_manifest.Id, ResourceAccessType.FileList, path, false, ex.Message);
            return PluginFileListResult.Failed(ex.Message);
        }
    }

    private bool TryResolveDeclaredScope(
        string path,
        PermissionAccess access,
        out string canonicalTarget,
        out string canonicalRoot,
        out string error)
    {
        canonicalTarget = string.Empty;
        canonicalRoot = string.Empty;

        if (!PathBoundary.TryResolveCanonicalPath(path, out canonicalTarget))
        {
            error = "Path could not be canonically resolved or contains a broken link";
            return false;
        }

        string? firstValidRoot = null;
        foreach (var permission in _manifest.Permissions)
        {
            if (permission.Type != PermissionType.File
                || permission.Access != access
                || string.IsNullOrEmpty(permission.Scope))
            {
                continue;
            }

            if (!PathBoundary.TryResolveCanonicalPath(permission.Scope, out var scopeRoot))
                continue;

            firstValidRoot ??= scopeRoot;
            if (IsContainedWithinRoot(canonicalTarget, scopeRoot))
            {
                canonicalRoot = scopeRoot;
                error = string.Empty;
                return true;
            }
        }

        if (firstValidRoot is null)
        {
            error = "No declared file permission for requested access";
            return false;
        }

        canonicalRoot = firstValidRoot;
        error = string.Empty;
        return true;
    }

    private static bool IsContainedWithinRoot(string candidate, string root)
    {
        var trimmedRoot = TrimPathRoot(root);
        var rootWithSep = EnsureTrailingSeparator(trimmedRoot);
        return string.Equals(TrimPathRoot(candidate), trimmedRoot, StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatPolicyDenial(PermissionCheckResult result)
    {
        if (!string.IsNullOrWhiteSpace(result.DenialReason))
            return result.DenialReason;
        if (result.RequiresOperatorConsent)
            return "Operator consent required";
        return "Permission not configured in operator policy";
    }

    private static string TrimPathRoot(string path)
    {
        var root = Path.GetPathRoot(path);
        if (!string.IsNullOrEmpty(root) && string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
            return path;

        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string EnsureTrailingSeparator(string trimmedPath) =>
        trimmedPath.EndsWith(Path.DirectorySeparatorChar) || trimmedPath.EndsWith(Path.AltDirectorySeparatorChar)
            ? trimmedPath
            : trimmedPath + Path.DirectorySeparatorChar;
}

/// <summary>
/// Network access implementation that enforces manifest permissions, operator policy, and ConnectivityManager.
/// Logs all network access attempts for traceability.
/// </summary>
internal sealed class PluginNetworkAccessImpl : IPluginNetworkAccess
{
    private readonly PluginManifest _manifest;
    private readonly ConnectivityManager _connectivity;
    private readonly PluginPermissionPolicy _permissionPolicy;
    private readonly IPluginAuditLog? _auditLog;

    public PluginNetworkAccessImpl(
        PluginManifest manifest,
        ConnectivityManager connectivity,
        PluginPermissionPolicy permissionPolicy,
        IPluginAuditLog? auditLog = null)
    {
        _manifest = manifest;
        _connectivity = connectivity;
        _permissionPolicy = permissionPolicy;
        _auditLog = auditLog;
    }

    public bool IsAvailable => _connectivity.IsOnline;

    public bool IsEndpointPermitted(string endpoint)
    {
        return _manifest.Permissions.Any(p =>
            p.Type == PermissionType.Network &&
            !string.IsNullOrEmpty(p.Scope) &&
            EndpointPattern.Covers(p.Scope, endpoint) &&
            _permissionPolicy.CheckPermission(_manifest.Id, PermissionType.Network, p.Access, endpoint).IsAllowed);
    }

    private bool IsRequestPermitted(string endpoint, string method, out string denialReason)
    {
        denialReason = "Endpoint outside declared manifest scope";
        if (!TryRequiredAccess(method, out var required))
        {
            denialReason = $"Unsupported HTTP method: {method}";
            return false;
        }

        var manifestPermitted = _manifest.Permissions.Any(p =>
            p.Type == PermissionType.Network &&
            p.Access == required &&
            !string.IsNullOrEmpty(p.Scope) &&
            EndpointPattern.Covers(p.Scope, endpoint));

        if (!manifestPermitted)
            return false;

        var policyResult = _permissionPolicy.CheckPermission(_manifest.Id, PermissionType.Network, required, endpoint);
        if (!policyResult.IsAllowed)
        {
            denialReason = !string.IsNullOrWhiteSpace(policyResult.DenialReason)
                ? policyResult.DenialReason
                : policyResult.RequiresOperatorConsent
                    ? "Operator consent required"
                    : "Permission not configured in operator policy";
            return false;
        }

        denialReason = string.Empty;
        return true;
    }

    private static bool TryRequiredAccess(string method, out PermissionAccess access)
    {
        access = default;
        if (string.IsNullOrWhiteSpace(method))
            return false;

        switch (method.Trim().ToUpperInvariant())
        {
            case "GET":
            case "HEAD":
            case "OPTIONS":
                access = PermissionAccess.Read;
                return true;
            case "POST":
            case "PUT":
            case "PATCH":
            case "DELETE":
                access = PermissionAccess.Write;
                return true;
            default:
                return false;
        }
    }

    public async Task<PluginNetworkResult> RequestAsync(
        string endpoint,
        string method,
        string? body,
        string intent,
        CancellationToken ct = default)
    {
        var permitted = IsRequestPermitted(endpoint, method, out var denialReason);
        var auditDetails = permitted ? $"{method}: {intent}" : $"{method}: {intent} ({denialReason})";
        _auditLog?.LogResourceAccess(_manifest.Id, ResourceAccessType.NetworkRequest, endpoint, permitted, auditDetails);

        if (!permitted)
        {
            return PluginNetworkResult.Failed($"No network permission for endpoint: {endpoint}");
        }

        if (!_connectivity.IsOnline)
        {
            return PluginNetworkResult.Failed("Network is offline");
        }

        try
        {
            var request = new NetworkRequest(
                Endpoint: endpoint,
                Method: method,
                Intent: $"[Plugin:{_manifest.Id}] {intent}",
                DataSent: body,
                RequestedAt: DateTimeOffset.UtcNow);

            var response = await _connectivity.RequestAsync(request, ct);

            if (response == null)
            {
                return PluginNetworkResult.Failed("Request was blocked or failed");
            }

            if (response.IsSuccess)
            {
                return PluginNetworkResult.Succeeded(response.StatusCode, response.Data);
            }
            else
            {
                return PluginNetworkResult.Failed(response.Error ?? "Request failed");
            }
        }
        catch (Exception ex)
        {
            return PluginNetworkResult.Failed(ex.Message);
        }
    }
}

/// <summary>
/// Memory access implementation enforcing both manifest permissions and operator policy.
/// Logs all memory access attempts for traceability.
/// </summary>
internal sealed class PluginMemoryAccessImpl : IPluginMemoryAccess
{
    private readonly PluginManifest _manifest;
    private readonly PluginPermissionPolicy _permissionPolicy;
    private readonly IPluginAuditLog? _auditLog;
    private readonly Dictionary<string, string> _memoryStore = new();

    public PluginMemoryAccessImpl(
        PluginManifest manifest,
        PluginPermissionPolicy permissionPolicy,
        IPluginAuditLog? auditLog = null)
    {
        _manifest = manifest;
        _permissionPolicy = permissionPolicy;
        _auditLog = auditLog;
    }

    private bool HasReadPermission =>
        _manifest.Permissions.Any(p => p.Type == PermissionType.Memory && p.Access == PermissionAccess.Read)
        && _permissionPolicy.CheckPermission(_manifest.Id, PermissionType.Memory, PermissionAccess.Read).IsAllowed;

    private bool HasWritePermission =>
        _manifest.Permissions.Any(p => p.Type == PermissionType.Memory && p.Access == PermissionAccess.Write)
        && _permissionPolicy.CheckPermission(_manifest.Id, PermissionType.Memory, PermissionAccess.Write).IsAllowed;

    public Task<bool> StoreAsync(string key, string content, CancellationToken ct = default)
    {
        var permitted = HasWritePermission;
        _auditLog?.LogResourceAccess(_manifest.Id, ResourceAccessType.MemoryWrite, key, permitted);

        if (!permitted)
            return Task.FromResult(false);

        _memoryStore[$"{_manifest.Id}:{key}"] = content;
        return Task.FromResult(true);
    }

    public Task<string?> RetrieveAsync(string key, CancellationToken ct = default)
    {
        var permitted = HasReadPermission;
        _auditLog?.LogResourceAccess(_manifest.Id, ResourceAccessType.MemoryRead, key, permitted);

        if (!permitted)
            return Task.FromResult<string?>(null);

        _memoryStore.TryGetValue($"{_manifest.Id}:{key}", out var value);
        return Task.FromResult(value);
    }

    public Task<IReadOnlyList<string>> SearchAsync(string query, int limit = 10, CancellationToken ct = default)
    {
        var permitted = HasReadPermission;
        _auditLog?.LogResourceAccess(_manifest.Id, ResourceAccessType.MemorySearch, query, permitted);

        if (!permitted)
            return Task.FromResult<IReadOnlyList<string>>([]);

        var prefix = $"{_manifest.Id}:";
        var results = _memoryStore
            .Where(kv => kv.Key.StartsWith(prefix) && kv.Value.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Take(limit)
            .Select(kv => kv.Value)
            .ToList();

        return Task.FromResult<IReadOnlyList<string>>(results);
    }
}

/// <summary>
/// Plugin-specific storage implementation.
/// Each plugin has isolated storage in its own directory.
/// Logs all storage access for traceability.
/// </summary>
internal sealed class PluginStorageImpl : IPluginStorage, IDisposable
{
    private readonly string _pluginId;
    private readonly string _storagePath;
    private readonly IPluginAuditLog? _auditLog;

    public PluginStorageImpl(PluginManifest manifest, string basePath, IPluginAuditLog? auditLog = null)
    {
        _pluginId = manifest.Id;
        _storagePath = Path.Combine(basePath, manifest.Id);
        _auditLog = auditLog;
        Directory.CreateDirectory(_storagePath);
    }

    private static readonly char[] CrossPlatformInvalidKeyChars = ['\\', '/', ':', '|', '?', '*', '<', '>', '"', '\0'];

    private string? ResolveStorageFile(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;
        if (key.Contains("..", StringComparison.Ordinal))
            return null;
        if (Path.IsPathRooted(key))
            return null;
        if (key.IndexOfAny(CrossPlatformInvalidKeyChars) >= 0 || key.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return null;

        try
        {
            var root = Path.GetFullPath(_storagePath);
            var full = Path.GetFullPath(Path.Combine(root, key + ".json"));
            if (!PathBoundary.IsInside(full, root))
                return null;

            var parent = Path.GetDirectoryName(full);
            var trimmedRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (parent == null || !string.Equals(
                    parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    trimmedRoot,
                    StringComparison.OrdinalIgnoreCase))
                return null;

            return full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return null;
        }
    }

    private string RequireStorageFile(string key, ResourceAccessType access)
    {
        var path = ResolveStorageFile(key);
        _auditLog?.LogResourceAccess(_pluginId, access, key, path != null);
        if (path == null)
            throw new ArgumentException("Storage key must name one file inside the plugin directory.", nameof(key));

        return path;
    }

    public async Task SetAsync(string key, string value, CancellationToken ct = default)
    {
        var path = RequireStorageFile(key, ResourceAccessType.StorageWrite);
        await File.WriteAllTextAsync(path, value, ct);
    }

    public async Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        var path = RequireStorageFile(key, ResourceAccessType.StorageRead);
        if (!File.Exists(path))
            return null;

        return await File.ReadAllTextAsync(path, ct);
    }

    public Task<bool> RemoveAsync(string key, CancellationToken ct = default)
    {
        var path = RequireStorageFile(key, ResourceAccessType.StorageDelete);
        if (!File.Exists(path))
            return Task.FromResult(false);

        File.Delete(path);
        return Task.FromResult(true);
    }

    public Task<IReadOnlyList<string>> ListKeysAsync(CancellationToken ct = default)
    {
        _auditLog?.LogResourceAccess(_pluginId, ResourceAccessType.StorageRead, "*", true, "List keys");

        var keys = Directory.GetFiles(_storagePath, "*.json")
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .ToList();

        return Task.FromResult<IReadOnlyList<string>>(keys);
    }

    public Task ClearAsync(CancellationToken ct = default)
    {
        _auditLog?.LogResourceAccess(_pluginId, ResourceAccessType.StorageDelete, "*", true, "Clear all");

        foreach (var file in Directory.GetFiles(_storagePath))
        {
            File.Delete(file);
        }
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        // Storage persists - don't delete on dispose
    }
}
