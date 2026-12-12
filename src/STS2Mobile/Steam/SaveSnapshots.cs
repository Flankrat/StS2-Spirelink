using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;

namespace STS2Mobile.Steam;

// Local backups of the phone's saves, taken before anything replaces them (getting saves from
// Steam Cloud, restoring a backup). Each backup is one zip in .sts2-launcher/save-snapshots,
// named <utc time>_<reason>_<content hash>.zip; the newest 10 are kept, and a backup whose
// content equals the newest one is not taken again. Idea from ModinMobileSTS/Sts2MobileLauncher's
// save snapshots; this is Spirelink's own implementation.
internal sealed class SaveSnapshots
{
    internal const int DefaultKeep = 10;
    private const string TimeFormat = "yyyyMMdd'T'HHmmss'Z'";

    private readonly string _directory;
    private readonly int _keep;

    internal SaveSnapshots(string directory, int keep = DefaultKeep)
    {
        _directory = directory;
        _keep = Math.Max(1, keep);
    }

    internal sealed record Snapshot(string Name, DateTimeOffset TakenUtc, string Reason, int FileCount);

    internal static string DirectoryFor(string saveRoot) => Path.Combine(saveRoot, ".sts2-launcher", "save-snapshots");

    // Saves `files` (save path -> bytes) as a new backup; returns its name, or null when the
    // newest backup already has exactly this content or there is nothing to back up.
    internal string Create(IReadOnlyDictionary<string, byte[]> files, string reason, DateTimeOffset nowUtc)
    {
        if (files == null || files.Count == 0)
            return null;
        var hash = ContentHash(files);
        var newest = List().FirstOrDefault();
        if (newest != null && newest.Name.EndsWith("_" + hash + ".zip", StringComparison.Ordinal))
            return null;

        Directory.CreateDirectory(_directory);
        var name = $"{nowUtc.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture)}_{CleanReason(reason)}_{hash}.zip";
        var target = Path.Combine(_directory, name);
        var temp = target + ".tmp";
        // Written to a temporary file first, so a crash never leaves a half backup behind.
        using (var stream = File.Create(temp))
        {
            // leaveOpen: the zip writes its directory when disposed, then the finished file is
            // flushed to disk before the rename, so a power cut can't leave a torn backup.
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var (path, bytes) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
                {
                    var entry = zip.CreateEntry(path.Replace('\\', '/'), CompressionLevel.Fastest);
                    using var entryStream = entry.Open();
                    entryStream.Write(bytes, 0, bytes.Length);
                }
            }
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, target, overwrite: true);
        Prune(name);
        return name;
    }

    // Newest first.
    internal IReadOnlyList<Snapshot> List()
    {
        if (!Directory.Exists(_directory))
            return Array.Empty<Snapshot>();
        var result = new List<Snapshot>();
        foreach (var path in Directory.GetFiles(_directory, "*.zip"))
        {
            var name = Path.GetFileName(path);
            var parts = Path.GetFileNameWithoutExtension(name).Split('_');
            if (parts.Length < 3 || !DateTimeOffset.TryParseExact(parts[0], TimeFormat, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var taken))
                continue;
            int count;
            try
            {
                using var zip = ZipFile.OpenRead(path);
                count = zip.Entries.Count;
            }
            catch (InvalidDataException)
            {
                continue; // damaged: never offered for restore
            }
            result.Add(new Snapshot(name, taken, parts[1], count));
        }
        return result.OrderByDescending(s => s.TakenUtc).ThenByDescending(s => s.Name, StringComparer.Ordinal).ToList();
    }

    // The files inside a backup (save path -> bytes). Paths that would escape the save folder
    // are refused.
    internal Dictionary<string, byte[]> Read(string name)
    {
        if (string.IsNullOrEmpty(name) || name != Path.GetFileName(name))
            throw new ArgumentException("Not a backup name: " + name);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var zip = ZipFile.OpenRead(Path.Combine(_directory, name));
        foreach (var entry in zip.Entries)
        {
            var path = entry.FullName;
            if (path.StartsWith('/') || path.Split('/').Contains(".."))
                throw new InvalidDataException("Unsafe path in backup: " + path);
            using var stream = entry.Open();
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            files[path] = memory.ToArray();
        }
        return files;
    }

    // Keeps the newest _keep backups, and always the one just taken: backups are ordered by the
    // time in their name, so after the clock went back (or with backups dated in the future)
    // the new one sorted as the oldest and was deleted at once, while the log said "taken".
    private void Prune(string justTaken)
    {
        var others = List().Where(s => s.Name != justTaken);
        foreach (var old in others.Skip(Math.Max(0, _keep - 1)))
        {
            try
            {
                File.Delete(Path.Combine(_directory, old.Name));
            }
            catch (IOException)
            {
                // Tried again after the next backup.
            }
        }
    }

    // First 8 bytes of SHA-256 over every (path, content) pair in path order.
    internal static string ContentHash(IReadOnlyDictionary<string, byte[]> files)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (path, bytes) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            sha.AppendData(System.Text.Encoding.UTF8.GetBytes(path + "\n" + bytes.Length + "\n"));
            sha.AppendData(bytes);
        }
        return Convert.ToHexString(sha.GetHashAndReset(), 0, 8).ToLowerInvariant();
    }

    private static string CleanReason(string reason)
    {
        var clean = new string((reason ?? "backup").Where(c => char.IsLetterOrDigit(c) || c == '-').ToArray());
        return clean.Length == 0 ? "backup" : clean;
    }
}
