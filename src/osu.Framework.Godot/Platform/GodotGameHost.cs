// Licensed under the MIT Licence.

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using osu.Framework.Configuration;
using osu.Framework.Extensions;
using osu.Framework.Godot.Graphics;
using osu.Framework.Godot.Input;
using osu.Framework.Graphics.Rendering;
using osu.Framework.Input;
using osu.Framework.Input.Handlers;
using osu.Framework.Input.Handlers.Joystick;
using osu.Framework.Input.Handlers.Keyboard;
using osu.Framework.Input.Handlers.Midi;
using osu.Framework.Input.Handlers.Mouse;
using osu.Framework.Input.Handlers.Tablet;
using osu.Framework.Input.Handlers.Touch;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Framework.Threading;

namespace osu.Framework.Godot.Platform
{
    /// <summary>
    /// Godot 4.7+ <see cref="GameHost"/> implementation driving <c>osu!framework</c> inside a Godot <see cref="SceneTree"/>
    /// via <see cref="GodotWindow"/> (<see cref="DisplayServer"/>) and <see cref="GodotRenderer"/> (Main <see cref="RenderingDevice"/> + <see cref="Texture2Drd"/>).
    /// </summary>
    public class GodotGameHost : GameHost
    {
        private readonly Texture2Drd presentationTexture;
        private readonly string? ipcPipeName;
        private readonly string? customStoragePath;
        private NamedPipeIpcProvider? ipcProvider;
        private GodotWindow? godotWindow;
        private GodotThreadRunner? godotThreadRunner;

        /// <summary>
        /// Invoked on Godot's thread or scheduled when <see cref="GameHost.Exit"/> is requested by the hosted game.
        /// </summary>
        public event Action? HostExitRequested;

        public bool IsPortableInstallation { get; }

        public GodotRenderer? GodotRenderer { get; private set; }

        internal GodotWindow? GodotWindow => godotWindow;

        protected override bool ExternalMainLoop => true;

        public GodotGameHost(string gameName, Texture2Drd presentationTexture, HostOptions? options = null, string? customStoragePath = null)
            : base(gameName, options)
        {
            this.presentationTexture = presentationTexture ?? throw new ArgumentNullException(nameof(presentationTexture));
            this.customStoragePath = customStoragePath;
            ipcPipeName = Options.IPCPipeName;
            IsPortableInstallation = Options.PortableInstallation;
        }

        public override bool IsPrimaryInstance
        {
            get
            {
                ensureIpcReady();
                return base.IsPrimaryInstance;
            }
        }

        public override bool CapsLockEnabled => godotWindow?.CapsLockPressed == true;

        public override bool OnScreenKeyboardOverlapsGameWindow => godotWindow?.KeyboardAttached == false;

        protected override void SetupForRun()
        {
            ensureIpcReady();
            base.SetupForRun();
        }

