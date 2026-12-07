using System;
using System.Threading.Tasks;
using STS2Mobile.Launcher.Reporting;

namespace STS2Mobile;

public static partial class ModEntry
{
    // Where crash reports are kept; read once here, because Godot calls are not safe while
    // the process is going down.
    private static string _crashReportDataDir;

    private static void InstallManagedExceptionHandlers()
    {
        if (System.Threading.Interlocked.Exchange(ref _exceptionHandlersInstalled, 1) == 1)
            return;

        try
        {
            _crashReportDataDir = Godot.OS.GetUserDataDir();
        }
        catch (Exception ex)
        {
            BootstrapTrace.Log($"Crash report folder unavailable: {ex.Message}");
        }

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            try
            {
                BootstrapTrace.Log($"Unhandled managed exception: {args.ExceptionObject}");
                // Kept for the next launcher start, which asks the player before sending.
                if (args.IsTerminating)
                    CrashReportStore.RecordManaged(_crashReportDataDir, args.ExceptionObject?.ToString());
            }
            catch (Exception ex)
            {
                BootstrapTrace.Log($"Managed exception handler logging failed: {ex.Message}");
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            try
            {
                BootstrapTrace.Log($"Unobserved task exception: {args.Exception}");
            }
            catch (Exception ex)
            {
                BootstrapTrace.Log($"Managed exception handler logging failed: {ex.Message}");
            }
        };

        BootstrapTrace.Log("Managed exception handlers installed");
    }
}
