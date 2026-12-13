using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using STS2Mobile.Launcher;

namespace STS2Mobile.Native;

// Compiles the captured (baked) assemblies (NativeModeFiles.Assemblies) to native code on the
// phone, all at the same time (one thread each), with three programs shipped in the APK's native
// library folder:
//   1. libspirelink-aot-driver.so: Mono's AOT compiler, <name>.dll -> <name>.s (assembly text)
//   2. libspirelink-llvm-mc.so:    LLVM assembler, <name>.s -> <name>.o
//   3. libspirelink-lld.so:        LLVM linker, <name>.o -> <name>.dll.so (what Mono loads)
// The result is installed as the active pairs in <user data>/aot, used from the next game start.
// Takes a few minutes and ~1 GB of free space while it runs (each .s and .o is deleted as soon
// as the next step has used it).
internal static class NativeImageBuilder
{
    private static int _running;

    // The waiting screen (NativeBuildScreen) follows the build through these; both are raised on
    // the build's own threads. Progress: text, steps done, total steps. Finished: ok, message.
    internal static event Action<string, int, int> ProgressChanged;
    internal static event Action<bool, string> Finished;

    internal static bool Running => Volatile.Read(ref _running) == 1;

    // Starts a build on a background thread unless one is already running.
    internal static void StartInBackground(string dataDir, Action<string> log)
    {
        if (Interlocked.Exchange(ref _running, 1) == 1)
            return;
        var thread = new Thread(() =>
        {
            // A foreground service with a progress notification keeps the build (and its child
            // processes) going when the player leaves the app; without it Android froze or killed
            // the app and the build stopped. Same approach as RecompArch's on-phone builds.
            Notify(() => AndroidGodotAppBridge.NativeBuildStarted("Starting...", TotalSteps));
            var ok = false;
            var message = "";
            try
            {
                Build(dataDir, log);
                ok = true;
                Notify(() => AndroidGodotAppBridge.NativeBuildFinished(true, ""));
            }
            catch (Exception ex)
            {
                message = ex.Message;
                Notify(() => AndroidGodotAppBridge.NativeBuildFinished(false, "The game still runs normally. " + ex.Message));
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
                // After _running is cleared, so a listener sees the build as over.
                try
                {
                    Finished?.Invoke(ok, message);
                }
                catch (Exception ex)
                {
                    log($"[Native] build finished handler failed: {ex.Message}");
                }
            }
        })
        {
            IsBackground = true,
            Name = "Spirelink native image",
            Priority = ThreadPriority.BelowNormal,
        };
        thread.Start();
    }

    // Compile, assemble and link for each assembly: the notification's progress steps.
    private static int TotalSteps => NativeModeFiles.Assemblies.Count * 3;
    private static int _stepsDone;

    // Notification calls go to Android only, and a failure there never touches the build.
    private static void Notify(Action call)
    {
        if (!OperatingSystem.IsAndroid())
            return;
        try
        {
            call();
        }
        catch (Exception)
        {
            // no notification, the build carries on
        }
    }

    // One step of one assembly finished (or is starting): moves the notification's bar.
    private static void Progress(string text, bool stepFinished)
    {
        var done = stepFinished ? Interlocked.Increment(ref _stepsDone) : Volatile.Read(ref _stepsDone);
        Notify(() => AndroidGodotAppBridge.NativeBuildProgress(text, done, TotalSteps));
        ProgressChanged?.Invoke(text, done, TotalSteps);
    }

