// Licensed under the MIT Licence.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Drawing;
using System.IO;
using System.Linq;
using Godot;
using osu.Framework.Bindables;
using osu.Framework.Configuration;
using osu.Framework.Extensions.EnumExtensions;
using osu.Framework.Godot.Input;
using osu.Framework.Graphics;
using osu.Framework.Input;
using osu.Framework.Logging;
using osu.Framework.Platform;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using DisplayIndex = osuTK.DisplayIndex;
using GodotImage = Godot.Image;
using GodotInput = Godot.Input;
using GodotKey = Godot.Key;
using GodotMouseButton = Godot.MouseButton;
using GodotVector2 = Godot.Vector2;
using GodotVector2I = Godot.Vector2I;
using OsuKey = osuTK.Input.Key;
using OsuMouseButton = osuTK.Input.MouseButton;
using OsuRectangleF = osu.Framework.Graphics.Primitives.RectangleF;
using OsuVector2 = osuTK.Vector2;
using OsuWindowMode = osu.Framework.Configuration.WindowMode;
using OsuLogger = osu.Framework.Logging.Logger;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;
using Size = System.Drawing.Size;

namespace osu.Framework.Godot.Platform
{
    /// <summary>
    /// Bridges Godot 4.7's <see cref="DisplayServer"/>, <see cref="GodotInput"/>, and <see cref="Node"/> notifications
    /// to <see cref="ISDLWindow"/>, allowing all upstream <c>osu.Framework</c> input handlers and IME text inputs to run unmodified.
    /// </summary>
    internal sealed class GodotWindow : ISDLWindow
    {
        private readonly GodotGraphicsSurface graphicsSurface;
        private readonly int mainThreadId;
        private readonly ConcurrentQueue<Action> mainThreadActions = new ConcurrentQueue<Action>();
        private readonly ConcurrentQueue<Action> pendingEvents = new ConcurrentQueue<Action>();

        private readonly Bindable<bool> isActive = new Bindable<bool>(true);
        private readonly Bindable<bool> cursorInWindow = new Bindable<bool>(true);
        private readonly Bindable<MarginPadding> borderSize = new Bindable<MarginPadding>();
        private readonly Bindable<DisplayMode> currentDisplayMode = new Bindable<DisplayMode>();

        private readonly BindableSize sizeWindowed = new BindableSize(new Size(1366, 768));
        private readonly BindableSize sizeFullscreen = new BindableSize(new Size(9999, 9999));
        private readonly BindableDouble windowPositionX = new BindableDouble(0.5);
        private readonly BindableDouble windowPositionY = new BindableDouble(0.5);
        private readonly Bindable<DisplayIndex> windowDisplayIndexBindable = new Bindable<DisplayIndex>();
        private readonly BindableBool minimiseOnFocusLoss = new BindableBool();

        private WindowState windowState = WindowState.Normal;
        private Size clientSize = new Size(1366, 768);
        private Point position;
        private Size minSize = new Size(640, 480);
        private Size maxSize = new Size(16384, 16384);
        private bool resizable = true;
        private string title = "osu! (Godot)";
        private bool relativeMouseMode;
        private GodotVector2? pendingWarpTarget;
        private GodotVector2? expectedPostCaptureWarp;
        private long postCaptureExitTickMs;
        private bool imeActive;
        private bool capsLockPressed;
        private bool penWasDown;
        private bool suppressConfigWriteback;

        public bool Exists { get; private set; }

        public GodotWindow(string appName)
        {
            mainThreadId = System.Environment.CurrentManagedThreadId;
            title = appName;
            graphicsSurface = new GodotGraphicsSurface(this);

            refreshDisplays();

            CursorStateBindable.BindValueChanged(_ => updateMouseMode());
        }

        /// <summary>
        /// Marshals <see cref="DisplayServer"/> and <see cref="GodotInput"/> calls onto Godot's main/window thread.
        /// Win32 window operations such as <c>SetWindowTextW</c> deadlock if invoked synchronously from <c>UpdateThread</c>.
        /// </summary>
        internal void InvokeOnMainThread(Action action)
        {
            if (System.Environment.CurrentManagedThreadId == mainThreadId)
                action();
            else
                mainThreadActions.Enqueue(action);
        }

        IGraphicsSurface IWindow.GraphicsSurface => graphicsSurface;

        public Bindable<CursorState> CursorStateBindable { get; } = new Bindable<CursorState>();

        public CursorState CursorState
        {
            get => CursorStateBindable.Value;
            set => CursorStateBindable.Value = value;
        }

