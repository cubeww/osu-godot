// Licensed under the MIT Licence.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using ManagedBass;
using ManagedBass.Fx;
using ManagedBass.Mix;
using ManagedBass.Wasapi;
using osu.Framework;
using StbiSharp;
using Veldrid.SPIRV;

namespace osu.Framework.Godot.Native
{
    /// <summary>
    /// Deterministically resolves native P/Invoke libraries (ManagedBass, FFmpeg, Veldrid.SPIRV, Realm, SQLite)
    /// when hosted inside Godot 4.7+'s custom <c>PluginLoadContext</c> (<c>LoadFromStream</c>).
    /// </summary>
    public static class GodotNativeLibraryResolver
    {
        private static readonly object init_lock = new object();
        private static readonly List<string> search_directories = new List<string>();
        private static readonly ConcurrentDictionary<Assembly, byte> registered_assemblies = new ConcurrentDictionary<Assembly, byte>();
        private static readonly ConcurrentDictionary<string, IntPtr> resolved_handles = new ConcurrentDictionary<string, IntPtr>(StringComparer.OrdinalIgnoreCase);

        private static bool initialized;

        public static IReadOnlyList<string> SearchDirectories => search_directories;

        /// <summary>
        /// Initializes native library search paths and registers <see cref="NativeLibrary.SetDllImportResolver"/>
        /// for framework native dependencies plus any caller-supplied assemblies (e.g., <c>Realm</c>).
        /// </summary>
        public static void Initialize(string primaryBinaryDirectory, params Assembly[] additionalAssemblies)
        {
            lock (init_lock)
            {
                addSearchDirectoryFront(primaryBinaryDirectory);
                addSearchDirectoryFront(Path.Combine(primaryBinaryDirectory, "runtimes", getPortableRid(), "native"));
                addSearchDirectoryFront(Path.Combine(primaryBinaryDirectory, "runtimes", RuntimeInformation.RuntimeIdentifier, "native"));
                addSearchDirectoryFront(Path.Combine(primaryBinaryDirectory, "native"));

                if (!string.IsNullOrEmpty(AppContext.BaseDirectory))
                {
                    addSearchDirectory(Path.Combine(AppContext.BaseDirectory, "native"));
                    addSearchDirectory(AppContext.BaseDirectory);
                }

                // Point FFmpeg.AutoGen directly to the first directory containing avutil/avcodec.
                foreach (string dir in search_directories)
                {
                    if (containsAnyFFmpegBinary(dir))
                    {
                        ffmpeg.RootPath = dir;
                        break;
                    }
                }

                if (!initialized)
                {
                    initialized = true;

                    RegisterAssembly(typeof(Bass).Assembly);
                    RegisterAssembly(typeof(BassFx).Assembly);
                    RegisterAssembly(typeof(BassMix).Assembly);
                    RegisterAssembly(typeof(BassWasapi).Assembly);
                    RegisterAssembly(typeof(SpirvCompilation).Assembly);
                    RegisterAssembly(typeof(Stbi).Assembly);
                    RegisterAssembly(typeof(RuntimeInfo).Assembly);
                }

                foreach (var asm in additionalAssemblies)
                    RegisterAssembly(asm);
            }
        }

        public static void RegisterAssembly(Assembly? assembly)
        {
            if (assembly == null || !registered_assemblies.TryAdd(assembly, 0))
                return;

            try
            {
                NativeLibrary.SetDllImportResolver(assembly, resolveLibrary);
            }
            catch (InvalidOperationException)
            {
                // Assembly already has a DllImportResolver registered; safe to ignore.
            }
        }

        private static void addSearchDirectory(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            string fullPath = Path.GetFullPath(path);
            if (Directory.Exists(fullPath) && !search_directories.Contains(fullPath))
                search_directories.Add(fullPath);
        }

        private static void addSearchDirectoryFront(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            string fullPath = Path.GetFullPath(path);
            if (!Directory.Exists(fullPath))
                return;

            search_directories.Remove(fullPath);
            search_directories.Insert(0, fullPath);
        }

        private static IntPtr resolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
        {
            if (resolved_handles.TryGetValue(libraryName, out IntPtr cached) && cached != IntPtr.Zero)
                return cached;

            foreach (string dir in search_directories)
            {
                foreach (string candidateName in enumerateCandidateFileNames(libraryName))
                {
                    string candidatePath = Path.Combine(dir, candidateName);
                    if (!File.Exists(candidatePath))
                        continue;

                    if (NativeLibrary.TryLoad(candidatePath, out IntPtr handle))
                    {
                        resolved_handles[libraryName] = handle;
                        return handle;
                    }
                }
            }

            if (NativeLibrary.TryLoad(libraryName, assembly, searchPath, out IntPtr defaultHandle))
            {
                resolved_handles[libraryName] = defaultHandle;
                return defaultHandle;
            }

            return IntPtr.Zero;
        }

        private static IEnumerable<string> enumerateCandidateFileNames(string libraryName)
        {
            string cleanName = Path.GetFileName(libraryName);
            yield return cleanName;

            if (OperatingSystem.IsWindows())
            {
                if (!cleanName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                {
                    yield return $"{cleanName}.dll";
                    if (!cleanName.StartsWith("lib", StringComparison.OrdinalIgnoreCase))
                        yield return $"lib{cleanName}.dll";
                    else
                        yield return $"{cleanName.Substring(3)}.dll";
                }
            }
            else if (OperatingSystem.IsLinux())
            {
                if (!cleanName.Contains(".so", StringComparison.Ordinal))
                {
                    yield return $"lib{cleanName}.so";
                    yield return $"{cleanName}.so";
                }
            }
            else if (OperatingSystem.IsMacOS())
            {
                if (!cleanName.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase))
                {
                    yield return $"lib{cleanName}.dylib";
                    yield return $"{cleanName}.dylib";
                }
            }
        }

        private static bool containsAnyFFmpegBinary(string dir)
        {
            if (!Directory.Exists(dir))
                return false;

            if (OperatingSystem.IsWindows())
                return File.Exists(Path.Combine(dir, "avutil-56.dll")) || File.Exists(Path.Combine(dir, "avcodec-58.dll"));

            if (OperatingSystem.IsMacOS())
                return File.Exists(Path.Combine(dir, "libavutil.56.dylib"));

            return File.Exists(Path.Combine(dir, "libavutil.so.56")) || File.Exists(Path.Combine(dir, "libavutil.so"));
        }

        private static string getPortableRid()
        {
            string arch = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => "arm64",
                Architecture.X86 => "x86",
                _ => "x64"
            };

            if (OperatingSystem.IsWindows()) return $"win-{arch}";
            if (OperatingSystem.IsMacOS()) return RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64";
            return $"linux-{arch}";
        }
    }
}