    internal static void Build(string dataDir, Action<string> log)
    {
        Interlocked.Exchange(ref _stepsDone, 0);
        var files = new NativeModeFiles(dataDir);
        // Read now, not at the end: this is the branch whose game is being compiled.
        var branch = NativeModeFiles.ReadBranch(dataDir);
        var publish = Path.GetDirectoryName(GameRuntimeSlot.FindActiveAndroidAssemblyPath(dataDir))!;
        if (!files.CaptureMatches(publish))
            throw new InvalidOperationException("no finished capture for the installed game and this Spirelink build");

        var libraries = RuntimeLibraryDirectory();
        var work = files.BuildDirectory;
        if (Directory.Exists(work))
            Directory.Delete(work, recursive: true);
        Directory.CreateDirectory(work);
        File.Delete(files.BuildLog);
        var staging = files.ImageStaging;
        if (Directory.Exists(staging))
            Directory.Delete(staging, recursive: true);
        Directory.CreateDirectory(staging);
        // All baked copies go in the work folder first: it comes first on the assembly path, so
        // the compiler sees the baked versions; everything else comes from the assembly folder.
        foreach (var name in NativeModeFiles.Assemblies)
            File.Copy(files.CaptureAssembly(name), Path.Combine(work, name + ".dll"));
        var started = Stopwatch.StartNew();

        // The assemblies are built at the same time, each on its own thread: every tool is
        // single-threaded and the phone has 8 cores, so GodotSharp (about 40 s) now finishes
        // while sts2 is still compiling instead of after it. Each build reads only its own files;
        // the shared build.log is written under a lock (Run).
        var count = NativeModeFiles.Assemblies.Count;
        var builds = new System.Threading.Tasks.Task[count];
        for (var i = 0; i < count; i++)
        {
            var name = NativeModeFiles.Assemblies[i];
            var step = $"{name}, {i + 1}/{count}";
            builds[i] = System.Threading.Tasks.Task.Factory.StartNew(
                () => BuildAssembly(files, libraries, work, publish, staging, name, step, log),
                System.Threading.Tasks.TaskCreationOptions.LongRunning);
        }
        try
        {
            System.Threading.Tasks.Task.WaitAll(builds);
        }
        catch (AggregateException ex)
        {
            // The first real failure, as before (the caller logs its message and remembers it).
            throw ex.Flatten().InnerExceptions[0];
        }

        // Install: each assembly and manifest goes with its code, then the folder is swapped in.
        foreach (var name in NativeModeFiles.Assemblies)
        {
            File.Move(Path.Combine(work, name + ".dll"), Path.Combine(staging, name + ".dll"));
            File.Copy(files.CaptureManifest(name), Path.Combine(staging, name + ".json"));
        }
        // Which install of the app made this image: Android gives every install or update a new
        // native library folder. Java removes an image with another folder before Godot boots
        // (NativeImageGuard), since Godot loads GodotSharp's image before any C# check runs.
        File.WriteAllText(Path.Combine(staging, NativeModeFiles.AppStampFile), RuntimeLibraryDirectory());
        File.WriteAllText(Path.Combine(staging, NativeModeFiles.BranchStampFile), branch);
        files.RemoveImage();
        Directory.Move(staging, files.Image);
        Directory.Delete(work, recursive: true);
        log($"[Native] native image ready after {started.Elapsed.TotalSeconds:0} s; it is used from the next game start.");
    }

    // One assembly: compile, assemble, link. Runs on its own thread (see Build).
    private static void BuildAssembly(NativeModeFiles files, string libraries, string work, string publish,
        string staging, string name, string step, Action<string> log)
    {
        var assembly = Path.Combine(work, name + ".dll");

        // 1. AOT compile (assembly -> .s). The runtime's component libraries must be on
        //    LD_LIBRARY_PATH (marshalling stubs).
        var source = Path.Combine(work, name + ".s");
        log($"[Native] compiling {step} to native code...");
        Progress($"Compiling {name}", stepFinished: false);
        Run(files, Path.Combine(libraries, "libspirelink-aot-driver.so"),
            new[] { libraries, work + ":" + publish, "--aot=asmonly,outfile=" + source, assembly },
            libraries);
        RequireOutput(source);

        // 2. Assemble (.s -> .o).
        var objectFile = Path.Combine(work, name + ".o");
        log($"[Native] assembling {step}...");
        Progress($"Assembling {name}", stepFinished: true);
        Run(files, Path.Combine(libraries, "libspirelink-llvm-mc.so"),
            new[] { "-triple=aarch64-linux-android", "-filetype=obj", "-o", objectFile, source },
            libraries);
        File.Delete(source);
        RequireOutput(objectFile);

        // 3. Link into the library Mono loads (.o -> .dll.so), in the staging folder. lld is a
        //    multi-call program: under this file name it needs to be told it is ld.lld.
        var code = Path.Combine(staging, name + ".dll.so");
        log($"[Native] linking {step}...");
        Progress($"Linking {name}", stepFinished: true);
        Run(files, Path.Combine(libraries, "libspirelink-lld.so"),
            new[] { "-flavor", "gnu", "-shared", "--strip-debug", "-o", code, objectFile },
            libraries);
        File.Delete(objectFile);
        RequireOutput(code);
        log($"[Native] {name} done.");
        Progress($"{name} done", stepFinished: true);
    }

    private static readonly object BuildLogGate = new();

    // Runs one tool at low CPU priority, then appends its command line and output to
    // native/build.log in one locked write (two assemblies build at the same time).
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

        using var process = Process.Start(info) ?? throw new InvalidOperationException($"could not start {program}");
        var output = new List<string>();
        process.OutputDataReceived += (_, e) => { if (e.Data != null) lock (output) output.Add(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (output) output.Add(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.WaitForExit();
        // Written only now, in one go under a lock: the file used to stay open while the tool
        // ran, which a second build running at the same time could not open.
        lock (BuildLogGate)
        {
            using var log = new StreamWriter(files.BuildLog, append: true);
            log.WriteLine($"$ {Path.GetFileName(program)} {string.Join(' ', arguments)}");
            lock (output)
            {
                // Mono's AOT compiler prints a line per method; keep the log small.
                foreach (var line in output.Count > 200 ? output.Take(50).Append("...").Concat(output.Skip(output.Count - 100)) : output)
                    log.WriteLine(line);
            }
            log.WriteLine($"exit {process.ExitCode}");
        }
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