        private OsuRectangleF? cursorConfineRect;

        public OsuRectangleF? CursorConfineRect
        {
            get => cursorConfineRect;
            set
            {
                cursorConfineRect = value;
                updateMouseMode();
            }
        }

        public bool MouseAutoCapture { set { } }

        public bool RelativeMouseMode
        {
            get => relativeMouseMode;
            set
            {
                if (relativeMouseMode == value)
                    return;

                relativeMouseMode = value;
                updateMouseMode();
            }
        }

        public bool CapsLockPressed => capsLockPressed;

        public bool KeyboardAttached => !DisplayServer.HasFeature(DisplayServer.Feature.VirtualKeyboard) || RuntimeInfo.IsDesktop;

        public IBindable<bool> CursorInWindow => cursorInWindow;
        public IBindable<bool> IsActive => isActive;
        public BindableSafeArea SafeAreaPadding { get; } = new BindableSafeArea();
        public IBindable<MarginPadding> BorderSize => borderSize;

        public OsuWindowMode DefaultWindowMode => RuntimeInfo.IsMobile ? OsuWindowMode.Fullscreen : OsuWindowMode.Windowed;

        public IEnumerable<OsuWindowMode> SupportedWindowModes =>
            RuntimeInfo.IsMobile
                ? new[] { OsuWindowMode.Fullscreen }
                : Enum.GetValues<OsuWindowMode>();

        public Bindable<OsuWindowMode> WindowMode { get; } = new Bindable<OsuWindowMode>();

        public ImmutableArray<Display> Displays { get; private set; } = ImmutableArray<Display>.Empty;

        public Display PrimaryDisplay { get; private set; } = new Display(
            0,
            "Primary",
            new Rectangle(0, 0, 1920, 1080),
            new Rectangle(0, 0, 1920, 1080),
            new[] { new DisplayMode("RGBA8", new Size(1920, 1080), 32, 60f, 0) });

        public Bindable<Display> CurrentDisplayBindable { get; } = new Bindable<Display>();

        public IBindable<DisplayMode> CurrentDisplayMode => currentDisplayMode;

        public bool Focused => isActive.Value;

        public Size ClientSize => clientSize;

        public Point Position => position;

        public bool PositionAccurate => true;

        // Godot 4 DisplayServer reports WindowGetSize(), RenderingDevice backbuffer pixels, and InputEventMouse.Position
        // in the exact same 1:1 physical pixel coordinate space (matching SDL3Window's Scale = drawableW / windowW == 1.0f).
        public Size Size => clientSize;

        public float Scale => 1f;

        public Size MinSize
        {
            get => minSize;
            set
            {
                if (value.Width < 0 || value.Height < 0 || value.Width > maxSize.Width || value.Height > maxSize.Height)
                    throw new InvalidOperationException($"Invalid MinSize {value} (MaxSize={maxSize}).");

                minSize = value;
                if (Exists)
                    InvokeOnMainThread(() => DisplayServer.WindowSetMinSize(new GodotVector2I(value.Width, value.Height)));
            }
        }

        public Size MaxSize
        {
            get => maxSize;
            set
            {
                if (value.Width <= 0 || value.Height <= 0 || value.Width < minSize.Width || value.Height < minSize.Height)
                    throw new InvalidOperationException($"Invalid MaxSize {value} (MinSize={minSize}).");

                maxSize = value;
                if (Exists)
                    InvokeOnMainThread(() => DisplayServer.WindowSetMaxSize(new GodotVector2I(value.Width, value.Height)));
            }
        }

        public bool Resizable
        {
            get => resizable;
            set
            {
                resizable = value;
                if (Exists)
                    InvokeOnMainThread(() => DisplayServer.WindowSetFlag(DisplayServer.WindowFlags.ResizeDisabled, !value));
            }
        }

        public string Title
        {
            get => title;
            set
            {
                string nextTitle = value ?? string.Empty;
                title = nextTitle;
                if (Exists)
                    InvokeOnMainThread(() => DisplayServer.WindowSetTitle(nextTitle));
            }
        }

        public WindowState WindowState
        {
            get => windowState;
            set
            {
                if (windowState == value)
                    return;

                windowState = value;
                if (Exists)
                    InvokeOnMainThread(() => applyWindowState(value));

                WindowStateChanged?.Invoke(windowState);
            }
        }

        #region Events

