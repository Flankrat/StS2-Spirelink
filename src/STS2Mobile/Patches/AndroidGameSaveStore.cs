using System;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Saves;
using STS2Mobile.Steam;

namespace STS2Mobile.Patches;

// Hands the phone's save folder to the game as the game's own ISaveStore.
//
// Kept apart from AndroidLocalSaveStore on purpose: a class that implements a game interface
// makes the runtime load the game's sts2.dll as soon as the class is used, and the launcher uses
// the save folder (cloud sync) before any game is downloaded. Only the game's SaveManager (see
// LauncherPatches.ConstructDefault) sees this wrapper. Every member just forwards.
internal sealed class AndroidGameSaveStore : ISaveStore
{
    private readonly AndroidLocalSaveStore _store;

    internal AndroidGameSaveStore(AndroidLocalSaveStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    public bool DirectoryExists(string path) => _store.DirectoryExists(path);
    public string[] GetFilesInDirectory(string directoryPath) => _store.GetFilesInDirectory(directoryPath);
    public string[] GetDirectoriesInDirectory(string directoryPath) => _store.GetDirectoriesInDirectory(directoryPath);
    public void CreateDirectory(string directoryPath) => _store.CreateDirectory(directoryPath);
    public void DeleteDirectory(string directoryPath) => _store.DeleteDirectory(directoryPath);
    public void DeleteTemporaryFiles(string directoryPath) => _store.DeleteTemporaryFiles(directoryPath);
    public string ReadFile(string path) => _store.ReadFile(path);
    public Task<string> ReadFileAsync(string path) => _store.ReadFileAsync(path);
    public void WriteFile(string path, string content) => _store.WriteFile(path, content);
    public void WriteFile(string path, byte[] bytes) => _store.WriteFile(path, bytes);
    public Task WriteFileAsync(string path, string content) => _store.WriteFileAsync(path, content);
    public Task WriteFileAsync(string path, byte[] bytes) => _store.WriteFileAsync(path, bytes);
    public bool FileExists(string path) => _store.FileExists(path);
    public void DeleteFile(string path) => _store.DeleteFile(path);
    public void RenameFile(string sourcePath, string destinationPath) => _store.RenameFile(sourcePath, destinationPath);
    public DateTimeOffset GetLastModifiedTime(string path) => _store.GetLastModifiedTime(path);
    public int GetFileSize(string path) => _store.GetFileSize(path);
    public void SetLastModifiedTime(string path, DateTimeOffset time) => _store.SetLastModifiedTime(path, time);
    public string GetFullPath(string filename) => _store.GetFullPath(filename);
}
