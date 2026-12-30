namespace InControl.Core.Security;

/// <summary>
/// Scheme, host, and port compared on parsed URIs. Uri.Host is the host, so userinfo is not another host.
/// A path matches only when it is equal or the next character is a slash. An empty pattern matches nothing.
/// </summary>
internal static class EndpointPattern
{
    public static bool Covers(string? pattern, string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(pattern) || string.IsNullOrWhiteSpace(endpoint))
            return false;

        if (!TryParseHttp(pattern, out var patternUri) || !string.IsNullOrEmpty(patternUri.UserInfo))
            return false;

        if (!TryParseHttp(endpoint, out var endpointUri))
            return false;

        if (!string.Equals(patternUri.Scheme, endpointUri.Scheme, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.Equals(patternUri.Host, endpointUri.Host, StringComparison.OrdinalIgnoreCase))
            return false;

        if (patternUri.Port != endpointUri.Port)
            return false;

        return PathCovers(patternUri.AbsolutePath, endpointUri.AbsolutePath);
    }

    /// <summary>
    /// Longer path is more specific. An origin with no path scores zero. Unusable patterns score below that.
    /// </summary>
    public static int Specificity(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern) || !TryParseHttp(pattern, out var uri) || !string.IsNullOrEmpty(uri.UserInfo))
            return -1;

        return uri.AbsolutePath.TrimEnd('/').Length;
    }

    private static bool TryParseHttp(string value, out Uri uri)
    {
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out uri!))
            return false;

        return uri.IsAbsoluteUri
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && !string.IsNullOrEmpty(uri.Host);
    }

    private static bool PathCovers(string patternPath, string endpointPath)
    {
        var pattern = patternPath.TrimEnd('/');
        if (pattern.Length == 0)
            return true;

        var endpoint = endpointPath.TrimEnd('/');
        if (string.Equals(endpoint, pattern, StringComparison.OrdinalIgnoreCase))
            return true;

        return endpointPath.StartsWith(pattern + "/", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Canonical path containment check. Resolves symbolic links and NTFS junctions along existing segments
/// (falling back to the nearest existing ancestor for non-existent leaf targets) and rejects broken or
/// cyclic links before checking that the resolved path equals the root or lies beneath root + separator.
/// </summary>
internal static class PathBoundary
{
    private const int MaxLinkResolutions = 32;

    public static bool IsInside(string? candidate, string? root)
    {
        if (!TryResolveInside(candidate, root, out _, out _))
            return false;

        return true;
    }

    internal static bool TryResolveInside(
        string? candidate,
        string? root,
        out string resolvedCandidate,
        out string resolvedRoot)
    {
        resolvedCandidate = string.Empty;
        resolvedRoot = string.Empty;

        if (string.IsNullOrWhiteSpace(candidate) || string.IsNullOrWhiteSpace(root))
            return false;

        if (!TryResolveCanonicalPath(candidate, out var canonicalCandidate)
            || !TryResolveCanonicalPath(root, out var canonicalRoot))
        {
            return false;
        }

        var trimmedCandidate = Trim(canonicalCandidate);
        var trimmedRoot = Trim(canonicalRoot);

        if (string.Equals(trimmedCandidate, trimmedRoot, StringComparison.OrdinalIgnoreCase)
            || canonicalCandidate.StartsWith(WithSeparator(canonicalRoot), StringComparison.OrdinalIgnoreCase))
        {
            resolvedCandidate = canonicalCandidate;
            resolvedRoot = canonicalRoot;
            return true;
        }

        return false;
    }

    internal static bool TryResolveCanonicalPath(string? path, out string canonicalPath)
    {
        canonicalPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0)
            return false;

        try
        {
            var full = Path.GetFullPath(path);
            return TryResolveSegments(full, remainingRedirects: MaxLinkResolutions, out canonicalPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool TryResolveSegments(string fullPath, int remainingRedirects, out string canonicalPath)
    {
        canonicalPath = string.Empty;
        if (remainingRedirects < 0)
            return false;

        var pathRoot = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(pathRoot))
            return false;

        var remainder = fullPath[pathRoot.Length..];
        var segments = remainder.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        var current = pathRoot;
        var existsSoFar = true;

        for (var i = 0; i < segments.Length; i++)
        {
            var next = Path.Combine(current, segments[i]);
            if (!existsSoFar)
            {
                current = next;
                continue;
            }

            if (!TryInspectSegment(next, out var exists, out var isLink, out var linkTarget))
            {
                return false;
            }

            if (!exists)
            {
                existsSoFar = false;
                current = next;
                continue;
            }

            if (isLink)
            {
                if (string.IsNullOrWhiteSpace(linkTarget) || remainingRedirects == 0)
                    return false;

                // Reject broken links whose resolved target does not exist on disk.
                if (!File.Exists(linkTarget) && !Directory.Exists(linkTarget))
                    return false;

                var rebuilt = linkTarget;
                for (var j = i + 1; j < segments.Length; j++)
                {
                    rebuilt = Path.Combine(rebuilt, segments[j]);
                }

                return TryResolveSegments(Path.GetFullPath(rebuilt), remainingRedirects - 1, out canonicalPath);
            }

            current = next;
        }

        canonicalPath = Path.GetFullPath(current);
        return true;
    }

    private static bool TryInspectSegment(
        string segmentPath,
        out bool exists,
        out bool isLink,
        out string? linkTarget)
    {
        exists = false;
        isLink = false;
        linkTarget = null;

        try
        {
            // File.GetAttributes inspects the entry itself (lstat / GetFileAttributesW) without
            // following symlinks or junctions, so broken links still return FileAttributes.ReparsePoint.
            var attributes = File.GetAttributes(segmentPath);
            exists = true;

            if ((attributes & FileAttributes.ReparsePoint) == 0)
                return true;

            FileSystemInfo info = (attributes & FileAttributes.Directory) != 0
                ? new DirectoryInfo(segmentPath)
                : new FileInfo(segmentPath);

            var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
            if (resolved is not null)
            {
                isLink = true;
                linkTarget = Path.GetFullPath(resolved.FullName);
                return true;
            }

            if (!string.IsNullOrWhiteSpace(info.LinkTarget))
            {
                isLink = true;
                var parent = Path.GetDirectoryName(segmentPath) ?? string.Empty;
                linkTarget = Path.GetFullPath(info.LinkTarget, parent);
            }

            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            exists = false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // Symlink loops (ELOOP / ERROR_CANT_RESOLVE_FILENAME) or unreadable reparse points fail closed.
            return false;
        }
    }

    private static string WithSeparator(string path)
    {
        var trimmed = Trim(path);
        if (trimmed.EndsWith(Path.DirectorySeparatorChar) || trimmed.EndsWith(Path.AltDirectorySeparatorChar))
            return trimmed;

        return trimmed + Path.DirectorySeparatorChar;
    }

    private static string Trim(string path)
    {
        var root = Path.GetPathRoot(path);
        if (!string.IsNullOrEmpty(root) && string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
            return path;

        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}