        public event Action? Update;
        public event Action? ExitRequested;
        public event Action? Exited;
        public event Action? Suspended;
        public event Action? Resumed;
        public event Action? LowOnMemory;
        public event Action? Resized;
        public event Action? KeymapChanged;
        public event Action<string>? DragDrop;
        public event Action<WindowState>? WindowStateChanged;
        public event Action<IEnumerable<Display>>? DisplaysChanged;

        public event Action<JoystickButton>? JoystickButtonDown;
        public event Action<JoystickButton>? JoystickButtonUp;
        public event Action<JoystickAxisSource, float>? JoystickAxisChanged;
        public event Action<Touch>? TouchDown;
        public event Action<Touch>? TouchUp;
        public event Action<OsuVector2>? MouseMove;
        public event Action<OsuVector2>? MouseMoveRelative;
        public event Action<OsuMouseButton>? MouseDown;
        public event Action<OsuMouseButton>? MouseUp;
        public event Action<OsuVector2, bool>? MouseWheel;
        public event Action<OsuKey>? KeyDown;
        public event Action<OsuKey>? KeyUp;
        public event Action<string>? TextInput;
        public event TextEditingDelegate? TextEditing;

        internal event Action<OsuVector2, bool>? PenMove;
        internal event Action<bool, OsuVector2>? PenTouch;

        #endregion

        public void SetupWindow(FrameworkConfigManager config)
        {
            refreshDisplays();

            CurrentDisplayBindable.Default = PrimaryDisplay;
            CurrentDisplayBindable.Value = PrimaryDisplay;

            config.BindWith(FrameworkSetting.MinimiseOnFocusLossInFullscreen, minimiseOnFocusLoss);
            config.BindWith(FrameworkSetting.LastDisplayDevice, windowDisplayIndexBindable);
            config.BindWith(FrameworkSetting.WindowedSize, sizeWindowed);
            config.BindWith(FrameworkSetting.SizeFullscreen, sizeFullscreen);
            config.BindWith(FrameworkSetting.WindowedPositionX, windowPositionX);
            config.BindWith(FrameworkSetting.WindowedPositionY, windowPositionY);
            config.BindWith(FrameworkSetting.WindowMode, WindowMode);

            if (!SupportedWindowModes.Contains(WindowMode.Value))
                WindowMode.Value = DefaultWindowMode;

            sizeWindowed.ValueChanged += evt =>
            {
                if (suppressConfigWriteback || !Exists || windowState != WindowState.Normal)
                    return;

                Size target = evt.NewValue;
                InvokeOnMainThread(() =>
                {
                    DisplayServer.WindowSetSize(new GodotVector2I(Math.Max(minSize.Width, target.Width), Math.Max(minSize.Height, target.Height)));
                    pollWindowMetrics();
                });
            };

            WindowMode.BindValueChanged(evt =>
            {
                switch (evt.NewValue)
                {
                    case OsuWindowMode.Fullscreen:
                        WindowState = WindowState.Fullscreen;
                        break;

                    case OsuWindowMode.Borderless:
                        WindowState = WindowState.FullscreenBorderless;
                        break;

                    case OsuWindowMode.Windowed:
                        WindowState = WindowState.Normal;
                        break;
                }
            });
        }

        public void Create()
        {
            Exists = true;
            DisplayServer.WindowSetTitle(title);
            DisplayServer.WindowSetMinSize(new GodotVector2I(minSize.Width, minSize.Height));
            DisplayServer.WindowSetFlag(DisplayServer.WindowFlags.ResizeDisabled, !resizable);

            if (WindowMode.Value == OsuWindowMode.Windowed && sizeWindowed.Value.Width >= minSize.Width && sizeWindowed.Value.Height >= minSize.Height)
            {
                GodotVector2I current = DisplayServer.WindowGetSize();
                if (current.X != sizeWindowed.Value.Width || current.Y != sizeWindowed.Value.Height)
                    DisplayServer.WindowSetSize(new GodotVector2I(sizeWindowed.Value.Width, sizeWindowed.Value.Height));
            }

            WindowMode.TriggerChange();
            pollWindowMetrics(forceNotify: true);
            updateMouseMode();
        }

        public void Run()
        {
            // Non-blocking: Godot's SceneTree drives PumpMainLoopStep() each _Process tick.
            Exists = true;
        }

        public void PumpMainLoopStep()
        {
            if (!Exists)
                return;

            while (mainThreadActions.TryDequeue(out Action? mainOp))
                mainOp.Invoke();

            pollWindowMetrics();

            while (pendingEvents.TryDequeue(out Action? ev))
                ev.Invoke();

            Update?.Invoke();
        }

