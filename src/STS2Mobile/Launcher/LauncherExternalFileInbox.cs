using System;
using System.IO;
using STS2Mobile;
using STS2Mobile.Patches;

namespace STS2Mobile.Launcher;

internal static class LauncherExternalFileInbox
{
    internal static string[]? ConsumeLines(
        string fileName,
        string failureMessage
    )
        => ConsumeFile(fileName, failureMessage, File.ReadAllLines);

    internal static string? ConsumeText(
        string fileName,
        string failureMessage
    )
        => ConsumeFile(fileName, failureMessage, File.ReadAllText);

    private static T? ConsumeFile<T>(
        string fileName,
        string failureMessage,
        Func<string, T> read
    )
        where T : class
    {
        var path = GetExistingInboxPath(fileName);
        if (path == null)
            return null;

        try
        {
            return read(path);
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"{failureMessage}: {ex.Message}");
            return null;
        }
        finally
        {
            // Always, even when reading failed: these files can hold a Steam password, and a
            // copy left in storage that a USB connection can reach is the risk.
            RemoveConsumedFile(path, failureMessage);
        }
    }

    // Deletes the file; if that fails, at least empties it so no secret stays on disk.
    private static void RemoveConsumedFile(string path, string failureMessage)
    {
        try
        {
            File.Delete(path);
            return;
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"{failureMessage}; consumed file but could not delete it: {ex.Message}");
        }
        try
        {
            File.WriteAllText(path, string.Empty);
            PatchHelper.Log($"{failureMessage}; emptied the consumed file instead");
        }
        catch (Exception ex)
        {
            PatchHelper.Log($"{failureMessage}; could not empty the consumed file either: {ex.Message}");
        }
    }

    private static string? GetExistingInboxPath(string fileName)
    {
        var path = GetPath(fileName);
        return !string.IsNullOrWhiteSpace(path) && File.Exists(path)
            ? path
            : null;
    }

    private static string? GetPath(string fileName)
    {
        try
        {
            var dir = AndroidGodotAppBridge.GetExternalFilesDirPath();
            return string.IsNullOrWhiteSpace(dir)
                ? null
                : Path.Combine(dir, fileName);
        }
        catch
        {
            return null;
        }
    }
}
