// Licensed under the MIT Licence.

using System;
using System.Collections.Generic;
using System.IO;
using Godot;
using osu.Desktop.LegacyIpc;
using osu.Framework;
using osu.Framework.Development;
using osu.Framework.Godot.Platform;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Game;
using osu.Game.IPC;
using osu.Game.Tournament;
using Logger = osu.Framework.Logging.Logger;

namespace osu.Godot
{
    /// <summary>
    /// Root Godot <see cref="Node"/> hosting full <c>osu!(lazer)</c> (<see cref="OsuGameGodot"/> or <see cref="TournamentGame"/>)
    /// inside Godot 4.7+ with zero-copy <see cref="Texture2Drd"/> GPU presentation.
    /// </summary>
    public partial class GodotOsuHostNode : Node
    {
        private const string base_game_name = "osu";

        private GodotGameHost? host;
        private LegacyTcpIpcProvider? legacyIpc;
        private Texture2Drd? presentationTexture;
        private TextureRect? presentationRect;

        public override void _Ready()
        {
            string resolvedBinDir = OsuGodotBootstrap.ResolveRuntimeBinaryDirectory();
            if (!Directory.Exists(Path.Combine(resolvedBinDir, "native")))
            {
                string editorDebugDir = ProjectSettings.GlobalizePath("res://.godot/mono/temp/bin/Debug");
                if (Directory.Exists(editorDebugDir))
                    resolvedBinDir = editorDebugDir;
                else
                    resolvedBinDir = Path.GetDirectoryName(OS.GetExecutablePath()) ?? AppContext.BaseDirectory;
            }

            OsuGodotBootstrap.EnsureInitialized(resolvedBinDir);

            string cwd = System.Environment.CurrentDirectory;
            string gameName = base_game_name;
            bool tournamentClient = false;
            bool forceProduction = false;
            string? customStoragePath = null;
            string? verifyOutputDir = null;
            var forwardedGameArgs = new List<string>();

            foreach (string arg in OS.GetCmdlineUserArgs())
            {
                string[] split = arg.Split('=', 2);
                string key = split[0];
                string val = split.Length > 1 ? split[1].Trim('"') : string.Empty;

                switch (key)
                {
                    case "--tournament":
                        tournamentClient = true;
                        forwardedGameArgs.Add(arg);
                        break;

                    case "--production":
                        forceProduction = true;
                        break;

                    case "--debug-client-id":
                        if (!DebugUtils.IsDebugBuild)
                            throw new InvalidOperationException("Cannot use --debug-client-id in a non-debug build.");

                        if (!int.TryParse(val, out int clientID))
                            throw new ArgumentException("Provided client ID must be an integer.");

                        gameName = $"{base_game_name}-{clientID}";
                        break;

                    case "--storage-path":
                        customStoragePath = Path.GetFullPath(val);
                        break;

                    case "--verify-osu-godot":
                        verifyOutputDir = Path.GetFullPath(val);
                        break;

                    default:
                        forwardedGameArgs.Add(arg);
                        break;
                }
            }

            GetTree().AutoAcceptQuit = false;

            var layer = new CanvasLayer { Layer = 0 };
            AddChild(layer);

            presentationTexture = new Texture2Drd();
            presentationRect = new TextureRect
            {
                Texture = presentationTexture,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.Scale,
                MouseFilter = Control.MouseFilterEnum.Ignore
            };
            presentationRect.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            layer.AddChild(presentationRect);

            var hostOptions = new HostOptions
            {
                // Avoid colliding with another primary instance during isolated automated verification runs.
                IPCPipeName = !tournamentClient && string.IsNullOrEmpty(verifyOutputDir) ? $"{OsuGame.IPC_PIPE_NAME}-godot" : null,
                FriendlyGameName = $"{OsuGameBase.GAME_NAME} (Godot)",
            };

            host = new GodotGameHost(gameName, presentationTexture, hostOptions, customStoragePath);

            if (!host.IsPrimaryInstance)
            {
                if (trySendIPCMessage(host, cwd, forwardedGameArgs.ToArray()))
                {
                    GetTree().Quit(0);
                    return;
                }

                if (!DebugUtils.IsDebugBuild)
                {
                    Logger.Log("osu! does not support multiple running instances.", LoggingTarget.Runtime, LogLevel.Error);
                    GetTree().Quit(1);
                    return;
                }
            }

            if (host.IsPrimaryInstance && string.IsNullOrEmpty(verifyOutputDir))
            {
                try
                {
                    Logger.Log("Starting legacy IPC provider...");
                    legacyIpc = new LegacyTcpIpcProvider();
                    legacyIpc.Bind();
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, "Failed to start legacy IPC provider");
                }
            }

            GetTree().Root.FilesDropped += onFilesDropped;
            host.HostExitRequested += () => Callable.From(() => GetTree().Quit(0)).CallDeferred();

            if (tournamentClient)
            {
                host.Run(new TournamentGame());
            }
            else
            {
                host.Run(new OsuGameGodot(forwardedGameArgs.ToArray())
                {
                    EnableWebSocketServer = System.Environment.GetEnvironmentVariable("OSU_WEBSOCKET_SERVER") == "1",
                    ForceProductionEndpoints = forceProduction || System.Environment.GetEnvironmentVariable("OSU_PRODUCTION") == "1",
                    VerificationOutputDirectory = verifyOutputDir
                });
            }
        }

        public override void _Input(InputEvent @event)
        {
            host?.ProcessGodotInput(@event);
        }

        public override void _Process(double delta)
        {
            host?.PumpGodotFrame();
        }

        public override void _Notification(int what)
        {
            host?.NotifyGodotWindowEvent(what);

            if (what == NotificationWMCloseRequest)
                GetTree().Quit(0);
        }

        private void onFilesDropped(string[] files)
        {
            host?.NotifyGodotFilesDropped(files);
        }

        public override void _ExitTree()
        {
            GetTree().Root.FilesDropped -= onFilesDropped;

            legacyIpc?.Dispose();
            legacyIpc = null;

            if (host != null)
            {
                host.ShutdownFromGodot();
                host.Dispose();
                host = null;
            }
        }

        private static bool trySendIPCMessage(IIpcHost ipcHost, string cwd, string[] args)
        {
            if (args.Length == 1 && args[0].StartsWith(OsuGameBase.OSU_PROTOCOL, StringComparison.Ordinal))
            {
                var osuSchemeLinkHandler = new OsuSchemeLinkIPCChannel(ipcHost);
                if (!osuSchemeLinkHandler.HandleLinkAsync(args[0]).Wait(3000))
                    throw new IPCTimeoutException(osuSchemeLinkHandler.GetType());

                return true;
            }

            if (args.Length > 0 && args[0].Contains('.', StringComparison.Ordinal))
            {
                var importer = new ArchiveImportIPCChannel(ipcHost);

                foreach (string file in args)
                {
                    if (!importer.ImportAsync(Path.GetFullPath(file, cwd)).Wait(3000))
                        throw new IPCTimeoutException(importer.GetType());
                }

                return true;
            }

            return false;
        }
    }
}