        public void ProcessInputEvent(InputEvent evt)
        {
            switch (evt)
            {
                case InputEventKey keyEvt:
                    if (keyEvt.Echo)
                        break;

                    if (keyEvt.Keycode == GodotKey.Capslock && keyEvt.Pressed)
                        capsLockPressed = !capsLockPressed;

                    OsuKey osuKey = GodotInputEventMapper.ToOsuKey(keyEvt);
                    bool keyPressed = keyEvt.Pressed;
                    long unicode = keyEvt.Unicode;
                    bool hasCmdModifier = keyEvt.CtrlPressed || keyEvt.MetaPressed || keyEvt.AltPressed;

                    if (osuKey != OsuKey.Unknown)
                    {
                        pendingEvents.Enqueue(() =>
                        {
                            if (keyPressed)
                                KeyDown?.Invoke(osuKey);
                            else
                                KeyUp?.Invoke(osuKey);
                        });
                    }

                    if (keyPressed && unicode >= 32 && unicode != 127 && !hasCmdModifier)
                    {
                        string committed = char.ConvertFromUtf32((int)unicode);
                        pendingEvents.Enqueue(() => TextInput?.Invoke(committed));
                    }

                    break;

                case InputEventMouseMotion motionEvt:
                {
                    OsuVector2 pos = new OsuVector2(motionEvt.Position.X, motionEvt.Position.Y);
                    OsuVector2 rel = new OsuVector2(motionEvt.Relative.X, motionEvt.Relative.Y);

                    // Check live native capture state on Godot's main thread (matching SDL_GetWindowRelativeMouseMode in SDL3Window):
                    // while Captured, Godot parks the OS cursor at window center, so motionEvt.Position MUST NEVER be used for absolute MouseMove or PenMove.
                    bool nativeCaptured = GodotInput.MouseMode == GodotInput.MouseModeEnum.Captured;

                    // IMPORTANT: Godot's DisplayServer sets Pressure = 1.0f on ALL regular mouse motions while Left Mouse Button is held (MK_LBUTTON)!
                    // Never treat Pressure == 1.0f (or any Captured relative event) as a stylus pen, otherwise clicking with >=1px hand motion
                    // fires MousePositionAbsoluteInputFromPen with Godot's parked window-center coordinate!
                    bool isPen = !nativeCaptured && (
                        motionEvt.PenInverted ||
                        motionEvt.Tilt != GodotVector2.Zero ||
                        (motionEvt.Pressure > 0f && motionEvt.Pressure < 1f));
                    bool penPressed = isPen && (motionEvt.Pressure > 0f || (motionEvt.ButtonMask & MouseButtonMask.Left) != 0);

                    if (!nativeCaptured && expectedPostCaptureWarp is GodotVector2 warpTarget)
                    {
                        if (System.Environment.TickCount64 - postCaptureExitTickMs > 50)
                        {
                            expectedPostCaptureWarp = null;
                        }
                        else
                        {
                            float dx = Math.Abs(pos.X - warpTarget.X);
                            float dy = Math.Abs(pos.Y - warpTarget.Y);
                            if (dx <= 6f && dy <= 6f)
                            {
                                expectedPostCaptureWarp = null;
                            }
                            else
                            {
                                // Ignore Godot's synchronous SetCursorPos(old_x, old_y / center) WM_MOUSEMOVE emitted on Captured exit.
                                break;
                            }
                        }
                    }

                    if (cursorConfineRect is OsuRectangleF confine && CursorState.HasFlagFast(CursorState.Confined) && !nativeCaptured && isActive.Value)
                    {
                        float clampedX = Math.Clamp(pos.X, confine.Left, confine.Right);
                        float clampedY = Math.Clamp(pos.Y, confine.Top, confine.Bottom);
                        if (Math.Abs(clampedX - pos.X) > 0.5f || Math.Abs(clampedY - pos.Y) > 0.5f)
                        {
                            pos = new OsuVector2(clampedX, clampedY);
                            GodotInput.WarpMouse(new GodotVector2(clampedX, clampedY));
                        }
                    }

                    pendingEvents.Enqueue(() =>
                    {
                        if (nativeCaptured)
                        {
                            if (rel != OsuVector2.Zero)
                                MouseMoveRelative?.Invoke(rel);
                        }
                        else if (isPen)
                        {
                            PenMove?.Invoke(pos, penPressed);
                            if (penPressed != penWasDown)
                            {
                                penWasDown = penPressed;
                                PenTouch?.Invoke(penPressed, pos);
                            }
                        }
                        else
                        {
                            MouseMove?.Invoke(pos);
                        }
                    });
                    break;
                }

                case InputEventMouseButton btnEvt:
                {
                    if (GodotInputEventMapper.TryMapMouseButton(btnEvt.ButtonIndex, out OsuMouseButton mb))
                    {
                        // Match SDL3Window.handleMouseButtonEvent: emit only MouseDown/MouseUp (never MouseMove, because in/around
                        // Captured mode Godot parks the OS cursor at screen center so btnEvt.Position is the window center!).
                        bool down = btnEvt.Pressed;
                        pendingEvents.Enqueue(() =>
                        {
                            if (down)
                                MouseDown?.Invoke(mb);
                            else
                                MouseUp?.Invoke(mb);
                        });
                    }
                    else if (btnEvt.Pressed)
                    {
                        float factor = btnEvt.Factor <= 0f ? 1f : btnEvt.Factor;
                        OsuVector2 wheelDelta = btnEvt.ButtonIndex switch
                        {
                            GodotMouseButton.WheelUp => new OsuVector2(0f, factor),
                            GodotMouseButton.WheelDown => new OsuVector2(0f, -factor),
                            GodotMouseButton.WheelLeft => new OsuVector2(factor, 0f),
                            GodotMouseButton.WheelRight => new OsuVector2(-factor, 0f),
                            _ => OsuVector2.Zero
                        };

                        if (wheelDelta != OsuVector2.Zero)
                            pendingEvents.Enqueue(() => MouseWheel?.Invoke(wheelDelta, false));
                    }

                    break;
                }

                case InputEventPanGesture panEvt:
                {
                    OsuVector2 delta = new OsuVector2(-panEvt.Delta.X, -panEvt.Delta.Y);
                    if (delta != OsuVector2.Zero)
                        pendingEvents.Enqueue(() => MouseWheel?.Invoke(delta, true));
                    break;
                }

                case InputEventScreenTouch touchEvt:
                {
                    if (GodotInputEventMapper.TryMapTouchSource(touchEvt.Index, out TouchSource src))
                    {
                        var touch = new Touch(src, new OsuVector2(touchEvt.Position.X, touchEvt.Position.Y));
                        bool pressed = touchEvt.Pressed;
                        pendingEvents.Enqueue(() =>
                        {
                            if (pressed)
                                TouchDown?.Invoke(touch);
                            else
                                TouchUp?.Invoke(touch);
                        });
                    }

                    break;
                }

                case InputEventScreenDrag dragEvt:
                {
                    if (GodotInputEventMapper.TryMapTouchSource(dragEvt.Index, out TouchSource src))
                    {
                        var touch = new Touch(src, new OsuVector2(dragEvt.Position.X, dragEvt.Position.Y));
                        pendingEvents.Enqueue(() => TouchDown?.Invoke(touch));
                    }

                    break;
                }

                case InputEventJoypadButton joyBtn:
                {
                    if (GodotInputEventMapper.TryMapJoyButton(joyBtn.ButtonIndex, out JoystickButton jb))
                    {
                        bool pressed = joyBtn.Pressed;
                        pendingEvents.Enqueue(() =>
                        {
                            if (pressed)
                                JoystickButtonDown?.Invoke(jb);
                            else
                                JoystickButtonUp?.Invoke(jb);
                        });
                    }

                    break;
                }

                case InputEventJoypadMotion joyAxis:
                {
                    if (GodotInputEventMapper.TryMapJoyAxis(joyAxis.Axis, out JoystickAxisSource axis))
                    {
                        float val = Math.Clamp(joyAxis.AxisValue, -1f, 1f);
                        pendingEvents.Enqueue(() => JoystickAxisChanged?.Invoke(axis, val));
                    }

                    break;
                }
            }
        }

