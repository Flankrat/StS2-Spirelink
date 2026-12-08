#nullable enable

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace STS2Mobile.Steam;

internal static class CancellableAtomicFile
{
    internal static Task WriteAllBytesAsync(
        string destinationPath,
        byte[] bytes,
        bool overwrite,
        CancellationToken cancellationToken
    )
        => WriteAsync(
            destinationPath,
            overwrite,
            (stagingPath, token) =>
                File.WriteAllBytesAsync(stagingPath, bytes, token),
            cancellationToken
        );

    internal static Task WriteAllTextAsync(
        string destinationPath,
        string content,
        bool overwrite,
        CancellationToken cancellationToken
    )
        => WriteAsync(
            destinationPath,
            overwrite,
            (stagingPath, token) =>
                File.WriteAllTextAsync(stagingPath, content, token),
            cancellationToken
        );

    internal static async Task WriteAsync(
        string destinationPath,
        bool overwrite,
        Func<string, CancellationToken, Task> writeStaging,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrEmpty(destinationPath);
        ArgumentNullException.ThrowIfNull(writeStaging);
        cancellationToken.ThrowIfCancellationRequested();

        var parent = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);

        var stagingPath =
            $"{destinationPath}.sts2-atomic-{Guid.NewGuid():N}.tmp";
        try
        {
            await writeStaging(stagingPath, cancellationToken)
                .ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            // Saves go through here: put the new bytes on disk before the rename, and the rename
            // itself after it. Without this a power cut shortly after an autosave could leave an
            // empty or torn .save, which the next sync would then upload as "changed".
            using (var staged = new FileStream(stagingPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                staged.Flush(flushToDisk: true);
            File.Move(stagingPath, destinationPath, overwrite);
            if (!string.IsNullOrEmpty(parent))
                STS2Mobile.Launcher.AtomicFileWriter.SyncDirectory(parent);
        }
        finally
        {
            if (File.Exists(stagingPath))
                File.Delete(stagingPath);
        }
    }
}
