// Licensed under the MIT Licence.

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Versioning;
using Microsoft.Win32;
using osu.Desktop.IPC;
using osu.Desktop.Security;
using osu.Framework;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Game;
using osu.Game.Beatmaps;
using osu.Game.Configuration;
using osu.Game.IO;
using osu.Game.IPC;
using osu.Game.Overlays;
using osu.Game.Performance;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Mods;
using osu.Game.Updater;
using osu.Game.Utils;

namespace osu.Godot
{
    /// <summary>
    /// Desktop/Godot host implementation of <see cref="OsuGame"/> replacing <c>OsuGameDesktop</c>
    /// without SDL or Velopack dependencies.
    /// </summary>
    internal partial class OsuGameGodot : OsuGame
    {
        private OsuSchemeLinkIPCChannel? osuSchemeLinkIPCChannel;
        private ArchiveImportIPCChannel? archiveImportIPCChannel;

        [Cached(typeof(IHighPerformanceSessionManager))]
        private readonly HighPerformanceSessionManager highPerformanceSessionManager = new HighPerformanceSessionManager();

        public bool EnableWebSocketServer { get; init; }

        public bool ForceProductionEndpoints { get; init; }

        public string? VerificationOutputDirectory { get; init; }

        public override bool UseDevelopmentServer => !ForceProductionEndpoints && base.UseDevelopmentServer;

        internal RealmRulesetStore InternalRulesetStore => RulesetStore;
        internal BeatmapManager InternalBeatmapManager => BeatmapManager;
        internal OsuConfigManager InternalLocalConfig => LocalConfig;
        internal FirstRunSetupOverlay InternalFirstRunOverlay => FirstRunOverlay;
        internal Bindable<RulesetInfo> InternalRuleset => Ruleset;
        internal Bindable<IReadOnlyList<Mod>> InternalSelectedMods => SelectedMods;

        public OsuGameGodot(string[]? args = null)
            : base(args)
        {
        }

        public override Version AssemblyVersion => typeof(OsuGameGodot).Assembly.GetName().Version ?? new Version();

        public override StableStorage? GetStorageForStableInstall()
        {
            try
            {
                if (Host != null)
                {
                    string? stablePath = getStableInstallPath();
                    if (!string.IsNullOrEmpty(stablePath))
                        return new StableStorage(stablePath, Host);
                }
            }
            catch (Exception)
            {
                Logger.Log("Could not find a stable install", LoggingTarget.Runtime, LogLevel.Important);
            }

            return null;
        }

        private static string? getStableInstallPath()
        {
            static bool checkExists(string p) => Directory.Exists(Path.Combine(p, "Songs")) || File.Exists(Path.Combine(p, "osu!.cfg"));

            string? stableInstallPath;

            if (OperatingSystem.IsWindows())
            {
                try
                {
                    stableInstallPath = getStableInstallPathFromRegistry("osustable.File.osz");
                    if (!string.IsNullOrEmpty(stableInstallPath) && checkExists(stableInstallPath))
                        return stableInstallPath;

                    stableInstallPath = getStableInstallPathFromRegistry("osu!");
                    if (!string.IsNullOrEmpty(stableInstallPath) && checkExists(stableInstallPath))
                        return stableInstallPath;
                }
                catch
                {
                }
            }

            stableInstallPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"osu!");
            if (checkExists(stableInstallPath))
                return stableInstallPath;

            stableInstallPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".osu");
            if (checkExists(stableInstallPath))
                return stableInstallPath;

            return null;
        }

        [SupportedOSPlatform("windows")]
        private static string? getStableInstallPathFromRegistry(string progId)
        {
            using RegistryKey? key = Registry.ClassesRoot.OpenSubKey($@"{progId}\shell\open\command");
            string? raw = key?.GetValue(string.Empty)?.ToString();
            if (string.IsNullOrEmpty(raw))
                return null;

            string[] parts = raw.Split('"');
            return parts.Length > 1 ? parts[1].Replace("osu!.exe", string.Empty, StringComparison.OrdinalIgnoreCase) : null;
        }

        protected override UpdateManager CreateUpdateManager() => new NoActionUpdateManager();

        protected override BatteryInfo CreateBatteryInfo() => new GodotBatteryInfo();

        protected override void LoadComplete()
        {
            if (EnableWebSocketServer)
            {
                var provider = new OsuWebSocketProvider();
                Add(provider);
                Dependencies.CacheAs<IWebSocketProvider>(provider);
            }

            base.LoadComplete();

            if (OperatingSystem.IsWindows())
                LoadComponentAsync(new GodotWindowsKeyBlocker(), Add);

            LoadComponentAsync(new ElevatedPrivilegesChecker(), Add);

            osuSchemeLinkIPCChannel = new OsuSchemeLinkIPCChannel(Host, this);
            archiveImportIPCChannel = new ArchiveImportIPCChannel(Host, this);

            if (!string.IsNullOrWhiteSpace(VerificationOutputDirectory))
                Add(new OsuGodotVerificationHarness(this, VerificationOutputDirectory));
        }

        public override void SetHost(GameHost host)
        {
            base.SetHost(host);

            if (!RuntimeInfo.IsApple)
            {
                Stream? iconStream = typeof(OsuGameGodot).Assembly.GetManifestResourceStream("osu.Godot.lazer.ico");
                if (iconStream != null)
                    host.Window.SetIconFromStream(iconStream);
            }

            host.Window.Title = $"{Name} (Godot 4.7 / .NET 10)";
        }

        protected override void Dispose(bool isDisposing)
        {
            base.Dispose(isDisposing);
            osuSchemeLinkIPCChannel?.Dispose();
            archiveImportIPCChannel?.Dispose();
        }
    }
}