        public void NotifyEngineNotification(long what)
        {
            switch (what)
            {
                case Node.NotificationWMWindowFocusIn:
                case Node.NotificationApplicationFocusIn:
                    isActive.Value = true;
                    updateMouseMode();
                    KeymapChanged?.Invoke();
                    break;

                case Node.NotificationWMWindowFocusOut:
                case Node.NotificationApplicationFocusOut:
                    isActive.Value = false;
                    updateMouseMode();
                    if (minimiseOnFocusLoss.Value && windowState == WindowState.Fullscreen)
                        DisplayServer.WindowSetMode(DisplayServer.WindowMode.Minimized);
                    break;

                case Node.NotificationWMMouseEnter:
                    cursorInWindow.Value = true;
                    break;

                case Node.NotificationWMMouseExit:
                    cursorInWindow.Value = false;
                    break;

                case Node.NotificationWMCloseRequest:
                    ExitRequested?.Invoke();
                    break;

                case Node.NotificationOsImeUpdate:
                    if (imeActive)
                    {
                        string composition = DisplayServer.ImeGetText() ?? string.Empty;
                        GodotVector2I selection = DisplayServer.ImeGetSelection();
                        int start = Math.Max(0, selection.X);
                        int length = Math.Max(0, selection.Y - selection.X);
                        pendingEvents.Enqueue(() => TextEditing?.Invoke(composition, start, length));
                    }

                    break;

                case Node.NotificationOsMemoryWarning:
                    LowOnMemory?.Invoke();
                    break;

                case Node.NotificationApplicationPaused:
                    Suspended?.Invoke();
                    break;

                case Node.NotificationApplicationResumed:
                    Resumed?.Invoke();
                    break;
            }
        }