        public override IEnumerable<string> UserStoragePaths
        {
            get
            {
                if (OperatingSystem.IsWindows())
                {
                    // Match WindowsGameHost: %APPDATA% (Roaming) rather than base GameHost's %LOCALAPPDATA%.
                    yield return System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData, System.Environment.SpecialFolderOption.Create);
                    yield break;
                }

                foreach (string path in base.UserStoragePaths)
                    yield return path;

                if (OperatingSystem.IsMacOS())
                {
                    // Match MacOSGameHost fallback for older osu! installations.
                    yield return Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ".local", "share");
                }
            }
        }

        protected override Storage GetDefaultGameStorage()
        {
            if (!string.IsNullOrWhiteSpace(customStoragePath))
            {
                Directory.CreateDirectory(customStoragePath);
                return GetStorage(customStoragePath);
            }

            if (IsPortableInstallation || File.Exists(Path.Combine(RuntimeInfo.StartupDirectory, FrameworkConfigManager.FILENAME)))
                return GetStorage(RuntimeInfo.StartupDirectory);

            return base.GetDefaultGameStorage();
        }

        public override Storage GetStorage(string path) => new DesktopStorage(path, this);

        protected override IWindow CreateWindow(GraphicsSurfaceType preferredSurface)
        {
            godotWindow = new GodotWindow(Options.FriendlyGameName);
            return godotWindow;
        }

        protected override Clipboard CreateClipboard() => new GodotClipboard();

        protected override ReadableKeyCombinationProvider CreateReadableKeyCombinationProvider() => new GodotReadableKeyCombinationProvider();

        protected override TextInputSource CreateTextInput()
        {
            if (Window is ISDLWindow sdlCompatibleWindow)
                return new SDLWindowTextInput(sdlCompatibleWindow);

            return base.CreateTextInput();
        }

        protected override IEnumerable<InputHandler> CreateAvailableInputHandlers()
        {
            yield return new KeyboardHandler();
            yield return new OpenTabletDriverHandler();
            yield return new GodotPenHandler();
            yield return new MouseHandler();
            yield return new TouchHandler();
            yield return new JoystickHandler();
            yield return new MidiHandler();
        }

        protected override ThreadRunner CreateThreadRunner(InputThread mainThread)
        {
            godotThreadRunner = new GodotThreadRunner(mainThread);
            return godotThreadRunner;
        }

        protected override DrawThread CreateDrawThread()
        {
            var dt = new GodotDrawThread(DrawFrame, this);
            godotThreadRunner?.AttachDrawThread(dt);
            return dt;
        }

        protected override void ChooseAndSetupRenderer()
        {
            GodotRenderer = new GodotRenderer(presentationTexture);
            SetupRendererAndWindow(GodotRenderer, GraphicsSurfaceType.Vulkan);
            GodotRenderer.SetNativeShaderCacheStorage(CacheStorage);

            // Sync Godot's frame pacing whenever MaximumDrawHz or VerticalSync changes (may fire on UpdateThread).
            var frameSync = Config.GetBindable<FrameSync>(FrameworkSetting.FrameSync);
            frameSync.BindValueChanged(e =>
            {
                FrameSync next = e.NewValue;
                if (godotWindow != null)
                    godotWindow.InvokeOnMainThread(() => applyGodotFramePacing(next));
                else
                    applyGodotFramePacing(next);
            }, true);
        }

        private void applyGodotFramePacing(FrameSync mode)
        {
            double hz = Window?.CurrentDisplayMode.Value.RefreshRate ?? 60.0;
            if (hz <= 0)
                hz = 60.0;

            switch (mode)
            {
                case FrameSync.VSync:
                    DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Enabled);
                    Engine.MaxFps = 0;
                    break;

                case FrameSync.VSyncVRR:
                    DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Adaptive);
                    Engine.MaxFps = Math.Max(30, (int)Math.Floor(Math.Min(hz * 0.985, Math.Max(hz - 2, 30))));
                    break;

                case FrameSync.Limit2x:
                    DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled);
                    Engine.MaxFps = Math.Min(1000, (int)Math.Round(hz * 2));
                    break;

                case FrameSync.Limit4x:
                    DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled);
                    Engine.MaxFps = Math.Min(1000, (int)Math.Round(hz * 4));
                    break;

                case FrameSync.Limit8x:
                    DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled);
                    Engine.MaxFps = Math.Min(1000, (int)Math.Round(hz * 8));
                    break;

                case FrameSync.Unlimited:
                    DisplayServer.WindowSetVsyncMode(DisplayServer.VSyncMode.Disabled);
                    Engine.MaxFps = AllowBenchmarkUnlimitedFrames ? 0 : 1000;
                    break;
            }
        }

        /// <summary>
        /// Pumps a single Godot <c>_Process</c> step while isolating Godot's main-thread <see cref="SynchronizationContext"/>
        /// from <see cref="GameThread.MakeCurrent"/> mutations.
        /// </summary>
        public void PumpGodotFrame()
        {
            if (godotWindow == null || ExecutionState != ExecutionState.Running)
                return;

            var previousSyncContext = SynchronizationContext.Current;
            try
            {
                godotWindow.PumpMainLoopStep();
            }
            finally
            {
                 osu.Framework.Development.ThreadSafety.ResetAllForCurrentThread();
                SynchronizationContext.SetSynchronizationContext(previousSyncContext);
            }
        }

        public void ProcessGodotInput(InputEvent evt) => godotWindow?.ProcessInputEvent(evt);

        public void NotifyGodotWindowEvent(long what) => godotWindow?.NotifyEngineNotification(what);

        public void NotifyGodotFilesDropped(string[] files) => godotWindow?.NotifyFilesDropped(files);

        protected override void PerformExit(bool immediately)
        {
            if (immediately)
            {
                base.PerformExit(true);
                return;
            }

            HostExitRequested?.Invoke();
        }

        /// <summary>
        /// Invoked from Godot's <c>_ExitTree()</c> to stop all <see cref="GameThread"/>s and release GPU/audio/database resources cleanly.
        /// </summary>
        public void ShutdownFromGodot()
        {
            var previousSyncContext = SynchronizationContext.Current;
            try
            {
                ShutdownExternalMainLoop();
                GodotRenderer?.DisposeGpuResources();
            }
            finally
            {
                osu.Framework.Development.ThreadSafety.ResetAllForCurrentThread();
                SynchronizationContext.SetSynchronizationContext(previousSyncContext);
            }
        }

        public override bool OpenFileExternally(string filename)
        {
            if (string.IsNullOrWhiteSpace(filename))
                return false;

            return OS.ShellOpen(filename) == Error.Ok;
        }

        public override bool PresentFileExternally(string filename)
        {
            if (string.IsNullOrWhiteSpace(filename))
                return false;

            return OS.ShellShowInFileManager(filename, openFolder: false) == Error.Ok;
        }

        public override void OpenUrlExternally(string url)
        {
            if (!url.CheckIsValidUrl())
                throw new ArgumentException("The provided URL must be one of either http://, https:// or mailto: protocols.", nameof(url));

            Error err = OS.ShellOpen(url);
            if (err != Error.Ok)
                osu.Framework.Logging.Logger.Log($"OS.ShellOpen failed for URL '{url}' with {err}", LoggingTarget.Runtime, LogLevel.Error);
        }

        private void ensureIpcReady()
        {
            if (string.IsNullOrEmpty(ipcPipeName) || ipcProvider != null)
                return;

            ipcProvider = new NamedPipeIpcProvider(ipcPipeName);
            ipcProvider.MessageReceived += OnMessageReceived;
            IsPrimaryInstance = ipcProvider.Bind();
        }

        public override Task SendMessageAsync(IpcMessage message)
        {
            ensureIpcReady();
            return ipcProvider!.SendMessageAsync(message);
        }

        public override Task<IpcMessage?> SendMessageWithResponseAsync(IpcMessage message)
        {
            ensureIpcReady();
            return ipcProvider!.SendMessageWithResponseAsync(message);
        }

        protected override void Dispose(bool disposing)
        {
            ipcProvider?.Dispose();
            base.Dispose(disposing);
        }
    }
}
