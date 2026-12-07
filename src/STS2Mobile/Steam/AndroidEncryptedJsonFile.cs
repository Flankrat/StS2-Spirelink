using System.IO;
using System.Text.Json;
using Godot;

namespace STS2Mobile.Steam;

internal static class AndroidEncryptedJsonFile
{
    private const string DecryptStringBridgeMethod = "decryptString";
    private const string EncryptStringBridgeMethod = "encryptString";

    // Returned by GodotApp.decryptString when the data can never be decrypted.
    private const string DecryptCorruptMarker = "spirelink:decrypt-corrupt";

    // Corrupt: the file can never be read (bad bytes, wrong or invalidated key, broken JSON), so
    // deleting it is right. Unavailable: it couldn't be read this time (the Java bridge or the
    // keystore not ready yet); the file must be kept, or a slow start would sign the player out.
    internal enum LoadResult { Missing, Loaded, Unavailable, Corrupt }

    internal static T Load<T>(string path, out LoadResult result)
        where T : class
    {
        if (!File.Exists(path))
        {
            result = LoadResult.Missing;
            return null;
        }

        string json;
        try
        {
            json = Decrypt(File.ReadAllText(path));
        }
        catch (IOException)
        {
            result = LoadResult.Unavailable;
            return null;
        }
        if (json == null)
        {
            result = LoadResult.Unavailable;
            return null;
        }
        if (json == DecryptCorruptMarker)
        {
            result = LoadResult.Corrupt;
            return null;
        }
        try
        {
            var value = JsonSerializer.Deserialize<T>(json);
            result = value == null ? LoadResult.Corrupt : LoadResult.Loaded;
            return value;
        }
        catch (JsonException)
        {
            result = LoadResult.Corrupt;
            return null;
        }
    }

    internal static bool Save<T>(string path, T value)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(value);
        var encrypted = Encrypt(json);
        if (encrypted == null)
            return false;

        // Atomic (temp file + rename): a crash halfway through a plain overwrite would leave a
        // broken file, which can't be decrypted, and the player would be signed out.
        new STS2Mobile.Launcher.AtomicFileWriter().WriteAllBytes(path, System.Text.Encoding.UTF8.GetBytes(encrypted));
        return true;
    }

    internal static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
        }
    }

    private static string Encrypt(string plainText)
        => AndroidBridgeDispatcher.Run(
            () =>
            {
                var godotApp = GetGodotApp();
                return (string)godotApp?.Call(EncryptStringBridgeMethod, plainText);
            }
        );

    private static string Decrypt(string encryptedText)
        => AndroidBridgeDispatcher.Run(
            () =>
            {
                var godotApp = GetGodotApp();
                return (string)godotApp?.Call(DecryptStringBridgeMethod, encryptedText);
            }
        );

    private static GodotObject GetGodotApp()
    {
        return AndroidGodotAppBridge.TryGetInstance(out var godotApp) ? godotApp : null;
    }
}