        public void NotifyFilesDropped(string[] files)
        {
            if (files == null || files.Length == 0)
                return;

            foreach (string path in files)
            {
                if (!string.IsNullOrWhiteSpace(path))
                {
                    string captured = path;
                    pendingEvents.Enqueue(() => DragDrop?.Invoke(captured));
                }
            }
        }

        public void CycleMode()
        {
            var modes = SupportedWindowModes.ToList();
            int idx = modes.IndexOf(WindowMode.Value);
            WindowMode.Value = modes[(idx + 1) % modes.Count];
        }

        public void OnDraw()
        {
        }

        public void Close()
        {
            if (!Exists)
                return;

            Exists = false;
            Exited?.Invoke();
        }

        public void Raise()
        {
            if (Exists)
                InvokeOnMainThread(() => DisplayServer.WindowMoveToForeground());
        }

        public void Hide()
        {
        }

        public void Show()
        {
            Raise();
        }

        public void Flash(bool flashUntilFocused = false)
        {
            if (Exists)
                InvokeOnMainThread(() => DisplayServer.WindowRequestAttention());
        }

        public void CancelFlash()
        {
        }

        public void EnableScreenSuspension()
        {
            InvokeOnMainThread(() => DisplayServer.ScreenSetKeepOn(false));
        }

        public void DisableScreenSuspension()
        {
            InvokeOnMainThread(() => DisplayServer.ScreenSetKeepOn(true));
        }

        public void SetIconFromStream(Stream imageStream)
        {
            try
            {
                byte[] rawBytes;
                using (var ms = new MemoryStream())
                {
                    imageStream.CopyTo(ms);
                    rawBytes = ms.ToArray();
                }

                ReadOnlySpan<byte> decodeSlice = extractBestIconImageSlice(rawBytes);
                using var sharpImg = SixLabors.ImageSharp.Image.Load<Rgba32>(decodeSlice);
                int w = sharpImg.Width;
                int h = sharpImg.Height;
                byte[] pixels = new byte[w * h * 4];
                sharpImg.CopyPixelDataTo(pixels);

                InvokeOnMainThread(() =>
                {
                    using var gdImg = GodotImage.CreateFromData(w, h, false, GodotImage.Format.Rgba8, pixels);
                    DisplayServer.SetIcon(gdImg);
                });
            }
            catch (Exception ex)
            {
                OsuLogger.Log($"Failed to set window icon via DisplayServer: {ex.Message}");
            }
        }

        private static ReadOnlySpan<byte> extractBestIconImageSlice(byte[] rawBytes)
        {
            // Windows .ico header: [00 00] [01 00] [count_lo count_hi] followed by 16-byte ICONDIRENTRY records.
            if (rawBytes.Length > 22 && rawBytes[0] == 0 && rawBytes[1] == 0 && rawBytes[2] == 1 && rawBytes[3] == 0)
            {
                int count = rawBytes[4] | (rawBytes[5] << 8);
                int bestOffset = -1;
                int bestSize = 0;

                for (int i = 0; i < count; i++)
                {
                    int entryPos = 6 + i * 16;
                    if (entryPos + 16 > rawBytes.Length)
                        break;

                    int bytesInRes = BitConverter.ToInt32(rawBytes, entryPos + 8);
                    int imageOffset = BitConverter.ToInt32(rawBytes, entryPos + 12);

                    if (imageOffset >= 0 && bytesInRes > 8 && imageOffset + bytesInRes <= rawBytes.Length)
                    {
                        // Prefer embedded PNG frames (\x89PNG\r\n\x1a\n) with the largest byte size (typically 256x256).
                        bool isPng = rawBytes[imageOffset] == 0x89 &&
                                     rawBytes[imageOffset + 1] == 0x50 &&
                                     rawBytes[imageOffset + 2] == 0x4E &&
                                     rawBytes[imageOffset + 3] == 0x47;
                        if (isPng && bytesInRes > bestSize)
                        {
                            bestSize = bytesInRes;
                            bestOffset = imageOffset;
                        }
                    }
                }

                if (bestOffset >= 0)
                    return new ReadOnlySpan<byte>(rawBytes, bestOffset, bestSize);
            }

            return rawBytes;
        }

