// Licensed under the MIT Licence.

using System;
using System.IO;
using System.Runtime.CompilerServices;
using osu.Framework;
using osu.Framework.Godot.Native;
using osu.Game.Resources;
using osu.Game.Rulesets.Catch;
using osu.Game.Rulesets.Mania;
using osu.Game.Rulesets.Osu;
using osu.Game.Rulesets.Taiko;
using Realms;
using SQLitePCL;

namespace osu.Godot
{
    /// <summary>
    /// Early module bootstrap for <c>osu.Godot</c> running inside Godot 4.7+'s <c>PluginLoadContext</c>.
    /// Configures regex timeouts, <see cref="RuntimeInfo"/> paths, native P/Invoke resolvers
    /// (ManagedBass, FFmpeg, Veldrid.SPIRV, StbiSharp, Realm, SQLite), and preloads official ruleset assemblies.
    /// </summary>
    internal static class OsuGodotBootstrap
    {
        private static bool rulesetsPreloaded;

        [ModuleInitializer]
        internal static void ModuleInit()
        {
            EnsureInitialized(ResolveRuntimeBinaryDirectory());
        }

        internal static string ResolveRuntimeBinaryDirectory()
        {
            // 1. Exported Godot build (data_<AppName>_<platform>/ contains assemblies + native/ at AppContext.BaseDirectory).
            if (!string.IsNullOrEmpty(AppContext.BaseDirectory) && Directory.Exists(Path.Combine(AppContext.BaseDirectory, "native")))
                return AppContext.BaseDirectory;

            // 2. Editor / CLI run from project directory (.godot/mono/temp/bin/<Configuration>).
            try
            {
#if DEBUG
                string[] configs = { "Debug", "ExportDebug" };
#else
                string[] configs = { "ExportRelease", "Release" };
#endif
                foreach (string cfg in configs)
                {
                    string candidate = Path.Combine(Environment.CurrentDirectory, ".godot", "mono", "temp", "bin", cfg);
                    if (Directory.Exists(Path.Combine(candidate, "native")))
                        return candidate;
                }
            }
            catch
            {
            }

            return AppContext.BaseDirectory;
        }

        internal static void EnsureInitialized(string resolvedBinDir)
        {
            AppDomain.CurrentDomain.SetData("REGEX_DEFAULT_MATCH_TIMEOUT", TimeSpan.FromMilliseconds(1000));

            RuntimeInfo.StartupDirectory = resolvedBinDir;
            RuntimeInfo.EntryAssembly = typeof(OsuGodotBootstrap).Assembly;

            GodotNativeLibraryResolver.Initialize(
                resolvedBinDir,
                typeof(Realm).Assembly,
                typeof(SQLite3Provider_e_sqlite3).Assembly);

            PreloadOfficialRulesetAssemblies();
        }

        private static void PreloadOfficialRulesetAssemblies()
        {
            if (rulesetsPreloaded)
                return;

            rulesetsPreloaded = true;

            // Godot loads project assemblies via LoadFromStream inside PluginLoadContext (Assembly.Location == "").
            // Touching each official ruleset type ensures the ALC materializes all four official ruleset assemblies
            // into AppDomain.CurrentDomain.GetAssemblies() before RealmRulesetStore scans loaded assemblies.
            _ = typeof(OsuResources).Assembly;
            _ = typeof(OsuRuleset).Assembly;
            _ = typeof(TaikoRuleset).Assembly;
            _ = typeof(CatchRuleset).Assembly;
            _ = typeof(ManiaRuleset).Assembly;
        }
    }
}
