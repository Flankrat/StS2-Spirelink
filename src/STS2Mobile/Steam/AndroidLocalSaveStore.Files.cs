using System;
using System.IO;
using System.Threading.Tasks;

namespace STS2Mobile.Steam;

internal sealed partial class AndroidLocalSaveStore
{
    public string ReadFile(string path)
    {
        PatchHelper.Log($"[Save] Android local save read: {path} -> {FullPath(path)}");
        return ReadTextFile(path);
    }

    public Task<string> ReadFileAsync(string path)
    {
        PatchHelper.Log($"[Save] Android local save read async: {path} -> {FullPath(path)}");
        return Task.FromResult(ReadTextFile(path));
    }

    public void WriteFile(string path, string content)
    {
        WriteTextFile(path, content);
    }

    public void WriteFile(string path, byte[] bytes)
    {
        WriteBytesFile(path, bytes);
    }

    public Task WriteFileAsync(string path, string content)
    {
        WriteTextFile(path, content);
        return Task.CompletedTask;
    }

    public Task WriteFileAsync(string path, byte[] bytes)
    {
        WriteBytesFile(path, bytes);
        return Task.CompletedTask;
    }

    public bool FileExists(string path)
    {
        var fullPath = FullPath(path);
        var exists = File.Exists(fullPath);
        if (exists)
            PatchHelper.Log($"[Save] Android local save exists: {path} -> {fullPath} = {exists}");
        return exists;
    }

    public void DeleteFile(string path)
    {
        var fullPath = FullPath(path);
        if (!File.Exists(fullPath))
            return;

        File.Delete(fullPath);
        PatchHelper.Log($"[Save] Android local save delete: {path} -> {fullPath}");
        NotifyMutationCommitted(path);
    }

    public void RenameFile(string sourcePath, string destinationPath)
    {
        var source = FullPath(sourcePath);
        var destination = FullPath(destinationPath);
        EnsureParentDirectory(destination);

        File.Move(source, destination, overwrite: true);
        PatchHelper.Log(
            $"[Save] Android local save rename: {sourcePath} -> {destinationPath}"
        );
        NotifyMutationCommitted(destinationPath);
    }

    public DateTimeOffset GetLastModifiedTime(string path)
    {
        var fullPath = FullPath(path);
        return File.Exists(fullPath)
            ? new DateTimeOffset(File.GetLastWriteTimeUtc(fullPath), TimeSpan.Zero)
            : DateTimeOffset.MinValue;
    }

    public int GetFileSize(string path)
    {
        var fullPath = FullPath(path);
        return File.Exists(fullPath) ? checked((int)new FileInfo(fullPath).Length) : 0;
    }

    public void SetLastModifiedTime(string path, DateTimeOffset time)
    {
        var fullPath = FullPath(path);
        if (File.Exists(fullPath) && time > DateTimeOffset.MinValue)
            File.SetLastWriteTimeUtc(fullPath, time.UtcDateTime);
    }

    public string GetFullPath(string filename)
    {
        return FullPath(filename);
    }
}