        public Point PointToClient(Point point) => new Point(point.X - position.X, point.Y - position.Y);
        public Point PointToScreen(Point point) => new Point(point.X + position.X, point.Y + position.Y);

        public void UpdateMousePosition(OsuVector2 mousePosition)
        {
            if (!Exists || !isActive.Value)
                return;

            var target = new GodotVector2(mousePosition.X, mousePosition.Y);
            pendingWarpTarget = target;

            InvokeOnMainThread(() =>
            {
                if (!Exists || !isActive.Value)
                    return;

                if (GodotInput.MouseMode != GodotInput.MouseModeEnum.Captured)
                    GodotInput.WarpMouse(target);
            });
        }

        public void StartTextInput(TextInputProperties properties)
        {
            imeActive = true;
            InvokeOnMainThread(() => DisplayServer.WindowSetImeActive(true));
        }

        public void StopTextInput()
        {
            imeActive = false;
            InvokeOnMainThread(() => DisplayServer.WindowSetImeActive(false));
        }

        public void SetTextInputRect(OsuRectangleF rectangle)
        {
            if (imeActive)
            {
                var pos = new GodotVector2I((int)rectangle.Left, (int)rectangle.Bottom);
                InvokeOnMainThread(() => DisplayServer.WindowSetImePosition(pos));
            }
        }

        public void ResetIme()
        {
            if (imeActive)
            {
                InvokeOnMainThread(() =>
                {
                    DisplayServer.WindowSetImeActive(false);
                    DisplayServer.WindowSetImeActive(true);
                });
            }
        }

        private void applyWindowState(WindowState state)
        {
            switch (state)
            {
                case WindowState.Normal:
                    DisplayServer.WindowSetFlag(DisplayServer.WindowFlags.Borderless, false);
                    DisplayServer.WindowSetMode(DisplayServer.WindowMode.Windowed);
                    if (sizeWindowed.Value.Width >= minSize.Width && sizeWindowed.Value.Height >= minSize.Height)
                        DisplayServer.WindowSetSize(new GodotVector2I(sizeWindowed.Value.Width, sizeWindowed.Value.Height));
                    break;

                case WindowState.Maximised:
                    DisplayServer.WindowSetFlag(DisplayServer.WindowFlags.Borderless, false);
                    DisplayServer.WindowSetMode(DisplayServer.WindowMode.Maximized);
                    break;

                case WindowState.Minimised:
                    DisplayServer.WindowSetMode(DisplayServer.WindowMode.Minimized);
                    break;

                case WindowState.FullscreenBorderless:
                    DisplayServer.WindowSetMode(DisplayServer.WindowMode.Fullscreen);
                    break;

                case WindowState.Fullscreen:
                    DisplayServer.WindowSetMode(DisplayServer.WindowMode.ExclusiveFullscreen);
                    break;
            }

            pollWindowMetrics(forceNotify: true);
        }

        private void updateMouseMode()
        {
            if (!Exists)
                return;

            InvokeOnMainThread(() =>
            {
                if (!Exists)
                    return;

                bool wasCaptured = GodotInput.MouseMode == GodotInput.MouseModeEnum.Captured;
                GodotInput.MouseModeEnum targetMode;

                if (!isActive.Value)
                {
                    targetMode = GodotInput.MouseModeEnum.Visible;
                }
                else if (relativeMouseMode)
                {
                    targetMode = GodotInput.MouseModeEnum.Captured;
                }
                else
                {
                    bool hidden = CursorState.HasFlagFast(CursorState.Hidden);
                    bool confined = CursorState.HasFlagFast(CursorState.Confined);

                    if (confined && hidden)
                        targetMode = GodotInput.MouseModeEnum.ConfinedHidden;
                    else if (confined)
                        targetMode = GodotInput.MouseModeEnum.Confined;
                    else if (hidden)
                        targetMode = GodotInput.MouseModeEnum.Hidden;
                    else
                        targetMode = GodotInput.MouseModeEnum.Visible;
                }

                if (GodotInput.MouseMode == targetMode)
                    return;

                GodotInput.MouseMode = targetMode;

                if (wasCaptured && targetMode != GodotInput.MouseModeEnum.Captured && isActive.Value && pendingWarpTarget is GodotVector2 warp)
                {
                    // Godot's DisplayServer restores the pre-capture OS cursor position on exit from Captured mode;
                    // immediately warp to osu!'s latest virtual cursor position and suppress intermediate pre-warp motion events.
                    expectedPostCaptureWarp = warp;
                    postCaptureExitTickMs = System.Environment.TickCount64;
                    GodotInput.WarpMouse(warp);
                }
                else if (targetMode == GodotInput.MouseModeEnum.Captured)
                {
                    expectedPostCaptureWarp = null;
                }
            });
        }

