using System;
using System.Runtime.InteropServices;

namespace STS2Mobile.Native;

// Native-mode log lines. Spirelink's own log only reaches logcat once its log callback is set
// up, which is after startup patching, so the lines from that early phase also go straight
// to Android's log (tag STS2Mobile) to be visible with adb.
internal static class NativeLog
{
    private const int Info = 4; // ANDROID_LOG_INFO

    [DllImport("log", EntryPoint = "__android_log_write")]
    private static extern int AndroidLogWrite(int priority, string tag, string text);

    internal static void Write(string message)
    {
        PatchHelper.Log(message);
        if (!OperatingSystem.IsAndroid())
            return;
        try
        {
            AndroidLogWrite(Info, "STS2Mobile", message);
        }
        catch
        {
            // logcat is only a convenience; PatchHelper.Log above has the line
        }
    }
}
