using System;
using System.IO;
using System.Linq;

namespace STS2Mobile.Steam;

internal sealed partial class AndroidLocalSaveStore
{
    public bool DirectoryExists(string path) => Directory.Exists(FullPath(path));

    public string[] GetFilesInDirectory(string directoryPath)
    {
        var fullPath = FullPath(directoryPath);
        if (!Directory.Exists(fullPath))
        {
            return Array.Empty<string>();
        }

        // Not logged per folder: SaveSyncService logs one summary line per scan.
        return Directory.GetFiles(fullPath).Select(Path.GetFileName).ToArray();
    }

    public string[] GetDirectoriesInDirectory(string directoryPath)
    {
        var fullPath = FullPath(directoryPath);
        if (!Directory.Exists(fullPath))
        {
            return Array.Empty<string>();
        }

        return Directory.GetDirectories(fullPath).Select(Path.GetFileName).ToArray();
    }

    public void CreateDirectory(string directoryPath) => Directory.CreateDirectory(FullPath(directoryPath));

    public void DeleteDirectory(string directoryPath)
    {
        var fullPath = FullPath(directoryPath);
        if (!Directory.Exists(fullPath))
            return;

        Directory.Delete(fullPath, recursive: true);
        NotifyMutationCommitted(directoryPath);
    }

    public void DeleteTemporaryFiles(string directoryPath)
    {
        var fullPath = FullPath(directoryPath);
        if (!Directory.Exists(fullPath))
            return;

        foreach (var file in Directory.GetFiles(fullPath, "*.tmp"))
            File.Delete(file);
    }
}