        private void refreshDisplays()
        {
            int count = Math.Max(1, DisplayServer.GetScreenCount());
            int primaryIndex = Math.Clamp(DisplayServer.GetPrimaryScreen(), 0, count - 1);
            var builder = ImmutableArray.CreateBuilder<Display>(count);

            for (int i = 0; i < count; i++)
            {
                GodotVector2I pos = DisplayServer.ScreenGetPosition(i);
                GodotVector2I sz = DisplayServer.ScreenGetSize(i);
                Rect2I usableGd = DisplayServer.ScreenGetUsableRect(i);
                float hz = DisplayServer.ScreenGetRefreshRate(i);
                if (hz <= 0f)
                    hz = 60f;

                int width = Math.Max(1, sz.X);
                int height = Math.Max(1, sz.Y);
                var bounds = new Rectangle(pos.X, pos.Y, width, height);
                var usableCandidate = new Rectangle(usableGd.Position.X, usableGd.Position.Y, Math.Max(1, usableGd.Size.X), Math.Max(1, usableGd.Size.Y));
                var usable = Rectangle.Intersect(bounds, usableCandidate);
                if (usable.IsEmpty)
                    usable = bounds;

                var mode = new DisplayMode("RGBA8", new Size(width, height), 32, hz, i);
                builder.Add(new Display(i, $"Display {i + 1}", bounds, usable, new[] { mode }));
            }

            Displays = builder.MoveToImmutable();
            PrimaryDisplay = Displays[primaryIndex];
            DisplaysChanged?.Invoke(Displays);
        }

        private void pollWindowMetrics(bool forceNotify = false)
        {
            GodotVector2I gdSize = DisplayServer.WindowGetSize();
            GodotVector2I gdPos = DisplayServer.WindowGetPosition();
            int screenIdx = Math.Clamp(DisplayServer.WindowGetCurrentScreen(), 0, Math.Max(0, Displays.Length - 1));

            var disp = Displays.Length > 0 ? Displays[screenIdx] : PrimaryDisplay;
            if (!Equals(CurrentDisplayBindable.Value, disp))
                CurrentDisplayBindable.Value = disp;

            if (disp.DisplayModes.Length > 0 && !currentDisplayMode.Value.Equals(disp.DisplayModes[0]))
                currentDisplayMode.Value = disp.DisplayModes[0];

            position = new Point(gdPos.X, gdPos.Y);

            DisplayServer.WindowMode gdMode = DisplayServer.WindowGetMode();
            WindowState observedState = gdMode switch
            {
                DisplayServer.WindowMode.Minimized => WindowState.Minimised,
                DisplayServer.WindowMode.Maximized => WindowState.Maximised,
                DisplayServer.WindowMode.Fullscreen => WindowState.FullscreenBorderless,
                DisplayServer.WindowMode.ExclusiveFullscreen => WindowState.Fullscreen,
                _ => WindowState.Normal
            };

            if (observedState != windowState)
            {
                windowState = observedState;
                WindowStateChanged?.Invoke(windowState);
            }

            if (observedState != WindowState.Minimised && gdSize.X > 0 && gdSize.Y > 0)
            {
                Size newClientSize = new Size(gdSize.X, gdSize.Y);
                if (forceNotify || newClientSize != clientSize)
                {
                    clientSize = newClientSize;

                    if (windowState == WindowState.Normal)
                    {
                        suppressConfigWriteback = true;
                        try
                        {
                            sizeWindowed.Value = clientSize;
                        }
                        finally
                        {
                            suppressConfigWriteback = false;
                        }
                    }

                    Resized?.Invoke();
                }
            }
        }

        public void Dispose()
        {
            if (imeActive)
                DisplayServer.WindowSetImeActive(false);

            Exists = false;
        }
    }
}
