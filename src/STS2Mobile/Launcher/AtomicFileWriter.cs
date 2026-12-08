using System;
using System.IO;

namespace STS2Mobile.Launcher;

internal sealed class AtomicFileWriter
{
    private readonly Action<string, string> _beforeReplace;

    internal AtomicFileWriter(Action<string, string> beforeReplace = null)
    {
        _beforeReplace = beforeReplace;
    }

    internal void WriteAllBytes(string targetPath, ReadOnlySpan<byte> bytes)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
            throw new ArgumentException("An atomic-write target path is required.", nameof(targetPath));

        var directory = Path.GetDirectoryName(Path.GetFullPath(targetPath));
        if (string.IsNullOrWhiteSpace(directory))
            throw new IOException($"Cannot resolve the directory for atomic-write target: {targetPath}.");

        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(
            directory,
            $"{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp"
        );

        try
        {
            using (var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                64 * 1024,
                FileOptions.WriteThrough
            ))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }

            _beforeReplace?.Invoke(temporaryPath, targetPath);
            File.Move(temporaryPath, targetPath, overwrite: true);
            temporaryPath = null;
            // The rename is only durable once the folder's entry is on disk too; without this a
            // power cut right after it could bring the old file back.
            SyncDirectory(directory);
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(temporaryPath))
            {
                try
                {
                    if (File.Exists(temporaryPath))
                        File.Delete(temporaryPath);
                }
                catch
                {
                    // A process interruption can leave a temporary file. Readers
                    // deliberately inspect only the final target filename.
                }
            }
        }
    }

    // fsync on the directory (Linux/Android only; .NET has no API for it, and Windows commits
    // renames itself). Best effort: a failure here leaves the write as safe as it was before.
    internal static void SyncDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
            return;
        try
        {
            var fd = open(directory, ReadOnlyDirectory);
            if (fd < 0)
                return;
            try
            {
                fsync(fd);
            }
            finally
            {
                close(fd);
            }
        }
        catch (Exception)
        {
            // libc missing or the call refused: keep going.
        }
    }

    // O_RDONLY. Opening a folder read-only is allowed on Linux; O_DIRECTORY is left out because
    // its value differs between CPU architectures.
    private const int ReadOnlyDirectory = 0;

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int open([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string path, int flags);

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int fsync(int fd);

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    private static extern int close(int fd);
}
