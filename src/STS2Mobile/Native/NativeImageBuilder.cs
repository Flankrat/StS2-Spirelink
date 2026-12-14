using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using STS2Mobile.Launcher;

namespace STS2Mobile.Native;

// Compiles the captured assemblies (the baked NativeModeFiles.Assemblies plus the plain ones,
// NativePlainAssemblies) to native code on the phone, a few at a time, with three programs
// shipped in the APK's native library folder:
//   1. libspirelink-aot-driver.so: Mono's AOT compiler, <name>.dll -> <name>.s (assembly text)
//   2. libspirelink-llvm-mc.so:    LLVM assembler, <name>.s -> <name>.o
//   3. libspirelink-lld.so:        LLVM linker, <name>.o -> <name>.dll.so (what Mono loads)
// The result is installed as the active pairs in <user data>/aot, used from the next game start.
// Takes a few minutes and ~1 GB of free space while it runs (each .s and .o is deleted as soon
// as the next step has used it). Then the atlases and textures are converted (NativeAtlases,
// NativeTextures), which keeps ~1 GB more with the image.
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
        try
        {
            // 3 per assembly (compile, assemble, link), then converting the atlases, then
            // installing: the bar is full only when everything is done.
            Volatile.Write(ref _totalSteps, Math.Max(1, new NativeModeFiles(dataDir).CaptureAssemblyNames.Count) * 3 + ExtraSteps);
        }
        catch (Exception)
        {
            // the bar is only approximate then
        }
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

    // Compile, assemble and link for each captured assembly: the notification's progress steps.
    // Textures (NativeTextures) take as long as a good part of the code, so they get many steps.
    private const int TextureSteps = 100;
    // Scenes (NativeScenes): loading and saving ~1,000 of them takes a minute or two.
    private const int SceneSteps = 30;
    private const int ExtraSteps = 2 + TextureSteps + SceneSteps; // atlases, textures, scenes, image installed
    private static int _totalSteps = 6 + ExtraSteps;
    // Steps finished per assembly, so a skipped one adds only its remaining steps.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> AssemblySteps = new(StringComparer.Ordinal);
    private static int TotalSteps => Volatile.Read(ref _totalSteps);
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

    // One step finished (or is starting): moves the notification's and the waiting screen's bar.
    // assembly: whose step it is, counted so a skipped assembly adds only what it had left.
    private static void Progress(string text, bool stepFinished, string assembly = null)
    {
        if (stepFinished && assembly != null)
            AssemblySteps.AddOrUpdate(assembly, 1, (_, steps) => steps + 1);
        // Never past the last step while work is left (it reaches it when installing is done).
        var done = stepFinished ? Interlocked.Increment(ref _stepsDone) : Volatile.Read(ref _stepsDone);
        done = Math.Min(done, TotalSteps);
        Notify(() => AndroidGodotAppBridge.NativeBuildProgress(text, done, TotalSteps));
        ProgressChanged?.Invoke(text, done, TotalSteps);
    }

    internal static void Build(string dataDir, Action<string> log)
    {
        Interlocked.Exchange(ref _stepsDone, 0);
        AssemblySteps.Clear();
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
        // Every captured assembly: the baked sts2 and GodotSharp, plus the plain ones (unchanged
        // copies, NativePlainAssemblies). All go in the work folder first: it comes first on the
        // assembly path, so the compiler sees the baked versions; the rest come from the
        // assembly folder.
        var names = files.CaptureAssemblyNames
            .OrderByDescending(name => new FileInfo(files.CaptureAssembly(name)).Length)
            .ToList();
        var plain = new HashSet<string>(names.Where(name => NativeImageManifest.Read(files.CaptureManifest(name)).Plain), StringComparer.Ordinal);
        foreach (var name in names)
            File.Copy(files.CaptureAssembly(name), Path.Combine(work, name + ".dll"));
        var started = Stopwatch.StartNew();

        // Several assemblies are built at the same time: every tool is single-threaded and the
        // phone has 8 cores. Not all at once, though: with the .NET libraries that's dozens, and
        // the biggest need a lot of memory and disk while they compile. Biggest first, so the
        // long ones (System.Private.CoreLib, sts2) don't start last. Each build reads only its
        // own files; the shared build.log is written under a lock (Run).
        var built = new System.Collections.Concurrent.ConcurrentBag<string>();
        var options = new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4) };
        try
        {
            System.Threading.Tasks.Parallel.For(0, names.Count, options, i =>
            {
                var name = names[i];
                var step = $"{name}, {i + 1}/{names.Count}";
                try
                {
                    BuildAssembly(files, libraries, work, publish, staging, name, step, log);
                    built.Add(name);
                }
                catch (Exception ex) when (plain.Contains(name))
                {
                    // A plain library that won't compile stays on JIT; the rest of the image is
                    // still worth having. Not tried again until the next app update.
                    log($"[Native] {name} could not be compiled and stays on JIT: {ex.Message}");
                    files.AddPlainExcluded(name);
                    File.Delete(Path.Combine(staging, name + ".dll.so"));
                    // Only the steps it hadn't finished, so the bar doesn't jump ahead.
                    for (var left = AssemblySteps.GetValueOrDefault(name); left < 3; left++)
                        Progress($"{name} skipped", stepFinished: true, name);
                }
            });
        }
        catch (AggregateException ex)
        {
            // The first real failure, as before (the caller logs its message and remembers it).
            throw ex.Flatten().InnerExceptions[0];
        }

        // The game's atlases, converted for the phone's GPU (NativeAtlases). They go in the image
        // folder, so they are kept and removed with it. A failure only means they load the old way.
        try
        {
            Progress("Converting the game's atlases", stepFinished: false);
            NativeAtlases.Convert(staging, log);
        }
        catch (Exception ex)
        {
            log($"[Atlases] converting the atlases failed; they load the old way: {ex.Message}");
            try
            {
                Directory.Delete(Path.Combine(staging, NativeAtlases.FolderName), recursive: true);
            }
            catch
            {
                // without pages.txt the folder is never used anyway
            }
        }
        Progress("Converting the game's textures", stepFinished: true);

        // The game's other textures, the same way (NativeTextures): resource packs in the image
        // folder, mounted at game start. A failure only means they load the old way.
        var reported = 0;
        try
        {
            NativeTextures.Convert(staging, log, (done, total) =>
            {
                // TextureSteps steps over all textures; only when a whole one more is reached.
                var steps = total == 0 ? TextureSteps : done * TextureSteps / total;
                while (Volatile.Read(ref reported) < steps)
                {
                    var before = Volatile.Read(ref reported);
                    if (Interlocked.CompareExchange(ref reported, before + 1, before) == before)
                        Progress($"Converting the game's textures, {done}/{total}", stepFinished: true);
                }
            });
        }
        catch (Exception ex)
        {
            log($"[Textures] converting the textures failed; they load the old way: {ex.Message}");
            try
            {
                Directory.Delete(Path.Combine(staging, NativeTextures.FolderName), recursive: true);
            }
            catch
            {
                // without textures.txt the folder is never used anyway
            }
        }
        // The list of assets the next start loads early (AndroidCommonPrefetch); a failure only
        // means the first start saves it instead.
        STS2Mobile.Patches.AndroidCommonPrefetch.WriteListForBuild(staging, log);
        // Steps a short or failed run didn't reach, so the bar ends in the same place.
        for (; reported < TextureSteps; reported++)
            Progress("Converting the game's textures", stepFinished: true);

        // The game's text scenes to binary (NativeScenes), the same way: packs mounted at game
        // start. A failure only means they load as text.
        var sceneSteps = 0;
        try
        {
            NativeScenes.Convert(staging, log, (done, total) =>
            {
                var steps = total == 0 ? SceneSteps : done * SceneSteps / total;
                while (Volatile.Read(ref sceneSteps) < steps)
                {
                    var before = Volatile.Read(ref sceneSteps);
                    if (Interlocked.CompareExchange(ref sceneSteps, before + 1, before) == before)
                        Progress($"Converting the game's scenes, {done}/{total} (keep Spirelink open)", stepFinished: true);
                }
            });
        }
        catch (Exception ex)
        {
            log($"[Scenes] converting the scenes failed; they load as text: {ex.Message}");
            try
            {
                Directory.Delete(Path.Combine(staging, NativeScenes.FolderName), recursive: true);
            }
            catch
            {
                // without scenes.txt the folder is never used anyway
            }
        }
        for (; sceneSteps < SceneSteps; sceneSteps++)
            Progress("Converting the game's scenes", stepFinished: true);
        // Not a step of its own: the texture steps cover up to here, "Done" comes after the move.
        Progress("Installing", stepFinished: false);

        // Install: each assembly and manifest goes with its code, then the folder is swapped in.
        foreach (var name in built)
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
        Progress("Done", stepFinished: true);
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
        Progress($"Assembling {name}", stepFinished: true, name);
        Run(files, Path.Combine(libraries, "libspirelink-llvm-mc.so"),
            new[] { "-triple=aarch64-linux-android", "-filetype=obj", "-o", objectFile, source },
            libraries);
        File.Delete(source);
        RequireOutput(objectFile);

        // 3. Link into the library Mono loads (.o -> .dll.so), in the staging folder. lld is a
        //    multi-call program: under this file name it needs to be told it is ld.lld.
        //    --no-relax: in a small library the GOT is within 1 MB of the code, and lld then
        //    shortens "adrp + add" to "nop + adr". Mono finds a PLT entry's GOT slot by decoding
        //    exactly the instructions it wrote (tramp-arm64.c), so a shortened entry made it abort
        //    (sts2 and GodotSharp are big enough that it never happened to them).
        var code = Path.Combine(staging, name + ".dll.so");
        log($"[Native] linking {step}...");
        Progress($"Linking {name}", stepFinished: true, name);
        Run(files, Path.Combine(libraries, "libspirelink-lld.so"),
            new[] { "-flavor", "gnu", "-shared", "--strip-debug", "--no-relax", "-o", code, objectFile },
            libraries);
        File.Delete(objectFile);
        RequireOutput(code);
        log($"[Native] {name} done.");
        Progress($"{name} done", stepFinished: true, name);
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
