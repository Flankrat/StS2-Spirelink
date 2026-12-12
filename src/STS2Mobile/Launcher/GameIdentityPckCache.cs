using System;
using System.IO;
using System.Text.Json;
using STS2Mobile.Steam;

namespace STS2Mobile.Launcher;

internal static class GameIdentityPckCache
{
    internal const string FileName = "pck_identity_cache.json";
    private const int SchemaVersion = 1;

    internal static string PathFor(string dataDir, string branch)
        => Path.Combine(
            SteamGameInstallPaths.VersionSlotDirectory(dataDir, branch),
            FileName
        );

    internal static bool TryRead(
        string dataDir,
        string branch,
        string installGeneration,
        GameIdentityFileSnapshot pck,
        out string pckSha256
    )
    {
        pckSha256 = null;
        try
        {
            var path = PathFor(dataDir, branch);
            if (!File.Exists(path))
            {
                STS2Mobile.PatchHelper.Log($"[Launcher] PCK identity cache miss: no cache file at {path}");
                return false;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            if (!TryReadInt(root, "schemaVersion", out var schemaVersion)
                || schemaVersion != SchemaVersion
                || !TryReadString(root, "branch", out var cachedBranch)
                || !TryReadString(root, "installGeneration", out var cachedGeneration)
                || !TryReadString(root, "pckPath", out var cachedPath)
                || !TryReadLong(root, "pckLength", out var cachedLength)
                || !TryReadLong(root, "pckLastWriteTimeUtcTicks", out var cachedMtime)
                || !TryReadString(root, "pckSha256", out var cachedSha256))
            {
                return false;
            }

            // Name the first thing that differs, so a cache that keeps missing can be explained from the log.
            var mismatch =
                !string.Equals(
                    SteamGameBranch.StorageIdentity(cachedBranch),
                    SteamGameBranch.StorageIdentity(branch),
                    StringComparison.Ordinal
                ) ? "branch"
                : !string.Equals(cachedGeneration, installGeneration, StringComparison.OrdinalIgnoreCase) ? "install generation"
                : !PathsEqual(cachedPath, pck.NormalizedPath) ? $"path ({cachedPath} vs {pck.NormalizedPath})"
                : cachedLength != pck.Length ? $"length ({cachedLength} vs {pck.Length})"
                : cachedMtime != pck.LastWriteTimeUtcTicks ? $"modified time ({cachedMtime} vs {pck.LastWriteTimeUtcTicks})"
                : !GameIdentity.IsSha256(cachedSha256) ? "stored digest"
                : null;
            if (mismatch != null)
            {
                STS2Mobile.PatchHelper.Log($"[Launcher] PCK identity cache miss: {mismatch} differs");
                return false;
            }

            pckSha256 = cachedSha256.ToLowerInvariant();
            return true;
        }
        catch (Exception ex)
        {
            STS2Mobile.PatchHelper.Log($"[Launcher] PCK identity cache miss: unreadable ({ex.GetType().Name}: {ex.Message})");
            return false;
        }
    }

    internal static bool TryWrite(
        string dataDir,
        GameIdentity identity,
        GameIdentityFileSnapshot pck
    )
    {
        var path = PathFor(dataDir, identity.Branch);
        var directory = Path.GetDirectoryName(path);
        if (string.IsNullOrWhiteSpace(directory))
            return false;

        try
        {
            var payload = new
            {
                schemaVersion = SchemaVersion,
                branch = identity.Branch,
                installGeneration = identity.InstallGeneration,
                pckPath = pck.NormalizedPath,
                pckLength = pck.Length,
                pckLastWriteTimeUtcTicks = pck.LastWriteTimeUtcTicks,
                pckSha256 = identity.PckSha256,
                writtenUtc = DateTime.UtcNow.ToString("O"),
            };
            var json = JsonSerializer.SerializeToUtf8Bytes(
                payload,
                new JsonSerializerOptions { WriteIndented = true }
            );

            new AtomicFileWriter().WriteAllBytes(path, json);
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static string NormalizePath(string path)
    {
        var normalized = Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Replace(Path.DirectorySeparatorChar, '/');
        return OperatingSystem.IsWindows()
            ? normalized.ToLowerInvariant()
            : normalized;
    }

    // Android reaches the app's folder as both /data/data/<pkg> and /data/user/0/<pkg> (one links to
    // the other), and different callers pass different spellings. Comparing the text alone made the
    // cache miss on every start, so when the text differs, compare the paths with links resolved.
    private static bool PathsEqual(string left, string right)
    {
        var normalizedLeft = NormalizePath(left);
        var normalizedRight = NormalizePath(right);
        if (string.Equals(normalizedLeft, normalizedRight, StringComparison.Ordinal))
            return true;
        return string.Equals(
            NormalizePath(ResolveLinks(left)),
            NormalizePath(ResolveLinks(right)),
            StringComparison.Ordinal
        );
    }

    // Rebuilds the path one folder at a time, following any symbolic link on the way.
    internal static string ResolveLinks(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full) ?? string.Empty;
            var current = root;
            foreach (var part in full.Substring(root.Length).Split(
                         new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                         StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                // FileInfo can read a link whether it points at a file or a folder.
                var target = new FileInfo(current).ResolveLinkTarget(returnFinalTarget: true);
                if (target != null)
                    current = Path.GetFullPath(target.FullName);
            }
            return current;
        }
        catch
        {
            return path;
        }
    }

    private static bool TryReadString(JsonElement root, string property, out string value)
    {
        value = null;
        if (!root.TryGetProperty(property, out var element) || element.ValueKind != JsonValueKind.String)
            return false;

        value = element.GetString();
        return !string.IsNullOrWhiteSpace(value);
    }

    private static bool TryReadInt(JsonElement root, string property, out int value)
    {
        value = default;
        return root.TryGetProperty(property, out var element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetInt32(out value);
    }

    private static bool TryReadLong(JsonElement root, string property, out long value)
    {
        value = default;
        return root.TryGetProperty(property, out var element)
            && element.ValueKind == JsonValueKind.Number
            && element.TryGetInt64(out value);
    }
}
