// Spirelink native mode: runs Mono's own command-line driver (mono_main, exported by
// libmonosgen-2.0.so) as a separate process, so Mono's AOT compiler can compile the game's
// assembly to native code on the phone. Shipped in the APK as libspirelink-aot-driver.so: Android
// only lets an app run files from its native library folder, and only extracts lib*.so there.
//
//   libspirelink-aot-driver.so <runtime dir> <assembly path> <mono args...>
//
// <runtime dir> holds libmonosgen-2.0.so and its libmono-component-*.so libraries (put it on
// LD_LIBRARY_PATH too: without the marshal-ilgen component every P/Invoke wrapper gets compiled
// as a thrower). <assembly path> is a ':'-separated list of folders with the assemblies,
// System.Private.CoreLib.dll included. The remaining arguments go to mono_main unchanged.
#include <dlfcn.h>
#include <stdio.h>
#include <stdlib.h>

typedef int (*mono_main_fn)(int argc, char *argv[]);
typedef void (*set_path_fn)(const char *path);

int main(int argc, char *argv[])
{
    if (argc < 4) {
        fprintf(stderr, "usage: %s <runtime dir> <assembly path> <mono args...>\n", argv[0]);
        return 2;
    }

    // Load the runtime and find its entry points.
    char lib[4096];
    snprintf(lib, sizeof lib, "%s/libmonosgen-2.0.so", argv[1]);
    void *mono = dlopen(lib, RTLD_NOW | RTLD_GLOBAL);
    if (!mono) {
        fprintf(stderr, "dlopen %s: %s\n", lib, dlerror());
        return 3;
    }
    mono_main_fn mono_main = (mono_main_fn)dlsym(mono, "mono_main");
    set_path_fn set_path = (set_path_fn)dlsym(mono, "mono_set_assemblies_path");
    if (!mono_main) {
        fprintf(stderr, "mono_main is not exported by %s\n", lib);
        return 4;
    }

    // Where System.Private.CoreLib and every referenced assembly are found.
    setenv("MONO_PATH", argv[2], 1);
    if (set_path)
        set_path(argv[2]);

    // mono_main gets argv[0] followed by the mono arguments.
    argv[2] = argv[0];
    return mono_main(argc - 2, argv + 2);
}
