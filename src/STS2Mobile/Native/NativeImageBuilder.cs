using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using STS2Mobile.Launcher;

namespace STS2Mobile.Native;

// Compiles the captured (baked) game assembly to native code on the phone, in three programs
// shipped in the APK's native library folder:
//   1. libspirelink-aot-driver.so: Mono's AOT compiler, sts2.dll -> sts2.s (assembly text)
//   2. libspirelink-llvm-mc.so:    LLVM assembler, sts2.s -> sts2.o
//   3. libspirelink-lld.so:        LLVM linker, sts2.o -> sts2.dll.so (what Mono loads)
// The result is installed as the active pair in <user data>/aot, used from the next game start.
// Takes about two minutes and ~1 GB of free space while it runs (the .s and .o are deleted as
// soon as the next step has used them).
internal static class NativeImageBuilder
{
    private static int _running;

    // Starts a build on a background thread unless one is already running.
    internal static void StartInBackground(string dataDir, Action<string> log)
    {
        if (Interlocked.Exchange(ref _running, 1) == 1)
            return;
        var thread = new Thread(() =>
        {
            try
            {
                Build(dataDir, log);
            }
            catch (Exception ex)
            {
                log($"[Native] building the native image failed: {ex.Message}");
                try
                {
                    // Remember the failure for this capture, so it isn't retried on every start;
                    // a game or app update makes a new capture and tries again.
                    var files = new NativeModeFiles(dataDir);
                    File.WriteAllText(files.BuildFailed, File.ReadAllText(files.CaptureDone));
                }
                catch
                {
                    // without the marker the next start simply tries again
                }
            }
            finally
            {
                _running = 0;
            }
        })
        {
            IsBackground = true,
            Name = "Spirelink native image",
            Priority = ThreadPriority.BelowNormal,
        };
        thread.Start();
    }

    internal static void Build(string dataDir, Action<string> log)
    {
        var files = new NativeModeFiles(dataDir);
        var publish = Path.GetDirectoryName(GameRuntimeSlot.FindActiveAndroidAssemblyPath(dataDir))!;
        var sourceMvid = NativeModeFiles.ReadMvid(Path.Combine(publish, "sts2.dll"));
        if (!files.CaptureMatches(sourceMvid))
            throw new InvalidOperationException("no finished capture for the installed game and this Spirelink build");

        var libraries = RuntimeLibraryDirectory();
        var work = files.BuildDirectory;
        if (Directory.Exists(work))
            Directory.Delete(work, recursive: true);
        Directory.CreateDirectory(work);
        File.Delete(files.BuildLog);
        var assembly = Path.Combine(work, "sts2.dll");
        File.Copy(files.CaptureAssembly, assembly);
        var started = Stopwatch.StartNew();

        // 1. AOT compile. The work folder comes first on the assembly path, so the baked sts2.dll
        //    is the one the compiler sees; everything else comes from the game's assembly folder.
        //    The runtime's component libraries must be on LD_LIBRARY_PATH (marshalling stubs).
        var source = Path.Combine(work, "sts2.s");
        log("[Native] compiling the game to native code (1/3)...");
        Run(files, Path.Combine(libraries, "libspirelink-aot-driver.so"),
            new[] { libraries, work + ":" + publish, "--aot=asmonly,outfile=" + source, assembly },
            libraries);
        RequireOutput(source);

        // 2. Assemble.
        var objectFile = Path.Combine(work, "sts2.o");
        log("[Native] assembling (2/3)...");
        Run(files, Path.Combine(libraries, "libspirelink-llvm-mc.so"),
            new[] { "-triple=aarch64-linux-android", "-filetype=obj", "-o", objectFile, source },
            libraries);
        File.Delete(source);
        RequireOutput(objectFile);

        // 3. Link into the library Mono loads, in a staging folder next to the active one.
        log("[Native] linking (3/3)...");
        var staging = files.ImageStaging;
        if (Directory.Exists(staging))
            Directory.Delete(staging, recursive: true);
        Directory.CreateDirectory(staging);
        // lld is a multi-call program: under this file name it needs to be told it is ld.lld.
        Run(files, Path.Combine(libraries, "libspirelink-lld.so"),
            new[] { "-flavor", "gnu", "-shared", "--strip-debug", "-o", Path.Combine(staging, "sts2.dll.so"), objectFile },
            libraries);
        File.Delete(objectFile);
        RequireOutput(Path.Combine(staging, "sts2.dll.so"));

        // Install: the assembly and manifest go with the code, then the folder is swapped in.
        File.Move(assembly, Path.Combine(staging, "sts2.dll"));
        File.Copy(files.CaptureManifest, Path.Combine(staging, "manifest.json"));
        files.RemoveImage();
        Directory.Move(staging, files.Image);
        Directory.Delete(work, recursive: true);
        log($"[Native] native image ready after {started.Elapsed.TotalSeconds:0} s; it is used from the next game start.");
    }

    // Runs one tool at low CPU priority, appending its output to native/build.log.
    private static void Run(NativeModeFiles files, string program, IReadOnlyList<string> arguments, string libraries)
    {
        if (!File.Exists(program))
            throw new FileNotFoundException("native-mode tool missing from the app", program);
        var info = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // "nice" keeps the compile from slowing the game down (Android has it from version 10).
        if (File.Exists("/system/bin/nice"))
        {
            info.FileName = "/system/bin/nice";
            info.ArgumentList.Add("-n");
            info.ArgumentList.Add("10");
            info.ArgumentList.Add(program);
        }
        else
            info.FileName = program;
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        info.Environment["LD_LIBRARY_PATH"] = libraries;

        using var log = new StreamWriter(files.BuildLog, append: true);
        log.WriteLine($"$ {Path.GetFileName(program)} {string.Join(' ', arguments)}");
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"could not start {program}");
        var output = new List<string>();
        process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (output) output.Add(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (output) output.Add(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.WaitForExit();
        lock (output)
        {
            // Mono's AOT compiler prints a line per method; keep the log small.
            foreach (var line in output.Count > 200 ? output.Take(50).Append("...").Concat(output.Skip(output.Count - 100)) : output)
                log.WriteLine(line);
        }
        log.WriteLine($"exit {process.ExitCode}");
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(program)} exited with {process.ExitCode} (see {files.BuildLog})");
    }

    private static void RequireOutput(string path)
    {
        if (!File.Exists(path) || new FileInfo(path).Length == 0)
            throw new InvalidOperationException($"{Path.GetFileName(path)} was not produced");
    }

    // The app's native library folder: where Android extracted libmonosgen-2.0.so (and the tools).
    internal static string RuntimeLibraryDirectory()
    {
        foreach (var line in File.ReadLines("/proc/self/maps"))
        {
            var index = line.IndexOf('/');
            if (index >= 0 && line.EndsWith("/libmonosgen-2.0.so", StringComparison.Ordinal))
                return Path.GetDirectoryName(line.Substring(index))!;
        }

        throw new DirectoryNotFoundException("libmonosgen-2.0.so is not mapped in this process");
    }
}
